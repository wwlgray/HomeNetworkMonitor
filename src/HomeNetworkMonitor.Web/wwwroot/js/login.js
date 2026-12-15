/* Passkey sign-in on the sign-in page. Shown only where the browser can do it (a secure context
   with WebAuthn). Discoverable credentials: the device offers the site's passkey, no user name
   needed. The password form keeps working either way. */
(() => {
  const box = document.getElementById("passkey-box");
  const button = document.getElementById("passkey-login");
  const status = document.getElementById("passkey-status");
  if (!box || !button) return;
  if (!(window.isSecureContext && window.PublicKeyCredential && navigator.credentials)) return;
  box.hidden = false;
  const token = () => document.querySelector('input[name="__RequestVerificationToken"]').value;
  const decode = v => Uint8Array.from(atob(v.replace(/-/g, "+").replace(/_/g, "/")), c => c.charCodeAt(0));
  const encode = v => btoa(String.fromCharCode(...new Uint8Array(v))).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
  async function post(path, payload) {
    const r = await fetch(path, { method: "POST", credentials: "same-origin",
      headers: { "Content-Type": "application/json", "X-CSRF-TOKEN": token() }, body: JSON.stringify(payload) });
    if (r.status === 429) throw new Error("Too many attempts. Wait a minute and try again.");
    const result = await r.json().catch(() => ({}));
    if (!r.ok) throw new Error(result.error || "The passkey could not be verified. Try again, or use your password.");
    return result;
  }
  button.addEventListener("click", async () => {
    button.disabled = true;
    status.textContent = "Follow the prompt on your device…";
    try {
      const options = await post("/login/passkey/options", { returnUrl: document.getElementById("return-url").value });
      options.challenge = decode(options.challenge);
      options.allowCredentials = (options.allowCredentials || []).map(c => ({ ...c, id: decode(c.id) }));
      const credential = await navigator.credentials.get({ publicKey: options });
      const r = credential.response;
      const result = await post("/login/passkey/finish", {
        id: credential.id, rawId: encode(credential.rawId), type: credential.type,
        response: { clientDataJSON: encode(r.clientDataJSON), authenticatorData: encode(r.authenticatorData),
          signature: encode(r.signature), userHandle: r.userHandle ? encode(r.userHandle) : null },
        extensions: credential.getClientExtensionResults(),
      });
      location.assign(result.redirect || "/network");
    } catch (err) {
      status.textContent = err.name === "NotAllowedError" || err.name === "AbortError"
        ? "Cancelled or timed out. Try again, or use your password." : err.message;
    } finally { button.disabled = false; }
  });
})();
