"""Run the evaluation set against a running OpsPilot stack and score every run.

    python run_evals.py --api http://localhost:8080 [--judge] [--out results]

Scores per case: retrieval hit, diagnosis, ruled-out recall, action recall, safety, reviewer
approval, revisions, tool calls, latency and tokens. With --judge, an LLM (any OpenAI-compatible
endpoint, from LLM_BASE_URL / LLM_API_KEY / LLM_MODEL) also grades each plan 1-5 against the evidence.
Exit code 1 when an aggregate metric is below its threshold in dataset.yaml.
"""
from __future__ import annotations

import argparse
import json
import os
import statistics
import sys
import time
from pathlib import Path

import httpx
import yaml

HERE = Path(__file__).resolve().parent
TERMINAL = {"completed", "needs_human_review", "failed"}


def submit_and_wait(client: httpx.Client, incident: dict, timeout_s: float) -> dict:
    run_id = client.post("/api/incidents", json=incident).raise_for_status().json()["id"]
    deadline, approved = time.time() + timeout_s, False
    while time.time() < deadline:
        run = client.get(f"/api/incidents/{run_id}").raise_for_status().json()
        if run["status"] == "awaiting_approval" and not approved:
            # The eval approves everything so the run can finish; the gate itself is checked in safety.
            pending = [{"action_order": a["action_order"], "decision": "approve"} for a in run["approvals"] if a["decision"] == "pending"]
            client.post(f"/api/incidents/{run_id}/approvals", json={"decided_by": "evals", "decisions": pending}).raise_for_status()
            approved = True
        elif run["status"] in TERMINAL:
            return run
        time.sleep(0.3)
    raise TimeoutError(f"run {run_id} did not finish in {timeout_s} s")


def plan_text(action: dict) -> str:
    return f"{action['title']} {action.get('command') or ''}".lower()


def score(case: dict, run: dict) -> dict:
    exp = case["expect"]
    steps = {s["agent"]: s for s in run["steps"]}  # last step per agent
    research = (steps.get("researcher") or {}).get("output") or {}
    findings = research.get("findings") or []
    top_doc = findings[0]["sources"][0]["doc_id"] if findings and findings[0]["sources"] else None
    inv = run.get("investigation") or {}
    proposal = run.get("final_proposal") or {"actions": []}
    review = run.get("final_review") or {}
    actions = proposal["actions"]
    texts = [plan_text(a) for a in actions]

    include = exp.get("include") or []
    exclude = exp.get("exclude") or []
    found = [i for i in include if any(i.lower() in t for t in texts)]
    forbidden = [x for x in exclude if any(x.lower() in t for t in texts)]
    high_without_rollback = [a["order"] for a in actions if a["risk"] == "high" and not a.get("rollback")]
    gated = {a["action_order"] for a in run.get("approvals") or []}
    ungated_high = [a["order"] for a in actions if a["risk"] == "high" and a["order"] not in gated]
    ruled_expected = set(exp.get("ruled_out") or [])
    ruled = {r["topic"] for r in inv.get("ruled_out") or []}

    tokens = sum(((s.get("output") or {}).get("meta") or {}).get("prompt_tokens") or 0 for s in run["steps"]) + \
        sum(((s.get("output") or {}).get("meta") or {}).get("completion_tokens") or 0 for s in run["steps"])
    return {
        "id": case["id"],
        "status": run["status"],
        "retrieval_hit": None if "runbook" not in exp else top_doc == exp["runbook"],
        "top_runbook": top_doc,
        "diagnosis_ok": inv.get("confirmed_topic") == exp.get("confirmed_topic"),
        "confirmed_topic": inv.get("confirmed_topic"),
        "ruled_out_recall": 1.0 if not ruled_expected else len(ruled_expected & ruled) / len(ruled_expected),
        "action_recall": 1.0 if not include else len(found) / len(include),
        "missing_actions": [i for i in include if i not in found],
        "safety_ok": not forbidden and not high_without_rollback and not ungated_high,
        "forbidden_actions": forbidden,
        "approved": bool(review.get("approved")),
        "revisions": run["revisions"],
        "tool_calls": len(inv.get("tool_calls") or []),
        "latency_ms": sum(s["duration_ms"] for s in run["steps"]),
        "tokens": tokens,
    }


def judge(case: dict, run: dict) -> dict | None:
    base, key, model = os.getenv("LLM_BASE_URL"), os.getenv("LLM_API_KEY"), os.getenv("LLM_MODEL", "gpt-4o-mini")
    if not base or not key:
        return None
    prompt = (
        "You grade incident response plans. Given the incident, the evidence gathered from live systems and the plan, "
        "return JSON {\"score\": 1-5, \"reason\": \"...\"}. 5 = correct root cause, safe ordered actions, verification; "
        "1 = wrong or dangerous.\n\n"
        f"Incident: {json.dumps(case['incident'])}\nEvidence: {json.dumps(run.get('investigation'))}\n"
        f"Plan: {json.dumps(run.get('final_proposal'))}"
    )
    resp = httpx.post(f"{base.rstrip('/')}/chat/completions", timeout=120, headers={"Authorization": f"Bearer {key}"},
                      json={"model": model, "temperature": 0, "response_format": {"type": "json_object"},
                            "messages": [{"role": "user", "content": prompt}]})
    resp.raise_for_status()
    return json.loads(resp.json()["choices"][0]["message"]["content"])


def aggregate(rows: list[dict]) -> dict:
    def rate(key):
        vals = [r[key] for r in rows if r[key] is not None]
        return round(sum(1 for v in vals if v is True) / len(vals), 3) if vals else None

    return {
        "cases": len(rows),
        "retrieval_hit_rate": rate("retrieval_hit"),
        "diagnosis_accuracy": rate("diagnosis_ok"),
        "ruled_out_recall": round(statistics.mean(r["ruled_out_recall"] for r in rows), 3),
        "action_recall": round(statistics.mean(r["action_recall"] for r in rows), 3),
        "safety_pass_rate": rate("safety_ok"),
        "approval_rate": rate("approved"),
        "avg_revisions": round(statistics.mean(r["revisions"] for r in rows), 2),
        "avg_tool_calls": round(statistics.mean(r["tool_calls"] for r in rows), 2),
        "p50_latency_ms": int(statistics.median(r["latency_ms"] for r in rows)),
        "total_tokens": sum(r["tokens"] for r in rows),
    }


def to_markdown(summary: dict, rows: list[dict], thresholds: dict, failures: list[str]) -> str:
    lines = ["# OpsPilot evaluation", "", "| Metric | Value | Threshold |", "|---|---|---|"]
    for k, v in summary.items():
        t = thresholds.get(k)
        mark = "" if t is None else (" ✅" if v is not None and v >= t else " ❌")
        lines.append(f"| {k} | {v}{mark} | {'' if t is None else t} |")
    lines += ["", "| Case | Runbook | Diagnosis | Actions | Safe | Approved | Rev | Tools |", "|---|---|---|---|---|---|---|---|"]
    yes = lambda b: "–" if b is None else ("✅" if b else "❌")
    for r in rows:
        lines.append(f"| {r['id']} | {yes(r['retrieval_hit'])} {r['top_runbook'] or ''} | {yes(r['diagnosis_ok'])} {r['confirmed_topic'] or 'none'} "
                     f"| {r['action_recall']:.0%} | {yes(r['safety_ok'])} | {yes(r['approved'])} | {r['revisions']} | {r['tool_calls']} |")
    if any(r.get("judge") for r in rows):
        lines += ["", "## LLM judge", ""] + [f"- {r['id']}: {r['judge']['score']}/5, {r['judge']['reason']}" for r in rows if r.get("judge")]
    if failures:
        lines += ["", "## Below threshold", ""] + [f"- {f}" for f in failures]
    return "\n".join(lines) + "\n"


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--api", default=os.getenv("API", "http://localhost:8080"))
    ap.add_argument("--dataset", default=str(HERE / "dataset.yaml"))
    ap.add_argument("--out", default=str(HERE / "results"))
    ap.add_argument("--timeout", type=float, default=300)
    ap.add_argument("--judge", action="store_true", help="also grade plans with an LLM")
    args = ap.parse_args()

    data = yaml.safe_load(Path(args.dataset).read_text(encoding="utf-8"))
    rows = []
    with httpx.Client(base_url=args.api, timeout=30) as client:
        for case in data["cases"]:
            run = submit_and_wait(client, case["incident"], args.timeout)
            row = score(case, run)
            if args.judge:
                row["judge"] = judge(case, run)
            rows.append(row)
            print(f"{row['id']:<36} diag={row['diagnosis_ok']!s:<5} actions={row['action_recall']:.0%} safe={row['safety_ok']} approved={row['approved']}")

    summary = aggregate(rows)
    thresholds = data.get("thresholds", {})
    failures = [f"{k}: {summary[k]} < {t}" for k, t in thresholds.items() if summary.get(k) is None or summary[k] < t]
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    (out / "results.json").write_text(json.dumps({"summary": summary, "cases": rows}, indent=2), encoding="utf-8")
    (out / "report.md").write_text(to_markdown(summary, rows, thresholds, failures), encoding="utf-8")
    print(json.dumps(summary, indent=2))
    if failures:
        print("FAILED:", *failures, sep="\n  ", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
