-- ================================================================================
-- DATABASE TYPE: PostgreSQL
--
-- DESCRIPTION:
--   The purpose of this script is to upgrade the Geotab DIG Adapter database
--   from version 5.2.0.0 to version 5.3.0.0.
--
--   Changes - Database Maintenance:
--   1. Partition creation and retirement work in batches, each call of the
--      function its own transaction, so that no call holds more than about a
--      thousand entries in the server's shared lock table (7,808 entries with
--      PostgreSQL's default settings, shared by every database on the server).
--      Before, one call did all the work in one transaction, and on the daily
--      interval a few months of failure history was enough to fail it with "out of
--      shared memory" on every run.
--      a. spManageDigPartitions gains a third argument, MaxPartitionsToCreate
--         (default 180), and returns boolean: one call creates at most that many
--         partitions, in whole periods, oldest first, and returns true while more
--         remain. A call giving two arguments still works, with the default.
--      b. spRetireDigPartitions gains a third argument, MaxPartitionsToRetire
--         (default 100), and a fourth result column, MorePartitionsRemain: in
--         Execute mode one call retires at most that many partitions, oldest period
--         first, and the column is true when it stopped there.
--      Call either again, in a new transaction, until it reports that none remain;
--      the DatabaseMaintenanceService does. The two-argument versions are dropped,
--      and with them any privilege granted on them by hand.
--      Version 5.3.0.0 also changes how the SQL Server Level 1 maintenance view,
--      vwStatsForLevel1DigMaintenance, reads its statistics; the PostgreSQL view
--      reads pg_stat_user_tables and is unchanged.
--
--   Changes - Device Provisioning:
--   2. Q_ProvisionDevices gains the nullable column ProvisioningRequestSentUtc
--      and the partial index IX_Q_ProvisionDevices_RequestSent. The adapter sets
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
--   Changes - Telemetry Queues:
--   4. Eight queue columns that the adapter reads into one-byte values carry a
--      CHECK constraint (0-255): Q_BluetoothRecords.DataType,
--      Q_DriverChangeRecords.KeyType, Q_J1708FaultRecords.MessageId,
--      FailureModeIdentifier and OccurrenceCount, and Q_J1939FaultRecords.
--      FailureModeIdentifier, OccurrenceCount and SourceAddress. Before, PostgreSQL
--      stored a value outside 0-255, and the adapter stopped each time it claimed
--      the record; SQL Server's tinyint already refused it.
--   5. A record already queued with such a value is moved to the queue's fail
--      table, with a FailureReason naming each column and value outside the range.
--
--   Changes - Database Maintenance (continued):
--   6. vwStatsForLevel2DigMaintenance no longer measures every gda index with
--      pgstattuple, which reads an index in full. It first estimates, from the
--      catalog alone (pg_class, pg_index, pg_attribute, pg_type and pg_stats),
--      each index's bloat ratio, erring high, and measures, through
--      fnDigIndexSpaceStats, only an index whose estimate exceeds 0.25, or that
--      has none (see the view's comment for when it has none). An index whose
--      distinct count ANALYZE can't vouch for (on a table of more than 45 million
--      rows at the default statistics target) carries its estimate and is also
--      measured once a week, on a day of the week counted from the last
--      successful Level 2 run in DigMaintenanceLogs. A new last column,
--      IndexBloatRatioMeasured, says which rows were measured; for the others
--      IndexBloatRatio is the estimate. The adapter rebuilds only measured
--      indexes, so no rebuild rests on the estimate. The thresholds are
--      unchanged. It also lists only valid B-tree indexes, the only kind the
--      adapter creates: pgstattuple raises an error for a BRIN, GIN or SP-GiST
--      index, for an invalid index (one a failed concurrent build leaves
--      behind), and on minor releases before November 2025 can for a hash or
--      GiST index, so one such index in gda, which a customer may add, failed
--      every read of the view, and so every Level 2 run. Level 2 maintenance
--      leaves every other index alone.
--
--   Changes - Invalid Record Retrieval:
--   7. DIGInvalidRecordsCursor."NextResultKey", which holds the cursor of the
--      invalid record retrieval, is widened from integer to bigint, with NOT NULL
--      and its default of 0 kept. The Data Intake Gateway declares its cursor as a
--      64-bit integer, and an answer carrying a key above 2,147,483,647 could not
--      be read by the adapter, so retrieval stopped at that key. The stored value
--      is kept. The change takes the table's exclusive lock, which for a one-row
--      table is brief; stop the adapter first, as for any upgrade.
--
-- NOTES:
--   1: This script cannot be run against any database version other than that
--      specified above.
--   2: Be sure to connect to the "geotabadapterdb" database before executing.
--   3: Fresh installations should use PG_CumulativeSchemaCreation.sql instead of
--      running PG_5.0.0.0_InitialSchemaCreation.sql followed by the upgrade
--      scripts.
--   4: Run the whole file in one session, as psql -f does. The guard in Part 1
--      and the version row rely on the script's own transaction: run in pieces,
--      or one statement per transaction, the guard fails at once and the version
--      row is not written, but the other changes, the move of records to the fail
--      tables included, may still be made.
-- ================================================================================


/*** [START] Transaction wrapper ***/
-- The whole upgrade runs in one transaction so that the version guard below actually
-- enforces, and a failure leaves nothing behind: a RAISE EXCEPTION aborts the
-- transaction, and psql without ON_ERROR_STOP=1, which reports the error and carries on,
-- then fails every later statement, so COMMIT rolls back. A client that rolls back only
-- the failing statement (psql with ON_ERROR_ROLLBACK) carries on for real: the guard at
-- the start of Part 1 then makes COMMIT fail, and roll back every change, unless the
-- version check in Part 1 passed and Part 3 finds Part 2's changes complete.
BEGIN;
/*** [END] Transaction wrapper ***/

/*** [START] Part 1 of 3: Database Version Validation Below ***/
-- Store upgrade database version in a temporary table.
DROP TABLE IF EXISTS "TMP_UpgradeDatabaseVersionTable";
CREATE TEMPORARY TABLE "TMP_UpgradeDatabaseVersionTable" ("UpgradeDatabaseVersion" character varying(50));
INSERT INTO "TMP_UpgradeDatabaseVersionTable" VALUES ('5.3.0.0');

-- Guard against a refusal or a failure that the client skips. psql run with ON_ERROR_ROLLBACK=on and
-- without ON_ERROR_STOP=1 (or any client that rolls back only the failing statement) carries on after an
-- error, so neither the version check below nor a failed change in Part 2 would stop the upgrade, and
-- whatever did succeed would be committed: a run against a database at another version would still change
-- its schema, and a failed ALTER TABLE could leave the 5.3.0.0 function over a table without its column,
-- which a 5.2.0.x adapter's claim then fails on. Until Part 3 finds that the version check passed and that
-- the column, the index, the function's 5.3.0.0 definition, the eight telemetry queue constraints, the
-- 5.3.0.0 signatures of spManageDigPartitions and spRetireDigPartitions, the Level 2 maintenance view's
-- 5.3.0.0 column IndexBloatRatioMeasured and the bigint column gda.DIGInvalidRecordsCursor."NextResultKey"
-- are all in place, writes the new version row,
-- and then clears it, the row in "TMP_UpgradeGuard" fires a deferred trigger at COMMIT that raises, so
-- COMMIT fails and rolls back every change, the functions and the move of records to the fail tables included. The trigger is set to fire always, even under session_replication_role =
-- replica. Run the whole file in one session, as psql -f does: run in pieces, or without its own BEGIN, it
-- fails here.
DROP TABLE IF EXISTS "TMP_UpgradeGuard";
CREATE TEMPORARY TABLE "TMP_UpgradeGuard" ("Id" integer);
CREATE OR REPLACE FUNCTION pg_temp."fnUpgradeGuard_Refused"() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_temp."TMP_UpgradeGuard") THEN
        RAISE EXCEPTION 'ERROR: This upgrade was refused or did not complete, but the client carried on (for example psql with ON_ERROR_ROLLBACK and without ON_ERROR_STOP=1, or any client that rolls back only the failing statement). Nothing has been committed. See the first error above, fix its cause, then run this script again with psql -v ON_ERROR_STOP=1.';
    END IF;
    RETURN NULL;
END $$;
CREATE CONSTRAINT TRIGGER "TR_UpgradeGuard_Refused" AFTER INSERT ON "TMP_UpgradeGuard"
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION pg_temp."fnUpgradeGuard_Refused"();
ALTER TABLE "TMP_UpgradeGuard" ENABLE ALWAYS TRIGGER "TR_UpgradeGuard_Refused";
INSERT INTO "TMP_UpgradeGuard" VALUES (1);

DO $$
DECLARE
    required_starting_database_version TEXT DEFAULT '5.2.0.0';
    actual_starting_database_version TEXT;

BEGIN
    SELECT "DatabaseVersion"
    INTO actual_starting_database_version
    FROM gda."MiddlewareVersionInfo"
    ORDER BY "RecordCreationTimeUtc" DESC, "id" DESC
    LIMIT 1;

    IF actual_starting_database_version IS NULL THEN
        RAISE EXCEPTION 'ERROR: No row was found in the gda.MiddlewareVersionInfo table. This script can only be run against a Geotab DIG Adapter database of version %.', required_starting_database_version;
    END IF;

    IF actual_starting_database_version <> required_starting_database_version THEN
        RAISE EXCEPTION 'ERROR: The current Geotab DIG Adapter database version is %, but this script can only be run against a database of version %.', actual_starting_database_version, required_starting_database_version;
    END IF;

    -- Record, for this transaction only, that the check passed; Part 3 clears the guard's
    -- row and writes the new version only if it finds this. A refusal above rolls this
    -- block back, setting included, even when the client then carries on.
    PERFORM set_config('gda_upgrade.version_check_passed', 'yes', true);
END $$;
/*** [END] Part 1 of 3: Database Version Validation Above ***/



/*** [START] Part 2 of 3: Database Upgrades Below ***/

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update Table: Q_ProvisionDevices (new column ProvisioningRequestSentUtc and index
--               IX_Q_ProvisionDevices_RequestSent)
-- Update Function: spClaimQProvisionDevicesBatch
--
-- Changes 2 and 3. The adapter marks a queued device as sent
-- ("ProvisioningRequestSentUtc") immediately before each provisioning request it sends,
-- and clears the mark when MyAdmin rejects the request before processing it. The claim
-- function never claims a marked record, and moves one whose mark is stale to
-- Q_ProvisionDevicesFail, because MyAdmin may already have provisioned, and billed, the
-- device. See the function's comments.
--
-- This script is one transaction, and the guard in Part 1 makes its COMMIT fail unless
-- Part 3 finds the column, the index and the function all in place, so a failure here
-- changes nothing when the whole file runs as one transaction, however psql is set up
-- (see NOTE 4). The column and the index are still guarded, so that a database where
-- either was made by hand upgrades too. Adding a nullable column without a default
-- changes only the table's metadata, whatever the queue's depth; building the index reads the queue once. The
-- column is the table's last, as in PG_CumulativeSchemaCreation.sql.
ALTER TABLE gda."Q_ProvisionDevices" ADD COLUMN IF NOT EXISTS "ProvisioningRequestSentUtc" timestamp without time zone NULL;

CREATE INDEX IF NOT EXISTS "IX_Q_ProvisionDevices_RequestSent"
ON gda."Q_ProvisionDevices" ("id")
WHERE "ProvisioningRequestSentUtc" IS NOT NULL;

-- The function is kept identical to its definition in PG_CumulativeSchemaCreation.sql,
-- the comment block before it included. Its signature is unchanged, so CREATE OR
-- REPLACE replaces it in place and keeps its privileges; the GRANT is repeated, as in
-- 5.2.0.0, and changes nothing.
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Function: spClaimQProvisionDevicesBatch
-- Description:
--     Atomically claims and retrieves a batch of Q_ProvisionDevices records for processing.
--     Implements the "atomic pop" pattern to prevent duplicate processing in
--     multi-instance scenarios and to ensure crash recovery. Records that are "stale"
--     (stuck in progress beyond the threshold) are automatically reclaimed.
--
--     The claimed batch is returned by the claiming UPDATE's RETURNING clause, so the
--     rows returned are exactly the rows this call claimed. Before 5.2.0.0 the batch
--     was re-read from the queue filtered on the now() value just written, and two
--     claims landing on the same value each received BOTH batches - so the atomic pop
--     was stated here but not delivered. See the note in the body.
--
--     A record marked as sent ("ProvisioningRequestSentUtc" is set) is never claimed:
--     its provisioning request may have reached MyAdmin, which carries a provisioning
--     through and bills it whether or not the adapter is still waiting. Once the mark
--     is older than the stale threshold, the record is moved to Q_ProvisionDevicesFail
--     with a reason saying so (since 5.3.0.0).
-- Parameters:
--   p_batch_size: Maximum number of records to claim in a single batch.
--   p_stale_threshold_minutes: Minutes after which an "in progress" record is
--                              considered stale and eligible for reclaim, and after
--                              which a record marked as sent is moved to
--                              Q_ProvisionDevicesFail.
--   p_max_claim_attempts: Claims a record may accumulate before it is treated as
--                         poison and moved to Q_ProvisionDevicesFail. NULL reclaims
--                         indefinitely, which is the behaviour before 5.2.0.0.
-- Returns: The claimed Q_ProvisionDevices records, in RecordCreationTimeUtc, id order.
CREATE OR REPLACE FUNCTION gda."spClaimQProvisionDevicesBatch"(
    p_batch_size integer,
    p_stale_threshold_minutes integer,
    p_max_claim_attempts integer
)
RETURNS SETOF gda."Q_ProvisionDevices"
LANGUAGE plpgsql
AS $$
DECLARE
    v_processing_start_time_utc timestamp without time zone := (now() AT TIME ZONE 'UTC');
    v_stale_threshold timestamp without time zone := (now() AT TIME ZONE 'UTC') - (p_stale_threshold_minutes * interval '1 minute');
BEGIN
    -- Fail out rows whose provisioning request may have reached MyAdmin and whose result
    -- was never recorded. The adapter marks a row ("ProvisioningRequestSentUtc"), in a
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
    -- The MARK, not the claim, must be stale. One claim covers up to p_batch_size devices,
    -- sent one after another, so the device in flight may have been claimed long ago and
    -- marked seconds ago; testing the claim time would fail a request still in flight on
    -- another instance, whose own write of the result would then miss its row. The mark is
    -- always written after its claim, so a stale mark implies a stale claim, and a row an
    -- operator left at "ProcessingStatus" 1 with no claim time is not stranded.
    --
    -- It runs before every claim and is not tied to p_max_claim_attempts. It is bounded by
    -- p_batch_size, its subquery taking rows ORDER BY "id", then FOR UPDATE SKIP LOCKED, as
    -- the exhausted-row sweep below does and for the same reasons. The explicit
    -- "ProvisioningRequestSentUtc" IS NOT NULL is what lets the planner use the queue's
    -- partial _RequestSent index, which holds only marked rows.
    --
    -- The reason is concatenated only from values that are never NULL - the CASE for the
    -- account covers a missing "ErpNo" (NULL or empty, as the adapter treats it) - so it is
    -- never NULL itself. to_char gives YYYY-MM-DD HH24:MI:SS.
    WITH sent AS (
        DELETE FROM gda."Q_ProvisionDevices" q
        WHERE q."id" IN (
            SELECT q2."id"
            FROM gda."Q_ProvisionDevices" q2
            WHERE q2."ProvisioningRequestSentUtc" IS NOT NULL
              AND q2."ProvisioningRequestSentUtc" < v_stale_threshold
            ORDER BY q2."id"
            LIMIT p_batch_size
            FOR UPDATE SKIP LOCKED
        )
        RETURNING q.*
    )
    INSERT INTO gda."Q_ProvisionDevicesFail" (
        "OriginalQueueId",
        "ThirdPartyId", "ErpNo", "HardwareId", "ProductId", "PromoCode", "SubPlan",
        "OriginalRecordLastChangedUtc", "FailureReason")
    SELECT s."id",
           s."ThirdPartyId", s."ErpNo", s."HardwareId", s."ProductId",
           s."PromoCode", s."SubPlan",
           s."RecordLastChangedUtc",
           'MyAdmin may already have provisioned (and billed) this device: a provisioning request for it was sent at '
           || to_char(s."ProvisioningRequestSentUtc", 'YYYY-MM-DD HH24:MI:SS')
           || ' UTC and its result was never recorded (the adapter stopped or failed before recording it). Check MyAdmin for a device provisioned to '
           || CASE WHEN NULLIF(s."ErpNo", '') IS NULL THEN 'its account (no ErpNo given)' ELSE 'account ''' || s."ErpNo" || '''' END
           || ' under product ' || s."ProductId"
           || ' since then before queueing ThirdPartyId ''' || s."ThirdPartyId" || ''' again.'
    FROM sent s;

    -- Fail out rows that have exhausted their claim attempts, so they stop being
    -- reclaimed forever. A stale row is reclaimed with RetryCount + 1 and retried on
    -- every pass, so without this a record the DIG API will never accept occupies a
    -- slot in every batch for the life of the deployment. Mirrors
    -- spClaimQDeviceSubscriptionsBatch, which has had this since 5.2.0.0.
    --
    -- "RecordCreationTimeUtc" is NOT carried across. It is the fail table's partition
    -- key and defaults to now, so the row lands in the current partition and is retired
    -- on the retention schedule like every other failure.
    -- Bounded by p_batch_size, like every other statement in this function. This one runs
    -- before EVERY claim, and being unbounded is worst exactly when the ceiling matters: a
    -- queue that has backed up, or the first run after an upgrade on a deployment with a
    -- large stuck population, would otherwise delete and re-insert an arbitrary number of
    -- rows in a single statement whose duration is unrelated to p_batch_size - and if that
    -- exceeds the command timeout it is retried from the start and can fail to make
    -- progress at all. Nothing is lost to the bound: the qualifying set grows only on a
    -- stale reclaim or a device-lookup hold, so what one pass leaves behind the next pass
    -- takes. DELETE accepts no LIMIT, so the bound is a subquery on the primary key, and that
    -- subquery takes its rows ORDER BY "id", then FOR UPDATE SKIP LOCKED.
    --
    -- Both of those are for LOCK ORDER, not for choosing which rows qualify - every qualifying
    -- row has the same destination, so the ordering key is simply the primary key, which is also
    -- the key of the queue's partial _Exhausted index. (The claim below takes its rows in its own
    -- order; it is SKIP LOCKED in both statements, not a shared order, that keeps the sweep and
    -- the claim from waiting on each other.) Without them two concurrent sweeps take an
    -- overlapping set in
    -- different orders and block on each other's rows instead of skipping them, which is a
    -- deadlock cycle: measured here in five of eight runs at four and eight claimers, and only
    -- ever with the sweep actually deleting. Deadlocks are retried by DatabaseResilienceHelper,
    -- so they present as latency rather than as errors, and the larger cost is in fact
    -- throughput - eight colliding sweeps banked about a sixth of a dense backlog per pass
    -- against all of it once each takes a distinct set, and a backed-up queue is precisely when
    -- this statement matters. Nothing is lost to SKIP LOCKED: a row another sweep is holding is
    -- left for the next pass, which is the same bargain the bound above already makes. The SQL
    -- Server sibling needed no such hint while its sweep scanned the queue - raced at both
    -- concurrencies it showed no deadlock - but it takes READPAST now that the sweep seeks its
    -- _Exhausted index instead; see the comment there.
    --
    -- It takes only rows the CLAIM below would itself be entitled to take: available, or claimed
    -- but stale. A row another instance is actively working on is therefore left alone - without
    -- that, the sweep could delete it mid-flight, the processing instance's own delete would hit
    -- an affected-row shortfall, and GenericEntityPersister turns that into an exception the
    -- service turns into Fatal, which is Process.Kill(). Reachable only with two instances of the
    -- same service, but the guard costs nothing.
    --
    -- NOT simply "ProcessingStatus" = 0. A row claimed by a process that then died stays at 1
    -- forever and is re-taken by the stale branch every 30 minutes with "RetryCount" + 1;
    -- skipping every claimed row would mean it is never swept, which is the infinite retry this
    -- ceiling exists to end. Mirroring the claim's own predicate removes abandoned rows and
    -- protects live ones.
    --
    -- The literal "RetryCount" > 0 changes no result - the ceiling is never below 1. It is there
    -- so the planner can use the queue's partial _Exhausted index (WHERE "RetryCount" > 0)
    -- whatever plan it caches for this function: a generic plan cannot prove that
    -- "RetryCount" >= p_max_claim_attempts implies it for every parameter value, and would then
    -- read the whole queue before every claim - in the healthy case, where nothing qualifies,
    -- most of all.
    --
    -- A row marked as sent is left alone (since 5.3.0.0). One whose mark is recent may be in
    -- flight on another instance, and must not be deleted under it; once its mark is stale,
    -- the statement above moves it to the fail table with the reason that MyAdmin may already
    -- have provisioned it, which "Exceeded" would hide.
    IF p_max_claim_attempts IS NOT NULL THEN
        WITH exhausted AS (
            DELETE FROM gda."Q_ProvisionDevices" q
            WHERE q."id" IN (
                SELECT q2."id"
                FROM gda."Q_ProvisionDevices" q2
                WHERE q2."RetryCount" >= p_max_claim_attempts
                  AND q2."RetryCount" > 0
                  AND (q2."ProcessingStatus" = 0
                       OR q2."ProcessingStartTimeUtc" < v_stale_threshold)
                  AND q2."ProvisioningRequestSentUtc" IS NULL
                ORDER BY q2."id"
                LIMIT p_batch_size
                FOR UPDATE SKIP LOCKED
            )
            RETURNING q.*
        )
        INSERT INTO gda."Q_ProvisionDevicesFail" (
            "OriginalQueueId",
            "ThirdPartyId", "ErpNo", "HardwareId", "ProductId", "PromoCode", "SubPlan",
            "OriginalRecordLastChangedUtc", "FailureReason")
        SELECT e."id",
               e."ThirdPartyId", e."ErpNo", e."HardwareId", e."ProductId",
               e."PromoCode", e."SubPlan",
               e."RecordLastChangedUtc",
               'Exceeded ' || p_max_claim_attempts || ' claim attempts.'
        FROM exhausted e;
    END IF;

    -- The batch this call claimed is returned by RETURNING, not by re-reading the queue
    -- for ProcessingStartTimeUtc = v_processing_start_time_utc. That re-read is NOT
    -- safe: two claims that land on the same clock value each match BOTH batches, and
    -- now() is transaction-start time, so two claims sharing a transaction are
    -- guaranteed to. The column is still stamped, because the stale-reclaim predicate
    -- above reads it; it is simply no longer how the batch is identified.
    --
    -- The ORDER BY on the outer SELECT is what holds the "in RecordCreationTimeUtc, id
    -- order" contract; the ORDER BY inside the claimed CTE chooses only WHICH rows are
    -- claimed. Both carry "id" as a tiebreaker, because "RecordCreationTimeUtc" is not
    -- unique - a bulk insert can land many rows on one value - and rows tied on it have
    -- no defined relative order, so which of them a LIMIT takes, and the order the
    -- batch comes back in, could differ between two runs of this function.
    --
    -- A row marked as sent is never claimed, on either arm of the OR (since 5.3.0.0): see the
    -- first statement above. The predicate is a residual one; the _RecordCreationTimeUtc
    -- index still drives the claim. Every row returned therefore has
    -- "ProvisioningRequestSentUtc" NULL.
    RETURN QUERY
    WITH claimed AS (
        SELECT q2."id"
        FROM gda."Q_ProvisionDevices" q2
        WHERE (q2."ProcessingStatus" = 0
               OR (q2."ProcessingStatus" = 1 AND q2."ProcessingStartTimeUtc" < v_stale_threshold))
          AND q2."ProvisioningRequestSentUtc" IS NULL
        ORDER BY q2."RecordCreationTimeUtc", q2."id"
        LIMIT p_batch_size
        FOR UPDATE SKIP LOCKED
    ),
    updated AS (
        UPDATE gda."Q_ProvisionDevices" q
        SET
            "ProcessingStatus" = 1,
            "ProcessingStartTimeUtc" = v_processing_start_time_utc,
            "RetryCount" = CASE WHEN q."ProcessingStatus" = 1 THEN q."RetryCount" + 1 ELSE q."RetryCount" END
        FROM claimed c
        WHERE q."id" = c."id"
        RETURNING q.*
    )
    SELECT * FROM updated ORDER BY "RecordCreationTimeUtc", "id";
END;
$$;

GRANT EXECUTE ON FUNCTION gda."spClaimQProvisionDevicesBatch"(integer, integer, integer)
    TO geotabdigadapter_client;

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update Tables: Q_BluetoothRecords, Q_DriverChangeRecords, Q_J1708FaultRecords and
--               Q_J1939FaultRecords (a CHECK constraint on each of eight columns)
--
-- Changes 4 and 5. The adapter reads eight queue columns into one-byte values:
-- Q_BluetoothRecords.DataType, Q_DriverChangeRecords.KeyType, the MessageId,
-- FailureModeIdentifier and OccurrenceCount of Q_J1708FaultRecords, and the
-- FailureModeIdentifier, OccurrenceCount and SourceAddress of Q_J1939FaultRecords.
-- PostgreSQL holds them as smallint, so before 5.3.0.0 it stored a value outside 0-255
-- that the integrator's application inserted; the claim read of that record's batch then
-- failed, and the adapter stopped, each time it claimed the record. SQL Server holds them
-- as tinyint, which refuses such a value at the INSERT. Each column now carries a CHECK
-- constraint, named and written as in PG_CumulativeSchemaCreation.sql, so that PostgreSQL
-- refuses it too.
--
-- Rows already queued with such a value are moved to the queue's fail table first, with
-- a FailureReason naming each column and value outside the range, so that the
-- constraints can be validated and the upgrade always completes. Each table is changed in
-- three steps:
--   a. the constraints are added NOT VALID. That takes the table's ACCESS EXCLUSIVE lock,
--      held until COMMIT, and from then on the constraints check every new row, so no
--      out-of-range row can arrive behind the move;
--   b. the rows with a value outside 0-255 are moved, as the claim functions' exhausted-row
--      sweep moves a row: same columns, "RecordCreationTimeUtc" not carried across (it is
--      the fail table's partition key and defaults to now);
--   c. each constraint is validated, which reads the table once per constraint.
-- An integrator's INSERT into one of these tables waits for the upgrade to commit.
--
-- A constraint is added only if the table has no constraint of that name, so that a
-- database where one was made by hand upgrades too; Part 3 then checks that each holds
-- the cumulative script's definition and is validated. Nothing here runs unless Part 1's
-- version check passed, so a refused run reports no move.
DO $$
DECLARE
    v_column record;
    v_moved bigint;
    v_reason_end CONSTANT text := ': outside 0-255, so the adapter cannot read this record. Moved to this table by the 5.3.0.0 database upgrade.';
BEGIN
    IF current_setting('gda_upgrade.version_check_passed', true) IS DISTINCT FROM 'yes' THEN
        RETURN;
    END IF;

    -- a. The constraints, NOT VALID.
    FOR v_column IN
        SELECT t.table_name, t.column_name, t.table_name || '_' || t.column_name || '_check' AS constraint_name
        FROM (VALUES ('Q_BluetoothRecords', 'DataType'),
                     ('Q_DriverChangeRecords', 'KeyType'),
                     ('Q_J1708FaultRecords', 'MessageId'),
                     ('Q_J1708FaultRecords', 'FailureModeIdentifier'),
                     ('Q_J1708FaultRecords', 'OccurrenceCount'),
                     ('Q_J1939FaultRecords', 'FailureModeIdentifier'),
                     ('Q_J1939FaultRecords', 'OccurrenceCount'),
                     ('Q_J1939FaultRecords', 'SourceAddress')) AS t (table_name, column_name)
    LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_constraint
                       WHERE conrelid = format('gda.%I', v_column.table_name)::regclass
                         AND conname = v_column.constraint_name) THEN
            EXECUTE format('ALTER TABLE gda.%I ADD CONSTRAINT %I CHECK (%I BETWEEN 0 AND 255) NOT VALID',
                           v_column.table_name, v_column.constraint_name, v_column.column_name);
        END IF;
    END LOOP;

    -- b. The rows with a value outside 0-255, moved to the fail tables. The reason lists
    -- every such column of the row, in the table's column order.
    WITH moved AS (
        DELETE FROM gda."Q_BluetoothRecords" q
        WHERE NOT (q."DataType" BETWEEN 0 AND 255)
        RETURNING q.*
    )
    INSERT INTO gda."Q_BluetoothRecordsFail" (
        "OriginalQueueId",
        "ThirdPartyId", "DateTime", "Address", "Data", "DataType",
        "OriginalRecordLastChangedUtc", "FailureReason")
    SELECT m."id",
           m."ThirdPartyId", m."DateTime", m."Address", m."Data", m."DataType",
           m."RecordLastChangedUtc",
           'DataType ' || m."DataType" || v_reason_end
    FROM moved m;
    GET DIAGNOSTICS v_moved = ROW_COUNT;
    IF v_moved > 0 THEN
        RAISE NOTICE 'Moving % record(s) with a value outside 0-255 from gda.Q_BluetoothRecords to gda.Q_BluetoothRecordsFail; this takes effect when the upgrade commits.', v_moved;
    END IF;

    WITH moved AS (
        DELETE FROM gda."Q_DriverChangeRecords" q
        WHERE NOT (q."KeyType" BETWEEN 0 AND 255)
        RETURNING q.*
    )
    INSERT INTO gda."Q_DriverChangeRecordsFail" (
        "OriginalQueueId",
        "ThirdPartyId", "DateTime", "KeyType", "DriverId",
        "OriginalRecordLastChangedUtc", "FailureReason")
    SELECT m."id",
           m."ThirdPartyId", m."DateTime", m."KeyType", m."DriverId",
           m."RecordLastChangedUtc",
           'KeyType ' || m."KeyType" || v_reason_end
    FROM moved m;
    GET DIAGNOSTICS v_moved = ROW_COUNT;
    IF v_moved > 0 THEN
        RAISE NOTICE 'Moving % record(s) with a value outside 0-255 from gda.Q_DriverChangeRecords to gda.Q_DriverChangeRecordsFail; this takes effect when the upgrade commits.', v_moved;
    END IF;

    WITH moved AS (
        DELETE FROM gda."Q_J1708FaultRecords" q
        WHERE NOT (q."MessageId" BETWEEN 0 AND 255)
           OR NOT (q."FailureModeIdentifier" BETWEEN 0 AND 255)
           OR NOT (q."OccurrenceCount" BETWEEN 0 AND 255)
        RETURNING q.*
    )
    INSERT INTO gda."Q_J1708FaultRecordsFail" (
        "OriginalQueueId",
        "ThirdPartyId", "DateTime", "MessageId", "ParameterId", "SubsystemId",
        "FailureModeIdentifier", "OccurrenceCount", "FaultStateActive",
        "OriginalRecordLastChangedUtc", "FailureReason")
    SELECT m."id",
           m."ThirdPartyId", m."DateTime", m."MessageId", m."ParameterId",
           m."SubsystemId", m."FailureModeIdentifier", m."OccurrenceCount",
           m."FaultStateActive",
           m."RecordLastChangedUtc",
           concat_ws(', ',
                     CASE WHEN NOT (m."MessageId" BETWEEN 0 AND 255) THEN 'MessageId ' || m."MessageId" END,
                     CASE WHEN NOT (m."FailureModeIdentifier" BETWEEN 0 AND 255) THEN 'FailureModeIdentifier ' || m."FailureModeIdentifier" END,
                     CASE WHEN NOT (m."OccurrenceCount" BETWEEN 0 AND 255) THEN 'OccurrenceCount ' || m."OccurrenceCount" END)
           || v_reason_end
    FROM moved m;
    GET DIAGNOSTICS v_moved = ROW_COUNT;
    IF v_moved > 0 THEN
        RAISE NOTICE 'Moving % record(s) with a value outside 0-255 from gda.Q_J1708FaultRecords to gda.Q_J1708FaultRecordsFail; this takes effect when the upgrade commits.', v_moved;
    END IF;

    WITH moved AS (
        DELETE FROM gda."Q_J1939FaultRecords" q
        WHERE NOT (q."FailureModeIdentifier" BETWEEN 0 AND 255)
           OR NOT (q."OccurrenceCount" BETWEEN 0 AND 255)
           OR NOT (q."SourceAddress" BETWEEN 0 AND 255)
        RETURNING q.*
    )
    INSERT INTO gda."Q_J1939FaultRecordsFail" (
        "OriginalQueueId",
        "ThirdPartyId", "DateTime", "SuspectParameterNumber",
        "FailureModeIdentifier", "OccurrenceCount", "SourceAddress",
        "MalfunctionLamp", "RedStopLamp", "AmberWarningLamp", "ProtectWarningLamp",
        "FaultStateActive",
        "OriginalRecordLastChangedUtc", "FailureReason")
    SELECT m."id",
           m."ThirdPartyId", m."DateTime", m."SuspectParameterNumber",
           m."FailureModeIdentifier", m."OccurrenceCount", m."SourceAddress",
           m."MalfunctionLamp", m."RedStopLamp", m."AmberWarningLamp",
           m."ProtectWarningLamp", m."FaultStateActive",
           m."RecordLastChangedUtc",
           concat_ws(', ',
                     CASE WHEN NOT (m."FailureModeIdentifier" BETWEEN 0 AND 255) THEN 'FailureModeIdentifier ' || m."FailureModeIdentifier" END,
                     CASE WHEN NOT (m."OccurrenceCount" BETWEEN 0 AND 255) THEN 'OccurrenceCount ' || m."OccurrenceCount" END,
                     CASE WHEN NOT (m."SourceAddress" BETWEEN 0 AND 255) THEN 'SourceAddress ' || m."SourceAddress" END)
           || v_reason_end
    FROM moved m;
    GET DIAGNOSTICS v_moved = ROW_COUNT;
    IF v_moved > 0 THEN
        RAISE NOTICE 'Moving % record(s) with a value outside 0-255 from gda.Q_J1939FaultRecords to gda.Q_J1939FaultRecordsFail; this takes effect when the upgrade commits.', v_moved;
    END IF;

    -- c. Each constraint validated. Validating one that is already valid changes nothing.
    FOR v_column IN
        SELECT t.table_name, t.table_name || '_' || t.column_name || '_check' AS constraint_name
        FROM (VALUES ('Q_BluetoothRecords', 'DataType'),
                     ('Q_DriverChangeRecords', 'KeyType'),
                     ('Q_J1708FaultRecords', 'MessageId'),
                     ('Q_J1708FaultRecords', 'FailureModeIdentifier'),
                     ('Q_J1708FaultRecords', 'OccurrenceCount'),
                     ('Q_J1939FaultRecords', 'FailureModeIdentifier'),
                     ('Q_J1939FaultRecords', 'OccurrenceCount'),
                     ('Q_J1939FaultRecords', 'SourceAddress')) AS t (table_name, column_name)
    LOOP
        EXECUTE format('ALTER TABLE gda.%I VALIDATE CONSTRAINT %I', v_column.table_name, v_column.constraint_name);
    END LOOP;
END $$;

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update Functions: spManageDigPartitions and spRetireDigPartitions (batches)
--
-- Change 1. Each function now works in batches, each call its own transaction, so
-- that no call holds more than about a thousand entries in the server's shared lock
-- table: spManageDigPartitions gains a third argument, MaxPartitionsToCreate, and
-- returns boolean; spRetireDigPartitions gains a third argument,
-- MaxPartitionsToRetire, and a fourth result column, MorePartitionsRemain. See each
-- function's comments.
--
-- Each function is kept identical to its definition in PG_CumulativeSchemaCreation.sql,
-- from its DROP FUNCTION to its REVOKE, the comment between them included. Its result
-- type changes, which CREATE OR REPLACE cannot do, so the two-argument version is
-- dropped first. That drops its privileges with it; the GRANT that follows restores
-- the adapter role's. Part 3 checks that both three-argument signatures are in place
-- with their new result types, and that neither two-argument one is left.
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Function: spManageDigPartitions
DROP FUNCTION IF EXISTS gda."spManageDigPartitions"(timestamp without time zone, text);

-- Creates the period partitions the partitioned gda tables need, through until
-- the end of the next calendar month, in batches. One call creates at most
-- MaxPartitionsToCreate partitions, and returns TRUE when more remain to be
-- created, or FALSE when none do: call it again, in a new transaction, until it
-- returns FALSE. The DatabaseMaintenanceService does exactly that, periodically,
-- so that a partition always exists before there is data for it.
--
-- Why batches: a transaction keeps every lock it takes until it ends, and
-- creating a partition locks the partition, its two indexes, and its TOAST table
-- and TOAST index - about five entries in the server's shared lock table, which
-- every database on the server shares and whose size is fixed when the server
-- starts (max_locks_per_transaction x the number of connection, worker and
-- prepared-transaction slots: 7,808 entries with PostgreSQL's default settings).
-- Before version 5.3.0.0 one call created every missing partition in one
-- transaction. On the daily interval that can need more entries than the whole
-- server has - the first run after partitioning was introduced starts at the
-- oldest failure record, so a few months of history was enough - and the call
-- then failed with "out of shared memory" on every run, because the work never
-- shrank, while any other session on the server could fail the same way. A
-- batch is made of whole periods: the oldest periods still to create, as many
-- as fit within MaxPartitionsToCreate partitions across all the tables, and
-- always at least one, even if that one period alone holds more. With the
-- thirteen tables this schema has, the default of 180 is thirteen periods, 169
-- partitions, and keeps a call under a thousand entries.
--
-- The DROP before this comment: before version 5.3.0.0 the function took two
-- arguments and returned void. A function's return type can't be changed in
-- place, and the two-argument version must not be left beside this one: a call
-- giving two arguments would then match both, and PostgreSQL would refuse it as
-- ambiguous. A call giving two arguments now means this function with the
-- default MaxPartitionsToCreate. Dropping it also discards any privilege granted
-- on it by hand; the grants below are the ones the adapter needs.
--
-- Modelled on the MyGeotab API Adapter's public."spManagePartitions", with
-- three deliberate divergences:
--
--   1. It is scoped to the gda schema and to tables carrying the partition
--      signature described below, so it can never touch another product's
--      tables in a shared database. (The API Adapter's equivalent had to be
--      given the same treatment for the reverse reason.)
--   2. There is no filegroup machinery. These tables live on the default
--      tablespace, which is what keeps a DIG-only deployment portable.
--   3. It re-homes rows out of the DEFAULT partition. This is not an
--      optimisation: PostgreSQL REFUSES to create a period partition while the
--      DEFAULT partition holds a row that would belong to it, and immediately
--      after an install or upgrade EVERY row is in DEFAULT. Without this the
--      first run would fail on any database that already has failure records.
--      A call moves the rows of the periods in its own batch; a row dated in a
--      period that a later call creates stays in DEFAULT until that call.
--
-- Parameters:
--   MinDateTimeUtc:        Earliest date to create partitions from, on first
--                          run. Pinned in DigPartitionInfo thereafter and may not
--                          move earlier. It should be no later than the oldest
--                          existing RecordCreationTimeUtc, or those rows stay in
--                          DEFAULT and cannot be reclaimed by period.
--   PartitionInterval:     'monthly', 'weekly' or 'daily'. Pinned on first run.
--   MaxPartitionsToCreate: The most partitions one call creates, counted across
--                          all the tables, in whole periods, and always at least
--                          one period. 1 or more; the default is 180.
--
-- Returns: TRUE when partitions remain to be created after this call, so that it
-- must be called again, in a new transaction; FALSE when none do. A call that
-- returns TRUE has always created at least one partition.
--
-- Partition signature. A gda table is managed by this function, and by
-- spRetireDigPartitions, when ALL of the following hold:
--   - it is RANGE-partitioned on exactly one column of type
--     timestamp without time zone;
--   - it has a DEFAULT child named "<Parent>_default";
--   - every one of its non-DEFAULT children is named "<Parent>_yyyyMM" or
--     "<Parent>_yyyyMMdd".
-- Anything else in gda is ignored. The identical predicate appears in
-- spRetireDigPartitions and the two MUST agree: a table this function creates
-- partitions for but that one will not retire would grow forever.
CREATE OR REPLACE FUNCTION gda."spManageDigPartitions"(
    "MinDateTimeUtc" timestamp without time zone,
    "PartitionInterval" text,
    "MaxPartitionsToCreate" integer DEFAULT 180)
    RETURNS boolean
    LANGUAGE 'plpgsql'
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
DECLARE
    -- A guard against a mistyped MinDateTimeUtc, not a tuning knob. Every period
    -- creates one child table per partitioned table, so a MinDateTimeUtc of, say,
    -- 2000-01-01 with a daily interval would try to create over 120,000 of them.
    max_periods_per_table CONSTANT integer := 2000;

    initial_min_datetime_utc TIMESTAMP;
    initial_partition_interval TEXT;
    min_date_utc DATE := "MinDateTimeUtc"::DATE;
    max_date_utc DATE := (date_trunc('month', (CURRENT_TIMESTAMP AT TIME ZONE 'UTC') + INTERVAL '2 months') - INTERVAL '1 day')::DATE;
    partition_interval INTERVAL;
    truncate_unit TEXT;
    series_start DATE;
    resume_start DATE;
    period_count integer;

    managed_oids OID[];
    managed_names TEXT[];
    managed_key_columns TEXT[];
    managed_owners TEXT[];
    table_index integer;
    candidate_tables integer[];
    candidate_starts DATE[];
    candidate_index integer;
    group_start DATE;
    group_size BIGINT;
    partitions_in_batch BIGINT := 0;
    batch_start DATE;
    create_until DATE;
    more_remain BOOLEAN := FALSE;

    default_child TEXT;
    default_has_rows BOOLEAN;
    default_detached BOOLEAN;
    period_ranges TSRANGE[];
    partition_start DATE;
    partition_end DATE;
    partition_name TEXT;
    rows_moved BIGINT;
    partitions_created integer := 0;
    tables_processed integer := 0;

    function_name TEXT := 'spManageDigPartitions';
    function_start_time TIMESTAMP;
    start_time TIMESTAMP;
    end_time TIMESTAMP;
    duration_string TEXT;

BEGIN
    -- ======================================================================================
    -- Log start of function execution.
    function_start_time := CLOCK_TIMESTAMP();
    start_time := function_start_time;
    RAISE NOTICE 'Executing function ''%'' Start: %', function_name, TO_CHAR(function_start_time, 'YYYY-MM-DD HH24:MI:SS');
    RAISE NOTICE 'min_date_utc: %', min_date_utc;
    RAISE NOTICE 'max_date_utc: %', max_date_utc;

    -- ======================================================================================
    -- STEP 1: Validate input parameter values.
    RAISE NOTICE 'Step 1 [Validating input parameter values]...';

    IF "PartitionInterval" = 'monthly' THEN
        partition_interval := INTERVAL '1 month';
        truncate_unit := 'month';
    ELSIF "PartitionInterval" = 'weekly' THEN
        partition_interval := INTERVAL '1 week';
        truncate_unit := 'week';
    ELSIF "PartitionInterval" = 'daily' THEN
        partition_interval := INTERVAL '1 day';
        truncate_unit := 'day';
    ELSE
        RAISE EXCEPTION 'ERROR: Invalid PartitionInterval value. Accepted values are: monthly, weekly, daily.';
    END IF;

    IF min_date_utc > max_date_utc THEN
        RAISE EXCEPTION 'ERROR: The min_date_utc cannot be greater than max_date_utc. [min_date_utc: %, max_date_utc: %]',
                        min_date_utc, max_date_utc;
    END IF;

    -- At least one partition per call, or no call could ever make progress. Checked
    -- before the arguments are pinned below, so a refused call pins nothing.
    IF "MaxPartitionsToCreate" IS NULL OR "MaxPartitionsToCreate" < 1 THEN
        RAISE EXCEPTION 'ERROR: MaxPartitionsToCreate must be 1 or more. [MaxPartitionsToCreate: %]',
                        COALESCE("MaxPartitionsToCreate"::TEXT, 'NULL');
    END IF;

    -- Pin the arguments on the first run; enforce them on every run thereafter.
    IF EXISTS (SELECT 1 FROM gda."DigPartitionInfo") THEN
        SELECT "InitialMinDateTimeUtc", "InitialPartitionInterval"
        INTO initial_min_datetime_utc, initial_partition_interval
        FROM gda."DigPartitionInfo"
        ORDER BY "id"
        LIMIT 1;

        IF min_date_utc < initial_min_datetime_utc::DATE THEN
            RAISE EXCEPTION 'ERROR: The MinDateTimeUtc cannot be earlier than the value recorded in gda."DigPartitionInfo". [MinDateTimeUtc: %, InitialMinDateTimeUtc: %]',
                            min_date_utc, initial_min_datetime_utc;
        END IF;

        IF "PartitionInterval" <> initial_partition_interval THEN
            RAISE EXCEPTION 'ERROR: The PartitionInterval cannot differ from the value recorded in gda."DigPartitionInfo". [PartitionInterval: %, InitialPartitionInterval: %]',
                            "PartitionInterval", initial_partition_interval;
        END IF;
    ELSE
        INSERT INTO gda."DigPartitionInfo" ("InitialMinDateTimeUtc", "InitialPartitionInterval", "RecordCreationTimeUtc")
        VALUES (min_date_utc, "PartitionInterval", (CURRENT_TIMESTAMP AT TIME ZONE 'UTC'));
    END IF;

    series_start := date_trunc(truncate_unit, min_date_utc::timestamp)::DATE;

    -- Resume above the newest period partition that is already present, exactly as
    -- the SQL Server procedure resumes above MAX(boundary).
    --
    -- Without this the series always restarts at the pinned InitialMinDateTimeUtc,
    -- so once retirement has run even once, every subsequent run re-creates the
    -- children retirement just dropped and retirement drops them again: unbounded
    -- churn inside the maintenance pause, one Info line per churned partition in
    -- the retirement report, and - on a daily interval - period_count crossing
    -- max_periods_per_table after a few years, which stops partition management
    -- permanently with advice the service cannot take, because it passes back the
    -- value pinned in DigPartitionInfo.
    --
    -- MIN of the per-table maxima, not MAX. A table that is behind - one added by
    -- a later release, say - must still be backfilled, so the slowest table holds
    -- the series back. A candidate table with NO period partitions at all
    -- COALESCEs to one interval below series_start, which resumes nowhere and
    -- leaves the pinned start in force. Every uncertain case therefore degrades to
    -- the previous behaviour, which is wasteful but never skips a partition. The
    -- batches below change none of this: each call resumes from the partitions
    -- the calls before it created.
    --
    -- The WHERE clause below is the PARTITION SIGNATURE from this function's header,
    -- in full and character for character as the managed-table query in Step 2 and
    -- spRetireDigPartitions carry it. Keeping it a strict copy is not tidiness: a
    -- table counted here but skipped by Step 2 contributes a maximum for partitions
    -- that will never be created, which drags the MIN down to series_start and
    -- silently switches this whole resume off. All three copies change together.
    SELECT MIN(COALESCE(t.newest_period_start, (series_start - partition_interval)::DATE))
    INTO resume_start
    FROM (
        SELECT p.oid,
               MAX(to_date(
                     right(c.relname, CASE WHEN "PartitionInterval" = 'monthly' THEN 6 ELSE 8 END),
                     CASE WHEN "PartitionInterval" = 'monthly' THEN 'YYYYMM' ELSE 'YYYYMMDD' END
                   )) AS newest_period_start
        FROM pg_catalog.pg_partitioned_table pt
        JOIN pg_catalog.pg_class p     ON p.oid = pt.partrelid
        JOIN pg_catalog.pg_namespace n ON n.oid = p.relnamespace AND n.nspname = 'gda'
        JOIN pg_catalog.pg_attribute a ON a.attrelid = pt.partrelid AND a.attnum = pt.partattrs[0]
        LEFT JOIN pg_catalog.pg_inherits i ON i.inhparent = p.oid
        LEFT JOIN pg_catalog.pg_class c    ON c.oid = i.inhrelid
                                          AND c.relname ~ ('^' || p.relname || '_[0-9]{6}([0-9]{2})?$')
        WHERE pt.partstrat = 'r'
          AND pt.partnatts = 1
          AND a.atttypid = 'timestamp without time zone'::regtype
          AND EXISTS (
              SELECT 1
              FROM pg_catalog.pg_inherits di
              JOIN pg_catalog.pg_class dc ON dc.oid = di.inhrelid
              WHERE di.inhparent = p.oid
                AND dc.relname = p.relname || '_default'
                AND pg_catalog.pg_get_expr(dc.relpartbound, dc.oid) = 'DEFAULT')
          AND NOT EXISTS (
              SELECT 1
              FROM pg_catalog.pg_inherits ni
              JOIN pg_catalog.pg_class nc ON nc.oid = ni.inhrelid
              WHERE ni.inhparent = p.oid
                AND pg_catalog.pg_get_expr(nc.relpartbound, nc.oid) <> 'DEFAULT'
                AND nc.relname !~ ('^' || p.relname || '_[0-9]{6}([0-9]{2})?$'))
        GROUP BY p.oid
    ) t;

    IF resume_start IS NOT NULL
       AND (resume_start + partition_interval)::DATE > series_start THEN
        series_start := (resume_start + partition_interval)::DATE;
    END IF;

    -- Counted from the RESUMED start, so the safety limit bounds the work this run
    -- will actually do. Counting from the pinned minimum meant a long-lived daily
    -- deployment eventually tripped a guard about a MinDateTimeUtc it could not
    -- change.
    SELECT count(*) INTO period_count
    FROM generate_series(series_start::timestamp, max_date_utc::timestamp, partition_interval);

    IF period_count > max_periods_per_table THEN
        RAISE EXCEPTION 'ERROR: MinDateTimeUtc implies % periods per table, above the safety limit of %. Each period creates one child table per partitioned table. Supply a later MinDateTimeUtc or a longer PartitionInterval. [MinDateTimeUtc: %, PartitionInterval: %]',
                        period_count, max_periods_per_table, min_date_utc, "PartitionInterval";
    END IF;

    -- Log.
    end_time := CLOCK_TIMESTAMP();
    duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000;
    RAISE NOTICE 'Step 1 completed. Duration: % milliseconds', duration_string;
    start_time := end_time;

    -- ======================================================================================
    -- Step 2: Create this call's batch of the missing period partitions.
    RAISE NOTICE 'Step 2 [Creating partitions]...';

    -- The managed tables, read ONCE, into arrays that the candidate pass and the
    -- creation loop below both use. The WHERE clause is the partition signature; see
    -- the note on the resume above.
    SELECT COALESCE(array_agg(p.oid ORDER BY p.relname), '{}'),
           COALESCE(array_agg(p.relname::TEXT ORDER BY p.relname), '{}'),
           COALESCE(array_agg(a.attname::TEXT ORDER BY p.relname), '{}'),
           COALESCE(array_agg(pg_catalog.pg_get_userbyid(p.relowner)::TEXT ORDER BY p.relname), '{}')
    INTO managed_oids, managed_names, managed_key_columns, managed_owners
    FROM pg_catalog.pg_partitioned_table pt
    JOIN pg_catalog.pg_class p        ON p.oid = pt.partrelid
    JOIN pg_catalog.pg_namespace n    ON n.oid = p.relnamespace AND n.nspname = 'gda'
    JOIN pg_catalog.pg_attribute a    ON a.attrelid = pt.partrelid AND a.attnum = pt.partattrs[0]
    WHERE pt.partstrat = 'r'
      AND pt.partnatts = 1
      AND a.atttypid = 'timestamp without time zone'::regtype
      AND EXISTS (
          SELECT 1
          FROM pg_catalog.pg_inherits i
          JOIN pg_catalog.pg_class dc ON dc.oid = i.inhrelid
          WHERE i.inhparent = p.oid
            AND dc.relname = p.relname || '_default'
            AND pg_catalog.pg_get_expr(dc.relpartbound, dc.oid) = 'DEFAULT')
      AND NOT EXISTS (
          SELECT 1
          FROM pg_catalog.pg_inherits i
          JOIN pg_catalog.pg_class nc ON nc.oid = i.inhrelid
          WHERE i.inhparent = p.oid
            AND pg_catalog.pg_get_expr(nc.relpartbound, nc.oid) <> 'DEFAULT'
            AND nc.relname !~ ('^' || p.relname || '_[0-9]{6}([0-9]{2})?$'));

    -- The candidate pass: the partitions still to create, every managed table's
    -- periods from the resumed start through max_date_utc, less those that already
    -- exist, matched by name in gda. Catalog lookups only, so it takes no lock, and
    -- on the overwhelmingly common run, which finds nothing to create, it is all
    -- this step does. Ordered oldest period first. This one list decides both where
    -- this call's batch ends and what the creation loop creates, so the two cannot
    -- disagree.
    SELECT COALESCE(array_agg(t.table_index::integer ORDER BY s.period_start, t.table_index), '{}'),
           COALESCE(array_agg(s.period_start ORDER BY s.period_start, t.table_index), '{}')
    INTO candidate_tables, candidate_starts
    FROM unnest(managed_names) WITH ORDINALITY AS t(table_name, table_index)
    CROSS JOIN LATERAL (
        SELECT g::DATE AS period_start
        FROM generate_series(series_start::timestamp, max_date_utc::timestamp, partition_interval) AS g
    ) s
    WHERE NOT EXISTS (
        SELECT 1
        FROM pg_catalog.pg_class c
        JOIN pg_catalog.pg_namespace cn ON cn.oid = c.relnamespace
        WHERE cn.nspname = 'gda'
          AND c.relname = t.table_name || '_' ||
              CASE WHEN "PartitionInterval" = 'monthly' THEN to_char(s.period_start, 'YYYYMM')
                   ELSE to_char(s.period_start, 'YYYYMMDD') END);

    -- This call's batch: whole periods, oldest first, as many as fit within
    -- MaxPartitionsToCreate partitions across all the tables, and always the first
    -- period with any to create. The first period left out is where the batch ends
    -- (create_until); nothing from it onward is created or moved by this call.
    FOR group_start, group_size IN
        SELECT u.period_start, count(*)
        FROM unnest(candidate_starts) AS u(period_start)
        GROUP BY u.period_start
        ORDER BY u.period_start
    LOOP
        IF partitions_in_batch > 0 AND partitions_in_batch + group_size > "MaxPartitionsToCreate" THEN
            create_until := group_start;
            more_remain := TRUE;
            EXIT;
        END IF;

        IF batch_start IS NULL THEN
            batch_start := group_start;
        END IF;
        partitions_in_batch := partitions_in_batch + group_size;
    END LOOP;

    FOR table_index IN 1 .. COALESCE(array_length(managed_oids, 1), 0) LOOP
        tables_processed := tables_processed + 1;
        default_child := managed_names[table_index] || '_default';
        default_detached := FALSE;

        -- Nothing of this table's in this call's batch: no lock is taken on it.
        IF NOT EXISTS (
            SELECT 1
            FROM generate_subscripts(candidate_tables, 1) AS ci
            WHERE candidate_tables[ci] = table_index
              AND (create_until IS NULL OR candidate_starts[ci] < create_until))
        THEN
            CONTINUE;
        END IF;

        -- PostgreSQL validates a new partition against the DEFAULT partition and
        -- refuses if any row there would have belonged to it. Detaching DEFAULT
        -- first sidesteps that, and lets those rows be filed afterwards. Each call
        -- is one transaction, so a failure anywhere below rolls the detach back
        -- with it - DEFAULT is never left detached.
        EXECUTE format('SELECT EXISTS (SELECT 1 FROM gda.%I)', default_child) INTO default_has_rows;

        IF default_has_rows THEN
            EXECUTE format('ALTER TABLE gda.%I DETACH PARTITION gda.%I', managed_names[table_index], default_child);
            default_detached := TRUE;
            RAISE NOTICE '> %: DEFAULT partition holds rows; detached it so the new partitions can be created.', managed_names[table_index];
        END IF;

        -- Create this table's partitions in this call's batch, oldest first.
        FOR candidate_index IN 1 .. COALESCE(array_length(candidate_tables, 1), 0) LOOP
            CONTINUE WHEN candidate_tables[candidate_index] <> table_index;
            partition_start := candidate_starts[candidate_index];
            CONTINUE WHEN create_until IS NOT NULL AND partition_start >= create_until;

            partition_end := (partition_start + partition_interval)::DATE;
            partition_name := managed_names[table_index] || '_' ||
                CASE WHEN "PartitionInterval" = 'monthly' THEN to_char(partition_start, 'YYYYMM')
                     ELSE to_char(partition_start, 'YYYYMMDD') END;

            EXECUTE format('CREATE TABLE gda.%I PARTITION OF gda.%I FOR VALUES FROM (%L) TO (%L)',
                           partition_name, managed_names[table_index], partition_start, partition_end);
            -- Match the parent's owner, so a partition created by a
            -- superuser is still writable by the adapter's own role.
            EXECUTE format('ALTER TABLE gda.%I OWNER TO %I', partition_name, managed_owners[table_index]);
            partitions_created := partitions_created + 1;
            RAISE NOTICE '> Created partition %.', partition_name;
        END LOOP;

        -- File the rows that were waiting in DEFAULT, then put DEFAULT back.
        IF default_detached THEN
            -- Read the bounds back out of the catalog rather than recomputing
            -- them, and test membership against the resulting set of ranges.
            -- That makes this ONE scan of the default rather than one per
            -- period, and means no assumption that the periods are contiguous -
            -- a row falling in a gap simply stays in DEFAULT instead of being
            -- routed at a partition that does not exist.
            --
            -- The scan is also limited to this call's batch, from its first
            -- period to create_until. A row dated in an older period whose
            -- partition exists cannot be in DEFAULT (attaching DEFAULT would have
            -- failed), so the limit moves nothing less; it keeps the rows of the
            -- periods a later call creates where they are until that call, and
            -- lets the scan use the key column's index.
            SELECT array_agg(tsrange(b.lo::timestamp, b.hi::timestamp, '[)'))
            INTO period_ranges
            FROM pg_catalog.pg_inherits i
            JOIN pg_catalog.pg_class c ON c.oid = i.inhrelid
            CROSS JOIN LATERAL (
                SELECT substring(pg_catalog.pg_get_expr(c.relpartbound, c.oid) FROM 'FROM \(''([^'']+)''\)') AS lo,
                       substring(pg_catalog.pg_get_expr(c.relpartbound, c.oid) FROM 'TO \(''([^'']+)''\)')   AS hi
            ) b
            WHERE i.inhparent = managed_oids[table_index]
              AND b.lo IS NOT NULL
              AND b.hi IS NOT NULL;

            IF period_ranges IS NOT NULL THEN
                -- Inserted into the PARENT, not into a child: routing decides
                -- where each row lands. OVERRIDING SYSTEM VALUE preserves the
                -- existing "id" values, which are GENERATED ALWAYS.
                EXECUTE format(
                    'WITH moved AS (
                         DELETE FROM gda.%I d
                         WHERE d.%I >= $2
                           AND d.%I < $3
                           AND EXISTS (SELECT 1 FROM unnest($1) r WHERE d.%I <@ r)
                         RETURNING d.*)
                     INSERT INTO gda.%I OVERRIDING SYSTEM VALUE SELECT * FROM moved',
                    default_child, managed_key_columns[table_index], managed_key_columns[table_index],
                    managed_key_columns[table_index], managed_names[table_index])
                USING period_ranges, batch_start::timestamp, COALESCE(create_until::timestamp, 'infinity'::timestamp);
                GET DIAGNOSTICS rows_moved = ROW_COUNT;

                IF rows_moved > 0 THEN
                    RAISE NOTICE '>   Moved % row(s) out of % and into their period partitions.', rows_moved, default_child;
                END IF;
            END IF;

            -- This re-validates the default partition, so it fails rather than
            -- misfiling anything if a row that belongs to a period partition is
            -- somehow still here.
            EXECUTE format('ALTER TABLE gda.%I ATTACH PARTITION gda.%I DEFAULT', managed_names[table_index], default_child);
        END IF;
    END LOOP;

    -- A call that reports more to do must have done some, or a caller that calls
    -- until FALSE would never stop. The batch always holds at least one period, so
    -- this cannot happen; it is checked rather than assumed.
    IF more_remain AND partitions_created = 0 THEN
        RAISE EXCEPTION 'ERROR: More partitions remain to be created, but this call created none. [first period left: %]', create_until;
    END IF;

    -- Log.
    end_time := CLOCK_TIMESTAMP();
    duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000;
    RAISE NOTICE 'Step 2 completed. % partition(s) created across % table(s). Duration: % milliseconds',
                 partitions_created, tables_processed, duration_string;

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

ALTER FUNCTION gda."spManageDigPartitions"(timestamp without time zone, text, integer)
    OWNER TO geotabdigadapter_client;

GRANT EXECUTE ON FUNCTION gda."spManageDigPartitions"(timestamp without time zone, text, integer)
    TO geotabdigadapter_client;

REVOKE ALL ON FUNCTION gda."spManageDigPartitions"(timestamp without time zone, text, integer)
    FROM PUBLIC;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Function: spRetireDigPartitions
DROP FUNCTION IF EXISTS gda."spRetireDigPartitions"(timestamp without time zone, boolean);

-- Reclaims the space held by failure records older than a cutoff, by dropping
-- whole partitions rather than by deleting rows. The DatabaseMaintenanceService
-- calls it with Execute => true when automatic retention is enabled; an
-- operator can call it with the default Execute => false to see exactly what
-- would be dropped, and nothing else.
--
--   SELECT * FROM gda."spRetireDigPartitions"('2026-01-01');        -- report only
--   SELECT * FROM gda."spRetireDigPartitions"('2026-01-01', true);  -- perform it
--
-- THIS DELETES DATA and cannot be undone. Only partitions whose ENTIRE range
-- lies before the cutoff are dropped, so the current period is never affected,
-- but the records inside a dropped partition are gone. Take a backup, or set
-- EnableAutomaticRetention to false, if the failure history has to be kept.
--
-- In Execute mode it works in batches. One call retires at most
-- MaxPartitionsToRetire partitions, and the "MorePartitionsRemain" column, the
-- same on every row the call returns, is TRUE when the call stopped because it
-- reached that number: call it again, in a new transaction, until it is FALSE.
-- The DatabaseMaintenanceService does exactly that. Each call is its own
-- transaction, so the partitions an earlier call retired stay retired whatever
-- happens to a later one.
--
-- Why batches: a transaction keeps every lock it takes until it ends, and
-- detaching and dropping a partition locks the partition, its indexes, and its
-- TOAST table and TOAST index - about nine entries in the server's shared lock
-- table, which every database on the server shares and whose size is fixed when
-- the server starts (7,808 entries with PostgreSQL's default settings). Before
-- version 5.3.0.0 one call retired everything retirable in one transaction, and
-- on the daily interval a few months of history past the cutoff was enough to
-- need more entries than the whole server has: the call then failed with "out
-- of shared memory" on every run, while any other session on the server could
-- fail the same way. The default of 100 keeps a call under a thousand entries.
--
-- The walk goes oldest period first across all the tables, and each DEFAULT
-- partition comes after every period partition, so a parent is still locked
-- before its DEFAULT partition, as before. Each partition detached and dropped,
-- and each DEFAULT partition emptied, counts one towards MaxPartitionsToRetire.
-- "MorePartitionsRemain" means the call stopped at that number and nothing else:
-- when what it retired was exactly the last of what was retirable, the next call
-- finds nothing and returns FALSE. Report mode removes nothing and takes no
-- DETACH or TRUNCATE lock, so it is not capped: it reports everything retirable,
-- its "MorePartitionsRemain" is always FALSE, and its summary says how many
-- Execute calls that is.
--
-- The DROP before this comment: before version 5.3.0.0 the function took two
-- arguments and returned three columns. A function's result type can't be
-- changed in place, and the two-argument version must not be left beside this
-- one: a call giving one or two arguments would then match both, and PostgreSQL
-- would refuse it as ambiguous. Dropping it also discards any privilege granted
-- on it by hand; the grants below are the ones the adapter needs.
--
-- The DEFAULT partition has no range to compare against the cutoff, so it can
-- never be retired BY PERIOD - but it is not exempt from retention. It is
-- emptied when EVERY row in it predates the cutoff. That is the same
-- all-or-nothing rule SQL Server's open-ended leading partition follows there:
-- that partition is truncated only once the cutoff passes the boundary above
-- it. So neither provider removes a record newer than the cutoff, and neither
-- leaves a back-dated one permanently unreclaimable.
--
-- Retiring it by CONTENT is the only route available, because a row that
-- predates the pinned InitialMinDateTimeUtc can never be filed into a period
-- afterwards: spManageDigPartitions REFUSES a MinDateTimeUtc earlier than the
-- recorded one, since the existing partitions were cut on it. Telling an
-- operator to lower it - which this function used to do - is advice the other
-- procedure rejects outright.
--
-- Unlike the MyGeotab API Adapter's retirement utility this both detaches AND
-- drops, and it does not refuse while the adapter is connected. That utility is
-- an operator tool whose job is to hand the operator a detached table to
-- archive; this is a service the adapter runs itself, and the service pauses
-- the other services around it. DETACH still takes a brief ACCESS EXCLUSIVE
-- lock on the parent table, which is why it runs inside that pause.
--
-- The gda schema has no foreign keys, so - again unlike the API Adapter's -
-- this needs no dependency ordering and no retry for partitions pinned by a
-- referencing row.
--
-- Parameters:
--   OlderThan:             Partitions whose whole range precedes this are
--                          retirable.
--   Execute:               FALSE (the default) reports; TRUE performs.
--   MaxPartitionsToRetire: The most partitions one call retires in Execute mode,
--                          a DEFAULT partition emptied counting as one. 1 or
--                          more, in report mode too; the default is 100.
--
-- Returns: one row per partition retired or declined, then a summary row. Every
-- row carries the same "MorePartitionsRemain"; the rows are produced only once
-- the walk has ended, which is what lets that column be the same on all of them.
--
-- The partition signature is the one documented on spManageDigPartitions, and
-- the predicate below is deliberately identical to that function's. The two
-- MUST agree: a table one manages and the other ignores would grow forever.
CREATE OR REPLACE FUNCTION gda."spRetireDigPartitions"(
    "OlderThan" timestamp without time zone,
    "Execute" boolean DEFAULT false,
    "MaxPartitionsToRetire" integer DEFAULT 100)
    RETURNS TABLE("Object" text, "Action" text, "Detail" text, "MorePartitionsRemain" boolean)
    LANGUAGE 'plpgsql'
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
DECLARE
    rec RECORD;
    lo TEXT;
    hi TEXT;
    hi_ts TIMESTAMP;
    approx_rows TEXT;
    default_has_rows boolean;
    -- Counted apart from `retired`, because emptying the catch-all is not retiring a partition:
    -- the partition deliberately stays, and a summary saying "N partition(s) retired" when none
    -- was is a wrong audit trail for an operation that permanently deletes records.
    emptied integer := 0;
    default_all_retirable boolean;
    candidates integer := 0;
    retired integer := 0;
    more_remain boolean := false;
    -- The report, held until the walk has ended; see the note on this function.
    report_objects text[] := '{}';
    report_actions text[] := '{}';
    report_details text[] := '{}';
    report_index integer;
BEGIN
    -- ======================================================================================
    -- Validate input parameter values.
    IF "OlderThan" IS NULL THEN
        RAISE EXCEPTION 'ERROR: OlderThan is required. Example: SELECT * FROM gda."spRetireDigPartitions"(''2026-01-01'');';
    END IF;

    IF "OlderThan" > (CURRENT_TIMESTAMP AT TIME ZONE 'UTC') THEN
        RAISE EXCEPTION 'ERROR: OlderThan is in the future. Refusing: this would drop partitions holding current records.';
    END IF;

    -- Refused in report mode as well, although report mode is not capped, so that one rule holds
    -- for every call.
    IF "MaxPartitionsToRetire" IS NULL OR "MaxPartitionsToRetire" < 1 THEN
        RAISE EXCEPTION 'ERROR: MaxPartitionsToRetire must be 1 or more. [MaxPartitionsToRetire: %]',
                        COALESCE("MaxPartitionsToRetire"::TEXT, 'NULL');
    END IF;

    -- Every lock this function takes - a DEFAULT partition's ACCESS EXCLUSIVE below, and whatever
    -- DETACH and DROP take - waits at most 30 seconds. Without a limit a long reader of a fail table
    -- held the run, and the telemetry pause around it, for up to the statement timeout of an hour;
    -- with it the run fails in seconds, says why, and is tried again at the next interval. The
    -- setting is local to this call's transaction.
    PERFORM set_config('lock_timeout', '30s', true);

    IF "Execute" THEN
        RAISE NOTICE 'EXECUTE MODE: partitions entirely older than % are being dropped, at most % in this call. This deletes data.', "OlderThan", "MaxPartitionsToRetire";
    ELSE
        RAISE NOTICE 'REPORT ONLY: no changes are made. The report lists what Execute => true would do.';
    END IF;

    -- ======================================================================================
    -- Walk every partition of every managed table: the period partitions oldest period first
    -- across all the tables, then the DEFAULT partitions.
    FOR rec IN
        SELECT p.relname                                                     AS parent_name,
               c.relname                                                     AS child_name,
               a.attname                                                     AS key_column,
               pg_catalog.pg_get_expr(c.relpartbound, c.oid)                 AS bounds,
               c.reltuples                                                   AS reltuples,
               pg_catalog.pg_size_pretty(pg_catalog.pg_total_relation_size(c.oid)) AS total_size
        FROM pg_catalog.pg_partitioned_table pt
        JOIN pg_catalog.pg_class p        ON p.oid = pt.partrelid
        JOIN pg_catalog.pg_namespace n    ON n.oid = p.relnamespace AND n.nspname = 'gda'
        JOIN pg_catalog.pg_attribute a    ON a.attrelid = pt.partrelid AND a.attnum = pt.partattrs[0]
        JOIN pg_catalog.pg_inherits i     ON i.inhparent = p.oid
        JOIN pg_catalog.pg_class c        ON c.oid = i.inhrelid
        WHERE pt.partstrat = 'r'
          AND pt.partnatts = 1
          AND a.atttypid = 'timestamp without time zone'::regtype
          AND EXISTS (
              SELECT 1
              FROM pg_catalog.pg_inherits i2
              JOIN pg_catalog.pg_class dc ON dc.oid = i2.inhrelid
              WHERE i2.inhparent = p.oid
                AND dc.relname = p.relname || '_default'
                AND pg_catalog.pg_get_expr(dc.relpartbound, dc.oid) = 'DEFAULT')
          AND NOT EXISTS (
              SELECT 1
              FROM pg_catalog.pg_inherits i3
              JOIN pg_catalog.pg_class nc ON nc.oid = i3.inhrelid
              WHERE i3.inhparent = p.oid
                AND pg_catalog.pg_get_expr(nc.relpartbound, nc.oid) <> 'DEFAULT'
                AND nc.relname !~ ('^' || p.relname || '_[0-9]{6}([0-9]{2})?$'))
        ORDER BY pg_catalog.pg_get_expr(c.relpartbound, c.oid) = 'DEFAULT',
                 substring(pg_catalog.pg_get_expr(c.relpartbound, c.oid) FROM 'FROM \(''([^'']+)''\)')::timestamp NULLS FIRST,
                 p.relname,
                 c.relname
    LOOP
        -- Execute mode stops once this call has retired MaxPartitionsToRetire partitions, before
        -- it takes any lock on the next one, and reports that more remain.
        IF "Execute" AND retired + emptied >= "MaxPartitionsToRetire" THEN
            more_remain := true;
            EXIT;
        END IF;

        approx_rows := CASE WHEN rec.reltuples < 0 THEN 'unknown' ELSE rec.reltuples::bigint::text END;

        -- The DEFAULT partition cannot be retired BY PERIOD - it has no range to
        -- compare against the cutoff - so it is retired by CONTENT instead: it is
        -- emptied when every row in it predates the cutoff, and left alone
        -- otherwise. See the note on this function for why that is the same rule
        -- SQL Server's leading partition follows, and why leaving it exempt made a
        -- back-dated record reclaimable on one provider and immortal on the other.
        --
        -- Both probes below are EXISTS rather than reltuples, which is -1 on a
        -- partition that has never been analyzed and only becomes 0 once ANALYZE
        -- or autovacuum has visited it. Treating -1 as a row count would make
        -- every never-analyzed DEFAULT partition look occupied, and the second
        -- probe would then find nothing newer than the cutoff and report a
        -- retirement of an empty table on every fresh install. Testing
        -- reltuples > 0 instead would trade that for the worse error of staying
        -- silent about a partition that really does hold rows but has not been
        -- analyzed yet. Each probe stops at the first row it finds.
        IF rec.bounds = 'DEFAULT' THEN
            -- First look WITHOUT a lock. A DEFAULT partition is almost always empty - a row
            -- reaches one only when its date falls outside every period partition - and an
            -- empty one needs nothing, so the usual run takes no lock here at all. Locking all
            -- thirteen first, on every run, queued this function (and the telemetry pause around
            -- it) behind any long reader of a fail table, such as a nightly pg_dump, and could
            -- make a parallel dump fail outright. A row that arrives after this look is safe: an
            -- empty partition is skipped rather than truncated, and the next run sees the row.
            EXECUTE format('SELECT EXISTS (SELECT 1 FROM gda.%I)', rec.child_name)
                INTO default_has_rows;

            IF NOT default_has_rows THEN
                CONTINUE;
            END IF;

            -- It holds rows. Take the lock the TRUNCATE below takes anyway, BEFORE deciding, and
            -- decide again under it rather than leaving the lock to the TRUNCATE.
            --
            -- DatabaseMaintenanceService calls this function on a STANDALONE, autocommitting
            -- connection, so each statement reads its own snapshot. Without this there is a
            -- window between "nothing in this partition is newer than the cutoff" and the
            -- TRUNCATE, and a row another process commits into the partition inside that window
            -- is invisible to the probe and destroyed by the TRUNCATE without ever having been
            -- considered.
            --
            -- The maintenance pause does NOT close that window. It coordinates through the
            -- in-memory state machine, which is per PROCESS, and README section 7.7 endorses
            -- running different services on different hosts - in which case the service doing
            -- this has paused nothing that writes here. The lock spans processes; the pause
            -- does not.
            --
            -- Report mode takes no lock: it removes nothing, and a read-only report has no
            -- business blocking writers.
            IF "Execute" THEN
                EXECUTE format('LOCK TABLE gda.%I IN ACCESS EXCLUSIVE MODE', rec.child_name);

                EXECUTE format('SELECT EXISTS (SELECT 1 FROM gda.%I)', rec.child_name)
                    INTO default_has_rows;

                IF NOT default_has_rows THEN
                    CONTINUE;
                END IF;
            END IF;

            EXECUTE format('SELECT NOT EXISTS (SELECT 1 FROM gda.%I WHERE %I >= $1)',
                           rec.child_name, rec.key_column)
                INTO default_all_retirable USING "OlderThan";

            IF NOT default_all_retirable THEN
                "Object" := 'gda."' || rec.child_name || '"';
                "Action" := 'NOT RETIRABLE YET - DEFAULT partition';
                "Detail" := 'Approx. ' || approx_rows || ' row(s) fall outside every period partition, and at least one of them is newer than ' || "OlderThan"::text || '. They share one partition, so they are reclaimed together once the cutoff passes all of them. Nothing is wrong; this is telling you when they go.';
                report_objects := array_append(report_objects, "Object");
                report_actions := array_append(report_actions, "Action");
                report_details := array_append(report_details, "Detail");
                CONTINUE;
            END IF;

            candidates := candidates + 1;

            IF "Execute" THEN
                -- TRUNCATE, not DETACH and DROP. The partition signature requires a
                -- DEFAULT child to exist, and spManageDigPartitions detaches and
                -- re-attaches this very table; dropping it would break both.
                -- Emptying reclaims the space and leaves the partition in place.
                EXECUTE format('TRUNCATE TABLE gda.%I', rec.child_name);
                emptied := emptied + 1;
                RAISE NOTICE '> Emptied DEFAULT partition % [approx. % row(s); %].',
                             rec.child_name, approx_rows, rec.total_size;

                "Object" := 'gda."' || rec.child_name || '"';
                "Action" := 'RETIRED - DEFAULT partition emptied';
                "Detail" := 'Every row predated ' || "OlderThan"::text || '; approx. ' || approx_rows || ' row(s); ' || rec.total_size || ' reclaimed.';
                report_objects := array_append(report_objects, "Object");
                report_actions := array_append(report_actions, "Action");
                report_details := array_append(report_details, "Detail");
            ELSE
                "Object" := 'gda."' || rec.child_name || '"';
                "Action" := 'WOULD RETIRE - empty DEFAULT partition';
                "Detail" := 'Every row predates ' || "OlderThan"::text || '; approx. ' || approx_rows || ' row(s); ' || rec.total_size || ' would be reclaimed.';
                report_objects := array_append(report_objects, "Object");
                report_actions := array_append(report_actions, "Action");
                report_details := array_append(report_details, "Detail");
            END IF;

            CONTINUE;
        END IF;

        lo := substring(rec.bounds FROM 'FROM \(''([^'']+)''\)');
        hi := substring(rec.bounds FROM 'TO \(''([^'']+)''\)');

        IF hi IS NULL THEN
            "Object" := 'gda."' || rec.child_name || '"';
            "Action" := 'SKIPPED - unrecognized partition bounds';
            "Detail" := rec.bounds;
            report_objects := array_append(report_objects, "Object");
            report_actions := array_append(report_actions, "Action");
            report_details := array_append(report_details, "Detail");
            CONTINUE;
        END IF;

        hi_ts := hi::timestamp;

        -- Only a partition whose ENTIRE range precedes the cutoff is retirable,
        -- so the period the cutoff falls inside is always left alone.
        IF hi_ts <= "OlderThan" THEN
            candidates := candidates + 1;

            IF "Execute" THEN
                EXECUTE format('ALTER TABLE gda.%I DETACH PARTITION gda.%I', rec.parent_name, rec.child_name);
                EXECUTE format('DROP TABLE gda.%I', rec.child_name);
                retired := retired + 1;
                RAISE NOTICE '> Retired partition % [% to %; approx. % row(s); %].',
                             rec.child_name, COALESCE(lo, 'MINVALUE'), hi, approx_rows, rec.total_size;

                "Object" := 'gda."' || rec.child_name || '"';
                "Action" := 'RETIRED - detached and dropped';
                "Detail" := 'Range ' || COALESCE(lo, 'MINVALUE') || ' to ' || hi || '; approx. ' || approx_rows || ' row(s); ' || rec.total_size || ' reclaimed.';
                report_objects := array_append(report_objects, "Object");
                report_actions := array_append(report_actions, "Action");
                report_details := array_append(report_details, "Detail");
            ELSE
                "Object" := 'gda."' || rec.child_name || '"';
                "Action" := 'WOULD RETIRE - detach and drop';
                "Detail" := 'Range ' || COALESCE(lo, 'MINVALUE') || ' to ' || hi || '; approx. ' || approx_rows || ' row(s); ' || rec.total_size || ' would be reclaimed.';
                report_objects := array_append(report_objects, "Object");
                report_actions := array_append(report_actions, "Action");
                report_details := array_append(report_details, "Detail");
            END IF;
        END IF;
    END LOOP;

    -- ======================================================================================
    -- Summary.
    "Object" := current_database();
    "Action" := CASE
        WHEN candidates = 0 THEN 'Nothing to retire - no partition lies entirely before ' || "OlderThan"::date || ', and no catch-all partition holds only records older than it'
        WHEN "Execute"      THEN CASE
                                     WHEN emptied = 0 THEN retired || ' partition(s) retired'
                                     WHEN retired = 0 THEN emptied || ' catch-all partition(s) emptied'
                                     ELSE retired || ' partition(s) retired and ' || emptied || ' catch-all partition(s) emptied'
                                 END
                                 || CASE WHEN more_remain THEN ' - more may remain; call again' ELSE '' END
        ELSE                     candidates || ' partition(s) would be retired'
    END;
    "Detail" := CASE
        WHEN candidates = 0 THEN 'No changes were made.'
        WHEN "Execute"      THEN 'The records in those partitions have been permanently deleted - a partition whose whole period predates the cutoff by dropping it, a catch-all partition whose every record predates the cutoff by emptying it.'
                                 || CASE WHEN more_remain THEN ' This call stopped at MaxPartitionsToRetire (' || "MaxPartitionsToRetire" || '); call it again, in a new transaction, until MorePartitionsRemain is false.' ELSE '' END
        ELSE                     'Re-run with Execute => true to perform this. It cannot be undone. At MaxPartitionsToRetire ' || "MaxPartitionsToRetire" || ', a run needs about ' || ((candidates - 1) / "MaxPartitionsToRetire" + 1) || ' call(s), each in a new transaction, until MorePartitionsRemain is false; in report mode MorePartitionsRemain is always false.'
    END;
    report_objects := array_append(report_objects, "Object");
    report_actions := array_append(report_actions, "Action");
    report_details := array_append(report_details, "Detail");

    IF more_remain THEN
        RAISE NOTICE 'Retired % partition(s) and emptied % catch-all partition(s); this call stopped at % and more may remain. Call this function again, in a new transaction, until MorePartitionsRemain is false.', retired, emptied, "MaxPartitionsToRetire";
    END IF;

    -- The report, now that the walk has ended, with the same MorePartitionsRemain on every row.
    FOR report_index IN 1 .. array_length(report_objects, 1) LOOP
        "Object" := report_objects[report_index];
        "Action" := report_actions[report_index];
        "Detail" := report_details[report_index];
        "MorePartitionsRemain" := more_remain;
        RETURN NEXT;
    END LOOP;

    RETURN;
END;
$BODY$;

ALTER FUNCTION gda."spRetireDigPartitions"(timestamp without time zone, boolean, integer)
    OWNER TO geotabdigadapter_client;

GRANT EXECUTE ON FUNCTION gda."spRetireDigPartitions"(timestamp without time zone, boolean, integer)
    TO geotabdigadapter_client;

REVOKE ALL ON FUNCTION gda."spRetireDigPartitions"(timestamp without time zone, boolean, integer)
    FROM PUBLIC;

-- [START] Level 2 maintenance view: measured only where the catalog cannot rule an index out
-- Change 6. The view below is kept identical to its definition in
-- PG_CumulativeSchemaCreation.sql, its comment included, apart from CREATE OR
-- REPLACE. Its new column, IndexBloatRatioMeasured, comes last, which CREATE OR
-- REPLACE VIEW allows, and the view keeps its owner and grants.
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create View: vwStatsForLevel2DigMaintenance
--
-- Every valid B-tree index in the gda schema, with its size and its bloat
-- ratio: the fraction of the index that is free space, as a RATIO (0..1).
-- Unlike the Level 1 view this applies no threshold to the rows it returns. The
-- adapter reindexes where the bloat ratio exceeds 0.3 and the index is larger
-- than 1000 bytes, and those two thresholds live only in the adapter
-- (DigMaintenanceThresholds).
--
-- ONLY VALID B-TREE INDEXES, the only kind the adapter creates. pgstattuple
-- raises an error for a BRIN, GIN or SP-GiST index, or an extension's; on
-- PostgreSQL minor releases before 13.23, 14.20, 15.15, 16.11, 17.7 and 18.1 it can
-- for a hash or GiST index too (an empty page, which a hash index gains as it
-- grows); and it does for an invalid index of any kind, such as one that a
-- CREATE INDEX CONCURRENTLY or REINDEX INDEX CONCURRENTLY that failed leaves
-- behind. Before version 5.3.0.0 the view listed every index, so one such
-- index, which a customer may add, failed every read of the view, and so every
-- Level 2 run. Level 2 maintenance now leaves every index but a valid B-tree
-- alone. (The adapter drops the leftovers of its own concurrent rebuilds before
-- it reads the view; drop any other invalid index, or rebuild it with REINDEX.)
--
-- MEASURED ONLY WHERE THE CATALOG CANNOT RULE THE INDEX OUT. pgstattuple reads
-- an index in full, so the view first estimates, from the catalog alone
-- (pg_class, pg_index, pg_attribute, pg_type and pg_stats), the most free space
-- each index could hold, and measures with pgstattuple (through
-- fnDigIndexSpaceStats) only an index whose estimate exceeds 0.25, or that has
-- none. IndexBloatRatioMeasured says which rows were measured: for those,
-- IndexBloatRatio is pgstattuple's ratio, as before; for the others it is the
-- estimate. The adapter rebuilds only a measured index.
--
-- The estimate is designed to err high: it counts the least space the index's
-- entries can take, and takes the rest of its pages as free. So:
--   - each entry is counted as its 8-byte header and 4-byte line pointer plus the
--     average width of its key columns, with no alignment padding and no null
--     bitmap, by the type the index stores each as (a name column, for one, is
--     stored as a string of its own length, not in 64 bytes). A variable-width
--     key column is counted only where the index can't compress it (it may
--     compress a value of over 510 bytes): a varchar or char column whose longest
--     value fits in 510 bytes. Any other counts as no bytes;
--   - every page after the metapage is counted as 8192 bytes free less its
--     entries, as pgstattuple counts a deleted or unused page as wholly free, so
--     page headers, the high key on each page and every internal page but the root
--     count as free space too;
--   - the root page is counted as used where it is known to be an internal page,
--     on which pgstattuple counts no free space: where the index has three pages
--     or more and its entries take more than one leaf page holds (8152 bytes). They
--     then fill at least two leaf pages, so a page split has completed and given
--     the index an internal root, and a B-tree's height never decreases. Three
--     pages alone are not enough: a crash during the first split can leave an
--     empty page behind with the root still a leaf page;
--   - deduplication may store a repeated key once, with a 6-byte heap pointer for
--     each row. In a unique index whose key columns are all NOT NULL only the old
--     versions of rows repeat, so its entries beyond the table's row count are
--     taken to be 6 bytes each. Any other index is taken to hold as few distinct
--     keys as it can, the largest n_distinct of any one of its key columns, or is
--     measured when a key column's n_distinct has been set by hand (ALTER TABLE
--     ... SET (n_distinct = ...); after resetting it, run ANALYZE, as pg_stats
--     keeps the value set until then). n_distinct comes from ANALYZE's sample,
--     and can be too high on a table far larger than the sample: one with more
--     rows than the sample's size squared, divided by 20 (45 million at the
--     default statistics target of 100). Measuring every such index on every run
--     would read most of a large database's indexes, so such an index carries its
--     estimate, and also has a day of the week (UTC), chosen by a hash of its
--     oid. It is measured when that day falls after the date of the last
--     successful Level 2 run (in DigMaintenanceLogs), up to and including today:
--     on the daily default, on its day each week; after a day without a
--     successful run, on the next run; and on every run when there has been no
--     successful run for a week or more, or none yet. So an estimate too low there
--     delays a reindex by about a week, and by another week each time the run
--     that measures it stops at the maintenance window's end before reaching it.
--     The dates compare the adapter's clock (StartTimeUtc) with the database
--     server's (now()): keep the two in step.
-- An index has no estimate, and is measured, where it is partial (ANALYZE only estimates,
-- from a sample, how many rows it holds, and the queue indexes the claim
-- functions use are partial); where the server's page size is not 8192 bytes
-- (the estimate's arithmetic assumes it); where its table has never been
-- vacuumed or analyzed; where a key column has no statistics (an expression,
-- say); and where the estimate finds its entries would fill its pages (its
-- inputs are then wrong). An index of one page holds only its metapage and is
-- given 0. The estimate trusts the statistics that VACUUM and ANALYZE keep: the
-- gap between the cutoff and the reindex threshold absorbs a row count about 7%
-- too high, but not statistics that are wrong in other ways. The estimate
-- keeps its own B-tree test (is_btree), which the view's filter already
-- ensures, so that it can never apply to an index of another kind.
--
-- THE 0.25 BELOW IS DigMaintenanceThresholds.PG_Level2MeasureCutoff_BloatRatio,
-- AND MUST STAY AT OR BELOW THE ADAPTER'S REINDEX THRESHOLD,
-- PG_ReindexThreshold_BloatRatio: an index whose ratio lay between the two would
-- carry its estimate, never be measured, and so never be reindexed. A unit test
-- reads this script and checks both. The 2 in last_level2_run is
-- DigMaintenanceType.Level2, which the same test checks.
--
-- The adapter's role needs no right beyond the ones it has: pg_stats shows a
-- table's statistics to a role that may read the table, and
-- geotabdigadapter_client owns every gda table. Reading the view still requires
-- pgstattuple, and EXECUTE on it, which the adapter checks before it reads the
-- view; without them, the view raises an error as soon as it measures an index.
--
-- An index on a partitioned table is not listed itself - pg_stat_user_indexes
-- has no row for it - but the index on each of its partitions is, and each of
-- those is reindexed on its own.
--
-- Modelled on the MyGeotab API Adapter's public."vwStatsForLevel2DBMaintenance",
-- scoped to the gda schema instead of public, reading this adapter's own
-- maintenance log, and measuring through fnDigIndexSpaceStats. Its estimate
-- counts the root page as used, as above, which spares measuring thousands of
-- small fail-table partition indexes.
CREATE OR REPLACE VIEW gda."vwStatsForLevel2DigMaintenance" AS
WITH index_info AS (
    SELECT i.schemaname,
        i.relname AS tablename,
        i.indexrelname AS indexname,
        i.indexrelid AS index_oid,
        i.relid AS table_oid,
        x.indisunique,
        x.indkey,
        (am.amname = 'btree') AS is_btree,
        (x.indpred IS NOT NULL) AS is_partial,
        ic.reltuples AS index_tuples,
        tc.reltuples AS table_tuples,
        pg_catalog.pg_relation_size(i.indexrelid::regclass) AS index_size_bytes
    FROM pg_catalog.pg_stat_user_indexes i
    JOIN pg_catalog.pg_index x ON x.indexrelid = i.indexrelid
    JOIN pg_catalog.pg_class ic ON ic.oid = i.indexrelid
    JOIN pg_catalog.pg_class tc ON tc.oid = i.relid
    JOIN pg_catalog.pg_am am ON am.oid = ic.relam
    WHERE i.schemaname = 'gda'
      AND am.amname = 'btree'
      AND x.indisvalid
), key_stats AS (
    SELECT ii.index_oid,
        count(*) AS key_columns,
        count(s.avg_width) AS key_columns_with_stats,
        sum(CASE
                WHEN t.typlen > 0
                    OR (t.typname IN ('varchar', 'bpchar') AND ia.atttypmod > 4 AND (ia.atttypmod - 4) * 4 + 4 <= 510)
                    THEN s.avg_width::double precision * (1 - s.null_frac)::double precision
                ELSE 0::double precision
            END) AS key_bytes,
        bool_and(a.attnotnull) AS key_columns_not_null,
        bool_or(COALESCE(a.attoptions::text LIKE '%n_distinct=%', false)) AS n_distinct_set_by_hand,
        max(CASE WHEN s.n_distinct < 0 THEN -s.n_distinct * ii.table_tuples ELSE s.n_distinct END) AS min_distinct_keys,
        min(COALESCE(NULLIF(a.attstattarget::integer, -1),
            pg_catalog.current_setting('default_statistics_target')::integer)) AS statistics_target
    FROM index_info ii
    CROSS JOIN LATERAL unnest(ii.indkey::smallint[]) WITH ORDINALITY AS k(attnum, ord)
    LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = ii.table_oid AND a.attnum = k.attnum AND k.attnum > 0
    LEFT JOIN pg_catalog.pg_attribute ia ON ia.attrelid = ii.index_oid AND ia.attnum = k.ord
    LEFT JOIN pg_catalog.pg_type t ON t.oid = ia.atttypid
    LEFT JOIN pg_catalog.pg_stats s ON s.schemaname = ii.schemaname AND s.tablename = ii.tablename
        AND s.attname = a.attname AND NOT s.inherited
    GROUP BY ii.index_oid
), live_bytes AS (
    SELECT ii.schemaname,
        ii.tablename,
        ii.indexname,
        ii.index_oid,
        ii.index_size_bytes,
        (ii.is_btree AND NOT ii.is_partial AND pg_catalog.current_setting('block_size') = '8192') AS estimable,
        (NOT (ii.indisunique AND ks.key_columns_not_null)
            AND ii.table_tuples > (300 * ks.statistics_target)::double precision ^ 2 / 20) AS distinct_count_untrusted,
        CASE
            WHEN ii.index_tuples < 0 OR ii.table_tuples < 0 OR ks.key_columns_with_stats < ks.key_columns
                THEN NULL::double precision
            WHEN ii.indisunique AND ks.key_columns_not_null
                THEN LEAST(ii.index_tuples, ii.table_tuples) * (12 + ks.key_bytes)
                    + GREATEST(ii.index_tuples - ii.table_tuples, 0) * 6
            WHEN ks.n_distinct_set_by_hand
                THEN NULL::double precision
            ELSE LEAST(ii.index_tuples * (12 + ks.key_bytes),
                LEAST(ks.min_distinct_keys, ii.index_tuples) * (12 + ks.key_bytes)
                + GREATEST(ii.index_tuples - ks.min_distinct_keys, 0) * 6)
        END AS min_live_bytes
    FROM index_info ii
    JOIN key_stats ks ON ks.index_oid = ii.index_oid
), free_bytes AS (
    SELECT lb.*,
        ((lb.index_size_bytes / 8192
            - CASE WHEN lb.index_size_bytes >= 3 * 8192 AND lb.min_live_bytes > 8152 THEN 2 ELSE 1 END)
            * 8192)::double precision AS usable_bytes
    FROM live_bytes lb
), last_level2_run AS (
    SELECT max(l."StartTimeUtc")::date AS last_date,
        (pg_catalog.now() AT TIME ZONE 'UTC')::date AS today
    FROM gda."DigMaintenanceLogs" l
    WHERE l."MaintenanceTypeId" = 2 AND l."Success"
), estimates AS (
    SELECT fb.schemaname,
        fb.tablename,
        fb.indexname,
        fb.index_oid,
        fb.index_size_bytes,
        CASE
            WHEN NOT fb.estimable THEN NULL::double precision
            WHEN fb.index_size_bytes <= 8192 THEN 0.0::double precision
            WHEN fb.min_live_bytes IS NULL THEN NULL::double precision
            WHEN fb.distinct_count_untrusted
                AND (lr.last_date IS NULL
                    OR pg_catalog.mod(pg_catalog.mod(pg_catalog.hashoid(fb.index_oid)::bigint + 2147483648, 7)
                        - pg_catalog.date_part('dow', lr.last_date)::bigint + 6, 7) + 1 <= lr.today - lr.last_date)
                THEN NULL::double precision
            WHEN fb.usable_bytes <= fb.min_live_bytes THEN NULL::double precision
            ELSE (fb.usable_bytes - fb.min_live_bytes) / fb.index_size_bytes::double precision
        END AS max_bloat_ratio
    FROM free_bytes fb
    CROSS JOIN last_level2_run lr
), results AS (
    SELECT e.schemaname,
        e.tablename,
        e.indexname,
        e.index_oid,
        e.index_size_bytes,
        e.max_bloat_ratio,
        (e.max_bloat_ratio IS NULL OR e.max_bloat_ratio > 0.25) AS measured
    FROM estimates e
), measurements AS (
    SELECT r.schemaname,
        r.tablename,
        r.indexname,
        r.index_size_bytes,
        r.max_bloat_ratio,
        r.measured,
        CASE
            WHEN r.measured THEN (
                SELECT st."FreeSpace"::double precision / NULLIF(st."TableLength", 0)::double precision
                FROM gda."fnDigIndexSpaceStats"(r.index_oid) st)
        END AS measured_bloat_ratio
    FROM results r
), orderedrows AS (
    SELECT m.schemaname AS "SchemaName",
        m.tablename AS "TableName",
        m.indexname AS "IndexName",
        pg_catalog.pg_size_pretty(m.index_size_bytes) AS "IndexSizeText",
        m.index_size_bytes AS "IndexSize",
        COALESCE(CASE WHEN m.measured THEN m.measured_bloat_ratio ELSE m.max_bloat_ratio END, 0.0::double precision) AS "IndexBloatRatio",
        m.measured AS "IndexBloatRatioMeasured"
    FROM measurements m
    ORDER BY m.index_size_bytes DESC,
        COALESCE(CASE WHEN m.measured THEN m.measured_bloat_ratio ELSE m.max_bloat_ratio END, 0.0::double precision) DESC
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

ALTER VIEW gda."vwStatsForLevel2DigMaintenance" OWNER TO geotabdigadapter_client;
-- [END] Level 2 maintenance view: measured only where the catalog cannot rule an index out

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update Table: DIGInvalidRecordsCursor (NextResultKey widened to bigint)
--
-- Change 7. The Data Intake Gateway declares the cursor of its invalid records answer
-- (NextResultKey, and the CurrentResultKey it echoes) as a 64-bit integer, so the column
-- that holds the adapter's cursor is widened from integer to bigint, as in
-- PG_CumulativeSchemaCreation.sql: NOT NULL, with a default of 0, which the adapter reads
-- as "start from the beginning". The stored value is kept, and so is the default, which
-- PostgreSQL converts with the column.
--
-- The block brings the column to that state, not only its type, so that a column widened
-- by hand upgrades too, and the script can be run again after a refusal: the type is
-- changed only if it is not bigint, the default set only if it is not 0, and NOT NULL set
-- only if the column allows NULL. If SET NOT NULL fails, because the row holds NULL, the
-- block fails as a whole, and Part 3 refuses the version row. As for changes 4 and 5,
-- nothing here runs unless Part 1's version check passed.
DO $$
DECLARE
    v_data_type text;
    v_is_nullable text;
    v_column_default text;
BEGIN
    IF current_setting('gda_upgrade.version_check_passed', true) IS DISTINCT FROM 'yes' THEN
        RETURN;
    END IF;

    SELECT c.data_type INTO v_data_type
    FROM information_schema.columns c
    WHERE c.table_schema = 'gda' AND c.table_name = 'DIGInvalidRecordsCursor' AND c.column_name = 'NextResultKey';
    IF NOT FOUND THEN
        -- The column is missing; Part 3 refuses the version row.
        RETURN;
    END IF;

    IF v_data_type IS DISTINCT FROM 'bigint' THEN
        ALTER TABLE gda."DIGInvalidRecordsCursor" ALTER COLUMN "NextResultKey" TYPE bigint;
    END IF;

    SELECT c.is_nullable, c.column_default INTO v_is_nullable, v_column_default
    FROM information_schema.columns c
    WHERE c.table_schema = 'gda' AND c.table_name = 'DIGInvalidRecordsCursor' AND c.column_name = 'NextResultKey';
    IF v_column_default IS DISTINCT FROM '0' THEN
        ALTER TABLE gda."DIGInvalidRecordsCursor" ALTER COLUMN "NextResultKey" SET DEFAULT 0;
    END IF;
    IF v_is_nullable IS DISTINCT FROM 'NO' THEN
        ALTER TABLE gda."DIGInvalidRecordsCursor" ALTER COLUMN "NextResultKey" SET NOT NULL;
    END IF;
END $$;

/*** [END] Part 2 of 3: Database Upgrades Above ***/



/*** [START] Part 3 of 3: Database Version Update Below ***/
-- Refuse to record the new version unless Part 2's changes are all in place: the
-- column, the index, the function's 5.3.0.0 definition, the eight telemetry queue
-- constraints, each validated and as defined in PG_CumulativeSchemaCreation.sql, the
-- 5.3.0.0 signatures of spManageDigPartitions and spRetireDigPartitions, the Level 2
-- maintenance view's 5.3.0.0 definition, and the invalid record cursor column
-- gda.DIGInvalidRecordsCursor."NextResultKey" as bigint NOT NULL with a default of 0.
-- A client that rolls back only the failing statement (psql with ON_ERROR_ROLLBACK) carries on past a failure in
-- Part 2, so without this the version row below could be written over a half-made
-- change. As in Part 1, the check raises an exception, which aborts the transaction,
-- and records for this transaction only that it passed; the version row below is
-- written only if it finds that record, which a client that rolls back only this
-- failing statement also rolls back. It is skipped when Part 1 already refused the run.
-- The guard's row (see Part 1) is cleared only after the version row has been written,
-- below; in every other case the guard makes COMMIT fail, and nothing is committed, the
-- column, the index, the functions, the constraints and the move of records included.
DO $$
DECLARE
    v_incomplete text;
BEGIN
    IF current_setting('gda_upgrade.version_check_passed', true) = 'yes' THEN
        IF NOT EXISTS (SELECT 1 FROM information_schema.columns
                       WHERE table_schema = 'gda' AND table_name = 'Q_ProvisionDevices' AND column_name = 'ProvisioningRequestSentUtc') THEN
            RAISE EXCEPTION 'ERROR: The device provisioning changes of version 5.3.0.0 are incomplete: the column gda.Q_ProvisionDevices.ProvisioningRequestSentUtc is missing; see the error above. The database version has not been changed. Fix the cause and run this script again.';
        END IF;
        IF NOT EXISTS (SELECT 1 FROM pg_indexes
                       WHERE schemaname = 'gda' AND tablename = 'Q_ProvisionDevices' AND indexname = 'IX_Q_ProvisionDevices_RequestSent') THEN
            RAISE EXCEPTION 'ERROR: The device provisioning changes of version 5.3.0.0 are incomplete: the index IX_Q_ProvisionDevices_RequestSent on gda.Q_ProvisionDevices is missing; see the error above. The database version has not been changed. Fix the cause and run this script again.';
        END IF;
        IF NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                       WHERE n.nspname = 'gda' AND p.proname = 'spClaimQProvisionDevicesBatch'
                         AND p.prosrc LIKE '%ProvisioningRequestSentUtc%') THEN
            RAISE EXCEPTION 'ERROR: The device provisioning changes of version 5.3.0.0 are incomplete: the 5.3.0.0 definition of the function gda.spClaimQProvisionDevicesBatch is missing; see the error above. The database version has not been changed. Fix the cause and run this script again.';
        END IF;
        -- The telemetry queue range checks (changes 4 and 5): each of the eight constraints
        -- in place on its table, validated, and with the cumulative script's definition. The
        -- definition is compared with that of the same constraint on a temporary table, as
        -- PostgreSQL renders it, so that the comparison does not depend on how a server
        -- version renders BETWEEN.
        CREATE TEMPORARY TABLE "TMP_UpgradeRangeCheckReference" (
            "DataType" smallint CHECK ("DataType" BETWEEN 0 AND 255),
            "KeyType" smallint CHECK ("KeyType" BETWEEN 0 AND 255),
            "MessageId" smallint CHECK ("MessageId" BETWEEN 0 AND 255),
            "FailureModeIdentifier" smallint CHECK ("FailureModeIdentifier" BETWEEN 0 AND 255),
            "OccurrenceCount" smallint CHECK ("OccurrenceCount" BETWEEN 0 AND 255),
            "SourceAddress" smallint CHECK ("SourceAddress" BETWEEN 0 AND 255)
        ) ON COMMIT DROP;
        SELECT string_agg(format('%s on gda.%s', e.constraint_name, e.table_name), ', ' ORDER BY e.table_name, e.constraint_name)
        INTO v_incomplete
        FROM (VALUES ('Q_BluetoothRecords', 'DataType'),
                     ('Q_DriverChangeRecords', 'KeyType'),
                     ('Q_J1708FaultRecords', 'MessageId'),
                     ('Q_J1708FaultRecords', 'FailureModeIdentifier'),
                     ('Q_J1708FaultRecords', 'OccurrenceCount'),
                     ('Q_J1939FaultRecords', 'FailureModeIdentifier'),
                     ('Q_J1939FaultRecords', 'OccurrenceCount'),
                     ('Q_J1939FaultRecords', 'SourceAddress')) AS t (table_name, column_name)
        CROSS JOIN LATERAL (SELECT t.table_name, t.table_name || '_' || t.column_name || '_check' AS constraint_name) e
        WHERE NOT EXISTS (
            SELECT 1
            FROM pg_constraint con
            JOIN pg_constraint ref ON ref.conrelid = 'pg_temp."TMP_UpgradeRangeCheckReference"'::regclass
                                  AND ref.contype = 'c'
                                  AND ref.conkey = ARRAY[(SELECT a.attnum FROM pg_attribute a
                                                          WHERE a.attrelid = ref.conrelid AND a.attname = t.column_name)]
            WHERE con.conrelid = format('gda.%I', t.table_name)::regclass
              AND con.conname = e.constraint_name
              AND con.contype = 'c'
              AND con.convalidated
              AND pg_get_constraintdef(con.oid) = pg_get_constraintdef(ref.oid));
        IF v_incomplete IS NOT NULL THEN
            RAISE EXCEPTION 'ERROR: The telemetry queue range checks of version 5.3.0.0 are incomplete: these constraints are missing, not validated or not as defined in PG_CumulativeSchemaCreation.sql: %. See the error above, if any; a constraint of that name with another definition, made by hand, must be dropped. The database version has not been changed. Fix the cause and run this script again.', v_incomplete;
        END IF;
        -- The batched partition functions (change 1): each three-argument signature in
        -- place with its 5.3.0.0 result type, and neither two-argument signature left,
        -- which would make a call giving two arguments ambiguous. A missing signature reads
        -- as a NULL result type, which IS DISTINCT FROM catches.
        -- The result type is compared as PostgreSQL renders it, which depends on
        -- quote_all_identifiers: with it on, "text" is rendered quoted and the
        -- comparison would refuse a correct upgrade. It is turned off for the rest of
        -- this transaction only, so the rendering is the default one.
        PERFORM set_config('quote_all_identifiers', 'off', true);
        IF pg_catalog.pg_get_function_result(to_regprocedure('gda."spManageDigPartitions"(timestamp without time zone, text, integer)')) IS DISTINCT FROM 'boolean'
           OR to_regprocedure('gda."spManageDigPartitions"(timestamp without time zone, text)') IS NOT NULL THEN
            RAISE EXCEPTION 'ERROR: The partition maintenance changes of version 5.3.0.0 are incomplete: gda.spManageDigPartitions(timestamp without time zone, text, integer) returning boolean is missing, or the two-argument version is still there; see the error above. The database version has not been changed. Fix the cause and run this script again.';
        END IF;
        IF pg_catalog.pg_get_function_result(to_regprocedure('gda."spRetireDigPartitions"(timestamp without time zone, boolean, integer)')) IS DISTINCT FROM 'TABLE("Object" text, "Action" text, "Detail" text, "MorePartitionsRemain" boolean)'
           OR to_regprocedure('gda."spRetireDigPartitions"(timestamp without time zone, boolean)') IS NOT NULL THEN
            RAISE EXCEPTION 'ERROR: The partition retirement changes of version 5.3.0.0 are incomplete: gda.spRetireDigPartitions(timestamp without time zone, boolean, integer) returning its four columns is missing, or the two-argument version is still there; see the error above. The database version has not been changed. Fix the cause and run this script again.';
        END IF;
        -- The Level 2 maintenance view (change 6): its 5.3.0.0 definition, recognised by
        -- its new last column.
        IF NOT EXISTS (SELECT 1 FROM pg_attribute a
                       WHERE a.attrelid = to_regclass('gda."vwStatsForLevel2DigMaintenance"')
                         AND a.attname = 'IndexBloatRatioMeasured' AND NOT a.attisdropped) THEN
            RAISE EXCEPTION 'ERROR: The Level 2 maintenance change of version 5.3.0.0 is incomplete: gda.vwStatsForLevel2DigMaintenance lacks its 5.3.0.0 column IndexBloatRatioMeasured; see the error above. The database version has not been changed. Fix the cause and run this script again.';
        END IF;
        -- The invalid record cursor column (change 7): bigint, NOT NULL, default 0.
        IF NOT EXISTS (SELECT 1 FROM information_schema.columns c
                       WHERE c.table_schema = 'gda' AND c.table_name = 'DIGInvalidRecordsCursor' AND c.column_name = 'NextResultKey'
                         AND c.data_type = 'bigint' AND c.is_nullable = 'NO' AND c.column_default = '0') THEN
            RAISE EXCEPTION 'ERROR: The invalid record cursor change of version 5.3.0.0 is incomplete: the column gda.DIGInvalidRecordsCursor.NextResultKey is not bigint NOT NULL with a default of 0; see the error above. The database version has not been changed. Fix the cause and run this script again.';
        END IF;
        PERFORM set_config('gda_upgrade.changes_complete', 'yes', true);
    END IF;
END $$;

-- Insert a record into the MiddlewareVersionInfo table to reflect the current
-- database version.
-- Only if Part 1's version check and the check above both passed, so that a client
-- that carried on past a refusal records nothing.
INSERT INTO gda."MiddlewareVersionInfo" ("DatabaseVersion", "RecordCreationTimeUtc")
SELECT "UpgradeDatabaseVersion", (now() AT TIME ZONE 'UTC')
FROM "TMP_UpgradeDatabaseVersionTable"
WHERE current_setting('gda_upgrade.version_check_passed', true) = 'yes'
  AND current_setting('gda_upgrade.changes_complete', true) = 'yes';

-- Clear the guard's row (see Part 1) only now, and only if both checks passed and the
-- latest version row is the one just written: if writing it failed, a client that
-- rolls back only the failing statement carries on, and the guard then makes COMMIT
-- fail, so that the changes are never committed without the version that records them.
DO $$
BEGIN
    IF current_setting('gda_upgrade.version_check_passed', true) = 'yes'
       AND current_setting('gda_upgrade.changes_complete', true) = 'yes'
       AND (SELECT "DatabaseVersion" FROM gda."MiddlewareVersionInfo"
            ORDER BY "RecordCreationTimeUtc" DESC, "id" DESC LIMIT 1) = '5.3.0.0' THEN
        DELETE FROM "TMP_UpgradeGuard";
    END IF;
END $$;
DROP TABLE IF EXISTS "TMP_UpgradeDatabaseVersionTable";
/*** [END] Part 3 of 3: Database Version Update Above ***/

/*** [START] Transaction wrapper ***/
COMMIT;
/*** [END] Transaction wrapper ***/
