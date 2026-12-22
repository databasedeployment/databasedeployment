using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Jobs;
using SchemaDiff.Core.Model;
using static SchemaDiff.Cli.Tests.Fixtures;

namespace SchemaDiff.Cli.Tests;

/// <summary>
/// Several jobs run in parallel against a fake comparison. The job name tells the fake what to do:
/// "Equal..." finds nothing, "Diff..." finds differences, "Broken..." fails.
/// </summary>
public sealed class ParallelRunTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"schemadiff-parallel-{Guid.NewGuid():N}");

    public ParallelRunTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private async Task<string> ConfigAsync(params string[] names)
    {
        var path = Path.Combine(_directory, "jobs.json");
        var jobs = string.Join(", ", names.Select(n => $$"""{ "name": "{{n}}", "database": "{{n}}" }"""));
        await File.WriteAllTextAsync(path, $$"""
            {
              "defaults": { "source": "{{Dev}}", "target": "{{Prod}}" },
              "jobs": [ {{jobs}} ]
            }
            """);
        return path;
    }

    private static async Task<(int Code, string Out, string Error)> RunAsync(CompareJob compare, params string[] args)
    {
        var (console, output, error) = Fixtures.Console();
        var code = await new CliApp(console, compare).RunAsync(args);
        return (code, output.ToString(), error.ToString());
    }

    private static async Task<CompareResult> ByName(ComparisonJob job)
    {
        await Task.Yield();
        if (job.Name.StartsWith("Broken", StringComparison.Ordinal))
            throw new InvalidOperationException($"Cannot open database \"{job.Name}\".");
        return job.Name.StartsWith("Equal", StringComparison.Ordinal) ? EqualComparison() : SalesComparison();
    }

    private static int[] HeaderPositions(string output, params string[] names) =>
        [.. names.Select(n => output.IndexOf($"=== {n} ", StringComparison.Ordinal))];

    [Theory]
    [InlineData(CliApp.Completed, "Equal1")]
    [InlineData(CliApp.Completed, "Equal1", "Equal2")]
    [InlineData(CliApp.DifferencesFound, "Diff1")]
    [InlineData(CliApp.DifferencesFound, "Equal1", "Diff1")]
    [InlineData(CliApp.Failed, "Broken1")]
    [InlineData(CliApp.Failed, "Equal1", "Broken1")]
    [InlineData(CliApp.Failed, "Diff1", "Broken1", "Equal1")]
    public async Task Exit_code_is_2_for_any_error_else_1_for_any_difference(int expected, params string[] jobs)
    {
        var config = await ConfigAsync(jobs);

        var (code, _, _) = await RunAsync((job, _, _, _) => ByName(job), "compare", "-c", config, "--all");

        Assert.Equal(expected, code);
    }

    [Fact]
    public void Indeterminate_objects_count_as_differences()
    {
        var source = Database("Sales", [Obj(Proc("Hidden"), 1, incomparable: true)]);
        var target = Database("Sales", [Obj(Proc("Hidden"), 1)]);
        var result = new JobResult(new ComparisonJob("Sales", Dev, Prod),
            Core.Diff.SchemaComparer.Compare(source, target), null, TimeSpan.Zero);

        Assert.Equal(1, result.Comparison!.IndeterminateCount);
        Assert.Equal(CliApp.DifferencesFound, CliApp.ExitCode([result]));
    }

    [Fact]
    public async Task Script_uses_the_same_exit_codes()
    {
        var config = await ConfigAsync("Equal1", "Diff1");

        var (code, _, _) = await RunAsync((job, _, _, _) => ByName(job),
            "script", "-c", config, "--all", "-o", Path.Combine(_directory, "deploy.sql"));

        Assert.Equal(CliApp.DifferencesFound, code);
        Assert.True(File.Exists(Path.Combine(_directory, "deploy.Equal1.sql")));
        Assert.True(File.Exists(Path.Combine(_directory, "deploy.Diff1.sql")));
    }

    /// <summary>Signals when a line with a given text has been written.</summary>
    private sealed class WatchedWriter : StringWriter
    {
        private readonly Dictionary<string, TaskCompletionSource> _watches = [];

        public Task Printed(string text)
        {
            lock (_watches)
            {
                if (!_watches.TryGetValue(text, out var watch))
                    _watches[text] = watch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return watch.Task;
            }
        }

        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            lock (_watches)
                foreach (var (text, watch) in _watches)
                    if (value?.Contains(text, StringComparison.Ordinal) == true) watch.TrySetResult();
        }
    }

    [Fact]
    public async Task Each_result_is_printed_as_soon_as_its_job_finishes()
    {
        // Middle only finishes once the result of Fast is on the screen, and Slow once Middle is.
        // A run that waited for every job before printing would never finish.
        var output = new WatchedWriter();
        var fastPrinted = output.Printed("=== Fast ");
        var middlePrinted = output.Printed("=== Middle ");
        var limit = TimeSpan.FromSeconds(10);

        async Task<CompareResult> Compare(ComparisonJob job, SnapshotOptions options, ExtractionGate gate, CancellationToken ct)
        {
            if (job.Name == "Slow") await middlePrinted.WaitAsync(limit, ct);
            else if (job.Name == "Middle") await fastPrinted.WaitAsync(limit, ct);
            else await Task.Yield();
            return SalesComparison();
        }

        var config = await ConfigAsync("Slow", "Middle", "Fast");
        var console = new CliConsole(new StringReader(string.Empty), output, new StringWriter(), InputRedirected: true);
        var code = await new CliApp(console, Compare).RunAsync(["compare", "-c", config, "--all", "--parallel", "3"]);

        Assert.Equal(CliApp.DifferencesFound, code);
        var positions = HeaderPositions(output.ToString(), "Fast", "Middle", "Slow");
        Assert.True(positions[0] >= 0 && positions[0] < positions[1] && positions[1] < positions[2], output.ToString());
    }

    [Fact]
    public async Task The_summary_lists_the_jobs_in_selection_order()
    {
        var config = await ConfigAsync("Diff1", "Broken1", "Equal1");

        var (_, output, error) = await RunAsync((job, _, _, _) => ByName(job), "compare", "-c", config, "--all");

        var summary = output[output.IndexOf("=== Summary", StringComparison.Ordinal)..];
        var lines = summary.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        Assert.StartsWith("Diff1", lines[1]);
        Assert.Contains("+2 -1 ~1 ?0", lines[1]);
        Assert.StartsWith("Broken1", lines[2]);
        Assert.Contains("failed: Cannot open database \"Broken1\".", lines[2]);
        Assert.StartsWith("Equal1", lines[3]);
        Assert.Contains("no differences", lines[3]);
        Assert.Equal("3 jobs: 1 without differences, 1 with differences, 1 failed", lines[4]);
        Assert.Contains("Error in job Broken1", error);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public async Task No_more_jobs_run_at_once_than_parallel_allows(int parallel)
    {
        var running = 0;
        var peak = 0;

        async Task<CompareResult> Compare(ComparisonJob job, SnapshotOptions options, ExtractionGate gate, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            await Task.Delay(20, ct);
            Interlocked.Decrement(ref running);
            return SalesComparison();
        }

        var config = await ConfigAsync("A", "B", "C", "D", "E", "F");
        var (code, output, _) = await RunAsync(Compare, "compare", "-c", config, "--all", "--parallel", parallel.ToString());

        Assert.Equal(CliApp.DifferencesFound, code);
        Assert.Equal(Math.Min(parallel, 6), peak);
        Assert.Contains($"Comparing 6 jobs, {Math.Min(parallel, 6)} at a time.", output);
    }

    [Fact]
    public async Task One_at_a_time_keeps_the_selection_order()
    {
        async Task<CompareResult> Compare(ComparisonJob job, SnapshotOptions options, ExtractionGate gate, CancellationToken ct)
        {
            // The first job is the slowest. Run one at a time it still comes first.
            await Task.Delay(job.Name == "A" ? 60 : 5, ct);
            return SalesComparison();
        }

        var config = await ConfigAsync("A", "B", "C");
        var (_, output, _) = await RunAsync(Compare, "compare", "-c", config, "--all", "-p", "1");

        var positions = HeaderPositions(output, "A", "B", "C");
        Assert.True(positions[0] < positions[1] && positions[1] < positions[2], output);
    }

    [Fact]
    public async Task Every_job_of_a_run_shares_one_query_gate()
    {
        var gates = new List<ExtractionGate>();

        Task<CompareResult> Compare(ComparisonJob job, SnapshotOptions options, ExtractionGate gate, CancellationToken ct)
        {
            lock (gates) gates.Add(gate);
            return ByName(job);
        }

        var config = await ConfigAsync("A", "B", "C");
        await RunAsync(Compare, "compare", "-c", config, "--all", "--max-queries", "5");

        Assert.Equal(3, gates.Count);
        Assert.Single(gates.Distinct());
        Assert.Equal(5, gates[0].MaxConcurrent);
    }

    [Fact]
    public async Task A_single_job_prints_no_summary()
    {
        var (code, output, _) = await RunAsync((job, _, _, _) => ByName(job), "compare", "-s", Dev, "-t", Prod);

        Assert.Equal(CliApp.DifferencesFound, code);
        Assert.DoesNotContain("=== Summary", output);
        Assert.DoesNotContain("at a time", output);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)))
            if (Interlocked.CompareExchange(ref target, value, current) == current) return;
    }
}
