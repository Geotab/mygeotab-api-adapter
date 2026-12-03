# MyGeotab API Adapter

This repository contains two adapters for integrating with the Geotab platform, and the Cloud Analytics Publisher, a companion application to the MyGeotab API Adapter. Each adapter has its own comprehensive README with architecture overview, configuration reference, operator guide, database schema reference, troubleshooting, and developer guide; the publisher's README covers how it works, its setup, configuration, operation and troubleshooting.

## MyGeotab API Adapter

The [MyGeotab API Adapter](MyGeotabAPIAdapter/README.md) is a free, open source .NET 10.0 (C#) application that downloads data from a MyGeotab database and writes it to a local SQL Server or PostgreSQL database. It uses the [MyGeotab SDK](https://geotab.github.io/sdk/) data feeds to pull the most common data sets incrementally, streaming them into tables that can serve as the foundation for downstream integrations with external systems.

For developers, the solution serves as both an example of proper MyGeotab API integration via data feeds and a ready-to-use starting point for building new integrations with the Geotab platform.

See the **[MyGeotab API Adapter README](MyGeotabAPIAdapter/README.md)** for full documentation.

## Geotab DIG Adapter

The [Geotab DIG Adapter](GeotabDIGAdapter/README.md) is an application that pushes telemetry data *into* MyGeotab via the [Data Intake Gateway (DIG)](https://github.com/Geotab/data-intake-gateway). While the MyGeotab API Adapter pulls data *out of* MyGeotab, the Geotab DIG Adapter enables integrators to stream data from custom (non-Geotab) telematics devices *into* the MyGeotab platform.

The two adapters can be used independently or together. They share the same `geotabadapterdb` database but use separate schemas.

See the **[Geotab DIG Adapter README](GeotabDIGAdapter/README.md)** for full documentation.

## Cloud Analytics Publisher

The [Cloud Analytics Publisher](MyGeotabAPIAdapter.CloudAnalyticsPublisher/README.md) reads the MyGeotab API Adapter's database and writes its tables as Parquet files to Amazon S3, Azure Data Lake Storage Gen2 or a local folder, where Databricks Auto Loader or Snowflake Snowpipe can ingest them. It runs beside the MyGeotab API Adapter, is released with it at the same version number, and is optional: publishing is off by default in the MyGeotab API Adapter, which needs neither the publisher nor its schema.

The publisher keeps its own state in its own schema, `gcap`, inside the MyGeotab API Adapter's database, and reads the adapter's tables through a database login of its own that can only read them.

See the **[Cloud Analytics Publisher README](MyGeotabAPIAdapter.CloudAnalyticsPublisher/README.md)** for full documentation.

## Feedback

Help us prioritize future efforts and better understand how the adapters are used. If you would like to provide any feedback, please feel free to complete the applicable 100% voluntary survey(s):

- [MyGeotab API Adapter - Usage Survey](https://docs.google.com/forms/d/e/1FAIpQLSeIv-6A4Ugu7aIoyJdXrqVWyOF7sB8nuHOV-FDAYqayaPlkJg/viewform?usp=header)
- [Geotab DIG Adapter - Usage Survey](https://docs.google.com/forms/d/e/1FAIpQLSfMMnFxiaTuaw222-3OaA2tOATRDGnQJGA-rrBo48VM51fcRQ/viewform?usp=header)
