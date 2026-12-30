"""GTK desktop window. The engine is reachable only over inherited pipes."""
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import threading

try:
    import gi
    gi.require_version("Gtk", "3.0")
    gi.require_version("WebKit2", "4.1")
    from gi.repository import GLib, Gtk, WebKit2
except (ValueError, ImportError):
    sys.exit("Install python3-gi, gir1.2-gtk-3.0 and gir1.2-webkit2-4.1 to start XVPN.")

ROOT = Path(__file__).resolve().parent
HOME = (ROOT / "wwwroot/index.html").as_uri()
PROJECT = "https://github.com/xenOIvan/XVPN"


class Desktop:
    def __init__(self):
        self.closing = False
        self.window = Gtk.Window(title="XVPN")
        self.window.set_default_size(908, 760)
        self.window.set_size_request(380, 560)
        self.window.set_icon_name("network-vpn")
        self.window.connect("delete-event", self.close)
        manager = WebKit2.UserContentManager()
        manager.connect("script-message-received::xvpn", self.receive)
        manager.register_script_message_handler("xvpn")
        gnome = ("GNOME" in os.getenv("XDG_CURRENT_DESKTOP", "").upper().split(":")
                 and bool(os.getenv("DBUS_SESSION_BUS_ADDRESS"))
                 and os.access("/usr/bin/gsettings", os.X_OK))
        script = (ROOT / "bridge.js").read_text().replace("__GNOME__", json.dumps(gnome))
        manager.add_script(WebKit2.UserScript.new(script, WebKit2.UserContentInjectedFrames.TOP_FRAME,
                                                  WebKit2.UserScriptInjectionTime.START, None, None))
        self.view = WebKit2.WebView(user_content_manager=manager, is_ephemeral=True)
        self.view.get_settings().set_enable_developer_extras(False)
        self.view.connect("decide-policy", self.policy)
        self.view.connect("permission-request", self.deny_permission)
        self.view.connect("context-menu", lambda *_: True)
        self.view.connect("web-process-terminated", self.close)
        self.window.add(self.view)
        self.host = subprocess.Popen([str(ROOT / "xvpn-host")], cwd=ROOT, stdin=subprocess.PIPE,
                                     stdout=subprocess.PIPE, text=True, encoding="utf-8", bufsize=1)
        threading.Thread(target=self.read_host, daemon=True).start()
        for sig in (signal.SIGINT, signal.SIGTERM):
            GLib.unix_signal_add(GLib.PRIORITY_DEFAULT, sig, self.close)
        self.window.show_all()
        self.view.load_uri(HOME)

    @staticmethod
    def deny_permission(view, request):
        request.deny()
        return True

    def policy(self, view, decision, kind):
        if kind not in (WebKit2.PolicyDecisionType.NAVIGATION_ACTION,
                        WebKit2.PolicyDecisionType.NEW_WINDOW_ACTION):
            return False
        action = decision.get_navigation_action()
        uri = action.get_request().get_uri()
        if kind == WebKit2.PolicyDecisionType.NAVIGATION_ACTION and uri == HOME:
            return False
        decision.ignore()
        if uri == PROJECT and action.is_user_gesture():
            Gtk.show_uri_on_window(self.window, uri, Gtk.get_current_event_time())
        return True

    def receive(self, manager, result):
        if self.closing or self.view.get_uri() != HOME:
            return
        raw = result.get_js_value().to_string()
        if len(raw) > 2 * 1024 * 1024:
            return
        message = json.loads(raw)
        if not isinstance(message, dict):
            return
        command = message.get("cmd")
        if command == "quit":
            self.close()
        elif command == "resetWindow":
            self.window.unmaximize()
            self.window.resize(908, 760)
        elif command == "hideToTray":
            self.window.iconify()
        elif command == "toggleMaximize":
            if self.window.is_maximized():
                self.window.unmaximize()
            else:
                self.window.maximize()
        elif command != "dragWindow":
            try:
                self.host.stdin.write(json.dumps(message, ensure_ascii=False) + "\n")
            except BrokenPipeError:
                pass

    def read_host(self):
        for line in self.host.stdout:
            try:
                data = json.loads(line)
            except ValueError:
                continue
            GLib.idle_add(self.deliver, json.dumps(data, ensure_ascii=True))
        GLib.idle_add(self.finished, self.host.wait())

    def deliver(self, payload):
        if self.closing or self.view.get_uri() != HOME:
            return
        code = "window.xvpnReceive(" + payload + ")"
        if hasattr(self.view, "evaluate_javascript"):
            self.view.evaluate_javascript(code, -1, None, None, None, None, None)
        else:
            self.view.run_javascript(code, None, None, None)

    def close(self, *_):
        if not self.closing:
            self.closing = True
            self.window.set_sensitive(False)
            try:
                self.host.stdin.write('{"cmd":"quit"}\n')
                self.host.stdin.close()
            except BrokenPipeError:
                pass
        return True

    def finished(self, status):
        if status or not self.closing:
            dialog = Gtk.MessageDialog(transient_for=self.window, modal=True,
                                       message_type=Gtk.MessageType.ERROR, buttons=Gtk.ButtonsType.CLOSE,
                                       text="XVPN stopped unexpectedly.")
            dialog.format_secondary_text("Check for another XVPN instance and verify the installation. "
                                         "If the GNOME proxy is still enabled, turn it off in Network settings.")
            dialog.run()
            dialog.destroy()
        self.window.destroy()
        Gtk.main_quit()


if __name__ == "__main__":
    app = Desktop()
    Gtk.main()
