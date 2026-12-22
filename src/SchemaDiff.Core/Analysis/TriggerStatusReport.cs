using System.Text;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Analysis;

public enum TriggerStatusChange
{
    /// <summary>Same state on both sides.</summary>
    Unchanged = 0,

    /// <summary>Disabled on the target, enabled in the source. The deployment turns it on.</summary>
    WillBeEnabled,

    /// <summary>Enabled on the target, disabled in the source. The deployment turns it off.</summary>
    WillBeDisabled,

    /// <summary>Only in the source. It is created in the state the source has.</summary>
    New,

    /// <summary>Only on the target. It is dropped with the deployment when drops are on.</summary>
    Removed,

    /// <summary>The state could not be read on at least one side.</summary>
    Unknown,
}

/// <param name="Table">Table or view the trigger belongs to, when known.</param>
/// <param name="SourceDisabled">State in the source, null when the trigger is not there or the state is unknown.</param>
/// <param name="TargetDisabled">State on the target, null when the trigger is not there or the state is unknown.</param>
public sealed record TriggerStatus(
    ObjectKey Trigger, ObjectKey? Table, bool? SourceDisabled, bool? TargetDisabled, TriggerStatusChange Change)
{
    /// <summary>A disabled trigger does not run, so business rules in it are not enforced on the target.</summary>
    public bool DisabledOnTarget => TargetDisabled == true;
}

/// <summary>
/// Lists the enabled or disabled state of every DML trigger on both sides. A disabled trigger is
/// easy to miss: its code compares equal, the comparison can be told to ignore the state, and yet
/// a rule it enforces does not run. The report shows the state of each trigger, what the
/// deployment changes and which triggers stay disabled on the target.
/// </summary>
public static class TriggerStatusReport
{
    public static IReadOnlyList<TriggerStatus> Build(CompareResult result) => Build(result.Source, result.Target);

    public static IReadOnlyList<TriggerStatus> Build(DatabaseSnapshot source, DatabaseSnapshot target)
    {
        var statuses = new List<TriggerStatus>();

        foreach (var (key, snapshot) in source.Objects)
        {
            if (key.Kind != ObjectKind.Trigger) continue;

            if (!target.Objects.TryGetValue(key, out var other))
            {
                statuses.Add(new TriggerStatus(key, snapshot.Parent, snapshot.IsDisabled, null,
                    snapshot.IsDisabled is null ? TriggerStatusChange.Unknown : TriggerStatusChange.New));
                continue;
            }

            statuses.Add(new TriggerStatus(key, snapshot.Parent ?? other.Parent, snapshot.IsDisabled, other.IsDisabled,
                Classify(snapshot.IsDisabled, other.IsDisabled)));
        }

        foreach (var (key, snapshot) in target.Objects)
        {
            if (key.Kind != ObjectKind.Trigger || source.Objects.ContainsKey(key)) continue;
            statuses.Add(new TriggerStatus(key, snapshot.Parent, null, snapshot.IsDisabled, TriggerStatusChange.Removed));
        }

        return statuses
            .OrderBy(s => s.Change != TriggerStatusChange.Unchanged ? 0 : s.DisabledOnTarget ? 1 : 2)
            .ThenBy(s => s.Change)
            .ThenBy(s => s.Trigger.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Trigger.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static TriggerStatusChange Classify(bool? source, bool? target) => (source, target) switch
    {
        (null, _) or (_, null) => TriggerStatusChange.Unknown,
        (false, true) => TriggerStatusChange.WillBeEnabled,
        (true, false) => TriggerStatusChange.WillBeDisabled,
        _ => TriggerStatusChange.Unchanged,
    };

    /// <summary>Plain text table for the console and for script headers.</summary>
    public static string ToText(IReadOnlyList<TriggerStatus> statuses)
    {
        if (statuses.Count == 0) return "No DML triggers on either side." + Environment.NewLine;

        var rows = statuses.Select(s => (
            Name: $"[{s.Trigger.Schema}].[{s.Trigger.Name}]",
            Table: s.Table is { } table ? $"[{table.Schema}].[{table.Name}]" : "-",
            Source: State(s.SourceDisabled, s.Change == TriggerStatusChange.Removed),
            Target: State(s.TargetDisabled, s.Change == TriggerStatusChange.New),
            Change: Describe(s))).ToList();

        var nameWidth = Math.Max("Trigger".Length, rows.Max(r => r.Name.Length));
        var tableWidth = Math.Max("Table".Length, rows.Max(r => r.Table.Length));
        const int stateWidth = 8;

        var sb = new StringBuilder();
        sb.AppendLine($"{"Trigger".PadRight(nameWidth)}  {"Table".PadRight(tableWidth)}  {"Source".PadRight(stateWidth)}  {"Target".PadRight(stateWidth)}  Deployment");
        foreach (var row in rows)
            sb.AppendLine($"{row.Name.PadRight(nameWidth)}  {row.Table.PadRight(tableWidth)}  {row.Source.PadRight(stateWidth)}  {row.Target.PadRight(stateWidth)}  {row.Change}".TrimEnd());

        var stillDisabled = statuses.Count(s => s.Change == TriggerStatusChange.Unchanged && s.DisabledOnTarget);
        if (stillDisabled > 0)
            sb.AppendLine($"{stillDisabled} {(stillDisabled == 1 ? "trigger stays" : "triggers stay")} disabled on the target.");
        return sb.ToString();
    }

    private static string State(bool? disabled, bool missing) =>
        missing ? "-" : disabled switch { true => "disabled", false => "enabled", null => "unknown" };

    private static string Describe(TriggerStatus status) => status.Change switch
    {
        TriggerStatusChange.WillBeEnabled => "enabled",
        TriggerStatusChange.WillBeDisabled => "disabled",
        TriggerStatusChange.New => status.SourceDisabled == true ? "created disabled" : "created",
        TriggerStatusChange.Removed => "dropped",
        TriggerStatusChange.Unknown => "state unknown, check by hand",
        _ => status.DisabledOnTarget ? "stays disabled" : string.Empty,
    };
}
