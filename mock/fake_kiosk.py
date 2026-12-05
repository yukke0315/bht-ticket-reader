#!/usr/bin/env python3
"""本番の受付 API (robot-kiosk, Cloudflare Workers) の偽物。中継 (relay/relay.py) を本番に触らずに試すため。

API 仕様書 (ロボット体験 受付システム API 仕様書) のうち、中継が使うところだけを同じ形で真似る。
  GET  /api/health
  GET  /api/state                         (Bearer トークン)
  POST /api/tickets/:id/action            call recall absent restore (position: call front back) cancel people
                                          print (terminal。受付端末 T2s に印刷を頼む。2026-12-05 の API 変更)
  GET  /api/print-jobs/:id                印刷の依頼の状態 pending printing done failed expired
  POST /api/tickets                       発券 (201)。受付休止・停止中のブースは 409
  POST /api/reception                     受付休止 {"paused": true}
  POST /api/booths/:id/action             start end prep idle stop callNext lanes
                                          (同時体験数 lanes: 空いている台があれば体験中でも start できる。
                                           end は lane か ticketId で終える組を選ぶ。2026-12-04 の API 変更を真似る)
  GET  /t/:publicKey                      呼出状況ページ (HTML)。整理券がなければ 404
本番より厳しめにしてある: 体験中のブースへの start、別ブースの券での start、不在の券での start は 409。

テスト用の管理 API (認証なし、偽物だけ):
  GET  /admin/list                        券を 1 行ずつ (code id publicKey status booth type slot people)
  POST /admin/fail?rate=1                 応答せず切断する確率 (0..1)
  POST /admin/now?t=14:00                 いまの時刻 (日本時間) を固定する。t= 空で実時刻
  POST /admin/printer?mode=ok&name=T2S-01&expire=120
                                          偽の受付端末。ok = 1 秒で受け取り 2.5 秒で done、fail = 用紙切れで failed、
                                          off = 受け取らない (expire 秒で expired)。名前の違う terminal 指定は受け取らない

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
import time
printer = {"mode": "ok", "name": "T2S-01", "expire": 120.0}   # 偽の受付端末
print_jobs = []   # {"id", "ticketId", "terminal", "requested" (monotonic), "requestedAt", ...}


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
             "calledAt": None, "startedAt": None, "lane": None, "absentAt": None, "queueKey": None}
        if status == "absent":
            t["absentAt"] = utc_iso(issued + dt.timedelta(hours=2, minutes=i))
        if status == "done":
            t["startedAt"] = utc_iso(issued + dt.timedelta(hours=3))
        tickets.append(t)
    state.clear()
    state.update(version=1, tickets=tickets, paused=False,
                 booths={b: {"id": b, "name": "体験" + b, "status": "idle", "lanes": 1, "running": {}}
                         for b in "ABC"})   # running は 台の番号 -> 整理券の id


def bump():
    state["version"] += 1


def order_key(t):
    """待ちの並び順 (分, id)。先頭・最後に戻した券は queueKey (分) で並ぶ"""
    if t.get("queueKey") is not None:
        return (t["queueKey"], t["id"])
    if t["type"] == "slot":
        h, m = t["slotTime"].split(":")
        return (int(h) * 60 + int(m), t["id"])
    j = dt.datetime.fromisoformat(t["issuedAt"].replace("Z", "+00:00")).astimezone(JST)
    return (j.hour * 60 + j.minute, t["id"])


def waiting(booth=None):
    w = [t for t in state["tickets"] if t["status"] in ("waiting", "called") and (booth is None or t["boothId"] == booth)]
    return sorted(w, key=order_key)


def ticket_by_id(i):
    return next((t for t in state["tickets"] if t["id"] == i), None)


def running_tickets(b):
    """体験中の組 (台の順)"""
    return [(lane, ticket_by_id(tid)) for lane, tid in sorted(b["running"].items())]


def slot_capacity(booth):
    return CONFIG["capacity"] * state["booths"][booth]["lanes"]


def booth_view(b):
    run = running_tickets(b)
    current = min((t for _, t in run), key=lambda t: t["startedAt"], default=None)   # いちばん早く始めた組
    w = waiting(b["id"])
    done = [t for t in state["tickets"] if t["boothId"] == b["id"] and t["status"] == "done"]
    return {"id": b["id"], "name": b["name"], "status": b["status"],
            "startedAt": current["startedAt"] if current else None,
            "lanes": b["lanes"], "slotCapacity": CONFIG["capacity"] * b["lanes"],
            "running": [{"lane": lane, "ticket": t} for lane, t in run],
            "current": current, "next": w[0] if w else None, "waitingCount": len(w),
            "queueEstimateMin": len(w) * CONFIG["experienceMinutes"], "nextSlot": None,
            "doneGroups": len(done), "donePeople": sum(t["people"] for t in done), "avgDurationSec": None}


def full_state():
    n = now()
    return {"version": state["version"], "serverTime": utc_iso(n), "date": n.strftime("%Y-%m-%d"),
            "now": n.strftime("%H:%M"), "config": CONFIG, "receptionPaused": state["paused"],
            "booths": [booth_view(state["booths"][b]) for b in "ABC"], "slots": [],
            "waiting": waiting(), "absent": sorted((t for t in state["tickets"] if t["status"] == "absent"),
                             key=lambda t: t.get("absentAt") or "", reverse=True),   # 最近不在にした順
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
        t["status"], t["absentAt"] = "absent", utc_iso(now())
    elif a == "restore":
        if st not in ("absent", "cancelled"):
            raise Fail(409, "この整理券は戻せません")
        pos = body.get("position")
        if pos not in (None, "call", "front", "back"):
            raise Fail(400, "戻し方が正しくありません")
        keys = [order_key(x)[0] for x in waiting(t["boothId"])]
        if pos == "front":
            t["queueKey"] = (min(keys) if keys else order_key(t)[0]) - 0.01
        elif pos == "back":
            t["queueKey"] = (max(keys) if keys else order_key(t)[0]) + 0.01
        t["status"] = "called" if pos == "call" else "waiting"
        if pos == "call":
            t["calledAt"] = utc_iso(now())
        t["absentAt"] = None
    elif a == "cancel":
        if st in ("in_booth", "done"):
            raise Fail(409, "体験中・体験済みの整理券は取り消せません")
        t["status"] = "cancelled"
    elif a == "print":
        if st == "cancelled":
            raise Fail(409, "取り消した整理券は印刷できません")
        term = body.get("terminal") or None
        job = {"id": len(print_jobs) + 1, "ticketId": t["id"], "terminal": term, "status": "pending",
               "requested": time.monotonic(), "requestedAt": utc_iso(now()), "claimedBy": None, "doneAt": None, "error": None}
        print_jobs.append(job)
        return {"ticket": t, "printJob": job_view(job)}
    elif a == "people":
        n = body.get("people")
        if not isinstance(n, int) or not 1 <= n <= CONFIG["capacity"]:
            raise Fail(400, "人数は 1〜%d 人にしてください" % CONFIG["capacity"])
        if t["type"] == "slot" and n > t["people"] and slot_used(t["boothId"], t["slotTime"], t["id"]) + n > slot_capacity(t["boothId"]):
            raise Fail(409, "この時間枠の残りが足りません")
        t["people"] = n
        t["children"] = min(t["children"], n)
    else:
        raise Fail(400, "知らない操作です")
    bump()
    return {"ticket": t}


def job_view(job):
    """偽の受付端末を時間で進めてから返す (受付端末は 2 秒ごとに見に来る、の代わり)"""
    age = time.monotonic() - job["requested"]
    takes = printer["mode"] != "off" and job["terminal"] in (None, printer["name"])
    if job["status"] in ("pending", "printing"):
        if not takes:
            if age >= printer["expire"]:
                job["status"] = "expired"
        elif age >= 2.5:
            job["claimedBy"] = printer["name"]
            job["doneAt"] = utc_iso(now())
            if printer["mode"] == "fail":
                job["status"], job["error"] = "failed", "用紙がありません"
            else:
                job["status"] = "done"
        elif age >= 1.0:
            job["status"], job["claimedBy"] = "printing", printer["name"]
    return {k: v for k, v in job.items() if k != "requested"}


def issue(body):
    b = state["booths"].get(body.get("boothId"))
    if b is None:
        raise Fail(404, "ブースが見つかりません")
    if state["paused"]:
        raise Fail(409, "受付を休止しています")
    if b["status"] == "stop":
        raise Fail(409, "このブースは停止中です")
    typ, n = body.get("type"), body.get("people")
    if typ not in ("slot", "queue"):
        raise Fail(400, "種類が正しくありません")
    if not isinstance(n, int) or not 1 <= n <= CONFIG["capacity"]:
        raise Fail(400, "人数は 1〜%d 人にしてください" % CONFIG["capacity"])
    if typ == "slot":
        raise Fail(400, "偽物は順番待ちだけ発券できます")
    num = 1 + max([int(t["code"][2:]) for t in state["tickets"] if t["boothId"] == b["id"]] or [0])
    code = "%s-%03d" % (b["id"], num)
    t = {"id": len(state["tickets"]) + 1, "code": code, "publicKey": public_key(code), "boothId": b["id"], "type": "queue",
         "slotTime": None, "people": n, "children": min(int(body.get("children") or 0), n), "status": "waiting",
         "source": "staff", "issuedAt": utc_iso(now()), "calledAt": None, "startedAt": None, "lane": None,
         "absentAt": None, "queueKey": None}
    keys = [order_key(x)[0] for x in waiting(b["id"])]
    t["queueKey"] = max(keys + [order_key(t)[0]]) + 0.01   # 発券した券は待ちの最後
    state["tickets"].append(t)
    bump()
    return {"ticket": t, "boothName": b["name"], "eventName": CONFIG["eventName"]}


def booth_action(bid, body):
    b = state["booths"].get(bid)
    if b is None:
        raise Fail(404, "ブースが見つかりません")
    a = body.get("action")
    if a == "start":
        free = [n for n in range(1, b["lanes"] + 1) if n not in b["running"]]
        lane = body.get("lane")
        if lane is not None:   # 台を指定して始める (2026-12-05)
            if not isinstance(lane, int) or not 1 <= lane <= b["lanes"]:
                raise Fail(400, "台の番号は 1〜%d で指定してください" % b["lanes"])
            if lane in b["running"]:
                raise Fail(409, "%d 台目は体験中です" % lane)
            free = [lane]
        if not free:
            raise Fail(409, "すでに体験中です" if b["lanes"] == 1 else "%d 台とも体験中です" % b["lanes"])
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
        t["status"], t["startedAt"], t["lane"] = "in_booth", utc_iso(now()), free[0]
        b["running"][free[0]] = t["id"]
        b["status"] = "running"
    elif a == "end":
        if not b["running"]:
            raise Fail(409, "体験中ではありません")
        if body.get("lane") is not None:
            lane = body["lane"]
            if lane not in b["running"]:
                raise Fail(409, "その台は体験中ではありません")
        elif body.get("ticketId") is not None:
            lane = next((n for n, tid in b["running"].items() if tid == body["ticketId"]), None)
            if lane is None:
                raise Fail(409, "その台は体験中ではありません")
        elif len(b["running"]) == 1:
            lane = next(iter(b["running"]))
        else:
            raise Fail(409, "どの台の体験を終えるか選んでください")
        ticket_by_id(b["running"].pop(lane))["status"] = "done"
        if not b["running"]:
            b["status"] = "prep"
    elif a == "lanes":
        n = body.get("lanes")
        if not isinstance(n, int) or not 1 <= n <= 4:
            raise Fail(400, "同時体験数は 1〜4 で指定してください")
        busy = [x for x in b["running"] if x > n]
        if busy:
            raise Fail(409, "ブース %s は %d 台目が体験中です。終わってから減らしてください" % (bid, max(busy)))
        b["lanes"] = n
    elif a in ("prep", "idle", "stop"):
        if b["running"]:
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
            m = re.match(r"^/api/print-jobs/(\d+)$", u.path)
            if m:
                if not self.authed():
                    return
                i = int(m.group(1))
                if not 1 <= i <= len(print_jobs):
                    return self.send(404, {"error": "印刷の依頼が見つかりません"})
                return self.send(200, {"printJob": job_view(print_jobs[i - 1])})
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
                if u.path == "/api/tickets":
                    return self.send(201, issue(self.body()))
                if u.path == "/api/reception":
                    state["paused"] = bool(self.body().get("paused"))
                    bump()
                    return self.send(200, {"ok": True})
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
                lines += ["booth %s status=%s lanes=%d running=%s" % (b["id"], b["status"], b["lanes"],
                          ",".join("%d:%s" % (n, ticket_by_id(tid)["code"]) for n, tid in sorted(b["running"].items())))
                          for b in state["booths"].values()]
                return self.send(200, text="\n".join(lines) + "\n", ctype="text/plain; charset=utf-8")
            if u.path == "/admin/fail":
                fail_rate = float(q.get("rate", "0"))
                return self.send(200, text="fail_rate=%s\n" % fail_rate, ctype="text/plain")
            if u.path == "/admin/now":
                fixed_now = q.get("t") or None
                return self.send(200, text="now=%s\n" % now().strftime("%H:%M"), ctype="text/plain")
            if u.path == "/admin/printer":
                printer["mode"] = q.get("mode", printer["mode"])
                printer["name"] = q.get("name", printer["name"])
                printer["expire"] = float(q.get("expire", printer["expire"]))
                return self.send(200, text="printer=%s\n" % printer, ctype="text/plain")
            if u.path == "/admin/reset":
                del print_jobs[:]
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
