# Troubleshooting

Start with the two health checks. Neither needs a login:

- Home: `http://localhost:8090/health` - `ok`, the database `schema`, `admin_set`, and the
  `tailscale` read. Signed in, `/api/health` adds the router poll's last error in the router's own
  words.
- Website: `https://your-site/healthz` - `ok`, `provider` (`SqlServer` or `Sqlite`), `database`
  (can it connect) and `storage` (can it write its data folder).

Home logs to the Windows **Application** event log; the website writes warnings and errors to
`App_Data\logs\site-yyyyMMdd.log` (kept 14 days).

## Home service

| Symptom | Cause and fix |
|---|---|
| `sc.exe create` "succeeds" but the service won't start | A missing space after `binPath=` (or another `=`). Delete the service and create it again, keeping the space |
| "could not bind" in the log | Another program owns 8090, 2055 or 5514. Change the port in `appsettings.Production.json` (dashboard) or in Settings → Ingest (and on the router) |
| No flows, no blocked connections, no device names | See the table at the end of [router-setup.md](router-setup.md) |
| `"admin_set":false`, or you forgot the password | Run `HomeNetworkMonitor.Service.exe set-admin` again, elevated |
| Health tab: Tailscale shows an error | The service runs as LocalSystem; `tailscale status --json` must work for that account. See [remote-access.md](remote-access.md) |
| "Website push failed: … answered 401" | The site does not have home's public key, or has an old one: paste it again ([website.md](website.md#6-pair-home-with-the-site-the-push-key)). Or a clock is off: a push older than 5 minutes is refused, so check the time on home's PC |
| "Website push failed: … answered 4xx" for one kind | Home is newer than the site. Upgrade the site; home pauses that kind and catches up |

## Website

### "The database is not set up yet" (HTTP 503)

A page needed a table that does not exist: the site is on SQL Server and a script in
`Database/SqlServer` has not been run, usually after an upgrade. The page names the table. Run the
missing scripts, or `HomeNetworkMonitor.Web.exe db-init` with the site's settings, then reload. The
site's log also lists unapplied scripts at start-up. On SQLite this does not happen: the site
applies its own scripts.

### "No admin" on the sign-in page, though you set one

The site is not using the database you set the admin in. Check `/healthz`: if `provider` says
`Sqlite` but you meant SQL Server, the database settings are not reaching the site. On some shared
hosts (site4now among them) environment settings belong to the **application pool**, not the site,
and stay behind when the site moves to another pool. Set them where the site runs now and restart
it. The site also logs a warning at start-up when it falls back to SQLite under IIS with
`Site__PublicUrl` set.

### HTTP 500.34 or 500.35 under IIS, or another site in the pool breaks

IIS hosting-model clash. An application pool can run only one in-process ASP.NET Core app (a
second gets **500.35**), and it will not mix in-process and out-of-process apps (whichever loads
second gets **500.34** - and that can be the site that was working). This site is published
out-of-process. Either give it a pool with no other ASP.NET Core app in it, or make every ASP.NET
Core app in that pool out-of-process. Details in [sql-server.md](sql-server.md#hosting-on-iis).

### HTTP 502.5 under IIS, nothing in the site's log

The process died before it could log. Turn on `stdoutLogEnabled="true"` in the site's `web.config`
for one start, open the site, and read `logs\stdout_*.log` next to it. Turn it off again
afterwards. A missing database setting or a folder the pool's account cannot read are the usual
causes.

### Endless redirects behind nginx or Caddy

The site doesn't know the visitor used https. Set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` and
listen on `127.0.0.1` only. See [remote-access.md](remote-access.md).

### Files that 404 on shared hosting, though they were published

On some shared hosts, files that a publish creates for the first time can come out unreadable by
the application pool's account: the file is there, but the site answers 404 with an empty body.
Files that already existed and were only updated are fine. The site's icons and `favicon.ico` are
built into the program and served from there, so they are not affected. For anything else:

- Reset the folder permissions for the pool's account in the host's control panel, if it has the
  setting, or ask the host to.
- With Web Deploy, the `setAcl` provider can grant read on the site folder after a sync; some hosts
  accept it without it helping.
- `/healthz` showing `storage:false` is the same problem on `App_Data`: the account needs Modify
  there.

### "Home has gone quiet" never arrives when home goes down

The host stops the site when no one visits it, so nothing is running to notice the silence. Set the pool's idle timeout to 0, or its start mode to
AlwaysRunning, where the host allows it ([website.md](website.md#keep-it-running)).
