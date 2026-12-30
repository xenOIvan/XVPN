"""Build an offline macOS kit on any .NET 10 host, or a tested .app on macOS."""
import argparse
from hashlib import sha256
from pathlib import Path
import platform
import re
import struct
import subprocess
import sys
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[1]
MAC = ROOT / "src/XVPN.Mac"
TARGETS = {
    "arm64": ("arm64", 0x100000C, "arm64-v8a", "c3557df4142391c5d10e9f05ef35bd7ed5ea0bb6e6d847eeb03ec350db2f130d"),
    "x64": ("x86_64", 0x1000007, "64", "feb840618e02b5df981a920f19b00222c5ff939dfde8e56ac2f7b2cf5a91e6da"),
}


def icon():
    # The existing XVPN icon contains PNG frames. Preserve them in an ICNS container.
    data = (ROOT / "src/XVPN.App/Assets/XVPN.ico").read_bytes()
    tags = {16: b"icp4", 32: b"icp5", 64: b"icp6", 128: b"ic07", 0: b"ic08"}
    frames = bytearray()
    for entry in struct.iter_unpack("<BBBBHHII", data[6:6 + 16 * data[4]]):
        width, size, offset = entry[0], entry[-2], entry[-1]
        if width in tags:
            frames.extend(struct.pack(">4sI", tags[width], size + 8))
            frames.extend(data[offset:offset + size])
    return struct.pack(">4sI", b"icns", len(frames) + 8) + frames


def verify(data, cpu):
    if data[:8] != struct.pack("<II", 0xfeedfacf, cpu):
        raise ValueError("Incorrect Mach-O architecture")
    return data


def archive(path, entries, prefix):
    with zipfile.ZipFile(path, "w") as output:
        for name, data in sorted(entries.items()):
            item = zipfile.ZipInfo(prefix + "/" + name)
            item.create_system = 3
            executable = name in {"Build XVPN.command", "host/xvpn-host", "host/bin/xray/xray", "host/createdump"}
            item.external_attr = (0o100755 if executable else 0o100644) << 16
            output.writestr(item, data, compress_type=zipfile.ZIP_DEFLATED, compresslevel=5)


def build(args, work):
    arch, cpu, suffix, expected = TARGETS[args.arch]
    version = re.search(r"<Version>([\d.]+)</Version>", (ROOT / "Directory.Build.props").read_text()).group(1)
    name = f"XVPN-{version}-macos-{args.arch}"
    output = ROOT / "dist"
    output.mkdir(exist_ok=True)
    host = work / "publish"
    subprocess.run(["dotnet", "publish", "src/XVPN.Mac/XVPN.Mac.csproj", "-c", "Release",
                    "-r", "osx-" + args.arch, "--self-contained", "true", "-o", str(host),
                    "-p:DebugType=None", "-p:DebugSymbols=false", f"-p:PathMap={ROOT}=/_/XVPN",
                    "-p:IncludeSourceRevisionInInformationalVersion=false", *args.dotnet],
                   cwd=ROOT, check=True)
    xray = args.engine or work / "engine.zip"
    if not args.engine:
        url = f"https://github.com/XTLS/Xray-core/releases/download/v26.12.22/Xray-macos-{suffix}.zip"
        subprocess.run(["curl", "--fail", "--location", "--retry", "2", "--proto", "=https",
                        "--proto-redir", "=https", "-o", str(xray), url], check=True)
    if sha256(xray.read_bytes()).hexdigest() != expected:
        raise ValueError("Engine checksum mismatch")
    entries = {
        "Build XVPN.command": (MAC / "build.command").read_bytes(),
        "main.swift": (MAC / "main.swift").read_bytes(),
        "Info.plist": (MAC / "Info.plist").read_bytes().replace(b"__VERSION__", version.encode()),
        "architecture": arch.encode(), "XVPN.icns": icon(),
        "bridge.js": (ROOT / "src/XVPN.Unix/bridge.js").read_bytes(),
        "LICENSE": (ROOT / "LICENSE").read_bytes(),
        "macos.md": (ROOT / "docs/macos.md").read_bytes(),
        "smoke.py": (ROOT / "tools/linux-smoke.py").read_bytes(),
    }
    for path in host.rglob("*"):
        if not path.is_file() or path.name == "libe_sqlite3.dylib":
            continue
        relative = path.relative_to(host).as_posix()
        if not (relative in {"xvpn-host", "createdump", "xvpn-host.deps.json", "xvpn-host.runtimeconfig.json",
                             "wwwroot/index.html", "wwwroot/app.js", "wwwroot/styles.css"}
                or path.suffix in {".dll", ".dylib"}):
            raise ValueError(f"Unexpected host output: {relative}")
        entries["host/" + relative] = path.read_bytes()
    with zipfile.ZipFile(xray) as engine:
        for asset in ("xray", "LICENSE", "geoip.dat", "geosite.dat"):
            folder = "host/bin/" if asset.endswith(".dat") else "host/bin/xray/"
            entries[folder + asset] = engine.read(asset)
    for exe in ("host/xvpn-host", "host/bin/xray/xray", "host/createdump"):
        verify(entries[exe], cpu)
    kit = output / (name + "-kit.zip")
    archive(kit, entries, name)
    if args.kit_only:
        result = kit
    else:
        if sys.platform != "darwin" or arch != platform.machine():
            raise RuntimeError("Use --kit-only for cross-compilation")
        subprocess.run(["ditto", "-x", "-k", str(kit), str(work)], check=True)
        folder = work / name
        subprocess.run(["bash", "Build XVPN.command", "--no-open"], cwd=folder, check=True)
        result = output / (name + ".zip")
        subprocess.run(["ditto", "-c", "-k", "--keepParent", "XVPN.app", str(result)], cwd=folder, check=True)
    digest = sha256(result.read_bytes()).hexdigest()
    result.with_suffix(".zip.sha256").write_text(f"{digest}  {result.name}\n", encoding="ascii")
    print(result, digest)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--arch", choices=TARGETS, default="arm64" if platform.machine() == "arm64" else "x64")
    parser.add_argument("--kit-only", action="store_true")
    parser.add_argument("--engine", type=Path, help="Use an already downloaded Xray archive")
    parser.add_argument("dotnet", nargs=argparse.REMAINDER, help="Additional dotnet publish options after --")
    options = parser.parse_args()
    if options.dotnet[:1] == ["--"]:
        options.dotnet.pop(0)
    with tempfile.TemporaryDirectory() as temp:
        build(options, Path(temp))
