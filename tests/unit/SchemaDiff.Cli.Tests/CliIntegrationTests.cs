using System.Text.Json;
using SchemaDiff.Core;
using SchemaDiff.Core.Execution;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;

namespace SchemaDiff.Cli.Tests;

/// <summary>
/// The commands against a real SQL Server, on private copies of the fixture databases. Skipped
/// unless SCHEMADIFF_TEST_SQL is set.
/// </summary>
public sealed class CliIntegrationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"schemadiff-cli-it-{Guid.NewGuid():N}");

    public CliIntegrationTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string File(string name) => Path.Combine(_directory, name);

    private static async Task<(int Code, string Out, string Error)> Run(params string[] args)
    {
        var (console, output, error) = Fixtures.Console();
        var code = await new CliApp(console).RunAsync(args);
        return (code, output.ToString(), error.ToString());
    }

    private static async Task<ExecutionRun> ApplyAsync(string connectionString, string sql)
    {
        var run = new ExecutionRun();
        await ScriptExecutor.RunAsync(connectionString, sql, run, CancellationToken.None);
        return run;
    }

    [SkippableFact]
    public async Task A_safe_mode_script_leaves_only_the_held_back_differences()
    {
        using var dev = LiveDatabase.Layers("DEV", "cli_safe_dev");
        using var prod = LiveDatabase.Layers("PROD", "cli_safe_prod");
        var expected = DeploymentScriptBuilder.Build(
            await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, new SnapshotOptions { KeepDisplayScripts = true }));
        Assert.NotEmpty(expected.HeldBack);

        var (code, output, error) = await Run("script", "-s", dev.ConnectionString, "-t", prod.ConnectionString, "-o", File("deploy.sql"));
        Assert.True(code == CliApp.DifferencesFound, error);
        Assert.Contains("Safe mode      : on", output);
        Assert.Contains("Held back      :", output);

        var run = await ApplyAsync(prod.ConnectionString, await System.IO.File.ReadAllTextAsync(File("deploy.sql")));
        Assert.True(run.Success, string.Join(Environment.NewLine, run.MessagesFrom(0).Select(m => m.Text)));

        var report = await Run("compare", "-s", dev.ConnectionString, "-t", prod.ConnectionString, "--report", "json", "--out", File("after.json"));
        Assert.Equal(CliApp.DifferencesFound, report.Code);

        using var json = JsonDocument.Parse(await System.IO.File.ReadAllTextAsync(File("after.json")));
        var remaining = json.RootElement.GetProperty("differences").EnumerateArray()
            .Select(d => $"{d.GetProperty("schema").GetString()}.{d.GetProperty("name").GetString()}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var heldBack = expected.HeldBack.Select(h => $"{h.Table.Schema}.{h.Table.Name}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(heldBack.Order(), remaining.Order());
    }

    [SkippableFact]
    public async Task Allow_data_loss_and_the_rollback_round_trip()
    {
        using var dev = LiveDatabase.Layers("DEV", "cli_loss_dev");
        using var prod = LiveDatabase.Layers("PROD", "cli_loss_prod");
        using var original = LiveDatabase.Layers("PROD", "cli_loss_orig");

        var (code, _, error) = await Run("script", "-s", dev.ConnectionString, "-t", prod.ConnectionString,
            "-o", File("deploy.sql"), "--allow-data-loss", "--exclude", "dbo.FactSale", "--rollback", File("rollback.sql"));
        Assert.True(code == CliApp.DifferencesFound, error);

        var deploy = await ApplyAsync(prod.ConnectionString, await System.IO.File.ReadAllTextAsync(File("deploy.sql")));
        Assert.True(deploy.Success, string.Join(Environment.NewLine, deploy.MessagesFrom(0).Select(m => m.Text)));
        var afterDeploy = await Run("compare", "-s", dev.ConnectionString, "-t", prod.ConnectionString, "-d", "50");
        Assert.Contains("Table [dbo].[FactSale]", afterDeploy.Out);
        Assert.DoesNotContain("Table [dbo].[DimEmpty]", afterDeploy.Out);

        var rollback = await ApplyAsync(prod.ConnectionString, await System.IO.File.ReadAllTextAsync(File("rollback.sql")));
        Assert.True(rollback.Success, string.Join(Environment.NewLine, rollback.MessagesFrom(0).Select(m => m.Text)));
        var restored = await Run("compare", "-s", original.ConnectionString, "-t", prod.ConnectionString);
        Assert.True(restored.Code == CliApp.Completed, restored.Out);
    }

    [SkippableFact]
    public async Task Migrations_are_written_applied_and_tracked()
    {
        using var dev = LiveDatabase.FromFixture("dev.sql", "SchemaDiff_Dev", "cli_migrate_dev");
        using var prod = LiveDatabase.FromFixture("prod.sql", "SchemaDiff_Prod", "cli_migrate_prod");
        var folder = File("migrations");

        var created = await Run("migrate", "new", "--dir", folder, "-s", dev.ConnectionString, "-t", prod.ConnectionString,
            "-n", "dev to prod", "--ignore-column-order");
        Assert.True(created.Code == CliApp.Completed, created.Error);
        Assert.True(System.IO.File.Exists(Path.Combine(folder, "V001__dev_to_prod.sql")));
        Assert.True(System.IO.File.Exists(Path.Combine(folder, "V001__dev_to_prod.rollback.sql")));

        var pending = await Run("migrate", "status", "--dir", folder, "-t", prod.ConnectionString);
        Assert.Equal(CliApp.DifferencesFound, pending.Code);
        Assert.Contains("pending   V001__dev_to_prod.sql", pending.Out);

        var apply = await Run("migrate", "apply", "--dir", folder, "-t", prod.ConnectionString);
        Assert.True(apply.Code == CliApp.Completed, apply.Error);
        Assert.Contains("applied   V001__dev_to_prod.sql", apply.Out);

        var upToDate = await Run("migrate", "status", "--dir", folder, "-t", prod.ConnectionString);
        Assert.Equal(CliApp.Completed, upToDate.Code);
        Assert.Contains("1 applied, 0 pending", upToDate.Out);
        Assert.Equal(CliApp.Completed, (await Run("migrate", "drift", "-t", prod.ConnectionString)).Code);

        // The history table exists in prod only and is not a difference.
        var compared = await Run("compare", "-s", dev.ConnectionString, "-t", prod.ConnectionString, "--ignore-column-order", "-d", "100");
        Assert.DoesNotContain("__SchemaDiffMigrations", compared.Out);

        prod.Execute("CREATE TABLE dbo.HandMade (Id int NOT NULL);");
        var drift = await Run("migrate", "drift", "-t", prod.ConnectionString);
        Assert.Equal(CliApp.DifferencesFound, drift.Code);
        Assert.Contains("Drift: the schema changed outside the migrations since V001 ran.", drift.Out);
    }

    [SkippableFact]
    public async Task An_exported_snapshot_compares_equal_to_its_database()
    {
        using var prod = LiveDatabase.FromFixture("prod.sql", "SchemaDiff_Prod", "cli_snapshot");
        var file = File("prod.sdsnap");

        var export = await Run("snapshot", "export", "-s", prod.ConnectionString, "-o", file);
        Assert.True(export.Code == CliApp.Completed, export.Error);
        Assert.Contains("objects. Compare against it", export.Out);

        var asTarget = await Run("compare", "-s", prod.ConnectionString, "--target-snapshot", file);
        Assert.True(asTarget.Code == CliApp.Completed, asTarget.Out + asTarget.Error);
        var asSource = await Run("compare", "--source-snapshot", file, "-t", prod.ConnectionString);
        Assert.True(asSource.Code == CliApp.Completed, asSource.Out + asSource.Error);
        Assert.Contains("prod.sdsnap (snapshot)", asSource.Out);
    }

    [SkippableFact]
    public async Task A_snapshot_shows_what_changed_since_it_was_taken()
    {
        using var prod = LiveDatabase.FromFixture("prod.sql", "SchemaDiff_Prod", "cli_snapshot_change");
        var file = File("before.sdsnap");
        Assert.Equal(CliApp.Completed, (await Run("snapshot", "export", "-s", prod.ConnectionString, "-o", file)).Code);

        prod.Execute("CREATE TABLE dbo.AddedLater (Id int NOT NULL);");
        var (code, output, _) = await Run("compare", "-s", prod.ConnectionString, "--target-snapshot", file);

        Assert.Equal(CliApp.DifferencesFound, code);
        Assert.Contains("+ Table [dbo].[AddedLater]", output);
    }

    [SkippableFact]
    public async Task Probe_reports_the_coverage_of_a_database()
    {
        using var dev = LiveDatabase.FromFixture("dev.sql", "SchemaDiff_Dev", "cli_probe");

        var (code, output, error) = await Run("probe", "-s", dev.ConnectionString);

        Assert.True(code is CliApp.Completed or CliApp.DifferencesFound, error);
        Assert.Contains("Coverage", output);
        Assert.Contains("Compared:", output);
        Assert.Contains("Not compared:", output);
    }

    [SkippableFact]
    public async Task Compare_html_report_of_the_fixtures_is_written()
    {
        using var dev = LiveDatabase.FromFixture("dev.sql", "SchemaDiff_Dev", "cli_report_dev");
        using var prod = LiveDatabase.FromFixture("prod.sql", "SchemaDiff_Prod", "cli_report_prod");

        var (code, _, error) = await Run("compare", "-s", dev.ConnectionString, "-t", prod.ConnectionString,
            "--report", "html", "--out", File("report.html"));

        Assert.True(code == CliApp.DifferencesFound, error);
        var html = await System.IO.File.ReadAllTextAsync(File("report.html"));
        Assert.Contains("Schema comparison", html);
        Assert.Contains("Customer", html);
        Assert.DoesNotContain("<script", html);
    }
}
