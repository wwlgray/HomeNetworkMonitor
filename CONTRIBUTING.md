# Contributing

Improvements are welcome, and the point of the license is that they come back here so everyone
gets them.

## Send your improvements back

Home Network Monitor is licensed under the [GNU Affero General Public License v3.0 or later](LICENSE).
The "Affero" part matters for a dashboard: if you run a **modified** version that other people use
over a network - a website your family, a client or the public can reach - you must offer those
users your modified source, under the same license. Running it unmodified, or modified only for
yourself on your own machines, asks nothing of you.

The easiest way to meet that, and the way that helps everyone, is to send the change back here as
a pull request. Then your version and this one are the same, and the website's "source" link can
keep pointing here. If you keep a fork instead, point the link on your site's homepage at your
fork.

## How

1. Fork this repository and make your change on a branch.
2. Test it: `dotnet test HomeNetworkMonitor.slnx`. For UI changes, the demo mode
   (`dotnet run --project src/HomeNetworkMonitor.Service -- --demo`, see the README) runs the whole
   dashboard on synthetic data with no router.
3. Open a pull request against `main` describing what changed and why, with a screenshot for UI changes.

By opening a pull request you agree that your contribution is licensed under the
[AGPL-3.0-or-later](LICENSE), the same as the rest of the project.

## Good things to send

- support for other Peplink models or firmware versions (say which you tested)
- support for other routers: an `IRouterBackend` in `src/HomeNetworkMonitor.Ingest`, chosen in
  Settings; say what you tested it on. A UniFi backend is the most wanted
- more syslog formats, such as UniFi's CEF lines, ideally with sample lines (addresses changed)
- fixes to the NetFlow/IPFIX parsing, ideally with a sample packet
- new panels, map improvements, performance fixes
- corrections to the guides in `docs/`, especially steps for a router you own

## Keep personal details out

No real public IPs, MAC addresses, device or machine names, locations, email addresses or
credentials in code, tests, screenshots, sample data or docs. Use the demo data, `example.com`
names, and documentation addresses (`192.0.2.x`, `198.51.100.x`, `203.0.113.x`). Take screenshots
from the demo mode.
