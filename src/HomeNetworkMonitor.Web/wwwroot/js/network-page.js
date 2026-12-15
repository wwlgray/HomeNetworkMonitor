/* The site's dashboard page: the offline banner and the "Request older history" button. These live
   here, not in the shared front end - home serves its own dashboard and never needs either. */
(() => {
  const $ = s => document.querySelector(s);
  const banner = $("#offline-banner");
  const fmtMin = n => n <= 1 ? "a minute" : n + " min";

  // ---- offline banner: the state endpoint says it, and a failed fetch says it too.
  // The banner lives here (the site's view), not in the shared front end: home's own
  // dashboard is served by home and never needs it.
  let lastGood = null; // ms timestamp of the newest snapshot we have seen, or null
  async function pollState() {
    let st = null;
    try {
      const r = await fetch("/network/state", { cache: "no-store" });
      if (r.ok) st = await r.json();
    } catch { /* below */ }
    if (st) showHistory(st);
    if (st && st.offline === false) {
      lastGood = st.as_of ? Date.parse(st.as_of) : Date.now();
      banner.hidden = true;
      return;
    }
    if (st && st.as_of) lastGood = Date.parse(st.as_of);
    const mins = lastGood ? Math.max(1, Math.round((Date.now() - lastGood) / 60000)) : null;
    banner.textContent = mins === null
      ? "Home has not reported yet."
      : "Home last reported " + fmtMin(mins) + " ago.";
    banner.hidden = false;
  }
  // ---- history status: "pending" while home has unanswered requests, "filled" once the
  // request filed from this page has been answered (its last-filled time moves past it).
  let filedAt = null; // ms timestamp of the request filed from this page
  function showHistory(st) {
    const status = $("#history-status");
    if (st.history_pending > 0) { status.textContent = "pending - home will answer on its next push"; return; }
    if (filedAt && st.history_last_filled && Date.parse(st.history_last_filled) >= filedAt) {
      status.textContent = "filled - older history is in the charts";
      filedAt = null;
    }
  }

  pollState();
  setInterval(pollState, 30000);

  // ---- history button: file a request for the 30 days before the current window.
  // Home answers it on its next push; the push response carries pending requests back,
  // so the status line shows pending until the range lands.
  const btn = $("#history-btn"), status = $("#history-status");
  btn.addEventListener("click", async () => {
    if (btn.disabled) return;
    btn.disabled = true;
    status.textContent = "filing…";
    try {
      const to = new Date(), from = new Date(to.getTime() - 30 * 86400000);
      const body = new URLSearchParams({
        from: from.toISOString(),
        to: to.toISOString(),
      });
      const r = await fetch("/network/history", {
        method: "POST",
        headers: {
          "Content-Type": "application/x-www-form-urlencoded",
          "X-CSRF-TOKEN": document.querySelector('meta[name="csrf"]').content,
        },
        body,
      });
      if (r.ok) { filedAt = Date.now(); status.textContent = "pending - home will answer on its next push"; }
      else status.textContent = "could not file the request";
    } catch {
      status.textContent = "could not file the request";
    } finally {
      btn.disabled = false;
    }
  });
})();
