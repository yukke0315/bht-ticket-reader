# CeGCC の Docker イメージを (無ければ) 作り、src/ をビルドする。
#   .\build.ps1          -> src/probe.exe
#   .\build.ps1 clean
param([string]$Target = "all")

# docker は進捗を stderr に出すので Stop にしない (成否は $LASTEXITCODE で見る)
$ErrorActionPreference = "Continue"
$root  = $PSScriptRoot
$image = "bht-cegcc:0.59.1"

docker image inspect $image *> $null
if ($LASTEXITCODE -ne 0) {
    docker build --platform linux/386 -t $image "$root\docker"
    if ($LASTEXITCODE -ne 0) { throw "docker build failed" }
}

# 2009 年の 32 ビット cc1 は、バインドマウントの大きな inode 番号で stat が EOVERFLOW になる。
# コンテナの中 (tmpfs) にコピーしてビルドし、できた exe だけ戻す。
docker run --rm --platform linux/386 --tmpfs /build:exec -v "${root}\src:/work" $image `
    sh -c "cp -r /work/. /build/ && cd /build && make $Target && cd /work && make -s clean && cp /build/*.exe /work/ 2>/dev/null || [ $Target = clean ]"
if ($LASTEXITCODE -ne 0) { throw "make failed" }
