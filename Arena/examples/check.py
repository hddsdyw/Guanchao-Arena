"""Run this script with Python 3 after publishing the arena."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile


root = Path(__file__).resolve().parents[1]
arena = root / "artifacts/win-x64/Guanchao.Arena.exe"
player = {"exe": sys.executable, "args": ["-I", str(root / "examples/player.py")]}


def run(path, config):
    path.write_text(json.dumps(config), encoding="utf-8")
    return subprocess.run([arena, "--opening", path], capture_output=True, timeout=135)


with tempfile.TemporaryDirectory() as tmp:
    path = Path(tmp) / "players.json"
    ok = run(path, {"first": player, "second": player})
    assert ok.returncode == 0, ok.stderr
    result = json.loads(ok.stdout)
    n, x, bet = result["number"], result["x"], result["decision"]
    assert 0 <= x <= n <= 100
    assert {result["a"], result["b"]} == {"first", "second"}
    if bet["kind"] == "range":
        hit = bet["lower"] <= n <= bet["lower"] + 44
    else:
        hit = {"ge": x >= n / 2, "le": x <= n / 2}[bet["kind"]]
    assert result["starter"] == result["b" if hit else "a"]
    print(ok.stdout.decode().strip())
    invalid = {"exe": sys.executable, "args": ["-I", "-c", "print('{}')"]}
    bad = run(path, {"first": invalid, "second": invalid})
    assert bad.returncode == 1 and not bad.stdout and json.loads(bad.stderr)["stage"] == "seal"
    print("PASS external players and invalid response rejection")
