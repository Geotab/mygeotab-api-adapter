-- ================================================================================
-- DATABASE TYPE: SQL Server
--
-- DESCRIPTION:
--   The purpose of this script is to upgrade the Geotab DIG Adapter database
--   from version 5.2.0.0 to version 5.3.0.0.
--
--   Changes - Database Maintenance:
--   1. vwStatsForLevel1DigMaintenance, which Level 1 maintenance reads, takes each
--      statistics object's modification counter from the new function
--      fnStatsForLevel1DigMaintenance, which calls sys.dm_db_stats_properties once
--      per statement, and only for the statistics objects of gda tables. The view
--      made every call in one statement, and could make one for every statistics
--      object in the database before applying the gda filter. Each call on a
--      partitioned table's statistics holds memory in proportion to the table's
--      partition count until its statement ends, so on a database with many
--      partitions, or one shared with the MyGeotab API Adapter, reading the view
--      could exhaust SQL Server's memory (error 701). The rows the view returns
--      are unchanged.
--
--   Changes - Device Provisioning:
--   2. Q_ProvisionDevices gains the nullable column ProvisioningRequestSentUtc
--      and the filtered index IX_Q_ProvisionDevices_RequestSent. The adapter sets
--      the column immediately before each provisioning request it sends, and
--      clears it when MyAdmin rejects the request before processing it.
--   3. spClaimQProvisionDevicesBatch never claims a record whose
--      ProvisioningRequestSentUtc is set: its request may have reached MyAdmin,
--      which may already have provisioned, and billed, the device. Once that
--      time is older than the stale threshold, the record is moved to
--      Q_ProvisionDevicesFail with a reason saying so. Before, such a record was
--      claimed again once its claim was stale, and the device provisioned a
--      second time.
--
--   Changes - Database Maintenance (Level 2):
--   4. vwStatsForLevel2DigMaintenance, which Level 2 maintenance reads, leaves out
--      XML and spatial indexes, and indexes other than columnstore indexes that
--      don't allow page locks (ALLOW_PAGE_LOCKS = OFF). The adapter can't rebuild
--      or reorganize an XML or spatial index one partition at a time (error 7731),
--      or reorganize an index without page locks (error 1943), and one such failed
--      statement failed the whole Level 2 run; it now leaves them alone. The rows
--      the view returns for other indexes are unchanged.
--
--   Changes - Invalid Record Retrieval:
--   5. DIGInvalidRecordsCursor.NextResultKey, which holds the cursor of the invalid
--      record retrieval, is widened from int to bigint, with its default of 0
--      (DF_DIGInvalidRecordsCursor_NextResultKey) and NOT NULL kept. The Data Intake
--      Gateway declares its cursor as a 64-bit integer, and an answer carrying a key
--      above 2,147,483,647 could not be read by the adapter, so retrieval stopped at
--      that key. The stored value is kept. The change is made in one transaction:
--      the default constraint is dropped, the column widened and the constraint
--      added again, so that a failure leaves the column as it was, with its default.
--      It takes the table's exclusive lock, which for a one-row table is brief; stop
--      the adapter first, as for any upgrade.
--
-- NOTES:
--   1: This script cannot be run against any database version other than that
--      specified above.
--   2: Be sure to alter the "USE [geotabadapterdb]" statement below if you have
--      changed the database name to something else.
--   3: Fresh installations should use MSSQL_CumulativeSchemaCreation.sql instead of
--      running MSSQL_5.0.0.0_InitialSchemaCreation.sql followed by the upgrade
--      scripts.
--   4: The user running this script needs the CREATE FUNCTION and CREATE VIEW
--      permissions in the database, the ALTER permission on the gda schema, and
--      SELECT and INSERT on gda.MiddlewareVersionInfo, as a member of db_owner
--      has. db_ddladmin alone is not enough: it cannot read or record the
--      database version. The ALTER permission on the gda schema also covers the
--      changes to gda.Q_ProvisionDevices (ALTER TABLE and CREATE INDEX), to
--      gda.DIGInvalidRecordsCursor (ALTER TABLE) and to
--      gda.spClaimQProvisionDevicesBatch (CREATE OR ALTER of the existing
--      procedure); no CREATE PROCEDURE permission is needed.
-- ================================================================================

USE [geotabadapterdb]
GO


/*** [START] Part 1 of 3: Database Version Validation Below ***/
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

DECLARE @RequiredStartingDatabaseVersion VARCHAR(50) = '5.2.0.0';
DECLARE @ActualStartingDatabaseVersion VARCHAR(50);

-- The latest row, ordered as the adapter's own version check orders it.
SELECT TOP 1 @ActualStartingDatabaseVersion = [DatabaseVersion]
FROM [gda].[MiddlewareVersionInfo]
ORDER BY [RecordCreationTimeUtc] DESC, [id] DESC;

IF @ActualStartingDatabaseVersion IS NULL
BEGIN
    RAISERROR('ERROR: No row was found in the gda.MiddlewareVersionInfo table. This script can only be run against a Geotab DIG Adapter database of version %s.', 16, 1, @RequiredStartingDatabaseVersion);
    SET NOEXEC ON;
END

IF @ActualStartingDatabaseVersion <> @RequiredStartingDatabaseVersion
BEGIN
    RAISERROR('ERROR: The current Geotab DIG Adapter database version is %s, but this script can only be run against a database of version %s.', 16, 1, @ActualStartingDatabaseVersion, @RequiredStartingDatabaseVersion);
    SET NOEXEC ON;
END
GO
/*** [END] Part 1 of 3: Database Version Validation Above ***/



/*** [START] Part 2 of 3: Database Upgrades Below ***/

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Function: fnStatsForLevel1DigMaintenance
-- Update View: vwStatsForLevel1DigMaintenance
--
-- Change 1. The function's batch and the view's batch below are kept identical to
-- their definitions in MSSQL_CumulativeSchemaCreation.sql, including the comment
-- lines before CREATE, which SQL Server stores as part of each definition; only
-- CREATE becomes CREATE OR ALTER. SQL Server stores CREATE OR ALTER as CREATE
-- followed by spaces, and the release-verification fingerprint compares routine
-- and view definitions with whitespace runs collapsed, so an upgraded database
-- matches a freshly installed one. CREATE OR ALTER replaces the view in a single
-- statement and keeps its permissions: if that statement fails, the 5.2.0.0 view is
-- left in place, where a DROP followed by a CREATE could leave no view at all.
--
-- These batches are not one transaction. A check after the function stops the run
-- before the view is changed unless the function is in place, and a check after the
-- view stops it before the database version is changed unless both are.
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO
-- ==========================================================================================
-- Description:
--   The modification counter and last update time of each statistics object on a gda
--   table, one row per statistics object, for vwStatsForLevel1DigMaintenance.
--
--   sys.dm_db_stats_properties is called once per statement, in a loop, rather than for
--   every statistics object in a single query. Each call on a partitioned table's
--   statistics holds execution memory in proportion to the table's partition count until
--   its statement ends, so one query making every call holds that memory for all of them
--   at once, which on a database with many partitions can exhaust SQL Server's memory.
--   Here each call's memory is released when its own statement ends.
--
--   Only the statistics objects of gda tables are read, so in a database shared with the
--   MyGeotab API Adapter its statistics objects are not read here.
--
--   A statistics object that has never been built returns a row whose
--   modification_counter and last_updated are NULL; one dropped while the function runs
--   returns no row.
-- ==========================================================================================
CREATE OR ALTER FUNCTION [gda].[fnStatsForLevel1DigMaintenance]()
RETURNS @mods TABLE ([object_id] int NOT NULL, [stats_id] int NOT NULL, [modification_counter] bigint NULL, [last_updated] datetime2(7) NULL)
AS
BEGIN
    DECLARE @stats TABLE ([n] int IDENTITY(1, 1) PRIMARY KEY, [object_id] int NOT NULL, [stats_id] int NOT NULL);
    INSERT INTO @stats ([object_id], [stats_id])
    SELECT st.[object_id], st.[stats_id]
    FROM sys.stats st
    INNER JOIN sys.tables tbl
		ON tbl.[object_id] = st.[object_id]
    INNER JOIN sys.schemas sch
		ON sch.[schema_id] = tbl.[schema_id]
    WHERE sch.[name] = 'gda';
    DECLARE @i int = 1, @last int = (SELECT MAX([n]) FROM @stats), @object_id int, @stats_id int;
    WHILE @i <= @last
    BEGIN
        SELECT @object_id = [object_id], @stats_id = [stats_id] FROM @stats WHERE [n] = @i;
        INSERT INTO @mods ([object_id], [stats_id], [modification_counter], [last_updated])
        SELECT @object_id, @stats_id, sp.[modification_counter], sp.[last_updated]
        FROM sys.dm_db_stats_properties(@object_id, @stats_id) sp;
        SET @i += 1;
    END;
    RETURN;
END;
GO

-- Stop before the view is changed unless fnStatsForLevel1DigMaintenance has its 5.3.0.0
-- definition. Without -b, if the batch above failed while an earlier version of the
-- function existed, the view below would otherwise be created over that earlier
-- version, still at version 5.2.0.0.
-- After this check, or the version check in Part 1, sets NOEXEC, sqlcmd still compiles
-- the view's batch below without running it; if the function is missing, that prints
-- "Invalid object name 'gda.fnStatsForLevel1DigMaintenance'" (Msg 208), which follows
-- from the first error and is not a second problem. The view is not changed.
IF OBJECT_ID(N'[gda].[fnStatsForLevel1DigMaintenance]', N'TF') IS NULL
OR CHARINDEX(N'FROM sys.dm_db_stats_properties(@object_id, @stats_id) sp', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[gda].[fnStatsForLevel1DigMaintenance]', N'TF')), N'')) = 0
BEGIN
    RAISERROR('ERROR: The function gda.fnStatsForLevel1DigMaintenance, which the Level 1 maintenance view gda.vwStatsForLevel1DigMaintenance reads, was not created with its 5.3.0.0 definition; see the error above. The view and the database version have not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO
-- ==========================================================================================
-- Description:
--   The gda tables that have had more than 1000 modifications since their statistics were
--   last updated, with those modifications as a PERCENTAGE (0..100) of the table's rows.
--   The adapter updates the statistics of a table whose percentage exceeds 10.
--
--   THE SAME THRESHOLDS ARE CONSTANTS IN THE ADAPTER (DigMaintenanceThresholds) AND THE TWO
--   MUST AGREE. This view decides which tables are offered and the adapter decides which of
--   those it acts on, so a disagreement between them does not fail: it silently maintains
--   nothing. A unit test reads this script and compares them.
--
--   Mirrors the MyGeotab API Adapter's [dbo].[vwStatsForLevel1DBMaintenance] as that view
--   stands from its version 5.2.0.0, which made the same two corrections:
--     1. It is scoped to its own schema - gda here, dbo there - so in a database the two
--        adapters share, each is offered only its own tables. Before, the API Adapter's view
--        had no schema predicate and offered gda tables too.
--     2. Each table's row count is taken from its heap or clustered index alone, and its
--        statistics are aggregated separately. Joining the per-index partition statistics
--        to the statistics objects BEFORE summing repeats every row count once per
--        statistics object, which multiplies the row count by the number of indexes times
--        the number of statistics and divides the percentage by the same factor.
--
--   The statistics' modification counters come from fnStatsForLevel1DigMaintenance, which
--   calls sys.dm_db_stats_properties once per statement, and only for the statistics
--   objects of gda tables. Before version 5.3.0.0 this view made every call in one
--   statement, and could make one for every statistics object in the database before
--   applying the gda filter. Each call on a partitioned table's statistics holds execution
--   memory in proportion to the table's partition count until its statement ends, so on a
--   database with many partitions, or one shared with the MyGeotab API Adapter, reading
--   the view could exhaust SQL Server's memory. The API Adapter's view made the same change
--   in its version 5.3.0.0.
-- ==========================================================================================
CREATE OR ALTER VIEW [gda].[vwStatsForLevel1DigMaintenance]
AS
WITH GdaTables AS (
    SELECT tbl.[object_id],
        sch.[name] AS SchemaName,
        tbl.[name] AS TableName
    FROM sys.tables tbl
    INNER JOIN sys.schemas sch
		ON tbl.[schema_id] = sch.[schema_id]
    WHERE sch.[name] = 'gda'
),
TableRows AS (
    SELECT gt.[object_id],
        SUM(CASE WHEN ps.[index_id] IN (0, 1) THEN ps.[row_count] ELSE 0 END) AS RecordCount,
        SUM(ps.[used_page_count] * 8) AS UsedSpaceKB,
        SUM(ps.[reserved_page_count] * 8) AS ReservedSpaceKB,
        (SUM(ps.[reserved_page_count]) - SUM(ps.[used_page_count])) * 8 AS FreeSpaceKB
    FROM GdaTables gt
    INNER JOIN sys.dm_db_partition_stats ps
		ON ps.[object_id] = gt.[object_id]
    GROUP BY gt.[object_id]
),
TableModifications AS (
    SELECT sm.[object_id],
        MAX(sm.[modification_counter]) AS ModsSinceLastStatsUpdate,
        MAX(sm.[last_updated]) AS LastStatsUpdate
    FROM [gda].[fnStatsForLevel1DigMaintenance]() sm
    GROUP BY sm.[object_id]
),
TableStats AS (
    SELECT gt.SchemaName,
        gt.TableName,
        tr.RecordCount,
        tr.UsedSpaceKB,
        tr.ReservedSpaceKB,
        tr.FreeSpaceKB,
        tm.ModsSinceLastStatsUpdate,
        tm.LastStatsUpdate
    FROM GdaTables gt
    INNER JOIN TableRows tr
		ON tr.[object_id] = gt.[object_id]
    INNER JOIN TableModifications tm
		ON tm.[object_id] = gt.[object_id]
)
SELECT
    ROW_NUMBER() OVER (ORDER BY ModsSinceLastStatsUpdate DESC) AS RowId,
    SchemaName,
    TableName,
    RecordCount,
    UsedSpaceKB,
    ReservedSpaceKB,
    FreeSpaceKB,
    ModsSinceLastStatsUpdate,
    CASE
        WHEN RecordCount > 0 THEN (CAST(ModsSinceLastStatsUpdate AS FLOAT) / RecordCount) * 100
        ELSE 0
    END AS PctModsSinceLastStatsUpdate,
    LastStatsUpdate
FROM TableStats
WHERE ModsSinceLastStatsUpdate > 1000;
GO

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update Table: Q_ProvisionDevices (new column ProvisioningRequestSentUtc and index
--               IX_Q_ProvisionDevices_RequestSent)
-- Update Stored Procedure: spClaimQProvisionDevicesBatch
--
-- Changes 2 and 3. The adapter marks a queued device as sent
-- (ProvisioningRequestSentUtc) immediately before each provisioning request it sends,
-- and clears the mark when MyAdmin rejects the request before processing it. The claim
-- procedure never claims a marked record, and moves one whose mark is stale to
-- Q_ProvisionDevicesFail, because MyAdmin may already have provisioned, and billed, the
-- device. See the procedure's comments.
--
-- Each step is guarded, so the script can be run again after a failure part-way
-- through: the column is added only if it is missing, and the index created only if it
-- is missing. Adding a nullable column without a default changes only the table's
-- metadata, whatever the queue's depth; building the index reads the queue once. The
-- column is the table's last, as in MSSQL_CumulativeSchemaCreation.sql.
--
-- The procedure's batch is kept identical to its definition in
-- MSSQL_CumulativeSchemaCreation.sql, including the comment lines before CREATE, as for
-- change 1; only CREATE becomes CREATE OR ALTER. CREATE OR ALTER keeps the procedure's
-- permissions, and if it fails, the 5.2.0.0 procedure is left in place. A check after the
-- column stops the run before the index is created unless the column exists, and a check
-- after the index stops it before the procedure is changed unless both exist.
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO
IF COL_LENGTH(N'gda.Q_ProvisionDevices', N'ProvisioningRequestSentUtc') IS NULL
    ALTER TABLE [gda].[Q_ProvisionDevices] ADD [ProvisioningRequestSentUtc] [datetime2](7) NULL;
GO

-- Stop before the index is created unless the column exists.
IF COL_LENGTH(N'gda.Q_ProvisionDevices', N'ProvisioningRequestSentUtc') IS NULL
BEGIN
    RAISERROR('ERROR: The column ProvisioningRequestSentUtc could not be added to gda.Q_ProvisionDevices; see the error above. Its index, the procedure gda.spClaimQProvisionDevicesBatch and the database version have not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
GO

-- After this check, or an earlier one, sets NOEXEC, sqlcmd still compiles the batch
-- below without running it; if the column is missing, that prints "Invalid column name
-- 'ProvisioningRequestSentUtc'" (Msg 207), which follows from the first error and is
-- not a second problem. The same holds for the procedure's batch.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_Q_ProvisionDevices_RequestSent' AND [object_id] = OBJECT_ID(N'gda.Q_ProvisionDevices'))
    CREATE NONCLUSTERED INDEX [IX_Q_ProvisionDevices_RequestSent]
    ON [gda].[Q_ProvisionDevices] ([id])
    WHERE ([ProvisioningRequestSentUtc] IS NOT NULL);
GO

-- Stop before the procedure is changed unless the column and the index both exist.
IF COL_LENGTH(N'gda.Q_ProvisionDevices', N'ProvisioningRequestSentUtc') IS NULL
OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_Q_ProvisionDevices_RequestSent' AND [object_id] = OBJECT_ID(N'gda.Q_ProvisionDevices'))
BEGIN
    RAISERROR('ERROR: The index IX_Q_ProvisionDevices_RequestSent could not be created on gda.Q_ProvisionDevices; see the error above. The procedure gda.spClaimQProvisionDevicesBatch and the database version have not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Stored Procedure: spClaimQProvisionDevicesBatch
-- Description:
--     Atomically claims and retrieves a batch of Q_ProvisionDevices records for processing.
--     Implements the "atomic pop" pattern to prevent duplicate processing in
--     multi-instance scenarios and to ensure crash recovery. Records that are "stale"
--     (stuck in progress beyond the threshold) are automatically reclaimed.
--
--     The claimed batch is identified by the OUTPUT of the claiming UPDATE, so the
--     rows returned are exactly the rows this call claimed. Before 5.2.0.0 the batch
--     was re-read from the queue filtered on the GETUTCDATE() value just written, and
--     two instances claiming inside one ~3.33 ms tick each received BOTH batches - so
--     the atomic pop was stated here but not delivered. See the note in the body.
--
--     A record marked as sent ([ProvisioningRequestSentUtc] is set) is never claimed:
--     its provisioning request may have reached MyAdmin, which carries a provisioning
--     through and bills it whether or not the adapter is still waiting. Once the mark
--     is older than the stale threshold, the record is moved to Q_ProvisionDevicesFail
--     with a reason saying so (since 5.3.0.0).
-- Parameters:
--   @BatchSize
--     Maximum number of records to claim in a single batch.
--   @StaleThresholdMinutes
--     Minutes after which an "in progress" record is considered stale and eligible for
--     reclaim, and after which a record marked as sent is moved to Q_ProvisionDevicesFail.
--   @MaxClaimAttempts
--     Claims a record may accumulate before it is treated as poison and moved to
--     Q_ProvisionDevicesFail. Optional; when NULL a record is reclaimed indefinitely, which
--     is the behaviour before 5.2.0.0.
-- Returns: The claimed Q_ProvisionDevices records, in RecordCreationTimeUtc, id order.
CREATE OR ALTER PROCEDURE [gda].[spClaimQProvisionDevicesBatch]
    @BatchSize INT,
    @StaleThresholdMinutes INT,
    @MaxClaimAttempts INT = NULL
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @ProcessingStartTimeUtc DATETIME2 = GETUTCDATE();
    DECLARE @StaleThreshold DATETIME2 = DATEADD(MINUTE, -@StaleThresholdMinutes, GETUTCDATE());

    -- Fail out rows whose provisioning request may have reached MyAdmin and whose result
    -- was never recorded. The adapter marks a row ([ProvisioningRequestSentUtc]), in a
    -- write committed on its own, immediately before each attempt it sends, and clears
    -- the mark when MyAdmin rejects the attempt before processing it; a recorded result
    -- deletes the row. So a marked row is one the adapter stopped or failed on after its
    -- request may have been sent - a stop whose grace period ended mid-request, a result
    -- that could not be written, a process that died. MyAdmin carries a provisioning
    -- through, and bills it, whether or not its client is still waiting, so claiming such
    -- a row would provision the device a second time: the claim below never takes a
    -- marked row, and once its mark is stale this statement moves it to the fail table,
    -- where an operator checks MyAdmin before queueing the device again. The reason
    -- carries the phrase "may already have provisioned (and billed) this device", which
    -- the adapter's other such failures carry too.
    --
    -- The MARK, not the claim, must be stale. One claim covers up to @BatchSize devices,
    -- sent one after another, so the device in flight may have been claimed long ago and
    -- marked seconds ago; testing the claim time would fail a request still in flight on
    -- another instance, whose own write of the result would then miss its row. The mark is
    -- always written after its claim, so a stale mark implies a stale claim, and a row an
    -- operator left at ProcessingStatus 1 with no claim time is not stranded.
    --
    -- It runs before every claim and is not tied to @MaxClaimAttempts. It is bounded by
    -- @BatchSize and takes READPAST, as the exhausted-row sweep below is and does, for the
    -- same reasons. The explicit [ProvisioningRequestSentUtc] IS NOT NULL is what lets the
    -- optimizer use the queue's filtered _RequestSent index, which holds only marked rows.
    --
    -- The reason is built with CONCAT, which treats NULL as empty, and the CASE for the
    -- account, so a missing ErpNo (NULL or empty, as the adapter treats it) never empties
    -- the reason. CONVERT style 120 gives yyyy-mm-dd hh:mi:ss.
    DELETE TOP (@BatchSize) q
    OUTPUT deleted.[id],
           deleted.[ThirdPartyId], deleted.[ErpNo], deleted.[HardwareId],
           deleted.[ProductId], deleted.[PromoCode], deleted.[SubPlan],
           deleted.[RecordLastChangedUtc],
           CONCAT(N'MyAdmin may already have provisioned (and billed) this device: a provisioning request for it was sent at ',
                  CONVERT(varchar(19), deleted.[ProvisioningRequestSentUtc], 120),
                  N' UTC and its result was never recorded (the adapter stopped or failed before recording it). Check MyAdmin for a device provisioned to ',
                  CASE WHEN NULLIF(deleted.[ErpNo], '') IS NULL THEN N'its account (no ErpNo given)' ELSE N'account ''' + deleted.[ErpNo] + N'''' END,
                  N' under product ', deleted.[ProductId],
                  N' since then before queueing ThirdPartyId ''', deleted.[ThirdPartyId], N''' again.')
      INTO [gda].[Q_ProvisionDevicesFail] (
           [OriginalQueueId],
           [ThirdPartyId], [ErpNo], [HardwareId], [ProductId], [PromoCode],
           [SubPlan],
           [OriginalRecordLastChangedUtc],
           [FailureReason])
    FROM [gda].[Q_ProvisionDevices] q WITH (READPAST)
    WHERE q.[ProvisioningRequestSentUtc] IS NOT NULL
      AND q.[ProvisioningRequestSentUtc] < @StaleThreshold;

    -- Fail out rows that have exhausted their claim attempts, so they stop being
    -- reclaimed forever. A stale row is reclaimed with RetryCount + 1 and retried on
    -- every pass, so without this a record the DIG API will never accept occupies a
    -- slot in every batch for the life of the deployment. Mirrors
    -- spClaimQDeviceSubscriptionsBatch, which has had this since 5.2.0.0.
    --
    -- RecordCreationTimeUtc is NOT carried across. It is the fail table's partitioning
    -- column and defaults to now, so the row lands in the current partition and is
    -- retired on the retention schedule like every other failure.
    -- Bounded by @BatchSize, like every other statement in this procedure. This one runs
    -- before EVERY claim, and being unbounded is worst exactly when the ceiling matters: a
    -- queue that has backed up, or the first run after an upgrade on a deployment with a
    -- large stuck population, would otherwise delete and re-insert an arbitrary number of
    -- rows in a single statement whose duration is unrelated to @BatchSize - and if that
    -- exceeds the command timeout it is retried from the start and can fail to make
    -- progress at all. Nothing is lost to the bound: the qualifying set grows only on a
    -- stale reclaim or a device-lookup hold, so what one pass leaves behind the next pass
    -- takes. There is no ORDER BY, because every qualifying row has the same destination
    -- and ordering would buy a sort and no guarantee.
    --
    -- It takes only rows the CLAIM below would itself be entitled to take: available, or claimed
    -- but stale. A row another instance is actively working on is therefore left alone - without
    -- that, the sweep could delete it mid-flight, the processing instance's own delete would hit
    -- an affected-row shortfall, and GenericEntityPersister turns that into an exception the
    -- service turns into Fatal, which is Process.Kill(). Reachable only with two instances of the
    -- same service, but the guard costs nothing.
    --
    -- NOT simply ProcessingStatus = 0. A row claimed by a process that then died stays at 1
    -- forever and is re-taken by the stale branch every 30 minutes with RetryCount + 1; skipping
    -- every claimed row would mean it is never swept, which is the infinite retry this ceiling
    -- exists to end. Mirroring the claim's own predicate removes abandoned rows and protects
    -- live ones.
    --
    -- The literal [RetryCount] > 0 changes no result - the ceiling is never below 1 - and it is
    -- what lets the optimizer use the queue's filtered _Exhausted index (WHERE [RetryCount] > 0).
    -- A cached plan must be valid for every value of @MaxClaimAttempts, so a comparison with the
    -- parameter alone can never match a filtered index: without the literal this statement read
    -- the whole queue before every claim, the healthy case included - measured at 1,000,000 rows
    -- and 9,391 logical reads per claim on a 1,000,000-row queue, and the whole claim at 495 ms
    -- against 324 ms with it. READPAST belongs to the same change. Once the DELETE seeks the
    -- index it looks each row up in the clustered index, and without READPAST that lookup would
    -- wait on - and could deadlock with - a row another session has locked. A row it skips is
    -- taken by a later pass, as with the bound above.
    --
    -- A row marked as sent is left alone (since 5.3.0.0). One whose mark is recent may be
    -- in flight on another instance, and must not be deleted under it; once its mark is
    -- stale, the statement above moves it to the fail table with the reason that MyAdmin may
    -- already have provisioned it, which "Exceeded" would hide.
    IF @MaxClaimAttempts IS NOT NULL
    BEGIN
        DELETE TOP (@BatchSize) q
        OUTPUT deleted.[id],
               deleted.[ThirdPartyId], deleted.[ErpNo], deleted.[HardwareId],
               deleted.[ProductId], deleted.[PromoCode], deleted.[SubPlan],
               deleted.[RecordLastChangedUtc],
               CONCAT('Exceeded ', @MaxClaimAttempts, ' claim attempts.')
          INTO [gda].[Q_ProvisionDevicesFail] (
               [OriginalQueueId],
               [ThirdPartyId], [ErpNo], [HardwareId], [ProductId], [PromoCode],
               [SubPlan],
               [OriginalRecordLastChangedUtc],
               [FailureReason])
        FROM [gda].[Q_ProvisionDevices] q WITH (READPAST)
        WHERE q.[RetryCount] >= @MaxClaimAttempts
          AND q.[RetryCount] > 0
          AND (q.[ProcessingStatus] = 0
               OR q.[ProcessingStartTimeUtc] < @StaleThreshold)
          AND q.[ProvisioningRequestSentUtc] IS NULL;
    END

    -- The batch this call claimed is identified by OUTPUT, not by the timestamp it
    -- wrote. Re-reading the queue for ProcessingStartTimeUtc = @ProcessingStartTimeUtc
    -- is NOT safe: GETUTCDATE() advances in ~3.33 ms steps, so two adapter instances
    -- claiming within one tick write the same value and each one's re-read matches
    -- BOTH batches. ProcessingStartTimeUtc is still stamped, because the stale-reclaim
    -- predicate above reads it; it is simply no longer how the batch is identified.
    --
    -- Only the ids are captured, and the rows are then projected by id. That diverges
    -- from spClaimQDeviceSubscriptionsBatch, which captures every column into its table
    -- variable, and the divergence is deliberate: an id-only capture carries no column
    -- list to keep in step with the queue table, and no collation to declare. The id
    -- set is exact - ROWLOCK, UPDLOCK, READPAST means no other claimer holds these rows
    -- - so the join is a projection of a set already fixed, not a second selection.
    --
    -- The ORDER BY on the way out is what holds the "in RecordCreationTimeUtc, id
    -- order" contract. An OUTPUT clause has no row order of its own, and the ORDER BY
    -- inside the CTE below chooses only WHICH rows are claimed.
    --
    -- Both ORDER BYs carry id as a tiebreaker. RecordCreationTimeUtc alone is not
    -- unique - a bulk insert can land many rows on one value - and rows tied on it have
    -- no defined relative order, so which of them a TOP (@BatchSize) takes, and the
    -- order the batch comes back in, could differ between two runs of this procedure.
    --
    -- A row marked as sent is never claimed, on either arm of the OR (since 5.3.0.0): see
    -- the first statement above. The predicate is a residual one; the
    -- _RecordCreationTimeUtc index still drives the claim. Every row returned therefore
    -- has [ProvisioningRequestSentUtc] NULL.
    DECLARE @ClaimedIds TABLE ([id] BIGINT NOT NULL PRIMARY KEY);

    -- Use a CTE to select ordered rows, then update them atomically.
    WITH BatchCTE AS (
        SELECT TOP (@BatchSize)
            id, ProcessingStatus, ProcessingStartTimeUtc, RetryCount
        FROM [gda].[Q_ProvisionDevices] WITH (ROWLOCK, UPDLOCK, READPAST)
        WHERE (ProcessingStatus = 0  -- Available
               OR (ProcessingStatus = 1 AND ProcessingStartTimeUtc < @StaleThreshold))
          AND ProvisioningRequestSentUtc IS NULL
        ORDER BY RecordCreationTimeUtc, id
    )
    UPDATE BatchCTE
    SET
        ProcessingStatus = 1,  -- InProgress
        ProcessingStartTimeUtc = @ProcessingStartTimeUtc,
        RetryCount = CASE WHEN ProcessingStatus = 1 THEN RetryCount + 1 ELSE RetryCount END
    OUTPUT inserted.[id] INTO @ClaimedIds;

    -- Return the claimed records.
    SELECT q.*
    FROM [gda].[Q_ProvisionDevices] q
    INNER JOIN @ClaimedIds c ON c.[id] = q.[id]
    ORDER BY q.[RecordCreationTimeUtc], q.[id];
END;
GO

-- No GRANT here: CREATE OR ALTER keeps the procedure's existing permissions, as for the
-- view above. Granting again would need a permission NOTE 4 does not list, and its failure
-- would stop a run with -b after the procedure had changed but before the version check.

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update View: vwStatsForLevel2DigMaintenance
--
-- Change 4. The view's batch below is kept identical to its definition in
-- MSSQL_CumulativeSchemaCreation.sql, including the comment lines before CREATE, as for
-- change 1; only CREATE becomes CREATE OR ALTER. CREATE OR ALTER keeps the view's
-- permissions, and if it fails, the 5.2.0.0 view is left in place. The check below stops
-- the run before the database version is changed unless the view has its 5.3.0.0
-- definition.
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO
-- ==========================================================================================
-- Description:
--   The partitions of gda indexes that are more than 10 percent fragmented, with each one's
--   fragmentation as a PERCENTAGE (0..100). TotalPartitions and HighFragPartitions give the
--   number of partitions of the whole index and the number of those more than 30 percent
--   fragmented, and PctHighFragPartitions is the second as a PERCENTAGE (0..100) of the
--   first. The adapter rebuilds the whole index where PctHighFragPartitions exceeds 50,
--   and otherwise rebuilds a partition more than 30 percent fragmented and reorganizes one
--   more than 10 percent fragmented.
--
--   THE SAME THRESHOLDS ARE CONSTANTS IN THE ADAPTER (DigMaintenanceThresholds) AND THE TWO
--   MUST AGREE. A unit test reads this script and compares them.
--
--   Mirrors the MyGeotab API Adapter's [dbo].[vwStatsForLevel2DBMaintenance], scoped to the
--   gda schema. The scope is applied to what is READ, not only to what is returned:
--   sys.dm_db_index_physical_stats is called once per gda table rather than once for the
--   whole database, because it reads every index it is pointed at, and filtering its output
--   afterwards would still read every index of every other schema in a database the two
--   adapters share. It is read in 'LIMITED' mode: see the comment at the call.
--
--   XML and spatial indexes, and indexes other than columnstore indexes that don't allow page
--   locks (ALLOW_PAGE_LOCKS = OFF), are left out. The adapter can't rebuild or reorganize an
--   XML or spatial index one partition at a time, or reorganize an index without page locks,
--   and one such statement failed the whole Level 2 run. Before version 5.3.0.0 they were
--   returned.
-- ==========================================================================================
CREATE OR ALTER VIEW [gda].[vwStatsForLevel2DigMaintenance]
AS
WITH GdaTables AS (
    -- TOP stops the optimizer applying the schema filter after the index statistics have been read.
    -- Without it the plan applies the function below to every table in the database and discards the
    -- rows outside this schema afterwards - so it reads them all.
    SELECT TOP (2147483647) obj.[object_id],
        sch.[name] AS SchemaName,
        obj.[name] AS TableName
    FROM sys.objects obj
    INNER JOIN sys.schemas sch
		ON obj.[schema_id] = sch.[schema_id]
    WHERE sch.[name] = 'gda'
      AND obj.[type] = 'U'
),
RawPartitionStats AS (
    SELECT gt.SchemaName,
        gt.TableName,
        idx.[name] AS IndexName,
        ps.[partition_number] AS PartitionNumber,
        ps.[avg_fragmentation_in_percent] AS FragmentationPct,
        ps.[page_count] * 8 AS IndexSizeKB
    FROM GdaTables gt
    -- LIMITED reports each index's leaf level, which is what REORGANIZE and REBUILD act on, and reads only the pages
    -- above it. DETAILED returned a row for every upper level too, and the highest fragmentation among them - often a
    -- small upper level's - decided, so a healthy index could be offered for a rebuild.
    CROSS APPLY sys.dm_db_index_physical_stats(DB_ID(), gt.[object_id], NULL, NULL, 'LIMITED') ps
    INNER JOIN sys.indexes idx
		ON ps.[object_id] = idx.[object_id] AND ps.[index_id] = idx.[index_id]
    WHERE ps.[index_id] > 0 -- (exclude heaps)
      -- In-row data only, so that each row's fragmentation and size describe the same allocation unit.
      AND ps.[alloc_unit_type_desc] = N'IN_ROW_DATA'
      -- Only the indexes that the statements Level 2 issues (REBUILD and REORGANIZE, of the whole index or of one
      -- partition) can act on: clustered and nonclustered row-store indexes (types 1 and 2) that allow page locks, and
      -- columnstore indexes (types 5 and 6, which report page locks off, but both statements work on them). An XML or
      -- spatial index can't be rebuilt or reorganized one partition at a time (error 7731), and an index with
      -- ALLOW_PAGE_LOCKS = OFF can't be reorganized (error 1943); one such failed statement failed the whole Level 2
      -- run. Level 2 now leaves them alone. Before version 5.3.0.0 they were returned.
      AND ((idx.[type] IN (1, 2) AND idx.[allow_page_locks] = 1) OR idx.[type] IN (5, 6))
),
PartitionStats AS (
    SELECT SchemaName,
        TableName,
        IndexName,
        PartitionNumber,
        MAX(FragmentationPct) AS FragmentationPct,
        MAX(IndexSizeKB) AS IndexSizeKB
    FROM RawPartitionStats
    GROUP BY SchemaName, TableName, IndexName, PartitionNumber
),
WithAggregates AS (
    -- The per-index totals are window aggregates over the same rows, so PartitionStats - and
    -- the index statistics function inside it - is read ONCE. SQL Server evaluates a CTE once
    -- per reference, and an aggregate CTE joined back to PartitionStats read every page of
    -- every index twice per run. COUNT(*) equals a count of distinct partitions here because
    -- PartitionStats already holds one row per partition of each index.
    SELECT SchemaName,
        TableName,
        IndexName,
        PartitionNumber,
        FragmentationPct,
        IndexSizeKB,
        COUNT(*) OVER (PARTITION BY SchemaName, TableName, IndexName) AS TotalPartitions,
        SUM(CASE WHEN FragmentationPct > 30 THEN 1 ELSE 0 END) OVER (PARTITION BY SchemaName, TableName, IndexName) AS HighFragPartitions
    FROM PartitionStats
)
SELECT ROW_NUMBER() OVER (ORDER BY TableName ASC, IndexName ASC, PartitionNumber ASC) AS RowId,
    SchemaName,
    TableName,
    IndexName,
    PartitionNumber,
    FragmentationPct,
    IndexSizeKB,
    TotalPartitions,
    HighFragPartitions,
    CASE
        WHEN TotalPartitions > 0 THEN (CAST(HighFragPartitions AS FLOAT) / TotalPartitions) * 100
        ELSE 0
    END AS PctHighFragPartitions
FROM WithAggregates
WHERE FragmentationPct > 10
    AND IndexSizeKB > 1;
GO

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update Table: DIGInvalidRecordsCursor (NextResultKey widened to bigint)
--
-- Change 5. The Data Intake Gateway declares the cursor of its invalid records answer
-- (NextResultKey, and the CurrentResultKey it echoes) as a 64-bit integer, so the column
-- that holds the adapter's cursor is widened from int to bigint, as in
-- MSSQL_CumulativeSchemaCreation.sql: NOT NULL, with the default constraint
-- DF_DIGInvalidRecordsCursor_NextResultKey and a default of 0, which the adapter reads as
-- "start from the beginning". The stored value is kept.
--
-- The batch runs only when the column is not already in that state, so the script can be
-- run again after a failure, and a column widened by hand is brought to it: whatever
-- default constraint the column has, under any name, is dropped, the column is altered
-- and the named constraint added. It is one transaction, with XACT_ABORT ON so that an
-- error anywhere in it, a failed ALTER COLUMN included, rolls the whole of it back and
-- the column keeps its default. A check after the batch stops the run before the
-- database version is changed unless the column is in that state. XACT_ABORT is turned
-- off again at the start of that batch.
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO
SET XACT_ABORT ON;
IF NOT EXISTS (SELECT 1
               FROM sys.columns c
               JOIN sys.types t ON t.user_type_id = c.user_type_id
               JOIN sys.default_constraints dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
               WHERE c.object_id = OBJECT_ID(N'gda.DIGInvalidRecordsCursor') AND c.[name] = N'NextResultKey'
                 AND t.[name] = N'bigint' AND c.is_nullable = 0
                 AND dc.[name] = N'DF_DIGInvalidRecordsCursor_NextResultKey' AND dc.[definition] = N'((0))')
BEGIN
    BEGIN TRANSACTION;

    DECLARE @CursorDefaultConstraintName sysname;
    SELECT @CursorDefaultConstraintName = dc.[name]
    FROM sys.default_constraints dc
    JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
    WHERE dc.parent_object_id = OBJECT_ID(N'gda.DIGInvalidRecordsCursor') AND c.[name] = N'NextResultKey';

    IF @CursorDefaultConstraintName IS NOT NULL
    BEGIN
        DECLARE @DropCursorDefaultSql nvarchar(400) = N'ALTER TABLE [gda].[DIGInvalidRecordsCursor] DROP CONSTRAINT ' + QUOTENAME(@CursorDefaultConstraintName) + N';';
        EXEC sys.sp_executesql @DropCursorDefaultSql;
    END

    ALTER TABLE [gda].[DIGInvalidRecordsCursor] ALTER COLUMN [NextResultKey] [bigint] NOT NULL;
    ALTER TABLE [gda].[DIGInvalidRecordsCursor] ADD CONSTRAINT [DF_DIGInvalidRecordsCursor_NextResultKey] DEFAULT (0) FOR [NextResultKey];

    COMMIT TRANSACTION;
END
GO

-- Stop before the database version is changed unless the column is bigint, NOT NULL and
-- has its named default constraint of 0. With -b the failed batch above has already ended
-- the run; without it, the batch's transaction was rolled back (XACT_ABORT), and this
-- check, run next, stops the rest.
SET XACT_ABORT OFF;
IF NOT EXISTS (SELECT 1
               FROM sys.columns c
               JOIN sys.types t ON t.user_type_id = c.user_type_id
               JOIN sys.default_constraints dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
               WHERE c.object_id = OBJECT_ID(N'gda.DIGInvalidRecordsCursor') AND c.[name] = N'NextResultKey'
                 AND t.[name] = N'bigint' AND c.is_nullable = 0
                 AND dc.[name] = N'DF_DIGInvalidRecordsCursor_NextResultKey' AND dc.[definition] = N'((0))')
BEGIN
    RAISERROR('ERROR: The column NextResultKey of gda.DIGInvalidRecordsCursor could not be widened to bigint with its default of 0; see the error above. The column has been left as it was, and the database version has not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
GO

-- Stop before the database version is changed unless fnStatsForLevel1DigMaintenance and
-- vwStatsForLevel1DigMaintenance have their 5.3.0.0 definitions, Q_ProvisionDevices
-- and spClaimQProvisionDevicesBatch have their 5.3.0.0 changes,
-- vwStatsForLevel2DigMaintenance has its 5.3.0.0 definition, and
-- gda.DIGInvalidRecordsCursor.NextResultKey is bigint, NOT NULL, with its default
-- constraint of 0. A missing function, view, column, index or procedure, or an unreadable
-- definition, is refused too.
-- Without -b, sqlcmd goes on to the next batch after an error; when the function's
-- batch fails, the check above stops the run before the view is changed, and when the
-- column or the index can't be made, the checks above stop it before the procedure is
-- changed.
IF OBJECT_ID(N'[gda].[fnStatsForLevel1DigMaintenance]', N'TF') IS NULL
OR CHARINDEX(N'FROM sys.dm_db_stats_properties(@object_id, @stats_id) sp', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[gda].[fnStatsForLevel1DigMaintenance]', N'TF')), N'')) = 0
OR CHARINDEX(N'FROM [gda].[fnStatsForLevel1DigMaintenance]() sm', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[gda].[vwStatsForLevel1DigMaintenance]', N'V')), N'')) = 0
BEGIN
    RAISERROR('ERROR: The Level 1 maintenance view gda.vwStatsForLevel1DigMaintenance or its function gda.fnStatsForLevel1DigMaintenance was not created with its 5.3.0.0 definition; see the error above. The database version has not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
ELSE IF COL_LENGTH(N'gda.Q_ProvisionDevices', N'ProvisioningRequestSentUtc') IS NULL
OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_Q_ProvisionDevices_RequestSent' AND [object_id] = OBJECT_ID(N'gda.Q_ProvisionDevices'))
OR CHARINDEX(N'ProvisioningRequestSentUtc', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[gda].[spClaimQProvisionDevicesBatch]', N'P')), N'')) = 0
BEGIN
    DECLARE @MissingProvisioningChange nvarchar(200) =
        CASE
            WHEN COL_LENGTH(N'gda.Q_ProvisionDevices', N'ProvisioningRequestSentUtc') IS NULL
                THEN N'the column gda.Q_ProvisionDevices.ProvisioningRequestSentUtc'
            WHEN NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_Q_ProvisionDevices_RequestSent' AND [object_id] = OBJECT_ID(N'gda.Q_ProvisionDevices'))
                THEN N'the index IX_Q_ProvisionDevices_RequestSent on gda.Q_ProvisionDevices'
            ELSE N'the 5.3.0.0 definition of the procedure gda.spClaimQProvisionDevicesBatch'
        END;
    RAISERROR('ERROR: The device provisioning changes of version 5.3.0.0 are incomplete: %s is missing; see the error above. The database version has not been changed. Fix the cause and run this script again.', 16, 1, @MissingProvisioningChange);
    SET NOEXEC ON;
END
ELSE IF OBJECT_ID(N'[gda].[vwStatsForLevel2DigMaintenance]', N'V') IS NULL
OR CHARINDEX(N'AND ((idx.[type] IN (1, 2) AND idx.[allow_page_locks] = 1) OR idx.[type] IN (5, 6))', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[gda].[vwStatsForLevel2DigMaintenance]', N'V')), N'')) = 0
BEGIN
    RAISERROR('ERROR: The Level 2 maintenance view gda.vwStatsForLevel2DigMaintenance was not created with its 5.3.0.0 definition; see the error above. The database version has not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
ELSE IF NOT EXISTS (SELECT 1
                    FROM sys.columns c
                    JOIN sys.types t ON t.user_type_id = c.user_type_id
                    JOIN sys.default_constraints dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
                    WHERE c.object_id = OBJECT_ID(N'gda.DIGInvalidRecordsCursor') AND c.[name] = N'NextResultKey'
                      AND t.[name] = N'bigint' AND c.is_nullable = 0
                      AND dc.[name] = N'DF_DIGInvalidRecordsCursor_NextResultKey' AND dc.[definition] = N'((0))')
BEGIN
    RAISERROR('ERROR: The invalid record cursor change of version 5.3.0.0 is incomplete: gda.DIGInvalidRecordsCursor.NextResultKey is not bigint NOT NULL with the default constraint DF_DIGInvalidRecordsCursor_NextResultKey of 0; see the error above. The database version has not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
GO

/*** [END] Part 2 of 3: Database Upgrades Above ***/



/*** [START] Part 3 of 3: Database Version Update Below ***/
-- Insert a record into the MiddlewareVersionInfo table to reflect the current
-- database version.
INSERT INTO [gda].[MiddlewareVersionInfo] ([DatabaseVersion], [RecordCreationTimeUtc])
VALUES ('5.3.0.0', GETUTCDATE());
GO
/*** [END] Part 3 of 3: Database Version Update Above ***/

/*** [START] Restore execution state (no-op on a successful run) ***/
SET NOEXEC OFF;
GO
/*** [END] Restore execution state ***/
