"""PC のシミュレーター (TicketSim.exe) を 中継 (relay/relay.py) -> 偽の受付 API (mock/fake_kiosk.py) につないで通しで確かめる。

  powershell -ExecutionPolicy Bypass -File app\\build-sim.ps1
  python tests\\run_sim.py

偽の受付 API は 127.0.0.1:18787 (いまの時刻は 14:00 に固定)、中継は 127.0.0.1:18080 で立てる。
シミュレーターの横に ticket.ini を書き、スクリプトを渡して操作させ、終わったら偽の API の状態と ticket.log を見る。
画面の写真は tests\\shots\\ に保存する。
"""
import os
import subprocess
import sys
import tempfile
import time
import urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SIM_DIR = os.path.join(ROOT, "app", "sim", "bin")
SIM = os.path.join(SIM_DIR, "TicketSim.exe")
SHOTS = os.path.join(ROOT, "tests", "shots")
KIOSK = "http://127.0.0.1:18787"
RELAY = "http://127.0.0.1:18080"
READER_KEY = "test-reader-key-0123456789"


def get(url, data=None):
    req = urllib.request.Request(url, data=data, method="POST" if data is not None else "GET")
    return urllib.request.urlopen(req, timeout=5).read().decode("utf-8")


def wait_up(url):
    for _ in range(100):
        try:
            return get(url)
        except OSError:
            time.sleep(0.1)
    raise SystemExit("起動しません: " + url)


def kiosk_state():
    tickets, booths = {}, {}
    for line in get(KIOSK + "/admin/list").splitlines():
        parts = line.split()
        if parts[0] == "booth":
            booths[parts[1]] = dict(kv.split("=", 1) for kv in parts[2:])
        else:
            tickets[parts[0]] = dict(kv.split("=", 1) for kv in parts[1:])
    return tickets, booths


def main():
    os.makedirs(SHOTS, exist_ok=True)
    py = sys.executable
    kiosk = subprocess.Popen([py, os.path.join(ROOT, "mock", "fake_kiosk.py"), "--port", "18787", "--now", "14:00",
                              "--token", "test-staff"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    ini = os.path.join(tempfile.mkdtemp(), "relay.ini")
    with open(ini, "w", encoding="utf-8") as f:
        f.write(f"upstream={KIOSK}\ntoken=test-staff\nreader_key={READER_KEY}\nlisten=127.0.0.1:18080\ntimeout=2\n")
    relay_log = open(os.path.join(SHOTS, "relay.log"), "w", encoding="utf-8")
    relay = subprocess.Popen([py, "-u", os.path.join(ROOT, "relay", "relay.py"), "--ini", ini],
                             stdout=relay_log, stderr=subprocess.STDOUT, env=dict(os.environ, PYTHONIOENCODING="utf-8"))
    try:
        wait_up(KIOSK + "/admin/list")
        wait_up(RELAY + "/health")
        t, _ = kiosk_state()
        url = {code: f"https://robot-kiosk.rione.workers.dev/t/{t[code]['key']}" for code in t}

        with open(os.path.join(SIM_DIR, "ticket.ini"), "w", encoding="utf-8") as f:
            f.write(f"server={RELAY}\nbooth=A\nreader_key={READER_KEY}\ntimeout_ms=4000\nresult_ms=0\n")
        log = os.path.join(SIM_DIR, "ticket.log")
        if os.path.exists(log):
            os.remove(log)

        shot = lambda name: f"shot {os.path.join(SHOTS, name)}"
        script = "\n".join([
            "clock 14:00", shot("01_wait.png"),
            # 1. 14:00 枠の A-002 (3 名): 5 は定員 (4) 超えで効かない、1 -> 2 と押すと 12 ではなく 2。2 名で開始
            f"scan {url['A-002']}", "idle", "expect Confirm", shot("02_confirm.png"),
            "key 5", "key 1", "key 2", "key ENT", "idle", "expect Result", shot("03_started.png"),
            # 2. 同じ券をもう一度 -> 使用済み。赤のままでも次の券を読める (ENT/ESC を押さなくてよい)
            f"scan {url['A-002']}", "idle", "expect Result", shot("04_used.png"),
            # 3. 赤のまま A-003: 前の組 (A-002) が体験中 -> 黄色。ENT (それでも通す) で A-002 を終了して A-003 を開始
            f"scan {url['A-003']}", "idle", "expect Confirm", shot("05_busy.png"),
            "key ENT", "idle", "expect Result",
            # 4. 体験済みの A-008 -> 赤 (一覧に出ないが呼出状況ページはある)
            f"scan {url['A-008']}", "idle", "expect Result", shot("06_closed.png"), "key CLR",
            # 5. 知らない券、予約の QR、形式の違う QR
            "scan https://robot-kiosk.rione.workers.dev/t/ZZZZZZZZZZZZZZZZZZ", "idle", "expect Result", "key CLR",
            "scan RKR:K7M2QX9A", "expect Result", shot("07_reservation.png"), "key BKSP", "expect Wait",
            "scan hello", "expect Result", "key ESC", "expect Wait",
            # 6. 別ブースの B-001 -> 赤
            f"scan {url['B-001']}", "idle", "expect Result", shot("08_other_booth.png"), "key CLR",
            # 7. 14:30 枠の A-004 は早い (+ A-003 が体験中) -> CLR でやめる
            f"scan {url['A-004']}", "idle", "expect Confirm", shot("09_early.png"), "key CLR", "expect Wait",
            # 8. 不在の A-010 -> 黄色。ENT で待ちに戻し、A-003 を終了して開始
            f"scan {url['A-010']}", "idle", "expect Confirm", shot("10_absent.png"),
            "key ENT", "idle", "expect Result",
            # 9. まだ呼んでいない順番待ちの A-007 -> 黄色。CLR
            f"scan {url['A-007']}", "idle", "expect Confirm", shot("11_not_called.png"), "key CLR",
            # 10. 13:45 枠の A-001 (2 名) を 4 名にする -> 同じ枠の A-010 (1 名) と合わせて定員 4 を超えるのでサーバーが断る
            f"scan {url['A-001']}", "idle", "expect Confirm", "key 4", "key ENT", "idle",
            "expect Result", shot("12_server_refused.png"), "key ENT",
            # 11. A-001 を記録中に本番が落ちる -> ENT で同じ人数のまま再送
            f"scan {url['A-001']}", "idle", "expect Confirm",
            f"admin {KIOSK}/admin/fail?rate=1", "key ENT", "idle", "expect Result", shot("13_net_error.png"),
            f"admin {KIOSK}/admin/fail?rate=0", "key ENT", "idle", "expect Result", shot("14_retried.png"),
            "key ENT", "expect Wait", "key ESC", "expect Wait", shot("15_wait_last.png"),
            # 12. 待機で ENT -> 呼び出し (次の組は順番待ちの A-006)。ENT で呼ぶ
            "key ENT", "idle", "expect Call", shot("16_call.png"),
            "key ENT", "idle", "expect Result", shot("17_called.png"), "key ENT", "expect Wait",
            # 13. 待機で BKSP -> 待ち一覧。A-006 は呼出済。↓ で A-007 を選んで ENT で呼ぶ
            "key BKSP", "idle", "expect List", "key ↓", shot("18_list.png"),
            "key ENT", "idle", "expect Result", "key BKSP", "expect Wait",
            # 14. 待機で 0 -> 設定。1 を 3 回でブース A -> B -> C -> A (ticket.ini に書く)
            "key 0", "expect Settings", shot("19_settings.png"), "key 1", "expect Settings",
            "key 1", "key 1", "key BKSP", "expect Wait",
        ])
        path = os.path.join(SIM_DIR, "script.txt")
        with open(path, "w", encoding="utf-8") as f:
            f.write(script + "\n")

        rc = subprocess.run([SIM, "--script", path], timeout=180).returncode
        t, b = kiosk_state()
        with open(log, encoding="utf-8") as f:
            logtext = f.read()

        checks = [
            ("script expectations", rc == 0),
            ("A-002 started with 2 (5 ignored, 1->2 replaces), then ended", t["A-002"]["status"] == "done" and t["A-002"]["people"] == "2"),
            ("scan accepted on red (A-003 read without ENT)", "scan ignored" not in logtext and "lookup A-003" in logtext),
            ("A-002 rescan -> used", "lookup A-002" in logtext and "-> Ng used" in logtext),
            ("A-003 warned busy, started, then ended", "Warn busy" in logtext and t["A-003"]["status"] == "done"),
            ("A-008 closed", "-> Ng closed" in logtext),
            ("unknown key not_found", "-> Ng not_found" in logtext),
            ("reservation QR rejected offline", "scan [RKR:K7M2QX9A]" in logtext),
            ("B-001 other booth, untouched", "-> Ng other_booth" in logtext and t["B-001"]["status"] == "waiting"),
            ("A-004 early, not started", "Warn early" in logtext and t["A-004"]["status"] == "waiting"),
            ("A-010 absent -> restored and started, then ended", "Warn absent" in logtext and t["A-010"]["status"] == "done"),
            ("A-007 not_called, not started (called later from the list)", "Warn not_called" in logtext and "start A-007" not in logtext),
            ("A-001 4 people refused by server (slot full)", "-> Ng server" in logtext),
            ("A-001 retried after error, 2 people, in booth", t["A-001"]["status"] == "in_booth" and "start error" in logtext
             and t["A-001"]["people"] == "2" and b["A"]["status"] == "running"),
            ("call screen called the next group (A-006)", t["A-006"]["status"] == "called" and "call A-006 -> Ok" in logtext),
            ("list: down + ENT called A-007", t["A-007"]["status"] == "called" and "call A-007 -> Ok" in logtext),
            ("settings: booth A -> B -> C -> A saved to ticket.ini",
             all("booth -> " + x in logtext for x in "BCA") and "booth=A" in open(os.path.join(SIM_DIR, "ticket.ini"), encoding="utf-8").read()),
        ]
        fails = 0
        for name, ok in checks:
            print(("ok   " if ok else "FAIL ") + name)
            fails += not ok
        if fails:
            print(logtext)
            print(get(KIOSK + "/admin/list"))
        print("FAILED" if fails else "ALL OK", "- shots in", SHOTS)
        return 1 if fails else 0
    finally:
        relay.terminate()
        kiosk.terminate()
        relay_log.close()


if __name__ == "__main__":
    sys.exit(main())
