"""BHT 遠隔管理ツール（PC 側）。端末で動く BHTAgent (TCP 5050, UDP 5051) に命令を送る。

  python bhtctl.py scan                         LAN 内の端末を探して devices.json に記録する
  python bhtctl.py -d BHT-01 info               端末の状態
  python bhtctl.py -d 192.168.10.15 shot a.png  画面を PNG で保存
  python bhtctl.py -d all info                  記録済みの全台に同じ命令

  ls <パス> / get <端末パス> [PC パス] / put <PC パス> <端末パス> / rm <パス> [-r] / mkdir <パス> / mv <元> <先>
  run <exe> [引数] / ps / kill <pid か exe 名> / key <VK> [down|up] / tap <x> <y> / type <文字>
  time（PC の時刻に合わせる） / log [行数] / reboot / update [BHTAgent.exe] / quit / ping

キーは agent.ini の key=（端末にも同じ agent.ini を置く）。
"""
import argparse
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
        if len(hello) != 3 or hello[0] != "BHTAGENT":
            raise AgentError("BHTAgent ではありません: " + " ".join(hello))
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
    return found


def merge_scan(found):
    """見つけた端末を devices.json に記録する。ID ごとに BHT-01, BHT-02 … の名前を付ける"""
    devs = load_devices()
    by_id = {d.get("id"): n for n, d in devs.items()}
    for dev_id, info in sorted(found.items()):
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
    elif cmd in ("rm", "mkdir", "mv", "key", "tap", "type", "quit", "reboot", "ping"):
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
            print("%-7s %-16s id %-10s agent %s" % (n, d["ip"], d["id"], d["agent"]))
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
