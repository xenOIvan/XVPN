# XVPN Home for Windows

XVPN is a Windows x64 desktop client for Xray, built by **Mohammad Kani**. Start in **Auto** for one-click connections, or open **Simple** and **Advanced** to compare servers, edit subscriptions and inspect traffic. See **Settings → About** for project credits and the [GitHub repository](https://github.com/xenOIvan/XVPN).

## Quick start

On Windows 10 or 11, clone the repository into a writable folder and run the launcher.

~~~powershell
git clone https://github.com/xenOIvan/XVPN.git
cd XVPN
.\Start-XVPN.cmd
~~~

You can also double-click **Start-XVPN.cmd**. First setup needs internet access to install the missing dependencies and build the app. No separate v2rayN installation is required. A fresh checkout contains **no servers, subscriptions or personal settings**. Paste your own trusted link with **Ctrl+V**, or choose **Add**. Use **Tunnel Entire System** with administrator rights, or turn on **System Proxy** for applications that respect Windows proxy settings.

The launcher keeps the app and data under this checkout. See the [standalone setup guide](docs/standalone.md) for downloads, offline preparation and troubleshooting. Keep `runtime\` private. Never commit profiles, backups, logs or subscription URLs.

## Home in v0.1.25

**Quick** opens on every launch with a 60-second upload and download graph, the power button (blue when ready to connect, green when connected), Tunnel Entire System and System Proxy. Enabled network controls use a translucent light-green glass style. Under the connection status, compact country flags switch among up to three servers beside a minimal inline Auto-switch toggle and a reload button to force-refresh servers. Each flag uses the country in the server label; it does not measure the exit IP.

XVPN restores saved measurements from the local database and selects the highest-ranked eligible server immediately. If you quit while connected, XVPN tries the best saved server on the next launch. Disconnect before quitting to start offline. Minimizing to the tray leaves your session running. The first launch of a fresh checkout starts offline.

A clean quit or Windows sign-out saves a one-use flag for this Windows account. A crash, incomplete cleanup, backup restore, occupied proxy port, or missing eligible result prevents automatic resume. TUN still requires an administrator launch. The explicit `--autoconnect` option overrides a disconnected quit. If no saved server qualifies, choose a server or refresh. A selected untested server remains available on first use.

Saved results describe the last test. Older installations may have no test date. By default, Quick quietly runs one background subscription and speed refresh per launch while connected if results are undated or at least 24 hours old. This uses bandwidth. The same Auto-switch rules apply to the results. Turn it off under **Settings > Testing > Refresh saved rankings**. Use the reload icon beside Auto-switch or **Refresh** to update manually.

**Simple** shows delay and speed side by side. **Update, test & sort** ranks by score. A dash means no current speed measurement. **Advanced** includes search, protocol details, TUN, system proxy, subscription filters and the full log.

Results appear as each server responds. The best result can change during speed testing. XVPN saves completed batches and keeps completed results on cancellation. Older measurements marked **Previous** remain visible and cannot win automatic selection. Double-click a server to choose it while testing continues.

**Auto-switch** starts enabled each launch. While connected, XVPN checks latency through the active local proxy every 10 minutes by default, using a small request to Google’s connectivity check. A failed check or latency of 350 ms or more triggers a second check 30 seconds later. Two poor results trigger a full test. A completed scan can only switch after sustained poor results and only to a freshly tested server at 200 ms or less that scores at least 20 points higher. Stricter limits in **Settings → Testing** still apply. A single slow scan or an incomplete refresh cannot switch servers.

Click any of the compact server flags under the status in Quick to connect immediately (hover for server name and latency), use the reload icon to force-refresh servers, or turn off the inline Auto-switch toggle to keep manual control. Manual speed tests and full ranking refreshes use bandwidth, up to 12 downloads of about 6 MB each per run plus retries.

**Activity** opens on the right in Simple and Advanced. It groups the last 50 to 300 requests by destination, with separate VPN, bypass and blocked filters. Rates describe the VPN route. Transfer totals are aggregate VPN and bypass data reported by Xray since launch. Xray access lines do not include bytes per destination. Pause freezes this panel independently of the detailed log.

The default window is 908 × 760. The window remembers its last restored size and position. Choose **Settings > General > Restore default layout** to return to the default size. Drag any edge or corner to resize. Use the square button on Home or Settings to maximize or restore. Double-clicking an empty part of the top section does the same.

The footer shows the running version and download and upload rates. The tray and Home use a green check for connected, a gray X for disconnected, amber dots while connecting and a coral exclamation mark when disconnect needs a retry. The EXE and taskbar use the teal XVPN shield. Regenerate the Windows icons with `pwsh -STA -File tools/New-XvpnIcons.ps1`. **Settings > General** saves text size (100 to 150 percent) and spacing locally. The defaults are 115 percent and Comfortable.

- Click a server name once to select it in blue. The current server stays green. Double-click a name or press Enter on it to activate and connect.
- Press Delete to remove a selected profile locally. Ctrl+Z restores removals in reverse order during the current session. Switch or disconnect before removing the connected profile. Refreshing a subscription can bring back its profiles. Removing a row retains its custom configuration file and statistics for undo.
- Use the expand icon next to Pause to fill the window with the log. **Back** or Esc returns to the list. **Show full log** controls the level of detail independently.
- **Update All Subs** keeps the previous profiles for unavailable subscriptions. A refresh started while connected uses the local SOCKS proxy and stops if that route fails. When disconnected, subscription downloads use a direct connection. Favorites survive refreshes of uniquely matching, unchanged server configurations. A partial refresh shows an amber warning. Open **Details** to see the affected subscription and HTTP or network error. A persistent HTTP 404 requires a working provider link.

## Connections and settings

- Use **+ Add** beside **Update, test & sort**, or paste with **Ctrl+V** outside a text field. Use one subscription or connection link per line. Direct profiles go into the server list. XVPN immediately fetches new subscriptions. Only add providers you trust. Prefer HTTPS. A pasted subscription must supply standard share links or their Base64 encoding.
- **Sources** lets you rename, refresh or remove a subscription. If a download fails, verify the provider link and retry **Refresh** here. Disabled quick paste still permits pasting into the Add dialog.
- **General** controls appearance, the server list mode, the speed column, favorites, animation and log history. **Network** controls TUN, system proxy, the unencrypted profile filter and local port. Disconnect before changing ports.
- **Routing** controls the default profile and domain overrides. **Testing** controls the schedule, latency batch size, maximum delay for automatic selection, minimum improvement and scoring weights.
- **Backup** saves a protected `.xvpn` file with the profile database, subscriptions, routing, custom configurations and preferences. Keep it private. Windows protects it for this account on this computer. Disconnect before loading. Review the counts and confirm replacement. XVPN exits and applies the backup the next time it starts. If Home cannot open, the next start recovers the previous configuration. Logs and session activity are excluded.

## Prototype v0.1.25

Open `xvpn-prototype.html` in Edge. The settings tabs cover appearance, network, routing, tests, subscriptions and backups. The offline prototype uses synthetic data and a separate JSON format. Its files cannot be loaded by the Windows application. The prototype runs locally and is separate from the desktop app.

- Press Ctrl+V outside a text field to add a subscription URL or one or more connection links. You can also use **Settings > Sources**. A subscription generates sample servers locally. The prototype never contacts the provider.
- **Settings > Backup** saves and restores the entire prototype setup, including profile links, test results, routing overrides and preferences. Restore validates the file, previews the replacement and leaves the demo disconnected. Running jobs, logs and traffic history are excluded.
- **Treat the JSON file as a secret.** It contains the original links in plain text. Use sample links in the prototype. Reloading the page clears imported profiles unless you restore a backup.

Run `node tools/PrototypeSmoke.cjs` with Edge and `playwright-core` available to Node to verify paste, automatic testing, backup and restore using synthetic links.

## Reading Update All Subs results

The first count covers subscription downloads. The second covers latency probes that received an HTTPS response. Skipped profiles stay in the list and are excluded from the tested count. Select **Details** for server names, subscriptions and next steps, or **View errors** for a failed download.

- For **Unencrypted VLESS**, ask the provider for profiles with TLS or REALITY.
- For **Old TLS setting removed**, XVPN omits the obsolete allowInsecure flag from generated Xray configurations. It preserves certificate pins and name checks. If a server does not respond, request an updated TLS profile. The original subscription files stay unchanged.
- For **Requires sing-box** or **Unsupported configuration**, request an Xray-compatible profile.
- If one server fails Xray configuration validation, XVPN skips it and continues with the remaining servers. If none respond, check connectivity and retry before changing providers.

## Verify the active connection

With v2rayN closed and XVPN connected, run the following from the project directory in PowerShell.

~~~powershell
.\tools\Test-Xvpn.ps1
~~~

Use **-ProxyOnly** if TUN is intentionally off. For another local port, add **-Port 12345**. The check verifies the listener belongs to XVPN's Xray child process, checks the Windows route for the TUN test, then compares HTTPS responses and exit addresses through SOCKS, HTTP and optionally TUN. It contacts Cloudflare, prints only the exit country and leaves Windows settings alone. A rotating provider can give different exits. A pass applies to that destination. DNS, IPv6 and per-app routing need separate checks.

## Tracing a failure

Use **View error** on a red toast or open **Traffic → Errors**. The newest entries are first. Select an entry to collapse or expand the text. **Pause** freezes the display. **Clear** removes traffic, diagnostics and error history from this session.

Enable **Traffic > Show full log** to see selectable, wrapped Xray access lines, core warnings and any info/debug messages the engine emits, plus application errors. Choose **All** for the complete buffer. Pause to copy a line. Switch it off for per-host routing actions. It uses the current engine verbosity and keeps the existing internal traffic filters. URLs and common credentials are masked and individual lines are capped at 2,048 characters. Treat hosts and network addresses as private.

The app retains up to 300 traffic events, 300 core messages and 50 errors in separate memory buffers. Daily ServiceLib logs live in `runtime\guiLogs\YYYY-MM-DD.txt` when file logging is enabled. Search for `[XVPN]` to find the operation and exception type. The files may contain sensitive details from ServiceLib. Review them before sharing. Clearing the panel leaves these files intact.

## First use

1. On first use, open XVPN without `--autoconnect` to add servers while disconnected. **Exit v2rayN from its own tray menu** before connecting. XVPN will not terminate it.
2. For a first test without elevation, leave Tunnel Entire System off and enable System Proxy. Windows apps that ignore the system proxy can still connect directly. For TUN, use **Restart as Admin** and confirm the mode before connecting.
3. Pick an Xray server you trust. The default row stays highlighted even when disconnected. Press power. Connected means the local Xray listener passed its SOCKS check. Confirm a site you use opens and check its entry in Traffic.
4. **Update All Subs** contacts configured providers, tests latency and measures download speed on up to 12 working servers. It consumes bandwidth. It is optional for the first connection.
5. Use power to disconnect. The minus button hides the window in the tray. The X button and **Quit XVPN** in the tray disconnect and exit. If cleanup fails, use **Retry disconnect** and check Windows proxy settings before switching back to v2rayN.

## Scope and privacy

- This build supports Xray. Profiles requiring sing-box are skipped. Settings includes subscription management and domain overrides. Advanced routing rule editing is still limited.
- Keep `runtime\` private. Imported subscription URLs and credentials may be readable in the SQLite database and profile JSON. The database is not protected by DPAPI. Windows Xray launches receive generated JSON over standard input. Home keeps recent traffic events in memory.
- The Windows smoke checks exercise a local Xray peer. Test your own routing, DNS and IPv6 behavior on each computer.

## Startup timing

The main window and WebView2 start while the configuration and server list load. Each successful start replaces `runtime/guiLogs/xvpn-startup.txt`. Its four times are cumulative milliseconds from WPF startup. They record when the window was shown, profiles became available to the window, WebView2 initialized and the Home page rendered. They overlap. Do not add them together. Time spent launching the process before WPF starts is excluded.

## Repeat the checks

Run these from the project directory in PowerShell. The Home test uses a temporary synthetic profile, the installed Xray binary, a loopback SOCKS stub and an off-screen WebView2 window. The offline profile check uses a temporary copy of your local data and reports counts without printing profile details. The optional **--check-subscriptions** mode of HomeSmoke contacts enabled providers using the normal download path and imports into a temporary copy only.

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

The **--check-xray** option asks the installed Xray to validate the generated test batches offline over stdin. It reports aggregate counts without opening tunnels or checking server reachability. The **--profiles** check returns a nonzero exit code if any profile cannot generate an Xray configuration. Bootstrap verification requires the XVPN app to be closed.

## License and credits

XVPN is distributed under the [GNU General Public License, version 3](LICENSE). The ServiceLib and ServiceLib.UdpTest source trees are derived from [2dust/v2rayN](https://github.com/2dust/v2rayN). Mohammad Kani modified the client and libraries in 2026 for a Windows interface, local server rankings, connection handling, source management and startup behavior. Original copyright notices remain with the source.

The launcher obtains [Xray-core](https://github.com/XTLS/Xray-core) and [Wintun](https://www.wintun.net/) separately. Their license files are installed alongside the engine. XVPN is an independent project.
