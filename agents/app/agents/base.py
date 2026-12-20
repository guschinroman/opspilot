from __future__ import annotations

import json
import logging
import time
from dataclasses import dataclass
from pathlib import Path

from ..config import Settings
from ..llm import LLMClient, Usage
from ..rag.knowledge import KnowledgeBase
from ..rag.retriever import Retriever
from ..schemas import AgentMeta
from ..tools.toolbox import ToolBox

log = logging.getLogger("agents")
PROMPTS = Path(__file__).resolve().parent.parent / "prompts"


@dataclass
class AgentDeps:
    settings: Settings
    llm: LLMClient
    kb: KnowledgeBase
    retriever: Retriever
    toolbox: "ToolBox | None" = None


class BaseAgent:
    """An agent = a system prompt + a typed input/output contract + a deterministic fallback.

    In mock mode `heuristic()` runs instead of the LLM, so the whole pipeline (and its tests)
    work offline. In LLM mode `run_llm()` is used and the output is validated against the schema.
    """

    name: str = "agent"
    description: str = ""

    def __init__(self, deps: AgentDeps):
        self.deps = deps

    @property
    def system_prompt(self) -> str:
        return (PROMPTS / f"{self.name}.md").read_text(encoding="utf-8")

    def meta(self, started: float, usage: Usage | None = None) -> AgentMeta:
        return AgentMeta(
            agent=self.name,
            model="mock-heuristics" if self.deps.settings.mock else self.deps.llm.model,
            mock=self.deps.settings.mock,
            latency_ms=int((time.perf_counter() - started) * 1000),
            prompt_tokens=usage.prompt_tokens if usage else None,
            completion_tokens=usage.completion_tokens if usage else None,
        )

    @staticmethod
    def dump(obj) -> str:
        if hasattr(obj, "model_dump"):
            obj = obj.model_dump(exclude_none=True)
        elif isinstance(obj, list):
            obj = [o.model_dump(exclude_none=True) if hasattr(o, "model_dump") else o for o in obj]
        return json.dumps(obj, ensure_ascii=False, indent=2)
