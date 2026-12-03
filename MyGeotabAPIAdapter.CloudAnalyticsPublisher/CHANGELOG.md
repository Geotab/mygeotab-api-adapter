# Change Log

This file tracks changes to the Cloud Analytics Publisher over time, listed in reverse chronological order.

## Get Notified About New Releases

Any time a new release of the MyGeotab API Adapter solution (which includes the Cloud Analytics Publisher) is published to GitHub, an update will be posted to Geotab's [Integrator's Hub](https://community.geotab.com/s/integrators-hub?language=en_US). Click the **Join Group** button on the page to join and then choose the desired notification frequency (Every Post, Daily Digest, Weekly Digest, etc.)

## Feedback

To report an issue or give feedback about the Cloud Analytics Publisher, see [Reporting an Issue](README.md#9-reporting-an-issue) in its README.

---

## Version 5.3.0.0

- Introduced the Cloud Analytics Publisher into the MyGeotab API Adapter solution. It reads the MyGeotab API Adapter's database (PostgreSQL or SQL Server) and publishes 29 of its tables as Parquet files to Amazon S3, Azure Data Lake Storage Gen2 or a local folder, for Databricks Auto Loader and Snowflake Snowpipe to ingest. See the [README](README.md) for details. v5.3.0.0 is the initial release of the Cloud Analytics Publisher; see the [Upgrade Guide](docs/upgrade-guides/v5.3.0.0.md).
  - It needs the MyGeotab API Adapter at 5.3.0.0, with publishing switched on in the adapter (`AppSettings:CloudAnalyticsPublisher:EnableBatchManifest`, `false` by default), and its own `gcap` database schema, created by its own scripts. The output files' schema, version 1 for every table, and the `gcap` schema are documented in its [SCHEMA_REFERENCE](SCHEMA_REFERENCE.md).
