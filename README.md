# BHT整理券リーダー

ロボット体験（デザイン「ロボット体験 受付端末」）の整理券を、各ブースに置いた DENSO WAVE BHT-1281Q（Windows Embedded CE 6.0、.NET Compact Framework 3.5）で読み取り、体験開始を記録するアプリ。C# で書き、SDK のスキャナー API（`DNWA.BHTCL.Scanner`）で QR を読む。

整理券のデータは受付システムの API（`https://robot-kiosk.rione.workers.dev`、Cloudflare Workers + D1。仕様は「ロボット体験 受付システム API 仕様書」）にある。BHT は**レシートの QR**（呼出状況ページの URL `https://…/t/<publicKey>`）を読み、API の状態から券を探して判定し、開始のときは API に記録する。つなぎ方は 2 通りあり、`ticket.ini` で選ぶ。

- **直接（中継なし）**: `token=` を書くと、BHT が受付 API を **http** で直接呼ぶ（`app/src/Direct.cs`）。本番は http:// でも応答する。会場に PC は要らない。
- **中継あり**: `token=` が空なら、**会場の PC で動かす中継（`relay/relay.py`）**に聞く（これまでの形）。

```
直接:   BHT ──http + STAFF_TOKEN (会場の Wi-Fi → インターネット)──> robot-kiosk
中継:   BHT ──http (会場の Wi-Fi)──> 中継 relay.py (会場の PC) ──https + STAFF_TOKEN──> robot-kiosk
```

`Direct.cs` は `relay.py` の判定と開始の手順をそのまま C# に移したもので、応答も中継と同じ key=value の形にしてから画面に渡す。両者が同じ答えを返すことは `tests/direct_check.py` で確かめる。

**直接にするときの注意**: STAFF_TOKEN（全権限）を端末の `ticket.ini` に置き、しかも暗号化されずに Wi-Fi とインターネットを流れる。端末を落とす・Wi-Fi を盗み見られると、トークンが漏れて受付のデータを書き換えられる。イベントが終わったらトークンを替える。照会のたびに `/api/state` 全体を取るので、券が多いと遅くなる。

いまあるのは、**本体 `TicketReader.exe`**、**中継 `relay.py`**、**PC 上で動くシミュレーター**、**受付 API の偽物**（テスト用）。実機（BHT-02）で、中継と偽物の API を相手に動くところまで確かめた。本番の API にはまだ開始を記録していない（STAFF_TOKEN を中継に入れていないため）。

## 中継を挟む理由（中継ありのとき）
- **BHT は本番の HTTPS を話せない。** 本番が受け付けるのは TLS 1.2 の ECDHE-ECDSA（TLS 1.0 も ECDHE-ECDSA だけ）で、Google Trust Services の ECC 証明書と SNI が要る。WinCE 6.0 の TLS は ECC にも SNI にも対応していない。
- **STAFF_TOKEN（全権限）を BHT に持たせない。** トークンは中継の `relay.ini` にだけ置く。BHT と中継のあいだは `reader_key`（`X-Reader-Key` ヘッダー）で確かめる。BHT を落としてもトークンは漏れない。
- **API に「券を publicKey で引く」口が無い。** 中継が `GET /api/state` の `waiting`・`absent`・`booths[].current` から探す。一覧に出ない券（体験済み・取消）は `/t/<publicKey>` があるかで見分ける。BHT 側はこの面倒を知らずに済む。
- 本番の API が変わっても、直すのは中継（Python）だけで、BHT の exe は配り直さなくてよいことが多い。

代わりに、**当日は中継の PC を会場の Wi-Fi で動かしておく必要がある。** PC が落ちると BHT は「中継 (PC) につながりません」になる。

## 構成
```
app/src/MainForm.cs     画面の流れと入力（待機・確認・結果）、ログ
app/src/Screens.cs      画面の描き方（大きな文字、下のキーの帯）
app/src/Protocol.cs     画面に依存しない部分（レシート QR の解析、中継の応答の解析、文言、ticket.ini、時計）
app/src/Http.cs         中継への HTTP 要求（別スレッド、タイムアウト付き、X-Reader-Key）
app/src/Direct.cs       受付 API を直接呼ぶ（relay.py の判定と開始を移したもの、小さな JSON 読み取り）
app/src/Device.cs       スキャナーとブザー（SDK の DNWA.BHTCL）
app/src/Program.cs      端末用の起動部（全画面）
app/sim/                PC 用シミュレーター（SDK のダミー、操作パネル、スクリプト実行）
app/build.ps1           端末用ビルド（csc v3.5 + CF 3.5 参照アセンブリ）→ app/bin/
app/build.sh            同じものを Mac / Linux で（Mono の mcs）
app/build-sim.ps1       シミュレーターのビルド → app/sim/bin/TicketSim.exe
app/ticket.ini.sample   端末の設定ファイルの見本
relay/relay.py          中継（Python 標準ライブラリだけ）
relay/relay.ini.sample  中継の設定の見本（relay.ini は秘密なので git に入れない）
mock/fake_kiosk.py      受付 API の偽物（中継のテスト用。仕様書の形を真似る）
mock/qr_sheet.py        偽物の券をレシートと同じ QR にして HTML にまとめる（実機で読む用）
tests/run_sim.py        シミュレーター → 中継 → 偽物の API を通しで動かす（画面写真を tests/shots/ に保存）
tests/direct_check.py   Direct.cs と relay.py に同じ券を聞いて答えを比べる（Mono で動かす）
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
   msi を落とさなくても、BHTAgent が入った端末から取れる（参照に要るのは 4 つだけ）:
   ```bash
   cd sdk/bht-1281q/BHTAgent
   for n in mscorlib System System.Drawing System.Windows.Forms; do python bhtctl.py -d BHT-02 get "\\Windows\\GAC_${n}_v3_5_0_0_cneutral_1.dll" ../../../tools/netcf35_extract/v3.5/WindowsCE/$n.dll; done
   ```
3. **Python**: 中継と偽物の API は標準ライブラリだけ。QR のシートを作るときだけ `pip install qrcode`、BHT の初回の配置に `pip install pyftpdlib`。

## ビルド
```powershell
powershell -ExecutionPolicy Bypass -File app\build.ps1
```
`app\bin\` に `TicketReader.exe` と、端末に一緒に置く `DNWA.BHT1200CL.dll`・`DNWA.Exception.dll` ができる。Visual Studio 2008 は要らない（Windows 付属の `C:\Windows\Microsoft.NET\Framework\v3.5\csc.exe` を使う）。警告もエラー扱いにしている。

Mac では `brew install mono` のあと:
```bash
sh app/build.sh
python3 tests/direct_check.py     # 直接呼ぶ部分が中継と同じ答えを返すか
```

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
画面の下の帯は、画面のすぐ下にある 3 つのキー（左 BKSP・中 SCAN・右 ENT）を ▼ で指し、押すと何が起きるかを短く書く。左は「戻る・やめる」（灰）、右は主な操作（緑＝開始、紺＝呼ぶ、黄＝注意して通す）。帯の左右と設定画面の 1・9 は画面を指で押しても同じ動きをする（中の「スキャン」はトリガーで読むので押せない）。上の紺の帯は「ブース A」、電池の残量、時刻だけ（電池は 30 秒ごとに読む。20% 以下は赤、充電中は稲妻。`ticket.log` に `battery low` を残す）。描き方は `app/src/Screens.cs`。

ログは exe と同じフォルダーの `ticket.log`（UTF-8、追記、読んだ QR と結果をすべて残す）。

| 画面 | 色 | 操作 |
|---|---|---|
| 待機 | 白 | トリガーで QR を読む → 形式を確かめる → 中継に照会。BKSP（か 1）：待ち一覧、ENT：呼び出し |
| 照会中・記録中 | 灰 | ESC・BKSP：やめる |
| 確認 | 白（warn は上に黄色の帯） | 数字：人数（押した 1 桁がそのまま人数、1〜定員）、ENT：体験開始（warn は 2 回）、ESC・BKSP：やめる、別の QR を読む：そちらに切り替え |
| 結果 | 緑＝開始 / 赤＝通せない・通信エラー | 緑: 少しして待機へ（QR を読めば次の券）。赤: 次の QR を読めばそのまま照会へ（ENT・ESC・BKSP でも待機へ戻る）。通信エラーのときは ENT で同じ人数のまま再送 |

- 端末だけで赤にするもの: レシートの QR でない、Web 予約の QR（`RKR:…`。発券機で整理券に替えてもらう）。
- 確認画面には番号、ブースと時間枠（順番待ちなら「順番待ち」）、人数（子どもの人数）を出す。人数欄はサーバーの人数から始まる。変えて開始すると、中継が先に API の人数を変える（時間枠の残りが足りなければサーバーが断り、その文が赤の画面に出る）。
- ブースで前の組が体験中なら、確認画面に「体験中の A-003 は終了になります」と出る。開始すると中継が前の組を「終了」にしてから開始する（API の start は体験中のブースでは失敗するため）。
- 記録中に ESC でやめた場合は、記録されたかどうか分からないので `ticket.log` に WARNING を残す。もう一度読めば「使用済み」かどうかで分かる。
- **名前解決（DNS）**: 直接のときは本番の名前を IPv4 で引いて覚え、つながらなくなるまでそのアドレスで送る（会場の Wi-Fi に IPv6 の出口が無くても待たないように）。名前は起動時と 5 分ごとに画面の操作とは別に裏で引き直す。端末で名前を引くと、しばらく使わなかった後に 12 秒かかって時間切れになったことがあるため。`ticket.log` に `dns … 14ms`、API ごとに `api GET /api/state 200 450ms` と時間を残す。
- 通信の見張り: `HttpWebRequest` のタイムアウトが効かない場合に備えて、画面側でも `timeout_ms` + 1.5 秒で打ち切る。
- 画面の右上隅をタップすると、確かめてから終了する。
- 正しい券を読むと短く 1 回鳴る（体験開始と同じ音）。黄色と赤は低めの音で短く 2 回（ブッブッ）とバイブ。
- QR を読んだ瞬間に一瞬だけ鳴る（`read_beep_hz`、既定 1300Hz、0 で鳴らさない）。
- **同時体験数**（2026-12-04 の API 変更。1 ブースで複数組を同時に体験）: API の `booths[].lanes` と `running` を見る。空いている台があれば、体験中でも黄色にせずにそのまま開始する（API が空いている一番若い台に入れる）。全部の台が埋まっているときだけ黄色の「全 N 台が体験中です」になり、ENT 2 回で `booths[].current`（いちばん早く始めた組）を `end`（`ticketId` 指定）してから開始する。体験中の 2 台目以降の券を読んでも「使用済み」になる。待ち一覧と呼び出し画面には体験中の番号と埋まっている台の数（例 `A-002, A-003 (2/3台)`）を出す。`lanes` も `running` も無い古い API なら 1 台・`current` の 1 組とみなす（前と同じ動き）。同時体験数そのものは受付の画面で変える（BHT からは変えない）。
- **台を選んで開始**（直接のときだけ、同時体験数が 2 以上のブース、2026-12-05 の API 変更）: 確認画面に台を並べる（体験中の台はその番号、空きは「空き」）。最初は空いている一番若い台、全部埋まっていればいちばん早く始めた組の台を選んでおく。**F1〜F3**（端末では 0x70〜0x72）か台を指で押して選び直す（4 台目は指だけ。F4 は設定画面のキーのため）。体験中の台を選ぶと黄色の「2台目が体験中 / A-011 を終了して開始」になり、ENT 2 回でその台の組を `end`（`lane` 指定）してから、`start` に `lane` を付けて始める。緑の画面に「2台目」と出す。照会の応答には台ごとの体験中 `running_lanes=1:A-003,2:A-002` を足した（中継も同じ）。
- **呼び出し**（直接のときだけ）: 待機画面で ENT を押すと、そのブースの次の組（API の `booths[].next`）と待ち組数、体験中の番号を出す。もう一度 ENT で呼び出す（`tickets/:id/action call`。呼び出し済みなら `recall`）。緑の「呼び出しました」は少しして待機に戻る。待っている組がいなければそう出す。
- **待ち一覧**（直接のときだけ）: 待機画面で BKSP（か 1）を押すと、そのブースの体験中の番号、待ち（API の `waiting` のうちこのブース、API の順。呼び出し済みには「呼出済」）、不在の組を出す。1 で取り直し、ESC で戻る。**F9〜F12 は 左・下・上・右**（矢印キーと 2・8 も使える）: 上下で組を 1 つずつ選び、左右で 1 画面ずつ送る。ENT で選んだ組の呼び出し画面へ進み、もう一度 ENT でその組を呼び出す（id で `call`、呼び出し済みなら `recall`。次の組でなくても呼べる。不在の組も選べる）。選んだ組が一覧から外れていたら（体験中・取消など）呼ばずにそう出す。**指でも選べる**: 行を押すとその組を選び、選んでいる行をもう一度押すと ENT と同じ（呼ぶ・戻す・終了）。上下に指でなぞるとスクロールする（選んでいる行は見える範囲に残す）。
- **一覧から体験を終える**（直接のときだけ）: 待ち一覧のいちばん上に体験中の組を台の順に出す（「体験中 2/3台」の見出し、番号、台、始めた時刻）。最初は待ちの先頭を選んでおく。体験中の組を選ぶと右のキーが「終了」になり、ENT で確かめる画面（始めてから何分か、台、人数、「体験を終えますか？」）へ進み、もう一度 ENT で終える（`booths/:id/action end` に `ticketId`）。ほかで先に終えていれば終えずにそう出す。一覧の応答に `run=<台>|<番号>|<人数>|<始めた時刻>|<id>` を足した。
- **整理券を発行する**（直接のときだけ）: 整理券を持っていない人のために、待機画面に「0 整理券を発行」を出す。0 か指で押すと発行画面へ進み、人数を数字キーで決め（1〜定員。最初は 1 名）、ENT でこのブースの順番待ちの券を作って（`POST /api/tickets`、`type: queue`、子ども 0）、そのまま受付端末（T2s）で印刷させる（下の印刷と同じ流れ）。印刷できると緑の「発行しました」。満席・受付休止・停止中などは API の理由を赤で出す。発行できたかどうか分からないとき（応答が届かない）は、二重に発行しないように自分ではやり直さず、受付端末の待ちで確かめてもらう。発行はできたが印刷できなかったときは赤の「発行済み・印刷できず」と番号を出す（待ち一覧からその組を選び、0 で印刷し直せる）。時間枠の券は BHT からは発行しない。
- **整理券を印刷させる**（直接のときだけ、2026-12-05 の API 変更）: 呼び出し画面（待ち一覧で組を選んで ENT、または待機画面の ENT で次の組）に「0 整理券を印刷」を出す。0 か指で押すと受付端末（T2s）に印刷を頼む（`tickets/:id/action print`。見た目は受付で発券したときと同じ）。頼んだあとは `print-jobs/:id` を 1.5 秒ごとに見て「印刷待ち」（受付端末が受け取るのを待つ）→「印刷中」→ 緑の「印刷しました」（どの端末で印刷したか）になる。ふつうは 2〜4 秒。プリンタのエラーは赤の「印刷できませんでした」（理由つき）、受付端末が 2 分受け取らなければ赤の「印刷されませんでした」（あとから出ることはない）。取り消した整理券は API が断る。印刷させる端末は ticket.ini の `print_terminal=`（空ならどの受付端末でもよい）。待っている間に「閉じる」（ESC）で戻っても、頼んだ印刷は取り消されない。頼んだ応答が届かなかったとき（頼めたか分からない）は、2 枚出ないように自分では頼み直さず、受付端末で確かめてもらう。
- **不在の組を戻す**（直接のときだけ、2026-12-05 の API 変更）: 待ち一覧の下に不在の組を最近不在にした順に出す（不在にした時刻つき）。不在の組を選ぶと右のキーが「戻す」になり、ENT で戻し方を選ぶ画面へ進む。**1：すぐ呼ぶ**（呼び出し済みにして呼出表示に出す）、**2：待ちの先頭へ**、**3：待ちの最後へ**。数字キーかボタンを指で押す。`tickets/:id/action restore` に `position` を `call` / `front` / `back` で付ける。もう不在でなければ（ほかで戻した・取消など）戻さずにそう出す。**不在の券を読んだときも**同じ画面になる（本人が目の前にいるので 1 は「いま開始する」）。1 で人数の確認へ進み、ENT で元の順番に戻してから開始する（全部の台が埋まっていれば黄色の「体験中」で確かめる）。2・3 は開始せずに待ちの先頭・最後へ戻す。照会の応答には券の `id` と不在にした時刻 `absent_at` を足した（中継も同じ）。
- **自動起動**: 起動すると `\Flash\Startup\TicketReader.lnk` を置くので、リセット後も自動で立ち上がる。二重には起動しない。起動して 60 秒の間は、ほかのアプリ（自動起動の BHTAgent の画面など）が手前に出たら前に戻る。スキャナーを DENSO の `kbifCE.exe`（読んだ内容をキー入力に流す常駐ツール）が使っていたら止めて開き直し、開けないときは 3 秒ごとに開き直す。
- 画面いっぱいに出し、タスクバーは隠す。**F4 を 5 回続けて押す**（`key_settings`、押す間は 1.5 秒以内）と設定画面になり、タスクバーも出る。設定画面では 1 でブースを `ticket.ini` の `booths=` の順（既定 A→B→C）に切り替え（`booth=` を保存）、9 を 2 回でアプリを終了（タスクバーは戻る）、ESC か ENT で戻る（タスクバーはまた隠れる）。使っていないキーを押すと `ticket.log` に `key 0x..` と残るので、F4 が別のコードで届く端末ではその値を `key_settings` に書く。
- キーは実機の表示どおり ESC（0x1B）と BKSP（0x08）。どちらも「やめる・戻る」。`ticket.ini` の `key_clear`・`key_back` で変えられる。

### 判定（中継がする）
| 結果 | reason | 条件 |
|---|---|---|
| 赤 | `not_found` | 今日の券に無い（`/t/` も 404） |
| 赤 | `used` | 体験中（ブースの `running` のどれか）か、この中継・端末が開始を記録した券 |
| 赤 | `closed` | 一覧に無いが `/t/` はある＝体験済みか取消 |
| 赤 | `other_booth` | 別のブースの券 |
| 赤 | `booth_stopped` | ブースが停止中 |
| 赤 | `server` | 開始のとき API が断った（文は API の `error` をそのまま出す） |
| 黄 | `absent` | 不在にした券（通すと `restore` してから開始） |
| 黄 | `not_called` | 順番待ちの券で、呼出中でもブースの次でもない |
| 黄 | `early` / `late` | 時間枠の 5 分より前 / 枠が終わった（時刻はサーバーの `now`） |
| 黄 | `busy` | 全部の台が体験中（通すといちばん早く始めた組を終了して開始） |

## シミュレーター（実機なしで試す）
```powershell
powershell -ExecutionPolicy Bypass -File app\build-sim.ps1
python tests\run_sim.py
```
`run_sim.py` は偽物の API を 127.0.0.1:18787（時刻は 14:00 に固定）、中継を 127.0.0.1:18080 で立て、シミュレーターにスクリプトで操作させて、偽物の API の状態とログを確かめる。14 項目: 人数を直して開始（定員超えの数字は効かない）、使用済み、赤のあいだは読まない、前の組が体験中（終了して開始）、体験済み、知らない券、予約の QR、形式の違う QR、別ブース、時間枠前を ESC でやめる、不在の券を戻して開始、未呼出、定員超えをサーバーが断る、本番が落ちたときの再送。画面の写真は `tests\shots\`、中継のログは `tests\shots\relay.log`。

手で触るときは `app\sim\bin\TicketSim.exe` を起動する（同じフォルダーに `ticket.ini` を置く）。横の操作パネルに QR の中身を貼って「読む」、端末のキーを押す。

## 実機で試す（偽物の API 相手）
直接のとき（中継なし）: 偽物の API を BHT から届くアドレスで立て、`ticket.ini` に `api=http://<PC の IP>:18788` と `token=test-staff` を書く。
```bash
python3 mock/fake_kiosk.py --host 0.0.0.0 --now 14:00
python3 mock/qr_sheet.py
```
中継のとき:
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
- 開始で中継が呼ぶ API: 人数が違えば `POST /api/tickets/:id/action {"action":"people"}` → 不在なら `restore` → ブースが体験中なら `POST /api/booths/:id/action {"action":"end"}` → `{"action":"start","ticketId":…}`。
- 呼び出しで中継が呼ぶ API: `POST /api/tickets/:id/action {"action":"call"}`（呼出中なら呼び直し）。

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
