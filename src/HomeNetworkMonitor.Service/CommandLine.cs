using HomeNetworkMonitor.Core;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// The subcommands the executable answers before it starts listening: `set-admin` and
/// `hash-password`.
///
/// They live here rather than in top-level statements so a test can call the same dispatch the
/// switch calls. That is the point: the first cut of `set-admin` passed the whole argument array to
/// its handler, so the handler's "no arguments accepted" guard tripped on the words `set-admin`
/// themselves and the command could never run. Nothing caught it, because nothing exercised the
/// dispatch. This does.
/// </summary>
public static class CommandLine
{
    /// <summary>An argument was passed where none is accepted: exit code 2, nothing written.</summary>
    public const int UnexpectedArgument = 2;

    /// <summary>
    /// Runs one subcommand. <paramref name="arguments"/> are the words *after* the command name -
    /// the caller slices them off, so a handler that sees none really was given none.
    /// </summary>
    public static int Dispatch(string command, string[] arguments) => command switch
    {
        "set-admin" => SetAdmin(arguments),
        "hash-password" => HashPassword(arguments),
        _ => throw new ArgumentException($"Unknown command '{command}'.", nameof(command)),
    };

    /// <summary>
    /// `set-admin`: asks for the password twice and writes it to the admin row. The database is
    /// resolved the same way the service resolves it, so this cannot write to a file the service
    /// never reads.
    /// </summary>
    static int SetAdmin(string[] arguments)
    {
        // No argument is accepted on purpose: a password on the command line lands in the shell
        // history and in the process list. It is always asked for, with the echo off.
        if (arguments.Length > 0)
        {
            Console.Error.WriteLine("set-admin takes no arguments - the password is asked for, " +
                                    "never passed on the command line.");
            return UnexpectedArgument;
        }
        return AdminSetup.RunInteractive(null);
    }

    /// <summary>`hash-password`: reads a password and prints the stored form. Never prints the password.</summary>
    static int HashPassword(string[] arguments)
    {
        if (arguments.Length > 0)
        {
            // Reading from an argument puts the password in the shell history and the process list.
            Console.Error.WriteLine("Pass the password on stdin, not as an argument: " +
                                    "it would be visible in the shell history and to other processes.");
            return UnexpectedArgument;
        }
        Console.Error.Write("Admin password: ");
        var password = AdminSetup.ReadHiddenLine();
        if (password.Length < PasswordHash.MinimumLength)
        {
            Console.Error.WriteLine($"Use at least {PasswordHash.MinimumLength} characters.");
            return AdminSetup.Refused;
        }
        Console.Error.WriteLine($"Store this in the admin table (minimum {PasswordHash.MinimumIterations} PBKDF2 iterations):");
        Console.WriteLine(PasswordHash.Hash(password));
        return 0;
    }
}