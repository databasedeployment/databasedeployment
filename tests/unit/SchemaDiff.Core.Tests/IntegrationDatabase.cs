using System.Text;
using Microsoft.Data.SqlClient;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// A throwaway database on the SQL Server named by the SCHEMADIFF_TEST_SQL environment variable.
/// An integration test creates its own database, runs its script in it and drops it again on
/// dispose, so tests never depend on databases someone else left behind. Without the variable the
/// tests are skipped and the unit run stays fast.
/// </summary>
internal sealed class IntegrationDatabase : IAsyncDisposable
{
    public const string Variable = "SCHEMADIFF_TEST_SQL";

    private IntegrationDatabase(string name, string connectionString)
    {
        Name = name;
        ConnectionString = connectionString;
    }

    public string Name { get; }

    /// <summary>Connection string of the test database itself.</summary>
    public string ConnectionString { get; }

    /// <summary>Connection string of the server, or null when integration tests are not configured.</summary>
    public static string? ServerConnectionString =>
        Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } value ? value : null;

    /// <summary>Skips the calling <c>SkippableFact</c> when no test server is configured.</summary>
    public static void SkipWhenUnavailable() =>
        Skip.If(ServerConnectionString is null, $"{Variable} is not set, integration tests are skipped.");

    /// <summary>
    /// True when the test server is Express or LocalDB (engine edition 4). These editions refuse plan
    /// guides, so scripts guard them and tests only expect them on the other editions.
    /// </summary>
    public static async Task<bool> IsExpressEditionAsync()
    {
        var master = new SqlConnectionStringBuilder(ServerConnectionString!) { InitialCatalog = "master" }.ConnectionString;
        await using var connection = new SqlConnection(master);
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT CAST(SERVERPROPERTY('EngineEdition') AS int);", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync()) == 4;
    }

    /// <summary>Creates an empty database with a unique name and runs <paramref name="script"/> in it.</summary>
    public static async Task<IntegrationDatabase> CreateAsync(string label, string script = "")
    {
        var server = ServerConnectionString
            ?? throw new InvalidOperationException($"{Variable} is not set.");
        var name = $"SchemaDiffTest_{label}_{Guid.NewGuid().ToString("N")[..12]}";

        await RunOnMasterAsync(server, $"CREATE DATABASE [{name}];");

        var connectionString = new SqlConnectionStringBuilder(server) { InitialCatalog = name }.ConnectionString;
        var database = new IntegrationDatabase(name, connectionString);
        try
        {
            await database.ExecuteAsync(script);
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
        return database;
    }

    /// <summary>
    /// Runs a script from tests/fixtures that creates its own database (DROP, CREATE and USE), with the
    /// database name in the script replaced by a unique one, so parallel runs never share a database.
    /// </summary>
    public static async Task<IntegrationDatabase> FromFixtureAsync(string fixture, string databaseInScript, string label)
    {
        var server = ServerConnectionString
            ?? throw new InvalidOperationException($"{Variable} is not set.");
        var name = $"SchemaDiffTest_{label}_{Guid.NewGuid().ToString("N")[..12]}";
        var script = (await File.ReadAllTextAsync(Path.Combine(FixturesDirectory(), fixture)))
            .Replace(databaseInScript, name, StringComparison.Ordinal);

        var connectionString = new SqlConnectionStringBuilder(server) { InitialCatalog = name }.ConnectionString;
        var database = new IntegrationDatabase(name, connectionString);
        try
        {
            var master = new SqlConnectionStringBuilder(server) { InitialCatalog = "master" }.ConnectionString;
            await using var connection = new SqlConnection(master);
            await connection.OpenAsync();
            foreach (var batch in Batches(script))
            {
                await using var command = new SqlCommand(batch, connection) { CommandTimeout = 120 };
                await command.ExecuteNonQueryAsync();
            }
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
        return database;
    }

    /// <summary>tests/fixtures of the repository, found by walking up from the test binaries.</summary>
    private static string FixturesDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SchemaDiff.sln")))
                return Path.Combine(dir.FullName, "tests", "fixtures");
        }
        throw new DirectoryNotFoundException("SchemaDiff.sln was not found above the test directory.");
    }

    /// <summary>Runs a script in this database. Batches are separated by lines that only contain GO.</summary>
    public async Task ExecuteAsync(string script)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        foreach (var batch in Batches(script))
        {
            await using var command = new SqlCommand(batch, connection) { CommandTimeout = 120 };
            await command.ExecuteNonQueryAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Pooled connections would keep the database in use.
        SqlConnection.ClearAllPools();
        await RunOnMasterAsync(ServerConnectionString!,
            $"IF DB_ID(N'{Name}') IS NOT NULL BEGIN " +
            $"ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Name}]; END");
    }

    internal static IEnumerable<string> Batches(string script)
    {
        var batch = new StringBuilder();
        foreach (var line in script.Split('\n'))
        {
            if (line.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
            {
                if (batch.ToString().Trim().Length > 0) yield return batch.ToString();
                batch.Clear();
                continue;
            }
            batch.Append(line.TrimEnd('\r')).Append('\n');
        }
        if (batch.ToString().Trim().Length > 0) yield return batch.ToString();
    }

    private static async Task RunOnMasterAsync(string server, string sql)
    {
        var master = new SqlConnectionStringBuilder(server) { InitialCatalog = "master" }.ConnectionString;
        await using var connection = new SqlConnection(master);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }
}
