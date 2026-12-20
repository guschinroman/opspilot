"""Deterministic guardrails. They run in every mode and can veto an LLM reviewer:
an agent may be clever, but destructive commands always need a rollback and a check."""
from __future__ import annotations

import re

from .schemas import Action, Investigation, Proposal

_HIGH = [r"\bpurge", r"\bdrop\b", r"\bdelete\b", r"\brm\s+-rf", r"pg_terminate_backend", r"\btruncate\b", r"rollout undo", r"\bprune\b"]
_MEDIUM = [r"\brestart\b", r"\bscale\b", r"\breload\b", r"\brenew\b", r"\braise\b", r"\bterminate\b", r"rate limit", r"load balancer", r"\bfreeze\b"]


def classify_risk(text: str) -> str:
    lowered = text.lower()
    if any(re.search(p, lowered) for p in _HIGH):
        return "high"
    if any(re.search(p, lowered) for p in _MEDIUM):
        return "medium"
    return "low"


_ROLLBACK_DEPLOY = re.compile(r"rollout undo|roll back to the previous|revert the deploy", re.I)


def check_proposal(proposal: Proposal, known_docs: set[str], investigation: Investigation | None = None) -> list[str]:
    issues: list[str] = []
    ruled_out = {r.topic: r.reason for r in investigation.ruled_out} if investigation else {}
    actions: list[Action] = proposal.actions
    for a in actions:
        text = f"{a.title} {a.command or ''}"
        effective = max(a.risk, classify_risk(text), key=["low", "medium", "high"].index)
        if effective == "high" and not a.rollback:
            issues.append(f"Action #{a.order} '{a.title}' is high risk but has no rollback plan.")
        cites_needed = a.kind == "mitigation" or effective != "low"  # read-only checks may be generic
        if cites_needed and (not a.source or a.source not in known_docs):
            issues.append(f"Action #{a.order} '{a.title}' does not cite a runbook from the knowledge base.")
        if "deploy" in ruled_out and _ROLLBACK_DEPLOY.search(text):
            issues.append(f"Action #{a.order} '{a.title}' rolls back a deploy, but the investigation found none: {ruled_out['deploy']}.")
    if not any(a.kind == "verification" for a in actions):
        issues.append("The plan has no verification step, so nobody can tell when the incident is resolved.")
    return issues
