using HomeNetworkMonitor.Web.Data;
using HomeNetworkMonitor.Web.Database;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// The site's own configuration (section "Site", or Site__* in the environment). Nothing here is a
/// setting the admin changes in the dashboard - those are <see cref="SiteSettings"/>.
/// </summary>
public sealed class SiteOptions
{
    public const string SectionName = "Site";

    /// <summary>"Sqlite" (the default: no database server needed) or "SqlServer".</summary>
    public string DatabaseProvider { get; set; } = "Sqlite";

    /// <summary>Where the SQLite file and the sign-in keys live. Default: App_Data next to the executable.</summary>
    public string? DataDirectory { get; set; }

    /// <summary>The site's public address (https://example.com), for links in alert emails and as
    /// the passkey origin. Without it the request's own address is used for passkeys and emails
    /// carry no link.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>
    /// The one-time token the first-run setup page asks for. Set it as an environment secret
    /// (Site__SetupToken), open /setup, create the admin; from then on setup is locked whatever
    /// the token. Without one, setup is closed and the admin comes from the set-admin command.
    /// </summary>
    public string? SetupToken { get; set; }

    /// <summary>Send the HSTS header and redirect http to https. On by default outside
    /// Development; an intranet install on plain http turns it off.</summary>
    public bool RequireHttps { get; set; } = true;

    /// <summary>The public https port http is redirected to (default 443).</summary>
    public int HttpsPort { get; set; } = 443;

    /// <summary>
    /// SQL Server by parts, for a host that cannot store a value holding ';' or '=' (so it cannot
    /// hold a whole connection string): Site__Db__Server, __Database, __User, __Password. Used only
    /// when ConnectionStrings:Hnm is empty and the provider is SqlServer.
    /// </summary>
    public DbParts Db { get; set; } = new();

    public sealed class DbParts
    {
        public string? Server { get; set; }
        public string? Database { get; set; }
        public string? User { get; set; }
        public string? Password { get; set; }
    }

    public DatabaseProvider Provider =>
        string.Equals(DatabaseProvider, "SqlServer", StringComparison.OrdinalIgnoreCase) ? Database.DatabaseProvider.SqlServer : Database.DatabaseProvider.Sqlite;

    public string DataDirectoryOrDefault(string contentRoot) =>
        string.IsNullOrWhiteSpace(DataDirectory) ? Path.Combine(contentRoot, "App_Data") : DataDirectory;
}

/// <summary>
/// Picks the database from configuration and gets it ready. SQLite (the default) is a file in the
/// data directory, created and brought up to date from Database/Sqlite at start-up - nothing to
/// install. SQL Server takes the connection string ConnectionStrings:Hnm (ConnectionStrings__Hnm), or
/// failing that builds one from Site:Db:Server/Database/User/Password; its scripts are run by an administrator (or the db-init command); at start-up the site only
/// says whether they have been.
/// </summary>
public static class SiteDatabase
{
    public const string ConnectionName = "Hnm";
    public const string SqliteFileName = "homenetworkmonitor-site.db";

    /// <summary>The connection string for the configured provider. Never logged.</summary>
    public static string ConnectionString(IConfiguration configuration, SiteOptions site, string contentRoot)
    {
        var configured = configuration.GetConnectionString(ConnectionName);
        if (site.Provider == DatabaseProvider.SqlServer)
            return string.IsNullOrWhiteSpace(configured) ? FromParts(site.Db) : configured;
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        var directory = site.DataDirectoryOrDefault(contentRoot);
        Directory.CreateDirectory(directory);
        return new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, SqliteFileName),
            ForeignKeys = true,
        }.ToString();
    }

    /// <summary>
    /// The SQL Server connection string built from its parts. Encrypted, and the server's
    /// certificate is trusted as presented (shared hosts present one that does not match the name
    /// the site connects by). Says which parts are missing - by name, never by value.
    /// </summary>
    public static string FromParts(SiteOptions.DbParts db)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(db.Server)) missing.Add("Site:Db:Server");
        if (string.IsNullOrWhiteSpace(db.Database)) missing.Add("Site:Db:Database");
        if (string.IsNullOrWhiteSpace(db.User)) missing.Add("Site:Db:User");
        if (string.IsNullOrEmpty(db.Password)) missing.Add("Site:Db:Password");
        if (missing.Count > 0)
            throw new InvalidOperationException("Site:DatabaseProvider is SqlServer but ConnectionStrings:Hnm is not set, and the "
                + "parts to build it are missing: " + string.Join(", ", missing) + ".");
        return new Microsoft.Data.SqlClient.SqlConnectionStringBuilder
        {
            DataSource = db.Server!.Trim(),
            InitialCatalog = db.Database!.Trim(),
            UserID = db.User!.Trim(),
            Password = db.Password,
            Encrypt = Microsoft.Data.SqlClient.SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = true,
            ApplicationName = "HomeNetworkMonitor.Web",
        }.ConnectionString;
    }

    /// <summary>
    /// A warning when the site has fallen back to SQLite where that is almost certainly a mistake:
    /// it runs under IIS and has a public address, so it is a hosted site - and a hosted site that
    /// lost its database settings (on some hosts they belong to the app pool, and moving the site to
    /// another pool leaves them behind) carries on quietly with an empty SQLite file. Null otherwise.
    /// </summary>
    public static string? FallbackWarning(DatabaseProvider provider, string? publicUrl, bool underIis) =>
        provider == DatabaseProvider.Sqlite && underIis && !string.IsNullOrWhiteSpace(publicUrl)
            ? "The site is using SQLite (App_Data) although it runs under IIS with a public address set. If it should use SQL Server, "
              + "Site__DatabaseProvider and the connection settings are missing - on hosts where environment settings belong to the "
              + "application pool, check the pool the site runs in now."
            : null;

    /// <summary>True when the ASP.NET Core Module started this process (IIS, in- or out-of-process).</summary>
    public static bool UnderIis() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APP_POOL_ID"))
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_TOKEN"));

    public static void Configure(DbContextOptionsBuilder options, DatabaseProvider provider, string connectionString)
    {
        if (provider == DatabaseProvider.SqlServer)
            // Split queries everywhere: the dashboard loads a snapshot with five child collections,
            // and one joined query returns their product (tens of thousands of rows per poll for
            // a real network, hundreds of thousands at worst) instead of their sum.
            options.UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure(3).UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery));
        else
            options.UseSqlite(connectionString, sqlite => sqlite.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery));
    }

    /// <summary>
    /// At start-up: SQLite applies its scripts (each is idempotent); SQL Server is only checked, and
    /// a missing script is logged - the pages then say what to run.
    /// </summary>
    public static async Task PrepareAsync(IServiceProvider services, DatabaseProvider provider, string contentRoot, ILogger logger, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HnmDbContext>();
        var folder = SchemaScripts.Folder(contentRoot, provider);
        if (provider == DatabaseProvider.Sqlite)
        {
            var connection = db.Database.GetDbConnection();
            await connection.OpenAsync(ct);
            try
            {
                // WAL: the dashboard reads while pushes write, without either waiting on the other.
                await using (var wal = connection.CreateCommand())
                {
                    wal.CommandText = "PRAGMA journal_mode = WAL;";
                    await wal.ExecuteNonQueryAsync(ct);
                }
                await SchemaScripts.ApplyAsync(connection, provider, folder, line => logger.LogInformation("Database: {Line}", line), ct);
            }
            finally { await connection.CloseAsync(); }
            return;
        }

        try
        {
            var expected = SchemaScripts.List(folder).Select(f => Path.GetFileNameWithoutExtension(f)).ToList();
            var applied = await db.Database.SqlQueryRaw<string>("SELECT Script AS Value FROM dbo.SiteSchemaScript").ToListAsync(ct);
            var missing = expected.Except(applied, StringComparer.OrdinalIgnoreCase).ToList();
            if (missing.Count > 0)
                logger.LogWarning("Database: scripts not applied yet: {Missing}. Run them from Database/SqlServer, or the db-init command.", string.Join(", ", missing));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // This check only exists to warn. It must never stop the site: on one host the app
            // pool's account could not list Database/SqlServer, and the uncaught error killed every
            // start (502.5).
            logger.LogWarning("Database: could not check the applied scripts ({Type}: {Message}). If the site cannot read its tables, run the scripts in Database/SqlServer, or the db-init command.",
                ex.GetType().Name, ex.Message);
        }
    }
}
