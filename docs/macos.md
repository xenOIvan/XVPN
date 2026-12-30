# XVPN for macOS

The preview targets macOS 14 or newer. Choose **arm64** for Apple Silicon or **x64** for an Intel Mac. You can check the chip in Apple menu → About This Mac.

## Install the ready-to-run app

1. [Download the ZIP for your Mac](../README.md#downloads) and verify the SHA-256 checksum. The standard ZIP includes the compiled app, Xray and .NET. You only need developer tools if building from source or a kit.
2. Double-click the ZIP in Finder, then move **XVPN.app** to Applications. Quit an older copy before replacing it.
3. Open **XVPN**. The app is ad hoc signed and has no Apple Developer ID or notarization. macOS may block it. Check your organization's policy before opening downloaded software.

The preview was tested on macOS 15.8.3 on Apple Silicon and Intel with a local SOCKS5 peer and temporary profiles. The automatic proxy tests used simulated network settings. Check your own network service after turning System Proxy on or off.

## From an offline kit

1. Install Apple's Command Line Tools once with `xcode-select --install` if needed. They supply Swift and Python 3.
2. Extract the matching `-kit.zip` on the Mac. Open **Build XVPN.command** from the extracted folder. If the executable flag was lost during transfer, open Terminal in that folder and run `bash "Build XVPN.command"`.
3. The script builds and locally signs the window, verifies the bundle, tests the bundled engine against a loopback peer and opens a window with an isolated test profile. Once the checks pass, it launches **XVPN.app**. Move the app into Applications.

The kit contains the .NET runtime, Xray, data files and interface. Building from the kit requires no subscription, .NET SDK or network download after the Apple tools are installed. This is a local ad hoc build without Apple Developer ID signing or notarization. macOS may block downloaded code. Verify the package origin and checksum before opening it.

## Connect

Press **⌘V** to import a link or use Add. Select a profile and connect. The **Local SOCKS5** card shows the loopback address and port for applications that support a proxy. Enable proxy DNS in those applications if available.

**System Proxy** is optional and requires permission to change macOS network settings. It applies SOCKS to the primary IPv4 network service. Existing active web, secure web, SOCKS, automatic discovery or PAC settings and saved third-party SOCKS servers prevent activation. Disconnect before switching networks. Disconnecting turns off the matching SOCKS setting and leaves the inactive loopback address saved. If the app is forcibly terminated, check System Settings → Network → your service → Details → Proxies and turn off the XVPN SOCKS setting if it remains enabled.

Apps that ignore proxies can connect directly. This version has no full-system tunnel, kill switch or Windows backup support. Profiles, display options and cached results stay in `~/Library/Application Support/xvpn`. Quit with **⌘Q** for a clean disconnect and session restore on next launch.

## From source

With Python 3, the .NET 10 SDK and Apple's Command Line Tools, run `python3 tools/build-macos.py` on a Mac in a graphical session. The script downloads the pinned engine, checks its SHA-256 and builds a tested app archive in `dist/`. From another operating system, add `--kit-only --arch arm64` or `--kit-only --arch x64` to prepare an offline kit instead.
