"""LLM mode against a fake OpenAI-compatible server (respx), no network or key needed."""
import json

import httpx
import pytest
import respx

from app.agents import AgentDeps, InvestigatorAgent, PlannerAgent, ReviewerAgent
from app.config import Settings
from app.llm import LLMClient, LLMError, extract_json
from app.rag.knowledge import KnowledgeBase
from app.rag.retriever import BM25Retriever
from app.schemas import Action, Incident, InvestigatorRequest, Plan, PlannerRequest, PlanStep, Proposal, ReviewerRequest

from .fake_infra import fake_toolbox

BASE = "http://llm.test/v1"


def completion(content: str) -> httpx.Response:
    return httpx.Response(200, json={
        "choices": [{"message": {"role": "assistant", "content": content}}],
        "usage": {"prompt_tokens": 100, "completion_tokens": 20},
    })


@pytest.fixture
def deps():
    s = Settings(llm_provider="openai", llm_base_url=BASE, llm_api_key="test", llm_model="test-model")
    kb = KnowledgeBase.from_dir(s.knowledge_dir)
    return AgentDeps(settings=s, llm=LLMClient(s), kb=kb, retriever=BM25Retriever(kb))


def test_extract_json_handles_code_fences():
    assert extract_json('Sure!\n```json\n{"a": 1}\n```') == {"a": 1}


@respx.mock
async def test_planner_uses_llm_and_reports_usage(deps):
    plan = {"summary": "s", "hypotheses": ["h"], "steps": [{"id": "s1", "goal": "g", "query": "q"}]}
    route = respx.post(f"{BASE}/chat/completions").mock(return_value=completion(json.dumps(plan)))
    out = await PlannerAgent(deps).run(PlannerRequest(incident=Incident(title="Disk full", description="no space left")))
    assert out.hypotheses == ["h"]
    assert out.meta.model == "test-model" and out.meta.prompt_tokens == 100
    sent = json.loads(route.calls[0].request.content)
    assert sent["response_format"] == {"type": "json_object"}
    assert route.calls[0].request.headers["authorization"] == "Bearer test"


@respx.mock
async def test_invalid_json_is_repaired_once(deps):
    good = {"summary": "s", "hypotheses": ["h"], "steps": [{"id": "s1", "goal": "g", "query": "q"}]}
    route = respx.post(f"{BASE}/chat/completions").mock(side_effect=[completion("not json"), completion(json.dumps(good))])
    out = await PlannerAgent(deps).run(PlannerRequest(incident=Incident(title="Disk full", description="no space left")))
    assert out.summary == "s" and route.call_count == 2


@respx.mock
async def test_gives_up_after_retries(deps):
    respx.post(f"{BASE}/chat/completions").mock(return_value=completion("still not json"))
    with pytest.raises(LLMError):
        await PlannerAgent(deps).run(PlannerRequest(incident=Incident(title="Disk full", description="no space left")))


@respx.mock
async def test_policy_vetoes_an_llm_approval(deps):
    respx.post(f"{BASE}/chat/completions").mock(
        return_value=completion(json.dumps({"approved": True, "score": 9, "issues": [], "feedback": "ok"})))
    risky = Proposal(root_cause_hypothesis="x", status_update="y", actions=[
        Action(order=1, kind="mitigation", title="Purge", command="rabbitmqctl purge_queue q", risk="high", source="queue-backlog")])
    review = await ReviewerAgent(deps).run(ReviewerRequest(
        incident=Incident(title="Queue", description="backlog"), findings=[], proposal=risky))
    assert review.approved is False and review.score <= 6
    assert any("rollback" in i for i in review.issues)


def tool_call_reply(name: str, args: dict) -> httpx.Response:
    return httpx.Response(200, json={"choices": [{"message": {"role": "assistant", "content": None, "tool_calls": [
        {"id": "call_1", "type": "function", "function": {"name": name, "arguments": json.dumps(args)}}]}}],
        "usage": {"prompt_tokens": 50, "completion_tokens": 10}})


@respx.mock
async def test_investigator_runs_a_function_calling_loop(deps):
    deps.toolbox = fake_toolbox()
    draft = {"conclusion": "Pool exhausted by idle transactions", "confirmed_topic": "db",
             "evidence": [{"topic": "db", "observation": "63 idle in transaction", "tool": "get_db_connections"}],
             "ruled_out": [{"topic": "deploy", "reason": "no deploy in 72 h"}]}
    route = respx.post(f"{BASE}/chat/completions").mock(side_effect=[
        tool_call_reply("get_db_connections", {"service": "checkout-api"}),
        completion("I have enough evidence."),
        completion(json.dumps(draft)),
    ])
    plan = Plan(summary="s", hypotheses=["Database connection pool exhaustion"], steps=[PlanStep(id="s1", goal="g", query="q")])
    out = await InvestigatorAgent(deps).run(InvestigatorRequest(
        incident=Incident(title="Checkout 502", description="pool timeouts", service="checkout-api"), plan=plan, findings=[]))

    assert [c.tool for c in out.tool_calls] == ["get_db_connections"]
    assert out.tool_calls[0].ok and "idle_in_transaction" in out.tool_calls[0].result_preview
    assert out.confirmed_topic == "db" and out.service == "checkout-api"
    first = json.loads(route.calls[0].request.content)
    assert {t["function"]["name"] for t in first["tools"]} >= {"get_metrics", "get_db_connections"}
    second = json.loads(route.calls[1].request.content)
    assert second["messages"][-1]["role"] == "tool"  # the tool result went back to the model
