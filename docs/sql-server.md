# Running the website on SQL Server and IIS

The website uses SQLite unless you tell it otherwise, and SQLite needs nothing installed. Use SQL
Server when your host gives you one, or when you already run one.

## 1. Create the tables

The schema is plain SQL in `src/HomeNetworkMonitor.Web/Database/SqlServer`, run in file-name order.
Each script only creates what is missing, so running one twice changes nothing, and each records
itself in `dbo.SiteSchemaScript`. There are no EF migrations.

Either run them with your usual tool (SSMS, Azure Data Studio, `sqlcmd -i`), or let the site do it
with the same configuration it runs with:

```powershell
HomeNetworkMonitor.Web.exe db-init
```

The account needs rights to create tables and indexes for this step only; the site itself only
reads and writes rows. At start-up the site checks `dbo.SiteSchemaScript` and logs any script that
has not been applied; a page that needs a missing table says so instead of failing.

## 2. Tell the site where the database is

Set `Site__DatabaseProvider` to `SqlServer`, then give the connection in one of two ways.

**A whole connection string** in `ConnectionStrings__Hnm`:

```
Server=sql.example.com;Database=hnm;User Id=hnm_user;Password=...;Encrypt=True
```

**Or the parts**, for a host whose control panel will not store a value containing `;` or `=`:

| Setting | Value |
|---|---|
| `Site__Db__Server` | the server, e.g. `sql.example.com` or `sql.example.com,1433` |
| `Site__Db__Database` | the database name |
| `Site__Db__User` | the SQL login |
| `Site__Db__Password` | its password |

The site builds the connection from the parts only when `ConnectionStrings__Hnm` is empty. It
always encrypts the connection (`Encrypt=True`) and trusts the certificate the server presents
(`TrustServerCertificate=True`), because shared hosts often present one that does not match the
name you connect by. A part that is missing stops the site at start-up with the name of the setting
- never its value. Neither the string nor any part of it is logged.

**Where the settings live on shared hosting.** On some hosts (site4now among them) the environment
settings belong to the **application pool**, not the site. Move the site to another pool and they
stay behind: the site then finds no database settings and quietly falls back to SQLite in
`App_Data` - an empty database, so the admin you set "isn't there". After any pool change, set the
settings on the new pool and check `/healthz`: it says `"provider":"SqlServer"` or `"Sqlite"`. The
site also logs a warning at start-up when it falls back to SQLite under IIS with `Site__PublicUrl`
set.

## 3. Set the admin

On a machine that can reach the database, with the same settings in the environment:

```powershell
HomeNetworkMonitor.Web.exe set-admin
```

It asks for a user name and the password twice, with the echo off. Where you can't run a command
on the host, set `Site__SetupToken` instead and open `/setup` once.

## Moving between SQLite and SQL Server

The two schemas have the same tables and columns (a test holds them to it), so rows copy across
with any tool that copies tables by name. Copy parents before children (`NetworkSnapshot` before
`NetworkSnapshotDevice`, `NetworkRollup` before `NetworkRollupDevice`) and keep the identity values.

## Hosting on IIS

The site is published **out-of-process** (`AspNetCoreHostingModel` is `OutOfProcess` in the
project): the ASP.NET Core Module starts it as its own process and proxies requests to it.
**On shared hosting, an ASP.NET Core app needs an application pool with no other ASP.NET Core app
in it, or every ASP.NET Core Module app in that pool must use the same hosting model.** IIS allows
only one in-process app per pool (a second fails with HTTP 500.35), and it will not mix hosting
models in one pool either: whichever app the module loads first sets the model, and the other gets
HTTP 500.34 - taking down a site that was working. Out-of-process alone is not enough if the pool
already runs an in-process app.

Out-of-process, the site runs as its own `dotnet` process, so it does not care whether the pool is
32-bit or 64-bit or which .NET CLR version the pool names. Every minute it writes its memory use
and start time to `App_Data\logs\process-yyyyMMdd.csv`, so a pool memory limit or recycling shows.

Behind the module the site still sees the original request: the scheme (`X-Forwarded-Proto`), the
client's address (`X-Forwarded-For`, which the sign-in and push rate limits count by) and the path.
Only requests carrying the module's pairing token are accepted. Plain http is redirected to https on
port 443 (`Site__HttpsPort` changes it). The push signature covers the request body only, so the
proxy cannot affect it.

Keep the pool running. The site does work between requests - it raises "Home has gone quiet"
when pushes stop, mails alerts and prunes old data - and an idle timeout stops it exactly when home
goes quiet, so that alert never fires. Set the pool's idle timeout to 0 (or its start mode to
AlwaysRunning) where the host allows it. The site logs a warning with its uptime whenever the host
asks it to stop.

Give the application pool's identity write access to the site's `App_Data` folder: the sign-in
keys and the daily log (`App_Data\logs\site-yyyyMMdd.log`, warnings and errors, kept 14 days)
live there. `/healthz` answers `storage: false` when it cannot write.
