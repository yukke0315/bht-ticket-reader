#!/usr/bin/env python3
"""BHT と受付 API (robot-kiosk) のあいだに立つ中継。会場の PC で動かす。

BHT (WinCE 6.0) は本番サーバーの HTTPS (TLS 1.2 + ECDSA 証明書 + SNI) を話せないので、
会場の Wi-Fi の中だけで BHT -> この PC を http で受け、ここから本番へ HTTPS で送る。
STAFF_TOKEN はこの PC の relay.ini にだけ置き、BHT には持たせない。
BHT からの要求は relay.ini の reader_key (BHT の ticket.ini と同じ値) を X-Reader-Key ヘッダーで確かめる。

BHT 向けの API (応答は key=value の行、UTF-8。業務上の結果はすべて HTTP 200):
  GET  /tickets/{publicKey}?booth=A
  POST /tickets/{publicKey}/start      本文 booth=A&people=3
  GET  /booths/A/queue                 ブースの待ち一覧 (呼び出し・待ち一覧の画面用)
  POST /booths/A/call                  本文 ticket=<id>  その券を呼び出す (呼出中なら呼び直す)
  GET  /health                         中継と本番の死活 (人が見る用)

  {publicKey} はレシートの QR (https://…/t/<publicKey>) の最後の部分。
  result=ok|warn|ng  reason=<理由コード>  number=A-001  booth=A  kind=slot|queue  slot=14:00
  people=3  children=1  capacity=4 (1 組の上限)  current=A-003 (ブースで体験中の番号)  started_at=2026-12-04T14:02:10 (日本時間)
  message=<サーバーの日本語のエラー文>  dup=1 (30 秒以内の同じ開始の再送)
  ng:   not_found  used  closed (体験済みか取消)  other_booth  booth_stopped  server (message あり)  auth
  warn: absent  not_called  early  late  busy (全部の台が体験中。開始すると、いちばん早く始めた組を終了する)
  lanes=2 (同時体験数)  running=A-002,A-003 (体験中の番号、台の順)
  queue: result=ok booth=A status=running waiting=5 current=A-010
         item=<id>,<番号>,<slot|queue>,<枠>,<人数>,<waiting|called>  (案内する順、最大 30 行)
  call:  result=ok number= kind= slot= people=  /  ng reason=not_waiting (もう待ちにない) か server
  本番に届かないときは HTTP 502 (BHT は通信エラーとして扱い、開始なら ENT で再送できる)

開始の手順 (本番の API を順に呼ぶ):
  人数が違えば tickets/:id/action people -> 不在なら restore
  -> 全部の台が体験中なら booths/:id/action end (ticketId = いちばん早く始めた組)
  -> booths/:id/action start (ticketId)。空いている台があれば誰も終えずに始める (同時体験数、2026-12-04 の API 変更)

  python relay/relay.py                 relay.ini を読む (relay.ini.sample を写して書く)
  python relay/relay.py --ini other.ini
"""
import argparse
import datetime as dt
import json
import os
import sys
import threading
import time
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, quote, urlsplit

JST = dt.timezone(dt.timedelta(hours=9))
EARLY_MIN = 5          # 枠の 5 分前から通せる
DUP_WINDOW = 30.0      # 同じ券・同じ人数の開始がこの秒数以内に来たら ok dup=1
QUEUE_MAX = 30         # 待ち一覧で BHT に返す件数の上限


class Upstream(Exception):
    """本番に届かない、または応答が読めない (BHT には 502)"""


class ApiError(Exception):
    """本番がエラーを返した (4xx)。message は画面にそのまま出せる日本語"""
    def __init__(self, status, message):
        super().__init__(message)
        self.status, self.message = status, message


class Kiosk:
    def __init__(self, base, token, timeout):
        self.base, self.token, self.timeout = base.rstrip("/"), token, timeout

    def call(self, method, path, body=None, auth=True):
        data = json.dumps(body).encode("utf-8") if body is not None else None
        req = urllib.request.Request(self.base + path, data=data, method=method)
        if auth:
            req.add_header("Authorization", "Bearer " + self.token)
        if data is not None:
            req.add_header("Content-Type", "application/json")
        req.add_header("User-Agent", "bht-relay/1")
        try:
            with urllib.request.urlopen(req, timeout=self.timeout) as res:
                raw = res.read()
                return res.status, raw
        except urllib.error.HTTPError as e:
            raw = e.read()
            if e.code == 401:
                log("本番が 401: relay.ini の token が違います")
                raise Upstream("中継のトークンが違います")
            if e.code >= 500:
                log("本番が HTTP %d: %s" % (e.code, error_text(raw)))
                raise Upstream("本番のエラー (HTTP %d)" % e.code)
            return e.code, raw
        except (urllib.error.URLError, OSError) as e:
            log("本番につながりません: %s" % getattr(e, "reason", e))
            raise Upstream("本番につながりません")

    def json(self, method, path, body=None):
        status, raw = self.call(method, path, body)
        if status >= 400:
            raise ApiError(status, error_text(raw) or "サーバーがエラーを返しました (HTTP %d)" % status)
        try:
            return json.loads(raw.decode("utf-8"))
        except ValueError:
            log("本番の応答が JSON ではありません: %r" % raw[:200])
            raise Upstream("本番の応答が変です")

    def state(self):
        return self.json("GET", "/api/state")

    def page_exists(self, public_key):
        """呼出状況ページがあるか (一覧に出ない体験済み・取消の券を見分ける)"""
        status, _ = self.call("GET", "/t/" + quote(public_key, safe=""), auth=False)
        return status == 200


def log(msg):
    sys.stdout.write("%s %s\n" % (time.strftime("%H:%M:%S"), msg))
    sys.stdout.flush()


def error_text(raw):
    try:
        return str(json.loads(raw.decode("utf-8")).get("error", ""))[:60]
    except (ValueError, AttributeError):
        return ""


def kv(**fields):
    out = []
    for k, v in fields.items():
        if v is None or v == "":
            continue
        v = str(v).replace("\r", " ").replace("\n", " ")
        out.append("%s=%s\n" % (k, v))
    return "".join(out)


def minutes(hm):
    h, m = hm.split(":")
    return int(h) * 60 + int(m)


def jst_time(utc_iso):
    """"2026-12-04T05:02:10.000Z" -> "2026-12-04T14:02:10" (日本時間)"""
    if not utc_iso:
        return ""
    t = dt.datetime.fromisoformat(utc_iso.replace("Z", "+00:00"))
    return t.astimezone(JST).strftime("%Y-%m-%dT%H:%M:%S")


class Relay:
    def __init__(self, kiosk):
        self.kiosk = kiosk
        self.lock = threading.Lock()
        self.started = {}    # publicKey -> (time.time(), people, number, booth, started_at)

    # ---- 状態から券を探す ----
    @staticmethod
    def running(b):
        """体験中の組 (台の順)。running の無い古い API なら current の 1 組"""
        if not b:
            return []
        if "running" in b:
            return [r["ticket"] for r in b.get("running") or [] if r.get("ticket")]
        return [b["current"]] if b.get("current") else []

    @staticmethod
    def full(b):
        """全部の台が体験中か (同時体験数 lanes、無ければ 1)"""
        return len(Relay.running(b)) >= int((b or {}).get("lanes") or 1)

    @staticmethod
    def find(st, key):
        for t in st.get("waiting", []):
            if t.get("publicKey") == key:
                return t, None
        for t in st.get("absent", []):
            if t.get("publicKey") == key:
                return t, None
        for b in st.get("booths", []):
            for t in Relay.running(b):
                if t.get("publicKey") == key:
                    return t, b
        return None, None

    @staticmethod
    def booth(st, bid):
        return next((b for b in st.get("booths", []) if b.get("id") == bid), None)

    def info(self, t, b, st):
        # current は開始すると終える組 (全部の台が埋まっているときだけ。いちばん早く始めた組 = booths[].current)
        cur = (b or {}).get("current") if self.full(b) else None
        return dict(number=t["code"], booth=t["boothId"], kind=t["type"], slot=t.get("slotTime") or "",
                    people=t["people"], children=t.get("children", 0),
                    capacity=st.get("config", {}).get("capacity", ""),
                    current=cur["code"] if cur and cur["id"] != t["id"] else "",
                    lanes=(b or {}).get("lanes") or "",
                    running=",".join(x["code"] for x in self.running(b)),
                    running_lanes=",".join("%d:%s" % (r.get("lane") or i + 1, r["ticket"]["code"])
                                           for i, r in enumerate((b or {}).get("running") or []) if r.get("ticket"))
                                  if (b or {}).get("running") is not None
                                  else ("1:" + b["current"]["code"] if b and b.get("current") else ""),
                    id=t["id"],   # 不在の券を戻すとき (restore) に使う
                    absent_at=jst_time(t.get("absentAt"))[11:16] if t.get("status") == "absent" else "")

    def judge(self, st, key, booth_id):
        """(result, reason, fields, ticket)"""
        t, in_booth = self.find(st, key)
        if t is None:
            rec = self.started.get(key)
            if rec:
                return "ng", "used", dict(number=rec[2], booth=rec[3], people=rec[1], started_at=rec[4]), None
            if self.kiosk.page_exists(key):
                return "ng", "closed", {}, None
            return "ng", "not_found", {}, None
        b = self.booth(st, booth_id or t["boothId"])
        fields = self.info(t, b, st)
        if in_booth is not None or t.get("status") in ("in_booth", "done"):
            fields["started_at"] = jst_time(t.get("startedAt"))
            return "ng", "used", fields, t
        if booth_id and t["boothId"] != booth_id:
            return "ng", "other_booth", fields, t
        if b is None:
            return "ng", "server", dict(fields, message="ブース %s がありません" % booth_id), t
        if b.get("status") == "stop":
            return "ng", "booth_stopped", fields, t
        reason = None
        if t.get("status") == "absent":
            reason = "absent"
        elif t["type"] == "queue" and t.get("status") != "called" and (b.get("next") or {}).get("id") != t["id"]:
            reason = "not_called"
        elif t["type"] == "slot" and t.get("slotTime"):
            now = minutes(st["now"])
            slot = minutes(t["slotTime"])
            if now < slot - EARLY_MIN:
                reason = "early"
            elif now >= slot + int(st.get("config", {}).get("slotMinutes", 15)):
                reason = "late"
        if reason is None and self.full(b):
            reason = "busy"
        return ("warn" if reason else "ok"), reason or "", fields, t

    # ---- BHT の要求 ----
    def lookup(self, key, booth_id):
        st = self.kiosk.state()
        result, reason, fields, _ = self.judge(st, key, booth_id)
        return kv(result=result, reason=reason, **fields)

    def start(self, key, booth_id, people):
        with self.lock:
            rec = self.started.get(key)
            if rec and time.time() - rec[0] < DUP_WINDOW and rec[1] == people:
                return kv(result="ok", number=rec[2], booth=rec[3], people=rec[1], started_at=rec[4], dup=1)
            st = self.kiosk.state()
            result, reason, fields, t = self.judge(st, key, booth_id)
            if result == "ng":
                return kv(result=result, reason=reason, **fields)
            bid = booth_id or t["boothId"]
            try:
                if people != t["people"]:
                    self.kiosk.json("POST", "/api/tickets/%d/action" % t["id"], {"action": "people", "people": people})
                if t.get("status") == "absent":
                    self.kiosk.json("POST", "/api/tickets/%d/action" % t["id"], {"action": "restore"})
                b = self.booth(st, bid)
                if b and self.full(b) and b.get("current"):
                    self.kiosk.json("POST", "/api/booths/%s/action" % bid, {"action": "end", "ticketId": b["current"]["id"]})
                self.kiosk.json("POST", "/api/booths/%s/action" % bid, {"action": "start", "ticketId": t["id"]})
            except ApiError as e:
                return kv(result="ng", reason="server", message=e.message, **fields)
            started_at = dt.datetime.now(JST).strftime("%Y-%m-%dT%H:%M:%S")
            self.started[key] = (time.time(), people, t["code"], t["boothId"], started_at)
            return kv(result="ok", number=t["code"], booth=t["boothId"], people=people,
                      children=min(t.get("children", 0), people), started_at=started_at)

    def queue(self, booth_id):
        """ブースの待ち (呼出中を含む、案内する順) と体験中の番号"""
        st = self.kiosk.state()
        b = self.booth(st, booth_id)
        if b is None:
            return kv(result="ng", reason="server", message="ブース %s がありません" % booth_id)
        w = [t for t in st.get("waiting", []) if t.get("boothId") == booth_id]
        cur = b.get("current")
        out = kv(result="ok", booth=booth_id, status=b.get("status"), waiting=len(w),
                 current=cur["code"] if cur else "")
        for t in w[:QUEUE_MAX]:
            out += "item=%d,%s,%s,%s,%d,%s\n" % (t["id"], t["code"], t["type"], t.get("slotTime") or "",
                                                 t["people"], t.get("status", ""))
        return out

    def call(self, booth_id, ticket_id):
        """待ちの券を呼び出す (呼出中なら呼び直す)。BHT が画面に出していた券を id で指定する"""
        with self.lock:
            st = self.kiosk.state()
            t = next((x for x in st.get("waiting", []) if x.get("id") == ticket_id), None)
            if t is None or t.get("boothId") != booth_id:
                return kv(result="ng", reason="not_waiting")
            fields = dict(number=t["code"], booth=t["boothId"], kind=t["type"], slot=t.get("slotTime") or "",
                          people=t["people"])
            try:
                self.kiosk.json("POST", "/api/tickets/%d/action" % t["id"], {"action": "call"})
            except ApiError as e:
                return kv(result="ng", reason="server", message=e.message, **fields)
            log("呼出 %s" % t["code"])
            return kv(result="ok", **fields)


def valid_key(k):
    return 8 <= len(k) <= 64 and all(c.isalnum() or c in "-_" for c in k)


def valid_booth(b):
    return len(b) == 1 and "A" <= b <= "Z"


def make_handler(relay, reader_key, kiosk):
    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.0"

        def log_message(self, fmt, *a):
            sys.stdout.write("%s %s %s\n" % (time.strftime("%H:%M:%S"), self.client_address[0], fmt % a))

        def reply(self, status, text):
            data = text.encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", "text/plain; charset=utf-8")
            self.send_header("Content-Length", str(len(data)))
            self.send_header("Connection", "close")
            self.end_headers()
            self.wfile.write(data)
            sys.stdout.write("  -> " + text.replace("\n", " ") + "\n")
            sys.stdout.flush()

        def run(self, fn):
            if reader_key and self.headers.get("X-Reader-Key", "") != reader_key:
                return self.reply(200, kv(result="ng", reason="auth"))
            try:
                self.reply(200, fn())
            except Upstream as e:
                self.reply(502, kv(result="error", message=str(e)))
            except Exception as e:   # 中継が落ちないように
                log("中継のエラー: %r" % e)
                self.reply(500, kv(result="error", message="中継のエラー"))

        def do_GET(self):
            u = urlsplit(self.path)
            q = {k: v[0] for k, v in parse_qs(u.query).items()}
            parts = u.path.strip("/").split("/")
            if u.path == "/health":
                try:
                    status, raw = kiosk.call("GET", "/api/health", auth=False)
                    now = json.loads(raw.decode("utf-8"))["now"]["hm"]
                    return self.reply(200, kv(result="ok", upstream=kiosk.base, now=now))
                except (Upstream, ValueError, KeyError) as e:
                    return self.reply(502, kv(result="error", message=str(e)))
            if len(parts) == 2 and parts[0] == "tickets" and valid_key(parts[1]):
                return self.run(lambda: relay.lookup(parts[1], q.get("booth", "")))
            if len(parts) == 3 and parts[0] == "booths" and valid_booth(parts[1]) and parts[2] == "queue":
                return self.run(lambda: relay.queue(parts[1]))
            self.reply(404, kv(result="error", message="not found"))

        def do_POST(self):
            u = urlsplit(self.path)
            parts = u.path.strip("/").split("/")
            n = int(self.headers.get("Content-Length") or 0)
            form = {k: v[0] for k, v in parse_qs(self.rfile.read(n).decode("ascii", "replace")).items()}
            if len(parts) == 3 and parts[0] == "tickets" and parts[2] == "start" and valid_key(parts[1]):
                p = form.get("people", "")
                if not p.isdigit() or not 1 <= int(p) <= 20:
                    return self.reply(200, kv(result="ng", reason="bad_count"))
                return self.run(lambda: relay.start(parts[1], form.get("booth", ""), int(p)))
            if len(parts) == 3 and parts[0] == "booths" and valid_booth(parts[1]) and parts[2] == "call":
                tid = form.get("ticket", "")
                if not tid.isdigit() or len(tid) > 9:
                    return self.reply(200, kv(result="ng", reason="not_waiting"))
                return self.run(lambda: relay.call(parts[1], int(tid)))
            self.reply(404, kv(result="error", message="not found"))

    return Handler


def load_ini(path):
    cfg = {}
    for line in open(path, encoding="utf-8-sig"):
        line = line.strip()
        if not line or line[0] in "#;" or "=" not in line:
            continue
        k, v = line.split("=", 1)
        cfg[k.strip()] = v.strip()
    return cfg


def main():
    here = os.path.dirname(os.path.abspath(__file__))
    ap = argparse.ArgumentParser(description="BHT と受付 API の中継")
    ap.add_argument("--ini", default=os.path.join(here, "relay.ini"))
    a = ap.parse_args()
    if not os.path.exists(a.ini):
        sys.exit("%s がありません (relay.ini.sample を写して token= などを書く)" % a.ini)
    cfg = load_ini(a.ini)
    for k in ("upstream", "token"):
        if not cfg.get(k):
            sys.exit("%s に %s= がありません" % (a.ini, k))
    if not cfg.get("reader_key"):
        print("注意: reader_key= が空なので、同じ Wi-Fi の誰でも開始を記録できます")
    host, _, port = cfg.get("listen", "0.0.0.0:8080").rpartition(":")
    kiosk = Kiosk(cfg["upstream"], cfg["token"], float(cfg.get("timeout", "8")))
    relay = Relay(kiosk)
    server = ThreadingHTTPServer((host or "0.0.0.0", int(port)), make_handler(relay, cfg.get("reader_key", ""), kiosk))
    print("relay on http://%s:%s/ -> %s" % (host or "0.0.0.0", port, kiosk.base))
    sys.stdout.flush()
    server.serve_forever()


if __name__ == "__main__":
    main()
