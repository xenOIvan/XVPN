#!/usr/bin/env bash
# Run only in a disposable user, network and mount namespace. No sudo or live routes.
set -euo pipefail
cd "$(dirname "$0")/.."
package=$(realpath "$1")
unshare --user --map-root-user --net --mount --fork bash -se -- "$package" <<'NS'
mount -t sysfs sysfs /sys
mount -t tmpfs tmpfs /usr/local
mount -t tmpfs tmpfs /run
ip link set lo up
ip link add eth0 type dummy
ip link set eth0 up
ip addr add 10.0.0.2/24 dev eth0
ip route add default via 10.0.0.1
install -D -m 0755 "$1/xvpn-tun" /usr/local/libexec/xvpn-tun
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
cp -a "$1/." "$work/"
# Simulate a successful desktop authorization in this namespace only.
sed -i 's/^COMMAND = .*/COMMAND = [HELPER]/' "$work/tun-launch.py"
timeout 60 python3 -u - "$work" <<'PY'
import os, runpy, socket, subprocess, tempfile, threading, time
from pathlib import Path
smoke = runpy.run_path("tools/linux-smoke.py")
launch = smoke["launch"]

def ip(*args):
    return subprocess.check_output(["ip", *args], text=True)

def restored():
    for _ in range(60):
        if not Path("/sys/class/net/xvpn0").exists() and "20265" not in ip("rule"):
            assert "dev eth0" in ip("route","get","192.0.2.1")
            return
        time.sleep(0.1)
    raise AssertionError("TUN did not clean up")

def peer(listener):
    for family, address in [(socket.AF_INET, "192.0.2.1"), (socket.AF_INET6, "2001:db8::1")]:
        client, _ = listener.accept()
        with client:
            client.settimeout(6)
            assert client.recv(3, socket.MSG_WAITALL) == b"\x05\x01\0"
            client.sendall(b"\x05\0")
            expected = b"\x05\x01\0" + (b"\x01" if family == socket.AF_INET else b"\x04")
            expected += socket.inet_pton(family,address) + b"\0\x50"
            assert client.recv(len(expected), socket.MSG_WAITALL) == expected
            client.sendall(b"\x05\0\0\x01" + bytes(6))
            client.sendall(client.recv(64))

    control, _ = listener.accept()
    with control, socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as relay:
        control.settimeout(6)
        relay.settimeout(6)
        assert control.recv(3, socket.MSG_WAITALL) == b"\x05\x01\0"
        control.sendall(b"\x05\0")
        assert control.recv(10, socket.MSG_WAITALL)[:3] == b"\x05\x03\0"
        relay.bind(("127.0.0.1", 0))
        control.sendall(b"\x05\0\0\x01\x7f\0\0\x01" + relay.getsockname()[1].to_bytes(2, "big"))
        packet, source = relay.recvfrom(1024)
        assert packet.endswith(b"datagram")
        relay.sendto(packet, source)
        time.sleep(0.2)


with tempfile.TemporaryDirectory() as home, socket.socket() as upstream:
    upstream.bind(("127.0.0.1", 0))
    upstream.listen()
    threading.Thread(target=peer, args=(upstream,), daemon=True).start()
    proc, send, wait = launch(home, allow_errors=True)
    try:
        send("ready")
        wait(lambda s: True)
        send("importLinks",text="socks://"+"127.0.0.1:"+str(upstream.getsockname()[1])+"#Linux")
        server = wait(lambda s:s["servers"])["servers"][0]["indexId"]
        send("setTunMode",enabled=True)
        wait(lambda s:s["tunEnabled"])
        ip("rule","add","pref","1","lookup","20300")
        send("selectServer",indexId=server)
        wait(lambda s:s["connecting"])
        wait(lambda s:not s["connecting"] and not s["connected"])
        restored()
        assert "20300" in ip("rule")
        ip("rule","del","pref","1","lookup","20300")
        print("Conflict rollback passed")
        helper = Path("/usr/local/libexec/xvpn-tun")
        original = helper.read_bytes()
        helper.write_text("#!/bin/sh\nexit 126\n")
        send("selectServer",indexId=server)
        wait(lambda s:s["connecting"])
        wait(lambda s:not s["connecting"] and not s["connected"])
        restored()
        helper.write_bytes(original)
        print("Denied authorization simulation passed")
        send("selectServer",indexId=server)
        wait(lambda s:s["connected"] and not s["connecting"])
        assert "dev eth0" in ip("route","get","192.0.2.1","oif","eth0")
        for family, dest in [(socket.AF_INET,"192.0.2.1"),(socket.AF_INET6,"2001:db8::1")]:
            assert "dev xvpn0" in ip("route","get",dest)
            with socket.socket(family) as stream:
                stream.settimeout(6)
                stream.connect((dest,80))
                stream.sendall(b"hello")
                assert stream.recv(5) == b"hello"
        print("Transparent IPv4 and IPv6 TCP passed")
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
            udp.settimeout(5)
            udp.connect(("192.0.2.1", 12345))
            udp.send(b"datagram")
            assert udp.recv(128) == b"datagram"
        print("Transparent UDP relay passed")
        # Xray's static host entry answers locally with no external DNS dependency.
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as dns:
            dns.settimeout(5)
            query = bytes.fromhex("123401000001000000000000") + b"\x03dns\x06google\0\0\x01\0\x01"
            dns.sendto(query, ("198.18.0.2",53))
            reply = dns.recv(1024)
            assert reply[:2] == query[:2] and reply[2] & 128 and reply[7] > 0
        print("UDP DNS interception passed")
        send("setTunMode",enabled=False)
        wait(lambda s:not s["tunEnabled"] and s["connected"] and not s["connecting"])
        restored()
        send("setTunMode",enabled=True)
        wait(lambda s:s["tunEnabled"] and s["connected"] and not s["connecting"])
        assert "dev xvpn0" in ip("route","get","192.0.2.1")
        print("Live TUN switching passed")
        proc.kill()
        proc.wait(timeout=5)
        restored()
        print("Host crash cleanup passed")
    finally:
        if proc.poll() is None:
            send("quit")
            proc.wait(timeout=10)
    proc, send, wait = launch(home)
    try:
        send("ready")
        assert wait(lambda s:True)["tunEnabled"]
        send("connect")
        wait(lambda s:s["connected"])
        send("disconnect")
        wait(lambda s:not s["connected"] and not s["connecting"])
        restored()
        print("Saved TUN preference and clean disconnect passed")
    finally:
        send("quit")
        assert proc.wait(timeout=10) == 0
PY
NS
