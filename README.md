# Home Network Monitor

A self-hosted dashboard for a home or small-office network. It watches your router and shows, live,
which devices are talking to which companies and countries, how your internet connections are doing,
and when something needs you.

![The dashboard](src/HomeNetworkMonitor.Web/wwwroot/img/dashboard.png)

- **Activity**: traffic from the last hour to the last month, a flat map or globe of destinations,
  top devices, companies, countries, services and remote hosts.
- **Devices**: every device seen, online or not, with live speed, charts and current connections.
  Addresses stay behind an eye button.
- **Health**: key machines checked every 30 seconds with uptime over 24 hours and 7 days, each WAN's
  state and data use against a cap, the failover timeline, and Tailscale devices online.
- **Link**: a point-to-point radio link's signal, noise, capacity and use, both ends.
- **Alerts**: WAN down or failover, a weak or slow radio link, a key machine down, a Tailscale device
  offline, a new device, unusual upload, a data cap warning. Each rule can be turned off or snoozed.
- **Settings**: a tab on the dashboard. No restart needed.

Built around a **Peplink** router (the Router API gives device names, WAN status and per-device
speed); NetFlow/IPFIX and syslog work from any router.

## How it fits together

```
 router ──NetFlow (UDP 2055) + syslog (UDP 5514)──▶ home service (Windows) ──▶ http://<pc>:8090
   ▲                                                 │  SQLite, GeoIP, alerts
   └──── Router API, SNMP (read-only) ◀──────────────┤
                                                     │ signed pushes, outbound only (optional)
                                                     ▼
                                          website (ASP.NET Core) ──▶ https://your-site/network
                                          SQLite or SQL Server        from anywhere, behind a login
```

- **The home service** (`src/HomeNetworkMonitor.Service`) does the work. It runs as a Windows
  service with its own SQLite database. Nothing leaves your network unless you set up the website.
- **The website** (`src/HomeNetworkMonitor.Web`) is optional. Home pushes it signed snapshots
  (ECDSA, with a timestamp and a nonce), so the site can verify home but never forge it, and nothing
  at home listens to the internet - it works behind CGNAT. The hosted dashboard carries no LAN
  address or MAC; one value at a time is shown to the admin on request. The site's root is a public
  project page; the dashboard is at `/network`, behind one admin login (password, plus passkeys).

## Quick start: the home service

On the Windows PC that will watch the network, with the [.NET 10 SDK](https://dotnet.microsoft.com/download)
installed, in an elevated PowerShell:

```powershell
git clone https://github.com/wwlgray/HomeNetworkMonitor.git
cd HomeNetworkMonitor
dotnet publish src/HomeNetworkMonitor.Service -c Release -o C:\Services\HomeNetworkMonitor

sc.exe create HomeNetworkMonitor binPath= "C:\Services\HomeNetworkMonitor\HomeNetworkMonitor.Service.exe" start= delayed-auto DisplayName= "Home Network Monitor"
& "C:\Services\HomeNetworkMonitor\HomeNetworkMonitor.Service.exe" set-admin
sc.exe start HomeNetworkMonitor
curl.exe http://localhost:8090/health
```

Then open `http://localhost:8090`, sign in, and open the **Settings** tab: pick the router, turn on
the NetFlow and syslog listeners, and point the router at this PC. [docs/router-setup.md](docs/router-setup.md)
has every step, including the Windows Firewall rules.

Notes:

- Keep the space after every `=` in the `sc.exe create` arguments; without it the service is
  created pointing at nothing. `start= delayed-auto` lets the network come up first.
- `set-admin` asks for the password twice with the echo off. Never pass a password on the command
  line. Run it again to replace the password.
- The database is `data\homenetworkmonitor.db` next to the executable. `HNM_DATA_DIR` (or the
  `HomeNetworkMonitor:DataDirectory` setting) moves it; `set-admin` follows the same rule.
- The dashboard listens on port 8090. To reach it from other machines, allow that port in the
  Windows Firewall for the addresses you trust.
- To remove it: `sc.exe stop HomeNetworkMonitor` then `sc.exe delete HomeNetworkMonitor`. The
  folder and its data stay until you delete them.

### Try it without a router

```powershell
$env:HNM_DATA_DIR = "$env:TEMP\hnm-demo"
$env:Kestrel__Endpoints__Http__Url = "http://localhost:8091"   # not 8090, so it never meets the installed service
dotnet run --project src/HomeNetworkMonitor.Service -- --demo
```

Demo mode fills a throwaway database with synthetic devices, traffic, a radio link and health
checks, and refuses to run against the service's real data folder. The demo's admin name and
password are in `AdminSetup.cs` and `DemoData.cs`.

## Quick start: the website (optional)

The website runs anywhere ASP.NET Core 10 runs. By default it keeps its data in SQLite next to
itself and sets its own tables up - no database server needed.

```powershell
dotnet publish src/HomeNetworkMonitor.Web -c Release -o C:\Sites\HomeNetworkMonitor
C:\Sites\HomeNetworkMonitor\HomeNetworkMonitor.Web.exe set-admin
C:\Sites\HomeNetworkMonitor\HomeNetworkMonitor.Web.exe --urls http://0.0.0.0:5080
```

Put it behind HTTPS before using it from outside your network: passkeys and the login cookie need
it. Then:

1. Sign in at `/network`, open **Settings**, and paste **home's public key** under **Home**
   (home shows it in its own Settings → Website once a Website URL is saved).
2. In home's Settings → Website, set the Website URL (for example `https://example.com`). Home
   starts pushing within half a minute and fills in older history on its own.
3. For alert emails, set the mail server in the site's environment and the address in the site's
   Settings → Alerts.

Configuration (environment variables shown; the same keys work in `appsettings.json`):

| Setting | What it does |
|---|---|
| `Site__DatabaseProvider` | `Sqlite` (default) or `SqlServer` |
| `ConnectionStrings__Hnm` | the database. SQLite defaults to `App_Data\homenetworkmonitor-site.db` next to the executable; for SQL Server, this or the parts below |
| `Site__Db__Server`, `__Database`, `__User`, `__Password` | SQL Server by parts, for a host that won't store `;` or `=` ([docs/sql-server.md](docs/sql-server.md)) |
| `Site__DataDirectory` | where the SQLite file and the sign-in keys live (default `App_Data` next to the executable) |
| `Site__PublicUrl` | the site's public address, for links in alert emails and as the passkey origin |
| `Site__SetupToken` | on a host where you can't run `set-admin`: set it, open `/setup` once, create the admin; setup then closes for good |
| `Site__RequireHttps` | `false` on a plain-http intranet install (default `true`) |
| `Site__HttpsPort` | the public https port http is redirected to (default `443`) |
| `Email__FromAddress`, `Email__Smtp__Host`, `__Port`, `__Username`, `__Password`, `__Encryption` | the mail server alert emails go through |

On SQL Server, run the scripts in `src/HomeNetworkMonitor.Web/Database/SqlServer` in order (or
`HomeNetworkMonitor.Web db-init`, which applies them using the site's own configuration). They are
plain, idempotent SQL; there are no EF migrations. `Database/Sqlite` holds the same schema for SQLite.
[docs/sql-server.md](docs/sql-server.md) has the details.

## Build and test

```powershell
dotnet test HomeNetworkMonitor.slnx
```

| Project | What it is |
|---|---|
| `HomeNetworkMonitor.Core` | the push envelope and payloads, signing and verifying, the password hash - shared by home and the site |
| `HomeNetworkMonitor.Store` | home's SQLite database |
| `HomeNetworkMonitor.Ingest` | NetFlow/IPFIX and syslog listeners, GeoIP, the Peplink client, the demo generator |
| `HomeNetworkMonitor.Import` | a one-time importer from the original Python collector's database |
| `HomeNetworkMonitor.Dashboard` | the dashboard front end (HTML, CSS, JavaScript, the map), served by both home and the site |
| `HomeNetworkMonitor.Service` | the home service |
| `HomeNetworkMonitor.Web` | the website |
| `tests/` | xUnit tests: the site's run on real SQLite, and on SQL Server LocalDB where it is installed |

The project started as a Python collector run in Docker; [docs/history.md](docs/history.md) says
where that went.

## License and contributing

Copyright (C) 2026 wwlgray and contributors. Licensed under the
[GNU Affero General Public License v3.0 or later](LICENSE).

In plain words: use it, change it and share it freely. If you give anyone a modified version, **or
let anyone use a modified version over a network** (for example, a dashboard reachable from outside
your home), you must make your modified source available under the same license. The website's
homepage links to the source; keep it pointing at your version.

**Please send improvements back here** as pull requests, so everyone gets them. See
[CONTRIBUTING.md](CONTRIBUTING.md).

Credits: IP geolocation by [DB-IP](https://db-ip.com) (CC BY 4.0, downloaded at runtime), flags by
[flag-icons](https://github.com/lipis/flag-icons) (MIT, `src/HomeNetworkMonitor.Dashboard/wwwroot/flags/LICENSE`),
map by [world-atlas](https://github.com/topojson/world-atlas) / Natural Earth, charts by
[D3](https://d3js.org) and topojson-client (ISC).
