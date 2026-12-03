# MyGeotab API Adapter Cloud Analytics Publisher

**Current Version:** 5.3.0.0 | [Change Log](CHANGELOG.md)

The Cloud Analytics Publisher is a companion application to the [MyGeotab API Adapter](../MyGeotabAPIAdapter/README.md). It reads the adapter database (SQL Server or PostgreSQL) and writes its tables as Parquet files to cloud object storage, where Databricks Auto Loader or Snowflake Snowpipe can ingest them. It writes to:

- an **Amazon S3** bucket;
- an **Azure Data Lake Storage Gen2** file system (a storage account with a hierarchical namespace);
- or a **local folder**, on a local disk or a network share.

It is a .NET 10.0 application, published for the same four platforms as the adapter, and released with the adapter at the same version number. It is open source, part of the [MyGeotab API Adapter repository](https://github.com/Geotab/mygeotab-api-adapter), and can be used as-is or modified to meet specific requirements.

The publisher never writes to the adapter's own tables. It has its own database schema, `gcap`, and its own database login, which can only read the adapter's tables. The adapter takes part through one switch in its `appsettings.json`: with the switch on, each adapter service that writes a published table also records a small row for every batch it commits (except for five small tables, which the publisher reads whole on an interval), and the publisher reads those rows to find what changed.

### Cloud Analytics Publisher Highlights

- **No silent loss, no overwritten files.** Every row's latest version reaches the destination at least once, and every loss the publisher can see is reported. A file's name is fixed before it is written and is never reused or overwritten, so a crash or a restart costs neither a lost file nor a second copy of it.
- **One schema per table.** Each of the 29 published tables has one declared Parquet schema, the same whichever database engine the rows came from. Every time is a UTC instant.
- **History included.** The first start publishes what the adapter database already holds, alongside the new data, and you choose how far back it goes.
- **A record of what was published.** A publication log, itself a set of Parquet files, lists every file and every gap, so a consumer can check that it ingested everything.
- **Lives beside the adapter.** The publisher pauses its reads when the adapter's database maintenance asks it to, and the adapter's partition retirement utility refuses to retire rows the publisher hasn't published yet.
- **No cloud keys in settings.** S3 and ADLS Gen2 authenticate through their own standard identity sources (roles, managed identities, environment variables), never through a key stored in `appsettings.json`. The one secret the settings hold is the database connection string, which an environment variable can supply instead.
- **Deployment model.** Self-contained packages for Windows 64-bit (win-x64), Linux 64-bit (linux-x64), macOS Intel (osx-x64) and macOS Apple Silicon (osx-arm64). No pre-installation of the .NET runtime is required.

> [!IMPORTANT]
> **Read [Section 8, How It Was Tested and Known Limits](#8-how-it-was-tested-and-known-limits) before you rely on this release.** It was tested on Windows x64 against both database engines, with an independent Parquet reader. It has **not** been run against a live S3 bucket, a live ADLS Gen2 account, Databricks or Snowflake, and it has not been run on Linux or macOS. Your reports from the field are how those paths get validated: [Section 9](#9-reporting-an-issue) says what to send.

> [!TIP]
> This document is written in Markdown. You can render it in any Markdown viewer, paste it into Google Docs or Microsoft Word, or view it directly on GitLab/GitHub. Mermaid diagrams require a Mermaid-compatible renderer (GitLab, GitHub, VS Code with extensions, etc.).

## Table of Contents

1. [Quick Start Guide](#1-quick-start-guide)
   - [1.1 Prerequisites](#11-prerequisites) · [1.2 Download](#12-download) · [1.3 Database Setup](#13-database-setup) · [1.4 Switch On the Batch Manifest in the Adapter](#14-switch-on-the-batch-manifest-in-the-adapter) · [1.5 Deploy and Configure the Application](#15-deploy-and-configure-the-application) · [1.6 Set Up Your Consumers](#16-set-up-your-consumers)
2. [How It Works](#2-how-it-works)
   - [Change Capture](#change-capture) · [The Tables](#the-tables) · [The Publish Cycle](#the-publish-cycle) · [What Consumers Get](#what-consumers-get) · [Generations](#generations)
3. [Operator Guide](#3-operator-guide)
   - [3.1 Orders of Operations](#31-orders-of-operations) · [3.2 The Adapter's Switch](#32-the-adapters-switch) · [3.3 Monitoring](#33-monitoring) · [3.4 Exit Codes and Restarts](#34-exit-codes-and-restarts) · [3.5 Generations and Stop-and-Ask](#35-generations-and-stop-and-ask) · [3.6 Table Switches and Re-exports](#36-table-switches-and-re-exports) · [3.7 Living Beside the Adapter's Maintenance](#37-living-beside-the-adapters-maintenance) · [3.8 The Run History Grows](#38-the-run-history-grows) · [3.9 Rules for the Destination](#39-rules-for-the-destination)
4. [Configuration Guide](#4-configuration-guide)
   - [4.1 OverrideSettings](#41-overridesettings) · [4.2 DatabaseSettings](#42-databasesettings) · [4.3 PublisherSettings](#43-publishersettings) · [4.4 Fixed Values](#44-fixed-values) · [4.5 nlog.config](#45-nlogconfig)
5. [Destinations](#5-destinations)
   - [5.1 Amazon S3](#51-amazon-s3) · [5.2 Azure Data Lake Storage Gen2](#52-azure-data-lake-storage-gen2) · [5.3 Local Folder](#53-local-folder)
6. [Database Logins and Grants](#6-database-logins-and-grants)
   - [6.1 SQL Server](#61-sql-server) · [6.2 PostgreSQL](#62-postgresql) · [6.3 What Each Role Can Do](#63-what-each-role-can-do)
7. [Troubleshooting Guide](#7-troubleshooting-guide)
8. [How It Was Tested and Known Limits](#8-how-it-was-tested-and-known-limits)
9. [Reporting an Issue](#9-reporting-an-issue)
10. [Reference Materials](#10-reference-materials)

---

## 1. Quick Start Guide

High-level steps are shown in the following table with details provided in the subsections below.

| Step | Detail |
|------|--------|
| 1 | **Ensure that Prerequisites are Met:** The MyGeotab API Adapter at version 5.3.0.0, its database upgraded to 5.3.0.0, and a destination you can write to. See [1.1 Prerequisites](#11-prerequisites). |
| 2 | **Download the Cloud Analytics Publisher:** The application package for your platform and the database scripts for your engine. See [1.2 Download](#12-download). |
| 3 | **Set Up the Database:** Create the publisher's login, then run the `gcap` schema script. See [1.3 Database Setup](#13-database-setup). |
| 4 | **Switch On the Batch Manifest in the Adapter:** In the adapter's `appsettings.json`, then restart the adapter. See [1.4 Switch On the Batch Manifest in the Adapter](#14-switch-on-the-batch-manifest-in-the-adapter). |
| 5 | **Deploy and Configure the Application:** Point it at the database and the destination, and start it. See [1.5 Deploy and Configure the Application](#15-deploy-and-configure-the-application). |
| 6 | **Set Up Your Consumers:** Databricks, Snowflake or both. See [1.6 Set Up Your Consumers](#16-set-up-your-consumers). |

### 1.1 Prerequisites

| Item | Detail |
|------|--------|
| MyGeotab API Adapter | Version **5.3.0.0**, running, with its database at version **5.3.0.0**. The publisher refuses to start against any other adapter database version. The adapter must have connected to MyGeotab at least once, because every published row carries the MyGeotab database's name, which the adapter records when it connects. |
| Database | The adapter database, on SQL Server or PostgreSQL. On SQL Server, the database's compatibility level must be 130 or later. The publisher's schema, `gcap`, is created inside the adapter database; it needs no database of its own. |
| Database administrator | Someone who can create a login (or role) and run a schema script as an administrator. See [Section 6](#6-database-logins-and-grants). |
| Destination | One of: an S3 bucket; an ADLS Gen2 storage account with a hierarchical namespace; or a folder on a local disk or network share. See [Section 5](#5-destinations) for the rights the publisher's identity needs on each. A plain Azure Blob container, without a hierarchical namespace, is not supported. |
| Operating System | Windows 64-bit (win-x64), Linux 64-bit (linux-x64), or macOS (osx-x64 / osx-arm64). The deployment packages are self-contained and include the .NET runtime, libraries and dependencies needed to run on the respective platforms. Only win-x64 has been tested; see [Section 8](#8-how-it-was-tested-and-known-limits). |
| Networking / Firewall | The publisher must reach the adapter database, and the destination over HTTPS: S3's regional endpoint, or the storage account's DFS and Blob endpoints. With a managed identity or workload identity, it must also reach the identity endpoint that credential uses. |
| One publisher per adapter database | Run exactly one publisher against each adapter database, and give each adapter database its own destination root. The publisher enforces both. |

### 1.2 Download

The latest version of the Cloud Analytics Publisher is available on GitHub, in the same release as the MyGeotab API Adapter:

1. Go to [https://github.com/Geotab/mygeotab-api-adapter/releases](https://github.com/Geotab/mygeotab-api-adapter/releases)
2. The latest release will be shown first (at the top of the page). Scroll down to the **Assets** section and download the required files.

#### Application

| Operating System | File to Download |
|------------------|------------------|
| Windows 64-bit | `CloudAnalyticsPublisher_SCD_win-x64.zip` |
| Linux 64-bit | `CloudAnalyticsPublisher_SCD_linux-x64.zip` |
| macOS (Intel) | `CloudAnalyticsPublisher_SCD_osx-x64.zip` |
| macOS (Apple Silicon) | `CloudAnalyticsPublisher_SCD_osx-arm64.zip` |

#### Database Scripts

| Database | File to Download |
|----------|------------------|
| SQL Server | `SQLServer_CloudAnalyticsPublisher.zip` |
| PostgreSQL | `PostgreSQL_CloudAnalyticsPublisher.zip` |

Each database zip holds two scripts: the cumulative schema creation script (`MSSQL_CumulativeSchemaCreation.sql` / `PG_CumulativeSchemaCreation.sql`), which creates `gcap`, and the uninstall script (`MSSQL_UninstallSchema.sql` / `PG_UninstallSchema.sql`), which removes it.

The adapter's own database upgrade to 5.3.0.0 ships with the adapter, in its `SQLServer.zip` / `PostgreSQL.zip`, not with the publisher. See the adapter's [upgrade guide for 5.3.0.0](../MyGeotabAPIAdapter/docs/upgrade-guides/v5.3.0.0.md).

> [!TIP]
> Developers working from source code can find the database scripts in `MyGeotabAPIAdapter.CloudAnalyticsPublisher/Scripts/SQLServer/v2/` (SQL Server) and `MyGeotabAPIAdapter.CloudAnalyticsPublisher/Scripts/PostgreSQL/v2/` (PostgreSQL).

### 1.3 Database Setup

The publisher keeps its state in its own schema, `gcap`, inside the adapter database. Setting it up takes three steps, run by a database administrator. The adapter database must already be at version 5.3.0.0.

#### Step 1: Create the Publisher's Login

Create the login (SQL Server) or role (PostgreSQL) `geotabpublisher_client`, as [Section 6](#6-database-logins-and-grants) describes. The schema script creates no login and holds no password, so this is a manual step. Two rules matter:

- **Don't give it write rights on the adapter's tables, or a way to take them.** On SQL Server, don't add its database user to `db_owner`, `db_datawriter`, `db_ddladmin` or `db_securityadmin`, and grant it nothing yourself: no right on the database but `CONNECT`, nothing on `dbo` (the script grants `SELECT` and `VIEW DEFINITION` there), no `IMPERSONATE` on any user, no right on a database role or on another schema, and for its login no server role, no server right and no right on another login. On PostgreSQL, don't make it a superuser, a member of any other role (`geotabadapter_client` and `pg_signal_backend` among them), or a role with `CREATEROLE`, `REPLICATION`, `CREATEDB` or `BYPASSRLS`, and don't give it `CREATE` on the database or on any schema, rights in other schemas, or default privileges. **On PostgreSQL 13 and 14, and on a database upgraded or restored from them, `PUBLIC` may create objects in schema `public`: revoke that first**, as [Section 6.2](#62-postgresql) describes. The schema script checks these, and refuses to run, changing nothing, if it finds one. At every start the publisher checks a longer list of rights it must not have, such as an explicit `GRANT` on an adapter table or partition, and refuses to start, naming each one it holds ([Section 7](#7-troubleshooting-guide)). [Section 6.3](#63-what-each-role-can-do) lists what each check covers; a right outside those lists isn't checked, so grant the login nothing beyond Section 6's steps.
- **Keep the adapter's own database user (SQL Server) or role (PostgreSQL) named `geotabadapter_client`.** The script refuses to run if it is missing. On PostgreSQL the script makes that role, which already owns the adapter's tables, the owner of `gcap` and everything in it, so run the script as a superuser or a member of `geotabadapter_client`. On SQL Server `dbo` owns `gcap`, and the adapter's user needs no grant, because it is a member of `db_owner`, which covers everything the adapter does in `gcap`.

#### Step 2: Run the Schema Creation Script

Run the cumulative script from the database zip as an administrator. It creates the `gcap` schema, its tables, a view and a reset routine, owned by the adapter's role (PostgreSQL) or `dbo` (SQL Server); grants the publisher's login exactly the row rights it needs on its own tables and nothing more, and checks that before it commits; and records `gcap`'s version, 5.3.0.0. It runs in one transaction, so a failure leaves nothing behind. It refuses to run if `gcap` already exists.

**SQL Server.** The script contains a `USE [geotabadapterdb]` statement, which overrides whatever database `-d` or your client connection selected. If your adapter database has another name, edit that line first. From a command line, pass `-b`, so that an error makes `sqlcmd` exit non-zero:

```bash
sqlcmd -S <server> -U <admin login> -b -i MSSQL_CumulativeSchemaCreation.sql
```

**PostgreSQL.** Connect to the adapter database (`geotabadapterdb` unless you named it otherwise) as an administrator. Run the script with `ON_ERROR_STOP`, and **without** `-1` (`--single-transaction`): the script opens its own transaction.

```bash
psql -h <server> -U <admin role> -d geotabadapterdb -v ON_ERROR_STOP=1 -f PG_CumulativeSchemaCreation.sql
```

#### Step 3: Verify Setup

```sql
-- SQL Server
SELECT * FROM [gcap].[MiddlewareVersionInfo] ORDER BY [RecordCreationTimeUtc] DESC, [id] DESC;
-- PostgreSQL
SELECT * FROM gcap."MiddlewareVersionInfo" ORDER BY "RecordCreationTimeUtc" DESC, "id" DESC;
```

The most recent row should show `5.3.0.0`.

> [!NOTE]
> This release ships no `gcap` upgrade script, because this is `gcap`'s first version. A later release that changes `gcap` will ship one, and its upgrade guide will say so. [Section 3.1](#31-orders-of-operations) gives the order for upgrades and for removing the publisher.

### 1.4 Switch On the Batch Manifest in the Adapter

The publisher learns what changed from rows the adapter writes into `gcap`: one per committed batch, per table. The adapter writes them only when its switch is on. Do this after Step 2 above: with the switch on, an adapter that finds `gcap` missing or damaged refuses to start.

1. In the adapter's `appsettings.json`, set:

   ```json
   "AppSettings": {
     ...
     "CloudAnalyticsPublisher": {
       "EnableBatchManifest": true,
       "ManifestMaxAgeDays": 30
     }
   }
   ```

2. **Restart the adapter.** The adapter reads the switch only when it starts.

At start, with the switch on, the adapter checks `gcap`'s version, the objects it writes and its rights on them, and refuses to start, with a message naming the problem, if any check fails; run as a service set to restart on failure, it then keeps restarting until `gcap` is fixed. [Section 3.2](#32-the-adapters-switch) explains what the switch does and what it costs.

> [!NOTE]
> This guide assumes one adapter, on one machine, writing to the adapter database. If you have split the adapter's services across several machines (the adapter README's [3.8 Distributed Deployment](../MyGeotabAPIAdapter/README.md#38-distributed-deployment)), each machine's copy reads its own `appsettings.json`: wherever this guide says to turn the switch on or off and restart the adapter, do it in every copy. The publisher's messages say "copy of the adapter" for this reason.

> [!IMPORTANT]
> **The publisher's first start refuses to run until the adapter has restarted with the switch on.** It checks that the last write of each adapter service was made with the switch on, and names the services that weren't: *"The batch manifest's switch isn't on in every running copy of the adapter ... Turn the switch on in every copy of the adapter and restart it, then start the publisher."* Rows written with the switch off would otherwise never be published.

### 1.5 Deploy and Configure the Application

#### Step 1: Install the Application

The Cloud Analytics Publisher is packaged as a self-contained application that includes the .NET runtime and all dependencies. The zip holds the application's files directly, with no folder inside it. Extract it into a folder of its own; the examples below use a folder named after the zip, such as `CloudAnalyticsPublisher_SCD_win-x64`.

#### Step 2: Configure the Application

The deployment folder contains two configuration files: `appsettings.json` and `nlog.config`. The shipped `appsettings.json` holds placeholders such as `<Bucket>` and `<RootPath>`; the publisher refuses to start while a setting it uses still holds one. Placeholders **inside the connection string**, such as `<Server>` and `<Password>`, aren't detected: an unedited connection string passes the settings check and fails only when the publisher connects, with a message that the adapter database's version couldn't be confirmed.

1. Modify **`appsettings.json`**. See the [Configuration Guide](#4-configuration-guide) for every setting. At minimum, configure:
   - **`DatabaseSettings`**: the engine and the connection string of the publisher's own login, `geotabpublisher_client` (see [Section 4.2](#42-databasesettings)). Never use the adapter's login here.
   - **`PublisherSettings:Destination`**: `Type` (`S3`, `AdlsGen2` or `Local`) and that type's section (see [Section 5](#5-destinations)). The shipped `Type` is `Local`.
   - **`PublisherSettings:InitialExport:From`**: how much of the history the first start publishes: `All` (the default), `None`, or a date (see [Section 4.3](#43-publishersettings)).
2. Review **`nlog.config`** and adjust logging settings if needed (see [Section 4.5](#45-nlogconfig)).

The publisher checks every setting when it starts and refuses to start with a list of every problem it found, each naming its key. A key under `PublisherSettings` that it doesn't know, such as a misspelt one, is refused too, rather than silently ignored. Keys under `OverrideSettings` and `DatabaseSettings` aren't checked that way, so check their spelling: a misspelt `ConfirmNewGeneration`, for example, is ignored, and the stop-and-ask repeats.

#### Step 3: Run the Application

##### Option 1: Run Manually

For testing purposes, the application can be launched by running the executable directly, **from its own folder**: run by hand, it reads the `appsettings.json` in the current folder (see [Section 4.5](#45-nlogconfig)):

- **Windows:** `MyGeotabAPIAdapter.CloudAnalyticsPublisher.exe`
- **Linux / macOS:** `./MyGeotabAPIAdapter.CloudAnalyticsPublisher`

Ctrl+C stops it cleanly.

##### Option 2: Install as a Service

For continuous operation in a production environment, install the application as a service, **set to start automatically and to restart on failure**. The publisher exits with a non-zero code when it can't start or must stop, and relies on the service manager to start it again (see [Section 3.4](#34-exit-codes-and-restarts)).

**Windows:**

Open PowerShell or Command Prompt as an **Administrator**. Note the space after each `=` in `sc.exe` arguments: it is required.

```
sc.exe create CloudAnalyticsPublisher binPath= "C:\<path>\CloudAnalyticsPublisher_SCD_win-x64\MyGeotabAPIAdapter.CloudAnalyticsPublisher.exe" start= auto
sc.exe failure CloudAnalyticsPublisher reset= 86400 actions= restart/10000/restart/10000/restart/10000
sc.exe failureflag CloudAnalyticsPublisher 1
sc.exe start CloudAnalyticsPublisher
```

The `sc.exe failure` line restarts the service 10 seconds after each failure; the count of failures starts again after a day (86,400 seconds) without one. The `sc.exe failureflag` line is needed as well. When the publisher refuses a start or stops at once (exit code 1 or 2; see [Section 3.4](#34-exit-codes-and-restarts)), it shuts down in an orderly way and tells Windows it has stopped, with that exit code. A setting the publisher refuses, or an `appsettings.json` it can't read, is treated the same way: Windows sees the service start, then stop with exit code 1. By default, Windows runs recovery actions only when a service ends without reporting that it stopped, as in a crash. `failureflag 1` makes it run them also when a service stops with a non-zero exit code. Without it, the publisher stays stopped and nothing restarts it. A clean stop (exit code 0) never triggers a restart. In the Services console this setting is the Recovery tab's *Enable actions for stops with errors* check box; `sc.exe qfailureflag CloudAnalyticsPublisher` shows its current value.

**Linux (systemd):**

1. Create a service unit file:
   ```
   sudo nano /etc/systemd/system/cloudanalyticspublisher.service
   ```

2. Add the following configuration (replacing `<path>` and `<User>` as appropriate):
   ```
   [Unit]
   Description=MyGeotab API Adapter Cloud Analytics Publisher

   [Service]
   ExecStart=/<path>/CloudAnalyticsPublisher_SCD_linux-x64/MyGeotabAPIAdapter.CloudAnalyticsPublisher
   WorkingDirectory=/<path>/CloudAnalyticsPublisher_SCD_linux-x64
   User=<User>
   Restart=always
   RestartSec=10
   SyslogIdentifier=cloud-analytics-publisher
   Environment=DOTNET_ENVIRONMENT=Production
   Environment=DOTNET_PRINT_TELEMETRY_MESSAGE=false

   [Install]
   WantedBy=multi-user.target
   ```

3. Enable and start:
   ```
   sudo systemctl daemon-reload
   sudo systemctl enable cloudanalyticspublisher.service
   sudo systemctl start cloudanalyticspublisher.service
   ```

**macOS (launchd):** follow the pattern in the [Geotab DIG Adapter README](../GeotabDIGAdapter/README.md#option-2-install-as-a-service), with the publisher's executable and folder. Keep `KeepAlive` (the restart on failure) and `WorkingDirectory` set to the deployment folder: it decides which `appsettings.json` is read (see [Section 4.5](#45-nlogconfig)).

#### Step 4: Watch the First Start

On its first start the publisher:

1. checks its settings, the database versions, its rights, the tables' columns and, on SQL Server, that the reads that tell it to seek through an index can run, takes its lease on the database and probes the destination;
2. starts the destination's first **generation** (see [Generations](#generations)) and creates a marker file under `_publisher/`;
3. publishes a **snapshot** of each of the 12 unpartitioned tables, then **exports** the history of the 17 partitioned tables, oldest period first, all tables for one period before the next;
4. publishes new batches from the adapter as they arrive, alongside the export, from the first minute.

The export reads at most `PublisherSettings:Runs:MaxRowsPerSecond` rows a second (10,000 by default), so a large history takes time: at the default rate, a billion rows take about 28 hours. New data doesn't wait for the export. The log reports each cycle's files, rows and bytes, and each table's backlog (see [Section 3.3](#33-monitoring)).

Each file lands in the date folder of the UTC day on which the publisher recorded its name, just before writing it, whatever the dates of the rows it holds.

### 1.6 Set Up Your Consumers

The files are written for Databricks Auto Loader and Snowflake Snowpipe, and any Parquet reader can read them. You can set the consumers up before or after the publisher's first start; files are never deleted, so nothing is missed either way, but the two platforms take files already there differently:

- **Databricks:** Auto Loader lists the folders in full on its first run, so it takes every file already published.
- **Snowflake:** a pipe loads only files that arrive after its event notifications are set up. Files published before that need the backlog step in the [Snowflake guide](docs/snowflake.md#step-5-load-the-files-already-published). Setting up Snowflake's pipes before the publisher's first start avoids it.
- **Both, on one S3 bucket:** S3 won't send the same event types for overlapping paths to two notification targets, so the two platforms must share the bucket's events through an SNS topic. See [Databricks and Snowflake on One S3 Root](docs/snowflake.md#databricks-and-snowflake-on-one-s3-root).

Three guides in [`docs/`](docs/) cover the consumer side. They use the common medallion terms: **Bronze** tables hold the files' rows as loaded, duplicates included; **Silver** tables hold each row's current version.

| Guide | What it covers |
|---|---|
| [Consuming the files](docs/consuming-the-files.md) | The layout, the file names, the publisher's columns, the dedupe rule, deletion markers, the publication log and the reconciliation query. Read it first, whichever platform you use. |
| [Databricks](docs/databricks.md) | A Unity Catalog external location with file events, Auto Loader into Bronze, `AUTO CDC` into Silver, reconciliation and recovery. |
| [Snowflake](docs/snowflake.md) | The storage integration, stage, file format and pipes, the generated `CREATE TABLE` script, MERGE or a dynamic table into Silver, reconciliation and recovery. |

The Snowflake table definitions are generated from the same declarations that write the files: [`docs/snowflake-create-tables.sql`](docs/snowflake-create-tables.sql).

---

## 2. How It Works

```mermaid
flowchart TD
    MG["MyGeotab"] --> FS

    subgraph ADAPTER["MyGeotab API Adapter"]
        FS["Feed, cache and location services"]
        MS["Database maintenance service"]
    end

    subgraph DB["Adapter database"]
        T[("Adapter tables<br/>public / dbo")]
        G[("Publisher's schema<br/>gcap")]
    end

    FS -->|rows| T
    FS -.->|"batch manifest rows,<br/>writer status"| G
    MS -.->|"maintenance requests,<br/>manifest purges"| G

    T -->|reads only| P
    G <-->|"reads the adapter's rows,<br/>writes its own tables"| P

    P["Cloud Analytics Publisher<br/>one per adapter database<br/>login geotabpublisher_client"]

    P -->|"Parquet files, publication log, marker"| CLOUD["S3 bucket or<br/>ADLS Gen2 file system"]
    P -->|"Parquet files, publication log, marker"| LOCAL["Local folder"]
    CLOUD --> C["Databricks Auto Loader<br/>or Snowflake Snowpipe"]
    LOCAL --> R["Spark, Trino or DuckDB on a share,<br/>or your own copy tool to cloud storage"]
```

The dashed arrows are written only with the adapter's switch on ([Section 3.2](#32-the-adapters-switch)); with it off, the adapter writes nothing to `gcap`.

### Change Capture

With the switch on, every adapter service that writes a table published from the manifest (all but the five small current-state tables below, which are published as whole-table snapshots) adds one small row to `gcap`'s **batch manifest** for each batch it commits, inside the same transaction as the batch. If the batch rolls back, so does its manifest row. The two location services, which update their rows without a transaction, record their intent instead, on a connection of their own, committed before each update starts, so that it is there whenever the update commits. The row says which table and service wrote the batch, how many rows it held, and the range of change stamps and dates it covered.

The publisher reads the manifest as a queue, table by table, reads each batch's rows back from the adapter's tables through indexes the tables already have, writes them out, and then deletes the manifest rows it has consumed. In normal operation the manifest holds only the last few minutes of batches.

Updates are captured as well as inserts: a reference table such as `Devices2` is published whenever the adapter's merge changes a row, and a trip, a duty status log or an exception event is published again whenever the adapter updates it.

### The Tables

29 adapter tables are published, every adapter data table except `EntityMetadata2`. Each can be switched off ([Section 3.6](#36-table-switches-and-re-exports)). They fall into five groups, which decide how a table is captured:

| Group | Tables | How it's published |
|---|---|---|
| Insert-only feeds | `LogRecords2`, `StatusData2`, `FaultData2`, `BinaryData2`, `AuditLogs2` | Every batch the adapter inserts. |
| Location tables | `FaultDataLocations2`, `StatusDataLocations2` | A row once the adapter's location service has filled in its coordinates. |
| Partitioned tables updated in place | `ChargeEvents2`, `DriverChanges2`, `DutyStatusLogs2`, `DVIRLogs2`, `DVIRDefects2`, `DVIRDefectRemarks2`, `ExceptionEvents2`, `FuelAndEnergyUsed2`, `ShipmentLogs2`, `Trips2` | Every batch the adapter merges: new rows and changed ones. |
| Reference tables | `Devices2`, `Diagnostics2`, `Groups2`, `Rules2`, `Users2`, `Zones2`, `ZoneTypes2` | Every batch the adapter merges, including rows its refreshes mark deleted. |
| Small current-state tables | `DeviceStatusInfo2`, `DutyStatusAvailabilities2`, `DiagnosticIds2`, `DefectSeverities2`, `RepairStatuses2` | A whole-table snapshot on an interval: hourly, daily or weekly by default. |

The first 17 are the adapter's partitioned tables; the other 12 are unpartitioned. The location tables are published as their own tables; a consumer joins them to `FaultData2` and `StatusData2` by `id`.

The columns are the adapter's own, under the same names on both engines, followed by four columns the publisher adds. The [SCHEMA_REFERENCE](SCHEMA_REFERENCE.md) lists every column with its Parquet type; the adapter's [SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md) explains what each one means. A column a customer added to an adapter table is never published.

### The Publish Cycle

All publishing happens in cycles, one at a time. A cycle starts `MaxFileDelaySeconds` (60 by default) after the previous one started, or at once if the previous one stopped at its cap with work left. Each cycle:

1. builds its files in the working directory: new batches from the manifest, and the next pages of any export, snapshot or repair in progress;
2. records them in `gcap`, with their names, before anything is written to the destination;
3. announces the cycle in the marker file at the destination, with a conditional write, so that a database later restored from before this point can't reuse the cycle's names;
4. writes the data files to the destination, each only if its name is free;
5. writes one publication log file listing what the cycle published;
6. updates the marker file at the destination, with a conditional write, recording what the cycle published;
7. saves its progress in `gcap` and purges the manifest rows it consumed.

A crash at any point is resumed at the first unfinished step on the next start, under the same file names. A file that reached the destination is kept, never written again.

A cycle stops taking work at 200 files or 1 GiB of built files, whichever comes first; the rest waits for the next cycle, which then starts at once.

### What Consumers Get

- **Parquet files**, one folder per table, in date folders `yyyy/MM/dd` by the UTC date on which each file's name was recorded, just before it was written, plus a `publication_log` folder laid out the same way.
- **At least once.** Every row's latest version arrives at least once, and every row of the insert-only tables arrives. Files can arrive in any order, and some rows arrive more than once by design (the first export overlaps the new data; snapshots repeat unchanged rows; repairs re-read).
- **One dedupe rule.** Keep, per key, the row with the highest (`_publisher_generation`, `_publisher_position`). Once the publisher has caught up, that gives the current version of every row the database holds.
- **Deletions are rows, not deletes.** A deleted row arrives as a new version carrying its table's deletion marker.
- **Nothing is deleted or rewritten** at the destination, apart from the marker and the publisher's temporary files. The lake keeps what the adapter database no longer holds, and needs its own retention.

The [consumer guide](docs/consuming-the-files.md) is the full contract.

### Generations

Some events reassign ids in the adapter database: a clear, a restore from a backup, or pointing the publisher at a different database. Rows written before and after such an event mustn't be merged as one history. So each run of publishing belongs to a **generation**, and every file and row carries its number in `_publisher_generation`.

- The marker file at the destination owns the generation number, so it never goes backwards. A new generation's number is the UTC time it started, as `yyyyMMddHHmmss`, and never below the previous one's plus one.
- A new generation publishes the database again (a full first start): a snapshot of every switched-on unpartitioned table, and each partitioned table as `InitialExport:From` says (all of it, from a date, or none), plus whatever the old generation's stream, repairs and switches hadn't published yet. Its rows supersede the old generation's under the dedupe rule. Rows dated before the cutoff that it doesn't publish keep the old generation's version in the lake, where the old generation published one, so an id the old database held and the new one doesn't publish again stays the old row. Rows that an unfinished first-start export or re-export of the old generation hadn't read yet, and that fall before the new cutoff (or all of them, for a table switched off at the start under a date or `None`; under `All`, switching the table on later exports all of it), are published by neither generation (a re-export's may have been published before it, by the old generation's stream or first start); the start warns, naming the table and the keys, and a re-export publishes them, once the table is switched on. Under `All`, the default, it publishes everything again.
- After the adapter's clear script, the publisher starts a new generation by itself. In every other case it **stops and asks** first ([Section 3.5](#35-generations-and-stop-and-ask)).

---

## 3. Operator Guide

### 3.1 Orders of Operations

The publisher, the adapter and the two schemas depend on each other, so the order of each operation matters.

#### Install

1. Bring the adapter and its database to **5.3.0.0** (the adapter's [upgrade guide](../MyGeotabAPIAdapter/docs/upgrade-guides/v5.3.0.0.md)).
2. Create the publisher's login ([Section 6](#6-database-logins-and-grants)).
3. Run `gcap`'s cumulative script ([Section 1.3](#13-database-setup)).
4. Turn the switch on (`AppSettings:CloudAnalyticsPublisher:EnableBatchManifest`) in the adapter, and restart it ([Section 1.4](#14-switch-on-the-batch-manifest-in-the-adapter)).
5. Deploy, configure and start the publisher ([Section 1.5](#15-deploy-and-configure-the-application)).
6. Set up your consumers ([Section 1.6](#16-set-up-your-consumers)). Databricks' Auto Loader takes the files already published on its first run. Snowflake's pipes load only files that arrive after their event notifications exist, so for Snowflake either create the pipes before step 5, or run the Snowflake guide's [backlog step](docs/snowflake.md#step-5-load-the-files-already-published) afterwards.

If you retire old partitions with the adapter's partition retirement utility, install this release's copy of it too (`MSSQL_PartitionRetirementUtility.sql` / `PG_PartitionRetirementUtility.sql`): only this release's copy holds back partitions the publisher still needs ([Section 3.7](#37-living-beside-the-adapters-maintenance)). The publisher logs a warning at every start while an older copy is installed.

#### Upgrade (later releases)

1. Stop the publisher, then the adapter.
2. Run the adapter database's upgrade script first, then `gcap`'s upgrade script if the release has one. A release that changes neither database has no scripts to run.
3. Deploy both applications.
4. Start the adapter, then the publisher.

The publisher refuses to start against an adapter database or a `gcap` version other than the one its release expects, so the two applications always move together.

#### Uninstall

1. Turn the switch off (`AppSettings:CloudAnalyticsPublisher:EnableBatchManifest`) in the adapter, and restart it ([Section 1.4](#14-switch-on-the-batch-manifest-in-the-adapter)).
2. Stop the publisher.
3. Run `gcap`'s uninstall script (`MSSQL_UninstallSchema.sql` / `PG_UninstallSchema.sql`) as an administrator, with `sqlcmd -b` or `psql -v ON_ERROR_STOP=1` as above. It drops `gcap` with everything in it and revokes the publisher's read rights on the adapter's tables. It changes nothing else.
4. Drop the publisher's login ([Section 6](#6-database-logins-and-grants)).

The uninstall script refuses, changing nothing:

- while the publisher holds its lease: its heartbeat was renewed within the last 10 minutes. A publisher that stopped cleanly releases the lease at once; one that crashed holds it for 10 minutes;
- while the adapter, with the switch on, shows a heartbeat within the last 10 minutes. An adapter that stopped cleanly doesn't count. The message names the machine.

The order matters: with the switch on, an adapter whose `gcap` disappears stops ([Section 3.2](#32-the-adapters-switch)).

The files already published stay at the destination. Remove them yourself if you no longer want them.

#### Clear the Adapter Database

The adapter's clear scripts (`MSSQL_ClearDatabaseScript.sql` / `PG_ClearDatabaseScript.sql`) empty the adapter's tables so that it starts again from scratch. With the publisher installed:

1. Stop the publisher and the adapter.
2. Run the adapter's clear script as its header describes. On PostgreSQL, run it with `psql -v ON_ERROR_STOP=1`; if it stops part-way, run it again until it completes.
3. Start the adapter, then the publisher.

The clear script first calls `gcap`'s reset routine, before it deletes anything. The reset empties the publisher's progress and marks the clear, and the publisher's next start begins a new generation on its own (reason `reset`) and publishes the database again from the start ([Generations](#generations)). The reset refuses while the publisher holds its lease, which stops the clear before anything is deleted: stop the publisher first.

Use this release's clear scripts. An older copy doesn't call the reset; the publisher notices the clear anyway, and stops and asks instead of carrying on ([Section 3.5](#35-generations-and-stop-and-ask)). If the clear happens while the publisher runs, the publisher stops at its next cycle (exit code 2) and its next start handles the clear.

### 3.2 The Adapter's Switch

`AppSettings:CloudAnalyticsPublisher:EnableBatchManifest` in the adapter's `appsettings.json` decides whether the adapter takes part. It is read only when the adapter starts (for an adapter split across machines, see the note in [Section 1.4](#14-switch-on-the-batch-manifest-in-the-adapter)).

| Setting | Default | Detail |
|---|---|---|
| `AppSettings:CloudAnalyticsPublisher:EnableBatchManifest` | `false` | With `true`, the adapter writes a batch manifest row for every batch it commits to a table published from the manifest (all but the five snapshot tables), records each service's status in `gcap`, asks the publisher to pause before its maintenance runs, and purges manifest rows that nothing has consumed (below). At start it checks `gcap`'s version, objects and rights, and refuses to start if a check fails. |
| `AppSettings:CloudAnalyticsPublisher:ManifestMaxAgeDays` | `30` | 1 to 365; a value outside that range is ignored and 30 is used. The age, in days, after which the adapter purges a manifest row that nothing has consumed. Used only with the switch on. |

**With the switch off**, the adapter does nothing in `gcap` and needs no `gcap` at all.

**With the switch on, `gcap` becomes part of the adapter's write path.** The manifest row is written in the same transaction as its batch (for the two location services, just before it, on a connection of their own). If `gcap` is dropped, or a grant revoked, while the adapter runs, the adapter's next batch fails and the adapter stops, as it does for any database error on its own tables. Nothing is lost: once `gcap` is repaired, or the switch is turned off and the adapter restarted, the adapter resumes from its last committed feed position. This is why the uninstall order turns the switch off first.

**The cost** is one small insert per batch, plus one status update per tracking write, inside transactions the adapter already runs. The throttle measurements in [Section 8](#8-how-it-was-tested-and-known-limits) found no effect on PostgreSQL, and a few per cent on SQL Server batches that overlap an export.

**The safety net.** The publisher deletes the manifest rows it has consumed every cycle. If it stops for a long time, the manifest grows. Once an hour, outside its maintenance pause, the adapter purges rows older than `ManifestMaxAgeDays`, in small chunks, records what each chunk covered, and logs a warning naming the tables. When the publisher comes back it reads those records and re-reads the rows they covered from the adapter's tables (a **repair**), so nothing is lost unless the rows themselves have left the adapter's tables by then. In normal operation the publisher consumes within minutes and the purge finds nothing.

**The adapter restarted with the switch off.** If the adapter is restarted with the switch off (or an older adapter version writes to the database), its rows have no manifest entries. The publisher detects this from the adapter's service tracking, opens a repair for each service's tables, reading back `RepairLookbackDays` (30 by default), logs a warning every hour while the repair stays open, and finishes the repair once the adapter runs with the switch on again or stops writing. A row written in that time but dated more than `RepairLookbackDays` earlier, such as data a device buffered for months, may be missed; the gap's warning and its `gap` event say so.

**One service in two adapters at once.** Each table's batches are published in manifest order, which, while one adapter runs the service that writes the table, is the order they committed in. A second adapter running the same service against the same database at once, possible only with the adapter's `DisableMachineNameValidation` on (container deployments), can commit its batches out of order with the first one's, and publishing on could skip one for good. So while two adapters both run the same service, each with it enabled and refreshing its writer status within 10 minutes, the publisher holds the tables that service writes: their new batches, exports and repairs wait, unread and unconsumed, while every other table publishes as usual. It logs a warning naming the machines, then hourly, and resumes by itself once only one adapter runs the service: at once after a clean stop, or 10 minutes after a crashed adapter's last heartbeat. Nothing is lost while a table is held; consumers see only the delay. An adapter that starts while a cycle is being built makes the publisher discard that cycle and build it again at once, even when the other adapter, or the new one itself, has stopped by then, as in a rolling deploy: the next cycle holds the service while two adapters run it, or publishes it as usual once one remains, the stopped adapter's batches committed. Two adapters that share one machine name share one writer status, so the publisher can't tell them apart.

**If you stop publishing for good**, uninstall `gcap` ([Section 3.1](#31-orders-of-operations)) rather than leave the switch on with no publisher. Until then, the manifest keeps holding back partition retirement ([Section 3.7](#37-living-beside-the-adapters-maintenance)) for up to `ManifestMaxAgeDays`.

### 3.3 Monitoring

#### Logs

The publisher logs through NLog, to `LOG-Cloud_Analytics_Publisher.log` and the console, at `Info` and above ([Section 4.5](#45-nlogconfig)). It logs:

- **at start:** its version, the destination (never a credential), the checks it ran and the generation it publishes under;
- **every cycle that publishes something:** for example `Cycle 1234 published 6 file(s), 18311 row(s) and 1904388 byte(s), with 0 other event(s), in log 1234. Backlog at its start: LogRecords2 41 s, StatusData2 38 s, Trips2 52 s.`
- **warnings** for gaps, shortfalls, purged batches, writes the adapter didn't announce, a service running in two adapters at once ([Section 3.2](#32-the-adapters-switch)), an old retirement utility, a table on SQL Server without the index that serves its reads well, and a stale lease taken over;
- **errors** for failures, each with what it will do next.

No connection string, password or key is ever logged.

#### Lag

**The backlog age is the lag to watch.** For each table with work waiting, the cycle line gives the age, on the database's clock, of its oldest batch not yet published. At the default 60-second delay it stays around a minute or two. A table with a longer delay of its own shows `(waiting for its delay)`, and a table held because two adapters run its service at once ([Section 3.2](#32-the-adapters-switch)) shows `(held: two copies of <service>)`, with no age. An age that keeps rising means the publisher is falling behind, can't reach the destination, or is paused by the adapter's maintenance.

**At very large fleets, the location tables' reads take most of each minute on SQL Server.** Reading the changes to `FaultDataLocations2` and `StatusDataLocations2` costs far more per row published than the other tables do. Scaled from tests at 4,000 devices to a fleet of about 20,000 devices pulling every feed (the MyGeotab API Adapter README's sizing example), those reads would take about 35-58 seconds of each minute on SQL Server, and about 13-23 seconds on PostgreSQL. At that size or larger, on SQL Server, the publisher can fall behind on those tables: their backlog age rises past a minute or two. It lags rather than fails: a publisher behind reads the waiting changes in larger groups, which cost less per row, so the lag stays at minutes.

#### Gaps

Every loss the publisher can see is reported twice: as a warning in its log, and as a `gap` event in the publication log, with the table, the key range and the counts. The event's `reason` says which:

| Reason | What happened | What the publisher does |
|---|---|---|
| `purged before publication` | The adapter's safety net purged manifest rows that nothing had consumed for `ManifestMaxAgeDays`. | Re-reads the rows they covered (a repair). |
| `written without announcement` | The adapter wrote with the switch off. | Re-reads that service's tables over the period (a repair). |
| `missing from the adapter database` | A batch's rows weren't all there when read: an insert-only or location table returned fewer rows than the batch recorded, for example because their partition was retired first. | Nothing can be re-read; the event records the counts. |
| `cleared before publication` | The adapter database was cleared while a cycle was pending, and a file's rows were deleted before it could be written. | Nothing can be re-read; the event records the file's key range and row count. |

A repair of writes made without announcement reads the period's rows by their change stamps, with 15 minutes' margin either side, and by their own dates from `RepairLookbackDays` before the period to one day after its end, for a device whose clock runs ahead. Its warning, and the `gap` event's `detail` (`not_guaranteed`), name what falls outside those bounds.

#### Generations

The log's start lines name the generation, and every `generation_started` event in the publication log gives its `reason`: `first publish`, `reset` (after the adapter's clear script) or `confirmed` (an operator confirmed a stop-and-ask).

### 3.4 Exit Codes and Restarts

| Exit code | Meaning | What to do |
|---|---|---|
| `0` | A clean stop: a service stop, SIGTERM or Ctrl+C. The publisher starts no new work, cancels its reads, releases its lease and exits. Uploads cut short are redone safely at the next start. | Nothing. |
| `1` | **The start was refused:** a setting, the working directory (another publisher uses it, or it can't be written), a database version, a right, the adapter's switch not on ([Section 1.4](#14-switch-on-the-batch-manifest-in-the-adapter)), a stop-and-ask, or another start-up check failed. The log names every problem. | Fix what the log names. A service manager restarts it, and it refuses again until the problem is fixed. |
| `2` | **Stopped at once while running**, because carrying on could publish something wrong: another publisher took its lease, the marker at the destination changed under it, or the adapter database was cleared or replaced while it ran. A failure in the last start-up steps, after the lease was taken, also ends with exit code 2. An unexpected error while publishing doesn't: it is logged and retried, as below. | Read the log. After a clear, the next start handles it by itself. |

**On Windows**, the service manager reads the exit code as a Windows error number, so the System log's event 7023 says *Incorrect function* for exit code 1 and *The system cannot find the file specified* for exit code 2. They mean the codes above; the publisher's own log says why it stopped.

A service manager should restart the publisher after any non-zero exit (`Restart=always`, or the `sc.exe failure` and `sc.exe failureflag` lines in [Section 1.5](#15-deploy-and-configure-the-application)). Each start resumes from `gcap` and the marker, so a restart costs no data.

**To stop a Windows service that keeps refusing to start** while you fix the problem, disable it (`sc.exe config CloudAnalyticsPublisher start= disabled`): between restarts it is rarely in a state that accepts `sc.exe stop`, and its recovery actions start it again. Once the problem is fixed, set it back with `sc.exe config CloudAnalyticsPublisher start= auto` and start it. On Linux, `systemctl stop` stops it.

**At start,** a step that fails (the database unreachable, the destination's probe refused, and the checks above) refuses the start with exit code 1, and the service manager starts it again.

**Once it's running, failures that can recover don't stop the publisher.** It logs an error and retries, waiting 5 seconds at first and doubling up to 5 minutes:

- the database is unreachable, or a read times out or is chosen as a deadlock victim;
- the destination is throttling, times out, or returns a server error;
- the destination refuses access, no AWS credentials are found, or the bucket or container is missing: logged as an error and retried every 5 minutes, until you fix it. Meanwhile the manifest backs up, and the adapter's safety net protects the adapter ([Section 3.2](#32-the-adapters-switch));
- the working directory is full;
- any other unexpected error while publishing, logged at Error with its details.

A crash inside the native Parquet library ends the process instead of raising an error; the service manager restarts it, and it resumes.

### 3.5 Generations and Stop-and-Ask

At every start the publisher compares what `gcap` remembers with the marker file at the destination. Most starts find them in step and carry on. After the adapter's clear script, it starts a new generation by itself. In the other cases below, publishing on could reuse file names consumers have already seen, or leave rows out, so it **stops and asks**: it refuses to start (exit code 1) and logs what it found.

| Finding | Usual cause |
|---|---|
| The destination has no marker, though this database has published before. | A new, emptied or wrong destination. |
| The marker names another database or another destination. | Two databases pointed at one destination, a new adapter database, or the wrong settings. |
| The marker's MyGeotab database name differs from the adapter's. | The adapter now pulls from another MyGeotab database. |
| The adapter database's oldest `MyGeotabVersionInfo2` row changed. | An older clear script emptied the database without calling the reset. |
| The marker is behind what this database already applied. | The destination was restored from a snapshot or to a point in time. |
| The database is behind what the marker records, or the marker announces a cycle the database doesn't know. | The adapter database was restored from a backup taken before the destination's latest files. |
| A file name at the destination holds another file's content. | Another database publishes here, or a restore. |

#### Confirming

The refusal ends with what to do:

> *If the settings point at the wrong adapter database or the wrong destination, correct them and restart. Otherwise, to start a new generation here, set OverrideSettings:ConfirmNewGeneration to `<code>` and restart the publisher.*

1. Read the findings. If the publisher is pointed at the wrong database or destination, correct `DatabaseSettings` or `PublisherSettings:Destination` and restart. Don't confirm.
2. Otherwise, copy the 10-character code into `OverrideSettings:ConfirmNewGeneration` and restart.
3. The publisher starts a new generation (reason `confirmed`) and publishes the database again under it: a snapshot of every switched-on unpartitioned table, each partitioned table as `InitialExport:From` says, and whatever the old generation's stream, repairs and switches hadn't published yet. Under `All`, the default, that is everything. With a date or `None`, rows dated before the cutoff aren't published again and keep the old generation's version in the lake, where the old generation published one, so an id the old database held and the new one doesn't publish again stays the old row; the start then logs a warning saying so: *Generation `<number>` starts (reason 'confirmed') with PublisherSettings:InitialExport:From `<value>`: rows of the partitioned tables ... aren't published again under it ...*. To make the lake match a restored or replaced database exactly, set `InitialExport:From` to `All` before confirming. Each unfinished repair or switch export of the old generation whose unread keys the new generation folds in is named in a warning of its own. So is each unfinished first-start export or re-export of a partitioned table whose unread rows fall before the new cutoff, or of a table switched off at the start under a date or `None` (under `All`, switching it on later exports all of it): neither generation publishes them (a re-export's rows may have been published before, by the old generation's stream or first start), and the warning names the re-export that would, after switching the table on if it's off.
4. Remove the code from the settings afterwards. Once the new generation has started it matches nothing, and the publisher logs at each start that it can be removed.

The code approves only the situation it was issued for: it is derived from the findings, the database's identity and the marker's state. If anything changes, the publisher stops and asks again with a new code, and says that the setting holds a code for another situation.

**What consumers see.** The old generation's files stay at the destination, and the new generation's rows supersede them under the dedupe rule. One case needs the consumer's action: after the destination was **emptied or replaced**, reset the consumer's tables and checkpoints (the [consumer guide](docs/consuming-the-files.md#generations) explains why).

### 3.6 Table Switches and Re-exports

#### Switching a Table Off or On

Each published table has a switch under `PublisherSettings:Tables`, all `true` by default. Changes take effect at the next start.

**A table switched off** gets no more files. Its batches are still consumed every cycle, without being read, so the manifest doesn't pile up; the publisher remembers the lowest date among them. Any export, snapshot or repair of the table in progress is abandoned. The change is recorded in `gcap` and logged.

**A table switched back on** is exported again, as one table, under the current generation: from the earlier of `InitialExport:From` and the lowest date it skipped while off, so the lake gets what it missed. Its new batches carry on from where its stream stands.

#### Re-exporting Tables on Request

A re-export publishes named tables again from the adapter database, for example after a consumer lost a table. Set `PublisherSettings:Reexport` and restart:

```json
"Reexport": {
  "RequestId": "2026-11-02-trips",
  "Tables": [ "Trips2", "ExceptionEvents2" ],
  "From": "2026-01-01"
}
```

- `RequestId` is any text up to 100 characters. A request runs once per id: at the next start the publisher registers one run per table, and at every later start, a clear included, it logs the same id as already run and does nothing. Use a new id for each request.
- `Tables` must name at least one table. A request that names a switched-off table refuses the start.
- With `RequestId` empty, `Tables` and `From` ask for nothing. If `Tables` names a table or `From` a date then, as is usual after a request ran and its id was cleared, the publisher logs a warning at each start saying they are ignored.
- `From` is `All` or a date (`yyyy-MM-dd`). For a partitioned table it is compared with the table's partition key, such as `DateTime` or `Start`. An unpartitioned table is always published whole, as a snapshot.

The re-exported rows carry new file names, so a consumer that remembers the earlier files still ingests them. They are duplicates under the dedupe rule, and harmless.

#### Known Limitations

- **A table switched on in a release that adds it.** If an upgrade that adds a published table lands between the moment the publisher reserved run numbers in the marker and the moment it recorded them in `gcap`, switching that table on fails each cycle's plan until the table is switched off again. The error names the table. It needs an upgrade that adds a table, so it can't arise in this first release; it is listed so the message is recognisable later.
- **A repair waits for its table's next batch.** A repair of rows that the adapter wrote with the switch off ([Section 3.2](#32-the-adapters-switch)) is published only after the table's stream has a later batch, so that the repair's rows rank above everything the stream published before. If the service that writes the table has stopped for good, the repair waits, and holds that table's partitions back from retirement from its lowest date, until a batch comes.

### 3.7 Living Beside the Adapter's Maintenance

#### The Maintenance Pause

The adapter's automated database maintenance (see the adapter README's [3.6 Automated Database Maintenance](../MyGeotabAPIAdapter/README.md#36-automated-database-maintenance)) pauses the adapter's own services before some of its runs. With the switch on, it asks the publisher to pause too, through the row in `gcap.MaintenanceRequest`, and waits for the publisher's acknowledgement, which the publisher records in `gcap.PublisherLease`:

| Adapter run | How long it waits for the publisher |
|---|---|
| Level 1 | It pauses nothing. |
| Level 2 | Up to 5 minutes (a fixed wait), as for the adapter's own services. If the publisher hasn't paused by then, Level 2 is skipped and logged as a failed run. |
| The periodic partition run | At most 10 minutes. Past that it logs a warning naming the publisher's machine and proceeds once the adapter's own services have paused, which it waits for at most 15 minutes; past that the run fails, is attempted again 60 minutes later, and releases the request. |
| The partition run at the adapter's start | Up to 5 minutes (a fixed wait), then it proceeds anyway with a warning, because partitions must exist before the services write. |

**While paused**, the publisher starts no read of an adapter table, and cancels the reads in progress; their rows are simply read again afterwards. It keeps writing files it has already built, its own `gcap` rows and the marker. It resumes when the adapter releases the request, or when the request hasn't been refreshed for 10 minutes (the adapter crashed mid-run).

**A publisher that can't pause** within 60 seconds (a read that won't cancel) records that it is overdue and logs an error, and the adapter stops waiting for it. A publisher that isn't running isn't waited for. Either way, the publisher can't hold the adapter's maintenance up for long.

#### Partition Retirement

The adapter's [partition retirement utility](../MyGeotabAPIAdapter/docs/partition-retirement-utility.md) removes old partitions from the adapter's tables. Rows it removes before the publisher has published them would never reach the lake. So this release's copy of the utility reads `gcap`'s `RetirementHold` view and **refuses to retire a partition the publisher may still need**. Its message names each table held, the date it is held from, the reason, and the latest cutoff that would pass.

| Hold reason | Meaning |
|---|---|
| `unpublished batches` | Manifest batches the publisher hasn't consumed yet. |
| `purged batches awaiting repair` | Batches the adapter's safety net purged, whose repair hasn't run yet. |
| `writer gap awaiting repair` | Writes the adapter made with the switch off, not yet turned into a repair. Held from `0001-01-01 00:00:00`: every row of that table is still needed. The publisher converts these every cycle, so it is seen mostly while the publisher is stopped. |
| `export in progress` | An export registered or running, held from the period it has reached. |
| `repair in progress` | A repair registered or running, held from its lowest date. |

The ways forward, which the refusal names:

1. **Let the publisher catch up.** Stop the adapter (the utility needs it stopped anyway), start the publisher, wait until its backlog is empty and the hold has moved, stop it, and run the utility again.
2. **Retire up to the reported cutoff** instead.
3. **Override:** on PostgreSQL pass `true` as `fnAdapterPartitionRetirement`'s third argument, `"AcknowledgeUnpublishedRows"`; on SQL Server pass `@AcknowledgeUnpublishedRows = 1` to `spAdapterPartitionRetirement_SwitchOut`. The run proceeds and warns. Rows retired this way from the insert-only and location tables are reported by the publisher as a gap; from the tables updated in place, the loss can't be seen, which is why it is your explicit choice.

Dry runs (the PostgreSQL function without `"Execute"`, SQL Server's `_Preview` and `_SwitchOut`'s dry run) report the same holds without refusing. Without `gcap`, the utility behaves exactly as before. An installation that no longer publishes should uninstall `gcap` ([Section 3.1](#31-orders-of-operations)), after which nothing is held.

Rows already retired before they were published are not recovered by this release.

#### The Manifest Safety Net

The adapter's hourly purge of unconsumed manifest rows ([Section 3.2](#32-the-adapters-switch)) logs, in the adapter's log:

> *the Cloud Analytics Publisher's batch manifest held rows that nothing had consumed for more than 30 day(s), so they were purged, and what they covered was recorded for the publisher to repair.*

followed by the tables and counts. Seeing it means the publisher was stopped, or falling behind, for that long. The publisher repairs the purged ranges when it next runs, and reports each as a `gap` event with reason `purged before publication`.

### 3.8 The Run History Grows

The publisher keeps one small row for every export, snapshot and repair it runs, in `gcap.ExportRun`, until the adapter database is cleared (the clear script's reset empties the table) or the `gcap` schema is uninstalled. It is the one `gcap` table that grows by design. At the default snapshot intervals that is about 18,000 rows a year, about 4.2 MB a year on either engine. Every other `gcap` table is emptied as work completes, or holds a few rows per table or service. Writer statuses (`gcap.WriterStatus`, one row per service and machine the adapter has run on) are removed by the publisher once their heartbeat is more than 7 days old, except each service's last announcers (the row with the latest announced tracking stamp, and any row whose stamp equals the service's tracking row's), which the adapter's start check needs, so machines that come and go, such as containers whose names change, leave no rows behind.

The publisher reads each table's latest finished run, so don't delete rows from this table by hand. A tested clean-up statement may be given in a later release.

### 3.9 Rules for the Destination

- **One root per adapter database, one publisher per root.** The marker at the root records which database publishes there, and the publisher stops and asks if another one appears. It is a good idea to end the root with the MyGeotab database's name, such as `s3://analytics/mygeotab/<database>/`, so roots stay apart when several databases publish into one bucket.
- **Never restore a destination in place** from a snapshot, a backup or a storage account's point-in-time restore. The restored marker would be behind what the database has applied, and its next file names would repeat names consumers have already seen. The publisher detects this and stops and asks.
- **Nothing else writes under the root.** Don't put other files in the table folders, and never edit or delete anything under `_publisher/`.
- **Retention is yours.** The publisher never deletes or rewrites a published file. The lake keeps rows the adapter database no longer holds (retired partitions, a cleared or restored database), which is often the point; any retention you apply must leave `_publisher/` alone.

---

## 4. Configuration Guide

The publisher reads `appsettings.json` once, when it starts; a change takes effect at the next start. It validates every setting and refuses to start with a list of every problem it found, each naming its key: a value of the wrong kind or out of range, a required setting that's missing or still holds its shipped placeholder (`<...>`), an unknown table name, and any key under `PublisherSettings` it doesn't know. Numbers and dates are read the same way whatever the host's culture.

Names chosen from a fixed list (`DatabaseProviderType`, `Destination:Type`, `AdlsGen2:Credential`, and table names) are matched without regard to case, and surrounding whitespace is ignored.

### Environment Variables

Any setting can be supplied as an environment variable instead, with double underscores (`__`) for the JSON nesting levels. Environment variables take precedence over `appsettings.json`. The connection string is the one secret the publisher's settings hold:

```powershell
$env:DatabaseSettings__DatabaseConnectionString = "Server=<Server>;Database=geotabadapterdb;User Id=geotabpublisher_client;Password=<Password>;MultipleActiveResultSets=True;TrustServerCertificate=True"
```

```ini
[Service]
Environment="DatabaseSettings__DatabaseConnectionString=Server=<Server>;Port=<Port>;Database=geotabadapterdb;User Id=geotabpublisher_client;Password=<Password>"
```

The storage destinations take no secret in the settings at all; see [Section 5](#5-destinations).

### 4.1 OverrideSettings

```json
"OverrideSettings": {
  "DisableMachineNameValidation": false,
  "ConfirmNewGeneration": ""
}
```

| Setting | Default | Description |
|---------|---------|-------------|
| `DisableMachineNameValidation` | `false` | The publisher holds a lease on the adapter database, renewed every 30 seconds, so that only one publisher runs against it. A lease with no heartbeat for 120 seconds is stale. A stale lease that names another machine is taken over only when this is `true`; it is logged as a warning at every start. Set it only where the machine name changes at every start, as a container's can, and make sure no other publisher runs against the same database. |
| `ConfirmNewGeneration` | empty | The code from a stop-and-ask refusal, to start a new generation in exactly that situation. Remove it once the new generation has started. See [Section 3.5](#35-generations-and-stop-and-ask). |

> [!WARNING]
> Two publishers against one adapter database would each consume batches the other hasn't published. The lease prevents it; `DisableMachineNameValidation` weakens that protection.

### 4.2 DatabaseSettings

```json
"DatabaseSettings": {
  "DatabaseProviderType": "SQLServer",
  "DatabaseConnectionString": "Server=<Server>;Database=geotabadapterdb;User Id=geotabpublisher_client;Password=<Password>;MultipleActiveResultSets=True;TrustServerCertificate=True"
}
```

| Setting | Description |
|---------|-------------|
| `DatabaseProviderType` | `SQLServer` or `PostgreSQL`. Required. |
| `DatabaseConnectionString` | The connection string of the **publisher's own login**, `geotabpublisher_client` ([Section 6](#6-database-logins-and-grants)), to the adapter database. Required. Never logged. PostgreSQL form: `Server=<Server>;Port=<Port>;Database=geotabadapterdb;User Id=geotabpublisher_client;Password=<Password>` |

The publisher normally uses three connections at a time: one for reads, one for its own `gcap` writes, and one for its lease and the maintenance handshake. On PostgreSQL, ending a read that won't cancel opens one more, briefly.

### 4.3 PublisherSettings

#### Destination

```json
"Destination": {
  "Type": "Local",
  "S3": { "Bucket": "<Bucket>", "Prefix": "", "Region": "<Region>", "Profile": "" },
  "AdlsGen2": {
    "AccountName": "<AccountName>", "FileSystem": "<FileSystem>", "Directory": "",
    "Credential": "ManagedIdentity", "ManagedIdentityClientId": "",
    "DfsEndpoint": "", "BlobEndpoint": "", "AuthorityHost": ""
  },
  "Local": { "RootPath": "<RootPath>" }
}
```

| Setting | Description |
|---------|-------------|
| `Type` | `S3`, `AdlsGen2` or `Local`. Required. Only the chosen type's section is read; the others may keep their placeholders. |
| `S3:Bucket` | The bucket's name. Required for S3. |
| `S3:Prefix` | The root's prefix within the bucket, such as `mygeotab/mydatabase`: names separated by `/`, with no empty, `.` or `..` segment and no backslash. A leading or trailing `/` is ignored. Empty for the bucket's top level. |
| `S3:Region` | The bucket's region, such as `us-east-1`. Required for S3, and never corrected automatically: a wrong region fails at once with a message saying so, and so does a region name AWS doesn't have, such as `us-east1`, whose endpoint's host name doesn't resolve (the message names this setting). A name this build of the publisher doesn't know is logged as a warning at start and used all the same, so that a region newer than the build works. AWS GovCloud is a region. |
| `S3:Profile` | A named profile from the shared AWS credentials or config file of the account the publisher runs as. Empty to use the AWS default credential chain. |
| `AdlsGen2:AccountName` | The storage account's name: 3 to 24 lowercase letters and digits, as Azure requires. Required for ADLS Gen2. |
| `AdlsGen2:FileSystem` | The file system's (container's) name: 3 to 63 lowercase letters, digits and hyphens, starting and ending with a letter or digit, with no two hyphens in a row, as Azure requires. Required for ADLS Gen2. |
| `AdlsGen2:Directory` | The root directory within the file system, under the same rules as `S3:Prefix`. Empty for the file system's top level. |
| `AdlsGen2:Credential` | `ManagedIdentity`, `WorkloadIdentity`, `EnvironmentServicePrincipal` or `AzureCli`. Required for ADLS Gen2; there is no default chain. |
| `AdlsGen2:ManagedIdentityClientId` | A user-assigned managed identity's client id (a GUID). Empty for the system-assigned identity. |
| `AdlsGen2:DfsEndpoint` | The Data Lake endpoint, an `https://` address: the address alone; a user name, query or fragment is refused. Empty for the public cloud's, `https://<AccountName>.dfs.core.windows.net`. |
| `AdlsGen2:BlobEndpoint` | The Blob endpoint, an `https://` address: the address alone; a user name, query or fragment is refused. Empty to derive it from the Data Lake endpoint, with `.dfs.` replaced by `.blob.` in the host name. |
| `AdlsGen2:AuthorityHost` | The Entra ID authority, an `https://` address: the address alone; a user name, query or fragment is refused. Empty for the public cloud's. Not used by `ManagedIdentity`. |
| `Local:RootPath` | The folder files are published to: a full path, on a local disk or a network share. Required for Local. It is created, with any missing parent folder, if it doesn't exist. A trailing slash makes no difference, and on Windows forward slashes and backslashes both work. In `appsettings.json` each backslash is written twice. Examples: `"D:\\CloudAnalytics\\lake"` or `"D:/CloudAnalytics/lake"` (Windows), `"\\\\fileserver\\analytics\\lake"` (a network share), `"/var/lib/cloudanalytics/lake"` (Linux or macOS). |

[Section 5](#5-destinations) covers each destination's authentication, permissions and limits.

#### Tables

```json
"Tables": {
  "LogRecords2": true,
  "StatusData2": true,
  ...
  "RepairStatuses2": true
}
```

One switch per published table, all 29 `true` by default. A table not listed is published. A name that isn't a published table refuses the start. See [Section 3.6](#36-table-switches-and-re-exports) for what switching a table off and back on does.

#### Files

```json
"Files": {
  "MaxFileDelaySeconds": 60,
  "TargetFileSizeMB": 128,
  "TableOverrides": {
    "LogRecords2": { "MaxFileDelaySeconds": 300 }
  }
}
```

| Setting | Default | Range | Description |
|---------|---------|-------|-------------|
| `MaxFileDelaySeconds` | `60` | 1-3600 | The longest a batch waits before its file is written. It is also the cycles' cadence: a cycle starts this many seconds after the previous one started. |
| `TargetFileSizeMB` | `128` | 1-1024 | The size at which a file is cut. Most stream files are cut by the delay long before they reach it; it matters for snapshots and for catching up after an outage. |
| `TableOverrides:<table>:MaxFileDelaySeconds` | the global value | 1-3600 | A table's own delay, **at least the global one**: a shorter one refuses the start, since no table publishes faster than the cycles run. |
| `TableOverrides:<table>:TargetFileSizeMB` | the global value | 1-1024 | A table's own size. |

**How many files.** At the default delay a table with steady traffic gets about one stream file a minute: up to 1,440 a day in its day folder, plus any cut for size. A longer delay gives fewer, bigger files, at the cost of freshness. Exports are paced (`Runs:MaxRowsPerSecond`, below) and each export file holds at most one cycle's worth of rows: about 21 MB of `LogRecords2` at the defaults, well below the 128 MB target.

#### Snapshots

```json
"Snapshots": {
  "IntervalMinutes": {
    "DeviceStatusInfo2": 60,
    "DutyStatusAvailabilities2": 60,
    "DiagnosticIds2": 1440,
    "DefectSeverities2": 10080,
    "RepairStatuses2": 10080
  },
  "ReferenceSnapshotIntervalMinutes": 0
}
```

| Setting | Default | Range | Description |
|---------|---------|-------|-------------|
| `IntervalMinutes:<table>` | as shown | 1-10080 | How often each of the five small current-state tables is published whole. A snapshot is due once its interval has passed since the last one started. Only these five tables can be set here. Status and fault data that use a diagnostic id first seen after the latest `DiagnosticIds2` snapshot reach the lake before that id does (up to a day, by default): consumers join `DiagnosticIds2` with a LEFT JOIN ([References Between Tables](docs/consuming-the-files.md#references-between-tables)), or set a shorter interval here. |
| `ReferenceSnapshotIntervalMinutes` | `0` | 0-10080 | An optional whole snapshot of the seven reference tables (`Devices2` to `ZoneTypes2`) on this interval, on top of their batches. `0` is off. |

#### InitialExport

```json
"InitialExport": {
  "From": "All",
  "EnableWindow": false,
  "WindowStartTimeUTC": "2020-06-23T06:00:00Z",
  "WindowMaxMinutes": 60
}
```

| Setting | Default | Description |
|---------|---------|-------------|
| `From` | `All` | How much history a first start (the first publish to a destination, and every new generation) exports: `All`, everything the database holds; a date, `yyyy-MM-dd`, rows of the 17 partitioned tables whose partition key is on or after it; or `None`, no history for those 17, which start with new data only. The 12 unpartitioned tables are always published whole. A row dated before the cutoff but written after the switch went on still arrives through its batch. |
| `EnableWindow` | `false` | Run exports only within a daily window. Snapshots and repairs also run outside it. |
| `WindowStartTimeUTC` | `2020-06-23T06:00:00Z` | The window's daily start, as a UTC date and time of which only the time of day is used. Required when `EnableWindow` is `true`. |
| `WindowMaxMinutes` | `60` | 1-1440. The window's length. |

`From` applies to every new generation, not only the first: a generation confirmed after a stop-and-ask, or started after a clear, exports the partitioned tables as it says ([Section 3.5](#35-generations-and-stop-and-ask)).

#### Runs

| Setting | Default | Range | Description |
|---------|---------|-------|-------------|
| `Runs:MaxRowsPerSecond` | `10000` | 1-10,000,000 | The most rows a second that all exports, snapshots and repairs read from the adapter's tables together. New batches aren't counted. Repairs go first within it, then interval snapshots, then the rest. It is a ceiling, not a promise. |

The default comes from a throttle measurement: the adapter's batch times, with and without an export running, on both engines. On PostgreSQL no effect showed. On SQL Server a batch that overlapped an export burst was a few per cent slower, the same at 10,000 as at 20,000 rows a second. Lowering the rate shortens nothing but each burst, and lengthens the export.

#### Reexport

| Setting | Default | Description |
|---------|---------|-------------|
| `Reexport:RequestId` | empty | A new id re-exports the listed tables once. At most 100 characters. Empty: no request. |
| `Reexport:Tables` | `[]` | The tables to export again, such as `["LogRecords2", "Trips2"]`. Required when `RequestId` is set. |
| `Reexport:From` | `All` | `All` or a date, `yyyy-MM-dd`. |

Without a `RequestId`, `Tables` and `From` are ignored; if `Tables` names a table or `From` a date, each start logs a warning saying so.

See [Section 3.6](#36-table-switches-and-re-exports).

#### Repairs

| Setting | Default | Range | Description |
|---------|---------|-------|-------------|
| `Repairs:RepairLookbackDays` | `30` | 1-3650 | How far back, by the rows' own dates, a repair of writes made with the switch off reads ([Section 3.2](#32-the-adapters-switch)). A longer lookback catches older buffered data, at the cost of a longer read, and holds those dates back from partition retirement while the repair is open. |

#### WorkingDirectory

| Setting | Default | Description |
|---------|---------|-------------|
| `WorkingDirectory` | empty | Where files are built before they are written to the destination. Empty: a `work` folder beside the executable. A relative path is resolved against the executable's folder. A trailing slash makes no difference, and on Windows forward slashes and backslashes both work. In `appsettings.json` each backslash is written twice. Examples: `"D:\\CloudAnalytics\\work"` or `"D:/CloudAnalytics/work"` (Windows), `"/var/lib/cloudanalytics/work"` (Linux or macOS), `"build"` (a `build` folder beside the executable). |

Each cycle builds its files in a `cycle-<number>` folder there and deletes it once the cycle is saved; start-up deletes any a crash left. Before any database step, start-up creates the folder, checks that it can write there, and holds a `publisher.lock` file in it, open, while the publisher runs: a second publisher using the same folder refuses to start (exit code 1). Only the `cycle-<number>` folders, the lock and a moment's probe file are the publisher's, so other files there are safe. On Linux and macOS the lock is advisory, honoured by other publishers but not by other programs, and on an NFS share without lock support it may not hold, so give each publisher its own folder anyway. A cycle builds at most 1 GiB of files, more only when a single batch is larger (the first load of a large `Zones2`, for example), so allow at least that much free space. A full disk is logged as an error and retried. A working directory at or inside a local destination's root is refused at start.

### 4.4 Fixed Values

These are constants in this release, not settings. They are listed because they show up in behaviour and logs.

| Value | What it is |
|---|---|
| 200 files or 1 GiB | A cycle stops taking work at whichever comes first. |
| 4 | Uploads at once. |
| 10,000 rows | A run's read page. |
| 50,000 rows | The most rows of new batches grouped into one read. |
| 30 s / 300 s | A read's lock timeout and statement timeout. A read that times out is split into smaller key ranges and retried. |
| 5 s / 30 s / 120 s | The coordinator's poll, the lease's heartbeat, and the age at which a lease is stale. |
| 60 s | How long the publisher may take to acknowledge a maintenance request before it reports itself overdue. |
| 10 minutes | A maintenance request not refreshed for this long is abandoned; the reset and uninstall scripts treat a lease renewed within it as a running publisher. |
| 5 s to 5 minutes | The back-off between retries, doubling. |
| 1 day | How far past a writer gap's end its repair reads keys, for rows a device dated ahead of the time they were written. |
| 7 days | A writer status with no heartbeat for this long is removed, unless it's one of its service's last announcers. |

### 4.5 nlog.config

The shipped `nlog.config` writes to `LOG-Cloud_Analytics_Publisher.log` and, for NLog's own errors, `LOG-Cloud_Analytics_Publisher-internal.log`. NLog resolves the log's relative name against the application's base folder, and the internal log's path starts with that folder (`${basedir}`), so **both files land beside the executable**, however the publisher was started. The log rolls at 5 MB and daily, keeping up to 100 archives beside it, in pipe-separated columns with a header. Logging is at `Info` and above, to both the file and the console. Give them absolute paths if you would rather the logs lived somewhere else.

**Which `appsettings.json` is read.** The settings come from the host's content root, which isn't always the executable's folder: run by hand, it's the current folder; as a Windows service, the deployment folder; under systemd or launchd, the unit's `WorkingDirectory`. Run the publisher from its own folder, and set the service's working directory to it, as the examples in [Section 1.5](#15-deploy-and-configure-the-application) do. (`PublisherSettings:WorkingDirectory` is a different thing: where files are built.)

---

## 5. Destinations

Every destination meets the same rules:

- **A consumer never sees an incomplete file** under a final name.
- **A published name is never overwritten or deleted.** A file is written only if its name is free. If the name already holds the same file (same checksum), an earlier attempt succeeded and the file counts as published; if it holds anything else, the publisher stops rather than skip its own rows.
- **The marker** (`_publisher/marker.json`) is the only file the publisher replaces, always with a conditional write that fails if anything else changed it.
- **Only temporary files are deleted:** those under `_publisher/tmp/`, and, on the local destination, the marker's own temporary copy, `_publisher/marker.json.tmp`. On the local destination, only the names the publisher gives its temporary files are deleted from `_publisher/tmp/` (32 hexadecimal digits then `.tmp`, or `probe-<16 hexadecimal digits>-1.tmp`, `-2.tmp` or `-published.tmp`), and the start is refused if `_publisher` or `_publisher/tmp` is a link (a junction or symbolic link) rather than a real folder.

The root (a bucket and prefix, a file system and directory, or a folder) holds:

```
<root>/_publisher/marker.json                    the marker (the publisher's; consumers never read it)
<root>/_publisher/tmp/...                        files being written (ADLS Gen2 and Local only)
<root>/publication_log/yyyy/MM/dd/<file>.parquet  the publication log
<root>/<Table>/yyyy/MM/dd/<file>.parquet          one folder per published table
```

The [consumer guide](docs/consuming-the-files.md#the-layout) describes the layout and the file names in full.

### 5.1 Amazon S3

#### How It Writes

- Each file is one `PutObject` with `If-None-Match: *`, so it is created only if the name is free, and with its SHA-256 checksum, which S3 verifies on receipt and keeps with the object. An S3 object appears only when complete. There are no multipart uploads: a file is at most `TargetFileSizeMB` (1,024 MB at most), far below S3's 5 GB limit for one PUT.
- Every lookup of a name, including the one after S3 answers a write with 412 or 409, lists its exact key first and reads it only when it's listed.
- The marker is read with `GetObject` and replaced with `PutObject` and `If-Match` on its ETag; the first one is created with `If-None-Match: *`.
- At start the publisher's probe lists `_publisher/` under the root. A missing `s3:PutObject` right shows only at the first write, as an error logged at every attempt, naming the rights needed.
- The AWS SDK retries throttling, server errors, timeouts and dropped connections (3 attempts), then the publisher's own back-off takes over ([Section 3.4](#34-exit-codes-and-restarts)).
- **The publisher never looks a bucket's region up on its own.** The stock AWS S3 client, after some errors, sends its own request to `us-east-1` to find a bucket's region, outside any proxy setting. The publisher's client doesn't, which is why `Region` is required and a wrong region fails at once with a message saying so.

#### Authentication

No setting holds an AWS secret. With `S3:Profile` empty, the publisher uses the **AWS default credential chain**: the usual environment variables (`AWS_ACCESS_KEY_ID` and its siblings), the shared credentials and config files, web identity (for example EKS IAM roles for service accounts), and the container or instance role. With `S3:Profile` set, it uses that named profile, which must exist in the shared credentials or config file of the account the publisher runs as; assume-role profiles work. SSO profiles don't, since they need an interactive sign-in.

#### Permissions

`s3:PutObject` and `s3:GetObject` on the root, and `s3:ListBucket` on the prefix. `s3:GetObject` reads the marker and lets recovery read a file's checksum; without `s3:ListBucket`, S3 answers a missing name with 403 instead of 404, and the first start couldn't tell an empty destination from a denied one. The publisher needs no `s3:DeleteObject`.

Not yet tested: this policy hasn't run against a live bucket.

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Sid": "CloudAnalyticsPublisherObjects",
      "Effect": "Allow",
      "Action": [ "s3:PutObject", "s3:GetObject" ],
      "Resource": "arn:aws:s3:::<Bucket>/<Prefix>/*"
    },
    {
      "Sid": "CloudAnalyticsPublisherList",
      "Effect": "Allow",
      "Action": "s3:ListBucket",
      "Resource": "arn:aws:s3:::<Bucket>",
      "Condition": { "StringLike": { "s3:prefix": [ "<Prefix>/*" ] } }
    }
  ]
}
```

With an empty prefix, use `arn:aws:s3:::<Bucket>/*` and drop the condition. If the bucket encrypts with a customer-managed KMS key, the identity also needs that key's rights, by AWS's own rules; that wasn't tested either.

Neither IAM nor the publisher can stop another writer from overwriting a file. The publisher's own writes are always conditional; a bucket owner who wants that enforced can add a bucket policy that refuses unconditional writes to the table folders. Not yet tested: no such bucket policy has been written or tested for this release.

### 5.2 Azure Data Lake Storage Gen2

The storage account must have a **hierarchical namespace**. A plain Blob container without one is not supported in this release.

#### How It Writes

Each file is written through the Data Lake API under a temporary name, renamed into place, then closed there:

1. a temporary file, `<root>/_publisher/tmp/<random>.tmp`, created only if absent;
2. the file's bytes in 8 MiB appends, each with its MD5, which the service verifies; then a flush, not closed, carrying the whole file's MD5;
3. a rename to the final name with `If-None-Match: *`, creating the date folder first if it's missing. A rename is one operation: the name appears holding the whole file;
4. a final flush at the final name with `close: true` and no data. This raises Event Grid's `BlobCreated` event with `data.api` = `FlushWithClose`, which both Databricks' and Snowflake's event modes act on. A rename on its own raises only `BlobRenamed`.

So a final name only ever holds a complete file, whatever a consumer lists and whenever a crash comes. A failure before the rename deletes the temporary file; start-up deletes any a crash left. The marker is written through the Blob API, with `If-Match` on its ETag.

At start the probe creates `_publisher/tmp/` if it's absent, reads the marker's properties, and tries a create, a rename and a delete on a file of its own there. A refusal names the operation and the rights needed.

#### Authentication

`AdlsGen2:Credential` names exactly one Microsoft Entra ID credential. There is no default chain, and no shared key or SAS: Microsoft advises disallowing Shared Key, both bypass role assignments and ACLs, and either would put a secret in the settings.

| Credential | Use it for | What it reads |
|---|---|---|
| `ManagedIdentity` | An Azure VM, App Service, container or other host with a managed identity. | The system-assigned identity, or the user-assigned one whose client id is in `ManagedIdentityClientId`. |
| `WorkloadIdentity` | Workload identity federation, as on AKS. | The environment the platform sets up for it (`AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, `AZURE_FEDERATED_TOKEN_FILE`). |
| `EnvironmentServicePrincipal` | A service principal outside Azure. | `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, and either `AZURE_CLIENT_SECRET` or `AZURE_CLIENT_CERTIFICATE_PATH`, as environment variables. |
| `AzureCli` | Development only. | The signed-in Azure CLI user. |

#### Azure Government

The endpoints are settings, so Azure Government needs no code. Set `DfsEndpoint` and, except for `ManagedIdentity`, `AuthorityHost`; the Blob endpoint is derived from the Data Lake one:

| Cloud | `DfsEndpoint` | `AuthorityHost` |
|---|---|---|
| Public (default) | empty | empty |
| Azure Government | `https://<AccountName>.dfs.core.usgovcloudapi.net` | `https://login.microsoftonline.us` |

A host name without `.dfs.` needs `BlobEndpoint` set too. The Azure Government values are those Microsoft lists for that cloud (Entra ID `login.microsoftonline.us`, storage `*.core.usgovcloudapi.net`). Confirm them with `az cloud show --name AzureUSGovernment`. Azure Government wasn't tested.

#### Permissions

Either:

- the **Storage Blob Data Contributor** role on the file system (container), which covers create, append, flush, rename, delete and list:

  ```bash
  az role assignment create --role "Storage Blob Data Contributor" --assignee <principal id> \
    --scope /subscriptions/<subscription>/resourceGroups/<group>/providers/Microsoft.Storage/storageAccounts/<AccountName>/blobServices/default/containers/<FileSystem>
  ```

- or **ACLs**: execute on every folder from the file system's top down to the root directory; read, write and execute on the root directory and every folder in it, with matching default ACLs so new folders inherit them.

Neither stops an overwrite, so create-only rests on the publisher's own conditional writes. The delete right is used only in `_publisher/tmp/`.

**Consumers' access.** Grant consumers the **Storage Blob Data Reader** role on the file system, as the [Snowflake guide](docs/snowflake.md#azure-adls-gen2) does. If consumers are granted through ACLs instead, note that every file is created in `<root>/_publisher/tmp/` and keeps the access list it got there when it is renamed into place: a rename doesn't apply the table folder's default ACLs. So give the consumer read through **default ACLs on `<root>/_publisher/tmp/`**, plus execute on every folder from the file system's top down to each table folder. The date folders (`yyyy/MM/dd`) the publisher creates below each table folder need execute too: give it through **default ACLs on each table folder** (and on `publication_log`), which every date folder created below it inherits.

### 5.3 Local Folder

The local destination is supported for production, on a local disk or a network share. Use it for an on-premises lake or a share that Spark, Trino or DuckDB reads, or to reach a store this release doesn't write to through your own copy tool.

#### How It Writes

Each file is written to a temporary name of its own under `<root>/_publisher/tmp/`, on the same volume, flushed to disk and closed, then given its final name **without replacing anything**:

- **Windows:** a write-through move that fails if the name exists, atomic on a local disk and on an SMB share alike;
- **Linux and macOS:** a hard link to the final name, which never replaces, then removal of the temporary name, then a flush of the folder.

Every folder created on the way is flushed too, all before the file counts as published, so a power cut can't lose a file the database has moved past. On a share, durability is the server's. The marker is replaced under an exclusive lock on `_publisher/marker.lock`, held through an open handle, so a crashed process never leaves a stale lock.

At start the probe publishes two test files onto one name in `_publisher/tmp/`, the way real files are published (a write-through move on Windows, a hard link on Linux and macOS), and checks that the first succeeds and the second is refused. **If the file system refuses hard links, the publisher stops** rather than fall back to a rename that could replace a file: *"... On Linux and macOS it must support hard links, as a local disk, an SMB share on a Windows server or NFS version 3 or later does."*

#### Requirements and Limits

- **From Linux or macOS, a share must support hard links:** an SMB share on a Windows server, or NFS version 3 or later.
- **Don't use a bucket mounted as a folder** by a FUSE driver (Mountpoint for Amazon S3, s3fs, BlobFuse2, Cloud Storage FUSE). There, a rename may be a copy, may replace an existing object, or may not be supported, so the never-overwrite rule can't hold.
- **A copy tool that moves files on from the folder must be told never to overwrite** (for example rclone's `--ignore-existing`, AzCopy's `--overwrite=false`, `gcloud storage cp --no-clobber`). There's no need to copy `_publisher/`; consumers never read it.
- **Permissions:** the account the publisher runs as needs the rights to create folders and files under the root; to rename and delete files in `_publisher/tmp/`; and to create, replace and lock files in `_publisher/` (`marker.json`, `marker.json.tmp`, `marker.lock`).

---

## 6. Database Logins and Grants

The publisher has its own login, `geotabpublisher_client`, separate from the adapter's `geotabadapter_client`. You create it by hand, so no script holds a password; the `gcap` schema script then grants it what it needs. `gcap` belongs to the adapter's side: the adapter's role owns it on PostgreSQL, and `dbo` on SQL Server. The publisher writes its own tables there and can't change any object in it. The script refuses to run, changing nothing, if the login is missing, could write the adapter's tables, or already holds one of the rights it checks for. At every start the publisher checks each right it needs, and then a list of rights it must not have, and refuses to start if it holds one. [Section 6.3](#63-what-each-role-can-do) lists what the script and the start-up check each refuse.

### 6.1 SQL Server

Create the login and its database user (first replacing `<Password>` with the desired password, and the database name if yours differs):

```sql
USE [master];
CREATE LOGIN [geotabpublisher_client] WITH
  PASSWORD=N'<Password>',
  DEFAULT_DATABASE=[geotabadapterdb],
  DEFAULT_LANGUAGE=[us_english],
  CHECK_EXPIRATION=OFF, CHECK_POLICY=OFF;

USE [geotabadapterdb];
CREATE USER [geotabpublisher_client] FOR LOGIN [geotabpublisher_client];
```

**Don't add the user to `db_owner`, `db_datawriter`, `db_ddladmin` or `db_securityadmin`, and grant it nothing yourself.** On the database it needs only `CONNECT`, which `CREATE USER` gives; the two metadata rights every user holds through `public` (`VIEW ANY COLUMN ENCRYPTION KEY DEFINITION` and `VIEW ANY COLUMN MASTER KEY DEFINITION`) are allowed too. Don't give the login a server role or a server right either: it needs only `CONNECT SQL` and `VIEW ANY DATABASE`, which every login holds through the server role `public`. The schema script refuses if the user is a member of any of those database roles, or holds any other right on the database, any right on schema `dbo` but `SELECT` and `VIEW DEFINITION` (`EXECUTE` there would let it run the adapter's procedures, which write its tables), and the rest [Section 6.3](#63-what-each-role-can-do) lists; the publisher refuses those at start-up too, and a few more, such as `ALTER ANY CONNECTION`, which would let it end the adapter's sessions.

To remove it after uninstalling `gcap` ([Section 3.1](#31-orders-of-operations)):

```sql
USE [geotabadapterdb];
DROP USER [geotabpublisher_client];
USE [master];
DROP LOGIN [geotabpublisher_client];
```

### 6.2 PostgreSQL

Create the role (first replacing `<Password>` with the desired password):

```sql
CREATE ROLE geotabpublisher_client WITH
  LOGIN
  NOSUPERUSER
  INHERIT
  NOCREATEDB
  NOCREATEROLE
  NOREPLICATION
  PASSWORD '<Password>';
```

**Don't make it a superuser or a member of any other role, and don't give it `CREATEROLE`, `REPLICATION`, `CREATEDB`, `BYPASSRLS` or `CREATE` on the database.** The schema script refuses each, and so does the publisher at start-up. A member of `pg_signal_backend` could end the adapter's sessions, a member of `geotabadapter_client` could write its tables, and a member of a superuser role, `pg_execute_server_program` or `pg_write_server_files` could run programs or write files on the server; on PostgreSQL 15 and earlier, a role with `CREATEROLE` could give itself the adapter's role. With `REPLICATION` it could create a replication slot that holds back the server's write-ahead log until its disk fills, or copy the whole server's data. Grant it nothing in other schemas, and no default privileges (`ALTER DEFAULT PRIVILEGES ... TO geotabpublisher_client`): the adapter's partitions created later would carry them.

**The publisher must not be able to create objects in schema `public`, or in any other schema but the system's.** The adapter's routines set no `search_path` and run as the adapter's login, so a function or operator the publisher created in `public` could be found by name and run with the adapter's rights. On PostgreSQL 13 and 14, `PUBLIC` may create objects in `public` by default, and so may it in a database upgraded or restored from them, even on PostgreSQL 15 or later; a database created on PostgreSQL 15 or later doesn't allow it. Before installing `gcap`, as an administrator in the adapter database:

```sql
-- The adapter's login creates its partitions in public, so it keeps that right.
-- Harmless where it holds it already.
GRANT CREATE ON SCHEMA public TO geotabadapter_client;
-- Then take the right from everyone else.
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
-- Must return true, or the adapter can't create its next partitions.
SELECT has_schema_privilege('geotabadapter_client', 'public', 'CREATE');
```

If you granted `CREATE` on `public` to `geotabpublisher_client`, or to a role it is a member of, revoke it there too. The grant to `geotabadapter_client` comes first whatever the database: it holds the right already where it owns a database created on PostgreSQL 15 or later (`public` belongs to `pg_database_owner` there), but not where another role owns the database or `public`. The schema script refuses to run while the publisher may create objects in any schema but the system's, and names each, and so does the publisher at start-up. An object the publisher's role created while it could stays after the revoke; both checks also refuse anything in the database the role owns.

The role reaches the adapter database and its `public` schema through PostgreSQL's default `CONNECT` and `USAGE` rights for `PUBLIC`. If your database revokes those, grant them to `geotabpublisher_client` yourself; the publisher's start-up check names a missing `USAGE` right on `public`.

To remove it after uninstalling `gcap` ([Section 3.1](#31-orders-of-operations)), which revokes the publisher's rights on the adapter's tables:

```sql
DROP ROLE geotabpublisher_client;
```

If PostgreSQL reports that objects still depend on the role, they are rights granted outside the publisher's scripts; revoke them first.

### 6.3 What Each Role Can Do

| Login | SQL Server | PostgreSQL |
|---|---|---|
| Owner of `gcap` | `dbo` owns schema `gcap` and everything in it. | `geotabadapter_client` owns schema `gcap` and everything in it, as it owns the adapter's tables. The reset function `fnResetForAdapterClear` runs with its owner's rights, so only its owner and superusers may execute it. |
| `geotabpublisher_client` | `SELECT` on schema `dbo`, which covers tables later releases add, and `VIEW DEFINITION` on `dbo`, so it can check which partition retirement utility is installed. In `gcap`, the row rights below, granted table by table, and nothing else: no right on the schema, the view or the reset procedure. | `SELECT` only on the 29 published tables (their partitioned parents, which cover partitions created later) and on `MiddlewareVersionInfo2`, `OServiceTracking2`, `MyGeotabVersionInfo2` and `DBPartitionInfo2`. In `gcap`, `USAGE` on the schema and the row rights below, and nothing else: it owns nothing there, can create nothing, and has no `TRIGGER`, `TRUNCATE` or `REFERENCES` right. No `CREATE` on any schema or on the database, and no role membership. |
| `geotabadapter_client` | A member of `db_owner`, as the adapter's setup makes it, which covers everything it does in `gcap`, the reset procedure included. | The owner of `gcap`, so it holds every right there. |

The publisher's row rights in `gcap`, the same on both engines:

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

**The publisher can't write any adapter table or change any `gcap` object.** At every start it checks each right it needs, and refuses to start with a list of any that are missing. It then checks the rights it must not have, and refuses to start with a list of any it holds. It counts a right given directly, through a role, or through `PUBLIC` (`public`), and on PostgreSQL on a column too. It checks for these:

- **PostgreSQL:**
  - a superuser; `CREATEROLE`, `REPLICATION`, `CREATEDB` or `BYPASSRLS`; membership in any other role;
  - ownership of `gcap`, of anything in it, or of any other object in the database (a function, operator, type or schema among them), by the role or a role it is a member of;
  - `CREATE` on the database, or on any schema but the system's (`pg_catalog`, `information_schema`);
  - in `gcap`, any right on a table, view or sequence beyond the table above (and `SELECT` on `BatchManifest`'s sequence);
  - in every other schema but the system's, any right on a table, partition, view or sequence but `SELECT`, and outside `public` `SELECT` too, an extension's own tables and views (such as `pg_stat_statements` installed in a schema of its own) apart;
  - `EXECUTE` on any function outside `pg_catalog` that runs with its owner's rights;
  - default privileges that would give it, `PUBLIC` or a role it is a member of any right on objects created later but `SELECT` on tables and sequences (`PUBLIC`'s `EXECUTE` on functions and `USAGE` on types, PostgreSQL's own defaults, apart).
- **SQL Server:**
  - on the server: membership in any fixed server role (`sysadmin`, `securityadmin` and `processadmin` among them); any right but `CONNECT SQL` and `VIEW ANY DATABASE`, which every login holds through the server role `public` (`ALTER ANY CONNECTION` and `IMPERSONATE ANY LOGIN` among them); `IMPERSONATE`, `CONTROL` or `ALTER` on any other login;
  - in the database: being its owner (`dbo`); membership in `db_owner`, `db_ddladmin`, `db_securityadmin` or `db_datawriter`; any right on the database but `CONNECT` and the two metadata rights of Section 6.1; `IMPERSONATE` on any user; `ALTER`, `CONTROL` or `TAKE OWNERSHIP` on any database role or application role, or owning one;
  - `ALTER`, `CONTROL` or `TAKE OWNERSHIP` on schema `gcap`, and any right on a `gcap` object beyond the table above;
  - any right on schema `dbo`, or on an object in it, but `SELECT` and `VIEW DEFINITION`;
  - any right on any other schema but the system's (`sys`, `INFORMATION_SCHEMA`), or on an object in one.

A right outside these lists isn't checked. **The schema script refuses a narrower set** before it changes anything, checked the same ways:

- **PostgreSQL:** a superuser; `CREATEROLE`, `REPLICATION`, `CREATEDB` or `BYPASSRLS`; membership in any other role; `CREATE` on the database or on any schema but the system's; any right on a table, view or sequence outside `gcap` but `SELECT`, and outside `public` `SELECT` too, an extension's own apart; ownership of any object in the database; the default privileges above.
- **SQL Server:** membership in `db_owner`, `db_datawriter`, `db_ddladmin` or `db_securityadmin`; any right on the database but `CONNECT` and the two metadata rights; any right on schema `dbo` but `SELECT` and `VIEW DEFINITION`; `IMPERSONATE` on any user; `ALTER`, `CONTROL` or `TAKE OWNERSHIP` on any database role or application role, or owning one; any right on another schema but the system's, or on an object in one; and, where the user maps to a SQL Server or Windows login that the administrator running the script can see and may act as (a member of `sysadmin` may), the server rights above. Where the user maps to a login the administrator can't see or may not act as, or to a Windows group, which can't be acted as, the script prints that it didn't check them; a user without a login has none to check.

Its checks before the commit then confirm that `gcap` has the right owner and that the publisher can't change any object in it or run the reset routine. The [SCHEMA_REFERENCE](SCHEMA_REFERENCE.md) describes every `gcap` object.

---

## 7. Troubleshooting Guide

Every refusal and stop names its cause in the log. A refusal begins *The Cloud Analytics Publisher can't start.* and a stop *The Cloud Analytics Publisher is stopping at once.*, followed by the cause. The common causes, by a part of their message:

| Message (part of it) | Cause | What to do |
|---|---|---|
| *The publisher's settings (appsettings.json and any environment-variable overrides) aren't valid:* | One or more settings, each listed with its key. | Correct each one ([Section 4](#4-configuration-guide)). |
| *The adapter database's version couldn't be confirmed* / *The gcap schema's version couldn't be confirmed* | The adapter database isn't at 5.3.0.0, or `gcap` is missing or at another version; or the connection failed (a server that can't be reached, a wrong password, a connection string still holding `<...>` placeholders). The cause follows in the message. | Upgrade the adapter database; run `gcap`'s script ([Section 1.3](#13-database-setup)). |
| *The publisher's login lacks rights it needs on the adapter database.* | The connection string uses another login, or `gcap`'s script didn't finish. | Use `geotabpublisher_client`; run the script again if it failed ([Section 6](#6-database-logins-and-grants)). |
| *The publisher's login has rights it must not have.* | The login holds a right [Section 6.3](#63-what-each-role-can-do) lists as refused, each listed: for example a role, a right beyond `SELECT` on an adapter table or partition, a right in another schema, a `gcap` right beyond its row rights, ownership of `gcap` or of an object in the database, `CREATE` on a schema (on PostgreSQL 13 and 14, `public` allows it to everyone by default), a right on the database, `EXECUTE` on a routine that runs with its owner's rights, `IMPERSONATE` on a user, `REPLICATION`, default privileges, or on SQL Server a server role, a server right or a right on another login or a database role. Often the connection string uses an administrator's or the adapter's login. | Use `geotabpublisher_client`, and revoke each right listed ([Section 6](#6-database-logins-and-grants)). |
| *The adapter database's compatibility level is ...* | SQL Server below compatibility level 130. | Raise it, once you've checked that the adapter runs at it. |
| *The adapter database's tables don't match what this publisher reads.* | The adapter database isn't at this release's version, or a table was altered. | Upgrade the adapter database. |
| *SQL Server can't run some of the publisher's reads, which tell it to seek through an index the adapter database lacks* | On SQL Server, the publisher ran each read that tells SQL Server to seek through an index (`FORCESEEK`) once, over no rows, and SQL Server couldn't build a plan for a table listed (error 8622): the index the message names was dropped or disabled, and no other index lets SQL Server seek as the read asks. | Create the index the message names again, as the adapter's scripts define it, or rebuild it (`ALTER INDEX ... REBUILD`) if it's disabled. Then restart the publisher. |
| *The table ... MyGeotabVersionInfo2 is empty* | The adapter hasn't connected to MyGeotab yet. | Start the adapter first. |
| *Another Cloud Analytics Publisher holds the lease on this adapter database* | Another publisher is running against this database, or one stopped without releasing the lease less than 120 seconds ago. | Stop the other one. A lease not renewed for 120 seconds expires, and the next start takes it. |
| *The lease on this adapter database belongs to a Cloud Analytics Publisher on another machine* | A publisher on another machine stopped renewing the lease without releasing it: it crashed, or it can't reach the database. | Make sure it's gone. If machine names change at every start, see `DisableMachineNameValidation` ([Section 4.1](#41-overridesettings)). |
| *The batch manifest's switch isn't on in every running copy of the adapter* | The adapter wrote with the switch off: it hasn't been restarted since the switch was turned on, or the switch isn't on in the `appsettings.json` it reads (the `CloudAnalyticsPublisher` section must sit inside `AppSettings`; a missing key counts as `false`). The message names each service, when it last wrote, and the machine. | Turn the switch on (`EnableBatchManifest`) in the adapter's `appsettings.json`, and restart the adapter ([Section 1.4](#14-switch-on-the-batch-manifest-in-the-adapter)). |
| *The destination ... can't be used:* with *s3:PutObject and s3:GetObject* | S3 refused access. | Grant the rights ([Section 5.1](#51-amazon-s3)). |
| *The bucket is in another region* | `S3:Region` is wrong. | Set the bucket's own region. |
| *The host name of S3's endpoint for the region '...' couldn't be resolved* | `S3:Region` names a region AWS doesn't have (a typo such as `us-east1`), or this machine can't resolve AWS host names. A warning at start, *... isn't a region this build of the publisher knows*, comes with the first. | Set the bucket's own region, or fix the machine's DNS. |
| *... the Storage Blob Data Contributor role ...* | ADLS Gen2 refused access. | Grant the role or ACLs ([Section 5.2](#52-azure-data-lake-storage-gen2)). |
| *The local destination's file system at ... can't publish a file without risk of replacing one* | The folder's file system refuses hard links (Linux, macOS). | Use a local disk, an SMB share on a Windows server or NFS 3 or later ([Section 5.3](#53-local-folder)). |
| *The Cloud Analytics Publisher stops and asks before publishing* | A generation check found a reason not to carry on. | [Section 3.5](#35-generations-and-stop-and-ask). |
| *The installed partition-retirement utility predates the guard ...* (warning) | An older copy of the adapter's retirement utility is installed. | Install this release's copy before retiring partitions ([Section 3.7](#37-living-beside-the-adapters-maintenance)). |
| *The table ... has no enabled, unfiltered rowstore index whose key starts with ...* (warning) | On SQL Server, the publisher's reads of the table run, but without an index that serves them well, so they're slower: usually the adapter's (DeviceId, DateTime) index on a device feed was dropped or disabled. An index of your own whose key starts with the columns named, in that order, serves too; on a device feed an index on DeviceId alone doesn't. | Create the index the warning names again, as the adapter's scripts define it, or rebuild it (`ALTER INDEX ... REBUILD`) if it's disabled. |
| *... was written through the Blob API, so it can't be closed ...* | Something other than the publisher wrote a file at a name the publisher was about to use, on ADLS Gen2. | Remove that file to have it published again. Make sure nothing else writes under the root. |
| *Incorrect function.* / *The system cannot find the file specified.* (Windows System log, event 7023) | The service stopped with exit code 1 or 2, which Windows shows as a Windows error message. | Read the publisher's own log for the cause ([Section 3.4](#34-exit-codes-and-restarts)). |

Elsewhere:

- **The adapter refuses to start after the switch went on.** Its message names the `gcap` object, version or right. Run or finish `gcap`'s script, or turn the switch off and restart it.
- **The adapter's clear script fails** with *The Cloud Analytics Publisher holds its lease*: stop the publisher first. After a crash, the lease counts as held for 10 minutes.
- **The uninstall script refuses:** see [Section 3.1](#31-orders-of-operations).
- **The retirement utility refuses:** see [Section 3.7](#37-living-beside-the-adapters-maintenance).
- **SQL Server error 8622 on a read.** A few of the publisher's reads tell SQL Server to seek through an index (`FORCESEEK`). On a location table (`FaultDataLocations2`, `StatusDataLocations2`), if the adapter's index they rely on was dropped or disabled, SQL Server can't build that plan and the read fails, instead of running slowly. The publisher runs these reads once at every start, over no rows, and refuses to start when one fails so (see the table above), so this error means the index was dropped or disabled while it ran. Restore the index and restart the publisher. Don't drop the adapter's indexes.
- **A table's backlog age keeps rising.** Look for errors about the destination or the database in the log; check whether the adapter's maintenance has paused the publisher; and check the adapter: a stopped adapter adds no batches, but a running one with the switch off adds rows the publisher only finds later as a gap. On SQL Server, look also for a start-up warning that a table has no index whose key starts with the columns it names: on a device feed (`LogRecords2`, `StatusData2`, `FaultData2`), without the adapter's (DeviceId, DateTime) index, or one of your own whose key starts with those two columns, the publisher's reads of it by device still run, but more slowly. Create the index the warning names again, or rebuild it if it's disabled; the reads use it as soon as it's back.

---

## 8. How It Was Tested and Known Limits

This is the first release of the Cloud Analytics Publisher. This section says exactly what ran, and what didn't.

### What Ran

Everything below ran on **Windows x64 (win-x64)**, against **PostgreSQL 16** and **SQL Server 2019** (Standard Edition), for this release (5.3.0.0).

| Test | What it covered |
|---|---|
| **Unit tests** (`dotnet test`, no database and no cloud) | Settings validation; file names and folders; the Parquet writer's types and metadata; the publish cycle and its crash recovery against in-memory stand-ins for each destination, including stand-ins for S3 and ADLS Gen2 that follow those services' documented behaviour, with a crash injected before and after every request; the local destination's flushes and its lock; the generation checks and stop-and-ask; time handling under a moved clock. |
| **The real-database suite** | Both engines, and **both install paths**: a new install from the cumulative scripts, and an upgrade of a 5.2.0.0 database. It covers the adapter's manifest writes on every table, the publisher's reads, the maintenance pause, the lease, clears, simulated restores, the retirement guard and the uninstall. It also ran once with the PostgreSQL databases set to a time zone with an odd UTC offset. |
| **An independent Parquet reader** | DuckDB, through DuckDB.NET, read the files back in the unit tests and the database suite: every column of every table, written from each engine. |
| **Convergence** | The adapter's own services, with MyGeotab stood in for, wrote to all 29 tables (inserted, changed and, where a table has one, marked deleted), and the publisher published them. Applying the dedupe rule to the published files gave each table's database content, on both engines. |
| **The random-kill loop** | The packaged win-x64 publisher, writing to a local folder while data was fed, was killed at a random moment 200 times on each engine. Every file read whole, matched its publication log row and appeared once; the tables converged at the end. |
| **Volume** | Reads measured on about 20 million rows a table, on both engines. Three SQL Server reads were given fixed plans as a result. |
| **Throttle** | The adapter's batch times with and without an export running, on both engines, which set `Runs:MaxRowsPerSecond`'s default ([Section 4.3](#runs)). |
| **One-hour soak** | One hour per engine through the adapter's real batch path, including a stretch with the publisher stopped and a long-running reader. Every row reached the lake, the repair covered the stopped stretch, the tables converged, and every `gcap` size levelled off except the run history ([Section 3.8](#38-the-run-history-grows)). |

### What Did Not Run

- **No live cloud storage.** Nothing ran against a real S3 bucket or a real ADLS Gen2 account. The S3 and ADLS Gen2 code was tested against stand-ins that follow the services' documentation, so the permission recipes, the sovereign-cloud endpoints and the authentication methods are untested.
- **No Databricks and no Snowflake.** No workspace or account ingested the files. The Databricks and Snowflake guides in `docs/` are written from those platforms' documentation, and their SQL hasn't run.
- **No auto-ingest path,** on any platform: storage events into Auto Loader's file events or into Snowpipe.
- **Snowflake's reading of the files' UTC timestamps** is taken from Snowflake's documentation. A wrong reading would shift times silently, which is why the Snowflake guide uses the generated `CREATE TABLE` script's explicit `TIMESTAMP_LTZ` columns and warns against `INFER_SCHEMA`.
- **Databricks' Photon engine, and Apache Spark,** didn't read the files. DuckDB was the only independent reader.
- **ADLS Gen2's events.** That the final flush with close, which carries no data, raises `BlobCreated` with `FlushWithClose` isn't stated in Microsoft's documentation; the SDK and Hadoop send the same kind of flush. If it didn't, an event-driven consumer on ADLS Gen2 would load nothing at all, which shows at once; the publication log's reconciliation catches a skipped file either way.
- **Linux and macOS.** Only win-x64 ran. The linux-x64, osx-x64 and osx-arm64 packages are built but untested, including the hard-link path the local destination uses on those systems and the native Parquet library on each.

Reports from the field are how these get validated. [Section 9](#9-reporting-an-issue) says what to send.

### Known Limits

- **At least once, not exactly once.** The published files can hold the same row more than once, by design: every snapshot repeats unchanged rows, and a repair re-reads rows already published, for example. Loading them with the dedupe rule removes the duplicates ([Where Duplicates Come From](docs/consuming-the-files.md#where-duplicates-come-from)).
- **No full change history.** An earlier version of an updated row arrives only if the publisher read its batch before the row changed again.
- **Rows retired before they were published are not recovered.** The retirement guard prevents it unless overridden ([Section 3.7](#37-living-beside-the-adapters-maintenance)).
- **A trip whose start time moves.** It isn't known whether MyGeotab sends a deletion for a trip whose recalculation changes its `Start`. If it doesn't, the old row stays, in the adapter database and in the lake alike, since `Trips2` is keyed by (`DeviceId`, `Start`).
- **Writes made with the switch off** are repaired only back to `RepairLookbackDays` by the rows' own dates ([Section 3.2](#32-the-adapters-switch)), and forward to one day past the gap's end. The repair reads the adapter's change stamps with a 15-minute margin either side, to allow for differences between the clocks that stamp them (the adapter's machine, and the database server for a reference table's deletions); a row stamped by a clock further out than that may be missed.
- **One destination per publisher, one publisher per adapter database.** No fan-out.
- **S3 and ADLS Gen2 (with a hierarchical namespace) only,** plus the local folder. No Google Cloud Storage, no S3-compatible stores through a custom endpoint, no plain Azure Blob containers.
- **Platform limits found in the documentation** (not tested; see the [Databricks](docs/databricks.md#limits) and [Snowflake](docs/snowflake.md#limits) guides):
  - plain Azure Blob containers can't be Unity Catalog external locations;
  - Azure premium storage accounts can't use Auto Loader's file notifications;
  - Azure and AWS government regions can't send events to Snowflake accounts in commercial regions;
  - Auto Loader's directory listing mode lists every file still in the landing folders, and the publisher never deletes one, so its cost grows with the files you keep.
- **The two limitations** in [Section 3.6](#known-limitations): a table switched on in a release that adds it, and a repair that waits for its table's next batch.

---

## 9. Reporting an Issue

Report an issue through your usual Geotab contact: a customer through its Geotab reseller partner or Geotab account contact, a partner or integrator through its partner support channel, and Geotab staff through their usual internal channel. That way logs and settings stay private. If you raise an issue publicly instead, for example on GitHub, leave out anything you wouldn't publish.

Whichever way you report it, attach:

1. **The publisher's log** (`LOG-Cloud_Analytics_Publisher.log` and its archives) covering the problem, from the start before it. It holds no credentials, but check it for your server and bucket names before you share it.
2. **The publication log's rows** for the files concerned: for example, every row with that `file_path`, or every row with that `log_number`, from your Bronze copy of `publication_log`.
3. **The file's name**, with its path relative to the root (`<Table>/yyyy/MM/dd/<name>.parquet`). The name carries the table, the generation, its token and the file's positions. If you can, also its footer metadata: every file carries the publisher's version, the adapter database's version and engine, the MyGeotab database's name, the table, its schema version, the kind, the generation and token, and its positions.
4. **Your platform:** the operating system and package (win-x64, linux-x64, osx-x64 or osx-arm64), the database engine and version, the destination type, and the consumer (Databricks, Snowflake, other) with the settings you used.

For a report about a consumer platform, say which setup from `docs/` you followed and where it differed.

---

## 10. Reference Materials

| Document | What it holds |
|---|---|
| [SCHEMA_REFERENCE.md](SCHEMA_REFERENCE.md) | Every published column with its Parquet and consumer types; the publisher's columns; the publication log; the footer keys; `gcap`'s objects and grants. |
| [CHANGELOG.md](CHANGELOG.md) | Changes per release. |
| [docs/upgrade-guides/v5.3.0.0.md](docs/upgrade-guides/v5.3.0.0.md) | The initial release's install order. |
| [docs/consuming-the-files.md](docs/consuming-the-files.md) | The consumer contract, the layout and the reconciliation query. |
| [docs/databricks.md](docs/databricks.md) | Databricks setup. |
| [docs/snowflake.md](docs/snowflake.md) | Snowflake setup. |
| [docs/snowflake-create-tables.sql](docs/snowflake-create-tables.sql) | The generated Snowflake tables. |
| [MyGeotab API Adapter README](../MyGeotabAPIAdapter/README.md) | The adapter: setup, maintenance, partition retirement. |
| [Adapter SCHEMA_REFERENCE](../MyGeotabAPIAdapter/SCHEMA_REFERENCE.md) | What each adapter column means. |
