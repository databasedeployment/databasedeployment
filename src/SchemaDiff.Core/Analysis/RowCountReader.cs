using Microsoft.Data.SqlClient;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Analysis;

/// <summary>
/// Reads the row count of every user table on the target right before a deployment. The counts
/// come from sys.dm_db_partition_stats, which keeps them per partition, so no table is scanned and
/// a large database answers in milliseconds. The heap or clustered index (index_id 0 or 1) holds
/// every row once, the other indexes are left out so a row is not counted twice.
///
/// The view needs VIEW DATABASE STATE. Without it the reader returns null, which the risk analysis
/// treats as "unknown" and therefore as "has rows". It never returns an empty dictionary for a
/// failure, because that would look like a database of empty tables.
/// </summary>
public static class RowCountReader
{
    internal const string Query = """
        SELECT s.name, o.name, SUM(ps.row_count)
        FROM sys.dm_db_partition_stats AS ps
        INNER JOIN sys.objects AS o ON o.object_id = ps.object_id
        INNER JOIN sys.schemas AS s ON s.schema_id = o.schema_id
        WHERE o.type = 'U' AND o.is_ms_shipped = 0 AND ps.index_id IN (0, 1)
        GROUP BY s.name, o.name;
        """;

    /// <returns>Rows per table, or null when the counts could not be read.</returns>
    public static async Task<IReadOnlyDictionary<ObjectKey, long>?> ReadAsync(
        string connectionString, CancellationToken ct = default)
    {
        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var command = new SqlCommand(Query, connection) { CommandTimeout = 60 };
            await using var reader = await command.ExecuteReaderAsync(ct);

            var counts = new Dictionary<ObjectKey, long>(ObjectKeyComparer.CaseInsensitive);
            while (await reader.ReadAsync(ct))
                counts[new ObjectKey(reader.GetString(0), reader.GetString(1), ObjectKind.Table)] = reader.GetInt64(2);
            return counts;
        }
        catch (SqlException)
        {
            return null;
        }
    }
}
