"""Offline acceptance for G40.1 six-player single round-robin league schedule."""
import json
from pathlib import Path
import shutil
import subprocess
import tempfile

source = Path(__file__).resolve().parents[1]
exe = source / "artifacts/win-x64/Guanchao.Arena.exe"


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


def verify_schedule(data, seats, expected_family_mirrors, expected_model_mirrors):
    assert data["protocol"] == "arena.league.schedule.v1"
    assert data["totalRounds"] == 5
    assert data["totalMatches"] == 15
    assert data["familyMirrorMatches"] == expected_family_mirrors
    assert data["modelMirrorMatches"] == expected_model_mirrors
    assert len(data["rounds"]) == 5

    roster_ids = {s["id"] for s in seats}
    pairs = set()
    family_mirrors = 0
    model_mirrors = 0

    for idx, rnd in enumerate(data["rounds"], start=1):
        assert rnd["scheduleRound"] == idx
        assert len(rnd["fixtures"]) == 3
        seen_in_round = set()
        for slot, fx in enumerate(rnd["fixtures"], start=1):
            assert fx["scheduleRound"] == idx
            assert fx["slot"] == slot
            assert fx["fixtureId"] == f"R{idx}-M{slot}"
            a, b = fx["seats"]
            assert a["id"] != b["id"]
            assert a["id"] not in seen_in_round and b["id"] not in seen_in_round
            seen_in_round.add(a["id"])
            seen_in_round.add(b["id"])
            pair = tuple(sorted((a["id"], b["id"])))
            assert pair not in pairs
            pairs.add(pair)
            same_family = a["family"] == b["family"]
            same_model = same_family and a["model"] == b["model"]
            assert fx["isFamilyMirror"] == same_family
            assert fx["isModelMirror"] == same_model
            if same_family:
                family_mirrors += 1
            if same_model:
                model_mirrors += 1
        assert seen_in_round == roster_ids

    assert len(pairs) == 15
    assert family_mirrors == expected_family_mirrors
    assert model_mirrors == expected_model_mirrors


def run(binary, *args, code=0):
    r = subprocess.run([str(binary), *args], capture_output=True, timeout=60)
    assert r.returncode == code, (args, r.returncode, r.stderr, r.stdout[-500:])
    return json.loads(r.stdout) if code == 0 and r.stdout else None


with tempfile.TemporaryDirectory() as tmp:
    folder = Path(tmp)
    binary = shutil.copy2(exe, folder)
    cfg = folder / "roster.json"

    # 1. Standard 6-player 3x2 mirror JSON
    seats = standard_seats()
    cfg.write_text(json.dumps({"seats": seats, "requireThreeMirrors": True}, ensure_ascii=False), encoding="utf8")
    schedule = run(binary, "--schedule", str(cfg))
    verify_schedule(schedule, seats, 3, 3)
    assert not (folder / ".local").exists(), "schedule command must have zero side effects"

    # 2. Interleaved 6-player JSON
    interleaved = [seats[0], seats[2], seats[4], seats[1], seats[3], seats[5]]
    cfg.write_text(json.dumps({"seats": interleaved, "requireThreeMirrors": True}, ensure_ascii=False), encoding="utf8")
    verify_schedule(run(binary, "--schedule", str(cfg)), interleaved, 3, 3)

    # 3. 6 distinct families
    distinct = [seat(f"s{i}", f"S{i}", f"Fam{i}", f"m{i}") for i in range(6)]
    cfg.write_text(json.dumps({"seats": distinct, "requireThreeMirrors": False}, ensure_ascii=False), encoding="utf8")
    verify_schedule(run(binary, "--schedule", str(cfg)), distinct, 0, 0)
    cfg.write_text(json.dumps({"seats": distinct, "requireThreeMirrors": True}, ensure_ascii=False), encoding="utf8")
    run(binary, "--schedule", str(cfg), code=2)

    # 4. Degenerate 3+1+1+1 roster rejected when requireThreeMirrors=true
    degenerate = [
        seat("s1", "S1", "GPT", "m1"),
        seat("s2", "S2", "GPT", "m1"),
        seat("s3", "S3", "GPT", "m1"),
        seat("s4", "S4", "Gemini", "m2"),
        seat("s5", "S5", "Claude", "m3"),
        seat("s6", "S6", "Qwen", "m4"),
    ]
    cfg.write_text(json.dumps({"seats": degenerate, "requireThreeMirrors": True}, ensure_ascii=False), encoding="utf8")
    run(binary, "--schedule", str(cfg), code=2)

    # 5. Invalid inputs -> exit 2
    # 5 seats
    cfg.write_text(json.dumps({"seats": seats[:5]}, ensure_ascii=False), encoding="utf8")
    run(binary, "--schedule", str(cfg), code=2)

    # 7 seats
    cfg.write_text(json.dumps({"seats": seats + [seat("extra", "E", "Qwen", "q")]}, ensure_ascii=False), encoding="utf8")
    run(binary, "--schedule", str(cfg), code=2)

    # Duplicate seat ID
    dup = standard_seats()
    dup[5]["id"] = dup[0]["id"]
    cfg.write_text(json.dumps({"seats": dup}, ensure_ascii=False), encoding="utf8")
    run(binary, "--schedule", str(cfg), code=2)

    # Control character in name
    ctrl = standard_seats()
    ctrl[0]["name"] = "GPT\n甲"
    cfg.write_text(json.dumps({"seats": ctrl}, ensure_ascii=False), encoding="utf8")
    run(binary, "--schedule", str(cfg), code=2)

    # Zero-width format character in ID (R2 regression)
    zw = standard_seats()
    zw[1]["id"] = zw[0]["id"] + "\u200B"
    cfg.write_text(json.dumps({"seats": zw}, ensure_ascii=False), encoding="utf8")
    run(binary, "--schedule", str(cfg), code=2)

    # Unknown JSON property
    cfg.write_text(json.dumps({"seats": seats, "unknown": True}, ensure_ascii=False), encoding="utf8")
    run(binary, "--schedule", str(cfg), code=2)

    # Duplicate JSON key
    dup_key = '{"seats":' + json.dumps(seats, ensure_ascii=False) + ',"requireThreeMirrors":false,"requireThreeMirrors":true}'
    cfg.write_text(dup_key, encoding="utf8")
    run(binary, "--schedule", str(cfg), code=2)

    # Oversized file (>64 KiB)
    cfg.write_bytes(b" " * 65537)
    run(binary, "--schedule", str(cfg), code=2)

    # Malformed UTF-8 bytes
    cfg.write_bytes(b'{"seats":\xff}')
    run(binary, "--schedule", str(cfg), code=2)

    # Nonexistent file
    run(binary, "--schedule", str(folder / "missing.json"), code=2)

    assert not (folder / ".local").exists(), "schedule command must not create .local"

print("PASS G40.1 league schedule")
