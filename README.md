# BHT整理券リーダー

ロボット体験（デザイン「ロボット体験 受付端末」）の整理券を、各ブースに置いた DENSO WAVE BHT-1281Q（Windows Embedded CE 6.0、.NET Compact Framework 3.5）で読み取り、体験開始を記録するアプリ。C# で書き、SDK のスキャナー API（`DNWA.BHTCL.Scanner`）で QR を読む。

整理券のデータは受付システムの API（`https://robot-kiosk.rione.workers.dev`、Cloudflare Workers + D1。仕様は「ロボット体験 受付システム API 仕様書」）にある。BHT は**レシートの QR**（呼出状況ページの URL `https://…/t/<publicKey>`）を読み、**会場の PC で動かす中継（`relay/relay.py`）**に聞く。中継が API の状態から券を探して判定し、開始のときは API に記録する。

```
BHT ──http (会場の Wi-Fi)──> 中継 relay.py (会場の PC) ──https + STAFF_TOKEN──> robot-kiosk
```

いまあるのは、**本体 `TicketReader.exe`**、**中継 `relay.py`**、**PC 上で動くシミュレーター**、**受付 API の偽物**（テスト用）。実機（BHT-02）で、中継と偽物の API を相手に動くところまで確かめた。本番の API にはまだ開始を記録していない（STAFF_TOKEN を中継に入れていないため）。

## なぜ中継を挟むのか
- **BHT は本番の HTTPS を話せない。** 本番が受け付けるのは TLS 1.2 の ECDHE-ECDSA（TLS 1.0 も ECDHE-ECDSA だけ）で、Google Trust Services の ECC 証明書と SNI が要る。WinCE 6.0 の TLS は ECC にも SNI にも対応していない。
- **STAFF_TOKEN（全権限）を BHT に持たせない。** トークンは中継の `relay.ini` にだけ置く。BHT と中継のあいだは `reader_key`（`X-Reader-Key` ヘッダー）で確かめる。BHT を落としてもトークンは漏れない。
- **API に「券を publicKey で引く」口が無い。** 中継が `GET /api/state` の `waiting`・`absent`・`booths[].current` から探す。一覧に出ない券（体験済み・取消）は `/t/<publicKey>` があるかで見分ける。BHT 側はこの面倒を知らずに済む。
- 本番の API が変わっても、直すのは中継（Python）だけで、BHT の exe は配り直さなくてよいことが多い。

代わりに、**当日は中継の PC を会場の Wi-Fi で動かしておく必要がある。** PC が落ちると BHT は「中継 (PC) につながりません」になる。

## 構成
```
app/src/MainForm.cs     画面と入力（待機・確認・結果・呼び出し・待ち一覧・設定）、ログ
app/src/Protocol.cs     画面に依存しない部分（レシート QR の解析、中継の応答の解析、文言、ticket.ini、時計）
app/src/Http.cs         HTTP 要求（別スレッド、タイムアウト付き、X-Reader-Key）
app/src/Device.cs       スキャナーとブザー（SDK の DNWA.BHTCL）
app/src/Program.cs      端末用の起動部（全画面）
app/sim/                PC 用シミュレーター（SDK のダミー、操作パネル、スクリプト実行）
app/build.ps1           端末用ビルド（csc v3.5 + CF 3.5 参照アセンブリ）→ app/bin/
app/build-sim.ps1       シミュレーターのビルド → app/sim/bin/TicketSim.exe
app/ticket.ini.sample   端末の設定ファイルの見本
relay/relay.py          中継（Python 標準ライブラリだけ）
relay/relay.ini.sample  中継の設定の見本（relay.ini は秘密なので git に入れない）
mock/fake_kiosk.py      受付 API の偽物（中継のテスト用。仕様書の形を真似る）
mock/qr_sheet.py        偽物の券をレシートと同じ QR にして HTML にまとめる（実機で読む用）
tests/run_sim.py        シミュレーター → 中継 → 偽物の API を通しで動かす（画面写真を tests/shots/ に保存）
src/probe.c             実機調査用の C ツール（キーコード・日本語・画面サイズ）。CeGCC でビルド
docker/, build.ps1      probe.c 用の CeGCC ビルド環境
sdk/bht-1281q/          端末の SDK の zip、マニュアル、BHTAgent（遠隔操作）、配置ツール
```

## 準備（初回だけ）
大きいファイルはリポジトリに入れていない。

1. **SDK**: DENSO WAVE のサイトから BHT-1200QU の OS SDK（`BHT-1200QU_OS_SDK_v116.zip`。再配布できないのでリポジトリには入れていない）を取り、`sdk\bht-1281q\` に置いて同じフォルダーに展開する（`sdk\bht-1281q\BHT-1200QU_OS_SDK_v116\SDK\NET\v3.5\DNWA.BHT1200CL.dll` ができればよい）。
2. **.NET CF 3.5 の参照アセンブリ**: Microsoft の [.NET Compact Framework 3.5 再頒布可能パッケージ](https://www.microsoft.com/ja-jp/download/details.aspx?id=65)（`NETCFSetupv35.msi`、約 33MB。英語版のページは消えていて、日本語版のページから落とせる）を、インストールせずに展開する:
   ```powershell
   msiexec /a NETCFSetupv35.msi /qn TARGETDIR="$PWD\tools\netcf35_extract"   # リポジトリの一番上で実行
   ```
   `tools\netcf35_extract\v3.5\WindowsCE\mscorlib.dll` ができればよい。同じフォルダーの `NETCFv35.wce.armv4.cab` は端末用のランタイム（端末に CF 3.5 が入っていなかったときに使う）。
3. **Python**: 中継と偽物の API は標準ライブラリだけ。QR のシートを作るときだけ `pip install qrcode`、BHT の初回の配置に `pip install pyftpdlib`。

## ビルド
```powershell
powershell -ExecutionPolicy Bypass -File app\build.ps1
```
`app\bin\` に `TicketReader.exe` と、端末に一緒に置く `DNWA.BHT1200CL.dll`・`DNWA.Exception.dll` ができる。Visual Studio 2008 は要らない（Windows 付属の `C:\Windows\Microsoft.NET\Framework\v3.5\csc.exe` を使う）。警告もエラー扱いにしている。

## 中継を動かす（会場の PC）
1. `relay\relay.ini.sample` を `relay\relay.ini` に写し、`token=` に STAFF_TOKEN を書く（`server/.prod-tokens` にある値。チャットや文書には書かない）。`reader_key=` は 24 文字以上の適当な文字列にし、BHT の `ticket.ini` にも同じ値を書く。
2. 起動する。Windows のファイアウォールを聞かれたら許可する（BHT から 8080 に届くように）。
   ```powershell
   python relay\relay.py
   ```
3. `http://<PC の IP>:8080/health` を開くと、本番に届いているかと本番の時刻が分かる。

中継のコンソールに、BHT からの要求と返した結果、本番のエラーの中身が流れる。

## 端末への配置
`app\bin\` の 3 ファイルと `ticket.ini`（`app\ticket.ini.sample` を直して名前を変える。`server`＝中継の PC の IP とポート、`booth`、`reader_key` を必ず確かめる）を端末の永続フォルダー（`\Flash\TicketReader\` など）に置き、`TicketReader.exe` を起動する。`\Windows` やルートは RAM 上なので再起動で消える。

送り方は `sdk\bht-1281q\BHTAgent\bhtctl.py`（put / run / shot / time）。BHTAgent が入っていない新しい端末には、最初の 1 回だけ `sdk\bht-1281q\deploy\ftp_serve.py`（FTP）で BHTAgent を入れる（`sdk\bht-1281q\BHTAgent\README.md`）。

## 画面と操作
ログは exe と同じフォルダーの `ticket.log`（UTF-8、追記、読んだ QR と結果をすべて残す）。

画面の一番下に 3 つのソフトキー（ラベルと ▼）を描く。端末の物理キー **BKSP / SCAN（トリガー） / ENT** の真上に来る並びで、左の札＝BKSP、真ん中＝トリガー、右の札＝ENT。デザインは「BHT 整理券リーダー 画面デザイン」（claude.ai の artifact）。

| 画面 | 色 | 左（BKSP） | 中（トリガー） | 右（ENT） | ほか |
|---|---|---|---|---|---|
| 待機 | 白 | 一覧 | 読む | 呼出 | 0：設定 |
| 確認中・記録中など | 白（点が動く） | | | | ESC・BKSP：やめる |
| 確認 | 白（warn は上に黄色の帯） | やめる | | 開始（warn は「それでも通す」） | 数字：人数（押した 1 桁がそのまま人数、1〜定員）。別の QR を読むとそちらに切り替え |
| 結果 | 緑＝開始 / 赤＝通せない・通信エラー | 戻る | 次を読む | （開始の通信エラーなら「再送」） | 緑は少しして待機へ。赤のままでも次の QR を読める |
| 呼び出し | 白 | 戻る | | 呼ぶ | 次の組（待ちの先頭）、待ち組数、体験中の番号 |
| 待ち一覧 | 白 | 戻る | | 呼ぶ | ▲▼：選ぶ。呼出済みは赤い印 |
| 設定 | 白 | 戻る | | | 1：ブースを変える（`booths=` の順、`ticket.ini` に書く）、9：アプリを終了 |

- 端末だけで赤にするもの: レシートの QR でない、Web 予約の QR（`RKR:…`。発券機で整理券に替えてもらう）。
- 確認画面には番号、ブースと時間枠（順番待ちなら「順番待ち」）、人数（子どもの人数）を出す。人数欄はサーバーの人数から始まる。変えて開始すると、中継が先に API の人数を変える（時間枠の残りが足りなければサーバーが断り、その文が赤の画面に出る）。
- ブースで前の組が体験中なら、確認画面に「体験中の A-003 は終了になります」と出る。開始すると中継が前の組を「終了」にしてから開始する（API の start は体験中のブースでは失敗するため）。
- 記録中に ESC でやめた場合は、記録されたかどうか分からないので `ticket.log` に WARNING を残す。もう一度読めば「使用済み」かどうかで分かる。
- 通信の見張り: `HttpWebRequest` のタイムアウトが効かない場合に備えて、画面側でも `timeout_ms` + 1.5 秒で打ち切る。
- 画面の右上（時計）をタップしても設定を開く。
- 呼ぶと緑ではなく紺の画面（呼び出しました）が出て、少しして待機へ戻る。呼出中の組をもう一度呼ぶと呼び直しになる。
- 正しい券を読むと短く 1 回鳴る（体験開始・呼び出しと同じ音）。黄色と赤は長めに 3 回とバイブ。
- キーは実機の表示どおり ESC（0x1B）と BKSP（0x08）。どちらも「やめる・戻る」（待機の BKSP だけは「一覧」）。`ticket.ini` の `key_clear`・`key_back` で変えられる。▲▼ は `Keys.Up`・`Keys.Down`（実機の値は probe.exe で確かめる）。

### 判定（中継がする）
| 結果 | reason | 条件 |
|---|---|---|
| 赤 | `not_found` | 今日の券に無い（`/t/` も 404） |
| 赤 | `used` | 体験中（ブースの current）か、この中継が開始を記録した券 |
| 赤 | `closed` | 一覧に無いが `/t/` はある＝体験済みか取消 |
| 赤 | `other_booth` | 別のブースの券 |
| 赤 | `booth_stopped` | ブースが停止中 |
| 赤 | `server` | 開始のとき API が断った（文は API の `error` をそのまま出す） |
| 黄 | `absent` | 不在にした券（通すと `restore` してから開始） |
| 黄 | `not_called` | 順番待ちの券で、呼出中でもブースの次でもない |
| 黄 | `early` / `late` | 時間枠の 5 分より前 / 枠が終わった（時刻はサーバーの `now`） |
| 黄 | `busy` | 前の組が体験中（通すと前の組を終了して開始） |

## シミュレーター（実機なしで試す）
```powershell
powershell -ExecutionPolicy Bypass -File app\build-sim.ps1
python tests\run_sim.py
```
`run_sim.py` は偽物の API を 127.0.0.1:18787（時刻は 14:00 に固定）、中継を 127.0.0.1:18080 で立て、シミュレーターにスクリプトで操作させて、偽物の API の状態とログを確かめる。17 項目: 人数を直して開始（定員超えの数字は効かない）、使用済み、赤のままでも次を読める、前の組が体験中（終了して開始）、体験済み、知らない券、予約の QR、形式の違う QR、別ブース、時間枠前を ESC でやめる、不在の券を戻して開始、未呼出、定員超えをサーバーが断る、本番が落ちたときの再送、呼び出し画面で次の組を呼ぶ、待ち一覧で選んで呼ぶ、設定でブースを変える。画面の写真は `tests\shots\`、中継のログは `tests\shots\relay.log`。

手で触るときは `app\sim\bin\TicketSim.exe` を起動する（同じフォルダーに `ticket.ini` を置く）。横の操作パネルに QR の中身を貼って「読む」、端末のキーを押す。

## 実機で試す（偽物の API 相手）
```powershell
python mock\fake_kiosk.py --now 14:00
python relay\relay.py --ini <upstream=http://127.0.0.1:18788、token=test-staff にした ini>
python mock\qr_sheet.py
```
`tests\qr_sheet.html` をブラウザで開き、BHT で上から順に読む。偽物の API の券は A-001〜A-010、B-001〜B-002、C-001（14:00 固定で、早い・遅い・不在・体験済みなどがそろうようにしてある）。管理用に `GET /admin/list`、`POST /admin/now?t=14:00`、`POST /admin/fail?rate=1`、`POST /admin/reset`。ポート 8787 は Windows のサービスが使っていることがあるので、既定は 18788。

## 中継の API（BHT とのあいだ）
業務上の結果はすべて HTTP 200 で返し、本文は UTF-8 の `key=value` 行。BHT は `result` で色を決め、`reason` を日本語の文言に引く。

```
GET  /tickets/{publicKey}?booth=A      publicKey = レシートの QR の /t/ の後ろ
  result=ok|warn|ng  reason=…  number=A-001 booth=A kind=slot|queue slot=14:00 people=3 children=1
  current=A-003 (ブースで体験中の番号)  started_at=2026-12-04T14:02:10 (日本時間、used のとき)
POST /tickets/{publicKey}/start        本文: booth=A&people=2
  result=ok  number=A-001 booth=A people=2 started_at=… [dup=1]
  result=ng  reason=… [message=API の日本語のエラー文]
GET  /booths/A/queue                    ブースの待ち一覧（呼び出し・待ち一覧の画面用）
  result=ok booth=A status=running waiting=5 current=A-010
  item=<id>,<番号>,<slot|queue>,<枠>,<人数>,<waiting|called>   (案内する順、最大 30 行)
POST /booths/A/call                     本文: ticket=<id>（画面に出していた券）
  result=ok number=A-015 kind=queue slot= people=2
  result=ng reason=not_waiting（もう待ちにいない）| server [message=…]
GET  /health                            中継と本番の死活（人が見る用）
```
- 本番に届かないときは HTTP 502 と `message=`。BHT は通信エラーとして出し、開始なら ENT で再送できる。
- **同じ券・同じ人数の start が 30 秒以内にもう一度来たら、ok（`dup=1`）を返す。** タイムアウト後の再送や ENT の二度押しで、成功したのに赤が出るのを防ぐ。
- 呼び出しで中継が呼ぶ API: `POST /api/tickets/:id/action {"action":"call"}`（呼出中なら呼び直し）。
- 開始で中継が呼ぶ API: 人数が違えば `POST /api/tickets/:id/action {"action":"people"}` → 不在なら `restore` → ブースが体験中なら `POST /api/booths/:id/action {"action":"end"}` → `{"action":"start","ticketId":…}`。

## probe.exe（実機調査用）
C で書いた小さな調査ツール。Docker Desktop を起動してから `.\build.ps1` で `src\probe.exe` ができる（CeGCC を SourceForge から、古い libgmp/libmpfr を archive.debian.org から落とす。古い 32 ビットの cc1 はバインドマウント上のファイルを stat できないので、コンテナ内でビルドして exe だけ戻している）。

端末で起動すると、画面とログ（`probe.log`、UTF-8）に同じ内容が出る。

| 確かめること | 見るところ |
|---|---|
| ENT・ESC・BKSP・テンキーのキーコード | 押すと `DOWN vk=0x.. sc=0x.. +NNms` が流れる。この値を `ticket.ini` の `key_*` に書く |
| 日本語が表示できるか | 上の 2 行が化けないか |
| 画面サイズ・OS | 起動直後の `screen WxH`、`OS x.y build n` |

## 次にやること
1. 実機（BHT-02）で `tests\qr_sheet.html` の QR を読み、スキャナー・キー・ブザー・通信をひととおり確かめる（`ticket.log` と中継のコンソールを見る）。
2. 中継の `relay.ini` に STAFF_TOKEN を入れ、本番で照会だけ試す（開始の記録はイベント前日のリセット前にするなど、本番のデータを汚さない時に）。
3. API のチームに確かめること: レシートの QR が `/t/<publicKey>` の URL でよいか、不在の券や別ブースの券で `start` するとどうなるか、BHT 用に「publicKey で 1 枚引く」API と開始だけできるトークンを足せるか（足せば `/api/state` 全体を毎回取らずに済む）。
4. 当日の運用: 中継の PC の置き場所と IP の固定、BHT の自動起動、電源キーで消えないか。
