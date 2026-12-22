using System.Text;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Scripting;

/// <summary>
/// The single header at the top of the combined deployment script. Section headers do not
/// repeat this information, so the script starts with one short and tidy block.
/// </summary>
public static class DeploymentHeader
{
    /// <summary>Longest list the header prints in full. Longer lists end with a count of the rest.</summary>
    private const int ListLimit = 50;

    /// <param name="runOnDatabase">
    /// Database the script runs on. A <c>USE [db]</c> line is written at the top. When null no
    /// USE is written, for example in a mixed forward and reverse script where each section sets its own.
    /// </param>
    public static string Master(CompareResult result, string? generatedAt, bool allowDataLoss,
        string? runOnDatabase = null)
    {
        // Only select the target database. This prevents running the script against the wrong one,
        // such as master.
        if (runOnDatabase is null) return string.Empty;
        return UseDatabase(runOnDatabase).TrimEnd() + Environment.NewLine + Environment.NewLine;
    }

    /// <summary>A <c>USE [db]; GO</c> block that selects the database of a section, with the name safely bracketed.</summary>
    public static string UseDatabase(string database)
    {
        var safe = database.Replace("]", "]]");
        return $"USE [{safe}];{Environment.NewLine}GO{Environment.NewLine}";
    }

    /// <summary>
    /// Comment block of a combined deployment script: source, target, mode, and every step or
    /// object that is not deployed with the reason. What the script leaves out has to be visible
    /// before it runs, so nothing here is optional.
    /// </summary>
    public static string Comment(CompareResult result, DeploymentOptions options, DeploymentScript script)
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine("/*");
        sb.AppendLine($"   {options.Title.ReplaceLineEndings(" ").Replace("*/", "* /")}");
        sb.AppendLine($"   Source    : {result.Source.Server} / {result.Source.Database}");
        sb.AppendLine($"   Target    : {result.Target.Server} / {result.Target.Database}");
        if (options.GeneratedAt is not null) sb.AppendLine($"   Generated : {options.GeneratedAt}");
        sb.AppendLine(options.AllowDataLoss
            ? "   Mode      : data loss allowed, every step is written"
            : "   Mode      : safe mode, steps that lose data or are certain to fail are left out");
        sb.AppendLine("   The script runs in one transaction with SET XACT_ABORT ON. When a statement fails");
        sb.AppendLine("   everything is rolled back and the remaining batches do not run.");
        if (script.HasStepsOutsideTransaction)
        {
            sb.AppendLine("   Full-text and scoped configuration statements are not allowed in a transaction.");
            sb.AppendLine("   They run before BEGIN TRANSACTION or after COMMIT and are not rolled back.");
        }

        List(sb, "Held back by safe mode", script.HeldBack.Select(Step));
        List(sb, "Data loss steps in this script", script.DataLossSteps.Select(Step));
        List(sb, "Skipped", script.Skipped.Select(s => $"{s.Key}: {s.Reason}"));
        List(sb, "Not scripted, no generator for the object kind yet", script.OutOfScope.Select(k => k.ToString()));
        if (options.ListExcluded) List(sb, "Left out by the selection", script.Excluded.Select(k => k.ToString()));

        sb.AppendLine("*/");
        return sb.ToString();
    }

    private static string Step(GatedAction action) =>
        action.Column == "(table)"
            ? $"{Qualified(action.Table)}: {action.Description}"
            : $"{Qualified(action.Table)}.{SqlName.Id(action.Column)}: {action.Description}";

    private static string Qualified(ObjectKey key) => SqlName.Qualified(key);

    private static void List(StringBuilder sb, string title, IEnumerable<string> items)
    {
        var all = items.ToList();
        if (all.Count == 0) return;

        sb.AppendLine();
        sb.AppendLine($"   {title} ({all.Count}):");
        foreach (var item in all.Take(ListLimit))
            sb.AppendLine($"     {item.Replace("*/", "* /").ReplaceLineEndings(" ")}");
        if (all.Count > ListLimit)
            sb.AppendLine($"     and {all.Count - ListLimit} more");
    }
}
