using System.Text;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// The `set-admin` command: put the admin's password into the database the service actually uses.
///
/// It used to be two steps - print a hash with `hash-password`, then hand-edit the admin table -
/// which asked for a SQLite client the operator may not have installed. This does the write itself.
///
/// The password is asked for twice, with the echo off, and is never printed. Only the outcome is:
/// "Admin password set.", or what went wrong on stderr.
/// </summary>
public static class AdminSetup
{
    /// <summary>The user name the service signs in with. Fixed in phase 1; appsettings carries it.</summary>
    public const string AdminUserName = "admin";

    /// <summary>The exit code <see cref="Run"/> uses when it refused to write.</summary>
    public const int Refused = 1;

    /// <summary>
    /// Where the database lives, in the same order the service resolves it: the
    /// <c>HomeNetworkMonitor:DataDirectory</c> setting, then <c>HNM_DATA_DIR</c>, then the
    /// <c>data</c> folder next to the executable.
    /// </summary>
    public static string DatabasePath(string? configuredDirectory) =>
        Path.Combine(DataDirectory(configuredDirectory), "homenetworkmonitor.db");

    public static string DataDirectory(string? configuredDirectory) =>
        !string.IsNullOrWhiteSpace(configuredDirectory) ? configuredDirectory
        : Environment.GetEnvironmentVariable("HNM_DATA_DIR") is { Length: > 0 } fromEnvironment ? fromEnvironment
        : Path.Combine(AppContext.BaseDirectory, "data");

    /// <summary>
    /// Writes the admin row. Returns false, and explains on <paramref name="error"/>, when the two
    /// entries do not match or the password is too short. A null <paramref name="confirmation"/>
    /// simply does not match.
    /// </summary>
    public static bool Write(string databasePath, string password, string? confirmation, out string? error)
    {
        error = null;
        if (password.Length < PasswordHash.MinimumLength)
        {
            error = $"Use at least {PasswordHash.MinimumLength} characters.";
            return false;
        }
        if (confirmation is null || !string.Equals(password, confirmation, StringComparison.Ordinal))
        {
            error = "The two passwords didn't match. Nothing was written.";
            return false;
        }

        using var store = new Store(databasePath);
        store.SetAdmin(AdminUserName, PasswordHash.Hash(password));
        return true;
    }

    /// <summary>
    /// The whole command: check the entries, write the row, report. Returns the exit code; the
    /// reason for a refusal goes to stderr.
    /// </summary>
    public static int Run(string databasePath, string password, string? confirmation)
    {
        if (!Write(databasePath, password, confirmation, out var error))
        {
            Console.Error.WriteLine(error);
            return Refused;
        }
        Console.WriteLine("Admin password set.");
        return 0;
    }

    /// <summary>
    /// The command as the user sees it: prompt, write, print. Every prompt and every error goes to
    /// stderr, so the one line on stdout stays the whole success message.
    /// </summary>
    public static int RunInteractive(string? configuredDirectory)
    {
        var databasePath = DatabasePath(configuredDirectory);

        Console.Error.Write("Admin password: ");
        var password = ReadHiddenLine();
        Console.Error.Write("Again: ");
        var confirmation = ReadHiddenLine();

        return Run(databasePath, password, confirmation);
    }

    /// <summary>Reads a line with the echo off. A redirected stdin is read as an ordinary line.</summary>
    public static string ReadHiddenLine()
    {
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";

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