# Loading the Files into Snowflake

This guide sets up Snowflake to ingest the [Cloud Analytics Publisher](../README.md)'s files: Snowpipe into Bronze tables, then a dynamic table or a MERGE into Silver tables that hold each row's current version. Read [Consuming the files](consuming-the-files.md) first: it describes the layout, the dedupe rule and the deletion markers this guide relies on. The [Databricks guide](databricks.md) covers the other consumer.

> [!IMPORTANT]
> **Not yet tested on Snowflake: nothing in this guide has run there.** The publisher's files were tested with DuckDB as an independent reader; no Snowflake account loaded them, and the generated `CREATE TABLE` script hasn't run. The SQL below is written from Snowflake's documentation. Please report what works and what doesn't ([Reporting an Issue](../README.md#9-reporting-an-issue)).

## Contents

1. [Before You Start](#before-you-start)
2. [Step 1: Schemas and Bronze Tables](#step-1-schemas-and-bronze-tables)
3. [Step 2: The File Format](#step-2-the-file-format)
4. [Step 3: The Storage Integration and Stage](#step-3-the-storage-integration-and-stage)
5. [Step 4: One Pipe per Folder](#step-4-one-pipe-per-folder)
6. [Step 5: Load the Files Already Published](#step-5-load-the-files-already-published)
7. [Step 6: Silver Tables](#step-6-silver-tables)
8. [Step 7: Views for Deletions and Locations](#step-7-views-for-deletions-and-locations)
9. [Reconciliation](#reconciliation)
10. [Recovery](#recovery)
11. [Schema Changes Across Releases](#schema-changes-across-releases)
12. [Several Adapter Databases](#several-adapter-databases)
13. [Limits](#limits)

## Before You Start

- **The publisher writing to S3 or ADLS Gen2.** Snowpipe's automatic loading uses the store's events. The publisher's local destination isn't something Snowflake reads; copy its files to cloud storage with a tool told never to overwrite (see the README's [Local Folder](../README.md#53-local-folder)).
- **A Snowflake account** in a region whose events your storage can reach (see [Limits](#limits)), and a role that can create integrations, stages, pipes and tables.
- **The root's URL,** which this guide writes as `<root>`:
  - S3: `s3://<Bucket>/<Prefix>/`
  - ADLS Gen2: `azure://<AccountName>.blob.core.windows.net/<FileSystem>/<Directory>/`
- A database and two schemas, written here as `mygeotab.bronze` and `mygeotab.silver`. Use your own names.

## Step 1: Schemas and Bronze Tables

```sql
-- Not yet tested on Snowflake.
CREATE DATABASE IF NOT EXISTS mygeotab;
CREATE SCHEMA IF NOT EXISTS mygeotab.bronze;
CREATE SCHEMA IF NOT EXISTS mygeotab.silver;
USE SCHEMA mygeotab.bronze;
```

Then run [`snowflake-create-tables.sql`](snowflake-create-tables.sql) in `mygeotab.bronze`. It creates one table per published table, plus `publication_log`, with every column the files carry. It's generated from the same declarations that write the files, and a unit test keeps the two equal.

- **Every timestamp column is `TIMESTAMP_LTZ`.** The files hold UTC instants. A plain `TIMESTAMP` column is `TIMESTAMP_NTZ` by default, and a value loaded into one may be converted through the session's time zone, which would shift times silently. `TIMESTAMP_LTZ` holds the instant; Snowflake shows it in the session's time zone, so set `TIMEZONE = 'UTC'` on sessions that should show UTC.
- **Don't create the tables with `INFER_SCHEMA`** instead: it would choose its own timestamp types.
- **Every column is nullable,** so a file without a column a later release adds still loads.
- Names are unquoted, so Snowflake stores them in upper case. Trips2's `Start` is a Snowflake keyword, so the script quotes it as `"START"`; write it that way in your SQL.

## Step 2: The File Format

```sql
-- Not yet tested on Snowflake.
CREATE FILE FORMAT IF NOT EXISTS mygeotab.bronze.publisher_parquet
  TYPE = PARQUET
  USE_LOGICAL_TYPE = TRUE
  BINARY_AS_TEXT = FALSE;
```

- `USE_LOGICAL_TYPE = TRUE` reads the files' timestamp and integer annotations, so a timestamp loads as a timestamp.
- `BINARY_AS_TEXT = FALSE` loads `BinaryData2`'s bytes and other binary columns as `BINARY`, not as text.

The pipes add `MATCH_BY_COLUMN_NAME = CASE_INSENSITIVE` (a copy option, not a file format option), so columns load by name whatever their order or case.

## Step 3: The Storage Integration and Stage

### Amazon S3

```sql
-- Not yet tested on Snowflake.
CREATE STORAGE INTEGRATION IF NOT EXISTS mygeotab_publisher_s3
  TYPE = EXTERNAL_STAGE
  STORAGE_PROVIDER = 'S3'
  ENABLED = TRUE
  STORAGE_AWS_ROLE_ARN = 'arn:aws:iam::<AWS account>:role/<role for Snowflake>'
  STORAGE_ALLOWED_LOCATIONS = ('s3://<Bucket>/<Prefix>/');

DESC INTEGRATION mygeotab_publisher_s3;
```

`DESC INTEGRATION` gives the IAM user and external id to put in the role's trust policy. Snowflake's documentation requires `s3:GetBucketLocation`, `s3:GetObject`, `s3:GetObjectVersion` and `s3:ListBucket` for loading. The object rights go on the root's objects; the bucket rights go on the bucket, with the listing limited to the root's prefix. This is Snowflake's read-only sample, with the publisher's root filled in:

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Effect": "Allow",
      "Action": [ "s3:GetObject", "s3:GetObjectVersion" ],
      "Resource": "arn:aws:s3:::<Bucket>/<Prefix>/*"
    },
    {
      "Effect": "Allow",
      "Action": [ "s3:ListBucket", "s3:GetBucketLocation" ],
      "Resource": "arn:aws:s3:::<Bucket>",
      "Condition": { "StringLike": { "s3:prefix": [ "<Prefix>/*" ] } }
    }
  ]
}
```

The role needs no write right: Snowflake only reads. Not yet tested on Snowflake: this policy hasn't run against a live bucket.

### Azure (ADLS Gen2)

```sql
-- Not yet tested on Snowflake.
CREATE STORAGE INTEGRATION IF NOT EXISTS mygeotab_publisher_azure
  TYPE = EXTERNAL_STAGE
  STORAGE_PROVIDER = 'AZURE'
  ENABLED = TRUE
  AZURE_TENANT_ID = '<tenant id>'
  STORAGE_ALLOWED_LOCATIONS = ('azure://<AccountName>.blob.core.windows.net/<FileSystem>/<Directory>/');

DESC INTEGRATION mygeotab_publisher_azure;
```

Open the consent URL `DESC INTEGRATION` gives, then grant Snowflake's application the **Storage Blob Data Reader** role on the file system. To grant it through ACLs instead, see the README's [Consumers' access](../README.md#52-azure-data-lake-storage-gen2) under Permissions: each file keeps the access list it got in the publisher's temporary folder.

### The Stage

```sql
-- Not yet tested on Snowflake.
CREATE STAGE IF NOT EXISTS mygeotab.bronze.publisher_stage
  URL = '<root>'
  STORAGE_INTEGRATION = mygeotab_publisher_s3   -- or mygeotab_publisher_azure
  FILE_FORMAT = mygeotab.bronze.publisher_parquet;
```

## Step 4: One Pipe per Folder

One pipe per table folder, plus one for `publication_log`: 30 in all. **Every folder path ends with `/`**: `StatusData2` is a prefix of `StatusDataLocations2`, and `FaultData2` of `FaultDataLocations2`.

```sql
-- Not yet tested on Snowflake. Repeat for every table folder, and for publication_log.
CREATE PIPE IF NOT EXISTS mygeotab.bronze.logrecords2_pipe
  AUTO_INGEST = TRUE
  -- On Azure, also: INTEGRATION = 'MYGEOTAB_PUBLISHER_EVENTS'
AS
COPY INTO mygeotab.bronze.LogRecords2
FROM @mygeotab.bronze.publisher_stage/LogRecords2/
FILE_FORMAT = (FORMAT_NAME = 'mygeotab.bronze.publisher_parquet')
MATCH_BY_COLUMN_NAME = CASE_INSENSITIVE;
```

The table folders are `LogRecords2`, `StatusData2`, `FaultData2`, `BinaryData2`, `AuditLogs2`, `FaultDataLocations2`, `StatusDataLocations2`, `ChargeEvents2`, `DriverChanges2`, `DutyStatusLogs2`, `DVIRLogs2`, `DVIRDefects2`, `DVIRDefectRemarks2`, `ExceptionEvents2`, `FuelAndEnergyUsed2`, `ShipmentLogs2`, `Trips2`, `Devices2`, `Diagnostics2`, `Groups2`, `Rules2`, `Users2`, `Zones2`, `ZoneTypes2`, `DeviceStatusInfo2`, `DutyStatusAvailabilities2`, `DiagnosticIds2`, `DefectSeverities2` and `RepairStatuses2`, plus `publication_log`.

Don't add a pipe for `_publisher/`: it holds the publisher's marker and temporary files, which consumers never read.

### Events on S3

`SHOW PIPES` gives each pipe's `notification_channel`, an SQS queue's ARN (the pipes on one bucket share it). Add one event notification to the bucket that sends `s3:ObjectCreated:*` events, with prefix `<Prefix>/` and suffix `.parquet`, to that queue. The suffix filter keeps the marker's updates out of the queue. If Databricks also reads this root, use an SNS topic instead: see [Databricks and Snowflake on One S3 Root](#databricks-and-snowflake-on-one-s3-root).

### Events on ADLS Gen2

Create a storage queue, an Event Grid subscription on the storage account that delivers `Microsoft.Storage.BlobCreated` events to it, and a notification integration that reads it:

```sql
-- Not yet tested on Snowflake.
CREATE NOTIFICATION INTEGRATION IF NOT EXISTS mygeotab_publisher_events
  ENABLED = TRUE
  TYPE = QUEUE
  NOTIFICATION_PROVIDER = AZURE_STORAGE_QUEUE
  AZURE_STORAGE_QUEUE_PRIMARY_URI = 'https://<queue account>.queue.core.windows.net/<queue>'
  AZURE_TENANT_ID = '<tenant id>';
```

Filter the subscription to:

- subjects beginning `/blobServices/default/containers/<FileSystem>/blobs/<Directory>/` and ending `.parquet`;
- `data.api` = `FlushWithClose`. The publisher raises that event when a file is complete at its final name. It writes each file under `_publisher/tmp/` first and renames it into place, so the other events it causes (`CreateFile` on the temporary name, `BlobRenamed`) aren't files to load.

Grant the integration's application the **Storage Queue Data Contributor** role on the queue, as Snowflake's documentation describes, and add `INTEGRATION = 'MYGEOTAB_PUBLISHER_EVENTS'` to each pipe. Snowflake's documentation says that on ADLS Gen2 a `CreateFile` alone doesn't mean a file is complete, so Snowpipe waits for `FlushWithClose`. Not yet tested on Snowflake: that Azure raises `FlushWithClose` for the publisher's final flush, which carries no data of its own; see the README's [What Did Not Run](../README.md#what-did-not-run).

### Databricks and Snowflake on One S3 Root

S3 doesn't let two event notifications on a bucket send the same event types for overlapping paths, and Databricks' file events in their automatic mode add a notification of their own (to a topic Databricks creates). So when both platforms read one S3 root, route the bucket's events through **one SNS topic of your own** and let each platform subscribe to it:

1. Create an SNS topic, and one S3 event notification for the root's prefix that sends to it. Databricks' provided mode needs `s3:ObjectCreated:*`, `s3:ObjectRemoved:*` and `s3:LifecycleExpiration:*`; Snowflake needs the `ObjectCreated` events.
2. **Snowflake:** run `SELECT SYSTEM$GET_AWS_SNS_IAM_POLICY('<topic ARN>');`, add the statement it returns to the topic's access policy, and create each pipe with `AWS_SNS_TOPIC = '<topic ARN>'` beside `AUTO_INGEST = TRUE`.
3. **Databricks:** create an SQS queue subscribed to the topic, and set the external location's file events to **Provided**, with that queue's URL (see the [Databricks guide](databricks.md#step-1-an-external-location-with-file-events)).

Not yet tested on Snowflake: this fan-out hasn't run. Both platforms' documentation describe their halves; Databricks doesn't support provided-mode setups itself.

## Step 5: Load the Files Already Published

A pipe loads only files that arrive after its event notifications are set up. If the publisher was already writing before then (its first start publishes the database's history), load those files once, after the pipes and notifications exist, so that nothing falls between the two:

- **Files staged within the last 7 days:** refresh each pipe. A refresh queues the files staged in the last 7 days that the pipe hasn't processed yet.

  ```sql
  -- Not yet tested on Snowflake. Once per pipe.
  ALTER PIPE mygeotab.bronze.logrecords2_pipe REFRESH;
  ```

- **Older files:** load them with `COPY INTO`, using the pipe's own copy options, once per table folder:

  ```sql
  -- Not yet tested on Snowflake. Once per table folder, and for publication_log.
  COPY INTO mygeotab.bronze.LogRecords2
  FROM @mygeotab.bronze.publisher_stage/LogRecords2/
  FILE_FORMAT = (FORMAT_NAME = 'mygeotab.bronze.publisher_parquet')
  MATCH_BY_COLUMN_NAME = CASE_INSENSITIVE;
  ```

A `COPY INTO` and a pipe keep separate records of what they loaded, so a file can load through both. That's harmless here: Silver deduplicates it. Then run the [reconciliation](#reconciliation) once without its date limits to confirm that every published file is loaded.

Creating the pipes and notifications before the publisher's first start avoids this step.

## Step 6: Silver Tables

Silver keeps, per merge key, the row with the highest (`_publisher_generation`, `_publisher_position`). Always include `_publisher_source` in the key: it costs nothing with one adapter database and is required with several. Merge keys per table are in [Merge Keys](consuming-the-files.md#merge-keys). Deduplicate across the whole table, never within a date range ([Rows That Move Between Dates](consuming-the-files.md#rows-that-move-between-dates)).

### Option A: A Dynamic Table

The simplest form. Snowflake keeps it up to date within its target lag.

```sql
-- Not yet tested on Snowflake. One per table, each with its own merge key.
CREATE OR REPLACE DYNAMIC TABLE mygeotab.silver.Trips2
  TARGET_LAG = '15 minutes'
  WAREHOUSE = <warehouse>
AS
SELECT *
FROM mygeotab.bronze.Trips2
QUALIFY ROW_NUMBER() OVER (
  PARTITION BY _publisher_source, DeviceId, "START"
  ORDER BY _publisher_generation DESC, _publisher_position DESC) = 1;
```

`SELECT *` is expanded when the dynamic table is created; after a release adds a column, re-create it.

### Option B: A Stream, a MERGE and a Task

Where you want control over when Silver changes, consume each Bronze table's new rows through a stream and merge them, applying a row only when its pair is higher than the one held:

```sql
-- Not yet tested on Snowflake. ZoneTypes2 as the example; merge key GeotabId.
CREATE TABLE IF NOT EXISTS mygeotab.silver.ZoneTypes2 LIKE mygeotab.bronze.ZoneTypes2;
CREATE STREAM IF NOT EXISTS mygeotab.bronze.zonetypes2_new
  ON TABLE mygeotab.bronze.ZoneTypes2 APPEND_ONLY = TRUE SHOW_INITIAL_ROWS = TRUE;

MERGE INTO mygeotab.silver.ZoneTypes2 t
USING (
  SELECT * FROM mygeotab.bronze.zonetypes2_new
  QUALIFY ROW_NUMBER() OVER (
    PARTITION BY _publisher_source, GeotabId
    ORDER BY _publisher_generation DESC, _publisher_position DESC) = 1
) s
ON t._publisher_source = s._publisher_source AND t.GeotabId = s.GeotabId
WHEN MATCHED AND (s._publisher_generation > t._publisher_generation
                  OR (s._publisher_generation = t._publisher_generation
                      AND s._publisher_position > t._publisher_position)) THEN UPDATE SET
  id = s.id, Comment = s.Comment, Name = s.Name, EntityStatus = s.EntityStatus,
  RecordLastChangedUtc = s.RecordLastChangedUtc,
  _publisher_generation = s._publisher_generation,
  _publisher_position = s._publisher_position,
  _publisher_kind = s._publisher_kind
WHEN NOT MATCHED THEN INSERT
  (id, GeotabId, Comment, Name, EntityStatus, RecordLastChangedUtc,
   _publisher_generation, _publisher_position, _publisher_kind, _publisher_source)
VALUES
  (s.id, s.GeotabId, s.Comment, s.Name, s.EntityStatus, s.RecordLastChangedUtc,
   s._publisher_generation, s._publisher_position, s._publisher_kind, s._publisher_source);
```

Schedule the MERGE in a task (for example `WHEN SYSTEM$STREAM_HAS_DATA('mygeotab.bronze.zonetypes2_new')`). `SHOW_INITIAL_ROWS = TRUE` makes the stream's first read return the rows the Bronze table already held, so rows the pipes loaded before the stream existed reach Silver too; without it, a stream returns only rows added after it was created. Reading the stream in the MERGE's transaction moves its offset, so each new row is merged once. The `QUALIFY` handles several versions of one key in one batch; the `WHEN MATCHED` condition handles files that arrive out of order.

### Either Way

- **Ties:** two rows of one key can carry the same highest pair; they then have identical content, and either can be kept.
- **Deletions stay as rows,** with their markers; Step 7's views filter them.
- **Large tables:** consider a clustering key on the event-time column (the table's partition key, such as `DateTime` or `"START"`), as Snowflake's guidance on clustering describes. Don't deduplicate per date.

## Step 7: Views for Deletions and Locations

```sql
-- Not yet tested on Snowflake.
CREATE OR REPLACE VIEW mygeotab.silver.Devices2_Current AS
SELECT * FROM mygeotab.silver.Devices2 WHERE EntityStatus <> 0;

CREATE OR REPLACE VIEW mygeotab.silver.Trips2_Current AS
SELECT * FROM mygeotab.silver.Trips2 WHERE DeletedDateTime IS NULL;

CREATE OR REPLACE VIEW mygeotab.silver.ExceptionEvents2_Current AS
SELECT * FROM mygeotab.silver.ExceptionEvents2 WHERE State NOT IN (1, 2);

CREATE OR REPLACE VIEW mygeotab.silver.DutyStatusLogs2_Current AS
SELECT * FROM mygeotab.silver.DutyStatusLogs2 WHERE State <> 'Inactive';

CREATE OR REPLACE VIEW mygeotab.silver.StatusData2_Located AS
SELECT s.*, l.Latitude, l.Longitude, l.Speed, l.Bearing, l.Direction
FROM mygeotab.silver.StatusData2 s
LEFT JOIN mygeotab.silver.StatusDataLocations2 l
  ON l._publisher_source = s._publisher_source AND l.id = s.id;
```

Filter `Trips2` on `DeletedDateTime IS NULL`, not on `EntityStatus`: trips deleted before adapter 5.3.0.0 keep `EntityStatus` 1. To resolve a `DiagnosticId` or a `RuleId`, join within the same generation ([References Between Tables](consuming-the-files.md#references-between-tables)). Join `DiagnosticIds2` with a LEFT JOIN: it is published as a daily snapshot by default, so a row that uses a new diagnostic's id arrives before the id does, and resolves at the next snapshot.

## Reconciliation

The publication log lists every file the publisher published; Snowflake's load history records every file the pipes loaded. The query below lists published files no pipe has loaded. Run it daily, say.

Not yet tested on Snowflake: this query hasn't run anywhere. It reads `SNOWFLAKE.ACCOUNT_USAGE.COPY_HISTORY`, which keeps a year of history and can lag by up to two hours; `INFORMATION_SCHEMA.COPY_HISTORY`, per table and for the last 14 days, is the faster alternative.

```sql
-- Files the publisher published that no pipe has loaded.
WITH loaded AS (
  SELECT DISTINCT
    REGEXP_SUBSTR(FILE_NAME, '[A-Za-z0-9]+/[0-9]{4}/[0-9]{2}/[0-9]{2}/[^/]+[.]parquet$') AS file_path
  FROM SNOWFLAKE.ACCOUNT_USAGE.COPY_HISTORY
  WHERE TABLE_CATALOG_NAME = 'MYGEOTAB'
    AND TABLE_SCHEMA_NAME = 'BRONZE'
    AND STATUS = 'Loaded'
    AND LAST_LOAD_TIME > DATEADD(day, -365, CURRENT_TIMESTAMP())   -- COPY_HISTORY keeps a year
),
published AS (
  SELECT source, table_name, file_path, row_count, log_number, recorded_utc
  FROM mygeotab.bronze.publication_log
  WHERE event = 'file'
    AND recorded_utc > DATEADD(day, -360, CURRENT_TIMESTAMP())
)
SELECT p.source, p.table_name, p.file_path, p.row_count, p.log_number, p.recorded_utc
FROM published p
LEFT JOIN loaded l ON l.file_path = p.file_path
WHERE l.file_path IS NULL
  AND p.recorded_utc < DATEADD(hour, -3, CURRENT_TIMESTAMP())   -- allow for load and history lag
ORDER BY p.source, p.log_number;
```

Both pipes and `COPY INTO` record their loads in `COPY_HISTORY`, so files loaded by the backlog step count as loaded. Files published more than a year ago fall outside the history; for those, compare with your Bronze tables' content instead. The match is on the path relative to the root, `<Table>/yyyy/MM/dd/<name>.parquet`. File names carry their generation's random token, so two adapter databases don't produce the same path.

And log files you haven't loaded, as gaps in the log numbers:

```sql
-- Not yet tested on Snowflake.
WITH logs AS (
  SELECT DISTINCT source, generation, log_number FROM mygeotab.bronze.publication_log
),
ordered AS (
  SELECT source, generation, log_number,
         LAG(log_number) OVER (PARTITION BY source ORDER BY generation, log_number) AS previous
  FROM logs
)
SELECT source, generation, previous + 1 AS first_missing, log_number - 1 AS last_missing
FROM ordered
WHERE previous IS NOT NULL
  AND log_number <> previous + 1
  AND log_number <> 1;   -- a new or emptied destination starts again at 1
```

A missing log file also means its data files are missing from the first query's list, since the log is what lists them. Recover the log files first.

## Recovery

- **Files a pipe missed** are still at the destination: the publisher never deletes one. Ask the pipe to look again, for example for one day folder:

  ```sql
  -- Not yet tested on Snowflake.
  ALTER PIPE mygeotab.bronze.logrecords2_pipe REFRESH PREFIX = '2026/10/29/';
  ```

  The prefix is relative to the pipe's own path. A refresh considers only files staged within the last 7 days, and skips files the pipe has already processed, including files that failed to load: load those with `COPY INTO`.
- **Older files:** load them with `COPY INTO`, using the same copy options as the pipe and a `FILES` or `PATTERN` list. Snowflake advises against loading the same files through both a pipe and `COPY INTO`, because a file can then load twice; here a second load is harmless, since Silver deduplicates it.
- **A lost or damaged table:** reload its Bronze table from the files with `COPY INTO` (with `FORCE = TRUE` for files already loaded), then rebuild its Silver table; or ask the publisher's operator for a re-export (the README's [Re-exporting Tables on Request](../README.md#re-exporting-tables-on-request)).
- **After the destination was emptied or replaced:** empty the Bronze and Silver tables for it ([Generations](consuming-the-files.md#generations)).

## Schema Changes Across Releases

A later release may add columns, always at the end of a table, and lists them in its CHANGELOG ([Schema Changes Across Releases](consuming-the-files.md#schema-changes-across-releases)). Either:

- **run the `ALTER TABLE ... ADD COLUMN` lines** the release adds to `snowflake-create-tables.sql`, before or after deploying it. Files written before the change load with nulls in the new column, and until you run the lines, the new column is simply not loaded. This keeps the declared types; or
- **enable schema evolution** on the Bronze tables (`ALTER TABLE ... SET ENABLE_SCHEMA_EVOLUTION = TRUE`), so Snowflake adds a new column when it first meets it. Not yet tested on Snowflake: which type it infers for a new timestamp column hasn't been checked. After the first load, check that the new column is `TIMESTAMP_LTZ`, or prefer the `ALTER TABLE` lines.

Re-create dynamic tables that use `SELECT *`, and add the column to any MERGE.

## Several Adapter Databases

To merge several adapter databases, each publishing to its own root under a common prefix, put the stage on the prefix and give each pipe a `PATTERN` instead of a path:

```sql
-- Not yet tested on Snowflake.
CREATE PIPE IF NOT EXISTS mygeotab.bronze.logrecords2_pipe
  AUTO_INGEST = TRUE
AS
COPY INTO mygeotab.bronze.LogRecords2
FROM @mygeotab.bronze.publisher_stage
PATTERN = '.*/LogRecords2/[0-9]{4}/[0-9]{2}/[0-9]{2}/[^/]+[.]parquet'
FILE_FORMAT = (FORMAT_NAME = 'mygeotab.bronze.publisher_parquet')
MATCH_BY_COLUMN_NAME = CASE_INSENSITIVE;
```

Every row carries `_publisher_source`, and the Silver keys above already include it.

## Limits

These come from Snowflake's and the clouds' documentation, or from what didn't run; none was tested.

- **Government regions:** storage in an AWS GovCloud or Azure Government region can't send events to a Snowflake account in a commercial region, so automatic loading needs a Snowflake account in a matching region.
- **Timestamps:** that Snowflake loads the files' UTC timestamps into `TIMESTAMP_LTZ` as the right instants is taken from Snowflake's documentation. What happens if they're loaded into `TIMESTAMP_NTZ` columns isn't documented, which is why the generated script uses `TIMESTAMP_LTZ` throughout.
- **ADLS Gen2 events:** whether the publisher's final flush with close, which carries no data, raises the `FlushWithClose` event Snowpipe acts on isn't stated in Microsoft's documentation. If it didn't, Snowpipe on ADLS Gen2 would load nothing, which shows at once; the reconciliation catches skipped files either way.
