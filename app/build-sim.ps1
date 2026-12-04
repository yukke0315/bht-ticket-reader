# PC 上で画面を確かめるシミュレーター (app\sim\bin\TicketSim.exe) をビルドする。
# src\ の Program.cs 以外をそのまま使い、SDK の Scanner と Beep だけ sim\FakeBht.cs のダミーに差し替える。
$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$out = "$PSScriptRoot\sim\bin"
New-Item -ItemType Directory -Force $out | Out-Null

$src = Get-ChildItem "$PSScriptRoot\src\*.cs" | Where-Object { $_.Name -ne "Program.cs" } | ForEach-Object { $_.FullName }
& $csc /nologo /target:winexe /codepage:65001 /warnaserror+ "/out:$out\TicketSim.exe" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    $src (Get-ChildItem "$PSScriptRoot\sim\*.cs").FullName
if ($LASTEXITCODE -ne 0) { throw "ビルド失敗" }
Write-Host "OK: $out\TicketSim.exe"
