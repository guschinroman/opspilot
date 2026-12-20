"""RabbitMQ transport for the agents: one durable queue per agent, request/reply with the
caller's reply_to and correlation_id. Runs next to the HTTP API inside the same process."""
from __future__ import annotations

import asyncio
import json
import logging

import aio_pika
from pydantic import BaseModel, ValidationError

from .llm import LLMError
from .schemas import InvestigatorRequest, PlannerRequest, ResearcherRequest, ResponderRequest, ReviewerRequest

log = logging.getLogger("agents.rabbitmq")

REQUEST_MODELS: dict[str, type[BaseModel]] = {
    "planner": PlannerRequest,
    "researcher": ResearcherRequest,
    "investigator": InvestigatorRequest,
    "responder": ResponderRequest,
    "reviewer": ReviewerRequest,
}


def queue_name(agent: str) -> str:
    return f"opspilot.agents.{agent}"


class AgentConsumer:
    def __init__(self, url: str, agents: dict, prefetch: int = 4):
        self.url, self.agents, self.prefetch = url, agents, prefetch
        self._connection: aio_pika.abc.AbstractRobustConnection | None = None

    async def start(self) -> None:
        self._connection = await self._connect()
        channel = await self._connection.channel()
        await channel.set_qos(prefetch_count=self.prefetch)
        for name in REQUEST_MODELS:
            queue = await channel.declare_queue(queue_name(name), durable=True)
            await queue.consume(self._handler(name, channel))
        log.info("consuming %d agent queues on RabbitMQ", len(REQUEST_MODELS))

    async def _connect(self):
        for attempt in range(1, 31):
            try:
                return await aio_pika.connect_robust(self.url, client_properties={"connection_name": "opspilot-agents"})
            except Exception as exc:  # broker still starting
                log.warning("RabbitMQ not reachable yet (attempt %d): %s", attempt, exc)
                await asyncio.sleep(min(attempt, 5))
        raise RuntimeError("RabbitMQ unreachable")

    def _handler(self, name: str, channel: aio_pika.abc.AbstractChannel):
        model = REQUEST_MODELS[name]

        async def handle(message: aio_pika.abc.AbstractIncomingMessage) -> None:
            async with message.process(requeue=False):  # ack when done; a crash here does not loop forever
                status, body = "ok", b""
                try:
                    request = model.model_validate_json(message.body)
                    result = await self.agents[name].run(request)
                    body = result.model_dump_json().encode()
                except ValidationError as exc:
                    status, body = "error", json.dumps({"error": "invalid request", "detail": exc.errors()[:3]}, default=str).encode()
                except LLMError as exc:
                    status, body = "error", json.dumps({"error": "llm_error", "detail": str(exc)}).encode()
                except Exception as exc:
                    log.exception("agent %s failed", name)
                    status, body = "error", json.dumps({"error": type(exc).__name__, "detail": str(exc)}).encode()
                if message.reply_to:
                    await channel.default_exchange.publish(
                        aio_pika.Message(body=body, content_type="application/json",
                                         correlation_id=message.correlation_id, headers={"status": status}),
                        routing_key=message.reply_to,
                    )

        return handle

    async def stop(self) -> None:
        if self._connection:
            await self._connection.close()
