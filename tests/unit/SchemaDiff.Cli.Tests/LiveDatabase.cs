using Microsoft.Data.SqlClient;
using SchemaDiff.Core.Execution;

namespace SchemaDiff.Cli.Tests;

/// <summary>
/// A throwaway database for the CLI integration tests, on the server named by SCHEMADIFF_TEST_SQL.
/// Without the variable the tests are skipped. Every database gets a random suffix and is dropped
/// on dispose. SCHEMADIFF_TEST_DB_PREFIX changes the name prefix.
/// </summary>
internal sealed class LiveDatabase : IDisposable
{
    public const string ServerVariable = "SCHEMADIFF_TEST_SQL";
    public const string PrefixVariable = "SCHEMADIFF_TEST_DB_PREFIX";

    private readonly string _server;

    private LiveDatabase(string server, string name)
    {
        _server = server;
        Name = name;
        ConnectionString = new SqlConnectionStringBuilder(server) { InitialCatalog = name }.ConnectionString;
    }

    public string Name { get; }

    public string ConnectionString { get; }

    public static string Server()
    {
        var server = Environment.GetEnvironmentVariable(ServerVariable);
        Skip.If(string.IsNullOrWhiteSpace(server), $"{ServerVariable} is not set, the integration test is skipped.");
        return server!;
    }

    /// <summary>
    /// Creates a database from a script in tests/fixtures, with the database name of the script
    /// and the sqlcmd variables replaced, so the fixture runs under a private name.
    /// </summary>
    public static LiveDatabase FromFixture(string fixture, string scriptDatabase, string purpose,
        IReadOnlyDictionary<string, string>? variables = null)
    {
        var database = new LiveDatabase(Server(), NewName(purpose));
        var script = File.ReadAllText(Path.Combine(FixtureFolder(), fixture)).Replace(scriptDatabase, database.Name);
        foreach (var (name, value) in variables ?? new Dictionary<string, string>())
            script = script.Replace($"$({name})", value);

        try
        {
            Run(database._server, script);
        }
        catch
        {
            database.Dispose();
            throw;
        }
        return database;
    }

    /// <summary>The layered warehouse fixture in its DEV or PROD variant.</summary>
    public static LiveDatabase Layers(string variant, string purpose) =>
        FromFixture("layers.sql", "$(DbName)", purpose, new Dictionary<string, string> { ["Variant"] = variant });

    public void Execute(string script) => Run(ConnectionString, script);

    public void Dispose()
    {
        SqlConnection.ClearAllPools();
        Run(_server, $"""
            IF DB_ID(N'{Name.Replace("'", "''")}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{Name}];
            END
            """);
    }

    private static void Run(string connectionString, string script)
    {
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        foreach (var batch in ScriptBatches.Split(script))
        {
            using var command = new SqlCommand(batch, connection) { CommandTimeout = 120 };
            command.ExecuteNonQuery();
        }
    }

    private static string NewName(string purpose)
    {
        var prefix = Environment.GetEnvironmentVariable(PrefixVariable);
        if (string.IsNullOrWhiteSpace(prefix)) prefix = "SchemaDiffTest_";
        return $"{prefix}{purpose}_{Guid.NewGuid().ToString("N")[..8]}";
    }

    private static string FixtureFolder()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "tests", "fixtures");
            if (File.Exists(Path.Combine(candidate, "dev.sql"))) return candidate;
        }
        throw new DirectoryNotFoundException("tests/fixtures was not found above " + AppContext.BaseDirectory);
    }
}
