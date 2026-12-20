"""Two interchangeable retrievers: BM25 (offline) and embeddings (OpenAI-compatible)."""
from __future__ import annotations

import math
import re
from collections import Counter
from typing import Protocol

from ..llm import LLMClient
from ..schemas import Source
from .knowledge import Chunk, KnowledgeBase

_TOKEN = re.compile(r"[a-z0-9]+")
_STOP = {"the", "a", "an", "and", "or", "of", "to", "in", "on", "for", "is", "are", "with", "by", "at", "it", "be", "as", "from", "after", "not", "no", "than"}


def tokenize(text: str) -> list[str]:
    return [t for t in _TOKEN.findall(text.lower()) if t not in _STOP]


class Retriever(Protocol):
    async def search(self, query: str, top_k: int) -> list[Source]: ...


def _to_sources(scored: list[tuple[float, Chunk]], top_k: int) -> list[Source]:
    """Keep the best chunk per document, so results point at distinct runbooks."""
    best: dict[str, tuple[float, Chunk]] = {}
    for score, chunk in scored:
        if score > 0 and (chunk.doc_id not in best or score > best[chunk.doc_id][0]):
            best[chunk.doc_id] = (score, chunk)
    ranked = sorted(best.values(), key=lambda x: x[0], reverse=True)[:top_k]
    return [
        Source(doc_id=c.doc_id, title=c.title, score=round(s, 3), snippet=c.text.split("\n", 1)[-1][:280])
        for s, c in ranked
    ]


class BM25Retriever:
    def __init__(self, kb: KnowledgeBase, k1: float = 1.5, b: float = 0.75):
        self.chunks = kb.chunks()
        self.docs = [tokenize(c.text) for c in self.chunks]
        self.k1, self.b = k1, b
        self.avgdl = sum(len(d) for d in self.docs) / len(self.docs)
        df = Counter(t for d in self.docs for t in set(d))
        n = len(self.docs)
        self.idf = {t: math.log(1 + (n - f + 0.5) / (f + 0.5)) for t, f in df.items()}
        self.tf = [Counter(d) for d in self.docs]

    def score(self, query: str) -> list[tuple[float, Chunk]]:
        terms = tokenize(query)
        out = []
        for i, chunk in enumerate(self.chunks):
            dl, tf, s = len(self.docs[i]), self.tf[i], 0.0
            for t in terms:
                if t in tf:
                    f = tf[t]
                    s += self.idf[t] * f * (self.k1 + 1) / (f + self.k1 * (1 - self.b + self.b * dl / self.avgdl))
            out.append((s, chunk))
        return out

    async def search(self, query: str, top_k: int) -> list[Source]:
        return _to_sources(self.score(query), top_k)


class EmbeddingRetriever:
    """Embeds chunks once (lazily) and ranks by cosine similarity. Fine for a few thousand chunks;
    swap for pgvector / Qdrant when the corpus grows."""

    def __init__(self, kb: KnowledgeBase, llm: LLMClient):
        self.chunks = kb.chunks()
        self.llm = llm
        self._vectors: list[list[float]] | None = None

    @staticmethod
    def _cosine(a: list[float], b: list[float]) -> float:
        dot = sum(x * y for x, y in zip(a, b))
        na, nb = math.sqrt(sum(x * x for x in a)), math.sqrt(sum(y * y for y in b))
        return dot / (na * nb) if na and nb else 0.0

    async def search(self, query: str, top_k: int) -> list[Source]:
        if self._vectors is None:
            self._vectors = await self.llm.embed([c.text for c in self.chunks])
        [qv] = await self.llm.embed([query])
        scored = [(self._cosine(qv, v), c) for v, c in zip(self._vectors, self.chunks)]
        return _to_sources(scored, top_k)
