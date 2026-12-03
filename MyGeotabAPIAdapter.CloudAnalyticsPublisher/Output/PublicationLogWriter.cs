namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// Writes a publication log file through an <see cref="IParquetFileBuilder"/>: one row per event, numbered from 1 in
    /// the order given, each carrying the file's log number, generation, token and source, with the footer of
    /// <see cref="FileFooter.ForLogFile"/>. Each event must carry what its kind needs: a <c>file</c> event its table, kind,
    /// schema version, path, positions and rows; every event but <c>generation_started</c> its table;
    /// <c>generation_started</c> and <c>gap</c> a reason; a key range both ends or neither.
    /// </summary>
    public sealed class PublicationLogWriter(IParquetFileBuilderFactory builderFactory)
    {
        /// <summary>
        /// Writes the log file numbered <paramref name="logNumber"/> at <paramref name="path"/>, flushes it to disk and
        /// measures it.
        /// </summary>
        public BuiltFile Write(string path, PublicationLogIdentity identity, long logNumber, IReadOnlyList<PublicationLogEvent> events)
        {
            var footer = FileFooter.ForLogFile(identity, logNumber);
            if (events.Count == 0)
            {
                throw new ArgumentException("A log file records at least one event.", nameof(events));
            }
            for (var index = 0; index < events.Count; index++)
            {
                Validate(events[index], index + 1);
            }
            using var builder = builderFactory.Create(path, PublicationLog.Columns, footer);
            for (var index = 0; index < events.Count; index++)
            {
                var logEvent = events[index];
                builder.SetInt64(0, logNumber);
                builder.SetInt32(1, index + 1);
                builder.SetString(2, logEvent.Event.ToOutputName());
                builder.SetTimestamp(3, logEvent.RecordedUtc);
                builder.SetInt64(4, identity.Generation);
                builder.SetString(5, identity.GenerationToken);
                builder.SetString(6, identity.SourceName);
                SetString(builder, 7, logEvent.TableName);
                SetString(builder, 8, logEvent.Kind?.ToOutputName());
                if (logEvent.SchemaVersion is int schemaVersion)
                {
                    builder.SetInt32(9, schemaVersion);
                }
                else
                {
                    builder.SetNull(9);
                }
                SetString(builder, 10, logEvent.FilePath);
                SetInt64(builder, 11, logEvent.PositionFirst);
                SetInt64(builder, 12, logEvent.PositionLast);
                SetInt64(builder, 13, logEvent.RowCount);
                SetTimestamp(builder, 14, logEvent.KeyFrom);
                SetTimestamp(builder, 15, logEvent.KeyTo);
                SetString(builder, 16, logEvent.Reason);
                SetString(builder, 17, logEvent.Detail);
                builder.EndRow();
            }
            return builder.Close();
        }

        static void Validate(PublicationLogEvent logEvent, int eventNumber)
        {
            void Require(bool present, string field)
            {
                if (present == false)
                {
                    throw new ArgumentException($"Event {eventNumber} ({logEvent.Event.ToOutputName()}) has no {field}.");
                }
            }

            if (logEvent.Event == PublicationLogEventType.File)
            {
                Require(logEvent.Kind != null, "kind");
                Require(logEvent.SchemaVersion != null, "schema version");
                Require(string.IsNullOrEmpty(logEvent.FilePath) == false, "file path");
                Require(logEvent.PositionFirst != null && logEvent.PositionLast != null, "first and last position");
                Require(logEvent.RowCount != null, "row count");
            }
            if (logEvent.Event != PublicationLogEventType.GenerationStarted)
            {
                Require(string.IsNullOrEmpty(logEvent.TableName) == false, "table name");
            }
            if (logEvent.Event is PublicationLogEventType.GenerationStarted or PublicationLogEventType.Gap)
            {
                Require(string.IsNullOrEmpty(logEvent.Reason) == false, "reason");
            }
            if ((logEvent.KeyFrom == null) != (logEvent.KeyTo == null) || logEvent.KeyFrom > logEvent.KeyTo)
            {
                throw new ArgumentException($"Event {eventNumber} ({logEvent.Event.ToOutputName()}) has a key range without both ends in order.");
            }
            if (logEvent.PositionFirst > logEvent.PositionLast)
            {
                throw new ArgumentException($"Event {eventNumber} ({logEvent.Event.ToOutputName()}) has its first position after its last.");
            }
        }

        static void SetString(IParquetFileBuilder builder, int column, string? value)
        {
            if (value == null)
            {
                builder.SetNull(column);
            }
            else
            {
                builder.SetString(column, value);
            }
        }

        static void SetInt64(IParquetFileBuilder builder, int column, long? value)
        {
            if (value is long present)
            {
                builder.SetInt64(column, present);
            }
            else
            {
                builder.SetNull(column);
            }
        }

        static void SetTimestamp(IParquetFileBuilder builder, int column, DateTime? value)
        {
            if (value is DateTime present)
            {
                builder.SetTimestamp(column, present);
            }
            else
            {
                builder.SetNull(column);
            }
        }
    }
}
