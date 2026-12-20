"""RPC over a real RabbitMQ broker. Set RABBITMQ_URL to run it (CI uses a service container)."""
import asyncio
import json
import os
import uuid

import pytest

from app.agents import PlannerAgent
from app.config import Settings
from app.main import build_deps

from .conftest import QUEUE_INCIDENT

URL = os.environ.get("RABBITMQ_URL")
pytestmark = pytest.mark.skipif(not URL, reason="RABBITMQ_URL not set")


async def test_planner_answers_over_rabbitmq():
    import aio_pika

    from app.messaging import AgentConsumer, queue_name

    deps = build_deps(Settings(llm_provider="mock"))
    consumer = AgentConsumer(URL, {"planner": PlannerAgent(deps)} | {n: None for n in ("researcher", "investigator", "responder", "reviewer")})
    await consumer.start()
    conn = await aio_pika.connect_robust(URL)
    try:
        channel = await conn.channel()
        reply_queue = await channel.declare_queue(exclusive=True)
        correlation_id = uuid.uuid4().hex
        await channel.default_exchange.publish(
            aio_pika.Message(body=json.dumps({"incident": QUEUE_INCIDENT}).encode(), correlation_id=correlation_id,
                             reply_to=reply_queue.name),
            routing_key=queue_name("planner"),
        )
        message = await asyncio.wait_for(_first(reply_queue), timeout=10)
        assert message.correlation_id == correlation_id
        assert message.headers["status"] == "ok"
        assert json.loads(message.body)["hypotheses"][0].startswith("Consumers cannot keep up")

        await channel.default_exchange.publish(
            aio_pika.Message(body=b'{"incident": {"title": "x"}}', correlation_id="bad", reply_to=reply_queue.name),
            routing_key=queue_name("planner"),
        )
        bad = await asyncio.wait_for(_first(reply_queue), timeout=10)
        assert bad.headers["status"] == "error"
    finally:
        await conn.close()
        await consumer.stop()


async def _first(queue):
    async with queue.iterator() as it:
        async for message in it:
            await message.ack()
            return message
