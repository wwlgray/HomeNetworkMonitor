using HomeNetworkMonitor.Web.Services;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace HomeNetworkMonitor.Web.Tests;

/// <summary>
/// SQL Server's connection string: whole from ConnectionStrings:Hnm, or built from Site:Db parts
/// for a host that cannot store a value holding ';' or '='.
/// </summary>
public sealed class ConnectionStringTests
{
    private static string Build(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var site = configuration.GetSection(SiteOptions.SectionName).Get<SiteOptions>() ?? new SiteOptions();
        return SiteDatabase.ConnectionString(configuration, site, AppContext.BaseDirectory);
    }

    private static Dictionary<string, string?> Parts(string password = "p@ss;word=1") => new()
    {
        ["Site:DatabaseProvider"] = "SqlServer",
        ["Site:Db:Server"] = "sql.example.com",
        ["Site:Db:Database"] = "hnm_db",
        ["Site:Db:User"] = "hnm_user",
        ["Site:Db:Password"] = password,
    };

    [Fact]
    public void The_parts_make_an_encrypted_connection_that_trusts_the_hosts_certificate()
    {
        var built = new SqlConnectionStringBuilder(Build(Parts()));
        Assert.Equal("sql.example.com", built.DataSource);
        Assert.Equal("hnm_db", built.InitialCatalog);
        Assert.Equal("hnm_user", built.UserID);
        Assert.Equal("p@ss;word=1", built.Password); // ';' and '=' survive: the builder quotes them
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, built.Encrypt);
        Assert.True(built.TrustServerCertificate);
        Assert.False(built.IntegratedSecurity);
    }

    [Fact]
    public void A_whole_connection_string_wins_over_the_parts()
    {
        var values = Parts();
        values["ConnectionStrings:Hnm"] = "Server=other;Database=x;Integrated Security=true";
        Assert.Equal("Server=other;Database=x;Integrated Security=true", Build(values));
    }

    [Fact]
    public void Missing_parts_are_named_and_no_value_is_shown()
    {
        var values = Parts(password: "secret-value-123");
        values.Remove("Site:Db:Database");
        values["Site:Db:User"] = " ";
        var ex = Assert.Throws<InvalidOperationException>(() => Build(values));
        Assert.Contains("Site:Db:Database", ex.Message);
        Assert.Contains("Site:Db:User", ex.Message);
        Assert.DoesNotContain("Site:Db:Password", ex.Message);
        Assert.DoesNotContain("secret-value-123", ex.Message);
        Assert.DoesNotContain("sql.example.com", ex.Message);
    }

    [Fact]
    public void Sqlite_ignores_the_sql_server_parts()
    {
        var values = Parts();
        values["Site:DatabaseProvider"] = "Sqlite";
        values["Site:DataDirectory"] = Path.Combine(Path.GetTempPath(), "hnm-cs-test-" + Guid.NewGuid().ToString("N"));
        Assert.Contains("homenetworkmonitor-site.db", Build(values));
    }

    [Theory]
    [InlineData(HomeNetworkMonitor.Web.Database.DatabaseProvider.Sqlite, "Data Source=:memory:")]
    [InlineData(HomeNetworkMonitor.Web.Database.DatabaseProvider.SqlServer, "Server=x;Database=y;Integrated Security=true")]
    public void Both_providers_split_queries_so_a_snapshot_is_never_a_cartesian_product(HomeNetworkMonitor.Web.Database.DatabaseProvider provider, string connection)
    {
        var options = new DbContextOptionsBuilder<HomeNetworkMonitor.Web.Data.HnmDbContext>();
        SiteDatabase.Configure(options, provider, connection);
        var relational = options.Options.Extensions.OfType<RelationalOptionsExtension>().Single();
        Assert.Equal(QuerySplittingBehavior.SplitQuery, relational.QuerySplittingBehavior);
    }
}
