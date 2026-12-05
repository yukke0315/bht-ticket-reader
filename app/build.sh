#!/bin/sh
# 整理券リーダー (TicketReader.exe) を Mac / Linux でビルドする (build.ps1 と同じもの)。
#   必要なもの
#     - Mono の C# コンパイラ mcs          brew install mono
#     - .NET CF 3.5 の参照アセンブリ       tools/netcf35_extract/v3.5/WindowsCE
#         NetCFSetupv35.msi を展開したものか、端末の \Windows\GAC_<名前>_v3_5_0_0_cneutral_1.dll を
#         bhtctl.py get で取って <名前>.dll にしたもの (mscorlib, System, System.Drawing, System.Windows.Forms)
#     - BHT の SDK                         sdk/bht-1281q/BHT-1200QU_OS_SDK_v116
#   使い方
#     sh app/build.sh
#   成果物は app/bin/ (TicketReader.exe と、端末に一緒に置く DLL 2 つ)
set -e
HERE=$(cd "$(dirname "$0")" && pwd)
CF=${CF_DIR:-$HERE/../tools/netcf35_extract/v3.5/WindowsCE}
SDK=${SDK_DIR:-$HERE/../sdk/bht-1281q/BHT-1200QU_OS_SDK_v116}/SDK/NET/v3.5
OUT=$HERE/bin

[ -f "$CF/mscorlib.dll" ] || { echo "CF 3.5 の参照アセンブリが見つかりません: $CF" >&2; exit 1; }
[ -f "$SDK/DNWA.BHT1200CL.dll" ] || { echo "SDK の DLL が見つかりません: $SDK" >&2; exit 1; }
mkdir -p "$OUT"

mcs -nologo -noconfig -nostdlib+ -sdk:2 -target:winexe -platform:anycpu -optimize+ -codepage:utf8 -warnaserror+ \
    -r:"$CF/mscorlib.dll" -r:"$CF/System.dll" -r:"$CF/System.Drawing.dll" -r:"$CF/System.Windows.Forms.dll" \
    -r:"$SDK/DNWA.BHT1200CL.dll" -r:"$SDK/DNWA.Exception.dll" \
    -out:"$OUT/TicketReader.exe" "$HERE"/src/*.cs

cp "$SDK/DNWA.BHT1200CL.dll" "$SDK/DNWA.Exception.dll" "$OUT/"
echo "OK: $OUT/TicketReader.exe"
