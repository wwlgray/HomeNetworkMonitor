-- Home Network Monitor site, SQL Server: home's first sighting of each device.
-- Idempotent; safe to run more than once. Run after 002_CreateNetworkTables.sql.
--
-- NetworkSnapshotDevice.FirstSeenUnix holds when home's inventory first saw the device (unix
-- seconds), sent with every snapshot. Without it the site guessed from its rollups, and a quiet
-- device showed as "new, first seen seconds ago" on every refresh. Null for older rows.

IF COL_LENGTH(N'dbo.NetworkSnapshotDevice', N'FirstSeenUnix') IS NULL
    ALTER TABLE [dbo].[NetworkSnapshotDevice] ADD [FirstSeenUnix] bigint NULL;
GO

IF NOT EXISTS (SELECT 1 FROM [dbo].[SiteSchemaScript] WHERE [Script] = '003_AddDeviceFirstSeen')
    INSERT INTO [dbo].[SiteSchemaScript] ([Script], [Applied_Date]) VALUES ('003_AddDeviceFirstSeen', GETUTCDATE());
GO
