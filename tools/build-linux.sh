#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
version=$(sed -n 's|.*<Version>\([^<]*\)</Version>.*|\1|p' Directory.Build.props)
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
name="XVPN-$version-linux-x64"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
out="$work/$name"
dotnet publish src/XVPN.Linux/XVPN.Linux.csproj -c Release -r linux-x64 --self-contained true \
    -p:DebugType=None -p:DebugSymbols=false "-p:PathMap=$PWD=/_/XVPN" -o "$out"
curl --fail --location --retry 2 --proto '=https' --proto-redir '=https' \
    https://github.com/XTLS/Xray-core/releases/download/v26.12.22/Xray-linux-64.zip \
    -o "$work/xray.zip"
echo "70d9c5eaee8950b117c1a00ee118ae1e65d3bfd4217c7447a4b37b0cb9d7d34e  $work/xray.zip" | sha256sum -c -
mkdir -p "$out/bin/xray" dist
python3 - "$work/xray.zip" "$out/bin" <<'PY'
from pathlib import Path
import sys
import zipfile
with zipfile.ZipFile(sys.argv[1]) as archive:
    for asset in ["xray", "LICENSE", "geoip.dat", "geosite.dat"]:
        base = Path(sys.argv[2])
        archive.extract(asset, base if asset.endswith(".dat") else base / "xray")
PY
# The Linux host uses libsqlite3.so.0 provided by the distribution.
rm -f -- "$out/libe_sqlite3.so"
cp LICENSE docs/linux.md "$out/"
chmod +x "$out/XVPN" "$out/xvpn-host" "$out/bin/xray/xray"
"$out/XVPN" --self-test
python3 tools/linux-smoke.py "$out"
tar -C "$work" --owner=0 --group=0 -czf "dist/$name.tar.gz" "$name"
(cd dist && sha256sum "$name.tar.gz" | tee "$name.tar.gz.sha256")
