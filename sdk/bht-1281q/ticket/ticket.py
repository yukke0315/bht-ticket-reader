"""署名付き QR 整理券の発行・検証・印刷 (TM-T90II 向け)

  python ticket.py keygen                       発行用の鍵ペアを作る (keys/)
  python ticket.py issue  --no A-016 ...        整理券を作る (PNG と ESC/POS データを out/ に出す)
  python ticket.py issue  ... --printer "名前"  作ってそのまま Windows のプリンタへ RAW で送る
  python ticket.py verify "<QR の中身>"         署名と有効期限を確かめる

QR の中身:  RT1|番号|ブース|枠|人数|発券(UNIX秒)|有効期限(UNIX秒)|署名(Ed25519, base64url)
  署名は最後の "|" より前の文字列 (UTF-8) に対して付ける。ASCII だけなので BHT でもそのまま扱える。
"""
import argparse
import base64
import datetime as dt
import os
import sys

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey, Ed25519PublicKey
from cryptography.exceptions import InvalidSignature
from PIL import Image, ImageDraw, ImageFont
import qrcode

HERE = os.path.dirname(os.path.abspath(__file__))
KEY_DIR = os.path.join(HERE, "keys")
OUT_DIR = os.path.join(HERE, "out")
PRIV = os.path.join(KEY_DIR, "issuer_ed25519.pem")
PUB = os.path.join(KEY_DIR, "issuer_ed25519.pub")

WIDTH = 512           # TM-T90II 80mm 紙の印字幅 (72mm / 180dpi = 512 ドット)
FONT_R = r"C:\Windows\Fonts\BIZ-UDGothicR.ttc"
FONT_B = r"C:\Windows\Fonts\BIZ-UDGothicB.ttc"
JST = dt.timezone(dt.timedelta(hours=9))


# ---------------------------------------------------------------- 鍵と署名
def b64u(b):
    return base64.urlsafe_b64encode(b).rstrip(b"=").decode("ascii")


def b64u_dec(s):
    return base64.urlsafe_b64decode(s + "=" * (-len(s) % 4))


def keygen(force=False):
    os.makedirs(KEY_DIR, exist_ok=True)
    if os.path.exists(PRIV) and not force:
        sys.exit("鍵はもうあります: " + PRIV + "（作り直すなら --force）")
    k = Ed25519PrivateKey.generate()
    with open(PRIV, "wb") as f:
        f.write(k.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
                                serialization.NoEncryption()))
    raw = k.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
    with open(PUB, "w", encoding="ascii") as f:
        f.write(b64u(raw) + "\n")
    print("秘密鍵:", PRIV, "（発行する PC にだけ置く）")
    print("公開鍵:", PUB, "→", b64u(raw), "（読み取る端末に入れる）")


def load_priv():
    with open(PRIV, "rb") as f:
        return serialization.load_pem_private_key(f.read(), password=None)


def load_pub():
    with open(PUB, encoding="ascii") as f:
        return Ed25519PublicKey.from_public_bytes(b64u_dec(f.read().strip()))


def make_payload(no, booth, slot, people, issued, expires):
    body = "|".join(["RT1", no, booth, slot, str(people), str(int(issued.timestamp())),
                     str(int(expires.timestamp()))])
    sig = load_priv().sign(body.encode("utf-8"))
    return body + "|" + b64u(sig)


def verify(text, now=None):
    """(ok, 理由, フィールド) を返す"""
    if "|" not in text:
        return False, "形式が違う", None
    body, sig = text.rsplit("|", 1)
    f = body.split("|")
    if len(f) != 7 or f[0] != "RT1":
        return False, "形式が違う", None
    try:
        load_pub().verify(b64u_dec(sig), body.encode("utf-8"))
    except (InvalidSignature, ValueError):
        return False, "署名が合わない（偽造か書き換え）", f
    now = now or dt.datetime.now(JST)
    if int(f[6]) < now.timestamp():
        return False, "有効期限切れ", f
    return True, "有効", f


# ---------------------------------------------------------------- 整理券の絵
class Canvas:
    """上から順に積んでいく 1bit 画像"""

    def __init__(self):
        self.img = Image.new("L", (WIDTH, 3000), 255)
        self.d = ImageDraw.Draw(self.img)
        self.y = 8

    def font(self, size, bold=False):
        # BIZ UD ゴシックの ttc は 0: UDゴシック, 1: UDPゴシック
        return ImageFont.truetype(FONT_B if bold else FONT_R, size, index=1)

    def text(self, s, size, bold=False, gap=8, align="center", fill=0):
        f = self.font(size, bold)
        l, t, r, b = self.d.textbbox((0, 0), s, font=f)
        x = (WIDTH - (r - l)) // 2 - l if align == "center" else 16 - l
        self.d.text((x, self.y - t), s, font=f, fill=fill)
        self.y += (b - t) + gap

    def band(self, s, size, h):
        self.d.rectangle([0, self.y, WIDTH - 1, self.y + h], fill=0)
        f = self.font(size, True)
        l, t, r, b = self.d.textbbox((0, 0), s, font=f)
        self.d.text(((WIDTH - (r - l)) // 2 - l, self.y + (h - (b - t)) // 2 - t), s, font=f, fill=255)
        self.y += h + 14

    def rows(self, items, size=24, key_w=110, gap=10):
        fk, fv = self.font(size), self.font(size, True)
        for k, v in items:
            self.d.text((16, self.y), k, font=fk, fill=0)
            self.d.text((16 + key_w, self.y), v, font=fv, fill=0)
            self.y += size + gap
        self.y += 4

    def dashed(self, gap=16):
        self.y += 4
        for x in range(0, WIDTH, 16):
            self.d.rectangle([x, self.y, x + 9, self.y + 2], fill=0)
        self.y += 3 + gap

    def qr(self, data, module=4):
        q = qrcode.QRCode(error_correction=qrcode.constants.ERROR_CORRECT_M, border=0, box_size=module)
        q.add_data(data)
        q.make(fit=True)
        im = q.make_image(fill_color="black", back_color="white").convert("L")
        self.img.paste(im, ((WIDTH - im.width) // 2, self.y))
        self.y += im.height + 14
        return q.version

    def done(self):
        return self.img.crop((0, 0, WIDTH, self.y + 8)).point(lambda v: 0 if v < 128 else 255, "1")


def render(a, payload, issued):
    c = Canvas()
    c.text(a.event, 24)
    c.text("ロボット体験 整理券", 32, bold=True, gap=10)
    c.dashed()
    c.text("整理券番号", 22, gap=6)
    c.text(a.no, 120, bold=True, gap=16)
    c.band("ブース " + a.booth + "　" + a.slot + "〜", 36, 64)
    c.rows([("体験", a.title), ("人数", str(a.people) + "名"), ("集合", a.gather),
            ("発券", issued.strftime("%Y/%m/%d %H:%M") + "　" + a.station)])
    c.dashed()
    ver = c.qr(payload)
    c.text("ブースでこのQRコードを読み取ります", 22, bold=True, gap=10)
    c.dashed()
    c.text("・時間を過ぎると順番待ちに回る場合があります", 20, align="left", gap=6)
    c.text("・このQRコードは " + a.expires_label + " まで有効です", 20, align="left", gap=6)
    return c.done(), ver


# ---------------------------------------------------------------- ESC/POS
def escpos_raster(img):
    """1bit 画像 → ESC/POS (GS v 0)。紙送りしてパーシャルカットまで含む"""
    out = bytearray(b"\x1b@")                     # 初期化
    w_bytes = (img.width + 7) // 8
    px = img.load()
    for top in range(0, img.height, 128):         # 受信バッファに合わせて 128 行ずつ送る
        h = min(128, img.height - top)
        out += b"\x1dv0\x00" + bytes([w_bytes & 255, w_bytes >> 8, h & 255, h >> 8])
        for yy in range(top, top + h):
            for xb in range(w_bytes):
                v = 0
                for bit in range(8):
                    x = xb * 8 + bit
                    if x < img.width and px[x, yy] == 0:
                        v |= 0x80 >> bit
                out.append(v)
    out += b"\x1dVB\x03"                          # 3 行送ってパーシャルカット
    return bytes(out)


def send_raw(printer, data):
    """Windows のスプーラに RAW で送る (ドライバ経由、pywin32 不要)"""
    import ctypes
    from ctypes import wintypes
    ws = ctypes.WinDLL("winspool.drv")

    class DOC_INFO_1(ctypes.Structure):
        _fields_ = [("pDocName", wintypes.LPWSTR), ("pOutputFile", wintypes.LPWSTR), ("pDatatype", wintypes.LPWSTR)]

    h = wintypes.HANDLE()
    if not ws.OpenPrinterW(printer, ctypes.byref(h), None):
        raise OSError("プリンタを開けません: " + printer)
    try:
        di = DOC_INFO_1("整理券", None, "RAW")
        if not ws.StartDocPrinterW(h, 1, ctypes.byref(di)):
            raise OSError("StartDocPrinter に失敗")
        ws.StartPagePrinter(h)
        n = wintypes.DWORD()
        buf = ctypes.create_string_buffer(data, len(data))
        ok = ws.WritePrinter(h, buf, len(data), ctypes.byref(n))
        ws.EndPagePrinter(h)
        ws.EndDocPrinter(h)
        if not ok or n.value != len(data):
            raise OSError("送信が途中で止まりました (%d / %d バイト)" % (n.value, len(data)))
    finally:
        ws.ClosePrinter(h)


# ---------------------------------------------------------------- コマンド
def cmd_issue(a):
    issued = dt.datetime.now(JST).replace(second=0, microsecond=0)
    h, m = map(int, a.slot.split(":"))
    slot_dt = issued.replace(hour=h, minute=m)
    expires = slot_dt + dt.timedelta(minutes=a.valid_min)
    a.expires_label = expires.strftime("%H:%M")
    payload = make_payload(a.no, a.booth, a.slot, a.people, issued, expires)
    img, ver = render(a, payload, issued)

    os.makedirs(OUT_DIR, exist_ok=True)
    base = os.path.join(OUT_DIR, "ticket_" + a.no)
    img.save(base + ".png")
    data = escpos_raster(img)
    with open(base + ".bin", "wb") as f:
        f.write(data)
    print("QR の中身 (%d 文字, バージョン %d):" % (len(payload), ver))
    print(payload)
    print("検証:", verify(payload)[1])
    print("画像:", base + ".png", " %d×%d ドット = 約 %.0fmm" % (img.width, img.height, img.height / 180 * 25.4))
    print("ESC/POS:", base + ".bin", len(data), "バイト")
    if a.printer:
        send_raw(a.printer, data)
        print("印刷を送りました:", a.printer)


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sp = p.add_subparsers(dest="cmd", required=True)
    k = sp.add_parser("keygen")
    k.add_argument("--force", action="store_true")
    i = sp.add_parser("issue")
    i.add_argument("--no", default="A-016")
    i.add_argument("--booth", default="A")
    i.add_argument("--slot", default="14:00", help="枠の開始時刻 HH:MM")
    i.add_argument("--people", type=int, default=2)
    i.add_argument("--title", default="[体験名A]（約5分）")
    i.add_argument("--gather", default="13:55 までにブース前へ")
    i.add_argument("--event", default="[イベント名]")
    i.add_argument("--station", default="受付PC")
    i.add_argument("--valid-min", type=int, default=30, help="枠の開始から何分まで有効か")
    i.add_argument("--printer", help="Windows のプリンタ名 (省略すると印刷しない)")
    v = sp.add_parser("verify")
    v.add_argument("text")
    a = p.parse_args()
    if a.cmd == "keygen":
        keygen(a.force)
    elif a.cmd == "issue":
        cmd_issue(a)
    else:
        ok, why, _ = verify(a.text)
        print(why)
        sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
