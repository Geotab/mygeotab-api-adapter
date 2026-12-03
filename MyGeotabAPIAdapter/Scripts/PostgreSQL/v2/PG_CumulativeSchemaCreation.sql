-- ================================================================================
-- DATABASE TYPE: PostgreSQL
-- 
-- NOTES: 
--   1: This script applies to the MyGeotab API Adapter database starting with
--	    application version 3.0.0.0. It does not apply to earlier versions of the
--      application. 
--   2: This script will be updated with future schema changes such that someone
--      starting with a future version of the application can use this script as a
--      starting point without having to apply any earlier cumulative updates.
--   3: Be sure to connect to the "geotabadapterdb" before executing. 
--
-- DESCRIPTION: 
--   This script is intended for use in creating the database schema in an empty 
--   database starting from version 3.0.0.0 of the MyGeotab API Adapter and including
--   any cumulative schema changes up to the current application version at time of
--   download.
-- ================================================================================


/*** [START] Part 1: Install required extensions ***/ 
--
-- Name: pg_stat_statements; Type: EXTENSION; Schema: -; Owner: -
--

CREATE EXTENSION IF NOT EXISTS pg_stat_statements WITH SCHEMA public;


--
-- Name: EXTENSION pg_stat_statements; Type: COMMENT; Schema: -; Owner: 
--

COMMENT ON EXTENSION pg_stat_statements IS 'track planning and execution statistics of all SQL statements executed';


--
-- Name: pgstattuple; Type: EXTENSION; Schema: -; Owner: -
--

CREATE EXTENSION IF NOT EXISTS pgstattuple WITH SCHEMA public;


--
-- Name: EXTENSION pgstattuple; Type: COMMENT; Schema: -; Owner: 
--

COMMENT ON EXTENSION pgstattuple IS 'show tuple-level statistics';
/*** [END] Part 1: Install required extensions ***/ 



/*** [START] Part 2: pgAdmin-Generated Script (tables, sequences, views) ***/ 
--
-- PostgreSQL database dump
--

-- Dumped from database version 16.0
-- Dumped by pg_dump version 16.0

SET statement_timeout = 0;
SET lock_timeout = 0;
SET idle_in_transaction_session_timeout = 0;
SET client_encoding = 'UTF8';
SET standard_conforming_strings = on;
SELECT pg_catalog.set_config('search_path', '', false);
SET check_function_bodies = false;
SET xmloption = content;
SET client_min_messages = warning;
SET row_security = off;

SET default_tablespace = '';

--
-- Name: BinaryData2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."BinaryData2" (
    id uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "BinaryType" character varying(50),
    "ControllerId" character varying(50) NOT NULL,
    "Data" bytea NOT NULL,
    "DateTime" timestamp without time zone NOT NULL,
    "DeviceId" bigint NOT NULL,
    "Version" bigint,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL
)
PARTITION BY RANGE ("DateTime");


ALTER TABLE public."BinaryData2" OWNER TO geotabadapter_client;

--
-- Name: ChargeEvents2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."ChargeEvents2" (
    id uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "ChargeIsEstimated" boolean NOT NULL,
    "ChargeType" character varying(50) NOT NULL,
    "DeviceId" bigint NOT NULL,
    "DurationTicks" bigint NOT NULL,
    "EndStateOfCharge" double precision,
    "EnergyConsumedKwh" double precision,
    "EnergyUsedSinceLastChargeKwh" double precision,
    "Latitude" double precision,
    "Longitude" double precision,
    "MaxACVoltage" double precision,
    "MeasuredBatteryEnergyInKwh" double precision,
    "MeasuredBatteryEnergyOutKwh" double precision,
    "MeasuredOnBoardChargerEnergyInKwh" double precision,
    "MeasuredOnBoardChargerEnergyOutKwh" double precision,
    "PeakPowerKw" double precision,
    "StartStateOfCharge" double precision,
    "StartTime" timestamp without time zone NOT NULL,
    "TripStop" timestamp without time zone,
    "Version" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
)
PARTITION BY RANGE ("StartTime");


ALTER TABLE public."ChargeEvents2" OWNER TO geotabadapter_client;

SET default_table_access_method = heap;

--
-- Name: DBMaintenanceLogs2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."DBMaintenanceLogs2" (
    id bigint NOT NULL,
    "MaintenanceTypeId" smallint NOT NULL,
    "StartTimeUtc" timestamp without time zone NOT NULL,
    "EndTimeUtc" timestamp without time zone,
    "Success" boolean,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."DBMaintenanceLogs2" OWNER TO geotabadapter_client;

--
-- Name: DBMaintenanceLogs2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."DBMaintenanceLogs2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."DBMaintenanceLogs2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: DBMaintenanceLogs2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."DBMaintenanceLogs2_id_seq" OWNED BY public."DBMaintenanceLogs2".id;


--
-- Name: DBPartitionInfo2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."DBPartitionInfo2"
(
	id bigint NOT NULL,
    "InitialMinDateTimeUTC" timestamp without time zone NOT NULL,
	"InitialPartitionInterval" character varying(50) COLLATE pg_catalog."default" NOT NULL,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."DBPartitionInfo2" OWNER to geotabadapter_client;

--
-- Name: DBPartitionInfo2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."DBPartitionInfo2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."DBPartitionInfo2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: DBPartitionInfo2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."DBPartitionInfo2_id_seq" OWNED BY public."DBPartitionInfo2".id;

--
-- Name: Devices2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."Devices2" (
    id bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "ActiveFrom" timestamp without time zone,
    "ActiveTo" timestamp without time zone,
    "Comment" character varying(1024),
    "DeviceType" character varying(50) NOT NULL,
    "Groups" text,
    "LicensePlate" character varying(50),
    "LicenseState" character varying(50),
    "Name" character varying(100) NOT NULL,
    "ProductId" integer,
    "SerialNumber" character varying(12),
    "VIN" character varying(50),
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."Devices2" OWNER TO geotabadapter_client;

--
-- Name: DiagnosticIds2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."DiagnosticIds2" (
    id bigint NOT NULL,
    "GeotabGUIDString" character varying(100) NOT NULL,
    "GeotabId" character varying(100) NOT NULL,
    "HasShimId" boolean NOT NULL,
    "FormerShimGeotabGUIDString" character varying(100),
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."DiagnosticIds2" OWNER TO geotabadapter_client;

--
-- Name: DiagnosticIds2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."DiagnosticIds2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."DiagnosticIds2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: DiagnosticIds2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."DiagnosticIds2_id_seq" OWNED BY public."DiagnosticIds2".id;


--
-- Name: Diagnostics2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."Diagnostics2" (
    id bigint NOT NULL,
    "GeotabId" character varying(100) NOT NULL,
    "GeotabGUIDString" character varying(100) NOT NULL,
    "HasShimId" boolean NOT NULL,
    "FormerShimGeotabGUIDString" character varying(100),
    "ControllerId" character varying(100),
    "DiagnosticCode" integer,
    "DiagnosticName" character varying(255) NOT NULL,
    "DiagnosticSourceId" character varying(50) NOT NULL,
    "DiagnosticSourceName" character varying(255) NOT NULL,
    "DiagnosticUnitOfMeasureId" character varying(50) NOT NULL,
    "DiagnosticUnitOfMeasureName" character varying(255) NOT NULL,
    "OBD2DTC" character varying(50),
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."Diagnostics2" OWNER TO geotabadapter_client;

--
-- Name: Diagnostics2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."Diagnostics2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."Diagnostics2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: Diagnostics2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."Diagnostics2_id_seq" OWNED BY public."Diagnostics2".id;


--
-- Name: DriverChanges2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."DriverChanges2" (
    id uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "DateTime" timestamp without time zone NOT NULL,
    "DeviceId" bigint NOT NULL,
    "DriverId" bigint,
    "Type" character varying(50) NOT NULL,
    "Version" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
)
PARTITION BY RANGE ("DateTime");


ALTER TABLE public."DriverChanges2" OWNER TO geotabadapter_client;

--
-- Name: EntityMetadata2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."EntityMetadata2" (
    id bigint NOT NULL,
    "DeviceId" bigint NOT NULL,
    "DateTime" timestamp without time zone NOT NULL,
    "EntityType" smallint NOT NULL,
    "EntityId" bigint NOT NULL,
    "IsDeleted" boolean DEFAULT false,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL
)
PARTITION BY RANGE ("DateTime");


ALTER TABLE public."EntityMetadata2" OWNER TO geotabadapter_client;

--
-- Name: EntityMetadata2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."EntityMetadata2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."EntityMetadata2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: EntityMetadata2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."EntityMetadata2_id_seq" OWNED BY public."EntityMetadata2".id;


--
-- Name: ExceptionEvents2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."ExceptionEvents2" (
    id uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "ActiveFrom" timestamp without time zone NOT NULL,
    "ActiveTo" timestamp without time zone,
    "DeviceId" bigint NOT NULL,
    "Distance" real,
    "DriverId" bigint,
    "DurationTicks" bigint,
    "LastModifiedDateTime" timestamp without time zone,
    "RuleId" bigint NOT NULL,
    "State" integer,
    "Version" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL,
    "RuleGeotabId" character varying(50)
)
PARTITION BY RANGE ("ActiveFrom");


ALTER TABLE public."ExceptionEvents2" OWNER TO geotabadapter_client;

--
-- Name: ExceptionEvents2PendingRules; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."ExceptionEvents2PendingRules" (
    "RuleGeotabId" character varying(50) NOT NULL,
    "ActiveFromDay" date NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."ExceptionEvents2PendingRules" OWNER TO geotabadapter_client;

--
-- Name: FaultData2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."FaultData2" (
    id bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "AmberWarningLamp" boolean,
    "ClassCode" character varying(50),
    "ControllerId" character varying(100) NOT NULL,
    "ControllerName" character varying(255),
    "Count" integer NOT NULL,
    "DateTime" timestamp(4) without time zone NOT NULL,
    "DeviceId" bigint NOT NULL,
    "DiagnosticId" bigint NOT NULL,
    "DismissDateTime" timestamp without time zone,
    "DismissUserId" bigint,
    "FailureModeCode" integer,
    "FailureModeId" character varying(50) NOT NULL,
    "FailureModeName" character varying(255),
    "FaultLampState" character varying(50),
    "FaultState" character varying(50),
    "MalfunctionLamp" boolean,
    "ProtectWarningLamp" boolean,
    "RedStopLamp" boolean,
    "Severity" character varying(50),
    "SourceAddress" integer,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL
)
PARTITION BY RANGE ("DateTime");


ALTER TABLE public."FaultData2" OWNER TO geotabadapter_client;

--
-- Name: FaultDataLocations2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."FaultDataLocations2" (
    id bigint NOT NULL,
    "DeviceId" bigint NOT NULL,
    "DateTime" timestamp(4) without time zone NOT NULL,
    "Latitude" double precision,
    "Longitude" double precision,
    "Speed" real,
    "Bearing" real,
    "Direction" character varying(3),
    "LongLatProcessed" boolean NOT NULL,
    "LongLatReason" smallint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
)
PARTITION BY RANGE ("DateTime");


ALTER TABLE public."FaultDataLocations2" OWNER TO geotabadapter_client;

--
-- Name: Groups2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."Groups2" (
    id bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "Children" text,
    "Color" character varying(50),
    "Comments" character varying(1024),
    "Name" character varying(255),
    "Reference" character varying(255),
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."Groups2" OWNER TO geotabadapter_client;

--
-- Name: Groups2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."Groups2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."Groups2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: Groups2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."Groups2_id_seq" OWNED BY public."Groups2".id;


--
-- Name: LogRecords2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."LogRecords2" (
    id bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "DateTime" timestamp without time zone NOT NULL,
    "DeviceId" bigint NOT NULL,
    "Latitude" double precision DEFAULT 0 NOT NULL,
    "Longitude" double precision DEFAULT 0 NOT NULL,
    "Speed" real DEFAULT 0 NOT NULL,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL
)
PARTITION BY RANGE ("DateTime");


ALTER TABLE public."LogRecords2" OWNER TO geotabadapter_client;

--
-- Name: MiddlewareVersionInfo2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."MiddlewareVersionInfo2" (
    id bigint NOT NULL,
    "DatabaseVersion" character varying(50) NOT NULL,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."MiddlewareVersionInfo2" OWNER TO geotabadapter_client;

--
-- Name: MiddlewareVersionInfo2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."MiddlewareVersionInfo2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."MiddlewareVersionInfo2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: MiddlewareVersionInfo2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."MiddlewareVersionInfo2_id_seq" OWNED BY public."MiddlewareVersionInfo2".id;


--
-- Name: MyGeotabVersionInfo2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."MyGeotabVersionInfo2" (
    "DatabaseName" character varying(58) NOT NULL,
    "Server" character varying(50) NOT NULL,
    "DatabaseVersion" character varying(50) NOT NULL,
    "ApplicationBuild" character varying(50) NOT NULL,
    "ApplicationBranch" character varying(50) NOT NULL,
    "ApplicationCommit" character varying(50) NOT NULL,
    "GoTalkVersion" character varying(50) NOT NULL,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."MyGeotabVersionInfo2" OWNER TO geotabadapter_client;

--
-- Name: OServiceTracking2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."OServiceTracking2" (
    id bigint NOT NULL,
    "ServiceId" character varying(50) NOT NULL,
    "AdapterVersion" character varying(50),
    "AdapterMachineName" character varying(100),
    "EntitiesLastProcessedUtc" timestamp without time zone,
    "LastProcessedFeedVersion" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."OServiceTracking2" OWNER TO geotabadapter_client;

--
-- Name: OServiceTracking2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."OServiceTracking2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."OServiceTracking2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: OServiceTracking2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."OServiceTracking2_id_seq" OWNED BY public."OServiceTracking2".id;


--
-- Name: Rules2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."Rules2" (
    id bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "ActiveFrom" timestamp without time zone,
    "ActiveTo" timestamp without time zone,
    "BaseType" character varying(50),
    "Comment" character varying,
    "Condition" text,
    "Groups" text,
    "Name" character varying(255),
    "Version" bigint NOT NULL,
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."Rules2" OWNER TO geotabadapter_client;

--
-- Name: Rules2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."Rules2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."Rules2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: Rules2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."Rules2_id_seq" OWNED BY public."Rules2".id;


--
-- Name: StatusData2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."StatusData2" (
    id bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "Data" double precision,
    "DateTime" timestamp without time zone NOT NULL,
    "DeviceId" bigint NOT NULL,
    "DiagnosticId" bigint NOT NULL,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL
)
PARTITION BY RANGE ("DateTime");


ALTER TABLE public."StatusData2" OWNER TO geotabadapter_client;

--
-- Name: StatusDataLocations2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."StatusDataLocations2" (
    id bigint NOT NULL,
    "DeviceId" bigint NOT NULL,
    "DateTime" timestamp without time zone NOT NULL,
    "Latitude" double precision,
    "Longitude" double precision,
    "Speed" real,
    "Bearing" real,
    "Direction" character varying(3),
    "LongLatProcessed" boolean NOT NULL,
    "LongLatReason" smallint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
)
PARTITION BY RANGE ("DateTime");


ALTER TABLE public."StatusDataLocations2" OWNER TO geotabadapter_client;

--
-- Name: Trips2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."Trips2" (
    id bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "AfterHoursDistance" real,
    "AfterHoursDrivingDurationTicks" bigint,
    "AfterHoursEnd" boolean,
    "AfterHoursStart" boolean,
    "AfterHoursStopDurationTicks" bigint,
    "AverageSpeed" real,
    "DeletedDateTime" timestamp without time zone,
    "DeviceId" bigint NOT NULL,
    "Distance" real NOT NULL,
    "DriverId" bigint,
    "DrivingDurationTicks" bigint NOT NULL,
    "IdlingDurationTicks" bigint,
    "MaximumSpeed" real,
    "NextTripStart" timestamp without time zone NOT NULL,
    "SpeedRange1" integer,
    "SpeedRange1DurationTicks" bigint,
    "SpeedRange2" integer,
    "SpeedRange2DurationTicks" bigint,
    "SpeedRange3" integer,
    "SpeedRange3DurationTicks" bigint,
    "Start" timestamp without time zone NOT NULL,
    "Stop" timestamp without time zone NOT NULL,
    "StopDurationTicks" bigint NOT NULL,
    "StopPointX" double precision,
    "StopPointY" double precision,
    "WorkDistance" real,
    "WorkDrivingDurationTicks" bigint,
    "WorkStopDurationTicks" bigint,
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
)
PARTITION BY RANGE ("Start");


ALTER TABLE public."Trips2" OWNER TO geotabadapter_client;

--
-- Name: Trips2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."Trips2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."Trips2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: Trips2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."Trips2_id_seq" OWNED BY public."Trips2".id;


--
-- Name: Users2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."Users2" (
    id bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "ActiveFrom" timestamp without time zone NOT NULL,
    "ActiveTo" timestamp without time zone NOT NULL,
    "CompanyGroups" text,
    "EmployeeNo" character varying(50),
    "FirstName" character varying(255),
    "HosRuleSet" character varying,
    "IsDriver" boolean NOT NULL,
    "LastAccessDate" timestamp without time zone,
    "LastName" character varying(255),
    "Name" character varying(255) NOT NULL,
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."Users2" OWNER TO geotabadapter_client;

--
-- Name: ZoneTypes2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."ZoneTypes2" (
    id bigint NOT NULL,
    "GeotabId" character varying(100) NOT NULL,
    "Comment" character varying(255),
    "Name" character varying(255) NOT NULL,
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."ZoneTypes2" OWNER TO geotabadapter_client;

--
-- Name: ZoneTypes2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."ZoneTypes2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."ZoneTypes2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: ZoneTypes2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."ZoneTypes2_id_seq" OWNED BY public."ZoneTypes2".id;


--
-- Name: Zones2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."Zones2" (
    id bigint NOT NULL,
    "GeotabId" character varying(100) NOT NULL,
    "ActiveFrom" timestamp without time zone,
    "ActiveTo" timestamp without time zone,
    "CentroidLatitude" double precision,
    "CentroidLongitude" double precision,
    "Comment" character varying(500),
    "Displayed" boolean,
    "ExternalReference" character varying(255),
    "Groups" text,
    "MustIdentifyStops" boolean,
    "Name" character varying(255) NOT NULL,
    "Points" text,
    "ZoneTypeIds" text,
    "Version" bigint,
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."Zones2" OWNER TO geotabadapter_client;

--
-- Name: stg_ChargeEvents2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."stg_ChargeEvents2" (
    id uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "ChargeIsEstimated" boolean NOT NULL,
    "ChargeType" character varying(50) NOT NULL,
    "DeviceId" bigint NOT NULL,
    "DurationTicks" bigint NOT NULL,
    "EndStateOfCharge" double precision,
    "EnergyConsumedKwh" double precision,
    "EnergyUsedSinceLastChargeKwh" double precision,
    "Latitude" double precision,
    "Longitude" double precision,
    "MaxACVoltage" double precision,
    "MeasuredBatteryEnergyInKwh" double precision,
    "MeasuredBatteryEnergyOutKwh" double precision,
    "MeasuredOnBoardChargerEnergyInKwh" double precision,
    "MeasuredOnBoardChargerEnergyOutKwh" double precision,
    "PeakPowerKw" double precision,
    "StartStateOfCharge" double precision,
    "StartTime" timestamp without time zone NOT NULL,
    "TripStop" timestamp without time zone,
    "Version" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."stg_ChargeEvents2" OWNER TO geotabadapter_client;

--
-- Name: stg_Devices2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."stg_Devices2" (
    id bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "ActiveFrom" timestamp without time zone,
    "ActiveTo" timestamp without time zone,
    "Comment" character varying(1024),
    "DeviceType" character varying(50) NOT NULL,
    "Groups" text,
    "LicensePlate" character varying(50),
    "LicenseState" character varying(50),
    "Name" character varying(100) NOT NULL,
    "ProductId" integer,
    "SerialNumber" character varying(12),
    "VIN" character varying(50),
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."stg_Devices2" OWNER TO geotabadapter_client;

--
-- Name: stg_Diagnostics2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."stg_Diagnostics2" (
    id bigint NOT NULL,
    "GeotabId" character varying(100) NOT NULL,
    "GeotabGUIDString" character varying(100) NOT NULL,
    "HasShimId" boolean NOT NULL,
    "FormerShimGeotabGUIDString" character varying(100),
    "ControllerId" character varying(100),
    "DiagnosticCode" integer,
    "DiagnosticName" character varying(255) NOT NULL,
    "DiagnosticSourceId" character varying(50) NOT NULL,
    "DiagnosticSourceName" character varying(255) NOT NULL,
    "DiagnosticUnitOfMeasureId" character varying(50) NOT NULL,
    "DiagnosticUnitOfMeasureName" character varying(255) NOT NULL,
    "OBD2DTC" character varying(50),
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."stg_Diagnostics2" OWNER TO geotabadapter_client;

--
-- Name: stg_Diagnostics2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."stg_Diagnostics2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."stg_Diagnostics2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: stg_Diagnostics2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."stg_Diagnostics2_id_seq" OWNED BY public."stg_Diagnostics2".id;


--
-- Name: stg_DriverChanges2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."stg_DriverChanges2" (
    id uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "DateTime" timestamp without time zone NOT NULL,
    "DeviceId" bigint NOT NULL,
    "DriverId" bigint,
    "Type" character varying(50) NOT NULL,
    "Version" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."stg_DriverChanges2" OWNER TO geotabadapter_client;

--
-- Name: stg_ExceptionEvents2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."stg_ExceptionEvents2" (
    id uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "ActiveFrom" timestamp without time zone NOT NULL,
    "ActiveTo" timestamp without time zone,
    "DeviceId" bigint NOT NULL,
    "Distance" real,
    "DriverId" bigint,
    "DurationTicks" bigint,
    "LastModifiedDateTime" timestamp without time zone,
    "RuleGeotabId" character varying(50) NOT NULL,
    "RuleId" bigint,
    "State" integer,
    "Version" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."stg_ExceptionEvents2" OWNER TO geotabadapter_client;

--
-- Name: stg_Groups2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."stg_Groups2" (
    id bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "Children" text,
    "Color" character varying(50),
    "Comments" character varying(1024),
    "Name" character varying(255),
    "Reference" character varying(255),
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."stg_Groups2" OWNER TO geotabadapter_client;

--
-- Name: stg_Groups2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."stg_Groups2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."stg_Groups2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: stg_Groups2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."stg_Groups2_id_seq" OWNED BY public."stg_Groups2".id;


--
-- Name: stg_Rules2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."stg_Rules2" (
    id bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "ActiveFrom" timestamp without time zone,
    "ActiveTo" timestamp without time zone,
    "BaseType" character varying(50),
    "Comment" character varying,
    "Condition" text,
    "Groups" text,
    "Name" character varying(255),
    "Version" bigint NOT NULL,
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."stg_Rules2" OWNER TO geotabadapter_client;

--
-- Name: stg_Rules2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."stg_Rules2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."stg_Rules2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: stg_Rules2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."stg_Rules2_id_seq" OWNED BY public."stg_Rules2".id;


--
-- Name: stg_Trips2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."stg_Trips2" (
    id bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "AfterHoursDistance" real,
    "AfterHoursDrivingDurationTicks" bigint,
    "AfterHoursEnd" boolean,
    "AfterHoursStart" boolean,
    "AfterHoursStopDurationTicks" bigint,
    "AverageSpeed" real,
    "DeletedDateTime" timestamp without time zone,
    "DeviceId" bigint NOT NULL,
    "Distance" real NOT NULL,
    "DriverId" bigint,
    "DrivingDurationTicks" bigint NOT NULL,
    "IdlingDurationTicks" bigint,
    "MaximumSpeed" real,
    "NextTripStart" timestamp without time zone NOT NULL,
    "SpeedRange1" integer,
    "SpeedRange1DurationTicks" bigint,
    "SpeedRange2" integer,
    "SpeedRange2DurationTicks" bigint,
    "SpeedRange3" integer,
    "SpeedRange3DurationTicks" bigint,
    "Start" timestamp without time zone NOT NULL,
    "Stop" timestamp without time zone NOT NULL,
    "StopDurationTicks" bigint NOT NULL,
    "StopPointX" double precision,
    "StopPointY" double precision,
    "WorkDistance" real,
    "WorkDrivingDurationTicks" bigint,
    "WorkStopDurationTicks" bigint,
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."stg_Trips2" OWNER TO geotabadapter_client;

--
-- Name: stg_Trips2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."stg_Trips2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."stg_Trips2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: stg_Trips2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."stg_Trips2_id_seq" OWNED BY public."stg_Trips2".id;


--
-- Name: stg_Users2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."stg_Users2" (
    id bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "ActiveFrom" timestamp without time zone NOT NULL,
    "ActiveTo" timestamp without time zone NOT NULL,
    "CompanyGroups" text,
    "EmployeeNo" character varying(50),
    "FirstName" character varying(255),
    "HosRuleSet" character varying,
    "IsDriver" boolean NOT NULL,
    "LastAccessDate" timestamp without time zone,
    "LastName" character varying(255),
    "Name" character varying(255) NOT NULL,
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."stg_Users2" OWNER TO geotabadapter_client;

--
-- Name: stg_ZoneTypes2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."stg_ZoneTypes2" (
    id bigint NOT NULL,
    "GeotabId" character varying(100) NOT NULL,
    "Comment" character varying(255),
    "Name" character varying(255) NOT NULL,
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."stg_ZoneTypes2" OWNER TO geotabadapter_client;

--
-- Name: stg_ZoneTypes2_id_seq; Type: SEQUENCE; Schema: public; Owner: geotabadapter_client
--

CREATE SEQUENCE public."stg_ZoneTypes2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;


ALTER SEQUENCE public."stg_ZoneTypes2_id_seq" OWNER TO geotabadapter_client;

--
-- Name: stg_ZoneTypes2_id_seq; Type: SEQUENCE OWNED BY; Schema: public; Owner: geotabadapter_client
--

ALTER SEQUENCE public."stg_ZoneTypes2_id_seq" OWNED BY public."stg_ZoneTypes2".id;


--
-- Name: stg_Zones2; Type: TABLE; Schema: public; Owner: geotabadapter_client
--

CREATE TABLE public."stg_Zones2" (
    id bigint NOT NULL,
    "GeotabId" character varying(100) NOT NULL,
    "ActiveFrom" timestamp without time zone,
    "ActiveTo" timestamp without time zone,
    "CentroidLatitude" double precision,
    "CentroidLongitude" double precision,
    "Comment" character varying(500),
    "Displayed" boolean,
    "ExternalReference" character varying(255),
    "Groups" text,
    "MustIdentifyStops" boolean,
    "Name" character varying(255) NOT NULL,
    "Points" text,
    "ZoneTypeIds" text,
    "Version" bigint,
    "EntityStatus" integer NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);


ALTER TABLE public."stg_Zones2" OWNER TO geotabadapter_client;

--
-- Name: vwStatsForLevel1DBMaintenance; Type: VIEW; Schema: public; Owner: geotabadapter_client
--

-- The view lists each table in public that Level 1 maintenance should vacuum or analyze:
-- one whose dead rows exceed 20% of its live rows or 1,000, or whose modifications since
-- its last ANALYZE exceed 10% of its live rows. Level 1 maintenance runs while the
-- adapter's other services keep running.
-- Tables whose names begin with stg_ (the staging tables) are left out. Each merge
-- function empties its staging table with TRUNCATE TABLE, so statistics on one have no
-- lasting value, and an ANALYZE or VACUUM on one only delays the merge's TRUNCATE, which
-- waits for it. Autovacuum still covers them. Before version 5.3.0.0 they were returned.
CREATE VIEW public."vwStatsForLevel1DBMaintenance" AS
 WITH orderedrows AS (
         SELECT pg_stat_user_tables.schemaname AS "SchemaName",
            pg_stat_user_tables.relname AS "TableName",
            pg_stat_user_tables.n_live_tup AS "LiveTuples",
            pg_stat_user_tables.n_dead_tup AS "DeadTuples",
            ((pg_stat_user_tables.n_dead_tup)::numeric / (NULLIF(pg_stat_user_tables.n_live_tup, 0))::numeric) AS "PctDeadTuples",
            pg_stat_user_tables.n_mod_since_analyze AS "ModsSinceLastAnalyze",
            ((pg_stat_user_tables.n_mod_since_analyze)::numeric / (NULLIF(pg_stat_user_tables.n_live_tup, 0))::numeric) AS "PctModsSinceLastAnalyze"
           FROM pg_stat_user_tables
          WHERE ((((pg_stat_user_tables.n_dead_tup)::numeric > (0.2 * (pg_stat_user_tables.n_live_tup)::numeric)) OR ((pg_stat_user_tables.n_mod_since_analyze)::numeric > (0.1 * (pg_stat_user_tables.n_live_tup)::numeric)) OR (pg_stat_user_tables.n_dead_tup > 1000)) AND (pg_stat_user_tables.schemaname = 'public'::name) AND (pg_stat_user_tables.relname !~ '^stg_'::text))
          ORDER BY ((pg_stat_user_tables.n_dead_tup)::numeric / (NULLIF(pg_stat_user_tables.n_live_tup, 0))::numeric) DESC, ((pg_stat_user_tables.n_mod_since_analyze)::numeric / (NULLIF(pg_stat_user_tables.n_live_tup, 0))::numeric) DESC
        )
 SELECT row_number() OVER () AS "RowId",
    "SchemaName",
    "TableName",
    "LiveTuples",
    "DeadTuples",
    "PctDeadTuples",
    "ModsSinceLastAnalyze",
    "PctModsSinceLastAnalyze"
   FROM orderedrows;


ALTER VIEW public."vwStatsForLevel1DBMaintenance" OWNER TO geotabadapter_client;

--
-- Name: vwStatsForLevel2DBMaintenance; Type: VIEW; Schema: public; Owner: geotabadapter_client
--

-- The view lists every valid B-tree index in public with its bloat ratio: free space /
-- length. The adapter creates only B-tree indexes. pgstattuple, which measures that
-- ratio, raises an error for a BRIN, GIN or SP-GiST index, or an extension's; on
-- PostgreSQL minor releases before 13.23, 14.20, 15.15, 16.11, 17.7 and 18.1 it can for a hash
-- or GiST index too (an empty page, which a hash index gains as it grows); and it does
-- for an invalid index of any kind, such as one that a CREATE INDEX CONCURRENTLY or
-- REINDEX INDEX CONCURRENTLY that failed leaves behind. Before version 5.3.0.0 the view
-- listed every index, so one such index, which a customer may add, failed every read of
-- the view, and so every Level 2 run. Level 2 maintenance now leaves every index but a
-- valid B-tree alone. Drop an invalid index, or rebuild it with REINDEX.
-- Indexes of tables whose names begin with stg_ (the staging tables) are left out: each
-- merge function empties its staging table with TRUNCATE TABLE, so rebuilding one of its
-- indexes is pointless. Before version 5.3.0.0 they were listed, and the group and rule
-- processors, which didn't pause for Level 2 maintenance then, could be merging into
-- one.
-- pgstattuple, which measures that ratio, reads the whole index, and Level 2 maintenance
-- reads this view while the adapter's other services are paused. So the view first
-- estimates, from the catalog alone (pg_class, pg_index and pg_stats), the most free
-- space each index could hold, and calls pgstattuple only for an index whose estimate
-- exceeds 0.25 or can't be made. Every other row carries the estimate, with
-- IndexBloatRatioMeasured false, and the adapter rebuilds only measured rows.
-- The estimate is designed to err high: it counts the least space the index's entries
-- can take, and takes the rest of its pages, after the metapage, as free. So:
--   - each entry is counted as its 8-byte header and 4-byte line pointer plus the
--     average width of its key columns, with no alignment padding and no null bitmap,
--     by the type the index stores each as (a name column, for one, is stored as a
--     string of its own length, not in 64 bytes). A variable-width key column is
--     counted only where the index can't compress it (it may compress a value of over
--     510 bytes): a varchar or char column whose longest value fits in 510 bytes. Any
--     other is counted as no bytes;
--   - every page after the metapage is counted as 8,192 bytes free less its entries,
--     as pgstattuple counts a deleted or unused page as wholly free, so page headers,
--     internal pages and the high key on each page count as free space too;
--   - deduplication may store a repeated key once, with a 6-byte heap pointer for each
--     row. In a unique index whose key columns are all NOT NULL only the old versions
--     of rows repeat, so its entries beyond the table's row count are taken to be 6
--     bytes each. Any other index is taken to hold as few distinct keys as it can, the
--     largest n_distinct of any one of its key columns, or is measured when a key
--     column's n_distinct has been set by hand (ALTER TABLE ... SET (n_distinct = ...);
--     after resetting it, run ANALYZE, as pg_stats keeps the value set until then).
--     n_distinct comes from ANALYZE's sample, and can be too high on a table far larger
--     than the sample: one with more rows than the sample's size squared, divided by 20
--     (45 million at the default statistics target of 100). Measuring every such index
--     on every run would read most of a large database's indexes, so such an index
--     carries its estimate, and also has a day of the week (UTC), chosen by a hash of
--     its oid. It is measured when that day falls after the date of the last successful
--     Level 2 run (in DBMaintenanceLogs2), up to and including today: on the nightly
--     default, on its day each week; after a night without a successful run, on the
--     next run; and on every run when there has been no successful run for a week or
--     more, or none yet. So an estimate too low there delays a rebuild by about a week,
--     and by another week each time the run that measures it stops at the window's end
--     before reaching it. The dates compare the adapter's clock (StartTimeUtc) with the
--     database server's (now()): keep the two in step.
-- A partial index
-- (ANALYZE only estimates, from a sample, how many rows it holds), an index on a table
-- never analyzed, one with a key column that pg_stats doesn't describe (an expression,
-- say), and one whose entries the estimate finds would fill its pages (its inputs are
-- then wrong) have no estimate and are measured. A B-tree of one page holds only its
-- metapage and is given 0. The estimate trusts the statistics that VACUUM and ANALYZE
-- keep: the gap between the cutoff and the rebuild threshold absorbs a row count about
-- 7% too high, but not statistics that are wrong in other ways. The estimate keeps its
-- own B-tree test (is_btree), which the filter above already ensures, so that it can
-- never apply to an index of another kind.
-- The cutoff, 0.25, must stay at or below the adapter's rebuild threshold of 0.3: an
-- index whose ratio lay between the two would carry its estimate, never be measured,
-- and so never be rebuilt. pg_stats shows a table's statistics to a role that may read
-- the table, as the adapter's role, which owns the tables, may: it needs no new grant.
CREATE VIEW public."vwStatsForLevel2DBMaintenance" AS
 WITH index_info AS (
         SELECT i.schemaname,
            i.relname AS tablename,
            i.indexrelname AS indexname,
            i.indexrelid AS index_oid,
            i.relid AS table_oid,
            x.indisunique,
            x.indkey,
            (am.amname = 'btree'::name) AS is_btree,
            (x.indpred IS NOT NULL) AS is_partial,
            ic.reltuples AS index_tuples,
            tc.reltuples AS table_tuples,
            pg_relation_size((i.indexrelid)::regclass) AS index_size_bytes
           FROM ((((pg_stat_user_indexes i
             JOIN pg_index x ON ((x.indexrelid = i.indexrelid)))
             JOIN pg_class ic ON ((ic.oid = i.indexrelid)))
             JOIN pg_class tc ON ((tc.oid = i.relid)))
             JOIN pg_am am ON ((am.oid = ic.relam)))
          WHERE ((i.schemaname = 'public'::name) AND (i.relname !~ '^stg_'::text) AND (am.amname = 'btree'::name) AND x.indisvalid)
        ), key_stats AS (
         SELECT ii.index_oid,
            count(*) AS key_columns,
            count(s.avg_width) AS key_columns_with_stats,
            sum(
                CASE
                    WHEN ((t.typlen > 0) OR ((t.typname = ANY (ARRAY['varchar'::name, 'bpchar'::name])) AND (ia.atttypmod > 4) AND ((((ia.atttypmod - 4) * 4) + 4) <= 510))) THEN ((s.avg_width)::double precision * ((1)::double precision - s.null_frac))
                    ELSE (0)::double precision
                END) AS key_bytes,
            bool_and(a.attnotnull) AS key_columns_not_null,
            bool_or(COALESCE(((a.attoptions)::text ~~ '%n_distinct=%'::text), false)) AS n_distinct_set_by_hand,
            max(
                CASE
                    WHEN (s.n_distinct < (0)::double precision) THEN ((- s.n_distinct) * ii.table_tuples)
                    ELSE s.n_distinct
                END) AS min_distinct_keys,
            min(COALESCE(NULLIF((a.attstattarget)::integer, '-1'::integer), (current_setting('default_statistics_target'::text))::integer)) AS statistics_target
           FROM (((((index_info ii
             CROSS JOIN LATERAL unnest((ii.indkey)::smallint[]) WITH ORDINALITY k(attnum, ord))
             LEFT JOIN pg_attribute a ON (((a.attrelid = ii.table_oid) AND (a.attnum = k.attnum) AND (k.attnum > 0))))
             LEFT JOIN pg_attribute ia ON (((ia.attrelid = ii.index_oid) AND (ia.attnum = k.ord))))
             LEFT JOIN pg_type t ON ((t.oid = ia.atttypid)))
             LEFT JOIN pg_stats s ON (((s.schemaname = ii.schemaname) AND (s.tablename = ii.tablename) AND (s.attname = a.attname) AND (NOT s.inherited))))
          GROUP BY ii.index_oid
        ), live_bytes AS (
         SELECT ii.schemaname,
            ii.tablename,
            ii.indexname,
            ii.index_oid,
            ii.index_size_bytes,
            (ii.is_btree AND (NOT ii.is_partial)) AS estimable,
            ((NOT (ii.indisunique AND ks.key_columns_not_null)) AND (ii.table_tuples > ((((300 * ks.statistics_target))::double precision ^ (2)::double precision) / (20)::double precision))) AS distinct_count_untrusted,
                CASE
                    WHEN ((ii.index_tuples < (0)::double precision) OR (ii.table_tuples < (0)::double precision) OR (ks.key_columns_with_stats < ks.key_columns)) THEN NULL::double precision
                    WHEN (ii.indisunique AND ks.key_columns_not_null) THEN ((LEAST(ii.index_tuples, ii.table_tuples) * ((12)::double precision + ks.key_bytes)) + (GREATEST((ii.index_tuples - ii.table_tuples), (0)::double precision) * (6)::double precision))
                    WHEN ks.n_distinct_set_by_hand THEN NULL::double precision
                    ELSE LEAST((ii.index_tuples * ((12)::double precision + ks.key_bytes)), ((LEAST(ks.min_distinct_keys, ii.index_tuples) * ((12)::double precision + ks.key_bytes)) + (GREATEST((ii.index_tuples - ks.min_distinct_keys), (0)::double precision) * (6)::double precision)))
                END AS min_live_bytes
           FROM (index_info ii
             JOIN key_stats ks ON ((ks.index_oid = ii.index_oid)))
        ), last_level2_run AS (
         SELECT ((max(l."StartTimeUtc"))::date) AS last_date,
            ((now() AT TIME ZONE 'UTC'::text))::date AS today
           FROM public."DBMaintenanceLogs2" l
          WHERE ((l."MaintenanceTypeId" = 2) AND l."Success")
        ), estimates AS (
         SELECT lb.schemaname,
            lb.tablename,
            lb.indexname,
            lb.index_oid,
            lb.index_size_bytes,
                CASE
                    WHEN (NOT lb.estimable) THEN NULL::double precision
                    WHEN (lb.index_size_bytes <= 8192) THEN (0.0)::double precision
                    WHEN (lb.min_live_bytes IS NULL) THEN NULL::double precision
                    WHEN (lb.distinct_count_untrusted AND ((lr.last_date IS NULL) OR ((mod(((mod(((hashoid(lb.index_oid))::bigint + 2147483648), (7)::bigint) - (date_part('dow'::text, lr.last_date))::bigint) + 6), (7)::bigint) + 1) <= (lr.today - lr.last_date)))) THEN NULL::double precision
                    WHEN (((((lb.index_size_bytes / 8192) - 1) * 8192))::double precision <= lb.min_live_bytes) THEN NULL::double precision
                    ELSE ((((((lb.index_size_bytes / 8192) - 1) * 8192))::double precision - lb.min_live_bytes) / (lb.index_size_bytes)::double precision)
                END AS max_bloat_ratio
           FROM (live_bytes lb
             CROSS JOIN last_level2_run lr)
        ), results AS (
         SELECT e.schemaname,
            e.tablename,
            e.indexname,
            e.index_size_bytes,
            e.max_bloat_ratio,
                CASE
                    WHEN ((e.max_bloat_ratio IS NULL) OR (e.max_bloat_ratio > (0.25)::double precision)) THEN ( SELECT ((pst.free_space)::double precision / (NULLIF(pst.table_len, 0))::double precision)
                       FROM public.pgstattuple((e.index_oid)::regclass) pst(table_len, tuple_count, tuple_len, tuple_percent, dead_tuple_count, dead_tuple_len, dead_tuple_percent, free_space, free_percent))
                    ELSE NULL::double precision
                END AS measured_bloat_ratio,
            ((e.max_bloat_ratio IS NULL) OR (e.max_bloat_ratio > (0.25)::double precision)) AS measured
           FROM estimates e
        ), orderedrows AS (
         SELECT results.schemaname AS "SchemaName",
            results.tablename AS "TableName",
            results.indexname AS "IndexName",
            pg_size_pretty(results.index_size_bytes) AS "IndexSizeText",
            results.index_size_bytes AS "IndexSize",
            COALESCE(
                CASE
                    WHEN results.measured THEN results.measured_bloat_ratio
                    ELSE results.max_bloat_ratio
                END, (0.0)::double precision) AS "IndexBloatRatio",
            results.measured AS "IndexBloatRatioMeasured"
           FROM results
          ORDER BY results.index_size_bytes DESC, COALESCE(
                CASE
                    WHEN results.measured THEN results.measured_bloat_ratio
                    ELSE results.max_bloat_ratio
                END, (0.0)::double precision) DESC
        )
 SELECT row_number() OVER () AS "RowId",
    "SchemaName",
    "TableName",
    "IndexName",
    "IndexSizeText",
    "IndexSize",
    "IndexBloatRatio",
    "IndexBloatRatioMeasured"
   FROM orderedrows;


ALTER VIEW public."vwStatsForLevel2DBMaintenance" OWNER TO geotabadapter_client;

--
-- Name: vwStatsForLocationInterpolationProgress; Type: VIEW; Schema: public; Owner: geotabadapter_client
--

CREATE VIEW public."vwStatsForLocationInterpolationProgress" AS
 SELECT row_number() OVER (ORDER BY "Table") AS "RowId",
    "Table",
    "Total",
    "LongLatProcessedTotal",
        CASE
            WHEN ("Total" > 0) THEN ((("LongLatProcessedTotal")::numeric * 100.0) / ("Total")::numeric)
            ELSE (0)::numeric
        END AS "LongLatProcessedPercentage"
   FROM ( SELECT 'StatusDataLocations2'::text AS "Table",
            count(*) AS "Total",
            sum(
                CASE
                    WHEN ("StatusDataLocations2"."LongLatProcessed" IS TRUE) THEN 1
                    ELSE 0
                END) AS "LongLatProcessedTotal"
           FROM public."StatusDataLocations2"
        UNION ALL
         SELECT 'FaultDataLocations2'::text AS "Table",
            count(*) AS "Total",
            sum(
                CASE
                    WHEN ("FaultDataLocations2"."LongLatProcessed" IS TRUE) THEN 1
                    ELSE 0
                END) AS "LongLatProcessedTotal"
           FROM public."FaultDataLocations2") "InterpolationProgress";


ALTER VIEW public."vwStatsForLocationInterpolationProgress" OWNER TO geotabadapter_client;

--
-- Name: DBMaintenanceLogs2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."DBMaintenanceLogs2" ALTER COLUMN id SET DEFAULT nextval('public."DBMaintenanceLogs2_id_seq"'::regclass);


--
-- Name: DBPartitionInfo2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."DBPartitionInfo2" ALTER COLUMN id SET DEFAULT nextval('public."DBPartitionInfo2_id_seq"'::regclass);


--
-- Name: DiagnosticIds2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."DiagnosticIds2" ALTER COLUMN id SET DEFAULT nextval('public."DiagnosticIds2_id_seq"'::regclass);


--
-- Name: Diagnostics2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."Diagnostics2" ALTER COLUMN id SET DEFAULT nextval('public."Diagnostics2_id_seq"'::regclass);


--
-- Name: EntityMetadata2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."EntityMetadata2" ALTER COLUMN id SET DEFAULT nextval('public."EntityMetadata2_id_seq"'::regclass);


--
-- Name: Groups2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."Groups2" ALTER COLUMN id SET DEFAULT nextval('public."Groups2_id_seq"'::regclass);


--
-- Name: MiddlewareVersionInfo2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."MiddlewareVersionInfo2" ALTER COLUMN id SET DEFAULT nextval('public."MiddlewareVersionInfo2_id_seq"'::regclass);


--
-- Name: OServiceTracking2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."OServiceTracking2" ALTER COLUMN id SET DEFAULT nextval('public."OServiceTracking2_id_seq"'::regclass);


--
-- Name: Rules2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."Rules2" ALTER COLUMN id SET DEFAULT nextval('public."Rules2_id_seq"'::regclass);


--
-- Name: Trips2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."Trips2" ALTER COLUMN id SET DEFAULT nextval('public."Trips2_id_seq"'::regclass);


--
-- Name: ZoneTypes2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."ZoneTypes2" ALTER COLUMN id SET DEFAULT nextval('public."ZoneTypes2_id_seq"'::regclass);


--
-- Name: stg_Diagnostics2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."stg_Diagnostics2" ALTER COLUMN id SET DEFAULT nextval('public."stg_Diagnostics2_id_seq"'::regclass);


--
-- Name: stg_Groups2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."stg_Groups2" ALTER COLUMN id SET DEFAULT nextval('public."stg_Groups2_id_seq"'::regclass);


--
-- Name: stg_Rules2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."stg_Rules2" ALTER COLUMN id SET DEFAULT nextval('public."stg_Rules2_id_seq"'::regclass);


--
-- Name: stg_Trips2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."stg_Trips2" ALTER COLUMN id SET DEFAULT nextval('public."stg_Trips2_id_seq"'::regclass);


--
-- Name: stg_ZoneTypes2 id; Type: DEFAULT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."stg_ZoneTypes2" ALTER COLUMN id SET DEFAULT nextval('public."stg_ZoneTypes2_id_seq"'::regclass);


--
-- Name: DBMaintenanceLogs2 DBMaintenanceLogs2_pkey; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."DBMaintenanceLogs2"
    ADD CONSTRAINT "DBMaintenanceLogs2_pkey" PRIMARY KEY (id);


--
-- Name: DBPartitionInfo2 DBPartitionInfo2_pkey; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."DBPartitionInfo2"
    ADD CONSTRAINT "DBPartitionInfo2_pkey" PRIMARY KEY (id);


--
-- Name: OServiceTracking2 OServiceTracking2_pkey; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."OServiceTracking2"
    ADD CONSTRAINT "OServiceTracking2_pkey" PRIMARY KEY (id);


--
-- Name: BinaryData2 PK_BinaryData2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."BinaryData2"
    ADD CONSTRAINT "PK_BinaryData2" PRIMARY KEY ("DateTime", id);


--
-- Name: ChargeEvents2 PK_ChargeEvents2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."ChargeEvents2"
    ADD CONSTRAINT "PK_ChargeEvents2" PRIMARY KEY ("StartTime", id);


--
-- Name: Devices2 PK_Devices2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."Devices2"
    ADD CONSTRAINT "PK_Devices2" PRIMARY KEY (id);


--
-- Name: DiagnosticIds2 PK_DiagnosticIds2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."DiagnosticIds2"
    ADD CONSTRAINT "PK_DiagnosticIds2" PRIMARY KEY (id);


--
-- Name: Diagnostics2 PK_Diagnostics2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."Diagnostics2"
    ADD CONSTRAINT "PK_Diagnostics2" PRIMARY KEY (id);


--
-- Name: DriverChanges2 PK_DriverChanges2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."DriverChanges2"
    ADD CONSTRAINT "PK_DriverChanges2" PRIMARY KEY ("DateTime", id);


--
-- Name: EntityMetadata2 PK_EntityMetadata2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."EntityMetadata2"
    ADD CONSTRAINT "PK_EntityMetadata2" PRIMARY KEY ("DateTime", id);


--
-- Name: ExceptionEvents2 PK_ExceptionEvents2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."ExceptionEvents2"
    ADD CONSTRAINT "PK_ExceptionEvents2" PRIMARY KEY ("ActiveFrom", id);


--
-- Name: ExceptionEvents2PendingRules PK_ExceptionEvents2PendingRules; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."ExceptionEvents2PendingRules"
    ADD CONSTRAINT "PK_ExceptionEvents2PendingRules" PRIMARY KEY ("RuleGeotabId", "ActiveFromDay");


--
-- Name: FaultData2 PK_FaultData2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."FaultData2"
    ADD CONSTRAINT "PK_FaultData2" PRIMARY KEY ("DateTime", id);


--
-- Name: FaultDataLocations2 PK_FaultDataLocations2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."FaultDataLocations2"
    ADD CONSTRAINT "PK_FaultDataLocations2" PRIMARY KEY ("DateTime", id);


--
-- Name: Groups2 PK_Groups2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."Groups2"
    ADD CONSTRAINT "PK_Groups2" PRIMARY KEY (id);


--
-- Name: LogRecords2 PK_LogRecords2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."LogRecords2"
    ADD CONSTRAINT "PK_LogRecords2" PRIMARY KEY ("DateTime", id);


--
-- Name: MiddlewareVersionInfo2 PK_MiddlewareVersionInfo2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."MiddlewareVersionInfo2"
    ADD CONSTRAINT "PK_MiddlewareVersionInfo2" PRIMARY KEY (id);


--
-- Name: Rules2 PK_Rules2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."Rules2"
    ADD CONSTRAINT "PK_Rules2" PRIMARY KEY (id);


--
-- Name: StatusData2 PK_StatusData2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."StatusData2"
    ADD CONSTRAINT "PK_StatusData2" PRIMARY KEY ("DateTime", id);


--
-- Name: StatusDataLocations2 PK_StatusDataLocations2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."StatusDataLocations2"
    ADD CONSTRAINT "PK_StatusDataLocations2" PRIMARY KEY ("DateTime", id);


--
-- Name: Trips2 PK_Trips2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."Trips2"
    ADD CONSTRAINT "PK_Trips2" PRIMARY KEY ("Start", id);


--
-- Name: Users2 PK_Users2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."Users2"
    ADD CONSTRAINT "PK_Users2" PRIMARY KEY (id);


--
-- Name: ZoneTypes2 PK_ZoneTypes2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."ZoneTypes2"
    ADD CONSTRAINT "PK_ZoneTypes2" PRIMARY KEY (id);


--
-- Name: Zones2 PK_Zones2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."Zones2"
    ADD CONSTRAINT "PK_Zones2" PRIMARY KEY (id);


--
-- Name: stg_Diagnostics2 PK_stg_Diagnostics2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."stg_Diagnostics2"
    ADD CONSTRAINT "PK_stg_Diagnostics2" PRIMARY KEY (id);


--
-- Name: stg_Groups2 PK_stg_Groups2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."stg_Groups2"
    ADD CONSTRAINT "PK_stg_Groups2" PRIMARY KEY (id);


--
-- Name: stg_Rules2 PK_stg_Rules2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."stg_Rules2"
    ADD CONSTRAINT "PK_stg_Rules2" PRIMARY KEY (id);


--
-- Name: stg_Trips2 PK_stg_Trips2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."stg_Trips2"
    ADD CONSTRAINT "PK_stg_Trips2" PRIMARY KEY (id);


--
-- Name: stg_ZoneTypes2 PK_stg_ZoneTypes2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."stg_ZoneTypes2"
    ADD CONSTRAINT "PK_stg_ZoneTypes2" PRIMARY KEY (id);


--
-- Name: DiagnosticIds2 UK_DiagnosticIds2; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."DiagnosticIds2"
    ADD CONSTRAINT "UK_DiagnosticIds2" UNIQUE ("GeotabGUIDString", "GeotabId");


--
-- Name: Groups2 UK_Groups2_GeotabId; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."Groups2"
    ADD CONSTRAINT "UK_Groups2_GeotabId" UNIQUE ("GeotabId");


--
-- Name: Rules2 UK_Rules2_GeotabId; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."Rules2"
    ADD CONSTRAINT "UK_Rules2_GeotabId" UNIQUE ("GeotabId");


--
-- Name: Trips2 UK_Trips2_DeviceId_Start_EntityStatus; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."Trips2"
    ADD CONSTRAINT "UK_Trips2_DeviceId_Start_EntityStatus" UNIQUE ("DeviceId", "Start", "EntityStatus");


--
-- Name: ZoneTypes2 UK_ZoneTypes2_GeotabId; Type: CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."ZoneTypes2"
    ADD CONSTRAINT "UK_ZoneTypes2_GeotabId" UNIQUE ("GeotabId");


--
-- Name: CI_Trips2_Start_Id; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "CI_Trips2_Start_Id" ON ONLY public."Trips2" USING btree ("Start", id);


--
-- Name: IX_ChargeEvents2_DeviceId; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_ChargeEvents2_DeviceId" ON ONLY public."ChargeEvents2" USING btree ("DeviceId");


--
-- Name: IX_ChargeEvents2_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_ChargeEvents2_RecordLastChangedUtc" ON ONLY public."ChargeEvents2" USING btree ("RecordLastChangedUtc");


--
-- Name: IX_ChargeEvents2_StartTime_DeviceId; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_ChargeEvents2_StartTime_DeviceId" ON ONLY public."ChargeEvents2" USING btree ("StartTime", "DeviceId");


--
-- Name: IX_DBMaintenanceLogs2_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_DBMaintenanceLogs2_RecordLastChangedUtc" ON public."DBMaintenanceLogs2" USING btree ("RecordLastChangedUtc");


--
-- Name: IX_DBPartitionInfo2_RecordCreationTimeUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_DBPartitionInfo2_RecordCreationTimeUtc" ON public."DBPartitionInfo2" USING btree ("RecordCreationTimeUtc");


--
-- Name: IX_Devices2_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_Devices2_RecordLastChangedUtc" ON public."Devices2" USING btree ("RecordLastChangedUtc");


--
-- Name: IX_DiagnosticIds2_GeotabId; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_DiagnosticIds2_GeotabId" ON public."DiagnosticIds2" USING btree ("GeotabId") INCLUDE ("GeotabGUIDString");


--
-- Name: IX_Diagnostics2_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_Diagnostics2_RecordLastChangedUtc" ON public."Diagnostics2" USING btree ("RecordLastChangedUtc");


--
-- Name: IX_DriverChanges2_DateTime_Device_Type; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_DriverChanges2_DateTime_Device_Type" ON ONLY public."DriverChanges2" USING btree ("DateTime", "DeviceId", "Type");


--
-- Name: IX_DriverChanges2_DateTime_Driver_Type; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_DriverChanges2_DateTime_Driver_Type" ON ONLY public."DriverChanges2" USING btree ("DateTime", "DriverId", "Type");


--
-- Name: IX_DriverChanges2_DeviceId; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_DriverChanges2_DeviceId" ON ONLY public."DriverChanges2" USING btree ("DeviceId");


--
-- Name: IX_DriverChanges2_DriverId; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_DriverChanges2_DriverId" ON ONLY public."DriverChanges2" USING btree ("DriverId");


--
-- Name: IX_DriverChanges2_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_DriverChanges2_RecordLastChangedUtc" ON ONLY public."DriverChanges2" USING btree ("RecordLastChangedUtc");


--
-- Name: IX_DriverChanges2_Type; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_DriverChanges2_Type" ON ONLY public."DriverChanges2" USING btree ("Type");


--
-- Name: IX_EntityMetadata2_DateTime; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_EntityMetadata2_DateTime" ON ONLY public."EntityMetadata2" USING btree ("DateTime");


--
-- Name: IX_EntityMetadata2_DeviceId_DateTime_EntityType; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_EntityMetadata2_DeviceId_DateTime_EntityType" ON ONLY public."EntityMetadata2" USING btree ("DeviceId", "DateTime", "EntityType") WITH (deduplicate_items='true');


--
-- Name: IX_ExceptionEvents2_DeviceId; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_ExceptionEvents2_DeviceId" ON ONLY public."ExceptionEvents2" USING btree ("DeviceId");


--
-- Name: IX_ExceptionEvents2_DriverId; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_ExceptionEvents2_DriverId" ON ONLY public."ExceptionEvents2" USING btree ("DriverId");


--
-- Name: IX_ExceptionEvents2_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_ExceptionEvents2_RecordLastChangedUtc" ON ONLY public."ExceptionEvents2" USING btree ("RecordLastChangedUtc");


--
-- Name: IX_ExceptionEvents2_RuleId; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_ExceptionEvents2_RuleId" ON ONLY public."ExceptionEvents2" USING btree ("RuleId");


--
-- Name: IX_ExceptionEvents2_State; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_ExceptionEvents2_State" ON ONLY public."ExceptionEvents2" USING btree ("State");


--
-- Name: IX_ExceptionEvents2_TimeRange; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_ExceptionEvents2_TimeRange" ON ONLY public."ExceptionEvents2" USING btree ("ActiveFrom", "ActiveTo");


--
-- Name: IX_ExceptionEvents2_TimeRange_Driver_State; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_ExceptionEvents2_TimeRange_Driver_State" ON ONLY public."ExceptionEvents2" USING btree ("ActiveFrom", "ActiveTo", "DriverId", "State");


--
-- Name: IX_ExceptionEvents2_TimeRange_Rule_Driver_State; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_ExceptionEvents2_TimeRange_Rule_Driver_State" ON ONLY public."ExceptionEvents2" USING btree ("ActiveFrom", "ActiveTo", "RuleId", "DriverId", "State");


--
-- Name: IX_ExceptionEvents2_TimeRange_Rule_State; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_ExceptionEvents2_TimeRange_Rule_State" ON ONLY public."ExceptionEvents2" USING btree ("ActiveFrom", "ActiveTo", "RuleId", "State");


--
-- Name: IX_FaultData2_DateTime; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_FaultData2_DateTime" ON ONLY public."FaultData2" USING btree ("DateTime");


--
-- Name: IX_FaultData2_DeviceId_DateTime; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_FaultData2_DeviceId_DateTime" ON ONLY public."FaultData2" USING btree ("DeviceId", "DateTime");


--
-- Name: IX_FaultData2_Id; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_FaultData2_Id" ON ONLY public."FaultData2" USING btree (id) WITH (deduplicate_items='true');


--
-- Name: IX_FaultDataLocations2_DateTime_DeviceId_Filtered; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_FaultDataLocations2_DateTime_DeviceId_Filtered" ON ONLY public."FaultDataLocations2" USING btree ("DateTime", "DeviceId") WHERE ("LongLatProcessed" = false);


--
-- Name: IX_FaultDataLocations2_Id; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_FaultDataLocations2_Id" ON ONLY public."FaultDataLocations2" USING btree (id) WITH (deduplicate_items='true');


--
-- Name: IX_FaultDataLocations2_LongLatProcessed_DateTime_id; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_FaultDataLocations2_LongLatProcessed_DateTime_id" ON ONLY public."FaultDataLocations2" USING btree ("LongLatProcessed", "DateTime", id) WITH (deduplicate_items='true');


--
-- Name: IX_FaultDataLocations2_id_LongLatProcessed; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_FaultDataLocations2_id_LongLatProcessed" ON ONLY public."FaultDataLocations2" USING btree (id, "LongLatProcessed") WITH (deduplicate_items='true');


--
-- Name: IX_Groups2_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_Groups2_RecordLastChangedUtc" ON public."Groups2" USING btree ("RecordLastChangedUtc");


--
-- Name: IX_LogRecords2_DateTime; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_LogRecords2_DateTime" ON ONLY public."LogRecords2" USING btree ("DateTime");


--
-- Name: IX_LogRecords2_DeviceId_DateTime; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_LogRecords2_DeviceId_DateTime" ON ONLY public."LogRecords2" USING btree ("DeviceId", "DateTime") WITH (deduplicate_items='true');


--
-- Name: IX_LogRecords2_Id; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_LogRecords2_Id" ON ONLY public."LogRecords2" USING btree (id) WITH (deduplicate_items='true');


--
-- Name: IX_MyGeotabVersionInfo2_RecordCreationTimeUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_MyGeotabVersionInfo2_RecordCreationTimeUtc" ON public."MyGeotabVersionInfo2" USING btree ("RecordCreationTimeUtc");


--
-- Name: IX_OServiceTracking2_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_OServiceTracking2_RecordLastChangedUtc" ON public."OServiceTracking2" USING btree ("RecordLastChangedUtc");


--
-- Name: IX_Rules2_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_Rules2_RecordLastChangedUtc" ON public."Rules2" USING btree ("RecordLastChangedUtc");


--
-- Name: IX_StatusData2_DateTime; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_StatusData2_DateTime" ON ONLY public."StatusData2" USING btree ("DateTime");


--
-- Name: IX_StatusData2_DeviceId_DateTime; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_StatusData2_DeviceId_DateTime" ON ONLY public."StatusData2" USING btree ("DeviceId", "DateTime");


--
-- Name: IX_StatusData2_Id; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_StatusData2_Id" ON ONLY public."StatusData2" USING btree (id) WITH (deduplicate_items='true');


--
-- Name: IX_StatusDataLocations2_DateTime_DeviceId_Filtered; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_StatusDataLocations2_DateTime_DeviceId_Filtered" ON ONLY public."StatusDataLocations2" USING btree ("DateTime", "DeviceId") WHERE ("LongLatProcessed" = false);


--
-- Name: IX_StatusDataLocations2_Id; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_StatusDataLocations2_Id" ON ONLY public."StatusDataLocations2" USING btree (id) WITH (deduplicate_items='true');


--
-- Name: IX_StatusDataLocations2_LongLatProcessed_DateTime_id; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_StatusDataLocations2_LongLatProcessed_DateTime_id" ON ONLY public."StatusDataLocations2" USING btree ("LongLatProcessed", "DateTime", id) WITH (deduplicate_items='true');


--
-- Name: IX_StatusDataLocations2_id_LongLatProcessed; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_StatusDataLocations2_id_LongLatProcessed" ON ONLY public."StatusDataLocations2" USING btree (id, "LongLatProcessed") WITH (deduplicate_items='true');


--
-- Name: IX_Trips2_NextTripStart; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_Trips2_NextTripStart" ON ONLY public."Trips2" USING btree ("NextTripStart");


--
-- Name: IX_Trips2_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_Trips2_RecordLastChangedUtc" ON ONLY public."Trips2" USING btree ("RecordLastChangedUtc");


--
-- Name: IX_Users2_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_Users2_RecordLastChangedUtc" ON public."Users2" USING btree ("RecordLastChangedUtc");


--
-- Name: IX_ZoneTypes2_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_ZoneTypes2_RecordLastChangedUtc" ON public."ZoneTypes2" USING btree ("RecordLastChangedUtc");


--
-- Name: IX_Zones2_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_Zones2_RecordLastChangedUtc" ON public."Zones2" USING btree ("RecordLastChangedUtc");


--
-- Name: IX_stg_ChargeEvents2_id_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_stg_ChargeEvents2_id_RecordLastChangedUtc" ON public."stg_ChargeEvents2" USING btree (id, "RecordLastChangedUtc");


--
-- Name: IX_stg_Devices2_id_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_stg_Devices2_id_RecordLastChangedUtc" ON public."stg_Devices2" USING btree (id, "RecordLastChangedUtc" DESC);


--
-- Name: IX_stg_Diagnostics2_GeotabGUIDString_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_stg_Diagnostics2_GeotabGUIDString_RecordLastChangedUtc" ON public."stg_Diagnostics2" USING btree ("GeotabGUIDString", "RecordLastChangedUtc" DESC);


--
-- Name: IX_stg_DriverChanges2_id_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_stg_DriverChanges2_id_RecordLastChangedUtc" ON public."stg_DriverChanges2" USING btree (id, "RecordLastChangedUtc");


--
-- Name: IX_stg_ExceptionEvents2_id_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_stg_ExceptionEvents2_id_RecordLastChangedUtc" ON public."stg_ExceptionEvents2" USING btree (id, "RecordLastChangedUtc");


--
-- Name: IX_stg_Groups2_GeotabId_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_stg_Groups2_GeotabId_RecordLastChangedUtc" ON public."stg_Groups2" USING btree ("GeotabId", "RecordLastChangedUtc" DESC);


--
-- Name: IX_stg_Rules2_GeotabId_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_stg_Rules2_GeotabId_RecordLastChangedUtc" ON public."stg_Rules2" USING btree ("GeotabId", "RecordLastChangedUtc" DESC);


--
-- Name: IX_stg_Trips2_DeviceId_Start_EntityStatus; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_stg_Trips2_DeviceId_Start_EntityStatus" ON public."stg_Trips2" USING btree ("DeviceId", "Start", "EntityStatus");


--
-- Name: IX_stg_Users2_id_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_stg_Users2_id_RecordLastChangedUtc" ON public."stg_Users2" USING btree (id, "RecordLastChangedUtc" DESC);


--
-- Name: IX_stg_ZoneTypes2_GeotabId_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_stg_ZoneTypes2_GeotabId_RecordLastChangedUtc" ON public."stg_ZoneTypes2" USING btree ("GeotabId", "RecordLastChangedUtc" DESC);


--
-- Name: IX_stg_Zones2_id_RecordLastChangedUtc; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "IX_stg_Zones2_id_RecordLastChangedUtc" ON public."stg_Zones2" USING btree (id, "RecordLastChangedUtc" DESC);


--
-- Name: UI_Diagnostics2_GeotabGUIDString; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE UNIQUE INDEX "UI_Diagnostics2_GeotabGUIDString" ON public."Diagnostics2" USING btree ("GeotabGUIDString");


--
-- Name: fki_FK_FaultDataLocations2_FaultData2; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "fki_FK_FaultDataLocations2_FaultData2" ON ONLY public."FaultDataLocations2" USING btree (id);


--
-- Name: fki_FK_StatusDataLocations2_StatusData2; Type: INDEX; Schema: public; Owner: geotabadapter_client
--

CREATE INDEX "fki_FK_StatusDataLocations2_StatusData2" ON ONLY public."StatusDataLocations2" USING btree (id);


--
-- Name: BinaryData2 FK_BinaryData2_Devices2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."BinaryData2"
    ADD CONSTRAINT "FK_BinaryData2_Devices2" FOREIGN KEY ("DeviceId") REFERENCES public."Devices2"(id);


--
-- Name: ChargeEvents2 FK_ChargeEvents2_Devices2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."ChargeEvents2"
    ADD CONSTRAINT "FK_ChargeEvents2_Devices2" FOREIGN KEY ("DeviceId") REFERENCES public."Devices2"(id);


--
-- Name: DiagnosticIds2 FK_DiagnosticIds2_Diagnostics2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."DiagnosticIds2"
    ADD CONSTRAINT "FK_DiagnosticIds2_Diagnostics2" FOREIGN KEY ("GeotabGUIDString") REFERENCES public."Diagnostics2"("GeotabGUIDString");


--
-- Name: DiagnosticIds2 FK_DiagnosticIds2_Diagnostics21; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE ONLY public."DiagnosticIds2"
    ADD CONSTRAINT "FK_DiagnosticIds2_Diagnostics21" FOREIGN KEY ("FormerShimGeotabGUIDString") REFERENCES public."Diagnostics2"("GeotabGUIDString");


--
-- Name: DriverChanges2 FK_DriverChanges2_Devices2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."DriverChanges2"
    ADD CONSTRAINT "FK_DriverChanges2_Devices2" FOREIGN KEY ("DeviceId") REFERENCES public."Devices2"(id);


--
-- Name: DriverChanges2 FK_DriverChanges2_Users2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."DriverChanges2"
    ADD CONSTRAINT "FK_DriverChanges2_Users2" FOREIGN KEY ("DriverId") REFERENCES public."Users2"(id);


--
-- Name: ExceptionEvents2 FK_ExceptionEvents2_Devices2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."ExceptionEvents2"
    ADD CONSTRAINT "FK_ExceptionEvents2_Devices2" FOREIGN KEY ("DeviceId") REFERENCES public."Devices2"(id);


--
-- Name: ExceptionEvents2 FK_ExceptionEvents2_Rules2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."ExceptionEvents2"
    ADD CONSTRAINT "FK_ExceptionEvents2_Rules2" FOREIGN KEY ("RuleId") REFERENCES public."Rules2"(id);


--
-- Name: ExceptionEvents2 FK_ExceptionEvents2_Users2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."ExceptionEvents2"
    ADD CONSTRAINT "FK_ExceptionEvents2_Users2" FOREIGN KEY ("DriverId") REFERENCES public."Users2"(id);


--
-- Name: FaultData2 FK_FaultData2_Devices2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."FaultData2"
    ADD CONSTRAINT "FK_FaultData2_Devices2" FOREIGN KEY ("DeviceId") REFERENCES public."Devices2"(id);


--
-- Name: FaultData2 FK_FaultData2_DiagnosticIds2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."FaultData2"
    ADD CONSTRAINT "FK_FaultData2_DiagnosticIds2" FOREIGN KEY ("DiagnosticId") REFERENCES public."DiagnosticIds2"(id);


--
-- Name: FaultData2 FK_FaultData2_Users2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."FaultData2"
    ADD CONSTRAINT "FK_FaultData2_Users2" FOREIGN KEY ("DismissUserId") REFERENCES public."Users2"(id);


--
-- Name: LogRecords2 FK_LogRecords2_Devices2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."LogRecords2"
    ADD CONSTRAINT "FK_LogRecords2_Devices2" FOREIGN KEY ("DeviceId") REFERENCES public."Devices2"(id) ON UPDATE CASCADE ON DELETE CASCADE;


--
-- Name: StatusData2 FK_StatusData2_Devices2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."StatusData2"
    ADD CONSTRAINT "FK_StatusData2_Devices2" FOREIGN KEY ("DeviceId") REFERENCES public."Devices2"(id);


--
-- Name: StatusData2 FK_StatusData2_DiagnosticIds2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."StatusData2"
    ADD CONSTRAINT "FK_StatusData2_DiagnosticIds2" FOREIGN KEY ("DiagnosticId") REFERENCES public."DiagnosticIds2"(id);


--
-- Name: Trips2 FK_Trips2_Devices2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."Trips2"
    ADD CONSTRAINT "FK_Trips2_Devices2" FOREIGN KEY ("DeviceId") REFERENCES public."Devices2"(id);


--
-- Name: Trips2 FK_Trips2_Users2; Type: FK CONSTRAINT; Schema: public; Owner: geotabadapter_client
--

ALTER TABLE public."Trips2"
    ADD CONSTRAINT "FK_Trips2_Users2" FOREIGN KEY ("DriverId") REFERENCES public."Users2"(id);


--
-- PostgreSQL database dump complete
--
/*** [END] Part 2: pgAdmin-Generated Script (tables, sequences, views) ***/ 



/*** [START] Part 3: pgAdmin-Generated Script (functions) ***/
--
-- Name: spFaultData2WithLagLeadLongLatBatch(integer, integer, integer); Type: FUNCTION; Schema: public; Owner: geotabadapter_client
--

CREATE FUNCTION public."spFaultData2WithLagLeadLongLatBatch"("MaxDaysPerBatch" integer, "MaxBatchSize" integer, "BufferMinutes" integer) RETURNS TABLE(id bigint, "GeotabId" character varying, "FaultDataDateTime" timestamp without time zone, "DeviceId" bigint, "LagDateTime" timestamp without time zone, "LagLatitude" double precision, "LagLongitude" double precision, "LagSpeed" real, "LeadDateTime" timestamp without time zone, "LeadLatitude" double precision, "LeadLongitude" double precision, "LogRecords2MinDateTime" timestamp without time zone, "LogRecords2MaxDateTime" timestamp without time zone, "DeviceLogRecords2MinDateTime" timestamp without time zone, "DeviceLogRecords2MaxDateTime" timestamp without time zone)
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description: Returns a batch of FaultData2 records with additional
--              metadata about the LogRecords2 table. Each returned record
--              also contains the DateTime, Latitude and Longitude values of the LogRecord2
--              records with DateTimes immediately before (or equal to) and after the 
--              DateTime of the FaultData2 record. This result set is intended to be used
--              for interpolation of location coordinates, speed, bearing and compass
--              direction for the subject FaultData2 records.
--
-- Parameters:
--		MaxDaysPerBatch: The maximum number of days over which unprocessed FaultData records 
--			in a batch can span.
--		MaxBatchSize: The maximum number of unprocessed FaultData records to retrieve for 
--			interpolation per batch.
--		BufferMinutes: When getting the DateTime range of a batch of unprocessed FaultData 
--			records, this buffer is applied to either end of the DateTime range when 
--			selecting LogRecords to use for interpolation such that lag LogRecords can be 
--			obtained for records that are "early" in the batch and lead LogRecords can be 
--			obtained for records that are "late" in the batch.
-- ==========================================================================================
DECLARE
	-- Constants:
	min_allowed_max_days_per_batch INTEGER := 1;
	max_allowed_max_days_per_batch INTEGER := 10;
	min_allowed_max_batch_size INTEGER := 10000;
	max_allowed_max_batch_size INTEGER := 500000;
	min_allowed_buffer_minutes INTEGER := 10;
	max_allowed_buffer_minutes INTEGER := 1440;
	
    -- The maximum number of days that can be spanned in a batch.
    max_days_per_batch INTEGER := "MaxDaysPerBatch";
    -- The maximum number of records to return.
    max_batch_size INTEGER := "MaxBatchSize";
    -- Buffer period, in minutes, for fetching encompassing values.
    buffer_minutes INTEGER := "BufferMinutes";

    -- Variables
	default_datetime TIMESTAMP WITHOUT TIME ZONE := '1900-01-01'::TIMESTAMP WITHOUT TIME ZONE;
    faultdata2_primary_partition_max_datetime TIMESTAMP WITHOUT TIME ZONE;
    logrecords2_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    logrecords2_max_datetime TIMESTAMP WITHOUT TIME ZONE;
    function_name TEXT := 'spFaultData2WithLagLeadLongLatBatch';
    unprocessed_faultdata_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    unprocessed_faultdata_max_allowed_datetime TIMESTAMP WITHOUT TIME ZONE;
    unprocessed_faultdata2_batch_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    unprocessed_faultdata2_batch_max_datetime TIMESTAMP WITHOUT TIME ZONE;		
    buffered_unprocessed_faultdata2_batch_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    buffered_unprocessed_faultdata2_batch_max_datetime TIMESTAMP WITHOUT TIME ZONE;			
    function_start_time TIMESTAMP;
    start_time TIMESTAMP;
    end_time TIMESTAMP;
    start_time_string TEXT;
    duration_string TEXT;
    record_count INTEGER;
BEGIN
	-- ======================================================================================
    -- Log start of stored procedure execution.
    function_start_time := CLOCK_TIMESTAMP();
    start_time := CLOCK_TIMESTAMP();
    start_time_string := TO_CHAR(start_time, 'YYYY-MM-DD HH24:MI:SS');
    RAISE NOTICE 'Executing function ''%'' Start: %', function_name, start_time_string;
    RAISE NOTICE '> max_days_per_batch: %', max_days_per_batch;
    RAISE NOTICE '> max_batch_size: %', max_batch_size;
    RAISE NOTICE '> buffer_minutes: %', buffer_minutes;
	
	-- ======================================================================================
    -- STEP 1: Validate input parameter values.
	RAISE NOTICE 'Step 1 [Validating input parameter values]...';
	
	-- MaxDaysPerBatch
	IF max_days_per_batch < min_allowed_max_days_per_batch OR max_days_per_batch > max_allowed_max_days_per_batch THEN
		RAISE EXCEPTION 'ERROR: MaxDaysPerBatch (%) is out of the allowed range [%, %].', 
			max_days_per_batch, min_allowed_max_days_per_batch, max_allowed_max_days_per_batch;
	END IF;

	-- MaxBatchSize
	IF max_batch_size < min_allowed_max_batch_size OR max_batch_size > max_allowed_max_batch_size THEN
		RAISE EXCEPTION 'ERROR: MaxBatchSize (%) is out of the allowed range [%, %].', 
			max_batch_size, min_allowed_max_batch_size, max_allowed_max_batch_size;
	END IF;

	-- BufferMinutes
	IF buffer_minutes < min_allowed_buffer_minutes OR buffer_minutes > max_allowed_buffer_minutes THEN
		RAISE EXCEPTION 'ERROR: BufferMinutes (%) is out of the allowed range [%, %].', 
			buffer_minutes, min_allowed_buffer_minutes, max_allowed_buffer_minutes;
	END IF;	
	
	-- Log
    end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds'; 
    RAISE NOTICE 'STEP 1 completed. Duration: %', duration_string;
    start_time := end_time;

	-- ======================================================================================
    -- STEP 2: Get the max DateTime value from the EARLIEST partition in the FaultData2 table.
	SELECT MAX(fd."DateTime") 
	INTO faultdata2_primary_partition_max_datetime
	FROM public."FaultDataLocations2_default" fd;
	
	-- If no data is found, set a default value
	IF faultdata2_primary_partition_max_datetime IS NULL THEN
	    faultdata2_primary_partition_max_datetime := default_datetime;
	END IF;
	
	-- Log the duration and the retrieved value (using RAISE NOTICE for logging)
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000;
	RAISE NOTICE 'STEP 2 Duration: % milliseconds', duration_string;
	RAISE NOTICE '> faultdata2_primary_partition_max_datetime: %', faultdata2_primary_partition_max_datetime;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 3:
	-- Get min and max DateTime values by Device for unprocessed FaultDataLocations2
	-- records. Also get each such Device's first and last LogRecords2 DateTime from the
	-- earliest of those unprocessed DateTimes on. Do this ONLY for Devices that have both
	-- FaultData and LogRecords. Exclude data from the EARLIEST partition.
	-- Each Device's first and last LogRecords2 DateTime is found by two lookups on
	-- IX_LogRecords2_DeviceId_DateTime, rather than by aggregating every LogRecords2 record
	-- from that earliest DateTime on. CROSS JOIN LATERAL leaves out a Device with none.
	DROP TABLE IF EXISTS "TMP_DeviceDataMinMaxDateTimes";

	-- Create and populate the temporary table
	CREATE TEMP TABLE "TMP_DeviceDataMinMaxDateTimes" AS
	WITH FaultDataMinMax AS (
	    SELECT fdl."DeviceId",
	           MIN(fdl."DateTime") AS "DeviceFaultData2MinDateTime",
	           MAX(fdl."DateTime") AS "DeviceFaultData2MaxDateTime"
	    FROM public."FaultDataLocations2" fdl
	    WHERE fdl."DateTime" > faultdata2_primary_partition_max_datetime
	      AND fdl."LongLatProcessed" = false
	    GROUP BY fdl."DeviceId"
	),
	LowerBound AS (
	    SELECT MIN("DeviceFaultData2MinDateTime") AS "MinDateTime" FROM FaultDataMinMax
	)
	SELECT fd."DeviceId",
	       fd."DeviceFaultData2MinDateTime",
	       fd."DeviceFaultData2MaxDateTime",
	       lrmin."DateTime" AS "DeviceLogRecords2MinDateTime",
	       lrmax."DateTime" AS "DeviceLogRecords2MaxDateTime"
	FROM FaultDataMinMax fd
	CROSS JOIN LowerBound b
	CROSS JOIN LATERAL (
	    SELECT lr."DateTime"
	    FROM public."LogRecords2" lr
	    WHERE lr."DeviceId" = fd."DeviceId"
	      AND lr."DateTime" >= b."MinDateTime"
	    ORDER BY lr."DateTime" ASC
	    LIMIT 1
	) lrmin
	CROSS JOIN LATERAL (
	    SELECT lr."DateTime"
	    FROM public."LogRecords2" lr
	    WHERE lr."DeviceId" = fd."DeviceId"
	      AND lr."DateTime" >= b."MinDateTime"
	    ORDER BY lr."DateTime" DESC
	    LIMIT 1
	) lrmax;	

    -- -- Log
	GET DIAGNOSTICS record_count = ROW_COUNT;
    end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds'; 
	RAISE NOTICE 'STEP 3 (Create tmp_device_data_min_max_date_times) Duration: %', duration_string;
    RAISE NOTICE '> Record Count: %', record_count;
    start_time := end_time;

	-- ======================================================================================
	-- STEP 3A: 
	-- Add indexes to temporary table.
	CREATE INDEX IF NOT EXISTS "IX_TMP_DeviceDataMinMaxDateTimes_DeviceId" 
	ON "TMP_DeviceDataMinMaxDateTimes" ("DeviceId");
	
	CREATE INDEX IF NOT EXISTS "IX_TMP_DeviceDataMinMaxDateTimes_DeviceLogRecords2MinDateTime" 
	ON "TMP_DeviceDataMinMaxDateTimes" ("DeviceLogRecords2MinDateTime");
	
	CREATE INDEX IF NOT EXISTS "IX_TMP_DeviceDataMinMaxDateTimes_DeviceLogRecords2MaxDateTime" 
	ON "TMP_DeviceDataMinMaxDateTimes" ("DeviceLogRecords2MaxDateTime");

    -- Log
    end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds'; 
    RAISE NOTICE 'STEP 3A (Index TMP_DeviceDataMinMaxDateTimes) Duration: %', duration_string;
    start_time := end_time;

	-- ======================================================================================
	-- STEP 4:
	-- Get the DateTime of the unprocessed FaultDataLocations2 record with the lowest 
	-- DateTime value that is greater than the max DateTime value from the EARLIEST partition
	-- in the FaultDataLocations2 table.
	
	SELECT MIN(ddmm."DeviceFaultData2MinDateTime") INTO unprocessed_faultdata_min_datetime 
	FROM "TMP_DeviceDataMinMaxDateTimes" ddmm;
	
	-- Determine the maximum allowed DateTime for the current batch based on adding max_days_per_batch
	-- to the unprocessed_faultdata_min_datetime. The purpose of this is to limit the number of 
	-- partitions that must be scanned as well as the potential number of LogRecords that
	-- may be returned in subsequent queries - which may be insignificant with smaller fleets,
	-- but can have a huge impact with larger fleets and their associated data volumes.
	unprocessed_faultdata_max_allowed_datetime := 
	    (unprocessed_faultdata_min_datetime + (max_days_per_batch || ' days')::interval) - interval '1 second'; 
	
	-- Get the minimum DateTime value of any LogRecord.
	SELECT MIN(ddmm."DeviceLogRecords2MinDateTime") INTO logrecords2_min_datetime
	FROM "TMP_DeviceDataMinMaxDateTimes" ddmm;
	
	-- Get the maximum DateTime value of any LogRecord.
	SELECT MAX(ddmm."DeviceLogRecords2MaxDateTime") INTO logrecords2_max_datetime 
	FROM "TMP_DeviceDataMinMaxDateTimes" ddmm;
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 4 Duration: %', duration_string;
	RAISE NOTICE '> unprocessed_faultdata_min_datetime: %', unprocessed_faultdata_min_datetime;
	RAISE NOTICE '> unprocessed_faultdata_max_allowed_datetime: %', unprocessed_faultdata_max_allowed_datetime;
	RAISE NOTICE '> logrecords2_min_datetime: %', logrecords2_min_datetime;
	RAISE NOTICE '> logrecords2_max_datetime: %', logrecords2_max_datetime;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 5:
	-- Get up to the first max_batch_size of FaultDataLocations2 records within the 
	-- unprocessed_faultdata_min_datetime to unprocessed_faultdata_max_allowed_datetime DateTime 
	-- range. Also make sure not to exceed the logrecords2_max_datetime.
	DROP TABLE IF EXISTS "TMP_BatchFaultDataLocationIds";
	
	CREATE TEMP TABLE "TMP_BatchFaultDataLocationIds" AS
	SELECT fdl.id
	FROM public."FaultDataLocations2" fdl
	INNER JOIN "TMP_DeviceDataMinMaxDateTimes" ddmmdt ON fdl."DeviceId" = ddmmdt."DeviceId"
	WHERE fdl."LongLatProcessed" = false
	  AND fdl."DateTime" BETWEEN unprocessed_faultdata_min_datetime AND unprocessed_faultdata_max_allowed_datetime
	  AND fdl."DateTime" <= logrecords2_max_datetime
	LIMIT max_batch_size;
	
	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 5 (Create TMP_BatchFaultDataLocationIds) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 5A:
	-- Add index to temporary table.
	CREATE INDEX "IX_TMP_BatchFaultDataLocationIds_id" 
	ON "TMP_BatchFaultDataLocationIds" (id);
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 5A (Index TMP_BatchFaultDataLocationIds) Duration: %', duration_string;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 6:
	-- Get the batch of unprocessed FaultData2 records.
	DROP TABLE IF EXISTS "TMP_UnprocessedFaultData2Batch";

	CREATE TEMP TABLE "TMP_UnprocessedFaultData2Batch" AS
	SELECT bfdl.id,
		fd."GeotabId",
		fdl."DateTime",
		fdl."DeviceId",
		logrecords2_min_datetime AS "LogRecords2MinDateTime",
		logrecords2_max_datetime AS "LogRecords2MaxDateTime",
		dlrmm."DeviceLogRecords2MinDateTime",
		dlrmm."DeviceLogRecords2MaxDateTime"
	FROM  "TMP_BatchFaultDataLocationIds" bfdl
	LEFT JOIN public."FaultDataLocations2" fdl 
		ON bfdl.id = fdl.id
	LEFT JOIN "TMP_DeviceDataMinMaxDateTimes" dlrmm 
		ON fdl."DeviceId" = dlrmm."DeviceId"	
	LEFT JOIN public."FaultData2" fd
		ON bfdl.id = fd.id
	WHERE fd."DateTime" BETWEEN unprocessed_faultdata_min_datetime AND unprocessed_faultdata_max_allowed_datetime;

	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 6 (Create TMP_UnprocessedFaultData2Batch) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 6A: 
	-- Add indexes to temporary table.
	CREATE INDEX "IX_TMP_UnprocessedFaultData2Batch_id" 
	ON "TMP_UnprocessedFaultData2Batch" ("id");
	
	CREATE INDEX "IX_TMP_UnprocessedFaultData2Batch_DateTime" 
	ON "TMP_UnprocessedFaultData2Batch" ("DateTime");
	
	CREATE INDEX "IX_TMP_UnprocessedFaultData2Batch_DeviceId_DateTime" 
	ON "TMP_UnprocessedFaultData2Batch" ("DeviceId", "DateTime");
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 6A (Index TMP_UnprocessedFaultData2Batch) Duration: %', duration_string;
	start_time := end_time;	

	-- ======================================================================================
	-- STEP 7:
	-- Get the min and max DateTime values from TMP_UnprocessedFaultData2Batch.
	SELECT MIN("DateTime") INTO unprocessed_faultdata2_batch_min_datetime
	FROM "TMP_UnprocessedFaultData2Batch";	
	
	SELECT MAX("DateTime") INTO unprocessed_faultdata2_batch_max_datetime
	FROM "TMP_UnprocessedFaultData2Batch";
	
	buffered_unprocessed_faultdata2_batch_min_datetime := unprocessed_faultdata2_batch_min_datetime - (buffer_minutes || ' minutes')::interval;
	buffered_unprocessed_faultdata2_batch_max_datetime := unprocessed_faultdata2_batch_max_datetime + (buffer_minutes || ' minutes')::interval;	

	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 7 Duration: %', duration_string;
	RAISE NOTICE '> unprocessed_faultdata2_batch_min_datetime: %', unprocessed_faultdata2_batch_min_datetime;
	RAISE NOTICE '> unprocessed_faultdata2_batch_max_datetime: %', unprocessed_faultdata2_batch_max_datetime;
	RAISE NOTICE '> buffered_unprocessed_faultdata2_batch_min_datetime: %', buffered_unprocessed_faultdata2_batch_min_datetime;
	RAISE NOTICE '> buffered_unprocessed_faultdata2_batch_max_datetime: %', buffered_unprocessed_faultdata2_batch_max_datetime;	
	start_time := end_time;

	-- ======================================================================================
	-- STEP 8:
	-- Get the Ids of all records from the LogRecords2 table that serve as lag, equal or lead
	-- to records in the TMP_UnprocessedFaultData2Batch based on DateTime.	
	-- Use the EntityMetadata2 table for speed in this step. Note: EntityType 1 = LogRecord.
	DROP TABLE IF EXISTS "TMP_LogRecordIdsForUnprocessedFaultData2Batch";
	
	CREATE TEMP TABLE "TMP_LogRecordIdsForUnprocessedFaultData2Batch" AS
	SELECT 
	    ufdb.id AS "UnprocessedFaultDataEntityId",
	    emlaglr."EntityId" AS "LagLogRecordEntityId",
	    emleadlr."EntityId" AS "LeadLogRecordEntityId"
	FROM 
	    "TMP_UnprocessedFaultData2Batch" ufdb
	LEFT JOIN LATERAL (
	    SELECT em."EntityId"
	    FROM public."EntityMetadata2" em
	    WHERE em."EntityType" = 1 
	      AND em."DeviceId" = ufdb."DeviceId" 
		  AND em."DateTime" >= buffered_unprocessed_faultdata2_batch_min_datetime
	      AND em."DateTime" <= ufdb."DateTime"
	    ORDER BY em."DateTime" DESC
	    LIMIT 1
	) emlaglr ON true
	LEFT JOIN LATERAL (
	    SELECT em."EntityId"
	    FROM public."EntityMetadata2" em
	    WHERE em."EntityType" = 1 
	      AND em."DeviceId" = ufdb."DeviceId"
		  AND em."DateTime" <= buffered_unprocessed_faultdata2_batch_max_datetime
	      AND em."DateTime" > ufdb."DateTime"
	    ORDER BY em."DateTime" ASC
	    LIMIT 1
	) emleadlr ON true;

	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 8 (Create TMP_LogRecordIdsForUnprocessedFaultData2Batch) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 8A:
	-- Add indexes to temporary table.
	CREATE INDEX "IX_TMP_LRIdsForUnprocessedFD2Batch_UnprocessedFDEntityId"
	ON "TMP_LogRecordIdsForUnprocessedFaultData2Batch" ("UnprocessedFaultDataEntityId");
	
	CREATE INDEX "IX_TMP_LRIdsForUnprocessedFD2Batch_LagLREntityId"
	ON "TMP_LogRecordIdsForUnprocessedFaultData2Batch" ("LagLogRecordEntityId");

	CREATE INDEX "IX_TMP_LRIdsForUnprocessedFD2Batch_LeadLREntityId"
	ON "TMP_LogRecordIdsForUnprocessedFaultData2Batch" ("LeadLogRecordEntityId");

	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 8A (Index TMP_LogRecordIdsForUnprocessedFaultData2Batch) Duration: %', duration_string;
	start_time := end_time;	

	-- ======================================================================================
	-- STEP 9:
	-- Produce and return the final output, sorted by FaultDataDateTime. Achieve this by 
	-- joining the TMP_LogRecordIdsForUnprocessedFaultData2Batch records to the FaultData2
	-- and LogRecords2 tables via multiple CTEs and combining the results. The DateTime 
	-- filters on the CTE queries are critical to ensuring partition pruning to achieve solid
	-- performance.
	RETURN QUERY
	WITH "FaultDataCols" AS (
		SELECT ufdllbatch."UnprocessedFaultDataEntityId" AS "id",
			   fd."GeotabId",
			   fd."DateTime" AS "FaultDataDateTime",
			   fd."DeviceId"
		FROM "TMP_LogRecordIdsForUnprocessedFaultData2Batch" ufdllbatch
		LEFT JOIN public."FaultData2" fd
			ON ufdllbatch."UnprocessedFaultDataEntityId" = fd.id
		   AND fd."DateTime" BETWEEN buffered_unprocessed_faultdata2_batch_min_datetime
								AND buffered_unprocessed_faultdata2_batch_max_datetime
	),
	"LagLogRecordCols" AS (
		SELECT ufdllbatch."UnprocessedFaultDataEntityId",
			   laglr."DateTime" AS "LagDateTime",
			   laglr."Latitude" AS "LagLatitude",
			   laglr."Longitude" AS "LagLongitude",
			   laglr."Speed" AS "LagSpeed"
		FROM "TMP_LogRecordIdsForUnprocessedFaultData2Batch" ufdllbatch
		LEFT JOIN public."LogRecords2" laglr
			ON ufdllbatch."LagLogRecordEntityId" = laglr.id
		   AND laglr."DateTime" BETWEEN buffered_unprocessed_faultdata2_batch_min_datetime
								AND buffered_unprocessed_faultdata2_batch_max_datetime
	),
	"LeadLogRecordCols" AS (
		SELECT ufdllbatch."UnprocessedFaultDataEntityId",
			   leadlr."DateTime" AS "LeadDateTime",
			   leadlr."Latitude" AS "LeadLatitude",
			   leadlr."Longitude" AS "LeadLongitude"
		FROM "TMP_LogRecordIdsForUnprocessedFaultData2Batch" ufdllbatch
		LEFT JOIN public."LogRecords2" leadlr
			ON ufdllbatch."LeadLogRecordEntityId" = leadlr.id
		   AND leadlr."DateTime" BETWEEN buffered_unprocessed_faultdata2_batch_min_datetime
								AND buffered_unprocessed_faultdata2_batch_max_datetime
	)
	SELECT fdcols."id", 
		fdcols."GeotabId", 
		fdcols."FaultDataDateTime", 
		fdcols."DeviceId", 
		laglrcols."LagDateTime", 
		laglrcols."LagLatitude", 
		laglrcols."LagLongitude", 
		laglrcols."LagSpeed",
		leadlrcols."LeadDateTime", 
		leadlrcols."LeadLatitude", 
		leadlrcols."LeadLongitude", 
		logrecords2_min_datetime AS "LogRecords2MinDateTime",
		logrecords2_max_datetime AS "LogRecords2MaxDateTime",
		ddmm."DeviceLogRecords2MinDateTime",
		ddmm."DeviceLogRecords2MaxDateTime"
	FROM "FaultDataCols" fdcols
	LEFT JOIN "LagLogRecordCols" laglrcols 
		ON fdcols."id" = laglrcols."UnprocessedFaultDataEntityId"
	LEFT JOIN "LeadLogRecordCols" leadlrcols 
		ON fdcols."id" = leadlrcols."UnprocessedFaultDataEntityId"
	LEFT JOIN "TMP_DeviceDataMinMaxDateTimes" ddmm
		ON fdcols."DeviceId" = ddmm."DeviceId"
	ORDER BY fdcols."FaultDataDateTime";

	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 9 (Return final output) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 10:
	-- Drop temporary tables.
	DROP TABLE IF EXISTS "TMP_DeviceDataMinMaxDateTimes";
	DROP TABLE IF EXISTS "TMP_BatchFaultDataLocationIds";
	DROP TABLE IF EXISTS "TMP_UnprocessedFaultData2Batch";
	DROP TABLE IF EXISTS "TMP_LogRecordIdsForUnprocessedFaultData2Batch";
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 10 (Drop temporary tables) Duration: %', duration_string;
	start_time := end_time;
	
	-- ======================================================================================
	-- Log end of function execution.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - function_start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'Function ''%'' executed successfully. Total Duration: %', function_name, duration_string;
	
EXCEPTION
    WHEN others THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_DeviceDataMinMaxDateTimes";
		DROP TABLE IF EXISTS "TMP_BatchFaultDataLocationIds";
		DROP TABLE IF EXISTS "TMP_UnprocessedFaultData2Batch";
		DROP TABLE IF EXISTS "TMP_LogRecordIdsForUnprocessedFaultData2Batch";

        -- Handle any errors.
        RAISE NOTICE 'An unexpected error occurred: %', SQLERRM;
END;
$$;


ALTER FUNCTION public."spFaultData2WithLagLeadLongLatBatch"("MaxDaysPerBatch" integer, "MaxBatchSize" integer, "BufferMinutes" integer) OWNER TO geotabadapter_client;

--
-- Name: spMerge_stg_ChargeEvents2(); Type: FUNCTION; Schema: public; Owner: geotabadapter_client
--

CREATE FUNCTION public."spMerge_stg_ChargeEvents2"() RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description:
--  Upserts records from the stg_ChargeEvents2 staging table to the ChargeEvents2
--  table and then truncates the staging table. Handles changes to the StartTime
--  (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--  - Uses a multi-step process (DELETE movers + MERGE) within a transaction.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless keys_ChargeEvents2 is being maintained.
    PERFORM public."fnKeys_AssertMaintained"('ChargeEvents2');


	-- Create temporary table to store IDs of any records where "StartTime" has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "StartTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "StartTime")
    );
	
    -- De-duplicate staging table by selecting the latest record per "id".
    -- Uses DISTINCT ON to keep only the latest record per "id", ordering by RecordLastChangedUtc descending.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_ChargeEvents2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Index the temp table for efficient joins and conflict detection.
    -- Index on "id" for identifying movers.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    -- Index on ("StartTime", "id") for the INSERT ... ON CONFLICT.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("StartTime", "id");
    ANALYZE "TMP_DeduplicatedStaging";

	-- Identify records where StartTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "StartTime")
    SELECT s."id", k."StartTime"
    FROM "TMP_DeduplicatedStaging" s
    JOIN public."keys_ChargeEvents2" k ON k."id" = s."id"
    WHERE s."StartTime" <> k."StartTime";

	-- Delete the old versions of these records from the target table.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";
        DELETE FROM public."ChargeEvents2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."StartTime" = m."StartTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- "Movers" will be inserted because their old versions were deleted.
    -- Existing records (non-movers) with matching ("StartTime", "id") will be updated if data changed.
    -- Entirely new records will be inserted.
    INSERT INTO public."ChargeEvents2" AS d (
        "id",
        "GeotabId",
        "ChargeIsEstimated",
        "ChargeType",
        "DeviceId",
        "DurationTicks",
        "EndStateOfCharge",
        "EnergyConsumedKwh",
        "EnergyUsedSinceLastChargeKwh",
        "Latitude",
        "Longitude",
        "MaxACVoltage",
        "MeasuredBatteryEnergyInKwh",
        "MeasuredBatteryEnergyOutKwh",
        "MeasuredOnBoardChargerEnergyInKwh",
        "MeasuredOnBoardChargerEnergyOutKwh",
        "PeakPowerKw",
        "StartStateOfCharge",
        "StartTime",
        "TripStop",
        "Version",
        "RecordLastChangedUtc"
    )
    SELECT
        s."id",
        s."GeotabId",
        s."ChargeIsEstimated",
        s."ChargeType",
        s."DeviceId",
        s."DurationTicks",
        s."EndStateOfCharge",
        s."EnergyConsumedKwh",
        s."EnergyUsedSinceLastChargeKwh",
        s."Latitude",
        s."Longitude",
        s."MaxACVoltage",
        s."MeasuredBatteryEnergyInKwh",
        s."MeasuredBatteryEnergyOutKwh",
        s."MeasuredOnBoardChargerEnergyInKwh",
        s."MeasuredOnBoardChargerEnergyOutKwh",
        s."PeakPowerKw",
        s."StartStateOfCharge",
        s."StartTime",
        s."TripStop",
        s."Version",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("StartTime", "id") -- Conflict on the full Primary Key of ChargeEvents2
    DO UPDATE SET
		-- "StartTime" and "id" excluded since they are subject of ON CONFLICT.	
        "GeotabId" = EXCLUDED."GeotabId",
        "ChargeIsEstimated" = EXCLUDED."ChargeIsEstimated",
        "ChargeType" = EXCLUDED."ChargeType",
        "DeviceId" = EXCLUDED."DeviceId",
        "DurationTicks" = EXCLUDED."DurationTicks",
        "EndStateOfCharge" = EXCLUDED."EndStateOfCharge",
        "EnergyConsumedKwh" = EXCLUDED."EnergyConsumedKwh",
        "EnergyUsedSinceLastChargeKwh" = EXCLUDED."EnergyUsedSinceLastChargeKwh",
        "Latitude" = EXCLUDED."Latitude",
        "Longitude" = EXCLUDED."Longitude",
        "MaxACVoltage" = EXCLUDED."MaxACVoltage",
        "MeasuredBatteryEnergyInKwh" = EXCLUDED."MeasuredBatteryEnergyInKwh",
        "MeasuredBatteryEnergyOutKwh" = EXCLUDED."MeasuredBatteryEnergyOutKwh",
        "MeasuredOnBoardChargerEnergyInKwh" = EXCLUDED."MeasuredOnBoardChargerEnergyInKwh",
        "MeasuredOnBoardChargerEnergyOutKwh" = EXCLUDED."MeasuredOnBoardChargerEnergyOutKwh",
        "PeakPowerKw" = EXCLUDED."PeakPowerKw",
        "StartStateOfCharge" = EXCLUDED."StartStateOfCharge",
        "TripStop" = EXCLUDED."TripStop",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
        OR d."ChargeIsEstimated" IS DISTINCT FROM EXCLUDED."ChargeIsEstimated"
        OR d."ChargeType" IS DISTINCT FROM EXCLUDED."ChargeType"
        OR d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId"
        OR d."DurationTicks" IS DISTINCT FROM EXCLUDED."DurationTicks"
        OR d."EndStateOfCharge" IS DISTINCT FROM EXCLUDED."EndStateOfCharge"
        OR d."EnergyConsumedKwh" IS DISTINCT FROM EXCLUDED."EnergyConsumedKwh"
        OR d."EnergyUsedSinceLastChargeKwh" IS DISTINCT FROM EXCLUDED."EnergyUsedSinceLastChargeKwh"
        OR d."Latitude" IS DISTINCT FROM EXCLUDED."Latitude"
        OR d."Longitude" IS DISTINCT FROM EXCLUDED."Longitude"
        OR d."MaxACVoltage" IS DISTINCT FROM EXCLUDED."MaxACVoltage"
        OR d."MeasuredBatteryEnergyInKwh" IS DISTINCT FROM EXCLUDED."MeasuredBatteryEnergyInKwh"
        OR d."MeasuredBatteryEnergyOutKwh" IS DISTINCT FROM EXCLUDED."MeasuredBatteryEnergyOutKwh"
        OR d."MeasuredOnBoardChargerEnergyInKwh" IS DISTINCT FROM EXCLUDED."MeasuredOnBoardChargerEnergyInKwh"
        OR d."MeasuredOnBoardChargerEnergyOutKwh" IS DISTINCT FROM EXCLUDED."MeasuredOnBoardChargerEnergyOutKwh"
        OR d."PeakPowerKw" IS DISTINCT FROM EXCLUDED."PeakPowerKw"
        OR d."StartStateOfCharge" IS DISTINCT FROM EXCLUDED."StartStateOfCharge"
        OR d."TripStop" IS DISTINCT FROM EXCLUDED."TripStop"
        OR d."Version" IS DISTINCT FROM EXCLUDED."Version";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_ChargeEvents2";

    -- Drop temporary tables.
	DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
	DROP TABLE IF EXISTS "TMP_MovedRecordIds";

EXCEPTION
    WHEN OTHERS THEN
        -- Ensure temporary table cleanup on error.
        DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
        DROP TABLE IF EXISTS "TMP_MovedRecordIds";
        -- Rethrow the error.
        RAISE;
END;
$$;


ALTER FUNCTION public."spMerge_stg_ChargeEvents2"() OWNER TO geotabadapter_client;

--
-- Name: spMerge_stg_Devices2(boolean); Type: FUNCTION; Schema: public; Owner: geotabadapter_client
--

CREATE FUNCTION public."spMerge_stg_Devices2"("SetEntityStatusDeletedForMissingDevices" boolean DEFAULT false) RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description: 
--		Upserts records from the stg_Devices2 staging table to the Devices2 table and then
--		truncates the staging table. If the SetEntityStatusDeletedForMissingDevices 
--		parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for 
--		any records in the Devices2 table for which there are no corresponding records with 
--		the same ids in the stg_Devices2 table.
--
-- Notes:
--		- No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per id.
    -- Uses DISTINCT ON to keep only the latest record per id.
	DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_Devices2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");

    -- Perform upsert.
    INSERT INTO public."Devices2" AS d (
        "id", 
        "GeotabId", 
        "ActiveFrom", 
        "ActiveTo", 
        "Comment", 
        "DeviceType", 
		"Groups", 
        "LicensePlate", 
        "LicenseState", 
        "Name", 
        "ProductId", 
        "SerialNumber", 
        "VIN", 
        "EntityStatus", 
        "RecordLastChangedUtc"
    )
    SELECT 
        s."id", 
        s."GeotabId", 
        s."ActiveFrom", 
        s."ActiveTo", 
        s."Comment", 
        s."DeviceType", 
		s."Groups", 
        s."LicensePlate", 
        s."LicenseState", 
        s."Name", 
        s."ProductId", 
        s."SerialNumber", 
        s."VIN", 
        s."EntityStatus", 
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("id") 
    DO UPDATE SET
		-- "id" excluded since it is subject of ON CONFLICT.
        "GeotabId" = EXCLUDED."GeotabId",
        "ActiveFrom" = EXCLUDED."ActiveFrom",
        "ActiveTo" = EXCLUDED."ActiveTo",
        "Comment" = EXCLUDED."Comment",
        "DeviceType" = EXCLUDED."DeviceType",
		"Groups" = EXCLUDED."Groups",
        "LicensePlate" = EXCLUDED."LicensePlate",
        "LicenseState" = EXCLUDED."LicenseState",
        "Name" = EXCLUDED."Name",
        "ProductId" = EXCLUDED."ProductId",
        "SerialNumber" = EXCLUDED."SerialNumber",
        "VIN" = EXCLUDED."VIN",
        "EntityStatus" = EXCLUDED."EntityStatus",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
	WHERE 
	    d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
	    OR d."ActiveFrom" IS DISTINCT FROM EXCLUDED."ActiveFrom"
	    OR d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo"
	    OR d."Comment" IS DISTINCT FROM EXCLUDED."Comment"
	    OR d."DeviceType" IS DISTINCT FROM EXCLUDED."DeviceType"
		OR d."Groups" IS DISTINCT FROM EXCLUDED."Groups"
	    OR d."LicensePlate" IS DISTINCT FROM EXCLUDED."LicensePlate"
	    OR d."LicenseState" IS DISTINCT FROM EXCLUDED."LicenseState"
	    OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
	    OR d."ProductId" IS DISTINCT FROM EXCLUDED."ProductId"
	    OR d."SerialNumber" IS DISTINCT FROM EXCLUDED."SerialNumber"
	    OR d."VIN" IS DISTINCT FROM EXCLUDED."VIN"
	    OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus";
	    -- RecordLastChangedUtc not evaluated as it should never match.

    -- If SetEntityStatusDeletedForMissingDevices is TRUE, mark missing devices as deleted.
    IF "SetEntityStatusDeletedForMissingDevices" THEN
        UPDATE public."Devices2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Devices2" s
            WHERE s."id" = d."id"
        );
    END IF;

    -- Clear staging table.
    TRUNCATE TABLE public."stg_Devices2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";

END;
$$;


ALTER FUNCTION public."spMerge_stg_Devices2"("SetEntityStatusDeletedForMissingDevices" boolean) OWNER TO geotabadapter_client;

--
-- Name: spMerge_stg_Diagnostics2(boolean); Type: FUNCTION; Schema: public; Owner: geotabadapter_client
--

CREATE FUNCTION public."spMerge_stg_Diagnostics2"("SetEntityStatusDeletedForMissingDiagnostics" boolean DEFAULT false) RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_Diagnostics2 staging table to the Diagnostics2 table and
--   then truncates the staging table. If the SetEntityStatusDeletedForMissingDiagnostics
--   parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for
--   any records in the Diagnostics2 table for which there are no corresponding records
--   with the same GeotabGUIDString in the stg_Diagnostics2 table. Additionally, inserts
--   into DiagnosticIds2 for inserts and updates to Diagnostics2 where there isn't already
--   a record for the subject GeotabGUIDString + GeotabId combination. Also performs
--   self-healing to restore any missing DiagnosticIds2 entries for active Diagnostics2
--   rows.
--
-- Notes:
--   - No transaction used as application should manage the transaction.
--   - Analyzes Diagnostics2 and DiagnosticIds2 when it inserts as many rows into either as
--     the planner's statistics say that table holds (see the comment before the self-heal).
-- ==========================================================================================
DECLARE
    "Diagnostics2RowsInserted" bigint;
    "DiagnosticIds2RowsInserted" bigint;
BEGIN
    -- Create temporary table for storing merge output.
	DROP TABLE IF EXISTS "TMP_MergeOutput";
    CREATE TEMP TABLE "TMP_MergeOutput" (
        "Action" TEXT,
        "GeotabGUIDString" TEXT,
        "GeotabId" TEXT,
        "HasShimId" BOOLEAN,
        "FormerShimGeotabGUIDString" TEXT,
		"RecordLastChangedUtc" timestamp without time zone
    );
    CREATE INDEX ON "TMP_MergeOutput" ("Action");
    CREATE INDEX ON "TMP_MergeOutput" ("GeotabGUIDString", "GeotabId");	

    -- De-duplicate staging table by selecting the latest record per GeotabGUIDString  
    -- (GeotabGUIDString is used to uniquely identify MYG Diagnostics). Note that  
    -- RecordLastChangedUtc is set in the order in which results are retrieved via GetFeed.  
    WITH "DeduplicatedStaging" AS (
        SELECT DISTINCT ON ("GeotabGUIDString") *
        FROM public."stg_Diagnostics2"
        ORDER BY "GeotabGUIDString", "RecordLastChangedUtc" DESC
    ),
    -- Perform upsert and store output in temporary table.
	merge_results AS (
	    INSERT INTO public."Diagnostics2" AS d (
	        "GeotabGUIDString",
	        "GeotabId",		
	        "HasShimId", 
	        "FormerShimGeotabGUIDString", 
	        "ControllerId",
	        "DiagnosticCode", 
	        "DiagnosticName", 
	        "DiagnosticSourceId", 
	        "DiagnosticSourceName",
	        "DiagnosticUnitOfMeasureId", 
	        "DiagnosticUnitOfMeasureName", 
	        "OBD2DTC", 
	        "EntityStatus",
	        "RecordLastChangedUtc"
	    )
	    SELECT
	        s."GeotabGUIDString", 
	        s."GeotabId", 
	        s."HasShimId", 
	        s."FormerShimGeotabGUIDString", 
	        s."ControllerId",
	        s."DiagnosticCode", 
	        s."DiagnosticName", 
	        s."DiagnosticSourceId", 
	        s."DiagnosticSourceName",
	        s."DiagnosticUnitOfMeasureId", 
	        s."DiagnosticUnitOfMeasureName", 
	        s."OBD2DTC", 
	        s."EntityStatus",
	        s."RecordLastChangedUtc"
	    FROM "DeduplicatedStaging" s
	    ON CONFLICT ("GeotabGUIDString") 
	    DO UPDATE SET
	        "GeotabId" = EXCLUDED."GeotabId",
	        "HasShimId" = EXCLUDED."HasShimId",
	        "FormerShimGeotabGUIDString" = EXCLUDED."FormerShimGeotabGUIDString",
	        "ControllerId" = EXCLUDED."ControllerId",
	        "DiagnosticCode" = EXCLUDED."DiagnosticCode",
	        "DiagnosticName" = EXCLUDED."DiagnosticName",
	        "DiagnosticSourceId" = EXCLUDED."DiagnosticSourceId",
	        "DiagnosticSourceName" = EXCLUDED."DiagnosticSourceName",
	        "DiagnosticUnitOfMeasureId" = EXCLUDED."DiagnosticUnitOfMeasureId",
	        "DiagnosticUnitOfMeasureName" = EXCLUDED."DiagnosticUnitOfMeasureName",
	        "OBD2DTC" = EXCLUDED."OBD2DTC",
	        "EntityStatus" = EXCLUDED."EntityStatus",
	        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
	    WHERE
	        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
	        OR d."HasShimId" IS DISTINCT FROM EXCLUDED."HasShimId"
	        OR d."FormerShimGeotabGUIDString" IS DISTINCT FROM EXCLUDED."FormerShimGeotabGUIDString"
	        OR d."ControllerId" IS DISTINCT FROM EXCLUDED."ControllerId"
	        OR d."DiagnosticCode" IS DISTINCT FROM EXCLUDED."DiagnosticCode"
	        OR d."DiagnosticName" IS DISTINCT FROM EXCLUDED."DiagnosticName"
	        OR d."DiagnosticSourceId" IS DISTINCT FROM EXCLUDED."DiagnosticSourceId"
	        OR d."DiagnosticSourceName" IS DISTINCT FROM EXCLUDED."DiagnosticSourceName"
	        OR d."DiagnosticUnitOfMeasureId" IS DISTINCT FROM EXCLUDED."DiagnosticUnitOfMeasureId"
	        OR d."DiagnosticUnitOfMeasureName" IS DISTINCT FROM EXCLUDED."DiagnosticUnitOfMeasureName"
	        OR d."OBD2DTC" IS DISTINCT FROM EXCLUDED."OBD2DTC"
	        OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus"
	    RETURNING 
	        (CASE WHEN xmax = 0 THEN 'INSERT' ELSE 'UPDATE' END) AS "Action", 
	        d."GeotabGUIDString", 
	        d."GeotabId", 
	        d."HasShimId", 
	        d."FormerShimGeotabGUIDString", 
	        d."RecordLastChangedUtc"
	)
	INSERT INTO "TMP_MergeOutput"
	SELECT * FROM merge_results;

    -- Insert into DiagnosticIds2 for inserts and updates to Diagnostics2 where there isn't
	-- already a record for the subject GeotabGUIDString + GeotabId combination. The unique
	-- constraint on that combination skips the existing ones: a NOT EXISTS on DiagnosticIds2 here
	-- read the table this statement fills, and when the table was empty and analyzed (as after a
	-- clear, once autovacuum has run), it was planned as a nested loop that scanned the table again
	-- for every row, reading every page the statement had written so far: 45 seconds for 66,000
	-- diagnostics. A skipped row uses up an id from the sequence.
    INSERT INTO public."DiagnosticIds2" ("GeotabGUIDString", "GeotabId", "HasShimId", "FormerShimGeotabGUIDString", "RecordLastChangedUtc")
    SELECT "GeotabGUIDString", "GeotabId", "HasShimId", "FormerShimGeotabGUIDString", "RecordLastChangedUtc"
    FROM "TMP_MergeOutput"
    WHERE "Action" IN ('INSERT', 'UPDATE')
    ON CONFLICT ("GeotabGUIDString", "GeotabId") DO NOTHING;
    GET DIAGNOSTICS "DiagnosticIds2RowsInserted" = ROW_COUNT;

    -- Bring the planner's statistics on Diagnostics2 and DiagnosticIds2 up to date when this merge
    -- inserted at least as many rows into either table as its statistics say it holds. The self-heal
    -- below reads both tables in full and is planned from those statistics. Once the tables have been
    -- emptied with DELETE (as the clear script empties them) and then analyzed, the statistics say
    -- each table is empty although its pages remain, so the planner expects one row whatever this
    -- merge has just inserted, and chooses a nested loop that compares every row of one table with
    -- every row of the other: 10 to 22 minutes for 66,000 diagnostics, against seconds with current
    -- statistics. ANALYZE counts the rows this transaction inserted. A merge that adds a few rows to
    -- tables already holding many doesn't analyze. The statistics only make the merge faster, so an
    -- ANALYZE that fails (a lock it can't get within lock_timeout, say) is reported as a warning in
    -- the server log and the merge goes on without it; a cancellation still stops the merge. Each
    -- table is analyzed on its own, so that a failure on one leaves the other's statistics current.
    SELECT count(*) INTO "Diagnostics2RowsInserted" FROM "TMP_MergeOutput" WHERE "Action" = 'INSERT';
    IF EXISTS (
        SELECT 1 FROM pg_catalog.pg_class c
        WHERE (c.oid = 'public."Diagnostics2"'::regclass
               AND "Diagnostics2RowsInserted" > 0 AND "Diagnostics2RowsInserted" >= c.reltuples)
           OR (c.oid = 'public."DiagnosticIds2"'::regclass
               AND "DiagnosticIds2RowsInserted" > 0 AND "DiagnosticIds2RowsInserted" >= c.reltuples)
    ) THEN
        BEGIN
            ANALYZE public."Diagnostics2";
        EXCEPTION WHEN OTHERS THEN
            RAISE WARNING 'spMerge_stg_Diagnostics2: ANALYZE of Diagnostics2 failed (SQLSTATE %): %. The merge continues, and may be slow.', SQLSTATE, SQLERRM;
        END;
        BEGIN
            ANALYZE public."DiagnosticIds2";
        EXCEPTION WHEN OTHERS THEN
            RAISE WARNING 'spMerge_stg_Diagnostics2: ANALYZE of DiagnosticIds2 failed (SQLSTATE %): %. The merge continues, and may be slow.', SQLSTATE, SQLERRM;
        END;
    END IF;

    -- Self-heal: Restore missing DiagnosticIds2 entries for any active Diagnostics2
    -- rows. This covers the case where DiagnosticIds2 rows were deleted but the
    -- parent Diagnostics2 rows remain unchanged and thus were not captured by the
    -- upsert output above.
    INSERT INTO public."DiagnosticIds2" ("GeotabGUIDString", "GeotabId", "HasShimId", "FormerShimGeotabGUIDString", "RecordLastChangedUtc")
    SELECT d."GeotabGUIDString", d."GeotabId", d."HasShimId", d."FormerShimGeotabGUIDString", clock_timestamp() AT TIME ZONE 'UTC'
    FROM public."Diagnostics2" d
    WHERE d."EntityStatus" = 1
    AND NOT EXISTS (
        SELECT 1 FROM public."DiagnosticIds2" di
        WHERE di."GeotabGUIDString" = d."GeotabGUIDString"
        AND di."GeotabId" = d."GeotabId"
    );

    -- If "SetEntityStatusDeletedForMissingDiagnostics" is true, set the EntityStatus to 0 (Deleted) for any
    -- records in the Diagnostics2 table for which there is no corresponding record with the same
    -- GeotabGUIDString in the stg_Diagnostics2 table:
    -- - only if stg_Diagnostics2 holds rows: a merge repeated after one that already ran (a commit retried
    --   because its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected.
    IF "SetEntityStatusDeletedForMissingDiagnostics" AND EXISTS (SELECT 1 FROM public."stg_Diagnostics2") THEN
        UPDATE public."Diagnostics2" d
        SET "EntityStatus" = 0,
			"RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Diagnostics2" s
            WHERE s."GeotabGUIDString" = d."GeotabGUIDString"
        )
        AND d."EntityStatus" <> 0;
    END IF;

    -- Truncate staging table
    TRUNCATE TABLE public."stg_Diagnostics2";
	
    -- Drop temporary table
    DROP TABLE IF EXISTS "TMP_MergeOutput";	
END;
$$;


ALTER FUNCTION public."spMerge_stg_Diagnostics2"("SetEntityStatusDeletedForMissingDiagnostics" boolean) OWNER TO geotabadapter_client;

--
-- Name: spMerge_stg_DriverChanges2(); Type: FUNCTION; Schema: public; Owner: geotabadapter_client
--

CREATE FUNCTION public."spMerge_stg_DriverChanges2"() RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DriverChanges2 staging table to the DriverChanges2
--   table and then truncates the staging table. Handles changes to the DateTime
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless keys_DriverChanges2 is being maintained.
    PERFORM public."fnKeys_AssertMaintained"('DriverChanges2');

    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "DateTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "DateTime")
    );	

    -- De-duplicate staging table by selecting the latest record per "id".
    -- Uses DISTINCT ON to keep only the latest record per "id" based.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_DriverChanges2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    ANALYZE "TMP_DeduplicatedStaging";

    -- Identify records where DateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "DateTime")
    SELECT s."id", k."DateTime"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."keys_DriverChanges2" k ON k."id" = s."id"
    WHERE s."DateTime" IS DISTINCT FROM k."DateTime";

    -- Delete the old versions of these records from the target table, only when records moved: a DELETE ... USING
    -- plans, and so locks, every partition of the table and its indexes, even when the list is empty.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";
        DELETE FROM public."DriverChanges2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."DateTime" = m."DateTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- Inserts new records AND records whose DateTime changed (deleted above).
    INSERT INTO public."DriverChanges2" AS d (
        "id",
        "GeotabId",
        "DateTime",
        "DeviceId",
        "DriverId",
        "Type",
        "Version",
        "RecordLastChangedUtc"
    )
    SELECT
        s."id",
        s."GeotabId",
        s."DateTime",
        s."DeviceId",
        s."DriverId",
        s."Type",
        s."Version",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("id", "DateTime")
    DO UPDATE SET
		-- "id" and "DateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.	
        "GeotabId" = EXCLUDED."GeotabId",
        "DeviceId" = EXCLUDED."DeviceId",
        "DriverId" = EXCLUDED."DriverId",
        "Type" = EXCLUDED."Type",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc" -- Always update the timestamp
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
        d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId" OR
        d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId" OR
        d."Type" IS DISTINCT FROM EXCLUDED."Type" OR
        d."Version" IS DISTINCT FROM EXCLUDED."Version";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_DriverChanges2";

    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

EXCEPTION 
	WHEN OTHERS THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
		DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
		
		-- Re-raise the original error to be caught by the calling application, if necessary.
		RAISE; 
END;
$$;


ALTER FUNCTION public."spMerge_stg_DriverChanges2"() OWNER TO geotabadapter_client;

--
-- Name: spMerge_stg_ExceptionEvents2(); Type: FUNCTION; Schema: public; Owner: geotabadapter_client
--

CREATE FUNCTION public."spMerge_stg_ExceptionEvents2"() RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description:
--  Upserts records from the stg_ExceptionEvents2 staging table to the ExceptionEvents2
--  table and then truncates the staging table. Handles changes to ActiveFrom
--  (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--  - Uses a multi-step process (DELETE movers + MERGE) within a transaction.
--  - Finds movers through keys_ExceptionEvents2, which holds the current ActiveFrom
--    of every record, so that a batch reads only the partitions it writes to.
--  - Keeps each event's rule GeotabId in "RuleGeotabId". The rule of an event that is
--    not in Rules2 yet is recorded, with the day of the event's "ActiveFrom", in
--    ExceptionEvents2PendingRules; spResolveExceptionEvents2RuleIds fills in those
--    events' "RuleId" once the rule reaches Rules2.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless keys_ExceptionEvents2 is being maintained.
    PERFORM public."fnKeys_AssertMaintained"('ExceptionEvents2');

	-- Create temporary table to store the IDs and old ActiveFrom values of any records
	-- where ActiveFrom has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "ActiveFrom" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "ActiveFrom")
    );

    -- De-duplicate staging table by selecting the latest record per "id".
    -- Uses DISTINCT ON to keep only the latest record per "id", ordering by "RecordLastChangedUtc" descending. 
	-- Also retrieve "RuleId" by using the "RuleGeotabId" to find the corresponding "id" in the Rules2 table.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON (s."id") *
    FROM (
        SELECT
            stg.*,
            r.id AS "LookedUpRuleId"
        FROM public."stg_ExceptionEvents2" stg
        LEFT JOIN public."Rules2" r 
			ON stg."RuleGeotabId" = r."GeotabId"
    ) s
    ORDER BY s.id, s."RecordLastChangedUtc" DESC;

    -- Add necessary indexes to the temporary table
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id"); -- For identifying movers
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("ActiveFrom", "id"); -- For INSERT ON CONFLICT
    ANALYZE "TMP_DeduplicatedStaging";

	-- Identify records where ActiveFrom has changed, with their old ActiveFrom.
    INSERT INTO "TMP_MovedRecordIds" ("id", "ActiveFrom")
    SELECT s."id", k."ActiveFrom"
    FROM "TMP_DeduplicatedStaging" s
    JOIN public."keys_ExceptionEvents2" k ON k."id" = s."id"
    WHERE s."ActiveFrom" <> k."ActiveFrom";

    -- Delete the old versions of these "mover" records from the target table, by
    -- their full primary key, so that only their old partitions are read.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";
        DELETE FROM public."ExceptionEvents2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."ActiveFrom" = m."ActiveFrom" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- "Movers" will be inserted because their old versions were deleted.
    -- Existing records (non-movers) with matching ("ActiveFrom", "id") will be updated if data changed.
    -- Entirely new records will be inserted.	
    INSERT INTO public."ExceptionEvents2" AS d (
        "id", 
		"GeotabId", 
		"ActiveFrom", 
		"ActiveTo", 
		"DeviceId", 
		"Distance",
        "DriverId", 
		"DurationTicks", 
		"LastModifiedDateTime", 
		"RuleId", 
		"RuleGeotabId",
		"State",
        "Version", 
		"RecordLastChangedUtc"
    )
    SELECT
        s."id", 
		s."GeotabId", 
		s."ActiveFrom", 
		s."ActiveTo", 
		s."DeviceId", 
		s."Distance",
        s."DriverId", 
		s."DurationTicks", 
		s."LastModifiedDateTime", 
		s."LookedUpRuleId", -- s."LookedUpRuleId" from the temp table is used for the target "RuleId".
		s."RuleGeotabId",
        s."State", 
		s."Version", 
		s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("ActiveFrom", "id") -- Conflict on the full Primary Key of ExceptionEvents2
    DO UPDATE SET
		-- "ActiveFrom" and "id" excluded since they are subject of ON CONFLICT.	
        "GeotabId" = EXCLUDED."GeotabId",
        "ActiveTo" = EXCLUDED."ActiveTo",
        "DeviceId" = EXCLUDED."DeviceId",
        "Distance" = EXCLUDED."Distance",
        "DriverId" = EXCLUDED."DriverId",
        "DurationTicks" = EXCLUDED."DurationTicks",
        "LastModifiedDateTime" = EXCLUDED."LastModifiedDateTime",
        "RuleId" = EXCLUDED."RuleId", -- EXCLUDED.RuleId refers to the value attempted to be inserted, which is LookedUpRuleId.
        "RuleGeotabId" = EXCLUDED."RuleGeotabId",
        "State" = EXCLUDED."State",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
        OR d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo"
        OR d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId"
        OR d."Distance" IS DISTINCT FROM EXCLUDED."Distance"
        OR d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId"
        OR d."DurationTicks" IS DISTINCT FROM EXCLUDED."DurationTicks"
        OR d."LastModifiedDateTime" IS DISTINCT FROM EXCLUDED."LastModifiedDateTime"
        OR d."RuleId" IS DISTINCT FROM EXCLUDED."RuleId" -- Compares target's RuleId with the new LookedUpRuleId.
        OR d."RuleGeotabId" IS DISTINCT FROM EXCLUDED."RuleGeotabId"
        OR d."State" IS DISTINCT FROM EXCLUDED."State"
        OR d."Version" IS DISTINCT FROM EXCLUDED."Version";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Record each rule and day of "ActiveFrom" of the staged events whose rule is not in
    -- Rules2 yet, so that spResolveExceptionEvents2RuleIds can fill in those events'
    -- "RuleId" once RuleProcessor2 writes the rule.
    INSERT INTO public."ExceptionEvents2PendingRules" AS p (
        "RuleGeotabId",
        "ActiveFromDay",
        "RecordLastChangedUtc"
    )
    SELECT
        s."RuleGeotabId",
        s."ActiveFrom"::date,
        MAX(s."RecordLastChangedUtc")
    FROM "TMP_DeduplicatedStaging" s
    WHERE s."LookedUpRuleId" IS NULL
    GROUP BY s."RuleGeotabId", s."ActiveFrom"::date
    ON CONFLICT ("RuleGeotabId", "ActiveFromDay") DO UPDATE SET
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc";

    -- Clear staging table.
    TRUNCATE TABLE public."stg_ExceptionEvents2";

    -- Drop temporary tables.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";

EXCEPTION
    WHEN OTHERS THEN
        -- Ensure temporary table cleanup on error.
        DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
        DROP TABLE IF EXISTS "TMP_MovedRecordIds";
        -- Rethrow the error.
        RAISE;
END;
$$;


ALTER FUNCTION public."spMerge_stg_ExceptionEvents2"() OWNER TO geotabadapter_client;

--
-- Name: spMerge_stg_Groups2(boolean); Type: FUNCTION; Schema: public; Owner: geotabadapter_client
--

CREATE FUNCTION public."spMerge_stg_Groups2"("SetEntityStatusDeletedForMissingGroups" boolean DEFAULT false) RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description: 
--   Upserts records from the stg_Groups2 staging table to the Groups2 table and then
--   truncates the staging table. If the SetEntityStatusDeletedForMissingGroups 
--   parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for 
--   any records in the Groups2 table for which there are no corresponding records 
--   with the same GeotabId in the stg_Groups2 table.
--
-- Notes:
--   - No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per GeotabId.
    -- Uses DISTINCT ON to keep only the latest record per GeotabId.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("GeotabId") *
    FROM public."stg_Groups2"
    ORDER BY "GeotabId", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("GeotabId");

    -- Perform upsert.
    INSERT INTO public."Groups2" AS d (
        "GeotabId", 
		"Children", 
		"Color", 
        "Comments", 
        "Name", 
		"Reference", 
        "EntityStatus", 
        "RecordLastChangedUtc"
    )
    SELECT 
        s."GeotabId", 
		s."Children",
		s."Color",
        s."Comments", 
        s."Name", 
		s."Reference", 
        s."EntityStatus", 
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("GeotabId") 
    DO UPDATE SET
		-- "id" is unique key, but "GeotabId" is the logical key for matching.
		-- "id" excluded because it is database-generated on insert.
		-- "GeotabId" excluded since it is subject of ON CONFLICT.
		"Children" = EXCLUDED."Children",
        "Color" = EXCLUDED."Color",
		"Comments" = EXCLUDED."Comments",
        "Name" = EXCLUDED."Name",
		"Reference" = EXCLUDED."Reference",
        "EntityStatus" = EXCLUDED."EntityStatus",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE 
		d."Children" IS DISTINCT FROM EXCLUDED."Children"
		OR d."Color" IS DISTINCT FROM EXCLUDED."Color"
        OR d."Comments" IS DISTINCT FROM EXCLUDED."Comments"
        OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
		OR d."Reference" IS DISTINCT FROM EXCLUDED."Reference"
        OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- If "SetEntityStatusDeletedForMissingGroups" is true, set the EntityStatus to 0 (Deleted) for any records
    -- in the Groups2 table for which there is no corresponding record with the same GeotabId in the stg_Groups2
    -- table:
    -- - only if stg_Groups2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected.
    IF "SetEntityStatusDeletedForMissingGroups" AND EXISTS (SELECT 1 FROM public."stg_Groups2") THEN
        UPDATE public."Groups2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Groups2" s
            WHERE s."GeotabId" = d."GeotabId"
        )
        AND d."EntityStatus" <> 0;
    END IF;

    -- Clear staging table.
    TRUNCATE TABLE public."stg_Groups2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";

END;
$$;


ALTER FUNCTION public."spMerge_stg_Groups2"("SetEntityStatusDeletedForMissingGroups" boolean) OWNER TO geotabadapter_client;

--
-- Name: spMerge_stg_Rules2(boolean); Type: FUNCTION; Schema: public; Owner: geotabadapter_client
--

CREATE FUNCTION public."spMerge_stg_Rules2"("SetEntityStatusDeletedForMissingRules" boolean DEFAULT false) RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description: 
--   Upserts records from the stg_Rules2 staging table to the Rules2 table and then
--   truncates the staging table. If the SetEntityStatusDeletedForMissingRules 
--   parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for 
--   any records in the Rules2 table for which there are no corresponding records 
--   with the same GeotabId in the stg_Rules2 table.
--
-- Notes:
--   - No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per GeotabId (id is 
	-- auto-generated on insert). Note that RecordLastChangedUtc is set in the order in which 
	-- results are retrieved via GetFeed.
	-- Uses DISTINCT ON to keep only the latest record per GeotabId.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
	SELECT DISTINCT ON ("GeotabId") *
	FROM public."stg_Rules2"
	ORDER BY "GeotabId", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("GeotabId");

    -- Perform upsert.
    INSERT INTO public."Rules2" AS d (
        "GeotabId",
        "ActiveFrom",
        "ActiveTo",
        "BaseType",
        "Comment",
		"Condition",
        "Groups",
        "Name",
        "Version",        
        "EntityStatus",
        "RecordLastChangedUtc"
    )
    SELECT 
        s."GeotabId",
        s."ActiveFrom",
        s."ActiveTo",
        s."BaseType",
        s."Comment",
		s."Condition",
        s."Groups",
        s."Name",
        s."Version",   
        s."EntityStatus",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("GeotabId") 
    DO UPDATE SET
		-- "id" is unique key, but "GeotabId" is the logical key for matching.
		-- "id" excluded because it is database-generated on insert.
		-- "GeotabId" excluded since it is subject of ON CONFLICT.		
        "ActiveFrom" = EXCLUDED."ActiveFrom",
        "ActiveTo" = EXCLUDED."ActiveTo",
        "BaseType" = EXCLUDED."BaseType",
        "Comment" = EXCLUDED."Comment",
		"Condition" = EXCLUDED."Condition",
        "Groups" = EXCLUDED."Groups",
        "Name" = EXCLUDED."Name",
        "Version" = EXCLUDED."Version",
        "EntityStatus" = EXCLUDED."EntityStatus",        
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."ActiveFrom" IS DISTINCT FROM EXCLUDED."ActiveFrom"
        OR d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo"
        OR d."BaseType" IS DISTINCT FROM EXCLUDED."BaseType"
        OR d."Comment" IS DISTINCT FROM EXCLUDED."Comment"
		OR d."Condition" IS DISTINCT FROM EXCLUDED."Condition"
        OR d."Groups" IS DISTINCT FROM EXCLUDED."Groups"
        OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
        OR d."Version" IS DISTINCT FROM EXCLUDED."Version"
        OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus";        
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- If "SetEntityStatusDeletedForMissingRules" is true, set the EntityStatus to 0 (Deleted) for any records
    -- in the Rules2 table for which there is no corresponding record with the same GeotabId in the stg_Rules2
    -- table:
    -- - only if stg_Rules2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected;
    -- - never the sentinel record (id -1), which no feed returns.
    IF "SetEntityStatusDeletedForMissingRules" AND EXISTS (SELECT 1 FROM public."stg_Rules2") THEN
        UPDATE public."Rules2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Rules2" s
            WHERE s."GeotabId" = d."GeotabId"
        )
        AND d."EntityStatus" <> 0
        AND d."id" <> -1;
    END IF;
	
    -- Clear staging table.
    TRUNCATE TABLE public."stg_Rules2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";
END;
$$;


ALTER FUNCTION public."spMerge_stg_Rules2"("SetEntityStatusDeletedForMissingRules" boolean) OWNER TO geotabadapter_client;

--
-- Name: spMerge_stg_Trips2(); Type: FUNCTION; Schema: public; Owner: geotabadapter_client
--

CREATE FUNCTION public."spMerge_stg_Trips2"() RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description: 
--	 Upserts records from the stg_Trips2 staging table to the Trips2 table and then
--	 truncates the staging table. 
--
-- Notes:
--   - No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per natural key (DeviceId, Start).
	-- Uses DISTINCT ON to keep only the latest record per DeviceId + Start.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
	SELECT DISTINCT ON ("DeviceId", "Start") *
	FROM public."stg_Trips2"
	ORDER BY "DeviceId", "Start", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("DeviceId", "Start");

    -- Perform upsert.
    INSERT INTO public."Trips2" AS d (
        "GeotabId",
        "AfterHoursDistance",
        "AfterHoursDrivingDurationTicks",
        "AfterHoursEnd",
        "AfterHoursStart",
        "AfterHoursStopDurationTicks",
        "AverageSpeed",
        "DeletedDateTime",
        "DeviceId",
        "Distance",
        "DriverId",
        "DrivingDurationTicks",
        "IdlingDurationTicks",
        "MaximumSpeed",
        "NextTripStart",
        "SpeedRange1",
        "SpeedRange1DurationTicks",
        "SpeedRange2",
        "SpeedRange2DurationTicks",
        "SpeedRange3",
        "SpeedRange3DurationTicks",
        "Start",
        "Stop",
        "StopDurationTicks",
        "StopPointX",
        "StopPointY",
        "WorkDistance",
        "WorkDrivingDurationTicks",
        "WorkStopDurationTicks",
        "EntityStatus",
        "RecordLastChangedUtc"
    )
    SELECT 
        s."GeotabId",
        s."AfterHoursDistance",
        s."AfterHoursDrivingDurationTicks",
        s."AfterHoursEnd",
        s."AfterHoursStart",
        s."AfterHoursStopDurationTicks",
        s."AverageSpeed",
        s."DeletedDateTime",
        s."DeviceId",
        s."Distance",
        s."DriverId",
        s."DrivingDurationTicks",
        s."IdlingDurationTicks",
        s."MaximumSpeed",
        s."NextTripStart",
        s."SpeedRange1",
        s."SpeedRange1DurationTicks",
        s."SpeedRange2",
        s."SpeedRange2DurationTicks",
        s."SpeedRange3",
        s."SpeedRange3DurationTicks",
        s."Start",
        s."Stop",
        s."StopDurationTicks",
        s."StopPointX",
        s."StopPointY",
        s."WorkDistance",
        s."WorkDrivingDurationTicks",
        s."WorkStopDurationTicks",
        s."EntityStatus",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DeviceId", "Start", "EntityStatus")
    DO UPDATE SET
		-- "id" is database-generated on insert.
		-- "GeotabId" is NOT a unique identifier for a Trip and each update
		-- for a Trip will have a different "GeotabId".
		-- "DeviceId", "Start" and "EntityStatus" excluded since they are subject of ON CONFLICT.
        "GeotabId" = EXCLUDED."GeotabId",
        "AfterHoursDistance" = EXCLUDED."AfterHoursDistance",
        "AfterHoursDrivingDurationTicks" = EXCLUDED."AfterHoursDrivingDurationTicks",
        "AfterHoursEnd" = EXCLUDED."AfterHoursEnd",
        "AfterHoursStart" = EXCLUDED."AfterHoursStart",
        "AfterHoursStopDurationTicks" = EXCLUDED."AfterHoursStopDurationTicks",
        "AverageSpeed" = EXCLUDED."AverageSpeed",
        "DeletedDateTime" = EXCLUDED."DeletedDateTime",
        "DriverId" = EXCLUDED."DriverId",
        "DrivingDurationTicks" = EXCLUDED."DrivingDurationTicks",
        "IdlingDurationTicks" = EXCLUDED."IdlingDurationTicks",
        "MaximumSpeed" = EXCLUDED."MaximumSpeed",
        "NextTripStart" = EXCLUDED."NextTripStart",
        "SpeedRange1" = EXCLUDED."SpeedRange1",
        "SpeedRange1DurationTicks" = EXCLUDED."SpeedRange1DurationTicks",
        "SpeedRange2" = EXCLUDED."SpeedRange2",
        "SpeedRange2DurationTicks" = EXCLUDED."SpeedRange2DurationTicks",
        "SpeedRange3" = EXCLUDED."SpeedRange3",
        "SpeedRange3DurationTicks" = EXCLUDED."SpeedRange3DurationTicks",
        "Stop" = EXCLUDED."Stop",
        "StopDurationTicks" = EXCLUDED."StopDurationTicks",
        "StopPointX" = EXCLUDED."StopPointX",
        "StopPointY" = EXCLUDED."StopPointY",
        "WorkDistance" = EXCLUDED."WorkDistance",
        "WorkDrivingDurationTicks" = EXCLUDED."WorkDrivingDurationTicks",
        "WorkStopDurationTicks" = EXCLUDED."WorkStopDurationTicks",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
        OR d."AfterHoursDistance" IS DISTINCT FROM EXCLUDED."AfterHoursDistance"
        OR d."AfterHoursDrivingDurationTicks" IS DISTINCT FROM EXCLUDED."AfterHoursDrivingDurationTicks"
        OR d."AfterHoursEnd" IS DISTINCT FROM EXCLUDED."AfterHoursEnd"
        OR d."AfterHoursStart" IS DISTINCT FROM EXCLUDED."AfterHoursStart"
        OR d."AfterHoursStopDurationTicks" IS DISTINCT FROM EXCLUDED."AfterHoursStopDurationTicks"
        OR d."AverageSpeed" IS DISTINCT FROM EXCLUDED."AverageSpeed"
        OR d."DeletedDateTime" IS DISTINCT FROM EXCLUDED."DeletedDateTime"
        OR d."Distance" IS DISTINCT FROM EXCLUDED."Distance"
        OR d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId"
        OR d."DrivingDurationTicks" IS DISTINCT FROM EXCLUDED."DrivingDurationTicks"
        OR d."IdlingDurationTicks" IS DISTINCT FROM EXCLUDED."IdlingDurationTicks"
        OR d."MaximumSpeed" IS DISTINCT FROM EXCLUDED."MaximumSpeed"
        OR d."NextTripStart" IS DISTINCT FROM EXCLUDED."NextTripStart"
        OR d."SpeedRange1" IS DISTINCT FROM EXCLUDED."SpeedRange1"
        OR d."SpeedRange1DurationTicks" IS DISTINCT FROM EXCLUDED."SpeedRange1DurationTicks"
        OR d."SpeedRange2" IS DISTINCT FROM EXCLUDED."SpeedRange2"
        OR d."SpeedRange2DurationTicks" IS DISTINCT FROM EXCLUDED."SpeedRange2DurationTicks"
        OR d."SpeedRange3" IS DISTINCT FROM EXCLUDED."SpeedRange3"
        OR d."SpeedRange3DurationTicks" IS DISTINCT FROM EXCLUDED."SpeedRange3DurationTicks"
        OR d."Stop" IS DISTINCT FROM EXCLUDED."Stop"
        OR d."StopDurationTicks" IS DISTINCT FROM EXCLUDED."StopDurationTicks"
        OR d."StopPointX" IS DISTINCT FROM EXCLUDED."StopPointX"
        OR d."StopPointY" IS DISTINCT FROM EXCLUDED."StopPointY"
        OR d."WorkDistance" IS DISTINCT FROM EXCLUDED."WorkDistance"
        OR d."WorkDrivingDurationTicks" IS DISTINCT FROM EXCLUDED."WorkDrivingDurationTicks"
        OR d."WorkStopDurationTicks" IS DISTINCT FROM EXCLUDED."WorkStopDurationTicks";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_Trips2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";
END;
$$;


ALTER FUNCTION public."spMerge_stg_Trips2"() OWNER TO geotabadapter_client;

--
-- Name: spMerge_stg_Users2(boolean); Type: FUNCTION; Schema: public; Owner: geotabadapter_client
--

CREATE FUNCTION public."spMerge_stg_Users2"("SetEntityStatusDeletedForMissingUsers" boolean DEFAULT false) RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description: 
--		Upserts records from the stg_Users2 staging table to the Users2 table and then
--		truncates the staging table. If the SetEntityStatusDeletedForMissingUsers 
--		parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for 
--		any records in the Users2 table for which there are no corresponding records with 
--		the same ids in the stg_Users2 table.
--
-- Notes:
--		- No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per id.
    -- Uses DISTINCT ON to keep only the latest record per id.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_Users2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");

    -- Perform upsert.
    INSERT INTO public."Users2" AS d (
        "id", 
        "GeotabId", 
        "ActiveFrom", 
        "ActiveTo", 
		"CompanyGroups", 
        "EmployeeNo", 
        "FirstName", 
        "HosRuleSet", 
        "IsDriver", 
        "LastAccessDate", 
        "LastName", 
        "Name", 
        "EntityStatus", 
        "RecordLastChangedUtc"
    )
    SELECT 
        s."id", 
        s."GeotabId", 
        s."ActiveFrom", 
        s."ActiveTo", 
		s."CompanyGroups", 
        s."EmployeeNo", 
        s."FirstName", 
        s."HosRuleSet", 
        s."IsDriver", 
        s."LastAccessDate", 
        s."LastName", 
        s."Name", 
        s."EntityStatus", 
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("id") 
    DO UPDATE SET
		-- "id" is unique key and logical key for matching.
		-- "id" excluded since it is subject of ON CONFLICT.
        "GeotabId" = EXCLUDED."GeotabId",
        "ActiveFrom" = EXCLUDED."ActiveFrom",
        "ActiveTo" = EXCLUDED."ActiveTo",
		"CompanyGroups" = EXCLUDED."CompanyGroups",
        "EmployeeNo" = EXCLUDED."EmployeeNo",
        "FirstName" = EXCLUDED."FirstName",
        "HosRuleSet" = EXCLUDED."HosRuleSet",
        "IsDriver" = EXCLUDED."IsDriver",
        "LastAccessDate" = EXCLUDED."LastAccessDate",
        "LastName" = EXCLUDED."LastName",
        "Name" = EXCLUDED."Name",
        "EntityStatus" = EXCLUDED."EntityStatus",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE 
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
        OR d."ActiveFrom" IS DISTINCT FROM EXCLUDED."ActiveFrom"
        OR d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo"
		OR d."CompanyGroups" IS DISTINCT FROM EXCLUDED."CompanyGroups"
        OR d."EmployeeNo" IS DISTINCT FROM EXCLUDED."EmployeeNo"
        OR d."FirstName" IS DISTINCT FROM EXCLUDED."FirstName"
        OR d."HosRuleSet" IS DISTINCT FROM EXCLUDED."HosRuleSet"
        OR d."IsDriver" IS DISTINCT FROM EXCLUDED."IsDriver"
        OR d."LastAccessDate" IS DISTINCT FROM EXCLUDED."LastAccessDate"
        OR d."LastName" IS DISTINCT FROM EXCLUDED."LastName"
        OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
        OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus";
		-- RecordLastChangedUtc not evaluated as it should never match.

    -- If SetEntityStatusDeletedForMissingUsers is TRUE, mark missing users as deleted.
    IF "SetEntityStatusDeletedForMissingUsers" THEN
        UPDATE public."Users2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Users2" s
            WHERE s."id" = d."id"
        );
    END IF;

    -- Clear staging table.
    TRUNCATE TABLE public."stg_Users2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";

END;
$$;


ALTER FUNCTION public."spMerge_stg_Users2"("SetEntityStatusDeletedForMissingUsers" boolean) OWNER TO geotabadapter_client;

--
-- Name: spMerge_stg_ZoneTypes2(boolean); Type: FUNCTION; Schema: public; Owner: geotabadapter_client
--

CREATE FUNCTION public."spMerge_stg_ZoneTypes2"("SetEntityStatusDeletedForMissingZoneTypes" boolean DEFAULT false) RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description: 
--   Upserts records from the stg_ZoneTypes2 staging table to the ZoneTypes2 table and then
--   truncates the staging table. If the SetEntityStatusDeletedForMissingZoneTypes 
--   parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for 
--   any records in the ZoneTypes2 table for which there are no corresponding records 
--   with the same GeotabId in the stg_ZoneTypes2 table.
--
-- Notes:
--   - No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per GeotabId.
    -- Uses DISTINCT ON to keep only the latest record per GeotabId.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("GeotabId") *
    FROM public."stg_ZoneTypes2"
    ORDER BY "GeotabId", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("GeotabId");

    -- Perform upsert.
    INSERT INTO public."ZoneTypes2" AS d (
        "GeotabId", 
        "Comment", 
        "Name", 
        "EntityStatus", 
        "RecordLastChangedUtc"
    )
    SELECT 
        s."GeotabId", 
        s."Comment", 
        s."Name", 
        s."EntityStatus", 
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("GeotabId") 
    DO UPDATE SET
		-- "id" is unique key, but "GeotabId" is the logical key for matching.
		-- "id" excluded because it is database-generated on insert.
		-- "GeotabId" excluded since it is subject of ON CONFLICT.			
        "Comment" = EXCLUDED."Comment",
        "Name" = EXCLUDED."Name",
        "EntityStatus" = EXCLUDED."EntityStatus",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE 
        d."Comment" IS DISTINCT FROM EXCLUDED."Comment"
        OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
        OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- If "SetEntityStatusDeletedForMissingZoneTypes" is true, set the EntityStatus to 0 (Deleted) for any
    -- records in the ZoneTypes2 table for which there is no corresponding record with the same GeotabId in the
    -- stg_ZoneTypes2 table:
    -- - only if stg_ZoneTypes2 holds rows: a merge repeated after one that already ran (a commit retried
    --   because its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected.
    IF "SetEntityStatusDeletedForMissingZoneTypes" AND EXISTS (SELECT 1 FROM public."stg_ZoneTypes2") THEN
        UPDATE public."ZoneTypes2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_ZoneTypes2" s
            WHERE s."GeotabId" = d."GeotabId"
        )
        AND d."EntityStatus" <> 0;
    END IF;

    -- Clear staging table.
    TRUNCATE TABLE public."stg_ZoneTypes2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";

END;
$$;


ALTER FUNCTION public."spMerge_stg_ZoneTypes2"("SetEntityStatusDeletedForMissingZoneTypes" boolean) OWNER TO geotabadapter_client;

--
-- Name: spMerge_stg_Zones2(boolean); Type: FUNCTION; Schema: public; Owner: geotabadapter_client
--

CREATE FUNCTION public."spMerge_stg_Zones2"("SetEntityStatusDeletedForMissingZones" boolean DEFAULT false) RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description: 
--		Upserts records from the stg_Zones2 staging table to the Zones2 table and then
--		truncates the staging table. If the SetEntityStatusDeletedForMissingZones 
--		parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for 
--		any records in the Zones2 table for which there are no corresponding records with 
--		the same ids in the stg_Zones2 table.
--
-- Notes:
--		- No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per id.
    -- Uses DISTINCT ON to keep only the latest record per id.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_Zones2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");

    -- Perform upsert.
    INSERT INTO public."Zones2" AS d (
        "id", 
        "GeotabId", 
        "ActiveFrom", 
        "ActiveTo", 
        "CentroidLatitude",
        "CentroidLongitude",		
        "Comment",
        "Displayed",
        "ExternalReference",
		"Groups",
        "MustIdentifyStops",
        "Name", 
        "Points",
        "ZoneTypeIds",
        "Version",
        "EntityStatus", 
        "RecordLastChangedUtc"
    )
    SELECT 
        s."id", 
        s."GeotabId", 
        s."ActiveFrom", 
        s."ActiveTo", 
        s."CentroidLatitude", 
        s."CentroidLongitude", 
        s."Comment", 
        s."Displayed", 
        s."ExternalReference", 
		s."Groups", 
        s."MustIdentifyStops", 
        s."Name", 
        s."Points", 
        s."ZoneTypeIds", 
        s."Version", 
        s."EntityStatus", 
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("id") 
    DO UPDATE SET
		-- "id" is unique key and logical key for matching.
		-- "id" excluded since it is subject of ON CONFLICT.	
        "GeotabId" = EXCLUDED."GeotabId",
        "ActiveFrom" = EXCLUDED."ActiveFrom",
        "ActiveTo" = EXCLUDED."ActiveTo",
        "CentroidLatitude" = EXCLUDED."CentroidLatitude",
        "CentroidLongitude" = EXCLUDED."CentroidLongitude",
        "Comment" = EXCLUDED."Comment",
        "Displayed" = EXCLUDED."Displayed",
        "ExternalReference" = EXCLUDED."ExternalReference",
		"Groups" = EXCLUDED."Groups",
        "MustIdentifyStops" = EXCLUDED."MustIdentifyStops",
        "Name" = EXCLUDED."Name",
        "Points" = EXCLUDED."Points",
        "ZoneTypeIds" = EXCLUDED."ZoneTypeIds",
        "Version" = EXCLUDED."Version",
        "EntityStatus" = EXCLUDED."EntityStatus",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
	WHERE 
	    d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
	    OR d."ActiveFrom" IS DISTINCT FROM EXCLUDED."ActiveFrom"
	    OR d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo"
	    OR d."CentroidLatitude" IS DISTINCT FROM EXCLUDED."CentroidLatitude"
	    OR d."CentroidLongitude" IS DISTINCT FROM EXCLUDED."CentroidLongitude"
	    OR d."Comment" IS DISTINCT FROM EXCLUDED."Comment"
	    OR d."Displayed" IS DISTINCT FROM EXCLUDED."Displayed"
	    OR d."ExternalReference" IS DISTINCT FROM EXCLUDED."ExternalReference"
		OR d."Groups" IS DISTINCT FROM EXCLUDED."Groups"
	    OR d."MustIdentifyStops" IS DISTINCT FROM EXCLUDED."MustIdentifyStops"
	    OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
	    OR d."Points" IS DISTINCT FROM EXCLUDED."Points"
	    OR d."ZoneTypeIds" IS DISTINCT FROM EXCLUDED."ZoneTypeIds"
	    OR d."Version" IS DISTINCT FROM EXCLUDED."Version"
	    OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus";
	    -- RecordLastChangedUtc not evaluated as it should never match.

    -- If "SetEntityStatusDeletedForMissingZones" is true, set the EntityStatus to 0 (Deleted) for any records
    -- in the Zones2 table for which there is no corresponding record with the same id in the stg_Zones2 table:
    -- - only if stg_Zones2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected;
    -- - never the sentinel record (id -1), which no feed returns.
    IF "SetEntityStatusDeletedForMissingZones" AND EXISTS (SELECT 1 FROM public."stg_Zones2") THEN
        UPDATE public."Zones2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Zones2" s
            WHERE s."id" = d."id"
        )
        AND d."EntityStatus" <> 0
        AND d."id" <> -1;
    END IF;

    -- Clear staging table.
    TRUNCATE TABLE public."stg_Zones2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";

END;
$$;


ALTER FUNCTION public."spMerge_stg_Zones2"("SetEntityStatusDeletedForMissingZones" boolean) OWNER TO geotabadapter_client;

--
-- Name: spResolveExceptionEvents2RuleIds(timestamp without time zone); Type: FUNCTION; Schema: public; Owner: geotabadapter_client
--

CREATE FUNCTION public."spResolveExceptionEvents2RuleIds"("RecordLastChangedUtc" timestamp without time zone) RETURNS TABLE("ResolvedCount" bigint, "ActiveFromMin" timestamp without time zone, "ActiveFromMax" timestamp without time zone)
    LANGUAGE plpgsql
    AS $_$
-- ==========================================================================================
-- Description:
--  Fills in the "RuleId" of ExceptionEvents2 rows that were merged before their rule
--  reached Rules2. spMerge_stg_ExceptionEvents2 keeps each row's rule GeotabId in
--  "RuleGeotabId" and records, in ExceptionEvents2PendingRules, each rule and day of
--  "ActiveFrom" that has such rows. For each pending day whose rule is now in Rules2,
--  newest day first, this function sets "RuleId", and "RecordLastChangedUtc" to the value
--  given, on the rule's rows of that day that have no "RuleId" yet, and removes the
--  pending day once it is done.
--
-- Notes:
--  - Bounded per call: at most max_rows rows and max_days pending days, so that a call
--    never works on, or locks, more than a few days of ExceptionEvents2. The next calls
--    carry on with what is left.
--  - A pending day is recorded only for a day that had such rows, so a call never walks
--    through empty days. Newest day first: recent exceptions are filled in first, and a
--    rule with a long history waits behind no older day.
--  - The days are found once per call: the pending days of rules that never reach Rules2
--    stay in the table, one per day.
--  - The adapter calls it right after spMerge_stg_ExceptionEvents2, in the same
--    transaction, with the latest "RecordLastChangedUtc" of the batch it merged.
--  - Returns one row: the number of rows updated, and the lowest and highest
--    "ActiveFrom" among them (NULL when none).
-- ==========================================================================================
DECLARE
    max_rows CONSTANT integer := 10000;
    max_days CONSTANT integer := 7;
    stamp timestamp without time zone := "RecordLastChangedUtc";
    rows_left integer := max_rows;
    pending record;
    day_start timestamp without time zone;
    day_last timestamp without time zone;
    updated_count integer;
    updated_min timestamp without time zone;
    updated_max timestamp without time zone;
    resolved_count bigint := 0;
    resolved_min timestamp without time zone;
    resolved_max timestamp without time zone;
BEGIN
    -- The newest pending days whose rule is now in Rules2.
    FOR pending IN
        SELECT p."RuleGeotabId" AS rule_geotab_id, r.id AS rule_id, p."ActiveFromDay" AS active_from_day
        FROM public."ExceptionEvents2PendingRules" p
        JOIN public."Rules2" r ON r."GeotabId" = p."RuleGeotabId"
        ORDER BY p."ActiveFromDay" DESC, p."RuleGeotabId"
        LIMIT max_days
    LOOP
        EXIT WHEN rows_left <= 0;

        -- The day's first and last timestamp values. The last is 1 microsecond before the
        -- next day, except on the last day a timestamp holds, which has no next day, and on
        -- 'infinity' and '-infinity', which are a day of one value.
        day_start := pending.active_from_day::timestamp without time zone;
        IF NOT isfinite(pending.active_from_day) THEN
            day_last := day_start;
        ELSIF pending.active_from_day < date '294276-12-31' THEN
            day_last := (pending.active_from_day + 1)::timestamp without time zone - interval '1 microsecond';
        ELSE
            day_last := timestamp '294276-12-31 23:59:59.999999';
        END IF;

        -- EXECUTE plans the update with the day's bounds as values, so that only the
        -- day's partitions are planned and locked. A static statement here would get a
        -- generic plan from a session's sixth call on, which plans and locks every
        -- partition of ExceptionEvents2 and every index of each.
        EXECUTE $sql$
            WITH updated AS (
                UPDATE public."ExceptionEvents2" AS d
                SET "RuleId" = $1, "RecordLastChangedUtc" = $2
                WHERE d."ActiveFrom" >= $4 AND d."ActiveFrom" <= $5
                  AND (d."ActiveFrom", d.id) IN (
                      SELECT e."ActiveFrom", e.id
                      FROM public."ExceptionEvents2" AS e
                      WHERE e."RuleId" IS NULL AND e."RuleGeotabId" IS NOT NULL AND e."RuleGeotabId" = $3
                        AND e."ActiveFrom" >= $4 AND e."ActiveFrom" <= $5
                      LIMIT $6)
                RETURNING d."ActiveFrom")
            SELECT COUNT(*)::integer, MIN("ActiveFrom"), MAX("ActiveFrom") FROM updated
        $sql$
        INTO updated_count, updated_min, updated_max
        USING pending.rule_id, stamp, pending.rule_geotab_id, day_start, day_last, rows_left;

        rows_left := rows_left - updated_count;
        IF updated_count > 0 THEN
            resolved_count := resolved_count + updated_count;
            resolved_min := LEAST(resolved_min, updated_min);
            resolved_max := GREATEST(resolved_max, updated_max);
        END IF;

        -- A day that gave fewer rows than were allowed is done. Otherwise the next call
        -- carries on with the same day.
        IF rows_left > 0 THEN
            DELETE FROM public."ExceptionEvents2PendingRules" AS p
            WHERE p."RuleGeotabId" = pending.rule_geotab_id
              AND p."ActiveFromDay" = pending.active_from_day;
        END IF;
    END LOOP;

    RETURN QUERY SELECT resolved_count, resolved_min, resolved_max;
END;
$_$;


ALTER FUNCTION public."spResolveExceptionEvents2RuleIds"("RecordLastChangedUtc" timestamp without time zone) OWNER TO geotabadapter_client;

--
-- Name: spStatusData2WithLagLeadLongLatBatch(integer, integer, integer); Type: FUNCTION; Schema: public; Owner: geotabadapter_client
--

CREATE FUNCTION public."spStatusData2WithLagLeadLongLatBatch"("MaxDaysPerBatch" integer, "MaxBatchSize" integer, "BufferMinutes" integer) RETURNS TABLE(id bigint, "GeotabId" character varying, "StatusDataDateTime" timestamp without time zone, "DeviceId" bigint, "LagDateTime" timestamp without time zone, "LagLatitude" double precision, "LagLongitude" double precision, "LagSpeed" real, "LeadDateTime" timestamp without time zone, "LeadLatitude" double precision, "LeadLongitude" double precision, "LogRecords2MinDateTime" timestamp without time zone, "LogRecords2MaxDateTime" timestamp without time zone, "DeviceLogRecords2MinDateTime" timestamp without time zone, "DeviceLogRecords2MaxDateTime" timestamp without time zone)
    LANGUAGE plpgsql ROWS 100000
    AS $$
-- ==========================================================================================
-- Description: Returns a batch of StatusData2 records with additional
--              metadata about the LogRecords2 table. Each returned record
--              also contains the DateTime, Latitude and Longitude values of the LogRecord2
--              records with DateTimes immediately before (or equal to) and after the 
--              DateTime of the StatusData2 record. This result set is intended to be used
--              for interpolation of location coordinates, speed, bearing and compass
--              direction for the subject StatusData2 records.
--
-- Parameters:
--		MaxDaysPerBatch: The maximum number of days over which unprocessed StatusData records 
--			in a batch can span.
--		MaxBatchSize: The maximum number of unprocessed StatusData records to retrieve for 
--			interpolation per batch.
--		BufferMinutes: When getting the DateTime range of a batch of unprocessed StatusData 
--			records, this buffer is applied to either end of the DateTime range when 
--			selecting LogRecords to use for interpolation such that lag LogRecords can be 
--			obtained for records that are "early" in the batch and lead LogRecords can be 
--			obtained for records that are "late" in the batch.
-- ==========================================================================================
DECLARE
	-- Constants:
	min_allowed_max_days_per_batch INTEGER := 1;
	max_allowed_max_days_per_batch INTEGER := 10;
	min_allowed_max_batch_size INTEGER := 10000;
	max_allowed_max_batch_size INTEGER := 500000;
	min_allowed_buffer_minutes INTEGER := 10;
	max_allowed_buffer_minutes INTEGER := 1440;

    -- The maximum number of days that can be spanned in a batch.
    max_days_per_batch INTEGER := "MaxDaysPerBatch";
    -- The maximum number of records to return.
    max_batch_size INTEGER := "MaxBatchSize";
    -- Buffer period, in minutes, for fetching encompassing values.
    buffer_minutes INTEGER := "BufferMinutes";

    -- Variables
	default_datetime TIMESTAMP WITHOUT TIME ZONE := '1900-01-01'::TIMESTAMP WITHOUT TIME ZONE;
    statusdata2_primary_partition_max_datetime TIMESTAMP WITHOUT TIME ZONE;
    logrecords2_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    logrecords2_max_datetime TIMESTAMP WITHOUT TIME ZONE;
    function_name TEXT := 'spStatusData2WithLagLeadLongLatBatch';
    unprocessed_statusdata_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    unprocessed_statusdata_max_allowed_datetime TIMESTAMP WITHOUT TIME ZONE;
    unprocessed_statusdata2_batch_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    unprocessed_statusdata2_batch_max_datetime TIMESTAMP WITHOUT TIME ZONE;	
    buffered_unprocessed_statusdata2_batch_min_datetime TIMESTAMP WITHOUT TIME ZONE;
    buffered_unprocessed_statusdata2_batch_max_datetime TIMESTAMP WITHOUT TIME ZONE;		
    function_start_time TIMESTAMP;
    start_time TIMESTAMP;
    end_time TIMESTAMP;
    start_time_string TEXT;
    duration_string TEXT;
    record_count INTEGER;
BEGIN
	-- ======================================================================================
    -- Log start of stored procedure execution.
    function_start_time := CLOCK_TIMESTAMP();
    start_time := CLOCK_TIMESTAMP();
    start_time_string := TO_CHAR(start_time, 'YYYY-MM-DD HH24:MI:SS');
    RAISE NOTICE 'Executing function ''%'' Start: %', function_name, start_time_string;
    RAISE NOTICE '> max_days_per_batch: %', max_days_per_batch;
    RAISE NOTICE '> max_batch_size: %', max_batch_size;
    RAISE NOTICE '> buffer_minutes: %', buffer_minutes;

	-- ======================================================================================
    -- STEP 1: Validate input parameter values.
	RAISE NOTICE 'Step 1 [Validating input parameter values]...';
	
	-- MaxDaysPerBatch
	IF max_days_per_batch < min_allowed_max_days_per_batch OR max_days_per_batch > max_allowed_max_days_per_batch THEN
		RAISE EXCEPTION 'ERROR: MaxDaysPerBatch (%) is out of the allowed range [%, %].', 
			max_days_per_batch, min_allowed_max_days_per_batch, max_allowed_max_days_per_batch;
	END IF;

	-- MaxBatchSize
	IF max_batch_size < min_allowed_max_batch_size OR max_batch_size > max_allowed_max_batch_size THEN
		RAISE EXCEPTION 'ERROR: MaxBatchSize (%) is out of the allowed range [%, %].', 
			max_batch_size, min_allowed_max_batch_size, max_allowed_max_batch_size;
	END IF;

	-- BufferMinutes
	IF buffer_minutes < min_allowed_buffer_minutes OR buffer_minutes > max_allowed_buffer_minutes THEN
		RAISE EXCEPTION 'ERROR: BufferMinutes (%) is out of the allowed range [%, %].', 
			buffer_minutes, min_allowed_buffer_minutes, max_allowed_buffer_minutes;
	END IF;	
	
	-- Log
    end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds'; 
    RAISE NOTICE 'STEP 1 completed. Duration: %', duration_string;
    start_time := end_time;

	-- ======================================================================================
    -- STEP 2: Get the max DateTime value from the EARLIEST partition in the StatusData2 table.
	SELECT MAX(sd."DateTime") 
	INTO statusdata2_primary_partition_max_datetime
	FROM public."StatusDataLocations2_default" sd;
	
	-- If no data is found, set a default value
	IF statusdata2_primary_partition_max_datetime IS NULL THEN
	    statusdata2_primary_partition_max_datetime := default_datetime;
	END IF;
	
	-- Log the duration and the retrieved value (using RAISE NOTICE for logging)
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000;
	RAISE NOTICE 'STEP 2 Duration: % milliseconds', duration_string;
	RAISE NOTICE '> statusdata2_primary_partition_max_datetime: %', statusdata2_primary_partition_max_datetime;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 3:
	-- Get min and max DateTime values by Device for unprocessed StatusDataLocations2
	-- records. Also get each such Device's first and last LogRecords2 DateTime from the
	-- earliest of those unprocessed DateTimes on. Do this ONLY for Devices that have both
	-- StatusData and LogRecords. Exclude data from the EARLIEST partition.
	-- Each Device's first and last LogRecords2 DateTime is found by two lookups on
	-- IX_LogRecords2_DeviceId_DateTime, rather than by aggregating every LogRecords2 record
	-- from that earliest DateTime on. CROSS JOIN LATERAL leaves out a Device with none.
	DROP TABLE IF EXISTS "TMP_DeviceDataMinMaxDateTimes";

	-- Create and populate the temporary table
	CREATE TEMP TABLE "TMP_DeviceDataMinMaxDateTimes" AS
	WITH StatusDataMinMax AS (
	    SELECT sdl."DeviceId",
	           MIN(sdl."DateTime") AS "DeviceStatusData2MinDateTime",
	           MAX(sdl."DateTime") AS "DeviceStatusData2MaxDateTime"
	    FROM public."StatusDataLocations2" sdl
	    WHERE sdl."DateTime" > statusdata2_primary_partition_max_datetime
	      AND sdl."LongLatProcessed" = false
	    GROUP BY sdl."DeviceId"
	),
	LowerBound AS (
	    SELECT MIN("DeviceStatusData2MinDateTime") AS "MinDateTime" FROM StatusDataMinMax
	)
	SELECT sd."DeviceId",
	       sd."DeviceStatusData2MinDateTime",
	       sd."DeviceStatusData2MaxDateTime",
	       lrmin."DateTime" AS "DeviceLogRecords2MinDateTime",
	       lrmax."DateTime" AS "DeviceLogRecords2MaxDateTime"
	FROM StatusDataMinMax sd
	CROSS JOIN LowerBound b
	CROSS JOIN LATERAL (
	    SELECT lr."DateTime"
	    FROM public."LogRecords2" lr
	    WHERE lr."DeviceId" = sd."DeviceId"
	      AND lr."DateTime" >= b."MinDateTime"
	    ORDER BY lr."DateTime" ASC
	    LIMIT 1
	) lrmin
	CROSS JOIN LATERAL (
	    SELECT lr."DateTime"
	    FROM public."LogRecords2" lr
	    WHERE lr."DeviceId" = sd."DeviceId"
	      AND lr."DateTime" >= b."MinDateTime"
	    ORDER BY lr."DateTime" DESC
	    LIMIT 1
	) lrmax;

    -- Log
	GET DIAGNOSTICS record_count = ROW_COUNT;
    end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds'; 
	RAISE NOTICE 'STEP 3 (Create tmp_device_data_min_max_date_times) Duration: %', duration_string;
    RAISE NOTICE '> Record Count: %', record_count;
    start_time := end_time;

	-- ======================================================================================
	-- STEP 3A: 
	-- Add indexes to temporary table.
	CREATE INDEX "IX_TMP_DeviceDataMinMaxDateTimes_DeviceId" 
	ON "TMP_DeviceDataMinMaxDateTimes" ("DeviceId");
	
	CREATE INDEX "IX_TMP_DeviceDataMinMaxDateTimes_DeviceLogRecords2MinDateTime" 
	ON "TMP_DeviceDataMinMaxDateTimes" ("DeviceLogRecords2MinDateTime");
	
	CREATE INDEX "IX_TMP_DeviceDataMinMaxDateTimes_DeviceLogRecords2MaxDateTime" 
	ON "TMP_DeviceDataMinMaxDateTimes" ("DeviceLogRecords2MaxDateTime");

    -- Log
    end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds'; 
    RAISE NOTICE 'STEP 3A (Index TMP_DeviceDataMinMaxDateTimes) Duration: %', duration_string;
    start_time := end_time;

	-- ======================================================================================
	-- STEP 4:
	-- Get the DateTime of the unprocessed StatusDataLocations2 record with the lowest 
	-- DateTime value that is greater than the max DateTime value from the EARLIEST partition
	-- in the StatusDataLocations2 table.
	
	SELECT MIN(ddmm."DeviceStatusData2MinDateTime") INTO unprocessed_statusdata_min_datetime 
	FROM "TMP_DeviceDataMinMaxDateTimes" ddmm;
	
	-- Determine the maximum allowed DateTime for the current batch based on adding max_days_per_batch
	-- to the unprocessed_statusdata_min_datetime. The purpose of this is to limit the number of 
	-- partitions that must be scanned as well as the potential number of LogRecords that
	-- may be returned in subsequent queries - which may be insignificant with smaller fleets,
	-- but can have a huge impact with larger fleets and their associated data volumes.
	unprocessed_statusdata_max_allowed_datetime := 
	    (unprocessed_statusdata_min_datetime + (max_days_per_batch || ' days')::interval) - interval '1 second'; 
	
	-- Get the minimum DateTime value of any LogRecord.
	SELECT MIN(ddmm."DeviceLogRecords2MinDateTime") INTO logrecords2_min_datetime
	FROM "TMP_DeviceDataMinMaxDateTimes" ddmm;
	
	-- Get the maximum DateTime value of any LogRecord.
	SELECT MAX(ddmm."DeviceLogRecords2MaxDateTime") INTO logrecords2_max_datetime 
	FROM "TMP_DeviceDataMinMaxDateTimes" ddmm;
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 4 Duration: %', duration_string;
	RAISE NOTICE '> unprocessed_statusdata_min_datetime: %', unprocessed_statusdata_min_datetime;
	RAISE NOTICE '> unprocessed_statusdata_max_allowed_datetime: %', unprocessed_statusdata_max_allowed_datetime;
	RAISE NOTICE '> logrecords2_min_datetime: %', logrecords2_min_datetime;
	RAISE NOTICE '> logrecords2_max_datetime: %', logrecords2_max_datetime;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 5:
	-- Get up to the first max_batch_size of StatusDataLocations2 records within the 
	-- unprocessed_statusdata_min_datetime to unprocessed_statusdata_max_allowed_datetime DateTime 
	-- range. Also make sure not to exceed the logrecords2_max_datetime.
	DROP TABLE IF EXISTS "TMP_BatchStatusDataLocationIds";

	CREATE TEMP TABLE "TMP_BatchStatusDataLocationIds" AS
	SELECT sdl.id
	FROM public."StatusDataLocations2" sdl
	INNER JOIN "TMP_DeviceDataMinMaxDateTimes" ddmmdt ON sdl."DeviceId" = ddmmdt."DeviceId"
	WHERE sdl."LongLatProcessed" = false
	  AND sdl."DateTime" BETWEEN unprocessed_statusdata_min_datetime AND unprocessed_statusdata_max_allowed_datetime
	  AND sdl."DateTime" <= logrecords2_max_datetime
	LIMIT max_batch_size;	
	
	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 5 (Create TMP_BatchStatusDataLocationIds) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 5A:
	-- Add index to temporary table.
	CREATE INDEX "IX_TMP_BatchStatusDataLocationIds_id" 
	ON "TMP_BatchStatusDataLocationIds" (id);
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 5A (Index TMP_BatchStatusDataLocationIds) Duration: %', duration_string;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 6:
	-- Get the batch of unprocessed StatusData2 records.
	DROP TABLE IF EXISTS "TMP_UnprocessedStatusData2Batch";

	CREATE TEMP TABLE "TMP_UnprocessedStatusData2Batch" AS
	SELECT bsdl.id,
		sd."GeotabId",
		sdl."DateTime",
		sdl."DeviceId",
		logrecords2_min_datetime AS "LogRecords2MinDateTime",
		logrecords2_max_datetime AS "LogRecords2MaxDateTime",
		dlrmm."DeviceLogRecords2MinDateTime",
		dlrmm."DeviceLogRecords2MaxDateTime"
	FROM  "TMP_BatchStatusDataLocationIds" bsdl
	LEFT JOIN public."StatusDataLocations2" sdl 
		ON bsdl.id = sdl.id
	LEFT JOIN "TMP_DeviceDataMinMaxDateTimes" dlrmm 
		ON sdl."DeviceId" = dlrmm."DeviceId"	
	LEFT JOIN public."StatusData2" sd
		ON bsdl.id = sd.id
	WHERE sd."DateTime" BETWEEN unprocessed_statusdata_min_datetime AND unprocessed_statusdata_max_allowed_datetime;

	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 6 (Create TMP_UnprocessedStatusData2Batch) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 6A: 
	-- Add indexes to temporary table.
	CREATE INDEX "IX_TMP_UnprocessedStatusData2Batch_id" 
	ON "TMP_UnprocessedStatusData2Batch" ("id");
	
	CREATE INDEX "IX_TMP_UnprocessedStatusData2Batch_DateTime" 
	ON "TMP_UnprocessedStatusData2Batch" ("DateTime");
	
	CREATE INDEX "IX_TMP_UnprocessedStatusData2Batch_DeviceId_DateTime" 
	ON "TMP_UnprocessedStatusData2Batch" ("DeviceId", "DateTime");
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 6A (Index TMP_UnprocessedStatusData2Batch) Duration: %', duration_string;
	start_time := end_time;	

	-- ======================================================================================
	-- STEP 7:
	-- Get the min and max DateTime values from TMP_UnprocessedStatusData2Batch.
	SELECT MIN("DateTime") INTO unprocessed_statusdata2_batch_min_datetime
	FROM "TMP_UnprocessedStatusData2Batch";	
	
	SELECT MAX("DateTime") INTO unprocessed_statusdata2_batch_max_datetime
	FROM "TMP_UnprocessedStatusData2Batch";

	buffered_unprocessed_statusdata2_batch_min_datetime := unprocessed_statusdata2_batch_min_datetime - (buffer_minutes || ' minutes')::interval;
	buffered_unprocessed_statusdata2_batch_max_datetime := unprocessed_statusdata2_batch_max_datetime + (buffer_minutes || ' minutes')::interval;

	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 7 Duration: %', duration_string;
	RAISE NOTICE '> unprocessed_statusdata2_batch_min_datetime: %', unprocessed_statusdata2_batch_min_datetime;
	RAISE NOTICE '> unprocessed_statusdata2_batch_max_datetime: %', unprocessed_statusdata2_batch_max_datetime;
	RAISE NOTICE '> buffered_unprocessed_statusdata2_batch_min_datetime: %', buffered_unprocessed_statusdata2_batch_min_datetime;
	RAISE NOTICE '> buffered_unprocessed_statusdata2_batch_max_datetime: %', buffered_unprocessed_statusdata2_batch_max_datetime;	
	start_time := end_time;

	-- ======================================================================================
	-- STEP 8:
	-- Get the Ids of all records from the LogRecords2 table that serve as lag, equal or lead
	-- to records in the TMP_UnprocessedStatusData2Batch based on DateTime.	
	-- Use the EntityMetadata2 table for speed in this step. Note: EntityType 1 = LogRecord.
	DROP TABLE IF EXISTS "TMP_LogRecordIdsForUnprocessedStatusData2Batch";
	
	CREATE TEMP TABLE "TMP_LogRecordIdsForUnprocessedStatusData2Batch" AS
	SELECT 
	    usdb.id AS "UnprocessedStatusDataEntityId",
	    emlaglr."EntityId" AS "LagLogRecordEntityId",
	    emleadlr."EntityId" AS "LeadLogRecordEntityId"
	FROM 
	    "TMP_UnprocessedStatusData2Batch" usdb
	LEFT JOIN LATERAL (
	    SELECT em."EntityId"
	    FROM public."EntityMetadata2" em
	    WHERE em."EntityType" = 1 
	      AND em."DeviceId" = usdb."DeviceId"
		  AND em."DateTime" >= buffered_unprocessed_statusdata2_batch_min_datetime
	      AND em."DateTime" <= usdb."DateTime"
	    ORDER BY em."DateTime" DESC
	    LIMIT 1
	) emlaglr ON true
	LEFT JOIN LATERAL (
	    SELECT em."EntityId"
	    FROM public."EntityMetadata2" em
	    WHERE em."EntityType" = 1 
	      AND em."DeviceId" = usdb."DeviceId"
		  AND em."DateTime" <= buffered_unprocessed_statusdata2_batch_max_datetime
	      AND em."DateTime" > usdb."DateTime"
	    ORDER BY em."DateTime" ASC
	    LIMIT 1
	) emleadlr ON true;

	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 8 (Create TMP_LogRecordIdsForUnprocessedStatusData2Batch) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 8A:
	-- Add indexes to temporary table.
	CREATE INDEX "IX_TMP_LRIdsForUnprocessedSD2Batch_UnprocessedSDEntityId"
	ON "TMP_LogRecordIdsForUnprocessedStatusData2Batch" ("UnprocessedStatusDataEntityId");
	
	CREATE INDEX "IX_TMP_LRIdsForUnprocessedSD2Batch_LagLREntityId"
	ON "TMP_LogRecordIdsForUnprocessedStatusData2Batch" ("LagLogRecordEntityId");

	CREATE INDEX "IX_TMP_LRIdsForUnprocessedSD2Batch_LeadLREntityId"
	ON "TMP_LogRecordIdsForUnprocessedStatusData2Batch" ("LeadLogRecordEntityId");

	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 8A (Index TMP_LogRecordIdsForUnprocessedStatusData2Batch) Duration: %', duration_string;
	start_time := end_time;	

	-- ======================================================================================
	-- STEP 9:
	-- Produce and return the final output, sorted by StatusDataDateTime. Achieve this by 
	-- joining the TMP_LogRecordIdsForUnprocessedStatusData2Batch records to the StatusData2
	-- and LogRecords2 tables via multiple CTEs and combining the results. The DateTime 
	-- filters on the CTE queries are critical to ensuring partition pruning to achieve solid
	-- performance.
	RETURN QUERY
	WITH "StatusDataCols" AS (
		SELECT usdllbatch."UnprocessedStatusDataEntityId" AS "id",
			   sd."GeotabId",
			   sd."DateTime" AS "StatusDataDateTime",
			   sd."DeviceId"
		FROM "TMP_LogRecordIdsForUnprocessedStatusData2Batch" usdllbatch
		LEFT JOIN public."StatusData2" sd
			ON usdllbatch."UnprocessedStatusDataEntityId" = sd.id
		   AND sd."DateTime" BETWEEN buffered_unprocessed_statusdata2_batch_min_datetime
								AND buffered_unprocessed_statusdata2_batch_max_datetime
	),
	"LagLogRecordCols" AS (
		SELECT usdllbatch."UnprocessedStatusDataEntityId",
			   laglr."DateTime" AS "LagDateTime",
			   laglr."Latitude" AS "LagLatitude",
			   laglr."Longitude" AS "LagLongitude",
			   laglr."Speed" AS "LagSpeed"
		FROM "TMP_LogRecordIdsForUnprocessedStatusData2Batch" usdllbatch
		LEFT JOIN public."LogRecords2" laglr
			ON usdllbatch."LagLogRecordEntityId" = laglr.id
		   AND laglr."DateTime" BETWEEN buffered_unprocessed_statusdata2_batch_min_datetime
								AND buffered_unprocessed_statusdata2_batch_max_datetime
	),
	"LeadLogRecordCols" AS (
		SELECT usdllbatch."UnprocessedStatusDataEntityId",
			   leadlr."DateTime" AS "LeadDateTime",
			   leadlr."Latitude" AS "LeadLatitude",
			   leadlr."Longitude" AS "LeadLongitude"
		FROM "TMP_LogRecordIdsForUnprocessedStatusData2Batch" usdllbatch
		LEFT JOIN public."LogRecords2" leadlr
			ON usdllbatch."LeadLogRecordEntityId" = leadlr.id
		   AND leadlr."DateTime" BETWEEN buffered_unprocessed_statusdata2_batch_min_datetime
								AND buffered_unprocessed_statusdata2_batch_max_datetime
	)
	SELECT sdcols."id", 
		sdcols."GeotabId", 
		sdcols."StatusDataDateTime", 
		sdcols."DeviceId", 
		laglrcols."LagDateTime", 
		laglrcols."LagLatitude", 
		laglrcols."LagLongitude", 
		laglrcols."LagSpeed",
		leadlrcols."LeadDateTime", 
		leadlrcols."LeadLatitude", 
		leadlrcols."LeadLongitude", 
		logrecords2_min_datetime AS "LogRecords2MinDateTime",
		logrecords2_max_datetime AS "LogRecords2MaxDateTime",
		ddmm."DeviceLogRecords2MinDateTime",
		ddmm."DeviceLogRecords2MaxDateTime"
	FROM "StatusDataCols" sdcols
	LEFT JOIN "LagLogRecordCols" laglrcols 
		ON sdcols."id" = laglrcols."UnprocessedStatusDataEntityId"
	LEFT JOIN "LeadLogRecordCols" leadlrcols 
		ON sdcols."id" = leadlrcols."UnprocessedStatusDataEntityId"
	LEFT JOIN "TMP_DeviceDataMinMaxDateTimes" ddmm
		ON sdcols."DeviceId" = ddmm."DeviceId"
	ORDER BY sdcols."StatusDataDateTime";

	-- Log.
	GET DIAGNOSTICS record_count = ROW_COUNT;
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 9 (Return final output) Duration: %', duration_string;
	RAISE NOTICE '> Record Count: %', record_count;
	start_time := end_time;

	-- ======================================================================================
	-- STEP 10:
	-- Drop temporary tables.
	DROP TABLE IF EXISTS "TMP_DeviceDataMinMaxDateTimes";
	DROP TABLE IF EXISTS "TMP_BatchStatusDataLocationIds";
	DROP TABLE IF EXISTS "TMP_UnprocessedStatusData2Batch";
	DROP TABLE IF EXISTS "TMP_LogRecordIdsForUnprocessedStatusData2Batch";
	
	-- Log.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'STEP 10 (Drop temporary tables) Duration: %', duration_string;
	start_time := end_time;

	-- ======================================================================================
	-- Log end of function execution.
	end_time := CLOCK_TIMESTAMP();
	duration_string := EXTRACT(EPOCH FROM (end_time - function_start_time)) * 1000 || ' milliseconds';
	RAISE NOTICE 'Function ''%'' executed successfully. Total Duration: %', function_name, duration_string;
	
EXCEPTION
    WHEN others THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_DeviceDataMinMaxDateTimes";
		DROP TABLE IF EXISTS "TMP_BatchStatusDataLocationIds";
		DROP TABLE IF EXISTS "TMP_UnprocessedStatusData2Batch";
		DROP TABLE IF EXISTS "TMP_LogRecordIdsForUnprocessedStatusData2Batch";

        -- Handle any errors.
        RAISE NOTICE 'An unexpected error occurred: %', SQLERRM;
END;
$$;


ALTER FUNCTION public."spStatusData2WithLagLeadLongLatBatch"("MaxDaysPerBatch" integer, "MaxBatchSize" integer, "BufferMinutes" integer) OWNER TO geotabadapter_client;

--
-- Name: FUNCTION pg_stat_statements(showtext boolean, OUT userid oid, OUT dbid oid, OUT toplevel boolean, OUT queryid bigint, OUT query text, OUT plans bigint, OUT total_plan_time double precision, OUT min_plan_time double precision, OUT max_plan_time double precision, OUT mean_plan_time double precision, OUT stddev_plan_time double precision, OUT calls bigint, OUT total_exec_time double precision, OUT min_exec_time double precision, OUT max_exec_time double precision, OUT mean_exec_time double precision, OUT stddev_exec_time double precision, OUT rows bigint, OUT shared_blks_hit bigint, OUT shared_blks_read bigint, OUT shared_blks_dirtied bigint, OUT shared_blks_written bigint, OUT local_blks_hit bigint, OUT local_blks_read bigint, OUT local_blks_dirtied bigint, OUT local_blks_written bigint, OUT temp_blks_read bigint, OUT temp_blks_written bigint, OUT blk_read_time double precision, OUT blk_write_time double precision, OUT temp_blk_read_time double precision, OUT temp_blk_write_time double precision, OUT wal_records bigint, OUT wal_fpi bigint, OUT wal_bytes numeric, OUT jit_functions bigint, OUT jit_generation_time double precision, OUT jit_inlining_count bigint, OUT jit_inlining_time double precision, OUT jit_optimization_count bigint, OUT jit_optimization_time double precision, OUT jit_emission_count bigint, OUT jit_emission_time double precision); Type: ACL; Schema: public; Owner: postgres
--

GRANT ALL ON FUNCTION public.pg_stat_statements(showtext boolean, OUT userid oid, OUT dbid oid, OUT toplevel boolean, OUT queryid bigint, OUT query text, OUT plans bigint, OUT total_plan_time double precision, OUT min_plan_time double precision, OUT max_plan_time double precision, OUT mean_plan_time double precision, OUT stddev_plan_time double precision, OUT calls bigint, OUT total_exec_time double precision, OUT min_exec_time double precision, OUT max_exec_time double precision, OUT mean_exec_time double precision, OUT stddev_exec_time double precision, OUT rows bigint, OUT shared_blks_hit bigint, OUT shared_blks_read bigint, OUT shared_blks_dirtied bigint, OUT shared_blks_written bigint, OUT local_blks_hit bigint, OUT local_blks_read bigint, OUT local_blks_dirtied bigint, OUT local_blks_written bigint, OUT temp_blks_read bigint, OUT temp_blks_written bigint, OUT blk_read_time double precision, OUT blk_write_time double precision, OUT temp_blk_read_time double precision, OUT temp_blk_write_time double precision, OUT wal_records bigint, OUT wal_fpi bigint, OUT wal_bytes numeric, OUT jit_functions bigint, OUT jit_generation_time double precision, OUT jit_inlining_count bigint, OUT jit_inlining_time double precision, OUT jit_optimization_count bigint, OUT jit_optimization_time double precision, OUT jit_emission_count bigint, OUT jit_emission_time double precision) TO geotabadapter_client;


--
-- Name: FUNCTION pg_stat_statements_info(OUT dealloc bigint, OUT stats_reset timestamp with time zone); Type: ACL; Schema: public; Owner: postgres
--

GRANT ALL ON FUNCTION public.pg_stat_statements_info(OUT dealloc bigint, OUT stats_reset timestamp with time zone) TO geotabadapter_client;


--
-- Name: FUNCTION pgstattuple(regclass); Type: ACL; Schema: public; Owner: postgres
--

GRANT EXECUTE ON FUNCTION public.pgstattuple(regclass) TO geotabadapter_client;


--
-- Name: FUNCTION "spFaultData2WithLagLeadLongLatBatch"("MaxDaysPerBatch" integer, "MaxBatchSize" integer, "BufferMinutes" integer); Type: ACL; Schema: public; Owner: geotabadapter_client
--

REVOKE ALL ON FUNCTION public."spFaultData2WithLagLeadLongLatBatch"("MaxDaysPerBatch" integer, "MaxBatchSize" integer, "BufferMinutes" integer) FROM PUBLIC;


--
-- Name: FUNCTION "spMerge_stg_ChargeEvents2"(); Type: ACL; Schema: public; Owner: geotabadapter_client
--

REVOKE ALL ON FUNCTION public."spMerge_stg_ChargeEvents2"() FROM PUBLIC;


--
-- Name: FUNCTION "spMerge_stg_Devices2"("SetEntityStatusDeletedForMissingDevices" boolean); Type: ACL; Schema: public; Owner: geotabadapter_client
--

REVOKE ALL ON FUNCTION public."spMerge_stg_Devices2"("SetEntityStatusDeletedForMissingDevices" boolean) FROM PUBLIC;


--
-- Name: FUNCTION "spMerge_stg_Diagnostics2"("SetEntityStatusDeletedForMissingDiagnostics" boolean); Type: ACL; Schema: public; Owner: geotabadapter_client
--

REVOKE ALL ON FUNCTION public."spMerge_stg_Diagnostics2"("SetEntityStatusDeletedForMissingDiagnostics" boolean) FROM PUBLIC;


--
-- Name: FUNCTION "spMerge_stg_DriverChanges2"(); Type: ACL; Schema: public; Owner: geotabadapter_client
--

REVOKE ALL ON FUNCTION public."spMerge_stg_DriverChanges2"() FROM PUBLIC;


--
-- Name: FUNCTION "spMerge_stg_ExceptionEvents2"(); Type: ACL; Schema: public; Owner: geotabadapter_client
--

REVOKE ALL ON FUNCTION public."spMerge_stg_ExceptionEvents2"() FROM PUBLIC;


--
-- Name: FUNCTION "spMerge_stg_Groups2"("SetEntityStatusDeletedForMissingGroups" boolean); Type: ACL; Schema: public; Owner: geotabadapter_client
--

REVOKE ALL ON FUNCTION public."spMerge_stg_Groups2"("SetEntityStatusDeletedForMissingGroups" boolean) FROM PUBLIC;


--
-- Name: FUNCTION "spMerge_stg_Rules2"("SetEntityStatusDeletedForMissingRules" boolean); Type: ACL; Schema: public; Owner: geotabadapter_client
--

REVOKE ALL ON FUNCTION public."spMerge_stg_Rules2"("SetEntityStatusDeletedForMissingRules" boolean) FROM PUBLIC;


--
-- Name: FUNCTION "spMerge_stg_Trips2"(); Type: ACL; Schema: public; Owner: geotabadapter_client
--

REVOKE ALL ON FUNCTION public."spMerge_stg_Trips2"() FROM PUBLIC;


--
-- Name: FUNCTION "spMerge_stg_Users2"("SetEntityStatusDeletedForMissingUsers" boolean); Type: ACL; Schema: public; Owner: geotabadapter_client
--

REVOKE ALL ON FUNCTION public."spMerge_stg_Users2"("SetEntityStatusDeletedForMissingUsers" boolean) FROM PUBLIC;


--
-- Name: FUNCTION "spMerge_stg_ZoneTypes2"("SetEntityStatusDeletedForMissingZoneTypes" boolean); Type: ACL; Schema: public; Owner: geotabadapter_client
--

REVOKE ALL ON FUNCTION public."spMerge_stg_ZoneTypes2"("SetEntityStatusDeletedForMissingZoneTypes" boolean) FROM PUBLIC;


--
-- Name: FUNCTION "spMerge_stg_Zones2"("SetEntityStatusDeletedForMissingZones" boolean); Type: ACL; Schema: public; Owner: geotabadapter_client
--

REVOKE ALL ON FUNCTION public."spMerge_stg_Zones2"("SetEntityStatusDeletedForMissingZones" boolean) FROM PUBLIC;


--
-- Name: FUNCTION "spResolveExceptionEvents2RuleIds"("RecordLastChangedUtc" timestamp without time zone); Type: ACL; Schema: public; Owner: geotabadapter_client
--

REVOKE ALL ON FUNCTION public."spResolveExceptionEvents2RuleIds"("RecordLastChangedUtc" timestamp without time zone) FROM PUBLIC;


--
-- Name: FUNCTION "spStatusData2WithLagLeadLongLatBatch"("MaxDaysPerBatch" integer, "MaxBatchSize" integer, "BufferMinutes" integer); Type: ACL; Schema: public; Owner: geotabadapter_client
--

REVOKE ALL ON FUNCTION public."spStatusData2WithLagLeadLongLatBatch"("MaxDaysPerBatch" integer, "MaxBatchSize" integer, "BufferMinutes" integer) FROM PUBLIC;


--
-- Name: DEFAULT PRIVILEGES FOR SEQUENCES; Type: DEFAULT ACL; Schema: public; Owner: postgres
--

ALTER DEFAULT PRIVILEGES FOR ROLE postgres IN SCHEMA public GRANT ALL ON SEQUENCES TO geotabadapter_client;


--
-- Name: DEFAULT PRIVILEGES FOR FUNCTIONS; Type: DEFAULT ACL; Schema: public; Owner: postgres
--

ALTER DEFAULT PRIVILEGES FOR ROLE postgres IN SCHEMA public GRANT ALL ON FUNCTIONS TO geotabadapter_client;
/*** [END] Part 3: pgAdmin-Generated Script (functions) ***/ 



/*** [START] Version 3.7.0.0 Updates ***/
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create DeviceStatusInfo2 table:
CREATE TABLE public."DeviceStatusInfo2" (
    "id" bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "Bearing" double precision NOT NULL,
    "CurrentStateDuration" character varying(50) NOT NULL,
    "DateTime" timestamp without time zone NOT NULL,
    "DeviceId" bigint NOT NULL,
    "DriverId" bigint,
    "IsDeviceCommunicating" boolean NOT NULL,
    "IsDriving" boolean NOT NULL,
    "IsHistoricLastDriver" boolean NOT NULL,
    "Latitude" double precision NOT NULL,
    "Longitude" double precision NOT NULL,
    "Speed" real NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL,
    CONSTRAINT "PK_DeviceStatusInfo2" PRIMARY KEY ("id")
);

ALTER TABLE public."DeviceStatusInfo2" OWNER TO geotabadapter_client;

-- Indexes
CREATE INDEX "IX_DeviceStatusInfo2_DeviceId" ON public."DeviceStatusInfo2" USING btree ("DeviceId");

CREATE INDEX "IX_DeviceStatusInfo2_DriverId" ON public."DeviceStatusInfo2" USING btree ("DriverId");

-- Foreign Key Constraints
ALTER TABLE public."DeviceStatusInfo2"
    ADD CONSTRAINT "FK_DeviceStatusInfo2_Devices2" FOREIGN KEY ("DeviceId")
        REFERENCES public."Devices2" ("id");

ALTER TABLE public."DeviceStatusInfo2"
    ADD CONSTRAINT "FK_DeviceStatusInfo2_Users2" FOREIGN KEY ("DriverId")
        REFERENCES public."Users2" ("id");


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create stg_DeviceStatusInfo2 table:
CREATE TABLE public."stg_DeviceStatusInfo2" (
    "id" bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "Bearing" double precision NOT NULL,
    "CurrentStateDuration" character varying(50) NOT NULL,
    "DateTime" timestamp without time zone NOT NULL,
    "DeviceId" bigint NOT NULL,
    "DriverId" bigint,
    "IsDeviceCommunicating" boolean NOT NULL,
    "IsDriving" boolean NOT NULL,
    "IsHistoricLastDriver" boolean NOT NULL,
    "Latitude" double precision NOT NULL,
    "Longitude" double precision NOT NULL,
    "Speed" real NOT NULL,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);

ALTER TABLE public."stg_DeviceStatusInfo2" OWNER TO geotabadapter_client;

-- Index
CREATE INDEX "IX_stg_DeviceStatusInfo2_id_RecordLastChangedUtc" ON public."stg_DeviceStatusInfo2" USING btree ("id" ASC, "RecordLastChangedUtc" ASC);


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create spMerge_stg_DeviceStatusInfo2 function:
CREATE OR REPLACE FUNCTION public."spMerge_stg_DeviceStatusInfo2"(
)
    RETURNS void
    LANGUAGE 'plpgsql'
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DeviceStatusInfo2 staging table to the DeviceStatusInfo2
--   table and then truncates the staging table.
--
-- Notes:
--   - No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per "id".
	-- Uses DISTINCT ON to keep only the latest record per "id" based on "RecordLastChangedUtc".
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_DeviceStatusInfo2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");

    -- Perform upsert.
    INSERT INTO public."DeviceStatusInfo2" AS d (
        "id",
        "GeotabId",
        "Bearing",
        "CurrentStateDuration",
        "DateTime",
        "DeviceId",
        "DriverId",
        "IsDeviceCommunicating",
        "IsDriving",
        "IsHistoricLastDriver",
        "Latitude",
        "Longitude",
        "Speed",
        "RecordLastChangedUtc"
    )
    SELECT
        s."id",
        s."GeotabId",
        s."Bearing",
        s."CurrentStateDuration",
        s."DateTime",
        s."DeviceId",
        s."DriverId",
        s."IsDeviceCommunicating",
        s."IsDriving",
        s."IsHistoricLastDriver",
        s."Latitude",
        s."Longitude",
        s."Speed",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("id")
    DO UPDATE SET
		-- "id" excluded since it is subject of ON CONFLICT.
        "GeotabId" = EXCLUDED."GeotabId",
        "Bearing" = EXCLUDED."Bearing",
        "CurrentStateDuration" = EXCLUDED."CurrentStateDuration",
        "DateTime" = EXCLUDED."DateTime",
        "DeviceId" = EXCLUDED."DeviceId",
        "DriverId" = EXCLUDED."DriverId",
        "IsDeviceCommunicating" = EXCLUDED."IsDeviceCommunicating",
        "IsDriving" = EXCLUDED."IsDriving",
        "IsHistoricLastDriver" = EXCLUDED."IsHistoricLastDriver",
        "Latitude" = EXCLUDED."Latitude",
        "Longitude" = EXCLUDED."Longitude",
        "Speed" = EXCLUDED."Speed",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
        d."Bearing" IS DISTINCT FROM EXCLUDED."Bearing" OR
        d."CurrentStateDuration" IS DISTINCT FROM EXCLUDED."CurrentStateDuration" OR
        d."DateTime" IS DISTINCT FROM EXCLUDED."DateTime" OR
        d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId" OR
        d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId" OR
        d."IsDeviceCommunicating" IS DISTINCT FROM EXCLUDED."IsDeviceCommunicating" OR
        d."IsDriving" IS DISTINCT FROM EXCLUDED."IsDriving" OR
        d."IsHistoricLastDriver" IS DISTINCT FROM EXCLUDED."IsHistoricLastDriver" OR
        d."Latitude" IS DISTINCT FROM EXCLUDED."Latitude" OR
        d."Longitude" IS DISTINCT FROM EXCLUDED."Longitude" OR
        d."Speed" IS DISTINCT FROM EXCLUDED."Speed";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_DeviceStatusInfo2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";

END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_DeviceStatusInfo2"()
    OWNER TO geotabadapter_client;

GRANT EXECUTE ON FUNCTION public."spMerge_stg_DeviceStatusInfo2"() TO geotabadapter_client;

REVOKE ALL ON FUNCTION public."spMerge_stg_DeviceStatusInfo2"() FROM PUBLIC;
/*** [END] Version 3.7.0.0 Updates ***/



/*** [START] Version 3.8.0.0 Updates ***/
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Modify Devices2 table (add TmpTrailerId and TmpTrailerGeotabId columns and UI_Devices2_TmpTrailerId index):
-- Add TmpTrailerGeotabId column to the Devices2 table.
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM information_schema.columns
        WHERE table_schema = 'public'
          AND table_name = 'Devices2'
          AND column_name = 'TmpTrailerGeotabId'
    ) THEN
        ALTER TABLE public."Devices2"
        ADD COLUMN "TmpTrailerGeotabId" VARCHAR(50) NULL;
        RAISE NOTICE 'Column "TmpTrailerGeotabId" added to public."Devices2".';
    ELSE
        RAISE NOTICE 'Column "TmpTrailerGeotabId" already exists in public."Devices2".';
    END IF;
END;
$$;

-- Add TmpTrailerId column to the Devices2 table.
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM information_schema.columns
        WHERE table_schema = 'public'
          AND table_name = 'Devices2'
          AND column_name = 'TmpTrailerId'
    ) THEN
        ALTER TABLE public."Devices2"
        ADD COLUMN "TmpTrailerId" UUID NULL;
        RAISE NOTICE 'Column "TmpTrailerId" added to public."Devices2".';
    ELSE
        RAISE NOTICE 'Column "TmpTrailerId" already exists in public."Devices2".';
    END IF;
END;
$$;

-- Ensure the column TmpTrailerId exists and, if so, add a unique index on it.
DO $$
BEGIN
    -- Check if the column TmpTrailerId exists
    IF NOT EXISTS (
        SELECT 1
        FROM information_schema.columns
        WHERE table_schema = 'public'
          AND table_name = 'Devices2'
          AND column_name = 'TmpTrailerId'
    ) THEN
        RAISE NOTICE 'Column "TmpTrailerId" does not exist in public."Devices2". Cannot create index. Please add the column first.';
    ELSE
        -- Column exists, now check if the unique index already exists before trying to create it.
        IF NOT EXISTS (
            SELECT 1
            FROM   pg_class c
            JOIN   pg_namespace n ON n.oid = c.relnamespace
            WHERE  c.relkind = 'i' -- Specific to indexes
              AND  c.relname = 'UI_Devices2_TmpTrailerId' -- Index name (case-sensitive)
              AND  n.nspname = 'public' -- Schema name
        ) THEN
            -- Create the unique nonclustered index for non-null values.
            CREATE UNIQUE INDEX "UI_Devices2_TmpTrailerId"
            ON public."Devices2" USING btree ("TmpTrailerId" ASC NULLS LAST)
            TABLESPACE pg_default
            WHERE "TmpTrailerId" IS NOT NULL;
            RAISE NOTICE 'Unique index "UI_Devices2_TmpTrailerId" created on public."Devices2"("TmpTrailerId") for non-null values.';
        ELSE
            RAISE NOTICE 'Index "UI_Devices2_TmpTrailerId" already exists on public."Devices2".';
        END IF;
    END IF;
END;
$$;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Modify stg_Devices2 table (add TmpTrailerId and TmpTrailerGeotabId columns):
-- Add TmpTrailerGeotabId column to the stg_Devices2 table.
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM information_schema.columns
        WHERE table_schema = 'public'
          AND table_name = 'stg_Devices2'
          AND column_name = 'TmpTrailerGeotabId'
    ) THEN
        ALTER TABLE public."stg_Devices2"
        ADD COLUMN "TmpTrailerGeotabId" VARCHAR(50) NULL;
        RAISE NOTICE 'Column "TmpTrailerGeotabId" added to public."stg_Devices2".';
    ELSE
        RAISE NOTICE 'Column "TmpTrailerGeotabId" already exists in public."stg_Devices2".';
    END IF;
END;
$$;

-- Add TmpTrailerId column to the stg_Devices2 table.
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM information_schema.columns
        WHERE table_schema = 'public'
          AND table_name = 'stg_Devices2'
          AND column_name = 'TmpTrailerId'
    ) THEN
        ALTER TABLE public."stg_Devices2"
        ADD COLUMN "TmpTrailerId" UUID NULL;
        RAISE NOTICE 'Column "TmpTrailerId" added to public."stg_Devices2".';
    ELSE
        RAISE NOTICE 'Column "TmpTrailerId" already exists in public."stg_Devices2".';
    END IF;
END;
$$;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Modify spMerge_stg_Devices2 function (to include new columns):
CREATE OR REPLACE FUNCTION public."spMerge_stg_Devices2"(
	"SetEntityStatusDeletedForMissingDevices" boolean DEFAULT false)
    RETURNS void
    LANGUAGE 'plpgsql'
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description: 
--		Upserts records from the stg_Devices2 staging table to the Devices2 table and then
--		truncates the staging table. If the SetEntityStatusDeletedForMissingDevices 
--		parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for 
--		any records in the Devices2 table for which there are no corresponding records with 
--		the same ids in the stg_Devices2 table.
--
-- Notes:
--		- No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per id.
    -- Uses DISTINCT ON to keep only the latest record per id.
	DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_Devices2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");

    -- Perform upsert.
    INSERT INTO public."Devices2" AS d (
        "id", 
        "GeotabId", 
        "ActiveFrom", 
        "ActiveTo", 
        "Comment", 
        "DeviceType", 
		"Groups", 
        "LicensePlate", 
        "LicenseState", 
        "Name", 
        "ProductId", 
        "SerialNumber", 
        "VIN", 
        "EntityStatus", 
        "TmpTrailerGeotabId",
        "TmpTrailerId",
        "RecordLastChangedUtc"
    )
    SELECT 
        s."id", 
        s."GeotabId", 
        s."ActiveFrom", 
        s."ActiveTo", 
        s."Comment", 
        s."DeviceType", 
		s."Groups", 
        s."LicensePlate", 
        s."LicenseState", 
        s."Name", 
        s."ProductId", 
        s."SerialNumber", 
        s."VIN", 
        s."EntityStatus", 
        s."TmpTrailerGeotabId",
        s."TmpTrailerId",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("id") 
    DO UPDATE SET
		-- "id" excluded since it is subject of ON CONFLICT.
        "GeotabId" = EXCLUDED."GeotabId",
        "ActiveFrom" = EXCLUDED."ActiveFrom",
        "ActiveTo" = EXCLUDED."ActiveTo",
        "Comment" = EXCLUDED."Comment",
        "DeviceType" = EXCLUDED."DeviceType",
		"Groups" = EXCLUDED."Groups",
        "LicensePlate" = EXCLUDED."LicensePlate",
        "LicenseState" = EXCLUDED."LicenseState",
        "Name" = EXCLUDED."Name",
        "ProductId" = EXCLUDED."ProductId",
        "SerialNumber" = EXCLUDED."SerialNumber",
        "VIN" = EXCLUDED."VIN",
        "EntityStatus" = EXCLUDED."EntityStatus",
        "TmpTrailerGeotabId" = EXCLUDED."TmpTrailerGeotabId",
        "TmpTrailerId" = EXCLUDED."TmpTrailerId",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
	WHERE 
	    d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
	    OR d."ActiveFrom" IS DISTINCT FROM EXCLUDED."ActiveFrom"
	    OR d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo"
	    OR d."Comment" IS DISTINCT FROM EXCLUDED."Comment"
	    OR d."DeviceType" IS DISTINCT FROM EXCLUDED."DeviceType"
		OR d."Groups" IS DISTINCT FROM EXCLUDED."Groups"
	    OR d."LicensePlate" IS DISTINCT FROM EXCLUDED."LicensePlate"
	    OR d."LicenseState" IS DISTINCT FROM EXCLUDED."LicenseState"
	    OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
	    OR d."ProductId" IS DISTINCT FROM EXCLUDED."ProductId"
	    OR d."SerialNumber" IS DISTINCT FROM EXCLUDED."SerialNumber"
	    OR d."VIN" IS DISTINCT FROM EXCLUDED."VIN"
	    OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus"
        OR d."TmpTrailerGeotabId" IS DISTINCT FROM EXCLUDED."TmpTrailerGeotabId"
        OR d."TmpTrailerId" IS DISTINCT FROM EXCLUDED."TmpTrailerId";
	    -- RecordLastChangedUtc not evaluated as it should never match.

    -- If SetEntityStatusDeletedForMissingDevices is TRUE, mark missing devices as deleted.
    IF "SetEntityStatusDeletedForMissingDevices" THEN
        UPDATE public."Devices2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Devices2" s
            WHERE s."id" = d."id"
        );
    END IF;

    -- Clear staging table.
    TRUNCATE TABLE public."stg_Devices2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";

END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_Devices2"(boolean)
    OWNER TO geotabadapter_client;

GRANT EXECUTE ON FUNCTION public."spMerge_stg_Devices2"(boolean) TO geotabadapter_client;

REVOKE ALL ON FUNCTION public."spMerge_stg_Devices2"(boolean) FROM PUBLIC;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create DVIRLogs2 table:
CREATE TABLE public."DVIRLogs2" (
    "id" uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "AuthorityAddress" character varying(255),
    "AuthorityName" character varying(255),
    "CertifiedByUserId" bigint,
    "CertifiedDate" timestamp without time zone,
    "CertifyRemark" text,
    "DateTime" timestamp without time zone NOT NULL,
    "DeviceId" bigint NOT NULL,
    "DriverId" bigint,
    "DriverRemark" text,
    "DurationTicks" bigint,
    "EngineHours" real,
    "IsSafeToOperate" boolean,
    "LoadHeight" real,
    "LoadWidth" real,
    "LocationLatitude" double precision,
    "LocationLongitude" double precision,
    "LogType" character varying(50),
    "Odometer" double precision,
    "RepairDate" timestamp without time zone,
    "RepairedByUserId" bigint,
    "RepairRemark" text,
    "Version" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL,
    CONSTRAINT "PK_DVIRLogs2" PRIMARY KEY ("DateTime", "id")
) PARTITION BY RANGE ("DateTime");

ALTER TABLE IF EXISTS public."DVIRLogs2"
    OWNER TO geotabadapter_client;

CREATE INDEX "IX_DVIRLogs2_CertifiedByUserId" ON public."DVIRLogs2" ("CertifiedByUserId");

CREATE INDEX "IX_DVIRLogs2_DeviceId" ON public."DVIRLogs2" ("DeviceId");

CREATE INDEX "IX_DVIRLogs2_DriverId" ON public."DVIRLogs2" ("DriverId");

CREATE INDEX "IX_DVIRLogs2_RepairedByUserId" ON public."DVIRLogs2" ("RepairedByUserId");

CREATE INDEX "IX_DVIRLogs2_RecordLastChangedUtc" ON public."DVIRLogs2" ("RecordLastChangedUtc");

CREATE INDEX "IX_DVIRLogs2_DateTime_CertifiedByUser" ON public."DVIRLogs2" ("DateTime" ASC, "CertifiedByUserId" ASC);

CREATE INDEX "IX_DVIRLogs2_DateTime_Device" ON public."DVIRLogs2" ("DateTime" ASC, "DeviceId" ASC);

CREATE INDEX "IX_DVIRLogs2_DateTime_Driver" ON public."DVIRLogs2" ("DateTime" ASC, "DriverId" ASC);

CREATE INDEX "IX_DVIRLogs2_DateTime_RepairedByUser" ON public."DVIRLogs2" ("DateTime" ASC, "RepairedByUserId" ASC);

ALTER TABLE public."DVIRLogs2"
    ADD CONSTRAINT "FK_DVIRLogs2_Devices2" FOREIGN KEY ("DeviceId")
    REFERENCES public."Devices2" ("id");

ALTER TABLE public."DVIRLogs2"
    ADD CONSTRAINT "FK_DVIRLogs2_Users2_Driver" FOREIGN KEY ("DriverId")
    REFERENCES public."Users2" ("id");

ALTER TABLE public."DVIRLogs2"
    ADD CONSTRAINT "FK_DVIRLogs2_Users2_Certified" FOREIGN KEY ("CertifiedByUserId")
    REFERENCES public."Users2" ("id");

ALTER TABLE public."DVIRLogs2"
    ADD CONSTRAINT "FK_DVIRLogs2_Users2_Repaired" FOREIGN KEY ("RepairedByUserId")
    REFERENCES public."Users2" ("id");

GRANT ALL ON TABLE public."DVIRLogs2" TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create stg_DVIRLogs2 table:
CREATE TABLE public."stg_DVIRLogs2" (
    "id" uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "AuthorityAddress" character varying(255),
    "AuthorityName" character varying(255),
    "CertifiedByUserId" bigint,
    "CertifiedDate" timestamp without time zone,
    "CertifyRemark" text,
    "DateTime" timestamp without time zone NOT NULL,
    "DeviceId" bigint NOT NULL,
    "DriverId" bigint,
    "DriverRemark" text,
    "DurationTicks" bigint,
    "EngineHours" real,
    "IsSafeToOperate" boolean,
    "LoadHeight" real,
    "LoadWidth" real,
    "LocationLatitude" double precision,
    "LocationLongitude" double precision,
    "LogType" character varying(50),
    "Odometer" double precision,
    "RepairDate" timestamp without time zone,
    "RepairedByUserId" bigint,
    "RepairRemark" text,
    "Version" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);

ALTER TABLE IF EXISTS public."stg_DVIRLogs2"
    OWNER TO geotabadapter_client;

CREATE INDEX "IX_stg_DVIRLogs2_id_RecordLastChangedUtc" ON public."stg_DVIRLogs2" ("id" ASC, "RecordLastChangedUtc" ASC);

GRANT ALL ON TABLE public."stg_DVIRLogs2" TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create spMerge_stg_DVIRLogs2 function:
CREATE OR REPLACE FUNCTION public."spMerge_stg_DVIRLogs2"()
    RETURNS void
    LANGUAGE plpgsql
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DVIRLogs2 staging table to the DVIRLogs2 table and then 
--	 truncates the staging table. Handles changes to the DateTime (partitioning key) by 
--	 deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
-- ==========================================================================================
BEGIN
    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid PRIMARY KEY
    );	

    -- De-duplicate staging table by selecting the latest record per "id".
    -- Uses DISTINCT ON to keep only the latest record per "id" based.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_DVIRLogs2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");

    -- Identify records where DateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id")
    SELECT s."id"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."DVIRLogs2" d ON s."id" = d."id"
    WHERE s."DateTime" IS DISTINCT FROM d."DateTime";

    -- Delete the old versions of these records from the target table.
    DELETE FROM public."DVIRLogs2" AS d
    USING "TMP_MovedRecordIds" m
    WHERE d."id" = m."id";

    -- Perform upsert.
    -- Inserts new records AND records whose DateTime changed (deleted above).
    INSERT INTO public."DVIRLogs2" AS d (
        "id", 
		"GeotabId", 
		"AuthorityAddress", 
		"AuthorityName", 
		"CertifiedByUserId", 
		"CertifiedDate",
        "CertifyRemark", 
		"DateTime", 
		"DeviceId", 
		"DriverId", 
		"DriverRemark", 
		"DurationTicks",
        "EngineHours", 
		"IsSafeToOperate", 
		"LoadHeight", 
		"LoadWidth", 
		"LocationLatitude",
        "LocationLongitude", 
		"LogType", 
		"Odometer", 
		"RepairDate", 
		"RepairedByUserId",
        "RepairRemark", 
		"Version", 
		"RecordLastChangedUtc"
    )
    SELECT
        s."id", 
		s."GeotabId", 
		s."AuthorityAddress", 
		s."AuthorityName", 
		s."CertifiedByUserId", 
		s."CertifiedDate",
        s."CertifyRemark", 
		s."DateTime", 
		s."DeviceId", 
		s."DriverId", 
		s."DriverRemark", 
		s."DurationTicks",
        s."EngineHours", 
		s."IsSafeToOperate", 
		s."LoadHeight", 
		s."LoadWidth", 
		s."LocationLatitude",
        s."LocationLongitude", 
		s."LogType", 
		s."Odometer", 
		s."RepairDate", 
		s."RepairedByUserId",
        s."RepairRemark", 
		s."Version", 
		s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DateTime", "id") 
	DO UPDATE SET
		-- "id" and "DateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.		
        "GeotabId" = EXCLUDED."GeotabId",
        "AuthorityAddress" = EXCLUDED."AuthorityAddress",
        "AuthorityName" = EXCLUDED."AuthorityName",
        "CertifiedByUserId" = EXCLUDED."CertifiedByUserId",
        "CertifiedDate" = EXCLUDED."CertifiedDate",
        "CertifyRemark" = EXCLUDED."CertifyRemark",
        "DeviceId" = EXCLUDED."DeviceId",
        "DriverId" = EXCLUDED."DriverId",
        "DriverRemark" = EXCLUDED."DriverRemark",
        "DurationTicks" = EXCLUDED."DurationTicks",
        "EngineHours" = EXCLUDED."EngineHours",
        "IsSafeToOperate" = EXCLUDED."IsSafeToOperate",
        "LoadHeight" = EXCLUDED."LoadHeight",
        "LoadWidth" = EXCLUDED."LoadWidth",
        "LocationLatitude" = EXCLUDED."LocationLatitude",
        "LocationLongitude" = EXCLUDED."LocationLongitude",
        "LogType" = EXCLUDED."LogType",
        "Odometer" = EXCLUDED."Odometer",
        "RepairDate" = EXCLUDED."RepairDate",
        "RepairedByUserId" = EXCLUDED."RepairedByUserId",
        "RepairRemark" = EXCLUDED."RepairRemark",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
        d."AuthorityAddress" IS DISTINCT FROM EXCLUDED."AuthorityAddress" OR
        d."AuthorityName" IS DISTINCT FROM EXCLUDED."AuthorityName" OR
        d."CertifiedByUserId" IS DISTINCT FROM EXCLUDED."CertifiedByUserId" OR
        d."CertifiedDate" IS DISTINCT FROM EXCLUDED."CertifiedDate" OR
        d."CertifyRemark" IS DISTINCT FROM EXCLUDED."CertifyRemark" OR
        d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId" OR
        d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId" OR
        d."DriverRemark" IS DISTINCT FROM EXCLUDED."DriverRemark" OR
        d."DurationTicks" IS DISTINCT FROM EXCLUDED."DurationTicks" OR
        d."EngineHours" IS DISTINCT FROM EXCLUDED."EngineHours" OR
        d."IsSafeToOperate" IS DISTINCT FROM EXCLUDED."IsSafeToOperate" OR
        d."LoadHeight" IS DISTINCT FROM EXCLUDED."LoadHeight" OR
        d."LoadWidth" IS DISTINCT FROM EXCLUDED."LoadWidth" OR
        d."LocationLatitude" IS DISTINCT FROM EXCLUDED."LocationLatitude" OR
        d."LocationLongitude" IS DISTINCT FROM EXCLUDED."LocationLongitude" OR
        d."LogType" IS DISTINCT FROM EXCLUDED."LogType" OR
        d."Odometer" IS DISTINCT FROM EXCLUDED."Odometer" OR
        d."RepairDate" IS DISTINCT FROM EXCLUDED."RepairDate" OR
        d."RepairedByUserId" IS DISTINCT FROM EXCLUDED."RepairedByUserId" OR
        d."RepairRemark" IS DISTINCT FROM EXCLUDED."RepairRemark" OR
        d."Version" IS DISTINCT FROM EXCLUDED."Version";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_DVIRLogs2";

    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

EXCEPTION
	WHEN OTHERS THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
		DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
		
		-- Re-raise the original error to be caught by the calling application, if necessary.
		RAISE; 
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_DVIRLogs2"()
    OWNER TO geotabadapter_client;

GRANT EXECUTE ON FUNCTION public."spMerge_stg_DVIRLogs2"() TO geotabadapter_client;

REVOKE ALL ON FUNCTION public."spMerge_stg_DVIRLogs2"() FROM PUBLIC;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create DefectSeverities2 table:
CREATE TABLE public."DefectSeverities2" (
    "id" smallint NOT NULL,
    "Name" character varying(50) NOT NULL,
    CONSTRAINT "PK_DefectSeverities2" PRIMARY KEY ("id"),
    CONSTRAINT "UK_DefectSeverities2_Name" UNIQUE ("Name")
);

INSERT INTO public."DefectSeverities2" ("id", "Name") VALUES
(-1, 'Unregulated'),
(0, 'Normal'),
(1, 'Critical');


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create RepairStatuses2 table:
CREATE TABLE public."RepairStatuses2" (
    "id" smallint NOT NULL,
    "Name" character varying(50) NOT NULL,
    CONSTRAINT "PK_RepairStatuses2" PRIMARY KEY ("id"),
    CONSTRAINT "UK_RepairStatuses2_Name" UNIQUE ("Name")
);

INSERT INTO public."RepairStatuses2" ("id", "Name") VALUES
(0, 'NotRepaired'),
(1, 'Repaired'),
(2, 'NotNecessary');


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create DVIRDefects2 table:
CREATE TABLE public."DVIRDefects2" (
    "id" uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "DVIRLogId" uuid NOT NULL,
    "DVIRLogDateTime" timestamp without time zone NOT NULL,
    "DefectListAssetType" character varying(50),
    "DefectListId" character varying(50),
    "DefectListName" character varying(255),
    "PartId" character varying(50),
    "PartName" character varying(255),
    "DefectId" character varying(50),
    "DefectName" character varying(255),
    "DefectSeverityId" smallint,
    "RepairDateTime" timestamp without time zone,
    "RepairStatusId" smallint,
    "RepairUserId" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL,
    CONSTRAINT "PK_DVIRDefects2" PRIMARY KEY ("DVIRLogDateTime", "id")
) PARTITION BY RANGE ("DVIRLogDateTime");

CREATE INDEX "IX_DVIRDefects2_DVIRLogId" ON public."DVIRDefects2" ("DVIRLogId");

CREATE INDEX "IX_DVIRDefects2_DefectSeverityId" ON public."DVIRDefects2" ("DefectSeverityId");

CREATE INDEX "IX_DVIRDefects2_RepairStatusId" ON public."DVIRDefects2" ("RepairStatusId");

CREATE INDEX "IX_DVIRDefects2_RepairUserId" ON public."DVIRDefects2" ("RepairUserId");

CREATE INDEX "IX_DVIRDefects2_RecordLastChangedUtc" ON public."DVIRDefects2" ("RecordLastChangedUtc");

ALTER TABLE public."DVIRDefects2"
    ADD CONSTRAINT "FK_DVIRDefects2_DVIRLogs2" FOREIGN KEY ("DVIRLogDateTime", "DVIRLogId")
    REFERENCES public."DVIRLogs2" ("DateTime", "id");

ALTER TABLE public."DVIRDefects2"
    ADD CONSTRAINT "FK_DVIRDefects2_DefectSeverities2" FOREIGN KEY ("DefectSeverityId")
    REFERENCES public."DefectSeverities2" ("id");

ALTER TABLE public."DVIRDefects2"
    ADD CONSTRAINT "FK_DVIRDefects2_RepairStatuses2" FOREIGN KEY ("RepairStatusId")
    REFERENCES public."RepairStatuses2" ("id");

ALTER TABLE public."DVIRDefects2"
    ADD CONSTRAINT "FK_DVIRDefects2_Users2" FOREIGN KEY ("RepairUserId")
    REFERENCES public."Users2" ("id");

GRANT ALL ON TABLE public."DVIRDefects2" TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create stg_DVIRDefects2 table:
CREATE TABLE public."stg_DVIRDefects2" (
    "id" uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "DVIRLogId" uuid NOT NULL,
    "DVIRLogDateTime" timestamp without time zone NOT NULL,
    "DefectListAssetType" character varying(50),
    "DefectListId" character varying(50),
    "DefectListName" character varying(255),
    "PartId" character varying(50),
    "PartName" character varying(255),
    "DefectId" character varying(50),
    "DefectName" character varying(255),
    "DefectSeverityId" smallint,
    "RepairDateTime" timestamp without time zone,
    "RepairStatusId" smallint,
    "RepairUserId" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);

CREATE INDEX "IX_stg_DVIRDefects2_id_RecordLastChangedUtc" ON public."stg_DVIRDefects2" ("id" ASC, "RecordLastChangedUtc" ASC);

GRANT ALL ON TABLE public."stg_DVIRDefects2" TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create spMerge_stg_DVIRDefects2 function:
CREATE OR REPLACE FUNCTION public."spMerge_stg_DVIRDefects2"()
    RETURNS void
    LANGUAGE plpgsql
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DVIRDefects2 staging table to the DVIRDefects2
--   table and then truncates the staging table. Handles changes to the DVIRLogDateTime
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
-- ==========================================================================================
BEGIN
    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid PRIMARY KEY
    );	

    -- De-duplicate staging table by selecting the latest record per "id".
    -- Uses DISTINCT ON to keep only the latest record per "id" based.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_DVIRDefects2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");

    -- Identify records where DVIRLogDateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id")
    SELECT s."id"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."DVIRDefects2" d ON s."id" = d."id"
    WHERE s."DVIRLogDateTime" IS DISTINCT FROM d."DVIRLogDateTime";

    -- Delete the old versions of these records from the target table.
    DELETE FROM public."DVIRDefects2" AS d
    USING "TMP_MovedRecordIds" m
    WHERE d."id" = m."id";

    -- Perform upsert.
    -- Inserts new records AND records whose DVIRLogDateTime changed (deleted above).
    INSERT INTO public."DVIRDefects2" AS d (
        "id", 
		"GeotabId", 
		"DVIRLogId", 
		"DVIRLogDateTime", 
		"DefectListAssetType",
        "DefectListId", 
		"DefectListName", 
		"PartId", 
		"PartName", 
		"DefectId", 
		"DefectName",
        "DefectSeverityId", 
		"RepairDateTime", 
		"RepairStatusId", 
		"RepairUserId",
        "RecordLastChangedUtc"
    )
    SELECT
        s."id", 
		s."GeotabId", 
		s."DVIRLogId", 
		s."DVIRLogDateTime", 
		s."DefectListAssetType",
        s."DefectListId", 
		s."DefectListName", 
		s."PartId", 
		s."PartName", 
		s."DefectId", 
		s."DefectName",
        s."DefectSeverityId", 
		s."RepairDateTime", 
		s."RepairStatusId", 
		s."RepairUserId",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DVIRLogDateTime", "id")
    DO UPDATE SET
		-- "id" and "DVIRLogDateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DVIRLogDateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.		
        "GeotabId" = EXCLUDED."GeotabId",
        "DVIRLogId" = EXCLUDED."DVIRLogId",
        "DefectListAssetType" = EXCLUDED."DefectListAssetType",
        "DefectListId" = EXCLUDED."DefectListId",
        "DefectListName" = EXCLUDED."DefectListName",
        "PartId" = EXCLUDED."PartId",
        "PartName" = EXCLUDED."PartName",
        "DefectId" = EXCLUDED."DefectId",
        "DefectName" = EXCLUDED."DefectName",
        "DefectSeverityId" = EXCLUDED."DefectSeverityId",
        "RepairDateTime" = EXCLUDED."RepairDateTime",
        "RepairStatusId" = EXCLUDED."RepairStatusId",
        "RepairUserId" = EXCLUDED."RepairUserId",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
        d."DVIRLogId" IS DISTINCT FROM EXCLUDED."DVIRLogId" OR
        d."DefectListAssetType" IS DISTINCT FROM EXCLUDED."DefectListAssetType" OR
        d."DefectListId" IS DISTINCT FROM EXCLUDED."DefectListId" OR
        d."DefectListName" IS DISTINCT FROM EXCLUDED."DefectListName" OR
        d."PartId" IS DISTINCT FROM EXCLUDED."PartId" OR
        d."PartName" IS DISTINCT FROM EXCLUDED."PartName" OR
        d."DefectId" IS DISTINCT FROM EXCLUDED."DefectId" OR
        d."DefectName" IS DISTINCT FROM EXCLUDED."DefectName" OR
        d."DefectSeverityId" IS DISTINCT FROM EXCLUDED."DefectSeverityId" OR
        d."RepairDateTime" IS DISTINCT FROM EXCLUDED."RepairDateTime" OR
        d."RepairStatusId" IS DISTINCT FROM EXCLUDED."RepairStatusId" OR
        d."RepairUserId" IS DISTINCT FROM EXCLUDED."RepairUserId";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_DVIRDefects2";

    -- Clean up temporary tables.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

EXCEPTION
    WHEN OTHERS THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
		DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
		
		-- Re-raise the original error to be caught by the calling application, if necessary.
		RAISE; 
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_DVIRDefects2"()
    OWNER TO geotabadapter_client;

GRANT EXECUTE ON FUNCTION public."spMerge_stg_DVIRDefects2"() TO geotabadapter_client;

REVOKE ALL ON FUNCTION public."spMerge_stg_DVIRDefects2"() FROM PUBLIC;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create DVIRDefectRemarks2 table:
CREATE TABLE public."DVIRDefectRemarks2"(
	"id" uuid NOT NULL,
	"GeotabId" character varying(50) NOT NULL,
	"DVIRDefectId" uuid NOT NULL,
	"DVIRLogDateTime" timestamp without time zone NOT NULL,
	"DateTime" timestamp without time zone NOT NULL,
	"Remark" text,
	"RemarkUserId" bigint,
	"RecordLastChangedUtc" timestamp without time zone NOT NULL,
    CONSTRAINT "PK_DVIRDefectRemarks2" PRIMARY KEY ("DVIRLogDateTime", "id")
) PARTITION BY RANGE ("DVIRLogDateTime");

CREATE INDEX "IX_DVIRDefectRemarks2_DVIRDefectId" ON public."DVIRDefectRemarks2" ("DVIRDefectId");

CREATE INDEX "IX_DVIRDefectRemarks2_RemarkUserId" ON public."DVIRDefectRemarks2" ("RemarkUserId");

CREATE INDEX "IX_DVIRDefectRemarks2_RecordLastChangedUtc" ON public."DVIRDefectRemarks2" ("RecordLastChangedUtc");

ALTER TABLE public."DVIRDefectRemarks2"
    ADD CONSTRAINT "FK_DVIRDefectRemarks2_DVIRDefects2" FOREIGN KEY ("DVIRLogDateTime", "DVIRDefectId")
    REFERENCES public."DVIRDefects2" ("DVIRLogDateTime", "id");

ALTER TABLE public."DVIRDefectRemarks2"
    ADD CONSTRAINT "FK_DVIRDefectRemarks2_Users2" FOREIGN KEY ("RemarkUserId")
    REFERENCES public."Users2" ("id");

GRANT ALL ON TABLE public."DVIRDefectRemarks2" TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create stg_DVIRDefectRemarks2 table:
CREATE TABLE public."stg_DVIRDefectRemarks2"(
	"id" uuid NOT NULL,
	"GeotabId" character varying(50) NOT NULL,
	"DVIRDefectId" uuid NOT NULL,
	"DVIRLogDateTime" timestamp without time zone NOT NULL,
	"DateTime" timestamp without time zone NOT NULL,
	"Remark" text,
	"RemarkUserId" bigint,
	"RecordLastChangedUtc" timestamp without time zone NOT NULL
);

CREATE INDEX "IX_stg_DVIRDefectRemarks2_id_RecordLastChangedUtc" ON public."stg_DVIRDefectRemarks2" ("id" ASC, "RecordLastChangedUtc" ASC);

GRANT ALL ON TABLE public."stg_DVIRDefectRemarks2" TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create spMerge_stg_DVIRDefectRemarks2 function:
CREATE OR REPLACE FUNCTION public."spMerge_stg_DVIRDefectRemarks2"()
    RETURNS void
    LANGUAGE plpgsql
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DVIRDefectRemarks2 staging table to the DVIRDefectRemarks2 
--   table and then truncates the staging table. Handles changes to the DVIRLogDateTime 
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless keys_DVIRDefectRemarks2 is being maintained.
    PERFORM public."fnKeys_AssertMaintained"('DVIRDefectRemarks2');

    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "DVIRLogDateTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "DVIRLogDateTime")
    );	

    -- De-duplicate staging table by selecting the latest record per "id".
    -- Uses DISTINCT ON to keep only the latest record per "id" based.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_DVIRDefectRemarks2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    ANALYZE "TMP_DeduplicatedStaging";

    -- Identify records where DVIRLogDateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "DVIRLogDateTime")
    SELECT s."id", k."DVIRLogDateTime"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."keys_DVIRDefectRemarks2" k ON k."id" = s."id"
    WHERE s."DVIRLogDateTime" IS DISTINCT FROM k."DVIRLogDateTime";

    -- Delete the old versions of these records from the target table, only when records moved: a DELETE ... USING
    -- plans, and so locks, every partition of the table and its indexes, even when the list is empty.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";
        DELETE FROM public."DVIRDefectRemarks2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."DVIRLogDateTime" = m."DVIRLogDateTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- Inserts new records AND records whose DVIRLogDateTime changed (deleted above).
    INSERT INTO public."DVIRDefectRemarks2" AS d (
        "id", 
		"GeotabId", 
		"DVIRDefectId", 
		"DVIRLogDateTime", 
		"DateTime",
        "Remark", 
		"RemarkUserId", 
		"RecordLastChangedUtc"
    )
    SELECT
        s."id", 
		s."GeotabId", 
		s."DVIRDefectId", 
		s."DVIRLogDateTime", 
		s."DateTime",
        s."Remark", 
		s."RemarkUserId", 
		s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DVIRLogDateTime", "id")
    DO UPDATE SET
		-- "id" and "DVIRLogDateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DVIRLogDateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.		
        "GeotabId" = EXCLUDED."GeotabId",
        "DVIRDefectId" = EXCLUDED."DVIRDefectId",
        "DateTime" = EXCLUDED."DateTime",
        "Remark" = EXCLUDED."Remark",
        "RemarkUserId" = EXCLUDED."RemarkUserId",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
        d."DVIRDefectId" IS DISTINCT FROM EXCLUDED."DVIRDefectId" OR
        d."DateTime" IS DISTINCT FROM EXCLUDED."DateTime" OR
        d."Remark" IS DISTINCT FROM EXCLUDED."Remark" OR
        d."RemarkUserId" IS DISTINCT FROM EXCLUDED."RemarkUserId";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_DVIRDefectRemarks2";

    -- Clean up temporary tables.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

EXCEPTION
    WHEN OTHERS THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
		DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
		
		-- Re-raise the original error to be caught by the calling application, if necessary.
		RAISE; 
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_DVIRDefectRemarks2"()
    OWNER TO geotabadapter_client;

GRANT EXECUTE ON FUNCTION public."spMerge_stg_DVIRDefectRemarks2"() TO geotabadapter_client;

REVOKE ALL ON FUNCTION public."spMerge_stg_DVIRDefectRemarks2"() FROM PUBLIC;
/*** [END] Version 3.8.0.0 Updates ***/



/*** [START] Version 3.9.0.0 Updates ***/
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create DutyStatusAvailabilities2 table:
CREATE TABLE public."DutyStatusAvailabilities2" (
    "id" bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "DriverId" bigint NOT NULL,
    "CycleAvailabilities" text,
    "CycleDrivingTicks" bigint,
    "CycleTicks" bigint,
    "CycleRestTicks" bigint,
    "DrivingBreakDurationTicks" bigint,
    "DrivingTicks" bigint,
    "DutyTicks" bigint,
    "DutySinceCycleRestTicks" bigint,
    "Is16HourExemptionAvailable" boolean,
    "IsAdverseDrivingApplied" boolean,
    "IsAdverseDrivingExemptionAvailable" boolean,
    "IsOffDutyDeferralExemptionAvailable" boolean,
    "IsRailroadExemptionAvailable" boolean,
    "Recap" text,
    "RestTicks" bigint,
    "WorkdayTicks" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL,
    CONSTRAINT "PK_DutyStatusAvailabilities2" PRIMARY KEY ("id")
);

ALTER TABLE IF EXISTS public."DutyStatusAvailabilities2"
    OWNER to geotabadapter_client;

CREATE INDEX "IX_DutyStatusAvailabilities2_DriverId" ON public."DutyStatusAvailabilities2" ("DriverId");

ALTER TABLE public."DutyStatusAvailabilities2"
	ADD CONSTRAINT "FK_DutyStatusAvailabilities2_Users2" FOREIGN KEY ("DriverId")
	REFERENCES public."Users2" (id);

GRANT ALL ON TABLE public."DutyStatusAvailabilities2" TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create stg_DutyStatusAvailabilities2 table:
CREATE TABLE public."stg_DutyStatusAvailabilities2" (
    "id" bigint NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "DriverId" bigint NOT NULL,
    "CycleAvailabilities" text,
    "CycleDrivingTicks" bigint,
    "CycleTicks" bigint,
    "CycleRestTicks" bigint,
    "DrivingBreakDurationTicks" bigint,
    "DrivingTicks" bigint,
    "DutyTicks" bigint,
    "DutySinceCycleRestTicks" bigint,
    "Is16HourExemptionAvailable" boolean,
    "IsAdverseDrivingApplied" boolean,
    "IsAdverseDrivingExemptionAvailable" boolean,
    "IsOffDutyDeferralExemptionAvailable" boolean,
    "IsRailroadExemptionAvailable" boolean,
    "Recap" text,
    "RestTicks" bigint,
    "WorkdayTicks" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);

ALTER TABLE IF EXISTS public."stg_DutyStatusAvailabilities2"
    OWNER to geotabadapter_client;

CREATE INDEX "IX_stg_DutyStatusAvailabilities2_id_RecordLastChangedUtc" ON public."stg_DutyStatusAvailabilities2" ("id" ASC, "RecordLastChangedUtc" ASC);

GRANT ALL ON TABLE public."stg_DutyStatusAvailabilities2" TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create spMerge_stg_DutyStatusAvailabilities2 function:
CREATE OR REPLACE FUNCTION public."spMerge_stg_DutyStatusAvailabilities2"()
    RETURNS void
    LANGUAGE plpgsql
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DutyStatusAvailabilities2 staging table to the
--   DutyStatusAvailabilities2 table and then truncates the staging table.
--
-- Notes:
--   - No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per "id".
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_DutyStatusAvailabilities2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");

    -- Perform upsert.
    INSERT INTO public."DutyStatusAvailabilities2" AS d (
        "id", "GeotabId", "DriverId", "CycleAvailabilities", "CycleDrivingTicks",
        "CycleTicks", "CycleRestTicks", "DrivingBreakDurationTicks", "DrivingTicks",
        "DutyTicks", "DutySinceCycleRestTicks", "Is16HourExemptionAvailable",
        "IsAdverseDrivingApplied", "IsAdverseDrivingExemptionAvailable",
        "IsOffDutyDeferralExemptionAvailable", "IsRailroadExemptionAvailable",
        "Recap", "RestTicks", "WorkdayTicks", "RecordLastChangedUtc"
    )
    SELECT
        s."id", s."GeotabId", s."DriverId", s."CycleAvailabilities", s."CycleDrivingTicks",
        s."CycleTicks", s."CycleRestTicks", s."DrivingBreakDurationTicks", s."DrivingTicks",
        s."DutyTicks", s."DutySinceCycleRestTicks", s."Is16HourExemptionAvailable",
        s."IsAdverseDrivingApplied", s."IsAdverseDrivingExemptionAvailable",
        s."IsOffDutyDeferralExemptionAvailable", s."IsRailroadExemptionAvailable",
        s."Recap", s."RestTicks", s."WorkdayTicks", s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("id")
    DO UPDATE SET
		-- "id" excluded since it is subject of ON CONFLICT.
        "GeotabId" = EXCLUDED."GeotabId",
        "DriverId" = EXCLUDED."DriverId",
        "CycleAvailabilities" = EXCLUDED."CycleAvailabilities",
        "CycleDrivingTicks" = EXCLUDED."CycleDrivingTicks",
        "CycleTicks" = EXCLUDED."CycleTicks",
        "CycleRestTicks" = EXCLUDED."CycleRestTicks",
        "DrivingBreakDurationTicks" = EXCLUDED."DrivingBreakDurationTicks",
        "DrivingTicks" = EXCLUDED."DrivingTicks",
        "DutyTicks" = EXCLUDED."DutyTicks",
        "DutySinceCycleRestTicks" = EXCLUDED."DutySinceCycleRestTicks",
        "Is16HourExemptionAvailable" = EXCLUDED."Is16HourExemptionAvailable",
        "IsAdverseDrivingApplied" = EXCLUDED."IsAdverseDrivingApplied",
        "IsAdverseDrivingExemptionAvailable" = EXCLUDED."IsAdverseDrivingExemptionAvailable",
        "IsOffDutyDeferralExemptionAvailable" = EXCLUDED."IsOffDutyDeferralExemptionAvailable",
        "IsRailroadExemptionAvailable" = EXCLUDED."IsRailroadExemptionAvailable",
        "Recap" = EXCLUDED."Recap",
        "RestTicks" = EXCLUDED."RestTicks",
        "WorkdayTicks" = EXCLUDED."WorkdayTicks",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
        d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId" OR
        d."CycleAvailabilities" IS DISTINCT FROM EXCLUDED."CycleAvailabilities" OR
        d."CycleDrivingTicks" IS DISTINCT FROM EXCLUDED."CycleDrivingTicks" OR
        d."CycleTicks" IS DISTINCT FROM EXCLUDED."CycleTicks" OR
        d."CycleRestTicks" IS DISTINCT FROM EXCLUDED."CycleRestTicks" OR
        d."DrivingBreakDurationTicks" IS DISTINCT FROM EXCLUDED."DrivingBreakDurationTicks" OR
        d."DrivingTicks" IS DISTINCT FROM EXCLUDED."DrivingTicks" OR
        d."DutyTicks" IS DISTINCT FROM EXCLUDED."DutyTicks" OR
        d."DutySinceCycleRestTicks" IS DISTINCT FROM EXCLUDED."DutySinceCycleRestTicks" OR
        d."Is16HourExemptionAvailable" IS DISTINCT FROM EXCLUDED."Is16HourExemptionAvailable" OR
        d."IsAdverseDrivingApplied" IS DISTINCT FROM EXCLUDED."IsAdverseDrivingApplied" OR
        d."IsAdverseDrivingExemptionAvailable" IS DISTINCT FROM EXCLUDED."IsAdverseDrivingExemptionAvailable" OR
        d."IsOffDutyDeferralExemptionAvailable" IS DISTINCT FROM EXCLUDED."IsOffDutyDeferralExemptionAvailable" OR
        d."IsRailroadExemptionAvailable" IS DISTINCT FROM EXCLUDED."IsRailroadExemptionAvailable" OR
        d."Recap" IS DISTINCT FROM EXCLUDED."Recap" OR
        d."RestTicks" IS DISTINCT FROM EXCLUDED."RestTicks" OR
        d."WorkdayTicks" IS DISTINCT FROM EXCLUDED."WorkdayTicks";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_DutyStatusAvailabilities2";

    -- Clean up temporary table.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

EXCEPTION
    WHEN OTHERS THEN
        -- Ensure temporary table cleanup on error.
        DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
        
        -- Re-raise the original error to be caught by the calling application, if necessary.
        RAISE;
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_DutyStatusAvailabilities2"()
    OWNER TO geotabadapter_client;

GRANT EXECUTE ON FUNCTION public."spMerge_stg_DutyStatusAvailabilities2"() TO geotabadapter_client;

REVOKE ALL ON FUNCTION public."spMerge_stg_DutyStatusAvailabilities2"() FROM PUBLIC;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Adjust length of DiagnosticName column in stg_Diagnostics2 and Diagnostics2 tables:
ALTER TABLE public."stg_Diagnostics2"
ALTER COLUMN "DiagnosticName" TYPE TEXT,
ALTER COLUMN "DiagnosticName" SET NOT NULL;
ALTER TABLE public."Diagnostics2"
ALTER COLUMN "DiagnosticName" TYPE TEXT,
ALTER COLUMN "DiagnosticName" SET NOT NULL;
/*** [END] Version 3.9.0.0 Updates ***/



/*** [START] Version 3.10.0.0 Updates ***/
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Add columns for new properties to FaultData2 table:
ALTER TABLE public."FaultData2"
ADD COLUMN "EffectOnComponent" TEXT;

ALTER TABLE public."FaultData2"
ADD COLUMN "FaultDescription" TEXT;

ALTER TABLE public."FaultData2"
ADD COLUMN "FlashCodeId" character varying(255);

ALTER TABLE public."FaultData2"
ADD COLUMN "FlashCodeName" character varying(255);

ALTER TABLE public."FaultData2"
ADD COLUMN "Recommendation" TEXT;

ALTER TABLE public."FaultData2"
ADD COLUMN "RiskOfBreakdown" double precision;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create FuelAndEnergyUsed2 table:
CREATE TABLE public."FuelAndEnergyUsed2"(
	"id" uuid NOT NULL,
	"GeotabId" character varying(50) NOT NULL,
	"DateTime" timestamp without time zone NOT NULL,
	"DeviceId" bigint NOT NULL,
	"TotalEnergyUsedKwh" double precision NULL,
	"TotalFuelUsed" double precision NULL,
	"TotalIdlingEnergyUsedKwh" double precision NULL,
	"TotalIdlingFuelUsedL" double precision NULL,
	"Version" bigint NULL,
	"RecordLastChangedUtc" timestamp without time zone NOT NULL,
    CONSTRAINT "PK_FuelAndEnergyUsed2" PRIMARY KEY ("DateTime", "id")
) PARTITION BY RANGE ("DateTime");

ALTER TABLE IF EXISTS public."FuelAndEnergyUsed2"
    OWNER to geotabadapter_client;

CREATE INDEX "IX_FuelAndEnergyUsed2_DeviceId" ON public."FuelAndEnergyUsed2" ("DeviceId");

CREATE INDEX "IX_FuelAndEnergyUsed2_RecordLastChangedUtc" ON public."FuelAndEnergyUsed2" ("RecordLastChangedUtc");

CREATE INDEX "IX_FuelAndEnergyUsed2_DateTime_Device" ON public."FuelAndEnergyUsed2" ("DateTime" ASC, "DeviceId" ASC);

ALTER TABLE public."FuelAndEnergyUsed2"
    ADD CONSTRAINT "FK_FuelAndEnergyUsed2_Devices2" FOREIGN KEY ("DeviceId")
    REFERENCES public."Devices2" ("id");
	
GRANT ALL ON TABLE public."FuelAndEnergyUsed2" TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create stg_FuelAndEnergyUsed2 table:
CREATE TABLE public."stg_FuelAndEnergyUsed2"(
	"id" uuid NOT NULL,
	"GeotabId" character varying(50) NOT NULL,
	"DateTime" timestamp without time zone NOT NULL,
	"DeviceId" bigint NOT NULL,
	"TotalEnergyUsedKwh" double precision NULL,
	"TotalFuelUsed" double precision NULL,
	"TotalIdlingEnergyUsedKwh" double precision NULL,
	"TotalIdlingFuelUsedL" double precision NULL,
	"Version" bigint NULL,
	"RecordLastChangedUtc" timestamp without time zone NOT NULL
);

ALTER TABLE IF EXISTS public."stg_FuelAndEnergyUsed2"
    OWNER to geotabadapter_client;

CREATE INDEX "IX_stg_FuelAndEnergyUsed2_id_RecordLastChangedUtc" ON public."stg_FuelAndEnergyUsed2" ("id" ASC, "RecordLastChangedUtc" ASC);

GRANT ALL ON TABLE public."stg_FuelAndEnergyUsed2" TO geotabadapter_client;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create spMerge_stg_FuelAndEnergyUsed2 function:
CREATE OR REPLACE FUNCTION public."spMerge_stg_FuelAndEnergyUsed2"()
    RETURNS void
    LANGUAGE plpgsql
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_FuelAndEnergyUsed2 staging table to the FuelAndEnergyUsed2
--   table and then truncates the staging table. Handles changes to the DateTime
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless keys_FuelAndEnergyUsed2 is being maintained.
    PERFORM public."fnKeys_AssertMaintained"('FuelAndEnergyUsed2');

    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "DateTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "DateTime")
    );

    -- De-duplicate staging table by selecting the latest record per "id".
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_FuelAndEnergyUsed2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    ANALYZE "TMP_DeduplicatedStaging";

    -- Identify records where DateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "DateTime")
    SELECT s."id", k."DateTime"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."keys_FuelAndEnergyUsed2" k ON k."id" = s."id"
    WHERE s."DateTime" IS DISTINCT FROM k."DateTime";

    -- Delete the old versions of these records from the target table, only when records moved: a DELETE ... USING
    -- plans, and so locks, every partition of the table and its indexes, even when the list is empty.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";
        DELETE FROM public."FuelAndEnergyUsed2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."DateTime" = m."DateTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- Inserts new records AND records whose DateTime changed (deleted above).
    INSERT INTO public."FuelAndEnergyUsed2" AS d 
	(
        "id", 
		"GeotabId", 
		"DateTime", 
		"DeviceId", 
		"TotalEnergyUsedKwh", 
		"TotalFuelUsed",
        "TotalIdlingEnergyUsedKwh", 
		"TotalIdlingFuelUsedL", 
		"Version", 
		"RecordLastChangedUtc"
    )
    SELECT
        s."id", 
		s."GeotabId", 
		s."DateTime", 
		s."DeviceId", 
		s."TotalEnergyUsedKwh", 
		s."TotalFuelUsed",
        s."TotalIdlingEnergyUsedKwh", 
		s."TotalIdlingFuelUsedL", 
		s."Version", 
		s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DateTime", "id")
    DO UPDATE SET
		-- "id" and "DateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.		
        "GeotabId" = EXCLUDED."GeotabId",
        "DeviceId" = EXCLUDED."DeviceId",
        "TotalEnergyUsedKwh" = EXCLUDED."TotalEnergyUsedKwh",
        "TotalFuelUsed" = EXCLUDED."TotalFuelUsed",
        "TotalIdlingEnergyUsedKwh" = EXCLUDED."TotalIdlingEnergyUsedKwh",
        "TotalIdlingFuelUsedL" = EXCLUDED."TotalIdlingFuelUsedL",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc" -- Always update the timestamp
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
        d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId" OR
        d."TotalEnergyUsedKwh" IS DISTINCT FROM EXCLUDED."TotalEnergyUsedKwh" OR
        d."TotalFuelUsed" IS DISTINCT FROM EXCLUDED."TotalFuelUsed" OR
        d."TotalIdlingEnergyUsedKwh" IS DISTINCT FROM EXCLUDED."TotalIdlingEnergyUsedKwh" OR
        d."TotalIdlingFuelUsedL" IS DISTINCT FROM EXCLUDED."TotalIdlingFuelUsedL" OR
        d."Version" IS DISTINCT FROM EXCLUDED."Version";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_FuelAndEnergyUsed2";

    -- Clean up temporary tables.
	DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

EXCEPTION
    WHEN OTHERS THEN
        -- Ensure temporary tables are cleaned up on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
        DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
        
        -- Re-raise the original error to be caught by the calling application.
        RAISE;
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_FuelAndEnergyUsed2"()
    OWNER TO geotabadapter_client;

GRANT EXECUTE ON FUNCTION public."spMerge_stg_FuelAndEnergyUsed2"() TO geotabadapter_client;

REVOKE ALL ON FUNCTION public."spMerge_stg_FuelAndEnergyUsed2"() FROM PUBLIC;
/*** [END] Version 3.10.0.0 Updates ***/



/*** [START] Version 3.11.0.0 Updates ***/
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_DVIRDefects2 function:
CREATE OR REPLACE FUNCTION public."spMerge_stg_DVIRDefects2"(
	)
    RETURNS void
    LANGUAGE 'plpgsql'
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DVIRDefects2 staging table to the DVIRDefects2
--   table and then truncates the staging table. Handles changes to the DVIRLogDateTime
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
--   - Handles moving child (DVIRDefectRemarks2) records as well to prevent foreign key violations.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless the keys of DVIRDefects2 and DVIRDefectRemarks2 are being
    -- maintained: this merge writes both tables.
    PERFORM public."fnKeys_AssertMaintained"('DVIRDefects2');
    PERFORM public."fnKeys_AssertMaintained"('DVIRDefectRemarks2');

    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "DVIRLogDateTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "DVIRLogDateTime")
    );	

    -- De-duplicate staging table by selecting the latest record per "id".
    -- Uses DISTINCT ON to keep only the latest record per "id" based.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_DVIRDefects2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    ANALYZE "TMP_DeduplicatedStaging";

    -- Identify records where DVIRLogDateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "DVIRLogDateTime")
    SELECT s."id", k."DVIRLogDateTime"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."keys_DVIRDefects2" k ON k."id" = s."id"
    WHERE s."DVIRLogDateTime" IS DISTINCT FROM k."DVIRLogDateTime";

    -- The DVIRDefectRemarks2 records that are children of DVIRDefects2 records that are moving are saved in this
    -- temporary table, empty unless a record moves.
    DROP TABLE IF EXISTS "TMP_DVIRDefectRemarks2ToReattach";
    CREATE TEMP TABLE "TMP_DVIRDefectRemarks2ToReattach" (LIKE public."DVIRDefectRemarks2");

    -- Only when records moved: reading or deleting from these partitioned tables by the moved ids plans, and so
    -- locks, every partition of each table and its indexes, even when the list is empty.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";

        -- Save any DVIRDefectRemarks2 records that are children of DVIRDefects2 records that are moving.
        INSERT INTO "TMP_DVIRDefectRemarks2ToReattach"
        SELECT r.*
        FROM public."DVIRDefectRemarks2" r
        INNER JOIN "TMP_MovedRecordIds" m ON r."DVIRLogDateTime" = m."DVIRLogDateTime" AND r."DVIRDefectId" = m."id";

        -- Detach (delete) any DVIRDefectRemarks2 records that are children of DVIRDefects2 records that are moving.
        DELETE FROM public."DVIRDefectRemarks2" AS r
        USING "TMP_DVIRDefectRemarks2ToReattach" m
        WHERE r."DVIRLogDateTime" = m."DVIRLogDateTime" AND r."id" = m."id";

        -- Delete the old versions of these records from the target table.
        DELETE FROM public."DVIRDefects2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."DVIRLogDateTime" = m."DVIRLogDateTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- Inserts new records AND records whose DVIRLogDateTime changed (deleted above).
    INSERT INTO public."DVIRDefects2" AS d (
        "id", 
		"GeotabId", 
		"DVIRLogId", 
		"DVIRLogDateTime", 
		"DefectListAssetType",
        "DefectListId", 
		"DefectListName", 
		"PartId", 
		"PartName", 
		"DefectId", 
		"DefectName",
        "DefectSeverityId", 
		"RepairDateTime", 
		"RepairStatusId", 
		"RepairUserId",
        "RecordLastChangedUtc"
    )
    SELECT
        s."id", 
		s."GeotabId", 
		s."DVIRLogId", 
		s."DVIRLogDateTime", 
		s."DefectListAssetType",
        s."DefectListId", 
		s."DefectListName", 
		s."PartId", 
		s."PartName", 
		s."DefectId", 
		s."DefectName",
        s."DefectSeverityId", 
		s."RepairDateTime", 
		s."RepairStatusId", 
		s."RepairUserId",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DVIRLogDateTime", "id")
    DO UPDATE SET
		-- "id" and "DVIRLogDateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DVIRLogDateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.		
        "GeotabId" = EXCLUDED."GeotabId",
        "DVIRLogId" = EXCLUDED."DVIRLogId",
        "DefectListAssetType" = EXCLUDED."DefectListAssetType",
        "DefectListId" = EXCLUDED."DefectListId",
        "DefectListName" = EXCLUDED."DefectListName",
        "PartId" = EXCLUDED."PartId",
        "PartName" = EXCLUDED."PartName",
        "DefectId" = EXCLUDED."DefectId",
        "DefectName" = EXCLUDED."DefectName",
        "DefectSeverityId" = EXCLUDED."DefectSeverityId",
        "RepairDateTime" = EXCLUDED."RepairDateTime",
        "RepairStatusId" = EXCLUDED."RepairStatusId",
        "RepairUserId" = EXCLUDED."RepairUserId",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
        d."DVIRLogId" IS DISTINCT FROM EXCLUDED."DVIRLogId" OR
        d."DefectListAssetType" IS DISTINCT FROM EXCLUDED."DefectListAssetType" OR
        d."DefectListId" IS DISTINCT FROM EXCLUDED."DefectListId" OR
        d."DefectListName" IS DISTINCT FROM EXCLUDED."DefectListName" OR
        d."PartId" IS DISTINCT FROM EXCLUDED."PartId" OR
        d."PartName" IS DISTINCT FROM EXCLUDED."PartName" OR
        d."DefectId" IS DISTINCT FROM EXCLUDED."DefectId" OR
        d."DefectName" IS DISTINCT FROM EXCLUDED."DefectName" OR
        d."DefectSeverityId" IS DISTINCT FROM EXCLUDED."DefectSeverityId" OR
        d."RepairDateTime" IS DISTINCT FROM EXCLUDED."RepairDateTime" OR
        d."RepairStatusId" IS DISTINCT FROM EXCLUDED."RepairStatusId" OR
        d."RepairUserId" IS DISTINCT FROM EXCLUDED."RepairUserId";
        -- RecordLastChangedUtc not evaluated as it should never match.

	-- Re-attach (insert) any DVIRDefectRemarks2 records that are children of DVIRDefects2 records that moved.
    INSERT INTO public."DVIRDefectRemarks2" (
        "id", 
		"GeotabId", 
		"DVIRDefectId", 
		"DVIRLogDateTime", 
		"DateTime",
        "Remark", 
		"RemarkUserId", 
		"RecordLastChangedUtc"
    )
    SELECT
        r."id", 
		r."GeotabId", 
		r."DVIRDefectId", 
		s."DVIRLogDateTime", -- Use the NEW partition key from the staged parent
		r."DateTime",
        r."Remark", 
		r."RemarkUserId", 
		s."RecordLastChangedUtc" -- Written again now: use the staged parent's stamp, not the old one
    FROM "TMP_DVIRDefectRemarks2ToReattach" r
    INNER JOIN "TMP_DeduplicatedStaging" s ON r."DVIRDefectId" = s."id";

    -- Clear staging table.
    TRUNCATE TABLE public."stg_DVIRDefects2";

    -- Clean up temporary tables.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
	DROP TABLE IF EXISTS "TMP_DVIRDefectRemarks2ToReattach";

EXCEPTION
    WHEN OTHERS THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
		DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
		DROP TABLE IF EXISTS "TMP_DVIRDefectRemarks2ToReattach";
		
		-- Re-raise the original error to be caught by the calling application, if necessary.
		RAISE; 
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_DVIRDefects2"()
    OWNER TO geotabadapter_client;

GRANT EXECUTE ON FUNCTION public."spMerge_stg_DVIRDefects2"() TO geotabadapter_client;

REVOKE ALL ON FUNCTION public."spMerge_stg_DVIRDefects2"() FROM PUBLIC;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_DVIRLogs2 function:
CREATE OR REPLACE FUNCTION public."spMerge_stg_DVIRLogs2"(
	)
    RETURNS void
    LANGUAGE 'plpgsql'
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DVIRLogs2 staging table to the DVIRLogs2 table and then 
--	 truncates the staging table. Handles changes to the DateTime (partitioning key) by 
--	 deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
--   - Handles moving child (DVIRDefects2) and grandchild (DVIRDefectRemarks2) records as well
-- 	   to prevent foreign key violations.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless the keys of DVIRLogs2, DVIRDefects2 and DVIRDefectRemarks2
    -- are being maintained: this merge writes all three tables.
    PERFORM public."fnKeys_AssertMaintained"('DVIRLogs2');
    PERFORM public."fnKeys_AssertMaintained"('DVIRDefects2');
    PERFORM public."fnKeys_AssertMaintained"('DVIRDefectRemarks2');

    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "DateTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "DateTime")
    );	

    -- De-duplicate staging table by selecting the latest record per "id".
    -- Uses DISTINCT ON to keep only the latest record per "id" based.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_DVIRLogs2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    ANALYZE "TMP_DeduplicatedStaging";

    -- Identify records where DateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "DateTime")
    SELECT s."id", k."DateTime"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."keys_DVIRLogs2" k ON k."id" = s."id"
    WHERE s."DateTime" IS DISTINCT FROM k."DateTime";

    -- The DVIRDefects2 records that are children, and the DVIRDefectRemarks2 records that are grandchildren, of
    -- DVIRLogs2 records that are moving are saved in these temporary tables, empty unless a record moves.
    DROP TABLE IF EXISTS "TMP_DVIRDefectRemarks2ToReattach";
    CREATE TEMP TABLE "TMP_DVIRDefectRemarks2ToReattach" (LIKE public."DVIRDefectRemarks2");
    DROP TABLE IF EXISTS "TMP_DVIRDefects2ToReattach";
    CREATE TEMP TABLE "TMP_DVIRDefects2ToReattach" (LIKE public."DVIRDefects2");

    -- Only when records moved: reading or deleting from these partitioned tables by the moved ids plans, and so
    -- locks, every partition of each table and its indexes, even when the list is empty.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";

        -- Save any DVIRDefectRemarks2 records that are grandchildren of DVIRLogs2 records that are moving.
        INSERT INTO "TMP_DVIRDefectRemarks2ToReattach"
        SELECT r.*
        FROM public."DVIRDefectRemarks2" r
        INNER JOIN public."DVIRDefects2" d ON r."DVIRLogDateTime" = d."DVIRLogDateTime" AND r."DVIRDefectId" = d."id"
        INNER JOIN "TMP_MovedRecordIds" m ON d."DVIRLogDateTime" = m."DateTime" AND d."DVIRLogId" = m."id";

        -- Save any DVIRDefects2 records that are children of DVIRLogs2 records that are moving.
        INSERT INTO "TMP_DVIRDefects2ToReattach"
        SELECT d.*
        FROM public."DVIRDefects2" d
        INNER JOIN "TMP_MovedRecordIds" m ON d."DVIRLogDateTime" = m."DateTime" AND d."DVIRLogId" = m."id";

        -- Detach (delete) any DVIRDefectRemarks2 records that are grandchildren
        -- of DVIRLogs2 records that are moving.
        DELETE FROM public."DVIRDefectRemarks2" AS r
        USING "TMP_DVIRDefectRemarks2ToReattach" m
        WHERE r."DVIRLogDateTime" = m."DVIRLogDateTime" AND r."id" = m."id";

        -- Detach (delete) any DVIRDefects2 records that are children
        -- of DVIRLogs2 records that are moving.
        DELETE FROM public."DVIRDefects2" AS d
        USING "TMP_DVIRDefects2ToReattach" m
        WHERE d."DVIRLogDateTime" = m."DVIRLogDateTime" AND d."id" = m."id";

        -- Delete the old versions of these records from the target table.
        DELETE FROM public."DVIRLogs2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."DateTime" = m."DateTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- Inserts new records AND records whose DateTime changed (deleted above).
    INSERT INTO public."DVIRLogs2" AS d (
        "id", 
		"GeotabId", 
		"AuthorityAddress", 
		"AuthorityName", 
		"CertifiedByUserId", 
		"CertifiedDate",
        "CertifyRemark", 
		"DateTime", 
		"DeviceId", 
		"DriverId", 
		"DriverRemark", 
		"DurationTicks",
        "EngineHours", 
		"IsSafeToOperate", 
		"LoadHeight", 
		"LoadWidth", 
		"LocationLatitude",
        "LocationLongitude", 
		"LogType", 
		"Odometer", 
		"RepairDate", 
		"RepairedByUserId",
        "RepairRemark", 
		"Version", 
		"RecordLastChangedUtc"
    )
    SELECT
        s."id", 
		s."GeotabId", 
		s."AuthorityAddress", 
		s."AuthorityName", 
		s."CertifiedByUserId", 
		s."CertifiedDate",
        s."CertifyRemark", 
		s."DateTime", 
		s."DeviceId", 
		s."DriverId", 
		s."DriverRemark", 
		s."DurationTicks",
        s."EngineHours", 
		s."IsSafeToOperate", 
		s."LoadHeight", 
		s."LoadWidth", 
		s."LocationLatitude",
        s."LocationLongitude", 
		s."LogType", 
		s."Odometer", 
		s."RepairDate", 
		s."RepairedByUserId",
        s."RepairRemark", 
		s."Version", 
		s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DateTime", "id") 
	DO UPDATE SET
		-- "id" and "DateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.		
        "GeotabId" = EXCLUDED."GeotabId",
        "AuthorityAddress" = EXCLUDED."AuthorityAddress",
        "AuthorityName" = EXCLUDED."AuthorityName",
        "CertifiedByUserId" = EXCLUDED."CertifiedByUserId",
        "CertifiedDate" = EXCLUDED."CertifiedDate",
        "CertifyRemark" = EXCLUDED."CertifyRemark",
        "DeviceId" = EXCLUDED."DeviceId",
        "DriverId" = EXCLUDED."DriverId",
        "DriverRemark" = EXCLUDED."DriverRemark",
        "DurationTicks" = EXCLUDED."DurationTicks",
        "EngineHours" = EXCLUDED."EngineHours",
        "IsSafeToOperate" = EXCLUDED."IsSafeToOperate",
        "LoadHeight" = EXCLUDED."LoadHeight",
        "LoadWidth" = EXCLUDED."LoadWidth",
        "LocationLatitude" = EXCLUDED."LocationLatitude",
        "LocationLongitude" = EXCLUDED."LocationLongitude",
        "LogType" = EXCLUDED."LogType",
        "Odometer" = EXCLUDED."Odometer",
        "RepairDate" = EXCLUDED."RepairDate",
        "RepairedByUserId" = EXCLUDED."RepairedByUserId",
        "RepairRemark" = EXCLUDED."RepairRemark",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
        d."AuthorityAddress" IS DISTINCT FROM EXCLUDED."AuthorityAddress" OR
        d."AuthorityName" IS DISTINCT FROM EXCLUDED."AuthorityName" OR
        d."CertifiedByUserId" IS DISTINCT FROM EXCLUDED."CertifiedByUserId" OR
        d."CertifiedDate" IS DISTINCT FROM EXCLUDED."CertifiedDate" OR
        d."CertifyRemark" IS DISTINCT FROM EXCLUDED."CertifyRemark" OR
        d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId" OR
        d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId" OR
        d."DriverRemark" IS DISTINCT FROM EXCLUDED."DriverRemark" OR
        d."DurationTicks" IS DISTINCT FROM EXCLUDED."DurationTicks" OR
        d."EngineHours" IS DISTINCT FROM EXCLUDED."EngineHours" OR
        d."IsSafeToOperate" IS DISTINCT FROM EXCLUDED."IsSafeToOperate" OR
        d."LoadHeight" IS DISTINCT FROM EXCLUDED."LoadHeight" OR
        d."LoadWidth" IS DISTINCT FROM EXCLUDED."LoadWidth" OR
        d."LocationLatitude" IS DISTINCT FROM EXCLUDED."LocationLatitude" OR
        d."LocationLongitude" IS DISTINCT FROM EXCLUDED."LocationLongitude" OR
        d."LogType" IS DISTINCT FROM EXCLUDED."LogType" OR
        d."Odometer" IS DISTINCT FROM EXCLUDED."Odometer" OR
        d."RepairDate" IS DISTINCT FROM EXCLUDED."RepairDate" OR
        d."RepairedByUserId" IS DISTINCT FROM EXCLUDED."RepairedByUserId" OR
        d."RepairRemark" IS DISTINCT FROM EXCLUDED."RepairRemark" OR
        d."Version" IS DISTINCT FROM EXCLUDED."Version";
        -- RecordLastChangedUtc not evaluated as it should never match.

	-- Re-attach (insert) any DVIRDefects2 records that are children of DVIRLogs2 records that moved.
    INSERT INTO public."DVIRDefects2" (
        "id", 
		"GeotabId", 
		"DVIRLogId", 
		"DVIRLogDateTime", 
		"DefectListAssetType", 
		"DefectListId",
        "DefectListName", 
		"PartId", 
		"PartName", 
		"DefectId", 
		"DefectName", 
		"DefectSeverityId",
        "RepairDateTime", 
		"RepairStatusId", 
		"RepairUserId", 
		"RecordLastChangedUtc"
    )
    SELECT
        d."id", 
		d."GeotabId", 
		d."DVIRLogId", 
		s."DateTime", -- Use the NEW partition key from the staged parent
		d."DefectListAssetType", 
		d."DefectListId",
        d."DefectListName", 
		d."PartId", 
		d."PartName", 
		d."DefectId", 
		d."DefectName", 
		d."DefectSeverityId",
        d."RepairDateTime", 
		d."RepairStatusId", 
		d."RepairUserId", 
		s."RecordLastChangedUtc" -- Written again now: use the staged parent's stamp, not the old one
    FROM "TMP_DVIRDefects2ToReattach" d
    INNER JOIN "TMP_DeduplicatedStaging" s ON d."DVIRLogId" = s."id";

	-- Re-attach (insert) any DVIRDefectRemarks2 records that are grandchildren of DVIRLogs2 records that moved.
    INSERT INTO public."DVIRDefectRemarks2" (
        "id", 
		"GeotabId", 
		"DVIRDefectId", 
		"DVIRLogDateTime", 
		"DateTime",
        "Remark", 
		"RemarkUserId", 
		"RecordLastChangedUtc"
    )
    SELECT
        r."id", 
		r."GeotabId", 
		r."DVIRDefectId", 
		s."DateTime", -- Use the NEW partition key from the staged parent
		r."DateTime",
        r."Remark", 
		r."RemarkUserId", 
		s."RecordLastChangedUtc" -- Written again now: use the staged parent's stamp, not the old one
    FROM "TMP_DVIRDefectRemarks2ToReattach" r
    INNER JOIN "TMP_DVIRDefects2ToReattach" d ON r."DVIRDefectId" = d."id"
    INNER JOIN "TMP_DeduplicatedStaging" s ON d."DVIRLogId" = s."id";

    -- Clear staging table.
    TRUNCATE TABLE public."stg_DVIRLogs2";

    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    DROP TABLE IF EXISTS "TMP_DVIRDefects2ToReattach";
    DROP TABLE IF EXISTS "TMP_DVIRDefectRemarks2ToReattach";	

EXCEPTION
	WHEN OTHERS THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
		DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
		DROP TABLE IF EXISTS "TMP_DVIRDefects2ToReattach";
		DROP TABLE IF EXISTS "TMP_DVIRDefectRemarks2ToReattach";			
		
		-- Re-raise the original error to be caught by the calling application, if necessary.
		RAISE; 
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_DVIRLogs2"()
    OWNER TO geotabadapter_client;

GRANT EXECUTE ON FUNCTION public."spMerge_stg_DVIRLogs2"() TO geotabadapter_client;

REVOKE ALL ON FUNCTION public."spMerge_stg_DVIRLogs2"() FROM PUBLIC;
/*** [END] Version 3.11.0.0 Updates ***/



/*** [START] Version 3.12.0.0 Updates ***/
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Remove the foreign keys associated with Users2.id and Rules2.id to fix the FK violation issue:
ALTER TABLE public."DeviceStatusInfo2" DROP CONSTRAINT "FK_DeviceStatusInfo2_Users2";
ALTER TABLE public."DriverChanges2" DROP CONSTRAINT "FK_DriverChanges2_Users2";
ALTER TABLE public."DutyStatusAvailabilities2" DROP CONSTRAINT "FK_DutyStatusAvailabilities2_Users2";
ALTER TABLE public."DVIRDefectRemarks2" DROP CONSTRAINT "FK_DVIRDefectRemarks2_Users2";
ALTER TABLE public."DVIRDefects2" DROP CONSTRAINT "FK_DVIRDefects2_Users2";
ALTER TABLE public."DVIRLogs2" DROP CONSTRAINT "FK_DVIRLogs2_Users2_Certified";
ALTER TABLE public."DVIRLogs2" DROP CONSTRAINT "FK_DVIRLogs2_Users2_Driver";
ALTER TABLE public."DVIRLogs2" DROP CONSTRAINT "FK_DVIRLogs2_Users2_Repaired";
ALTER TABLE public."ExceptionEvents2" DROP CONSTRAINT "FK_ExceptionEvents2_Rules2";
ALTER TABLE public."ExceptionEvents2" DROP CONSTRAINT "FK_ExceptionEvents2_Users2";
ALTER TABLE public."FaultData2" DROP CONSTRAINT "FK_FaultData2_Users2";
ALTER TABLE public."Trips2" DROP CONSTRAINT "FK_Trips2_Users2";

-- Create DutyStatusLogs2 table:
CREATE TABLE public."DutyStatusLogs2" (
    "id" uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "Annotations" text,
    "CoDrivers" text,
    "DateTime" timestamp without time zone NOT NULL,
    "DeferralMinutes" integer,
    "DeferralStatus" character varying(50),
    "DeviceId" bigint,
    "DistanceSinceValidCoordinates" real,
    "DriverId" bigint,
    "EditDateTime" timestamp without time zone,
    "EditRequestedByUserId" bigint,
    "EngineHours" double precision,
    "EventCheckSum" bigint,
    "EventCode" smallint,
    "EventRecordStatus" smallint,
    "EventType" smallint,
    "IsHidden" boolean,
    "IsIgnored" boolean,
    "IsTransitioning" boolean,
    "Location" text,
    "LocationX" double precision,
    "LocationY" double precision,
    "Malfunction" character varying(50),
    "Odometer" double precision,
    "Origin" character varying(50),
    "ParentId" character varying(50),
    "Sequence" bigint,
    "State" character varying(50),
    "Status" character varying(50),
    "UserHosRuleSet" text,
    "VerifyDateTime" timestamp without time zone,
    "Version" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL,
    CONSTRAINT "PK_DutyStatusLogs2" PRIMARY KEY ("DateTime", "id")
) PARTITION BY RANGE ("DateTime");

ALTER TABLE IF EXISTS public."DutyStatusLogs2"
    OWNER TO geotabadapter_client;
	
CREATE INDEX "IX_DutyStatusLogs2_DeviceId" ON public."DutyStatusLogs2" ("DeviceId");

CREATE INDEX "IX_DutyStatusLogs2_DriverId" ON public."DutyStatusLogs2" ("DriverId");

CREATE INDEX "IX_DutyStatusLogs2_EditRequestedByUserId" ON public."DutyStatusLogs2" ("EditRequestedByUserId");

CREATE INDEX "IX_DutyStatusLogs2_RecordLastChangedUtc" ON public."DutyStatusLogs2" ("RecordLastChangedUtc");

CREATE INDEX "IX_DutyStatusLogs2_DateTime_Device" ON public."DutyStatusLogs2" ("DateTime", "DeviceId");

CREATE INDEX "IX_DutyStatusLogs2_DateTime_Driver" ON public."DutyStatusLogs2" ("DateTime" ASC, "DriverId" ASC);

CREATE INDEX "IX_DutyStatusLogs2_DateTime_EditRequestedByUser" ON public."DutyStatusLogs2" ("DateTime" ASC, "EditRequestedByUserId" ASC);


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create stg_DutyStatusLogs2 table:
CREATE TABLE public."stg_DutyStatusLogs2" (
    "id" uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "Annotations" text,
    "CoDrivers" text,
    "DateTime" timestamp without time zone NOT NULL,
    "DeferralMinutes" integer,
    "DeferralStatus" character varying(50),
    "DeviceId" bigint,
    "DistanceSinceValidCoordinates" real,
    "DriverId" bigint,
    "EditDateTime" timestamp without time zone,
    "EditRequestedByUserId" bigint,
    "EngineHours" double precision,
    "EventCheckSum" bigint,
    "EventCode" smallint,
    "EventRecordStatus" smallint,
    "EventType" smallint,
    "IsHidden" boolean,
    "IsIgnored" boolean,
    "IsTransitioning" boolean,
    "Location" text,
    "LocationX" double precision,
    "LocationY" double precision,
    "Malfunction" character varying(50),
	"Odometer" double precision,
    "Origin" character varying(50),
    "ParentId" character varying(50),
    "Sequence" bigint,
    "State" character varying(50),
    "Status" character varying(50),
    "UserHosRuleSet" text,
    "VerifyDateTime" timestamp without time zone,
    "Version" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);

ALTER TABLE IF EXISTS public."stg_DutyStatusLogs2"
    OWNER TO geotabadapter_client;								  
CREATE INDEX "IX_stg_DutyStatusLogs2_RecordLastChangedUtc" ON public."stg_DutyStatusLogs2" ("id" ASC, "RecordLastChangedUtc" ASC);
GRANT ALL ON TABLE public."stg_DutyStatusLogs2" TO geotabadapter_client;

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create spMerge_stg_DutyStatusLogs2 function:
CREATE OR REPLACE FUNCTION public."spMerge_stg_DutyStatusLogs2"()
    RETURNS void
    LANGUAGE plpgsql
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_DutyStatusLogs2 staging table to the DutyStatusLogs2
--   table and then truncates the staging table. Handles changes to the DateTime
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless keys_DutyStatusLogs2 is being maintained.
    PERFORM public."fnKeys_AssertMaintained"('DutyStatusLogs2');

    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "DateTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "DateTime")
    );
	
    -- De-duplicate staging table by selecting the latest record per "id". Add a rownum
	-- column so that it is not necessary to list all columns when populating this table.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_DutyStatusLogs2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;
	
    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    ANALYZE "TMP_DeduplicatedStaging";

    -- Identify records where DateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "DateTime")
    SELECT s."id", k."DateTime"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."keys_DutyStatusLogs2" k ON k."id" = s."id"
    WHERE s."DateTime" IS DISTINCT FROM k."DateTime";

    -- Delete the old versions of these "mover" records from the target table, only when records moved: a DELETE ... USING
    -- plans, and so locks, every partition of the table and its indexes, even when the list is empty.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";
        DELETE FROM public."DutyStatusLogs2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."DateTime" = m."DateTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- Inserts new records AND records whose DateTime changed (deleted above).
    INSERT INTO public."DutyStatusLogs2" AS d (
        "id", 
		"GeotabId", 
		"Annotations", 
		"CoDrivers", 
		"DateTime", 
		"DeferralMinutes", 
		"DeferralStatus", 
		"DeviceId",
        "DistanceSinceValidCoordinates", 
		"DriverId", 
		"EditDateTime", 
		"EditRequestedByUserId", 
		"EngineHours",
        "EventCheckSum", 
		"EventCode", 
		"EventRecordStatus", 
		"EventType", 
		"IsHidden", 
		"IsIgnored", 
		"IsTransitioning",
        "Location", 
		"LocationX", 
		"LocationY", 
		"Malfunction", 
		"Odometer", 
		"Origin", 
		"ParentId", 
		"Sequence",
        "State", 
		"Status", 
		"UserHosRuleSet", 
		"VerifyDateTime", 
		"Version", 
		"RecordLastChangedUtc"
    )
    SELECT
        s."id", 
		s."GeotabId", 
		s."Annotations", 
		s."CoDrivers", 
		s."DateTime", 
		s."DeferralMinutes", 
		s."DeferralStatus", 
		s."DeviceId",
        s."DistanceSinceValidCoordinates", 
		s."DriverId", 
		s."EditDateTime", 
		s."EditRequestedByUserId", 
		s."EngineHours",
        s."EventCheckSum", 
		s."EventCode", 
		s."EventRecordStatus", 
		s."EventType", 
		s."IsHidden", 
		s."IsIgnored", 
		s."IsTransitioning",
        s."Location", 
		s."LocationX", 
		s."LocationY", 
		s."Malfunction", 
		s."Odometer", 
		s."Origin", 
		s."ParentId", 
		s."Sequence",
        s."State", 
		s."Status", 
		s."UserHosRuleSet", 
		s."VerifyDateTime", 
		s."Version", 
		s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DateTime", "id")
	DO UPDATE SET
		-- "id" and "DateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.
        "GeotabId" = EXCLUDED."GeotabId",
        "Annotations" = EXCLUDED."Annotations",
        "CoDrivers" = EXCLUDED."CoDrivers",
        "DeferralMinutes" = EXCLUDED."DeferralMinutes",
        "DeferralStatus" = EXCLUDED."DeferralStatus",
        "DeviceId" = EXCLUDED."DeviceId",
        "DistanceSinceValidCoordinates" = EXCLUDED."DistanceSinceValidCoordinates",
        "DriverId" = EXCLUDED."DriverId",
        "EditDateTime" = EXCLUDED."EditDateTime",
        "EditRequestedByUserId" = EXCLUDED."EditRequestedByUserId",
        "EngineHours" = EXCLUDED."EngineHours",
        "EventCheckSum" = EXCLUDED."EventCheckSum",
        "EventCode" = EXCLUDED."EventCode",
        "EventRecordStatus" = EXCLUDED."EventRecordStatus",
        "EventType" = EXCLUDED."EventType",
        "IsHidden" = EXCLUDED."IsHidden",
        "IsIgnored" = EXCLUDED."IsIgnored",
        "IsTransitioning" = EXCLUDED."IsTransitioning",
        "Location" = EXCLUDED."Location",
        "LocationX" = EXCLUDED."LocationX",
        "LocationY" = EXCLUDED."LocationY",
        "Malfunction" = EXCLUDED."Malfunction",
        "Odometer" = EXCLUDED."Odometer",
        "Origin" = EXCLUDED."Origin",
        "ParentId" = EXCLUDED."ParentId",
        "Sequence" = EXCLUDED."Sequence",
        "State" = EXCLUDED."State",
        "Status" = EXCLUDED."Status",
        "UserHosRuleSet" = EXCLUDED."UserHosRuleSet",
        "VerifyDateTime" = EXCLUDED."VerifyDateTime",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
		d."Annotations" IS DISTINCT FROM EXCLUDED."Annotations" OR
		d."CoDrivers" IS DISTINCT FROM EXCLUDED."CoDrivers" OR
		d."DeferralMinutes" IS DISTINCT FROM EXCLUDED."DeferralMinutes" OR
		d."DeferralStatus" IS DISTINCT FROM EXCLUDED."DeferralStatus" OR
		d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId" OR
		d."DistanceSinceValidCoordinates" IS DISTINCT FROM EXCLUDED."DistanceSinceValidCoordinates" OR		
		d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId" OR		
        d."EditDateTime" IS DISTINCT FROM EXCLUDED."EditDateTime" OR
		d."EditRequestedByUserId" IS DISTINCT FROM EXCLUDED."EditRequestedByUserId" OR
		d."EngineHours" IS DISTINCT FROM EXCLUDED."EngineHours" OR
		d."EventCheckSum" IS DISTINCT FROM EXCLUDED."EventCheckSum" OR      
		d."EventCode" IS DISTINCT FROM EXCLUDED."EventCode" OR
		d."EventRecordStatus" IS DISTINCT FROM EXCLUDED."EventRecordStatus" OR
		d."EventType" IS DISTINCT FROM EXCLUDED."EventType" OR
		d."IsHidden" IS DISTINCT FROM EXCLUDED."IsHidden" OR		
		d."IsIgnored" IS DISTINCT FROM EXCLUDED."IsIgnored" OR		
        d."IsTransitioning" IS DISTINCT FROM EXCLUDED."IsTransitioning" OR
        d."Location" IS DISTINCT FROM EXCLUDED."Location" OR
        d."LocationX" IS DISTINCT FROM EXCLUDED."LocationX" OR
        d."LocationY" IS DISTINCT FROM EXCLUDED."LocationY" OR
        d."Malfunction" IS DISTINCT FROM EXCLUDED."Malfunction" OR
        d."Odometer" IS DISTINCT FROM EXCLUDED."Odometer" OR
        d."Origin" IS DISTINCT FROM EXCLUDED."Origin" OR
        d."ParentId" IS DISTINCT FROM EXCLUDED."ParentId" OR
        d."Sequence" IS DISTINCT FROM EXCLUDED."Sequence" OR
        d."State" IS DISTINCT FROM EXCLUDED."State" OR
        d."Status" IS DISTINCT FROM EXCLUDED."Status" OR
        d."UserHosRuleSet" IS DISTINCT FROM EXCLUDED."UserHosRuleSet" OR
        d."VerifyDateTime" IS DISTINCT FROM EXCLUDED."VerifyDateTime" OR
        d."Version" IS DISTINCT FROM EXCLUDED."Version";
		-- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_DutyStatusLogs2";

    -- Clean up temporary tables.
	DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

EXCEPTION
	WHEN OTHERS THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
		DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
		
		-- Re-raise the original error to be caught by the calling application, if necessary.
		RAISE; 
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_DutyStatusLogs2"()
    OWNER TO geotabadapter_client;

GRANT EXECUTE ON FUNCTION public."spMerge_stg_DutyStatusLogs2"() TO geotabadapter_client;

REVOKE ALL ON FUNCTION public."spMerge_stg_DutyStatusLogs2"() FROM PUBLIC;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create ShipmentLogs2 table:
CREATE TABLE public."ShipmentLogs2" (
    "id" uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "ActiveFrom" timestamp without time zone,
    "ActiveTo" timestamp without time zone,
    "Commodity" character varying(255),
    "DateTime" timestamp without time zone NOT NULL,
    "DeviceId" bigint,
    "DocumentNumber" text,
    "DriverId" bigint,
    "ShipperName" text,
    "Version" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL,
    CONSTRAINT "PK_ShipmentLogs2" PRIMARY KEY ("DateTime", "id")
) PARTITION BY RANGE ("DateTime");

ALTER TABLE IF EXISTS public."ShipmentLogs2"
    OWNER TO geotabadapter_client;

ALTER TABLE public."ShipmentLogs2"
    ADD CONSTRAINT "FK_ShipmentLogs2_Devices2" FOREIGN KEY ("DeviceId")
        REFERENCES public."Devices2" ("id");

-- Index on "id" alone to support the id-based mover-detection join and delete in
-- spMerge_stg_ShipmentLogs2 (the primary key leads with "DateTime", so it cannot
-- service id-only lookups).
CREATE INDEX "IX_ShipmentLogs2_Id" ON public."ShipmentLogs2" USING btree ("id") WITH (deduplicate_items='true');

CREATE INDEX "IX_ShipmentLogs2_DeviceId" ON public."ShipmentLogs2" ("DeviceId");

CREATE INDEX "IX_ShipmentLogs2_DriverId" ON public."ShipmentLogs2" ("DriverId");

CREATE INDEX "IX_ShipmentLogs2_RecordLastChangedUtc" ON public."ShipmentLogs2" ("RecordLastChangedUtc");

CREATE INDEX "IX_ShipmentLogs2_DateTime_Device" ON public."ShipmentLogs2" ("DateTime", "DeviceId");

CREATE INDEX "IX_ShipmentLogs2_DateTime_Driver" ON public."ShipmentLogs2" ("DateTime" ASC, "DriverId" ASC);


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create stg_ShipmentLogs2 table:
CREATE TABLE public."stg_ShipmentLogs2" (
    "id" uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "ActiveFrom" timestamp without time zone,
    "ActiveTo" timestamp without time zone,
    "Commodity" character varying(255),
    "DateTime" timestamp without time zone NOT NULL,
    "DeviceId" bigint,
    "DocumentNumber" text,
    "DriverId" bigint,
    "ShipperName" text,
    "Version" bigint,
    "RecordLastChangedUtc" timestamp without time zone NOT NULL
);

ALTER TABLE IF EXISTS public."stg_ShipmentLogs2"
    OWNER TO geotabadapter_client;
CREATE INDEX "IX_stg_ShipmentLogs2_id_RecordLastChangedUtc" ON public."stg_ShipmentLogs2" ("id" ASC, "RecordLastChangedUtc" ASC);
GRANT ALL ON TABLE public."stg_ShipmentLogs2" TO geotabadapter_client;

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create spMerge_stg_ShipmentLogs2 function:
CREATE OR REPLACE FUNCTION public."spMerge_stg_ShipmentLogs2"()
    RETURNS void
    LANGUAGE plpgsql
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--   Upserts records from the stg_ShipmentLogs2 staging table to the ShipmentLogs2
--   table and then truncates the staging table. Handles changes to the DateTime
--   (partitioning key) by deleting the existing record and inserting the new version.
--
-- Notes:
--   - Uses a multi-step process (DELETE movers + INSERT ON CONFLICT) within a transaction block.
-- ==========================================================================================
BEGIN
    -- Refuse to run unless keys_ShipmentLogs2 is being maintained.
    PERFORM public."fnKeys_AssertMaintained"('ShipmentLogs2');

    -- Create temporary table to store IDs of any records where DateTime has changed.
    DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    CREATE TEMP TABLE "TMP_MovedRecordIds" (
        "id" uuid NOT NULL,
        "DateTime" timestamp without time zone NOT NULL,
        PRIMARY KEY ("id", "DateTime")
    );

    -- De-duplicate staging table by selecting the latest record per "id" using
	-- DISTINCT ON, ordered by "RecordLastChangedUtc" descending.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_ShipmentLogs2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;

    -- Add an index to the temporary table on the column used for conflict resolution.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");
    ANALYZE "TMP_DeduplicatedStaging";

    -- Identify records where DateTime has changed.
    INSERT INTO "TMP_MovedRecordIds" ("id", "DateTime")
    SELECT s."id", k."DateTime"
    FROM "TMP_DeduplicatedStaging" s
    INNER JOIN public."keys_ShipmentLogs2" k ON k."id" = s."id"
    WHERE s."DateTime" IS DISTINCT FROM k."DateTime";

    -- Delete the old versions of these "mover" records from the target table, only when records moved: a DELETE ... USING
    -- plans, and so locks, every partition of the table and its indexes, even when the list is empty.
    IF EXISTS (SELECT 1 FROM "TMP_MovedRecordIds") THEN
        ANALYZE "TMP_MovedRecordIds";
        DELETE FROM public."ShipmentLogs2" AS d
        USING "TMP_MovedRecordIds" m
        WHERE d."DateTime" = m."DateTime" AND d."id" = m."id";
    END IF;

    -- Perform upsert.
    -- Inserts new records AND records whose DateTime changed (deleted above).
    INSERT INTO public."ShipmentLogs2" AS d (
        "id",
		"GeotabId",
		"ActiveFrom",
		"ActiveTo",
		"Commodity",
		"DateTime",
		"DeviceId",
		"DocumentNumber",
		"DriverId",
		"ShipperName",
		"Version",
		"RecordLastChangedUtc"
    )
    SELECT
        s."id",
		s."GeotabId",
		s."ActiveFrom",
		s."ActiveTo",
		s."Commodity",
		s."DateTime",
		s."DeviceId",
		s."DocumentNumber",
		s."DriverId",
		s."ShipperName",
		s."Version",
		s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DateTime", "id")
	DO UPDATE SET
		-- "id" and "DateTime" excluded since they are subject of ON CONFLICT.
		-- If only "DateTime" changed, the original record will have been deleted
		-- and a new one will be inserted instead of updating the existing record.
        "GeotabId" = EXCLUDED."GeotabId",
        "ActiveFrom" = EXCLUDED."ActiveFrom",
        "ActiveTo" = EXCLUDED."ActiveTo",
        "Commodity" = EXCLUDED."Commodity",
        "DeviceId" = EXCLUDED."DeviceId",
        "DocumentNumber" = EXCLUDED."DocumentNumber",
        "DriverId" = EXCLUDED."DriverId",
        "ShipperName" = EXCLUDED."ShipperName",
        "Version" = EXCLUDED."Version",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId" OR
		d."ActiveFrom" IS DISTINCT FROM EXCLUDED."ActiveFrom" OR
		d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo" OR
		d."Commodity" IS DISTINCT FROM EXCLUDED."Commodity" OR
		d."DeviceId" IS DISTINCT FROM EXCLUDED."DeviceId" OR
		d."DocumentNumber" IS DISTINCT FROM EXCLUDED."DocumentNumber" OR
		d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId" OR
		d."ShipperName" IS DISTINCT FROM EXCLUDED."ShipperName" OR
		d."Version" IS DISTINCT FROM EXCLUDED."Version";
		-- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_ShipmentLogs2";

    -- Clean up temporary tables.
	DROP TABLE IF EXISTS "TMP_MovedRecordIds";
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

EXCEPTION
	WHEN OTHERS THEN
		-- Ensure temporary table cleanup on error.
		DROP TABLE IF EXISTS "TMP_MovedRecordIds";
		DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";

		-- Re-raise the original error to be caught by the calling application, if necessary.
		RAISE;
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_ShipmentLogs2"()
    OWNER TO geotabadapter_client;

GRANT EXECUTE ON FUNCTION public."spMerge_stg_ShipmentLogs2"() TO geotabadapter_client;

REVOKE ALL ON FUNCTION public."spMerge_stg_ShipmentLogs2"() FROM PUBLIC;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Add a sentinel record to represent "NoUserId".
INSERT INTO public."Users2" (
    "id", "GeotabId", "ActiveFrom", "ActiveTo", "CompanyGroups",
    "EmployeeNo", "FirstName", "HosRuleSet", "IsDriver", "LastAccessDate",
    "LastName", "Name", "EntityStatus", "RecordLastChangedUtc"
)
VALUES (
    -1, 'NoUserId', '1912-06-23 00:00:00', '2099-12-31 00:00:00', NULL,
    NULL, 'No', NULL, false, NULL,
    'User', 'NoUser', 1, '1912-06-23 00:00:00'
);

-- Add a sentinel record to represent "NoDriverId".
INSERT INTO public."Users2" (
    "id", "GeotabId", "ActiveFrom", "ActiveTo", "CompanyGroups",
    "EmployeeNo", "FirstName", "HosRuleSet", "IsDriver", "LastAccessDate",
    "LastName", "Name", "EntityStatus", "RecordLastChangedUtc"
)
VALUES (
    -2, 'NoDriverId', '1912-06-23 00:00:00', '2099-12-31 00:00:00', NULL,
    NULL, 'No', NULL, false, NULL,
    'Driver', 'NoDriver', 1, '1912-06-23 00:00:00'
);

-- Add a sentinel record to represent "UnknownDriverId".
INSERT INTO public."Users2" (
    "id", "GeotabId", "ActiveFrom", "ActiveTo", "CompanyGroups",
    "EmployeeNo", "FirstName", "HosRuleSet", "IsDriver", "LastAccessDate",
    "LastName", "Name", "EntityStatus", "RecordLastChangedUtc"
)
VALUES (
    -3, 'UnknownDriverId', '1912-06-23 00:00:00', '2099-12-31 00:00:00', NULL,
    NULL, 'Unknown', NULL, true, NULL,
    'Driver', 'UnknownDriver', 1, '1912-06-23 00:00:00'
);

-- Add a sentinel record to represent "NoDeviceId".
INSERT INTO public."Devices2" (
    "id", "GeotabId", "ActiveFrom", "ActiveTo", "Comment",
    "DeviceType", "Groups", "LicensePlate", "LicenseState", "Name",
    "ProductId", "SerialNumber", "VIN", "EntityStatus", "RecordLastChangedUtc",
    "TmpTrailerGeotabId", "TmpTrailerId"
)
VALUES (
    -1, 'NoDeviceId', '1912-06-23 00:00:00', '2099-12-31 00:00:00', NULL,
    'None', NULL, NULL, NULL, 'NoDevice',
    NULL, NULL, NULL, 1, '1912-06-23 00:00:00',
    NULL, NULL
);

-- Add a sentinel record to represent "NoRuleId".
INSERT INTO public."Rules2" (
    "id", "GeotabId", "ActiveFrom", "ActiveTo", "BaseType",
    "Comment", "Condition", "Groups", "Name", "Version",
    "EntityStatus", "RecordLastChangedUtc"
)
OVERRIDING SYSTEM VALUE
VALUES (
    -1, 'NoRuleId', '1912-06-23 00:00:00', '2099-12-31 00:00:00', NULL,
    NULL, NULL, NULL, 'NoRule', 0,
    1, '1912-06-23 00:00:00'
);

-- Add a sentinel record to represent "NoZoneId".
INSERT INTO public."Zones2" (
    "id", "GeotabId", "ActiveFrom", "ActiveTo", "CentroidLatitude",
    "CentroidLongitude", "Comment", "Displayed", "ExternalReference", "Groups",
    "MustIdentifyStops", "Name", "Points", "ZoneTypeIds", "Version",
    "EntityStatus", "RecordLastChangedUtc"
)
VALUES (
    -1, 'NoZoneId', '1912-06-23 00:00:00', '2099-12-31 00:00:00', NULL,
    NULL, NULL, false, NULL, NULL,
    false, 'NoZone', NULL, 'None', 0,
    1, '1912-06-23 00:00:00'
);


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Make ExceptionEvents2.RuleId nullable:
ALTER TABLE public."ExceptionEvents2"
ALTER COLUMN "RuleId" DROP NOT NULL;
/*** [END] Version 3.12.0.0 Updates ***/



/*** [START] Version 3.13.0.0 Updates ***/
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create upd_DVIRDefectUpdates2 table:
CREATE TABLE public."upd_DVIRDefectUpdates2" (
    "id" bigint NOT NULL,
    "DVIRLogId" uuid NOT NULL,
    "DVIRDefectId" uuid NOT NULL,
    "RepairDateTimeUtc" timestamp without time zone NULL,
    "RepairStatusId" smallint NULL,
    "RepairUserId" bigint NULL,
    "Remark" text NULL,
    "RemarkDateTimeUtc" timestamp without time zone NULL,
    "RemarkUserId" bigint NULL,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL
);

ALTER TABLE public."upd_DVIRDefectUpdates2" OWNER TO geotabadapter_client;

CREATE SEQUENCE public."upd_DVIRDefectUpdates2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;

ALTER SEQUENCE public."upd_DVIRDefectUpdates2_id_seq" OWNER TO geotabadapter_client;

ALTER SEQUENCE public."upd_DVIRDefectUpdates2_id_seq" OWNED BY public."upd_DVIRDefectUpdates2"."id";

ALTER TABLE ONLY public."upd_DVIRDefectUpdates2" ALTER COLUMN "id" SET DEFAULT nextval('public."upd_DVIRDefectUpdates2_id_seq"'::regclass);

ALTER TABLE ONLY public."upd_DVIRDefectUpdates2"
    ADD CONSTRAINT "PK_upd_DVIRDefectUpdates2" PRIMARY KEY ("id");


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create fail_DVIRDefectUpdateFailures2 table:
CREATE TABLE public."fail_DVIRDefectUpdateFailures2" (
    "id" bigint NOT NULL,
    "DVIRDefectUpdateId" bigint NOT NULL,
    "DVIRLogId" uuid NOT NULL,
    "DVIRDefectId" uuid NOT NULL,
    "RepairDateTimeUtc" timestamp without time zone NULL,
    "RepairStatusId" smallint NULL,
    "RepairUserId" bigint NULL,
    "Remark" text NULL,
    "RemarkDateTimeUtc" timestamp without time zone NULL,
    "RemarkUserId" bigint NULL,
    "FailureMessage" text NULL,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL
);

ALTER TABLE public."fail_DVIRDefectUpdateFailures2" OWNER TO geotabadapter_client;

CREATE SEQUENCE public."fail_DVIRDefectUpdateFailures2_id_seq"
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;

ALTER SEQUENCE public."fail_DVIRDefectUpdateFailures2_id_seq" OWNER TO geotabadapter_client;

ALTER SEQUENCE public."fail_DVIRDefectUpdateFailures2_id_seq" OWNED BY public."fail_DVIRDefectUpdateFailures2"."id";

ALTER TABLE ONLY public."fail_DVIRDefectUpdateFailures2" ALTER COLUMN "id" SET DEFAULT nextval('public."fail_DVIRDefectUpdateFailures2_id_seq"'::regclass);

ALTER TABLE ONLY public."fail_DVIRDefectUpdateFailures2"
    ADD CONSTRAINT "PK_fail_DVIRDefectUpdateFailures2" PRIMARY KEY ("id");


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Modify spMerge_stg_Trips2 function - Add missing Distance column to UPDATE statement:
CREATE OR REPLACE FUNCTION public."spMerge_stg_Trips2"(
	)
    RETURNS void
    LANGUAGE 'plpgsql'
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description: 
--	 Upserts records from the stg_Trips2 staging table to the Trips2 table and then
--	 truncates the staging table. 
--
-- Notes:
--   - No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per natural key (DeviceId, Start).
	-- Uses DISTINCT ON to keep only the latest record per DeviceId + Start.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
	SELECT DISTINCT ON ("DeviceId", "Start") *
	FROM public."stg_Trips2"
	ORDER BY "DeviceId", "Start", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("DeviceId", "Start");

    -- Perform upsert.
    INSERT INTO public."Trips2" AS d (
        "GeotabId",
        "AfterHoursDistance",
        "AfterHoursDrivingDurationTicks",
        "AfterHoursEnd",
        "AfterHoursStart",
        "AfterHoursStopDurationTicks",
        "AverageSpeed",
        "DeletedDateTime",
        "DeviceId",
        "Distance",
        "DriverId",
        "DrivingDurationTicks",
        "IdlingDurationTicks",
        "MaximumSpeed",
        "NextTripStart",
        "SpeedRange1",
        "SpeedRange1DurationTicks",
        "SpeedRange2",
        "SpeedRange2DurationTicks",
        "SpeedRange3",
        "SpeedRange3DurationTicks",
        "Start",
        "Stop",
        "StopDurationTicks",
        "StopPointX",
        "StopPointY",
        "WorkDistance",
        "WorkDrivingDurationTicks",
        "WorkStopDurationTicks",
        "EntityStatus",
        "RecordLastChangedUtc"
    )
    SELECT 
        s."GeotabId",
        s."AfterHoursDistance",
        s."AfterHoursDrivingDurationTicks",
        s."AfterHoursEnd",
        s."AfterHoursStart",
        s."AfterHoursStopDurationTicks",
        s."AverageSpeed",
        s."DeletedDateTime",
        s."DeviceId",
        s."Distance",
        s."DriverId",
        s."DrivingDurationTicks",
        s."IdlingDurationTicks",
        s."MaximumSpeed",
        s."NextTripStart",
        s."SpeedRange1",
        s."SpeedRange1DurationTicks",
        s."SpeedRange2",
        s."SpeedRange2DurationTicks",
        s."SpeedRange3",
        s."SpeedRange3DurationTicks",
        s."Start",
        s."Stop",
        s."StopDurationTicks",
        s."StopPointX",
        s."StopPointY",
        s."WorkDistance",
        s."WorkDrivingDurationTicks",
        s."WorkStopDurationTicks",
        s."EntityStatus",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("DeviceId", "Start", "EntityStatus")
    DO UPDATE SET
		-- "id" is database-generated on insert.
		-- "GeotabId" is NOT a unique identifier for a Trip and each update
		-- for a Trip will have a different "GeotabId".
		-- "DeviceId", "Start" and "EntityStatus" excluded since they are subject of ON CONFLICT.
        "GeotabId" = EXCLUDED."GeotabId",
        "AfterHoursDistance" = EXCLUDED."AfterHoursDistance",
        "AfterHoursDrivingDurationTicks" = EXCLUDED."AfterHoursDrivingDurationTicks",
        "AfterHoursEnd" = EXCLUDED."AfterHoursEnd",
        "AfterHoursStart" = EXCLUDED."AfterHoursStart",
        "AfterHoursStopDurationTicks" = EXCLUDED."AfterHoursStopDurationTicks",
        "AverageSpeed" = EXCLUDED."AverageSpeed",
        "DeletedDateTime" = EXCLUDED."DeletedDateTime",
		"Distance" = EXCLUDED."Distance",
        "DriverId" = EXCLUDED."DriverId",
        "DrivingDurationTicks" = EXCLUDED."DrivingDurationTicks",
        "IdlingDurationTicks" = EXCLUDED."IdlingDurationTicks",
        "MaximumSpeed" = EXCLUDED."MaximumSpeed",
        "NextTripStart" = EXCLUDED."NextTripStart",
        "SpeedRange1" = EXCLUDED."SpeedRange1",
        "SpeedRange1DurationTicks" = EXCLUDED."SpeedRange1DurationTicks",
        "SpeedRange2" = EXCLUDED."SpeedRange2",
        "SpeedRange2DurationTicks" = EXCLUDED."SpeedRange2DurationTicks",
        "SpeedRange3" = EXCLUDED."SpeedRange3",
        "SpeedRange3DurationTicks" = EXCLUDED."SpeedRange3DurationTicks",
        "Stop" = EXCLUDED."Stop",
        "StopDurationTicks" = EXCLUDED."StopDurationTicks",
        "StopPointX" = EXCLUDED."StopPointX",
        "StopPointY" = EXCLUDED."StopPointY",
        "WorkDistance" = EXCLUDED."WorkDistance",
        "WorkDrivingDurationTicks" = EXCLUDED."WorkDrivingDurationTicks",
        "WorkStopDurationTicks" = EXCLUDED."WorkStopDurationTicks",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
        OR d."AfterHoursDistance" IS DISTINCT FROM EXCLUDED."AfterHoursDistance"
        OR d."AfterHoursDrivingDurationTicks" IS DISTINCT FROM EXCLUDED."AfterHoursDrivingDurationTicks"
        OR d."AfterHoursEnd" IS DISTINCT FROM EXCLUDED."AfterHoursEnd"
        OR d."AfterHoursStart" IS DISTINCT FROM EXCLUDED."AfterHoursStart"
        OR d."AfterHoursStopDurationTicks" IS DISTINCT FROM EXCLUDED."AfterHoursStopDurationTicks"
        OR d."AverageSpeed" IS DISTINCT FROM EXCLUDED."AverageSpeed"
        OR d."DeletedDateTime" IS DISTINCT FROM EXCLUDED."DeletedDateTime"
        OR d."Distance" IS DISTINCT FROM EXCLUDED."Distance"
        OR d."DriverId" IS DISTINCT FROM EXCLUDED."DriverId"
        OR d."DrivingDurationTicks" IS DISTINCT FROM EXCLUDED."DrivingDurationTicks"
        OR d."IdlingDurationTicks" IS DISTINCT FROM EXCLUDED."IdlingDurationTicks"
        OR d."MaximumSpeed" IS DISTINCT FROM EXCLUDED."MaximumSpeed"
        OR d."NextTripStart" IS DISTINCT FROM EXCLUDED."NextTripStart"
        OR d."SpeedRange1" IS DISTINCT FROM EXCLUDED."SpeedRange1"
        OR d."SpeedRange1DurationTicks" IS DISTINCT FROM EXCLUDED."SpeedRange1DurationTicks"
        OR d."SpeedRange2" IS DISTINCT FROM EXCLUDED."SpeedRange2"
        OR d."SpeedRange2DurationTicks" IS DISTINCT FROM EXCLUDED."SpeedRange2DurationTicks"
        OR d."SpeedRange3" IS DISTINCT FROM EXCLUDED."SpeedRange3"
        OR d."SpeedRange3DurationTicks" IS DISTINCT FROM EXCLUDED."SpeedRange3DurationTicks"
        OR d."Stop" IS DISTINCT FROM EXCLUDED."Stop"
        OR d."StopDurationTicks" IS DISTINCT FROM EXCLUDED."StopDurationTicks"
        OR d."StopPointX" IS DISTINCT FROM EXCLUDED."StopPointX"
        OR d."StopPointY" IS DISTINCT FROM EXCLUDED."StopPointY"
        OR d."WorkDistance" IS DISTINCT FROM EXCLUDED."WorkDistance"
        OR d."WorkDrivingDurationTicks" IS DISTINCT FROM EXCLUDED."WorkDrivingDurationTicks"
        OR d."WorkStopDurationTicks" IS DISTINCT FROM EXCLUDED."WorkStopDurationTicks";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- Clear staging table.
    TRUNCATE TABLE public."stg_Trips2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_Trips2"()
    OWNER TO geotabadapter_client;

GRANT EXECUTE ON FUNCTION public."spMerge_stg_Trips2"() TO geotabadapter_client;

REVOKE ALL ON FUNCTION public."spMerge_stg_Trips2"() FROM PUBLIC;


-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Change ownership of all tables, including partitions, to geotabadapter_client
-- to capture any that were not set previously. 
DO $$
DECLARE
    r RECORD;
BEGIN
    FOR r IN 
        SELECT schemaname, tablename 
        FROM pg_tables 
        WHERE schemaname = 'public'
    LOOP
        EXECUTE 'ALTER TABLE public.' || quote_ident(r.tablename) || ' OWNER TO geotabadapter_client';
        RAISE NOTICE 'Changed owner of table: %', r.tablename;
    END LOOP;
END $$;
/*** [END] Version 3.13.0.0 Updates ***/



/*** [START] Version 3.14.0.0 Updates ***/
-- Changes covered by PG_0.0.0.1_spManagePartitions.sql and 
-- PG_3.14.0.0_spManagePartitionsFixes.sql. No need to include here.
/*** [END] Version 3.14.0.0 Updates ***/



/*** [START] Version 4.0.1.0 Updates ***/
-- Only changing database version for consistency with
-- PG_4.0.1.0_spManagePartitionsFixes.sql.
/*** [END] Version 4.0.1.0 Updates ***/



/*** [START] Version 4.1.0.0 Updates ***/
-- Changes covered by PG_4.1.0.0_Upgrade.sql:
-- 1. spMerge_stg_Diagnostics2 self-heal logic included in function definition above.
-- 2. Users2 / stg_Users2: Added Designation column.
-- 3. spMerge_stg_Users2: Updated to include Designation in upsert logic.
-- 4. Devices2 / stg_Devices2: Added CustomProperties column.
-- 5. spMerge_stg_Devices2: Updated to include CustomProperties in upsert logic.
-- 6. Trips2 / stg_Trips2: Added EngineHours and Odometer columns.
-- 7. spMerge_stg_Trips2: Updated to include EngineHours and Odometer in upsert logic.
-- 8. AuditLogs2: Added new partitioned table for Audit feed data.

-- Add Designation column to Users2 and stg_Users2:
ALTER TABLE public."Users2" ADD COLUMN "Designation" character varying(50);
ALTER TABLE public."stg_Users2" ADD COLUMN "Designation" character varying(50);

-- Update spMerge_stg_Users2 function to include Designation:
CREATE OR REPLACE FUNCTION public."spMerge_stg_Users2"("SetEntityStatusDeletedForMissingUsers" boolean DEFAULT false) RETURNS void
    LANGUAGE plpgsql
    AS $$
-- ==========================================================================================
-- Description:
--		Upserts records from the stg_Users2 staging table to the Users2 table and then
--		truncates the staging table. If the SetEntityStatusDeletedForMissingUsers
--		parameter is set to true, the EntityStatus column will be set to 0 (Deleted) for
--		any records in the Users2 table for which there are no corresponding records with
--		the same ids in the stg_Users2 table.
--
-- Notes:
--		- No transaction used as application should manage the transaction.
-- ==========================================================================================
BEGIN
    -- De-duplicate staging table by selecting the latest record per id.
    -- Uses DISTINCT ON to keep only the latest record per id.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_Users2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");

    -- Perform upsert.
    INSERT INTO public."Users2" AS d (
        "id",
        "GeotabId",
        "ActiveFrom",
        "ActiveTo",
		"CompanyGroups",
        "Designation",
        "EmployeeNo",
        "FirstName",
        "HosRuleSet",
        "IsDriver",
        "LastAccessDate",
        "LastName",
        "Name",
        "EntityStatus",
        "RecordLastChangedUtc"
    )
    SELECT
        s."id",
        s."GeotabId",
        s."ActiveFrom",
        s."ActiveTo",
		s."CompanyGroups",
        s."Designation",
        s."EmployeeNo",
        s."FirstName",
        s."HosRuleSet",
        s."IsDriver",
        s."LastAccessDate",
        s."LastName",
        s."Name",
        s."EntityStatus",
        s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("id")
    DO UPDATE SET
		-- "id" is unique key and logical key for matching.
		-- "id" excluded since it is subject of ON CONFLICT.
        "GeotabId" = EXCLUDED."GeotabId",
        "ActiveFrom" = EXCLUDED."ActiveFrom",
        "ActiveTo" = EXCLUDED."ActiveTo",
		"CompanyGroups" = EXCLUDED."CompanyGroups",
        "Designation" = EXCLUDED."Designation",
        "EmployeeNo" = EXCLUDED."EmployeeNo",
        "FirstName" = EXCLUDED."FirstName",
        "HosRuleSet" = EXCLUDED."HosRuleSet",
        "IsDriver" = EXCLUDED."IsDriver",
        "LastAccessDate" = EXCLUDED."LastAccessDate",
        "LastName" = EXCLUDED."LastName",
        "Name" = EXCLUDED."Name",
        "EntityStatus" = EXCLUDED."EntityStatus",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
        OR d."ActiveFrom" IS DISTINCT FROM EXCLUDED."ActiveFrom"
        OR d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo"
		OR d."CompanyGroups" IS DISTINCT FROM EXCLUDED."CompanyGroups"
        OR d."Designation" IS DISTINCT FROM EXCLUDED."Designation"
        OR d."EmployeeNo" IS DISTINCT FROM EXCLUDED."EmployeeNo"
        OR d."FirstName" IS DISTINCT FROM EXCLUDED."FirstName"
        OR d."HosRuleSet" IS DISTINCT FROM EXCLUDED."HosRuleSet"
        OR d."IsDriver" IS DISTINCT FROM EXCLUDED."IsDriver"
        OR d."LastAccessDate" IS DISTINCT FROM EXCLUDED."LastAccessDate"
        OR d."LastName" IS DISTINCT FROM EXCLUDED."LastName"
        OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
        OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus";
		-- RecordLastChangedUtc not evaluated as it should never match.

    -- If "SetEntityStatusDeletedForMissingUsers" is true, set the EntityStatus to 0 (Deleted) for any records
    -- in the Users2 table for which there is no corresponding record with the same id in the stg_Users2 table:
    -- - only if stg_Users2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected;
    -- - never the sentinel records (ids -1, -2 and -3), which no feed returns.
    IF "SetEntityStatusDeletedForMissingUsers" AND EXISTS (SELECT 1 FROM public."stg_Users2") THEN
        UPDATE public."Users2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Users2" s
            WHERE s."id" = d."id"
        )
        AND d."EntityStatus" <> 0
        AND d."id" NOT IN (-1, -2, -3);
    END IF;

    -- Clear staging table.
    TRUNCATE TABLE public."stg_Users2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";

END;
$$;
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Add CustomProperties column to Devices2 and stg_Devices2:
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'Devices2' AND column_name = 'CustomProperties') THEN
        ALTER TABLE public."Devices2" ADD COLUMN "CustomProperties" TEXT NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'stg_Devices2' AND column_name = 'CustomProperties') THEN
        ALTER TABLE public."stg_Devices2" ADD COLUMN "CustomProperties" TEXT NULL;
    END IF;
END $$;

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Devices2 function:
CREATE OR REPLACE FUNCTION public."spMerge_stg_Devices2"(
    "SetEntityStatusDeletedForMissingDevices" boolean DEFAULT false)
    RETURNS void
    LANGUAGE 'plpgsql'
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
BEGIN
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
    SELECT DISTINCT ON ("id") *
    FROM public."stg_Devices2"
    ORDER BY "id", "RecordLastChangedUtc" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("id");

    INSERT INTO public."Devices2" AS d (
        "id", "GeotabId", "ActiveFrom", "ActiveTo", "Comment", "CustomProperties", "DeviceType", "Groups",
        "LicensePlate", "LicenseState", "Name", "ProductId", "SerialNumber", "VIN",
        "EntityStatus", "TmpTrailerGeotabId", "TmpTrailerId", "RecordLastChangedUtc"
    )
    SELECT s."id", s."GeotabId", s."ActiveFrom", s."ActiveTo", s."Comment", s."CustomProperties", s."DeviceType", s."Groups",
           s."LicensePlate", s."LicenseState", s."Name", s."ProductId", s."SerialNumber", s."VIN",
           s."EntityStatus", s."TmpTrailerGeotabId", s."TmpTrailerId", s."RecordLastChangedUtc"
    FROM "TMP_DeduplicatedStaging" s
    ON CONFLICT ("id")
    DO UPDATE SET
        "GeotabId" = EXCLUDED."GeotabId",
        "ActiveFrom" = EXCLUDED."ActiveFrom",
        "ActiveTo" = EXCLUDED."ActiveTo",
        "Comment" = EXCLUDED."Comment",
        "CustomProperties" = EXCLUDED."CustomProperties",
        "DeviceType" = EXCLUDED."DeviceType",
        "Groups" = EXCLUDED."Groups",
        "LicensePlate" = EXCLUDED."LicensePlate",
        "LicenseState" = EXCLUDED."LicenseState",
        "Name" = EXCLUDED."Name",
        "ProductId" = EXCLUDED."ProductId",
        "SerialNumber" = EXCLUDED."SerialNumber",
        "VIN" = EXCLUDED."VIN",
        "EntityStatus" = EXCLUDED."EntityStatus",
        "TmpTrailerGeotabId" = EXCLUDED."TmpTrailerGeotabId",
        "TmpTrailerId" = EXCLUDED."TmpTrailerId",
        "RecordLastChangedUtc" = EXCLUDED."RecordLastChangedUtc"
    WHERE
        d."GeotabId" IS DISTINCT FROM EXCLUDED."GeotabId"
        OR d."ActiveFrom" IS DISTINCT FROM EXCLUDED."ActiveFrom"
        OR d."ActiveTo" IS DISTINCT FROM EXCLUDED."ActiveTo"
        OR d."Comment" IS DISTINCT FROM EXCLUDED."Comment"
        OR d."CustomProperties" IS DISTINCT FROM EXCLUDED."CustomProperties"
        OR d."DeviceType" IS DISTINCT FROM EXCLUDED."DeviceType"
        OR d."Groups" IS DISTINCT FROM EXCLUDED."Groups"
        OR d."LicensePlate" IS DISTINCT FROM EXCLUDED."LicensePlate"
        OR d."LicenseState" IS DISTINCT FROM EXCLUDED."LicenseState"
        OR d."Name" IS DISTINCT FROM EXCLUDED."Name"
        OR d."ProductId" IS DISTINCT FROM EXCLUDED."ProductId"
        OR d."SerialNumber" IS DISTINCT FROM EXCLUDED."SerialNumber"
        OR d."VIN" IS DISTINCT FROM EXCLUDED."VIN"
        OR d."EntityStatus" IS DISTINCT FROM EXCLUDED."EntityStatus"
        OR d."TmpTrailerGeotabId" IS DISTINCT FROM EXCLUDED."TmpTrailerGeotabId"
        OR d."TmpTrailerId" IS DISTINCT FROM EXCLUDED."TmpTrailerId";
        -- RecordLastChangedUtc not evaluated as it should never match.

    -- If "SetEntityStatusDeletedForMissingDevices" is true, set the EntityStatus to 0 (Deleted) for any records
    -- in the Devices2 table for which there is no corresponding record with the same id in the stg_Devices2
    -- table:
    -- - only if stg_Devices2 holds rows: a merge repeated after one that already ran (a commit retried because
    --   its outcome was unknown) finds nothing staged, and would otherwise mark every record deleted;
    -- - only records not already deleted, so that a deleted record's RecordLastChangedUtc is when its deletion
    --   was detected;
    -- - never the sentinel record (id -1), which no feed returns.
    IF "SetEntityStatusDeletedForMissingDevices" AND EXISTS (SELECT 1 FROM public."stg_Devices2") THEN
        UPDATE public."Devices2" d
        SET "EntityStatus" = 0,
            "RecordLastChangedUtc" = clock_timestamp() AT TIME ZONE 'UTC'
        WHERE NOT EXISTS (
            SELECT 1 FROM public."stg_Devices2" s WHERE s."id" = d."id"
        )
        AND d."EntityStatus" <> 0
        AND d."id" <> -1;
    END IF;

    TRUNCATE TABLE public."stg_Devices2";
    DROP TABLE "TMP_DeduplicatedStaging";
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_Devices2"(boolean) OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_Devices2"(boolean) TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_Devices2"(boolean) FROM PUBLIC;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Add EngineHours and Odometer columns to Trips2 and stg_Trips2:
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'Trips2' AND column_name = 'EngineHours') THEN
        ALTER TABLE public."Trips2" ADD COLUMN "EngineHours" double precision NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'Trips2' AND column_name = 'Odometer') THEN
        ALTER TABLE public."Trips2" ADD COLUMN "Odometer" double precision NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'stg_Trips2' AND column_name = 'EngineHours') THEN
        ALTER TABLE public."stg_Trips2" ADD COLUMN "EngineHours" double precision NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'stg_Trips2' AND column_name = 'Odometer') THEN
        ALTER TABLE public."stg_Trips2" ADD COLUMN "Odometer" double precision NULL;
    END IF;
END $$;

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Update spMerge_stg_Trips2 function:
CREATE OR REPLACE FUNCTION public."spMerge_stg_Trips2"(
	)
    RETURNS void
    LANGUAGE 'plpgsql'
    COST 100
    VOLATILE PARALLEL UNSAFE
AS $BODY$
-- ==========================================================================================
-- Description:
--	 Upserts records from the stg_Trips2 staging table to the Trips2 table and then
--	 truncates the staging table. A Trip is matched on DeviceId + Start, whatever its
--	 stored EntityStatus, and its EntityStatus is set from DeletedDateTime: 0 (Deleted)
--	 when the Trip has been deleted in MyGeotab, otherwise 1 (Active).
--
-- Notes:
--   - No transaction used as application should manage the transaction.
--   - The staged Trips are merged one Trips2 partition period (month, week or day, as
--     recorded in DBPartitionInfo2) at a time, with that period's bounds passed as
--     literals. Under the partitions spManagePartitions creates, only the partitions
--     holding staged Trips are then scanned and locked.
-- ==========================================================================================
DECLARE
    partition_unit text;
    period_start public."Trips2"."Start"%TYPE;
    period_start_literal text;
    period_end_literal text;
    period_end_operator text;
BEGIN
    -- De-duplicate staging table by selecting the latest record per natural key (DeviceId, Start).
	-- Uses DISTINCT ON to keep only the latest record per DeviceId + Start.
	-- Of two staged records with the same RecordLastChangedUtc, the one staged later (higher
	-- "id") is kept: staging rows are written in feed order, and the identity numbers them in
	-- that order.
    DROP TABLE IF EXISTS "TMP_DeduplicatedStaging";
    CREATE TEMP TABLE "TMP_DeduplicatedStaging" AS
	SELECT DISTINCT ON ("DeviceId", "Start") *
	FROM public."stg_Trips2"
	ORDER BY "DeviceId", "Start", "RecordLastChangedUtc" DESC, "id" DESC;
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("DeviceId", "Start");
    -- Each partition period below reads its own staged Trips by Start.
    CREATE INDEX ON "TMP_DeduplicatedStaging" ("Start");

    -- EntityStatus is derived from DeletedDateTime, not taken from staging.
    UPDATE "TMP_DeduplicatedStaging"
    SET "EntityStatus" = CASE WHEN "DeletedDateTime" IS NULL THEN 1 ELSE 0 END
    WHERE "EntityStatus" IS DISTINCT FROM CASE WHEN "DeletedDateTime" IS NULL THEN 1 ELSE 0 END;
    ANALYZE "TMP_DeduplicatedStaging" ("DeviceId", "Start", "EntityStatus");

    -- The partition period. The partitions spManagePartitions creates start at the beginning
    -- of a month, a week (Monday) or a day, so each period below falls within one of them.
    -- Under any other partitioning a period may span several partitions; the result is the
    -- same. If no interval is recorded, a day is used: it is correct for any interval.
    SELECT CASE "InitialPartitionInterval"
               WHEN 'monthly' THEN 'month'
               WHEN 'weekly' THEN 'week'
               ELSE 'day'
           END
    INTO partition_unit
    FROM public."DBPartitionInfo2"
    ORDER BY "RecordCreationTimeUtc"
    LIMIT 1;
    partition_unit := COALESCE(partition_unit, 'day');

    FOR period_start IN
        SELECT DISTINCT date_trunc(partition_unit, "Start")
        FROM "TMP_DeduplicatedStaging"
        ORDER BY 1
    LOOP
        IF isfinite(period_start) THEN
            period_start_literal := to_char(period_start, 'YYYY-MM-DD HH24:MI:SS.US');
            period_end_literal := to_char(period_start + ('1 ' || partition_unit)::interval, 'YYYY-MM-DD HH24:MI:SS.US');
            period_end_operator := '<';
        ELSE
            -- A Start of -infinity or infinity is a period of its own.
            period_start_literal := period_start::text;
            period_end_literal := period_start_literal;
            period_end_operator := '<=';
        END IF;

        -- Update existing Trips. One row per Trip is updated: the row that already has the
        -- derived EntityStatus or, if none has, the Trip's newest row. The unique key allows
        -- one row per DeviceId + Start + EntityStatus, so a Trip with two rows (possible after
        -- a hand-made change) never has two rows updated or a status that another row has.
        EXECUTE format($sql$
        UPDATE public."Trips2" AS d
        SET
            -- "id" is database-generated on insert.
            -- "GeotabId" is NOT a unique identifier for a Trip and each update
            -- for a Trip will have a different "GeotabId".
            -- "DeviceId" and "Start" excluded since they are the key for matching.
            "GeotabId" = s."GeotabId",
            "AfterHoursDistance" = s."AfterHoursDistance",
            "AfterHoursDrivingDurationTicks" = s."AfterHoursDrivingDurationTicks",
            "AfterHoursEnd" = s."AfterHoursEnd",
            "AfterHoursStart" = s."AfterHoursStart",
            "AfterHoursStopDurationTicks" = s."AfterHoursStopDurationTicks",
            "AverageSpeed" = s."AverageSpeed",
            "DeletedDateTime" = s."DeletedDateTime",
            "Distance" = s."Distance",
            "DriverId" = s."DriverId",
            "DrivingDurationTicks" = s."DrivingDurationTicks",
            "EngineHours" = s."EngineHours",
            "IdlingDurationTicks" = s."IdlingDurationTicks",
            "MaximumSpeed" = s."MaximumSpeed",
            "NextTripStart" = s."NextTripStart",
            "Odometer" = s."Odometer",
            "SpeedRange1" = s."SpeedRange1",
            "SpeedRange1DurationTicks" = s."SpeedRange1DurationTicks",
            "SpeedRange2" = s."SpeedRange2",
            "SpeedRange2DurationTicks" = s."SpeedRange2DurationTicks",
            "SpeedRange3" = s."SpeedRange3",
            "SpeedRange3DurationTicks" = s."SpeedRange3DurationTicks",
            "Stop" = s."Stop",
            "StopDurationTicks" = s."StopDurationTicks",
            "StopPointX" = s."StopPointX",
            "StopPointY" = s."StopPointY",
            "WorkDistance" = s."WorkDistance",
            "WorkDrivingDurationTicks" = s."WorkDrivingDurationTicks",
            "WorkStopDurationTicks" = s."WorkStopDurationTicks",
            "EntityStatus" = s."EntityStatus",
            "RecordLastChangedUtc" = s."RecordLastChangedUtc"
        FROM (
            SELECT DISTINCT ON (st."DeviceId", st."Start") st.*, t."id" AS "TargetId"
            FROM "TMP_DeduplicatedStaging" st
            JOIN public."Trips2" t
                ON t."DeviceId" = st."DeviceId"
                AND t."Start" = st."Start"
                AND t."Start" >= %1$L::timestamp without time zone
                AND t."Start" %3$s %2$L::timestamp without time zone
            WHERE st."Start" >= %1$L::timestamp without time zone
                AND st."Start" %3$s %2$L::timestamp without time zone
            ORDER BY st."DeviceId", st."Start", (t."EntityStatus" = st."EntityStatus") DESC, t."id" DESC
        ) AS s
        WHERE d."id" = s."TargetId"
            AND d."Start" = s."Start"
            AND d."Start" >= %1$L::timestamp without time zone
            AND d."Start" %3$s %2$L::timestamp without time zone
            AND (
                d."GeotabId" IS DISTINCT FROM s."GeotabId"
                OR d."AfterHoursDistance" IS DISTINCT FROM s."AfterHoursDistance"
                OR d."AfterHoursDrivingDurationTicks" IS DISTINCT FROM s."AfterHoursDrivingDurationTicks"
                OR d."AfterHoursEnd" IS DISTINCT FROM s."AfterHoursEnd"
                OR d."AfterHoursStart" IS DISTINCT FROM s."AfterHoursStart"
                OR d."AfterHoursStopDurationTicks" IS DISTINCT FROM s."AfterHoursStopDurationTicks"
                OR d."AverageSpeed" IS DISTINCT FROM s."AverageSpeed"
                OR d."DeletedDateTime" IS DISTINCT FROM s."DeletedDateTime"
                OR d."Distance" IS DISTINCT FROM s."Distance"
                OR d."DriverId" IS DISTINCT FROM s."DriverId"
                OR d."DrivingDurationTicks" IS DISTINCT FROM s."DrivingDurationTicks"
                OR d."EngineHours" IS DISTINCT FROM s."EngineHours"
                OR d."IdlingDurationTicks" IS DISTINCT FROM s."IdlingDurationTicks"
                OR d."MaximumSpeed" IS DISTINCT FROM s."MaximumSpeed"
                OR d."NextTripStart" IS DISTINCT FROM s."NextTripStart"
                OR d."Odometer" IS DISTINCT FROM s."Odometer"
                OR d."SpeedRange1" IS DISTINCT FROM s."SpeedRange1"
                OR d."SpeedRange1DurationTicks" IS DISTINCT FROM s."SpeedRange1DurationTicks"
                OR d."SpeedRange2" IS DISTINCT FROM s."SpeedRange2"
                OR d."SpeedRange2DurationTicks" IS DISTINCT FROM s."SpeedRange2DurationTicks"
                OR d."SpeedRange3" IS DISTINCT FROM s."SpeedRange3"
                OR d."SpeedRange3DurationTicks" IS DISTINCT FROM s."SpeedRange3DurationTicks"
                OR d."Stop" IS DISTINCT FROM s."Stop"
                OR d."StopDurationTicks" IS DISTINCT FROM s."StopDurationTicks"
                OR d."StopPointX" IS DISTINCT FROM s."StopPointX"
                OR d."StopPointY" IS DISTINCT FROM s."StopPointY"
                OR d."WorkDistance" IS DISTINCT FROM s."WorkDistance"
                OR d."WorkDrivingDurationTicks" IS DISTINCT FROM s."WorkDrivingDurationTicks"
                OR d."WorkStopDurationTicks" IS DISTINCT FROM s."WorkStopDurationTicks"
                OR d."EntityStatus" IS DISTINCT FROM s."EntityStatus"
                -- RecordLastChangedUtc not evaluated as it should never match.
            )
        $sql$, period_start_literal, period_end_literal, period_end_operator);

        -- Insert new Trips. A staged Trip that is already stored has, after the update above, a row
        -- with its DeviceId, Start and derived EntityStatus, so the unique key skips it (and uses up
        -- an id from the sequence, as the upsert before 5.3.0.0 did). Not a NOT EXISTS on Trips2: on
        -- statistics that say the partition is empty, as they do after a clear once autovacuum has
        -- removed the deleted rows, PostgreSQL 14 and later planned that as a scan of the partition
        -- for every staged Trip, reading every page the statement had written so far.
        EXECUTE format($sql$
        INSERT INTO public."Trips2" (
            "GeotabId",
            "AfterHoursDistance",
            "AfterHoursDrivingDurationTicks",
            "AfterHoursEnd",
            "AfterHoursStart",
            "AfterHoursStopDurationTicks",
            "AverageSpeed",
            "DeletedDateTime",
            "DeviceId",
            "Distance",
            "DriverId",
            "DrivingDurationTicks",
            "EngineHours",
            "IdlingDurationTicks",
            "MaximumSpeed",
            "NextTripStart",
            "Odometer",
            "SpeedRange1",
            "SpeedRange1DurationTicks",
            "SpeedRange2",
            "SpeedRange2DurationTicks",
            "SpeedRange3",
            "SpeedRange3DurationTicks",
            "Start",
            "Stop",
            "StopDurationTicks",
            "StopPointX",
            "StopPointY",
            "WorkDistance",
            "WorkDrivingDurationTicks",
            "WorkStopDurationTicks",
            "EntityStatus",
            "RecordLastChangedUtc"
        )
        SELECT
            s."GeotabId",
            s."AfterHoursDistance",
            s."AfterHoursDrivingDurationTicks",
            s."AfterHoursEnd",
            s."AfterHoursStart",
            s."AfterHoursStopDurationTicks",
            s."AverageSpeed",
            s."DeletedDateTime",
            s."DeviceId",
            s."Distance",
            s."DriverId",
            s."DrivingDurationTicks",
            s."EngineHours",
            s."IdlingDurationTicks",
            s."MaximumSpeed",
            s."NextTripStart",
            s."Odometer",
            s."SpeedRange1",
            s."SpeedRange1DurationTicks",
            s."SpeedRange2",
            s."SpeedRange2DurationTicks",
            s."SpeedRange3",
            s."SpeedRange3DurationTicks",
            s."Start",
            s."Stop",
            s."StopDurationTicks",
            s."StopPointX",
            s."StopPointY",
            s."WorkDistance",
            s."WorkDrivingDurationTicks",
            s."WorkStopDurationTicks",
            s."EntityStatus",
            s."RecordLastChangedUtc"
        FROM "TMP_DeduplicatedStaging" s
        WHERE s."Start" >= %1$L::timestamp without time zone
            AND s."Start" %3$s %2$L::timestamp without time zone
        ON CONFLICT ("DeviceId", "Start", "EntityStatus") DO NOTHING
        $sql$, period_start_literal, period_end_literal, period_end_operator);
    END LOOP;

    -- Clear staging table.
    TRUNCATE TABLE public."stg_Trips2";

    -- Drop temporary table.
    DROP TABLE "TMP_DeduplicatedStaging";
END;
$BODY$;

ALTER FUNCTION public."spMerge_stg_Trips2"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."spMerge_stg_Trips2"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."spMerge_stg_Trips2"() FROM PUBLIC;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<

-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Create AuditLogs2 table:
CREATE TABLE public."AuditLogs2" (
    "id" uuid NOT NULL,
    "GeotabId" character varying(50) NOT NULL,
    "Comment" text NULL,
    "DateTime" timestamp without time zone NOT NULL,
    "Name" character varying(255) NULL,
    "UserName" character varying(255) NULL,
    "Version" bigint NULL,
    "RecordCreationTimeUtc" timestamp without time zone NOT NULL
) PARTITION BY RANGE ("DateTime");

ALTER TABLE public."AuditLogs2" OWNER TO geotabadapter_client;

ALTER TABLE ONLY public."AuditLogs2"
    ADD CONSTRAINT "PK_AuditLogs2" PRIMARY KEY ("id", "DateTime");
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<
/*** [END] Version 4.1.0.0 Updates ***/


/*** [START] Version 4.1.2.0 Updates ***/
-- >>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>
-- Grant execute permission on pgstattuple function to geotabadapter_client.
-- Required for vwStatsForLevel2DBMaintenance (Level 2 database maintenance).
-- GitHub issue #25.
GRANT EXECUTE ON FUNCTION public.pgstattuple(regclass) TO geotabadapter_client;
-- <<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<<
/*** [END] Version 4.1.2.0 Updates ***/



/*** [START] Version 5.0.0.0 Updates ***/
-- No MyGeotab API Adapter schema changes in this version. The Geotab DIG Adapter
-- was introduced as a new component of the solution in version 5.0.0.0.
/*** [END] Version 5.0.0.0 Updates ***/



/*** [START] Version 5.1.0.0 Updates ***/
-- Added ShipmentLogs2 and stg_ShipmentLogs2 tables and the spMerge_stg_ShipmentLogs2
-- function to support the new ShipmentLog feed (see objects created above).
/*** [END] Version 5.1.0.0 Updates ***/



/*** [START] Version 5.2.0.0 Updates ***/
-- Changes covered by PG_0.0.0.1_spManagePartitions.sql and
-- PG_5.2.0.0_spManagePartitionsSchemaScoping.sql. No need to include here - as
-- noted under version 3.14.0.0 above, this script does not carry the
-- spManagePartitions function.
/*** [END] Version 5.2.0.0 Updates ***/



/*** [START] Version 5.3.0.0 Updates ***/
-- Two columns and two indexes are renamed in this version, in place above:
-- RecordCreationTimeUtc becomes RecordLastChangedUtc on DutyStatusLogs2 and
-- stg_DutyStatusLogs2, and so do their IX_..._RecordCreationTimeUtc indexes.
-- The merge always overwrote the column on update, so it already held the time
-- of each row's last change; spMerge_stg_DutyStatusLogs2 uses the new name.
-- Indexes are added with each table's other indexes above: IX_DiagnosticIds2_GeotabId
-- on DiagnosticIds2 (GeotabId), and DBPartitionInfo2's primary key and
-- IX_DBPartitionInfo2_RecordCreationTimeUtc. Added below: the index
-- IX_ExceptionEvents2_RuleGeotabId_Filtered, the table ExceptionEvents2PendingRules, and
-- nine keys tables (one per partitioned table with a merge; see the note that opens
-- them); no other tables are added or removed. Also in
-- place above, in each function's last definition: the soft delete of the seven
-- reference-table merges (spMerge_stg_Devices2, spMerge_stg_Users2,
-- spMerge_stg_Zones2, spMerge_stg_ZoneTypes2, spMerge_stg_Groups2,
-- spMerge_stg_Rules2 and spMerge_stg_Diagnostics2) runs only when its staging
-- table holds rows, leaves rows already deleted alone, and never marks the
-- sentinel rows deleted. And spMerge_stg_DVIRLogs2 and spMerge_stg_DVIRDefects2
-- stamp the defects and remarks they re-attach under a moved log or defect with
-- the staged parent's RecordLastChangedUtc, rather than keeping their old stamps.
-- spMerge_stg_Trips2 sets EntityStatus from DeletedDateTime, matches a trip on
-- DeviceId + Start alone, and of two staged records with the same
-- RecordLastChangedUtc keeps the one staged later. spManagePartitions starts
-- each table's partition
-- creation at the table's newest partition, so retired periods are not created
-- again, and creates partitions in batches of at most MaxPartitionsToCreate (a
-- new third argument, default 180) per call, returning TRUE while more remain: in
-- PG_0.0.0.1_spManagePartitions.sql, which a new installation runs (as noted
-- under version 3.14.0.0 above, this script does not carry that function).
-- DBPartitionInfo2's key and index were in this script up to version 3.5.0.0 and
-- are again; an installation through the upgrade scripts always had them.
-- The merges of the nine partitioned tables with keys tables (spMerge_stg_ChargeEvents2,
-- spMerge_stg_DriverChanges2, spMerge_stg_DutyStatusLogs2, spMerge_stg_DVIRLogs2,
-- spMerge_stg_DVIRDefects2, spMerge_stg_DVIRDefectRemarks2,
-- spMerge_stg_ExceptionEvents2, spMerge_stg_FuelAndEnergyUsed2 and
-- spMerge_stg_ShipmentLogs2), in place above, find a record whose partition key
-- changed through its table's keys table, and delete its old version by its full
-- primary key, so a batch no longer reads every partition; the DVIR merges also
-- find and delete the defects and remarks they re-attach by their full keys.
-- spStatusData2WithLagLeadLongLatBatch and spFaultData2WithLagLeadLongLatBatch find each
-- device's first and last log record by two lookups rather than by aggregating every log
-- record from the oldest unprocessed record on; the records they return are unchanged.
-- The UnknownDriverId sentinel row (Users2 id -3), above, has FirstName 'Unknown', as in the
-- SQL Server script; it had 'No'.
-- vwStatsForLevel1DBMaintenance and vwStatsForLevel2DBMaintenance, above, leave out the
-- tables whose names begin with stg_ (the staging tables), which each merge empties, so
-- Level 1 maintenance no longer analyzes or vacuums them and Level 2 no longer rebuilds
-- their indexes.
-- PG_5.3.0.0_Upgrade.sql applies the same changes to an existing database, and
-- makes active again any sentinel row an earlier version marked deleted.
-- ExceptionEvents2 keeps each event's rule GeotabId in the new column "RuleGeotabId",
-- and spMerge_stg_ExceptionEvents2 writes it. An event merged before its rule reaches
-- Rules2 is saved with a null "RuleId"; the merge records its rule in the new table
-- ExceptionEvents2PendingRules, and the new function spResolveExceptionEvents2RuleIds,
-- which the adapter runs after each merge, fills in the "RuleId" once the rule is in
-- Rules2 - all in place above. The partial index that function reads is created here,
-- after version 3.12.0.0 made "RuleId", which its predicate names, nullable, as the SQL
-- Server script does.
CREATE INDEX "IX_ExceptionEvents2_RuleGeotabId_Filtered" ON ONLY public."ExceptionEvents2" USING btree ("RuleGeotabId") WHERE (("RuleId" IS NULL) AND ("RuleGeotabId" IS NOT NULL));

-- [START] Keys tables of the partitioned tables with merges
-- Each partitioned table that the adapter writes through a merge has a keys table,
-- keys_<table>, holding the id and the partition key of every row. The merge finds a
-- record whose partition key changed (a "mover") with one primary-key lookup there,
-- rather than by reading every partition for its id; PostgreSQL has no index across
-- partitions. Triggers on the partitioned table keep the keys table current for every
-- INSERT, DELETE and TRUNCATE through the table, and refuse an UPDATE of the partition
-- key. A key left behind (by a DETACH or DROP of a partition, say) is harmless. A row
-- without its key is not: rows written straight into a partition, with the triggers
-- disabled, or brought in by ATTACH PARTITION get no key, and a merge would then keep
-- a mover's old version. The merges refuse to run while the triggers are disabled.
-- The adapter's README says how to re-sync a keys table after an ATTACH PARTITION.

-- Shared by the keys tables' triggers. Each trigger passes its keys table and the
-- partition key column as arguments: TG_ARGV[0] and TG_ARGV[1].
CREATE FUNCTION public."fnKeys_AfterInsert"() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
    AS $$
-- ==========================================================================================
-- Description:
--   Statement-level AFTER INSERT trigger on a partitioned table: records the id and
--   partition key of every inserted row in the table's keys table. A row already
--   recorded under another key gets the new one. If one statement inserts an id
--   under two keys, the later key is kept.
--   Runs with its owner's rights (SECURITY DEFINER), so that a role allowed to write
--   the table keeps its keys without any right on the keys table.
-- ==========================================================================================
BEGIN
    -- Only as the keys trigger of its own table, so that its owner's rights reach
    -- nothing else.
    IF TG_TABLE_SCHEMA <> 'public' OR TG_ARGV[0] IS DISTINCT FROM 'keys_' || TG_TABLE_NAME THEN
        RAISE EXCEPTION '% may only be the keys trigger of a table in public, writing that table''s keys table.',
            TG_NAME;
    END IF;
    EXECUTE format(
        'INSERT INTO public.%1$I AS k ("id", %2$I) '
        'SELECT DISTINCT ON (n."id") n."id", n.%2$I FROM "NewRows" n ORDER BY n."id", n.%2$I DESC '
        'ON CONFLICT ("id") DO UPDATE SET %2$I = EXCLUDED.%2$I '
        'WHERE k.%2$I IS DISTINCT FROM EXCLUDED.%2$I',
        TG_ARGV[0], TG_ARGV[1]);
    RETURN NULL;
END;
$$;

ALTER FUNCTION public."fnKeys_AfterInsert"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."fnKeys_AfterInsert"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."fnKeys_AfterInsert"() FROM PUBLIC;

CREATE FUNCTION public."fnKeys_AfterDelete"() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
    AS $$
-- ==========================================================================================
-- Description:
--   Statement-level AFTER DELETE trigger on a partitioned table: removes the keys of
--   the deleted rows from the table's keys table.
--   Runs with its owner's rights (SECURITY DEFINER), so that a role allowed to write
--   the table keeps its keys without any right on the keys table.
-- ==========================================================================================
BEGIN
    -- Only as the keys trigger of its own table, so that its owner's rights reach
    -- nothing else.
    IF TG_TABLE_SCHEMA <> 'public' OR TG_ARGV[0] IS DISTINCT FROM 'keys_' || TG_TABLE_NAME THEN
        RAISE EXCEPTION '% may only be the keys trigger of a table in public, writing that table''s keys table.',
            TG_NAME;
    END IF;
    EXECUTE format(
        'DELETE FROM public.%1$I AS k USING "OldRows" o '
        'WHERE k."id" = o."id" AND k.%2$I = o.%2$I',
        TG_ARGV[0], TG_ARGV[1]);
    RETURN NULL;
END;
$$;

ALTER FUNCTION public."fnKeys_AfterDelete"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."fnKeys_AfterDelete"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."fnKeys_AfterDelete"() FROM PUBLIC;

CREATE FUNCTION public."fnKeys_AfterTruncate"() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
    AS $$
-- ==========================================================================================
-- Description:
--   Statement-level AFTER TRUNCATE trigger on a partitioned table: empties the table's
--   keys table.
--   Runs with its owner's rights (SECURITY DEFINER), so that a role allowed to write
--   the table keeps its keys without any right on the keys table.
-- ==========================================================================================
BEGIN
    -- Only as the keys trigger of its own table, so that its owner's rights reach
    -- nothing else.
    IF TG_TABLE_SCHEMA <> 'public' OR TG_ARGV[0] IS DISTINCT FROM 'keys_' || TG_TABLE_NAME THEN
        RAISE EXCEPTION '% may only be the keys trigger of a table in public, writing that table''s keys table.',
            TG_NAME;
    END IF;
    EXECUTE format('TRUNCATE TABLE public.%I', TG_ARGV[0]);
    RETURN NULL;
END;
$$;

ALTER FUNCTION public."fnKeys_AfterTruncate"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."fnKeys_AfterTruncate"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."fnKeys_AfterTruncate"() FROM PUBLIC;

CREATE FUNCTION public."fnKeys_BeforeKeyUpdate"() RETURNS trigger
    LANGUAGE plpgsql SECURITY INVOKER
    AS $$
-- ==========================================================================================
-- Description:
--   Row-level BEFORE UPDATE OF <partition key> trigger: refuses an UPDATE that changes
--   a row's partition key. The keys table could not follow such an update (an UPDATE
--   that moves a row to another partition fires no row-level AFTER UPDATE trigger on
--   the table), and a merge would then keep the row's old version. The merges change a
--   partition key by deleting the old version and inserting the new one.
-- ==========================================================================================
BEGIN
    IF NOT (to_jsonb(NEW) ? TG_ARGV[1]) THEN
        RAISE EXCEPTION 'The keys trigger % on % names a column, %, that the table does not have.',
            TG_NAME, TG_TABLE_NAME, TG_ARGV[1];
    END IF;
    IF (to_jsonb(NEW) -> TG_ARGV[1]) IS DISTINCT FROM (to_jsonb(OLD) -> TG_ARGV[1]) THEN
        RAISE EXCEPTION 'An UPDATE may not change %.%: delete the row and insert it again instead.',
            substr(TG_ARGV[0], 6), TG_ARGV[1]
            USING ERRCODE = 'feature_not_supported';
    END IF;
    RETURN NEW;
END;
$$;

ALTER FUNCTION public."fnKeys_BeforeKeyUpdate"() OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."fnKeys_BeforeKeyUpdate"() TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."fnKeys_BeforeKeyUpdate"() FROM PUBLIC;

CREATE FUNCTION public."fnKeys_AssertMaintained"("TableName" text) RETURNS void
    LANGUAGE plpgsql SECURITY INVOKER
    AS $$
-- ==========================================================================================
-- Description:
--   Called by a merge before it relies on a keys table. Raises an error unless the
--   table's keys are being maintained: its four keys triggers exist and are enabled,
--   on every partition too for the row-level one, and the session's
--   session_replication_role is "origin" (in "replica" mode the triggers do not fire).
-- ==========================================================================================
DECLARE
    "EnabledCount" integer;
    "DisabledClones" integer;
BEGIN
    IF current_setting('session_replication_role') <> 'origin' THEN
        RAISE EXCEPTION 'The keys of % are not maintained while session_replication_role is %; set it to origin.',
            "TableName", current_setting('session_replication_role')
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    SELECT count(*) INTO "EnabledCount"
    FROM pg_catalog.pg_trigger t
    WHERE t.tgrelid = format('public.%I', "TableName")::regclass
      AND t.tgname IN ('TR_' || "TableName" || '_Keys_AfterInsert', 'TR_' || "TableName" || '_Keys_AfterDelete',
                       'TR_' || "TableName" || '_Keys_AfterTruncate', 'TR_' || "TableName" || '_Keys_BeforeKeyUpdate')
      AND t.tgenabled IN ('O', 'A');

    IF "EnabledCount" <> 4 THEN
        RAISE EXCEPTION 'The keys triggers on % are missing or disabled (% of 4 enabled); enable them, then re-sync keys_% as the upgrade guide describes.',
            "TableName", "EnabledCount", "TableName"
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- The row-level trigger is cloned onto each partition, and a clone can be
    -- disabled on its own.
    SELECT count(*) INTO "DisabledClones"
    FROM pg_catalog.pg_trigger p
    JOIN pg_catalog.pg_trigger c ON c.tgparentid = p.oid
    WHERE p.tgrelid = format('public.%I', "TableName")::regclass
      AND p.tgname = 'TR_' || "TableName" || '_Keys_BeforeKeyUpdate'
      AND c.tgenabled NOT IN ('O', 'A');

    IF "DisabledClones" > 0 THEN
        RAISE EXCEPTION 'The keys trigger TR_%_Keys_BeforeKeyUpdate is disabled on % partition(s) of %; enable it there, then re-sync keys_% as the upgrade guide describes.',
            "TableName", "DisabledClones", "TableName", "TableName"
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;
END;
$$;

ALTER FUNCTION public."fnKeys_AssertMaintained"(text) OWNER TO geotabadapter_client;
GRANT EXECUTE ON FUNCTION public."fnKeys_AssertMaintained"(text) TO geotabadapter_client;
REVOKE ALL ON FUNCTION public."fnKeys_AssertMaintained"(text) FROM PUBLIC;

-- keys_ChargeEvents2: the id and partition key (StartTime) of every ChargeEvents2 row.
CREATE TABLE public."keys_ChargeEvents2" (
    "id" uuid NOT NULL,
    "StartTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_ChargeEvents2" OWNER TO geotabadapter_client;

ALTER TABLE ONLY public."keys_ChargeEvents2"
    ADD CONSTRAINT "PK_keys_ChargeEvents2" PRIMARY KEY ("id") INCLUDE ("StartTime");

CREATE TRIGGER "TR_ChargeEvents2_Keys_AfterInsert" AFTER INSERT ON public."ChargeEvents2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_ChargeEvents2', 'StartTime');

CREATE TRIGGER "TR_ChargeEvents2_Keys_AfterDelete" AFTER DELETE ON public."ChargeEvents2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_ChargeEvents2', 'StartTime');

CREATE TRIGGER "TR_ChargeEvents2_Keys_AfterTruncate" AFTER TRUNCATE ON public."ChargeEvents2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_ChargeEvents2', 'StartTime');

CREATE TRIGGER "TR_ChargeEvents2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "StartTime" ON public."ChargeEvents2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_ChargeEvents2', 'StartTime');

-- keys_DriverChanges2: the id and partition key (DateTime) of every DriverChanges2 row.
CREATE TABLE public."keys_DriverChanges2" (
    "id" uuid NOT NULL,
    "DateTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_DriverChanges2" OWNER TO geotabadapter_client;

ALTER TABLE ONLY public."keys_DriverChanges2"
    ADD CONSTRAINT "PK_keys_DriverChanges2" PRIMARY KEY ("id") INCLUDE ("DateTime");

CREATE TRIGGER "TR_DriverChanges2_Keys_AfterInsert" AFTER INSERT ON public."DriverChanges2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_DriverChanges2', 'DateTime');

CREATE TRIGGER "TR_DriverChanges2_Keys_AfterDelete" AFTER DELETE ON public."DriverChanges2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_DriverChanges2', 'DateTime');

CREATE TRIGGER "TR_DriverChanges2_Keys_AfterTruncate" AFTER TRUNCATE ON public."DriverChanges2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_DriverChanges2', 'DateTime');

CREATE TRIGGER "TR_DriverChanges2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "DateTime" ON public."DriverChanges2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_DriverChanges2', 'DateTime');

-- keys_DutyStatusLogs2: the id and partition key (DateTime) of every DutyStatusLogs2 row.
CREATE TABLE public."keys_DutyStatusLogs2" (
    "id" uuid NOT NULL,
    "DateTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_DutyStatusLogs2" OWNER TO geotabadapter_client;

ALTER TABLE ONLY public."keys_DutyStatusLogs2"
    ADD CONSTRAINT "PK_keys_DutyStatusLogs2" PRIMARY KEY ("id") INCLUDE ("DateTime");

CREATE TRIGGER "TR_DutyStatusLogs2_Keys_AfterInsert" AFTER INSERT ON public."DutyStatusLogs2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_DutyStatusLogs2', 'DateTime');

CREATE TRIGGER "TR_DutyStatusLogs2_Keys_AfterDelete" AFTER DELETE ON public."DutyStatusLogs2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_DutyStatusLogs2', 'DateTime');

CREATE TRIGGER "TR_DutyStatusLogs2_Keys_AfterTruncate" AFTER TRUNCATE ON public."DutyStatusLogs2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_DutyStatusLogs2', 'DateTime');

CREATE TRIGGER "TR_DutyStatusLogs2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "DateTime" ON public."DutyStatusLogs2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_DutyStatusLogs2', 'DateTime');

-- keys_DVIRLogs2: the id and partition key (DateTime) of every DVIRLogs2 row.
CREATE TABLE public."keys_DVIRLogs2" (
    "id" uuid NOT NULL,
    "DateTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_DVIRLogs2" OWNER TO geotabadapter_client;

ALTER TABLE ONLY public."keys_DVIRLogs2"
    ADD CONSTRAINT "PK_keys_DVIRLogs2" PRIMARY KEY ("id") INCLUDE ("DateTime");

CREATE TRIGGER "TR_DVIRLogs2_Keys_AfterInsert" AFTER INSERT ON public."DVIRLogs2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_DVIRLogs2', 'DateTime');

CREATE TRIGGER "TR_DVIRLogs2_Keys_AfterDelete" AFTER DELETE ON public."DVIRLogs2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_DVIRLogs2', 'DateTime');

CREATE TRIGGER "TR_DVIRLogs2_Keys_AfterTruncate" AFTER TRUNCATE ON public."DVIRLogs2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_DVIRLogs2', 'DateTime');

CREATE TRIGGER "TR_DVIRLogs2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "DateTime" ON public."DVIRLogs2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_DVIRLogs2', 'DateTime');

-- keys_DVIRDefects2: the id and partition key (DVIRLogDateTime) of every DVIRDefects2 row.
CREATE TABLE public."keys_DVIRDefects2" (
    "id" uuid NOT NULL,
    "DVIRLogDateTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_DVIRDefects2" OWNER TO geotabadapter_client;

ALTER TABLE ONLY public."keys_DVIRDefects2"
    ADD CONSTRAINT "PK_keys_DVIRDefects2" PRIMARY KEY ("id") INCLUDE ("DVIRLogDateTime");

CREATE TRIGGER "TR_DVIRDefects2_Keys_AfterInsert" AFTER INSERT ON public."DVIRDefects2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_DVIRDefects2', 'DVIRLogDateTime');

CREATE TRIGGER "TR_DVIRDefects2_Keys_AfterDelete" AFTER DELETE ON public."DVIRDefects2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_DVIRDefects2', 'DVIRLogDateTime');

CREATE TRIGGER "TR_DVIRDefects2_Keys_AfterTruncate" AFTER TRUNCATE ON public."DVIRDefects2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_DVIRDefects2', 'DVIRLogDateTime');

CREATE TRIGGER "TR_DVIRDefects2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "DVIRLogDateTime" ON public."DVIRDefects2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_DVIRDefects2', 'DVIRLogDateTime');

-- keys_DVIRDefectRemarks2: the id and partition key (DVIRLogDateTime) of every DVIRDefectRemarks2 row.
CREATE TABLE public."keys_DVIRDefectRemarks2" (
    "id" uuid NOT NULL,
    "DVIRLogDateTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_DVIRDefectRemarks2" OWNER TO geotabadapter_client;

ALTER TABLE ONLY public."keys_DVIRDefectRemarks2"
    ADD CONSTRAINT "PK_keys_DVIRDefectRemarks2" PRIMARY KEY ("id") INCLUDE ("DVIRLogDateTime");

CREATE TRIGGER "TR_DVIRDefectRemarks2_Keys_AfterInsert" AFTER INSERT ON public."DVIRDefectRemarks2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_DVIRDefectRemarks2', 'DVIRLogDateTime');

CREATE TRIGGER "TR_DVIRDefectRemarks2_Keys_AfterDelete" AFTER DELETE ON public."DVIRDefectRemarks2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_DVIRDefectRemarks2', 'DVIRLogDateTime');

CREATE TRIGGER "TR_DVIRDefectRemarks2_Keys_AfterTruncate" AFTER TRUNCATE ON public."DVIRDefectRemarks2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_DVIRDefectRemarks2', 'DVIRLogDateTime');

CREATE TRIGGER "TR_DVIRDefectRemarks2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "DVIRLogDateTime" ON public."DVIRDefectRemarks2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_DVIRDefectRemarks2', 'DVIRLogDateTime');

-- keys_ExceptionEvents2: the id and partition key (ActiveFrom) of every ExceptionEvents2 row.
CREATE TABLE public."keys_ExceptionEvents2" (
    "id" uuid NOT NULL,
    "ActiveFrom" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_ExceptionEvents2" OWNER TO geotabadapter_client;

ALTER TABLE ONLY public."keys_ExceptionEvents2"
    ADD CONSTRAINT "PK_keys_ExceptionEvents2" PRIMARY KEY ("id") INCLUDE ("ActiveFrom");

CREATE TRIGGER "TR_ExceptionEvents2_Keys_AfterInsert" AFTER INSERT ON public."ExceptionEvents2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_ExceptionEvents2', 'ActiveFrom');

CREATE TRIGGER "TR_ExceptionEvents2_Keys_AfterDelete" AFTER DELETE ON public."ExceptionEvents2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_ExceptionEvents2', 'ActiveFrom');

CREATE TRIGGER "TR_ExceptionEvents2_Keys_AfterTruncate" AFTER TRUNCATE ON public."ExceptionEvents2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_ExceptionEvents2', 'ActiveFrom');

CREATE TRIGGER "TR_ExceptionEvents2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "ActiveFrom" ON public."ExceptionEvents2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_ExceptionEvents2', 'ActiveFrom');

-- keys_FuelAndEnergyUsed2: the id and partition key (DateTime) of every FuelAndEnergyUsed2 row.
CREATE TABLE public."keys_FuelAndEnergyUsed2" (
    "id" uuid NOT NULL,
    "DateTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_FuelAndEnergyUsed2" OWNER TO geotabadapter_client;

ALTER TABLE ONLY public."keys_FuelAndEnergyUsed2"
    ADD CONSTRAINT "PK_keys_FuelAndEnergyUsed2" PRIMARY KEY ("id") INCLUDE ("DateTime");

CREATE TRIGGER "TR_FuelAndEnergyUsed2_Keys_AfterInsert" AFTER INSERT ON public."FuelAndEnergyUsed2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_FuelAndEnergyUsed2', 'DateTime');

CREATE TRIGGER "TR_FuelAndEnergyUsed2_Keys_AfterDelete" AFTER DELETE ON public."FuelAndEnergyUsed2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_FuelAndEnergyUsed2', 'DateTime');

CREATE TRIGGER "TR_FuelAndEnergyUsed2_Keys_AfterTruncate" AFTER TRUNCATE ON public."FuelAndEnergyUsed2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_FuelAndEnergyUsed2', 'DateTime');

CREATE TRIGGER "TR_FuelAndEnergyUsed2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "DateTime" ON public."FuelAndEnergyUsed2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_FuelAndEnergyUsed2', 'DateTime');

-- keys_ShipmentLogs2: the id and partition key (DateTime) of every ShipmentLogs2 row.
CREATE TABLE public."keys_ShipmentLogs2" (
    "id" uuid NOT NULL,
    "DateTime" timestamp without time zone NOT NULL
);

ALTER TABLE public."keys_ShipmentLogs2" OWNER TO geotabadapter_client;

ALTER TABLE ONLY public."keys_ShipmentLogs2"
    ADD CONSTRAINT "PK_keys_ShipmentLogs2" PRIMARY KEY ("id") INCLUDE ("DateTime");

CREATE TRIGGER "TR_ShipmentLogs2_Keys_AfterInsert" AFTER INSERT ON public."ShipmentLogs2"
    REFERENCING NEW TABLE AS "NewRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterInsert"('keys_ShipmentLogs2', 'DateTime');

CREATE TRIGGER "TR_ShipmentLogs2_Keys_AfterDelete" AFTER DELETE ON public."ShipmentLogs2"
    REFERENCING OLD TABLE AS "OldRows"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterDelete"('keys_ShipmentLogs2', 'DateTime');

CREATE TRIGGER "TR_ShipmentLogs2_Keys_AfterTruncate" AFTER TRUNCATE ON public."ShipmentLogs2"
    FOR EACH STATEMENT EXECUTE FUNCTION public."fnKeys_AfterTruncate"('keys_ShipmentLogs2', 'DateTime');

CREATE TRIGGER "TR_ShipmentLogs2_Keys_BeforeKeyUpdate" BEFORE UPDATE OF "DateTime" ON public."ShipmentLogs2"
    FOR EACH ROW EXECUTE FUNCTION public."fnKeys_BeforeKeyUpdate"('keys_ShipmentLogs2', 'DateTime');
-- [END] Keys tables of the partitioned tables with merges

/*** [END] Version 5.3.0.0 Updates ***/



/*** [START] Database Version Update ***/
-- Insert a record into the MiddlewareVersionInfo2 table to reflect the current
-- database version.
INSERT INTO public."MiddlewareVersionInfo2" ("DatabaseVersion", "RecordCreationTimeUtc")
VALUES ('5.3.0.0', timezone('UTC', NOW()));
/*** [END] Database Version Update ***/
