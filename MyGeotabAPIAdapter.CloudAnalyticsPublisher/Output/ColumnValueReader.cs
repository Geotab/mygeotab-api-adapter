using System.Data.Common;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// Converts a database reader's values into a file's declared columns. A reader binds once: each of its columns must
    /// have the declared name, at the declared position, and a CLR type the declared output type accepts, which picks the
    /// column's accessor. Values are published as stored: a uuid as its 36 lowercase characters, a date-time as the UTC
    /// instant it holds, never converted, a NULL as null.
    /// </summary>
    public static class ColumnValueReader
    {
        /// <summary>
        /// Copies the value at a reader's ordinal into the same column of a file.
        /// </summary>
        public delegate void CopyValue(DbDataReader reader, int ordinal, IParquetFileBuilder builder);

        /// <summary>
        /// Returns one accessor per declared column of <paramref name="declaration"/> for <paramref name="reader"/>, whose
        /// columns must be the declaration's, in order, or throws an <see cref="InvalidOperationException"/> naming the
        /// first that isn't.
        /// </summary>
        public static CopyValue[] Bind(DbDataReader reader, TableDeclaration declaration)
        {
            var columns = declaration.Columns;
            if (reader.FieldCount != columns.Count)
            {
                throw new InvalidOperationException($"The read of {declaration.TableName} returned {reader.FieldCount} columns; its declaration has {columns.Count}.");
            }
            var copiers = new CopyValue[columns.Count];
            for (var ordinal = 0; ordinal < columns.Count; ordinal++)
            {
                var declared = columns[ordinal];
                var name = reader.GetName(ordinal);
                if (string.Equals(name, declared.Name, StringComparison.Ordinal) == false)
                {
                    throw new InvalidOperationException($"The read of {declaration.TableName} returned {name} at position {ordinal + 1}, where its declaration has {declared.Name}.");
                }
                var fieldType = reader.GetFieldType(ordinal);
                copiers[ordinal] = Choose(declared.Type, fieldType)
                    ?? throw new InvalidOperationException($"The read of {declaration.TableName} returned {declared.Name} as {fieldType.FullName}, which its {declared.Type} declaration doesn't accept.");
            }
            return copiers;
        }

        static CopyValue? Choose(ParquetType type, Type fieldType)
        {
            return type switch
            {
                ParquetType.Int64 when fieldType == typeof(long) => Copy((reader, ordinal) => reader.GetInt64(ordinal), (builder, column, value) => builder.SetInt64(column, value)),
                ParquetType.Int32 when fieldType == typeof(int) => Copy((reader, ordinal) => reader.GetInt32(ordinal), (builder, column, value) => builder.SetInt32(column, value)),
                ParquetType.Int32 when fieldType == typeof(short) => Copy((reader, ordinal) => (int)reader.GetInt16(ordinal), (builder, column, value) => builder.SetInt32(column, value)),
                ParquetType.Int32 when fieldType == typeof(byte) => Copy((reader, ordinal) => (int)reader.GetByte(ordinal), (builder, column, value) => builder.SetInt32(column, value)),
                ParquetType.Int16 when fieldType == typeof(short) => Copy((reader, ordinal) => reader.GetInt16(ordinal), (builder, column, value) => builder.SetInt16(column, value)),
                ParquetType.Int16 when fieldType == typeof(byte) => Copy((reader, ordinal) => (short)reader.GetByte(ordinal), (builder, column, value) => builder.SetInt16(column, value)),
                ParquetType.Boolean when fieldType == typeof(bool) => Copy((reader, ordinal) => reader.GetBoolean(ordinal), (builder, column, value) => builder.SetBoolean(column, value)),
                ParquetType.Double when fieldType == typeof(double) => Copy((reader, ordinal) => reader.GetDouble(ordinal), (builder, column, value) => builder.SetDouble(column, value)),
                ParquetType.Float when fieldType == typeof(float) => Copy((reader, ordinal) => reader.GetFloat(ordinal), (builder, column, value) => builder.SetFloat(column, value)),
                ParquetType.String when fieldType == typeof(string) => Copy((reader, ordinal) => reader.GetString(ordinal), (builder, column, value) => builder.SetString(column, value)),
                ParquetType.Uuid when fieldType == typeof(Guid) => Copy((reader, ordinal) => reader.GetGuid(ordinal).ToString("D"), (builder, column, value) => builder.SetString(column, value)),
                ParquetType.Bytes when fieldType == typeof(byte[]) => Copy((reader, ordinal) => reader.GetFieldValue<byte[]>(ordinal), (builder, column, value) => builder.SetBytes(column, value)),
                ParquetType.Timestamp when fieldType == typeof(DateTime) => Copy((reader, ordinal) => reader.GetDateTime(ordinal), (builder, column, value) => builder.SetTimestamp(column, value)),
                _ => null
            };
        }

        static CopyValue Copy<T>(Func<DbDataReader, int, T> read, Action<IParquetFileBuilder, int, T> write)
        {
            return (reader, ordinal, builder) =>
            {
                if (reader.IsDBNull(ordinal))
                {
                    builder.SetNull(ordinal);
                }
                else
                {
                    write(builder, ordinal, read(reader, ordinal));
                }
            };
        }
    }
}
