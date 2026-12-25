# Start XVPN from a Windows checkout

1. Clone the repository into a writable directory on a Windows 10 or 11 x64 PC.
2. Double-click `Start-XVPN.cmd`. The first run downloads missing dependencies, builds XVPN, and opens it. Internet access is needed for setup. Use a standard Windows account unless you need to enable the system tunnel.
3. Paste your own trusted subscription or server link with **Ctrl+V**. A fresh checkout contains no connections. XVPN does not search for or import another client's profiles.

The launcher reuses the built application on subsequent runs and rebuilds when the version changes. After editing code or pulling changes with the same version, quit XVPN and run `.\Start-XVPN.cmd -Rebuild`. To prepare and check the build without installing WebView2 or opening a window, run `.\Start-XVPN.cmd -NoLaunch`.

## What setup installs

- **Engine**. The official [Xray-core v26.12.22 Windows x64 archive](https://github.com/XTLS/Xray-core/releases/tag/v26.12.22) supplies Xray, Wintun, geoip.dat, geosite.dat and the license files. Setup checks the archive's SHA-256 before extracting only the required files. It leaves existing files under `runtime\bin` unchanged.
- **Build tools**. Setup uses the system .NET 10 SDK and Windows Desktop runtime when present. Otherwise it checks the SHA-512 of the [Microsoft .NET 10.0.405 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) and extracts it under `runtime\setup` for this checkout. This requires about 300 MB of downloads plus disk space for extraction and NuGet packages. The build restores packages from nuget.org.
- **Interface**. When [Microsoft Edge WebView2](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution) is missing, the launcher downloads the Evergreen bootstrapper, checks its Microsoft signature, and runs its installer. On managed machines, ask IT to provide WebView2 if installation is restricted.

## Keep the checkout private

The executable lives in `dist\XVPN`. Keep it with the checkout so it can find its engine and, if needed, the private SDK. Use a separate clone on each PC. Keep `runtime\`, `dist\`, backups and logs out of Git and shared folders. The runtime can contain sensitive connection details. A backup protected by your original Windows account cannot be opened on a different PC.

## Troubleshooting

If a download fails, verify access to GitHub Releases, Microsoft and nuget.org, then rerun the launcher. If a cached archive fails verification, delete only the archive named in the error and retry. Never bypass verification. Setup also accepts the original pinned archives in `runtime\setup` under the exact filenames `Xray-windows-64.zip` and `dotnet-sdk-10.0.405-win-x64.zip`. These use the same checksum checks as downloaded archives.
