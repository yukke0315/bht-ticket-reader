# RfidReader（BHT-1281Q用のRFID読み取りテスト）

BHT-1281QULWB-CE（Windows CE 6.0、.NET Compact Framework 3.5）で動くC#アプリです。

## できること

画面上部の「RFID」「QR」ボタンでモードを切り替えます。RFIDとスキャナは同時には開かず、切り替えるたびに使わない側を閉じます。

**RFIDモード**
- トリガ（グリップトリガを含む）を押している間、UHF RFタグを読み取る
- 読んだタグはUII（EPC）ごとに1行にまとめ、読取回数と最新のRSSI（dBm）を表示する

**QRモード**
- トリガを押している間、QRコード（マイクロQR、連結QR、SQRCを含む）を読み取る
- 読んだ順に新しいものを上にして並べ、選んだ行（または最後に読んだもの）の全文を下の枠に表示する
- SQRCは、端末に暗号キーを登録してあれば非公開部も表示する。キーが合わないときは公開部だけ表示する
- 文字コードは、UTF-8として正しければUTF-8、そうでなければShift_JISとして表示する
- 端末が読み取りコード指定 `Q:E,Q:UD` を受け付けないときは、`Q`（QRとSQRCの公開部）に切り替えて開き直す

**共通**
- 「連続読取」ボタンを押すと、トリガを使わずに読み続ける。もう一度押すと止まる
- 「保存」ボタンで、exeと同じフォルダに `rfid_日時.csv` または `qr_日時.csv` を書き出す

**実機で確かめること**
- SQRCの非公開部がデータの末尾に付いて返ってくるか（`LastSQRCSecretCount` の桁数で末尾を切り分けている）
- esQRの非公開部が読めるか（SDKにesQRの記載はない）

使っているのはSDKの `DNWA.BHTCL.RFID` クラスです（`Enable` → `OnDone` → `GetDataLengthEx` / `GetData`）。
RFIDバッファは500枚で満杯になり、満杯の間は読み取りが止まります。そのため、`OnDone` のたびにバッファを空になるまで取り出しています。

## 使う前に：電波法の登録申請

RFIDリーダ部は「構内無線局 920MHz帯移動体識別用無線設備」に当たります。**総合通信局への登録申請（包括登録）を済ませ、登録状を受け取ってから**電波を出してください。開設後15日以内に開設届も出します。
手続きの詳細はユーザーズマニュアルの冒頭「無線の登録申請について」を参照してください。申請に使う技術基準適合証明番号は 001-U00073 です。
無線LANとBluetoothは手続き不要です。

## ビルド

Visual Studio 2008は不要です。Windowsに付属するC# 3.0コンパイラ（`C:\Windows\Microsoft.NET\Framework\v3.5\csc.exe`）でビルドします。
ほかに必要なのは、.NET CF 3.5の参照アセンブリだけです。これは `NetCFSetupv35.msi`（Microsoft公式）をインストールせずに展開したもので、`tools\netcf35_extract\v3.5\WindowsCE` に置いてあります。
同じフォルダの `NETCFv35.wce.armv4.cab` は端末用のランタイムです。万一、端末に.NET CF 3.5が入っていなかったときに使えます。

PC上で画面だけ確かめるときは `build-sim.ps1` を実行します。RFIDをダミーに差し替えたシミュレータが `sim\bin\RfidSim.exe` にできます。

```bash
powershell -ExecutionPolicy Bypass -File build.ps1
```

成果物は `bin\` に出ます。

- `RfidReader.exe`
- `DNWA.BHT1200CL.dll`
- `DNWA.Exception.dll`

## 端末への配置

`bin\` の3ファイルを、端末の同じフォルダ（FLASHフォルダかmicroSDカード）に置いて、`RfidReader.exe` をタップします。
microSDの場合は、PCでカードにコピーして端末に挿すのがいちばん手軽です。端末のFTPやActiveSync / WMDCでも転送できます。

## SDK付属サンプル

SDKには、動作確認用のビルド済みサンプルが入っています。

- `sdk\BHT-1200QU_OS_SDK_v116\SDK\Sample\exe\CS_RFIDtest.exe`：タグを一覧で読み取る
- `sdk\BHT-1200QU_OS_SDK_v116\SDK\Sample\exe\CS_SampleRfid.exe`：タグのRead / Write / Lock / Kill

動かすときは、`SDK\NET\v3.5` のDLLも同じフォルダに置いてください。
