-- ================================================================================
-- DATABASE TYPE: PostgreSQL
--
-- NOTES:
--   1: This script removes the Cloud Analytics Publisher's schema, "gcap", with
--      everything in it, from the MyGeotab API Adapter's database, together with the
--      publisher's read access to the adapter's tables. It changes nothing else.
--   2: Before running it, switch publishing off in every copy of the adapter and
--      restart each one, then stop the publisher. The script refuses, changing
--      nothing, while the publisher holds its lease, or while a copy of the adapter
--      that has publishing switched on shows a heartbeat within the last 10 minutes
--      (a copy that stopped cleanly doesn't count).
--   3: Be sure to connect to the "geotabadapterdb" database before executing, as an
--      administrator.
--   4: It doesn't drop the role geotabpublisher_client. Drop it afterwards, as the
--      publisher's README describes.
--   5: The script runs in its own transaction, so a failure leaves nothing changed.
--      Run it with psql -v ON_ERROR_STOP=1, and without -1 (--single-transaction).
-- ================================================================================
BEGIN;

/*** [START] Part 1: Check and Revoke ***/
DO $$
DECLARE
    now_utc timestamp without time zone := clock_timestamp() AT TIME ZONE 'UTC';
    live_machines text;
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_namespace WHERE nspname = 'gcap') THEN
        RAISE EXCEPTION 'This database has no gcap schema, so there is nothing to uninstall. Nothing was changed.';
    END IF;

    -- Hold both tables until the end, so no heartbeat lands between these checks and the drop.
    LOCK TABLE gcap."PublisherLease", gcap."WriterStatus" IN ACCESS EXCLUSIVE MODE;

    IF EXISTS (SELECT 1 FROM gcap."PublisherLease"
               WHERE "HeartbeatUtc" IS NOT NULL AND "HeartbeatUtc" > now_utc - INTERVAL '10 minutes') THEN
        RAISE EXCEPTION 'The Cloud Analytics Publisher holds its lease (renewed within the last 10 minutes). Stop the publisher, then run this script again. Nothing was changed.';
    END IF;

    SELECT string_agg(DISTINCT "MachineName", ', ' ORDER BY "MachineName") INTO live_machines
    FROM gcap."WriterStatus"
    WHERE "StoppedUtc" IS NULL AND "HeartbeatUtc" > now_utc - INTERVAL '10 minutes';

    IF live_machines IS NOT NULL THEN
        RAISE EXCEPTION 'A copy of the adapter with publishing switched on shows a heartbeat within the last 10 minutes (on %). Switch publishing off in every copy and restart it, then run this script again. Nothing was changed.', live_machines;
    END IF;

    -- The publisher's read access to the adapter's tables goes too, so that its role
    -- can be dropped afterwards.
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'geotabpublisher_client') THEN
        REVOKE ALL ON ALL TABLES IN SCHEMA public FROM geotabpublisher_client;
    END IF;
END
$$;
/*** [END] Part 1: Check and Revoke ***/


/*** [START] Part 2: Drop Schema ***/
DROP SCHEMA gcap CASCADE;
/*** [END] Part 2: Drop Schema ***/

COMMIT;
