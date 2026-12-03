# MyGeotab API Adapter Cloud Analytics Publisher - Schema Reference

This file is a concise, query-oriented reference to the two schemas the Cloud Analytics Publisher defines: the **Parquet files** it writes for Databricks and Snowflake, and the **`gcap` database schema** it keeps inside the MyGeotab API Adapter's database. It is designed to be consumed by people and by AI tools and LLMs that write queries against either.

- For architecture, installation, configuration and the downstream setup, see the [README](README.md).
- For what each adapter column means, see the MyGeotab API Adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md). Every published column keeps its database name, so the adapter's descriptions apply unchanged; this file gives only the output types and nullability.
- For the generated Snowflake table definitions, see [`docs/snowflake-create-tables.sql`](docs/snowflake-create-tables.sql). It is generated from the same table declarations that write the files.
- For deployment scripts, see `MyGeotabAPIAdapter.CloudAnalyticsPublisher/Scripts/`.
- **Database schema**: `gcap`, inside the `geotabadapterdb` database, beside the adapter's `public` (PostgreSQL) or `dbo` (SQL Server) schema.
- **Database user**: `geotabpublisher_client`

**Contents**

- [Part 1: The output files](#part-1-the-output-files)
  - [Conventions](#conventions)
  - [Type mapping](#type-mapping)
  - [Value notes](#value-notes)
  - [The publisher columns](#the-publisher-columns)
  - [Table list](#table-list)
  - [Published tables](#published-tables)
  - [The publication log](#the-publication-log)
  - [File footer keys](#file-footer-keys)
  - [File names and folders](#file-names-and-folders)
- [Part 2: The gcap database schema](#part-2-the-gcap-database-schema)
  - [Conventions](#conventions-1)
  - [Object inventory](#object-inventory)
  - [Roles, users and grants](#roles-users-and-grants)
  - [Tables](#tables)
  - [The RetirementHold view: a contract](#the-retirementhold-view-a-contract)
  - [The reset function: a contract](#the-reset-function-a-contract)
  - [Run history growth](#run-history-growth)
  - [Scripts and versions](#scripts-and-versions)

---

## Part 1: The output files

The publisher publishes 29 of the adapter's tables, one folder per table, plus a publication log. Every file is Parquet. Nothing else from the adapter database is published: not `EntityMetadata2`, not the staging, keys, command, system or version tables, and not a column that the table declarations below don't list (for example, one a customer added to an adapter table).

### Conventions

- **Columns:** each file holds the table's own columns, with their database names, which are identical on both engines, in the cumulative scripts' order; then the four [publisher columns](#the-publisher-columns). Consumers match columns by name, so the order is cosmetic, but it is fixed.
- **Nullability:** every adapter column is OPTIONAL in the Parquet schema, and every publisher column is REQUIRED. A later adapter release that relaxes a NOT NULL then changes no file's schema. The per-table lists below still say which columns are never null in the database.
- **One schema whatever the engine:** where PostgreSQL and SQL Server declare a column differently, the wider type and the looser nullability win, so a file's schema never depends on the engine, the install path or the batch. Values can still differ where the engines store them differently (see [Value notes](#value-notes)).
- **Values are published as stored** (see [Value notes](#value-notes)). Durations stay as stored (bigint ticks, and `DeviceStatusInfo2.CurrentStateDuration` as the text the adapter writes), JSON text stays text, NaN stays NaN, and an empty string stays empty, not null. Reshaping belongs downstream.
- **Times are UTC instants,** in whole microseconds, written as `TIMESTAMP(MICROS, isAdjustedToUTC = true)`. The adapter stores UTC without a time zone; the publisher writes the instant it holds and never converts it.
- **Output schema version:** each table carries one, in its files' footers (`table.schema_version`) and in the publication log's `schema_version`. **Every table's version is 1 in this first release**, as is the publication log's. A table's version rises whenever its columns change. Columns are only ever added, at the end; none is renamed, retyped or dropped within a major version, and the CHANGELOG lists every output change.
- **Deletions are versions, never deletes.** A row deleted in MyGeotab arrives as a new version carrying its table's deletion marker, listed per table below. The publisher never deletes or rewrites a published file.

### Type mapping

One rule maps both engines' types into the output types, and each consumer reads them as shown. Snowflake's types assume the file format's `USE_LOGICAL_TYPE = TRUE`.

| PostgreSQL | SQL Server | Parquet (physical, logical) | Databricks reads | Snowflake loads |
|------------|------------|-----------------------------|------------------|-----------------|
| `bigint` | `bigint` | INT64 | BIGINT | NUMBER(38,0) |
| `integer` | `int` | INT32 | INT | NUMBER(38,0) |
| `smallint` | `int` (`DutyStatusLogs2`'s `EventCode`, `EventRecordStatus`, `EventType`) | INT32 | INT | NUMBER(38,0) |
| `smallint` | `smallint` or `tinyint` | INT32, annotated INT(16) | SMALLINT | NUMBER(38,0) |
| `boolean` | `bit` | BOOLEAN | BOOLEAN | BOOLEAN |
| `double precision` | `float` | DOUBLE | DOUBLE | FLOAT |
| `real` | `real` | FLOAT | FLOAT | FLOAT |
| `text`, `varchar` | `nvarchar` | BYTE_ARRAY, annotated STRING (UTF-8) | STRING | VARCHAR |
| `uuid` | `uniqueidentifier` | BYTE_ARRAY, annotated STRING: 36 lowercase, hyphenated characters | STRING | VARCHAR |
| `bytea` | `varbinary(max)` | BYTE_ARRAY, no annotation | BINARY | BINARY |
| `timestamp`, `timestamp(4)` | `datetime2(7)` | INT64, annotated TIMESTAMP(MICROS, isAdjustedToUTC = true) | TIMESTAMP | TIMESTAMP_LTZ |

In the per-table lists, `STRING (uuid)` marks a uuid column and `TIMESTAMP(MICROS, UTC)` a timestamp.

Snowflake keywords among the column names are quoted in the generated SQL: of the adapter's names, only `Trips2.Start` is one, and Snowflake stores it as `"START"`. Unquoted names are stored in upper case, which the pipes' `MATCH_BY_COLUMN_NAME = CASE_INSENSITIVE` matches with the files' names.

Every file is written with Snappy compression, statistics on every column, dictionary encoding and a page index. A row group closes at 1,048,576 rows or about 128 MiB of uncompressed values, whichever comes first.

### Value notes

- **Sentinel dates.** The adapter's six sentinel rows (in `Users2`, three; `Devices2`, `Rules2` and `Zones2`, one each) carry `ActiveFrom` 1912-06-23 and `ActiveTo` 2099-12-31, and `RecordLastChangedUtc` 1912-06-23. They are published like any other row.
- **PostgreSQL's two `timestamp(4)` columns,** `FaultData2.DateTime` and `FaultDataLocations2.DateTime`, keep four decimal places (PostgreSQL rounds them to 100 microseconds as they are stored). Their files have the same schema as SQL Server's, whose `datetime2(7)` values keep six.
- **SQL Server's seventh digit is truncated.** `datetime2(7)` holds 100-nanosecond ticks; the files hold microseconds. The publisher floors each value to a whole microsecond, never rounding past a boundary; a value before 1970 also moves earlier, never later.
- **The location tables' stamp is a whole microsecond on both engines.** From 5.3.0.0 the adapter's location services write `RecordLastChangedUtc` of `FaultDataLocations2` and `StatusDataLocations2` truncated to a whole microsecond, so both engines store, and the files carry, the identical value.
- **An unpaired UTF-16 surrogate becomes U+FFFD.** Only SQL Server's `nvarchar` can hold text that isn't valid Unicode (half of a surrogate pair). UTF-8 can't encode it, so the file carries the replacement character U+FFFD in its place, and the publisher's log names the file and the column with a warning. Text from PostgreSQL is always valid.
- **Zones2.ZoneTypeIds** is NOT NULL on SQL Server and nullable on PostgreSQL; it is OPTIONAL in the files, like every adapter column.
- **References to database-assigned ids resolve within their generation.** `FaultData2.DiagnosticId` and `StatusData2.DiagnosticId` join to the `DiagnosticIds2` rows, and `ExceptionEvents2.RuleId` to the `Rules2` rows, of the same `_publisher_generation`. Every other cross-table id comes from MyGeotab or is seeded. `Trips2.id` is database-assigned too, which is why `Trips2`'s merge key is (`DeviceId`, `Start`).

### The publisher columns

Four columns, REQUIRED, at the end of every data file (not the publication log, which carries its own generation and source).

| Column | Parquet | Databricks | Snowflake | Meaning |
|--------|---------|------------|-----------|---------|
| `_publisher_generation` | INT64 | BIGINT | NUMBER(38,0) | The generation the file was written under. The first starts with the first publish to a destination; a new one starts after the adapter database is cleared, or when an operator confirms one (for example after a restore). Generations only rise. |
| `_publisher_position` | INT64 | BIGINT | NUMBER(38,0) | The ordering column. In a stream file, the id of the last manifest entry of the row's read group; in an export, a repair, or a snapshot of a streamed table, the run's position; in a snapshot table's snapshot, the run number. It orders the versions of one row only, and is not a clock across tables. |
| `_publisher_kind` | STRING | STRING | VARCHAR | `stream`, `export`, `snapshot` or `repair`. |
| `_publisher_source` | STRING | STRING | VARCHAR | The MyGeotab database's name, from `MyGeotabVersionInfo2`. |

They are constant within a file, or nearly so, and cost a few bytes per column chunk.

**The dedupe rule:** keep, per merge key, the row with the highest (`_publisher_generation`, `_publisher_position`). For a table merged from several adapter databases, the key is (`_publisher_source`, merge key). Rows that tie at the top carry identical content. Dedupe across the whole table, never within a date partition: a row whose partition key changed keeps its id, so its newest version may sit under another date. [Consuming the files](docs/consuming-the-files.md#the-dedupe-rule) explains the rule, and the Silver steps of the [Databricks](docs/databricks.md#step-3-silver-tables-with-auto-cdc) and [Snowflake](docs/snowflake.md#step-6-silver-tables) guides apply it.

### Table list

Each table's folder holds its data files; the kinds describe how the adapter writes the table and so how the publisher captures it.

- **Insert-only feed:** partitioned; the adapter inserts each row once and never changes it. Published from the adapter's batches as it commits them (`stream` files).
- **Location:** partitioned; the adapter inserts each row with its parent row, then updates it once its location is interpolated. Published as `stream` files.
- **Merged feed:** partitioned; the adapter inserts or updates rows through a merge procedure, so a row can arrive more than once, each time as a newer version. Published as `stream` files.
- **Reference:** not partitioned; the adapter updates rows in place, and marks a deleted row `EntityStatus` = 0. Published as `stream` files, plus whole-table `snapshot` files (see below), and optionally periodic snapshots too (`ReferenceSnapshotIntervalMinutes`, off by default).
- **Snapshot:** not partitioned and not streamed; each publish is a whole-table `snapshot`, on the table's interval.

Besides its regular files, a table is published whole, or its history is, at the first start, when it is switched back on, and on a re-export request:

- **a partitioned table** gets `export` files: its history, period by period: at the first start as far back as the `InitialExport` settings choose; when it is switched back on, from at least the earliest key it skipped while off; on a re-export request, as far back as the request says;
- **an unpartitioned table** (every reference and snapshot table) gets a whole-table `snapshot` instead. Unpartitioned tables never get `export` files.

Where the publisher finds rows it may have missed, a streamed table also gets `repair` files. The merge key identifies a row across its versions; it is `id` except where the database assigns the id or the adapter matches on another column.

| Table | Kind | Partition key | Merge key | Columns | Schema version |
|-------|------|---------------|-----------|---------|----------------|
| [`LogRecords2`](#logrecords2) | Insert-only feed | `DateTime` | `id` | 8 + 4 | 1 |
| [`StatusData2`](#statusdata2) | Insert-only feed | `DateTime` | `id` | 7 + 4 | 1 |
| [`FaultData2`](#faultdata2) | Insert-only feed | `DateTime` | `id` | 29 + 4 | 1 |
| [`BinaryData2`](#binarydata2) | Insert-only feed | `DateTime` | `id` | 9 + 4 | 1 |
| [`AuditLogs2`](#auditlogs2) | Insert-only feed | `DateTime` | `id` | 8 + 4 | 1 |
| [`FaultDataLocations2`](#faultdatalocations2) | Location | `DateTime` | `id` | 11 + 4 | 1 |
| [`StatusDataLocations2`](#statusdatalocations2) | Location | `DateTime` | `id` | 11 + 4 | 1 |
| [`ChargeEvents2`](#chargeevents2) | Merged feed | `StartTime` | `id` | 22 + 4 | 1 |
| [`DriverChanges2`](#driverchanges2) | Merged feed | `DateTime` | `id` | 8 + 4 | 1 |
| [`DutyStatusLogs2`](#dutystatuslogs2) | Merged feed | `DateTime` | `id` | 34 + 4 | 1 |
| [`DVIRLogs2`](#dvirlogs2) | Merged feed | `DateTime` | `id` | 25 + 4 | 1 |
| [`DVIRDefects2`](#dvirdefects2) | Merged feed | `DVIRLogDateTime` | `id` | 16 + 4 | 1 |
| [`DVIRDefectRemarks2`](#dvirdefectremarks2) | Merged feed | `DVIRLogDateTime` | `id` | 8 + 4 | 1 |
| [`ExceptionEvents2`](#exceptionevents2) | Merged feed | `ActiveFrom` | `id` | 14 + 4 | 1 |
| [`FuelAndEnergyUsed2`](#fuelandenergyused2) | Merged feed | `DateTime` | `id` | 10 + 4 | 1 |
| [`ShipmentLogs2`](#shipmentlogs2) | Merged feed | `DateTime` | `id` | 12 + 4 | 1 |
| [`Trips2`](#trips2) | Merged feed | `Start` | `DeviceId`, `Start` | 34 + 4 | 1 |
| [`Devices2`](#devices2) | Reference | none | `id` | 18 + 4 | 1 |
| [`Diagnostics2`](#diagnostics2) | Reference | none | `GeotabGUIDString` | 15 + 4 | 1 |
| [`Groups2`](#groups2) | Reference | none | `GeotabId` | 9 + 4 | 1 |
| [`Rules2`](#rules2) | Reference | none | `GeotabId` | 12 + 4 | 1 |
| [`Users2`](#users2) | Reference | none | `id` | 15 + 4 | 1 |
| [`Zones2`](#zones2) | Reference | none | `id` | 17 + 4 | 1 |
| [`ZoneTypes2`](#zonetypes2) | Reference | none | `GeotabId` | 6 + 4 | 1 |
| [`DeviceStatusInfo2`](#devicestatusinfo2) | Snapshot | none | `id` | 14 + 4 | 1 |
| [`DutyStatusAvailabilities2`](#dutystatusavailabilities2) | Snapshot | none | `id` | 20 + 4 | 1 |
| [`DiagnosticIds2`](#diagnosticids2) | Snapshot | none | `GeotabGUIDString`, `GeotabId` | 6 + 4 | 1 |
| [`DefectSeverities2`](#defectseverities2) | Snapshot | none | `id` | 2 + 4 | 1 |
| [`RepairStatuses2`](#repairstatuses2) | Snapshot | none | `id` | 2 + 4 | 1 |

### Published tables

One section per table, in the order above. The columns are numbered in file order. "Never null in the database" is **Yes** where both engines declare the column NOT NULL; every adapter column is still OPTIONAL in the files. The PostgreSQL and SQL Server columns give the database types the Parquet type comes from.

#### LogRecords2

Insert-only feed table: partitioned; the adapter inserts each row once and never changes it. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#logrecords2).

- **Output schema version:** 1
- **Partition key:** `DateTime`
- **Merge key (dedupe key):** `id`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `DateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 4 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 5 | `Latitude` | DOUBLE | DOUBLE | FLOAT | double precision | float | Yes |
| 6 | `Longitude` | DOUBLE | DOUBLE | FLOAT | double precision | float | Yes |
| 7 | `Speed` | FLOAT | FLOAT | FLOAT | real | real | Yes |
| 8 | `RecordCreationTimeUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 9 to 12.

[Back to the table list](#table-list)

#### StatusData2

Insert-only feed table: partitioned; the adapter inserts each row once and never changes it. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#statusdata2).

- **Output schema version:** 1
- **Partition key:** `DateTime`
- **Merge key (dedupe key):** `id`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `Data` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 4 | `DateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 5 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 6 | `DiagnosticId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 7 | `RecordCreationTimeUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 8 to 11.

[Back to the table list](#table-list)

#### FaultData2

Insert-only feed table: partitioned; the adapter inserts each row once and never changes it. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#faultdata2).

- **Output schema version:** 1
- **Partition key:** `DateTime`
- **Merge key (dedupe key):** `id`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `AmberWarningLamp` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 4 | `ClassCode` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 5 | `ControllerId` | STRING | STRING | VARCHAR | varchar(100) | nvarchar(100) | Yes |
| 6 | `ControllerName` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 7 | `Count` | INT32 | INT | NUMBER(38,0) | integer | int | Yes |
| 8 | `DateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp(4) | datetime2(7) | Yes |
| 9 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 10 | `DiagnosticId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 11 | `DismissDateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 12 | `DismissUserId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 13 | `FailureModeCode` | INT32 | INT | NUMBER(38,0) | integer | int | No |
| 14 | `FailureModeId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 15 | `FailureModeName` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 16 | `FaultLampState` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 17 | `FaultState` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 18 | `MalfunctionLamp` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 19 | `ProtectWarningLamp` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 20 | `RedStopLamp` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 21 | `Severity` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 22 | `SourceAddress` | INT32 | INT | NUMBER(38,0) | integer | int | No |
| 23 | `RecordCreationTimeUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 24 | `EffectOnComponent` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 25 | `FaultDescription` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 26 | `FlashCodeId` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 27 | `FlashCodeName` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 28 | `Recommendation` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 29 | `RiskOfBreakdown` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |

Then the four [publisher columns](#the-publisher-columns), numbered 30 to 33.

[Back to the table list](#table-list)

#### BinaryData2

Insert-only feed table: partitioned; the adapter inserts each row once and never changes it. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#binarydata2).

- **Output schema version:** 1
- **Partition key:** `DateTime`
- **Merge key (dedupe key):** `id`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | STRING (uuid) | STRING | VARCHAR | uuid | uniqueidentifier | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `BinaryType` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 4 | `ControllerId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 5 | `Data` | BYTE_ARRAY | BINARY | BINARY | bytea | varbinary(max) | Yes |
| 6 | `DateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 7 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 8 | `Version` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 9 | `RecordCreationTimeUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 10 to 13.

[Back to the table list](#table-list)

#### AuditLogs2

Insert-only feed table: partitioned; the adapter inserts each row once and never changes it. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#auditlogs2).

- **Output schema version:** 1
- **Partition key:** `DateTime`
- **Merge key (dedupe key):** `id`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | STRING (uuid) | STRING | VARCHAR | uuid | uniqueidentifier | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `Comment` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 4 | `DateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 5 | `Name` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 6 | `UserName` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 7 | `Version` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 8 | `RecordCreationTimeUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 9 to 12.

[Back to the table list](#table-list)

#### FaultDataLocations2

Location table: partitioned; the adapter inserts each row with its parent row, then updates it once the location is interpolated. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#faultdatalocations2).

- **Output schema version:** 1
- **Partition key:** `DateTime`
- **Merge key (dedupe key):** `id`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 3 | `DateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp(4) | datetime2(7) | Yes |
| 4 | `Latitude` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 5 | `Longitude` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 6 | `Speed` | FLOAT | FLOAT | FLOAT | real | real | No |
| 7 | `Bearing` | FLOAT | FLOAT | FLOAT | real | real | No |
| 8 | `Direction` | STRING | STRING | VARCHAR | varchar(3) | nvarchar(3) | No |
| 9 | `LongLatProcessed` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | Yes |
| 10 | `LongLatReason` | INT32, INT(16) | SMALLINT | NUMBER(38,0) | smallint | tinyint | No |
| 11 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 12 to 15.

[Back to the table list](#table-list)

#### StatusDataLocations2

Location table: partitioned; the adapter inserts each row with its parent row, then updates it once the location is interpolated. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#statusdatalocations2).

- **Output schema version:** 1
- **Partition key:** `DateTime`
- **Merge key (dedupe key):** `id`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 3 | `DateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 4 | `Latitude` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 5 | `Longitude` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 6 | `Speed` | FLOAT | FLOAT | FLOAT | real | real | No |
| 7 | `Bearing` | FLOAT | FLOAT | FLOAT | real | real | No |
| 8 | `Direction` | STRING | STRING | VARCHAR | varchar(3) | nvarchar(3) | No |
| 9 | `LongLatProcessed` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | Yes |
| 10 | `LongLatReason` | INT32, INT(16) | SMALLINT | NUMBER(38,0) | smallint | tinyint | No |
| 11 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 12 to 15.

[Back to the table list](#table-list)

#### ChargeEvents2

Merged feed table: partitioned; the adapter inserts or updates rows through its merge procedure. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#chargeevents2).

- **Output schema version:** 1
- **Partition key:** `StartTime`
- **Merge key (dedupe key):** `id`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | STRING (uuid) | STRING | VARCHAR | uuid | uniqueidentifier | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `ChargeIsEstimated` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | Yes |
| 4 | `ChargeType` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 5 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 6 | `DurationTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 7 | `EndStateOfCharge` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 8 | `EnergyConsumedKwh` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 9 | `EnergyUsedSinceLastChargeKwh` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 10 | `Latitude` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 11 | `Longitude` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 12 | `MaxACVoltage` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 13 | `MeasuredBatteryEnergyInKwh` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 14 | `MeasuredBatteryEnergyOutKwh` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 15 | `MeasuredOnBoardChargerEnergyInKwh` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 16 | `MeasuredOnBoardChargerEnergyOutKwh` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 17 | `PeakPowerKw` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 18 | `StartStateOfCharge` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 19 | `StartTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 20 | `TripStop` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 21 | `Version` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 22 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 23 to 26.

[Back to the table list](#table-list)

#### DriverChanges2

Merged feed table: partitioned; the adapter inserts or updates rows through its merge procedure. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#driverchanges2).

- **Output schema version:** 1
- **Partition key:** `DateTime`
- **Merge key (dedupe key):** `id`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | STRING (uuid) | STRING | VARCHAR | uuid | uniqueidentifier | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `DateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 4 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 5 | `DriverId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 6 | `Type` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 7 | `Version` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 8 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 9 to 12.

[Back to the table list](#table-list)

#### DutyStatusLogs2

Merged feed table: partitioned; the adapter inserts or updates rows through its merge procedure. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#dutystatuslogs2).

- **Output schema version:** 1
- **Partition key:** `DateTime`
- **Merge key (dedupe key):** `id`
- **Deletion marker:** `State` = `'Inactive'`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | STRING (uuid) | STRING | VARCHAR | uuid | uniqueidentifier | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `Annotations` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 4 | `CoDrivers` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 5 | `DateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 6 | `DeferralMinutes` | INT32 | INT | NUMBER(38,0) | integer | int | No |
| 7 | `DeferralStatus` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 8 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 9 | `DistanceSinceValidCoordinates` | FLOAT | FLOAT | FLOAT | real | real | No |
| 10 | `DriverId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 11 | `EditDateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 12 | `EditRequestedByUserId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 13 | `EngineHours` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 14 | `EventCheckSum` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 15 | `EventCode` | INT32 | INT | NUMBER(38,0) | smallint | int | No |
| 16 | `EventRecordStatus` | INT32 | INT | NUMBER(38,0) | smallint | int | No |
| 17 | `EventType` | INT32 | INT | NUMBER(38,0) | smallint | int | No |
| 18 | `IsHidden` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 19 | `IsIgnored` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 20 | `IsTransitioning` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 21 | `Location` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 22 | `LocationX` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 23 | `LocationY` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 24 | `Malfunction` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 25 | `Odometer` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 26 | `Origin` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 27 | `ParentId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 28 | `Sequence` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 29 | `State` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 30 | `Status` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 31 | `UserHosRuleSet` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 32 | `VerifyDateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 33 | `Version` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 34 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 35 to 38.

[Back to the table list](#table-list)

#### DVIRLogs2

Merged feed table: partitioned; the adapter inserts or updates rows through its merge procedure. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#dvirlogs2).

- **Output schema version:** 1
- **Partition key:** `DateTime`
- **Merge key (dedupe key):** `id`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | STRING (uuid) | STRING | VARCHAR | uuid | uniqueidentifier | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `AuthorityAddress` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 4 | `AuthorityName` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 5 | `CertifiedByUserId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 6 | `CertifiedDate` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 7 | `CertifyRemark` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 8 | `DateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 9 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 10 | `DriverId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 11 | `DriverRemark` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 12 | `DurationTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 13 | `EngineHours` | FLOAT | FLOAT | FLOAT | real | real | No |
| 14 | `IsSafeToOperate` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 15 | `LoadHeight` | FLOAT | FLOAT | FLOAT | real | real | No |
| 16 | `LoadWidth` | FLOAT | FLOAT | FLOAT | real | real | No |
| 17 | `LocationLatitude` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 18 | `LocationLongitude` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 19 | `LogType` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 20 | `Odometer` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 21 | `RepairDate` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 22 | `RepairedByUserId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 23 | `RepairRemark` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 24 | `Version` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 25 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 26 to 29.

[Back to the table list](#table-list)

#### DVIRDefects2

Merged feed table: partitioned; the adapter inserts or updates rows through its merge procedure. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#dvirdefects2).

- **Output schema version:** 1
- **Partition key:** `DVIRLogDateTime`
- **Merge key (dedupe key):** `id`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | STRING (uuid) | STRING | VARCHAR | uuid | uniqueidentifier | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `DVIRLogId` | STRING (uuid) | STRING | VARCHAR | uuid | uniqueidentifier | Yes |
| 4 | `DVIRLogDateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 5 | `DefectListAssetType` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 6 | `DefectListId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 7 | `DefectListName` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 8 | `PartId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 9 | `PartName` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 10 | `DefectId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 11 | `DefectName` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 12 | `DefectSeverityId` | INT32, INT(16) | SMALLINT | NUMBER(38,0) | smallint | smallint | No |
| 13 | `RepairDateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 14 | `RepairStatusId` | INT32, INT(16) | SMALLINT | NUMBER(38,0) | smallint | smallint | No |
| 15 | `RepairUserId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 16 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 17 to 20.

[Back to the table list](#table-list)

#### DVIRDefectRemarks2

Merged feed table: partitioned; the adapter inserts or updates rows through its merge procedure. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#dvirdefectremarks2).

- **Output schema version:** 1
- **Partition key:** `DVIRLogDateTime`
- **Merge key (dedupe key):** `id`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | STRING (uuid) | STRING | VARCHAR | uuid | uniqueidentifier | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `DVIRDefectId` | STRING (uuid) | STRING | VARCHAR | uuid | uniqueidentifier | Yes |
| 4 | `DVIRLogDateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 5 | `DateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 6 | `Remark` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 7 | `RemarkUserId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 8 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 9 to 12.

[Back to the table list](#table-list)

#### ExceptionEvents2

Merged feed table: partitioned; the adapter inserts or updates rows through its merge procedure. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#exceptionevents2).

- **Output schema version:** 1
- **Partition key:** `ActiveFrom`
- **Merge key (dedupe key):** `id`
- **Deletion marker:** `State` 1 (Invalid) or 2 (Dismissed)

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | STRING (uuid) | STRING | VARCHAR | uuid | uniqueidentifier | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `ActiveFrom` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 4 | `ActiveTo` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 5 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 6 | `Distance` | FLOAT | FLOAT | FLOAT | real | real | No |
| 7 | `DriverId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 8 | `DurationTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 9 | `LastModifiedDateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 10 | `RuleId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 11 | `State` | INT32 | INT | NUMBER(38,0) | integer | int | No |
| 12 | `Version` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 13 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 14 | `RuleGeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |

Then the four [publisher columns](#the-publisher-columns), numbered 15 to 18.

[Back to the table list](#table-list)

#### FuelAndEnergyUsed2

Merged feed table: partitioned; the adapter inserts or updates rows through its merge procedure. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#fuelandenergyused2).

- **Output schema version:** 1
- **Partition key:** `DateTime`
- **Merge key (dedupe key):** `id`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | STRING (uuid) | STRING | VARCHAR | uuid | uniqueidentifier | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `DateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 4 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 5 | `TotalEnergyUsedKwh` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 6 | `TotalFuelUsed` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 7 | `TotalIdlingEnergyUsedKwh` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 8 | `TotalIdlingFuelUsedL` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 9 | `Version` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 10 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 11 to 14.

[Back to the table list](#table-list)

#### ShipmentLogs2

Merged feed table: partitioned; the adapter inserts or updates rows through its merge procedure. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#shipmentlogs2).

- **Output schema version:** 1
- **Partition key:** `DateTime`
- **Merge key (dedupe key):** `id`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | STRING (uuid) | STRING | VARCHAR | uuid | uniqueidentifier | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `ActiveFrom` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 4 | `ActiveTo` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 5 | `Commodity` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 6 | `DateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 7 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 8 | `DocumentNumber` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 9 | `DriverId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 10 | `ShipperName` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 11 | `Version` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 12 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 13 to 16.

[Back to the table list](#table-list)

#### Trips2

Merged feed table: partitioned; the adapter inserts or updates rows through its merge procedure. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#trips2).

- **Output schema version:** 1
- **Partition key:** `Start`
- **Merge key (dedupe key):** `DeviceId`, `Start`
- **Deletion marker:** `DeletedDateTime` set. From 5.3.0.0 the adapter also sets `EntityStatus` to 0, but a trip deleted before the upgrade keeps 1, so test `DeletedDateTime`

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `AfterHoursDistance` | FLOAT | FLOAT | FLOAT | real | real | No |
| 4 | `AfterHoursDrivingDurationTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 5 | `AfterHoursEnd` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 6 | `AfterHoursStart` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 7 | `AfterHoursStopDurationTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 8 | `AverageSpeed` | FLOAT | FLOAT | FLOAT | real | real | No |
| 9 | `DeletedDateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 10 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 11 | `Distance` | FLOAT | FLOAT | FLOAT | real | real | Yes |
| 12 | `DriverId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 13 | `DrivingDurationTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 14 | `IdlingDurationTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 15 | `MaximumSpeed` | FLOAT | FLOAT | FLOAT | real | real | No |
| 16 | `NextTripStart` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 17 | `SpeedRange1` | INT32 | INT | NUMBER(38,0) | integer | int | No |
| 18 | `SpeedRange1DurationTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 19 | `SpeedRange2` | INT32 | INT | NUMBER(38,0) | integer | int | No |
| 20 | `SpeedRange2DurationTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 21 | `SpeedRange3` | INT32 | INT | NUMBER(38,0) | integer | int | No |
| 22 | `SpeedRange3DurationTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 23 | `Start` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 24 | `Stop` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 25 | `StopDurationTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 26 | `StopPointX` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 27 | `StopPointY` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 28 | `WorkDistance` | FLOAT | FLOAT | FLOAT | real | real | No |
| 29 | `WorkDrivingDurationTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 30 | `WorkStopDurationTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 31 | `EntityStatus` | INT32 | INT | NUMBER(38,0) | integer | int | Yes |
| 32 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 33 | `EngineHours` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 34 | `Odometer` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |

Then the four [publisher columns](#the-publisher-columns), numbered 35 to 38.

[Back to the table list](#table-list)

#### Devices2

Reference table: not partitioned; the adapter updates rows in place. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#devices2).

- **Output schema version:** 1
- **Partition key:** none (not partitioned)
- **Merge key (dedupe key):** `id`
- **Deletion marker:** `EntityStatus` = 0

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `ActiveFrom` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 4 | `ActiveTo` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 5 | `Comment` | STRING | STRING | VARCHAR | varchar(1024) | nvarchar(1024) | No |
| 6 | `DeviceType` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 7 | `Groups` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 8 | `LicensePlate` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 9 | `LicenseState` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 10 | `Name` | STRING | STRING | VARCHAR | varchar(100) | nvarchar(100) | Yes |
| 11 | `ProductId` | INT32 | INT | NUMBER(38,0) | integer | int | No |
| 12 | `SerialNumber` | STRING | STRING | VARCHAR | varchar(12) | nvarchar(12) | No |
| 13 | `VIN` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 14 | `EntityStatus` | INT32 | INT | NUMBER(38,0) | integer | int | Yes |
| 15 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 16 | `TmpTrailerGeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 17 | `TmpTrailerId` | STRING (uuid) | STRING | VARCHAR | uuid | uniqueidentifier | No |
| 18 | `CustomProperties` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |

Then the four [publisher columns](#the-publisher-columns), numbered 19 to 22.

[Back to the table list](#table-list)

#### Diagnostics2

Reference table: not partitioned; the adapter updates rows in place. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#diagnostics2).

- **Output schema version:** 1
- **Partition key:** none (not partitioned)
- **Merge key (dedupe key):** `GeotabGUIDString`
- **Deletion marker:** `EntityStatus` = 0

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(100) | nvarchar(100) | Yes |
| 3 | `GeotabGUIDString` | STRING | STRING | VARCHAR | varchar(100) | nvarchar(100) | Yes |
| 4 | `HasShimId` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | Yes |
| 5 | `FormerShimGeotabGUIDString` | STRING | STRING | VARCHAR | varchar(100) | nvarchar(100) | No |
| 6 | `ControllerId` | STRING | STRING | VARCHAR | varchar(100) | nvarchar(100) | No |
| 7 | `DiagnosticCode` | INT32 | INT | NUMBER(38,0) | integer | int | No |
| 8 | `DiagnosticName` | STRING | STRING | VARCHAR | text | nvarchar(max) | Yes |
| 9 | `DiagnosticSourceId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 10 | `DiagnosticSourceName` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | Yes |
| 11 | `DiagnosticUnitOfMeasureId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 12 | `DiagnosticUnitOfMeasureName` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | Yes |
| 13 | `OBD2DTC` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 14 | `EntityStatus` | INT32 | INT | NUMBER(38,0) | integer | int | Yes |
| 15 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 16 to 19.

[Back to the table list](#table-list)

#### Groups2

Reference table: not partitioned; the adapter updates rows in place. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#groups2).

- **Output schema version:** 1
- **Partition key:** none (not partitioned)
- **Merge key (dedupe key):** `GeotabId`
- **Deletion marker:** `EntityStatus` = 0

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `Children` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 4 | `Color` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 5 | `Comments` | STRING | STRING | VARCHAR | varchar(1024) | nvarchar(1024) | No |
| 6 | `Name` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 7 | `Reference` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 8 | `EntityStatus` | INT32 | INT | NUMBER(38,0) | integer | int | Yes |
| 9 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 10 to 13.

[Back to the table list](#table-list)

#### Rules2

Reference table: not partitioned; the adapter updates rows in place. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#rules2).

- **Output schema version:** 1
- **Partition key:** none (not partitioned)
- **Merge key (dedupe key):** `GeotabId`
- **Deletion marker:** `EntityStatus` = 0

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `ActiveFrom` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 4 | `ActiveTo` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 5 | `BaseType` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 6 | `Comment` | STRING | STRING | VARCHAR | varchar | nvarchar(max) | No |
| 7 | `Condition` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 8 | `Groups` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 9 | `Name` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 10 | `Version` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 11 | `EntityStatus` | INT32 | INT | NUMBER(38,0) | integer | int | Yes |
| 12 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 13 to 16.

[Back to the table list](#table-list)

#### Users2

Reference table: not partitioned; the adapter updates rows in place. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#users2).

- **Output schema version:** 1
- **Partition key:** none (not partitioned)
- **Merge key (dedupe key):** `id`
- **Deletion marker:** `EntityStatus` = 0

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `ActiveFrom` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 4 | `ActiveTo` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 5 | `CompanyGroups` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 6 | `EmployeeNo` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |
| 7 | `FirstName` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 8 | `HosRuleSet` | STRING | STRING | VARCHAR | varchar | nvarchar(max) | No |
| 9 | `IsDriver` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | Yes |
| 10 | `LastAccessDate` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 11 | `LastName` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 12 | `Name` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | Yes |
| 13 | `EntityStatus` | INT32 | INT | NUMBER(38,0) | integer | int | Yes |
| 14 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 15 | `Designation` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | No |

Then the four [publisher columns](#the-publisher-columns), numbered 16 to 19.

[Back to the table list](#table-list)

#### Zones2

Reference table: not partitioned; the adapter updates rows in place. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#zones2).

- **Output schema version:** 1
- **Partition key:** none (not partitioned)
- **Merge key (dedupe key):** `id`
- **Deletion marker:** `EntityStatus` = 0

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(100) | nvarchar(100) | Yes |
| 3 | `ActiveFrom` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 4 | `ActiveTo` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | No |
| 5 | `CentroidLatitude` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 6 | `CentroidLongitude` | DOUBLE | DOUBLE | FLOAT | double precision | float | No |
| 7 | `Comment` | STRING | STRING | VARCHAR | varchar(500) | nvarchar(500) | No |
| 8 | `Displayed` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 9 | `ExternalReference` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 10 | `Groups` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 11 | `MustIdentifyStops` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 12 | `Name` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | Yes |
| 13 | `Points` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 14 | `ZoneTypeIds` | STRING | STRING | VARCHAR | text | nvarchar(max) | SQL Server only |
| 15 | `Version` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 16 | `EntityStatus` | INT32 | INT | NUMBER(38,0) | integer | int | Yes |
| 17 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 18 to 21.

[Back to the table list](#table-list)

#### ZoneTypes2

Reference table: not partitioned; the adapter updates rows in place. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#zonetypes2).

- **Output schema version:** 1
- **Partition key:** none (not partitioned)
- **Merge key (dedupe key):** `GeotabId`
- **Deletion marker:** `EntityStatus` = 0

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(100) | nvarchar(100) | Yes |
| 3 | `Comment` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | No |
| 4 | `Name` | STRING | STRING | VARCHAR | varchar(255) | nvarchar(255) | Yes |
| 5 | `EntityStatus` | INT32 | INT | NUMBER(38,0) | integer | int | Yes |
| 6 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 7 to 10.

[Back to the table list](#table-list)

#### DeviceStatusInfo2

Snapshot table: not partitioned and not streamed; published as a whole-table snapshot on an interval. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#devicestatusinfo2).

- **Output schema version:** 1
- **Partition key:** none (not partitioned)
- **Merge key (dedupe key):** `id`
- **Default snapshot interval:** 60 minutes

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `Bearing` | DOUBLE | DOUBLE | FLOAT | double precision | float | Yes |
| 4 | `CurrentStateDuration` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 5 | `DateTime` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |
| 6 | `DeviceId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 7 | `DriverId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 8 | `IsDeviceCommunicating` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | Yes |
| 9 | `IsDriving` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | Yes |
| 10 | `IsHistoricLastDriver` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | Yes |
| 11 | `Latitude` | DOUBLE | DOUBLE | FLOAT | double precision | float | Yes |
| 12 | `Longitude` | DOUBLE | DOUBLE | FLOAT | double precision | float | Yes |
| 13 | `Speed` | FLOAT | FLOAT | FLOAT | real | real | Yes |
| 14 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 15 to 18.

[Back to the table list](#table-list)

#### DutyStatusAvailabilities2

Snapshot table: not partitioned and not streamed; published as a whole-table snapshot on an interval. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#dutystatusavailabilities2).

- **Output schema version:** 1
- **Partition key:** none (not partitioned)
- **Merge key (dedupe key):** `id`
- **Default snapshot interval:** 60 minutes

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `GeotabId` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |
| 3 | `DriverId` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 4 | `CycleAvailabilities` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 5 | `CycleDrivingTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 6 | `CycleTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 7 | `CycleRestTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 8 | `DrivingBreakDurationTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 9 | `DrivingTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 10 | `DutyTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 11 | `DutySinceCycleRestTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 12 | `Is16HourExemptionAvailable` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 13 | `IsAdverseDrivingApplied` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 14 | `IsAdverseDrivingExemptionAvailable` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 15 | `IsOffDutyDeferralExemptionAvailable` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 16 | `IsRailroadExemptionAvailable` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | No |
| 17 | `Recap` | STRING | STRING | VARCHAR | text | nvarchar(max) | No |
| 18 | `RestTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 19 | `WorkdayTicks` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | No |
| 20 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 21 to 24.

[Back to the table list](#table-list)

#### DiagnosticIds2

Snapshot table: not partitioned and not streamed; published as a whole-table snapshot on an interval. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#diagnosticids2).

- **Output schema version:** 1
- **Partition key:** none (not partitioned)
- **Merge key (dedupe key):** `GeotabGUIDString`, `GeotabId`
- **Default snapshot interval:** 1,440 minutes

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT64 | BIGINT | NUMBER(38,0) | bigint | bigint | Yes |
| 2 | `GeotabGUIDString` | STRING | STRING | VARCHAR | varchar(100) | nvarchar(100) | Yes |
| 3 | `GeotabId` | STRING | STRING | VARCHAR | varchar(100) | nvarchar(100) | Yes |
| 4 | `HasShimId` | BOOLEAN | BOOLEAN | BOOLEAN | boolean | bit | Yes |
| 5 | `FormerShimGeotabGUIDString` | STRING | STRING | VARCHAR | varchar(100) | nvarchar(100) | No |
| 6 | `RecordLastChangedUtc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | timestamp | datetime2(7) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 7 to 10.

[Back to the table list](#table-list)

#### DefectSeverities2

Snapshot table: not partitioned and not streamed; published as a whole-table snapshot on an interval. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#defectseverities2).

- **Output schema version:** 1
- **Partition key:** none (not partitioned)
- **Merge key (dedupe key):** `id`
- **Default snapshot interval:** 10,080 minutes

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT32, INT(16) | SMALLINT | NUMBER(38,0) | smallint | smallint | Yes |
| 2 | `Name` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 3 to 6.

[Back to the table list](#table-list)

#### RepairStatuses2

Snapshot table: not partitioned and not streamed; published as a whole-table snapshot on an interval. Column meanings: the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md#repairstatuses2).

- **Output schema version:** 1
- **Partition key:** none (not partitioned)
- **Merge key (dedupe key):** `id`
- **Default snapshot interval:** 10,080 minutes

| # | Column | Parquet | Databricks | Snowflake | PostgreSQL | SQL Server | Never null in the database |
|---|--------|---------|------------|-----------|------------|------------|----------------------------|
| 1 | `id` | INT32, INT(16) | SMALLINT | NUMBER(38,0) | smallint | smallint | Yes |
| 2 | `Name` | STRING | STRING | VARCHAR | varchar(50) | nvarchar(50) | Yes |

Then the four [publisher columns](#the-publisher-columns), numbered 3 to 6.

[Back to the table list](#table-list)

### The publication log

A table the publisher writes like any other, in its own folder, `publication_log/`, with no leading `_`, so consumers ingest it with the same setup as a data table. The publisher writes one log file per cycle that publishes a file or records an event. The log is the record of what was published: file notifications can be lost and pipes misconfigured, so a regular reconciliation compares the files a consumer ingested with the log's `file` events: see [Reconciliation and Recovery](docs/consuming-the-files.md#reconciliation-and-recovery), and the queries in the [Databricks](docs/databricks.md#reconciliation) and [Snowflake](docs/snowflake.md#reconciliation) guides.

- **Output schema version:** 1
- **Columns:** snake_case. It has no `_publisher_` columns: it carries its own generation and source.
- **Log numbers** are consecutive across generations for a destination, so a missing log file shows as a gap in `log_number`. They start again at 1 only with a new destination marker, under a new generation and token.

| # | Column | Parquet | Databricks | Snowflake | Repetition | Meaning |
|---|--------|---------|------------|-----------|------------|---------|
| 1 | `log_number` | INT64 | BIGINT | NUMBER(38,0) | REQUIRED | The log file's number. |
| 2 | `event_number` | INT32 | INT | NUMBER(38,0) | REQUIRED | The event's order within the file, from 1. |
| 3 | `event` | STRING | STRING | VARCHAR | REQUIRED | What happened: see the events below. |
| 4 | `recorded_utc` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | REQUIRED | When, by the publisher's clock. For information only. |
| 5 | `generation` | INT64 | BIGINT | NUMBER(38,0) | REQUIRED | The generation the log file was written under. |
| 6 | `generation_token` | STRING | STRING | VARCHAR | REQUIRED | That generation's token: 12 lowercase hexadecimal characters. |
| 7 | `source` | STRING | STRING | VARCHAR | REQUIRED | The MyGeotab database's name, as in `_publisher_source`. |
| 8 | `table_name` | STRING | STRING | VARCHAR | OPTIONAL | The table the event concerns; set on every event but `generation_started`. |
| 9 | `kind` | STRING | STRING | VARCHAR | OPTIONAL | A published file's kind (`stream`, `export`, `snapshot`, `repair`), or a run's. |
| 10 | `schema_version` | INT32 | INT | NUMBER(38,0) | OPTIONAL | A published file's table output schema version. |
| 11 | `file_path` | STRING | STRING | VARCHAR | OPTIONAL | A published file's path, relative to the destination's root. |
| 12 | `position_first` | INT64 | BIGINT | NUMBER(38,0) | OPTIONAL | A stream file's first manifest entry, or a run's position (its `_publisher_position`). |
| 13 | `position_last` | INT64 | BIGINT | NUMBER(38,0) | OPTIONAL | A stream file's last manifest entry, or the run's position again. |
| 14 | `row_count` | INT64 | BIGINT | NUMBER(38,0) | OPTIONAL | A published file's rows, a completed run's rows, or a gap's missing rows. |
| 15 | `key_from` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | OPTIONAL | The start of the partition-key range: of a partitioned table's data file, of a gap, or of an export chunk. |
| 16 | `key_to` | TIMESTAMP(MICROS, UTC) | TIMESTAMP | TIMESTAMP_LTZ | OPTIONAL | The end of that range. |
| 17 | `reason` | STRING | STRING | VARCHAR | OPTIONAL | Why a generation started or a gap exists. |
| 18 | `detail` | STRING | STRING | VARCHAR | OPTIONAL | JSON, for people. No documented query depends on it, and its content may change. |

`key_from` and `key_to` are either both set or both null. With them, "which files hold rows from March 2025" is one query on the log.

**Events**

| `event` | Recorded when | Columns set besides the required ones |
|---------|---------------|---------------------------------------|
| `file` | A data file is published. | `table_name`, `kind`, `schema_version`, `file_path`, `position_first`, `position_last`, `row_count`; `key_from` and `key_to` for a partitioned table. |
| `export_started` | An export run starts. | `table_name`, `kind` (`export`), `position_first`, `position_last` (the run's position), `detail`. |
| `export_completed` | An export run completes. | As `export_started`, plus `row_count`. |
| `snapshot_completed` | A snapshot run completes. | `table_name`, `kind` (`snapshot`), `position_first`, `position_last`, `row_count`, `detail`. |
| `generation_started` | A generation starts; the first log file of each generation records it. | `reason`: `first publish`, `reset` (after the adapter database was cleared) or `confirmed` (an operator confirmed a new generation). |
| `gap` | Rows the publisher couldn't publish, or may have missed and will repair. | `table_name`, `reason`, and, where known, `position_first`, `position_last`, `row_count`, `key_from`, `key_to`, `detail`. |

The `gap` reasons:

| `reason` | Meaning |
|----------|---------|
| `missing from the adapter database` | A batch's rows were no longer all in the adapter database when the publisher read them (`row_count` is the shortfall; `detail` gives `expected` and `read`). |
| `purged before publication` | The adapter's safety net purged batches from the manifest before the publisher read them; a repair run republishes their range. |
| `written without announcement` | The adapter wrote with publishing switched off, so its batches aren't in the manifest; a repair run republishes the range. |
| `cleared before publication` | A file of a cycle left pending by a crash or a stop was dropped: the adapter database was cleared before the file was written, and no intact local copy remained to write. |

What the publisher does about each reason is in the README's [Gaps](README.md#gaps), under Monitoring; the messages that go with them are in its [Troubleshooting Guide](README.md#7-troubleshooting-guide), and holds and overrides on retired partitions in [Partition Retirement](README.md#partition-retirement).

### File footer keys

Every file carries key-value metadata in its Parquet footer, so a file copied away from its folder and its log can still be identified. It holds no connection details. Numbers are written in the invariant culture.

| Key | Data files | Log files | Value |
|-----|------------|-----------|-------|
| `publisher.version` | Yes | Yes | The publisher's version, for example `5.3.0.0`. |
| `publisher.layout_version` | Yes | Yes | The destination layout's version (the tree, the names and the footer): `1` in this release. |
| `adapter.database_version` | Yes | Yes | The adapter database's version, as the publisher's start-up check confirmed it. |
| `source.engine` | Yes | Yes | `PostgreSQL` or `SQLServer`. |
| `source.name` | Yes | Yes | The MyGeotab database's name. |
| `table` | Yes | Yes | The table's name; `publication_log` for a log file. |
| `table.schema_version` | Yes | Yes | The table's output schema version (the log's, for a log file): `1` in this release. |
| `kind` | Yes | No | `stream`, `export`, `snapshot` or `repair`. |
| `generation` | Yes | Yes | The generation. |
| `generation_token` | Yes | Yes | The generation's token. |
| `position_first` | Yes | No | A stream file's first manifest entry, or the run's position. |
| `position_last` | Yes | No | A stream file's last manifest entry, or the run's position again. |
| `run` | Export, snapshot and repair files only | No | The run's number within its table. |
| `log_number` | No | Yes | The log file's number. |

### File names and folders

Paths are relative to the destination's root, with `/` separators: the table's folder (or `publication_log`), then the UTC date on which the file's name was recorded, as `yyyy/MM/dd`, then the name. A name is derived from what the file holds and its generation's token, never from the clock, and is never reused, since both Databricks Auto Loader and Snowflake Snowpipe skip a name they have already seen. Entry ids and log numbers are zero-padded to 19 digits, and run, chunk and part numbers to 6, as minimum widths.

| File | Name |
|------|------|
| Stream | `<table>_<generation>_<token>_stream_<first entry>-<last entry>_<part>.parquet` |
| Export | `<table>_<generation>_<token>_export_<run>_<period start yyyyMMdd>_<chunk>.parquet` |
| Snapshot | `<table>_<generation>_<token>_snapshot_<run>_<part>.parquet` |
| Repair | `<table>_<generation>_<token>_repair_<run>_<chunk>.parquet` |
| Publication log | `publication_log_<generation>_<token>_<log number>.parquet` |

The generation is a number: the UTC time the generation started, as `yyyyMMddHHmmss`, raised to one more than the destination marker's generation when it isn't above it, so generations only rise whatever the clock does. The token is 12 lowercase hexadecimal characters, random per generation.

For example, `LogRecords2/2026/11/02/LogRecords2_20261009130500_3f9a0c2e7b14_stream_0000000000000001001-0000000000000001040_000001.parquet`.

The publisher's own files, its marker and its temporary files, live under `_publisher/`. Consumers never read it, and nothing else may write or delete there: see [The Layout](docs/consuming-the-files.md#the-layout) and the README's [Destinations](README.md#5-destinations) and [Rules for the Destination](README.md#39-rules-for-the-destination).

---

## Part 2: The gcap database schema

The publisher keeps its state, and the adapter its records for the publisher, in the schema `gcap` inside the adapter's database. The adapter writes into `gcap` only while publishing is switched on (`AppSettings:CloudAnalyticsPublisher:EnableBatchManifest`); see the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md) and README for the switch.

> [!WARNING]
> Don't write to `gcap`'s tables by hand. The publisher and the adapter coordinate through them, and the publisher checks their contents against what it has published. The two contracts below are the supported ways in.

### Conventions

- **Owned by the adapter's side:** by the adapter's role, `geotabadapter_client`, on PostgreSQL, and by `dbo` on SQL Server; created, versioned and removed only by the publisher's own scripts. The publisher's role, `geotabpublisher_client`, has row rights on its own tables and nothing more.
- **Never part of the adapter's machinery:** no table is partitioned or placed on the adapter's partition scheme; there are no foreign keys into `public` or `dbo` and no triggers on adapter tables. The adapter's maintenance, partition management and clear scripts are scoped to `public` and `dbo`, so they never rebuild or delete a `gcap` table directly; the clear scripts call the [reset function](#the-reset-function-a-contract) instead.
- **Times are UTC,** stored as `timestamp` (without time zone) on PostgreSQL and `datetime2(7)` on SQL Server. Columns a database default fills use the database's clock: `clock_timestamp() AT TIME ZONE 'UTC'` and `SYSUTCDATETIME()`.
- **Identity columns** are `GENERATED BY DEFAULT AS IDENTITY (CACHE 1)` on PostgreSQL, so ids follow allocation order whatever the session, and `IDENTITY(1,1)` on SQL Server.
- **Names** are PascalCase, quoted on PostgreSQL like the adapter's. On SQL Server every string column is `COLLATE SQL_Latin1_General_CP1_CS_AS`, except six `nvarchar(max)` columns holding JSON or a paging key (`PurgeSummary.KeyRanges`, `ExportRun.ResumeAfter`, `ExportRun.GapDetail`, `PendingCycle.Effects`, `PendingCycle.LogEvents`, `PendingFile.ReadBounds`), which take the database's default collation.
- **Maintenance:** the engines' own automatic maintenance (autovacuum and auto-analyze; automatic statistics and ghost cleanup) looks after `gcap`. The manifest is a queue the publisher purges as it consumes it, and the other tables hold a few rows per stream, service, run or pending file, apart from the [run history](#run-history-growth).

| Concept | PostgreSQL | SQL Server |
|---------|------------|------------|
| Object prefix | `gcap."TableName"` | `[gcap].[TableName]` |
| The reset | `SELECT gcap."fnResetForAdapterClear"();` | `EXEC [gcap].[spResetForAdapterClear];` |

### Object inventory

| Object | Type | Written by | Purpose |
|--------|------|------------|---------|
| [`MiddlewareVersionInfo`](#middlewareversioninfo) | Table | The scripts | gcap's version history. |
| [`PublisherInstance`](#publisherinstance) | Table (one row) | Publisher; the reset | This database's identity as a source, and the state the reset changes. |
| [`BatchManifest`](#batchmanifest) | Table | Adapter inserts; publisher consumes and deletes | One row per batch the adapter commits, per stream. |
| [`PurgeSummary`](#purgesummary) | Table | Adapter inserts; publisher deletes | Manifest rows the adapter's safety net purged before the publisher read them. |
| [`WriterStatus`](#writerstatus) | Table | Adapter | Each writer service's heartbeat and announced stamp, per machine the adapter runs on. |
| [`MaintenanceRequest`](#maintenancerequest) | Table (one row) | Adapter | The adapter's request that the publisher pause while database maintenance runs. |
| [`PublisherLease`](#publisherlease) | Table (one row) | Publisher | The running publisher's lease, heartbeat and acknowledgement. |
| [`StreamProgress`](#streamprogress) | Table | Publisher | Each stream's cursor. |
| [`PublishedTable`](#publishedtable) | Table | Publisher | Which tables are published, and since when. |
| [`ExportRun`](#exportrun) | Table | Publisher | Exports, snapshots and repairs: the run history. |
| [`PendingCycle`](#pendingcycle) | Table (at most one row) | Publisher | The cycle whose files are being written. |
| [`PendingFile`](#pendingfile) | Table | Publisher | That cycle's files. |
| [`WriterGap`](#writergap) | Table | Adapter inserts; publisher deletes | Tracking writes that no adapter with publishing switched on announced. |
| [`RetirementHold`](#the-retirementhold-view-a-contract) | View | (computed) | What the adapter's partition retirement utilities must keep. **A contract.** |
| `fnResetForAdapterClear` (PostgreSQL) / `spResetForAdapterClear` (SQL Server) | Function / stored procedure | (called by the adapter's clear scripts) | Resets `gcap` for a clear. **A contract.** |

### Roles, users and grants

The scripts create no login, role or user and hold no password: the README's [Database Logins and Grants](README.md#6-database-logins-and-grants) creates them. The cumulative script stops, changing nothing, if either principal is missing, or if the publisher's could write the adapter's tables. Before it commits, it checks that the adapter's side owns `gcap` and that the publisher's principal can change no object in it and can't run the reset routine; otherwise it rolls everything back.

The publisher's rights in `gcap`, granted table by table, the same on both engines:

| `gcap` table | The publisher's rights |
|---|---|
| `MiddlewareVersionInfo` | `SELECT` |
| `PublisherInstance` | `SELECT`, `UPDATE` |
| `BatchManifest` | `SELECT`, `DELETE`; on PostgreSQL also `SELECT` on its identity sequence |
| `PurgeSummary` | `SELECT`, `DELETE` |
| `WriterStatus` | `SELECT`, `DELETE` |
| `MaintenanceRequest` | `SELECT` |
| `PublisherLease` | `SELECT`, `UPDATE` |
| `StreamProgress` | `SELECT`, `INSERT`, `UPDATE` |
| `PublishedTable` | `SELECT`, `INSERT`, `UPDATE` |
| `ExportRun` | `SELECT`, `INSERT`, `UPDATE` |
| `PendingCycle` | `SELECT`, `INSERT`, `DELETE` |
| `PendingFile` | `SELECT`, `INSERT`, `UPDATE`, `DELETE` |
| `WriterGap` | `SELECT`, `DELETE` |
| the `RetirementHold` view, the reset routine | none |

Its identity inserts need no right on the sequences.

**PostgreSQL**

- `geotabadapter_client`, which owns the adapter's tables, owns `gcap` and every object in it, so it holds every right there; the script grants it nothing. The administrator who runs the script must be a superuser or a member of `geotabadapter_client`.
- `geotabpublisher_client` must not be a superuser, a member of any other role (`geotabadapter_client` and `pg_signal_backend` among them), or have `CREATEROLE`, `REPLICATION`, `CREATEDB`, `BYPASSRLS`, `CREATE` on the database, `CREATE` on any schema but the system's, any right on a table, view or sequence outside `gcap` but `SELECT` (and `SELECT` too outside `public`, an extension's own tables and views apart), ownership of any object in the database, or default privileges giving it more than `SELECT` on tables and sequences created later; the cumulative script refuses each, naming the roles, schemas, rights or objects. On PostgreSQL 13 and 14, and in a database carried over from them, `PUBLIC` may create objects in `public`, where a function or operator the publisher created could run with the adapter's rights: revoke that first (the publisher's README, section 6.2).
- The script first revokes everything on `gcap`'s tables, sequences and function from PUBLIC and `geotabpublisher_client`, then grants the publisher `USAGE` on `gcap`, the row rights above, and `SELECT` on `BatchManifest`'s identity sequence, which its purge reads (`pg_sequence_last_value`). It gets no `TRIGGER`, `TRUNCATE` or `REFERENCES` right, no `CREATE` on `gcap`, and no `EXECUTE` on `fnResetForAdapterClear()`, which only its owner and superusers may run.
- On the adapter's schema it gets **`SELECT` only**, on the 29 published tables (their partitioned parents, which cover partitions created later) and on `MiddlewareVersionInfo2`, `OServiceTracking2`, `MyGeotabVersionInfo2` and `DBPartitionInfo2`. It reaches schema `public` through PUBLIC's `USAGE`.

**SQL Server**

- Schema `gcap` is created with `AUTHORIZATION dbo`, so `dbo` owns it and every object in it.
- `geotabpublisher_client` is a database user that must not be a member of `db_owner`, `db_datawriter`, `db_ddladmin` or `db_securityadmin`, or hold any right on the database but `CONNECT` (and `VIEW ANY COLUMN ENCRYPTION KEY DEFINITION` and `VIEW ANY COLUMN MASTER KEY DEFINITION`, which every user holds through `public`), any right on schema `dbo` but `SELECT` and `VIEW DEFINITION`, `IMPERSONATE` on any user, `ALTER`, `CONTROL` or `TAKE OWNERSHIP` on a database role or application role or the ownership of one, or any right on another schema but the system's or an object in one; the cumulative script refuses any of them, naming each right. Where the user maps to a SQL Server or Windows login that the administrator can see and may act as, the script also refuses a login with a fixed server role, a server right but `CONNECT SQL` and `VIEW ANY DATABASE`, or `IMPERSONATE`, `CONTROL` or `ALTER` on another login; where it maps to a login the administrator can't see or may not act as, or to a Windows group, which can't be acted as, the script prints that it didn't check them, and the publisher's start-up check finds them.
- It gets the row rights above, object by object (no right on schema `gcap`, the view or the procedure), `SELECT ON SCHEMA::[dbo]`, which covers tables later releases add, and `VIEW DEFINITION ON SCHEMA::[dbo]`, which lets its start-up check read the retirement procedures' parameter lists. `VIEW DEFINITION` reveals definitions only, no data.
- The adapter's user, `geotabadapter_client`, is a member of `db_owner`, which covers everything it does in `gcap`, the reset procedure included; the script grants it nothing more.

**At start-up the publisher checks every right it needs** and names any that is missing, **then the rights it must not have** and names any it holds; either refuses the start. Its rights on objects are checked against what it is given: in `gcap`, any right beyond the row rights above; in the adapter's schema, any right but `SELECT` (and on SQL Server `VIEW DEFINITION`), on every table, partition, view, sequence and, on SQL Server, procedure; in any other schema but the system's, any right (on PostgreSQL, on a table, view or sequence, an extension's own apart). Beyond those it checks a fixed list: on PostgreSQL role attributes, memberships, ownership, `CREATE` and default privileges; on SQL Server server roles and rights, rights on logins, database roles and users, and rights on the database. The publisher's README, section 6.3, lists each check; a right outside that list isn't checked. The uninstall script revokes the publisher's rights on the adapter's schema, so the role or user can be dropped afterwards.

### Tables

Thirteen tables, all small but the manifest, which is a queue, and the run history, which grows slowly. Column types are given per engine; nullability is identical on both. Values described as codes are the publisher's internal codes, listed for troubleshooting only.

#### MiddlewareVersionInfo

gcap's version history. The newest row (the latest `RecordCreationTimeUtc`, then the highest `id`) is gcap's version; the publisher and, with publishing switched on, the adapter require an exact match. The scripts write it.

| Column | PostgreSQL | SQL Server | Nullable | Description |
|--------|------------|------------|----------|-------------|
| `id` | bigint identity | bigint IDENTITY | NO | The unique identifier for the record in this table. |
| `DatabaseVersion` | varchar(50) | nvarchar(50) | NO | gcap's version, for example `5.3.0.0`. |
| `RecordCreationTimeUtc` | timestamp | datetime2(7) | NO | When the script recorded the version (UTC). |

#### PublisherInstance

One row (`id` = 1): this database's identity as a source, and the state the adapter's clear script resets. The publisher writes it.

| Column | PostgreSQL | SQL Server | Nullable | Description |
|--------|------------|------------|----------|-------------|
| `id` | integer | int | NO | Always 1 (a CHECK constraint). |
| `InstanceId` | uuid | uniqueidentifier | NO | A random identifier the cumulative script generates: this database's identity as a source. Kept by the reset. |
| `CreatedUtc` | timestamp | datetime2(7) | NO | When the row was created (UTC). |
| `DestinationId` | uuid | uniqueidentifier | YES | The destination this database publishes to; NULL until the first publish. Kept by the reset. |
| `SourceName` | varchar(58) | nvarchar(58) | YES | The MyGeotab database's name, written to every file as `_publisher_source`; NULL until the first publish. Kept by the reset. |
| `ClearFingerprintUtc` | timestamp | datetime2(7) | YES | The oldest `MyGeotabVersionInfo2` row's `RecordCreationTimeUtc`, checked at start and every cycle so the publisher notices a clear or a restore. The reset sets it to NULL. |
| `PendingGeneration` | bigint | bigint | YES | A new generation whose start is in progress, or NULL. |
| `PendingGenerationToken` | char(12) | nchar(12) | YES | That generation's 12-character token, or NULL. |
| `PendingGenerationReason` | varchar(30) | nvarchar(30) | YES | Why that generation is starting, or NULL. |
| `ResetPending` | boolean | bit | NO | Set by the reset function; the publisher then starts a new generation at its next start. |
| `LastResetUtc` | timestamp | datetime2(7) | YES | When the reset function last ran (UTC). |
| `LastReexportRequestId` | varchar(100) | nvarchar(100) | YES | The last re-export request the publisher ran, so a request left in the settings doesn't run again. Kept by the reset. |
| `LastAppliedLogNumber` | bigint | bigint | YES | The log number of the last cycle this database applied; a destination marker behind it stops the publisher. |
| `RecordLastChangedUtc` | timestamp | datetime2(7) | NO | When the row last changed (UTC). |

#### BatchManifest

One row per batch the adapter commits, per stream: a queue the publisher consumes in `id` order and purges once consumed. The adapter inserts rows; the publisher reads and deletes them, and the adapter's safety net deletes rows older than `ManifestMaxAgeDays`.

| Column | PostgreSQL | SQL Server | Nullable | Description |
|--------|------------|------------|----------|-------------|
| `id` | bigint identity | bigint IDENTITY | NO | The entry's id: the publisher reads each stream in `id` order. Allocated in commit order (PostgreSQL `CACHE 1`). |
| `TableName` | varchar(100) | nvarchar(100) | NO | The adapter table the batch wrote. |
| `ServiceId` | varchar(50) | nvarchar(50) | NO | The adapter service that wrote it. A stream is one (`TableName`, `ServiceId`) pair. |
| `EntryKind` | smallint | smallint | NO | The kind of entry (the publisher's internal code). |
| `FeedVersion` | bigint | bigint | YES | The feed version the batch came from, where the service has one. |
| `RecordCount` | integer | int | NO | The rows the batch wrote. |
| `StampMin` | timestamp | datetime2(7) | NO | The batch's lowest stamp, floored to a whole microsecond. |
| `StampMax` | timestamp | datetime2(7) | NO | The batch's highest stamp, raised to a whole microsecond. |
| `BracketMin` | timestamp | datetime2(7) | YES | A reference-table refresh's bracket start, or NULL. |
| `BracketMax` | timestamp | datetime2(7) | YES | A reference-table refresh's bracket end, or NULL. |
| `KeyMin` | timestamp | datetime2(7) | YES | A partitioned table's lowest partition key in the batch, widened to the column's precision; NULL for an unpartitioned table. `RetirementHold` reads it. |
| `KeyMax` | timestamp | datetime2(7) | YES | The highest partition key in the batch, widened likewise, or NULL. |
| `LocatorKind` | smallint | smallint | NO | How the publisher finds the batch's rows (the publisher's internal code). |
| `Locator` | bytea | varbinary(max) | YES | The locator's data, in the publisher's internal format, or NULL. |
| `RecordCreationTimeUtc` | timestamp | datetime2(7) | NO | Set from the database's clock, in UTC. |

#### PurgeSummary

What the adapter's safety net purged from the manifest before the publisher read it, so the publisher can repair those batches. The adapter inserts rows; the publisher reads and deletes them.

| Column | PostgreSQL | SQL Server | Nullable | Description |
|--------|------------|------------|----------|-------------|
| `id` | bigint identity | bigint IDENTITY | NO | The unique identifier for the record in this table. |
| `TableName` | varchar(100) | nvarchar(100) | NO | The adapter table of the purged batches. |
| `ServiceId` | varchar(50) | nvarchar(50) | NO | The adapter service that wrote them. |
| `FirstManifestId` | bigint | bigint | NO | The first purged manifest entry. |
| `LastManifestId` | bigint | bigint | NO | The last purged manifest entry. |
| `BatchCount` | integer | int | NO | How many entries were purged. |
| `RecordCountTotal` | bigint | bigint | NO | Their rows in all. |
| `StampMin` | timestamp | datetime2(7) | NO | Their lowest stamp. |
| `StampMax` | timestamp | datetime2(7) | NO | Their highest stamp. |
| `KeyMin` | timestamp | datetime2(7) | YES | Their lowest partition key, or NULL. `RetirementHold` reads it. |
| `KeyMax` | timestamp | datetime2(7) | YES | Their highest partition key, or NULL. |
| `KeyRanges` | text | nvarchar(max) | YES | JSON: the purged batches' key windows, merged where they overlap or lie within a day of each other, so a repair reads those windows only. |
| `RecordCreationTimeUtc` | timestamp | datetime2(7) | NO | Set from the database's clock, in UTC. |

#### WriterStatus

One row per writer service per machine the adapter has run on with publishing switched on (and one for its database maintenance service), with its heartbeat and its last announced tracking stamp. The adapter writes it. The publisher deletes a row whose heartbeat is more than 7 days old, unless it's the row of its service with the latest `LastTrackingUtc`, or its `LastTrackingUtc` equals its service's tracking stamp in `OServiceTracking2`; the clear script's reset deletes every row.

| Column | PostgreSQL | SQL Server | Nullable | Description |
|--------|------------|------------|----------|-------------|
| `ServiceId` | varchar(50) | nvarchar(50) | NO | The adapter service. |
| `MachineName` | varchar(100) | nvarchar(100) | NO | The machine the adapter runs on. |
| `AdapterVersion` | varchar(50) | nvarchar(50) | NO | The version of the adapter on that machine. |
| `Enabled` | boolean | bit | NO | Whether the service is enabled in the adapter on that machine (always true for the database maintenance service, which has no Enable setting). |
| `StartedUtc` | timestamp | datetime2(7) | NO | When the service last started (UTC). |
| `HeartbeatUtc` | timestamp | datetime2(7) | NO | Its last heartbeat (UTC). The uninstall script refuses while a heartbeat is within 10 minutes and `StoppedUtc` is NULL. |
| `StoppedUtc` | timestamp | datetime2(7) | YES | Set on a clean stop, cleared at start. |
| `LastTrackingUtc` | timestamp | datetime2(7) | YES | The last tracking stamp the service announced, of the same type as `OServiceTracking2.RecordLastChangedUtc`, so the two hold identical values. |
| `RecordLastChangedUtc` | timestamp | datetime2(7) | NO | When the row last changed (UTC). |

#### MaintenanceRequest

One row (`id` = 1): the adapter's request that the publisher pause its reads while database maintenance runs. The adapter writes it; the publisher reads it.

| Column | PostgreSQL | SQL Server | Nullable | Description |
|--------|------------|------------|----------|-------------|
| `id` | integer | int | NO | Always 1 (a CHECK constraint). |
| `RequestId` | uuid | uniqueidentifier | YES | The current request's id, or NULL. |
| `Operation` | varchar(20) | nvarchar(20) | YES | `Level2`, `Partition` or `StartupPartition`, or NULL. |
| `State` | smallint | smallint | NO | 0 idle or released, 1 requested. |
| `MachineName` | varchar(100) | nvarchar(100) | YES | The machine whose adapter made the request, or NULL. |
| `RequestedUtc` | timestamp | datetime2(7) | YES | When the request was made (UTC), or NULL. |
| `RefreshedUtc` | timestamp | datetime2(7) | YES | When the adapter last refreshed it (UTC), or NULL. |

#### PublisherLease

One row (`id` = 1): the running publisher's lease and heartbeat, and its acknowledgement of the adapter's maintenance request. One publisher runs per database. The publisher writes it; the adapter reads it.

| Column | PostgreSQL | SQL Server | Nullable | Description |
|--------|------------|------------|----------|-------------|
| `id` | integer | int | NO | Always 1 (a CHECK constraint). |
| `LeaseId` | uuid | uniqueidentifier | YES | The id of the lease the last publisher to take it holds or held; NULL only until the first publisher takes it. A clean stop leaves it, and the next four columns, as they were. |
| `MachineName` | varchar(100) | nvarchar(100) | YES | The machine the lease's holder runs on; NULL until the first take. |
| `ProcessId` | integer | int | YES | Its process id; NULL until the first take. |
| `PublisherVersion` | varchar(50) | nvarchar(50) | YES | Its version; NULL until the first take. |
| `StartedUtc` | timestamp | datetime2(7) | YES | When it took the lease (UTC); NULL until the first take. |
| `HeartbeatUtc` | timestamp | datetime2(7) | YES | Its last heartbeat (UTC); a clean stop sets it, and `AckOverdueUtc`, to NULL. Whether the lease is held is judged by this column alone, never by `LeaseId`: the reset function and the uninstall script refuse while it is within the last 10 minutes. |
| `AckRequestId` | uuid | uniqueidentifier | YES | The maintenance request it acknowledged, or NULL. |
| `AckRefreshedUtc` | timestamp | datetime2(7) | YES | The request's `RefreshedUtc` that the acknowledgement answers, or NULL. |
| `AckUtc` | timestamp | datetime2(7) | YES | When it acknowledged (UTC), or NULL. |
| `AckOverdueUtc` | timestamp | datetime2(7) | YES | Set while an acknowledgement is more than 60 seconds overdue, which tells the adapter to stop waiting. |

#### StreamProgress

Each stream's cursor: the highest manifest `id` the publisher has consumed. The publisher adds a row for each stream that lacks one, at start. The publisher writes it.

| Column | PostgreSQL | SQL Server | Nullable | Description |
|--------|------------|------------|----------|-------------|
| `TableName` | varchar(100) | nvarchar(100) | NO | The stream's table. |
| `ServiceId` | varchar(50) | nvarchar(50) | NO | The stream's service. |
| `LastConsumedId` | bigint | bigint | NO | The highest manifest `id` consumed; 0 before the first. |
| `RecordLastChangedUtc` | timestamp | datetime2(7) | NO | When the row last changed (UTC). |

#### PublishedTable

Which tables the publisher publishes, and since when. The publisher writes it.

| Column | PostgreSQL | SQL Server | Nullable | Description |
|--------|------------|------------|----------|-------------|
| `TableName` | varchar(100) | nvarchar(100) | NO | The adapter table. |
| `Enabled` | boolean | bit | NO | Whether it is published. |
| `EnabledChangedUtc` | timestamp | datetime2(7) | NO | When `Enabled` last changed (UTC). |
| `SkippedKeyMin` | timestamp | datetime2(7) | YES | The lowest partition key among batches consumed unread while the table was switched off; a partitioned table switched back on is exported from it. |
| `LastSnapshotStartedUtc` | timestamp | datetime2(7) | YES | When the table's last snapshot started (UTC), or NULL. |
| `RecordLastChangedUtc` | timestamp | datetime2(7) | NO | When the row last changed (UTC). |

#### ExportRun

Exports, snapshots and repairs, one row per run. The only gcap table that grows by design: see [Run history growth](#run-history-growth). The publisher writes it.

| Column | PostgreSQL | SQL Server | Nullable | Description |
|--------|------------|------------|----------|-------------|
| `TableName` | varchar(100) | nvarchar(100) | NO | The run's table. |
| `RunNumber` | integer | int | NO | The run's number within its table. |
| `Kind` | smallint | smallint | NO | 1 export, 2 snapshot, 3 repair. |
| `Reason` | varchar(30) | nvarchar(30) | NO | Why the run was registered. |
| `RequestId` | varchar(100) | nvarchar(100) | YES | The re-export request that registered it, or NULL. |
| `Generation` | bigint | bigint | NO | The generation it publishes under. |
| `PositionTag` | bigint | bigint | NO | The run's position, written to its rows as `_publisher_position`. |
| `CutoffFrom` | timestamp | datetime2(7) | YES | An export's cutoff: it reads rows whose partition key is on or after it; NULL for other runs or no cutoff. |
| `KeyMin` | timestamp | datetime2(7) | YES | A repair's lowest partition key, or NULL. `RetirementHold` reads it while `NextPeriodStart` is NULL. |
| `KeyMax` | timestamp | datetime2(7) | YES | A repair's highest partition key, or NULL. |
| `StampMin` | timestamp | datetime2(7) | YES | A repair's lowest stamp, or NULL. |
| `StampMax` | timestamp | datetime2(7) | YES | A repair's highest stamp, or NULL. |
| `NextPeriodStart` | timestamp | datetime2(7) | YES | Where the run has reached. For an export: set at registration to its first period's start and advanced as periods finish; a CHECK keeps it non-NULL. For a repair: NULL at registration, then the start of the slice it has reached. NULL for a snapshot. `RetirementHold` reads it first, then `KeyMin`. |
| `ResumeAfter` | text | nvarchar(max) | YES | The paging key the run has reached, or NULL. |
| `NextChunkNumber` | integer | int | NO | The next file's chunk number. |
| `RecordsWritten` | bigint | bigint | NO | Rows written so far. |
| `State` | smallint | smallint | NO | 0 registered, 1 running, 2 done, 3 abandoned. |
| `RegisteredUtc` | timestamp | datetime2(7) | NO | When the run was registered (UTC). |
| `CompletedUtc` | timestamp | datetime2(7) | YES | When it finished (UTC), or NULL. |
| `GapDetail` | text | nvarchar(max) | YES | A repair's: the loss it recovers, as JSON, for the `gap` event its first read logs. |

#### PendingCycle

At most one row: a publishing cycle whose files are being written. A cycle a crash or a stop left pending is finished at the next start. The publisher writes it.

| Column | PostgreSQL | SQL Server | Nullable | Description |
|--------|------------|------------|----------|-------------|
| `CycleNumber` | bigint | bigint | NO | The cycle's number. |
| `CycleId` | uuid | uniqueidentifier | NO | A random id, written to the destination's marker. |
| `LogNumber` | bigint | bigint | NO | The publication log number the cycle writes. |
| `Generation` | bigint | bigint | NO | The generation it publishes under. |
| `GenerationToken` | char(12) | nchar(12) | NO | That generation's token. |
| `ExpectedMarkerVersion` | varchar(200) | nvarchar(200) | NO | The marker version the cycle expects to replace. |
| `Effects` | text | nvarchar(max) | NO | JSON: what the cycle applies once its files are written (cursors, runs' progress, table switches). |
| `LogEvents` | text | nvarchar(max) | NO | JSON: the cycle's publication log events. |
| `CreatedUtc` | timestamp | datetime2(7) | NO | Set from the database's clock, in UTC. |

#### PendingFile

The files of the pending cycle, with what each holds and its checksums. The publisher writes it.

| Column | PostgreSQL | SQL Server | Nullable | Description |
|--------|------------|------------|----------|-------------|
| `id` | bigint identity | bigint IDENTITY | NO | The unique identifier for the record in this table. |
| `CycleNumber` | bigint | bigint | NO | The pending cycle. |
| `FileRole` | smallint | smallint | NO | 1 data, 2 log. |
| `FilePath` | varchar(400) | nvarchar(400) | NO | The file's path relative to the destination's root, date folder included. |
| `TableName` | varchar(100) | nvarchar(100) | YES | A data file's table, or NULL. |
| `OutputKind` | smallint | smallint | YES | 1 stream, 2 export, 3 snapshot, 4 repair; NULL for a log file. |
| `StreamServiceId` | varchar(50) | nvarchar(50) | YES | A stream file's service, or NULL. |
| `PositionFirst` | bigint | bigint | YES | The file's first position, or NULL. |
| `PositionLast` | bigint | bigint | YES | The file's last position, or NULL. |
| `RunNumber` | integer | int | YES | A run file's run, or NULL. |
| `ChunkNumber` | integer | int | YES | An export or repair file's chunk, or NULL. |
| `PartNumber` | integer | int | YES | A stream or snapshot file's part, or NULL. |
| `KeyFrom` | timestamp | datetime2(7) | YES | The partition-key range's start, or NULL. |
| `KeyTo` | timestamp | datetime2(7) | YES | Its end, or NULL. |
| `ReadBounds` | text | nvarchar(max) | YES | JSON: what to read to rebuild the file. |
| `RecordCount` | bigint | bigint | NO | The file's rows. |
| `ByteSize` | bigint | bigint | NO | Its size in bytes. |
| `Sha256` | char(64) | nchar(64) | NO | Its SHA-256, lowercase hexadecimal. |
| `Md5` | char(32) | nchar(32) | NO | Its MD5, lowercase hexadecimal. |
| `State` | smallint | smallint | NO | 1 recorded, 2 written. |
| `RecordCreationTimeUtc` | timestamp | datetime2(7) | NO | Set from the database's clock, in UTC. |

#### WriterGap

A tracking row whose stamp moved while no adapter with publishing switched on announced it: batches the manifest may not hold, which the publisher repairs. The adapter inserts rows; the publisher reads and deletes them.

| Column | PostgreSQL | SQL Server | Nullable | Description |
|--------|------------|------------|----------|-------------|
| `id` | bigint identity | bigint IDENTITY | NO | The unique identifier for the record in this table. |
| `ServiceId` | varchar(50) | nvarchar(50) | NO | The adapter service. |
| `TableName` | varchar(100) | nvarchar(100) | NO | A table the service writes (one row per table). |
| `MachineName` | varchar(100) | nvarchar(100) | NO | The machine named in the tracking row. |
| `AnnouncedUtc` | timestamp | datetime2(7) | YES | The last announced stamp, or NULL. |
| `UnannouncedUtc` | timestamp | datetime2(7) | NO | The tracking row's stamp found at the start. |
| `RecordCreationTimeUtc` | timestamp | datetime2(7) | NO | Set from the database's clock, in UTC. |

### The RetirementHold view: a contract

The adapter's partition retirement utilities read `gcap."RetirementHold"` (PostgreSQL) / `[gcap].[RetirementHold]` (SQL Server) wherever `gcap` is installed, so that they never detach or switch out a partition holding rows the publisher hasn't published yet. Its name and columns change only together with those utilities.

| Column | PostgreSQL | SQL Server | Description |
|--------|------------|------------|-------------|
| `TableName` | varchar(100) | nvarchar(100) | The adapter table held. |
| `HoldFrom` | timestamp | datetime2(7) | The earliest partition key the publisher still needs from that table. |
| `Reason` | varchar(100) | nvarchar(100) | Why: one of the reasons below. |

**One row per table and reason.** The utilities take each table's lowest `HoldFrom`: a partition a run would retire is held when its upper bound is above it. An executing run that would retire any held partition refuses before retiring anything, rather than retiring less, and its report names the tables, their holds and reasons, and the latest cutoff that would pass. A dry run reports the same without refusing.

| `Reason` | Held from |
|----------|-----------|
| `unpublished batches` | The lowest `KeyMin` among the table's manifest rows the publisher hasn't consumed yet (every row, for a stream with no progress row yet). |
| `purged batches awaiting repair` | The lowest `KeyMin` among the table's purge summaries. |
| `writer gap awaiting repair` | `0001-01-01 00:00:00`, the earliest possible time, for any table with a writer-gap row: the repair's range depends on the publisher's lookback setting. The publisher turns these rows into repairs at every cycle, so in practice this holds only while the publisher is stopped. |
| `export in progress` | A registered or running export's `NextPeriodStart`, which is set when the run is registered, so an export holds before it starts. |
| `repair in progress` | A registered or running repair's `KeyMin`, then, once it has finished its first slice, the start of the slice it has reached (its `NextPeriodStart`). |

- **It fails closed.** A run whose bound is NULL holds from `0001-01-01 00:00:00`. A hold from that date means every row of that table is still needed. If `gcap` is installed but the view can't be read (missing or broken), an executing retirement refuses too.
- **What it doesn't hold:** the unpartitioned tables, which are never retired; batches of a switched-off table once the publisher has consumed them; and anything once `gcap` is uninstalled.
- **It is computed from the database,** so it is current while the publisher is stopped, which is when the utilities run.
- **Overriding it:** PostgreSQL's `fnAdapterPartitionRetirement` takes a third argument, `"AcknowledgeUnpublishedRows"`, and SQL Server's `spAdapterPartitionRetirement_SwitchOut` an `@AcknowledgeUnpublishedRows` parameter; set, the utility retires the partitions anyway, with a warning, and the rows the publisher hadn't published from them are never published. See the README's [Partition Retirement](README.md#partition-retirement) and the adapter's [partition retirement utility guide](../MyGeotabAPIAdapter/docs/partition-retirement-utility.md).

### The reset function: a contract

The adapter's clear scripts (`PG_ClearDatabaseScript.sql`, `MSSQL_ClearDatabaseScript.sql`) call it as their Step 0, before they delete anything, whenever `gcap` exists. Its name and behaviour change only together with those scripts.

| Engine | Object | Notes |
|--------|--------|-------|
| PostgreSQL | `gcap."fnResetForAdapterClear"()` returns `void` | `SECURITY DEFINER`, owned by `geotabadapter_client`, with `SET search_path = gcap, pg_temp`; only its owner and superusers may execute it. Runs in the caller's transaction. |
| SQL Server | `[gcap].[spResetForAdapterClear]` | Joins the caller's transaction, or opens its own when called alone. |

**It refuses while the publisher runs.** It locks the lease row, and if `PublisherLease.HeartbeatUtc` is within the last 10 minutes it raises an error ("The Cloud Analytics Publisher holds its lease (renewed within the last 10 minutes). Stop the publisher before clearing the adapter database."), which stops the clear before anything is deleted. A clean stop sets the heartbeat to NULL, so a stopped publisher never holds a clear up; one that crashed holds it up for 10 minutes. On PostgreSQL, run the clear with `psql -v ON_ERROR_STOP=1` so that the refusal stops the script.

**Otherwise it:**

- deletes every row of `BatchManifest`, `PurgeSummary`, `StreamProgress`, `ExportRun`, `WriterStatus` and `WriterGap`;
- sets `MaintenanceRequest` idle;
- in `PublisherInstance`, sets `ClearFingerprintUtc` to NULL (the clear empties `MyGeotabVersionInfo2`, legitimately), sets `ResetPending`, and records `LastResetUtc`.

**It keeps** the pending cycle's records (`PendingCycle`, `PendingFile`), since a cycle left pending may already have written files that the next start must log; the table switches (`PublishedTable`); the source's identity (`InstanceId`, `DestinationId`, `SourceName`); `LastReexportRequestId`, so a re-export request left in the settings doesn't run again; and the version rows.

**What follows:** at its next start the publisher sees `ResetPending`, finishes any cycle the clear left pending, and starts a new generation (`reason` `reset` in the publication log) without asking. The running publisher also checks for a reset at every cycle, and stops if it finds one.

### Run history growth

`ExportRun` keeps one row per export, snapshot and repair run, for ever: the publisher reads each table's latest finished run, and the history records what was published and why. It is the only `gcap` table that grows by design. At the default snapshot intervals that is about 18,000 rows a year, about 4.2 MB a year on either engine ([The Run History Grows](README.md#38-the-run-history-grows)). Every other `gcap` table is emptied as work completes, or holds a few rows per table, stream, service or pending file. No index or automatic trim is added.

No clean-up statement is given. Don't delete rows from this table by hand: the publisher reads each table's latest finished run.

### Scripts and versions

| Script | Purpose |
|--------|---------|
| `Scripts/PostgreSQL/v2/PG_CumulativeSchemaCreation.sql`, `Scripts/SQLServer/v2/MSSQL_CumulativeSchemaCreation.sql` | Create `gcap` on a fresh install: the schema, the thirteen tables, the view, the reset function and the grants; seed the one-row tables, with a random `InstanceId`; record the version. They refuse, changing nothing, if `gcap` already exists. |
| `Scripts/PostgreSQL/v2/PG_UninstallSchema.sql`, `Scripts/SQLServer/v2/MSSQL_UninstallSchema.sql` | Remove `gcap` with everything in it, and revoke the publisher's rights on the adapter's schema. They refuse, changing nothing, while the publisher's lease is fresh, or while the adapter, with publishing switched on, shows a heartbeat within the last 10 minutes on any machine (an adapter that stopped cleanly doesn't count). They don't drop the role, user or login. |

- **The adapter's database must be at 5.3.0.0 or later** before `gcap` is created.
- **Every script runs in one transaction,** on SQL Server too, so a failed run changes nothing. Run the PostgreSQL scripts with `psql -v ON_ERROR_STOP=1` and without `-1` (`--single-transaction`), connected to `geotabadapterdb` as an administrator; run the SQL Server scripts with `sqlcmd -b` as an administrator, after changing their `USE [geotabadapterdb]` line if the database has another name.
- **gcap's version** is the release version of its last change: `5.3.0.0` in this release. It is the newest row of `gcap."MiddlewareVersionInfo"` (the latest `RecordCreationTimeUtc`, then the highest `id`). The publisher always checks it, and the adapter checks it while publishing is switched on; each requires an exact match.
- **Later releases:** the first change to `gcap` will keep a copy of today's cumulative script as `<P>_5.3.0.0_InitialSchemaCreation.sql`, the first rung of the upgrade path, and add `<P>_<version>_<Description>.sql` upgrade scripts, each of which accepts only the previous version. A release that doesn't change `gcap` ships no `gcap` script beyond these.
