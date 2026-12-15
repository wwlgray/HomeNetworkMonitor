# Remote access

Two ways to see the dashboard away from home. They work together or apart.

| | Tailscale (or another VPN) to the home service | The website |
|---|---|---|
| What you open | `http://<home-pc>:8090` over the VPN | `https://your-site/network` from any browser |
| Opens anything at home | no (Tailscale connects outbound) | no (home pushes outbound) |
| Needs | Tailscale on home's PC and on your phone or laptop | a web host or server with HTTPS ([website.md](website.md)) |
| Shows | everything, LAN addresses included, plus Settings | the same panels without LAN addresses; the admin sees one at a time on request |

## Tailscale to the home service

1. Install Tailscale on the PC running the home service and on the devices you'll look from, all
   in the same tailnet.
2. Let port 8090 in from Tailscale addresses **only**. Tailscale gives devices addresses in
   `100.64.0.0/10` and `fd7a:115c:a1e0::/48`. In an elevated PowerShell:

   ```powershell
   New-NetFirewallRule -DisplayName "Home Network Monitor (Tailscale)" -Direction Inbound -Action Allow -Profile Any -Protocol TCP -LocalPort 8090 -RemoteAddress 100.64.0.0/10, fd7a:115c:a1e0::/48
   ```

   If an older rule opened 8090 to everyone, disable it, or the dashboard stays open to more than
   your tailnet.
3. Open `http://<home-pc-name>:8090` (MagicDNS) or `http://100.x.y.z:8090` from a device on the
   tailnet.

The traffic inside the tailnet is already encrypted, so plain http is fine there. Don't forward
port 8090 on the router: the home service is meant for your own network and your tailnet, not for
the open internet.

The **Health** tab lists your tailnet's devices if `tailscale status --json` works for the
service's account. The service runs `tailscale.exe` from `C:\Program Files\Tailscale` (the default
install folder), or from the PATH if it isn't there; `http://localhost:8090/health` shows a
`tailscale` field with the last read or its error.

## The website behind a reverse proxy

Under IIS nothing extra is needed: see [sql-server.md](sql-server.md#hosting-on-iis). With nginx,
Caddy or similar in front:

1. Run the site on the loopback address only, so nothing but the proxy can reach it:
   `--urls http://127.0.0.1:8095`.
2. Set **`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`** for the site. This is required: the proxy
   talks to the site over plain http, so without it the site never learns the visitor used https.
   It then redirects every request to https, forever, and the sign-in rate limit sees every visitor
   as the proxy. With it, the site reads `X-Forwarded-Proto` and `X-Forwarded-For`. That setting
   trusts those headers from whoever connects, which is why step 1 matters.
3. Have the proxy terminate HTTPS and pass `Host`, `X-Forwarded-Proto` and `X-Forwarded-For`.
4. Allow request bodies of at least 2 MB: the site accepts pushes up to 2,000,000 bytes, and home's
   history backfill aims for about 1.5 MB each.
5. Set `Site__PublicUrl` to the public `https://` address. Passkeys are bound to it.

Ready-made configs, with placeholder names: [examples/Caddyfile](../examples/Caddyfile) and
[examples/nginx-hnm.conf](../examples/nginx-hnm.conf).

Check from outside: `https://your-site/healthz` answers 200, `/network` sends you to the sign-in
page (not round in a redirect loop), and home's Windows Application log has no new
"Website push failed" warnings.
