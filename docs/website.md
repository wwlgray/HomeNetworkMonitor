# The website (optional)

The home service already serves the dashboard on your own network. The website is for seeing it
from anywhere else. Home pushes signed snapshots out to the site, so nothing at home is opened to
the internet, and it works behind CGNAT (Starlink, mobile broadband).

The site's root (`/`) is a public project page with a demo at `/demo`; the dashboard is at
`/network`, behind one admin login (a password, plus passkeys if you add them).

## 1. Publish it

The site runs anywhere ASP.NET Core 10 runs: behind IIS, or as a plain process behind a reverse
proxy.

```powershell
dotnet publish src/HomeNetworkMonitor.Web -c Release -o C:\Sites\HomeNetworkMonitor
```

## 2. Pick the database

| | SQLite (default) | SQL Server |
|---|---|---|
| Good for | your own server, an intranet, a small VPS | a host that gives you SQL Server, or one you already run |
| Set up | nothing: the site creates `App_Data\homenetworkmonitor-site.db` and its tables at start-up | run the scripts once, see [sql-server.md](sql-server.md) |
| Setting | `Site__DatabaseProvider=Sqlite` (or leave it out) | `Site__DatabaseProvider=SqlServer` plus the connection |

Both have the same tables. The scripts are plain SQL in `src/HomeNetworkMonitor.Web/Database`
(`SqlServer` and `Sqlite`), and each one only creates what is missing. There are no EF migrations.

## 3. Settings

Set them as environment variables (shown here), or put the same keys in an `appsettings.Production.json`
next to `HomeNetworkMonitor.Web.exe` - see
[examples/site.appsettings.Production.json](../examples/site.appsettings.Production.json). A
publish does not overwrite that file. Keep passwords out of anything you commit.

| Setting | What it does |
|---|---|
| `Site__DatabaseProvider` | `Sqlite` (default) or `SqlServer` |
| `ConnectionStrings__Hnm` | the database connection. SQLite defaults to `App_Data\homenetworkmonitor-site.db` next to the executable |
| `Site__Db__Server`, `Site__Db__Database`, `Site__Db__User`, `Site__Db__Password` | SQL Server by parts, for a host that won't store `;` or `=` ([sql-server.md](sql-server.md)) |
| `Site__DataDirectory` | where the SQLite file, the sign-in keys and the log live (default `App_Data` next to the executable) |
| `Site__PublicUrl` | the site's public address (`https://hnm.example.com`): links in alert emails, and the passkey origin |
| `Site__SetupToken` | only for a host where you can't run `set-admin`: set it, open `/setup` once and create the admin. Setup then closes for good |
| `Site__RequireHttps` | `false` only on a plain-http intranet install (default `true`) |
| `Site__HttpsPort` | the https port plain http is redirected to (default `443`) |
| `Email__FromAddress`, `Email__Smtp__Host`, `Email__Smtp__Port`, `Email__Smtp__Username`, `Email__Smtp__Password`, `Email__Smtp__Encryption` | the mail server alert emails go through (port 587 and StartTls by default) |
| `ASPNETCORE_FORWARDEDHEADERS_ENABLED` | `true` behind nginx, Caddy or another reverse proxy - see [remote-access.md](remote-access.md). Not needed under IIS |

## 4. Set the admin

On the server, with the same settings in the environment:

```powershell
C:\Sites\HomeNetworkMonitor\HomeNetworkMonitor.Web.exe set-admin
```

It asks for a user name, then the password twice with the echo off. Run it again to replace the
password; that also signs out every open session. Where you can't run a command on the host, use
`Site__SetupToken` and `/setup` instead.

## 5. Run it

Under IIS, see [sql-server.md](sql-server.md#hosting-on-iis): the site is published
out-of-process, and the notes there about shared application pools matter.

Without IIS, run it on a local port and put a reverse proxy with HTTPS in front
([remote-access.md](remote-access.md)):

```powershell
$env:ASPNETCORE_FORWARDEDHEADERS_ENABLED = "true"
C:\Sites\HomeNetworkMonitor\HomeNetworkMonitor.Web.exe --urls http://127.0.0.1:8095
```

On a plain-http intranet with no proxy, set `Site__RequireHttps=false` and listen on the LAN
instead (`--urls http://0.0.0.0:8095`). Passkeys need HTTPS, so on plain http you sign in with the
password only.

Check it: `/healthz` answers `{"ok":true,"provider":"Sqlite","database":true,"storage":true}` (or
`"SqlServer"`). `storage:false` means the site cannot write its data folder.

## 6. Pair home with the site (the push key)

Home signs every push with a private key that never leaves home; the site keeps only the matching
public key, so it can check pushes but never forge one.

1. In **home's** dashboard, **Settings → Website**, set the **Website URL** to the site's address
   (for example `https://hnm.example.com`) and save. Home makes its key pair and shows the
   **Public key** right there.
2. Copy that whole key, from `-----BEGIN PUBLIC KEY-----` to `-----END PUBLIC KEY-----`.
3. On the **site**, sign in, open the **Settings** tab, and paste it into **Home → Home's public
   key**. Save.

Home pushes to `<Website URL>/network/push` and starts within half a minute, then fills in older
history on its own. Until the key is saved, the site refuses every push (401), so nothing can push
data into a site that has not been paired. Pushing works with any router type.

## 7. Alert emails

Set the `Email__…` settings above, then fill in **Send alerts to** in the site's **Settings →
Alerts**. The site mails an alert when home stops pushing ("Home has gone quiet", after 5 minutes
by default), and when home raises one (WAN down, key machine down, and the rest), with a recovery
message when it clears. The same group sets how often one alert may be mailed again (30 minutes)
and the most emails an hour (12), so a flapping link cannot flood your inbox. The alert history is
on the **Alerts** tab either way. **Settings → General** sets how many days of history to keep
(30 by default) and the time zone.

## Keep it running

The site does work between requests: it raises "Home has gone quiet", mails alerts and prunes old
data. If the host stops idle apps (IIS's idle timeout), that alert can never fire. Under IIS, set
the pool's idle timeout to 0 or its start mode to AlwaysRunning where you can.
