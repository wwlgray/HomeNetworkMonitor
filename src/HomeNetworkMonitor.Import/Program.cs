using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Import;

// One-shot import of the Python collector's history into the new service's database.
//
//   dotnet run --project src/HomeNetworkMonitor.Import -- <copy-of-legacy.db> <target.db>
//
// <copy-of-legacy.db> is a COPY of the production database, made with docker cp into a throwaway
// folder (the brief's rule); the tool opens it read-only and never touches the container.
// <target.db> is the new service's database. The report prints counts only - never names, MACs
// or real IPs - because the report may be pasted anywhere.
if (args.Length != 2)
{
    Console.Error.WriteLine("usage: HomeNetworkMonitor.Import <legacy-copy.db> <target.db>");
    return 1;
}

var legacyPath = Path.GetFullPath(args[0]);
var targetPath = Path.GetFullPath(args[1]);
if (!File.Exists(legacyPath))
{
    Console.Error.WriteLine($"The legacy copy does not exist: {legacyPath}");
    return 1;
}

using var target = new Store(targetPath);
var report = LegacyImport.Run(legacyPath, target);

Console.WriteLine($"devices created:    {report.DevicesCreated}");
Console.WriteLine($"names found:        {report.NamesFound}");
Console.WriteLine($"names imported:     {report.NamesImported}");
Console.WriteLine($"names skipped:      {report.NamesSkippedAmbiguous} ambiguous, {report.NamesSkippedNoMapping} without a device");
Console.WriteLine($"traffic minute rows:{report.TrafficMinuteRows}");
Console.WriteLine($"traffic hour rows:  {report.TrafficHourRows}");
Console.WriteLine($"traffic rows skipped (IP not cleanly mapped): {report.TrafficRowsSkipped}");
Console.WriteLine($"remotes imported:   {report.RemotesImported}");
Console.WriteLine($"events imported:    {report.EventsImported}");
Console.WriteLine($"events skipped:     {report.EventsSkipped}");
return 0;
