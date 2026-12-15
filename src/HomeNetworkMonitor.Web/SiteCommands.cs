using System.Text;
using HomeNetworkMonitor.Web.Data;
using HomeNetworkMonitor.Web.Database;
using HomeNetworkMonitor.Web.Services;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web;

/// <summary>
/// The commands the site answers before it starts listening, for self-hosters:
///
///   HomeNetworkMonitor.Web set-admin   asks for a user name and a password (twice, echo off) and
///                                      sets the admin - creating it, or replacing the password
///                                      and signing out every session.
///   HomeNetworkMonitor.Web db-init     applies the schema scripts for the configured database.
///
/// Both use the same configuration the site does (appsettings, the environment), so they cannot
/// write to a database the site never reads. Neither prints a password or the connection string.
/// </summary>
public static class SiteCommands
{
    public const int Refused = 1;
    public const int UnexpectedArgument = 2;

    public static async Task<int> SetAdminAsync(DatabaseProvider provider, string connectionString, string contentRoot, string[] arguments,
        TextReader? input = null, TextWriter? output = null, TextWriter? error = null)
    {
        output ??= Console.Out;
        error ??= Console.Error;
        // A password on the command line lands in the shell history and the process list.
        if (arguments.Length > 0)
        {
            error.WriteLine("set-admin takes no arguments - the user name and password are asked for, never passed on the command line.");
            return UnexpectedArgument;
        }
        // A fresh SQLite file gets its tables first; SQL Server's scripts are run by whoever owns
        // the database (db-init), not as a side effect of setting a password.
        if (provider == DatabaseProvider.Sqlite)
            await DbInitAsync(provider, connectionString, contentRoot, [], quiet: true, output: output, error: error);

        error.Write("User name: ");
        var userName = ReadLine(input, hidden: false);
        error.Write("Password: ");
        var password = ReadLine(input, hidden: true);
        error.Write("Again: ");
        var confirmation = ReadLine(input, hidden: true);
        if (AdminAccounts.Problem(userName, password, confirmation) is { } problem)
        {
            error.WriteLine(problem + " Nothing was written.");
            return Refused;
        }

        await using var db = Context(provider, connectionString);
        await new AdminAccounts(db, TimeProvider.System).SetAsync(userName, password);
        output.WriteLine("Admin set. Any signed-in session has been signed out.");
        return 0;
    }

    public static async Task<int> DbInitAsync(DatabaseProvider provider, string connectionString, string contentRoot, string[] arguments,
        bool quiet = false, TextWriter? output = null, TextWriter? error = null)
    {
        output ??= Console.Out;
        error ??= Console.Error;
        if (arguments.Length > 0)
        {
            error.WriteLine("db-init takes no arguments; it uses the site's own configuration.");
            return UnexpectedArgument;
        }
        await using System.Data.Common.DbConnection connection = provider == DatabaseProvider.SqlServer
            ? new SqlConnection(connectionString)
            : new SqliteConnection(connectionString);
        await connection.OpenAsync();
        var applied = await SchemaScripts.ApplyAsync(connection, provider, SchemaScripts.Folder(contentRoot, provider),
            quiet ? null : line => output.WriteLine(line));
        if (!quiet) output.WriteLine($"Database ready ({provider}, {applied.Count} script(s)).");
        return 0;
    }

    private static HnmDbContext Context(DatabaseProvider provider, string connectionString)
    {
        var options = new DbContextOptionsBuilder<HnmDbContext>();
        SiteDatabase.Configure(options, provider, connectionString);
        return new HnmDbContext(options.Options);
    }

    /// <summary>A line from the console, with the echo off for a password. Redirected input (or a
    /// reader a test passes) is read as an ordinary line.</summary>
    private static string ReadLine(TextReader? input, bool hidden)
    {
        if (input is not null) return input.ReadLine() ?? "";
        if (!hidden || Console.IsInputRedirected) return Console.ReadLine() ?? "";
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace) { if (text.Length > 0) text.Length--; }
            else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
        }
        Console.Error.WriteLine();
        return text.ToString();
    }
}
