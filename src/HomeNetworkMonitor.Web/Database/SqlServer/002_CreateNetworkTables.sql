-- Home Network Monitor site, SQL Server: the tables home's pushes land in.
-- Idempotent; safe to run more than once. Run after 001_CreateSiteTables.sql.
--
-- Home pushes signed envelopes to /network/push and the site stores them here. The site never
-- calls home.
--
--   NetworkPushKey          The home service's ECDSA P-256 public key. The private key never
--                           leaves home; with this one the site can verify a push but never forge
--                           one. One row, added when home is paired with the site.
--   NetworkPushNonce        Nonces already seen, so a captured push cannot be replayed.
--   NetworkSnapshot (+ rows) The newest picture of the network. One push replaces the last.
--   NetworkRollup (+ rows)  Five-minute totals, plus older ranges home uploads on request.
--   NetworkEvent            Firewall and syslog lines.
--   NetworkHistoryRequest   A range the page asked for, waiting for home to upload it.
--   NetworkDeviceAddresses  Each device's current IP and MAC, keyed by the opaque device key.
--                           The one table that holds LAN addresses; only the admin-only reveal
--                           endpoint reads it, one value per call.
--   NetworkLinkSample       Radio link readings for the Link tab (radio a/b, end local/remote).
--   NetworkAlert            Alerts and their history.
--
-- Apart from NetworkDeviceAddresses, no column holds a LAN address or a MAC. Retention: the site
-- prunes everything except the key (30 days by default, alerts 365 days).
--
-- The filtered unique index on NetworkAlert needs QUOTED_IDENTIFIER and ANSI_NULLS on; sqlcmd
-- starts with QUOTED_IDENTIFIER off, so the script sets both.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- ---------------------------------------------------------------- push key and nonces

IF OBJECT_ID(N'[dbo].[NetworkPushKey]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkPushKey] (
        [Name] varchar(32) NOT NULL,
        [PublicKeyPem] varchar(2000) NOT NULL,
        [Mod_Date] datetime NOT NULL,
        [Mod_User] varchar(256) NOT NULL,
        CONSTRAINT [PK_NetworkPushKey] PRIMARY KEY CLUSTERED ([Name])
    );
END
GO

IF OBJECT_ID(N'[dbo].[NetworkPushNonce]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkPushNonce] (
        [Nonce] varchar(64) NOT NULL,
        [Seen_Date] datetime NOT NULL,
        CONSTRAINT [PK_NetworkPushNonce] PRIMARY KEY CLUSTERED ([Nonce])
    );
    CREATE INDEX [IX_NetworkPushNonce_Seen] ON [dbo].[NetworkPushNonce] ([Seen_Date]);
END
GO

-- ---------------------------------------------------------------- snapshot

IF OBJECT_ID(N'[dbo].[NetworkSnapshot]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkSnapshot] (
        [SnapshotID_PK] int IDENTITY(1,1) NOT NULL,
        [Taken_Date] datetime NOT NULL,
        [WindowSeconds] int NOT NULL,
        [Router] varchar(20) NOT NULL,
        [RouterOk] bit NOT NULL,
        [RouterError] nvarchar(400) NULL,
        [WanDownKbps] float NOT NULL,
        [WanUpKbps] float NOT NULL,
        [LiveUpBps] float NOT NULL,
        [LiveDownBps] float NOT NULL,
        [UpBytes] bigint NOT NULL,
        [DownBytes] bigint NOT NULL,
        [Flows] bigint NOT NULL,
        [Devices] int NOT NULL,
        [Remotes] int NOT NULL,
        [Blocked] int NOT NULL,
        CONSTRAINT [PK_NetworkSnapshot] PRIMARY KEY CLUSTERED ([SnapshotID_PK])
    );
    CREATE INDEX [IX_NetworkSnapshot_Taken] ON [dbo].[NetworkSnapshot] ([Taken_Date] DESC);
END
GO

IF OBJECT_ID(N'[dbo].[NetworkSnapshotWan]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkSnapshotWan] (
        [NetworkSnapshotWanID_PK] int IDENTITY(1,1) NOT NULL,
        [SnapshotID] int NOT NULL,
        [WanId] int NOT NULL,
        [Name] nvarchar(100) NULL,
        [Status] varchar(40) NULL,
        [Led] varchar(20) NULL,
        [Ip] varchar(45) NULL,
        [DownKbps] float NOT NULL,
        [UpKbps] float NOT NULL,
        [Type] varchar(40) NULL,
        [Uptime] bigint NULL,
        CONSTRAINT [PK_NetworkSnapshotWan] PRIMARY KEY CLUSTERED ([NetworkSnapshotWanID_PK]),
        CONSTRAINT [FK_NetworkSnapshotWan_Snapshot] FOREIGN KEY ([SnapshotID])
            REFERENCES [dbo].[NetworkSnapshot] ([SnapshotID_PK]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_NetworkSnapshotWan_Snapshot] ON [dbo].[NetworkSnapshotWan] ([SnapshotID]);
END
GO

IF OBJECT_ID(N'[dbo].[NetworkSnapshotDevice]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkSnapshotDevice] (
        [NetworkSnapshotDeviceID_PK] int IDENTITY(1,1) NOT NULL,
        [SnapshotID] int NOT NULL,
        [DeviceKey] char(16) NULL,
        [Name] nvarchar(200) NULL,
        [UpBytes] bigint NOT NULL,
        [DownBytes] bigint NOT NULL,
        [Flows] bigint NOT NULL,
        [Remotes] int NOT NULL,
        [Online] bit NULL,
        [Vendor] nvarchar(200) NULL,
        [Tags] nvarchar(400) NULL,
        [RateBps] float NULL,
        [ConnType] varchar(20) NULL,
        CONSTRAINT [PK_NetworkSnapshotDevice] PRIMARY KEY CLUSTERED ([NetworkSnapshotDeviceID_PK]),
        CONSTRAINT [FK_NetworkSnapshotDevice_Snapshot] FOREIGN KEY ([SnapshotID])
            REFERENCES [dbo].[NetworkSnapshot] ([SnapshotID_PK]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_NetworkSnapshotDevice_Snapshot] ON [dbo].[NetworkSnapshotDevice] ([SnapshotID]);
END
GO

IF OBJECT_ID(N'[dbo].[NetworkSnapshotOrg]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkSnapshotOrg] (
        [NetworkSnapshotOrgID_PK] int IDENTITY(1,1) NOT NULL,
        [SnapshotID] int NOT NULL,
        [Org] nvarchar(200) NOT NULL,
        [Country] varchar(2) NULL,
        [UpBytes] bigint NOT NULL,
        [DownBytes] bigint NOT NULL,
        [Flows] bigint NOT NULL,
        [Remotes] int NOT NULL,
        [Asn] bigint NULL,
        [CountryName] nvarchar(100) NULL,
        CONSTRAINT [PK_NetworkSnapshotOrg] PRIMARY KEY CLUSTERED ([NetworkSnapshotOrgID_PK]),
        CONSTRAINT [FK_NetworkSnapshotOrg_Snapshot] FOREIGN KEY ([SnapshotID])
            REFERENCES [dbo].[NetworkSnapshot] ([SnapshotID_PK]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_NetworkSnapshotOrg_Snapshot] ON [dbo].[NetworkSnapshotOrg] ([SnapshotID]);
END
GO

IF OBJECT_ID(N'[dbo].[NetworkSnapshotPoint]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkSnapshotPoint] (
        [NetworkSnapshotPointID_PK] int IDENTITY(1,1) NOT NULL,
        [SnapshotID] int NOT NULL,
        [Lat] float NOT NULL,
        [Lon] float NOT NULL,
        [Country] varchar(2) NULL,
        [City] nvarchar(100) NULL,
        [Org] nvarchar(200) NULL,
        [UpBytes] bigint NOT NULL,
        [DownBytes] bigint NOT NULL,
        [Remotes] int NOT NULL,
        [CountryName] nvarchar(100) NULL,
        CONSTRAINT [PK_NetworkSnapshotPoint] PRIMARY KEY CLUSTERED ([NetworkSnapshotPointID_PK]),
        CONSTRAINT [FK_NetworkSnapshotPoint_Snapshot] FOREIGN KEY ([SnapshotID])
            REFERENCES [dbo].[NetworkSnapshot] ([SnapshotID_PK]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_NetworkSnapshotPoint_Snapshot] ON [dbo].[NetworkSnapshotPoint] ([SnapshotID]);
END
GO

IF OBJECT_ID(N'[dbo].[NetworkSnapshotBucket]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkSnapshotBucket] (
        [NetworkSnapshotBucketID_PK] int IDENTITY(1,1) NOT NULL,
        [SnapshotID] int NOT NULL,
        [T] bigint NOT NULL,
        [UpBytes] bigint NOT NULL,
        [DownBytes] bigint NOT NULL,
        CONSTRAINT [PK_NetworkSnapshotBucket] PRIMARY KEY CLUSTERED ([NetworkSnapshotBucketID_PK]),
        CONSTRAINT [FK_NetworkSnapshotBucket_Snapshot] FOREIGN KEY ([SnapshotID])
            REFERENCES [dbo].[NetworkSnapshot] ([SnapshotID_PK]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_NetworkSnapshotBucket_Snapshot] ON [dbo].[NetworkSnapshotBucket] ([SnapshotID], [T]);
END
GO

IF OBJECT_ID(N'[dbo].[NetworkSnapshotService]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkSnapshotService] (
        [NetworkSnapshotServiceID_PK] int IDENTITY(1,1) NOT NULL,
        [SnapshotID] int NOT NULL,
        [Proto] int NOT NULL,
        [Rport] int NOT NULL,
        [Service] nvarchar(60) NULL,
        [ProtoName] varchar(20) NULL,
        [UpBytes] bigint NOT NULL,
        [DownBytes] bigint NOT NULL,
        [Flows] bigint NOT NULL,
        [Devices] int NOT NULL,
        CONSTRAINT [PK_NetworkSnapshotService] PRIMARY KEY CLUSTERED ([NetworkSnapshotServiceID_PK]),
        CONSTRAINT [FK_NetworkSnapshotService_Snapshot] FOREIGN KEY ([SnapshotID])
            REFERENCES [dbo].[NetworkSnapshot] ([SnapshotID_PK]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_NetworkSnapshotService_Snapshot] ON [dbo].[NetworkSnapshotService] ([SnapshotID]);
END
GO

IF OBJECT_ID(N'[dbo].[NetworkSnapshotRemote]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkSnapshotRemote] (
        [NetworkSnapshotRemoteID_PK] int IDENTITY(1,1) NOT NULL,
        [SnapshotID] int NOT NULL,
        [RemoteKey] varchar(16) NOT NULL,
        [Org] nvarchar(200) NULL,
        [Country] varchar(2) NULL,
        [City] nvarchar(100) NULL,
        [CountryName] nvarchar(100) NULL,
        [UpBytes] bigint NOT NULL,
        [DownBytes] bigint NOT NULL,
        [LastSeen] bigint NULL,
        [Ports] varchar(100) NULL,
        CONSTRAINT [PK_NetworkSnapshotRemote] PRIMARY KEY CLUSTERED ([NetworkSnapshotRemoteID_PK]),
        CONSTRAINT [FK_NetworkSnapshotRemote_Snapshot] FOREIGN KEY ([SnapshotID])
            REFERENCES [dbo].[NetworkSnapshot] ([SnapshotID_PK]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_NetworkSnapshotRemote_Snapshot] ON [dbo].[NetworkSnapshotRemote] ([SnapshotID]);
END
GO

-- ---------------------------------------------------------------- rollup

IF OBJECT_ID(N'[dbo].[NetworkRollup]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkRollup] (
        [RollupID_PK] int IDENTITY(1,1) NOT NULL,
        [WindowStart_Date] datetime NOT NULL,
        [WindowSeconds] int NOT NULL,
        [Source] varchar(20) NOT NULL,
        [UpBytes] bigint NOT NULL,
        [DownBytes] bigint NOT NULL,
        [Flows] bigint NOT NULL,
        [Devices] int NOT NULL,
        [Remotes] int NOT NULL,
        [Blocked] int NOT NULL,
        [HistoryRequestID] int NULL,
        [Cre_Date] datetime NOT NULL,
        CONSTRAINT [PK_NetworkRollup] PRIMARY KEY CLUSTERED ([RollupID_PK]),
        CONSTRAINT [UQ_NetworkRollup_Window] UNIQUE ([WindowStart_Date], [Source])
    );
    CREATE INDEX [IX_NetworkRollup_WindowStart] ON [dbo].[NetworkRollup] ([WindowStart_Date] DESC);
END
GO

IF OBJECT_ID(N'[dbo].[NetworkRollupDevice]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkRollupDevice] (
        [NetworkRollupDeviceID_PK] int IDENTITY(1,1) NOT NULL,
        [RollupID] int NOT NULL,
        [DeviceKey] char(16) NULL,
        [Name] nvarchar(200) NULL,
        [UpBytes] bigint NOT NULL,
        [DownBytes] bigint NOT NULL,
        [Flows] bigint NOT NULL,
        [Remotes] int NOT NULL,
        CONSTRAINT [PK_NetworkRollupDevice] PRIMARY KEY CLUSTERED ([NetworkRollupDeviceID_PK]),
        CONSTRAINT [FK_NetworkRollupDevice_Rollup] FOREIGN KEY ([RollupID])
            REFERENCES [dbo].[NetworkRollup] ([RollupID_PK]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_NetworkRollupDevice_Rollup] ON [dbo].[NetworkRollupDevice] ([RollupID]);
END
GO

IF OBJECT_ID(N'[dbo].[NetworkRollupOrg]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkRollupOrg] (
        [NetworkRollupOrgID_PK] int IDENTITY(1,1) NOT NULL,
        [RollupID] int NOT NULL,
        [Org] nvarchar(200) NOT NULL,
        [Country] varchar(2) NULL,
        [UpBytes] bigint NOT NULL,
        [DownBytes] bigint NOT NULL,
        [Flows] bigint NOT NULL,
        [Remotes] int NOT NULL,
        [Asn] bigint NULL,
        [CountryName] nvarchar(100) NULL,
        CONSTRAINT [PK_NetworkRollupOrg] PRIMARY KEY CLUSTERED ([NetworkRollupOrgID_PK]),
        CONSTRAINT [FK_NetworkRollupOrg_Rollup] FOREIGN KEY ([RollupID])
            REFERENCES [dbo].[NetworkRollup] ([RollupID_PK]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_NetworkRollupOrg_Rollup] ON [dbo].[NetworkRollupOrg] ([RollupID]);
END
GO

IF OBJECT_ID(N'[dbo].[NetworkRollupService]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkRollupService] (
        [NetworkRollupServiceID_PK] int IDENTITY(1,1) NOT NULL,
        [RollupID] int NOT NULL,
        [Proto] int NOT NULL,
        [Rport] int NOT NULL,
        [Service] nvarchar(60) NULL,
        [ProtoName] varchar(20) NULL,
        [UpBytes] bigint NOT NULL,
        [DownBytes] bigint NOT NULL,
        [Flows] bigint NOT NULL,
        [Devices] int NOT NULL,
        CONSTRAINT [PK_NetworkRollupService] PRIMARY KEY CLUSTERED ([NetworkRollupServiceID_PK]),
        CONSTRAINT [FK_NetworkRollupService_Rollup] FOREIGN KEY ([RollupID])
            REFERENCES [dbo].[NetworkRollup] ([RollupID_PK]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_NetworkRollupService_Rollup] ON [dbo].[NetworkRollupService] ([RollupID]);
END
GO

IF OBJECT_ID(N'[dbo].[NetworkRollupRemote]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkRollupRemote] (
        [NetworkRollupRemoteID_PK] int IDENTITY(1,1) NOT NULL,
        [RollupID] int NOT NULL,
        [RemoteKey] varchar(16) NOT NULL,
        [Org] nvarchar(200) NULL,
        [Country] varchar(2) NULL,
        [City] nvarchar(100) NULL,
        [CountryName] nvarchar(100) NULL,
        [UpBytes] bigint NOT NULL,
        [DownBytes] bigint NOT NULL,
        [LastSeen] bigint NULL,
        [Ports] varchar(100) NULL,
        CONSTRAINT [PK_NetworkRollupRemote] PRIMARY KEY CLUSTERED ([NetworkRollupRemoteID_PK]),
        CONSTRAINT [FK_NetworkRollupRemote_Rollup] FOREIGN KEY ([RollupID])
            REFERENCES [dbo].[NetworkRollup] ([RollupID_PK]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_NetworkRollupRemote_Rollup] ON [dbo].[NetworkRollupRemote] ([RollupID]);
END
GO

IF OBJECT_ID(N'[dbo].[NetworkRollupPoint]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkRollupPoint] (
        [NetworkRollupPointID_PK] int IDENTITY(1,1) NOT NULL,
        [RollupID] int NOT NULL,
        [Lat] float NOT NULL,
        [Lon] float NOT NULL,
        [Country] varchar(2) NULL,
        [City] nvarchar(100) NULL,
        [CountryName] nvarchar(100) NULL,
        [Org] nvarchar(200) NULL,
        [UpBytes] bigint NOT NULL,
        [DownBytes] bigint NOT NULL,
        [Remotes] int NOT NULL,
        CONSTRAINT [PK_NetworkRollupPoint] PRIMARY KEY CLUSTERED ([NetworkRollupPointID_PK]),
        CONSTRAINT [FK_NetworkRollupPoint_Rollup] FOREIGN KEY ([RollupID])
            REFERENCES [dbo].[NetworkRollup] ([RollupID_PK]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_NetworkRollupPoint_Rollup] ON [dbo].[NetworkRollupPoint] ([RollupID]);
END
GO

-- ---------------------------------------------------------------- events, history requests

IF OBJECT_ID(N'[dbo].[NetworkEvent]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkEvent] (
        [NetworkEventID_PK] bigint IDENTITY(1,1) NOT NULL,
        [Event_Date] datetime NOT NULL,
        [Kind] varchar(40) NOT NULL,
        [Severity] int NULL,
        [Action] varchar(20) NULL,
        [Direction] varchar(20) NULL,
        [Conn] nvarchar(100) NULL,
        [Proto] int NULL,
        [Spt] int NULL,
        [Dpt] int NULL,
        [Country] varchar(2) NULL,
        [Org] nvarchar(200) NULL,
        [Message] nvarchar(500) NULL,
        CONSTRAINT [PK_NetworkEvent] PRIMARY KEY CLUSTERED ([NetworkEventID_PK])
    );
    CREATE INDEX [IX_NetworkEvent_Date] ON [dbo].[NetworkEvent] ([Event_Date] DESC);
END
GO

IF OBJECT_ID(N'[dbo].[NetworkHistoryRequest]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkHistoryRequest] (
        [HistoryRequestID_PK] int IDENTITY(1,1) NOT NULL,
        [RequestId] varchar(36) NOT NULL,
        [From_Date] datetime NOT NULL,
        [To_Date] datetime NOT NULL,
        [Requested_Date] datetime NOT NULL,
        [Filled_Date] datetime NULL,
        CONSTRAINT [PK_NetworkHistoryRequest] PRIMARY KEY CLUSTERED ([HistoryRequestID_PK]),
        CONSTRAINT [UQ_NetworkHistoryRequest_RequestId] UNIQUE ([RequestId])
    );
    CREATE INDEX [IX_NetworkHistoryRequest_Pending] ON [dbo].[NetworkHistoryRequest] ([Filled_Date]);
END
GO

-- ---------------------------------------------------------------- device addresses

IF OBJECT_ID(N'[dbo].[NetworkDeviceAddresses]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkDeviceAddresses] (
        [NetworkDeviceAddressID_PK] int IDENTITY(1,1) NOT NULL,
        [DeviceKey] char(16) NOT NULL,
        [Ip] varchar(45) NOT NULL,
        [Mac] varchar(17) NOT NULL,
        [Updated_Date] datetime NOT NULL,
        CONSTRAINT [PK_NetworkDeviceAddresses] PRIMARY KEY CLUSTERED ([NetworkDeviceAddressID_PK]),
        CONSTRAINT [UQ_NetworkDeviceAddresses_DeviceKey] UNIQUE ([DeviceKey])
    );
    CREATE INDEX [IX_NetworkDeviceAddresses_Updated] ON [dbo].[NetworkDeviceAddresses] ([Updated_Date] DESC);
END
GO

-- ---------------------------------------------------------------- radio link samples

IF OBJECT_ID(N'[dbo].[NetworkLinkSample]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkLinkSample] (
        [NetworkLinkSampleID_PK] bigint IDENTITY(1,1) NOT NULL,
        [Radio] varchar(1) NOT NULL,
        [EndName] varchar(10) NOT NULL,
        [T] bigint NOT NULL,
        [Source] varchar(20) NULL,
        [SignalDbm] float NULL,
        [NoiseDbm] float NULL,
        [LinkScore] float NULL,
        [CapacityKbps] float NULL,
        [RxKbps] float NULL,
        [TxKbps] float NULL,
        [TxRate] varchar(40) NULL,
        [RxRate] varchar(40) NULL,
        [FrequencyMhz] int NULL,
        [ChannelMhz] int NULL,
        [DistanceM] int NULL,
        [UptimeS] bigint NULL,
        [EthMbps] int NULL,
        CONSTRAINT [PK_NetworkLinkSample] PRIMARY KEY CLUSTERED ([NetworkLinkSampleID_PK])
    );
    CREATE UNIQUE INDEX [UQ_NetworkLinkSample_Reading] ON [dbo].[NetworkLinkSample] ([Radio], [EndName], [T]);
    CREATE INDEX [IX_NetworkLinkSample_T] ON [dbo].[NetworkLinkSample] ([T]);
END
GO

-- ---------------------------------------------------------------- alerts

IF OBJECT_ID(N'[dbo].[NetworkAlert]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[NetworkAlert] (
        [NetworkAlertID_PK] bigint IDENTITY(1,1) NOT NULL,
        [AlertKey] varchar(80) NOT NULL,
        [Source] varchar(10) NOT NULL,
        [RuleName] varchar(40) NOT NULL,
        [Severity] varchar(10) NOT NULL,
        [Title] nvarchar(200) NOT NULL,
        [Detail] nvarchar(1000) NULL,
        [Raised_Date] datetime NOT NULL,
        [Cleared_Date] datetime NULL,
        [ClearDetail] nvarchar(1000) NULL,
        [HomeAlertId] varchar(40) NULL,
        [RaiseEmail_Date] datetime NULL,
        [RaiseEmailNote] nvarchar(200) NULL,
        [RaiseEmailAttempts] int NOT NULL CONSTRAINT [DF_NetworkAlert_RaiseEmailAttempts] DEFAULT (0),
        [ClearEmail_Date] datetime NULL,
        [ClearEmailNote] nvarchar(200) NULL,
        [ClearEmailAttempts] int NOT NULL CONSTRAINT [DF_NetworkAlert_ClearEmailAttempts] DEFAULT (0),
        CONSTRAINT [PK_NetworkAlert] PRIMARY KEY CLUSTERED ([NetworkAlertID_PK])
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_NetworkAlert_Raised' AND object_id = OBJECT_ID(N'[dbo].[NetworkAlert]'))
    CREATE INDEX [IX_NetworkAlert_Raised] ON [dbo].[NetworkAlert] ([Raised_Date]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_NetworkAlert_Key_Open' AND object_id = OBJECT_ID(N'[dbo].[NetworkAlert]'))
    CREATE INDEX [IX_NetworkAlert_Key_Open] ON [dbo].[NetworkAlert] ([AlertKey], [Cleared_Date]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UQ_NetworkAlert_HomeAlertId' AND object_id = OBJECT_ID(N'[dbo].[NetworkAlert]'))
    CREATE UNIQUE INDEX [UQ_NetworkAlert_HomeAlertId] ON [dbo].[NetworkAlert] ([HomeAlertId]) WHERE [HomeAlertId] IS NOT NULL;
GO

IF NOT EXISTS (SELECT 1 FROM [dbo].[SiteSchemaScript] WHERE [Script] = '002_CreateNetworkTables')
    INSERT INTO [dbo].[SiteSchemaScript] ([Script], [Applied_Date]) VALUES ('002_CreateNetworkTables', GETUTCDATE());
GO
