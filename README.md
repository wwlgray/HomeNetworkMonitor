# HomeNetworkMonitor

A self-hosted network monitor: a live traffic and attack dashboard for your home router. Built around a **Peplink Balance One** (or any Peplink that can send syslog and NetFlow), and it also works with **UniFi gateways** (UDM, UDM Pro, UXG, UCG): pick your router on the built-in settings page.

A dashboard for everything crossing your router, in real time:

- **Traffic map** (NetFlow/IPFIX): where every device's traffic goes, with countries shaded by volume and live arcs per connection
- **Traffic breakdown**: per-device download/upload (click a device to focus everything on it, ✎ to name it), companies/networks, countries, services, live connections, top remote hosts
- **Attack map** (firewall syslog): animated arcs from each blocked source to home, with countries shaded by attack volume
- **Threat level**: the last hour compared with your own 7-day hourly average
- **Breakdown**: top countries, top targeted ports (with service names) and a live event feed
- **Most active IPs**: location, ASN/owner, ports probed, and one-click AbuseIPDB / Shodan lookups
- **Network** (optional, via the Peplink Router API): WAN status, connected devices, live throughput
- **Router log**: everything else the Peplink sends to syslog (WAN up/down, admin logins, DoS alerts)
- **Live view**: a ● Live window showing only the last 5 minutes, refreshed every 5 seconds
- **Country drill-down**: click a country to see which of your devices are talking to it and what was blocked
- **Settings page**: choose the router type (none / Peplink / UniFi) and switch features on and off, with no restart
- **With a UniFi gateway**, also: destination domains, incoming connections to your forwarded ports, the
  policy that blocked each connection, and an optional **Block button** that creates the firewall rule for you

Everything stays on your LAN. IP geolocation is offline (DB-IP Lite, downloaded and refreshed monthly).

```
Peplink Balance One ──syslog + NetFlow/IPFIX (UDP 5514)──▶ monitor container ──▶ http://<host>:8088
        ▲                               (decode → GeoIP/ASN → SQLite → WebSocket)
        └──── Router API (optional, read-only) ◀──┘
```

---

## 1. Run it

On any Docker host on the LAN (a home server, NAS, Raspberry Pi…):

```bash
git clone https://github.com/wwlgray/HomeNetworkMonitor
cd HomeNetworkMonitor
cp .env.example .env
# To see it working before touching the router: set DEMO=1 in .env
docker compose up -d --build
docker compose logs -f
```

Open `http://<host>:8088`. The first start downloads the GeoIP databases (~140 MB) into the `homenetworkmonitor-data` volume (about a minute).

When you switch from demo to real data, set `DEMO=0`, then `docker compose down -v && docker compose up -d` (this wipes the demo history; GeoIP re-downloads).

## 2. Point the Peplink at it

Web admin → **System → Event Log** (older firmware: System → Remote Syslog):

| Setting | Value |
|---|---|
| Remote Syslog | ✔ Enable |
| Remote Syslog Host | IP of the Docker host, e.g. `192.168.50.20` |
| Port | `5514` (or whatever you set for `SYSLOG_HOST_PORT`) |

Click **Save**, then **Apply Changes**. Within a minute the sidebar's **Syslog feed** dot turns green and router events appear in **Router log**.

## 3. Turn on flow export (the traffic view)

Open the hidden support page: `https://<router>/cgi-bin/MANGA/support.cgi` (firmware 8.1+), section **NetFlow**:

| Setting | Value |
|---|---|
| Enable | ✔ |
| Protocol | IPFIX if offered, else NetFlow v9 (v5 works, IPv4 only) |
| Server IP / Port | IP of the Docker host, port `5514` (same as syslog; the collector tells them apart) |
| Active Flow Timeout | **1 minute** (the default 30 delays long streams by half an hour) |
| Inactive Flow Timeout | 15 seconds |

The sidebar's **Flow export** dot turns green within a minute.

## 4. Log the firewall drops

Web admin → **Network → Firewall → Access Rules**.

**Inbound:** add an Inbound Firewall Rule

| Field | Value |
|---|---|
| Name | `Log-Deny-Inbound` |
| Protocol / Source / Destination | Any / Any / Any |
| Action | **Deny** |
| Event Logging | ✔ **Enable** |

Put it **below** any Allow rules for services you really expose, and above the Default rule.

**Outbound (optional):** add Deny rules with Event Logging for anything LAN devices should never reach (for example IoT devices calling out on odd ports). These show up as amber arcs and in the **Outbound denied** tile.

### ⚠ If the map stays empty: Peplink only logs drops that match a port forward

A Peplink staff answer on their forum says that unsolicited packets to closed ports are dropped **before** the firewall rules run, so they're never logged. Only traffic that matched a port forward and was then denied gets logged. If you get router events but no inbound blocks after an hour or so, use this workaround:

1. Pick an IP on your LAN that **nothing uses** and that's outside the DHCP range, e.g. `192.168.50.250`.
2. **Network → Port Forwarding → Add Service**, once per port or range in the list below, Server IP = that unused address:
   - TCP `21-23`, `25`, `80-81`, `110`, `135-139`, `143`, `445`, `1433`, `1723`, `2323`, `3306`, `3389`, `5432`, `5555`, `5900-5901`, `6379`, `7547`, `8000-8090`, `8443`, `9200`, `11211`, `27017`, `37215`
   - UDP `53`, `123`, `161`, `1900`, `5060`
   - **Skip any port you actually forward**, and any port the Peplink itself listens on from the WAN (Web Admin on 443/8443 if WAN admin is enabled, SpeedFusion 32015, and so on).
3. Leave the `Log-Deny-Inbound` rule from above in place. Probes on those ports now match a forward, hit the Deny rule and get logged, and nothing reaches the LAN.

Also check: if the Balance One sits behind an ISP modem that is itself routing (double NAT), scans stop at the modem. Put the modem in **bridge/passthrough** mode so the Balance holds the public IP.

**Starlink and other carrier-grade NAT ISPs:** if the router's WAN address is in `100.64.0.0/10`, the ISP shares one public IP between customers and drops unsolicited inbound traffic itself. No scans ever reach the router, so the attack view stays empty, and that's fine. The traffic view is the useful one, and outbound deny rules with logging still show up. Home is placed on the map from your public IP, which for Starlink is the ground-station city. Set `HOME_LAT`/`HOME_LON` for your real location.

## 5. (Optional) Router API for device names, WAN status and live per-device speed

1. **System → Admin Security**: create a **Read-only** user, e.g. `monitor`.
2. Make sure the web admin is reachable from the LAN over HTTPS (the default).
3. In `.env`:
   ```
   PEPLINK_URL=https://192.168.50.1
   PEPLINK_USER=monitor
   PEPLINK_PASS=<the read-only password>
   ```
4. `docker compose up -d`. The sidebar's **Peplink API** dot turns green.

This uses the router's local API (`/api/login`, `status.wan.connection`, `status.client`) and needs firmware 8.0.1 or later. Credentials stay in `.env` on the host.

**Setting up a UniFi gateway, or want every router-side value in one place?** See [docs/router-setup.md](docs/router-setup.md): a side-by-side of what Peplink and UniFi provide, and exactly which value goes in which menu on the router and which field on the monitor.

### The settings page

`http://<host>:8088/settings` (⚙ Settings in the sidebar) does the same without editing `.env`:

- **Router**: None, Peplink or UniFi, with that router's address and login and a **Test router connection** button.
- **Features**: a switch for each optional part of the page (incoming-connections view, country
  drill-down, Live view, shading of blocked countries, the missile animation on blocked connections,
  the Block… helper, the Block button, the router log and the website relay). A feature the chosen
  router can't provide is greyed out with the reason.
- **Data sources**: where blocked connections and byte counts come from (UniFi only; a Peplink
  always uses syslog and NetFlow).

The dashboard has no login, so **saving needs an admin PIN**: set `ADMIN_PIN=<digits>` in `.env`
and restart once. Without it the page is read-only. Five wrong PINs lock changes for 15 minutes.
Changes apply at once. `.env` values are the defaults; anything saved on the page overrides them and
is stored in the data volume (including router passwords, which the page never shows again). The
settings API is not reachable through the website relay.

## Using a UniFi gateway instead

Run it the same way (step 1), then choose **UniFi** on the settings page, or in `.env`:

1. In UniFi: **Settings → Admins & Users → add an admin**, **restricted to local access only**,
   role **View Only** for Network, no MFA.
2. ```
   ROUTER=unifi
   UNIFI_URL=https://192.168.1.1
   UNIFI_USER=monitor
   UNIFI_PASS=<its password>
   ```
3. `docker compose up -d`. The sidebar's **UniFi API** dot turns green and devices get their names.

What each feed is used for with UniFi, so nothing is counted twice:

| Feed | Used for |
|---|---|
| UniFi API | Device names, WAN status, destination domains, blocked connections, incoming connections and port forwards. Also byte counts until NetFlow arrives |
| NetFlow/IPFIX (optional) | Byte counts and live arcs while connections are still running. Takes over from the API automatically (`FLOW_SOURCE=auto`) |
| Syslog (optional) | Router log, and blocked connections with no delay (the API reports the same blocks later; each is counted once) |

- **NetFlow**: in UniFi Network settings find **NetFlow** (under CyberSecure / Traffic Logging on
  recent versions): IPFIX (v10) if offered, server = the Docker host, port `5514`, active timeout
  60 s, inactive timeout 15 s.
- **Syslog**: **Activity Logging (Syslog)** → SIEM / remote server: the Docker host, port `5514`.

It uses `/api/auth/login`, `stat/sta`, `stat/health`, `stat/device` and the v2 `traffic-flows`
endpoint of the Network application.

### Blocking from the page (UniFi, optional)

Off until you set a second local UniFi account that may edit firewall policies (Network: Site
Admin) as the **blocking account** (settings page, or `UNIFI_ADMIN_USER` / `UNIFI_ADMIN_PASS`) and
an `ADMIN_PIN`. The PIN is asked for on every block and unblock. The gateway must use the
zone-based firewall.

| Click | What appears in UniFi |
|---|---|
| Block a host for every device | Address group `TMonitor - blocked hosts` and three policies `TMonitor - blocked hosts (out)`, `(in)`, `(gateway)` |
| Block a country | Region policies `TMonitor - blocked countries (out)`, `(in)`, `(gateway)` |
| Block a host for one device | One policy `TMonitor - <device> to <ip>`, matched on the device's MAC |
| Block a country for one device | One policy `TMonitor - <device> to <country>` (outgoing only), matched on the device's MAC |

The monitor only ever changes or deletes objects whose name starts with the prefix (`TMonitor - `
by default; it is a setting). It refuses private addresses, your own WAN address and your own
country, handles IPv4 only, and records every attempt. A block does not cut a connection that is
already open. The block endpoints are not reachable through the website relay.

## Adding another router

Router-specific code lives in [`app/routers/`](app/routers/): one module per router with a poller
that fills in the client list and WAN status, plus an entry in `ROUTERS` saying what it can do
(names, WAN status, a flows API, incoming connections, blocking). `peplink.py` is the smallest
example. The settings page picks up a new entry by itself.

## 6. Name your devices (and a Wi-Fi repeater gotcha)

Devices show up by IP until they have a name. Names come from, in order: what you set with ✎ in the
**Devices** list, the client name the Router API reports, then reverse DNS.

- The easiest way to get good names everywhere is a **DHCP reservation** per device on the Peplink
  (**Network → LAN → DHCP Reservation**), with a name. The Router API then reports that name.
- **If several devices show the same name or the same MAC address,** they're probably behind a Wi-Fi
  repeater or range extender running in *repeater* (not access point or bridge/WDS) mode. Repeaters
  rewrite every client's MAC to one derived from their own, so the Peplink sees one "device" with many
  IPs, and a reservation or name on that MAC lands on all of them. The dashboard won't use a router
  name that's shared by several IPs; name those devices with ✎ instead. The real fix is to run the
  repeater as an access point on a cable, or to use a wireless bridge that keeps client MACs.

## 7. (Optional) See it from anywhere, without opening ports

The collector can connect **out** to a website you run and show the dashboard there, behind a
login. Nothing on your home network is exposed, and it works behind CGNAT (Starlink and others).
The website side is in [`server-dotnet/`](server-dotnet/README.md): a ready-made ASP.NET Core site
(Docker or Windows/IIS hosting), or a library to add the dashboard to a site you already run.

On the collector it's two settings in `.env`, off while `SITE_URL` is blank:

```
SITE_URL=https://dashboard.example.com
SITE_AGENT_KEY=<key from: dotnet run -- new-agent-key>
```

`GET /api/health` shows the connection under `site`.

<details><summary>Protocol, if you'd rather write your own site</summary>

The collector sends the key in an `X-Threatmap-Key` header and:

- long-polls `GET {SITE_URL}/agent/next` (the site answers `204` when there's nothing to do, or
  `{"id", "method", "path", "body"}` for a viewer's request), answers it from the local API, and
  posts `{"status", "body"}` to `POST {SITE_URL}/agent/reply/{id}`
- posts live events once a second to `POST {SITE_URL}/agent/events` (a JSON array)
- posts snapshots every minute to `POST {SITE_URL}/agent/cache` (`{"path", "json"}`) so the site can
  show the last data while home is offline

Only `/api/stats`, `/api/traffic`, `/api/health`, `/api/ip/<ip>` and `POST /api/name` are ever
answered. The page reads its paths from `window.TM = { base, static, sse: true, csrf, csrfHeader }`
(see the top of `app/static/app.js`).
</details>

## Test without the router

```bash
echo '<161>Denied CONN=wan SRC=218.92.0.5 DST=203.0.113.10 LEN=44 TTL=50 PROTO=TCP SPT=5555 DPT=22 SYN' \
  | nc -u -w1 <docker-host> 5514
```

## Settings (`.env`)

| Variable | Default | Meaning |
|---|---|---|
| `DEMO` | `0` | `1` generates realistic fake traffic (and fake Network data if no API is set) |
| `RETENTION_DAYS` | `30` | How long events are kept. Traffic is per-minute for 48 h, then hourly |
| `HOME_LAT` / `HOME_LON` / `HOME_LABEL` | auto | Home point on the map. Blank = geolocate your WAN IP |
| `ROUTER` | auto | `none`, `peplink` or `unifi`. Blank = whichever one has an address set |
| `ADMIN_PIN` | blank | PIN the settings page and the Block button ask for. Blank = settings are read-only and blocking is off (`BLOCK_PIN` is accepted as an older name) |
| `PEPLINK_URL` / `_USER` / `_PASS` | blank | Router API (optional) |
| `PEPLINK_VERIFY_TLS` | `0` | The router uses a self-signed cert by default |
| `UNIFI_URL` / `_USER` / `_PASS` | blank | UniFi console and a local view-only account |
| `UNIFI_API_KEY` | blank | Used instead of user/password where the console accepts it for these endpoints |
| `UNIFI_SITE` / `UNIFI_VERIFY_TLS` | `default` / `0` | Site name; the console uses a self-signed cert by default |
| `UNIFI_POLL` / `UNIFI_FLOW_POLL` | `15` / `10` | Seconds between status polls / traffic-flow polls |
| `UNIFI_ADMIN_USER` / `_PASS` | blank | UniFi blocking account (optional, see above) |
| `BLOCK_PREFIX` | `TMonitor - ` | Start of the name of every rule the monitor creates |
| `FW_SOURCE` | `both` | UniFi: blocked connections from `both` (firewall log lines plus the API), `api` or `syslog` |
| `FLOW_SOURCE` | `auto` | UniFi: byte counts from `netflow`, `api`, or `auto` (API until NetFlow arrives) |
| `FEAT_<NAME>` | `1` | `0` switches a feature off by default: `INBOUND`, `COUNTRY`, `LIVE`, `SHADE`, `MISSILE`, `BLOCK_HELP`, `BLOCKING`, `ROUTER_LOG`, `RELAY` |
| `SOURCE_URL` | this repository | Where the page footer's Source link points. Set it to your fork if you run a modified copy |
| `DASHBOARD_PORT` / `SYSLOG_HOST_PORT` | `8088` / `5514` | Host ports (flows and syslog share 5514) |
| `SITE_URL` / `SITE_AGENT_KEY` | blank | Website relay (see step 7); blank URL = off |

## The .NET service (phase 1, `src/`)

Alongside the Python collector sits a .NET 10 solution that will grow into the monitor's service
side. It is separate on purpose: different language, different process, and it listens on
**http port 8090 only** - never the collector's 8088, and never UDP 5514. Nothing here replaces the
Python app; both run side by side.

| Project | What it is |
|---|---|
| `HomeNetworkMonitor.Core` | The snapshot contract and its HMAC-SHA256 signature, plus the PBKDF2 password hash |
| `HomeNetworkMonitor.Store` | The SQLite database: settings, the admin user, snapshots |
| `HomeNetworkMonitor.Service` | The web service: login, settings page, health. Runs as a console app or a Windows service |
| `HomeNetworkMonitor.Tests` | xUnit tests for all of the above |

### Build and test

```bash
dotnet test HomeNetworkMonitor.slnx        # 67 tests, all green
```

### Run it

```bash
dotnet run --project src/HomeNetworkMonitor.Service
```

Open `http://localhost:8090`. You'll be sent to `/login`. The settings page is at `/settings`
(login required) and health at `/health` (no login - a probe has no session).

The service reads its configuration from the directory the executable lives in, not from the working
directory. That matters: a Windows service is started with its working directory set to
`C:\Windows\System32`, so reading `appsettings.json` from the current directory would miss it and
Kestrel would fall back to port 5000. Launching the exe by full path from anywhere works.

### Set the admin password

On first run there is no admin, so the login page says so. Set one up:

```powershell
C:\Services\HomeNetworkMonitor\HomeNetworkMonitor.Service.exe set-admin
```

It asks for the password twice with the echo off, writes it to the `admin` row of the database the
service uses, and prints `Admin password set.` - nothing else, and never the password. **Never pass
the password as a command-line argument**: it would land in your shell history and in the process
list. Running `set-admin` again replaces the password; there is only ever one admin row.

`hash-password` is still there if you want the hash on its own
(`…Service.exe hash-password`, password on stdin), but you do not need it - `set-admin` does the
whole job.

The database is `data/homenetworkmonitor.db` next to the executable. Point `HNM_DATA_DIR`, or the
`HomeNetworkMonitor:DataDirectory` setting, somewhere else to move it - `set-admin` resolves it the
same way the service does, so the two cannot disagree.

### Run as a Windows service

Publish to where you want it to live, then create the service. Everything below needs an elevated
PowerShell:

```powershell
dotnet publish src/HomeNetworkMonitor.Service -c Release -o C:\Services\HomeNetworkMonitor

sc.exe create HomeNetworkMonitor binPath= "C:\Services\HomeNetworkMonitor\HomeNetworkMonitor.Service.exe" start= delayed-auto DisplayName= "Home Network Monitor"
sc.exe description HomeNetworkMonitor "Home Network Monitor service - login, settings and health on http port 8090"
& "C:\Services\HomeNetworkMonitor\HomeNetworkMonitor.Service.exe" set-admin
sc.exe start HomeNetworkMonitor
sc.exe qc HomeNetworkMonitor      # START_TYPE should read 2  DELAYED_AUTO_START
curl.exe http://localhost:8090/health
```

Note the space after every `=` in the `sc.exe create` arguments - `binPath=`, `start=`,
`DisplayName=`. Without it `sc.exe` reads the next word as the value and the service is created
pointing at nothing. The description is a separate `sc.exe description` call: `sc.exe create` has no
`Description=` argument, and passing one makes the create fail.

`start= delayed-auto` is what makes it DELAYED: the service comes up after the boot-critical
services, so it isn't racing the network or the rest of the machine.

To remove it, in the same elevated prompt:

```powershell
sc.exe stop HomeNetworkMonitor
sc.exe delete HomeNetworkMonitor
```

`delete` only removes the service registration. The published folder and its `data` directory stay
where they are - delete `C:\Services\HomeNetworkMonitor` by hand if you want the database gone too.

### What it does and doesn't do yet

Phase 1 is the shell: login, the settings page (router type, address, user, password, TLS check,
page title), and health. Secrets are write-only - the settings page and API show that one is set,
never its value. Snapshots and the signed-snapshot plumbing are in `Core` and tested, but nothing
writes them yet; that's the next phase.

## API

- `GET /api/traffic?window=live|15m|1h|24h|7d[&lan=<ip>]`: traffic totals, devices, companies, countries, services, map points, top hosts, and `inbound` (sources, ports, countries)
- `GET /api/country/<cc>?window=…[&live=1]`: one country: your devices talking to it, incoming connections from it, blocked events
- `GET /api/stats?window=15m|1h|24h|7d`: attack side (firewall events, threat level, router log)
- `POST /api/name` `{"ip": "192.168.50.13", "name": "Living Room TV"}`: name a device (blank name clears it)
- `GET /api/ip/<ip>`: one IP's last 7 days
- `GET /api/health`: last syslog packet, flow export, GeoIP, Router API and website relay status
- `GET /api/config`: router type, what it can do, and which features are on (no secrets)
- `GET /api/settings`, `POST /api/settings` `{pin, values}`, `POST /api/settings/test` `{pin, values}`: the settings page
- `GET /api/blocks`, `POST /api/block`, `POST /api/unblock` `{kind: host|country|pair|devcountry, ip|cc|lan|id, pin}`: blocking (UniFi, when set up)
- `WS /ws`: live `flow`, `fw`, `event` and `router` messages

## Notes

- Live arcs are capped at about 40 per second so a flood doesn't freeze the browser. Counts still include everything.
- Don't expose port 8088 to the internet. The page has no login and is meant for the LAN or Tailscale.
- Behind a reverse proxy on a sub-path, send `X-Forwarded-Prefix` and the page adjusts its paths. [`docs/reverse-proxy-example.conf`](docs/reverse-proxy-example.conf) is an NGINX location block that also keeps it to private addresses.
- Credits: IP geolocation by [DB-IP](https://db-ip.com) (CC BY 4.0), flags by [flag-icons](https://github.com/lipis/flag-icons) (MIT), map by [world-atlas](https://github.com/topojson/world-atlas) / Natural Earth, charts by [D3](https://d3js.org).

## License and contributing

Copyright (C) 2026 wwlgray and contributors. Licensed under the
[GNU Affero General Public License v3.0 or later](LICENSE).

In plain words: use it, change it and share it freely. If you give anyone a modified version, **or
let anyone use a modified version over a network** (for example, a dashboard reachable from outside
your home), you must make your modified source available under the same license. The page footer's
**Source** link is how a running copy points its users to the code; keep it pointing at your version.

**Please send improvements back here** as pull requests, so everyone gets them. See
[CONTRIBUTING.md](CONTRIBUTING.md).

Bundled third-party files keep their own licenses: D3, topojson-client and world-atlas (ISC), and
flag-icons (MIT, `app/static/flags/LICENSE`). GeoIP data from DB-IP is downloaded at runtime under
CC BY 4.0.
