/* The Alerts tab: what is open now, the rules (each can be turned off or snoozed), and the history.
   Reads ${api}/api/alerts - home's own alerts at home; on the website, everything home raised plus
   the site's own "home has gone quiet", with whether each was mailed. A rule change posts to
   ${api}/api/alerts/rules: home applies it at once; the website hands it to home with its next push
   answer, so it shows there within half a minute. Names only. Colours are theme variables. */
(() => {
  const HNM = window.HNM || {};
  const API = HNM.api || "";
  const $ = s => document.querySelector(s);
  const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  const when = iso => iso ? new Date(iso).toLocaleString([], { month: "short", day: "numeric", hour: "numeric", minute: "2-digit" }) : "";
  const clock = ts => new Date(ts * 1000).toLocaleString([], { weekday: "short", hour: "numeric", minute: "2-digit" });
  const span = ms => { const s = Math.max(0, ms / 1000 | 0); if (s < 60) return "under a minute"; const d = Math.floor(s / 86400), h = Math.floor(s % 86400 / 3600), m = Math.floor(s % 3600 / 60); return d ? `${d}d ${h}h` : h ? `${h}h ${m}m` : `${m} min`; };
  const dot = sev => sev === "critical" ? "bad" : sev === "warning" ? "warn" : "";
  const csrf = () => (document.querySelector('meta[name="csrf"]') || {}).content;

  let data = null, visible = false, timer = null, note = "";

  async function load() {
    clearTimeout(timer);
    timer = setTimeout(load, visible ? 15000 : 60000);
    try {
      const r = await fetch(`${API}/api/alerts`, { cache: "no-store" });
      if (!r.ok) return;
      data = await r.json();
      const n = $("#alerts-n");
      if (n) n.textContent = data.open ? String(data.open) : "";
      if (visible) render();
    } catch { /* next tick */ }
  }

  async function change(body) {
    note = "Saving…"; render();
    try {
      const headers = { "Content-Type": "application/json", "X-HNM": "1" };
      const token = csrf();
      // The website's antiforgery header (home's endpoint takes the X-HNM header instead).
      if (token) headers["X-CSRF-TOKEN"] = token;
      const r = await fetch(`${API}/api/alerts/rules`, { method: "POST", headers, body: JSON.stringify(body) });
      const answer = r.ok ? await r.json() : null;
      note = !r.ok ? `Could not save (${r.status}).` : answer.pending ? "Sent to home - it applies within half a minute." : "Saved.";
    } catch { note = "Could not save."; }
    await load();
    render();
  }

  function rules(d) {
    const can = d.editable || d.rules_editable;
    if (!d.rules || !d.rules.length)
      return `<div class="empty">${d.rules_pending ? "Home has not sent its rules yet." : "No rules."}</div>`;
    const now = Date.now() / 1000;
    return `<div class="al-rules">${d.rules.map(r => {
      const snoozed = r.snoozed_until && r.snoozed_until > now;
      const state = !r.enabled ? "Off" : snoozed ? `Snoozed until ${clock(r.snoozed_until)}` : "On";
      const cls = !r.enabled ? "" : snoozed ? "warn" : "ok";
      const buttons = !can ? "" : `<div class="al-acts">
          <button type="button" class="ghost" data-rule="${esc(r.rule)}" data-enabled="${r.enabled ? "0" : "1"}">${r.enabled ? "Turn off" : "Turn on"}</button>
          ${!r.enabled ? "" : snoozed
            ? `<button type="button" class="ghost" data-rule="${esc(r.rule)}" data-snooze="0">Resume</button>`
            : [[60, "1 h"], [480, "8 h"], [1440, "1 day"]].map(([m, l]) => `<button type="button" class="ghost" data-rule="${esc(r.rule)}" data-snooze="${m}">Snooze ${l}</button>`).join("")}
        </div>`;
      return `<div class="al-rule"><div class="al-rule-h"><span class="dot ${cls}"></span><b>${esc(r.label || r.rule)}</b><span class="al-state">${esc(state)}</span></div>
        <div class="hl-sub">${esc(r.description || "")}</div>${buttons}</div>`;
    }).join("")}</div>${note ? `<div class="hl-sub al-note">${esc(note)}</div>` : ""}`;
  }

  function item(a, open) {
    const mail = a.mailed ? ` · mailed ${when(a.mailed)}` : a.mail_note ? ` · ${esc(a.mail_note)}` : "";
    const end = a.cleared
      ? `Recovered ${when(a.cleared)} after ${span(Date.parse(a.cleared) - Date.parse(a.raised))}${a.clear_detail ? ` · ${esc(a.clear_detail)}` : ""}`
      : `Open for ${span(Date.now() - Date.parse(a.raised))}`;
    return `<li class="al-item${open ? " open" : ""}"><span class="dot ${dot(a.severity)}"></span><div>
      <div><b>${esc(a.title)}</b> <span class="hl-detail">${when(a.raised)}${a.source === "site" ? " · from the website" : ""}</span></div>
      ${a.detail ? `<div class="hl-sub">${esc(a.detail)}</div>` : ""}
      <div class="hl-sub">${end}${mail}</div></div></li>`;
  }

  function render() {
    const box = $("#alerts-body");
    if (!box) return;
    if (!data) { box.innerHTML = `<section class="panel"><div class="empty">Loading…</div></section>`; return; }
    const open = data.alerts.filter(a => !a.cleared);
    const past = data.alerts.filter(a => a.cleared);
    // Three cards, one at a time: a sub-tab each, the last one picked remembered.
    const cards = [
      ["open", "Open", open.length ? `${open.length} open` : "", open.length ? `<ol class="al-list">${open.map(a => item(a, true)).join("")}</ol>` : `<div class="empty">Nothing open. All clear.</div>`],
      ["rules", "Rules", data.editable || data.rules_editable ? "turn off or snooze" : "", rules(data)],
      ["history", "History", `last ${data.alerts.length}`, past.length ? `<ol class="al-list">${past.map(a => item(a, false)).join("")}</ol>` : `<div class="empty">No alerts yet.</div>`],
    ];
    const show = HNMTabs.pick(null, HNMTabs.recall(PANE_KEY), cards.map(c => c[0]));
    box.innerHTML = `<div class="pane-tabs" role="tablist" aria-label="Alerts">${cards.map(([key, title]) =>
        `<button class="pane-tab${key === show ? " on" : ""}" type="button" role="tab" data-al="${key}" aria-selected="${key === show}">${title}${key === "open" && open.length ? ` <span class="dev-n">${open.length}</span>` : ""}</button>`).join("")}</div>` +
      cards.map(([key, title, sub, body]) =>
        `<section class="panel" data-al-pane="${key}" role="tabpanel"${key === show ? "" : " hidden"}><div class="panel-head"><h2>${title}</h2><span class="panel-sub">${sub}</span></div>${body}</section>`).join("");
    box.querySelectorAll("[data-al]").forEach(b => b.addEventListener("click", () => {
      HNMTabs.remember(PANE_KEY, b.dataset.al);
      box.querySelectorAll("[data-al]").forEach(x => { x.classList.toggle("on", x === b); x.setAttribute("aria-selected", x === b); });
      box.querySelectorAll("[data-al-pane]").forEach(p => { p.hidden = p.dataset.alPane !== b.dataset.al; });
    }));
    for (const b of box.querySelectorAll("button[data-rule]"))
      b.addEventListener("click", () => change({
        rule: b.dataset.rule,
        ...(b.dataset.enabled != null ? { enabled: b.dataset.enabled === "1" } : {}),
        ...(b.dataset.snooze != null ? { snooze_minutes: Number(b.dataset.snooze) } : {}),
      }));
  }

  const PANE_KEY = "hnm-alerts-pane";
  window.addEventListener("hnm-tab", e => {
    visible = e.detail === "alerts";
    if (visible) { note = ""; render(); load(); }
  });
  load();
})();
