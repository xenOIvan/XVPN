# XVPN for Linux x86-64

This build includes .NET 10, Xray, geographic routing data and the Quick, Simple and Advanced views. Use a graphical Linux desktop with glibc, GTK 3 and WebKitGTK 4.1. On Ubuntu or Debian with these packages available, install the desktop dependencies once.

```sh
sudo apt install python3-gi gir1.2-gtk-3.0 gir1.2-webkit2-4.1 libsqlite3-0
```

With the archive and checksum in the same directory, verify the download and start as your normal desktop user.

```sh
sha256sum -c XVPN-0.1.27-linux-x64.tar.gz.sha256
tar -xzf XVPN-0.1.27-linux-x64.tar.gz
cd XVPN-0.1.27-linux-x64
./XVPN
```

## Connect

1. Paste a trusted server link or subscription with Ctrl+V. A subscription is fetched immediately.
2. Choose a server and connect. Check the local port under **Settings → Network**. The default is `127.0.0.1:10808`.
3. For proxy-only use, leave **Tunnel Entire System** off. Configure your app to use that SOCKS5 proxy. Enable DNS through SOCKS when supported. On GNOME you can instead switch on **System Proxy** for applications that follow desktop settings. This requires a user D-Bus session, `gsettings`, and an inactive GNOME proxy without HTTP authentication.

## Tunnel Entire System

Use this mode for applications that ignore proxy settings. It requires Linux 5.7 or newer, Python 3.9 or newer, `/dev/net/tun`, iproute2, pkexec and a graphical Polkit agent. On desktops using systemd-resolved, install `resolvectl` as well. The helper configures DNS on the tunnel link without rewriting the system resolver file.

From the verified, extracted package, install the helper once and repeat this step after upgrading it.

```sh
sudo install -D -o root -g root -m 0755 xvpn-tun /usr/local/libexec/xvpn-tun
./XVPN
```

Run XVPN as your normal user. Turn on **Tunnel Entire System** in Quick or Settings → Network, connect and approve the Polkit prompt. Changing servers or reconnecting can prompt again. The optional GNOME System Proxy switch works independently. While connected, `ip route get 192.0.2.1` should show `dev xvpn0`. Turn TUN off to return to local proxy mode.

The helper creates a temporary device and hands it to Xray. It reserves route table 20265 and policy priority 1. It declines conflicting rules. On older kernels without IPv6 policy tables it uses two IPv6 half-default routes, where more specific routes take precedence. Disconnect other VPNs before use. Xray uses the original network to reach the VPN server and resolves its hostname before activating the tunnel. Existing XVPN routing rules still apply.

TUN covers ordinary IPv4 and IPv6 TCP and UDP traffic. Applications explicitly bound to a physical interface and local network namespaces can bypass it. **There is no kill switch.** During disconnect, restart or a server switch, the original network route becomes available again. To uninstall the helper, close XVPN and run `sudo rm -- /usr/local/libexec/xvpn-tun`.

## Data and shutdown

This build has no Windows backup import or tray service. Closing the window stops Xray and attempts to restore GNOME settings. After a forced exit, check for a remaining Xray process and a manual proxy in GNOME Network settings.

XVPN keeps profiles, logs, preferences and rankings under `$XDG_DATA_HOME/xvpn` (normally `~/.local/share/xvpn`). Keep that directory private. It contains connection credentials. Extract upgrades into a fresh directory and close the previous version before starting the new one. The host needs read access to its child process entries under `/proc` to verify the local listener.

## Build from a clone

With a .NET 10 SDK, Bash, curl, Python 3, GNU tar, coreutils and the dependencies above, run `bash tools/build-linux.sh` from the repository. This publishes into a fresh temporary directory, verifies the pinned Xray archive, runs offline checks, and writes the package and checksum under `dist/`. The Linux project builds separately from the Windows solution.

To check the extracted files without a desktop, run `./XVPN --self-test` for the simulated proxy tests. From a source checkout, `python3 tools/linux-smoke.py /path/to/extracted-folder` tests profile import, a local SOCKS5 relay, disconnect, shutdown and persistence with temporary data.


Run `bash tools/linux-tun-smoke.sh /path/to/extracted-folder` on a Linux host supporting unprivileged user and network namespaces. It exercises a real TUN with local test peers and simulates desktop authorization inside a disposable namespace.
