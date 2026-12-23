using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace SchemaDiff.Benchmark;

/// <summary>How many objects of each kind the generated database gets.</summary>
internal sealed record GeneratorPlan(
    int Tables, int Views, int Procedures, int ScalarFunctions, int InlineFunctions, int Triggers, int Synonyms, int Sequences)
{
    public int Total => Tables + Views + Procedures + ScalarFunctions + InlineFunctions + Triggers + Synonyms + Sequences;

    /// <summary>
    /// A mix close to a line of business database: a quarter tables, many procedures and views, some
    /// functions and triggers. Every table also gets a primary key, defaults, a check constraint,
    /// one or two indexes and often a foreign key, which are not counted as objects here.
    /// </summary>
    public static GeneratorPlan ForObjects(int objects)
    {
        int Share(double part) => Math.Max(1, (int)Math.Round(objects * part));
        var tables = Share(0.25);
        return new GeneratorPlan(
            Tables: tables,
            Views: Share(0.18),
            Procedures: Share(0.30),
            ScalarFunctions: Share(0.08),
            InlineFunctions: Share(0.06),
            Triggers: Math.Min(tables, Share(0.07)),
            Synonyms: Share(0.03),
            Sequences: Share(0.03));
    }
}

/// <summary>
/// Creates a synthetic database for the benchmark. The DDL is sent as dynamic SQL in batches of
/// many statements over several connections at once, phase by phase in dependency order, so ten
/// thousand objects take seconds to a few minutes instead of an hour of single round trips.
///
/// The drift variant is the same database with a controlled set of differences of every kind:
/// added, removed and changed tables, columns, indexes, views, procedures, functions and trigger
/// states. Compared with the base variant it gives a realistic, small difference list.
/// </summary>
internal sealed class DatabaseGenerator(string serverConnectionString, int parallel, TextWriter log)
{
    private static readonly string[] Schemas = ["dbo", "sales", "hr", "ops", "stage"];

    private const int StatementsPerBatch = 50;

    public async Task CreateAsync(string database, GeneratorPlan plan, bool drift, CancellationToken ct)
    {
        var total = Stopwatch.StartNew();
        await ExecuteOnMasterAsync($"""
            IF DB_ID(N'{database}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{database}];
            END
            CREATE DATABASE [{database}];
            ALTER DATABASE [{database}] SET RECOVERY SIMPLE;
            """, ct);

        var connectionString = new SqlConnectionStringBuilder(serverConnectionString) { InitialCatalog = database }.ConnectionString;

        foreach (var (phase, statements) in Phases(plan, drift))
        {
            var watch = Stopwatch.StartNew();
            await RunParallelAsync(connectionString, statements, ct);
            log.WriteLine($"  {database}: {phase,-18} {statements.Count,6} statements  {watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture),6} s");
        }

        log.WriteLine($"  {database}: created in {total.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s");
    }

    public Task DropAsync(string database, CancellationToken ct)
    {
        SqlConnection.ClearAllPools();
        return ExecuteOnMasterAsync($"""
            IF DB_ID(N'{database}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{database}];
            END
            """, ct);
    }

    // The DDL, phase by phase. Within a phase nothing depends on anything else of the same phase.

    internal static IEnumerable<(string Phase, List<string> Statements)> Phases(GeneratorPlan plan, bool drift)
    {
        yield return ("schemas", [.. Schemas.Where(s => s != "dbo").Select(s => $"CREATE SCHEMA [{s}];")]);

        var tables = Enumerable.Range(1, plan.Tables).Where(i => TableExists(i, plan, drift)).ToList();
        var extraTables = drift ? Enumerable.Range(1, 5).Select(k => OldTable(k)).ToList() : [];
        yield return ("tables", [.. tables.Select(i => Table(i, drift)), .. extraTables]);
        yield return ("indexes", [.. tables.SelectMany(i => Indexes(i, drift))]);
        yield return ("foreign keys", [.. tables.Where(i => i % 3 == 1 && i > 1 && TableExists(i - 1, plan, drift)).Select(ForeignKey)]);
        yield return ("sequences", [.. Enumerable.Range(1, plan.Sequences).Select(Sequence)]);
        yield return ("synonyms", [.. Enumerable.Range(1, plan.Synonyms).Select(i => Synonym(i, plan))]);
        yield return ("scalar functions", [.. Enumerable.Range(1, plan.ScalarFunctions).Select(i => ScalarFunction(i, drift))]);
        yield return ("inline functions", [.. Enumerable.Range(1, plan.InlineFunctions).Select(i => InlineFunction(i, plan, drift))]);
        yield return ("views", [.. Enumerable.Range(1, plan.Views).Where(i => !(drift && i % 71 == 0)).Select(i => View(i, plan))]);
        yield return ("procedures", [.. Enumerable.Range(1, plan.Procedures).Select(i => Procedure(i, plan, drift))]);
        yield return ("triggers", [.. Enumerable.Range(1, plan.Triggers).Where(i => TableExists(i, plan, drift)).SelectMany(i => Trigger(i, drift))]);
    }

    private static string Schema(int i) => Schemas[i % Schemas.Length];

    private static string TableName(int i) => $"[{Schema(i)}].[T{i:00000}]";

    /// <summary>In the drift variant the last ten tables are missing, so they show up as added.</summary>
    private static bool TableExists(int i, GeneratorPlan plan, bool drift) => !(drift && i > plan.Tables - 10);

    private static string Table(int i, bool drift)
    {
        var n = i.ToString("00000", CultureInfo.InvariantCulture);
        var columns = new List<string>
        {
            "[Id] int IDENTITY(1,1) NOT NULL",
            "[Code] varchar(32) NOT NULL",
            // Drift: narrower column in every 89th table.
            $"[Name] nvarchar({(drift && i % 89 == 0 ? 100 : 200)}) NULL",
            $"[Amount] decimal(18,4) NOT NULL CONSTRAINT [DF_T{n}_Amount] DEFAULT (0)",
            $"[CreatedAt] datetime2(3) NOT NULL CONSTRAINT [DF_T{n}_CreatedAt] DEFAULT (SYSUTCDATETIME())",
            $"[Status] tinyint NOT NULL CONSTRAINT [DF_T{n}_Status] DEFAULT (0)",
            "[ParentId] int NULL",
        };
        if (i % 3 == 0) columns.Add("[Notes] nvarchar(max) NULL");
        if (i % 4 == 0) columns.Add("[RowVer] rowversion NOT NULL");
        if (i % 7 == 0) columns.Add("[Total] AS ([Amount] * 2)");
        // Drift: an extra column in every 97th table, which shows up as a column to drop.
        if (drift && i % 97 == 0) columns.Add("[Legacy] nvarchar(50) NULL");
        columns.Add($"CONSTRAINT [PK_T{n}] PRIMARY KEY CLUSTERED ([Id])");
        columns.Add($"CONSTRAINT [CK_T{n}_Status] CHECK ([Status] BETWEEN 0 AND 9)");

        return $"CREATE TABLE {TableName(i)} (\n    {string.Join(",\n    ", columns)}\n);";
    }

    private static string OldTable(int k) =>
        $"CREATE TABLE [stage].[Old{k}] ([Id] int NOT NULL CONSTRAINT [PK_Old{k}] PRIMARY KEY, [Payload] nvarchar(400) NULL);";

    private static IEnumerable<string> Indexes(int i, bool drift)
    {
        var n = i.ToString("00000", CultureInfo.InvariantCulture);
        // Drift: every 113th table lacks its code index.
        if (!(drift && i % 113 == 0))
            yield return $"CREATE {(i % 5 == 0 ? "UNIQUE " : string.Empty)}INDEX [IX_T{n}_Code] ON {TableName(i)} ([Code]) INCLUDE ([Name]);";
        if (i % 2 == 0)
            yield return $"CREATE INDEX [IX_T{n}_Parent] ON {TableName(i)} ([ParentId]) WHERE [ParentId] IS NOT NULL;";
    }

    private static string ForeignKey(int i) =>
        $"ALTER TABLE {TableName(i)} ADD CONSTRAINT [FK_T{i:00000}_Parent] FOREIGN KEY ([ParentId]) REFERENCES {TableName(i - 1)} ([Id]);";

    private static string Sequence(int i) =>
        $"CREATE SEQUENCE [{Schema(i)}].[SEQ{i:0000}] AS bigint START WITH {i} INCREMENT BY 1;";

    private static string Synonym(int i, GeneratorPlan plan) =>
        $"CREATE SYNONYM [{Schema(i)}].[SYN{i:0000}] FOR {TableName((i % plan.Tables) + 1)};";

    private static string ScalarFunction(int i, bool drift) => $"""
        CREATE FUNCTION [{Schema(i)}].[F{i:0000}] (@value int)
        RETURNS int
        AS
        BEGIN
            -- Scales a value. Drift changes the factor of every 37th function.
            RETURN @value * {(drift && i % 37 == 0 ? 100 : i % 17 + 1)};
        END
        """;

    private static string InlineFunction(int i, GeneratorPlan plan, bool drift)
    {
        var table = (i % (plan.Tables - 10)) + 1;
        return $"""
            CREATE FUNCTION [{Schema(i)}].[IF{i:0000}] (@status tinyint)
            RETURNS TABLE
            AS
            RETURN
                SELECT t.[Id], t.[Code], t.[Amount]
                FROM {TableName(table)} AS t
                WHERE t.[Status] = @status{(drift && i % 43 == 0 ? " AND t.[Amount] > 0" : string.Empty)};
            """;
    }

    private static string View(int i, GeneratorPlan plan)
    {
        // Views only use tables that exist in both variants.
        var table = (i % (plan.Tables - 10)) + 1;
        var other = ((i * 7) % (plan.Tables - 10)) + 1;
        return $"""
            CREATE VIEW [{Schema(i)}].[V{i:0000}]
            AS
            SELECT a.[Id], a.[Code], a.[Name], a.[Amount], b.[Code] AS [OtherCode]
            FROM {TableName(table)} AS a
            LEFT JOIN {TableName(other)} AS b ON b.[Id] = a.[ParentId]
            WHERE a.[Status] < {i % 10};
            """;
    }

    private static string Procedure(int i, GeneratorPlan plan, bool drift)
    {
        var table = (i % (plan.Tables - 10)) + 1;
        var view = (i % plan.Views) + 1;
        return $"""
            CREATE PROCEDURE [{Schema(i)}].[P{i:00000}]
                @Id int,
                @Status tinyint = NULL,
                @Amount decimal(18,4) = NULL
            AS
            BEGIN
                SET NOCOUNT ON;

                IF @Status IS NOT NULL AND @Status NOT BETWEEN 0 AND 9
                BEGIN
                    RAISERROR(N'Status must be between 0 and 9.', 16, 1);
                    RETURN;
                END

                UPDATE {TableName(table)}
                SET [Status] = COALESCE(@Status, [Status]),
                    [Amount] = COALESCE(@Amount, [Amount]){(drift && i % 50 == 0 ? ",\n            [Name] = UPPER([Name])" : string.Empty)}
                WHERE [Id] = @Id;

                SELECT v.[Id], v.[Code], v.[Amount]
                FROM [{Schema(view)}].[V{view:0000}] AS v
                WHERE v.[Id] = @Id;
            END
            """;
    }

    private static IEnumerable<string> Trigger(int i, bool drift)
    {
        var n = i.ToString("00000", CultureInfo.InvariantCulture);
        yield return $"""
            CREATE TRIGGER [{Schema(i)}].[TR_T{n}_Status] ON {TableName(i)}
            AFTER INSERT, UPDATE
            AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE [Status] > 8)
                    UPDATE t SET [Status] = 8
                    FROM {TableName(i)} AS t
                    INNER JOIN inserted AS i ON i.[Id] = t.[Id]
                    WHERE i.[Status] > 8;
            END
            """;
        // Drift: every 41st trigger is disabled on the second database.
        if (drift && i % 41 == 0)
            yield return $"DISABLE TRIGGER [{Schema(i)}].[TR_T{n}_Status] ON {TableName(i)};";
    }

    // Execution

    /// <summary>
    /// Sends the statements as dynamic SQL, many per round trip. Each one runs in its own EXEC, so
    /// CREATE VIEW and CREATE PROCEDURE, which must start a batch, can share a command.
    /// </summary>
    private async Task RunParallelAsync(string connectionString, List<string> statements, CancellationToken ct)
    {
        var batches = statements
            .Chunk(StatementsPerBatch)
            .Select(chunk => string.Join("\n", chunk.Select(s => $"EXEC(N'{s.Replace("'", "''")}');")))
            .ToList();

        await Parallel.ForEachAsync(batches, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct },
            async (batch, token) =>
            {
                await using var connection = new SqlConnection(connectionString);
                await connection.OpenAsync(token);
                await using var command = new SqlCommand(batch, connection) { CommandTimeout = 600 };
                await command.ExecuteNonQueryAsync(token);
            });
    }

    private async Task ExecuteOnMasterAsync(string sql, CancellationToken ct)
    {
        var master = new SqlConnectionStringBuilder(serverConnectionString) { InitialCatalog = "master" }.ConnectionString;
        await using var connection = new SqlConnection(master);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 600 };
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Checks a database name before it goes into DDL.</summary>
    public static string CheckName(string name)
    {
        if (name.Length is 0 or > 100 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw new ArgumentException($"'{name}' is not a usable database name. Use letters, digits, '_' and '-'.");
        return name;
    }

    internal static string Describe(GeneratorPlan plan) => new StringBuilder()
        .Append(CultureInfo.InvariantCulture, $"{plan.Tables} tables, {plan.Views} views, {plan.Procedures} procedures, ")
        .Append(CultureInfo.InvariantCulture, $"{plan.ScalarFunctions} scalar and {plan.InlineFunctions} inline functions, ")
        .Append(CultureInfo.InvariantCulture, $"{plan.Triggers} triggers, {plan.Synonyms} synonyms, {plan.Sequences} sequences")
        .ToString();
}
