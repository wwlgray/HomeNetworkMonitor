/* The shared front end's configuration for the public demo at /demo: every endpoint under /demo,
   which answers from an invented network. reveal hands out invented addresses; no history button,
   no device editing. A file, not an inline script, because the site's CSP allows none. */
window.HNM = { api: "/demo", static: "/_content/HomeNetworkMonitor.Dashboard", admin: true, history: false,
  reveal: "/demo/reveal", linkLiveMs: 2000, home: { lat: 39.1, lon: -94.6 } };
