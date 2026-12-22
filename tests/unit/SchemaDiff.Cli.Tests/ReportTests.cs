using System.Text.Json;
using SchemaDiff.Core.Model;
using static SchemaDiff.Cli.Tests.Fixtures;

namespace SchemaDiff.Cli.Tests;

/// <summary>The HTML and JSON reports render one model of the comparison: counts, tree, risks, renames and triggers.</summary>
public sealed class ReportTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"schemadiff-report-{Guid.NewGuid():N}");

    public ReportTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static readonly DateTimeOffset At = new(2026, 12, 22, 10, 30, 0, TimeSpan.Zero);

    private static ComparisonReport Risky() =>
        ComparisonReport.Build("Sales", "dev01.Sales", "prod01.Sales", RiskyComparison(), At);

    [Fact]
    public void The_model_holds_counts_changes_risks_renames_and_triggers()
    {
        var report = Risky();

        Assert.Equal("Sales", report.Job);
        Assert.Equal(1, report.Counts.Added);
        Assert.Equal(1, report.Counts.Removed);
        Assert.Equal(2, report.Counts.Changed);
        var orders = Assert.Single(report.Risks, r => r.Table == "Orders");
        Assert.True(orders.WillBlock);
        Assert.Equal(4, orders.TargetRowCount);
        var rename = Assert.Single(report.Renames);
        Assert.Contains("OldCustomers", rename.Removed);
        Assert.Contains("CustomerArchive", rename.Added);
        var trigger = Assert.Single(report.Triggers);
        Assert.Equal("dbo.trg_Orders_Audit", trigger.Trigger);
        Assert.Equal(Core.Analysis.TriggerStatusChange.WillBeEnabled, trigger.Change);
        Assert.Contains(report.Changes, c => c.Name == "Orders" && c.WillBlock && c.TargetRowCount == 4);
    }

    [Fact]
    public void Json_report_has_named_enums_and_camel_case_properties()
    {
        using var json = JsonDocument.Parse(Risky().ToJson());
        var root = json.RootElement;

        Assert.Equal("SchemaDiff", root.GetProperty("tool").GetString());
        Assert.Equal(2, root.GetProperty("counts").GetProperty("changed").GetInt32());
        Assert.Equal("dev01.Sales", root.GetProperty("source").GetProperty("label").GetString());
        var risk = root.GetProperty("risks").EnumerateArray().Single(r => r.GetProperty("table").GetString() == "Orders");
        Assert.Equal("DataLoss", risk.GetProperty("risk").GetString());
        Assert.True(risk.GetProperty("willBlock").GetBoolean());
        var change = root.GetProperty("changes").EnumerateArray().First();
        Assert.True(change.TryGetProperty("children", out _));
        Assert.Equal(JsonValueKind.String, change.GetProperty("action").ValueKind);
        Assert.Equal("WillBeEnabled", root.GetProperty("triggers")[0].GetProperty("change").GetString());
    }

    [Fact]
    public void Html_report_is_one_file_without_scripts_or_external_resources()
    {
        var html = Risky().ToHtml();

        Assert.StartsWith("<!DOCTYPE html>", html);
        Assert.Contains("<style>", html);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<link", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http://", html);
        Assert.DoesNotContain("https://", html);
        Assert.DoesNotContain("src=", html);
        Assert.Contains("Deployment risk", html);
        Assert.Contains("data loss", html);
        Assert.Contains("Possible renames", html);
        Assert.Contains("Trigger status", html);
    }

    [Fact]
    public void Every_value_from_the_database_is_html_encoded()
    {
        var hostile = Table("<img onerror=alert(1)>");
        var source = Database("Sales", [Obj(hostile, 1, "CREATE TABLE x")]);
        var result = Core.Diff.SchemaComparer.Compare(source, Database("Sales", []));

        var html = ComparisonReport.Build("<job>", "a&b", "c\"d", result, At).ToHtml();

        Assert.DoesNotContain("<img", html);
        Assert.Contains("&lt;img onerror=alert(1)&gt;", html);
        Assert.Contains("&lt;job&gt;", html);
        Assert.Contains("a&amp;b", html);
    }

    [Fact]
    public void Indeterminate_objects_are_listed_with_their_reason()
    {
        var key = Proc("Hidden");
        var source = Database("Sales", [Obj(key, 1, incomparable: true)]);
        var target = Database("Sales", [Obj(key, 1)]);

        var report = ComparisonReport.Build("Sales", "a", "b", Core.Diff.SchemaComparer.Compare(source, target), At);

        var difference = Assert.Single(report.Differences);
        Assert.Equal("Indeterminate", difference.Action);
        Assert.Equal("definition is not readable", difference.Reason);
        Assert.Contains("Could not be compared", report.ToHtml());
    }

    [Fact]
    public void An_equal_comparison_says_so()
    {
        var html = ComparisonReport.Build("Billing", "a", "b", EqualComparison(), At).ToHtml();

        Assert.Contains("The schemas are equal.", html);
    }

    [Theory]
    [InlineData("html", "<!DOCTYPE html>")]
    [InlineData("json", "\"tool\": \"SchemaDiff\"")]
    public async Task Compare_writes_the_report_next_to_the_console_output(string format, string expected)
    {
        var path = Path.Combine(_directory, "report." + format);
        var (console, output, _) = Fixtures.Console();

        var code = await new CliApp(console, (_, _, _, _) => Task.FromResult(RiskyComparison()))
            .RunAsync(["compare", "-s", Dev, "-t", Prod, "--report", format, "--out", path]);

        Assert.Equal(CliApp.DifferencesFound, code);
        Assert.Contains($"Report written : {path}", output.ToString());
        Assert.Contains(expected, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task A_report_that_cannot_be_written_is_named_and_keeps_the_exit_code()
    {
        // A folder with the name of the report cannot be opened as a file on any platform.
        var path = Path.Combine(_directory, "taken.html");
        Directory.CreateDirectory(path);
        var (console, _, error) = Fixtures.Console();

        var code = await new CliApp(console, (_, _, _, _) => Task.FromResult(RiskyComparison()))
            .RunAsync(["compare", "-s", Dev, "-t", Prod, "--report", "html", "--out", path]);

        Assert.Equal(CliApp.DifferencesFound, code);
        Assert.Contains("the report could not be written", error.ToString());
        Assert.Contains("taken.html", error.ToString());
    }

    [Fact]
    public async Task Several_jobs_write_one_report_each()
    {
        var path = Path.Combine(_directory, "report.json");
        var (console, _, _) = Fixtures.Console();

        await new CliApp(console, (_, _, _, _) => Task.FromResult(SalesComparison()))
            .RunAsync(["compare", "-s", Dev, "-t", Prod, "--databases", "Sales,Billing", "--all", "--report", "json", "-o", path]);

        Assert.True(File.Exists(Path.Combine(_directory, "report.Sales.json")));
        Assert.True(File.Exists(Path.Combine(_directory, "report.Billing.json")));
    }

    [Fact]
    public async Task A_report_asks_for_the_definitions()
    {
        SnapshotOptionsSeen? seen = null;
        var (console, _, _) = Fixtures.Console();

        await new CliApp(console, (_, options, _, _) =>
        {
            seen = new SnapshotOptionsSeen(options.KeepDisplayScripts);
            return Task.FromResult(SalesComparison());
        }).RunAsync(["compare", "-s", Dev, "-t", Prod, "--report", "html", "--out", Path.Combine(_directory, "r.html")]);

        Assert.True(seen!.KeepDisplayScripts);
    }

    private sealed record SnapshotOptionsSeen(bool KeepDisplayScripts);
}
