using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using SchemaDiff.Core;
using SchemaDiff.Core.Analysis;
using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Jobs;
using SchemaDiff.Core.Migrations;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using SchemaDiff.Core.Snapshots;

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

    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);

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
                CliCommand.Migrate => await MigrateAsync(arguments, ct),
                CliCommand.Snapshot => await ExportSnapshotAsync(arguments, ct),
                CliCommand.Probe => await ProbeAsync(arguments, ct),
                _ => Help(arguments.HelpTopic),
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                                       or ArgumentException or System.Text.Json.JsonException or SqlException
                                       or InvalidOperationException or SnapshotFileException)
        {
            console.Error.WriteLine($"Error: {ex.Message.Split('\n')[0].Trim()}");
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

    // compare and script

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

        CompareJobAsync run = arguments.UsesSnapshot
            ? (_, token) => CompareWithSnapshotFilesAsync(arguments, options, gate, token)
            : (job, token) => _compare(job, options, gate, token);

        if (selected.Count > 1)
            console.Out.WriteLine(
                $"Comparing {selected.Count} jobs, {parallel} at a time. Each result is printed as soon as its job finishes.");

        var results = new List<JobResult>(selected.Count);
        var outputFailed = false;

        await foreach (var result in ComparisonRunner.RunAsync(selected, run, parallel, ct))
        {
            results.Add(result);
            var (sourceLabel, targetLabel) = Labels(arguments, result.Job);
            ConsoleReport.Header(console.Out, $"{result.Name}   {sourceLabel} -> {targetLabel}");

            if (!result.Succeeded)
            {
                console.Error.WriteLine($"Error in job {result.Name}: {result.Error}");
                if (arguments.Verbose && result.Exception is not null) console.Error.WriteLine(result.Exception);
                continue;
            }

            var comparison = result.Comparison!;
            ConsoleReport.Summary(console.Out, comparison);

            try
            {
                if (arguments.Command == CliCommand.Script)
                {
                    await WriteScriptAsync(arguments, result.Job, selected.Count, comparison, ct);
                    continue;
                }

                ConsoleReport.Differences(console.Out, comparison, arguments.Details);
                ConsoleReport.Risks(console.Out, DeploymentRiskAnalyzer.Analyze(comparison), arguments.Details);
                ConsoleReport.Renames(console.Out, RenameDetector.Detect(comparison));
                ConsoleReport.Triggers(console.Out, TriggerStatusReport.Build(comparison), arguments.ShowTriggers);

                if (arguments.Report != ReportFormat.None)
                    await WriteReportAsync(arguments, result.Job, selected.Count, sourceLabel, targetLabel, comparison, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (arguments.Command == CliCommand.Script)
                {
                    // The script is what the command produces, so a script that cannot be written fails the run.
                    // The jobs still running go on.
                    console.Error.WriteLine($"Error in job {result.Name}: the script could not be written. {ex.Message}");
                    outputFailed = true;
                }
                else
                {
                    // The comparison itself worked, a report is an extra, so the exit code stays as it is.
                    console.Error.WriteLine($"Error in job {result.Name}: the report could not be written. {ex.Message}");
                }
            }
        }

        if (selected.Count > 1) ConsoleReport.JobSummary(console.Out, ComparisonRunner.Order(selected, results));

        return outputFailed ? Failed : ExitCode(results);
    }

    /// <summary>Any failed job gives 2. Otherwise any job with a difference gives 1, and 0 means every job is equal.</summary>
    internal static int ExitCode(IReadOnlyCollection<JobResult> results) =>
        results.Any(r => !r.Succeeded) ? Failed
        : results.Any(r => r.HasDifferences) ? DifferencesFound
        : Completed;

    /// <summary>The options the deployment is built with: safe mode unless asked otherwise, and the selection.</summary>
    internal static DeploymentOptions DeploymentOptionsFor(CliArguments arguments, CompareResult result) => new()
    {
        AllowDataLoss = arguments.AllowDataLoss,
        IncludeDrops = !arguments.NoDrops,
        Include = ObjectSelection.Resolve(result, arguments.Include),
        Exclude = ObjectSelection.Resolve(result, arguments.Exclude),
        GeneratedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
    };

    private async Task WriteScriptAsync(
        CliArguments arguments, ComparisonJob job, int jobCount, CompareResult result, CancellationToken ct)
    {
        var options = DeploymentOptionsFor(arguments, result);
        var script = DeploymentScriptBuilder.Build(result, options);
        var path = OutputPath(arguments.OutputPath!, job, jobCount);
        await File.WriteAllTextAsync(path, script.Sql, Utf8WithBom, ct);

        console.Out.WriteLine();
        if (options.Include is { Count: 0 })
            console.Out.WriteLine("  [!] --include matched none of the differences, so nothing is selected.");
        ConsoleReport.ScriptSummary(console.Out, path, script, arguments.AllowDataLoss);

        if (arguments.RollbackPath is null) return;

        var rollback = RollbackScriptBuilder.Build(result, script, options);
        var rollbackPath = OutputPath(arguments.RollbackPath, job, jobCount);
        await File.WriteAllTextAsync(rollbackPath, rollback.Sql, Utf8WithBom, ct);
        console.Out.WriteLine($"  Rollback       : {rollbackPath}  ({rollback.Included.Count} objects restored to the state before the script)");
    }

    private async Task WriteReportAsync(CliArguments arguments, ComparisonJob job, int jobCount,
        string sourceLabel, string targetLabel, CompareResult result, CancellationToken ct)
    {
        var report = ComparisonReport.Build(job.Name, sourceLabel, targetLabel, result, DateTimeOffset.Now);
        var path = OutputPath(arguments.OutputPath!, job, jobCount);
        var content = arguments.Report == ReportFormat.Html ? report.ToHtml() : report.ToJson();
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
        console.Out.WriteLine();
        console.Out.WriteLine($"  Report written : {path}");
    }

    /// <summary>One job writes to the given path. With several jobs the job name goes before the extension.</summary>
    internal static string OutputPath(string path, ComparisonJob job, int jobCount)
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

    /// <summary>A snapshot side is shown by its file name, a live side by server and database.</summary>
    private static (string Source, string Target) Labels(CliArguments arguments, ComparisonJob job) => (
        arguments.SourceSnapshot is { } source ? $"{Path.GetFileName(source)} (snapshot)" : job.SourceLabel,
        arguments.TargetSnapshot is { } target ? $"{Path.GetFileName(target)} (snapshot)" : job.TargetLabel);

    /// <summary>
    /// One side, or both, come from a snapshot file. The live side is built with the options stored
    /// in the file, unless comparison options were given, which then must match the stored ones.
    /// </summary>
    private static async Task<CompareResult> CompareWithSnapshotFilesAsync(
        CliArguments arguments, SnapshotOptions options, ExtractionGate gate, CancellationToken ct)
    {
        var requested = arguments.HasComparisonOptions ? options : null;

        if (arguments.SourceSnapshot is { } sourceFile && arguments.TargetSnapshot is { } targetFile)
        {
            var source = await SnapshotFile.ReadAsync(sourceFile, ct);
            var target = await SnapshotFile.ReadAsync(targetFile, ct);
            var hashOptions = source.Options with { KeepDisplayScripts = false };
            if (hashOptions != target.Options with { KeepDisplayScripts = false }
                || (requested is not null && hashOptions != requested with { KeepDisplayScripts = false }))
            {
                throw new InvalidOperationException(
                    "The snapshots were taken with different comparison options, so their hashes cannot be compared. " +
                    "Export both with the same options and leave the options out here.");
            }
            return SchemaComparer.Compare(source.Snapshot, target.Snapshot);
        }

        return arguments.TargetSnapshot is { } targetSnapshot
            ? await SchemaDiffService.CompareWithSnapshotAsync(arguments.Source!, targetSnapshot, SnapshotSide.Target, requested, gate, ct)
            : await SchemaDiffService.CompareWithSnapshotAsync(arguments.Target!, arguments.SourceSnapshot!, SnapshotSide.Source, requested, gate, ct);
    }

    private static Task<CompareResult> CompareWithServerAsync(
        ComparisonJob job, SnapshotOptions options, ExtractionGate gate, CancellationToken ct) =>
        SchemaDiffService.CompareAsync(job.SourceConnectionString, job.TargetConnectionString, options, gate, ct);

    // migrate

    private Task<int> MigrateAsync(CliArguments arguments, CancellationToken ct) => arguments.Migrate switch
    {
        MigrateAction.New => NewMigrationAsync(arguments, ct),
        MigrateAction.Status => MigrationStatusAsync(arguments, ct),
        MigrateAction.Apply => ApplyMigrationsAsync(arguments, ct),
        _ => DriftAsync(arguments, ct),
    };

    /// <summary>
    /// Compares the desired schema (source) with a database at the current migration level (target)
    /// and saves the deployment and its rollback as the next migration. The scripts carry no USE, so
    /// the migration runs on whichever copy the runner connects to.
    /// </summary>
    private async Task<int> NewMigrationAsync(CliArguments arguments, CancellationToken ct)
    {
        using var gate = new ExtractionGate(arguments.MaxQueries);
        var job = new ComparisonJob("migration", arguments.Source!, arguments.Target!);
        console.Out.WriteLine($"Comparing {job.SourceLabel} -> {job.TargetLabel}");
        var result = await _compare(job, arguments.ToSnapshotOptions(), gate, ct);
        ConsoleReport.Summary(console.Out, result);

        var options = DeploymentOptionsFor(arguments, result) with { UseTargetDatabase = false };
        var deployment = DeploymentScriptBuilder.Build(result, options);
        if (deployment.IsEmpty)
        {
            console.Out.WriteLine();
            console.Out.WriteLine("Nothing to deploy, no migration was written.");
            if (deployment.HeldBack.Count > 0)
                console.Out.WriteLine($"{deployment.HeldBack.Count} steps were held back by safe mode. Use --allow-data-loss to include them.");
            return Completed;
        }

        var rollback = RollbackScriptBuilder.Build(result, deployment, options);
        var migration = MigrationWriter.Write(arguments.MigrationsDirectory!, arguments.MigrationName!, deployment.Sql, rollback.Sql);

        console.Out.WriteLine();
        console.Out.WriteLine($"  Migration      : {migration.Path}");
        console.Out.WriteLine($"  Rollback       : {migration.RollbackPath}");
        ConsoleReport.ScriptSummary(console.Out, migration.Path, deployment, arguments.AllowDataLoss);
        return Completed;
    }

    /// <summary>0 when every migration is applied, 1 when some are pending, 2 when an applied file changed.</summary>
    private async Task<int> MigrationStatusAsync(CliArguments arguments, CancellationToken ct)
    {
        var plan = await MigrationRunner.StatusAsync(arguments.Target!, arguments.MigrationsDirectory!, ct);
        console.Out.WriteLine($"Migrations in {arguments.MigrationsDirectory} against {Describe(arguments.Target!)}:");
        console.Out.WriteLine();
        ConsoleReport.MigrationStatus(console.Out, plan);

        if (!plan.CanApply)
        {
            console.Error.WriteLine("Error: applied migrations changed after they ran. Restore the files or add a new migration.");
            return Failed;
        }
        return plan.Pending.Count > 0 ? DifferencesFound : Completed;
    }

    private async Task<int> ApplyMigrationsAsync(CliArguments arguments, CancellationToken ct)
    {
        console.Out.WriteLine($"Applying migrations from {arguments.MigrationsDirectory} to {Describe(arguments.Target!)}");
        var result = await MigrationRunner.ApplyPendingAsync(arguments.Target!, arguments.MigrationsDirectory!, ct);

        foreach (var migration in result.Applied) console.Out.WriteLine($"  applied   {migration.FileName}");
        if (result.Success)
        {
            console.Out.WriteLine(result.Applied.Count == 0
                ? "Nothing to apply, the database is up to date."
                : $"{result.Applied.Count} migrations applied.");
            return Completed;
        }

        if (result.Failed is not null) console.Error.WriteLine($"  FAILED    {result.Failed.FileName}");
        console.Error.WriteLine($"Error: {result.Error}");
        if (result.Failed is not null)
        {
            console.Error.WriteLine("The failed migration is recorded as failed and stays pending. The migrations after it did not run.");
            console.Error.WriteLine("Generated migrations run in one transaction and leave nothing behind. A hand written migration " +
                "without a transaction may have left its earlier batches applied.");
        }
        return Failed;
    }

    /// <summary>0 without drift, 1 when the schema changed outside the migrations since the last one ran.</summary>
    private async Task<int> DriftAsync(CliArguments arguments, CancellationToken ct)
    {
        var drift = await MigrationRunner.CheckDriftAsync(arguments.Target!, ct);
        if (drift.Version is null)
        {
            console.Out.WriteLine($"No migration has run on {Describe(arguments.Target!)} yet, there is nothing to check against.");
            return Completed;
        }

        if (!drift.HasDrift)
        {
            console.Out.WriteLine($"No drift. The schema is what migration V{drift.Version:000} left behind.");
            return Completed;
        }

        console.Out.WriteLine($"Drift: the schema changed outside the migrations since V{drift.Version:000} ran.");
        console.Out.WriteLine($"  recorded after V{drift.Version:000} : {drift.Recorded}");
        console.Out.WriteLine($"  current             : {drift.Current}");
        console.Out.WriteLine("Compare the database with the expected schema to see what changed, then add a migration or undo the change.");
        return DifferencesFound;
    }

    // snapshot and probe

    private async Task<int> ExportSnapshotAsync(CliArguments arguments, CancellationToken ct)
    {
        using var gate = new ExtractionGate(arguments.MaxQueries);
        var snapshot = await SchemaDiffService.ExportSnapshotAsync(
            arguments.Source!, arguments.OutputPath!, arguments.ToSnapshotOptions(), gate, ct);
        console.Out.WriteLine($"Snapshot of {snapshot.Server}.{snapshot.Database} written: {arguments.OutputPath}");
        console.Out.WriteLine($"  {snapshot.Count.ToString("N0", CultureInfo.InvariantCulture)} objects. Compare against it with --source-snapshot or --target-snapshot.");
        return Completed;
    }

    /// <summary>0 when every object class of the database is compared, 1 when there are gaps or probes failed.</summary>
    private async Task<int> ProbeAsync(CliArguments arguments, CancellationToken ct)
    {
        var report = await CoverageProbe.RunAsync(arguments.Source!, ct);
        ConsoleReport.Coverage(console.Out, report);
        return report.Gaps.Count == 0 && report.IsComplete ? Completed : DifferencesFound;
    }

    private static string Describe(string connectionString) => new ComparisonJob("x", connectionString, connectionString).TargetLabel;
}
