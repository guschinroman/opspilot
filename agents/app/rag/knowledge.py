"""Loads markdown runbooks and splits them into sections (the retrieval chunks)."""
from __future__ import annotations

import re
from dataclasses import dataclass, field
from pathlib import Path

_CMD = re.compile(r"`([^`]+)`")


@dataclass
class Runbook:
    doc_id: str
    title: str
    tags: list[str]
    topic: str | None = None
    sections: dict[str, list[str]] = field(default_factory=dict)

    def bullets(self, section: str) -> list[str]:
        return self.sections.get(section.lower(), [])

    @property
    def text(self) -> str:
        parts = [self.title, " ".join(self.tags)]
        for name, lines in self.sections.items():
            parts.append(name)
            parts.extend(lines)
        return "\n".join(parts)


@dataclass
class Chunk:
    doc_id: str
    title: str
    section: str
    text: str


def split_command(bullet: str) -> tuple[str, str | None]:
    """'Purge the queue: `rabbitmqctl purge_queue x`' -> ('Purge the queue', 'rabbitmqctl purge_queue x')."""
    match = _CMD.search(bullet)
    if not match:
        return bullet.strip().rstrip("."), None
    title = bullet[: match.start()].rstrip(" :").strip() or bullet.strip()
    return title, match.group(1)


def parse_runbook(doc_id: str, text: str) -> Runbook:
    title, tags, topic, sections, current = doc_id, [], None, {}, None
    for raw in text.splitlines():
        line = raw.strip()
        if line.startswith("# "):
            title = line[2:].strip()
        elif line.lower().startswith("topic:"):
            topic = line.split(":", 1)[1].strip().lower() or None
        elif line.lower().startswith("tags:"):
            tags = [t.strip() for t in line.split(":", 1)[1].split(",") if t.strip()]
        elif line.startswith("## "):
            current = line[3:].strip().lower()
            sections[current] = []
        elif line.startswith("- ") and current:
            sections[current].append(line[2:].strip())
    return Runbook(doc_id=doc_id, title=title, tags=tags, topic=topic, sections=sections)


class KnowledgeBase:
    def __init__(self, runbooks: list[Runbook]):
        self.runbooks = {rb.doc_id: rb for rb in runbooks}

    @classmethod
    def from_dir(cls, path: Path) -> "KnowledgeBase":
        books = [parse_runbook(p.stem, p.read_text(encoding="utf-8")) for p in sorted(path.glob("*.md"))]
        if not books:
            raise FileNotFoundError(f"No runbooks found in {path}")
        return cls(books)

    def get(self, doc_id: str) -> Runbook | None:
        return self.runbooks.get(doc_id)

    def chunks(self) -> list[Chunk]:
        out = []
        for rb in self.runbooks.values():
            header = f"{rb.title}. Tags: {', '.join(rb.tags)}."
            for name, lines in rb.sections.items():
                out.append(Chunk(rb.doc_id, rb.title, name, f"{header}\n{name}: " + " ".join(lines)))
        return out
