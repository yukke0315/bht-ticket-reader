#!/usr/bin/env python3
"""本番の受付 API (robot-kiosk, Cloudflare Workers) の偽物。中継 (relay/relay.py) を本番に触らずに試すため。

API 仕様書 (ロボット体験 受付システム API 仕様書) のうち、中継が使うところだけを同じ形で真似る。
  GET  /api/health
  GET  /api/state                         (Bearer トークン)
  POST /api/tickets/:id/action            call recall absent restore cancel people
  POST /api/booths/:id/action             start end prep idle stop callNext
  GET  /t/:publicKey                      呼出状況ページ (HTML)。整理券がなければ 404
本番より厳しめにしてある: 体験中のブースへの start、別ブースの券での start、不在の券での start は 409。

テスト用の管理 API (認証なし、偽物だけ):
  GET  /admin/list                        券を 1 行ずつ (code id publicKey status booth type slot people)
  POST /admin/fail?rate=1                 応答せず切断する確率 (0..1)
  POST /admin/now?t=14:00                 いまの時刻 (日本時間) を固定する。t= 空で実時刻

  python mock/fake_kiosk.py --port 18788 --now 14:00 --token test-staff
"""
import argparse
import datetime as dt
import hashlib
import html
import json
import random
import re
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlsplit

JST = dt.timezone(dt.timedelta(hours=9))
CONFIG = {"eventName": "ロボット体験", "openTime": "10:00", "closeTime": "17:00",
          "slotMinutes": 15, "capacity": 4, "experienceMinutes": 5}

lock = threading.Lock()
state = {}
args = None
fixed_now = None
fail_rate = 0.0


def now():
    t = dt.datetime.now(JST)
    if fixed_now:
        h, m = map(int, fixed_now.split(":"))
        t = t.replace(hour=h, minute=m, second=0, microsecond=0)
    return t


def utc_iso(t):
    return t.astimezone(dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.000Z")


def public_key(code):
    alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789"
    h = int.from_bytes(hashlib.sha256(("fake-kiosk:" + code).encode()).digest(), "big")
    out = ""
    for _ in range(18):
        h, r = divmod(h, len(alphabet))
        out += alphabet[r]
    return out


def reset():
    """当日の券を作る。A は 13:45〜15:00 の枠と順番待ち、B と C は少しだけ"""
    issued = now().replace(hour=10, minute=0)
    plan = [
        ("A", "slot", "13:45", 2, 0, "waiting"),
        ("A", "slot", "14:00", 3, 1, "waiting"),
        ("A", "slot", "14:00", 1, 0, "waiting"),
        ("A", "slot", "14:30", 2, 1, "waiting"),
        ("A", "slot", "15:00", 4, 2, "waiting"),
        ("A", "queue", None, 2, 0, "waiting"),
        ("A", "queue", None, 1, 0, "waiting"),
        ("A", "slot", "13:30", 2, 0, "done"),
        ("A", "slot", "13:30", 1, 0, "cancelled"),
        ("A", "slot", "13:45", 1, 0, "absent"),
        ("B", "slot", "14:00", 2, 0, "waiting"),
        ("B", "queue", None, 3, 1, "waiting"),
        ("C", "slot", "14:15", 2, 0, "waiting"),
    ]
    tickets = []
    counters = {}
    for i, (booth, typ, slot, people, children, status) in enumerate(plan, 1):
        counters[booth] = counters.get(booth, 0) + 1
        code = "%s-%03d" % (booth, counters[booth])
        t = {"id": i, "code": code, "publicKey": public_key(code), "boothId": booth, "type": typ,
             "slotTime": slot, "people": people, "children": children, "status": status,
             "source": "staff", "issuedAt": utc_iso(issued + dt.timedelta(minutes=i)),
             "calledAt": None, "startedAt": None}
        if status == "done":
            t["startedAt"] = utc_iso(issued + dt.timedelta(hours=3))
        tickets.append(t)
    state.clear()
    state.update(version=1, tickets=tickets, paused=False,
                 booths={b: {"id": b, "name": "体験" + b, "status": "idle", "startedAt": None, "currentId": None}
                         for b in "ABC"})


def bump():
    state["version"] += 1


def order_key(t):
    if t["type"] == "slot":
        return (t["slotTime"], t["id"])
    hm = dt.datetime.fromisoformat(t["issuedAt"].replace("Z", "+00:00")).astimezone(JST).strftime("%H:%M")
    return (hm, t["id"])


def waiting(booth=None):
    w = [t for t in state["tickets"] if t["status"] in ("waiting", "called") and (booth is None or t["boothId"] == booth)]
    return sorted(w, key=order_key)


def ticket_by_id(i):
    return next((t for t in state["tickets"] if t["id"] == i), None)


def booth_view(b):
    current = ticket_by_id(b["currentId"]) if b["currentId"] else None
    w = waiting(b["id"])
    done = [t for t in state["tickets"] if t["boothId"] == b["id"] and t["status"] == "done"]
    return {"id": b["id"], "name": b["name"], "status": b["status"], "startedAt": b["startedAt"],
            "current": current, "next": w[0] if w else None, "waitingCount": len(w),
            "queueEstimateMin": len(w) * CONFIG["experienceMinutes"], "nextSlot": None,
            "doneGroups": len(done), "donePeople": sum(t["people"] for t in done), "avgDurationSec": None}


def full_state():
    n = now()
    return {"version": state["version"], "serverTime": utc_iso(n), "date": n.strftime("%Y-%m-%d"),
            "now": n.strftime("%H:%M"), "config": CONFIG, "receptionPaused": state["paused"],
            "booths": [booth_view(state["booths"][b]) for b in "ABC"], "slots": [],
            "waiting": waiting(), "absent": [t for t in state["tickets"] if t["status"] == "absent"],
            "stats": {}}


class Fail(Exception):
    def __init__(self, status, message):
        self.status, self.message = status, message


def slot_used(booth, slot, except_id=None):
    return sum(t["people"] for t in state["tickets"] if t["boothId"] == booth and t["slotTime"] == slot
               and t["status"] != "cancelled" and t["id"] != except_id)


def ticket_action(tid, body):
    t = ticket_by_id(tid)
    if t is None:
        raise Fail(404, "整理券が見つかりません")
    a = body.get("action")
    st = t["status"]
    if a in ("call", "recall"):
        if st not in ("waiting", "called", "absent"):
            raise Fail(409, "この整理券は呼び出せません")
        t["status"], t["calledAt"] = "called", utc_iso(now())
    elif a == "absent":
        if st not in ("waiting", "called"):
            raise Fail(409, "この整理券は不在にできません")
        t["status"] = "absent"
    elif a == "restore":
        if st not in ("absent", "cancelled"):
            raise Fail(409, "この整理券は戻せません")
        t["status"] = "waiting"
    elif a == "cancel":
        if st in ("in_booth", "done"):
            raise Fail(409, "体験中・体験済みの整理券は取り消せません")
        t["status"] = "cancelled"
    elif a == "people":
        n = body.get("people")
        if not isinstance(n, int) or not 1 <= n <= CONFIG["capacity"]:
            raise Fail(400, "人数は 1〜%d 人にしてください" % CONFIG["capacity"])
        if t["type"] == "slot" and n > t["people"] and slot_used(t["boothId"], t["slotTime"], t["id"]) + n > CONFIG["capacity"]:
            raise Fail(409, "この時間枠の残りが足りません")
        t["people"] = n
        t["children"] = min(t["children"], n)
    else:
        raise Fail(400, "知らない操作です")
    bump()
    return {"ticket": t}


def booth_action(bid, body):
    b = state["booths"].get(bid)
    if b is None:
        raise Fail(404, "ブースが見つかりません")
    a = body.get("action")
    if a == "start":
        if b["status"] == "running":
            raise Fail(409, "ブースは体験中です")
        if body.get("ticketId") is not None:
            t = ticket_by_id(body["ticketId"])
            if t is None:
                raise Fail(404, "整理券が見つかりません")
        else:
            w = waiting(bid)
            called = [x for x in w if x["status"] == "called"]
            t = (called or w or [None])[0]
            if t is None:
                raise Fail(409, "待っている整理券がありません")
        if t["boothId"] != bid:
            raise Fail(409, "別のブースの整理券です")
        if t["status"] not in ("waiting", "called"):
            raise Fail(409, "この整理券は今の状態では始められません")
        t["status"], t["startedAt"] = "in_booth", utc_iso(now())
        b.update(status="running", startedAt=t["startedAt"], currentId=t["id"])
    elif a == "end":
        if b["status"] != "running":
            raise Fail(409, "体験中ではありません")
        ticket_by_id(b["currentId"])["status"] = "done"
        b.update(status="prep", startedAt=None, currentId=None)
    elif a in ("prep", "idle", "stop"):
        if b["status"] == "running":
            raise Fail(409, "体験中は変えられません")
        b["status"] = a
    elif a == "callNext":
        w = waiting(bid)
        if not w:
            raise Fail(409, "待っている整理券がありません")
        w[0]["status"], w[0]["calledAt"] = "called", utc_iso(now())
    else:
        raise Fail(400, "知らない操作です")
    bump()
    return {"ok": True}


STATUS_JA = {"waiting": "お待ちください", "called": "お呼びしています", "in_booth": "体験中",
             "done": "体験済み", "absent": "不在", "cancelled": "取り消し"}


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *a):
        sys.stdout.write("%s %s\n" % (now().strftime("%H:%M:%S"), fmt % a))

    def send(self, status, obj=None, text=None, ctype="application/json; charset=utf-8"):
        data = text.encode("utf-8") if text is not None else json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def drop(self):
        global fail_rate
        if random.random() < fail_rate:
            self.close_connection = True
            self.connection.close()
            return True
        return False

    def authed(self):
        if self.headers.get("Authorization") == "Bearer " + args.token:
            return True
        self.send(401, {"error": "トークンがないか、違います"})
        return False

    def body(self):
        n = int(self.headers.get("Content-Length") or 0)
        raw = self.rfile.read(n) if n else b""
        try:
            return json.loads(raw.decode("utf-8") or "{}")
        except ValueError:
            raise Fail(400, "JSON が読めません")

    def do_GET(self):
        u = urlsplit(self.path)
        if u.path.startswith("/admin/"):
            return self.admin(u)
        if self.drop():
            return
        with lock:
            if u.path == "/api/health":
                n = now()
                return self.send(200, {"ok": True, "now": {"date": n.strftime("%Y-%m-%d"), "hm": n.strftime("%H:%M"), "utc": utc_iso(n)}})
            if u.path == "/api/state":
                if not self.authed():
                    return
                since = parse_qs(u.query).get("since", [""])[0]
                if since == str(state["version"]):
                    return self.send(200, {"version": state["version"], "unchanged": True, "serverTime": utc_iso(now())})
                return self.send(200, full_state())
            m = re.match(r"^/t/([A-Za-z0-9_-]+)$", u.path)
            if m:
                t = next((x for x in state["tickets"] if x["publicKey"] == m.group(1)), None)
                if t is None:
                    return self.send(404, text="<!DOCTYPE html><p>整理券が見つかりません</p>", ctype="text/html; charset=utf-8")
                return self.send(200, text="<!DOCTYPE html><h1>%s</h1><p>%s</p>" % (
                    html.escape(t["code"]), STATUS_JA[t["status"]]), ctype="text/html; charset=utf-8")
        self.send(404, {"error": "パスが存在しません"})

    def do_POST(self):
        u = urlsplit(self.path)
        if u.path.startswith("/admin/"):
            return self.admin(u)
        if self.drop():
            return
        with lock:
            if not self.authed():
                return
            try:
                m = re.match(r"^/api/tickets/(\d+)/action$", u.path)
                if m:
                    return self.send(200, ticket_action(int(m.group(1)), self.body()))
                m = re.match(r"^/api/booths/([A-Z])/action$", u.path)
                if m:
                    return self.send(200, booth_action(m.group(1), self.body()))
            except Fail as f:
                return self.send(f.status, {"error": f.message})
        self.send(404, {"error": "パスが存在しません"})

    def admin(self, u):
        global fail_rate, fixed_now
        q = {k: v[0] for k, v in parse_qs(u.query, keep_blank_values=True).items()}
        with lock:
            if u.path == "/admin/list":
                lines = ["%s id=%d key=%s status=%s booth=%s type=%s slot=%s people=%d" % (
                    t["code"], t["id"], t["publicKey"], t["status"], t["boothId"], t["type"], t["slotTime"] or "", t["people"])
                    for t in state["tickets"]]
                lines += ["booth %s status=%s current=%s" % (b["id"], b["status"], b["currentId"]) for b in state["booths"].values()]
                return self.send(200, text="\n".join(lines) + "\n", ctype="text/plain; charset=utf-8")
            if u.path == "/admin/fail":
                fail_rate = float(q.get("rate", "0"))
                return self.send(200, text="fail_rate=%s\n" % fail_rate, ctype="text/plain")
            if u.path == "/admin/now":
                fixed_now = q.get("t") or None
                return self.send(200, text="now=%s\n" % now().strftime("%H:%M"), ctype="text/plain")
            if u.path == "/admin/reset":
                reset()
                return self.send(200, text="reset\n", ctype="text/plain")
        self.send(404, text="unknown admin path\n", ctype="text/plain")


def main():
    global args, fixed_now, fail_rate
    ap = argparse.ArgumentParser(description="本番の受付 API の偽物 (中継のテスト用)")
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=18788)
    ap.add_argument("--token", default="test-staff", help="STAFF_TOKEN の代わり")
    ap.add_argument("--now", default=None, help="いまの時刻 (日本時間) を固定する 例 14:00")
    ap.add_argument("--fail-rate", type=float, default=0.0)
    args = ap.parse_args()
    fixed_now, fail_rate = args.now, args.fail_rate
    reset()
    print("fake kiosk on http://%s:%d/  now=%s  token=%s" % (args.host, args.port, now().strftime("%H:%M"), args.token))
    sys.stdout.flush()
    ThreadingHTTPServer((args.host, args.port), Handler).serve_forever()


if __name__ == "__main__":
    main()
