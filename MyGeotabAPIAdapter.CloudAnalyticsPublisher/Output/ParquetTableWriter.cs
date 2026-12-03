using System.Data.Common;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// Writes a published table's data file through an <see cref="IParquetFileBuilder"/>: the declared columns, every one
    /// OPTIONAL, converted from the reader by <see cref="ColumnValueReader"/>, then the publisher's four REQUIRED columns,
    /// with the footer of <see cref="FileFooter.ForDataFile"/>. It keeps the partition key's range for the publication
    /// log. After any exception it can only be disposed, which deletes the file.
    /// </summary>
    public sealed class ParquetTableWriter : IParquetTableWriter
    {
        readonly IParquetFileBuilder builder;
        readonly OutputFileIdentity identity;
        readonly int declaredCount;
        readonly int partitionKeyOrdinal;
        readonly string kindName;
        DbDataReader? boundReader;
        ColumnValueReader.CopyValue[] copiers = [];
        long keyFromTicks = long.MaxValue;
        long keyToTicks = long.MinValue;

        /// <summary>
        /// Starts a data file at <paramref name="path"/> for <paramref name="declaration"/>, identified by
        /// <paramref name="identity"/>, which must be valid (<see cref="OutputFileIdentity.Validate"/>).
        /// </summary>
        public ParquetTableWriter(IParquetFileBuilderFactory builderFactory, string path, TableDeclaration declaration, OutputFileIdentity identity)
        {
            var footer = FileFooter.ForDataFile(declaration, identity);
            Declaration = declaration;
            this.identity = identity;
            declaredCount = declaration.Columns.Count;
            kindName = identity.Kind.ToOutputName();
            partitionKeyOrdinal = -1;
            if (declaration.PartitionKey != null)
            {
                partitionKeyOrdinal = declaration.Columns.ToList().FindIndex(column => string.Equals(column.Name, declaration.PartitionKey, StringComparison.Ordinal));
                if (partitionKeyOrdinal < 0 || declaration.Columns[partitionKeyOrdinal].Type != ParquetType.Timestamp)
                {
                    throw new ArgumentException($"{declaration.TableName}'s partition key {declaration.PartitionKey} must be one of its declared timestamp columns.", nameof(declaration));
                }
            }
            var columns = declaration.Columns
                .Select(column => new OutputColumn(column.Name, column.Type, Required: false))
                .Concat(PublisherColumns.All)
                .ToArray();
            builder = builderFactory.Create(path, columns, footer);
        }

        /// <inheritdoc/>
        public TableDeclaration Declaration { get; }

        /// <inheritdoc/>
        public long RowCount => builder.RowCount;

        /// <inheritdoc/>
        public long EstimatedBytes => builder.EstimatedBytes;

        /// <inheritdoc/>
        public void Append(DbDataReader reader, long position)
        {
            if (position < identity.PositionFirst || position > identity.PositionLast)
            {
                throw new ArgumentOutOfRangeException(nameof(position), position, $"A row of this {kindName} file of {Declaration.TableName} must carry a position from {identity.PositionFirst} to {identity.PositionLast}.");
            }
            if (ReferenceEquals(reader, boundReader) == false)
            {
                copiers = ColumnValueReader.Bind(reader, Declaration);
                boundReader = reader;
            }
            for (var ordinal = 0; ordinal < declaredCount; ordinal++)
            {
                copiers[ordinal](reader, ordinal, builder);
            }
            builder.SetInt64(declaredCount, identity.Generation);
            builder.SetInt64(declaredCount + 1, position);
            builder.SetString(declaredCount + 2, kindName);
            builder.SetString(declaredCount + 3, identity.SourceName);
            if (partitionKeyOrdinal >= 0 && reader.IsDBNull(partitionKeyOrdinal) == false)
            {
                var ticks = OutputTimes.ToWholeMicroseconds(reader.GetDateTime(partitionKeyOrdinal)).Ticks;
                keyFromTicks = Math.Min(keyFromTicks, ticks);
                keyToTicks = Math.Max(keyToTicks, ticks);
            }
            builder.EndRow();
        }

        /// <inheritdoc/>
        public BuiltFile Close()
        {
            var built = builder.Close();
            if (keyFromTicks > keyToTicks)
            {
                return built;
            }
            return built with { KeyFrom = new DateTime(keyFromTicks, DateTimeKind.Utc), KeyTo = new DateTime(keyToTicks, DateTimeKind.Utc) };
        }

        /// <summary>
        /// Deletes the file unless <see cref="Close"/> returned it.
        /// </summary>
        public void Dispose()
        {
            builder.Dispose();
        }
    }

    /// <summary>
    /// Creates <see cref="ParquetTableWriter"/>s over one <see cref="IParquetFileBuilderFactory"/>.
    /// </summary>
    public sealed class ParquetTableWriterFactory(IParquetFileBuilderFactory builderFactory) : IParquetTableWriterFactory
    {
        /// <inheritdoc/>
        public IParquetTableWriter Create(string path, TableDeclaration declaration, OutputFileIdentity identity)
        {
            return new ParquetTableWriter(builderFactory, path, declaration, identity);
        }
    }
}
