/* The status line at the top of every page: "All clear", or the number of open issues with the
   worst one named, and when home last reported. Reads ${api}/api/status every 15 seconds (home's
   own issues at home; the site's open alerts on the website). Tap it for the list. Names only -
   the answer never carries an address. It places itself under the page header, or at the very
   top of a page that has none (home's settings page). */
(() => {
  const HNM = window.HNM || {};
  const API = HNM.api || "";
  const EVERY = HNM.statusMs || 15000;
  const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  const ago = s => s < 60 ? `${Math.max(0, s | 0)}s ago` : s < 3600 ? `${(s / 60) | 0} min ago` : s < 86400 ? `${(s / 3600) | 0} h ago` : `${(s / 86400) | 0} d ago`;
  const clock = ts => new Date(ts * 1000).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" });

  const bar = document.createElement("div");
  bar.className = "status-line";
  bar.id = "status-line";
  bar.setAttribute("role", "status");
  bar.setAttribute("aria-live", "polite");
  bar.innerHTML = `<button type="button" class="sl-main" aria-expanded="false" aria-controls="sl-list">
      <span class="sl-dot"></span><span class="sl-text">Checking…</span></button>
    <span class="sl-when"></span>
    <div class="sl-list" id="sl-list" hidden></div>`;
  const header = document.querySelector("header.top");
  if (header) header.after(bar); else document.body.prepend(bar);
  const main = bar.querySelector(".sl-main"), list = bar.querySelector(".sl-list");
  main.addEventListener("click", () => {
    if (!list.innerHTML) return;
    list.hidden = !list.hidden;
    main.setAttribute("aria-expanded", list.hidden ? "false" : "true");
  });

  let last = null; // the newest answer, for the "ago" tick between fetches
  function render() {
    const d = last;
    if (!d) return;
    const issues = d.issues || [];
    const worst = issues[0];
    bar.dataset.level = !worst ? "ok" : worst.severity === "critical" ? "bad" : worst.severity === "warning" ? "warn" : "info";
    bar.querySelector(".sl-text").innerHTML = !worst
      ? "All clear"
      : `<b>${issues.length} open issue${issues.length === 1 ? "" : "s"}</b> · ${esc(worst.title)}`;
    const skew = Date.now() / 1000 - d.now; // this browser's clock against the server's
    bar.querySelector(".sl-when").textContent = d.last_report
      ? `Last report ${clock(d.last_report)} · ${ago(Date.now() / 1000 - skew - d.last_report)}`
      : "No report from home yet";
    list.innerHTML = issues.map(i => `<div class="sl-item sl-${esc(i.severity)}"><span class="sl-dot"></span>
        <div><b>${esc(i.title)}</b>${i.detail ? `<div class="sl-detail">${esc(i.detail)}</div>` : ""}
        <div class="sl-since">since ${clock(i.since)} · ${ago(d.now - i.since)}</div></div></div>`).join("");
    if (!issues.length) { list.hidden = true; main.setAttribute("aria-expanded", "false"); }
    main.disabled = !issues.length;
  }

  async function load() {
    try {
      const r = await fetch(`${API}/api/status`, { cache: "no-store" });
      if (r.status === 401 || r.status === 403) {
        bar.dataset.level = "warn";
        bar.querySelector(".sl-text").textContent = "Signed out - reload to sign in";
        return;
      }
      if (!r.ok) return;
      last = await r.json();
      render();
    } catch { /* the next tick tries again */ }
  }
  load();
  setInterval(load, EVERY);
  setInterval(render, 10000); // keep "ago" moving between fetches
})();
