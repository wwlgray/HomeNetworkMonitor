# Contributing

Improvements are welcome, and the point of the license is that they come back here so everyone
gets them.

1. Fork this repository and make your change on a branch.
2. Test it: `dotnet test HomeNetworkMonitor.slnx`. For UI changes, the demo mode
   (`dotnet run --project src/HomeNetworkMonitor.Service -- --demo`, see the README) runs the whole
   dashboard on synthetic data with no router.
3. Open a pull request against `main` describing what changed and why, with a screenshot for UI changes.

Good things to send:
- support for other Peplink models or firmware versions (say which you tested)
- support for other routers: an `IRouterBackend` in `src/HomeNetworkMonitor.Ingest`, chosen in
  Settings; say what you tested it on
- fixes to the NetFlow/IPFIX or syslog parsing, ideally with a sample packet or log line
- new panels, map improvements, performance fixes
- corrections to the setup guide

Please keep personal details out of code, screenshots and sample data: no real public IPs, MAC
addresses, device names, locations or credentials. Use the demo data or documentation addresses
(`192.0.2.x`, `203.0.113.x`, `198.51.100.x`).

By opening a pull request you agree that your contribution is licensed under the
[AGPL-3.0-or-later](LICENSE), the same as the rest of the project.
