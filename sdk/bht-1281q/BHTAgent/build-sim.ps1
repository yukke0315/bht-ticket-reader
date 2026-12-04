# PC 上で動かして通信を確かめるシミュレータ (sim\BHTAgentSim.exe)
$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$out = "$PSScriptRoot\sim"
New-Item -ItemType Directory -Force $out | Out-Null
& $csc /nologo /target:winexe /codepage:65001 /define:DESKTOP "/out:$out\BHTAgentSim.exe" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll (Get-ChildItem "$PSScriptRoot\src\*.cs").FullName
if ($LASTEXITCODE -ne 0) { throw "ビルド失敗" }
Write-Host "OK: $out\BHTAgentSim.exe"
