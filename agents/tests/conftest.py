import pytest
from fastapi.testclient import TestClient

from app.config import Settings
from app.main import build_deps, create_app

from .fake_infra import fake_toolbox

QUEUE_INCIDENT = {
    "title": "Orders queue keeps growing",
    "description": "RabbitMQ queue order-events has 250k ready messages and keeps growing. "
                   "Consumers are connected but the ack rate is near zero.",
    "service": "order-processor",
    "severity": "high",
}


@pytest.fixture
def mock_settings() -> Settings:
    return Settings(llm_provider="mock")


CHECKOUT_INCIDENT = {
    "title": "Checkout returns 502",
    "description": "8% 502 errors on checkout, connection pool timeouts in the logs. Did the last release break it?",
    "service": "checkout-api",
    "severity": "critical",
}


def deps_with_fake_tools(settings):
    deps = build_deps(settings)
    deps.toolbox = fake_toolbox()
    return deps


@pytest.fixture
def client(mock_settings):
    with TestClient(create_app(mock_settings, deps_factory=deps_with_fake_tools)) as c:
        yield c


@pytest.fixture
def client_without_tools(mock_settings):
    with TestClient(create_app(mock_settings)) as c:
        yield c
