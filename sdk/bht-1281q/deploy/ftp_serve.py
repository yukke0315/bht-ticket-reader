"""BHT にアプリを配るための読み取り専用 FTP サーバ（LAN 内だけ・一時的に使う）

  python ftp_serve.py                 pub フォルダを配る (この PC のすべてのアドレスで待つ)
  python ftp_serve.py 172.16.0.13     そのアドレスだけで待つ
  Ctrl+C で止める

ログイン情報は同じフォルダの ftp_login.txt にある。書き込みはできない。
"""
import os
import socket
import sys
from pyftpdlib.authorizers import DummyAuthorizer
from pyftpdlib.handlers import FTPHandler
from pyftpdlib.servers import FTPServer

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.join(HERE, "pub")   # 配るファイルをここに置く
BIND = sys.argv[1] if len(sys.argv) > 1 else "0.0.0.0"
PASSIVE = range(50000, 50011)

def login():
    d = {}
    for line in open(os.path.join(HERE, "ftp_login.txt"), encoding="utf-8"):
        k, v = line.strip().split(": ", 1)
        d[k] = v
    return d["ユーザー名"], d["パスワード"]

user, pw = login()
auth = DummyAuthorizer()
auth.add_user(user, pw, os.path.abspath(ROOT), perm="elr")   # 一覧と読み取りだけ
FTPHandler.authorizer = auth
FTPHandler.passive_ports = PASSIVE
FTPHandler.banner = "BHT deploy"
print("配るフォルダ:", os.path.abspath(ROOT))
if BIND == "0.0.0.0":
    ips = [ip for ip in socket.gethostbyname_ex(socket.gethostname())[2] if not ip.startswith("127.")]
    print("この PC のアドレス:", ", ".join(ips), "(BHT と同じネットワークのものを使う)")
else:
    ips = [BIND]
print("BHT の FTP 設定 → サーバ %s  ポート 21  (ログインは ftp_login.txt)" % " / ".join(ips))
FTPServer((BIND, 21), FTPHandler).serve_forever()
