from __future__ import annotations

import time

from pydantic import BaseModel

from ..schemas import Finding, ResearcherRequest, ResearcherResponse
from .base import BaseAgent


class _StepNote(BaseModel):
    step_id: str
    notes: str


class _Notes(BaseModel):
    notes: list[_StepNote]


class ResearcherAgent(BaseAgent):
    """RAG agent: retrieval always runs (BM25 or embeddings); the LLM only writes the notes."""

    name = "researcher"
    description = "Searches the runbook knowledge base for every plan step (RAG)."

    async def run(self, req: ResearcherRequest) -> ResearcherResponse:
        started = time.perf_counter()
        k = self.deps.settings.retriever_top_k
        findings: list[Finding] = []
        for step in req.plan.steps:
            sources = await self.deps.retriever.search(f"{step.query} {step.goal}", k)
            if sources:
                top = sources[0]
                notes = f"Best match: '{top.title}' (score {top.score})."
            else:
                notes = "No runbook matched this step."
            findings.append(Finding(step_id=step.id, query=step.query, sources=sources, notes=notes))

        usage = None
        if not self.deps.settings.mock and any(f.sources for f in findings):
            user = f"Incident:\n{self.dump(req.incident)}\n\nRetrieved snippets per step:\n{self.dump(findings)}"
            result, usage = await self.deps.llm.chat_structured(self.system_prompt, user, _Notes)
            by_step = {n.step_id: n.notes for n in result.notes}
            for f in findings:
                f.notes = by_step.get(f.step_id, f.notes)
        return ResearcherResponse(findings=findings, meta=self.meta(started, usage))
