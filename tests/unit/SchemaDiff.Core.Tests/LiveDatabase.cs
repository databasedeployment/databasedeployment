using Microsoft.Data.SqlClient;
using SchemaDiff.Core.Execution;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// A throwaway database on a real SQL Server for integration tests. The server comes from the
/// SCHEMADIFF_TEST_SQL connection string. Without it every test that asks for a database is
/// skipped, so the unit run stays fast and CI decides where the server tests run.
///
/// Every database gets a random suffix so parallel runs do not collide, and it is dropped on
/// dispose. SCHEMADIFF_TEST_DB_PREFIX changes the name prefix.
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

    /// <summary>Connection string of the test server, or a skip when none is configured.</summary>
    public static string Server()
    {
        var server = Environment.GetEnvironmentVariable(ServerVariable);
        Skip.If(string.IsNullOrWhiteSpace(server), $"{ServerVariable} is not set, the integration test is skipped.");
        return server!;
    }

    /// <summary>Creates an empty database.</summary>
    public static LiveDatabase Create(string purpose)
    {
        var database = new LiveDatabase(Server(), NewName(purpose));
        database.RunOnServer($"CREATE DATABASE {Bracket(database.Name)};");
        return database;
    }

    /// <summary>
    /// Creates a database from a script in tests/fixtures. The database name in the script
    /// (<paramref name="scriptDatabase"/>) and sqlcmd variables are replaced, so the fixture runs
    /// under a private name.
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
            database.RunOnServer(script);
        }
        catch
        {
            database.Dispose();
            throw;
        }
        return database;
    }

    /// <summary>Runs a script with GO separators in this database.</summary>
    public void Execute(string script) => Run(ConnectionString, script);

    public T Scalar<T>(string sql)
    {
        using var connection = new SqlConnection(ConnectionString);
        connection.Open();
        using var command = new SqlCommand(sql, connection);
        return (T)command.ExecuteScalar()!;
    }

    public void Dispose()
    {
        SqlConnection.ClearAllPools();
        RunOnServer($"""
            IF DB_ID(N'{Name.Replace("'", "''")}') IS NOT NULL
            BEGIN
                ALTER DATABASE {Bracket(Name)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE {Bracket(Name)};
            END
            """);
    }

    private void RunOnServer(string script) => Run(_server, script);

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

    private static string Bracket(string name) => "[" + name.Replace("]", "]]") + "]";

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
