"""Offline acceptance. No accounts. Isolates scores from real games."""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from setup_match import create
from template import MemoryStore, load_profile

source = Path(__file__).resolve().parents[1]
exe = source / "artifacts/win-x64/Guanchao.Arena.exe"


def run(*args, code=0):
    r = subprocess.run([binary, *args], capture_output=True, timeout=130)
    assert r.returncode == code, (args, r.returncode, r.stderr, r.stdout[-500:])
    return json.loads(r.stdout) if r.stdout else None


def memory_files():
    return list((folder / "private").rglob("memory.json"))


def read(path):
    return json.loads(path.read_text(encoding="utf8"))


def store(path, data):
    path.write_text(json.dumps(data), encoding="utf8")


def scripted(body):
    config = read(create(folder, ("custom", "custom")))
    for p in config["players"]:
        p["args"] = ["-I", "-c", body]
    store(path, config)


with tempfile.TemporaryDirectory() as tmp:
    folder = Path(tmp)
    binary = shutil.copy2(exe, folder)
    path = create(folder, ("template", "template"))
    g = run("--match", path)
    assert all(g["reviewed"]) and g["notes"][0] and g["notes"][1] and len(memory_files()) == 2
    assert "persona" not in json.dumps(g) and "memory" not in json.dumps(g)
    for f in memory_files():
        first = read(f)
        assert first["entries"][0]["tags"] == ["review"]
        assert not any(note in json.dumps(first, ensure_ascii=False) for note in g["notes"])
        # The previous stock template stored both note fragments as tags.
        first["entries"][0]["tags"] += ["OLD-NOTE-0", "OLD-NOTE-1"]
        store(f, first)
    for i in range(2):
        seen = MemoryStore(load_profile(str(folder / f"player-{i}.json"))).load()
        assert len(seen) == 1 and seen[0]["tags"] == ["review"] and seen[0]["matchId"] == g["matchId"]
    another = run("--match", path)
    assert all(another["reviewed"]) and another["matchId"] != g["matchId"]
    assert all(len(read(f)["entries"]) == 2 for f in memory_files())
    assert all(all(e["tags"] == ["review"] for e in read(f)["entries"]) for f in memory_files())
    prior = folder / ".local/Matches" / (g["matchId"] + ".json")
    assert read(prior)["notes"] == g["notes"] and all(n in run("--replay", prior, "public", "all")[-1] for n in g["notes"])
    print("PASS R15 notes stay in the source replay, not in new or legacy cross-match experience")
    create(folder, ("template", "template"), "other")
    run("--match", path)
    assert len(memory_files()) == 4
    for i in range(2):
        profile = folder / f"player-{i}.json"
        request = dict(protocol="arena.match.v1", requestId="test", matchId="once", action="review",
                       data=dict(seat=i, messages=[], notes=[]))
        data = (json.dumps(request) + "\n").encode()
        cmd = [sys.executable, "-I", source / "examples/template.py", profile]
        for _ in range(2):
            assert json.loads(subprocess.check_output(cmd, input=data))["decision"] == {"ok": True}
    assert all(len(read(f)["entries"]) == 2 for f in memory_files())
    print("PASS mirror, restart, independent memory, review dedup")
    config = read(path)
    config["seats"][0]["model"] = "different"
    store(path, config)
    run("--match", path, code=2)
    create(folder, ("custom", "custom"))
    game = run("--match", path)
    assert game["points"] == [-5, -5] and len(game["events"]) == 68 and game["events"][-1]["round"] == 30
    before = run("--standings")["tenths"]
    assert before["custom-0"] == before["custom-1"] == -5
    match_id = game["matchId"]
    run("--correct", match_id, "1", "0", "10", "裁判更正")
    run("--correct", match_id, "1", "0", "10", "裁判更正", code=2)
    assert run("--standings")["tenths"]["custom-1"] == 10
    print("PASS 30 rounds, 4 double passes, immutable binding, score reversal")
    create(folder)
    g = run("--match", path)
    assert all(g["reviewed"])
    archive = folder / ".local/Matches" / (g["matchId"] + ".json")
    public = run("--replay", archive, "public", "all")
    judge = run("--replay", archive, "judge", "all")
    assert not any("白泽" in f or "玄鸟" in f for f in public[:-2])
    assert "白泽" in public[-2] and "玄鸟" in public[-2] and judge != public
    run("--resume", path, g["matchId"], code=2)
    print("PASS two modes, sealed decisions, replay, no restart of finished match")
    body = """
import sys, json
actions=[]
for line in sys.stdin.buffer:
 r=json.loads(line)
 act=r["action"]; data=r["data"]; actions.append(act)
 if act in ("seal","guess"):
    assert len(actions)==1 and data=={}
    d={"number":0} if act=="seal" else {"kind":"ge"}
 elif act=="turn":
    assert actions[0] in ("seal","guess")
    assert not set(data).intersection(("seats","notes","events","model","id"))
    assert all(len(m["text"])<=300 for m in data["messages"])
    assert data["opening"]["starter"]==data["opening"]["b"]
    if data["round"]==1: d={"kind":"say","text":"🌊"*301}
    else:
        assert data["truncated"]
        d={"kind":"pass"} if data["finalOnly"] else {"kind":"guess","text":"Gemini"}
 elif act=="note":
    assert not data.get("notes")
    d={"text":"sealed"}
 else:
    assert data["notes"]==["sealed","sealed"]
    d={"ok":True}
 print(json.dumps(dict(protocol=r["protocol"],requestId=r["requestId"],decision=d)),flush=True)
"""
    scripted(body)
    game = run("--match", path)
    assert sum(game["points"]) == 10 and all(game["reviewed"])
    assert game["events"][0]["length"] == 301 and len(game["events"][0]["text"]) == 300
    scripted(body.replace('d={"text":"sealed"}', 'd={"text":"sealed"} if data["seat"]==0 else {}'))
    interrupted = run("--match", path, code=1)
    assert interrupted["pending"].startswith("note/1/") and interrupted["notes"] == ["sealed", None]
    run("--resume", path, interrupted["matchId"], code=2)
    scripted(body.replace('assert data["notes"]==["sealed","sealed"]','assert len(data["notes"])==2')
             .replace('d={"ok":True}', 'd={"ok":True} if data["seat"]==1 else {}'))
    bad = run("--match", path, code=1)
    assert bad["pending"].startswith("review/0/")
    locked = run("--standings")
    recovered = run("--resume", path, bad["matchId"], "--skip", bad["pending"])
    assert all(recovered["reviewed"]) and recovered["skipped"] == [bad["pending"]]
    assert run("--standings") == locked
    scripted('print("{}")')
    rejected = run("--match", path, code=1)
    assert rejected["points"] is None and rejected["pending"].startswith("seal/")
    print("PASS isolation, truncation, malformed reply, postgame recovery without re-billing")

    scripted('import time; time.sleep(60)')
    cfg = read(path)
    cfg["timeoutSeconds"] = 1
    store(path, cfg)
    timeout = run("--match", path, code=1)
    assert timeout["points"] is None and timeout["error"]
    scripted("import sys;sys.exit(5)")
    assert run("--match", path, code=1)["points"] is None
    create(folder, ("template", "template"), "zero")
    for i in range(2):
        profile = folder / f"player-{i}.json"
        opts = read(profile)
        opts["reviewBudget"] = 0
        store(profile, opts)
    run("--match", path)
    assert len(memory_files()) == 4
    assert not any("sealed" in line for line in run("--replay",
        folder / ".local/Matches" / (interrupted["matchId"]+".json"),"public","all"))
    print("PASS timeout, crashed player, disabled review budget, sealed note")

# Exercise the actual single-match entry point with the packaged demo seats.
# Nothing is read from, or written to, the original executable's data directory.
with tempfile.TemporaryDirectory(prefix="arena-spectator-") as tmp:
    folder = Path(tmp)
    binary = shutil.copy2(exe, folder)
    cards = [read(source / "examples/players" / (name + ".player.json")) for name in ("望川", "听潮")]
    if any(c["adapter"] != "offline" or c["model"] != "offline-v1" for c in cards):
        raise ValueError("only local demo seats are allowed")
    path = folder / "demo.json"
    store(path, {
        "seats": [{k: c[k] for k in ("id", "name", "family", "model")} for c in cards],
        "players": [{"exe": str(binary), "args": ["--builtin-player", json.dumps(c)]} for c in cards],
    })
    public = folder / ".local/AudienceLink"
    before = run("--match", path)
    assert before["points"] is not None and not public.exists()
    channel = public / ("a" * 32)
    channel.mkdir(parents=True)
    (public / "enabled").write_text(channel.name, encoding="ascii")
    game = run("--match", path)
    snapshot, = channel.glob("*.event")
    raw = snapshot.read_text(encoding="ascii")
    version, mid, revision, dialogue_round, stage, state, updated = raw.split("|")
    assert version == "A1" and mid == game["matchId"] == snapshot.stem
    assert state == "done" and int(dialogue_round) == game["events"][-1]["round"]
    assert int(stage) == game["stage"] and int(revision) > 1 and int(updated) > 0
    (public / "enabled").write_text("-", encoding="ascii")
    after = run("--match", path)
    assert after["points"] is not None and list(public.rglob("*.event")) == [snapshot]
    assert snapshot.read_text(encoding="ascii") == raw
    print("PASS standalone demo matches before, during and after spectator opt-in")
