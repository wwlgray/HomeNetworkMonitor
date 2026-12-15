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

  function endCard(e, title) {
    if (!e) return `<div class="link-end"><h3>${title}</h3><div class="empty">No reading yet.</div></div>`;
    const row = (k, v, cls = "") => `<div class="lr"><span>${k}</span><b class="${cls}">${v}</b></div>`;
    const marginCls = e.margin_db == null ? "" : e.margin_db >= 25 ? "good" : e.margin_db >= 15 ? "warn" : "bad";
    return `<div class="link-end"><h3>${title}</h3>
      ${row("Signal", db(e.signal_dbm))}
      ${row("Noise floor", db(e.noise_dbm))}
      ${row("Margin", e.margin_db == null ? "—" : `${Math.round(e.margin_db)} dB`, marginCls)}
      ${row("Link score", e.link_score == null ? "—" : `${Math.round(e.link_score)}%`)}
      ${row("Capacity", kbps(e.capacity_kbps))}
      ${row("Receiving", `${kbps(e.rx_kbps)}${e.use_percent == null ? "" : ` · ${e.use_percent}% of capacity`}`)}
      ${row("Sending", kbps(e.tx_kbps))}
      ${row("TX / RX rate", `${esc(e.tx_rate || "—")} / ${esc(e.rx_rate || "—")}`)}
      ${row("Frequency", e.frequency_mhz ? `${e.frequency_mhz} MHz · ${e.channel_mhz || "?"} MHz wide` : "—")}
      ${row("Distance", e.distance_m == null ? "—" : `${e.distance_m} m`)}
      ${row("Uptime", dur(e.uptime_s))}
      ${row("Ethernet", e.eth_mbps ? `${e.eth_mbps} Mbps` : "—", e.eth_slow ? "bad" : "")}
      ${e.eth_slow ? `<div class="link-flag">Ethernet at ${e.eth_mbps} Mbps: the cable or the switch port is holding this end back.</div>` : ""}
    </div>`;
  }

  function render() {
    const box = $("#link-radios");
    const d = L.data;
    if (!d || !d.configured) { box.innerHTML = `<section class="panel"><div class="empty">No radios set up. Enter them on the settings page.</div></section>`; return; }
    box.innerHTML = d.radios.map(r => {
      const local = r.latest.find(e => e.end === "local"), remote = r.latest.find(e => e.end === "remote");
      const state = r.ok ? `<span class="dot ok"></span>${esc(r.source)}` : `<span class="dot bad"></span>${esc(r.error || "no answer")}`;
      return `<section class="panel link-panel" data-radio="${esc(r.id)}">
        <div class="panel-head"><h2>${esc(r.label)}</h2><span class="panel-sub">${state}</span></div>
        ${r.certificate_changed ? `<div class="link-flag">This radio's certificate changed and it was refused. If you replaced or reset it, turn on "Trust the radios' certificates again" in Settings.</div>` : ""}
        <div class="link-ends">${endCard(local, "This end")}${endCard(remote, "Far end")}</div>
        <div class="grid">
          <div><h3 class="link-chart-h">Signal and noise (dBm)</h3>
            <div class="legend-inline"><i class="lg" style="background:var(--accent)"></i>this end
              <i class="lg" style="background:var(--accent2)"></i>far end
              <i class="lg lg-dash" style="border-color:var(--muted)"></i>noise floors</div>
            <svg class="link-chart" data-kind="signal"></svg></div>
          <div><h3 class="link-chart-h">Throughput and capacity</h3>
            <div class="legend-inline"><i class="lg" style="background:var(--accent)"></i>this end receiving
              <i class="lg" style="background:var(--accent2)"></i>far end receiving
              <i class="lg lg-dash" style="border-color:var(--good)"></i>this end's capacity
              <i class="lg lg-dash" style="border-color:var(--warn)"></i>far end's capacity</div>
            <svg class="link-chart" data-kind="rate"></svg></div>
        </div>
      </section>`;
    }).join("");
    for (const r of d.radios)
      for (const svg of box.querySelectorAll(`.link-panel[data-radio="${r.id}"] .link-chart`)) chart(svg, r.series, svg.dataset.kind);
  }

  function chart(node, series, kind) {
    const W = Math.max(300, node.parentElement.clientWidth), H = 180, P = { l: kind === "signal" ? 40 : 76, r: 8, t: 8, b: 20 };
    const svg = d3.select(node).attr("viewBox", `0 0 ${W} ${H}`);
    svg.selectAll("*").remove();
    const local = series.local || [], remote = series.remote || [];
    const all = [...local, ...remote];
    if (all.length === 0) { svg.append("text").attr("x", W / 2).attr("y", H / 2).attr("text-anchor", "middle").style("fill", "var(--muted)").attr("font-size", 12).text("No readings in this window"); return; }
    const x = d3.scaleTime().domain(d3.extent(all, p => p.t * 1000)).range([P.l, W - P.r]);
    const lines = kind === "signal"
      ? [[local, "signal_dbm", "var(--accent)", ""], [remote, "signal_dbm", "var(--accent2)", ""], [local, "noise_dbm", "var(--muted)", "4 3"], [remote, "noise_dbm", "var(--line2)", "4 3"]]
      : [[local, "rx_kbps", "var(--accent)", ""], [remote, "rx_kbps", "var(--accent2)", ""], [local, "capacity_kbps", "var(--good)", "4 3"], [remote, "capacity_kbps", "var(--warn)", "4 3"]];
    const values = lines.flatMap(([pts, key]) => pts.map(p => p[key]).filter(v => v != null));
    const y = d3.scaleLinear().domain(d3.extent(values)).nice().range([H - P.b, P.t]);
    svg.append("g").attr("transform", `translate(0,${H - P.b})`).call(d3.axisBottom(x).ticks(5))
      .call(g => g.selectAll("text").style("fill", "var(--muted)").attr("font-size", 10)).call(g => g.selectAll("line,path").style("stroke", "var(--line)"));
    svg.append("g").attr("transform", `translate(${P.l},0)`).call(d3.axisLeft(y).ticks(4).tickFormat(v => kind === "signal" ? `${v}` : kbps(v)))
      .call(g => g.selectAll("text").style("fill", "var(--muted)").attr("font-size", 10)).call(g => g.selectAll("line,path").style("stroke", "var(--line)"));
    for (const [pts, key, color, dash] of lines) {
      const line = d3.line().defined(p => p[key] != null).x(p => x(p.t * 1000)).y(p => y(p[key])).curve(d3.curveMonotoneX);
      svg.append("path").datum(pts).attr("d", line).attr("fill", "none").style("stroke", color).attr("stroke-width", 1.5).attr("stroke-dasharray", dash);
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
