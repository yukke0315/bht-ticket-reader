# BHTAgent を .NET Compact Framework 3.5 向けにビルドする（RfidReader と同じ方式）
param(
    [string]$CfDir = "$PSScriptRoot\..\tools\netcf35_extract\v3.5\WindowsCE",
    [string]$SdkDir = "$PSScriptRoot\..\BHT-1200QU_OS_SDK_v116\SDK\NET\v3.5"
)
$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework\v3.5\csc.exe"
$out = "$PSScriptRoot\bin"
New-Item -ItemType Directory -Force $out | Out-Null
$refs = @("$CfDir\mscorlib.dll", "$CfDir\System.dll", "$CfDir\System.Drawing.dll", "$CfDir\System.Windows.Forms.dll",
          "$SdkDir\DNWA.BHT1200CL.dll", "$SdkDir\DNWA.Exception.dll") | ForEach-Object { "/r:$_" }
& $csc /nologo /noconfig /nostdlib+ /target:winexe /platform:anycpu /optimize+ /codepage:65001 `
    "/out:$out\BHTAgent.exe" $refs (Get-ChildItem "$PSScriptRoot\src\*.cs").FullName
if ($LASTEXITCODE -ne 0) { throw "ビルド失敗" }
Copy-Item "$SdkDir\DNWA.BHT1200CL.dll", "$SdkDir\DNWA.Exception.dll" $out   # 初期設定 (スキャナー・Wi-Fi) で使う
Write-Host "OK: $out\BHTAgent.exe"
