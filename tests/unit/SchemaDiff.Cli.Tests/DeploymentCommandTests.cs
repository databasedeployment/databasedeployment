using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Jobs;
using SchemaDiff.Core.Migrations;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Snapshots;
using static SchemaDiff.Cli.Tests.Fixtures;

namespace SchemaDiff.Cli.Tests;

/// <summary>
/// script, migrate new and the compare output against fake comparisons, and compare between two
/// snapshot files, which needs no server at all.
/// </summary>
public sealed class DeploymentCommandTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"schemadiff-deploy-{Guid.NewGuid():N}");

    public DeploymentCommandTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string File(string name) => Path.Combine(_directory, name);

    private static async Task<(int Code, string Out, string Error)> Run(CompareResult result, params string[] args)
    {
        var (console, output, error) = Fixtures.Console();
        var code = await new CliApp(console, (_, _, _, _) => Task.FromResult(result)).RunAsync(args);
        return (code, output.ToString(), error.ToString());
    }

    // script

    [Fact]
    public async Task Safe_mode_holds_back_the_column_drop_and_lists_it()
    {
        var (code, output, _) = await Run(RiskyComparison(), "script", "-s", Dev, "-t", Prod, "-o", File("deploy.sql"));

        var sql = await System.IO.File.ReadAllTextAsync(File("deploy.sql"));
        Assert.Equal(CliApp.DifferencesFound, code);
        Assert.DoesNotContain("DROP COLUMN [Old]", sql);
        Assert.Contains("ADD [Note] int NULL", sql);
        Assert.Contains("Safe mode      : on", output);
        // A dropped table is held back as a whole, whether or not it has rows.
        Assert.Contains("Held back      : 2", output);
        Assert.Contains("Table [dbo].[Orders] Old: Column is dropped", output);
        Assert.Contains("Table [dbo].[OldCustomers] (table): Table is dropped", output);
        Assert.Contains("--allow-data-loss", output);
    }

    [Fact]
    public async Task Allow_data_loss_writes_the_drop_and_names_it()
    {
        var (_, output, _) = await Run(RiskyComparison(), "script", "-s", Dev, "-t", Prod, "-o", File("deploy.sql"), "--allow-data-loss");

        Assert.Contains("ALTER TABLE [dbo].[Orders] DROP COLUMN [Old];", await System.IO.File.ReadAllTextAsync(File("deploy.sql")));
        Assert.Contains("Safe mode      : off", output);
        Assert.Contains("Data loss      :", output);
        Assert.DoesNotContain("Held back", output);
    }

    [Fact]
    public async Task Include_and_exclude_choose_the_objects()
    {
        var (_, output, _) = await Run(SalesComparison(), "script", "-s", Dev, "-t", Prod, "-o", File("deploy.sql"),
            "--include", "dbo.Invoice,dbo.OpenInvoices,Procedure:*", "--exclude", "dbo.LegacyReport");

        var sql = await System.IO.File.ReadAllTextAsync(File("deploy.sql"));
        Assert.Contains("CREATE TABLE [dbo].[Invoice]", sql);
        Assert.Contains("GetCustomer", sql);
        Assert.DoesNotContain("DROP PROCEDURE [dbo].[LegacyReport]", sql);
        Assert.Contains("Not selected   : 1", output);
        Assert.Contains("Procedure [dbo].[LegacyReport]", output);
    }

    [Fact]
    public async Task An_include_that_matches_nothing_is_pointed_out()
    {
        var (_, output, _) = await Run(SalesComparison(), "script", "-s", Dev, "-t", Prod, "-o", File("deploy.sql"),
            "--include", "dbo.NoSuchThing");

        Assert.Contains("--include matched none of the differences", output);
        Assert.Contains("The script has nothing to deploy.", output);
    }

    [Fact]
    public async Task No_drops_keeps_objects_that_only_exist_on_the_target()
    {
        await Run(SalesComparison(), "script", "-s", Dev, "-t", Prod, "-o", File("deploy.sql"), "--no-drops");

        Assert.DoesNotContain("DROP PROCEDURE [dbo].[LegacyReport]", await System.IO.File.ReadAllTextAsync(File("deploy.sql")));
    }

    [Fact]
    public async Task Rollback_restores_what_the_deployment_changed()
    {
        var (_, output, _) = await Run(SalesComparison(), "script", "-s", Dev, "-t", Prod,
            "-o", File("deploy.sql"), "--rollback", File("rollback.sql"));

        var rollback = await System.IO.File.ReadAllTextAsync(File("rollback.sql"));
        Assert.Contains("SchemaDiff rollback script", rollback);
        Assert.Contains("DROP TABLE [dbo].[Invoice]", rollback);
        Assert.Contains($"Rollback       : {File("rollback.sql")}", output);
    }

    [Fact]
    public async Task Several_jobs_get_a_script_and_a_rollback_each()
    {
        await Run(SalesComparison(), "script", "-s", Dev, "-t", Prod, "--databases", "Sales,Billing", "--all",
            "-o", File("deploy.sql"), "--rollback", File("rollback.sql"));

        foreach (var name in new[] { "deploy.Sales.sql", "deploy.Billing.sql", "rollback.Sales.sql", "rollback.Billing.sql" })
            Assert.True(System.IO.File.Exists(File(name)), name);
    }

    // compare output

    [Fact]
    public async Task Compare_lists_risky_tables_renames_and_notable_triggers()
    {
        var (code, output, _) = await Run(RiskyComparison(), "compare", "-s", Dev, "-t", Prod);

        Assert.Equal(CliApp.DifferencesFound, code);
        Assert.Contains("Deployment risk:", output);
        Assert.Contains("[DATA LOSS] Table [dbo].[Orders]  (4 rows)", output);
        Assert.Contains("Possible renames", output);
        Assert.Contains("Table [dbo].[OldCustomers]  ->  Table [dbo].[CustomerArchive]", output);
        Assert.Contains("Trigger status:", output);
        Assert.Contains("[dbo].[trg_Orders_Audit]", output);
    }

    [Fact]
    public async Task Triggers_are_only_listed_on_request_when_nothing_is_notable()
    {
        var quiet = await Run(SalesComparison(), "compare", "-s", Dev, "-t", Prod);
        var asked = await Run(SalesComparison(), "compare", "-s", Dev, "-t", Prod, "--triggers");

        Assert.DoesNotContain("Trigger status:", quiet.Out);
        Assert.Contains("Trigger status:", asked.Out);
        Assert.Contains("No DML triggers on either side.", asked.Out);
    }

    // migrate new

    [Fact]
    public async Task Migrate_new_saves_the_deployment_and_its_rollback_as_the_next_version()
    {
        var folder = File("migrations");

        var (code, output, _) = await Run(SalesComparison(), "migrate", "new", "--dir", folder, "-s", Dev, "-t", Prod, "-n", "Add invoices");

        Assert.Equal(CliApp.Completed, code);
        var migration = Assert.Single(MigrationFile.Scan(folder));
        Assert.Equal(1, migration.Version);
        Assert.Equal("V001__add_invoices.sql", migration.FileName);
        Assert.NotNull(migration.RollbackPath);
        var sql = await System.IO.File.ReadAllTextAsync(migration.Path);
        Assert.DoesNotContain("USE [", sql);
        Assert.Contains("CREATE TABLE [dbo].[Invoice]", sql);
        Assert.Contains("V001__add_invoices.sql", output);

        await Run(SalesComparison(), "migrate", "new", "--dir", folder, "-s", Dev, "-t", Prod, "-n", "again");
        Assert.Equal([1, 2], MigrationFile.Scan(folder).Select(m => m.Version));
    }

    [Fact]
    public async Task Migrate_new_writes_nothing_when_there_is_nothing_to_deploy()
    {
        var folder = File("migrations");

        var (code, output, _) = await Run(EqualComparison(), "migrate", "new", "--dir", folder, "-s", Dev, "-t", Prod, "-n", "noop");

        Assert.Equal(CliApp.Completed, code);
        Assert.Contains("Nothing to deploy, no migration was written.", output);
        Assert.Empty(MigrationFile.Scan(folder));
    }

    // snapshot files

    private async Task<string> SnapshotAsync(string name, DatabaseSnapshot snapshot, SnapshotOptions? options = null)
    {
        var path = File(name);
        await SnapshotFile.WriteAsync(path, snapshot, options ?? new SnapshotOptions { KeepDisplayScripts = true });
        return path;
    }

    [Fact]
    public async Task Two_snapshot_files_compare_without_a_server()
    {
        var sales = SalesComparison();
        var dev = await SnapshotAsync("dev.sdsnap", sales.Source);
        var prod = await SnapshotAsync("prod.sdsnap", sales.Target);

        var (code, output, _) = await Run(EqualComparison(), "compare", "--source-snapshot", dev, "--target-snapshot", prod);

        Assert.Equal(CliApp.DifferencesFound, code);
        Assert.Contains("dev.sdsnap (snapshot) -> prod.sdsnap (snapshot)", output);
        Assert.Contains("Added          : 2", output);
        Assert.Contains("+ Table [dbo].[Invoice]", output);
    }

    [Fact]
    public async Task A_snapshot_compared_with_itself_has_no_differences()
    {
        var dev = await SnapshotAsync("dev.sdsnap", SalesComparison().Source);

        var (code, output, _) = await Run(SalesComparison(), "compare", "--source-snapshot", dev, "--target-snapshot", dev);

        Assert.Equal(CliApp.Completed, code);
        Assert.Contains("Equal          : 4", output);
    }

    [Fact]
    public async Task Snapshots_taken_with_different_options_are_refused()
    {
        var sales = SalesComparison();
        var dev = await SnapshotAsync("dev.sdsnap", sales.Source);
        var prod = await SnapshotAsync("prod.sdsnap", sales.Target, new SnapshotOptions { CaseSensitiveNames = true });

        var (code, _, error) = await Run(EqualComparison(), "compare", "--source-snapshot", dev, "--target-snapshot", prod);

        Assert.Equal(CliApp.Failed, code);
        Assert.Contains("different comparison options", error);
    }

    [Fact]
    public async Task A_script_can_be_generated_between_snapshot_files()
    {
        var sales = SalesComparison();
        var dev = await SnapshotAsync("dev.sdsnap", sales.Source);
        var prod = await SnapshotAsync("prod.sdsnap", sales.Target);

        var (code, _, _) = await Run(EqualComparison(), "script", "--source-snapshot", dev, "--target-snapshot", prod, "-o", File("deploy.sql"));

        Assert.Equal(CliApp.DifferencesFound, code);
        Assert.Contains("CREATE TABLE [dbo].[Invoice]", await System.IO.File.ReadAllTextAsync(File("deploy.sql")));
    }

    [Fact]
    public async Task A_broken_snapshot_file_fails_with_its_message()
    {
        await System.IO.File.WriteAllTextAsync(File("broken.sdsnap"), "not a snapshot");

        var (code, _, error) = await Run(EqualComparison(), "compare", "--source-snapshot", File("broken.sdsnap"), "--target-snapshot", File("broken.sdsnap"));

        Assert.Equal(CliApp.Failed, code);
        Assert.Contains("Error in job broken", error);
    }

    [Fact]
    public async Task Connection_errors_of_server_commands_fail_with_exit_code_2()
    {
        var unreachable = "Server=tcp:127.0.0.1,1;Database=x;User ID=x;Password=y;Connect Timeout=2;TrustServerCertificate=True";

        var (code, _, error) = await Run(EqualComparison(), "migrate", "status", "--dir", File("m"), "-t", unreachable);

        Assert.Equal(CliApp.Failed, code);
        Assert.StartsWith("Error:", error);
    }
}
