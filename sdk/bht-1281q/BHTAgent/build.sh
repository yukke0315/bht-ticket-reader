#!/bin/sh
# BHTAgent を Mac / Linux でビルドする (build.ps1 / build-sim.ps1 と同じもの)。Mono の mcs が要る (brew install mono)
#   sh build.sh        端末用 bin/BHTAgent.exe (と、一緒に置く DNWA の DLL 2 つ)
#   sh build.sh sim    PC で動かすシミュレーター sim/BHTAgentSim.exe (mono で動かす。画面は出ず、画面なしで動く)
set -e
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=$HERE/../../..
CF=${CF_DIR:-$ROOT/tools/netcf35_extract/v3.5/WindowsCE}
SDK=${SDK_DIR:-$HERE/../BHT-1200QU_OS_SDK_v116}/SDK/NET/v3.5

if [ "$1" = "sim" ]; then
    mkdir -p "$HERE/sim"
    mcs -nologo -target:exe -codepage:utf8 -define:DESKTOP -warnaserror+ -nowarn:414 \
        -r:System.Windows.Forms.dll -r:System.Drawing.dll -out:"$HERE/sim/BHTAgentSim.exe" "$HERE"/src/*.cs
    echo "OK: $HERE/sim/BHTAgentSim.exe"
    exit 0
fi

[ -f "$CF/mscorlib.dll" ] || { echo "CF 3.5 の参照アセンブリが見つかりません: $CF" >&2; exit 1; }
[ -f "$SDK/DNWA.BHT1200CL.dll" ] || { echo "SDK の DLL が見つかりません: $SDK" >&2; exit 1; }
mkdir -p "$HERE/bin"
mcs -nologo -noconfig -nostdlib+ -sdk:2 -target:winexe -platform:anycpu -optimize+ -codepage:utf8 -warnaserror+ \
    -r:"$CF/mscorlib.dll" -r:"$CF/System.dll" -r:"$CF/System.Drawing.dll" -r:"$CF/System.Windows.Forms.dll" \
    -r:"$SDK/DNWA.BHT1200CL.dll" -r:"$SDK/DNWA.Exception.dll" \
    -out:"$HERE/bin/BHTAgent.exe" "$HERE"/src/*.cs
cp "$SDK/DNWA.BHT1200CL.dll" "$SDK/DNWA.Exception.dll" "$HERE/bin/"
echo "OK: $HERE/bin/BHTAgent.exe"
