using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// The destination's file names and paths. A name is derived from what the file holds (its entries, or its run, period
    /// and chunk or part) and its generation's token, never from the clock, and uses only letters, digits, <c>_</c>,
    /// <c>-</c> and <c>.</c>. A path is relative to the root, with <c>/</c> separators: the table's folder (or the
    /// publication log's), then the UTC date on which the file's name was recorded as <c>yyyy/MM/dd</c>, then the name.
    /// Entry ids and log numbers are zero-padded to 19 digits and run, chunk and part numbers to 6, as minimum widths: a
    /// wider number still makes a unique name, and nothing relies on the order. Every number is written in the invariant
    /// culture, and dates in the Gregorian calendar.
    /// </summary>
    public static class OutputNames
    {
        /// <summary>
        /// The publication log's folder under the root: no leading <c>_</c>, so consumers ingest it like a table.
        /// </summary>
        public const string PublicationLogFolder = "publication_log";

        /// <summary>
        /// The name of a stream file covering manifest entries <paramref name="firstEntryId"/> to
        /// <paramref name="lastEntryId"/>; <paramref name="part"/> is 1 unless a single group was split.
        /// </summary>
        public static string StreamFile(string tableName, long generation, string generationToken, long firstEntryId, long lastEntryId, int part)
        {
            ValidateTableAndGeneration(tableName, generation, generationToken);
            if (firstEntryId < 1 || lastEntryId < firstEntryId)
            {
                throw new ArgumentException($"A stream file's entries must run from 1 up, first to last, not {firstEntryId} to {lastEntryId}.");
            }
            AtLeastOne(part, nameof(part));
            return string.Create(CultureInfo.InvariantCulture, $"{tableName}_{generation}_{generationToken}_stream_{firstEntryId:D19}-{lastEntryId:D19}_{part:D6}.parquet");
        }

        /// <summary>
        /// The name of chunk <paramref name="chunk"/> of export run <paramref name="run"/>'s period starting on
        /// <paramref name="periodStart"/>.
        /// </summary>
        public static string ExportFile(string tableName, long generation, string generationToken, int run, DateOnly periodStart, int chunk)
        {
            ValidateTableAndGeneration(tableName, generation, generationToken);
            AtLeastOne(run, nameof(run));
            AtLeastOne(chunk, nameof(chunk));
            return string.Create(CultureInfo.InvariantCulture, $"{tableName}_{generation}_{generationToken}_export_{run:D6}_{periodStart.Year:D4}{periodStart.Month:D2}{periodStart.Day:D2}_{chunk:D6}.parquet");
        }

        /// <summary>
        /// The name of part <paramref name="part"/> of snapshot run <paramref name="run"/>.
        /// </summary>
        public static string SnapshotFile(string tableName, long generation, string generationToken, int run, int part)
        {
            ValidateTableAndGeneration(tableName, generation, generationToken);
            AtLeastOne(run, nameof(run));
            AtLeastOne(part, nameof(part));
            return string.Create(CultureInfo.InvariantCulture, $"{tableName}_{generation}_{generationToken}_snapshot_{run:D6}_{part:D6}.parquet");
        }

        /// <summary>
        /// The name of chunk <paramref name="chunk"/> of repair run <paramref name="run"/>.
        /// </summary>
        public static string RepairFile(string tableName, long generation, string generationToken, int run, int chunk)
        {
            ValidateTableAndGeneration(tableName, generation, generationToken);
            AtLeastOne(run, nameof(run));
            AtLeastOne(chunk, nameof(chunk));
            return string.Create(CultureInfo.InvariantCulture, $"{tableName}_{generation}_{generationToken}_repair_{run:D6}_{chunk:D6}.parquet");
        }

        /// <summary>
        /// The name of the publication log file numbered <paramref name="logNumber"/>.
        /// </summary>
        public static string LogFile(long generation, string generationToken, long logNumber)
        {
            ValidateGeneration(generation, generationToken);
            if (logNumber < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(logNumber), logNumber, "A log number must be at least 1.");
            }
            return string.Create(CultureInfo.InvariantCulture, $"{PublicationLogFolder}_{generation}_{generationToken}_{logNumber:D19}.parquet");
        }

        /// <summary>
        /// The UTC date on which a file's name was recorded at <paramref name="recordedAt"/>, whatever its offset: the date
        /// its folder takes, kept when the file is written after midnight or redone after a crash.
        /// </summary>
        public static DateOnly RecordedDate(DateTimeOffset recordedAt)
        {
            return DateOnly.FromDateTime(recordedAt.UtcDateTime);
        }

        /// <summary>
        /// The date folder <c>yyyy/MM/dd</c> of <paramref name="recordedDate"/>.
        /// </summary>
        public static string DateFolder(DateOnly recordedDate)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{recordedDate.Year:D4}/{recordedDate.Month:D2}/{recordedDate.Day:D2}");
        }

        /// <summary>
        /// The path, relative to the root, of the data file <paramref name="fileName"/> of <paramref name="tableName"/>
        /// recorded on <paramref name="recordedDate"/>.
        /// </summary>
        public static string DataFilePath(string tableName, DateOnly recordedDate, string fileName)
        {
            ValidateTableName(tableName);
            ValidateFileName(fileName);
            return $"{tableName}/{DateFolder(recordedDate)}/{fileName}";
        }

        /// <summary>
        /// The path, relative to the root, of the publication log file <paramref name="fileName"/> recorded on
        /// <paramref name="recordedDate"/>.
        /// </summary>
        public static string LogFilePath(DateOnly recordedDate, string fileName)
        {
            ValidateFileName(fileName);
            return $"{PublicationLogFolder}/{DateFolder(recordedDate)}/{fileName}";
        }

        static void ValidateTableAndGeneration(string tableName, long generation, string generationToken)
        {
            ValidateTableName(tableName);
            ValidateGeneration(generation, generationToken);
        }

        static void ValidateTableName(string tableName)
        {
            if (string.IsNullOrEmpty(tableName) || char.IsAsciiLetter(tableName[0]) == false || tableName.All(char.IsAsciiLetterOrDigit) == false)
            {
                throw new ArgumentException($"'{tableName}' is not a table name: it must be ASCII letters and digits, starting with a letter.");
            }
        }

        static void ValidateGeneration(long generation, string generationToken)
        {
            if (generation < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(generation), generation, "A generation must be at least 1.");
            }
            if (GenerationTokens.IsValid(generationToken) == false)
            {
                throw new ArgumentException($"'{generationToken}' is not a generation token: it must be {GenerationTokens.Length} lowercase hexadecimal characters.");
            }
        }

        static void ValidateFileName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName) || fileName.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.') == false || fileName.EndsWith(".parquet", StringComparison.Ordinal) == false)
            {
                throw new ArgumentException($"'{fileName}' is not an output file name: only letters, digits, '_', '-' and '.', ending .parquet.");
            }
        }

        static void AtLeastOne(int value, string name)
        {
            if (value < 1)
            {
                throw new ArgumentOutOfRangeException(name, value, $"A {name} number must be at least 1.");
            }
        }
    }
}
