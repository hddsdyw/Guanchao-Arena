"""Offline multi-process acceptance for G40.2 league concurrency, locking and budget isolation."""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading

source = Path(__file__).resolve().parents[1]
exe = source / "artifacts/win-x64/Guanchao.Arena.exe"

FAST_PLAYER = """
import json, sys
for line in sys.stdin.buffer:
    req = json.loads(line)
    act = req["action"]
    data = req["data"]
    if act == "seal":
        d = {"number": 50}
    elif act == "guess":
        d = {"kind": "ge"}
    elif act == "turn":
        d = {"kind": "guess", "text": data["families"][0]}
    elif act == "note":
        d = {"text": "gg"}
    else:
        d = {"ok": True}
    print(json.dumps({"protocol": req["protocol"], "requestId": req["requestId"], "decision": d}), flush=True)
"""


def seat(sid, name, family, model):
    return {"id": sid, "name": name, "family": family, "model": model}


def standard_seats():
    return [
        seat("gpt-a", "GPT-甲", "GPT", "gpt-demo"),
        seat("gpt-b", "GPT-乙", "GPT", "gpt-demo"),
        seat("gem-a", "Gemini-甲", "Gemini", "gem-demo"),
        seat("gem-b", "Gemini-乙", "Gemini", "gem-demo"),
        seat("cld-a", "Claude-甲", "Claude", "cld-demo"),
        seat("cld-b", "Claude-乙", "Claude", "cld-demo"),
    ]


def fast_launch():
    return {"exe": sys.executable, "args": ["-I", "-c", FAST_PLAYER]}


def run(binary, *args, code=0):
    r = subprocess.run([str(binary), *args], capture_output=True, timeout=120)
    assert r.returncode == code, (args, r.returncode, r.stderr, r.stdout[-500:])
    return json.loads(r.stdout) if r.stdout and code in (0, 1) else None


with tempfile.TemporaryDirectory() as tmp:
    # 1. Full 5-round 15-match league via --league
    f1 = Path(tmp) / "full"
    f1.mkdir()
    b1 = shutil.copy2(exe, f1)
    audience = f1 / ".local/AudienceLink" / ("b" * 32)
    audience.mkdir(parents=True)
    (audience.parent / "enabled").write_text(audience.name, encoding="ascii")
    seats = standard_seats()
    cfg1 = f1 / "league.json"
    cfg1.write_text(json.dumps({
        "seats": seats,
        "players": [fast_launch() for _ in range(6)],
        "requireThreeMirrors": True,
        "maxConcurrency": 2,
    }, ensure_ascii=False), encoding="utf8")
    res = run(b1, "--league", str(cfg1), code=0)
    assert res["protocol"] == "arena.league.run.v1"
    assert not res["hasErrors"] and len(res["fixtures"]) == 15
    assert not list(audience.iterdir()), "league matches appeared in the single-match spectator feed"
    assert res["schedule"]["familyMirrorMatches"] == 3
    assert res["peakActiveCalls"] <= 2
    expected = {}
    for fx in res["fixtures"]:
        sched_fx = res["schedule"]["rounds"][fx["scheduleRound"] - 1]["fixtures"][fx["slot"] - 1]
        for i in range(2):
            sid = sched_fx["seats"][i]["id"]
            expected[sid] = expected.get(sid, 0) + fx["points"][i]
    standings = run(b1, "--standings")["tenths"]
    assert standings == expected, (standings, expected)

    # 2. Cross-process concurrent --match + --standings polling
    f2 = Path(tmp) / "parallel"
    f2.mkdir()
    b2 = shutil.copy2(exe, f2)
    mcfg1 = f2 / "m1.json"
    mcfg2 = f2 / "m2.json"
    mcfg1.write_text(json.dumps({"seats": seats[0:2], "players": [fast_launch(), fast_launch()]}), encoding="utf8")
    mcfg2.write_text(json.dumps({"seats": seats[2:4], "players": [fast_launch(), fast_launch()]}), encoding="utf8")
    p1 = subprocess.Popen([str(b2), "--match", str(mcfg1)], stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    p2 = subprocess.Popen([str(b2), "--match", str(mcfg2)], stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    poll_errors = []

    def poller():
        while p1.poll() is None or p2.poll() is None:
            r = subprocess.run([str(b2), "--standings"], capture_output=True, timeout=30)
            if r.returncode != 0:
                poll_errors.append((r.returncode, r.stderr))

    pt = threading.Thread(target=poller)
    pt.start()
    out1, err1 = p1.communicate(timeout=120)
    out2, err2 = p2.communicate(timeout=120)
    pt.join(timeout=10)
    assert p1.returncode == 0, err1
    assert p2.returncode == 0, err2
    assert not poll_errors, poll_errors
    g1 = json.loads(out1)
    g2 = json.loads(out2)
    st2 = run(b2, "--standings")["tenths"]
    assert st2[seats[0]["id"]] == g1["points"][0] and st2[seats[1]["id"]] == g1["points"][1]
    assert st2[seats[2]["id"]] == g2["points"][0] and st2[seats[3]["id"]] == g2["points"][1]

    # 3. Fixture budget isolation via --league
    f3 = Path(tmp) / "fx-budget"
    f3.mkdir()
    b3 = shutil.copy2(exe, f3)
    cfg3 = f3 / "league.json"
    cfg3.write_text(json.dumps({
        "seats": seats,
        "players": [fast_launch() for _ in range(6)],
        "maxConcurrency": 2,
        "rounds": [1],
        "fixtureBudgets": {"R1-M1": 2},
    }, ensure_ascii=False), encoding="utf8")
    res3 = run(b3, "--league", str(cfg3), code=1)
    assert res3["hasErrors"]
    by_id3 = {fx["fixtureId"]: fx for fx in res3["fixtures"]}
    assert by_id3["R1-M1"]["error"] == "BudgetExhausted" and by_id3["R1-M1"]["usedCalls"] == 2
    assert by_id3["R1-M2"]["error"] is None and by_id3["R1-M2"]["points"] is not None
    assert by_id3["R1-M3"]["error"] is None and by_id3["R1-M3"]["points"] is not None

    # 4. Pool budget isolation via --league
    f4 = Path(tmp) / "pool-budget"
    f4.mkdir()
    b4 = shutil.copy2(exe, f4)
    cfg4 = f4 / "league.json"
    cfg4.write_text(json.dumps({
        "seats": seats,
        "players": [fast_launch() for _ in range(6)],
        "maxConcurrency": 2,
        "rounds": [1],
        "poolBudgets": {"GPT": 1},
    }, ensure_ascii=False), encoding="utf8")
    res4 = run(b4, "--league", str(cfg4), code=1)
    assert res4["hasErrors"]
    by_id4 = {fx["fixtureId"]: fx for fx in res4["fixtures"]}
    assert by_id4["R1-M1"]["error"] == "BudgetExhausted" and res4["poolBudgets"]["GPT"]["used"] == 1
    assert by_id4["R1-M2"]["error"] is None and by_id4["R1-M3"]["error"] is None

    # 5. Invalid --league configs -> exit 2
    bad_cfg = f4 / "bad.json"
    for bad in [
        {"seats": seats[:5], "players": [fast_launch() for _ in range(5)]},
        {"seats": seats, "players": [fast_launch() for _ in range(6)], "fixtureBudgets": {"R1-M1": -1}},
        {"seats": seats, "players": [fast_launch() for _ in range(6)], "fixtureBudgets": {"R9-M1": 1}},
        {"seats": seats, "players": [fast_launch() for _ in range(6)], "maxConcurrency": 0},
        {"seats": seats, "players": [fast_launch() for _ in range(6)], "unknown": True},
    ]:
        bad_cfg.write_text(json.dumps(bad, ensure_ascii=False), encoding="utf8")
        run(b4, "--league", str(bad_cfg), code=2)

    # 6. G40.2a: poolBudgets typo vs exact match on shared pool
    f5 = Path(tmp) / "g402a-typo"
    f5.mkdir()
    b5 = shutil.copy2(exe, f5)
    shared_pools = {s["id"]: "shared" for s in seats}
    cfg5 = f5 / "league.json"
    cfg5.write_text(json.dumps({
        "seats": seats,
        "players": [fast_launch() for _ in range(6)],
        "maxConcurrency": 2,
        "rounds": [1],
        "seatPools": shared_pools,
        "poolBudgets": {"Shared": 0},
    }, ensure_ascii=False), encoding="utf8")
    run(b5, "--league", str(cfg5), code=2)
    assert not list((f5 / ".local/Matches").glob("*.json")) if (f5 / ".local/Matches").exists() else True

    cfg5_zero = f5 / "league-zero.json"
    cfg5_zero.write_text(json.dumps({
        "seats": seats,
        "players": [fast_launch() for _ in range(6)],
        "maxConcurrency": 2,
        "rounds": [1],
        "seatPools": shared_pools,
        "poolBudgets": {"shared": 0},
    }, ensure_ascii=False), encoding="utf8")
    res5 = run(b5, "--league", str(cfg5_zero), code=1)
    assert res5["hasErrors"] and len(res5["fixtures"]) == 3
    assert all(fx["error"] == "BudgetExhausted" and fx["usedCalls"] == 0 for fx in res5["fixtures"])
    assert run(b5, "--standings")["tenths"] == {}

    # 7. G40.2b: unregistered family rejected preflight; explicit families succeeds
    f6 = Path(tmp) / "g402b-family"
    f6.mkdir()
    b6 = shutil.copy2(exe, f6)
    other_seats = standard_seats()
    other_seats[0]["family"] = "Other"
    other_seats[1]["family"] = "Other"
    cfg6_bad = f6 / "bad-family.json"
    cfg6_bad.write_text(json.dumps({
        "seats": other_seats,
        "players": [fast_launch() for _ in range(6)],
        "maxConcurrency": 2,
        "rounds": [1],
    }, ensure_ascii=False), encoding="utf8")
    run(b6, "--league", str(cfg6_bad), code=2)
    assert not list((f6 / ".local/Matches").glob("*.json")) if (f6 / ".local/Matches").exists() else True
    assert run(b6, "--standings")["tenths"] == {}

    cfg6_ok = f6 / "ok-family.json"
    cfg6_ok.write_text(json.dumps({
        "seats": other_seats,
        "players": [fast_launch() for _ in range(6)],
        "families": ["Other", "Gemini", "Claude"],
        "maxConcurrency": 2,
        "rounds": [1],
    }, ensure_ascii=False), encoding="utf8")
    res6 = run(b6, "--league", str(cfg6_ok), code=0)
    assert not res6["hasErrors"] and len(res6["fixtures"]) == 3
    assert all(fx["error"] is None and fx["points"] is not None for fx in res6["fixtures"])

print("PASS G40.2 multi-match concurrency, locking and budget isolation")
