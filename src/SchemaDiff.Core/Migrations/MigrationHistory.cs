using Microsoft.Data.SqlClient;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Migrations;

/// <summary>One row of the history table.</summary>
/// <param name="SchemaHash">Hash of the live schema right after the migration ran, null for a failed run.</param>
public sealed record AppliedMigration(
    int Version, string Description, string Checksum, DateTime AppliedAt, string AppliedBy, bool Success, string? SchemaHash);

/// <summary>
/// The <c>dbo.__SchemaDiffMigrations</c> table in the target database. It records every migration
/// that ran: its version, description, the SHA-256 checksum of the file, when and by whom, whether
/// it succeeded, and the hash of the schema right after it. A failed run is recorded as well and
/// is pending again on the next run.
/// </summary>
public static class MigrationHistory
{
    public const string Schema = "dbo";
    public const string Table = "__SchemaDiffMigrations";

    /// <summary>The history table as an object key, so schema hashes and comparisons can leave it out.</summary>
    public static readonly ObjectKey Key = new(Schema, Table, ObjectKind.Table);

    internal const string CreateSql = """
        IF OBJECT_ID(N'[dbo].[__SchemaDiffMigrations]', N'U') IS NULL
        CREATE TABLE [dbo].[__SchemaDiffMigrations]
        (
            [version]     int           NOT NULL CONSTRAINT [PK___SchemaDiffMigrations] PRIMARY KEY,
            [description] nvarchar(200) NOT NULL,
            [checksum]    char(64)      NOT NULL,
            [applied_at]  datetime2(3)  NOT NULL CONSTRAINT [DF___SchemaDiffMigrations_applied_at] DEFAULT (SYSUTCDATETIME()),
            [applied_by]  nvarchar(128) NOT NULL CONSTRAINT [DF___SchemaDiffMigrations_applied_by] DEFAULT (SUSER_SNAME()),
            [success]     bit           NOT NULL,
            [schema_hash] char(64)      NULL
        );
        """;

    private const string SelectSql = """
        SELECT [version], [description], [checksum], [applied_at], [applied_by], [success], [schema_hash]
        FROM [dbo].[__SchemaDiffMigrations]
        ORDER BY [version];
        """;

    // A version that failed before is updated in place, so the table keeps one row per version.
    private const string RecordSql = """
        UPDATE [dbo].[__SchemaDiffMigrations]
        SET [description] = @description, [checksum] = @checksum, [applied_at] = SYSUTCDATETIME(),
            [applied_by] = SUSER_SNAME(), [success] = @success, [schema_hash] = @schemaHash
        WHERE [version] = @version;
        IF @@ROWCOUNT = 0
            INSERT [dbo].[__SchemaDiffMigrations] ([version], [description], [checksum], [success], [schema_hash])
            VALUES (@version, @description, @checksum, @success, @schemaHash);
        """;

    /// <summary>Creates the history table when it does not exist yet.</summary>
    public static async Task EnsureAsync(string connectionString, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(connectionString, ct);
        await using var command = new SqlCommand(CreateSql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Every recorded migration in version order. Empty when the table does not exist yet.</summary>
    public static async Task<IReadOnlyList<AppliedMigration>> ReadAsync(string connectionString, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(connectionString, ct);
        await using (var exists = new SqlCommand("SELECT OBJECT_ID(N'[dbo].[__SchemaDiffMigrations]', N'U');", connection))
        {
            if (await exists.ExecuteScalarAsync(ct) is null or DBNull) return [];
        }

        var rows = new List<AppliedMigration>();
        await using var command = new SqlCommand(SelectSql, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add(new AppliedMigration(
                reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetDateTime(3),
                reader.GetString(4), reader.GetBoolean(5), reader.IsDBNull(6) ? null : reader.GetString(6)));
        }
        return rows;
    }

    /// <summary>Records one run of a migration. The table is created when needed.</summary>
    public static async Task RecordAsync(string connectionString, MigrationFile migration, string checksum,
        bool success, string? schemaHash, CancellationToken ct = default)
    {
        await EnsureAsync(connectionString, ct);
        await using var connection = await OpenAsync(connectionString, ct);
        await using var command = new SqlCommand(RecordSql, connection);
        command.Parameters.Add(new SqlParameter("@version", System.Data.SqlDbType.Int) { Value = migration.Version });
        command.Parameters.Add(new SqlParameter("@description", System.Data.SqlDbType.NVarChar, 200)
        {
            Value = migration.Description.Length > 200 ? migration.Description[..200] : migration.Description,
        });
        command.Parameters.Add(new SqlParameter("@checksum", System.Data.SqlDbType.Char, 64) { Value = checksum });
        command.Parameters.Add(new SqlParameter("@success", System.Data.SqlDbType.Bit) { Value = success });
        command.Parameters.Add(new SqlParameter("@schemaHash", System.Data.SqlDbType.Char, 64) { Value = (object?)schemaHash ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<SqlConnection> OpenAsync(string connectionString, CancellationToken ct)
    {
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
