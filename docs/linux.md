# XVPN for Linux x86-64

This build includes .NET 10, Xray, geographic routing data and the Quick, Simple and Advanced views. Use a graphical Linux desktop with glibc, GTK 3 and WebKitGTK 4.1. On Ubuntu or Debian with these packages available, install the desktop dependencies once.

```sh
sudo apt install python3-gi gir1.2-gtk-3.0 gir1.2-webkit2-4.1 libsqlite3-0
```

With the archive and checksum in the same directory, verify the download and start as your normal desktop user.

```sh
sha256sum -c XVPN-0.1.25-linux-x64.tar.gz.sha256
tar -xzf XVPN-0.1.25-linux-x64.tar.gz
cd XVPN-0.1.25-linux-x64
./XVPN
```

## Connect

1. Paste a trusted server link or subscription with Ctrl+V. A subscription is fetched immediately.
2. Choose a server and connect. Check the local SOCKS5 address in Quick mode. The default is `127.0.0.1:10808`.
3. Configure your app to use that SOCKS5 proxy. Enable DNS through SOCKS when supported. On GNOME you can instead switch on **System Proxy** for applications that follow desktop settings. This requires a user D-Bus session, `gsettings`, and an inactive GNOME proxy without HTTP authentication.

Only applications using the proxy send traffic through XVPN. This build has no whole-system TUN adapter, Windows backup import, or tray service. Apps can connect directly if they ignore proxy settings. Closing the window stops Xray and attempts to restore GNOME settings. After a forced exit, check for a remaining Xray process and a manual proxy in GNOME Network settings.

XVPN keeps profiles, logs, preferences and rankings under `$XDG_DATA_HOME/xvpn` (normally `~/.local/share/xvpn`). Keep that directory private. It contains connection credentials. Extract upgrades into a fresh directory and close the previous version before starting the new one. The host needs read access to its child process entries under `/proc` to verify the local listener.

## Build from a clone

With a .NET 10 SDK, Bash, curl, Python 3, GNU tar, coreutils and the dependencies above, run `bash tools/build-linux.sh` from the repository. This publishes into a fresh temporary directory, verifies the pinned Xray archive, runs offline checks, and writes the package and checksum under `dist/`. The Linux project builds separately from the Windows solution.

To check the extracted files without a desktop, run `./XVPN --self-test` for the simulated proxy tests. From a source checkout, `python3 tools/linux-smoke.py /path/to/extracted-folder` tests profile import, a local SOCKS5 relay, disconnect, shutdown and persistence with temporary data.
