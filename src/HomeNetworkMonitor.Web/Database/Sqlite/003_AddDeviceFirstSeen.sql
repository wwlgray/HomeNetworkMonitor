-- Home Network Monitor site, SQLite: home's first sighting of each device.
-- SQLite has no "ADD COLUMN IF NOT EXISTS", so this script is not idempotent on its own: the
-- script runner skips any script already recorded in SiteSchemaScript, and this one records
-- itself in the same run.
--
-- NetworkSnapshotDevice.FirstSeenUnix holds when home's inventory first saw the device (unix
-- seconds), sent with every snapshot. Null for older rows.

ALTER TABLE "NetworkSnapshotDevice" ADD COLUMN "FirstSeenUnix" INTEGER NULL;

INSERT OR IGNORE INTO "SiteSchemaScript" ("Script", "Applied_Date")
VALUES ('003_AddDeviceFirstSeen', strftime('%Y-%m-%d %H:%M:%f', 'now'));
