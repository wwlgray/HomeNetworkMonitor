/* Tab rules shared by the dashboard's tabs and sub-tabs, with no page access, so the tests run
   them as they are (TabRulesTests, through node):
   - fromHash: which top tab a link's #fragment opens. The Link tab became "PTP Link" and keeps
     #link as its address; #ptp and #ptp-link open it too. #settings… is the Settings tab's own
     (it picks a section) and opens no tab here.
   - pick: the sub-tab to show: the one asked for if it exists, else the remembered one if it
     still exists, else the first.
   - remember / recall: a choice kept per browser, guarded - a browser that cannot store just
     starts on the first. */
(function (root) {
  const ALIASES = { ptp: "link", "ptp-link": "link" };

  function fromHash(hash) {
    let raw = String(hash || "").replace(/^#/, "");
    try { raw = decodeURIComponent(raw); } catch { /* keep it as it is */ }
    raw = raw.trim().toLowerCase();
    if (!raw || raw.startsWith("settings")) return null;
    return ALIASES[raw] || raw;
  }

  function pick(wanted, remembered, options) {
    const list = Array.from(options || []);
    if (wanted && list.includes(wanted)) return wanted;
    if (remembered && list.includes(remembered)) return remembered;
    return list.length ? list[0] : null;
  }

  function recall(key, store) {
    try { return (store || root.localStorage).getItem(key); } catch { return null; }
  }

  function remember(key, value, store) {
    try { (store || root.localStorage).setItem(key, value); return true; } catch { return false; }
  }

  const api = { fromHash, pick, recall, remember, aliases: ALIASES };
  if (typeof module === "object" && module.exports) module.exports = api;
  root.HNMTabs = api;
})(typeof window !== "undefined" ? window : globalThis);
