using System.Data.SqlTypes;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams
{
    /// <summary>
    /// The order each engine sorts its uuids in. The statements leave every comparison of ids to the engine; only a key
    /// list's split sorts ids itself, so that its halves read one after the other keep the statement's order.
    /// </summary>
    public static class UuidOrder
    {
        /// <summary>
        /// SQL Server's order for a <c>uniqueidentifier</c>: its last six bytes first, as <see cref="SqlGuid"/> compares.
        /// </summary>
        public static IComparer<Guid> SqlServer { get; } = Comparer<Guid>.Create((left, right) => new SqlGuid(left).CompareTo(new SqlGuid(right)));

        /// <summary>
        /// PostgreSQL's order for a <c>uuid</c>: its bytes in the order its text writes them.
        /// </summary>
        public static IComparer<Guid> PostgreSql { get; } = Comparer<Guid>.Create((left, right) => left.ToByteArray(bigEndian: true).AsSpan().SequenceCompareTo(right.ToByteArray(bigEndian: true)));

        /// <summary>
        /// The engine's order.
        /// </summary>
        public static IComparer<Guid> For(DataAccessProviderType providerType) => providerType switch
        {
            DataAccessProviderType.PostgreSQL => PostgreSql,
            DataAccessProviderType.SQLServer => SqlServer,
            _ => throw new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.")
        };
    }
}
