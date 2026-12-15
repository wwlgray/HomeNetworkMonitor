/* The device panel: click any device (the Devices tab, Top talkers, New & returning) and it opens
   here. It shows what the device is sending and receiving right now (the router's per-client
   speeds), Live / 1 hour / 24 hours charts of the same, and its current connections from NetFlow:
   remote host, company, port, bytes each way.

   It reads ${api}/api/device?key=<device key> every few seconds while open (HNM.deviceMs, default
   five - the router is polled every five). Home answers from its own data; the website answers
   with the copy home pushed while the panel is open, or {pending:true} until the first one lands.
   The answer carries no IP and no MAC: the device goes by its opaque key and every remote host by
   its opaque remote key. The eye button (admins only) asks for one address per click. The panel
   builds its own DOM, so a host page only has to load this script. */
(() => {
  const HNM = window.HNM || {};
  const API = HNM.api || "";
  const STATIC = HNM.static || "";
  const MS = HNM.deviceMs || 5000;
  const REVEAL = HNM.reveal || `${API}/api/devices/reveal`;
  const $ = (s, r = document) => r.querySelector(s);
  const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  const bytes = b => { b = +b || 0; const u = ["B", "KB", "MB", "GB", "TB"]; let i = 0; while (b >= 1000 && i < u.length - 1) { b /= 1000; i++; } return `${b >= 100 || i === 0 ? Math.round(b) : b.toFixed(1)} ${u[i]}`; };
  const kbps = v => { if (v == null) return "—"; let b = (+v || 0) * 1000; const u = ["bps", "Kbps", "Mbps", "Gbps"]; let i = 0; while (b >= 1000 && i < u.length - 1) { b /= 1000; i++; } return `${b >= 100 || i === 0 ? Math.round(b) : b.toFixed(1)} ${u[i]}`; };
  const ago = ts => { const s = Math.max(0, Date.now() / 1000 - ts); return s < 60 ? `${s | 0}s ago` : s < 3600 ? `${(s / 60) | 0}m ago` : `${(s / 3600) | 0}h ago`; };
  const flag = cc => cc ? `<img class="flag" src="${STATIC}/flags/${esc(cc.toLowerCase())}.svg" alt="${esc(cc)}" width="18" height="13">` : "";
  const WINDOWS = { live: "live", hour: "hour", day: "day" };

  const P = { key: null, name: "", data: null, window: "live", timer: null, seq: 0 };

  // ------------------------------------------------------------------ the panel's DOM
  const backdrop = document.createElement("div");
  backdrop.className = "dd-backdrop";
  backdrop.hidden = true;
  const panel = document.createElement("aside");
  panel.className = "dd-panel";
  panel.hidden = true;
  panel.setAttribute("role", "dialog");
  panel.setAttribute("aria-modal", "true");
  panel.setAttribute("aria-labelledby", "dd-name");
  panel.innerHTML = `
    <div class="dd-head">
      <div><h2 id="dd-name"></h2><div class="dd-sub" id="dd-sub"></div></div>
      <button class="ghost" id="dd-close" type="button" title="Close">✕</button>
    </div>
    <div class="dd-addr" id="dd-addr" hidden></div>
    <div class="dd-note" id="dd-note" hidden></div>
    <div class="dd-now">
      <div class="dd-rate"><span class="lbl">Receiving</span><b class="cyan" id="dd-down">—</b></div>
      <div class="dd-rate"><span class="lbl">Sending</span><b class="magenta" id="dd-up">—</b></div>
    </div>
    <div class="dd-age" id="dd-age"></div>
    <div class="windows" id="dd-windows">
      <button type="button" data-w="live" class="on">Live</button><button type="button" data-w="hour">1 hour</button><button type="button" data-w="day">24 hours</button>
    </div>
    <div class="legend-inline"><span class="lg dn"></span>receiving <span class="lg up"></span>sending</div>
    <svg class="dd-chart" id="dd-chart"></svg>
    <h3><span>Connections</span><span class="panel-sub" id="dd-conn-sub"></span></h3>
    <div class="tbl-wrap"><table class="tbl dd-conns">
      <thead><tr><th>Remote host</th><th>Port</th><th class="num">↓ In</th><th class="num">↑ Out</th></tr></thead>
      <tbody id="dd-conns"></tbody>
    </table></div>`;
  document.body.append(backdrop, panel);

  // ------------------------------------------------------------------ open / close
  function open(key, name) {
    if (!key) return;
    P.key = key; P.name = name || ""; P.data = null; P.seq++;
    $("#dd-name").textContent = P.name || "Device";
    $("#dd-sub").textContent = "";
    $("#dd-down").textContent = "—"; $("#dd-up").textContent = "—"; $("#dd-age").textContent = "";
    $("#dd-conns").innerHTML = ""; $("#dd-conn-sub").textContent = "";
    note("Loading…");
    renderAddr();
    backdrop.hidden = false; panel.hidden = false;
    document.body.style.overflow = "hidden";
    $("#dd-close").focus();
    load();
  }
  function close() {
    P.key = null; P.seq++;
    clearTimeout(P.timer);
    backdrop.hidden = true; panel.hidden = true;
    document.body.style.overflow = "";
  }
  function note(text) { const n = $("#dd-note"); n.textContent = text || ""; n.hidden = !text; }

  async function load() {
    clearTimeout(P.timer);
    if (!P.key) return;
    const seq = P.seq;
    P.timer = setTimeout(load, MS);
    try {
      const r = await fetch(`${API}/api/device?key=${encodeURIComponent(P.key)}`, { cache: "no-store" });
      if (seq !== P.seq) return; // closed, or another device opened, while this was in flight
      if (r.status === 404) { note("This device is not in home's inventory."); return; }
      if (r.status === 401 || r.status === 403) { note(`Not allowed (${r.status}). Sign in again.`); return; }
      if (!r.ok) { note(`Could not load (${r.status}).`); return; }
      const d = await r.json();
      if (seq !== P.seq) return;
      if (d.pending) {
        note(P.data ? "" : "Waiting for home. It sends this device's detail within about half a minute of the panel opening, then every few seconds.");
        return;
      }
      P.data = d;
      // The site says how old its copy is; home's own answer is always fresh.
      const received = d.received_at ? Date.parse(d.received_at) / 1000 : null;
      note(received && Date.now() / 1000 - received > 30 ? `Home last sent this ${ago(received)}. It may be offline.` : "");
      render();
    } catch { /* the next tick tries again */ }
  }

  // ------------------------------------------------------------------ render
  function render() {
    const d = P.data; if (!d) return;
    $("#dd-name").textContent = d.name || P.name || "Unnamed device";
    $("#dd-sub").innerHTML = [
      `<span class="dot ${d.online ? "ok" : "bad"}"></span>${d.online ? "online" : "offline"}`,
      d.conn_type ? esc(d.conn_type) : null,
      d.signal != null ? `${esc(d.signal)} dBm` : null,
      d.vendor && d.vendor !== d.name ? esc(d.vendor) : null,
    ].filter(Boolean).join(" · ");
    $("#dd-down").textContent = d.speed_t != null ? kbps(d.down_kbps) : "—";
    $("#dd-up").textContent = d.speed_t != null ? kbps(d.up_kbps) : "—";
    $("#dd-age").textContent = d.speed_t != null
      ? `From the router, ${ago(d.speed_t)}.`
      : "Not on the router's client list right now.";
    chart();
    const conns = d.connections || [];
    $("#dd-conn-sub").textContent = `last ${Math.round((d.connection_seconds || 300) / 60)} minutes · ${conns.length}`;
    $("#dd-conns").innerHTML = conns.map(c => `<tr>
        <td>${flag(c.cc)}<span class="dd-host">${esc(c.org || "Unknown host")}</span>
          <div class="dd-place">${esc([c.city, c.country_name || c.cc].filter(Boolean).join(", "))}</div></td>
        <td>${esc(c.service || `${c.proto_name || c.proto}/${c.rport || "*"}`)}
          <div class="dd-port-sub">${esc(c.proto_name || c.proto)}${c.rport ? "/" + esc(c.rport) : ""}</div></td>
        <td class="num">${bytes(c.down_bytes)}</td>
        <td class="num">${bytes(c.up_bytes)}</td>
      </tr>`).join("") || `<tr><td colspan="4" class="empty">No connections in the last few minutes.</td></tr>`;
  }

  function chart() {
    const node = $("#dd-chart");
    const pts = (P.data && P.data[WINDOWS[P.window]]) || [];
    const W = Math.max(280, node.clientWidth || node.parentElement.clientWidth), H = 200, M = { l: 64, r: 8, t: 8, b: 20 };
    const svg = d3.select(node).attr("viewBox", `0 0 ${W} ${H}`);
    svg.selectAll("*").remove();
    const has = pts.some(p => p.down_kbps != null || p.up_kbps != null);
    if (!has) {
      svg.append("text").attr("x", W / 2).attr("y", H / 2).attr("text-anchor", "middle")
        .style("fill", "var(--muted)").attr("font-size", 12)
        .text(P.window === "live" ? "No readings in the last five minutes" : "No readings in this window");
      return;
    }
    const x = d3.scaleTime().domain(d3.extent(pts, p => p.t * 1000)).range([M.l, W - M.r]);
    const top = d3.max(pts, p => Math.max(p.down_kbps || 0, p.up_kbps || 0)) || 1;
    const y = d3.scaleLinear().domain([0, top]).nice().range([H - M.b, M.t]);
    svg.append("g").attr("transform", `translate(0,${H - M.b})`).call(d3.axisBottom(x).ticks(5))
      .call(g => g.selectAll("text").style("fill", "var(--muted)").attr("font-size", 10)).call(g => g.selectAll("line,path").style("stroke", "var(--line)"));
    svg.append("g").attr("transform", `translate(${M.l},0)`).call(d3.axisLeft(y).ticks(4).tickFormat(kbps))
      .call(g => g.selectAll("text").style("fill", "var(--muted)").attr("font-size", 10)).call(g => g.selectAll("line,path").style("stroke", "var(--line)"));
    for (const [key, color, fill] of [["down_kbps", "var(--accent)", 0.13], ["up_kbps", "var(--accent2)", 0.1]]) {
      const ok = p => p[key] != null;
      svg.append("path").datum(pts).attr("d", d3.area().defined(ok).x(p => x(p.t * 1000)).y0(H - M.b).y1(p => y(p[key])).curve(d3.curveMonotoneX))
        .style("fill", color).style("fill-opacity", fill);
      svg.append("path").datum(pts).attr("d", d3.line().defined(ok).x(p => x(p.t * 1000)).y(p => y(p[key])).curve(d3.curveMonotoneX))
        .attr("fill", "none").style("stroke", color).attr("stroke-width", 1.6);
    }
  }

  // ------------------------------------------------------------------ the eye button
  // Admins only (the host says so in HNM.admin). One value per click; nothing is in the page.
  function renderAddr() {
    const box = $("#dd-addr");
    box.hidden = !HNM.admin;
    if (!HNM.admin) return;
    box.innerHTML = `<span>Address</span>
      <button class="ghost dd-reveal" type="button" data-kind="ip">Show IP</button>
      <button class="ghost dd-reveal" type="button" data-kind="mac">Show MAC</button>`;
    box.querySelectorAll(".dd-reveal").forEach(b => b.addEventListener("click", async () => {
      const key = P.key; if (!key) return;
      b.disabled = true;
      try {
        const r = await fetch(`${REVEAL}?kind=${b.dataset.kind}&device=${encodeURIComponent(key)}`, { cache: "no-store" });
        if (key !== P.key) return;
        const span = document.createElement("span");
        span.className = "val";
        span.textContent = r.ok ? (await r.json()).value
          : r.status === 404 ? "not available yet"
          : r.status === 429 ? "too many - wait a minute"
          : r.status === 401 || r.status === 403 ? `not allowed (${r.status})` : `failed (${r.status})`;
        b.replaceWith(span);
      } catch { b.disabled = false; }
    }));
  }

  // ------------------------------------------------------------------ wiring
  $("#dd-close").addEventListener("click", close);
  backdrop.addEventListener("click", close);
  document.addEventListener("keydown", e => { if (e.key === "Escape" && P.key) close(); });
  panel.querySelectorAll("#dd-windows button").forEach(b => b.addEventListener("click", () => {
    panel.querySelectorAll("#dd-windows button").forEach(x => x.classList.toggle("on", x === b));
    P.window = b.dataset.w;
    chart();
  }));
  window.addEventListener("resize", () => { if (P.data && !panel.hidden) chart(); });
  window.addEventListener("hnm-theme", () => { if (P.data && !panel.hidden) chart(); });
  // Any element carrying data-device (a device row, a bar) opens the panel. The device list's
  // edit controls are left alone.
  document.addEventListener("click", e => {
    const el = e.target.closest("[data-device]");
    if (!el || e.target.closest("button, a, input, select, form, .dd-panel")) return;
    open(el.dataset.device, el.dataset.name);
  });
  document.addEventListener("keydown", e => {
    if (e.key !== "Enter" && e.key !== " ") return;
    const el = e.target.closest && e.target.closest("[data-device]");
    if (!el || e.target !== el) return;
    e.preventDefault();
    open(el.dataset.device, el.dataset.name);
  });
  window.HNMDevice = { open, close };
})();
