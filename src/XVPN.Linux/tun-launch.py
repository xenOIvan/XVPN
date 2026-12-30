"""Acquire only a TUN descriptor. Xray and the profile stay in the user's process."""
import ipaddress
import json
import os
import select
import signal
import socket
import subprocess
import sys

HELPER = "/usr/local/libexec/xvpn-tun"
COMMAND = ["/usr/bin/pkexec", "--disable-internal-agent", HELPER]


def watch_host():
    # A crashed controller must not leave a live system tunnel behind. Watch
    # process descriptors instead of numeric PIDs that can be recycled.
    parent = os.getppid()
    if parent == 1:
        sys.exit("XVPN host closed.")
    host = os.pidfd_open(parent)
    core = os.pidfd_open(os.getpid())
    if os.fork() == 0:
        os.close(0)
        os.close(1)
        os.close(2)
        ready, _, _ = select.select([host, core], [], [])
        if core not in ready:
            try:
                signal.pidfd_send_signal(core, signal.SIGKILL)
            except ProcessLookupError:
                pass
        os._exit(0)
    os.close(host)
    os.close(core)


def bootstrap(config):
    # Resolve the provider before the OS resolver starts using this tunnel.
    # Preserve server names for TLS, SNI and transport headers.
    for outbound in config["outbounds"]:
        settings = outbound.get("settings") or {}
        targets = settings.get("vnext") or settings.get("servers") or [settings]
        for target in targets:
            address = target.get("address") if isinstance(target, dict) else None
            if not address or outbound.get("protocol") in ("dns", "freedom", "blackhole"):
                continue
            try:
                ipaddress.ip_address(address)
                continue
            except ValueError:
                pass
            ips = [item[4][0] for item in socket.getaddrinfo(address, None, type=socket.SOCK_STREAM)]
            config["dns"].setdefault("hosts", {})["full:" + address] = list(dict.fromkeys(ips))
            stream = outbound.setdefault("streamSettings", {})
            stream.setdefault("sockopt", {})["domainStrategy"] = "ForceIP"


def launch():
    watch_host()
    config = json.load(sys.stdin)
    bootstrap(config)
    tun, = (item for item in config["inbounds"] if item.get("protocol") == "tun")
    # Routing and DNS are configured on the helper's link, never by the core.
    tun["settings"] = {"name": "xvpn0", "MTU": 1500, "autoOutboundsInterface": "auto"}
    with os.fdopen(os.memfd_create("xvpn", os.MFD_CLOEXEC), "w+b") as data:
        data.write(json.dumps(config).encode())
        data.seek(0)
        parent, child = socket.socketpair()
        with parent, child:
            helper = subprocess.Popen(COMMAND, stdin=child, stdout=subprocess.DEVNULL,
                                      stderr=subprocess.DEVNULL, cwd="/", close_fds=True)
            child.close()
            parent.settimeout(90)
            payload, fds, _, _ = socket.recv_fds(parent, 1, 1)
            if payload != b"T" or len(fds) != 1:
                status = helper.wait(timeout=5)
                sys.exit("TUN permission denied." if status in (126, 127) else
                         "TUN setup failed. Check iproute2, /dev/net/tun and other VPNs.")
            os.dup2(data.fileno(), 0)
            os.set_inheritable(fds[0], True)
            parent.set_inheritable(True)
            os.environ["XRAY_TUN_FD"] = str(fds[0])
            os.execv(sys.argv[1], [sys.argv[1], "run", "-c", "stdin:", "-format", "json"])


if __name__ == "__main__":
    try:
        launch()
    except (OSError, ValueError, TypeError, AttributeError, KeyError, subprocess.SubprocessError):
        sys.exit("TUN startup failed. Check the Linux helper installation and Polkit prompt.")
