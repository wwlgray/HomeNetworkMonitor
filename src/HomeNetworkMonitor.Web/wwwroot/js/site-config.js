/* The shared front end's configuration on the website. api points it at /network (the page also
   answers at /network/live, but its scripts always call /network); reveal swaps the eye panel's list
   for one value per click; history turns on the older-history button. No edit flag: devices are
   named at home. A file, not an inline script, because the site's CSP allows no inline script. */
window.HNM = { api: "/network", static: "/_content/HomeNetworkMonitor.Dashboard", admin: true, history: true, reveal: "/network/reveal", linkLiveMs: 2000 };
