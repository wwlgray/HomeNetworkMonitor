-- Home Network Monitor site, SQLite: the site's own tables. Idempotent; safe to run more than
-- once. Run first, then 002_CreateNetworkTables.sql. Same tables and columns as the SQL Server
-- script; see that file for what each one holds.
--
-- Dates are stored as text in UTC ('yyyy-MM-dd HH:mm:ss.FFFFFFF'), which sorts and compares
-- correctly. Foreign keys need PRAGMA foreign_keys = ON on each connection; the site turns it on.

CREATE TABLE IF NOT EXISTS "SiteSchemaScript" (
    "Script" TEXT NOT NULL PRIMARY KEY,
    "Applied_Date" TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS "SiteAdmin" (
    "AdminID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "UserName" TEXT NOT NULL COLLATE NOCASE,
    "PasswordHash" TEXT NOT NULL,
    "SecurityStamp" TEXT NOT NULL,
    "FailedLogins" INTEGER NOT NULL DEFAULT 0,
    "Lockout_Date" TEXT NULL,
    "Created_Date" TEXT NOT NULL,
    "PasswordChanged_Date" TEXT NOT NULL,
    "LastLogin_Date" TEXT NULL,
    CONSTRAINT "UQ_SiteAdmin_UserName" UNIQUE ("UserName")
);

CREATE TABLE IF NOT EXISTS "SiteAdminPasskey" (
    "PasskeyID_PK" INTEGER PRIMARY KEY AUTOINCREMENT,
    "AdminID" INTEGER NOT NULL,
    "CredentialHash" TEXT NOT NULL,
    "CredentialId" BLOB NOT NULL,
    "PublicKey" BLOB NOT NULL,
    "UserHandle" BLOB NOT NULL,
    "SignCount" INTEGER NOT NULL,
    "Name" TEXT NOT NULL,
    "Created_Date" TEXT NOT NULL,
    "LastUsed_Date" TEXT NULL,
    CONSTRAINT "UQ_SiteAdminPasskey_CredentialHash" UNIQUE ("CredentialHash"),
    CONSTRAINT "FK_SiteAdminPasskey_Admin" FOREIGN KEY ("AdminID")
        REFERENCES "SiteAdmin" ("AdminID_PK") ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS "IX_SiteAdminPasskey_Admin" ON "SiteAdminPasskey" ("AdminID");

CREATE TABLE IF NOT EXISTS "SiteSetting" (
    "Name" TEXT NOT NULL PRIMARY KEY,
    "Value" TEXT NULL,
    "Mod_Date" TEXT NOT NULL
);

INSERT OR IGNORE INTO "SiteSchemaScript" ("Script", "Applied_Date")
VALUES ('001_CreateSiteTables', strftime('%Y-%m-%d %H:%M:%f', 'now'));
