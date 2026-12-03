# MyGeotab API Adapter

**Current Version:** 5.3.0.0 | [Change Log](CHANGELOG.md)

> **Using AI to query your adapter database?** See [Section 8.6 AI-Assisted SQL Generation](#86-ai-assisted-sql-generation) for guidance on which files to provide as context to your LLM and key points that ensure accurate query results.

The [MyGeotab API Adapter](https://github.com/Geotab/mygeotab-api-adapter) is a free, open source .NET 10.0 (C#) application that downloads data from a MyGeotab database and writes it to a local SQL Server or PostgreSQL database. It uses the [MyGeotab SDK](https://geotab.github.io/sdk/) data feeds to pull the most common data sets incrementally, streaming them into tables that can serve as the foundation for downstream integrations with external systems.

The MyGeotab API Adapter supports both **SQL Server** and **PostgreSQL** databases and runs on Windows, Linux, or macOS. It is published using the self-contained deployment model — no pre-installation of the .NET runtime is required.

For developers, the solution serves as both an example of proper MyGeotab API integration via data feeds and a ready-to-use starting point for building new integrations with the Geotab platform.

### Data Model 2 (DM2)

The adapter database uses Data Model 2 (DM2), which is reflected in the "2" suffix on all table names (e.g., `LogRecords2`, `Devices2`). DM2 replaced the original data model (deprecated in version 4.0.0), which served only as a staging database where raw data was deposited for further ETL processing downstream.

DM2 is designed for greater performance, scalability and maintainability:

- **Normalized with indexes and relationships** between tables.
- **Numeric primary keys** — where possible, the string values of Geotab [Entity](https://developers.geotab.com/myGeotab/apiReference/objects/Entity) Ids are converted to their underlying numeric values and used as the primary key, facilitating fast queries even with many joins and large data volumes. See the ["GeotabId" and "id" Columns](SCHEMA_REFERENCE.md#geotabid-and-id-columns) section in SCHEMA_REFERENCE.md for more information.
- **Partitioned tables** — high-volume "feed data" tables are partitioned by month, week, or day. See [Section 3.6 Automated Database Maintenance](#36-automated-database-maintenance) for details.
- **Automated database maintenance** — built-in index optimization and statistics updates keep query performance strong as data volumes grow.

With DM2, it is possible to achieve fast throughput speed while also providing the ability to query the data with fast results even with large data volumes.

### MyGeotab API Adapter Highlights

When contemplating a new MyGeotab integration, there are many potential options. This section identifies some key features of the MyGeotab API Adapter solution which may serve both to highlight the benefit of its use as well as to identify likely requirements for a new integration being built from scratch.

In contrast to starting a brand new integration from the ground up, the most obvious benefit of utilizing the adapter solution is that it's already available and open source on [GitHub](https://github.com/Geotab/mygeotab-api-adapter). So, it can be used as-is, or modified as necessary to meet specific requirements. A custom-built solution will most likely need to incorporate many of the features that are built into the MyGeotab API Adapter. Thus, at a bare minimum, the solution can serve to demonstrate ways by which such requirements may be implemented.

Highlights of the MyGeotab API Adapter solution are as follows:

- **Efficiency** — The number of MyGeotab API calls is minimized via data feeds and caching. Chattiness with the adapter database is also minimized. Asynchronous methods and parallel processing are incorporated where possible.
- **Data Integrity** — Feed tokens are tracked and persisted. Write operations are executed within transactions to ensure all-or-none processing. Feeds continue from the last feed versions upon restart. Safeguards are in place to prevent missing or duplicating data or inadvertently mixing data from multiple MyGeotab databases.
- **Data Feeds** — Fifteen data feed processors pull incremental data from MyGeotab, and ten cache processors maintain up-to-date reference data. Each processor runs independently and can be enabled or disabled individually.
- **Data Enhancement** — Location interpolation services enrich FaultData and StatusData records with latitude, longitude, speed, bearing, and compass direction by interpolating from nearby GPS log records.
- **Database-Agnosticity** — Both SQL Server and PostgreSQL are supported. The [Dapper](https://github.com/DapperLib/Dapper) ORM is used to map .NET objects to database rows, and a repository pattern separates data-access code from application logic.
- **Configurability** — Via `appsettings.json`, individual feeds and caches can be enabled or disabled, polling intervals can be tuned, device and diagnostic filtering can be applied, and data enhancement services can be independently controlled.
- **Resilience** — A state machine monitors connectivity to both MyGeotab and the adapter database. When connectivity is lost, the adapter transitions to a waiting state, polls for restoration, and resumes processing where it left off. Database operations use [Polly](https://github.com/App-vNext/Polly) retry policies for transient failure handling.
- **Deployment Model** — The adapter is published using the self-contained deployment model, targeting Windows 64-bit (win-x64), Linux 64-bit (linux-x64), macOS Intel (osx-x64), and macOS Apple Silicon (osx-arm64) runtimes.
- **Logging** — [NLog](https://nlog-project.org/) is incorporated as the logging mechanism, with log messages added strategically to assist with debugging and monitoring once the solution has been deployed.
- **Code Readability and Reusability** — One of the primary objectives in developing this solution was to ensure maximum reusability. Effort has been made to ensure extensive code commenting throughout in order to assist integrators. Generic classes are used where possible — for example, a single Generic Geotab Object Feeder class handles data feed extraction for all entity types, and a single Generic Entity Persister handles database writes for all entity types.

This document provides detailed information about the MyGeotab API Adapter along with instructions related to its deployment.

> [!IMPORTANT]
> The MyGeotab API Adapter requires MyGeotab credentials with all "View" clearances enabled. It is recommended that a dedicated Service Account be set up for this purpose and assigned to the **Company Group**. See the [Service Account Guidelines](https://docs.google.com/document/d/1KXJY3S6xyTjp9-qLgxo4PTedQjEuxrqKDlVWgfcC_lc/edit#heading=h.flbpi6nh4xjx) document for more details.

> [!TIP]
> This document is written in Markdown. You can render it in any Markdown viewer, paste it into Google Docs or Microsoft Word, or view it directly on GitLab/GitHub. Mermaid diagrams require a Mermaid-compatible renderer (GitLab, GitHub, VS Code with extensions, etc.).

## Table of Contents

1. [Quick Start Guide](#1-quick-start-guide)
   - [1.1 Prerequisites](#11-prerequisites) · [1.2 Download](#12-download) · [1.3 Database Setup](#13-database-setup) · [1.4 Deploy and Configure the Application](#14-deploy-and-configure-the-application)
2. [Architecture Overview](#2-architecture-overview)
   - [End-to-End Data Flow](#end-to-end-data-flow) · [Services](#services) · [Data Feed Processing Model](#data-feed-processing-model) · [State Machine](#state-machine) · [Cache Processing Model](#cache-processing-model) · [Database Schema](#database-schema) · [Project Structure](#project-structure)
3. [Operator Guide](#3-operator-guide)
   - [3.1 Data Feed Concepts](#31-data-feed-concepts) · [3.2 Device and Diagnostic Filtering](#32-device-and-diagnostic-filtering) · [3.3 Minimum Interval Sampling](#33-minimum-interval-sampling) · [3.4 Data Enhancement Services](#34-data-enhancement-services) · [3.5 DVIRLog Manipulator](#35-dvirlog-manipulator) · [3.6 Automated Database Maintenance](#36-automated-database-maintenance) · [3.7 Monitoring](#37-monitoring) · [3.8 Distributed Deployment](#38-distributed-deployment)
4. [Configuration Guide](#4-configuration-guide)
   - [Settings Whose Value Is One of a Fixed Set](#settings-whose-value-is-one-of-a-fixed-set) · [Environment Variables for Sensitive Settings](#environment-variables-for-sensitive-settings) · [4.1 OverrideSettings](#41-overridesettings) · [4.2 DatabaseSettings](#42-databasesettings) · [4.3 LoginSettings](#43-loginsettings) · [4.4 GeneralSettings](#44-generalsettings) · [4.5 Caches](#45-caches) · [4.6 GeneralFeedSettings](#46-generalfeedsettings) · [4.7 Feeds](#47-feeds) · [4.8 DataEnhancementServices](#48-dataenhancementservices) · [4.9 Manipulators](#49-manipulators) · [4.10 CloudAnalyticsPublisher](#410-cloudanalyticspublisher) · [4.11 nlog.config](#411-nlogconfig)
5. [Troubleshooting Guide](#5-troubleshooting-guide)
   - [5.1 Data Not Appearing in Database](#51-data-not-appearing-in-database) · [5.2 Enhancement Service Issues](#52-enhancement-service-issues) · [5.3 DVIR Manipulation Issues](#53-dvir-manipulation-issues) · [5.4 Service Not Starting](#54-service-not-starting) · [5.5 Automated Database Maintenance Issues](#55-automated-database-maintenance-issues) · [5.6 MyGeotab Connectivity Issues](#56-mygeotab-connectivity-issues) · [5.7 Database Connectivity Issues](#57-database-connectivity-issues)
6. [API Reference](#6-api-reference)
   - [6.1 MyGeotab Data Feed Types](#61-mygeotab-data-feed-types) · [6.2 MyGeotab Cache Types](#62-mygeotab-cache-types) · [6.3 Data Enhancement Mappings](#63-data-enhancement-mappings) · [6.4 MyGeotab API Methods Used](#64-mygeotab-api-methods-used)
7. [Database Schema Reference](#7-database-schema-reference)
   - [7.1 Tables and Processors](#71-tables-and-processors) · [7.2 Database Setup](#72-database-setup)
8. [Best Practices for Querying the Adapter Database](#8-best-practices-for-querying-the-adapter-database)
   - [8.1 Future-Proofing Queries Against Changes to Diagnostic Ids](#81-future-proofing-queries-against-changes-to-diagnostic-ids) · [8.2 Using NOLOCK and READ UNCOMMITTED (SQL Server)](#82-using-nolock-and-read-uncommitted-sql-server) · [8.3 Leveraging System Tables and Catalogs](#83-leveraging-system-tables-and-catalogs) · [8.4 Incorporating DateTime Ranges for Partition Pruning](#84-incorporating-datetime-ranges-for-partition-pruning) · [8.5 Avoiding Unnecessary Transactions](#85-avoiding-unnecessary-transactions) · [8.6 AI-Assisted SQL Generation](#86-ai-assisted-sql-generation)
9. [Query Examples](#9-query-examples)
   - [9.1 BinaryData Queries](#91-binarydata-queries) · [9.2 DeviceStatusInfo Queries](#92-devicestatusinfo-queries) · [9.3 DriverChange Queries](#93-driverchange-queries) · [9.4 DutyStatusAvailability Queries](#94-dutystatusavailability-queries) · [9.5 DVIRLog Queries](#95-dvirlog-queries) · [9.6 ExceptionEvent Queries](#96-exceptionevent-queries) · [9.7 FaultData Queries](#97-faultdata-queries) · [9.8 FuelAndEnergyUsed Queries](#98-fuelandenergyused-queries) · [9.9 Group Queries](#99-group-queries) · [9.10 StatusData Queries](#910-statusdata-queries) · [9.11 Trip Queries](#911-trip-queries)
10. [Developer Guide](#10-developer-guide)
    - [10.1 Prerequisites](#101-prerequisites) · [10.2 Building from Source](#102-building-from-source) · [10.3 Development Configuration](#103-development-configuration) · [10.4 Running Tests](#104-running-tests) · [10.5 Code Architecture](#105-code-architecture)
11. [Reference Materials](#11-reference-materials)
    - [MyGeotab API](#mygeotab-api) · [Videos](#videos) · [Geotab DIG Adapter](#geotab-dig-adapter) · [Feedback](#feedback)

---

## 1. Quick Start Guide

High-level steps are shown in the following table with details provided in the subsections below.

| Step | Detail |
|------|--------|
| 1 | **Ensure that Prerequisites are Met:** Ensure that all prerequisites are met. See [1.1 Prerequisites](#11-prerequisites) for details. |
| 2 | **Download the MyGeotab API Adapter:** Download the MyGeotab API Adapter application and database scripts. See [1.2 Download](#12-download) for details.<br><br>**Watch video:** ▶️ [How to Download the MyGeotab API Adapter](https://drive.google.com/file/d/18ybU8AdUZLjv4LWG90l-0D4X6-g5E6a9/view?usp=sharing) |
| 3 | **Set Up the Adapter Database:** Set up the adapter database. See [1.3 Database Setup](#13-database-setup) for details.<br><br>**Watch video:** ▶️ [How to Set Up the MyGeotab API Adapter Database](https://drive.google.com/file/d/1GgkOSNGG9SvmEs9oyIzVcYYSc6z7HBxc/view?usp=drive_link) |
| 4 | **Deploy and Configure the Application:** Deploy and configure the MyGeotab API Adapter application. See [1.4 Deploy and Configure the Application](#14-deploy-and-configure-the-application) for details.<br><br>**Watch videos:**<br>▶️ [How to Deploy and Configure the MyGeotab API Adapter Application](https://drive.google.com/file/d/1p0t37xHBWudFviYmmV-bWteUAbg77xgH/view?usp=drive_link)<br>▶️ [How to Start the MyGeotab API Adapter Application](https://drive.google.com/file/d/17ElhV8cPYJbbloXdci98L_8e2KSMW0Lu/view?usp=drive_link)<br>▶️ [How to Upgrade the MyGeotab API Adapter](https://drive.google.com/file/d/1eYDU7cw49S2hHYZYfOp9p26Yszq67wz6/view?usp=drive_link)<br>▶️ [How to Install the MyGeotab API Adapter as a Windows Service](https://drive.google.com/file/d/14CdkaAwkSVwsX5MavN1F71LTVDhOpd2P/view?usp=drive_link) |

### 1.1 Prerequisites

The MyGeotab API Adapter requires the following:

| Item | Detail |
|------|--------|
| MyGeotab Credentials | A MyGeotab service account with the required clearances (listed below), assigned to the **Company Group**. It is recommended that a dedicated service account be created for this purpose. See the [Service Account Guidelines](https://docs.google.com/document/d/1KXJY3S6xyTjp9-qLgxo4PTedQjEuxrqKDlVWgfcC_lc/edit#heading=h.flbpi6nh4xjx) document for more details. |
| Operating System | Windows 64-bit (win-x64), Linux 64-bit (linux-x64), or macOS (osx-x64 / osx-arm64). The deployment packages are self-contained and include the .NET runtime, libraries and dependencies needed to run on the respective platforms. There is no need to pre-install the .NET runtime. |
| Database | **SQL Server** or **PostgreSQL**. The solution was developed and tested with SQL Server 2019 and PostgreSQL 16. It is recommended to use a version equal to or greater than these. **PostgreSQL 13 or later is required** from version 5.3.0.0. Cloud-based versions (Google Cloud SQL, Amazon RDS, Azure) are also likely to be suitable, although Geotab cannot provide support for them. In Azure, if SQL Server is chosen, **SQL Server on an Azure VM** is the option to use — neither **Azure SQL Database** nor **Azure SQL Managed Instance** is able to host the adapter database, for the reasons given in [Section 7.2 Database Setup](#72-database-setup). It is recommended to have access to [SQL Server Management Studio](https://docs.microsoft.com/en-us/sql/ssms/download-sql-server-management-studio-ssms) or [pgAdmin](https://www.pgadmin.org/) to view data that the adapter writes to the database. |
| Networking / Firewall | The application must be able to make requests over HTTPS to the MyGeotab server (e.g. `https://my.geotab.com/`). If the application and database reside on separate servers, appropriate networking steps must be taken to ensure connectivity. |

**Required MyGeotab clearances for the service account:**

| Clearance |
|-----------|
| Audit log |
| List devices |
| List Users/Drivers |
| View Asset Inspection logs |
| View binary data |
| View device status information |
| View engine diagnostics |
| View engine failure modes |
| View engine measurement related features |
| View engine units of measurement |
| View exception rules |
| View exceptions |
| View groups |
| View trailers |
| View zones |

> [!NOTE]
> If the DVIRLogManipulator service is enabled, the MyGeotab user associated with the `RepairUserId` must also have **"Mark Asset Inspection logs as repaired"** and **"Administer Asset Inspection logs"** clearances. See [Section 3.5 DVIRLog Manipulator](#35-dvirlog-manipulator) for details.

### 1.2 Download

**Watch video:** ▶️ [How to Download the MyGeotab API Adapter](https://drive.google.com/file/d/18ybU8AdUZLjv4LWG90l-0D4X6-g5E6a9/view?usp=sharing)

The latest version of the MyGeotab API Adapter is available on GitHub as a pre-published release that can be deployed to Windows, Linux, or macOS systems and use either PostgreSQL or SQL Server to store data extracted from the Geotab platform. Download instructions are as follows:

1. Go to [https://github.com/Geotab/mygeotab-api-adapter/releases](https://github.com/Geotab/mygeotab-api-adapter/releases)
2. The latest release will be shown first (at the top of the page). Scroll down to the **Assets** section and download the required files.

#### Application

| Operating System | File to Download |
|------------------|------------------|
| Windows 64-bit | `MyGeotabAPIAdapter_SCD_win-x64.zip` |
| Linux 64-bit | `MyGeotabAPIAdapter_SCD_linux-x64.zip` |
| macOS (Intel) | `MyGeotabAPIAdapter_SCD_osx-x64.zip` |
| macOS (Apple Silicon) | `MyGeotabAPIAdapter_SCD_osx-arm64.zip` |

#### Database Scripts

| Database | File to Download |
|----------|------------------|
| SQL Server | `SQLServer.zip` |
| PostgreSQL | `PostgreSQL.zip` |

> [!TIP]
> Developers working from source code can find the database scripts in `MyGeotabAPIAdapter/Scripts/SQLServer/v2/` (SQL Server) and `MyGeotabAPIAdapter/Scripts/PostgreSQL/v2/` (PostgreSQL).

### 1.3 Database Setup

**Watch video:** ▶️ [How to Set Up the MyGeotab API Adapter Database](https://drive.google.com/file/d/1GgkOSNGG9SvmEs9oyIzVcYYSc6z7HBxc/view?usp=drive_link)

Out-of-the-box, the MyGeotab API Adapter supports SQL Server and PostgreSQL for use as the database into which data retrieved via the MyGeotab API is written, as described in the [Prerequisites](#11-prerequisites) section. Database setup procedures differ depending on the type of database chosen.

Follow the complete setup procedure in [Section 7.2 Database Setup](#72-database-setup) using the scripts from the downloaded database script zip file (see [Section 1.2 Download](#12-download)). This covers creating the database, the `geotabadapter_client` database user, partition setup, and executing the schema creation script.

### 1.4 Deploy and Configure the Application

**Watch videos:**
- ▶️ [How to Deploy and Configure the MyGeotab API Adapter Application](https://drive.google.com/file/d/1p0t37xHBWudFviYmmV-bWteUAbg77xgH/view?usp=drive_link)
- ▶️ [How to Start the MyGeotab API Adapter Application](https://drive.google.com/file/d/17ElhV8cPYJbbloXdci98L_8e2KSMW0Lu/view?usp=drive_link)
- ▶️ [How to Upgrade the MyGeotab API Adapter](https://drive.google.com/file/d/1eYDU7cw49S2hHYZYfOp9p26Yszq67wz6/view?usp=drive_link)
- ▶️ [How to Install the MyGeotab API Adapter as a Windows Service](https://drive.google.com/file/d/14CdkaAwkSVwsX5MavN1F71LTVDhOpd2P/view?usp=drive_link)

#### Step 1: Deployment Prerequisites

Before deploying, ensure:

1. **Permission** has been granted by the owner of the MyGeotab database with which the adapter will be interacting.
2. A **MyGeotab service account** with all "View" clearances has been created (see [Prerequisites](#11-prerequisites)).
3. Appropriate steps (networking, firewall, etc.) have been taken to ensure **connectivity** to the MyGeotab server.
4. The **database setup** has been completed per the instructions in [Section 1.3 Database Setup](#13-database-setup).
5. The server hosting the adapter database has enough **disk space** and a database maintenance strategy is implemented to prevent unlimited growth.

#### Step 2: Install the Application

The MyGeotab API Adapter is packaged as a self-contained application that includes the .NET runtime and all dependencies. To install:

1. Copy the zip file containing the application that was [downloaded](#12-download) earlier to the desired location and extract the contents.

#### Step 3: Configure the Application

The deployment folder contains two configuration files: `appsettings.json` and `nlog.config`.

1. Modify **`appsettings.json`** as needed. See the [Section 4 Configuration Guide](#4-configuration-guide) for details on all settings. At minimum, configure:
   - **`DatabaseSettings`** — database provider type and connection string (see [Section 4.2 DatabaseSettings](#42-databasesettings))
   - **`LoginSettings`** — MyGeotab server, database, and credentials (see [Section 4.3 LoginSettings](#43-loginsettings))
   - **`Feeds`** — enable the data feeds you want to process (see [Section 4.7 Feeds](#47-feeds))
2. Review **`nlog.config`** and adjust logging settings if needed (see [Section 4.11 nlog.config](#411-nlogconfig)).

#### Step 4: Run the Application

##### Option 1: Run Manually

For testing purposes, or in cases where there is a desire to only run the adapter for a limited period of time (e.g. to collect some data for ad-hoc analysis), the application can be launched by simply running the executable directly:

- **Windows:** `MyGeotabAPIAdapter.exe`
- **Linux / macOS:** `./MyGeotabAPIAdapter`

##### Option 2: Install as a Service

For continuous operation in a production environment, install the application as a service.

**Windows:** (▶️ [How to Install the MyGeotab API Adapter as a Windows Service](https://drive.google.com/file/d/14CdkaAwkSVwsX5MavN1F71LTVDhOpd2P/view?usp=drive_link))

Open PowerShell or Command Prompt as an **Administrator**:

1. Create the service, set to start automatically (replace `C:\<path>` with the actual deployment path; the space after `start=` is required):
   ```
   sc.exe create MyGeotabAPIAdapter binPath="C:\<path>\MyGeotabAPIAdapter_SCD_win-x64\MyGeotabAPIAdapter.exe" start= auto
   ```

2. Set the service to restart on failure — the Windows equivalent of the systemd unit's `Restart=always` / `RestartSec=10` below. The adapter stops itself with a `Fatal` error when it meets a problem it cannot get past, such as database operations that keep timing out, or a database connection that is lost on every attempt, or when one of its services fails with an error it doesn't handle itself (see [Section 5.7](#57-database-connectivity-issues)); in both cases it ends with an error, as it does when a start-up check fails, such as the database being unreachable or at the wrong version, so that the service is restarted, and restarting resumes each feed from the last batch it saved:
   ```
   sc.exe failure MyGeotabAPIAdapter reset= 86400 actions= restart/10000/restart/10000/restart/10000
   ```

   > [!NOTE]
   > **A restart does not undo what made the adapter stop.** When the adapter stops because a batch lost its database connection on 11 attempts in a row (10 retries; see [Section 5.7](#57-database-connectivity-issues)), the restarted adapter starts that batch again from the shortest wait between retries. A batch that ends its database session, or crashes the database server, each time it runs then does so again within about a minute and a half of each restart, and more often under a service that is restarted at once than while the adapter was retrying with growing waits. If that happens, give the service a longer restart delay (the `10000` above is 10 seconds, in milliseconds; likewise `RestartSec=10` in the systemd unit below) or a limit on how often it may start (systemd: `StartLimitIntervalSec=` and `StartLimitBurst=` in the `[Unit]` section), and investigate what the service that logged the `Error` was writing.

3. Start the service:
   ```
   sc.exe start MyGeotabAPIAdapter
   ```

After creating the service, it can be managed from the Services console (`services.msc`). The following commands can also be used:

4. Stop the service:
   ```
   sc.exe stop MyGeotabAPIAdapter
   ```

5. Delete the service:
   ```
   sc.exe delete MyGeotabAPIAdapter
   ```

**Linux (systemd):**

1. Create a service unit file:
   ```
   sudo nano /etc/systemd/system/mygeotabapiadapter.service
   ```

2. Add the following configuration (replacing `<path>` and `<User>` as appropriate):
   ```
   [Unit]
   Description=MyGeotab API Adapter

   [Service]
   ExecStart=/<path>/MyGeotabAPIAdapter_SCD_linux-x64/MyGeotabAPIAdapter
   WorkingDirectory=/<path>/MyGeotabAPIAdapter_SCD_linux-x64
   User=<User>
   Restart=always
   RestartSec=10
   SyslogIdentifier=mygeotab-api-adapter
   Environment=DOTNET_ENVIRONMENT=Production
   Environment=DOTNET_PRINT_TELEMETRY_MESSAGE=false

   [Install]
   WantedBy=multi-user.target
   ```

   `Restart=always` and `RestartSec=10` restart the adapter 10 seconds after it stops, whatever stopped it. If it stops repeatedly at the limit on consecutive lost database connections, see the note after the Windows steps above.

3. Reload the systemd daemon:
   ```
   sudo systemctl daemon-reload
   ```

4. Enable the service to start on boot:
   ```
   sudo systemctl enable mygeotabapiadapter.service
   ```

5. Start the service:
   ```
   sudo systemctl start mygeotabapiadapter.service
   ```

6. Check the status of the service:
   ```
   sudo systemctl status mygeotabapiadapter.service
   ```

##### Option 3: Scheduled Task / Cron Job

A third option is to set up a Scheduled Task (Windows) or cron job (Linux). However, installing as a service (Option 2) is the recommended approach for production use and is not detailed further here.

#### Next Steps

Once the application is running, proceed to the [Section 3 Operator Guide](#3-operator-guide) to learn about data feeds, filtering, data enhancement services, and monitoring.

---

## 2. Architecture Overview

The following diagram provides an overview of the MyGeotab API Adapter solution architecture.

![MyGeotab API Adapter Solution Architecture](images/001D-Arc-MyGeotab-API-Adapter-Solution-Architecture-General-DM2.svg)

Geotab does not host the MyGeotab API Adapter. Rather, the solution must be hosted by the Geotab partner/reseller or customer. It consists of two components — the adapter application and the adapter database. The adapter is a collection of .NET 10.0 Background Services (C#) that interface between the MyGeotab API and the database, pulling data from the former and writing to tables in the latter. Each customer MyGeotab database must have a dedicated adapter and database pair; it is not possible to mix data from multiple MyGeotab databases. The Geotab partner/reseller or customer is responsible for integrating between the adapter database and any downstream applications or databases.

The adapter uses the MyGeotab SDK's [data feed](https://geotab.github.io/sdk/software/api/runner.html#sample:data-feed) mechanism to pull incremental data from a MyGeotab database. Each data feed maintains a version (cursor) that tracks the last-processed record, ensuring that only new or changed data is retrieved on each poll.

### End-to-End Data Flow

```mermaid
flowchart LR
    MG[MyGeotab Database] -->|SDK Data Feeds| FP[Feed Processors x15]
    MG -->|SDK Get Calls| CP[Cache Processors x10]
    FP -->|Stage + Merge| DB[(Adapter Database)]
    CP -->|Upsert| DB
    DB -->|Read| ES[Enhancement Services x2]
    ES -->|Write Locations| DB
    DB -->|Read Updates| DM[DVIRLogManipulator]
    DM -->|Set DVIRLog| MG
    DB -->|Maintain| MS[DatabaseMaintenanceService]
    ORC[Orchestrator] -->|Coordinates| FP
    ORC -->|Coordinates| CP
```

### Services

The adapter runs 30 hosted background services, or 31 with `EnableBatchManifest` on. Each service runs independently and can be enabled or disabled via configuration. Note that some services depend on others — see [Service Interdependencies](#service-interdependencies) for details.

| # | Service | Type | Purpose | Pauses for DB Maintenance |
|---|---------|------|---------|---------------------------|
| 1 | Orchestrator2 | Orchestration | Application initialization, connectivity monitoring, state machine management | No |
| 2 | DatabaseMaintenanceService2 | Maintenance | Database partitioning, statistics updates, index defragmentation | No |
| 3 | AuditLogProcessor2 | Feed Processor | Pulls audit log entries from MyGeotab | Yes |
| 4 | BinaryDataProcessor2 | Feed Processor | Pulls binary data records from MyGeotab | Yes |
| 5 | ChargeEventProcessor2 | Feed Processor | Pulls EV charging event records from MyGeotab | Yes |
| 6 | DeviceStatusInfoProcessor2 | Feed Processor | Pulls device status information from MyGeotab | Yes |
| 7 | DriverChangeProcessor2 | Feed Processor | Pulls driver change records from MyGeotab | Yes |
| 8 | DutyStatusAvailabilityProcessor2 | Feed Processor | Pulls duty status availability records from MyGeotab | Yes |
| 9 | DutyStatusLogProcessor2 | Feed Processor | Pulls duty status log records from MyGeotab | Yes |
| 10 | DVIRLogProcessor2 | Feed Processor | Pulls DVIR (Daily Vehicle Inspection Report) logs from MyGeotab | Yes |
| 11 | ExceptionEventProcessor2 | Feed Processor | Pulls exception event records from MyGeotab | Yes |
| 12 | FaultDataProcessor2 | Feed Processor | Pulls fault diagnostic records from MyGeotab | Yes |
| 13 | FuelAndEnergyUsedProcessor2 | Feed Processor | Pulls fuel and energy usage records from MyGeotab | Yes |
| 14 | LogRecordProcessor2 | Feed Processor | Pulls GPS log records from MyGeotab | Yes |
| 15 | ShipmentLogProcessor2 | Feed Processor | Pulls shipment log records from MyGeotab | Yes |
| 16 | StatusDataProcessor2 | Feed Processor | Pulls status diagnostic records from MyGeotab | Yes |
| 17 | TripProcessor2 | Feed Processor | Pulls trip records from MyGeotab | Yes |
| 18 | ControllerProcessor2 | Cache Processor | Maintains Controller reference data | No |
| 19 | DeviceProcessor2 | Cache Processor | Maintains Device reference data | Yes |
| 20 | DiagnosticProcessor2 | Cache Processor | Maintains Diagnostic reference data | Yes |
| 21 | FailureModeProcessor2 | Cache Processor | Maintains FailureMode reference data | Yes |
| 22 | GroupProcessor2 | Cache Processor | Maintains Group reference data | Yes |
| 23 | RuleProcessor2 | Cache Processor | Maintains Rule reference data | Yes |
| 24 | UnitOfMeasureProcessor2 | Cache Processor | Maintains UnitOfMeasure reference data | No |
| 25 | UserProcessor2 | Cache Processor | Maintains User reference data | Yes |
| 26 | ZoneProcessor2 | Cache Processor | Maintains Zone reference data | Yes |
| 27 | ZoneTypeProcessor2 | Cache Processor | Maintains ZoneType reference data | Yes |
| 28 | FaultDataLocationService2 | Data Enhancement | Interpolates location data for FaultData records | Yes |
| 29 | StatusDataLocationService2 | Data Enhancement | Interpolates location data for StatusData records | Yes |
| 30 | DVIRLogManipulator2 | Manipulator | Propagates DVIR defect updates from adapter database back to MyGeotab | Yes |
| 31 | GcapWriterHeartbeatService | Cloud Analytics Publisher | Runs only with `EnableBatchManifest` on ([Section 4.10](#410-cloudanalyticspublisher)): refreshes this adapter's writer status rows in the publisher's `gcap` schema every 2 minutes, and marks them stopped when the adapter stops cleanly | No |

### Data Feed Processing Model

All feed processors follow the same lifecycle pattern. On each iteration, the processor calls the MyGeotab SDK `GetFeed` method with the last-known feed version, maps the returned entities to database objects, and persists them to the database.

When a `GetFeed` call returns fewer than 1,000 records, the feed is considered **current** (up-to-date). When 1,000 or more records are returned, the feed is considered **behind**. After processing and persisting the returned records, the processor checks this status: if the feed is current, it waits for the configured feed interval before the next iteration; if the feed is behind, it immediately starts the next iteration to catch up as quickly as possible. To avoid exceeding the MyGeotab API rate limit (1 request per second per `GetFeed` entity type), a minimum interval of 1,010 ms is enforced between consecutive `GetFeed` calls.

```mermaid
flowchart TD
    A[Start Iteration] --> B{Check State Machine}
    B -->|Normal| T{1010 ms elapsed since last GetFeed?}
    B -->|Waiting| W[Wait for Restoration]
    W --> B
    T -->|Yes| C[Call MyGeotab GetFeed]
    T -->|No| TW[Throttle Wait]
    TW --> T
    C --> E[Process + Persist Records]
    E --> D{Feed Current? i.e. < 1000 results}
    D -->|Yes| H[Wait Feed Interval]
    D -->|No| A
    H --> A
    style A fill:#2d6a2d,color:#fff
    style C fill:#2d6a2d,color:#fff
    style E fill:#2d6a2d,color:#fff
    style W fill:#cc8800,color:#fff
    style TW fill:#cc8800,color:#fff
```

### State Machine

The adapter uses a state machine to coordinate all services. The state machine tracks the overall application state (`Normal` or `Waiting`) along with the reason for any wait condition. All services check the state machine before each processing iteration.

```mermaid
stateDiagram-v2
    [*] --> Waiting : Application starts
    Waiting --> Normal : Initialization complete
    Normal --> Waiting : MyGeotab connectivity lost
    Normal --> Waiting : Adapter database unavailable
    Normal --> Waiting : Database maintenance in progress
    Waiting --> Normal : Connectivity restored
    Waiting --> Normal : Maintenance complete
```

**State reasons:**

| StateReason | Description |
|-------------|-------------|
| `ApplicationNotInitialized` | The Orchestrator has not yet completed initialization tasks |
| `MyGeotabNotAvailable` | The MyGeotab API is unreachable or authentication has failed |
| `AdapterDatabaseNotAvailable` | The adapter database is unreachable |
| `AdapterDatabaseMaintenance` | Level 2 database maintenance is in progress; services pause to avoid contention |
| `NoReason` | Normal operating state — no wait condition is active |

When Level 2 database maintenance is initiated, the `DatabaseMaintenanceService2` requests a pause from the state machine. Each service that participates in maintenance pausing must acknowledge the pause before maintenance proceeds. The services that do not pause are `Orchestrator2`, `DatabaseMaintenanceService2` (which requests the pause) and, when it runs, `GcapWriterHeartbeatService`. `ControllerProcessor2` and `UnitOfMeasureProcessor2` do pause, before their next update if maintenance is still in progress then, but maintenance does not wait for them.

### Cache Processing Model

The cache processors use a two-tier update model to keep reference data current without overloading the MyGeotab API:

- **Incremental updates** run at a short interval (e.g., every 1-10 minutes). The processor calls the MyGeotab `Get` method and upserts any new or changed entities.
- **Full refreshes** run at a longer interval (e.g., every 24 hours or 7 days). The processor retrieves the complete data set and reconciles it with the database, detecting entities that have been removed from MyGeotab.

The `<Entity>CacheIntervalDailyReferenceStartTimeUTC` settings — one per cache processor — control the starting reference point for interval calculations.

### Database Schema

The adapter database uses the `dbo` schema (SQL Server) or `public` schema (PostgreSQL) within a database named `geotabadapterdb`. The database user is `geotabadapter_client`.

Tables are organized into the following categories:

| Category | Examples | Description |
|----------|----------|-------------|
| Feed Data | LogRecords2, StatusData2, FaultData2, Trips2 | Data points collected using data feeds; high-volume tables are partitioned. Some tables are insert-only (e.g., LogRecords2, StatusData2, FaultData2); the others (e.g., Trips2) are written through a staging table and a merge procedure, which updates a row when MyGeotab changes the record (see [Feed Data Tables](SCHEMA_REFERENCE.md#feed-data-tables)) |
| Reference Data | Devices2, Diagnostics2, Groups2, Users2, Zones2 | Reference data maintained by cache processors; only the latest version of each record is maintained |
| Enhanced Data | FaultDataLocations2, StatusDataLocations2 | Populated by services that augment raw feed data (e.g., location interpolation) |
| Commands | upd_DVIRDefectUpdates2 | Used for issuing data manipulation commands to the Geotab platform |
| Command Exceptions | fail_DVIRDefectUpdateFailures2 | Failed command records with error messages for debugging |
| System | OServiceTracking2, MiddlewareVersionInfo2, stg_* | Adapter runtime metadata, staging tables, and configuration state |

See [Section 7 Database Schema Reference](#7-database-schema-reference) for full details.

### Project Structure

The solution contains the following MyGeotab API Adapter projects (the [Geotab DIG Adapter](../GeotabDIGAdapter/README.md) projects share several of these libraries):

| Project | Description |
|---------|-------------|
| MyGeotabAPIAdapter | Main application — hosted services, dependency injection, configuration, SQL scripts |
| MyGeotabAPIAdapter.CloudAnalyticsPublisher | Cloud Analytics Publisher — optional companion application that publishes the adapter database's tables as Parquet files to cloud storage (see its [README](../MyGeotabAPIAdapter.CloudAnalyticsPublisher/README.md)) |
| MyGeotabAPIAdapter.Configuration | Configuration interfaces, classes, and enums, and the types both adapters share: service options, orchestrator tracking, batch processing results, and the service that ends the process with an error when a service failure stops the adapter |
| MyGeotabAPIAdapter.Database | Database models, data access (Dapper), caches, entity mappers |
| MyGeotabAPIAdapter.Database.EntityPersisters | Generic entity persistence with bulk insert/update |
| MyGeotabAPIAdapter.Exceptions | Custom exception types |
| MyGeotabAPIAdapter.Geospatial | Compass rose, location interpolation, geospatial helpers |
| MyGeotabAPIAdapter.GeotabObjectMappers | MyGeotab SDK object to database entity mappers |
| MyGeotabAPIAdapter.Helpers | Date/time, exception, string, and general helpers |
| MyGeotabAPIAdapter.Logging | Message and entity persistence logging |
| MyGeotabAPIAdapter.MyGeotabAPI | MyGeotab API helper and authentication |
| MyGeotabAPIAdapter.Tests | xUnit test suite |

---

## 3. Operator Guide

### 3.1 Data Feed Concepts

The MyGeotab API Adapter uses the MyGeotab SDK's [data feed](https://geotab.github.io/sdk/software/api/runner.html#sample:data-feed) mechanism to pull data incrementally. Each data feed maintains a **feed version** (a cursor) that tracks the last-processed record. On each poll, the adapter calls `GetFeed` with the last-known version and receives only new or changed records since that version.

Feed versions are stored in the `OServiceTracking2` table (`LastProcessedFeedVersion` column) and are updated after each successful batch. This allows the adapter to resume from where it left off after a restart.

The `FeedStartOption` setting (see [Section 4.6 GeneralFeedSettings](#46-generalfeedsettings)) controls how feeds initialize:

| FeedStartOption | Behavior |
|-----------------|----------|
| `CurrentTime` | Begins pulling data from the current time forward. Historical data is not retrieved. |
| `SpecificTime` | Begins pulling data from the UTC time specified in `FeedStartSpecificTimeUTC`. |
| `FeedVersion` | Resumes from the stored feed version in `OServiceTracking2`. Use this option after a restart to continue from where the adapter left off. |

#### Service Interdependencies

Individual services can be enabled or disabled using the `Enable<EntityType>Cache` and `Enable<EntityType>Feed` settings. This provides flexibility to download only the desired data. However, there are logical dependencies that must be enforced — for example, LogRecord data is useless without knowing which Device it came from.

When a service starts, it checks whether its prerequisite services are already running. If not, warning messages are written to the log and the service will keep checking until its prerequisites are running. For example, if the StatusDataProcessor has been enabled but the DeviceProcessor and DiagnosticProcessor have not, the log will contain messages like:

> `PAUSING SERVICE: MyGeotabAPIAdapter.StatusDataProcessor2 because of the following: > The prerequisite DeviceProcessor2 and DiagnosticProcessor2 have never been run.`

> [!NOTE]
> Because all services start at the same time and some take longer than others to initialize, it is normal to see these messages during the first few minutes after the adapter starts. If services have been enabled appropriately based on the table below, these messages will stop appearing once all services have come online.

A service waiting for its prerequisites writes nothing to the adapter database, so if it is still waiting when [database maintenance](#36-automated-database-maintenance) starts, it counts as paused: Level 2 maintenance and the periodic partition run don't wait for it. The log then shows `PAUSING SERVICE: <service> for database maintenance while it waits for prerequisite services.` and, when maintenance ends, a `RESUMING SERVICE` line. If a service logs that line at every maintenance run, check the earlier `PAUSING SERVICE: <service> because of the following` line, which names the prerequisites it is waiting for: a service whose prerequisite is switched off never processes data, so enable the prerequisites the table below lists. The line can also appear now and then without such an earlier line, for a prerequisite check that took more than about a second (for example under load) or a wait that began during maintenance; it then needs no action.

Six other waits count as paused in the same way, since a service writes nothing to the adapter database during them either:

- **Waiting for connectivity.** A service that has logged `PAUSING SERVICE: <service> while waiting for connectivity restoration.` (for example, after losing its connection to the adapter database, or after a call to MyGeotab failed with an error the adapter doesn't retry within the call, such as MyGeotab reporting its database unavailable with a `DbUnavailableException`) logs `PAUSING SERVICE: <service> for database maintenance while it waits for connectivity restoration.` if maintenance starts while it waits. If connectivity comes back before maintenance ends, the service stays paused until maintenance ends, and logs `RESUMING SERVICE: <service> after database maintenance.` just before its usual `RESUMING SERVICE: <service> after connectivity restoration.`
- **Waiting for the next scheduled start.** A location service whose `<Type>LocationServiceOperationMode` is `"Scheduled"` waits, outside its daily window, until its next start (see [Section 3.4](#34-data-enhancement-services)). Maintenance during that wait logs `PAUSING SERVICE: <service> for database maintenance while it waits until its next scheduled start.`
- **Waiting out the throttle interval.** A location service whose last batch found no records to process waits `<Type>LocationServiceExecutionIntervalSeconds` before it looks again. Maintenance during that wait logs `PAUSING SERVICE: <service> for database maintenance while it waits for its throttle interval to pass.`
- **Waiting to read the defect lists again.** When a batch of DVIR logs names a defect that isn't in the DVIR log feed's copy of MyGeotab's defect lists, the feed reads the defect lists again before it writes the batch, at most once a minute (see the DVIRDefect row of the cache table in [Section 4.5](#45-caches)). A batch that needs a read less than a minute after the last one waits for the rest of that minute. Maintenance during that wait logs `PAUSING SERVICE: DVIRLogProcessor2 for database maintenance while it waits for its interval between forced reads of the defect lists to pass.`
- **Waiting for MyGeotab.** A service in the middle of a call to MyGeotab when maintenance starts logs `PAUSING SERVICE: <service> for database maintenance while it waits for MyGeotab.` This covers the retries the adapter makes when MyGeotab times out or answers that its service is unavailable (HTTP 503), which can go on for a long time without the connectivity wait above. If MyGeotab answers before maintenance ends, the service holds what it fetched and writes it once maintenance has ended. The DVIRLog Manipulator, after a pause during its read of the DVIRLog, reads it again before it writes the update. It also stays paused after a call that fails, since it records the failure in the adapter database, and logs the warning `<service>'s wait for MyGeotab failed (<error>). It stays paused for database maintenance until maintenance ends before it handles the failure.` So does the ExceptionEvent feed after a failed look-up of a rule that the rule cache doesn't know yet (with `TrackZoneStops` set to `false`; see [Section 4.7 Feeds](#47-feeds)), since it then keeps that rule's exceptions and writes the batch straight away. These lines also appear for an ordinary call to MyGeotab that takes more than about a second when maintenance starts.
- **Waiting for the Rule cache.** With `TrackZoneStops` set to `false`, the ExceptionEvent feed waits once, at start-up, for the Rule cache's first update (up to 10 minutes, not counting time paused for database maintenance; see [Section 4.7 Feeds](#47-feeds)). Maintenance during that wait logs `PAUSING SERVICE: ExceptionEventProcessor2 for database maintenance while it waits for the Rule cache to be populated.`

In each case, if maintenance ends while the wait goes on, the service logs `RESUMING SERVICE: <service> after database maintenance. It is still waiting <...>.`, where `<...>` repeats the end of its PAUSING line (`for connectivity restoration`, `until its next scheduled start`, `for its throttle interval to pass`, `for its interval between forced reads of the defect lists to pass`, `for MyGeotab` or `for the Rule cache to be populated`); if the wait ends first, the service stays paused until maintenance ends, then logs `RESUMING SERVICE: <service> after database maintenance.` A stop of the adapter during such a pause logs the warning `CANCELLATION REQUESTED while <service> is paused for database maintenance after or during its wait <...>.` If the wait fails while the service counts as paused (for example, a call to MyGeotab that ends in an error), the service logs the warning `<service> no longer counts as paused for database maintenance: its wait <...> failed.` and handles the failure at once, as it would outside maintenance; the DVIRLog Manipulator's calls and the ExceptionEvent feed's rule look-ups, which stay paused after a failure as described above, don't log it. None of these lines needs any action.

The following table lists the direct service dependencies for each service. Note that the listed dependencies may also have their own dependencies.

| Service | Direct Service Dependencies |
|---------|----------------------------|
| AuditLogProcessor2 | UserProcessor2 |
| BinaryDataProcessor2 | DeviceProcessor2 |
| ChargeEventProcessor2 | DeviceProcessor2 |
| ControllerProcessor2 | None |
| DatabaseMaintenanceService2 | None |
| DeviceProcessor2 | None |
| DeviceStatusInfoProcessor2 | DeviceProcessor2, UserProcessor2 |
| DiagnosticProcessor2 | None |
| DriverChangeProcessor2 | DeviceProcessor2, UserProcessor2 |
| DutyStatusAvailabilityProcessor2 | DeviceProcessor2, UserProcessor2 |
| DutyStatusLogProcessor2 | DeviceProcessor2, UserProcessor2 |
| DVIRLogManipulator2 | DVIRLogProcessor2 |
| DVIRLogProcessor2 | DeviceProcessor2, UserProcessor2 |
| ExceptionEventProcessor2 | DeviceProcessor2, RuleProcessor2, UserProcessor2 |
| FailureModeProcessor2 | None |
| FaultDataLocationService2 | None |
| FaultDataProcessor2 | ControllerProcessor2, DeviceProcessor2, DiagnosticProcessor2, FailureModeProcessor2, UserProcessor2 |
| FuelAndEnergyUsedProcessor2 | DeviceProcessor2 |
| GroupProcessor2 | None |
| LogRecordProcessor2 | DeviceProcessor2 |
| Orchestrator2 | None |
| RuleProcessor2 | None |
| ShipmentLogProcessor2 | DeviceProcessor2, UserProcessor2 |
| StatusDataLocationService2 | None |
| StatusDataProcessor2 | DeviceProcessor2, DiagnosticProcessor2 |
| TripProcessor2 | DeviceProcessor2, UserProcessor2 |
| UnitOfMeasureProcessor2 | None |
| UserProcessor2 | None |
| ZoneProcessor2 | None |
| ZoneTypeProcessor2 | None |

> [!NOTE]
> In addition to the dependencies listed above, all services except Orchestrator2 depend on DatabaseMaintenanceService2 having completed its initial startup tasks (including partition management). This universal dependency is not repeated in the table above.

### 3.2 Device and Diagnostic Filtering

By default, the adapter pulls data for all devices and all diagnostics. Use the `DevicesToTrack` and `DiagnosticsToTrack` settings (see [Section 4.6 GeneralFeedSettings](#46-generalfeedsettings)) to narrow the scope:

- **`DevicesToTrack`**: Set to a comma-separated list of MyGeotab Device IDs to include only those devices. Leave as `"*"` for all devices.
- **`DiagnosticsToTrack`**: Set to a comma-separated list of MyGeotab Diagnostic IDs to include only those diagnostics. Leave as `"*"` for all diagnostics.
- **`ExcludeDiagnosticsToTrack`**: When set to `true`, inverts the `DiagnosticsToTrack` list — listed diagnostics are excluded instead of included.

Filtering applies to StatusData, FaultData, and LogRecord feeds.

### 3.3 Minimum Interval Sampling

[LogRecord](https://developers.geotab.com/myGeotab/apiReference/objects/LogRecord) and [StatusData](https://developers.geotab.com/myGeotab/apiReference/objects/StatusData) entities typically account for a very large proportion of the data volume in a MyGeotab database — hundreds of millions of records per day for fleets of over 100K devices, for example. In some cases, this massive data volume may be deemed excessive and there may be a preference to reduce data volume such that data points are no more frequent than one per device every *x* number of seconds. To address this need, "minimum interval sampling" capability has been added to the MyGeotab API Adapter via the **EnableMinimunIntervalSamplingForLogRecords**, **EnableMinimunIntervalSamplingForStatusData**, **MinimumIntervalSamplingDiagnostics** and **MinimumIntervalSamplingIntervalSeconds** settings in the [Section 4.6 GeneralFeedSettings](#46-generalfeedsettings) section of the `appsettings.json` file.

> [!WARNING]
> There is no way to later back-fill data if minimum interval sampling has been used, other than clearing the adapter database, adjusting `appsettings.json`, and re-running the extraction process.

> [!NOTE]
> Minimum interval sampling does not ensure records are captured at a regular "polling interval" of one record every *n* seconds. Rather, it ensures that a minimum of *n* seconds exists between the DateTime values of records that are written to the adapter database.

#### Minimum Interval Sampling for LogRecords

With regard to LogRecords, minimum interval sampling is applied on a per-Device basis and can be enabled based on the following rules:

1. **`EnableLogRecordFeed`** must be set to `true`.
2. **`EnableDeviceCache`** must be set to `true`. This is because the LogRecordProcessor requires the DeviceCache to be operational.
3. **`EnableMinimunIntervalSamplingForLogRecords`** must be set to `true`. Otherwise, normal processing of LogRecords will occur.
4. **`MinimumIntervalSamplingIntervalSeconds`** must be set to a value ranging from 1 through 3600.
5. *(Optional)* `DevicesToTrack` can be used to limit the collection of LogRecords to a specific set of devices.

#### Minimum Interval Sampling for StatusData

With regard to StatusData, minimum interval sampling is applied on a per-Device + Diagnostic basis and can be enabled based on the following rules:

1. **`EnableStatusDataFeed`** must be set to `true`.
2. **`EnableDeviceCache`** and **`EnableDiagnosticCache`** must both be set to `true`. This is because the StatusDataProcessor requires the DeviceCache and DiagnosticCache to be operational.
3. **`EnableMinimunIntervalSamplingForStatusData`** must be set to `true`. Otherwise, normal processing of StatusData will occur.
4. **`MinimumIntervalSamplingIntervalSeconds`** must be set to a value ranging from 1 through 3600.
5. **`DiagnosticsToTrack`** must be set to a comma-separated list of Diagnostic IDs. The default wildcard (`*`) value cannot be used if `EnableMinimunIntervalSamplingForStatusData` is set to `true`.
6. **`ExcludeDiagnosticsToTrack`** must be set to `false` if `EnableMinimunIntervalSamplingForStatusData` is set to `true`.
7. **`MinimumIntervalSamplingDiagnostics`** must be set to a comma-separated list of Diagnostic IDs that is either the same as the list provided in `DiagnosticsToTrack`, or a subset thereof. Minimum interval sampling will only be applied to StatusData records with Diagnostic IDs in this list. Normal processing will occur for StatusData records with Diagnostic IDs in `DiagnosticsToTrack` but not in `MinimumIntervalSamplingDiagnostics`.
8. *(Optional)* **`DevicesToTrack`** can be used to limit the collection of StatusData to a specific set of devices.

#### Example Configuration

Take the following example highlighting a specific combination of values in the `appsettings.json` file:

```json
"EnableDeviceCache": true,
"EnableDiagnosticCache": true,
"FeedStartOption": "SpecificTime",
"FeedStartSpecificTimeUTC": "2024-04-01T08:00:00Z",
"DevicesToTrack": "*",
"DiagnosticsToTrack": "DiagnosticOilPressureId,DiagnosticIgnitionId,DiagnosticEngineRoadSpeedId",
"ExcludeDiagnosticsToTrack": false,
"EnableMinimunIntervalSamplingForLogRecords": true,
"EnableMinimunIntervalSamplingForStatusData": true,
"MinimumIntervalSamplingDiagnostics": "DiagnosticOilPressureId,DiagnosticEngineRoadSpeedId",
"MinimumIntervalSamplingIntervalSeconds": 300,
"EnableLogRecordFeed": true,
"EnableStatusDataFeed": true
```

Based on the above setting configuration:

- **LogRecords:**
  - The LogRecords2 table in the adapter database will be populated with data for all devices (that the MyGeotab user configured in the [Section 4.3 LoginSettings](#43-loginsettings) section of `appsettings.json` has access to).
  - The minimum interval between successive LogRecords for a given device will be 300 seconds (5 minutes).
- **StatusData:**
  - The StatusData2 table in the adapter database will be populated with data for all devices (that the MyGeotab user configured in the [Section 4.3 LoginSettings](#43-loginsettings) section of `appsettings.json` has access to).
  - Only StatusData records with the `DiagnosticOilPressureId`, `DiagnosticIgnitionId` and `DiagnosticEngineRoadSpeedId` Diagnostic IDs will be collected.
  - All StatusData records with the `DiagnosticIgnitionId` Diagnostic ID will be collected.
  - For StatusData records with the `DiagnosticOilPressureId` and `DiagnosticEngineRoadSpeedId` Diagnostic IDs, the minimum interval between successive StatusData records for a given device will be 300 seconds (5 minutes).

See [Section 4.6 GeneralFeedSettings](#46-generalfeedsettings) for all related settings.

### 3.4 Data Enhancement Services

The FaultDataLocationService and StatusDataLocationService interpolate geographic location data for FaultData and StatusData records using LogRecord GPS data as a reference.

```mermaid
flowchart TD
    A[Read unprocessed FaultData2/StatusData2 records] --> B[Get lag and lead LogRecords within DateTime range]
    B --> C[Interpolate latitude, longitude, speed, bearing, direction]
    C --> D[Write results to FaultDataLocations2/StatusDataLocations2]
    D --> E[Mark records as processed]
    style A fill:#2d6a2d,color:#fff
    style D fill:#2d6a2d,color:#fff
```

**Key points:**
- The **LogRecord feed must be enabled** for interpolation to work — LogRecord GPS data is the reference source.
- The `BufferMinutes` setting (default: 1440) delays processing to allow LogRecord data to accumulate before interpolation begins.
- Monitor progress via the `vwStatsForLocationInterpolationProgress` view.
- Operation mode can be `"Continuous"` (runs all the time) or `"Scheduled"` (runs during a daily window).

See [Section 4.8 DataEnhancementServices](#48-dataenhancementservices) for all configuration settings.

### 3.5 DVIRLog Manipulator

The DVIRLogManipulator service provides bidirectional DVIR workflow: the DVIRLog feed pulls DVIR data down from MyGeotab, and the DVIRLogManipulator pushes defect updates back to MyGeotab.

```mermaid
flowchart TD
    A[Read pending updates from upd_DVIRDefectUpdates2] --> B[Call MyGeotab API Set DVIRLog]
    B --> C{Success?}
    C -->|Yes| D[Delete update record]
    C -->|No| E[Move to fail_DVIRDefectUpdateFailures2]
    C -->|MyGeotab unreachable| F[Keep in upd_DVIRDefectUpdates2 and try again later]
    style A fill:#2d6a2d,color:#fff
    style D fill:#2d6a2d,color:#fff
    style E fill:#cc3333,color:#fff
```

Using the DVIRLog Manipulator, it is possible — without directly using the MyGeotab API — to:

- Add repair remarks to existing DVIRDefects
- Change the repair status of existing DVIRDefects

**End-to-End Bidirectional Workflow Scenario:**

A practical example where the DVIRLog Manipulator could be used is an integration between Geotab and an enterprise asset management (EAM) system. In this scenario:

| Step | Detail |
|------|--------|
| 1 | Using the Geotab Drive app, drivers completing vehicle inspection reports (DVIRs) log any defects that they discover. |
| 2 | The MyGeotab API Adapter's DVIRLog processor retrieves the DVIRLogs and writes them to tables (`DVIRLogs2`, `DVIRDefects2`, `DVIRDefectRemarks2`) in the adapter database. |
| 3 | A third-party integration service extracts the defect information from the adapter database and generates repair work orders in the EAM system. |
| 4 | As repair remarks are added to the work orders in the EAM and when the repair orders are closed upon completion of corrective maintenance activities, the third-party integration service writes these remarks and updates to the `upd_DVIRDefectUpdates2` table in the adapter database. |
| 5 | The DVIRLog Manipulator service captures the repair remarks and status updates as they are written to the `upd_DVIRDefectUpdates2` table and makes the appropriate updates to the corresponding DVIRLogs in the Geotab system. |
| 6 | Drivers using the Geotab Drive app as well as supervisors and fleet managers using the MyGeotab web-based application are able to keep up-to-date on the status of repairs as updates flow from the EAM system into the Geotab system via this workflow. |

The above workflow is illustrated with diagrams in the [DVIRLog Manipulator section](https://docs.google.com/presentation/d/1PhsDhZwj23i2oWXrqZozf4h0svUEHZLnFXtzMYyk4kQ/edit#slide=id.g79aa91c757_2_74) of the MyGeotab API Adapter presentation.

**Usage:**

1. Enable the DVIRLog feed (`EnableDVIRLogFeed: true` — see [Section 4.7 Feeds](#47-feeds)).
2. Enable the DVIRLogManipulator (`EnableDVIRLogManipulator: true` — see [Section 4.9 Manipulators](#49-manipulators)).
3. Insert DVIR defect update records into the `upd_DVIRDefectUpdates2` table per the rules below.

**Rules for Insertion Into the `upd_DVIRDefectUpdates2` Table:**

| Rule | Detail |
|------|--------|
| 1 | Values must always be provided for the `DVIRLogId`, `DVIRDefectId` and `RecordCreationTimeUtc` fields. |
| 2 | The value provided for `DVIRLogId` must correspond to the `id` of the record in the DVIRLogs2 table which represents the DVIRLog to be updated. |
| 3 | The value provided for `DVIRDefectId` must correspond to the `id` of the record in the DVIRDefects2 table which represents the DVIRDefect to be updated. |
| 4 | **To add a remark** to a DVIRDefect: Values must be provided for the `Remark`, `RemarkDateTimeUtc` and `RemarkUserId` fields. |
| 5 | **To update the repair status** of a DVIRDefect: Values must be provided for the `RepairDateTimeUtc`, `RepairStatusId` and `RepairUserId` fields. |
| 6 | **To add a remark and update the repair status** at the same time: Values must be provided for the `Remark`, `RemarkDateTimeUtc`, `RemarkUserId`, `RepairDateTimeUtc`, `RepairStatusId` and `RepairUserId` fields. |
| 7 | The `RepairStatusId` of a DVIRDefect **cannot be changed** once it has been set to `1` (Repaired) or `2` (NotNecessary). |
| 8 | The only values that may be supplied for `RepairStatusId` are `1` (Repaired) or `2` (NotNecessary) — other than `null` when only a repair remark is to be added. |
| 9 | Values provided for `RepairUserId` and `RemarkUserId` must correspond to the `id` values of records in the Users2 table which represent valid User Ids in the MyGeotab database. The User associated with `RepairUserId` must have **"Mark Asset Inspection logs as repaired"** and **"Administer Asset Inspection logs"** clearances. The User associated with `RemarkUserId` must have **"Perform Asset Inspections"** and **"Administer Asset Inspection logs"** clearances. |

**Feedback and Exceptions:**

DVIRLog updates made by the DVIRLogManipulator service are captured by the DVIRLog Processor and written to the adapter database as updates to the DVIRLogs2, DVIRDefects2 and DVIRDefectRemarks2 tables. Records that have been processed are deleted from the `upd_DVIRDefectUpdates2` table.

Any rows in `upd_DVIRDefectUpdates2` that do not pass validation checks or for which exceptions are encountered will be copied to the `fail_DVIRDefectUpdateFailures2` table before being deleted from `upd_DVIRDefectUpdates2`. The `FailureMessage` column provides details about the reason why a given command failed. Some rows are instead kept in `upd_DVIRDefectUpdates2`, with no failure record, and processed again on the next run: when MyGeotab can't be reached while the adapter reads the row's DVIR log (the adapter then waits until MyGeotab is reachable again) or writes the update to MyGeotab (the DVIR update service alone then waits before it tries again, 30 seconds at first, doubling with each further such failure up to 10 minutes, never less than `DVIRLogManipulatorIntervalSeconds`, and less if the adapter pauses first for database maintenance or a lost connection, and the rows after it in the batch stay queued too; an update that MyGeotab rejects as invalid or as a duplicate is still recorded as failed; the adapter takes MyGeotab's report that its database is unavailable to mean that the update was not applied, so if MyGeotab had in fact applied it, the next try adds a remark a second time, or records a repair status as failed because it is already set), when an adapter database step keeps timing out (the adapter then stops), and when the adapter is stopped while a row is being processed, including a row whose update MyGeotab has already applied but which can't be deleted within the grace period after the stop. In that last case, a message in the log names the update, its DVIR log and its defect. A row whose update MyGeotab has already applied, but which then can't be deleted from `upd_DVIRDefectUpdates2` without a stop, is recorded in `fail_DVIRDefectUpdateFailures2` with a `FailureMessage` saying that the update was applied in MyGeotab: don't queue that update again. If that failure record can't be written either, the row is kept, an error names the update, its DVIR log and its defect, and the adapter stops ([Section 5.7](#57-database-connectivity-issues) has the details).

> [!WARNING]
> Rows are never deleted from the `fail_DVIRDefectUpdateFailures2` table. It is up to the integrator to delete rows from this table once the error messages have been evaluated and appropriate actions have been taken.

### 3.6 Automated Database Maintenance

There are many indexes on tables within the adapter database. These indexes facilitate high-performance querying, but become fragmented over time, leading to performance degradation if no maintenance is performed. The `DatabaseMaintenanceService2` provides automated database maintenance capabilities — including database partitioning and index maintenance — without the need for regular manual intervention. This should enable performance to remain strong even with millions or billions of records in the different tables.

> [!NOTE]
> If technical resources with sufficient database maintenance knowledge are available and there is a desire to implement more-advanced database maintenance strategies, the `EnableLevel1DatabaseMaintenance` and `EnableLevel2DatabaseMaintenance` settings in [Section 4.2 DatabaseSettings](#42-databasesettings) can be used to disable the built-in capabilities. However, partition management cannot be disabled.

#### Partition Management

The `spManagePartitions` stored procedure (SQL Server) or function (PostgreSQL) is executed by `DatabaseMaintenanceService2` when the adapter starts — before any other service writes data — and then every 20 days, with the other services paused while it runs. Each time it is executed, partitions will be created as needed up to and including for the month following that of the current day. This ensures that partitions will always be in-place when they are needed for any incoming data.

On PostgreSQL the function works in batches: one call creates at most 180 partitions, across all the partitioned tables, and returns whether more remain to be created. Each run therefore calls it again until none remain, each call in its own transaction, so that no transaction holds more than one batch's share of PostgreSQL's lock table (see the warning under [Step 6](#step-6-determine-data-collection-start-date-and-execute-spmanagepartitions-function) of the PostgreSQL database setup). On SQL Server, one execution of the procedure creates every partition needed.

- Partitions are created on a monthly, weekly, or daily basis depending on the initial configuration.
- `DBPartitionInfo2` stores the initial partition parameters.

**If a partition maintenance run fails**, what happens depends on which run it is. A failure of the run at startup **stops the adapter**, because the adapter must not write records before the partitions they belong in exist: correct the cause given in the log and start the adapter again. A failure of a later, periodic run is logged at `Error` and recorded in `DBMaintenanceLogs2` with `Success` set to false, the other services are released from the pause, and the adapter carries on. Like the Level 1 and Level 2 statements below, each execution of `spManagePartitions` in the periodic run is given a single attempt of up to an hour, and a timeout is not retried. On PostgreSQL, a run that has several batches to create calls the function once for each, so it can keep the other services paused for longer than that; and when a call fails, the batches created by the calls before it stay. The run is then attempted again 60 minutes after the failed attempt ended, and so on for as long as the failure persists — about hourly, or every two hours when each attempt runs to its one-hour limit; meanwhile the partitions created by the last successful run remain in place. They last at least until the end of the calendar month after the one that run happened in, and **once fewer than two days of them remain the adapter stops**, as a failed run at startup does. A run falls due at least six days before that point, so a failure has at least six days of further attempts first. The periodic run waits at most 15 minutes for the other services to pause. If one of them hasn't paused by then, the run fails in the same way without creating anything: it is logged at `Error` (*"DatabaseMaintenanceService2 … database partition maintenance did not run because other services did not pause within 15 minutes …"*), after a warning that names the services that didn't pause, recorded with `Success` set to false, the services that did pause are released, and the run is attempted again 60 minutes later. The query under Level 2 below lists failed partition runs too.

On PostgreSQL, a record dated after the last partition — from a device whose clock runs ahead, say — is stored in its table's DEFAULT partition. When `spManagePartitions` later creates the partition that record belongs in, it moves the record into it in the same run.

**Choosing the Right Partition Interval:**

| Fleet Size | Recommended Partition Interval |
|------------|-------------------------------|
| Up to low thousands | `monthly` |
| Low to mid tens of thousands | `weekly` |
| Mid tens of thousands and over | `daily` |

> [!NOTE]
> The suggested partition interval choices above are only general guidelines and may not be ideal for any specific fleet. It may be a worthwhile exercise to set up a test environment and experiment with the different partition intervals to see which one results in better query performance once a significant amount of data has been collected.

#### Level 1 Maintenance (Non-Interfering)

Level 1 database maintenance involves unobtrusive operations that can be executed while the adapter is online and operating normally. It is configured via the `EnableLevel1DatabaseMaintenance` and `Level1DatabaseMaintenanceIntervalMinutes` settings in [Section 4.2 DatabaseSettings](#42-databasesettings). Level 1 maintenance utilizes the `vwStatsForLevel1DBMaintenance` view.

**PostgreSQL:**

- **VACUUM and ANALYZE:** Performed on tables meeting any of these criteria:
  - Dead tuple ratio greater than 0.2
  - Over 1,000 dead tuples
- **ANALYZE Only:** Performed on tables where the modification ratio since the last analysis is greater than 0.1.

**SQL Server:**

- **UPDATE STATISTICS:** Performed on tables with more than 1,000 modifications since their statistics were last updated, where those modifications amount to more than 10 percent of the table's rows.

**Tables with unusual names are skipped (both engines):** a maintenance statement names its table in the SQL text itself, so a table whose name holds any character other than the unaccented letters A-Z and a-z, digits, underscores and hyphens (a space, a `$` or an accented letter such as `é`, say), or begins with a digit or a hyphen, is never placed in one. When such a table needs Level 1 maintenance, it is skipped with a warning that names it and quotes the name that can't be used, the other tables are still maintained, the run is recorded as successful, and its completion line says how many tables were skipped. The adapter creates no such names, so only a table of your own in `dbo` (SQL Server) or `public` (PostgreSQL) can have one; see [Section 5.5](#55-automated-database-maintenance-issues) for what to do. Before version 5.3.0.0, such a table failed the whole run, on every run, and the tables after it went unmaintained.

**A table that can't be maintained no longer stops the run (both engines):** since version 5.3.0.0, when the database refuses the Level 1 statement for one table — on SQL Server, for example, because the adapter's login lacks a permission or a DDL trigger of your own refuses `UPDATE STATISTICS`; on PostgreSQL because of an error raised by an index expression that `ANALYZE` evaluates (an expression index whose function raises an error, or one that the table's owner may not execute, say); on either, a deadlock that still occurs after three retries — the adapter logs one `Error` line for it and goes on to the next table. Before, the first such table ended the run, and every table after it in the view's order went unmaintained, on every run, until someone fixed it. The line names the operation, the table and the database's message:

> Level 1 database maintenance could not *update statistics on table dbo.Example*. The database's message: *…* This table is counted as failed, and the run goes on to the next table.

On PostgreSQL the operation is *analyze table public.Example*, or *vacuum and analyze table public.Example* for a table that needs both. Such a table is one unit: if its `VACUUM` is refused, its `ANALYZE` is not attempted in that run, and the table counts once. The line follows the statement's own `Error` entry, which carries the exception's details. A run that has visited every table the view listed is **recorded as successful** in `DBMaintenanceLogs2` even when some of its tables failed, in the same way as a run that skipped a table with an unusual name, and its completion line is then a **warning** instead of the usual *"Level 1 database maintenance completed successfully."*:

> Level 1 database maintenance completed with *N* table(s) failed; see the errors above. The run is recorded as successful, and the failed tables will be attempted again in the next run. Duration: *…*

That warning is the sign that tables went unmaintained: search the log for *"table(s) failed"*. The query for failed runs under Level 2 below doesn't list these runs. They are recorded as successful because nothing but the Level 1 schedule reads a Level 1 record: recording them as failed would not get the table fixed, and would only change when the next run starts, since a failed run is spaced from its end rather than its start. Level 2 records a run with failed index operations in the same way. The failed table is attempted again in the next run, and fails again until its cause is dealt with. See [Section 5.5](#55-automated-database-maintenance-issues) for what to do.

**A table the login may not maintain is skipped, not failed (PostgreSQL):** `VACUUM` and `ANALYZE` don't refuse a table that the adapter's login may not vacuum or analyze. PostgreSQL skips it with a warning of its own, which the adapter doesn't log, and the adapter logs the table as maintained, with no `Error`. The login may maintain every table in a database it owns, as it owns the database created in [Section 7.2 Database Setup](#72-database-setup); in a database it doesn't own, only a table it owns or, from PostgreSQL 17, one on which it has been granted the `MAINTAIN` privilege. So only a table of your own in `public` that belongs to another role, in a database the login doesn't own, is skipped in this way: make it belong to the adapter's login, grant the login `MAINTAIN` on it (PostgreSQL 17 and later), or maintain it yourself.

**A lock timeout fails the table (PostgreSQL):** where an administrator has set a `lock_timeout` for the adapter's login or database, a Level 1 statement that waits longer than that for a lock another session holds on its table (SQLSTATE 55P03) is logged in the same way, with the reason:

> Level 1 database maintenance could not *analyze table public.Example*, because it waited longer than the lock timeout for a lock on the table. The database's message: *…* This table is counted as failed, and the run goes on to the next table. A second lock timeout in this run would end it.

A **second** lock timeout in the same run ends the run, which is recorded as failed: it says that something is locking table after table, and going on would add one wait for each of them. Its line ends *"This is the second lock timeout in this run, which ends the run; it is recorded as a failed run."* On SQL Server the adapter sets no `LOCK_TIMEOUT`, so a statement waits for a lock until its hour runs out; a lock timeout (error 1222) can occur there only if code of your own sets one.

**A statement that times out fails the table (both engines):** since version 5.3.0.0, a Level 1 statement that times out is logged in the same way, with how long its call took, retries included, and the run goes on to the next table. On PostgreSQL that is a statement stopped by a `statement_timeout`, or on PostgreSQL 17 and later a `transaction_timeout`, that an administrator has set for the adapter's login or database and that is shorter than the table's `ANALYZE` or `VACUUM`, or a statement someone cancelled (`pg_cancel_backend`, or *Cancel* in a tool such as pgAdmin); and on either engine, a statement that ran out of the adapter's own command timeout of an hour. A timeout used to end the run, on every run, so the tables after a large one that always timed out were never maintained.

> Level 1 database maintenance could not *analyze table public.Example*, because the statement timed out; it took *00:01:00* in all, retries included. The database's message: *57014: canceling statement due to statement timeout* This table is counted as failed, and the run goes on to the next table. The statements that timed out in this run have taken *00:01:00* in all; a timeout that brings that to 02:00:00 ends the run.

The message is the database client's: for the adapter's own hour it is *"Execution Timeout Expired. …"* on SQL Server and *"Timeout during reading attempt"* on PostgreSQL. The table counts towards the run's completion warning above, and is attempted again in the next run.

**Two hours of timeouts end the run:** the timeout that brings the time taken by the run's timed-out statements to two hours or more ends the run, which is recorded as failed. Its line ends *"The statements that timed out in this run have taken … in all, which reaches the limit of 02:00:00; this ends the run, and it is recorded as a failed run."*, and that table isn't counted. What counts is the time each timed-out statement's call took, retries included (a deadlock, a lost connection or a failure to open a connection before the attempt that timed out): the time lost on that table. A `VACUUM` that succeeded before a table's `ANALYZE` doesn't count, and lock timeouts are counted apart. With the adapter's own hour, normally the first timeout fails its table and the second ends the run (retries before a timeout count too, so the end can come sooner); with a `statement_timeout` of a minute, about 120 tables can time out before the run ends. The limit exists because a run with timeouts costs time: Level 2, which follows Level 1 in the same pass of the service, is checked against its maintenance window only once Level 1 is done, and a run that the limit doesn't end is recorded as successful, so the next is due `Level1DatabaseMaintenanceIntervalMinutes` after its start and meets the same timeouts again. Partition maintenance isn't affected: it runs before Level 1.

**To stop timeouts on PostgreSQL:** exempt the adapter's login from the timeout in its database: `ALTER ROLE <login> IN DATABASE <database> SET statement_timeout = 0;` (and on PostgreSQL 17 and later, `ALTER ROLE <login> IN DATABASE <database> SET transaction_timeout = 0;`). A setting for the role in the database overrides one for the role (`ALTER ROLE <login> SET …`), which overrides one for the database (`ALTER DATABASE <database> SET …`); a setting in the connection string's `Options` overrides all of them. Check what the adapter gets by connecting as its login and running `SHOW statement_timeout;`. The new value applies to new sessions. If the timeout is right for your database, find what holds the table up instead (`pg_locks` and `pg_stat_activity`). For a statement that runs out of the adapter's own hour, on either engine, see the timeout row under [Automated Database Maintenance Issues](#55-automated-database-maintenance-issues).

**To end a run that is under way**, stop the adapter. Cancelling its statement only fails that table. Ending the statement's session (`pg_terminate_backend`) is a lost connection: the statement is retried, up to three times, and the run ends if the retries fail too.

**What still ends a Level 1 run (both engines):** the failures that end a Level 2 run, except a timeout or a cancel of the statement (see [Level 2](#level-2-maintenance-interfering) below): a stop of the adapter; a database connection that is lost, or can't be opened, after the retries described under Level 2; an error that affects the whole database, such as a full transaction log or disk, or database corruption; on PostgreSQL, an administrator's or the server's intervention other than a timeout or a cancel, such as ending the adapter's session or shutting the server down; a second lock timeout, or two hours of timeouts (see above); and an error that isn't the database's. A stop isn't a failure: the run ends without an `Error` and isn't recorded, so Level 1's schedule goes on from its last recorded run once the adapter is started again. For each of the others, later statements would meet the same problem, so the run stops, is logged at `Error` and recorded as failed, as described under Level 2.

**Staging tables are left out (both engines):** since version 5.3.0.0, Level 1 and Level 2 maintenance leave alone the tables whose names begin with `stg_` (the staging tables). The adapter empties each staging table every time it merges a batch into the main table, so their statistics, or a rebuilt index, have no lasting value, and working on one while a merge ran only got in the merge's way: on SQL Server, Level 1 and the merge could deadlock, and on PostgreSQL the merge had to wait. The database's own automatic statistics updates (SQL Server) and autovacuum (PostgreSQL) still look after them. The rule goes by the name alone: a table of your own in `dbo` (SQL Server) or `public` (PostgreSQL) whose name begins with `stg_` is left out too, so maintain such a table yourself.

**How many partitions, and what Level 1 costs on SQL Server:** each partitioned table has roughly (now − `MinDateTimeUTC`) / partition interval partitions, plus those created ahead, up to the end of the next calendar month, where `MinDateTimeUTC` and the partition interval are the values `spManagePartitions` was given when the database was set up (see [Section 7.2 Database Setup](#72-database-setup)). Daily partitions over seven years give over 2,500 partitions per table; monthly ones, about 85. On SQL Server, the time Level 1 takes to read `vwStatsForLevel1DBMaintenance` grows with the number of partitions times the number of statistics objects on the adapter's tables. Since version 5.3.0.0 that read costs CPU time only: the view reads each statistics object through `fnStatsForLevel1DBMaintenance`, one at a time, so it holds one call's memory at a time rather than memory that grows with the number of partitions times statistics objects. (Before 5.3.0.0, on a database with many partitions, the read could exhaust SQL Server's memory.)

#### Level 2 Maintenance (Interfering)

Level 2 database maintenance involves rebuilding indexes, which is more obtrusive and must be done within a database maintenance window during which adapter services are paused to avoid contention. It is configured via the `EnableLevel2DatabaseMaintenance`, `Level2DatabaseMaintenanceIntervalMinutes`, `EnableLevel2DatabaseMaintenanceWindow`, `Level2DatabaseMaintenanceWindowStartTimeUTC` and `Level2DatabaseMaintenanceWindowMaxMinutes` settings in [Section 4.2 DatabaseSettings](#42-databasesettings). Level 2 maintenance utilizes the `vwStatsForLevel2DBMaintenance` view.

When Level 2 maintenance is initiated, all participating services are paused via the state machine before maintenance proceeds. It can be restricted to a daily time window, which may cross midnight UTC: a window starting at 23:00 UTC and lasting 120 minutes lets a run start at any time from 23:00 to 01:00 UTC. Since version 5.3.0.0 a new installation's `appsettings.json` does this: Level 2 runs once a night, in a window that opens at 06:00 UTC and lasts 60 minutes, so the other services are paused for it once a day rather than about once an hour. Choose a window when the adapter's database is least busy. An upgraded installation keeps its own settings; the [upgrade guide for 5.3.0.0](docs/upgrade-guides/v5.3.0.0.md) says how to adopt the nightly window.

**PostgreSQL:**

- **REINDEX:** Performed on indexes that are over 1,000 bytes in size and have a measured bloat ratio greater than 0.3.

The bloat ratio is an index's free space divided by its size. The `pgstattuple` extension measures it, but reads the whole index to do so, while the other services are paused. So `vwStatsForLevel2DBMaintenance` first estimates, from the database's catalog and statistics alone, the most free space each index could hold, and measures with `pgstattuple` only the indexes whose estimate is over 0.25 or can't be made: on a table that has never been analyzed, for example, for a partial index, whose row count `ANALYZE` only estimates from a sample, or for an index on a column whose `n_distinct` has been set by hand. The view lists only valid B-tree indexes, the only kind the adapter creates. Level 2 leaves any other index alone: one of another type, such as BRIN, GIN, SP-GiST, hash or GiST, for which `pgstattuple` raises an error (for hash and GiST, on PostgreSQL minor releases before November 2025), and an invalid index, which a failed `CREATE INDEX CONCURRENTLY` leaves behind and `pgstattuple` refuses. Before version 5.3.0.0 one such index, added by hand, made every Level 2 run fail. Maintain an index of your own of another type yourself, and drop an invalid index or rebuild it with `REINDEX`. Every other index carries its estimate, which is designed to be an upper bound and is never acted on: the view's `IndexBloatRatioMeasured` column says which ratios were measured, and only those indexes are rebuilt. The estimate trusts the statistics that `VACUUM` and `ANALYZE` keep: the gap between 0.25 and the rebuild threshold of 0.3 absorbs a row count a few percent too high, but not statistics that are wrong in other ways. One kind of index has a schedule of its own: an index other than a unique one on NOT NULL columns, on a table of more than about 45 million rows (at the default statistics target of 100), whose distinct keys `ANALYZE`'s sample can't count reliably. Measuring every such index on every run would read most of a large database's indexes, so it is measured when its estimate is over 0.25, and otherwise once its own day of the week (UTC; a different day for different indexes) has come round since the last successful Level 2 run: once a week on the nightly default, and on every run when runs are a week or more apart. If its estimate is too low, its rebuild can come up to a week late, or another week each time the run that measures it stops at the window's end before reaching it. After resetting a column's `n_distinct`, run `ANALYZE` on its table: until then the statistics keep the value that was set. Each run logs how many indexes the view listed and how many of them were measured.

**SQL Server:**

- **REBUILD Entire Index:** An entire index is rebuilt if more than half of its partitions are over 30 percent fragmented.
- **REBUILD Index Partition:** An index partition is rebuilt if it is over 30 percent fragmented (and not already captured as part of an entire index rebuild).
- **REORGANIZE Index:** An index partition (or an entire index if there is only one partition) is reorganized if it is between 10 and 30 percent fragmented (and not already captured as part of an entire index rebuild).

Since version 5.3.0.0, `vwStatsForLevel2DBMaintenance` doesn't list XML or spatial indexes, or indexes other than columnstore indexes whose `ALLOW_PAGE_LOCKS` is `OFF`: Level 2 can't rebuild or reorganize one partition of an XML or spatial index, or reorganize an index without page locks, and before 5.3.0.0 one such index, added by hand, could make every Level 2 run fail. The adapter creates none of them; maintain such an index of your own yourself.

**Indexes with unusual names are skipped (both engines):** as at Level 1, an index that needs Level 2 maintenance is skipped with a warning that names it when its name — or, on SQL Server, its table's name — holds any character other than the unaccented letters A-Z and a-z, digits, underscores and hyphens, or begins with a digit or a hyphen. The warning quotes the name that can't be used, so on SQL Server it tells you whether it is the index or its table that needs renaming. The other indexes are still maintained, the run is recorded as successful, and its completion line says how many indexes were skipped. On SQL Server, an index is warned about and counted once, however many of its partitions need maintenance. See [Section 5.5](#55-automated-database-maintenance-issues) for what to do.

**An index that can't be maintained no longer stops the run (both engines):** since version 5.3.0.0, when the database refuses the statement for one index — on SQL Server, for example, because a resumable index operation is paused on it, one of its partitions is on a read-only filegroup, the adapter's login lacks a permission, or a trigger of your own raises an error; on PostgreSQL because of a missing permission or an error raised by an index expression; on either, a deadlock that still occurs after three retries — the adapter logs one `Error` line for it and goes on to the next index. Before, the first such index ended the run, and every index after it in the view's order went unmaintained, on every run, until someone fixed it. The line names the operation, the index, its table (and on SQL Server the partition, where one partition is maintained) and the database's message:

> Level 2 database maintenance could not *rebuild index IX_Example on table dbo.Example*. The database's message: *…* This index operation is counted as failed, and the run goes on to the next index.

It follows the statement's own `Error` entry, which carries the exception's details. A run that has visited every index the view listed is **recorded as successful** in `DBMaintenanceLogs2` even when some of its index operations failed, in the same way as a run that skipped an index with an unusual name, and its completion line is then a **warning** instead of the usual *"Level 2 database maintenance completed successfully."*:

> Level 2 database maintenance completed with *N* index operation(s) failed; see the errors above. The run is recorded as successful, and the failed operations will be attempted again in the next run. Duration: *…*

That warning is the sign that indexes went unmaintained: search the log for *"index operation(s) failed"*. The query for failed runs below doesn't list these runs. They are recorded as successful because recording them as failed would not get the index fixed and would change the schedule: on PostgreSQL, the indexes that `vwStatsForLevel2DBMaintenance` measures once a week are counted from the last successful run, so they would be measured on every run; and a failed run is spaced from its end, which would start each night's run later in the window. The failed index is attempted again in the next run, and fails again until its cause is dealt with. On SQL Server, a whole-index rebuild that fails is attempted once in a run: the index's other partitions are not then rebuilt or reorganized one by one. See [Section 5.5](#55-automated-database-maintenance-issues) for what to do.

**A lock timeout passes over the table (PostgreSQL):** where an administrator has set a `lock_timeout` for the adapter's login or database, a `REINDEX` that waits longer than that for a lock another session holds on its table (SQLSTATE 55P03) is logged in the same way, with the reason:

> Level 2 database maintenance could not *reindex index public.IX_Example on table public.Example*, because it waited longer than the lock timeout for a lock on the table. The database's message: *…* This index operation is counted as failed; the table's other indexes are passed over for the rest of this run, and the run goes on. A second lock timeout in this run would end it.

The table's other indexes are then passed over for the rest of the run without a statement, since they would wait for the same lock, and the completion line adds *"; N table(s) passed over for the rest of this run after a lock timeout"*. For a partitioned table, the table is the partition the index belongs to. A **second** lock timeout in the same run ends the run, which is recorded as failed: it says that something is locking table after table, and going on would add one wait for each of them. Its line ends *"This is the second lock timeout in this run, which ends the run; it is recorded as a failed run."* On SQL Server the adapter sets no `LOCK_TIMEOUT`, so a statement waits for a lock until its hour runs out, as described below; a lock timeout (error 1222) can occur there only if code of your own sets one.

**What still ends a Level 2 run (both engines):** a stop of the adapter; a database connection that is lost, or can't be opened, after the retries described below; an error that affects the whole database — on SQL Server one of severity 17 or higher (a full transaction log or filegroup, out of memory and other insufficient resources, and from severity 20 fatal errors, database corruption among them) or a database that is read-only (error 3906); on PostgreSQL insufficient resources such as a full disk, out of memory or too many connections (SQLSTATE class 53), an administrator's or the server's intervention such as a `statement_timeout`, a cancelled statement or a shutdown (class 57), an I/O error (class 58), an internal error, database corruption among them (class XX), a read-only transaction (25006), or, from PostgreSQL 17, a `transaction_timeout` set for the adapter's login or database, which ends the session (25P04); a statement that runs out of its hour; and an error that isn't the database's. A stop isn't a failure: the run ends without an `Error` and isn't recorded, so Level 2's schedule goes on from its last recorded run once the adapter is started again. For each of the others, later statements would meet the same problem, so the run stops, is logged at `Error` and recorded as failed, as described below. Database corruption therefore ends every Level 2 run until it is repaired. Together, the longest Level 2 can keep the other services paused is the time its work takes, plus at most two `lock_timeout` waits, plus up to the hour of a statement that times out, plus up to three further attempts, of up to an hour each, for a statement retried after a deadlock or a lost connection.

**Staging tables' indexes are left out (both engines):** since version 5.3.0.0, `vwStatsForLevel2DBMaintenance` doesn't list the indexes of tables whose names begin with `stg_` (the staging tables; see Level 1 above). Each merge empties its staging table, so rebuilding one of its indexes is pointless.

**If a Level 1 or Level 2 run fails** — because a maintenance view cannot be read, a Level 1 or Level 2 statement fails in one of the ways that end the run (see above), or on PostgreSQL because the adapter's database login may not execute `pgstattuple`, which the Level 2 view uses — the failure is logged at `Error` and recorded in `DBMaintenanceLogs2` with `Success` set to false, and the adapter carries on. The other services are released from the Level 2 pause, and the failed level is not attempted again until its interval, `Level1DatabaseMaintenanceIntervalMinutes` or `Level2DatabaseMaintenanceIntervalMinutes`, has elapsed - measured from when the failed run ENDED, so a run that failed after running longer than its interval is not attempted again at once. A Level 2 run that cannot start because another service did not pause is recorded as a failed run in the same way. Each maintenance statement, and each read of a maintenance view, is given a single attempt of up to an hour, whatever `TimeoutSecondsForDatabaseTasks` is set to. One that times out is not retried, and its run is treated as failed in this way, except at Level 1, where a timeout fails only its table until the run's timeouts have taken two hours (see [Level 1](#level-1-maintenance-non-interfering)); so a rebuild that cannot complete holds the other services paused for about an hour at most. It is then not attempted again for `Level2DatabaseMaintenanceIntervalMinutes`. With the nightly window and the interval of 1380 minutes that a new installation has, that is the next night, so an index that can never be rebuilt within the hour pauses the feeds for about an hour each night until it is dealt with; with the window turned off and an interval of 60, the defaults before version 5.3.0.0, it kept them paused for about half of each two hours. Where an index may need that long, keep Level 2 to a quiet window, lengthen its interval, or rebuild that index yourself. A deadlock, a failure to open a database connection, or a connection lost part-way through a statement is still retried, up to three times, each retry another attempt of up to an hour. On SQL Server, the adapter recognises a lost connection by the English text of SqlClient's message: where the adapter runs under another display language, SqlClient may give that message in that language, and a connection lost part-way through a statement is then not retried, but still ends the run. On PostgreSQL, a statement stopped by a `lock_timeout` or `statement_timeout` that an administrator has set for the adapter's login or database is not retried: that counts as a timeout. A `statement_timeout` ends a Level 2 run; at Level 1 it fails only its table, as any timeout does there. A `lock_timeout` fails only its table for that run, at Level 1 and at Level 2, unless it is the run's second (see above). To list recent failed runs (`MaintenanceTypeId` 1 is Level 1, 2 is Level 2 and 3 is partition maintenance) — a Level 1 run in which tables failed, or a Level 2 run in which index operations failed, but nothing ended the run, is recorded as successful, even when every one failed, and is found by its warning in the log instead:

```sql
-- PostgreSQL
SELECT * FROM public."DBMaintenanceLogs2" WHERE "Success" = false ORDER BY "StartTimeUtc" DESC LIMIT 20;

-- SQL Server
SELECT TOP 20 * FROM dbo.DBMaintenanceLogs2 WHERE Success = 0 ORDER BY StartTimeUtc DESC;
```

**Both levels maintain only the adapter's own schema** — `dbo` on SQL Server and `public` on PostgreSQL. On a database shared with the Geotab DIG Adapter, that adapter's `gda` schema is left to the DIG Adapter, which maintains it itself; before version 5.2.0.0 this adapter's SQL Server views were not limited to `dbo` and maintained `gda` as well.

#### Maintenance with the Cloud Analytics Publisher

With `EnableBatchManifest` set to `true` ([Section 4.10](#410-cloudanalyticspublisher)), the maintenance runs that pause the adapter's own services also ask the [Cloud Analytics Publisher](../MyGeotabAPIAdapter.CloudAnalyticsPublisher/README.md) to pause its reads, and wait for it to do so:

- **Level 2** waits for the publisher as for the other services, up to 5 minutes (a fixed wait). If the publisher hasn't paused by then, the run is skipped (*"Skipping Level 2 database maintenance because other services or the Cloud Analytics Publisher did not pause within the timeout period ..."*) and recorded as a failed run.
- **The periodic partition run** waits at most 10 minutes for the publisher; past that it logs a warning and proceeds once the adapter's own services have paused, which it waits for at most 15 minutes (see [Partition Management](#partition-management)). **The partition run at startup** waits up to 5 minutes (a fixed wait), then proceeds anyway with a warning, because partitions must exist before the services write.
- **Level 1** pauses nothing, and doesn't ask the publisher to pause either.

A publisher that isn't running isn't waited for. Once an hour, outside the maintenance pause, the service also purges batch manifest rows that nothing has consumed for `ManifestMaxAgeDays`, records what they covered for the publisher to read again, and logs a warning naming the tables; seeing it means the publisher was stopped, or falling behind, for that long. With the switch off, none of this happens. The publisher README's [3.7 Living Beside the Adapter's Maintenance](../MyGeotabAPIAdapter.CloudAnalyticsPublisher/README.md#37-living-beside-the-adapters-maintenance) describes the publisher's side.

#### Longer-Term Data Retention Strategy

Despite the database partitioning and automated maintenance capabilities offered, if the adapter is being deployed as part of a longer-term solution, it will be necessary to plan and implement a data retention strategy. Performance will degrade over time as data volumes grow if left unchecked. Additionally, the associated data storage costs may become significant — particularly in cloud environments.

The fact that the adapter database is partitioned lends well to data retention strategies as it is much easier to separate older data by partition. For example, to keep only the last 12 months of data in the adapter database and archive older data:

The procedures below were validated end-to-end on PostgreSQL 16 and SQL Server 2019. Examples assume monthly partitions — adjust dates for weekly or daily intervals.

**Packaged utility scripts:**

Both procedures are also available as guarded, on-demand utility scripts that automate the steps below while leaving every destructive decision explicit. They are standalone — not part of database creation or upgrade — and discover the partitioned tables, boundaries, filegroups and non-aligned indexes from metadata at execution time, so they work for monthly, weekly or daily partition intervals on any database at schema version 3.13.0.0 or later (on PostgreSQL, weekly partitions need the utility from version 5.3.0.0 or later; earlier copies skipped every table of a weekly-partitioned database):

- `Scripts/SQLServer/v2/MSSQL_PartitionRetirementUtility.sql` installs three stored procedures (run as a member of db_owner; adjust the `USE` statement if your database is not named `geotabadapterdb`):
  1. `spAdapterPartitionRetirement_Preview @OlderThan` — always read-only; reports retirable periods, per-table row counts, non-aligned indexes and constraints, foreign keys that switching would drop/recreate, staging tables awaiting archive, and removable filegroups.
  2. `spAdapterPartitionRetirement_SwitchOut @OlderThan, @Execute = 0, @AcknowledgeSessionCheckUnavailable = 0` — steps 2–5 below for every affected table, handling whatever blocks each switch: foreign keys that reference a table being switched (both sides of each pair retire the same periods in the same run; the keys are recreated `WITH CHECK` afterwards), non-aligned `PRIMARY KEY`/`UNIQUE` constraints, and non-aligned nonclustered indexes. Staging tables clone each table's actual clustered structure. With the default `@Execute = 0` it only prints the exact statements. The switched-out rows always remain in the database, in `<Table>_retired_<period>` staging tables.
  3. `spAdapterPartitionRetirement_Cleanup @OlderThan, @ConfirmDataArchivedOrNotNeeded = 0, @Execute = 0, @AcknowledgeSessionCheckUnavailable = 0` — steps 6–8 below. Refuses to drop staging tables unless `@ConfirmDataArchivedOrNotNeeded = 1` (back up or export the staged data first if it must be kept), and independently refuses any staging table that still holds rows dated on or after `@OlderThan`. Verifies each period's partition is empty in every partitioned table before merging its boundary, then removes the freed files and filegroups (only filegroups carrying the adapter's naming signature — `FG_..._yyyyMM` with a `<FilegroupName>_DataFile` logical file — are ever considered).
- `Scripts/PostgreSQL/v2/PG_PartitionRetirementUtility.sql` installs a single function (run as the adapter table owner or a superuser): `SELECT * FROM public."fnAdapterPartitionRetirement"('<cutoff date>');` reports the plan; pass `true` as the second argument to perform the detaches and delete the detached rows' keys (step 3 below), and, where the Cloud Analytics Publisher is installed, `true` as the third to retire partitions it still needs (below). From version 5.3.0.0 the install script drops the earlier two-argument copy of the function, and grants `EXECUTE` on the new one to `geotabadapter_client`; grant it again to any other role you had granted it to. Only partitioned tables carrying the adapter's partition-management signature (a `<Parent>_default` DEFAULT child and `<Parent>_<period>` child naming) are touched — any other partitioned table in the database is reported and skipped. Parents are processed in foreign-key dependency order, and a partition whose detach would violate a foreign key is skipped and reported without aborting the run. Backing up and dropping the detached tables (steps 4–5) remain manual. On databases with hundreds of retirable partitions, advance the cutoff in stages (e.g. one month at a time) — all of one call's detaches share a single transaction and its lock budget.

When executing (`@Execute = 1` / `Execute => true`), the procedures refuse to run while any other session is connected to the database — stop the adapter first. On SQL Server the connected-session check requires `VIEW SERVER STATE` (not included in db_owner); without it, execution refuses unless `@AcknowledgeSessionCheckUnavailable = 1` explicitly accepts responsibility for ensuring nothing else is connected. Every phase is re-runnable after an interruption: on SQL Server, the definition of every foreign key, constraint and non-aligned index is saved as an extended property on its table (name prefixes `PartitionRetirement_Fk_`, `PartitionRetirement_Cns_`, `PartitionRetirement_Idx_`) before anything is dropped, and each property is removed only once its object is recreated, so a re-run always restores them. Only whole periods entirely older than the cutoff are ever touched.

**With the Cloud Analytics Publisher.** Where the [Cloud Analytics Publisher](../MyGeotabAPIAdapter.CloudAnalyticsPublisher/README.md)'s schema (`gcap`) is installed, this release's utilities first read the publisher's retirement holds, and an executing run **refuses to retire a partition that could hold rows the publisher hasn't published yet**, before changing anything. Rows retired before they are published would never reach the publisher's destination. The refusal names each table held, the date it is held from, the reason, and the latest cutoff that would pass. Then either:

1. **Let the publisher catch up.** With the adapter stopped (as retirement needs anyway), start the publisher, wait until its backlog is empty and the hold has moved, stop it, and run the utility again.
2. **Retire up to the reported cutoff** instead.
3. **Accept the loss explicitly:** pass `@AcknowledgeUnpublishedRows = 1` to `spAdapterPartitionRetirement_SwitchOut`, or `true` as the third argument of `fnAdapterPartitionRetirement` (`"AcknowledgeUnpublishedRows"`). The run proceeds with a warning, and the rows the publisher hasn't published from those partitions are never published.

Dry runs, and `spAdapterPartitionRetirement_Preview`, report the same holds without refusing. Without `gcap`, the utilities behave as before. An older copy of the utilities knows nothing of the publisher: install this release's copy before you start publishing. The publisher README's [Partition Retirement](../MyGeotabAPIAdapter.CloudAnalyticsPublisher/README.md#partition-retirement) explains each hold reason.

If you follow the manual procedures below with the publisher installed, the holds are yours to check, in this order:

1. **Stop the adapter and the publisher.** The holds move while either runs: a new batch can need older rows, and the publisher can start an export or a repair.
2. **Read the holds:** `SELECT * FROM gcap."RetirementHold";` on PostgreSQL, `SELECT * FROM gcap.RetirementHold;` on SQL Server.
3. **Retire a table's partitions only below the lowest `HoldFrom` the view gives for that table.**

If the adapter or the publisher runs between reading the holds and retiring, stop it again and read the holds again before you retire anything.

The manual procedures below remain the reference for what the utilities do at each step (their messages cite these step numbers) and can be followed directly where finer control is needed. A dedicated operator guide for the utility — what happens to retired data, a quick-start for each engine, an FAQ, and a troubleshooting reference covering every message the procedures can produce — is available at [docs/partition-retirement-utility.md](docs/partition-retirement-utility.md).

**PostgreSQL:**

Partition retirement on PostgreSQL requires no index changes: every partition carries its own local indexes, which travel with the partition when it is detached and are removed when it is dropped.

1. **Stop the adapter.** `DETACH PARTITION` briefly requires an `ACCESS EXCLUSIVE` lock on the parent table.
2. **Identify partitions older than the retention window** (example for `StatusData2`):

```sql
SELECT child.relname AS partition_name,
       pg_get_expr(child.relpartbound, child.oid) AS bounds
FROM pg_inherits i
JOIN pg_class parent ON parent.oid = i.inhparent
JOIN pg_class child  ON child.oid  = i.inhrelid
WHERE parent.relname = 'StatusData2'
ORDER BY child.relname;
```

3. **Detach each partition being retired** (repeat per partitioned table). The partition becomes an ordinary standalone table with its data and indexes intact:

```sql
ALTER TABLE public."StatusData2" DETACH PARTITION public."StatusData2_202301";
```

   Nine partitioned tables also have a keys table, `keys_<TableName>`, which holds the `id` and partition key of each of the table's rows: ChargeEvents2 (`StartTime`), DriverChanges2, DutyStatusLogs2, DVIRLogs2, FuelAndEnergyUsed2 and ShipmentLogs2 (`DateTime`), DVIRDefects2 and DVIRDefectRemarks2 (`DVIRLogDateTime`), and ExceptionEvents2 (`ActiveFrom`). When you detach a partition of one of them, delete its rows' keys too, in the same transaction (example for `ExceptionEvents2`):

```sql
BEGIN;
ALTER TABLE public."ExceptionEvents2" DETACH PARTITION public."ExceptionEvents2_202301";
DELETE FROM public."keys_ExceptionEvents2" AS k
USING public."ExceptionEvents2_202301" AS p
WHERE k."id" = p."id" AND k."ActiveFrom" = p."ActiveFrom";
COMMIT;
```

   Keys left behind do no harm, but the keys table then keeps growing after the partitions are gone. If you ever attach a detached table again (`ALTER TABLE ... ATTACH PARTITION`), stop the adapter and do these steps in this order (example for the January 2023 partition of `ExceptionEvents2`):

   1. **While the table is still detached**, look for records it holds that the live table also holds. The adapter wrote the live copy after the detach, so it is the newer version of the record (`RecordLastChangedUtc` shows it):

```sql
SELECT p."id", p."ActiveFrom" AS "DetachedCopy", p."RecordLastChangedUtc" AS "DetachedChanged",
       t."ActiveFrom" AS "LiveCopy", t."RecordLastChangedUtc" AS "LiveChanged"
FROM public."ExceptionEvents2_202301" AS p
JOIN public."ExceptionEvents2" AS t ON t."id" = p."id";
```

   Delete the detached copies it lists (still before the attach: once attached, the live table includes the detached rows, and this statement would delete both copies):

```sql
DELETE FROM public."ExceptionEvents2_202301" AS p
USING public."ExceptionEvents2" AS t
WHERE t."id" = p."id";
```

   2. **Move the period's rows out of the `DEFAULT` partition**, if it holds any: PostgreSQL refuses the attach while it does. Do this after step 1, never before, or step 1 no longer sees those rows as live copies. Then attach, in the same transaction:

```sql
BEGIN;
INSERT INTO public."ExceptionEvents2_202301"
SELECT * FROM public."ExceptionEvents2_default"
WHERE "ActiveFrom" >= '2023-01-01' AND "ActiveFrom" < '2023-02-01';
DELETE FROM public."ExceptionEvents2_default"
WHERE "ActiveFrom" >= '2023-01-01' AND "ActiveFrom" < '2023-02-01';
ALTER TABLE public."ExceptionEvents2" ATTACH PARTITION public."ExceptionEvents2_202301"
    FOR VALUES FROM ('2023-01-01') TO ('2023-02-01');
COMMIT;
```

   3. **Give the table's rows their keys back**, or the merge can keep both the old and the new version of a record whose partition key changes:

```sql
INSERT INTO public."keys_ExceptionEvents2" AS k ("id", "ActiveFrom")
SELECT DISTINCT ON ("id") "id", "ActiveFrom" FROM public."ExceptionEvents2_202301" ORDER BY "id", "ActiveFrom" DESC
ON CONFLICT ("id") DO UPDATE SET "ActiveFrom" = EXCLUDED."ActiveFrom";
```

> [!NOTE]
> The `DETACH PARTITION ... CONCURRENTLY` variant cannot be used with the adapter database. Every partitioned adapter table includes a `DEFAULT` partition, and PostgreSQL rejects the concurrent form when one exists (`cannot detach partitions concurrently when a default partition exists`). The plain form shown above completes in milliseconds but needs the brief exclusive lock — hence stopping the adapter first.

4. **Backup the detached tables** if the data must be kept (`pg_dump --table`, `COPY ... TO`, or copy to an archive database).
5. **Drop the detached tables** to reclaim disk space immediately: `DROP TABLE public."StatusData2_202301";`
6. **Restart the adapter** and run `ANALYZE` on the affected parent tables.

> [!NOTE]
> Rows older than the earliest partition boundary reside in each table's `<TableName>_default` partition and cannot be retired by time period using this method.

**SQL Server:**

SQL Server partition retirement uses `ALTER TABLE ... SWITCH`, which detaches a whole partition into a staging table as a metadata-only operation — effectively instant regardless of size. Three kinds of schema objects block a switch and must be handled first:

- **Non-aligned indexes.** SQL Server refuses to switch a partition while the table carries any index that is not partition-aligned (`Msg 7733: 'ALTER TABLE SWITCH' statement failed. The table '...' is partitioned while index '...' is not partitioned.`). Most partitioned adapter tables carry a `UI_<TableName>_Id` UNIQUE nonclustered index created `ON [PRIMARY]` — it enforces global uniqueness of `id` across all partitions, a guarantee an aligned (partitioned) unique index cannot provide without including the partitioning column, so it is intentionally non-aligned. Several tables carry additional non-aligned `IX_` indexes on `[PRIMARY]`: `ChargeEvents2` (2), `DriverChanges2` (4), `ExceptionEvents2` (5), `FuelAndEnergyUsed2` (2), `Trips2` (2). Every non-aligned index on a table must be dropped before that table's partitions can be switched, and recreated afterwards.
- **Non-aligned constraints.** `Trips2` is shaped differently from the other tables: its clustered index (`CI_Trips2_Start_Id`) is non-unique and lives on the partition scheme, while `PK_Trips2` is a NONCLUSTERED primary key on `[PRIMARY]` and `UK_Trips2_DeviceId_Start_EntityStatus` is a UNIQUE constraint on `[PRIMARY]`. Constraint-backed indexes cannot be dropped with `DROP INDEX` — use `ALTER TABLE ... DROP CONSTRAINT` and recreate with `ALTER TABLE ... ADD CONSTRAINT`.
- **Inbound foreign keys.** A table referenced by an enabled foreign key cannot be a switch source (`Msg 4967`), and the four `UI_` indexes that back such references cannot even be dropped while the key exists (`Msg 3723`): `FK_StatusDataLocations2_StatusData2` → `UI_StatusData2_Id`, `FK_FaultDataLocations2_FaultData2` → `UI_FaultData2_Id`, `FK_DVIRDefects2_DVIRLogs2` → `UI_DVIRLogs2_Id`, `FK_DVIRDefectRemarks2_DVIRDefects2` → `UI_DVIRDefects2_Id`. Drop the foreign key first, switch the same periods out of BOTH tables of the pair in the same window, then recreate the key `WITH CHECK` (revalidation scans the referencing table, so its duration scales with table size).

> [!WARNING]
> Take a full database backup before the first retirement run, and always perform the procedure with the adapter stopped.

**Order of operations for one maintenance window:**

1. Stop the adapter and take a backup.
2. For each period (month/week/day) being retired:
   1. Drop the foreign keys whose referenced tables hold rows in that period (see above). Then, for each partitioned table holding rows in that period: create its staging table, drop its non-aligned indexes and constraints, `SWITCH` the partition out, recreate them — steps 1–5 below. Recreate the dropped foreign keys `WITH CHECK` once both tables of each pair are switched.
   2. Backup and drop the staging tables — step 6.
   3. Verify the period's partition is empty in every partitioned table, `MERGE` the boundary, and remove the period's file and filegroup — steps 7–8.
3. Restart the adapter — step 9.

The worked example below retires the February 2025 partition of `ShipmentLogs2`. Repeat steps 2–5 for each partitioned table holding data in the period, then perform steps 6–8 once for the period.

1. **Resolve the partition number and filegroup at execution time.** Partition numbers shift after every merge/split — never reuse numbers from a previous run:

```sql
DECLARE @p int = $PARTITION.DateTimePartitionFunction_MyGeotabApiAdapter('2025-02-15');
SELECT dds.destination_id AS partition_number, fg.name AS filegroup
FROM sys.partition_schemes ps
JOIN sys.destination_data_spaces dds ON dds.partition_scheme_id = ps.data_space_id
JOIN sys.filegroups fg ON fg.data_space_id = dds.data_space_id
WHERE ps.name = 'DateTimePartitionScheme_MyGeotabApiAdapter' AND dds.destination_id = @p;
```

2. **Create a staging table on that partition's filegroup.** Clone the columns and the table's actual clustered structure — a clustered primary key for most tables; for `Trips2`, clone its non-unique clustered index (`CI_Trips2_Start_Id`) instead, NOT its nonclustered primary key. Script the table in SSMS and strip everything else; nonclustered indexes and foreign keys are not required for switching a partition out. For `ShipmentLogs2`:

```sql
CREATE TABLE [dbo].[ShipmentLogs2_retired_202502](
    [id] [uniqueidentifier] NOT NULL,
    [GeotabId] [nvarchar](50) NOT NULL,
    [ActiveFrom] [datetime2](7) NULL,
    [ActiveTo] [datetime2](7) NULL,
    [Commodity] [nvarchar](255) NULL,
    [DateTime] [datetime2](7) NOT NULL,
    [DeviceId] [bigint] NULL,
    [DocumentNumber] [nvarchar](max) NULL,
    [DriverId] [bigint] NULL,
    [ShipperName] [nvarchar](max) NULL,
    [Version] [bigint] NULL,
    [RecordLastChangedUtc] [datetime2](7) NOT NULL,
 CONSTRAINT [PK_ShipmentLogs2_retired_202502] PRIMARY KEY CLUSTERED ([DateTime] ASC, [id] ASC)
) ON [<partition filegroup from step 1>];
```

3. **Drop every non-aligned index and constraint on the table** (see the three-kinds list above — record each definition first for step 5). Plain indexes use `DROP INDEX`; constraint-backed ones (`PK_Trips2`, `UK_Trips2_DeviceId_Start_EntityStatus`) use `ALTER TABLE ... DROP CONSTRAINT`; the four foreign-key-enforcing `UI_` indexes require their inbound foreign key dropped first:

```sql
DROP INDEX [UI_ShipmentLogs2_Id] ON [dbo].[ShipmentLogs2];
```

4. **Switch the partition out** (metadata-only):

```sql
DECLARE @p int = $PARTITION.DateTimePartitionFunction_MyGeotabApiAdapter('2025-02-15');
ALTER TABLE [dbo].[ShipmentLogs2] SWITCH PARTITION @p TO [dbo].[ShipmentLogs2_retired_202502];
```

5. **Recreate the unique index**, using its exact definition from the schema creation script:

```sql
CREATE UNIQUE NONCLUSTERED INDEX [UI_ShipmentLogs2_Id] ON [dbo].[ShipmentLogs2]([id] ASC)
WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, SORT_IN_TEMPDB = OFF, IGNORE_DUP_KEY = OFF,
      DROP_EXISTING = OFF, ONLINE = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON,
      OPTIMIZE_FOR_SEQUENTIAL_KEY = OFF) ON [PRIMARY];
```

> [!NOTE]
> Recreating the dropped indexes/constraints (and `WITH CHECK` revalidation of recreated foreign keys) are the only steps whose duration scales with table size — on large tables they dominate the maintenance window. When retiring several periods in one window, drop each object once, perform all of the table's switches, and recreate each object once at the end. On Enterprise Edition, `ONLINE = ON` can be used for index recreation.

6. **Backup and drop the staging tables.** Export the data if it must be kept (`bcp` out, backup, or copy to an archive database), then `DROP TABLE` the staging table. This must happen before step 8 — the staging table occupies the filegroup being removed.

7. **Merge the emptied boundary — once the period's partition is empty in EVERY partitioned table.** The partition function is shared by all partitioned tables; merging a boundary while any table still holds rows in that partition physically moves those rows and can run for a long time. Verify first:

```sql
-- must return no rows before merging
DECLARE @p int = $PARTITION.DateTimePartitionFunction_MyGeotabApiAdapter('2025-02-15');
SELECT t.name AS table_name, p.rows
FROM sys.partitions p
JOIN sys.tables t ON t.object_id = p.object_id
JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id
JOIN sys.partition_schemes ps ON ps.data_space_id = i.data_space_id
WHERE i.index_id IN (0, 1) AND p.partition_number = @p AND p.rows > 0;

ALTER PARTITION FUNCTION DateTimePartitionFunction_MyGeotabApiAdapter() MERGE RANGE ('2025-02-01');
```

8. **Remove the period's file and filegroup** to release the disk space:

```sql
SELECT f.name AS logical_file_name
FROM sys.database_files f
JOIN sys.filegroups fg ON fg.data_space_id = f.data_space_id
WHERE fg.name = '<partition filegroup from step 1>';

ALTER DATABASE [<database name>] REMOVE FILE [<logical file name>];
ALTER DATABASE [<database name>] REMOVE FILEGROUP [<partition filegroup from step 1>];
```

> [!NOTE]
> If `REMOVE FILE` reports that the file is not empty, run `DBCC SHRINKFILE ('<logical file name>', EMPTYFILE);` and retry.

9. **Restart the adapter.** Automated partition management (`spManagePartitions` / `DBPartitionInfo2`) stores only the initial configuration and creates future partitions, so it is unaffected by removed historical boundaries.

Additional notes:

- **Rows older than the first partition boundary** live in partition 1, which resides on the `PRIMARY` filegroup. They can be retired the same way: create the staging table `ON [PRIMARY]` and switch partition 1 out (steps 7–8 do not apply — there is no dedicated file or filegroup to remove).
- **Restoring archived data by switching back in is much stricter** than switching out: the staging table must additionally carry identical nonclustered indexes (`Msg 4947`), matching foreign keys (`Msg 4968`), and a trusted `CHECK` constraint matching the partition's range. Plan to restore archived data from exported files rather than relying on switching partitions back in.

> [!WARNING]
> It is possible for the database to grow very large very quickly, resulting in potential disk space and performance issues. For example, running the adapter against a MyGeotab database with a fleet of ~20,000 devices and pulling data for all supported feeds could result in a PostgreSQL database growing to ~40 GB in size within 7 days, including ~225,000,000 StatusData, ~65,000,000 LogRecord and ~10,000,000 Trip records.

See [Section 4.2 DatabaseSettings](#42-databasesettings) for maintenance configuration.

### 3.7 Monitoring

The `OServiceTracking2` table provides real-time insight into service health.

**SQL Server:**

```sql
SELECT TOP 100
    ServiceId,
    AdapterVersion,
    AdapterMachineName,
    EntitiesLastProcessedUtc,
    LastProcessedFeedVersion,
    RecordLastChangedUtc
FROM [dbo].[OServiceTracking2] WITH (NOLOCK)
ORDER BY ServiceId;
```

**PostgreSQL:**

```sql
SELECT
    "ServiceId",
    "AdapterVersion",
    "AdapterMachineName",
    "EntitiesLastProcessedUtc",
    "LastProcessedFeedVersion",
    "RecordLastChangedUtc"
FROM "OServiceTracking2"
ORDER BY "ServiceId"
LIMIT 100;
```

**Location interpolation progress:**

**SQL Server:**

```sql
SELECT * FROM [dbo].[vwStatsForLocationInterpolationProgress] WITH (NOLOCK);
```

**PostgreSQL:**

```sql
SELECT * FROM "vwStatsForLocationInterpolationProgress";
```

**Aggregated record counts by table:**

**SQL Server:**

```sql
SELECT t.name AS TableName,
    SUM(p.rows) AS RecordCount
FROM sys.tables t
JOIN sys.partitions p ON t.object_id = p.object_id
WHERE t.type = 'U'
    AND p.index_id IN (0, 1)
GROUP BY t.name
ORDER BY t.name;
```

**PostgreSQL:**

```sql
WITH partitioned_tables AS (
    SELECT part.relname AS parent_table,
        child.relname AS partition_table
    FROM pg_partitioned_table p
    JOIN pg_class part ON p.partrelid = part.oid
    JOIN pg_inherits i ON part.oid = i.inhparent
    JOIN pg_class child ON i.inhrelid = child.oid
    WHERE part.relname NOT LIKE 'pg_%'
        AND part.relname NOT LIKE 'sql_%'
        AND child.relname NOT LIKE 'pg_%'
        AND child.relname NOT LIKE 'sql_%'
),
table_counts AS (
    SELECT relname AS table_name,
        coalesce(SUM(n_live_tup), 0) AS record_count
    FROM pg_stat_all_tables
    WHERE relname NOT LIKE 'pg_%'
        AND relname NOT LIKE 'sql_%'
    GROUP BY relname
)
SELECT
    CASE
        WHEN pt.parent_table IS NOT NULL THEN pt.parent_table
        ELSE tc.table_name
    END AS TableName,
    SUM(tc.record_count) AS RecordCount
FROM table_counts tc
LEFT JOIN partitioned_tables pt ON tc.table_name = pt.partition_table
GROUP BY TableName
ORDER BY TableName;
```

**Record counts by partition:**

**SQL Server:**

```sql
WITH PartitionInfo AS (
    SELECT (SCHEMA_NAME(A.schema_id) + '.' + A.Name) AS TableName,
        B.partition_number AS PartitionNumber,
        B.row_count AS RecordCount,
        FG.name AS FileGroupName,
        ROW_NUMBER() OVER (PARTITION BY SCHEMA_NAME(A.schema_id), A.Name,
            B.partition_number ORDER BY B.partition_number) AS RowNum
    FROM sys.dm_db_partition_stats B
    LEFT JOIN sys.objects A
        ON A.object_id = B.object_id
    LEFT JOIN sys.partitions P
        ON P.object_id = B.object_id
            AND P.partition_id = B.partition_id
    LEFT JOIN sys.allocation_units AU
        ON P.partition_id = AU.container_id
    LEFT JOIN sys.data_spaces DS
        ON AU.data_space_id = DS.data_space_id
    LEFT JOIN sys.filegroups FG
        ON DS.data_space_id = FG.data_space_id
    WHERE SCHEMA_NAME(A.schema_id) <> 'sys'
        AND (B.index_id = 0 OR B.index_id = 1)
)
SELECT TableName,
    PartitionNumber,
    RecordCount,
    FileGroupName
FROM PartitionInfo
WHERE RowNum = 1
ORDER BY TableName, PartitionNumber;
```

**PostgreSQL:**

```sql
SELECT parent_table.relname AS parent_table,
    child_table.relname AS partition,
    pg_catalog.pg_get_expr(child_table.relpartbound, child_table.oid) AS partition_bound,
    COALESCE(stats.n_live_tup, 0) AS record_count
FROM pg_inherits AS pi
JOIN pg_class AS parent_table
    ON pi.inhparent = parent_table.oid
JOIN pg_class AS child_table
    ON pi.inhrelid = child_table.oid
LEFT JOIN pg_stat_all_tables AS stats
    ON stats.relname = child_table.relname
WHERE parent_table.relkind = 'p'
    AND child_table.relkind = 'r'
ORDER BY parent_table.relname, child_table.relname;
```

> [!NOTE]
> These queries use system tables/catalogs for approximate counts with minimal performance impact. See [Section 8.3 Leveraging System Tables and Catalogs](#83-leveraging-system-tables-and-catalogs) for more information on this approach.

### 3.8 Distributed Deployment

The adapter includes machine name validation to prevent two instances from writing to the same database simultaneously. When a service starts, it records its machine name in `OServiceTracking2`. If a different machine attempts to run the same service, an error is raised.

Set `DisableMachineNameValidation` to `true` only in environments where machine names are not static (e.g., container/Kubernetes environments). See [Section 4.1 OverrideSettings](#41-overridesettings).

> [!WARNING]
> Running multiple adapter instances against the same database without proper coordination can result in data corruption — duplicate records, missed feed versions, and conflicting merge operations.

**With the Cloud Analytics Publisher, every copy of the adapter takes part.** Each copy reads `EnableBatchManifest` ([Section 4.10](#410-cloudanalyticspublisher)) from its own `appsettings.json`, only when it starts. Turn it on in every copy that writes to the database, and restart each. A copy left with it off writes rows the publisher can find only by reading the adapter's tables again, which it does for a limited look-back period; the publisher logs a warning while such a copy runs. If two copies run the same service at once, the publisher holds the tables that service writes until only one copy runs, then resumes by itself. See the publisher README's [3.2 The Adapter's Switch](../MyGeotabAPIAdapter.CloudAnalyticsPublisher/README.md#32-the-adapters-switch).

---

## 4. Configuration Guide

Sections 4.1 through 4.10 cover settings in `appsettings.json`. Section 4.11 covers the separate `nlog.config` file. Settings can be overridden using environment variables or an `appsettings.Development.json` file (see [Section 10.3 Development Configuration](#103-development-configuration)).

### Settings Whose Value Is One of a Fixed Set

Four settings take a value chosen from a short list of names rather than a number, a date or a free string: `DatabaseProviderType` ([Section 4.2](#42-databasesettings)), `FeedStartOption` ([Section 4.6](#46-generalfeedsettings)), and `StatusDataLocationServiceOperationMode` and `FaultDataLocationServiceOperationMode` ([Section 4.8](#48-dataenhancementservices)).

**The name is matched without regard to case, and surrounding whitespace is ignored** — `PostgreSQL`, `postgresql` and `POSTGRESQL` are equivalent. A value matching none of the names is refused at startup with a message naming the setting, the value you supplied, and the values that would have been accepted.

> [!NOTE]
> A number is not a substitute for a name. These settings accept only the names listed with them.

### Environment Variables for Sensitive Settings

Sensitive settings such as credentials should be provided via environment variables rather than stored in `appsettings.json`. Use double underscores (`__`) to represent JSON nesting levels.

**Windows (PowerShell):**

```powershell
$env:LoginSettings__MyGeotabServer = "my.geotab.com"
$env:LoginSettings__MyGeotabDatabase = "MyDatabase"
$env:LoginSettings__MyGeotabUser = "user@example.com"
$env:LoginSettings__MyGeotabPassword = "password"
$env:DatabaseSettings__DatabaseConnectionString = "Server=localhost;Database=geotabadapterdb;User Id=geotabadapter_client;Password=password;MultipleActiveResultSets=True;TrustServerCertificate=True"
```

**Linux (systemd service override):**

```ini
[Service]
Environment="LoginSettings__MyGeotabServer=my.geotab.com"
Environment="LoginSettings__MyGeotabDatabase=MyDatabase"
Environment="LoginSettings__MyGeotabUser=user@example.com"
Environment="LoginSettings__MyGeotabPassword=password"
Environment="DatabaseSettings__DatabaseConnectionString=Server=localhost;Database=geotabadapterdb;User Id=geotabadapter_client;Password=password;MultipleActiveResultSets=True;TrustServerCertificate=True"
```

> [!NOTE]
> Environment variables take precedence over `appsettings.json` values.

### 4.1 OverrideSettings

```json
"OverrideSettings": {
    "DisableMachineNameValidation": false
}
```

| Setting | Default | Description |
|---------|---------|-------------|
| `DisableMachineNameValidation` | `false` | When `false`, validates that only one adapter instance writes to a given database. Set to `true` only if machine names are not static (e.g., container environments). See [Section 3.8 Distributed Deployment](#38-distributed-deployment). |

> [!WARNING]
> Extreme caution must be used when setting `DisableMachineNameValidation` to `true`. Improper deployment could lead to application instability and data integrity issues.

### 4.2 DatabaseSettings

The DatabaseSettings section contains settings used to connect to the adapter database that is paired with the MyGeotab API Adapter. It also includes settings that govern [Section 3.6 Automated Database Maintenance](#36-automated-database-maintenance) functionality.

```json
"DatabaseSettings": {
    "EnableLevel1DatabaseMaintenance": true,
    "Level1DatabaseMaintenanceIntervalMinutes": 30,
    "EnableLevel2DatabaseMaintenance": true,
    "Level2DatabaseMaintenanceIntervalMinutes": 1380,
    "EnableLevel2DatabaseMaintenanceWindow": true,
    "Level2DatabaseMaintenanceWindowStartTimeUTC": "2020-06-23T06:00:00Z",
    "Level2DatabaseMaintenanceWindowMaxMinutes": 60,
    "DatabaseProviderType": "SQLServer",
    "DatabaseConnectionString": "Server=<Server>;Database=geotabadapterdb;User Id=geotabadapter_client;Password=<Password>;MultipleActiveResultSets=True;TrustServerCertificate=True"
}
```

| Setting | Default | Description |
|---------|---------|-------------|
| `EnableLevel1DatabaseMaintenance` | `true` | Enable Level 1 (non-interfering) maintenance — statistics updates (SQL Server) or `ANALYZE` and `VACUUM` (PostgreSQL). See [Section 3.6 Automated Database Maintenance](#36-automated-database-maintenance). |
| `Level1DatabaseMaintenanceIntervalMinutes` | `30` | Interval in minutes between Level 1 maintenance runs. Only used if `EnableLevel1DatabaseMaintenance` is `true`. **Min: 10. Max: 43200 (30 days).** |
| `EnableLevel2DatabaseMaintenance` | `true` | Enable Level 2 (interfering) maintenance — index rebuilds; pauses all participating services. See [Section 3.6 Automated Database Maintenance](#36-automated-database-maintenance). |
| `Level2DatabaseMaintenanceIntervalMinutes` | `1380` | Interval in minutes between Level 2 maintenance runs, counted from the start of the latest successful run or from the end of the latest failed one. Only used if `EnableLevel2DatabaseMaintenance` is `true`. The default, 23 hours, gives one run a night in the daily window. It is shorter than a day, so each night's run is due before the window opens and usually starts within minutes of its opening, once any partition or Level 1 maintenance that is due has run; an interval of exactly a day would start each run a few minutes later than the one before, since the adapter checks every few minutes, until a run fell past the window's end and that night was missed. It is longer than the window, so the window holds one run. And a run that fails is tried again the next night if it ended within about an hour after the window closed (a few minutes less, since the adapter checks every few minutes), and otherwise the night after. Before version 5.3.0.0 the default was 60, with the window turned off. **Min: 10. Max: 43200 (30 days).** |
| `EnableLevel2DatabaseMaintenanceWindow` | `true` | If `true`, Level 2 maintenance will only occur within a daily maintenance window defined by the `Level2DatabaseMaintenanceWindowStartTimeUTC` and `Level2DatabaseMaintenanceWindowMaxMinutes` settings, and no more often than `Level2DatabaseMaintenanceIntervalMinutes` allows. If `false`, Level 2 maintenance will occur at regular intervals defined by `Level2DatabaseMaintenanceIntervalMinutes`. Only used if `EnableLevel2DatabaseMaintenance` is `true`. Before version 5.3.0.0 the default was `false`. |
| `Level2DatabaseMaintenanceWindowStartTimeUTC` | `2020-06-23T06:00:00Z` | An ISO 8601 date and time string used to specify a time of day to serve as the basis upon which Level 2 database maintenance window start and end times are calculated. **Only the time portion of the string is used;** the date entered is irrelevant. A value with a time-zone offset is converted to UTC, and one without an offset is taken to be UTC. To avoid time-zone related issues, Coordinated Universal Time (UTC) should be used. Only used if `EnableLevel2DatabaseMaintenance` and `EnableLevel2DatabaseMaintenanceWindow` are both `true`. |
| `Level2DatabaseMaintenanceWindowMaxMinutes` | `60` | How long the daily Level 2 maintenance window stays open, in minutes, from `Level2DatabaseMaintenanceWindowStartTimeUTC`. A Level 2 run may start only while the window is open, and starts no new index operation once it has closed — an operation already underway is allowed to finish — so that normal operation of the other services can resume. The window may extend past midnight UTC. Only used if `EnableLevel2DatabaseMaintenance` and `EnableLevel2DatabaseMaintenanceWindow` are both `true`. **Min: 10. Max: 720 (12 hours).** |
| `DatabaseProviderType` | `"SQLServer"` | Database provider: `"SQLServer"` or `"PostgreSQL"` |
| `DatabaseConnectionString` | *(see examples below)* | The database connection string. See connection string examples below. |

**SQL Server connection string example:**

```
Server=<Server>;Database=geotabadapterdb;User Id=geotabadapter_client;Password=<Password>;MultipleActiveResultSets=True;TrustServerCertificate=True
```

**PostgreSQL connection string example:**

```
Server=<Server>;Port=<Port>;Database=geotabadapterdb;User Id=geotabadapter_client;Password=<Password>
```

### 4.3 LoginSettings

The LoginSettings section is used to configure the credentials that the adapter will use to authenticate to the MyGeotab database with which the current MyGeotab API Adapter instance is paired.

```json
"LoginSettings": {
    "MyGeotabServer": "<MyGeotabServer>",
    "MyGeotabDatabase": "<MyGeotabDatabase>",
    "MyGeotabUser": "<MyGeotabUser>",
    "MyGeotabPassword": "<MyGeotabPassword>"
}
```

| Setting | Description |
|---------|-------------|
| `MyGeotabServer` | The MyGeotab server (e.g., `my.geotab.com`) |
| `MyGeotabDatabase` | The name of the MyGeotab database to authenticate against. **Warning:** It is not possible to mix data from multiple MyGeotab databases within a single adapter database. Once data has been added to the adapter database, it is not possible to change this setting. |
| `MyGeotabUser` | The MyGeotab username to be used for authentication. A dedicated service account with the required clearances is recommended — see [Section 1.1 Prerequisites](#11-prerequisites). |
| `MyGeotabPassword` | The password associated with the MyGeotab user |

### 4.4 GeneralSettings

The GeneralSettings section includes settings that do not fall into any of the other categories.

```json
"GeneralSettings": {
    "TimeoutSecondsForDatabaseTasks": 600,
    "TimeoutSecondsForMyGeotabTasks": 3600
}
```

| Setting | Default | Description |
|---------|---------|-------------|
| `TimeoutSecondsForDatabaseTasks` | `600` | The maximum number of seconds allowed for an individual **adapter database operation** (select, insert, update, delete) to complete. Most operations run as part of a set of changes the adapter writes together, in one transaction. When one of them does not complete in time, it is not repeated on its own: the whole set is rolled back and written again, and on each such retry every operation in it is allowed 300 seconds longer, up to an hour. If the set still times out after 10 such retries — about six and a half hours at the default of `600` — the adapter logs an `Error` beginning "Database command timeout … detected within a transaction again, after 10 retries", then stops with a `Fatal` error; see [Section 5.7](#57-database-connectivity-issues). A failure to connect to the adapter database is not counted: it is retried for as long as the database stays unreachable. A commit that times out is not counted either, and is retried for as long as it takes. Commits and rollbacks are not given the longer time: on SQL Server they are limited by the connection string's `Connect Timeout`; on PostgreSQL they, and the start of each bulk copy, are allowed up to an hour, unless the connection string's `Command Timeout` is longer or `0` (a shorter one is raised to an hour). So on PostgreSQL a commit on a connection that the network dropped without closing it can wait up to an hour before it is retried; to detect such a connection sooner, set `Tcp Keepalive Time` and `Tcp Keepalive Interval` in the connection string (for example `Tcp Keepalive Time=60;Tcp Keepalive Interval=10`, which detects it within a few minutes). It does not govern the Level 1 and Level 2 maintenance statements, the reads of the maintenance views or the periodic partition maintenance run, each of which is allowed a single attempt of up to an hour (on PostgreSQL, each call the partition run makes) — see [Section 3.6](#36-automated-database-maintenance). **Min: 10. Max: 10800.** A value above 3,600 is accepted but acts as 3,600. |
| `TimeoutSecondsForMyGeotabTasks` | `3600` | The maximum number of seconds allowed for a **MyGeotab API call** to wait for a response. If a response is not received within this amount of time, the call is retried, each attempt with the same time limit, after a wait that grows with the attempts: 1 second, then 10 seconds (nine times), then 30 seconds, 1 minute and 5 minutes (ten times each), then 10 minutes, until a response arrives or the adapter stops. Each retry logs a warning "MyGeotabAPIResilienceHelper caught exception of type '…' with message '…' … Retrying in …". **Min: 30. Max: 10800.** A value outside this range is replaced by the nearest bound, with a warning. |

### 4.5 Caches

The Caches section governs the timing and frequency by which the adapter updates and refreshes caches of entities obtained from the MyGeotab database configured in [Section 4.3 LoginSettings](#43-loginsettings).

> [!NOTE]
> It is generally not necessary to adjust the cache settings. These settings are provided in case there are any special situations, but in most cases, the default values are sufficient.

Each cache can be individually enabled or disabled; however, some feed processors depend on specific caches — see [Service Interdependencies](#service-interdependencies) before disabling any cache. Each cache has the following settings (except DVIRDefect, which only has a refresh interval):

| Setting Pattern | Description |
|-----------------|-------------|
| `Enable<Type>Cache` | Indicates whether the cache for the subject entity type should be enabled. Must be set to either `true` or `false`. |
| `<Type>CacheIntervalDailyReferenceStartTimeUTC` | An ISO 8601 date and time string used to specify a time of day to serve as the basis upon which cache update and refresh times are calculated using the associated interval settings. **Only the time portion of the string is used;** the date entered is irrelevant. A value with a time-zone offset is converted to UTC, and one without an offset is taken to be UTC. To avoid time-zone related issues, Coordinated Universal Time (UTC) should be used (e.g. `2020-06-23T06:00:00Z`). |
| `<Type>CacheUpdateIntervalMinutes` | The frequency, in minutes, by which the subject cache should be "updated" — capturing new and changed objects. **Min: 1. Max: 10080 (1 week).** |
| `<Type>CacheRefreshIntervalMinutes` | The frequency, in minutes, by which the subject cache should be "refreshed" — dumped and repopulated to make identification of deleted entities possible, since deletes do not propagate from MyGeotab through the MyGeotab API data feeds. **Min: 60 (1 hour). Max: 10080 (1 week).** |

**Cache defaults:**

| Cache Type | Enable | Update Interval (min) | Refresh Interval (min) | Notes |
|------------|--------|-----------------------|------------------------|-------|
| Controller | `true` | 10 | 10080 (7 days) | |
| Device | `true` | 1 | 1440 (1 day) | |
| Diagnostic | `true` | 10 | 1440 (1 day) | Also updated out of cycle when StatusData or FaultData records refer to a diagnostic that the adapter database doesn't hold yet: within about a second, but at most once a minute. |
| DVIRDefect | *(always active when DVIRLog feed is enabled)* | — | 1440 (1 day) | *Not yet supported with Data Model 2.* Also read out of cycle, before a batch of DVIR logs is written, when a DVIR defect in the batch names a defect that isn't in it: at most once a minute. |
| FailureMode | `true` | 10 | 1440 (1 day) | |
| Group | `true` | 10 | 1440 (1 day) | *Not yet supported.* |
| Rule | `true` | 10 | 1440 (1 day) | *Not yet supported with Data Model 2.* |
| UnitOfMeasure | `true` | 30 | 10080 (7 days) | |
| User | `true` | 1 | 1440 (1 day) | |
| Zone | `true` | 10 | 1440 (1 day) | |
| ZoneType | `true` | 30 | 10080 (7 days) | |

> [!IMPORTANT]
> Cache refreshes and updates may occur slightly after the configured times due to the amount of time required to process cache and feed data during each iteration.

**Cache configuration example:**

As an example, to refresh the User cache at 2:00am EDT every day and update it every six hours (i.e., at 8:00am, 2:00pm and 8:00pm), the settings in the User cache section would be configured as follows:

```json
"User": {
    "EnableUserCache": true,
    "UserCacheIntervalDailyReferenceStartTimeUTC": "2020-06-23T06:00:00Z",
    "UserCacheUpdateIntervalMinutes": 360,
    "UserCacheRefreshIntervalMinutes": 1440
}
```

### 4.6 GeneralFeedSettings

The GeneralFeedSettings section contains settings that apply to all data feeds. See [Section 3.1 Data Feed Concepts](#31-data-feed-concepts) for an overview of how feeds work.

```json
"GeneralFeedSettings": {
    "FeedStartOption": "CurrentTime",
    "FeedStartSpecificTimeUTC": "2020-06-23T06:00:00Z",
    "DevicesToTrack": "*",
    "DiagnosticsToTrack": "*",
    "ExcludeDiagnosticsToTrack": false,
    "EnableMinimunIntervalSamplingForLogRecords": false,
    "EnableMinimunIntervalSamplingForStatusData": false,
    "MinimumIntervalSamplingDiagnostics": "*",
    "MinimumIntervalSamplingIntervalSeconds": 300
}
```

| Setting | Default | Description |
|---------|---------|-------------|
| `FeedStartOption` | `"CurrentTime"` | Alternate ways that polling via data feeds may be initiated. Must be set to one of the following values: `"CurrentTime"` — data feeds will be started from the current point in time; `"SpecificTime"` — data feeds will be started at the specific point in time specified by `FeedStartSpecificTimeUTC`; `"FeedVersion"` — each data feed will be started at the specific version captured in the `OServiceTracking2` table. If the data feed for a specific object type has not yet been run, it will start at version zero, effectively allowing the feed to pull all of the respective data from the database. **Warning:** If any data has already been captured for a given feed (as determined by the existence of a corresponding entry in the `OServiceTracking2` table), the `FeedStartOption` will automatically switch to `FeedVersion` — overriding any other value. This mechanism is in place to avoid issues related to data duplication or gaps. |
| `FeedStartSpecificTimeUTC` | `"2020-06-23T06:00:00Z"` | Only used if `FeedStartOption` is `"SpecificTime"`. The UTC time (formatted as `yyyy-MM-ddTHH:mm:ssZ`) at which to start all data feeds. |
| `DevicesToTrack` | `"*"` | A comma-separated list of device IDs that correspond to devices to be tracked. The default value of `*` indicates that data will be captured for all devices. Alternatively, if a comma-separated list of device IDs is provided (e.g., `b1,b2`), any feed data with relations to devices will be filtered such that only the data associated with the specified devices will be persisted to the adapter database. **Warning:** In order to capture data related to all devices, the value of this setting must be `*`. |
| `DiagnosticsToTrack` | `"*"` | A comma-separated list of diagnostic IDs that correspond to diagnostics (StatusData or FaultData) to be tracked. The default value of `*` indicates that data will be captured for all diagnostics. Alternatively, if a comma-separated list of diagnostic IDs is provided (e.g., `DiagnosticOdometerId,DiagnosticFuelLevelId`), any feed data with relations to diagnostics will be filtered such that only the data associated with the specified diagnostics will be persisted to the adapter database. **Warning:** In order to capture data related to all diagnostics, the value of this setting must be `*`. |
| `ExcludeDiagnosticsToTrack` | `false` | Indicates whether the `DiagnosticsToTrack` should be excluded, effectively inverting functionality. If `false`, only the data associated with the specified diagnostics will be persisted to the adapter database. If `true`, all data EXCEPT for the data associated with the specified diagnostics will be persisted to the adapter database. |
| `EnableMinimunIntervalSamplingForLogRecords` | `false` | Indicates whether minimum interval sampling should be applied to the LogRecord feed. Only used if `EnableLogRecordFeed` is `true`. If set to `true`, a minimum interval defined by `MinimumIntervalSamplingIntervalSeconds` will be applied between LogRecords that are written to the `LogRecords2` table. See [Section 3.3 Minimum Interval Sampling](#33-minimum-interval-sampling). |
| `EnableMinimunIntervalSamplingForStatusData` | `false` | Indicates whether minimum interval sampling should be applied to the StatusData feed. Only used if `EnableStatusDataFeed` is `true`. If set to `true`, a minimum interval defined by `MinimumIntervalSamplingIntervalSeconds` will be applied between StatusData entities with a Diagnostic Id included in the `MinimumIntervalSamplingDiagnostics` list that are written to the `StatusData2` table. All StatusData entities with a Diagnostic Id included in the `DiagnosticsToTrack` list but not in the `MinimumIntervalSamplingDiagnostics` list will be persisted to the `StatusData2` table. See [Section 3.3 Minimum Interval Sampling](#33-minimum-interval-sampling). |
| `MinimumIntervalSamplingDiagnostics` | `"*"` | A comma-separated list of diagnostic IDs for which minimum interval sampling will be applied to the StatusData feed. Only used if `EnableStatusDataFeed` is `true`. A minimum interval defined by `MinimumIntervalSamplingIntervalSeconds` will be applied between StatusData entities with a Diagnostic Id included in this list that are written to the `StatusData2` table. This list must be equal to the list provided in the `DiagnosticsToTrack` setting or a subset thereof. `ExcludeDiagnosticsToTrack` must be set to `false`. The wildcard `*` cannot be used for the `DiagnosticsToTrack` setting nor this setting. See [Section 3.3 Minimum Interval Sampling](#33-minimum-interval-sampling). |
| `MinimumIntervalSamplingIntervalSeconds` | `300` | The minimum duration, in seconds, that should be applied between the DateTime values of entities that are written to their respective table(s) in the adapter database for any entity type that has minimum interval sampling enabled. **Min: 1. Max: 3600 (1 hour).** See [Section 3.3 Minimum Interval Sampling](#33-minimum-interval-sampling). |

### 4.7 Feeds

The Feeds section governs the use of [data feeds](https://developers.geotab.com/myGeotab/guides/dataFeed) for the various MyGeotab [entity](https://developers.geotab.com/myGeotab/apiReference/objects/Entity) types that the adapter supports. In order to provide ultimate flexibility, each supported entity type has its own feed configuration section consisting of the following settings which include the subject entity type name:

| Setting | Description |
|---------|-------------|
| `Enable<EntityType>Feed` | Indicates whether the data feed for the subject entity type should be enabled. Must be set to either `true` or `false`. |
| `<EntityType>FeedIntervalSeconds` | The minimum number of seconds to wait between `GetFeed()` calls for the subject entity type. **Min: 2. Max: 604800 (1 week).** |

Each feed can be individually enabled or disabled; however, some feeds depend on specific caches or other feeds — see [Service Interdependencies](#service-interdependencies) before disabling any feed.

**Feed defaults:**

| Feed | Enable | Interval (sec) | Additional Settings |
|------|--------|-----------------|---------------------|
| AuditLog | `false` | 10 | — |
| BinaryData | `false` | 10 | — |
| ChargeEvent | `false` | 10 | — |
| DeviceStatusInfo | `false` | 10 | — |
| DriverChange | `false` | 10 | — |
| DutyStatusAvailability | `false` | 300 | `DutyStatusAvailabilityFeedLastAccessDateCutoffDays`: `30` |
| DutyStatusLog | `false` | 10 | — |
| DVIRLog | `false` | 10 | — |
| ExceptionEvent | `false` | 10 | `TrackZoneStops`: `true` |
| FaultData | `false` | 10 | `PopulateEffectOnComponentAndRecommendation`: `true` |
| FuelAndEnergyUsed | `false` | 10 | — |
| LogRecord | `false` | 10 | — |
| ShipmentLog | `false` | 10 | — |
| StatusData | `false` | 10 | — |
| Trip | `false` | 10 | — |

> [!NOTE]
> All feeds are disabled by default. Enable the feeds you need by setting `Enable<EntityType>Feed` to `true` in the `Feeds` section.

Certain feeds have additional settings beyond the ones listed above. Those additional settings are described in the following table:

| Setting | Default | Description |
|---------|---------|-------------|
| `DutyStatusAvailabilityFeedLastAccessDateCutoffDays` | `30` | Used by the DutyStatusAvailability feed. Used to reduce the number of unnecessary `Get` calls when retrieving DutyStatusAvailability information for all Drivers. Data is not queried for Drivers who have not accessed the Geotab system for more than this many days in the past. This value should be set to approximately twice the longest possible cycle for a HOS ruleset. **Min: 14. Max: 60.** |
| `TrackZoneStops` | `true` | Used by the rule cache and the ExceptionEvent feed. Indicates whether ZoneStop rules, and exceptions with an ExceptionRuleBaseType of ZoneStop, are to be persisted to the adapter database. If `false`, ZoneStop rules are not written to `Rules2` (even if `EnableExceptionEventFeed` is set to `false`), and their exceptions are not written to `ExceptionEvents2`. An exception carries only its rule's id, so its rule is identified from the rule cache or, for a rule that the cache doesn't know yet, by looking the rule up once via the MyGeotab API. An exception whose rule can't be retrieved from MyGeotab (which may be the case for a deleted rule) is persisted as before. If a rule's look-up fails, the exceptions of that rule, and of any other rules not yet looked up in the same batch, are persisted as before too; that rule is looked up again when its exceptions next appear after 10 minutes, and the others when theirs next appear. Zone-stop exceptions persisted in these cases have a null `RuleId`, unless their rule was written to `Rules2` while the setting was `true`; their rule's GeotabId is in `RuleGeotabId`. As with any MyGeotab API call the adapter makes, a look-up that meets an error that the adapter retries (a timeout, for example) is retried until it succeeds, and the ExceptionEvent feed waits for it. ZoneStop rules and exceptions persisted before the setting was changed to `false` are not removed, and the adapter no longer updates them, except that, with `EnableRuleCache` set to `true`, the rules are marked as deleted (`EntityStatus` 0) when the rule cache is next refreshed, as it is at every start of the adapter. |
| `PopulateEffectOnComponentAndRecommendation` | `true` | Used by the FaultData feed. Only used if `EnableFaultDataFeed` is set to `true`. Indicates whether the `EffectOnComponent` and `Recommendation` columns in the `FaultData2` table will be populated. Setting this to `false` will result in these columns being set to null, potentially saving disk space. **Warning:** There is no way to update these columns for records that have already been downloaded. |

### 4.8 DataEnhancementServices

Two data enhancement services interpolate location data for FaultData and StatusData records. Both share the same configuration structure.

```json
"DataEnhancementServices": {
    "FaultData": {
        "EnableFaultDataLocationService": false,
        "FaultDataLocationServiceOperationMode": "Continuous",
        ...
    },
    "StatusData": {
        "EnableStatusDataLocationService": false,
        "StatusDataLocationServiceOperationMode": "Continuous",
        ...
    }
}
```

| Setting Pattern | Default | Description |
|-----------------|---------|-------------|
| `Enable<Type>LocationService` | `false` | Enable the location interpolation service |
| `<Type>LocationServiceOperationMode` | `"Continuous"` | If set to `"Continuous"`, the service will keep running indefinitely. If set to `"Scheduled"`, the service will run indefinitely but pause operation outside of a daily time window defined by `<Type>LocationServiceDailyStartTimeUTC` and `<Type>LocationServiceDailyRunTimeSeconds`. Must be set to either `"Continuous"` or `"Scheduled"`. |
| `<Type>LocationServiceDailyStartTimeUTC` | `"2020-06-23T06:00:00Z"` | Only used if `<Type>LocationServiceOperationMode` is set to `"Scheduled"`. An ISO 8601 date and time string used to specify a time of day to serve as the start time for the daily operation window. **Only the time portion of the string is used;** the date entered is irrelevant. A value with a time-zone offset is converted to UTC, and one without an offset is taken to be UTC. To avoid time-zone related issues, Coordinated Universal Time (UTC) should be used. |
| `<Type>LocationServiceDailyRunTimeSeconds` | `21600` | Only used if `<Type>LocationServiceOperationMode` is set to `"Scheduled"`. The duration, in seconds, that the service will run for each day, starting from the time defined in `<Type>LocationServiceDailyStartTimeUTC`. **Min: 300 (5 min). Max: 82800 (23 hours).** |
| `<Type>LocationServiceExecutionIntervalSeconds` | `10` | While the service is running, either continuously or within a daily operation window, if no records are processed in a given iteration, the service will pause for this duration in seconds before the next iteration. If one or more records are processed, the next batch starts immediately. This throttling mechanism is designed to maximize throughput while preventing excessive CPU usage and database I/O. **Min: 2. Max: 604800 (1 week).** |
| `<Type>LocationServicePopulateSpeed` | `true` | Calculate and store speed at the interpolated location |
| `<Type>LocationServicePopulateBearing` | `true` | Calculate and store bearing (degrees from north) |
| `<Type>LocationServicePopulateDirection` | `true` | Calculate and store compass direction (e.g., "N", "NNE", "NE") |
| `<Type>LocationServiceNumberOfCompassDirections` | `16` | Only used if `<Type>LocationServicePopulateDirection` is set to `true`. The number of cardinal directions on the compass rose to use when determining direction based on the Bearing value. Must be one of `4`, `8`, or `16`. |
| `<Type>LocationServiceMaxDaysPerBatch` | `2` | Used by the `sp<Type>2WithLagLeadLongLatBatch` stored procedure (SQL Server) or function (PostgreSQL). The maximum number of days over which unprocessed records in a batch can span. **Min: 1. Max: 10.** |
| `<Type>LocationServiceMaxBatchSize` | `100000` | Used by the `sp<Type>2WithLagLeadLongLatBatch` stored procedure (SQL Server) or function (PostgreSQL). The maximum number of unprocessed records to retrieve for interpolation per batch. **Min: 10000. Max: 500000.** |
| `<Type>LocationServiceBufferMinutes` | `1440` | Used by the `sp<Type>2WithLagLeadLongLatBatch` stored procedure (SQL Server) or function (PostgreSQL). When getting the DateTime range of a batch of unprocessed records, this buffer in minutes is applied to either end of the DateTime range when selecting LogRecords to use for interpolation such that lag LogRecords can be obtained for records that are early in the batch and lead LogRecords can be obtained for records that are late in the batch. **Min: 10. Max: 1440.** |

> [!IMPORTANT]
> The LogRecord feed must be enabled for location interpolation to work, as the service uses LogRecord GPS data as the reference for interpolation.

### 4.9 Manipulators

The Manipulators section governs services responsible for issuing data manipulation commands to the Geotab platform. Manipulators may be used in conjunction with feeds to facilitate bidirectional integration between the Geotab platform and external systems. See [Section 3.5 DVIRLog Manipulator](#35-dvirlog-manipulator) for more information.

```json
"Manipulators": {
    "DVIRLog": {
        "EnableDVIRLogManipulator": false,
        "DVIRLogManipulatorIntervalSeconds": 2
    }
}
```

| Setting | Default | Description |
|---------|---------|-------------|
| `EnableDVIRLogManipulator` | `false` | Indicates whether the `DVIRLogManipulator2` service should be enabled. Must be set to either `true` or `false`. |
| `DVIRLogManipulatorIntervalSeconds` | `2` | The minimum number of seconds to wait between starts of iterations of the `DVIRLogManipulator2` processing logic. **Min: 2. Max: 604800 (1 week).** |

> [!IMPORTANT]
> The DVIRLog feed must also be enabled for the DVIRLogManipulator to function.

### 4.10 CloudAnalyticsPublisher

The CloudAnalyticsPublisher section governs the adapter's part in the [Cloud Analytics Publisher](../MyGeotabAPIAdapter.CloudAnalyticsPublisher/README.md), a companion application that publishes the adapter database's tables as Parquet files to cloud storage. Leave it as it is unless you run the publisher. The section sits inside `AppSettings`, after `Manipulators`, as in the `appsettings.json` that ships; placed anywhere else, it isn't read, and both settings keep their defaults.

```json
"CloudAnalyticsPublisher": {
    "EnableBatchManifest": false,
    "ManifestMaxAgeDays": 30
}
```

| Setting | Default | Description |
|---------|---------|-------------|
| `EnableBatchManifest` | `false` | Indicates whether the adapter takes part in publishing. With `true`, each service that writes one of the tables the publisher reads through the batch manifest (every published table but the five small ones it publishes as whole-table snapshots: `DeviceStatusInfo2`, `DutyStatusAvailabilities2`, `DiagnosticIds2`, `DefectSeverities2` and `RepairStatuses2`) also writes a small batch manifest row to the publisher's `gcap` schema, in the same transaction as each batch it commits. The two location services, which update their rows without a transaction, instead record their intent on a connection of their own, committed before each update starts. The adapter also records each such service's status in `gcap`, asks the publisher to pause before the maintenance runs that pause the adapter's own services (see [Section 3.6](#36-automated-database-maintenance)), and purges manifest rows that nothing has consumed (see `ManifestMaxAgeDays`). At start it checks `gcap`'s version, objects and rights, and refuses to start if a check fails. With `false`, the adapter does nothing in `gcap` and needs no `gcap` at all. Read only when the adapter starts (for an adapter split across machines, see [Section 3.8](#38-distributed-deployment)). Must be set to either `true` or `false`; if the key is absent, as in a file carried over from version 5.2.0.0, `false` is used. |
| `ManifestMaxAgeDays` | `30` | The age, in days, after which the adapter purges a batch manifest row that nothing has consumed, recording what it covered so that the publisher can read those rows again from the adapter's tables. The purge runs at most once an hour, outside the maintenance pause, and logs a warning naming the tables. Used only with `EnableBatchManifest` set to `true`. **Min: 1. Max: 365.** A value outside that range is ignored and the default is used. |

> [!IMPORTANT]
> **Turn `EnableBatchManifest` on only after the publisher's `gcap` schema is installed, and turn it off, with a restart, before `gcap` is uninstalled.** With it on, a missing or damaged `gcap` stops the adapter: it refuses to start (run as a service set to restart on failure, it then keeps restarting until `gcap` is fixed), and a batch that can't write its manifest row fails. The publisher README's [3.1 Orders of Operations](../MyGeotabAPIAdapter.CloudAnalyticsPublisher/README.md#31-orders-of-operations) gives the install, upgrade, uninstall and clear orders, and its [3.2 The Adapter's Switch](../MyGeotabAPIAdapter.CloudAnalyticsPublisher/README.md#32-the-adapters-switch) describes the switch in full.

### 4.11 nlog.config

The MyGeotab API Adapter uses the [NLog](https://nlog-project.org/) LoggerProvider for Microsoft.Extensions.Logging to capture information and write it to log files for debugging purposes. NLog configuration settings are found in the `nlog.config` file, which is located in the same directory as the executable (`MyGeotabAPIAdapter.exe`). The adapter writes its log, `LOG-MyGeotab_API_Adapter.log`, and NLog's own error log, `LOG-MyGeotab_API_Adapter-internal.log`, to that same directory however it runs, whether manually or as a service. The internal log appears only if NLog itself hits an error, such as a mistake in `nlog.config`.

Below is the content of the `nlog.config` file included with the adapter:

```xml
<?xml version="1.0" encoding="utf-8" ?>
<nlog xmlns="http://www.nlog-project.org/schemas/NLog.xsd" xsi:schemaLocation="NLog NLog.xsd"
      xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
      autoReload="true"
      internalLogFile="${basedir}/LOG-MyGeotab_API_Adapter-internal.log"
      internalLogLevel="Error" >

  <!-- the targets to write to -->
  <targets>
    <!-- write logs to file -->
    <target xsi:type="File" name="target1" fileName="LOG-MyGeotab_API_Adapter.log"
            maxArchiveFiles="100" archiveAboveSize="5120000" archiveEvery="Day">
      <layout xsi:type="CsvLayout" delimiter="Pipe" withHeader="true">
        <column name="Time" layout="${longdate}" />
        <column name="Level" layout="${level:upperCase=true}"/>
        <column name="Message" layout="${message}" />
        <column name="Exception" layout="${exception}"/>
        <column name="Logger" layout="${logger}" />
        <column name="All Event Properties" layout="${all-event-properties}" />
      </layout>
    </target>
    <target xsi:type="Console" name="target2"
            layout="${date}|${level:uppercase=true}|${message} ${exception}|${logger}|${all-event-properties}" />
  </targets>

  <!-- rules to map from logger name to target -->
  <rules>
    <logger name="*" minlevel="Info" writeTo="target1,target2" />
  </rules>
</nlog>
```

> [!IMPORTANT]
> Only the settings listed in the following table should be modified. Changing anything else could lead to unpredictable consequences.

| Setting | Default | Description |
|---------|---------|-------------|
| `autoReload` | `true` | Whether the `nlog.config` file should be watched for changes and reloaded automatically when changed |
| `maxArchiveFiles` | `100` | Maximum number of archive files to keep. If less than or equal to 0, old files are not deleted. |
| `archiveAboveSize` | `5120000` | Size in bytes above which log files will be automatically archived (default: 5 MB) |
| `archiveEvery` | `Day` | Automatically archive log files at this interval. Values: `Day`, `Hour`, `Minute`, `Month`, `None`, `Year`, `Sunday`, `Monday`, `Tuesday`, `Wednesday`, `Thursday`, `Friday`, `Saturday` |
| `minlevel` | `Info` | The minimum [log level](https://github.com/NLog/NLog/wiki/Configuration-file#log-levels) to capture. Values: `Trace` (most verbose — protocol payloads, typically development only), `Debug` (debugging info, typically not in production), `Info` (informational, recommended for production), `Warn` (non-critical issues, temporary failures), `Error` (exceptions), `Fatal` (very serious errors) |

---

## 5. Troubleshooting Guide

### 5.1 Data Not Appearing in Database

| Symptom | Possible Cause | Resolution |
|---------|---------------|------------|
| No data at all | Feed(s) not enabled | Set `Enable<FeedType>Feed` to `true` in [Section 4.7 Feeds](#47-feeds) |
| No data at all | MyGeotab credentials invalid | Verify `LoginSettings` in [Section 4.3 LoginSettings](#43-loginsettings); check logs for authentication errors |
| No data at all | Database connection failed | Verify `DatabaseConnectionString` in [Section 4.2 DatabaseSettings](#42-databasesettings); check logs for connection errors |
| No data at all, and the log repeats an `Error` from `Orchestrator2` ("process caught an exception"; for a failed login, with the message `An exception occurred while attempting to authenticate the MyGeotab API.`) followed by a `Warn`, "Initialization failed. Will retry in 10 seconds." | The MyGeotab login at startup (or the MyGeotab version check that follows it) is failing with an error that is not retried within the call itself — for example `DbUnavailableException`, reported during a MyGeotab maintenance window or for a `MyGeotabDatabase` that doesn't exist on the `MyGeotabServer`. The adapter keeps running and tries again every 10 seconds; the other services stay paused until the login succeeds | Read the inner exception in the logged error. Correct `MyGeotabServer` or `MyGeotabDatabase` in [Section 4.3 LoginSettings](#43-loginsettings) if they are wrong; during a MyGeotab maintenance window, no action is needed: the adapter carries on by itself once the login succeeds |
| Data stops after running | MyGeotab connectivity lost | Check logs for `MyGeotabNotAvailable` state reason; verify network connectivity to MyGeotab server |
| Only some data types present | Specific feeds not enabled | Enable the desired feeds individually |
| Older data missing | `FeedStartOption` set to `CurrentTime` | Use `SpecificTime` with a past date or `FeedVersion` to resume from a stored position |
| Device-specific data missing | Device not in `DevicesToTrack` | Set `DevicesToTrack` to `"*"` or add the specific Device ID |
| Exceptions of zone-stop rules missing from `ExceptionEvents2`, and ZoneStop rules missing from `Rules2` | `TrackZoneStops` set to `false` | Set `TrackZoneStops` to `true` in [Section 4.7 Feeds](#47-feeds). Exceptions left out while it was `false` are not captured afterwards |
| Some exceptions of zone-stop rules persisted, with a null `RuleId`, although `TrackZoneStops` is `false` | Their rule couldn't be identified: it can't be retrieved from MyGeotab (for example, a deleted rule); or its look-up failed (logged as a warning: "GeotabZoneStopFilterer could not look up Rule '…' via the MyGeotab API to find out whether it is a ZoneStop Rule …"); or it wasn't looked up, because the look-up of another rule in the same batch failed first (that warning names only the rule whose look-up failed, and gives the number of rules not looked up) | For a failed look-up, check the logs for its cause (often MyGeotab connectivity); that rule is looked up again when its exceptions next appear after 10 minutes, and the rules not looked up when theirs next appear. Their `RuleGeotabId` names their rule. Their `RuleId` stays null while the setting is `false`, because the rule isn't written to `Rules2` |
| An exception in `ExceptionEvents2` has a null `RuleId` | Its rule wasn't in `Rules2` when the exception was written: a rule created in MyGeotab after the rule cache's last update (every `RuleCacheUpdateIntervalMinutes`), or a ZoneStop rule while `TrackZoneStops` is `false` (see above). Rows written before version 5.3.0.0 can also have a null `RuleId` | None for a new rule: once the rule cache has written the rule to `Rules2`, the adapter fills in the `RuleId` (and sets the row's `RecordLastChangedUtc`) with the next batch of exceptions it writes. Each batch fills in at most 10,000 such rows, from at most seven days, newest first, so a large backlog takes several batches, and is filled in only while exceptions keep arriving. Meanwhile `RuleGeotabId` names the rule, and `ExceptionEvents2PendingRules` lists the rules and days still awaited. Rows written before version 5.3.0.0 have no `RuleGeotabId`, so they are not filled in |
| On SQL Server, a statement that inserts, updates or deletes `ExceptionEvents2` rows fails with Msg 1934: "... failed because the following SET options have incorrect settings: 'QUOTED_IDENTIFIER'" | Since version 5.3.0.0 the table has a filtered index, `IX_ExceptionEvents2_RuleGeotabId_Filtered`, and SQL Server requires `QUOTED_IDENTIFIER` ON for changes to a table with one, as for the location tables | Run the statement with `QUOTED_IDENTIFIER` ON: `SET QUOTED_IDENTIFIER ON;`, or `sqlcmd -I`. SSMS and the adapter's own connections have it on by default |
| On startup, ExceptionEvent processing pauses, logging "GeotabZoneStopFilterer is waiting up to 00:10:00, not counting any time paused for database maintenance, for the Rule cache to be populated …" | Normal with `TrackZoneStops` set to `false` and `EnableRuleCache` set to `true` (with the rule cache off, there is no wait): the ExceptionEvent feed waits, once, for the rule cache's first update, so that it doesn't have to look up each rule. If Level 2 database maintenance starts meanwhile, `ExceptionEventProcessor2` counts as paused while it runs (logging "PAUSING SERVICE: ExceptionEventProcessor2 for database maintenance while it waits for the Rule cache to be populated."), and that time doesn't count towards the 10 minutes, since maintenance pauses `RuleProcessor2` too | None. If it is followed by the warning "… the Rule cache was not populated within 00:10:00, not counting any time paused for database maintenance …", check the RuleProcessor2 log entries; rules are then looked up via the MyGeotab API instead |
| New exceptions stop appearing in `ExceptionEvents2` while other feeds carry on, with `TrackZoneStops` set to `false`, and the log repeats warnings "MyGeotabAPIResilienceHelper caught exception of type '…' with message '…' … Retrying in …". If database maintenance starts meanwhile, the log shows "PAUSING SERVICE: ExceptionEventProcessor2 for database maintenance while it waits for MyGeotab.", and maintenance goes ahead | A MyGeotab API call keeps meeting an error that the adapter retries. It can be the look-up of a rule, which the ExceptionEvent feed waits for | Check the exception details logged before each warning. To rule the look-ups out, set `TrackZoneStops` to `true`, which stops them (exceptions of zone-stop rules are then persisted) |
| The adapter stops: the last entries in the log are a `Fatal` "… process caught an exception: TYPE: [ArgumentException]" (or `ArgumentNullException` or `ArgumentOutOfRangeException`, or "TYPE: [WebServerInvokerJsonException]" with a `MESSAGE` naming a server error whose type ends in ArgumentException) whose stack trace names a `MyGeotabAPIHelper` call such as `GetFeedAsync`, and after a restart it stops the same way | The MyGeotab server rejected one of the adapter's requests as invalid. That is not an outage: the same request would be rejected again, so it is neither retried nor treated as a loss of connectivity, and the service that made it stops the adapter | The entry's `MESSAGE` says what MyGeotab rejected. Check the settings that service puts in its requests, such as the feed start settings `FeedStartOption` and `FeedStartSpecificTimeUTC` (see [Section 4.6 GeneralFeedSettings](#46-generalfeedsettings)), and the MyGeotab user's access to what the request names. If nothing configured explains it, send the whole `Fatal` entry to Geotab support |
| The log has information lines "N StatusData (or FaultData) record(s) refer to diagnostics not yet in the adapter database; they will be retried for up to 60 minutes of processing time." and, usually within about a minute, "N StatusData (or FaultData) record(s) whose diagnostics have arrived are written with this batch." | Normal. The records refer to a diagnostic that was added in MyGeotab after the adapter's last Diagnostic cache update. The adapter holds them in memory, fetches the new diagnostic out of cycle, and writes each of them, once, with the first batch after the diagnostic reaches the adapter database: such a record's `RecordCreationTimeUtc` is that later batch's, and the saved feed version can pass it while it waits. With debug logging, the line "N StatusData (or FaultData) record(s) waiting for their diagnostics were dropped by the rollback to feed version '…': they will be fetched again." after a lost connection or a failed commit is normal too: those records come from batches that the adapter fetches again | None |
| Some StatusData or FaultData records missing from `StatusData2` or `FaultData2`, and the log has one of these warnings: "Could not process StatusData (or FaultData) with GeotabId '…' because a DbDiagnosticId2 … could not be found within 60 minutes of processing time. Record skipped."; "Could not process … could not be found; its diagnostic was given up on, and its records are skipped until it arrives or until 60 minutes of processing time pass without its records. Record skipped."; "N StatusData (or FaultData) record(s) whose Diagnostic.Id '…' could not be found were skipped, and its further records are skipped until it arrives: more than 50000 records were waiting for their diagnostics."; "N StatusData (or FaultData) record(s) waiting for their diagnostics are dropped by this stop and will not be fetched again."; "MyGeotabAPIAdapter.StatusDataProcessor2 (or FaultDataProcessor2) (v…) stopped before its loop had ended: any StatusData (or FaultData) records waiting for their diagnostics are dropped by this stop; their number was not read."; or "N StatusData (or FaultData) record(s) waiting for their diagnostics will be lost: the process is stopping." Versions before 5.3.0.0 log instead "Could not process StatusData (or FaultData) with GeotabId '…' because a DbDiagnosticId2 … could not be found (after forced cache refresh). Record will be permanently skipped for this batch." | The record refers to a diagnostic that was not in the adapter database. The adapter holds such records in memory (see the row above), each for up to 60 minutes of processing time and at most 50,000 per feed, and skips a record, which is not fetched again, when: its diagnostic doesn't arrive within that time (the time between two batches counts at most 2 minutes, so a slow feed, a database maintenance pause or an outage makes records wait longer, not shorter); its diagnostic was given up on and its records keep coming (the diagnostic stays given up on until it arrives, or until 60 minutes of processing time pass without its records); more than 50,000 records wait at once, when the diagnostic with the most records is given up on, as happens to a new diagnostic with more than 50,000 records before the adapter fetches it; the adapter stops (records held from batches whose feed version was already saved are dropped, and the others are fetched again after a restart; if the service was still busy when its time to stop ran out, the warning says so without a count); or a fatal error in the StatusData or FaultData service stops it. A crash, a forced stop of the process, or a fatal error raised by another service drops the held records without a log line. Versions before 5.3.0.0 skipped every such record at once | None for a new diagnostic: the adapter fetches it out of cycle within about a minute, after which its records are written. If the warnings keep repeating for the same diagnostic Id, look in the log for errors from DiagnosticProcessor2 after the line "Forcing out-of-cycle Diagnostic cache update.", and check that `EnableDiagnosticCache` is `true` in [Section 4.5 Caches](#45-caches). A diagnostic whose rows were removed from `Diagnostics2` or `DiagnosticIds2` outside the adapter is restored by the next Diagnostic cache refresh (`DiagnosticCacheRefreshIntervalMinutes`, every 1440 minutes as shipped); records skipped until then are not fetched again |
| The log has information lines "N defect(s) named by DVIR defects in this batch are not in the defect lists last read from MyGeotab. Reading the defect lists again." | A DVIR log in the batch has a DVIR defect on a defect that wasn't in the adapter's copy of MyGeotab's defect lists: one added to a defect list since the adapter last read them, or one in no defect list. The adapter reads the defect lists again before it writes the batch, at most once a minute | None |
| A DVIR defect in `DVIRDefects2` has a null `DefectListId`, `PartId` and `DefectSeverityId`, and the log has the warning "The Defect '…' of the DVIRDefect '…' of DVIRLog '…' is in no defect list that MyGeotab returns, even after the defect lists were read again (it may have been deleted or removed from its list). The DVIRDefect is written without its defect list, part and severity." | The DVIR defect's defect is in no defect list that MyGeotab returns, even when the adapter read the defect lists again just after it fetched the DVIR log: the defect was deleted or removed from its list, for example. The DVIR defect hadn't been stored with a defect list before, so there was no defect list or part to keep. Versions before 5.3.0.0 dropped such a DVIR defect, with its remarks, logged at `Debug` only | None if the defect was removed on purpose. If the same defect should be in a defect list, put it back in one in MyGeotab: after the adapter's next scheduled read of the defect lists (`DVIRDefectListCacheRefreshIntervalMinutes`, every 1440 minutes as shipped), the DVIR defect is written with its defect list and part the next time its DVIR log comes back in the feed, as it does when the log changes in MyGeotab. A defect deleted and created again has a new id, so DVIR defects on the old one keep the empty columns |
| The log has the warning "The Defect '…' of the DVIRDefect '…' of DVIRLog '…' is in no defect list that MyGeotab returns, even after the defect lists were read again (it may have been deleted or removed from its list). The DVIRDefect is written with the defect list, part and severity it was stored with." | The DVIR log came back in the feed (it changed in MyGeotab: a DVIR defect was marked repaired, for example) after the defect left every defect list. The adapter writes the change and keeps the defect list, part, defect name and severity already stored with the DVIR defect | None |

### 5.2 Enhancement Service Issues

| Symptom | Possible Cause | Resolution |
|---------|---------------|------------|
| Locations not being interpolated | Enhancement service not enabled | Set `Enable<Type>LocationService` to `true` in [Section 4.8 DataEnhancementServices](#48-dataenhancementservices) |
| Locations not being interpolated | LogRecord feed not enabled | The LogRecord feed is required as the reference source for location interpolation |
| Interpolation progress stalled | Buffer period not elapsed | Wait for `BufferMinutes` (default: 1440 min / 24 hours) after the data timestamp |
| Interpolation progress stalled | Service in `Scheduled` mode, outside window | Check the `<Type>LocationServiceOperationMode` and `<Type>LocationServiceDailyStartTimeUTC` settings |

### 5.3 DVIR Manipulation Issues

| Symptom | Possible Cause | Resolution |
|---------|---------------|------------|
| Updates not propagating to MyGeotab | DVIRLogManipulator not enabled | Set `EnableDVIRLogManipulator` to `true` |
| Updates not propagating to MyGeotab | DVIRLog feed not enabled | The DVIRLog feed must also be enabled |
| Updates accumulating in fail table | Invalid update data | Check `fail_DVIRDefectUpdateFailures2.FailureMessage` for specific error details |
| Updates stay in `upd_DVIRDefectUpdates2`, with no row in `fail_DVIRDefectUpdateFailures2` | MyGeotab can't be reached. When the write of an update fails for that reason, a `WARN` from DVIRLogManipulator2 names the update it was processing and kept, gives MyGeotab's error, and says how long the service waits before it tries again (30 seconds at first, doubling with each further such failure up to 10 minutes, never less than `DVIRLogManipulatorIntervalSeconds`; the wait ends sooner if the adapter pauses first for database maintenance or a lost connection, and the service tries again once that pause ends); the updates after it in the batch wait too, and the other services carry on. When the read of an update's DVIR log fails for that reason, the log shows `CONNECTIVITY LOST` with `MyGeotabNotAvailable`, and every service waits until MyGeotab is reachable again. A MyGeotab error that the adapter retries (the log repeats warnings "MyGeotabAPIResilienceHelper caught exception of type '…' … Retrying in …") also holds the queue at the update being processed, until the call succeeds | None needed for an outage: the updates are processed once MyGeotab is reachable again. If rows stay after MyGeotab is back, check the log for warnings and errors from DVIRLogManipulator2, and the exception details logged before each retry warning |

### 5.4 Service Not Starting

| Symptom | Possible Cause | Resolution |
|---------|---------------|------------|
| Version mismatch error | Multiple adapter versions on same database | Ensure all instances run the same adapter version; check `OServiceTracking2.AdapterVersion` |
| Machine name validation error | Another instance already registered | Stop the other instance or set `DisableMachineNameValidation` to `true` (with caution) |
| Partition-related errors | Partition scheme not created | Run `spManagePartitions` before the cumulative schema script; see [Section 7.2 Database Setup](#72-database-setup) |
| Schema version mismatch | Database schema outdated | Run the appropriate upgrade scripts from `Scripts/`. Run as a Windows service with recovery set, the adapter restarts every 10 seconds until the database is at the right version; [Section 5.7](#57-database-connectivity-issues) says how to stop it while you upgrade. |

### 5.5 Automated Database Maintenance Issues

| Symptom | Possible Cause | Resolution |
|---------|---------------|------------|
| Level 2 maintenance not completing | Maintenance window too short | Increase `Level2DatabaseMaintenanceWindowMaxMinutes` |
| Services paused for extended period | Large indexes requiring rebuild | Review `DBMaintenanceLogs2` for duration details; consider scheduling maintenance during off-peak hours |
| A warning from `DatabaseMaintenanceService2`, "Skipping table …: the name '…' can't safely be placed in a maintenance statement …" (Level 1) or "Skipping index …: the name '…' can't safely be placed in a maintenance statement …" (Level 2; on SQL Server it may quote two names, "the names '…', '…'", when both the index's and its table's fail), and a completion line ending "… table(s) skipped because their names can't safely be placed in a maintenance statement; see the warnings above." or "… index(es) skipped …" | A table or index in `dbo` (SQL Server) or `public` (PostgreSQL) that needs maintenance has a name holding a character other than the unaccented letters A-Z and a-z, digits, underscores and hyphens (an accented letter counts as such a character), or beginning with a digit or a hyphen; on SQL Server, an index is skipped when its table has such a name too. A maintenance statement names its table or index in the SQL text itself, so the adapter leaves that object alone and maintains the rest; the run still succeeds. The adapter creates no such names: the object was created by someone else | Rename each table or index whose name the warning quotes to a name of unaccented letters, digits, underscores and hyphens that begins with a letter or underscore, and the next run in which it needs maintenance maintains it; or maintain it yourself (`UPDATE STATISTICS` or `ALTER INDEX … REBUILD` on SQL Server; `VACUUM`, `ANALYZE` or `REINDEX` on PostgreSQL). Until then the warning repeats on each run in which the object needs maintenance. See [Level 1](#level-1-maintenance-non-interfering) and [Level 2](#level-2-maintenance-interfering) |
| A warning from `DatabaseMaintenanceService2`, "Level 2 database maintenance completed with … index operation(s) failed; see the errors above. …", after one or more `Error` lines "Level 2 database maintenance could not … The database's message: … This index operation is counted as failed, and the run goes on to the next index." | The database refused the Level 2 statement for the index each `Error` line names: on SQL Server, for example, a resumable index operation paused on the index (error 10637 and those like it), a partition on a read-only filegroup (1924 for a rebuild, 2554 for a reorganize), a missing permission, or a trigger of your own that raises an error; on PostgreSQL, a missing permission (42501) or an index expression whose function raises an error; on either, a deadlock that still occurred after three retries. The other indexes were maintained, and the run is recorded as successful | Use the database's message in each `Error` line to deal with that index: for example, resume or abort the paused operation (`ALTER INDEX … RESUME` or `ALTER INDEX … ABORT`), grant the missing permission, or correct the trigger or function. The index is attempted again in each run, and its `Error` line and the warning repeat until then. **SQL Server, partitions on a read-only filegroup:** an index is rebuilt whole when more than half of its partitions are highly fragmented. If partitions made read-only while fragmented keep it over that line, the whole rebuild fails on every run, and the index's writable partitions are not maintained one by one either. Rebuild or reorganize the writable partitions yourself (`ALTER INDEX … REBUILD PARTITION = n`), or make the filegroup writable for one run. See [Level 2](#level-2-maintenance-interfering) |
| PostgreSQL: an `Error` from `DatabaseMaintenanceService2` "Level 2 database maintenance could not reindex index …, because it waited longer than the lock timeout for a lock on the table. …", and a completion warning that includes "…; … table(s) passed over for the rest of this run after a lock timeout. …"; or a second such line ending "This is the second lock timeout in this run, which ends the run; it is recorded as a failed run.", followed by an `Error` that Level 2 database maintenance failed | A `lock_timeout` is set for the adapter's login or database, and another session held a lock on the index's table for longer than that while Level 2 ran. The first lock timeout in a run passes over that table for the run; a second ends the run | Find the session holding the lock (`pg_locks` and `pg_stat_activity`), and move the Level 2 window to a time when nothing else locks the adapter's tables; or remove the `lock_timeout` for the adapter's login (`ALTER ROLE … RESET lock_timeout`) or database (`ALTER DATABASE … RESET lock_timeout`), so that a REINDEX waits for its lock instead, up to its hour. See [Level 2](#level-2-maintenance-interfering) |
| An `Error` from `DatabaseMaintenanceService2` that "… Level 2 database maintenance failed. The other services will now resume, and Level 2 will not be attempted again for … minute(s)", on every run | Something that affects the whole database, not one index, so Level 2 stops instead of trying the next index: a lost or unavailable connection; on SQL Server an error of severity 17 or higher, such as a full transaction log or filegroup, or from severity 20 database corruption, or a read-only database; on PostgreSQL a full disk, out of memory, a `statement_timeout`, an I/O error or an internal error such as corruption; or a statement that ran out of its hour | Correct the cause given in the log's exception details. For corruption, check the database (`DBCC CHECKDB` on SQL Server) and repair or restore it: until then every Level 2 run fails. For a statement that runs out of its hour, see [Level 2](#level-2-maintenance-interfering) |
| A warning from `DatabaseMaintenanceService2`, "Level 1 database maintenance completed with … table(s) failed; see the errors above. …", after one or more `Error` lines "Level 1 database maintenance could not … The database's message: … This table is counted as failed, and the run goes on to the next table." | The database refused the Level 1 statement — `UPDATE STATISTICS` on SQL Server; `ANALYZE`, or `VACUUM` and then `ANALYZE`, on PostgreSQL — for the table each `Error` line names: for example, a missing permission (SQL Server), a DDL trigger of your own that refuses `UPDATE STATISTICS` (SQL Server), an index expression whose function raises an error when `ANALYZE` evaluates it, or that the table's owner may not execute (PostgreSQL; 42501 for the latter), or a deadlock that still occurred after three retries. (On PostgreSQL, a table the adapter's login may not vacuum or analyze is skipped with no `Error`, not refused: see [Level 1](#level-1-maintenance-non-interfering).) The other tables were maintained, and the run is recorded as successful | Use the database's message in each `Error` line to deal with that table: for example, grant the missing permission, correct the trigger so that it lets `UPDATE STATISTICS` through, or correct the function behind the index expression, or its `EXECUTE` grant (or drop that index). The table is attempted again in each run, and its `Error` line and the warning repeat until then. See [Level 1](#level-1-maintenance-non-interfering) |
| PostgreSQL: an `Error` from `DatabaseMaintenanceService2` "Level 1 database maintenance could not analyze table …" (or "… vacuum and analyze table …") "…, because it waited longer than the lock timeout for a lock on the table. …", and the completion warning in the row above; or a second such line ending "This is the second lock timeout in this run, which ends the run; it is recorded as a failed run.", followed by an `Error` that Level 1 database maintenance failed | A `lock_timeout` is set for the adapter's login or database, and another session held a lock on the table for longer than that while Level 1 ran. The first lock timeout in a run fails that table; a second ends the run | Find the session holding the lock (`pg_locks` and `pg_stat_activity`) and end or move the work that holds it; or remove the `lock_timeout` for the adapter's login (`ALTER ROLE … RESET lock_timeout`) or database (`ALTER DATABASE … RESET lock_timeout`), so that a statement waits for its lock instead, up to its hour. See [Level 1](#level-1-maintenance-non-interfering) |
| An `Error` from `DatabaseMaintenanceService2` "Level 1 database maintenance could not … because the statement timed out; it took … in all, retries included. The database's message: … This table is counted as failed, and the run goes on to the next table. …", and the completion warning two rows above; or a line ending "…, which reaches the limit of 02:00:00; this ends the run, and it is recorded as a failed run.", followed by an `Error` that Level 1 database maintenance failed | The table's Level 1 statement timed out: on PostgreSQL, a `statement_timeout` (or on PostgreSQL 17 and later a `transaction_timeout`) set for the adapter's login or database is shorter than the table's `ANALYZE` or `VACUUM`, the statement waited that long for a lock another session held, or someone cancelled it; or, on either engine, the statement ran out of the adapter's own command timeout of an hour. Each timeout fails its table; the one that brings the run's timed-out statements to two hours in all ends the run | Exempt the adapter's login: `ALTER ROLE <login> IN DATABASE <database> SET statement_timeout = 0;` (and `transaction_timeout = 0` on PostgreSQL 17 and later); a setting for the role in the database overrides one for the role, which overrides one for the database, and the connection string's `Options` overrides them all. Check with `SHOW statement_timeout;` connected as the login. Or find the session holding the table up (`pg_locks` and `pg_stat_activity`). On SQL Server, find what blocks the statement (`blocking_session_id` in `sys.dm_exec_requests`, or `sp_who2`); for a table too large to update within the hour, update its statistics yourself at a quiet time with the adapter's own statement, `UPDATE STATISTICS <schema>.<table>;`, which samples the table by default (a smaller `WITH SAMPLE … PERCENT` is faster but coarser): run outside the adapter, it isn't bound by the adapter's one-hour command timeout. Repeat it, for example in a SQL Server Agent job, often enough that the table's modifications since then stay under Level 1's threshold of 10 percent of its rows, or the adapter will try again and time out again. See [Level 1](#level-1-maintenance-non-interfering) |
| An `Error` from `DatabaseMaintenanceService2` that "… Level 1 database maintenance failed. The rest of this iteration continues, and Level 1 will not be attempted again for … minute(s)", on every run | Something that affects the whole database, not one table, so Level 1 stops instead of trying the next table: the same causes as in the row above for a failed Level 2 run (a lost or unavailable connection, a full transaction log or disk, database corruption and the rest), except that a timeout fails only its table; or a second lock timeout in the run, or two hours of timeouts (see the rows above) | Correct the cause given in the log's exception details, as for Level 2 above: until then every Level 1 run fails. See [Level 1](#level-1-maintenance-non-interfering) |
| A warning that `DatabaseMaintenanceService2` stopped waiting for other services to pause because the services it names failed to pause within the allowed time of 15 minutes, then an `Error` that database partition maintenance did not run, repeated about every 75 minutes; meanwhile every feed stops for up to 15 minutes each time | A service named in the warning isn't reaching the point where it pauses — typically because it is stuck retrying a call. The partition run is recorded as failed and attempted again 60 minutes later | Check that service's log entries before the warning for what it is waiting on, and correct it; restarting the adapter also runs partition maintenance at startup. If it persists until fewer than two days of partitions remain, the adapter stops (see the next rows). See [Partition Management](#partition-management) |
| `Error` saying that database partition maintenance failed, repeated about hourly | The periodic `spManagePartitions` run is failing — for example, the adapter's database login may not execute it | Correct the cause given in the log; the next attempt picks the correction up. See [Partition Management](#partition-management) |
| Adapter stops with a `Fatal` error saying that partition maintenance has not succeeded and its partitions end in less than two days | The periodic partition run has kept failing since the last successful run — `spManagePartitions` failing, or other services not pausing for it — for long enough that its partitions are about to run out | Correct the cause given by the repeated `Error` entries and start the adapter again; partition maintenance runs at startup. See [Partition Management](#partition-management) |
| Adapter stops at startup with a `Fatal` error from `spManagePartitions` | The partition run at startup failed; the adapter will not write records before their partitions exist | Correct the cause given in the log and start the adapter again |
| PostgreSQL: `out of shared memory`, with a hint to increase `max_locks_per_transaction` (SQLSTATE 53200), from `spManagePartitions` at setup, at startup or in a periodic partition run | The server's lock table, which every database on the server shares, had no room for the call's locks. Each call creates at most 180 partitions and takes about 2,000 entries, so this happens only when the lock table is very small, when the database has very many partitions (each call also locks every existing partition of `DVIRLogs2` and `DVIRDefects2`: on the default settings, daily partitions over more than about seven or eight years), or when other sessions hold most of it: another workload on the same server, or several calls made in one transaction | Raise `max_locks_per_transaction` (a server restart), or find and stop what holds the entries; then run the setup loop again, or start the adapter again (a periodic run is attempted again by itself, about hourly); the batches created before the failed call stay. See the warning under [Step 6](#step-6-determine-data-collection-start-date-and-execute-spmanagepartitions-function) of the PostgreSQL database setup |

### 5.6 MyGeotab Connectivity Issues

- **Authentication failures:** Verify that the MyGeotab credentials (`MyGeotabUser`, `MyGeotabPassword`) are correct and that the service account has all "View" clearances enabled. Check logs for specific error messages.
- **API timeouts:** Increase `TimeoutSecondsForMyGeotabTasks` if the MyGeotab server is responding slowly. The adapter uses Polly retry policies with exponential backoff for transient failures.
- **Feed version issues:** If a feed appears stuck, check `OServiceTracking2.LastProcessedFeedVersion` for the affected service. In rare cases, restarting the feed from scratch (by resetting this value) may be necessary.

### 5.7 Database Connectivity Issues

**SQL Server:**
- Ensure `MultipleActiveResultSets=True` is in the connection string (required for concurrent operations).
- Ensure `TrustServerCertificate=True` is in the connection string if using self-signed certificates.
- Verify the `geotabadapter_client` user has `db_owner` role membership.

**PostgreSQL:**
- Verify `pg_hba.conf` allows connections from the adapter host.
- Verify the `geotabadapter_client` role has appropriate permissions on the `public` schema.
- Ensure that future partitions exist for the current date range — the adapter cannot insert data into non-existent partitions.

**Database operations timing out:**
- A warning such as "Transient exception … detected within a transaction. Retrying transaction in … (attempt 1 of 1000000; timeout retry 1 of 10, which extends the timeout of each command on the transaction by 300 seconds …)" means that an operation did not complete within `TimeoutSecondsForDatabaseTasks` ([Section 4.4](#44-generalsettings)). The adapter rolls back that set of changes and writes it again, allowing more time on each retry. An occasional one is harmless.
- An error beginning "Database command timeout … detected within a transaction again, after 10 retries", followed by a `Fatal` error, means that the same set of changes kept timing out, and the adapter has stopped. Run it as a service that restarts on failure ([Step 4: Run the Application](#step-4-run-the-application), Option 2), so that it resumes: each feed carries on from the last batch it saved. Then find what holds the database up — another session's locks, a long-running query or maintenance job, or, on SQL Server, queries waiting for memory (error 8645, "A timeout occurred while waiting for memory resources"). A wait that the server itself times out, such as a memory grant or a lock under a `LOCK_TIMEOUT` or PostgreSQL `lock_timeout`/`statement_timeout`, is not helped by the longer timeout: it reaches this limit after 10 retries, each lasting only as long as the server's own wait, and so possibly within minutes rather than hours.
- If the DVIR update service stopped this way, the error before the `Fatal` one names the update it was processing. Its record is kept, so the update is applied again when the adapter restarts; if the DVIRLog had already been updated in MyGeotab, a remark can then appear twice.

**A database connection lost on every attempt:**
- A warning such as "Transient exception … detected within a transaction. Retrying transaction in … (attempt 3 of 1000000; lost connection retry 3 of 10, each after connecting successfully)" means that the connection to the database was lost part-way through a set of changes, after it had been opened. The adapter rolls back that set of changes and writes it again. A lost connection now and then, as when a database server restarts, is harmless: while the database is unreachable the adapter's attempts fail to open a connection, and each such failure starts the count of lost connections again, so an outage is retried for as long as it lasts.
- An error beginning "Lost connection … detected within a transaction again: the action lost its database connection on 11 consecutive attempts, each after its connection had opened, with no failed connection attempt in between", followed by a `Fatal` error, means that the same set of changes lost its connection on 10 retries in a row, and the adapter has stopped. Run it as a service that restarts on failure ([Step 4: Run the Application](#step-4-run-the-application), Option 2), so that it resumes: each feed carries on from the last batch it saved. Database maintenance statements retry a lost connection at most three times, so they never reach this limit: a maintenance run that fails that way is logged and tried again later. The database maintenance service's own log and tracking writes stop the adapter at this limit, as any other service's writes do.
- An error beginning "Failure of type … detected within a transaction after a transaction nested within it stopped retrying because it lost its database connection on 11 consecutive attempts" means the same: a set of changes run within another one reached the limit, and the enclosing set of changes stops with it instead of starting the count again.
- The likeliest cause is the set of changes itself: something in it ends the database session, or crashes the database server, each time it runs. Look in the database server's log for what was running when the connections were lost: on PostgreSQL, "terminating connection because of crash of another server process", or "server process … was terminated by signal"; on SQL Server, the error log and the Windows event log. But a crash of the database server ends every session on that server, so another service's failure, or another application's, can be the cause; the adapter's own sessions may be only the ones that noticed. A session ended again and again by an administrator or a monitoring tool has the same effect. So can the PostgreSQL settings idle_in_transaction_session_timeout or idle_session_timeout, set for the adapter's login or database: the server ends a session left idle for longer than that, in a transaction or outside one, and the adapter counts it as a lost connection.
- Restarting the adapter starts the set of changes again from the shortest wait, so a cause that crashes the database server crashes it again soon after each restart. See the note after the Windows service steps ([Step 4: Run the Application](#step-4-run-the-application), Option 2) about a longer restart delay or a limit on restarts.
- If the DVIR update service stopped this way, the error before the `Fatal` one names the update it was processing, and the same applies as for a timeout, above.

**Stopping the adapter while the database is unreachable:**
- A stop ends every service's database retries at once, and the adapter stops in about a second. Two exceptions: retries during start-up are not ended by a stop, and the DVIR update service can take up to 10 seconds after the stop to record an update MyGeotab has already applied (see below). Each service that was retrying logs `WARN` "… process cancelled.", which is expected. A "Transient exception … Retrying transaction in …" warning logged in the same second comes from an attempt that was already under way, and is not retried.
- Earlier versions waited out the host's 30-second shutdown timeout, then logged `ERROR` "Stopped application because of exception: The operation was canceled", and Windows recorded a `.NET Runtime` 1026 and an `Application Error` 1000 event for the process.
- A database that neither answers nor refuses connections (for example, behind a network partition that drops packets) can still delay a stop, while a connection attempt or a running command waits for its timeout.
- If the DVIR update service is stopped after an update has been applied in MyGeotab, but before the update's record can be removed from `upd_DVIRDefectUpdates2`, it logs `WARN` "DVIRLogManipulator2 … stopped while processing the DVIR defect update with id … (DVIRLog …, DVIRDefect …). The update was applied in MyGeotab, but its record could not be removed before the adapter stopped, so it is kept. …". It gets up to 10 seconds after the stop to remove the record. If the removal fails with an error rather than running out of time, that error is logged first, as `ERROR` "DVIRLogManipulator2 … process caught an exception …", and the `WARN` follows, giving the error after "so it is kept." as "Reason: …". On the next run, an update that only adds a remark adds it again; an update that sets a repair status, with or without a remark, changes nothing in MyGeotab and is recorded in `fail_DVIRDefectUpdateFailures2` because the repair status is already set. Check the DVIR log and defect the message names.
- Without a stop, if an update has been applied in MyGeotab but the record's removal fails with an error the adapter doesn't retry, the DVIR update service logs that error as `ERROR` "DVIRLogManipulator2 … process caught an exception …" and records the update in `fail_DVIRDefectUpdateFailures2` with a `FailureMessage` that begins "TYPE: [InvalidOperationException]; MESSAGE [The update was applied in MyGeotab, but its record could not be removed from upd_DVIRDefectUpdates2. Do not queue it again.]" and goes on with the removal's error. Once that failure record is written, it logs `WARN` "DVIRLogManipulator2 … could not remove the record of the DVIR defect update with id … (DVIRLog …, DVIRDefect …). The update was applied in MyGeotab, but its record could not be removed from upd_DVIRDefectUpdates2, so it is recorded in fail_DVIRDefectUpdateFailures2 with a failure message saying so. Do not queue it again. …", and the adapter keeps running. Don't queue that update again: it is already in MyGeotab. Earlier versions recorded it with only the removal's error as the reason, which read as if the update had not been applied.
- If that failure record can't be written either (an error that stopped the removal can stop the failure record's write too, as that write removes the same row), the row is kept and the service logs `ERROR` "DVIRLogManipulator2 … process caught an exception while recording the DVIR defect update with id … (DVIRLog …, DVIRDefect …) as failed. The update was applied in MyGeotab, but its record could be neither removed nor recorded as failed, so it is kept, and the service will stop. …", followed by a `Fatal` error, and the adapter stops, as in earlier versions. Run it as a service that restarts on failure ([Step 4: Run the Application](#step-4-run-the-application), Option 2). On the next run, the update is applied again, with the consequences described above for a stop. If the adapter begins to stop during the failure record's write, the row is kept, and the stop's `WARN` above is logged instead.

**Adapter stopped at start: "An exception was encountered while attempting to validate the adapter database version"** (with `EnableBatchManifest` on, also "...while attempting to validate the Cloud Analytics Publisher database version in schema 'gcap'" or "...while checking the adapter's access to the Cloud Analytics Publisher schema 'gcap'"):
- When the adapter starts, it checks the adapter database's version (and, with `EnableBatchManifest` on, the Cloud Analytics Publisher's schema) before any of its services starts. If the database can't be reached, or isn't at the version this release needs, one of these errors is logged with the cause, followed by "Stopped application because of exception", and the adapter ends with an error.
- Run as a Windows service, the service manager already treats the adapter as started by then (`sc start` has returned successfully), so a service set to restart on failure ([Step 4: Run the Application](#step-4-run-the-application), Option 2) is restarted, 10 seconds after each failure with the recommended settings, until the database is reachable. A database at the wrong version keeps it restarting until the database is upgraded, when it starts by itself. To stop it meanwhile, disable it (`sc.exe config MyGeotabAPIAdapter start= disabled`): it is rarely in a state that accepts `sc.exe stop`, and recovery restarts it. Once disabled, it no longer starts by itself: afterwards, set it back with `sc.exe config MyGeotabAPIAdapter start= auto` and start it with `sc.exe start MyGeotabAPIAdapter`.
- Earlier versions ended before the service had reported itself running: `sc start` failed with error 1053 ("The service did not respond to the start or control request in a timely fashion"), and Windows service recovery didn't restart them.

**Adapter stopped after "BackgroundService failed":**
- An error "BackgroundService failed", followed by "The HostOptions.BackgroundServiceExceptionBehavior is configured to StopHost …", means that one of the adapter's services met an error it doesn't handle itself, and the adapter is stopping all of its services. The database connection breaking while a service checks on the services it depends on is one such error. Once every service has stopped, a `Fatal` error naming the service follows, for example "The adapter stopped because DeviceStatusInfoProcessor2 failed with an unexpected error …", and the adapter ends with an error, so that a service set to restart on failure ([Step 4: Run the Application](#step-4-run-the-application), Option 2) restarts it; each feed resumes from the last batch it saved. Look for the cause in the exception logged with "BackgroundService failed". Earlier versions ended normally here, so Windows service recovery didn't restart them.
- The same two messages can also appear while the adapter is being stopped on request, when a service throws as it is cancelled. Then "The adapter stopped because …" does not follow, and the adapter ends normally, as a requested stop should.

---

## 6. API Reference

This section provides reference tables for the MyGeotab API objects, feed types, cache types, and methods used by the adapter. It is intended to help developers understand the relationship between the MyGeotab API and the adapter database.

### 6.1 MyGeotab Data Feed Types

The adapter uses the MyGeotab SDK's `GetFeed` method to pull incremental data for each of the feed types listed below. Each feed writes to a corresponding table in the adapter database. The **Config Flag** column identifies the setting in `appsettings.json` that enables or disables the feed — see [Section 4.7 Feeds](#47-feeds) for configuration details.

| # | MyGeotab Entity | Feed Processor | Destination Table | Config Flag |
|---|-----------------|---------------|-------------------|-------------|
| 1 | AuditLog | AuditLogProcessor2 | AuditLogs2 | `EnableAuditLogFeed` |
| 2 | BinaryData | BinaryDataProcessor2 | BinaryData2 | `EnableBinaryDataFeed` |
| 3 | ChargeEvent | ChargeEventProcessor2 | ChargeEvents2 | `EnableChargeEventFeed` |
| 4 | DeviceStatusInfo | DeviceStatusInfoProcessor2 | DeviceStatusInfo2 | `EnableDeviceStatusInfoFeed` |
| 5 | DriverChange | DriverChangeProcessor2 | DriverChanges2 | `EnableDriverChangeFeed` |
| 6 | DutyStatusAvailability | DutyStatusAvailabilityProcessor2 | DutyStatusAvailabilities2 | `EnableDutyStatusAvailabilityFeed` |
| 7 | DutyStatusLog | DutyStatusLogProcessor2 | DutyStatusLogs2 | `EnableDutyStatusLogFeed` |
| 8 | DVIRLog | DVIRLogProcessor2 | DVIRLogs2, DVIRDefects2, DVIRDefectRemarks2 | `EnableDVIRLogFeed` |
| 9 | ExceptionEvent | ExceptionEventProcessor2 | ExceptionEvents2 | `EnableExceptionEventFeed` |
| 10 | FaultData | FaultDataProcessor2 | FaultData2 | `EnableFaultDataFeed` |
| 11 | FuelAndEnergyUsed | FuelAndEnergyUsedProcessor2 | FuelAndEnergyUsed2 | `EnableFuelAndEnergyUsedFeed` |
| 12 | LogRecord | LogRecordProcessor2 | LogRecords2 | `EnableLogRecordFeed` |
| 13 | ShipmentLog | ShipmentLogProcessor2 | ShipmentLogs2 | `EnableShipmentLogFeed` |
| 14 | StatusData | StatusDataProcessor2 | StatusData2 | `EnableStatusDataFeed` |
| 15 | Trip | TripProcessor2 | Trips2 | `EnableTripFeed` |

### 6.2 MyGeotab Cache Types

The adapter maintains in-memory caches of reference data from the MyGeotab database. Some caches also persist their data to adapter database tables. The **Config Flag** column identifies the setting in `appsettings.json` that enables or disables the cache — see [Section 4.5 Caches](#45-caches) for configuration details.

| # | MyGeotab Entity | Cache Processor | Destination Table | Config Flag |
|---|-----------------|----------------|-------------------|-------------|
| 1 | Controller | ControllerProcessor2 | *(in-memory only)* | `EnableControllerCache` |
| 2 | Device | DeviceProcessor2 | Devices2 | `EnableDeviceCache` |
| 3 | Diagnostic | DiagnosticProcessor2 | Diagnostics2, DiagnosticIds2 | `EnableDiagnosticCache` |
| 4 | DVIRDefect | *(in-memory cache)* | *(in-memory only)* | *(always active with DVIRLog feed)* |
| 5 | FailureMode | FailureModeProcessor2 | *(in-memory only)* | `EnableFailureModeCache` |
| 6 | Group | GroupProcessor2 | Groups2 | `EnableGroupCache` |
| 7 | Rule | RuleProcessor2 | Rules2 | `EnableRuleCache` |
| 8 | UnitOfMeasure | UnitOfMeasureProcessor2 | *(in-memory only)* | `EnableUnitOfMeasureCache` |
| 9 | User | UserProcessor2 | Users2 | `EnableUserCache` |
| 10 | Zone | ZoneProcessor2 | Zones2 | `EnableZoneCache` |
| 11 | ZoneType | ZoneTypeProcessor2 | ZoneTypes2 | `EnableZoneTypeCache` |

### 6.3 Data Enhancement Mappings

Data enhancement services augment feed data with additional information derived from other tables. Currently, the adapter supports location interpolation, which adds geographic coordinates to FaultData and StatusData records using GPS data from LogRecords2. See [Section 4.8 DataEnhancementServices](#48-dataenhancementservices) for configuration details.

| Service | Source Table | Destination Table | Fields Added |
|---------|-------------|-------------------|--------------|
| FaultDataLocationService2 | FaultData2 | FaultDataLocations2 | Latitude, Longitude, Speed, Bearing, Direction |
| StatusDataLocationService2 | StatusData2 | StatusDataLocations2 | Latitude, Longitude, Speed, Bearing, Direction |

### 6.4 MyGeotab API Methods Used

The following table lists all MyGeotab SDK API methods called by the adapter, along with the service that calls each method. This information is useful for understanding the adapter's API footprint and for configuring the MyGeotab user account's [security clearances](#12-download).

| Method | Service(s) | Purpose |
|--------|-----------|---------|
| `Authenticate` | Orchestrator2 | Establish MyGeotab session |
| `GetFeed<AuditLog>` | AuditLogProcessor2 | Pull incremental AuditLog data |
| `GetFeed<BinaryData>` | BinaryDataProcessor2 | Pull incremental BinaryData records |
| `GetFeed<ChargeEvent>` | ChargeEventProcessor2 | Pull incremental ChargeEvent data |
| `GetFeed<Device>` | DeviceProcessor2 | Retrieve Device data |
| `GetFeed<DeviceStatusInfo>` | DeviceStatusInfoProcessor2 | Pull incremental DeviceStatusInfo data |
| `GetFeed<Diagnostic>` | DiagnosticProcessor2 | Retrieve Diagnostic data |
| `GetFeed<DriverChange>` | DriverChangeProcessor2 | Pull incremental DriverChange data |
| `GetFeed<DutyStatusLog>` | DutyStatusLogProcessor2 | Pull incremental DutyStatusLog data |
| `GetFeed<DVIRLog>` | DVIRLogProcessor2 | Pull incremental DVIRLog data |
| `GetFeed<ExceptionEvent>` | ExceptionEventProcessor2 | Pull incremental ExceptionEvent data |
| `GetFeed<FaultData>` | FaultDataProcessor2 | Pull incremental FaultData records |
| `GetFeed<FuelAndEnergyUsed>` | FuelAndEnergyUsedProcessor2 | Pull incremental FuelAndEnergyUsed data |
| `GetFeed<LogRecord>` | LogRecordProcessor2 | Pull incremental LogRecord data |
| `GetFeed<Rule>` | RuleProcessor2 | Retrieve Rule data |
| `GetFeed<ShipmentLog>` | ShipmentLogProcessor2 | Pull incremental ShipmentLog data |
| `GetFeed<StatusData>` | StatusDataProcessor2 | Pull incremental StatusData records |
| `GetFeed<Trip>` | TripProcessor2 | Pull incremental Trip data |
| `GetFeed<User>` | UserProcessor2 | Retrieve User data |
| `GetFeed<Zone>` | ZoneProcessor2 | Retrieve Zone data |
| `Get<Controller>` | ControllerProcessor2 | Retrieve Controller data |
| `Get<Defect>` | DVIRLogProcessor2 | Retrieve the defect lists, with their parts and defects, to find each DVIR defect's defect list and part |
| `Get<DutyStatusAvailability>` | DutyStatusAvailabilityProcessor2 | Retrieve DutyStatusAvailability data |
| `Get<DVIRLog>` | DVIRLogManipulator2 | Retrieve the DVIRLog whose DVIRDefect an update in `upd_DVIRDefectUpdates2` changes, before writing the update back |
| `Get<FailureMode>` | FailureModeProcessor2 | Retrieve FailureMode data |
| `Get<Group>` | GroupProcessor2 | Retrieve Group data |
| `Get<Rule>` | ExceptionEventProcessor2 | Look up a rule that the rule cache doesn't know yet, to find out whether it is a ZoneStop rule (only if `TrackZoneStops` is set to `false`) |
| `Get<UnitOfMeasure>` | UnitOfMeasureProcessor2 | Retrieve UnitOfMeasure data |
| `Get<ZoneType>` | ZoneTypeProcessor2 | Retrieve ZoneType data |
| `GetVersionInformation` | Orchestrator2, StateMachine2 | Log the MyGeotab server's and database's versions and check that the adapter database holds data of this MyGeotab database only (Orchestrator2, at startup); check that MyGeotab can be reached (StateMachine2) |
| `Set<DVIRLog>` | DVIRLogManipulator2 | Propagate DVIRDefect updates back to MyGeotab |

---

## 7. Database Schema Reference

> [!TIP]
> For a query-oriented schema reference optimized for AI-assisted SQL generation, see [SCHEMA_REFERENCE.md](SCHEMA_REFERENCE.md).

The adapter database uses the `dbo` schema (SQL Server) or `public` schema (PostgreSQL) within a database named `geotabadapterdb`. The database user is `geotabadapter_client`. The database tables are organized into the categories below.

Most tables have both a `GeotabId` column (string identifier for the Geotab system) and an `id` column (numeric primary key optimized for query performance). See the ["GeotabId" and "id" Columns](SCHEMA_REFERENCE.md#geotabid-and-id-columns) section in SCHEMA_REFERENCE.md for details.

### 7.1 Tables and Processors

The following table maps each adapter database table to the service or processor that populates it. For complete table definitions, column descriptions, logical relationships, views, and stored procedures, see [SCHEMA_REFERENCE.md](SCHEMA_REFERENCE.md).

#### Feed Data Tables

| Table | Feed Processor |
|-------|---------------|
| AuditLogs2 | AuditLogProcessor2 |
| BinaryData2 | BinaryDataProcessor2 |
| ChargeEvents2 | ChargeEventProcessor2 |
| DriverChanges2 | DriverChangeProcessor2 |
| DutyStatusLogs2 | DutyStatusLogProcessor2 |
| DVIRLogs2, DVIRDefects2, DVIRDefectRemarks2 | DVIRLogProcessor2 |
| ExceptionEvents2 | ExceptionEventProcessor2 |
| FaultData2 | FaultDataProcessor2 |
| FuelAndEnergyUsed2 | FuelAndEnergyUsedProcessor2 |
| LogRecords2 | LogRecordProcessor2 |
| ShipmentLogs2 | ShipmentLogProcessor2 |
| StatusData2 | StatusDataProcessor2 |
| Trips2 | TripProcessor2 |

#### Reference Data Tables

| Table | Cache Processor |
|-------|----------------|
| DefectSeverities2, RepairStatuses2 | DVIRLogProcessor2 |
| Devices2 | DeviceProcessor2 |
| DeviceStatusInfo2 | DeviceStatusInfoProcessor2 |
| Diagnostics2, DiagnosticIds2 | DiagnosticProcessor2 |
| DutyStatusAvailabilities2 | DutyStatusAvailabilityProcessor2 |
| Groups2 | GroupProcessor2 |
| Rules2 | RuleProcessor2 |
| Users2 | UserProcessor2 |
| Zones2 | ZoneProcessor2 |
| ZoneTypes2 | ZoneTypeProcessor2 |

#### Enhanced Data Tables

| Table | Enhancement Service |
|-------|-------------------|
| FaultDataLocations2 | FaultDataLocationService2 |
| StatusDataLocations2 | StatusDataLocationService2 |

### 7.2 Database Setup

**Watch video:** ▶️ [How to Set Up the MyGeotab API Adapter Database](https://drive.google.com/file/d/1GgkOSNGG9SvmEs9oyIzVcYYSc6z7HBxc/view?usp=drive_link)

The MyGeotab API Adapter uses the `dbo` (SQL Server) / `public` (PostgreSQL) schema within the `geotabadapterdb` database.

> [!NOTE]
> The MyGeotab API Adapter and the Geotab DIG Adapter can coexist in the same database. The MyGeotab API Adapter uses the `dbo`/`public` schema, while the DIG Adapter uses the `gda` schema. Each adapter has its own database user.

> [!TIP]
> The database scripts referenced in the steps below can be found in the downloaded database script zip file (see [Section 1.2 Download](#12-download)) or, for developers working from source code, in `MyGeotabAPIAdapter/Scripts/`.

> [!WARNING]
> It is possible for the database to grow very large very quickly, resulting in potential **disk space and performance issues**. In particular, the **feed data tables** can accumulate vast quantities of records within short periods of time. See the [Section 3.6 Automated Database Maintenance](#36-automated-database-maintenance) section for more information.

#### SQL Server

> [!NOTE]
> In Azure, if SQL Server is chosen, **SQL Server on an Azure VM** is the option to use. The adapter database cannot be hosted on either of the Azure PaaS SQL offerings:
>
> - **Azure SQL Database** exposes only the `PRIMARY` filegroup, whereas the adapter places each partition period on its own filegroup (see Steps 5-7 below).
> - **Azure SQL Managed Instance** does not permit a physical file path to be specified in `ALTER DATABASE ... ADD FILE`, and it cannot access the host file system. The `spManagePartitions` stored procedure relies on both when it creates the monthly filegroups and data files. Because the adapter re-executes that procedure on startup and periodically thereafter, this affects normal operation and not just the initial database setup.

##### Step 1: Create Database

```sql
CREATE DATABASE [geotabadapterdb];
```

##### Step 2: Set Database Collation

Ensure that the database collation is set to be case-sensitive:

```sql
ALTER DATABASE [geotabadapterdb] COLLATE SQL_Latin1_General_CP1_CS_AS;
```

##### Step 3: Set Database Recovery Model

Unless there is a specific need for point-in-time recovery, the database recovery model can be set to **simple** to reduce disk space usage:

```sql
ALTER DATABASE [geotabadapterdb] SET RECOVERY SIMPLE;
```

##### Step 4: Create Client Login and User

Create a login named `geotabadapter_client` along with a database user (first replacing `<Password>` with the desired password):

```sql
USE [master];
CREATE LOGIN [geotabadapter_client] WITH
  PASSWORD=N'<Password>',
  DEFAULT_DATABASE=[geotabadapterdb],
  DEFAULT_LANGUAGE=[us_english],
  CHECK_EXPIRATION=OFF, CHECK_POLICY=OFF;

USE [geotabadapterdb];
CREATE USER [geotabadapter_client] FOR LOGIN [geotabadapter_client] WITH DEFAULT_SCHEMA=[dbo];
ALTER ROLE [db_owner] ADD MEMBER [geotabadapter_client];
```

##### Step 5: Execute Partition Management Stored Procedure Script

The **MSSQL_0.0.0.1_spManagePartitions.sql** script creates the `DBPartitionInfo2` table and the `spManagePartitions` stored procedure in the adapter database. This procedure manages FileGroups, data files, and partitions. FileGroups with associated data files are created on a monthly basis, while partitions are created on a basis defined by the `@PartitionInterval` parameter (`'monthly'`, `'weekly'`, or `'daily'`). FileGroups, files, and partitions will always be created through until the end of the next calendar month. The adapter periodically executes this procedure during normal operation to ensure future partitions are created before any data needs to be added. Advanced users may wish to alter the partitioning scheme, in which case this procedure can be modified accordingly. Note that data files are created on the machine where the database resides, regardless of whether the script is executed from that machine or another machine connected to the database server.

> [!IMPORTANT]
> Before executing this script, open it and set the `@filePath` variable to the desired data file directory for your SQL Server instance (e.g., `D:\MSSQL\Data\`). By default, this variable is set to `C:\Program Files\Microsoft SQL Server\MSSQL15.MSSQLSERVER\MSSQL\DATA\`. Query `SELECT SERVERPROPERTY('InstanceDefaultDataPath')` to find the correct value for your environment.

Execute the **MSSQL_0.0.0.1_spManagePartitions.sql** script.

##### Step 6: Determine Data Collection Start Date and Execute spManagePartitions Stored Procedure

> [!WARNING]
> Before proceeding with this step, it is important to determine the desired date from which Geotab data will be collected. Data files will be created for each month, week, or day starting from that specified when executing the `spManagePartitions` stored procedure. **Once this procedure has been executed, there is no easy way to make changes, other than deleting and recreating the adapter database.** Geotab is unable to provide SQL Server support.

**MinDateTimeUTC:**

Determine the desired date from which Geotab data should be collected. This should correspond with the values specified for the **`FeedStartOption`** and **`FeedStartSpecificTimeUTC`** settings in the [Section 4.6 GeneralFeedSettings](#46-generalfeedsettings) section of `appsettings.json`.

**PartitionInterval:**

Determine the interval by which database tables and indexes should be partitioned. Partition interval options include: **`monthly`**, **`weekly`**, and **`daily`**. See [Choosing the Right Partition Interval](#36-automated-database-maintenance) for more information.

Once the `MinDateTimeUTC` and `PartitionInterval` values have been decided, execute the `spManagePartitions` stored procedure to partition the database by modifying the SQL below, replacing `<MinDateTimeUTC>` and `<PartitionInterval>` with the desired values. For example, to start collecting data from January 2022 and have the database partitioned on a monthly basis, the SQL statement would be: `EXEC [dbo].[spManagePartitions] @MinDateTimeUTC = '2022-01-01', @PartitionInterval = 'monthly';`

```sql
USE [geotabadapterdb];
EXEC [dbo].[spManagePartitions]
  @MinDateTimeUTC='<MinDateTimeUTC>',
  @PartitionInterval='<PartitionInterval>';
```

##### Step 7: Verify Database Partitions

After executing the `spManagePartitions` stored procedure, verify that the database has been partitioned as expected. The data file directory (set via `@filePath` in Step 5) should contain files such as the following (assuming a hypothetical current date of 2024-10-17 and a `@MinDateTimeUTC` of `2022-01-01`):

- `geotabadapterdb.mdf`
- `geotabadapterdb_log.ldf`
- `FG_geotabadapterdb_202201.ndf`
- `FG_geotabadapterdb_202202.ndf`
- `FG_geotabadapterdb_202203.ndf`
- *(additional files for the months in-between)*
- `FG_geotabadapterdb_202410.ndf`
- `FG_geotabadapterdb_202411.ndf`

Note that a file is created for the month after the current month. This is to ensure that the partition file will exist before any data needs to be allocated to it. The adapter will periodically execute the `spManagePartitions` stored procedure during normal operation to ensure the creation of future partitions.

The following queries can also be used for further validation:

```sql
USE [geotabadapterdb];
-- Check FileGroup and Partition data:
SELECT * FROM sys.filegroups;
SELECT * FROM sys.partition_functions;
SELECT * FROM sys.partition_range_values;
SELECT * FROM sys.partition_schemes;
SELECT * FROM sys.data_spaces;
SELECT * FROM sys.dm_db_partition_stats;
```

##### Step 8: Execute Database Schema Script(s)

> [!IMPORTANT]
> The partition scheme must be created (Steps 5-7) before running any schema script. Partitioned tables reference `DateTimePartitionScheme_MyGeotabApiAdapter` and will silently fail to create if it does not exist.

Follow **one** of the two paths below depending on your scenario:

**Path A — New Installation:**

Execute the **MSSQL_CumulativeSchemaCreation.sql** script. This will create all of the required tables, indexes, views, stored procedures, etc. in the adapter database and bring it to the latest version. This is the recommended approach for new deployments as it eliminates the need to run the initial schema creation script followed by individual upgrade scripts.

From a command line, pass **`-b`**:

```
sqlcmd -S <server> -U <login> -b -i MSSQL_CumulativeSchemaCreation.sql
```

> [!IMPORTANT]
> **Pass `-b` whenever something other than a person reads the result.** Without it, `sqlcmd` exits `0` even when the script has raised an error, so an installer script or CI step records a failed install as a success and carries on. `-b` makes it exit non-zero instead. It reacts only to errors of severity 11 and above, so the ordinary progress messages these scripts print will not trip it.

> [!NOTE]
> When deploying future upgrades to the adapter, it will be necessary to run any applicable database upgrade scripts as described in Path B.

**Path B — Upgrading an Existing Installation:**

Over time, as changes are made to the adapter database schema, additional scripts are provided to facilitate upgrading an existing adapter database. Such scripts are prefixed with **`MSSQL_x.x.x.x_`** where **`x`** is a placeholder for the adapter version. For example, if there were database schema changes for a hypothetical version 3.1.0.0 of the adapter, the associated database upgrade script would be named `MSSQL_3.1.0.0_<SomeDescription>.sql`.

Execute any available adapter database upgrade scripts in sequential order (based on the versions in the script file names) up until and including the script where the version number matches that of the adapter application.

From a command line, pass **`-b`**:

```
sqlcmd -S <server> -U <login> -b -i MSSQL_<version>_<Description>.sql
```

> [!IMPORTANT]
> **Each upgrade script begins by checking that your database really is at the version that script upgrades from, and refuses to run if it is not.** That refusal protects your database either way — the rest of the script is suppressed, so a refused upgrade changes nothing and the recorded schema version is left alone. **What the flag protects is the report of what happened.** Without `-b`, `sqlcmd` exits `0` after a refusal, so an installer script or CI step records a refused upgrade as a successful one and whatever runs next assumes a schema that is not there. If you are running the script by hand and reading its output, you will see the refusal without the flag.

> [!NOTE]
> Not all updates of the adapter will include database schema changes. Database upgrade scripts are only provided for adapter versions that include database schema changes. As such, when running database upgrade scripts, simply ensure to run them up until and including the script where the version number matches that of the adapter application OR the closest version below the application version.

##### Step 9: Verify Setup

Verify that the schema was created successfully:

```sql
USE [geotabadapterdb];
-- Verify schema version:
SELECT * FROM [dbo].[MiddlewareVersionInfo2];
```

The `MiddlewareVersionInfo2` query should return a row with the current database version (e.g., `5.3.0.0`).

#### PostgreSQL

##### Step 1: Create `geotabadapter_client` Login

Create a login/role named `geotabadapter_client` (first replacing `<Password>` with the desired password):

```sql
CREATE ROLE geotabadapter_client WITH
  LOGIN
  NOSUPERUSER
  INHERIT
  NOCREATEDB
  NOCREATEROLE
  NOREPLICATION
  PASSWORD '<Password>';
```

##### Step 2: Create Database

> [!NOTE]
> The `LC_COLLATE` and `LC_CTYPE` values are OS-dependent. On **Linux/macOS**, use `en_US.utf8`. On **Windows**, use `English_United States.1252` — the `en_US.utf8` locale is not available and will cause the `CREATE DATABASE` statement to fail. `TEMPLATE = template0` is what lets the statement choose a locale at all: copying any other template, PostgreSQL refuses an encoding or locale that differs from that template's.

```sql
CREATE DATABASE geotabadapterdb WITH
  OWNER = geotabadapter_client
  TEMPLATE = template0
  ENCODING = 'UTF8'
  LC_COLLATE = 'en_US.utf8'
  LC_CTYPE = 'en_US.utf8'
  TABLESPACE = pg_default
  CONNECTION LIMIT = -1
  IS_TEMPLATE = FALSE;
```

##### Step 3: Set Default Permissions

Connect to the newly-created **geotabadapterdb** database and execute the following statements. This will ensure that the `geotabadapter_client` user will have access to all of the relevant objects that get created in the future.

```sql
-- Grant full privileges on all future sequences to the role
ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT ALL ON SEQUENCES TO geotabadapter_client;
-- Grant execute privileges on all future functions to the role
ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT EXECUTE ON FUNCTIONS TO geotabadapter_client;
```

##### Step 4: Execute Partition Management Function Script

The **PG_0.0.0.1_spManagePartitions.sql** script creates the `spManagePartitions` function in the adapter database. (The `DBPartitionInfo2` table, in which the function records the initial partition parameters the first time it runs, is created by the schema script in Step 5; on SQL Server the partition management script creates it.) This function manages partitions dynamically based on the specified interval, creating partitions on a monthly, weekly, or daily basis as defined by the `PartitionInterval` parameter. It works in batches: one call creates at most 180 partitions, and returns `true` while more remain to be created and `false` once none do, so one call alone does not guarantee that every partition exists. Called until it returns `false`, as Step 6 shows, it creates partitions through until the end of the calendar month after the one in which it is executed. The adapter periodically executes this function during normal operation to ensure future partitions are created before any data needs to be added. Advanced users may wish to alter the partitioning scheme, in which case this function can be modified accordingly.

Execute the **PG_0.0.0.1_spManagePartitions.sql** script.

##### Step 5: Execute Database Schema Script(s)

Follow **one** of the two paths below depending on your scenario:

**Path A — New Installation:**

Execute the **PG_CumulativeSchemaCreation.sql** script. This will create all of the required tables, views, functions, and grants in the adapter database and bring it to the latest version. This is the recommended approach for new deployments as it eliminates the need to run the initial schema creation script followed by individual upgrade scripts.

From a command line, pass **`ON_ERROR_STOP=1`**:

```
psql -h <host> -p <port> -U <user> -d geotabadapterdb -v ON_ERROR_STOP=1 -f PG_CumulativeSchemaCreation.sql
```

> [!IMPORTANT]
> **Pass `ON_ERROR_STOP=1` whenever something other than a person reads the result.** By default `psql` reports an error and then carries straight on to the next statement, finishing with exit code `0` — so a script that failed halfway through leaves a partially created schema and still reports success. `ON_ERROR_STOP=1` makes `psql` stop at the first error and exit non-zero. This is the PostgreSQL equivalent of `-b` on `sqlcmd`.

> [!NOTE]
> When deploying future upgrades to the adapter, it will be necessary to run any applicable database upgrade scripts as described in Path B.

**Path B — Upgrading an Existing Installation:**

Such scripts are prefixed with **`PG_x.x.x.x_`** where **`x`** is a placeholder for the adapter version. For example, if there were database schema changes for a hypothetical version 3.1.0.0 of the adapter, the associated database upgrade script would be named `PG_3.1.0.0_<SomeDescription>.sql`.

Execute any available adapter database upgrade scripts in sequential order (based on the versions in the script file names) up until and including the script where the version number matches that of the adapter application.

From a command line, pass **`ON_ERROR_STOP=1`**:

```
psql -h <host> -p <port> -U <user> -d geotabadapterdb -v ON_ERROR_STOP=1 -f PG_<version>_<Description>.sql
```

> [!IMPORTANT]
> **Each upgrade script begins by checking that your database really is at the version that script upgrades from, and refuses to run if it is not.** The whole upgrade runs in one transaction, so a refused upgrade rolls back and changes nothing, and the recorded schema version is left alone. **The flag also protects the report of what happened.** Without `ON_ERROR_STOP=1`, `psql` reports the refusal and still exits `0`, so an installer script or CI step records a refused upgrade as a successful one and whatever runs next assumes a schema that is not there. If you are running the script by hand and reading its output, you will see the refusal without the flag. **With copies of the scripts from version 5.2.0.x or earlier, one client setting also needs the flag for the refusal itself to hold:** `ON_ERROR_ROLLBACK`, often set in a `.psqlrc` file. See [Upgrading an Existing Database](#upgrading-an-existing-database).

> [!NOTE]
> Not all updates of the adapter will include database schema changes. Database upgrade scripts are only provided for adapter versions that include database schema changes. As such, when running database upgrade scripts, simply ensure to run them up until and including the script where the version number matches that of the adapter application OR the closest version below the application version.

##### Step 6: Determine Data Collection Start Date and Execute spManagePartitions Function

> [!WARNING]
> Before proceeding with this step, it is important to determine the desired date from which Geotab data will be collected. Partitions will be created for feed data tables for each month, week, or day starting from that specified when executing the `spManagePartitions` function. **Once this function has been executed, there is no easy way to make changes, other than deleting and recreating the adapter database.** Geotab is unable to provide PostgreSQL support.

**MinDateTimeUTC:**

Determine the desired date from which Geotab data should be collected. This should correspond with the values specified for the **`FeedStartOption`** and **`FeedStartSpecificTimeUTC`** settings in the [Section 4.6 GeneralFeedSettings](#46-generalfeedsettings) section of `appsettings.json`.

**PartitionInterval:**

Determine the interval by which database tables should be partitioned. Partition interval options include: **`monthly`**, **`weekly`**, and **`daily`**. See [Choosing the Right Partition Interval](#36-automated-database-maintenance) for more information.

Once the `MinDateTimeUTC` and `PartitionInterval` values have been decided, execute the `spManagePartitions` function to partition the database by modifying the SQL below, replacing `<MinDateTimeUTC>` and `<PartitionInterval>` with the desired values. For example, to start collecting data from January 2022 and have the database partitioned on a monthly basis, the `WHILE` line would read: `WHILE public."spManagePartitions"('2022-01-01', 'monthly') LOOP`

```sql
DO $$
BEGIN
    WHILE public."spManagePartitions"('<MinDateTimeUTC>'::timestamp, '<PartitionInterval>') LOOP
        COMMIT;
    END LOOP;
END $$;
```

Each call of the function creates up to 180 partitions, in whole periods, starting with the oldest still missing, and returns `true` while more remain to be created; the loop calls it again until it returns `false`. The `COMMIT` after each call ends that call's transaction and releases the locks it took (see the warning below), so the partitions created up to that point stay even if a later call fails. If the loop stops with an error, correct the cause and run it again: it carries on from the partitions already created. The adapter also creates any partitions still missing when it starts, before it writes any data.

Run the `DO` block on its own, not inside an explicit transaction (`BEGIN` ... `COMMIT`): PostgreSQL refuses a `COMMIT` inside a `DO` block that runs in one. `psql` and pgAdmin's Query Tool, with their default auto-commit, run it as it should be run. If your client has auto-commit turned off, or cannot run the `DO` block, run `SELECT public."spManagePartitions"('<MinDateTimeUTC>'::timestamp, '<PartitionInterval>');` followed by `COMMIT;`, and repeat both until the function returns `false`. Never make several calls in one transaction: their locks add up until the transaction ends.

> [!WARNING]
> **PostgreSQL's lock table is shared by every database on the server, and its size is fixed when the server starts.** A transaction keeps each lock it takes until it ends. On PostgreSQL 13 to 17 the lock table holds `max_locks_per_transaction` × (`max_connections` + `autovacuum_max_workers` + 1 + `max_worker_processes` + `max_wal_senders` + `max_prepared_transactions`) entries: 7,808 with PostgreSQL's default settings (64 × 122). One call of `spManagePartitions` takes about 133 entries even when it creates nothing, about 7 more for each table it creates partitions in, about 9 to 10 for each partition it creates, and about 2 for each partition a table already has: the call also locks every existing partition of `DVIRLogs2` and `DVIRDefects2`, which the DVIR foreign keys refer to. A full batch of 180 takes about 2,000 entries plus that last part, which batching can't reduce: about 500 for five years of weekly partitions, but about 5,100 for seven years of daily ones. With the default settings, a call on a database with daily partitions over about seven years needs most of the lock table, and over about eight years more than it has: raise `max_locks_per_transaction`, or retire old partitions with the [partition retirement utility](docs/partition-retirement-utility.md). When the lock table is full, statements in any database on the server fail with `out of shared memory` (see [Section 5.5](#55-automated-database-maintenance-issues)). If another workload on the same server needs more room, raise `max_locks_per_transaction`; the change needs a server restart.

##### Step 7: Verify Database Partitions and Setup

Once the loop in Step 6 has finished (the function has returned `false`), verify that the database has been partitioned as expected. In pgAdmin, expand the `FaultData2` table and its **Partitions** item. Assuming a hypothetical current date of 2024-10-17 and a `MinDateTimeUTC` of `2022-01-01`, the following partitions should be listed:

- `FaultData2_202201`
- `FaultData2_202202`
- `FaultData2_202203`
- *(additional partitions for the months in-between)*
- `FaultData2_202410`
- `FaultData2_202411`

Note that a partition is created for the month after the current month. This is to ensure that the partition will exist before any data needs to be allocated to it. The adapter will periodically execute the `spManagePartitions` function during normal operation to ensure the creation of future partitions.

The following queries can be used for further validation:

```sql
-- Verify partition structure:
SELECT
    parent_table.relname AS parent_table,
    child_table.relname AS partition,
    pg_catalog.pg_get_expr(child_table.relpartbound, child_table.oid) AS partition_bound
FROM
    pg_inherits AS pi
JOIN
    pg_class AS parent_table
    ON pi.inhparent = parent_table.oid
JOIN
    pg_class AS child_table
    ON pi.inhrelid = child_table.oid
WHERE
    parent_table.relkind = 'p'
    AND child_table.relkind = 'r'
ORDER BY
    parent_table.relname, child_table.relname;

-- Verify schema version:
SELECT * FROM "MiddlewareVersionInfo2";
```

The `MiddlewareVersionInfo2` query should return a row with the current database version (e.g., `5.3.0.0`).

#### Upgrading an Existing Database

Over time, as changes are made to the adapter database schema, additional scripts are provided to facilitate upgrading an existing adapter database. These scripts are prefixed with the database type and version number:

- **SQL Server:** `MSSQL_x.x.x.x_<Description>.sql`
- **PostgreSQL:** `PG_x.x.x.x_<Description>.sql`

Execute any available upgrade scripts in **sequential order** (based on the versions in the script file names) up to and including the script where the version number matches that of the adapter application. Not all adapter versions include database schema changes — upgrade scripts are only provided for versions that include schema changes.

Run the upgrade scripts with an administrative login, as for the installation: on SQL Server a `sysadmin` or a member of `db_owner` in the adapter database (a login given rights one by one isn't enough: among other things, the 5.3.0.0 script creates the function `fnStatsForLevel1DBMaintenance`, which needs `CREATE FUNCTION`); on PostgreSQL a superuser.

From a command line:

```
sqlcmd -S <server> -U <login> -b -i MSSQL_<version>_<Description>.sql
psql -h <host> -p <port> -U <user> -d geotabadapterdb -v ON_ERROR_STOP=1 -f PG_<version>_<Description>.sql
```

> [!IMPORTANT]
> **Every upgrade script refuses to run against a database that is not at the version it upgrades from**, so running one out of sequence changes nothing and leaves the recorded schema version alone (on PostgreSQL, see the warning below for the one exception). **`-b` and `ON_ERROR_STOP=1` are what make that refusal visible to a machine.** Without them both clients exit `0` after a refusal, so an installer or CI step that chains these scripts together records the refusal as a success and runs the next script against a database that was never upgraded. Pass them whenever something other than a person reads the result.

> [!WARNING]
> **On PostgreSQL, `ON_ERROR_ROLLBACK` without `ON_ERROR_STOP=1` turns a refusal into a partial upgrade, unless the script guards against it.** With `ON_ERROR_ROLLBACK=on`, often set in a `.psqlrc` file, `psql` rolls back only the statement that failed and carries on with the next, as does any client that rolls back only the failing statement. A refusal is then skipped: the rest of the script runs, records its version, and commits, and `psql` exits `0`. Run that way, a script from version 5.2.0.x or earlier has, for example, put an older `spManagePartitions` back on a newer database, recorded version 5.2.0.0 on a 5.0.0.0 database that never had the 5.1.0.0 tables, and, for the Geotab DIG Adapter, deleted every row of its failure tables.
>
> - **From this release on, every PostgreSQL upgrade script guards its refusals,** the older ones included. Run that way, a refused script prints its refusal, then fails at `COMMIT` with the guard's message, and commits nothing. The message is *"This upgrade was refused, but the client carried on ... Nothing has been committed. ..."* from the scripts before 5.3.0.0, and *"This upgrade was not completed: a step failed, but the client carried on ... Nothing has been committed. ..."* from the 5.3.0.0 script. **Use this release's copies of the scripts**, not copies kept from an earlier download, which don't have the guard.
> - **The guard covers the refusals only** (and, in the 5.3.0.0 script, the checks of the changes that matter most). Under `ON_ERROR_ROLLBACK`, any other statement that fails is still skipped, and the rest of the script, its version included, is committed without it. So run every PostgreSQL script with `-v ON_ERROR_STOP=1`, which stops at the first error whatever `ON_ERROR_ROLLBACK` is set to.
> - **If an upgrade already ran with `ON_ERROR_ROLLBACK` and printed an error, but not the guard's message,** the database may hold part of an upgrade. Restore the backup taken before the upgrade, and run the scripts again with `-v ON_ERROR_STOP=1`. If the script was run whole, as `psql -f` runs it, and printed the guard's message at its `COMMIT`, nothing was committed: fix the cause of the first error and run the script again.
> - **Run each script whole**, as `psql -f` does. Run statement by statement or in pieces, a script fails at the guard, and without `ON_ERROR_STOP=1` the statements after it may still be committed one by one.

> [!NOTE]
> If setting up a brand new adapter database, use the cumulative script (`MSSQL_CumulativeSchemaCreation.sql` / `PG_CumulativeSchemaCreation.sql`) instead of running the initial schema creation script followed by each upgrade script individually. The cumulative script brings an empty database to the latest version in a single step. When deploying future upgrades, run only the applicable upgrade scripts.

---

## 8. Best Practices for Querying the Adapter Database

This section includes information that is important when using the adapter database — including best practices that may be applicable in certain scenarios.

### 8.1 Future-Proofing Queries Against Changes to Diagnostic Ids

Occasionally, Diagnostic Ids change in MyGeotab via the assignment of KnownIds by Geotab. For example, the Diagnostic named "Generic Adblue / diesel exhaust fluid (DEF) tank level" originally had a GeotabId of `aCDbCr55QuUu2GhWCSN0CkQ`, which was later replaced with a KnownId of `DiagnosticGenericAdblueTankLevelId`.

This kind of change poses a problem for queries that filter on a specific GeotabId:

- A query using the **old** GeotabId (`aCDbCr55QuUu2GhWCSN0CkQ`) will return historical data but will miss any data written after the KnownId was assigned.
- A query using the **new** GeotabId (`DiagnosticGenericAdblueTankLevelId`) will return data from the point of assignment onward but will miss historical data recorded under the old Id.

The adapter database solves this problem through the **DiagnosticIds2** and **Diagnostics2** tables. Every Diagnostic has an underlying GUID that does not change when a KnownId is assigned. This GUID is stored in the `GeotabGUIDString` column of the `DiagnosticIds2` table. When a KnownId is assigned, a new row is inserted into `DiagnosticIds2` with the new GeotabId but the same `GeotabGUIDString` as the original. The `DiagnosticIds2` table therefore contains one record for each unique combination of `GeotabGUIDString` and `GeotabId`.

The feed data tables (`StatusData2` and `FaultData2`) link to `DiagnosticIds2` via the `DiagnosticId` column, which references `DiagnosticIds2.id`.

By using a self-join on `DiagnosticIds2` via `GeotabGUIDString`, queries can retrieve all data for a given Diagnostic regardless of which GeotabId was in effect at the time the data was recorded. The following CTE pattern demonstrates this approach:

**SQL Server:**

```sql
WITH RelatedDiagnosticIds AS (
    SELECT did2.id
    FROM DiagnosticIds2 did1
    JOIN DiagnosticIds2 did2
        ON did1.GeotabGUIDString = did2.GeotabGUIDString
    WHERE did1.GeotabId = N'aCDbCr55QuUu2GhWCSN0CkQ'
)
SELECT sd.*
FROM StatusData2 sd WITH (NOLOCK)
JOIN RelatedDiagnosticIds rdid
    ON sd.DiagnosticId = rdid.id
ORDER BY sd.DateTime;
```

**PostgreSQL:**

```sql
WITH "RelatedDiagnosticIds" AS (
    SELECT did2."id"
    FROM public."DiagnosticIds2" did1
    JOIN public."DiagnosticIds2" did2
        ON did1."GeotabGUIDString" = did2."GeotabGUIDString"
    WHERE did1."GeotabId" = 'aCDbCr55QuUu2GhWCSN0CkQ'
)
SELECT sd.*
FROM public."StatusData2" sd
JOIN "RelatedDiagnosticIds" rdid
    ON sd."DiagnosticId" = rdid."id"
ORDER BY sd."DateTime";
```

Both queries return the same results regardless of whether the old or new GeotabId is used in the `WHERE` clause. Note that the `NOLOCK` hint is applied only to the insert-only feed data table (`StatusData2`), not to reference tables. See [Section 8.2 Using NOLOCK and READ UNCOMMITTED (SQL Server)](#82-using-nolock-and-read-uncommitted-sql-server) for guidance on NOLOCK usage.

### 8.2 Using NOLOCK and READ UNCOMMITTED (SQL Server)

> [!NOTE]
> This section applies only to SQL Server. PostgreSQL uses a multi-version concurrency control (MVCC) model that does not exhibit the same locking behavior.

The adapter is constantly writing to feed data tables (e.g., `LogRecords2`, `StatusData2`, `FaultData2`, `Trips2`), inserting new records and, in some tables, updating existing ones. Under SQL Server's default isolation level, these ongoing writes acquire locks that can slow down `SELECT` queries running against the same tables.

The insert-only feed data tables are `AuditLogs2`, `BinaryData2`, `EntityMetadata2`, `FaultData2`, `LogRecords2` and `StatusData2`: the adapter adds rows to them and never updates or deletes them. The other feed data tables, including `Trips2`, are written through a staging table and a merge procedure (see [Staging Tables](SCHEMA_REFERENCE.md#staging-tables)): when MyGeotab changes a record the adapter has already written, the merge updates the existing row, or deletes it and inserts the new version. A trip deleted in MyGeotab, for example, stays in `Trips2` with its `DeletedDateTime` set (see [Identifying Deleted/Invalidated Trips](#identifying-deletedinvalidated-trips)).

The `NOLOCK` table hint can be used in `SELECT` queries on the **insert-only feed data tables** to avoid waiting for these locks:

```sql
SELECT * FROM StatusData2 WITH (NOLOCK) WHERE ...
```

> [!WARNING]
> Only use `NOLOCK` on the insert-only feed data tables. Do **not** use it on tables whose rows are updated: reference data tables (e.g., `Devices2`, `Diagnostics2`, `Groups2`), which are periodically updated by cache processors; enhanced data tables (`FaultDataLocations2`, `StatusDataLocations2`), which the location services update; and feed data tables written through a merge procedure (e.g., `Trips2`). Dirty reads against these tables could return inconsistent or partially-updated data, or miss or repeat a row that a merge deletes and re-inserts. (The monitoring queries in this documentation, such as those in [Section 3.7](#37-monitoring), use `NOLOCK` deliberately: an approximate answer is acceptable there.)

Since the adapter only inserts rows into the insert-only feed data tables, the risk of dirty-read anomalies is minimal. A `NOLOCK` read can still return rows that have been inserted but not yet committed, and if the adapter's write fails, those rows are rolled back. If your own processes delete rows from these tables (a retention job, for example), a `NOLOCK` read can also see those deletes in progress. As with any `NOLOCK` scan, a row can also occasionally be read twice or skipped while it moves to another page, for example when concurrent inserts split a page or Level 2 database maintenance reorganizes an index.

Similarly, a stored procedure that selects data for downstream processing and reads only the insert-only feed data tables can begin with `SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED` to achieve the same effect across all of its queries. The setting applies to every table the procedure reads until it returns, so do not use it in a procedure that also reads a table whose rows are updated (see the warning above), for example one that joins `StatusData2` to `Devices2` or `Trips2`. Use `WITH (NOLOCK)` on the insert-only tables in such a query instead.

### 8.3 Leveraging System Tables and Catalogs

Querying system tables (SQL Server) or catalogs (PostgreSQL) is a low-impact, high-performance way to obtain metadata such as record counts without querying the actual data tables.

Benefits of this approach:

- **No full table scans** — record counts are maintained by the database engine and can be read directly from metadata.
- **No contention** with concurrent writes by the adapter.
- **Works well for partitioned tables** — partition-level row counts are aggregated automatically.

The one drawback is that the counts are approximate rather than exact. However, in a high-throughput system where data is constantly being inserted, even a `COUNT(*)` result is immediately outdated by the time it is returned. The approximate counts from system metadata are therefore fit for purpose in most scenarios.

**SQL Server:**

```sql
/* Check counts */
--EXEC sp_updatestats;
SELECT t.name AS TableName,
    SUM(p.rows) AS RecordCount
FROM sys.tables t
JOIN sys.partitions p ON t.object_id = p.object_id
WHERE t.type = 'U' -- User tables only
    AND p.index_id IN (0, 1) -- 0 = heap, 1 = clustered index
GROUP BY t.name
ORDER BY t.name;
```

**PostgreSQL:**

```sql
/* Check counts */
--ANALYZE;
WITH partitioned_tables AS (
    SELECT part.relname AS parent_table,
        child.relname AS partition_table
    FROM pg_partitioned_table p
    JOIN pg_class part ON p.partrelid = part.oid
    JOIN pg_inherits i ON part.oid = i.inhparent
    JOIN pg_class child ON i.inhrelid = child.oid
    WHERE part.relname NOT LIKE 'pg_%'
        AND part.relname NOT LIKE 'sql_%'
        AND child.relname NOT LIKE 'pg_%'
        AND child.relname NOT LIKE 'sql_%'
),
table_counts AS (
    SELECT relname AS table_name,
        coalesce(SUM(n_live_tup), 0) AS record_count
    FROM pg_stat_all_tables
    WHERE relname NOT LIKE 'pg_%'
        AND relname NOT LIKE 'sql_%'
    GROUP BY relname
)
SELECT
    CASE
        WHEN pt.parent_table IS NOT NULL THEN pt.parent_table
        ELSE tc.table_name
    END AS TableName,
    SUM(tc.record_count) AS RecordCount
FROM table_counts tc
LEFT JOIN partitioned_tables pt ON tc.table_name = pt.partition_table
GROUP BY TableName
ORDER BY TableName;
```

### 8.4 Incorporating DateTime Ranges for Partition Pruning

The adapter database uses table partitioning (by month, week, or day) on high-volume feed data tables. Queries against these tables should incorporate `DateTime` range filters to leverage partition pruning.

Without a `DateTime` range, the database engine must scan **all** partitions, which can mean traversing billions of records across months or years of data. With an appropriate `DateTime` range, only the partitions that overlap the specified time window are scanned, resulting in dramatically faster query execution.

**SQL Server:**

```sql
SELECT * FROM dbo.LogRecords2
WHERE DateTime >= '2025-01-01 00:00:00'
  AND DateTime < '2025-02-01 00:00:00';
```

**PostgreSQL:**

```sql
SELECT * FROM public."LogRecords2"
WHERE "DateTime" >= '2025-01-01 00:00:00'
  AND "DateTime" < '2025-02-01 00:00:00';
```

> [!TIP]
> Always use `>=` for the start and `<` for the end of DateTime ranges rather than `BETWEEN`. This avoids ambiguity at partition boundaries and ensures each record falls into exactly one partition's range.

### 8.5 Avoiding Unnecessary Transactions

> [!WARNING]
> Use caution when determining scenarios in which database transactions can be avoided as described in this section. Forego transactions only if no data integrity issues can arise as a result of doing so.

Database transactions place locks on tables and/or rows which can cause the overall system to slow down since other processes that need to read or write data must wait for the locks to be released before proceeding. The MyGeotab API Adapter itself avoids using transactions when they are not necessary — for example, when persisting updates to records in the location tables (FaultDataLocations2 / StatusDataLocations2), transactions are not used because any records that don't get updated will simply be reprocessed on the next iteration of the service with no risk of data corruption.

When designing processes that interact with the adapter database, careful thought can be put into this idea and transactions can be avoided where it is determined that doing so would not cause any data integrity issues. This can result in better overall system performance.

### 8.6 AI-Assisted SQL Generation

The MyGeotab API Adapter documentation is designed to support AI-assisted SQL generation. When using an LLM (Large Language Model) or AI coding assistant to generate queries against the adapter database, provide the following files as context for best results:

| File | Purpose |
|------|---------|
| [`SCHEMA_REFERENCE.md`](SCHEMA_REFERENCE.md) | Complete table and column definitions, data types, relationships, and ERD — designed specifically for AI consumption |
| This README — [Section 8](#8-best-practices-for-querying-the-adapter-database) | Query patterns, indexing strategy, date filtering, and performance guidance |
| This README — [Section 9](#9-query-examples) | Concrete SQL examples for both SQL Server and PostgreSQL covering common use cases |

> [!TIP]
> Always tell the LLM which database engine you are using (PostgreSQL or SQL Server), as JSON handling, identifier quoting, and pagination syntax differ significantly between the two.

#### Key Concepts Covered in the Documentation

The documentation provided above covers the following important concepts. These can be used to verify the accuracy of generated queries:

- **Join on `id` columns, not `GeotabId`.** The `id` column is the adapter database's primary key and is used in all foreign key relationships. `GeotabId` is the original identifier from MyGeotab and should not be used for joins between adapter database tables.
- **Use half-open intervals for date ranges:** `WHERE DateTime >= '2025-01-01' AND DateTime < '2025-02-01'` (not `BETWEEN` or `<=`). This avoids boundary issues and leverages partition pruning.
- **JSON column syntax differs between engines.** SQL Server uses `CROSS APPLY OPENJSON(...)`, while PostgreSQL uses `jsonb_array_elements(...)` with lateral joins.
- **Check for soft deletes.** Some tables have an `EntityStatus` column; active records typically have `EntityStatus = 1`, and records deleted in MyGeotab typically have `EntityStatus = 0`. `Trips2`, the only table with a `DeletedDateTime` column, marks a deleted trip with a non-null `DeletedDateTime`. From version 5.3.0.0 it also sets `EntityStatus = 0` on a deleted trip, but a trip deleted before the upgrade keeps `EntityStatus = 1` until MyGeotab sends it again, so filter `Trips2` on `DeletedDateTime IS NULL` to exclude every deleted trip.
- **Duration values are stored in ticks.** A tick is 100 nanoseconds. There are 10,000,000 ticks in a second. Convert to seconds using `DrivingTicks / 10000000.0` or use appropriate TimeSpan methods in application code.

#### Example Prompt

> I have a MyGeotab API Adapter database on **PostgreSQL**. Using the SCHEMA_REFERENCE.md in this repository for table and column definitions, write a query that returns all completed trips for January 2025 with device name, driver name, distance, and driving duration in minutes. Only include devices in the "Vehicle" group. Use half-open date intervals and join on id columns, not GeotabId.

---

## 9. Query Examples

> [!NOTE]
> To avoid accidental execution of costly queries, the sample queries in the following sections are generally limited to 100 records using `OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY` for SQL Server or `LIMIT 100` for PostgreSQL. Additionally, commented-out DateTime ranges have been included as a reminder to take advantage of [partition pruning](#84-incorporating-datetime-ranges-for-partition-pruning) where possible. These queries can be modified as needed, for example, by adding conditions to the WHERE clauses to filter by Users, Devices/Vehicles, Diagnostics, etc.

### 9.1 BinaryData Queries

#### Get BinaryData with Device Details for Target Groups and Time Period

The following query returns BinaryData along with associated Device detail for January of 2025 for devices that belong to the "Vehicle" and "Diesel" groups (limited to the first 100 records).

**SQL Server:**

```sql
WITH FilteredDevices AS (
    SELECT DISTINCT
        d.id AS DeviceId 
    FROM dbo.Devices2 d
    CROSS APPLY OPENJSON(d.Groups) WITH (id nvarchar(max)) AS item
    JOIN dbo.Groups2 g
        ON item.id = g.GeotabId
    WHERE g.Name IN ('Vehicle', 'Diesel')
),
FilteredBinaryData AS (
    SELECT 
        b.id, b.GeotabId, b.BinaryType, b.ControllerId, b.Data, 
        b.DateTime, b.DeviceId AS BinaryDataDeviceId, b.Version, 
        b.RecordCreationTimeUtc
    FROM dbo.BinaryData2 b
    INNER JOIN FilteredDevices fd
        ON b.DeviceId = fd.DeviceId
    WHERE b.DateTime >= '2025-01-01 00:00:00' 
        AND b.DateTime < '2025-02-01 00:00:00'
    ORDER BY b.DateTime
    OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY	  
)
SELECT fb.*,
    dv.id AS DeviceId, dv.GeotabId AS DeviceGeotabId, dv.DeviceType, 
    dv.Name AS DeviceName, dv.SerialNumber AS DeviceSerialNumber, 
    dv.VIN AS DeviceVin
FROM FilteredBinaryData fb
LEFT JOIN dbo.Devices2 dv 
    ON fb.BinaryDataDeviceId = dv.id 
ORDER BY fb.DateTime;
```

**PostgreSQL:**

```sql
SELECT 
    fb.*,
    dv."id" AS "DeviceId", 
    dv."GeotabId" AS "DeviceGeotabId", 
    dv."DeviceType", 
    dv."Name" AS "DeviceName", 
    dv."SerialNumber", 
    dv."VIN" AS "DeviceVin"
FROM (
    SELECT 
        b."id", b."GeotabId", b."BinaryType", b."ControllerId", b."Data", 
        b."DateTime", b."DeviceId" AS "BinaryDataDeviceId", b."Version", 
        b."RecordCreationTimeUtc"
    FROM public."BinaryData2" b
    WHERE b."DateTime" >= '2025-02-01 00:00:00' 
      AND b."DateTime" < '2025-03-01 00:00:00'
      AND EXISTS (
            SELECT 1
            FROM public."Devices2" d,
               LATERAL jsonb_array_elements(d."Groups"::jsonb) AS item,
               public."Groups2" g
            WHERE d."id" = b."DeviceId"
            AND item->>'id' = g."GeotabId"
            AND g."Name" IN ('Vehicle', 'Diesel')
      )
    ORDER BY b."DateTime"
    LIMIT 100
) fb
LEFT JOIN public."Devices2" dv 
    ON fb."BinaryDataDeviceId" = dv."id" 
ORDER BY fb."DateTime";
```

### 9.2 DeviceStatusInfo Queries

#### Get DeviceStatusInfo with Device and Driver Details for Target Groups

The following query returns DeviceStatusInfo along with associated Device and Driver detail for devices that belong to the "Vehicle" and "Diesel" groups (limited to the first 100 records).

**SQL Server:**

```sql
WITH FilteredDevices AS (
    SELECT DISTINCT
        d.id AS DeviceId 
    FROM dbo.Devices2 d
    CROSS APPLY OPENJSON(d.Groups) WITH (id nvarchar(max)) AS item
    JOIN dbo.Groups2 g
        ON item.id = g.GeotabId
    WHERE g.Name IN ('Vehicle', 'Diesel')
),
FilteredDeviceStatusInfos AS (
    SELECT 
        dsi.id, dsi.GeotabId, dsi.CurrentStateDuration, dsi.DateTime, 
        dsi.DeviceId AS DeviceStatusInfoDeviceId, dsi.DriverId AS DeviceStatusInfoDriverId, 
        dsi.IsDeviceCommunicating, dsi.IsDriving, dsi.IsHistoricLastDriver,
        dsi.Latitude, dsi.Longitude, dsi.Speed, dsi.RecordLastChangedUtc
    FROM dbo.DeviceStatusInfo2 dsi 
    INNER JOIN FilteredDevices fd
        ON dsi.DeviceId = fd.DeviceId 
    ORDER BY dsi.DateTime
    OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY	 
)
SELECT fdsi.*,
    dv.id AS DeviceId, dv.GeotabId AS DeviceGeotabId, dv.DeviceType, 
    dv.Name AS DeviceName, dv.SerialNumber AS DeviceSerialNumber, dv.VIN AS DeviceVin,
    u.GeotabId AS DriverGeotabId, u.FirstName AS DriverFirstName,
    u.LastName AS DriverLastName, u.Name AS DriverName
FROM FilteredDeviceStatusInfos fdsi
LEFT JOIN dbo.Devices2 dv 
    ON fdsi.DeviceStatusInfoDeviceId = dv.id
LEFT JOIN dbo.Users2 u
    ON fdsi.DeviceStatusInfoDriverId = u.id
ORDER BY fdsi.DateTime;
```

**PostgreSQL:**

```sql
SELECT
    fdsi.*,
    dv."id" AS "DeviceId",
    dv."GeotabId" AS "DeviceGeotabId",
    dv."DeviceType",
    dv."Name" AS "DeviceName",
    dv."SerialNumber",
    dv."VIN" AS "DeviceVin",
    u."GeotabId" AS "DriverGeotabId",
    u."FirstName" AS "DriverFirstName",
    u."LastName" AS "DriverLastName",
    u."Name" AS "DriverName"
FROM (
    SELECT
        dsi."id", dsi."GeotabId", dsi."CurrentStateDuration", dsi."DateTime", 
        dsi."DeviceId" AS "DeviceStatusInfoDeviceId", dsi."DriverId" AS "DeviceStatusInfoDriverId", 
        dsi."IsDeviceCommunicating", dsi."IsDriving", dsi."IsHistoricLastDriver",
        dsi."Latitude", dsi."Longitude", dsi."Speed", dsi."RecordLastChangedUtc"
    FROM public."DeviceStatusInfo2" dsi
    WHERE EXISTS (
            SELECT 1
            FROM public."Devices2" d,
                LATERAL jsonb_array_elements(d."Groups"::jsonb) AS item,
                public."Groups2" g
            WHERE d."id" = dsi."DeviceId"
            AND item->>'id' = g."GeotabId"
            AND g."Name" IN ('Vehicle', 'Diesel')
      )
    ORDER BY dsi."DateTime"
    LIMIT 100
) fdsi
LEFT JOIN public."Devices2" dv
  ON fdsi."DeviceStatusInfoDeviceId" = dv."id"
LEFT JOIN public."Users2" u
  ON fdsi."DeviceStatusInfoDriverId" = u."id"
ORDER BY fdsi."DateTime";
```

### 9.3 DriverChange Queries

#### Get DriverChanges with Device and Driver Details for Target Groups and Time Period

The following query returns DriverChanges along with associated Device and Driver detail for January of 2025 for devices that belong to the "Vehicle" and "Diesel" groups (limited to the first 100 records).

**SQL Server:**

```sql
WITH FilteredDevices AS (
    SELECT DISTINCT
        d.id AS DeviceId 
    FROM dbo.Devices2 d
    CROSS APPLY OPENJSON(d.Groups) WITH (id nvarchar(max)) AS item
    JOIN dbo.Groups2 g
        ON item.id = g.GeotabId
    WHERE g.Name IN ('Vehicle', 'Diesel')
),
FilteredDriverChanges AS (
    SELECT 
        dc.id, dc.GeotabId, dc.DateTime, dc.DeviceId AS DriverChangeDeviceId, 
        dc.DriverId AS DriverChangeDriverId, dc.Type, dc.Version, dc.RecordLastChangedUtc
    FROM dbo.DriverChanges2 dc 
    INNER JOIN FilteredDevices fd
        ON dc.DeviceId = fd.DeviceId 
    WHERE dc.DateTime >= '2025-01-01 00:00:00' 
        AND dc.DateTime < '2025-02-01 00:00:00'
    ORDER BY dc.DateTime
    OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY	 
)
SELECT fdc.*,
    dv.id AS DeviceId, dv.GeotabId AS DeviceGeotabId, dv.DeviceType, 
    dv.Name AS DeviceName, dv.SerialNumber AS DeviceSerialNumber, dv.VIN AS DeviceVin,
    u.GeotabId AS DriverGeotabId, u.FirstName AS DriverFirstName,
    u.LastName AS DriverLastName, u.Name AS DriverName
FROM FilteredDriverChanges fdc
LEFT JOIN dbo.Devices2 dv 
    ON fdc.DriverChangeDeviceId = dv.id
LEFT JOIN dbo.Users2 u
    ON fdc.DriverChangeDriverId = u.id
ORDER BY fdc.DateTime;
```

**PostgreSQL:**

```sql
SELECT
    fe.*,
    dv."id" AS "DeviceId",
    dv."GeotabId" AS "DeviceGeotabId",
    dv."DeviceType",
    dv."Name" AS "DeviceName",
    dv."SerialNumber",
    dv."VIN" AS "DeviceVin",
    u."GeotabId" AS "DriverGeotabId",
    u."FirstName" AS "DriverFirstName",
    u."LastName" AS "DriverLastName",
    u."Name" AS "DriverName"
FROM (
    SELECT
        dc."id", dc."GeotabId", dc."DateTime", dc."DeviceId" AS "DriverChangeDeviceId", 
        dc."DriverId" AS "DriverChangeDriverId", dc."Type", dc."Version", dc."RecordLastChangedUtc"
    FROM public."DriverChanges2" dc
    WHERE dc."DateTime" >= '2025-01-01 00:00:00'
      AND dc."DateTime" < '2025-02-01 00:00:00'
      AND EXISTS (
            SELECT 1
            FROM public."Devices2" d,
                LATERAL jsonb_array_elements(d."Groups"::jsonb) AS item,
                public."Groups2" g
            WHERE d."id" = dc."DeviceId"
            AND item->>'id' = g."GeotabId"
            AND g."Name" IN ('Vehicle', 'Diesel')
      )
    ORDER BY dc."DateTime"
    LIMIT 100
) fe
LEFT JOIN public."Devices2" dv
  ON fe."DriverChangeDeviceId" = dv."id"
LEFT JOIN public."Users2" u
  ON fe."DriverChangeDriverId" = u."id"
ORDER BY fe."DateTime";
```

### 9.4 DutyStatusAvailability Queries

This section demonstrates queries involving DutyStatusAvailability records in the [DutyStatusAvailabilities2](SCHEMA_REFERENCE.md#dutystatusavailabilities2) table.

#### The Pseudo Data Feed for DutyStatusAvailability

The MyGeotab API's `GetFeed` method does not support the DutyStatusAvailability entity type. Results for DutyStatusAvailability `Get` requests are calculated dynamically, resulting in longer response times than are typical for pre-calculated data. It is also necessary to retrieve DutyStatusAvailability on a per-driver basis using batched `Get` requests wrapped in `MultiCall` requests, in order to support larger fleets where the number of requests required to cover all drivers could not be made in a single `MultiCall` request. The result of the combination of these factors is that it can take some time for DutyStatusAvailability to be retrieved for all drivers in a fleet.

#### Maintaining Currency of Values Via Time Offsets

> [!WARNING]
> Duration values in the DutyStatusAvailabilities2 table are inaccurate (out-of-date). The amount of inaccuracy can be defined as the duration between the value of the `RecordLastChangedUtc` field and the current time, in Coordinated Universal Time (UTC). This offset must be subtracted from the duration values in order to improve currency of the data upon consumption.

As a result of the pseudo data feed and inherent time required to update DutyStatusAvailability records for all drivers, by the time the last driver's record is being updated, minutes may have elapsed since the first driver's record was updated. The amount of time elapsed since a record was last updated will depend on a number of factors — particularly the number of drivers in the fleet.

#### Determining How Much Driving and On-Duty Time a Driver Has Left in the Day

The following is an extract from an example record in the DutyStatusAvailabilities2 table. For this scenario, the objective is to determine how much driving and on-duty time a particular driver has remaining in the day, with an assumed current UTC time of **2025-07-29 13:32:10**:

| Column | Value |
|--------|-------|
| `DrivingTicks` | 452166240000 |
| `DutyTicks` | 454808390000 |
| `RecordLastChangedUtc` | 2025-07-29 13:29:10 |

| Step | Detail |
|------|--------|
| 1 | **Convert ticks to durations:** A tick is 100 nanoseconds. There are 10,000,000 ticks in a second. `DrivingTicks` = 452166240000 = **12:33:36.624**. `DutyTicks` = 454808390000 = **12:38:00.839**. |
| 2 | **Calculate elapsed time since record update:** `RecordLastChangedUtc` = 2025-07-29 13:29:10. Current UTC = 2025-07-29 13:32:10. Elapsed = **00:03:00**. |
| 3 | **Subtract the offset:** Driving = 12:33:36.624 - 00:03:00 = **12:30:36.624**. Duty = 12:38:00.839 - 00:03:00 = **12:35:00.839**. |

The driver has approximately twelve hours and thirty minutes of driving time and twelve hours and thirty-five minutes of on-duty time remaining.

> [!WARNING]
> Even if time offsets are calculated as noted above, availability values may occasionally still be inaccurate due to driver status changes that may occur between successive updates.

### 9.5 DVIRLog Queries

#### Get DVIRLogs with Device, Driver, CertifiedByUser and RepairedByUser Details for Target Groups and Time Period

The following query returns DVIRLogs along with associated Device, Driver, CertifiedByUser and RepairedByUser detail for January of 2025 for devices that belong to the "Vehicle" and "Diesel" groups (limited to the first 100 records).

**SQL Server:**

```sql
WITH FilteredDevices AS (
    SELECT DISTINCT
        d.id AS DeviceId 
    FROM dbo.Devices2 d
    CROSS APPLY OPENJSON(d.Groups) WITH (id nvarchar(max)) AS item
    JOIN dbo.Groups2 g
        ON item.id = g.GeotabId
    WHERE g.Name IN ('Vehicle', 'Diesel')
),
FilteredDVIRLogs AS (
    SELECT 
        dl.id, dl.GeotabId, dl.AuthorityAddress, dl.AuthorityName, 
        dl.CertifiedByUserId, dl.CertifiedDate, dl.CertifyRemark,
        dl.DateTime, dl.DeviceId AS DVIRLogDeviceId,
        dl.DriverId AS DVIRLogDriverId, dl.DriverRemark, dl.DurationTicks,
        dl.EngineHours AS EngineHoursInSeconds, dl.IsSafeToOperate,
        dl.LoadHeight AS LoadHeightMeters, 
        dl.LoadWidth AS LoadWidthMeters, dl.LocationLatitude,
        dl.LocationLongitude, dl.LogType, dl.Odometer AS OdometerMeters,
        dl.RepairDate, dl.RepairedByUserId, dl.RepairRemark, dl.Version,
        dl.RecordLastChangedUtc
    FROM dbo.DVIRLogs2 dl 
    INNER JOIN FilteredDevices fd
        ON dl.DeviceId = fd.DeviceId 
    WHERE dl.DateTime >= '2025-01-01 00:00:00' 
        AND dl.DateTime < '2025-02-01 00:00:00'
    ORDER BY dl.DateTime
    OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY	 
)
SELECT fdl.*,
    dv.id AS DeviceId, dv.GeotabId AS DeviceGeotabId, dv.DeviceType, 
    dv.Name AS DeviceName, dv.SerialNumber AS DeviceSerialNumber, 
    dv.VIN AS DeviceVin,
    ud.GeotabId AS DriverGeotabId, ud.FirstName AS DriverFirstName,
    ud.LastName AS DriverLastName, ud.Name AS DriverName,
    uc.GeotabId AS CertifiedByUserGeotabId, 
    uc.FirstName AS CertifiedByUserFirstName,
    uc.LastName AS CertifiedByUserLastName, 
    uc.Name AS CertifiedByUserName,
    ur.GeotabId AS RepairedByUserGeotabId, 
    ur.FirstName AS RepairedByUserFirstName,
    ur.LastName AS RepairedByUserLastName, 
    ur.Name AS RepairedByUserName
FROM FilteredDVIRLogs fdl
LEFT JOIN dbo.Devices2 dv 
    ON fdl.DVIRLogDeviceId = dv.id
LEFT JOIN dbo.Users2 ud
    ON fdl.DVIRLogDriverId = ud.id
LEFT JOIN dbo.Users2 uc
    ON fdl.CertifiedByUserId = uc.id
LEFT JOIN dbo.Users2 ur
    ON fdl.RepairedByUserId = ur.id		
ORDER BY fdl.DateTime;
```

**PostgreSQL:**

```sql
SELECT
    fdl.*,
    dv."id" AS "DeviceId",
    dv."GeotabId" AS "DeviceGeotabId",
    dv."DeviceType",
    dv."Name" AS "DeviceName",
    dv."SerialNumber" AS "DeviceSerialNumber",
    dv."VIN" AS "DeviceVin",
    ud."GeotabId" AS "DriverGeotabId",
    ud."FirstName" AS "DriverFirstName",
    ud."LastName" AS "DriverLastName",
    ud."Name" AS "DriverName",
    uc."GeotabId" AS "CertifiedByUserGeotabId",
    uc."FirstName" AS "CertifiedByUserFirstName",
    uc."LastName" AS "CertifiedByUserLastName",
    uc."Name" AS "CertifiedByUserName",
    ur."GeotabId" AS "RepairedByUserGeotabId",
    ur."FirstName" AS "RepairedByUserFirstName",
    ur."LastName" AS "RepairedByUserLastName",
    ur."Name" AS "RepairedByUserName"
FROM (
    SELECT
        dl."id", dl."GeotabId", dl."AuthorityAddress", dl."AuthorityName",
        dl."CertifiedByUserId", dl."CertifiedDate", dl."CertifyRemark",
        dl."DateTime", dl."DeviceId" AS "DVIRLogDeviceId",
        dl."DriverId" AS "DVIRLogDriverId", dl."DriverRemark",
        dl."DurationTicks", dl."EngineHours" AS "EngineHoursInSeconds",
        dl."IsSafeToOperate", dl."LoadHeight" AS "LoadHeightMeters",
        dl."LoadWidth" AS "LoadWidthMeters", dl."LocationLatitude",
        dl."LocationLongitude", dl."LogType",
        dl."Odometer" AS "OdometerMeters", dl."RepairDate",
        dl."RepairedByUserId", dl."RepairRemark", dl."Version",
        dl."RecordLastChangedUtc"
    FROM public."DVIRLogs2" dl
    WHERE
        dl."DateTime" >= '2025-01-01 00:00:00'
        AND dl."DateTime" < '2025-02-01 00:00:00'
        AND EXISTS (
            SELECT 1
            FROM public."Devices2" d,
                LATERAL jsonb_array_elements(d."Groups"::jsonb) AS item,
                public."Groups2" g
            WHERE d."id" = dl."DeviceId"
                AND item->> 'id' = g."GeotabId"
                AND g."Name" IN ('Vehicle', 'Diesel')
        )
    ORDER BY dl."DateTime"
    LIMIT 100
) fdl
LEFT JOIN public."Devices2" dv 
    ON fdl."DVIRLogDeviceId" = dv."id"
LEFT JOIN public."Users2" ud 
    ON fdl."DVIRLogDriverId" = ud."id"
LEFT JOIN public."Users2" uc 
    ON fdl."CertifiedByUserId" = uc."id"
LEFT JOIN public."Users2" ur 
    ON fdl."RepairedByUserId" = ur."id"
ORDER BY fdl."DateTime";
```

#### Get DVIRDefects Associated with a DVIRLog

The following query returns all DVIRDefects associated with the DVIRLog having an id of '62E29A4F-AC3A-4C92-B8B8-A215856B18C2'.

**SQL Server:**

```sql
SELECT
    defect.id AS DVIRDefectId,
    defect.GeotabId AS DVIRDefectGeotabId,
    defect.DVIRLogId,
    defect.DVIRLogDateTime,
    defect.DefectListAssetType,
    defect.DefectListId,
    defect.DefectListName,
    defect.PartId,
    defect.PartName,
    defect.DefectId,
    defect.DefectName,
    defect.DefectSeverityId,
    defectSeverity.Name AS DefectSeverityName,
    defect.RepairDateTime,
    defect.RepairStatusId,
    repairStatus.Name AS RepairStatusName,
    defect.RepairUserId,
    repairUser.Name AS DefectRepairUserName,
    repairUser.EmployeeNo AS DefectRepairUserEmployeeNo,
    repairUser.FirstName AS DefectRepairUserFirstName,
    repairUser.LastName AS DefectRepairUserLastName,
    defect.RecordLastChangedUtc AS DefectRecordLastChangedUtc
FROM dbo.DVIRDefects2 AS defect
INNER JOIN dbo.DVIRLogs2 AS log 
    ON defect.DVIRLogId = log.id
LEFT JOIN dbo.Users2 AS repairUser 
    ON defect.RepairUserId = repairUser.id
LEFT JOIN dbo.DefectSeverities2 AS defectSeverity 
    ON defect.DefectSeverityId = defectSeverity.id
LEFT JOIN dbo.RepairStatuses2 AS repairStatus 
    ON defect.RepairStatusId = repairStatus.id
WHERE log.id = '62E29A4F-AC3A-4C92-B8B8-A215856B18C2';
```

**PostgreSQL:**

```sql
SELECT
    defect."id" AS "DVIRDefectId",
    defect."GeotabId" AS "DVIRDefectGeotabId",
    defect."DVIRLogId",
    defect."DVIRLogDateTime",
    defect."DefectListAssetType",
    defect."DefectListId",
    defect."DefectListName",
    defect."PartId",
    defect."PartName",
    defect."DefectId",
    defect."DefectName",
    defect."DefectSeverityId",
    "defectSeverity"."Name" AS "DefectSeverityName",
    defect."RepairDateTime",
    defect."RepairStatusId",
    "repairStatus"."Name" AS "RepairStatusName",
    defect."RepairUserId",
    "repairUser"."Name" AS "DefectRepairUserName",
    "repairUser"."EmployeeNo" AS "DefectRepairUserEmployeeNo",
    "repairUser"."FirstName" AS "DefectRepairUserFirstName",
    "repairUser"."LastName" AS "DefectRepairUserLastName",
    defect."RecordLastChangedUtc" AS "DefectRecordLastChangedUtc"
FROM public."DVIRDefects2" AS defect
INNER JOIN public."DVIRLogs2" AS log
    ON defect."DVIRLogId" = log."id"
LEFT JOIN public."Users2" AS "repairUser"
    ON defect."RepairUserId" = "repairUser".id
LEFT JOIN public."DefectSeverities2" AS "defectSeverity"
    ON defect."DefectSeverityId" = "defectSeverity".id
LEFT JOIN public."RepairStatuses2" AS "repairStatus"
    ON defect."RepairStatusId" = "repairStatus".id
WHERE log.id = '62E29A4F-AC3A-4C92-B8B8-A215856B18C2';
```

#### Get DVIRDefectRemarks Associated with a DVIRDefect

The following query returns all DVIRDefectRemarks associated with the DVIRDefect having an id of 'C3DF3159-41AF-4431-B5FD-EDA2557989F4'.

**SQL Server:**

```sql
SELECT
    remark.id AS RemarkId,
    remark.GeotabId AS RemarkGeotabId,
    remark.DVIRDefectId,
    remark.DVIRLogDateTime AS RemarkDVIRLogDateTime,
    remark.DateTime AS RemarkDateTime,
    remark.Remark,
    remark.RemarkUserId,
    remarkUser.Name AS RemarkUserName,
    remarkUser.EmployeeNo AS RemarkUserEmployeeNo,
    remarkUser.FirstName AS RemarkUserFirstName,
    remarkUser.LastName AS RemarkUserLastName,
    remark.RecordLastChangedUtc AS RemarkRecordLastChangedUtc
FROM dbo.DVIRDefectRemarks2 AS remark
LEFT JOIN dbo.Users2 AS remarkUser 
    ON remark.RemarkUserId = remarkUser.id
WHERE remark.DVIRDefectId = 'C3DF3159-41AF-4431-B5FD-EDA2557989F4'
ORDER BY remark.DateTime;
```

**PostgreSQL:**

```sql
SELECT
    remark."id" AS "RemarkId",
    remark."GeotabId" AS "RemarkGeotabId",
    remark."DVIRDefectId",
    remark."DVIRLogDateTime" AS "RemarkDVIRLogDateTime",
    remark."DateTime" AS "RemarkDateTime",
    remark."Remark",
    remark."RemarkUserId",
    "remarkUser"."Name" AS "RemarkUserName",
    "remarkUser"."EmployeeNo" AS "RemarkUserEmployeeNo",
    "remarkUser"."FirstName" AS "RemarkUserFirstName",
    "remarkUser"."LastName" AS "RemarkUserLastName",
    remark."RecordLastChangedUtc" AS "RemarkRecordLastChangedUtc"
FROM public."DVIRDefectRemarks2" AS remark
LEFT JOIN public."Users2" AS "remarkUser" 
    ON remark."RemarkUserId" = "remarkUser"."id"
WHERE remark."DVIRDefectId" = 'C3DF3159-41AF-4431-B5FD-EDA2557989F4'
ORDER BY remark."DateTime";
```

### 9.6 ExceptionEvent Queries

#### Updates to ExceptionEvents

ExceptionEvents are generated in the MyGeotab database when Rules are broken/triggered. ExceptionEvents often occur over an extended duration. Since ExceptionEvents can be triggered by Rules made up of conditions measured by data points from a variety of sources (LogRecords, StatusData, FaultData, Zones, etc.), there can be a number of updates for any given ExceptionEvent. With DM2, the MyGeotab API Adapter takes care of this complexity by providing a **single record per ExceptionEvent in the ExceptionEvents2 table**.

#### Invalidated/Reprocessed ExceptionEvents

ExceptionEvents can sometimes be invalidated — either due to additional data points being received that result in one or more conditions of the associated Rule no longer being considered to have been broken, or because of data being [reprocessed](https://support.geotab.com/help/mygeotab/groups-and-rules/exceptions/data-reprocessing). In cases where ExceptionEvents are invalidated or dismissed, the **State** of the subject ExceptionEvents will be updated in the ExceptionEvents2 table accordingly.

#### Get ExceptionEvents with Device and Driver Details for Target Groups, Rules and Time Period

The following query returns "Speeding" and "After Hours Usage" ExceptionEvents along with associated Device and Driver detail for January of 2025 for devices that belong to the "Vehicle" and "Diesel" groups (limited to the first 100 records).

Note that the "FilteredRules" portion uses the `GeotabId` column of the Rules2 table instead of the `Name` column. This provides more resilience against issues such as name changes, casing, etc.

**SQL Server:**

```sql
WITH FilteredDevices AS (
    SELECT DISTINCT
        d.id AS DeviceId 
    FROM dbo.Devices2 d
    CROSS APPLY OPENJSON(d.Groups) WITH (id nvarchar(max)) AS item
    JOIN dbo.Groups2 g
        ON item.id = g.GeotabId
    WHERE g.Name IN ('Vehicle', 'Diesel')
),
FilteredRules AS (
    SELECT *,
        r.id AS RuleId 
    FROM dbo.Rules2 r
    WHERE r.GeotabId IN ('aL-F0vzJo4US8DzGl-XVhXg', 'RuleAfterHoursUsageId')
),
FilteredExceptionEvents AS (
    SELECT 
        e.id, e.GeotabId, e.ActiveFrom, e.ActiveTo, 
        e.DeviceId AS ExceptionEventDeviceId, e.Distance, 
        e.DriverId AS ExceptionEventDriverId, e.DurationTicks, e.LastModifiedDateTime, 
        e.RuleId AS ExceptionEventRuleId, e.State, e.Version, e.RecordLastChangedUtc
    FROM dbo.ExceptionEvents2 e 
    INNER JOIN FilteredDevices fd
        ON e.DeviceId = fd.DeviceId 
    INNER JOIN FilteredRules fr
        ON e.RuleId = fr.RuleId 
    WHERE e.ActiveFrom >= '2025-01-01 00:00:00' 
        AND e.ActiveFrom < '2025-02-01 00:00:00'
    ORDER BY e.ActiveFrom
    OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY	 
)
SELECT fe.*,
    r.GeotabId AS RuleGeotabId, r.Name AS RuleName,
    dv.id AS DeviceId, dv.GeotabId AS DeviceGeotabId, dv.DeviceType, 
    dv.Name AS DeviceName, dv.SerialNumber AS DeviceSerialNumber, dv.VIN AS DeviceVin,
    u.GeotabId AS DriverGeotabId, u.FirstName AS DriverFirstName,
    u.LastName AS DriverLastName, u.Name AS DriverName
FROM FilteredExceptionEvents fe
LEFT JOIN dbo.Devices2 dv 
    ON fe.ExceptionEventDeviceId = dv.id
LEFT JOIN dbo.Rules2 r
    ON fe.ExceptionEventRuleId = r.id
LEFT JOIN dbo.Users2 u
    ON fe.ExceptionEventDriverId = u.id
ORDER BY fe.ActiveFrom;
```

**PostgreSQL:**

```sql
SELECT
    fe.*,
    r."GeotabId" AS "RuleGeotabId",
    r."Name" AS "RuleName",
    dv."id" AS "DeviceId",
    dv."GeotabId" AS "DeviceGeotabId",
    dv."DeviceType",
    dv."Name" AS "DeviceName",
    dv."SerialNumber",
    dv."VIN" AS "DeviceVin",
    u."GeotabId" AS "DriverGeotabId",
    u."FirstName" AS "DriverFirstName",
    u."LastName" AS "DriverLastName",
    u."Name" AS "DriverName"
FROM (
    SELECT
        e."id", e."GeotabId", e."ActiveFrom", e."ActiveTo",
        e."DeviceId" AS "ExceptionEventDeviceId", e."Distance",
        e."DriverId" AS "ExceptionEventDriverId", e."DurationTicks", e."LastModifiedDateTime",
        e."RuleId" AS "ExceptionEventRuleId", e."State", e."Version", e."RecordLastChangedUtc"
    FROM public."ExceptionEvents2" e
    WHERE e."ActiveFrom" >= '2025-01-01 00:00:00'
      AND e."ActiveFrom" < '2025-02-01 00:00:00'
      AND EXISTS (
            SELECT 1
            FROM public."Devices2" d,
                LATERAL jsonb_array_elements(d."Groups"::jsonb) AS item,
                public."Groups2" g
            WHERE d."id" = e."DeviceId"
            AND item->>'id' = g."GeotabId"
            AND g."Name" IN ('Vehicle', 'Diesel')
      )
      AND EXISTS (
            SELECT 1
            FROM public."Rules2" r
            WHERE r."id" = e."RuleId"
            AND r."GeotabId" IN ('aL-F0vzJo4US8DzGl-XVhXg', 'RuleAfterHoursUsageId')
        )
    ORDER BY e."ActiveFrom"
    LIMIT 100
) fe
LEFT JOIN public."Devices2" dv
  ON fe."ExceptionEventDeviceId" = dv."id"
LEFT JOIN public."Rules2" r
  ON fe."ExceptionEventRuleId" = r."id"
LEFT JOIN public."Users2" u
  ON fe."ExceptionEventDriverId" = u."id"
ORDER BY fe."ActiveFrom";
```

### 9.7 FaultData Queries

#### Get FaultData with Location, Device, Diagnostic and User Details

The following query returns records from the FaultData2 table along with interpolated location information from the FaultDataLocations2 table and information from the related Devices2, Diagnostics2 and Users2 tables.

**SQL Server:**

```sql
WITH FilteredFaultData AS (
    SELECT 
        fd.id, fd.GeotabId, fd.AmberWarningLamp, fd.ClassCode, fd.ControllerId, fd.ControllerName, fd.Count, fd.DateTime, fd.DismissDateTime, fd.FailureModeCode, fd.FailureModeId, fd.FailureModeName, fd.FaultLampState, fd.FaultState, fd.MalfunctionLamp, fd.ProtectWarningLamp, fd.RedStopLamp, fd.Severity, fd.SourceAddress, fd.RecordCreationTimeUtc, fd.DeviceId, fd.DiagnosticId, fd.DismissUserId, 
        fdl.Latitude, fdl.Longitude, fdl.Speed, fdl.Bearing, fdl.Direction, fdl.LongLatProcessed, fdl.LongLatReason
    FROM dbo.FaultData2 fd
    INNER JOIN dbo.FaultDataLocations2 fdl 
        ON fd.id = fdl.id
    --WHERE fd.DateTime >= '2025-01-01 00:00:00' 
    --  AND fd.DateTime < '2025-02-01 00:00:00'
    ORDER BY fd.DateTime
    OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY
)
SELECT ffd.*,
    dv.id AS DeviceId, dv.GeotabId AS DeviceGeotabId, dv.DeviceType, dv.Name AS DeviceName, dv.SerialNumber AS DeviceSerialNumber, dv.VIN AS DeviceVin,
    di.id AS DiagnosticId, di.GeotabId AS DiagnosticGeotabId, di.DiagnosticCode, di.DiagnosticName, di.DiagnosticSourceId, di.DiagnosticSourceName, di.DiagnosticUnitOfMeasureName, di.OBD2DTC, 
    u.id AS DismissUserId, u.GeotabId AS DismissUserGeotabId, u.Name AS DismissUserName
FROM FilteredFaultData ffd
LEFT JOIN dbo.Users2 u 
    ON ffd.DismissUserId = u.id 
LEFT JOIN dbo.Devices2 dv 
    ON ffd.DeviceId = dv.id 
LEFT JOIN dbo.Diagnostics2 di 
    INNER JOIN dbo.DiagnosticIds2 diid 
        ON di.GeotabGUIDString = diid.GeotabGUIDString 
    ON ffd.DiagnosticId = diid.id
ORDER BY ffd.DateTime;
```

**PostgreSQL:**

```sql
WITH "FilteredFaultData" AS (
    SELECT 
        fd."id", fd."GeotabId", fd."AmberWarningLamp", fd."ClassCode", fd."ControllerId", fd."ControllerName", fd."Count", fd."DateTime", fd."DismissDateTime", fd."FailureModeCode", fd."FailureModeId", fd."FailureModeName", fd."FaultLampState", fd."FaultState", fd."MalfunctionLamp", fd."ProtectWarningLamp", fd."RedStopLamp", fd."Severity", fd."SourceAddress", fd."RecordCreationTimeUtc", fd."DeviceId", fd."DiagnosticId", fd."DismissUserId", 
        fdl."Latitude", fdl."Longitude", fdl."Speed", fdl."Bearing", fdl."Direction", fdl."LongLatProcessed", fdl."LongLatReason"
    FROM public."FaultData2" fd
    INNER JOIN public."FaultDataLocations2" fdl 
        ON fd."id" = fdl."id"
    -- WHERE fd."DateTime" >= '2025-01-01 00:00:00' 
    --   AND fd."DateTime" < '2025-02-01 00:00:00'
    ORDER BY fd."DateTime"
    LIMIT 100
)
SELECT ffd.*,
    dv."id" AS "DeviceId", dv."GeotabId" AS "DeviceGeotabId", dv."DeviceType", dv."Name" AS "DeviceName", dv."SerialNumber" AS "DeviceSerialNumber", dv."VIN" AS "DeviceVin",
    di."id" AS "DiagnosticId", di."GeotabId" AS "DiagnosticGeotabId", di."DiagnosticCode", di."DiagnosticName", di."DiagnosticSourceId", di."DiagnosticSourceName", di."DiagnosticUnitOfMeasureName", di."OBD2DTC", 
    u."id" AS "DismissUserId", u."GeotabId" AS "DismissUserGeotabId", u."Name" AS "DismissUserName"
FROM "FilteredFaultData" ffd
LEFT JOIN public."Users2" u 
    ON ffd."DismissUserId" = u."id"
LEFT JOIN public."Devices2" dv 
    ON ffd."DeviceId" = dv."id"
LEFT JOIN public."Diagnostics2" di 
INNER JOIN public."DiagnosticIds2" diid 
    ON di."GeotabGUIDString" = diid."GeotabGUIDString"
    ON ffd."DiagnosticId" = diid."id"
ORDER BY ffd."DateTime";
```

#### Get J1939 FMI and SPN

In the FaultData query above:
- The **FMI** (Failure Mode Identifier) is found in the `FailureModeCode` column of the result set.
- The **SPN** (Suspect Parameter Number) is found in the `DiagnosticCode` column of the result set.
- The SPN description is found in the `DiagnosticName` column of the result set.

#### Get OBD-II DTC

In the FaultData query above, OBD-II Diagnostic Trouble Codes (DTCs) are included in the `OBD2DTC` column of the result set (via the join to `Diagnostics2`).

Alternatively, to get a list of all DTC codes along with associated Diagnostic properties:

**SQL Server:**

```sql
SELECT di.OBD2DTC, diid.GeotabId AS DiagnosticGeotabId, di.GeotabGUIDString, di.ControllerId, di.DiagnosticCode, di.DiagnosticName, di.DiagnosticSourceId, di.DiagnosticSourceName, di.DiagnosticUnitOfMeasureId, di.DiagnosticUnitOfMeasureName
FROM dbo.DiagnosticIds2 diid
INNER JOIN dbo.Diagnostics2 di
    ON diid.GeotabGUIDString = di.GeotabGUIDString
WHERE di.OBD2DTC IS NOT NULL
ORDER BY di.OBD2DTC, DiagnosticGeotabId;
```

**PostgreSQL:**

```sql
SELECT di."OBD2DTC", diid."GeotabId" AS "DiagnosticGeotabId", di."GeotabGUIDString", di."ControllerId", di."DiagnosticCode", di."DiagnosticName", di."DiagnosticSourceId", di."DiagnosticSourceName", di."DiagnosticUnitOfMeasureId", di."DiagnosticUnitOfMeasureName"
FROM public."DiagnosticIds2" diid
INNER JOIN public."Diagnostics2" di
    ON diid."GeotabGUIDString" = di."GeotabGUIDString"
WHERE di."OBD2DTC" IS NOT NULL
ORDER BY di."OBD2DTC", "DiagnosticGeotabId";
```

### 9.8 FuelAndEnergyUsed Queries

FuelAndEnergyUsed entities are calculated on a per-Trip basis, so one of the most practical ways to query these entities is by relating them to Trips as shown in [Section 9.11 Trip Queries](#911-trip-queries) under "Get Trips with Device, Driver and Fuel/Energy Used Details for Target Groups and Time Period."

### 9.9 Group Queries

#### Get Devices in a Group

The following query returns a list of Devices belonging to the "Vehicle" group.

**SQL Server:**

```sql
SELECT 
    g.id AS GroupId, 
    g.GeotabId AS GroupGeotabId, 
    g.Name AS GroupName, 
    d.id AS DeviceId, 
    d.GeotabId AS DeviceGeotabId, 
    d.Name AS DeviceName 
FROM dbo.Devices2 d
CROSS APPLY OPENJSON(d.Groups) WITH (id nvarchar(max)) AS item
JOIN dbo.Groups2 g
    ON item.id = g.GeotabId
WHERE g.Name = 'Vehicle'
ORDER BY g.Name, d.id;
```

**PostgreSQL:**

```sql
SELECT 
    g.id AS "GroupId", 
    g."GeotabId" AS "GroupGeotabId", 
    g."Name" AS "GroupName", 
    d.id AS "DeviceId", 
    d."GeotabId" AS "DeviceGeotabId", 
    d."Name" AS "DeviceName"
FROM public."Devices2" d,
    LATERAL jsonb_array_elements(d."Groups"::jsonb) AS item
JOIN public."Groups2" g
    ON item->>'id' = g."GeotabId"
WHERE g."Name" = 'Vehicle'
ORDER BY g."Name", d."id";
```

#### Get Devices in a List of Groups

The following query returns a distinct list of Devices belonging to one or more of a list of groups ("Vehicle" and "Diesel").

**SQL Server:**

```sql
SELECT DISTINCT
    d.id AS DeviceId, 
    d.GeotabId AS DeviceGeotabId, 
    d.Name AS DeviceName 
FROM dbo.Devices2 d
CROSS APPLY OPENJSON(d.Groups) WITH (id nvarchar(max)) AS item
JOIN dbo.Groups2 g
    ON item.id = g.GeotabId
WHERE g.Name IN ('Vehicle', 'Diesel')
ORDER BY d.id;
```

**PostgreSQL:**

```sql
SELECT DISTINCT
    d.id AS "DeviceId", 
    d."GeotabId" AS "DeviceGeotabId", 
    d."Name" AS "DeviceName"
FROM public."Devices2" d,
    LATERAL jsonb_array_elements(d."Groups"::jsonb) AS item
JOIN public."Groups2" g
    ON item->>'id' = g."GeotabId"
WHERE g."Name" IN ('Vehicle', 'Diesel')
ORDER BY d."id";
```

#### List Devices by Group

The following query returns a list of Devices by Group. All Groups having at least one Device assigned are listed. If a Device is assigned to multiple Groups, it will appear once for each Group.

**SQL Server:**

```sql
SELECT	
    g.id as GroupId,
    g.GeotabId as GroupGeotabId,
    g.Name AS GroupName, 
    d.id AS DeviceId, 
    d.GeotabId AS DeviceGeotabId, 
    d.Name AS DeviceName
FROM dbo.Devices2 d
CROSS APPLY OPENJSON(d.Groups) WITH (id nvarchar(50)) AS item
JOIN dbo.Groups2 g 
    ON item.id = g.GeotabId
ORDER BY g.Name, d.id;
```

**PostgreSQL:**

```sql
SELECT 
    g."id" AS "GroupId",
    g."GeotabId" AS "GroupGeotabId",
    g."Name" AS "GroupName", 
    d."id" AS "DeviceId", 
    d."GeotabId" AS "DeviceGeotabId", 
    d."Name" AS "DeviceName"
FROM public."Devices2" d
CROSS JOIN LATERAL jsonb_array_elements(d."Groups"::jsonb) AS item
JOIN public."Groups2" g 
    ON item->>'id' = g."GeotabId"
ORDER BY g."Name", d."id";
```

#### Filtering by Groups Within Larger Queries

The following query returns records from the StatusData2 table along with interpolated location information from the StatusDataLocations2 table and information from the related Devices2 and Diagnostics2 tables *only* for devices that belong to the "Vehicle" and "Diesel" groups.

**SQL Server:**

```sql
WITH FilteredDevices AS (
    SELECT DISTINCT
        d.id AS DeviceId 
    FROM dbo.Devices2 d
    CROSS APPLY OPENJSON(d.Groups) WITH (id nvarchar(max)) AS item
    JOIN dbo.Groups2 g
        ON item.id = g.GeotabId
    WHERE g.Name IN ('Vehicle', 'Diesel')
),
FilteredStatusData AS (
    SELECT 
        sd.id, sd.GeotabId, sd.Data, sd.DateTime, sd.DeviceId, sd.DiagnosticId, sd.RecordCreationTimeUtc,
        sdl.Latitude, sdl.Longitude, sdl.Speed, sdl.Bearing, sdl.Direction, sdl.LongLatProcessed, sdl.LongLatReason
    FROM dbo.StatusData2 sd
    INNER JOIN FilteredDevices d
        ON sd.DeviceId = d.DeviceId
    INNER JOIN dbo.StatusDataLocations2 sdl 
        ON sd.id = sdl.id
    --WHERE sd.DateTime >= '2025-01-01 00:00:00' 
    --  AND sd.DateTime < '2025-02-01 00:00:00'
    ORDER BY sd.DateTime
    OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY
)
SELECT fsd.*,
    dv.id AS DeviceId, dv.GeotabId AS DeviceGeotabId, dv.DeviceType, dv.Name AS DeviceName, dv.SerialNumber AS DeviceSerialNumber, dv.VIN AS DeviceVin,
    di.id AS DiagnosticId, di.GeotabId AS DiagnosticGeotabId, di.DiagnosticCode, di.DiagnosticName, di.DiagnosticSourceId, di.DiagnosticSourceName, di.DiagnosticUnitOfMeasureName, di.OBD2DTC
FROM FilteredStatusData fsd
LEFT JOIN dbo.Devices2 dv 
    ON fsd.DeviceId = dv.id 
LEFT JOIN dbo.Diagnostics2 di 
    INNER JOIN dbo.DiagnosticIds2 diid 
        ON di.GeotabGUIDString = diid.GeotabGUIDString 
    ON fsd.DiagnosticId = diid.id
ORDER BY fsd.DateTime;
```

**PostgreSQL:**

```sql
SELECT fsd.*,
    dv."id" AS "DeviceId", dv."GeotabId" AS "DeviceGeotabId", dv."DeviceType", dv."Name" AS "DeviceName", dv."SerialNumber" AS "DeviceSerialNumber", dv."VIN" AS "DeviceVin",
    di."id" AS "DiagnosticId", di."GeotabId" AS "DiagnosticGeotabId", di."DiagnosticCode", di."DiagnosticName", di."DiagnosticSourceId", di."DiagnosticSourceName", di."DiagnosticUnitOfMeasureName", di."OBD2DTC"
FROM (
    SELECT 
        sd."id", sd."GeotabId", sd."Data", sd."DateTime", sd."DeviceId", sd."DiagnosticId", sd."RecordCreationTimeUtc", 
        sdl."Latitude", sdl."Longitude", sdl."Speed", sdl."Bearing", sdl."Direction", sdl."LongLatProcessed", sdl."LongLatReason"
    FROM public."StatusData2" sd
    INNER JOIN public."StatusDataLocations2" sdl 
        ON sd."id" = sdl."id"
    WHERE sd."DateTime" >= '2025-01-01 00:00:00' 
        AND sd."DateTime" < '2025-02-01 00:00:00'
        AND EXISTS (
            SELECT 1
            FROM public."Devices2" d,
               LATERAL jsonb_array_elements(d."Groups"::jsonb) AS item,
               public."Groups2" g
            WHERE d."id" = sd."DeviceId"
            AND item->>'id' = g."GeotabId"
            AND g."Name" IN ('Vehicle', 'Diesel')
        )
    ORDER BY sd."DateTime"
    LIMIT 100
) fsd
LEFT JOIN public."Devices2" dv 
    ON fsd."DeviceId" = dv."id"
LEFT JOIN public."Diagnostics2" di 
INNER JOIN public."DiagnosticIds2" diid 
    ON di."GeotabGUIDString" = diid."GeotabGUIDString"
    ON fsd."DiagnosticId" = diid."id"
ORDER BY fsd."DateTime";
```

### 9.10 StatusData Queries

#### Get StatusData with Location, Device and Diagnostic Details

The following query returns records from the StatusData2 table along with interpolated location information from the StatusDataLocations2 table and information from the related Devices2 and Diagnostics2 tables.

**SQL Server:**

```sql
WITH FilteredStatusData AS (
    SELECT 
        sd.id, sd.GeotabId, sd.Data, sd.DateTime, sd.DeviceId, sd.DiagnosticId, sd.RecordCreationTimeUtc,
        sdl.Latitude, sdl.Longitude, sdl.Speed, sdl.Bearing, sdl.Direction, sdl.LongLatProcessed, sdl.LongLatReason
    FROM dbo.StatusData2 sd
    INNER JOIN dbo.StatusDataLocations2 sdl 
        ON sd.id = sdl.id
    --WHERE sd.DateTime >= '2025-01-01 00:00:00' 
    --  AND sd.DateTime < '2025-02-01 00:00:00'
    ORDER BY sd.DateTime
    OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY
)
SELECT fsd.*,
    dv.id AS DeviceId, dv.GeotabId AS DeviceGeotabId, dv.DeviceType, dv.Name AS DeviceName, dv.SerialNumber AS DeviceSerialNumber, dv.VIN AS DeviceVin,
    di.id AS DiagnosticId, di.GeotabId AS DiagnosticGeotabId, di.DiagnosticCode, di.DiagnosticName, di.DiagnosticSourceId, di.DiagnosticSourceName, di.DiagnosticUnitOfMeasureName, di.OBD2DTC
FROM FilteredStatusData fsd
LEFT JOIN dbo.Devices2 dv 
    ON fsd.DeviceId = dv.id 
LEFT JOIN dbo.Diagnostics2 di 
    INNER JOIN dbo.DiagnosticIds2 diid 
        ON di.GeotabGUIDString = diid.GeotabGUIDString 
    ON fsd.DiagnosticId = diid.id
ORDER BY fsd.DateTime;
```

**PostgreSQL:**

```sql
WITH "FilteredStatusData" AS (
    SELECT 
        sd."id", sd."GeotabId", sd."Data", sd."DateTime", sd."DeviceId", sd."DiagnosticId", sd."RecordCreationTimeUtc", 
        sdl."Latitude", sdl."Longitude", sdl."Speed", sdl."Bearing", sdl."Direction", sdl."LongLatProcessed", sdl."LongLatReason"
    FROM public."StatusData2" sd
    INNER JOIN public."StatusDataLocations2" sdl 
        ON sd."id" = sdl."id"
    -- WHERE sd."DateTime" >= '2025-01-01 00:00:00' 
    --   AND sd."DateTime" < '2025-02-01 00:00:00'
    ORDER BY sd."DateTime"
    LIMIT 100
)
SELECT fsd.*,
    dv."id" AS "DeviceId", dv."GeotabId" AS "DeviceGeotabId", dv."DeviceType", dv."Name" AS "DeviceName", dv."SerialNumber" AS "DeviceSerialNumber", dv."VIN" AS "DeviceVin",
    di."id" AS "DiagnosticId", di."GeotabId" AS "DiagnosticGeotabId", di."DiagnosticCode", di."DiagnosticName", di."DiagnosticSourceId", di."DiagnosticSourceName", di."DiagnosticUnitOfMeasureName", di."OBD2DTC"
FROM "FilteredStatusData" fsd
LEFT JOIN public."Devices2" dv 
    ON fsd."DeviceId" = dv."id"
LEFT JOIN public."Diagnostics2" di 
INNER JOIN public."DiagnosticIds2" diid 
    ON di."GeotabGUIDString" = diid."GeotabGUIDString"
    ON fsd."DiagnosticId" = diid."id"
ORDER BY fsd."DateTime";
```

### 9.11 Trip Queries

#### Uniquely Identify Trips

Unlike other Geotab entity types where the Id property is the unique identifier, with the Trip entity, there are updates that occur throughout the duration of a Trip and each update, when captured in near real-time using the `GetFeed` method, will have a different Id value. A unique Trip can be identified by using the combination of **DeviceId** and **Start**.

With DM2, the MyGeotab API Adapter takes care of this complexity by providing a **single record per Trip in the Trips2 table**.

#### How it Works in the API Adapter

While processing the feed of Trip data:

- If a Trip entity is found to have a combination of `DeviceId` + `Start` that doesn't exist in the Trips2 table, a new record will be created in the Trips2 table.
  - The **id** of the new record is a unique identifier created by the database when the record is created. It serves as the unique identifier for the Trip within the adapter database.
  - The **GeotabId** of the Trip record comes from the Geotab Trip entity. However, it **is useless from an integration perspective** because it will change when the record in the Trips2 table is updated as updates for the subject Trip are processed.
- If a Trip entity is found to have a combination of `DeviceId` + `Start` for which there is an existing record in the Trips2 table, that existing record will be updated with property values of the incoming Trip entity.

#### Identify Completed Trips

A completed trip will have a `StopDurationTicks` value **greater than zero**. This is because the `StopDurationTicks` is the duration the vehicle was stopped at the end of a Trip and can only be calculated once the next Trip starts.

#### Identifying Deleted/Invalidated Trips

Because Trips are dynamically-calculated based on various data points flowing from devices into the Geotab platform (see [Understanding trips and idling time](https://support.geotab.com/help/mygeotab/reports/safety-reports/idling-time) for more information), Trips will sometimes be invalidated and deleted from the MyGeotab database as new information becomes available.

The `DeletedDateTime` column in the Trips2 table can be used to identify Trips that have been deleted from the MyGeotab database. Normally, the value will be null. If the subject Trip was deleted, a DateTime value will be present. This "soft delete" provides integrators the ability to propagate Trip deletions downstream.

From version 5.3.0.0, a deleted Trip also has an `EntityStatus` of 0. A Trip deleted before the upgrade keeps an `EntityStatus` of 1 until MyGeotab sends it again, so `DeletedDateTime IS NULL` is the filter that excludes every deleted Trip.

#### Get Trips with Device and Driver Details for Target Groups and Time Period

The following query returns Trips along with associated Device and Driver detail for January of 2025 for devices that belong to the "Vehicle" and "Diesel" groups (limited to the first 100 records).

**SQL Server:**

```sql
WITH FilteredDevices AS (
    SELECT DISTINCT
        d.id AS DeviceId 
    FROM dbo.Devices2 d
    CROSS APPLY OPENJSON(d.Groups) WITH (id nvarchar(max)) AS item
    JOIN dbo.Groups2 g
        ON item.id = g.GeotabId
    WHERE g.Name IN ('Vehicle', 'Diesel')
),
FilteredTrips AS (
    SELECT 
        t.id, t.GeotabId, t.AfterHoursDistance, t.AfterHoursDrivingDurationTicks,
        t.AfterHoursEnd, t.AfterHoursStart, t.AfterHoursStopDurationTicks,
        t.AverageSpeed, t.DeletedDateTime, t.DeviceId AS TripDeviceId, t.Distance, 
        t.DriverId AS TripDriverId, t.DrivingDurationTicks, t.IdlingDurationTicks, 
        t.MaximumSpeed, t.NextTripStart, t.SpeedRange1, t.SpeedRange1DurationTicks, 
        t.SpeedRange2, t.SpeedRange2DurationTicks, t.SpeedRange3, 
        t.SpeedRange3DurationTicks, t.Start, t.Stop, t.StopDurationTicks, 
        t.StopPointX, t.StopPointY, t.WorkDistance, t.WorkDrivingDurationTicks, 
        t.WorkStopDurationTicks, t.EntityStatus, t.RecordLastChangedUtc
    FROM dbo.Trips2 t
    INNER JOIN FilteredDevices fd
        ON t.DeviceId = fd.DeviceId
    WHERE t.Start >= '2025-01-01 00:00:00' 
        AND t.Start < '2025-02-01 00:00:00'
    ORDER BY t.Start
    OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY	  
)
SELECT ft.*,
    dv.id AS DeviceId, dv.GeotabId AS DeviceGeotabId, dv.DeviceType, 
    dv.Name AS DeviceName, dv.SerialNumber AS DeviceSerialNumber, dv.VIN AS DeviceVin,
    u.GeotabId AS DriverGeotabId, u.FirstName AS DriverFirstName,
    u.LastName AS DriverLastName, u.Name AS DriverName
FROM FilteredTrips ft
LEFT JOIN dbo.Devices2 dv 
    ON ft.TripDeviceId = dv.id 
LEFT JOIN dbo.Users2 u
    ON ft.TripDriverId = u.id
ORDER BY ft.Start;
```

**PostgreSQL:**

```sql
SELECT 
    ft.*,
    dv."id" AS "DeviceId", 
    dv."GeotabId" AS "DeviceGeotabId", 
    dv."DeviceType", 
    dv."Name" AS "DeviceName", 
    dv."SerialNumber", 
    dv."VIN" AS "DeviceVin",
    u."GeotabId" AS "DriverGeotabId", 
    u."FirstName" AS "DriverFirstName",
    u."LastName" AS "DriverLastName", 
    u."Name" AS "DriverName"
FROM (
    SELECT 
        t."id", t."GeotabId", t."AfterHoursDistance", t."AfterHoursDrivingDurationTicks",
        t."AfterHoursEnd", t."AfterHoursStart", t."AfterHoursStopDurationTicks",
        t."AverageSpeed", t."DeletedDateTime", t."DeviceId" AS "TripDeviceId", t."Distance", 
        t."DriverId" AS "TripDriverId", t."DrivingDurationTicks", t."IdlingDurationTicks", 
        t."MaximumSpeed", t."NextTripStart", t."SpeedRange1", t."SpeedRange1DurationTicks", 
        t."SpeedRange2", t."SpeedRange2DurationTicks", t."SpeedRange3", 
        t."SpeedRange3DurationTicks", t."Start", t."Stop", t."StopDurationTicks", 
        t."StopPointX", t."StopPointY", t."WorkDistance", t."WorkDrivingDurationTicks", 
        t."WorkStopDurationTicks", t."EntityStatus", t."RecordLastChangedUtc"
    FROM public."Trips2" t
    WHERE t."Start" >= '2025-01-01 00:00:00' 
      AND t."Start" < '2025-02-01 00:00:00'
      AND EXISTS (
            SELECT 1
            FROM public."Devices2" d,
               LATERAL jsonb_array_elements(d."Groups"::jsonb) AS item,
               public."Groups2" g
            WHERE d."id" = t."DeviceId"
            AND item->>'id' = g."GeotabId"
            AND g."Name" IN ('Vehicle', 'Diesel')
      )
    ORDER BY t."Start"
    LIMIT 100
) ft
LEFT JOIN public."Devices2" dv ON ft."TripDeviceId" = dv.id 
LEFT JOIN public."Users2" u ON ft."TripDriverId" = u.id
ORDER BY ft."Start";
```

#### Get Trips with Device, Driver and Fuel/Energy Used Details for Target Groups and Time Period

The following query returns Trips along with associated Device, Driver and Fuel/Energy used detail for January of 2025 for devices that belong to the "Vehicle" and "Diesel" groups (limited to the first 100 records).

**SQL Server:**

```sql
WITH FilteredDevices AS (
    SELECT DISTINCT
        d.id AS DeviceId 
    FROM dbo.Devices2 d
    CROSS APPLY OPENJSON(d.Groups) WITH (id nvarchar(max)) AS item
    JOIN dbo.Groups2 g
        ON item.id = g.GeotabId
    WHERE g.Name IN ('Vehicle', 'Diesel')
),
FilteredTrips AS (
    SELECT 
        t.id, t.GeotabId, t.AfterHoursDistance, t.AfterHoursDrivingDurationTicks,
        t.AfterHoursEnd, t.AfterHoursStart, t.AfterHoursStopDurationTicks,
        t.AverageSpeed, t.DeletedDateTime, t.DeviceId AS TripDeviceId, t.Distance, 
        t.DriverId AS TripDriverId, t.DrivingDurationTicks, t.IdlingDurationTicks, 
        t.MaximumSpeed, t.NextTripStart, t.SpeedRange1, t.SpeedRange1DurationTicks, 
        t.SpeedRange2, t.SpeedRange2DurationTicks, t.SpeedRange3, 
        t.SpeedRange3DurationTicks, t.Start, t.Stop, t.StopDurationTicks, 
        t.StopPointX, t.StopPointY, t.WorkDistance, t.WorkDrivingDurationTicks, 
        t.WorkStopDurationTicks, t.EntityStatus, t.RecordLastChangedUtc
    FROM dbo.Trips2 t
    INNER JOIN FilteredDevices fd
        ON t.DeviceId = fd.DeviceId
    WHERE t.Start >= '2025-01-01 00:00:00' 
        AND t.Start < '2025-02-01 00:00:00'
    ORDER BY t.Start
    OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY	  
)
SELECT ft.*,
    dv.id AS DeviceId, dv.GeotabId AS DeviceGeotabId, dv.DeviceType, 
    dv.Name AS DeviceName, dv.SerialNumber AS DeviceSerialNumber, dv.VIN AS DeviceVin,
    u.GeotabId AS DriverGeotabId, u.FirstName AS DriverFirstName,
    u.LastName AS DriverLastName, u.Name AS DriverName,
    feu.id AS FuelAndEnergyUsedId, feu.GeotabId AS FuelAndEnergyUsedGeotabId, 
    feu.DateTime AS FuelAndEnergyUsedDateTime, feu.DeviceId AS FuelAndEnergyUsedDeviceId, 
    feu.TotalEnergyUsedKwh, feu.TotalFuelUsed, feu.TotalIdlingEnergyUsedKwh, 
    feu.TotalIdlingFuelUsedL, feu.Version AS FuelAndEnergyUsedVersion, 
    feu.RecordLastChangedUtc AS FuelAndEnergyUsedRecordLastChangedUtc
FROM FilteredTrips ft
LEFT JOIN dbo.Devices2 dv 
    ON ft.TripDeviceId = dv.id 
LEFT JOIN dbo.Users2 u
    ON ft.TripDriverId = u.id
LEFT JOIN dbo.FuelAndEnergyUsed2 feu
    ON ft.Stop = feu.DateTime AND ft.TripDeviceId = feu.DeviceId
ORDER BY ft.Start;
```

**PostgreSQL:**

```sql
SELECT 
    ft.*,
    dv."id" AS "DeviceId", 
    dv."GeotabId" AS "DeviceGeotabId", 
    dv."DeviceType", 
    dv."Name" AS "DeviceName", 
    dv."SerialNumber", 
    dv."VIN" AS "DeviceVin",
    u."GeotabId" AS "DriverGeotabId", 
    u."FirstName" AS "DriverFirstName",
    u."LastName" AS "DriverLastName", 
    u."Name" AS "DriverName",
    feu."id" AS "FuelAndEnergyUsedId", 
    feu."GeotabId" AS "FuelAndEnergyUsedGeotabId", 
    feu."DateTime" AS "FuelAndEnergyUsedDateTime", 
    feu."DeviceId" AS "FuelAndEnergyUsedDeviceId", 
    feu."TotalEnergyUsedKwh", feu."TotalFuelUsed", 
    feu."TotalIdlingEnergyUsedKwh", feu."TotalIdlingFuelUsedL", 
    feu."Version" AS "FuelAndEnergyUsedVersion", 
    feu."RecordLastChangedUtc" AS "FuelAndEnergyUsedRecordLastChangedUtc"	
FROM (
    SELECT 
        t."id", t."GeotabId", t."AfterHoursDistance", t."AfterHoursDrivingDurationTicks",
        t."AfterHoursEnd", t."AfterHoursStart", t."AfterHoursStopDurationTicks",
        t."AverageSpeed", t."DeletedDateTime", t."DeviceId" AS "TripDeviceId", t."Distance", 
        t."DriverId" AS "TripDriverId", t."DrivingDurationTicks", t."IdlingDurationTicks", 
        t."MaximumSpeed", t."NextTripStart", t."SpeedRange1", t."SpeedRange1DurationTicks", 
        t."SpeedRange2", t."SpeedRange2DurationTicks", t."SpeedRange3", 
        t."SpeedRange3DurationTicks", t."Start", t."Stop", t."StopDurationTicks", 
        t."StopPointX", t."StopPointY", t."WorkDistance", t."WorkDrivingDurationTicks", 
        t."WorkStopDurationTicks", t."EntityStatus", t."RecordLastChangedUtc"
    FROM public."Trips2" t
    WHERE t."Start" >= '2025-01-01 00:00:00' 
      AND t."Start" < '2025-02-01 00:00:00'
      AND EXISTS (
            SELECT 1
            FROM public."Devices2" d,
               LATERAL jsonb_array_elements(d."Groups"::jsonb) AS item,
               public."Groups2" g
            WHERE d."id" = t."DeviceId"
            AND item->>'id' = g."GeotabId"
            AND g."Name" IN ('Vehicle', 'Diesel')
      )
    ORDER BY t."Start"
    LIMIT 100
) ft
LEFT JOIN public."Devices2" dv ON ft."TripDeviceId" = dv.id 
LEFT JOIN public."Users2" u ON ft."TripDriverId" = u.id
LEFT JOIN public."FuelAndEnergyUsed2" feu ON ft."Stop" = feu."DateTime" AND ft."TripDeviceId" = feu."DeviceId"
ORDER BY ft."Start";
```

---

## 10. Developer Guide

### 10.1 Prerequisites

| Requirement | Detail |
|-------------|--------|
| .NET SDK | A [.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), version 10.0.403 or later. The repository's `global.json` requires it, so that self-contained builds bundle a .NET runtime no older than 10.0.14. .NET 11 SDKs and Linux distribution-packaged 10.0.1xx SDKs are not accepted; install from the link or with the dotnet-install script. |
| Database | SQL Server 2019+ or PostgreSQL 16+ (for running the adapter locally) |
| IDE | Visual Studio 2026 (18.0+), JetBrains Rider, or VS Code with C# extensions |

### 10.2 Building from Source

```bash
git clone https://github.com/Geotab/mygeotab-api-adapter.git mygeotab-api-adapter
cd mygeotab-api-adapter
dotnet build MyGeotabAPIAdapter.sln
```

Set `MyGeotabAPIAdapter` as the startup project in your IDE.

> [!NOTE]
> The solution contains both the MyGeotab API Adapter and the Geotab DIG Adapter projects. Both are built together. See the [Geotab DIG Adapter README](../GeotabDIGAdapter/README.md) for DIG-specific documentation.

### 10.3 Development Configuration

Configuration is loaded from `appsettings.json` with overrides from `appsettings.Development.json` and environment variables (in that order of precedence).

To set up a development environment:

1. Copy `appsettings.json` to `appsettings.Development.json` (this file is gitignored).
2. Configure your MyGeotab credentials and database connection string in `appsettings.Development.json`.
3. Enable the feeds and services you want to test.

### 10.4 Running Tests

```bash
dotnet test MyGeotabAPIAdapter.sln
```

Tests are in the `MyGeotabAPIAdapter.Tests` project and use the [xUnit](https://xunit.net/) framework.

### 10.5 Code Architecture

#### Key Patterns

| Pattern | Description |
|---------|-------------|
| **Feed Processor** | Feed processors follow the same lifecycle: check state machine → call `GetFeed` → map entities → insert into the destination table (insert-only feeds, such as `LogRecord` and `StatusData`) or write to a staging table and execute its merge stored procedure (all other feeds) → update feed version. |
| **Cache Processor** | Cache processors use a two-tier model: incremental updates at short intervals, full refreshes at longer intervals. |
| **Stage + Merge** | Reference data and merged feed data (e.g., `Trips2`) are written to `stg_*` staging tables first, then upserted into destination tables via merge stored procedures for atomic updates. |
| **Entity Mapper** | Dedicated mapper classes convert MyGeotab SDK objects into database entity objects (e.g., `LogRecord` → `DbLogRecord2`). |
| **Polly Resilience** | Database operations use Polly retry policies (up to 10 retries with exponential backoff) for transient failure handling. |
| **BackgroundService Awaiter** | Each hosted service has a corresponding `BackgroundServiceAwaiter` that enables other services to wait for prerequisite services to initialize. |
| **State Machine Coordination** | `StateMachine2` coordinates all services — managing initialization sequencing, connectivity monitoring, and database maintenance pausing. |

#### Feed Processor Anatomy (LogRecord example)

| Component | Value |
|-----------|-------|
| MyGeotab Entity | `LogRecord` |
| SDK Method | `GetFeed<LogRecord>` |
| Processor Service | `LogRecordProcessor2` |
| Entity Mapper | `GeotabLogRecordDbLogRecord2ObjectMapper` |
| Staging Table | *(none — LogRecords2 is bulk-inserted, not staged)* |
| Merge Stored Procedure | *(none — direct insert, not stage+merge)* |
| Destination Table | `LogRecords2` |
| Config Flag | `EnableLogRecordFeed` |

---

## 11. Reference Materials

### MyGeotab API

| Resource | Description |
|----------|-------------|
| [Change Log](CHANGELOG.md) | Version history and release notes |
| [MyGeotab SDK Reference](https://geotab.github.io/sdk/) | Official MyGeotab SDK documentation — API methods, data feeds, objects |
| [MyGeotab API Adapter — Solution and Implementation Guide](https://docs.google.com/document/d/1Y_9FnHPldeX4_aPViUUOi_8y2UJU1lKcfb1SBnu-lj8/edit?usp=sharing) | Comprehensive guide covering all aspects of the MyGeotab API Adapter |
| [MyGeotab API Adapter Presentation](https://docs.google.com/presentation/d/1PhsDhZwj23i2oWXrqZozf4h0svUEHZLnFXtzMYyk4kQ/edit?usp=sharing) | Overview presentation |
| [Service Account Guidelines](https://docs.google.com/document/d/1KXJY3S6xyTjp9-qLgxo4PTedQjEuxrqKDlVWgfcC_lc/edit#heading=h.flbpi6nh4xjx) | Best practices for setting up MyGeotab service accounts |

#### Videos

| Video | Duration |
|-------|----------|
| ▶️ [How to Download the MyGeotab API Adapter](https://drive.google.com/file/d/18ybU8AdUZLjv4LWG90l-0D4X6-g5E6a9/view?usp=sharing) | 3:25 |
| ▶️ [How to Set Up the MyGeotab API Adapter Database](https://drive.google.com/file/d/1GgkOSNGG9SvmEs9oyIzVcYYSc6z7HBxc/view?usp=drive_link) | 4:20 |
| ▶️ [How to Deploy and Configure the MyGeotab API Adapter Application](https://drive.google.com/file/d/1p0t37xHBWudFviYmmV-bWteUAbg77xgH/view?usp=sharing) | 8:15 |
| ▶️ [How to Start the MyGeotab API Adapter Application](https://drive.google.com/file/d/17ElhV8cPYJbbloXdci98L_8e2KSMW0Lu/view?usp=sharing) | 2:15 |
| ▶️ [How to Install the MyGeotab API Adapter as a Windows Service](https://drive.google.com/file/d/14CdkaAwkSVwsX5MavN1F71LTVDhOpd2P/view?usp=drive_link) | 2:29 |
| ▶️ [How to Upgrade the MyGeotab API Adapter](https://drive.google.com/file/d/1eYDU7cw49S2hHYZYfOp9p26Yszq67wz6/view?usp=sharing) | 7:11 |

### Geotab DIG Adapter

The [Geotab DIG Adapter](../GeotabDIGAdapter/README.md) is an application in this repository that pushes telemetry data *into* MyGeotab via the [Data Intake Gateway (DIG)](https://github.com/Geotab/data-intake-gateway). While the MyGeotab API Adapter pulls data *out of* MyGeotab, the Geotab DIG Adapter enables integrators to stream data from custom (non-Geotab) telematics devices *into* the MyGeotab platform. The two adapters can be used independently or together.

### Feedback

Help us prioritize future efforts and better understand how the API Adapter is used. If you would like to provide any feedback about the MyGeotab API Adapter solution, please feel free to complete the 100% voluntary [MyGeotab API Adapter - Usage Survey](https://docs.google.com/forms/d/e/1FAIpQLSeIv-6A4Ugu7aIoyJdXrqVWyOF7sB8nuHOV-FDAYqayaPlkJg/viewform?usp=header).
