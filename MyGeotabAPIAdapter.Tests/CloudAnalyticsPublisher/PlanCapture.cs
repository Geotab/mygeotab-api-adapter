using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// What a statement's actual plan says about how it read one table: the rows its scans and seeks examined, the rows
    /// it returned, the table's partitions it ran in and those it skipped, its key lookups, its logical reads, the plan's
    /// hash on SQL Server, and the plan itself, to keep beside the numbers.
    /// </summary>
    sealed record PlanSummary(long Examined, long Returned, int PartitionsRead, int PartitionsSkipped, long KeyLookups, long LogicalReads, double? Milliseconds, string PlanHash, string Plan)
    {
        /// <summary>The rows examined for each row returned; 0 when none were returned.</summary>
        public double Amplification => Returned == 0 ? 0 : Examined / (double)Returned;
    }

    /// <summary>
    /// Reads an actual plan of the publisher's statement as each engine reports it: PostgreSQL's from auto_explain's
    /// notice in JSON, SQL Server's from the plan SET STATISTICS XML returns after the statement's rows.
    /// </summary>
    static class PlanCapture
    {
        /// <summary>
        /// The start-up options that make a PostgreSQL connection send each statement's actual plan, in JSON, as a notice:
        /// a superuser's login may set them before the session takes the publisher's role.
        /// </summary>
        public const string PostgreSqlOptions = "-c session_preload_libraries=auto_explain -c auto_explain.log_min_duration=0 -c auto_explain.log_analyze=on -c auto_explain.log_buffers=on -c auto_explain.log_timing=on -c auto_explain.log_format=json -c auto_explain.log_level=notice";

        /// <summary>
        /// The start-up option that makes a PostgreSQL session plan each parameterised statement generically, prepared or
        /// not, so partitions are pruned as it runs rather than when it is planned.
        /// </summary>
        public const string GenericPlanOption = "-c plan_cache_mode=force_generic_plan";

        /// <summary>
        /// How many partitions <paramref name="tableName"/> has: the skipped are those a plan didn't read, since a plan
        /// pruned when it was made doesn't name them (on PostgreSQL a custom plan left with one partition has no Append
        /// node at all).
        /// </summary>
        public static Task<int> PartitionCountAsync(DbConnection admin, string provider, string tableName) => admin.ExecuteScalarAsync<int>(provider == "SQLServer"
            ? "SELECT COUNT(*) FROM sys.partitions AS p WHERE p.object_id = OBJECT_ID(@Table) AND p.index_id IN (0, 1);"
            : "SELECT COUNT(*)::int FROM pg_catalog.pg_inherits WHERE inhparent = to_regclass(@Table);",
            new { Table = provider == "SQLServer" ? $"[dbo].[{tableName}]" : $"public.\"{tableName}\"" });

        /// <summary>
        /// The plan in auto_explain's notice, for the statement that read <paramref name="tableName"/>, which has
        /// <paramref name="partitions"/> partitions: null if the notice isn't a plan or its statement didn't read the table.
        /// </summary>
        public static PlanSummary FromPostgreSqlNotice(string notice, string tableName, int partitions)
        {
            var start = notice.IndexOf('{', StringComparison.Ordinal);
            if (start < 0 || notice.StartsWith("duration:", StringComparison.Ordinal) == false)
            {
                return null;
            }
            var milliseconds = double.Parse(notice["duration:".Length..notice.IndexOf(" ms", StringComparison.Ordinal)].Trim(), CultureInfo.InvariantCulture);
            using var document = JsonDocument.Parse(notice[start..]);
            var plan = document.RootElement.GetProperty("Plan");
            long examined = 0;
            var read = new HashSet<string>(StringComparer.Ordinal);
            var named = false;
            void Visit(JsonElement node)
            {
                if (node.TryGetProperty("Relation Name", out var relation) && IsTableOrPartition(relation.GetString(), tableName))
                {
                    named = true;
                    // A node pruned at run time is in the plan with no loops: the execution never ran it.
                    var loops = node.GetProperty("Actual Loops").GetDouble();
                    if (loops > 0)
                    {
                        read.Add(relation.GetString());
                        // Rows and rows removed are per loop.
                        var perLoop = node.GetProperty("Actual Rows").GetDouble() + Number(node, "Rows Removed by Filter") + Number(node, "Rows Removed by Index Recheck");
                        examined += (long)Math.Round(perLoop * loops);
                    }
                }
                if (node.TryGetProperty("Plans", out var children))
                {
                    foreach (var child in children.EnumerateArray())
                    {
                        Visit(child);
                    }
                }
            }
            Visit(plan);
            if (named == false)
            {
                return null;
            }
            var returned = (long)Math.Round(plan.GetProperty("Actual Rows").GetDouble() * plan.GetProperty("Actual Loops").GetDouble());
            var blocks = (long)(Number(plan, "Shared Hit Blocks") + Number(plan, "Shared Read Blocks"));
            return new PlanSummary(examined, returned, read.Count, Math.Max(0, partitions - read.Count), 0, blocks, milliseconds, null, notice[start..]);
        }

        /// <summary>
        /// The column SET STATISTICS XML returns a statement's actual plan in, in a result set after the statement's own.
        /// </summary>
        public const string SqlServerPlanColumn = "Microsoft SQL Server 2005 XML Showplan";

        /// <summary>
        /// On SQL Server, <paramref name="command"/> run on <paramref name="connection"/> with SET STATISTICS XML on,
        /// each result set read to its end: the statement's actual plan, and the rows it returned. The publisher's reader
        /// never reads past the rows, where the plan comes.
        /// </summary>
        public static async Task<(string Plan, long Rows)> RunOnSqlServerWithPlanAsync(DbConnection connection, AdapterReadCommand command, CancellationToken token)
        {
            await connection.ExecuteAsync("SET STATISTICS XML ON;");
            string plan = null;
            long rows = 0;
            await using (var reader = await connection.ExecuteReaderAsync(new CommandDefinition(command.Text, command.Parameters, commandTimeout: 0, cancellationToken: token)))
            {
                do
                {
                    var isPlan = reader.FieldCount == 1 && reader.GetName(0) == SqlServerPlanColumn;
                    while (await reader.ReadAsync(token))
                    {
                        if (isPlan)
                        {
                            plan = reader.GetString(0);
                        }
                        else
                        {
                            rows++;
                        }
                    }
                }
                while (await reader.NextResultAsync(token));
            }
            await connection.ExecuteAsync("SET STATISTICS XML OFF;");
            return (plan, rows);
        }

        /// <summary>
        /// The operators with which SQL Server's actual plan <paramref name="planXml"/> reads <paramref name="tableName"/>:
        /// each one's physical operator ("Clustered Index Seek", "Index Scan" and the like), its index, and whether it
        /// looks up the rest of rows another operator found (a lookup on a partitioned table shows as a seek).
        /// </summary>
        public static IReadOnlyList<(string PhysicalOp, string Index, bool Lookup)> AccessesOf(string planXml, string tableName)
        {
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            return XDocument.Parse(planXml).Descendants(ns + "RelOp")
                .Select(op => (Op: op, Access: op.Elements().FirstOrDefault(element => element.Name == ns + "IndexScan" || element.Name == ns + "TableScan")))
                .Select(access => (access.Op, access.Access, Object: access.Access?.Element(ns + "Object")))
                .Where(access => access.Object != null && string.Equals(access.Object.Attribute("Table")?.Value.Trim('[', ']'), tableName, StringComparison.Ordinal))
                .Select(access => (access.Op.Attribute("PhysicalOp")?.Value, access.Object.Attribute("Index")?.Value.Trim('[', ']'), access.Access.Attribute("Lookup")?.Value is "1" or "true"))
                .ToList();
        }

        /// <summary>
        /// What SQL Server's actual plan <paramref name="planXml"/>, from SET STATISTICS XML, says of its statement's reads
        /// of <paramref name="tableName"/>, which has <paramref name="partitions"/> partitions; the statement returned
        /// <paramref name="returned"/> rows. Null if the plan has no statement.
        /// </summary>
        public static PlanSummary FromSqlServerPlan(string planXml, string tableName, int partitions, long returned)
        {
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            var plan = XDocument.Parse(planXml);
            var statement = plan.Descendants(ns + "StmtSimple").FirstOrDefault();
            if (statement == null)
            {
                return null;
            }
            long examined = 0;
            long lookups = 0;
            long logicalReads = 0;
            int read = 0;
            foreach (var op in plan.Descendants(ns + "RelOp"))
            {
                var access = op.Elements().FirstOrDefault(element => element.Name == ns + "IndexScan" || element.Name == ns + "TableScan");
                var obj = access?.Element(ns + "Object");
                if (obj == null || string.Equals(obj.Attribute("Table")?.Value.Trim('[', ']'), tableName, StringComparison.Ordinal) == false)
                {
                    continue;
                }
                var counters = op.Element(ns + "RunTimeInformation")?.Elements(ns + "RunTimeCountersPerThread").ToList() ?? [];
                logicalReads += counters.Sum(counter => Long(counter, "ActualLogicalReads") ?? 0);
                if (access.Attribute("Lookup")?.Value == "1" || access.Attribute("Lookup")?.Value == "true")
                {
                    lookups += counters.Sum(counter => Long(counter, "ActualExecutions") ?? 0);
                    continue;
                }
                // The rows a scan or seek read, before its residual predicate; an operator without one reads what it returns.
                examined += counters.Sum(counter => Long(counter, "ActualRowsRead") ?? Long(counter, "ActualRows") ?? 0);
                // An operator on an index that isn't partitioned reads its one; the table's reads are its widest operator's.
                var accessed = op.Element(ns + "RunTimePartitionSummary")?.Element(ns + "PartitionsAccessed");
                read = Math.Max(read, accessed != null ? (int)(Long(accessed, "PartitionCount") ?? 0) : 1);
            }
            var elapsed = statement.Descendants(ns + "QueryTimeStats").FirstOrDefault() is XElement times && Long(times, "ElapsedTime") is long milliseconds ? milliseconds : (double?)null;
            return new PlanSummary(examined, returned, read, Math.Max(0, partitions - read), lookups, logicalReads, elapsed, statement.Attribute("QueryPlanHash")?.Value, planXml);
        }

        // A partition is named after its table: LogRecords2_202610, LogRecords2_default.
        static bool IsTableOrPartition(string relation, string tableName) => string.Equals(relation, tableName, StringComparison.Ordinal) || (relation?.StartsWith(tableName + "_", StringComparison.Ordinal) ?? false);

        static double Number(JsonElement node, string name) => node.TryGetProperty(name, out var value) ? value.GetDouble() : 0;

        static long? Long(XElement element, string name) => element.Attribute(name) is XAttribute attribute ? long.Parse(attribute.Value, CultureInfo.InvariantCulture) : null;
    }
}
