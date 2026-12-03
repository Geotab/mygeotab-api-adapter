-- ================================================================================
-- DATABASE TYPE: SQL Server
--
-- DESCRIPTION:
--   The purpose of this script is to upgrade the MyGeotab API Adapter database
--   from version 5.2.0.0 to version 5.3.0.0.
--
--   Changes:
--   1. The seven reference-table merge procedures - spMerge_stg_Devices2,
--      spMerge_stg_Users2, spMerge_stg_Zones2, spMerge_stg_ZoneTypes2,
--      spMerge_stg_Groups2, spMerge_stg_Rules2 and spMerge_stg_Diagnostics2 - mark
--      a row deleted, when a full refresh no longer returns it, only:
--      - when the staging table holds rows. A merge repeated after one that had
--        already run - a commit retried because its outcome was unknown - found
--        nothing staged and marked every row deleted.
--      - when the row is not deleted already. Every refresh stamped every deleted
--        row again, so a deleted row's RecordLastChangedUtc told when the last
--        refresh ran rather than when the deletion was detected.
--      - when the row is not one of the six sentinel rows the adapter inserts
--        (Devices2, Rules2 and Zones2 id -1; Users2 ids -1, -2 and -3). No feed
--        returns them, so every refresh marked them deleted.
--   2. Makes active again any of those six sentinel rows that an earlier version
--      marked deleted.
--   3. spMerge_stg_DVIRLogs2 and spMerge_stg_DVIRDefects2 stamp the rows they
--      re-attach. When a DVIR log's DateTime changes, its defects and their remarks
--      are written again under the new DateTime, and when a defect moves to
--      another log, its remarks are written again; they kept their old
--      RecordLastChangedUtc. They now take the RecordLastChangedUtc of the staged
--      log or defect that moved them.
--   4. spMerge_stg_Trips2 sets EntityStatus from DeletedDateTime: 0 (Deleted) when
--      the trip has been deleted in MyGeotab, otherwise 1 (Active). It copied the
--      staged value, which is always 1. Trips stored earlier are not changed.
--      A change of GeotabId alone is a change: the row takes the latest GeotabId
--      and RecordLastChangedUtc, as on PostgreSQL. MyGeotab gives a trip a new Id
--      each time it adds the trip again, so more trips are stamped again than
--      before. A trip stored twice (one row deleted, one active) has one row
--      updated, the one with the derived EntityStatus, otherwise the newest; before,
--      the merge failed with error 2627 and left the batch in staging. Of two staged
--      records of one trip with the same RecordLastChangedUtc, the one staged
--      later is kept. A change of a nullable column between NULL and a value is a
--      change: the test compared ISNULL(column, sentinel), so a change between
--      NULL and the sentinel was missed, and the sentinel can be a real value
--      (-1 is the NoUser DriverId, 0 is false for AfterHoursStart and
--      AfterHoursEnd). Trips stored earlier are not changed until MyGeotab sends
--      them again.
--   5. New index IX_DiagnosticIds2_GeotabId on DiagnosticIds2 (GeotabId),
--      including GeotabGUIDString.
--   6. DutyStatusLogs2 and stg_DutyStatusLogs2: the column RecordCreationTimeUtc is
--      renamed RecordLastChangedUtc, as every other table the adapter updates through
--      a merge names it, and so are their indexes IX_DutyStatusLogs2_... and
--      IX_stg_DutyStatusLogs2_RecordCreationTimeUtc. The merge always wrote it on
--      update, so it held the time of a row's last change, not of its creation; the
--      values are kept. spMerge_stg_DutyStatusLogs2 is created again with the new name.
--   7. spMerge_stg_DriverChanges2 deletes from DriverChanges2 the old version of a
--      driver change whose DateTime changed. It deleted from ChargeEvents2 instead, so
--      the old version stayed: a change of DateTime alone was lost, and a charge event
--      sharing the driver change's id would have been deleted. Driver changes stored
--      earlier are not changed.
--   8. New unique index UI_FuelAndEnergyUsed2_Id on FuelAndEnergyUsed2 (id), on
--      [PRIMARY] like the UI_<table>_Id index of every other partitioned table with
--      a merge. Without it, spMerge_stg_FuelAndEnergyUsed2 read the whole table to
--      find records whose DateTime changed, to delete their old versions and to
--      match the MERGE on id. Part 1 refuses to start if the table holds an id more
--      than once, which an earlier version could leave behind.
--   9. Exception events whose rule is not in Rules2 when they are merged keep a null
--      RuleId no longer: ExceptionEvents2 keeps each event's rule GeotabId in the new
--      column RuleGeotabId, spMerge_stg_ExceptionEvents2 records such rules in the new
--      table ExceptionEvents2PendingRules, and the new procedure
--      spResolveExceptionEvents2RuleIds, which the adapter runs after each merge, fills
--      in their RuleId once the rule reaches Rules2. New filtered index
--      IX_ExceptionEvents2_RuleGeotabId_Filtered. Rows stored earlier keep a null
--      RuleGeotabId, so a null RuleId among them is not filled in.
--  10. spStatusData2WithLagLeadLongLatBatch and spFaultData2WithLagLeadLongLatBatch,
--      which the location services run on every pass, read only what the batch needs:
--      each batch record's neighbouring log records, each device's first and last log
--      record, and the PRIMARY partition's latest DateTime, by seeks. They read every
--      device's log records in the batch's time range, three times over, every log
--      record since the oldest unprocessed record, and (fault data) the whole table to
--      find that DateTime, so on a large fleet a pass that found a single record took
--      about 20 seconds and reserved over 1 GB of memory. The records they return are
--      unchanged, and each now also carries DeviceLogRecords2MinDateTime and
--      DeviceLogRecords2MaxDateTime, as PostgreSQL's functions return them, so that
--      the location services give LongLatReason 6
--      (TargetEntityDateTimeBelowMinDbLogRecord2DateTimeForDevice) on SQL Server too,
--      where they gave 1.
--  11. vwStatsForLevel1DBMaintenance, which Level 1 maintenance reads, takes each
--      statistics object's modification counter from the new function
--      fnStatsForLevel1DBMaintenance, which calls sys.dm_db_stats_properties once per
--      statement. The view made every call in one statement, and each call on a
--      partitioned table's statistics holds memory in proportion to the table's
--      partition count until its statement ends, so on a database with many
--      partitions reading the view could exhaust SQL Server's memory (error 701).
--      The rows the view returns are unchanged, apart from change 14.
--  12. The change test of eighteen more merge procedures sees a change of a
--      nullable column between NULL and a value, as spMerge_stg_Trips2's does
--      (change 4): spMerge_stg_Devices2, spMerge_stg_Users2, spMerge_stg_Zones2,
--      spMerge_stg_ZoneTypes2, spMerge_stg_Groups2, spMerge_stg_Rules2,
--      spMerge_stg_Diagnostics2, spMerge_stg_DVIRLogs2, spMerge_stg_DVIRDefects2,
--      spMerge_stg_DVIRDefectRemarks2, spMerge_stg_ChargeEvents2,
--      spMerge_stg_DriverChanges2, spMerge_stg_DutyStatusLogs2,
--      spMerge_stg_ExceptionEvents2, spMerge_stg_FuelAndEnergyUsed2,
--      spMerge_stg_ShipmentLogs2, spMerge_stg_DeviceStatusInfo2 and
--      spMerge_stg_DutyStatusAvailabilities2. Each compared ISNULL(column,
--      sentinel), so a change between NULL and the sentinel ('', -1, -1.0, -999.0,
--      -99, false, 1900-01-01, 2000-01-01 or the all-zero GUID) was missed, and
--      the sentinel can be a real value (-1 is the NoUser id, false a real flag).
--      Six of them, which no other change here touches (spMerge_stg_ChargeEvents2,
--      spMerge_stg_DeviceStatusInfo2, spMerge_stg_DVIRDefectRemarks2,
--      spMerge_stg_DutyStatusAvailabilities2, spMerge_stg_FuelAndEnergyUsed2 and
--      spMerge_stg_ShipmentLogs2), are created again for this change alone. Rows
--      stored earlier are not changed by the upgrade: a reference row (device,
--      user, zone, zone type, group, rule, diagnostic) whose stored value differs
--      from MyGeotab's only between NULL and its stand-in is written once, with a
--      new RecordLastChangedUtc, at the first cache refresh after the upgrade; any
--      other row when MyGeotab sends it again.
--  13. The LogRecords2 index on (DeviceId, DateTime) is no longer unique, and is
--      renamed from UI_LogRecords2_DeviceId_DateTime to
--      IX_LogRecords2_DeviceId_DateTime. A log record at the same device and
--      DateTime as a stored one but with another id, or two such records in one
--      batch, failed with error 2601, and the adapter stopped at every restart on
--      the same batch; both records are now stored, as on PostgreSQL. The index is
--      rebuilt in place as non-unique (DROP_EXISTING), then renamed. A run that
--      stopped after the rebuild is completed, and an old index left beside the
--      new one is dropped. Part 1 refuses to start if an index of the new name
--      exists that is not the adapter's. Another unique index or constraint on
--      exactly DeviceId and DateTime is kept, with a warning.
--  14. Database maintenance leaves alone the tables whose names begin with stg_ (the
--      staging tables): vwStatsForLevel1DBMaintenance, fnStatsForLevel1DBMaintenance
--      and vwStatsForLevel2DBMaintenance leave them out, so Level 1 no longer updates
--      their statistics and Level 2 no longer rebuilds or reorganizes their indexes.
--      Each merge procedure empties its staging table with TRUNCATE TABLE, so
--      statistics on one, or a rebuilt index, have no lasting value; updating their
--      statistics while a merge ran could deadlock with it (error 1205), and the
--      group and rule processors, which didn't pause for Level 2 before this version,
--      could be merging into one while its index was rebuilt. The Level 1 view and function are those of
--      change 11, so they carry both changes; vwStatsForLevel2DBMaintenance is created
--      again for this change, and now also leaves out XML and spatial indexes, and
--      indexes other than columnstore indexes that don't allow page locks
--      (ALLOW_PAGE_LOCKS = OFF), which an earlier version returned. Level 2 can't
--      rebuild or reorganize an XML or spatial index one partition at a time (error
--      7731), or reorganize an index without page locks (error 1943), and one such
--      failed statement failed the whole Level 2 run; it now leaves them alone.
--
-- NOTES:
--   1: This script cannot be run against any database version other than that
--		specified above.
--   2: Be sure to alter the "USE [geotabadapterdb]" statement below if you have
--      changed the database name to something else.
-- ================================================================================

USE [geotabadapterdb]
GO

/*** [START] Part 1 of 3: Database Version Validation Below ***/
-- Store upgrade database version in a temporary table.
DROP TABLE IF EXISTS #TMP_UpgradeDatabaseVersionTable;
CREATE TABLE #TMP_UpgradeDatabaseVersionTable (UpgradeDatabaseVersion NVARCHAR(50));
INSERT INTO #TMP_UpgradeDatabaseVersionTable VALUES ('5.3.0.0');

DECLARE @requiredStartingDatabaseVersion NVARCHAR(50) = '5.2.0.0';
DECLARE @actualStartingDatabaseVersion NVARCHAR(50);

SELECT TOP 1 @actualStartingDatabaseVersion = DatabaseVersion
FROM dbo.MiddlewareVersionInfo2
ORDER BY RecordCreationTimeUtc DESC;

IF @actualStartingDatabaseVersion IS NULL
BEGIN
	RAISERROR('ERROR: No row was found in the dbo.MiddlewareVersionInfo2 table. This script can only be run against a MyGeotab API Adapter database of version %s.', 16, 1, @requiredStartingDatabaseVersion);
	SET NOEXEC ON;
END

IF @actualStartingDatabaseVersion <> @requiredStartingDatabaseVersion
BEGIN
	RAISERROR('ERROR: This script can only be run against the expected database version. [Expected: %s; Actual: %s]', 16, 1, @requiredStartingDatabaseVersion, @actualStartingDatabaseVersion);
	SET NOEXEC ON;
END

-- Change 8 adds a unique index on FuelAndEnergyUsed2 (id). Refuse before any change if
-- the table holds an id more than once.
DECLARE @duplicateFuelAndEnergyUsedIds BIGINT;
SELECT @duplicateFuelAndEnergyUsedIds = COUNT_BIG(*)
FROM (SELECT id FROM dbo.FuelAndEnergyUsed2 GROUP BY id HAVING COUNT(*) > 1) AS d;

IF @duplicateFuelAndEnergyUsedIds > 0
BEGIN
	RAISERROR('ERROR: dbo.FuelAndEnergyUsed2 holds %I64d id(s) more than once, under different DateTime values, as an earlier version of the adapter could leave them. Remove the older copies as the 5.3.0.0 upgrade guide describes, then run this script again. Nothing has been changed.', 16, 1, @duplicateFuelAndEnergyUsedIds);
	SET NOEXEC ON;
END

-- Change 13 gives the adapter's LogRecords2 (DeviceId, DateTime) index the name
-- IX_LogRecords2_DeviceId_DateTime. Refuse before any change if an index of that name
-- exists and is not that index (the same test as change 13's step in Part 2, which
-- refuses too if one appears after this check).
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[LogRecords2]') AND name = N'IX_LogRecords2_DeviceId_DateTime')
   AND NOT EXISTS (
    SELECT 1
    FROM sys.indexes AS i
    INNER JOIN sys.partition_schemes AS ps ON ps.data_space_id = i.data_space_id
    WHERE i.object_id = OBJECT_ID(N'[dbo].[LogRecords2]')
      AND i.name = N'IX_LogRecords2_DeviceId_DateTime'
      AND i.type = 2 AND i.is_unique = 0 AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND i.has_filter = 0
      AND ps.name = N'DateTimePartitionScheme_MyGeotabApiAdapter'
      AND NOT EXISTS (SELECT 1 FROM sys.index_columns AS ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND (ic.is_included_column = 1 OR ic.key_ordinal > 2))
      AND EXISTS (SELECT 1 FROM sys.index_columns AS ic INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 1 AND ic.is_descending_key = 0 AND c.name = N'DeviceId')
      AND EXISTS (SELECT 1 FROM sys.index_columns AS ic INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 2 AND ic.is_descending_key = 0 AND c.name = N'DateTime')
      AND EXISTS (SELECT 1 FROM sys.index_columns AS ic INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.partition_ordinal = 1 AND c.name = N'DateTime'))
BEGIN
	RAISERROR('ERROR: dbo.LogRecords2 has an index named IX_LogRecords2_DeviceId_DateTime that is not the one this version creates (nonclustered, not unique, enabled, not hypothetical and unfiltered, on DeviceId, DateTime in that order with no included columns, partitioned on DateTime by DateTimePartitionScheme_MyGeotabApiAdapter). The adapter needs that name for its own index. Rename or drop that index, then run this script again. The database version has not been changed.', 16, 1);
	SET NOEXEC ON;
END
/*** [END] Part 1 of 3: Database Version Validation Above ***/



/*** [START] Part 2 of 3: Database Upgrades Below ***/
-- Each procedure below is created with the same settings as in
-- MSSQL_CumulativeSchemaCreation.sql, which a new installation executes.
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Devices2 (change 1). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_Devices2]
    @SetEntityStatusDeletedForMissingDevices BIT = 0
AS
BEGIN
    SET NOCOUNT ON;

    WITH DeduplicatedStaging AS (
        SELECT *
        FROM (
            SELECT *,
                ROW_NUMBER() OVER (PARTITION BY id ORDER BY RecordLastChangedUtc DESC) AS rownum
            FROM dbo.stg_Devices2
        ) AS sub
        WHERE rownum = 1
    )

    MERGE INTO dbo.Devices2 AS d
    USING DeduplicatedStaging AS s
    ON d.id = s.id
    WHEN MATCHED AND EXISTS (
        -- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
        -- RecordLastChangedUtc not evaluated as it should never match.
        SELECT d.GeotabId,
               d.ActiveFrom,
               d.ActiveTo,
               d.Comment,
               d.CustomProperties,
               d.DeviceType,
               d.Groups,
               d.LicensePlate,
               d.LicenseState,
               d.Name,
               d.ProductId,
               d.SerialNumber,
               d.VIN,
               d.EntityStatus,
               d.TmpTrailerGeotabId,
               d.TmpTrailerId
        EXCEPT
        SELECT s.GeotabId,
               s.ActiveFrom,
               s.ActiveTo,
               s.Comment,
               s.CustomProperties,
               s.DeviceType,
               s.Groups,
               s.LicensePlate,
               s.LicenseState,
               s.Name,
               s.ProductId,
               s.SerialNumber,
               s.VIN,
               s.EntityStatus,
               s.TmpTrailerGeotabId,
               s.TmpTrailerId
    )
    THEN UPDATE SET
        d.GeotabId = s.GeotabId,
        d.ActiveFrom = s.ActiveFrom,
        d.ActiveTo = s.ActiveTo,
        d.Comment = s.Comment,
        d.CustomProperties = s.CustomProperties,
        d.DeviceType = s.DeviceType,
        d.Groups = s.Groups,
        d.LicensePlate = s.LicensePlate,
        d.LicenseState = s.LicenseState,
        d.Name = s.Name,
        d.ProductId = s.ProductId,
        d.SerialNumber = s.SerialNumber,
        d.VIN = s.VIN,
        d.EntityStatus = s.EntityStatus,
        d.TmpTrailerGeotabId = s.TmpTrailerGeotabId,
        d.TmpTrailerId = s.TmpTrailerId,
        d.RecordLastChangedUtc = s.RecordLastChangedUtc
    WHEN NOT MATCHED THEN
        INSERT (
            id, GeotabId, ActiveFrom, ActiveTo, Comment, CustomProperties, DeviceType, Groups,
            LicensePlate, LicenseState, Name, ProductId, SerialNumber, VIN,
            EntityStatus, TmpTrailerGeotabId, TmpTrailerId, RecordLastChangedUtc
        )
        VALUES (
            s.id, s.GeotabId, s.ActiveFrom, s.ActiveTo, s.Comment, s.CustomProperties, s.DeviceType, s.Groups,
            s.LicensePlate, s.LicenseState, s.Name, s.ProductId, s.SerialNumber, s.VIN,
            s.EntityStatus, s.TmpTrailerGeotabId, s.TmpTrailerId, s.RecordLastChangedUtc
        );

    -- If @SetEntityStatusDeletedForMissingDevices is 1 (true), set the EntityStatus to 0 (Deleted) for any
    -- records in the Devices2 table for which there is no corresponding record with the same id in the
    -- stg_Devices2 table:
    -- - only if stg_Devices2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected;
    -- - never the sentinel record (id -1), which no feed returns.
    IF @SetEntityStatusDeletedForMissingDevices = 1 AND EXISTS (SELECT 1 FROM dbo.stg_Devices2)
    BEGIN
        UPDATE d
        SET EntityStatus = 0,
            RecordLastChangedUtc = GETUTCDATE()
        FROM dbo.Devices2 d
        WHERE NOT EXISTS (
            SELECT 1 FROM dbo.stg_Devices2 s WHERE s.id = d.id
        )
        AND d.EntityStatus <> 0
        AND d.id <> -1;
    END;

    TRUNCATE TABLE dbo.stg_Devices2;
END;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Users2 (change 1). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_Users2]
    @SetEntityStatusDeletedForMissingUsers BIT = 0
AS
BEGIN
	SET NOCOUNT ON;

    -- De-duplicate staging table by selecting the latest record per id. Note that
	-- RecordLastChangedUtc is set in the order in which results are retrieved via GetFeed.
    WITH DeduplicatedStaging AS (
        SELECT *
        FROM (
            SELECT *,
                ROW_NUMBER() OVER (PARTITION BY id ORDER BY RecordLastChangedUtc DESC) AS rownum
            FROM dbo.stg_Users2
        ) AS sub
        WHERE rownum = 1
    )

    -- Perform upsert.
    MERGE INTO dbo.Users2 AS d
    USING DeduplicatedStaging AS s
	-- id is unique key and logical key for matching.
    ON d.id = s.id
    WHEN MATCHED AND EXISTS (
        -- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
        -- RecordLastChangedUtc not evaluated as it should never match.
        SELECT d.GeotabId,
               d.ActiveFrom,
               d.ActiveTo,
               d.CompanyGroups,
               d.Designation,
               d.EmployeeNo,
               d.FirstName,
               d.HosRuleSet,
               d.IsDriver,
               d.LastAccessDate,
               d.LastName,
               d.Name,
               d.EntityStatus
        EXCEPT
        SELECT s.GeotabId,
               s.ActiveFrom,
               s.ActiveTo,
               s.CompanyGroups,
               s.Designation,
               s.EmployeeNo,
               s.FirstName,
               s.HosRuleSet,
               s.IsDriver,
               s.LastAccessDate,
               s.LastName,
               s.Name,
               s.EntityStatus
	)
	THEN UPDATE SET
        d.GeotabId = s.GeotabId,
        d.ActiveFrom = s.ActiveFrom,
        d.ActiveTo = s.ActiveTo,
		d.CompanyGroups = s.CompanyGroups,
        d.Designation = s.Designation,
        d.EmployeeNo = s.EmployeeNo,
        d.FirstName = s.FirstName,
        d.HosRuleSet = s.HosRuleSet,
        d.IsDriver = s.IsDriver,
        d.LastAccessDate = s.LastAccessDate,
        d.LastName = s.LastName,
        d.Name = s.Name,
        d.EntityStatus = s.EntityStatus,
        d.RecordLastChangedUtc = s.RecordLastChangedUtc
    WHEN NOT MATCHED THEN
        INSERT (
            id,
            GeotabId,
            ActiveFrom,
            ActiveTo,
			CompanyGroups,
            Designation,
            EmployeeNo,
            FirstName,
            HosRuleSet,
            IsDriver,
            LastAccessDate,
            LastName,
            Name,
            EntityStatus,
            RecordLastChangedUtc
        )
        VALUES (
            s.id,
            s.GeotabId,
            s.ActiveFrom,
            s.ActiveTo,
			s.CompanyGroups,
            s.Designation,
            s.EmployeeNo,
            s.FirstName,
            s.HosRuleSet,
            s.IsDriver,
            s.LastAccessDate,
            s.LastName,
            s.Name,
            s.EntityStatus,
            s.RecordLastChangedUtc
        );

    -- If @SetEntityStatusDeletedForMissingUsers is 1 (true), set the EntityStatus to 0 (Deleted) for any
    -- records in the Users2 table for which there is no corresponding record with the same id in the stg_Users2
    -- table:
    -- - only if stg_Users2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected;
    -- - never the sentinel records (ids -1, -2 and -3), which no feed returns.
    IF @SetEntityStatusDeletedForMissingUsers = 1 AND EXISTS (SELECT 1 FROM dbo.stg_Users2)
    BEGIN
        UPDATE d
        SET EntityStatus = 0,
            RecordLastChangedUtc = GETUTCDATE()
        FROM dbo.Users2 d
        WHERE NOT EXISTS (
            SELECT 1 FROM dbo.stg_Users2 s
            WHERE s.id = d.id
        )
        AND d.EntityStatus <> 0
        AND d.id NOT IN (-1, -2, -3);
    END;

    -- Clear staging table.
    TRUNCATE TABLE dbo.stg_Users2;
END;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Zones2 (change 1). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
-- ==========================================================================================
-- Description: 
--		Upserts records from the stg_Zones2 staging table to the Zones2 table and then
--		truncates the staging table. If the @SetEntityStatusDeletedForMissingZones 
--		parameter is set to 1 (true), the EntityStatus column will be set to 0 (Deleted) for 
--		any records in the Zones2 table for which there are no corresponding records with 
--		the same ids in the stg_Zones2 table.
--
-- Notes:
--		- No transaction used as application should manage the transaction.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_Zones2]
	@SetEntityStatusDeletedForMissingZones BIT = 0
AS
BEGIN
	SET NOCOUNT ON;

    -- De-duplicate staging table by selecting the latest record per id. Note that 
	-- RecordLastChangedUtc is set in the order in which results are retrieved via GetFeed.
    WITH DeduplicatedStaging AS (
        SELECT *
        FROM (
            SELECT *,
                ROW_NUMBER() OVER (PARTITION BY id ORDER BY RecordLastChangedUtc DESC) AS rownum
            FROM dbo.stg_Zones2
        ) AS sub
        WHERE rownum = 1
    )

	-- Perform upsert.
    MERGE INTO dbo.Zones2 AS d
    USING DeduplicatedStaging AS s
	-- id is unique key and logical key for matching. 
    ON d.id = s.id
    WHEN MATCHED AND EXISTS (
        -- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
        -- RecordLastChangedUtc not evaluated as it should never match.
        SELECT d.GeotabId,
               d.ActiveFrom,
               d.ActiveTo,
               d.CentroidLatitude,
               d.CentroidLongitude,
               d.Comment,
               d.Displayed,
               d.ExternalReference,
               d.Groups,
               d.MustIdentifyStops,
               d.Name,
               d.Points,
               d.ZoneTypeIds,
               d.Version,
               d.EntityStatus
        EXCEPT
        SELECT s.GeotabId,
               s.ActiveFrom,
               s.ActiveTo,
               s.CentroidLatitude,
               s.CentroidLongitude,
               s.Comment,
               s.Displayed,
               s.ExternalReference,
               s.Groups,
               s.MustIdentifyStops,
               s.Name,
               s.Points,
               s.ZoneTypeIds,
               s.Version,
               s.EntityStatus
	) 
	THEN UPDATE SET
		d.GeotabId = s.GeotabId,
		d.ActiveFrom = s.ActiveFrom,
		d.ActiveTo = s.ActiveTo,
		d.CentroidLatitude = s.CentroidLatitude,
		d.CentroidLongitude = s.CentroidLongitude,
		d.Comment = s.Comment,
		d.Displayed = s.Displayed,
		d.ExternalReference = s.ExternalReference,
		d.Groups = s.Groups,
		d.MustIdentifyStops = s.MustIdentifyStops,			
		d.Name = s.Name,
		d.Points = s.Points,
		d.ZoneTypeIds = s.ZoneTypeIds,
		d.Version = s.Version,
		d.EntityStatus = s.EntityStatus,
		d.RecordLastChangedUtc = s.RecordLastChangedUtc
    WHEN NOT MATCHED THEN 
        INSERT (
			id, 
			GeotabId, 
			ActiveFrom, 
			ActiveTo, 
			CentroidLatitude,
			CentroidLongitude,
			Comment, 
			Displayed, 
			ExternalReference, 
			Groups, 
			MustIdentifyStops, 
			Name, 
			Points, 
			ZoneTypeIds, 
			Version, 
			EntityStatus, 
			RecordLastChangedUtc
		)
        VALUES (
			s.id, 
			s.GeotabId, 
			s.ActiveFrom, 
			s.ActiveTo, 
			s.CentroidLatitude,
			s.CentroidLongitude,
			s.Comment, 
			s.Displayed, 
			s.ExternalReference, 
			s.Groups, 
			s.MustIdentifyStops, 
			s.Name, 
			s.Points, 
			s.ZoneTypeIds, 
			s.Version, 
			s.EntityStatus, 
			s.RecordLastChangedUtc
		);

    -- If @SetEntityStatusDeletedForMissingZones is 1 (true), set the EntityStatus to 0 (Deleted) for any
    -- records in the Zones2 table for which there is no corresponding record with the same id in the stg_Zones2
    -- table:
    -- - only if stg_Zones2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected;
    -- - never the sentinel record (id -1), which no feed returns.
    IF @SetEntityStatusDeletedForMissingZones = 1 AND EXISTS (SELECT 1 FROM dbo.stg_Zones2)
    BEGIN
		UPDATE d
		SET EntityStatus = 0,
			RecordLastChangedUtc = GETUTCDATE()
		FROM dbo.Zones2 d
		WHERE NOT EXISTS (
			SELECT 1 FROM dbo.stg_Zones2 s
			WHERE s.id = d.id
		)
		AND d.EntityStatus <> 0
		AND d.id <> -1;
    END;

    -- Clear staging table.
    TRUNCATE TABLE dbo.stg_Zones2;
END;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_ZoneTypes2 (change 1). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
-- ==========================================================================================
-- Description: 
--		Upserts records from the stg_ZoneTypes2 staging table to the ZoneTypes2 table and then
--		truncates the staging table. If the @SetEntityStatusDeletedForMissingZoneTypes 
--		parameter is set to 1 (true), the EntityStatus column will be set to 0 (Deleted) for 
--		any records in the ZoneTypes2 table for which there are no corresponding records with 
--		the same ids in the stg_ZoneTypes2 table.
--
-- Notes:
--		- No transaction used as application should manage the transaction.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_ZoneTypes2]
    @SetEntityStatusDeletedForMissingZoneTypes BIT = 0
AS
BEGIN
    SET NOCOUNT ON;
    
    -- De-duplicate staging table by selecting the latest record per GeotabId (id is 
	-- auto-generated on insert). Note that RecordLastChangedUtc is set in the order in which 
	-- results are retrieved via GetFeed.
    WITH DeduplicatedStaging AS (
        SELECT *
        FROM (
            SELECT *,
                ROW_NUMBER() OVER (PARTITION BY GeotabId ORDER BY RecordLastChangedUtc DESC) AS rownum
            FROM dbo.stg_ZoneTypes2
        ) AS sub
        WHERE rownum = 1
    )
    
    -- Perform upsert.
    MERGE INTO dbo.ZoneTypes2 AS d
    USING DeduplicatedStaging AS s
	-- id is unique key, but GeotabId is the logical key for matching.
    ON d.GeotabId = s.GeotabId
    WHEN MATCHED AND EXISTS (
        -- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
        -- id not evaluated bacause it is database-generated on insert.
        -- RecordLastChangedUtc not evaluated as it should never match.
        SELECT d.Comment,
               d.Name,
               d.EntityStatus
        EXCEPT
        SELECT s.Comment,
               s.Name,
               s.EntityStatus
    )
    THEN UPDATE SET
        d.Comment = s.Comment,
        d.Name = s.Name,
        d.EntityStatus = s.EntityStatus,
        d.RecordLastChangedUtc = s.RecordLastChangedUtc
    WHEN NOT MATCHED THEN 
        INSERT (
			-- id is database-generated on insert.
            GeotabId, 
            Comment, 
            Name, 
            EntityStatus, 
            RecordLastChangedUtc
        )
        VALUES (
			-- id is database-generated on insert.
            s.GeotabId, 
            s.Comment, 
            s.Name, 
            s.EntityStatus, 
            s.RecordLastChangedUtc
        );
    
    -- If @SetEntityStatusDeletedForMissingZoneTypes is 1 (true), set the EntityStatus to 0 (Deleted) for any
    -- records in the ZoneTypes2 table for which there is no corresponding record with the same GeotabId in the
    -- stg_ZoneTypes2 table:
    -- - only if stg_ZoneTypes2 holds rows: a merge repeated after one that already ran (a commit retried
    --   because its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected.
    IF @SetEntityStatusDeletedForMissingZoneTypes = 1 AND EXISTS (SELECT 1 FROM dbo.stg_ZoneTypes2)
    BEGIN
        UPDATE d
        SET EntityStatus = 0,
            RecordLastChangedUtc = GETUTCDATE()
        FROM dbo.ZoneTypes2 d
        WHERE NOT EXISTS (
            SELECT 1 FROM dbo.stg_ZoneTypes2 s
            WHERE s.GeotabId = d.GeotabId
        )
        AND d.EntityStatus <> 0;
    END;
    
    -- Clear staging table.
    TRUNCATE TABLE dbo.stg_ZoneTypes2;
END;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Groups2 (change 1). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
-- ==========================================================================================
-- Description: 
--		Upserts records from the stg_Groups2 staging table to the Groups2 table and then
--		truncates the staging table. If the @SetEntityStatusDeletedForMissingGroups 
--		parameter is set to 1 (true), the EntityStatus column will be set to 0 (Deleted) for 
--		any records in the Groups2 table for which there are no corresponding records with 
--		the same ids in the stg_Groups2 table.
--
-- Notes:
--		- No transaction used as application should manage the transaction.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_Groups2]
    @SetEntityStatusDeletedForMissingGroups BIT = 0
AS
BEGIN
    SET NOCOUNT ON;
    
    -- De-duplicate staging table by selecting the latest record per GeotabId (id is 
	-- auto-generated on insert). Note that RecordLastChangedUtc is set in the order in which 
	-- results are retrieved via GetFeed.
    WITH DeduplicatedStaging AS (
        SELECT *
        FROM (
            SELECT *,
                ROW_NUMBER() OVER (PARTITION BY GeotabId ORDER BY RecordLastChangedUtc DESC) AS rownum
            FROM dbo.stg_Groups2
        ) AS sub
        WHERE rownum = 1
    )
    
    -- Perform upsert.
    MERGE INTO dbo.Groups2 AS d
    USING DeduplicatedStaging AS s
	-- id is unique key, but GeotabId is the logical key for matching.
    ON d.GeotabId = s.GeotabId 
    WHEN MATCHED AND EXISTS (
        -- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
        -- id not evaluated bacause it is database-generated on insert.
        -- RecordLastChangedUtc not evaluated as it should never match.
        SELECT d.Children,
               d.Color,
               d.Comments,
               d.Name,
               d.Reference,
               d.EntityStatus
        EXCEPT
        SELECT s.Children,
               s.Color,
               s.Comments,
               s.Name,
               s.Reference,
               s.EntityStatus
    )
    THEN UPDATE SET
        d.Children = s.Children,
		d.Color = s.Color,
		d.Comments = s.Comments,
        d.Name = s.Name,
		d.Reference = s.Reference,
        d.EntityStatus = s.EntityStatus,
        d.RecordLastChangedUtc = s.RecordLastChangedUtc
    WHEN NOT MATCHED THEN 
        INSERT (
			-- id is database-generated on insert.
            GeotabId, 
            Children, 
			Color, 
			Comments, 
            Name, 
			Reference, 
            EntityStatus, 
            RecordLastChangedUtc
        )
        VALUES (
			-- id is database-generated on insert.
            s.GeotabId, 
            s.Children, 
			s.Color, 
			s.Comments, 
            s.Name, 
			s.Reference, 
            s.EntityStatus, 
            s.RecordLastChangedUtc
        );
    
    -- If @SetEntityStatusDeletedForMissingGroups is 1 (true), set the EntityStatus to 0 (Deleted) for any
    -- records in the Groups2 table for which there is no corresponding record with the same GeotabId in the
    -- stg_Groups2 table:
    -- - only if stg_Groups2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected.
    IF @SetEntityStatusDeletedForMissingGroups = 1 AND EXISTS (SELECT 1 FROM dbo.stg_Groups2)
    BEGIN
        UPDATE d
        SET EntityStatus = 0,
            RecordLastChangedUtc = GETUTCDATE()
        FROM dbo.Groups2 d
        WHERE NOT EXISTS (
            SELECT 1 FROM dbo.stg_Groups2 s
            WHERE s.GeotabId = d.GeotabId
        )
        AND d.EntityStatus <> 0;
    END;
    
    -- Clear staging table.
    TRUNCATE TABLE dbo.stg_Groups2;
END;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Rules2 (change 1). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
-- ==========================================================================================
-- Description: 
--		Upserts records from the stg_Rules2 staging table to the Rules2 table and then
--		truncates the staging table. 
--
-- Notes:
--		- No transaction used as application should manage the transaction.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_Rules2]
	@SetEntityStatusDeletedForMissingRules BIT = 0
AS
BEGIN
    SET NOCOUNT ON;

    -- De-duplicate staging table by selecting the latest record per GeotabId (id is 
	-- auto-generated on insert). Note that RecordLastChangedUtc is set in the order in which 
	-- results are retrieved via GetFeed.
    WITH DeduplicatedStaging AS (
        SELECT *
        FROM (
            SELECT *,
                ROW_NUMBER() OVER (PARTITION BY GeotabId ORDER BY RecordLastChangedUtc DESC) AS rownum
            FROM dbo.stg_Rules2
        ) AS sub
        WHERE rownum = 1
    )

	-- Perform upsert.
    MERGE INTO dbo.Rules2 AS d
    USING DeduplicatedStaging AS s
	-- id is unique key, but GeotabId is the logical key for matching.
    ON d.GeotabId = s.GeotabId
    WHEN MATCHED AND EXISTS (
        -- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
        -- id not evaluated bacause it is database-generated on insert.
        -- RecordLastChangedUtc not evaluated as it should never match.
        SELECT d.ActiveFrom,
               d.ActiveTo,
               d.BaseType,
               d.Comment,
               d.[Condition],
               d.Groups,
               d.Name,
               d.Version,
               d.EntityStatus
        EXCEPT
        SELECT s.ActiveFrom,
               s.ActiveTo,
               s.BaseType,
               s.Comment,
               s.[Condition],
               s.Groups,
               s.Name,
               s.Version,
               s.EntityStatus
    )
    THEN UPDATE SET
        d.ActiveFrom = s.ActiveFrom,
        d.ActiveTo = s.ActiveTo,
        d.BaseType = s.BaseType,
        d.Comment = s.Comment,
		d.[Condition] = s.[Condition],
        d.Groups = s.Groups,
        d.Name = s.Name,
        d.Version = s.Version,
        d.EntityStatus = s.EntityStatus,
        d.RecordLastChangedUtc = s.RecordLastChangedUtc
    WHEN NOT MATCHED THEN 
        INSERT (
			-- id is database-generated on insert.
			GeotabId, 
			ActiveFrom, 
			ActiveTo, 
			BaseType,
			Comment, 
			[Condition], 
			Groups, 
			Name, 
			Version, 
			EntityStatus, 
			RecordLastChangedUtc
		)
        VALUES (
			-- id is database-generated on insert.
			s.GeotabId, 
			s.ActiveFrom, 
			s.ActiveTo, 
			s.BaseType, 
			s.Comment, 
			s.[Condition], 
			s.Groups, 
			s.Name, 
			s.Version,  
			s.EntityStatus, 
			s.RecordLastChangedUtc
		);

    -- If @SetEntityStatusDeletedForMissingRules is 1 (true), set the EntityStatus to 0 (Deleted) for any
    -- records in the Rules2 table for which there is no corresponding record with the same GeotabId in the
    -- stg_Rules2 table:
    -- - only if stg_Rules2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected;
    -- - never the sentinel record (id -1), which no feed returns.
    IF @SetEntityStatusDeletedForMissingRules = 1 AND EXISTS (SELECT 1 FROM dbo.stg_Rules2)
    BEGIN
		UPDATE d
		SET EntityStatus = 0,
			RecordLastChangedUtc = GETUTCDATE()
		FROM dbo.Rules2 d
		WHERE NOT EXISTS (
			SELECT 1 FROM dbo.stg_Rules2 s
			WHERE s.GeotabId = d.GeotabId
		)
		AND d.EntityStatus <> 0
		AND d.id <> -1;
    END;

    -- Clear staging table.
    TRUNCATE TABLE dbo.stg_Rules2;
END;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Diagnostics2 (change 1). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
-- ==========================================================================================
-- Description:
--      Upserts records from the stg_Diagnostics2 staging table to the Diagnostics2 table and
--		then truncates the staging table. If the @SetEntityStatusDeletedForMissingDiagnostics
--      parameter is set to 1 (true), the EntityStatus column will be set to 0 (Deleted) for
--      any records in the Diagnostics2 table for which there are no corresponding records
--		with the same ids in the stg_Diagnostics2 table. Additionally, inserts into
--		DiagnosticIds2 for inserts and updates to Diagnostics2 where there isn't already a
--		record for the subject GeotabGUIDString + GeotabId combination. Also performs
--		self-healing to restore any missing DiagnosticIds2 entries for active Diagnostics2
--		rows.
--
-- Notes:
--      - No transaction used as application should manage the transaction.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_Diagnostics2]
    @SetEntityStatusDeletedForMissingDiagnostics BIT = 0
AS
BEGIN
    SET NOCOUNT ON;
    
    -- Create temporary table to store merge output. Collation specified in case tempdb
	-- collation differs from that of this database.
	DROP TABLE IF EXISTS #TMP_MergeOutput;
    CREATE TABLE #TMP_MergeOutput (
        Action VARCHAR(10) COLLATE SQL_Latin1_General_CP1_CS_AS,
        GeotabGUIDString NVARCHAR(100) COLLATE SQL_Latin1_General_CP1_CS_AS,
		GeotabId NVARCHAR(100) COLLATE SQL_Latin1_General_CP1_CS_AS,
        HasShimId BIT,
        FormerShimGeotabGUIDString NVARCHAR(100) COLLATE SQL_Latin1_General_CP1_CS_AS,
		RecordLastChangedUtc DATETIME2(7) NOT NULL
    );
	CREATE INDEX IX_TMP_MergeOutput_GeotabGUIDString_GeotabId
	ON #TMP_MergeOutput (GeotabGUIDString, GeotabId);

    -- De-duplicate staging table by selecting the latest record per GeotabGUIDString  
    -- (GeotabGUIDString is used to uniquely identify MYG Diagnostics). Note that  
    -- RecordLastChangedUtc is set in the order in which results are retrieved via GetFeed.  
    WITH DeduplicatedStaging AS (
        SELECT *
        FROM (
            SELECT *,
                ROW_NUMBER() OVER (PARTITION BY GeotabGUIDString ORDER BY RecordLastChangedUtc DESC) AS rownum
            FROM dbo.stg_Diagnostics2
        ) AS sub
        WHERE rownum = 1
    )
    -- Perform upsert and store output in temporary table.
    MERGE INTO dbo.Diagnostics2 AS d
    USING DeduplicatedStaging AS s
    ON d.GeotabGUIDString = s.GeotabGUIDString
    WHEN MATCHED AND EXISTS (
        -- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
        -- OR d.RecordLastChangedUtc = s.RecordLastChangedUtc
        SELECT d.GeotabId,
               d.HasShimId,
               d.FormerShimGeotabGUIDString,
               d.ControllerId,
               d.DiagnosticCode,
               d.DiagnosticName,
               d.DiagnosticSourceId,
               d.DiagnosticSourceName,
               d.DiagnosticUnitOfMeasureId,
               d.DiagnosticUnitOfMeasureName,
               d.OBD2DTC,
               d.EntityStatus
        EXCEPT
        SELECT s.GeotabId,
               s.HasShimId,
               s.FormerShimGeotabGUIDString,
               s.ControllerId,
               s.DiagnosticCode,
               s.DiagnosticName,
               s.DiagnosticSourceId,
               s.DiagnosticSourceName,
               s.DiagnosticUnitOfMeasureId,
               s.DiagnosticUnitOfMeasureName,
               s.OBD2DTC,
               s.EntityStatus
    )
    THEN UPDATE SET
		d.GeotabId = s.GeotabId,
        d.HasShimId = s.HasShimId,
        d.FormerShimGeotabGUIDString = s.FormerShimGeotabGUIDString,
        d.ControllerId = s.ControllerId,
        d.DiagnosticCode = s.DiagnosticCode,
        d.DiagnosticName = s.DiagnosticName,
        d.DiagnosticSourceId = s.DiagnosticSourceId,
        d.DiagnosticSourceName = s.DiagnosticSourceName,
        d.DiagnosticUnitOfMeasureId = s.DiagnosticUnitOfMeasureId,
        d.DiagnosticUnitOfMeasureName = s.DiagnosticUnitOfMeasureName,
        d.OBD2DTC = s.OBD2DTC,
        d.EntityStatus = s.EntityStatus,
        d.RecordLastChangedUtc = s.RecordLastChangedUtc
    WHEN NOT MATCHED THEN  
        INSERT (
            GeotabGUIDString,
			GeotabId,
            HasShimId,
            FormerShimGeotabGUIDString,
            ControllerId,
            DiagnosticCode,
            DiagnosticName,
            DiagnosticSourceId,
            DiagnosticSourceName,
            DiagnosticUnitOfMeasureId,
            DiagnosticUnitOfMeasureName,
            OBD2DTC,
            EntityStatus,
            RecordLastChangedUtc
        )
        VALUES (
            s.GeotabGUIDString,
			s.GeotabId, 
            s.HasShimId,
            s.FormerShimGeotabGUIDString,
            s.ControllerId,
            s.DiagnosticCode,
            s.DiagnosticName,
            s.DiagnosticSourceId,
            s.DiagnosticSourceName,
            s.DiagnosticUnitOfMeasureId,
            s.DiagnosticUnitOfMeasureName,
            s.OBD2DTC,
            s.EntityStatus,
            s.RecordLastChangedUtc
        )
    OUTPUT $action, inserted.GeotabGUIDString, s.GeotabId, inserted.HasShimId, 
		inserted.FormerShimGeotabGUIDString, inserted.RecordLastChangedUtc INTO #TMP_MergeOutput;
    
    -- Insert into DiagnosticIds2 for inserts and updates to Diagnostics2 where there isn't
	-- already a record for the subject GeotabGUIDString + GeotabId combination.
    INSERT INTO dbo.DiagnosticIds2 (GeotabGUIDString, GeotabId, HasShimId, FormerShimGeotabGUIDString, RecordLastChangedUtc)
    SELECT GeotabGUIDString, GeotabId, HasShimId, FormerShimGeotabGUIDString, RecordLastChangedUtc
    FROM #TMP_MergeOutput
    WHERE Action IN ('INSERT', 'UPDATE')
    AND NOT EXISTS (
        SELECT 1
        FROM dbo.DiagnosticIds2 di
        WHERE di.GeotabGUIDString = #TMP_MergeOutput.GeotabGUIDString
			AND di.GeotabId = #TMP_MergeOutput.GeotabId
    );

    -- Self-heal: Restore missing DiagnosticIds2 entries for any active Diagnostics2
    -- rows. This covers the case where DiagnosticIds2 rows were deleted but the
    -- parent Diagnostics2 rows remain unchanged and thus were not captured by the
    -- MERGE output above.
    INSERT INTO dbo.DiagnosticIds2 (GeotabGUIDString, GeotabId, HasShimId, FormerShimGeotabGUIDString, RecordLastChangedUtc)
    SELECT d.GeotabGUIDString, d.GeotabId, d.HasShimId, d.FormerShimGeotabGUIDString, GETUTCDATE()
    FROM dbo.Diagnostics2 d
    WHERE d.EntityStatus = 1
    AND NOT EXISTS (
        SELECT 1 FROM dbo.DiagnosticIds2 di
        WHERE di.GeotabGUIDString = d.GeotabGUIDString
            AND di.GeotabId = d.GeotabId
    );

    -- If @SetEntityStatusDeletedForMissingDiagnostics is 1 (true), set the EntityStatus to 0 (Deleted) for any
    -- records in the Diagnostics2 table for which there is no corresponding record with the same
    -- GeotabGUIDString in the stg_Diagnostics2 table:
    -- - only if stg_Diagnostics2 holds rows: a merge repeated after one that already ran (a commit retried
    --   because its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected.
    IF @SetEntityStatusDeletedForMissingDiagnostics = 1 AND EXISTS (SELECT 1 FROM dbo.stg_Diagnostics2)
    BEGIN
        UPDATE d
        SET EntityStatus = 0,
            RecordLastChangedUtc = GETUTCDATE()
        FROM dbo.Diagnostics2 d
        WHERE NOT EXISTS (
            SELECT 1 FROM dbo.stg_Diagnostics2 s
            WHERE s.GeotabGUIDString = d.GeotabGUIDString
        )
        AND d.EntityStatus <> 0;
    END;
    
    -- Clear staging table.
    TRUNCATE TABLE dbo.stg_Diagnostics2;
    
    -- Drop temporary table
    DROP TABLE IF EXISTS #TMP_MergeOutput;
END;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_DVIRLogs2 (change 3). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DVIRLogs2 staging table to the DVIRLogs2
--   table and then truncates the staging table. Handles changes to the DateTime 
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--  - Uses a multi-step process (DELETE movers + MERGE) within a transaction.
--  - Handles moving child (DVIRDefects2) and grandchild (DVIRDefectRemarks2) records as well
-- 	  to prevent foreign key violations.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_DVIRLogs2]
AS
BEGIN
    SET NOCOUNT ON;

	-- Create temporary table to store IDs of any records where DateTime has changed.
	DROP TABLE IF EXISTS #TMP_MovedRecordIds;
	CREATE TABLE #TMP_MovedRecordIds (id uniqueidentifier PRIMARY KEY);
	
	-- Create temporary table to store the de-duplicated staging table data. Add a rownum
	-- column so that it is not necessary to list all columns when populating this table.
	DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
	SELECT *, 
		CAST(NULL AS INT) AS rownum  
	INTO #TMP_DeduplicatedStagingData
	FROM dbo.stg_DVIRLogs2
	WHERE 1 = 0;

	BEGIN TRY
		BEGIN TRANSACTION;

		-- De-duplicate staging table by selecting the latest record per id.
		-- Uses ROW_NUMBER() partitioned by id, ordering by RecordLastChangedUtc descending.
		INSERT INTO #TMP_DeduplicatedStagingData
		SELECT *
		FROM (
			SELECT
				stg.*,
				ROW_NUMBER() OVER (PARTITION BY stg.id ORDER BY stg.RecordLastChangedUtc DESC) AS rownum
			FROM dbo.stg_DVIRLogs2 stg
		) AS sub
		WHERE sub.rownum = 1;

        -- Identify records where DateTime has changed.
        INSERT INTO #TMP_MovedRecordIds (id)
        SELECT s.id
        FROM #TMP_DeduplicatedStagingData s
        INNER JOIN dbo.DVIRLogs2 d ON s.id = d.id
        WHERE s.[DateTime] <> d.[DateTime];
		
		-- Save into a temporary table any DVIRDefectRemarks2 records that are grandchildren 
		-- of DVIRLogs2 records that are moving.
		DROP TABLE IF EXISTS #TMP_DVIRDefectRemarks2ToReattach;
		SELECT r.*
        INTO #TMP_DVIRDefectRemarks2ToReattach
        FROM dbo.DVIRDefectRemarks2 r
        INNER JOIN dbo.DVIRDefects2 d ON r.DVIRDefectId = d.id
        INNER JOIN #TMP_MovedRecordIds m ON d.DVIRLogId = m.id;
		
		-- Save into a temporary table any DVIRDefects2 records that are children 
		-- of DVIRLogs2 records that are moving.
		DROP TABLE IF EXISTS #TMP_DVIRDefects2ToReattach
		SELECT d.*
        INTO #TMP_DVIRDefects2ToReattach
        FROM dbo.DVIRDefects2 d
        INNER JOIN #TMP_MovedRecordIds m ON d.DVIRLogId = m.id;		
		
		-- Detach (delete) any DVIRDefectRemarks2 records that are grandchildren
		-- of DVIRLogs2 records that are moving.
        DELETE r
        FROM dbo.DVIRDefectRemarks2 AS r
        INNER JOIN #TMP_DVIRDefectRemarks2ToReattach m ON r.id = m.id;

		-- Detach (delete) any DVIRDefects2 records that are children
		-- of DVIRLogs2 records that are moving.
		DELETE d
        FROM dbo.DVIRDefects2 AS d
        INNER JOIN #TMP_DVIRDefects2ToReattach m ON d.id = m.id;

        -- Delete the old versions of these records from the target table.
        DELETE d
        FROM dbo.DVIRLogs2 AS d
        INNER JOIN #TMP_MovedRecordIds m ON d.id = m.id;

		-- Perform upsert.
		MERGE INTO dbo.DVIRLogs2 AS d
		USING #TMP_DeduplicatedStagingData AS s
		-- id is unique key and logical key for matching. 
		ON d.id = s.id
		WHEN MATCHED AND EXISTS (
			-- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
			-- DateTime not evaluated because movers were deleted.
			-- RecordLastChangedUtc not evaluated as it should never match.
			SELECT d.GeotabId,
			       d.AuthorityAddress,
			       d.AuthorityName,
			       d.CertifiedByUserId,
			       d.CertifiedDate,
			       d.CertifyRemark,
			       d.DeviceId,
			       d.DriverId,
			       d.DriverRemark,
			       d.DurationTicks,
			       d.EngineHours,
			       d.IsSafeToOperate,
			       d.LoadHeight,
			       d.LoadWidth,
			       d.LocationLatitude,
			       d.LocationLongitude,
			       d.LogType,
			       d.Odometer,
			       d.RepairDate,
			       d.RepairedByUserId,
			       d.RepairRemark,
			       d.Version
			EXCEPT
			SELECT s.GeotabId,
			       s.AuthorityAddress,
			       s.AuthorityName,
			       s.CertifiedByUserId,
			       s.CertifiedDate,
			       s.CertifyRemark,
			       s.DeviceId,
			       s.DriverId,
			       s.DriverRemark,
			       s.DurationTicks,
			       s.EngineHours,
			       s.IsSafeToOperate,
			       s.LoadHeight,
			       s.LoadWidth,
			       s.LocationLatitude,
			       s.LocationLongitude,
			       s.LogType,
			       s.Odometer,
			       s.RepairDate,
			       s.RepairedByUserId,
			       s.RepairRemark,
			       s.Version
		)
		THEN UPDATE SET
            d.GeotabId = s.GeotabId,
            d.AuthorityAddress = s.AuthorityAddress,
            d.AuthorityName = s.AuthorityName,
            d.CertifiedByUserId = s.CertifiedByUserId,
            d.CertifiedDate = s.CertifiedDate,
            d.CertifyRemark = s.CertifyRemark,
            d.[DateTime] = s.[DateTime],
            d.DeviceId = s.DeviceId,
            d.DriverId = s.DriverId,
            d.DriverRemark = s.DriverRemark,
            d.DurationTicks = s.DurationTicks,
            d.EngineHours = s.EngineHours,
            d.IsSafeToOperate = s.IsSafeToOperate,
            d.LoadHeight = s.LoadHeight,
            d.LoadWidth = s.LoadWidth,
            d.LocationLatitude = s.LocationLatitude,
            d.LocationLongitude = s.LocationLongitude,
            d.LogType = s.LogType,
            d.Odometer = s.Odometer,
            d.RepairDate = s.RepairDate,
            d.RepairedByUserId = s.RepairedByUserId,
            d.RepairRemark = s.RepairRemark,
            d.[Version] = s.[Version],
            d.RecordLastChangedUtc = s.RecordLastChangedUtc
		WHEN NOT MATCHED BY TARGET THEN
			-- Inserts new records AND records whose DateTime changed (deleted above).
			INSERT (
                id, 
				GeotabId, 
				AuthorityAddress, 
				AuthorityName, 
				CertifiedByUserId, 
				CertifiedDate, 
				CertifyRemark,
                [DateTime], 
				DeviceId, 
				DriverId, 
				DriverRemark, 
				DurationTicks, 
				EngineHours, 
				IsSafeToOperate,
                LoadHeight, 
				LoadWidth, 
				LocationLatitude, 
				LocationLongitude, 
				LogType, 
				Odometer, 
				RepairDate,
                RepairedByUserId, 
				RepairRemark, 
				[Version], 
				RecordLastChangedUtc
			)
			VALUES (
                s.id, 
				s.GeotabId, 
				s.AuthorityAddress, 
				s.AuthorityName, 
				s.CertifiedByUserId, 
				s.CertifiedDate, 
				s.CertifyRemark,
                s.[DateTime],
				s.DeviceId, 
				s.DriverId, 
				s.DriverRemark, 
				s.DurationTicks, 
				s.EngineHours, 
				s.IsSafeToOperate,
                s.LoadHeight, 
				s.LoadWidth, 
				s.LocationLatitude, 
				s.LocationLongitude, 
				s.LogType, 
				s.Odometer, 
				s.RepairDate,
                s.RepairedByUserId, 
				s.RepairRemark, 
				s.[Version], 
				s.RecordLastChangedUtc
			);

		-- Re-attach (insert) any DVIRDefects2 records that are children of DVIRLogs2 records that moved.
        INSERT INTO dbo.DVIRDefects2 (
            [id], 
			[GeotabId], 
			[DVIRLogId], 
			[DVIRLogDateTime], 
			[DefectListAssetType], 
			[DefectListId],
            [DefectListName], 
			[PartId], 
			[PartName], 
			[DefectId], 
			[DefectName], 
			[DefectSeverityId],
            [RepairDateTime], 
			[RepairStatusId], 
			[RepairUserId], 
			[RecordLastChangedUtc]
        )
        SELECT
            r.id, 
			r.GeotabId, 
			r.DVIRLogId, 
			s.[DateTime], -- Use the NEW partition key from the staged parent
			r.DefectListAssetType, 
			r.DefectListId,
            r.DefectListName, 
			r.PartId, 
			r.PartName, 
			r.DefectId, 
			r.DefectName, 
			r.DefectSeverityId,
            r.RepairDateTime, 
			r.RepairStatusId, 
			r.RepairUserId, 
			s.RecordLastChangedUtc -- Written again now: use the staged parent's stamp, not the old one
        FROM #TMP_DVIRDefects2ToReattach r
        INNER JOIN #TMP_DeduplicatedStagingData s ON r.DVIRLogId = s.id;		

		-- Re-attach (insert) any DVIRDefectRemarks2 records that are grandchildren of DVIRLogs2 records that moved.
        INSERT INTO dbo.DVIRDefectRemarks2 (
            [id], 
			[GeotabId], 
			[DVIRDefectId], 
			[DVIRLogDateTime], 
			[DateTime],
            [Remark], 
			[RemarkUserId], 
			[RecordLastChangedUtc]
        )
        SELECT
            r.id, 
			r.GeotabId, 
			r.DVIRDefectId, 
			s.[DateTime], -- Use the NEW partition key from the staged parent
			r.[DateTime],
            r.Remark, 
			r.RemarkUserId, 
			s.RecordLastChangedUtc -- Written again now: use the staged parent's stamp, not the old one
        FROM #TMP_DVIRDefectRemarks2ToReattach r
        INNER JOIN #TMP_DVIRDefects2ToReattach d ON r.DVIRDefectId = d.id
        INNER JOIN #TMP_DeduplicatedStagingData s ON d.DVIRLogId = s.id;

		-- Clear staging table.
		TRUNCATE TABLE dbo.stg_DVIRLogs2;
	
		-- Drop temporary tables.
		DROP TABLE IF EXISTS #TMP_MovedRecordIds;
		DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
        DROP TABLE IF EXISTS #TMP_DVIRDefects2ToReattach;
        DROP TABLE IF EXISTS #TMP_DVIRDefectRemarks2ToReattach;
		
		-- Commit transaction if all steps successful.
        COMMIT TRANSACTION;
		
	END TRY
	BEGIN CATCH
		-- Rollback transaction if an error occurred.
        IF @@TRANCOUNT > 0
			ROLLBACK TRANSACTION;
			
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS #TMP_MovedRecordIds;
		DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
        DROP TABLE IF EXISTS #TMP_DVIRDefects2ToReattach;
        DROP TABLE IF EXISTS #TMP_DVIRDefectRemarks2ToReattach;
		
        -- Rethrow the error.
        THROW;
	END CATCH
END;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_DVIRDefects2 (change 3). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
-- ==========================================================================================
-- Description:
--     Upserts records from the stg_DVIRDefects2 staging table to the DVIRDefects2
--     table and then truncates the staging table. Handles de-duplication of staging records 
--     based on id and RecordLastChangedUtc. Handles changes to the DVIRLogDateTime 
--     (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + MERGE) within a transaction.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_DVIRDefects2]
AS
BEGIN
    SET NOCOUNT ON;

	-- Create temporary table to store IDs of any records where DVIRLogDateTime has changed.
	DROP TABLE IF EXISTS #TMP_MovedRecordIds;
	CREATE TABLE #TMP_MovedRecordIds (id uniqueidentifier PRIMARY KEY);

	-- Create temporary table to store the de-duplicated staging table data. Add a rownum
	-- column so that it is not necessary to list all columns when populating this table.
	DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
	SELECT *, 
		CAST(NULL AS INT) AS rownum  
	INTO #TMP_DeduplicatedStagingData
	FROM dbo.stg_DVIRDefects2
	WHERE 1 = 0;

    BEGIN TRY
        BEGIN TRANSACTION;

		-- De-duplicate staging table by selecting the latest record per id.
		-- Uses ROW_NUMBER() partitioned by id, ordering by RecordLastChangedUtc descending.
		INSERT INTO #TMP_DeduplicatedStagingData
		SELECT *
		FROM (
			SELECT
				stg.*,
				ROW_NUMBER() OVER (PARTITION BY stg.id ORDER BY stg.RecordLastChangedUtc DESC) AS rownum
			FROM dbo.stg_DVIRDefects2 stg
		) AS sub
		WHERE sub.rownum = 1;

        -- Identify records where DVIRLogDateTime has changed.
        INSERT INTO #TMP_MovedRecordIds (id)
        SELECT s.id
        FROM #TMP_DeduplicatedStagingData s
        INNER JOIN dbo.DVIRDefects2 d ON s.id = d.id
        WHERE s.DVIRLogDateTime <> d.DVIRLogDateTime;
		
		-- Save into a temporary table any DVIRDefectRemarks2 records that are children
		-- of DVIRDefects2 records that are moving.
		DROP TABLE IF EXISTS #TMP_DVIRDefectRemarks2ToReattach;
        SELECT r.*
        INTO #TMP_DVIRDefectRemarks2ToReattach
        FROM dbo.DVIRDefectRemarks2 r
        INNER JOIN #TMP_MovedRecordIds m ON r.DVIRDefectId = m.id; 
		
		-- Detach (delete) any DVIRDefectRemarks2 records that are children of DVIRDefects2 records that are moving.
        DELETE r
        FROM dbo.DVIRDefectRemarks2 AS r
        INNER JOIN #TMP_DVIRDefectRemarks2ToReattach m ON r.id = m.id;		

        -- Delete the old versions of these records from the target table.
        DELETE d
        FROM dbo.DVIRDefects2 AS d
        INNER JOIN #TMP_MovedRecordIds m ON d.id = m.id;

        -- Perform upsert.
        MERGE INTO dbo.DVIRDefects2 AS d
        USING #TMP_DeduplicatedStagingData AS s
        ON d.id = s.id
        WHEN MATCHED AND EXISTS (
            -- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
            -- DVIRLogDateTime not evaluated because movers were deleted.
            -- RecordLastChangedUtc not evaluated as it should never match.
            SELECT d.GeotabId,
                   d.DVIRLogId,
                   d.DefectListAssetType,
                   d.DefectListId,
                   d.DefectListName,
                   d.PartId,
                   d.PartName,
                   d.DefectId,
                   d.DefectName,
                   d.DefectSeverityId,
                   d.RepairDateTime,
                   d.RepairStatusId,
                   d.RepairUserId
            EXCEPT
            SELECT s.GeotabId,
                   s.DVIRLogId,
                   s.DefectListAssetType,
                   s.DefectListId,
                   s.DefectListName,
                   s.PartId,
                   s.PartName,
                   s.DefectId,
                   s.DefectName,
                   s.DefectSeverityId,
                   s.RepairDateTime,
                   s.RepairStatusId,
                   s.RepairUserId
        )
        THEN UPDATE SET
            d.GeotabId = s.GeotabId,
            d.DVIRLogId = s.DVIRLogId,
            d.DVIRLogDateTime = s.DVIRLogDateTime,
            d.DefectListAssetType = s.DefectListAssetType,
            d.DefectListId = s.DefectListId,
            d.DefectListName = s.DefectListName,
            d.PartId = s.PartId,
            d.PartName = s.PartName,
            d.DefectId = s.DefectId,
            d.DefectName = s.DefectName,
            d.DefectSeverityId = s.DefectSeverityId,
            d.RepairDateTime = s.RepairDateTime,
            d.RepairStatusId = s.RepairStatusId,
            d.RepairUserId = s.RepairUserId,
            d.RecordLastChangedUtc = s.RecordLastChangedUtc
        WHEN NOT MATCHED BY TARGET THEN
			-- Inserts new records AND records whose DVIRLogDateTime changed (deleted above).
            INSERT (
                [id],
                [GeotabId],
                [DVIRLogId],
                [DVIRLogDateTime],
                [DefectListAssetType],
                [DefectListId],
                [DefectListName],
                [PartId],
                [PartName],
                [DefectId],
                [DefectName],
                [DefectSeverityId],
                [RepairDateTime],
                [RepairStatusId],
                [RepairUserId],
                [RecordLastChangedUtc]
            )
            VALUES (
                s.[id],
                s.[GeotabId],
                s.[DVIRLogId],
                s.[DVIRLogDateTime],
                s.[DefectListAssetType],
                s.[DefectListId],
                s.[DefectListName],
                s.[PartId],
                s.[PartName],
                s.[DefectId],
                s.[DefectName],
                s.[DefectSeverityId],
                s.[RepairDateTime],
                s.[RepairStatusId],
                s.[RepairUserId],
                s.[RecordLastChangedUtc]
            );

        -- Re-attach (insert) any DVIRDefectRemarks2 records that are children of DVIRDefects2 records that moved.
        INSERT INTO dbo.DVIRDefectRemarks2 (
            [id], [GeotabId], [DVIRDefectId], [DVIRLogDateTime], [DateTime], 
            [Remark], [RemarkUserId], [RecordLastChangedUtc]
        )
        SELECT 
            r.id, 
            r.GeotabId, 
            r.DVIRDefectId, 
            s.DVIRLogDateTime, -- Use the NEW partition key from the staged parent
            r.[DateTime],
            r.Remark, 
            r.RemarkUserId, 
            s.RecordLastChangedUtc -- Written again now: use the staged parent's stamp, not the old one
        FROM #TMP_DVIRDefectRemarks2ToReattach r
        INNER JOIN #TMP_DeduplicatedStagingData s ON r.DVIRDefectId = s.id;

        -- Clear staging table.
        TRUNCATE TABLE dbo.stg_DVIRDefects2;
    
        -- Drop temporary tables.
        DROP TABLE IF EXISTS #TMP_MovedRecordIds;
        DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
		DROP TABLE IF EXISTS #TMP_DVIRDefectRemarks2ToReattach;
        
		-- Commit transaction if all steps successful.
        COMMIT TRANSACTION;
        
    END TRY
    BEGIN CATCH
		-- Rollback transaction if an error occurred.
        IF @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;
        
		-- Ensure temporary table cleanup on error.
        DROP TABLE IF EXISTS #TMP_MovedRecordIds;
        DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
		DROP TABLE IF EXISTS #TMP_DVIRDefectRemarks2ToReattach;
        
        -- Rethrow the error.
        THROW;
    END CATCH
END;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Trips2 (change 4): it sets EntityStatus from DeletedDateTime, 0
-- (Deleted) when the trip has been deleted in MyGeotab, otherwise 1 (Active); a change
-- of GeotabId alone is a change; one row per trip is updated when a trip is stored
-- twice; a tie of RecordLastChangedUtc goes to the record staged later; and a change
-- of a nullable column between NULL and a value is seen, whatever the value. The batch
-- below is kept identical to the procedure's last definition in
-- MSSQL_CumulativeSchemaCreation.sql, so that both install paths store the same procedure.
GO
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_Trips2]
AS
BEGIN
    SET NOCOUNT ON;

    -- De-duplicate staging table by selecting the latest record per natural key (DeviceId + Start).
	-- Note that RecordLastChangedUtc is set in the order in which results are retrieved via GetFeed.
	-- Of two staged records with the same RecordLastChangedUtc, the one staged later (higher id)
	-- is kept: staging rows are written in feed order.
    WITH DeduplicatedStaging AS (
        SELECT *,
            -- EntityStatus is derived from DeletedDateTime, not taken from staging: 0 (Deleted) when the trip
            -- has been deleted in MyGeotab, otherwise 1 (Active).
            CASE WHEN DeletedDateTime IS NULL THEN 1 ELSE 0 END AS DerivedEntityStatus
        FROM (
            SELECT *,
                ROW_NUMBER() OVER (PARTITION BY DeviceId, [Start] ORDER BY RecordLastChangedUtc DESC, id DESC) AS rownum
            FROM dbo.stg_Trips2
        ) AS sub
        WHERE rownum = 1
    ),
    -- One Trips2 row per staged Trip is the target: the row that already has the derived
    -- EntityStatus or, if none has, the Trip's newest row. The unique key allows one row per
    -- DeviceId + Start + EntityStatus, so a Trip with two rows (possible after a hand-made
    -- change) never has two rows updated or a status that another row has. With no stored
    -- row, TargetId is NULL and the Trip is inserted.
    StagingWithTarget AS (
        SELECT s.*, t.id AS TargetId
        FROM DeduplicatedStaging AS s
        OUTER APPLY (
            SELECT TOP (1) d.id
            FROM dbo.Trips2 AS d
            WHERE d.DeviceId = s.DeviceId
                AND d.[Start] = s.[Start]
            ORDER BY CASE WHEN d.EntityStatus = s.DerivedEntityStatus THEN 0 ELSE 1 END, d.id DESC
        ) AS t
    )

	-- Perform upsert.
    MERGE dbo.Trips2 AS d
    USING StagingWithTarget AS s
	-- DeviceId + Start is the logical key for matching; id picks the one target row.
    ON d.DeviceId = s.DeviceId
       AND d.[Start] = s.[Start]
       AND d.id = s.TargetId
	WHEN MATCHED AND EXISTS (
		-- The change test. EXCEPT compares the two rows as IS DISTINCT FROM does (IS DISTINCT FROM
		-- itself needs SQL Server 2022; EXCEPT works on 2019): two NULLs are equal and NULL differs from every value. Comparing
		-- ISNULL(column, sentinel) instead missed a change between NULL and the sentinel, which
		-- can be a real value: -1 is the NoUser DriverId, 0 is false.
		-- id is database-generated on insert.
		-- GeotabId is included: it is NOT a unique identifier for a Trip, as each version of a
		-- Trip that MyGeotab sends has a different GeotabId, and the row keeps the latest one.
		-- RecordLastChangedUtc not evaluated as it should never match.
		SELECT d.AfterHoursDistance,
		       d.AfterHoursDrivingDurationTicks,
		       d.AfterHoursEnd,
		       d.AfterHoursStart,
		       d.AfterHoursStopDurationTicks,
		       d.AverageSpeed,
		       d.DeletedDateTime,
		       d.Distance,
		       d.DriverId,
		       d.DrivingDurationTicks,
		       d.EngineHours,
		       d.GeotabId,
		       d.IdlingDurationTicks,
		       d.MaximumSpeed,
		       d.NextTripStart,
		       d.Odometer,
		       d.SpeedRange1,
		       d.SpeedRange1DurationTicks,
		       d.SpeedRange2,
		       d.SpeedRange2DurationTicks,
		       d.SpeedRange3,
		       d.SpeedRange3DurationTicks,
		       d.[Stop],
		       d.StopDurationTicks,
		       d.StopPointX,
		       d.StopPointY,
		       d.WorkDistance,
		       d.WorkDrivingDurationTicks,
		       d.WorkStopDurationTicks,
		       d.EntityStatus
		EXCEPT
		SELECT s.AfterHoursDistance,
		       s.AfterHoursDrivingDurationTicks,
		       s.AfterHoursEnd,
		       s.AfterHoursStart,
		       s.AfterHoursStopDurationTicks,
		       s.AverageSpeed,
		       s.DeletedDateTime,
		       s.Distance,
		       s.DriverId,
		       s.DrivingDurationTicks,
		       s.EngineHours,
		       s.GeotabId,
		       s.IdlingDurationTicks,
		       s.MaximumSpeed,
		       s.NextTripStart,
		       s.Odometer,
		       s.SpeedRange1,
		       s.SpeedRange1DurationTicks,
		       s.SpeedRange2,
		       s.SpeedRange2DurationTicks,
		       s.SpeedRange3,
		       s.SpeedRange3DurationTicks,
		       s.[Stop],
		       s.StopDurationTicks,
		       s.StopPointX,
		       s.StopPointY,
		       s.WorkDistance,
		       s.WorkDrivingDurationTicks,
		       s.WorkStopDurationTicks,
		       s.DerivedEntityStatus
	)
	THEN UPDATE SET
		-- GeotabId gets updated to that of the latest update for the subject Trip.
		d.GeotabId = s.GeotabId,
		d.AfterHoursDistance = s.AfterHoursDistance,
		d.AfterHoursDrivingDurationTicks = s.AfterHoursDrivingDurationTicks,
		d.AfterHoursEnd = s.AfterHoursEnd,
		d.AfterHoursStart = s.AfterHoursStart,
		d.AfterHoursStopDurationTicks = s.AfterHoursStopDurationTicks,
		d.AverageSpeed = s.AverageSpeed,
		d.DeletedDateTime = s.DeletedDateTime,
		d.Distance = s.Distance,
		d.DriverId = s.DriverId,
		d.DrivingDurationTicks = s.DrivingDurationTicks,
		d.EngineHours = s.EngineHours,
		d.IdlingDurationTicks = s.IdlingDurationTicks,
		d.MaximumSpeed = s.MaximumSpeed,
		d.NextTripStart = s.NextTripStart,
		d.Odometer = s.Odometer,
		d.SpeedRange1 = s.SpeedRange1,
		d.SpeedRange1DurationTicks = s.SpeedRange1DurationTicks,
		d.SpeedRange2 = s.SpeedRange2,
		d.SpeedRange2DurationTicks = s.SpeedRange2DurationTicks,
		d.SpeedRange3 = s.SpeedRange3,
		d.SpeedRange3DurationTicks = s.SpeedRange3DurationTicks,
		d.[Stop] = s.[Stop],
		d.StopDurationTicks = s.StopDurationTicks,
		d.StopPointX = s.StopPointX,
		d.StopPointY = s.StopPointY,
		d.WorkDistance = s.WorkDistance,
		d.WorkDrivingDurationTicks = s.WorkDrivingDurationTicks,
		d.WorkStopDurationTicks = s.WorkStopDurationTicks,
		d.EntityStatus = s.DerivedEntityStatus,
		d.RecordLastChangedUtc = s.RecordLastChangedUtc
    WHEN NOT MATCHED THEN
        INSERT (
            GeotabId,
            AfterHoursDistance,
            AfterHoursDrivingDurationTicks,
            AfterHoursEnd,
            AfterHoursStart,
            AfterHoursStopDurationTicks,
            AverageSpeed,
            DeletedDateTime,
            DeviceId,
            Distance,
            DriverId,
            DrivingDurationTicks,
            EngineHours,
            IdlingDurationTicks,
            MaximumSpeed,
            NextTripStart,
            Odometer,
            SpeedRange1,
            SpeedRange1DurationTicks,
            SpeedRange2,
            SpeedRange2DurationTicks,
            SpeedRange3,
            SpeedRange3DurationTicks,
            [Start],
            [Stop],
            StopDurationTicks,
            StopPointX,
            StopPointY,
            WorkDistance,
            WorkDrivingDurationTicks,
            WorkStopDurationTicks,
            EntityStatus,
            RecordLastChangedUtc
        )
        VALUES (
            s.GeotabId,
            s.AfterHoursDistance,
            s.AfterHoursDrivingDurationTicks,
            s.AfterHoursEnd,
            s.AfterHoursStart,
            s.AfterHoursStopDurationTicks,
            s.AverageSpeed,
            s.DeletedDateTime,
            s.DeviceId,
            s.Distance,
            s.DriverId,
            s.DrivingDurationTicks,
            s.EngineHours,
            s.IdlingDurationTicks,
            s.MaximumSpeed,
            s.NextTripStart,
            s.Odometer,
            s.SpeedRange1,
            s.SpeedRange1DurationTicks,
            s.SpeedRange2,
            s.SpeedRange2DurationTicks,
            s.SpeedRange3,
            s.SpeedRange3DurationTicks,
            s.[Start],
            s.[Stop],
            s.StopDurationTicks,
            s.StopPointX,
            s.StopPointY,
            s.WorkDistance,
            s.WorkDrivingDurationTicks,
            s.WorkStopDurationTicks,
            s.DerivedEntityStatus,
            s.RecordLastChangedUtc
        );

    -- Clear staging table.
    TRUNCATE TABLE [dbo].[stg_Trips2];
END
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_DriverChanges2 (change 7). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DriverChanges2 staging table to the DriverChanges2
--   table and then truncates the staging table. Handles changes to the DateTime 
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--  - Uses a multi-step process (DELETE movers + MERGE) within a transaction.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_DriverChanges2]
AS
BEGIN
    SET NOCOUNT ON;

	-- Create temporary table to store IDs of any records where DateTime has changed.
	DROP TABLE IF EXISTS #TMP_MovedRecordIds;
	CREATE TABLE #TMP_MovedRecordIds (id uniqueidentifier PRIMARY KEY);
	
	-- Create temporary table to store the de-duplicated staging table data. Add a rownum
	-- column so that it is not necessary to list all columns when populating this table.
	DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
	SELECT *, 
		CAST(NULL AS INT) AS rownum  
	INTO #TMP_DeduplicatedStagingData
	FROM dbo.stg_DriverChanges2
	WHERE 1 = 0;

	BEGIN TRY
		BEGIN TRANSACTION;

		-- De-duplicate staging table by selecting the latest record per id.
		-- Uses ROW_NUMBER() partitioned by id, ordering by RecordLastChangedUtc descending.
		INSERT INTO #TMP_DeduplicatedStagingData
		SELECT *
		FROM (
			SELECT
				stg.*,
				ROW_NUMBER() OVER (PARTITION BY stg.id ORDER BY stg.RecordLastChangedUtc DESC) AS rownum
			FROM dbo.stg_DriverChanges2 stg
		) AS sub
		WHERE sub.rownum = 1;

        -- Identify records where StartTime has changed.
        INSERT INTO #TMP_MovedRecordIds (id)
        SELECT s.id
        FROM #TMP_DeduplicatedStagingData s
        INNER JOIN dbo.DriverChanges2 d ON s.id = d.id
        WHERE s.[DateTime] <> d.[DateTime];

        -- Delete the old versions of these records from the target table.
        DELETE d
        FROM dbo.DriverChanges2 AS d
        INNER JOIN #TMP_MovedRecordIds m ON d.id = m.id;

		-- Perform upsert.
		MERGE INTO dbo.DriverChanges2 AS d
		USING #TMP_DeduplicatedStagingData AS s
		-- id is unique key and logical key for matching. 
		ON d.id = s.id
		WHEN MATCHED AND EXISTS (
			-- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
			-- DateTime not evaluated because movers were deleted.
			-- RecordLastChangedUtc not evaluated as it should never match.
			SELECT d.GeotabId,
			       d.DeviceId,
			       d.DriverId,
			       d.[Type],
			       d.[Version]
			EXCEPT
			SELECT s.GeotabId,
			       s.DeviceId,
			       s.DriverId,
			       s.[Type],
			       s.[Version]
		)
		THEN UPDATE SET
			d.GeotabId = s.GeotabId,
			d.[DateTime] = s.[DateTime],
			d.DeviceId = s.DeviceId,
			d.DriverId = s.DriverId,
			d.[Type] = s.[Type],
			d.[Version] = s.[Version],
			d.RecordLastChangedUtc = s.RecordLastChangedUtc
		WHEN NOT MATCHED BY TARGET THEN
			-- Inserts new records AND records whose StartTime changed (deleted above).
			INSERT (
				id,
				GeotabId,
				[DateTime],
				DeviceId,
				DriverId,
				[Type],
				[Version],
				RecordLastChangedUtc
			)
			VALUES (
				s.id,
				s.GeotabId,
				s.[DateTime],
				s.DeviceId,
				s.DriverId,
				s.[Type],
				s.[Version],
				s.RecordLastChangedUtc
			);

		-- Clear staging table.
		TRUNCATE TABLE dbo.stg_DriverChanges2;
	
		-- Drop temporary tables.
		DROP TABLE IF EXISTS #TMP_MovedRecordIds;
		DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
		
		-- Commit transaction if all steps successful.
        COMMIT TRANSACTION;
		
	END TRY
	BEGIN CATCH
		-- Rollback transaction if an error occurred.
        IF @@TRANCOUNT > 0
			ROLLBACK TRANSACTION;
			
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS #TMP_MovedRecordIds;
		DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
		
        -- Rethrow the error.
        THROW;
	END CATCH
END;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_ChargeEvents2 (change 12). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_ChargeEvents2 staging table to the ChargeEvents2
--   table and then truncates the staging table. Handles changes to the StartTime 
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--  - Uses a multi-step process (DELETE movers + MERGE) within a transaction.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_ChargeEvents2]
AS
BEGIN
    SET NOCOUNT ON;

	-- Create temporary table to store IDs of any records where StartTime has changed.
	DROP TABLE IF EXISTS #TMP_MovedRecordIds;
	CREATE TABLE #TMP_MovedRecordIds (id uniqueidentifier PRIMARY KEY);
	
	-- Create temporary table to store the de-duplicated staging table data. Add a rownum
	-- column so that it is not necessary to list all columns when populating this table.
	DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
	SELECT *, 
		CAST(NULL AS INT) AS rownum  
	INTO #TMP_DeduplicatedStagingData
	FROM dbo.stg_ChargeEvents2
	WHERE 1 = 0;

	BEGIN TRY
		BEGIN TRANSACTION;

		-- De-duplicate staging table by selecting the latest record per id.
		-- Uses ROW_NUMBER() partitioned by id, ordering by RecordLastChangedUtc descending.
		INSERT INTO #TMP_DeduplicatedStagingData
		SELECT *
		FROM (
			SELECT
				stg.*,
				ROW_NUMBER() OVER (PARTITION BY stg.id ORDER BY stg.RecordLastChangedUtc DESC) AS rownum
			FROM dbo.stg_ChargeEvents2 stg
		) AS sub
		WHERE sub.rownum = 1;
		
        -- Identify records where StartTime has changed.
        INSERT INTO #TMP_MovedRecordIds (id)
        SELECT s.id
        FROM #TMP_DeduplicatedStagingData s
        INNER JOIN dbo.ChargeEvents2 d ON s.id = d.id
        WHERE s.StartTime <> d.StartTime;

        -- Delete the old versions of these records from the target table.
        DELETE d
        FROM dbo.ChargeEvents2 AS d
        INNER JOIN #TMP_MovedRecordIds m ON d.id = m.id;		

		-- Perform upsert.
		MERGE dbo.ChargeEvents2 AS d
		USING #TMP_DeduplicatedStagingData AS s
		-- id is unique key and logical key for matching.
		ON d.id = s.id
		WHEN MATCHED AND EXISTS (
			-- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
			-- StartTime not evaluated because movers were deleted.
			-- RecordLastChangedUtc not evaluated as it should never match.
			SELECT d.GeotabId,
			       d.ChargeIsEstimated,
			       d.ChargeType,
			       d.DeviceId,
			       d.DurationTicks,
			       d.EndStateOfCharge,
			       d.EnergyConsumedKwh,
			       d.EnergyUsedSinceLastChargeKwh,
			       d.Latitude,
			       d.Longitude,
			       d.MaxACVoltage,
			       d.MeasuredBatteryEnergyInKwh,
			       d.MeasuredBatteryEnergyOutKwh,
			       d.MeasuredOnBoardChargerEnergyInKwh,
			       d.MeasuredOnBoardChargerEnergyOutKwh,
			       d.PeakPowerKw,
			       d.StartStateOfCharge,
			       d.TripStop,
			       d.[Version]
			EXCEPT
			SELECT s.GeotabId,
			       s.ChargeIsEstimated,
			       s.ChargeType,
			       s.DeviceId,
			       s.DurationTicks,
			       s.EndStateOfCharge,
			       s.EnergyConsumedKwh,
			       s.EnergyUsedSinceLastChargeKwh,
			       s.Latitude,
			       s.Longitude,
			       s.MaxACVoltage,
			       s.MeasuredBatteryEnergyInKwh,
			       s.MeasuredBatteryEnergyOutKwh,
			       s.MeasuredOnBoardChargerEnergyInKwh,
			       s.MeasuredOnBoardChargerEnergyOutKwh,
			       s.PeakPowerKw,
			       s.StartStateOfCharge,
			       s.TripStop,
			       s.[Version]
		)
		THEN UPDATE SET
			d.GeotabId = s.GeotabId,
			d.ChargeIsEstimated = s.ChargeIsEstimated,
			d.ChargeType = s.ChargeType,
			d.DeviceId = s.DeviceId,
			d.DurationTicks = s.DurationTicks,
			d.EndStateOfCharge = s.EndStateOfCharge,
			d.EnergyConsumedKwh = s.EnergyConsumedKwh,
			d.EnergyUsedSinceLastChargeKwh = s.EnergyUsedSinceLastChargeKwh,
			d.Latitude = s.Latitude,
			d.Longitude = s.Longitude,
			d.MaxACVoltage = s.MaxACVoltage,
			d.MeasuredBatteryEnergyInKwh = s.MeasuredBatteryEnergyInKwh,
			d.MeasuredBatteryEnergyOutKwh = s.MeasuredBatteryEnergyOutKwh,
			d.MeasuredOnBoardChargerEnergyInKwh = s.MeasuredOnBoardChargerEnergyInKwh,
			d.MeasuredOnBoardChargerEnergyOutKwh = s.MeasuredOnBoardChargerEnergyOutKwh,
			d.PeakPowerKw = s.PeakPowerKw,
			d.StartStateOfCharge = s.StartStateOfCharge,
			d.StartTime = s.StartTime,
			d.TripStop = s.TripStop,
			d.[Version] = s.[Version],
			d.RecordLastChangedUtc = s.RecordLastChangedUtc
		WHEN NOT MATCHED BY TARGET THEN
			-- Inserts new records AND records whose StartTime changed (deleted above).
			INSERT (
				id,
				GeotabId,
				ChargeIsEstimated,
				ChargeType,
				DeviceId,
				DurationTicks,
				EndStateOfCharge,
				EnergyConsumedKwh,
				EnergyUsedSinceLastChargeKwh,
				Latitude,
				Longitude,
				MaxACVoltage,
				MeasuredBatteryEnergyInKwh,
				MeasuredBatteryEnergyOutKwh,
				MeasuredOnBoardChargerEnergyInKwh,
				MeasuredOnBoardChargerEnergyOutKwh,
				PeakPowerKw,
				StartStateOfCharge,
				StartTime,
				TripStop,
				[Version],
				RecordLastChangedUtc
			)
			VALUES (
				s.id,
				s.GeotabId,
				s.ChargeIsEstimated,
				s.ChargeType,
				s.DeviceId,
				s.DurationTicks,
				s.EndStateOfCharge,
				s.EnergyConsumedKwh,
				s.EnergyUsedSinceLastChargeKwh,
				s.Latitude,
				s.Longitude,
				s.MaxACVoltage,
				s.MeasuredBatteryEnergyInKwh,
				s.MeasuredBatteryEnergyOutKwh,
				s.MeasuredOnBoardChargerEnergyInKwh,
				s.MeasuredOnBoardChargerEnergyOutKwh,
				s.PeakPowerKw,
				s.StartStateOfCharge,
				s.StartTime,
				s.TripStop,
				s.[Version],
				s.RecordLastChangedUtc
			);

		-- Clear staging table.
		TRUNCATE TABLE dbo.stg_ChargeEvents2;

		-- Drop temporary tables.
		DROP TABLE IF EXISTS #TMP_MovedRecordIds;
		DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
		
		-- Commit transaction if all steps successful.
        COMMIT TRANSACTION;
		
	END TRY
	BEGIN CATCH
		-- Rollback transaction if an error occurred.
        IF @@TRANCOUNT > 0
			ROLLBACK TRANSACTION;
			
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS #TMP_MovedRecordIds;
		DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
		
        -- Rethrow the error.
        THROW;
	END CATCH
END;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_DeviceStatusInfo2 (change 12). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DeviceStatusInfo2 staging table to the DeviceStatusInfo2
--   table and then truncates the staging table.
--
-- Notes:
--   - No transaction used as application should manage the transaction.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_DeviceStatusInfo2]
AS
BEGIN
    SET NOCOUNT ON;

    -- De-duplicate staging table by selecting the latest record per id. Note that 
	-- RecordLastChangedUtc is set in the order in which results are retrieved via GetFeed.
    WITH DeduplicatedStaging AS (
        SELECT *
        FROM (
            SELECT *,
                ROW_NUMBER() OVER (PARTITION BY id ORDER BY RecordLastChangedUtc DESC) AS rownum
            FROM dbo.stg_DeviceStatusInfo2
        ) AS sub
        WHERE rownum = 1
    )

    -- Perform upsert.
    MERGE dbo.DeviceStatusInfo2 AS d
    USING DeduplicatedStaging AS s
    ON d.id = s.id -- id is unique key and logical key for matching. 
    WHEN MATCHED AND EXISTS (
        -- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
        -- RecordLastChangedUtc not evaluated as it should never match.
        SELECT d.GeotabId,
               d.Bearing,
               d.CurrentStateDuration,
               d.[DateTime],
               d.DeviceId,
               d.DriverId,
               d.IsDeviceCommunicating,
               d.IsDriving,
               d.IsHistoricLastDriver,
               d.Latitude,
               d.Longitude,
               d.Speed
        EXCEPT
        SELECT s.GeotabId,
               s.Bearing,
               s.CurrentStateDuration,
               s.[DateTime],
               s.DeviceId,
               s.DriverId,
               s.IsDeviceCommunicating,
               s.IsDriving,
               s.IsHistoricLastDriver,
               s.Latitude,
               s.Longitude,
               s.Speed
    )
    THEN UPDATE SET
        d.GeotabId = s.GeotabId,
        d.Bearing = s.Bearing,
        d.CurrentStateDuration = s.CurrentStateDuration,
        d.[DateTime] = s.[DateTime],
        d.DeviceId = s.DeviceId,
        d.DriverId = s.DriverId,
        d.IsDeviceCommunicating = s.IsDeviceCommunicating,
        d.IsDriving = s.IsDriving,
        d.IsHistoricLastDriver = s.IsHistoricLastDriver,
        d.Latitude = s.Latitude,
        d.Longitude = s.Longitude,
        d.Speed = s.Speed,
        d.RecordLastChangedUtc = s.RecordLastChangedUtc
    WHEN NOT MATCHED THEN
        INSERT (
            id,
            GeotabId,
            Bearing,
            CurrentStateDuration,
            [DateTime],
            DeviceId,
            DriverId,
            IsDeviceCommunicating,
            IsDriving,
            IsHistoricLastDriver,
            Latitude,
            Longitude,
            Speed,
            RecordLastChangedUtc
        )
        VALUES (
            s.id,
            s.GeotabId,
            s.Bearing,
            s.CurrentStateDuration,
            s.[DateTime],
            s.DeviceId,
            s.DriverId,
            s.IsDeviceCommunicating,
            s.IsDriving,
            s.IsHistoricLastDriver,
            s.Latitude,
            s.Longitude,
            s.Speed,
            s.RecordLastChangedUtc
        );

    -- Clear staging table.
    TRUNCATE TABLE dbo.stg_DeviceStatusInfo2;

END
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_DVIRDefectRemarks2 (change 12). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
-- ==========================================================================================
-- Description:
--     Upserts records from the stg_DVIRDefectRemarks2 staging table to the DVIRDefectRemarks2
--     table and then truncates the staging table. Handles de-duplication of staging records 
--     based on id and RecordLastChangedUtc. Handles changes to the DVIRLogDateTime 
--     (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + MERGE) within a transaction.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_DVIRDefectRemarks2]
AS
BEGIN
    SET NOCOUNT ON;

    -- Create temporary table to store IDs of any records where DVIRLogDateTime has changed.
    DROP TABLE IF EXISTS #TMP_MovedRecordIds;
    CREATE TABLE #TMP_MovedRecordIds (id uniqueidentifier PRIMARY KEY);

	-- Create temporary table to store the de-duplicated staging table data. Add a rownum
	-- column so that it is not necessary to list all columns when populating this table.
    DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
    SELECT *,
        CAST(NULL AS INT) AS rownum
    INTO #TMP_DeduplicatedStagingData
    FROM dbo.stg_DVIRDefectRemarks2
    WHERE 1 = 0;

    BEGIN TRY
        BEGIN TRANSACTION;

		-- De-duplicate staging table by selecting the latest record per id.
		-- Uses ROW_NUMBER() partitioned by id, ordering by RecordLastChangedUtc descending.
        INSERT INTO #TMP_DeduplicatedStagingData
        SELECT *
        FROM (
            SELECT
                stg.*,
                ROW_NUMBER() OVER (PARTITION BY stg.id ORDER BY stg.RecordLastChangedUtc DESC) AS rownum
            FROM dbo.stg_DVIRDefectRemarks2 stg
        ) AS sub
        WHERE sub.rownum = 1;

        -- Identify records where DVIRLogDateTime has changed.
        INSERT INTO #TMP_MovedRecordIds (id)
        SELECT s.id
        FROM #TMP_DeduplicatedStagingData s
        INNER JOIN dbo.DVIRDefectRemarks2 d ON s.id = d.id
        WHERE s.DVIRLogDateTime <> d.DVIRLogDateTime;

        -- Delete the old versions of these records from the target table.
        DELETE d
        FROM dbo.DVIRDefectRemarks2 AS d
        INNER JOIN #TMP_MovedRecordIds m ON d.id = m.id;

        -- Perform upsert.
        MERGE INTO dbo.DVIRDefectRemarks2 AS d
        USING #TMP_DeduplicatedStagingData AS s
        ON d.id = s.id
        WHEN MATCHED AND EXISTS (
            -- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
            -- DVIRLogDateTime not evaluated because movers were deleted.
            -- RecordLastChangedUtc not evaluated as it should never match.
            SELECT d.GeotabId,
                   d.DVIRDefectId,
                   d.[DateTime],
                   d.Remark,
                   d.RemarkUserId
            EXCEPT
            SELECT s.GeotabId,
                   s.DVIRDefectId,
                   s.[DateTime],
                   s.Remark,
                   s.RemarkUserId
        )
        THEN UPDATE SET
            d.GeotabId = s.GeotabId,
            d.DVIRDefectId = s.DVIRDefectId,
            d.DVIRLogDateTime = s.DVIRLogDateTime,
            d.[DateTime] = s.[DateTime],
            d.Remark = s.Remark,
            d.RemarkUserId = s.RemarkUserId,
            d.RecordLastChangedUtc = s.RecordLastChangedUtc
        WHEN NOT MATCHED BY TARGET THEN
            -- Inserts new records AND records whose DVIRLogDateTime changed (deleted above).
            INSERT (
                [id],
                [GeotabId],
                [DVIRDefectId],
                [DVIRLogDateTime],
                [DateTime],
                [Remark],
                [RemarkUserId],
                [RecordLastChangedUtc]
            )
            VALUES (
                s.[id],
                s.[GeotabId],
                s.[DVIRDefectId],
                s.[DVIRLogDateTime],
                s.[DateTime],
                s.[Remark],
                s.[RemarkUserId],
                s.[RecordLastChangedUtc]
            );

        -- Clear staging table.
        TRUNCATE TABLE dbo.stg_DVIRDefectRemarks2;
    
        -- Drop temporary tables.
        DROP TABLE IF EXISTS #TMP_MovedRecordIds;
        DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
        
        -- Commit transaction if all steps successful.
        COMMIT TRANSACTION;
        
    END TRY
    BEGIN CATCH
        -- Rollback transaction if an error occurred.
        IF @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;
        
        -- Ensure temporary table cleanup on error.
        DROP TABLE IF EXISTS #TMP_MovedRecordIds;
        DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
        
        -- Rethrow the error.
        THROW;
    END CATCH
END;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_DutyStatusAvailabilities2 (change 12). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
-- ==========================================================================================
-- Description:
--     Upserts records from the stg_DutyStatusAvailabilities2 staging table to the
--     DutyStatusAvailabilities2 table and then truncates the staging table.
--
-- Notes:
--		- No transaction used as application should manage the transaction.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_DutyStatusAvailabilities2]
AS
BEGIN
    SET NOCOUNT ON;

    -- De-duplicate staging table by selecting the latest record per id.
    -- Note that RecordLastChangedUtc is set in the order in which results are retrieved via GetFeed.
    WITH DeduplicatedStaging AS (
        SELECT *
        FROM (
            SELECT *,
                ROW_NUMBER() OVER (PARTITION BY id ORDER BY RecordLastChangedUtc DESC) AS rownum
            FROM dbo.stg_DutyStatusAvailabilities2
        ) AS sub
        WHERE rownum = 1
    )

    -- Perform upsert.
    MERGE dbo.DutyStatusAvailabilities2 AS d
    USING DeduplicatedStaging AS s
	-- id is unique key and logical key for matching. 
    ON d.id = s.id
    WHEN MATCHED AND EXISTS (
        -- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
        -- RecordLastChangedUtc not evaluated as it should never match.
        SELECT d.GeotabId,
               d.DriverId,
               d.CycleAvailabilities,
               d.CycleDrivingTicks,
               d.CycleTicks,
               d.CycleRestTicks,
               d.DrivingBreakDurationTicks,
               d.DrivingTicks,
               d.DutyTicks,
               d.DutySinceCycleRestTicks,
               d.Is16HourExemptionAvailable,
               d.IsAdverseDrivingApplied,
               d.IsAdverseDrivingExemptionAvailable,
               d.IsOffDutyDeferralExemptionAvailable,
               d.IsRailroadExemptionAvailable,
               d.Recap,
               d.RestTicks,
               d.WorkdayTicks
        EXCEPT
        SELECT s.GeotabId,
               s.DriverId,
               s.CycleAvailabilities,
               s.CycleDrivingTicks,
               s.CycleTicks,
               s.CycleRestTicks,
               s.DrivingBreakDurationTicks,
               s.DrivingTicks,
               s.DutyTicks,
               s.DutySinceCycleRestTicks,
               s.Is16HourExemptionAvailable,
               s.IsAdverseDrivingApplied,
               s.IsAdverseDrivingExemptionAvailable,
               s.IsOffDutyDeferralExemptionAvailable,
               s.IsRailroadExemptionAvailable,
               s.Recap,
               s.RestTicks,
               s.WorkdayTicks
    )
    THEN UPDATE SET
        d.GeotabId = s.GeotabId,
        d.DriverId = s.DriverId,
        d.CycleAvailabilities = s.CycleAvailabilities,
        d.CycleDrivingTicks = s.CycleDrivingTicks,
        d.CycleTicks = s.CycleTicks,
        d.CycleRestTicks = s.CycleRestTicks,
        d.DrivingBreakDurationTicks = s.DrivingBreakDurationTicks,
        d.DrivingTicks = s.DrivingTicks,
        d.DutyTicks = s.DutyTicks,
        d.DutySinceCycleRestTicks = s.DutySinceCycleRestTicks,
        d.Is16HourExemptionAvailable = s.Is16HourExemptionAvailable,
        d.IsAdverseDrivingApplied = s.IsAdverseDrivingApplied,
        d.IsAdverseDrivingExemptionAvailable = s.IsAdverseDrivingExemptionAvailable,
        d.IsOffDutyDeferralExemptionAvailable = s.IsOffDutyDeferralExemptionAvailable,
        d.IsRailroadExemptionAvailable = s.IsRailroadExemptionAvailable,
        d.Recap = s.Recap,
        d.RestTicks = s.RestTicks,
        d.WorkdayTicks = s.WorkdayTicks,
        d.RecordLastChangedUtc = s.RecordLastChangedUtc
    WHEN NOT MATCHED THEN
        INSERT (
            id, GeotabId, DriverId, CycleAvailabilities, CycleDrivingTicks,
            CycleTicks, CycleRestTicks, DrivingBreakDurationTicks, DrivingTicks,
            DutyTicks, DutySinceCycleRestTicks, Is16HourExemptionAvailable,
            IsAdverseDrivingApplied, IsAdverseDrivingExemptionAvailable,
            IsOffDutyDeferralExemptionAvailable, IsRailroadExemptionAvailable,
            Recap, RestTicks, WorkdayTicks, RecordLastChangedUtc
        )
        VALUES (
            s.id, s.GeotabId, s.DriverId, s.CycleAvailabilities, s.CycleDrivingTicks,
            s.CycleTicks, s.CycleRestTicks, s.DrivingBreakDurationTicks, s.DrivingTicks,
            s.DutyTicks, s.DutySinceCycleRestTicks, s.Is16HourExemptionAvailable,
            s.IsAdverseDrivingApplied, s.IsAdverseDrivingExemptionAvailable,
            s.IsOffDutyDeferralExemptionAvailable, s.IsRailroadExemptionAvailable,
            s.Recap, s.RestTicks, s.WorkdayTicks, s.RecordLastChangedUtc
        );

    -- Clear staging table.
    TRUNCATE TABLE [dbo].[stg_DutyStatusAvailabilities2];
END
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_FuelAndEnergyUsed2 (change 12). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_FuelAndEnergyUsed2 staging table to the FuelAndEnergyUsed2
--   table and then truncates the staging table. Handles changes to the DateTime 
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--  - Uses a multi-step process (DELETE movers + MERGE) within a transaction.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_FuelAndEnergyUsed2]
AS
BEGIN
    SET NOCOUNT ON;

	-- Create temporary table to store IDs of any records where DateTime has changed.
	DROP TABLE IF EXISTS #TMP_MovedRecordIds;
	CREATE TABLE #TMP_MovedRecordIds (id uniqueidentifier PRIMARY KEY);
	
	-- Create temporary table to store the de-duplicated staging table data. Add a rownum
	-- column so that it is not necessary to list all columns when populating this table.
	DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
	SELECT *, 
		CAST(NULL AS INT) AS rownum  
	INTO #TMP_DeduplicatedStagingData
	FROM dbo.stg_FuelAndEnergyUsed2
	WHERE 1 = 0;

	BEGIN TRY
		BEGIN TRANSACTION;

		-- De-duplicate staging table by selecting the latest record per id.
		-- Uses ROW_NUMBER() partitioned by id, ordering by RecordLastChangedUtc descending.
		INSERT INTO #TMP_DeduplicatedStagingData
		SELECT *
		FROM (
			SELECT
				stg.*,
				ROW_NUMBER() OVER (PARTITION BY stg.id ORDER BY stg.RecordLastChangedUtc DESC) AS rownum
			FROM dbo.stg_FuelAndEnergyUsed2 stg
		) AS sub
		WHERE sub.rownum = 1;

        -- Identify records where StartTime has changed.
        INSERT INTO #TMP_MovedRecordIds (id)
        SELECT s.id
        FROM #TMP_DeduplicatedStagingData s
        INNER JOIN dbo.FuelAndEnergyUsed2 d ON s.id = d.id
        WHERE s.[DateTime] <> d.[DateTime];

        -- Delete the old versions of these records from the target table.
        DELETE d
        FROM dbo.FuelAndEnergyUsed2 AS d
        INNER JOIN #TMP_MovedRecordIds m ON d.id = m.id;

		-- Perform upsert.
		MERGE INTO dbo.FuelAndEnergyUsed2 AS d
		USING #TMP_DeduplicatedStagingData AS s
		-- id is unique key and logical key for matching. 
		ON d.id = s.id
		WHEN MATCHED AND EXISTS (
			-- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
			-- DateTime not evaluated because movers were deleted.
			-- RecordLastChangedUtc not evaluated as it should never match.
			SELECT d.GeotabId,
			       d.DeviceId,
			       d.TotalEnergyUsedKwh,
			       d.TotalFuelUsed,
			       d.TotalIdlingEnergyUsedKwh,
			       d.TotalIdlingFuelUsedL,
			       d.[Version]
			EXCEPT
			SELECT s.GeotabId,
			       s.DeviceId,
			       s.TotalEnergyUsedKwh,
			       s.TotalFuelUsed,
			       s.TotalIdlingEnergyUsedKwh,
			       s.TotalIdlingFuelUsedL,
			       s.[Version]
		)
		THEN UPDATE SET
			d.GeotabId = s.GeotabId,
			d.[DateTime] = s.[DateTime],
			d.DeviceId = s.DeviceId,
			d.TotalEnergyUsedKwh = s.TotalEnergyUsedKwh,
			d.TotalFuelUsed = s.TotalFuelUsed,
			d.TotalIdlingEnergyUsedKwh = s.TotalIdlingEnergyUsedKwh,
			d.TotalIdlingFuelUsedL = s.TotalIdlingFuelUsedL,
			d.[Version] = s.[Version],
			d.RecordLastChangedUtc = s.RecordLastChangedUtc
		WHEN NOT MATCHED BY TARGET THEN
			-- Inserts new records AND records whose DateTime changed (deleted above).
			INSERT (
				id,
				GeotabId,
				[DateTime],
				DeviceId,
				TotalEnergyUsedKwh,
				TotalFuelUsed,
				TotalIdlingEnergyUsedKwh,
				TotalIdlingFuelUsedL,
				[Version],
				RecordLastChangedUtc
			)
			VALUES (
				s.id,
				s.GeotabId,
				s.[DateTime],
				s.DeviceId,
				s.TotalEnergyUsedKwh,
				s.TotalFuelUsed,
				s.TotalIdlingEnergyUsedKwh,
				s.TotalIdlingFuelUsedL,				
				s.[Version],
				s.RecordLastChangedUtc
			);

		-- Clear staging table.
		TRUNCATE TABLE dbo.stg_FuelAndEnergyUsed2;
	
		-- Drop temporary tables.
		DROP TABLE IF EXISTS #TMP_MovedRecordIds;
		DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
		
		-- Commit transaction if all steps successful.
        COMMIT TRANSACTION;
		
	END TRY
	BEGIN CATCH
		-- Rollback transaction if an error occurred.
        IF @@TRANCOUNT > 0
			ROLLBACK TRANSACTION;
			
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS #TMP_MovedRecordIds;
		DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
		
        -- Rethrow the error.
        THROW;
	END CATCH
END;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_ShipmentLogs2 (change 12). The batch below is kept identical to the
-- procedure's last definition in MSSQL_CumulativeSchemaCreation.sql, so that both
-- install paths store the same procedure.
GO
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_ShipmentLogs2 staging table to the ShipmentLogs2
--   table and then truncates the staging table. Handles changes to the DateTime
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--  - Uses a multi-step process (DELETE movers + MERGE) within a transaction.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_ShipmentLogs2]
AS
BEGIN
    SET NOCOUNT ON;

	-- Create temporary table to store IDs of any records where DateTime has changed.
	DROP TABLE IF EXISTS #TMP_MovedRecordIds;
	CREATE TABLE #TMP_MovedRecordIds (id uniqueidentifier PRIMARY KEY);

	-- Create temporary table to store the de-duplicated staging table data. Add a rownum
	-- column so that it is not necessary to list all columns when populating this table.
	DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
	SELECT *,
		CAST(NULL AS INT) AS rownum
	INTO #TMP_DeduplicatedStagingData
	FROM dbo.stg_ShipmentLogs2
	WHERE 1 = 0;

	BEGIN TRY
		BEGIN TRANSACTION;

		-- De-duplicate staging table by selecting the latest record per id.
		-- Uses ROW_NUMBER() partitioned by id, ordering by RecordLastChangedUtc descending.
		INSERT INTO #TMP_DeduplicatedStagingData
		SELECT *
		FROM (
			SELECT
				stg.*,
				ROW_NUMBER() OVER (PARTITION BY stg.id ORDER BY stg.RecordLastChangedUtc DESC) AS rownum
			FROM dbo.stg_ShipmentLogs2 stg
		) AS sub
		WHERE sub.rownum = 1;

        -- Identify records where DateTime has changed.
        INSERT INTO #TMP_MovedRecordIds (id)
        SELECT s.id
        FROM #TMP_DeduplicatedStagingData s
        INNER JOIN dbo.ShipmentLogs2 d ON s.id = d.id
        WHERE s.[DateTime] <> d.[DateTime];

        -- Delete the old versions of these records from the target table.
        DELETE d
        FROM dbo.ShipmentLogs2 AS d
        INNER JOIN #TMP_MovedRecordIds m ON d.id = m.id;

		-- Perform upsert.
		MERGE INTO dbo.ShipmentLogs2 AS d
		USING #TMP_DeduplicatedStagingData AS s
		-- id is unique key and logical key for matching.
		ON d.id = s.id
		WHEN MATCHED AND EXISTS (
			-- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
			-- DateTime not evaluated because movers were deleted.
			-- RecordLastChangedUtc not evaluated as it should never match.
			SELECT d.GeotabId,
			       d.ActiveFrom,
			       d.ActiveTo,
			       d.Commodity,
			       d.DeviceId,
			       d.DocumentNumber,
			       d.DriverId,
			       d.ShipperName,
			       d.[Version]
			EXCEPT
			SELECT s.GeotabId,
			       s.ActiveFrom,
			       s.ActiveTo,
			       s.Commodity,
			       s.DeviceId,
			       s.DocumentNumber,
			       s.DriverId,
			       s.ShipperName,
			       s.[Version]
		)
		THEN UPDATE SET
            d.GeotabId = s.GeotabId,
            d.ActiveFrom = s.ActiveFrom,
            d.ActiveTo = s.ActiveTo,
            d.Commodity = s.Commodity,
            d.[DateTime] = s.[DateTime],
            d.DeviceId = s.DeviceId,
            d.DocumentNumber = s.DocumentNumber,
            d.DriverId = s.DriverId,
            d.ShipperName = s.ShipperName,
            d.[Version] = s.[Version],
            d.RecordLastChangedUtc = s.RecordLastChangedUtc
		WHEN NOT MATCHED BY TARGET THEN
			-- Inserts new records AND records whose DateTime changed (deleted above).
			INSERT (
                id,
				GeotabId,
				ActiveFrom,
				ActiveTo,
				Commodity,
                [DateTime],
				DeviceId,
				DocumentNumber,
				DriverId,
				ShipperName,
				[Version],
				RecordLastChangedUtc
			)
			VALUES (
                s.id,
				s.GeotabId,
				s.ActiveFrom,
				s.ActiveTo,
				s.Commodity,
                s.[DateTime],
				s.DeviceId,
				s.DocumentNumber,
				s.DriverId,
				s.ShipperName,
				s.[Version],
				s.RecordLastChangedUtc
			);

		-- Clear staging table.
		TRUNCATE TABLE dbo.stg_ShipmentLogs2;

		-- Drop temporary tables.
		DROP TABLE IF EXISTS #TMP_MovedRecordIds;
		DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;

		-- Commit transaction if all steps successful.
        COMMIT TRANSACTION;

	END TRY
	BEGIN CATCH
		-- Rollback transaction if an error occurred.
        IF @@TRANCOUNT > 0
			ROLLBACK TRANSACTION;

		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS #TMP_MovedRecordIds;
		DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;

        -- Rethrow the error.
        THROW;
	END CATCH
END;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Add IX_DiagnosticIds2_GeotabId (change 5), as MSSQL_CumulativeSchemaCreation.sql
-- creates it, so that a lookup of a Diagnostic by GeotabId seeks rather than reading
-- the whole table. Skipped if it exists, so the script can be run again after a
-- failure.
SET ANSI_PADDING ON
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[DiagnosticIds2]') AND name = N'IX_DiagnosticIds2_GeotabId')
BEGIN
    CREATE NONCLUSTERED INDEX [IX_DiagnosticIds2_GeotabId] ON [dbo].[DiagnosticIds2]
    (
    	[GeotabId] ASC
    )
    INCLUDE([GeotabGUIDString]) WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, SORT_IN_TEMPDB = OFF, DROP_EXISTING = OFF, ONLINE = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, OPTIMIZE_FOR_SEQUENTIAL_KEY = OFF) ON [PRIMARY];
END
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Add UI_FuelAndEnergyUsed2_Id (change 8), as MSSQL_CumulativeSchemaCreation.sql
-- creates it, so that spMerge_stg_FuelAndEnergyUsed2 finds a record by id with a seek
-- rather than reading the whole table. Skipped if it exists, so the script can be run
-- again after a failure.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[FuelAndEnergyUsed2]') AND name = N'UI_FuelAndEnergyUsed2_Id')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX [UI_FuelAndEnergyUsed2_Id] ON [dbo].[FuelAndEnergyUsed2]
    (
    	[id] ASC
    )WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, SORT_IN_TEMPDB = OFF, IGNORE_DUP_KEY = OFF, DROP_EXISTING = OFF, ONLINE = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, OPTIMIZE_FOR_SEQUENTIAL_KEY = OFF) ON [PRIMARY];
END
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Make the LogRecords2 (DeviceId, DateTime) index non-unique and rename it
-- IX_LogRecords2_DeviceId_DateTime (change 13), as MSSQL_CumulativeSchemaCreation.sql
-- creates it. The index the adapter needs is "matching": an index of that name on
-- dbo.LogRecords2 that is nonclustered, not unique, enabled, not hypothetical and
-- unfiltered, has the key columns DeviceId ASC, DateTime ASC in that order and no
-- included columns, and is partitioned on DateTime by
-- DateTimePartitionScheme_MyGeotabApiAdapter. The check at
-- the end of Part 2 uses the same test. Each state is handled in one pass, so the
-- script can be run again after a failure at any point:
--   - IX_LogRecords2_DeviceId_DateTime exists and is not matching (a DBA's own index
--     of that name): refuse; the database version stays 5.2.0.0. Part 1 refuses this
--     before any change; the refusal here only covers an index created since.
--   - IX_ is matching and UI_LogRecords2_DeviceId_DateTime still exists: drop the
--     redundant UI_ index.
--   - UI_ exists and there is no IX_: rebuild it in place as the matching index with
--     DROP_EXISTING (also when it is already not unique, so that a disabled or
--     filtered one is put right too), then rename it. When the old index is as the
--     adapter created it, the rebuild reads it in key order, so it needs no sort, and
--     the index exists throughout; a disabled or filtered one is built from the table
--     with a sort (about 3.5 times as long, with the sort in the database's own files,
--     as SORT_IN_TEMPDB is OFF). It blocks reads and writes of LogRecords2 while it
--     runs.
--   - Neither exists: create IX_ (from the table, with a sort, as above).
--   - IX_ is matching and there is no UI_: nothing to do.
-- A failure is reported, and stops the script before the version update. After the
-- change, another enabled unique index or unique constraint on LogRecords2 whose key
-- columns are exactly DeviceId and DateTime is reported with a warning (severity 10,
-- which doesn't stop the script): while it exists, such a log record still stops the
-- adapter.
SET ANSI_PADDING ON
GO
DECLARE @newLogRecordsIndexExists BIT = 0, @newLogRecordsIndexMatches BIT = 0, @oldLogRecordsIndexExists BIT = 0;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[LogRecords2]') AND name = N'IX_LogRecords2_DeviceId_DateTime')
    SET @newLogRecordsIndexExists = 1;
IF EXISTS (
    SELECT 1
    FROM sys.indexes AS i
    INNER JOIN sys.partition_schemes AS ps ON ps.data_space_id = i.data_space_id
    WHERE i.object_id = OBJECT_ID(N'[dbo].[LogRecords2]')
      AND i.name = N'IX_LogRecords2_DeviceId_DateTime'
      AND i.type = 2 AND i.is_unique = 0 AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND i.has_filter = 0
      AND ps.name = N'DateTimePartitionScheme_MyGeotabApiAdapter'
      AND NOT EXISTS (SELECT 1 FROM sys.index_columns AS ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND (ic.is_included_column = 1 OR ic.key_ordinal > 2))
      AND EXISTS (SELECT 1 FROM sys.index_columns AS ic INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 1 AND ic.is_descending_key = 0 AND c.name = N'DeviceId')
      AND EXISTS (SELECT 1 FROM sys.index_columns AS ic INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 2 AND ic.is_descending_key = 0 AND c.name = N'DateTime')
      AND EXISTS (SELECT 1 FROM sys.index_columns AS ic INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.partition_ordinal = 1 AND c.name = N'DateTime'))
    SET @newLogRecordsIndexMatches = 1;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[LogRecords2]') AND name = N'UI_LogRecords2_DeviceId_DateTime')
    SET @oldLogRecordsIndexExists = 1;

IF @newLogRecordsIndexExists = 1 AND @newLogRecordsIndexMatches = 0
BEGIN
    RAISERROR('ERROR: dbo.LogRecords2 has an index named IX_LogRecords2_DeviceId_DateTime that is not the one this version creates (nonclustered, not unique, enabled, not hypothetical and unfiltered, on DeviceId, DateTime in that order with no included columns, partitioned on DateTime by DateTimePartitionScheme_MyGeotabApiAdapter). The adapter needs that name for its own index. Rename or drop that index, then run this script again. The database version has not been changed.', 16, 1);
    SET NOEXEC ON;
END
ELSE
BEGIN
    BEGIN TRY
        IF @newLogRecordsIndexMatches = 1 AND @oldLogRecordsIndexExists = 1
            DROP INDEX [UI_LogRecords2_DeviceId_DateTime] ON [dbo].[LogRecords2];
        ELSE IF @oldLogRecordsIndexExists = 1
        BEGIN
            CREATE NONCLUSTERED INDEX [UI_LogRecords2_DeviceId_DateTime] ON [dbo].[LogRecords2]
            (
            	[DeviceId] ASC,
            	[DateTime] ASC
            )WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, SORT_IN_TEMPDB = OFF, DROP_EXISTING = ON, ONLINE = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, OPTIMIZE_FOR_SEQUENTIAL_KEY = OFF) ON [DateTimePartitionScheme_MyGeotabApiAdapter]([DateTime]);
            EXEC sp_rename N'dbo.LogRecords2.UI_LogRecords2_DeviceId_DateTime', N'IX_LogRecords2_DeviceId_DateTime', N'INDEX';
        END
        ELSE IF @newLogRecordsIndexExists = 0
            CREATE NONCLUSTERED INDEX [IX_LogRecords2_DeviceId_DateTime] ON [dbo].[LogRecords2]
            (
            	[DeviceId] ASC,
            	[DateTime] ASC
            )WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, SORT_IN_TEMPDB = OFF, DROP_EXISTING = OFF, ONLINE = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, OPTIMIZE_FOR_SEQUENTIAL_KEY = OFF) ON [DateTimePartitionScheme_MyGeotabApiAdapter]([DateTime]);

        DECLARE @otherUniqueLogRecordsIndexes NVARCHAR(2048);
        SELECT @otherUniqueLogRecordsIndexes = COALESCE(@otherUniqueLogRecordsIndexes + N', ', N'') + i.name
        FROM sys.indexes AS i
        WHERE i.object_id = OBJECT_ID(N'[dbo].[LogRecords2]')
          AND i.is_unique = 1 AND i.is_disabled = 0 AND i.is_hypothetical = 0
          AND (SELECT COUNT(*) FROM sys.index_columns AS ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0) = 2
          AND EXISTS (SELECT 1 FROM sys.index_columns AS ic INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0 AND c.name = N'DeviceId')
          AND EXISTS (SELECT 1 FROM sys.index_columns AS ic INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0 AND c.name = N'DateTime');
        IF @otherUniqueLogRecordsIndexes IS NOT NULL
            RAISERROR('WARNING: dbo.LogRecords2 has another unique index or constraint whose key columns are DeviceId and DateTime: %s. It has been kept. While it exists, a log record with the same device and DateTime as a stored one but another id can still stop the adapter. Drop it, or make it non-unique, unless something of your own needs it.', 10, 1, @otherUniqueLogRecordsIndexes) WITH NOWAIT;
    END TRY
    BEGIN CATCH
        DECLARE @logRecordsIndexError NVARCHAR(2048) = ERROR_MESSAGE();
        RAISERROR('ERROR: Changing the LogRecords2 index UI_LogRecords2_DeviceId_DateTime to the non-unique IX_LogRecords2_DeviceId_DateTime failed: %s The database version has not been changed. Fix the cause and run this script again.', 16, 1, @logRecordsIndexError);
        SET NOEXEC ON;
    END CATCH
END
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Keep each exception event's rule GeotabId, and fill in its RuleId once the rule
-- reaches Rules2 (change 9): the column, the pending-rules table and the filtered
-- index, each skipped if it exists so that the script can be run again after a
-- failure; then the two procedures, kept identical to their definitions in
-- MSSQL_CumulativeSchemaCreation.sql. A check at the end stops before the version
-- update unless all of them are in place. Each step leaves a database the 5.2.0.0
-- adapter still runs against: its merge works with the new column, and the new merge
-- only also writes the new column and pending rules.
IF COL_LENGTH(N'dbo.ExceptionEvents2', N'RuleGeotabId') IS NULL
    ALTER TABLE [dbo].[ExceptionEvents2] ADD [RuleGeotabId] [nvarchar](50) NULL;
GO
IF OBJECT_ID(N'[dbo].[ExceptionEvents2PendingRules]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[ExceptionEvents2PendingRules](
    	[RuleGeotabId] [nvarchar](50) NOT NULL,
    	[ActiveFromDay] [date] NOT NULL,
    	[RecordLastChangedUtc] [datetime2](7) NOT NULL,
     CONSTRAINT [PK_ExceptionEvents2PendingRules] PRIMARY KEY CLUSTERED
    (
    	[RuleGeotabId] ASC,
    	[ActiveFromDay] ASC
    )WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, OPTIMIZE_FOR_SEQUENTIAL_KEY = OFF) ON [PRIMARY]
    ) ON [PRIMARY];
END
GO
SET ANSI_PADDING ON
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[ExceptionEvents2]') AND name = N'IX_ExceptionEvents2_RuleGeotabId_Filtered')
   AND COL_LENGTH(N'dbo.ExceptionEvents2', N'RuleGeotabId') IS NOT NULL
BEGIN
    CREATE NONCLUSTERED INDEX [IX_ExceptionEvents2_RuleGeotabId_Filtered] ON [dbo].[ExceptionEvents2]
    (
    	[RuleGeotabId] ASC
    )
    WHERE ([RuleId] IS NULL AND [RuleGeotabId] IS NOT NULL)
    WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, SORT_IN_TEMPDB = OFF, DROP_EXISTING = OFF, ONLINE = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, OPTIMIZE_FOR_SEQUENTIAL_KEY = OFF) ON [DateTimePartitionScheme_MyGeotabApiAdapter]([ActiveFrom]);
END
GO

-- The procedures name the column and the table: stop here if either is missing, so
-- that no merge naming a missing table is created. sqlcmd without -b, like SSMS,
-- goes on to the next batch after an error.
IF COL_LENGTH(N'dbo.ExceptionEvents2', N'RuleGeotabId') IS NULL
   OR COL_LENGTH(N'dbo.ExceptionEvents2PendingRules', N'ActiveFromDay') IS NULL
BEGIN
    RAISERROR('ERROR: ExceptionEvents2.RuleGeotabId or the table ExceptionEvents2PendingRules was not created; see the error above. The database version has not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
GO
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_ExceptionEvents2 staging table to the ExceptionEvents2
--   table and then truncates the staging table. Handles changes to the ActiveFrom 
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--  - Uses a multi-step process (DELETE movers + MERGE) within a transaction.
--  - Keeps each event's rule GeotabId in RuleGeotabId. The rule of an event that is
--    not in Rules2 yet is recorded, with the day of the event's ActiveFrom, in
--    ExceptionEvents2PendingRules; spResolveExceptionEvents2RuleIds fills in those
--    events' RuleId once the rule reaches Rules2.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_ExceptionEvents2]
AS
BEGIN
    SET NOCOUNT ON;

	-- Create temporary table to store IDs of any records where ActiveFrom has changed.
	DROP TABLE IF EXISTS #TMP_MovedRecordIds;
	CREATE TABLE #TMP_MovedRecordIds (id uniqueidentifier PRIMARY KEY);
	
	-- Create temporary table to store the de-duplicated staging table data. Add a rownum
	-- column so that it is not necessary to list all columns when populating this table.
	-- Also add a LookedUpRuleId column for the same reason.
	DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
	SELECT *, 
		CAST(NULL AS BIGINT) AS LookedUpRuleId, 
		CAST(NULL AS INT) AS rownum  
	INTO #TMP_DeduplicatedStagingData
	FROM dbo.stg_ExceptionEvents2
	WHERE 1 = 0;

	BEGIN TRY
		BEGIN TRANSACTION;

		-- De-duplicate staging table by selecting the latest record per id.
		-- Uses ROW_NUMBER() partitioned by id, ordering by RecordLastChangedUtc descending. Also 
		-- retrieve RuleId by using the RuleGeotabId to find the corresponding id in the Rules2 table.
		INSERT INTO #TMP_DeduplicatedStagingData
		SELECT *
		FROM (
			SELECT
				stg.*,
				r.id AS LookedUpRuleId,
				ROW_NUMBER() OVER (PARTITION BY stg.id ORDER BY stg.RecordLastChangedUtc DESC) AS rownum
			FROM dbo.stg_ExceptionEvents2 stg
			LEFT JOIN dbo.Rules2 r 
				ON stg.RuleGeotabId = r.GeotabId		
		) AS sub
		WHERE rownum = 1

        -- Identify records where ActiveFrom has changed.
        INSERT INTO #TMP_MovedRecordIds (id)
        SELECT s.id
        FROM #TMP_DeduplicatedStagingData s
        INNER JOIN dbo.ExceptionEvents2 d ON s.id = d.id
        WHERE s.ActiveFrom <> d.ActiveFrom;

        -- Delete the old versions of these records from the target table.
        DELETE d
        FROM dbo.ExceptionEvents2 AS d
        INNER JOIN #TMP_MovedRecordIds m ON d.id = m.id;	

		-- Perform upsert.
		MERGE dbo.ExceptionEvents2 AS d
		USING #TMP_DeduplicatedStagingData AS s
		-- id is unique key and logical key for matching.
		ON d.id = s.id
		WHEN MATCHED AND EXISTS (
			-- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
			-- ActiveFrom not evaluated because movers were deleted.
			-- RecordLastChangedUtc not evaluated as it should never match.
			SELECT d.GeotabId,
			       d.ActiveTo,
			       d.DeviceId,
			       d.Distance,
			       d.DriverId,
			       d.DurationTicks,
			       d.LastModifiedDateTime,
			       d.RuleId,
			       d.RuleGeotabId,
			       d.[State],
			       d.[Version]
			EXCEPT
			SELECT s.GeotabId,
			       s.ActiveTo,
			       s.DeviceId,
			       s.Distance,
			       s.DriverId,
			       s.DurationTicks,
			       s.LastModifiedDateTime,
			       s.LookedUpRuleId,
			       s.RuleGeotabId,
			       s.[State],
			       s.[Version]
		)
		THEN UPDATE SET
			d.GeotabId = s.GeotabId,
			d.ActiveFrom = s.ActiveFrom,
			d.ActiveTo = s.ActiveTo,
			d.DeviceId = s.DeviceId,
			d.Distance = s.Distance,
			d.DriverId = s.DriverId,
			d.DurationTicks = s.DurationTicks,
			d.LastModifiedDateTime = s.LastModifiedDateTime,
			d.RuleId = s.LookedUpRuleId,
			d.RuleGeotabId = s.RuleGeotabId,
			d.[State] = s.[State],
			d.[Version] = s.[Version],
			d.RecordLastChangedUtc = s.RecordLastChangedUtc
		WHEN NOT MATCHED BY TARGET THEN
			-- Inserts new records AND records whose ActiveFrom changed (deleted above).
			INSERT (
				id,
				GeotabId,
				ActiveFrom,
				ActiveTo,
				DeviceId,
				Distance,
				DriverId,
				DurationTicks,
				LastModifiedDateTime,
				RuleId,
				RuleGeotabId,
				[State],
				[Version],
				RecordLastChangedUtc
			)
			VALUES (
				s.id,
				s.GeotabId,
				s.ActiveFrom,
				s.ActiveTo,
				s.DeviceId,
				s.Distance,
				s.DriverId,
				s.DurationTicks,
				s.LastModifiedDateTime,
				s.LookedUpRuleId,
				s.RuleGeotabId,
				s.[State],
				s.[Version],
				s.RecordLastChangedUtc
			);

		-- Record each rule and day of ActiveFrom of the staged events whose rule is not in
		-- Rules2 yet, so that spResolveExceptionEvents2RuleIds can fill in those events'
		-- RuleId once RuleProcessor2 writes the rule.
		MERGE dbo.ExceptionEvents2PendingRules AS p
		USING (
			SELECT
				RuleGeotabId,
				CAST(ActiveFrom AS date) AS ActiveFromDay,
				MAX(RecordLastChangedUtc) AS RecordLastChangedUtc
			FROM #TMP_DeduplicatedStagingData
			WHERE LookedUpRuleId IS NULL
			GROUP BY RuleGeotabId, CAST(ActiveFrom AS date)
		) AS s
		ON p.RuleGeotabId = s.RuleGeotabId AND p.ActiveFromDay = s.ActiveFromDay
		WHEN MATCHED THEN UPDATE SET
			p.RecordLastChangedUtc = s.RecordLastChangedUtc
		WHEN NOT MATCHED BY TARGET THEN
			INSERT (RuleGeotabId, ActiveFromDay, RecordLastChangedUtc)
			VALUES (s.RuleGeotabId, s.ActiveFromDay, s.RecordLastChangedUtc);

		-- Clear staging table.
		TRUNCATE TABLE dbo.stg_ExceptionEvents2;

		-- Drop temporary tables.
		DROP TABLE IF EXISTS #TMP_MovedRecordIds;
		DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
		
		-- Commit transaction if all steps successful.
        COMMIT TRANSACTION;
		
	END TRY
	BEGIN CATCH
		-- Rollback transaction if an error occurred.
        IF @@TRANCOUNT > 0
			ROLLBACK TRANSACTION;
			
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS #TMP_MovedRecordIds;
		DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
		
        -- Rethrow the error.
        THROW;
	END CATCH
END;
GO
-- ==========================================================================================
-- Description:
--   Fills in the RuleId of ExceptionEvents2 rows that were merged before their rule
--   reached Rules2. spMerge_stg_ExceptionEvents2 keeps each row's rule GeotabId in
--   RuleGeotabId and records, in ExceptionEvents2PendingRules, each rule and day of
--   ActiveFrom that has such rows. For each pending day whose rule is now in Rules2,
--   newest day first, this procedure sets RuleId, and RecordLastChangedUtc to
--   @RecordLastChangedUtc, on the rule's rows of that day that have no RuleId yet, and
--   removes the pending day once it is done.
--
-- Notes:
--  - Bounded per call: at most @MaxRows rows and @MaxDays pending days, so that a call
--    never works on more than a few days of ExceptionEvents2. The next calls carry on
--    with what is left.
--  - A pending day is recorded only for a day that had such rows, so a call never walks
--    through empty days. Newest day first: recent exceptions are filled in first, and a
--    rule with a long history waits behind no older day.
--  - The days are found once per call, with a hash join: the pending days of rules that
--    never reach Rules2 stay in the table, one per day, and looking each up in Rules2 in
--    turn would cost every call more as they grow.
--  - The adapter calls it right after spMerge_stg_ExceptionEvents2, in the same
--    transaction, with the latest RecordLastChangedUtc of the batch it merged.
--  - Returns one row: the number of rows updated, and the lowest and highest ActiveFrom
--    among them (NULL when none).
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spResolveExceptionEvents2RuleIds]
	@RecordLastChangedUtc datetime2(7)
AS
BEGIN
    SET NOCOUNT ON;

	DECLARE @MaxRows int = 10000;
	DECLARE @MaxDays int = 7;
	DECLARE @rowsLeft int = @MaxRows;
	DECLARE @seq int = 1;
	DECLARE @dayCount int;
	DECLARE @ruleGeotabId nvarchar(50);
	DECLARE @ruleId bigint;
	DECLARE @day date;
	DECLARE @dayStart datetime2(7);
	DECLARE @dayLast datetime2(7);
	DECLARE @Days TABLE (
		Seq int IDENTITY(1, 1) PRIMARY KEY,
		RuleGeotabId nvarchar(50) COLLATE DATABASE_DEFAULT NOT NULL,
		RuleId bigint NOT NULL,
		ActiveFromDay date NOT NULL
	);
	DECLARE @Resolved TABLE (ActiveFrom datetime2(7) NOT NULL);

	-- The newest pending days whose rule is now in Rules2. INSERT ... SELECT ... ORDER BY
	-- assigns the identity values in ORDER BY order.
	INSERT INTO @Days (RuleGeotabId, RuleId, ActiveFromDay)
	SELECT TOP (@MaxDays) p.RuleGeotabId, r.id, p.ActiveFromDay
	FROM dbo.ExceptionEvents2PendingRules AS p
	INNER JOIN dbo.Rules2 AS r ON r.GeotabId = p.RuleGeotabId
	ORDER BY p.ActiveFromDay DESC, p.RuleGeotabId
	OPTION (HASH JOIN);
	SET @dayCount = @@ROWCOUNT;

	WHILE @seq <= @dayCount AND @rowsLeft > 0
	BEGIN
		SELECT @ruleGeotabId = RuleGeotabId, @ruleId = RuleId, @day = ActiveFromDay
		FROM @Days
		WHERE Seq = @seq;

		-- The day's first and last datetime2(7) values. The last is 100 ns before the next
		-- day, except on the last day datetime2 holds, which has no next day.
		SET @dayStart = CAST(@day AS datetime2(7));
		IF @day < '9999-12-31'
			SET @dayLast = DATEADD(NANOSECOND, -100, DATEADD(DAY, 1, @dayStart));
		ELSE
			SET @dayLast = '9999-12-31 23:59:59.9999999';

		UPDATE TOP (@rowsLeft) d
		SET d.RuleId = @ruleId,
			d.RecordLastChangedUtc = @RecordLastChangedUtc
		OUTPUT inserted.ActiveFrom INTO @Resolved (ActiveFrom)
		FROM dbo.ExceptionEvents2 AS d
		WHERE d.RuleId IS NULL
		  AND d.RuleGeotabId IS NOT NULL
		  AND d.RuleGeotabId = @ruleGeotabId
		  AND d.ActiveFrom >= @dayStart
		  AND d.ActiveFrom <= @dayLast;

		SET @rowsLeft = @rowsLeft - @@ROWCOUNT;
		SET @seq = @seq + 1;

		-- A day that gave fewer rows than were allowed is done. Otherwise the next call
		-- carries on with the same day.
		IF @rowsLeft > 0
			DELETE FROM dbo.ExceptionEvents2PendingRules
			WHERE RuleGeotabId = @ruleGeotabId
			  AND ActiveFromDay = @day;
	END

	SELECT
		CAST(COUNT(*) AS bigint) AS ResolvedCount,
		MIN(ActiveFrom) AS ActiveFromMin,
		MAX(ActiveFrom) AS ActiveFromMax
	FROM @Resolved;
END;
GO
GRANT EXECUTE ON [dbo].[spResolveExceptionEvents2RuleIds] TO [geotabadapter_client] AS [dbo]
GO

-- Stop before anything else changes unless every part of this change is in place.
IF COL_LENGTH(N'dbo.ExceptionEvents2', N'RuleGeotabId') IS NULL
OR COL_LENGTH(N'dbo.ExceptionEvents2PendingRules', N'ActiveFromDay') IS NULL
OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[ExceptionEvents2]') AND name = N'IX_ExceptionEvents2_RuleGeotabId_Filtered')
OR CHARINDEX(N'MERGE dbo.ExceptionEvents2PendingRules AS p', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_ExceptionEvents2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_ExceptionEvents2]', N'P')), N'')) = 0
OR CHARINDEX(N'OUTPUT inserted.ActiveFrom INTO @Resolved (ActiveFrom)', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spResolveExceptionEvents2RuleIds]', N'P')), N'')) = 0
BEGIN
    RAISERROR('ERROR: The ExceptionEvents2 RuleGeotabId change was not completed (its column, table, index or procedures); see the error above. The database version has not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spFaultData2WithLagLeadLongLatBatch and spStatusData2WithLagLeadLongLatBatch
-- (change 10). Each batch below is kept identical to the procedure's last
-- definition in MSSQL_CumulativeSchemaCreation.sql, so that both install paths store
-- the same procedure. The check after them stops the run unless both are in place.
GO
-- ==========================================================================================
-- Description: Returns a batch of FaultData2 records with additional
--              metadata about the LogRecords2 table. Each returned record
--              also contains the DateTime, Latitude and Longitude values of the LogRecord2
--              records with DateTimes immediately before (or equal to) and after the 
--              DateTime of the FaultData2 record. This result set is intended to be used
--              for interpolation of location coordinates, speed, bearing and compass
--              direction for the subject FaultData2 records.
--
-- Parameters:
--		@MaxDaysPerBatch: The maximum number of days over which unprocessed FaultData records 
--			in a batch can span.
--		@MaxBatchSize: The maximum number of unprocessed FaultData records to retrieve for 
--			interpolation per batch.
--		@BufferMinutes: When getting the DateTime range of a batch of unprocessed FaultData 
--			records, this buffer is applied to either end of the DateTime range when 
--			selecting LogRecords to use for interpolation such that lag LogRecords can be 
--			obtained for records that are "early" in the batch and lead LogRecords can be 
--			obtained for records that are "late" in the batch.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spFaultData2WithLagLeadLongLatBatch]
	@MaxDaysPerBatch INT,
	@MaxBatchSize INT,
	@BufferMinutes INT
AS
BEGIN
	-- Use READ UNCOMMITTED to reduce contention. No writes are performed in this procedure
	-- and new uncommitted data should not adversely affect results.
	SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
	
    DECLARE
		-- Constants:
		@minAllowed_maxDaysPerBatchValue INT = 1,
		@maxAllowed_maxDaysPerBatchValue INT = 10,
		@minAllowed_maxBatchSizeValue INT = 10000,
		@maxAllowed_maxBatchSizeValue INT = 500000,
		@minAllowed_bufferMinutesValue INT = 10,
		@maxAllowed_bufferMinutesValue INT = 1440,
		
		-- The maximum number of days that can be spanned in a batch.
		@maxDaysPerBatchValue INT = @MaxDaysPerBatch,
		-- The maximum number of records to return.
        @maxBatchSizeValue INT = @MaxBatchSize,
		-- Buffer period, in minutes, for fetching encompassing values.
        @bufferMinutesValue INT = @BufferMinutes,

		-- Variables:
		@faultData2PrimaryPartitionMaxDateTime DATETIME2,
        @logRecords2MinDateTime DATETIME2,
        @logRecords2MaxDateTime DATETIME2,
		@storedProcedureName NVARCHAR(128) = OBJECT_NAME(@@PROCID),
		@unprocessedFaultDataMinDateTime DATETIME2,
		@unprocessedFaultDataMaxAllowedDateTime DATETIME2,
		@unprocessedFaultData2BatchMinDateTime DATETIME2,
		@unprocessedFaultData2BatchMaxDateTime DATETIME2,
		@bufferedUnprocessedFaultData2BatchMinDateTime DATETIME2,
		@bufferedUnprocessedFaultData2BatchMaxDateTime DATETIME2,
		@storedProcedureStart_time DATETIME,
        @start_time DATETIME,
        @end_time DATETIME,
        @start_time_string VARCHAR(30),
		@duration_string VARCHAR(30),
        @record_count INT;

    SET NOCOUNT ON;

	BEGIN TRY
		-- ======================================================================================
		-- Log start of stored procedure execution.
		SET @storedProcedureStart_time = GETDATE();
		SET @start_time = GETDATE();
		SET @start_time_string = CONVERT(VARCHAR, @start_time, 121);
		RAISERROR ('Executing stored procedure ''%s''. Start: %s', 0, 1, @storedProcedureName, @start_time_string) WITH NOWAIT;		
		RAISERROR ('> @maxDaysPerBatch: %d', 0, 1, @maxDaysPerBatchValue) WITH NOWAIT;
		RAISERROR ('> @maxBatchSize: %d', 0, 1, @maxBatchSizeValue) WITH NOWAIT;
		RAISERROR ('> @bufferMinutes: %d', 0, 1, @bufferMinutesValue) WITH NOWAIT;


	    -- ======================================================================================
		-- STEP 1: Validate input parameter values.
		RAISERROR ('Step 1 [Validating input parameter values]...', 0, 1) WITH NOWAIT;
		
		-- MaxDaysPerBatch
		IF @maxDaysPerBatchValue < @minAllowed_maxDaysPerBatchValue OR @maxDaysPerBatchValue > @maxAllowed_maxDaysPerBatchValue
		BEGIN
			RAISERROR('ERROR: @MaxDaysPerBatch (%d) is out of the allowed range [%d, %d].', 16, 1, 
				@maxDaysPerBatchValue, @minAllowed_maxDaysPerBatchValue, @maxAllowed_maxDaysPerBatchValue);
			RETURN;		
		END;
		
		-- MaxBatchSize
		IF @maxBatchSizeValue < @minAllowed_maxBatchSizeValue OR @maxBatchSizeValue > @maxAllowed_maxBatchSizeValue
		BEGIN
			RAISERROR('ERROR: @MaxBatchSize (%d) is out of the allowed range [%d, %d].', 16, 1, 
				@maxBatchSizeValue, @minAllowed_maxBatchSizeValue, @maxAllowed_maxBatchSizeValue);
			RETURN;		
		END;

		-- BufferMinutes
		IF @bufferMinutesValue < @minAllowed_bufferMinutesValue OR @bufferMinutesValue > @maxAllowed_bufferMinutesValue
		BEGIN
			RAISERROR('ERROR: @BufferMinutes (%d) is out of the allowed range [%d, %d].', 16, 1, 
				@bufferMinutesValue, @minAllowed_bufferMinutesValue, @maxAllowed_bufferMinutesValue);
			RETURN;		
		END;
		
		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('Step 1 completed. Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 2:
		-- Get the max DateTime value from the PRIMARY partition in the FaultData2 table: for each
		-- partition of FaultData2 on the PRIMARY filegroup, its latest DateTime, found by a seek within
		-- that partition, rather than by aggregating every FaultData2 record by partition.
		SELECT @faultData2PrimaryPartitionMaxDateTime = ISNULL(
			(
				SELECT MAX(pm.MaxDateTime)
				FROM
					sys.partitions P
				JOIN
					sys.allocation_units AU
					ON P.partition_id = AU.container_id
				JOIN
					sys.data_spaces DS
					ON AU.data_space_id = DS.data_space_id
				JOIN
					sys.filegroups FG
					ON DS.data_space_id = FG.data_space_id
				CROSS APPLY (
					SELECT MAX(S.DateTime) AS MaxDateTime
					FROM [dbo].[FaultData2] S
					WHERE $PARTITION.DateTimePartitionFunction_MyGeotabApiAdapter(S.DateTime) = P.partition_number
				) pm
				WHERE
					P.object_id = OBJECT_ID('dbo.FaultData2')
					AND P.index_id IN (0, 1)  -- 0 = heap, 1 = clustered index
					AND AU.type = 1  -- Only include IN_ROW_DATA to avoid duplication.
					AND FG.name = 'PRIMARY'
			), '1900-01-01'); -- Default value if the query result is NULL

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		DECLARE @faultData2PrimaryPartitionMaxDateTime_string VARCHAR(30) = FORMAT(@faultData2PrimaryPartitionMaxDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		RAISERROR ('STEP 2 Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		RAISERROR ('> @faultData2PrimaryPartitionMaxDateTime: %s', 0, 1, @faultData2PrimaryPartitionMaxDateTime_string) WITH NOWAIT;
		SET @start_time = @end_time;

	
		-- ======================================================================================
		-- STEP 3:
		-- Get min and max DateTime values by Device for unprocessed FaultDataLocations2
		-- records. Also get each such Device's first and last LogRecords2 DateTime from the
		-- earliest of those unprocessed DateTimes on. Do this ONLY for Devices that have both
		-- FaultData and LogRecords. Exclude data from the PRIMARY partition.
		-- The unprocessed records are aggregated once, into a temporary table, and each Device's
		-- first and last LogRecords2 DateTime is found by two seeks on IX_LogRecords2_DeviceId_DateTime,
		-- rather than by aggregating every LogRecords2 record from that earliest DateTime on.
		DROP TABLE IF EXISTS #TMP_DeviceDataMinMaxDateTimes;
		DROP TABLE IF EXISTS #TMP_UnprocessedFaultDataMinMax;

		SELECT
			fdl.DeviceId,
			MIN(fdl.DateTime) AS DeviceFaultData2MinDateTime,
			MAX(fdl.DateTime) AS DeviceFaultData2MaxDateTime
		INTO #TMP_UnprocessedFaultDataMinMax
		FROM dbo.FaultDataLocations2 fdl
		WHERE fdl.DateTime > @faultData2PrimaryPartitionMaxDateTime
		  AND fdl.LongLatProcessed = 0
		GROUP BY fdl.DeviceId;

		DECLARE @unprocessedFaultData2LowerBound DATETIME2 = (SELECT MIN(DeviceFaultData2MinDateTime) FROM #TMP_UnprocessedFaultDataMinMax);

		-- CROSS APPLY leaves out a Device with no LogRecords2 record from that DateTime on.
		SELECT
			fd.DeviceId,
			fd.DeviceFaultData2MinDateTime,
			fd.DeviceFaultData2MaxDateTime,
			lrmin.DateTime AS DeviceLogRecords2MinDateTime,
			lrmax.DateTime AS DeviceLogRecords2MaxDateTime
		INTO #TMP_DeviceDataMinMaxDateTimes
		FROM #TMP_UnprocessedFaultDataMinMax fd
		CROSS APPLY (
			SELECT TOP (1) lr.DateTime
			FROM dbo.LogRecords2 lr
			WHERE lr.DeviceId = fd.DeviceId
				AND lr.DateTime >= @unprocessedFaultData2LowerBound
			ORDER BY lr.DateTime ASC
		) lrmin
		CROSS APPLY (
			SELECT TOP (1) lr.DateTime
			FROM dbo.LogRecords2 lr
			WHERE lr.DeviceId = fd.DeviceId
				AND lr.DateTime >= @unprocessedFaultData2LowerBound
			ORDER BY lr.DateTime DESC
		) lrmax;
		-- Log.
		SET @record_count = @@ROWCOUNT;
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEP 3 (Create #TMP_DeviceDataMinMaxDateTimes) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		RAISERROR ('> Record Count: %d', 0, 1, @record_count) WITH NOWAIT;	
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 3A: 
		-- Add indexes to temporary table.
		CREATE INDEX IX_TMP_DeviceDataMinMaxDateTimes_DeviceId 
		ON #TMP_DeviceDataMinMaxDateTimes (DeviceId);

		CREATE INDEX IX_TMP_DeviceDataMinMaxDateTimes_DeviceLogRecords2MinDateTime 
		ON #TMP_DeviceDataMinMaxDateTimes (DeviceLogRecords2MinDateTime);

		CREATE INDEX IX_TMP_DeviceDataMinMaxDateTimes_DeviceLogRecords2MaxDateTime 
		ON #TMP_DeviceDataMinMaxDateTimes (DeviceLogRecords2MaxDateTime);

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEP 3A (Index #TMP_DeviceDataMinMaxDateTimes) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 4:
		-- Get the DateTime of the unprocessed FaultDataLocations2 record with the lowest 
		-- DateTime value that is greater than the max DateTime value from the PRIMARY partition 
		-- in the FaultDataLocations2 table.
		SELECT @unprocessedFaultDataMinDateTime = MIN(ddmm.DeviceFaultData2MinDateTime)
		FROM #TMP_DeviceDataMinMaxDateTimes ddmm;

		-- Determine the maximum allowed DateTime for the current batch based on adding @maxDaysPerBatchValue
		-- to the @unprocessedFaultDataMinDateTime.
		SELECT @unprocessedFaultDataMaxAllowedDateTime = DATEADD(SECOND, -1, DATEADD(DAY, @maxDaysPerBatchValue
		, CAST(CAST((@unprocessedFaultDataMinDateTime) AS DATE) AS DATETIME)));

		-- Get the minimun DateTime value of any LogRecord.
		SELECT @logRecords2MinDateTime = MIN(ddmm.DeviceLogRecords2MinDateTime)
		FROM #TMP_DeviceDataMinMaxDateTimes ddmm;

		-- Get the maximum DateTime value of any LogRecord.
		SELECT @logRecords2MaxDateTime = MAX(ddmm.DeviceLogRecords2MaxDateTime)
		FROM #TMP_DeviceDataMinMaxDateTimes ddmm;

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		DECLARE @unprocessedFaultDataMinDateTime_string VARCHAR(30) = FORMAT(@unprocessedFaultDataMinDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		DECLARE @unprocessedFaultDataMaxAllowedDateTime_string VARCHAR(30) = FORMAT(@unprocessedFaultDataMaxAllowedDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		DECLARE @logRecords2MinDateTime_string VARCHAR(30) = FORMAT(@logRecords2MinDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		DECLARE @logRecords2MaxDateTime_string VARCHAR(30) = FORMAT(@logRecords2MaxDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		RAISERROR ('STEP 4 Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		RAISERROR ('> @unprocessedFaultDataMinDateTime: %s', 0, 1, @unprocessedFaultDataMinDateTime_string) WITH NOWAIT;
		RAISERROR ('> @unprocessedFaultDataMaxAllowedDateTime: %s', 0, 1, @unprocessedFaultDataMaxAllowedDateTime_string) WITH NOWAIT;
		RAISERROR ('> @logRecords2MinDateTime: %s', 0, 1, @logRecords2MinDateTime_string) WITH NOWAIT;
		RAISERROR ('> @logRecords2MaxDateTime: %s', 0, 1, @logRecords2MaxDateTime_string) WITH NOWAIT;
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 5:
		-- Get up to the first @maxBatchSizeValue of FaultDataLocations2 records within the 
		-- @unprocessedFaultDataMinDateTime to @unprocessedFaultDataMaxAllowedDateTime DateTime 
		-- range. Also make sure not to exceed the @logRecords2MaxDateTime.
		SELECT TOP (@maxBatchSizeValue) 
			fdl.id
		INTO #TMP_BatchFaultDataLocationIds
		FROM FaultDataLocations2 fdl
		INNER JOIN #TMP_DeviceDataMinMaxDateTimes ddmmdt
			ON fdl.DeviceId = ddmmdt.DeviceId 
		WHERE fdl.LongLatProcessed = 0 
			AND fdl.DateTime BETWEEN (@unprocessedFaultDataMinDateTime) AND (@unprocessedFaultDataMaxAllowedDateTime)
			AND fdl.DateTime <= @logRecords2MaxDateTime;

		-- Log.
		SET @record_count = @@ROWCOUNT;
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEP 5 (Create #TMP_BatchFaultDataLocationIds) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		RAISERROR ('> Record Count: %d', 0, 1, @record_count) WITH NOWAIT;	
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 5A: 
		-- Add index to temporary table.
		CREATE INDEX IX_TMP_BatchFaultDataLocationIds_id
		ON #TMP_BatchFaultDataLocationIds (id);

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEP 5A (Index #TMP_BatchFaultDataLocationIds) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 6:
		-- Get the batch of unprocessed FaultData2 records.
		DROP TABLE IF EXISTS #TMP_UnprocessedFaultData2Batch;

		SELECT 
			bfdl.id,
			fd.GeotabId,
			fdl.DateTime,
			fdl.DeviceId,
			@logRecords2MinDateTime AS LogRecords2MinDateTime,
			@logRecords2MaxDateTime AS LogRecords2MaxDateTime,
			dlrmm.DeviceLogRecords2MinDateTime,
			dlrmm.DeviceLogRecords2MaxDateTime
		INTO #TMP_UnprocessedFaultData2Batch
		FROM #TMP_BatchFaultDataLocationIds bfdl
		LEFT JOIN dbo.FaultDataLocations2 fdl 
			ON bfdl.id = fdl.id
		LEFT JOIN #TMP_DeviceDataMinMaxDateTimes dlrmm 
			ON fdl.DeviceId = dlrmm.DeviceId
		LEFT JOIN dbo.FaultData2 fd
			ON bfdl.id = fd.id
		WHERE fd.DateTime BETWEEN @unprocessedFaultDataMinDateTime AND @unprocessedFaultDataMaxAllowedDateTime;

		-- Log.
		SET @record_count = @@ROWCOUNT;
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEP 6 (Create TMP_UnprocessedFaultData2Batch) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		RAISERROR ('> Record Count: %d', 0, 1, @record_count) WITH NOWAIT;	
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 6A:
		-- Add indexes to the temporary table.
		CREATE INDEX IX_TMP_UnprocessedFaultData2Batch_id 
		ON #TMP_UnprocessedFaultData2Batch (id);

		CREATE INDEX IX_TMP_UnprocessedFaultData2Batch_DateTime 
		ON #TMP_UnprocessedFaultData2Batch (DateTime);

		CREATE INDEX IX_TMP_UnprocessedFaultData2Batch_DeviceId_DateTime 
		ON #TMP_UnprocessedFaultData2Batch (DeviceId, DateTime);

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEP 6A (Index TMP_UnprocessedFaultData2Batch) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 7:
		-- Get the min and max DateTime values from #TMP_UnprocessedFaultData2Batch.
		SELECT @unprocessedFaultData2BatchMinDateTime = MIN(DateTime)
		FROM #TMP_UnprocessedFaultData2Batch;

		SELECT @unprocessedFaultData2BatchMaxDateTime = MAX(DateTime)
		FROM #TMP_UnprocessedFaultData2Batch;

		SELECT @bufferedUnprocessedFaultData2BatchMinDateTime = DATEADD(MINUTE, -@bufferMinutesValue, @unprocessedFaultData2BatchMinDateTime);
		SELECT @bufferedUnprocessedFaultData2BatchMaxDateTime = DATEADD(MINUTE, @bufferMinutesValue, @unprocessedFaultData2BatchMaxDateTime);

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		DECLARE @unprocessedFaultData2BatchMinDateTime_string VARCHAR(30) = FORMAT(@unprocessedFaultData2BatchMinDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		DECLARE @unprocessedFaultData2BatchMaxDateTime_string VARCHAR(30) = FORMAT(@unprocessedFaultData2BatchMaxDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		DECLARE @bufferedUnprocessedFaultData2BatchMinDateTime_string VARCHAR(30) = FORMAT(@bufferedUnprocessedFaultData2BatchMinDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		DECLARE @bufferedUnprocessedFaultData2BatchMaxDateTime_string VARCHAR(30) = FORMAT(@bufferedUnprocessedFaultData2BatchMaxDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');	
		RAISERROR ('STEP 7 Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		RAISERROR ('> @unprocessedFaultData2BatchMinDateTime: %s', 0, 1, @unprocessedFaultData2BatchMinDateTime_string) WITH NOWAIT;
		RAISERROR ('> @@unprocessedFaultData2BatchMaxDateTime: %s', 0, 1, @unprocessedFaultData2BatchMaxDateTime_string) WITH NOWAIT;
		RAISERROR ('> @bufferedUnprocessedFaultData2BatchMinDateTime: %s', 0, 1, @bufferedUnprocessedFaultData2BatchMinDateTime_string) WITH NOWAIT;
		RAISERROR ('> @bufferedUnprocessedFaultData2BatchMaxDateTime: %s', 0, 1, @bufferedUnprocessedFaultData2BatchMaxDateTime_string) WITH NOWAIT;		
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEPS 8-10:
		-- For each record in #TMP_UnprocessedFaultData2Batch, seek its Device's LogRecords2 records on
		-- IX_LogRecords2_DeviceId_DateTime: the one at the same DateTime (e), the latest one before
		-- it (p), not before @bufferedUnprocessedFaultData2BatchMinDateTime, and the earliest one
		-- after it (n), not after @bufferedUnprocessedFaultData2BatchMaxDateTime. Only the batch's
		-- Devices are read. The lag and lead LogRecords are chosen from these (k):
		--   1: e and n: lag e, lead n. Where a LogRecord-FaultData record pair have the exact same
		--      DateTime values, the LogRecord at that DateTime is the lag, as its location coordinates
		--      will be reflective of the actual location of the subject Device at the timestamp.
		--   2: e, no n, and p: lag p, lead e.
		--   3: e only: lag e, no lead.
		--   4: no e, and p: lag p, lead n (no lead when there is no n).
		--   Otherwise: no lag and no lead.
		-- Records from #TMP_UnprocessedFaultData2Batch with no lag are still returned. This is to
		-- avoid the situation in which the combination of data + @maxDaysPerBatchValue +
		-- @maxBatchSizeValue + @bufferMinutesValue might result in no records being returned and
		-- therefore rendering this procedure effectively unable to process any further data.
		SELECT fdb.id,
			fdb.GeotabId,
			fdb.DateTime AS FaultDataDateTime,
			fdb.DeviceId,
			CASE c.k WHEN 1 THEN e.DateTime WHEN 3 THEN e.DateTime WHEN 2 THEN p.DateTime WHEN 4 THEN p.DateTime END AS LagDateTime,
			CASE c.k WHEN 1 THEN e.Latitude WHEN 3 THEN e.Latitude WHEN 2 THEN p.Latitude WHEN 4 THEN p.Latitude END AS LagLatitude,
			CASE c.k WHEN 1 THEN e.Longitude WHEN 3 THEN e.Longitude WHEN 2 THEN p.Longitude WHEN 4 THEN p.Longitude END AS LagLongitude,
			CASE c.k WHEN 1 THEN e.Speed WHEN 3 THEN e.Speed WHEN 2 THEN p.Speed WHEN 4 THEN p.Speed END AS LagSpeed,
			CASE c.k WHEN 1 THEN n.DateTime WHEN 2 THEN e.DateTime WHEN 4 THEN n.DateTime END AS LeadDateTime,
			CASE c.k WHEN 1 THEN n.Latitude WHEN 2 THEN e.Latitude WHEN 4 THEN n.Latitude END AS LeadLatitude,
			CASE c.k WHEN 1 THEN n.Longitude WHEN 2 THEN e.Longitude WHEN 4 THEN n.Longitude END AS LeadLongitude,
			fdb.LogRecords2MinDateTime,
			fdb.LogRecords2MaxDateTime,
			fdb.DeviceLogRecords2MinDateTime,
			fdb.DeviceLogRecords2MaxDateTime
		FROM #TMP_UnprocessedFaultData2Batch fdb
		OUTER APPLY (
			SELECT TOP (1) lr.DateTime, lr.Latitude, lr.Longitude, lr.Speed
			FROM dbo.LogRecords2 lr
			WHERE lr.DeviceId = fdb.DeviceId
				AND lr.DateTime = fdb.DateTime
		) e
		OUTER APPLY (
			SELECT TOP (1) lr.DateTime, lr.Latitude, lr.Longitude, lr.Speed
			FROM dbo.LogRecords2 lr
			WHERE lr.DeviceId = fdb.DeviceId
				AND lr.DateTime < fdb.DateTime
				AND lr.DateTime >= @bufferedUnprocessedFaultData2BatchMinDateTime
			ORDER BY lr.DateTime DESC
		) p
		OUTER APPLY (
			SELECT TOP (1) lr.DateTime, lr.Latitude, lr.Longitude, lr.Speed
			FROM dbo.LogRecords2 lr
			WHERE lr.DeviceId = fdb.DeviceId
				AND lr.DateTime > fdb.DateTime
				AND lr.DateTime <= @bufferedUnprocessedFaultData2BatchMaxDateTime
			ORDER BY lr.DateTime ASC
		) n
		CROSS APPLY (SELECT CASE
				WHEN e.DateTime IS NOT NULL AND n.DateTime IS NOT NULL THEN 1
				WHEN e.DateTime IS NOT NULL AND p.DateTime IS NOT NULL THEN 2
				WHEN e.DateTime IS NOT NULL THEN 3
				WHEN p.DateTime IS NOT NULL THEN 4
			END AS k) c
		ORDER BY fdb.DateTime;
		-- Log.
		SET @record_count = @@ROWCOUNT;
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEPS 8-10 (LogRecordsWithLeads and final output) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		RAISERROR ('> Record Count: %d', 0, 1, @record_count) WITH NOWAIT;	
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 11: 
		-- Drop temporary tables.
		DROP TABLE IF EXISTS #TMP_DeviceDataMinMaxDateTimes;
		DROP TABLE IF EXISTS #TMP_BatchFaultDataLocationIds;
		DROP TABLE IF EXISTS #TMP_UnprocessedFaultData2Batch;
		DROP TABLE IF EXISTS #TMP_UnprocessedFaultDataMinMax;

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEP 11 (Drop temporary tables) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		SET @start_time = @end_time;
		

		-- ======================================================================================
		-- Log end of stored procedure execution.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @storedProcedureStart_time, @end_time));
		RAISERROR ('Stored procedure ''%s'' executed successfully. Total Duration: %s milliseconds', 0, 1, @storedProcedureName, @duration_string) WITH NOWAIT;	
    END TRY
    BEGIN CATCH
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS #TMP_DeviceDataMinMaxDateTimes;
		DROP TABLE IF EXISTS #TMP_BatchFaultDataLocationIds;
		DROP TABLE IF EXISTS #TMP_UnprocessedFaultData2Batch;
		DROP TABLE IF EXISTS #TMP_UnprocessedFaultDataMinMax;

        -- Rethrow the error.
        THROW;
    END CATCH
END;
GO
-- ==========================================================================================
-- Description: Returns a batch of StatusData2 records with additional
--              metadata about the LogRecords2 table. Each returned record
--              also contains the DateTime, Latitude and Longitude values of the LogRecord2
--              records with DateTimes immediately before (or equal to) and after the 
--              DateTime of the StatusData2 record. This result set is intended to be used
--              for interpolation of location coordinates, speed, bearing and compass
--              direction for the subject StatusData2 records.
--
-- Parameters:
--		@MaxDaysPerBatch: The maximum number of days over which unprocessed StatusData records 
--			in a batch can span.
--		@MaxBatchSize: The maximum number of unprocessed StatusData records to retrieve for 
--			interpolation per batch.
--		@BufferMinutes: When getting the DateTime range of a batch of unprocessed StatusData 
--			records, this buffer is applied to either end of the DateTime range when 
--			selecting LogRecords to use for interpolation such that lag LogRecords can be 
--			obtained for records that are "early" in the batch and lead LogRecords can be 
--			obtained for records that are "late" in the batch.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spStatusData2WithLagLeadLongLatBatch]
	@MaxDaysPerBatch INT,
	@MaxBatchSize INT,
	@BufferMinutes INT
AS
BEGIN
	-- Use READ UNCOMMITTED to reduce contention. No writes are performed in this procedure
	-- and new uncommitted data should not adversely affect results.
	SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
	
	DECLARE
		-- Constants:
		@minAllowed_maxDaysPerBatchValue INT = 1,
		@maxAllowed_maxDaysPerBatchValue INT = 10,
		@minAllowed_maxBatchSizeValue INT = 10000,
		@maxAllowed_maxBatchSizeValue INT = 500000,
		@minAllowed_bufferMinutesValue INT = 10,
		@maxAllowed_bufferMinutesValue INT = 1440,
		
		-- The maximum number of days that can be spanned in a batch.
		@maxDaysPerBatchValue INT = @MaxDaysPerBatch,
		-- The maximum number of records to return.
		@maxBatchSizeValue INT = @MaxBatchSize,
		-- Buffer period, in minutes, for fetching encompassing values.
		@bufferMinutesValue INT = @BufferMinutes,

		-- Variables:
		@statusData2PrimaryPartitionMaxDateTime DATETIME2,
        @logRecords2MinDateTime DATETIME2,
        @logRecords2MaxDateTime DATETIME2,
		@unprocessedStatusDataMinDateTime DATETIME2,
		@unprocessedStatusDataMaxAllowedDateTime DATETIME2,
		@unprocessedStatusData2BatchMinDateTime DATETIME2,
		@unprocessedStatusData2BatchMaxDateTime DATETIME2,
		@bufferedUnprocessedStatusData2BatchMinDateTime DATETIME2,
		@bufferedUnprocessedStatusData2BatchMaxDateTime DATETIME2,		
		@storedProcedureName NVARCHAR(128) = OBJECT_NAME(@@PROCID),
		@storedProcedureStart_time DATETIME,
        @start_time DATETIME,
        @end_time DATETIME,
        @start_time_string VARCHAR(30),
		@duration_string VARCHAR(30),
        @record_count INT;

	SET NOCOUNT ON;

	BEGIN TRY
		-- ======================================================================================
		-- Log start of stored procedure execution.
		SET @storedProcedureStart_time = GETDATE();
		SET @start_time = GETDATE();
		SET @start_time_string = CONVERT(VARCHAR, @start_time, 121);
		RAISERROR ('Executing stored procedure ''%s''. Start: %s', 0, 1, @storedProcedureName, @start_time_string) WITH NOWAIT;		
		RAISERROR ('> @maxDaysPerBatch: %d', 0, 1, @maxDaysPerBatchValue) WITH NOWAIT;
		RAISERROR ('> @maxBatchSize: %d', 0, 1, @maxBatchSizeValue) WITH NOWAIT;
		RAISERROR ('> @bufferMinutes: %d', 0, 1, @bufferMinutesValue) WITH NOWAIT;


	    -- ======================================================================================
		-- STEP 1: Validate input parameter values.
		RAISERROR ('Step 1 [Validating input parameter values]...', 0, 1) WITH NOWAIT;
		
		-- MaxDaysPerBatch
		IF @maxDaysPerBatchValue < @minAllowed_maxDaysPerBatchValue OR @maxDaysPerBatchValue > @maxAllowed_maxDaysPerBatchValue
		BEGIN
			RAISERROR('ERROR: @MaxDaysPerBatch (%d) is out of the allowed range [%d, %d].', 16, 1, 
				@maxDaysPerBatchValue, @minAllowed_maxDaysPerBatchValue, @maxAllowed_maxDaysPerBatchValue);
			RETURN;		
		END;
		
		-- MaxBatchSize
		IF @maxBatchSizeValue < @minAllowed_maxBatchSizeValue OR @maxBatchSizeValue > @maxAllowed_maxBatchSizeValue
		BEGIN
			RAISERROR('ERROR: @MaxBatchSize (%d) is out of the allowed range [%d, %d].', 16, 1, 
				@maxBatchSizeValue, @minAllowed_maxBatchSizeValue, @maxAllowed_maxBatchSizeValue);
			RETURN;		
		END;

		-- BufferMinutes
		IF @bufferMinutesValue < @minAllowed_bufferMinutesValue OR @bufferMinutesValue > @maxAllowed_bufferMinutesValue
		BEGIN
			RAISERROR('ERROR: @BufferMinutes (%d) is out of the allowed range [%d, %d].', 16, 1, 
				@bufferMinutesValue, @minAllowed_bufferMinutesValue, @maxAllowed_bufferMinutesValue);
			RETURN;		
		END;

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('Step 1 completed. Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		SET @start_time = @end_time;
		

		-- ======================================================================================
		-- STEP 2:
		-- Get the max DateTime value from the PRIMARY partition in the StatusData2 table: for each
		-- partition of StatusData2 on the PRIMARY filegroup, its latest DateTime, found by a seek within
		-- that partition, rather than by aggregating every StatusData2 record by partition.
		SELECT @statusData2PrimaryPartitionMaxDateTime = ISNULL(
			(
				SELECT MAX(pm.MaxDateTime)
				FROM
					sys.partitions P
				JOIN
					sys.allocation_units AU
					ON P.partition_id = AU.container_id
				JOIN
					sys.data_spaces DS
					ON AU.data_space_id = DS.data_space_id
				JOIN
					sys.filegroups FG
					ON DS.data_space_id = FG.data_space_id
				CROSS APPLY (
					SELECT MAX(S.DateTime) AS MaxDateTime
					FROM [dbo].[StatusData2] S
					WHERE $PARTITION.DateTimePartitionFunction_MyGeotabApiAdapter(S.DateTime) = P.partition_number
				) pm
				WHERE
					P.object_id = OBJECT_ID('dbo.StatusData2')
					AND P.index_id IN (0, 1)  -- 0 = heap, 1 = clustered index
					AND AU.type = 1  -- Only include IN_ROW_DATA to avoid duplication.
					AND FG.name = 'PRIMARY'
			), '1900-01-01'); -- Default value if the query result is NULL

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		DECLARE @statusData2PrimaryPartitionMaxDateTime_string VARCHAR(30) = FORMAT(@statusData2PrimaryPartitionMaxDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		RAISERROR ('STEP 2 Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		RAISERROR ('> @statusData2PrimaryPartitionMaxDateTime: %s', 0, 1, @statusData2PrimaryPartitionMaxDateTime_string) WITH NOWAIT;
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 3:
		-- Get min and max DateTime values by Device for unprocessed StatusDataLocations2
		-- records. Also get each such Device's first and last LogRecords2 DateTime from the
		-- earliest of those unprocessed DateTimes on. Do this ONLY for Devices that have both
		-- StatusData and LogRecords. Exclude data from the PRIMARY partition.
		-- The unprocessed records are aggregated once, into a temporary table, and each Device's
		-- first and last LogRecords2 DateTime is found by two seeks on IX_LogRecords2_DeviceId_DateTime,
		-- rather than by aggregating every LogRecords2 record from that earliest DateTime on.
		DROP TABLE IF EXISTS #TMP_DeviceDataMinMaxDateTimes;
		DROP TABLE IF EXISTS #TMP_UnprocessedStatusDataMinMax;

		SELECT
			sdl.DeviceId,
			MIN(sdl.DateTime) AS DeviceStatusData2MinDateTime,
			MAX(sdl.DateTime) AS DeviceStatusData2MaxDateTime
		INTO #TMP_UnprocessedStatusDataMinMax
		FROM dbo.StatusDataLocations2 sdl
		WHERE sdl.DateTime > @statusData2PrimaryPartitionMaxDateTime
		  AND sdl.LongLatProcessed = 0
		GROUP BY sdl.DeviceId;

		DECLARE @unprocessedStatusData2LowerBound DATETIME2 = (SELECT MIN(DeviceStatusData2MinDateTime) FROM #TMP_UnprocessedStatusDataMinMax);

		-- CROSS APPLY leaves out a Device with no LogRecords2 record from that DateTime on.
		SELECT
			sd.DeviceId,
			sd.DeviceStatusData2MinDateTime,
			sd.DeviceStatusData2MaxDateTime,
			lrmin.DateTime AS DeviceLogRecords2MinDateTime,
			lrmax.DateTime AS DeviceLogRecords2MaxDateTime
		INTO #TMP_DeviceDataMinMaxDateTimes
		FROM #TMP_UnprocessedStatusDataMinMax sd
		CROSS APPLY (
			SELECT TOP (1) lr.DateTime
			FROM dbo.LogRecords2 lr
			WHERE lr.DeviceId = sd.DeviceId
				AND lr.DateTime >= @unprocessedStatusData2LowerBound
			ORDER BY lr.DateTime ASC
		) lrmin
		CROSS APPLY (
			SELECT TOP (1) lr.DateTime
			FROM dbo.LogRecords2 lr
			WHERE lr.DeviceId = sd.DeviceId
				AND lr.DateTime >= @unprocessedStatusData2LowerBound
			ORDER BY lr.DateTime DESC
		) lrmax;
		-- Log.
		SET @record_count = @@ROWCOUNT;
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEP 3 (Create #TMP_DeviceDataMinMaxDateTimes) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		RAISERROR ('> Record Count: %d', 0, 1, @record_count) WITH NOWAIT;	
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 3A: 
		-- Add indexes to temporary table.
		CREATE INDEX IX_TMP_DeviceDataMinMaxDateTimes_DeviceId 
		ON #TMP_DeviceDataMinMaxDateTimes (DeviceId);

		CREATE INDEX IX_TMP_DeviceDataMinMaxDateTimes_DeviceLogRecords2MinDateTime 
		ON #TMP_DeviceDataMinMaxDateTimes (DeviceLogRecords2MinDateTime);

		CREATE INDEX IX_TMP_DeviceDataMinMaxDateTimes_DeviceLogRecords2MaxDateTime 
		ON #TMP_DeviceDataMinMaxDateTimes (DeviceLogRecords2MaxDateTime);

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEP 3A (Index #TMP_DeviceDataMinMaxDateTimes) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 4:
		-- Get the DateTime of the unprocessed StatusDataLocations2 record with the lowest 
		-- DateTime value that is greater than the max DateTime value from the PRIMARY partition 
		-- in the StatusDataLocations2 table.
		SELECT @unprocessedStatusDataMinDateTime = MIN(ddmm.DeviceStatusData2MinDateTime)
		FROM #TMP_DeviceDataMinMaxDateTimes ddmm;

		-- Determine the maximum allowed DateTime for the current batch based on adding @maxDaysPerBatchValue
		-- to the @unprocessedStatusDataMinDateTime. The purpose of this is to limit the number of 
		-- partitions that must be scanned as well as the potential number of LogRecords that
		-- may be returned in subsequent queries - which may be insignificant with smaller fleets,
		-- but can have a huge impact with larger fleets and their associated data volumes.
		SELECT @unprocessedStatusDataMaxAllowedDateTime = DATEADD(SECOND, -1, DATEADD(DAY, @maxDaysPerBatchValue
		, CAST(CAST((@unprocessedStatusDataMinDateTime) AS DATE) AS DATETIME)));

		-- Get the minimun DateTime value of any LogRecord.
		SELECT @logRecords2MinDateTime = MIN(ddmm.DeviceLogRecords2MinDateTime)
		FROM #TMP_DeviceDataMinMaxDateTimes ddmm;

		-- Get the maximum DateTime value of any LogRecord.
		SELECT @logRecords2MaxDateTime = MAX(ddmm.DeviceLogRecords2MaxDateTime)
		FROM #TMP_DeviceDataMinMaxDateTimes ddmm;

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		DECLARE @unprocessedStatusDataMinDateTime_string VARCHAR(30) = FORMAT(@unprocessedStatusDataMinDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		DECLARE @unprocessedStatusDataMaxAllowedDateTime_string VARCHAR(30) = FORMAT(@unprocessedStatusDataMaxAllowedDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		DECLARE @logRecords2MinDateTime_string VARCHAR(30) = FORMAT(@logRecords2MinDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		DECLARE @logRecords2MaxDateTime_string VARCHAR(30) = FORMAT(@logRecords2MaxDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		RAISERROR ('STEP 4 Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		RAISERROR ('> @unprocessedStatusDataMinDateTime: %s', 0, 1, @unprocessedStatusDataMinDateTime_string) WITH NOWAIT;
		RAISERROR ('> @unprocessedStatusDataMaxAllowedDateTime: %s', 0, 1, @unprocessedStatusDataMaxAllowedDateTime_string) WITH NOWAIT;
		RAISERROR ('> @logRecords2MinDateTime: %s', 0, 1, @logRecords2MinDateTime_string) WITH NOWAIT;
		RAISERROR ('> @logRecords2MaxDateTime: %s', 0, 1, @logRecords2MaxDateTime_string) WITH NOWAIT;
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 5:
		-- Get the ids of up to the first @maxBatchSizeValue of StatusDataLocations2 records within the 
		-- @unprocessedStatusDataMinDateTime to @unprocessedStatusDataMaxAllowedDateTime DateTime 
		-- range. Also make sure not to exceed the @logRecords2MaxDateTime.
		DROP TABLE IF EXISTS #TMP_BatchStatusDataLocationIds;

		SELECT TOP (@maxBatchSizeValue) 
			sdl.id
		INTO #TMP_BatchStatusDataLocationIds
		FROM dbo.StatusDataLocations2 sdl
		INNER JOIN #TMP_DeviceDataMinMaxDateTimes ddmmdt
			ON sdl.DeviceId = ddmmdt.DeviceId 
		WHERE sdl.LongLatProcessed = 0 
			AND sdl.DateTime BETWEEN (@unprocessedStatusDataMinDateTime) AND (@unprocessedStatusDataMaxAllowedDateTime)
			AND sdl.DateTime <= @logRecords2MaxDateTime;

		-- Log.
		SET @record_count = @@ROWCOUNT;
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEP 5 (Create #TMP_BatchStatusDataLocationIds) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		RAISERROR ('> Record Count: %d', 0, 1, @record_count) WITH NOWAIT;	
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 5A: 
		-- Add index to temporary table.
		CREATE INDEX IX_TMP_BatchStatusDataLocationIds_id
		ON #TMP_BatchStatusDataLocationIds (id);

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEP 5A (Index #TMP_BatchStatusDataLocationIds) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 6:
		-- Get the batch of unprocessed StatusData2 records.
		DROP TABLE IF EXISTS #TMP_UnprocessedStatusData2Batch;

		SELECT bsdl.id,
			sd.GeotabId,
			sdl.DateTime,
			sdl.DeviceId,
			@logRecords2MinDateTime AS LogRecords2MinDateTime,
			@logRecords2MaxDateTime AS LogRecords2MaxDateTime,
			dlrmm.DeviceLogRecords2MinDateTime,
			dlrmm.DeviceLogRecords2MaxDateTime
		INTO #TMP_UnprocessedStatusData2Batch
		FROM #TMP_BatchStatusDataLocationIds bsdl
		LEFT JOIN dbo.StatusDataLocations2 sdl
			ON bsdl.id = sdl.id
		LEFT JOIN #TMP_DeviceDataMinMaxDateTimes dlrmm
			ON sdl.DeviceId = dlrmm.DeviceId
		LEFT JOIN dbo.StatusData2 sd
			ON bsdl.id = sd.id
		WHERE sd.DateTime BETWEEN (@unprocessedStatusDataMinDateTime) AND (@unprocessedStatusDataMaxAllowedDateTime);

		-- Log.
		SET @record_count = @@ROWCOUNT;
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEP 6 (Create #TMP_UnprocessedStatusData2Batch) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		RAISERROR ('> Record Count: %d', 0, 1, @record_count) WITH NOWAIT;	
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 6A: 
		-- Add indexes to temporary table.
		CREATE INDEX IX_TMP_UnprocessedStatusData2Batch_id
		ON #TMP_UnprocessedStatusData2Batch (id);

		CREATE INDEX IX_TMP_UnprocessedStatusData2Batch_DateTime
		ON #TMP_UnprocessedStatusData2Batch (DateTime);

		CREATE INDEX IX_TMP_UnprocessedStatusData2Batch_DeviceId_DateTime
		ON #TMP_UnprocessedStatusData2Batch (DeviceId, DateTime);

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEP 6A (Index #TMP_UnprocessedStatusData2Batch) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		SET @start_time = @end_time;


		-- ======================================================================================
		-- STEP 7:
		-- Get the min and max DateTime values from the UnprocessedStatusData2Batch.
		SELECT @unprocessedStatusData2BatchMinDateTime = MIN(DateTime),
			@unprocessedStatusData2BatchMaxDateTime = MAX(DateTime)
		FROM #TMP_UnprocessedStatusData2Batch;

		SELECT @bufferedUnprocessedStatusData2BatchMinDateTime = DATEADD(MINUTE, -@bufferMinutesValue, @unprocessedStatusData2BatchMinDateTime);
		SELECT @bufferedUnprocessedStatusData2BatchMaxDateTime = DATEADD(MINUTE, @bufferMinutesValue, @unprocessedStatusData2BatchMaxDateTime);

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		DECLARE @unprocessedStatusData2BatchMinDateTime_string VARCHAR(30) = FORMAT(@unprocessedStatusData2BatchMinDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		DECLARE @unprocessedStatusData2BatchMaxDateTime_string VARCHAR(30) = FORMAT(@unprocessedStatusData2BatchMaxDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		DECLARE @bufferedUnprocessedStatusData2BatchMinDateTime_string VARCHAR(30) = FORMAT(@bufferedUnprocessedStatusData2BatchMinDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');
		DECLARE @bufferedUnprocessedStatusData2BatchMaxDateTime_string VARCHAR(30) = FORMAT(@bufferedUnprocessedStatusData2BatchMaxDateTime, 'yyyy-MM-dd HH:mm:ss.fffffff');	
		RAISERROR ('STEP 7 Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		RAISERROR ('> @unprocessedStatusData2BatchMinDateTime: %s', 0, 1, @unprocessedStatusData2BatchMinDateTime_string) WITH NOWAIT;
		RAISERROR ('> @unprocessedStatusData2BatchMaxDateTime: %s', 0, 1, @unprocessedStatusData2BatchMaxDateTime_string) WITH NOWAIT;
		RAISERROR ('> @bufferedUnprocessedStatusData2BatchMinDateTime: %s', 0, 1, @bufferedUnprocessedStatusData2BatchMinDateTime_string) WITH NOWAIT;
		RAISERROR ('> @bufferedUnprocessedStatusData2BatchMaxDateTime: %s', 0, 1, @bufferedUnprocessedStatusData2BatchMaxDateTime_string) WITH NOWAIT;		
		SET @start_time = @end_time;

		
		-- ======================================================================================
		-- STEPS 8-10:
		-- For each record in #TMP_UnprocessedStatusData2Batch, seek its Device's LogRecords2 records on
		-- IX_LogRecords2_DeviceId_DateTime: the one at the same DateTime (e), the latest one before
		-- it (p), not before @bufferedUnprocessedStatusData2BatchMinDateTime, and the earliest one
		-- after it (n), not after @bufferedUnprocessedStatusData2BatchMaxDateTime. Only the batch's
		-- Devices are read. The lag and lead LogRecords are chosen from these (k):
		--   1: e and n: lag e, lead n. Where a LogRecord-StatusData record pair have the exact same
		--      DateTime values, the LogRecord at that DateTime is the lag, as its location coordinates
		--      will be reflective of the actual location of the subject Device at the timestamp.
		--   2: e, no n, and p: lag p, lead e.
		--   3: e only: lag e, no lead.
		--   4: no e, and p: lag p, lead n (no lead when there is no n).
		--   Otherwise: no lag and no lead.
		-- Records from #TMP_UnprocessedStatusData2Batch with no lag are still returned. This is to
		-- avoid the situation in which the combination of data + @maxDaysPerBatchValue +
		-- @maxBatchSizeValue + @bufferMinutesValue might result in no records being returned and
		-- therefore rendering this procedure effectively unable to process any further data.
		SELECT sdb.id,
			sdb.GeotabId,
			sdb.DateTime AS StatusDataDateTime,
			sdb.DeviceId,
			CASE c.k WHEN 1 THEN e.DateTime WHEN 3 THEN e.DateTime WHEN 2 THEN p.DateTime WHEN 4 THEN p.DateTime END AS LagDateTime,
			CASE c.k WHEN 1 THEN e.Latitude WHEN 3 THEN e.Latitude WHEN 2 THEN p.Latitude WHEN 4 THEN p.Latitude END AS LagLatitude,
			CASE c.k WHEN 1 THEN e.Longitude WHEN 3 THEN e.Longitude WHEN 2 THEN p.Longitude WHEN 4 THEN p.Longitude END AS LagLongitude,
			CASE c.k WHEN 1 THEN e.Speed WHEN 3 THEN e.Speed WHEN 2 THEN p.Speed WHEN 4 THEN p.Speed END AS LagSpeed,
			CASE c.k WHEN 1 THEN n.DateTime WHEN 2 THEN e.DateTime WHEN 4 THEN n.DateTime END AS LeadDateTime,
			CASE c.k WHEN 1 THEN n.Latitude WHEN 2 THEN e.Latitude WHEN 4 THEN n.Latitude END AS LeadLatitude,
			CASE c.k WHEN 1 THEN n.Longitude WHEN 2 THEN e.Longitude WHEN 4 THEN n.Longitude END AS LeadLongitude,
			sdb.LogRecords2MinDateTime,
			sdb.LogRecords2MaxDateTime,
			sdb.DeviceLogRecords2MinDateTime,
			sdb.DeviceLogRecords2MaxDateTime
		FROM #TMP_UnprocessedStatusData2Batch sdb
		OUTER APPLY (
			SELECT TOP (1) lr.DateTime, lr.Latitude, lr.Longitude, lr.Speed
			FROM dbo.LogRecords2 lr
			WHERE lr.DeviceId = sdb.DeviceId
				AND lr.DateTime = sdb.DateTime
		) e
		OUTER APPLY (
			SELECT TOP (1) lr.DateTime, lr.Latitude, lr.Longitude, lr.Speed
			FROM dbo.LogRecords2 lr
			WHERE lr.DeviceId = sdb.DeviceId
				AND lr.DateTime < sdb.DateTime
				AND lr.DateTime >= @bufferedUnprocessedStatusData2BatchMinDateTime
			ORDER BY lr.DateTime DESC
		) p
		OUTER APPLY (
			SELECT TOP (1) lr.DateTime, lr.Latitude, lr.Longitude, lr.Speed
			FROM dbo.LogRecords2 lr
			WHERE lr.DeviceId = sdb.DeviceId
				AND lr.DateTime > sdb.DateTime
				AND lr.DateTime <= @bufferedUnprocessedStatusData2BatchMaxDateTime
			ORDER BY lr.DateTime ASC
		) n
		CROSS APPLY (SELECT CASE
				WHEN e.DateTime IS NOT NULL AND n.DateTime IS NOT NULL THEN 1
				WHEN e.DateTime IS NOT NULL AND p.DateTime IS NOT NULL THEN 2
				WHEN e.DateTime IS NOT NULL THEN 3
				WHEN p.DateTime IS NOT NULL THEN 4
			END AS k) c
		ORDER BY sdb.DateTime;
		-- Log.
		SET @record_count = @@ROWCOUNT;
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEPS 8-10 (LogRecordsWithLeads and final output) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		RAISERROR ('> Record Count: %d', 0, 1, @record_count) WITH NOWAIT;	
		SET @start_time = @end_time;		


		-- ======================================================================================
		-- STEP 11: 
		-- Drop temporary tables.
		DROP TABLE IF EXISTS #TMP_DeviceDataMinMaxDateTimes;
		DROP TABLE IF EXISTS #TMP_BatchStatusDataLocationIds;
		DROP TABLE IF EXISTS #TMP_UnprocessedStatusData2Batch;
		DROP TABLE IF EXISTS #TMP_UnprocessedStatusDataMinMax;

		-- Log.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @start_time, @end_time));
		RAISERROR ('STEP 11 (Drop temporary tables) Duration: %s milliseconds', 0, 1, @duration_string) WITH NOWAIT;
		SET @start_time = @end_time;


		-- ======================================================================================
		-- Log end of stored procedure execution.
		SET @end_time = GETDATE();
		SET @duration_string = CONVERT(VARCHAR, DATEDIFF(MILLISECOND, @storedProcedureStart_time, @end_time));
		RAISERROR ('Stored procedure ''%s'' executed successfully. Total Duration: %s milliseconds', 0, 1, @storedProcedureName, @duration_string) WITH NOWAIT;	
    END TRY
    BEGIN CATCH
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS #TMP_DeviceDataMinMaxDateTimes;
		DROP TABLE IF EXISTS #TMP_BatchStatusDataLocationIds;
		DROP TABLE IF EXISTS #TMP_UnprocessedStatusData2Batch;
		DROP TABLE IF EXISTS #TMP_UnprocessedStatusDataMinMax;

        -- Rethrow the error
        THROW;
    END CATCH
END;
GO

-- Stop before anything else changes unless both location batch procedures have their
-- 5.3.0.0 definition. A missing procedure or an unreadable definition is refused too.
IF CHARINDEX(N'INTO #TMP_UnprocessedFaultDataMinMax', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spFaultData2WithLagLeadLongLatBatch]', N'P')), N'')) = 0
OR CHARINDEX(N'CROSS APPLY (SELECT CASE', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spFaultData2WithLagLeadLongLatBatch]', N'P')), N'')) = 0
OR CHARINDEX(N'INTO #TMP_UnprocessedStatusDataMinMax', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spStatusData2WithLagLeadLongLatBatch]', N'P')), N'')) = 0
OR CHARINDEX(N'CROSS APPLY (SELECT CASE', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spStatusData2WithLagLeadLongLatBatch]', N'P')), N'')) = 0
OR CHARINDEX(N'fdb.DeviceLogRecords2MinDateTime', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spFaultData2WithLagLeadLongLatBatch]', N'P')), N'')) = 0
OR CHARINDEX(N'sdb.DeviceLogRecords2MinDateTime', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spStatusData2WithLagLeadLongLatBatch]', N'P')), N'')) = 0
BEGIN
    RAISERROR('ERROR: The location batch procedures were not created with their 5.3.0.0 definitions; see the error above. The database version has not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create fnStatsForLevel1DBMaintenance and update vwStatsForLevel1DBMaintenance
-- (change 11). Each batch below is kept identical to the object's definition in
-- MSSQL_CumulativeSchemaCreation.sql, so that both install paths store the same
-- function and view; CREATE OR ALTER keeps the view's owner and permissions. A check
-- after each stops the run unless it is in place.
GO

-- ==========================================================================================
-- Description:	Returns the modification counter and last update time of each statistics
--				object on a table in the dbo schema, one row per statistics object, for
--				vwStatsForLevel1DBMaintenance.
--
--				sys.dm_db_stats_properties is called once per statement, in a loop, rather
--				than for every statistics object in a single query. Each call on a
--				partitioned table's statistics holds execution memory in proportion to the
--				table's partition count until its statement ends, so one query making every
--				call holds that memory for all of them at once, which on a database with
--				many partitions can exhaust SQL Server's memory. Here each call's memory is
--				released when its own statement ends.
--
--				A statistics object that has never been built returns a row whose
--				modification_counter and last_updated are NULL; one dropped while the
--				function runs returns no row.
--
--				Tables whose names begin with stg_ (the staging tables) are left out. Each
--				merge procedure empties its staging table with TRUNCATE TABLE, so
--				statistics on one have no lasting value, and Level 1 maintenance updating
--				them while a merge ran could deadlock with it (error 1205). SQL Server's
--				automatic statistics updates still cover them.
-- ==========================================================================================
CREATE OR ALTER FUNCTION [dbo].[fnStatsForLevel1DBMaintenance]()
RETURNS @mods TABLE (object_id int NOT NULL, stats_id int NOT NULL, modification_counter bigint NULL, last_updated datetime2(7) NULL)
AS
BEGIN
    DECLARE @stats TABLE (n int IDENTITY(1, 1) PRIMARY KEY, object_id int NOT NULL, stats_id int NOT NULL);
    INSERT INTO @stats (object_id, stats_id)
    SELECT st.object_id, st.stats_id
    FROM sys.stats st
    INNER JOIN sys.tables tbl ON tbl.object_id = st.object_id
    INNER JOIN sys.schemas sch ON sch.schema_id = tbl.schema_id
    WHERE sch.name = 'dbo'
    AND tbl.name NOT LIKE N'stg[_]%';
    DECLARE @i int = 1, @last int = (SELECT MAX(n) FROM @stats), @object_id int, @stats_id int;
    WHILE @i <= @last
    BEGIN
        SELECT @object_id = object_id, @stats_id = stats_id FROM @stats WHERE n = @i;
        INSERT INTO @mods (object_id, stats_id, modification_counter, last_updated)
        SELECT sp.object_id, sp.stats_id, sp.modification_counter, sp.last_updated
        FROM sys.dm_db_stats_properties(@object_id, @stats_id) sp;
        SET @i += 1;
    END;
    RETURN;
END;
GO

-- Stop before the view is changed unless fnStatsForLevel1DBMaintenance has its 5.3.0.0
-- definition. Part 2's batches are not one transaction: without -b, if the batch above
-- failed while an earlier version of the function existed, the view below would
-- otherwise be created over that earlier version, still at version 5.2.0.0.
-- After this check, or any earlier one, sets NOEXEC, sqlcmd still compiles the view's
-- batch below without running it; if the function is missing, that prints "Invalid
-- object name 'dbo.fnStatsForLevel1DBMaintenance'" (Msg 208), which follows from the
-- first error and is not a second problem. The view is not changed.
IF OBJECT_ID(N'[dbo].[fnStatsForLevel1DBMaintenance]', N'TF') IS NULL
OR CHARINDEX(N'FROM sys.dm_db_stats_properties(@object_id, @stats_id) sp', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[fnStatsForLevel1DBMaintenance]', N'TF')), N'')) = 0
OR CHARINDEX(N'AND tbl.name NOT LIKE N''stg[_]%''', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[fnStatsForLevel1DBMaintenance]', N'TF')), N'')) = 0
BEGIN
    RAISERROR('ERROR: The function fnStatsForLevel1DBMaintenance, which the Level 1 maintenance view vwStatsForLevel1DBMaintenance reads, was not created with its 5.3.0.0 definition; see the error above. The view and the database version have not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
GO

-- ==========================================================================================
-- Description:	Returns a list of tables that have had at least 1000 modifications since the
--				last time statistics were updated.
--
--				Each table's row count is taken from its heap or clustered index alone, and
--				its statistics are aggregated separately. Before version 5.2.0.0 this view
--				joined the per-index partition statistics to the statistics objects before
--				summing, which repeated every row count once per statistics object: the row
--				count was multiplied by the number of indexes times the number of statistics,
--				and PctModsSinceLastStatsUpdate was divided by the same factor.
--
--				Only tables in the dbo schema are returned. A database shared with the
--				Geotab DIG Adapter also holds its gda schema, which it maintains itself.
--
--				The statistics' modification counters come from fnStatsForLevel1DBMaintenance,
--				which calls sys.dm_db_stats_properties once per statement. Before version
--				5.3.0.0 this view made every call in one statement, and each call on a
--				partitioned table's statistics holds execution memory in proportion to the
--				table's partition count until its statement ends, so on a database with
--				many partitions reading the view could exhaust SQL Server's memory.
--
--				Tables whose names begin with stg_ (the staging tables) are left out. Each
--				merge procedure empties its staging table with TRUNCATE TABLE, so
--				statistics on one have no lasting value. Before version 5.3.0.0 they were
--				returned, and Level 1 maintenance updating them while a merge ran could
--				deadlock with it (error 1205). SQL Server's automatic statistics updates
--				still cover them.
-- ==========================================================================================
CREATE OR ALTER VIEW [dbo].[vwStatsForLevel1DBMaintenance]
AS
WITH UserTables AS (
    SELECT tbl.object_id,
        sch.name AS SchemaName,
        tbl.name AS TableName
    FROM sys.tables tbl
    INNER JOIN sys.schemas sch
		ON tbl.schema_id = sch.schema_id
    WHERE sch.name = 'dbo'
    AND tbl.name NOT LIKE N'stg[_]%'
),
TableRows AS (
    SELECT ut.object_id,
        SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.row_count ELSE 0 END) AS RecordCount,
        SUM(ps.used_page_count * 8) AS UsedSpaceKB,
        SUM(ps.reserved_page_count * 8) AS ReservedSpaceKB,
        (SUM(ps.reserved_page_count) - SUM(ps.used_page_count)) * 8 AS FreeSpaceKB
    FROM UserTables ut
    INNER JOIN sys.dm_db_partition_stats ps
		ON ps.object_id = ut.object_id
    GROUP BY ut.object_id
),
TableModifications AS (
    SELECT sm.object_id,
        MAX(sm.modification_counter) AS ModsSinceLastStatsUpdate,
        MAX(sm.last_updated) AS LastStatsUpdate
    FROM dbo.fnStatsForLevel1DBMaintenance() sm
    GROUP BY sm.object_id
),
TableStats AS (
    SELECT ut.SchemaName,
        ut.TableName,
        tr.RecordCount,
        tr.UsedSpaceKB,
        tr.ReservedSpaceKB,
        tr.FreeSpaceKB,
        tm.ModsSinceLastStatsUpdate,
        tm.LastStatsUpdate
    FROM UserTables ut
    INNER JOIN TableRows tr
		ON tr.object_id = ut.object_id
    INNER JOIN TableModifications tm
		ON tm.object_id = ut.object_id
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

-- Stop before anything else changes unless fnStatsForLevel1DBMaintenance and
-- vwStatsForLevel1DBMaintenance have their 5.3.0.0 definitions. A missing function or
-- view, or an unreadable definition, is refused too.
-- Without -b, sqlcmd goes on to the next batch after an error; when the function's
-- batch fails, the check above stops the run before the view is changed.
IF OBJECT_ID(N'[dbo].[fnStatsForLevel1DBMaintenance]', N'TF') IS NULL
OR CHARINDEX(N'FROM sys.dm_db_stats_properties(@object_id, @stats_id) sp', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[fnStatsForLevel1DBMaintenance]', N'TF')), N'')) = 0
OR CHARINDEX(N'AND tbl.name NOT LIKE N''stg[_]%''', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[fnStatsForLevel1DBMaintenance]', N'TF')), N'')) = 0
OR CHARINDEX(N'FROM dbo.fnStatsForLevel1DBMaintenance() sm', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[vwStatsForLevel1DBMaintenance]', N'V')), N'')) = 0
OR CHARINDEX(N'AND tbl.name NOT LIKE N''stg[_]%''', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[vwStatsForLevel1DBMaintenance]', N'V')), N'')) = 0
BEGIN
    RAISERROR('ERROR: The Level 1 maintenance view vwStatsForLevel1DBMaintenance or its function fnStatsForLevel1DBMaintenance was not created with its 5.3.0.0 definition; see the error above. The database version has not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update vwStatsForLevel2DBMaintenance (change 14). The batch below is kept identical
-- to the view's definition in MSSQL_CumulativeSchemaCreation.sql, so that both install
-- paths store the same view; CREATE OR ALTER keeps the view's owner and permissions. A
-- check after it stops the run unless it is in place.
GO

-- ==========================================================================================
-- Description:	Returns a list of indexes that are at least 1KB in size with fragmentation of
--				over 10 percent. Includes stats by individual partition as well as
--				TotalPartitions and HighFragPartitions columns which show the number of 
--				partitions in the subject table as well as the number of partitions with 
--				fragmentation of over 30% for the subject index. These can help in
--				determining whether to reorgainize or rebuild an entire index or just 
--				specific partitions.
--
--				Only indexes on tables in the dbo schema are returned, and the index
--				statistics are read table by table so that nothing outside dbo is read at
--				all. A database shared with the Geotab DIG Adapter also holds its gda
--				schema, which it maintains itself.
--
--				Indexes of tables whose names begin with stg_ (the staging tables) are
--				left out. Each merge procedure empties its staging table with TRUNCATE
--				TABLE, so rebuilding or reorganizing one of its indexes is pointless. Before
--				version 5.3.0.0 they were returned, and the group and rule processors,
--				which didn't pause for Level 2 maintenance then, could be merging into
--				one.
--
--				XML and spatial indexes, and indexes other than columnstore indexes
--				that don't allow page locks (ALLOW_PAGE_LOCKS = OFF), are left out too.
--				Level 2 can't rebuild or reorganize an XML or spatial index one
--				partition at a time, or reorganize an index without page locks, and one
--				such statement failed the whole run. Before version 5.3.0.0 they were
--				returned.
-- ==========================================================================================
CREATE OR ALTER VIEW [dbo].[vwStatsForLevel2DBMaintenance]
AS
WITH DboTables AS (
    -- TOP stops the optimizer applying the schema filter after the index statistics have been read.
    -- Without it the plan applies the function below to every table in the database and discards the
    -- rows outside this schema afterwards - so it reads them all.
    SELECT TOP (2147483647) obj.object_id,
        sch.name AS SchemaName,
        obj.name AS TableName
    FROM sys.objects obj
    INNER JOIN sys.schemas sch
		ON obj.schema_id = sch.schema_id
    WHERE sch.name = 'dbo'
        AND obj.type = 'U'
        AND obj.name NOT LIKE N'stg[_]%'
),
RawPartitionStats AS (
    SELECT dt.SchemaName,
        dt.TableName,
        idx.name AS IndexName,
        ps.partition_number AS PartitionNumber,
        ps.avg_fragmentation_in_percent AS FragmentationPct,
        ps.page_count * 8 AS IndexSizeKB
    FROM DboTables dt
    -- LIMITED reports each index's leaf level, which is what REORGANIZE and REBUILD act on, and reads only the pages
    -- above it. DETAILED returned a row for every upper level too, and the highest fragmentation among them - often a
    -- small upper level's - decided, so a healthy index could be offered for a rebuild.
    CROSS APPLY sys.dm_db_index_physical_stats(DB_ID(), dt.object_id, NULL, NULL, 'LIMITED') ps
    INNER JOIN sys.indexes idx
		ON ps.object_id = idx.object_id AND ps.index_id = idx.index_id
    WHERE ps.index_id > 0 -- (exclude heap indexes)
      -- In-row data only, so that each row's fragmentation and size describe the same allocation unit.
      AND ps.alloc_unit_type_desc = N'IN_ROW_DATA'
      -- Only the indexes that the statements Level 2 issues (REBUILD and REORGANIZE, of the whole index or of one
      -- partition) can act on: clustered and nonclustered row-store indexes (types 1 and 2) that allow page locks, and
      -- columnstore indexes (types 5 and 6, which report page locks off, but both statements work on them). An XML or
      -- spatial index can't be rebuilt or reorganized one partition at a time (error 7731), and an index with
      -- ALLOW_PAGE_LOCKS = OFF can't be reorganized (error 1943); one such failed statement failed the whole Level 2
      -- run. Level 2 now leaves them alone. Before version 5.3.0.0 they were returned.
      AND ((idx.type IN (1, 2) AND idx.allow_page_locks = 1) OR idx.type IN (5, 6))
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

-- Stop before anything else changes unless vwStatsForLevel2DBMaintenance has its 5.3.0.0
-- definition. A missing view, or an unreadable definition, is refused too. Without -b,
-- sqlcmd goes on to the next batch after an error, and this check then stops the run.
IF OBJECT_ID(N'[dbo].[vwStatsForLevel2DBMaintenance]', N'V') IS NULL
OR CHARINDEX(N'AND obj.name NOT LIKE N''stg[_]%''', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[vwStatsForLevel2DBMaintenance]', N'V')), N'')) = 0
BEGIN
    RAISERROR('ERROR: The Level 2 maintenance view vwStatsForLevel2DBMaintenance was not created with its 5.3.0.0 definition; see the error above. The database version has not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- Stop before anything else changes if a procedure or index above was not created
-- with its 5.3.0.0 definition. sqlcmd without -b, like SSMS, goes on to the next
-- batch after an error. A missing procedure or index, or an unreadable definition,
-- is refused too; the database version stays 5.2.0.0, and this script can be run
-- again once the cause is fixed.
IF
   CHARINDEX(N'AND EXISTS (SELECT 1 FROM dbo.stg_Devices2)', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_Devices2]', N'P')), N'')) = 0
OR CHARINDEX(N'AND EXISTS (SELECT 1 FROM dbo.stg_Users2)', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_Users2]', N'P')), N'')) = 0
OR CHARINDEX(N'AND EXISTS (SELECT 1 FROM dbo.stg_Zones2)', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_Zones2]', N'P')), N'')) = 0
OR CHARINDEX(N'AND EXISTS (SELECT 1 FROM dbo.stg_ZoneTypes2)', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_ZoneTypes2]', N'P')), N'')) = 0
OR CHARINDEX(N'AND EXISTS (SELECT 1 FROM dbo.stg_Groups2)', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_Groups2]', N'P')), N'')) = 0
OR CHARINDEX(N'AND EXISTS (SELECT 1 FROM dbo.stg_Rules2)', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_Rules2]', N'P')), N'')) = 0
OR CHARINDEX(N'AND EXISTS (SELECT 1 FROM dbo.stg_Diagnostics2)', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_Diagnostics2]', N'P')), N'')) = 0
OR CHARINDEX(N's.RecordLastChangedUtc -- Written again now: use the staged parent''s stamp, not the old one', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_DVIRLogs2]', N'P')), N'')) = 0
OR CHARINDEX(N's.RecordLastChangedUtc -- Written again now: use the staged parent''s stamp, not the old one', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_DVIRDefects2]', N'P')), N'')) = 0
OR CHARINDEX(N'AS TargetId', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_Trips2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_Trips2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_Devices2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_Users2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_Zones2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_ZoneTypes2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_Groups2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_Rules2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_Diagnostics2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_DVIRLogs2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_DVIRDefects2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_DriverChanges2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_ChargeEvents2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_DeviceStatusInfo2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_DVIRDefectRemarks2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_DutyStatusAvailabilities2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_FuelAndEnergyUsed2]', N'P')), N'')) = 0
OR CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_ShipmentLogs2]', N'P')), N'')) = 0
OR CHARINDEX(N'FROM dbo.DriverChanges2 AS d', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_DriverChanges2]', N'P')), N'')) = 0
OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[DiagnosticIds2]') AND name = N'IX_DiagnosticIds2_GeotabId')
OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[FuelAndEnergyUsed2]') AND name = N'UI_FuelAndEnergyUsed2_Id' AND is_unique = 1)
OR NOT EXISTS (
    -- IX_LogRecords2_DeviceId_DateTime is matching: the same test as change 13's step above.
    SELECT 1
    FROM sys.indexes AS i
    INNER JOIN sys.partition_schemes AS ps ON ps.data_space_id = i.data_space_id
    WHERE i.object_id = OBJECT_ID(N'[dbo].[LogRecords2]')
      AND i.name = N'IX_LogRecords2_DeviceId_DateTime'
      AND i.type = 2 AND i.is_unique = 0 AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND i.has_filter = 0
      AND ps.name = N'DateTimePartitionScheme_MyGeotabApiAdapter'
      AND NOT EXISTS (SELECT 1 FROM sys.index_columns AS ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND (ic.is_included_column = 1 OR ic.key_ordinal > 2))
      AND EXISTS (SELECT 1 FROM sys.index_columns AS ic INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 1 AND ic.is_descending_key = 0 AND c.name = N'DeviceId')
      AND EXISTS (SELECT 1 FROM sys.index_columns AS ic INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 2 AND ic.is_descending_key = 0 AND c.name = N'DateTime')
      AND EXISTS (SELECT 1 FROM sys.index_columns AS ic INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.partition_ordinal = 1 AND c.name = N'DateTime'))
OR EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[LogRecords2]') AND name = N'UI_LogRecords2_DeviceId_DateTime')
BEGIN
    RAISERROR('ERROR: A merge procedure or index was not created with its 5.3.0.0 definition; see the error above. The database version has not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
GO

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Make the six sentinel rows active again where an earlier version marked them
-- deleted (change 2). A new installation inserts them active, and the merges above
-- no longer mark them deleted.
BEGIN TRY
    BEGIN TRANSACTION;
    UPDATE dbo.Devices2
    SET EntityStatus = 1, RecordLastChangedUtc = GETUTCDATE()
    WHERE id = -1 AND EntityStatus <> 1;
    UPDATE dbo.Users2
    SET EntityStatus = 1, RecordLastChangedUtc = GETUTCDATE()
    WHERE id IN (-1, -2, -3) AND EntityStatus <> 1;
    UPDATE dbo.Rules2
    SET EntityStatus = 1, RecordLastChangedUtc = GETUTCDATE()
    WHERE id = -1 AND EntityStatus <> 1;
    UPDATE dbo.Zones2
    SET EntityStatus = 1, RecordLastChangedUtc = GETUTCDATE()
    WHERE id = -1 AND EntityStatus <> 1;
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    DECLARE @reactivationError NVARCHAR(2048) = ERROR_MESSAGE();
    RAISERROR('ERROR: Making the sentinel rows active again failed: %s The database version has not been changed. Fix the cause and run this script again.', 16, 1, @reactivationError);
    SET NOEXEC ON;
END CATCH
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Rename RecordCreationTimeUtc to RecordLastChangedUtc on DutyStatusLogs2 and
-- stg_DutyStatusLogs2, with their two indexes, and create spMerge_stg_DutyStatusLogs2
-- again with the new name (change 6). One transaction spans the batches below; the
-- check at the end commits it only when every rename and the procedure are in place,
-- and otherwise rolls it back and stops before the version update. This group must
-- stay the last in Part 2, so that nothing that can fail runs between its commit and
-- Part 3. A NOEXEC set by an earlier failure skips it entirely.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH(N'dbo.DutyStatusLogs2', N'RecordCreationTimeUtc') IS NOT NULL
   AND COL_LENGTH(N'dbo.DutyStatusLogs2', N'RecordLastChangedUtc') IS NULL
    EXEC sp_rename N'dbo.DutyStatusLogs2.RecordCreationTimeUtc', N'RecordLastChangedUtc', N'COLUMN';
IF COL_LENGTH(N'dbo.stg_DutyStatusLogs2', N'RecordCreationTimeUtc') IS NOT NULL
   AND COL_LENGTH(N'dbo.stg_DutyStatusLogs2', N'RecordLastChangedUtc') IS NULL
    EXEC sp_rename N'dbo.stg_DutyStatusLogs2.RecordCreationTimeUtc', N'RecordLastChangedUtc', N'COLUMN';
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.DutyStatusLogs2') AND name = N'IX_DutyStatusLogs2_RecordCreationTimeUtc')
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.DutyStatusLogs2') AND name = N'IX_DutyStatusLogs2_RecordLastChangedUtc')
    EXEC sp_rename N'dbo.DutyStatusLogs2.IX_DutyStatusLogs2_RecordCreationTimeUtc', N'IX_DutyStatusLogs2_RecordLastChangedUtc', N'INDEX';
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.stg_DutyStatusLogs2') AND name = N'IX_stg_DutyStatusLogs2_RecordCreationTimeUtc')
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.stg_DutyStatusLogs2') AND name = N'IX_stg_DutyStatusLogs2_RecordLastChangedUtc')
    EXEC sp_rename N'dbo.stg_DutyStatusLogs2.IX_stg_DutyStatusLogs2_RecordCreationTimeUtc', N'IX_stg_DutyStatusLogs2_RecordLastChangedUtc', N'INDEX';
GO

-- An error above that ended the transaction (XACT_ABORT rolls it back) must stop the
-- run here: the procedure below would otherwise be created outside the transaction.
IF @@TRANCOUNT = 0
BEGIN
    RAISERROR('ERROR: Renaming RecordCreationTimeUtc on DutyStatusLogs2 failed; see the error above. The DutyStatusLogs2 objects and the database version have not been changed. Fix the cause and run this script again.', 16, 1);
    SET NOEXEC ON;
END
-- After an earlier error has stopped the run, SQL Server still compiles the next
-- batch, so it also reports "Invalid column name 'RecordLastChangedUtc'" (Msg 207)
-- for spMerge_stg_DutyStatusLogs2. That message follows from the first error and is
-- not its cause. (This note sits in this batch on purpose: a comment in the next
-- batch would become part of the procedure's stored definition.)
GO
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DutyStatusLogs2 staging table to the DutyStatusLogs2
--   table and then truncates the staging table. Handles changes to the DateTime 
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--  - Uses a multi-step process (DELETE movers + MERGE) within a transaction.
-- ==========================================================================================
CREATE OR ALTER PROCEDURE [dbo].[spMerge_stg_DutyStatusLogs2]
AS
BEGIN
    SET NOCOUNT ON;

	-- Create temporary table to store IDs of any records where DateTime has changed.
	DROP TABLE IF EXISTS #TMP_MovedRecordIds;
	CREATE TABLE #TMP_MovedRecordIds (id uniqueidentifier PRIMARY KEY);
	
	-- Create temporary table to store the de-duplicated staging table data. Add a rownum
	-- column so that it is not necessary to list all columns when populating this table.
	DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
	SELECT *, 
		CAST(NULL AS INT) AS rownum  
	INTO #TMP_DeduplicatedStagingData
	FROM dbo.stg_DutyStatusLogs2
	WHERE 1 = 0;

	BEGIN TRY
		BEGIN TRANSACTION;

		-- De-duplicate staging table by selecting the latest record per id.
		-- Uses ROW_NUMBER() partitioned by id, ordering by RecordLastChangedUtc descending.
		INSERT INTO #TMP_DeduplicatedStagingData
		SELECT *
		FROM (
			SELECT
				stg.*,
				ROW_NUMBER() OVER (PARTITION BY stg.id ORDER BY stg.RecordLastChangedUtc DESC) AS rownum
			FROM dbo.stg_DutyStatusLogs2 stg
		) AS sub
		WHERE sub.rownum = 1;

        -- Identify records where DateTime has changed.
        INSERT INTO #TMP_MovedRecordIds (id)
        SELECT s.id
        FROM #TMP_DeduplicatedStagingData s
        INNER JOIN dbo.DutyStatusLogs2 d ON s.id = d.id
        WHERE s.[DateTime] <> d.[DateTime];

        -- Delete the old versions of these records from the target table.
        DELETE d
        FROM dbo.DutyStatusLogs2 AS d
        INNER JOIN #TMP_MovedRecordIds m ON d.id = m.id;

		-- Perform upsert.
		MERGE INTO dbo.DutyStatusLogs2 AS d
		USING #TMP_DeduplicatedStagingData AS s
		-- id is unique key and logical key for matching. 
		ON d.id = s.id
		WHEN MATCHED AND EXISTS (
			-- The change test. EXCEPT compares the rows as IS DISTINCT FROM does: NULL equals NULL and differs from every value.
			-- DateTime not evaluated because movers were deleted.
			-- DeferralStatusId not evaluated.
			-- RecordLastChangedUtc not evaluated as it should never match.
			SELECT d.GeotabId,
			       d.Annotations,
			       d.CoDrivers,
			       d.DeferralMinutes,
			       d.DeferralStatus,
			       d.DeviceId,
			       d.DistanceSinceValidCoordinates,
			       d.DriverId,
			       d.EditDateTime,
			       d.EditRequestedByUserId,
			       d.EngineHours,
			       d.EventCheckSum,
			       d.EventCode,
			       d.EventRecordStatus,
			       d.EventType,
			       d.IsHidden,
			       d.IsIgnored,
			       d.IsTransitioning,
			       d.Location,
			       d.LocationX,
			       d.LocationY,
			       d.Malfunction,
			       d.Odometer,
			       d.Origin,
			       d.ParentId,
			       d.Sequence,
			       d.State,
			       d.Status,
			       d.UserHosRuleSet,
			       d.VerifyDateTime,
			       d.[Version]
			EXCEPT
			SELECT s.GeotabId,
			       s.Annotations,
			       s.CoDrivers,
			       s.DeferralMinutes,
			       s.DeferralStatus,
			       s.DeviceId,
			       s.DistanceSinceValidCoordinates,
			       s.DriverId,
			       s.EditDateTime,
			       s.EditRequestedByUserId,
			       s.EngineHours,
			       s.EventCheckSum,
			       s.EventCode,
			       s.EventRecordStatus,
			       s.EventType,
			       s.IsHidden,
			       s.IsIgnored,
			       s.IsTransitioning,
			       s.Location,
			       s.LocationX,
			       s.LocationY,
			       s.Malfunction,
			       s.Odometer,
			       s.Origin,
			       s.ParentId,
			       s.Sequence,
			       s.State,
			       s.Status,
			       s.UserHosRuleSet,
			       s.VerifyDateTime,
			       s.[Version]
		)
		THEN UPDATE SET
            d.GeotabId = s.GeotabId,
            d.Annotations = s.Annotations,
            d.CoDrivers = s.CoDrivers,
            d.[DateTime] = s.[DateTime],
			d.DeferralMinutes = s.DeferralMinutes,
			d.DeferralStatus = s.DeferralStatus,
			-- d.DeferralStatusId = s.DeferralStatusId,
            d.DeviceId = s.DeviceId,
			d.DistanceSinceValidCoordinates = s.DistanceSinceValidCoordinates,
            d.DriverId = s.DriverId,
            d.EditDateTime = s.EditDateTime,
            d.EditRequestedByUserId = s.EditRequestedByUserId,
            d.EngineHours = s.EngineHours,
            d.EventCheckSum = s.EventCheckSum,
            d.EventCode = s.EventCode,
            d.EventRecordStatus = s.EventRecordStatus,
            d.EventType = s.EventType,
            d.IsHidden = s.IsHidden,			
            d.IsIgnored = s.IsIgnored,
            d.IsTransitioning = s.IsTransitioning,
            d.Location = s.Location,
            d.LocationX = s.LocationX,
            d.LocationY = s.LocationY,
            d.Malfunction = s.Malfunction,
            d.Odometer = s.Odometer,
			d.Origin = s.Origin,
            d.ParentId = s.ParentId,
            d.Sequence = s.Sequence,
            d.State = s.State,
            d.Status = s.Status,
            d.UserHosRuleSet = s.UserHosRuleSet,
			d.VerifyDateTime = s.VerifyDateTime,
            d.[Version] = s.[Version],
            d.RecordLastChangedUtc = s.RecordLastChangedUtc
		WHEN NOT MATCHED BY TARGET THEN
			-- Inserts new records AND records whose DateTime changed (deleted above).
			INSERT (
                id,
				GeotabId,
				Annotations, 
				CoDrivers, 
                [DateTime],
				DeferralMinutes, 
				DeferralStatus,
				-- DeferralStatusId, 
				DeviceId,
				DistanceSinceValidCoordinates,
				DriverId, 
				EditDateTime, 
				EditRequestedByUserId, 
				EngineHours, 
				EventCheckSum,
				EventCode,
				EventRecordStatus,
				EventType,
				IsHidden,
				IsIgnored,
				IsTransitioning,
                Location, 
				LocationX, 
				LocationY, 
				Malfunction, 
				Odometer, 
				Origin,
                ParentId, 
				Sequence, 
				State,
				Status,
				UserHosRuleSet,
				VerifyDateTime,
				[Version],
				RecordLastChangedUtc
			)
			VALUES (
                s.id,
				s.GeotabId,
				s.Annotations, 
				s.CoDrivers, 
                s.[DateTime],
				s.DeferralMinutes, 
				s.DeferralStatus,
				-- s.DeferralStatusId,
				s.DeviceId,
				s.DistanceSinceValidCoordinates,
				s.DriverId, 
				s.EditDateTime, 
				s.EditRequestedByUserId, 
				s.EngineHours, 
				s.EventCheckSum,
				s.EventCode,
				s.EventRecordStatus,
				s.EventType,
				s.IsHidden,
				s.IsIgnored,
				s.IsTransitioning,
                s.Location, 
				s.LocationX, 
				s.LocationY, 
				s.Malfunction, 
				s.Odometer, 
				s.Origin,
                s.ParentId, 
				s.Sequence, 
				s.State,
				s.Status,
				s.UserHosRuleSet,
				s.VerifyDateTime,
				s.[Version],
				s.RecordLastChangedUtc
			);

		-- Clear staging table.
		TRUNCATE TABLE dbo.stg_DutyStatusLogs2;
	
		-- Drop temporary tables.
		DROP TABLE IF EXISTS #TMP_MovedRecordIds;
		DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
		
		-- Commit transaction if all steps successful.
        COMMIT TRANSACTION;
		
	END TRY
	BEGIN CATCH
		-- Rollback transaction if an error occurred.
        IF @@TRANCOUNT > 0
			ROLLBACK TRANSACTION;
			
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS #TMP_MovedRecordIds;
		DROP TABLE IF EXISTS #TMP_DeduplicatedStagingData;
		
        -- Rethrow the error.
        THROW;
	END CATCH
END;
GO

-- Commit only when everything is in place; otherwise roll back and stop here.
IF @@TRANCOUNT = 1
   AND COL_LENGTH(N'dbo.DutyStatusLogs2', N'RecordLastChangedUtc') IS NOT NULL
   AND COL_LENGTH(N'dbo.DutyStatusLogs2', N'RecordCreationTimeUtc') IS NULL
   AND COL_LENGTH(N'dbo.stg_DutyStatusLogs2', N'RecordLastChangedUtc') IS NOT NULL
   AND COL_LENGTH(N'dbo.stg_DutyStatusLogs2', N'RecordCreationTimeUtc') IS NULL
   AND EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.DutyStatusLogs2') AND name = N'IX_DutyStatusLogs2_RecordLastChangedUtc')
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.DutyStatusLogs2') AND name = N'IX_DutyStatusLogs2_RecordCreationTimeUtc')
   AND EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.stg_DutyStatusLogs2') AND name = N'IX_stg_DutyStatusLogs2_RecordLastChangedUtc')
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.stg_DutyStatusLogs2') AND name = N'IX_stg_DutyStatusLogs2_RecordCreationTimeUtc')
   AND CHARINDEX(N'd.RecordLastChangedUtc = s.RecordLastChangedUtc', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_DutyStatusLogs2]', N'P')), N'')) > 0
   AND CHARINDEX(N'WHEN MATCHED AND EXISTS (', ISNULL(OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[spMerge_stg_DutyStatusLogs2]', N'P')), N'')) > 0
BEGIN
    COMMIT TRANSACTION;
END
ELSE
BEGIN
    DECLARE @renameFailure NVARCHAR(400) = CASE
        WHEN @@TRANCOUNT <> 1 THEN N'the transaction was not open, because an error above ended it'
        WHEN COL_LENGTH(N'dbo.DutyStatusLogs2', N'RecordLastChangedUtc') IS NULL OR COL_LENGTH(N'dbo.DutyStatusLogs2', N'RecordCreationTimeUtc') IS NOT NULL THEN N'DutyStatusLogs2 does not have RecordLastChangedUtc in place of RecordCreationTimeUtc'
        WHEN COL_LENGTH(N'dbo.stg_DutyStatusLogs2', N'RecordLastChangedUtc') IS NULL OR COL_LENGTH(N'dbo.stg_DutyStatusLogs2', N'RecordCreationTimeUtc') IS NOT NULL THEN N'stg_DutyStatusLogs2 does not have RecordLastChangedUtc in place of RecordCreationTimeUtc'
        WHEN NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.DutyStatusLogs2') AND name = N'IX_DutyStatusLogs2_RecordLastChangedUtc') OR EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.DutyStatusLogs2') AND name = N'IX_DutyStatusLogs2_RecordCreationTimeUtc') THEN N'index IX_DutyStatusLogs2_RecordCreationTimeUtc was not renamed (is it missing or renamed?)'
        WHEN NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.stg_DutyStatusLogs2') AND name = N'IX_stg_DutyStatusLogs2_RecordLastChangedUtc') OR EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.stg_DutyStatusLogs2') AND name = N'IX_stg_DutyStatusLogs2_RecordCreationTimeUtc') THEN N'index IX_stg_DutyStatusLogs2_RecordCreationTimeUtc was not renamed (is it missing or renamed?)'
        ELSE N'spMerge_stg_DutyStatusLogs2 was not created with its 5.3.0.0 definition'
    END;
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    RAISERROR('ERROR: The DutyStatusLogs2 rename was not completed: %s. The DutyStatusLogs2 objects and the database version have not been changed. Fix the cause and run this script again.', 16, 1, @renameFailure);
    SET NOEXEC ON;
END
GO
SET XACT_ABORT OFF;
GO
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

/*** [END] Part 2 of 3: Database Upgrades Above ***/



/*** [START] Part 3 of 3: Database Version Update Below ***/
-- Insert a record into the MiddlewareVersionInfo2 table to reflect the current
-- database version.
INSERT INTO [dbo].[MiddlewareVersionInfo2] ([DatabaseVersion], [RecordCreationTimeUtc])
SELECT UpgradeDatabaseVersion, GETUTCDATE()
FROM #TMP_UpgradeDatabaseVersionTable;
DROP TABLE IF EXISTS #TMP_UpgradeDatabaseVersionTable;
/*** [END] Part 3 of 3: Database Version Update Above ***/

/*** [START] Restore execution state (no-op on a successful run) ***/
SET NOEXEC OFF;
GO
/*** [END] Restore execution state ***/
