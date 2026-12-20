"""Tool access for agents. Production path: an MCP server over Streamable HTTP.
Tests use an in-memory ToolBox with the same interface."""
from __future__ import annotations

import json
import time
from dataclasses import dataclass
from typing import Any, Protocol

from ..schemas import ToolCall


@dataclass
class ToolSpec:
    name: str
    description: str
    input_schema: dict

    def as_openai_tool(self) -> dict:
        return {"type": "function", "function": {"name": self.name, "description": self.description, "parameters": self.input_schema}}


class ToolSession(Protocol):
    async def list_tools(self) -> list[ToolSpec]: ...
    async def call(self, name: str, arguments: dict) -> tuple[Any, ToolCall]: ...


class ToolBox(Protocol):
    def session(self): ...  # async context manager yielding a ToolSession


def _preview(value: Any, limit: int = 300) -> str:
    text = value if isinstance(value, str) else json.dumps(value, ensure_ascii=False)
    return text if len(text) <= limit else text[:limit] + "..."


class McpToolSession:
    def __init__(self, client):
        self._client = client

    async def list_tools(self) -> list[ToolSpec]:
        result = await self._client.list_tools()
        return [ToolSpec(t.name, t.description or "", t.input_schema) for t in result.tools]

    async def call(self, name: str, arguments: dict) -> tuple[Any, ToolCall]:
        started = time.perf_counter()
        try:
            result = await self._client.call_tool(name, arguments)
            text = "".join(getattr(c, "text", "") for c in result.content)
            try:
                value: Any = json.loads(text)
            except json.JSONDecodeError:
                value = text
            ok = not result.is_error and not (isinstance(value, dict) and "error" in value)
        except Exception as exc:  # network or protocol error: report it to the model, don't crash the run
            value, ok = {"error": f"tool call failed: {exc}"}, False
        return value, ToolCall(tool=name, arguments=arguments, ok=ok,
                               duration_ms=int((time.perf_counter() - started) * 1000), result_preview=_preview(value))


class McpToolBox:
    def __init__(self, url: str):
        self.url = url

    def session(self):
        return _McpSessionContext(self.url)


class _McpSessionContext:
    def __init__(self, url: str):
        from mcp import Client  # imported lazily so the service starts without the MCP server

        self._client = Client(url)

    async def __aenter__(self) -> McpToolSession:
        await self._client.__aenter__()
        return McpToolSession(self._client)

    async def __aexit__(self, *exc):
        await self._client.__aexit__(*exc)


class InMemoryToolBox:
    """Tools as plain Python callables. Used in tests and for local experiments."""

    def __init__(self, tools: dict[str, tuple[str, dict, Any]]):
        self.tools = tools  # name -> (description, input_schema, fn(**args))

    def session(self):
        box = self

        class _Ctx:
            async def __aenter__(self):
                return _InMemorySession(box)

            async def __aexit__(self, *exc):
                return None

        return _Ctx()


class _InMemorySession:
    def __init__(self, box: InMemoryToolBox):
        self.box = box

    async def list_tools(self) -> list[ToolSpec]:
        return [ToolSpec(n, d, s) for n, (d, s, _) in self.box.tools.items()]

    async def call(self, name: str, arguments: dict) -> tuple[Any, ToolCall]:
        started = time.perf_counter()
        if name not in self.box.tools:
            value, ok = {"error": f"unknown tool {name}"}, False
        else:
            value = self.box.tools[name][2](**arguments)
            ok = not (isinstance(value, dict) and "error" in value)
        return value, ToolCall(tool=name, arguments=arguments, ok=ok,
                               duration_ms=int((time.perf_counter() - started) * 1000), result_preview=_preview(value))
