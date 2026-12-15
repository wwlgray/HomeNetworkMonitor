-- Home Network Monitor site, SQL Server: the site's own tables. Idempotent; safe to run more
-- than once. Run first, then 002_CreateNetworkTables.sql.
--
--   SiteSchemaScript   Which of these scripts have been applied, and when.
--   SiteAdmin          The one admin account: a user name and a password hash (PBKDF2, the
--                      ASP.NET Core Identity v3 format). SecurityStamp changes when the password
--                      or a passkey changes, which signs out every other session. Failed logins
--                      and a lockout time slow down password guessing.
--   SiteAdminPasskey   The admin's passkeys (WebAuthn credentials): public key and counter only.
--                      CredentialHash is the SHA-256 of the credential id, for a unique lookup.
--   SiteSetting        Name/value settings the admin changes in the Settings tab (retention
--                      days, alert email address, alert rules). Secrets never go here; they
--                      come from the environment.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'[dbo].[SiteSchemaScript]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[SiteSchemaScript] (
        [Script] varchar(100) NOT NULL,
        [Applied_Date] datetime NOT NULL,
        CONSTRAINT [PK_SiteSchemaScript] PRIMARY KEY CLUSTERED ([Script])
    );
END
GO

IF OBJECT_ID(N'[dbo].[SiteAdmin]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[SiteAdmin] (
        [AdminID_PK] int IDENTITY(1,1) NOT NULL,
        [UserName] nvarchar(100) NOT NULL,
        [PasswordHash] varchar(200) NOT NULL,
        [SecurityStamp] varchar(64) NOT NULL,
        [FailedLogins] int NOT NULL CONSTRAINT [DF_SiteAdmin_FailedLogins] DEFAULT (0),
        [Lockout_Date] datetime NULL,
        [Created_Date] datetime NOT NULL,
        [PasswordChanged_Date] datetime NOT NULL,
        [LastLogin_Date] datetime NULL,
        CONSTRAINT [PK_SiteAdmin] PRIMARY KEY CLUSTERED ([AdminID_PK]),
        CONSTRAINT [UQ_SiteAdmin_UserName] UNIQUE ([UserName])
    );
END
GO

IF OBJECT_ID(N'[dbo].[SiteAdminPasskey]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[SiteAdminPasskey] (
        [PasskeyID_PK] int IDENTITY(1,1) NOT NULL,
        [AdminID] int NOT NULL,
        [CredentialHash] varchar(64) NOT NULL,
        [CredentialId] varbinary(1024) NOT NULL,
        [PublicKey] varbinary(max) NOT NULL,
        [UserHandle] varbinary(128) NOT NULL,
        [SignCount] bigint NOT NULL,
        [Name] nvarchar(80) NOT NULL,
        [Created_Date] datetime NOT NULL,
        [LastUsed_Date] datetime NULL,
        CONSTRAINT [PK_SiteAdminPasskey] PRIMARY KEY CLUSTERED ([PasskeyID_PK]),
        CONSTRAINT [UQ_SiteAdminPasskey_CredentialHash] UNIQUE ([CredentialHash]),
        CONSTRAINT [FK_SiteAdminPasskey_Admin] FOREIGN KEY ([AdminID])
            REFERENCES [dbo].[SiteAdmin] ([AdminID_PK]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_SiteAdminPasskey_Admin] ON [dbo].[SiteAdminPasskey] ([AdminID]);
END
GO

IF OBJECT_ID(N'[dbo].[SiteSetting]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[SiteSetting] (
        [Name] varchar(100) NOT NULL,
        [Value] nvarchar(max) NULL,
        [Mod_Date] datetime NOT NULL,
        CONSTRAINT [PK_SiteSetting] PRIMARY KEY CLUSTERED ([Name])
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM [dbo].[SiteSchemaScript] WHERE [Script] = '001_CreateSiteTables')
    INSERT INTO [dbo].[SiteSchemaScript] ([Script], [Applied_Date]) VALUES ('001_CreateSiteTables', GETUTCDATE());
GO
