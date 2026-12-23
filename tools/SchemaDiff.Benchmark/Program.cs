using System.Globalization;
using Microsoft.Data.SqlClient;
using SchemaDiff.Benchmark;

// Benchmark for SchemaDiff on large databases. See Usage below or run without arguments.

const string Usage = """
    usage:
      schemadiff-benchmark all      --server <conn> [--objects 10000] [--prefix SchemaDiffBench_] [--runs 5]
                                    [--parallel 8] [--dacfx] [--keep] [--json <file>] [--markdown <file>]
      schemadiff-benchmark generate --server <conn> --database <name> [--objects 10000] [--drift] [--parallel 8]
      schemadiff-benchmark run      --source <conn> --target <conn> [--runs 5] [--dacfx] [--json <file>] [--markdown <file>]

    all       creates <prefix>Source and <prefix>Target (the target with a small, controlled set
              of differences), times them and drops both again unless --keep is given.
    generate  creates one database. --drift creates the variant with differences.
    run       times existing databases.

      --server <conn>     connection string of the server, the database part is ignored
      --objects <n>       objects per database (tables, views, procedures, functions, triggers,
                          synonyms, sequences). Indexes, keys and constraints come on top.
      --runs <n>          measured runs after one warm-up run (default 5)
      --parallel <n>      connections used to create the objects (default 8)
      --dacfx             also time DacFx SchemaComparison, the engine of SSDT Schema Compare
      --json <file>       write the measurements as JSON
      --markdown <file>   write the measurements as a Markdown table

    The login needs CREATE DATABASE for 'all' and 'generate'. Never point it at a production server.
    """;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(Usage);
    return 0;
}

var options = new Dictionary<string, string?>(StringComparer.Ordinal);
for (var i = 1; i < args.Length; i++)
{
    var name = args[i];
    if (!name.StartsWith("--", StringComparison.Ordinal))
        return Fail($"Unexpected argument '{name}'.");
    var flag = name is "--dacfx" or "--keep" or "--drift";
    options[name] = flag ? null : i + 1 < args.Length ? args[++i] : null;
    if (!flag && options[name] is null) return Fail($"{name} needs a value.");
}

string? Text(string name) => options.GetValueOrDefault(name);
bool Flag(string name) => options.ContainsKey(name);
int Number(string name, int fallback) =>
    Text(name) is { } value ? int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture) : fallback;

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};

try
{
    switch (args[0])
    {
        case "generate":
        {
            var server = Text("--server") ?? throw new ArgumentException("generate needs --server.");
            var database = DatabaseGenerator.CheckName(Text("--database") ?? throw new ArgumentException("generate needs --database."));
            var plan = GeneratorPlan.ForObjects(Number("--objects", 10_000));
            Console.WriteLine($"Creating {database}: {DatabaseGenerator.Describe(plan)}");
            await new DatabaseGenerator(server, Number("--parallel", 8), Console.Out).CreateAsync(database, plan, Flag("--drift"), cancel.Token);
            return 0;
        }

        case "run":
        {
            var source = Text("--source") ?? throw new ArgumentException("run needs --source.");
            var target = Text("--target") ?? throw new ArgumentException("run needs --target.");
            return await MeasureAsync(source, target);
        }

        case "all":
        {
            var server = Text("--server") ?? throw new ArgumentException("all needs --server.");
            var prefix = Text("--prefix") ?? "SchemaDiffBench_";
            var sourceName = DatabaseGenerator.CheckName(prefix + "Source");
            var targetName = DatabaseGenerator.CheckName(prefix + "Target");
            var plan = GeneratorPlan.ForObjects(Number("--objects", 10_000));
            var generator = new DatabaseGenerator(server, Number("--parallel", 8), Console.Out);

            Console.WriteLine($"Each database: {DatabaseGenerator.Describe(plan)} ({plan.Total} objects)");
            try
            {
                await generator.CreateAsync(sourceName, plan, drift: false, cancel.Token);
                await generator.CreateAsync(targetName, plan, drift: true, cancel.Token);
                return await MeasureAsync(
                    new SqlConnectionStringBuilder(server) { InitialCatalog = sourceName }.ConnectionString,
                    new SqlConnectionStringBuilder(server) { InitialCatalog = targetName }.ConnectionString);
            }
            finally
            {
                if (!Flag("--keep"))
                {
                    await generator.DropAsync(sourceName, CancellationToken.None);
                    await generator.DropAsync(targetName, CancellationToken.None);
                    Console.WriteLine($"Dropped {sourceName} and {targetName}.");
                }
            }
        }

        default:
            return Fail($"Unknown command '{args[0]}'.");
    }
}
catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or SqlException
                               or InvalidOperationException or IOException or OperationCanceledException)
{
    Console.Error.WriteLine($"Error: {ex.Message.Split('\n')[0].Trim()}");
    return 2;
}

async Task<int> MeasureAsync(string source, string target)
{
    var runs = Number("--runs", 5);
    if (runs < 1) throw new ArgumentException("--runs needs at least 1.");

    Console.WriteLine($"Timing {runs} runs after one warm-up run{(Flag("--dacfx") ? ", with DacFx" : string.Empty)}:");
    var report = await new BenchmarkRunner(Console.Out).RunAsync(source, target, runs, Flag("--dacfx"), cancel.Token);
    Console.WriteLine(BenchmarkRunner.Table(report));

    if (Text("--json") is { } json) await File.WriteAllTextAsync(json, BenchmarkRunner.Json(report));
    if (Text("--markdown") is { } markdown) await File.WriteAllTextAsync(markdown, BenchmarkRunner.Markdown(report));
    return 0;
}

static int Fail(string message)
{
    Console.Error.WriteLine($"Error: {message}");
    Console.Error.WriteLine("Run 'schemadiff-benchmark --help' for the usage.");
    return 2;
}
