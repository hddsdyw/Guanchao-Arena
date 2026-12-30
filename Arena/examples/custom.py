"""Minimal stateless arena player (protocol arena.match.v1, offline).

No disk access, no network, no memory, one session per process.
Always says during dialogue and passes in final decisions. Two such seats
complete all 30 rounds and both final decisions.

Run: python custom.py
"""
import json
import sys

PROTOCOL = "arena.match.v1"


def choose(action, data):
    """Deterministic stateless decision. Raises ValueError on bad input."""
    if not isinstance(action, str):
        raise ValueError("action must be a string")
    data = data if isinstance(data, dict) else {}
    if action == "seal":
        return {"number": 50}
    if action == "guess":
        return {"kind": "range", "lower": 20}
    if action == "turn":
        if data.get("finalOnly") is True:
            return {"kind": "pass"}
        return {"kind": "say", "text": "custom ready"}
    if action == "note":
        return {"text": ""}
    raise ValueError("unknown action %r" % (action,))


def _reply(rid, decision):
    return {"protocol": PROTOCOL, "requestId": rid, "decision": decision}


def main():
    match_id, out = None, sys.stdout.buffer
    try:
        for raw in sys.stdin.buffer:
            line = raw.strip()
            if not line:
                continue
            request = json.loads(line.decode("utf-8"))
            if not isinstance(request, dict):
                raise ValueError("request must be an object")
            if request.get("protocol") != PROTOCOL:
                raise ValueError("unsupported protocol")
            rid = request.get("requestId")
            if not isinstance(rid, str):
                raise ValueError("requestId must be a string")
            incoming = request.get("matchId")
            if not isinstance(incoming, str) or not incoming.strip():
                raise ValueError("matchId must be a non-empty string")
            if match_id is None:
                match_id = incoming
            elif match_id != incoming:
                raise ValueError("one session per process: matchId changed")
            action = request.get("action")
            if not isinstance(action, str):
                raise ValueError("action must be a string")
            data = request.get("data")
            if not isinstance(data, dict):
                raise ValueError("data must be an object")
            if action == "review":
                response = _reply(rid, {"ok": True})
            else:
                response = _reply(rid, choose(action, data))
            out.write((json.dumps(response, ensure_ascii=True) + "\n").encode("ascii"))
            out.flush()
        return 0
    except Exception as exc:
        sys.stderr.write("custom.py fatal: %s: %s\n" % (type(exc).__name__, exc))
        sys.stderr.flush()
        return 1


if __name__ == "__main__":
    sys.exit(main())
