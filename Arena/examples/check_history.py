"""Offline owner-side memory tests. No model, private user file or network dependency."""
from pathlib import Path
import json
import tempfile
from template import MemoryStore


def row(match, text):
    return {"matchId": match, "text": text, "tags": [], "ts": 0}


with tempfile.TemporaryDirectory(prefix="arena-history-") as d:
    profile = dict(project="one", id="a", model="fixed", root=d, maxEntries=2, name="Owner")
    store = MemoryStore(profile)
    assert store.history() == []
    assert store.write_once("game1", lambda _: [row("game1", "一条")])
    assert not store.write_once("game1", lambda _: 1 / 0)
    assert store.write_change("game1", "append", lambda a: a + [row("game1", "二条")], "附加原文\n第二行")
    assert not store.write_change("game1", "append", lambda _: 1 / 0)
    assert store.write_change("game1", "revise", lambda a: [row("game1", "改过的一条"), a[1]], "修订")
    assert store.write_change("game1", "remove", lambda a: a[:1], "删减")
    store = MemoryStore(profile)
    assert store.write_once("game2", lambda _: [])
    assert store.load() == []
    history = store.history()
    assert len(history) == 5 and history[-1]["before"]["entries"] == []
    assert history[0]["before"]["entries"][0]["text"] == "改过的一条"
    assert history[-2]["review"] == "附加原文\n第二行"
    assert all(a["before"] == b["after"] for a, b in zip(history, history[1:]))
    assert history[0]["after"]["entries"] == []
    assert not store.write_once("game1", lambda _: 1 / 0)
    for change in [dict(project="two"), dict(id="b"), dict(model="new")]:
        other = MemoryStore(dict(profile, **change))
        assert other.history() == [] and other.load() == []
    print("PASS revision chain, two matches, same-match edits, empty start, clear, restart, isolation")

    original = Path(store.file).read_bytes()
    saved = store._atomic
    for mode in ["backup", "replace"]:
        def failure(path, payload):
            if (path == store.file) == (mode == "replace"):
                raise OSError("injected failure")
            saved(path, payload)
        store._atomic = failure
        try:
            store.write_once("game3", lambda _: [row("game3", "not committed")])
            assert False
        except OSError:
            pass
        assert Path(store.file).read_bytes() == original and len(store.history()) == 5
    store._atomic = saved
    assert store.write_once("game3", lambda _: [row("game3", "<script> & 个人笔记")])
    view = Path(store.write_view()).read_text(encoding="utf8")
    assert "&lt;script&gt;" in view and "<script>" not in view and "附加原文\n第二行" in view
    # A duplicate must still be rejected when the bounded active index no longer contains it.
    current = json.loads(Path(store.file).read_text(encoding="utf8"))
    current["processed"] = ["different"]
    Path(store.file).write_text(json.dumps(current), encoding="utf8")
    assert not MemoryStore(profile).write_once("game1", lambda _: 1 / 0)
    print("PASS archive and commit failure, recovery, escaped viewer, dedup beyond active entries")
