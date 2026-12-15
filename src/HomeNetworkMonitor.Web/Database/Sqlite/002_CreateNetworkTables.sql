-- Home Network Monitor site, SQLite: the tables home's pushes land in. Idempotent; safe to run
-- more than once. Run after 001_CreateSiteTables.sql. Same tables, columns and indexes as the
-- SQL Server script; see that file for what each table holds.
--
-- Apart from NetworkDeviceAddresses, no column holds a LAN address or a MAC.

-- ---------------------------------------------------------------- push key and nonces

CREATE TABLE IF NOT EXISTS "NetworkPushKey" (
    "Name" TEXT NOT NULL PRIMARY KEY,
    "PublicKeyPem" TEXT NOT NULL,
    "Mod_Date" TEXT NOT NULL,
    "Mod_User" TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS "NetworkPushNonce" (
    "Nonce" TEXT NOT NULL PRIMARY KEY,
    "Seen_Date" TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_NetworkPushNonce_Seen" ON "NetworkPushNonce" ("Seen_Date");

-- ---------------------------------------------------------------- snapshot

CREATE TABLE IF NOT EXISTS "NetworkSnapshot" (
    "SnapshotID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "Taken_Date" TEXT NOT NULL,
    "WindowSeconds" INTEGER NOT NULL,
    "Router" TEXT NOT NULL,
    "RouterOk" INTEGER NOT NULL,
    "RouterError" TEXT NULL,
    "WanDownKbps" REAL NOT NULL,
    "WanUpKbps" REAL NOT NULL,
    "LiveUpBps" REAL NOT NULL,
    "LiveDownBps" REAL NOT NULL,
    "UpBytes" INTEGER NOT NULL,
    "DownBytes" INTEGER NOT NULL,
    "Flows" INTEGER NOT NULL,
    "Devices" INTEGER NOT NULL,
    "Remotes" INTEGER NOT NULL,
    "Blocked" INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_NetworkSnapshot_Taken" ON "NetworkSnapshot" ("Taken_Date" DESC);

CREATE TABLE IF NOT EXISTS "NetworkSnapshotWan" (
    "NetworkSnapshotWanID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "SnapshotID" INTEGER NOT NULL,
    "WanId" INTEGER NOT NULL,
    "Name" TEXT NULL,
    "Status" TEXT NULL,
    "Led" TEXT NULL,
    "Ip" TEXT NULL,
    "DownKbps" REAL NOT NULL,
    "UpKbps" REAL NOT NULL,
    "Type" TEXT NULL,
    "Uptime" INTEGER NULL,
    CONSTRAINT "FK_NetworkSnapshotWan_Snapshot" FOREIGN KEY ("SnapshotID")
        REFERENCES "NetworkSnapshot" ("SnapshotID_PK") ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS "IX_NetworkSnapshotWan_Snapshot" ON "NetworkSnapshotWan" ("SnapshotID");

CREATE TABLE IF NOT EXISTS "NetworkSnapshotDevice" (
    "NetworkSnapshotDeviceID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "SnapshotID" INTEGER NOT NULL,
    "DeviceKey" TEXT NULL,
    "Name" TEXT NULL,
    "UpBytes" INTEGER NOT NULL,
    "DownBytes" INTEGER NOT NULL,
    "Flows" INTEGER NOT NULL,
    "Remotes" INTEGER NOT NULL,
    "Online" INTEGER NULL,
    "Vendor" TEXT NULL,
    "Tags" TEXT NULL,
    "RateBps" REAL NULL,
    "ConnType" TEXT NULL,
    CONSTRAINT "FK_NetworkSnapshotDevice_Snapshot" FOREIGN KEY ("SnapshotID")
        REFERENCES "NetworkSnapshot" ("SnapshotID_PK") ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS "IX_NetworkSnapshotDevice_Snapshot" ON "NetworkSnapshotDevice" ("SnapshotID");

CREATE TABLE IF NOT EXISTS "NetworkSnapshotOrg" (
    "NetworkSnapshotOrgID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "SnapshotID" INTEGER NOT NULL,
    "Org" TEXT NOT NULL,
    "Country" TEXT NULL,
    "UpBytes" INTEGER NOT NULL,
    "DownBytes" INTEGER NOT NULL,
    "Flows" INTEGER NOT NULL,
    "Remotes" INTEGER NOT NULL,
    "Asn" INTEGER NULL,
    "CountryName" TEXT NULL,
    CONSTRAINT "FK_NetworkSnapshotOrg_Snapshot" FOREIGN KEY ("SnapshotID")
        REFERENCES "NetworkSnapshot" ("SnapshotID_PK") ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS "IX_NetworkSnapshotOrg_Snapshot" ON "NetworkSnapshotOrg" ("SnapshotID");

CREATE TABLE IF NOT EXISTS "NetworkSnapshotPoint" (
    "NetworkSnapshotPointID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "SnapshotID" INTEGER NOT NULL,
    "Lat" REAL NOT NULL,
    "Lon" REAL NOT NULL,
    "Country" TEXT NULL,
    "City" TEXT NULL,
    "Org" TEXT NULL,
    "UpBytes" INTEGER NOT NULL,
    "DownBytes" INTEGER NOT NULL,
    "Remotes" INTEGER NOT NULL,
    "CountryName" TEXT NULL,
    CONSTRAINT "FK_NetworkSnapshotPoint_Snapshot" FOREIGN KEY ("SnapshotID")
        REFERENCES "NetworkSnapshot" ("SnapshotID_PK") ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS "IX_NetworkSnapshotPoint_Snapshot" ON "NetworkSnapshotPoint" ("SnapshotID");

CREATE TABLE IF NOT EXISTS "NetworkSnapshotBucket" (
    "NetworkSnapshotBucketID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "SnapshotID" INTEGER NOT NULL,
    "T" INTEGER NOT NULL,
    "UpBytes" INTEGER NOT NULL,
    "DownBytes" INTEGER NOT NULL,
    CONSTRAINT "FK_NetworkSnapshotBucket_Snapshot" FOREIGN KEY ("SnapshotID")
        REFERENCES "NetworkSnapshot" ("SnapshotID_PK") ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS "IX_NetworkSnapshotBucket_Snapshot" ON "NetworkSnapshotBucket" ("SnapshotID", "T");

CREATE TABLE IF NOT EXISTS "NetworkSnapshotService" (
    "NetworkSnapshotServiceID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "SnapshotID" INTEGER NOT NULL,
    "Proto" INTEGER NOT NULL,
    "Rport" INTEGER NOT NULL,
    "Service" TEXT NULL,
    "ProtoName" TEXT NULL,
    "UpBytes" INTEGER NOT NULL,
    "DownBytes" INTEGER NOT NULL,
    "Flows" INTEGER NOT NULL,
    "Devices" INTEGER NOT NULL,
    CONSTRAINT "FK_NetworkSnapshotService_Snapshot" FOREIGN KEY ("SnapshotID")
        REFERENCES "NetworkSnapshot" ("SnapshotID_PK") ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS "IX_NetworkSnapshotService_Snapshot" ON "NetworkSnapshotService" ("SnapshotID");

CREATE TABLE IF NOT EXISTS "NetworkSnapshotRemote" (
    "NetworkSnapshotRemoteID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "SnapshotID" INTEGER NOT NULL,
    "RemoteKey" TEXT NOT NULL,
    "Org" TEXT NULL,
    "Country" TEXT NULL,
    "City" TEXT NULL,
    "CountryName" TEXT NULL,
    "UpBytes" INTEGER NOT NULL,
    "DownBytes" INTEGER NOT NULL,
    "LastSeen" INTEGER NULL,
    "Ports" TEXT NULL,
    CONSTRAINT "FK_NetworkSnapshotRemote_Snapshot" FOREIGN KEY ("SnapshotID")
        REFERENCES "NetworkSnapshot" ("SnapshotID_PK") ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS "IX_NetworkSnapshotRemote_Snapshot" ON "NetworkSnapshotRemote" ("SnapshotID");

-- ---------------------------------------------------------------- rollup

CREATE TABLE IF NOT EXISTS "NetworkRollup" (
    "RollupID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "WindowStart_Date" TEXT NOT NULL,
    "WindowSeconds" INTEGER NOT NULL,
    "Source" TEXT NOT NULL,
    "UpBytes" INTEGER NOT NULL,
    "DownBytes" INTEGER NOT NULL,
    "Flows" INTEGER NOT NULL,
    "Devices" INTEGER NOT NULL,
    "Remotes" INTEGER NOT NULL,
    "Blocked" INTEGER NOT NULL,
    "HistoryRequestID" INTEGER NULL,
    "Cre_Date" TEXT NOT NULL,
    CONSTRAINT "UQ_NetworkRollup_Window" UNIQUE ("WindowStart_Date", "Source")
);
CREATE INDEX IF NOT EXISTS "IX_NetworkRollup_WindowStart" ON "NetworkRollup" ("WindowStart_Date" DESC);

CREATE TABLE IF NOT EXISTS "NetworkRollupDevice" (
    "NetworkRollupDeviceID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "RollupID" INTEGER NOT NULL,
    "DeviceKey" TEXT NULL,
    "Name" TEXT NULL,
    "UpBytes" INTEGER NOT NULL,
    "DownBytes" INTEGER NOT NULL,
    "Flows" INTEGER NOT NULL,
    "Remotes" INTEGER NOT NULL,
    CONSTRAINT "FK_NetworkRollupDevice_Rollup" FOREIGN KEY ("RollupID")
        REFERENCES "NetworkRollup" ("RollupID_PK") ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS "IX_NetworkRollupDevice_Rollup" ON "NetworkRollupDevice" ("RollupID");

CREATE TABLE IF NOT EXISTS "NetworkRollupOrg" (
    "NetworkRollupOrgID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "RollupID" INTEGER NOT NULL,
    "Org" TEXT NOT NULL,
    "Country" TEXT NULL,
    "UpBytes" INTEGER NOT NULL,
    "DownBytes" INTEGER NOT NULL,
    "Flows" INTEGER NOT NULL,
    "Remotes" INTEGER NOT NULL,
    "Asn" INTEGER NULL,
    "CountryName" TEXT NULL,
    CONSTRAINT "FK_NetworkRollupOrg_Rollup" FOREIGN KEY ("RollupID")
        REFERENCES "NetworkRollup" ("RollupID_PK") ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS "IX_NetworkRollupOrg_Rollup" ON "NetworkRollupOrg" ("RollupID");

CREATE TABLE IF NOT EXISTS "NetworkRollupService" (
    "NetworkRollupServiceID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "RollupID" INTEGER NOT NULL,
    "Proto" INTEGER NOT NULL,
    "Rport" INTEGER NOT NULL,
    "Service" TEXT NULL,
    "ProtoName" TEXT NULL,
    "UpBytes" INTEGER NOT NULL,
    "DownBytes" INTEGER NOT NULL,
    "Flows" INTEGER NOT NULL,
    "Devices" INTEGER NOT NULL,
    CONSTRAINT "FK_NetworkRollupService_Rollup" FOREIGN KEY ("RollupID")
        REFERENCES "NetworkRollup" ("RollupID_PK") ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS "IX_NetworkRollupService_Rollup" ON "NetworkRollupService" ("RollupID");

CREATE TABLE IF NOT EXISTS "NetworkRollupRemote" (
    "NetworkRollupRemoteID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "RollupID" INTEGER NOT NULL,
    "RemoteKey" TEXT NOT NULL,
    "Org" TEXT NULL,
    "Country" TEXT NULL,
    "City" TEXT NULL,
    "CountryName" TEXT NULL,
    "UpBytes" INTEGER NOT NULL,
    "DownBytes" INTEGER NOT NULL,
    "LastSeen" INTEGER NULL,
    "Ports" TEXT NULL,
    CONSTRAINT "FK_NetworkRollupRemote_Rollup" FOREIGN KEY ("RollupID")
        REFERENCES "NetworkRollup" ("RollupID_PK") ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS "IX_NetworkRollupRemote_Rollup" ON "NetworkRollupRemote" ("RollupID");

CREATE TABLE IF NOT EXISTS "NetworkRollupPoint" (
    "NetworkRollupPointID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "RollupID" INTEGER NOT NULL,
    "Lat" REAL NOT NULL,
    "Lon" REAL NOT NULL,
    "Country" TEXT NULL,
    "City" TEXT NULL,
    "CountryName" TEXT NULL,
    "Org" TEXT NULL,
    "UpBytes" INTEGER NOT NULL,
    "DownBytes" INTEGER NOT NULL,
    "Remotes" INTEGER NOT NULL,
    CONSTRAINT "FK_NetworkRollupPoint_Rollup" FOREIGN KEY ("RollupID")
        REFERENCES "NetworkRollup" ("RollupID_PK") ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS "IX_NetworkRollupPoint_Rollup" ON "NetworkRollupPoint" ("RollupID");

-- ---------------------------------------------------------------- events, history requests

CREATE TABLE IF NOT EXISTS "NetworkEvent" (
    "NetworkEventID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "Event_Date" TEXT NOT NULL,
    "Kind" TEXT NOT NULL,
    "Severity" INTEGER NULL,
    "Action" TEXT NULL,
    "Direction" TEXT NULL,
    "Conn" TEXT NULL,
    "Proto" INTEGER NULL,
    "Spt" INTEGER NULL,
    "Dpt" INTEGER NULL,
    "Country" TEXT NULL,
    "Org" TEXT NULL,
    "Message" TEXT NULL
);
CREATE INDEX IF NOT EXISTS "IX_NetworkEvent_Date" ON "NetworkEvent" ("Event_Date" DESC);

CREATE TABLE IF NOT EXISTS "NetworkHistoryRequest" (
    "HistoryRequestID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "RequestId" TEXT NOT NULL,
    "From_Date" TEXT NOT NULL,
    "To_Date" TEXT NOT NULL,
    "Requested_Date" TEXT NOT NULL,
    "Filled_Date" TEXT NULL,
    CONSTRAINT "UQ_NetworkHistoryRequest_RequestId" UNIQUE ("RequestId")
);
CREATE INDEX IF NOT EXISTS "IX_NetworkHistoryRequest_Pending" ON "NetworkHistoryRequest" ("Filled_Date");

-- ---------------------------------------------------------------- device addresses

CREATE TABLE IF NOT EXISTS "NetworkDeviceAddresses" (
    "NetworkDeviceAddressID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "DeviceKey" TEXT NOT NULL,
    "Ip" TEXT NOT NULL,
    "Mac" TEXT NOT NULL,
    "Updated_Date" TEXT NOT NULL,
    CONSTRAINT "UQ_NetworkDeviceAddresses_DeviceKey" UNIQUE ("DeviceKey")
);
CREATE INDEX IF NOT EXISTS "IX_NetworkDeviceAddresses_Updated" ON "NetworkDeviceAddresses" ("Updated_Date" DESC);

-- ---------------------------------------------------------------- radio link samples

CREATE TABLE IF NOT EXISTS "NetworkLinkSample" (
    "NetworkLinkSampleID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "Radio" TEXT NOT NULL,
    "EndName" TEXT NOT NULL,
    "T" INTEGER NOT NULL,
    "Source" TEXT NULL,
    "SignalDbm" REAL NULL,
    "NoiseDbm" REAL NULL,
    "LinkScore" REAL NULL,
    "CapacityKbps" REAL NULL,
    "RxKbps" REAL NULL,
    "TxKbps" REAL NULL,
    "TxRate" TEXT NULL,
    "RxRate" TEXT NULL,
    "FrequencyMhz" INTEGER NULL,
    "ChannelMhz" INTEGER NULL,
    "DistanceM" INTEGER NULL,
    "UptimeS" INTEGER NULL,
    "EthMbps" INTEGER NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS "UQ_NetworkLinkSample_Reading" ON "NetworkLinkSample" ("Radio", "EndName", "T");
CREATE INDEX IF NOT EXISTS "IX_NetworkLinkSample_T" ON "NetworkLinkSample" ("T");

-- ---------------------------------------------------------------- alerts

CREATE TABLE IF NOT EXISTS "NetworkAlert" (
    "NetworkAlertID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "AlertKey" TEXT NOT NULL,
    "Source" TEXT NOT NULL,
    "RuleName" TEXT NOT NULL,
    "Severity" TEXT NOT NULL,
    "Title" TEXT NOT NULL,
    "Detail" TEXT NULL,
    "Raised_Date" TEXT NOT NULL,
    "Cleared_Date" TEXT NULL,
    "ClearDetail" TEXT NULL,
    "HomeAlertId" TEXT NULL,
    "RaiseEmail_Date" TEXT NULL,
    "RaiseEmailNote" TEXT NULL,
    "RaiseEmailAttempts" INTEGER NOT NULL DEFAULT 0,
    "ClearEmail_Date" TEXT NULL,
    "ClearEmailNote" TEXT NULL,
    "ClearEmailAttempts" INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS "IX_NetworkAlert_Raised" ON "NetworkAlert" ("Raised_Date");
CREATE INDEX IF NOT EXISTS "IX_NetworkAlert_Key_Open" ON "NetworkAlert" ("AlertKey", "Cleared_Date");
CREATE UNIQUE INDEX IF NOT EXISTS "UQ_NetworkAlert_HomeAlertId" ON "NetworkAlert" ("HomeAlertId") WHERE "HomeAlertId" IS NOT NULL;

INSERT OR IGNORE INTO "SiteSchemaScript" ("Script", "Applied_Date")
VALUES ('002_CreateNetworkTables', strftime('%Y-%m-%d %H:%M:%f', 'now'));
