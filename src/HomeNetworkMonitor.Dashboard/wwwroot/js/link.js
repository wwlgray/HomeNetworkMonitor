/* The link tab: the two radios, each end side by side, and charts for Live (the last five
   minutes, every reading), 1 hour, 24 hours, 7 days and 30 days. Reads ${api}/api/link; while the
   tab is open it says so (viewing=1) and asks again every second on Live (HNM.linkLiveMs - the
   website asks every two), every five seconds otherwise; closed, every twenty. When the host has
   no radios (or no such endpoint) the tab stays hidden. No address of any kind is in the payload - a radio is "Radio A" or "Radio B". Colours
   are theme variables, like the rest of the dashboard. */
(() => {
  const HNM = window.HNM || {};
  const API = HNM.api || "";
  const $ = (s, r = document) => r.querySelector(s);
  const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  const kbps = v => v == null ? "—" : v >= 1e6 ? `${(v / 1e6).toFixed(2)} Gbps` : v >= 1000 ? `${(v / 1000).toFixed(1)} Mbps` : `${Math.round(v)} kbps`;
  const db = v => v == null ? "—" : `${Math.round(v)} dBm`;
  const dur = s => { if (s == null) return "—"; const d = Math.floor(s / 86400), h = Math.floor(s % 86400 / 3600); return d ? `${d}d ${h}h` : `${h}h ${Math.floor(s % 3600 / 60)}m`; };
  const L = { window: "24h", data: null, visible: false };

  const LIVE_MS = HNM.linkLiveMs || 1000;
  let timer = null;
  function schedule() {
    clearTimeout(timer);
    timer = setTimeout(load, !L.visible ? 20000 : L.window === "live" ? LIVE_MS : 5000);
  }

  async function load() {
    schedule();
    try {
      const r = await fetch(`${API}/api/link?window=${L.window}${L.visible ? "&viewing=1" : ""}`, { cache: "no-store" });
      if (!r.ok) { $("#tab-link").hidden = true; return; }
      L.data = await r.json();
      $("#tab-link").hidden = !L.data.configured;
      if (L.visible) render();
    } catch { /* next tick */ }
  }

  /* ---------------------------------------------------------------- the PTP Link layout
     Laid out like a radio's own link page: the two radios' cards across the top with a capacity
     gauge each and the link between them; then Local | Remote columns with frequency, signal,
     the receive rate on the 1x-8x scale, a chart, and a details grid. Only what the radio reports
     is shown: a field it does not give is left out, never filled in. */
  const mbps = v => v == null ? "—" : (v / 1000).toFixed(v >= 100000 ? 0 : v >= 10000 ? 1 : 2);
  const bytes = b => b == null ? null : b >= 1e12 ? `${(b / 1e12).toFixed(2)} T` : b >= 1e9 ? `${(b / 1e9).toFixed(1)} G` : b >= 1e6 ? `${(b / 1e6).toFixed(0)} M` : `${Math.round(b / 1e3)} k`;
  const cap = s => s ? s.charAt(0).toUpperCase() + s.slice(1) : s;
  const MODES = { "ap-ptp": "Access Point PtP", "sta-ptp": "Station PtP", ap: "Access Point", sta: "Station", "ap-ptmp": "Access Point PtMP", "sta-ptmp": "Station PtMP" };
  // The 1x-8x scale is the modulation an MCS index carries: BPSK 1x, QPSK 2x, 16-QAM 4x, 64-QAM 6x,
  // 256-QAM 8x (802.11ac MCS 0-9). Read from the rate the radio reports ("MCS 8 x2").
  const SCALE = [["1x", [0]], ["2x", [1, 2]], ["4x", [3, 4]], ["6x", [5, 6, 7]], ["8x", [8, 9]]];
  const QAM = { "1x": "BPSK", "2x": "QPSK", "4x": "16QAM", "6x": "64QAM", "8x": "256QAM" };
  function mcs(rate) {
    const m = /MCS\s*(\d+)(?:\s*x\s*(\d+))?/i.exec(rate || "");
    if (!m) return null;
    const index = +m[1], streams = m[2] ? +m[2] : null;
    const step = SCALE.find(([, ids]) => ids.includes(index % 10));
    return step ? { index, streams, step: step[0] } : null;
  }
  // Per radio and end: the chart picked ("rate" or "signal"), and a MAC the eye has shown - kept,
  // because Live redraws the tab every second.
  const L2 = { chartKind: {}, macs: {} };
  const RADIO_KEY = "hnm-link-radio";

  function gauge(e, side) {
    const pct = e && e.use_percent != null ? Math.min(100, e.use_percent) : 0;
    const r = 46, c = 2 * Math.PI * r;
    return `<div class="ptp-gauge ${side}" title="This end receiving, of its capacity">
      <svg viewBox="0 0 110 110" aria-hidden="true"><circle cx="55" cy="55" r="${r}" class="g-track"/>
        <circle cx="55" cy="55" r="${r}" class="g-fill" stroke-dasharray="${(pct / 100 * c).toFixed(1)} ${c.toFixed(1)}" transform="rotate(-90 55 55)"/></svg>
      <div class="g-text"><span class="g-ratio">${e ? mbps(e.rx_kbps) : "—"}</span><span class="g-small">throughput<br>capacity</span>
        <b class="g-cap">${e ? mbps(e.capacity_kbps) : "—"}</b><span class="g-small">Mbps</span></div></div>`;
  }

  function radioCard(r, end, info, side) {
    const i = info && info[end];
    const rows = [];
    if (i && i.tx_power_dbm != null) rows.push(`<div class="ptp-kv"><span>TX power</span><b>${Math.round(i.tx_power_dbm)} dBm</b></div>`);
    const shown = L2.macs[`${r.id}:${end}`];
    const mac = !r.mac_reveal ? "" : shown ? `<div class="ptp-kv"><span>MAC</span><b class="ptp-mac">${esc(shown)}</b></div>`
      : `<div class="ptp-kv"><span>MAC</span><button class="ghost ptp-reveal" type="button" data-radio="${esc(r.id)}" data-end="${end}" title="Show this radio's MAC">Show MAC</button></div>`;
    return `<div class="ptp-card ${side}">
      <div class="ptp-role">${end === "local" ? "Local" : "Remote"}</div>
      <div class="ptp-model">${esc(i && i.model || (end === "local" ? "This radio" : "Far radio"))}</div>
      ${i && i.wireless_mode ? `<div class="ptp-sub">${esc(MODES[i.wireless_mode] || i.wireless_mode)}</div>` : ""}
      ${mac}${rows.join("")}
    </div>`;
  }

  // airOS reports the link distance in metres; a short Loco link reports 1 (and readings stored
  // before this fix hold it), which is not a measurement. Shown as km/miles from a kilometre up,
  // like the radio's own page, else metres/feet.
  function distance(m) {
    if (m == null || m <= 0) return null;
    // The radio's own page floors anything under 300 m to "0.2 miles (0.3 km)" (its MIN_DISTANCE);
    // a short link reports 1 m. Said as it is: under 0.3 km.
    if (m < 300) return "under 0.3 km · 984 ft";
    return m >= 1000 ? `${(m / 1000).toFixed(1)} km · ${(m / 1609.344).toFixed(1)} mi` : `${m} m · ${Math.round(m * 3.28084)} ft`;
  }
  // "WA.ar934x.v8.7.28.48851.261207.0751" (the far end's full build) shows as "v8.7.28", like the
  // local side; the whole string stays in the tooltip.
  function firmware(s) {
    if (!s) return null;
    const m = /v\d+(?:\.\d+){1,2}/.exec(s);
    const short = m ? m[0] : s;
    return short === s ? esc(s) : `<abbr class="ptp-fw" title="${esc(s)}">${esc(short)}</abbr>`;
  }

  function linkArrow(r, local, info) {
    const meter = (label, v) => v == null ? "" : `<div class="ptp-meter"><span>${label}</span><b>${Math.round(v * 10) / 10}%</b><i style="width:${Math.min(100, v)}%"></i></div>`;
    const dist = distance(local && local.distance_m);
    return `<div class="ptp-link">
      ${info && info.ssid ? `<div class="ptp-ssid"><span>SSID</span> ${esc(info.ssid)}</div>` : ""}
      <div class="ptp-arrow"><i class="tip l"></i><i class="tip r"></i><span class="ptp-dist"${dist ? (local.distance_m < 300 ? ` title="The radio reports ${local.distance_m} m; its own page shows anything under 300 m as 0.3 km."` : "") : ` title="The radios report no distance for this link."`}>${dist ? esc(dist) : "distance not measured"}</span></div>
      <div class="ptp-meters">${meter("Link potential", local && local.link_score)}${meter("Airtime", info && info.airtime_percent)}</div>
    </div>`;
  }

  function rateScale(e, i) {
    const now = mcs(e && e.rx_rate), expect = mcs(i && i.expected_rx_rate);
    const cells = SCALE.map(([step]) => `<div class="rs-cell rs-${step}${now && now.step === step ? " on" : ""}${expect && expect.step === step ? " exp" : ""}"><i></i><span>${step}</span></div>`).join("");
    return `<div class="ptp-block"><div class="ptp-h">RX data rate ${now ? `<b>${now.step}</b> <span class="ptp-dim">(${QAM[now.step]}${now.streams > 1 ? " MIMO" : ""} · ${esc(e.rx_rate)})</span>` : `<span class="ptp-dim">not reported</span>`}
      ${expect ? `<span class="ptp-right" title="The rate the radio expects for this end (${esc(i.expected_rx_rate)})">Expected rate <b class="ptp-exp">${expect.step}</b></span>` : ""}</div>
      <div class="rate-scale">${cells}</div></div>`;
  }

  function signalBlock(e, i) {
    if (!e || e.signal_dbm == null) return `<div class="ptp-block"><div class="ptp-h">Signal <span class="ptp-dim">not reported</span></div></div>`;
    // The bars run from -95 dBm (nothing) to -35 dBm (very strong).
    const fill = v => Math.max(2, Math.min(100, (v + 95) / 60 * 100)).toFixed(1);
    const cls = e.margin_db == null ? "" : e.margin_db >= 25 ? "good" : e.margin_db >= 15 ? "warn" : "bad";
    const chains = i && i.chain_dbm && i.chain_dbm.length ? i.chain_dbm : null;
    // One bar per receive chain (0, 1), as on the radio's own page; one bar for the whole signal
    // when the radio gives no chains.
    const bars = chains
      ? `<div class="chain-bars">${chains.map((v, n) => `<div class="chain-row"><span class="chain-n">${n}</span><div class="sig-bar ${cls}"><i style="width:${fill(v)}%"></i></div><b>${Math.round(v)}</b></div>`).join("")}</div>`
      : `<div class="sig-bar ${cls}"><i style="width:${fill(e.signal_dbm)}%"></i></div>`;
    return `<div class="ptp-block"><div class="ptp-h">Signal <b>${Math.round(e.signal_dbm)}</b>${chains && chains.length > 1 ? ` <span class="ptp-dim">(${chains.map(v => Math.round(v)).join(" / ")})</span>` : ""} dBm
        ${e.margin_db != null ? `<span class="ptp-dim">· ${Math.round(e.margin_db)} dB above the noise</span>` : ""}
        <span class="ptp-right">Noise floor ${e.noise_dbm == null ? "—" : `${Math.round(e.noise_dbm)} dBm`}</span></div>
      ${bars}</div>`;
  }

  function details(e, i, end) {
    const rows = [];
    const add = (k, v, cls = "") => { if (v != null && v !== "") rows.push(`<div class="ptp-kv"><span>${k}</span><b class="${cls}">${v}</b></div>`); };
    add("Device model", i && esc(i.model));
    add("Firmware", i && firmware(i.firmware));
    add("Network mode", i && esc(cap(i.network_mode)));
    add("Uptime", e && e.uptime_s != null ? dur(e.uptime_s) : null);
    add("CPU", i && i.cpu_percent != null ? `${Math.round(i.cpu_percent)}%` : null);
    add("Memory", i && i.memory_percent != null ? `${Math.round(i.memory_percent)}%` : null);
    add("Security", i && esc(i.security));
    add("Latency", i && i.latency_ms != null ? `${Math.round(i.latency_ms)} ms` : null);
    add("Wireless mode", i && esc(MODES[i.wireless_mode] || i.wireless_mode));
    add("Distance", e ? distance(e.distance_m) : null);
    add("TX / RX bytes", i && (i.tx_bytes != null || i.rx_bytes != null) ? `${bytes(i.tx_bytes) || "—"} / ${bytes(i.rx_bytes) || "—"}` : null);
    add("CINR", i && i.cinr_db != null ? `+${Math.round(i.cinr_db)} dB` : null);
    add("Noise floor", e && e.noise_dbm != null ? `${Math.round(e.noise_dbm)} dBm` : null);
    add("TX / RX rate", e && (e.tx_rate || e.rx_rate) ? `${esc(e.tx_rate || "—")} / ${esc(e.rx_rate || "—")}` : null);
    add("Receiving", e && e.rx_kbps != null ? `${kbps(e.rx_kbps)}${e.use_percent == null ? "" : ` · ${e.use_percent}% of capacity`}` : null);
    add("Sending", e && e.tx_kbps != null ? kbps(e.tx_kbps) : null);
    add("LAN speed", e && e.eth_mbps ? `${e.eth_mbps} Mbps` : null, e && e.eth_slow ? "bad" : "");
    add("Cable length", i && i.cable_m != null ? `${i.cable_m} m` : null);
    add("Cable SNR", i && i.cable_snr_db != null ? `+${Math.round(i.cable_snr_db)} dB` : null);
    return `<div class="ptp-details">${rows.join("") || `<div class="empty">No details from this end yet.</div>`}</div>
      ${e && e.eth_slow ? `<div class="link-flag">LAN at ${e.eth_mbps} Mbps: the cable or the switch port is holding this end back.</div>` : ""}`;
  }

  function column(r, end, e, info) {
    const i = info && info[end];
    const kind = L2.chartKind[`${r.id}:${end}`] || "rate";
    return `<div class="ptp-col" data-end="${end}">
      <div class="ptp-col-h">${end === "local" ? "Local device" : "Remote device"}</div>
      <div class="ptp-block"><div class="ptp-h">Frequency ${e && e.frequency_mhz ? `<b>${e.frequency_mhz}</b> MHz` : `<span class="ptp-dim">not reported</span>`}
        ${e && e.channel_mhz ? `<span class="ptp-right">${e.channel_mhz} MHz wide</span>` : ""}</div></div>
      ${signalBlock(e, i)}
      ${rateScale(e, i)}
      <div class="ptp-block">
        <div class="ptp-switch" role="tablist">
          <button type="button" class="${kind === "rate" ? "on" : ""}" data-kind="rate" data-radio="${esc(r.id)}" data-end="${end}">Capacity / throughput</button>
          <button type="button" class="${kind === "signal" ? "on" : ""}" data-kind="signal" data-radio="${esc(r.id)}" data-end="${end}">Signal &amp; noise</button>
        </div>
        <svg class="link-chart" data-radio="${esc(r.id)}" data-end="${end}" data-kind="${kind}"></svg>
        <div class="legend-inline">${kind === "rate"
          ? `<i class="lg" style="background:var(--good)"></i>capacity ${e ? kbps(e.capacity_kbps) : ""} <i class="lg" style="background:var(--accent)"></i>throughput ${e ? kbps(e.rx_kbps) : ""}`
          : `<i class="lg" style="background:var(--accent)"></i>signal <i class="lg lg-dash" style="border-color:var(--muted)"></i>noise floor`}</div>
      </div>
      ${details(e, i, end)}
    </div>`;
  }

  function render() {
    const box = $("#link-radios");
    const d = L.data;
    if (!d || !d.configured) { box.innerHTML = `<section class="panel"><div class="empty">No radios set up. Enter them in the Settings tab.</div></section>`; return; }
    // One radio at a time: a sub-tab per radio, the last one picked remembered (no pages of cards).
    const shown = HNMTabs.pick(null, HNMTabs.recall(RADIO_KEY), d.radios.map(r => r.id));
    const tabs = d.radios.length > 1
      ? `<div class="pane-tabs" role="tablist" aria-label="Radios">${d.radios.map(r =>
          `<button class="pane-tab${r.id === shown ? " on" : ""}" type="button" role="tab" data-radio-tab="${esc(r.id)}" aria-selected="${r.id === shown}">${esc(r.label)}</button>`).join("")}</div>`
      : "";
    box.innerHTML = tabs + d.radios.filter(r => r.id === shown).map(r => {
      const local = r.latest.find(e => e.end === "local"), remote = r.latest.find(e => e.end === "remote");
      const info = r.info || null;
      const state = r.ok ? `<span class="dot ok"></span>${esc(r.source)}` : `<span class="dot bad"></span>${esc(r.error || "no answer")}`;
      return `<section class="panel link-panel" data-radio="${esc(r.id)}">
        <div class="panel-head"><h2>${esc(r.label)}</h2><span class="panel-sub">${state}</span></div>
        ${r.certificate_changed ? `<div class="link-flag">This radio's certificate changed and it was refused. If you replaced or reset it, turn on "Trust the radios' certificates again" in Settings.</div>` : ""}
        <div class="ptp-top">
          ${radioCard(r, "local", info, "left")}
          ${gauge(local, "left")}
          ${linkArrow(r, local, info)}
          ${gauge(remote, "right")}
          ${radioCard(r, "remote", info, "right")}
        </div>
        <div class="ptp-cols">${column(r, "local", local, info)}${column(r, "remote", remote, info)}</div>
      </section>`;
    }).join("");
    for (const r of d.radios)
      for (const svg of box.querySelectorAll(`.link-panel[data-radio="${r.id}"] .link-chart`)) chart(svg, (r.series || {})[svg.dataset.end] || [], svg.dataset.kind);
    box.querySelectorAll("[data-radio-tab]").forEach(b => b.addEventListener("click", () => {
      HNMTabs.remember(RADIO_KEY, b.dataset.radioTab);
      render();
    }));
    box.querySelectorAll(".ptp-switch button").forEach(b => b.addEventListener("click", () => {
      L2.chartKind[`${b.dataset.radio}:${b.dataset.end}`] = b.dataset.kind;
      render();
    }));
    box.querySelectorAll(".ptp-reveal").forEach(b => b.addEventListener("click", async () => {
      b.disabled = true;
      try {
        const res = await fetch(`${API}/api/link/reveal?radio=${encodeURIComponent(b.dataset.radio)}&end=${encodeURIComponent(b.dataset.end)}`, { cache: "no-store" });
        const text = res.ok ? (await res.json()).value : res.status === 404 ? "not known yet" : `failed (${res.status})`;
        if (res.ok) L2.macs[`${b.dataset.radio}:${b.dataset.end}`] = text;
        const span = document.createElement("b");
        span.className = "ptp-mac";
        span.textContent = text;
        b.replaceWith(span);
      } catch { b.disabled = false; }
    }));
  }

  // One end's chart: capacity as an area with throughput as a line, or signal with the noise floor.
  function chart(node, pts, kind) {
    const W = Math.max(280, node.parentElement.clientWidth), H = 170, P = { l: kind === "signal" ? 40 : 70, r: 8, t: 8, b: 20 };
    const svg = d3.select(node).attr("viewBox", `0 0 ${W} ${H}`);
    svg.selectAll("*").remove();
    if (!pts.length) { svg.append("text").attr("x", W / 2).attr("y", H / 2).attr("text-anchor", "middle").style("fill", "var(--muted)").attr("font-size", 12).text("No readings in this window"); return; }
    const x = d3.scaleTime().domain(d3.extent(pts, p => p.t * 1000)).range([P.l, W - P.r]);
    const keys = kind === "signal" ? ["signal_dbm", "noise_dbm"] : ["capacity_kbps", "rx_kbps"];
    const values = pts.flatMap(p => keys.map(k => p[k])).filter(v => v != null);
    if (!values.length) { svg.append("text").attr("x", W / 2).attr("y", H / 2).attr("text-anchor", "middle").style("fill", "var(--muted)").attr("font-size", 12).text("Not reported"); return; }
    const domain = kind === "signal" ? d3.extent(values) : [0, d3.max(values)];
    const y = d3.scaleLinear().domain(domain).nice().range([H - P.b, P.t]);
    svg.append("g").attr("transform", `translate(0,${H - P.b})`).call(d3.axisBottom(x).ticks(5))
      .call(g => g.selectAll("text").style("fill", "var(--muted)").attr("font-size", 10)).call(g => g.selectAll("line,path").style("stroke", "var(--line)"));
    svg.append("g").attr("transform", `translate(${P.l},0)`).call(d3.axisLeft(y).ticks(4).tickFormat(v => kind === "signal" ? `${v}` : kbps(v)))
      .call(g => g.selectAll("text").style("fill", "var(--muted)").attr("font-size", 10)).call(g => g.selectAll("line,path").style("stroke", "var(--line)"));
    const curve = d3.curveMonotoneX;
    if (kind === "signal") {
      svg.append("path").datum(pts).attr("fill", "none").style("stroke", "var(--accent)").attr("stroke-width", 1.6)
        .attr("d", d3.line().defined(p => p.signal_dbm != null).x(p => x(p.t * 1000)).y(p => y(p.signal_dbm)).curve(curve));
      svg.append("path").datum(pts).attr("fill", "none").style("stroke", "var(--muted)").attr("stroke-width", 1.2).attr("stroke-dasharray", "4 3")
        .attr("d", d3.line().defined(p => p.noise_dbm != null).x(p => x(p.t * 1000)).y(p => y(p.noise_dbm)).curve(curve));
    } else {
      svg.append("path").datum(pts).style("fill", "var(--good)").attr("fill-opacity", .22).style("stroke", "var(--good)").attr("stroke-width", 1.2)
        .attr("d", d3.area().defined(p => p.capacity_kbps != null).x(p => x(p.t * 1000)).y0(y(0)).y1(p => y(p.capacity_kbps)).curve(curve));
      svg.append("path").datum(pts).attr("fill", "none").style("stroke", "var(--accent)").attr("stroke-width", 1.6)
        .attr("d", d3.line().defined(p => p.rx_kbps != null).x(p => x(p.t * 1000)).y(p => y(p.rx_kbps)).curve(curve));
    }
  }

  document.querySelectorAll("#link-windows button").forEach(b => b.addEventListener("click", () => {
    document.querySelectorAll("#link-windows button").forEach(x => x.classList.toggle("on", x === b));
    L.window = b.dataset.w;
    load();
  }));
  window.addEventListener("hnm-tab", e => {
    const was = L.visible;
    L.visible = e.detail === "link";
    if (L.visible) render();
    if (L.visible !== was) load(); // opening asks at once (and says so); closing slows down
  });
  window.addEventListener("hnm-theme", () => { if (L.visible) render(); });
  window.addEventListener("resize", () => { if (L.visible) render(); });
  load();
})();
