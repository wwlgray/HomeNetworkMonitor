# Upgrading and backups

## What holds your data

| Side | Where | What is in it |
|---|---|---|
| Home service | `data\` next to the executable (or `HNM_DATA_DIR` / `HomeNetworkMonitor:DataDirectory`) | `homenetworkmonitor.db` with its `-wal` and `-shm` files: history, devices, settings, the router password, the admin password hash, and the push key pair. `geoip\` is downloaded again if lost |
| Website on SQLite | `App_Data\` next to the executable (or `Site__DataDirectory`) | `homenetworkmonitor-site.db` with `-wal` and `-shm`, `keys\` (sign-in cookie keys), `logs\` |
| Website on SQL Server | your database | every table; `App_Data\keys` and `App_Data\logs` still live on the web server |

Your own settings files (`appsettings.Production.json`) sit next to each executable. A publish does
not create or overwrite them; back them up with the data.

Both databases use SQLite's WAL mode, so a copy of the `.db` file alone, taken while the program
runs, can miss recent writes. Copy the `.db`, `-wal` and `-shm` files together while the program is
stopped.

**The push key pair lives in home's database.** Lose that database without a backup and home makes
a new pair: paste the new public key into the site's **Settings → Home** and pushing resumes.

## Back up the home service

In an elevated PowerShell (the service stops for a few seconds):

```powershell
$backup = "D:\Backups\HomeNetworkMonitor\$(Get-Date -Format yyyyMMdd-HHmm)"
New-Item -ItemType Directory -Force $backup | Out-Null
sc.exe stop HomeNetworkMonitor
Copy-Item C:\Services\HomeNetworkMonitor\data\homenetworkmonitor.db* $backup
sc.exe start HomeNetworkMonitor
```

To restore: stop the service, copy the three files back into `data\`, start it.

## Back up the website

- **SQLite:** stop the site (or its IIS application pool), copy `App_Data\homenetworkmonitor-site.db*`
  and `App_Data\keys`, start it again.
- **SQL Server:** your usual database backup. On shared hosting, the control panel's backup.

## Upgrade the home service

The service upgrades its own database at start-up. It only moves forward, so back up first: going
back to an older build means restoring the older database too.

In an elevated PowerShell, from your clone:

```powershell
git pull
sc.exe stop HomeNetworkMonitor
# back up the data now (above)
dotnet publish src/HomeNetworkMonitor.Service -c Release -o C:\Services\HomeNetworkMonitor
sc.exe start HomeNetworkMonitor
curl.exe http://localhost:8090/health
```

The publish replaces the program files and `appsettings.json`; it leaves `data\` and your
`appsettings.Production.json` alone. `/health` reports the database `schema` the new build runs.

## Upgrade the website

1. Back up (above).
2. **SQL Server only:** apply any new scripts in `src/HomeNetworkMonitor.Web/Database/SqlServer`
   before or right after the new build goes live - `HomeNetworkMonitor.Web.exe db-init` applies
   whatever is missing, with the site's own settings. Each script only creates what is missing, so
   running them all again is safe. On SQLite the site does this itself at start-up.
3. Publish the new build over the old one: `dotnet publish src/HomeNetworkMonitor.Web -c Release -o <site folder>`,
   or Web Deploy to your host. Leave `App_Data` in place.
4. Check `/healthz` and sign in.

Until a needed script has run, pages that use the new tables answer **503** with "The database is
not set up yet" and name the missing table; see [troubleshooting.md](troubleshooting.md).

When both sides change, upgrade the website first. If home is newer and sends something the site
does not take yet, the site answers 4xx and home pauses that kind of push (5 minutes, doubling up
to an hour) instead of retrying every few seconds, then catches up once the site is upgraded.
