(() => {
  const handlers = new Set();
  if (!window.xvpnMac) window.xvpnLinux = { systemProxy: __GNOME__ };
  window.chrome = { webview: {
    postMessage(data) { window.webkit.messageHandlers.xvpn.postMessage(JSON.stringify(data)); },
    addEventListener(type, handler) { if (type === "message") handlers.add(handler); }
  }};
  window.xvpnReceive = data => handlers.forEach(handler => handler({data}));
})();
