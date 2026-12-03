using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// One run of the published publisher as a child process, for the kill loop. It starts in the executable's folder, so
    /// the copy's own appsettings.json is read, with an environment the test builds whole, and its console output goes to a
    /// log file of its own and to memory. It is killed through this process object only, its whole tree: never by image
    /// name, which other copies of the solution's binaries on the machine share.
    /// </summary>
    sealed class PublisherChild : IDisposable
    {
        readonly Process process;
        readonly StreamWriter log;
        readonly StringBuilder output = new();
        readonly object gate = new();
        readonly SemaphoreSlim logGate = new(1, 1);
        readonly Task pumps;

        PublisherChild(Process process, StreamWriter log)
        {
            this.process = process;
            this.log = log;
            pumps = Task.WhenAll(PumpAsync(process.StandardOutput), PumpAsync(process.StandardError));
        }

        /// <summary>
        /// Starts <paramref name="executable"/> with exactly <paramref name="environment"/>, its output logged to
        /// <paramref name="logPath"/>.
        /// </summary>
        public static PublisherChild Start(string executable, IReadOnlyDictionary<string, string> environment, string logPath)
        {
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = Path.GetDirectoryName(executable),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            // Nothing of the test host's: its connection strings, or a profiler or start-up hook the runner sets.
            start.Environment.Clear();
            foreach (var (key, value) in environment)
            {
                start.Environment[key] = value;
            }
            var log = new StreamWriter(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
            try
            {
                return new PublisherChild(Process.Start(start) ?? throw new InvalidOperationException($"{executable} didn't start."), log);
            }
            catch
            {
                log.Dispose();
                throw;
            }
        }

        /// <summary>The process's id.</summary>
        public int Id => process.Id;

        /// <summary>Whether the process has ended.</summary>
        public bool HasExited => process.HasExited;

        /// <summary>The process's exit code, once it has ended.</summary>
        public int ExitCode => process.ExitCode;

        /// <summary>What the process wrote so far, both streams, line by line.</summary>
        public string Output
        {
            get
            {
                lock (gate)
                {
                    return output.ToString();
                }
            }
        }

        /// <summary>The lines it logged at Error or Fatal, as the console layout writes the level.</summary>
        public IReadOnlyList<string> ErrorLines => Output.Split('\n').Where(line => line.Contains("|ERROR|", StringComparison.Ordinal) || line.Contains("|FATAL|", StringComparison.Ordinal)).Select(line => line.TrimEnd('\r')).ToList();

        /// <summary>
        /// Waits up to <paramref name="within"/> for the process to end, and for its output to be read: whether it ended.
        /// </summary>
        public async Task<bool> WaitForExitAsync(TimeSpan within, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(within);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested == false)
            {
                return false;
            }
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the pumps are this child's own, started with it.
            await pumps;
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
            return true;
        }

        /// <summary>
        /// Kills the process's whole tree at once, as a crash or an operator's kill does, and waits for it to end. A
        /// process that ends by itself as the kill comes is left to end.
        /// </summary>
        public async Task KillAsync(CancellationToken token)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when ((exception is InvalidOperationException || exception is System.ComponentModel.Win32Exception) && process.HasExited)
            {
            }
            await process.WaitForExitAsync(token);
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the pumps are this child's own, started with it.
            await pumps;
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
        }

        async Task PumpAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is string line)
            {
                lock (gate)
                {
                    output.AppendLine(line);
                }
                await logGate.WaitAsync();
                try
                {
                    await log.WriteLineAsync(line);
                }
                finally
                {
                    logGate.Release();
                }
            }
        }

        public void Dispose()
        {
            try
            {
                if (process.HasExited == false)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(30_000);
                }
            }
            catch (InvalidOperationException)
            {
            }
            log.Dispose();
            logGate.Dispose();
            process.Dispose();
        }
    }

    /// <summary>
    /// The kill loop's checks of the Local destination a publisher process writes to, run after each kill and at the end.
    /// No temporary file sits outside the publisher's temporary folder, and nothing but Parquet under a table's folder or
    /// the publication log's. Every data file reads whole and matches its log event, or, if none names it, is one of the
    /// pending cycle's files as <c>gcap</c> records it (<see cref="PublishedFilesCheck"/>). No stream read group's row, and
    /// no run's, is in two files of a table: no file was published again under a second name.
    /// </summary>
    static class KillLoopLakeCheck
    {
        /// <summary>
        /// Asserts the above; <paramref name="checks"/> is a connection of the test's own to the adapter database. Returns
        /// how many data files it checked.
        /// </summary>
        public static async Task<int> AssertSoundAsync(DbConnection checks, string provider, string lakeRoot, string sourceName, string scratch)
        {
            if (Directory.Exists(lakeRoot) == false)
            {
                return 0;
            }
            AssertNoStrayFiles(lakeRoot);

            var pendingTable = provider == "SQLServer" ? "[gcap].[PendingFile]" : "gcap.\"PendingFile\"";
            var q = provider == "SQLServer" ? (Func<string, string>)(name => $"[{name}]") : name => $"\"{name}\"";
            var pending = (await checks.QueryAsync<(string Path, long Rows, long Bytes, string Sha256)>($"SELECT {q("FilePath")}, {q("RecordCount")}, {q("ByteSize")}, {q("Sha256")} FROM {pendingTable};"))
                .ToDictionary(row => row.Path, row => new PublishedFilesCheck.PendingDataFile(row.Rows, row.Bytes, row.Sha256.Trim()), StringComparer.Ordinal);

            var logFolder = Path.Combine(lakeRoot, OutputNames.PublicationLogFolder);
            var events = Directory.Exists(logFolder) && Directory.EnumerateFiles(logFolder, "*.parquet", SearchOption.AllDirectories).Any()
                ? ParquetReadBack.Query(PublishedFilesCheck.FileEventsSql.Replace("{0}", $"{Glob(lakeRoot, OutputNames.PublicationLogFolder)}, hive_partitioning = false", StringComparison.Ordinal))
                : [];
            var files = TableDeclarations.All.SelectMany(table => DataFiles(lakeRoot, table.TableName).Select(path => (table, path))).ToList();
            var checkedFiles = PublishedFilesCheck.AssertFilesMatchTheirLog(lakeRoot, provider, sourceName, scratch, events, files, pending);

            // The same row at the same generation and position is in two files by design where a run overlaps the stream:
            // a first start's export or snapshot of a streamed table, and every snapshot. A crash adds none: no stream
            // read group, whose last entry id is its rows' position, and no run's row, in a second file. A run's number
            // is in its files' names.
            foreach (var table in TableDeclarations.All.Where(table => DataFiles(lakeRoot, table.TableName).Count != 0))
            {
                var key = string.Join(", ", new[] { PublisherColumns.Kind, "_check_run", PublisherColumns.Generation, PublisherColumns.Position }.Concat(table.MergeKey).Select(column => $"\"{column}\""));
                var twice = ParquetReadBack.Query($"SELECT {key}, string_agg(DISTINCT parse_filename(filename), ' and ') FROM (SELECT *, regexp_extract(parse_filename(filename), '_(?:export|snapshot|repair)_([0-9]+)_', 1) AS _check_run FROM read_parquet({Glob(lakeRoot, table.TableName)}, hive_partitioning = false, filename = true)) GROUP BY {key} HAVING COUNT(DISTINCT filename) > 1 LIMIT 5");
                Assert.True(twice.Count == 0, $"{table.TableName}: a kind, run, generation, position and key in two files, as {string.Join("; ", twice.Select(row => string.Join(" ", row.Select(value => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)))))}.");
            }
            return checkedFiles;
        }

        // The publisher's temporary files only in its temporary folder, and the marker's; under a table's or the log's
        // folder only Parquet; no other top-level folder.
        static void AssertNoStrayFiles(string lakeRoot)
        {
            var tables = TableDeclarations.All.Select(table => table.TableName).Append(OutputNames.PublicationLogFolder).ToHashSet(StringComparer.Ordinal);
            var strays = new List<string>();
            foreach (var file in Directory.EnumerateFiles(lakeRoot, "*", SearchOption.AllDirectories))
            {
                var path = Path.GetRelativePath(lakeRoot, file).Replace('\\', '/');
                var top = path.Split('/')[0];
                var fine = top == DestinationPaths.ControlFolder
                    ? path.EndsWith(".tmp", StringComparison.Ordinal) == false || path.StartsWith($"{DestinationPaths.ControlFolder}/tmp/", StringComparison.Ordinal) || path == $"{DestinationPaths.MarkerPath}.tmp"
                    : tables.Contains(top) && path.EndsWith(".parquet", StringComparison.Ordinal);
                if (fine == false)
                {
                    strays.Add(path);
                }
            }
            Assert.True(strays.Count == 0, $"Files where the publisher's files don't go: {string.Join(", ", strays.Take(10))}.");
        }

        // A table's data files, by path below the root.
        static List<string> DataFiles(string lakeRoot, string tableName)
        {
            var folder = Path.Combine(lakeRoot, tableName);
            return Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "*.parquet", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(lakeRoot, path).Replace('\\', '/')).Order(StringComparer.Ordinal).ToList()
                : [];
        }

        static string Glob(string lakeRoot, string folder) => ParquetReadBack.Literal(Path.Combine(lakeRoot, folder, "**", "*.parquet").Replace('\\', '/'));
    }
}
