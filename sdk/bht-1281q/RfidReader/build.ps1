# RfidReader を .NET Compact Framework 3.5 向けにビルドする (Visual Studio 2008 不要)
#   必要なもの
#     - Windows 付属の C# 3.0 コンパイラ  C:\Windows\Microsoft.NET\Framework\v3.5\csc.exe
#     - .NET CF 3.5 の参照アセンブリ (NetCFSetupv35.msi を展開したもの)
#   使い方
#     powershell -ExecutionPolicy Bypass -File build.ps1 -CfDir <mscorlib.dll があるフォルダ>
param(
    [string]$CfDir = "$PSScriptRoot\..\tools\netcf35_extract\v3.5\WindowsCE"
)
$ErrorActionPreference = "Stop"

$csc = "C:\Windows\Microsoft.NET\Framework\v3.5\csc.exe"
$sdkNet = "$PSScriptRoot\..\sdk\BHT-1200QU_OS_SDK_v116\SDK\NET\v3.5"
$out = "$PSScriptRoot\bin"

if (-not (Test-Path "$CfDir\mscorlib.dll")) {
    throw "CF 3.5 の参照アセンブリが見つかりません: $CfDir"
}
New-Item -ItemType Directory -Force $out | Out-Null

$refs = @(
    "$CfDir\mscorlib.dll", "$CfDir\System.dll", "$CfDir\System.Drawing.dll",
    "$CfDir\System.Windows.Forms.dll", "$CfDir\Microsoft.WindowsCE.Forms.dll",
    "$sdkNet\DNWA.BHT1200CL.dll", "$sdkNet\DNWA.Exception.dll"
) | ForEach-Object { "/r:$_" }

& $csc /nologo /noconfig /nostdlib+ /target:winexe /platform:anycpu /optimize+ /codepage:65001 `
    "/out:$out\RfidReader.exe" $refs (Get-ChildItem "$PSScriptRoot\src\*.cs").FullName
if ($LASTEXITCODE -ne 0) { throw "ビルド失敗" }

# 端末に一緒に置く DLL
Copy-Item "$sdkNet\DNWA.BHT1200CL.dll", "$sdkNet\DNWA.Exception.dll" $out -Force
Write-Host "OK: $out\RfidReader.exe"
