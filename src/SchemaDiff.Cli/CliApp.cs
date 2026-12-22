using System.Text;
using SchemaDiff.Core;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Jobs;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Cli;

/// <summary>
/// Compares one job. The real one connects to SQL Server, tests pass a fake. Every job of a run
/// gets the same gate, so all of them together stay within --max-queries.
/// </summary>
internal delegate Task<CompareResult> CompareJob(
    ComparisonJob job, SnapshotOptions options, ExtractionGate gate, CancellationToken ct);

/// <summary>Runs one command of the command line tool.</summary>
internal sealed class CliApp(CliConsole console, CompareJob? compare = null)
{
    /// <summary>The command completed. For compare and script: no job found a difference.</summary>
    public const int Completed = 0;

    /// <summary>Every job ran and at least one found a difference.</summary>
    public const int DifferencesFound = 1;

    /// <summary>Invalid arguments, or at least one job failed. This wins over differences.</summary>
    public const int Failed = 2;

    private readonly CompareJob _compare = compare ?? CompareWithServerAsync;

    public async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        var (arguments, error) = CliArguments.Parse(args);
        if (arguments is null)
        {
            console.Error.WriteLine($"Error: {error}");
            console.Error.WriteLine("Run 'schemadiff help' to see the commands and their options.");
            return Failed;
        }

        try
        {
            return arguments.Command switch
            {
                CliCommand.Init => await InitAsync(arguments.OutputPath!, ct),
                CliCommand.List => await ListAsync(arguments, ct),
                CliCommand.Compare or CliCommand.Script => await RunJobsAsync(arguments, ct),
                _ => Help(arguments.HelpTopic),
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                                       or ArgumentException or System.Text.Json.JsonException)
        {
            console.Error.WriteLine($"Error: {ex.Message}");
            if (arguments.Verbose) console.Error.WriteLine(ex);
            return Failed;
        }
    }

    private int Help(CliCommand? topic)
    {
        console.Out.WriteLine(HelpText.For(topic));
        return Completed;
    }

    private async Task<int> InitAsync(string path, CancellationToken ct)
    {
        await JobConfiguration.WriteTemplateAsync(path, ct);
        console.Out.WriteLine($"Starter configuration written: {path}");
        console.Out.WriteLine("Edit the connection strings, then use it with --config.");
        return Completed;
    }

    private async Task<int> ListAsync(CliArguments arguments, CancellationToken ct)
    {
        var jobs = await JobSource.LoadAsync(arguments, ct);
        console.Out.WriteLine($"{jobs.Count} defined jobs:");
        console.Out.WriteLine();
        ConsoleReport.JobList(console.Out, jobs);
        return Completed;
    }

    private async Task<int> RunJobsAsync(CliArguments arguments, CancellationToken ct)
    {
        var jobs = await JobSource.LoadAsync(arguments, ct);
        var selected = JobSource.Select(jobs, arguments, console);
        if (selected is null) return Failed;
        if (selected.Count == 0)
        {
            console.Out.WriteLine("Nothing selected, nothing to do.");
            return Completed;
        }

        var options = arguments.ToSnapshotOptions();
        var parallel = Math.Min(arguments.Parallel, selected.Count);
        using var gate = new ExtractionGate(arguments.MaxQueries);

        if (selected.Count > 1)
            console.Out.WriteLine(
                $"Comparing {selected.Count} jobs, {parallel} at a time. Each result is printed as soon as its job finishes.");

        var results = new List<JobResult>(selected.Count);
        var scriptsFailed = false;

        await foreach (var result in ComparisonRunner.RunAsync(
                           selected, (job, token) => _compare(job, options, gate, token), parallel, ct))
        {
            results.Add(result);
            ConsoleReport.Header(console.Out, $"{result.Name}   {result.Job.SourceLabel} -> {result.Job.TargetLabel}");

            if (!result.Succeeded)
            {
                console.Error.WriteLine($"Error in job {result.Name}: {result.Error}");
                if (arguments.Verbose && result.Exception is not null) console.Error.WriteLine(result.Exception);
                continue;
            }

            ConsoleReport.Summary(console.Out, result.Comparison!);

            if (arguments.Command == CliCommand.Script)
                scriptsFailed |= !await TryWriteScriptAsync(result, ScriptPath(arguments.OutputPath!, result.Job, selected.Count), ct);
            else
                ConsoleReport.Differences(console.Out, result.Comparison!, arguments.Details);
        }

        if (selected.Count > 1) ConsoleReport.JobSummary(console.Out, ComparisonRunner.Order(selected, results));

        return scriptsFailed ? Failed : ExitCode(results);
    }

    /// <summary>Any failed job gives 2. Otherwise any job with a difference gives 1, and 0 means every job is equal.</summary>
    internal static int ExitCode(IReadOnlyCollection<JobResult> results) =>
        results.Any(r => !r.Succeeded) ? Failed
        : results.Any(r => r.HasDifferences) ? DifferencesFound
        : Completed;

    /// <summary>A script that cannot be written fails the run but does not stop the jobs still running.</summary>
    private async Task<bool> TryWriteScriptAsync(JobResult result, string path, CancellationToken ct)
    {
        try
        {
            await WriteScriptAsync(result.Comparison!, path, ct);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            console.Error.WriteLine($"Error in job {result.Name}: the script could not be written. {ex.Message}");
            return false;
        }
    }

    private async Task WriteScriptAsync(CompareResult result, string path, CancellationToken ct)
    {
        var script = MissingObjectScript.Build(result);
        await File.WriteAllTextAsync(path, script.Sql, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);
        console.Out.WriteLine();
        ConsoleReport.ScriptSummary(console.Out, path, script);
    }

    /// <summary>One job writes to the given path. With several jobs the job name goes before the extension.</summary>
    internal static string ScriptPath(string path, ComparisonJob job, int jobCount)
    {
        if (jobCount == 1) return path;

        var directory = Path.GetDirectoryName(path);
        var file = $"{Path.GetFileNameWithoutExtension(path)}.{SafeFileName(job.Name)}{Path.GetExtension(path)}";
        return string.IsNullOrEmpty(directory) ? file : Path.Combine(directory, file);
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['\\', '/', ':']).ToHashSet();
        return string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c));
    }

    private static Task<CompareResult> CompareWithServerAsync(
        ComparisonJob job, SnapshotOptions options, ExtractionGate gate, CancellationToken ct) =>
        SchemaDiffService.CompareAsync(job.SourceConnectionString, job.TargetConnectionString, options, gate, ct);
}
