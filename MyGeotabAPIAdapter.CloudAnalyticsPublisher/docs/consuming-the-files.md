# Consuming the Cloud Analytics Publisher's Files

This guide is for the engineer who loads the [Cloud Analytics Publisher](../README.md)'s files into a lakehouse or warehouse. It describes what the publisher writes, what it promises, and what a consumer must do with it, whatever the platform. The platform setups build on it:

- [Databricks](databricks.md): Auto Loader into Bronze, `AUTO CDC` into Silver.
- [Snowflake](snowflake.md): Snowpipe into Bronze, a dynamic table or MERGE into Silver.

Both use the common medallion terms: **Bronze** tables hold the files' rows as loaded, duplicates included; **Silver** tables hold each row's current version.

Column-by-column types are in the publisher's [SCHEMA_REFERENCE](../SCHEMA_REFERENCE.md); what each adapter column means is in the adapter's [SCHEMA_REFERENCE](../../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md).

> [!IMPORTANT]
> Nothing in this guide or the platform guides has run on Databricks or Snowflake. The files themselves were tested with an independent Parquet reader (DuckDB); the platform recipes are written from the platforms' documentation. See the README's [How It Was Tested and Known Limits](../README.md#8-how-it-was-tested-and-known-limits).

## Contents

1. [In Short](#in-short)
2. [The Layout](#the-layout)
3. [The File Names](#the-file-names)
4. [The Columns](#the-columns)
5. [The Contract](#the-contract)
6. [Merge Keys](#merge-keys)
7. [Deletions](#deletions)
8. [Rows That Move Between Dates](#rows-that-move-between-dates)
9. [Positions Order Versions, Not Time](#positions-order-versions-not-time)
10. [References Between Tables](#references-between-tables)
11. [Values](#values)
12. [Generations](#generations)
13. [The Publication Log](#the-publication-log)
14. [Reconciliation and Recovery](#reconciliation-and-recovery)
15. [Schema Changes Across Releases](#schema-changes-across-releases)
16. [Retention](#retention)

## In Short

1. Ingest each table folder, and the `publication_log` folder, **append-only** into a Bronze table. Don't deduplicate on the way in.
2. In Silver, keep, per merge key, the row with the highest (`_publisher_generation`, `_publisher_position`). Deduplicate across the whole table, never within a date partition.
3. Treat deletion markers as data: a deleted row arrives as a new version, never as a delete.
4. Regularly compare the files you ingested with the publication log's `file` events, and catch up any you missed.
5. Keep your own retention: the lake holds rows the adapter database no longer does.

## The Layout

The publisher writes under one **root** per adapter database: an S3 bucket and prefix, an ADLS Gen2 file system and directory, or a folder.

```
<root>/_publisher/marker.json
<root>/_publisher/tmp/...
<root>/publication_log/2026/10/29/publication_log_<generation>_<token>_<log number>.parquet
<root>/LogRecords2/2026/10/29/<file name>.parquet
<root>/Devices2/2026/10/29/<file name>.parquet
...
```

- **One folder per table,** named as the adapter's table: 29 of them, from `LogRecords2` to `RepairStatuses2`. Each holds every kind of file for that table (stream, export, snapshot and repair), so one pipe or stream per folder takes everything. The kind is in the file name and in the `_publisher_kind` column.
- **`publication_log/`** is laid out like a table folder, with no leading `_`, so you ingest it the same way.
- **Date folders, `yyyy/MM/dd`, are the UTC date on which the publisher recorded the file's name,** not the date of the rows inside. A first-start export of 2023's data lands in today's folder. A file written after midnight, or redone after a crash, keeps its recorded folder. Nothing orders by folder; the date folders only group files. They aren't Hive-style (`year=2026/...`), so readers don't add partition columns.
- **`_publisher/`** holds the publisher's marker and its temporary files. Consumers never read it. Its name starts with `_`, which Auto Loader skips by default, and no table folder's path covers it.
- **Filter storage events to `.parquet`** where the store allows a suffix filter (S3 event notifications, Azure Event Grid), so the marker's updates and temporary files never reach your queues. On ADLS Gen2, also filter `BlobCreated` events to `data.api` = `FlushWithClose`: that's the event the publisher raises when a file is complete at its final name.
- **End every folder path with `/`.** `StatusData2` is a prefix of `StatusDataLocations2`, `FaultData2` of `FaultDataLocations2`. A path or prefix of `<root>/StatusData2` without the slash would take both tables' files.

### Several Adapter Databases

Each adapter database publishes to its own root. To merge several into one set of tables, put the roots under a common prefix, such as `<prefix>/<MyGeotab database>/`, and read every root with one glob: an Auto Loader path such as `<prefix>/*/LogRecords2/`, or a Snowflake stage on `<prefix>/` with a `PATTERN` per pipe. Ids repeat across MyGeotab databases (each numbers its own devices, users and so on), so a merged table keys by **(`_publisher_source`, merge key)**. Every row carries `_publisher_source`, the MyGeotab database's name.

## The File Names

Names use only letters, digits, `_`, `-` and `.`:

| Kind | Name |
|---|---|
| stream | `<Table>_<generation>_<token>_stream_<first entry>-<last entry>_<part>.parquet` |
| export | `<Table>_<generation>_<token>_export_<run>_<period start yyyyMMdd>_<chunk>.parquet` |
| snapshot | `<Table>_<generation>_<token>_snapshot_<run>_<part>.parquet` |
| repair | `<Table>_<generation>_<token>_repair_<run>_<chunk>.parquet` |
| log | `publication_log_<generation>_<token>_<log number>.parquet` |

For example: `LogRecords2_20261009130500_3f9a1c0e7b2d_stream_0000000000000123456-0000000000000123999_000001.parquet`.

- `<generation>` is the generation's number ([Generations](#generations)) and `<token>` its 12 random hexadecimal characters. The token makes every name unique even if a new database ever reused a generation number.
- Entry ids and log numbers are zero-padded to 19 digits; run, chunk and part numbers to 6. These are minimum widths. Names sort in order within a kind, for people browsing; nothing relies on it, and a consumer shouldn't either.
- **A name is never reused, and a file is never overwritten.** Auto Loader and Snowpipe both skip a path they've already loaded, so this is what lets them take every file once. A re-export gets new run numbers, so its files are new names too.

Every data file also carries **footer metadata** (Parquet key-value metadata) that identifies it if it's copied away from its folder: `publisher.version`, `publisher.layout_version`, `adapter.database_version`, `source.engine` (`PostgreSQL` or `SQLServer`), `source.name`, `table`, `table.schema_version`, `kind`, `generation`, `generation_token`, `position_first`, `position_last`, and `run` for an export, snapshot or repair. A log file's footer has `log_number` in place of the kind, positions and run, and `table` = `publication_log`. No footer holds a connection detail.

## The Columns

Each file holds the adapter table's columns, under their database names (the same on both engines), in the adapter's order, then four columns the publisher adds. Consumers should match columns by name.

### Types

One mapping for both engines: where PostgreSQL and SQL Server differ, the wider type wins, so a file's schema never depends on the engine.

| PostgreSQL / SQL Server | Parquet | Databricks | Snowflake |
|---|---|---|---|
| bigint / bigint | INT64 | BIGINT | NUMBER(38,0) |
| integer / int | INT32 | INT | NUMBER(38,0) |
| smallint / smallint or tinyint | INT32, annotated INT(16) | SMALLINT | NUMBER(38,0) |
| boolean / bit | BOOLEAN | BOOLEAN | BOOLEAN |
| double precision / float | DOUBLE | DOUBLE | FLOAT |
| real / real | FLOAT | FLOAT | FLOAT |
| text, varchar / nvarchar | STRING (UTF-8) | STRING | VARCHAR |
| uuid / uniqueidentifier | STRING: 36 lowercase characters with hyphens | STRING | VARCHAR |
| bytea / varbinary | BYTE_ARRAY | BINARY | BINARY |
| timestamp / datetime2 | INT64 TIMESTAMP(MICROS, isAdjustedToUTC = true) | TIMESTAMP | TIMESTAMP_LTZ |

Three DutyStatusLogs2 columns (`EventCode`, `EventRecordStatus`, `EventType`) are `smallint` on PostgreSQL and `int` on SQL Server, so they are INT32. The publisher's [SCHEMA_REFERENCE](../SCHEMA_REFERENCE.md) lists every column.

**Every adapter column is nullable (OPTIONAL) in the files,** whatever the database says, so a later adapter release that relaxes a NOT NULL changes no file's schema. The SCHEMA_REFERENCE says which columns are never null in the database. The publisher's four columns are REQUIRED.

### The Publisher's Columns

| Column | Type | Meaning |
|---|---|---|
| `_publisher_generation` | INT64 | The generation the file was written under. |
| `_publisher_position` | INT64 | The ordering column. With `_publisher_generation`, it orders the versions of one row: the higher pair is the later version. |
| `_publisher_kind` | STRING | `stream` (new batches), `export` (a partitioned table's history), `snapshot` (a whole unpartitioned table) or `repair` (a re-read that fills a gap). |
| `_publisher_source` | STRING | The MyGeotab database's name. |

There is no publish-time column; both platforms expose each file's time (Databricks `_metadata.file_modification_time`, Snowflake `METADATA$FILE_LAST_MODIFIED`), and the publication log records it too.

## The Contract

### What the Publisher Promises

- **At least once.** Every row's latest version reaches the destination at least once, and so does every row of the insert-only tables (`LogRecords2`, `StatusData2`, `FaultData2`, `BinaryData2`, `AuditLogs2`).
- **No full change history.** For a row that's updated in place, an earlier version arrives only if the publisher read its batch before the row changed again. Don't build on intermediate versions.
- **Any order, any number of times.** Files can be ingested in any order, and the same row can arrive in several files.
- **It converges.** Once the publisher has caught up, applying the dedupe rule to everything published gives the current version of every row the database holds. For the five snapshot tables, that's as of their last snapshot.
- **Every loss it can see is reported,** as a `gap` event in the publication log ([The Publication Log](#the-publication-log)).

### The Dedupe Rule

**Keep, per merge key, the row with the highest (`_publisher_generation`, `_publisher_position`)**, compared as a pair: generation first, then position. For tables merged from several adapter databases, the key is (`_publisher_source`, merge key).

Two rows of one key can share the highest pair. They then carry identical content, so either can be kept.

### Where Duplicates Come From

All of these are by design, and the dedupe rule removes them all:

1. the first start's export overlapping the new batches published alongside it;
2. every snapshot of the five snapshot tables, which repeats unchanged rows (and the optional reference-table snapshots);
3. repairs re-reading rows that were already published;
4. batch ranges that overlap, for example after a clock step on an adapter host;
5. a new generation publishing the database's content again;
6. consumers re-reading files: a reset checkpoint, a re-created pipe, or a manual load beside an automatic one.

A crash or a restart of the publisher adds none: a file's name is fixed before it's written and never reused.

### For the Five Snapshot Tables

`DeviceStatusInfo2`, `DutyStatusAvailabilities2`, `DiagnosticIds2`, `DefectSeverities2` and `RepairStatuses2` are published as whole-table snapshots, and their `_publisher_position` is the snapshot's run number, which rises with every snapshot. The dedupe rule then keeps each row as of the latest snapshot that held it. If a row ever leaves one of these tables, it isn't in later snapshots, but a table deduplicated by key keeps its last version. To see exactly the latest snapshot, keep only the rows of the highest generation whose `_publisher_position` equals the highest in that generation.

## Merge Keys

| Table | Merge key | Partition key |
|---|---|---|
| `LogRecords2`, `StatusData2`, `FaultData2`, `BinaryData2`, `AuditLogs2` | `id` | `DateTime` |
| `FaultDataLocations2`, `StatusDataLocations2` | `id` (the parent row's id) | `DateTime` |
| `ChargeEvents2` | `id` | `StartTime` |
| `DriverChanges2`, `DutyStatusLogs2`, `DVIRLogs2`, `FuelAndEnergyUsed2`, `ShipmentLogs2` | `id` | `DateTime` |
| `DVIRDefects2`, `DVIRDefectRemarks2` | `id` | `DVIRLogDateTime` |
| `ExceptionEvents2` | `id` | `ActiveFrom` |
| `Trips2` | `DeviceId`, `Start` | `Start` |
| `Devices2`, `Users2`, `Zones2` | `id` | none |
| `Diagnostics2` | `GeotabGUIDString` | none |
| `Groups2`, `Rules2`, `ZoneTypes2` | `GeotabId` | none |
| `DeviceStatusInfo2`, `DutyStatusAvailabilities2`, `DefectSeverities2`, `RepairStatuses2` | `id` | none |
| `DiagnosticIds2` | `GeotabGUIDString`, `GeotabId` | none |

Where the database assigns a table's `id` itself, the merge key is the natural key the adapter matches rows on: `Trips2`'s `id` is database-assigned, so its key is (`DeviceId`, `Start`). The partition key is the column the adapter partitions the table by; the publication log's `key_from` and `key_to` give each file's range of it.

## Deletions

**Deletions are versions, never deletes.** A row deleted in MyGeotab arrives as a new version carrying its table's deletion marker, published as the adapter stores it. Keep it in Silver and filter it out in your queries, or apply it as a delete in your own merge.

| Tables | A row is deleted when |
|---|---|
| `Devices2`, `Diagnostics2`, `Groups2`, `Rules2`, `Users2`, `Zones2`, `ZoneTypes2` | `EntityStatus` = 0 |
| `Trips2` | `DeletedDateTime` is set. From adapter 5.3.0.0, `EntityStatus` is also 0 for a trip deleted from then on; a trip deleted before the upgrade keeps `EntityStatus` 1. **Filter on `DeletedDateTime IS NULL`** to exclude every deleted trip, old and new. |
| `ExceptionEvents2` | `State` is 1 (Invalid) or 2 (Dismissed) |
| `DutyStatusLogs2` | `State` = `'Inactive'` |

The other tables have no deletion marker.

A reference table's deleted row's `RecordLastChangedUtc` is when the adapter detected the deletion. The adapter's own placeholder rows, with negative ids in `Devices2`, `Rules2`, `Users2` and `Zones2`, are always active.

## Rows That Move Between Dates

A row whose partition key changes (a DVIR log whose `DateTime` changes, with its defects and remarks; a driver change whose `DateTime` changes) **keeps its merge key**, and its new version supersedes the old one under the dedupe rule. The two versions carry different dates. `Trips2` is the exception: its merge key includes `Start`, so a trip whose `Start` changes is a different key (see the README's known limits).

So **deduplicate across the whole table, never within a date partition.** A consumer table partitioned by event date that deduplicated per partition would keep the old version under its old date for good. For the same reason, don't partition Silver by event date at small sizes; cluster it by event time instead, as each platform advises (on Databricks: no partitions under 1 TB, liquid clustering).

## Positions Order Versions, Not Time

`_publisher_position` orders the versions of **one row** only. It is not a clock across rows or tables: a row with a higher position wasn't necessarily written later than a row of another table, or even another row of the same table. Questions about time ("what happened between 09:00 and 10:00") use the rows' own columns: the event times (`DateTime`, `Start`, `ActiveFrom`, ...) and the adapter's stamps (`RecordCreationTimeUtc`, `RecordLastChangedUtc`), which stay in the files as data.

The stamps don't order versions either; only the pair does.

## References Between Tables

Most ids that link the tables come from MyGeotab, or are seeded by the adapter, and mean the same in every generation. Two references use ids **the adapter database assigns**, which a clear or a restore can reassign, so they resolve only **within one generation**:

- `FaultData2.DiagnosticId` and `StatusData2.DiagnosticId` join to `DiagnosticIds2.id`, **of the same generation**. `DiagnosticIds2.GeotabGUIDString` then joins to `Diagnostics2.GeotabGUIDString`. `DiagnosticIds2` is published only as a whole-table snapshot, once a day by default (`IntervalMinutes:DiagnosticIds2`), while status and fault data arrive with every cycle: rows that use an id first seen after the latest snapshot reach the lake before the id does, and resolve at the next snapshot. **Join them to `DiagnosticIds2` with a LEFT JOIN**, or an inner join drops them until then.
- `ExceptionEvents2.RuleId` joins to `Rules2.id`, **of the same generation**. `ExceptionEvents2.RuleGeotabId`, new in adapter 5.3.0.0, holds the rule's MyGeotab id, which joins to `Rules2.GeotabId` in any generation.

An exception event written before its rule reached the adapter has a null `RuleId` at first. When the adapter later fills it in, the event is published again with its new `RecordLastChangedUtc`, and the dedupe rule picks the filled-in version.

Other joins worth knowing:

- The location tables join to their parents by `id`: `FaultDataLocations2.id` = `FaultData2.id`, `StatusDataLocations2.id` = `StatusData2.id`. A location row is published once the adapter has filled in its coordinates. Fold them into the parent tables in Silver if you want one table.
- `LogRecords2` has no driver column. To attribute GPS points to a driver, go through `Trips2` or `DriverChanges2` by device and time.

The adapter's [SCHEMA_REFERENCE](../../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md) lists every relationship.

## Values

Values are published as the adapter stores them, with no reshaping (see the SCHEMA_REFERENCE's [Value notes](../SCHEMA_REFERENCE.md#value-notes) and the list below). Silver does the rest.

- **Every time is a UTC instant,** stored in microseconds. The database columns hold UTC without a zone; the publisher reads them as UTC and never converts them through a local time zone.
  - SQL Server's seventh decimal digit (100 ns) is truncated to the microsecond, never rounded.
  - Two PostgreSQL columns, `FaultData2.DateTime` and `FaultDataLocations2.DateTime`, are `timestamp(4)` in the database, so their values from PostgreSQL carry four decimal places, under the same file schema.
  - The adapter uses a few placeholder dates, the earliest 1912-06-23. Open-source Apache Spark 3.5, reading the files directly, can refuse timestamps before 1900 in files it didn't write unless its Parquet read rebase mode is set (`spark.sql.parquet.datetimeRebaseModeInRead` = `CORRECTED`). Set it if any of your data predates 1900.
- **Durations** stay as the adapter stores them: `bigint` ticks (100-nanosecond units) in the `...DurationTicks` columns, and `DeviceStatusInfo2.CurrentStateDuration` as text.
- **JSON** stays text. **NaN** stays NaN. **An empty string** stays empty, not null.
- **Text that isn't valid Unicode,** which only SQL Server's `nvarchar` can hold (half of a surrogate pair), can't be encoded as UTF-8, so the file carries the replacement character U+FFFD in its place. The publisher's log names the file and the column with a warning.
- **uuids** are 36-character lowercase strings with hyphens.

## Generations

A generation is one continuous run of publishing from one adapter database to one destination. Every file name carries its generation and token, and every row `_publisher_generation`.

- A new generation starts at the first publish to a destination; after the adapter's clear script; and after an operator confirms one, when the publisher found the database restored, replaced or repointed. Each `generation_started` event in the publication log gives the `reason`: `first publish`, `reset` or `confirmed`.
- **A new generation publishes the database again.** It snapshots every switched-on unpartitioned table, and exports each partitioned table as the publisher's `InitialExport:From` setting says (all of it, from a date, or none), plus whatever the old generation's stream, repairs and switches hadn't published yet. Its rows outrank every older generation's under the dedupe rule, so they supersede them. Rows dated before the cutoff that the new generation doesn't publish keep their older generation's version in the lake, where an older generation published one, so an id that the old database held and the new one doesn't publish again stays the old row. Rows that an unfinished first-start export or re-export of the old generation hadn't read yet, and that fall before the new cutoff (or all of them, for a table switched off at the start under a date or `None`; under `All`, switching the table on later exports all of it), are in neither generation until the operator re-exports them (a re-export's rows may be in the lake already, from the old generation's stream or first start); the publisher warns of them at the start. Older generations' files stay in the lake, and may hold history the new one lacks (rows the database no longer holds); ingest every generation. To make the lake match a restored or replaced database exactly, the operator sets `InitialExport:From` to `All` before confirming the new generation.
- **Generation numbers keep rising.** A new generation's number is the UTC time it started, as `yyyyMMddHHmmss` (such as `20261009130500`), never below the previous generation's plus one. So a new database writing to the same destination always outranks the old one.
- **One case needs your action.** The number comes from the publisher host's clock. If a destination is **emptied or replaced** and a new database starts publishing there, and the clock that numbered the old generation was running ahead and has since been corrected, the new generation's number could fall below rows your tables still hold from the old one; the dedupe rule would then keep the old rows. **After emptying or replacing a destination, reset the consumer's tables and checkpoints** for it.

## The Publication Log

The publication log is a table the publisher writes like any other, in `<root>/publication_log/`: one file per cycle that published a file or recorded an event. Ingest it into Bronze like a table.

### Columns

| Column | Type | Meaning |
|---|---|---|
| `log_number` | INT64, required | The log file's number. Consecutive at a destination, across generations, so a missing number means a missed log file. Numbers restart at 1 only with a new marker (a new or emptied destination), under a new generation and token. |
| `event_number` | INT32, required | The event's order within the file. |
| `event` | STRING, required | `file`, `export_started`, `export_completed`, `snapshot_completed`, `generation_started` or `gap`. |
| `recorded_utc` | TIMESTAMP, required | When, by the publisher's clock. For information only. |
| `generation` | INT64, required | The generation. |
| `generation_token` | STRING, required | The generation's token. |
| `source` | STRING, required | The MyGeotab database's name. |
| `table_name` | STRING | The table the event concerns (every event but `generation_started`). |
| `kind` | STRING | A file's kind: `stream`, `export`, `snapshot` or `repair`. |
| `schema_version` | INT32 | A file's table output schema version. |
| `file_path` | STRING | A file's path, relative to the root: `<Table>/yyyy/MM/dd/<name>.parquet`. |
| `position_first`, `position_last` | INT64 | A stream file's first and last entry, or a run file's position twice. |
| `row_count` | INT64 | A file's rows, or a gap's. |
| `key_from`, `key_to` | TIMESTAMP | The partition-key range of a partitioned table's file, a gap or an export chunk. "Which files hold rows from March 2025" is one query. |
| `reason` | STRING | Why a generation started, or why a gap exists. |
| `detail` | STRING | JSON, for people. No documented query depends on it. |

### Gaps

A `gap` event is a loss the publisher could see. Its `reason`:

- `purged before publication` and `written without announcement`: rows the publisher re-reads in a repair. Their repair files follow; the event tells you why. A `written without announcement` repair reads the rows' change stamps within 15 minutes either side of the period, and their own dates from a lookback before it to one day after its end; its `detail` lists in `not_guaranteed` what falls outside those bounds (rows keyed before or after them, stamps further out).
- `missing from the adapter database`: rows that were gone when read, such as rows of a partition retired before they were published. They can't be recovered from the adapter database.
- `cleared before publication`: rows the adapter's clear script deleted before they reached the lake.

## Reconciliation and Recovery

File events can be lost and pipes misconfigured, so the publication log, not the storage events, is the record of what was published. Run a reconciliation regularly (daily, say):

1. **Files published but not ingested:** every `file` event whose `file_path` isn't among the files your Bronze tables loaded.
2. **Missing log files:** gaps in `log_number` within a destination.

Each platform guide gives the query in its own SQL: [Databricks](databricks.md#reconciliation), [Snowflake](snowflake.md#reconciliation). To recover:

- **A missed file** is still at the destination (the publisher never deletes one). Load it again: on Databricks, file events' daily full listing picks it up, or append it by hand; on Snowflake, `ALTER PIPE ... REFRESH` (files from the last 7 days) or a manual `COPY INTO`. Loading a file twice is harmless.
- **A lost table** (you dropped or damaged its Bronze or Silver copy): reload it from the destination's files, or ask the publisher's operator for a **re-export** of that table (the README's [Re-exporting Tables on Request](../README.md#re-exporting-tables-on-request)).
- **A gap** of rows missing from the adapter database can't be recovered by the publisher.

## Schema Changes Across Releases

- Each table's output schema version is in every file's footer (`table.schema_version`) and in the log's `schema_version`. It is 1 for every table in this first release.
- Columns are only added, at the end of a table. None is renamed, retyped or dropped within a major version. If the adapter drops a column, the publisher keeps publishing it, as null, until a release documented as breaking.
- The CHANGELOG lists every change to the output. Your step per release: restart Auto Loader so it takes up a new column; in Snowflake, enable schema evolution on the tables or run the `ALTER TABLE ... ADD COLUMN` lines the release adds to `snowflake-create-tables.sql`.

## Retention

The publisher never deletes or rewrites a published file. The lake keeps what the adapter database no longer holds: periods the adapter's partition retirement removed, and rows lost to a clear or a restore. That's often why the lake exists, but it means the lake's retention and compaction are yours to decide. Whatever you delete from the landing folders, leave `_publisher/` alone.
