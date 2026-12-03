-- ================================================================================
-- DATABASE TYPE: PostgreSQL
--
-- NOTES:
--   1: This script creates the Cloud Analytics Publisher's schema, "gcap", inside
--      the MyGeotab API Adapter's database. It applies starting with application
--      version 5.3.0.0, and needs the adapter's database at version 5.3.0.0 or
--      later.
--   2: This script will be updated with future schema changes such that someone
--      starting with a future version of the application can use this script as a
--      starting point without having to apply any earlier incremental updates.
--   3: Be sure to connect to the "geotabadapterdb" database before executing, as an
--      administrator (a superuser, or a member of geotabadapter_client): the script
--      makes geotabadapter_client, which owns the adapter's tables, the owner of
--      every object it creates.
--   4: Create the publisher's role first, as the publisher's README describes. The
--      script creates no role or login and holds no password. It stops, changing
--      nothing, if geotabpublisher_client or geotabadapter_client is missing, or if
--      geotabpublisher_client could write the adapter's tables or end its sessions
--      (a superuser, a member of geotabadapter_client or of pg_signal_backend, or a
--      role with CREATEROLE), or holds what the publisher refuses at start-up: a
--      membership in any other role, CREATE on the database, CREATE on any schema
--      but the system's, REPLICATION, CREATEDB or BYPASSRLS, a right on a table,
--      view or sequence outside gcap but SELECT (and SELECT too outside public),
--      ownership of any object in the database, or default privileges that would
--      give it more than SELECT on tables or sequences created later. PostgreSQL 13
--      and 14 let PUBLIC create objects in schema public, and a database carried
--      over from them may still: revoke that right first (README, section 6.2).
--   5: The script runs in its own transaction, so a failure leaves nothing behind.
--      Run it with psql -v ON_ERROR_STOP=1, and without -1 (--single-transaction).
--
-- DESCRIPTION:
--   This script is intended for use in creating the "gcap" schema starting from
--   version 5.3.0.0 of the Cloud Analytics Publisher and including any cumulative
--   schema changes up to the current application version at time of download.
--
--   Use this script for a FRESH INSTALL. It refuses to run, changing nothing, if the
--   database already has a "gcap" schema. To upgrade an EXISTING "gcap", run the
--   incremental PG_<version>_*.sql scripts instead, in version order. To remove
--   "gcap", run PG_UninstallSchema.sql.
--
-- WHO WRITES WHAT:
--   The adapter records each batch it commits (BatchManifest, PurgeSummary), the
--   status of its writers (WriterStatus, WriterGap) and its maintenance requests
--   (MaintenanceRequest). geotabadapter_client owns the schema and everything in it.
--   The publisher writes its own tables with the row rights Part 6 grants it and
--   nothing more: it can't change any object in gcap, or run the reset function. On
--   the adapter's own tables, the publisher may only read.
-- ================================================================================
BEGIN;

/*** [START] Part 1: Check Prerequisites ***/
DO $$
DECLARE
    refused text;
BEGIN
    IF to_regclass('public."MiddlewareVersionInfo2"') IS NULL THEN
        RAISE EXCEPTION 'This database has no MyGeotab API Adapter schema (public."MiddlewareVersionInfo2" is missing). Connect to the adapter''s database. Nothing was changed.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'geotabadapter_client') THEN
        RAISE EXCEPTION 'The role geotabadapter_client does not exist. Nothing was changed.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'geotabpublisher_client') THEN
        RAISE EXCEPTION 'The role geotabpublisher_client does not exist. Create it first, as the publisher''s README describes. Nothing was changed.';
    END IF;
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'geotabpublisher_client' AND rolsuper) THEN
        RAISE EXCEPTION 'The role geotabpublisher_client is a superuser, so it could write the adapter''s tables. Make it an ordinary role. Nothing was changed.';
    END IF;
    IF pg_catalog.pg_has_role('geotabpublisher_client', 'geotabadapter_client', 'MEMBER') THEN
        RAISE EXCEPTION 'The role geotabpublisher_client is a member of geotabadapter_client, so it could write the adapter''s tables. Revoke that membership. Nothing was changed.';
    END IF;
    IF pg_catalog.pg_has_role('geotabpublisher_client', 'pg_signal_backend', 'MEMBER') THEN
        RAISE EXCEPTION 'The role geotabpublisher_client is a member of pg_signal_backend, so it could end the adapter''s sessions. Revoke that membership. Nothing was changed.';
    END IF;
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'geotabpublisher_client' AND rolcreaterole) THEN
        RAISE EXCEPTION 'The role geotabpublisher_client has CREATEROLE, so on PostgreSQL 15 and earlier it could give itself the adapter''s role. Make it NOCREATEROLE. Nothing was changed.';
    END IF;
    -- What the publisher refuses at start-up and the role already holds: a
    -- membership in any other role, CREATE on the database, and CREATE on any
    -- schema but the system's.
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles r
               WHERE r.rolname <> 'geotabpublisher_client' AND pg_catalog.pg_has_role('geotabpublisher_client', r.oid, 'MEMBER')) THEN
        RAISE EXCEPTION 'The role geotabpublisher_client is a member of %, so it may use those roles'' rights, which the publisher refuses at start-up. Revoke those memberships. Nothing was changed.',
            (SELECT string_agg(pg_catalog.quote_ident(r.rolname), ', ' ORDER BY r.rolname) FROM pg_catalog.pg_roles r
             WHERE r.rolname <> 'geotabpublisher_client' AND pg_catalog.pg_has_role('geotabpublisher_client', r.oid, 'MEMBER'));
    END IF;
    IF pg_catalog.has_database_privilege('geotabpublisher_client', pg_catalog.current_database(), 'CREATE') THEN
        RAISE EXCEPTION 'The role geotabpublisher_client has the CREATE right on this database, so it could create schemas in it, which the publisher refuses at start-up. Revoke it from geotabpublisher_client, or from PUBLIC if granted there (REVOKE CREATE ON DATABASE % FROM ...). Nothing was changed.',
            pg_catalog.quote_ident(pg_catalog.current_database());
    END IF;
    -- A function or operator the publisher created in a schema the adapter's
    -- routines search (public) would run with the adapter's rights when they
    -- call it by name.
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_namespace n
               WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_(temp_|toast)'
                 AND pg_catalog.has_schema_privilege('geotabpublisher_client', n.oid, 'CREATE')) THEN
        RAISE EXCEPTION 'The role geotabpublisher_client may create objects in schema %, so it could create a function or operator there that the adapter''s routines would run with the adapter''s rights; the publisher refuses this at start-up. For schema public, run REVOKE CREATE ON SCHEMA public FROM PUBLIC (and from geotabpublisher_client, or a role it is a member of, if granted there). PostgreSQL 15 and later revoke it in a new database, but a database upgraded or restored from PostgreSQL 13 or 14 may still grant it. geotabadapter_client creates the adapter''s partitions in public, so it must keep that right: first run GRANT CREATE ON SCHEMA public TO geotabadapter_client (harmless if it holds it already), and after the revoke check that SELECT has_schema_privilege(''geotabadapter_client'', ''public'', ''CREATE''); returns true. Nothing was changed.',
            (SELECT string_agg(pg_catalog.quote_ident(n.nspname), ', ' ORDER BY n.nspname) FROM pg_catalog.pg_namespace n
             WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_(temp_|toast)'
               AND pg_catalog.has_schema_privilege('geotabpublisher_client', n.oid, 'CREATE'));
    END IF;
    SELECT pg_catalog.concat_ws(', ', CASE WHEN r.rolreplication THEN 'REPLICATION' END, CASE WHEN r.rolcreatedb THEN 'CREATEDB' END, CASE WHEN r.rolbypassrls THEN 'BYPASSRLS' END)
    INTO refused FROM pg_catalog.pg_roles r WHERE r.rolname = 'geotabpublisher_client';
    IF refused <> '' THEN
        RAISE EXCEPTION 'The role geotabpublisher_client has %, which the publisher refuses at start-up: with REPLICATION it could create a replication slot that holds back the server''s write-ahead log until its disk fills, or copy the whole server''s data; with CREATEDB create databases; with BYPASSRLS escape row-level security. Make it NOREPLICATION NOCREATEDB NOBYPASSRLS. Nothing was changed.', refused;
    END IF;
    -- Rights on a table, view or sequence in any schema but the system's and gcap
    -- (an existing gcap is refused below), directly, through PUBLIC or a role, or
    -- on a column: any but SELECT, and SELECT too outside public. An extension's
    -- own relations apart: they carry the rights its script gives them, such as
    -- pg_stat_statements' SELECT for PUBLIC, wherever it is installed. MAINTAIN
    -- exists from PostgreSQL 17 on.
    SELECT string_agg(h.held, ', ' ORDER BY h.held) INTO refused FROM (
        SELECT DISTINCT p.privilege || ' on ' || CASE WHEN c.relkind = 'S' THEN 'sequence ' ELSE '' END || pg_catalog.quote_ident(n.nspname) || '.' || pg_catalog.quote_ident(c.relname) AS held
        FROM pg_catalog.pg_class c
        INNER JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
        INNER JOIN (VALUES ('SELECT', false), ('INSERT', false), ('UPDATE', false), ('DELETE', false), ('TRUNCATE', false), ('REFERENCES', false), ('TRIGGER', false), ('MAINTAIN', false),
                           ('SELECT', true), ('USAGE', true), ('UPDATE', true)) AS p (privilege, sequence) ON p.sequence = (c.relkind = 'S')
        WHERE n.nspname NOT IN ('pg_catalog', 'information_schema', 'gcap') AND n.nspname !~ '^pg_(temp_|toast)' AND c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S')
          AND (p.privilege <> 'SELECT' OR n.nspname <> 'public')
          AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend e WHERE e.classid = 'pg_catalog.pg_class'::pg_catalog.regclass AND e.objid = c.oid AND e.deptype = 'e')
          AND CASE WHEN c.relkind = 'S' THEN pg_catalog.has_sequence_privilege('geotabpublisher_client', c.oid, p.privilege)
                   WHEN p.privilege = 'MAINTAIN' THEN CASE WHEN pg_catalog.current_setting('server_version_num')::integer >= 170000 THEN pg_catalog.has_table_privilege('geotabpublisher_client', c.oid, p.privilege) ELSE false END
                   WHEN p.privilege IN ('SELECT', 'INSERT', 'UPDATE', 'REFERENCES') THEN pg_catalog.has_any_column_privilege('geotabpublisher_client', c.oid, p.privilege)
                   ELSE pg_catalog.has_table_privilege('geotabpublisher_client', c.oid, p.privilege) END
    ) AS h;
    IF refused IS NOT NULL THEN
        RAISE EXCEPTION 'The role geotabpublisher_client has rights the publisher refuses at start-up: %. It may only read the adapter''s tables in public, and gets its rights in gcap from this script. Revoke them, from PUBLIC or a role it is a member of where granted there. Nothing was changed.', refused;
    END IF;
    -- Anything in this database the role, or a role it is a member of, owns: an
    -- object it created while it could, such as a function or operator in public,
    -- stays after that right is revoked, and the adapter's routines could find it.
    SELECT string_agg(pg_catalog.pg_describe_object(d.classid, d.objid, d.objsubid), ', ' ORDER BY pg_catalog.pg_describe_object(d.classid, d.objid, d.objsubid)) INTO refused
    FROM pg_catalog.pg_shdepend d
    WHERE d.dbid = (SELECT db.oid FROM pg_catalog.pg_database db WHERE db.datname = pg_catalog.current_database()) AND d.deptype = 'o'
      AND pg_catalog.pg_has_role('geotabpublisher_client', d.refobjid, 'MEMBER');
    IF refused IS NOT NULL THEN
        RAISE EXCEPTION 'The role geotabpublisher_client, or a role it is a member of, owns objects in this database, which the publisher refuses at start-up: %. Drop them, or give them another owner (ALTER ... OWNER TO). Nothing was changed.', refused;
    END IF;
    -- Default privileges that would give the role, PUBLIC or a role it is a member
    -- of a right on objects created later, such as the adapter's next partitions:
    -- any but SELECT on tables and sequences, PUBLIC's EXECUTE on functions and
    -- USAGE on types (PostgreSQL's own defaults) apart.
    SELECT string_agg(h.held, ', ' ORDER BY h.held) INTO refused FROM (
        SELECT x.privilege_type || ' right on ' || CASE a.defaclobjtype WHEN 'r' THEN 'tables' WHEN 'S' THEN 'sequences' WHEN 'f' THEN 'functions' WHEN 'T' THEN 'types' WHEN 'n' THEN 'schemas' ELSE 'objects' END
               || ' that ' || pg_catalog.quote_ident(pg_catalog.pg_get_userbyid(a.defaclrole)) || ' creates' || CASE WHEN a.defaclnamespace = 0 THEN '' ELSE ' in schema ' || pg_catalog.quote_ident(n.nspname) END
               || ' (granted to ' || CASE WHEN x.grantee = 0 THEN 'PUBLIC' ELSE pg_catalog.quote_ident(pg_catalog.pg_get_userbyid(x.grantee)) END || ')' AS held
        FROM pg_catalog.pg_default_acl a
        LEFT JOIN pg_catalog.pg_namespace n ON n.oid = a.defaclnamespace
        CROSS JOIN LATERAL pg_catalog.aclexplode(a.defaclacl) x
        WHERE (x.grantee = 0 OR pg_catalog.pg_has_role('geotabpublisher_client', x.grantee, 'MEMBER'))
          AND NOT (a.defaclobjtype IN ('r', 'S') AND x.privilege_type = 'SELECT')
          AND NOT (x.grantee = 0 AND ((a.defaclobjtype = 'f' AND x.privilege_type = 'EXECUTE') OR (a.defaclobjtype = 'T' AND x.privilege_type = 'USAGE')))
    ) AS h;
    IF refused IS NOT NULL THEN
        RAISE EXCEPTION 'Default privileges would give the role geotabpublisher_client the %, which the publisher refuses at start-up. Revoke them (ALTER DEFAULT PRIVILEGES FOR ROLE ... REVOKE ...). Nothing was changed.', refused;
    END IF;
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_namespace WHERE nspname = 'gcap') THEN
        RAISE EXCEPTION 'The schema gcap already exists. This script is for a fresh install; to upgrade gcap, run the PG_<version>_*.sql scripts in version order. Nothing was changed.';
    END IF;
END
$$;
/*** [END] Part 1: Check Prerequisites ***/


/*** [START] Part 2: Create Schema ***/
CREATE SCHEMA gcap AUTHORIZATION geotabadapter_client;
/*** [END] Part 2: Create Schema ***/


/*** [START] Part 3: Create Tables ***/
-- Identity columns state CACHE 1, the default: a larger cache would hand each
-- session its own block of values, so a stream's later batch, written on another
-- connection, could take a lower id than its earlier one. The publisher reads each
-- stream in id order.

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: MiddlewareVersionInfo
-- gcap's version history. The newest row (the latest RecordCreationTimeUtc, then
-- the highest id) is the version.
CREATE TABLE gcap."MiddlewareVersionInfo" (
    "id" bigint GENERATED BY DEFAULT AS IDENTITY (CACHE 1) NOT NULL,
    "DatabaseVersion" varchar(50) NOT NULL,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL,
    CONSTRAINT "PK_MiddlewareVersionInfo" PRIMARY KEY ("id")
);

ALTER TABLE gcap."MiddlewareVersionInfo" OWNER TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: PublisherInstance
-- One row (id = 1): this database's identity as a source, and the state the
-- adapter's clear script resets.
CREATE TABLE gcap."PublisherInstance" (
    "id" integer NOT NULL,
    "InstanceId" uuid NOT NULL,
    "CreatedUtc" timestamp without time zone NOT NULL DEFAULT (clock_timestamp() AT TIME ZONE 'UTC'),
    "DestinationId" uuid NULL,
    "SourceName" varchar(58) NULL,
    "ClearFingerprintUtc" timestamp without time zone NULL,
    "PendingGeneration" bigint NULL,
    "PendingGenerationToken" char(12) NULL,
    "PendingGenerationReason" varchar(30) NULL,
    "ResetPending" boolean NOT NULL DEFAULT false,
    "LastResetUtc" timestamp without time zone NULL,
    "LastReexportRequestId" varchar(100) NULL,
    "LastAppliedLogNumber" bigint NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL,
    CONSTRAINT "PK_PublisherInstance" PRIMARY KEY ("id"),
    CONSTRAINT "CK_PublisherInstance_id" CHECK ("id" = 1)
);

ALTER TABLE gcap."PublisherInstance" OWNER TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: BatchManifest
-- One row per batch the adapter commits, per stream; a queue the publisher
-- consumes in id order and purges.
CREATE TABLE gcap."BatchManifest" (
    "id" bigint GENERATED BY DEFAULT AS IDENTITY (CACHE 1) NOT NULL,
    "TableName" varchar(100) NOT NULL,
    "ServiceId" varchar(50) NOT NULL,
    "EntryKind" smallint NOT NULL,
    "FeedVersion" bigint NULL,
    "RecordCount" integer NOT NULL,
    "StampMin" timestamp without time zone NOT NULL,
    "StampMax" timestamp without time zone NOT NULL,
    "BracketMin" timestamp without time zone NULL,
    "BracketMax" timestamp without time zone NULL,
    "KeyMin" timestamp without time zone NULL,
    "KeyMax" timestamp without time zone NULL,
    "LocatorKind" smallint NOT NULL,
    "Locator" bytea NULL,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL DEFAULT (clock_timestamp() AT TIME ZONE 'UTC'),
    CONSTRAINT "PK_BatchManifest" PRIMARY KEY ("id")
);

CREATE INDEX "IX_BatchManifest_TableName_ServiceId_id" ON gcap."BatchManifest" USING btree ("TableName", "ServiceId", "id");

ALTER TABLE gcap."BatchManifest" OWNER TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: PurgeSummary
-- What the adapter's safety net purged from the manifest before the publisher read
-- it, so the publisher can repair those batches.
CREATE TABLE gcap."PurgeSummary" (
    "id" bigint GENERATED BY DEFAULT AS IDENTITY (CACHE 1) NOT NULL,
    "TableName" varchar(100) NOT NULL,
    "ServiceId" varchar(50) NOT NULL,
    "FirstManifestId" bigint NOT NULL,
    "LastManifestId" bigint NOT NULL,
    "BatchCount" integer NOT NULL,
    "RecordCountTotal" bigint NOT NULL,
    "StampMin" timestamp without time zone NOT NULL,
    "StampMax" timestamp without time zone NOT NULL,
    "KeyMin" timestamp without time zone NULL,
    "KeyMax" timestamp without time zone NULL,
    "KeyRanges" text NULL,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL DEFAULT (clock_timestamp() AT TIME ZONE 'UTC'),
    CONSTRAINT "PK_PurgeSummary" PRIMARY KEY ("id")
);

ALTER TABLE gcap."PurgeSummary" OWNER TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: WriterStatus
-- One row per writer service per copy of the adapter that has publishing switched
-- on, with its heartbeat and its last announced tracking stamp.
CREATE TABLE gcap."WriterStatus" (
    "ServiceId" varchar(50) NOT NULL,
    "MachineName" varchar(100) NOT NULL,
    "AdapterVersion" varchar(50) NOT NULL,
    "Enabled" boolean NOT NULL,
    "StartedUtc" timestamp without time zone NOT NULL,
    "HeartbeatUtc" timestamp without time zone NOT NULL,
    "StoppedUtc" timestamp without time zone NULL,
    "LastTrackingUtc" timestamp without time zone NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL,
    CONSTRAINT "PK_WriterStatus" PRIMARY KEY ("ServiceId", "MachineName")
);

ALTER TABLE gcap."WriterStatus" OWNER TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: MaintenanceRequest
-- One row (id = 1): the adapter's request that the publisher pause while database
-- maintenance runs. State: 0 idle or released, 1 requested.
CREATE TABLE gcap."MaintenanceRequest" (
    "id" integer NOT NULL,
    "RequestId" uuid NULL,
    "Operation" varchar(20) NULL,
    "State" smallint NOT NULL,
    "MachineName" varchar(100) NULL,
    "RequestedUtc" timestamp without time zone NULL,
    "RefreshedUtc" timestamp without time zone NULL,
    CONSTRAINT "PK_MaintenanceRequest" PRIMARY KEY ("id"),
    CONSTRAINT "CK_MaintenanceRequest_id" CHECK ("id" = 1)
);

ALTER TABLE gcap."MaintenanceRequest" OWNER TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: PublisherLease
-- One row (id = 1): the running publisher's lease and heartbeat, and its
-- acknowledgement of the adapter's maintenance request.
CREATE TABLE gcap."PublisherLease" (
    "id" integer NOT NULL,
    "LeaseId" uuid NULL,
    "MachineName" varchar(100) NULL,
    "ProcessId" integer NULL,
    "PublisherVersion" varchar(50) NULL,
    "StartedUtc" timestamp without time zone NULL,
    "HeartbeatUtc" timestamp without time zone NULL,
    "AckRequestId" uuid NULL,
    "AckRefreshedUtc" timestamp without time zone NULL,
    "AckUtc" timestamp without time zone NULL,
    "AckOverdueUtc" timestamp without time zone NULL,
    CONSTRAINT "PK_PublisherLease" PRIMARY KEY ("id"),
    CONSTRAINT "CK_PublisherLease_id" CHECK ("id" = 1)
);

ALTER TABLE gcap."PublisherLease" OWNER TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: StreamProgress
-- Each stream's cursor: the highest manifest id the publisher has consumed.
CREATE TABLE gcap."StreamProgress" (
    "TableName" varchar(100) NOT NULL,
    "ServiceId" varchar(50) NOT NULL,
    "LastConsumedId" bigint NOT NULL DEFAULT 0,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL,
    CONSTRAINT "PK_StreamProgress" PRIMARY KEY ("TableName", "ServiceId")
);

ALTER TABLE gcap."StreamProgress" OWNER TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: PublishedTable
-- Which tables the publisher publishes, and since when.
CREATE TABLE gcap."PublishedTable" (
    "TableName" varchar(100) NOT NULL,
    "Enabled" boolean NOT NULL,
    "EnabledChangedUtc" timestamp without time zone NOT NULL,
    "SkippedKeyMin" timestamp without time zone NULL,
    "LastSnapshotStartedUtc" timestamp without time zone NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL,
    CONSTRAINT "PK_PublishedTable" PRIMARY KEY ("TableName")
);

ALTER TABLE gcap."PublishedTable" OWNER TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: ExportRun
-- Exports, snapshots and repairs. Kind: 1 export, 2 snapshot, 3 repair. State:
-- 0 registered, 1 running, 2 done, 3 abandoned. An export holds retirement from
-- NextPeriodStart, so it may never be null for one. GapDetail is a repair's: the
-- loss it recovers, as JSON, for the gap event its first read logs.
CREATE TABLE gcap."ExportRun" (
    "TableName" varchar(100) NOT NULL,
    "RunNumber" integer NOT NULL,
    "Kind" smallint NOT NULL,
    "Reason" varchar(30) NOT NULL,
    "RequestId" varchar(100) NULL,
    "Generation" bigint NOT NULL,
    "PositionTag" bigint NOT NULL,
    "CutoffFrom" timestamp without time zone NULL,
    "KeyMin" timestamp without time zone NULL,
    "KeyMax" timestamp without time zone NULL,
    "StampMin" timestamp without time zone NULL,
    "StampMax" timestamp without time zone NULL,
    "NextPeriodStart" timestamp without time zone NULL,
    "ResumeAfter" text NULL,
    "NextChunkNumber" integer NOT NULL,
    "RecordsWritten" bigint NOT NULL,
    "State" smallint NOT NULL,
    "RegisteredUtc" timestamp without time zone NOT NULL,
    "CompletedUtc" timestamp without time zone NULL,
    "GapDetail" text NULL,
    CONSTRAINT "PK_ExportRun" PRIMARY KEY ("TableName", "RunNumber"),
    CONSTRAINT "CK_ExportRun_NextPeriodStart" CHECK ("Kind" <> 1 OR "NextPeriodStart" IS NOT NULL)
);

ALTER TABLE gcap."ExportRun" OWNER TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: PendingCycle
-- At most one row: a publishing cycle whose files are being written.
CREATE TABLE gcap."PendingCycle" (
    "CycleNumber" bigint NOT NULL,
    "CycleId" uuid NOT NULL,
    "LogNumber" bigint NOT NULL,
    "Generation" bigint NOT NULL,
    "GenerationToken" char(12) NOT NULL,
    "ExpectedMarkerVersion" varchar(200) NOT NULL,
    "Effects" text NOT NULL,
    "LogEvents" text NOT NULL,
    "CreatedUtc" timestamp without time zone NOT NULL DEFAULT (clock_timestamp() AT TIME ZONE 'UTC'),
    CONSTRAINT "PK_PendingCycle" PRIMARY KEY ("CycleNumber")
);

ALTER TABLE gcap."PendingCycle" OWNER TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: PendingFile
-- The files of the pending cycle. FileRole: 1 data, 2 log. OutputKind: 1 stream,
-- 2 export, 3 snapshot, 4 repair (null for a log file). State: 1 recorded,
-- 2 written.
CREATE TABLE gcap."PendingFile" (
    "id" bigint GENERATED BY DEFAULT AS IDENTITY (CACHE 1) NOT NULL,
    "CycleNumber" bigint NOT NULL,
    "FileRole" smallint NOT NULL,
    "FilePath" varchar(400) NOT NULL,
    "TableName" varchar(100) NULL,
    "OutputKind" smallint NULL,
    "StreamServiceId" varchar(50) NULL,
    "PositionFirst" bigint NULL,
    "PositionLast" bigint NULL,
    "RunNumber" integer NULL,
    "ChunkNumber" integer NULL,
    "PartNumber" integer NULL,
    "KeyFrom" timestamp without time zone NULL,
    "KeyTo" timestamp without time zone NULL,
    "ReadBounds" text NULL,
    "RecordCount" bigint NOT NULL,
    "ByteSize" bigint NOT NULL,
    "Sha256" char(64) NOT NULL,
    "Md5" char(32) NOT NULL,
    "State" smallint NOT NULL,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL DEFAULT (clock_timestamp() AT TIME ZONE 'UTC'),
    CONSTRAINT "PK_PendingFile" PRIMARY KEY ("id")
);

ALTER TABLE gcap."PendingFile" OWNER TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Table: WriterGap
-- A tracking row whose stamp moved while no copy of the adapter with publishing
-- switched on announced it: batches the manifest may not hold, for the publisher
-- to repair.
CREATE TABLE gcap."WriterGap" (
    "id" bigint GENERATED BY DEFAULT AS IDENTITY (CACHE 1) NOT NULL,
    "ServiceId" varchar(50) NOT NULL,
    "TableName" varchar(100) NOT NULL,
    "MachineName" varchar(100) NOT NULL,
    "AnnouncedUtc" timestamp without time zone NULL,
    "UnannouncedUtc" timestamp without time zone NOT NULL,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL DEFAULT (clock_timestamp() AT TIME ZONE 'UTC'),
    CONSTRAINT "PK_WriterGap" PRIMARY KEY ("id")
);

ALTER TABLE gcap."WriterGap" OWNER TO geotabadapter_client;
/*** [END] Part 3: Create Tables ***/


/*** [START] Part 4: Create Views ***/
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create View: RetirementHold
-- The adapter's partition retirement utilities read this view, so its name and
-- columns change only together with them. One row per table and reason; a
-- utility keeps every partition of a table from that table's lowest HoldFrom on.
-- A missing bound holds from the earliest possible time, so the view fails closed.
CREATE VIEW gcap."RetirementHold" AS
SELECT m."TableName", MIN(m."KeyMin") AS "HoldFrom", 'unpublished batches'::varchar(100) AS "Reason"
FROM gcap."BatchManifest" m
LEFT JOIN gcap."StreamProgress" p ON p."TableName" = m."TableName" AND p."ServiceId" = m."ServiceId"
WHERE m."KeyMin" IS NOT NULL AND m."id" > COALESCE(p."LastConsumedId", 0)
GROUP BY m."TableName"
UNION ALL
SELECT "TableName", MIN("KeyMin"), 'purged batches awaiting repair'::varchar(100)
FROM gcap."PurgeSummary"
WHERE "KeyMin" IS NOT NULL
GROUP BY "TableName"
UNION ALL
SELECT "TableName", TIMESTAMP '0001-01-01 00:00:00', 'writer gap awaiting repair'::varchar(100)
FROM gcap."WriterGap"
GROUP BY "TableName"
UNION ALL
SELECT "TableName", MIN(COALESCE("NextPeriodStart", "KeyMin", TIMESTAMP '0001-01-01 00:00:00')),
       (CASE WHEN "Kind" = 1 THEN 'export in progress' ELSE 'repair in progress' END)::varchar(100)
FROM gcap."ExportRun"
WHERE "State" IN (0, 1) AND "Kind" IN (1, 3)
GROUP BY "TableName", "Kind";

ALTER VIEW gcap."RetirementHold" OWNER TO geotabadapter_client;
/*** [END] Part 4: Create Views ***/


/*** [START] Part 5: Create Functions ***/
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create Function: fnResetForAdapterClear
-- The adapter's clear script calls this function, so its name and behaviour change
-- only together with that script. It refuses while the publisher holds its lease
-- (a heartbeat within 10 minutes); otherwise it empties the publisher's progress
-- and the adapter's records in gcap, and marks the reset for the publisher, which
-- starts a new generation at its next start. It keeps the pending cycle, the table
-- switches, the source's identity and the version rows.
CREATE FUNCTION gcap."fnResetForAdapterClear"()
RETURNS void
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = gcap, pg_temp
AS $$
DECLARE
    lease_heartbeat_utc timestamp without time zone;
    now_utc timestamp without time zone := clock_timestamp() AT TIME ZONE 'UTC';
BEGIN
    -- Lock the lease first, so a publisher can't take it between this check and the deletes.
    SELECT "HeartbeatUtc" INTO lease_heartbeat_utc
    FROM gcap."PublisherLease"
    WHERE "id" = 1
    FOR UPDATE;

    IF lease_heartbeat_utc IS NOT NULL AND lease_heartbeat_utc > now_utc - INTERVAL '10 minutes' THEN
        RAISE EXCEPTION 'The Cloud Analytics Publisher holds its lease (renewed within the last 10 minutes). Stop the publisher before clearing the adapter database.';
    END IF;

    DELETE FROM gcap."BatchManifest";
    DELETE FROM gcap."PurgeSummary";
    DELETE FROM gcap."StreamProgress";
    DELETE FROM gcap."ExportRun";
    DELETE FROM gcap."WriterStatus";
    DELETE FROM gcap."WriterGap";

    UPDATE gcap."MaintenanceRequest"
    SET "RequestId" = NULL,
        "Operation" = NULL,
        "State" = 0,
        "MachineName" = NULL,
        "RequestedUtc" = NULL,
        "RefreshedUtc" = NULL
    WHERE "id" = 1;

    -- The clear empties MyGeotabVersionInfo2 legitimately, so its fingerprint goes too.
    UPDATE gcap."PublisherInstance"
    SET "ClearFingerprintUtc" = NULL,
        "ResetPending" = true,
        "LastResetUtc" = now_utc,
        "RecordLastChangedUtc" = now_utc
    WHERE "id" = 1;
END;
$$;

ALTER FUNCTION gcap."fnResetForAdapterClear"() OWNER TO geotabadapter_client;
/*** [END] Part 5: Create Functions ***/


/*** [START] Part 6: Grant Permissions ***/
-- Start from nothing, whatever default privileges this database has, then grant
-- exactly what the publisher needs. geotabadapter_client owns gcap and everything
-- in it, so it holds every right there without a grant. The reset function runs
-- with its owner's rights, so only its owner (and superusers) may execute it.
REVOKE ALL ON ALL TABLES IN SCHEMA gcap FROM PUBLIC, geotabpublisher_client;
REVOKE ALL ON ALL SEQUENCES IN SCHEMA gcap FROM PUBLIC, geotabpublisher_client;
REVOKE ALL ON FUNCTION gcap."fnResetForAdapterClear"() FROM PUBLIC, geotabpublisher_client;

-- The publisher reads the adapter's tables, and only reads them: the 29 tables it
-- publishes (their partitioned parents, which cover partitions created later), and
-- four it consults. It reaches schema public through PUBLIC's USAGE.
GRANT SELECT ON TABLE
    public."LogRecords2", public."StatusData2", public."FaultData2", public."BinaryData2", public."AuditLogs2",
    public."FaultDataLocations2", public."StatusDataLocations2",
    public."ChargeEvents2", public."DriverChanges2", public."DutyStatusLogs2", public."DVIRLogs2",
    public."DVIRDefects2", public."DVIRDefectRemarks2", public."ExceptionEvents2", public."FuelAndEnergyUsed2",
    public."ShipmentLogs2", public."Trips2",
    public."Devices2", public."Diagnostics2", public."Groups2", public."Rules2", public."Users2", public."Zones2",
    public."ZoneTypes2",
    public."DeviceStatusInfo2", public."DutyStatusAvailabilities2", public."DiagnosticIds2",
    public."DefectSeverities2", public."RepairStatuses2",
    public."MiddlewareVersionInfo2", public."OServiceTracking2", public."MyGeotabVersionInfo2",
    public."DBPartitionInfo2"
TO geotabpublisher_client;

-- The publisher's row rights on its own tables in gcap, from its statements, and
-- nothing more. Its identity inserts need no right on the sequences; reading the
-- manifest's last id (pg_sequence_last_value) needs SELECT on that sequence.
GRANT USAGE ON SCHEMA gcap TO geotabpublisher_client;
GRANT SELECT ON TABLE gcap."MiddlewareVersionInfo", gcap."MaintenanceRequest" TO geotabpublisher_client;
GRANT SELECT, UPDATE ON TABLE gcap."PublisherInstance", gcap."PublisherLease" TO geotabpublisher_client;
GRANT SELECT, DELETE ON TABLE gcap."BatchManifest", gcap."PurgeSummary", gcap."WriterStatus", gcap."WriterGap" TO geotabpublisher_client;
GRANT SELECT, INSERT, UPDATE ON TABLE gcap."StreamProgress", gcap."PublishedTable", gcap."ExportRun" TO geotabpublisher_client;
GRANT SELECT, INSERT, DELETE ON TABLE gcap."PendingCycle" TO geotabpublisher_client;
GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE gcap."PendingFile" TO geotabpublisher_client;
DO $$
BEGIN
    EXECUTE format('GRANT SELECT ON SEQUENCE %s TO geotabpublisher_client', pg_catalog.pg_get_serial_sequence('gcap."BatchManifest"', 'id'));
END
$$;
/*** [END] Part 6: Grant Permissions ***/


/*** [START] Part 7: Seed the One-Row Tables ***/
INSERT INTO gcap."PublisherInstance" ("id", "InstanceId", "CreatedUtc", "ResetPending", "RecordLastChangedUtc")
VALUES (1, gen_random_uuid(), (clock_timestamp() AT TIME ZONE 'UTC'), false, (clock_timestamp() AT TIME ZONE 'UTC'));

INSERT INTO gcap."MaintenanceRequest" ("id", "State")
VALUES (1, 0);

INSERT INTO gcap."PublisherLease" ("id")
VALUES (1);
/*** [END] Part 7: Seed the One-Row Tables ***/


/*** [START] Part 8: Database Version Update ***/
-- Insert a record into the MiddlewareVersionInfo table to reflect the current
-- database version.
INSERT INTO gcap."MiddlewareVersionInfo" ("DatabaseVersion", "RecordCreationTimeUtc")
VALUES ('5.3.0.0', (clock_timestamp() AT TIME ZONE 'UTC'));
/*** [END] Part 8: Database Version Update ***/


/*** [START] Part 9: Check Ownership and the Publisher's Rights ***/
-- Before anything is committed: geotabadapter_client owns gcap, and the publisher
-- can't change any object in it or run code as another role. A failure here rolls
-- everything back.
DO $$
BEGIN
    IF (SELECT pg_catalog.pg_get_userbyid(n.nspowner) FROM pg_catalog.pg_namespace n WHERE n.nspname = 'gcap') <> 'geotabadapter_client' THEN
        RAISE EXCEPTION 'The schema gcap is not owned by geotabadapter_client. Nothing was changed.';
    END IF;
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_class c
               WHERE c.relnamespace = 'gcap'::regnamespace AND pg_catalog.pg_has_role('geotabpublisher_client', c.relowner, 'MEMBER'))
       OR EXISTS (SELECT 1 FROM pg_catalog.pg_proc p
                  WHERE p.pronamespace = 'gcap'::regnamespace AND pg_catalog.pg_has_role('geotabpublisher_client', p.proowner, 'MEMBER')) THEN
        RAISE EXCEPTION 'An object in gcap is owned by geotabpublisher_client or a role it is a member of. Nothing was changed.';
    END IF;
    IF pg_catalog.has_schema_privilege('geotabpublisher_client', 'gcap', 'CREATE') THEN
        RAISE EXCEPTION 'The role geotabpublisher_client may create objects in gcap. Nothing was changed.';
    END IF;
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_namespace n
               WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_(temp_|toast)'
                 AND pg_catalog.has_schema_privilege('geotabpublisher_client', n.oid, 'CREATE')) THEN
        RAISE EXCEPTION 'The role geotabpublisher_client may create objects in schema %, so it could create a function or operator there that the adapter''s routines would run with the adapter''s rights. Nothing was changed.',
            (SELECT string_agg(pg_catalog.quote_ident(n.nspname), ', ' ORDER BY n.nspname) FROM pg_catalog.pg_namespace n
             WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_(temp_|toast)'
               AND pg_catalog.has_schema_privilege('geotabpublisher_client', n.oid, 'CREATE'));
    END IF;
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_class c
               CROSS JOIN (VALUES ('TRIGGER'), ('TRUNCATE'), ('REFERENCES')) AS r (privilege)
               WHERE c.relnamespace = 'gcap'::regnamespace AND c.relkind IN ('r', 'p')
                 AND pg_catalog.has_table_privilege('geotabpublisher_client', c.oid, r.privilege)) THEN
        RAISE EXCEPTION 'The role geotabpublisher_client has the TRIGGER, TRUNCATE or REFERENCES right on a gcap table. Nothing was changed.';
    END IF;
    IF pg_catalog.has_function_privilege('geotabpublisher_client', 'gcap."fnResetForAdapterClear"()', 'EXECUTE') THEN
        RAISE EXCEPTION 'The role geotabpublisher_client may execute gcap."fnResetForAdapterClear"(), which runs as gcap''s owner. Nothing was changed.';
    END IF;
END
$$;
/*** [END] Part 9: Check Ownership and the Publisher's Rights ***/

COMMIT;
