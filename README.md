# XVPN for Windows and Linux

An x64 desktop client for **Xray-core**, built by **Mohammad Kani**. Start in **Quick** mode for one-click daily connections, switch to **Simple** to compare servers beside live throughput and destination metrics, or open **Advanced** for protocol details, search, routing rules, and full traffic inspection.

See **Settings → About** for project credits and the [GitHub repository](https://github.com/xenOIvan/XVPN).

![XVPN Quick Mode](docs/screenshots/quick-connected.png)

## Linux preview

[Linux setup and build instructions](docs/linux.md) cover the x86-64 package, desktop dependencies and local proxy setup. Run `bash tools/build-linux.sh` to build it from source. Linux supports local SOCKS5, GNOME proxy settings and optional full-system TUN with a separately installed network helper. Protected backup files require Windows.

## Windows at a Glance

- **Three interface modes (`Quick` · `Simple` · `Advanced`)** — Start clean with a single power button and 60-second throughput graph, or open server rankings, destination metrics, and raw traffic logs when you need them.
- **Instant startup from cached rankings (~1.7 s)** — Restores your last measured latency and speed results from the local database so you can connect immediately without waiting minutes for a full scan.
- **Conservative Auto-switch** — Enabled by default each launch; keeps healthy connections alive and only switches after sustained poor latency/failure confirms a much better server.
- **Live incremental testing & composite scoring** — Latency and speed results stream into the list in real time, re-sorting on the fly while letting you connect early or cancel without losing completed results.
- **`Ctrl+V` link & subscription import** — Paste subscription URLs or share links (`vless://`, `vmess://`, `trojan://`, `ss://`, `hysteria2://`, `tuic://`, `wireguard://`, `socks://`) anywhere outside a text field to add and auto-refresh them.
- **Live Activity & Traffic inspector** — Track 60-second VPN upload/download rates, request counts, route totals (`VPN` / `Bypass` / `Blocked`), grouped destinations, and one-click **Always VPN** / **Always Direct** domain overrides.
- **Hardened privacy & security** — Strict `connect-src 'none'` WebView2 CSP, `stdin`-piped Xray configs (never written to disk), stripped `allowInsecure` flags, fail-closed proxy-bound subscription refreshes, DPAPI-protected `.xvpn` backups, and scrubbed DNS/converter defaults.
- **Standalone one-command setup** — Clone and run `.\Start-XVPN.cmd`; missing dependencies (Xray-core, Wintun, .NET 10, WebView2) are downloaded, checksum/signature verified, and built automatically with zero v2rayN installation required.

---

## Visual Tour

### Quick Mode — Daily One-Click Control

**Quick** opens on every launch with everything you need for daily use and nothing else: an unmistakable color-coded power button (**blue** when ready to connect, **green** when connected, **amber** while connecting, **coral** when cleanup needs a retry), a 60-second upload/download chart, and translucent glassy-green **Tunnel Entire System** (`xray_tun`) and **System Proxy** toggles.

| Connected — Live 60s Graph | Ready to Connect — Blue State |
| :---: | :---: |
| ![XVPN Quick Mode Connected](docs/screenshots/quick-connected.png) | ![XVPN Quick Mode Disconnected](docs/screenshots/quick-disconnected.png) |

Directly under the connection status sits a single compact control bar:

- **Top-3 country flags** — Click any flag to connect or switch instantly; hover for server name and latency. Each flag uses the country in the server label (it does not measure the exit IP).
- **Inline `Auto-switch` toggle** — Enable or disable conservative automatic switching right from the hero bar.
- **`↻` Force reload icon** — Kick off an immediate subscription and server refresh (spins while running; click again to cancel).

If you quit while connected, XVPN automatically reconnects to the best saved eligible server on the next launch. Disconnect before quitting to start offline. Minimizing to the tray leaves your session running. A clean quit or Windows sign-out saves a one-use resume flag for this Windows account; crashes, incomplete cleanup, backup restores, occupied proxy ports, or missing eligible results prevent automatic resume. TUN still requires an administrator launch. The explicit `--autoconnect` option overrides a disconnected quit.

Saved results reflect the last test run (older installations may have no test date). By default, **Quick** quietly runs one background subscription and speed refresh per launch while connected if results are undated or at least 24 hours old. This uses bandwidth and applies the same Auto-switch rules. Turn it off under **Settings → Testing → Refresh saved rankings**.

---

### Simple Mode & Activity Metrics

**Simple** puts delay and speed side by side with favorites (`★`), a **Working** filter, **Update, test & sort**, and **`+ Add`**. The right-side **Activity** panel tracks the last 50 to 300 requests grouped by destination alongside a live 60-second VPN rate sparkline, connection counts, aggregate transfer totals, and clickable **VPN**, **Bypass**, and **Blocked** route filters.

![XVPN Simple Mode and Activity Panel](docs/screenshots/simple-mode.png)

- Rates describe the VPN route. Transfer totals report aggregate VPN and bypass data from Xray since launch (Xray access lines do not include bytes per destination).
- **Pause** freezes the Activity panel independently of the detailed traffic log.
- Click a server once to select it in blue (the active server stays green); double-click or press **Enter** to activate and connect.

---

### Advanced Mode & Traffic Inspector

**Advanced** adds server search, subscription filtering, protocol security badges (`REALITY`, `XHTTP`, `WS·TLS`, `⚠ No TLS`), composite `0–99` **Score** pills, and the inline **Traffic** feed. Expand any request row to inspect its route, protocol, and matched rule — and pin exact domains with one-click **Always VPN** or **Always Direct** overrides.

![XVPN Advanced Mode and Traffic Inspector](docs/screenshots/advanced-mode.png)

- Toggle **Show full log** for selectable, wrapped Xray access lines, core warnings, and application errors (URLs and common credentials are masked; lines are capped at 2,048 characters).
- Click the expand icon beside **Pause** to fill the window with the log (**Back** or `Esc` returns to the list).
- Press `Delete` to remove a selected profile locally and `Ctrl+Z` to restore removals in reverse order during the current session (disconnect or switch before removing the active server).

---

### Live Incremental Testing & `Ctrl+V` Import

Testing streams results as each server responds, immediately ranking fast working nodes above **Pending**, **Previous**, and **Skipped** profiles. The best server updates dynamically during speed testing, and cancelling preserves all completed results. Older measurements marked **Previous** remain visible and cannot win automatic selection.

![XVPN Live Incremental Testing](docs/screenshots/live-testing.png)

- Press **`Ctrl+V`** outside any text field (or click **`+ Add`**) with one subscription URL or server link per line.
- XVPN fetches new subscriptions immediately — only add providers you trust, and prefer HTTPS. A pasted subscription must supply standard share links or their Base64 encoding.
- Manage, rename, refresh, or remove individual subscriptions anytime under **Settings → Sources**. Disabled quick paste still permits pasting inside the **Add** dialog.

---

### Settings, Routing & Conservative Auto-Switch

**Settings** is organized into seven clean tabs: **General**, **Network**, **Routing**, **Testing**, **Sources**, **Backup**, and **About**.

![XVPN Settings — Network](docs/screenshots/settings-network.png)

| Testing & Ranking | Routing & Domain Overrides |
| :---: | :---: |
| ![XVPN Settings — Testing](docs/screenshots/settings-testing.png) | ![XVPN Settings — Routing](docs/screenshots/settings-routing.png) |

| Tab | What you can configure |
| --- | --- |
| **General** | Text size (100–150%, default 115%), spacing (default Comfortable), reduce motion, restore default layout (908 × 760), server list defaults, flags, speed column, favorites-first sorting, Activity panel, full log, and history limit. |
| **Network** | **Tunnel Entire System** (`xray_tun`), **System Proxy**, local proxy port (disconnect before changing), hide unencrypted servers filter, administrator elevation status, and blocked-egress counter. |
| **Routing** | Default routing profile selection plus exact-domain **VPN** / **Direct** overrides that take priority over the default route. |
| **Testing** | 24-hour background ranking refresh, **Auto-switch**, check interval, minimum score gain, max delay limit for automatic selection, download-speed vs low-delay scoring weight, and latency batch size. |
| **Sources** | Import links, toggle quick paste (`Ctrl+V`), inspect manual connection counts, and rename, refresh, or remove subscriptions. |
| **Backup** | Save or restore a Windows DPAPI-protected `.xvpn` file containing your profile database, subscriptions, routing, custom configs, and preferences. |
| **About** | Author credit, running version, repository link, and upstream credits. |

#### Conservative Auto-Switch Policy

**Auto-switch** starts enabled each launch and checks latency through the active local proxy every 10 minutes by default using a small request to Google's connectivity check. A single slow scan or incomplete refresh will not interrupt a working session:

| Condition | Default Threshold |
| --- | --- |
| Current connection flagged poor | Failed or `≥ 350 ms` |
| Confirmation delay | Second poor check `30 s` later |
| Replacement candidate latency | `≤ 200 ms` (freshly tested) |
| Score improvement required | `≥ 20 points` higher |

Stricter limits in **Settings → Testing** still apply. Manual speed tests and full ranking refreshes use bandwidth (up to 12 downloads of about 6 MB each per run, plus retries).

---

## Quick Start

On Windows 10 or 11 (x64), clone the repository into a writable folder and run the launcher:

```powershell
git clone https://github.com/xenOIvan/XVPN.git
cd XVPN
.\Start-XVPN.cmd
```

You can also double-click **`Start-XVPN.cmd`**. First setup needs internet access to install missing dependencies and build the app. No separate v2rayN installation is required, and a fresh checkout contains **no servers, subscriptions, or personal settings**.

The launcher keeps the app and data under this checkout. See the [standalone setup guide](docs/standalone.md) for downloads, offline preparation, and troubleshooting. Keep `runtime\` private — never commit profiles, backups, logs, or subscription URLs.

### First Use

1. On first launch, open XVPN without `--autoconnect` and paste your trusted links while disconnected. **Exit v2rayN from its own tray menu** before connecting — XVPN will not terminate it.
2. For an initial test without elevation, leave **Tunnel Entire System** off and turn on **System Proxy** (apps that ignore Windows proxy settings can still connect directly). For **TUN**, click **Restart as Admin** and confirm the mode before connecting.
3. Choose an Xray server you trust (the default row stays highlighted even when disconnected) and press the blue **Connect** button. **Connected** means the local Xray listener passed its SOCKS check. Confirm a site opens and check its entry in **Traffic**.
4. **Update, test & sort** is optional for your first connection; it contacts configured providers, probes latency, and measures download speed on up to 12 working servers.
5. Use power to disconnect. Minimize (`−`) hides to the tray while keeping your session alive; close (`×`) or **Quit XVPN** in the tray disconnects and exits. If cleanup fails, use **Retry disconnect** and inspect Windows proxy settings before switching back to v2rayN.

### Offline Interactive Prototype

Open `xvpn-prototype.html` directly in Microsoft Edge to explore all modes, settings tabs, link parsing, and backup/restore with synthetic data and zero network access.

- Its JSON backups contain sample links in plain text and use a separate format from the Windows app's DPAPI-protected `.xvpn` files.
- Run `node tools/PrototypeSmoke.cjs` (with Edge and `playwright-core`) to exercise paste, live testing, auto-switch, backup, and restore end-to-end.

---

## Security, Privacy & Status Icons

- **No silent fallbacks or unverified TLS** — XVPN strips obsolete `allowInsecure` flags from generated Xray configs while preserving certificate pins and name checks. A refresh started while connected routes strictly through the local SOCKS proxy and fails closed if that route drops (when disconnected, downloads use a direct connection).
- **Hardened host & UI boundary** — `index.html` enforces a strict `default-src 'self'; connect-src 'none'` Content Security Policy. Generated Xray configurations are passed over `stdin` rather than written to disk, upstream DNS/converter defaults are scrubbed, and the built-in auto-updater is disabled.
- **Window layout & backups** — Default window size is `908 × 760` (resizable from any edge or corner; last restored position/size is remembered). `.xvpn` backups are protected with Windows DPAPI for your account on this PC; disconnect before restoring, review the counts, and restart to apply (if Home cannot open, the next launch rolls back automatically).
- **Local storage scope** — Keep `runtime\` private. Imported subscription URLs and credentials in SQLite and profile JSON are not DPAPI-encrypted. Recent traffic events live in memory (up to 300 traffic events, 300 core messages, and 50 errors). Always verify routing, DNS, and IPv6 behavior on each machine.

| Icon | Meaning |
| --- | --- |
| Teal shield | EXE and taskbar icon |
| Green check | Connected |
| Gray X | Disconnected / ready to connect |
| Amber dots | Connecting |
| Coral exclamation | Disconnect cleanup incomplete (retry required) |

Regenerate Windows icons with `pwsh -STA -File tools/New-XvpnIcons.ps1`.

---

## Verify Active Connection & Diagnostics

With v2rayN closed and XVPN connected, verify that traffic exits through XVPN's owned Xray child process:

```powershell
.\tools\Test-Xvpn.ps1
```

Pass `-ProxyOnly` when TUN is intentionally off, or `-Port 12345` for a custom local port. The script verifies the listener owner, checks the Windows route for TUN, and compares HTTPS responses and exit addresses through SOCKS, HTTP, and optionally TUN (it prints only the exit country and leaves Windows settings unchanged). DNS, IPv6, and per-app routing require separate checks.

### Reading `Update, test & sort` Results

The summary reports synced subscriptions first, then latency probes that received an HTTPS response. Skipped profiles stay in your list and open under **Details**:

- **Unencrypted VLESS** — Ask your provider for profiles with TLS or REALITY.
- **Old TLS setting removed** — XVPN removed `allowInsecure` while keeping certificate validation enabled; request an updated TLS profile if a server stops responding.
- **Requires sing-box / Unsupported configuration** — This build supports Xray; request an Xray-compatible profile.
- **Single-server validation failure** — Invalid servers are isolated and skipped so the remaining batch continues testing.

### Tracing a Failure & Startup Timing

Click **View error** on a red toast or open **Traffic → Errors** (newest first; **Pause** freezes, **Clear** clears in-memory history). Daily ServiceLib logs are written to `runtime\guiLogs\YYYY-MM-DD.txt` when enabled — search for `[XVPN]` and review logs before sharing.

Window creation and WebView2 initialize in parallel with profile loading. Each successful launch overwrites `runtime/guiLogs/xvpn-startup.txt` with cumulative milliseconds from WPF startup (`window`, `profiles`, `webview`, `home` — overlapping milestones, not additive).

### Developer Verification Commands

```powershell
dotnet build XVPN.sln -c Release
dotnet test XVPN.sln -c Release --no-build
node --check src/XVPN.App/wwwroot/app.js
dotnet run --project tools/HomeSmoke -c Release
dotnet run --project tools/HomeSmoke -c Release -- --startup
dotnet run --project tools/HomeSmoke -c Release -- --profiles
dotnet run --project tools/HomeSmoke -c Release -- --check-xray
dotnet publish src/XVPN.App/XVPN.App.csproj -c Release -o dist/XVPN-0.1.25
& .\dist\XVPN-0.1.25\XVPN.exe --verify-bootstrap | Out-String
```

- `--check-xray` validates generated test batches offline over `stdin` without opening tunnels.
- `--profiles` returns a nonzero exit code if any profile fails Xray config generation.
- `--check-subscriptions` (optional) tests enabled providers into a temporary copy only.
- `--verify-bootstrap` requires XVPN to be closed.

---

## License and Credits

XVPN is distributed under the [GNU General Public License, version 3](LICENSE). The `ServiceLib` and `ServiceLib.UdpTest` source trees are derived from [2dust/v2rayN](https://github.com/2dust/v2rayN). **Mohammad Kani** modified the client and libraries in 2026 for a Windows interface, local server rankings, connection handling, source management, and startup behavior. Original copyright notices remain with the source.

The launcher obtains [Xray-core](https://github.com/XTLS/Xray-core) and [Wintun](https://www.wintun.net/) separately; their license files are installed alongside the engine. XVPN is an independent project.
