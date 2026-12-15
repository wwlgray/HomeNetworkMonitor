using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;

namespace HomeNetworkMonitor.Web.Database;

/// <summary>The database engines the site runs on.</summary>
public enum DatabaseProvider
{
    SqlServer,
    Sqlite,
}

/// <summary>
/// Applies the plain SQL schema scripts in <c>Database/SqlServer</c> or <c>Database/Sqlite</c>, in
/// file-name order. Every script is idempotent and records itself in SiteSchemaScript, so running
/// them again on a database that already has them changes nothing.
/// </summary>
public static partial class SchemaScripts
{
    /// <summary>The folder (under <paramref name="root"/>) that holds one provider's scripts.</summary>
    public static string Folder(string root, DatabaseProvider provider) =>
        Path.Combine(root, "Database", provider == DatabaseProvider.SqlServer ? "SqlServer" : "Sqlite");

    /// <summary>The scripts in one folder, in the order they run.</summary>
    public static IReadOnlyList<string> List(string folder) =>
        Directory.GetFiles(folder, "*.sql").OrderBy(Path.GetFileName, StringComparer.Ordinal).ToList();

    /// <summary>
    /// Splits a SQL Server script on its <c>GO</c> lines (a line holding only GO, any case), the way
    /// sqlcmd does. Empty batches are dropped. SQLite scripts have no GO and run as one batch.
    /// </summary>
    public static IReadOnlyList<string> SplitBatches(string script)
    {
        var batches = new List<string>();
        var current = new StringBuilder();
        foreach (var line in script.Replace("\r\n", "\n").Split('\n'))
        {
            if (GoLine().IsMatch(line))
            {
                Add(batches, current);
                continue;
            }
            current.Append(line).Append('\n');
        }
        Add(batches, current);
        return batches;

        static void Add(List<string> batches, StringBuilder sb)
        {
            var text = sb.ToString();
            sb.Clear();
            // A batch of only comments and blank lines is nothing to run.
            var meaningful = text.Split('\n').Any(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("--", StringComparison.Ordinal));
            if (meaningful) batches.Add(text.Trim());
        }
    }

    /// <summary>
    /// Runs every script in <paramref name="folder"/> that SiteSchemaScript does not record yet, on
    /// an open connection. Returns the names of the scripts run. <paramref name="log"/> gets one
    /// line per script; it never sees the connection string. Skipping recorded scripts is what
    /// lets a SQLite script add a column: SQLite has no "ADD COLUMN IF NOT EXISTS", and the SQLite
    /// scripts run at every start.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ApplyAsync(DbConnection connection, DatabaseProvider provider, string folder,
        Action<string>? log = null, CancellationToken cancel = default)
    {
        var done = await RecordedAsync(connection, provider, cancel);
        var applied = new List<string>();
        foreach (var file in List(folder))
        {
            if (done.Contains(Path.GetFileNameWithoutExtension(file))) continue;
            var text = await File.ReadAllTextAsync(file, cancel);
            var batches = provider == DatabaseProvider.SqlServer ? SplitBatches(text) : [text];
            foreach (var batch in batches)
            {
                await using var cmd = connection.CreateCommand();
                cmd.CommandText = batch;
                cmd.CommandTimeout = 120;
                await cmd.ExecuteNonQueryAsync(cancel);
            }
            applied.Add(Path.GetFileName(file));
            log?.Invoke($"applied {Path.GetFileName(file)} ({batches.Count} batch{(batches.Count == 1 ? "" : "es")})");
        }
        if (applied.Count == 0) log?.Invoke("every script already applied");
        return applied;
    }

    /// <summary>The scripts SiteSchemaScript records; empty on a new database (no table yet).</summary>
    private static async Task<HashSet<string>> RecordedAsync(DbConnection connection, DatabaseProvider provider, CancellationToken cancel)
    {
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = provider == DatabaseProvider.SqlServer ? "SELECT Script FROM dbo.SiteSchemaScript" : "SELECT Script FROM SiteSchemaScript";
            await using var reader = await cmd.ExecuteReaderAsync(cancel);
            while (await reader.ReadAsync(cancel)) done.Add(reader.GetString(0));
        }
        catch (DbException)
        {
            // No SiteSchemaScript table: a new database, so every script runs.
        }
        return done;
    }

    [GeneratedRegex(@"^\s*GO\s*(--.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex GoLine();
}
