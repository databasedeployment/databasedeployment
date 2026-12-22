using SchemaDiff.Core.Analysis;
using SchemaDiff.Core.Model;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// The enabled or disabled state of every DML trigger on both sides, what the deployment changes
/// and which triggers stay disabled on the target.
/// </summary>
public class TriggerStatusReportTests
{
    private static ObjectSnapshot Trg(string name, bool? disabled, string table = "Orders")
    {
        var snapshot = Obj(Trigger(name), 1, parent: Table(table));
        snapshot.IsDisabled = disabled;
        return snapshot;
    }

    private static TriggerStatus Single(IReadOnlyList<TriggerStatus> statuses, string name) =>
        Assert.Single(statuses, s => s.Trigger.Name == name);

    [Fact]
    public void Each_trigger_gets_its_state_on_both_sides()
    {
        var statuses = TriggerStatusReport.Build(
            Database("dev", [Trg("Audit", disabled: false)]),
            Database("prod", [Trg("Audit", disabled: false)]));

        var status = Single(statuses, "Audit");
        Assert.False(status.SourceDisabled);
        Assert.False(status.TargetDisabled);
        Assert.Equal(TriggerStatusChange.Unchanged, status.Change);
        Assert.Equal(Table("Orders"), status.Table);
    }

    [Fact]
    public void Trigger_disabled_on_the_target_and_enabled_in_the_source_will_be_enabled()
    {
        var statuses = TriggerStatusReport.Build(
            Database("dev", [Trg("Guard", disabled: false)]),
            Database("prod", [Trg("Guard", disabled: true)]));

        Assert.Equal(TriggerStatusChange.WillBeEnabled, Single(statuses, "Guard").Change);
    }

    [Fact]
    public void Trigger_disabled_in_the_source_will_be_disabled()
    {
        var statuses = TriggerStatusReport.Build(
            Database("dev", [Trg("Guard", disabled: true)]),
            Database("prod", [Trg("Guard", disabled: false)]));

        Assert.Equal(TriggerStatusChange.WillBeDisabled, Single(statuses, "Guard").Change);
    }

    [Fact]
    public void New_removed_and_unknown_triggers_are_told_apart()
    {
        var statuses = TriggerStatusReport.Build(
            Database("dev", [Trg("Added", disabled: true), Trg("Hidden", disabled: null)]),
            Database("prod", [Trg("Gone", disabled: false), Trg("Hidden", disabled: false)]));

        Assert.Equal(TriggerStatusChange.New, Single(statuses, "Added").Change);
        Assert.Equal(TriggerStatusChange.Removed, Single(statuses, "Gone").Change);
        Assert.Equal(TriggerStatusChange.Unknown, Single(statuses, "Hidden").Change);
    }

    [Fact]
    public void Only_triggers_are_listed()
    {
        var statuses = TriggerStatusReport.Build(
            Database("dev", [Obj(Proc("P"), 1), Obj(Table("Orders"), 2)]),
            Database("prod", []));

        Assert.Empty(statuses);
    }

    [Fact]
    public void Changes_and_disabled_triggers_come_before_quiet_ones()
    {
        var statuses = TriggerStatusReport.Build(
            Database("dev", [Trg("A_Quiet", false), Trg("B_Off", true), Trg("C_Turned", false)]),
            Database("prod", [Trg("A_Quiet", false), Trg("B_Off", true), Trg("C_Turned", true)]));

        Assert.Equal(["C_Turned", "B_Off", "A_Quiet"], statuses.Select(s => s.Trigger.Name));
        Assert.True(statuses[1].DisabledOnTarget);
    }

    [Fact]
    public void Text_report_shows_states_and_the_deployment_column()
    {
        var statuses = TriggerStatusReport.Build(
            Database("dev", [Trg("Guard", false), Trg("Off", true), Trg("New", true)]),
            Database("prod", [Trg("Guard", true), Trg("Off", true)]));

        var lines = TriggerStatusReport.ToText(statuses).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.StartsWith("Trigger", lines[0]);
        Assert.EndsWith("Deployment", lines[0]);
        Assert.Contains(lines, l => l.StartsWith("[dbo].[Guard]", StringComparison.Ordinal) && l.Contains("disabled") && l.EndsWith("enabled"));
        Assert.Contains(lines, l => l.StartsWith("[dbo].[New]", StringComparison.Ordinal) && l.EndsWith("created disabled"));
        Assert.Contains(lines, l => l.StartsWith("[dbo].[Off]", StringComparison.Ordinal) && l.EndsWith("stays disabled"));
        Assert.Equal("1 trigger stays disabled on the target.", lines[^1]);
    }

    [Fact]
    public void Text_report_without_triggers_says_so()
    {
        Assert.Equal("No DML triggers on either side." + Environment.NewLine,
            TriggerStatusReport.ToText(TriggerStatusReport.Build(Database("dev", []), Database("prod", []))));
    }
}
