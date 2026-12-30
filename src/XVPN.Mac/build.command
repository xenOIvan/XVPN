#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
if ! xcode-select -p >/dev/null 2>&1 || ! xcrun --find swiftc >/dev/null 2>&1; then
    echo "Install Apple's Command Line Tools with xcode-select --install, then open this file again."
    exit 1
fi
arch=$(cat architecture)
if [[ "$arch" != arm64 && "$arch" != x86_64 ]] || [[ "$arch" != "$(uname -m)" ]]; then
    echo "Please use the XVPN kit for this Mac's processor."
    exit 1
fi
if [[ -e XVPN.app ]]; then
    echo "Move the existing XVPN.app before building a new copy."
    exit 1
fi
work=$(mktemp -d "$PWD/.build.XXXXXXXX")
trap 'status=$?; rm -rf -- "$work"; exit "$status"' EXIT
app="$work/XVPN.app"
contents="$app/Contents"
resources="$contents/Resources"
mkdir -p "$contents/MacOS" "$resources"
echo "Building the XVPN window for ${arch}..."
xcrun swiftc -swift-version 5 -O -target "$arch-apple-macos14.0" main.swift -o "$contents/MacOS/XVPN"
cp Info.plist "$contents/"
cp bridge.js XVPN.icns LICENSE macos.md "$resources/"
ditto host "$resources/host"
cd "$resources/host"
chmod +x xvpn-host bin/xray/xray createdump
sign_local() {
    # A hosted Mac's clock can adjust during signing. Always verify the final signature.
    if ! codesign --force --sign - --timestamp=none "$1"; then
        sleep 2
        codesign --force --sign - --timestamp=none "$1"
    fi
    codesign --verify --strict "$1"
}
for file in *.dylib xvpn-host bin/xray/xray createdump; do
    # Preserve valid vendor signatures on the runtime and engine.
    if ! codesign --verify --strict "$file" 2>/dev/null; then
        touch "$file"
        sign_local "$file"
    fi
done
sign_local "$app"
codesign --verify --deep --strict "$app"
echo "Testing the local relay and window with temporary profiles..."
./xvpn-host --self-test
python3 "$work/../smoke.py" "$resources/host"
python3 - "$contents/MacOS/XVPN" <<'PY'
import subprocess, sys
subprocess.run([sys.argv[1], "--ui-smoke"], check=True, timeout=60)
PY
cd "$work/.."
mv "$app" ./XVPN.app
echo "Ready. Move XVPN.app to Applications to keep it."
if [[ "$#" == 0 ]]; then open ./XVPN.app; fi
