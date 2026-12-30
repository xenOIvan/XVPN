import AppKit
import WebKit

final class Desktop: NSObject, NSApplicationDelegate, NSWindowDelegate, WKNavigationDelegate, WKScriptMessageHandler {
    private let resources = Bundle.main.resourceURL!
    private lazy var page = resources.appendingPathComponent("host/wwwroot/index.html")
    private let host = Process()
    private let input = Pipe()
    private let output = Pipe()
    private let writer = DispatchQueue(label: "xvpn.commands")
    private let smoke = CommandLine.arguments.contains("--ui-smoke")
    private var scratch: URL?
    private var closing = false
    private var passed = false
    private var window: NSWindow!
    private var view: WKWebView!

    func applicationDidFinishLaunching(_ notification: Notification) {
        do {
            let configuration = WKWebViewConfiguration()
            configuration.websiteDataStore = .nonPersistent()
            let bridge = try String(contentsOf: resources.appendingPathComponent("bridge.js"), encoding: .utf8)
            configuration.userContentController.add(self, name: "xvpn")
            configuration.userContentController.addUserScript(WKUserScript(
                source: "window.xvpnMac = true;\n" + bridge.replacingOccurrences(of: "__GNOME__", with: "false"),
                injectionTime: .atDocumentStart, forMainFrameOnly: true))
            view = WKWebView(frame: .zero, configuration: configuration)
            view.navigationDelegate = self
            view.allowsBackForwardNavigationGestures = false

            window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 900, height: 740),
                styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
            window.title = "XVPN"
            window.delegate = self
            window.contentMinSize = NSSize(width: 380, height: 540)
            window.contentView = view
            window.center()
            if !smoke { window.setFrameAutosaveName("XVPN") }
            installMenu()

            let folder = resources.appendingPathComponent("host")
            host.executableURL = folder.appendingPathComponent("xvpn-host")
            host.currentDirectoryURL = folder
            host.standardInput = input
            host.standardOutput = output
            if smoke {
                let temp = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
                try FileManager.default.createDirectory(at: temp, withIntermediateDirectories: false)
                scratch = temp
                host.arguments = ["--smoke-home", temp.path]
            }
            host.terminationHandler = { child in
                DispatchQueue.main.async { self.finished(child.terminationStatus) }
            }
            try host.run()
            let reader = output.fileHandleForReading
            DispatchQueue.global(qos: .userInitiated).async { self.receive(reader) }
            view.loadFileURL(page, allowingReadAccessTo: page.deletingLastPathComponent())
            window.makeKeyAndOrderFront(nil)
            NSApp.activate(ignoringOtherApps: true)
        } catch {
            fail("Could not start XVPN. Check that the app bundle is complete.")
        }
    }

    private func installMenu() {
        let main = NSMenu()
        func menu(_ title: String) -> NSMenu {
            let result = NSMenu(title: title)
            main.addItem(withTitle: title, action: nil, keyEquivalent: "").submenu = result
            return result
        }
        let app = menu("XVPN")
        app.addItem(withTitle: "Hide XVPN", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        app.addItem(withTitle: "Quit XVPN", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        let edit = menu("Edit")
        for (label, action, key) in [("Cut","cut:","x"), ("Copy","copy:","c"),
                                     ("Paste","paste:","v"), ("Select All","selectAll:","a")] {
            edit.addItem(withTitle: label, action: NSSelectorFromString(action), keyEquivalent: key)
        }
        let windows = menu("Window")
        windows.addItem(withTitle: "Minimize", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        windows.addItem(withTitle: "Close", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        NSApp.windowsMenu = windows
        NSApp.mainMenu = main
    }

    func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction,
                 decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        let url = action.request.url
        if action.navigationType == .linkActivated, let link = url,
           link.absoluteString == "https://github.com/xenOIvan/XVPN" {
            NSWorkspace.shared.open(link)
        }
        decisionHandler(url?.absoluteString == page.absoluteString && action.targetFrame?.isMainFrame == true ? .allow : .cancel)
    }

    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) { NSApp.terminate(nil) }

    func userContentController(_ controller: WKUserContentController, didReceive message: WKScriptMessage) {
        guard !closing, message.frameInfo.isMainFrame, message.frameInfo.request.url?.absoluteString == page.absoluteString,
              let text = message.body as? String, text.utf8.count <= 2 * 1024 * 1024, !text.contains("\n"), !text.contains("\r"),
              let command = try? JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any],
              let name = command["cmd"] as? String else { return }
        if name == "homePainted" && smoke {
            view.evaluateJavaScript("""
                Boolean(document.querySelector('#appVersion')?.textContent &&
                        document.querySelector('#linuxEndpoint') && document.querySelector('#proxySwitch') &&
                        !document.querySelector('#tunSwitch'))
                """) { value, _ in
                    self.passed = value as? Bool == true
                    NSApp.terminate(nil)
                }
        } else if name == "resetWindow" {
            window.setContentSize(NSSize(width: 900, height: 740))
            window.center()
        } else if name == "toggleMaximize" {
            window.performZoom(nil)
        } else if name == "hideToTray" {
            window.performMiniaturize(nil)
        } else if name == "quit" {
            NSApp.terminate(nil)
        } else {
            send(text)
        }
    }

    private func send(_ text: String) {
        let handle = input.fileHandleForWriting
        writer.async { try? handle.write(contentsOf: Data((text + "\n").utf8)) }
    }

    private nonisolated func receive(_ reader: FileHandle) {
        var buffer = Data()
        while true {
            let chunk = reader.availableData
            if chunk.isEmpty { return }
            buffer.append(chunk)
            while let newline = buffer.firstIndex(of: 10) {
                let line = buffer[..<newline]
                buffer.removeSubrange(...newline)
                guard let message = String(data: line, encoding: .utf8) else { continue }
                DispatchQueue.main.async {
                    if self.closing { return }
                    self.view.callAsyncJavaScript("window.xvpnReceive(message)", arguments: ["message": message],
                        in: nil, in: .page, completionHandler: nil)
                }
            }
        }
    }

    func windowShouldClose(_ sender: NSWindow) -> Bool {
        NSApp.terminate(nil)
        return false
    }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        guard host.isRunning else { return .terminateNow }
        if !closing {
            closing = true
            send(#"{"cmd":"quit"}"#)
        }
        return .terminateLater
    }

    private func finished(_ status: Int32) {
        if let temp = scratch { try? FileManager.default.removeItem(at: temp) }
        if smoke { exit(closing && passed && status == 0 ? 0 : 1) }
        if !closing || status != 0 {
            fail("XVPN stopped. Check for another instance and check your SOCKS proxy in System Settings.")
        }
        NSApp.reply(toApplicationShouldTerminate: true)
    }

    private func fail(_ text: String) -> Never {
        if smoke { exit(1) }
        let alert = NSAlert()
        alert.messageText = text
        alert.runModal()
        exit(1)
    }
}

umask(0o077)
signal(SIGPIPE, SIG_IGN)
let app = NSApplication.shared
let desktop = Desktop()
app.delegate = desktop
app.setActivationPolicy(.regular)
app.run()
