"""A tiny in-memory stand-in for the .NET MCP server, with the same tool names and result shapes."""
from app.tools.toolbox import InMemoryToolBox

SERVICES = [{"name": "order-processor", "team": "orders", "health": "degraded"},
            {"name": "checkout-api", "team": "payments", "health": "degraded"},
            {"name": "notification-service", "team": "platform", "health": "healthy"}]


def _metrics(service, metric=None):
    data = {
        "order-processor": [{"name": "error_rate_pct", "unit": "%", "current": 31, "hour_ago": 0.1, "changed_minutes_ago": 55}],
        "checkout-api": [{"name": "db_active_connections", "unit": "count", "current": 100, "hour_ago": 35, "changed_minutes_ago": 40}],
    }
    data["notification-service"] = [{"name": "error_rate_pct", "unit": "%", "current": 0.05, "hour_ago": 0.05, "changed_minutes_ago": None}]
    if service not in data:
        return {"error": f"Unknown service '{service}'."}
    return {"service": service, "metrics": data[service]}


def _deploys(service, hours=24):
    deploys = {"order-processor": [{"minutes_ago": 55, "version": "2.14.0", "author": "ci", "summary": "Order contracts v3"}],
               "checkout-api": [], "notification-service": []}
    last = {"order-processor": 55, "checkout-api": 4320, "notification-service": 4320}
    return {"service": service, "deploys": deploys.get(service, []), "last_deploy_minutes_ago": last.get(service)}


def _logs(service, query=None, level=None):
    lines = {"order-processor": [{"minutes_ago": 2, "level": "ERROR", "message": "Failed to handle message OrderCreated: JsonException"}],
             "checkout-api": [{"minutes_ago": 3, "level": "ERROR", "message": "The connection pool has been exhausted"}]}
    return {"service": service, "lines": lines.get(service, [])}


def _queues(name=None):
    return [{"queue": "order-events", "consumer_service": "order-processor", "consumers": 4, "ready_messages": 250000,
             "ready_messages_hour_ago": 300, "publish_rate": 1200, "ack_rate": 0, "redelivered_last_5_min": 9800}]


def _db(service):
    return {"service": service, "max_connections": 100, "active": 37, "idle": 0, "idle_in_transaction": 63,
            "used_pct": 100.0, "oldest_transaction_minutes": 41, "longest_query": "UPDATE carts ..."}


def fake_toolbox() -> InMemoryToolBox:
    obj = {"type": "object", "properties": {"service": {"type": "string"}}}
    return InMemoryToolBox({
        "list_services": ("List services", {"type": "object", "properties": {}}, lambda: SERVICES),
        "get_metrics": ("Metrics", obj, _metrics),
        "get_recent_deploys": ("Deploys", obj, _deploys),
        "search_logs": ("Logs", obj, _logs),
        "get_queue_stats": ("Queues", {"type": "object", "properties": {"name": {"type": "string"}}}, _queues),
        "get_db_connections": ("DB", obj, _db),
    })
