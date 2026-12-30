"""Create two offline players and one match config. No credentials required."""
import json
from pathlib import Path
import sys


def create(directory, modes=("template", "custom"), project="demo"):
    directory.mkdir(parents=True, exist_ok=True)
    seats, players = [], []
    for i, mode in enumerate(modes):
        if mode not in {"template", "custom"}:
            raise ValueError(mode)
        seat = dict(id=f"{mode}-{i}", name=["白泽", "玄鸟"][i],
                    family="GPT" if mode == "template" else "Gemini", model="offline-" + mode)
        seats.append(seat)
        args = ["-I", str(Path(__file__).resolve().with_name(mode + ".py"))]
        if mode == "template":
            profile = directory / f"player-{i}.json"
            settings = dict(**seat, project=project, root=str(directory / "private"),
                            maxEntries=32, reviewBudget=1, persona="简洁")
            profile.write_text(json.dumps(settings, indent=2, ensure_ascii=False), encoding="utf8")
            args.append(str(profile))
        players.append(dict(exe=sys.executable, args=args))
    path = directory / "match.json"
    path.write_text(json.dumps(dict(seats=seats, players=players), indent=2, ensure_ascii=False), encoding="utf8")
    return path


if __name__ == "__main__":
    target = Path(__file__).resolve().parents[1] / ".local" / "demo"
    if target.exists():
        sys.exit("Demo exists. Reuse .local/demo/match.json or choose another directory in create().")
    print(create(target))
