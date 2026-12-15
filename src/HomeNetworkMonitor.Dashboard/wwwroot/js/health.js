/* The Health tab: the key machines (up or down, response time, uptime over 24 hours and 7 days,
   and the last day in half-hour slots), each WAN (its state, data use today and this period against
   its cap, and the router's health-check figures when there are any), the failover timeline, and
   which Tailscale devices are online. Reads ${api}/api/checks every 30 seconds while the tab is
   open. Names only - the payload carries no host and no address. Colours are theme variables. */
(() => {
  const HNM = window.HNM || {};
  const API = HNM.api || "";
  const $ = s => document.querySelector(s);
  const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  const bytes = b => b == null ? "—" : b >= 1e12 ? `${(b / 1e12).toFixed(2)} TB` : b >= 1e9 ? `${(b / 1e9).toFixed(1)} GB` : b >= 1e6 ? `${(b / 1e6).toFixed(0)} MB` : `${Math.round(b / 1e3)} kB`;
  const span = s => { s = Math.max(0, s | 0); if (s < 60) return "under a minute"; const d = Math.floor(s / 86400), h = Math.floor(s % 86400 / 3600), m = Math.floor(s % 3600 / 60); return d ? `${d}d ${h}h` : h ? `${h}h ${m}m` : `${m} min`; };
  const clock = ts => new Date(ts * 1000).toLocaleString([], { weekday: "short", hour: "numeric", minute: "2-digit" });
  const day = iso => iso ? new Date(`${iso}T00:00`).toLocaleDateString([], { month: "short", day: "numeric" }) : "";
  const pct = v => v == null ? "—" : `${v >= 99.95 ? 100 : v.toFixed(v >= 99 ? 2 : 1)}%`;
  const STATE = { up: ["ok", "Up"], standby: ["warn", "Standby"], down: ["bad", "Down"], disabled: ["", "Disabled"] };

  let data = null, visible = false, timer = null;

  async function load() {
    clearTimeout(timer);
    timer = setTimeout(load, visible ? 30000 : 120000);
    try {
      const r = await fetch(`${API}/api/checks`, { cache: "no-store" });
      if (r.status === 404) { data = { missing: true }; }
      else if (!r.ok) return;
      else data = await r.json();
      if (visible) render();
    } catch { /* next tick */ }
  }

  // Where the Health settings are: a link to the Settings tab at home, words on the website
  // (home's settings are edited at home; the site's Settings tab has the site's own).
  const SETTINGS = HNM.edit ? `<a href="#settings-health">Settings → Health → Key machines</a>` : "home's Settings → Health → Key machines";

  function machines(d) {
    if (!d.machines.length)
      return `<div class="empty hl-hint">No key machines yet — add them in ${SETTINGS} (Name = host or host:port).
        Watched Tailscale devices (Settings → Alerts) are for alerts only; they do not add machines here.</div>`;
    return `<div class="hl-grid">${d.machines.map(m => {
      const cls = m.up == null ? "" : m.up ? "ok" : "bad";
      const state = m.up == null ? "Not checked yet" : `${m.up ? "Up" : "Down"}${m.since ? ` for ${span(d.t - m.since)}` : ""}`;
      const strip = (m.strip || []).map(v => `<i class="${v == null ? "s-none" : v >= 0.999 ? "s-ok" : v > 0 ? "s-part" : "s-bad"}"></i>`).join("");
      return `<div class="hl-card">
        <div class="hl-head"><span class="dot ${cls}"></span><b>${esc(m.name)}</b>
          <span class="hl-rtt">${m.up && m.rtt_ms != null ? `${m.rtt_ms < 1 ? "<1" : Math.round(m.rtt_ms)} ms` : ""}</span></div>
        <div class="hl-sub">${esc(state)} · ${esc(m.method || "")}</div>
        <div class="hl-uptime"><span>24 h <b>${pct(m.uptime_24h)}</b></span><span>7 days <b>${pct(m.uptime_7d)}</b></span></div>
        <div class="hl-strip" title="The last 24 hours, half an hour per bar">${strip}</div>
      </div>`;
    }).join("")}</div>`;
  }

  function wans(d) {
    if (!d.wans.length) return `<div class="empty">No WAN reading from the router yet.</div>`;
    const source = d.usage_source ? "" : `<div class="empty">Data use needs the router's SNMP community (settings, Router).</div>`;
    return source + `<div class="hl-grid">${d.wans.map(w => {
      const [cls, word] = STATE[w.state] || ["", w.state];
      const used = w.period_down_bytes + w.period_up_bytes;
      const capPct = w.cap_used_percent;
      const barCls = capPct == null ? "" : capPct >= 100 ? "bad" : capPct >= d.cap_warn_percent ? "warn" : "ok";
      return `<div class="hl-card">
        <div class="hl-head"><span class="dot ${cls}"></span><b>${esc(w.name)}</b><span class="hl-pill ${cls}">${word}</span></div>
        <div class="hl-sub">${esc(w.status || "")}${w.since ? ` · since ${clock(w.since)}` : ""}</div>
        <div class="hl-rows">
          <div><span>Latency / loss</span><b>${w.latency_ms == null ? "—" : `${Math.round(w.latency_ms)} ms`} / ${w.loss_percent == null ? "—" : `${w.loss_percent}%`}</b></div>
          <div><span>Today</span><b>↓ ${bytes(w.today_down_bytes)} · ↑ ${bytes(w.today_up_bytes)}</b></div>
          <div><span>Since ${esc(day(w.period_start))}</span><b>${bytes(used)}${w.cap_gb ? ` of ${w.cap_gb} GB` : ""}</b></div>
        </div>
        ${capPct == null ? `<div class="hl-sub">No cap set.</div>`
          : `<div class="hl-cap ${barCls}" role="meter" aria-valuenow="${capPct}" aria-valuemin="0" aria-valuemax="100" aria-label="Data cap used"><i style="width:${Math.min(100, capPct)}%"></i></div>
             <div class="hl-sub">${capPct}% of the cap · warning at ${d.cap_warn_percent}%</div>`}
      </div>`;
    }).join("")}</div>`;
  }

  function timeline(d) {
    if (!d.wan_events.length) return `<div class="empty">No WAN changes in the last 7 days.</div>`;
    return `<ol class="hl-timeline">${d.wan_events.map(e => {
      const [cls, word] = STATE[e.to] || ["", e.to];
      const from = e.from ? (STATE[e.from] || ["", e.from])[1] : null;
      return `<li><span class="hl-when">${clock(e.t)}</span><span class="dot ${cls}"></span>
        <span><b>${esc(e.name)}</b> ${from ? `${esc(from)} → ` : ""}${esc(word)}${e.detail && e.detail.toLowerCase() !== word.toLowerCase() ? ` <span class="hl-detail">· ${esc(e.detail)}</span>` : ""}</span></li>`;
    }).join("")}</ol>`;
  }

  function tailscale(d) {
    const t = d.tailscale;
    if (!t) return `<div class="empty">Not read yet.</div>`;
    if (!t.ok) return `<div class="empty">Could not read Tailscale: ${esc(t.error || "unknown error")}</div>`;
    return `<div class="hl-sub">${t.online} of ${t.total} online</div><div class="hl-peers">${t.peers.map(p =>
      `<span class="hl-peer${p.online ? "" : " off"}"><span class="dot ${p.online ? "ok" : ""}"></span>${esc(p.name)}${p.self ? " (this machine)" : ""}${!p.online && p.last_seen ? ` <span class="hl-detail">${span(d.t - p.last_seen)} ago</span>` : ""}</span>`).join("")}</div>`;
  }

  function render() {
    const box = $("#health-body");
    if (!box) return;
    if (!data) { box.innerHTML = `<section class="panel"><div class="empty">Loading…</div></section>`; return; }
    if (data.missing || !data.t) { box.innerHTML = `<section class="panel"><div class="empty">No health report from home yet.</div></section>`; return; }
    // Four cards, one at a time: a sub-tab per card, and the last one picked is remembered.
    const cards = [
      ["machines", "Key machines", HNM.edit ? `checked every 30 s · <a href="#settings-health">Edit in Settings</a>` : "checked every 30 s", machines(data)],
      ["internet", "Internet", [data.usage_source === "rates" ? "data use from rates (demo)" : "",
        data.wans.length && data.wans.every(w => w.latency_ms == null) ? "latency and loss not read from the router yet" : ""].filter(Boolean).join(" · "), wans(data)],
      ["failover", "Failover timeline", "last 7 days", timeline(data)],
      ["tailscale", "Tailscale", data.tailscale && data.tailscale.checked ? `read ${clock(data.tailscale.checked)}` : "", tailscale(data)],
    ];
    const show = HNMTabs.pick(null, HNMTabs.recall(PANE_KEY), cards.map(c => c[0]));
    box.innerHTML = `<div class="pane-tabs hl-tabs" role="tablist" aria-label="Health">${cards.map(([key, title]) =>
        `<button class="pane-tab${key === show ? " on" : ""}" type="button" role="tab" data-hl="${key}" aria-selected="${key === show}">${title}</button>`).join("")}</div>` +
      cards.map(([key, title, sub, body]) =>
        `<section class="panel" data-hl-pane="${key}" role="tabpanel"${key === show ? "" : " hidden"}><div class="panel-head"><h2>${title}</h2><span class="panel-sub">${sub}</span></div>${body}</section>`).join("");
    box.querySelectorAll("[data-hl]").forEach(b => b.addEventListener("click", () => {
      HNMTabs.remember(PANE_KEY, b.dataset.hl);
      box.querySelectorAll("[data-hl]").forEach(x => { x.classList.toggle("on", x === b); x.setAttribute("aria-selected", x === b); });
      box.querySelectorAll("[data-hl-pane]").forEach(p => { p.hidden = p.dataset.hlPane !== b.dataset.hl; });
    }));
  }
  const PANE_KEY = "hnm-health-pane";

  window.addEventListener("hnm-tab", e => {
    visible = e.detail === "health";
    if (visible) { render(); load(); }
  });
  load();
})();
