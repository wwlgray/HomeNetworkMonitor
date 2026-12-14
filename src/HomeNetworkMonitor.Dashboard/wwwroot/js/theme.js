/* The palette button and its menu. theme-boot.js has already set the theme before first paint;
   this builds the picker from window.HNMTheme and saves the choice in this browser. Each row's
   swatch carries its own data-theme, so it shows that theme's colours whatever is applied. */
(() => {
  const T = window.HNMTheme;
  const btn = document.getElementById("btn-theme");
  const menu = document.getElementById("theme-menu");
  if (!T || !btn || !menu) return;
  const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  const swatch = id => `<span class="swatch" data-theme="${esc(id)}" aria-hidden="true"><i class="s-bg"></i><i class="s-a"></i><i class="s-a2"></i><i class="s-ok"></i></span>`;
  const options = kind => T.themes.filter(t => t.kind === kind)
    .map(t => `<option value="${esc(t.id)}">${esc(t.name)}</option>`).join("");

  function build() {
    menu.innerHTML = `
      <div class="theme-head">Theme <span class="theme-note">saved in this browser</span></div>
      <div class="theme-list" role="listbox" aria-label="Theme">
        <button type="button" class="theme-opt" role="option" data-choice="auto">
          <span class="swatch swatch-auto" aria-hidden="true">A</span><span>Auto (follow the system)</span>
        </button>
        ${T.themes.map(t => `<button type="button" class="theme-opt" role="option" data-choice="${esc(t.id)}">${swatch(t.id)}<span>${esc(t.name)}</span></button>`).join("")}
      </div>
      <div class="theme-auto">
        <label>Auto, dark <select id="theme-auto-dark">${options("dark")}</select></label>
        <label>Auto, light <select id="theme-auto-light">${options("light")}</select></label>
      </div>
      <label class="theme-cb"><input type="checkbox" id="theme-cb"> Colour-blind-safe status colours</label>`;
    menu.querySelectorAll(".theme-opt").forEach(b => b.addEventListener("click", () => T.set(b.dataset.choice)));
    menu.querySelector("#theme-auto-dark").addEventListener("change", e => T.setAuto("dark", e.target.value));
    menu.querySelector("#theme-auto-light").addEventListener("change", e => T.setAuto("light", e.target.value));
    menu.querySelector("#theme-cb").addEventListener("change", e => T.setColourBlindStatus(e.target.checked));
    sync();
  }

  function sync() {
    const s = T.state();
    menu.querySelectorAll(".theme-opt").forEach(b => {
      const on = b.dataset.choice === s.choice;
      b.classList.toggle("on", on);
      b.setAttribute("aria-selected", on ? "true" : "false");
    });
    menu.querySelector("#theme-auto-dark").value = s.dark;
    menu.querySelector("#theme-auto-light").value = s.light;
    menu.querySelector("#theme-cb").checked = s.cb;
  }

  const open = show => {
    menu.hidden = !show;
    btn.classList.toggle("on", show);
    btn.setAttribute("aria-expanded", show ? "true" : "false");
  };
  btn.addEventListener("click", e => { e.stopPropagation(); open(menu.hidden); });
  menu.addEventListener("click", e => e.stopPropagation());
  document.addEventListener("click", () => open(false));
  document.addEventListener("keydown", e => { if (e.key === "Escape") open(false); });
  window.addEventListener("hnm-theme", sync);
  build();
})();
