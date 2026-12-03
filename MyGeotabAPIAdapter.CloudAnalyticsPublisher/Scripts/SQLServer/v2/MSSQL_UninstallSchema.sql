-- ================================================================================
-- DATABASE TYPE: SQL Server
--
-- NOTES:
--   1: This script removes the Cloud Analytics Publisher's schema, "gcap", with
--      everything in it, from the MyGeotab API Adapter's database, together with the
--      publisher's read access to the adapter's schema. It changes nothing else.
--   2: Before running it, switch publishing off in every copy of the adapter and
--      restart each one, then stop the publisher. The script refuses, changing
--      nothing, while the publisher holds its lease, or while a copy of the adapter
--      that has publishing switched on shows a heartbeat within the last 10 minutes
--      (a copy that stopped cleanly doesn't count).
--   3: Be sure to alter the "USE [geotabadapterdb]" statement below if you have
--      changed the database name to something else. Run the script as an
--      administrator, with sqlcmd -b.
--   4: It doesn't drop the database user or the login geotabpublisher_client. Drop
--      them afterwards, as the publisher's README describes.
--   5: The script runs in one transaction, so a failure leaves nothing changed.
-- ================================================================================

USE [geotabadapterdb]
GO

SET NOCOUNT ON
GO
SET XACT_ABORT ON
GO

/*** [START] Part 1: Check ***/
IF SCHEMA_ID(N'gcap') IS NULL
BEGIN
    RAISERROR('ERROR: This database has no gcap schema, so there is nothing to uninstall. Nothing was changed.', 16, 1);
    SET NOEXEC ON;
END
GO

-- Everything from here to the COMMIT in Part 2 runs in one transaction.
BEGIN TRANSACTION;
GO

DECLARE @nowUtc datetime2(7) = SYSUTCDATETIME();
DECLARE @rows int;
DECLARE @liveMachines nvarchar(2000); -- RAISERROR takes no max type

-- Hold both tables until the end, so no heartbeat lands between these checks and the drop.
SELECT @rows = COUNT(*) FROM [gcap].[PublisherLease] WITH (TABLOCKX, HOLDLOCK);
SELECT @rows = COUNT(*) FROM [gcap].[WriterStatus] WITH (TABLOCKX, HOLDLOCK);

SELECT @liveMachines = STRING_AGG(m.[MachineName], N', ') WITHIN GROUP (ORDER BY m.[MachineName])
FROM (
    SELECT DISTINCT [MachineName]
    FROM [gcap].[WriterStatus]
    WHERE [StoppedUtc] IS NULL AND [HeartbeatUtc] > DATEADD(MINUTE, -10, @nowUtc)
) m;

IF EXISTS (SELECT 1 FROM [gcap].[PublisherLease]
           WHERE [HeartbeatUtc] IS NOT NULL AND [HeartbeatUtc] > DATEADD(MINUTE, -10, @nowUtc))
BEGIN
    ROLLBACK TRANSACTION;
    RAISERROR('ERROR: The Cloud Analytics Publisher holds its lease (renewed within the last 10 minutes). Stop the publisher, then run this script again. Nothing was changed.', 16, 1);
    SET NOEXEC ON;
END
ELSE IF @liveMachines IS NOT NULL
BEGIN
    ROLLBACK TRANSACTION;
    RAISERROR('ERROR: A copy of the adapter with publishing switched on shows a heartbeat within the last 10 minutes (on %s). Switch publishing off in every copy and restart it, then run this script again. Nothing was changed.', 16, 1, @liveMachines);
    SET NOEXEC ON;
END
GO
/*** [END] Part 1: Check ***/


/*** [START] Part 2: Revoke and Drop ***/
-- The publisher's read access to the adapter's schema goes too.
IF DATABASE_PRINCIPAL_ID(N'geotabpublisher_client') IS NOT NULL
BEGIN
    REVOKE SELECT ON SCHEMA::[dbo] FROM [geotabpublisher_client];
    REVOKE VIEW DEFINITION ON SCHEMA::[dbo] FROM [geotabpublisher_client];
END

DROP VIEW IF EXISTS [gcap].[RetirementHold];
DROP PROCEDURE IF EXISTS [gcap].[spResetForAdapterClear];
DROP TABLE IF EXISTS [gcap].[MiddlewareVersionInfo];
DROP TABLE IF EXISTS [gcap].[PublisherInstance];
DROP TABLE IF EXISTS [gcap].[BatchManifest];
DROP TABLE IF EXISTS [gcap].[PurgeSummary];
DROP TABLE IF EXISTS [gcap].[WriterStatus];
DROP TABLE IF EXISTS [gcap].[MaintenanceRequest];
DROP TABLE IF EXISTS [gcap].[PublisherLease];
DROP TABLE IF EXISTS [gcap].[StreamProgress];
DROP TABLE IF EXISTS [gcap].[PublishedTable];
DROP TABLE IF EXISTS [gcap].[ExportRun];
DROP TABLE IF EXISTS [gcap].[PendingCycle];
DROP TABLE IF EXISTS [gcap].[PendingFile];
DROP TABLE IF EXISTS [gcap].[WriterGap];

-- Fails, and with XACT_ABORT ON rolls everything back, if anything else is left in
-- the schema.
DROP SCHEMA [gcap];

COMMIT TRANSACTION;
GO
/*** [END] Part 2: Revoke and Drop ***/

/*** [START] Restore execution state (no-op on a successful run) ***/
SET NOEXEC OFF;
GO
/*** [END] Restore execution state ***/
