# Home Network Monitor

See what your network is doing, live, from a self-hosted dashboard. Home Network Monitor watches
your router and shows which devices talk to which companies and countries, how each internet
connection is holding up, and when something needs you. It runs on one Windows PC on your own
network, keeps its data in a local SQLite file, and sends nothing out unless you set up the optional
website.

**[Try the live demo](https://homenetworkmonitor.com/demo)** - the real dashboard on generated
data, no sign-in.

![The dashboard, on demo data](src/HomeNetworkMonitor.Web/wwwroot/img/dashboard.png)

- **Activity**: traffic from the last hour to the last month, a globe or flat map of destinations,
  top devices, companies, countries, services and remote hosts.
- **Devices**: every device seen, online or not, with live speed, charts and current connections.
  Addresses stay behind an eye button.
- **Health**: key machines checked every 30 seconds with uptime over 24 hours and 7 days, each WAN's
  state and data use against a cap, the failover timeline, and Tailscale devices online.
- **Link**: a point-to-point radio link's signal, noise, capacity and use, both ends.
- **Alerts**: WAN down or failover, a weak or slow radio link, a key machine down, a Tailscale device
  offline, a new device, unusual upload, a data cap warning. Each rule can be turned off or snoozed.
- **Settings**: a tab on the dashboard. Changes apply without a restart.

Built around a **Peplink** router (its Router API gives device names, WAN status and per-device
speed). NetFlow/IPFIX and syslog work from almost any router, Ubiquiti included.

## Quick start: on your own network, in about five minutes

You need a Windows 10/11 or Windows Server PC that stays on, the
[.NET 10 SDK](https://dotnet.microsoft.com/download) and git. Run these in an **elevated**
PowerShell (Run as administrator).

**1. Build and install the service.**

```powershell
git clone https://github.com/wwlgray/HomeNetworkMonitor.git
cd HomeNetworkMonitor
dotnet publish src/HomeNetworkMonitor.Service -c Release -o C:\Services\HomeNetworkMonitor
sc.exe create HomeNetworkMonitor binPath= "C:\Services\HomeNetworkMonitor\HomeNetworkMonitor.Service.exe" start= delayed-auto DisplayName= "Home Network Monitor"
```

Keep the space after every `=` in the `sc.exe` line; without it Windows creates a service that
points at nothing.

**2. Set the admin password.** The user name is `admin`. The command asks for the password twice,
with the echo off; never put a password on the command line.

```powershell
& "C:\Services\HomeNetworkMonitor\HomeNetworkMonitor.Service.exe" set-admin
```

**3. Start it and check it.**

```powershell
sc.exe start HomeNetworkMonitor
curl.exe http://localhost:8090/health
```

`/health` answers `"ok":true` and `"admin_set":true`. The database is created at
`C:\Services\HomeNetworkMonitor\data\homenetworkmonitor.db`; there is no database server to set up.

**4. Let the rest of your network in** (optional). To open the dashboard from other machines on
your LAN:

```powershell
New-NetFirewallRule -DisplayName "Home Network Monitor (LAN)" -Direction Inbound -Protocol TCP -LocalPort 8090 -RemoteAddress LocalSubnet -Action Allow
```

**5. Point it at the router.** Open `http://localhost:8090` (or `http://<this-pc>:8090`), sign in,
and open the **Settings** tab:

- **Router**: the router type (`peplink`, or `none` for any other router), its address and a
  read-only login.
- **Ingest**: turn on *Listen for NetFlow* (UDP 2055) and *Listen for syslog* (UDP 5514).

Then, on the router, send NetFlow/IPFIX and syslog to this PC. [docs/router-setup.md](docs/router-setup.md)
has the exact steps for Peplink and Ubiquiti, the firewall rules for those two ports, and what to
check if a panel stays empty. Within a minute or two the Activity tab starts filling in.

To change the port or move the data folder, copy
[examples/service.appsettings.Production.json](examples/service.appsettings.Production.json) next
to the executable as `appsettings.Production.json`. Upgrades leave that file alone.

To remove it: `sc.exe stop HomeNetworkMonitor`, then `sc.exe delete HomeNetworkMonitor`. The folder
and its data stay until you delete them.

### Try it without a router

```powershell
$env:HNM_DATA_DIR = "$env:TEMP\hnm-demo"
$env:Kestrel__Endpoints__Http__Url = "http://localhost:8091"   # not 8090, so it never meets an installed service
dotnet run --project src/HomeNetworkMonitor.Service -- --demo
```

Demo mode fills a throwaway database with synthetic devices, traffic, a radio link and health
checks, and refuses to run against the installed service's data folder. The demo's admin name and
password are in `AdminSetup.cs` and `DemoData.cs`.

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

- **The home service** (`src/HomeNetworkMonitor.Service`) does the work: a Windows service with its
  own SQLite database. On your LAN, this is all you need.
- **The website** (`src/HomeNetworkMonitor.Web`) is optional: it puts the dashboard on the internet
  without opening anything at home. Home pushes it signed snapshots (ECDSA, with a timestamp and a
  nonce), so the site can check that a push came from home but can never fake one, and nothing at
  home listens to the internet - it works behind CGNAT. The hosted dashboard carries no LAN address
  or MAC; the admin sees one at a time, on request.

## Documentation

| Guide | What it covers |
|---|---|
| [Router setup](docs/router-setup.md) | Peplink (Router API, SNMP, NetFlow, syslog), Ubiquiti, any other router |
| [Remote access](docs/remote-access.md) | reaching the dashboard over Tailscale; putting the website behind a reverse proxy |
| [The website](docs/website.md) | installing the optional website: SQLite or SQL Server, settings, pairing with home, alert email |
| [SQL Server and IIS](docs/sql-server.md) | the website on SQL Server and IIS, shared hosting |
| [Upgrading and backups](docs/upgrading.md) | moving to a new version, backing up and restoring both sides |
| [Troubleshooting](docs/troubleshooting.md) | the errors people actually hit, and what fixes them |
| [examples/](examples) | sample configuration files with placeholder values |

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
