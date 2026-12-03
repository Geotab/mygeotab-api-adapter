using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// The published tables' declarations, reviewed like code: each table's class, output schema version, keys and
    /// columns, in the cumulative scripts' order with the type both engines' columns map to (the wider where they
    /// differ). The start-up check compares each with the database.
    /// </summary>
    public static class TableDeclarations
    {
        /// <summary>
        /// LogRecords2, class A: partitioned, inserted once by its feed.
        /// </summary>
        public static TableDeclaration LogRecords2 { get; } = new(
            TableName: "LogRecords2",
            TableClass: PublishedTableClass.InsertOnlyFeed,
            SchemaVersion: 1,
            PartitionKey: "DateTime",
            StampColumn: "RecordCreationTimeUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["DateTime", "id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("GeotabId", ParquetType.String),
                new("DateTime", ParquetType.Timestamp),
                new("DeviceId", ParquetType.Int64),
                new("Latitude", ParquetType.Double),
                new("Longitude", ParquetType.Double),
                new("Speed", ParquetType.Float),
                new("RecordCreationTimeUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// StatusData2, class A: partitioned, inserted once by its feed.
        /// </summary>
        public static TableDeclaration StatusData2 { get; } = new(
            TableName: "StatusData2",
            TableClass: PublishedTableClass.InsertOnlyFeed,
            SchemaVersion: 1,
            PartitionKey: "DateTime",
            StampColumn: "RecordCreationTimeUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["DateTime", "id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("GeotabId", ParquetType.String),
                new("Data", ParquetType.Double),
                new("DateTime", ParquetType.Timestamp),
                new("DeviceId", ParquetType.Int64),
                new("DiagnosticId", ParquetType.Int64),
                new("RecordCreationTimeUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// FaultData2, class A: partitioned, inserted once by its feed.
        /// </summary>
        public static TableDeclaration FaultData2 { get; } = new(
            TableName: "FaultData2",
            TableClass: PublishedTableClass.InsertOnlyFeed,
            SchemaVersion: 1,
            PartitionKey: "DateTime",
            StampColumn: "RecordCreationTimeUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["DateTime", "id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("GeotabId", ParquetType.String),
                new("AmberWarningLamp", ParquetType.Boolean),
                new("ClassCode", ParquetType.String),
                new("ControllerId", ParquetType.String),
                new("ControllerName", ParquetType.String),
                new("Count", ParquetType.Int32),
                new("DateTime", ParquetType.Timestamp),
                new("DeviceId", ParquetType.Int64),
                new("DiagnosticId", ParquetType.Int64),
                new("DismissDateTime", ParquetType.Timestamp),
                new("DismissUserId", ParquetType.Int64),
                new("FailureModeCode", ParquetType.Int32),
                new("FailureModeId", ParquetType.String),
                new("FailureModeName", ParquetType.String),
                new("FaultLampState", ParquetType.String),
                new("FaultState", ParquetType.String),
                new("MalfunctionLamp", ParquetType.Boolean),
                new("ProtectWarningLamp", ParquetType.Boolean),
                new("RedStopLamp", ParquetType.Boolean),
                new("Severity", ParquetType.String),
                new("SourceAddress", ParquetType.Int32),
                new("RecordCreationTimeUtc", ParquetType.Timestamp),
                new("EffectOnComponent", ParquetType.String),
                new("FaultDescription", ParquetType.String),
                new("FlashCodeId", ParquetType.String),
                new("FlashCodeName", ParquetType.String),
                new("Recommendation", ParquetType.String),
                new("RiskOfBreakdown", ParquetType.Double),
            ]);

        /// <summary>
        /// BinaryData2, class A: partitioned, inserted once by its feed.
        /// </summary>
        public static TableDeclaration BinaryData2 { get; } = new(
            TableName: "BinaryData2",
            TableClass: PublishedTableClass.InsertOnlyFeed,
            SchemaVersion: 1,
            PartitionKey: "DateTime",
            StampColumn: "RecordCreationTimeUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["DateTime", "id"],
            SqlServerPagingKey: ["DateTime", "id"],
            Columns:
            [
                new("id", ParquetType.Uuid),
                new("GeotabId", ParquetType.String),
                new("BinaryType", ParquetType.String),
                new("ControllerId", ParquetType.String),
                new("Data", ParquetType.Bytes),
                new("DateTime", ParquetType.Timestamp),
                new("DeviceId", ParquetType.Int64),
                new("Version", ParquetType.Int64),
                new("RecordCreationTimeUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// AuditLogs2, class A: partitioned, inserted once by its feed.
        /// </summary>
        public static TableDeclaration AuditLogs2 { get; } = new(
            TableName: "AuditLogs2",
            TableClass: PublishedTableClass.InsertOnlyFeed,
            SchemaVersion: 1,
            PartitionKey: "DateTime",
            StampColumn: "RecordCreationTimeUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Uuid),
                new("GeotabId", ParquetType.String),
                new("Comment", ParquetType.String),
                new("DateTime", ParquetType.Timestamp),
                new("Name", ParquetType.String),
                new("UserName", ParquetType.String),
                new("Version", ParquetType.Int64),
                new("RecordCreationTimeUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// FaultDataLocations2, class L: partitioned, its locations filled in after the insert.
        /// </summary>
        public static TableDeclaration FaultDataLocations2 { get; } = new(
            TableName: "FaultDataLocations2",
            TableClass: PublishedTableClass.Location,
            SchemaVersion: 1,
            PartitionKey: "DateTime",
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["DateTime", "id"],
            SqlServerPagingKey: ["DateTime", "id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("DeviceId", ParquetType.Int64),
                new("DateTime", ParquetType.Timestamp),
                new("Latitude", ParquetType.Double),
                new("Longitude", ParquetType.Double),
                new("Speed", ParquetType.Float),
                new("Bearing", ParquetType.Float),
                new("Direction", ParquetType.String),
                new("LongLatProcessed", ParquetType.Boolean),
                new("LongLatReason", ParquetType.Int16),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// StatusDataLocations2, class L: partitioned, its locations filled in after the insert.
        /// </summary>
        public static TableDeclaration StatusDataLocations2 { get; } = new(
            TableName: "StatusDataLocations2",
            TableClass: PublishedTableClass.Location,
            SchemaVersion: 1,
            PartitionKey: "DateTime",
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["DateTime", "id"],
            SqlServerPagingKey: ["DateTime", "id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("DeviceId", ParquetType.Int64),
                new("DateTime", ParquetType.Timestamp),
                new("Latitude", ParquetType.Double),
                new("Longitude", ParquetType.Double),
                new("Speed", ParquetType.Float),
                new("Bearing", ParquetType.Float),
                new("Direction", ParquetType.String),
                new("LongLatProcessed", ParquetType.Boolean),
                new("LongLatReason", ParquetType.Int16),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// ChargeEvents2, class U: partitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration ChargeEvents2 { get; } = new(
            TableName: "ChargeEvents2",
            TableClass: PublishedTableClass.PartitionedUpsert,
            SchemaVersion: 1,
            PartitionKey: "StartTime",
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["StartTime", "id"],
            SqlServerPagingKey: ["StartTime", "id"],
            Columns:
            [
                new("id", ParquetType.Uuid),
                new("GeotabId", ParquetType.String),
                new("ChargeIsEstimated", ParquetType.Boolean),
                new("ChargeType", ParquetType.String),
                new("DeviceId", ParquetType.Int64),
                new("DurationTicks", ParquetType.Int64),
                new("EndStateOfCharge", ParquetType.Double),
                new("EnergyConsumedKwh", ParquetType.Double),
                new("EnergyUsedSinceLastChargeKwh", ParquetType.Double),
                new("Latitude", ParquetType.Double),
                new("Longitude", ParquetType.Double),
                new("MaxACVoltage", ParquetType.Double),
                new("MeasuredBatteryEnergyInKwh", ParquetType.Double),
                new("MeasuredBatteryEnergyOutKwh", ParquetType.Double),
                new("MeasuredOnBoardChargerEnergyInKwh", ParquetType.Double),
                new("MeasuredOnBoardChargerEnergyOutKwh", ParquetType.Double),
                new("PeakPowerKw", ParquetType.Double),
                new("StartStateOfCharge", ParquetType.Double),
                new("StartTime", ParquetType.Timestamp),
                new("TripStop", ParquetType.Timestamp),
                new("Version", ParquetType.Int64),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// DriverChanges2, class U: partitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration DriverChanges2 { get; } = new(
            TableName: "DriverChanges2",
            TableClass: PublishedTableClass.PartitionedUpsert,
            SchemaVersion: 1,
            PartitionKey: "DateTime",
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["DateTime", "id"],
            SqlServerPagingKey: ["DateTime", "id"],
            Columns:
            [
                new("id", ParquetType.Uuid),
                new("GeotabId", ParquetType.String),
                new("DateTime", ParquetType.Timestamp),
                new("DeviceId", ParquetType.Int64),
                new("DriverId", ParquetType.Int64),
                new("Type", ParquetType.String),
                new("Version", ParquetType.Int64),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// DutyStatusLogs2, class U: partitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration DutyStatusLogs2 { get; } = new(
            TableName: "DutyStatusLogs2",
            TableClass: PublishedTableClass.PartitionedUpsert,
            SchemaVersion: 1,
            PartitionKey: "DateTime",
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["DateTime", "id"],
            SqlServerPagingKey: ["DateTime", "id"],
            Columns:
            [
                new("id", ParquetType.Uuid),
                new("GeotabId", ParquetType.String),
                new("Annotations", ParquetType.String),
                new("CoDrivers", ParquetType.String),
                new("DateTime", ParquetType.Timestamp),
                new("DeferralMinutes", ParquetType.Int32),
                new("DeferralStatus", ParquetType.String),
                new("DeviceId", ParquetType.Int64),
                new("DistanceSinceValidCoordinates", ParquetType.Float),
                new("DriverId", ParquetType.Int64),
                new("EditDateTime", ParquetType.Timestamp),
                new("EditRequestedByUserId", ParquetType.Int64),
                new("EngineHours", ParquetType.Double),
                new("EventCheckSum", ParquetType.Int64),
                new("EventCode", ParquetType.Int32),
                new("EventRecordStatus", ParquetType.Int32),
                new("EventType", ParquetType.Int32),
                new("IsHidden", ParquetType.Boolean),
                new("IsIgnored", ParquetType.Boolean),
                new("IsTransitioning", ParquetType.Boolean),
                new("Location", ParquetType.String),
                new("LocationX", ParquetType.Double),
                new("LocationY", ParquetType.Double),
                new("Malfunction", ParquetType.String),
                new("Odometer", ParquetType.Double),
                new("Origin", ParquetType.String),
                new("ParentId", ParquetType.String),
                new("Sequence", ParquetType.Int64),
                new("State", ParquetType.String),
                new("Status", ParquetType.String),
                new("UserHosRuleSet", ParquetType.String),
                new("VerifyDateTime", ParquetType.Timestamp),
                new("Version", ParquetType.Int64),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// DVIRLogs2, class U: partitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration DVIRLogs2 { get; } = new(
            TableName: "DVIRLogs2",
            TableClass: PublishedTableClass.PartitionedUpsert,
            SchemaVersion: 1,
            PartitionKey: "DateTime",
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["DateTime", "id"],
            SqlServerPagingKey: ["DateTime", "id"],
            Columns:
            [
                new("id", ParquetType.Uuid),
                new("GeotabId", ParquetType.String),
                new("AuthorityAddress", ParquetType.String),
                new("AuthorityName", ParquetType.String),
                new("CertifiedByUserId", ParquetType.Int64),
                new("CertifiedDate", ParquetType.Timestamp),
                new("CertifyRemark", ParquetType.String),
                new("DateTime", ParquetType.Timestamp),
                new("DeviceId", ParquetType.Int64),
                new("DriverId", ParquetType.Int64),
                new("DriverRemark", ParquetType.String),
                new("DurationTicks", ParquetType.Int64),
                new("EngineHours", ParquetType.Float),
                new("IsSafeToOperate", ParquetType.Boolean),
                new("LoadHeight", ParquetType.Float),
                new("LoadWidth", ParquetType.Float),
                new("LocationLatitude", ParquetType.Double),
                new("LocationLongitude", ParquetType.Double),
                new("LogType", ParquetType.String),
                new("Odometer", ParquetType.Double),
                new("RepairDate", ParquetType.Timestamp),
                new("RepairedByUserId", ParquetType.Int64),
                new("RepairRemark", ParquetType.String),
                new("Version", ParquetType.Int64),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// DVIRDefects2, class U: partitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration DVIRDefects2 { get; } = new(
            TableName: "DVIRDefects2",
            TableClass: PublishedTableClass.PartitionedUpsert,
            SchemaVersion: 1,
            PartitionKey: "DVIRLogDateTime",
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["DVIRLogDateTime", "id"],
            SqlServerPagingKey: ["DVIRLogDateTime", "id"],
            Columns:
            [
                new("id", ParquetType.Uuid),
                new("GeotabId", ParquetType.String),
                new("DVIRLogId", ParquetType.Uuid),
                new("DVIRLogDateTime", ParquetType.Timestamp),
                new("DefectListAssetType", ParquetType.String),
                new("DefectListId", ParquetType.String),
                new("DefectListName", ParquetType.String),
                new("PartId", ParquetType.String),
                new("PartName", ParquetType.String),
                new("DefectId", ParquetType.String),
                new("DefectName", ParquetType.String),
                new("DefectSeverityId", ParquetType.Int16),
                new("RepairDateTime", ParquetType.Timestamp),
                new("RepairStatusId", ParquetType.Int16),
                new("RepairUserId", ParquetType.Int64),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// DVIRDefectRemarks2, class U: partitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration DVIRDefectRemarks2 { get; } = new(
            TableName: "DVIRDefectRemarks2",
            TableClass: PublishedTableClass.PartitionedUpsert,
            SchemaVersion: 1,
            PartitionKey: "DVIRLogDateTime",
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["DVIRLogDateTime", "id"],
            SqlServerPagingKey: ["DVIRLogDateTime", "id"],
            Columns:
            [
                new("id", ParquetType.Uuid),
                new("GeotabId", ParquetType.String),
                new("DVIRDefectId", ParquetType.Uuid),
                new("DVIRLogDateTime", ParquetType.Timestamp),
                new("DateTime", ParquetType.Timestamp),
                new("Remark", ParquetType.String),
                new("RemarkUserId", ParquetType.Int64),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// ExceptionEvents2, class U: partitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration ExceptionEvents2 { get; } = new(
            TableName: "ExceptionEvents2",
            TableClass: PublishedTableClass.PartitionedUpsert,
            SchemaVersion: 1,
            PartitionKey: "ActiveFrom",
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["ActiveFrom", "id"],
            SqlServerPagingKey: ["ActiveFrom", "id"],
            Columns:
            [
                new("id", ParquetType.Uuid),
                new("GeotabId", ParquetType.String),
                new("ActiveFrom", ParquetType.Timestamp),
                new("ActiveTo", ParquetType.Timestamp),
                new("DeviceId", ParquetType.Int64),
                new("Distance", ParquetType.Float),
                new("DriverId", ParquetType.Int64),
                new("DurationTicks", ParquetType.Int64),
                new("LastModifiedDateTime", ParquetType.Timestamp),
                new("RuleId", ParquetType.Int64),
                new("State", ParquetType.Int32),
                new("Version", ParquetType.Int64),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
                new("RuleGeotabId", ParquetType.String),
            ]);

        /// <summary>
        /// FuelAndEnergyUsed2, class U: partitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration FuelAndEnergyUsed2 { get; } = new(
            TableName: "FuelAndEnergyUsed2",
            TableClass: PublishedTableClass.PartitionedUpsert,
            SchemaVersion: 1,
            PartitionKey: "DateTime",
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["DateTime", "id"],
            SqlServerPagingKey: ["DateTime", "id"],
            Columns:
            [
                new("id", ParquetType.Uuid),
                new("GeotabId", ParquetType.String),
                new("DateTime", ParquetType.Timestamp),
                new("DeviceId", ParquetType.Int64),
                new("TotalEnergyUsedKwh", ParquetType.Double),
                new("TotalFuelUsed", ParquetType.Double),
                new("TotalIdlingEnergyUsedKwh", ParquetType.Double),
                new("TotalIdlingFuelUsedL", ParquetType.Double),
                new("Version", ParquetType.Int64),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// ShipmentLogs2, class U: partitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration ShipmentLogs2 { get; } = new(
            TableName: "ShipmentLogs2",
            TableClass: PublishedTableClass.PartitionedUpsert,
            SchemaVersion: 1,
            PartitionKey: "DateTime",
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["DateTime", "id"],
            SqlServerPagingKey: ["DateTime", "id"],
            Columns:
            [
                new("id", ParquetType.Uuid),
                new("GeotabId", ParquetType.String),
                new("ActiveFrom", ParquetType.Timestamp),
                new("ActiveTo", ParquetType.Timestamp),
                new("Commodity", ParquetType.String),
                new("DateTime", ParquetType.Timestamp),
                new("DeviceId", ParquetType.Int64),
                new("DocumentNumber", ParquetType.String),
                new("DriverId", ParquetType.Int64),
                new("ShipperName", ParquetType.String),
                new("Version", ParquetType.Int64),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// Trips2, class U: partitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration Trips2 { get; } = new(
            TableName: "Trips2",
            TableClass: PublishedTableClass.PartitionedUpsert,
            SchemaVersion: 1,
            PartitionKey: "Start",
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["DeviceId", "Start"],
            PostgreSqlPagingKey: ["Start", "id"],
            SqlServerPagingKey: ["Start", "id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("GeotabId", ParquetType.String),
                new("AfterHoursDistance", ParquetType.Float),
                new("AfterHoursDrivingDurationTicks", ParquetType.Int64),
                new("AfterHoursEnd", ParquetType.Boolean),
                new("AfterHoursStart", ParquetType.Boolean),
                new("AfterHoursStopDurationTicks", ParquetType.Int64),
                new("AverageSpeed", ParquetType.Float),
                new("DeletedDateTime", ParquetType.Timestamp),
                new("DeviceId", ParquetType.Int64),
                new("Distance", ParquetType.Float),
                new("DriverId", ParquetType.Int64),
                new("DrivingDurationTicks", ParquetType.Int64),
                new("IdlingDurationTicks", ParquetType.Int64),
                new("MaximumSpeed", ParquetType.Float),
                new("NextTripStart", ParquetType.Timestamp),
                new("SpeedRange1", ParquetType.Int32),
                new("SpeedRange1DurationTicks", ParquetType.Int64),
                new("SpeedRange2", ParquetType.Int32),
                new("SpeedRange2DurationTicks", ParquetType.Int64),
                new("SpeedRange3", ParquetType.Int32),
                new("SpeedRange3DurationTicks", ParquetType.Int64),
                new("Start", ParquetType.Timestamp),
                new("Stop", ParquetType.Timestamp),
                new("StopDurationTicks", ParquetType.Int64),
                new("StopPointX", ParquetType.Double),
                new("StopPointY", ParquetType.Double),
                new("WorkDistance", ParquetType.Float),
                new("WorkDrivingDurationTicks", ParquetType.Int64),
                new("WorkStopDurationTicks", ParquetType.Int64),
                new("EntityStatus", ParquetType.Int32),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
                new("EngineHours", ParquetType.Double),
                new("Odometer", ParquetType.Double),
            ]);

        /// <summary>
        /// Devices2, class R: unpartitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration Devices2 { get; } = new(
            TableName: "Devices2",
            TableClass: PublishedTableClass.Reference,
            SchemaVersion: 1,
            PartitionKey: null,
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("GeotabId", ParquetType.String),
                new("ActiveFrom", ParquetType.Timestamp),
                new("ActiveTo", ParquetType.Timestamp),
                new("Comment", ParquetType.String),
                new("DeviceType", ParquetType.String),
                new("Groups", ParquetType.String),
                new("LicensePlate", ParquetType.String),
                new("LicenseState", ParquetType.String),
                new("Name", ParquetType.String),
                new("ProductId", ParquetType.Int32),
                new("SerialNumber", ParquetType.String),
                new("VIN", ParquetType.String),
                new("EntityStatus", ParquetType.Int32),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
                new("TmpTrailerGeotabId", ParquetType.String),
                new("TmpTrailerId", ParquetType.Uuid),
                new("CustomProperties", ParquetType.String),
            ]);

        /// <summary>
        /// Diagnostics2, class R: unpartitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration Diagnostics2 { get; } = new(
            TableName: "Diagnostics2",
            TableClass: PublishedTableClass.Reference,
            SchemaVersion: 1,
            PartitionKey: null,
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["GeotabGUIDString"],
            PostgreSqlPagingKey: ["id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("GeotabId", ParquetType.String),
                new("GeotabGUIDString", ParquetType.String),
                new("HasShimId", ParquetType.Boolean),
                new("FormerShimGeotabGUIDString", ParquetType.String),
                new("ControllerId", ParquetType.String),
                new("DiagnosticCode", ParquetType.Int32),
                new("DiagnosticName", ParquetType.String),
                new("DiagnosticSourceId", ParquetType.String),
                new("DiagnosticSourceName", ParquetType.String),
                new("DiagnosticUnitOfMeasureId", ParquetType.String),
                new("DiagnosticUnitOfMeasureName", ParquetType.String),
                new("OBD2DTC", ParquetType.String),
                new("EntityStatus", ParquetType.Int32),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// Groups2, class R: unpartitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration Groups2 { get; } = new(
            TableName: "Groups2",
            TableClass: PublishedTableClass.Reference,
            SchemaVersion: 1,
            PartitionKey: null,
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["GeotabId"],
            PostgreSqlPagingKey: ["id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("GeotabId", ParquetType.String),
                new("Children", ParquetType.String),
                new("Color", ParquetType.String),
                new("Comments", ParquetType.String),
                new("Name", ParquetType.String),
                new("Reference", ParquetType.String),
                new("EntityStatus", ParquetType.Int32),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// Rules2, class R: unpartitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration Rules2 { get; } = new(
            TableName: "Rules2",
            TableClass: PublishedTableClass.Reference,
            SchemaVersion: 1,
            PartitionKey: null,
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["GeotabId"],
            PostgreSqlPagingKey: ["id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("GeotabId", ParquetType.String),
                new("ActiveFrom", ParquetType.Timestamp),
                new("ActiveTo", ParquetType.Timestamp),
                new("BaseType", ParquetType.String),
                new("Comment", ParquetType.String),
                new("Condition", ParquetType.String),
                new("Groups", ParquetType.String),
                new("Name", ParquetType.String),
                new("Version", ParquetType.Int64),
                new("EntityStatus", ParquetType.Int32),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// Users2, class R: unpartitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration Users2 { get; } = new(
            TableName: "Users2",
            TableClass: PublishedTableClass.Reference,
            SchemaVersion: 1,
            PartitionKey: null,
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("GeotabId", ParquetType.String),
                new("ActiveFrom", ParquetType.Timestamp),
                new("ActiveTo", ParquetType.Timestamp),
                new("CompanyGroups", ParquetType.String),
                new("EmployeeNo", ParquetType.String),
                new("FirstName", ParquetType.String),
                new("HosRuleSet", ParquetType.String),
                new("IsDriver", ParquetType.Boolean),
                new("LastAccessDate", ParquetType.Timestamp),
                new("LastName", ParquetType.String),
                new("Name", ParquetType.String),
                new("EntityStatus", ParquetType.Int32),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
                new("Designation", ParquetType.String),
            ]);

        /// <summary>
        /// Zones2, class R: unpartitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration Zones2 { get; } = new(
            TableName: "Zones2",
            TableClass: PublishedTableClass.Reference,
            SchemaVersion: 1,
            PartitionKey: null,
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("GeotabId", ParquetType.String),
                new("ActiveFrom", ParquetType.Timestamp),
                new("ActiveTo", ParquetType.Timestamp),
                new("CentroidLatitude", ParquetType.Double),
                new("CentroidLongitude", ParquetType.Double),
                new("Comment", ParquetType.String),
                new("Displayed", ParquetType.Boolean),
                new("ExternalReference", ParquetType.String),
                new("Groups", ParquetType.String),
                new("MustIdentifyStops", ParquetType.Boolean),
                new("Name", ParquetType.String),
                new("Points", ParquetType.String),
                new("ZoneTypeIds", ParquetType.String),
                new("Version", ParquetType.Int64),
                new("EntityStatus", ParquetType.Int32),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// ZoneTypes2, class R: unpartitioned, inserted or updated through a merge.
        /// </summary>
        public static TableDeclaration ZoneTypes2 { get; } = new(
            TableName: "ZoneTypes2",
            TableClass: PublishedTableClass.Reference,
            SchemaVersion: 1,
            PartitionKey: null,
            StampColumn: "RecordLastChangedUtc",
            MergeKey: ["GeotabId"],
            PostgreSqlPagingKey: ["id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("GeotabId", ParquetType.String),
                new("Comment", ParquetType.String),
                new("Name", ParquetType.String),
                new("EntityStatus", ParquetType.Int32),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// DeviceStatusInfo2, class S: unpartitioned, published as whole-table snapshots.
        /// </summary>
        public static TableDeclaration DeviceStatusInfo2 { get; } = new(
            TableName: "DeviceStatusInfo2",
            TableClass: PublishedTableClass.FullExport,
            SchemaVersion: 1,
            PartitionKey: null,
            StampColumn: null,
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("GeotabId", ParquetType.String),
                new("Bearing", ParquetType.Double),
                new("CurrentStateDuration", ParquetType.String),
                new("DateTime", ParquetType.Timestamp),
                new("DeviceId", ParquetType.Int64),
                new("DriverId", ParquetType.Int64),
                new("IsDeviceCommunicating", ParquetType.Boolean),
                new("IsDriving", ParquetType.Boolean),
                new("IsHistoricLastDriver", ParquetType.Boolean),
                new("Latitude", ParquetType.Double),
                new("Longitude", ParquetType.Double),
                new("Speed", ParquetType.Float),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// DutyStatusAvailabilities2, class S: unpartitioned, published as whole-table snapshots.
        /// </summary>
        public static TableDeclaration DutyStatusAvailabilities2 { get; } = new(
            TableName: "DutyStatusAvailabilities2",
            TableClass: PublishedTableClass.FullExport,
            SchemaVersion: 1,
            PartitionKey: null,
            StampColumn: null,
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("GeotabId", ParquetType.String),
                new("DriverId", ParquetType.Int64),
                new("CycleAvailabilities", ParquetType.String),
                new("CycleDrivingTicks", ParquetType.Int64),
                new("CycleTicks", ParquetType.Int64),
                new("CycleRestTicks", ParquetType.Int64),
                new("DrivingBreakDurationTicks", ParquetType.Int64),
                new("DrivingTicks", ParquetType.Int64),
                new("DutyTicks", ParquetType.Int64),
                new("DutySinceCycleRestTicks", ParquetType.Int64),
                new("Is16HourExemptionAvailable", ParquetType.Boolean),
                new("IsAdverseDrivingApplied", ParquetType.Boolean),
                new("IsAdverseDrivingExemptionAvailable", ParquetType.Boolean),
                new("IsOffDutyDeferralExemptionAvailable", ParquetType.Boolean),
                new("IsRailroadExemptionAvailable", ParquetType.Boolean),
                new("Recap", ParquetType.String),
                new("RestTicks", ParquetType.Int64),
                new("WorkdayTicks", ParquetType.Int64),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// DiagnosticIds2, class S: unpartitioned, published as whole-table snapshots.
        /// </summary>
        public static TableDeclaration DiagnosticIds2 { get; } = new(
            TableName: "DiagnosticIds2",
            TableClass: PublishedTableClass.FullExport,
            SchemaVersion: 1,
            PartitionKey: null,
            StampColumn: null,
            MergeKey: ["GeotabGUIDString", "GeotabId"],
            PostgreSqlPagingKey: ["id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int64),
                new("GeotabGUIDString", ParquetType.String),
                new("GeotabId", ParquetType.String),
                new("HasShimId", ParquetType.Boolean),
                new("FormerShimGeotabGUIDString", ParquetType.String),
                new("RecordLastChangedUtc", ParquetType.Timestamp),
            ]);

        /// <summary>
        /// DefectSeverities2, class S: unpartitioned, published as whole-table snapshots.
        /// </summary>
        public static TableDeclaration DefectSeverities2 { get; } = new(
            TableName: "DefectSeverities2",
            TableClass: PublishedTableClass.FullExport,
            SchemaVersion: 1,
            PartitionKey: null,
            StampColumn: null,
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int16),
                new("Name", ParquetType.String),
            ]);

        /// <summary>
        /// RepairStatuses2, class S: unpartitioned, published as whole-table snapshots.
        /// </summary>
        public static TableDeclaration RepairStatuses2 { get; } = new(
            TableName: "RepairStatuses2",
            TableClass: PublishedTableClass.FullExport,
            SchemaVersion: 1,
            PartitionKey: null,
            StampColumn: null,
            MergeKey: ["id"],
            PostgreSqlPagingKey: ["id"],
            SqlServerPagingKey: ["id"],
            Columns:
            [
                new("id", ParquetType.Int16),
                new("Name", ParquetType.String),
            ]);

        /// <summary>
        /// Every declaration: the 24 streamed tables in the stream catalog's order, then the 5 snapshot tables.
        /// </summary>
        public static IReadOnlyList<TableDeclaration> All { get; } =
        [
            LogRecords2,
            StatusData2,
            FaultData2,
            BinaryData2,
            AuditLogs2,
            FaultDataLocations2,
            StatusDataLocations2,
            ChargeEvents2,
            DriverChanges2,
            DutyStatusLogs2,
            DVIRLogs2,
            DVIRDefects2,
            DVIRDefectRemarks2,
            ExceptionEvents2,
            FuelAndEnergyUsed2,
            ShipmentLogs2,
            Trips2,
            Devices2,
            Diagnostics2,
            Groups2,
            Rules2,
            Users2,
            Zones2,
            ZoneTypes2,
            DeviceStatusInfo2,
            DutyStatusAvailabilities2,
            DiagnosticIds2,
            DefectSeverities2,
            RepairStatuses2,
        ];
    }
}
