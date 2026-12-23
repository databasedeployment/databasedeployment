using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Dac.Compare;
using SchemaDiff.Core;

namespace SchemaDiff.Benchmark;

/// <summary>Timings of one measurement, in milliseconds, warm-up excluded.</summary>
internal sealed record Measurement(string Name, IReadOnlyList<double> Samples)
{
    public double Min => Samples.Min();
    public double Max => Samples.Max();

    public double Median
    {
        get
        {
            var sorted = Samples.Order().ToList();
            var middle = sorted.Count / 2;
            return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
        }
    }
}

/// <summary>What a database contains, counted on the server with sys.objects, sys.indexes and sys.columns.</summary>
internal sealed record Census(string Database, IReadOnlyDictionary<string, int> ObjectsByType, int Objects, int Indexes, int Columns);

internal sealed record MachineInfo(
    string Os, string Architecture, int LogicalCores, string Runtime, string SqlServer, int? ServerCpus, long? ServerMemoryMb);

internal sealed record BenchmarkReport(
    DateTimeOffset MeasuredAt,
    MachineInfo Machine,
    Census Source,
    Census Target,
    int SourceSnapshotObjects,
    int TargetSnapshotObjects,
    int Differences,
    int? DacFxDifferences,
    int Runs,
    IReadOnlyList<Measurement> Measurements);

/// <summary>
/// Times SchemaDiff on two databases: extraction of one side, and the whole comparison (both sides
/// extracted in parallel, snapshots built, compared). The first run warms up connection pools and
/// the server caches and is not counted. DacFx, the engine behind SSDT Schema Compare, can be
/// timed on the same pair for reference.
/// </summary>
internal sealed class BenchmarkRunner(TextWriter log)
{
    public async Task<BenchmarkReport> RunAsync(string source, string target, int runs, bool dacFx, CancellationToken ct)
    {
        var machine = await MachineAsync(source, ct);
        var sourceCensus = await CensusAsync(source, ct);
        var targetCensus = await CensusAsync(target, ct);

        var extract = new List<double>();
        var compare = new List<double>();
        var dac = new List<double>();
        int sourceObjects = 0, targetObjects = 0, differences = 0;
        int? dacDifferences = null;

        for (var run = 0; run <= runs; run++)
        {
            var label = run == 0 ? "warm-up" : $"run {run}";

            var watch = Stopwatch.StartNew();
            var snapshot = await SchemaDiffService.CaptureAsync(source, ct: ct);
            var extractMs = watch.Elapsed.TotalMilliseconds;

            watch.Restart();
            var result = await SchemaDiffService.CompareAsync(source, target, ct: ct);
            var compareMs = watch.Elapsed.TotalMilliseconds;

            sourceObjects = snapshot.Count;
            targetObjects = result.Target.Count;
            differences = result.Differences.Count;

            var line = $"  {label,-8} extract {Ms(extractMs)}   compare {Ms(compareMs)}   {differences} differences";
            if (run > 0)
            {
                extract.Add(extractMs);
                compare.Add(compareMs);
            }

            if (dacFx)
            {
                watch.Restart();
                var comparison = new SchemaComparison(new SchemaCompareDatabaseEndpoint(source), new SchemaCompareDatabaseEndpoint(target));
                var dacResult = comparison.Compare(ct);
                var dacMs = watch.Elapsed.TotalMilliseconds;
                dacDifferences = dacResult.Differences.Count();
                if (run > 0) dac.Add(dacMs);
                line += $"   DacFx {Ms(dacMs)}   {dacDifferences} differences";
            }

            log.WriteLine(line);
        }

        var measurements = new List<Measurement>
        {
            new("SchemaDiff extraction, one database", extract),
            new("SchemaDiff comparison, both databases", compare),
        };
        if (dacFx) measurements.Add(new Measurement("DacFx SchemaComparison", dac));

        return new BenchmarkReport(DateTimeOffset.Now, machine, sourceCensus, targetCensus, sourceObjects, targetObjects,
            differences, dacDifferences, runs, measurements);
    }

    private static async Task<MachineInfo> MachineAsync(string connectionString, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            SELECT @@VERSION, cpu_count, physical_memory_kb / 1024 FROM sys.dm_os_sys_info;
            """, connection);
        string version = "?";
        int? cpus = null;
        long? memory = null;
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                version = reader.GetString(0).Split('\n')[0].Trim();
                cpus = reader.GetInt32(1);
                memory = reader.GetInt64(2);
            }
        }
        catch (SqlException)
        {
            // sys.dm_os_sys_info needs VIEW SERVER STATE. The version alone is enough then.
            await using var fallback = new SqlCommand("SELECT @@VERSION;", connection);
            version = ((string)(await fallback.ExecuteScalarAsync(ct))!).Split('\n')[0].Trim();
        }

        return new MachineInfo(RuntimeInformation.OSDescription, RuntimeInformation.OSArchitecture.ToString(),
            Environment.ProcessorCount, RuntimeInformation.FrameworkDescription, version, cpus, memory);
    }

    internal static async Task<Census> CensusAsync(string connectionString, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);

        var byType = new SortedDictionary<string, int>(StringComparer.Ordinal);
        await using (var command = new SqlCommand("""
            SELECT o.type_desc, COUNT(*) FROM sys.objects AS o WHERE o.is_ms_shipped = 0 GROUP BY o.type_desc;
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct)) byType[reader.GetString(0)] = reader.GetInt32(1);
        }

        await using var counts = new SqlCommand("""
            SELECT
                (SELECT COUNT(*) FROM sys.indexes AS i INNER JOIN sys.objects AS o ON o.object_id = i.object_id
                 WHERE o.is_ms_shipped = 0 AND i.index_id > 0),
                (SELECT COUNT(*) FROM sys.columns AS c INNER JOIN sys.objects AS o ON o.object_id = c.object_id
                 WHERE o.is_ms_shipped = 0 AND o.type = 'U');
            """, connection);
        await using var row = await counts.ExecuteReaderAsync(ct);
        await row.ReadAsync(ct);

        return new Census(connection.Database, byType, byType.Values.Sum(), row.GetInt32(0), row.GetInt32(1));
    }

    // Output

    public static string Table(BenchmarkReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"  {"Measurement",-40} {"Runs",4}  {"Min",10}  {"Median",10}  {"Max",10}"));
        foreach (var m in report.Measurements)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"  {m.Name,-40} {m.Samples.Count,4}  {Ms(m.Min)}  {Ms(m.Median)}  {Ms(m.Max)}"));
        sb.AppendLine();
        sb.AppendLine($"  Source {report.Source.Database}: {Counts(report.Source)}");
        sb.AppendLine($"  Target {report.Target.Database}: {Counts(report.Target)}");
        sb.AppendLine($"  Snapshot objects: source {report.SourceSnapshotObjects}, target {report.TargetSnapshotObjects}. Differences found: {report.Differences}" +
                      (report.DacFxDifferences is int d ? $" (DacFx: {d})" : string.Empty));
        sb.AppendLine($"  Client: {report.Machine.Os}, {report.Machine.Architecture}, {report.Machine.LogicalCores} logical cores, {report.Machine.Runtime}");
        sb.AppendLine($"  Server: {report.Machine.SqlServer}" +
                      (report.Machine.ServerCpus is int cpus ? $", {cpus} CPUs, {report.Machine.ServerMemoryMb} MB" : string.Empty));
        return sb.ToString();
    }

    public static string Markdown(BenchmarkReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Measured {report.MeasuredAt:yyyy-MM-dd HH:mm}, {report.Runs} runs after one warm-up run.");
        sb.AppendLine();
        sb.AppendLine("| Measurement | Runs | Min | Median | Max |");
        sb.AppendLine("|---|---:|---:|---:|---:|");
        foreach (var m in report.Measurements)
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {m.Name} | {m.Samples.Count} | {Ms(m.Min).Trim()} | {Ms(m.Median).Trim()} | {Ms(m.Max).Trim()} |");
        sb.AppendLine();
        sb.AppendLine("| Database | Objects | Tables | Views | Procedures | Functions | Triggers | Indexes | Columns |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var census in new[] { report.Source, report.Target })
        {
            int Count(params string[] types) => types.Sum(t => census.ObjectsByType.GetValueOrDefault(t));
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"| {census.Database} | {census.Objects} | {Count("USER_TABLE")} | {Count("VIEW")} | {Count("SQL_STORED_PROCEDURE")} | " +
                $"{Count("SQL_SCALAR_FUNCTION", "SQL_INLINE_TABLE_VALUED_FUNCTION", "SQL_TABLE_VALUED_FUNCTION")} | {Count("SQL_TRIGGER")} | " +
                $"{census.Indexes} | {census.Columns} |");
        }
        sb.AppendLine();
        var dacFx = report.DacFxDifferences is int d ? $" (DacFx: {d})" : string.Empty;
        sb.AppendLine(CultureInfo.InvariantCulture, $"Differences found: {report.Differences}{dacFx}.");
        sb.AppendLine();
        sb.AppendLine($"Client: {report.Machine.Os}, {report.Machine.Architecture}, {report.Machine.LogicalCores} logical cores, {report.Machine.Runtime}.");
        sb.AppendLine($"Server: {report.Machine.SqlServer}" +
                      (report.Machine.ServerCpus is int cpus ? $", {cpus} CPUs, {report.Machine.ServerMemoryMb} MB." : "."));
        return sb.ToString();
    }

    public static string Json(BenchmarkReport report) => JsonSerializer.Serialize(report, new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    });

    private static string Counts(Census census) =>
        $"{census.Objects} objects ({string.Join(", ", census.ObjectsByType.Select(kv => $"{kv.Value} {kv.Key.ToLowerInvariant()}"))}), " +
        $"{census.Indexes} indexes, {census.Columns} table columns";

    private static string Ms(double value) => (value.ToString("N0", CultureInfo.InvariantCulture) + " ms").PadLeft(10);
}
