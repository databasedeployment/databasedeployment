using System.Globalization;
using SchemaDiff.Core.Analysis;
using SchemaDiff.Core.Jobs;
using SchemaDiff.Core.Migrations;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;

namespace SchemaDiff.Cli;

/// <summary>Plain text output of the commands. Numbers use the invariant culture so the output is the same on every machine.</summary>
internal static class ConsoleReport
{
    public static void Header(TextWriter output, string title)
    {
        output.WriteLine();
        output.WriteLine($"=== {title} ".PadRight(80, '='));
    }

    public static void JobList(TextWriter output, IReadOnlyList<ComparisonJob> jobs)
    {
        var width = Math.Max(4, jobs.Max(j => j.Name.Length));
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            output.WriteLine($"  {i + 1,3}) {job.Name.PadRight(width)}   {job.SourceLabel}  ->  {job.TargetLabel}");
        }
    }

    public static void Summary(TextWriter output, CompareResult result)
    {
        output.WriteLine($"  Source objects : {Num(result.Source.Count)}");
        output.WriteLine($"  Target objects : {Num(result.Target.Count)}");
        output.WriteLine($"  Equal          : {Num(result.EqualCount)}");
        output.WriteLine($"  Added          : {Num(result.AddedCount)}");
        output.WriteLine($"  Removed        : {Num(result.RemovedCount)}");
        output.WriteLine($"  Changed        : {Num(result.ChangedCount)}");
        if (result.IndeterminateCount > 0)
            output.WriteLine($"  Indeterminate  : {Num(result.IndeterminateCount)}  <-- could not be compared");

        foreach (var warning in result.Source.Report.Warnings)
            output.WriteLine($"  [!] {result.Source.Database}: {warning}");
        foreach (var warning in result.Target.Report.Warnings)
            output.WriteLine($"  [!] {result.Target.Database}: {warning}");
    }

    /// <summary>Lists at most <paramref name="limit"/> differences, with the changed parts of each.</summary>
    public static void Differences(TextWriter output, CompareResult result, int limit)
    {
        if (limit <= 0 || result.Differences.Count == 0) return;

        output.WriteLine();
        foreach (var diff in result.Differences.Take(limit))
        {
            var parts = diff.ChangedParts.Count > 0 ? $"   [{string.Join(", ", diff.ChangedParts)}]" : string.Empty;
            output.WriteLine($"  {Marker(diff.Kind)} {diff.Key}{parts}");
        }

        if (result.Differences.Count > limit)
            output.WriteLine($"  ... {result.Differences.Count - limit} more (raise the limit with --details)");
    }

    /// <summary>
    /// States what the deployment script contains and, by name, everything it leaves out: steps safe
    /// mode held back, objects outside the selection, objects no generator could script.
    /// </summary>
    public static void ScriptSummary(TextWriter output, string path, DeploymentScript script, bool allowDataLoss)
    {
        output.WriteLine($"  Script written : {path}");
        output.WriteLine($"  Safe mode      : {(allowDataLoss ? "off (--allow-data-loss)" : "on")}");
        output.WriteLine($"  Objects        : {Num(script.Included.Count)}");
        if (script.IsEmpty) output.WriteLine("  The script has nothing to deploy.");
        if (script.HadDependencyCycle)
            output.WriteLine("  [!] Some objects reference each other in a cycle. Check the order before running the script.");
        if (script.HasStepsOutsideTransaction)
            output.WriteLine("  [!] Full-text or scoped configuration steps run outside the transaction.");

        if (script.HeldBack.Count > 0)
        {
            output.WriteLine($"  Held back      : {Num(script.HeldBack.Count)} steps that lose data or fail on a table with rows");
            foreach (var step in script.HeldBack)
                output.WriteLine($"      {step.Table} {step.Column}: {step.Description}");
            output.WriteLine("      Run again with --allow-data-loss to script them.");
        }

        if (script.DataLossSteps.Count > 0)
        {
            output.WriteLine($"  Data loss      : {Num(script.DataLossSteps.Count)} steps in the script lose data");
            foreach (var step in script.DataLossSteps)
                output.WriteLine($"      {step.Table} {step.Column}: {step.Description}");
        }

        if (script.BlockingCount > 0)
            output.WriteLine($"  [!] {Num(script.BlockingCount)} tables still have steps that fail or lose data while they hold rows. See the header.");

        if (script.Excluded.Count > 0)
        {
            output.WriteLine($"  Not selected   : {Num(script.Excluded.Count)}");
            foreach (var key in script.Excluded) output.WriteLine($"      {key}");
        }

        if (script.Skipped.Count > 0)
        {
            output.WriteLine($"  Not scripted   : {Num(script.Skipped.Count)}");
            foreach (var skipped in script.Skipped)
                output.WriteLine($"      {skipped.Key}  ({skipped.Reason})");
        }

        if (script.OutOfScope.Count > 0)
        {
            output.WriteLine($"  Out of scope   : {Num(script.OutOfScope.Count)} differences of kinds the script does not handle");
            foreach (var key in script.OutOfScope) output.WriteLine($"      {key}");
        }
    }

    /// <summary>
    /// Changed tables whose deployment fails or loses data while they hold rows, then the risky
    /// changes that are fine because the table is empty. Safe and in place changes are only counted.
    /// </summary>
    public static void Risks(TextWriter output, IReadOnlyList<TableRisk> risks, int limit)
    {
        var risky = risks.Where(r => r.Risk >= DeploymentRisk.BlockedIfNotEmpty)
            .OrderByDescending(r => r.WillBlock).ThenByDescending(r => r.Risk).ToList();
        if (risky.Count == 0) return;

        output.WriteLine();
        output.WriteLine("  Deployment risk:");
        foreach (var risk in risky.Take(Math.Max(limit, 1)))
        {
            var label = risk switch
            {
                { WillBlock: true, Risk: DeploymentRisk.DataLoss } => "DATA LOSS",
                { WillBlock: true, ConditionalOnly: true } => "CHECK",
                { WillBlock: true } => "BLOCKS",
                _ => "empty table",
            };
            var rows = risk.TargetRowCount is long n ? $"{Num(n)} rows" : "row count unknown";
            output.WriteLine($"    [{label}] {risk.Table}  ({rows})");
            foreach (var finding in risk.Findings.Where(f => f.Risk >= DeploymentRisk.BlockedIfNotEmpty))
                output.WriteLine($"        {finding.Column}: {finding.Description}");
        }

        if (risky.Count > Math.Max(limit, 1))
            output.WriteLine($"    ... {risky.Count - Math.Max(limit, 1)} more (raise the limit with --details)");
    }

    /// <summary>Removed and added pairs with the same structure. A drop and create of a table loses its data.</summary>
    public static void Renames(TextWriter output, IReadOnlyList<RenameCandidate> renames)
    {
        if (renames.Count == 0) return;

        output.WriteLine();
        output.WriteLine("  Possible renames (scripted as drop and create, consider sp_rename instead):");
        foreach (var rename in renames)
            output.WriteLine($"    {rename.Removed}  ->  {rename.Added}   ({rename.Basis})");
    }

    /// <summary>
    /// The trigger table when asked for with --triggers. Otherwise only triggers whose state the
    /// deployment changes or that stay disabled on the target, since those are easy to miss.
    /// </summary>
    public static void Triggers(TextWriter output, IReadOnlyList<TriggerStatus> statuses, bool all)
    {
        var shown = all
            ? statuses
            : [.. statuses.Where(s => s.Change is TriggerStatusChange.WillBeEnabled or TriggerStatusChange.WillBeDisabled
                                       or TriggerStatusChange.Unknown || s.DisabledOnTarget)];
        if (shown.Count == 0 && !all) return;

        output.WriteLine();
        output.WriteLine("  Trigger status:");
        foreach (var line in TriggerStatusReport.ToText(shown).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            output.WriteLine($"    {line.TrimEnd('\r')}");
    }

    /// <summary>Which object classes the comparison covers in this database and which it would miss.</summary>
    public static void Coverage(TextWriter output, CoverageReport report)
    {
        Header(output, $"Coverage   {report.Server}.{report.Database}   SQL Server {report.ProductVersion}");
        if (!report.HasViewDefinition)
            output.WriteLine("  [!] The login lacks VIEW DEFINITION. Counts only include objects it can see.");

        foreach (var covered in new[] { true, false })
        {
            output.WriteLine();
            output.WriteLine(covered ? "  Compared:" : "  Not compared:");
            foreach (var item in report.Items.Where(i => i.Covered == covered))
            {
                var count = item.Error is not null ? $"failed: {item.Error}" : Num(item.Count ?? 0);
                output.WriteLine($"    {item.Category,-16} {item.Item,-40} {count}");
            }
        }

        output.WriteLine();
        var gaps = report.Gaps;
        if (gaps.Count == 0)
            output.WriteLine("  No gaps. Every object class this database uses is compared.");
        else
        {
            output.WriteLine($"  Gaps: {Num(gaps.Count)} classes exist here but are not compared, differences in them stay invisible:");
            foreach (var gap in gaps) output.WriteLine($"    {gap.Item,-40} {Num(gap.Count ?? 0)}");
        }

        if (report.UnreadableModules > 0)
            output.WriteLine($"  [!] {Num(report.UnreadableModules)} modules cannot be read and will be reported as indeterminate.");
        if (report.Failed.Count > 0)
            output.WriteLine($"  [!] {Num(report.Failed.Count)} probes failed, their classes are unknown on this server.");
        output.WriteLine($"  Probe time: {report.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s");
    }

    /// <summary>Applied, pending and changed migrations of a folder against one database.</summary>
    public static void MigrationStatus(TextWriter output, MigrationPlan plan)
    {
        foreach (var file in plan.Applied) output.WriteLine($"  applied   {file.FileName}");
        foreach (var mismatch in plan.Mismatches)
            output.WriteLine($"  CHANGED   {mismatch.File.FileName}  (the file differs from what ran, checksum {mismatch.Recorded[..12]} now {mismatch.Current[..12]})");
        foreach (var missing in plan.MissingFiles)
            output.WriteLine($"  MISSING   V{missing.Version:000} {missing.Description}  (in the history, the file is gone)");
        foreach (var file in plan.Pending) output.WriteLine($"  pending   {file.FileName}");

        output.WriteLine();
        output.WriteLine($"  {Num(plan.Applied.Count)} applied, {Num(plan.Pending.Count)} pending, " +
                         $"{Num(plan.Mismatches.Count)} changed, {Num(plan.MissingFiles.Count)} missing files");
    }

    /// <summary>
    /// One line per job in the order they were selected, after the results streamed in completion
    /// order. Ends with the counts that decide the exit code.
    /// </summary>
    public static void JobSummary(TextWriter output, IReadOnlyList<JobResult> results)
    {
        Header(output, "Summary");
        var width = Math.Max(4, results.Max(r => r.Name.Length));
        foreach (var result in results)
        {
            var outcome = result switch
            {
                { Succeeded: false } => $"failed: {result.Error}",
                { HasDifferences: false } => "no differences",
                _ => $"+{Num(result.Comparison!.AddedCount)} -{Num(result.Comparison.RemovedCount)} " +
                     $"~{Num(result.Comparison.ChangedCount)} ?{Num(result.Comparison.IndeterminateCount)}",
            };
            output.WriteLine($"  {result.Name.PadRight(width)}   {Seconds(result.Duration),8}   {outcome}");
        }

        var failed = results.Count(r => !r.Succeeded);
        var different = results.Count(r => r.HasDifferences);
        output.WriteLine();
        output.WriteLine($"  {results.Count} jobs: {results.Count - failed - different} without differences, " +
                         $"{different} with differences, {failed} failed");
    }

    private static string Seconds(TimeSpan duration) =>
        duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";

    private static string Marker(DiffKind kind) => kind switch
    {
        DiffKind.Added => "+",
        DiffKind.Removed => "-",
        DiffKind.Changed => "~",
        DiffKind.Indeterminate => "?",
        _ => " ",
    };

    private static string Num(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
}
