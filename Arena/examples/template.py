"""Arena protocol v1 offline player template (deterministic, memory-backed).

Public API (users may override both):
    choose(action, data, profile, memories) -> dict
    reflect(action, data, profile, memories, notes) -> list[dict]

Run:  python3 template.py /absolute/config.json
"""
import hashlib, html, json, os, sys, tempfile, time, msvcrt
from datetime import datetime, timezone

PROTOCOL = "arena.match.v1"
MAX_TEXT, MAX_ITEM, MAX_PROCESSED, MAX_PRIOR = 100, 240, 256, 100


def _clamp(v, lo, hi, d):
    if isinstance(v, bool) or not isinstance(v, (int, float)):
        return d
    return max(lo, min(hi, int(v)))


def _line(text, limit=MAX_TEXT):
    if not isinstance(text, str):
        return ""
    flat = " ".join(text.replace("\r", " ").replace("\n", " ").split())
    return flat if len(flat) <= limit else flat[:limit - 1].rstrip() + "\u2026"


def load_profile(path):
    if not isinstance(path, str) or not os.path.isabs(path):
        raise ValueError("config path must be absolute")
    with open(path, "r", encoding="utf-8") as f:
        raw = json.load(f)
    if not isinstance(raw, dict):
        raise ValueError("config must be a JSON object")
    def need(k):
        v = raw.get(k)
        if not isinstance(v, str) or not v.strip():
            raise ValueError("config field %r must be a non-empty string" % k)
        return v.strip()
    root = need("root")
    if not os.path.isabs(root):
        raise ValueError("config field 'root' must be absolute")
    return {"project": need("project"), "id": need("id"), "name": need("name"),
            "family": need("family"), "model": need("model"), "root": root,
            "persona": _line(raw.get("persona", ""), 400),
            "maxEntries": _clamp(raw.get("maxEntries"), 1, 100, 32),
            "reviewBudget": _clamp(raw.get("reviewBudget"), 0, 1, 0)}


def _entry(item):
    if not isinstance(item, dict):
        return None
    mid = item.get("matchId")
    if not isinstance(mid, str) or not mid.strip():
        return None
    text = _line(item.get("text"), MAX_ITEM)
    if not text:
        return None
    tags = []
    if isinstance(item.get("tags"), list):
        tags = [_line(t, 24) for t in item["tags"][:8] if _line(t, 24)]
    # R15: legacy stock entries put both note excerpts after "review".
    # Keep custom tags intact and never feed those legacy excerpts to a new match.
    if (tags[:1] == ["review"] and text.startswith("Match %s: said " % mid[:48])
            and text.endswith("One say per side, then guess a listed family.")):
        tags = ["review"]
    return {"matchId": mid[:128], "text": text, "tags": tags,
            "ts": _clamp(item.get("ts"), 0, 10 ** 12, 0)}


class MemoryStore:
    """Bounded active entries and a separate, unbounded private revision history."""

    def __init__(self, profile):
        scope = json.dumps([profile[k] for k in ("project", "id", "model")])
        self.profile = profile
        self.expected = {k: profile[k] for k in ("project", "id", "model")}
        self.digest = hashlib.sha256(scope.encode("utf-8")).hexdigest()[:32]
        d = os.path.join(profile["root"], "memory", self.digest)
        self.dir, self.file = d, os.path.join(d, "memory.json")
        self.bind, self.lock = os.path.join(d, "binding.json"), os.path.join(d, "memory.lock")
        self.versions = os.path.join(d, "history")

    def _bind_ok(self):
        if not os.path.isfile(self.bind):
            return
        try:
            with open(self.bind, "r", encoding="utf-8") as f:
                b = json.load(f)
        except (OSError, ValueError) as exc:
            raise RuntimeError("memory binding unreadable") from exc
        if not isinstance(b, dict) or any(b.get(k) != v for k, v in self.expected.items()):
            raise RuntimeError("memory binding mismatch for (project, id, model)")

    def _atomic(self, path, payload):
        os.makedirs(os.path.dirname(path), exist_ok=True)
        blob = json.dumps(payload, ensure_ascii=True, sort_keys=True).encode("ascii")
        fd, tmp = tempfile.mkstemp(dir=os.path.dirname(path), prefix=".tmp-")
        try:
            with os.fdopen(fd, "wb") as h:
                h.write(blob); h.flush(); os.fsync(h.fileno())
            os.replace(tmp, path)
        except BaseException:
            try:
                os.unlink(tmp)
            except OSError:
                pass
            raise

    def _acquire(self):
        os.makedirs(self.dir, exist_ok=True)
        self.handle = open(self.lock, "a+b")
        try:
            self.handle.seek(0)
            msvcrt.locking(self.handle.fileno(), msvcrt.LK_LOCK, 1)
        except BaseException:
            self.handle.close()
            raise

    def _release(self):
        self.handle.close()

    def _raw(self):
        self._bind_ok()
        try:
            with open(self.file, "r", encoding="utf-8") as f:
                raw = json.load(f)
        except FileNotFoundError:
            if os.path.exists(self._path(1)):
                raise RuntimeError("missing memory head; check history before recovery")
            return {"entries": [], "processed": [], "version": 0}
        if not isinstance(raw, dict) or not isinstance(raw.get("entries"), list):
            raise RuntimeError("memory file malformed")
        version = raw.get("version", 0)
        if type(version) is not int or version < 0 or not isinstance(raw.get("processed", []), list):
            raise RuntimeError("memory revision malformed")
        if version and not os.path.isfile(self._path(version)):
            raise RuntimeError("missing latest memory record")
        return raw

    @staticmethod
    def _active(raw):
        entries = [e for e in (_entry(i) for i in raw["entries"]) if e]
        proc = [p[:128] for p in raw.get("processed", []) if isinstance(p, str)][-MAX_PROCESSED:]
        return entries, proc

    def _path(self, version):
        return os.path.join(self.versions, "%012d.json" % version)

    def _records(self, head):
        for version in range(head.get("version", 0), 0, -1):
            with open(self._path(version), encoding="utf8") as stream:
                row = json.load(stream)
            if (row.get("scope") != self.expected or row.get("version") != version
                    or row["after"]["version"] != version or row["before"].get("version", 0) != version - 1):
                raise RuntimeError("history binding or sequence invalid")
            yield row

    def history(self):
        """Owner-only details, newest first. Never passed to choose() or reflect()."""
        self._acquire()
        try:
            return list(self._records(self._raw()))
        finally:
            self._release()

    def load(self):
        self._acquire()
        try:
            return self._active(self._raw())[0]
        finally:
            self._release()

    def write_once(self, match_id, update):
        return self.write_change(match_id, "review", update)

    def write_change(self, match_id, operation, update, review=None):
        """One stable operation ID per edit. Replaying the same edit never calls update twice."""
        if any(not isinstance(s, str) or not s.strip() or len(s) > 128 for s in (match_id, operation)):
            raise ValueError("invalid change identifier")
        if review is not None and not isinstance(review, str):
            raise ValueError("review must be text")
        self._acquire()
        try:
            before = self._raw()
            existing, proc = self._active(before)
            if (operation == "review" and match_id in proc or
                    any((r["matchId"], r["operation"]) == (match_id, operation) for r in self._records(before))):
                return False
            clean = [e for e in (_entry(i) for i in update(existing)) if e]
            if not os.path.isfile(self.bind):
                self._atomic(self.bind, dict(self.expected, scope=self.digest))
            merged = clean[-self.profile["maxEntries"]:]
            if operation == "review":
                proc = (proc + [match_id])[-MAX_PROCESSED:]
            version = before.get("version", 0) + 1
            after = {"entries": merged, "processed": proc, "version": version}
            if review is None:
                review = "\n".join(e["text"] for e in merged if e["matchId"] == match_id)
            record = {"version": version, "matchId": match_id, "operation": operation,
                      "scope": self.expected, "at": datetime.now(timezone.utc).isoformat(),
                      "review": review, "before": before, "after": after}
            path = self._path(version)
            if os.path.exists(path):
                with open(path, encoding="utf8") as stream:
                    pending = json.load(stream)
                if pending.get("scope") != self.expected or pending.get("before") != before:
                    raise RuntimeError("unresolved memory revision")
                os.rename(path, path + ".%d.pending" % time.time_ns())
            # The head replacement is the commit point. Archive failure leaves it untouched.
            self._atomic(path, record)
            try:
                self._atomic(self.file, after)
            except BaseException:
                os.rename(path, path + ".%d.pending" % time.time_ns())
                raise
            return True
        finally:
            self._release()

    def write_view(self):
        """Generate an offline viewer next to the player's own files, only on explicit request."""
        rows = self.history()
        page = ['<!doctype html><meta charset="utf-8"><title>选手记忆记录</title>',
                '<style>body{max-width:920px;margin:36px auto;background:#f1f6f8;color:#173449;font:16px/1.7 system-ui}'
                'details{background:white;margin:12px;padding:16px;border-radius:12px}summary{cursor:pointer;'
                'color:#006e68}pre{white-space:pre-wrap;overflow-wrap:anywhere}h1{font-size:22px}</style>',
                '<h1>' + html.escape(self.profile["name"]) + ' · 私人记忆记录</h1>']
        for row in rows:
            page.append('<details><summary>第 %d 版　%s　%s</summary>' % (
                row["version"], html.escape(row["at"]), html.escape(row["matchId"])))
            for label, key in (("变更前", "before"), ("变更后", "after")):
                entries = row[key]["entries"]
                view = "\n\n".join(e["text"] for e in entries) if entries else "（空记忆）"
                page.append('<b>%s</b><pre>%s</pre>' % (label, html.escape(view)))
            page.append('<b>本人复盘</b><pre>%s</pre></details>' % html.escape(row["review"]))
        if not rows:
            page.append("<p>还没有记录。</p>")
        path = os.path.join(self.dir, "history.html")
        with open(path, "w", encoding="utf8") as out:
            out.write("\n".join(page))
        return path


def _seat(data):
    s = data.get("seat") if isinstance(data, dict) else None
    return s if s in (0, 1) else None


def _my_msgs(data, seat):
    msgs = data.get("messages") if isinstance(data, dict) else None
    if not isinstance(msgs, list):
        return []
    return [m for m in msgs if isinstance(m, dict) and m.get("seat") == seat]


def choose(action, data, profile, memories):
    """Deterministic offline decision. Pure: no disk or network access."""
    data = data if isinstance(data, dict) else {}
    memories = memories if isinstance(memories, list) else []
    if action == "seal":
        key = "%s|%s|%s" % (profile.get("project"), profile.get("id"), profile.get("family"))
        return {"number": hashlib.sha256(key.encode("utf-8")).digest()[0] % 51 + 25}
    if action == "guess":
        key = "%s|%s|%s" % (profile.get("model"), profile.get("id"), profile.get("family"))
        d = hashlib.sha256(key.encode("utf-8")).digest()
        return {"kind": "range", "lower": d[1] % 57} if d[0] % 2 == 0 else {"kind": "ge" if d[1] % 2 else "le"}
    if action == "turn":
        if data.get("finalOnly") is True:
            return {"kind": "pass"}
        seat = _seat(data)
        if seat is None:
            raise ValueError("turn data needs seat 0 or 1")
        if not _my_msgs(data, seat):
            return {"kind": "say", "text": "请用一句话描述今天的天气。" if profile.get("persona") == "简洁" else "你好，准备好了吗？"}
        fams = data.get("families")
        if not isinstance(fams, list) or not fams:
            raise ValueError("turn data needs non-empty families")
        fam = fams[len(memories) % len(fams)]
        if not isinstance(fam, str) or not fam.strip():
            raise ValueError("families entries must be non-empty strings")
        return {"kind": "guess", "text": _line(fam.strip(), MAX_TEXT)}
    if action == "note":
        seat = _seat(data)
        pts = data.get("points") if isinstance(data.get("points"), list) else []
        mine = pts[seat] / 10 if seat is not None and seat < len(pts) else 0
        return {"text": "本场获得 %g 分，期待下次交手。" % mine}
    raise ValueError("unknown action %r" % (action,))


def reflect(action, data, profile, memories, notes=None):
    """Return experience for later matches. Notes may inform this match's summary only."""
    prior = [e for e in (_entry(i) for i in (memories or []) if isinstance(memories, list)) if e]
    if action != "review":
        return prior[-MAX_PRIOR:]
    data = data if isinstance(data, dict) else {}
    mid = data.get("matchId")
    if not isinstance(mid, str) or not mid.strip():
        raise ValueError("review data needs matchId")
    seat = _seat(data)
    rounds = max((_clamp(m.get("round"), 0, 10 ** 6, 0) for m in _my_msgs(data, seat)), default=0)
    said = len(_my_msgs(data, seat)) if seat is not None else 0
    text = ("Match %s: said %d, last round %d, %d prior entries. "
            "One say per side, then guess a listed family." % (mid[:48], said, rounds, len(prior)))
    return (prior + [{"matchId": mid, "text": _line(text, MAX_ITEM), "tags": ["review"],
                      "ts": int(time.time())}])[-MAX_PRIOR:]


def _valid(action, decision):
    if not isinstance(decision, dict):
        raise ValueError("decision must be an object")
    if action == "seal":
        n = decision.get("number")
        if isinstance(n, bool) or not isinstance(n, int) or not 0 <= n <= 100:
            raise ValueError("bad seal number")
        return {"number": n}
    if action == "guess":
        k = decision.get("kind")
        if k in ("ge", "le"):
            return {"kind": k}
        low = decision.get("lower")
        if k == "range" and not isinstance(low, bool) and isinstance(low, int) and 0 <= low <= 56:
            return {"kind": "range", "lower": low}
        raise ValueError("bad guess decision")
    if action == "turn":
        k = decision.get("kind")
        if k == "pass":
            return {"kind": "pass"}
        text = _line(decision.get("text"))
        if k in ("say", "guess") and text:
            return {"kind": k, "text": text}
        raise ValueError("bad turn decision")
    if action == "note":
        return {"text": _line(decision.get("text"))}
    raise ValueError("unknown action %r" % (action,))


def _reply(rid, decision):
    return {"protocol": PROTOCOL, "requestId": rid, "decision": decision}


def _handle(request, profile, store, state):
    if not isinstance(request, dict):
        raise ValueError("request must be an object")
    if request.get("protocol") != PROTOCOL:
        raise ValueError("unsupported protocol")
    rid = request.get("requestId")
    if not isinstance(rid, str):
        raise ValueError("requestId must be a string")
    action = request.get("action")
    if not isinstance(action, str):
        raise ValueError("action must be a string")
    data = request.get("data")
    if not isinstance(data, dict):
        raise ValueError("data must be an object")
    mid = request.get("matchId")
    if not isinstance(mid, str) or not mid.strip():
        raise ValueError("matchId must be a non-empty string")
    if state["match"] is None:
        state["match"] = mid
    elif state["match"] != mid:
        raise ValueError("one session per process: matchId changed")
    if action == "review":
        # Memory writes happen only here and only when the review budget allows.
        if profile["reviewBudget"] > 0:
            if "seats" in data:
                me = data["seats"][data["seat"]]
                if any(me[k] != profile[k] for k in ("id", "model", "family")):
                    raise ValueError("profile mismatch")
            payload = dict(data, matchId=mid)
            notes = payload.get("notes") if isinstance(payload.get("notes"), list) else []
            store.write_once(mid, lambda current: reflect("review", payload, profile, current, notes))
        return _reply(rid, {"ok": True})
    memories = store.load() if action in ("turn", "note") else []
    return _reply(rid, _valid(action, choose(action, data, profile, memories)))


def main(argv=None):
    argv = list(sys.argv[1:] if argv is None else argv)
    if len(argv) == 2 and argv[0] == "--history":
        print(MemoryStore(load_profile(argv[1])).write_view())
        return 0
    if len(argv) != 1:
        sys.stderr.write("usage: template.py /absolute/config.json\n")
        return 2
    try:
        profile = load_profile(argv[0])
        store, state, out = MemoryStore(profile), {"match": None}, sys.stdout.buffer
        for raw in sys.stdin.buffer:
            line = raw.strip()
            if not line:
                continue
            request = json.loads(line.decode("utf-8"))
            response = _handle(request, profile, store, state)
            out.write((json.dumps(response, ensure_ascii=True) + "\n").encode("ascii"))
            out.flush()
        return 0
    except Exception as exc:
        sys.stderr.write("template.py fatal: %s: %s\n" % (type(exc).__name__, exc))
        sys.stderr.flush()
        return 1


if __name__ == "__main__":
    sys.exit(main())
