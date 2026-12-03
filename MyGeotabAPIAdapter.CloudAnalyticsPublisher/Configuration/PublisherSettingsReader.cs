using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.Configuration;
using System.Globalization;
using System.Text.RegularExpressions;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration
{
    /// <summary>
    /// Reads and validates the publisher's settings (appsettings.json and its environment-variable overrides). It refuses
    /// the start with every problem found at once, each naming its key: a value of the wrong kind or out of range, a
    /// missing required setting or one still holding its shipped placeholder, an unknown table name, and any key under
    /// PublisherSettings that the publisher doesn't know, which would otherwise fall back to a default without a word.
    /// Numbers and dates are read with the invariant culture. The connection string's value never appears in a message.
    /// </summary>
    public static class PublisherSettingsReader
    {
        internal const string DatabaseProviderTypeKey = "DatabaseSettings:DatabaseProviderType";
        internal const string DatabaseConnectionStringKey = "DatabaseSettings:DatabaseConnectionString";
        internal const string DisableMachineNameValidationKey = "OverrideSettings:DisableMachineNameValidation";
        internal const string ConfirmNewGenerationKey = "OverrideSettings:ConfirmNewGeneration";
        internal const string PublisherSettingsSection = "PublisherSettings";

        internal const int DefaultMaxFileDelaySeconds = 60;
        internal const int MinMaxFileDelaySeconds = 1;
        internal const int MaxMaxFileDelaySeconds = 3600;
        internal const int DefaultTargetFileSizeMB = 128;
        internal const int MinTargetFileSizeMB = 1;
        internal const int MaxTargetFileSizeMB = 1024;
        internal const int MinSnapshotIntervalMinutes = 1;
        internal const int MaxSnapshotIntervalMinutes = 10080;
        internal const int DefaultReferenceSnapshotIntervalMinutes = 0;
        internal const int DefaultWindowMaxMinutes = 60;
        internal const int MaxWindowMaxMinutes = 1440;
        internal const int DefaultMaxRowsPerSecond = 10000;
        internal const int MaxMaxRowsPerSecond = 10000000;
        internal const int DefaultRepairLookbackDays = 30;
        internal const int MaxRepairLookbackDays = 3650;
        internal const int MaxReexportRequestIdLength = 100;
        internal const string DefaultWorkingDirectoryName = "work";

        // Azure's naming rules: a storage account's name, and a file system's (a container's).
        static readonly Regex AccountNameRule = new(@"^[a-z0-9]{3,24}\z", RegexOptions.CultureInvariant);
        static readonly Regex FileSystemRule = new(@"^(?!.*--)[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z", RegexOptions.CultureInvariant);

        /// <summary>
        /// Each snapshot table's default interval in minutes: hourly for the two that hold current state, daily for
        /// DiagnosticIds2, and weekly for the two that are seeded and never change.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, int> DefaultSnapshotIntervalMinutes = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["DeviceStatusInfo2"] = 60,
            ["DutyStatusAvailabilities2"] = 60,
            ["DiagnosticIds2"] = 1440,
            ["DefectSeverities2"] = 10080,
            ["RepairStatuses2"] = 10080,
        };

        /// <summary>
        /// Reads and validates the settings.
        /// </summary>
        /// <param name="configuration">The application's configuration.</param>
        /// <param name="executableDirectory">The directory a relative or missing working directory is resolved against.</param>
        /// <exception cref="StartupRefusedException">One or more settings aren't valid.</exception>
        public static PublisherSettings Read(IConfiguration configuration, string executableDirectory)
        {
            var reader = new SettingsReader(configuration);

            reader.CheckShape(configuration.GetSection(PublisherSettingsSection), PublisherSettingsShape);
            foreach (var key in new[] { DatabaseProviderTypeKey, DatabaseConnectionStringKey, DisableMachineNameValidationKey, ConfirmNewGenerationKey })
            {
                reader.CheckShape(configuration.GetSection(key), KeyShape.Leaf);
            }

            DataAccessProviderType? providerType = null;
            var providerTypeValue = reader.ReadString(DatabaseProviderTypeKey);
            if (providerTypeValue == null)
            {
                reader.Problem($"{DatabaseProviderTypeKey} is required: PostgreSQL or SQLServer.");
            }
            else if (ConfigurationEnumParser.TryParse(providerTypeValue, out DataAccessProviderType parsedProviderType) && parsedProviderType != DataAccessProviderType.NullValue)
            {
                providerType = parsedProviderType;
            }
            else
            {
                reader.Problem($"{DatabaseProviderTypeKey} is '{providerTypeValue}'; it must be PostgreSQL or SQLServer.");
            }

            var connectionString = configuration[DatabaseConnectionStringKey];
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                reader.Problem($"{DatabaseConnectionStringKey} is required: the connection string of the publisher's own login.");
            }

            var disableMachineNameValidation = reader.ReadBool(DisableMachineNameValidationKey, false);
            var confirmNewGeneration = reader.ReadString(ConfirmNewGenerationKey);

            var destination = ReadDestination(reader);
            var tables = ReadTables(reader);
            var files = ReadFiles(reader);
            var snapshots = ReadSnapshots(reader);
            var initialExport = ReadInitialExport(reader);
            var maxRowsPerSecond = reader.ReadInt($"{PublisherSettingsSection}:Runs:MaxRowsPerSecond", DefaultMaxRowsPerSecond, 1, MaxMaxRowsPerSecond);
            var reexport = ReadReexport(reader);
            var repairLookbackDays = reader.ReadInt($"{PublisherSettingsSection}:Repairs:RepairLookbackDays", DefaultRepairLookbackDays, 1, MaxRepairLookbackDays);
            var workingDirectory = ReadWorkingDirectory(reader, executableDirectory);
            if (destination?.Local is { } local && workingDirectory != null && IsAtOrInside(workingDirectory, local.RootPath))
            {
                reader.Problem($"{PublisherSettingsSection}:WorkingDirectory ({workingDirectory}) is inside the local destination's root ({local.RootPath}). Files are built there before they are published, and the publisher's clean-up would treat them as the destination's; choose a folder outside the root.");
            }

            if (reader.Problems.Count > 0)
            {
                throw new StartupRefusedException("The publisher's settings (appsettings.json and any environment-variable overrides) aren't valid:", reader.Problems);
            }

            return new PublisherSettings
            {
                DatabaseProviderType = providerType!.Value,
                DatabaseConnectionString = connectionString!,
                DisableMachineNameValidation = disableMachineNameValidation,
                ConfirmNewGeneration = confirmNewGeneration,
                Destination = destination!,
                Tables = tables,
                Files = files,
                Snapshots = snapshots,
                InitialExport = initialExport,
                MaxRowsPerSecond = maxRowsPerSecond,
                Reexport = reexport,
                RepairLookbackDays = repairLookbackDays,
                WorkingDirectory = workingDirectory!,
            };
        }

        static DestinationSettings? ReadDestination(SettingsReader reader)
        {
            const string section = PublisherSettingsSection + ":Destination";
            var type = reader.ReadEnum<DestinationType>($"{section}:Type", required: true);
            switch (type)
            {
                case DestinationType.S3:
                    {
                        var bucket = reader.ReadRequiredString($"{section}:S3:Bucket", "the bucket's name", $"{section}:Type is S3");
                        var region = reader.ReadRequiredString($"{section}:S3:Region", "the bucket's region, such as us-east-1", $"{section}:Type is S3");
                        var prefix = reader.ReadPrefix($"{section}:S3:Prefix");
                        var profile = reader.ReadOptionalString($"{section}:S3:Profile");
                        return bucket == null || region == null ? null : new DestinationSettings(DestinationType.S3, new S3DestinationSettings(bucket, prefix, region, profile), null, null);
                    }
                case DestinationType.AdlsGen2:
                    {
                        var accountName = reader.ReadRequiredString($"{section}:AdlsGen2:AccountName", "the storage account's name", $"{section}:Type is AdlsGen2");
                        if (accountName != null && AccountNameRule.IsMatch(accountName) == false)
                        {
                            reader.Problem($"{section}:AdlsGen2:AccountName is '{accountName}'; it must be the storage account's name: 3 to 24 lowercase letters and digits.");
                            accountName = null;
                        }
                        var fileSystem = reader.ReadRequiredString($"{section}:AdlsGen2:FileSystem", "the file system's (container's) name", $"{section}:Type is AdlsGen2");
                        if (fileSystem != null && FileSystemRule.IsMatch(fileSystem) == false)
                        {
                            reader.Problem($"{section}:AdlsGen2:FileSystem is '{fileSystem}'; it must be the file system's name: 3 to 63 lowercase letters, digits and hyphens, starting and ending with a letter or digit, with no two hyphens in a row.");
                            fileSystem = null;
                        }
                        var directory = reader.ReadPrefix($"{section}:AdlsGen2:Directory");
                        var credential = reader.ReadEnum<AdlsGen2Credential>($"{section}:AdlsGen2:Credential", required: true);
                        var clientId = reader.ReadOptionalString($"{section}:AdlsGen2:ManagedIdentityClientId");
                        if (clientId != null && Guid.TryParse(clientId, out _) == false)
                        {
                            reader.Problem($"{section}:AdlsGen2:ManagedIdentityClientId is '{clientId}'; it must be the identity's client id, a GUID, or empty.");
                        }
                        var dfsEndpoint = reader.ReadHttpsUri($"{section}:AdlsGen2:DfsEndpoint");
                        var blobEndpoint = reader.ReadHttpsUri($"{section}:AdlsGen2:BlobEndpoint");
                        var authorityHost = reader.ReadHttpsUri($"{section}:AdlsGen2:AuthorityHost");
                        return accountName == null || fileSystem == null || credential == null ? null : new DestinationSettings(DestinationType.AdlsGen2, null, new AdlsGen2DestinationSettings(accountName, fileSystem, directory, credential.Value, clientId, dfsEndpoint, blobEndpoint, authorityHost), null);
                    }
                case DestinationType.Local:
                    {
                        var rootPath = reader.ReadRequiredString($"{section}:Local:RootPath", "the folder files are published to", $"{section}:Type is Local");
                        if (rootPath != null && Path.IsPathFullyQualified(rootPath) == false)
                        {
                            reader.Problem($"{section}:Local:RootPath is '{rootPath}'; it must be a full path, on a local disk or a network share.");
                            return null;
                        }
                        return rootPath == null ? null : new DestinationSettings(DestinationType.Local, null, null, new LocalDestinationSettings(rootPath));
                    }
                default:
                    return null;
            }
        }

        static IReadOnlyDictionary<string, bool> ReadTables(SettingsReader reader)
        {
            const string section = PublisherSettingsSection + ":Tables";
            var tables = PublishedTables.All.ToDictionary(table => table.TableName, table => true, StringComparer.Ordinal);
            foreach (var child in reader.Configuration.GetSection(section).GetChildren())
            {
                // CheckShape has already reported an unknown name.
                if (PublishedTables.TryGet(child.Key, out var table))
                {
                    tables[table.TableName] = reader.ReadBool(child.Path, true);
                }
            }
            return tables;
        }

        static FileSettings ReadFiles(SettingsReader reader)
        {
            const string section = PublisherSettingsSection + ":Files";
            var maxFileDelaySeconds = reader.ReadInt($"{section}:MaxFileDelaySeconds", DefaultMaxFileDelaySeconds, MinMaxFileDelaySeconds, MaxMaxFileDelaySeconds);
            var targetFileSizeMB = reader.ReadInt($"{section}:TargetFileSizeMB", DefaultTargetFileSizeMB, MinTargetFileSizeMB, MaxTargetFileSizeMB);
            var tableOverrides = new Dictionary<string, TableFileOverrides>(StringComparer.Ordinal);
            foreach (var child in reader.Configuration.GetSection($"{section}:TableOverrides").GetChildren())
            {
                if (PublishedTables.TryGet(child.Key, out var table))
                {
                    var tableDelaySeconds = reader.ReadOptionalInt($"{child.Path}:MaxFileDelaySeconds", MinMaxFileDelaySeconds, MaxMaxFileDelaySeconds);
                    // The cycles' cadence is the global delay, so no table publishes faster than it.
                    if (tableDelaySeconds < maxFileDelaySeconds)
                    {
                        reader.Problem($"{child.Path}:MaxFileDelaySeconds is {tableDelaySeconds.Value.ToString(CultureInfo.InvariantCulture)}, below {section}:MaxFileDelaySeconds ({maxFileDelaySeconds.ToString(CultureInfo.InvariantCulture)}): a table's delay can't be shorter than the cycles' cadence.");
                    }
                    tableOverrides[table.TableName] = new TableFileOverrides(
                        tableDelaySeconds,
                        reader.ReadOptionalInt($"{child.Path}:TargetFileSizeMB", MinTargetFileSizeMB, MaxTargetFileSizeMB));
                }
            }
            return new FileSettings(maxFileDelaySeconds, targetFileSizeMB, tableOverrides);
        }

        static SnapshotSettings ReadSnapshots(SettingsReader reader)
        {
            const string section = PublisherSettingsSection + ":Snapshots";
            var intervals = new Dictionary<string, int>(DefaultSnapshotIntervalMinutes, StringComparer.Ordinal);
            foreach (var child in reader.Configuration.GetSection($"{section}:IntervalMinutes").GetChildren())
            {
                if (PublishedTables.TryGet(child.Key, out var table) && table.TableClass == PublishedTableClass.FullExport)
                {
                    intervals[table.TableName] = reader.ReadInt(child.Path, DefaultSnapshotIntervalMinutes[table.TableName], MinSnapshotIntervalMinutes, MaxSnapshotIntervalMinutes);
                }
            }
            var referenceInterval = reader.ReadInt($"{section}:ReferenceSnapshotIntervalMinutes", DefaultReferenceSnapshotIntervalMinutes, 0, MaxSnapshotIntervalMinutes);
            return new SnapshotSettings(intervals, referenceInterval);
        }

        static InitialExportSettings ReadInitialExport(SettingsReader reader)
        {
            const string section = PublisherSettingsSection + ":InitialExport";
            var from = reader.ReadExportStart($"{section}:From", allowNone: true);
            var enableWindow = reader.ReadBool($"{section}:EnableWindow", false);
            var windowStartKey = $"{section}:WindowStartTimeUTC";
            var windowStart = TimeSpan.Zero;
            var windowStartValue = reader.ReadString(windowStartKey);
            if (windowStartValue == null)
            {
                if (enableWindow)
                {
                    reader.Problem($"{windowStartKey} is required when {section}:EnableWindow is true: the window's daily start, such as 2020-06-23T06:00:00Z.");
                }
            }
            else if (DateTime.TryParse(windowStartValue, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var windowStartUtc))
            {
                windowStart = windowStartUtc.TimeOfDay;
            }
            else
            {
                reader.Problem($"{windowStartKey} is '{windowStartValue}'; it must be a UTC date and time, such as 2020-06-23T06:00:00Z, of which the time of day is used.");
            }
            var windowMaxMinutes = reader.ReadInt($"{section}:WindowMaxMinutes", DefaultWindowMaxMinutes, 1, MaxWindowMaxMinutes);
            return new InitialExportSettings(from ?? ExportStart.All, enableWindow, windowStart, windowMaxMinutes);
        }

        static ReexportSettings ReadReexport(SettingsReader reader)
        {
            const string section = PublisherSettingsSection + ":Reexport";
            var requestId = reader.ReadString($"{section}:RequestId");
            if (requestId != null && requestId.Length > MaxReexportRequestIdLength)
            {
                reader.Problem($"{section}:RequestId is {requestId.Length} characters long; it may be at most {MaxReexportRequestIdLength}.");
            }
            var tables = new List<string>();
            foreach (var child in reader.Configuration.GetSection($"{section}:Tables").GetChildren())
            {
                var value = child.Value;
                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }
                if (PublishedTables.TryGet(value, out var table))
                {
                    if (tables.Contains(table.TableName) == false)
                    {
                        tables.Add(table.TableName);
                    }
                }
                else
                {
                    reader.Problem($"{child.Path} is '{value.Trim()}', which isn't one of the published tables.");
                }
            }
            if (requestId != null && tables.Count == 0)
            {
                reader.Problem($"{section}:Tables must name at least one table when {section}:RequestId is set.");
            }
            var from = reader.ReadExportStart($"{section}:From", allowNone: false);
            return new ReexportSettings(requestId, tables, from ?? ExportStart.All)
            {
                // Usually what's left after a request ran, its id cleared: warned of at the start, not refused. From is
                // All in the shipped settings, so only a date counts.
                IgnoredWithoutRequestId = requestId == null && (tables.Count > 0 || from?.Kind == ExportStartKind.Date)
            };
        }

        static string? ReadWorkingDirectory(SettingsReader reader, string executableDirectory)
        {
            const string key = PublisherSettingsSection + ":WorkingDirectory";
            var value = reader.ReadString(key);
            try
            {
                return value == null
                    ? Path.GetFullPath(Path.Combine(executableDirectory, DefaultWorkingDirectoryName))
                    : Path.GetFullPath(value, executableDirectory);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                reader.Problem($"{key} is '{value}', which isn't a valid path: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Whether <paramref name="path"/> is <paramref name="root"/> or a folder inside it: full paths compared whole
        /// segment by segment, without regard to case except on Linux.
        /// </summary>
        static bool IsAtOrInside(string path, string root)
        {
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (string.Equals(fullPath, fullRoot, comparison))
            {
                return true;
            }
            // A root such as C:\ keeps its separator when trimmed.
            var prefix = Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(prefix, comparison);
        }

        // The settings the publisher knows under PublisherSettings. Configuration keys match without regard to case.
        static readonly KeyShape PublisherSettingsShape = KeyShape.Section(
            ("Destination", KeyShape.Section(
                ("Type", KeyShape.Leaf),
                ("S3", KeyShape.Section(("Bucket", KeyShape.Leaf), ("Prefix", KeyShape.Leaf), ("Region", KeyShape.Leaf), ("Profile", KeyShape.Leaf))),
                ("AdlsGen2", KeyShape.Section(("AccountName", KeyShape.Leaf), ("FileSystem", KeyShape.Leaf), ("Directory", KeyShape.Leaf), ("Credential", KeyShape.Leaf), ("ManagedIdentityClientId", KeyShape.Leaf), ("DfsEndpoint", KeyShape.Leaf), ("BlobEndpoint", KeyShape.Leaf), ("AuthorityHost", KeyShape.Leaf))),
                ("Local", KeyShape.Section(("RootPath", KeyShape.Leaf))))),
            ("Tables", KeyShape.Tables(table => true, KeyShape.Leaf)),
            ("Files", KeyShape.Section(
                ("MaxFileDelaySeconds", KeyShape.Leaf),
                ("TargetFileSizeMB", KeyShape.Leaf),
                ("TableOverrides", KeyShape.Tables(table => true, KeyShape.Section(("MaxFileDelaySeconds", KeyShape.Leaf), ("TargetFileSizeMB", KeyShape.Leaf)))))),
            ("Snapshots", KeyShape.Section(
                ("IntervalMinutes", KeyShape.Tables(table => table.TableClass == PublishedTableClass.FullExport, KeyShape.Leaf)),
                ("ReferenceSnapshotIntervalMinutes", KeyShape.Leaf))),
            ("InitialExport", KeyShape.Section(("From", KeyShape.Leaf), ("EnableWindow", KeyShape.Leaf), ("WindowStartTimeUTC", KeyShape.Leaf), ("WindowMaxMinutes", KeyShape.Leaf))),
            ("Runs", KeyShape.Section(("MaxRowsPerSecond", KeyShape.Leaf))),
            ("Reexport", KeyShape.Section(("RequestId", KeyShape.Leaf), ("Tables", KeyShape.List), ("From", KeyShape.Leaf))),
            ("Repairs", KeyShape.Section(("RepairLookbackDays", KeyShape.Leaf))),
            ("WorkingDirectory", KeyShape.Leaf));

        /// <summary>
        /// What a configuration key may hold.
        /// </summary>
        sealed class KeyShape
        {
            public static KeyShape Leaf { get; } = new(KeyShapeKind.Leaf);
            public static KeyShape List { get; } = new(KeyShapeKind.List);

            public KeyShapeKind Kind { get; }
            public IReadOnlyDictionary<string, KeyShape>? Children { get; private init; }
            public Func<PublishedTable, bool>? AcceptsTable { get; private init; }
            public KeyShape? TableShape { get; private init; }

            KeyShape(KeyShapeKind kind) => Kind = kind;

            public static KeyShape Section(params (string Name, KeyShape Shape)[] children) => new(KeyShapeKind.Section)
            {
                Children = children.ToDictionary(child => child.Name, child => child.Shape, StringComparer.OrdinalIgnoreCase)
            };

            public static KeyShape Tables(Func<PublishedTable, bool> acceptsTable, KeyShape tableShape) => new(KeyShapeKind.Tables)
            {
                AcceptsTable = acceptsTable,
                TableShape = tableShape
            };
        }

        enum KeyShapeKind { Leaf, Section, Tables, List }

        /// <summary>
        /// Reads values and collects the problems found.
        /// </summary>
        sealed class SettingsReader(IConfiguration configuration)
        {
            readonly List<string> problems = [];

            public IConfiguration Configuration { get; } = configuration;

            public IReadOnlyList<string> Problems => problems;

            public void Problem(string problem) => problems.Add(problem);

            /// <summary>
            /// Reports keys the shape doesn't allow, and a single value where a section belongs or the reverse.
            /// </summary>
            public void CheckShape(IConfigurationSection section, KeyShape shape)
            {
                var children = section.GetChildren().ToList();
                switch (shape.Kind)
                {
                    case KeyShapeKind.Leaf:
                        if (children.Count > 0)
                        {
                            Problem($"{section.Path} must be a single value, not a section.");
                        }
                        break;
                    case KeyShapeKind.List:
                        foreach (var child in children)
                        {
                            if (int.TryParse(child.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _) == false || child.GetChildren().Any())
                            {
                                Problem($"{section.Path} must be a list of table names, such as [\"LogRecords2\", \"Trips2\"].");
                                break;
                            }
                        }
                        break;
                    case KeyShapeKind.Section:
                        if (children.Count == 0 && string.IsNullOrWhiteSpace(section.Value) == false)
                        {
                            Problem($"{section.Path} must be a section, not a single value.");
                        }
                        foreach (var child in children)
                        {
                            if (shape.Children!.TryGetValue(child.Key, out var childShape))
                            {
                                CheckShape(child, childShape);
                            }
                            else
                            {
                                Problem($"{child.Path} isn't a setting the Cloud Analytics Publisher knows. Check its spelling and where it sits.");
                            }
                        }
                        break;
                    case KeyShapeKind.Tables:
                        if (children.Count == 0 && string.IsNullOrWhiteSpace(section.Value) == false)
                        {
                            Problem($"{section.Path} must be a section, not a single value.");
                        }
                        foreach (var child in children)
                        {
                            if (PublishedTables.TryGet(child.Key, out var table) == false)
                            {
                                Problem($"{child.Path}: '{child.Key}' isn't one of the published tables.");
                            }
                            else if (shape.AcceptsTable!(table) == false)
                            {
                                var acceptedTables = PublishedTables.All.Where(shape.AcceptsTable).Select(acceptedTable => acceptedTable.TableName);
                                Problem($"{child.Path}: '{child.Key}' can't be set here; the tables that can are {string.Join(", ", acceptedTables)}.");
                            }
                            else
                            {
                                CheckShape(child, shape.TableShape!);
                            }
                        }
                        break;
                }
            }

            /// <summary>
            /// Returns the trimmed value, or null when it's missing or blank.
            /// </summary>
            public string? ReadString(string key)
            {
                var value = Configuration[key];
                return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }

            /// <summary>
            /// Returns the value, or null with a problem when it's missing, blank or still the shipped placeholder.
            /// </summary>
            public string? ReadRequiredString(string key, string what, string when)
            {
                var value = ReadString(key);
                if (value == null)
                {
                    Problem($"{key} is required when {when}: {what}.");
                    return null;
                }
                if (IsPlaceholder(value))
                {
                    Problem($"{key} still holds the placeholder '{value}': set it to {what}.");
                    return null;
                }
                return value;
            }

            /// <summary>
            /// Returns the value, or null when it's missing or blank; a shipped placeholder is a problem.
            /// </summary>
            /// <summary>
            /// Reads an optional prefix under the destination's root, and records a problem if it isn't one.
            /// </summary>
            public string? ReadPrefix(string key)
            {
                var value = ReadOptionalString(key);
                if (value != null)
                {
                    try
                    {
                        DestinationPaths.NormalizePrefix(value);
                    }
                    catch (ArgumentException)
                    {
                        Problem($"{key} is '{value}'; it must be '/'-separated names, with no empty, '.' or '..' segment and no backslash, or empty.");
                    }
                }
                return value;
            }

            public string? ReadOptionalString(string key)
            {
                var value = ReadString(key);
                if (value != null && IsPlaceholder(value))
                {
                    Problem($"{key} still holds the placeholder '{value}': set it, or leave it empty.");
                    return null;
                }
                return value;
            }

            public bool ReadBool(string key, bool defaultValue)
            {
                var value = ReadString(key);
                if (value == null)
                {
                    return defaultValue;
                }
                if (bool.TryParse(value, out var result))
                {
                    return result;
                }
                Problem($"{key} is '{value}'; it must be true or false.");
                return defaultValue;
            }

            public int ReadInt(string key, int defaultValue, int minimum, int maximum)
            {
                return ReadOptionalInt(key, minimum, maximum) ?? defaultValue;
            }

            public int? ReadOptionalInt(string key, int minimum, int maximum)
            {
                var value = ReadString(key);
                if (value == null)
                {
                    return null;
                }
                if (int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var result) && result >= minimum && result <= maximum)
                {
                    return result;
                }
                Problem($"{key} is '{value}'; it must be a whole number from {minimum.ToString(CultureInfo.InvariantCulture)} to {maximum.ToString(CultureInfo.InvariantCulture)}.");
                return null;
            }

            public TEnum? ReadEnum<TEnum>(string key, bool required) where TEnum : struct, Enum
            {
                var value = ReadString(key);
                if (value == null)
                {
                    if (required)
                    {
                        Problem($"{key} is required: {ConfigurationEnumParser.DescribeValidValues<TEnum>()}.");
                    }
                    return null;
                }
                if (ConfigurationEnumParser.TryParse(value, out TEnum result))
                {
                    return result;
                }
                Problem($"{key} is '{value}'; it must be one of {ConfigurationEnumParser.DescribeValidValues<TEnum>()}.");
                return null;
            }

            /// <summary>
            /// Reads an endpoint's address. The value is never repeated in a problem, as a mistaken one may hold a SAS
            /// token or a password.
            /// </summary>
            public Uri? ReadHttpsUri(string key)
            {
                var value = ReadOptionalString(key);
                if (value == null)
                {
                    return null;
                }
                if (Uri.TryCreate(value, UriKind.Absolute, out var uri) == false || uri.Scheme != Uri.UriSchemeHttps)
                {
                    Problem($"{key}: the value given isn't an absolute https:// address; it must be one, or empty for the public cloud's.");
                    return null;
                }
                if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
                {
                    Problem($"{key} holds a user name, password, query string or fragment. It must be the endpoint's address alone, such as https://<account>.dfs.core.windows.net: the publisher signs in with Microsoft Entra ID and takes no SAS token or key.");
                    return null;
                }
                return uri;
            }

            public ExportStart? ReadExportStart(string key, bool allowNone)
            {
                var value = ReadString(key);
                if (value == null)
                {
                    return null;
                }
                if (string.Equals(value, nameof(ExportStartKind.All), StringComparison.OrdinalIgnoreCase))
                {
                    return ExportStart.All;
                }
                if (allowNone && string.Equals(value, nameof(ExportStartKind.None), StringComparison.OrdinalIgnoreCase))
                {
                    return ExportStart.None;
                }
                if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    return new ExportStart(ExportStartKind.Date, date);
                }
                Problem(allowNone
                    ? $"{key} is '{value}'; it must be All, None or a date written yyyy-MM-dd."
                    : $"{key} is '{value}'; it must be All or a date written yyyy-MM-dd.");
                return null;
            }

            static bool IsPlaceholder(string value) => value.StartsWith('<') && value.EndsWith('>');
        }
    }
}
