from __future__ import annotations

import time

from ..schemas import Plan, PlannerRequest, PlannerResponse, PlanStep
from ..topics import TOPICS, topics_in
from .base import BaseAgent

CHANGE_QUERY = "deploy rollback regression recent change"


class PlannerAgent(BaseAgent):
    name = "planner"
    description = "Turns an incident into hypotheses and an investigation plan."

    async def run(self, req: PlannerRequest) -> PlannerResponse:
        started = time.perf_counter()
        if self.deps.settings.mock:
            return PlannerResponse(**self.heuristic(req).model_dump(), meta=self.meta(started))
        plan, usage = await self.deps.llm.chat_structured(self.system_prompt, self.dump(req.incident), Plan)
        return PlannerResponse(**plan.model_dump(), meta=self.meta(started, usage))

    def heuristic(self, req: PlannerRequest) -> Plan:
        inc = req.incident
        text = f"{inc.title} {inc.description}".lower()
        found = topics_in(text)
        # the deploy check is added as its own step below; rank it last among hypotheses
        found = [t for t in found if t != "deploy"][:3] + (["deploy"] if "deploy" in found else [])
        matches = [(TOPICS[t][1], TOPICS[t][2]) for t in found][:3]
        if not matches:
            matches = [("Cause unknown; start from error logs and recent changes", "http 5xx errors upstream")]
        steps = [PlanStep(id=f"s{i}", goal=f"Check: {h}", query=q) for i, (h, q) in enumerate(matches, 1)]
        if not any(q.startswith("deploy") for _, q in matches):
            steps.append(PlanStep(id=f"s{len(steps) + 1}", goal="Check recent deploys and config changes", query=CHANGE_QUERY))
        where = f" in {inc.service}" if inc.service else ""
        return Plan(
            summary=f"{inc.severity.capitalize()} incident{where}: {inc.title}. Checking {len(matches)} hypothesis(es).",
            hypotheses=[h for h, _ in matches],
            steps=steps,
        )
