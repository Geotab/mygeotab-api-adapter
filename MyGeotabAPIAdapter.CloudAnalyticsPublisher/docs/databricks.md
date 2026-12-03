# Loading the Files into Databricks

This guide sets up Databricks to ingest the [Cloud Analytics Publisher](../README.md)'s files: Auto Loader into append-only Bronze tables, then `AUTO CDC` into Silver tables that hold each row's current version. Read [Consuming the files](consuming-the-files.md) first: it describes the layout, the dedupe rule and the deletion markers this guide relies on. The [Snowflake guide](snowflake.md) covers the other consumer.

> [!IMPORTANT]
> **Not yet tested on Databricks: nothing in this guide has run there.** The publisher's files were tested with DuckDB as an independent reader; no Databricks workspace, Unity Catalog, Auto Loader, `AUTO CDC`, Photon or Apache Spark read them. The SQL and Python below are written from Databricks' documentation. Please report what works and what doesn't ([Reporting an Issue](../README.md#9-reporting-an-issue)).

## Contents

1. [Before You Start](#before-you-start)
2. [Step 1: An External Location with File Events](#step-1-an-external-location-with-file-events)
3. [Step 2: Bronze Tables with Auto Loader](#step-2-bronze-tables-with-auto-loader)
4. [Step 3: Silver Tables with AUTO CDC](#step-3-silver-tables-with-auto-cdc)
5. [Step 4: Views for Deletions and Locations](#step-4-views-for-deletions-and-locations)
6. [Reconciliation](#reconciliation)
7. [Recovery](#recovery)
8. [Schema Changes Across Releases](#schema-changes-across-releases)
9. [Several Adapter Databases](#several-adapter-databases)
10. [Limits](#limits)

## Before You Start

- **A Unity Catalog-enabled workspace,** and the rights to create a storage credential, an external location, schemas and pipelines or jobs.
- **The publisher writing to S3 or ADLS Gen2.** On Azure the storage account must have a hierarchical namespace; the publisher requires one anyway. The publisher's local destination isn't something Databricks reads directly; copy its files to cloud storage with a tool told never to overwrite (see the README's [Local Folder](../README.md#53-local-folder)).
- **The root's URL,** which this guide writes as `<root>`:
  - S3: `s3://<Bucket>/<Prefix>`
  - ADLS Gen2: `abfss://<FileSystem>@<AccountName>.dfs.core.windows.net/<Directory>`
- Two schemas, written here as `mygeotab_bronze` and `mygeotab_silver` in catalog `main`. Use your own names.

## Step 1: An External Location with File Events

Create a storage credential for the bucket or storage account, then an external location on the root:

```sql
-- Not yet tested on Databricks.
CREATE EXTERNAL LOCATION IF NOT EXISTS mygeotab_publisher
  URL '<root>'
  WITH (STORAGE CREDENTIAL <credential name>)
  COMMENT 'Cloud Analytics Publisher files';
```

Then make sure **file events** are on for the external location. Databricks turns them on by default for new external locations; for an existing one, edit it in Catalog Explorer and select **Enable file events**. With file events, Databricks receives the storage events itself, and Auto Loader uses them instead of listing the folders. Databricks recommends this; it is also what keeps the cost flat as files accumulate, since the publisher never deletes a file and a listing would grow without end.

- **File event type:** *Automatic* (recommended by Databricks) lets Databricks create the notification resources: on AWS an SNS topic and an SQS queue, on Azure an Event Grid subscription and a storage queue. *Provided* uses a queue you set up yourself; Databricks doesn't support provided setups. Use *Provided* when Snowflake reads the same S3 root ([Databricks and Snowflake on One S3 Root](snowflake.md#databricks-and-snowflake-on-one-s3-root)) or on an Azure premium storage account (see [Limits](#limits)).
- **ADLS Gen2:** Databricks' documentation says file events listen for the `FlushWithClose` event to process a file, which is the event the publisher raises when a file is complete at its final name. Databricks applies this itself; there is no filter to set.
- **ADLS Gen2 access through ACLs:** if the storage credential's identity reads through ACLs rather than a role, each file keeps the access list it got in the publisher's temporary folder; see the README's [Consumers' access](../README.md#52-azure-data-lake-storage-gen2) under Permissions.

## Step 2: Bronze Tables with Auto Loader

One append-only Bronze table per table folder, plus one for `publication_log`: 30 in all. Add the source file's path to every row, for reconciliation.

**Every folder path ends with `/`.** `StatusData2` is a prefix of `StatusDataLocations2`, and `FaultData2` of `FaultDataLocations2`.

### In a Lakeflow Declarative Pipeline (SQL)

```sql
-- Not yet tested on Databricks. One per table folder, and one for publication_log.
CREATE OR REFRESH STREAMING TABLE main.mygeotab_bronze.logrecords2
AS SELECT
  *,
  _metadata.file_path AS _ingest_file_path,
  _metadata.file_modification_time AS _ingest_file_time
FROM STREAM read_files(
  '<root>/LogRecords2/',
  format => 'parquet',
  useManagedFileEvents => true
);
```

### In a Job (Python)

```python
# Not yet tested on Databricks.
root = "<root>"
checkpoints = "<a location for checkpoints and schemas>"
tables = [
    "LogRecords2", "StatusData2", "FaultData2", "BinaryData2", "AuditLogs2",
    "FaultDataLocations2", "StatusDataLocations2",
    "ChargeEvents2", "DriverChanges2", "DutyStatusLogs2", "DVIRLogs2", "DVIRDefects2",
    "DVIRDefectRemarks2", "ExceptionEvents2", "FuelAndEnergyUsed2", "ShipmentLogs2", "Trips2",
    "Devices2", "Diagnostics2", "Groups2", "Rules2", "Users2", "Zones2", "ZoneTypes2",
    "DeviceStatusInfo2", "DutyStatusAvailabilities2", "DiagnosticIds2",
    "DefectSeverities2", "RepairStatuses2",
    "publication_log",
]

for table in tables:
    (spark.readStream.format("cloudFiles")
        .option("cloudFiles.format", "parquet")
        .option("cloudFiles.useManagedFileEvents", "true")
        .option("cloudFiles.schemaLocation", f"{checkpoints}/{table}/schema")
        .option("pathGlobFilter", "*.parquet")
        .load(f"{root}/{table}/")
        .selectExpr("*",
                    "_metadata.file_path AS _ingest_file_path",
                    "_metadata.file_modification_time AS _ingest_file_time")
        .writeStream
        .option("checkpointLocation", f"{checkpoints}/{table}/checkpoint")
        .trigger(availableNow=True)
        .toTable(f"main.mygeotab_bronze.{table.lower()}"))
```

Notes:

- **Don't deduplicate in Bronze.** Duplicates are expected ([Where Duplicates Come From](consuming-the-files.md#where-duplicates-come-from)); Silver removes them.
- **The schema comes from the files.** Every file of a table carries the same declared schema, whatever engine the adapter runs on, so Auto Loader's inference from Parquet gives the declared columns. The `yyyy/MM/dd` folders aren't `key=value` folders, so no partition columns are added.
- **Timestamps** read as `TIMESTAMP`, the right UTC instants.
- **Files already published.** Auto Loader lists the folders in full on its first run, even with file events, so it takes every file the publisher wrote before the stream existed. No backlog step is needed.
- Run it continuously or on a schedule (`availableNow`), as freshness requires. The publisher writes about one file per table per minute at its defaults.

## Step 3: Silver Tables with AUTO CDC

One Silver table per Bronze data table, keeping each row's highest (`_publisher_generation`, `_publisher_position`) per merge key, in a Lakeflow Declarative Pipeline. Always include `_publisher_source` in the keys: it costs nothing with one adapter database and is required with several.

```sql
-- Not yet tested on Databricks.
CREATE OR REFRESH STREAMING TABLE main.mygeotab_silver.trips2
  CLUSTER BY (Start);

CREATE FLOW trips2_cdc AS AUTO CDC INTO main.mygeotab_silver.trips2
FROM STREAM(main.mygeotab_bronze.trips2)
KEYS (_publisher_source, DeviceId, Start)
SEQUENCE BY STRUCT(_publisher_generation, _publisher_position)
COLUMNS * EXCEPT (_ingest_file_path, _ingest_file_time)
STORED AS SCD TYPE 1;
```

Repeat per table with its merge key from [Merge Keys](consuming-the-files.md#merge-keys), for example:

| Table | `KEYS (...)` | `CLUSTER BY (...)` |
|---|---|---|
| `logrecords2`, `statusdata2`, `faultdata2` | `_publisher_source, id` | `DateTime` |
| `exceptionevents2` | `_publisher_source, id` | `ActiveFrom` |
| `trips2` | `_publisher_source, DeviceId, Start` | `Start` |
| `diagnostics2` | `_publisher_source, GeotabGUIDString` | none |
| `groups2`, `rules2`, `zonetypes2` | `_publisher_source, GeotabId` | none |
| `diagnosticids2` | `_publisher_source, GeotabGUIDString, GeotabId` | none |

- **Deduplicate across the whole table.** `AUTO CDC` keys by the merge key across the table, which is what the contract needs: a row whose date changes keeps its key ([Rows That Move Between Dates](consuming-the-files.md#rows-that-move-between-dates)).
- **Cluster by event time, don't partition.** Databricks advises no partitions for tables under 1 TB, and liquid clustering instead. The clustering column is the table's partition key.
- **Ties.** Two rows of one key can carry the same highest pair; they then have identical content. Not yet tested on Databricks: that `AUTO CDC` accepts equal sequence values for one key and keeps one of them.
- **Deletions stay as rows.** The recipe doesn't use `APPLY AS DELETE`: a deletion arrives as a version with a marker, and the views in Step 4 filter it. That keeps the deleted row's last state for anyone who needs it.
- **Insert-only tables** (`LogRecords2`, `StatusData2`, `FaultData2`, `BinaryData2`, `AuditLogs2`) never change a row once written, so their Silver tables only remove duplicates. If your volumes make `AUTO CDC` costly for them, any de-duplication by (`_publisher_source`, `id`) gives the same result.

## Step 4: Views for Deletions and Locations

Deletion markers are data ([Deletions](consuming-the-files.md#deletions)). Views over Silver give the current, undeleted rows:

```sql
-- Not yet tested on Databricks.
CREATE OR REPLACE VIEW main.mygeotab_silver.devices2_current AS
SELECT * FROM main.mygeotab_silver.devices2 WHERE EntityStatus <> 0;

CREATE OR REPLACE VIEW main.mygeotab_silver.trips2_current AS
SELECT * FROM main.mygeotab_silver.trips2 WHERE DeletedDateTime IS NULL;

CREATE OR REPLACE VIEW main.mygeotab_silver.exceptionevents2_current AS
SELECT * FROM main.mygeotab_silver.exceptionevents2 WHERE State NOT IN (1, 2);

CREATE OR REPLACE VIEW main.mygeotab_silver.dutystatuslogs2_current AS
SELECT * FROM main.mygeotab_silver.dutystatuslogs2 WHERE State <> 'Inactive';
```

Filter `Trips2` on `DeletedDateTime IS NULL`, not on `EntityStatus`: trips deleted before adapter 5.3.0.0 keep `EntityStatus` 1.

The location tables are published separately; fold them into their parents in a view or in Silver:

```sql
-- Not yet tested on Databricks.
CREATE OR REPLACE VIEW main.mygeotab_silver.statusdata2_located AS
SELECT s.*, l.Latitude, l.Longitude, l.Speed, l.Bearing, l.Direction
FROM main.mygeotab_silver.statusdata2 s
LEFT JOIN main.mygeotab_silver.statusdatalocations2 l
  ON l._publisher_source = s._publisher_source AND l.id = s.id;
```

`FaultData2` and `FaultDataLocations2` join the same way. To resolve a `DiagnosticId` or a `RuleId`, join within the same generation ([References Between Tables](consuming-the-files.md#references-between-tables)). Join `DiagnosticIds2` with a LEFT JOIN: it is published as a daily snapshot by default, so a row that uses a new diagnostic's id arrives before the id does, and resolves at the next snapshot.

## Reconciliation

The publication log lists every file the publisher published; your Bronze tables record every file they loaded. The query below lists published files no Bronze table has loaded. Run it daily, say.

Not yet tested on Databricks: this query hasn't run anywhere. It assumes the Bronze tables and the `_ingest_file_path` column of Step 2.

```sql
-- Files the publisher published that no Bronze table has loaded.
WITH ingested AS (
  -- One SELECT per Bronze data table (29 in all).
  SELECT DISTINCT _publisher_source AS source, _ingest_file_path AS path FROM main.mygeotab_bronze.logrecords2
  UNION SELECT DISTINCT _publisher_source, _ingest_file_path FROM main.mygeotab_bronze.statusdata2
  UNION SELECT DISTINCT _publisher_source, _ingest_file_path FROM main.mygeotab_bronze.faultdata2
  -- ... and so on for every table ...
  UNION SELECT DISTINCT _publisher_source, _ingest_file_path FROM main.mygeotab_bronze.repairstatuses2
),
ingested_relative AS (
  -- The path relative to the root: <Table>/yyyy/MM/dd/<name>.parquet
  SELECT source,
         regexp_extract(path, '([A-Za-z0-9]+/[0-9]{4}/[0-9]{2}/[0-9]{2}/[^/]+[.]parquet)$', 1) AS file_path
  FROM ingested
),
published AS (
  SELECT source, table_name, file_path, row_count, log_number, recorded_utc
  FROM main.mygeotab_bronze.publication_log
  WHERE event = 'file'
)
SELECT p.source, p.table_name, p.file_path, p.row_count, p.log_number, p.recorded_utc
FROM published p
LEFT ANTI JOIN ingested_relative i
  ON i.source = p.source AND i.file_path = p.file_path
WHERE p.row_count > 0                                        -- a file with no rows leaves nothing in Bronze
  AND p.recorded_utc < current_timestamp() - INTERVAL 1 HOUR  -- give ingestion time to catch up
ORDER BY p.source, p.log_number;
```

And log files you haven't loaded, as gaps in the log numbers:

```sql
-- Not yet tested on Databricks.
WITH logs AS (
  SELECT DISTINCT source, generation, log_number FROM main.mygeotab_bronze.publication_log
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

- **A file Auto Loader missed** is still at the destination: the publisher never deletes one. With file events, Databricks' file events service lists the location in full every 24 hours to find files whose events were missed, and Auto Loader lists in full again if it hasn't run for more than seven days, so run each stream at least weekly. (`cloudFiles.backfillInterval` belongs to Auto Loader's classic file notification mode, which this guide doesn't use.) To load one known file by hand, append it to its Bronze table:

  ```python
  # Not yet tested on Databricks.
  (spark.read.parquet("<root>/<Table>/yyyy/MM/dd/<name>.parquet")
      .selectExpr("*", "_metadata.file_path AS _ingest_file_path",
                  "_metadata.file_modification_time AS _ingest_file_time")
      .write.mode("append").saveAsTable("main.mygeotab_bronze.<table>"))
  ```

  Loading a file twice is harmless; Silver deduplicates it.
- **A lost or damaged table:** refresh its Bronze and Silver tables in full from the files (a full refresh of the pipeline's tables, or a new checkpoint), or ask the publisher's operator for a re-export (the README's [Re-exporting Tables on Request](../README.md#re-exporting-tables-on-request)).
- **After the destination was emptied or replaced:** reset the Bronze and Silver tables and their checkpoints for it ([Generations](consuming-the-files.md#generations)).

## Schema Changes Across Releases

A later release may add columns, always at the end of a table, and lists them in its CHANGELOG ([Schema Changes Across Releases](consuming-the-files.md#schema-changes-across-releases)). Auto Loader's default schema evolution mode, `addNewColumns`, stops the stream when it first meets a file with a new column, after recording the new schema. **Restart the stream** (or the pipeline update) and it carries on with the new column. Older files simply have nulls in it.

## Several Adapter Databases

To merge several adapter databases, each publishing to its own root under a common prefix, read every root with one glob per table:

```python
# Not yet tested on Databricks.
.load("<prefix>/*/LogRecords2/")
```

Every row carries `_publisher_source`, and the Silver keys above already include it. The reconciliation queries work unchanged, since they match on `source`.

## Limits

These come from Databricks' and Azure's documentation; none was tested.

- **A plain Azure Blob container can't be a Unity Catalog external location.** Use ADLS Gen2, with a hierarchical namespace, which the publisher requires anyway.
- **Azure premium storage accounts can't use automatic file events,** because Azure Storage Queues need a Standard account. Databricks' documentation says to put the queue in a separate Standard storage account and choose the *Provided* file event type.
- **File events don't support plain Azure Blob Storage,** and the file events cache holds only the last 7 days, so run each stream at least weekly.
- **Directory listing mode's cost grows with the files kept in the landing folders,** because it lists every one, and the publisher never deletes a file. Prefer file events, or apply a retention to the landing files once they're ingested (leaving `_publisher/` alone).
- **Photon and open-source Spark didn't read the files** in testing. Open-source Spark 3.5 reading the files directly needs `spark.sql.parquet.datetimeRebaseModeInRead` = `CORRECTED` if any timestamp predates 1900 ([Values](consuming-the-files.md#values)).
