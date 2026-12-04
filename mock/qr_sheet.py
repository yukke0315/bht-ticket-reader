"""偽の受付 API (mock/fake_kiosk.py) の券を、レシートと同じ QR (https://…/t/<publicKey>) にして 1 枚の HTML にまとめる。
PC の画面に出して BHT で読んで試す用。

  python mock/qr_sheet.py                          http://127.0.0.1:18788 の偽 API から作る
  python mock/qr_sheet.py --base http://127.0.0.1:18787 --out tests/qr.html

必要: pip install qrcode (画像は SVG なので Pillow は要らない)
"""
import argparse
import html
import io
import os
import urllib.request

import qrcode
import qrcode.image.svg

RECEIPT = "https://robot-kiosk.rione.workers.dev/t/"

# 試したいことと券の組み合わせ (端末はブース A、偽 API は 14:00 固定のつもり)
CASES = [
    ("A-002", "緑: 14:00 枠 3 名。ENT で開始"),
    ("A-002", "赤: 開始したあとにもう一度読むと使用済み"),
    ("A-003", "黄: 前の組が体験中。ENT 2 回で前の組を終えて開始"),
    ("A-004", "黄: 14:30 枠で早い。CLR でやめる"),
    ("A-010", "黄: 不在にした券。ENT 2 回で待ちに戻して開始"),
    ("A-007", "黄: まだ呼んでいない順番待ち"),
    ("A-008", "赤: 体験済み"),
    ("B-001", "赤: 別のブース (B) の券"),
    (None, "赤: 予約の QR (発券機で替えるもの)", "RKR:K7M2QX9A"),
]


def svg(text):
    img = qrcode.make(text, image_factory=qrcode.image.svg.SvgPathImage, box_size=10, border=2)
    buf = io.BytesIO()
    img.save(buf)
    s = buf.getvalue().decode("utf-8")
    return s[s.index("<svg"):]


def main():
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    ap = argparse.ArgumentParser()
    ap.add_argument("--base", default="http://127.0.0.1:18788")
    ap.add_argument("--out", default=os.path.join(root, "tests", "qr_sheet.html"))
    a = ap.parse_args()

    keys = {}
    for line in urllib.request.urlopen(a.base + "/admin/list", timeout=5).read().decode("utf-8").splitlines():
        parts = line.split()
        if parts[0] != "booth":
            keys[parts[0]] = dict(kv.split("=", 1) for kv in parts[1:])["key"]

    cards = []
    for case in CASES:
        number, note = case[0], case[1]
        text = case[2] if number is None else RECEIPT + keys[number]
        title = number or "(予約)"
        cards.append('<div class="card">%s<h2>%s</h2><p>%s</p></div>' % (svg(text), html.escape(title), html.escape(note)))

    page = """<!DOCTYPE html>
<html lang="ja"><head><meta charset="utf-8"><title>テスト券の QR</title>
<style>
body { font-family: "Yu Gothic UI", "Meiryo", sans-serif; margin: 16px; background: #fff; color: #111; }
h1 { font-size: 20px; margin: 0 0 4px; }
.note { margin: 0 0 16px; color: #444; }
.grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(260px, 1fr)); gap: 16px; }
.card { border: 1px solid #ccc; border-radius: 8px; padding: 12px; text-align: center; }
.card svg { width: 220px; height: 220px; }
.card h2 { font-size: 18px; margin: 8px 0 4px; }
.card p { font-size: 14px; margin: 0; color: #333; }
</style></head><body>
<h1>テスト券の QR (偽の受付 API、ブース A、14:00 固定)</h1>
<p class="note">レシートと同じ形の QR です。上から順に読むと、緑・赤・黄の画面をひととおり見られます。画面を明るくして BHT を 15〜25 cm 離して読む。</p>
<div class="grid">
""" + "\n".join(cards) + "\n</div></body></html>\n"
    os.makedirs(os.path.dirname(a.out), exist_ok=True)
    with open(a.out, "w", encoding="utf-8") as f:
        f.write(page)
    print(a.out)


if __name__ == "__main__":
    main()
