using System.Text.RegularExpressions;
using HomeNetworkMonitor.Web.Database;
using Microsoft.Data.Sqlite;

namespace HomeNetworkMonitor.Web.Tests;

public sealed partial class SchemaScriptTests
{
    private static readonly string Root = AppContext.BaseDirectory;

    [Fact]
    public void Go_lines_split_batches_and_comment_only_batches_drop()
    {
        var batches = SchemaScripts.SplitBatches("-- header\nSET X ON;\nGO\n-- only a comment\ngo\nCREATE TABLE T (A int);\n  GO  \n");
        Assert.Equal(["-- header\nSET X ON;", "CREATE TABLE T (A int);"], batches);
    }

    [Fact]
    public void Go_inside_a_word_is_not_a_separator()
    {
        var batches = SchemaScripts.SplitBatches("SELECT 'GOOD' AS GOAL;\nGO");
        Assert.Single(batches);
    }

    [Fact]
    public async Task Sqlite_scripts_apply_twice_and_record_themselves()
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        var folder = SchemaScripts.Folder(Root, DatabaseProvider.Sqlite);

        var first = await SchemaScripts.ApplyAsync(db, DatabaseProvider.Sqlite, folder);
        var second = await SchemaScripts.ApplyAsync(db, DatabaseProvider.Sqlite, folder);

        Assert.Equal(["001_CreateSiteTables.sql", "002_CreateNetworkTables.sql", "003_AddDeviceFirstSeen.sql"], first);
        Assert.Empty(second); // recorded scripts are skipped: 003's ADD COLUMN would fail a second time
        Assert.Equal(first.Select(Path.GetFileNameWithoutExtension), await Strings(db, "SELECT Script FROM SiteSchemaScript ORDER BY Script"));
        var tables = await Strings(db, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name");
        Assert.Equal(SqlServerTables().Keys.Order(StringComparer.Ordinal), tables);
    }

    [Fact]
    public async Task Sqlite_and_sql_server_scripts_have_the_same_columns()
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        await SchemaScripts.ApplyAsync(db, DatabaseProvider.Sqlite, SchemaScripts.Folder(Root, DatabaseProvider.Sqlite));

        foreach (var (table, columns) in SqlServerTables())
        {
            var sqlite = await Strings(db, $"SELECT name FROM pragma_table_info('{table}')");
            Assert.True(columns.SequenceEqual(sqlite), $"{table}: SQL Server [{string.Join(", ", columns)}] vs SQLite [{string.Join(", ", sqlite)}]");
        }
    }

    [Fact]
    public async Task Sqlite_cascades_snapshot_rows_and_keeps_alert_home_ids_unique()
    {
        await using var db = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await db.OpenAsync();
        await SchemaScripts.ApplyAsync(db, DatabaseProvider.Sqlite, SchemaScripts.Folder(Root, DatabaseProvider.Sqlite));

        await Exec(db, """
            INSERT INTO NetworkSnapshot (Taken_Date, WindowSeconds, Router, RouterOk, WanDownKbps, WanUpKbps, LiveUpBps, LiveDownBps,
                UpBytes, DownBytes, Flows, Devices, Remotes, Blocked) VALUES ('2026-01-01 00:00:00', 300, 'ok', 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            INSERT INTO NetworkSnapshotWan (SnapshotID, WanId, DownKbps, UpKbps) VALUES (1, 1, 0, 0);
            DELETE FROM NetworkSnapshot;
            """);
        Assert.Empty(await Strings(db, "SELECT CAST(WanId AS TEXT) FROM NetworkSnapshotWan"));

        const string alert = "INSERT INTO NetworkAlert (AlertKey, Source, RuleName, Severity, Title, Raised_Date, HomeAlertId) VALUES ('k', 'home', 'r', 'warn', 't', '2026-01-01', {0});";
        await Exec(db, string.Format(alert, "NULL") + string.Format(alert, "NULL") + string.Format(alert, "'a1'"));
        await Assert.ThrowsAsync<SqliteException>(() => Exec(db, string.Format(alert, "'a1'")));
    }

    /// <summary>Table name to column names, in order, read from the SQL Server scripts' CREATE TABLEs.</summary>
    private static Dictionary<string, List<string>> SqlServerTables()
    {
        var tables = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var file in SchemaScripts.List(SchemaScripts.Folder(Root, DatabaseProvider.SqlServer)))
        {
            foreach (Match create in CreateTable().Matches(File.ReadAllText(file)))
            {
                var columns = create.Groups["body"].Value.Split('\n')
                    .Select(l => ColumnLine().Match(l))
                    .Where(m => m.Success)
                    .Select(m => m.Groups["name"].Value)
                    .ToList();
                tables[create.Groups["table"].Value] = columns;
            }
            // Later scripts add columns to tables an earlier one made.
            foreach (Match add in AddColumn().Matches(File.ReadAllText(file)))
                tables[add.Groups["table"].Value].Add(add.Groups["name"].Value);
        }
        Assert.NotEmpty(tables);
        return tables;
    }

    private static async Task<List<string>> Strings(SqliteConnection db, string sql)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        var list = new List<string>();
        while (await reader.ReadAsync()) list.Add(reader.GetString(0));
        return list;
    }

    private static async Task Exec(SqliteConnection db, string sql)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    [GeneratedRegex(@"CREATE TABLE \[dbo\]\.\[(?<table>\w+)\] \((?<body>.*?)\n    \);", RegexOptions.Singleline)]
    private static partial Regex CreateTable();

    [GeneratedRegex(@"^\s{8}\[(?<name>\w+)\] ")]
    private static partial Regex ColumnLine();

    [GeneratedRegex(@"ALTER TABLE \[dbo\]\.\[(?<table>\w+)\] ADD \[(?<name>\w+)\] ")]
    private static partial Regex AddColumn();
}
