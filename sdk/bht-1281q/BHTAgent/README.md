# BHTAgent（BHT-1281Q の遠隔管理）

端末で常駐する `BHTAgent.exe` と、PC から操作する `bhtctl.py` の組です。LAN（クレードル CU-1211 か無線 LAN）でつながっていれば、画面の確認、ファイルの出し入れ、アプリの起動や終了、キー操作、時刻合わせ、再起動ができます。

## しくみ

- 端末は TCP 5050 で待ち受け、UDP 5051 で「どこにいるか」に答えます（`bhtctl.py scan`）。
- 認証は `agent.ini` の `key=`。PC と端末で同じ鍵です。端末にはペアリングで入れます（下の「初期設定」）。鍵を知らない相手は操作できません。
- 端末ごとの固定 ID を `\Flash\agent.id` に作ります（3 台ともホスト名が `BHT1200QU` で同じため）。`scan` は ID ごとに `BHT-01`、`BHT-02` … の名前を `devices.json` に付けます。
- 初回起動で `\Flash\Startup\BHTAgent.lnk` を作るので、リセット後も自動で立ち上がります。
- AC 電源（クレードル）につながっている間はスタンバイに入らないようにします。電池だけのときは通常どおりスタンバイに入り、その間はつながりません。
- `update` で自分自身を差し替えられます（新しい exe を `BHTAgent.new.exe` として置き、差し替えて立ち上げ直す）。立ち上げ直した方は画面を隠して始めるので、整理券アプリが前に残ります（初期設定中は隠しません。画面を出すには、もう一度 `BHTAgent.exe` を開く）。
- **起動時に Wi-Fi を開きます**（鍵があるとき）。DNWA の `RF` で開いた無線は、開いたプロセスが終わると閉じるため。開かないと、`update` や再起動のあとに Wi-Fi が切れたままになります。
- **起動時に時刻を合わせます。** NTP（`ntp.nict.jp` → `time.google.com` → `pool.ntp.org`）で日本時間に合わせます。
  - NTP が通らないネットワークでは、`http://www.google.com/` の応答の `Date` を使います。
  - 合うまで 30 秒ごとに試し、合ったあとは 6 時間ごとに合わせ直します。2 秒以上ずれていたときだけ時計を変え、「受け付けた操作」とログに残します。
  - `agent.ini` で変えられます: `time_sync=0`（しない）、`time_server=a,b`（空にすると NTP を使わない）、`time_url=`（空にすると HTTP を使わない）、`time_zone=9`。

## 使い方

```bash
python bhtctl.py scan                        # 探して devices.json に記録
python bhtctl.py -d BHT-01 info
python bhtctl.py -d BHT-01 shot shots/a.png  # 画面
python bhtctl.py -d BHT-01 put ../RfidReader/bin/RfidReader.exe '\Flash\RfidReader.exe'
python bhtctl.py -d BHT-01 run '\Flash\RfidReader.exe'
python bhtctl.py -d all time                 # 全台の時刻を PC に合わせる
python bhtctl.py -d all update               # 全台のエージェントを bin\BHTAgent.exe に更新
```

コマンドの一覧は `python bhtctl.py -h`。

## 新しい端末に入れる（初期設定。agent.ini は端末に置かなくてよい）

鍵（`agent.ini`）のない端末では、エージェントが「初期設定」の画面になります。**セットアップ用 QR を 1 回読めば、Wi-Fi の設定と PC とのペアリングが両方済みます。**

1. **microSD を作る**（Mac に microSD をさす）
   ```bash
   sh build.sh
   python bhtctl.py sdcard "/Volumes/BHTSETUP"
   ```
   `BHTAgent.exe` と DNWA の DLL 2 つが入ります。microSD は FAT32 にしておきます。
2. **端末で起動する**: microSD を端末に入れ、エクスプローラで `Storage Card` の `BHTAgent.exe` を開きます。
   - エージェントは自分を `\Flash` に写し、そちらを立ち上げ直します。自動起動にも登録されます。
   - 画面は「初期設定」になります。microSD はもう抜いてかまいません。
3. **セットアップ用 QR を出す**: PC で次を実行します。
   ```bash
   python bhtctl.py setup-qr <SSID>
   ```
   - Wi-Fi のパスワードはその場で聞かれます。
   - QR が一時フォルダに作られて画面に開き、コマンドは端末からの接続を待ちます。
   - 端末がすでに Wi-Fi につながっているなら、`--no-wifi` を付けます。
4. **端末で QR を読む**: 端末は Wi-Fi につないだあと、QR に書かれた PC につなぎに行き、鍵を受け取って「待受中」になります。
   - PC には「設定しました: BHT-03」のように出て、`devices.json` にも記録されます。
   - 同じ QR で、何台でも続けて設定できます。
   - 終わったら Ctrl+C で止めます。止めると、その QR はもう使えません。

### QR を使わないとき

- **Wi-Fi だけ**: `python bhtctl.py wifi-qr <SSID>` で、スマホと同じ形の Wi-Fi の QR を作れます。
- **ペアリングだけ**: 端末の画面には 6 桁の番号も出ています。`python bhtctl.py pair` を実行してその番号を打てば、ペアリングできます。
  - 初期設定中の端末が 2 台以上あるときは、`-d <IP>` で選びます。
  - 番号を引数に渡すこともできます（`pair 482913`）。

### セットアップ用 QR のしくみ

- QR に入れるもの: Wi-Fi の設定（`S` `T` `P`）、PC のアドレス（`H` `O`）、使い捨ての合言葉（`K`。24 文字の乱数）。
  ```
  BHTSETUP:1;S:<SSID>;T:WPA;P:<パスワード>;H:<PC>;O:5052;K:<合言葉>;;
  ```
- **鍵そのものは QR に入れません。** QR を撮られても、`setup-qr` を止めたあとは使えません。
- 端末は、その場で作った公開鍵を、合言葉の HMAC を付けて PC に送ります。PC は、合言葉が合う端末にだけ鍵を送ります。鍵は端末の公開鍵で暗号にし、合言葉の HMAC を付けて送ります。
- 端末は、PC の HMAC が合うときだけ鍵を受け取ります。偽の PC から鍵を押し付けられることもありません。
- QR には Wi-Fi のパスワードが入るので、使い終わったら閉じてください。

### ペアリングのしくみ

- 端末はその場で RSA の鍵の組を作ります。6 桁の番号は、公開鍵の SHA-1 から作ります。
- PC は公開鍵を受け取り、打った番号と合うかを確かめます。合わなければ鍵を送りません。これで、別の端末やなりすましには鍵を渡しません。
- 鍵は「番号 + 鍵」を公開鍵で暗号にして送ります。同じ Wi-Fi で盗み見られても、鍵は読めません。
- 端末は、番号が合うときだけ受け取ります。画面を見ていない人はペアリングできません。
- 5 回違えると、番号を作り直します。
- 初期設定中は `pairkey` と `pair` しか受け付けません。ファイル操作などはできません。

### やり直す・前の方法

- `python bhtctl.py -d BHT-01 unpair` で、端末の鍵を捨てて初期設定に戻せます。`agent.ini` は `agent.ini.old` に残ります。
- 前の方法（FTP）も使えます。
  - PC で `python ..\deploy\ftp_serve.py` を動かします。
  - 端末のシステムメニュー「2:Communication → FTP」で、`BHTAgent.exe`（と `agent.ini`）を `\Flash` にダウンロードします。
  - `agent.ini` を入れなければ、起動後に初期設定になります。
- 1.0 から 1.1 への更新は `python bhtctl.py -d all update` で行えます。DNWA の DLL も一緒に送ります。

## ビルド

```bash
sh build.sh            # Mac: 端末用 bin/BHTAgent.exe (Mono の mcs)
sh build.sh sim        # Mac: シミュレーター sim/BHTAgentSim.exe (mono で画面なしで動く。sim_scan.txt を置くとスキャンしたことになる)
powershell -ExecutionPolicy Bypass -File build.ps1       # 端末用 bin\BHTAgent.exe
powershell -ExecutionPolicy Bypass -File build-sim.ps1   # PC で試すシミュレータ sim\BHTAgentSim.exe
```

## 実機で分かったこと

- CF では `Panel` に `Font` を設定すると NotSupportedException になる。
- CF はソケット待ちのスレッドが残るとプロセスが終わらず exe が解放されない。終了時は `TerminateProcess` で確実に終わらせる。
- このPCでは UDP 5050 を Windows のサービスが使っているため、居場所の問い合わせは 5051 にした。
- セットアップ用 QR で開いた Wi-Fi は、エージェントを `update` で入れ替えたときに切れた（BHT-03、2026-12-05）。無線を開いたプロセスが終わると閉じるため。1.2.0 からは起動時に開き直す。戻すときは、端末の スタート → 設定 → コントロールパネル → BHTSettings → Wireless LAN → Information の [Open]。
- BHT-03 は、初期設定の直後に時計が 2026-03-11 に戻っていた。1.2.0 からは起動時に NTP で合わせる（実機で `ntp.nict.jp` から取れた）。
