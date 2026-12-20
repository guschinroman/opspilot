"""Runtime configuration, read from environment variables."""
from functools import lru_cache
from pathlib import Path

from pydantic_settings import BaseSettings, SettingsConfigDict


class Settings(BaseSettings):
    model_config = SettingsConfigDict(env_file=".env", extra="ignore")

    # "mock" runs deterministic heuristics, so the demo works without an API key.
    # "openai" talks to any OpenAI-compatible endpoint (OpenAI, Azure OpenAI proxy,
    # Ollama, vLLM, LM Studio, OpenRouter, ...).
    llm_provider: str = "mock"
    llm_base_url: str = "https://api.openai.com/v1"
    llm_api_key: str = ""
    llm_model: str = "gpt-4o-mini"
    llm_temperature: float = 0.1
    llm_timeout_seconds: float = 60.0

    # "bm25" (no external calls) or "embeddings" (uses the /embeddings endpoint).
    retriever: str = "bm25"
    embedding_model: str = "text-embedding-3-small"
    retriever_top_k: int = 3

    # MCP server with read-only infrastructure tools; empty disables the Investigator's tools.
    mcp_url: str = ""
    investigator_max_steps: int = 8

    # When set, agents also consume request queues on RabbitMQ (RPC from the orchestrator).
    rabbitmq_url: str = ""
    rabbitmq_prefetch: int = 4

    knowledge_dir: Path = Path(__file__).resolve().parent.parent / "knowledge" / "runbooks"

    @property
    def mock(self) -> bool:
        return self.llm_provider.lower() == "mock"


@lru_cache
def get_settings() -> Settings:
    return Settings()
