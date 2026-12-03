using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System.Data.Common;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup
{
    /// <summary>
    /// Start-up step 4: checks that every declared column exists in its table with a type the declared output type
    /// accepts, and names each one that doesn't. Names match exactly: the adapter's identifiers are case-sensitive on both
    /// engines.
    /// </summary>
    public static class DeclarationCheck
    {
        /// <summary>
        /// Checks <paramref name="declarations"/> against the database, and returns a problem for each column missing or of
        /// a type its declaration doesn't accept; empty when all match.
        /// </summary>
        public static async Task<IReadOnlyList<string>> CheckAsync(DbConnection connection, DbTransaction? transaction, DataAccessProviderType providerType, IReadOnlyList<TableDeclaration> declarations, CancellationToken cancellationToken)
        {
            var tableNames = declarations.Select(declaration => declaration.TableName).ToArray();
            var columns = (await connection.QueryAsync<CatalogColumn>(new CommandDefinition(GetCatalogSql(providerType), new { TableNames = tableNames }, transaction, cancellationToken: cancellationToken))).ToList();
            return FindProblems(providerType, declarations, columns);
        }

        /// <summary>
        /// A column as the database's catalog describes it.
        /// </summary>
        internal sealed class CatalogColumn
        {
            public string TableName { get; set; } = string.Empty;
            public string ColumnName { get; set; } = string.Empty;
            public string DataType { get; set; } = string.Empty;
            public int? NumericPrecision { get; set; }
        }

        /// <summary>
        /// Returns the statement that reads the columns of the tables named by @TableNames from information_schema. Dapper
        /// passes the names to PostgreSQL as one array, hence ANY there; it expands them into a list for SQL Server.
        /// </summary>
        internal static string GetCatalogSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "SELECT CAST(table_name AS text) AS \"TableName\", CAST(column_name AS text) AS \"ColumnName\", CAST(data_type AS text) AS \"DataType\", CAST(numeric_precision AS integer) AS \"NumericPrecision\" " +
                    "FROM information_schema.columns WHERE table_schema = 'public' AND CAST(table_name AS text) = ANY(@TableNames);",
                DataAccessProviderType.SQLServer =>
                    "SELECT TABLE_NAME AS [TableName], COLUMN_NAME AS [ColumnName], DATA_TYPE AS [DataType], CAST(NUMERIC_PRECISION AS int) AS [NumericPrecision] " +
                    "FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = N'dbo' AND TABLE_NAME IN @TableNames;",
                _ => throw new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.")
            };
        }

        /// <summary>
        /// Returns a problem for each declared table or column missing, and each column of a type its declaration doesn't
        /// accept.
        /// </summary>
        internal static IReadOnlyList<string> FindProblems(DataAccessProviderType providerType, IReadOnlyList<TableDeclaration> declarations, IReadOnlyList<CatalogColumn> columns)
        {
            var schema = providerType == DataAccessProviderType.PostgreSQL ? "public" : "dbo";
            var problems = new List<string>();
            foreach (var declaration in declarations)
            {
                var tableColumns = columns
                    .Where(column => string.Equals(column.TableName, declaration.TableName, StringComparison.Ordinal))
                    .ToDictionary(column => column.ColumnName, StringComparer.Ordinal);
                if (tableColumns.Count == 0)
                {
                    problems.Add($"The table {schema}.{declaration.TableName} doesn't exist, or the login can't see it.");
                    continue;
                }
                foreach (var declaredColumn in declaration.Columns)
                {
                    if (tableColumns.TryGetValue(declaredColumn.Name, out var column) == false)
                    {
                        problems.Add($"The table {schema}.{declaration.TableName} has no column {declaredColumn.Name}, which the publisher declares as {declaredColumn.Type}.");
                    }
                    else if (IsCompatible(declaredColumn.Type, providerType, column.DataType, column.NumericPrecision) == false)
                    {
                        problems.Add($"The column {schema}.{declaration.TableName}.{declaredColumn.Name} is {column.DataType}, which the publisher's {declaredColumn.Type} declaration doesn't accept; it accepts {DescribeAccepted(declaredColumn.Type, providerType)}.");
                    }
                }
            }
            return problems;
        }

        /// <summary>
        /// Whether a column of <paramref name="dataType"/> (as information_schema names it) can be published as
        /// <paramref name="parquetType"/>: the declared type is at least as wide.
        /// </summary>
        internal static bool IsCompatible(ParquetType parquetType, DataAccessProviderType providerType, string dataType, int? numericPrecision)
        {
            if (parquetType == ParquetType.Double && providerType == DataAccessProviderType.SQLServer)
            {
                // SQL Server names both float(53) and float(24) "float"; only the former is a double.
                return dataType == "float" && numericPrecision == 53;
            }
            return GetAcceptedTypes(parquetType, providerType).Contains(dataType, StringComparer.Ordinal);
        }

        static string[] GetAcceptedTypes(ParquetType parquetType, DataAccessProviderType providerType)
        {
            var postgreSql = providerType == DataAccessProviderType.PostgreSQL;
            return parquetType switch
            {
                ParquetType.Int64 => ["bigint"],
                ParquetType.Int32 => postgreSql ? ["integer", "smallint"] : ["int", "smallint", "tinyint"],
                ParquetType.Int16 => postgreSql ? ["smallint"] : ["smallint", "tinyint"],
                ParquetType.Boolean => postgreSql ? ["boolean"] : ["bit"],
                ParquetType.Double => postgreSql ? ["double precision"] : ["float"],
                ParquetType.Float => ["real"],
                ParquetType.String => postgreSql ? ["text", "character varying", "character"] : ["nvarchar", "varchar", "nchar", "char"],
                ParquetType.Uuid => postgreSql ? ["uuid"] : ["uniqueidentifier"],
                ParquetType.Bytes => postgreSql ? ["bytea"] : ["varbinary"],
                ParquetType.Timestamp => postgreSql ? ["timestamp without time zone"] : ["datetime2"],
                _ => throw new NotSupportedException($"The '{parquetType}' ParquetType is not supported.")
            };
        }

        static string DescribeAccepted(ParquetType parquetType, DataAccessProviderType providerType)
        {
            var accepted = GetAcceptedTypes(parquetType, providerType);
            if (parquetType == ParquetType.Double && providerType == DataAccessProviderType.SQLServer)
            {
                accepted = ["float(53)"];
            }
            return string.Join(" or ", accepted);
        }
    }
}
