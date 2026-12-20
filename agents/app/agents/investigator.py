from __future__ import annotations

import json
import time
from typing import Any

from ..llm import LLMError
from ..schemas import Evidence, Investigation, InvestigationDraft, InvestigatorRequest, InvestigatorResponse, RuledOut, ToolCall
from ..topics import TOPICS, topic_of_hypothesis
from .base import BaseAgent, log

RECENT_DEPLOY_MINUTES = 120


class InvestigatorAgent(BaseAgent):
    """Tool-using agent. Real mode: an OpenAI function-calling loop over the MCP server's tools.
    Mock mode: a fixed, explainable investigation policy over the same MCP tools, so tool use
    is real even without an LLM."""

    name = "investigator"
    description = "Checks the hypotheses against live observability data through MCP tools (read-only)."

    async def run(self, req: InvestigatorRequest) -> InvestigatorResponse:
        started = time.perf_counter()
        toolbox = self.deps.toolbox
        if toolbox is None:
            inv = Investigation(conclusion="Live data was not checked: no tool server is configured.", skipped=True)
            return InvestigatorResponse(**inv.model_dump(), meta=self.meta(started))
        try:
            async with toolbox.session() as tools:
                if self.deps.settings.mock:
                    inv, usage = await self.heuristic(req, tools), None
                else:
                    inv, usage = await self.run_llm(req, tools)
        except LLMError:
            raise
        except Exception as exc:  # tool server down: degrade to a runbook-only plan instead of failing the run
            log.warning("investigation skipped: %s", _root_cause(exc))
            inv, usage = Investigation(
                conclusion=f"Live data could not be checked ({_root_cause(exc)}).", skipped=True), None
        return InvestigatorResponse(**inv.model_dump(), meta=self.meta(started, usage))

    # ---------------- LLM mode: function calling over MCP tools ----------------
    async def run_llm(self, req: InvestigatorRequest, tools):
        specs = await tools.list_tools()
        openai_tools = [s.as_openai_tool() for s in specs]
        messages: list[dict] = [
            {"role": "system", "content": self.system_prompt},
            {"role": "user", "content": f"Incident:\n{self.dump(req.incident)}\n\nPlan:\n{self.dump(req.plan)}"},
        ]
        calls: list[ToolCall] = []
        prompt_tokens = completion_tokens = latency = 0
        for _ in range(self.deps.settings.investigator_max_steps):
            message, usage = await self.deps.llm.chat_with_tools(messages, openai_tools)
            prompt_tokens += usage.prompt_tokens or 0
            completion_tokens += usage.completion_tokens or 0
            latency += usage.latency_ms
            tool_calls = message.get("tool_calls") or []
            messages.append({k: v for k, v in message.items() if k in ("role", "content", "tool_calls")})
            if not tool_calls:
                break
            for tc in tool_calls:
                try:
                    args = json.loads(tc["function"].get("arguments") or "{}")
                except json.JSONDecodeError:
                    args = {}
                result, record = await tools.call(tc["function"]["name"], args)
                calls.append(record)
                messages.append({"role": "tool", "tool_call_id": tc["id"], "content": json.dumps(result, ensure_ascii=False)})

        messages.append({"role": "user", "content": "Summarize your investigation now."})
        system = self.system_prompt
        transcript = "\n".join(
            f"{m['role']}: {m.get('content') or json.dumps(m.get('tool_calls'))}" for m in messages[1:]
        )
        draft, usage = await self.deps.llm.chat_structured(system, transcript, InvestigationDraft)
        usage.prompt_tokens = (usage.prompt_tokens or 0) + prompt_tokens
        usage.completion_tokens = (usage.completion_tokens or 0) + completion_tokens
        usage.latency_ms += latency
        service = next((c.arguments.get("service") for c in calls if c.arguments.get("service")), None)
        return Investigation(**draft.model_dump(), service=service, tool_calls=calls), usage

    # ---------------- Mock mode: deterministic investigation policy ----------------
    async def heuristic(self, req: InvestigatorRequest, tools) -> Investigation:
        calls: list[ToolCall] = []
        evidence: list[Evidence] = []
        ruled_out: list[RuledOut] = []

        async def call(tool_name: str, **args) -> Any:
            value, record = await tools.call(tool_name, args)
            calls.append(record)
            return value

        topics = [t for t in (topic_of_hypothesis(h) for h in req.plan.hypotheses) if t]
        service = await self._pick_service(req, call)
        if service is None:
            return Investigation(conclusion="Could not identify the affected service.", tool_calls=calls)

        metrics = await call("get_metrics", service=service)
        deploys = await call("get_recent_deploys", service=service, hours=24)
        logs = await call("search_logs", service=service, level="ERROR")
        if "queue" in topics:
            queues = await call("get_queue_stats", name=service)
            for q in queues if isinstance(queues, list) else []:
                if q["ready_messages"] > 10 * max(q["ready_messages_hour_ago"], 1):
                    evidence.append(Evidence(topic="queue", tool="get_queue_stats", observation=(
                        f"Queue {q['queue']} grew from {q['ready_messages_hour_ago']:,} to {q['ready_messages']:,} ready messages; "
                        f"ack rate {q['ack_rate']} msg/s with {q['consumers']} consumers, "
                        f"{q['redelivered_last_5_min']:,} redeliveries in 5 min (poison messages)")))
        if "db" in topics:
            db = await call("get_db_connections", service=service)
            if isinstance(db, dict) and "used_pct" in db:
                if db["used_pct"] >= 90:
                    evidence.append(Evidence(topic="db", tool="get_db_connections", observation=(
                        f"Connection pool {db['used_pct']}% used: {db['idle_in_transaction']} sessions idle in transaction, "
                        f"oldest transaction {db['oldest_transaction_minutes']} min: {db['longest_query']}")))
                else:
                    ruled_out.append(RuledOut(topic="db", reason=f"Database pool only {db['used_pct']}% used"))

        # metrics that changed a lot in the last hour
        change_times: list[int] = []
        for m in (metrics or {}).get("metrics", []):
            before, now = m["hour_ago"], m["current"]
            if m["changed_minutes_ago"] is not None and now > 2 * max(before, 0.5):
                change_times.append(m["changed_minutes_ago"])
                evidence.append(Evidence(topic=_metric_topic(m["name"]), tool="get_metrics", observation=(
                    f"{m['name']} went from {before} to {now} {m['unit']} starting {m['changed_minutes_ago']} min ago")))
            elif m["name"] == "cert_days_left" and now <= 7:
                evidence.append(Evidence(topic="tls", tool="get_metrics", observation=f"TLS certificate expires in {now} days"))

        # error logs: keep distinct messages
        seen: set[str] = set()
        for line in (logs or {}).get("lines", []):
            key = line["message"][:80]
            if key not in seen:
                seen.add(key)
                evidence.append(Evidence(topic=_log_topic(line["message"]), tool="search_logs",
                                         observation=f"{line['minutes_ago']} min ago: {line['message']}"))
            if len(seen) >= 2:
                break

        # deploy correlation
        last = (deploys or {}).get("last_deploy_minutes_ago")
        recent = [d for d in (deploys or {}).get("deploys", []) if d["minutes_ago"] <= RECENT_DEPLOY_MINUTES]
        if recent:
            d = recent[0]
            started = min(change_times) if change_times else None
            correlated = started is not None and abs(d["minutes_ago"] - started) <= 10
            evidence.append(Evidence(topic="deploy", tool="get_recent_deploys", observation=(
                f"Deploy {d['version']} {d['minutes_ago']} min ago: {d['summary']}"
                + ("; symptoms started right after it" if correlated else ""))))
        else:
            ago = f"{last // 60} h ago" if last is not None else "not in the history"
            ruled_out.append(RuledOut(topic="deploy", reason=f"No deploy in the last {RECENT_DEPLOY_MINUTES // 60} h (last one {ago})"))

        for t in topics:
            if t not in ("deploy", "db") and not any(e.topic == t for e in evidence):
                ruled_out.append(RuledOut(topic=t, reason="No supporting signal in metrics, logs or queues"))

        confirmed = _confirmed_topic(evidence, topics)
        return Investigation(
            service=service, conclusion=_conclusion(service, confirmed, evidence), confirmed_topic=confirmed,
            evidence=evidence, ruled_out=ruled_out, tool_calls=calls)

    @staticmethod
    async def _pick_service(req: InvestigatorRequest, call) -> str | None:
        services = await call("list_services")
        names = [s["name"] for s in services] if isinstance(services, list) else []
        wanted = (req.incident.service or "").strip().lower()
        if wanted in names:
            return wanted
        text = f"{req.incident.title} {req.incident.description}".lower()
        mentioned = [n for n in names if n in text]
        if mentioned:
            return mentioned[0]
        degraded = [s["name"] for s in services if s.get("health") != "healthy"] if isinstance(services, list) else []
        return degraded[0] if len(degraded) == 1 else None


def _metric_topic(name: str) -> str | None:
    return {"cpu_pct": "cpu", "memory_mb": "memory", "restarts": "memory", "disk_used_pct": "disk",
            "db_active_connections": "db", "error_rate_pct": "http", "p95_ms": "http", "cert_days_left": "tls"}.get(name)


def _log_topic(message: str) -> str | None:
    m = message.lower()
    for needle, topic in (("pool", "db"), ("oom", "memory"), ("no space", "disk"), ("certificate", "tls"),
                          ("nacked", "queue"), ("handle message", "queue"), ("thread pool", "cpu"), ("502", "http")):
        if needle in m:
            return topic
    return None


def _confirmed_topic(evidence: list[Evidence], topics: list[str]) -> str | None:
    # A deploy that lines up with the symptoms is the root cause; otherwise the best-supported hypothesis.
    if any(e.topic == "deploy" and "right after" in e.observation for e in evidence):
        return "deploy"
    scores = {t: sum(e.topic == t for e in evidence) for t in set(topics) | {e.topic for e in evidence if e.topic}}
    scores.pop("http", None)  # 5xx is a symptom, rarely the cause
    scores.pop("deploy", None)
    best = max(scores.items(), key=lambda kv: (kv[1], kv[0] in topics), default=(None, 0))
    return best[0] if best[1] > 0 else None


def _conclusion(service: str, topic: str | None, evidence: list[Evidence]) -> str:
    if topic is None:
        return f"No clear root cause for {service} in metrics, logs and deploys; escalate to the owning team."
    first = next((e.observation for e in evidence if e.topic == topic), "")
    if topic == "deploy":
        symptom = next((e.observation for e in evidence if e.tool == "search_logs"), "")
        return f"A regression from the latest deploy of {service}, confirmed by live data. {first}. Errors since then: {symptom}".strip()
    label = TOPICS[topic][1] if topic in TOPICS else topic
    return f"{label} in {service}, confirmed by live data. {first}."


def _root_cause(exc: BaseException) -> str:
    while isinstance(exc, BaseExceptionGroup) and exc.exceptions:
        exc = exc.exceptions[0]
    return f"{type(exc).__name__}: {exc}"[:200]
