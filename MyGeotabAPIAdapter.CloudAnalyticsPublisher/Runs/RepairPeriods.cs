using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// What a repair reads, period by period, each within its stamps. Classes A and L read its key window in slices of an
    /// hour, the first from its lowest key and the last through its highest, inclusive, so no statement reads more than
    /// an hour of keys; class U reads its key window whole, through the stamp index; class R its whole table, through the
    /// stamp index.
    /// </summary>
    public static class RepairPeriods
    {
        /// <summary>
        /// The keys one slice of a class A or L repair reads.
        /// </summary>
        public static readonly TimeSpan Slice = TimeSpan.FromHours(1);

        /// <summary>
        /// The period <paramref name="run"/> reads from <paramref name="start"/>; null for a reference table's repair, which
        /// reads its whole table.
        /// </summary>
        /// <param name="table">The run's table.</param>
        /// <param name="run">The repair.</param>
        /// <param name="start">The period's start, the run's <c>NextPeriodStart</c>; null for its first.</param>
        /// <exception cref="ArgumentException">The run isn't a repair of the table with keys to read, or the start isn't
        /// one of its periods'.</exception>
        public static ExportPeriod? At(TableDeclaration table, ExportRunRow run, DateTime? start)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(run);
            if (run.Kind != RunKind.Repair || string.Equals(run.TableName, table.TableName, StringComparison.Ordinal) == false)
            {
                throw new ArgumentException($"Run {run.RunNumber} of {run.TableName} isn't a repair of {table.TableName}.", nameof(run));
            }
            if (table.TableClass == PublishedTableClass.Reference)
            {
                return start == null ? null : throw new ArgumentException($"Repair {run.RunNumber} of {run.TableName} reads its whole table, with no period.", nameof(start));
            }
            if (table.TableClass is not (PublishedTableClass.InsertOnlyFeed or PublishedTableClass.Location or PublishedTableClass.PartitionedUpsert))
            {
                throw new ArgumentException($"{table.TableName} has no stream, so there's nothing to repair.", nameof(table));
            }
            if (run.KeyMin is not DateTime keyMin || run.KeyMax is not DateTime keyMax || keyMax < keyMin)
            {
                throw new ArgumentException($"Repair {run.RunNumber} of {run.TableName} has no key window to read.", nameof(run));
            }
            var from = start ?? keyMin;
            if (table.TableClass == PublishedTableClass.PartitionedUpsert)
            {
                return from == keyMin
                    ? new ExportPeriod(keyMin, null, KeyRange.Closed(keyMin, keyMax))
                    : throw new ArgumentException($"Repair {run.RunNumber} of {run.TableName} reads its key window whole, from {ExportPeriods.Describe(keyMin)}.", nameof(start));
            }
            if (from < keyMin || from > keyMax)
            {
                throw new ArgumentException($"Repair {run.RunNumber} of {run.TableName} can't read from {ExportPeriods.Describe(from)}, outside its keys.", nameof(start));
            }
            // Less than a slice left: the last, through the highest key. So no end passes the highest key, or overflows.
            if (keyMax - from < Slice)
            {
                return new ExportPeriod(from, null, KeyRange.Closed(from, keyMax));
            }
            var end = from + Slice;
            return new ExportPeriod(from, end, new KeyRange(new KeyBound(from, true), new KeyBound(end, false)));
        }
    }
}
