"""Write a six-seat offline demonstration. Uses no API keys or network."""
import json
from pathlib import Path
import sys


def create(folder):
    folder = Path(folder).resolve()
    folder.mkdir(parents=True, exist_ok=False)
    script = Path(__file__).resolve().with_name("custom.py")
    seats = []
    players = []
    for family in ("GPT", "Gemini", "Claude"):
        for n in (1, 2):
            name = f"{family}-{n}"
            seats.append(dict(id=f"offline-{name}", name=name, family=family,
                              model=f"demo-{family}"))
            players.append(dict(exe=sys.executable, args=["-I", "-B", str(script)]))
    roster = dict(seats=seats, requireThreeMirrors=True)
    league = dict(roster, players=players, rounds=[1], timeoutSeconds=20,
                  maxConcurrency=2, poolConcurrency=1, fixtureCallLimit=74)
    for name, data in (("roster", roster), ("league", league)):
        path = folder / (name + ".json")
        path.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
        print(path)


if __name__ == "__main__":
    root = Path(__file__).resolve().parents[1] / ".local" / "league-demo"
    if root.exists():
        sys.exit("Demo exists. Reuse .local/league-demo/league.json.")
    create(root)
