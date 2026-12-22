using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SchemaDiff.Core.Model;
using static SchemaDiff.Core.Scripting.SqlName;

namespace SchemaDiff.Core.Scripting;

public sealed record SettingsScriptResult(
    string Sql,
    IReadOnlyList<ObjectKey> Included,
    IReadOnlyList<SkippedObject> Skipped)
{
    public bool IsEmpty => Included.Count == 0;
}

/// <summary>
/// Database scoped configurations and plan guides.
///
/// ALTER DATABASE SCOPED CONFIGURATION is not allowed inside a transaction, so
/// <see cref="ScopedConfiguration"/> runs after the deployment committed. Only values that differ
/// from the server default are compared, so a setting that is back at its default in the source
/// cannot be told apart from an unknown value and is reported for a manual reset.
///
/// A plan guide cannot be altered. <see cref="PlanGuideDrops"/> drops removed and changed guides
/// before the modules they point at change, <see cref="PlanGuides"/> creates new and changed ones
/// after the modules exist. A guide whose only change is its enabled state is switched with
/// sp_control_plan_guide instead.
/// </summary>
public static class SettingsScriptGenerator
{
    public static readonly IReadOnlySet<ObjectKind> HandledKinds = new HashSet<ObjectKind>
    {
        ObjectKind.Database,
        ObjectKind.PlanGuide,
    };

    public const string ScopedConfigurationPart = "scopedConfiguration";

    // Settings whose value is a number, written without quotes.
    private static readonly HashSet<string> NumericSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "MAXDOP", "QUERY_OPTIMIZER_HOTFIXES_LEVEL", "DW_COMPATIBILITY_LEVEL",
        "PAUSED_RESUMABLE_INDEX_ABORT_DURATION_MINUTES",
    };

    private static readonly Regex Keyword = new("^[A-Z_]+$", RegexOptions.CultureInvariant);

    /// <summary>ALTER DATABASE SCOPED CONFIGURATION for every setting the source has with another value.</summary>
    public static SettingsScriptResult ScopedConfiguration(CompareResult result)
    {
        var included = new List<ObjectKey>();
        var skipped = new List<SkippedObject>();
        var diff = result.Differences.FirstOrDefault(d => d.Key.Kind == ObjectKind.Database && d.Kind == DiffKind.Changed);
        if (diff is null || !diff.ChangedParts.Contains(ScopedConfigurationPart))
            return new SettingsScriptResult(string.Empty, included, skipped);

        var wanted = Settings(result.Source.Objects[diff.Key]);
        var current = Settings(result.Target.Objects[diff.Key]);
        var statements = new List<string>();

        foreach (var (name, (value, secondary)) in wanted.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            var known = current.TryGetValue(name, out var now);
            if (!known || !string.Equals(value, now.Value, StringComparison.Ordinal))
                statements.Add($"ALTER DATABASE SCOPED CONFIGURATION SET {name} = {Render(name, value)};");
            if (!string.Equals(secondary, known ? now.Secondary : "-", StringComparison.Ordinal))
                statements.Add($"ALTER DATABASE SCOPED CONFIGURATION FOR SECONDARY SET {name} = " +
                               $"{(secondary == "-" ? "PRIMARY" : Render(name, secondary))};");
        }

        foreach (var name in current.Keys.Where(n => !wanted.ContainsKey(n)).Order(StringComparer.Ordinal))
            skipped.Add(new SkippedObject(diff.Key,
                $"scoped configuration {name} is at the server default in the source. Reset it on the target by hand"));

        if (statements.Count == 0) return new SettingsScriptResult(string.Empty, included, skipped);

        var sb = new StringBuilder();
        foreach (var statement in statements) sb.AppendLine(statement);
        sb.AppendLine("GO");
        sb.AppendLine();
        included.Add(diff.Key);
        return new SettingsScriptResult(sb.ToString(), included, skipped);
    }

    /// <summary>Drops removed plan guides and the old version of changed ones.</summary>
    public static SettingsScriptResult PlanGuideDrops(CompareResult result, bool includeDrops = true)
    {
        var included = new List<ObjectKey>();
        var skipped = new List<SkippedObject>();
        var sb = new StringBuilder();

        foreach (var diff in PlanGuideDiffs(result))
        {
            var drop = diff.Kind == DiffKind.Changed && !IsStateOnly(diff.Key, result) && HasScript(diff.Key, result);
            if (diff.Kind == DiffKind.Removed)
            {
                if (!includeDrops)
                {
                    skipped.Add(new SkippedObject(diff.Key, "drops are turned off, the plan guide stays on the target"));
                    continue;
                }
                drop = true;
            }
            if (!drop) continue;

            sb.AppendLine($"IF EXISTS (SELECT 1 FROM sys.plan_guides WHERE name = N'{Literal(diff.Key.Name)}')");
            sb.AppendLine($"    EXEC sys.sp_control_plan_guide N'DROP', N'{Literal(diff.Key.Name)}';");
            sb.AppendLine("GO");
            sb.AppendLine();
            if (diff.Kind == DiffKind.Removed) included.Add(diff.Key);
        }

        return new SettingsScriptResult(sb.ToString(), included, skipped);
    }

    /// <summary>Creates new and changed plan guides, or switches the state of one that only changed state.</summary>
    public static SettingsScriptResult PlanGuides(CompareResult result)
    {
        var included = new List<ObjectKey>();
        var skipped = new List<SkippedObject>();
        var sb = new StringBuilder();

        foreach (var diff in PlanGuideDiffs(result).Where(d => d.Kind is DiffKind.Added or DiffKind.Changed or DiffKind.Indeterminate))
        {
            if (diff.Kind == DiffKind.Indeterminate)
            {
                skipped.Add(new SkippedObject(diff.Key, "could not be compared because its definition is not readable"));
                continue;
            }

            var source = result.Source.Objects[diff.Key];
            if (diff.Kind == DiffKind.Changed && IsStateOnly(diff.Key, result))
            {
                sb.AppendLine($"EXEC sys.sp_control_plan_guide N'{(source.IsDisabled == true ? "DISABLE" : "ENABLE")}', N'{Literal(diff.Key.Name)}';");
            }
            else if (!HasScript(diff.Key, result))
            {
                skipped.Add(new SkippedObject(diff.Key, "no CREATE text, the snapshot was taken without a display script"));
                continue;
            }
            else
            {
                sb.AppendLine(source.DisplayScript!.TrimEnd());
            }

            sb.AppendLine("GO");
            sb.AppendLine();
            included.Add(diff.Key);
        }

        return new SettingsScriptResult(sb.ToString(), included, skipped);
    }

    private static IEnumerable<ObjectDiff> PlanGuideDiffs(CompareResult result) => result.Differences
        .Where(d => d.Key.Kind == ObjectKind.PlanGuide && !ScriptParts.OnlyShared(d))
        .OrderBy(d => d.Key.Name, StringComparer.OrdinalIgnoreCase);

    private static bool HasScript(ObjectKey key, CompareResult result) =>
        result.Source.Objects.TryGetValue(key, out var source) && !string.IsNullOrWhiteSpace(source.DisplayScript);

    /// <summary>The definitions are equal once the disabled flag is taken out.</summary>
    private static bool IsStateOnly(ObjectKey key, CompareResult result)
    {
        static string WithoutState(ObjectSnapshot snapshot) =>
            Regex.Replace(snapshot.PartCanonical.GetValueOrDefault("definition", string.Empty), @"\|disabled=[01]$", string.Empty);

        var source = result.Source.Objects[key];
        var target = result.Target.Objects[key];
        return source.IsDisabled != target.IsDisabled && WithoutState(source) == WithoutState(target);
    }

    /// <summary>The value as T-SQL: numbers bare, 0 and 1 as OFF and ON, keywords as they are, the rest quoted.</summary>
    internal static string Render(string name, string value)
    {
        if (NumericSettings.Contains(name) && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            return number.ToString(CultureInfo.InvariantCulture);
        return value switch
        {
            "0" => "OFF",
            "1" => "ON",
            _ when Keyword.IsMatch(value) => value,
            _ => $"N'{Literal(value)}'",
        };
    }

    /// <summary>The scopedConfiguration part: <c>dbconfig|NAME|value=V|secondary=S</c>.</summary>
    private static Dictionary<string, (string Value, string Secondary)> Settings(ObjectSnapshot snapshot)
    {
        var map = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in snapshot.PartCanonical.GetValueOrDefault(ScopedConfigurationPart, string.Empty).Split('\n'))
        {
            var fields = line.Split('|');
            if (fields.Length < 3 || fields[0] != "dbconfig") continue;
            var value = fields[2].StartsWith("value=", StringComparison.Ordinal) ? fields[2][6..] : fields[2];
            var secondary = fields.Length > 3 && fields[3].StartsWith("secondary=", StringComparison.Ordinal) ? fields[3][10..] : "-";
            map[fields[1]] = (value, secondary);
        }
        return map;
    }
}
