/* The demo page: a link like /demo#health opens that tab, so the homepage's cards land on the tab
   they describe. */
(() => {
  function open() {
    const name = location.hash.replace(/^#/, "");
    const tab = name && document.querySelector(`.tab[data-tab="${CSS.escape(name)}"]`);
    if (tab && !tab.hidden && !tab.classList.contains("on")) tab.click();
  }
  window.addEventListener("hashchange", open);
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", open); else open();
  // The Link tab shows itself once its data has loaded; try again then.
  setTimeout(open, 1500);
})();
