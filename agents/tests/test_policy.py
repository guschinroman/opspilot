from app.policy import check_proposal, classify_risk
from app.schemas import Action, Investigation, Proposal, RuledOut


def test_classify_risk():
    assert classify_risk("rabbitmqctl purge_queue orders") == "high"
    assert classify_risk("kubectl rollout restart deploy/api") == "medium"
    assert classify_risk("df -h") == "low"


def _proposal(*actions):
    return Proposal(root_cause_hypothesis="x", status_update="y", actions=list(actions))


def test_policy_flags_missing_rollback_source_and_verification():
    issues = check_proposal(
        _proposal(Action(order=1, kind="mitigation", title="Purge", command="rabbitmqctl purge_queue q", risk="low", source="nope")),
        known_docs={"queue-backlog"},
    )
    text = " ".join(issues)
    assert "no rollback" in text
    assert "does not cite" in text
    assert "no verification" in text


def test_policy_accepts_a_safe_plan():
    issues = check_proposal(
        _proposal(
            Action(order=1, kind="mitigation", title="Purge", command="rabbitmqctl purge_queue q", risk="high",
                   rollback="Replay from DLQ", source="queue-backlog"),
            Action(order=2, kind="verification", title="Queue depth goes down"),
        ),
        known_docs={"queue-backlog"},
    )
    assert issues == []


def test_policy_blocks_a_rollback_when_no_deploy_happened():
    inv = Investigation(conclusion="db", ruled_out=[RuledOut(topic="deploy", reason="last deploy 72 h ago")])
    issues = check_proposal(
        _proposal(
            Action(order=1, kind="mitigation", title="Roll back to the previous revision", command="kubectl rollout undo deploy/x",
                   risk="high", rollback="Re-deploy", source="deploy-rollback"),
            Action(order=2, kind="verification", title="Check"),
        ),
        known_docs={"deploy-rollback"}, investigation=inv,
    )
    assert len(issues) == 1 and "72 h ago" in issues[0]
