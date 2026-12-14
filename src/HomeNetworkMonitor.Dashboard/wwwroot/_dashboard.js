/* The dashboard's runtime configuration. The service writes this file next to the static assets
   at start-up, before anything can request the page; the website's Razor page writes an inline
   copy with its own values. Either way the front end reads its settings from here instead of
   hard-coding them, and the page's own HTML stays free of data - the CSP is script-src 'self',
   so nothing inline can run anyway.

   Everything here is public: no IPs, no MACs, no credentials. */
window.HNM = window.HNM || {};
window.HNM.api = window.HNM.api || "";        // prefix for the data endpoints, e.g. "/network/live"
window.HNM.static = window.HNM.static || "";  // prefix for this library's own assets (vendor, flags, css, js)
window.HNM.home = window.HNM.home || null;    // { lat, lon } where "home" sits on the map, or null
window.HNM.admin = window.HNM.admin || false; // whether the viewer may use the eye button
window.HNM.history = window.HNM.history || false; // whether the viewer may file history requests
