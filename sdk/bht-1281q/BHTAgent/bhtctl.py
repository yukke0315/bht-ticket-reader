"""BHT 遠隔管理ツール（PC 側）。端末で動く BHTAgent (TCP 5050, UDP 5051) に命令を送る。

  python bhtctl.py scan                         LAN 内の端末を探して devices.json に記録する
  python bhtctl.py -d BHT-01 info               端末の状態
  python bhtctl.py -d 192.168.10.15 shot a.png  画面を PNG で保存
  python bhtctl.py -d all info                  記録済みの全台に同じ命令

  ls <パス> / get <端末パス> [PC パス] / put <PC パス> <端末パス> / rm <パス> [-r] / mkdir <パス> / mv <元> <先>
  run <exe> [引数] / ps / kill <pid か exe 名> / key <VK> [down|up] / tap <x> <y> / type <文字>
  time（PC の時刻に合わせる） / log [行数] / reboot / update [BHTAgent.exe] / quit / ping
  unpair（端末の鍵を捨てて初期設定に戻す）

新しい端末の初期設定（agent.ini を端末に置かなくてよい）
  python bhtctl.py sdcard /Volumes/<microSD>    microSD に BHTAgent.exe と DLL を入れる
  python bhtctl.py setup-qr <SSID>              セットアップ用 QR を出して待つ。端末で読むと Wi-Fi もペアリングも済む
                                                （パスワードはあとで聞く。--no-wifi で Wi-Fi なし、Ctrl+C で終わる）
  python bhtctl.py wifi-qr <SSID>               Wi-Fi だけの QR を作って開く
  python bhtctl.py pair [番号]                  初期設定中の端末を探し、画面の 6 桁の番号でペアリングする

キーは agent.ini の key=（ペアリングすると端末にも同じ鍵が入る）。
"""
import argparse
import base64
import getpass
import hashlib
import io
import json
import os
import socket
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
INI = os.path.join(HERE, "agent.ini")
DEVICES = os.path.join(HERE, "devices.json")
PORT = 5050


def load_key():
    for line in open(INI, encoding="utf-8"):
        if line.strip().startswith("key="):
            return line.split("=", 1)[1].strip()
    sys.exit("agent.ini に key がありません")


def load_devices():
    if os.path.exists(DEVICES):
        return json.load(open(DEVICES, encoding="utf-8"))
    return {}


def save_devices(d):
    json.dump(d, open(DEVICES, "w", encoding="utf-8"), ensure_ascii=False, indent=1)


class AgentError(Exception):
    pass


class Conn:
    def __init__(self, host, key, timeout=15):
        self.host = host
        self.s = socket.create_connection((host, PORT), timeout=timeout)
        self.f = self.s.makefile("rb")
        hello = self._line().split()
        if len(hello) < 3 or hello[0] != "BHTAGENT":
            raise AgentError("BHTAgent ではありません: " + " ".join(hello))
        self.pairing = len(hello) > 3 and hello[3] == "PAIR"
        if self.pairing:
            if key is None:
                return
            raise AgentError("この端末はまだペアリングしていません（python bhtctl.py pair）")
        if key is None:
            raise AgentError("%s はもうペアリングしています（-d %s info で確かめられます）" % (host, host))
        digest = hashlib.sha1((key + hello[2]).encode()).hexdigest()
        self.s.sendall(("AUTH " + digest + "\n").encode())
        self._reply()

    def _line(self):
        b = self.f.readline()
        if not b:
            raise AgentError("接続が切れました")
        return b.decode("utf-8").rstrip("\r\n")

    def _reply(self):
        head = self._line().split()
        n = int(head[1])
        data = self.f.read(n) if n else b""
        if len(data) != n:
            raise AgentError("応答が途中で切れました")
        if head[0] != "OK":
            raise AgentError(data.decode("utf-8", "replace"))
        return data

    def call(self, cmd, *args, raw=None):
        body = raw if raw is not None else "\t".join(str(a) for a in args).encode("utf-8")
        self.s.sendall(("%s %d\n" % (cmd, len(body))).encode() + body)
        return self._reply()

    def text(self, cmd, *args):
        return self.call(cmd, *args).decode("utf-8")

    def close(self):
        try:
            self.s.close()
        except OSError:
            pass


# ---------------------------------------------------------------- 端末を探す
def local_broadcasts():
    out = {"255.255.255.255"}
    try:
        for ip in socket.gethostbyname_ex(socket.gethostname())[2]:
            if ip.startswith("192.168.") or ip.startswith("10.") or ip.startswith("172."):
                out.add(ip.rsplit(".", 1)[0] + ".255")
    except OSError:
        pass
    return out


def scan(wait=2.0):
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
    s.settimeout(0.3)
    for b in local_broadcasts():
        try:
            s.sendto(b"BHTAGENT?", (b, PORT + 1))
        except OSError:
            pass
    found = {}   # id → 情報。id のない古いエージェントは ip で代用
    end = time.time() + wait
    while time.time() < end:
        try:
            data, (ip, _) = s.recvfrom(256)
        except socket.timeout:
            continue
        parts = data.decode("utf-8", "replace").split()
        if len(parts) >= 3 and parts[0] == "BHTAGENT":
            dev_id = parts[3] if len(parts) >= 4 else "ip:" + ip
            found[dev_id] = {"id": dev_id, "host": parts[1], "ip": ip, "agent": parts[2]}
            if len(parts) >= 5 and parts[4] == "PAIR":
                found[dev_id]["pairing"] = True
    return found


def merge_scan(found):
    """見つけた端末を devices.json に記録する。ID ごとに BHT-01, BHT-02 … の名前を付ける"""
    devs = load_devices()
    by_id = {d.get("id"): n for n, d in devs.items()}
    for dev_id, info in sorted(found.items()):
        info = {k: v for k, v in info.items() if k != "pairing"}
        name = by_id.get(dev_id)
        if name is None:
            # 同じ IP で古い記録（ID なし）があれば引き継ぐ
            name = next((n for n, d in devs.items() if d.get("ip") == info["ip"]), None)
        if name is None:
            i = 1
            while "BHT-%02d" % i in devs:
                i += 1
            name = "BHT-%02d" % i
        devs[name] = info
        by_id[dev_id] = name
    save_devices(devs)
    return {by_id[i]: f for i, f in found.items()}


def resolve(target):
    devs = load_devices()
    if target == "all":
        if not devs:
            sys.exit("devices.json が空です。先に scan してください")
        return [(n, d["ip"]) for n, d in sorted(devs.items())]
    if target in devs:
        return [(target, devs[target]["ip"])]
    return [(target, target)]


# ---------------------------------------------------------------- 初期設定
def pair_code(modulus, exponent):
    """端末 (Setup.PairCode) と同じ: SHA-1(modulus + exponent) の頭 4 バイト mod 1000000"""
    h = hashlib.sha1(modulus + exponent).digest()
    return "%06d" % (int.from_bytes(h[:4], "big") % 1000000)


def rsa_encrypt(modulus, exponent, msg):
    """RSA PKCS#1 v1.5 で暗号にする (端末の RSACryptoServiceProvider.Decrypt(.., false) で戻せる形)"""
    n, e = int.from_bytes(modulus, "big"), int.from_bytes(exponent, "big")
    k = len(modulus)
    if len(msg) > k - 11:
        raise AgentError("鍵が長すぎます")
    ps = b""
    while len(ps) < k - 3 - len(msg):
        ps += bytes(b for b in os.urandom(k) if b != 0)
    em = b"\x00\x02" + ps[:k - 3 - len(msg)] + b"\x00" + msg
    return pow(int.from_bytes(em, "big"), e, n).to_bytes(k, "big")


def cmd_pair(a):
    key = load_key()
    if a.device:
        targets = [(n, h, None) for n, h in resolve(a.device)]
    else:
        found = scan()
        targets = [(None, d["ip"], d) for d in found.values() if d.get("pairing")]
        if not targets:
            sys.exit("初期設定中の端末が見つかりません（端末の画面に 6 桁の番号が出ているか、同じ LAN か確かめてください）")
        if len(targets) > 1:
            print("初期設定中の端末が %d 台あります。-d <IP> で選んでください:" % len(targets))
            for _, ip, d in targets:
                print("  %-16s id %s" % (ip, d["id"]))
            sys.exit(1)
    _, host, _ = targets[0]
    c = Conn(host, None)
    try:
        mod_b64, exp_b64 = c.text("pairkey").split("\t")
        modulus, exponent = base64.b64decode(mod_b64), base64.b64decode(exp_b64)
        code = a.args[0] if a.args else input("%s の画面に出ている 6 桁の番号: " % host)
        code = code.replace(" ", "").strip()
        if pair_code(modulus, exponent) != code:
            sys.exit("番号が合いません。端末の画面の番号か、別の端末でないかを確かめてください（鍵は送っていません）")
        reply = c.call("pair", raw=rsa_encrypt(modulus, exponent, (code + "\t" + key).encode("utf-8"))).decode("utf-8")
    finally:
        c.close()
    dev_id, hostname, ver = reply.split("\t")
    names = merge_scan({dev_id: {"id": dev_id, "host": hostname, "ip": host, "agent": ver}})
    print("ペアリングしました: %s (%s)。以後は -d %s で操作できます" % (list(names)[0], host, list(names)[0]))


SETUP_PORT = 5052


def hmac_hex(token, msg):
    import hmac
    return hmac.new(token.encode("utf-8"), msg.encode("utf-8"), hashlib.sha1).hexdigest()


def my_ip():
    """この PC の LAN のアドレス (外へ出るときに使うもの)"""
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        s.connect(("192.0.2.1", 9))   # 送らない。経路を選ばせるだけ
        return s.getsockname()[0]
    except OSError:
        return "127.0.0.1"
    finally:
        s.close()


def setup_link(conn, peer, token, key):
    """端末 1 台ぶんのやり取り (Setup.cs の LinkToPc と対)。成功したら端末の情報を返す"""
    conn.settimeout(30)
    f = conn.makefile("rb")
    def line():
        b = f.readline()
        if not b:
            raise AgentError("端末が切りました")
        return b.decode("utf-8").rstrip("\r\n")
    nonce = os.urandom(16).hex()
    conn.sendall(("BHTSETUP 1 %s\n" % nonce).encode())
    hello = line()
    if not hello.startswith("HELLO "):
        raise AgentError("端末の応答が違います")
    parts = hello[6:].split("\t")
    if len(parts) != 7:
        raise AgentError("端末の応答が違います")
    dev_id, hostname, ver, mod_b64, exp_b64, dev_nonce, mac = parts
    import hmac
    if not hmac.compare_digest(mac, hmac_hex(token, "|".join([nonce, dev_id, mod_b64, exp_b64, dev_nonce]))):
        conn.sendall("ERR 合言葉が合いません（QR を作り直したかもしれません）\n".encode())
        raise AgentError("合言葉が合わない端末です（古い QR か、なりすまし）。鍵は送っていません")
    secret = base64.b64encode(rsa_encrypt(base64.b64decode(mod_b64), base64.b64decode(exp_b64), key.encode("utf-8"))).decode()
    conn.sendall(("KEY %s\t%s\n" % (secret, hmac_hex(token, dev_nonce + "|" + secret))).encode())
    ans = line()
    if ans != "OK":
        raise AgentError("端末が断りました: " + ans)
    return {"id": dev_id, "host": hostname, "ip": peer, "agent": ver}


def cmd_setup_qr(a):
    """セットアップ用 QR を出し、端末からの接続を待つ (Ctrl+C まで。何台でも)"""
    key = load_key()
    rest = [x for x in a.args if not x.startswith("--")]
    flags = {x.split("=")[0]: (x.split("=", 1)[1] if "=" in x else "") for x in a.args if x.startswith("--")}
    ip = flags.get("--ip") or my_ip()
    port = int(flags.get("--port") or SETUP_PORT)
    token = base64.b32encode(os.urandom(15)).decode().rstrip("=")   # 24 文字。推測できない使い捨ての合言葉
    fields = ["1"]
    title = "BHT setup"
    if "--no-wifi" not in flags:
        if not rest:
            sys.exit("使い方: bhtctl.py setup-qr <SSID> [--no-wifi] [--ip=<この PC のアドレス>]")
        ssid = rest[0]
        pw = os.environ.get("BHT_WIFI_PASSWORD") or getpass.getpass("%s のパスワード (表示されません): " % ssid)
        if not 8 <= len(pw) <= 63:
            sys.exit("WPA のパスワードは 8〜63 文字です")
        fields += ["S:" + wifi_escape(ssid), "T:WPA", "P:" + wifi_escape(pw)]
        title += " / Wi-Fi: " + ssid
    fields += ["H:" + ip, "O:%d" % port, "K:" + token]
    text = "BHTSETUP:" + ";".join(fields) + ";;"

    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("0.0.0.0", port))
    srv.listen(4)
    show_qr(text, title + " / PC " + ip, "bht_setup_qr.png", "--no-open" not in flags)
    print("待っています (%s:%d)。初期設定中の端末で QR を読んでください。終わったら Ctrl+C" % (ip, port))
    try:
        while True:
            conn, (peer, _) = srv.accept()
            done = False
            try:
                info = setup_link(conn, peer, token, key)
                names = merge_scan({info["id"]: info})
                print("設定しました: %s (%s)" % (list(names)[0], peer))
                done = True
            except (OSError, AgentError) as e:
                print("失敗 %s: %s" % (peer, e))
            finally:
                conn.close()
            if done and "--once" in flags:   # テスト用: 1 台設定したら終わる
                break
    except KeyboardInterrupt:
        print("\n終わりました。この QR はもう使えません")
    finally:
        srv.close()


def show_qr(text, caption, filename, open_it=True):
    import qrcode
    import tempfile
    from PIL import Image, ImageDraw
    img = qrcode.make(text, box_size=8, border=3).convert("RGB")
    w, h = img.size
    page = Image.new("RGB", (w, h + 40), "white")
    page.paste(img, (0, 0))
    ImageDraw.Draw(page).text((20, h + 8), caption, fill="black")
    out = os.path.join(tempfile.gettempdir(), filename)   # パスワード入りなのでリポジトリには置かない
    page.save(out)
    print("QR:", out, "（パスワードが入っているので、使い終わったら閉じる）")
    if open_it and sys.platform == "darwin":
        os.system("open '%s'" % out)
    return out


def wifi_escape(s):
    return "".join("\\" + ch if ch in '\\;,:"' else ch for ch in s)


def cmd_wifi_qr(a):
    if not a.args:
        sys.exit("使い方: bhtctl.py wifi-qr <SSID> [--open-network]")
    ssid = a.args[0]
    if "--open-network" in a.args:
        text = "WIFI:T:nopass;S:%s;;" % wifi_escape(ssid)
    else:
        pw = getpass.getpass("%s のパスワード (表示されません): " % ssid)
        if not 8 <= len(pw) <= 63:
            sys.exit("WPA のパスワードは 8〜63 文字です")
        text = "WIFI:T:WPA;S:%s;P:%s;;" % (wifi_escape(ssid), wifi_escape(pw))
    show_qr(text, "BHT Wi-Fi: " + ssid, "bht_wifi_qr.png")


def cmd_sdcard(a):
    if not a.args or not os.path.isdir(a.args[0]):
        sys.exit("使い方: bhtctl.py sdcard <microSD のフォルダ (例 /Volumes/NO NAME)>")
    dest = a.args[0]
    import shutil
    for f in ("BHTAgent.exe", "DNWA.BHT1200CL.dll", "DNWA.Exception.dll"):
        src = os.path.join(HERE, "bin", f)
        if not os.path.exists(src):
            sys.exit("%s がありません。先に sh build.sh でビルドしてください" % src)
        shutil.copyfile(src, os.path.join(dest, f))
        dot = os.path.join(dest, '._' + f)   # Mac が FAT に作る属性ファイル (端末では要らない)
        if os.path.exists(dot): os.remove(dot)
        print("→", os.path.join(dest, f))
    print("端末に microSD を入れ、エクスプローラの Storage Card で BHTAgent.exe を開いてください")


# ---------------------------------------------------------------- 各コマンド
def bmp_to_png(data, path):
    from PIL import Image
    Image.open(io.BytesIO(data)).save(path)


def run_cmd(c, a, name):
    cmd, rest = a.cmd, a.args
    if cmd == "info":
        print(c.text("info").rstrip())
    elif cmd == "ls":
        print(c.text("ls", rest[0] if rest else "\\").rstrip())
    elif cmd == "get":
        data = c.call("get", rest[0])
        dst = rest[1] if len(rest) > 1 else os.path.basename(rest[0].replace("\\", "/"))
        if len(resolve(a.device)) > 1:
            dst = name + "_" + dst
        open(dst, "wb").write(data)
        print("%s ← %s (%d B)" % (dst, rest[0], len(data)))
    elif cmd == "put":
        data = open(rest[0], "rb").read()
        c.call("put", raw=rest[1].encode("utf-8") + b"\0" + data)
        print("%s → %s (%d B)" % (rest[0], rest[1], len(data)))
    elif cmd in ("rm", "mkdir", "mv", "key", "tap", "type", "quit", "reboot", "ping", "unpair"):
        print(c.text(cmd, *rest))
    elif cmd == "run":
        print("pid", c.text("run", rest[0], " ".join(rest[1:])))
    elif cmd == "ps":
        print(c.text("ps").rstrip())
    elif cmd == "kill":
        print("終了:", c.text("kill", rest[0]))
    elif cmd == "shot":
        data = c.call("shot")
        dst = rest[0] if rest else "shot_%s_%s.png" % (name, time.strftime("%H%M%S"))
        if len(resolve(a.device)) > 1 and rest:
            root, ext = os.path.splitext(rest[0])
            dst = "%s_%s%s" % (root, name, ext)
        bmp_to_png(data, dst)
        print("画面:", dst)
    elif cmd == "time":
        t = time.localtime()
        print("端末の時刻:", c.text("time", t.tm_year, t.tm_mon, t.tm_mday, t.tm_hour, t.tm_min, t.tm_sec))
    elif cmd == "log":
        print(c.text("log", rest[0] if rest else "50").rstrip())
    elif cmd == "update":
        exe = rest[0] if rest else os.path.join(HERE, "bin", "BHTAgent.exe")
        data = open(exe, "rb").read()
        # 1.1 からは初期設定 (スキャナー・Wi-Fi) に DNWA の DLL を使うので、exe の隣に置く
        dev_dir = dict(l.split("\t", 1) for l in c.text("info").splitlines() if "\t" in l).get("dir", "\\Flash")
        for dll in ("DNWA.BHT1200CL.dll", "DNWA.Exception.dll"):
            src = os.path.join(os.path.dirname(exe), dll)
            if os.path.exists(src):
                try:
                    c.call("put", raw=(dev_dir.rstrip("\\") + "\\" + dll).encode("utf-8") + b"\0" + open(src, "rb").read())
                except AgentError as e:
                    print("%s を置けません（使用中なら、そのままでかまいません）: %s" % (dll, e))
        c.call("update", raw=data)
        print("更新を送りました (%d B)。数秒で立ち上がり直します" % len(data))
    else:
        sys.exit("知らないコマンド: " + cmd)


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("-d", "--device", help="端末名 / IP / all")
    p.add_argument("cmd")
    p.add_argument("args", nargs=argparse.REMAINDER)
    a = p.parse_args()

    if a.cmd == "scan":
        found = merge_scan(scan())
        if not found:
            print("見つかりませんでした（端末で BHTAgent が動いているか、同じ LAN か確かめてください）")
        for n, d in sorted(found.items()):
            print("%-7s %-16s id %-10s agent %s%s" % (n, d["ip"], d["id"], d["agent"], "  （初期設定中: bhtctl.py pair）" if d.get("pairing") else ""))
        return
    if a.cmd == "pair":
        try:
            cmd_pair(a)
        except (OSError, AgentError) as e:
            sys.exit("失敗: %s" % e)
        return
    if a.cmd == "setup-qr":
        cmd_setup_qr(a)
        return
    if a.cmd == "wifi-qr":
        cmd_wifi_qr(a)
        return
    if a.cmd == "sdcard":
        cmd_sdcard(a)
        return
    if a.cmd == "list":
        for n, d in sorted(load_devices().items()):
            print("%-7s %-16s id %s" % (n, d.get("ip"), d.get("id")))
        return
    if not a.device:
        sys.exit("-d で端末を指定してください（scan で探せます）")

    key = load_key()
    failed = False
    for name, host in resolve(a.device):
        multi = a.device == "all"
        if multi:
            print("== %s (%s)" % (name, host))
        try:
            c = Conn(host, key)
            try:
                run_cmd(c, a, name)
            finally:
                c.close()
        except (OSError, AgentError) as e:
            failed = True
            print("失敗 %s: %s" % (name, e), file=sys.stderr)
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
