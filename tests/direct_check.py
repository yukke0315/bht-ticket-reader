"""端末が受付 API を直接呼ぶ部分 (app/src/Direct.cs) が、中継 (relay/relay.py) と同じ答えを返すかを確かめる。

偽の受付 API (mock/fake_kiosk.py) を立て、同じ券を中継と Direct.cs (tests/DirectCheck.cs を mcs でビルド) の
両方に聞いて、応答 (key=value 行) を比べる。開始も同じ手順を両方で流し、偽の API の状態を比べる。

  python3 tests/direct_check.py          (Mono の mcs と mono が要る。brew install mono)
"""
import json
import os
import re
import subprocess
import sys
import tempfile
import time
import urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
KIOSK_PORT, RELAY_PORT = 18797, 18098
KIOSK = "http://127.0.0.1:%d" % KIOSK_PORT
RELAY = "http://127.0.0.1:%d" % RELAY_PORT
TOKEN = "test-staff"
TMP = tempfile.mkdtemp(prefix="direct_check_")
EXE = os.path.join(TMP, "DirectCheck.exe")


def http(url, data=None, headers=None):
    req = urllib.request.Request(url, data=data, method="POST" if data is not None else "GET", headers=headers or {})
    try:
        return urllib.request.urlopen(req, timeout=10).read().decode("utf-8")
    except urllib.error.HTTPError as e:
        return e.read().decode("utf-8")


def build():
    src = [os.path.join(ROOT, "app", "src", f) for f in ("Direct.cs", "Protocol.cs", "Http.cs")]
    src.append(os.path.join(ROOT, "tests", "DirectCheck.cs"))
    subprocess.check_call(["mcs", "-nologo", "-warnaserror+", "-r:System.Windows.Forms.dll", "-out:" + EXE] + src)


def wait(url):
    for _ in range(50):
        try:
            urllib.request.urlopen(url, timeout=1)
            return
        except Exception:
            time.sleep(0.1)
    sys.exit("起動しません: " + url)


def tickets():
    out = []
    for line in http(KIOSK + "/admin/list").splitlines():
        f = line.split()
        if len(f) >= 3 and f[2].startswith("key="):
            out.append((f[0], f[2][4:]))
    return out


def norm(body):
    """started_at は呼んだ時刻なので比べない"""
    lines = sorted(l for l in body.strip().splitlines() if not l.startswith("started_at=") or "T" not in l[11:])
    return "\n".join(lines)


def relay(method, path, body=None):
    return http(RELAY + path, body.encode() if body else None, {"X-Reader-Key": "k" * 24})


def direct(*args):
    r = subprocess.run(["mono", EXE, KIOSK, TOKEN] + list(args), capture_output=True, text=True)
    # Mono が終わるときの警告 (abort_threads: …) が標準出力に混ざることがあるので落とす
    return re.sub(r"abort_threads: [^\n]*?will ignore it ?", "", r.stdout)


def main():
    build()
    ini = os.path.join(TMP, "relay.ini")
    open(ini, "w").write("upstream=%s\ntoken=%s\nreader_key=%s\nlisten=127.0.0.1:%d\ntimeout=3\n"
                         % (KIOSK, TOKEN, "k" * 24, RELAY_PORT))
    procs = []
    fails = 0
    try:
        procs.append(subprocess.Popen([sys.executable, os.path.join(ROOT, "mock", "fake_kiosk.py"),
                                       "--port", str(KIOSK_PORT), "--token", TOKEN, "--now", "14:00"],
                                      stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL))
        wait(KIOSK + "/api/health")

        def start_relay():
            p = subprocess.Popen([sys.executable, os.path.join(ROOT, "relay", "relay.py"), "--ini", ini],
                                 stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            procs.append(p)
            wait(RELAY + "/health")
            return p

        rp = start_relay()
        keys = [k for _, k in tickets()] + ["NoSuchTicket12345678"]

        # ---- 照会: 時刻とブースを変えて全部の券 ----
        n = 0
        for t in ("13:30", "14:00", "14:20", "15:30"):
            http(KIOSK + "/admin/now?t=" + t, b"")
            for booth in ("A", "B", ""):
                for k in keys:
                    a = norm(relay("GET", "/tickets/%s?booth=%s" % (k, booth)))
                    b = norm(direct("lookup", k, booth))
                    n += 1
                    if a != b:
                        fails += 1
                        print("違う: lookup %s booth=%s now=%s\n  relay : %s\n  direct: %s"
                              % (k, booth, t, a.replace("\n", " "), b.replace("\n", " ")))
        print("照会 %d 件を比べた" % n)

        # ---- 開始: 同じ手順を中継と直接で流して、応答と偽の API の状態を比べる ----
        # 同時体験数 1 と 2 の両方で。2 のときは 2 組目までは誰も終えずに始まり、3 組目でいちばん早い組を終える
        http(KIOSK + "/admin/now?t=14:00", b"")
        ts = tickets()
        steps = [(ts[1][1], "A", 3), (ts[2][1], "A", 2), (ts[0][1], "A", 2), (ts[1][1], "A", 3),
                 (ts[-1][1], "A", 1), (ts[5][1], "A", 2), (ts[6][1], "A", 1)]
        for lanes in (1, 2):
            results = {}
            for who in ("relay", "direct"):
                http(KIOSK + "/admin/reset", b"")
                if lanes != 1:
                    http(KIOSK + "/api/booths/A/action", json.dumps({"action": "lanes", "lanes": lanes}).encode(),
                         {"Authorization": "Bearer " + TOKEN, "Content-Type": "application/json"})
                rp.terminate(); rp.wait()
                rp = start_relay()       # 中継の「30 秒以内の再送」の記憶を消す
                if who == "relay":
                    out = [norm(relay("POST", "/tickets/%s/start" % k, "booth=%s&people=%d" % (b, p))) for k, b, p in steps]
                    # 開始のあと、全部の券の照会も比べる (体験中の 2 台目の券が used になるか など)
                    looks = [norm(relay("GET", "/tickets/%s?booth=A" % k)) for k in keys]
                else:   # 端末と同じく 1 つのプロセスで順に流す (開始した券と 30 秒以内の再送の記憶が残る)
                    args = ["start:%s:%s:%d" % st_ for st_ in steps] + ["lookup:%s:A" % k for k in keys]
                    allout = [norm(o) for o in direct("seq", *args).split("----\n")]
                    out, looks = allout[:len(steps)], allout[len(steps):]
                results[who] = (out, http(KIOSK + "/admin/list"), looks)
            for i, (a, b) in enumerate(zip(results["relay"][0], results["direct"][0])):
                if a != b:
                    fails += 1
                    print("違う: lanes=%d start #%d %s\n  relay : %s\n  direct: %s" % (
                        lanes, i, steps[i], a.replace("\n", " "), b.replace("\n", " ")))
            for k, a, b in zip(keys, results["relay"][2], results["direct"][2]):
                if a != b:
                    fails += 1
                    print("違う: lanes=%d 開始後の照会 %s\n  relay : %s\n  direct: %s" % (
                        lanes, k, a.replace("\n", " "), b.replace("\n", " ")))
            if results["relay"][1] != results["direct"][1]:
                fails += 1
                print("開始後の API の状態が違う\n--- relay\n%s--- direct\n%s" % (results["relay"][1], results["direct"][1]))
            print("同時体験数 %d: 開始 %d 手と、そのあとの照会 %d 件を比べた" % (lanes, len(steps), len(keys)))
            for st_, o in zip(steps, results["direct"][0]):
                print("  start %s booth=%s people=%d -> %s" % (st_[0][:6] + "…", st_[1], st_[2], o.replace("\n", " ")))
            print("  " + [l for l in results["direct"][1].splitlines() if l.startswith("booth A")][0])

        # ---- 台を指定して開始 (同時体験数 3): 2 台目に入れ、2 台目をもう一度指定すると前の組を終えて入れ替わる ----
        http(KIOSK + "/admin/reset", b"")
        http(KIOSK + "/api/booths/A/action", json.dumps({"action": "lanes", "lanes": 3}).encode(),
             {"Authorization": "Bearer " + TOKEN, "Content-Type": "application/json"})
        ts = tickets()
        code = dict((k, c) for c, k in ts)
        la = direct("seq", "start:%s:A:2:2" % ts[1][1], "lookup:%s:A" % ts[2][1], "start:%s:A:2:2" % ts[2][1],
                    "start:%s:A:2" % ts[0][1], "start:%s:A:1:4" % ts[5][1]).split("----\n")
        booth_a = [l for l in http(KIOSK + "/admin/list").splitlines() if l.startswith("booth A")][0]
        first_done = any(l.startswith(code[ts[1][1]] + " ") and "status=done" in l for l in http(KIOSK + "/admin/list").splitlines())
        print("台を指定: 2 台目 %s / 照会 %s / 入れ替え %s / 指定なし %s / 4 台目 %s" % (
            "lane=2" in la[0], "running_lanes=2:" + code[ts[1][1]] in la[1], "lane=2" in la[2],
            "lane=" not in la[3] and "result=ok" in la[3], "result=ng" in la[4]))
        print("  " + booth_a)
        want = "running=1:%s,2:%s" % (code[ts[0][1]], code[ts[2][1]])
        if not ("lane=2" in la[0] and "running_lanes=2:" + code[ts[1][1]] in la[1] and "lane=2" in la[2] and first_done
                and "result=ok" in la[3] and "result=ng" in la[4] and want in booth_a):
            fails += 1
            print("違う: 台を指定\n" + "----\n".join(la))

        # ---- 一覧から体験を終える: 体験中は run= 行 (台の順)。終えると 1 組減り、2 回目は not_running ----
        runs = [l[4:].split("|") for l in direct("list", "A").splitlines() if l.startswith("run=")]
        e1 = direct("end", "A", runs[1][4]) if len(runs) > 1 else ""
        runs2 = [l[4:].split("|") for l in direct("list", "A").splitlines() if l.startswith("run=")]
        e2 = direct("end", "A", runs[1][4]) if len(runs) > 1 else ""
        print("体験を終える: 体験中 %s -> 終了 %s (台 %s) -> 残り %s / 2 回目 %s" % (
            ",".join(r[0] + ":" + r[1] for r in runs), "result=ok" in e1, runs[1][0] if len(runs) > 1 else "-",
            ",".join(r[0] + ":" + r[1] for r in runs2), "reason=not_running" in e2))
        if not (len(runs) == 2 and all(re.match(r"^\d\d:\d\d$", r[3]) for r in runs) and "result=ok" in e1
                and "lane=" + runs[1][0] in e1 and [r[1] for r in runs2] == [runs[0][1]] and "reason=not_running" in e2):
            fails += 1
            print("違う: 体験を終える\n" + e1 + e2)

        # ---- 呼び出し: 次の組を見て、呼ぶ。2 回目は呼び出し済みなので recall ----
        http(KIOSK + "/admin/reset", b"")
        info = direct("callinfo", "A")
        c1 = direct("call", "A")
        c2 = direct("call", "A")
        lst = http(KIOSK + "/admin/list")
        nxt = dict(l.split("=", 1) for l in info.strip().splitlines())
        called = [l for l in lst.splitlines() if "status=called" in l]
        print("呼び出し: info  " + info.strip().replace("\n", " "))
        print("          call1 " + c1.strip().replace("\n", " "))
        print("          call2 " + c2.strip().replace("\n", " "))
        print("          API   " + " / ".join(called))
        if not (nxt.get("result") == "ok" and "status=waiting" in info and "dup=0" in c1 and "dup=1" in c2
                and len(called) == 1 and called[0].startswith(nxt.get("number", "?") + " ")):
            fails += 1
            print("違う: 呼び出し")
        # ---- 待ち一覧: ブース A の待ちは API の waiting のうち A だけ、呼び出した券は called ----
        wl = direct("list", "A")
        rows = [l[4:].split("|") for l in wl.splitlines() if l.startswith("row=")]
        absent = [l for l in wl.splitlines() if l.startswith("absent=")]
        want = [l.split()[0] for l in lst.splitlines() if " booth=A " in l and ("status=waiting" in l or "status=called" in l)]
        print("待ち一覧: %d 組 (%s)  不在 %d 組" % (len(rows), " ".join(r[0] + ("*" if r[4] == "called" else "") for r in rows), len(absent)))
        if sorted(r[0] for r in rows) != sorted(want) or [r[0] for r in rows if r[4] == "called"] != [nxt.get("number")] \
                or "waiting=%d" % len(rows) not in wl or len(absent) != 1:
            fails += 1
            print("違う: 待ち一覧\n" + wl)
        # ---- 一覧で選んで呼び出す (id で) ----
        pick = rows[2]                              # 3 番目 (次の組ではない)
        s1 = direct("callid", "A", pick[5])
        s2 = direct("callid", "A", pick[5])
        lst2 = http(KIOSK + "/admin/list")
        b_id = [l.split()[1][3:] for l in lst2.splitlines() if l.startswith("B-001 ")][0]
        s3 = direct("callid", "A", b_id)            # 別のブースの券
        s4 = direct("callid", "A", "9999")          # 無い券
        print("選んで呼ぶ: %s -> %s / 2 回目 dup=%s / 別ブース %s / 無い券 %s" % (
            pick[0], "ok" if "result=ok" in s1 else s1, "1" if "dup=1" in s2 else s2,
            "reason=other_booth" in s3, "reason=gone" in s4))
        if not ("result=ok" in s1 and "number=" + pick[0] in s1 and "dup=0" in s1 and "dup=1" in s2
                and any(l.startswith(pick[0] + " ") and "status=called" in l for l in lst2.splitlines())
                and "reason=other_booth" in s3 and "reason=gone" in s4):
            fails += 1
            print("違う: 選んで呼ぶ\n" + s1 + s2 + s3 + s4)
        # ---- 不在の組を戻す (1 = すぐ呼ぶ、2 = 待ちの先頭、3 = 待ちの最後) ----
        def wl_rows():
            t = direct("list", "A")
            return ([l[4:].split("|") for l in t.splitlines() if l.startswith("row=")],
                    [l[7:].split("|") for l in t.splitlines() if l.startswith("absent=")])
        _, ab = wl_rows()
        aid, acode = ab[0][5], ab[0][0]
        has_time = len(ab[0]) > 6 and re.match(r"^\d\d:\d\d$", ab[0][6]) is not None
        def make_absent():
            http(KIOSK + "/api/tickets/%s/action" % aid, json.dumps({"action": "absent"}).encode(),
                 {"Authorization": "Bearer " + TOKEN, "Content-Type": "application/json"})
        r_front = direct("restore", "A", aid, "2")
        rows_f, ab_f = wl_rows()
        make_absent()
        r_back = direct("restore", "A", aid, "3")
        rows_b, _ = wl_rows()
        make_absent()
        r_call = direct("restore", "A", aid, "1")
        rows_c, _ = wl_rows()
        r_gone = direct("restore", "A", aid, "1")   # もう不在ではない
        print("不在を戻す: %s 時刻 %s / 先頭 %s / 最後 %s / すぐ呼ぶ %s / 2 回目 %s" % (
            acode, ab[0][6] if has_time else "-", rows_f[0][0] == acode, rows_b[-1][0] == acode,
            any(r[0] == acode and r[4] == "called" for r in rows_c), "reason=gone" in r_gone))
        if not (has_time and "position=front" in r_front and rows_f[0][0] == acode and not ab_f
                and "position=back" in r_back and rows_b[-1][0] == acode
                and "position=call" in r_call and any(r[0] == acode and r[4] == "called" for r in rows_c)
                and "reason=gone" in r_gone):
            fails += 1
            print("違う: 不在を戻す\n" + r_front + r_back + r_call + r_gone)
        e = direct("callinfo", "C")   # C は 1 枚。呼んで始めると空になる
        if "result=ok" not in e:
            fails += 1
            print("違う: callinfo C " + e)

        # ---- 整理券を印刷させる (受付端末 T2s。偽物は 1 秒で受け取り 2.5 秒で done) ----
        def kv(t):
            return dict(l.split("=", 1) for l in t.splitlines() if "=" in l)
        def watch(job, limit=8.0):
            seen, t0 = [], time.time()
            while time.time() - t0 < limit:
                st = kv(direct("printjob", job)).get("status", "?")
                if not seen or seen[-1] != st:
                    seen.append(st)
                if st not in ("pending", "printing"):
                    break
                time.sleep(0.4)
            return seen
        rows, _ = wl_rows()
        pid, pcode = rows[0][5], rows[0][0]
        p1 = kv(direct("print", pid))
        s1 = watch(p1.get("job", "0"))
        last = kv(direct("printjob", p1.get("job", "0")))
        http(KIOSK + "/admin/printer?mode=fail", b"")
        s2 = watch(kv(direct("print", pid, "T2S-01")).get("job", "0"))
        http(KIOSK + "/admin/printer?mode=ok&expire=2", b"")
        s3 = watch(kv(direct("print", pid, "T2S-99")).get("job", "0"))   # そんな端末は無い
        http(KIOSK + "/admin/printer?expire=120", b"")
        cancelled = [l.split()[1][3:] for l in http(KIOSK + "/admin/list").splitlines() if "status=cancelled" in l][0]
        p4 = direct("print", cancelled)
        print("印刷: %s job=%s %s by %s / 用紙切れ %s / 無い端末 %s / 取消 %s" % (
            pcode, p1.get("job"), ">".join(s1), last.get("claimed_by"), ">".join(s2), ">".join(s3), kv(p4).get("message")))
        if not (p1.get("number") == pcode and s1[-1] == "done" and "printing" in s1 and last.get("claimed_by") == "T2S-01"
                and s2[-1] == "failed" and s3[-1] == "expired" and "reason=server" in p4 and "取り消した" in p4):
            fails += 1
            print("違う: 印刷")

        # ---- 発行して印刷させる (待機画面で 0) ----
        i1 = kv(direct("issue", "A", "3"))
        si = watch(i1.get("job", "0"))
        rows_i, _ = wl_rows()
        hdr = {"Authorization": "Bearer " + TOKEN, "Content-Type": "application/json"}
        http(KIOSK + "/api/reception", json.dumps({"paused": True}).encode(), hdr)
        i2 = direct("issue", "A", "2")
        http(KIOSK + "/api/reception", json.dumps({"paused": False}).encode(), hdr)
        i3 = direct("issue", "A", "9")   # 定員 (4) を超える
        print("発行: %s %s名 job=%s %s / 最後に並ぶ %s / 休止中 %s / 9名 %s" % (
            i1.get("number"), i1.get("people"), i1.get("job"), ">".join(si), rows_i[-1][0] == i1.get("number"),
            kv(i2).get("message"), kv(i3).get("message")))
        if not (i1.get("result") == "ok" and i1.get("number", "").startswith("A-") and i1.get("people") == "3"
                and si[-1] == "done" and rows_i[-1][0] == i1.get("number") and rows_i[-1][1] == "queue"
                and "result=ng" in i2 and "休止" in i2 and "result=ng" in i3):
            fails += 1
            print("違う: 発行\n" + str(i1) + i2 + i3)

        # ---- 本番に届かないとき ----
        procs[0].terminate(); procs[0].wait()
        o = direct("lookup", keys[0], "A").strip()
        print("API が落ちているとき: " + o)
        if not o.startswith("error="):
            fails += 1
    finally:
        for p in procs:
            p.terminate()
    print("OK" if fails == 0 else "NG: %d 件違う" % fails)
    sys.exit(1 if fails else 0)


if __name__ == "__main__":
    main()
