# Where the Python collector went

Home Network Monitor started as a Python collector (`app/`, an aiohttp server with a D3 front end)
run in Docker (`Dockerfile`, `docker-compose.yml`, `.env`), plus an ASP.NET Core relay website
(`server-dotnet/`) that the collector long-polled so the dashboard could be seen from outside.

Both were replaced:

- The **home service** (`src/HomeNetworkMonitor.Service`) does everything the collector did -
  NetFlow/IPFIX and syslog ingest, offline GeoIP, the router poll, the dashboard - as a Windows
  service with its own SQLite database, plus the device inventory, the radio link, key-machine
  checks and alerts. Its importer (`src/HomeNetworkMonitor.Import`) carried the collector's device
  names and history across.
- The **website** (`src/HomeNetworkMonitor.Web`) replaced the relay. Home no longer answers
  requests from the site: it pushes signed, address-free snapshots out to it, so nothing at home
  listens to the internet.

The old code was removed from the tree once nothing depended on it. It is still in the git
history: the last commit that has all of it is `e290316`.

```
git show e290316:app/collector.py      # one file
git archive e290316 app server-dotnet | tar -x -C old/   # the lot
```

Some comments in `src/` still say a piece "follows the collector" - for example the syslog parser
and the port-to-service table. That is where their rules came from; the commit above has the
originals.
