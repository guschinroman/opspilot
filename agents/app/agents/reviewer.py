from __future__ import annotations

import time

from ..policy import check_proposal
from ..schemas import Review, ReviewerRequest, ReviewerResponse
from .base import BaseAgent


class ReviewerAgent(BaseAgent):
    """Critic agent. LLM judgement + deterministic policy; the policy has veto power."""

    name = "reviewer"
    description = "Critiques the action plan (LLM-as-judge + hard policy checks) and approves or sends it back."

    async def run(self, req: ReviewerRequest) -> ReviewerResponse:
        started = time.perf_counter()
        policy_issues = check_proposal(req.proposal, set(self.deps.kb.runbooks), req.investigation)
        usage = None
        if self.deps.settings.mock:
            review = Review(
                approved=not policy_issues,
                score=max(0, 10 - 3 * len(policy_issues)),
                issues=policy_issues,
                feedback=" ".join(policy_issues) or "Looks good: actions are sourced, risky steps have rollbacks, and there are verification steps.",
            )
        else:
            inv = self.dump(req.investigation) if req.investigation else "(not available)"
            user = (f"Incident:\n{self.dump(req.incident)}\n\nFindings:\n{self.dump(req.findings)}\n\n"
                    f"Live investigation:\n{inv}\n\nProposed plan:\n{self.dump(req.proposal)}")
            review, usage = await self.deps.llm.chat_structured(self.system_prompt, user, Review)
            if policy_issues:
                review.approved = False
                review.score = min(review.score, 6)
                review.issues = policy_issues + [i for i in review.issues if i not in policy_issues]
                review.feedback = f"{' '.join(policy_issues)} {review.feedback}".strip()
        return ReviewerResponse(**review.model_dump(), meta=self.meta(started, usage))
