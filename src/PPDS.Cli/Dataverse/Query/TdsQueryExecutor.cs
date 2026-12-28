using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using PPDS.Dataverse.Query.Execution;

namespace PPDS.Dataverse.Query;

/// <summary>
/// Executes SQL queries against Dataverse's TDS Endpoint using the SQL Server wire protocol.
/// The TDS Endpoint provides read-only access to Dataverse data on port 5558.
/// </summary>
public partial class TdsQueryExecutor : ITdsQueryExecutor
{
    private readonly string _orgUrl;
    private readonly Func<CancellationToken, Task<string>> _tokenProvider;
    private readonly ILogger<TdsQueryExecutor>? _logger;

    /// <summary>
    /// The port used by the Dataverse TDS Endpoint.
    /// </summary>
    /// <remarks>Dataverse TDS Endpoint always listens on port 5558.</remarks>
    public const int TdsPort = 5558;

    /// <summary>
    /// How long one query may run. Dataverse itself stops a query after five minutes; the SqlClient default of
    /// 30 seconds would stop queries that Dataverse allows.
    /// </summary>
    internal const int CommandTimeoutSeconds = 300;

    /// <summary>A statement that writes. Dataverse refuses it too; this says so without a connection.</summary>
    [GeneratedRegex(@"^\s*(INSERT|UPDATE|DELETE|MERGE|TRUNCATE|DROP|CREATE|ALTER)(\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WriteStatement();

    /// <summary>How long a caller waits for a query to close.</summary>
    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Initializes a new instance of the <see cref="TdsQueryExecutor"/> class.
    /// </summary>
    /// <param name="orgUrl">
    /// The Dataverse organization URL (e.g., "https://org.crm.dynamics.com").
    /// </param>
    /// <param name="tokenProvider">
    /// A function that provides a valid MSAL access token for the Dataverse environment.
    /// Called for each query execution to ensure fresh tokens.
    /// </param>
    /// <param name="logger">Optional logger.</param>
    public TdsQueryExecutor(
        string orgUrl,
        Func<CancellationToken, Task<string>> tokenProvider,
        ILogger<TdsQueryExecutor>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orgUrl);
        _orgUrl = NormalizeOrgUrl(orgUrl);
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<QueryResult> ExecuteSqlAsync(
        string sql,
        int? maxRows = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        if (WriteStatement().IsMatch(sql))
        {
            throw new QueryExecutionException(
                QueryErrorCode.TdsIncompatible,
                "The SQL endpoint only reads. Send one SELECT statement.");
        }

        var stopwatch = Stopwatch.StartNew();

        _logger?.LogDebug("Executing TDS query against {OrgUrl}", _orgUrl);

        var token = await _tokenProvider(cancellationToken).ConfigureAwait(false);
        var connectionString = BuildConnectionString(_orgUrl);

        List<QueryColumn> columns;
        var records = new List<IReadOnlyDictionary<string, QueryValue>>();
        var moreRecords = false;
        var connecting = true;
        SqlConnection? connection = null;
        SqlCommand? command = null;
        SqlDataReader? reader = null;

        try
        {
            connection = new SqlConnection(connectionString);
            connection.AccessToken = token;

            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            connecting = false;

            command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandType = CommandType.Text;
            command.CommandTimeout = CommandTimeoutSeconds;

            reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            columns = ExtractColumnsFromReader(reader);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (maxRows.HasValue && records.Count >= maxRows.Value)
                {
                    // A further row exists: say so, and leave the rest unread. The query is not cancelled for this:
                    // see ReleaseAsync.
                    moreRecords = true;
                    break;
                }

                records.Add(MapReaderRow(reader, columns));
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // SqlClient reports a cancelled command as a SqlException.
            throw new OperationCanceledException(cancellationToken);
        }
        catch (SqlException ex)
        {
            throw TdsError.Create(ex.Number, ex.Message, connecting, ex);
        }
        finally
        {
            await ReleaseAsync(connection, command, reader).ConfigureAwait(false);
        }

        stopwatch.Stop();

        _logger?.LogInformation(
            "TDS query returned {Count} records in {ElapsedMs}ms",
            records.Count, stopwatch.ElapsedMilliseconds);

        // Infer entity name from the SQL (best effort)
        var entityName = InferEntityName(sql);

        return new QueryResult
        {
            EntityLogicalName = entityName ?? "tds_query",
            Columns = columns,
            Records = records,
            Count = records.Count,
            TotalCount = null,
            MoreRecords = moreRecords,
            PagingCookie = null,
            PageNumber = 1,
            ExecutionTimeMs = stopwatch.ElapsedMilliseconds,
            ExecutedFetchXml = null,
            IsAggregate = false
        };
    }

    /// <summary>
    /// Closes the query, and waits only a moment for that.
    /// </summary>
    /// <remarks>
    /// Closing a reader reads what is left of the result, up to the command's time limit. The caller already has its
    /// rows or its cancellation, so the rest finishes in the background. The rest is not cancelled to save that time:
    /// after a cancelled query the endpoint was seen to refuse new connections for about 30 seconds, and after a
    /// query read to its end it was not (#1799). Callers therefore put their row limit in the statement.
    /// </remarks>
    private async Task ReleaseAsync(SqlConnection? connection, SqlCommand? command, SqlDataReader? reader)
    {
        var release = Task.Run(async () =>
        {
            try
            {
                if (reader != null) await reader.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException or System.IO.IOException)
            {
                _logger?.LogDebug(ex, "Closing the TDS query failed");
            }
            finally
            {
                if (command != null) await command.DisposeAsync().ConfigureAwait(false);
                if (connection != null) await connection.DisposeAsync().ConfigureAwait(false);
            }
        });

        if (await Task.WhenAny(release, Task.Delay(CloseGrace)).ConfigureAwait(false) != release)
        {
            _logger?.LogWarning(
                "Dataverse is still running a TDS query whose result is no longer read. That can take up to {Seconds} seconds.",
                CommandTimeoutSeconds);
        }
    }

    /// <summary>
    /// Builds the SQL Server connection string for the TDS Endpoint.
    /// </summary>
    /// <param name="orgHost">The normalized org hostname.</param>
    /// <returns>The connection string.</returns>
    public static string BuildConnectionString(string orgHost)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = $"{orgHost},{TdsPort}",
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = false,
            ConnectTimeout = 30,
        };

        return builder.ConnectionString;
    }

    /// <summary>
    /// Extracts column metadata from the SqlDataReader schema.
    /// </summary>
    public static List<QueryColumn> ExtractColumnsFromReader(SqlDataReader reader)
    {
        var names = GetUniqueColumnNames(
            Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList());
        var columns = new List<QueryColumn>();

        for (var i = 0; i < reader.FieldCount; i++)
        {
            var name = names[i];
            var fieldType = reader.GetFieldType(i);
            var dataType = MapClrTypeToColumnType(fieldType);

            columns.Add(new QueryColumn
            {
                LogicalName = name,
                DataType = dataType
            });
        }

        return columns;
    }

    /// <summary>
    /// Gives every result column a name of its own, because a row is stored by column name and SQL allows two
    /// columns with one name (<c>SELECT a.name, c.name</c>) and columns with none (<c>SELECT COUNT(*)</c>).
    /// A repeated name gets a number (<c>name</c>, <c>name_2</c>); an unnamed column is named by its position
    /// (<c>column1</c>). Names that are already unique are never changed.
    /// </summary>
    internal static IReadOnlyList<string> GetUniqueColumnNames(IReadOnlyList<string> names)
    {
        var reserved = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(names.Count);

        for (var i = 0; i < names.Count; i++)
        {
            var unnamed = string.IsNullOrEmpty(names[i]);
            var baseName = unnamed ? $"column{i + 1}" : names[i];
            var name = baseName;

            for (var n = 2; used.Contains(name) || ((unnamed || n > 2) && reserved.Contains(name)); n++)
            {
                name = $"{baseName}_{n}";
            }

            used.Add(name);
            result.Add(name);
        }

        return result;
    }

    /// <summary>
    /// Reads a decimal without its padding. The endpoint sends every decimal with 17 decimal places
    /// (1.10 arrives as 1.10000000000000000), which for a large amount is more digits than a .NET decimal holds.
    /// A value whose real digits still do not fit is returned as text, exactly, and never rounded.
    /// </summary>
    internal static object ReadDecimal(SqlDecimal value)
    {
        var text = value.ToString();
        if (text.Contains('.'))
        {
            text = text.TrimEnd('0').TrimEnd('.');
        }

        // 28 significant digits always fit a .NET decimal.
        return text.Count(char.IsAsciiDigit) <= 28
            ? decimal.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture)
            : text;
    }

    /// <summary>
    /// Maps a single row from the SqlDataReader to a record dictionary.
    /// </summary>
    public static Dictionary<string, QueryValue> MapReaderRow(
        SqlDataReader reader,
        List<QueryColumn> columns)
    {
        var record = new Dictionary<string, QueryValue>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            object? value = null;
            if (!reader.IsDBNull(i))
            {
                value = column.DataType == QueryColumnType.Decimal
                    ? ReadDecimal(reader.GetSqlDecimal(i))
                    : reader.GetValue(i);
            }

            record[column.LogicalName] = MapSqlValue(value);
        }

        return record;
    }

    /// <summary>
    /// Maps a raw SQL value to a <see cref="QueryValue"/>.
    /// Handles DBNull, common .NET types, and falls back to string representation.
    /// </summary>
    public static QueryValue MapSqlValue(object? value)
    {
        if (value == null || value == DBNull.Value)
        {
            return QueryValue.Null;
        }

        return value switch
        {
            string s => QueryValue.Simple(s),
            byte tiny => QueryValue.Simple((int)tiny),
            short small => QueryValue.Simple((int)small),
            int i => QueryValue.Simple(i),
            long l => QueryValue.Simple(l),
            decimal d => QueryValue.Simple(d),
            float f => QueryValue.Simple((double)f),
            double dbl => QueryValue.Simple(dbl),
            DateTime dt => QueryValue.WithFormatting(dt, dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
            DateTimeOffset dto => QueryValue.WithFormatting(dto.UtcDateTime, dto.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
            Guid g => QueryValue.Simple(g),
            bool b => QueryValue.WithFormatting(b, b ? "Yes" : "No"),
            byte[] bytes => QueryValue.Simple($"[Binary: {bytes.Length} bytes]"),
            _ => QueryValue.Simple(value.ToString())
        };
    }

    /// <summary>
    /// Maps a CLR type from SqlDataReader to a <see cref="QueryColumnType"/>.
    /// </summary>
    public static QueryColumnType MapClrTypeToColumnType(Type? clrType)
    {
        if (clrType == null)
        {
            return QueryColumnType.Unknown;
        }

        if (clrType == typeof(string))
            return QueryColumnType.String;
        if (clrType == typeof(int) || clrType == typeof(short) || clrType == typeof(byte))
            return QueryColumnType.Integer;
        if (clrType == typeof(long))
            return QueryColumnType.BigInt;
        if (clrType == typeof(decimal))
            return QueryColumnType.Decimal;
        if (clrType == typeof(float) || clrType == typeof(double))
            return QueryColumnType.Double;
        if (clrType == typeof(bool))
            return QueryColumnType.Boolean;
        if (clrType == typeof(DateTime) || clrType == typeof(DateTimeOffset))
            return QueryColumnType.DateTime;
        if (clrType == typeof(Guid))
            return QueryColumnType.Guid;
        if (clrType == typeof(byte[]))
            return QueryColumnType.Image;

        return QueryColumnType.Unknown;
    }

    /// <summary>
    /// Normalizes an org URL to just the hostname portion.
    /// </summary>
    private static string NormalizeOrgUrl(string orgUrl)
    {
        // Remove protocol prefix if present
        if (Uri.TryCreate(orgUrl, UriKind.Absolute, out var uri))
        {
            return uri.Host;
        }

        // Already a hostname — strip trailing slash
        return orgUrl.TrimEnd('/');
    }

    /// <summary>
    /// Attempts to infer the entity logical name from a SQL statement.
    /// Looks for the FROM clause and extracts the table name.
    /// </summary>
    public static string? InferEntityName(string sql)
    {
        // Simple regex-free approach: find "FROM" keyword and take the next word
        var upper = sql.ToUpperInvariant();
        var fromIndex = upper.IndexOf("FROM", StringComparison.Ordinal);
        if (fromIndex < 0)
        {
            return null;
        }

        var afterFrom = sql.Substring(fromIndex + 4).TrimStart();
        if (afterFrom.Length == 0)
        {
            return null;
        }

        // Take characters until whitespace or special chars
        var endIndex = 0;
        while (endIndex < afterFrom.Length &&
               !char.IsWhiteSpace(afterFrom[endIndex]) &&
               afterFrom[endIndex] != '(' &&
               afterFrom[endIndex] != ')' &&
               afterFrom[endIndex] != ';')
        {
            endIndex++;
        }

        return endIndex > 0 ? afterFrom.Substring(0, endIndex).ToLowerInvariant() : null;
    }
}
