/* The shared front end's configuration on the website. api points it at /network (the page also
   answers at /network/live, but its scripts always call /network); reveal swaps the eye panel's list
   for one value per click; history turns on the older-history button. No edit flag: devices are
   named at home. A file, not an inline script, because the site's CSP allows no inline script. */
window.HNM = { api: "/network", static: "/_content/HomeNetworkMonitor.Dashboard", admin: true, history: true, reveal: "/network/reveal", linkLiveMs: 2000 };
// The map's home point, when home (or this site's Settings) has one: the page carries it in a meta
// tag, so the location is never in a file anyone can fetch. Without it the map keeps its default spot.
(() => {
  const m = document.querySelector('meta[name="hnm-home"]');
  const [lat, lon] = (m?.content || "").split(",").map(Number);
  if (Number.isFinite(lat) && Number.isFinite(lon)) window.HNM.home = { lat, lon };
})();
