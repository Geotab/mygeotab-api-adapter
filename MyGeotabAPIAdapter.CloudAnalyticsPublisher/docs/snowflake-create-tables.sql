-- The Snowflake tables that the Cloud Analytics Publisher's files load into: one per published table, then the
-- publication log. Run it in the database and schema that your pipes load into, before you create the pipes.
--
-- It's generated from the publisher's table declarations, the same ones that write the files, and a unit test
-- keeps it equal to them, so don't edit it by hand.
--
-- Every column is nullable, so a file without a column that a later release adds still loads. Names are
-- unquoted, so Snowflake stores them in upper case, and the pipes' MATCH_BY_COLUMN_NAME = CASE_INSENSITIVE
-- matches them with the files' names. A name that's a Snowflake keyword is quoted in upper case, which names the
-- same column. Timestamps are TIMESTAMP_LTZ because the files hold UTC instants: a plain TIMESTAMP column is
-- TIMESTAMP_NTZ by default, and a value loaded into one may be converted through the session's time zone.

CREATE TABLE IF NOT EXISTS LogRecords2 (
    id NUMBER(38,0),
    GeotabId VARCHAR,
    DateTime TIMESTAMP_LTZ,
    DeviceId NUMBER(38,0),
    Latitude FLOAT,
    Longitude FLOAT,
    Speed FLOAT,
    RecordCreationTimeUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS StatusData2 (
    id NUMBER(38,0),
    GeotabId VARCHAR,
    Data FLOAT,
    DateTime TIMESTAMP_LTZ,
    DeviceId NUMBER(38,0),
    DiagnosticId NUMBER(38,0),
    RecordCreationTimeUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS FaultData2 (
    id NUMBER(38,0),
    GeotabId VARCHAR,
    AmberWarningLamp BOOLEAN,
    ClassCode VARCHAR,
    ControllerId VARCHAR,
    ControllerName VARCHAR,
    Count NUMBER(38,0),
    DateTime TIMESTAMP_LTZ,
    DeviceId NUMBER(38,0),
    DiagnosticId NUMBER(38,0),
    DismissDateTime TIMESTAMP_LTZ,
    DismissUserId NUMBER(38,0),
    FailureModeCode NUMBER(38,0),
    FailureModeId VARCHAR,
    FailureModeName VARCHAR,
    FaultLampState VARCHAR,
    FaultState VARCHAR,
    MalfunctionLamp BOOLEAN,
    ProtectWarningLamp BOOLEAN,
    RedStopLamp BOOLEAN,
    Severity VARCHAR,
    SourceAddress NUMBER(38,0),
    RecordCreationTimeUtc TIMESTAMP_LTZ,
    EffectOnComponent VARCHAR,
    FaultDescription VARCHAR,
    FlashCodeId VARCHAR,
    FlashCodeName VARCHAR,
    Recommendation VARCHAR,
    RiskOfBreakdown FLOAT,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS BinaryData2 (
    id VARCHAR,
    GeotabId VARCHAR,
    BinaryType VARCHAR,
    ControllerId VARCHAR,
    Data BINARY,
    DateTime TIMESTAMP_LTZ,
    DeviceId NUMBER(38,0),
    Version NUMBER(38,0),
    RecordCreationTimeUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS AuditLogs2 (
    id VARCHAR,
    GeotabId VARCHAR,
    Comment VARCHAR,
    DateTime TIMESTAMP_LTZ,
    Name VARCHAR,
    UserName VARCHAR,
    Version NUMBER(38,0),
    RecordCreationTimeUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS FaultDataLocations2 (
    id NUMBER(38,0),
    DeviceId NUMBER(38,0),
    DateTime TIMESTAMP_LTZ,
    Latitude FLOAT,
    Longitude FLOAT,
    Speed FLOAT,
    Bearing FLOAT,
    Direction VARCHAR,
    LongLatProcessed BOOLEAN,
    LongLatReason NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS StatusDataLocations2 (
    id NUMBER(38,0),
    DeviceId NUMBER(38,0),
    DateTime TIMESTAMP_LTZ,
    Latitude FLOAT,
    Longitude FLOAT,
    Speed FLOAT,
    Bearing FLOAT,
    Direction VARCHAR,
    LongLatProcessed BOOLEAN,
    LongLatReason NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS ChargeEvents2 (
    id VARCHAR,
    GeotabId VARCHAR,
    ChargeIsEstimated BOOLEAN,
    ChargeType VARCHAR,
    DeviceId NUMBER(38,0),
    DurationTicks NUMBER(38,0),
    EndStateOfCharge FLOAT,
    EnergyConsumedKwh FLOAT,
    EnergyUsedSinceLastChargeKwh FLOAT,
    Latitude FLOAT,
    Longitude FLOAT,
    MaxACVoltage FLOAT,
    MeasuredBatteryEnergyInKwh FLOAT,
    MeasuredBatteryEnergyOutKwh FLOAT,
    MeasuredOnBoardChargerEnergyInKwh FLOAT,
    MeasuredOnBoardChargerEnergyOutKwh FLOAT,
    PeakPowerKw FLOAT,
    StartStateOfCharge FLOAT,
    StartTime TIMESTAMP_LTZ,
    TripStop TIMESTAMP_LTZ,
    Version NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS DriverChanges2 (
    id VARCHAR,
    GeotabId VARCHAR,
    DateTime TIMESTAMP_LTZ,
    DeviceId NUMBER(38,0),
    DriverId NUMBER(38,0),
    Type VARCHAR,
    Version NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS DutyStatusLogs2 (
    id VARCHAR,
    GeotabId VARCHAR,
    Annotations VARCHAR,
    CoDrivers VARCHAR,
    DateTime TIMESTAMP_LTZ,
    DeferralMinutes NUMBER(38,0),
    DeferralStatus VARCHAR,
    DeviceId NUMBER(38,0),
    DistanceSinceValidCoordinates FLOAT,
    DriverId NUMBER(38,0),
    EditDateTime TIMESTAMP_LTZ,
    EditRequestedByUserId NUMBER(38,0),
    EngineHours FLOAT,
    EventCheckSum NUMBER(38,0),
    EventCode NUMBER(38,0),
    EventRecordStatus NUMBER(38,0),
    EventType NUMBER(38,0),
    IsHidden BOOLEAN,
    IsIgnored BOOLEAN,
    IsTransitioning BOOLEAN,
    Location VARCHAR,
    LocationX FLOAT,
    LocationY FLOAT,
    Malfunction VARCHAR,
    Odometer FLOAT,
    Origin VARCHAR,
    ParentId VARCHAR,
    Sequence NUMBER(38,0),
    State VARCHAR,
    Status VARCHAR,
    UserHosRuleSet VARCHAR,
    VerifyDateTime TIMESTAMP_LTZ,
    Version NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS DVIRLogs2 (
    id VARCHAR,
    GeotabId VARCHAR,
    AuthorityAddress VARCHAR,
    AuthorityName VARCHAR,
    CertifiedByUserId NUMBER(38,0),
    CertifiedDate TIMESTAMP_LTZ,
    CertifyRemark VARCHAR,
    DateTime TIMESTAMP_LTZ,
    DeviceId NUMBER(38,0),
    DriverId NUMBER(38,0),
    DriverRemark VARCHAR,
    DurationTicks NUMBER(38,0),
    EngineHours FLOAT,
    IsSafeToOperate BOOLEAN,
    LoadHeight FLOAT,
    LoadWidth FLOAT,
    LocationLatitude FLOAT,
    LocationLongitude FLOAT,
    LogType VARCHAR,
    Odometer FLOAT,
    RepairDate TIMESTAMP_LTZ,
    RepairedByUserId NUMBER(38,0),
    RepairRemark VARCHAR,
    Version NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS DVIRDefects2 (
    id VARCHAR,
    GeotabId VARCHAR,
    DVIRLogId VARCHAR,
    DVIRLogDateTime TIMESTAMP_LTZ,
    DefectListAssetType VARCHAR,
    DefectListId VARCHAR,
    DefectListName VARCHAR,
    PartId VARCHAR,
    PartName VARCHAR,
    DefectId VARCHAR,
    DefectName VARCHAR,
    DefectSeverityId NUMBER(38,0),
    RepairDateTime TIMESTAMP_LTZ,
    RepairStatusId NUMBER(38,0),
    RepairUserId NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS DVIRDefectRemarks2 (
    id VARCHAR,
    GeotabId VARCHAR,
    DVIRDefectId VARCHAR,
    DVIRLogDateTime TIMESTAMP_LTZ,
    DateTime TIMESTAMP_LTZ,
    Remark VARCHAR,
    RemarkUserId NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS ExceptionEvents2 (
    id VARCHAR,
    GeotabId VARCHAR,
    ActiveFrom TIMESTAMP_LTZ,
    ActiveTo TIMESTAMP_LTZ,
    DeviceId NUMBER(38,0),
    Distance FLOAT,
    DriverId NUMBER(38,0),
    DurationTicks NUMBER(38,0),
    LastModifiedDateTime TIMESTAMP_LTZ,
    RuleId NUMBER(38,0),
    State NUMBER(38,0),
    Version NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    RuleGeotabId VARCHAR,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS FuelAndEnergyUsed2 (
    id VARCHAR,
    GeotabId VARCHAR,
    DateTime TIMESTAMP_LTZ,
    DeviceId NUMBER(38,0),
    TotalEnergyUsedKwh FLOAT,
    TotalFuelUsed FLOAT,
    TotalIdlingEnergyUsedKwh FLOAT,
    TotalIdlingFuelUsedL FLOAT,
    Version NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS ShipmentLogs2 (
    id VARCHAR,
    GeotabId VARCHAR,
    ActiveFrom TIMESTAMP_LTZ,
    ActiveTo TIMESTAMP_LTZ,
    Commodity VARCHAR,
    DateTime TIMESTAMP_LTZ,
    DeviceId NUMBER(38,0),
    DocumentNumber VARCHAR,
    DriverId NUMBER(38,0),
    ShipperName VARCHAR,
    Version NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS Trips2 (
    id NUMBER(38,0),
    GeotabId VARCHAR,
    AfterHoursDistance FLOAT,
    AfterHoursDrivingDurationTicks NUMBER(38,0),
    AfterHoursEnd BOOLEAN,
    AfterHoursStart BOOLEAN,
    AfterHoursStopDurationTicks NUMBER(38,0),
    AverageSpeed FLOAT,
    DeletedDateTime TIMESTAMP_LTZ,
    DeviceId NUMBER(38,0),
    Distance FLOAT,
    DriverId NUMBER(38,0),
    DrivingDurationTicks NUMBER(38,0),
    IdlingDurationTicks NUMBER(38,0),
    MaximumSpeed FLOAT,
    NextTripStart TIMESTAMP_LTZ,
    SpeedRange1 NUMBER(38,0),
    SpeedRange1DurationTicks NUMBER(38,0),
    SpeedRange2 NUMBER(38,0),
    SpeedRange2DurationTicks NUMBER(38,0),
    SpeedRange3 NUMBER(38,0),
    SpeedRange3DurationTicks NUMBER(38,0),
    "START" TIMESTAMP_LTZ,
    Stop TIMESTAMP_LTZ,
    StopDurationTicks NUMBER(38,0),
    StopPointX FLOAT,
    StopPointY FLOAT,
    WorkDistance FLOAT,
    WorkDrivingDurationTicks NUMBER(38,0),
    WorkStopDurationTicks NUMBER(38,0),
    EntityStatus NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    EngineHours FLOAT,
    Odometer FLOAT,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS Devices2 (
    id NUMBER(38,0),
    GeotabId VARCHAR,
    ActiveFrom TIMESTAMP_LTZ,
    ActiveTo TIMESTAMP_LTZ,
    Comment VARCHAR,
    DeviceType VARCHAR,
    Groups VARCHAR,
    LicensePlate VARCHAR,
    LicenseState VARCHAR,
    Name VARCHAR,
    ProductId NUMBER(38,0),
    SerialNumber VARCHAR,
    VIN VARCHAR,
    EntityStatus NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    TmpTrailerGeotabId VARCHAR,
    TmpTrailerId VARCHAR,
    CustomProperties VARCHAR,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS Diagnostics2 (
    id NUMBER(38,0),
    GeotabId VARCHAR,
    GeotabGUIDString VARCHAR,
    HasShimId BOOLEAN,
    FormerShimGeotabGUIDString VARCHAR,
    ControllerId VARCHAR,
    DiagnosticCode NUMBER(38,0),
    DiagnosticName VARCHAR,
    DiagnosticSourceId VARCHAR,
    DiagnosticSourceName VARCHAR,
    DiagnosticUnitOfMeasureId VARCHAR,
    DiagnosticUnitOfMeasureName VARCHAR,
    OBD2DTC VARCHAR,
    EntityStatus NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS Groups2 (
    id NUMBER(38,0),
    GeotabId VARCHAR,
    Children VARCHAR,
    Color VARCHAR,
    Comments VARCHAR,
    Name VARCHAR,
    Reference VARCHAR,
    EntityStatus NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS Rules2 (
    id NUMBER(38,0),
    GeotabId VARCHAR,
    ActiveFrom TIMESTAMP_LTZ,
    ActiveTo TIMESTAMP_LTZ,
    BaseType VARCHAR,
    Comment VARCHAR,
    Condition VARCHAR,
    Groups VARCHAR,
    Name VARCHAR,
    Version NUMBER(38,0),
    EntityStatus NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS Users2 (
    id NUMBER(38,0),
    GeotabId VARCHAR,
    ActiveFrom TIMESTAMP_LTZ,
    ActiveTo TIMESTAMP_LTZ,
    CompanyGroups VARCHAR,
    EmployeeNo VARCHAR,
    FirstName VARCHAR,
    HosRuleSet VARCHAR,
    IsDriver BOOLEAN,
    LastAccessDate TIMESTAMP_LTZ,
    LastName VARCHAR,
    Name VARCHAR,
    EntityStatus NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    Designation VARCHAR,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS Zones2 (
    id NUMBER(38,0),
    GeotabId VARCHAR,
    ActiveFrom TIMESTAMP_LTZ,
    ActiveTo TIMESTAMP_LTZ,
    CentroidLatitude FLOAT,
    CentroidLongitude FLOAT,
    Comment VARCHAR,
    Displayed BOOLEAN,
    ExternalReference VARCHAR,
    Groups VARCHAR,
    MustIdentifyStops BOOLEAN,
    Name VARCHAR,
    Points VARCHAR,
    ZoneTypeIds VARCHAR,
    Version NUMBER(38,0),
    EntityStatus NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS ZoneTypes2 (
    id NUMBER(38,0),
    GeotabId VARCHAR,
    Comment VARCHAR,
    Name VARCHAR,
    EntityStatus NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS DeviceStatusInfo2 (
    id NUMBER(38,0),
    GeotabId VARCHAR,
    Bearing FLOAT,
    CurrentStateDuration VARCHAR,
    DateTime TIMESTAMP_LTZ,
    DeviceId NUMBER(38,0),
    DriverId NUMBER(38,0),
    IsDeviceCommunicating BOOLEAN,
    IsDriving BOOLEAN,
    IsHistoricLastDriver BOOLEAN,
    Latitude FLOAT,
    Longitude FLOAT,
    Speed FLOAT,
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS DutyStatusAvailabilities2 (
    id NUMBER(38,0),
    GeotabId VARCHAR,
    DriverId NUMBER(38,0),
    CycleAvailabilities VARCHAR,
    CycleDrivingTicks NUMBER(38,0),
    CycleTicks NUMBER(38,0),
    CycleRestTicks NUMBER(38,0),
    DrivingBreakDurationTicks NUMBER(38,0),
    DrivingTicks NUMBER(38,0),
    DutyTicks NUMBER(38,0),
    DutySinceCycleRestTicks NUMBER(38,0),
    Is16HourExemptionAvailable BOOLEAN,
    IsAdverseDrivingApplied BOOLEAN,
    IsAdverseDrivingExemptionAvailable BOOLEAN,
    IsOffDutyDeferralExemptionAvailable BOOLEAN,
    IsRailroadExemptionAvailable BOOLEAN,
    Recap VARCHAR,
    RestTicks NUMBER(38,0),
    WorkdayTicks NUMBER(38,0),
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS DiagnosticIds2 (
    id NUMBER(38,0),
    GeotabGUIDString VARCHAR,
    GeotabId VARCHAR,
    HasShimId BOOLEAN,
    FormerShimGeotabGUIDString VARCHAR,
    RecordLastChangedUtc TIMESTAMP_LTZ,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS DefectSeverities2 (
    id NUMBER(38,0),
    Name VARCHAR,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS RepairStatuses2 (
    id NUMBER(38,0),
    Name VARCHAR,
    _publisher_generation NUMBER(38,0),
    _publisher_position NUMBER(38,0),
    _publisher_kind VARCHAR,
    _publisher_source VARCHAR
);

CREATE TABLE IF NOT EXISTS publication_log (
    log_number NUMBER(38,0),
    event_number NUMBER(38,0),
    event VARCHAR,
    recorded_utc TIMESTAMP_LTZ,
    generation NUMBER(38,0),
    generation_token VARCHAR,
    source VARCHAR,
    table_name VARCHAR,
    kind VARCHAR,
    schema_version NUMBER(38,0),
    file_path VARCHAR,
    position_first NUMBER(38,0),
    position_last NUMBER(38,0),
    row_count NUMBER(38,0),
    key_from TIMESTAMP_LTZ,
    key_to TIMESTAMP_LTZ,
    reason VARCHAR,
    detail VARCHAR
);
