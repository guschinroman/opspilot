from app.config import Settings
from app.rag.knowledge import KnowledgeBase, parse_runbook, split_command


def test_parse_runbook_sections():
    rb = parse_runbook("x", "# Title\n\nTags: a, b\n\n## Mitigation\n- Do it: `cmd --flag`\n- Other\n\n## Rollback\n- Undo")
    assert rb.title == "Title"
    assert rb.tags == ["a", "b"]
    assert rb.bullets("mitigation") == ["Do it: `cmd --flag`", "Other"]
    assert rb.bullets("Rollback") == ["Undo"]


def test_split_command():
    assert split_command("Purge the queue: `rabbitmqctl purge_queue q`") == ("Purge the queue", "rabbitmqctl purge_queue q")
    assert split_command("Freeze deploys.") == ("Freeze deploys", None)


def test_bundled_runbooks_load_and_have_core_sections():
    kb = KnowledgeBase.from_dir(Settings().knowledge_dir)
    assert len(kb.runbooks) >= 8
    for rb in kb.runbooks.values():
        for section in ("symptoms", "diagnosis", "mitigation", "rollback", "verification"):
            assert rb.bullets(section), f"{rb.doc_id} misses {section}"
