# Router setup

What to set **on the router** and what to set **in the service's Settings tab**. Throughout,
**`<host>`** is the LAN address of the Windows PC running the service.

The service listens on two UDP ports, each switched on in **Settings → Ingest**:

| Feed | Default port | What it gives you |
|---|---|---|
| NetFlow / IPFIX | `2055/udp` | the traffic map, devices, companies, countries, services, the device panel's connections |
| Syslog | `5514/udp` | blocked connections (firewall lines) and the router's own events |

Both are off until you turn them on, and a port that is already taken is reported in the service's
log rather than stopping it. Allow them through the Windows Firewall from the router only (run as
administrator; put your router's address in place of `192.168.50.1`):

```powershell
New-NetFirewallRule -DisplayName "Home Network Monitor (flows)"  -Direction Inbound -Protocol UDP -LocalPort 2055 -RemoteAddress 192.168.50.1 -Action Allow
New-NetFirewallRule -DisplayName "Home Network Monitor (syslog)" -Direction Inbound -Protocol UDP -LocalPort 5514 -RemoteAddress 192.168.50.1 -Action Allow
```

## What each router gives you

| | Peplink (Router API) | Any router (no API) |
|---|---|---|
| Traffic map, devices, companies, countries, services (NetFlow/IPFIX) | ✔ | ✔ |
| Blocked connections and router events (syslog) | ✔ | ✔ |
| Device names, who is online, live per-device speed | ✔ | – (name devices on the Devices tab) |
| WAN status and failovers (Health tab) | ✔ | – |
| Per-WAN live speed and data use against a cap | ✔ with SNMP | – |

**Router type** in Settings offers `unifi`, but the service has no UniFi backend yet: with
Ubiquiti choose `none` and send NetFlow (see [Ubiquiti](#ubiquiti) below).

## Peplink

Tested on a Balance One; any Peplink that can send syslog and NetFlow should work. The Router API
needs firmware 8.0.1 or later.

### On the router

**1. Syslog** — web admin → **System → Event Log** (older firmware: System → Remote Syslog)

| Setting | Value |
|---|---|
| Remote Syslog | ✔ Enable |
| Remote Syslog Host | `<host>` |
| Port | `5514` |

Save, then **Apply Changes**.

**2. Flow export** — the support page `https://<router>/cgi-bin/MANGA/support.cgi` (firmware 8.1+), section **NetFlow**

| Setting | Value |
|---|---|
| Enable | ✔ |
| Protocol | IPFIX if offered, else NetFlow v9 (v5 works, IPv4 only) |
| Server IP / Port | `<host>` / `2055` |
| Active Flow Timeout | 1 minute (the default 30 delays long streams by half an hour) |
| Inactive Flow Timeout | 15 seconds |

**3. Firewall logging** — **Network → Firewall → Access Rules**, add an Inbound Firewall Rule

| Field | Value |
|---|---|
| Name | `Log-Deny-Inbound` |
| Protocol / Source / Destination | Any / Any / Any |
| Action | Deny |
| Event Logging | ✔ Enable |

Place it below any Allow rules for services you really expose and above the Default rule. A
Peplink only logs drops that match a rule with Event Logging on.

**4. Read-only login** — **System → Admin Security**: add a **Read-only** user, for example
`monitor`. The web admin must be reachable from the LAN over HTTPS (the default).

**5. SNMP (optional, for per-WAN speed and data use)** — in the router's web admin, enable SNMP v2c
with a read-only community, reachable from `<host>` only (the menu's place varies by firmware). The Router API has no per-WAN rates; the
service reads the WAN interfaces' counters over SNMP instead.

### In the Settings tab

| Group | Setting | Value |
|---|---|---|
| Router | Router type | `peplink` |
| Router | Router address | `https://<router address>`, e.g. `https://192.168.50.1` |
| Router | Username / Password | the read-only user |
| Router | Check the router's certificate | off, unless the router has a trusted certificate |
| Router | SNMP community (read-only) | the community from step 5, or blank |
| Ingest | Listen for NetFlow / Flow port | on / `2055` |
| Ingest | Listen for syslog / Syslog port | on / `5514` |

Save. The router backend, the listeners and the website push all pick the change up without a
restart.

### Check

- The status line at the top of the dashboard shows the time of the last router poll.
- Within a minute or two the Activity tab's flow count rises and the map draws destinations.
- `http://localhost:8090/health` answers without a login; after signing in, `/api/health` shows
  the router poll's last error, if any.

## Ubiquiti

There is no Ubiquiti backend yet (contributions welcome, see CONTRIBUTING.md): choose **Router
type = none** in Settings, even though the list offers `unifi`. NetFlow/IPFIX gives you the map,
devices, companies, countries and services. Name devices on the Devices tab.

### UniFi gateways (Dream Machine, Cloud Gateway, UniFi Express and the like)

- **NetFlow / IPFIX:** in UniFi Network, **Settings → CyberSecure → Traffic Logging**, turn on
  NetFlow (IPFIX) and send it to `<host>`, port `2055`. Ubiquiti's help says Traffic Logging needs
  the console's internal SSD or added storage. Menus move between UniFi Network versions; if yours
  differs, search Ubiquiti's help for "NetFlow".
- **Syslog:** UniFi's SIEM export (in the same area) sends CEF-formatted lines. The service stores
  them as router events, but its firewall parser reads `SRC=… DST=…` lines, so UniFi's blocked
  connections do not show as such yet. A CEF parser is a welcome contribution.

### EdgeRouter (EdgeOS)

From the CLI (`configure` mode), with your WAN interface in place of `eth0`:

```
set system flow-accounting interface eth0
set system flow-accounting netflow version 9
set system flow-accounting netflow server <host> port 2055
set system syslog host <host> facility all level notice
commit ; save
```

EdgeOS always sends syslog to UDP **514**; Ubiquiti documents no way to change that port. So in the
service's **Settings → Ingest**, set the **Syslog port** to `514`, and allow UDP 514 (not 5514) in
the Windows Firewall rule above. EdgeOS firewall log lines are iptables-style
(`SRC=… DST=… PROTO=… SPT=… DPT=…`), so firewall rules with logging turned on show up as blocked
connections. In `configure` mode, `show system flow-accounting` shows the export settings; the
dashboard's flow count shows that flows arrive.

## Any other router

Choose **Router type = none**. Point the router's NetFlow/IPFIX export at `<host>:2055` and its
syslog at `<host>:5514`, both UDP. Firewall lines are read in the Peplink format
(`Denied CONN=wan SRC=… DST=… PROTO=TCP SPT=… DPT=…`) and the iptables format used by most other
routers (`… SRC=… DST=… PROTO=… SPT=… DPT=…`). Name devices on the Devices tab.

## If something stays empty

| Symptom | Look at |
|---|---|
| No flows | the router's flow target is `<host>` and port `2055`, UDP; Listen for NetFlow is on; the Windows Firewall rule allows the router |
| No blocked connections | syslog target `<host>`, port `5514`, UDP; Listen for syslog is on; a firewall rule on the router has Event Logging on |
| Long downloads appear late | the router's active flow timeout is 1 minute, not the default 30 |
| No device names or WAN status | Router type is `peplink`, the address starts with `https://`, the read-only login is right (`/api/health` gives the router's own words) |
| No per-WAN speed or data use | the SNMP community is set on both sides and the router allows `<host>` |
| "could not bind" in the log | another program owns the port: change it in Settings and on the router |
