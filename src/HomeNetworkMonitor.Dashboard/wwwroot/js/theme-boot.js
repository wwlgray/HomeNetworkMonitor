/* Theme boot. Loaded with a plain, blocking <script> in <head>, before any stylesheet, so
   data-theme is set before the first paint and the page never flashes the wrong colours.

   The choice: this browser's own (localStorage), else the host's default for new browsers (the
   <meta name="hnm-theme"> tag the host writes), else "default". "auto" follows the system's
   prefers-color-scheme, using a dark theme and a light theme the same two sources choose.
   localStorage can throw (privacy modes, blocked storage): every touch of it is guarded, and a
   browser that cannot store simply gets the host default every time. */
(() => {
  const THEMES = [
    ["default", "Default", "dark"], ["kuntry", "Kuntry", "dark"], ["midnight", "Midnight", "dark"],
    ["graphite", "Graphite", "dark"], ["terminal", "Terminal", "dark"], ["amber-crt", "Amber CRT", "dark"],
    ["arctic", "Arctic", "dark"], ["nightshade", "Nightshade", "dark"], ["ocean", "Ocean", "dark"],
    ["forest", "Forest", "dark"], ["sunset", "Sunset", "dark"], ["desert", "Desert", "dark"],
    ["daylight", "Daylight", "light"], ["paper", "Paper", "light"], ["high-contrast", "High contrast", "dark"],
  ];
  const ids = new Set(THEMES.map(t => t[0]));
  const scheme = id => (THEMES.find(t => t[0] === id) || [])[2];
  const root = document.documentElement;
  const meta = document.querySelector('meta[name="hnm-theme"]');
  const valid = (v, kind) => (kind === "choice" && v === "auto") || (ids.has(v) && (!kind || kind === "choice" || scheme(v) === kind)) ? v : null;
  const host = {
    choice: valid(meta && meta.content, "choice") || "default",
    dark: valid(meta && meta.dataset.autoDark, "dark") || "default",
    light: valid(meta && meta.dataset.autoLight, "light") || "daylight",
  };
  const read = k => { try { return localStorage.getItem(k); } catch { return null; } };
  const write = (k, v) => { try { if (v == null) localStorage.removeItem(k); else localStorage.setItem(k, v); } catch { /* not stored */ } };
  const light = window.matchMedia ? window.matchMedia("(prefers-color-scheme: light)") : null;

  const state = () => ({
    choice: valid(read("hnm-theme"), "choice") || host.choice,
    dark: valid(read("hnm-theme-dark"), "dark") || host.dark,
    light: valid(read("hnm-theme-light"), "light") || host.light,
    cb: read("hnm-status") === "cb",
  });

  function apply() {
    const s = state();
    const id = s.choice === "auto" ? (light && light.matches ? s.light : s.dark) : s.choice;
    root.dataset.theme = id;
    root.dataset.themeChoice = s.choice;
    if (s.cb) root.dataset.status = "cb"; else delete root.dataset.status;
    return id;
  }

  apply();
  const changed = () => { apply(); window.dispatchEvent(new CustomEvent("hnm-theme", { detail: state() })); };
  if (light) {
    const onScheme = () => { if (state().choice === "auto") changed(); };
    if (light.addEventListener) light.addEventListener("change", onScheme); else if (light.addListener) light.addListener(onScheme);
  }

  /* The picker (theme.js) and the charts use this. */
  window.HNMTheme = {
    themes: THEMES.map(([id, name, kind]) => ({ id, name, kind })),
    state,
    current: () => root.dataset.theme,
    set(choice) { if (valid(choice, "choice")) { write("hnm-theme", choice); changed(); } },
    setAuto(kind, id) { if (valid(id, kind)) { write(kind === "dark" ? "hnm-theme-dark" : "hnm-theme-light", id); changed(); } },
    setColourBlindStatus(on) { write("hnm-status", on ? "cb" : null); changed(); },
  };
})();
