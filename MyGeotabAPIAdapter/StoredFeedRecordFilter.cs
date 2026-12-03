using NLog;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// The rows of a batch that <see cref="StoredFeedRecordFilter.Filter{TRow, TId}"/> keeps, and those it skips.
    /// </summary>
    /// <param name="KeptRows">The rows to write, in the batch's order.</param>
    /// <param name="KeptIds">The ids of <paramref name="KeptRows"/>.</param>
    /// <param name="SkippedRows">The rows skipped, in the batch's order.</param>
    /// <param name="StoredCount">The number of rows skipped because the table already holds their id.</param>
    /// <param name="RepeatedCount">The number of rows skipped because an earlier row of the batch has their id.</param>
    /// <param name="TotalCount">The number of rows in the batch.</param>
    internal sealed record StoredFeedRecordFilterResult<TRow, TId>(List<TRow> KeptRows, HashSet<TId> KeptIds, List<TRow> SkippedRows, int StoredCount, int RepeatedCount, int TotalCount);

    /// <summary>
    /// What the processors of insert-only feeds (FaultData, StatusData, LogRecord, Audit and BinaryData) share for the one more write they make after a batch's write failed on a duplicate key: which of the batch's rows that write leaves out, because the table already holds them, and what it logs. The stored rows stay as they are: a record MyGeotab sends again after it was stored is not stored again.
    /// </summary>
    internal static class StoredFeedRecordFilter
    {
        /// <summary>
        /// The most GeotabIds the warning after a recovery names.
        /// </summary>
        internal const int WarnedGeotabIdCount = 10;

        /// <summary>
        /// The most GeotabIds the debug line after a recovery names.
        /// </summary>
        internal const int DebuggedGeotabIdCount = 1000;

        /// <summary>
        /// Keeps, in order, the first row of each id that <paramref name="storedIds"/> doesn't hold. A row whose id is stored is skipped; so is a later row with the id of a row already kept or skipped: the first copy is the one stored, as the first copy written would have been.
        /// </summary>
        internal static StoredFeedRecordFilterResult<TRow, TId> Filter<TRow, TId>(IReadOnlyList<TRow> rows, Func<TRow, TId> idOf, IReadOnlySet<TId> storedIds)
        {
            var keptRows = new List<TRow>(rows.Count);
            var keptIds = new HashSet<TId>();
            var skippedRows = new List<TRow>();
            var seenIds = new HashSet<TId>();
            var storedCount = 0;
            var repeatedCount = 0;
            foreach (var row in rows)
            {
                var id = idOf(row);
                if (seenIds.Add(id) == false)
                {
                    repeatedCount++;
                    skippedRows.Add(row);
                }
                else if (storedIds.Contains(id))
                {
                    storedCount++;
                    skippedRows.Add(row);
                }
                else
                {
                    keptRows.Add(row);
                    keptIds.Add(id);
                }
            }
            return new StoredFeedRecordFilterResult<TRow, TId>(keptRows, keptIds, skippedRows, storedCount, repeatedCount, rows.Count);
        }

        /// <summary>
        /// Keeps, in order, the first companion row (a location row, which is mapped with its record's row and has its id) of each id in <paramref name="keptIds"/>.
        /// </summary>
        internal static List<TCompanion> KeepFirstOfKeptIds<TCompanion, TId>(IEnumerable<TCompanion> companions, Func<TCompanion, TId> idOf, IReadOnlySet<TId> keptIds)
        {
            var keptCompanions = new List<TCompanion>();
            var seenIds = new HashSet<TId>();
            foreach (var companion in companions)
            {
                var id = idOf(companion);
                if (keptIds.Contains(id) && seenIds.Add(id))
                {
                    keptCompanions.Add(companion);
                }
            }
            return keptCompanions;
        }

        /// <summary>
        /// The line logged at Info before the recovery.
        /// </summary>
        internal static string CheckingMessage(string recordTypeName, string tableName, int totalCount)
        {
            return $"The write of a batch of {totalCount} {recordTypeName} record(s) failed on a duplicate key. Checking which of them are already in the adapter database's {tableName} table, to write the others.";
        }

        /// <summary>
        /// Logs, after a recovery, one warning with what it skipped and wrote, naming at most <see cref="WarnedGeotabIdCount"/> skipped records, and, with Debug on, one line naming at most <see cref="DebuggedGeotabIdCount"/>. Nothing is logged for each record.
        /// </summary>
        internal static void LogSkipped<TRow, TId>(Logger logger, string recordTypeName, StoredFeedRecordFilterResult<TRow, TId> result, Func<TRow, string> geotabIdOf)
        {
            var skippedCount = result.SkippedRows.Count;
            if (skippedCount == 0)
            {
                // The conflicting row was gone by the time of the lookup.
                logger.Warn($"The {recordTypeName} batch's duplicate key error did not recur; all {result.TotalCount} records were written.");
                return;
            }
            if (result.KeptRows.Count == 0)
            {
                logger.Warn($"All {result.TotalCount} {recordTypeName} records in this batch were already in the database (MyGeotab sent them again, or an earlier attempt was committed although it was reported as failed) and were skipped. Skipped: {ListGeotabIds(result.SkippedRows, geotabIdOf, WarnedGeotabIdCount)}.");
            }
            else
            {
                var repeatedText = result.RepeatedCount == 0 ? string.Empty : $" or appeared more than once in the batch ({result.RepeatedCount})";
                logger.Warn($"{skippedCount} of {result.TotalCount} {recordTypeName} records were already in the database{repeatedText} and were skipped (MyGeotab sent them again); the others were written. Skipped: {ListGeotabIds(result.SkippedRows, geotabIdOf, WarnedGeotabIdCount)}.");
            }
            if (logger.IsDebugEnabled)
            {
                logger.Debug($"{recordTypeName} record(s) skipped because they were already stored: {ListGeotabIds(result.SkippedRows, geotabIdOf, DebuggedGeotabIdCount)}.");
            }
        }

        static string ListGeotabIds<TRow>(List<TRow> rows, Func<TRow, string> geotabIdOf, int maximumCount)
        {
            var listed = string.Join(", ", rows.Take(maximumCount).Select(geotabIdOf));
            return rows.Count > maximumCount ? $"{listed} and {rows.Count - maximumCount} more" : listed;
        }
    }
}
