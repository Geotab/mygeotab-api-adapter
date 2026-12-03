-- FUNCTION: public.spManagePartitions(timestamp without time zone, text, integer)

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
