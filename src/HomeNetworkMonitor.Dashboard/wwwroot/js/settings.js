/* The Settings tab, at home and on the website. Reads ${api}/api/settings - grouped items, each with
   a kind (text, number, bool, choice, lines, secret), its value and help, plus the antiforgery header
   and token to save with - and draws one panel per group. Save sends only what changed; the host
   checks every value and saves none if any is wrong, and its messages are shown as they come.

   A secret is never sent to the page: it says whether one is set, and a blank field keeps it.

   When the host says it has an account section (the website), the tab also shows the password and
   the passkeys: change the password, add a passkey (WebAuthn, after the current password), remove
   one. Colours are theme variables; nothing here is an address. */
(() => {
  const HNM = window.HNM || {};
  const API = HNM.api || "";
  const $ = s => document.querySelector(s);
  const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  const slug = s => String(s || "").toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-|-$/g, "");
  const body = () => $("#settings-body");

  let data = null, csrf = null, loading = false;

  async function load() {
    if (loading || !body()) return;
    loading = true;
    try {
      const r = await fetch(`${API}/api/settings`, { cache: "no-store" });
      if (r.status === 401) { location.reload(); return; }
      if (!r.ok) { body().innerHTML = `<section class="panel"><div class="empty">Settings could not be read (${r.status}).</div></section>`; return; }
      data = await r.json();
      csrf = data.csrf || null;
      render();
      if (data.account) loadAccount();
      jumpToGroup();
    } catch {
      body().innerHTML = `<section class="panel"><div class="empty">Settings could not be read. Check the connection and open the tab again.</div></section>`;
    } finally { loading = false; }
  }

  function headers(json) {
    const h = { "X-HNM": "1" };
    if (json) h["Content-Type"] = "application/json";
    const token = csrf?.token || document.querySelector('meta[name="csrf"]')?.content;
    if (token) h[csrf?.header || "X-CSRF-TOKEN"] = token;
    return h;
  }

  // ------------------------------------------------------------------ the settings
  function field(s) {
    const id = `set-${esc(s.key)}`, name = esc(s.key);
    switch (s.kind) {
      case "secret":
        return `<input id="${id}" name="${name}" type="password" autocomplete="new-password" placeholder="${s.set ? "already set - leave blank to keep it" : "not set"}">`;
      case "bool":
        return `<label class="set-check"><input id="${id}" name="${name}" type="checkbox" value="1"${s.value === "1" ? " checked" : ""}><span>On</span></label>`;
      case "choice":
        return `<select id="${id}" name="${name}">${(s.choices || []).map(c => `<option value="${esc(c)}"${c === s.value ? " selected" : ""}>${esc(c)}</option>`).join("")}</select>`;
      case "lines":
        return `<textarea id="${id}" name="${name}" rows="5" spellcheck="false">${esc(s.value)}</textarea>`;
      case "readonly":
        // Shown to be copied, never sent back (the key home gives the website, for one).
        return s.value
          ? `<textarea id="${id}" rows="4" readonly spellcheck="false">${esc(s.value)}</textarea>
             <div><button type="button" class="ghost" data-copy="${id}">Copy</button></div>`
          : `<div class="set-help">Not made yet: it appears here as soon as a Website URL is saved.</div>`;
      case "number":
        return `<input id="${id}" name="${name}" type="number" inputmode="numeric"${s.min != null ? ` min="${s.min}"` : ""}${s.max != null ? ` max="${s.max}"` : ""} value="${esc(s.value)}">`;
      default:
        return `<input id="${id}" name="${name}" type="text" value="${esc(s.value)}" spellcheck="false">`;
    }
  }

  function render() {
    const groups = [];
    for (const s of data.items || []) {
      let g = groups.find(x => x.name === s.group);
      if (!g) groups.push(g = { name: s.group, items: [] });
      g.items.push(s);
    }
    // Real tabs: one card at a time. The sign-in card (password, passkeys) is the Security tab.
    tabs = [...groups.map(g => ({ key: slug(g.name), name: g.name })), ...(data.account ? [{ key: "security", name: "Security" }] : [])];
    const nav = tabs.length > 1
      ? `<nav class="set-nav" role="tablist" aria-label="Settings">${tabs.map(x => `<button type="button" role="tab" data-set="${x.key}">${esc(x.name)}</button>`).join("")}</nav>`
      : "";
    body().innerHTML = `
      ${nav}
      <form id="set-form" class="set-form" novalidate>
        ${groups.map(g => `
          <section class="panel set-group" id="group-${slug(g.name)}">
            <div class="panel-head"><h2>${esc(g.name)}</h2></div>
            ${g.items.map(s => `
              <div class="set-row" data-key="${esc(s.key)}"${s.depends_on ? ` data-depends="${esc(s.depends_on)}"` : ""}>
                <label for="set-${esc(s.key)}">${esc(s.label)}</label>
                ${field(s)}
                ${s.help ? `<div class="set-help">${esc(s.help)}</div>` : ""}
              </div>`).join("")}
          </section>`).join("")}
        <div class="set-actions">
          <button type="submit" class="set-save">Save</button>
          <span class="set-status" id="set-status" role="status" aria-live="polite"></span>
        </div>
      </form>
      ${data.account ? `<div id="set-account"></div>` : ""}`;
    $("#set-form").addEventListener("submit", save);
    document.querySelectorAll("#set-form [data-copy]").forEach(b => b.addEventListener("click", async () => {
      const area = document.getElementById(b.dataset.copy);
      area.select();
      try { await navigator.clipboard.writeText(area.value); b.textContent = "Copied"; }
      catch { b.textContent = "Selected - press Ctrl+C"; }
      setTimeout(() => { b.textContent = "Copy"; }, 2500);
    }));
    $("#set-form").addEventListener("change", applyDepends);
    applyDepends();
    document.querySelectorAll(".set-nav [data-set]").forEach(b => b.addEventListener("click", () => {
      HNMTabs.remember(TAB_KEY, b.dataset.set);
      showSection(b.dataset.set);
    }));
    showSection(HNMTabs.pick(null, HNMTabs.recall(TAB_KEY), tabs.map(x => x.key)));
  }

  const TAB_KEY = "hnm-settings-tab";
  let tabs = [];
  // Shows one card: a settings group, or Security (the account card, which has its own forms - the
  // shared Save button is for the groups, so it hides there).
  function showSection(key) {
    if (!tabs.length) return;
    key = HNMTabs.pick(key, null, tabs.map(x => x.key));
    document.querySelectorAll(".set-nav [data-set]").forEach(b => {
      b.classList.toggle("on", b.dataset.set === key);
      b.setAttribute("aria-selected", b.dataset.set === key);
    });
    document.querySelectorAll("#set-form .set-group").forEach(g => { g.hidden = tabs.length > 1 && g.id !== `group-${key}`; });
    const actions = document.querySelector("#set-form .set-actions");
    if (actions) actions.hidden = key === "security";
    const account = $("#set-account");
    if (account) account.hidden = tabs.length > 1 && key !== "security";
  }

  // A row that depends on a choice ("peplink") shows only while that choice is picked - when the
  // choice is in the same group (the router's own fields follow the router type). A row in another
  // group stays visible whatever the choice: the Website group says "peplink" too, but pushing to
  // the website works with any router, and hiding it left no way to set the site's address.
  function applyDepends() {
    for (const row of document.querySelectorAll("#set-form .set-row[data-depends]")) {
      const want = row.dataset.depends;
      const group = row.closest(".set-group");
      const owner = [...group.querySelectorAll("select")].find(sel => [...sel.options].some(o => o.value === want));
      row.hidden = owner ? owner.value !== want : false;
    }
  }

  function current(s) {
    const el = document.getElementById(`set-${s.key}`);
    if (!el) return null;
    if (s.kind === "bool") return el.checked ? "1" : "0";
    if (s.kind === "readonly") return null;
    return el.value;
  }

  async function save(e) {
    e.preventDefault();
    const status = $("#set-status");
    const values = {};
    for (const s of data.items || []) {
      const v = current(s);
      if (v == null) continue;
      if (s.kind === "secret") { if (v !== "") values[s.key] = v; continue; }
      if (v !== (s.value ?? "")) values[s.key] = v;
    }
    if (!Object.keys(values).length) { status.textContent = "Nothing changed."; status.className = "set-status"; return; }
    const button = $(".set-save");
    button.disabled = true;
    status.textContent = "Saving…"; status.className = "set-status";
    try {
      const r = await fetch(`${API}/api/settings`, { method: "POST", headers: headers(true), body: JSON.stringify({ values }) });
      const result = await r.json().catch(() => ({}));
      if (r.ok && result.ok !== false) {
        status.textContent = "Saved."; status.className = "set-status ok";
        await load();
        $("#set-status").textContent = "Saved."; $("#set-status").className = "set-status ok";
      } else {
        status.textContent = (result.problems || [result.error || `Not saved (${r.status}).`]).join(" ");
        status.className = "set-status bad";
      }
    } catch {
      status.textContent = "Not saved: the connection failed."; status.className = "set-status bad";
    } finally { button.disabled = false; }
  }

  // ------------------------------------------------------------------ account (the website)
  const decode = v => Uint8Array.from(atob(v.replace(/-/g, "+").replace(/_/g, "/")), c => c.charCodeAt(0));
  const encode = v => btoa(String.fromCharCode(...new Uint8Array(v))).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
  const passkeysSupported = () => window.isSecureContext && window.PublicKeyCredential && navigator.credentials;
  const when = iso => iso ? new Date(iso).toLocaleDateString([], { year: "numeric", month: "short", day: "numeric" }) : "never";

  async function post(path, payload) {
    const r = await fetch(`${API}${path}`, { method: "POST", headers: headers(true), body: JSON.stringify(payload) });
    if (r.status === 401) { location.reload(); throw new Error("Signed out."); }
    if (r.status === 429) throw new Error("Too many attempts. Wait a minute and try again.");
    const result = await r.json().catch(() => ({}));
    if (!r.ok) throw new Error(result.error || `The request failed (${r.status}).`);
    return result;
  }

  async function loadAccount() {
    const box = $("#set-account");
    if (!box) return;
    let a;
    try {
      const r = await fetch(`${API}/api/account`, { cache: "no-store" });
      if (!r.ok) { box.innerHTML = ""; return; }
      a = await r.json();
    } catch { return; }
    const keys = a.passkeys || [];
    box.innerHTML = `
      <section class="panel set-group" id="group-account">
        <div class="panel-head"><h2>Security</h2><span class="panel-sub">${esc(a.user_name)}</span></div>
        <form id="acct-password" class="set-sub" autocomplete="on">
          <h3>Password</h3>
          <input type="text" name="username" autocomplete="username" value="${esc(a.user_name)}" hidden>
          <div class="set-row"><label for="pw-current">Current password</label><input id="pw-current" type="password" autocomplete="current-password" required></div>
          <div class="set-row"><label for="pw-new">New password</label><input id="pw-new" type="password" autocomplete="new-password" minlength="12" required>
            <div class="set-help">At least 12 characters. Changing it signs out every other session.</div></div>
          <div class="set-row"><label for="pw-again">New password again</label><input id="pw-again" type="password" autocomplete="new-password" required></div>
          <div class="set-actions"><button type="submit">Change password</button><span class="set-status" id="pw-status" role="status" aria-live="polite"></span></div>
        </form>
        <div class="set-sub">
          <h3>Passkeys</h3>
          <div class="set-help">Sign in with your fingerprint, face or device PIN instead of the password. The password keeps working.</div>
          <ul class="set-keys">${keys.map(k => `
            <li><span><b>${esc(k.name)}</b><small>added ${esc(when(k.created))} · last used ${esc(when(k.last_used))}</small></span>
              <button type="button" class="ghost" data-remove="${k.id}">Remove</button></li>`).join("") || `<li class="empty">No passkeys yet.</li>`}
          </ul>
          <form id="acct-passkey" class="set-inline">
            <input id="pk-name" type="text" placeholder="Name, e.g. Phone" maxlength="80" required>
            <input id="pk-password" type="password" placeholder="Current password" autocomplete="current-password" required>
            <button type="submit"${passkeysSupported() && keys.length < (a.max_passkeys || 10) ? "" : " disabled"}>Add a passkey</button>
          </form>
          <span class="set-status" id="pk-status" role="status" aria-live="polite">${passkeysSupported() ? "" : "Passkeys need an up-to-date browser on https."}</span>
        </div>
      </section>`;

    $("#acct-password").addEventListener("submit", async e => {
      e.preventDefault();
      const status = $("#pw-status");
      status.className = "set-status"; status.textContent = "Changing…";
      try {
        await post("/api/account/password", { current: $("#pw-current").value, password: $("#pw-new").value, confirmation: $("#pw-again").value });
        status.className = "set-status ok"; status.textContent = "Password changed.";
        e.target.reset();
      } catch (err) { status.className = "set-status bad"; status.textContent = err.message; }
      finally { $("#pw-current").value = ""; }
    });

    $("#acct-passkey").addEventListener("submit", async e => {
      e.preventDefault();
      const status = $("#pk-status"), password = $("#pk-password");
      status.className = "set-status"; status.textContent = "Follow the prompt on your device…";
      try {
        let options;
        try { options = await post("/api/account/passkeys/options", { name: $("#pk-name").value, password: password.value }); }
        finally { password.value = ""; }
        options.challenge = decode(options.challenge);
        options.user.id = decode(options.user.id);
        options.excludeCredentials = (options.excludeCredentials || []).map(c => ({ ...c, id: decode(c.id) }));
        const credential = await navigator.credentials.create({ publicKey: options });
        const r = credential.response;
        await post("/api/account/passkeys/finish", {
          id: credential.id, rawId: encode(credential.rawId), type: credential.type,
          response: { clientDataJSON: encode(r.clientDataJSON), attestationObject: encode(r.attestationObject), transports: r.getTransports?.() || [] },
          extensions: credential.getClientExtensionResults(),
        });
        await loadAccount();
        $("#pk-status").className = "set-status ok"; $("#pk-status").textContent = "Passkey added.";
      } catch (err) {
        status.className = "set-status bad";
        status.textContent = err.name === "NotAllowedError" || err.name === "AbortError" ? "Cancelled or timed out."
          : err.name === "InvalidStateError" ? "This device already has a passkey for this site." : err.message;
      }
    });

    box.querySelectorAll("[data-remove]").forEach(b => b.addEventListener("click", async () => {
      const password = prompt("Your current password, to remove this passkey:");
      if (!password) return;
      const status = $("#pk-status");
      try {
        await post("/api/account/passkeys/remove", { id: Number(b.dataset.remove), password });
        await loadAccount();
        $("#pk-status").className = "set-status ok";
        $("#pk-status").textContent = "Passkey removed. You can also delete it from your device's password manager.";
      } catch (err) { status.className = "set-status bad"; status.textContent = err.message; }
    }));
  }

  // ------------------------------------------------------------------ the tab and deep links
  // #settings opens the tab; #settings-health (or any group) opens it on that group's tab
  // (#settings-account, the old name, opens Security). The Health tab links here when it has no
  // key machines.
  function wantsSettings() { return location.hash.startsWith("#settings"); }
  function jumpToGroup() {
    const m = location.hash.match(/^#settings-(.+)$/);
    if (!m) return;
    const key = m[1] === "account" ? "security" : m[1];
    if (!tabs.some(x => x.key === key)) return;
    HNMTabs.remember(TAB_KEY, key);
    showSection(key);
  }
  function openFromHash() {
    if (!wantsSettings()) return;
    const tab = document.querySelector('.tab[data-tab="settings"]');
    if (tab && !tab.classList.contains("on")) tab.click();
    else if (data) jumpToGroup();
  }
  window.addEventListener("hnm-tab", e => { if (e.detail === "settings") load(); });
  window.addEventListener("hashchange", openFromHash);
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", openFromHash);
  else openFromHash();
})();
