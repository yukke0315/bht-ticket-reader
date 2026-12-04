# BHTAgent（BHT-1281Q の遠隔管理）

端末で常駐する `BHTAgent.exe` と、PC から操作する `bhtctl.py` の組です。LAN（クレードル CU-1211 か無線 LAN）でつながっていれば、画面の確認、ファイルの出し入れ、アプリの起動や終了、キー操作、時刻合わせ、再起動ができます。

## しくみ

- 端末は TCP 5050 で待ち受け、UDP 5051 で「どこにいるか」に答えます（`bhtctl.py scan`）。
- 認証は `agent.ini` の `key=`。PC と端末に同じ `agent.ini` を置きます。鍵を知らない相手は操作できません。
- 端末ごとの固定 ID を `\Flash\agent.id` に作ります（3 台ともホスト名が `BHT1200QU` で同じため）。`scan` は ID ごとに `BHT-01`、`BHT-02` … の名前を `devices.json` に付けます。
- 初回起動で `\Flash\Startup\BHTAgent.lnk` を作るので、リセット後も自動で立ち上がります。
- AC 電源（クレードル）につながっている間はスタンバイに入らないようにします。電池だけのときは通常どおりスタンバイに入り、その間はつながりません。
- `update` で自分自身を差し替えられます（新しい exe を `BHTAgent.new.exe` として置き、差し替えて立ち上げ直す）。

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

## 新しい端末に入れる（最初の 1 回だけ）

1. PC で `python ..\deploy\ftp_serve.py` を動かす（`deploy\pub` を読み取り専用で配る。ログインは `deploy\ftp_login.txt`。Windows のファイアウォールを聞かれたら「プライベート」で許可）。
2. 端末のシステムメニュー「2:Communication → FTP」で、`BHTAgent.exe` と `agent.ini` を `\Flash` にダウンロードする。
3. エクスプローラで `\Flash\BHTAgent.exe` を起動し、「待受中」になれば完了。以後は `bhtctl.py` で操作できる。

## ビルド

```bash
powershell -ExecutionPolicy Bypass -File build.ps1       # 端末用 bin\BHTAgent.exe
powershell -ExecutionPolicy Bypass -File build-sim.ps1   # PC で試すシミュレータ sim\BHTAgentSim.exe
```

## 実機で分かったこと

- CF では `Panel` に `Font` を設定すると NotSupportedException になる。
- CF はソケット待ちのスレッドが残るとプロセスが終わらず exe が解放されない。終了時は `TerminateProcess` で確実に終わらせる。
- このPCでは UDP 5050 を Windows のサービスが使っているため、居場所の問い合わせは 5051 にした。
