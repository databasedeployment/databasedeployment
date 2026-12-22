using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Execution;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Deploy, roll back, compare: the rollback brings a copy of prod back to exactly the schema it
/// had. A bidirectional script brings both sides in line. Skipped unless SCHEMADIFF_TEST_SQL is set.
/// </summary>
public class RollbackIntegrationTests
{
    private static readonly SnapshotOptions WithScripts = new() { KeepDisplayScripts = true };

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

    private static async Task Apply(string connectionString, string sql)
    {
        var run = new ExecutionRun();
        await ScriptExecutor.RunAsync(connectionString, sql, run, CancellationToken.None);
        Assert.True(run.Success, string.Join(Environment.NewLine, run.MessagesFrom(0).Select(m => $"{m.Kind}: {m.Text}")));
    }

    private static string Describe(IEnumerable<ObjectDiff> differences) =>
        string.Join(", ", differences.Select(d => $"{d.Kind} {d.Key} {string.Join("/", d.ChangedParts)}"));

    [SkippableFact]
    public async Task Rollback_brings_prod_back_to_its_original_schema()
    {
        var (dev, prod) = Fixtures("rollback");
        using var _ = dev;
        using var __ = prod;
        prod.Execute("ALTER TABLE dbo.Customer ADD Legacy nvarchar(50) NULL;");

        var original = await SchemaDiffService.CaptureAsync(prod.ConnectionString, WithScripts);
        var result = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, WithScripts);
        var deployment = DeploymentScriptBuilder.Build(result);
        var rollback = RollbackScriptBuilder.Build(result, deployment);

        await Apply(prod.ConnectionString, deployment.Sql);
        var deployed = await SchemaDiffService.CaptureAsync(prod.ConnectionString, WithScripts);
        Assert.NotEmpty(SchemaComparer.Compare(original, deployed).Differences);

        await Apply(prod.ConnectionString, rollback.Sql);
        var restored = await SchemaDiffService.CaptureAsync(prod.ConnectionString, WithScripts);

        var differences = SchemaComparer.Compare(original, restored).Differences;
        Assert.True(differences.Count == 0, Describe(differences));
    }

    [SkippableFact]
    public async Task Rollback_after_a_data_loss_deployment_restores_the_dropped_column()
    {
        var (dev, prod) = Fixtures("rollback_loss");
        using var _ = dev;
        using var __ = prod;
        prod.Execute("ALTER TABLE dbo.Customer ADD Legacy nvarchar(50) NULL CONSTRAINT DF_Customer_Legacy DEFAULT (N'none');");

        var original = await SchemaDiffService.CaptureAsync(prod.ConnectionString, WithScripts);
        var result = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, WithScripts);
        var deployment = DeploymentScriptBuilder.Build(result, new DeploymentOptions { AllowDataLoss = true });

        await Apply(prod.ConnectionString, deployment.Sql);
        Assert.Equal(0, prod.Scalar<int>("SELECT COUNT(*) FROM sys.columns WHERE name = N'Legacy';"));
        await Apply(prod.ConnectionString, RollbackScriptBuilder.Build(result, deployment).Sql);

        var differences = SchemaComparer.Compare(original, await SchemaDiffService.CaptureAsync(prod.ConnectionString, WithScripts)).Differences;
        Assert.True(differences.Count == 0, Describe(differences));
    }

    [SkippableFact]
    public async Task Bidirectional_script_brings_both_sides_in_line()
    {
        var (dev, prod) = Fixtures("both_ways");
        using var _ = dev;
        using var __ = prod;

        var result = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, WithScripts);
        var directions = new Dictionary<ObjectKey, ScriptDirection>
        {
            [TestFactory.Proc("LegacyProc")] = ScriptDirection.TargetToSource,
            [TestFactory.Proc("GetOrderTotal")] = ScriptDirection.TargetToSource,
        };
        var script = BidirectionalScriptBuilder.Build(result, directions);

        // Both databases are on the same server here, so one connection runs both sections.
        await Apply(prod.ConnectionString, script.Sql);

        Assert.Equal(1, dev.Scalar<int>("SELECT COUNT(*) FROM sys.procedures WHERE name = N'LegacyProc';"));
        Assert.Equal(1, prod.Scalar<int>("SELECT COUNT(*) FROM sys.procedures WHERE name = N'NewFeature';"));

        // ALTER TABLE ADD puts Phone last on prod, which SQL Server cannot reorder.
        var after = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString,
            WithScripts with { IgnoreColumnOrder = true });
        Assert.True(after.Differences.Count == 0, Describe(after.Differences));
    }
}
