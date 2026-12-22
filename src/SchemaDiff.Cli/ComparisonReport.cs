using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SchemaDiff.Core.Analysis;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Cli;

public sealed record ReportSide(string Label, string Server, string Database, int Objects, IReadOnlyList<string> Warnings);

public sealed record ReportCounts(int Equal, int Added, int Removed, int Changed, int Indeterminate);

/// <param name="Reason">Why an indeterminate object could not be compared, null for the other actions.</param>
public sealed record ReportDifference(
    string Action, string ObjectType, string Schema, string Name, IReadOnlyList<string> ChangedParts, string? Reason);

public sealed record ReportFinding(string Column, DeploymentRisk Risk, string Description, bool Conditional);

public sealed record ReportRisk(
    string Schema, string Table, DeploymentRisk Risk, long? TargetRowCount, bool WillBlock, bool ConditionalOnly,
    IReadOnlyList<ReportFinding> Findings);

public sealed record ReportRename(string Removed, string Added, string Basis);

public sealed record ReportTrigger(
    string Trigger, string? Table, bool? SourceDisabled, bool? TargetDisabled, TriggerStatusChange Change);

/// <summary>
/// Everything a report says about one comparison: counts, the differences, the SSDT style change
/// tree, table risks, possible renames and the state of the triggers. The HTML and the JSON report
/// are two renderings of this one model, so they never disagree.
/// </summary>
public sealed record ComparisonReport(
    string Tool,
    string Version,
    string Job,
    DateTimeOffset GeneratedAt,
    ReportSide Source,
    ReportSide Target,
    ReportCounts Counts,
    IReadOnlyList<ReportDifference> Differences,
    IReadOnlyList<ObjectChange> Changes,
    IReadOnlyList<ReportRisk> Risks,
    IReadOnlyList<ReportRename> Renames,
    IReadOnlyList<ReportTrigger> Triggers)
{
    public const string ToolName = "SchemaDiff";

    public static ComparisonReport Build(
        string job, string sourceLabel, string targetLabel, CompareResult result, DateTimeOffset generatedAt)
    {
        var risks = DeploymentRiskAnalyzer.Analyze(result);
        var version = typeof(ComparisonReport).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

        return new ComparisonReport(
            ToolName,
            version,
            job,
            generatedAt,
            Side(sourceLabel, result.Source),
            Side(targetLabel, result.Target),
            new ReportCounts(result.EqualCount, result.AddedCount, result.RemovedCount, result.ChangedCount, result.IndeterminateCount),
            [.. result.Differences.Select(d => Difference(d, result))],
            ChangeCatalog.Build(result, risks),
            [.. risks.Select(r => new ReportRisk(r.Table.Schema, r.Table.Name, r.Risk, r.TargetRowCount, r.WillBlock,
                r.ConditionalOnly, [.. r.Findings.Select(f => new ReportFinding(f.Column, f.Risk, f.Description, f.Conditional))]))],
            [.. RenameDetector.Detect(result).Select(r => new ReportRename(r.Removed.ToString(), r.Added.ToString(), r.Basis))],
            [.. TriggerStatusReport.Build(result).Select(t => new ReportTrigger(
                Qualified(t.Trigger), t.Table is { } table ? Qualified(table) : null, t.SourceDisabled, t.TargetDisabled, t.Change))]);
    }

    private static ReportSide Side(string label, DatabaseSnapshot snapshot) =>
        new(label, snapshot.Server, snapshot.Database, snapshot.Count, [.. snapshot.Report.Warnings]);

    private static ReportDifference Difference(ObjectDiff diff, CompareResult result)
    {
        string? reason = null;
        if (diff.Kind == DiffKind.Indeterminate)
        {
            reason = new[] { result.Source, result.Target }
                .Select(s => s.Objects.TryGetValue(diff.Key, out var o) && o.Incomparable ? o.IncomparableReason : null)
                .FirstOrDefault(r => r is not null) ?? "the definition could not be read";
        }

        return new ReportDifference(Action(diff.Kind), ObjectKindLabels.Display(diff.Key.Kind), diff.Key.Schema, diff.Key.Name,
            diff.ChangedParts, reason);
    }

    /// <summary>The action as SSDT names it, seen from the target.</summary>
    private static string Action(DiffKind kind) => kind switch
    {
        DiffKind.Added => "Add",
        DiffKind.Removed => "Delete",
        DiffKind.Changed => "Change",
        _ => "Indeterminate",
    };

    private static string Qualified(ObjectKey key) => $"{key.Schema}.{key.Name}";

    // JSON

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    // HTML

    /// <summary>
    /// A single HTML file with its styles inline and no script or external resource, so it can be
    /// mailed, archived or opened offline. Every value from the databases is HTML encoded.
    /// </summary>
    public string ToHtml()
    {
        var html = new StringBuilder(32 * 1024);
        html.Append($"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{E($"SchemaDiff report: {Source.Label} to {Target.Label}")}</title>
            <style>{Styles}</style>
            </head>
            <body>
            <header>
              <h1>Schema comparison</h1>
              <p class="pair"><span class="side">Source</span> {E(Source.Label)} <span class="arrow">&rarr;</span> <span class="side">Target</span> {E(Target.Label)}</p>
              <p class="meta">Job {E(Job)} &middot; {E(GeneratedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture))} &middot; {E(Tool)} {E(Version)}</p>
            </header>
            <section class="cards">
              {Card("Equal", Counts.Equal, "equal")}{Card("Add", Counts.Added, "add")}{Card("Change", Counts.Changed, "change")}{Card("Delete", Counts.Removed, "delete")}{Card("Indeterminate", Counts.Indeterminate, "indeterminate")}
            </section>

            """);

        AppendWarnings(html);
        AppendChanges(html);
        AppendIndeterminate(html);
        AppendRisks(html);
        AppendRenames(html);
        AppendTriggers(html);

        html.Append("""
            <footer>Generated by SchemaDiff. Source is what the schema should be, target is the database that gets changed.</footer>
            </body>
            </html>

            """);
        return html.ToString();
    }

    private static string Card(string label, int count, string css) =>
        $"""<div class="card {css}"><div class="count">{Num(count)}</div><div class="label">{E(label)}</div></div>""";

    private void AppendWarnings(StringBuilder html)
    {
        var warnings = Source.Warnings.Select(w => (Source.Database, w)).Concat(Target.Warnings.Select(w => (Target.Database, w))).ToList();
        if (warnings.Count == 0) return;

        html.Append("<section><h2>Warnings</h2><ul class=\"warnings\">");
        foreach (var (database, warning) in warnings) html.Append($"<li><b>{E(database)}</b>: {E(warning)}</li>");
        html.Append("</ul></section>\n");
    }

    private void AppendChanges(StringBuilder html)
    {
        html.Append("<section><h2>Differences</h2>");
        if (Changes.Count == 0)
        {
            html.Append("<p class=\"empty\">The schemas are equal.</p></section>\n");
            return;
        }

        foreach (var group in Changes.GroupBy(c => c.Action).OrderBy(g => g.Key))
        {
            html.Append($"<h3 class=\"{group.Key.ToString().ToLowerInvariant()}\">{E(group.Key.ToString())} ({Num(group.Count())})</h3>");
            foreach (var type in group.GroupBy(c => c.ObjectType).OrderBy(t => t.Key, StringComparer.Ordinal))
            {
                html.Append($"<h4>{E(type.Key)}</h4><ul class=\"tree\">");
                foreach (var change in type.OrderBy(c => c.Schema, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
                {
                    var name = change.Schema.Length > 0 ? $"{change.Schema}.{change.Name}" : change.Name;
                    var badges = new StringBuilder();
                    if (change.Indeterminate) badges.Append("<span class=\"badge indeterminate\">indeterminate</span>");
                    if (change.WillBlock) badges.Append(change.ConditionalOnly
                        ? "<span class=\"badge check\">check data</span>"
                        : "<span class=\"badge block\">blocks with rows</span>");
                    if (change.TargetRowCount is long rows) badges.Append($"<span class=\"rows\">{Num(rows)} rows</span>");
                    var note = change.Note is null ? string.Empty : $"<div class=\"note\">{E(change.Note)}</div>";

                    if (change.Children.Count == 0)
                    {
                        html.Append($"<li><span class=\"name\">{E(name)}</span>{badges}{note}</li>");
                        continue;
                    }

                    html.Append($"<li><details><summary><span class=\"name\">{E(name)}</span>{badges} <span class=\"muted\">{Num(change.Children.Count)} items</span></summary>{note}<table class=\"children\"><tr><th>Action</th><th>Folder</th><th>Item</th><th>Detail</th></tr>");
                    foreach (var child in change.Children)
                    {
                        html.Append($"<tr><td class=\"{child.Action.ToString().ToLowerInvariant()}\">{E(child.Action.ToString())}</td><td>{E(child.Category)}</td>" +
                                    $"<td>{E(child.Name)}</td><td>{E(child.Detail ?? string.Empty)}</td></tr>");
                    }
                    html.Append("</table></details></li>");
                }
                html.Append("</ul>");
            }
        }
        html.Append("</section>\n");
    }

    private void AppendIndeterminate(StringBuilder html)
    {
        var undecided = Differences.Where(d => d.Reason is not null).ToList();
        if (undecided.Count == 0) return;

        html.Append("<section><h2>Could not be compared</h2><p>These objects are not reported as equal, because their definition could not be read on at least one side.</p><table><tr><th>Type</th><th>Object</th><th>Reason</th></tr>");
        foreach (var d in undecided) html.Append($"<tr><td>{E(d.ObjectType)}</td><td>{E($"{d.Schema}.{d.Name}")}</td><td>{E(d.Reason!)}</td></tr>");
        html.Append("</table></section>\n");
    }

    private void AppendRisks(StringBuilder html)
    {
        html.Append("<section><h2>Deployment risk</h2>");
        if (Risks.Count == 0)
        {
            html.Append("<p class=\"empty\">No table change carries a deployment risk.</p></section>\n");
            return;
        }

        html.Append("<table><tr><th>Table</th><th>Rows on target</th><th>Risk</th><th>Findings</th></tr>");
        foreach (var risk in Risks.OrderByDescending(r => r.WillBlock).ThenByDescending(r => r.Risk))
        {
            var label = RiskLabel(risk);
            var findings = string.Join("<br>", risk.Findings.Select(f => $"<b>{E(f.Column)}</b> {E(f.Description)}"));
            html.Append($"<tr><td>{E($"{risk.Schema}.{risk.Table}")}</td><td class=\"num\">{(risk.TargetRowCount is long n ? Num(n) : "unknown")}</td>" +
                        $"<td><span class=\"badge {label.Css}\">{E(label.Text)}</span></td><td>{findings}</td></tr>");
        }
        html.Append("</table></section>\n");
    }

    internal static (string Text, string Css) RiskLabel(ReportRisk risk) => risk switch
    {
        { WillBlock: true, Risk: DeploymentRisk.DataLoss } => ("data loss", "block"),
        { WillBlock: true, ConditionalOnly: true } => ("check data", "check"),
        { WillBlock: true } => ("blocks with rows", "block"),
        { Risk: >= DeploymentRisk.BlockedIfNotEmpty } => ("risky, table is empty", "safe"),
        { Risk: DeploymentRisk.InPlace } => ("in place", "safe"),
        _ => ("safe", "safe"),
    };

    private void AppendRenames(StringBuilder html)
    {
        if (Renames.Count == 0) return;

        html.Append("<section><h2>Possible renames</h2><p>These pairs look like a drop and a create, but the structure matches. For a table that loses data, sp_rename is the safer choice. SchemaDiff never renames on its own.</p><table><tr><th>Removed</th><th>Added</th><th>Basis</th></tr>");
        foreach (var r in Renames) html.Append($"<tr><td>{E(r.Removed)}</td><td>{E(r.Added)}</td><td>{E(r.Basis)}</td></tr>");
        html.Append("</table></section>\n");
    }

    private void AppendTriggers(StringBuilder html)
    {
        if (Triggers.Count == 0) return;

        html.Append("<section><h2>Trigger status</h2><table><tr><th>Trigger</th><th>Table</th><th>Source</th><th>Target</th><th>Deployment</th></tr>");
        foreach (var t in Triggers)
        {
            html.Append($"<tr><td>{E(t.Trigger)}</td><td>{E(t.Table ?? "-")}</td><td>{State(t.SourceDisabled, t.Change == TriggerStatusChange.Removed)}</td>" +
                        $"<td>{State(t.TargetDisabled, t.Change == TriggerStatusChange.New)}</td><td>{E(TriggerChange(t))}</td></tr>");
        }
        html.Append("</table></section>\n");
    }

    private static string State(bool? disabled, bool missing) =>
        missing ? "-" : disabled switch { true => "<span class=\"badge block\">disabled</span>", false => "enabled", null => "unknown" };

    internal static string TriggerChange(ReportTrigger t) => t.Change switch
    {
        TriggerStatusChange.WillBeEnabled => "enabled",
        TriggerStatusChange.WillBeDisabled => "disabled",
        TriggerStatusChange.New => t.SourceDisabled == true ? "created disabled" : "created",
        TriggerStatusChange.Removed => "dropped",
        TriggerStatusChange.Unknown => "state unknown, check by hand",
        _ => t.TargetDisabled == true ? "stays disabled" : "no change",
    };

    private static string E(string value) => WebUtility.HtmlEncode(value);

    private static string Num(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private const string Styles = """
        body{font-family:-apple-system,"Segoe UI",Roboto,Helvetica,Arial,sans-serif;margin:0 auto;max-width:1100px;padding:24px;color:#1f2328;background:#fff;font-size:14px}
        h1{margin:0 0 6px;font-size:24px}h2{margin:28px 0 10px;font-size:18px;border-bottom:1px solid #d0d7de;padding-bottom:4px}
        h3{margin:16px 0 6px;font-size:15px}h4{margin:10px 0 4px;font-size:13px;color:#57606a;text-transform:uppercase;letter-spacing:.04em}
        .pair{margin:0;font-size:15px}.side{color:#57606a;font-size:12px;text-transform:uppercase}.arrow{margin:0 6px;color:#57606a}
        .meta,.muted,footer{color:#57606a;font-size:12px}footer{margin-top:32px;border-top:1px solid #d0d7de;padding-top:8px}
        .cards{display:flex;gap:12px;margin:18px 0;flex-wrap:wrap}.card{border:1px solid #d0d7de;border-radius:6px;padding:10px 16px;min-width:110px}
        .card .count{font-size:22px;font-weight:600}.card .label{color:#57606a}
        .add{color:#1a7f37}.change{color:#9a6700}.delete{color:#cf222e}.indeterminate{color:#8250df}.equal{color:#57606a}
        ul.tree{list-style:none;padding-left:8px;margin:0}ul.tree li{padding:3px 0}.name{font-family:ui-monospace,Consolas,monospace}
        summary{cursor:pointer}.note{color:#57606a;margin:4px 0 4px 18px}
        table{border-collapse:collapse;width:100%;margin:6px 0}th,td{border:1px solid #d0d7de;padding:4px 8px;text-align:left;vertical-align:top}
        th{background:#f6f8fa}td.num{text-align:right}table.children{margin:6px 0 6px 18px;width:calc(100% - 18px)}
        .badge{display:inline-block;border-radius:10px;padding:0 8px;margin-left:6px;font-size:11px;border:1px solid}
        .badge.block{color:#cf222e;border-color:#cf222e}.badge.check{color:#9a6700;border-color:#9a6700}
        .badge.safe{color:#1a7f37;border-color:#1a7f37}.badge.indeterminate{color:#8250df;border-color:#8250df}
        .rows{margin-left:8px;color:#57606a;font-size:12px}.warnings li{margin:2px 0}.empty{color:#57606a}
        """;
}
