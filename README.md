# XVPN

**A desktop client for Xray-core on Windows, Linux and macOS.** Paste your own server links or subscription, compare real latency and download speed, and connect using your last saved rankings. XVPN includes the engine. You supply the servers.

[**Download v0.1.27**][release] · [All releases][history] · [Windows guide](docs/windows.md) · [Linux guide](docs/linux.md) · [Mac guide](docs/macos.md)

![Quick view showing the active server, upload and download graph, and network controls](docs/screenshots/quick-connected.png)

## Downloads

Choose one archive for your computer. Each includes Xray and the .NET runtime. GitHub’s **Source code** archives are for building from source.

| Platform | Download | First launch |
| --- | --- | --- |
| Windows 10 or 11 · x64 | [Windows ZIP][windows] | Extract the whole folder to a writable location and open `XVPN.exe`. Requires WebView2. |
| Linux · x86-64 | [Linux tar.gz][linux] | Install the [desktop dependencies](docs/linux.md), extract the archive and run `./XVPN` as your normal user. |
| macOS 14+ · Apple Silicon | [Mac ARM64 ZIP][arm] | Unzip, move `XVPN.app` to Applications and open it. |
| macOS 14+ · Intel | [Mac Intel ZIP][intel] | Unzip, move `XVPN.app` to Applications and open it. |

On a Mac, choose **Apple menu → About This Mac**. Apple M-series chips use ARM64. The Mac builds are locally signed previews without Apple notarization. The Windows executable is unsigned. Your OS may warn or block launch.

<details>
<summary><strong>Verify a download with SHA-256</strong></summary>

Download [SHA256SUMS.txt][sums] alongside your archive. Run the command for your platform in the downloads folder. Compare the complete hash with the matching filename in the list. If they differ, discard the archive.

**Windows PowerShell**

```powershell
Get-FileHash .\XVPN-0.1.27-win-x64.zip -Algorithm SHA256
```

**Linux**

```sh
sha256sum -c --ignore-missing SHA256SUMS.txt
```

**macOS**

```sh
shasum -a 256 XVPN-0.1.27-macos-*.zip
```

</details>

## First connection

1. Open **Simple → Add** or paste links anywhere outside a text field with **Ctrl+V** or **⌘V**. Use one link per line. XVPN fetches subscriptions immediately, so only add sources you trust.
2. Double-click a server to connect. A single click selects it. **Update, test & sort** ranks servers as results arrive. You can connect before testing finishes.
3. Choose how apps use XVPN in **Quick**. For a single app, point its SOCKS5 proxy at `127.0.0.1:10808` by default. Enable proxy DNS in that app if available.
4. Visit a site and check its destination in **Activity**. The **Connected** status confirms a local Xray listener. Check routing for the apps you use.

| Traffic capture | Windows | Linux | macOS |
| --- | --- | --- | --- |
| Local SOCKS5 | Yes | Yes | Yes |
| System Proxy | Windows proxy settings | GNOME settings | Primary IPv4 network service |
| Tunnel Entire System | Run as administrator | [Install the Polkit helper](docs/linux.md#tunnel-entire-system) | Unavailable |

**System Proxy** only affects apps that follow the OS proxy settings. Other apps can connect directly. XVPN has no kill switch. Review DNS, IPv6 and routing behavior on your own network.

## Choose your view

| View | What you can do |
| --- | --- |
| **Quick** | Connect, switch between the top three servers, monitor a minute of live traffic and toggle Auto-switch. Flags come from server labels and may differ from the exit IP. |
| **Simple** | Compare latency and speed side by side. Filter working servers, mark favorites and group requests by destination. |
| **Advanced** | Search profiles, inspect transports, read errors and pin individual domains to VPN or Direct routing. |

| Simple with Activity | Advanced with Traffic |
| :---: | :---: |
| ![Server list and destination counts](docs/screenshots/simple-mode.png) | ![Protocol details and routing decisions](docs/screenshots/advanced-mode.png) |

**Saved rankings** appear at launch. Quit while connected to resume using an eligible saved server after clean shutdown. Disconnect before quitting to start offline. Quick can refresh stale rankings in the background while connected. Speed tests use bandwidth.

**Auto-switch** starts enabled and keeps a healthy connection when another server moves up the list. By default, a failed check or latency of at least 350 ms must recur 30 seconds later. A replacement needs a fresh result of 200 ms or less and a score at least 20 points higher. Adjust limits in **Settings → Testing**.

## Releases and upgrades

| Version | Highlights |
| --- | --- |
| [v0.1.27][release] | First native macOS preview for Apple Silicon and Intel. Windows and Linux downloads now share the same release. |
| [v0.1.26][tun] | Linux full-system TUN with a separately installed helper. |
| [v0.1.25][desktop] | Windows x64 package and first Linux desktop preview. |

Quit XVPN before upgrading. Keep the previous installation until you have verified your profiles and connection.

- **Windows** · Save a backup in **Settings → Backup** before extracting the new build into a fresh folder. Restore it on the same PC under the same Windows account.
- **Linux** · Extract to a new folder. Reinstall the TUN helper from the new package if you use it. Profiles remain under `$XDG_DATA_HOME/xvpn` or `~/.local/share/xvpn`.
- **macOS** · Replace the app in Applications. Profiles remain in `~/Library/Application Support/xvpn`.

Keep your Windows `runtime` directory, Linux and Mac data directories, backups and logs private. Stored profiles can include credentials and subscription URLs. When reporting a problem, include your OS, processor, XVPN version, selected mode and steps to reproduce. Remove personal details and links from logs and screenshots.

## Build from source

| Platform | Command from the repository root | Guide |
| --- | --- | --- |
| Windows | `.\Start-XVPN.cmd` | [Standalone setup](docs/standalone.md) · [Controls and diagnostics](docs/windows.md) |
| Linux | `bash tools/build-linux.sh` | [Build and test](docs/linux.md#build-from-a-clone) |
| macOS | `python3 tools/build-macos.py` | [Build and test](docs/macos.md#from-source) |

The [offline prototype](xvpn-prototype.html) uses sample data. Open it locally to explore the interface without connecting to a server.

## Credits and license

**Mohammad Kani** maintains XVPN, an independent project distributed under the [GNU GPL v3](LICENSE). The `ServiceLib` and `ServiceLib.UdpTest` libraries derive from [2dust/v2rayN][upstream]. Changes in 2026 include the desktop interfaces, connection lifecycle, server rankings and subscription management. Original copyright notices remain in the source.

The packages include [Xray-core][xray] and, on Windows, [Wintun][wintun]. Their licenses are bundled with the engine.

[release]: https://github.com/xenOIvan/XVPN/releases/tag/v0.1.27
[history]: https://github.com/xenOIvan/XVPN/releases
[windows]: https://github.com/xenOIvan/XVPN/releases/download/v0.1.27/XVPN-0.1.27-win-x64.zip
[linux]: https://github.com/xenOIvan/XVPN/releases/download/v0.1.27/XVPN-0.1.27-linux-x64.tar.gz
[arm]: https://github.com/xenOIvan/XVPN/releases/download/v0.1.27/XVPN-0.1.27-macos-arm64.zip
[intel]: https://github.com/xenOIvan/XVPN/releases/download/v0.1.27/XVPN-0.1.27-macos-x64.zip
[sums]: https://github.com/xenOIvan/XVPN/releases/download/v0.1.27/SHA256SUMS.txt
[tun]: https://github.com/xenOIvan/XVPN/releases/tag/v0.1.26
[desktop]: https://github.com/xenOIvan/XVPN/releases/tag/v0.1.25
[upstream]: https://github.com/2dust/v2rayN
[xray]: https://github.com/XTLS/Xray-core
[wintun]: https://www.wintun.net/
