using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web.Data;

/// <summary>
/// The site's database: the tables home's pushes land in, plus the site's own (the admin, the
/// admin's passkeys and the settings). The schema is the plain SQL scripts under Database/ - this
/// model maps onto them and never creates or migrates anything. One model serves SQL Server and
/// SQLite: the column types below are SQL Server's, which SQLite reads by affinity, and on SQLite
/// the dbo schema is dropped (SQLite has none).
/// </summary>
public class HnmDbContext(DbContextOptions<HnmDbContext> options) : DbContext(options)
{
    public DbSet<NetworkPushKey> NetworkPushKeys => Set<NetworkPushKey>();
    public DbSet<NetworkPushNonce> NetworkPushNonces => Set<NetworkPushNonce>();
    public DbSet<NetworkSnapshot> NetworkSnapshots => Set<NetworkSnapshot>();
    public DbSet<NetworkRollup> NetworkRollups => Set<NetworkRollup>();
    public DbSet<NetworkEvent> NetworkEvents => Set<NetworkEvent>();
    public DbSet<NetworkHistoryRequest> NetworkHistoryRequests => Set<NetworkHistoryRequest>();
    public DbSet<NetworkDeviceAddresses> NetworkDeviceAddresses => Set<NetworkDeviceAddresses>();
    public DbSet<NetworkLinkSample> NetworkLinkSamples => Set<NetworkLinkSample>();
    public DbSet<NetworkAlert> NetworkAlerts => Set<NetworkAlert>();
    public DbSet<SiteAdmin> SiteAdmins => Set<SiteAdmin>();
    public DbSet<SiteAdminPasskey> SiteAdminPasskeys => Set<SiteAdminPasskey>();
    public DbSet<SiteSetting> SiteSettings => Set<SiteSetting>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // ---------------------------------------------------------------- the site's own tables
        modelBuilder.Entity<SiteAdmin>(entity =>
        {
            entity.ToTable("SiteAdmin", "dbo");
            entity.HasKey(e => e.AdminID_PK);
            entity.Property(e => e.AdminID_PK).HasColumnName("AdminID_PK").HasColumnType("int").ValueGeneratedOnAdd();
            entity.Property(e => e.UserName).HasColumnType("nvarchar(100)").HasMaxLength(100).IsRequired();
            entity.Property(e => e.PasswordHash).HasColumnType("varchar(200)").HasMaxLength(200).IsUnicode(false).IsRequired();
            entity.Property(e => e.SecurityStamp).HasColumnType("varchar(64)").HasMaxLength(64).IsUnicode(false).IsRequired();
            entity.Property(e => e.FailedLogins).HasColumnType("int");
            entity.Property(e => e.Lockout_Date).HasColumnType("datetime");
            entity.Property(e => e.Created_Date).HasColumnType("datetime");
            entity.Property(e => e.PasswordChanged_Date).HasColumnType("datetime");
            entity.Property(e => e.LastLogin_Date).HasColumnType("datetime");
            entity.HasIndex(e => e.UserName).IsUnique().HasDatabaseName("UQ_SiteAdmin_UserName");
            entity.HasMany(e => e.Passkeys).WithOne().HasForeignKey(p => p.AdminID).HasConstraintName("FK_SiteAdminPasskey_Admin").OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SiteAdminPasskey>(entity =>
        {
            entity.ToTable("SiteAdminPasskey", "dbo");
            entity.HasKey(e => e.PasskeyID_PK);
            entity.Property(e => e.PasskeyID_PK).HasColumnName("PasskeyID_PK").HasColumnType("int").ValueGeneratedOnAdd();
            entity.Property(e => e.AdminID).HasColumnType("int");
            entity.Property(e => e.CredentialHash).HasColumnType("varchar(64)").HasMaxLength(64).IsUnicode(false).IsRequired();
            entity.Property(e => e.CredentialId).HasColumnType("varbinary(1024)").HasMaxLength(1024).IsRequired();
            entity.Property(e => e.PublicKey).HasColumnType("varbinary(max)").IsRequired();
            entity.Property(e => e.UserHandle).HasColumnType("varbinary(128)").HasMaxLength(128).IsRequired();
            entity.Property(e => e.SignCount).HasColumnType("bigint");
            entity.Property(e => e.Name).HasColumnType("nvarchar(80)").HasMaxLength(80).IsRequired();
            entity.Property(e => e.Created_Date).HasColumnType("datetime");
            entity.Property(e => e.LastUsed_Date).HasColumnType("datetime");
            entity.HasIndex(e => e.CredentialHash).IsUnique().HasDatabaseName("UQ_SiteAdminPasskey_CredentialHash");
        });

        modelBuilder.Entity<SiteSetting>(entity =>
        {
            entity.ToTable("SiteSetting", "dbo");
            entity.HasKey(e => e.Name);
            entity.Property(e => e.Name).HasColumnType("varchar(100)").HasMaxLength(100).IsUnicode(false);
            entity.Property(e => e.Value).HasColumnType("nvarchar(max)");
            entity.Property(e => e.Mod_Date).HasColumnType("datetime");
        });

        // ---------------------------------------------------------------- Home Network Monitor
        // The tables home's pushes land in (Database/*/002_CreateNetworkTables.sql). Everything here is written by the
        // push endpoint and read by the /network page; the site never calls home.
        modelBuilder.Entity<NetworkPushKey>(entity =>
        {
            entity.ToTable("NetworkPushKey", "dbo");
            entity.HasKey(e => e.Name);
            entity.Property(e => e.Name).HasColumnName("Name").HasColumnType("varchar(32)").HasMaxLength(32).IsUnicode(false).IsRequired();
            entity.Property(e => e.PublicKeyPem).HasColumnName("PublicKeyPem").HasColumnType("varchar(2000)").HasMaxLength(2000).IsUnicode(false).IsRequired();
            entity.Property(e => e.Mod_Date).HasColumnName("Mod_Date").HasColumnType("datetime").IsRequired();
            entity.Property(e => e.Mod_User).HasColumnName("Mod_User").HasColumnType("varchar(256)").HasMaxLength(256).IsUnicode(false).IsRequired();
        });

        modelBuilder.Entity<NetworkPushNonce>(entity =>
        {
            entity.ToTable("NetworkPushNonce", "dbo");
            entity.HasKey(e => e.Nonce);
            entity.Property(e => e.Nonce).HasColumnName("Nonce").HasColumnType("varchar(64)").HasMaxLength(64).IsUnicode(false).IsRequired();
            entity.Property(e => e.Seen_Date).HasColumnName("Seen_Date").HasColumnType("datetime").IsRequired();
            entity.HasIndex(e => e.Seen_Date).HasDatabaseName("IX_NetworkPushNonce_Seen");
        });

        modelBuilder.Entity<NetworkSnapshot>(entity =>
        {
            entity.ToTable("NetworkSnapshot", "dbo");
            entity.HasKey(e => e.SnapshotID_PK);
            entity.Property(e => e.SnapshotID_PK).HasColumnName("SnapshotID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.Taken_Date).HasColumnName("Taken_Date").HasColumnType("datetime").IsRequired();
            entity.Property(e => e.WindowSeconds).HasColumnName("WindowSeconds").HasColumnType("int").IsRequired();
            entity.Property(e => e.Router).HasColumnName("Router").HasColumnType("varchar(20)").HasMaxLength(20).IsUnicode(false).IsRequired();
            entity.Property(e => e.RouterOk).HasColumnName("RouterOk").HasColumnType("bit").IsRequired();
            entity.Property(e => e.RouterError).HasColumnName("RouterError").HasColumnType("nvarchar(400)").HasMaxLength(400);
            entity.Property(e => e.WanDownKbps).HasColumnName("WanDownKbps").HasColumnType("float").IsRequired();
            entity.Property(e => e.WanUpKbps).HasColumnName("WanUpKbps").HasColumnType("float").IsRequired();
            entity.Property(e => e.LiveUpBps).HasColumnName("LiveUpBps").HasColumnType("float").IsRequired();
            entity.Property(e => e.LiveDownBps).HasColumnName("LiveDownBps").HasColumnType("float").IsRequired();
            entity.Property(e => e.UpBytes).HasColumnName("UpBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DownBytes).HasColumnName("DownBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Flows).HasColumnName("Flows").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DeviceCount).HasColumnName("Devices").HasColumnType("int").IsRequired();
            entity.Property(e => e.RemoteCount).HasColumnName("Remotes").HasColumnType("int").IsRequired();
            entity.Property(e => e.BlockedCount).HasColumnName("Blocked").HasColumnType("int").IsRequired();
            entity.HasIndex(e => e.Taken_Date).IsDescending().HasDatabaseName("IX_NetworkSnapshot_Taken");
            entity.HasMany(e => e.Wan).WithOne().HasForeignKey(e => e.SnapshotID).HasConstraintName("FK_NetworkSnapshotWan_Snapshot").OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(e => e.DeviceRows).WithOne().HasForeignKey(e => e.SnapshotID).HasConstraintName("FK_NetworkSnapshotDevice_Snapshot").OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(e => e.Orgs).WithOne().HasForeignKey(e => e.SnapshotID).HasConstraintName("FK_NetworkSnapshotOrg_Snapshot").OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(e => e.Points).WithOne().HasForeignKey(e => e.SnapshotID).HasConstraintName("FK_NetworkSnapshotPoint_Snapshot").OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(e => e.Timeline).WithOne().HasForeignKey(e => e.SnapshotID).HasConstraintName("FK_NetworkSnapshotBucket_Snapshot").OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(e => e.Services).WithOne().HasForeignKey(e => e.SnapshotID).HasConstraintName("FK_NetworkSnapshotService_Snapshot").OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(e => e.Remotes).WithOne().HasForeignKey(e => e.SnapshotID).HasConstraintName("FK_NetworkSnapshotRemote_Snapshot").OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NetworkSnapshotWan>(entity =>
        {
            entity.ToTable("NetworkSnapshotWan", "dbo");
            entity.HasKey(e => e.NetworkSnapshotWanID_PK);
            entity.Property(e => e.NetworkSnapshotWanID_PK).HasColumnName("NetworkSnapshotWanID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.SnapshotID).HasColumnName("SnapshotID").HasColumnType("int").IsRequired();
            entity.Property(e => e.WanId).HasColumnName("WanId").HasColumnType("int").IsRequired();
            entity.Property(e => e.Name).HasColumnName("Name").HasColumnType("nvarchar(100)").HasMaxLength(100);
            entity.Property(e => e.Status).HasColumnName("Status").HasColumnType("varchar(40)").HasMaxLength(40).IsUnicode(false);
            entity.Property(e => e.Led).HasColumnName("Led").HasColumnType("varchar(20)").HasMaxLength(20).IsUnicode(false);
            entity.Property(e => e.Ip).HasColumnName("Ip").HasColumnType("varchar(45)").HasMaxLength(45).IsUnicode(false);
            entity.Property(e => e.DownKbps).HasColumnName("DownKbps").HasColumnType("float").IsRequired();
            entity.Property(e => e.UpKbps).HasColumnName("UpKbps").HasColumnType("float").IsRequired();
            entity.Property(e => e.Type).HasColumnName("Type").HasColumnType("varchar(40)").HasMaxLength(40).IsUnicode(false);
            entity.Property(e => e.Uptime).HasColumnName("Uptime").HasColumnType("bigint");
        });

        modelBuilder.Entity<NetworkSnapshotDevice>(entity =>
        {
            entity.ToTable("NetworkSnapshotDevice", "dbo");
            entity.HasKey(e => e.NetworkSnapshotDeviceID_PK);
            entity.Property(e => e.NetworkSnapshotDeviceID_PK).HasColumnName("NetworkSnapshotDeviceID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.SnapshotID).HasColumnName("SnapshotID").HasColumnType("int").IsRequired();
            entity.Property(e => e.DeviceKey).HasColumnName("DeviceKey").HasColumnType("char(16)").HasMaxLength(16).IsFixedLength().IsUnicode(false);
            entity.Property(e => e.Name).HasColumnName("Name").HasColumnType("nvarchar(200)").HasMaxLength(200);
            entity.Property(e => e.UpBytes).HasColumnName("UpBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DownBytes).HasColumnName("DownBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Flows).HasColumnName("Flows").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Remotes).HasColumnName("Remotes").HasColumnType("int").IsRequired();
            entity.Property(e => e.Online).HasColumnName("Online").HasColumnType("bit");
            entity.Property(e => e.Vendor).HasColumnName("Vendor").HasColumnType("nvarchar(200)").HasMaxLength(200);
            entity.Property(e => e.Tags).HasColumnName("Tags").HasColumnType("nvarchar(400)").HasMaxLength(400);
            entity.Property(e => e.RateBps).HasColumnName("RateBps").HasColumnType("float");
            entity.Property(e => e.ConnType).HasColumnName("ConnType").HasColumnType("varchar(20)").HasMaxLength(20).IsUnicode(false);
            entity.Property(e => e.FirstSeenUnix).HasColumnName("FirstSeenUnix").HasColumnType("bigint");
        });

        modelBuilder.Entity<NetworkSnapshotOrg>(entity =>
        {
            entity.ToTable("NetworkSnapshotOrg", "dbo");
            entity.HasKey(e => e.NetworkSnapshotOrgID_PK);
            entity.Property(e => e.NetworkSnapshotOrgID_PK).HasColumnName("NetworkSnapshotOrgID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.SnapshotID).HasColumnName("SnapshotID").HasColumnType("int").IsRequired();
            entity.Property(e => e.Org).HasColumnName("Org").HasColumnType("nvarchar(200)").HasMaxLength(200).IsRequired();
            entity.Property(e => e.Country).HasColumnName("Country").HasColumnType("varchar(2)").HasMaxLength(2).IsUnicode(false);
            entity.Property(e => e.Asn).HasColumnName("Asn").HasColumnType("bigint");
            entity.Property(e => e.CountryName).HasColumnName("CountryName").HasColumnType("nvarchar(100)").HasMaxLength(100);
            entity.Property(e => e.UpBytes).HasColumnName("UpBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DownBytes).HasColumnName("DownBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Flows).HasColumnName("Flows").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Remotes).HasColumnName("Remotes").HasColumnType("int").IsRequired();
        });

        modelBuilder.Entity<NetworkSnapshotPoint>(entity =>
        {
            entity.ToTable("NetworkSnapshotPoint", "dbo");
            entity.HasKey(e => e.NetworkSnapshotPointID_PK);
            entity.Property(e => e.NetworkSnapshotPointID_PK).HasColumnName("NetworkSnapshotPointID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.SnapshotID).HasColumnName("SnapshotID").HasColumnType("int").IsRequired();
            entity.Property(e => e.Lat).HasColumnName("Lat").HasColumnType("float").IsRequired();
            entity.Property(e => e.Lon).HasColumnName("Lon").HasColumnType("float").IsRequired();
            entity.Property(e => e.Country).HasColumnName("Country").HasColumnType("varchar(2)").HasMaxLength(2).IsUnicode(false);
            entity.Property(e => e.City).HasColumnName("City").HasColumnType("nvarchar(100)").HasMaxLength(100);
            entity.Property(e => e.CountryName).HasColumnName("CountryName").HasColumnType("nvarchar(100)").HasMaxLength(100);
            entity.Property(e => e.Org).HasColumnName("Org").HasColumnType("nvarchar(200)").HasMaxLength(200);
            entity.Property(e => e.UpBytes).HasColumnName("UpBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DownBytes).HasColumnName("DownBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Remotes).HasColumnName("Remotes").HasColumnType("int").IsRequired();
        });

        modelBuilder.Entity<NetworkSnapshotBucket>(entity =>
        {
            entity.ToTable("NetworkSnapshotBucket", "dbo");
            entity.HasKey(e => e.NetworkSnapshotBucketID_PK);
            entity.Property(e => e.NetworkSnapshotBucketID_PK).HasColumnName("NetworkSnapshotBucketID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.SnapshotID).HasColumnName("SnapshotID").HasColumnType("int").IsRequired();
            entity.Property(e => e.T).HasColumnName("T").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.UpBytes).HasColumnName("UpBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DownBytes).HasColumnName("DownBytes").HasColumnType("bigint").IsRequired();
            entity.HasIndex(e => new { e.SnapshotID, e.T }).HasDatabaseName("IX_NetworkSnapshotBucket_Snapshot");
        });

        modelBuilder.Entity<NetworkRollup>(entity =>
        {
            entity.ToTable("NetworkRollup", "dbo");
            entity.HasKey(e => e.RollupID_PK);
            entity.Property(e => e.RollupID_PK).HasColumnName("RollupID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.WindowStart_Date).HasColumnName("WindowStart_Date").HasColumnType("datetime").IsRequired();
            entity.Property(e => e.WindowSeconds).HasColumnName("WindowSeconds").HasColumnType("int").IsRequired();
            entity.Property(e => e.Source).HasColumnName("Source").HasColumnType("varchar(20)").HasMaxLength(20).IsUnicode(false).IsRequired();
            entity.Property(e => e.UpBytes).HasColumnName("UpBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DownBytes).HasColumnName("DownBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Flows).HasColumnName("Flows").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DeviceCount).HasColumnName("Devices").HasColumnType("int").IsRequired();
            entity.Property(e => e.RemoteCount).HasColumnName("Remotes").HasColumnType("int").IsRequired();
            entity.Property(e => e.BlockedCount).HasColumnName("Blocked").HasColumnType("int").IsRequired();
            entity.Property(e => e.HistoryRequestID).HasColumnName("HistoryRequestID").HasColumnType("int");
            entity.Property(e => e.Cre_Date).HasColumnName("Cre_Date").HasColumnType("datetime").IsRequired();
            entity.HasIndex(e => new { e.WindowStart_Date, e.Source }).IsUnique().HasDatabaseName("UQ_NetworkRollup_Window");
            entity.HasIndex(e => e.WindowStart_Date).IsDescending().HasDatabaseName("IX_NetworkRollup_WindowStart");
            entity.HasMany(e => e.DeviceRows).WithOne().HasForeignKey(e => e.RollupID).HasConstraintName("FK_NetworkRollupDevice_Rollup").OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(e => e.Orgs).WithOne().HasForeignKey(e => e.RollupID).HasConstraintName("FK_NetworkRollupOrg_Rollup").OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(e => e.Points).WithOne().HasForeignKey(e => e.RollupID).HasConstraintName("FK_NetworkRollupPoint_Rollup").OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(e => e.Services).WithOne().HasForeignKey(e => e.RollupID).HasConstraintName("FK_NetworkRollupService_Rollup").OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(e => e.Remotes).WithOne().HasForeignKey(e => e.RollupID).HasConstraintName("FK_NetworkRollupRemote_Rollup").OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NetworkRollupDevice>(entity =>
        {
            entity.ToTable("NetworkRollupDevice", "dbo");
            entity.HasKey(e => e.NetworkRollupDeviceID_PK);
            entity.Property(e => e.NetworkRollupDeviceID_PK).HasColumnName("NetworkRollupDeviceID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.RollupID).HasColumnName("RollupID").HasColumnType("int").IsRequired();
            entity.Property(e => e.DeviceKey).HasColumnName("DeviceKey").HasColumnType("char(16)").HasMaxLength(16).IsFixedLength().IsUnicode(false);
            entity.Property(e => e.Name).HasColumnName("Name").HasColumnType("nvarchar(200)").HasMaxLength(200);
            entity.Property(e => e.UpBytes).HasColumnName("UpBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DownBytes).HasColumnName("DownBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Flows).HasColumnName("Flows").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Remotes).HasColumnName("Remotes").HasColumnType("int").IsRequired();
        });

        modelBuilder.Entity<NetworkRollupOrg>(entity =>
        {
            entity.ToTable("NetworkRollupOrg", "dbo");
            entity.HasKey(e => e.NetworkRollupOrgID_PK);
            entity.Property(e => e.NetworkRollupOrgID_PK).HasColumnName("NetworkRollupOrgID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.RollupID).HasColumnName("RollupID").HasColumnType("int").IsRequired();
            entity.Property(e => e.Org).HasColumnName("Org").HasColumnType("nvarchar(200)").HasMaxLength(200).IsRequired();
            entity.Property(e => e.Country).HasColumnName("Country").HasColumnType("varchar(2)").HasMaxLength(2).IsUnicode(false);
            entity.Property(e => e.Asn).HasColumnName("Asn").HasColumnType("bigint");
            entity.Property(e => e.CountryName).HasColumnName("CountryName").HasColumnType("nvarchar(100)").HasMaxLength(100);
            entity.Property(e => e.UpBytes).HasColumnName("UpBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DownBytes).HasColumnName("DownBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Flows).HasColumnName("Flows").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Remotes).HasColumnName("Remotes").HasColumnType("int").IsRequired();
        });

        modelBuilder.Entity<NetworkSnapshotService>(entity =>
        {
            entity.ToTable("NetworkSnapshotService", "dbo");
            entity.HasKey(e => e.NetworkSnapshotServiceID_PK);
            entity.Property(e => e.NetworkSnapshotServiceID_PK).HasColumnName("NetworkSnapshotServiceID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.SnapshotID).HasColumnName("SnapshotID").HasColumnType("int").IsRequired();
            entity.Property(e => e.Proto).HasColumnName("Proto").HasColumnType("int").IsRequired();
            entity.Property(e => e.Rport).HasColumnName("Rport").HasColumnType("int").IsRequired();
            entity.Property(e => e.Service).HasColumnName("Service").HasColumnType("nvarchar(60)").HasMaxLength(60);
            entity.Property(e => e.ProtoName).HasColumnName("ProtoName").HasColumnType("varchar(20)").HasMaxLength(20).IsUnicode(false);
            entity.Property(e => e.UpBytes).HasColumnName("UpBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DownBytes).HasColumnName("DownBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Flows).HasColumnName("Flows").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Devices).HasColumnName("Devices").HasColumnType("int").IsRequired();
        });

        modelBuilder.Entity<NetworkRollupService>(entity =>
        {
            entity.ToTable("NetworkRollupService", "dbo");
            entity.HasKey(e => e.NetworkRollupServiceID_PK);
            entity.Property(e => e.NetworkRollupServiceID_PK).HasColumnName("NetworkRollupServiceID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.RollupID).HasColumnName("RollupID").HasColumnType("int").IsRequired();
            entity.Property(e => e.Proto).HasColumnName("Proto").HasColumnType("int").IsRequired();
            entity.Property(e => e.Rport).HasColumnName("Rport").HasColumnType("int").IsRequired();
            entity.Property(e => e.Service).HasColumnName("Service").HasColumnType("nvarchar(60)").HasMaxLength(60);
            entity.Property(e => e.ProtoName).HasColumnName("ProtoName").HasColumnType("varchar(20)").HasMaxLength(20).IsUnicode(false);
            entity.Property(e => e.UpBytes).HasColumnName("UpBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DownBytes).HasColumnName("DownBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Flows).HasColumnName("Flows").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Devices).HasColumnName("Devices").HasColumnType("int").IsRequired();
        });

        modelBuilder.Entity<NetworkSnapshotRemote>(entity =>
        {
            entity.ToTable("NetworkSnapshotRemote", "dbo");
            entity.HasKey(e => e.NetworkSnapshotRemoteID_PK);
            entity.Property(e => e.NetworkSnapshotRemoteID_PK).HasColumnName("NetworkSnapshotRemoteID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.SnapshotID).HasColumnName("SnapshotID").HasColumnType("int").IsRequired();
            entity.Property(e => e.RemoteKey).HasColumnName("RemoteKey").HasColumnType("varchar(16)").HasMaxLength(16).IsUnicode(false).IsRequired();
            entity.Property(e => e.Org).HasColumnName("Org").HasColumnType("nvarchar(200)").HasMaxLength(200);
            entity.Property(e => e.Country).HasColumnName("Country").HasColumnType("varchar(2)").HasMaxLength(2).IsUnicode(false);
            entity.Property(e => e.City).HasColumnName("City").HasColumnType("nvarchar(100)").HasMaxLength(100);
            entity.Property(e => e.CountryName).HasColumnName("CountryName").HasColumnType("nvarchar(100)").HasMaxLength(100);
            entity.Property(e => e.UpBytes).HasColumnName("UpBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DownBytes).HasColumnName("DownBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.LastSeen).HasColumnName("LastSeen").HasColumnType("bigint");
            entity.Property(e => e.Ports).HasColumnName("Ports").HasColumnType("varchar(100)").HasMaxLength(100).IsUnicode(false);
        });

        modelBuilder.Entity<NetworkRollupRemote>(entity =>
        {
            entity.ToTable("NetworkRollupRemote", "dbo");
            entity.HasKey(e => e.NetworkRollupRemoteID_PK);
            entity.Property(e => e.NetworkRollupRemoteID_PK).HasColumnName("NetworkRollupRemoteID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.RollupID).HasColumnName("RollupID").HasColumnType("int").IsRequired();
            entity.Property(e => e.RemoteKey).HasColumnName("RemoteKey").HasColumnType("varchar(16)").HasMaxLength(16).IsUnicode(false).IsRequired();
            entity.Property(e => e.Org).HasColumnName("Org").HasColumnType("nvarchar(200)").HasMaxLength(200);
            entity.Property(e => e.Country).HasColumnName("Country").HasColumnType("varchar(2)").HasMaxLength(2).IsUnicode(false);
            entity.Property(e => e.City).HasColumnName("City").HasColumnType("nvarchar(100)").HasMaxLength(100);
            entity.Property(e => e.CountryName).HasColumnName("CountryName").HasColumnType("nvarchar(100)").HasMaxLength(100);
            entity.Property(e => e.UpBytes).HasColumnName("UpBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DownBytes).HasColumnName("DownBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.LastSeen).HasColumnName("LastSeen").HasColumnType("bigint");
            entity.Property(e => e.Ports).HasColumnName("Ports").HasColumnType("varchar(100)").HasMaxLength(100).IsUnicode(false);
        });

        modelBuilder.Entity<NetworkRollupPoint>(entity =>
        {
            entity.ToTable("NetworkRollupPoint", "dbo");
            entity.HasKey(e => e.NetworkRollupPointID_PK);
            entity.Property(e => e.NetworkRollupPointID_PK).HasColumnName("NetworkRollupPointID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.RollupID).HasColumnName("RollupID").HasColumnType("int").IsRequired();
            entity.Property(e => e.Lat).HasColumnName("Lat").HasColumnType("float").IsRequired();
            entity.Property(e => e.Lon).HasColumnName("Lon").HasColumnType("float").IsRequired();
            entity.Property(e => e.Country).HasColumnName("Country").HasColumnType("varchar(2)").HasMaxLength(2).IsUnicode(false);
            entity.Property(e => e.City).HasColumnName("City").HasColumnType("nvarchar(100)").HasMaxLength(100);
            entity.Property(e => e.CountryName).HasColumnName("CountryName").HasColumnType("nvarchar(100)").HasMaxLength(100);
            entity.Property(e => e.Org).HasColumnName("Org").HasColumnType("nvarchar(200)").HasMaxLength(200);
            entity.Property(e => e.UpBytes).HasColumnName("UpBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.DownBytes).HasColumnName("DownBytes").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Remotes).HasColumnName("Remotes").HasColumnType("int").IsRequired();
        });

        modelBuilder.Entity<NetworkAlert>(entity =>
        {
            entity.ToTable("NetworkAlert", "dbo");
            entity.HasKey(e => e.NetworkAlertID_PK);
            entity.Property(e => e.NetworkAlertID_PK).HasColumnName("NetworkAlertID_PK").HasColumnType("bigint").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.AlertKey).HasColumnName("AlertKey").HasColumnType("varchar(80)").HasMaxLength(80).IsUnicode(false).IsRequired();
            entity.Property(e => e.Source).HasColumnName("Source").HasColumnType("varchar(10)").HasMaxLength(10).IsUnicode(false).IsRequired();
            entity.Property(e => e.RuleName).HasColumnName("RuleName").HasColumnType("varchar(40)").HasMaxLength(40).IsUnicode(false).IsRequired();
            entity.Property(e => e.Severity).HasColumnName("Severity").HasColumnType("varchar(10)").HasMaxLength(10).IsUnicode(false).IsRequired();
            entity.Property(e => e.Title).HasColumnName("Title").HasColumnType("nvarchar(200)").HasMaxLength(200).IsRequired();
            entity.Property(e => e.Detail).HasColumnName("Detail").HasColumnType("nvarchar(1000)").HasMaxLength(1000);
            entity.Property(e => e.Raised_Date).HasColumnName("Raised_Date").HasColumnType("datetime").IsRequired();
            entity.Property(e => e.Cleared_Date).HasColumnName("Cleared_Date").HasColumnType("datetime");
            entity.Property(e => e.ClearDetail).HasColumnName("ClearDetail").HasColumnType("nvarchar(1000)").HasMaxLength(1000);
            entity.Property(e => e.HomeAlertId).HasColumnName("HomeAlertId").HasColumnType("varchar(40)").HasMaxLength(40).IsUnicode(false);
            entity.Property(e => e.RaiseEmail_Date).HasColumnName("RaiseEmail_Date").HasColumnType("datetime");
            entity.Property(e => e.RaiseEmailNote).HasColumnName("RaiseEmailNote").HasColumnType("nvarchar(200)").HasMaxLength(200);
            entity.Property(e => e.RaiseEmailAttempts).HasColumnName("RaiseEmailAttempts").HasColumnType("int").IsRequired();
            entity.Property(e => e.ClearEmail_Date).HasColumnName("ClearEmail_Date").HasColumnType("datetime");
            entity.Property(e => e.ClearEmailNote).HasColumnName("ClearEmailNote").HasColumnType("nvarchar(200)").HasMaxLength(200);
            entity.Property(e => e.ClearEmailAttempts).HasColumnName("ClearEmailAttempts").HasColumnType("int").IsRequired();
            entity.HasIndex(e => e.Raised_Date).HasDatabaseName("IX_NetworkAlert_Raised");
            entity.HasIndex(e => new { e.AlertKey, e.Cleared_Date }).HasDatabaseName("IX_NetworkAlert_Key_Open");
            entity.HasIndex(e => e.HomeAlertId).IsUnique().HasFilter("[HomeAlertId] IS NOT NULL").HasDatabaseName("UQ_NetworkAlert_HomeAlertId");
        });

        modelBuilder.Entity<NetworkLinkSample>(entity =>
        {
            entity.ToTable("NetworkLinkSample", "dbo");
            entity.HasKey(e => e.NetworkLinkSampleID_PK);
            entity.Property(e => e.NetworkLinkSampleID_PK).HasColumnName("NetworkLinkSampleID_PK").HasColumnType("bigint").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.Radio).HasColumnName("Radio").HasColumnType("varchar(1)").HasMaxLength(1).IsUnicode(false).IsRequired();
            entity.Property(e => e.EndName).HasColumnName("EndName").HasColumnType("varchar(10)").HasMaxLength(10).IsUnicode(false).IsRequired();
            entity.Property(e => e.T).HasColumnName("T").HasColumnType("bigint").IsRequired();
            entity.Property(e => e.Source).HasColumnName("Source").HasColumnType("varchar(20)").HasMaxLength(20).IsUnicode(false);
            entity.Property(e => e.TxRate).HasColumnName("TxRate").HasColumnType("varchar(40)").HasMaxLength(40).IsUnicode(false);
            entity.Property(e => e.RxRate).HasColumnName("RxRate").HasColumnType("varchar(40)").HasMaxLength(40).IsUnicode(false);
            entity.Property(e => e.SignalDbm).HasColumnName("SignalDbm").HasColumnType("float");
            entity.Property(e => e.NoiseDbm).HasColumnName("NoiseDbm").HasColumnType("float");
            entity.Property(e => e.LinkScore).HasColumnName("LinkScore").HasColumnType("float");
            entity.Property(e => e.CapacityKbps).HasColumnName("CapacityKbps").HasColumnType("float");
            entity.Property(e => e.RxKbps).HasColumnName("RxKbps").HasColumnType("float");
            entity.Property(e => e.TxKbps).HasColumnName("TxKbps").HasColumnType("float");
            entity.Property(e => e.FrequencyMhz).HasColumnName("FrequencyMhz").HasColumnType("int");
            entity.Property(e => e.ChannelMhz).HasColumnName("ChannelMhz").HasColumnType("int");
            entity.Property(e => e.DistanceM).HasColumnName("DistanceM").HasColumnType("int");
            entity.Property(e => e.EthMbps).HasColumnName("EthMbps").HasColumnType("int");
            entity.Property(e => e.UptimeS).HasColumnName("UptimeS").HasColumnType("bigint");
            entity.HasIndex(e => new { e.Radio, e.EndName, e.T }).IsUnique().HasDatabaseName("UQ_NetworkLinkSample_Reading");
            entity.HasIndex(e => e.T).HasDatabaseName("IX_NetworkLinkSample_T");
        });

        modelBuilder.Entity<NetworkEvent>(entity =>
        {
            entity.ToTable("NetworkEvent", "dbo");
            entity.HasKey(e => e.NetworkEventID_PK);
            entity.Property(e => e.NetworkEventID_PK).HasColumnName("NetworkEventID_PK").HasColumnType("bigint").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.Event_Date).HasColumnName("Event_Date").HasColumnType("datetime").IsRequired();
            entity.Property(e => e.Kind).HasColumnName("Kind").HasColumnType("varchar(40)").HasMaxLength(40).IsUnicode(false).IsRequired();
            entity.Property(e => e.Severity).HasColumnName("Severity").HasColumnType("int");
            entity.Property(e => e.Action).HasColumnName("Action").HasColumnType("varchar(20)").HasMaxLength(20).IsUnicode(false);
            entity.Property(e => e.Direction).HasColumnName("Direction").HasColumnType("varchar(20)").HasMaxLength(20).IsUnicode(false);
            entity.Property(e => e.Conn).HasColumnName("Conn").HasColumnType("nvarchar(100)").HasMaxLength(100);
            entity.Property(e => e.Proto).HasColumnName("Proto").HasColumnType("int");
            entity.Property(e => e.Spt).HasColumnName("Spt").HasColumnType("int");
            entity.Property(e => e.Dpt).HasColumnName("Dpt").HasColumnType("int");
            entity.Property(e => e.Country).HasColumnName("Country").HasColumnType("varchar(2)").HasMaxLength(2).IsUnicode(false);
            entity.Property(e => e.Org).HasColumnName("Org").HasColumnType("nvarchar(200)").HasMaxLength(200);
            entity.Property(e => e.Message).HasColumnName("Message").HasColumnType("nvarchar(500)").HasMaxLength(500);
            entity.HasIndex(e => e.Event_Date).IsDescending().HasDatabaseName("IX_NetworkEvent_Date");
        });

        modelBuilder.Entity<NetworkHistoryRequest>(entity =>
        {
            entity.ToTable("NetworkHistoryRequest", "dbo");
            entity.HasKey(e => e.HistoryRequestID_PK);
            entity.Property(e => e.HistoryRequestID_PK).HasColumnName("HistoryRequestID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.RequestId).HasColumnName("RequestId").HasColumnType("varchar(36)").HasMaxLength(36).IsUnicode(false).IsRequired();
            entity.Property(e => e.From_Date).HasColumnName("From_Date").HasColumnType("datetime").IsRequired();
            entity.Property(e => e.To_Date).HasColumnName("To_Date").HasColumnType("datetime").IsRequired();
            entity.Property(e => e.Requested_Date).HasColumnName("Requested_Date").HasColumnType("datetime").IsRequired();
            entity.Property(e => e.Filled_Date).HasColumnName("Filled_Date").HasColumnType("datetime");
            entity.HasIndex(e => e.RequestId).IsUnique().HasDatabaseName("UQ_NetworkHistoryRequest_RequestId");
            entity.HasIndex(e => e.Filled_Date).HasDatabaseName("IX_NetworkHistoryRequest_Pending");
        });

        modelBuilder.Entity<NetworkDeviceAddresses>(entity =>
        {
            entity.ToTable("NetworkDeviceAddresses", "dbo");
            entity.HasKey(e => e.NetworkDeviceAddressID_PK);
            entity.Property(e => e.NetworkDeviceAddressID_PK).HasColumnName("NetworkDeviceAddressID_PK").HasColumnType("int").ValueGeneratedOnAdd().IsRequired();
            entity.Property(e => e.DeviceKey).HasColumnName("DeviceKey").HasColumnType("char(16)").HasMaxLength(16).IsFixedLength().IsUnicode(false).IsRequired();
            entity.Property(e => e.Ip).HasColumnName("Ip").HasColumnType("varchar(45)").HasMaxLength(45).IsUnicode(false).IsRequired();
            entity.Property(e => e.Mac).HasColumnName("Mac").HasColumnType("varchar(17)").HasMaxLength(17).IsUnicode(false).IsRequired();
            entity.Property(e => e.Updated_Date).HasColumnName("Updated_Date").HasColumnType("datetime").IsRequired();
            entity.HasIndex(e => e.DeviceKey).IsUnique().HasDatabaseName("UQ_NetworkDeviceAddresses_DeviceKey");
            entity.HasIndex(e => e.Updated_Date).IsDescending().HasDatabaseName("IX_NetworkDeviceAddresses_Updated");
        });

        // SQLite has no schemas: the same tables live at the top level there.
        if (Database.IsSqlite())
        {
            foreach (var entity in modelBuilder.Model.GetEntityTypes()) entity.SetSchema(null);
        }
    }
}
