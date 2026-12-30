"""Offline desktop integration test with temporary profiles and a loopback SOCKS peer."""
import json
import os
from pathlib import Path
import queue
import socket
import subprocess
import sys
import tempfile
import threading
import time

package = Path(sys.argv[1]).resolve()

def peer(listener):
    conn, _ = listener.accept()
    with conn:
        conn.settimeout(8)
        assert conn.recv(2) == b"\x05\x01"
        assert conn.recv(1) == b"\0"
        conn.sendall(b"\x05\0")
        assert conn.recv(4) == b"\x05\x01\0\x01"
        assert conn.recv(6) == bytes([192, 0, 2, 1, 0, 80])
        conn.sendall(b"\x05\0\0\x01" + bytes(6))
        conn.sendall(conn.recv(64))

def launch(home, allow_errors=False):
    args = ["--smoke-home", home] if sys.platform == "darwin" else []
    proc = subprocess.Popen([package / "xvpn-host", *args], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                            text=True, env=dict(os.environ, XDG_DATA_HOME=home, XDG_CURRENT_DESKTOP=""))
    events = queue.Queue()
    def read():
        for line in proc.stdout:
            events.put(json.loads(line))
        events.put(None)
    threading.Thread(target=read, daemon=True).start()

    def send(cmd, **params):
        print(json.dumps(dict(cmd=cmd, **params)), file=proc.stdin, flush=True)

    def wait(predicate):
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline:
            event = events.get(timeout=15)
            assert event, "Host exited"
            if event["type"] == "toast":
                print(event["message"], flush=True)
                assert allow_errors or event["level"] != "error"
            if event["type"] == "snapshot" and predicate(event["data"]):
                return event["data"]
        raise AssertionError("Missing snapshot")
    return proc, send, wait

if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as home, socket.socket() as upstream:
        upstream.bind(("127.0.0.1", 0))
        upstream.listen()
        threading.Thread(target=peer, args=(upstream,), daemon=True).start()
        proc, send, wait = launch(home)
        try:
            send("ready")
            assert not wait(lambda s: True)["servers"]
            with socket.socket() as free:
                free.bind(("127.0.0.1", 0))
                port = free.getsockname()[1]
            send("setLocalPort", port=port)
            wait(lambda s: s["localPort"] == port)
            send("importLinks", text="socks://" + "127.0.0.1:" + str(upstream.getsockname()[1]) + "#Linux")
            server = wait(lambda s: s["servers"])["servers"][0]
            print("Profile imported", flush=True)
            send("selectServer", indexId=server["indexId"])
            wait(lambda s: s["connected"])
            print("Xray started", flush=True)
            with socket.create_connection(("127.0.0.1", port), timeout=6) as stream:
                stream.sendall(b"\x05\x01\0")
                assert stream.recv(2) == b"\x05\0"
                stream.sendall(b"\x05\x01\0\x01" + bytes([192, 0, 2, 1, 0, 80]))
                assert stream.recv(10)[:2] == b"\x05\0"
                stream.sendall(b"hello")
                assert stream.recv(5) == b"hello"
            print("SOCKS relay passed", flush=True)
            send("disconnect")
            wait(lambda s: not s["connected"] and not s["connecting"])
        finally:
            if proc.poll() is None:
                send("quit")
            assert proc.wait(timeout=15) == 0
        assert not list(Path(home).rglob("config.json"))
        with socket.socket() as closed:
            assert closed.connect_ex(("127.0.0.1", port)) != 0
        proc, send, wait = launch(home)
        try:
            send("ready")
            saved = wait(lambda s: s["servers"])
            assert saved["localPort"] == port and not saved["connected"]
            print("Clean shutdown and saved profile passed")
        finally:
            send("quit")
            assert proc.wait(timeout=15) == 0
