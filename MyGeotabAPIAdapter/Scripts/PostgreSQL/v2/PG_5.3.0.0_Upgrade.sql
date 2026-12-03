-- ================================================================================
-- DATABASE TYPE: PostgreSQL
--
-- DESCRIPTION:
--   The purpose of this script is to upgrade the MyGeotab API Adapter database
--   from version 5.2.0.0 to version 5.3.0.0.
--
--   Changes:
--   1. The seven reference-table merge functions - spMerge_stg_Devices2,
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
--   4. spManagePartitions starts each table's partition loop at the table's newest
--      partition, as its description says and as the SQL Server procedure already
--      does, rather than at MinDateTimeUTC. Periods retired with the partition
--      retirement utility are no longer created again at the next start, a late
--      row for a retired period stays in the DEFAULT partition, and DEFAULT rows
--      dated in retired periods are no longer deleted and inserted again at every
--      start.
--      It also creates partitions in batches, so that one transaction no longer
--      takes a lock table entry for every partition and partition index it creates
--      (a database set up on the daily interval could need more than PostgreSQL's
--      default lock table holds): a third argument, MaxPartitionsToCreate (default
--      180), caps the partitions one call creates, in whole periods, and the
--      function now returns TRUE while more remain to be created, FALSE when none
--      do. The two-argument function that returned void is dropped.
--      It manages only the partitioned tables in public that look like the
--      adapter's and that the role calling it can manage (see "Which tables" in
--      its description), so another application's partitioned table no longer
--      makes every call fail. One of the adapter's own tables that the role can't
--      manage still stops the call, now with an error naming the tables.
--   5. spMerge_stg_Trips2 sets EntityStatus from DeletedDateTime: 0 (Deleted) when
--      the trip has been deleted in MyGeotab, otherwise 1 (Active). It copied the
--      staged value, which is always 1. Trips stored earlier are not changed.
--      It matches a staged trip on DeviceId + Start alone, as the SQL Server
--      procedure does; it matched on DeviceId + Start + EntityStatus.
--      Of two staged records of one trip with the same RecordLastChangedUtc, the
--      one staged later is kept; which one was kept was not defined, and a trip
--      deleted and added again in one batch could be stored as deleted.
--   6. New index IX_DiagnosticIds2_GeotabId on DiagnosticIds2 (GeotabId),
--      including GeotabGUIDString.
--   7. DutyStatusLogs2 and stg_DutyStatusLogs2: the column RecordCreationTimeUtc is
--      renamed RecordLastChangedUtc, as every other table the adapter updates through
--      a merge names it, and so are their indexes IX_DutyStatusLogs2_... and
--      IX_stg_DutyStatusLogs2_RecordCreationTimeUtc. The merge always wrote it on
--      update, so it held the time of a row's last change, not of its creation; the
--      values are kept. spMerge_stg_DutyStatusLogs2 is created again with the new name.
--   8. Two differences between the two install paths are removed. A database
--      first installed with PG_CumulativeSchemaCreation.sql of version 3.6.0.0 to
--      5.2.0.0 gets DBPartitionInfo2's primary key and its index on
--      RecordCreationTimeUtc, which the initial schema script always created. A database upgraded from 3.1.0.0 gets
--      IX_stg_Groups2_GeotabId_RecordLastChangedUtc, the index a new installation
--      has and the Groups2 merge's de-duplication reads, in place of
--      IX_stg_Groups2_RecordLastChangedUtc.
--   9. The merges of the nine partitioned tables that change a record's partition
--      key (ChargeEvents2, DriverChanges2, DutyStatusLogs2, DVIRLogs2, DVIRDefects2,
--      DVIRDefectRemarks2, ExceptionEvents2, FuelAndEnergyUsed2, ShipmentLogs2)
--      found such a record by its id alone, which no index covers, so every batch
--      read every partition of the table, and deleted its old version the same way.
--      Each table gets a keys table, keys_<table>, holding the id and partition key
--      of every row, filled here from the existing rows and kept current by triggers
--      on the table; an UPDATE that changes a partition key is refused. The nine
--      merges find a moved record with one lookup there and delete its old version
--      by its full primary key (spMerge_stg_DVIRLogs2, spMerge_stg_DVIRDefects2 and
--      spMerge_stg_DutyStatusLogs2 above, spMerge_stg_ExceptionEvents2 in change 10,
--      the other five in change 9). Filling the
--      keys tables reads each of the nine tables once and locks all their partitions
--      until the script commits: Part 1 refuses to start on PostgreSQL before 13,
--      which can't put the keys' row-level triggers on a partitioned table, when the
--      session isn't READ COMMITTED (the fill must see every row committed before
--      each table's lock), or when the server's lock table is too small, and the
--      script refuses a table that holds an id more than once, which an earlier
--      version could leave behind. The
--      triggers that write the keys tables run with their owner's rights, so any role
--      allowed to write the nine tables keeps their keys.
--  10. Exception events whose rule is not in Rules2 when they are merged keep a null
--      RuleId no longer: ExceptionEvents2 keeps each event's rule GeotabId in the new
--      column RuleGeotabId, spMerge_stg_ExceptionEvents2 records such rules in the new
--      table ExceptionEvents2PendingRules, and the new function
--      spResolveExceptionEvents2RuleIds, which the adapter runs after each merge, fills
--      in their RuleId once the rule reaches Rules2. New partial index
--      IX_ExceptionEvents2_RuleGeotabId_Filtered. Rows stored earlier keep a null
--      RuleGeotabId, so a null RuleId among them is not filled in.
--  11. spStatusData2WithLagLeadLongLatBatch and spFaultData2WithLagLeadLongLatBatch,
--      which the location services run on every pass, find each device's first and last
--      log record by two lookups. They aggregated every log record since the oldest
--      unprocessed record on every pass, which took most of a pass's time on a large
--      fleet. The records they return are unchanged.
--  12. The UnknownDriverId sentinel row (Users2 id -3) has FirstName 'Unknown', as on
--      SQL Server; it had 'No'.
--  13. vwStatsForLevel2DBMaintenance, which Level 2 database maintenance reads while
--      the other services are paused, called pgstattuple on every index in public,
--      which reads each index in full. It now estimates each index's bloat ratio from
--      the catalog first, as an upper bound, and calls pgstattuple only for an index
--      whose estimate exceeds 0.25 or can't be made. Its new last column,
--      IndexBloatRatioMeasured, says which ratios were measured; the adapter rebuilds
--      only those. It also lists only valid B-tree indexes, the only kind the adapter
--      creates: pgstattuple raises an error for a BRIN, GIN or SP-GiST index, for an
--      invalid index (one a failed concurrent build leaves behind), and on minor
--      releases before November 2025 can for a hash or GiST index, so one such index in
--      public, which a customer may add, failed every read of the view, and so every
--      Level 2 run. Level 2 maintenance leaves every other index alone.
--  14. Database maintenance leaves alone the tables whose names begin with stg_ (the
--      staging tables): vwStatsForLevel1DBMaintenance and vwStatsForLevel2DBMaintenance
--      leave them out, so Level 1 no longer analyzes or vacuums them and Level 2 no
--      longer rebuilds their indexes. Each merge function empties its staging table
--      with TRUNCATE TABLE, so statistics on one, or a rebuilt index, have no lasting
--      value; an ANALYZE or VACUUM on one delayed the merge's TRUNCATE, which waited
--      for it, and the group and rule processors, which didn't pause for Level 2 before
--      this version, could be merging into one while it was rebuilt. vwStatsForLevel2DBMaintenance is the
--      view of change 13, so it carries both changes.
--  15. spMerge_stg_Diagnostics2 (the definition of change 1), after a clear of the
--      adapter database: the first merge took 47 to 87 seconds, or 10 to 22 minutes,
--      for 66,000 diagnostics instead of about 10 seconds, while the StatusData and
--      FaultData processors waited for it. The clear script empties Diagnostics2 and
--      DiagnosticIds2 with DELETE, and once they are analyzed their statistics say they
--      are empty, with or without the pages the DELETE left. Two statements were then
--      planned as nested loops over every row:
--      - its insert into DiagnosticIds2 skipped existing rows with a NOT EXISTS on
--        DiagnosticIds2 itself, which scanned the table again for every row it
--        inserted. It now skips them through the table's unique constraint (ON
--        CONFLICT DO NOTHING); a skipped row uses up an id from the sequence.
--      - its self-heal reads both tables in full. The function now analyzes both
--        tables first when it has inserted as many rows into either as their
--        statistics say it holds; an ANALYZE that fails is reported as a warning
--        and the merge goes on.
--      The insert's NOT EXISTS dates from 3.1.0.0, the self-heal from 4.1.0.0.
--
-- NOTES:
--   1: This script cannot be run against any database version other than that
--		specified above.
--   2: Be sure to connect to the "geotabadapterdb" before executing.
-- ================================================================================


/*** [START] Transaction wrapper ***/
-- The whole upgrade runs in one transaction so that the version guard below actually
-- enforces. PostgreSQL DDL is transactional, so a RAISE EXCEPTION aborts every change
-- made by this script; psql without ON_ERROR_STOP=1 reports the error and carries on,
-- but every later statement then fails and COMMIT rolls back. A client that rolls back
-- only the failing statement (psql with ON_ERROR_ROLLBACK) carries on for real: the
-- guard at the start of Part 1 then makes COMMIT fail if a refusal or a post-check
-- failed (see its comment for what it doesn't cover).
BEGIN;
/*** [END] Transaction wrapper ***/

/*** [START] Part 1 of 3: Database Version Validation Below ***/ 
-- Store upgrade database version in a temporary table.
DROP TABLE IF EXISTS "TMP_UpgradeDatabaseVersionTable";
CREATE TEMPORARY TABLE "TMP_UpgradeDatabaseVersionTable" ("UpgradeDatabaseVersion" character varying(50));
INSERT INTO "TMP_UpgradeDatabaseVersionTable" VALUES ('5.3.0.0');

-- Guard against a step whose error the client skips. psql run with ON_ERROR_ROLLBACK=on
-- and without ON_ERROR_STOP=1 (or any client that rolls back only the failing statement)
-- carries on after an error, so a refusal below, or a post-check in Part 2, would not
-- stop the upgrade. Each of them therefore records here that it passed, and Part 3
-- writes the new version only when all nine did. (The nine duplicate-id refusals of
-- change 9 are covered by its post-check, which requires each keys table's primary key.)
-- Until Part 3 clears it, the row in "TMP_UpgradeGuard" fires a deferred trigger at
-- COMMIT that raises, so COMMIT fails and rolls back every change. The trigger is set to
-- fire always, even under session_replication_role = replica. A statement that no check
-- covers is not guarded; the post-checks cover the changes that matter most.
-- Leave the guard in place until COMMIT: dropping or replacing its trigger or its function
-- would cancel the check.
DROP TABLE IF EXISTS "TMP_UpgradeGuard";
DROP TABLE IF EXISTS "TMP_UpgradeChecksPassed";
CREATE TEMPORARY TABLE "TMP_UpgradeChecksPassed" ("Check" text PRIMARY KEY);
CREATE TEMPORARY TABLE "TMP_UpgradeGuard" ("Id" integer);
CREATE OR REPLACE FUNCTION pg_temp."fnUpgradeGuard_Incomplete"() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_temp."TMP_UpgradeGuard") THEN
        RAISE EXCEPTION 'ERROR: This upgrade was not completed: a step failed, but the client carried on (for example psql with ON_ERROR_ROLLBACK and without ON_ERROR_STOP=1, or any client that rolls back only the failing statement). Nothing has been committed. See the first error above, fix its cause, then run this script again with psql -v ON_ERROR_STOP=1.';
    END IF;
    RETURN NULL;
END $$;
CREATE CONSTRAINT TRIGGER "TR_UpgradeGuard_Incomplete" AFTER INSERT ON "TMP_UpgradeGuard"
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION pg_temp."fnUpgradeGuard_Incomplete"();
ALTER TABLE "TMP_UpgradeGuard" ENABLE ALWAYS TRIGGER "TR_UpgradeGuard_Incomplete";
INSERT INTO "TMP_UpgradeGuard" VALUES (1);

DO $$	 
DECLARE 
    required_starting_database_version TEXT DEFAULT '5.2.0.0';
    actual_starting_database_version TEXT;

BEGIN
	SELECT "DatabaseVersion" 
	INTO actual_starting_database_version
	FROM public."MiddlewareVersionInfo2"
	ORDER BY "RecordCreationTimeUtc" DESC
	LIMIT 1;
	
	IF actual_starting_database_version IS DISTINCT FROM required_starting_database_version THEN
		RAISE EXCEPTION 'ERROR: This script can only be run against the expected database version. [Expected: %, Actual: %]', 
			required_starting_database_version, actual_starting_database_version;
	END IF;
	INSERT INTO "TMP_UpgradeChecksPassed" VALUES ('database version');
END $$;
-- [START] Lock check for the keys tables
-- The keys tables' row-level triggers on partitioned tables (change 9) need
-- PostgreSQL 13 or later.
DO $$
BEGIN
    IF current_setting('server_version_num')::integer < 130000 THEN
        RAISE EXCEPTION 'ERROR: This upgrade needs PostgreSQL 13 or later; this server runs %. Nothing has been changed.',
            current_setting('server_version');
    END IF;
    INSERT INTO "TMP_UpgradeChecksPassed" VALUES ('PostgreSQL version');
END $$;

-- Filling the keys tables (change 9) must see every row committed before each
-- table is locked, which a REPEATABLE READ or SERIALIZABLE snapshot, taken when the
-- transaction began, would not. PostgreSQL runs READ UNCOMMITTED as READ COMMITTED.
DO $$
BEGIN
    IF current_setting('transaction_isolation') NOT IN ('read committed', 'read uncommitted') THEN
        RAISE EXCEPTION 'ERROR: This upgrade must run at the READ COMMITTED isolation level; this session uses %. Set default_transaction_isolation to ''read committed'' for the session, then run this script again. Nothing has been changed.',
            current_setting('transaction_isolation');
    END IF;
    INSERT INTO "TMP_UpgradeChecksPassed" VALUES ('isolation level');
END $$;

-- Check that the lock table can hold the locks this upgrade takes (change 9). Filling
-- the keys tables reads every partition of nine tables, and the transaction holds a
-- lock on each partition and on each of its indexes until it commits. The lock table
-- is shared by every session on the server and holds max_locks_per_transaction x
-- (max_connections + autovacuum_max_workers + 1 + max_worker_processes +
-- max_wal_senders + max_prepared_transactions) entries; refuse before any change
-- when this upgrade alone would need more than four fifths of it. Change 10 also
-- builds an index on each ExceptionEvents2 partition.
DO $$
DECLARE
    "Needed" bigint;
    "Slots" bigint := current_setting('max_connections')::bigint + current_setting('autovacuum_max_workers')::bigint + 1
        + current_setting('max_worker_processes')::bigint + current_setting('max_wal_senders')::bigint
        + current_setting('max_prepared_transactions')::bigint;
    "Capacity" bigint;
BEGIN
    "Capacity" := current_setting('max_locks_per_transaction')::bigint * "Slots";
    WITH RECURSIVE "Tables" AS (
        SELECT c.oid FROM pg_catalog.pg_class c
        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
        WHERE c.relname IN ('ChargeEvents2', 'DriverChanges2', 'DutyStatusLogs2', 'DVIRLogs2', 'DVIRDefects2', 'DVIRDefectRemarks2', 'ExceptionEvents2', 'FuelAndEnergyUsed2', 'ShipmentLogs2')
        UNION ALL
        SELECT i.inhrelid FROM pg_catalog.pg_inherits i JOIN "Tables" t ON i.inhparent = t.oid
    ),
    "ExceptionEvents2Tables" AS (
        SELECT c.oid FROM pg_catalog.pg_class c
        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
        WHERE c.relname = 'ExceptionEvents2'
        UNION ALL
        SELECT i.inhrelid FROM pg_catalog.pg_inherits i JOIN "ExceptionEvents2Tables" t ON i.inhparent = t.oid
    )
    SELECT (SELECT count(*) FROM "Tables")
         + (SELECT count(*) FROM pg_catalog.pg_index x JOIN "Tables" t ON x.indrelid = t.oid)
         + (SELECT count(*) FROM "ExceptionEvents2Tables") -- change 10's index on each
         + 500 -- the rest of this upgrade
    INTO "Needed";

    IF "Needed" > "Capacity" * 4 / 5 THEN
        RAISE EXCEPTION 'ERROR: This upgrade needs about % lock table entries (one per partition and partition index of the nine tables whose keys it records, one per new ExceptionEvents2 index, plus 500), more than four fifths of this server''s % (max_locks_per_transaction % x % slots for connections, workers and prepared transactions). Raise max_locks_per_transaction to at least % (a server restart), then run this script again. Nothing has been changed.',
            "Needed", "Capacity", current_setting('max_locks_per_transaction'), "Slots",
            ceil("Needed" * 5.0 / 4 / "Slots")::bigint;
    END IF;
    INSERT INTO "TMP_UpgradeChecksPassed" VALUES ('lock table');
END $$;
-- [END] Lock check for the keys tables

/*** [END] Part 1 of 3: Database Version Validation Above ***/ 



/*** [START] Part 2 of 3: Database Upgrades Below ***/
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Devices2 function (change 1). This definition is kept identical to
-- the last one in PG_CumulativeSchemaCreation.sql, which is what a new installation
-- executes.
CREATE OR REPLACE FUNCTION public."spMerge_stg_Devices2"(
    "SetEntityStatusDeletedForMissingDevices" boolean DEFAULT false)
    RETURNS void
    LANGUAGE 'plpgsql'
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
BEGIN
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_Devices2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");

    INSERT INTO public."Devices2" AS d (
        "id", "GeotabId", "ActiveFrom", "ActiveTo", "Comment", "CustomProperties", "DeviceType", "Groups",
        "LicensePlate", "LicenseState", "Name", "ProductId", "SerialNumber", "VIN",
        "EntityStatus", "TmpTrailerGeotabId", "TmpTrailerId", "RecordLastChangedUtc"
    )
    SELECT s."id", s."GeotabId", s."ActiveFrom", s."ActiveTo", s."Comment", s."CustomProperties", s."DeviceType", s."Groups",
           s."LicensePlate", s."LicenseState", s."Name", s."ProductId", s."SerialNumber", s."VIN",
           s."EntityStatus", s."TmpTrailerGeotabId", s."TmpTrailerId", s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("id")
    DO UPDATE SET
        "GeotabId" = EXCLUDED."GeotabId",
        "ActiveFrom" = EXCLUDED."ActiveFrom",
        "ActiveTo" = EXCLUDED."ActiveTo",
        "Comment" = EXCLUDED."Comment",
        "CustomProperties" = EXCLUDED."CustomProperties",
        "DeviceType" = EXCLUDED."DeviceType",
        "Groups" = EXCLUDED."Groups",
        "LicensePlate" = EXCLUDED."LicensePlate",
        "LicenseState" = EXCLUDED."LicenseState",
        "Name" = EXCLUDED."Name",
        "ProductId" = EXCLUDED."ProductId",
        "SerialNumber" = EXCLUDED."SerialNumber",
        "VIN" = EXCLUDED."VIN",
        "EntityStatus" = EXCLUDED."EntityStatus",
        "TmpTrailerGeotabId" = EXCLUDED."TmpTrailerGeotabId",
        "TmpTrailerId" = EXCLUDED."TmpTrailerId",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
        OR d."ActiveFrom" IS DISTINCT FROM EXCLUDED."ActiveFrom"
        OR d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo"
        OR d."Comment" IS DISTINCT FROM EXCLUDED."Comment"
        OR d."CustomProperties" IS DISTINCT FROM EXCLUDED."CustomProperties"
        OR d."DeviceType" IS DISTINCT FROM EXCLUDED."DeviceType"
        OR d."Groups" IS DISTINCT FROM EXCLUDED."Groups"
        OR d."LicensePlate" IS DISTINCT FROM EXCLUDED."LicensePlate"
        OR d."LicenseState" IS DISTINCT FROM EXCLUDED."LicenseState"
        OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
        OR d."ProductId" IS DISTINCT FROM EXCLUDED."ProductId"
        OR d."SerialNumber" IS DISTINCT FROM EXCLUDED."SerialNumber"
        OR d."VIN" IS DISTINCT FROM EXCLUDED."VIN"
        OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus"
        OR d."TmpTrailerGeotabId" IS DISTINCT FROM EXCLUDED."TmpTrailerGeotabId"
        OR d."TmpTrailerId" IS DISTINCT FROM EXCLUDED."TmpTrailerId";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- If "SetEntityStatusDeletedForMissingDevices" is true, set the EntityStatus to 0 (Deleted) for any records
    -- in the Devices2 table for which there is no corresponding record with the same id in the stg_Devices2
    -- table:
    -- - only if stg_Devices2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected;
    -- - never the sentinel record (id -1), which no feed returns.
    IF "SetEntityStatusDeletedForMissingDevices" AND EXISTS (SELECT 1 FROM public."stg_Devices2") THEN
        UPDATE public."Devices2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Devices2" s WHERE s."id" = d."id"
        )
        AND d."EntityStatus" <> 0
        AND d."id" <> -1;
    END IF;

    TRUNCATE TABLE public."stg_Devices2";
    DROP TABLE "TMP_DeduplicatedStaging";
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_Devices2"(boolean) OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_Devices2"(boolean) TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_Devices2"(boolean) FROM PUBLIC;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Users2 function (change 1). This definition is kept identical to
-- the last one in PG_CumulativeSchemaCreation.sql, which is what a new installation
-- executes.
CREATE OR REPLACE FUNCTION public."spMerge_stg_Users2"("SetEntityStatusDeletedForMissingUsers" boolean DEFAULT false) RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description:
--		Upserts records from the stg_Users2 staging table to the Users2 table and then
--		truncates the staging table. If the SetEntityStatusDeletedForMissingUsers
--		parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for
--		any records in the Users2 table for which there are no corresponding records with
--		the same ids in the stg_Users2 table.
--
-- Notes:
--		- No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per id.
    -- Uses DISTINCT ON to keep only the latest record per id.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_Users2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");

    -- Perform upsert.
    INSERT INTO public."Users2" AS d (
        "id",
        "GeotabId",
        "ActiveFrom",
        "ActiveTo",
		"CompanyGroups",
        "Designation",
        "EmployeeNo",
        "FirstName",
        "HosRuleSet",
        "IsDriver",
        "LastAccessDate",
        "LastName",
        "Name",
        "EntityStatus",
        "RecordLastChangedUtc"
    )
    SELECT
        s."id",
        s."GeotabId",
        s."ActiveFrom",
        s."ActiveTo",
		s."CompanyGroups",
        s."Designation",
        s."EmployeeNo",
        s."FirstName",
        s."HosRuleSet",
        s."IsDriver",
        s."LastAccessDate",
        s."LastName",
        s."Name",
        s."EntityStatus",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("id")
    DO UPDATE SET
		-- "id" is unique key and logical key for matching.
		-- "id" excluded since it is subject of ON CONFLICT.
        "GeotabId" = EXCLUDED."GeotabId",
        "ActiveFrom" = EXCLUDED."ActiveFrom",
        "ActiveTo" = EXCLUDED."ActiveTo",
		"CompanyGroups" = EXCLUDED."CompanyGroups",
        "Designation" = EXCLUDED."Designation",
        "EmployeeNo" = EXCLUDED."EmployeeNo",
        "FirstName" = EXCLUDED."FirstName",
        "HosRuleSet" = EXCLUDED."HosRuleSet",
        "IsDriver" = EXCLUDED."IsDriver",
        "LastAccessDate" = EXCLUDED."LastAccessDate",
        "LastName" = EXCLUDED."LastName",
        "Name" = EXCLUDED."Name",
        "EntityStatus" = EXCLUDED."EntityStatus",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
        OR d."ActiveFrom" IS DISTINCT FROM EXCLUDED."ActiveFrom"
        OR d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo"
		OR d."CompanyGroups" IS DISTINCT FROM EXCLUDED."CompanyGroups"
        OR d."Designation" IS DISTINCT FROM EXCLUDED."Designation"
        OR d."EmployeeNo" IS DISTINCT FROM EXCLUDED."EmployeeNo"
        OR d."FirstName" IS DISTINCT FROM EXCLUDED."FirstName"
        OR d."HosRuleSet" IS DISTINCT FROM EXCLUDED."HosRuleSet"
        OR d."IsDriver" IS DISTINCT FROM EXCLUDED."IsDriver"
        OR d."LastAccessDate" IS DISTINCT FROM EXCLUDED."LastAccessDate"
        OR d."LastName" IS DISTINCT FROM EXCLUDED."LastName"
        OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
        OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus";
		-- RecordLastChangedUtc not evaluated as it should never match.

    -- If "SetEntityStatusDeletedForMissingUsers" is true, set the EntityStatus to 0 (Deleted) for any records
    -- in the Users2 table for which there is no corresponding record with the same id in the stg_Users2 table:
    -- - only if stg_Users2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected;
    -- - never the sentinel records (ids -1, -2 and -3), which no feed returns.
    IF "SetEntityStatusDeletedForMissingUsers" AND EXISTS (SELECT 1 FROM public."stg_Users2") THEN
        UPDATE public."Users2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Users2" s
            WHERE s."id" = d."id"
        )
        AND d."EntityStatus" <> 0
        AND d."id" NOT IN (-1, -2, -3);
    END IF;

    -- Clear staging table.
    TRUNCATE TABLE public."stg_Users2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";

END;
$$;

ALTER FUNCTION public."spMerge_stg_Users2"(boolean) OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_Users2"(boolean) TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_Users2"(boolean) FROM PUBLIC;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Zones2 function (change 1). This definition is kept identical to
-- the last one in PG_CumulativeSchemaCreation.sql, which is what a new installation
-- executes.
CREATE OR REPLACE FUNCTION public."spMerge_stg_Zones2"("SetEntityStatusDeletedForMissingZones" boolean DEFAULT false) RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description: 
--		Upserts records from the stg_Zones2 staging table to the Zones2 table and then
--		truncates the staging table. If the SetEntityStatusDeletedForMissingZones 
--		parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for 
--		any records in the Zones2 table for which there are no corresponding records with 
--		the same ids in the stg_Zones2 table.
--
-- Notes:
--		- No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per id.
    -- Uses DISTINCT ON to keep only the latest record per id.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_Zones2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");

    -- Perform upsert.
    INSERT INTO public."Zones2" AS d (
        "id", 
        "GeotabId", 
        "ActiveFrom", 
        "ActiveTo", 
        "CentroidLatitude",
        "CentroidLongitude",		
        "Comment",
        "Displayed",
        "ExternalReference",
		"Groups",
        "MustIdentifyStops",
        "Name", 
        "Points",
        "ZoneTypeIds",
        "Version",
        "EntityStatus", 
        "RecordLastChangedUtc"
    )
    SELECT 
        s."id", 
        s."GeotabId", 
        s."ActiveFrom", 
        s."ActiveTo", 
        s."CentroidLatitude", 
        s."CentroidLongitude", 
        s."Comment", 
        s."Displayed", 
        s."ExternalReference", 
		s."Groups", 
        s."MustIdentifyStops", 
        s."Name", 
        s."Points", 
        s."ZoneTypeIds", 
        s."Version", 
        s."EntityStatus", 
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("id") 
    DO UPDATE SET
		-- "id" is unique key and logical key for matching.
		-- "id" excluded since it is subject of ON CONFLICT.	
        "GeotabId" = EXCLUDED."GeotabId",
        "ActiveFrom" = EXCLUDED."ActiveFrom",
        "ActiveTo" = EXCLUDED."ActiveTo",
        "CentroidLatitude" = EXCLUDED."CentroidLatitude",
        "CentroidLongitude" = EXCLUDED."CentroidLongitude",
        "Comment" = EXCLUDED."Comment",
        "Displayed" = EXCLUDED."Displayed",
        "ExternalReference" = EXCLUDED."ExternalReference",
		"Groups" = EXCLUDED."Groups",
        "MustIdentifyStops" = EXCLUDED."MustIdentifyStops",
        "Name" = EXCLUDED."Name",
        "Points" = EXCLUDED."Points",
        "ZoneTypeIds" = EXCLUDED."ZoneTypeIds",
        "Version" = EXCLUDED."Version",
        "EntityStatus" = EXCLUDED."EntityStatus",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
	WHERE 
	    d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
	    OR d."ActiveFrom" IS DISTINCT FROM EXCLUDED."ActiveFrom"
	    OR d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo"
	    OR d."CentroidLatitude" IS DISTINCT FROM EXCLUDED."CentroidLatitude"
	    OR d."CentroidLongitude" IS DISTINCT FROM EXCLUDED."CentroidLongitude"
	    OR d."Comment" IS DISTINCT FROM EXCLUDED."Comment"
	    OR d."Displayed" IS DISTINCT FROM EXCLUDED."Displayed"
	    OR d."ExternalReference" IS DISTINCT FROM EXCLUDED."ExternalReference"
		OR d."Groups" IS DISTINCT FROM EXCLUDED."Groups"
	    OR d."MustIdentifyStops" IS DISTINCT FROM EXCLUDED."MustIdentifyStops"
	    OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
	    OR d."Points" IS DISTINCT FROM EXCLUDED."Points"
	    OR d."ZoneTypeIds" IS DISTINCT FROM EXCLUDED."ZoneTypeIds"
	    OR d."Version" IS DISTINCT FROM EXCLUDED."Version"
	    OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus";
	    -- RecordLastChangedUtc not evaluated as it should never match.

    -- If "SetEntityStatusDeletedForMissingZones" is true, set the EntityStatus to 0 (Deleted) for any records
    -- in the Zones2 table for which there is no corresponding record with the same id in the stg_Zones2 table:
    -- - only if stg_Zones2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected;
    -- - never the sentinel record (id -1), which no feed returns.
    IF "SetEntityStatusDeletedForMissingZones" AND EXISTS (SELECT 1 FROM public."stg_Zones2") THEN
        UPDATE public."Zones2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Zones2" s
            WHERE s."id" = d."id"
        )
        AND d."EntityStatus" <> 0
        AND d."id" <> -1;
    END IF;

    -- Clear staging table.
    TRUNCATE TABLE public."stg_Zones2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";

END;
$$;

ALTER FUNCTION public."spMerge_stg_Zones2"(boolean) OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_Zones2"(boolean) TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_Zones2"(boolean) FROM PUBLIC;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_ZoneTypes2 function (change 1). This definition is kept identical to
-- the last one in PG_CumulativeSchemaCreation.sql, which is what a new installation
-- executes.
CREATE OR REPLACE FUNCTION public."spMerge_stg_ZoneTypes2"("SetEntityStatusDeletedForMissingZoneTypes" boolean DEFAULT false) RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description: 
--   Upserts records from the stg_ZoneTypes2 staging table to the ZoneTypes2 table and then
--   truncates the staging table. If the SetEntityStatusDeletedForMissingZoneTypes 
--   parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for 
--   any records in the ZoneTypes2 table for which there are no corresponding records 
--   with the same GeotabId in the stg_ZoneTypes2 table.
--
-- Notes:
--   - No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per GeotabId.
    -- Uses DISTINCT ON to keep only the latest record per GeotabId.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("GeotabId") *
    FROM public."stg_ZoneTypes2"
    ORDER BY "GeotabId", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("GeotabId");

    -- Perform upsert.
    INSERT INTO public."ZoneTypes2" AS d (
        "GeotabId", 
        "Comment", 
        "Name", 
        "EntityStatus", 
        "RecordLastChangedUtc"
    )
    SELECT 
        s."GeotabId", 
        s."Comment", 
        s."Name", 
        s."EntityStatus", 
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("GeotabId") 
    DO UPDATE SET
		-- "id" is unique key, but "GeotabId" is the logical key for matching.
		-- "id" excluded because it is database-generated on insert.
		-- "GeotabId" excluded since it is subject of ON CONFLICT.			
        "Comment" = EXCLUDED."Comment",
        "Name" = EXCLUDED."Name",
        "EntityStatus" = EXCLUDED."EntityStatus",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE 
        d."Comment" IS DISTINCT FROM EXCLUDED."Comment"
        OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
        OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- If "SetEntityStatusDeletedForMissingZoneTypes" is true, set the EntityStatus to 0 (Deleted) for any
    -- records in the ZoneTypes2 table for which there is no corresponding record with the same GeotabId in the
    -- stg_ZoneTypes2 table:
    -- - only if stg_ZoneTypes2 holds rows: a merge repeated after one that already ran (a commit retried
    --   because its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected.
    IF "SetEntityStatusDeletedForMissingZoneTypes" AND EXISTS (SELECT 1 FROM public."stg_ZoneTypes2") THEN
        UPDATE public."ZoneTypes2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_ZoneTypes2" s
            WHERE s."GeotabId" = d."GeotabId"
        )
        AND d."EntityStatus" <> 0;
    END IF;

    -- Clear staging table.
    TRUNCATE TABLE public."stg_ZoneTypes2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";

END;
$$;

ALTER FUNCTION public."spMerge_stg_ZoneTypes2"(boolean) OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_ZoneTypes2"(boolean) TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_ZoneTypes2"(boolean) FROM PUBLIC;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Groups2 function (change 1). This definition is kept identical to
-- the last one in PG_CumulativeSchemaCreation.sql, which is what a new installation
-- executes.
CREATE OR REPLACE FUNCTION public."spMerge_stg_Groups2"("SetEntityStatusDeletedForMissingGroups" boolean DEFAULT false) RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description: 
--   Upserts records from the stg_Groups2 staging table to the Groups2 table and then
--   truncates the staging table. If the SetEntityStatusDeletedForMissingGroups 
--   parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for 
--   any records in the Groups2 table for which there are no corresponding records 
--   with the same GeotabId in the stg_Groups2 table.
--
-- Notes:
--   - No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per GeotabId.
    -- Uses DISTINCT ON to keep only the latest record per GeotabId.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("GeotabId") *
    FROM public."stg_Groups2"
    ORDER BY "GeotabId", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("GeotabId");

    -- Perform upsert.
    INSERT INTO public."Groups2" AS d (
        "GeotabId", 
		"Children", 
		"Color", 
        "Comments", 
        "Name", 
		"Reference", 
        "EntityStatus", 
        "RecordLastChangedUtc"
    )
    SELECT 
        s."GeotabId", 
		s."Children",
		s."Color",
        s."Comments", 
        s."Name", 
		s."Reference", 
        s."EntityStatus", 
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("GeotabId") 
    DO UPDATE SET
		-- "id" is unique key, but "GeotabId" is the logical key for matching.
		-- "id" excluded because it is database-generated on insert.
		-- "GeotabId" excluded since it is subject of ON CONFLICT.
		"Children" = EXCLUDED."Children",
        "Color" = EXCLUDED."Color",
		"Comments" = EXCLUDED."Comments",
        "Name" = EXCLUDED."Name",
		"Reference" = EXCLUDED."Reference",
        "EntityStatus" = EXCLUDED."EntityStatus",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE 
		d."Children" IS DISTINCT FROM EXCLUDED."Children"
		OR d."Color" IS DISTINCT FROM EXCLUDED."Color"
        OR d."Comments" IS DISTINCT FROM EXCLUDED."Comments"
        OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
		OR d."Reference" IS DISTINCT FROM EXCLUDED."Reference"
        OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- If "SetEntityStatusDeletedForMissingGroups" is true, set the EntityStatus to 0 (Deleted) for any records
    -- in the Groups2 table for which there is no corresponding record with the same GeotabId in the stg_Groups2
    -- table:
    -- - only if stg_Groups2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected.
    IF "SetEntityStatusDeletedForMissingGroups" AND EXISTS (SELECT 1 FROM public."stg_Groups2") THEN
        UPDATE public."Groups2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Groups2" s
            WHERE s."GeotabId" = d."GeotabId"
        )
        AND d."EntityStatus" <> 0;
    END IF;

    -- Clear staging table.
    TRUNCATE TABLE public."stg_Groups2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";

END;
$$;

ALTER FUNCTION public."spMerge_stg_Groups2"(boolean) OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_Groups2"(boolean) TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_Groups2"(boolean) FROM PUBLIC;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Rules2 function (change 1). This definition is kept identical to
-- the last one in PG_CumulativeSchemaCreation.sql, which is what a new installation
-- executes.
CREATE OR REPLACE FUNCTION public."spMerge_stg_Rules2"("SetEntityStatusDeletedForMissingRules" boolean DEFAULT false) RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description: 
--   Upserts records from the stg_Rules2 staging table to the Rules2 table and then
--   truncates the staging table. If the SetEntityStatusDeletedForMissingRules 
--   parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for 
--   any records in the Rules2 table for which there are no corresponding records 
--   with the same GeotabId in the stg_Rules2 table.
--
-- Notes:
--   - No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per GeotabId (id is 
	-- auto-generated on insert). Note that RecordLastChangedUtc is set in the order in which 
	-- results are retrieved via GetFeed.
	-- Uses DISTINCT ON to keep only the latest record per GeotabId.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
	SELECT DISTINCT ON ("GeotabId") *
	FROM public."stg_Rules2"
	ORDER BY "GeotabId", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("GeotabId");

    -- Perform upsert.
    INSERT INTO public."Rules2" AS d (
        "GeotabId",
        "ActiveFrom",
        "ActiveTo",
        "BaseType",
        "Comment",
		"Condition",
        "Groups",
        "Name",
        "Version",        
        "EntityStatus",
        "RecordLastChangedUtc"
    )
    SELECT 
        s."GeotabId",
        s."ActiveFrom",
        s."ActiveTo",
        s."BaseType",
        s."Comment",
		s."Condition",
        s."Groups",
        s."Name",
        s."Version",   
        s."EntityStatus",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("GeotabId") 
    DO UPDATE SET
		-- "id" is unique key, but "GeotabId" is the logical key for matching.
		-- "id" excluded because it is database-generated on insert.
		-- "GeotabId" excluded since it is subject of ON CONFLICT.		
        "ActiveFrom" = EXCLUDED."ActiveFrom",
        "ActiveTo" = EXCLUDED."ActiveTo",
        "BaseType" = EXCLUDED."BaseType",
        "Comment" = EXCLUDED."Comment",
		"Condition" = EXCLUDED."Condition",
        "Groups" = EXCLUDED."Groups",
        "Name" = EXCLUDED."Name",
        "Version" = EXCLUDED."Version",
        "EntityStatus" = EXCLUDED."EntityStatus",        
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."ActiveFrom" IS DISTINCT FROM EXCLUDED."ActiveFrom"
        OR d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo"
        OR d."BaseType" IS DISTINCT FROM EXCLUDED."BaseType"
        OR d."Comment" IS DISTINCT FROM EXCLUDED."Comment"
		OR d."Condition" IS DISTINCT FROM EXCLUDED."Condition"
        OR d."Groups" IS DISTINCT FROM EXCLUDED."Groups"
        OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
        OR d."Version" IS DISTINCT FROM EXCLUDED."Version"
        OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus";        
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- If "SetEntityStatusDeletedForMissingRules" is true, set the EntityStatus to 0 (Deleted) for any records
    -- in the Rules2 table for which there is no corresponding record with the same GeotabId in the stg_Rules2
    -- table:
    -- - only if stg_Rules2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected;
    -- - never the sentinel record (id -1), which no feed returns.
    IF "SetEntityStatusDeletedForMissingRules" AND EXISTS (SELECT 1 FROM public."stg_Rules2") THEN
        UPDATE public."Rules2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Rules2" s
            WHERE s."GeotabId" = d."GeotabId"
        )
        AND d."EntityStatus" <> 0
        AND d."id" <> -1;
    END IF;
	
    -- Clear staging table.
    TRUNCATE TABLE public."stg_Rules2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";
END;
$$;

ALTER FUNCTION public."spMerge_stg_Rules2"(boolean) OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_Rules2"(boolean) TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_Rules2"(boolean) FROM PUBLIC;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Diagnostics2 function (changes 1 and 15). This definition is kept identical to
-- the last one in PG_CumulativeSchemaCreation.sql, which is what a new installation
-- executes.
CREATE OR REPLACE FUNCTION public."spMerge_stg_Diagnostics2"("SetEntityStatusDeletedForMissingDiagnostics" boolean DEFAULT false) RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_Diagnostics2 staging table to the Diagnostics2 table and
--   then truncates the staging table. If the SetEntityStatusDeletedForMissingDiagnostics
--   parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for
--   any records in the Diagnostics2 table for which there are no corresponding records
--   with the same GeotabGUIDString in the stg_Diagnostics2 table. Additionally, inserts
--   into DiagnosticIds2 for inserts and updates to Diagnostics2 where there isn't already
--   a record for the subject GeotabGUIDString + GeotabId combination. Also performs
--   self-healing to restore any missing DiagnosticIds2 entries for active Diagnostics2
--   rows.
--
-- Notes:
--   - No transaction used as application should manage the transaction.
--   - Analyzes Diagnostics2 and DiagnosticIds2 when it inserts as many rows into either as
--     the planner's statistics say that table holds (see the comment before the self-heal).
-- ==========================================================================================
DECLARE
    "Diagnostics2RowsInserted" bigint;
    "DiagnosticIds2RowsInserted" bigint;
BEGIN
    -- Create temporary table for storing merge output.
	DROP TABLE IF EXISTS "TMP_MergeOutput";
    CREATE TEMP TABLE "TMP_MergeOutput" (
        "Action" TEXT,
        "GeotabGUIDString" TEXT,
        "GeotabId" TEXT,
        "HasShimId" BOOLEAN,
        "FormerShimGeotabGUIDString" TEXT,
		"RecordLastChangedUtc" timestamp without time zone
    );
    CREATE INDEX ON "TMP_MergeOutput" ("Action");
    CREATE INDEX ON "TMP_MergeOutput" ("GeotabGUIDString", "GeotabId");	

    -- De-duplicate staging table by selecting the latest record per GeotabGUIDString  
    -- (GeotabGUIDString is used to uniquely identify MYG Diagnostics). Note that  
    -- RecordLastChangedUtc is set in the order in which results are retrieved via GetFeed.  
    WITH "DeduplicatedStaging" AS (
        SELECT DISTINCT ON ("GeotabGUIDString") *
        FROM public."stg_Diagnostics2"
        ORDER BY "GeotabGUIDString", "RecordLastChangedUtc" DESC
    ),
    -- Perform upsert and store output in temporary table.
	merge_results AS (
	    INSERT INTO public."Diagnostics2" AS d (
	        "GeotabGUIDString",
	        "GeotabId",		
	        "HasShimId", 
	        "FormerShimGeotabGUIDString", 
	        "ControllerId",
	        "DiagnosticCode", 
	        "DiagnosticName", 
	        "DiagnosticSourceId", 
	        "DiagnosticSourceName",
	        "DiagnosticUnitOfMeasureId", 
	        "DiagnosticUnitOfMeasureName", 
	        "OBD2DTC", 
	        "EntityStatus",
	        "RecordLastChangedUtc"
	    )
	    SELECT
	        s."GeotabGUIDString", 
	        s."GeotabId", 
	        s."HasShimId", 
	        s."FormerShimGeotabGUIDString", 
	        s."ControllerId",
	        s."DiagnosticCode", 
	        s."DiagnosticName", 
	        s."DiagnosticSourceId", 
	        s."DiagnosticSourceName",
	        s."DiagnosticUnitOfMeasureId", 
	        s."DiagnosticUnitOfMeasureName", 
	        s."OBD2DTC", 
	        s."EntityStatus",
	        s."RecordLastChangedUtc"
	    FROM "DeduplicatedStaging" s
	    ON CONFLICT ("GeotabGUIDString") 
	    DO UPDATE SET
	        "GeotabId" = EXCLUDED."GeotabId",
	        "HasShimId" = EXCLUDED."HasShimId",
	        "FormerShimGeotabGUIDString" = EXCLUDED."FormerShimGeotabGUIDString",
	        "ControllerId" = EXCLUDED."ControllerId",
	        "DiagnosticCode" = EXCLUDED."DiagnosticCode",
	        "DiagnosticName" = EXCLUDED."DiagnosticName",
	        "DiagnosticSourceId" = EXCLUDED."DiagnosticSourceId",
	        "DiagnosticSourceName" = EXCLUDED."DiagnosticSourceName",
	        "DiagnosticUnitOfMeasureId" = EXCLUDED."DiagnosticUnitOfMeasureId",
	        "DiagnosticUnitOfMeasureName" = EXCLUDED."DiagnosticUnitOfMeasureName",
	        "OBD2DTC" = EXCLUDED."OBD2DTC",
	        "EntityStatus" = EXCLUDED."EntityStatus",
	        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
	    WHERE
	        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
	        OR d."HasShimId" IS DISTINCT FROM EXCLUDED."HasShimId"
	        OR d."FormerShimGeotabGUIDString" IS DISTINCT FROM EXCLUDED."FormerShimGeotabGUIDString"
	        OR d."ControllerId" IS DISTINCT FROM EXCLUDED."ControllerId"
	        OR d."DiagnosticCode" IS DISTINCT FROM EXCLUDED."DiagnosticCode"
	        OR d."DiagnosticName" IS DISTINCT FROM EXCLUDED."DiagnosticName"
	        OR d."DiagnosticSourceId" IS DISTINCT FROM EXCLUDED."DiagnosticSourceId"
	        OR d."DiagnosticSourceName" IS DISTINCT FROM EXCLUDED."DiagnosticSourceName"
	        OR d."DiagnosticUnitOfMeasureId" IS DISTINCT FROM EXCLUDED."DiagnosticUnitOfMeasureId"
	        OR d."DiagnosticUnitOfMeasureName" IS DISTINCT FROM EXCLUDED."DiagnosticUnitOfMeasureName"
	        OR d."OBD2DTC" IS DISTINCT FROM EXCLUDED."OBD2DTC"
	        OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus"
	    RETURNING 
	        (CASE WHEN xmax = 0 THEN 'INSERT' ELSE 'UPDATE' END) AS "Action", 
	        d."GeotabGUIDString", 
	        d."GeotabId", 
	        d."HasShimId", 
	        d."FormerShimGeotabGUIDString", 
	        d."RecordLastChangedUtc"
	)
	INSERT INTO "TMP_MergeOutput"
	SELECT * FROM merge_results;

    -- Insert into DiagnosticIds2 for inserts and updates to Diagnostics2 where there isn't
	-- already a record for the subject GeotabGUIDString + GeotabId combination. The unique
	-- constraint on that combination skips the existing ones: a NOT EXISTS on DiagnosticIds2 here
	-- read the table this statement fills, and when the table was empty and analyzed (as after a
	-- clear, once autovacuum has run), it was planned as a nested loop that scanned the table again
	-- for every row, reading every page the statement had written so far: 45 seconds for 66,000
	-- diagnostics. A skipped row uses up an id from the sequence.
    INSERT INTO public."DiagnosticIds2" ("GeotabGUIDString", "GeotabId", "HasShimId", "FormerShimGeotabGUIDString", "RecordLastChangedUtc")
    SELECT "GeotabGUIDString", "GeotabId", "HasShimId", "FormerShimGeotabGUIDString", "RecordLastChangedUtc"
    FROM "TMP_MergeOutput"
    WHERE "Action" IN ('INSERT', 'UPDATE')
    ON CONFLICT ("GeotabGUIDString", "GeotabId") DO NOTHING;
    GET DIAGNOSTICS "DiagnosticIds2RowsInserted" = ROW_COUNT;

    -- Bring the planner's statistics on Diagnostics2 and DiagnosticIds2 up to date when this merge
    -- inserted at least as many rows into either table as its statistics say it holds. The self-heal
    -- below reads both tables in full and is planned from those statistics. Once the tables have been
    -- emptied with DELETE (as the clear script empties them) and then analyzed, the statistics say
    -- each table is empty although its pages remain, so the planner expects one row whatever this
    -- merge has just inserted, and chooses a nested loop that compares every row of one table with
    -- every row of the other: 10 to 22 minutes for 66,000 diagnostics, against seconds with current
    -- statistics. ANALYZE counts the rows this transaction inserted. A merge that adds a few rows to
    -- tables already holding many doesn't analyze. The statistics only make the merge faster, so an
    -- ANALYZE that fails (a lock it can't get within lock_timeout, say) is reported as a warning in
    -- the server log and the merge goes on without it; a cancellation still stops the merge. Each
    -- table is analyzed on its own, so that a failure on one leaves the other's statistics current.
    SELECT count(*) INTO "Diagnostics2RowsInserted" FROM "TMP_MergeOutput" WHERE "Action" = 'INSERT';
    IF EXISTS (
        SELECT 1 FROM pg_catalog.pg_class c
        WHERE (c.oid = 'public."Diagnostics2"'::regclass
               AND "Diagnostics2RowsInserted" > 0 AND "Diagnostics2RowsInserted" >= c.reltuples)
           OR (c.oid = 'public."DiagnosticIds2"'::regclass
               AND "DiagnosticIds2RowsInserted" > 0 AND "DiagnosticIds2RowsInserted" >= c.reltuples)
    ) THEN
        BEGIN
            ANALYZE public."Diagnostics2";
        EXCEPTION WHEN OTHERS THEN
            RAISE WARNING 'spMerge_stg_Diagnostics2: ANALYZE of Diagnostics2 failed (SQLSTATE %): %. The merge continues, and may be slow.', SQLSTATE, SQLERRM;
        END;
        BEGIN
            ANALYZE public."DiagnosticIds2";
        EXCEPTION WHEN OTHERS THEN
            RAISE WARNING 'spMerge_stg_Diagnostics2: ANALYZE of DiagnosticIds2 failed (SQLSTATE %): %. The merge continues, and may be slow.', SQLSTATE, SQLERRM;
        END;
    END IF;

    -- Self-heal: Restore missing DiagnosticIds2 entries for any active Diagnostics2
    -- rows. This covers the case where DiagnosticIds2 rows were deleted but the
    -- parent Diagnostics2 rows remain unchanged and thus were not captured by the
    -- upsert output above.
    INSERT INTO public."DiagnosticIds2" ("GeotabGUIDString", "GeotabId", "HasShimId", "FormerShimGeotabGUIDString", "RecordLastChangedUtc")
    SELECT d."GeotabGUIDString", d."GeotabId", d."HasShimId", d."FormerShimGeotabGUIDString", clock_timestamp() AT TIME ZONE 'UTC'
    FROM public."Diagnostics2" d
    WHERE d."EntityStatus" = 1
    AND NOT EXISTS (
        SELECT 1 FROM public."DiagnosticIds2" di
        WHERE di."GeotabGUIDString" = d."GeotabGUIDString"
        AND di."GeotabId" = d."GeotabId"
    );

    -- If "SetEntityStatusDeletedForMissingDiagnostics" is true, set the EntityStatus to 0 (Deleted) for any
    -- records in the Diagnostics2 table for which there is no corresponding record with the same
    -- GeotabGUIDString in the stg_Diagnostics2 table:
    -- - only if stg_Diagnostics2 holds rows: a merge repeated after one that already ran (a commit retried
    --   because its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected.
    IF "SetEntityStatusDeletedForMissingDiagnostics" AND EXISTS (SELECT 1 FROM public."stg_Diagnostics2") THEN
        UPDATE public."Diagnostics2" d
        SET "EntityStatus" = 0,
			"RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Diagnostics2" s
            WHERE s."GeotabGUIDString" = d."GeotabGUIDString"
        )
        AND d."EntityStatus" <> 0;
    END IF;

    -- Truncate staging table
    TRUNCATE TABLE public."stg_Diagnostics2";
	
    -- Drop temporary table
    DROP TABLE IF EXISTS "TMP_MergeOutput";	
END;
$$;

ALTER FUNCTION public."spMerge_stg_Diagnostics2"(boolean) OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_Diagnostics2"(boolean) TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_Diagnostics2"(boolean) FROM PUBLIC;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Make the six sentinel rows active again where an earlier version marked them
-- deleted (change 2). A new installation inserts them active, and the merges above
-- no longer mark them deleted.
UPDATE public."Devices2"
SET "EntityStatus" = 1, "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
WHERE "id" = -1 AND "EntityStatus" <> 1;
UPDATE public."Users2"
SET "EntityStatus" = 1, "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
WHERE "id" IN (-1, -2, -3) AND "EntityStatus" <> 1;
UPDATE public."Rules2"
SET "EntityStatus" = 1, "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
WHERE "id" = -1 AND "EntityStatus" <> 1;
UPDATE public."Zones2"
SET "EntityStatus" = 1, "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
WHERE "id" = -1 AND "EntityStatus" <> 1;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Give the UnknownDriverId sentinel row FirstName 'Unknown', as a new installation and
-- the SQL Server scripts do (change 12). Its stamp moves so consumers of the row see it.
UPDATE public."Users2"
SET "FirstName" = 'Unknown', "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
WHERE "id" = -3 AND "FirstName" IS DISTINCT FROM 'Unknown';
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_DVIRLogs2 function (change 3). This definition is kept identical to
-- the last one in PG_CumulativeSchemaCreation.sql, which is what a new installation
-- executes.
CREATE OR REPLACE FUNCTION public."spMerge_stg_DVIRLogs2"(
	)
    RETURNS void
    LANGUAGE 'plpgsql'
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DVIRLogs2 staging table to the DVIRLogs2 table and then 
--	 truncates the staging table. Handles changes to the DateTime (partitioning key) by 
--	 deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
--   - Handles moving child (DVIRDefects2) and grandchild (DVIRDefectRemarks2) records as well
-- 	   to prevent foreign key violations.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless the keys of DVIRLogs2, DVIRDefects2 and DVIRDefectRemarks2
    -- are being maintained: this merge writes all three tables.
    PERFORM public."fnKeys_AssertMaintained"('DVIRLogs2');
    PERFORM public."fnKeys_AssertMaintained"('DVIRDefects2');
    PERFORM public."fnKeys_AssertMaintained"('DVIRDefectRemarks2');

    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "DateTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "DateTime")
    );	

    -- De-duplicate staging table by selecting the latest record per "id".
    -- Uses DISTINCT ON to keep only the latest record per "id" based.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_DVIRLogs2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    ANALYZE "TMP_DeduplicatedStaging";

    -- Identify records where DateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "DateTime")
    SELECT s."id", k."DateTime"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."keys_DVIRLogs2" k ON k."id" = s."id"
    WHERE s."DateTime" IS DISTINCT FROM k."DateTime";

    -- The DVIRDefects2 records that are children, and the DVIRDefectRemarks2 records that are grandchildren, of
    -- DVIRLogs2 records that are moving are saved in these temporary tables, empty unless a record moves.
    DROP TABLE IF EXISTS "TMP_DVIRDefectRemarks2ToReattach";
    CREATE TEMP TABLE "TMP_DVIRDefectRemarks2ToReattach" (LIKE public."DVIRDefectRemarks2");
    DROP TABLE IF EXISTS "TMP_DVIRDefects2ToReattach";
    CREATE TEMP TABLE "TMP_DVIRDefects2ToReattach" (LIKE public."DVIRDefects2");

    -- Only when records moved: reading or deleting from these partitioned tables by the moved ids plans, and so
    -- locks, every partition of each table and its indexes, even when the list is empty.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";

        -- Save any DVIRDefectRemarks2 records that are grandchildren of DVIRLogs2 records that are moving.
        INSERT INTO "TMP_DVIRDefectRemarks2ToReattach"
        SELECT r.*
        FROM public."DVIRDefectRemarks2" r
        INNER JOIN public."DVIRDefects2" d ON r."DVIRLogDateTime" = d."DVIRLogDateTime" AND r."DVIRDefectId" = d."id"
        INNER JOIN "TMP_MovedRecordIds" m ON d."DVIRLogDateTime" = m."DateTime" AND d."DVIRLogId" = m."id";

        -- Save any DVIRDefects2 records that are children of DVIRLogs2 records that are moving.
        INSERT INTO "TMP_DVIRDefects2ToReattach"
        SELECT d.*
        FROM public."DVIRDefects2" d
        INNER JOIN "TMP_MovedRecordIds" m ON d."DVIRLogDateTime" = m."DateTime" AND d."DVIRLogId" = m."id";

        -- Detach (delete) any DVIRDefectRemarks2 records that are grandchildren
        -- of DVIRLogs2 records that are moving.
        DELETE FROM public."DVIRDefectRemarks2" AS r
        USING "TMP_DVIRDefectRemarks2ToReattach" m
        WHERE r."DVIRLogDateTime" = m."DVIRLogDateTime" AND r."id" = m."id";

        -- Detach (delete) any DVIRDefects2 records that are children
        -- of DVIRLogs2 records that are moving.
        DELETE FROM public."DVIRDefects2" AS d
        USING "TMP_DVIRDefects2ToReattach" m
        WHERE d."DVIRLogDateTime" = m."DVIRLogDateTime" AND d."id" = m."id";

        -- Delete the old versions of these records from the target table.
        DELETE FROM public."DVIRLogs2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."DateTime" = m."DateTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- Inserts new records AND records whose DateTime changed (deleted above).
    INSERT INTO public."DVIRLogs2" AS d (
        "id", 
		"GeotabId", 
		"AuthorityAddress", 
		"AuthorityName", 
		"CertifiedByUserId", 
		"CertifiedDate",
        "CertifyRemark", 
		"DateTime", 
		"DeviceId", 
		"DriverId", 
		"DriverRemark", 
		"DurationTicks",
        "EngineHours", 
		"IsSafeToOperate", 
		"LoadHeight", 
		"LoadWidth", 
		"LocationLatitude",
        "LocationLongitude", 
		"LogType", 
		"Odometer", 
		"RepairDate", 
		"RepairedByUserId",
        "RepairRemark", 
		"Version", 
		"RecordLastChangedUtc"
    )
    SELECT
        s."id", 
		s."GeotabId", 
		s."AuthorityAddress", 
		s."AuthorityName", 
		s."CertifiedByUserId", 
		s."CertifiedDate",
        s."CertifyRemark", 
		s."DateTime", 
		s."DeviceId", 
		s."DriverId", 
		s."DriverRemark", 
		s."DurationTicks",
        s."EngineHours", 
		s."IsSafeToOperate", 
		s."LoadHeight", 
		s."LoadWidth", 
		s."LocationLatitude",
        s."LocationLongitude", 
		s."LogType", 
		s."Odometer", 
		s."RepairDate", 
		s."RepairedByUserId",
        s."RepairRemark", 
		s."Version", 
		s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DateTime", "id") 
	DO UPDATE SET
		-- "id" and "DateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.		
        "GeotabId" = EXCLUDED."GeotabId",
        "AuthorityAddress" = EXCLUDED."AuthorityAddress",
        "AuthorityName" = EXCLUDED."AuthorityName",
        "CertifiedByUserId" = EXCLUDED."CertifiedByUserId",
        "CertifiedDate" = EXCLUDED."CertifiedDate",
        "CertifyRemark" = EXCLUDED."CertifyRemark",
        "DeviceId" = EXCLUDED."DeviceId",
        "DriverId" = EXCLUDED."DriverId",
        "DriverRemark" = EXCLUDED."DriverRemark",
        "DurationTicks" = EXCLUDED."DurationTicks",
        "EngineHours" = EXCLUDED."EngineHours",
        "IsSafeToOperate" = EXCLUDED."IsSafeToOperate",
        "LoadHeight" = EXCLUDED."LoadHeight",
        "LoadWidth" = EXCLUDED."LoadWidth",
        "LocationLatitude" = EXCLUDED."LocationLatitude",
        "LocationLongitude" = EXCLUDED."LocationLongitude",
        "LogType" = EXCLUDED."LogType",
        "Odometer" = EXCLUDED."Odometer",
        "RepairDate" = EXCLUDED."RepairDate",
        "RepairedByUserId" = EXCLUDED."RepairedByUserId",
        "RepairRemark" = EXCLUDED."RepairRemark",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
        d."AuthorityAddress" IS DISTINCT FROM EXCLUDED."AuthorityAddress" OR
        d."AuthorityName" IS DISTINCT FROM EXCLUDED."AuthorityName" OR
        d."CertifiedByUserId" IS DISTINCT FROM EXCLUDED."CertifiedByUserId" OR
        d."CertifiedDate" IS DISTINCT FROM EXCLUDED."CertifiedDate" OR
        d."CertifyRemark" IS DISTINCT FROM EXCLUDED."CertifyRemark" OR
        d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId" OR
        d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId" OR
        d."DriverRemark" IS DISTINCT FROM EXCLUDED."DriverRemark" OR
        d."DurationTicks" IS DISTINCT FROM EXCLUDED."DurationTicks" OR
        d."EngineHours" IS DISTINCT FROM EXCLUDED."EngineHours" OR
        d."IsSafeToOperate" IS DISTINCT FROM EXCLUDED."IsSafeToOperate" OR
        d."LoadHeight" IS DISTINCT FROM EXCLUDED."LoadHeight" OR
        d."LoadWidth" IS DISTINCT FROM EXCLUDED."LoadWidth" OR
        d."LocationLatitude" IS DISTINCT FROM EXCLUDED."LocationLatitude" OR
        d."LocationLongitude" IS DISTINCT FROM EXCLUDED."LocationLongitude" OR
        d."LogType" IS DISTINCT FROM EXCLUDED."LogType" OR
        d."Odometer" IS DISTINCT FROM EXCLUDED."Odometer" OR
        d."RepairDate" IS DISTINCT FROM EXCLUDED."RepairDate" OR
        d."RepairedByUserId" IS DISTINCT FROM EXCLUDED."RepairedByUserId" OR
        d."RepairRemark" IS DISTINCT FROM EXCLUDED."RepairRemark" OR
        d."Version" IS DISTINCT FROM EXCLUDED."Version";
        -- RecordLastChangedUtc not evaluated as it should never match.

	-- Re-attach (insert) any DVIRDefects2 records that are children of DVIRLogs2 records that moved.
    INSERT INTO public."DVIRDefects2" (
        "id", 
		"GeotabId", 
		"DVIRLogId", 
		"DVIRLogDateTime", 
		"DefectListAssetType", 
		"DefectListId",
        "DefectListName", 
		"PartId", 
		"PartName", 
		"DefectId", 
		"DefectName", 
		"DefectSeverityId",
        "RepairDateTime", 
		"RepairStatusId", 
		"RepairUserId", 
		"RecordLastChangedUtc"
    )
    SELECT
        d."id", 
		d."GeotabId", 
		d."DVIRLogId", 
		s."DateTime", -- Use the NEW partition key from the staged parent
		d."DefectListAssetType", 
		d."DefectListId",
        d."DefectListName", 
		d."PartId", 
		d."PartName", 
		d."DefectId", 
		d."DefectName", 
		d."DefectSeverityId",
        d."RepairDateTime", 
		d."RepairStatusId", 
		d."RepairUserId", 
		s."RecordLastChangedUtc" -- Written again now: use the staged parent's stamp, not the old one
    FROM "TMP_DVIRDefects2ToReattach" d
    INNER JOIN "TMP_DeduplicatedStaging" s ON d."DVIRLogId" = s."id";

	-- Re-attach (insert) any DVIRDefectRemarks2 records that are grandchildren of DVIRLogs2 records that moved.
    INSERT INTO public."DVIRDefectRemarks2" (
        "id", 
		"GeotabId", 
		"DVIRDefectId", 
		"DVIRLogDateTime", 
		"DateTime",
        "Remark", 
		"RemarkUserId", 
		"RecordLastChangedUtc"
    )
    SELECT
        r."id", 
		r."GeotabId", 
		r."DVIRDefectId", 
		s."DateTime", -- Use the NEW partition key from the staged parent
		r."DateTime",
        r."Remark", 
		r."RemarkUserId", 
		s."RecordLastChangedUtc" -- Written again now: use the staged parent's stamp, not the old one
    FROM "TMP_DVIRDefectRemarks2ToReattach" r
    INNER JOIN "TMP_DVIRDefects2ToReattach" d ON r."DVIRDefectId" = d."id"
    INNER JOIN "TMP_DeduplicatedStaging" s ON d."DVIRLogId" = s."id";

    -- Clear staging table.
    TRUNCATE TABLE public."stg_DVIRLogs2";

    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    DROP TABLE IF EXISTS "TMP_DVIRDefects2ToReattach";
    DROP TABLE IF EXISTS "TMP_DVIRDefectRemarks2ToReattach";	

EXCEPTION
	WHEN OTHERS THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
		DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
		DROP TABLE IF EXISTS "TMP_DVIRDefects2ToReattach";
		DROP TABLE IF EXISTS "TMP_DVIRDefectRemarks2ToReattach";			
		
		-- Re-raise the original error to be caught by the calling application, if necessary.
		RAISE; 
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_DVIRLogs2"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_DVIRLogs2"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_DVIRLogs2"() FROM PUBLIC;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_DVIRDefects2 function (change 3). This definition is kept identical to
-- the last one in PG_CumulativeSchemaCreation.sql, which is what a new installation
-- executes.
CREATE OR REPLACE FUNCTION public."spMerge_stg_DVIRDefects2"(
	)
    RETURNS void
    LANGUAGE 'plpgsql'
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DVIRDefects2 staging table to the DVIRDefects2
--   table and then truncates the staging table. Handles changes to the DVIRLogDateTime
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
--   - Handles moving child (DVIRDefectRemarks2) records as well to prevent foreign key violations.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless the keys of DVIRDefects2 and DVIRDefectRemarks2 are being
    -- maintained: this merge writes both tables.
    PERFORM public."fnKeys_AssertMaintained"('DVIRDefects2');
    PERFORM public."fnKeys_AssertMaintained"('DVIRDefectRemarks2');

    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "DVIRLogDateTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "DVIRLogDateTime")
    );	

    -- De-duplicate staging table by selecting the latest record per "id".
    -- Uses DISTINCT ON to keep only the latest record per "id" based.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_DVIRDefects2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    ANALYZE "TMP_DeduplicatedStaging";

    -- Identify records where DVIRLogDateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "DVIRLogDateTime")
    SELECT s."id", k."DVIRLogDateTime"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."keys_DVIRDefects2" k ON k."id" = s."id"
    WHERE s."DVIRLogDateTime" IS DISTINCT FROM k."DVIRLogDateTime";

    -- The DVIRDefectRemarks2 records that are children of DVIRDefects2 records that are moving are saved in this
    -- temporary table, empty unless a record moves.
    DROP TABLE IF EXISTS "TMP_DVIRDefectRemarks2ToReattach";
    CREATE TEMP TABLE "TMP_DVIRDefectRemarks2ToReattach" (LIKE public."DVIRDefectRemarks2");

    -- Only when records moved: reading or deleting from these partitioned tables by the moved ids plans, and so
    -- locks, every partition of each table and its indexes, even when the list is empty.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";

        -- Save any DVIRDefectRemarks2 records that are children of DVIRDefects2 records that are moving.
        INSERT INTO "TMP_DVIRDefectRemarks2ToReattach"
        SELECT r.*
        FROM public."DVIRDefectRemarks2" r
        INNER JOIN "TMP_MovedRecordIds" m ON r."DVIRLogDateTime" = m."DVIRLogDateTime" AND r."DVIRDefectId" = m."id";

        -- Detach (delete) any DVIRDefectRemarks2 records that are children of DVIRDefects2 records that are moving.
        DELETE FROM public."DVIRDefectRemarks2" AS r
        USING "TMP_DVIRDefectRemarks2ToReattach" m
        WHERE r."DVIRLogDateTime" = m."DVIRLogDateTime" AND r."id" = m."id";

        -- Delete the old versions of these records from the target table.
        DELETE FROM public."DVIRDefects2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."DVIRLogDateTime" = m."DVIRLogDateTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- Inserts new records AND records whose DVIRLogDateTime changed (deleted above).
    INSERT INTO public."DVIRDefects2" AS d (
        "id", 
		"GeotabId", 
		"DVIRLogId", 
		"DVIRLogDateTime", 
		"DefectListAssetType",
        "DefectListId", 
		"DefectListName", 
		"PartId", 
		"PartName", 
		"DefectId", 
		"DefectName",
        "DefectSeverityId", 
		"RepairDateTime", 
		"RepairStatusId", 
		"RepairUserId",
        "RecordLastChangedUtc"
    )
    SELECT
        s."id", 
		s."GeotabId", 
		s."DVIRLogId", 
		s."DVIRLogDateTime", 
		s."DefectListAssetType",
        s."DefectListId", 
		s."DefectListName", 
		s."PartId", 
		s."PartName", 
		s."DefectId", 
		s."DefectName",
        s."DefectSeverityId", 
		s."RepairDateTime", 
		s."RepairStatusId", 
		s."RepairUserId",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DVIRLogDateTime", "id")
    DO UPDATE SET
		-- "id" and "DVIRLogDateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DVIRLogDateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.		
        "GeotabId" = EXCLUDED."GeotabId",
        "DVIRLogId" = EXCLUDED."DVIRLogId",
        "DefectListAssetType" = EXCLUDED."DefectListAssetType",
        "DefectListId" = EXCLUDED."DefectListId",
        "DefectListName" = EXCLUDED."DefectListName",
        "PartId" = EXCLUDED."PartId",
        "PartName" = EXCLUDED."PartName",
        "DefectId" = EXCLUDED."DefectId",
        "DefectName" = EXCLUDED."DefectName",
        "DefectSeverityId" = EXCLUDED."DefectSeverityId",
        "RepairDateTime" = EXCLUDED."RepairDateTime",
        "RepairStatusId" = EXCLUDED."RepairStatusId",
        "RepairUserId" = EXCLUDED."RepairUserId",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
        d."DVIRLogId" IS DISTINCT FROM EXCLUDED."DVIRLogId" OR
        d."DefectListAssetType" IS DISTINCT FROM EXCLUDED."DefectListAssetType" OR
        d."DefectListId" IS DISTINCT FROM EXCLUDED."DefectListId" OR
        d."DefectListName" IS DISTINCT FROM EXCLUDED."DefectListName" OR
        d."PartId" IS DISTINCT FROM EXCLUDED."PartId" OR
        d."PartName" IS DISTINCT FROM EXCLUDED."PartName" OR
        d."DefectId" IS DISTINCT FROM EXCLUDED."DefectId" OR
        d."DefectName" IS DISTINCT FROM EXCLUDED."DefectName" OR
        d."DefectSeverityId" IS DISTINCT FROM EXCLUDED."DefectSeverityId" OR
        d."RepairDateTime" IS DISTINCT FROM EXCLUDED."RepairDateTime" OR
        d."RepairStatusId" IS DISTINCT FROM EXCLUDED."RepairStatusId" OR
        d."RepairUserId" IS DISTINCT FROM EXCLUDED."RepairUserId";
        -- RecordLastChangedUtc not evaluated as it should never match.

	-- Re-attach (insert) any DVIRDefectRemarks2 records that are children of DVIRDefects2 records that moved.
    INSERT INTO public."DVIRDefectRemarks2" (
        "id", 
		"GeotabId", 
		"DVIRDefectId", 
		"DVIRLogDateTime", 
		"DateTime",
        "Remark", 
		"RemarkUserId", 
		"RecordLastChangedUtc"
    )
    SELECT
        r."id", 
		r."GeotabId", 
		r."DVIRDefectId", 
		s."DVIRLogDateTime", -- Use the NEW partition key from the staged parent
		r."DateTime",
        r."Remark", 
		r."RemarkUserId", 
		s."RecordLastChangedUtc" -- Written again now: use the staged parent's stamp, not the old one
    FROM "TMP_DVIRDefectRemarks2ToReattach" r
    INNER JOIN "TMP_DeduplicatedStaging" s ON r."DVIRDefectId" = s."id";

    -- Clear staging table.
    TRUNCATE TABLE public."stg_DVIRDefects2";

    -- Clean up temporary tables.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
	DROP TABLE IF EXISTS "TMP_DVIRDefectRemarks2ToReattach";

EXCEPTION
    WHEN OTHERS THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
		DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
		DROP TABLE IF EXISTS "TMP_DVIRDefectRemarks2ToReattach";
		
		-- Re-raise the original error to be caught by the calling application, if necessary.
		RAISE; 
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_DVIRDefects2"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_DVIRDefects2"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_DVIRDefects2"() FROM PUBLIC;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spManagePartitions function (change 4). This definition, from the DROP
-- below to the REVOKE, is kept byte-identical to the one in
-- PG_0.0.0.1_spManagePartitions.sql, which is what a new installation executes.
-- The function took two arguments and returned void before version 5.3.0.0. A
-- function's return type can't be changed in place, and the two-argument version must
-- not be left beside this one: a call giving two arguments would then match both, and
-- PostgreSQL would refuse it as ambiguous.
DROP FUNCTION IF EXISTS public."spManagePartitions"(timestamp without time zone, text);

CREATE OR REPLACE FUNCTION public."spManagePartitions"(
	"MinDateTimeUTC" timestamp without time zone,
	"PartitionInterval" text,
	"MaxPartitionsToCreate" integer DEFAULT 180)
    RETURNS boolean
    LANGUAGE 'plpgsql'
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
-- Manages partitions dynamically based on the specified interval. The PartitionInterval
-- parameter determines whether partitions are created on a 'monthly', 'weekly', or 'daily'
-- basis.
--
-- The MinDateTimeUTC parameter value is used as a starting point the first time this
-- function is executed. On subsequent executions, partition creation will start from
-- the last existing partition date to ensure no gaps. Each table starts from its own
-- newest partition, so a period before it whose partition was retired - detached, or
-- detached and dropped - is not created again.
--
-- Partitions are created through until the end of the next calendar month from the
-- DateTime at which this function is executed - in batches. One call creates at most
-- MaxPartitionsToCreate partitions, and returns TRUE when more remain to be created, or
-- FALSE when none do. Call it again, in a new transaction, until it returns FALSE.
-- Executing this function periodically (e.g. daily, weekly, etc.) will ensure that
-- partitions are created before any data needs to be added.
--
-- Why batches: a transaction keeps every lock it takes until it ends, and creating a
-- partition locks the partition, each of its indexes, and its TOAST table and index -
-- about nine entries in the server's shared lock table, which every database on the
-- server shares and whose size is fixed when the server starts (max_locks_per_transaction
-- x the number of connection, worker and prepared-transaction slots: 7,808 entries with
-- PostgreSQL's default settings). Creating every partition in one transaction - setting
-- up a database on the daily interval, for one - could need more entries than the whole
-- server has, and fail with "out of shared memory", as could any other session on the
-- server meanwhile. A batch is made of whole periods: the oldest periods still to create,
-- as many as fit within MaxPartitionsToCreate partitions across all the tables, and
-- always at least one, even if that one period alone holds more. The DEFAULT partitions,
-- one per table, created by the first call, are not counted.
--
-- A row waiting in a table's DEFAULT partition that belongs in a partition this
-- function creates is moved into that partition as part of the same run (Step 2). A row
-- dated in a retired period stays in the DEFAULT partition, and so does a row dated in a
-- period that a later call will create, until that call.
--
-- Which tables: the partitioned tables in the public schema that are the adapter's or look
-- like them, and that the caller can manage. A table qualifies when ALL of the following
-- hold:
--   - it is RANGE-partitioned on exactly one column of type timestamp without time zone;
--   - it is one of the adapter's 18 partitioned tables (adapter_tables, below), or it has
--     no partitions yet, or it has a DEFAULT partition named "<Parent>_default" and every
--     one of its other partitions is named "<Parent>_yyyyMM", "<Parent>_yyyyMMdd" or
--     "<Parent>_IYYY-WIW" - the names this function gives them;
--   - the role calling this function owns it, or inherits the role that does
--     (pg_has_role USAGE): only a table's owner can create its partitions.
-- The partition names are the test the partition retirement utility
-- (fnAdapterPartitionRetirement) and the Geotab DIG Adapter's spManageDigPartitions use to
-- recognise their tables, with the adapter's weekly names, a table with no partitions yet
-- (every table of a new database, before the first call), and the owner. The adapter's 18
-- tables don't need to pass it: one of them with a partition of another name - an archive
-- a DBA attached, say - is managed as before this function chose its tables, rather than
-- skipped without a word. Any other partitioned table in public - one belonging to
-- another application sharing the database, owned by another role - is left alone:
-- before, the adapter, which calls this function as geotabadapter_client, failed every
-- call with "must be owner of table" on such a table, and created none of its own
-- partitions either.
-- One of the adapter's 18 tables that fails only the last test - owned by a role the
-- caller doesn't inherit - is not skipped: the call stops with an error naming the
-- tables, as the adapter's start stopped before on such a table, rather than leave them
-- silently without partitions while rows pile up in their DEFAULT partitions. Their owner
-- must be the adapter's database login, or a role it inherits. Any other table that fails
-- it is skipped, whatever its partitions are named.
-- ==========================================================================================

DECLARE
    initial_min_datetime_utc TIMESTAMP;
	initial_min_datetime_utc_string TEXT;
	min_datetime_utc_string TEXT;
    initial_partition_interval TEXT;
    min_date_utc DATE := "MinDateTimeUTC"::DATE;
	max_date_utc TIMESTAMP := date_trunc('month', (CURRENT_TIMESTAMP AT TIME ZONE 'UTC') + INTERVAL '2 months') - INTERVAL '1 day';
    partition_interval INTERVAL;

    parent_table TEXT;
    parent_table_stripped TEXT;
    parent_table_owner TEXT;
    schema_prefix TEXT := 'public.';
    partition_name TEXT;
    partition_name_default TEXT;
    partition_start DATE;
    partition_end DATE;
    default_string TEXT := 'default';
    sql_string TEXT;
    sql_default TEXT;
    function_name TEXT := 'spManagePartitions';
    function_start_time TIMESTAMP;
    start_time TIMESTAMP;
    start_time_string TEXT;
    end_time TIMESTAMP;
    duration_string TEXT;
    range_start DATE;
    range_end DATE;
    aligned_min_date_utc DATE;
    name_format TEXT;
    candidate_tables TEXT[];
    candidate_starts DATE[];
    candidate_index INTEGER;
    group_start DATE;
    group_size BIGINT;
    partitions_in_batch BIGINT := 0;
    partitions_created BIGINT := 0;
    create_until DATE;
    more_remain BOOLEAN := FALSE;
    ordered_tables TEXT[];
    table_index INTEGER;
    partition_key_column TEXT;
    stash_table TEXT;
    stashed_tables TEXT[] := '{}';
    default_has_rows BOOLEAN;
    rows_moved BIGINT;
    managed_tables OID[];
    unmanageable_tables TEXT;
    adapter_tables TEXT[] := ARRAY['AuditLogs2', 'BinaryData2', 'ChargeEvents2', 'DVIRDefectRemarks2',
        'DVIRDefects2', 'DVIRLogs2', 'DriverChanges2', 'DutyStatusLogs2', 'EntityMetadata2', 'ExceptionEvents2',
        'FaultData2', 'FaultDataLocations2', 'FuelAndEnergyUsed2', 'LogRecords2', 'ShipmentLogs2', 'StatusData2',
        'StatusDataLocations2', 'Trips2'];

BEGIN
    -- ======================================================================================
    -- Log start of function execution.
    function_start_time := CLOCK_TIMESTAMP();
    start_time := CLOCK_TIMESTAMP();
    start_time_string := TO_CHAR(start_time, 'YYYY-MM-DD HH24:MI:SS');
    RAISE NOTICE 'Executing function ''%'' Start: %', function_name, start_time_string;
    RAISE NOTICE 'min_date_utc: % ', min_date_utc;
    RAISE NOTICE 'max_date_utc: % ', max_date_utc;

    -- ======================================================================================
    -- STEP 1: Validate input parameter values.
    RAISE NOTICE 'Step 1 [Validating input parameter values]...';

    -- min_date_utc cannot be greater than max_date_utc.
    IF min_date_utc > max_date_utc THEN
        RAISE EXCEPTION 'ERROR: The min_date_utc cannot be greater than max_date_utc. [min_date_utc: %, max_date_utc: %]',
                        min_date_utc, max_date_utc;
    END IF;

    -- Determine partition interval, and the format of the period in a partition's name.
    IF "PartitionInterval" = 'monthly' THEN
        partition_interval := '1 month';
        name_format := 'YYYYMM';
    ELSIF "PartitionInterval" = 'weekly' THEN
        partition_interval := '1 week';
        name_format := 'IYYY-"W"IW';
    ELSIF "PartitionInterval" = 'daily' THEN
        partition_interval := '1 day';
        name_format := 'YYYYMMDD';
    ELSE
        RAISE EXCEPTION 'ERROR: Invalid PartitionInterval value. Accepted values are: monthly, weekly, daily.';
    END IF;

    -- At least one partition per call, or no call could ever make progress.
    IF "MaxPartitionsToCreate" IS NULL OR "MaxPartitionsToCreate" < 1 THEN
        RAISE EXCEPTION 'ERROR: MaxPartitionsToCreate must be 1 or more. [MaxPartitionsToCreate: %]', COALESCE("MaxPartitionsToCreate"::TEXT, 'NULL');
    END IF;

	-- Check if the DBPartitionInfo2 table contains any rows. If so, validate inputs against the table.
    IF EXISTS (SELECT 1 FROM public."DBPartitionInfo2") THEN
        -- Retrieve the existing metadata.
        SELECT "InitialMinDateTimeUTC", "InitialPartitionInterval"
        INTO initial_min_datetime_utc, initial_partition_interval
        FROM public."DBPartitionInfo2"
        ORDER BY id
        LIMIT 1;

        -- The value supplied to the "MinDateTimeUTC" parameter cannot be earlier than the initial_min_datetime_utc.
        IF min_date_utc < initial_min_datetime_utc THEN
            initial_min_datetime_utc_string := TO_CHAR(initial_min_datetime_utc, 'YYYY-MM-DD HH24:MI:SS');
            min_datetime_utc_string := TO_CHAR(min_date_utc, 'YYYY-MM-DD HH24:MI:SS');
            RAISE EXCEPTION 'ERROR: The MinDateTimeUTC cannot be earlier than initial_min_datetime_utc. [min_datetime_utc: %, initial_min_datetime_utc: %]', min_datetime_utc_string, initial_min_datetime_utc_string;
        END IF;

        -- The value supplied to the PartitionInterval parameter cannot differ from the initial_partition_interval.
        IF "PartitionInterval" <> initial_partition_interval THEN
            RAISE EXCEPTION 'ERROR: The PartitionInterval cannot differ from initial_partition_interval. [PartitionInterval: %, initial_partition_interval: %]', "PartitionInterval", initial_partition_interval;
        END IF;
    ELSE
        -- Insert a row into DBPartitionInfo2 if this is the first time this procedure is being executed.
        INSERT INTO public."DBPartitionInfo2" ("InitialMinDateTimeUTC", "InitialPartitionInterval", "RecordCreationTimeUtc")
        VALUES (min_date_utc, "PartitionInterval", CURRENT_TIMESTAMP AT TIME ZONE 'UTC');
    END IF;

    -- Log.
    end_time := CLOCK_TIMESTAMP();
    duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000;
    RAISE NOTICE 'Step 1 completed. Duration: % milliseconds', duration_string;
    start_time := end_time;

    -- ======================================================================================
    -- Step 2: Create partitions based on the determined interval.
    RAISE NOTICE 'Step 2 [Creating partitions]...';

    BEGIN
        -- PostgreSQL refuses to create a partition while the table's DEFAULT
        -- partition holds a row that belongs in it ("updated partition constraint
        -- for default partition ... would be violated by some row"). A row lands in
        -- DEFAULT when it is dated after the last partition - a device whose clock
        -- runs ahead, or data that kept arriving after this function had been
        -- failing for longer than the partitions created ahead of time lasted - and
        -- one such row would stop every later run, the one at startup included. So
        -- the rows in each DEFAULT partition that fall inside the periods this run
        -- covers are set aside in a temporary table first, and filed into their
        -- partitions once those exist, after the loop below. Those are exactly the
        -- rows that belong in a partition about to be created: a row whose partition
        -- already exists is in that partition, not in DEFAULT.
        --
        -- DEFAULT is not detached instead, as the Geotab DIG Adapter does, because
        -- some of these tables are referenced by a foreign key - DVIRDefects2
        -- references DVIRLogs2, and DVIRDefectRemarks2 references DVIRDefects2 - and
        -- PostgreSQL refuses to detach a partition holding a row that another table
        -- references. Rows are set aside from a referencing table before the table it
        -- references, and filed back in the opposite order, so that no foreign key is
        -- ever violated. Every foreign key between these tables includes the partition
        -- key, so a referencing row always falls in the same period as the row it
        -- references, and is set aside with it. Each call runs as one transaction, so
        -- a failure anywhere rolls all of this call's work back with it.
        --
        -- The periods this run covers start where the loop below starts for the
        -- earliest table: at that table's newest partition, or at MinDateTimeUTC for a
        -- table with none. A row in DEFAULT dated before that point belongs to a
        -- retired period, and is left where it is rather than being set aside and
        -- filed back into DEFAULT on every run. They end where this call's batch ends.
        -- One range serves every table, so that a row and the rows that reference it
        -- are always set aside together.
        -- The tables this function manages, read once: see "Which tables" in the
        -- description above. Every step below - where the rows set aside start, the
        -- partitions still to create, the rows set aside, and the creation loop - uses
        -- this one list, so that a table one step counts can't be one another skips: a
        -- batch made only of a skipped table's partitions would create none, and fail.
        -- A partition's name is compared with its table's as text, and only the period
        -- after "<Parent>_" is matched as a pattern, so that a table name holding a
        -- pattern's special characters - "(" or "[", say - cannot make the pattern
        -- invalid and fail every call.
        -- The tables that pass every test but the owner's are read in the same pass:
        -- those that are among the adapter's 18 (see "Which tables") stop the call,
        -- below; any other is skipped.
        SELECT COALESCE(array_agg(t.oid ORDER BY t.relname) FILTER (WHERE t.can_manage), '{}'),
               string_agg(quote_ident(t.relname), ', ' ORDER BY t.relname)
                   FILTER (WHERE NOT t.can_manage AND t.relname = ANY(adapter_tables))
        INTO managed_tables, unmanageable_tables
        FROM (
            SELECT pc.oid,
                   pc.relname::TEXT AS relname,
                   pg_catalog.pg_has_role(current_user, pc.relowner, 'USAGE') AS can_manage
            FROM pg_catalog.pg_partitioned_table pt
            JOIN pg_catalog.pg_class pc ON pc.oid = pt.partrelid
            JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace AND pn.nspname = 'public'
            JOIN pg_catalog.pg_attribute a ON a.attrelid = pt.partrelid AND a.attnum = pt.partattrs[0]
            WHERE pt.partstrat = 'r'
              AND pt.partnatts = 1
              AND a.atttypid = 'timestamp without time zone'::regtype
              AND (pc.relname::TEXT = ANY(adapter_tables)
                   OR NOT EXISTS (
                       SELECT 1
                       FROM pg_catalog.pg_inherits i
                       WHERE i.inhparent = pc.oid)
                   OR (EXISTS (
                           SELECT 1
                           FROM pg_catalog.pg_inherits i
                           JOIN pg_catalog.pg_class dc ON dc.oid = i.inhrelid
                           WHERE i.inhparent = pc.oid
                             AND dc.relname = pc.relname || '_default'
                             AND pg_catalog.pg_get_expr(dc.relpartbound, dc.oid) = 'DEFAULT')
                       AND NOT EXISTS (
                           SELECT 1
                           FROM pg_catalog.pg_inherits i
                           JOIN pg_catalog.pg_class nc ON nc.oid = i.inhrelid
                           WHERE i.inhparent = pc.oid
                             AND pg_catalog.pg_get_expr(nc.relpartbound, nc.oid) <> 'DEFAULT'
                             AND NOT (left(nc.relname, length(pc.relname) + 1) = pc.relname || '_'
                                      AND substr(nc.relname, length(pc.relname) + 2)
                                          ~ '^([0-9]{6}([0-9]{2})?|[0-9]{4}-W[0-9]{2})$'))))
        ) t;

        -- One of the adapter's tables that the caller can't manage stops the call, as it
        -- did before this function skipped tables: skipped, it would get no partitions,
        -- and its rows would pile up in its DEFAULT partition, with nothing said.
        IF unmanageable_tables IS NOT NULL THEN
            RAISE EXCEPTION 'ERROR: The role % cannot create partitions of the adapter''s partitioned table(s) %: only the role that owns a table, or a role that inherits it, can. The owner of these tables must be the adapter''s database login, or a role it inherits.', quote_ident(current_user), unmanageable_tables
                USING ERRCODE = 'insufficient_privilege';
        END IF;

        aligned_min_date_utc := CASE
            WHEN "PartitionInterval" = 'monthly' THEN date_trunc('month', min_date_utc::TIMESTAMP)::DATE
            WHEN "PartitionInterval" = 'weekly' THEN date_trunc('week', min_date_utc::TIMESTAMP)::DATE
            WHEN "PartitionInterval" = 'daily' THEN min_date_utc
        END;

        SELECT MIN(COALESCE(newest.partition_start, aligned_min_date_utc))
        INTO range_start
        FROM pg_catalog.pg_partitioned_table pt
        JOIN pg_catalog.pg_class pc ON pc.oid = pt.partrelid
        JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace
        CROSS JOIN LATERAL (
            SELECT MAX(substring(pg_catalog.pg_get_expr(c.relpartbound, c.oid)
                                 FROM 'FROM \(''([^'']+)''\)')::TIMESTAMP)::DATE AS partition_start
            FROM pg_catalog.pg_inherits i
            JOIN pg_catalog.pg_class c ON c.oid = i.inhrelid
            WHERE i.inhparent = pt.partrelid
        ) newest
        WHERE pn.nspname = 'public'
          AND pt.partrelid = ANY(managed_tables);

        SELECT (MAX(s) + partition_interval)::DATE
        INTO range_end
        FROM generate_series(aligned_min_date_utc, max_date_utc, partition_interval) s;

        -- The partitions still to create, table by table, oldest first: each table's
        -- periods from its newest partition, or from MinDateTimeUTC for a table with
        -- none, through max_date_utc, less those whose partition exists. This one list
        -- decides both where this call's batch ends and what the loop further down
        -- creates, so the two cannot disagree.
        SELECT COALESCE(array_agg(candidate.table_name ORDER BY candidate.table_name, candidate.partition_start), '{}'),
               COALESCE(array_agg(candidate.partition_start ORDER BY candidate.table_name, candidate.partition_start), '{}')
        INTO candidate_tables, candidate_starts
        FROM (
            SELECT t.table_name, s.partition_start
            FROM (
                SELECT pc.relname::TEXT AS table_name,
                       COALESCE(MAX(substring(pg_catalog.pg_get_expr(c.relpartbound, c.oid)
                                              FROM 'FROM \(''([^'']+)''\)')::TIMESTAMP)::DATE,
                                aligned_min_date_utc) AS table_start
                FROM pg_catalog.pg_partitioned_table pt
                JOIN pg_catalog.pg_class pc ON pc.oid = pt.partrelid
                JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace
                LEFT JOIN pg_catalog.pg_inherits i ON i.inhparent = pt.partrelid
                LEFT JOIN pg_catalog.pg_class c ON c.oid = i.inhrelid
                WHERE pn.nspname = 'public'
                  AND pt.partrelid = ANY(managed_tables)
                GROUP BY pc.relname
            ) t
            CROSS JOIN LATERAL (
                SELECT generate_series(t.table_start, max_date_utc, partition_interval)::DATE AS partition_start
            ) s
            WHERE NOT EXISTS (SELECT 1 FROM pg_tables
                              WHERE schemaname = 'public'
                                AND tablename = t.table_name || '_' || to_char(s.partition_start, name_format))
        ) candidate;

        -- This call's batch: whole periods, oldest first, as many as fit within
        -- MaxPartitionsToCreate partitions across all the tables, and always the first
        -- period with any to create. The first period left out is where the batch ends.
        FOR group_start, group_size IN
            SELECT u.partition_start, count(*)
            FROM unnest(candidate_starts) AS u(partition_start)
            GROUP BY u.partition_start
            ORDER BY u.partition_start
        LOOP
            IF partitions_in_batch > 0 AND partitions_in_batch + group_size > "MaxPartitionsToCreate" THEN
                create_until := group_start;
                more_remain := TRUE;
                EXIT;
            END IF;
            partitions_in_batch := partitions_in_batch + group_size;
        END LOOP;

        -- The rows set aside below are those of this call's periods only: a row dated in
        -- a period that a later call creates stays in DEFAULT until that call.
        IF create_until IS NOT NULL THEN
            range_end := LEAST(range_end, create_until);
        END IF;

        -- The adapter's partitioned tables, each placed after every table that
        -- references it through a foreign key: ordered by the length of the longest
        -- chain of such references leading to it. UNION rather than UNION ALL, so
        -- that a cycle of foreign keys cannot multiply the rows the walk produces.
        WITH RECURSIVE foreign_keys AS (
            SELECT DISTINCT con.confrelid AS referenced, con.conrelid AS referencing
            FROM pg_catalog.pg_constraint con
            WHERE con.contype = 'f'
              AND con.conrelid <> con.confrelid
              AND con.conrelid IN (SELECT partrelid FROM pg_catalog.pg_partitioned_table)
              AND con.confrelid IN (SELECT partrelid FROM pg_catalog.pg_partitioned_table)
        ), chains AS (
            SELECT pt.partrelid AS relid, 0 AS hops
            FROM pg_catalog.pg_partitioned_table pt
            UNION
            SELECT fk.referenced, c.hops + 1
            FROM foreign_keys fk
            JOIN chains c ON c.relid = fk.referencing
            WHERE c.hops < 32
        )
        SELECT array_agg(pc.relname::TEXT ORDER BY t.hops, pc.relname)
        INTO ordered_tables
        FROM (SELECT relid, MAX(hops) AS hops FROM chains GROUP BY relid) t
        JOIN pg_catalog.pg_class pc ON pc.oid = t.relid
        JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace
        WHERE pn.nspname = 'public'
          AND t.relid = ANY(managed_tables);

        FOR table_index IN 1 .. COALESCE(array_length(ordered_tables, 1), 0) LOOP
            parent_table_stripped := ordered_tables[table_index];
            partition_name_default := parent_table_stripped || '_' || default_string;

            CONTINUE WHEN NOT EXISTS (SELECT 1 FROM pg_tables WHERE tablename = partition_name_default AND schemaname = 'public');

            -- Only a table RANGE-partitioned on a single date or timestamp column can
            -- hold rows for these periods. Any other partitioned table in public - one
            -- keyed on an expression or on a text column, say - is left exactly as this
            -- function has always left it.
            SELECT a.attname
            INTO partition_key_column
            FROM pg_catalog.pg_partitioned_table pt
            JOIN pg_catalog.pg_class c ON c.oid = pt.partrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_catalog.pg_attribute a ON a.attrelid = pt.partrelid AND a.attnum = pt.partattrs[0]
            WHERE c.relname = parent_table_stripped
              AND n.nspname = 'public'
              AND pt.partstrat = 'r'
              AND pt.partnatts = 1
              AND a.atttypid IN ('date'::regtype, 'timestamp'::regtype, 'timestamptz'::regtype);

            CONTINUE WHEN partition_key_column IS NULL;

            EXECUTE 'SELECT EXISTS (SELECT 1 FROM ' || schema_prefix || '"' || partition_name_default
                    || '" WHERE "' || partition_key_column || '" >= $1 AND "' || partition_key_column || '" < $2)'
            INTO default_has_rows
            USING range_start, range_end;

            IF default_has_rows THEN
                stash_table := 'spManagePartitions_' || parent_table_stripped;
                EXECUTE 'DROP TABLE IF EXISTS pg_temp."' || stash_table || '"';
                EXECUTE 'CREATE TEMPORARY TABLE "' || stash_table || '" (LIKE ' || schema_prefix || '"'
                        || parent_table_stripped || '") ON COMMIT DROP';
                EXECUTE 'WITH moved AS (DELETE FROM ' || schema_prefix || '"' || partition_name_default || '" d'
                        || ' WHERE d."' || partition_key_column || '" >= $1 AND d."' || partition_key_column || '" < $2'
                        || ' RETURNING d.*) INSERT INTO pg_temp."' || stash_table || '" SELECT * FROM moved'
                USING range_start, range_end;
                GET DIAGNOSTICS rows_moved = ROW_COUNT;
                stashed_tables := array_append(stashed_tables, parent_table_stripped);
                RAISE NOTICE '> Set aside % row(s) from partition % that belong in partitions about to be created.', rows_moved, partition_name_default;
            END IF;
        END LOOP;

        -- Loop through the adapter's partitioned tables.
        --
        -- The 'public' filter is required, not defensive. This function assumes
        -- every partitioned table it finds lives in 'public': it strips that
        -- prefix by text replacement below and re-qualifies the name with it
        -- again when building the CREATE TABLE statement. A partitioned table in
        -- any other schema therefore survives the strip with its schema still
        -- attached, and the statement becomes
        -- CREATE TABLE public."other.Table_yyyyMM" PARTITION OF public."other.Table",
        -- which raises an error and aborts the whole function - taking the
        -- adapter's own partition creation down with it. Since the adapter runs
        -- this on every startup, and partition management cannot be disabled,
        -- another product partitioning a table in the same database would stop
        -- the adapter maintaining its partitions at all. Only the tables this function
        -- manages are looped over (managed_tables, above).
        FOR parent_table IN
            SELECT pt.partrelid::regclass AS parent_table
            FROM pg_catalog.pg_partitioned_table pt
            JOIN pg_catalog.pg_class pc ON pc.oid = pt.partrelid
            JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace
            WHERE pn.nspname = 'public'
              AND pt.partrelid = ANY(managed_tables)
        LOOP
            -- Strip quotes and schema prefix from the parent table name.
            SELECT REPLACE(parent_table, '"', '') INTO parent_table_stripped;
            SELECT REPLACE(parent_table_stripped, schema_prefix, '') INTO parent_table_stripped;

            -- Get the owner of the parent table. Matched on name alone, this
            -- would pick an arbitrary row when another schema holds a table of
            -- the same name, so it is qualified for the same reason as above.
            -- The owner's name comes from pg_get_userbyid, not from pg_user, which
            -- lists only roles that can log in, and is quoted where it is used.
            SELECT pg_catalog.pg_get_userbyid(c.relowner)::TEXT
            INTO parent_table_owner
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relname = parent_table_stripped
              AND n.nspname = 'public';

            -- Create the table's DEFAULT partition, if it has none yet, BEFORE its other
            -- partitions. A table with no partitions yet - every table of a new
            -- database - may need several calls, and creating its DEFAULT first keeps
            -- the order the partitions are created in, and with it the names PostgreSQL
            -- gives the foreign keys that refer to them, the same whichever call reaches
            -- the table first: a new database is then the same whether its tables were
            -- created by the cumulative script or by the upgrade scripts. It also means
            -- a table never lacks its DEFAULT partition between two calls.
            partition_name_default := parent_table_stripped || '_' || default_string;

            IF NOT EXISTS (SELECT 1 FROM pg_tables WHERE tablename = partition_name_default AND schemaname = 'public') THEN
                sql_default = 'CREATE TABLE ' || schema_prefix || '"' || partition_name_default 
                              || '" PARTITION OF ' || schema_prefix || '"' || parent_table_stripped || '" DEFAULT;';
                EXECUTE sql_default;
                RAISE NOTICE '> Creating new partition: % ', sql_default;

                -- Assign ownership to match the parent table.
                sql_string = format('ALTER TABLE %s"%s" OWNER TO %I;', schema_prefix, partition_name_default, parent_table_owner);
                EXECUTE sql_string;
                RAISE NOTICE '> Assigned ownership of partition % to %', partition_name_default, parent_table_owner;
            ELSE
                RAISE NOTICE 'Partition % already exists, skipping creation.', partition_name_default;
            END IF;

			-- Create this table's partitions in this call's batch, oldest first, from the
			-- list built above: each starts at the table's newest partition, as the
			-- description above says, so that a period before it whose partition was
			-- retired is not created again, and a table with no partition yet starts at
			-- MinDateTimeUTC. The list holds only partitions that don't exist, matched by
			-- name in public, so that a like-named partition in another schema cannot make
			-- this skip a partition the adapter actually needs.
			FOR candidate_index IN 1 .. COALESCE(array_length(candidate_tables, 1), 0) LOOP
				CONTINUE WHEN candidate_tables[candidate_index] <> parent_table_stripped;
				partition_start := candidate_starts[candidate_index];
				CONTINUE WHEN create_until IS NOT NULL AND partition_start >= create_until;

				-- Set partition end date.
				partition_end := partition_start + partition_interval;

				-- Generate partition name based on interval.
				partition_name := parent_table_stripped || '_' || to_char(partition_start, name_format);

				sql_string = 'CREATE TABLE ' || schema_prefix || '"' || partition_name
							 || '" PARTITION OF ' || schema_prefix || '"' || parent_table_stripped || '" FOR VALUES FROM ('''
							 || partition_start || ''') TO (''' || partition_end || ''');';

				EXECUTE sql_string;
				partitions_created := partitions_created + 1;
				RAISE NOTICE '> Creating new partition: %. %', partition_name, sql_string;

				-- Assign ownership to match the parent table.
				sql_string = format('ALTER TABLE %s"%s" OWNER TO %I;', schema_prefix, partition_name, parent_table_owner);
				EXECUTE sql_string;
				RAISE NOTICE '> Assigned ownership of partition % to %', partition_name, parent_table_owner;
            END LOOP;

        END LOOP;

        -- A call that reports more to do must have done some, or a caller that calls
        -- until FALSE would never stop. The batch always holds at least one period, so
        -- this cannot happen; it is checked rather than assumed.
        IF more_remain AND partitions_created = 0 THEN
            RAISE EXCEPTION 'ERROR: More partitions remain to be created, but this call created none. [first period left: %]', create_until;
        END IF;

        -- File the rows set aside above into the partitions that now exist. They
        -- are inserted into the PARENT table, so that routing decides where each one
        -- lands, and a referenced table's rows go back before those of the tables
        -- that reference it.
        FOR table_index IN REVERSE COALESCE(array_length(stashed_tables, 1), 0) .. 1 LOOP
            parent_table_stripped := stashed_tables[table_index];
            stash_table := 'spManagePartitions_' || parent_table_stripped;
            EXECUTE 'INSERT INTO ' || schema_prefix || '"' || parent_table_stripped
                    || '" SELECT * FROM pg_temp."' || stash_table || '"';
            GET DIAGNOSTICS rows_moved = ROW_COUNT;
            EXECUTE 'DROP TABLE pg_temp."' || stash_table || '"';
            RAISE NOTICE '> Filed % row(s) set aside from the DEFAULT partition of % into its partitions.', rows_moved, parent_table_stripped;
        END LOOP;

        -- Log.
        end_time := CLOCK_TIMESTAMP();
        duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000;
        RAISE NOTICE 'Step 2 completed. Duration: % milliseconds', duration_string;
        start_time := end_time;
    END;

    -- ======================================================================================
    -- Log end of function execution.
    end_time := CLOCK_TIMESTAMP();
    duration_string := EXTRACT(EPOCH FROM (end_time - function_start_time)) * 1000 || ' milliseconds';
    RAISE NOTICE 'Function ''%'' executed successfully. Total Duration: %', function_name, duration_string;
    IF more_remain THEN
        RAISE NOTICE 'Created % partition(s); more remain, from %. Call this function again, in a new transaction, until it returns false.', partitions_created, create_until;
    ELSE
        RAISE NOTICE 'Created % partition(s); none remain.', partitions_created;
    END IF;
    RETURN more_remain;
END;
$BODY$;

ALTER FUNCTION public."spManagePartitions"(timestamp without time zone, text, integer)
    OWNER TO geotabadapter_client;

GRANT EXECUTE ON FUNCTION public."spManagePartitions"(timestamp without time zone, text, integer) TO geotabadapter_client;

REVOKE ALL ON FUNCTION public."spManagePartitions"(timestamp without time zone, text, integer) FROM PUBLIC;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Trips2 function (change 5): it matches a trip on DeviceId + Start
-- whatever its stored EntityStatus, and sets EntityStatus from DeletedDateTime, 0
-- (Deleted) when the trip has been deleted in MyGeotab, otherwise 1 (Active); a tie of
-- RecordLastChangedUtc goes to the record staged later. This definition is kept
-- identical to the last one in PG_CumulativeSchemaCreation.sql, which is what a new
-- installation executes.
CREATE OR REPLACE FUNCTION public."spMerge_stg_Trips2"(
	)
    RETURNS void
    LANGUAGE 'plpgsql'
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--	 Upserts records from the stg_Trips2 staging table to the Trips2 table and then
--	 truncates the staging table. A Trip is matched on DeviceId + Start, whatever its
--	 stored EntityStatus, and its EntityStatus is set from DeletedDateTime: 0 (Deleted)
--	 when the Trip has been deleted in MyGeotab, otherwise 1 (Active).
--
-- Notes:
--   - No transaction used as application should manage the transaction.
--   - The staged Trips are merged one Trips2 partition period (month, week or day, as
--     recorded in DBPartitionInfo2) at a time, with that period's bounds passed as
--     literals. Under the partitions spManagePartitions creates, only the partitions
--     holding staged Trips are then scanned and locked.
-- ==========================================================================================
DECLARE
    partition_unit text;
    period_start public."Trips2"."Start"%TYPE;
    period_start_literal text;
    period_end_literal text;
    period_end_operator text;
BEGIN
    -- De-duplicate staging table by selecting the latest record per natural key (DeviceId, Start).
	-- Uses DISTINCT ON to keep only the latest record per DeviceId + Start.
	-- Of two staged records with the same RecordLastChangedUtc, the one staged later (higher
	-- "id") is kept: staging rows are written in feed order, and the identity numbers them in
	-- that order.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
	SELECT DISTINCT ON ("DeviceId", "Start") *
	FROM public."stg_Trips2"
	ORDER BY "DeviceId", "Start", "RecordLastChangedUtc" DESC, "id" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("DeviceId", "Start");
    -- Each partition period below reads its own staged Trips by Start.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("Start");

    -- EntityStatus is derived from DeletedDateTime, not taken from staging.
    UPDATE "TMP_DeduplicatedStaging"
    SET "EntityStatus" = CASE WHEN "DeletedDateTime" IS NULL THEN 1 ELSE 0 END
    WHERE "EntityStatus" IS DISTINCT FROM CASE WHEN "DeletedDateTime" IS NULL THEN 1 ELSE 0 END;
    ANALYZE "TMP_DeduplicatedStaging" ("DeviceId", "Start", "EntityStatus");

    -- The partition period. The partitions spManagePartitions creates start at the beginning
    -- of a month, a week (Monday) or a day, so each period below falls within one of them.
    -- Under any other partitioning a period may span several partitions; the result is the
    -- same. If no interval is recorded, a day is used: it is correct for any interval.
    SELECT CASE "InitialPartitionInterval"
               WHEN 'monthly' THEN 'month'
               WHEN 'weekly' THEN 'week'
               ELSE 'day'
           END
    INTO partition_unit
    FROM public."DBPartitionInfo2"
    ORDER BY "RecordCreationTimeUtc"
    LIMIT 1;
    partition_unit := COALESCE(partition_unit, 'day');

    FOR period_start IN
        SELECT DISTINCT date_trunc(partition_unit, "Start")
        FROM "TMP_DeduplicatedStaging"
        ORDER BY 1
    LOOP
        IF isfinite(period_start) THEN
            period_start_literal := to_char(period_start, 'YYYY-MM-DD HH24:MI:SS.US');
            period_end_literal := to_char(period_start + ('1 ' || partition_unit)::interval, 'YYYY-MM-DD HH24:MI:SS.US');
            period_end_operator := '<';
        ELSE
            -- A Start of -infinity or infinity is a period of its own.
            period_start_literal := period_start::text;
            period_end_literal := period_start_literal;
            period_end_operator := '<=';
        END IF;

        -- Update existing Trips. One row per Trip is updated: the row that already has the
        -- derived EntityStatus or, if none has, the Trip's newest row. The unique key allows
        -- one row per DeviceId + Start + EntityStatus, so a Trip with two rows (possible after
        -- a hand-made change) never has two rows updated or a status that another row has.
        EXECUTE format($sql$
        UPDATE public."Trips2" AS d
        SET
            -- "id" is database-generated on insert.
            -- "GeotabId" is NOT a unique identifier for a Trip and each update
            -- for a Trip will have a different "GeotabId".
            -- "DeviceId" and "Start" excluded since they are the key for matching.
            "GeotabId" = s."GeotabId",
            "AfterHoursDistance" = s."AfterHoursDistance",
            "AfterHoursDrivingDurationTicks" = s."AfterHoursDrivingDurationTicks",
            "AfterHoursEnd" = s."AfterHoursEnd",
            "AfterHoursStart" = s."AfterHoursStart",
            "AfterHoursStopDurationTicks" = s."AfterHoursStopDurationTicks",
            "AverageSpeed" = s."AverageSpeed",
            "DeletedDateTime" = s."DeletedDateTime",
            "Distance" = s."Distance",
            "DriverId" = s."DriverId",
            "DrivingDurationTicks" = s."DrivingDurationTicks",
            "EngineHours" = s."EngineHours",
            "IdlingDurationTicks" = s."IdlingDurationTicks",
            "MaximumSpeed" = s."MaximumSpeed",
            "NextTripStart" = s."NextTripStart",
            "Odometer" = s."Odometer",
            "SpeedRange1" = s."SpeedRange1",
            "SpeedRange1DurationTicks" = s."SpeedRange1DurationTicks",
            "SpeedRange2" = s."SpeedRange2",
            "SpeedRange2DurationTicks" = s."SpeedRange2DurationTicks",
            "SpeedRange3" = s."SpeedRange3",
            "SpeedRange3DurationTicks" = s."SpeedRange3DurationTicks",
            "Stop" = s."Stop",
            "StopDurationTicks" = s."StopDurationTicks",
            "StopPointX" = s."StopPointX",
            "StopPointY" = s."StopPointY",
            "WorkDistance" = s."WorkDistance",
            "WorkDrivingDurationTicks" = s."WorkDrivingDurationTicks",
            "WorkStopDurationTicks" = s."WorkStopDurationTicks",
            "EntityStatus" = s."EntityStatus",
            "RecordLastChangedUtc" = s."RecordLastChangedUtc"
        FROM (
            SELECT DISTINCT ON (st."DeviceId", st."Start") st.*, t."id" AS "TargetId"
            FROM "TMP_DeduplicatedStaging" st
            JOIN public."Trips2" t
                ON t."DeviceId" = st."DeviceId"
                AND t."Start" = st."Start"
                AND t."Start" >= %1$L::timestamp without time zone
                AND t."Start" %3$s %2$L::timestamp without time zone
            WHERE st."Start" >= %1$L::timestamp without time zone
                AND st."Start" %3$s %2$L::timestamp without time zone
            ORDER BY st."DeviceId", st."Start", (t."EntityStatus" = st."EntityStatus") DESC, t."id" DESC
        ) AS s
        WHERE d."id" = s."TargetId"
            AND d."Start" = s."Start"
            AND d."Start" >= %1$L::timestamp without time zone
            AND d."Start" %3$s %2$L::timestamp without time zone
            AND (
                d."GeotabId" IS DISTINCT FROM s."GeotabId"
                OR d."AfterHoursDistance" IS DISTINCT FROM s."AfterHoursDistance"
                OR d."AfterHoursDrivingDurationTicks" IS DISTINCT FROM s."AfterHoursDrivingDurationTicks"
                OR d."AfterHoursEnd" IS DISTINCT FROM s."AfterHoursEnd"
                OR d."AfterHoursStart" IS DISTINCT FROM s."AfterHoursStart"
                OR d."AfterHoursStopDurationTicks" IS DISTINCT FROM s."AfterHoursStopDurationTicks"
                OR d."AverageSpeed" IS DISTINCT FROM s."AverageSpeed"
                OR d."DeletedDateTime" IS DISTINCT FROM s."DeletedDateTime"
                OR d."Distance" IS DISTINCT FROM s."Distance"
                OR d."DriverId" IS DISTINCT FROM s."DriverId"
                OR d."DrivingDurationTicks" IS DISTINCT FROM s."DrivingDurationTicks"
                OR d."EngineHours" IS DISTINCT FROM s."EngineHours"
                OR d."IdlingDurationTicks" IS DISTINCT FROM s."IdlingDurationTicks"
                OR d."MaximumSpeed" IS DISTINCT FROM s."MaximumSpeed"
                OR d."NextTripStart" IS DISTINCT FROM s."NextTripStart"
                OR d."Odometer" IS DISTINCT FROM s."Odometer"
                OR d."SpeedRange1" IS DISTINCT FROM s."SpeedRange1"
                OR d."SpeedRange1DurationTicks" IS DISTINCT FROM s."SpeedRange1DurationTicks"
                OR d."SpeedRange2" IS DISTINCT FROM s."SpeedRange2"
                OR d."SpeedRange2DurationTicks" IS DISTINCT FROM s."SpeedRange2DurationTicks"
                OR d."SpeedRange3" IS DISTINCT FROM s."SpeedRange3"
                OR d."SpeedRange3DurationTicks" IS DISTINCT FROM s."SpeedRange3DurationTicks"
                OR d."Stop" IS DISTINCT FROM s."Stop"
                OR d."StopDurationTicks" IS DISTINCT FROM s."StopDurationTicks"
                OR d."StopPointX" IS DISTINCT FROM s."StopPointX"
                OR d."StopPointY" IS DISTINCT FROM s."StopPointY"
                OR d."WorkDistance" IS DISTINCT FROM s."WorkDistance"
                OR d."WorkDrivingDurationTicks" IS DISTINCT FROM s."WorkDrivingDurationTicks"
                OR d."WorkStopDurationTicks" IS DISTINCT FROM s."WorkStopDurationTicks"
                OR d."EntityStatus" IS DISTINCT FROM s."EntityStatus"
                -- RecordLastChangedUtc not evaluated as it should never match.
            )
        $sql$, period_start_literal, period_end_literal, period_end_operator);

        -- Insert new Trips. A staged Trip that is already stored has, after the update above, a row
        -- with its DeviceId, Start and derived EntityStatus, so the unique key skips it (and uses up
        -- an id from the sequence, as the upsert before 5.3.0.0 did). Not a NOT EXISTS on Trips2: on
        -- statistics that say the partition is empty, as they do after a clear once autovacuum has
        -- removed the deleted rows, PostgreSQL 14 and later planned that as a scan of the partition
        -- for every staged Trip, reading every page the statement had written so far.
        EXECUTE format($sql$
        INSERT INTO public."Trips2" (
            "GeotabId",
            "AfterHoursDistance",
            "AfterHoursDrivingDurationTicks",
            "AfterHoursEnd",
            "AfterHoursStart",
            "AfterHoursStopDurationTicks",
            "AverageSpeed",
            "DeletedDateTime",
            "DeviceId",
            "Distance",
            "DriverId",
            "DrivingDurationTicks",
            "EngineHours",
            "IdlingDurationTicks",
            "MaximumSpeed",
            "NextTripStart",
            "Odometer",
            "SpeedRange1",
            "SpeedRange1DurationTicks",
            "SpeedRange2",
            "SpeedRange2DurationTicks",
            "SpeedRange3",
            "SpeedRange3DurationTicks",
            "Start",
            "Stop",
            "StopDurationTicks",
            "StopPointX",
            "StopPointY",
            "WorkDistance",
            "WorkDrivingDurationTicks",
            "WorkStopDurationTicks",
            "EntityStatus",
            "RecordLastChangedUtc"
        )
        SELECT
            s."GeotabId",
            s."AfterHoursDistance",
            s."AfterHoursDrivingDurationTicks",
            s."AfterHoursEnd",
            s."AfterHoursStart",
            s."AfterHoursStopDurationTicks",
            s."AverageSpeed",
            s."DeletedDateTime",
            s."DeviceId",
            s."Distance",
            s."DriverId",
            s."DrivingDurationTicks",
            s."EngineHours",
            s."IdlingDurationTicks",
            s."MaximumSpeed",
            s."NextTripStart",
            s."Odometer",
            s."SpeedRange1",
            s."SpeedRange1DurationTicks",
            s."SpeedRange2",
            s."SpeedRange2DurationTicks",
            s."SpeedRange3",
            s."SpeedRange3DurationTicks",
            s."Start",
            s."Stop",
            s."StopDurationTicks",
            s."StopPointX",
            s."StopPointY",
            s."WorkDistance",
            s."WorkDrivingDurationTicks",
            s."WorkStopDurationTicks",
            s."EntityStatus",
            s."RecordLastChangedUtc"
        FROM "TMP_DeduplicatedStaging" s
        WHERE s."Start" >= %1$L::timestamp without time zone
            AND s."Start" %3$s %2$L::timestamp without time zone
        ON CONFLICT ("DeviceId", "Start", "EntityStatus") DO NOTHING
        $sql$, period_start_literal, period_end_literal, period_end_operator);
    END LOOP;

    -- Clear staging table.
    TRUNCATE TABLE public."stg_Trips2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_Trips2"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_Trips2"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_Trips2"() FROM PUBLIC;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Add IX_DiagnosticIds2_GeotabId (change 6), as PG_CumulativeSchemaCreation.sql creates
-- it, so that a lookup of a Diagnostic by GeotabId uses an index rather than reading the
-- whole table.
CREATE INDEX IF NOT EXISTS "IX_DiagnosticIds2_GeotabId" ON public."DiagnosticIds2" USING btree ("GeotabId") INCLUDE ("GeotabGUIDString");
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Keep each exception event's rule GeotabId, and fill in its RuleId once the rule
-- reaches Rules2 (change 10): the column, the pending-rules table and the partial
-- index, then the two functions, kept identical to their definitions in
-- PG_CumulativeSchemaCreation.sql. Adding the column and building the index lock every
-- ExceptionEvents2 partition until the script commits. The merge also finds moved
-- records through keys_ExceptionEvents2, which change 9 creates below.
ALTER TABLE public."ExceptionEvents2" ADD COLUMN IF NOT EXISTS "RuleGeotabId" character varying(50);

CREATE TABLE IF NOT EXISTS public."ExceptionEvents2PendingRules" (
    "RuleGeotabId" character varying(50) NOT NULL,
    "ActiveFromDay" date NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);

ALTER TABLE public."ExceptionEvents2PendingRules" OWNER TO geotabadapter_client;
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_constraint WHERE conrelid = 'public."ExceptionEvents2PendingRules"'::regclass AND conname = 'PK_ExceptionEvents2PendingRules') THEN
        ALTER TABLE ONLY public."ExceptionEvents2PendingRules" ADD CONSTRAINT "PK_ExceptionEvents2PendingRules" PRIMARY KEY ("RuleGeotabId", "ActiveFromDay");
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS "IX_ExceptionEvents2_RuleGeotabId_Filtered" ON public."ExceptionEvents2" USING btree ("RuleGeotabId") WHERE (("RuleId" IS NULL) AND ("RuleGeotabId" IS NOT NULL));

CREATE OR REPLACE FUNCTION public."spMerge_stg_ExceptionEvents2"() RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description:
--  Upserts records from the stg_ExceptionEvents2 staging table to the ExceptionEvents2
--  table and then truncates the staging table. Handles changes to ActiveFrom
--  (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--  - Uses a multi-step process (DELETE movers + MERGE) within a transaction.
--  - Finds movers through keys_ExceptionEvents2, which holds the current ActiveFrom
--    of every record, so that a batch reads only the partitions it writes to.
--  - Keeps each event's rule GeotabId in "RuleGeotabId". The rule of an event that is
--    not in Rules2 yet is recorded, with the day of the event's "ActiveFrom", in
--    ExceptionEvents2PendingRules; spResolveExceptionEvents2RuleIds fills in those
--    events' "RuleId" once the rule reaches Rules2.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless keys_ExceptionEvents2 is being maintained.
    PERFORM public."fnKeys_AssertMaintained"('ExceptionEvents2');

	-- Create temporary table to store the IDs and old ActiveFrom values of any records
	-- where ActiveFrom has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "ActiveFrom" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "ActiveFrom")
    );

    -- De-duplicate staging table by selecting the latest record per "id".
    -- Uses DISTINCT ON to keep only the latest record per "id", ordering by "RecordLastChangedUtc" descending. 
	-- Also retrieve "RuleId" by using the "RuleGeotabId" to find the corresponding "id" in the Rules2 table.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON (s."id") *
    FROM (
        SELECT
            stg.*,
            r.id AS "LookedUpRuleId"
        FROM public."stg_ExceptionEvents2" stg
        LEFT JOIN public."Rules2" r 
			ON stg."RuleGeotabId" = r."GeotabId"
    ) s
    ORDER BY s.id, s."RecordLastChangedUtc" DESC;

    -- Add necessary indexes to the temporary table
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id"); -- For identifying movers
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("ActiveFrom", "id"); -- For INSERT ON CONFLICT
    ANALYZE "TMP_DeduplicatedStaging";

	-- Identify records where ActiveFrom has changed, with their old ActiveFrom.
    INSERT INTO "TMP_MovedRecordIds" ("id", "ActiveFrom")
    SELECT s."id", k."ActiveFrom"
    FROM "TMP_DeduplicatedStaging" s
    JOIN public."keys_ExceptionEvents2" k ON k."id" = s."id"
    WHERE s."ActiveFrom" <> k."ActiveFrom";

    -- Delete the old versions of these "mover" records from the target table, by
    -- their full primary key, so that only their old partitions are read.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";
        DELETE FROM public."ExceptionEvents2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."ActiveFrom" = m."ActiveFrom" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- "Movers" will be inserted because their old versions were deleted.
    -- Existing records (non-movers) with matching ("ActiveFrom", "id") will be updated if data changed.
    -- Entirely new records will be inserted.	
    INSERT INTO public."ExceptionEvents2" AS d (
        "id", 
		"GeotabId", 
		"ActiveFrom", 
		"ActiveTo", 
		"DeviceId", 
		"Distance",
        "DriverId", 
		"DurationTicks", 
		"LastModifiedDateTime", 
		"RuleId", 
		"RuleGeotabId",
		"State",
        "Version", 
		"RecordLastChangedUtc"
    )
    SELECT
        s."id", 
		s."GeotabId", 
		s."ActiveFrom", 
		s."ActiveTo", 
		s."DeviceId", 
		s."Distance",
        s."DriverId", 
		s."DurationTicks", 
		s."LastModifiedDateTime", 
		s."LookedUpRuleId", -- s."LookedUpRuleId" from the temp table is used for the target "RuleId".
		s."RuleGeotabId",
        s."State", 
		s."Version", 
		s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("ActiveFrom", "id") -- Conflict on the full Primary Key of ExceptionEvents2
    DO UPDATE SET
		-- "ActiveFrom" and "id" excluded since they are subject of ON CONFLICT.	
        "GeotabId" = EXCLUDED."GeotabId",
        "ActiveTo" = EXCLUDED."ActiveTo",
        "DeviceId" = EXCLUDED."DeviceId",
        "Distance" = EXCLUDED."Distance",
        "DriverId" = EXCLUDED."DriverId",
        "DurationTicks" = EXCLUDED."DurationTicks",
        "LastModifiedDateTime" = EXCLUDED."LastModifiedDateTime",
        "RuleId" = EXCLUDED."RuleId", -- EXCLUDED.RuleId refers to the value attempted to be inserted, which is LookedUpRuleId.
        "RuleGeotabId" = EXCLUDED."RuleGeotabId",
        "State" = EXCLUDED."State",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
        OR d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo"
        OR d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId"
        OR d."Distance" IS DISTINCT FROM EXCLUDED."Distance"
        OR d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId"
        OR d."DurationTicks" IS DISTINCT FROM EXCLUDED."DurationTicks"
        OR d."LastModifiedDateTime" IS DISTINCT FROM EXCLUDED."LastModifiedDateTime"
        OR d."RuleId" IS DISTINCT FROM EXCLUDED."RuleId" -- Compares target's RuleId with the new LookedUpRuleId.
        OR d."RuleGeotabId" IS DISTINCT FROM EXCLUDED."RuleGeotabId"
        OR d."State" IS DISTINCT FROM EXCLUDED."State"
        OR d."Version" IS DISTINCT FROM EXCLUDED."Version";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Record each rule and day of "ActiveFrom" of the staged events whose rule is not in
    -- Rules2 yet, so that spResolveExceptionEvents2RuleIds can fill in those events'
    -- "RuleId" once RuleProcessor2 writes the rule.
    INSERT INTO public."ExceptionEvents2PendingRules" AS p (
        "RuleGeotabId",
        "ActiveFromDay",
        "RecordLastChangedUtc"
    )
    SELECT
        s."RuleGeotabId",
        s."ActiveFrom"::date,
        MAX(s."RecordLastChangedUtc")
    FROM "TMP_DeduplicatedStaging" s
    WHERE s."LookedUpRuleId" IS NULL
    GROUP BY s."RuleGeotabId", s."ActiveFrom"::date
    ON CONFLICT ("RuleGeotabId", "ActiveFromDay") DO UPDATE SET
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc";

    -- Clear staging table.
    TRUNCATE TABLE public."stg_ExceptionEvents2";

    -- Drop temporary tables.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";

EXCEPTION
    WHEN OTHERS THEN
        -- Ensure temporary table cleanup on error.
        DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
        DROP TABLE IF EXISTS "TMP_MovedRecordIds";
        -- Rethrow the error.
        RAISE;
END;
$$;

ALTER FUNCTION public."spMerge_stg_ExceptionEvents2"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_ExceptionEvents2"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_ExceptionEvents2"() FROM PUBLIC;

CREATE OR REPLACE FUNCTION public."spResolveExceptionEvents2RuleIds"("RecordLastChangedUtc" timestamp without time zone) RETURNS TABLE("ResolvedCount" bigint, "ActiveFromMin" timestamp without time zone, "ActiveFromMax" timestamp without time zone)
    LANGUAGE plpgsql
    AS $_$
-- ==========================================================================================
-- Description:
--  Fills in the "RuleId" of ExceptionEvents2 rows that were merged before their rule
--  reached Rules2. spMerge_stg_ExceptionEvents2 keeps each row's rule GeotabId in
--  "RuleGeotabId" and records, in ExceptionEvents2PendingRules, each rule and day of
--  "ActiveFrom" that has such rows. For each pending day whose rule is now in Rules2,
--  newest day first, this function sets "RuleId", and "RecordLastChangedUtc" to the value
--  given, on the rule's rows of that day that have no "RuleId" yet, and removes the
--  pending day once it is done.
--
-- Notes:
--  - Bounded per call: at most max_rows rows and max_days pending days, so that a call
--    never works on, or locks, more than a few days of ExceptionEvents2. The next calls
--    carry on with what is left.
--  - A pending day is recorded only for a day that had such rows, so a call never walks
--    through empty days. Newest day first: recent exceptions are filled in first, and a
--    rule with a long history waits behind no older day.
--  - The days are found once per call: the pending days of rules that never reach Rules2
--    stay in the table, one per day.
--  - The adapter calls it right after spMerge_stg_ExceptionEvents2, in the same
--    transaction, with the latest "RecordLastChangedUtc" of the batch it merged.
--  - Returns one row: the number of rows updated, and the lowest and highest
--    "ActiveFrom" among them (NULL when none).
-- ==========================================================================================
DECLARE
    max_rows CONSTANT integer := 10000;
    max_days CONSTANT integer := 7;
    stamp timestamp without time zone := "RecordLastChangedUtc";
    rows_left integer := max_rows;
    pending record;
    day_start timestamp without time zone;
    day_last timestamp without time zone;
    updated_count integer;
    updated_min timestamp without time zone;
    updated_max timestamp without time zone;
    resolved_count bigint := 0;
    resolved_min timestamp without time zone;
    resolved_max timestamp without time zone;
BEGIN
    -- The newest pending days whose rule is now in Rules2.
    FOR pending IN
        SELECT p."RuleGeotabId" AS rule_geotab_id, r.id AS rule_id, p."ActiveFromDay" AS active_from_day
        FROM public."ExceptionEvents2PendingRules" p
        JOIN public."Rules2" r ON r."GeotabId" = p."RuleGeotabId"
        ORDER BY p."ActiveFromDay" DESC, p."RuleGeotabId"
        LIMIT max_days
    LOOP
        EXIT WHEN rows_left <= 0;

        -- The day's first and last timestamp values. The last is 1 microsecond before the
        -- next day, except on the last day a timestamp holds, which has no next day, and on
        -- 'infinity' and '-infinity', which are a day of one value.
        day_start := pending.active_from_day::timestamp without time zone;
        IF NOT isfinite(pending.active_from_day) THEN
            day_last := day_start;
        ELSIF pending.active_from_day < date '294276-12-31' THEN
            day_last := (pending.active_from_day + 1)::timestamp without time zone - interval '1 microsecond';
        ELSE
            day_last := timestamp '294276-12-31 23:59:59.999999';
        END IF;

        -- EXECUTE plans the update with the day's bounds as values, so that only the
        -- day's partitions are planned and locked. A static statement here would get a
        -- generic plan from a session's sixth call on, which plans and locks every
        -- partition of ExceptionEvents2 and every index of each.
        EXECUTE $sql$
            WITH updated AS (
                UPDATE public."ExceptionEvents2" AS d
                SET "RuleId" = $1, "RecordLastChangedUtc" = $2
                WHERE d."ActiveFrom" >= $4 AND d."ActiveFrom" <= $5
                  AND (d."ActiveFrom", d.id) IN (
                      SELECT e."ActiveFrom", e.id
                      FROM public."ExceptionEvents2" AS e
                      WHERE e."RuleId" IS NULL AND e."RuleGeotabId" IS NOT NULL AND e."RuleGeotabId" = $3
                        AND e."ActiveFrom" >= $4 AND e."ActiveFrom" <= $5
                      LIMIT $6)
                RETURNING d."ActiveFrom")
            SELECT COUNT(*)::integer, MIN("ActiveFrom"), MAX("ActiveFrom") FROM updated
        $sql$
        INTO updated_count, updated_min, updated_max
        USING pending.rule_id, stamp, pending.rule_geotab_id, day_start, day_last, rows_left;

        rows_left := rows_left - updated_count;
        IF updated_count > 0 THEN
            resolved_count := resolved_count + updated_count;
            resolved_min := LEAST(resolved_min, updated_min);
            resolved_max := GREATEST(resolved_max, updated_max);
        END IF;

        -- A day that gave fewer rows than were allowed is done. Otherwise the next call
        -- carries on with the same day.
        IF rows_left > 0 THEN
            DELETE FROM public."ExceptionEvents2PendingRules" AS p
            WHERE p."RuleGeotabId" = pending.rule_geotab_id
              AND p."ActiveFromDay" = pending.active_from_day;
        END IF;
    END LOOP;

    RETURN QUERY SELECT resolved_count, resolved_min, resolved_max;
END;
$_$;

ALTER FUNCTION public."spResolveExceptionEvents2RuleIds"("RecordLastChangedUtc" timestamp without time zone) OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spResolveExceptionEvents2RuleIds"("RecordLastChangedUtc" timestamp without time zone) TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spResolveExceptionEvents2RuleIds"("RecordLastChangedUtc" timestamp without time zone) FROM PUBLIC;

-- Stop, and roll everything back, unless every part of this change is in place.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'ExceptionEvents2' AND column_name = 'RuleGeotabId')
       OR NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'ExceptionEvents2PendingRules' AND column_name = 'ActiveFromDay')
       OR to_regclass('public."IX_ExceptionEvents2_RuleGeotabId_Filtered"') IS NULL
       OR NOT EXISTS (SELECT 1 FROM pg_catalog.pg_proc WHERE oid = 'public."spMerge_stg_ExceptionEvents2"()'::regprocedure
                      AND prosrc LIKE '%' || 'INSERT INTO public."ExceptionEvents2PendingRules" AS p (' || '%')
       OR to_regprocedure('public."spResolveExceptionEvents2RuleIds"(timestamp without time zone)') IS NULL THEN
        RAISE EXCEPTION 'ERROR: The ExceptionEvents2 RuleGeotabId change was not completed. Nothing has been changed; fix the cause and run this script again.';
    END IF;
    INSERT INTO "TMP_UpgradeChecksPassed" VALUES ('ExceptionEvents2 RuleGeotabId');
END $$;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update the spFaultData2WithLagLeadLongLatBatch and spStatusData2WithLagLeadLongLatBatch
-- functions (change 11). These definitions are kept identical to the last ones in
-- PG_CumulativeSchemaCreation.sql, which is what a new installation executes.
CREATE OR REPLACE FUNCTION public."spFaultData2WithLagLeadLongLatBatch"("MaxDaysPerBatch" integer, "MaxBatchSize" integer, "BufferMinutes" integer) RETURNS TABLE(id bigint, "GeotabId" character varying, "FaultDataDateTime" timestamp without time zone, "DeviceId" bigint, "LagDateTime" timestamp without time zone, "LagLatitude" double precision, "LagLongitude" double precision, "LagSpeed" real, "LeadDateTime" timestamp without time zone, "LeadLatitude" double precision, "LeadLongitude" double precision, "LogRecords2MinDateTime" timestamp without time zone, "LogRecords2MaxDateTime" timestamp without time zone, "DeviceLogRecords2MinDateTime" timestamp without time zone, "DeviceLogRecords2MaxDateTime" timestamp without time zone)
    LANGUAGE plpgsql
    AS $$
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
--		MaxDaysPerBatch: The maximum number of days over which unprocessed FaultData records 
--			in a batch can span.
--		MaxBatchSize: The maximum number of unprocessed FaultData records to retrieve for 
--			interpolation per batch.
--		BufferMinutes: When getting the DateTime range of a batch of unprocessed FaultData 
--			records, this buffer is applied to either end of the DateTime range when 
--			selecting LogRecords to use for interpolation such that lag LogRecords can be 
--			obtained for records that are "early" in the batch and lead LogRecords can be 
--			obtained for records that are "late" in the batch.
-- ==========================================================================================
DECLARE
	-- Constants:
	min_allowed_max_days_per_batch INTEGER := 1;
	max_allowed_max_days_per_batch INTEGER := 10;
	min_allowed_max_batch_size INTEGER := 10000;
	max_allowed_max_batch_size INTEGER := 500000;
	min_allowed_buffer_minutes INTEGER := 10;
	max_allowed_buffer_minutes INTEGER := 1440;
	
    -- The maximum number of days that can be spanned in a batch.
    max_days_per_batch INTEGER := "MaxDaysPerBatch";
    -- The maximum number of records to return.
    max_batch_size INTEGER := "MaxBatchSize";
    -- Buffer period, in minutes, for fetching encompassing values.
    buffer_minutes INTEGER := "BufferMinutes";

    -- Variables
	default_datetime TIMESTAMP WITHOUT TIME ZONE := '1900-01-01'::TIMESTAMP WITHOUT TIME ZONE;
    faultdata2_primary_partition_max_datetime TIMESTAMP WITHOUT TIME ZONE;
    logrecords2_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    logrecords2_max_datetime TIMESTAMP WITHOUT TIME ZONE;
    function_name TEXT := 'spFaultData2WithLagLeadLongLatBatch';
    unprocessed_faultdata_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    unprocessed_faultdata_max_allowed_datetime TIMESTAMP WITHOUT TIME ZONE;
    unprocessed_faultdata2_batch_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    unprocessed_faultdata2_batch_max_datetime TIMESTAMP WITHOUT TIME ZONE;		
    buffered_unprocessed_faultdata2_batch_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    buffered_unprocessed_faultdata2_batch_max_datetime TIMESTAMP WITHOUT TIME ZONE;			
    function_start_time TIMESTAMP;
    start_time TIMESTAMP;
    end_time TIMESTAMP;
    start_time_string TEXT;
    duration_string TEXT;
    record_count INTEGER;
BEGIN
	-- ======================================================================================
    -- Log start of stored procedure execution.
    function_start_time := CLOCK_TIMESTAMP();
    start_time := CLOCK_TIMESTAMP();
    start_time_string := TO_CHAR(start_time, 'YYYY-MM-DD HH24:MI:SS');
    RAISE NOTICE 'Executing function ''%'' Start: %', function_name, start_time_string;
    RAISE NOTICE '> max_days_per_batch: %', max_days_per_batch;
    RAISE NOTICE '> max_batch_size: %', max_batch_size;
    RAISE NOTICE '> buffer_minutes: %', buffer_minutes;
	
	-- ======================================================================================
    -- STEP 1: Validate input parameter values.
	RAISE NOTICE 'Step 1 [Validating input parameter values]...';
	
	-- MaxDaysPerBatch
	IF max_days_per_batch < min_allowed_max_days_per_batch OR max_days_per_batch > max_allowed_max_days_per_batch THEN
		RAISE EXCEPTION 'ERROR: MaxDaysPerBatch (%) is out of the allowed range [%, %].', 
			max_days_per_batch, min_allowed_max_days_per_batch, max_allowed_max_days_per_batch;
	END IF;

	-- MaxBatchSize
	IF max_batch_size < min_allowed_max_batch_size OR max_batch_size > max_allowed_max_batch_size THEN
		RAISE EXCEPTION 'ERROR: MaxBatchSize (%) is out of the allowed range [%, %].', 
			max_batch_size, min_allowed_max_batch_size, max_allowed_max_batch_size;
	END IF;

	-- BufferMinutes
	IF buffer_minutes < min_allowed_buffer_minutes OR buffer_minutes > max_allowed_buffer_minutes THEN
		RAISE EXCEPTION 'ERROR: BufferMinutes (%) is out of the allowed range [%, %].', 
			buffer_minutes, min_allowed_buffer_minutes, max_allowed_buffer_minutes;
	END IF;	
	
	-- Log
    end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds'; 
    RAISE NOTICE 'STEP 1 completed. Duration: %', duration_string;
    start_time := end_time;

	-- ======================================================================================
    -- STEP 2: Get the max DateTime value from the EARLIEST partition in the FaultData2 table.
	SELECT MAX(fd."DateTime") 
	INTO faultdata2_primary_partition_max_datetime
	FROM public."FaultDataLocations2_default" fd;
	
	-- If no data is found, set a default value
	IF faultdata2_primary_partition_max_datetime IS NULL THEN
	    faultdata2_primary_partition_max_datetime := default_datetime;
	END IF;
	
	-- Log the duration and the retrieved value (using RAISE NOTICE for logging)
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000;
	RAISE NOTICE 'STEP 2 Duration: % milliseconds', duration_string;
	RAISE NOTICE '> faultdata2_primary_partition_max_datetime: %', faultdata2_primary_partition_max_datetime;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 3:
	-- Get min and max DateTime values by Device for unprocessed FaultDataLocations2
	-- records. Also get each such Device's first and last LogRecords2 DateTime from the
	-- earliest of those unprocessed DateTimes on. Do this ONLY for Devices that have both
	-- FaultData and LogRecords. Exclude data from the EARLIEST partition.
	-- Each Device's first and last LogRecords2 DateTime is found by two lookups on
	-- IX_LogRecords2_DeviceId_DateTime, rather than by aggregating every LogRecords2 record
	-- from that earliest DateTime on. CROSS JOIN LATERAL leaves out a Device with none.
	DROP TABLE IF EXISTS "TMP_DeviceDataMinMaxDateTimes";

	-- Create and populate the temporary table
	CREATE TEMP TABLE "TMP_DeviceDataMinMaxDateTimes" AS
	WITH FaultDataMinMax AS (
	    SELECT fdl."DeviceId",
	           MIN(fdl."DateTime") AS "DeviceFaultData2MinDateTime",
	           MAX(fdl."DateTime") AS "DeviceFaultData2MaxDateTime"
	    FROM public."FaultDataLocations2" fdl
	    WHERE fdl."DateTime" > faultdata2_primary_partition_max_datetime
	      AND fdl."LongLatProcessed" = false
	    GROUP BY fdl."DeviceId"
	),
	LowerBound AS (
	    SELECT MIN("DeviceFaultData2MinDateTime") AS "MinDateTime" FROM FaultDataMinMax
	)
	SELECT fd."DeviceId",
	       fd."DeviceFaultData2MinDateTime",
	       fd."DeviceFaultData2MaxDateTime",
	       lrmin."DateTime" AS "DeviceLogRecords2MinDateTime",
	       lrmax."DateTime" AS "DeviceLogRecords2MaxDateTime"
	FROM FaultDataMinMax fd
	CROSS JOIN LowerBound b
	CROSS JOIN LATERAL (
	    SELECT lr."DateTime"
	    FROM public."LogRecords2" lr
	    WHERE lr."DeviceId" = fd."DeviceId"
	      AND lr."DateTime" >= b."MinDateTime"
	    ORDER BY lr."DateTime" ASC
	    LIMIT 1
	) lrmin
	CROSS JOIN LATERAL (
	    SELECT lr."DateTime"
	    FROM public."LogRecords2" lr
	    WHERE lr."DeviceId" = fd."DeviceId"
	      AND lr."DateTime" >= b."MinDateTime"
	    ORDER BY lr."DateTime" DESC
	    LIMIT 1
	) lrmax;	

    -- -- Log
	GET DIAGNOSTICS record_count = ROW_COUNT;
    end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds'; 
	RAISE NOTICE 'STEP 3 (Create tmp_device_data_min_max_date_times) Duration: %', duration_string;
    RAISE NOTICE '> Record Count: %', record_count;
    start_time := end_time;

	-- ======================================================================================
	-- STEP 3A: 
	-- Add indexes to temporary table.
	CREATE INDEX IF NOT EXISTS "IX_TMP_DeviceDataMinMaxDateTimes_DeviceId" 
	ON "TMP_DeviceDataMinMaxDateTimes" ("DeviceId");
	
	CREATE INDEX IF NOT EXISTS "IX_TMP_DeviceDataMinMaxDateTimes_DeviceLogRecords2MinDateTime" 
	ON "TMP_DeviceDataMinMaxDateTimes" ("DeviceLogRecords2MinDateTime");
	
	CREATE INDEX IF NOT EXISTS "IX_TMP_DeviceDataMinMaxDateTimes_DeviceLogRecords2MaxDateTime" 
	ON "TMP_DeviceDataMinMaxDateTimes" ("DeviceLogRecords2MaxDateTime");

    -- Log
    end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds'; 
    RAISE NOTICE 'STEP 3A (Index TMP_DeviceDataMinMaxDateTimes) Duration: %', duration_string;
    start_time := end_time;

	-- ======================================================================================
	-- STEP 4:
	-- Get the DateTime of the unprocessed FaultDataLocations2 record with the lowest 
	-- DateTime value that is greater than the max DateTime value from the EARLIEST partition
	-- in the FaultDataLocations2 table.
	
	SELECT MIN(ddmm."DeviceFaultData2MinDateTime") INTO unprocessed_faultdata_min_datetime 
	FROM "TMP_DeviceDataMinMaxDateTimes" ddmm;
	
	-- Determine the maximum allowed DateTime for the current batch based on adding max_days_per_batch
	-- to the unprocessed_faultdata_min_datetime. The purpose of this is to limit the number of 
	-- partitions that must be scanned as well as the potential number of LogRecords that
	-- may be returned in subsequent queries - which may be insignificant with smaller fleets,
	-- but can have a huge impact with larger fleets and their associated data volumes.
	unprocessed_faultdata_max_allowed_datetime := 
	    (unprocessed_faultdata_min_datetime + (max_days_per_batch || ' days')::interval) - interval '1 second'; 
	
	-- Get the minimum DateTime value of any LogRecord.
	SELECT MIN(ddmm."DeviceLogRecords2MinDateTime") INTO logrecords2_min_datetime
	FROM "TMP_DeviceDataMinMaxDateTimes" ddmm;
	
	-- Get the maximum DateTime value of any LogRecord.
	SELECT MAX(ddmm."DeviceLogRecords2MaxDateTime") INTO logrecords2_max_datetime 
	FROM "TMP_DeviceDataMinMaxDateTimes" ddmm;
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 4 Duration: %', duration_string;
	RAISE NOTICE '> unprocessed_faultdata_min_datetime: %', unprocessed_faultdata_min_datetime;
	RAISE NOTICE '> unprocessed_faultdata_max_allowed_datetime: %', unprocessed_faultdata_max_allowed_datetime;
	RAISE NOTICE '> logrecords2_min_datetime: %', logrecords2_min_datetime;
	RAISE NOTICE '> logrecords2_max_datetime: %', logrecords2_max_datetime;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 5:
	-- Get up to the first max_batch_size of FaultDataLocations2 records within the 
	-- unprocessed_faultdata_min_datetime to unprocessed_faultdata_max_allowed_datetime DateTime 
	-- range. Also make sure not to exceed the logrecords2_max_datetime.
	DROP TABLE IF EXISTS "TMP_BatchFaultDataLocationIds";
	
	CREATE TEMP TABLE "TMP_BatchFaultDataLocationIds" AS
	SELECT fdl.id
	FROM public."FaultDataLocations2" fdl
	INNER JOIN "TMP_DeviceDataMinMaxDateTimes" ddmmdt ON fdl."DeviceId" = ddmmdt."DeviceId"
	WHERE fdl."LongLatProcessed" = false
	  AND fdl."DateTime" BETWEEN unprocessed_faultdata_min_datetime AND unprocessed_faultdata_max_allowed_datetime
	  AND fdl."DateTime" <= logrecords2_max_datetime
	LIMIT max_batch_size;
	
	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 5 (Create TMP_BatchFaultDataLocationIds) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 5A:
	-- Add index to temporary table.
	CREATE INDEX "IX_TMP_BatchFaultDataLocationIds_id" 
	ON "TMP_BatchFaultDataLocationIds" (id);
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 5A (Index TMP_BatchFaultDataLocationIds) Duration: %', duration_string;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 6:
	-- Get the batch of unprocessed FaultData2 records.
	DROP TABLE IF EXISTS "TMP_UnprocessedFaultData2Batch";

	CREATE TEMP TABLE "TMP_UnprocessedFaultData2Batch" AS
	SELECT bfdl.id,
		fd."GeotabId",
		fdl."DateTime",
		fdl."DeviceId",
		logrecords2_min_datetime AS "LogRecords2MinDateTime",
		logrecords2_max_datetime AS "LogRecords2MaxDateTime",
		dlrmm."DeviceLogRecords2MinDateTime",
		dlrmm."DeviceLogRecords2MaxDateTime"
	FROM  "TMP_BatchFaultDataLocationIds" bfdl
	LEFT JOIN public."FaultDataLocations2" fdl 
		ON bfdl.id = fdl.id
	LEFT JOIN "TMP_DeviceDataMinMaxDateTimes" dlrmm 
		ON fdl."DeviceId" = dlrmm."DeviceId"	
	LEFT JOIN public."FaultData2" fd
		ON bfdl.id = fd.id
	WHERE fd."DateTime" BETWEEN unprocessed_faultdata_min_datetime AND unprocessed_faultdata_max_allowed_datetime;

	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 6 (Create TMP_UnprocessedFaultData2Batch) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 6A: 
	-- Add indexes to temporary table.
	CREATE INDEX "IX_TMP_UnprocessedFaultData2Batch_id" 
	ON "TMP_UnprocessedFaultData2Batch" ("id");
	
	CREATE INDEX "IX_TMP_UnprocessedFaultData2Batch_DateTime" 
	ON "TMP_UnprocessedFaultData2Batch" ("DateTime");
	
	CREATE INDEX "IX_TMP_UnprocessedFaultData2Batch_DeviceId_DateTime" 
	ON "TMP_UnprocessedFaultData2Batch" ("DeviceId", "DateTime");
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 6A (Index TMP_UnprocessedFaultData2Batch) Duration: %', duration_string;
	start_time := end_time;	

	-- ======================================================================================
	-- STEP 7:
	-- Get the min and max DateTime values from TMP_UnprocessedFaultData2Batch.
	SELECT MIN("DateTime") INTO unprocessed_faultdata2_batch_min_datetime
	FROM "TMP_UnprocessedFaultData2Batch";	
	
	SELECT MAX("DateTime") INTO unprocessed_faultdata2_batch_max_datetime
	FROM "TMP_UnprocessedFaultData2Batch";
	
	buffered_unprocessed_faultdata2_batch_min_datetime := unprocessed_faultdata2_batch_min_datetime - (buffer_minutes || ' minutes')::interval;
	buffered_unprocessed_faultdata2_batch_max_datetime := unprocessed_faultdata2_batch_max_datetime + (buffer_minutes || ' minutes')::interval;	

	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 7 Duration: %', duration_string;
	RAISE NOTICE '> unprocessed_faultdata2_batch_min_datetime: %', unprocessed_faultdata2_batch_min_datetime;
	RAISE NOTICE '> unprocessed_faultdata2_batch_max_datetime: %', unprocessed_faultdata2_batch_max_datetime;
	RAISE NOTICE '> buffered_unprocessed_faultdata2_batch_min_datetime: %', buffered_unprocessed_faultdata2_batch_min_datetime;
	RAISE NOTICE '> buffered_unprocessed_faultdata2_batch_max_datetime: %', buffered_unprocessed_faultdata2_batch_max_datetime;	
	start_time := end_time;

	-- ======================================================================================
	-- STEP 8:
	-- Get the Ids of all records from the LogRecords2 table that serve as lag, equal or lead
	-- to records in the TMP_UnprocessedFaultData2Batch based on DateTime.	
	-- Use the EntityMetadata2 table for speed in this step. Note: EntityType 1 = LogRecord.
	DROP TABLE IF EXISTS "TMP_LogRecordIdsForUnprocessedFaultData2Batch";
	
	CREATE TEMP TABLE "TMP_LogRecordIdsForUnprocessedFaultData2Batch" AS
	SELECT 
	    ufdb.id AS "UnprocessedFaultDataEntityId",
	    emlaglr."EntityId" AS "LagLogRecordEntityId",
	    emleadlr."EntityId" AS "LeadLogRecordEntityId"
	FROM 
	    "TMP_UnprocessedFaultData2Batch" ufdb
	LEFT JOIN LATERAL (
	    SELECT em."EntityId"
	    FROM public."EntityMetadata2" em
	    WHERE em."EntityType" = 1 
	      AND em."DeviceId" = ufdb."DeviceId" 
		  AND em."DateTime" >= buffered_unprocessed_faultdata2_batch_min_datetime
	      AND em."DateTime" <= ufdb."DateTime"
	    ORDER BY em."DateTime" DESC
	    LIMIT 1
	) emlaglr ON true
	LEFT JOIN LATERAL (
	    SELECT em."EntityId"
	    FROM public."EntityMetadata2" em
	    WHERE em."EntityType" = 1 
	      AND em."DeviceId" = ufdb."DeviceId"
		  AND em."DateTime" <= buffered_unprocessed_faultdata2_batch_max_datetime
	      AND em."DateTime" > ufdb."DateTime"
	    ORDER BY em."DateTime" ASC
	    LIMIT 1
	) emleadlr ON true;

	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 8 (Create TMP_LogRecordIdsForUnprocessedFaultData2Batch) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 8A:
	-- Add indexes to temporary table.
	CREATE INDEX "IX_TMP_LRIdsForUnprocessedFD2Batch_UnprocessedFDEntityId"
	ON "TMP_LogRecordIdsForUnprocessedFaultData2Batch" ("UnprocessedFaultDataEntityId");
	
	CREATE INDEX "IX_TMP_LRIdsForUnprocessedFD2Batch_LagLREntityId"
	ON "TMP_LogRecordIdsForUnprocessedFaultData2Batch" ("LagLogRecordEntityId");

	CREATE INDEX "IX_TMP_LRIdsForUnprocessedFD2Batch_LeadLREntityId"
	ON "TMP_LogRecordIdsForUnprocessedFaultData2Batch" ("LeadLogRecordEntityId");

	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 8A (Index TMP_LogRecordIdsForUnprocessedFaultData2Batch) Duration: %', duration_string;
	start_time := end_time;	

	-- ======================================================================================
	-- STEP 9:
	-- Produce and return the final output, sorted by FaultDataDateTime. Achieve this by 
	-- joining the TMP_LogRecordIdsForUnprocessedFaultData2Batch records to the FaultData2
	-- and LogRecords2 tables via multiple CTEs and combining the results. The DateTime 
	-- filters on the CTE queries are critical to ensuring partition pruning to achieve solid
	-- performance.
	RETURN QUERY
	WITH "FaultDataCols" AS (
		SELECT ufdllbatch."UnprocessedFaultDataEntityId" AS "id",
			   fd."GeotabId",
			   fd."DateTime" AS "FaultDataDateTime",
			   fd."DeviceId"
		FROM "TMP_LogRecordIdsForUnprocessedFaultData2Batch" ufdllbatch
		LEFT JOIN public."FaultData2" fd
			ON ufdllbatch."UnprocessedFaultDataEntityId" = fd.id
		   AND fd."DateTime" BETWEEN buffered_unprocessed_faultdata2_batch_min_datetime
								AND buffered_unprocessed_faultdata2_batch_max_datetime
	),
	"LagLogRecordCols" AS (
		SELECT ufdllbatch."UnprocessedFaultDataEntityId",
			   laglr."DateTime" AS "LagDateTime",
			   laglr."Latitude" AS "LagLatitude",
			   laglr."Longitude" AS "LagLongitude",
			   laglr."Speed" AS "LagSpeed"
		FROM "TMP_LogRecordIdsForUnprocessedFaultData2Batch" ufdllbatch
		LEFT JOIN public."LogRecords2" laglr
			ON ufdllbatch."LagLogRecordEntityId" = laglr.id
		   AND laglr."DateTime" BETWEEN buffered_unprocessed_faultdata2_batch_min_datetime
								AND buffered_unprocessed_faultdata2_batch_max_datetime
	),
	"LeadLogRecordCols" AS (
		SELECT ufdllbatch."UnprocessedFaultDataEntityId",
			   leadlr."DateTime" AS "LeadDateTime",
			   leadlr."Latitude" AS "LeadLatitude",
			   leadlr."Longitude" AS "LeadLongitude"
		FROM "TMP_LogRecordIdsForUnprocessedFaultData2Batch" ufdllbatch
		LEFT JOIN public."LogRecords2" leadlr
			ON ufdllbatch."LeadLogRecordEntityId" = leadlr.id
		   AND leadlr."DateTime" BETWEEN buffered_unprocessed_faultdata2_batch_min_datetime
								AND buffered_unprocessed_faultdata2_batch_max_datetime
	)
	SELECT fdcols."id", 
		fdcols."GeotabId", 
		fdcols."FaultDataDateTime", 
		fdcols."DeviceId", 
		laglrcols."LagDateTime", 
		laglrcols."LagLatitude", 
		laglrcols."LagLongitude", 
		laglrcols."LagSpeed",
		leadlrcols."LeadDateTime", 
		leadlrcols."LeadLatitude", 
		leadlrcols."LeadLongitude", 
		logrecords2_min_datetime AS "LogRecords2MinDateTime",
		logrecords2_max_datetime AS "LogRecords2MaxDateTime",
		ddmm."DeviceLogRecords2MinDateTime",
		ddmm."DeviceLogRecords2MaxDateTime"
	FROM "FaultDataCols" fdcols
	LEFT JOIN "LagLogRecordCols" laglrcols 
		ON fdcols."id" = laglrcols."UnprocessedFaultDataEntityId"
	LEFT JOIN "LeadLogRecordCols" leadlrcols 
		ON fdcols."id" = leadlrcols."UnprocessedFaultDataEntityId"
	LEFT JOIN "TMP_DeviceDataMinMaxDateTimes" ddmm
		ON fdcols."DeviceId" = ddmm."DeviceId"
	ORDER BY fdcols."FaultDataDateTime";

	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 9 (Return final output) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 10:
	-- Drop temporary tables.
	DROP TABLE IF EXISTS "TMP_DeviceDataMinMaxDateTimes";
	DROP TABLE IF EXISTS "TMP_BatchFaultDataLocationIds";
	DROP TABLE IF EXISTS "TMP_UnprocessedFaultData2Batch";
	DROP TABLE IF EXISTS "TMP_LogRecordIdsForUnprocessedFaultData2Batch";
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 10 (Drop temporary tables) Duration: %', duration_string;
	start_time := end_time;
	
	-- ======================================================================================
	-- Log end of function execution.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - function_start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'Function ''%'' executed successfully. Total Duration: %', function_name, duration_string;
	
EXCEPTION
    WHEN others THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_DeviceDataMinMaxDateTimes";
		DROP TABLE IF EXISTS "TMP_BatchFaultDataLocationIds";
		DROP TABLE IF EXISTS "TMP_UnprocessedFaultData2Batch";
		DROP TABLE IF EXISTS "TMP_LogRecordIdsForUnprocessedFaultData2Batch";

        -- Handle any errors.
        RAISE NOTICE 'An unexpected error occurred: %', SQLERRM;
END;
$$;

ALTER FUNCTION public."spFaultData2WithLagLeadLongLatBatch"("MaxDaysPerBatch" integer, "MaxBatchSize" integer, "BufferMinutes" integer) OWNER TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spFaultData2WithLagLeadLongLatBatch"("MaxDaysPerBatch" integer, "MaxBatchSize" integer, "BufferMinutes" integer) FROM PUBLIC;

CREATE OR REPLACE FUNCTION public."spStatusData2WithLagLeadLongLatBatch"("MaxDaysPerBatch" integer, "MaxBatchSize" integer, "BufferMinutes" integer) RETURNS TABLE(id bigint, "GeotabId" character varying, "StatusDataDateTime" timestamp without time zone, "DeviceId" bigint, "LagDateTime" timestamp without time zone, "LagLatitude" double precision, "LagLongitude" double precision, "LagSpeed" real, "LeadDateTime" timestamp without time zone, "LeadLatitude" double precision, "LeadLongitude" double precision, "LogRecords2MinDateTime" timestamp without time zone, "LogRecords2MaxDateTime" timestamp without time zone, "DeviceLogRecords2MinDateTime" timestamp without time zone, "DeviceLogRecords2MaxDateTime" timestamp without time zone)
    LANGUAGE plpgsql ROWS 100000
    AS $$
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
--		MaxDaysPerBatch: The maximum number of days over which unprocessed StatusData records 
--			in a batch can span.
--		MaxBatchSize: The maximum number of unprocessed StatusData records to retrieve for 
--			interpolation per batch.
--		BufferMinutes: When getting the DateTime range of a batch of unprocessed StatusData 
--			records, this buffer is applied to either end of the DateTime range when 
--			selecting LogRecords to use for interpolation such that lag LogRecords can be 
--			obtained for records that are "early" in the batch and lead LogRecords can be 
--			obtained for records that are "late" in the batch.
-- ==========================================================================================
DECLARE
	-- Constants:
	min_allowed_max_days_per_batch INTEGER := 1;
	max_allowed_max_days_per_batch INTEGER := 10;
	min_allowed_max_batch_size INTEGER := 10000;
	max_allowed_max_batch_size INTEGER := 500000;
	min_allowed_buffer_minutes INTEGER := 10;
	max_allowed_buffer_minutes INTEGER := 1440;

    -- The maximum number of days that can be spanned in a batch.
    max_days_per_batch INTEGER := "MaxDaysPerBatch";
    -- The maximum number of records to return.
    max_batch_size INTEGER := "MaxBatchSize";
    -- Buffer period, in minutes, for fetching encompassing values.
    buffer_minutes INTEGER := "BufferMinutes";

    -- Variables
	default_datetime TIMESTAMP WITHOUT TIME ZONE := '1900-01-01'::TIMESTAMP WITHOUT TIME ZONE;
    statusdata2_primary_partition_max_datetime TIMESTAMP WITHOUT TIME ZONE;
    logrecords2_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    logrecords2_max_datetime TIMESTAMP WITHOUT TIME ZONE;
    function_name TEXT := 'spStatusData2WithLagLeadLongLatBatch';
    unprocessed_statusdata_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    unprocessed_statusdata_max_allowed_datetime TIMESTAMP WITHOUT TIME ZONE;
    unprocessed_statusdata2_batch_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    unprocessed_statusdata2_batch_max_datetime TIMESTAMP WITHOUT TIME ZONE;	
    buffered_unprocessed_statusdata2_batch_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    buffered_unprocessed_statusdata2_batch_max_datetime TIMESTAMP WITHOUT TIME ZONE;		
    function_start_time TIMESTAMP;
    start_time TIMESTAMP;
    end_time TIMESTAMP;
    start_time_string TEXT;
    duration_string TEXT;
    record_count INTEGER;
BEGIN
	-- ======================================================================================
    -- Log start of stored procedure execution.
    function_start_time := CLOCK_TIMESTAMP();
    start_time := CLOCK_TIMESTAMP();
    start_time_string := TO_CHAR(start_time, 'YYYY-MM-DD HH24:MI:SS');
    RAISE NOTICE 'Executing function ''%'' Start: %', function_name, start_time_string;
    RAISE NOTICE '> max_days_per_batch: %', max_days_per_batch;
    RAISE NOTICE '> max_batch_size: %', max_batch_size;
    RAISE NOTICE '> buffer_minutes: %', buffer_minutes;

	-- ======================================================================================
    -- STEP 1: Validate input parameter values.
	RAISE NOTICE 'Step 1 [Validating input parameter values]...';
	
	-- MaxDaysPerBatch
	IF max_days_per_batch < min_allowed_max_days_per_batch OR max_days_per_batch > max_allowed_max_days_per_batch THEN
		RAISE EXCEPTION 'ERROR: MaxDaysPerBatch (%) is out of the allowed range [%, %].', 
			max_days_per_batch, min_allowed_max_days_per_batch, max_allowed_max_days_per_batch;
	END IF;

	-- MaxBatchSize
	IF max_batch_size < min_allowed_max_batch_size OR max_batch_size > max_allowed_max_batch_size THEN
		RAISE EXCEPTION 'ERROR: MaxBatchSize (%) is out of the allowed range [%, %].', 
			max_batch_size, min_allowed_max_batch_size, max_allowed_max_batch_size;
	END IF;

	-- BufferMinutes
	IF buffer_minutes < min_allowed_buffer_minutes OR buffer_minutes > max_allowed_buffer_minutes THEN
		RAISE EXCEPTION 'ERROR: BufferMinutes (%) is out of the allowed range [%, %].', 
			buffer_minutes, min_allowed_buffer_minutes, max_allowed_buffer_minutes;
	END IF;	
	
	-- Log
    end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds'; 
    RAISE NOTICE 'STEP 1 completed. Duration: %', duration_string;
    start_time := end_time;

	-- ======================================================================================
    -- STEP 2: Get the max DateTime value from the EARLIEST partition in the StatusData2 table.
	SELECT MAX(sd."DateTime") 
	INTO statusdata2_primary_partition_max_datetime
	FROM public."StatusDataLocations2_default" sd;
	
	-- If no data is found, set a default value
	IF statusdata2_primary_partition_max_datetime IS NULL THEN
	    statusdata2_primary_partition_max_datetime := default_datetime;
	END IF;
	
	-- Log the duration and the retrieved value (using RAISE NOTICE for logging)
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000;
	RAISE NOTICE 'STEP 2 Duration: % milliseconds', duration_string;
	RAISE NOTICE '> statusdata2_primary_partition_max_datetime: %', statusdata2_primary_partition_max_datetime;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 3:
	-- Get min and max DateTime values by Device for unprocessed StatusDataLocations2
	-- records. Also get each such Device's first and last LogRecords2 DateTime from the
	-- earliest of those unprocessed DateTimes on. Do this ONLY for Devices that have both
	-- StatusData and LogRecords. Exclude data from the EARLIEST partition.
	-- Each Device's first and last LogRecords2 DateTime is found by two lookups on
	-- IX_LogRecords2_DeviceId_DateTime, rather than by aggregating every LogRecords2 record
	-- from that earliest DateTime on. CROSS JOIN LATERAL leaves out a Device with none.
	DROP TABLE IF EXISTS "TMP_DeviceDataMinMaxDateTimes";

	-- Create and populate the temporary table
	CREATE TEMP TABLE "TMP_DeviceDataMinMaxDateTimes" AS
	WITH StatusDataMinMax AS (
	    SELECT sdl."DeviceId",
	           MIN(sdl."DateTime") AS "DeviceStatusData2MinDateTime",
	           MAX(sdl."DateTime") AS "DeviceStatusData2MaxDateTime"
	    FROM public."StatusDataLocations2" sdl
	    WHERE sdl."DateTime" > statusdata2_primary_partition_max_datetime
	      AND sdl."LongLatProcessed" = false
	    GROUP BY sdl."DeviceId"
	),
	LowerBound AS (
	    SELECT MIN("DeviceStatusData2MinDateTime") AS "MinDateTime" FROM StatusDataMinMax
	)
	SELECT sd."DeviceId",
	       sd."DeviceStatusData2MinDateTime",
	       sd."DeviceStatusData2MaxDateTime",
	       lrmin."DateTime" AS "DeviceLogRecords2MinDateTime",
	       lrmax."DateTime" AS "DeviceLogRecords2MaxDateTime"
	FROM StatusDataMinMax sd
	CROSS JOIN LowerBound b
	CROSS JOIN LATERAL (
	    SELECT lr."DateTime"
	    FROM public."LogRecords2" lr
	    WHERE lr."DeviceId" = sd."DeviceId"
	      AND lr."DateTime" >= b."MinDateTime"
	    ORDER BY lr."DateTime" ASC
	    LIMIT 1
	) lrmin
	CROSS JOIN LATERAL (
	    SELECT lr."DateTime"
	    FROM public."LogRecords2" lr
	    WHERE lr."DeviceId" = sd."DeviceId"
	      AND lr."DateTime" >= b."MinDateTime"
	    ORDER BY lr."DateTime" DESC
	    LIMIT 1
	) lrmax;

    -- Log
	GET DIAGNOSTICS record_count = ROW_COUNT;
    end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds'; 
	RAISE NOTICE 'STEP 3 (Create tmp_device_data_min_max_date_times) Duration: %', duration_string;
    RAISE NOTICE '> Record Count: %', record_count;
    start_time := end_time;

	-- ======================================================================================
	-- STEP 3A: 
	-- Add indexes to temporary table.
	CREATE INDEX "IX_TMP_DeviceDataMinMaxDateTimes_DeviceId" 
	ON "TMP_DeviceDataMinMaxDateTimes" ("DeviceId");
	
	CREATE INDEX "IX_TMP_DeviceDataMinMaxDateTimes_DeviceLogRecords2MinDateTime" 
	ON "TMP_DeviceDataMinMaxDateTimes" ("DeviceLogRecords2MinDateTime");
	
	CREATE INDEX "IX_TMP_DeviceDataMinMaxDateTimes_DeviceLogRecords2MaxDateTime" 
	ON "TMP_DeviceDataMinMaxDateTimes" ("DeviceLogRecords2MaxDateTime");

    -- Log
    end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds'; 
    RAISE NOTICE 'STEP 3A (Index TMP_DeviceDataMinMaxDateTimes) Duration: %', duration_string;
    start_time := end_time;

	-- ======================================================================================
	-- STEP 4:
	-- Get the DateTime of the unprocessed StatusDataLocations2 record with the lowest 
	-- DateTime value that is greater than the max DateTime value from the EARLIEST partition
	-- in the StatusDataLocations2 table.
	
	SELECT MIN(ddmm."DeviceStatusData2MinDateTime") INTO unprocessed_statusdata_min_datetime 
	FROM "TMP_DeviceDataMinMaxDateTimes" ddmm;
	
	-- Determine the maximum allowed DateTime for the current batch based on adding max_days_per_batch
	-- to the unprocessed_statusdata_min_datetime. The purpose of this is to limit the number of 
	-- partitions that must be scanned as well as the potential number of LogRecords that
	-- may be returned in subsequent queries - which may be insignificant with smaller fleets,
	-- but can have a huge impact with larger fleets and their associated data volumes.
	unprocessed_statusdata_max_allowed_datetime := 
	    (unprocessed_statusdata_min_datetime + (max_days_per_batch || ' days')::interval) - interval '1 second'; 
	
	-- Get the minimum DateTime value of any LogRecord.
	SELECT MIN(ddmm."DeviceLogRecords2MinDateTime") INTO logrecords2_min_datetime
	FROM "TMP_DeviceDataMinMaxDateTimes" ddmm;
	
	-- Get the maximum DateTime value of any LogRecord.
	SELECT MAX(ddmm."DeviceLogRecords2MaxDateTime") INTO logrecords2_max_datetime 
	FROM "TMP_DeviceDataMinMaxDateTimes" ddmm;
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 4 Duration: %', duration_string;
	RAISE NOTICE '> unprocessed_statusdata_min_datetime: %', unprocessed_statusdata_min_datetime;
	RAISE NOTICE '> unprocessed_statusdata_max_allowed_datetime: %', unprocessed_statusdata_max_allowed_datetime;
	RAISE NOTICE '> logrecords2_min_datetime: %', logrecords2_min_datetime;
	RAISE NOTICE '> logrecords2_max_datetime: %', logrecords2_max_datetime;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 5:
	-- Get up to the first max_batch_size of StatusDataLocations2 records within the 
	-- unprocessed_statusdata_min_datetime to unprocessed_statusdata_max_allowed_datetime DateTime 
	-- range. Also make sure not to exceed the logrecords2_max_datetime.
	DROP TABLE IF EXISTS "TMP_BatchStatusDataLocationIds";

	CREATE TEMP TABLE "TMP_BatchStatusDataLocationIds" AS
	SELECT sdl.id
	FROM public."StatusDataLocations2" sdl
	INNER JOIN "TMP_DeviceDataMinMaxDateTimes" ddmmdt ON sdl."DeviceId" = ddmmdt."DeviceId"
	WHERE sdl."LongLatProcessed" = false
	  AND sdl."DateTime" BETWEEN unprocessed_statusdata_min_datetime AND unprocessed_statusdata_max_allowed_datetime
	  AND sdl."DateTime" <= logrecords2_max_datetime
	LIMIT max_batch_size;	
	
	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 5 (Create TMP_BatchStatusDataLocationIds) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 5A:
	-- Add index to temporary table.
	CREATE INDEX "IX_TMP_BatchStatusDataLocationIds_id" 
	ON "TMP_BatchStatusDataLocationIds" (id);
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 5A (Index TMP_BatchStatusDataLocationIds) Duration: %', duration_string;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 6:
	-- Get the batch of unprocessed StatusData2 records.
	DROP TABLE IF EXISTS "TMP_UnprocessedStatusData2Batch";

	CREATE TEMP TABLE "TMP_UnprocessedStatusData2Batch" AS
	SELECT bsdl.id,
		sd."GeotabId",
		sdl."DateTime",
		sdl."DeviceId",
		logrecords2_min_datetime AS "LogRecords2MinDateTime",
		logrecords2_max_datetime AS "LogRecords2MaxDateTime",
		dlrmm."DeviceLogRecords2MinDateTime",
		dlrmm."DeviceLogRecords2MaxDateTime"
	FROM  "TMP_BatchStatusDataLocationIds" bsdl
	LEFT JOIN public."StatusDataLocations2" sdl 
		ON bsdl.id = sdl.id
	LEFT JOIN "TMP_DeviceDataMinMaxDateTimes" dlrmm 
		ON sdl."DeviceId" = dlrmm."DeviceId"	
	LEFT JOIN public."StatusData2" sd
		ON bsdl.id = sd.id
	WHERE sd."DateTime" BETWEEN unprocessed_statusdata_min_datetime AND unprocessed_statusdata_max_allowed_datetime;

	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 6 (Create TMP_UnprocessedStatusData2Batch) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 6A: 
	-- Add indexes to temporary table.
	CREATE INDEX "IX_TMP_UnprocessedStatusData2Batch_id" 
	ON "TMP_UnprocessedStatusData2Batch" ("id");
	
	CREATE INDEX "IX_TMP_UnprocessedStatusData2Batch_DateTime" 
	ON "TMP_UnprocessedStatusData2Batch" ("DateTime");
	
	CREATE INDEX "IX_TMP_UnprocessedStatusData2Batch_DeviceId_DateTime" 
	ON "TMP_UnprocessedStatusData2Batch" ("DeviceId", "DateTime");
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 6A (Index TMP_UnprocessedStatusData2Batch) Duration: %', duration_string;
	start_time := end_time;	

	-- ======================================================================================
	-- STEP 7:
	-- Get the min and max DateTime values from TMP_UnprocessedStatusData2Batch.
	SELECT MIN("DateTime") INTO unprocessed_statusdata2_batch_min_datetime
	FROM "TMP_UnprocessedStatusData2Batch";	
	
	SELECT MAX("DateTime") INTO unprocessed_statusdata2_batch_max_datetime
	FROM "TMP_UnprocessedStatusData2Batch";

	buffered_unprocessed_statusdata2_batch_min_datetime := unprocessed_statusdata2_batch_min_datetime - (buffer_minutes || ' minutes')::interval;
	buffered_unprocessed_statusdata2_batch_max_datetime := unprocessed_statusdata2_batch_max_datetime + (buffer_minutes || ' minutes')::interval;

	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 7 Duration: %', duration_string;
	RAISE NOTICE '> unprocessed_statusdata2_batch_min_datetime: %', unprocessed_statusdata2_batch_min_datetime;
	RAISE NOTICE '> unprocessed_statusdata2_batch_max_datetime: %', unprocessed_statusdata2_batch_max_datetime;
	RAISE NOTICE '> buffered_unprocessed_statusdata2_batch_min_datetime: %', buffered_unprocessed_statusdata2_batch_min_datetime;
	RAISE NOTICE '> buffered_unprocessed_statusdata2_batch_max_datetime: %', buffered_unprocessed_statusdata2_batch_max_datetime;	
	start_time := end_time;

	-- ======================================================================================
	-- STEP 8:
	-- Get the Ids of all records from the LogRecords2 table that serve as lag, equal or lead
	-- to records in the TMP_UnprocessedStatusData2Batch based on DateTime.	
	-- Use the EntityMetadata2 table for speed in this step. Note: EntityType 1 = LogRecord.
	DROP TABLE IF EXISTS "TMP_LogRecordIdsForUnprocessedStatusData2Batch";
	
	CREATE TEMP TABLE "TMP_LogRecordIdsForUnprocessedStatusData2Batch" AS
	SELECT 
	    usdb.id AS "UnprocessedStatusDataEntityId",
	    emlaglr."EntityId" AS "LagLogRecordEntityId",
	    emleadlr."EntityId" AS "LeadLogRecordEntityId"
	FROM 
	    "TMP_UnprocessedStatusData2Batch" usdb
	LEFT JOIN LATERAL (
	    SELECT em."EntityId"
	    FROM public."EntityMetadata2" em
	    WHERE em."EntityType" = 1 
	      AND em."DeviceId" = usdb."DeviceId"
		  AND em."DateTime" >= buffered_unprocessed_statusdata2_batch_min_datetime
	      AND em."DateTime" <= usdb."DateTime"
	    ORDER BY em."DateTime" DESC
	    LIMIT 1
	) emlaglr ON true
	LEFT JOIN LATERAL (
	    SELECT em."EntityId"
	    FROM public."EntityMetadata2" em
	    WHERE em."EntityType" = 1 
	      AND em."DeviceId" = usdb."DeviceId"
		  AND em."DateTime" <= buffered_unprocessed_statusdata2_batch_max_datetime
	      AND em."DateTime" > usdb."DateTime"
	    ORDER BY em."DateTime" ASC
	    LIMIT 1
	) emleadlr ON true;

	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 8 (Create TMP_LogRecordIdsForUnprocessedStatusData2Batch) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 8A:
	-- Add indexes to temporary table.
	CREATE INDEX "IX_TMP_LRIdsForUnprocessedSD2Batch_UnprocessedSDEntityId"
	ON "TMP_LogRecordIdsForUnprocessedStatusData2Batch" ("UnprocessedStatusDataEntityId");
	
	CREATE INDEX "IX_TMP_LRIdsForUnprocessedSD2Batch_LagLREntityId"
	ON "TMP_LogRecordIdsForUnprocessedStatusData2Batch" ("LagLogRecordEntityId");

	CREATE INDEX "IX_TMP_LRIdsForUnprocessedSD2Batch_LeadLREntityId"
	ON "TMP_LogRecordIdsForUnprocessedStatusData2Batch" ("LeadLogRecordEntityId");

	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 8A (Index TMP_LogRecordIdsForUnprocessedStatusData2Batch) Duration: %', duration_string;
	start_time := end_time;	

	-- ======================================================================================
	-- STEP 9:
	-- Produce and return the final output, sorted by StatusDataDateTime. Achieve this by 
	-- joining the TMP_LogRecordIdsForUnprocessedStatusData2Batch records to the StatusData2
	-- and LogRecords2 tables via multiple CTEs and combining the results. The DateTime 
	-- filters on the CTE queries are critical to ensuring partition pruning to achieve solid
	-- performance.
	RETURN QUERY
	WITH "StatusDataCols" AS (
		SELECT usdllbatch."UnprocessedStatusDataEntityId" AS "id",
			   sd."GeotabId",
			   sd."DateTime" AS "StatusDataDateTime",
			   sd."DeviceId"
		FROM "TMP_LogRecordIdsForUnprocessedStatusData2Batch" usdllbatch
		LEFT JOIN public."StatusData2" sd
			ON usdllbatch."UnprocessedStatusDataEntityId" = sd.id
		   AND sd."DateTime" BETWEEN buffered_unprocessed_statusdata2_batch_min_datetime
								AND buffered_unprocessed_statusdata2_batch_max_datetime
	),
	"LagLogRecordCols" AS (
		SELECT usdllbatch."UnprocessedStatusDataEntityId",
			   laglr."DateTime" AS "LagDateTime",
			   laglr."Latitude" AS "LagLatitude",
			   laglr."Longitude" AS "LagLongitude",
			   laglr."Speed" AS "LagSpeed"
		FROM "TMP_LogRecordIdsForUnprocessedStatusData2Batch" usdllbatch
		LEFT JOIN public."LogRecords2" laglr
			ON usdllbatch."LagLogRecordEntityId" = laglr.id
		   AND laglr."DateTime" BETWEEN buffered_unprocessed_statusdata2_batch_min_datetime
								AND buffered_unprocessed_statusdata2_batch_max_datetime
	),
	"LeadLogRecordCols" AS (
		SELECT usdllbatch."UnprocessedStatusDataEntityId",
			   leadlr."DateTime" AS "LeadDateTime",
			   leadlr."Latitude" AS "LeadLatitude",
			   leadlr."Longitude" AS "LeadLongitude"
		FROM "TMP_LogRecordIdsForUnprocessedStatusData2Batch" usdllbatch
		LEFT JOIN public."LogRecords2" leadlr
			ON usdllbatch."LeadLogRecordEntityId" = leadlr.id
		   AND leadlr."DateTime" BETWEEN buffered_unprocessed_statusdata2_batch_min_datetime
								AND buffered_unprocessed_statusdata2_batch_max_datetime
	)
	SELECT sdcols."id", 
		sdcols."GeotabId", 
		sdcols."StatusDataDateTime", 
		sdcols."DeviceId", 
		laglrcols."LagDateTime", 
		laglrcols."LagLatitude", 
		laglrcols."LagLongitude", 
		laglrcols."LagSpeed",
		leadlrcols."LeadDateTime", 
		leadlrcols."LeadLatitude", 
		leadlrcols."LeadLongitude", 
		logrecords2_min_datetime AS "LogRecords2MinDateTime",
		logrecords2_max_datetime AS "LogRecords2MaxDateTime",
		ddmm."DeviceLogRecords2MinDateTime",
		ddmm."DeviceLogRecords2MaxDateTime"
	FROM "StatusDataCols" sdcols
	LEFT JOIN "LagLogRecordCols" laglrcols 
		ON sdcols."id" = laglrcols."UnprocessedStatusDataEntityId"
	LEFT JOIN "LeadLogRecordCols" leadlrcols 
		ON sdcols."id" = leadlrcols."UnprocessedStatusDataEntityId"
	LEFT JOIN "TMP_DeviceDataMinMaxDateTimes" ddmm
		ON sdcols."DeviceId" = ddmm."DeviceId"
	ORDER BY sdcols."StatusDataDateTime";

	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 9 (Return final output) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 10:
	-- Drop temporary tables.
	DROP TABLE IF EXISTS "TMP_DeviceDataMinMaxDateTimes";
	DROP TABLE IF EXISTS "TMP_BatchStatusDataLocationIds";
	DROP TABLE IF EXISTS "TMP_UnprocessedStatusData2Batch";
	DROP TABLE IF EXISTS "TMP_LogRecordIdsForUnprocessedStatusData2Batch";
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 10 (Drop temporary tables) Duration: %', duration_string;
	start_time := end_time;

	-- ======================================================================================
	-- Log end of function execution.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - function_start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'Function ''%'' executed successfully. Total Duration: %', function_name, duration_string;
	
EXCEPTION
    WHEN others THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_DeviceDataMinMaxDateTimes";
		DROP TABLE IF EXISTS "TMP_BatchStatusDataLocationIds";
		DROP TABLE IF EXISTS "TMP_UnprocessedStatusData2Batch";
		DROP TABLE IF EXISTS "TMP_LogRecordIdsForUnprocessedStatusData2Batch";

        -- Handle any errors.
        RAISE NOTICE 'An unexpected error occurred: %', SQLERRM;
END;
$$;

ALTER FUNCTION public."spStatusData2WithLagLeadLongLatBatch"("MaxDaysPerBatch" integer, "MaxBatchSize" integer, "BufferMinutes" integer) OWNER TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spStatusData2WithLagLeadLongLatBatch"("MaxDaysPerBatch" integer, "MaxBatchSize" integer, "BufferMinutes" integer) FROM PUBLIC;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Rename RecordCreationTimeUtc to RecordLastChangedUtc on DutyStatusLogs2 (the rename
-- reaches every partition) and stg_DutyStatusLogs2, with their two indexes, and create
-- spMerge_stg_DutyStatusLogs2 again with the new name (change 7). The renames lock each
-- DutyStatusLogs2 partition until this script's transaction commits.
ALTER TABLE public."DutyStatusLogs2" RENAME COLUMN "RecordCreationTimeUtc" TO "RecordLastChangedUtc";
ALTER TABLE public."stg_DutyStatusLogs2" RENAME COLUMN "RecordCreationTimeUtc" TO "RecordLastChangedUtc";
ALTER INDEX public."IX_DutyStatusLogs2_RecordCreationTimeUtc" RENAME TO "IX_DutyStatusLogs2_RecordLastChangedUtc";
ALTER INDEX public."IX_stg_DutyStatusLogs2_RecordCreationTimeUtc" RENAME TO "IX_stg_DutyStatusLogs2_RecordLastChangedUtc";

CREATE OR REPLACE FUNCTION public."spMerge_stg_DutyStatusLogs2"()
    RETURNS void
    LANGUAGE plpgsql
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DutyStatusLogs2 staging table to the DutyStatusLogs2
--   table and then truncates the staging table. Handles changes to the DateTime
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless keys_DutyStatusLogs2 is being maintained.
    PERFORM public."fnKeys_AssertMaintained"('DutyStatusLogs2');

    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "DateTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "DateTime")
    );
	
    -- De-duplicate staging table by selecting the latest record per "id". Add a rownum
	-- column so that it is not necessary to list all columns when populating this table.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_DutyStatusLogs2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;
	
    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    ANALYZE "TMP_DeduplicatedStaging";

    -- Identify records where DateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "DateTime")
    SELECT s."id", k."DateTime"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."keys_DutyStatusLogs2" k ON k."id" = s."id"
    WHERE s."DateTime" IS DISTINCT FROM k."DateTime";

    -- Delete the old versions of these "mover" records from the target table, only when records moved: a DELETE ... USING
    -- plans, and so locks, every partition of the table and its indexes, even when the list is empty.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";
        DELETE FROM public."DutyStatusLogs2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."DateTime" = m."DateTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- Inserts new records AND records whose DateTime changed (deleted above).
    INSERT INTO public."DutyStatusLogs2" AS d (
        "id", 
		"GeotabId", 
		"Annotations", 
		"CoDrivers", 
		"DateTime", 
		"DeferralMinutes", 
		"DeferralStatus", 
		"DeviceId",
        "DistanceSinceValidCoordinates", 
		"DriverId", 
		"EditDateTime", 
		"EditRequestedByUserId", 
		"EngineHours",
        "EventCheckSum", 
		"EventCode", 
		"EventRecordStatus", 
		"EventType", 
		"IsHidden", 
		"IsIgnored", 
		"IsTransitioning",
        "Location", 
		"LocationX", 
		"LocationY", 
		"Malfunction", 
		"Odometer", 
		"Origin", 
		"ParentId", 
		"Sequence",
        "State", 
		"Status", 
		"UserHosRuleSet", 
		"VerifyDateTime", 
		"Version", 
		"RecordLastChangedUtc"
    )
    SELECT
        s."id", 
		s."GeotabId", 
		s."Annotations", 
		s."CoDrivers", 
		s."DateTime", 
		s."DeferralMinutes", 
		s."DeferralStatus", 
		s."DeviceId",
        s."DistanceSinceValidCoordinates", 
		s."DriverId", 
		s."EditDateTime", 
		s."EditRequestedByUserId", 
		s."EngineHours",
        s."EventCheckSum", 
		s."EventCode", 
		s."EventRecordStatus", 
		s."EventType", 
		s."IsHidden", 
		s."IsIgnored", 
		s."IsTransitioning",
        s."Location", 
		s."LocationX", 
		s."LocationY", 
		s."Malfunction", 
		s."Odometer", 
		s."Origin", 
		s."ParentId", 
		s."Sequence",
        s."State", 
		s."Status", 
		s."UserHosRuleSet", 
		s."VerifyDateTime", 
		s."Version", 
		s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DateTime", "id")
	DO UPDATE SET
		-- "id" and "DateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.
        "GeotabId" = EXCLUDED."GeotabId",
        "Annotations" = EXCLUDED."Annotations",
        "CoDrivers" = EXCLUDED."CoDrivers",
        "DeferralMinutes" = EXCLUDED."DeferralMinutes",
        "DeferralStatus" = EXCLUDED."DeferralStatus",
        "DeviceId" = EXCLUDED."DeviceId",
        "DistanceSinceValidCoordinates" = EXCLUDED."DistanceSinceValidCoordinates",
        "DriverId" = EXCLUDED."DriverId",
        "EditDateTime" = EXCLUDED."EditDateTime",
        "EditRequestedByUserId" = EXCLUDED."EditRequestedByUserId",
        "EngineHours" = EXCLUDED."EngineHours",
        "EventCheckSum" = EXCLUDED."EventCheckSum",
        "EventCode" = EXCLUDED."EventCode",
        "EventRecordStatus" = EXCLUDED."EventRecordStatus",
        "EventType" = EXCLUDED."EventType",
        "IsHidden" = EXCLUDED."IsHidden",
        "IsIgnored" = EXCLUDED."IsIgnored",
        "IsTransitioning" = EXCLUDED."IsTransitioning",
        "Location" = EXCLUDED."Location",
        "LocationX" = EXCLUDED."LocationX",
        "LocationY" = EXCLUDED."LocationY",
        "Malfunction" = EXCLUDED."Malfunction",
        "Odometer" = EXCLUDED."Odometer",
        "Origin" = EXCLUDED."Origin",
        "ParentId" = EXCLUDED."ParentId",
        "Sequence" = EXCLUDED."Sequence",
        "State" = EXCLUDED."State",
        "Status" = EXCLUDED."Status",
        "UserHosRuleSet" = EXCLUDED."UserHosRuleSet",
        "VerifyDateTime" = EXCLUDED."VerifyDateTime",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
		d."Annotations" IS DISTINCT FROM EXCLUDED."Annotations" OR
		d."CoDrivers" IS DISTINCT FROM EXCLUDED."CoDrivers" OR
		d."DeferralMinutes" IS DISTINCT FROM EXCLUDED."DeferralMinutes" OR
		d."DeferralStatus" IS DISTINCT FROM EXCLUDED."DeferralStatus" OR
		d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId" OR
		d."DistanceSinceValidCoordinates" IS DISTINCT FROM EXCLUDED."DistanceSinceValidCoordinates" OR		
		d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId" OR		
        d."EditDateTime" IS DISTINCT FROM EXCLUDED."EditDateTime" OR
		d."EditRequestedByUserId" IS DISTINCT FROM EXCLUDED."EditRequestedByUserId" OR
		d."EngineHours" IS DISTINCT FROM EXCLUDED."EngineHours" OR
		d."EventCheckSum" IS DISTINCT FROM EXCLUDED."EventCheckSum" OR      
		d."EventCode" IS DISTINCT FROM EXCLUDED."EventCode" OR
		d."EventRecordStatus" IS DISTINCT FROM EXCLUDED."EventRecordStatus" OR
		d."EventType" IS DISTINCT FROM EXCLUDED."EventType" OR
		d."IsHidden" IS DISTINCT FROM EXCLUDED."IsHidden" OR		
		d."IsIgnored" IS DISTINCT FROM EXCLUDED."IsIgnored" OR		
        d."IsTransitioning" IS DISTINCT FROM EXCLUDED."IsTransitioning" OR
        d."Location" IS DISTINCT FROM EXCLUDED."Location" OR
        d."LocationX" IS DISTINCT FROM EXCLUDED."LocationX" OR
        d."LocationY" IS DISTINCT FROM EXCLUDED."LocationY" OR
        d."Malfunction" IS DISTINCT FROM EXCLUDED."Malfunction" OR
        d."Odometer" IS DISTINCT FROM EXCLUDED."Odometer" OR
        d."Origin" IS DISTINCT FROM EXCLUDED."Origin" OR
        d."ParentId" IS DISTINCT FROM EXCLUDED."ParentId" OR
        d."Sequence" IS DISTINCT FROM EXCLUDED."Sequence" OR
        d."State" IS DISTINCT FROM EXCLUDED."State" OR
        d."Status" IS DISTINCT FROM EXCLUDED."Status" OR
        d."UserHosRuleSet" IS DISTINCT FROM EXCLUDED."UserHosRuleSet" OR
        d."VerifyDateTime" IS DISTINCT FROM EXCLUDED."VerifyDateTime" OR
        d."Version" IS DISTINCT FROM EXCLUDED."Version";
		-- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_DutyStatusLogs2";

    -- Clean up temporary tables.
	DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

EXCEPTION
	WHEN OTHERS THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
		DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
		
		-- Re-raise the original error to be caught by the calling application, if necessary.
		RAISE; 
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_DutyStatusLogs2"()
    OWNER TO geotabadapter_client;

GRANT EXECUTE ON FUNCTION public."spMerge_stg_DutyStatusLogs2"() TO geotabadapter_client;

REVOKE ALL ON FUNCTION public."spMerge_stg_DutyStatusLogs2"() FROM PUBLIC;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'DutyStatusLogs2' AND column_name = 'RecordLastChangedUtc')
       OR EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'DutyStatusLogs2' AND column_name = 'RecordCreationTimeUtc')
       OR NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'stg_DutyStatusLogs2' AND column_name = 'RecordLastChangedUtc')
       OR EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'stg_DutyStatusLogs2' AND column_name = 'RecordCreationTimeUtc') THEN
        RAISE EXCEPTION 'ERROR: The DutyStatusLogs2 rename was not completed. Nothing has been changed; fix the cause and run this script again.';
    END IF;
    INSERT INTO "TMP_UpgradeChecksPassed" VALUES ('DutyStatusLogs2 rename');
END $$;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Align the two install paths (change 8): DBPartitionInfo2's primary key and index where
-- a database was first installed with a cumulative script that lacked them, and
-- stg_Groups2's staging index where it was upgraded from 3.1.0.0. Each step is skipped
-- where its result is already there, since databases start from either path.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'public."DBPartitionInfo2"'::regclass AND contype = 'p') THEN
        ALTER TABLE ONLY public."DBPartitionInfo2" ADD CONSTRAINT "DBPartitionInfo2_pkey" PRIMARY KEY (id);
    END IF;
END $$;
CREATE INDEX IF NOT EXISTS "IX_DBPartitionInfo2_RecordCreationTimeUtc" ON public."DBPartitionInfo2" USING btree ("RecordCreationTimeUtc");
DROP INDEX IF EXISTS public."IX_stg_Groups2_RecordLastChangedUtc";
CREATE INDEX IF NOT EXISTS "IX_stg_Groups2_GeotabId_RecordLastChangedUtc" ON public."stg_Groups2" USING btree ("GeotabId", "RecordLastChangedUtc" DESC);
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- [START] Keys tables of the partitioned tables with merges
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Keys tables of the nine partitioned tables with merges (change 9), filled from the
-- tables' existing rows, and their triggers; then the five of their merges not already
-- created again above, which now use them. These definitions are kept identical to
-- the last ones in PG_CumulativeSchemaCreation.sql. Adding each primary key refuses a
-- table that holds an id more than once.
-- Each partitioned table that the adapter writes through a merge has a keys table,
-- keys_<table>, holding the id and the partition key of every row. The merge finds a
-- record whose partition key changed (a "mover") with one primary-key lookup there,
-- rather than by reading every partition for its id; PostgreSQL has no index across
-- partitions. Triggers on the partitioned table keep the keys table current for every
-- INSERT, DELETE and TRUNCATE through the table, and refuse an UPDATE of the partition
-- key. A key left behind (by a DETACH or DROP of a partition, say) is harmless. A row
-- without its key is not: rows written straight into a partition, with the triggers
-- disabled, or brought in by ATTACH PARTITION get no key, and a merge would then keep
-- a mover's old version. The merges refuse to run while the triggers are disabled.
-- The adapter's README says how to re-sync a keys table after an ATTACH PARTITION.

-- Shared by the keys tables' triggers. Each trigger passes its keys table and the
-- partition key column as arguments: TG_ARGV[0] and TG_ARGV[1].
CREATE FUNCTION public."fnKeys_AfterInsert"() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
    AS $$
-- ==========================================================================================
-- Description:
--   Statement-level AFTER INSERT trigger on a partitioned table: records the id and
--   partition key of every inserted row in the table's keys table. A row already
--   recorded under another key gets the new one. If one statement inserts an id
--   under two keys, the later key is kept.
--   Runs with its owner's rights (SECURITY DEFINER), so that a role allowed to write
--   the table keeps its keys without any right on the keys table.
-- ==========================================================================================
BEGIN
    -- Only as the keys trigger of its own table, so that its owner's rights reach
    -- nothing else.
    IF TG_TABLE_SCHEMA <> 'public' OR TG_ARGV[0] IS DISTINCT FROM 'keys_' || TG_TABLE_NAME THEN
        RAISE EXCEPTION '% may only be the keys trigger of a table in public, writing that table''s keys table.',
            TG_NAME;
    END IF;
    EXECUTE format(
        'INSERT INTO public.%1$I AS k ("id", %2$I) '
        'SELECT DISTINCT ON (n."id") n."id", n.%2$I FROM "NewRows" n ORDER BY n."id", n.%2$I DESC '
        'ON CONFLICT ("id") DO UPDATE SET %2$I = EXCLUDED.%2$I '
        'WHERE k.%2$I IS DISTINCT FROM EXCLUDED.%2$I',
        TG_ARGV[0], TG_ARGV[1]);
    RETURN NULL;
END;
$$;

ALTER FUNCTION public."fnKeys_AfterInsert"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."fnKeys_AfterInsert"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."fnKeys_AfterInsert"() FROM PUBLIC;

CREATE FUNCTION public."fnKeys_AfterDelete"() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
    AS $$
-- ==========================================================================================
-- Description:
--   Statement-level AFTER DELETE trigger on a partitioned table: removes the keys of
--   the deleted rows from the table's keys table.
--   Runs with its owner's rights (SECURITY DEFINER), so that a role allowed to write
--   the table keeps its keys without any right on the keys table.
-- ==========================================================================================
BEGIN
    -- Only as the keys trigger of its own table, so that its owner's rights reach
    -- nothing else.
    IF TG_TABLE_SCHEMA <> 'public' OR TG_ARGV[0] IS DISTINCT FROM 'keys_' || TG_TABLE_NAME THEN
        RAISE EXCEPTION '% may only be the keys trigger of a table in public, writing that table''s keys table.',
            TG_NAME;
    END IF;
    EXECUTE format(
        'DELETE FROM public.%1$I AS k USING "OldRows" o '
        'WHERE k."id" = o."id" AND k.%2$I = o.%2$I',
        TG_ARGV[0], TG_ARGV[1]);
    RETURN NULL;
END;
$$;

ALTER FUNCTION public."fnKeys_AfterDelete"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."fnKeys_AfterDelete"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."fnKeys_AfterDelete"() FROM PUBLIC;

CREATE FUNCTION public."fnKeys_AfterTruncate"() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
    AS $$
-- ==========================================================================================
-- Description:
--   Statement-level AFTER TRUNCATE trigger on a partitioned table: empties the table's
--   keys table.
--   Runs with its owner's rights (SECURITY DEFINER), so that a role allowed to write
--   the table keeps its keys without any right on the keys table.
-- ==========================================================================================
BEGIN
    -- Only as the keys trigger of its own table, so that its owner's rights reach
    -- nothing else.
    IF TG_TABLE_SCHEMA <> 'public' OR TG_ARGV[0] IS DISTINCT FROM 'keys_' || TG_TABLE_NAME THEN
        RAISE EXCEPTION '% may only be the keys trigger of a table in public, writing that table''s keys table.',
            TG_NAME;
    END IF;
    EXECUTE format('TRUNCATE TABLE public.%I', TG_ARGV[0]);
    RETURN NULL;
END;
$$;

ALTER FUNCTION public."fnKeys_AfterTruncate"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."fnKeys_AfterTruncate"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."fnKeys_AfterTruncate"() FROM PUBLIC;

CREATE FUNCTION public."fnKeys_BeforeKeyUpdate"() RETURNS trigger
    LANGUAGE plpgsql SECURITY INVOKER
    AS $$
-- ==========================================================================================
-- Description:
--   Row-level BEFORE UPDATE OF <partition key> trigger: refuses an UPDATE that changes
--   a row's partition key. The keys table could not follow such an update (an UPDATE
--   that moves a row to another partition fires no row-level AFTER UPDATE trigger on
--   the table), and a merge would then keep the row's old version. The merges change a
--   partition key by deleting the old version and inserting the new one.
-- ==========================================================================================
BEGIN
    IF NOT (to_jsonb(NEW) ? TG_ARGV[1]) THEN
        RAISE EXCEPTION 'The keys trigger % on % names a column, %, that the table does not have.',
            TG_NAME, TG_TABLE_NAME, TG_ARGV[1];
    END IF;
    IF (to_jsonb(NEW) -> TG_ARGV[1]) IS DISTINCT FROM (to_jsonb(OLD) -> TG_ARGV[1]) THEN
        RAISE EXCEPTION 'An UPDATE may not change %.%: delete the row and insert it again instead.',
            substr(TG_ARGV[0], 6), TG_ARGV[1]
            USING ERRCODE = 'feature_not_supported';
    END IF;
    RETURN NEW;
END;
$$;

ALTER FUNCTION public."fnKeys_BeforeKeyUpdate"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."fnKeys_BeforeKeyUpdate"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."fnKeys_BeforeKeyUpdate"() FROM PUBLIC;

CREATE FUNCTION public."fnKeys_AssertMaintained"("TableName" text) RETURNS void
    LANGUAGE plpgsql SECURITY INVOKER
    AS $$
-- ==========================================================================================
-- Description:
--   Called by a merge before it relies on a keys table. Raises an error unless the
--   table's keys are being maintained: its four keys triggers exist and are enabled,
--   on every partition too for the row-level one, and the session's
--   session_replication_role is "origin" (in "replica" mode the triggers do not fire).
-- ==========================================================================================
DECLARE
    "EnabledCount" integer;
    "DisabledClones" integer;
BEGIN
    IF current_setting('session_replication_role') <> 'origin' THEN
        RAISE EXCEPTION 'The keys of % are not maintained while session_replication_role is %; set it to origin.',
            "TableName", current_setting('session_replication_role')
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    SELECT count(*) INTO "EnabledCount"
    FROM pg_catalog.pg_trigger t
    WHERE t.tgrelid = format('public.%I', "TableName")::regclass
      AND t.tgname IN ('TR_' || "TableName" || '_Keys_AfterInsert', 'TR_' || "TableName" || '_Keys_AfterDelete',
                       'TR_' || "TableName" || '_Keys_AfterTruncate', 'TR_' || "TableName" || '_Keys_BeforeKeyUpdate')
      AND t.tgenabled IN ('O', 'A');

    IF "EnabledCount" <> 4 THEN
        RAISE EXCEPTION 'The keys triggers on % are missing or disabled (% of 4 enabled); enable them, then re-sync keys_% as the upgrade guide describes.',
            "TableName", "EnabledCount", "TableName"
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- The row-level trigger is cloned onto each partition, and a clone can be
    -- disabled on its own.
    SELECT count(*) INTO "DisabledClones"
    FROM pg_catalog.pg_trigger p
    JOIN pg_catalog.pg_trigger c ON c.tgparentid = p.oid
    WHERE p.tgrelid = format('public.%I', "TableName")::regclass
      AND p.tgname = 'TR_' || "TableName" || '_Keys_BeforeKeyUpdate'
      AND c.tgenabled NOT IN ('O', 'A');

    IF "DisabledClones" > 0 THEN
        RAISE EXCEPTION 'The keys trigger TR_%_Keys_BeforeKeyUpdate is disabled on % partition(s) of %; enable it there, then re-sync keys_% as the upgrade guide describes.',
            "TableName", "DisabledClones", "TableName", "TableName"
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;
END;
$$;

ALTER FUNCTION public."fnKeys_AssertMaintained"(text) OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."fnKeys_AssertMaintained"(text) TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."fnKeys_AssertMaintained"(text) FROM PUBLIC;

-- keys_ChargeEvents2: the id and partition key (StartTime) of every ChargeEvents2 row.
CREATE TABLE public."keys_ChargeEvents2" (
    "id" uuid NOT NULL,
    "StartTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_ChargeEvents2" OWNER TO geotabadapter_client;

-- Hold off writers to ChargeEvents2 from the fill until the script commits, so that no row
-- written in between is left without its key. The lock and the fill run in the block that adds
-- the primary key, so a fill that failed leaves no key for the post-check to find; only the
-- key's ALTER is in the duplicate-id handler.
DO $$
DECLARE
    "TableName" text;
    "DuplicateIds" bigint;
    "Counts" text;
BEGIN
    LOCK TABLE public."ChargeEvents2" IN SHARE ROW EXCLUSIVE MODE;
    INSERT INTO public."keys_ChargeEvents2" ("id", "StartTime")
    SELECT "id", "StartTime" FROM public."ChargeEvents2";
    BEGIN
        ALTER TABLE ONLY public."keys_ChargeEvents2"
            ADD CONSTRAINT "PK_keys_ChargeEvents2" PRIMARY KEY ("id") INCLUDE ("StartTime");
    EXCEPTION
        WHEN unique_violation THEN
            FOREACH "TableName" IN ARRAY ARRAY['ChargeEvents2', 'DriverChanges2', 'DutyStatusLogs2', 'DVIRLogs2', 'DVIRDefects2', 'DVIRDefectRemarks2', 'ExceptionEvents2', 'FuelAndEnergyUsed2', 'ShipmentLogs2'] LOOP
                EXECUTE format('SELECT count(*) FROM (SELECT "id" FROM public.%I GROUP BY "id" HAVING count(*) > 1) d',
                               "TableName") INTO "DuplicateIds";
                IF "DuplicateIds" > 0 THEN
                    "Counts" := concat_ws(', ', "Counts", format('%s %s', "TableName", "DuplicateIds"));
                END IF;
            END LOOP;
            RAISE EXCEPTION 'ERROR: Some ids are held more than once, each under different partition-key values, as an earlier version of the adapter could leave them (table and number of such ids: %). Remove the older copies as the 5.3.0.0 upgrade guide describes, then run this script again. Nothing has been changed.',
                "Counts";
    END;
END $$;

CREATE TRIGGER "TR_ChargeEvents2_Keys_AfterInsert" AFTER INSERT ON public."ChargeEvents2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_ChargeEvents2', 'StartTime');

CREATE TRIGGER "TR_ChargeEvents2_Keys_AfterDelete" AFTER DELETE ON public."ChargeEvents2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_ChargeEvents2', 'StartTime');

CREATE TRIGGER "TR_ChargeEvents2_Keys_AfterTruncate" AFTER TRUNCATE ON public."ChargeEvents2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_ChargeEvents2', 'StartTime');

CREATE TRIGGER "TR_ChargeEvents2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "StartTime" ON public."ChargeEvents2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_ChargeEvents2', 'StartTime');

-- keys_DriverChanges2: the id and partition key (DateTime) of every DriverChanges2 row.
CREATE TABLE public."keys_DriverChanges2" (
    "id" uuid NOT NULL,
    "DateTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_DriverChanges2" OWNER TO geotabadapter_client;

-- Hold off writers to DriverChanges2 from the fill until the script commits, so that no row
-- written in between is left without its key. The lock and the fill run in the block that adds
-- the primary key, so a fill that failed leaves no key for the post-check to find; only the
-- key's ALTER is in the duplicate-id handler.
DO $$
DECLARE
    "TableName" text;
    "DuplicateIds" bigint;
    "Counts" text;
BEGIN
    LOCK TABLE public."DriverChanges2" IN SHARE ROW EXCLUSIVE MODE;
    INSERT INTO public."keys_DriverChanges2" ("id", "DateTime")
    SELECT "id", "DateTime" FROM public."DriverChanges2";
    BEGIN
        ALTER TABLE ONLY public."keys_DriverChanges2"
            ADD CONSTRAINT "PK_keys_DriverChanges2" PRIMARY KEY ("id") INCLUDE ("DateTime");
    EXCEPTION
        WHEN unique_violation THEN
            FOREACH "TableName" IN ARRAY ARRAY['ChargeEvents2', 'DriverChanges2', 'DutyStatusLogs2', 'DVIRLogs2', 'DVIRDefects2', 'DVIRDefectRemarks2', 'ExceptionEvents2', 'FuelAndEnergyUsed2', 'ShipmentLogs2'] LOOP
                EXECUTE format('SELECT count(*) FROM (SELECT "id" FROM public.%I GROUP BY "id" HAVING count(*) > 1) d',
                               "TableName") INTO "DuplicateIds";
                IF "DuplicateIds" > 0 THEN
                    "Counts" := concat_ws(', ', "Counts", format('%s %s', "TableName", "DuplicateIds"));
                END IF;
            END LOOP;
            RAISE EXCEPTION 'ERROR: Some ids are held more than once, each under different partition-key values, as an earlier version of the adapter could leave them (table and number of such ids: %). Remove the older copies as the 5.3.0.0 upgrade guide describes, then run this script again. Nothing has been changed.',
                "Counts";
    END;
END $$;

CREATE TRIGGER "TR_DriverChanges2_Keys_AfterInsert" AFTER INSERT ON public."DriverChanges2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_DriverChanges2', 'DateTime');

CREATE TRIGGER "TR_DriverChanges2_Keys_AfterDelete" AFTER DELETE ON public."DriverChanges2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_DriverChanges2', 'DateTime');

CREATE TRIGGER "TR_DriverChanges2_Keys_AfterTruncate" AFTER TRUNCATE ON public."DriverChanges2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_DriverChanges2', 'DateTime');

CREATE TRIGGER "TR_DriverChanges2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "DateTime" ON public."DriverChanges2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_DriverChanges2', 'DateTime');

-- keys_DutyStatusLogs2: the id and partition key (DateTime) of every DutyStatusLogs2 row.
CREATE TABLE public."keys_DutyStatusLogs2" (
    "id" uuid NOT NULL,
    "DateTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_DutyStatusLogs2" OWNER TO geotabadapter_client;

-- Hold off writers to DutyStatusLogs2 from the fill until the script commits, so that no row
-- written in between is left without its key. The lock and the fill run in the block that adds
-- the primary key, so a fill that failed leaves no key for the post-check to find; only the
-- key's ALTER is in the duplicate-id handler.
DO $$
DECLARE
    "TableName" text;
    "DuplicateIds" bigint;
    "Counts" text;
BEGIN
    LOCK TABLE public."DutyStatusLogs2" IN SHARE ROW EXCLUSIVE MODE;
    INSERT INTO public."keys_DutyStatusLogs2" ("id", "DateTime")
    SELECT "id", "DateTime" FROM public."DutyStatusLogs2";
    BEGIN
        ALTER TABLE ONLY public."keys_DutyStatusLogs2"
            ADD CONSTRAINT "PK_keys_DutyStatusLogs2" PRIMARY KEY ("id") INCLUDE ("DateTime");
    EXCEPTION
        WHEN unique_violation THEN
            FOREACH "TableName" IN ARRAY ARRAY['ChargeEvents2', 'DriverChanges2', 'DutyStatusLogs2', 'DVIRLogs2', 'DVIRDefects2', 'DVIRDefectRemarks2', 'ExceptionEvents2', 'FuelAndEnergyUsed2', 'ShipmentLogs2'] LOOP
                EXECUTE format('SELECT count(*) FROM (SELECT "id" FROM public.%I GROUP BY "id" HAVING count(*) > 1) d',
                               "TableName") INTO "DuplicateIds";
                IF "DuplicateIds" > 0 THEN
                    "Counts" := concat_ws(', ', "Counts", format('%s %s', "TableName", "DuplicateIds"));
                END IF;
            END LOOP;
            RAISE EXCEPTION 'ERROR: Some ids are held more than once, each under different partition-key values, as an earlier version of the adapter could leave them (table and number of such ids: %). Remove the older copies as the 5.3.0.0 upgrade guide describes, then run this script again. Nothing has been changed.',
                "Counts";
    END;
END $$;

CREATE TRIGGER "TR_DutyStatusLogs2_Keys_AfterInsert" AFTER INSERT ON public."DutyStatusLogs2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_DutyStatusLogs2', 'DateTime');

CREATE TRIGGER "TR_DutyStatusLogs2_Keys_AfterDelete" AFTER DELETE ON public."DutyStatusLogs2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_DutyStatusLogs2', 'DateTime');

CREATE TRIGGER "TR_DutyStatusLogs2_Keys_AfterTruncate" AFTER TRUNCATE ON public."DutyStatusLogs2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_DutyStatusLogs2', 'DateTime');

CREATE TRIGGER "TR_DutyStatusLogs2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "DateTime" ON public."DutyStatusLogs2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_DutyStatusLogs2', 'DateTime');

-- keys_DVIRLogs2: the id and partition key (DateTime) of every DVIRLogs2 row.
CREATE TABLE public."keys_DVIRLogs2" (
    "id" uuid NOT NULL,
    "DateTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_DVIRLogs2" OWNER TO geotabadapter_client;

-- Hold off writers to DVIRLogs2 from the fill until the script commits, so that no row
-- written in between is left without its key. The lock and the fill run in the block that adds
-- the primary key, so a fill that failed leaves no key for the post-check to find; only the
-- key's ALTER is in the duplicate-id handler.
DO $$
DECLARE
    "TableName" text;
    "DuplicateIds" bigint;
    "Counts" text;
BEGIN
    LOCK TABLE public."DVIRLogs2" IN SHARE ROW EXCLUSIVE MODE;
    INSERT INTO public."keys_DVIRLogs2" ("id", "DateTime")
    SELECT "id", "DateTime" FROM public."DVIRLogs2";
    BEGIN
        ALTER TABLE ONLY public."keys_DVIRLogs2"
            ADD CONSTRAINT "PK_keys_DVIRLogs2" PRIMARY KEY ("id") INCLUDE ("DateTime");
    EXCEPTION
        WHEN unique_violation THEN
            FOREACH "TableName" IN ARRAY ARRAY['ChargeEvents2', 'DriverChanges2', 'DutyStatusLogs2', 'DVIRLogs2', 'DVIRDefects2', 'DVIRDefectRemarks2', 'ExceptionEvents2', 'FuelAndEnergyUsed2', 'ShipmentLogs2'] LOOP
                EXECUTE format('SELECT count(*) FROM (SELECT "id" FROM public.%I GROUP BY "id" HAVING count(*) > 1) d',
                               "TableName") INTO "DuplicateIds";
                IF "DuplicateIds" > 0 THEN
                    "Counts" := concat_ws(', ', "Counts", format('%s %s', "TableName", "DuplicateIds"));
                END IF;
            END LOOP;
            RAISE EXCEPTION 'ERROR: Some ids are held more than once, each under different partition-key values, as an earlier version of the adapter could leave them (table and number of such ids: %). Remove the older copies as the 5.3.0.0 upgrade guide describes, then run this script again. Nothing has been changed.',
                "Counts";
    END;
END $$;

CREATE TRIGGER "TR_DVIRLogs2_Keys_AfterInsert" AFTER INSERT ON public."DVIRLogs2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_DVIRLogs2', 'DateTime');

CREATE TRIGGER "TR_DVIRLogs2_Keys_AfterDelete" AFTER DELETE ON public."DVIRLogs2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_DVIRLogs2', 'DateTime');

CREATE TRIGGER "TR_DVIRLogs2_Keys_AfterTruncate" AFTER TRUNCATE ON public."DVIRLogs2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_DVIRLogs2', 'DateTime');

CREATE TRIGGER "TR_DVIRLogs2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "DateTime" ON public."DVIRLogs2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_DVIRLogs2', 'DateTime');

-- keys_DVIRDefects2: the id and partition key (DVIRLogDateTime) of every DVIRDefects2 row.
CREATE TABLE public."keys_DVIRDefects2" (
    "id" uuid NOT NULL,
    "DVIRLogDateTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_DVIRDefects2" OWNER TO geotabadapter_client;

-- Hold off writers to DVIRDefects2 from the fill until the script commits, so that no row
-- written in between is left without its key. The lock and the fill run in the block that adds
-- the primary key, so a fill that failed leaves no key for the post-check to find; only the
-- key's ALTER is in the duplicate-id handler.
DO $$
DECLARE
    "TableName" text;
    "DuplicateIds" bigint;
    "Counts" text;
BEGIN
    LOCK TABLE public."DVIRDefects2" IN SHARE ROW EXCLUSIVE MODE;
    INSERT INTO public."keys_DVIRDefects2" ("id", "DVIRLogDateTime")
    SELECT "id", "DVIRLogDateTime" FROM public."DVIRDefects2";
    BEGIN
        ALTER TABLE ONLY public."keys_DVIRDefects2"
            ADD CONSTRAINT "PK_keys_DVIRDefects2" PRIMARY KEY ("id") INCLUDE ("DVIRLogDateTime");
    EXCEPTION
        WHEN unique_violation THEN
            FOREACH "TableName" IN ARRAY ARRAY['ChargeEvents2', 'DriverChanges2', 'DutyStatusLogs2', 'DVIRLogs2', 'DVIRDefects2', 'DVIRDefectRemarks2', 'ExceptionEvents2', 'FuelAndEnergyUsed2', 'ShipmentLogs2'] LOOP
                EXECUTE format('SELECT count(*) FROM (SELECT "id" FROM public.%I GROUP BY "id" HAVING count(*) > 1) d',
                               "TableName") INTO "DuplicateIds";
                IF "DuplicateIds" > 0 THEN
                    "Counts" := concat_ws(', ', "Counts", format('%s %s', "TableName", "DuplicateIds"));
                END IF;
            END LOOP;
            RAISE EXCEPTION 'ERROR: Some ids are held more than once, each under different partition-key values, as an earlier version of the adapter could leave them (table and number of such ids: %). Remove the older copies as the 5.3.0.0 upgrade guide describes, then run this script again. Nothing has been changed.',
                "Counts";
    END;
END $$;

CREATE TRIGGER "TR_DVIRDefects2_Keys_AfterInsert" AFTER INSERT ON public."DVIRDefects2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_DVIRDefects2', 'DVIRLogDateTime');

CREATE TRIGGER "TR_DVIRDefects2_Keys_AfterDelete" AFTER DELETE ON public."DVIRDefects2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_DVIRDefects2', 'DVIRLogDateTime');

CREATE TRIGGER "TR_DVIRDefects2_Keys_AfterTruncate" AFTER TRUNCATE ON public."DVIRDefects2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_DVIRDefects2', 'DVIRLogDateTime');

CREATE TRIGGER "TR_DVIRDefects2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "DVIRLogDateTime" ON public."DVIRDefects2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_DVIRDefects2', 'DVIRLogDateTime');

-- keys_DVIRDefectRemarks2: the id and partition key (DVIRLogDateTime) of every DVIRDefectRemarks2 row.
CREATE TABLE public."keys_DVIRDefectRemarks2" (
    "id" uuid NOT NULL,
    "DVIRLogDateTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_DVIRDefectRemarks2" OWNER TO geotabadapter_client;

-- Hold off writers to DVIRDefectRemarks2 from the fill until the script commits, so that no row
-- written in between is left without its key. The lock and the fill run in the block that adds
-- the primary key, so a fill that failed leaves no key for the post-check to find; only the
-- key's ALTER is in the duplicate-id handler.
DO $$
DECLARE
    "TableName" text;
    "DuplicateIds" bigint;
    "Counts" text;
BEGIN
    LOCK TABLE public."DVIRDefectRemarks2" IN SHARE ROW EXCLUSIVE MODE;
    INSERT INTO public."keys_DVIRDefectRemarks2" ("id", "DVIRLogDateTime")
    SELECT "id", "DVIRLogDateTime" FROM public."DVIRDefectRemarks2";
    BEGIN
        ALTER TABLE ONLY public."keys_DVIRDefectRemarks2"
            ADD CONSTRAINT "PK_keys_DVIRDefectRemarks2" PRIMARY KEY ("id") INCLUDE ("DVIRLogDateTime");
    EXCEPTION
        WHEN unique_violation THEN
            FOREACH "TableName" IN ARRAY ARRAY['ChargeEvents2', 'DriverChanges2', 'DutyStatusLogs2', 'DVIRLogs2', 'DVIRDefects2', 'DVIRDefectRemarks2', 'ExceptionEvents2', 'FuelAndEnergyUsed2', 'ShipmentLogs2'] LOOP
                EXECUTE format('SELECT count(*) FROM (SELECT "id" FROM public.%I GROUP BY "id" HAVING count(*) > 1) d',
                               "TableName") INTO "DuplicateIds";
                IF "DuplicateIds" > 0 THEN
                    "Counts" := concat_ws(', ', "Counts", format('%s %s', "TableName", "DuplicateIds"));
                END IF;
            END LOOP;
            RAISE EXCEPTION 'ERROR: Some ids are held more than once, each under different partition-key values, as an earlier version of the adapter could leave them (table and number of such ids: %). Remove the older copies as the 5.3.0.0 upgrade guide describes, then run this script again. Nothing has been changed.',
                "Counts";
    END;
END $$;

CREATE TRIGGER "TR_DVIRDefectRemarks2_Keys_AfterInsert" AFTER INSERT ON public."DVIRDefectRemarks2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_DVIRDefectRemarks2', 'DVIRLogDateTime');

CREATE TRIGGER "TR_DVIRDefectRemarks2_Keys_AfterDelete" AFTER DELETE ON public."DVIRDefectRemarks2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_DVIRDefectRemarks2', 'DVIRLogDateTime');

CREATE TRIGGER "TR_DVIRDefectRemarks2_Keys_AfterTruncate" AFTER TRUNCATE ON public."DVIRDefectRemarks2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_DVIRDefectRemarks2', 'DVIRLogDateTime');

CREATE TRIGGER "TR_DVIRDefectRemarks2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "DVIRLogDateTime" ON public."DVIRDefectRemarks2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_DVIRDefectRemarks2', 'DVIRLogDateTime');

-- keys_ExceptionEvents2: the id and partition key (ActiveFrom) of every ExceptionEvents2 row.
CREATE TABLE public."keys_ExceptionEvents2" (
    "id" uuid NOT NULL,
    "ActiveFrom" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_ExceptionEvents2" OWNER TO geotabadapter_client;

-- Hold off writers to ExceptionEvents2 from the fill until the script commits, so that no row
-- written in between is left without its key. The lock and the fill run in the block that adds
-- the primary key, so a fill that failed leaves no key for the post-check to find; only the
-- key's ALTER is in the duplicate-id handler.
DO $$
DECLARE
    "TableName" text;
    "DuplicateIds" bigint;
    "Counts" text;
BEGIN
    LOCK TABLE public."ExceptionEvents2" IN SHARE ROW EXCLUSIVE MODE;
    INSERT INTO public."keys_ExceptionEvents2" ("id", "ActiveFrom")
    SELECT "id", "ActiveFrom" FROM public."ExceptionEvents2";
    BEGIN
        ALTER TABLE ONLY public."keys_ExceptionEvents2"
            ADD CONSTRAINT "PK_keys_ExceptionEvents2" PRIMARY KEY ("id") INCLUDE ("ActiveFrom");
    EXCEPTION
        WHEN unique_violation THEN
            FOREACH "TableName" IN ARRAY ARRAY['ChargeEvents2', 'DriverChanges2', 'DutyStatusLogs2', 'DVIRLogs2', 'DVIRDefects2', 'DVIRDefectRemarks2', 'ExceptionEvents2', 'FuelAndEnergyUsed2', 'ShipmentLogs2'] LOOP
                EXECUTE format('SELECT count(*) FROM (SELECT "id" FROM public.%I GROUP BY "id" HAVING count(*) > 1) d',
                               "TableName") INTO "DuplicateIds";
                IF "DuplicateIds" > 0 THEN
                    "Counts" := concat_ws(', ', "Counts", format('%s %s', "TableName", "DuplicateIds"));
                END IF;
            END LOOP;
            RAISE EXCEPTION 'ERROR: Some ids are held more than once, each under different partition-key values, as an earlier version of the adapter could leave them (table and number of such ids: %). Remove the older copies as the 5.3.0.0 upgrade guide describes, then run this script again. Nothing has been changed.',
                "Counts";
    END;
END $$;

CREATE TRIGGER "TR_ExceptionEvents2_Keys_AfterInsert" AFTER INSERT ON public."ExceptionEvents2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_ExceptionEvents2', 'ActiveFrom');

CREATE TRIGGER "TR_ExceptionEvents2_Keys_AfterDelete" AFTER DELETE ON public."ExceptionEvents2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_ExceptionEvents2', 'ActiveFrom');

CREATE TRIGGER "TR_ExceptionEvents2_Keys_AfterTruncate" AFTER TRUNCATE ON public."ExceptionEvents2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_ExceptionEvents2', 'ActiveFrom');

CREATE TRIGGER "TR_ExceptionEvents2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "ActiveFrom" ON public."ExceptionEvents2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_ExceptionEvents2', 'ActiveFrom');

-- keys_FuelAndEnergyUsed2: the id and partition key (DateTime) of every FuelAndEnergyUsed2 row.
CREATE TABLE public."keys_FuelAndEnergyUsed2" (
    "id" uuid NOT NULL,
    "DateTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_FuelAndEnergyUsed2" OWNER TO geotabadapter_client;

-- Hold off writers to FuelAndEnergyUsed2 from the fill until the script commits, so that no row
-- written in between is left without its key. The lock and the fill run in the block that adds
-- the primary key, so a fill that failed leaves no key for the post-check to find; only the
-- key's ALTER is in the duplicate-id handler.
DO $$
DECLARE
    "TableName" text;
    "DuplicateIds" bigint;
    "Counts" text;
BEGIN
    LOCK TABLE public."FuelAndEnergyUsed2" IN SHARE ROW EXCLUSIVE MODE;
    INSERT INTO public."keys_FuelAndEnergyUsed2" ("id", "DateTime")
    SELECT "id", "DateTime" FROM public."FuelAndEnergyUsed2";
    BEGIN
        ALTER TABLE ONLY public."keys_FuelAndEnergyUsed2"
            ADD CONSTRAINT "PK_keys_FuelAndEnergyUsed2" PRIMARY KEY ("id") INCLUDE ("DateTime");
    EXCEPTION
        WHEN unique_violation THEN
            FOREACH "TableName" IN ARRAY ARRAY['ChargeEvents2', 'DriverChanges2', 'DutyStatusLogs2', 'DVIRLogs2', 'DVIRDefects2', 'DVIRDefectRemarks2', 'ExceptionEvents2', 'FuelAndEnergyUsed2', 'ShipmentLogs2'] LOOP
                EXECUTE format('SELECT count(*) FROM (SELECT "id" FROM public.%I GROUP BY "id" HAVING count(*) > 1) d',
                               "TableName") INTO "DuplicateIds";
                IF "DuplicateIds" > 0 THEN
                    "Counts" := concat_ws(', ', "Counts", format('%s %s', "TableName", "DuplicateIds"));
                END IF;
            END LOOP;
            RAISE EXCEPTION 'ERROR: Some ids are held more than once, each under different partition-key values, as an earlier version of the adapter could leave them (table and number of such ids: %). Remove the older copies as the 5.3.0.0 upgrade guide describes, then run this script again. Nothing has been changed.',
                "Counts";
    END;
END $$;

CREATE TRIGGER "TR_FuelAndEnergyUsed2_Keys_AfterInsert" AFTER INSERT ON public."FuelAndEnergyUsed2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_FuelAndEnergyUsed2', 'DateTime');

CREATE TRIGGER "TR_FuelAndEnergyUsed2_Keys_AfterDelete" AFTER DELETE ON public."FuelAndEnergyUsed2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_FuelAndEnergyUsed2', 'DateTime');

CREATE TRIGGER "TR_FuelAndEnergyUsed2_Keys_AfterTruncate" AFTER TRUNCATE ON public."FuelAndEnergyUsed2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_FuelAndEnergyUsed2', 'DateTime');

CREATE TRIGGER "TR_FuelAndEnergyUsed2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "DateTime" ON public."FuelAndEnergyUsed2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_FuelAndEnergyUsed2', 'DateTime');

-- keys_ShipmentLogs2: the id and partition key (DateTime) of every ShipmentLogs2 row.
CREATE TABLE public."keys_ShipmentLogs2" (
    "id" uuid NOT NULL,
    "DateTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_ShipmentLogs2" OWNER TO geotabadapter_client;

-- Hold off writers to ShipmentLogs2 from the fill until the script commits, so that no row
-- written in between is left without its key. The lock and the fill run in the block that adds
-- the primary key, so a fill that failed leaves no key for the post-check to find; only the
-- key's ALTER is in the duplicate-id handler.
DO $$
DECLARE
    "TableName" text;
    "DuplicateIds" bigint;
    "Counts" text;
BEGIN
    LOCK TABLE public."ShipmentLogs2" IN SHARE ROW EXCLUSIVE MODE;
    INSERT INTO public."keys_ShipmentLogs2" ("id", "DateTime")
    SELECT "id", "DateTime" FROM public."ShipmentLogs2";
    BEGIN
        ALTER TABLE ONLY public."keys_ShipmentLogs2"
            ADD CONSTRAINT "PK_keys_ShipmentLogs2" PRIMARY KEY ("id") INCLUDE ("DateTime");
    EXCEPTION
        WHEN unique_violation THEN
            FOREACH "TableName" IN ARRAY ARRAY['ChargeEvents2', 'DriverChanges2', 'DutyStatusLogs2', 'DVIRLogs2', 'DVIRDefects2', 'DVIRDefectRemarks2', 'ExceptionEvents2', 'FuelAndEnergyUsed2', 'ShipmentLogs2'] LOOP
                EXECUTE format('SELECT count(*) FROM (SELECT "id" FROM public.%I GROUP BY "id" HAVING count(*) > 1) d',
                               "TableName") INTO "DuplicateIds";
                IF "DuplicateIds" > 0 THEN
                    "Counts" := concat_ws(', ', "Counts", format('%s %s', "TableName", "DuplicateIds"));
                END IF;
            END LOOP;
            RAISE EXCEPTION 'ERROR: Some ids are held more than once, each under different partition-key values, as an earlier version of the adapter could leave them (table and number of such ids: %). Remove the older copies as the 5.3.0.0 upgrade guide describes, then run this script again. Nothing has been changed.',
                "Counts";
    END;
END $$;

CREATE TRIGGER "TR_ShipmentLogs2_Keys_AfterInsert" AFTER INSERT ON public."ShipmentLogs2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_ShipmentLogs2', 'DateTime');

CREATE TRIGGER "TR_ShipmentLogs2_Keys_AfterDelete" AFTER DELETE ON public."ShipmentLogs2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_ShipmentLogs2', 'DateTime');

CREATE TRIGGER "TR_ShipmentLogs2_Keys_AfterTruncate" AFTER TRUNCATE ON public."ShipmentLogs2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_ShipmentLogs2', 'DateTime');

CREATE TRIGGER "TR_ShipmentLogs2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "DateTime" ON public."ShipmentLogs2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_ShipmentLogs2', 'DateTime');

-- Update spMerge_stg_ChargeEvents2 function (change 9).
CREATE OR REPLACE FUNCTION public."spMerge_stg_ChargeEvents2"() RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description:
--  Upserts records from the stg_ChargeEvents2 staging table to the ChargeEvents2
--  table and then truncates the staging table. Handles changes to the StartTime
--  (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--  - Uses a multi-step process (DELETE movers + MERGE) within a transaction.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless keys_ChargeEvents2 is being maintained.
    PERFORM public."fnKeys_AssertMaintained"('ChargeEvents2');


	-- Create temporary table to store IDs of any records where "StartTime" has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "StartTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "StartTime")
    );
	
    -- De-duplicate staging table by selecting the latest record per "id".
    -- Uses DISTINCT ON to keep only the latest record per "id", ordering by RecordLastChangedUtc descending.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_ChargeEvents2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Index the temp table for efficient joins and conflict detection.
    -- Index on "id" for identifying movers.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    -- Index on ("StartTime", "id") for the INSERT ... ON CONFLICT.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("StartTime", "id");
    ANALYZE "TMP_DeduplicatedStaging";

	-- Identify records where StartTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "StartTime")
    SELECT s."id", k."StartTime"
    FROM "TMP_DeduplicatedStaging" s
    JOIN public."keys_ChargeEvents2" k ON k."id" = s."id"
    WHERE s."StartTime" <> k."StartTime";

	-- Delete the old versions of these records from the target table.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";
        DELETE FROM public."ChargeEvents2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."StartTime" = m."StartTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- "Movers" will be inserted because their old versions were deleted.
    -- Existing records (non-movers) with matching ("StartTime", "id") will be updated if data changed.
    -- Entirely new records will be inserted.
    INSERT INTO public."ChargeEvents2" AS d (
        "id",
        "GeotabId",
        "ChargeIsEstimated",
        "ChargeType",
        "DeviceId",
        "DurationTicks",
        "EndStateOfCharge",
        "EnergyConsumedKwh",
        "EnergyUsedSinceLastChargeKwh",
        "Latitude",
        "Longitude",
        "MaxACVoltage",
        "MeasuredBatteryEnergyInKwh",
        "MeasuredBatteryEnergyOutKwh",
        "MeasuredOnBoardChargerEnergyInKwh",
        "MeasuredOnBoardChargerEnergyOutKwh",
        "PeakPowerKw",
        "StartStateOfCharge",
        "StartTime",
        "TripStop",
        "Version",
        "RecordLastChangedUtc"
    )
    SELECT
        s."id",
        s."GeotabId",
        s."ChargeIsEstimated",
        s."ChargeType",
        s."DeviceId",
        s."DurationTicks",
        s."EndStateOfCharge",
        s."EnergyConsumedKwh",
        s."EnergyUsedSinceLastChargeKwh",
        s."Latitude",
        s."Longitude",
        s."MaxACVoltage",
        s."MeasuredBatteryEnergyInKwh",
        s."MeasuredBatteryEnergyOutKwh",
        s."MeasuredOnBoardChargerEnergyInKwh",
        s."MeasuredOnBoardChargerEnergyOutKwh",
        s."PeakPowerKw",
        s."StartStateOfCharge",
        s."StartTime",
        s."TripStop",
        s."Version",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("StartTime", "id") -- Conflict on the full Primary Key of ChargeEvents2
    DO UPDATE SET
		-- "StartTime" and "id" excluded since they are subject of ON CONFLICT.	
        "GeotabId" = EXCLUDED."GeotabId",
        "ChargeIsEstimated" = EXCLUDED."ChargeIsEstimated",
        "ChargeType" = EXCLUDED."ChargeType",
        "DeviceId" = EXCLUDED."DeviceId",
        "DurationTicks" = EXCLUDED."DurationTicks",
        "EndStateOfCharge" = EXCLUDED."EndStateOfCharge",
        "EnergyConsumedKwh" = EXCLUDED."EnergyConsumedKwh",
        "EnergyUsedSinceLastChargeKwh" = EXCLUDED."EnergyUsedSinceLastChargeKwh",
        "Latitude" = EXCLUDED."Latitude",
        "Longitude" = EXCLUDED."Longitude",
        "MaxACVoltage" = EXCLUDED."MaxACVoltage",
        "MeasuredBatteryEnergyInKwh" = EXCLUDED."MeasuredBatteryEnergyInKwh",
        "MeasuredBatteryEnergyOutKwh" = EXCLUDED."MeasuredBatteryEnergyOutKwh",
        "MeasuredOnBoardChargerEnergyInKwh" = EXCLUDED."MeasuredOnBoardChargerEnergyInKwh",
        "MeasuredOnBoardChargerEnergyOutKwh" = EXCLUDED."MeasuredOnBoardChargerEnergyOutKwh",
        "PeakPowerKw" = EXCLUDED."PeakPowerKw",
        "StartStateOfCharge" = EXCLUDED."StartStateOfCharge",
        "TripStop" = EXCLUDED."TripStop",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
        OR d."ChargeIsEstimated" IS DISTINCT FROM EXCLUDED."ChargeIsEstimated"
        OR d."ChargeType" IS DISTINCT FROM EXCLUDED."ChargeType"
        OR d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId"
        OR d."DurationTicks" IS DISTINCT FROM EXCLUDED."DurationTicks"
        OR d."EndStateOfCharge" IS DISTINCT FROM EXCLUDED."EndStateOfCharge"
        OR d."EnergyConsumedKwh" IS DISTINCT FROM EXCLUDED."EnergyConsumedKwh"
        OR d."EnergyUsedSinceLastChargeKwh" IS DISTINCT FROM EXCLUDED."EnergyUsedSinceLastChargeKwh"
        OR d."Latitude" IS DISTINCT FROM EXCLUDED."Latitude"
        OR d."Longitude" IS DISTINCT FROM EXCLUDED."Longitude"
        OR d."MaxACVoltage" IS DISTINCT FROM EXCLUDED."MaxACVoltage"
        OR d."MeasuredBatteryEnergyInKwh" IS DISTINCT FROM EXCLUDED."MeasuredBatteryEnergyInKwh"
        OR d."MeasuredBatteryEnergyOutKwh" IS DISTINCT FROM EXCLUDED."MeasuredBatteryEnergyOutKwh"
        OR d."MeasuredOnBoardChargerEnergyInKwh" IS DISTINCT FROM EXCLUDED."MeasuredOnBoardChargerEnergyInKwh"
        OR d."MeasuredOnBoardChargerEnergyOutKwh" IS DISTINCT FROM EXCLUDED."MeasuredOnBoardChargerEnergyOutKwh"
        OR d."PeakPowerKw" IS DISTINCT FROM EXCLUDED."PeakPowerKw"
        OR d."StartStateOfCharge" IS DISTINCT FROM EXCLUDED."StartStateOfCharge"
        OR d."TripStop" IS DISTINCT FROM EXCLUDED."TripStop"
        OR d."Version" IS DISTINCT FROM EXCLUDED."Version";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_ChargeEvents2";

    -- Drop temporary tables.
	DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
	DROP TABLE IF EXISTS "TMP_MovedRecordIds";

EXCEPTION
    WHEN OTHERS THEN
        -- Ensure temporary table cleanup on error.
        DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
        DROP TABLE IF EXISTS "TMP_MovedRecordIds";
        -- Rethrow the error.
        RAISE;
END;
$$;

ALTER FUNCTION public."spMerge_stg_ChargeEvents2"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_ChargeEvents2"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_ChargeEvents2"() FROM PUBLIC;

-- Update spMerge_stg_DriverChanges2 function (change 9).
CREATE OR REPLACE FUNCTION public."spMerge_stg_DriverChanges2"() RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DriverChanges2 staging table to the DriverChanges2
--   table and then truncates the staging table. Handles changes to the DateTime
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless keys_DriverChanges2 is being maintained.
    PERFORM public."fnKeys_AssertMaintained"('DriverChanges2');

    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "DateTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "DateTime")
    );	

    -- De-duplicate staging table by selecting the latest record per "id".
    -- Uses DISTINCT ON to keep only the latest record per "id" based.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_DriverChanges2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    ANALYZE "TMP_DeduplicatedStaging";

    -- Identify records where DateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "DateTime")
    SELECT s."id", k."DateTime"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."keys_DriverChanges2" k ON k."id" = s."id"
    WHERE s."DateTime" IS DISTINCT FROM k."DateTime";

    -- Delete the old versions of these records from the target table, only when records moved: a DELETE ... USING
    -- plans, and so locks, every partition of the table and its indexes, even when the list is empty.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";
        DELETE FROM public."DriverChanges2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."DateTime" = m."DateTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- Inserts new records AND records whose DateTime changed (deleted above).
    INSERT INTO public."DriverChanges2" AS d (
        "id",
        "GeotabId",
        "DateTime",
        "DeviceId",
        "DriverId",
        "Type",
        "Version",
        "RecordLastChangedUtc"
    )
    SELECT
        s."id",
        s."GeotabId",
        s."DateTime",
        s."DeviceId",
        s."DriverId",
        s."Type",
        s."Version",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("id", "DateTime")
    DO UPDATE SET
		-- "id" and "DateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.	
        "GeotabId" = EXCLUDED."GeotabId",
        "DeviceId" = EXCLUDED."DeviceId",
        "DriverId" = EXCLUDED."DriverId",
        "Type" = EXCLUDED."Type",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc" -- Always update the timestamp
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
        d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId" OR
        d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId" OR
        d."Type" IS DISTINCT FROM EXCLUDED."Type" OR
        d."Version" IS DISTINCT FROM EXCLUDED."Version";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_DriverChanges2";

    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

EXCEPTION 
	WHEN OTHERS THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
		DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
		
		-- Re-raise the original error to be caught by the calling application, if necessary.
		RAISE; 
END;
$$;

ALTER FUNCTION public."spMerge_stg_DriverChanges2"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_DriverChanges2"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_DriverChanges2"() FROM PUBLIC;

-- Update spMerge_stg_DVIRDefectRemarks2 function (change 9).
CREATE OR REPLACE FUNCTION public."spMerge_stg_DVIRDefectRemarks2"()
    RETURNS void
    LANGUAGE plpgsql
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DVIRDefectRemarks2 staging table to the DVIRDefectRemarks2 
--   table and then truncates the staging table. Handles changes to the DVIRLogDateTime 
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless keys_DVIRDefectRemarks2 is being maintained.
    PERFORM public."fnKeys_AssertMaintained"('DVIRDefectRemarks2');

    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "DVIRLogDateTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "DVIRLogDateTime")
    );	

    -- De-duplicate staging table by selecting the latest record per "id".
    -- Uses DISTINCT ON to keep only the latest record per "id" based.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_DVIRDefectRemarks2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    ANALYZE "TMP_DeduplicatedStaging";

    -- Identify records where DVIRLogDateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "DVIRLogDateTime")
    SELECT s."id", k."DVIRLogDateTime"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."keys_DVIRDefectRemarks2" k ON k."id" = s."id"
    WHERE s."DVIRLogDateTime" IS DISTINCT FROM k."DVIRLogDateTime";

    -- Delete the old versions of these records from the target table, only when records moved: a DELETE ... USING
    -- plans, and so locks, every partition of the table and its indexes, even when the list is empty.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";
        DELETE FROM public."DVIRDefectRemarks2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."DVIRLogDateTime" = m."DVIRLogDateTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- Inserts new records AND records whose DVIRLogDateTime changed (deleted above).
    INSERT INTO public."DVIRDefectRemarks2" AS d (
        "id", 
		"GeotabId", 
		"DVIRDefectId", 
		"DVIRLogDateTime", 
		"DateTime",
        "Remark", 
		"RemarkUserId", 
		"RecordLastChangedUtc"
    )
    SELECT
        s."id", 
		s."GeotabId", 
		s."DVIRDefectId", 
		s."DVIRLogDateTime", 
		s."DateTime",
        s."Remark", 
		s."RemarkUserId", 
		s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DVIRLogDateTime", "id")
    DO UPDATE SET
		-- "id" and "DVIRLogDateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DVIRLogDateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.		
        "GeotabId" = EXCLUDED."GeotabId",
        "DVIRDefectId" = EXCLUDED."DVIRDefectId",
        "DateTime" = EXCLUDED."DateTime",
        "Remark" = EXCLUDED."Remark",
        "RemarkUserId" = EXCLUDED."RemarkUserId",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
        d."DVIRDefectId" IS DISTINCT FROM EXCLUDED."DVIRDefectId" OR
        d."DateTime" IS DISTINCT FROM EXCLUDED."DateTime" OR
        d."Remark" IS DISTINCT FROM EXCLUDED."Remark" OR
        d."RemarkUserId" IS DISTINCT FROM EXCLUDED."RemarkUserId";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_DVIRDefectRemarks2";

    -- Clean up temporary tables.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

EXCEPTION
    WHEN OTHERS THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
		DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
		
		-- Re-raise the original error to be caught by the calling application, if necessary.
		RAISE; 
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_DVIRDefectRemarks2"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_DVIRDefectRemarks2"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_DVIRDefectRemarks2"() FROM PUBLIC;

-- Update spMerge_stg_FuelAndEnergyUsed2 function (change 9).
CREATE OR REPLACE FUNCTION public."spMerge_stg_FuelAndEnergyUsed2"()
    RETURNS void
    LANGUAGE plpgsql
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_FuelAndEnergyUsed2 staging table to the FuelAndEnergyUsed2
--   table and then truncates the staging table. Handles changes to the DateTime
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless keys_FuelAndEnergyUsed2 is being maintained.
    PERFORM public."fnKeys_AssertMaintained"('FuelAndEnergyUsed2');

    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "DateTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "DateTime")
    );

    -- De-duplicate staging table by selecting the latest record per "id".
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_FuelAndEnergyUsed2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    ANALYZE "TMP_DeduplicatedStaging";

    -- Identify records where DateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "DateTime")
    SELECT s."id", k."DateTime"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."keys_FuelAndEnergyUsed2" k ON k."id" = s."id"
    WHERE s."DateTime" IS DISTINCT FROM k."DateTime";

    -- Delete the old versions of these records from the target table, only when records moved: a DELETE ... USING
    -- plans, and so locks, every partition of the table and its indexes, even when the list is empty.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";
        DELETE FROM public."FuelAndEnergyUsed2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."DateTime" = m."DateTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- Inserts new records AND records whose DateTime changed (deleted above).
    INSERT INTO public."FuelAndEnergyUsed2" AS d 
	(
        "id", 
		"GeotabId", 
		"DateTime", 
		"DeviceId", 
		"TotalEnergyUsedKwh", 
		"TotalFuelUsed",
        "TotalIdlingEnergyUsedKwh", 
		"TotalIdlingFuelUsedL", 
		"Version", 
		"RecordLastChangedUtc"
    )
    SELECT
        s."id", 
		s."GeotabId", 
		s."DateTime", 
		s."DeviceId", 
		s."TotalEnergyUsedKwh", 
		s."TotalFuelUsed",
        s."TotalIdlingEnergyUsedKwh", 
		s."TotalIdlingFuelUsedL", 
		s."Version", 
		s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DateTime", "id")
    DO UPDATE SET
		-- "id" and "DateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.		
        "GeotabId" = EXCLUDED."GeotabId",
        "DeviceId" = EXCLUDED."DeviceId",
        "TotalEnergyUsedKwh" = EXCLUDED."TotalEnergyUsedKwh",
        "TotalFuelUsed" = EXCLUDED."TotalFuelUsed",
        "TotalIdlingEnergyUsedKwh" = EXCLUDED."TotalIdlingEnergyUsedKwh",
        "TotalIdlingFuelUsedL" = EXCLUDED."TotalIdlingFuelUsedL",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc" -- Always update the timestamp
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
        d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId" OR
        d."TotalEnergyUsedKwh" IS DISTINCT FROM EXCLUDED."TotalEnergyUsedKwh" OR
        d."TotalFuelUsed" IS DISTINCT FROM EXCLUDED."TotalFuelUsed" OR
        d."TotalIdlingEnergyUsedKwh" IS DISTINCT FROM EXCLUDED."TotalIdlingEnergyUsedKwh" OR
        d."TotalIdlingFuelUsedL" IS DISTINCT FROM EXCLUDED."TotalIdlingFuelUsedL" OR
        d."Version" IS DISTINCT FROM EXCLUDED."Version";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_FuelAndEnergyUsed2";

    -- Clean up temporary tables.
	DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

EXCEPTION
    WHEN OTHERS THEN
        -- Ensure temporary tables are cleaned up on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
        DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
        
        -- Re-raise the original error to be caught by the calling application.
        RAISE;
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_FuelAndEnergyUsed2"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_FuelAndEnergyUsed2"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_FuelAndEnergyUsed2"() FROM PUBLIC;

-- Update spMerge_stg_ShipmentLogs2 function (change 9).
CREATE OR REPLACE FUNCTION public."spMerge_stg_ShipmentLogs2"()
    RETURNS void
    LANGUAGE plpgsql
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_ShipmentLogs2 staging table to the ShipmentLogs2
--   table and then truncates the staging table. Handles changes to the DateTime
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless keys_ShipmentLogs2 is being maintained.
    PERFORM public."fnKeys_AssertMaintained"('ShipmentLogs2');

    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "DateTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "DateTime")
    );

    -- De-duplicate staging table by selecting the latest record per "id" using
	-- DISTINCT ON, ordered by "RecordLastChangedUtc" descending.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_ShipmentLogs2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    ANALYZE "TMP_DeduplicatedStaging";

    -- Identify records where DateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "DateTime")
    SELECT s."id", k."DateTime"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."keys_ShipmentLogs2" k ON k."id" = s."id"
    WHERE s."DateTime" IS DISTINCT FROM k."DateTime";

    -- Delete the old versions of these "mover" records from the target table, only when records moved: a DELETE ... USING
    -- plans, and so locks, every partition of the table and its indexes, even when the list is empty.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";
        DELETE FROM public."ShipmentLogs2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."DateTime" = m."DateTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- Inserts new records AND records whose DateTime changed (deleted above).
    INSERT INTO public."ShipmentLogs2" AS d (
        "id",
		"GeotabId",
		"ActiveFrom",
		"ActiveTo",
		"Commodity",
		"DateTime",
		"DeviceId",
		"DocumentNumber",
		"DriverId",
		"ShipperName",
		"Version",
		"RecordLastChangedUtc"
    )
    SELECT
        s."id",
		s."GeotabId",
		s."ActiveFrom",
		s."ActiveTo",
		s."Commodity",
		s."DateTime",
		s."DeviceId",
		s."DocumentNumber",
		s."DriverId",
		s."ShipperName",
		s."Version",
		s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DateTime", "id")
	DO UPDATE SET
		-- "id" and "DateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.
        "GeotabId" = EXCLUDED."GeotabId",
        "ActiveFrom" = EXCLUDED."ActiveFrom",
        "ActiveTo" = EXCLUDED."ActiveTo",
        "Commodity" = EXCLUDED."Commodity",
        "DeviceId" = EXCLUDED."DeviceId",
        "DocumentNumber" = EXCLUDED."DocumentNumber",
        "DriverId" = EXCLUDED."DriverId",
        "ShipperName" = EXCLUDED."ShipperName",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
		d."ActiveFrom" IS DISTINCT FROM EXCLUDED."ActiveFrom" OR
		d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo" OR
		d."Commodity" IS DISTINCT FROM EXCLUDED."Commodity" OR
		d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId" OR
		d."DocumentNumber" IS DISTINCT FROM EXCLUDED."DocumentNumber" OR
		d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId" OR
		d."ShipperName" IS DISTINCT FROM EXCLUDED."ShipperName" OR
		d."Version" IS DISTINCT FROM EXCLUDED."Version";
		-- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_ShipmentLogs2";

    -- Clean up temporary tables.
	DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

EXCEPTION
	WHEN OTHERS THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
		DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

		-- Re-raise the original error to be caught by the calling application, if necessary.
		RAISE;
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_ShipmentLogs2"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_ShipmentLogs2"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_ShipmentLogs2"() FROM PUBLIC;

DO $$
DECLARE
    "TableName" text;
BEGIN
    FOREACH "TableName" IN ARRAY ARRAY['ChargeEvents2', 'DriverChanges2', 'DutyStatusLogs2', 'DVIRLogs2', 'DVIRDefects2', 'DVIRDefectRemarks2', 'ExceptionEvents2', 'FuelAndEnergyUsed2', 'ShipmentLogs2'] LOOP
        PERFORM public."fnKeys_AssertMaintained"("TableName");
        IF to_regclass(format('public.%I', 'keys_' || "TableName")) IS NULL
           -- The primary key exists only if the table's fill and duplicate-id refusal both
           -- passed: keep this test, the guard relies on it.
           OR NOT EXISTS (SELECT 1 FROM pg_catalog.pg_constraint
                          WHERE conrelid = to_regclass(format('public.%I', 'keys_' || "TableName"))
                            AND contype = 'p')
           OR position(format('public."keys_%s"', "TableName") IN
                       pg_get_functiondef(format('public.%I()', 'spMerge_stg_' || "TableName")::regprocedure)) = 0 THEN
            RAISE EXCEPTION 'ERROR: The keys of % were not set up. Nothing has been changed; fix the cause and run this script again.',
                "TableName";
        END IF;
    END LOOP;
    INSERT INTO "TMP_UpgradeChecksPassed" VALUES ('keys tables');
END $$;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<
-- [END] Keys tables of the partitioned tables with merges

-- [START] Level 2 maintenance view: catalog estimate first
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Replace vwStatsForLevel2DBMaintenance (change 13). This definition is kept identical
-- to the one in PG_CumulativeSchemaCreation.sql, which is what a new installation
-- executes. CREATE OR REPLACE VIEW keeps the view's owner and grants; the new column,
-- IndexBloatRatioMeasured, comes last, which it allows.
-- The view lists every valid B-tree index in public with its bloat ratio: free space /
-- length. The adapter creates only B-tree indexes. pgstattuple, which measures that
-- ratio, raises an error for a BRIN, GIN or SP-GiST index, or an extension's; on
-- PostgreSQL minor releases before 13.23, 14.20, 15.15, 16.11, 17.7 and 18.1 it can for a hash
-- or GiST index too (an empty page, which a hash index gains as it grows); and it does
-- for an invalid index of any kind, such as one that a CREATE INDEX CONCURRENTLY or
-- REINDEX INDEX CONCURRENTLY that failed leaves behind. Before version 5.3.0.0 the view
-- listed every index, so one such index, which a customer may add, failed every read of
-- the view, and so every Level 2 run. Level 2 maintenance now leaves every index but a
-- valid B-tree alone. Drop an invalid index, or rebuild it with REINDEX.
-- Indexes of tables whose names begin with stg_ (the staging tables) are left out: each
-- merge function empties its staging table with TRUNCATE TABLE, so rebuilding one of its
-- indexes is pointless. Before version 5.3.0.0 they were listed, and the group and rule
-- processors, which didn't pause for Level 2 maintenance then, could be merging into
-- one.
-- pgstattuple, which measures that ratio, reads the whole index, and Level 2 maintenance
-- reads this view while the adapter's other services are paused. So the view first
-- estimates, from the catalog alone (pg_class, pg_index and pg_stats), the most free
-- space each index could hold, and calls pgstattuple only for an index whose estimate
-- exceeds 0.25 or can't be made. Every other row carries the estimate, with
-- IndexBloatRatioMeasured false, and the adapter rebuilds only measured rows.
-- The estimate is designed to err high: it counts the least space the index's entries
-- can take, and takes the rest of its pages, after the metapage, as free. So:
--   - each entry is counted as its 8-byte header and 4-byte line pointer plus the
--     average width of its key columns, with no alignment padding and no null bitmap,
--     by the type the index stores each as (a name column, for one, is stored as a
--     string of its own length, not in 64 bytes). A variable-width key column is
--     counted only where the index can't compress it (it may compress a value of over
--     510 bytes): a varchar or char column whose longest value fits in 510 bytes. Any
--     other is counted as no bytes;
--   - every page after the metapage is counted as 8,192 bytes free less its entries,
--     as pgstattuple counts a deleted or unused page as wholly free, so page headers,
--     internal pages and the high key on each page count as free space too;
--   - deduplication may store a repeated key once, with a 6-byte heap pointer for each
--     row. In a unique index whose key columns are all NOT NULL only the old versions
--     of rows repeat, so its entries beyond the table's row count are taken to be 6
--     bytes each. Any other index is taken to hold as few distinct keys as it can, the
--     largest n_distinct of any one of its key columns, or is measured when a key
--     column's n_distinct has been set by hand (ALTER TABLE ... SET (n_distinct = ...);
--     after resetting it, run ANALYZE, as pg_stats keeps the value set until then).
--     n_distinct comes from ANALYZE's sample, and can be too high on a table far larger
--     than the sample: one with more rows than the sample's size squared, divided by 20
--     (45 million at the default statistics target of 100). Measuring every such index
--     on every run would read most of a large database's indexes, so such an index
--     carries its estimate, and also has a day of the week (UTC), chosen by a hash of
--     its oid. It is measured when that day falls after the date of the last successful
--     Level 2 run (in DBMaintenanceLogs2), up to and including today: on the nightly
--     default, on its day each week; after a night without a successful run, on the
--     next run; and on every run when there has been no successful run for a week or
--     more, or none yet. So an estimate too low there delays a rebuild by about a week,
--     and by another week each time the run that measures it stops at the window's end
--     before reaching it. The dates compare the adapter's clock (StartTimeUtc) with the
--     database server's (now()): keep the two in step.
-- A partial index
-- (ANALYZE only estimates, from a sample, how many rows it holds), an index on a table
-- never analyzed, one with a key column that pg_stats doesn't describe (an expression,
-- say), and one whose entries the estimate finds would fill its pages (its inputs are
-- then wrong) have no estimate and are measured. A B-tree of one page holds only its
-- metapage and is given 0. The estimate trusts the statistics that VACUUM and ANALYZE
-- keep: the gap between the cutoff and the rebuild threshold absorbs a row count about
-- 7% too high, but not statistics that are wrong in other ways. The estimate keeps its
-- own B-tree test (is_btree), which the filter above already ensures, so that it can
-- never apply to an index of another kind.
-- The cutoff, 0.25, must stay at or below the adapter's rebuild threshold of 0.3: an
-- index whose ratio lay between the two would carry its estimate, never be measured,
-- and so never be rebuilt. pg_stats shows a table's statistics to a role that may read
-- the table, as the adapter's role, which owns the tables, may: it needs no new grant.
CREATE OR REPLACE VIEW public."vwStatsForLevel2DBMaintenance" AS
 WITH index_info AS (
         SELECT i.schemaname,
            i.relname AS tablename,
            i.indexrelname AS indexname,
            i.indexrelid AS index_oid,
            i.relid AS table_oid,
            x.indisunique,
            x.indkey,
            (am.amname = 'btree'::name) AS is_btree,
            (x.indpred IS NOT NULL) AS is_partial,
            ic.reltuples AS index_tuples,
            tc.reltuples AS table_tuples,
            pg_relation_size((i.indexrelid)::regclass) AS index_size_bytes
           FROM ((((pg_stat_user_indexes i
             JOIN pg_index x ON ((x.indexrelid = i.indexrelid)))
             JOIN pg_class ic ON ((ic.oid = i.indexrelid)))
             JOIN pg_class tc ON ((tc.oid = i.relid)))
             JOIN pg_am am ON ((am.oid = ic.relam)))
          WHERE ((i.schemaname = 'public'::name) AND (i.relname !~ '^stg_'::text) AND (am.amname = 'btree'::name) AND x.indisvalid)
        ), key_stats AS (
         SELECT ii.index_oid,
            count(*) AS key_columns,
            count(s.avg_width) AS key_columns_with_stats,
            sum(
                CASE
                    WHEN ((t.typlen > 0) OR ((t.typname = ANY (ARRAY['varchar'::name, 'bpchar'::name])) AND (ia.atttypmod > 4) AND ((((ia.atttypmod - 4) * 4) + 4) <= 510))) THEN ((s.avg_width)::double precision * ((1)::double precision - s.null_frac))
                    ELSE (0)::double precision
                END) AS key_bytes,
            bool_and(a.attnotnull) AS key_columns_not_null,
            bool_or(COALESCE(((a.attoptions)::text ~~ '%n_distinct=%'::text), false)) AS n_distinct_set_by_hand,
            max(
                CASE
                    WHEN (s.n_distinct < (0)::double precision) THEN ((- s.n_distinct) * ii.table_tuples)
                    ELSE s.n_distinct
                END) AS min_distinct_keys,
            min(COALESCE(NULLIF((a.attstattarget)::integer, '-1'::integer), (current_setting('default_statistics_target'::text))::integer)) AS statistics_target
           FROM (((((index_info ii
             CROSS JOIN LATERAL unnest((ii.indkey)::smallint[]) WITH ORDINALITY k(attnum, ord))
             LEFT JOIN pg_attribute a ON (((a.attrelid = ii.table_oid) AND (a.attnum = k.attnum) AND (k.attnum > 0))))
             LEFT JOIN pg_attribute ia ON (((ia.attrelid = ii.index_oid) AND (ia.attnum = k.ord))))
             LEFT JOIN pg_type t ON ((t.oid = ia.atttypid)))
             LEFT JOIN pg_stats s ON (((s.schemaname = ii.schemaname) AND (s.tablename = ii.tablename) AND (s.attname = a.attname) AND (NOT s.inherited))))
          GROUP BY ii.index_oid
        ), live_bytes AS (
         SELECT ii.schemaname,
            ii.tablename,
            ii.indexname,
            ii.index_oid,
            ii.index_size_bytes,
            (ii.is_btree AND (NOT ii.is_partial)) AS estimable,
            ((NOT (ii.indisunique AND ks.key_columns_not_null)) AND (ii.table_tuples > ((((300 * ks.statistics_target))::double precision ^ (2)::double precision) / (20)::double precision))) AS distinct_count_untrusted,
                CASE
                    WHEN ((ii.index_tuples < (0)::double precision) OR (ii.table_tuples < (0)::double precision) OR (ks.key_columns_with_stats < ks.key_columns)) THEN NULL::double precision
                    WHEN (ii.indisunique AND ks.key_columns_not_null) THEN ((LEAST(ii.index_tuples, ii.table_tuples) * ((12)::double precision + ks.key_bytes)) + (GREATEST((ii.index_tuples - ii.table_tuples), (0)::double precision) * (6)::double precision))
                    WHEN ks.n_distinct_set_by_hand THEN NULL::double precision
                    ELSE LEAST((ii.index_tuples * ((12)::double precision + ks.key_bytes)), ((LEAST(ks.min_distinct_keys, ii.index_tuples) * ((12)::double precision + ks.key_bytes)) + (GREATEST((ii.index_tuples - ks.min_distinct_keys), (0)::double precision) * (6)::double precision)))
                END AS min_live_bytes
           FROM (index_info ii
             JOIN key_stats ks ON ((ks.index_oid = ii.index_oid)))
        ), last_level2_run AS (
         SELECT ((max(l."StartTimeUtc"))::date) AS last_date,
            ((now() AT TIME ZONE 'UTC'::text))::date AS today
           FROM public."DBMaintenanceLogs2" l
          WHERE ((l."MaintenanceTypeId" = 2) AND l."Success")
        ), estimates AS (
         SELECT lb.schemaname,
            lb.tablename,
            lb.indexname,
            lb.index_oid,
            lb.index_size_bytes,
                CASE
                    WHEN (NOT lb.estimable) THEN NULL::double precision
                    WHEN (lb.index_size_bytes <= 8192) THEN (0.0)::double precision
                    WHEN (lb.min_live_bytes IS NULL) THEN NULL::double precision
                    WHEN (lb.distinct_count_untrusted AND ((lr.last_date IS NULL) OR ((mod(((mod(((hashoid(lb.index_oid))::bigint + 2147483648), (7)::bigint) - (date_part('dow'::text, lr.last_date))::bigint) + 6), (7)::bigint) + 1) <= (lr.today - lr.last_date)))) THEN NULL::double precision
                    WHEN (((((lb.index_size_bytes / 8192) - 1) * 8192))::double precision <= lb.min_live_bytes) THEN NULL::double precision
                    ELSE ((((((lb.index_size_bytes / 8192) - 1) * 8192))::double precision - lb.min_live_bytes) / (lb.index_size_bytes)::double precision)
                END AS max_bloat_ratio
           FROM (live_bytes lb
             CROSS JOIN last_level2_run lr)
        ), results AS (
         SELECT e.schemaname,
            e.tablename,
            e.indexname,
            e.index_size_bytes,
            e.max_bloat_ratio,
                CASE
                    WHEN ((e.max_bloat_ratio IS NULL) OR (e.max_bloat_ratio > (0.25)::double precision)) THEN ( SELECT ((pst.free_space)::double precision / (NULLIF(pst.table_len, 0))::double precision)
                       FROM public.pgstattuple((e.index_oid)::regclass) pst(table_len, tuple_count, tuple_len, tuple_percent, dead_tuple_count, dead_tuple_len, dead_tuple_percent, free_space, free_percent))
                    ELSE NULL::double precision
                END AS measured_bloat_ratio,
            ((e.max_bloat_ratio IS NULL) OR (e.max_bloat_ratio > (0.25)::double precision)) AS measured
           FROM estimates e
        ), orderedrows AS (
         SELECT results.schemaname AS "SchemaName",
            results.tablename AS "TableName",
            results.indexname AS "IndexName",
            pg_size_pretty(results.index_size_bytes) AS "IndexSizeText",
            results.index_size_bytes AS "IndexSize",
            COALESCE(
                CASE
                    WHEN results.measured THEN results.measured_bloat_ratio
                    ELSE results.max_bloat_ratio
                END, (0.0)::double precision) AS "IndexBloatRatio",
            results.measured AS "IndexBloatRatioMeasured"
           FROM results
          ORDER BY results.index_size_bytes DESC, COALESCE(
                CASE
                    WHEN results.measured THEN results.measured_bloat_ratio
                    ELSE results.max_bloat_ratio
                END, (0.0)::double precision) DESC
        )
 SELECT row_number() OVER () AS "RowId",
    "SchemaName",
    "TableName",
    "IndexName",
    "IndexSizeText",
    "IndexSize",
    "IndexBloatRatio",
    "IndexBloatRatioMeasured"
   FROM orderedrows;

-- Post-check: the view was replaced. A client that carries on after an error would
-- otherwise leave the old view, without the column the adapter now reads and with the
-- staging tables' indexes. Only the staging filter's constant, '^stg_', is sought in the
-- view's text, not the whole predicate, whose formatting is PostgreSQL's.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute
                   WHERE attrelid = to_regclass('public."vwStatsForLevel2DBMaintenance"')
                     AND attname = 'IndexBloatRatioMeasured'
                     AND NOT attisdropped)
       OR position('''^stg_''' IN pg_get_viewdef('public."vwStatsForLevel2DBMaintenance"'::regclass)) = 0 THEN
        RAISE EXCEPTION 'ERROR: vwStatsForLevel2DBMaintenance was not replaced. Nothing has been changed; fix the cause and run this script again.';
    END IF;
    INSERT INTO "TMP_UpgradeChecksPassed" VALUES ('Level 2 maintenance view');
END $$;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<
-- [END] Level 2 maintenance view: catalog estimate first

-- [START] Level 1 maintenance view: staging tables left out
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Replace vwStatsForLevel1DBMaintenance (change 14). This definition is kept identical
-- to the one in PG_CumulativeSchemaCreation.sql, which is what a new installation
-- executes. CREATE OR REPLACE VIEW keeps the view's owner and grants; its columns are
-- unchanged.
-- The view lists each table in public that Level 1 maintenance should vacuum or analyze:
-- one whose dead rows exceed 20% of its live rows or 1,000, or whose modifications since
-- its last ANALYZE exceed 10% of its live rows. Level 1 maintenance runs while the
-- adapter's other services keep running.
-- Tables whose names begin with stg_ (the staging tables) are left out. Each merge
-- function empties its staging table with TRUNCATE TABLE, so statistics on one have no
-- lasting value, and an ANALYZE or VACUUM on one only delays the merge's TRUNCATE, which
-- waits for it. Autovacuum still covers them. Before version 5.3.0.0 they were returned.
CREATE OR REPLACE VIEW public."vwStatsForLevel1DBMaintenance" AS
 WITH orderedrows AS (
         SELECT pg_stat_user_tables.schemaname AS "SchemaName",
            pg_stat_user_tables.relname AS "TableName",
            pg_stat_user_tables.n_live_tup AS "LiveTuples",
            pg_stat_user_tables.n_dead_tup AS "DeadTuples",
            ((pg_stat_user_tables.n_dead_tup)::numeric / (NULLIF(pg_stat_user_tables.n_live_tup, 0))::numeric) AS "PctDeadTuples",
            pg_stat_user_tables.n_mod_since_analyze AS "ModsSinceLastAnalyze",
            ((pg_stat_user_tables.n_mod_since_analyze)::numeric / (NULLIF(pg_stat_user_tables.n_live_tup, 0))::numeric) AS "PctModsSinceLastAnalyze"
           FROM pg_stat_user_tables
          WHERE ((((pg_stat_user_tables.n_dead_tup)::numeric > (0.2 * (pg_stat_user_tables.n_live_tup)::numeric)) OR ((pg_stat_user_tables.n_mod_since_analyze)::numeric > (0.1 * (pg_stat_user_tables.n_live_tup)::numeric)) OR (pg_stat_user_tables.n_dead_tup > 1000)) AND (pg_stat_user_tables.schemaname = 'public'::name) AND (pg_stat_user_tables.relname !~ '^stg_'::text))
          ORDER BY ((pg_stat_user_tables.n_dead_tup)::numeric / (NULLIF(pg_stat_user_tables.n_live_tup, 0))::numeric) DESC, ((pg_stat_user_tables.n_mod_since_analyze)::numeric / (NULLIF(pg_stat_user_tables.n_live_tup, 0))::numeric) DESC
        )
 SELECT row_number() OVER () AS "RowId",
    "SchemaName",
    "TableName",
    "LiveTuples",
    "DeadTuples",
    "PctDeadTuples",
    "ModsSinceLastAnalyze",
    "PctModsSinceLastAnalyze"
   FROM orderedrows;

-- Post-check: the view was replaced. A client that carries on after an error would
-- otherwise leave the old view, which returns the staging tables. Only the filter's
-- constant, '^stg_', is sought, not the whole predicate, whose formatting is
-- PostgreSQL's.
DO $$
BEGIN
    IF position('''^stg_''' IN pg_get_viewdef('public."vwStatsForLevel1DBMaintenance"'::regclass)) = 0 THEN
        RAISE EXCEPTION 'ERROR: vwStatsForLevel1DBMaintenance was not replaced. Nothing has been changed; fix the cause and run this script again.';
    END IF;
    INSERT INTO "TMP_UpgradeChecksPassed" VALUES ('Level 1 maintenance view');
END $$;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<
-- [END] Level 1 maintenance view: staging tables left out

/*** [END] Part 2 of 3: Database Upgrades Above ***/



/*** [START] Part 3 of 3: Database Version Update Below ***/  
-- Insert a record into the MiddlewareVersionInfo2 table to reflect the current
-- database version, but only if every refusal and post-check above passed (see the guard
-- in Part 1); otherwise the guard's row stays, and COMMIT fails and changes nothing.
DO $$
BEGIN
    IF (SELECT count(*) FROM "TMP_UpgradeChecksPassed") = 9 THEN
        INSERT INTO public."MiddlewareVersionInfo2" ("DatabaseVersion", "RecordCreationTimeUtc")
        SELECT "UpgradeDatabaseVersion", CURRENT_TIMESTAMP AT TIME ZONE 'UTC'
        FROM "TMP_UpgradeDatabaseVersionTable";
        DELETE FROM "TMP_UpgradeGuard";
    ELSE
        RAISE EXCEPTION 'ERROR: This upgrade was not completed: a step failed, but the client carried on (for example psql with ON_ERROR_ROLLBACK and without ON_ERROR_STOP=1, or any client that rolls back only the failing statement). Nothing has been committed. See the first error above, fix its cause, then run this script again with psql -v ON_ERROR_STOP=1.';
    END IF;
END $$;
DROP TABLE IF EXISTS "TMP_UpgradeDatabaseVersionTable";
/*** [END] Part 3 of 3: Database Version Update Above ***/

/*** [START] Transaction wrapper ***/
COMMIT;
/*** [END] Transaction wrapper ***/
