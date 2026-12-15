using HomeNetworkMonitor.Web.Data;
using HomeNetworkMonitor.Web.Database;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web.Tests;

/// <summary>
/// A real SQLite database in memory, built from the site's own SQLite scripts - not EF's in-memory
/// provider. The in-memory provider runs LINQ in .NET, so a query SQL cannot translate passes there
/// and fails in production (that happened: DateTime.SpecifyKind in a Where); it also enforces no
/// keys, so a duplicate nonce never threw there. Here every query is translated and every key is
/// enforced, the way the live database does it.
/// </summary>
internal static class TestDb
{
    /// <summary>A fresh database. The connection stays open for the context's life (an in-memory
    /// SQLite database lives as long as its connection) and closes with it.</summary>
    public static HnmDbContext Create(string name)
    {
        _ = name; // each call is its own database; the name is for reading the test
        var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        connection.Open();
        SchemaScripts.ApplyAsync(connection, DatabaseProvider.Sqlite, SchemaScripts.Folder(AppContext.BaseDirectory, DatabaseProvider.Sqlite))
            .GetAwaiter().GetResult();
        var options = new DbContextOptionsBuilder<HnmDbContext>().UseSqlite(connection).Options;
        return new OwningContext(options, connection);
    }

    private sealed class OwningContext(DbContextOptions<HnmDbContext> options, SqliteConnection connection) : HnmDbContext(options)
    {
        public override void Dispose()
        {
            base.Dispose();
            connection.Dispose();
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
