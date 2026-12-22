using Microsoft.Data.SqlClient;
using SchemaDiff.Core.Execution;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// The combined script for the dev and prod fixtures runs on a real server. Afterwards dev and
/// the updated prod compare equal, apart from what safe mode held back on purpose.
/// Skipped unless SCHEMADIFF_TEST_SQL is set.
/// </summary>
public class DeploymentScriptIntegrationTests
{
    // ALTER TABLE ADD puts a new column last and SQL Server cannot move it, so the column order of
    // dev (Phone in the middle of Customer) can never be reached. The comparison ignores it.
    private static readonly SnapshotOptions WithScripts = new() { KeepDisplayScripts = true, IgnoreColumnOrder = true };

    // A column and a table that exist only on prod and hold rows. Dropping them loses data.
    private const string ProdOnlyData = """
        ALTER TABLE dbo.Customer ADD Legacy nvarchar(50) NULL;
        GO
        CREATE TABLE dbo.OldArchive (Id int NOT NULL CONSTRAINT PK_OldArchive PRIMARY KEY, Note nvarchar(20) NULL);
        GO
        INSERT dbo.Customer (Name, Email, Legacy) VALUES (N'Ada', N'ada@example.com', N'old');
        INSERT dbo.OldArchive (Id, Note) VALUES (1, N'kept');
        """;

    private static (LiveDatabase Dev, LiveDatabase Prod) Fixtures(string purpose)
    {
        var dev = LiveDatabase.FromFixture("dev.sql", "SchemaDiff_Dev", purpose + "_dev");
        try
        {
            return (dev, LiveDatabase.FromFixture("prod.sql", "SchemaDiff_Prod", purpose + "_prod"));
        }
        catch
        {
            dev.Dispose();
            throw;
        }
    }

    private static Task<CompareResult> Compare(LiveDatabase dev, LiveDatabase prod) =>
        SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, WithScripts);

    private static async Task<ExecutionRun> Run(LiveDatabase database, string sql)
    {
        var run = new ExecutionRun();
        await ScriptExecutor.RunAsync(database.ConnectionString, sql, run, CancellationToken.None);
        return run;
    }

    private static string Describe(ExecutionRun run) =>
        string.Join(Environment.NewLine, run.MessagesFrom(0).Select(m => $"{m.Kind}: {m.Text}"));

    [SkippableFact]
    public async Task Safe_mode_script_leaves_only_the_held_back_differences()
    {
        var (dev, prod) = Fixtures("deploy_safe");
        using var _ = dev;
        using var __ = prod;
        prod.Execute(ProdOnlyData);

        var before = await Compare(dev, prod);
        var script = DeploymentScriptBuilder.Build(before);

        Assert.Contains(script.HeldBack, a => a.Table == TestFactory.Table("Customer") && a.Column == "Legacy");
        Assert.Contains(script.HeldBack, a => a.Table == TestFactory.Table("OldArchive") && a.Column == "(table)");
        Assert.Contains("Held back by safe mode (2):", script.Sql);

        var run = await Run(prod, script.Sql);
        Assert.True(run.Success, Describe(run));

        var after = await Compare(dev, prod);
        Assert.Equal(
            [$"{DiffKind.Changed} {TestFactory.Table("Customer")}", $"{DiffKind.Removed} {TestFactory.Table("OldArchive")}"],
            after.Differences.Select(d => $"{d.Kind} {d.Key}").Order(StringComparer.Ordinal));
        Assert.Equal(["columns"], after.Differences.Single(d => d.Key.Name == "Customer").ChangedParts);
        Assert.Equal("old", prod.Scalar<string>("SELECT Legacy FROM dbo.Customer WHERE Name = N'Ada';"));
        Assert.Equal(1, prod.Scalar<int>("SELECT COUNT(*) FROM dbo.OldArchive;"));
    }

    [SkippableFact]
    public async Task Allowing_data_loss_leaves_no_difference_at_all()
    {
        var (dev, prod) = Fixtures("deploy_all");
        using var _ = dev;
        using var __ = prod;
        prod.Execute(ProdOnlyData);

        var script = DeploymentScriptBuilder.Build(await Compare(dev, prod), new DeploymentOptions { AllowDataLoss = true });

        Assert.Empty(script.HeldBack);
        Assert.Equal(2, script.DataLossSteps.Count);
        var run = await Run(prod, script.Sql);
        Assert.True(run.Success, Describe(run));

        var after = await Compare(dev, prod);
        Assert.Empty(after.Differences);
    }

    [SkippableFact]
    public async Task A_failing_step_rolls_back_every_earlier_step()
    {
        var (dev, prod) = Fixtures("deploy_fail");
        using var _ = dev;
        using var __ = prod;
        // A NOT NULL column without a default cannot be added to a table with rows.
        dev.Execute("ALTER TABLE dbo.Customer ADD Code int NOT NULL CONSTRAINT DF_Code DEFAULT 0; ALTER TABLE dbo.Customer DROP CONSTRAINT DF_Code;");
        prod.Execute("INSERT dbo.Customer (Name) VALUES (N'Ada');");

        var before = await Compare(dev, prod);
        var script = DeploymentScriptBuilder.Build(before, new DeploymentOptions { AllowDataLoss = true });
        var run = await Run(prod, script.Sql);

        Assert.False(run.Success);
        var after = await Compare(dev, prod);
        Assert.Equal(before.Differences.Select(d => d.ToString()), after.Differences.Select(d => d.ToString()));
        Assert.Equal(0, prod.Scalar<int>("SELECT COUNT(*) FROM sys.procedures WHERE name = N'NewFeature';"));
    }

    [SkippableFact]
    public async Task After_a_failure_later_batches_do_not_run_even_when_the_client_continues()
    {
        var (dev, prod) = Fixtures("deploy_guard");
        using var _ = dev;
        using var __ = prod;
        dev.Execute("ALTER TABLE dbo.Customer ADD Code int NOT NULL CONSTRAINT DF_Code DEFAULT 0; ALTER TABLE dbo.Customer DROP CONSTRAINT DF_Code;");
        prod.Execute("INSERT dbo.Customer (Name) VALUES (N'Ada');");

        var script = DeploymentScriptBuilder.Build(await Compare(dev, prod), new DeploymentOptions { AllowDataLoss = true });

        // Like SSMS without "stop on error": every batch is sent, errors are only collected.
        var errors = 0;
        await using (var connection = new SqlConnection(prod.ConnectionString))
        {
            await connection.OpenAsync();
            foreach (var batch in ScriptBatches.Split(script.Sql))
            {
                try
                {
                    await using var command = new SqlCommand(batch, connection);
                    await command.ExecuteNonQueryAsync();
                }
                catch (SqlException)
                {
                    errors++;
                }
            }
        }

        Assert.Equal(1, errors);
        Assert.Equal(0, prod.Scalar<int>("SELECT COUNT(*) FROM sys.procedures WHERE name = N'NewFeature';"));
        Assert.Equal(1, prod.Scalar<int>("SELECT COUNT(*) FROM sys.procedures WHERE name = N'LegacyProc';"));
        Assert.Equal(0, prod.Scalar<int>("SELECT COUNT(*) FROM sys.schemas WHERE name = N'staging';"));
    }

    [SkippableFact]
    public async Task Selection_deploys_only_the_chosen_objects()
    {
        var (dev, prod) = Fixtures("deploy_pick");
        using var _ = dev;
        using var __ = prod;

        var before = await Compare(dev, prod);
        var include = new HashSet<ObjectKey>(ObjectKeyComparer.CaseInsensitive) { TestFactory.Proc("NewFeature") };
        var script = DeploymentScriptBuilder.Build(before, new DeploymentOptions { Include = include });
        var run = await Run(prod, script.Sql);
        Assert.True(run.Success, Describe(run));

        var after = await Compare(dev, prod);
        Assert.DoesNotContain(after.Differences, d => d.Key.Name == "NewFeature");
        Assert.Equal(before.Differences.Count - 1, after.Differences.Count);
    }
}
