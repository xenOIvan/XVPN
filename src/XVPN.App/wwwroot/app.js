(function () {
  "use strict";

  const linux = window.xvpnLinux;
  const mac = Boolean(window.xvpnMac);
  const android = Boolean(window.xvpnAndroid);
  const unix = linux || mac;
  const shortcut = mac ? "⌘" : "Ctrl+";
  const systemProxy = !android && (!linux || linux.systemProxy);
  if (android) document.documentElement.classList.add("android");
  const MAX_ERRORS = 50;
  const KNOWN_FLAGS = new Set([
    "DE", "NL", "CH", "SE", "FI", "AT", "FR", "TR",
    "US", "GB", "CA", "SG", "JP", "IR", "RU", "HK", "IT", "ES", "PL", "RO", "AE"
  ]);

  const ICON_POWER = "M12 2v10 M6.2 5.5a9 9 0 1 0 11.6 0";
  const ICON_MINUS = "M5 12h14";
  const ICON_GEAR = "M12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6z M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 1 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06a1.65 1.65 0 0 0 .33-1.82 1.65 1.65 0 0 0-1.51-1H3a2 2 0 1 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06a1.65 1.65 0 0 0 1.82.33H9a1.65 1.65 0 0 0 1-1.51V3a2 2 0 1 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06a1.65 1.65 0 0 0-.33 1.82V9c.26.6.85 1 1.51 1H21a2 2 0 1 1 0 4h-.09c-.66 0-1.25.4-1.51 1z";
  const ICON_BACK = "M15 5l-7 7 7 7";

  const state = {
    view: "home",
    lastTestUnixMs: 0, bestIndexId: "", autoBestEnabled: true,
    connected: false,
    connecting: false,
    activeIndexId: "",
    sessionSeconds: 0,
    dlMBps: 0,
    ulMBps: 0,
    localPort: 10808,
    tunEnabled: false,
    sysProxyEnabled: false,
    isAdmin: false,
    legacyDetected: false,
    needsAdminPrompt: false,
    hideNoTls: false,
    activeRoutingId: "",
    lastReport: "",
    reportOpen: false,
    blockedEgressCount: 0,
    jobActive: false,
    testedIds: null,
    jobLabel: "",
    jobPercent: 0,
    subscriptions: [],
    routingProfiles: [],
    servers: [],
    serverMap: new Map(),
    overrides: Object.create(null),
    traffic: [],
    notices: [],

    /* Local UI state */
    srvQuery: "",
    srvGroup: "",
    onlyWorking: false,
    sortBy: "score",
    maximized: false,
    version: "",
    selectedId: "",
    logWindow: false,
    fontSize: "115",
    spacing: "comfortable",
    fullLog: false,
    logPaused: false,
    logFilter: -1,
    openLogIds: Object.create(null),
    toast: "",
    toastLevel: "ok",
    toastLogId: "",
    toastTimer: null,
    subSelectSig: "",
    nextTest: 0, proxyKiB: 0, directKiB: 0,
    mobile: { meteredLatencyOnly: true, bypassCount: 0, batteryUnrestricted: false, isMetered: false },
    metricRafId: 0
  };

  function post(msg) {
    if (window.chrome && window.chrome.webview && typeof window.chrome.webview.postMessage === "function") {
      window.chrome.webview.postMessage(msg);
    }
  }

  // Activity — the chart tracks rates independently of the bounded request log.
  const byId = id => document.getElementById(id);
  const frame = byId("stage");
  const prefs = {
    read(key) { try { return localStorage.getItem("xvpn." + key); } catch { return null; } },
    write(key,value) { try { localStorage.setItem("xvpn." + key, value); } catch {} }
  };
  let godMode = true;
  let simple = prefs.read("mode") !== "advanced";
  let activityOpen = window.innerWidth >= 668 && prefs.read("activity") !== "false";
  let routeFilter = -1, frozen = null;
  const historyRates = [];

  function syncPanes() {
    const home = state.view === "home" && !state.logWindow;
    const showPanel = home && !godMode && activityOpen;
    frame.classList.toggle("with-activity", showPanel);
    byId("app").classList.toggle("god", home && godMode);
    const actions = document.querySelector(".hero-actions");
    const bar = document.querySelector(home && godMode ? ".view-bar" : "#heroBar");
    if (actions && bar && actions.parentElement !== bar) bar.append(actions);
    const controls = byId("windowActions");
    const corner = document.querySelector(showPanel ? ".activity-title" : ".hero-actions");
    if (controls && corner && controls.parentElement !== corner) corner.append(controls);
    byId("app").classList.toggle("simple", home && !godMode && simple);
    const panelToggle = byId("panelToggle");
    if (panelToggle) {
      panelToggle.setAttribute("aria-expanded", String(activityOpen));
      panelToggle.title = activityOpen ? "Hide activity" : "Show activity on the right";
    }
    for (const b of document.querySelectorAll("[data-mode]"))
      b.setAttribute("aria-pressed", String(b.dataset.mode === (godMode ? "god" : simple ? "simple" : "advanced")));
    syncOverlay();
  }

  function syncOverlay() {
    const overlay = frame.classList.contains("with-activity") && frame.clientWidth <= 655;
    const client = byId("client");
    if (client.inert !== overlay) {
      client.inert = overlay;
      if (overlay) byId("hideActivity").focus();
    }
  }

  function toggleActivity() {
    activityOpen = !activityOpen;
    prefs.write("activity", activityOpen); saveDisplay();
    post({cmd:"setActivityPanel",enabled:activityOpen});
    syncPanes();
    if (activityOpen) {
      renderMonitor();
      byId("hideActivity").focus({preventScroll:true});
    } else byId("panelToggle")?.focus({preventScroll:true});
  }

  function sampleRate() {
    historyRates.push(state.connected ? [state.dlMBps, state.ulMBps] : [0,0]);
    if (historyRates.length > 61) historyRates.shift();
    if (godMode) {
      drawDailyChart();
      if (state.connected) refreshStaleRanking();
      else updateDailySummary();
    }
    else if (!frozen && activityOpen) drawChart();
  }

  function drawChart() {
    const totals = frozen || state;
    byId("usageNote").textContent = "Since launch · VPN " + formatBytes(totals.proxyKiB * 1024) +
      " · Bypass " + formatBytes(totals.directKiB * 1024);
    const points = frozen?.rates || historyRates;
    const current = points.at(-1) || [0,0];
    const start = 61 - points.length;
    const peak = Math.max(1, ...points.flat());
    for (const [i,name] of ["Down","Up"].entries()) {
      byId("rate"+name).innerHTML = current[i].toFixed(1) + ' <small>MB/s</small>';
      const path = points.map((p,j) => (j ? "L" : "M") + ((j+start)*250/60).toFixed(1) + " " + (82-p[i]*78/peak).toFixed(1)).join("");
      byId("line"+name).setAttribute("d",path);
      if (!i) byId("area").setAttribute("d",path ? path+"L250 84H"+(start*250/60)+"Z" : "");
    }
    const label = byId("liveLabel");
    label.classList.toggle("running", !frozen && state.connected);
    label.textContent = frozen ? "Paused" : state.connected ? "Live" : "Idle";
    byId("chartEnd").textContent = frozen ? frozen.time : "Now";
  }

  function formatBytes(n) {
    return n >= 1e9 ? (n/1e9).toFixed(2)+" GB" : n >= 1e6 ? (n/1e6).toFixed(1)+" MB" :
      n >= 1000 ? Math.round(n/1000)+" KB" : n+" B";
  }

  function renderMonitor() {
    byId("historyLimit").textContent = "Last " + options.activityLimit + " requests";
    drawChart();
    const routes = ["VPN","Bypass","Blocked"];
    const counts = [0,0,0], groups = new Map();
    for (const ev of frozen?.events || state.traffic) {
      const {cat} = classifyCategory(ev);
      if (cat < 0 || cat > 2) continue;
      counts[cat]++;
      if (routeFilter !== -1 && cat !== routeFilter) continue;
      const host = normalizeHost(ev.host) || ev.host;
      if (!groups.has(host)) groups.set(host,{host, routes:[0,0,0], count:0, time:ev.time});
      const g = groups.get(host);
      g.routes[cat]++;
      g.count++;
    }
    const total = counts.reduce((a,b)=>a+b,0);
    byId("totalRequests").textContent = total + (total === 1 ? " connection" : " connections");
    for (const button of document.querySelectorAll("[data-route]")) {
      const i = Number(button.dataset.route);
      button.firstElementChild.textContent = counts[i];
      button.setAttribute("aria-pressed", String(routeFilter === i));
      button.title = routeFilter === i ? "Show all routes" : "Show only " + routes[i];
    }
    byId("destCount").textContent = groups.size;
    const sort = byId("destSort").value;
    const rows = [...groups.values()];
    if (sort !== "last") rows.sort((a,b)=>b[sort]-a[sort]);
    byId("destinations").innerHTML = rows.map(g => {
      const split = g.routes.map((n,i) => n ? '<span class="route'+i+'">'+n+' '+routes[i]+'</span>' : '').join("");
      return '<div class="dest" title="Last seen '+esc(g.time)+'"><div class="dest-top"><b>'+esc(g.host || "Unknown destination")+'</b><span>'+g.count + (g.count === 1 ? " hit" : " hits")+'</span></div><div class="dest-detail">'+split+'<span>'+esc(g.time)+'</span></div></div>';
    }).join("") || '<div class="empty">No connections on this route yet.</div>';
    const pause = byId("freeze");
    pause.title = frozen ? "Resume activity" : "Pause activity";
    pause.setAttribute("aria-label",pause.title);
    pause.innerHTML = svgIcon(frozen ? "M6 4l13 8-13 8z" : "M8 5v14M16 5v14",15);
  }

  function bindMonitor() {
    byId("hideActivity").innerHTML = svgIcon("M5 6l6 6-6 6M17 4v16",16);
    byId("hideActivity").onclick = toggleActivity;
    byId("freeze").onclick = () => {
      frozen = frozen ? null : {rates:historyRates.slice(),events:state.traffic.slice(),time:new Date().toTimeString().slice(0,8),proxyKiB:state.proxyKiB,directKiB:state.directKiB};
      renderMonitor();
    };
    byId("destSort").onchange = () => { renderMonitor(); saveDisplay(); };
    for (const b of document.querySelectorAll("[data-route]")) b.onclick = () => {
      routeFilter = routeFilter === +b.dataset.route ? -1 : +b.dataset.route; saveDisplay();
      byId("destinations").scrollTop = 0;
      renderMonitor();
    };
    new ResizeObserver(syncOverlay).observe(frame);
    setInterval(sampleRate, 1000);
    sampleRate();
  }


  let pendingMonitor = false;
  function scheduleMonitor() {
    if (godMode || pendingMonitor || frozen || !activityOpen) return;
    pendingMonitor = true;
    setTimeout(() => {
      pendingMonitor = false;
      if (activityOpen && !frozen) renderMonitor();
    }, 250);
  }

  function updateAutoSwitch() {
    const button = byId("autoBest");
    if (!button) return;
    const hint = !state.autoBestEnabled ? "Off" : !state.nextTest ? "Check every " + options.interval + " min while connected" :
      "Every " + options.interval + " min · Next " + new Date(state.nextTest).toTimeString().slice(0,5);
    for (const toggle of [button, byId("dailyAutoBest")]) {
      if (!toggle) continue;
      toggle.setAttribute("aria-checked", String(state.autoBestEnabled));
      toggle.title = hint + ". Switch only after two poor tests and a much better result. Speed tests use bandwidth.";
    }
    byId("autoHint").textContent = hint;
  }

  function rankByScore(a,b) {
    return effectiveScore(b) - effectiveScore(a) ||
      (a.delayMs > 0 ? a.delayMs : 99999) - (b.delayMs > 0 ? b.delayMs : 99999);
  }

  function esc(s) {
    return String(s == null ? "" : s)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;")
      .replace(/'/g, "&#39;");
  }

  function svgIcon(d, size) {
    const px = size || 16;
    return '<svg width="' + px + '" height="' + px + '" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="' + d + '"/></svg>';
  }

  function toFiniteNum(val, fallback) {
    const n = Number(val);
    return Number.isFinite(n) ? n : fallback;
  }

  function fmtTime(sec) {
    const total = Math.max(0, Math.floor(toFiniteNum(sec, 0)));
    const h = String(Math.floor(total / 3600)).padStart(2, "0");
    const m = String(Math.floor((total % 3600) / 60)).padStart(2, "0");
    const s = String(total % 60).padStart(2, "0");
    return h + ":" + m + ":" + s;
  }

  function fmtRate(val) {
    if (!state.connected) return "0.0";
    return Math.max(0, toFiniteNum(val, 0)).toFixed(1);
  }

  function normalizeHost(raw) {
    let h = String(raw == null ? "" : raw).trim().toLowerCase();
    h = h.replace(/^[a-z][a-z0-9+.-]*:\/\//i, "");
    h = h.split("/")[0].split("?")[0].split("#")[0];
    if (h.startsWith("[")) {
      const end = h.indexOf("]");
      if (end > 0) return h.slice(1, end);
    }
    const colon = h.indexOf(":");
    if (colon > 0 && h.indexOf(":", colon + 1) === -1) {
      h = h.slice(0, colon);
    }
    return h;
  }

  function normalizeOverrides(raw) {
    const out = Object.create(null);
    if (!raw) return out;
    if (Array.isArray(raw)) {
      raw.forEach(function (item) {
        if (!item || typeof item !== "object") return;
        const h = normalizeHost(item.host);
        if (!h) return;
        const t = String(item.target || "").toLowerCase();
        out[h] = (t === "proxy" || t === "vpn") ? "proxy" : "direct";
      });
      return out;
    }
    if (typeof raw === "object") {
      Object.keys(raw).forEach(function (k) {
        const h = normalizeHost(k);
        if (!h) return;
        const t = String(raw[k] || "").toLowerCase();
        out[h] = (t === "proxy" || t === "vpn") ? "proxy" : "direct";
      });
    }
    return out;
  }

  function normalizeServer(raw) {
    if (!raw || typeof raw !== "object") return null;
    const indexId = String(raw.indexId != null ? raw.indexId : (raw.id != null ? raw.id : ""));
    if (!indexId) return null;
    const rawCode = String(raw.countryCode || raw.code || "").trim().toUpperCase().slice(0, 2);
    const delayMs = raw.delayMs === undefined || raw.delayMs === null ? null : toFiniteNum(raw.delayMs, null);
    const rawSpeed = raw.speedMBps !== undefined ? raw.speedMBps : raw.speedMbps;
    const speedMBps = rawSpeed === undefined || rawSpeed === null ? null : toFiniteNum(rawSpeed, null);
    const score = raw.score === undefined || raw.score === null ? null : toFiniteNum(raw.score, null);
    return {
      indexId: indexId,
      remarks: String(raw.remarks != null ? raw.remarks : (raw.name != null ? raw.name : indexId)),
      countryCode: rawCode,
      subId: String(raw.subId != null ? raw.subId : (raw.subid != null ? raw.subid : (raw.groupId != null ? raw.groupId : ""))),
      subRemarks: String(raw.subRemarks != null ? raw.subRemarks : (raw.groupName != null ? raw.groupName : "")),
      protocol: String(raw.protocolLabel || raw.protoBadge || raw.protocolBadge || raw.protocol || (raw.isCustomJson ? "JSON" : "") || raw.configType || ""),
      isCustomJson: !!raw.isCustomJson,
      testNote: String(raw.testNote || ""),
      encrypted: raw.encrypted !== false,
      delayMs: delayMs,
      speedMBps: speedMBps,
      score: score,
      fav: !!(raw.isFavorite || raw.favorite || raw.fav)
    };
  }

  function normalizeSubscriptions(rawList, servers) {
    const countsById = new Map();
    const countsByName = new Map();
    servers.forEach(function (s) {
      if (s.subId) countsById.set(s.subId, (countsById.get(s.subId) || 0) + 1);
      if (s.subRemarks) countsByName.set(s.subRemarks, (countsByName.get(s.subRemarks) || 0) + 1);
    });
    const list = Array.isArray(rawList) ? rawList : [];
    return list.map(function (item) {
      if (!item || typeof item !== "object") return null;
      const id = String(item.id != null ? item.id : (item.subid != null ? item.subid : (item.remarks || item.name || "")));
      const remarks = String(item.remarks != null ? item.remarks : (item.name != null ? item.name : id));
      const explicitCount = item.count != null ? item.count : item.serverCount;
      const count = explicitCount != null
        ? Math.max(0, Math.floor(toFiniteNum(explicitCount, 0)))
        : (countsById.get(id) || countsByName.get(remarks) || 0);
      return { id: id, remarks: remarks, count: count };
    }).filter(Boolean);
  }

  function normalizeRoutingProfiles(rawList, activeId) {
    const list = Array.isArray(rawList) ? rawList : [];
    return list.map(function (p) {
      if (!p || typeof p !== "object") return null;
      const id = String(p.id != null ? p.id : "");
      return {
        id: id,
        remarks: String(p.remarks != null ? p.remarks : (p.name != null ? p.name : id)),
        ruleCount: Math.max(0, Math.floor(toFiniteNum(p.ruleCount, 0))),
        isActive: !!(p.isActive || (activeId && id === activeId))
      };
    }).filter(Boolean);
  }

  function normalizeTrafficEvent(raw) {
    if (!raw || typeof raw !== "object") return null;
    return {
      id: String(raw.id != null ? raw.id : Date.now() + "-" + Math.random().toString(36).slice(2, 7)),
      time: String(raw.time || ""),
      host: String(raw.host || ""),
      inbound: String(raw.inbound || ""),
      outbound: String(raw.outbound || ""),
      proto: String(raw.proto || ""),
      category: String(raw.category || ""),
      rawRule: String(raw.rawRule || ""),
      rawLine: String(raw.rawLine || ""),
      errorDetail: String(raw.errorDetail || "")
    };
  }

  function flagHtml(code) {
    const cc = String(code || "").trim().toUpperCase().slice(0, 2);
    if (KNOWN_FLAGS.has(cc)) {
      return '<span class="flag flag-' + cc.toLowerCase() + '" title="' + esc(cc) + '" aria-hidden="true"></span>';
    }
    return '<span class="flag flag-code" aria-hidden="true">' + esc(cc || "--") + '</span>';
  }

  function formatProtoBadge(s) {
    if (s.protocol === "Requires sing-box") return { text: s.protocol, cls: "warn" };
    if (!s.encrypted) {
      return { text: "⚠ No TLS", cls: "warn" };
    }
    const raw = String(s.protocol || "").trim();
    const low = raw.toLowerCase();
    if (low.includes("reality")) return { text: "REALITY", cls: "ok" };
    if (low.includes("xhttp")) return { text: "XHTTP", cls: "info" };
    if (low.includes("ws") && low.includes("tls")) return { text: "WS·TLS", cls: "info" };
    if (low.includes("ws")) return { text: "WS·TLS", cls: "info" };
    if (low.includes("vmess")) return { text: "VMess", cls: "info" };
    if (low === "ss" || low.includes("shadowsocks")) return { text: "SS", cls: "info" };
    if (low.includes("trojan")) return { text: "Trojan", cls: "info" };
    if (low.includes("hysteria")) return { text: "Hy2", cls: "info" };
    if (low.includes("tuic")) return { text: "TUIC", cls: "info" };
    if (low.includes("wireguard") || low === "wg") return { text: "WG", cls: "info" };
    if (low.includes("vless")) return { text: "VLESS", cls: "info" };
    if (raw) return { text: raw.slice(0, 10), cls: "info" };
    return { text: "TLS", cls: "info" };
  }

  function effectiveScore(s) {
    if (s.delayMs === 0 || (s.delayMs != null && s.delayMs < 0)) return 0;
    if (s.score != null && Number.isFinite(s.score)) {
      if (s.score < 0) return -1;
      return Math.round(s.score);
    }
    if (s.delayMs == null) return -1;
    const latScore = Math.max(0, Math.min(100, 100 * (1 - (s.delayMs - 25) / 225)));
    const spdScore = s.speedMBps != null && s.speedMBps > 0
      ? Math.max(0, Math.min(100, 100 * (s.speedMBps / 30)))
      : latScore * 0.55;
    return Math.max(1, Math.min(99, Math.round((options.speedWeight * spdScore + (100-options.speedWeight) * latScore) / 100)));
  }

  function msClass(ms) {
    if (ms === 0 || (ms != null && ms < 0)) return "bad";
    if (ms == null) return "dim";
    return ms >= 110 ? "warn" : "";
  }

  function msText(ms) {
    if (ms === 0 || (ms != null && ms < 0)) return "Fail";
    if (ms == null) return "—";
    return Math.round(ms) + "ms";
  }

  function speedText(s) {
    if (s.delayMs == null || s.delayMs <= 0 || s.speedMBps == null || s.speedMBps <= 0) return "—";
    return s.speedMBps.toFixed(1) + " MB/s";
  }

  function scorePillHtml(s) {
    const sc = effectiveScore(s);
    if (sc === 0) return '<span class="score-pill fail">Fail</span>';
    if (sc < 0) return '<span class="score-pill">—</span>';
    const cls = sc >= 75 ? "hi" : (sc >= 50 ? "mid" : "lo");
    return '<span class="score-pill ' + cls + '">' + sc + '</span>';
  }

  function classifyCategory(ev) {
    const c = String(ev.category || "").trim().toLowerCase();
    if (c === "diagnostic") return /\[Warning\]/i.test(ev.rawLine)
      ? { cat: 3, label: "Warning", cls: "warn" }
      : { cat: 4, label: "Xray", cls: "info" };
    if (c === "notice") return { cat: 4, label: "App", cls: "info" };
    if (c === "error") return { cat: 3, label: "Error", cls: "bad" };
    if (c === "warning") return { cat: 3, label: "Warning", cls: "warn" };
    if (c === "vpn" || c === "proxy" || c === "0") return { cat: 0, label: "VPN", cls: "ok" };
    if (c === "direct" || c === "bypass" || c === "1") return { cat: 1, label: "Direct", cls: "warn" };
    if (c === "block" || c === "blocked" || c === "reject" || c === "blackhole" || c === "2") return { cat: 2, label: "Block", cls: "bad" };
    const out = String(ev.outbound || "").toLowerCase();
    if (out.includes("block") || out.includes("blackhole") || out.includes("reject")) {
      return { cat: 2, label: "Block", cls: "bad" };
    }
    if (out.includes("direct") || out.includes("freedom")) {
      return { cat: 1, label: "Direct", cls: "warn" };
    }
    return { cat: 0, label: "VPN", cls: "ok" };
  }

  function getNoTlsCount() {
    let n = 0;
    for (let i = 0; i < state.servers.length; i++) {
      if (!state.servers[i].encrypted) n++;
    }
    return n;
  }

  function testable(s) {
    return !s.testNote || s.testNote === "legacy-tls";
  }

  // A restored profile can carry old metrics without having participated in this run.
  function hasCurrentResult(s) {
    return !state.testedIds || state.testedIds.has(s.indexId);
  }

  function awaitingTest(s) {
    return testable(s) && !hasCurrentResult(s);
  }

  function workingResults() {
    return state.servers.filter(s => testable(s) && hasCurrentResult(s) &&
      s.delayMs > 0 && effectiveScore(s) > 0).sort(rankByScore);
  }

  function getFilteredServers() {
    const q = simple ? "" : state.srvQuery.trim().toLowerCase();
    const selSub = simple ? "" : state.srvGroup;
    const list = state.servers.filter(function (s) {
      if (selSub && s.subId !== selSub) return false;
      if (state.onlyWorking && !(s.delayMs > 0)) return false;
      if (state.hideNoTls && !s.encrypted) return false;
      if (q) {
        const proto = formatProtoBadge(s).text;
        const hay = (s.remarks + " " + s.countryCode + " " + s.protocol + " " + proto + " " + s.subRemarks).toLowerCase();
        if (!hay.includes(q)) return false;
      }
      return true;
    });

    if (state.sortBy === "score") {
      list.sort(rankByScore);
    } else if (state.sortBy === "ms") {
      list.sort(function (a, b) {
        const am = a.delayMs != null && a.delayMs > 0 ? a.delayMs : 99999;
        const bm = b.delayMs != null && b.delayMs > 0 ? b.delayMs : 99999;
        return am - bm;
      });
    } else if (state.sortBy === "speed") {
      list.sort(function (a, b) {
        const sa = a.delayMs != null && a.delayMs > 0 && a.speedMBps != null && a.speedMBps > 0 ? a.speedMBps : -1;
        const sb = b.delayMs != null && b.delayMs > 0 && b.speedMBps != null && b.speedMBps > 0 ? b.speedMBps : -1;
        return sb - sa;
      });
    }
    if (options.favoritesFirst) list.sort((a,b) => Number(b.fav) - Number(a.fav));
    if (state.sortBy !== "none") {
      // Keep fresh responses above pending, failed and unsupported profiles.
      const group = s => s.delayMs > 0 && testable(s) ? (awaitingTest(s) ? 1 : 0) : 2;
      list.sort((a,b) => group(a) - group(b));
    }
    return list;
  }

  /* ─── HTML Builders ─── */
  function toastLevelClass(level) {
    const l = String(level || "ok").toLowerCase();
    if (l === "error" || l === "bad" || l === "danger") return "error";
    if (l === "warn" || l === "warning") return "warn";
    if (l === "info") return "info";
    return "ok";
  }

  function renderToastHtml() {
    if (!state.toast) return "";
    const issue = ["error", "warn"].includes(toastLevelClass(state.toastLevel));
    return '<div class="toast ' + toastLevelClass(state.toastLevel) + '" role="status">' +
      '<span class="trunc">' + esc(state.toast) + '</span>' +
      (issue || state.toast.startsWith("Partial refresh") ? '<button type="button" class="view-error" data-action="view-error" data-log-target="' +
        esc(state.toastLogId) + '">Details</button>' : "") +
      '<button type="button" class="toast-close" data-action="close-toast" aria-label="Dismiss">×</button>' +
    '</div>';
  }

  function renderBannersHtml() {
    let html = "";
    if (!android && state.legacyDetected && !state.connected && !state.cleanupPending) {
      html += '<div class="banner warn" role="alert">' +
        '<span class="grow trunc">Exit v2rayN or free port :' + esc(state.localPort) + '</span>' +
        '<button type="button" class="banner-btn" data-action="take-over-legacy">Retry connection</button>' +
      '</div>';
    }
    if (!unix && !android && (state.needsAdminPrompt || state.tunEnabled) && !state.isAdmin) {
      html += '<div class="banner info" role="alert">' +
        '<span class="grow trunc">Admin required for TUN</span>' +
        '<button type="button" class="banner-btn" data-action="restart-as-admin">Restart as Admin</button>' +
        (state.tunEnabled ? "" : '<button type="button" class="banner-close" data-action="dismiss-admin-prompt" aria-label="Dismiss">×</button>') +
      '</div>';
    }
    return html;
  }

  function renderJobBarHtml() {
    if (!state.jobActive) return "";
    const pct = Math.max(0, Math.min(100, Math.round(toFiniteNum(state.jobPercent, 0))));
    return '<div class="job-bar">' +
      '<div class="job-bar-row">' +
        '<span id="jobLabel" class="trunc">' + esc(state.jobLabel || "Working…") + '</span>' +
        '<span class="job-bar-actions">' +
          '<span id="jobPct" class="mono num muted">' + pct + '%</span>' +
          '<button type="button" class="text-link" data-action="cancel-job">Cancel</button>' +
        '</span>' +
      '</div>' +
      '<div class="job-live num"><span id="jobWorking"></span><span class="trunc" id="jobBest"></span></div>' +
      '<progress aria-label="Server test progress" id="jobProgress" value="' + pct + '" max="100"></progress>' +
    '</div>';
  }

  const testReasons = new Map([
    ["plain-vless", ["Unencrypted VLESS", "Xray blocks these servers. Ask the provider for profiles with TLS or REALITY."]],
    ["singbox", ["Requires sing-box", "This version of XVPN uses Xray. Ask for an Xray profile."]],
    ["unsupported", ["Unsupported configuration", "Xray could not use these settings. Request updated profiles from the provider."]],
    ["legacy-tls", ["Old TLS setting removed", "XVPN kept certificate checks on. If a server does not respond, request an updated TLS profile."]]
  ]);

  function renderJobReportHtml() {
    const issues = state.servers.some(s => testReasons.has(s.testNote));
    const errors = /^(Partial refresh|Sub sync failed|Update failed|Latency test failed|Speed test failed|Saving scores failed)/.test(state.lastReport);
    let html = '<span id="jobReportText">' + esc(state.lastReport || (state.servers.length ? state.servers.length + " servers loaded" : "Ready")) + '</span>';
    if (errors) html += '<button type="button" class="text-link" data-action="view-error">View errors</button>';
    if (issues && !state.jobActive) {
      html += '<button type="button" class="text-link" data-action="report-details" aria-expanded="' + state.reportOpen + '">' + (state.reportOpen ? "Hide details" : "Details") + '</button>';
      if (state.reportOpen) {
        html += '<div class="test-report selectable" tabindex="0">' +
          (state.servers.some(s => s.delayMs > 0)
            ? 'Choose a server under <b>Working</b> to connect.'
            : 'No working servers yet. Check your connection and retry. If all servers were skipped, ask your provider for updated profiles.') +
          ' Skipped servers stay in your list.';
        for (const [reason, [label, guidance]] of testReasons) {
          const group = state.servers.filter(s => s.testNote === reason);
          if (!group.length) continue;
          html += '<details' + (reason === "plain-vless" ? " open" : "") + '><summary>' + esc(label) + ' (' + group.length + ')</summary><div>' + esc(guidance) + '</div>' +
            group.map(s => '<div class="test-row">' + esc(s.remarks) + ' <span class="muted">' + esc(s.subRemarks) + '</span></div>').join("") + '</details>';
        }
        html += '</div>';
      }
    }
    return html + (state.hideNoTls ? '<span class="badge warn">No-TLS hidden</span>' : "");
  }

  function renderServerMetricsInner(s) {
    if (state.jobActive && awaitingTest(s) && !(s.delayMs > 0))
      return '<span class="pending-result">Pending</span>';
    if (testReasons.has(s.testNote) && s.testNote !== "legacy-tls")
      return '<span class="skipped" title="' + esc(testReasons.get(s.testNote)[1]) + '">Skipped</span>';
    return '<span class="col-ms m-ms ' + msClass(s.delayMs) + '">' + esc(msText(s.delayMs)) + '</span>' +
      '<span class="col-sp m-sp">' + esc(speedText(s)) + '</span>' +
      '<span class="col-sc">' + scorePillHtml(s) + '</span>';
  }

  function renderServerRowHtml(s) {
    const selected = state.selectedId === s.indexId;
    const isActive = state.activeIndexId !== "" && s.indexId === state.activeIndexId;
    const proto = formatProtoBadge(s);
    const idAttr = esc(s.indexId);
    return '<div class="srv-row' + (selected ? " selected-srv" : "") + (isActive ? " active-srv" : "") + '" data-srv-id="' + idAttr + '"' + (isActive ? ' data-active-srv="true"' : "") + '>' +
      '<button type="button" class="srv-pick" aria-pressed="' + selected + '" title="Double-click to connect. Delete to remove. ' + shortcut + 'Z to undo." data-action="select-srv" data-id="' + idAttr + '">' +
        flagHtml(s.countryCode) +
        '<span class="grow">' +
          '<span class="srv-title">' +
            (isActive ? '<span class="active-dot" aria-hidden="true"></span>' : "") +
            '<span class="srv-name"' + (isActive ? ' aria-current="true"' : "") + '>' + esc(s.remarks) + '</span>' +
            '<span class="srv-proto">' + esc(proto.text) + '</span>' +
            (awaitingTest(s) && (!state.jobActive || s.delayMs > 0) ? '<span class="previous-result" title="These measurements are from a previous test">Previous</span>' : "") +
          '</span>' +
          '<span class="srv-sub">' +
            '<span class="trunc">' + esc(s.subRemarks) + '</span>' +
          '</span>' +
        '</span>' +
      '</button>' +
      '<button class="quick-connect" data-action="connect-picked" data-id="' + idAttr + '">Connect</button>' +
      '<button type="button" class="srv-metrics num" title="Retest ' + esc(s.remarks) + '" data-action="retest-srv" data-id="' + idAttr + '">' +
        renderServerMetricsInner(s) +
      '</button>' +
      '<button type="button" class="star-btn' + (s.fav ? " fav" : "") + '" aria-label="Favorite ' + esc(s.remarks) + '" aria-pressed="' + (s.fav ? "true" : "false") + '" data-action="toggle-fav" data-id="' + idAttr + '">' +
        (s.fav ? "★" : "☆") +
      '</button>' +
    '</div>';
  }

  function renderSubOptionsHtml() {
    let html = '<option value=""' + (state.srvGroup === "" ? " selected" : "") + '>All subs (' + state.servers.length + ')</option>';
    for (let i = 0; i < state.subscriptions.length; i++) {
      const sub = state.subscriptions[i];
      html += '<option value="' + esc(sub.id) + '"' + (state.srvGroup === sub.id ? " selected" : "") + '>' +
        esc(sub.remarks) + ' (' + sub.count + ')' +
      '</option>';
    }
    return html;
  }

  function renderLogTabsHtml() {
    let cVpn = 0;
    let cDir = 0;
    let cBlk = 0;
    let cErr = 0;
    let diagnostics = 0;
    const entries = [...state.notices, ...state.traffic];
    for (const entry of entries) {
      const c = classifyCategory(entry).cat;
      if (c === 0) cVpn++;
      else if (c === 1) cDir++;
      else if (c === 2) cBlk++;
      else if (c === 3) cErr++;
      else diagnostics++;
    }
    const tabs = [
      { val: -1, lbl: "All", cnt: entries.length - (state.fullLog ? 0 : diagnostics) },
      { val: 0, lbl: "VPN", cnt: cVpn },
      { val: 1, lbl: "Direct", cnt: cDir },
      { val: 2, lbl: "Block", cnt: cBlk },
      { val: 3, lbl: "Issues", cnt: cErr }
    ];
    return tabs.map(function (t) {
      return '<button type="button" class="log-tab t' + t.val + (state.logFilter === t.val ? " active" : "") +
        (t.val === 3 && t.cnt ? " has-errors" : "") + '" aria-pressed="' + (state.logFilter === t.val) + '" data-action="log-filter" data-val="' + t.val + '">' +
        t.lbl + ' <span class="num tab-cnt">' + t.cnt + '</span>' +
      '</button>';
    }).join("");
  }

  function renderLogFeedHtml() {
    const now = new Date();
    const secondsNow = now.getHours() * 3600 + now.getMinutes() * 60 + now.getSeconds();
    const age = time => {
      const [hours, minutes, seconds] = time.split(":").map(Number);
      return (secondsNow - (hours * 3600 + minutes * 60 + seconds) + 86400) % 86400;
    };
    const entries = [...state.notices, ...state.traffic];
    const filtered = entries.filter(ev => {
      const { cat } = classifyCategory(ev);
      return (state.fullLog || cat !== 4) && (state.logFilter < 0 || cat === state.logFilter);
    }).sort((a, b) => age(a.time) - age(b.time));
    if (!filtered.length) {
      if (state.logFilter === 3) return '<div class="empty">No warnings or errors recorded.</div>';
      return '<div class="empty">' + (entries.length ? "No matching log entries." : "No log entries yet.") + '</div>';
    }
    return filtered.map(function (ev) {
      const cat = classifyCategory(ev);
      if (cat.cat === 3) {
        const detail = ev.errorDetail || ev.rawLine;
        const open = !!state.openLogIds[ev.id];
        return '<details class="log-error ' + cat.cls + '" data-log-id="' + esc(ev.id) + '"' + (open ? " open" : "") + '>' +
          '<summary><time class="log-time mono num">' + esc(ev.time) + '</time>' +
            '<span class="log-main"><span class="log-host">' + esc(ev.host) + '</span>' +
            '<span class="log-meta trunc">' + esc(detail) + '</span></span>' +
            '<span class="badge ' + cat.cls + '">' + cat.label + '</span></summary>' +
          '<div class="log-detail selectable">' + esc(detail) + '</div></details>';
      }
      if (state.fullLog) {
        const line = ev.rawLine || [ev.time, ev.host, ev.errorDetail].filter(Boolean).join(" ");
        return '<div class="full-line selectable mono ' + cat.cls + '">' +
          '<span class="badge ' + cat.cls + '">' + cat.label + '</span>' +
          '<span>' + esc(line) + '</span></div>';
      }
      const isOpen = !!state.openLogIds[ev.id];
      const norm = normalizeHost(ev.host);
      const hasOv = norm && state.overrides[norm];
      const routeText = (ev.inbound || "—") + " → " + (ev.outbound || "—");
      return '<details data-log-id="' + esc(ev.id) + '"' + (isOpen ? " open" : "") + '>' +
        '<summary>' +
          '<time class="log-time mono num">' + esc(ev.time) + '</time>' +
          '<span class="log-main">' +
            '<span class="log-host trunc">' + esc(ev.host) + '</span>' +
            '<span class="log-meta trunc">' + esc(ev.proto || "—") + (hasOv ? " · override" : "") + '</span>' +
          '</span>' +
          '<span class="badge ' + cat.cls + '">' + esc(cat.label) + '</span>' +
        '</summary>' +
        '<div class="log-detail">' +
          '<div class="kv-line"><span>Route</span><span class="mono kv-val">' + esc(routeText) + '</span></div>' +
          '<div class="kv-line"><span>Proto</span><span class="mono kv-val">' + esc(ev.proto || "—") + '</span></div>' +
          '<div class="kv-line"><span>Rule</span><span class="mono kv-val">' + esc(ev.rawRule || "—") + '</span></div>' +
          '<div class="log-actions">' +
            '<button type="button" class="act-proxy" data-action="ovr-rule" data-host="' + esc(norm) + '" data-target="proxy">Always VPN</button>' +
            '<button type="button" class="act-bypass" data-action="ovr-rule" data-host="' + esc(norm) + '" data-target="direct">Always Direct</button>' +
          '</div>' +
        '</div>' +
      '</details>';
    }).join("");
  }

  function renderRoutingListHtml() {
    if (!state.routingProfiles.length) {
      return '<div class="empty-inline">No routing profiles loaded.</div>';
    }
    return state.routingProfiles.map(function (p) {
      const active = p.isActive || (state.activeRoutingId && p.id === state.activeRoutingId);
      return '<button type="button" class="route-item' + (active ? " active" : "") + '" data-action="set-routing" data-id="' + esc(p.id) + '" aria-pressed="' + (active ? "true" : "false") + '">' +
        '<span class="route-item-left">' +
          '<span class="route-dot" aria-hidden="true"></span>' +
          '<span class="trunc">' + esc(p.remarks) + '</span>' +
        '</span>' +
        '<span class="badge' + (active ? " ok" : "") + '">' + p.ruleCount + ' rules</span>' +
      '</button>';
    }).join("");
  }

  function renderOverridesListHtml() {
    const keys = Object.keys(state.overrides).sort();
    if (!keys.length) {
      return '<div class="empty-inline">None yet. Click any row in the Home Traffic log to set Always VPN or Always Direct.</div>';
    }
    return keys.map(function (h) {
      const isProxy = state.overrides[h] === "proxy";
      return '<div class="ovr-item">' +
        '<span class="badge ' + (isProxy ? "ok" : "warn") + '">' + (isProxy ? "VPN" : "DIRECT") + '</span>' +
        '<span class="mono grow trunc selectable">' + esc(h) + '</span>' +
        '<button type="button" class="ovr-del" data-action="del-ovr" data-host="' + esc(h) + '" aria-label="Remove override for ' + esc(h) + '">×</button>' +
      '</div>';
    }).join("");
  }

  function renderFooterInnerHtml() {
    return '<span class="rate-group num">' +
      '<span class="rate dl" title="Download speed" role="group" aria-label="Download in MB/s">' +
        svgIcon("M12 3v12m-5-5 5 5 5-5M4 16v4h16v-4",16) + '<span id="footerDl">' + fmtRate(state.dlMBps) + '</span></span>' +
      '<span class="rate ul" title="Upload speed" role="group" aria-label="Upload in MB/s">' +
        svgIcon("M12 15V3m-5 5 5-5 5 5M4 16v4h16v-4",16) + '<span id="footerUl">' + fmtRate(state.ulMBps) + '</span></span>' +
      '<span class="muted">MB/s</span></span>' +
    '<span id="appVersion" class="mono">' + esc(state.version) + '</span>' +
    '<span class="mono" id="footerPort">127.0.0.1:' + esc(state.localPort) + '</span>';
  }

  /* ─── View Mounting (created once per view switch so inputs never lose focus) ─── */
  function updateMaximizeButton() {
    const button = document.querySelector('[data-action="maximize"]');
    if (!button) return;
    button.title = state.maximized ? "Restore" : "Maximize";
    button.setAttribute("aria-label", button.title);
    button.innerHTML = svgIcon(state.maximized ? "M4 8h12v12H4z M8 8V4h12v12h-4" : "M4 4h16v16H4z", 15);
  }

  function windowControls() {
    if (unix || android) return "";
    return '<button type="button" class="icon-btn" data-action="hide-to-tray" aria-label="Minimize to tray" title="Minimize to tray">' + svgIcon(ICON_MINUS, 15) + '</button>' +
      '<button type="button" class="icon-btn" data-action="maximize"></button>' +
      '<button type="button" class="icon-btn quit-btn" data-action="quit" aria-label="Quit XVPN" title="Quit XVPN. If connected, reconnect on next launch.">' + svgIcon("M5 5l14 14M19 5L5 19", 17) + '</button>';
  }

  // Home — main layout and controls
  // Auto reuses the native commands and a rolling minute of measured VPN rates.
  function dailyChartHtml() {
    return '<section class="daily-traffic num" aria-label="VPN transfer rates">' +
      '<div class="daily-rates">' +
      ['Download','Upload'].map((label,i) => '<div class="daily-rate ' + (i ? 'ul' : 'dl') + '">' +
        svgIcon(i ? 'M12 20V4m-7 7 7-7 7 7' : 'M12 4v16m-7-7 7 7 7-7',18) + '<b>' + label + '</b>' +
        '<strong id="dailyRate' + i + '">0.0</strong><span>MB/s</span></div>').join('') + '</div>' +
      '<svg id="dailyChart" viewBox="0 0 600 130" preserveAspectRatio="none" role="img" aria-label="VPN upload and download over the last 60 seconds">' +
        '<defs><linearGradient id="dailyWash" x1="0" x2="0" y1="0" y2="1"><stop stop-color="#34d399" stop-opacity=".26"/><stop offset="1" stop-color="#34d399" stop-opacity=".015"/></linearGradient></defs>' +
        '<path d="M0 5H600M0 45H600M0 85H600M0 125H600" stroke="#304050" stroke-dasharray="3 5" vector-effect="non-scaling-stroke"/>' +
        '<path id="dailyArea" fill="url(#dailyWash)"/>' +
        '<path id="dailyDown" class="dl" vector-effect="non-scaling-stroke"/><path id="dailyUp" class="ul" vector-effect="non-scaling-stroke"/>' +
      '</svg><div class="daily-axis"><span>60s ago</span><span>30s</span><span>Now</span></div></section>';
  }

  function drawDailyChart() {
    if (!godMode || state.logWindow || !byId("dailyChart")) return;
    const series = historyRates.slice(-61);
    const latest = state.connected ? [state.dlMBps,state.ulMBps] : [0,0];
    if (series.length) series.pop();
    series.push(latest);
    const peak = Math.max(.01, ...series.flat());
    const start = (61 - series.length) * 10;
    for (const [i,name] of ["Down","Up"].entries()) {
      byId("dailyRate"+i).textContent = fmtRate(latest[i]);
      const path = series.map((p,j) => (j ? "L" : "M") + (j*10+start) + " " + (125-120*p[i]/peak).toFixed(1)).join("");
      byId("daily"+name).setAttribute("d",path);
      if (!i) byId("dailyArea").setAttribute("d",path+"L600 125H"+start+"Z");
    }
  }

  function dailyIcon(server) {
    if (!server) return "";
    const cc = String(server.countryCode || "").trim().toUpperCase().slice(0, 2);
    if (!cc || cc === "UN") {
      return svgIcon("M22 12a10 10 0 1 1-20 0 10 10 0 1 1 20 0M2 12h20M12 2c-6 6-6 14 0 20 6-6 6-14 0-20", 15);
    }
    if (!options.showFlags) {
      return '<span class="flag flag-code" aria-hidden="true">' + esc(cc) + '</span>';
    }
    return flagHtml(cc);
  }

  function updateDailyChoices() {
    if (!godMode || state.logWindow) return;
    if (performance.now() < holdRankingUntil) return scheduleServerListRefresh();
    const list = byId("dailyChoices");
    if (!list) return;
    const limit = android ? 5 : 3;
    const allowed = s => (!options.maxDelay || s.delayMs <= options.maxDelay) && (!state.hideNoTls || s.encrypted);
    const fresh = workingResults().filter(allowed);
    const previous = fresh.length >= limit ? [] : state.servers
      .filter(s => testable(s) && !hasCurrentResult(s) && s.delayMs > 0 && effectiveScore(s) > 0 && allowed(s))
      .sort(rankByScore);
    const eligible = fresh.concat(previous);
    const target = dailyServer();
    let choices;
    if (eligible.length) {
      const pinned = (state.connected || state.connecting || state.cleanupPending) ? target : null;
      choices = pinned && !eligible.some(s => s.indexId === pinned.indexId)
        ? [pinned, ...eligible.slice(0, limit - 1)]
        : eligible.slice(0, limit);
    } else {
      const fallback = state.servers.filter(s => testable(s) && s.delayMs == null
        && (!state.hideNoTls || s.encrypted));
      choices = target
        ? [target, ...fallback.filter(s => s.indexId !== target.indexId)].slice(0, limit)
        : fallback.slice(0, limit);
    }
    const html = choices.map(s => {
      const current = state.connected && state.activeIndexId === s.indexId;
      const selected = !state.connected && target?.indexId === s.indexId;
      const metric = s.delayMs > 0 ? " · " + Math.round(s.delayMs) + " ms" : "";
      const label = (current ? "Connected to " : state.connected ? "Switch to " : "Connect to ") + s.remarks + metric;
      return '<button type="button" class="daily-choice' + (selected ? " is-target" : "") +
        '" data-action="connect-picked" data-id="' + esc(s.indexId) + '" ' +
        'title="' + esc(label) + '" aria-label="' + esc(label) + '" aria-current="' + current + '"' +
        (current || state.connecting || state.cleanupPending ? " disabled" : "") + '>' +
        dailyIcon(s) + '</button>';
    }).join("");
    // Retain focus and avoid replacing buttons on every traffic tick.
    if (list.dataset.previous === html) return;
    const focused = list.contains(document.activeElement) && document.activeElement.dataset.id;
    list.dataset.previous = html;
    list.innerHTML = html;
    if (focused) Array.from(list.children).find(b => b.dataset.id === focused)?.focus({preventScroll:true});
  }

  function dailyServer() {
    const active = state.serverMap.get(state.activeIndexId);
    if (state.connected || state.connecting || state.cleanupPending) return active;
    const best = state.serverMap.get(state.bestIndexId);
    if (best && testable(best) && best.delayMs > 0) return best;
    if (state.jobActive) {
      const live = workingResults().find(s => !options.maxDelay || s.delayMs <= options.maxDelay);
      if (live) return live;
    }
    // A selected, untested profile is still useful on first launch.
    return active && testable(active) && active.delayMs == null ? active : null;
  }

  function updateDailySummary() {
    const label = byId("rankingAge");
    if (!label) return;
    const s = dailyServer();
    const ago = Math.max(0, Math.floor((Date.now() - state.lastTestUnixMs)/60000));
    const elapsed = ago < 1 ? "just now" : ago < 60 ? ago + " min ago" :
      ago < 1440 ? Math.floor(ago/60) + " h ago" : Math.floor(ago/1440) + " d ago";
    const count = state.servers.filter(x => x.delayMs > 0 && testable(x) && hasCurrentResult(x)).length;
    const summary = state.lastTestUnixMs ? "Last test " + elapsed : count ? "Saved results" : "No saved results";
    label.textContent = state.jobActive ? (state.jobLabel || "Testing") + " · " + Math.round(state.jobPercent) + "%" :
      summary + (count ? " · " + count + " working" : "");
    byId("listCache").textContent = state.jobActive || (!count && !state.lastTestUnixMs) ? "" : label.textContent;
    label.title = state.lastTestUnixMs ? new Date(state.lastTestUnixMs).toLocaleString() : "";
    const refresh = byId("dailyRefresh");
    refresh.dataset.action = state.jobActive ? "cancel-job" : "run-update";
    refresh.textContent = state.jobActive ? "Cancel" : "Refresh";
    refresh.title = state.jobActive ? "Cancel current test" : "Refresh subscriptions and retest servers";
    byId("dailyAutoRefresh")?.setAttribute("aria-checked", String(options.refreshStale));
    const reload = byId("dailyReload");
    if (reload) {
      reload.dataset.action = state.jobActive ? "cancel-job" : "run-update";
      reload.classList.toggle("is-busy", !!state.jobActive);
      const reloadTitle = state.jobActive ? "Cancel current test" : "Force refresh servers";
      reload.title = reloadTitle;
      reload.setAttribute("aria-label", reloadTitle);
    }
    const badge = byId("dailyDelay");
    badge.textContent = s?.delayMs > 0 ? s.delayMs + " ms" : "";
    byId("dailyAction").textContent = state.cleanupPending ? "Retry" : state.connecting ? "Cancel" : state.connected ? "Disconnect" :
      s ? "Connect" : state.servers.length ? "Choose" : "Add";
    if (godMode && !state.logWindow) {
      const name = byId("activeName");
      name.textContent = s?.remarks || (state.servers.length ? "Choose a server or refresh" : "Add a connection");
      name.title = s?.remarks || "";
    }
  }

  function buildHomeShell() {
    const mobileQuick = android && godMode && !state.logWindow;
    const powerButton = '<button type="button" class="power-btn" id="powerBtn" data-action="toggle-power" aria-label="Connect" title="Connect">' +
      '<span id="powerSpinner" class="power-spinner" hidden aria-hidden="true"></span>' +
      svgIcon(ICON_POWER, 24) + '<span id="dailyAction" class="daily-only">Connect</span></button>';
    const quickControls = '<div class="daily-bar daily-only">' +
      '<div id="dailyChoices" role="group" aria-label="Quick connections"></div>' +
      '<button type="button" class="daily-auto" id="dailyAutoBest" role="switch" aria-checked="true" data-action="auto-best">' +
        '<span class="daily-auto-track" aria-hidden="true"></span>Auto-switch</button>' +
      (mobileQuick ? '' : '<button type="button" class="daily-reload" id="dailyReload" data-action="run-update" aria-label="Force refresh servers" title="Force refresh servers">' +
        svgIcon("M20 11a8 8 0 1 0-2 6M20 5v6h-6", 14) + '</button>') +
      '</div>';
    const hero =
      '<div class="hero" id="heroBar">' +
        '<button type="button" class="back-btn log-back" data-action="expand-log">' + svgIcon(ICON_BACK, 14) + ' Back</button>' +
        (mobileQuick ? '' : powerButton) +
        '<div class="hero-meta">' +
          '<div class="status-line"><span class="status-icon" aria-hidden="true">' + svgIcon("M12 2 3 5v6q0 7 9 11 9-4 9-11V5z",21) + '<svg class="status-mark" viewBox="0 0 24 24"><path id="statusMark"/></svg></span><span id="statusText" role="status">Disconnected</span></div>' +
          (mobileQuick ? '' : quickControls) +
          '<div class="hero-sub"><span id="activeName" class="trunc"></span><span id="dailyDelay" class="daily-only"></span><span id="clock" class="mono num">Tunnel stopped</span>' + (android ? '' : '<span id="heroPort">· Port ' + esc(state.localPort) + '</span>') + '</div>' +
          (mobileQuick ? quickControls : '') +
          '<div class="speed-pair num">' +
            '<span class="dl" id="downSpeed">↓ 0.0 MB/s</span>' +
            '<span class="ul" id="upSpeed">↑ 0.0 MB/s</span>' +
          '</div>' +
        '</div>' +
        '<div class="hero-actions">' +
          '<button type="button" class="icon-btn" data-action="open-settings" aria-label="Settings" title="Settings">' + svgIcon(ICON_GEAR, 16) + '</button>' +
          '<span id="windowActions">' + windowControls() + '</span>' +
        '</div>' +
        (mobileQuick ? powerButton : '') +
      '</div>';

    return (mobileQuick ? '' : hero) +
      '<div class="view-bar">' +
        '<span class="daily-only daily-brand">' + svgIcon("M12 2 3 5v6q0 7 9 11 9-4 9-11V5z M9 8l6 6M15 8l-6 6",20) + 'XVPN</span>' +
        '<div class="view-modes" role="group" aria-label="Interface mode"><button data-mode="god" data-action="mode">Quick</button><button data-mode="simple" data-action="mode">Simple</button><button data-mode="advanced" data-action="mode">Advanced</button></div>' +
        '<button class="panel-toggle" data-action="panel" id="panelToggle" aria-controls="activity">Activity' + svgIcon("M3 4h18v16H3z M14 4v16",17) + '</button>' +
      '</div>' +
      '<div id="bannerHost" class="banner-host"></div>' +
      '<div id="toastHost" class="toast-host"></div>' +
      dailyChartHtml() +
      '<div class="ranking-line"><span id="rankingAge"></span><span class="ranking-actions">' +
        '<button id="dailyRefresh" data-action="run-update">Refresh</button>' +
        (android ? '<button type="button" class="daily-log" data-action="expand-log">Log</button>' +
          '<button type="button" id="dailyAutoRefresh" class="daily-auto" role="switch" aria-checked="' + options.refreshStale +
          '" data-action="auto-refresh" title="Refresh saved rankings when connected and results are stale">' +
          '<span class="daily-auto-track" aria-hidden="true"></span>Auto-refresh</button>' : '') +
      '</span></div>' +

      (android ? '' :
      '<div class="pad-block">' +
        '<div class="switch-row">' +
          (mac ? '<button type="button" class="sw" data-action="proxy-help"><span class="sw-text"><b>Local SOCKS5</b><small class="mono selectable" id="linuxEndpoint"></small></span></button>' :
          '<button type="button" class="sw" id="tunSwitch" aria-pressed="false" data-action="toggle-tun">' +
            '<span class="sw-text"><b>Tunnel Entire System</b><small class="mono">xray_tun</small></span><span class="sw-track"></span>' +
          '</button>') +
          (!systemProxy ? '<button type="button" class="sw" data-action="proxy-help"><span class="sw-text"><b>Local SOCKS5</b><small class="mono selectable" id="linuxEndpoint"></small></span></button>' :
          '<button type="button" class="sw" id="proxySwitch" aria-pressed="false" data-action="toggle-proxy">' +
            '<span class="sw-text"><b>System Proxy</b><small class="mono" id="proxyPortLabel">:' + esc(state.localPort) + '</small></span><span class="sw-track"></span>' +
          '</button>') +
        '</div>' +
      '</div>') +

      '<div class="pad-block">' +
        '<div class="server-actions">' +
          '<button type="button" id="updateAllBtn" class="btn-primary" data-action="run-update" title="Update subscriptions, test all servers and sort by score">' +
            svgIcon("M20 11a8 8 0 1 0-2 6M20 5v6h-6",18) + 'Update, test &amp; sort</button>' +
          '<button type="button" class="add-links" data-action="add-links" aria-haspopup="dialog" aria-keyshortcuts="' + (mac ? 'Meta' : 'Control') + '+V" aria-label="Add subscription or connection" title="Add subscription or connection (' + shortcut + 'V)">' +
            svgIcon("M12 5v14M5 12h14",18) + 'Add</button>' +
        '</div>' +
        '<div id="listCache" class="cache-note"></div>' +
        '<div id="jobBarHost"></div>' +
        '<div class="job-report" id="jobReportHost"></div>' +
      '</div>' +

      '<div class="srv-filters">' +
        '<input id="srvSearch" class="inp" type="search" placeholder="Search servers…" aria-label="Search servers" value="' + esc(state.srvQuery) + '">' +
        '<button type="button" class="auto-best" id="autoBest" role="switch" aria-checked="false" aria-labelledby="autoTitle" aria-describedby="autoHint" data-action="auto-best">' +
          '<span class="sw-track" aria-hidden="true"></span><span><b id="autoTitle">Auto-switch</b><small id="autoHint">Test every 10 min</small></span></button>' +
        '<select id="srvGroup" class="inp" aria-label="Subscription source"></select>' +
        '<button type="button" class="btn-sec" id="workingBtn" data-action="tog-working">Working</button>' +
        '<button type="button" class="btn-sec" data-action="locate-active" title="Scroll to active server">◎ Active</button>' +
      '</div>' +
      '<div class="srv-head">' +
        '<button type="button" class="grow text-left" data-action="sort-srv" data-sort="none">Server (<span id="srvCount" class="num">0</span>)</button>' +
        '<button type="button" class="col-ms" data-action="sort-srv" data-sort="ms" id="sortMsBtn">Delay</button>' +
        '<button type="button" class="col-sp" data-action="sort-srv" data-sort="speed" id="sortSpBtn">Speed</button>' +
        '<button type="button" class="col-sc" data-action="sort-srv" data-sort="score" id="sortScBtn">Score ↓</button>' +
        '<span class="spacer-star"></span>' +
      '</div>' +
      '<div class="srv-list" id="srvList"></div>' +

      '<div class="traffic-bar">' +
        '<span class="traffic-label"><span class="live-dot idle" id="liveDot"></span>Traffic</span>' +
        '<button type="button" class="full-log-switch" role="switch" aria-checked="false" data-action="toggle-full-log">' +
          '<span class="sw-track" aria-hidden="true"></span>Show full log</button>' +
        '<div class="log-tabs" id="logTabs"></div>' +
        '<button type="button" class="icon-btn expand-log" data-action="expand-log" title="Open log in full window" aria-label="Open log in full window">' + svgIcon("M4 10V4h6 M14 4h6v6 M20 14v6h-6 M10 20H4v-6", 16) + '</button>' +
        '<button type="button" class="btn-sec compact" id="pauseLogBtn" data-action="toggle-log-pause">Pause</button>' +
        '<button type="button" class="btn-sec compact" data-action="clear-traffic">Clear</button>' +
      '</div>' +
      '<div class="log-feed" id="logFeed"></div>' +

      '<div class="app-footer" id="appFooter"></div>' +
      (mobileQuick ? hero : '');
  }

  // Settings — appearance, routing and security
  const preferenceTabs = [
    ["general","General","M4 5h16M4 12h16M4 19h16M8 3v4m8 3v4m-5 3v4"],
    ["network","Network","M2 9a16 16 0 0 1 20 0M5 13a11 11 0 0 1 14 0M9 17a5 5 0 0 1 6 0M12 20v.2"],
    ["routing","Routing","M5 20V4m-3 3 3-3 3 3m-3 8c0-6 14 0 14-9m-3 2 3-4 3 4"],
    ["testing","Testing","M2 13h5l4-9 4 16 3-7h4"],
    ["sources","Sources","M3 5h18v6H3zM3 14h18v6H3zM7 8h1m-1 9h1"],
    ["backup","Backup","M4 4h16v16H4zM8 4v6h8V4M8 20v-6h8v6"],
    ["about","About","M12 3a9 9 0 1 1 0 18 9 9 0 1 1 0-18M12 8v.25M11 12h1v4h1"]
  ].filter(([tab]) => !unix || tab !== "backup");
  function settingCard(title,body) {
    return '<section class="set-card"><h3 class="sec-label">' + title + '</h3>' + body + '</section>';
  }
  function settingLabel(label,note) {
    return '<span class="preference-label"><b>' + label + '</b>' +
      (note ? '<small>' + note + '</small>' : '') + '</span>';
  }
  function toggleField(key,label,enabled,note) {
    return '<label class="preference">' + settingLabel(label,note) +
      '<input type="checkbox" class="preference-toggle" role="switch" data-setting="' + key + '"' +
      (enabled ? ' checked' : '') + '></label>';
  }
  function selectField(key,label,labels,note,values=choices[key]) {
    const current = state[key] ?? options[key];
    return '<label class="preference">' + settingLabel(label,note) +
      '<select class="inp" id="' + key + '" data-setting="' + key + '">' +
      values.map((value,i) => '<option value="' + value + '"' + (current===value?' selected':'') + '>' +
        (labels ? labels[i] : value) + '</option>').join("") + '</select></label>';
  }
  function sourceList() {
    const list = state.subscriptions.map(source => {
      const count = source.count;
      return '<details class="feed" data-source="' + esc(source.id) + '"><summary>' +
        '<span class="feed-name">' + esc(source.remarks) + '</span><span class="feed-count num">' +
        count + (count===1?' server':' servers') + '</span></summary>' +
        '<div class="feed-body"><label>Display name<input class="inp" type="text" data-source-name maxlength="120" value="' +
        esc(source.remarks) + '"></label><div class="preference-actions"><button class="btn-sec" data-action="rename-source">Rename</button>' +
        '<button class="btn-sec" data-action="refresh-source">Refresh</button>' +
        '<button class="btn-sec danger" data-action="remove-source">Remove</button></div>' +
        '<div class="feed-confirm" hidden>Remove this source and its ' + count + ' servers?' +
        '<div class="preference-actions"><button class="btn-sec" data-action="keep-source">Keep</button>' +
        '<button class="btn-sec danger" data-action="confirm-remove">Remove source</button></div></div></div></details>';
    });
    return list.join("") || '<p class="settings-note">No subscriptions yet. Add a URL to start.</p>';
  }
  function settingsContent() {
    switch (settingsTab) {
      case "general":
        return settingCard("Appearance",
          selectField("fontSize","Text size",["100%","115%","130%","150%"],"",["100","115","130","150"]) +
          selectField("spacing","Spacing",["Compact","Comfortable","Roomy"],"",["compact","comfortable","roomy"]) +
          toggleField("reduceMotion","Reduce motion",options.reduceMotion) +
          '<button class="restore-size" data-action="reset-window">' + svgIcon("M3 5h18v14H3z M15 5v14",16) + 'Restore default layout · 908 × 760</button>') +
          settingCard("Server list",
          toggleField("simple","Simple server list",simple,"Choose Simple or Advanced for this session. XVPN starts in Quick.") +
          toggleField("showFlags","Country flags",options.showFlags) +
          toggleField("showSpeeds","Speed column",options.showSpeeds) +
          toggleField("favoritesFirst","Favorites first",options.favoritesFirst,"Prioritize starred servers within test results.")) +
          settingCard("Activity &amp; logs",
          toggleField("activity","Show activity panel",activityOpen) +
          toggleField("fullLog","Full log",state.fullLog,"Include diagnostics and raw traffic lines.") +
          selectField("activityLimit","History limit",null,"Recent entries per log type."));
      case "network":
        if (android) {
          const mob = state.mobile || {};
          return settingCard("Mobile &amp; Galaxy S24",
            '<div class="status-row"><span>Per-app bypass</span><span class="mobile-row-end"><span id="bypassCountCell" class="num muted">' + esc((mob.bypassCount || 0) + ' apps bypassed') + '</span> <button type="button" class="status-inline-btn" data-action="open-app-bypass">Choose apps</button></span></div>' +
            toggleField("meteredLatencyOnly", "Latency-only on mobile data", mob.meteredLatencyOnly !== false, "Skip 6 MB speed downloads on 5G/LTE while keeping full speed tests on Wi-Fi.") +
            '<div class="status-row"><span>Battery optimization</span><span id="batteryModeCell">' +
              (mob.batteryUnrestricted ? '<span class="status-ok">Unrestricted</span>' : '<span class="status-warn">Restricted</span> <button type="button" class="status-inline-btn" data-action="request-battery">Allow background</button>') +
            '</span></div>' +
            '<div class="preference-actions mobile-shortcuts">' +
              '<button type="button" class="btn-sec" data-action="request-add-tile">Add Top-Bar Tile</button>' +
              '<button type="button" class="btn-sec" data-action="request-pin-widget">Pin Home Widget</button>' +
            '</div>') +
            settingCard("Server visibility",
            toggleField("hideNoTls","Hide unencrypted servers",state.hideNoTls,"Filters the list only. " + getNoTlsCount() + " profiles without encryption.")) +
            settingCard("Runtime",
            '<div class="status-row"><span>Network</span><span id="networkMeteredCell">' + (mob.isMetered ? 'Mobile / Metered' : 'Unmetered / Wi-Fi') + '</span></div>' +
            '<div class="status-row"><span>Blocked requests</span><span id="blockedEgressCount" class="num">0</span></div>');
        }
        return settingCard("Traffic capture",
          (mac ? '<p class="settings-note">Use SOCKS5 in individual apps or enable System Proxy for apps that follow macOS settings.</p>' : toggleField("tunEnabled","Tunnel Entire System",state.tunEnabled,linux ?
            "Route system traffic through XVPN. Authorize the network helper when connecting." :
            "Route device traffic through the virtual adapter.")) +
          (linux ? '<p class="settings-note">One-time setup from your extracted XVPN folder</p>' +
            '<code class="selectable tun-install">sudo install -D -o root -g root -m 0755 xvpn-tun /usr/local/libexec/xvpn-tun</code>' +
            '<p class="settings-note">With the tunnel off, configure apps to use SOCKS5 at 127.0.0.1 on the port below.</p>' : "") +
          (systemProxy ? toggleField("sysProxyEnabled","System Proxy",state.sysProxyEnabled,
            mac ? "Uses SOCKS on your current network service. Requires permission to change network settings." : linux ? "For apps using GNOME proxy settings." : "For apps using Windows proxy settings.") : "") +
          '<label class="preference">' + settingLabel("Local proxy port","127.0.0.1 · 1 to " + maxLocalPort) +
          '<input class="inp num" id="localPort" type="number" step="1" min="1" max="' + maxLocalPort + '" data-setting="localPort" value="' +
          state.localPort + '"></label>') +
          settingCard("Server visibility",
          toggleField("hideNoTls","Hide unencrypted servers",state.hideNoTls,"Filters the list only. " + getNoTlsCount() + " profiles without encryption.")) +
          settingCard("Runtime",
          (unix ? "" : '<div class="status-row"><span>Administrator</span><span id="adminModeCell"></span></div>') +
          '<div class="status-row"><span>Blocked requests</span><span id="blockedEgressCount" class="num">0</span></div>' +
          '<p class="settings-note">Disconnect before changing the local proxy port.</p>');
      case "routing":
        return settingCard("Default route",'<div class="routing-list" id="routingList"></div>') +
          settingCard('Domain rules <span class="badge" id="overridesCount"></span>',
          '<p class="settings-note">Choose a route for an exact domain. These rules take priority over the default route.</p>' +
          '<form class="preference-actions" id="addRule"><input class="inp" id="ruleHost" aria-label="Domain" maxlength="253" placeholder="example.com" autocomplete="off" required>' +
          '<select class="inp" id="ruleTarget" aria-label="Route"><option value="proxy">VPN</option><option value="direct">Direct</option></select>' +
          '<button class="btn-sec" type="submit">Add</button></form><div id="overridesList"></div>');
      case "testing":
        return settingCard("Automatic testing",
          toggleField("refreshStale","Refresh saved rankings",options.refreshStale,"In Quick, refresh once while connected if results are at least 24 hours old or undated. Uses bandwidth and keeps your current connection.") +
          toggleField("autoBest","Auto-switch",state.autoBestEnabled,"Check while connected. If two checks at least 30 seconds apart fail or take 350 ms or more, switch only to a higher-scoring server at 200 ms or less.") +
          selectField("interval","Check connection every",choices.interval.map(v => v + " min")) +
          selectField("minGain","Minimum gain",["20 points","30 points","40 points","50 points"],"Minimum improvement in server score.") +
          selectField("maxDelay","Delay limit",["No limit","100 ms","200 ms","500 ms"],"Applies to automatic selection only.")) +
          settingCard("Ranking",
          selectField("speedWeight","Speed weight",choices.speedWeight.map(v => v + "%")) +
          '<p class="weight-note" id="weightNote"></p>' +
          selectField("testBatch","Latency batch",null,"Latency tests per batch. Up to 12 fast servers get a speed test.") +
          '<button class="btn-primary" data-action="test-now">Test &amp; view results</button>');
      case "sources":
        return settingCard("Import",
          '<button class="btn-primary" data-action="add-links">Add subscription or connection</button>' +
          (android ? '<div class="preference-actions mobile-import-actions">' +
            '<button type="button" class="btn-sec" data-action="import-v2rayng-zip">Import v2rayNG backup (.zip)</button>' +
            '<button type="button" class="btn-sec" data-action="paste-clipboard">Paste from clipboard</button>' +
            '<button type="button" class="btn-sec" data-action="import-qr-image">Import QR image</button>' +
          '</div>' : toggleField("pasteImport","Quick paste",options.pasteImport,"Press " + shortcut + "V outside text fields to add links and refresh.")) +
          '<p class="settings-note">Subscriptions refresh as soon as you add them. Only use links from providers you trust.</p><div id="sourceStatus" class="source-status" role="status"></div>') +
          settingCard("Subscriptions · " + state.subscriptions.length, sourceList()) +
          settingCard("Manual connections",'<p class="settings-note">' +
          state.servers.filter(s => !s.subId).length + (android ? ' added directly.' : ' added directly. Select a server on Home and press Delete to remove it.') + '</p>');
      case "about":
        return '<section class="set-card about-card">' +
          '<div class="about-brand">' + svgIcon("M12 2 3 5v6q0 7 9 11 9-4 9-11V5z M9 8l6 6M15 8l-6 6",44) +
          '<div><h2>XVPN <span id="aboutVersion" class="num">' + esc(state.version) + '</span></h2>' +
          '<p>Created by <strong>Mohammad Kani</strong></p></div></div>' +
          '<p>A ' + (android ? "Android" : mac ? "macOS" : linux ? "Linux" : "Windows") + ' client for managing VPN connections. Compare servers, choose how apps connect and track live traffic.</p>' +
          '<a class="about-project" href="https://github.com/xenOIvan/XVPN" target="_blank" rel="noopener noreferrer">' +
          '<span>View project on GitHub<small class="selectable">github.com/xenOIvan/XVPN</small></span>' +
          svgIcon("M14 4h6v6M20 4 9 15M10 5H5a1 1 0 0 0-1 1v13a1 1 0 0 0 1 1h13a1 1 0 0 0 1-1v-5",18) + '</a>' +
          '<p class="about-credits">XVPN uses code from <strong>v2rayN</strong> and runs connections through <strong>Xray-core</strong>.</p>' +
          '</section>';
      case "backup":
        return settingCard("Save configuration",
          '<p class="settings-note">Save settings, subscriptions, server profiles, favorites and routing rules together.</p>' +
          '<p class="privacy-note">' + (android ? 'Backups contain server credentials. Keep exported files private.' : 'Windows protects the .xvpn file for your account on this PC. Keep it private.') + '</p>' +
          '<button class="btn-primary" data-action="save-config">Save configuration…</button>') +
          settingCard("Restore configuration",
          '<p class="settings-note">' + (android ? 'Pick an XVPN backup file to restore your setup, or import a v2rayNG .zip backup from Settings → Sources.' : 'Review the contents before replacing your setup. After confirmation XVPN closes. Open it again to apply the backup.') + '</p>' +
          '<button class="btn-sec" data-action="load-config">Load configuration…</button>' +
          '<div id="backupStatus" role="status"></div>');
    }
  }

  function buildSettingsShell() {
    return '<div class="settings-head"><button type="button" class="back-btn" data-action="close-settings">' +
      svgIcon(ICON_BACK, 13) + ' Back</button><b>Settings</b><span class="grow"></span>' + windowControls() + '</div>' +
      '<div class="preference-tabs" role="tablist" aria-label="Settings sections">' +
      preferenceTabs.map(([key,label,icon]) => '<button role="tab" id="tab-' + key + '" aria-selected="' +
        (settingsTab===key) + '" aria-controls="preferences" tabindex="' + (settingsTab===key?0:-1) + '" data-action="settings-tab" data-tab="' +
        key + '">' + svgIcon(icon,16) + label + '</button>').join("") + '</div>' +
      '<div id="toastHost" class="toast-host" role="status"></div>' +
      '<div class="settings-body" id="preferences" role="tabpanel" aria-labelledby="tab-' + settingsTab + '">' +
      settingsContent() + '</div><div class="app-footer" id="appFooter"></div>';
  }

  function updateWeightNote() {
    const note = byId("weightNote");
    if (note) note.textContent = options.speedWeight + "% download speed · " + (100-options.speedWeight) + "% low delay";
  }

  const options = {
    interval:10, speedWeight:55, minGain:20, testBatch:12, maxDelay:0, showFlags:true,
    favoritesFirst:false, reduceMotion:false, pasteImport:true, showSpeeds:true, activityLimit:150, refreshStale:true
  };
  const choices = {
    interval:[5,10,15,30,60], speedWeight:[0,25,55,75,100], minGain:[20,30,40,50],
    testBatch:[6,12,24,48], maxDelay:[0,100,200,500], activityLimit:[50,100,150,300]
  };
  const testKeys = ["interval","speedWeight","minGain","maxDelay","testBatch"];
  const displayKeys = ["refreshStale","showFlags","favoritesFirst","reduceMotion","pasteImport","showSpeeds","activityLimit"];
  let maxLocalPort, beforeImport, paintRequested = false;
  let settingsTab = "general", sourceBusy = false, sourceSignature = "", lastDisplay = "";

  function saveDisplay() {
    const {fontSize,spacing,fullLog,sortBy,onlyWorking,logFilter} = state;
    const display = {fontSize,spacing,simple,activityOpen,fullLog,sortBy,onlyWorking,
      destinationSort:byId("destSort").value,routeFilter,logFilter,srvGroup:state.srvGroup};
    for (const key of displayKeys) display[key] = options[key];
    const json = JSON.stringify(display);
    if (json !== lastDisplay) {
      lastDisplay = json;
      post({cmd:"setDisplayOptions",options:display});
    }
  }

  function loadDisplay(display) {
    if (!display) return saveDisplay();
    for (const key of displayKeys) options[key] = display[key];
    for (const key of ["fontSize","spacing","fullLog","sortBy","onlyWorking","logFilter"]) state[key] = display[key];
    state.srvGroup = display.srvGroup || "";
    simple = display.simple;
    activityOpen = display.activityOpen;
    routeFilter = display.routeFilter;
    byId("destSort").value = display.destinationSort;
    applyAppearance();
    mountView();
    renderMonitor();
  }

  function changePreference(input) {
    const key = input.dataset.setting;
    const value = input.type === "checkbox" ? input.checked : input.value;
    if (key === "fontSize" || key === "spacing") {
      state[key] = value;
      prefs.write(key,value);
    } else if (key === "simple") {
      godMode = false;
      simple = value;
      prefs.write("mode",simple ? "simple" : "advanced");
      if (simple) state.sortBy = "score";
    } else if (key === "activity") {
      activityOpen = value;
      prefs.write("activity",value);
      post({cmd:"setActivityPanel",enabled:value});
    } else if (key === "fullLog") {
      state.fullLog = value;
    } else if (key === "autoBest") {
      return post({cmd:"setAutoBest",enabled:value});
    } else if (key === "localPort") {
      if (!value || !input.validity.valid || !Number.isInteger(Number(value))) {
        input.value = state.localPort;
        return showToast("Enter a port between 1 and " + maxLocalPort + ".", "warn");
      }
      return post({cmd:"setLocalPort",port:Number(value)});
    } else if (key === "hideNoTls") {
      return post({cmd:"setHideNoTls",hide:value});
    } else if (key === "meteredLatencyOnly") {
      state.mobile = Object.assign({}, state.mobile, { meteredLatencyOnly: value });
      return post({cmd:"setMeteredLatencyOnly",enabled:value});
    } else if (key === "tunEnabled" || key === "sysProxyEnabled") {
      if (!unix && key==="tunEnabled" && value && !state.isAdmin) {
        input.checked = false;
        return showToast("Use Restart as Admin below before enabling TUN.", "warn");
      }
      return post({cmd:key==="tunEnabled" ? "setTunMode":"setSysProxy",enabled:value});
    } else if (testKeys.includes(key)) {
      options[key] = Number(value);
      updateWeightNote();
      return post({cmd:"setTestOptions",options:Object.fromEntries(testKeys.map(k=>[k,options[k]]))});
    } else if (displayKeys.includes(key)) {
      options[key] = choices[key] ? Number(value) : value;
      if (key === "showSpeeds" && !value && state.sortBy==="speed") state.sortBy = "score";
      if (key === "activityLimit") { trimFeed(); frozen = null; renderMonitor(); }
    }
    applyAppearance();
    saveDisplay();
  }

  function syncNetwork(busy) {
    if (android) {
      const hideField = document.querySelector('[data-setting="hideNoTls"]');
      if (hideField) hideField.checked = state.hideNoTls;
      const m = state.mobile || {};
      const mField = document.querySelector('[data-setting="meteredLatencyOnly"]');
      if (mField) mField.checked = m.meteredLatencyOnly !== false;
      const bCount = byId("bypassCountCell");
      if (bCount) bCount.textContent = (m.bypassCount || 0) + " apps bypassed";
      const bat = byId("batteryModeCell");
      if (bat) bat.innerHTML = m.batteryUnrestricted
        ? '<span class="status-ok">Unrestricted</span>'
        : '<span class="status-warn">Restricted</span> <button type="button" class="status-inline-btn" data-action="request-battery">Allow background</button>';
      const net = byId("networkMeteredCell");
      if (net) net.textContent = m.isMetered ? "Mobile / Metered" : "Unmetered / Wi-Fi";
      return;
    }
    for (const key of ["tunEnabled","sysProxyEnabled","hideNoTls"])
    {
      const field = document.querySelector('[data-setting="'+key+'"]');
      if (field) field.checked = state[key];
    }
    const port = byId("localPort");
    port.disabled = busy || state.connected;
    if (port!==document.activeElement) port.value = state.localPort;
  }

  function syncTesting(busy) {
    document.querySelector("[data-setting=autoBest]").checked = state.autoBestEnabled;
    for (const key of testKeys) {
      const input = byId(key);
      input.value = options[key];
      input.disabled = busy;
    }
    document.querySelector("[data-action=test-now]").disabled = busy;
    updateWeightNote();
  }

  function syncPreferenceControls() {
    const busy = state.jobActive || state.connecting || state.cleanupPending || sourceBusy;
    const add = document.querySelector("[data-action=add-links]");
    if (add) add.disabled = busy;
    if (state.view !== "settings") return;
    switch (settingsTab) {
      case "network": syncNetwork(busy); break;
      case "testing": syncTesting(busy); break;
      case "sources":
        for (const button of document.querySelectorAll(".feed-body button")) button.disabled = busy;
        byId("sourceStatus").textContent = sourceBusy ? "Updating sources…" : "";
        break;
      case "backup":
        document.querySelector("[data-action=save-config]").disabled = busy;
        document.querySelector("[data-action=load-config]").disabled = busy || state.connected;
        byId("backupStatus").textContent = busy ? "Wait for the current operation to finish." :
          state.connected ? "Disconnect before restoring a backup." : "";
        break;
    }
  }

  function reportSourceWarning(message) {
    if (byId("pasteDialog").open) {
      byId("pasteError").textContent = message;
      recordNotice(message, "warn");
    } else showToast(message, "warn");
  }

  function sourceCommand(message) {
    if (sourceBusy || state.jobActive || state.connecting || state.cleanupPending) {
      reportSourceWarning("Wait for the current operation to finish and try again.");
      return;
    }
    if (message.cmd==="importLinks") {
      beforeImport = {servers:new Set(state.serverMap.keys()), sources:new Set(state.subscriptions.map(s=>s.id))};
    }
    sourceBusy = true;
    byId("pasteDialog").close();
    syncPreferenceControls();
    showToast("Updating sources…","info");
    post(message);
  }

  function importLinks(text) {
    if (!text.trim() || text.length > 1024*1024 || text.includes("\0")) {
      reportSourceWarning("Paste subscription or server links, up to 1 MB.");
      return;
    }
    sourceCommand({cmd:"importLinks",text});
  }

  function revealImport() {
    if (!beforeImport) return;
    const added = state.servers.filter(s=>!beforeImport.servers.has(s.indexId));
    const newSource = state.subscriptions.find(s=>!beforeImport.sources.has(s.id));
    beforeImport = null;
    if (!added.length && !newSource) return;

    const first = added.find(s=>!state.hideNoTls || s.encrypted);
    if (first) {
      state.srvQuery = state.srvGroup = "";
      state.onlyWorking = false;
      if (godMode && state.view === "home") { godMode = false; simple = true; }
      state.selectedId = first.indexId;
      state.logWindow = false;
      saveDisplay();
    }
    if (state.view === "settings") settingsTab = "sources";
    mountView();
    if (newSource) {
      const row = Array.from(document.querySelectorAll("[data-source]")).find(el=>el.dataset.source===newSource.id);
      if (row) { row.open = true; row.scrollIntoView({block:"nearest"}); }
    }
    byId("srvList")?.querySelector(".selected-srv")?.scrollIntoView({block:"center"});
    if (state.hideNoTls && added.some(s=>!s.encrypted))
      showToast("Unencrypted servers were added but are hidden. See Settings → Network.","warn");
  }

  function manageSource(btn) {
    const row = btn.closest("[data-source]");
    const id = row.dataset.source;
    switch (btn.dataset.action) {
      case "remove-source": case "keep-source":
        row.querySelector(".feed-confirm").hidden = btn.dataset.action === "keep-source";
        break;
      case "confirm-remove": sourceCommand({cmd:"removeSource",id}); break;
      case "refresh-source": sourceCommand({cmd:"refreshSource",id}); break;
      case "rename-source": {
        const name = row.querySelector("[data-source-name]").value.trim();
        if (!name || name.includes("://")) return showToast("Use a short name without links.", "warn");
        sourceCommand({cmd:"renameSource",id,name});
        break;
      }
    }
  }

  function bindPreferences() {
    const dialog = byId("pasteDialog");
    dialog.addEventListener("close",() => {
      byId("pasteText").value = "";
      byId("pasteError").textContent = "";
    });
    document.addEventListener("paste",ev => {
      if (!options.pasteImport || frame.hidden || dialog.open || ev.defaultPrevented ||
          ev.target.closest?.('input,textarea,select,[contenteditable]') || document.querySelector("dialog[open]")) return;
      const text = ev.clipboardData?.getData("text/plain");
      if (text) { ev.preventDefault(); importLinks(text); }
    });
    frame.addEventListener("change",ev => {
      if (ev.target.matches("[data-setting]")) changePreference(ev.target);
    });
    frame.addEventListener("submit",ev => {
      if (ev.target.closest("#pasteDialog")) {
        ev.preventDefault();
        importLinks(byId("pasteText").value);
      } else if (ev.target.id === "addRule") {
        ev.preventDefault();
        const host = normalizeHost(byId("ruleHost").value);
        if (!host || !host.split(".").every(part => /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(part)))
          return showToast("Enter a domain such as example.com.","warn");
        post({cmd:"addTrafficOverride",host,target:byId("ruleTarget").value});
        byId("ruleHost").value = "";

      }
    });
    frame.addEventListener("keydown",ev => {
      if (!ev.target.matches("[data-tab]")) return;
      const tabs = Array.from(frame.querySelectorAll("[data-tab]"));
      const n = tabs.indexOf(ev.target);
      const columns = tabs.findIndex(t => t.offsetTop !== tabs[0].offsetTop);
      const vertical = columns < 0 ? null : (n < columns ? Math.min(n + columns, tabs.length - 1) : n - columns);
      const to = {ArrowLeft:n-1, ArrowRight:n+1, ArrowUp:vertical ?? n-1, ArrowDown:vertical ?? n+1, Home:0, End:tabs.length-1}[ev.key];
      if (to == null) return;
      ev.preventDefault();
      tabs[(to+tabs.length)%tabs.length].click();
    });
    frame.addEventListener("click",ev => {
      const btn = ev.target.closest("[data-action]");
      if (!btn || btn.disabled) return;
      switch (btn.dataset.action) {
        case "settings-tab":
          if (settingsTab !== btn.dataset.tab) {
            settingsTab = btn.dataset.tab;
            mountView();
            byId("tab-" + settingsTab).focus({preventScroll:true});
          }
          break;
        case "reset-window":
          activityOpen = true;
          prefs.write("activity",true);
          saveDisplay();
          post({cmd:"resetWindow"});
          state.view = "home";
          mountView();
          break;
        case "test-now":
          godMode = false;
          state.view = "home";
          mountView();
          byId("updateAllBtn").click();
          break;
        case "save-config": saveDisplay(); post({cmd:"saveConfig"}); break;
        case "load-config": post({cmd:"loadConfig"}); break;
        case "import-v2rayng-zip": post({cmd:"importV2rayNgZip"}); break;
        case "paste-clipboard": post({cmd:"pasteClipboard"}); break;
        case "import-qr-image": post({cmd:"importQrImage"}); break;
        case "open-app-bypass": post({cmd:"openAppBypass"}); break;
        case "request-battery": post({cmd:"requestBattery"}); break;
        case "request-add-tile": post({cmd:"requestAddTile"}); break;
        case "request-pin-widget": post({cmd:"requestPinWidget"}); break;
        case "add-links": dialog.showModal(); break;
        case "cancel-paste": dialog.close(); break;
        case "rename-source": case "refresh-source": case "remove-source":
        case "confirm-remove": case "keep-source": manageSource(btn); break;
      }
    });
  }

  function mountView() {
    const app = document.getElementById("app");
    if (!app) return;
    state.subSelectSig = "";
    byId("windowActions")?.remove();
    app.innerHTML = state.view === "settings" ? buildSettingsShell() : buildHomeShell();
    updateMaximizeButton();
    syncWindowStateClasses();
    updateToast();
    updateFooter();
    if (state.view === "settings") {
      updateSettingsView();
    } else {
      bindHomeInputs();
      updateHero();
      updateBanners();
      updateSwitches();
      updateJobSection();
      updateSubSelect(false);
      updateSortHeaders();
      const workingBtn = document.getElementById("workingBtn");
      if (workingBtn) workingBtn.classList.toggle("active", state.onlyWorking);
      updateServerList(false);
      updateTrafficBarState();
      updateTrafficUI(true, false);
    }
  }

  function bindHomeInputs() {
    const srvSearch = document.getElementById("srvSearch");
    if (srvSearch) {
      srvSearch.addEventListener("input", function () {
        state.srvQuery = srvSearch.value;
        updateServerList(false);
      });
    }
    const srvGroup = document.getElementById("srvGroup");
    if (srvGroup) {
      srvGroup.addEventListener("change", function () {
        state.srvGroup = srvGroup.value;
        saveDisplay();
        updateServerList(false);
      });
    }
  }

  /* ─── Targeted DOM Updaters ─── */
  function applyAppearance() {
    document.documentElement.dataset.fontSize = state.fontSize;
    document.documentElement.dataset.spacing = state.spacing;
    document.documentElement.classList.toggle("no-flags", !options.showFlags);
    document.documentElement.classList.toggle("no-speeds", !options.showSpeeds);
    document.documentElement.classList.toggle("still", options.reduceMotion);
  }

  function toggleLogWindow() {
    state.logWindow = !state.logWindow;
    if (android && godMode) mountView();
    else syncWindowStateClasses();
    const app = document.getElementById("app");
    app.scrollTop = 0;
    updateTrafficUI(true,false);
    app.querySelector(state.logWindow ? ".log-back" : android && godMode ? ".daily-log" : ".expand-log")
      ?.focus({preventScroll:true});
  }

  function syncWindowStateClasses() {
    const app = document.getElementById("app");
    if (!app) return;
    let cls = "app-window";
    if (state.logWindow && state.view === "home") cls += " log-window";
    if (state.cleanupPending) cls += " cleanup";
    else if (state.connecting) cls += " connecting";
    else if (!state.connected) cls += " off";
    app.className = cls;
    syncPanes();
  }

  function updateHero() {
    syncWindowStateClasses();
    if (godMode) { updateDailySummary(); drawDailyChart(); }
    else if (byId("activeName")) byId("activeName").textContent = state.serverMap.get(state.activeIndexId)?.remarks || "Choose a server";
    const powerBtn = document.getElementById("powerBtn");
    const spinner = document.getElementById("powerSpinner");
    const statusText = document.getElementById("statusText");
    const clock = document.getElementById("clock");
    const heroPort = document.getElementById("heroPort");
    const downSpeed = document.getElementById("downSpeed");
    const upSpeed = document.getElementById("upSpeed");

    if (powerBtn) {
      const lbl = state.cleanupPending ? "Retry disconnect" : state.connecting ? "Cancel connecting" :
        state.connected ? "Disconnect" : godMode && !dailyServer() ? (state.servers.length ? "Choose a server" : "Add a connection") : "Connect";
      powerBtn.setAttribute("aria-label", lbl);
      powerBtn.setAttribute("title", lbl);
    }
    if (spinner) {
      spinner.hidden = !state.connecting;
    }
    if (statusText) {
      const mark = state.cleanupPending ? "M12 7v5m0 3v.1" : state.connecting ? "M8 11h.1m3.9 0h.1m3.9 0h.1"
        : state.connected ? "M8 11l3 3 5-6" : "M9 8l6 6M15 8l-6 6";
      const path = byId("statusMark");
      if (path.getAttribute("d") !== mark) path.setAttribute("d", mark);
      const label = state.cleanupPending ? "Cleanup incomplete" : state.connecting ? "Connecting…" : (state.connected ? "Connected" : "Disconnected");
      if (statusText.textContent !== label) statusText.textContent = label;
    }
    if (clock) {
      clock.textContent = state.cleanupPending ? "Press power to retry disconnect" : state.connecting
        ? (unix && !state.tunEnabled ? "Starting proxy…" : "Establishing tunnel…")
        : (state.connected ? fmtTime(state.sessionSeconds) : unix && !state.tunEnabled ? "Proxy stopped" : "Tunnel stopped");
    }
    if (heroPort) {
      heroPort.textContent = "· Port " + state.localPort;
    }
    if (downSpeed) {
      downSpeed.textContent = "↓ " + fmtRate(state.dlMBps) + " MB/s";
    }
    if (upSpeed) {
      upSpeed.textContent = "↑ " + fmtRate(state.ulMBps) + " MB/s";
    }
  }

  function updateBanners() {
    const host = document.getElementById("bannerHost");
    if (host) host.innerHTML = renderBannersHtml();
  }

  function updateToast() {
    const host = document.getElementById("toastHost");
    if (host) host.innerHTML = renderToastHtml();
  }

  function showToast(message, level) {
    state.toast = String(message || "");
    state.toastLevel = toastLevelClass(level);
    state.toastLogId = recordNotice(state.toast, state.toastLevel);
    if (state.toastTimer) clearTimeout(state.toastTimer);
    updateToast();
    if (!state.toast) return;
    const dur = (state.toastLevel === "error" || state.toastLevel === "warn") ? 4800 : 3200;
    state.toastTimer = setTimeout(function () {
      state.toast = "";
      state.toastTimer = null;
      updateToast();
    }, dur);
  }

  let noticeSequence = 0;
  function recordNotice(message, level) {
    if (!message) return "";
    const time = new Date().toTimeString().slice(0, 8);
    const category = level === "error" ? "Error" : level === "warn" ? "Warning" : "Notice";
    const existing = state.traffic.find(ev => ev.category === "Error" && ev.time === time &&
      (ev.errorDetail === message || ev.errorDetail.startsWith(message + "\n")));
    if (existing) return existing.id;
    const id = "notice-" + ++noticeSequence;
    state.notices.unshift({ id, time, category, host: "XVPN", errorDetail: message });
    if (state.notices.length > 100) delete state.openLogIds[state.notices.pop().id];
    if (state.view === "home" && (!godMode && !simple || state.logWindow)) updateTrafficUI(false, true);
    return id;
  }

  function updateSwitches() {
    const endpoint = byId("linuxEndpoint");
    if (endpoint) endpoint.textContent = "127.0.0.1:" + state.localPort;
    const tun = document.getElementById("tunSwitch");
    if (tun) {
      tun.setAttribute("aria-pressed", state.tunEnabled ? "true" : "false");
      if (linux) tun.disabled = state.connecting;
    }
    const proxy = document.getElementById("proxySwitch");
    if (proxy) proxy.setAttribute("aria-pressed", state.sysProxyEnabled ? "true" : "false");
    const portLbl = document.getElementById("proxyPortLabel");
    if (portLbl) portLbl.textContent = (godMode ? (state.sysProxyEnabled ? "On · " : "Off · ") : ":") + state.localPort;
    if (tun) tun.querySelector("small").textContent = linux ?
      (!state.tunEnabled ? "Off" : state.connecting ? "Starting…" : state.connected ? "On · xvpn0" : "On next connect") :
      godMode ? (state.tunEnabled ? "On" : "Off") : "xray_tun";
  }

  function updateJobSection() {
    updateDailySummary();
    updateDailyChoices();
    const btn = document.getElementById("updateAllBtn");
    if (btn) btn.disabled = !!state.jobActive;
    syncPreferenceControls();
    updateAutoSwitch();
    const barHost = document.getElementById("jobBarHost");
    if (barHost) {
      if (!state.jobActive) {
        barHost.innerHTML = "";
      } else if (!document.getElementById("jobProgress")) {
        barHost.innerHTML = renderJobBarHtml();
      } else {
        const pct = Math.max(0, Math.min(100, Math.round(toFiniteNum(state.jobPercent, 0))));
        const lbl = document.getElementById("jobLabel");
        const pctEl = document.getElementById("jobPct");
        const prg = document.getElementById("jobProgress");
        if (lbl) lbl.textContent = state.jobLabel || "Working…";
        if (pctEl) pctEl.textContent = pct + "%";
        if (prg) prg.value = pct;
      }
    }
    if (state.jobActive && byId("jobWorking")) {
      const working = workingResults();
      const best = working[0];
      byId("jobWorking").textContent = working.length + " working";
      byId("jobBest").textContent = best ? "Best so far · " + best.remarks : "Waiting for results";
    }
    const repHost = document.getElementById("jobReportHost");
    if (repHost) repHost.innerHTML = state.jobActive ? "" : renderJobReportHtml();
  }

  function updateSubSelect(skipIfFocused) {
    const sel = document.getElementById("srvGroup");
    if (!sel) return;
    if (skipIfFocused && document.activeElement === sel) return;
    const sig = state.servers.length + "|" + state.srvGroup + "|" + state.subscriptions.map(function (s) {
      return s.id + ":" + s.remarks + ":" + s.count;
    }).join(",");
    if (sig === state.subSelectSig) return;
    state.subSelectSig = sig;
    sel.innerHTML = renderSubOptionsHtml();
  }

  function updateSortHeaders() {
    const msBtn = document.getElementById("sortMsBtn");
    const spBtn = document.getElementById("sortSpBtn");
    const scBtn = document.getElementById("sortScBtn");
    if (msBtn) {
      msBtn.classList.toggle("sort-on", state.sortBy === "ms");
      msBtn.textContent = "Delay" + (state.sortBy === "ms" ? " ↑" : "");
    }
    if (spBtn) {
      spBtn.classList.toggle("sort-on", state.sortBy === "speed");
      spBtn.textContent = "Speed" + (state.sortBy === "speed" ? " ↓" : "");
    }
    if (scBtn) {
      scBtn.classList.toggle("sort-on", state.sortBy === "score");
      scBtn.textContent = "Score" + (state.sortBy === "score" ? " ↓" : "");
    }
  }

  function updateServerList(preserveScroll) {
    if (godMode && !state.logWindow) return;
    const listEl = document.getElementById("srvList");
    const cntEl = document.getElementById("srvCount");
    const filtered = getFilteredServers();
    if (!filtered.some(s => s.indexId === state.selectedId)) state.selectedId = "";
    if (cntEl) cntEl.textContent = String(filtered.length);
    if (!listEl) return;
    const activeEl = document.activeElement;
    let focusSrvId = "";
    let focusAction = "";
    if (activeEl && listEl.contains(activeEl)) {
      const row = activeEl.closest(".srv-row");
      if (row && row.dataset && row.dataset.srvId) focusSrvId = row.dataset.srvId;
      if (activeEl.dataset && activeEl.dataset.action) focusAction = activeEl.dataset.action;
    }
    const prevTop = listEl.scrollTop;
    if (!filtered.length) {
      const empty = state.jobActive && state.onlyWorking ? "Waiting for working servers…" :
        state.servers.length ? "No matching servers. Try clearing filters." : "No servers loaded yet.";
      listEl.innerHTML = '<div class="empty">' + empty + '</div>';
    } else {
      listEl.innerHTML = filtered.map(renderServerRowHtml).join("");
    }
    listEl.scrollTop = preserveScroll ? prevTop : 0;
    if (focusSrvId) {
      const rows = listEl.querySelectorAll(".srv-row");
      for (let i = 0; i < rows.length; i++) {
        if (rows[i].dataset.srvId === focusSrvId) {
          const target = focusAction
            ? rows[i].querySelector('[data-action="' + focusAction + '"]')
            : rows[i].querySelector("button");
          if (target && typeof target.focus === "function") target.focus({ preventScroll: true });
          break;
        }
      }
    }
  }

  let holdRankingUntil = 0;
  function scheduleServerListRefresh() {
    if (state.metricRafId) return;
    state.metricRafId = window.requestAnimationFrame(function () {
      state.metricRafId = 0;
      if (state.view !== "home") return;
      if (performance.now() < holdRankingUntil) {
        state.metricRafId = setTimeout(() => {
          state.metricRafId = 0;
          scheduleServerListRefresh();
        }, holdRankingUntil - performance.now());
        return;
      }
      updateJobSection();
      updateServerList(true);
    });
  }

  function updateTrafficBarState() {
    const full = document.querySelector(".full-log-switch");
    if (full) full.setAttribute("aria-checked", String(state.fullLog));
    const feed = document.getElementById("logFeed");
    if (feed) feed.classList.toggle("full-log", state.fullLog);
    const dot = document.getElementById("liveDot");
    if (dot) dot.classList.toggle("idle", state.logPaused || !state.connected);
    const pauseBtn = document.getElementById("pauseLogBtn");
    if (pauseBtn) pauseBtn.textContent = state.logPaused ? "Resume" : "Pause";
  }

  function updateTrafficCounts() {
    const tabs = document.getElementById("logTabs");
    if (tabs) tabs.innerHTML = renderLogTabsHtml();
  }

  function updateTrafficUI(forceFeed, preserveScroll) {
    if (godMode && !state.logWindow) return;
    updateTrafficCounts();
    const feed = document.getElementById("logFeed");
    if (!feed) return;
    if (!forceFeed && (state.logPaused || feed.scrollTop > 8)) return;
    const prevTop = feed.scrollTop;
    feed.innerHTML = renderLogFeedHtml();
    feed.scrollTop = preserveScroll ? prevTop : 0;
  }

  function updateFooter() {
    if (byId("aboutVersion")) byId("aboutVersion").textContent = state.version;
    const version = document.getElementById("appVersion");
    if (version) version.textContent = state.version;
    const dl = document.getElementById("footerDl");
    if (dl) dl.textContent = fmtRate(state.dlMBps);
    const ul = document.getElementById("footerUl");
    if (ul) ul.textContent = fmtRate(state.ulMBps);
    const port = document.getElementById("footerPort");
    if (port) port.textContent = "127.0.0.1:" + state.localPort;
    if (!dl || !ul || !port) {
      const footer = document.getElementById("appFooter");
      if (footer) footer.innerHTML = renderFooterInnerHtml();
    }
  }

  function updateSettingsSecurity() {
    const blk = document.getElementById("blockedEgressCount");
    if (blk) blk.textContent = String(Math.max(0, Math.floor(toFiniteNum(state.blockedEgressCount, 0))));
    const adm = document.getElementById("adminModeCell");
    if (adm) {
      adm.innerHTML = state.isAdmin
        ? '<span class="status-ok">Yes</span>'
        : '<span class="status-warn">No</span> <button type="button" class="status-inline-btn" data-action="restart-as-admin">Restart as Admin</button>';
    }
  }

  function updateSettingsOverrides() {
    const keys = Object.keys(state.overrides);
    const cnt = document.getElementById("overridesCount");
    if (cnt) cnt.textContent = String(keys.length);
    const list = document.getElementById("overridesList");
    if (list) list.innerHTML = renderOverridesListHtml();
  }

  function updateSettingsView() {
    if (settingsTab==="sources") {
      const signature = JSON.stringify([state.subscriptions,state.servers.length]);
      if (signature !== sourceSignature) {
        sourceSignature = signature;
        const panel = byId("preferences");
        const top = panel.scrollTop;
        const expanded = new Set(Array.from(panel.querySelectorAll("details[open]"),row=>row.dataset.source));
        panel.innerHTML = settingsContent();
        for (const row of panel.querySelectorAll("details")) row.open = expanded.has(row.dataset.source);
        panel.scrollTop = top;
      }
    }
    syncPreferenceControls();
    const routingList = document.getElementById("routingList");
    if (routingList) routingList.innerHTML = renderRoutingListHtml();
    updateSettingsOverrides();
    updateSettingsSecurity();
  }

  /* ─── Host Message Handlers ─── */
  let refreshedThisLaunch = false;
  function refreshStaleRanking() {
    if (!godMode || refreshedThisLaunch || !state.connected || state.connecting || state.cleanupPending ||
        !options.refreshStale || !state.servers.length || state.jobActive || sourceBusy ||
        Date.now() - state.lastTestUnixMs < 86400000) return;
    refreshedThisLaunch = true;
    post({cmd:"refreshCachedRanking"});
  }

  function applySnapshot(d) {
    if (d.lastTestUnixMs !== undefined) state.lastTestUnixMs = Number(d.lastTestUnixMs) || 0;
    if (d.bestIndexId !== undefined) state.bestIndexId = d.bestIndexId || "";
    state.connected = !!d.connected;
    state.connecting = !!d.connecting;
    state.cleanupPending = !!d.cleanupPending;
    if (d.activeIndexId !== undefined) state.activeIndexId = String(d.activeIndexId || "");
    if (d.sessionSeconds !== undefined) state.sessionSeconds = Math.max(0, toFiniteNum(d.sessionSeconds, 0));
    if (d.dlMBps !== undefined) state.dlMBps = Math.max(0, toFiniteNum(d.dlMBps, 0));
    if (d.ulMBps !== undefined) state.ulMBps = Math.max(0, toFiniteNum(d.ulMBps, 0));
    if (d.localPort !== undefined) state.localPort = Math.max(1, Math.floor(toFiniteNum(d.localPort, 10808)));
    if (d.tunEnabled !== undefined) state.tunEnabled = !!d.tunEnabled;
    if (d.sysProxyEnabled !== undefined) state.sysProxyEnabled = !!d.sysProxyEnabled;
    if (d.isAdmin !== undefined) {
      state.isAdmin = !!d.isAdmin;
      if (state.isAdmin) state.needsAdminPrompt = false;
    }
    if (d.legacyDetected !== undefined) state.legacyDetected = !!d.legacyDetected;
    if (d.hideNoTls !== undefined) state.hideNoTls = !!d.hideNoTls;
    if (d.activeRoutingId !== undefined) state.activeRoutingId = String(d.activeRoutingId || "");
    if (d.lastReport !== undefined) state.lastReport = String(d.lastReport || "");
    if (d.blockedEgressCount !== undefined) state.blockedEgressCount = Math.max(0, Math.floor(toFiniteNum(d.blockedEgressCount, 0)));
    // A snapshot requested by a manual switch may have started before the latest probe finished.
    const liveResults = state.jobActive && d.jobActive ? state.testedIds : null;
    if (d.testedIds !== undefined) state.testedIds = Array.isArray(d.testedIds) ? new Set(d.testedIds) : null;
    if (d.jobActive !== undefined) state.jobActive = !!d.jobActive;
    if (d.jobLabel !== undefined) state.jobLabel = String(d.jobLabel || "");
    if (d.jobPercent !== undefined) state.jobPercent = Math.max(0, Math.min(100, toFiniteNum(d.jobPercent, 0)));

    if (Array.isArray(d.servers)) {
      const nextServers = [];
      const nextMap = new Map();
      for (let i = 0; i < d.servers.length; i++) {
        const s = normalizeServer(d.servers[i]);
        if (!s) continue;
        const live = liveResults?.has(s.indexId) && state.serverMap.get(s.indexId);
        if (live) {
          state.testedIds?.add(s.indexId);
          s.delayMs = live.delayMs;
          s.speedMBps = live.speedMBps;
          s.score = live.score;
          s.testNote = live.testNote;
        }
        nextServers.push(s);
        nextMap.set(s.indexId, s);
      }
      state.servers = nextServers;
      state.serverMap = nextMap;
    }

    if (d.subscriptions !== undefined || Array.isArray(d.servers)) {
      state.subscriptions = normalizeSubscriptions(d.subscriptions, state.servers);
      if (state.srvGroup && !state.subscriptions.some(function (sub) { return sub.id === state.srvGroup; })) {
        state.srvGroup = "";
      }
    }

    if (d.routingProfiles !== undefined) {
      state.routingProfiles = normalizeRoutingProfiles(d.routingProfiles, state.activeRoutingId);
    }

    if (d.overrides !== undefined) {
      state.overrides = normalizeOverrides(d.overrides);
    }

    if (d.testOptions) for (const k of testKeys) options[k] = k === "minGain" ? Math.max(20,d.testOptions[k]) : d.testOptions[k];
    state.nextTest = toFiniteNum(d.nextAutoTestUnixMs, 0);
    if (d.autoBestEnabled !== undefined) state.autoBestEnabled = !!d.autoBestEnabled;
    state.proxyKiB = toFiniteNum(d.proxyKiB, state.proxyKiB);
    state.directKiB = toFiniteNum(d.directKiB, state.directKiB);
    if (Array.isArray(d.traffic)) {
      state.traffic = d.traffic.map(normalizeTrafficEvent).filter(Boolean);
      trimFeed();
      renderMonitor();
    }
    if (historyRates.length) {
      historyRates[historyRates.length-1] = state.connected ? [state.dlMBps,state.ulMBps] : [0,0];
      drawChart();
    }
    syncWindowStateClasses();
    updateFooter();
    if (state.view === "settings") {
      updateSettingsView();
    } else {
      updateHero();
      updateBanners();
      updateSwitches();
      updateSubSelect(true);
      if (performance.now() < holdRankingUntil) scheduleServerListRefresh();
      else {
        updateJobSection();
        updateServerList(true);
      }
      updateTrafficBarState();
      updateTrafficUI(!state.logPaused, true);
    }
    refreshStaleRanking();
  }

  function applySpeedTick(m) {
    if (m.connected !== undefined) state.connected = !!m.connected;
    if (m.connecting !== undefined) state.connecting = !!m.connecting;
    if (m.sessionSeconds !== undefined) state.sessionSeconds = Math.max(0, toFiniteNum(m.sessionSeconds, 0));
    if (m.dlMBps !== undefined) state.dlMBps = Math.max(0, toFiniteNum(m.dlMBps, 0));
    if (m.ulMBps !== undefined) state.ulMBps = Math.max(0, toFiniteNum(m.ulMBps, 0));
    if (m.blockedEgressCount !== undefined) state.blockedEgressCount = Math.max(0, Math.floor(toFiniteNum(m.blockedEgressCount, 0)));

    state.proxyKiB = toFiniteNum(m.proxyKiB, state.proxyKiB);
    state.directKiB = toFiniteNum(m.directKiB, state.directKiB);
    syncWindowStateClasses();
    updateFooter();
    if (state.view === "settings") {
      updateSettingsSecurity();
    } else {
      updateHero();
      updateBanners();
      updateTrafficBarState();
    }
  }

  function applyJobProgress(m) {
    const previousLabel = state.jobLabel;
    const changing = m.active !== undefined && !!m.active !== state.jobActive;
    if (changing && m.active) {
      state.reportOpen = false;
      state.testedIds = new Set();
    }
    if (m.active !== undefined) state.jobActive = !!m.active;
    if (changing) syncPreferenceControls();
    if (m.label !== undefined) state.jobLabel = String(m.label || "");
    if (state.jobActive && state.jobLabel !== previousLabel && !/^(Latency|Speed) \d/.test(state.jobLabel))
      recordNotice(state.jobLabel, "info");
    if (m.percent !== undefined) state.jobPercent = Math.max(0, Math.min(100, toFiniteNum(m.percent, 0)));
    if (m.report !== undefined) state.lastReport = String(m.report || "");
    if (state.view === "home") {
      if (changing) scheduleServerListRefresh();
      else if (!state.metricRafId) updateJobSection();
    }
  }

  function applyServerMetric(m) {
    const id = String(m.indexId != null ? m.indexId : "");
    if (!id) return;
    const s = state.serverMap.get(id);
    if (!s) return;
    state.testedIds?.add(id);
    if (m.testNote !== undefined) s.testNote = m.testNote || "";
    if (m.delayMs !== undefined) s.delayMs = m.delayMs === null ? null : toFiniteNum(m.delayMs, null);
    if (m.speedMBps !== undefined) s.speedMBps = m.speedMBps === null ? null : toFiniteNum(m.speedMBps, null);
    else if (m.speedMbps !== undefined) s.speedMBps = m.speedMbps === null ? null : toFiniteNum(m.speedMbps, null);
    if (m.score !== undefined) s.score = m.score === null ? null : toFiniteNum(m.score, null);
    if (state.view !== "home") return;

    scheduleServerListRefresh();
  }

  function trimFeed() {
    let errors = 0, requests = 0, diagnostics = 0;
    state.traffic = state.traffic.filter(function (ev) {
      const keep = ev.category === "Error" ? ++errors <= MAX_ERRORS :
        ev.category === "Diagnostic" ? ++diagnostics <= options.activityLimit : ++requests <= options.activityLimit;
      if (!keep) delete state.openLogIds[ev.id];
      return keep;
    });
  }

  function applyTrafficEvent(m) {
    const ev = normalizeTrafficEvent(m.event);
    if (!ev) return;
    if (state.traffic.some(function (item) { return item.id === ev.id; })) return;
    state.traffic.unshift(ev);
    trimFeed();
    scheduleMonitor();
    const category = classifyCategory(ev).cat;
    if (category === 4 && !state.fullLog) return;
    if (state.logFilter === 3 && category !== 3) {
      updateTrafficCounts();
      return;
    }
    if (state.view !== "home" || ((simple || godMode) && !state.logWindow)) return;
    const feed = document.getElementById("logFeed");
    const shouldUpdateFeed = !state.logPaused && (!feed || feed.scrollTop <= 8);
    updateTrafficUI(shouldUpdateFeed, true);
  }

  function handleHostMessage(msg) {
    if (!msg || typeof msg.type !== "string") return;
    switch (msg.type) {
      case "displayOptions": loadDisplay(msg.options); break;
      case "sourcesReady":
        sourceBusy = false;
        revealImport();
        syncPreferenceControls();
        break;
      case "windowState":
        maxLocalPort = msg.maxLocalPort;
        state.maximized = !!msg.maximized;
        state.version = msg.version ? "v" + msg.version : "";
        updateFooter();
        updateMaximizeButton();
        break;
      case "snapshot":
        if (msg.data && typeof msg.data === "object") {
          applySnapshot(msg.data);
          if (!paintRequested) {
            paintRequested = true;
            requestAnimationFrame(()=>requestAnimationFrame(()=>post({cmd:"homePainted"})));
          }
        }
        break;
      case "speedTick":
        applySpeedTick(msg);
        break;
      case "jobProgress":
        applyJobProgress(msg);
        break;
      case "serverMetric":
        applyServerMetric(msg);
        break;
      case "traffic":
        applyTrafficEvent(msg);
        break;
      case "toast":
        showToast(msg.message, msg.level);
        break;
      case "mobileState":
        if (msg.data && typeof msg.data === "object") {
          state.mobile = Object.assign({}, state.mobile, msg.data);
          if (state.view === "settings" && settingsTab === "network") syncNetwork(state.jobActive || state.connecting || state.cleanupPending || sourceBusy);
        }
        break;
    }
  }

  window.xvpnHandleBack = function () {
    const dlg = document.querySelector("dialog[open]");
    if (dlg) { dlg.close(); return true; }
    if (!godMode && activityOpen && state.view === "home" && !state.logWindow && frame.clientWidth <= 655) {
      toggleActivity();
      return true;
    }
    if (state.logWindow && state.view === "home") {
      toggleLogWindow();
      return true;
    }
    if (state.view === "settings") {
      state.view = "home";
      mountView();
      return true;
    }
    return false;
  };

  /* ─── Event Delegation ─── */
  function bindAppListeners() {
    const app = document.getElementById("app");
    if (!app) return;

    function canDrag(target) {
      return target.closest(".hero, .settings-head, .activity-title, .god .view-bar") &&
        !target.closest("button, input, select, textarea, a, label, [role='button']");
    }
    let dragStart = null;
    frame.addEventListener("mousedown", function (ev) {
      // Keep the pointer over the same server through a double-click.
      if (state.jobActive && ev.target.closest(".srv-row,.daily-choice")) holdRankingUntil = performance.now() + 500;
      dragStart = ev.button === 0 && canDrag(ev.target) ? [ev.screenX, ev.screenY] : null;
    });
    frame.addEventListener("mousemove", function (ev) {
      if (!(ev.buttons & 1)) dragStart = null;
      if (!dragStart || Math.hypot(ev.screenX - dragStart[0], ev.screenY - dragStart[1]) < 4) return;
      dragStart = null;
      post({ cmd: "dragWindow" });
    });
    frame.addEventListener("dblclick", function (ev) {
      const pick = ev.target.closest(".srv-pick");
      if (pick && pick.dataset.id) post({ cmd: "selectServer", indexId: pick.dataset.id });
      else if (canDrag(ev.target)) post({ cmd: "toggleMaximize" });
    });

    app.addEventListener("toggle", function (ev) {
      const d = ev.target;
      if (d && d.tagName === "DETAILS" && d.dataset.logId) {
        state.openLogIds[d.dataset.logId] = d.open;
      }
    }, true);

    frame.addEventListener("click", function (ev) {
      const btn = ev.target.closest("[data-action]");
      if (!btn || btn.disabled) return;
      const act = btn.dataset.action;

      switch (act) {
        case "panel": toggleActivity(); break;
        case "mode":
          godMode = btn.dataset.mode === "god";
          if (!godMode) {
            simple = btn.dataset.mode === "simple";
            prefs.write("mode",btn.dataset.mode);
            saveDisplay();
          }
          mountView();
          if (!godMode && activityOpen) renderMonitor();
          break;
        case "connect-picked": post({cmd:"selectServer",indexId:btn.dataset.id}); break;
        case "toggle-power":
          if (godMode && !state.connected && !state.connecting && !state.cleanupPending) {
            const target = dailyServer();
            if (target) post({cmd:"selectServer",indexId:target.indexId});
            else if (!state.servers.length) byId("pasteDialog").showModal();
            else { godMode = false; simple = true; mountView(); }
            break;
          }
          post({ cmd: (state.connected || state.connecting || state.cleanupPending) ? "disconnect" : "connect" });
          break;
        case "expand-log":
          toggleLogWindow();
          break;
        case "quit":
          post({ cmd: "quit" });
          break;
        case "maximize":
          post({ cmd: "toggleMaximize" });
          break;
        case "hide-to-tray":
          post({ cmd: "hideToTray" });
          break;
        case "open-settings":
          state.view = "settings";
          mountView();
          break;
        case "close-settings":
          state.view = "home";
          mountView();
          break;
        case "take-over-legacy":
          post({ cmd: "takeOverLegacy" });
          break;
        case "restart-as-admin":
          post({ cmd: "restartAsAdmin" });
          break;
        case "dismiss-admin-prompt":
          state.needsAdminPrompt = false;
          updateBanners();
          break;
        case "toggle-tun":
          if (!unix && !state.isAdmin && !state.tunEnabled) {
            state.needsAdminPrompt = true;
            updateBanners();
            return;
          }
          post({ cmd: "setTunMode", enabled: !state.tunEnabled });
          break;
        case "proxy-help":
          showToast("Connect, then set the app’s SOCKS5 proxy to 127.0.0.1, port " + state.localPort + ". Enable proxy DNS if available.", "info");
          break;
        case "toggle-proxy":
          post({ cmd: "setSysProxy", enabled: !state.sysProxyEnabled });
          break;
        case "auto-best":
          post({cmd:"setAutoBest",enabled:!state.autoBestEnabled});
          break;
        case "auto-refresh":
          options.refreshStale = !options.refreshStale;
          saveDisplay();
          updateDailySummary();
          refreshStaleRanking();
          break;
        case "run-update":
          refreshedThisLaunch = true;
          state.sortBy = "score";
          saveDisplay();
          updateSortHeaders();
          updateServerList(false);
          post({ cmd: "runUpdateAndScore" });
          break;
        case "cancel-job":
          post({ cmd: "cancelJob" });
          break;
        case "select-srv":
          if (android && state.selectedId === btn.dataset.id) {
            post({ cmd: "selectServer", indexId: btn.dataset.id });
            break;
          }
          state.selectedId = btn.dataset.id;
          for (const row of app.querySelectorAll(".srv-row")) {
            const selected = row.dataset.srvId === state.selectedId;
            row.classList.toggle("selected-srv", selected);
            row.querySelector(".srv-pick").setAttribute("aria-pressed", String(selected));
          }
          break;
        case "retest-srv":
          if (state.jobActive) return showToast("All servers are already being tested.", "info");
          if (btn.dataset.id) post({ cmd: "retestServer", indexId: btn.dataset.id });
          break;
        case "toggle-fav": {
          const id = btn.dataset.id;
          if (!id) break;
          const s = state.serverMap.get(id);
          if (s) {
            s.fav = !s.fav;
            btn.classList.toggle("fav", s.fav);
            btn.setAttribute("aria-pressed", s.fav ? "true" : "false");
            btn.textContent = s.fav ? "★" : "☆";
          }
          post({ cmd: "toggleFavorite", indexId: id });
          break;
        }
        case "tog-working":
          state.onlyWorking = !state.onlyWorking; saveDisplay();
          btn.classList.toggle("active", state.onlyWorking);
          updateServerList(false);
          break;
        case "locate-active": {
          const row = document.querySelector('#srvList [data-active-srv="true"]');
          if (row) {
            row.scrollIntoView({ block: "nearest", behavior: "smooth" });
          } else {
            showToast("Active server is hidden by current filters.", "info");
          }
          break;
        }
        case "sort-srv":
          state.sortBy = btn.dataset.sort || "score"; saveDisplay();
          updateSortHeaders();
          updateServerList(false);
          break;
        case "report-details":
          state.reportOpen = !state.reportOpen;
          updateJobSection();
          app.querySelector(state.reportOpen ? ".test-report" : "[data-action=report-details]")?.focus({preventScroll:true});
          break;
        case "view-error": {
          const entries = [...state.notices, ...state.traffic];
          const target = entries.find(item => item.id === btn.dataset.logTarget) ||
            entries.find(item => classifyCategory(item).cat === 3);
          if (target) state.openLogIds[target.id] = true;
          state.toast = "";
          state.view = "home";
          state.logWindow = true;
          state.logFilter = target && classifyCategory(target).cat !== 3 ? -1 : 3;
          if (target && classifyCategory(target).cat === 4) state.fullLog = true;
          mountView();
          if (target) {
            const row = byId("logFeed")?.querySelector('[data-log-id="' + CSS.escape(target.id) + '"]');
            row?.scrollIntoView({block:"nearest"});
            row?.querySelector("summary")?.focus({preventScroll:true});
          }
          break;
        }
        case "toggle-full-log":
          state.fullLog = !state.fullLog; saveDisplay();
          updateTrafficBarState();
          updateTrafficUI(true, false);
          break;
        case "log-filter":
          state.logFilter = Number(btn.dataset.val); saveDisplay();
          updateTrafficUI(true, false);
          break;
        case "toggle-log-pause":
          state.logPaused = !state.logPaused;
          updateTrafficBarState();
          if (!state.logPaused) updateTrafficUI(true, true);
          break;
        case "clear-traffic":
          state.traffic = [];
          state.notices = [];
          frozen = null;
          renderMonitor();
          state.openLogIds = Object.create(null);
          updateTrafficUI(true, false);
          post({ cmd: "clearTraffic" });
          break;
        case "ovr-rule": {
          const host = normalizeHost(btn.dataset.host);
          const target = btn.dataset.target === "proxy" ? "proxy" : "direct";
          if (!host) break;
          state.overrides[host] = target;
          updateTrafficUI(true, true);
          post({ cmd: "addTrafficOverride", host: host, target: target });
          break;
        }
        case "del-ovr": {
          const host = btn.dataset.host;
          if (!host) break;
          delete state.overrides[host];
          updateSettingsOverrides();
          post({ cmd: "removeTrafficOverride", host: host });
          break;
        }
        case "set-routing":
          if (btn.dataset.id) post({ cmd: "setRoutingProfile", routingId: btn.dataset.id });
          break;
        case "close-toast":
          if (state.toastTimer) clearTimeout(state.toastTimer);
          state.toastTimer = null;
          state.toast = "";
          updateToast();
          break;
      }
    });

    document.addEventListener("keydown", function (ev) {
      if (byId("pasteDialog").open) return;
      if (ev.key === "Escape" && !godMode && activityOpen && state.view === "home" && !state.logWindow && !ev.target.matches?.("input,select")) {
        toggleActivity();
        return;
      }
      if (ev.target.closest?.("#activity")) return;
      if (ev.key === "Escape" && state.logWindow && state.view === "home") {
        toggleLogWindow();
        return;
      }
      if (ev.key === "Escape" && state.view === "settings") {
        state.view = "home";
        mountView();
        return;
      }
      if (godMode || state.view !== "home" || state.logWindow || ev.repeat || ev.isComposing ||
          ev.target.closest?.("input,textarea,select,[contenteditable]")) return;
      if ((mac ? ev.metaKey : ev.ctrlKey) && !ev.altKey && !ev.shiftKey && (ev.code === "KeyZ" || ev.key.toLowerCase() === "z")) {
        ev.preventDefault();
        post({ cmd: "undoDelete" });
      } else if ((ev.key === "Delete" || (mac && ev.key === "Backspace")) && !ev.metaKey && state.selectedId && !ev.ctrlKey && !ev.altKey && !ev.shiftKey) {
        ev.preventDefault();
        post({ cmd: "deleteServer", indexId: state.selectedId });
      } else if (ev.key === "Enter" && ev.target.matches?.(".srv-pick")) {
        ev.preventDefault();
        post({ cmd: "selectServer", indexId: ev.target.dataset.id });
      }
    });
  }

  if (window.chrome && window.chrome.webview && typeof window.chrome.webview.addEventListener === "function") {
    window.chrome.webview.addEventListener("message", function (e) {
      let msg = e.data;
      if (typeof msg === "string") {
        try {
          msg = JSON.parse(msg);
        } catch (_) {
          return;
        }
      }
      if (msg && typeof msg === "object") {
        handleHostMessage(msg);
      }
    });
  }

  document.addEventListener("DOMContentLoaded", function () {
    try {
      const size = localStorage.getItem("xvpn.fontSize");
      const spacing = localStorage.getItem("xvpn.spacing");
      if (["100", "115", "130", "150"].includes(size)) state.fontSize = size;
      if (["compact", "comfortable", "roomy"].includes(spacing)) state.spacing = spacing;
    } catch (_) { }
    applyAppearance();
    bindMonitor();
    mountView();
    bindAppListeners();
    bindPreferences();
    post({ cmd: "ready" });
  });
})();
