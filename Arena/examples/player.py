"""Offline example. Run as a child of Guanchao.Arena, using Python 3."""
import json
import secrets
import sys


def decide(action):
    if action == "seal":
        return {"number": secrets.randbelow(101)}
    if action == "guess":
        kind = secrets.choice(["ge", "le", "range"])
        if kind == "range":
            return {"kind": kind, "lower": secrets.randbelow(57)}
        return {"kind": kind}
    raise ValueError("unsupported action")


request = json.loads(sys.stdin.buffer.readline())
if request["protocol"] != "arena.opening.v1":
    raise ValueError("unsupported protocol")
print(json.dumps({
    "protocol": request["protocol"],
    "requestId": request["requestId"],
    "decision": decide(request["action"]),
}), flush=True)
