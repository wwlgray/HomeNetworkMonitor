using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Service;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The `set-admin` command. It writes the admin row without asking anyone to open a SQLite client,
/// so what matters here is that it writes where the service reads, and that it never prints the
/// password.
/// </summary>
public class AdminSetupTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"hnm-admin-{Guid.NewGuid():N}");
    private readonly List<string> _dataDirectories = [];

    public void Dispose()
    {
        foreach (var directory in _dataDirectories.Distinct())
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) { /* scratch; the next run uses a new folder */ }
    }

    /// <summary>A fresh data directory, removed with the test.</summary>
    private string NewDataDirectory()
    {
        var directory = Path.Combine(_directory, $"data-{_dataDirectories.Count}");
        _dataDirectories.Add(directory);
        return directory;
    }

    private static string Password() => "correct horse battery staple";

    [Fact]
    public void The_database_path_follows_the_configured_directory()
    {
        Assert.Equal(Path.Combine("C:\\some\\where", "homenetworkmonitor.db"),
            AdminSetup.DatabasePath("C:\\some\\where"));
    }

    [Fact]
    public void HNM_DATA_DIR_moves_the_database()
    {
        var directory = NewDataDirectory();
        using var environment = new HnmDataDir(directory);
        Assert.Equal(Path.Combine(directory, "homenetworkmonitor.db"), AdminSetup.DatabasePath(null));
    }

    [Fact]
    public void A_configured_directory_wins_over_the_environment()
    {
        var directory = NewDataDirectory();
        using var environment = new HnmDataDir(directory);
        Assert.Equal(Path.Combine("C:\\elsewhere", "homenetworkmonitor.db"),
            AdminSetup.DatabasePath("C:\\elsewhere"));
    }

    /// <summary>Sets <c>HNM_DATA_DIR</c> for the length of one test and puts back what was there.</summary>
    private sealed class HnmDataDir : IDisposable
    {
        private readonly string? _previous = Environment.GetEnvironmentVariable("HNM_DATA_DIR");

        public HnmDataDir(string directory) => Environment.SetEnvironmentVariable("HNM_DATA_DIR", directory);

        public void Dispose() => Environment.SetEnvironmentVariable("HNM_DATA_DIR", _previous);
    }

    [Fact]
    public void Setting_the_admin_writes_a_row_the_service_can_read_back()
    {
        var path = Path.Combine(NewDataDirectory(), "homenetworkmonitor.db");

        Assert.Equal(0, AdminSetup.Run(path, Password(), Password()));

        // Reopened from scratch, the way the service opens it: one row, id 1, user "admin", and a
        // hash that verifies against the password that went in.
        using (var store = new Database.Store(path))
        {
            Assert.True(store.AdminIsSet);
            var (userName, hash) = store.GetAdmin()!.Value;
            Assert.Equal("admin", userName);
            Assert.StartsWith("pbkdf2-sha256$", hash);
            Assert.True(PasswordHash.Verify(Password(), hash));
            Assert.False(PasswordHash.Verify(Password() + "!", hash));
            Assert.Equal(1, store.Query("SELECT COUNT(*) FROM admin WHERE id=1;",
                r => { r.Read(); return r.GetInt32(0); }));
        }
    }

    [Fact]
    public void Running_it_twice_replaces_the_admin_rather_than_adding_a_second_row()
    {
        var path = Path.Combine(NewDataDirectory(), "homenetworkmonitor.db");
        Assert.Equal(0, AdminSetup.Run(path, Password(), Password()));
        Assert.Equal(0, AdminSetup.Run(path, "another-correct-horse", "another-correct-horse"));

        using var store = new Database.Store(path);
        var (userName, hash) = store.GetAdmin()!.Value;
        Assert.Equal("admin", userName);
        Assert.True(PasswordHash.Verify("another-correct-horse", hash));
        Assert.Equal(1, store.Query("SELECT COUNT(*) FROM admin;", r => { r.Read(); return r.GetInt32(0); }));
    }

    [Fact]
    public void A_short_password_is_refused_and_nothing_is_written()
    {
        var path = Path.Combine(NewDataDirectory(), "homenetworkmonitor.db");

        Assert.Equal(AdminSetup.Refused, AdminSetup.Run(path, "too-short", "too-short"));

        using var store = new Database.Store(path);
        Assert.False(store.AdminIsSet);
    }

    [Fact]
    public void Entries_that_do_not_match_are_refused_and_nothing_is_written()
    {
        var path = Path.Combine(NewDataDirectory(), "homenetworkmonitor.db");

        Assert.Equal(AdminSetup.Refused, AdminSetup.Run(path, Password(), Password() + "x"));

        using var store = new Database.Store(path);
        Assert.False(store.AdminIsSet);
    }

    [Fact]
    public void The_refusal_says_why_without_repeating_the_password()
    {
        var path = Path.Combine(NewDataDirectory(), "homenetworkmonitor.db");
        var original = Console.Error;
        var captured = new StringWriter();
        try
        {
            Console.SetError(captured);
            AdminSetup.Run(path, Password(), Password() + "x");
        }
        finally { Console.SetError(original); }

        var written = captured.ToString();
        Assert.Contains("match", written);
        Assert.DoesNotContain(Password(), written);
    }

    // ---------------------------------------------------------------- the dispatch itself
    //
    // The first cut of `set-admin` handed its handler the whole argument array, so the handler's
    // "no arguments accepted" guard tripped on the words `set-admin` and the command could never
    // run. These call the same dispatch the executable's switch calls, with the same slicing.

    [Fact]
    public void The_dispatch_runs_set_admin_with_no_arguments_after_the_command_name()
    {
        var directory = NewDataDirectory();
        using var environment = new HnmDataDir(directory);
        var path = Path.Combine(directory, "homenetworkmonitor.db");

        // Exactly what the executable passes: the command name is sliced off, the handler gets [].
        var exit = Dispatch("set-admin", ["set-admin"], Password());

        Assert.Equal(0, exit);
        using var store = new Database.Store(path);
        Assert.True(store.AdminIsSet);
        Assert.True(PasswordHash.Verify(Password(), store.GetAdmin()!.Value.PasswordHash));
    }

    [Fact]
    public void The_dispatch_refuses_an_argument_rather_than_reading_a_password_from_it()
    {
        var directory = NewDataDirectory();
        using var environment = new HnmDataDir(directory);
        var path = Path.Combine(directory, "homenetworkmonitor.db");
        var original = Console.Error;
        var captured = new StringWriter();
        int exit;
        try
        {
            Console.SetError(captured);
            exit = Dispatch("set-admin", ["set-admin", "a-password-on-the-command-line"], Password());
        }
        finally { Console.SetError(original); }

        Assert.Equal(CommandLine.UnexpectedArgument, exit);
        Assert.DoesNotContain("a-password-on-the-command-line", captured.ToString());
        using var store = new Database.Store(path);
        Assert.False(store.AdminIsSet);
    }

    [Fact]
    public void The_dispatch_still_answers_hash_password()
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var printed = new StringWriter();
        string hash;
        try
        {
            Console.SetOut(printed);
            Console.SetError(new StringWriter());
            var exit = Dispatch("hash-password", ["hash-password"], Password());
            Assert.Equal(0, exit);
            hash = printed.ToString().Trim();
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }

        Assert.StartsWith("pbkdf2-sha256$", hash);
        Assert.True(PasswordHash.Verify(Password(), hash));
        Assert.DoesNotContain(Password(), printed.ToString());
    }

    /// <summary>
    /// Calls <see cref="CommandLine.Dispatch"/> the way the executable's switch does, with the
    /// password fed on stdin - which is how the two prompts are answered when input is redirected.
    /// </summary>
    private static int Dispatch(string command, string[] arguments, string password)
    {
        var originalIn = Console.In;
        var originalError = Console.Error;
        try
        {
            Console.SetIn(new StringReader(password + "\n" + password + "\n"));
            Console.SetError(new StringWriter());
            return CommandLine.Dispatch(command, arguments[1..]);
        }
        finally
        {
            Console.SetIn(originalIn);
            Console.SetError(originalError);
        }
    }
}