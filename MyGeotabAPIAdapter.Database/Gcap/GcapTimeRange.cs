#nullable enable
using System;
using System.Collections.Generic;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// The lowest and highest of a set of times: a batch's stamps or partition keys, before <see cref="GcapManifestEntry"/>
    /// widens them.
    /// </summary>
    public readonly record struct GcapTimeRange(DateTime Min, DateTime Max)
    {
        /// <summary>
        /// Returns the range of <paramref name="selector"/> over <paramref name="items"/>, in one pass, or null when there
        /// are no items.
        /// </summary>
        public static GcapTimeRange? Of<T>(IEnumerable<T> items, Func<T, DateTime> selector)
        {
            GcapTimeRange? range = null;
            foreach (var item in items)
            {
                range = Include(range, selector(item));
            }
            return range;
        }

        /// <summary>
        /// Returns the range of <paramref name="selector"/> over <paramref name="items"/>, skipping null values, or null when
        /// there are no values.
        /// </summary>
        public static GcapTimeRange? Of<T>(IEnumerable<T> items, Func<T, DateTime?> selector)
        {
            GcapTimeRange? range = null;
            foreach (var item in items)
            {
                if (selector(item) is DateTime value)
                {
                    range = Include(range, value);
                }
            }
            return range;
        }

        /// <summary>
        /// Returns the smallest range that covers every non-null range in <paramref name="ranges"/>, or null when all are
        /// null.
        /// </summary>
        public static GcapTimeRange? Union(params GcapTimeRange?[] ranges)
        {
            GcapTimeRange? union = null;
            foreach (var range in ranges)
            {
                if (range is GcapTimeRange value)
                {
                    union = Include(Include(union, value.Min), value.Max);
                }
            }
            return union;
        }

        static GcapTimeRange Include(GcapTimeRange? range, DateTime value)
        {
            if (range is not GcapTimeRange current)
            {
                return new GcapTimeRange(value, value);
            }
            return new GcapTimeRange(value < current.Min ? value : current.Min, value > current.Max ? value : current.Max);
        }
    }
}
