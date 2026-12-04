# 整理券リーダー (TicketReader.exe) を .NET Compact Framework 3.5 向けにビルドする。Visual Studio 2008 は不要。
#   必要なもの
#     - Windows 付属の C# 3.0 コンパイラ  C:\Windows\Microsoft.NET\Framework\v3.5\csc.exe
#     - .NET CF 3.5 の参照アセンブリ   tools\netcf35_extract\v3.5\WindowsCE (NetCFSetupv35.msi を展開したもの)
#     - BHT の SDK                       sdk\bht-1281q\BHT-1200QU_OS_SDK_v116 (SDK の zip を展開したもの)
#   使い方
#     powershell -ExecutionPolicy Bypass -File app\build.ps1
#   成果物は app\bin\ (TicketReader.exe と、端末に一緒に置く DLL 2 つ)
param(
    [string]$CfDir = "$PSScriptRoot\..\tools\netcf35_extract\v3.5\WindowsCE",
    [string]$SdkDir = "$PSScriptRoot\..\sdk\bht-1281q\BHT-1200QU_OS_SDK_v116"
)
$ErrorActionPreference = "Stop"

$csc = "C:\Windows\Microsoft.NET\Framework\v3.5\csc.exe"
$sdkNet = "$SdkDir\SDK\NET\v3.5"
$out = "$PSScriptRoot\bin"

if (-not (Test-Path "$CfDir\mscorlib.dll")) { throw "CF 3.5 の参照アセンブリが見つかりません: $CfDir" }
if (-not (Test-Path "$sdkNet\DNWA.BHT1200CL.dll")) { throw "SDK の DLL が見つかりません: $sdkNet (zip を展開してください)" }
New-Item -ItemType Directory -Force $out | Out-Null

$refs = @(
    "$CfDir\mscorlib.dll", "$CfDir\System.dll", "$CfDir\System.Drawing.dll",
    "$CfDir\System.Windows.Forms.dll",
    "$sdkNet\DNWA.BHT1200CL.dll", "$sdkNet\DNWA.Exception.dll"
) | ForEach-Object { "/r:$_" }

& $csc /nologo /noconfig /nostdlib+ /target:winexe /platform:anycpu /optimize+ /codepage:65001 /warnaserror+ `
    "/out:$out\TicketReader.exe" $refs (Get-ChildItem "$PSScriptRoot\src\*.cs").FullName
if ($LASTEXITCODE -ne 0) { throw "ビルド失敗" }

Copy-Item "$sdkNet\DNWA.BHT1200CL.dll", "$sdkNet\DNWA.Exception.dll" $out -Force
Write-Host "OK: $out\TicketReader.exe"
