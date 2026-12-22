using SchemaDiff.Core.Analysis;
using SchemaDiff.Core.Extraction;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Risk analysis against a real server with the layered warehouse fixture. FactSale has rows on
/// the target and DimEmpty is empty, so the same column changes block one and not the other.
/// Skipped unless SCHEMADIFF_TEST_SQL is set.
/// </summary>
public class DeploymentRiskIntegrationTests
{
    private static LiveDatabase Layers(string variant) =>
        LiveDatabase.FromFixture("layers.sql", "$(DbName)", "risk_" + variant.ToLowerInvariant(),
            new Dictionary<string, string> { ["Variant"] = variant });

    [SkippableFact]
    public async Task Row_counts_are_read_from_partition_stats()
    {
        using var prod = Layers("PROD");

        var counts = await RowCountReader.ReadAsync(prod.ConnectionString);

        Assert.NotNull(counts);
        Assert.Equal(5000, counts[TestFactory.Table("FactSale")]);
        Assert.Equal(0, counts[TestFactory.Table("dimempty")]);
        Assert.Equal(0, counts[TestFactory.Table("DimCalendar")]);
    }

    [SkippableFact]
    public async Task Unreachable_database_gives_no_counts_instead_of_empty_ones()
    {
        var server = LiveDatabase.Server();
        var missing = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(server)
        {
            InitialCatalog = "SchemaDiffTest_missing_" + Guid.NewGuid().ToString("N")[..8],
            ConnectTimeout = 5,
        };

        Assert.Null(await RowCountReader.ReadAsync(missing.ConnectionString));
    }

    [SkippableFact]
    public async Task Full_table_blocks_and_empty_table_does_not()
    {
        using var dev = Layers("DEV");
        using var prod = Layers("PROD");

        var result = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString);
        var risks = DeploymentRiskAnalyzer.Analyze(result);

        var fact = Assert.Single(risks, r => r.Table.Name == "FactSale");
        Assert.Equal(5000, fact.TargetRowCount);
        Assert.True(fact.WillBlock);
        Assert.Contains(fact.Findings, f => f.Column == "ObsoleteCode" && f.Risk == DeploymentRisk.DataLoss);
        Assert.Contains(fact.Findings, f => f.Column == "TenantId" && f.Risk == DeploymentRisk.BlockedIfNotEmpty && !f.Conditional);
        Assert.Contains(fact.Findings, f => f.Column == "Description" && f.Risk == DeploymentRisk.DataLoss);
        Assert.Contains(fact.Findings, f => f.Column == "Quantity" && f.Risk == DeploymentRisk.InPlace);

        var dim = Assert.Single(risks, r => r.Table.Name == "DimEmpty");
        Assert.Equal(0, dim.TargetRowCount);
        Assert.False(dim.WillBlock);
        Assert.DoesNotContain(risks, r => r.Table.Name == "DimCalendar");
    }

    [SkippableFact]
    public async Task Fresh_counts_see_rows_inserted_after_the_comparison()
    {
        using var dev = Layers("DEV");
        using var prod = Layers("PROD");
        var result = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString);
        Assert.False(Assert.Single(DeploymentRiskAnalyzer.Analyze(result), r => r.Table.Name == "DimEmpty").WillBlock);

        prod.Execute("INSERT dbo.DimEmpty (Code, Description, Amount, Quantity, Category) VALUES ('A', N'x', 1, 1, N'c');");
        var counts = await RowCountReader.ReadAsync(prod.ConnectionString);

        var dim = Assert.Single(DeploymentRiskAnalyzer.Analyze(result, counts), r => r.Table.Name == "DimEmpty");
        Assert.Equal(1, dim.TargetRowCount);
        Assert.True(dim.WillBlock);
    }

    [SkippableFact]
    public async Task Disabled_trigger_on_the_target_is_reported_as_turned_on()
    {
        using var dev = Layers("DEV");
        using var prod = Layers("PROD");

        var result = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString,
            new SnapshotOptions { IgnoreDmlTriggerState = true });
        var status = Assert.Single(TriggerStatusReport.Build(result));

        Assert.Equal("trg_FactSale_Guard", status.Trigger.Name);
        Assert.Equal(TestFactory.Table("FactSale"), status.Table);
        Assert.Equal(TriggerStatusChange.WillBeEnabled, status.Change);
        Assert.True(status.DisabledOnTarget);
    }
}
