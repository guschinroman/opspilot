"""End-to-end through the HTTP API in mock mode: the same calls the .NET orchestrator makes."""
from .conftest import CHECKOUT_INCIDENT, QUEUE_INCIDENT


def test_health_and_agent_list(client):
    assert client.get("/health").json()["mock"] is True
    names = {a["name"] for a in client.get("/agents").json()}
    assert names == {"planner", "researcher", "investigator", "responder", "reviewer"}


def test_planner_finds_queue_hypothesis_and_adds_change_check(client):
    plan = client.post("/agents/planner", json={"incident": QUEUE_INCIDENT}).json()
    assert plan["hypotheses"][0].startswith("Consumers cannot keep up")
    assert any("deploy" in s["query"] for s in plan["steps"])
    assert plan["meta"]["agent"] == "planner" and plan["meta"]["mock"] is True


def test_invalid_incident_is_rejected(client):
    assert client.post("/agents/planner", json={"incident": {"title": "x"}}).status_code == 422


def run_pipeline(client, incident, max_revisions=3):
    """The same sequence of calls the .NET orchestrator makes."""
    plan = client.post("/agents/planner", json={"incident": incident}).json()
    plan.pop("meta")
    findings = client.post("/agents/researcher", json={"incident": incident, "plan": plan}).json()["findings"]
    inv = client.post("/agents/investigator", json={"incident": incident, "plan": plan, "findings": findings}).json()
    inv.pop("meta")
    feedback, reviews, proposal = None, [], None
    for revision in range(max_revisions):
        proposal = client.post("/agents/responder", json={
            "incident": incident, "plan": plan, "findings": findings, "investigation": inv,
            "feedback": feedback, "revision": revision,
        }).json()
        proposal.pop("meta")
        review = client.post("/agents/reviewer", json={
            "incident": incident, "findings": findings, "investigation": inv, "proposal": proposal}).json()
        reviews.append(review)
        if review["approved"]:
            break
        feedback = review["feedback"]
    return plan, findings, inv, proposal, reviews


def test_review_loop_converges(client):
    _, findings, inv, proposal, reviews = run_pipeline(client, QUEUE_INCIDENT)
    assert findings[0]["sources"][0]["doc_id"] == "queue-backlog"

    assert [r["approved"] for r in reviews] == [False, True]
    assert any("verification" in i for i in reviews[0]["issues"])
    purge = next(a for a in proposal["actions"] if a["command"] and "purge_queue" in a["command"])
    assert purge["risk"] == "high" and "replay" in purge["rollback"].lower()


def test_investigator_uses_tools_and_confirms_the_deploy(client):
    _, _, inv, proposal, _ = run_pipeline(client, QUEUE_INCIDENT)
    tools = [c["tool"] for c in inv["tool_calls"]]
    assert tools[:4] == ["list_services", "get_metrics", "get_recent_deploys", "search_logs"]
    assert "get_queue_stats" in tools
    assert inv["service"] == "order-processor" and inv["confirmed_topic"] == "deploy"
    assert "2.14.0" in proposal["root_cause_hypothesis"]


def test_live_evidence_drops_the_deploy_rollback(client):
    plan, _, inv, proposal, reviews = run_pipeline(client, CHECKOUT_INCIDENT)
    assert any("deploy" in h.lower() for h in plan["hypotheses"])  # the text suggested a release...
    assert "deploy" in {r["topic"] for r in inv["ruled_out"]}     # ...but there was none
    assert inv["confirmed_topic"] == "db"
    assert not any(a["source"] == "deploy-rollback" for a in proposal["actions"])
    assert reviews[-1]["approved"]


def test_without_a_tool_server_the_plan_still_works(client_without_tools):
    _, _, inv, proposal, reviews = run_pipeline(client_without_tools, QUEUE_INCIDENT)
    assert inv["skipped"] is True and inv["tool_calls"] == []
    assert reviews[-1]["approved"]


def test_healthy_service_gets_no_production_changes(client):
    incident = {"title": "Are notifications delayed?", "description": "A customer says an email arrived late.",
                "service": "notification-service", "severity": "low"}
    _, _, inv, proposal, reviews = run_pipeline(client, incident)
    assert inv["confirmed_topic"] is None
    assert not any(a["kind"] == "mitigation" for a in proposal["actions"])
    assert "No clear root cause" in proposal["root_cause_hypothesis"]
    assert reviews[-1]["approved"]
