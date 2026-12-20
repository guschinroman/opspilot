"""Incident topics shared by the offline heuristics of several agents.
topic -> (keyword pattern, hypothesis, knowledge-base query)"""
import re

TOPICS: dict[str, tuple[str, str, str]] = {
    "queue": (r"\bqueues?\b(?! up)|backlog|rabbit|consumer|\blag\b|messages", "Consumers cannot keep up with the message queue", "queue backlog consumers"),
    "cpu": (r"\bcpu\b|load average|throttl|thread pool|starvation|saturat", "CPU saturation on the application hosts", "high cpu load saturation"),
    "memory": (r"memory|oom|\b137\b|leak|heap|restart", "Memory leak that leads to OOM kills", "memory oom restart leak"),
    "disk": (r"disk|no space|storage|inode", "The disk is full", "disk full no space"),
    "db": (r"database|postgres|connection pool|\bpool\b|\bsql\b", "Database connection pool exhaustion", "database connection pool timeout"),
    "http": (r"\b5\d\d\b|5xx|error rate|gateway|upstream", "Upstream failures behind the gateway", "http 5xx upstream errors"),
    "tls": (r"cert|tls|ssl|handshake", "An expired or invalid TLS certificate", "tls certificate expiry"),
    "deploy": (r"deploy|release|rollout|new version", "A regression introduced by a recent deploy", "deploy rollback regression"),
}


# Symptoms, not causes: they rank after any specific topic that matched.
GENERIC = ("http", "deploy")


def topics_in(text: str) -> list[str]:
    """Topics mentioned in the text, strongest first: more keyword hits first, generic symptoms last."""
    lowered = text.lower()
    hits = {t: len(re.findall(pattern, lowered)) for t, (pattern, _, _) in TOPICS.items()}
    order = list(TOPICS)
    found = [t for t in order if hits[t] > 0]
    return sorted(found, key=lambda t: (t in GENERIC, -hits[t], order.index(t)))


def topic_of_hypothesis(hypothesis: str) -> str | None:
    for topic, (_, h, _) in TOPICS.items():
        if h.lower() == hypothesis.lower():
            return topic
    found = topics_in(hypothesis)
    return found[0] if found else None
