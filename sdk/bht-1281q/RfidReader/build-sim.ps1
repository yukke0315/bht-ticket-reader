# PC 上で画面を確認するシミュレータ (sim\RfidSim.exe) をビルドする。
# src\MainForm.cs はそのまま使い、RFID ライブラリだけ sim\FakeRfid.cs のダミーに差し替える。
$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$out = "$PSScriptRoot\sim\bin"
New-Item -ItemType Directory -Force $out | Out-Null

& $csc /nologo /target:winexe /codepage:65001 "/out:$out\RfidSim.exe" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    "$PSScriptRoot\src\MainForm.cs" (Get-ChildItem "$PSScriptRoot\sim\*.cs").FullName
if ($LASTEXITCODE -ne 0) { throw "ビルド失敗" }
Write-Host "OK: $out\RfidSim.exe"
