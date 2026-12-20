from __future__ import annotations

import time

from ..policy import classify_risk
from ..rag.knowledge import Runbook, split_command
from ..rag.retriever import tokenize
from ..schemas import Action, Finding, Investigation, Proposal, ResponderRequest, ResponderResponse
from .base import BaseAgent

_RANK = ["low", "medium", "high"]


def pick_runbooks(findings: list[Finding], kb, investigation: Investigation | None = None, limit: int = 2) -> list[Runbook]:
    """Top source of each step, deduplicated, best score first. Live evidence wins over text search:
    runbooks for ruled-out causes are dropped, the confirmed cause and its symptoms go first."""
    ruled_out = {r.topic for r in investigation.ruled_out} if investigation else set()
    confirmed = investigation.confirmed_topic if investigation else None
    seen_topics = {e.topic for e in investigation.evidence} if investigation else set()
    tops = sorted((f.sources[0] for f in findings if f.sources), key=lambda s: s.score, reverse=True)
    seen, books = set(), []
    for s in tops:
        rb = kb.get(s.doc_id)
        if s.doc_id in seen or rb is None or rb.topic in ruled_out:
            continue
        seen.add(s.doc_id)
        books.append(rb)
    if confirmed and not any(b.topic == confirmed for b in books):
        books += [rb for rb in kb.runbooks.values() if rb.topic == confirmed][:1]
    rank = lambda b: (b.topic != confirmed, b.topic not in seen_topics)
    return sorted(books, key=rank)[:limit]


def match_rollback(bullet: str, rollbacks: list[str]) -> str | None:
    """Pick the rollback line that shares the most word stems with the action."""
    if not rollbacks:
        return None
    stems = lambda t: {w[:5] for w in tokenize(t)}
    action = stems(bullet)
    best = max(rollbacks, key=lambda r: len(action & stems(r)))
    return best if action & stems(best) else rollbacks[0]


class ResponderAgent(BaseAgent):
    name = "responder"
    description = "Drafts an ordered, risk-rated action plan from the runbooks; revises it on reviewer feedback."

    async def run(self, req: ResponderRequest) -> ResponderResponse:
        started = time.perf_counter()
        books = pick_runbooks(req.findings, self.deps.kb, req.investigation)
        if self.deps.settings.mock:
            proposal, usage = self.heuristic(req, books), None
        else:
            context = "\n\n".join(f"### doc_id: {b.doc_id}\n{b.text}" for b in books) or "(no runbooks matched)"
            user = (
                f"Incident:\n{self.dump(req.incident)}\n\nPlan:\n{self.dump(req.plan)}\n\n"
                f"Research notes:\n{self.dump([{'step_id': f.step_id, 'notes': f.notes} for f in req.findings])}\n\n"
                f"Live investigation (tool results):\n{self.dump(req.investigation) if req.investigation else '(not available)'}\n\n"
                f"Runbooks:\n{context}\n\n"
                f"Reviewer feedback from the previous round:\n{req.feedback or '(none, this is the first draft)'}"
            )
            proposal, usage = await self.deps.llm.chat_structured(self.system_prompt, user, Proposal)
        # The model may under-rate risk; the policy sets a floor.
        for a in proposal.actions:
            floor = classify_risk(f"{a.title} {a.command or ''}")
            a.risk = max(a.risk, floor, key=_RANK.index)
        return ResponderResponse(**proposal.model_dump(), meta=self.meta(started, usage))

    def heuristic(self, req: ResponderRequest, books: list[Runbook]) -> Proposal:
        """First draft = diagnostics + mitigations. After feedback, adds rollbacks and verification,
        which is exactly what the reviewer asks for, so the critique loop is visible offline."""
        revising = bool(req.feedback)
        actions: list[Action] = []
        inv = req.investigation
        no_cause_found = inv is not None and not inv.skipped and inv.confirmed_topic is None

        def add(kind, bullet, rb: Runbook, rollback=None):
            title, cmd = split_command(bullet)
            actions.append(Action(order=len(actions) + 1, kind=kind, title=title, command=cmd,
                                  risk=classify_risk(bullet), rollback=rollback, source=rb.doc_id))

        seen_diag: set[str] = set()
        for rb in books:
            for bullet in rb.bullets("diagnosis"):
                if "deploy" in bullet.lower() and any("deploy" in s for s in seen_diag):
                    continue  # one deploy check is enough
                seen_diag.add(bullet.lower())
                add("diagnostic", bullet, rb)
        if no_cause_found:
            # Live data shows nothing wrong: don't change production on a hunch.
            actions.append(Action(order=len(actions) + 1, kind="diagnostic", risk="low",
                                  title=f"Hand the evidence to the owning team of {inv.service or 'the service'} and keep watching"))
            actions.append(Action(order=len(actions) + 1, kind="verification", risk="low",
                                  title="Confirm with the reporter whether the problem still happens"))
            books = []
        for rb in books:
            for bullet in rb.bullets("mitigation"):
                needs = classify_risk(bullet) in ("medium", "high")
                rollback = match_rollback(bullet, rb.bullets("rollback")) if (revising and needs) else None
                add("mitigation", bullet, rb, rollback)
        if revising:
            for rb in books:
                for bullet in rb.bullets("verification"):
                    add("verification", bullet, rb)
        if not actions:
            actions.append(Action(order=1, kind="diagnostic", title="Escalate to the service owner; no runbook matched", risk="low"))

        if inv and not inv.skipped and (inv.confirmed_topic or no_cause_found):
            cause, basis = inv.conclusion, ""
        else:
            cause = req.plan.hypotheses[0]
            basis = f" (runbook: {books[0].title})" if books else ""
        n = sum(a.kind == "mitigation" for a in actions)
        return Proposal(
            root_cause_hypothesis=f"{cause}{basis}",
            actions=actions,
            status_update=(
                f"We are working on '{req.incident.title}'. The most likely cause: {_short(cause)}. "
                f"The team is applying {n} mitigation step(s) and will share the next update in 30 minutes."
            ),
        )


def _short(text: str, limit: int = 160) -> str:
    text = text.split(". ")[0].rstrip(".")
    return text if len(text) <= limit else text[: limit - 3] + "..."
