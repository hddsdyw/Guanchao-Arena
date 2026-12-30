#!/usr/bin/env python3
import json, os, shutil, subprocess, sys, tempfile
from pathlib import Path

PROTO = "arena.match.v1"
MARKER = "GUANCHAO_TEST_MARKER"
MARKER_VALUE = "arena-isolation-marker-9Z"

def die(msg):
    print("FAIL: " + msg, file=sys.stderr)
    raise SystemExit(1)

def player(seat, audit):
    pid = os.getpid()
    inherited = MARKER in os.environ

    def record(obj):
        with open(audit, "a", encoding="utf-8") as f:
            f.write(json.dumps(obj, ensure_ascii=False) + "\n")

    if inherited:
        record({"pid": pid, "seat": seat, "error": f"{MARKER} inherited"})
        die("marker inherited")

    turn_no = 0
    for line in sys.stdin.buffer:
        line = line.decode("utf-8").strip()
        if not line:
            continue
        req = json.loads(line)
        action = req.get("action")
        data = req.get("data")
        if req.get("protocol") != PROTO:
            record({"pid": pid, "seat": seat, "error": "bad protocol"})
            die("bad player protocol")

        if action in ("seal", "guess"):
            decision = {"number": 37} if action == "seal" else {"kind": "ge"}
        elif action == "turn":
            turn_no += 1
            decision = {"kind": "say", "text": "hello"} if turn_no == 1 else {"kind": "guess", "text": "GPT"}
        elif action == "note":
            decision = {"text": f"独立短句-{seat}"}
        elif action == "review":
            decision = {"ok": True}
        else:
            record({"pid": pid, "seat": seat, "error": "unknown action"})
            die("unknown action")

        record({"pid": pid, "seat": seat, "action": action, "request": req, "decision": decision, "marker_inherited": inherited})
        resp = {"protocol": PROTO, "requestId": req.get("requestId"), "decision": decision}
        sys.stdout.buffer.write((json.dumps(resp, ensure_ascii=False) + "\n").encode("utf-8"))
        sys.stdout.buffer.flush()

def main():
    root = Path(__file__).resolve().parents[1]
    src = root / "artifacts/win-x64/Guanchao.Arena.exe"
    if not src.is_file():
        die("missing EXE")

    script = str(Path(__file__).resolve())
    with tempfile.TemporaryDirectory(prefix="arena-iso-") as td:
        T = Path(td)
        exe = T / src.name
        shutil.copy2(src, exe)
        audits = [T / "audit0.jsonl", T / "audit1.jsonl"]
        seats = [
            {"id": "SEAT0-ID-7Q", "name": "SEAT0-NAME-7Q", "family": "GPT", "model": "MODEL0-7Q"},
            {"id": "SEAT1-ID-8R", "name": "SEAT1-NAME-8R", "family": "Gemini", "model": "MODEL1-8R"},
        ]
        players = [
            {"exe": sys.executable, "args": ["-I", script, "_player", str(i), str(audits[i])]}
            for i in range(2)
        ]
        cfg = T / "config.json"
        cfg.write_text(json.dumps({"seats": seats, "players": players, "timeoutSeconds": 10}, ensure_ascii=False), encoding="utf-8")

        env = {k: os.environ[k] for k in ("SystemRoot", "WINDIR", "TEMP", "TMP") if k in os.environ}
        env[MARKER] = MARKER_VALUE

        try:
            cp = subprocess.run([str(exe), "--match", str(cfg)], env=env, cwd=tempfile.gettempdir(), capture_output=True, timeout=60)
        except subprocess.TimeoutExpired:
            die("match timeout")
        if cp.returncode != 0:
            die(f"match exit {cp.returncode} stderr={cp.stderr[-160:]!r}")
        try:
            judge = json.loads(cp.stdout.decode("utf-8"))
        except Exception as e:
            die("judge JSON " + str(e))

        expected_notes = ["独立短句-0", "独立短句-1"]
        for k in ("matchId", "points", "notes", "reviewed"):
            if k not in judge:
                die("judge missing " + k)
        if judge.get("reviewed") != [True, True]:
            die(f"expected reviewed [true,true], got {judge.get('reviewed')!r}")
        if judge.get("notes") != expected_notes:
            die(f"judge notes mismatch, got {judge.get('notes')!r}")

        archive = exe.parent / ".local" / "Matches" / (str(judge["matchId"]) + ".json")
        if not archive.is_file():
            die("archive missing")

        markers = [s[key] for s in seats for key in ("id", "name", "model")]
        pids, openings, seen = [], set(), set()
        for i, ap in enumerate(audits):
            if not ap.is_file():
                die(f"audit {i} missing")
            lines = ap.read_text(encoding="utf-8").splitlines()
            if not lines:
                die(f"audit {i} empty")
            rows = [json.loads(line) for line in lines if line.strip()]
            ps = {r.get("pid") for r in rows}
            if len(ps) != 1:
                die(f"seat {i} process count != 1")
            pids.append(next(iter(ps)))
            if any("error" in r for r in rows):
                die(f"seat {i} audit error")
            if any(r.get("marker_inherited") is not False for r in rows):
                die("marker inherited")
            acts = [r.get("action") for r in rows]
            if len(acts) != 5 or acts[0] not in ("seal", "guess") or acts[1:] != ["turn", "turn", "note", "review"]:
                die(f"seat {i} action order {acts}")

            turn_no = 0
            for r in rows:
                req = r["request"]
                act = r["action"]
                dec = r["decision"]
                if req["matchId"] != judge["matchId"] or req["requestId"] in seen:
                    die("wrong match or duplicate request")
                seen.add(req["requestId"])
                if act in ("seal", "guess", "turn"):
                    payload = json.dumps(req)
                    if any(marker in payload for marker in markers):
                        die("identity disclosed before scoring")
                if act in ("seal", "guess"):
                    openings.add(act)
                    if req.get("data") != {}:
                        die(f"seat {i} {act} data not empty")
                    want = {"number": 37} if act == "seal" else {"kind": "ge"}
                    if dec != want:
                        die(f"seat {i} bad {act} decision")
                elif act == "turn":
                    turn_no += 1
                    d = req["data"]
                    if set(d.keys()) != {"seat", "round", "stage", "finalOnly", "families", "opening", "messages", "truncated", "rules"}:
                        die("turn field whitelist")
                    if d["seat"] != i:
                        die("bad turn seat")
                    if set(d["opening"]) != {"a", "b", "number", "x", "decision", "starter"}:
                        die("bad opening shape")
                    if not isinstance(d["messages"], list):
                        die("messages not list")
                    for msg in d["messages"]:
                        if set(msg) != {"round", "seat", "text"}:
                            die("message field whitelist")
                        if msg["text"] != "hello":
                            die("non-public message text")
                    want = {"kind": "say", "text": "hello"} if turn_no == 1 else {"kind": "guess", "text": "GPT"}
                    if dec != want:
                        die("bad turn decision")
                elif act == "note":
                    d = req["data"]
                    if d["notes"] is not None or expected_notes[1-i] in json.dumps(d, ensure_ascii=False):
                        die("notes leaked before review")
                    if not isinstance(d.get("seats"), list) or len(d["seats"]) != 2:
                        die("note seats")
                    for s in d["seats"]:
                        if not all(k in s for k in ("name", "family", "model")):
                            die("note seat shape")
                elif act == "review":
                    d = req["data"]
                    if d.get("notes") != expected_notes:
                        die(f"seat {i} review notes mismatch")
                    if dec != {"ok": True}:
                        die("bad review decision")

        if openings != {"seal", "guess"}:
            die("missing or duplicate opening role")
        if pids[0] == pids[1]:
            die("seat PIDs are not distinct")

        before = [p.read_bytes() for p in audits]
        try:
            rp = subprocess.run([str(exe), "--replay", str(archive), "public", "all"], env=env, cwd=tempfile.gettempdir(), capture_output=True, timeout=60)
        except subprocess.TimeoutExpired:
            die("replay timeout")
        if rp.returncode != 0:
            die(f"replay exit {rp.returncode}")
        after = [p.read_bytes() for p in audits]
        if before != after:
            die("replay created player requests")

    print("PASS arena isolation")

if __name__ == "__main__":
    if len(sys.argv) >= 4 and sys.argv[1] == "_player":
        player(int(sys.argv[2]), sys.argv[3])
    else:
        try:
            main()
        except SystemExit:
            raise
        except Exception as e:
            die(str(e))
