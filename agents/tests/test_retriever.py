import pytest

from app.config import Settings
from app.rag.knowledge import KnowledgeBase
from app.rag.retriever import BM25Retriever


@pytest.fixture(scope="module")
def retriever():
    return BM25Retriever(KnowledgeBase.from_dir(Settings().knowledge_dir))


@pytest.mark.parametrize(
    "query, expected",
    [
        ("queue backlog consumers ack rate", "queue-backlog"),
        ("no space left on device", "disk-full"),
        ("certificate expired handshake", "tls-cert-expiry"),
        ("timeout obtaining connection from the pool postgres", "db-connection-pool"),
        ("pods OOMKilled exit code 137", "memory-leak-oom"),
    ],
)
async def test_bm25_finds_the_right_runbook(retriever, query, expected):
    sources = await retriever.search(query, top_k=3)
    assert sources[0].doc_id == expected


async def test_results_are_distinct_documents(retriever):
    sources = await retriever.search("errors latency deploy", top_k=5)
    ids = [s.doc_id for s in sources]
    assert len(ids) == len(set(ids))


async def test_unknown_terms_return_nothing(retriever):
    assert await retriever.search("zzzz qqqq", top_k=3) == []
