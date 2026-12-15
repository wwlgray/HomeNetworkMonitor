/* Home Network Monitor dashboard. The page is a shell: every panel is filled from the host's
   stats endpoint. The map engine (map.js) reads its assets under the static prefix. The stats
   payload carries NO IPs and NO MACs: devices are keyed by name, remote hosts by company and
   country. The eye button is the only way either address leaves the host - it calls the
   admin-only IPs endpoint on demand.

   Where the endpoints live and who may use the eye button is the host's call, written into
   window.HNM (the service writes _dashboard.js; the website's page writes an inline copy). */
(() => {
  const HNM = window.HNM || {};
  const API = HNM.api || "";
  const STATIC = HNM.static || "";
  // Where "home" sits on the map. The host may say (window.HNM.home); otherwise the demo
  // coordinates - invented, no real address.
  const HOME = HNM.home || { lat: 28.3, lon: -81.6 };
  const $ = (s, r = document) => r.querySelector(s);
  const $$ = (s, r = document) => [...r.querySelectorAll(s)];
  // A theme colour as the browser resolved it, for the few places that compute with colours
  // (d3 interpolation). Everything else paints with var(--name) directly.
  const cssVar = name => getComputedStyle(document.documentElement).getPropertyValue(name).trim();
  const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  const fmt = d3.format(",");
  const bytes = b => { b = +b || 0; const u = ["B", "KB", "MB", "GB", "TB"]; let i = 0; while (b >= 1000 && i < u.length - 1) { b /= 1000; i++; } return `${b >= 100 || i === 0 ? Math.round(b) : b.toFixed(1)} ${u[i]}`; };
  const bps = v => { v = +v || 0; const u = ["bps", "Kbps", "Mbps", "Gbps"]; let i = 0; while (v >= 1000 && i < u.length - 1) { v /= 1000; i++; } return `${v >= 100 || i === 0 ? Math.round(v) : v.toFixed(1)} ${u[i]}`; };
  const ago = ts => { if (!ts) return ""; const s = Date.now() / 1000 - ts; if (s < 60) return `${Math.max(0, s | 0)}s ago`; if (s < 3600) return `${(s / 60) | 0}m ago`; if (s < 86400) return `${(s / 3600) | 0}h ago`; return `${(s / 86400) | 0}d ago`; };
  const clock = ts => new Date(ts * 1000).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
  const dayClock = ts => new Date(ts * 1000).toLocaleString([], { month: "short", day: "numeric", hour: "2-digit", minute: "2-digit" });
  const place = e => [e.city, e.country].filter(Boolean).join(", ") || "Unknown";
  // A flag with no file falls back to its country code. Not an inline onerror: the CSP
  // (script-src 'self') refuses inline handlers, so one listener catches every flag's error.
  const flag = cc => cc ? `<img class="flag" src="${STATIC}/flags/${esc(cc.toLowerCase())}.svg" alt="${esc(cc)}" width="18" height="13">` : "";
  document.addEventListener("error", e => {
    const img = e.target;
    if (img instanceof HTMLImageElement && img.classList.contains("flag")) img.replaceWith(document.createTextNode(`${img.alt} `));
  }, true);
  const shortOrg = o => (o || "").replace(/,? (Inc|LLC|Ltd|Limited|Corporation|Corp|PBC|B\.V|S\.A|GmbH|PTE\. LTD|Pte Ltd)\.?$/i, "").slice(0, 26);

  const S = {
    stats: null, window: "24h", lan: null,
    mapReady: false, home: HOME,
    scrub: 1, // 1 = now, 0 = start of the window
    rateHistory: [], // per-fetch (down, up) samples for the WAN sparkline
    lastFetch: 0,
  };

  // ------------------------------------------------------------------ data
  // The payload is serialised snake_case (live_down_bps, proto_name, first_seen); the panels read
  // it through these adapters so a timestamp is a Date and a missing flag is never a stray dot.
  const secs = ts => (ts == null ? null : new Date(ts * 1000));

  async function fetchStats() {
    try {
      const r = await fetch(`${API}/api/stats?window=${S.window}${S.lan ? `&lan=${encodeURIComponent(S.lan)}` : ""}`);
      if (!r.ok) return;
      S.stats = await r.json();
      S.lastFetch = Date.now();
      render();
    } catch { /* the next tick tries again */ }
  }

  function render() {
    const tr = S.stats; if (!tr) return;
    renderWan(tr);
    renderKpis(tr);
    renderChart(tr);
    renderBars(tr);
    renderMap(tr);
    renderDevices();
  }

  // ------------------------------------------------------------------ WAN strip
  function renderWan(tr) {
    const rt = tr.router;
    // The total card reads the WAN rate the poller reported. What that number is depends on the
    // backend: the demo fills it with the per-WAN sum; a real Peplink poll fills it with the sum
    // of the clients' live speeds, because `status.wan.connection` reports no per-WAN rate. The
    // per-WAN cards below read their own numbers - a real poll leaves them at zero, so they show
    // a dash rather than a rate the router never gave.
    const wanList = rt.wan || [];
    const wanDown = rt.wan_down_kbps || 0;
    const wanUp = rt.wan_up_kbps || 0;
    $("#wan-total-down").textContent = bps(wanDown * 1000);
    $("#wan-total-up").textContent = bps(wanUp * 1000);
    S.rateHistory.push([wanDown * 1000, wanUp * 1000]);
    if (S.rateHistory.length > 120) S.rateHistory.shift();
    drawSpark();

    // Per-WAN cards: the router's own status, and the rate each WAN reports. A WAN that
    // reports no rate (standby, or a poll that did not carry rates) shows a dash.
    for (const w of wanList) {
      const card = $(`#wan-${w.id}`);
      if (!card) continue;
      $(`#wan-${w.id}-name`).textContent = w.name || `WAN ${w.id}`;
      const led = $(`#wan-${w.id}-led`);
      led.className = "led " + (w.led === "green" ? "green" : w.led === "yellow" || w.led === "amber" ? "amber" : w.led === "red" ? "red" : "");
      $(`#wan-${w.id}-meta`).textContent = [w.status, w.type, w.uptime ? `up ${fmt(Math.round(w.uptime / 3600))}h` : null].filter(Boolean).join(" · ");
      if (w.down_kbps > 0 || w.up_kbps > 0) {
        $(`#wan-${w.id}-down`).textContent = bps(w.down_kbps * 1000);
        $(`#wan-${w.id}-up`).textContent = bps(w.up_kbps * 1000);
      } else {
        $(`#wan-${w.id}-down`).textContent = "—";
        $(`#wan-${w.id}-up`).textContent = "—";
      }
    }

    // Devices online: the router's client list. Names only - the payload has no IPs or MACs.
    const clients = rt.clients || [];
    $("#dev-online").textContent = `${clients.length}`;
    const wired = clients.filter(c => c.type === "ethernet").length;
    // A host that only knows who is online (the website) sends clients without a type; say
    // that, rather than counting every one of them as wireless.
    $("#dev-online-sub").textContent = clients.some(c => c.type)
      ? `${wired} wired · ${clients.length - wired} wireless`
      : "online now";
    const dot = $("#live-dot");
    dot.className = "live-dot" + (rt.ok ? "" : " stale");
    dot.title = rt.ok ? `last poll ${ago(rt.updated)}` : rt.error || "no router";
  }

  function drawSpark() {
    const svg = d3.select("#wan-spark");
    if (S.rateHistory.length < 2) { svg.selectAll("*").remove(); return; }
    const W = 200, H = 34, n = S.rateHistory.length;
    const x = d3.scaleLinear().domain([0, n - 1]).range([0, W]);
    const y = d3.scaleLinear().domain([0, d3.max(S.rateHistory, d => Math.max(d[0], d[1])) || 1]).range([H - 2, 2]);
    const area = d3.area().x((d, i) => x(i)).y0(H).y1(d => y(d[0])).curve(d3.curveCatmullRom);
    const line = d3.line().x((d, i) => x(i)).y(d => y(d[0])).curve(d3.curveCatmullRom);
    svg.selectAll("path.a").data([S.rateHistory]).join("path").attr("class", "a").attr("d", area).style("fill", "var(--accent)").style("fill-opacity", 0.13);
    svg.selectAll("path.l").data([S.rateHistory]).join("path").attr("class", "l").attr("d", line).attr("fill", "none").style("stroke", "var(--accent)").attr("stroke-width", 1.5);
  }

  // ------------------------------------------------------------------ KPIs
  function renderKpis(tr) {
    const t = tr.totals;
    $("#kpi-down").textContent = bytes(t.down);
    $("#kpi-up").textContent = bytes(t.up);
    $("#kpi-flows").textContent = fmt(t.flows);
    $("#kpi-devices").textContent = fmt(t.devices);
    $("#kpi-remotes").textContent = fmt(t.remotes);
    const buckets = Math.max(1, tr.timeline.length);
    const sub = `${tr.window} · ${tr.bucket >= 3600 ? Math.round(tr.bucket / 3600) + "h buckets" : tr.bucket >= 60 ? Math.round(tr.bucket / 60) + "m buckets" : tr.bucket + "s buckets"}`;
    $("#kpi-down-sub").textContent = sub;
    $("#kpi-up-sub").textContent = `avg ${bytes(t.up / buckets)} / bucket`;
    $("#kpi-flows-sub").textContent = `${fmt(Math.round(t.flows / buckets))} / bucket`;
    $("#kpi-devices-sub").textContent = tr.lan ? `filtered to ${tr.lan_name || tr.lan}` : "talking in this window";
    $("#kpi-remotes-sub").textContent = "distinct public hosts";
  }

  // ------------------------------------------------------------------ timeline chart
  function renderChart(tr) {
    const pts = tr.timeline || [];
    const wrap = $(".chart-wrap");
    const W = Math.max(320, wrap.clientWidth), H = 220;
    const svg = d3.select("#chart").attr("viewBox", `0 0 ${W} ${H}`);
    svg.selectAll("*").remove();
    if (pts.length === 0) {
      svg.append("text").attr("x", W / 2).attr("y", H / 2).attr("text-anchor", "middle")
        .style("fill", "var(--muted)").attr("font-size", 12).text("No traffic in this window");
      return;
    }
    const x = d3.scaleLinear().domain([pts[0].t, pts[pts.length - 1].t + tr.bucket]).range([0, W]);
    const y = d3.scaleLinear().domain([0, d3.max(pts, p => Math.max(p.up, p.down)) || 1]).nice().range([H - 18, 6]);
    const xAxis = d3.axisBottom(x).ticks(6).tickFormat(v => tr.window_s > 172800 ? dayClock(v) : clock(v));
    const yAxis = d3.axisLeft(y).ticks(4).tickFormat(bytes);
    svg.append("g").attr("transform", `translate(0,${H - 18})`).call(xAxis).call(g => g.selectAll("text").style("fill", "var(--muted)").attr("font-size", 10))
      .call(g => g.selectAll("line").style("stroke", "var(--line)")).call(g => g.select(".domain").style("stroke", "var(--line)"));
    svg.append("g").attr("transform", "translate(46,0)").call(yAxis).call(g => g.selectAll("text").style("fill", "var(--muted)").attr("font-size", 10))
      .call(g => g.selectAll("line").style("stroke", "var(--line)")).call(g => g.select(".domain").style("stroke", "var(--line)"));
    const inner = svg.append("g").attr("transform", "translate(46,0)");
    inner.append("g").selectAll("line").data(y.ticks(4)).join("line")
      .attr("x1", 0).attr("x2", W - 46).attr("y1", y).attr("y2", y).style("stroke", "var(--panel2)");

    // Scrub: the chart shows the whole window, and the scrubber selects a sub-window of it.
    // At 1 (now) everything is shown; dragging left narrows to the most recent slice.
    const startT = pts[0].t, endT = pts[pts.length - 1].t + tr.bucket;
    const span = endT - startT;
    const from = startT + span * (1 - S.scrub);
    const shown = pts.filter(p => p.t >= from);

    const area = d3.area().x(p => x(p.t)).y0(H - 18).y1(p => y(p.down)).curve(d3.curveMonotoneX);
    const line = d3.line().x(p => x(p.t)).y(p => y(p.down)).curve(d3.curveMonotoneX);
    const areaU = d3.area().x(p => x(p.t)).y0(H - 18).y1(p => y(p.up)).curve(d3.curveMonotoneX);
    const lineU = d3.line().x(p => x(p.t)).y(p => y(p.up)).curve(d3.curveMonotoneX);
    inner.append("path").datum(shown).attr("d", area).style("fill", "var(--accent)").style("fill-opacity", 0.13);
    inner.append("path").datum(shown).attr("d", areaU).style("fill", "var(--accent2)").style("fill-opacity", 0.12);
    inner.append("path").datum(shown).attr("d", line).attr("fill", "none").style("stroke", "var(--accent)").attr("stroke-width", 1.6);
    inner.append("path").datum(shown).attr("d", lineU).attr("fill", "none").style("stroke", "var(--accent2)").attr("stroke-width", 1.6);

    // Hover tooltip: nearest bucket.
    const tip = $("#chart-tip");
    svg.on("mousemove", ev => {
      const [mx] = d3.pointer(ev, svg.node());
      const t = x.invert(mx - 46);
      let best = null, bestD = Infinity;
      for (const p of shown) { const d = Math.abs(p.t - t); if (d < bestD) { bestD = d; best = p; } }
      if (!best) { tip.hidden = true; return; }
      tip.hidden = false;
      tip.innerHTML = `<b>${dayClock(best.t)}</b><br><span style="color:var(--accent)">↓ ${bytes(best.down)}</span> · <span style="color:var(--accent2)">↑ ${bytes(best.up)}</span>`;
      const box = wrap.getBoundingClientRect();
      tip.style.left = Math.min(box.width - 150, Math.max(0, mx - 60)) + "px";
      tip.style.top = "8px";
    }).on("mouseleave", () => { tip.hidden = true; });
  }

  // ------------------------------------------------------------------ bars
  // text is what the row shows on the right; value is the number the bar is drawn from. (They
  // were one argument, and every caller passed the formatted text, so the width was NaN% and
  // every bar drew full width.)
  // A row with a device key opens the device panel (js/device.js) on click; nm is its name.
  function barRow(label, text, value, max, cls, sub, device) {
    const pct = max > 0 && Number.isFinite(value) ? Math.min(100, Math.max(2, (value / max) * 100)) : 2;
    const open = device && device.key
      ? ` clickable" data-device="${esc(device.key)}" data-name="${esc(device.name || "")}" tabindex="0" role="button`
      : "";
    return `<div class="bar${open}"><div class="lbl"><span class="nm">${label}</span><span class="vl">${text}</span></div>
      <div class="track"><div class="fill ${cls}" style="width:${pct}%"></div></div>
      ${sub ? `<div class="sub">${sub}</div>` : ""}</div>`;
  }

  function renderBars(tr) {
    // Top talkers: devices by total, keyed by name (the payload has no IPs).
    const devs = (tr.devices || []).slice(0, 12);
    const devMax = d3.max(devs, d => d.up + d.down) || 1;
    $("#dev-bars").innerHTML = devs.length
      ? devs.map(d => barRow(esc(d.name || "Unknown device"), bytes(d.up + d.down), d.up + d.down, devMax, "",
          `${fmt(d.flows)} flows · ${d.remotes} host${d.remotes === 1 ? "" : "s"}`, { key: d.device_key, name: d.name })).join("")
      : `<div class="empty">No devices talked in this window.</div>`;
    $("#devices-sub").textContent = `${devs.length} shown`;

    // New & returning: from the inventory - devices first seen in the last 24 hours are "new"
    // (the panel's title says last 30 days, but a month of staggered first sightings would just
    // be the whole inventory), devices whose last sighting is 1-7 days ago after a first sighting
    // more than 7 days ago are "returning". The timestamps are unix seconds, so they are compared
    // as numbers, not Dates. A device whose first sighting is unknown (null) is neither.
    const inv = tr.inventory || [];
    const now = Date.now() / 1000;
    const news = inv.filter(d => d.first_seen && now - d.first_seen <= 86400).slice(0, 6);
    const returning = inv.filter(d => {
      const age = now - d.last_seen;
      return d.first_seen && d.last_seen && age > 86400 && age < 7 * 86400 && d.first_seen < now - 7 * 86400;
    }).slice(0, 6);
    let html = "";
    for (const d of news) html += barRow(esc(d.name || "Unknown device"), "new", 1, 1, "green", `first seen ${ago(d.first_seen)}`, { key: d.device_key, name: d.name });
    for (const d of returning) html += barRow(esc(d.name || "Unknown device"), "returning", 1, 1, "amber", `last seen ${ago(d.last_seen)}`, { key: d.device_key, name: d.name });
    $("#new-bars").innerHTML = html || `<div class="empty">Nothing new in the last 30 days.</div>`;

    // Companies
    const orgs = (tr.orgs || []).slice(0, 10);
    const orgMax = d3.max(orgs, o => o.up + o.down) || 1;
    $("#org-bars").innerHTML = orgs.length
      ? orgs.map(o => barRow(flag(o.cc) + esc(shortOrg(o.org) || "Unknown"), bytes(o.up + o.down), o.up + o.down, orgMax, "",
          o.asn ? `AS${fmt(o.asn)}${o.ncc > 1 ? ` · ${o.ncc} countries` : ""}` : null)).join("")
      : `<div class="empty">No data.</div>`;
    $("#orgs-sub").textContent = `${orgs.length} shown`;

    // Countries
    const countries = (tr.countries || []).slice(0, 10);
    const cMax = d3.max(countries, c => c.up + c.down) || 1;
    $("#country-bars").innerHTML = countries.length
      ? countries.map(c => barRow(flag(c.cc) + esc(c.country || c.cc), bytes(c.up + c.down), c.up + c.down, cMax, "magenta",
          `${c.remotes} host${c.remotes === 1 ? "" : "s"}`)).join("")
      : `<div class="empty">No geolocated traffic.</div>`;
    $("#countries-sub").textContent = `${countries.length} shown`;

    // Services
    const svcs = (tr.services || []).slice(0, 10);
    const sMax = d3.max(svcs, s => s.up + s.down) || 1;
    $("#service-bars").innerHTML = svcs.length
      ? svcs.map(s => barRow(esc(s.service || `${s.proto_name}/${s.rport || "*"}`), bytes(s.up + s.down), s.up + s.down, sMax, "amber",
          `${s.proto_name}${s.rport ? "/" + s.rport : ""} · ${s.devices} device${s.devices === 1 ? "" : "s"}`)).join("")
      : `<div class="empty">No data.</div>`;
    $("#services-sub").textContent = `${svcs.length} shown`;

    // Top remote hosts: company and country only - the payload has no IPs.
    const remotes = (tr.remotes || []).slice(0, 10);
    const rMax = d3.max(remotes, r => r.up + r.down) || 1;
    $("#remote-bars").innerHTML = remotes.length
      ? remotes.map(r => barRow(flag(r.cc) + esc(r.org || r.city || r.country || "Unknown host"), bytes(r.up + r.down), r.up + r.down, rMax, "",
          [place(r), r.ports.length ? r.ports.slice(0, 4).join(", ") : null].filter(Boolean).join(" · "))).join("")
      : `<div class="empty">No data.</div>`;
    $("#remotes-sub").textContent = `${remotes.length} shown`;
  }

  // ------------------------------------------------------------------ map
  async function initMap() {
    try {
      await TMMap.init("#worldmap", "#map-wrap", {
        onPointHover: (ev, p) => mapTip(ev, p),
        onPointLeave: () => { $("#map-tip").hidden = true; },
        onPointClick: p => TMMap.flyTo(p.lon, p.lat),
      });
      S.mapReady = true;
      // The buttons and the hint follow the view the map started in (the globe, or this browser's pick).
      setMapButtons(TMMap.view);
      renderMap(S.stats);
    } catch (err) {
      // The map is a panel; the rest of the page works without it. Say why, though - a silent
      // empty box is worse than a message.
      console.error("map failed to start", err);
      const wrap = $("#map-wrap");
      if (wrap && !wrap.querySelector(".map-error")) {
        const note = document.createElement("div");
        note.className = "map-error empty";
        note.style.cssText = "position:absolute;inset:0;display:flex;align-items:center;justify-content:center";
        note.textContent = "The map could not start. " + (err && err.message ? err.message : "");
        wrap.appendChild(note);
      }
    }
  }

  function renderMap(tr) {
    if (!S.mapReady || !tr) return;
    TMMap.setHome(S.home);
    const h = [S.home.lon, S.home.lat];
    const by = {}; for (const c of tr.countries || []) by[c.cc] = c.up + c.down;
    const pts = (tr.points || []).filter(p => p.lat != null);
    const max = d3.max(pts, p => p.up + p.down) || 1;
    const r = d3.scaleSqrt().domain([0, max]).range([2, 10]);
    TMMap.setLayer({
      // d3 interpolates the shading in script, so it needs the colours themselves: read the
      // theme's now; a theme change re-renders.
      shade: { by, from: cssVar("--shade-lo"), to: cssVar("--accent"), cls: "" },
      points: pts.map(p => ({
        lon: p.lon, lat: p.lat, r: r(p.up + p.down), cls: "dst", key: p.lat + "," + p.lon,
        tip: `${flag(p.cc)}<b>${esc(place(p))}</b><br><span style="color:var(--muted)">${esc(p.orgs.join(", "))}</span><br>
              <span style="color:var(--accent)">↓ ${bytes(p.down)}</span> · <span style="color:var(--accent2)">↑ ${bytes(p.up)}</span> · ${p.remotes} host${p.remotes === 1 ? "" : "s"}`,
      })),
      // Every destination gets its arc (the server sends at most 300), heaviest first.
      arcs: h ? pts.slice(0, 300).map(p => ({ from: h, to: [p.lon, p.lat], w: Math.sqrt((p.up + p.down) / max), cls: "" })) : [],
      labels: pts.slice(0, 6).map(p => ({ lon: p.lon, lat: p.lat, key: p.lat + "," + p.lon, text: shortOrg(p.orgs[0]) || p.city || "", sub: `${p.city || p.country || ""} · ${bytes(p.up + p.down)}` })),
    });
  }

  function mapTip(ev, p) {
    const tip = $("#map-tip"), box = $("#map-wrap").getBoundingClientRect();
    tip.hidden = false;
    tip.innerHTML = p.tip || "";
    tip.style.left = Math.min(box.width - 180, Math.max(0, ev.clientX - box.left + 14)) + "px";
    tip.style.top = Math.max(0, ev.clientY - box.top - 10) + "px";
  }

  // ------------------------------------------------------------------ devices tab
  // ------------------------------------------------------------------ devices tab
  // Online and Offline, each with its count. Online sorts by traffic right now, Offline by last
  // seen (newest first). Search matches name or vendor; the tag filter shows when any device has
  // a tag. The payload carries no IPs or MACs - the eye button is the only way to see those.
  // A device row is re-rendered every fetch, except while it is being edited.
  const D = { tab: "online", editing: null };
  const devName = d => d.name || d.vendor || "Unnamed device";

  function renderDevices() {
    const inv = S.stats?.inventory || [];
    const online = inv.filter(d => d.online), offline = inv.filter(d => !d.online);
    $("#dev-n-online").textContent = online.length;
    $("#dev-n-offline").textContent = offline.length;
    $("#inv-sub").textContent = `${inv.length} devices`;

    const tags = [...new Set(inv.flatMap(d => d.tags || []))].sort((a, b) => a.localeCompare(b));
    const tagSel = $("#dev-tag");
    const chosen = tagSel.value;
    tagSel.hidden = tags.length === 0;
    tagSel.innerHTML = `<option value="">All tags</option>` + tags.map(t => `<option value="${esc(t)}">${esc(t)}</option>`).join("");
    tagSel.value = tags.includes(chosen) ? chosen : "";

    if (D.editing) return; // keep the row being edited as the user left it
    const q = $("#dev-search").value.trim().toLowerCase();
    const tag = tagSel.value;
    let rows = (D.tab === "online" ? online : offline)
      .filter(d => !q || devName(d).toLowerCase().includes(q) || (d.vendor || "").toLowerCase().includes(q))
      .filter(d => !tag || (d.tags || []).includes(tag));
    rows = D.tab === "online"
      ? rows.sort((a, b) => (b.rate_bps || 0) - (a.rate_bps || 0) || devName(a).localeCompare(devName(b)))
      : rows.sort((a, b) => (b.last_seen || 0) - (a.last_seen || 0));
    $("#inv-col-now").textContent = D.tab === "online" ? "Traffic now" : "Last seen";
    const canEdit = !!HNM.edit;
    // A row with a key opens the device panel on click (js/device.js); the Edit button does not.
    $("#inv-table tbody").innerHTML = rows.map(d => `<tr data-key="${esc(d.device_key || "")}"${d.device_key
        ? ` class="clickable" data-device="${esc(d.device_key)}" data-name="${esc(devName(d))}" tabindex="0"` : ""}>
      <td><span class="dot ${d.online ? "ok" : "bad"}"></span><span class="dev-name">${esc(devName(d))}</span>
        ${d.name && d.vendor ? `<div class="dev-vendor">${esc(d.vendor)}</div>` : ""}</td>
      <td>${(d.tags || []).map(t => `<span class="tag">${esc(t)}</span>`).join(" ")}</td>
      <td class="num">${D.tab === "online" ? bps(d.rate_bps || 0) : (d.last_seen ? ago(d.last_seen) : "never")}</td>
      <td>${d.first_seen ? dayClock(d.first_seen) : ""}</td>
      <td class="dev-edit-col">${canEdit && d.device_key ? `<button class="ghost dev-edit" type="button">Edit</button>` : ""}</td>
    </tr>`).join("") || `<tr><td colspan="5" class="empty">${q || tag ? "No devices match." : D.tab === "online" ? "No devices online." : "No offline devices."}</td></tr>`;
    $$("#inv-table .dev-edit").forEach(b => b.addEventListener("click", () => editRow(b.closest("tr"))));
  }

  function editRow(tr) {
    const d = (S.stats?.inventory || []).find(x => x.device_key === tr.dataset.key);
    if (!d) return;
    D.editing = d.device_key;
    tr.innerHTML = `<td colspan="5"><form class="dev-form">
        <label>Name <input name="name" maxlength="60" value="${esc(d.name || "")}" placeholder="${esc(d.vendor || "Unnamed device")}"></label>
        <label>Tags <input name="tags" value="${esc((d.tags || []).join(", "))}" placeholder="comma, separated"></label>
        <button class="ghost" type="submit">Save</button> <button class="ghost dev-cancel" type="button">Cancel</button>
        <span class="dev-msg"></span></form></td>`;
    const form = tr.querySelector("form");
    form.querySelector(".dev-cancel").addEventListener("click", () => { D.editing = null; renderDevices(); });
    form.addEventListener("submit", async e => {
      e.preventDefault();
      const body = {
        device_key: d.device_key,
        name: form.name.value,
        tags: form.tags.value.split(",").map(t => t.trim()).filter(Boolean),
      };
      try {
        const r = await fetch(`${API}/api/devices/edit`, {
          method: "POST", headers: { "Content-Type": "application/json", "X-HNM": "1" }, body: JSON.stringify(body),
        });
        if (!r.ok) { form.querySelector(".dev-msg").textContent = `not saved (${r.status})`; return; }
        D.editing = null;
        fetchStats();
      } catch { form.querySelector(".dev-msg").textContent = "not saved"; }
    });
    form.name.focus();
  }

  // The panels below the map sit in three tabs: Devices, Destinations, Services. The choice is
  // this browser's (localStorage, guarded: a browser that cannot store just starts on Devices).
  const PANES = ["devices", "destinations", "services"];
  function showPane(name) {
    if (!PANES.includes(name)) name = "devices";
    $$(".pane-tab").forEach(b => { const on = b.dataset.pane === name; b.classList.toggle("on", on); b.setAttribute("aria-selected", on ? "true" : "false"); });
    $$("section.grid[data-pane]").forEach(g => { g.hidden = g.dataset.pane !== name; });
  }
  $$(".pane-tab").forEach(b => b.addEventListener("click", () => {
    showPane(b.dataset.pane);
    try { localStorage.setItem("hnm-pane", b.dataset.pane); } catch { /* not stored */ }
  }));
  showPane((() => { try { return localStorage.getItem("hnm-pane"); } catch { return null; } })());

  $$(".dev-tab").forEach(b => b.addEventListener("click", () => {
    D.tab = b.dataset.dev; D.editing = null;
    $$(".dev-tab").forEach(x => { x.classList.toggle("on", x === b); x.setAttribute("aria-selected", x === b ? "true" : "false"); });
    renderDevices();
  }));
  $("#dev-search").addEventListener("input", () => renderDevices());
  $("#dev-tag").addEventListener("change", () => renderDevices());

  // ------------------------------------------------------------------ IP/MAC panel (admin only)
  async function showIps() {
    const panel = $("#ip-panel"), btn = $("#btn-ips");
    if (!panel.hidden) { panel.hidden = true; btn.classList.remove("on"); return; }
    panel.hidden = false; btn.classList.add("on");
    const list = $("#ip-list");
    list.innerHTML = `<div class="empty">Loading…</div>`;
    // A remote host (the website) sets HNM.reveal: it hands out one value per click by the
    // device's opaque key, never a list. The home service leaves it unset and keeps the list.
    if (HNM.reveal) { showRevealList(list); return; }
    try {
      const r = await fetch(`${API}/api/devices/ips`);
      if (!r.ok) { list.innerHTML = `<div class="empty">Not allowed (${r.status}).</div>`; return; }
      const devices = await r.json();
      list.innerHTML = devices.map(d => `<div class="ip-device">
        <div class="nm">${esc(d.name || d.mac)}${d.online ? " · online" : ""}</div>
        <div class="mac">${esc(d.mac)}${d.vendor ? " · " + esc(d.vendor) : ""}</div>
        <div class="ips">${d.ips.map(ip => `<span>${esc(ip.ip)}</span>`).join("") || "<span>no IPs yet</span>"}</div>
      </div>`).join("") || `<div class="empty">No devices yet.</div>`;
    } catch { list.innerHTML = `<div class="empty">Could not load.</div>`; }
  }

  // The per-click variant: the devices come from the stats payload (names and keys only), and
  // each IP or MAC button asks HNM.reveal for that one value.
  function showRevealList(list) {
    const devices = ((S.stats && S.stats.inventory) || []).filter(d => d.device_key);
    list.innerHTML = devices.map(d => `<div class="ip-device">
        <div class="nm">${esc(d.name || "Unnamed device")}${d.online ? " · online" : ""}</div>
        <div class="ips">
          <button class="ghost reveal" data-kind="ip" data-key="${esc(d.device_key)}">Show IP</button>
          <button class="ghost reveal" data-kind="mac" data-key="${esc(d.device_key)}">Show MAC</button>
        </div>
      </div>`).join("") || `<div class="empty">No devices yet.</div>`;
    list.querySelectorAll("button.reveal").forEach(b => b.addEventListener("click", async () => {
      b.disabled = true;
      try {
        const r = await fetch(`${HNM.reveal}?kind=${b.dataset.kind}&device=${encodeURIComponent(b.dataset.key)}`);
        const span = document.createElement("span");
        // 404: the site has no address for this device yet (home has not pushed it). 401/403:
        // the session is not an admin's. Anything else is the server's own failure.
        span.textContent = r.ok ? (await r.json()).value
          : r.status === 404 ? "not available yet"
          : r.status === 401 || r.status === 403 ? `not allowed (${r.status})`
          : `failed (${r.status})`;
        b.replaceWith(span);
      } catch { b.disabled = false; }
    }));
  }

  // ------------------------------------------------------------------ tabs + controls
  function setTab(name) {
    for (const t of document.querySelectorAll(".tab")) t.classList.toggle("on", t.dataset.tab === name);
    for (const v of document.querySelectorAll("main[id^='view-']")) v.hidden = v.id !== `view-${name}`;
    if (name === "devices") renderDevices();
    window.dispatchEvent(new CustomEvent("hnm-tab", { detail: name }));
  }

  document.querySelectorAll(".tab").forEach(t => t.addEventListener("click", () => setTab(t.dataset.tab)));

  // A link like #health or #link opens that tab (the rules are in tabs.js: #link, #ptp and
  // #ptp-link all open PTP Link; #settings… is settings.js's). A tab that shows itself only once
  // its data loads (PTP Link) is tried again for a few seconds.
  function openFromHash(tries = 0) {
    const name = window.HNMTabs ? HNMTabs.fromHash(location.hash) : null;
    if (!name) return;
    const tab = document.querySelector(`.tab[data-tab="${CSS.escape(name)}"]`);
    if (!tab) return;
    if (tab.hidden) { if (tries < 16) setTimeout(() => openFromHash(tries + 1), 500); return; }
    if (!tab.classList.contains("on")) setTab(name);
  }
  window.addEventListener("hashchange", () => openFromHash());
  openFromHash();
  document.querySelectorAll("#windows button").forEach(b => b.addEventListener("click", () => {
    document.querySelectorAll("#windows button").forEach(x => x.classList.toggle("on", x === b));
    S.window = b.dataset.w;
    fetchStats();
  }));
  $("#scrub").addEventListener("input", e => { S.scrub = +e.target.value / 100; if (S.stats) renderChart(S.stats); });
  $("#btn-ips").addEventListener("click", showIps);
  $("#ip-close").addEventListener("click", () => { $("#ip-panel").hidden = true; $("#btn-ips").classList.remove("on"); });
  $("#map-flat").addEventListener("click", () => { TMMap.setView("flat"); setMapButtons("flat"); });
  $("#map-globe").addEventListener("click", () => { TMMap.setView("globe"); setMapButtons("globe"); });
  $("#map-in").addEventListener("click", () => TMMap.zoomBy(1.6));
  $("#map-out").addEventListener("click", () => TMMap.zoomBy(1 / 1.6));
  $("#map-reset").addEventListener("click", () => TMMap.reset());

  // Full screen: the whole map panel (canvas, labels, Flat/Globe/zoom buttons) fills the screen,
  // through the Fullscreen API where the browser has it and a fixed overlay where it does not
  // (iPhone Safari, for one). Esc or the ✕ brings it back; the panel's own size returns with it, and
  // map.js re-lays the map out on any change of size, so the globe fills either box and keeps spinning.
  const mapPanel = document.querySelector(".map-panel");
  const fsElement = () => document.fullscreenElement || document.webkitFullscreenElement || null;
  const isFull = () => fsElement() === mapPanel || mapPanel.classList.contains("map-overlay");
  function showFull(on) {
    mapPanel.classList.toggle("map-full", on);
    document.body.classList.toggle("map-full-open", on);
    $("#map-exit").hidden = !on;
    $("#map-full").setAttribute("aria-pressed", on);
    $("#map-full").title = on ? "Leave full screen (Esc)" : "Full screen";
  }
  async function enterFull() {
    const request = mapPanel.requestFullscreen || mapPanel.webkitRequestFullscreen;
    if (request) {
      try { await request.call(mapPanel); showFull(true); return; } catch { /* refused: use the overlay */ }
    }
    mapPanel.classList.add("map-overlay");
    showFull(true);
  }
  async function leaveFull() {
    if (fsElement()) {
      const exit = document.exitFullscreen || document.webkitExitFullscreen;
      try { await exit.call(document); } catch { /* already out */ }
    }
    mapPanel.classList.remove("map-overlay");
    showFull(false);
  }
  $("#map-full").addEventListener("click", () => isFull() ? leaveFull() : enterFull());
  $("#map-exit").addEventListener("click", leaveFull);
  // Esc in the API's full screen is the browser's; this keeps the page in step with it.
  for (const ev of ["fullscreenchange", "webkitfullscreenchange"])
    document.addEventListener(ev, () => { if (!fsElement() && !mapPanel.classList.contains("map-overlay")) showFull(false); });
  document.addEventListener("keydown", e => { if (e.key === "Escape" && mapPanel.classList.contains("map-overlay")) leaveFull(); });
  function setMapButtons(view) {
    $("#map-flat").classList.toggle("on", view === "flat");
    $("#map-globe").classList.toggle("on", view === "globe");
    $("#map-hint").textContent = view === "globe"
      ? "drag to spin · scroll to zoom · click a dot to fly there"
      : "scroll to zoom · drag to pan · click a dot to fly there";
  }

  // ------------------------------------------------------------------ boot
  // The eye button is the only way IPs or MACs leave the host, so the host decides who sees it
  // (window.HNM.admin). It starts hidden in the page; showing it here means a viewer the host
  // did not mark as admin never gets the button, let alone the endpoint behind it.
  if (HNM.admin) $("#btn-ips").hidden = false;

  window.addEventListener("resize", () => { if (S.stats) { renderChart(S.stats); if (S.mapReady) TMMap.reset(); } });
  // A theme change: most marks paint with var(--name) and follow by themselves; the country
  // shading is interpolated in script from the theme's colours, so redraw everything once.
  window.addEventListener("hnm-theme", () => { if (S.stats) render(); });
  fetchStats();
  initMap();
  setInterval(fetchStats, 5000);
})();