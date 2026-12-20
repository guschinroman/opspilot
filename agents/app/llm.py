"""Minimal client for any OpenAI-compatible Chat Completions / Embeddings API.

Kept dependency-free on purpose (plain httpx) so it works the same against
OpenAI, Azure OpenAI gateways, Ollama, vLLM, LM Studio or OpenRouter.
"""
from __future__ import annotations

import json
import re
import time
from dataclasses import dataclass
from typing import TypeVar

import httpx
from pydantic import BaseModel, ValidationError

from .config import Settings

T = TypeVar("T", bound=BaseModel)


class LLMError(RuntimeError):
    pass


@dataclass
class Usage:
    prompt_tokens: int | None = None
    completion_tokens: int | None = None
    latency_ms: int = 0


_JSON_BLOCK = re.compile(r"\{.*\}", re.DOTALL)


def extract_json(text: str) -> dict:
    """Parse a JSON object from a model reply, tolerating ```json fences or chatter."""
    text = text.strip()
    try:
        return json.loads(text)
    except json.JSONDecodeError:
        match = _JSON_BLOCK.search(text)
        if not match:
            raise
        return json.loads(match.group(0))


class LLMClient:
    def __init__(self, settings: Settings, http: httpx.AsyncClient | None = None):
        self._s = settings
        self._http = http or httpx.AsyncClient(timeout=settings.llm_timeout_seconds)

    @property
    def model(self) -> str:
        return self._s.llm_model

    def _headers(self) -> dict[str, str]:
        headers = {"Content-Type": "application/json"}
        if self._s.llm_api_key:
            headers["Authorization"] = f"Bearer {self._s.llm_api_key}"
        return headers

    async def chat_with_tools(self, messages: list[dict], tools: list[dict]) -> tuple[dict, Usage]:
        """One function-calling turn. Returns the assistant message (may contain tool_calls)."""
        body = {"model": self._s.llm_model, "messages": messages, "temperature": self._s.llm_temperature,
                "tools": tools, "tool_choice": "auto"}
        started = time.perf_counter()
        resp = await self._http.post(
            f"{self._s.llm_base_url.rstrip('/')}/chat/completions", json=body, headers=self._headers()
        )
        if resp.status_code >= 400:
            raise LLMError(f"LLM call failed: {resp.status_code} {resp.text[:300]}")
        data = resp.json()
        usage = data.get("usage") or {}
        return data["choices"][0]["message"], Usage(
            prompt_tokens=usage.get("prompt_tokens"),
            completion_tokens=usage.get("completion_tokens"),
            latency_ms=int((time.perf_counter() - started) * 1000),
        )

    async def chat(self, messages: list[dict], json_mode: bool = True) -> tuple[str, Usage]:
        body: dict = {
            "model": self._s.llm_model,
            "messages": messages,
            "temperature": self._s.llm_temperature,
        }
        if json_mode:
            body["response_format"] = {"type": "json_object"}
        started = time.perf_counter()
        resp = await self._http.post(
            f"{self._s.llm_base_url.rstrip('/')}/chat/completions", json=body, headers=self._headers()
        )
        if resp.status_code >= 400:
            raise LLMError(f"LLM call failed: {resp.status_code} {resp.text[:300]}")
        data = resp.json()
        usage = data.get("usage") or {}
        return data["choices"][0]["message"]["content"], Usage(
            prompt_tokens=usage.get("prompt_tokens"),
            completion_tokens=usage.get("completion_tokens"),
            latency_ms=int((time.perf_counter() - started) * 1000),
        )

    async def chat_structured(self, system: str, user: str, schema: type[T], retries: int = 1) -> tuple[T, Usage]:
        """Ask for JSON that matches `schema`; on invalid output, send the error back once to self-repair."""
        schema_hint = json.dumps(schema.model_json_schema(), ensure_ascii=False)
        messages = [
            {"role": "system", "content": f"{system}\n\nReply with a single JSON object that matches this JSON schema:\n{schema_hint}"},
            {"role": "user", "content": user},
        ]
        total = Usage(prompt_tokens=0, completion_tokens=0)
        for attempt in range(retries + 1):
            content, usage = await self.chat(messages)
            total.latency_ms += usage.latency_ms
            total.prompt_tokens = (total.prompt_tokens or 0) + (usage.prompt_tokens or 0)
            total.completion_tokens = (total.completion_tokens or 0) + (usage.completion_tokens or 0)
            try:
                return schema.model_validate(extract_json(content)), total
            except (json.JSONDecodeError, ValidationError) as exc:
                if attempt == retries:
                    raise LLMError(f"Model returned invalid JSON after {retries + 1} attempts: {exc}") from exc
                messages += [
                    {"role": "assistant", "content": content},
                    {"role": "user", "content": f"Your JSON was invalid: {exc}. Return only the corrected JSON object."},
                ]
        raise AssertionError("unreachable")

    async def embed(self, texts: list[str]) -> list[list[float]]:
        resp = await self._http.post(
            f"{self._s.llm_base_url.rstrip('/')}/embeddings",
            json={"model": self._s.embedding_model, "input": texts},
            headers=self._headers(),
        )
        if resp.status_code >= 400:
            raise LLMError(f"Embedding call failed: {resp.status_code} {resp.text[:300]}")
        return [item["embedding"] for item in resp.json()["data"]]

    async def aclose(self) -> None:
        await self._http.aclose()
