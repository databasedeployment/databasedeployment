using System.Globalization;
using System.Text;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Analysis;

/// <summary>
/// Builds the warning block that goes on top of a deployment script: every table on which the
/// script will stop or lose data because the target has rows. It is the one summary that has to
/// be read before the script runs, so it is kept small and separate from the script builders.
/// </summary>
public static class DeploymentWarning
{
    /// <param name="segments">
    /// One entry per part of the script (a script can deploy forward and reverse sections). A null
    /// selection means every table of that comparison is in the script.
    /// </param>
    /// <param name="rowCounts">Fresh row counts of the target, see <see cref="RowCountReader"/>.</param>
    /// <returns>The number of blocking tables and the comment block, which is empty when there are none.</returns>
    public static (int Count, string Text) Build(
        IReadOnlyList<(CompareResult Comparison, ISet<ObjectKey>? Selection)> segments,
        IReadOnlyDictionary<ObjectKey, long>? rowCounts = null)
    {
        var blocking = segments.SelectMany(segment => DeploymentRiskAnalyzer.Analyze(segment.Comparison, rowCounts)
            .Where(r => r.WillBlock && (segment.Selection is null || segment.Selection.Contains(r.Table)))
            .Select(r => (r, segment.Comparison.Target.Database)));
        return Render(blocking);
    }

    /// <summary>Renders the block for risks that were already analyzed, each with the database it applies to.</summary>
    public static (int Count, string Text) Render(IEnumerable<(TableRisk Risk, string Database)> blocking)
    {
        var lines = new List<string>();
        var count = 0;

        foreach (var (risk, database) in blocking)
        {
            count++;
            var rows = risk.TargetRowCount is long n
                ? string.Create(CultureInfo.InvariantCulture, $"about {n:N0} {(n == 1 ? "row" : "rows")}")
                : "row count unknown";
            // [WILL FAIL] fails for sure, [CHECK] only when the existing data breaks the new rule.
            var tag = risk.ConditionalOnly ? "CHECK    " : "WILL FAIL";
            lines.Add($"   [{tag}] {Name(risk.Table)} ({database}, {rows})");
            foreach (var finding in risk.Findings.Where(f => f.Risk >= DeploymentRisk.BlockedIfNotEmpty))
                lines.Add($"       - {finding.Column}: {finding.Description}");
        }

        if (count == 0) return (0, string.Empty);

        var sb = new StringBuilder();
        sb.AppendLine("/*");
        sb.AppendLine($"   Tables with rows: {count} {(count == 1 ? "table is" : "tables are")} changed in a way that fails or");
        sb.AppendLine("   loses data while the table holds rows.");
        sb.AppendLine();
        sb.AppendLine("   [WILL FAIL] fails for sure or loses data.");
        sb.AppendLine("   [CHECK]     fails only when existing rows break the new rule (UNIQUE, CHECK,");
        sb.AppendLine("               FOREIGN KEY, NULL to NOT NULL).");
        sb.AppendLine();
        foreach (var line in lines) sb.AppendLine(line.Replace("*/", "* /"));
        sb.AppendLine("*/");
        return (count, sb.ToString());
    }

    private static string Name(ObjectKey key) =>
        key.Kind == ObjectKind.Schema ? $"SCHEMA [{key.Name}]" : $"[{key.Schema}].[{key.Name}]";
}
