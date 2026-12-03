-- ================================================================================
-- DATABASE TYPE: SQL Server
--
-- NOTES:
--   1: This script creates the Cloud Analytics Publisher's schema, "gcap", inside
--      the MyGeotab API Adapter's database. It applies starting with application
--      version 5.3.0.0, and needs the adapter's database at version 5.3.0.0 or
--      later.
--   2: This script will be updated with future schema changes such that someone
--      starting with a future version of the application can use this script as a
--      starting point without having to apply any earlier incremental updates.
--   3: Be sure to alter the "USE [geotabadapterdb]" statement below if you have
--      changed the database name to something else. Run the script as an
--      administrator, with sqlcmd -b. dbo owns every object the script creates.
--   4: Create the publisher's login and its database user, geotabpublisher_client,
--      first, as the publisher's README describes. The script creates no login or
--      user and holds no password. It stops, changing nothing, if the database user
--      geotabpublisher_client or geotabadapter_client is missing, or if
--      geotabpublisher_client could write the adapter's tables or change its schema
--      (a member of db_owner, db_datawriter, db_ddladmin or db_securityadmin), or
--      holds what the publisher refuses at start-up: any right on the database but
--      CONNECT (and the two VIEW ANY COLUMN ... KEY DEFINITION rights every user
--      holds through public), any right on schema dbo but SELECT and VIEW
--      DEFINITION, IMPERSONATE on any user, ALTER, CONTROL or TAKE OWNERSHIP on any
--      database role or the ownership of one, or any right on a schema but dbo,
--      gcap and the system's or on an object in one. Where the user has a login and
--      the administrator may act as it (a member of sysadmin may), it also stops if
--      the login holds any right on the server but CONNECT SQL and VIEW ANY
--      DATABASE, a fixed server role, or IMPERSONATE, CONTROL or ALTER on another
--      login.
--   5: The script runs in one transaction, so a failure leaves nothing behind.
--
-- DESCRIPTION:
--   This script is intended for use in creating the "gcap" schema starting from
--   version 5.3.0.0 of the Cloud Analytics Publisher and including any cumulative
--   schema changes up to the current application version at time of download.
--
--   Use this script for a FRESH INSTALL. It refuses to run, changing nothing, if the
--   database already has a "gcap" schema. To upgrade an EXISTING "gcap", run the
--   incremental MSSQL_<version>_*.sql scripts instead, in version order. To remove
--   "gcap", run MSSQL_UninstallSchema.sql.
--
-- WHO WRITES WHAT:
--   The adapter records each batch it commits (BatchManifest, PurgeSummary), the
--   status of its writers (WriterStatus, WriterGap) and its maintenance requests
--   (MaintenanceRequest); its user is a member of db_owner, which covers that. dbo
--   owns the schema and everything in it. The publisher writes its own tables with
--   the row rights Part 7 grants it and nothing more: it can't change any object in
--   gcap, or run the reset procedure. On the adapter's own tables, the publisher may
--   only read.
-- ================================================================================

USE [geotabadapterdb]
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO
SET NOCOUNT ON
GO
SET XACT_ABORT ON
GO

/*** [START] Part 1: Check Prerequisites ***/
IF OBJECT_ID(N'[dbo].[MiddlewareVersionInfo2]', N'U') IS NULL
BEGIN
    RAISERROR('ERROR: This database has no MyGeotab API Adapter schema (dbo.MiddlewareVersionInfo2 is missing). Check the USE statement. Nothing was changed.', 16, 1);
    SET NOEXEC ON;
END
ELSE IF DATABASE_PRINCIPAL_ID(N'geotabadapter_client') IS NULL
BEGIN
    RAISERROR('ERROR: The database user geotabadapter_client does not exist. Nothing was changed.', 16, 1);
    SET NOEXEC ON;
END
ELSE IF DATABASE_PRINCIPAL_ID(N'geotabpublisher_client') IS NULL
BEGIN
    RAISERROR('ERROR: The database user geotabpublisher_client does not exist. Create the publisher''s login and user first, as the publisher''s README describes. Nothing was changed.', 16, 1);
    SET NOEXEC ON;
END
ELSE IF IS_ROLEMEMBER(N'db_owner', N'geotabpublisher_client') = 1
    OR IS_ROLEMEMBER(N'db_datawriter', N'geotabpublisher_client') = 1
    OR IS_ROLEMEMBER(N'db_ddladmin', N'geotabpublisher_client') = 1
    OR IS_ROLEMEMBER(N'db_securityadmin', N'geotabpublisher_client') = 1
BEGIN
    RAISERROR('ERROR: The database user geotabpublisher_client is a member of db_owner, db_datawriter, db_ddladmin or db_securityadmin, so it could write the adapter''s tables or give itself rights on them. Remove it from those roles. Nothing was changed.', 16, 1);
    SET NOEXEC ON;
END
ELSE IF SCHEMA_ID(N'gcap') IS NOT NULL
BEGIN
    RAISERROR('ERROR: The schema gcap already exists. This script is for a fresh install; to upgrade gcap, run the MSSQL_<version>_*.sql scripts in version order. Nothing was changed.', 16, 1);
    SET NOEXEC ON;
END
GO

-- Rights the publisher refuses at start-up that its user may hold already,
-- however they were given, checked as that user: any right on the database but
-- CONNECT and the two metadata rights every user holds through public; any right
-- on schema dbo but SELECT and VIEW DEFINITION (EXECUTE there would let it run the
-- adapter's procedures, which write its tables); IMPERSONATE on any user; ALTER,
-- CONTROL or TAKE OWNERSHIP on any database role or application role, or owning
-- one (it could add itself to a role that writes the adapter's tables, or set an
-- application role's password and use its rights); any right on a schema but
-- dbo, gcap and the system's, or on an object in one (EXECUTE on a procedure in a
-- schema dbo owns writes the adapter's tables through ownership chaining).
EXECUTE AS USER = N'geotabpublisher_client';
DECLARE @publisherExcessRights nvarchar(max) = STUFF((
    SELECT N', ' + r.[right]
    FROM (
        SELECT x.[permission_name] COLLATE DATABASE_DEFAULT + N' on the database' AS [right]
        FROM sys.fn_my_permissions(NULL, N'DATABASE') AS x
        WHERE x.[permission_name] NOT IN (N'CONNECT', N'VIEW ANY COLUMN ENCRYPTION KEY DEFINITION', N'VIEW ANY COLUMN MASTER KEY DEFINITION')
        UNION ALL
        SELECT x.[permission_name] COLLATE DATABASE_DEFAULT + N' on schema dbo'
        FROM sys.fn_my_permissions(N'dbo', N'SCHEMA') AS x
        WHERE x.[permission_name] NOT IN (N'SELECT', N'VIEW DEFINITION')
        UNION
        SELECT N'IMPERSONATE on user ' + u.[name]
        FROM sys.database_principals AS u
        WHERE u.[type] IN ('S', 'U', 'G', 'E', 'X', 'C', 'K') AND u.[principal_id] <> DATABASE_PRINCIPAL_ID()
          AND HAS_PERMS_BY_NAME(u.[name], N'USER', N'IMPERSONATE') = 1
        UNION
        SELECT p.[permission] + CASE WHEN d.[type] = 'A' THEN N' on application role ' ELSE N' on database role ' END + d.[name]
        FROM sys.database_principals AS d
        CROSS JOIN (VALUES (N'ALTER'), (N'CONTROL'), (N'TAKE OWNERSHIP')) AS p ([permission])
        WHERE d.[type] IN ('R', 'A') AND d.[name] <> N'public' AND HAS_PERMS_BY_NAME(d.[name], CASE WHEN d.[type] = 'A' THEN N'APPLICATION ROLE' ELSE N'ROLE' END, p.[permission]) = 1
        UNION
        SELECT N'ownership of database role ' + d.[name]
        FROM sys.database_principals AS d
        WHERE d.[type] IN ('R', 'A') AND (d.[owning_principal_id] = DATABASE_PRINCIPAL_ID() OR IS_ROLEMEMBER(USER_NAME(d.[owning_principal_id])) = 1)
        UNION
        SELECT x.[permission_name] COLLATE DATABASE_DEFAULT + N' on schema ' + s.[name]
        FROM sys.schemas AS s
        CROSS APPLY sys.fn_my_permissions(QUOTENAME(s.[name]), N'SCHEMA') AS x
        WHERE s.[name] NOT IN (N'dbo', N'gcap', N'sys', N'INFORMATION_SCHEMA')
        UNION
        SELECT x.[permission_name] COLLATE DATABASE_DEFAULT + N' on ' + QUOTENAME(SCHEMA_NAME(o.[schema_id])) + N'.' + QUOTENAME(o.[name])
        FROM sys.objects AS o
        CROSS APPLY sys.fn_my_permissions(QUOTENAME(SCHEMA_NAME(o.[schema_id])) + N'.' + QUOTENAME(o.[name]), N'OBJECT') AS x
        WHERE SCHEMA_NAME(o.[schema_id]) NOT IN (N'dbo', N'gcap', N'sys', N'INFORMATION_SCHEMA') AND o.[parent_object_id] = 0
    ) AS r
    ORDER BY r.[right]
    FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'');
REVERT;
IF @publisherExcessRights IS NOT NULL
BEGIN
    DECLARE @publisherExcessRightsList nvarchar(1500) = LEFT(@publisherExcessRights, 1500);
    RAISERROR('ERROR: The database user geotabpublisher_client has rights the publisher refuses at start-up: %s. With them it could change the adapter''s tables or gcap, or act as another user. Remove them. Nothing was changed.', 16, 1, @publisherExcessRightsList);
    SET NOEXEC ON;
END
GO

-- Rights on the server the publisher refuses at start-up that its login may hold
-- already, checked as that login: any right on the server but CONNECT SQL and VIEW
-- ANY DATABASE, the two every login holds through the server role public; a
-- member of any fixed server role; IMPERSONATE, CONTROL or ALTER on another login.
-- Only where the user maps to a SQL Server or Windows login that the administrator
-- running this script can see and may act as (a member of sysadmin may); where
-- the user maps to a login it can't see or may not act as, or to a Windows group,
-- which can't be acted as, it prints that it didn't check them, and the
-- publisher's start-up check alone finds them. A user without a login has no
-- server rights. The user's own row tells whether it maps to a login: one that
-- authenticates at the server (1) or through Windows (3).
DECLARE @publisherMapsToLogin bit = (
    SELECT CASE WHEN u.[type] IN ('S', 'U', 'G') AND u.[authentication_type] IN (1, 3) THEN 1 ELSE 0 END
    FROM sys.database_principals AS u WHERE u.[name] = N'geotabpublisher_client');
DECLARE @publisherLogin sysname = (
    SELECT l.[name] FROM sys.database_principals AS u INNER JOIN sys.server_principals AS l ON l.[sid] = u.[sid]
    WHERE u.[name] = N'geotabpublisher_client' AND l.[type] IN ('S', 'U'));
DECLARE @publisherServerRights nvarchar(max) = NULL;
IF @publisherLogin IS NOT NULL AND HAS_PERMS_BY_NAME(@publisherLogin, N'LOGIN', N'IMPERSONATE') = 1
BEGIN
    EXECUTE AS LOGIN = @publisherLogin;
    SET @publisherServerRights = STUFF((
        SELECT N', ' + r.[right]
        FROM (
            SELECT x.[permission_name] COLLATE DATABASE_DEFAULT + N' on the server' AS [right]
            FROM sys.fn_my_permissions(NULL, N'SERVER') AS x
            WHERE x.[permission_name] NOT IN (N'CONNECT SQL', N'VIEW ANY DATABASE')
            UNION
            SELECT N'membership in the server role ' + s.[name] COLLATE DATABASE_DEFAULT
            FROM sys.server_principals AS s
            WHERE s.[type] = 'R' AND s.[is_fixed_role] = 1 AND IS_SRVROLEMEMBER(s.[name]) = 1
            UNION
            SELECT p.[permission] + N' on login ' + l.[name] COLLATE DATABASE_DEFAULT
            FROM sys.server_principals AS l
            CROSS JOIN (VALUES (N'IMPERSONATE'), (N'CONTROL'), (N'ALTER')) AS p ([permission])
            WHERE l.[type] IN ('S', 'U', 'G') AND l.[principal_id] <> SUSER_ID() AND HAS_PERMS_BY_NAME(l.[name], N'LOGIN', p.[permission]) = 1
        ) AS r
        ORDER BY r.[right]
        FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'');
    REVERT;
END
ELSE IF @publisherLogin IS NOT NULL
    PRINT N'The rights of the login ' + @publisherLogin + N' on the server were not checked: the login running this script may not act as it. The publisher checks them at every start.';
ELSE IF @publisherMapsToLogin = 1
    PRINT N'The rights on the server of the login that the database user geotabpublisher_client maps to were not checked: the login running this script can''t see it, or it is a Windows group, which can''t be acted as. The publisher checks them at every start.';
IF @publisherServerRights IS NOT NULL
BEGIN
    DECLARE @publisherServerRightsList nvarchar(1500) = LEFT(@publisherServerRights, 1500);
    RAISERROR('ERROR: The login of the database user geotabpublisher_client has rights the publisher refuses at start-up: %s. With them it could act as another login, or change the server. Remove them. Nothing was changed.', 16, 1, @publisherServerRightsList);
    SET NOEXEC ON;
END
GO
/*** [END] Part 1: Check Prerequisites ***/


/*** [START] Part 2: Create Schema ***/
-- Everything from here to the COMMIT in Part 8 runs in one transaction. With
-- XACT_ABORT ON, an error rolls it back, and the check after each step then stops
-- the rest of the script.
BEGIN TRANSACTION;
GO

CREATE SCHEMA [gcap] AUTHORIZATION [dbo];
GO

IF @@TRANCOUNT = 0
BEGIN
    RAISERROR('ERROR: Creating the schema gcap failed; see the error above. Nothing was changed.', 16, 1);
    SET NOEXEC ON;
END
GO
/*** [END] Part 2: Create Schema ***/


/*** [START] Part 3: Create Tables ***/
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: MiddlewareVersionInfo
-- gcap's version history. The newest row (the latest RecordCreationTimeUtc, then
-- the highest id) is the version.
CREATE TABLE [gcap].[MiddlewareVersionInfo] (
    [id] [bigint] IDENTITY(1,1) NOT NULL,
    [DatabaseVersion] [nvarchar](50) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [RecordCreationTimeUtc] [datetime2](7) NOT NULL,
    CONSTRAINT [PK_MiddlewareVersionInfo] PRIMARY KEY CLUSTERED ([id] ASC)
) ON [PRIMARY];


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: PublisherInstance
-- One row (id = 1): this database's identity as a source, and the state the
-- adapter's clear script resets.
CREATE TABLE [gcap].[PublisherInstance] (
    [id] [int] NOT NULL,
    [InstanceId] [uniqueidentifier] NOT NULL,
    [CreatedUtc] [datetime2](7) NOT NULL CONSTRAINT [DF_PublisherInstance_CreatedUtc] DEFAULT (SYSUTCDATETIME()),
    [DestinationId] [uniqueidentifier] NULL,
    [SourceName] [nvarchar](58) COLLATE SQL_Latin1_General_CP1_CS_AS NULL,
    [ClearFingerprintUtc] [datetime2](7) NULL,
    [PendingGeneration] [bigint] NULL,
    [PendingGenerationToken] [nchar](12) COLLATE SQL_Latin1_General_CP1_CS_AS NULL,
    [PendingGenerationReason] [nvarchar](30) COLLATE SQL_Latin1_General_CP1_CS_AS NULL,
    [ResetPending] [bit] NOT NULL CONSTRAINT [DF_PublisherInstance_ResetPending] DEFAULT (0),
    [LastResetUtc] [datetime2](7) NULL,
    [LastReexportRequestId] [nvarchar](100) COLLATE SQL_Latin1_General_CP1_CS_AS NULL,
    [LastAppliedLogNumber] [bigint] NULL,
    [RecordLastChangedUtc] [datetime2](7) NOT NULL,
    CONSTRAINT [PK_PublisherInstance] PRIMARY KEY CLUSTERED ([id] ASC),
    CONSTRAINT [CK_PublisherInstance_id] CHECK ([id] = 1)
) ON [PRIMARY];


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: BatchManifest
-- One row per batch the adapter commits, per stream; a queue the publisher
-- consumes in id order and purges.
CREATE TABLE [gcap].[BatchManifest] (
    [id] [bigint] IDENTITY(1,1) NOT NULL,
    [TableName] [nvarchar](100) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [ServiceId] [nvarchar](50) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [EntryKind] [smallint] NOT NULL,
    [FeedVersion] [bigint] NULL,
    [RecordCount] [int] NOT NULL,
    [StampMin] [datetime2](7) NOT NULL,
    [StampMax] [datetime2](7) NOT NULL,
    [BracketMin] [datetime2](7) NULL,
    [BracketMax] [datetime2](7) NULL,
    [KeyMin] [datetime2](7) NULL,
    [KeyMax] [datetime2](7) NULL,
    [LocatorKind] [smallint] NOT NULL,
    [Locator] [varbinary](max) NULL,
    [RecordCreationTimeUtc] [datetime2](7) NOT NULL CONSTRAINT [DF_BatchManifest_RecordCreationTimeUtc] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_BatchManifest] PRIMARY KEY CLUSTERED ([id] ASC)
) ON [PRIMARY];

CREATE NONCLUSTERED INDEX [IX_BatchManifest_TableName_ServiceId_id]
    ON [gcap].[BatchManifest] ([TableName] ASC, [ServiceId] ASC, [id] ASC) ON [PRIMARY];


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: PurgeSummary
-- What the adapter's safety net purged from the manifest before the publisher read
-- it, so the publisher can repair those batches.
CREATE TABLE [gcap].[PurgeSummary] (
    [id] [bigint] IDENTITY(1,1) NOT NULL,
    [TableName] [nvarchar](100) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [ServiceId] [nvarchar](50) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [FirstManifestId] [bigint] NOT NULL,
    [LastManifestId] [bigint] NOT NULL,
    [BatchCount] [int] NOT NULL,
    [RecordCountTotal] [bigint] NOT NULL,
    [StampMin] [datetime2](7) NOT NULL,
    [StampMax] [datetime2](7) NOT NULL,
    [KeyMin] [datetime2](7) NULL,
    [KeyMax] [datetime2](7) NULL,
    [KeyRanges] [nvarchar](max) NULL,
    [RecordCreationTimeUtc] [datetime2](7) NOT NULL CONSTRAINT [DF_PurgeSummary_RecordCreationTimeUtc] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_PurgeSummary] PRIMARY KEY CLUSTERED ([id] ASC)
) ON [PRIMARY];


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: WriterStatus
-- One row per writer service per copy of the adapter that has publishing switched
-- on, with its heartbeat and its last announced tracking stamp.
CREATE TABLE [gcap].[WriterStatus] (
    [ServiceId] [nvarchar](50) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [MachineName] [nvarchar](100) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [AdapterVersion] [nvarchar](50) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [Enabled] [bit] NOT NULL,
    [StartedUtc] [datetime2](7) NOT NULL,
    [HeartbeatUtc] [datetime2](7) NOT NULL,
    [StoppedUtc] [datetime2](7) NULL,
    [LastTrackingUtc] [datetime2](7) NULL,
    [RecordLastChangedUtc] [datetime2](7) NOT NULL,
    CONSTRAINT [PK_WriterStatus] PRIMARY KEY CLUSTERED ([ServiceId] ASC, [MachineName] ASC)
) ON [PRIMARY];


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: MaintenanceRequest
-- One row (id = 1): the adapter's request that the publisher pause while database
-- maintenance runs. State: 0 idle or released, 1 requested.
CREATE TABLE [gcap].[MaintenanceRequest] (
    [id] [int] NOT NULL,
    [RequestId] [uniqueidentifier] NULL,
    [Operation] [nvarchar](20) COLLATE SQL_Latin1_General_CP1_CS_AS NULL,
    [State] [smallint] NOT NULL,
    [MachineName] [nvarchar](100) COLLATE SQL_Latin1_General_CP1_CS_AS NULL,
    [RequestedUtc] [datetime2](7) NULL,
    [RefreshedUtc] [datetime2](7) NULL,
    CONSTRAINT [PK_MaintenanceRequest] PRIMARY KEY CLUSTERED ([id] ASC),
    CONSTRAINT [CK_MaintenanceRequest_id] CHECK ([id] = 1)
) ON [PRIMARY];


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: PublisherLease
-- One row (id = 1): the running publisher's lease and heartbeat, and its
-- acknowledgement of the adapter's maintenance request.
CREATE TABLE [gcap].[PublisherLease] (
    [id] [int] NOT NULL,
    [LeaseId] [uniqueidentifier] NULL,
    [MachineName] [nvarchar](100) COLLATE SQL_Latin1_General_CP1_CS_AS NULL,
    [ProcessId] [int] NULL,
    [PublisherVersion] [nvarchar](50) COLLATE SQL_Latin1_General_CP1_CS_AS NULL,
    [StartedUtc] [datetime2](7) NULL,
    [HeartbeatUtc] [datetime2](7) NULL,
    [AckRequestId] [uniqueidentifier] NULL,
    [AckRefreshedUtc] [datetime2](7) NULL,
    [AckUtc] [datetime2](7) NULL,
    [AckOverdueUtc] [datetime2](7) NULL,
    CONSTRAINT [PK_PublisherLease] PRIMARY KEY CLUSTERED ([id] ASC),
    CONSTRAINT [CK_PublisherLease_id] CHECK ([id] = 1)
) ON [PRIMARY];


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: StreamProgress
-- Each stream's cursor: the highest manifest id the publisher has consumed.
CREATE TABLE [gcap].[StreamProgress] (
    [TableName] [nvarchar](100) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [ServiceId] [nvarchar](50) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [LastConsumedId] [bigint] NOT NULL CONSTRAINT [DF_StreamProgress_LastConsumedId] DEFAULT (0),
    [RecordLastChangedUtc] [datetime2](7) NOT NULL,
    CONSTRAINT [PK_StreamProgress] PRIMARY KEY CLUSTERED ([TableName] ASC, [ServiceId] ASC)
) ON [PRIMARY];


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: PublishedTable
-- Which tables the publisher publishes, and since when.
CREATE TABLE [gcap].[PublishedTable] (
    [TableName] [nvarchar](100) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [Enabled] [bit] NOT NULL,
    [EnabledChangedUtc] [datetime2](7) NOT NULL,
    [SkippedKeyMin] [datetime2](7) NULL,
    [LastSnapshotStartedUtc] [datetime2](7) NULL,
    [RecordLastChangedUtc] [datetime2](7) NOT NULL,
    CONSTRAINT [PK_PublishedTable] PRIMARY KEY CLUSTERED ([TableName] ASC)
) ON [PRIMARY];


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: ExportRun
-- Exports, snapshots and repairs. Kind: 1 export, 2 snapshot, 3 repair. State:
-- 0 registered, 1 running, 2 done, 3 abandoned. An export holds retirement from
-- NextPeriodStart, so it may never be null for one. GapDetail is a repair's: the
-- loss it recovers, as JSON, for the gap event its first read logs.
CREATE TABLE [gcap].[ExportRun] (
    [TableName] [nvarchar](100) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [RunNumber] [int] NOT NULL,
    [Kind] [smallint] NOT NULL,
    [Reason] [nvarchar](30) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [RequestId] [nvarchar](100) COLLATE SQL_Latin1_General_CP1_CS_AS NULL,
    [Generation] [bigint] NOT NULL,
    [PositionTag] [bigint] NOT NULL,
    [CutoffFrom] [datetime2](7) NULL,
    [KeyMin] [datetime2](7) NULL,
    [KeyMax] [datetime2](7) NULL,
    [StampMin] [datetime2](7) NULL,
    [StampMax] [datetime2](7) NULL,
    [NextPeriodStart] [datetime2](7) NULL,
    [ResumeAfter] [nvarchar](max) NULL,
    [NextChunkNumber] [int] NOT NULL,
    [RecordsWritten] [bigint] NOT NULL,
    [State] [smallint] NOT NULL,
    [RegisteredUtc] [datetime2](7) NOT NULL,
    [CompletedUtc] [datetime2](7) NULL,
    [GapDetail] [nvarchar](max) NULL,
    CONSTRAINT [PK_ExportRun] PRIMARY KEY CLUSTERED ([TableName] ASC, [RunNumber] ASC),
    CONSTRAINT [CK_ExportRun_NextPeriodStart] CHECK ([Kind] <> 1 OR [NextPeriodStart] IS NOT NULL)
) ON [PRIMARY];


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: PendingCycle
-- At most one row: a publishing cycle whose files are being written.
CREATE TABLE [gcap].[PendingCycle] (
    [CycleNumber] [bigint] NOT NULL,
    [CycleId] [uniqueidentifier] NOT NULL,
    [LogNumber] [bigint] NOT NULL,
    [Generation] [bigint] NOT NULL,
    [GenerationToken] [nchar](12) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [ExpectedMarkerVersion] [nvarchar](200) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [Effects] [nvarchar](max) NOT NULL,
    [LogEvents] [nvarchar](max) NOT NULL,
    [CreatedUtc] [datetime2](7) NOT NULL CONSTRAINT [DF_PendingCycle_CreatedUtc] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_PendingCycle] PRIMARY KEY CLUSTERED ([CycleNumber] ASC)
) ON [PRIMARY];


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: PendingFile
-- The files of the pending cycle. FileRole: 1 data, 2 log. OutputKind: 1 stream,
-- 2 export, 3 snapshot, 4 repair (null for a log file). State: 1 recorded,
-- 2 written.
CREATE TABLE [gcap].[PendingFile] (
    [id] [bigint] IDENTITY(1,1) NOT NULL,
    [CycleNumber] [bigint] NOT NULL,
    [FileRole] [smallint] NOT NULL,
    [FilePath] [nvarchar](400) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [TableName] [nvarchar](100) COLLATE SQL_Latin1_General_CP1_CS_AS NULL,
    [OutputKind] [smallint] NULL,
    [StreamServiceId] [nvarchar](50) COLLATE SQL_Latin1_General_CP1_CS_AS NULL,
    [PositionFirst] [bigint] NULL,
    [PositionLast] [bigint] NULL,
    [RunNumber] [int] NULL,
    [ChunkNumber] [int] NULL,
    [PartNumber] [int] NULL,
    [KeyFrom] [datetime2](7) NULL,
    [KeyTo] [datetime2](7) NULL,
    [ReadBounds] [nvarchar](max) NULL,
    [RecordCount] [bigint] NOT NULL,
    [ByteSize] [bigint] NOT NULL,
    [Sha256] [nchar](64) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [Md5] [nchar](32) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [State] [smallint] NOT NULL,
    [RecordCreationTimeUtc] [datetime2](7) NOT NULL CONSTRAINT [DF_PendingFile_RecordCreationTimeUtc] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_PendingFile] PRIMARY KEY CLUSTERED ([id] ASC)
) ON [PRIMARY];


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: WriterGap
-- A tracking row whose stamp moved while no copy of the adapter with publishing
-- switched on announced it: batches the manifest may not hold, for the publisher
-- to repair.
CREATE TABLE [gcap].[WriterGap] (
    [id] [bigint] IDENTITY(1,1) NOT NULL,
    [ServiceId] [nvarchar](50) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [TableName] [nvarchar](100) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [MachineName] [nvarchar](100) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL,
    [AnnouncedUtc] [datetime2](7) NULL,
    [UnannouncedUtc] [datetime2](7) NOT NULL,
    [RecordCreationTimeUtc] [datetime2](7) NOT NULL CONSTRAINT [DF_WriterGap_RecordCreationTimeUtc] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_WriterGap] PRIMARY KEY CLUSTERED ([id] ASC)
) ON [PRIMARY];
GO

IF @@TRANCOUNT = 0
BEGIN
    RAISERROR('ERROR: Creating the gcap tables failed; see the error above. Nothing was changed.', 16, 1);
    SET NOEXEC ON;
END
GO
/*** [END] Part 3: Create Tables ***/


/*** [START] Part 4: Create Views ***/
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create View: RetirementHold
-- The adapter's partition retirement utilities read this view, so its name and
-- columns change only together with them. One row per table and reason; a
-- utility keeps every partition of a table from that table's lowest HoldFrom on.
-- A missing bound holds from the earliest possible time, so the view fails closed.
CREATE VIEW [gcap].[RetirementHold]
AS
SELECT m.[TableName], MIN(m.[KeyMin]) AS [HoldFrom],
       CAST(N'unpublished batches' AS nvarchar(100)) COLLATE SQL_Latin1_General_CP1_CS_AS AS [Reason]
FROM [gcap].[BatchManifest] m
LEFT JOIN [gcap].[StreamProgress] p ON p.[TableName] = m.[TableName] AND p.[ServiceId] = m.[ServiceId]
WHERE m.[KeyMin] IS NOT NULL AND m.[id] > COALESCE(p.[LastConsumedId], 0)
GROUP BY m.[TableName]
UNION ALL
SELECT [TableName], MIN([KeyMin]),
       CAST(N'purged batches awaiting repair' AS nvarchar(100)) COLLATE SQL_Latin1_General_CP1_CS_AS
FROM [gcap].[PurgeSummary]
WHERE [KeyMin] IS NOT NULL
GROUP BY [TableName]
UNION ALL
SELECT [TableName], CAST('0001-01-01' AS datetime2(7)),
       CAST(N'writer gap awaiting repair' AS nvarchar(100)) COLLATE SQL_Latin1_General_CP1_CS_AS
FROM [gcap].[WriterGap]
GROUP BY [TableName]
UNION ALL
SELECT [TableName], MIN(COALESCE([NextPeriodStart], [KeyMin], CAST('0001-01-01' AS datetime2(7)))),
       CAST(CASE WHEN [Kind] = 1 THEN N'export in progress' ELSE N'repair in progress' END AS nvarchar(100)) COLLATE SQL_Latin1_General_CP1_CS_AS
FROM [gcap].[ExportRun]
WHERE [State] IN (0, 1) AND [Kind] IN (1, 3)
GROUP BY [TableName], [Kind];
GO

IF @@TRANCOUNT = 0
BEGIN
    RAISERROR('ERROR: Creating the view gcap.RetirementHold failed; see the error above. Nothing was changed.', 16, 1);
    SET NOEXEC ON;
END
GO
/*** [END] Part 4: Create Views ***/


/*** [START] Part 5: Create Stored Procedures ***/
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Procedure: spResetForAdapterClear
-- The adapter's clear script calls this procedure, inside its own transaction, so
-- its name and behaviour change only together with that script. It refuses with
-- THROW while the publisher holds its lease (a heartbeat within 10 minutes);
-- otherwise it empties the publisher's progress and the adapter's records in gcap,
-- and marks the reset for the publisher, which starts a new generation at its next
-- start. It keeps the pending cycle, the table switches, the source's identity and
-- the version rows.
CREATE PROCEDURE [gcap].[spResetForAdapterClear]
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @nowUtc datetime2(7) = SYSUTCDATETIME();
    DECLARE @leaseHeartbeatUtc datetime2(7);
    DECLARE @ownTransaction bit = 0;

    -- Join the caller's transaction, or open one when called on its own.
    IF @@TRANCOUNT = 0
    BEGIN
        BEGIN TRANSACTION;
        SET @ownTransaction = 1;
    END

    -- Lock the lease first, so a publisher can't take it between this check and the deletes.
    SELECT @leaseHeartbeatUtc = [HeartbeatUtc]
    FROM [gcap].[PublisherLease] WITH (UPDLOCK, HOLDLOCK)
    WHERE [id] = 1;

    IF @leaseHeartbeatUtc IS NOT NULL AND @leaseHeartbeatUtc > DATEADD(MINUTE, -10, @nowUtc)
        THROW 50000, N'The Cloud Analytics Publisher holds its lease (renewed within the last 10 minutes). Stop the publisher before clearing the adapter database.', 1;

    DELETE FROM [gcap].[BatchManifest];
    DELETE FROM [gcap].[PurgeSummary];
    DELETE FROM [gcap].[StreamProgress];
    DELETE FROM [gcap].[ExportRun];
    DELETE FROM [gcap].[WriterStatus];
    DELETE FROM [gcap].[WriterGap];

    UPDATE [gcap].[MaintenanceRequest]
    SET [RequestId] = NULL,
        [Operation] = NULL,
        [State] = 0,
        [MachineName] = NULL,
        [RequestedUtc] = NULL,
        [RefreshedUtc] = NULL
    WHERE [id] = 1;

    -- The clear empties MyGeotabVersionInfo2 legitimately, so its fingerprint goes too.
    UPDATE [gcap].[PublisherInstance]
    SET [ClearFingerprintUtc] = NULL,
        [ResetPending] = 1,
        [LastResetUtc] = @nowUtc,
        [RecordLastChangedUtc] = @nowUtc
    WHERE [id] = 1;

    IF @ownTransaction = 1
        COMMIT TRANSACTION;
END
GO

IF @@TRANCOUNT = 0
BEGIN
    RAISERROR('ERROR: Creating the procedure gcap.spResetForAdapterClear failed; see the error above. Nothing was changed.', 16, 1);
    SET NOEXEC ON;
END
GO
/*** [END] Part 5: Create Stored Procedures ***/


/*** [START] Part 6: Check Objects ***/
-- A batch that fails to compile leaves the transaction open, so check that every
-- object exists before anything is committed.
IF @@TRANCOUNT = 0
    OR OBJECT_ID(N'[gcap].[MiddlewareVersionInfo]', N'U') IS NULL
    OR OBJECT_ID(N'[gcap].[PublisherInstance]', N'U') IS NULL
    OR OBJECT_ID(N'[gcap].[BatchManifest]', N'U') IS NULL
    OR OBJECT_ID(N'[gcap].[PurgeSummary]', N'U') IS NULL
    OR OBJECT_ID(N'[gcap].[WriterStatus]', N'U') IS NULL
    OR OBJECT_ID(N'[gcap].[MaintenanceRequest]', N'U') IS NULL
    OR OBJECT_ID(N'[gcap].[PublisherLease]', N'U') IS NULL
    OR OBJECT_ID(N'[gcap].[StreamProgress]', N'U') IS NULL
    OR OBJECT_ID(N'[gcap].[PublishedTable]', N'U') IS NULL
    OR OBJECT_ID(N'[gcap].[ExportRun]', N'U') IS NULL
    OR OBJECT_ID(N'[gcap].[PendingCycle]', N'U') IS NULL
    OR OBJECT_ID(N'[gcap].[PendingFile]', N'U') IS NULL
    OR OBJECT_ID(N'[gcap].[WriterGap]', N'U') IS NULL
    OR OBJECT_ID(N'[gcap].[RetirementHold]', N'V') IS NULL
    OR OBJECT_ID(N'[gcap].[spResetForAdapterClear]', N'P') IS NULL
BEGIN
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    RAISERROR('ERROR: gcap was not fully created; see the errors above. Nothing was changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
GO
/*** [END] Part 6: Check Objects ***/


/*** [START] Part 7: Grant Permissions, Seed the One-Row Tables, and Update the Database Version ***/
-- The publisher reads the adapter's schema, and only reads it. SELECT on the schema
-- covers tables later releases add; VIEW DEFINITION lets the publisher's start-up
-- check read procedure metadata, and reveals no data.
GRANT SELECT ON SCHEMA::[dbo] TO [geotabpublisher_client];
GRANT VIEW DEFINITION ON SCHEMA::[dbo] TO [geotabpublisher_client];

-- The publisher's row rights on its own tables in gcap, from its statements, and
-- nothing more: no right on the schema, and none on the reset procedure, which
-- members of db_owner (the adapter's user among them) and sysadmins run.
GRANT SELECT ON [gcap].[MiddlewareVersionInfo] TO [geotabpublisher_client];
GRANT SELECT, UPDATE ON [gcap].[PublisherInstance] TO [geotabpublisher_client];
GRANT SELECT, DELETE ON [gcap].[BatchManifest] TO [geotabpublisher_client];
GRANT SELECT, DELETE ON [gcap].[PurgeSummary] TO [geotabpublisher_client];
GRANT SELECT, DELETE ON [gcap].[WriterStatus] TO [geotabpublisher_client];
GRANT SELECT ON [gcap].[MaintenanceRequest] TO [geotabpublisher_client];
GRANT SELECT, UPDATE ON [gcap].[PublisherLease] TO [geotabpublisher_client];
GRANT SELECT, INSERT, UPDATE ON [gcap].[StreamProgress] TO [geotabpublisher_client];
GRANT SELECT, INSERT, UPDATE ON [gcap].[PublishedTable] TO [geotabpublisher_client];
GRANT SELECT, INSERT, UPDATE ON [gcap].[ExportRun] TO [geotabpublisher_client];
GRANT SELECT, INSERT, DELETE ON [gcap].[PendingCycle] TO [geotabpublisher_client];
GRANT SELECT, INSERT, UPDATE, DELETE ON [gcap].[PendingFile] TO [geotabpublisher_client];
GRANT SELECT, DELETE ON [gcap].[WriterGap] TO [geotabpublisher_client];

INSERT INTO [gcap].[PublisherInstance] ([id], [InstanceId], [CreatedUtc], [ResetPending], [RecordLastChangedUtc])
VALUES (1, NEWID(), SYSUTCDATETIME(), 0, SYSUTCDATETIME());

INSERT INTO [gcap].[MaintenanceRequest] ([id], [State])
VALUES (1, 0);

INSERT INTO [gcap].[PublisherLease] ([id])
VALUES (1);

-- Insert a record into the MiddlewareVersionInfo table to reflect the current
-- database version.
INSERT INTO [gcap].[MiddlewareVersionInfo] ([DatabaseVersion], [RecordCreationTimeUtc])
VALUES (N'5.3.0.0', SYSUTCDATETIME());
GO
/*** [END] Part 7: Grant Permissions, Seed the One-Row Tables, and Update the Database Version ***/


/*** [START] Part 8: Check Ownership and the Publisher's Rights, and Commit ***/
-- Before anything is committed: dbo owns gcap, and the publisher's user can't
-- change any object in it or run the reset procedure, which runs with its owner's
-- rights. The objects are listed first, as the administrator, so that the check
-- made as the publisher's user covers those it can't see.
DECLARE @gcapObjects TABLE ([name] sysname NOT NULL);
INSERT INTO @gcapObjects ([name])
SELECT o.[name] FROM sys.objects AS o WHERE o.[schema_id] = SCHEMA_ID(N'gcap') AND o.[parent_object_id] = 0;

EXECUTE AS USER = N'geotabpublisher_client';
DECLARE @publisherCanChangeGcap bit = CASE
    WHEN HAS_PERMS_BY_NAME(N'gcap', N'SCHEMA', N'ALTER') = 1
      OR HAS_PERMS_BY_NAME(N'gcap', N'SCHEMA', N'CONTROL') = 1
      OR HAS_PERMS_BY_NAME(N'gcap', N'SCHEMA', N'TAKE OWNERSHIP') = 1
      OR EXISTS (SELECT 1 FROM @gcapObjects AS g WHERE HAS_PERMS_BY_NAME(N'[gcap].' + QUOTENAME(g.[name]), N'OBJECT', N'ALTER') = 1)
      OR HAS_PERMS_BY_NAME(N'[gcap].[spResetForAdapterClear]', N'OBJECT', N'EXECUTE') = 1
    THEN 1 ELSE 0 END;
REVERT;

IF @@TRANCOUNT = 0
    OR (SELECT s.[principal_id] FROM sys.schemas AS s WHERE s.[name] = N'gcap') <> USER_ID(N'dbo')
    OR @publisherCanChangeGcap = 1
BEGIN
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    RAISERROR('ERROR: gcap is not owned by dbo, or the database user geotabpublisher_client could change an object in gcap or run gcap.spResetForAdapterClear; see any errors above. Nothing was changed.', 16, 1);
    SET NOEXEC ON;
END
GO

COMMIT TRANSACTION;
GO
/*** [END] Part 8: Check Ownership and the Publisher's Rights, and Commit ***/

/*** [START] Restore execution state (no-op on a successful run) ***/
SET NOEXEC OFF;
GO
/*** [END] Restore execution state ***/
