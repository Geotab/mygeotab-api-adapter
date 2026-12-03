using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The test's own reading of published values, independent of the publisher's conversions: a value the engine
    /// returned as the file must hold it, the DuckDB select list that reads a file's columns in the same form, and a
    /// comparison by content.
    /// </summary>
    static class PublishedValues
    {
        /// <summary>
        /// Compares published values by content: arrays element by element, floating values bit for bit (so -0.0 isn't
        /// 0.0, and NaN is NaN).
        /// </summary>
        public static IEqualityComparer<object> Comparer { get; } = new ContentComparer();

        /// <summary>
        /// Returns a value the engine returned as the file must hold it: a uuid as its lowercase text, a time as
        /// microseconds since 1970, floored; integers widened to the declared type; NULL as null.
        /// </summary>
        public static object AsPublished(ParquetType type, object value)
        {
            if (value is null or DBNull)
            {
                return null;
            }
            return type switch
            {
                ParquetType.Int64 => Convert.ToInt64(value),
                ParquetType.Int32 => Convert.ToInt32(value),
                ParquetType.Int16 => Convert.ToInt16(value),
                ParquetType.Boolean => (bool)value,
                ParquetType.Double => (double)value,
                ParquetType.Float => (float)value,
                ParquetType.String => (string)value,
                ParquetType.Uuid => ((Guid)value).ToString("D"),
                ParquetType.Bytes => (byte[])value,
                ParquetType.Timestamp => ParquetReadBack.Microseconds((DateTime)value),
                _ => throw new NotSupportedException(type.ToString())
            };
        }

        /// <summary>
        /// Returns a value DuckDB read from a file, selected through <see cref="DuckDbSelectList"/>, in the form
        /// <see cref="AsPublished"/> gives: DuckDB returns a 16-bit integer as such, and the rest as they are.
        /// </summary>
        public static object AsRead(ParquetType type, object value)
        {
            return value == null ? null : type switch
            {
                ParquetType.Int16 => Convert.ToInt16(value),
                ParquetType.Int32 => Convert.ToInt32(value),
                ParquetType.Int64 => Convert.ToInt64(value),
                _ => value
            };
        }

        /// <summary>
        /// The DuckDB select list of <paramref name="columns"/>, a timestamp as its microseconds since 1970.
        /// </summary>
        public static string DuckDbSelectList(IEnumerable<ColumnDeclaration> columns) =>
            string.Join(", ", columns.Select(column => column.Type == ParquetType.Timestamp ? $"epoch_us(\"{column.Name}\")" : $"\"{column.Name}\""));

        /// <summary>
        /// A value as a failure message shows it.
        /// </summary>
        public static string Show(object value) => value switch
        {
            null => "NULL",
            byte[] bytes => "0x" + Convert.ToHexString(bytes),
            string text => $"'{text}'",
            double number => number.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            float number => number.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)
        };

        sealed class ContentComparer : IEqualityComparer<object>
        {
            public new bool Equals(object x, object y)
            {
                return (x, y) switch
                {
                    (null, null) => true,
                    (byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b),
                    (double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b),
                    (float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b),
                    _ => object.Equals(x, y)
                };
            }

            public int GetHashCode(object obj) => 0;
        }
    }
}
