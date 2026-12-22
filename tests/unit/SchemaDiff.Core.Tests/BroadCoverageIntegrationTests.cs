using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// End to end comparisons against a real SQL Server once every object class is extracted. They prove
/// that the new classes do not add noise between two databases built from the same script, where all
/// object, principal and collection ids differ, and that a real difference still shows up.
/// Skipped when SCHEMADIFF_TEST_SQL is not set.
/// </summary>
public class BroadCoverageIntegrationTests
{
    [SkippableFact]
    public async Task The_fixture_pair_reports_exactly_the_documented_differences()
    {
        IntegrationDatabase.SkipWhenUnavailable();
        await using var dev = await IntegrationDatabase.FromFixtureAsync("dev.sql", "SchemaDiff_Dev", "Dev");
        await using var prod = await IntegrationDatabase.FromFixtureAsync("prod.sql", "SchemaDiff_Prod", "Prod");

        var result = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString);

        // tests/fixtures/expected.md
        Assert.Equal(
            [
                "Added SCHEMA [staging] ",
                "Added Procedure [dbo].[NewFeature] ",
                "Removed Procedure [dbo].[LegacyProc] ",
                "Changed Table [dbo].[Customer] columns,indexes",
                "Changed Procedure [dbo].[GetOrderTotal] body",
            ],
            result.Differences.Select(d => $"{d.Kind} {d.Key} {string.Join(',', d.ChangedParts)}"));

        // Sequences and synonyms are compared now and are equal.
        Assert.Contains(new ObjectKey("dbo", "OrderNumber", ObjectKind.Sequence), result.Source.Objects.Keys);
        Assert.Contains(new ObjectKey("dbo", "CustomerAlias", ObjectKind.Synonym), result.Source.Objects.Keys);
        Assert.Empty(result.Source.Report.FailedQueries);
    }

    [SkippableFact]
    public async Task Two_databases_from_the_same_script_are_equal_across_every_class()
    {
        IntegrationDatabase.SkipWhenUnavailable();
        await using var left = await IntegrationDatabase.CreateAsync("Left", CatalogExtractionTests.Script);
        await using var right = await IntegrationDatabase.CreateAsync("Right", CatalogExtractionTests.Script);

        var result = await SchemaDiffService.CompareAsync(left.ConnectionString, right.ConnectionString,
            SnapshotOptions.Default with { KeepDisplayScripts = true });

        Assert.Empty(result.Differences);
        Assert.StartsWith("CREATE TYPE [dbo].[IdList] AS TABLE (",
            result.Source.Objects[new ObjectKey("dbo", "IdList", ObjectKind.TableType)].DisplayScript);
        var kinds = new List<ObjectKind>
        {
            ObjectKind.Sequence, ObjectKind.Synonym, ObjectKind.DdlTrigger, ObjectKind.UserDefinedType,
            ObjectKind.TableType, ObjectKind.PartitionFunction, ObjectKind.PartitionScheme,
            ObjectKind.XmlSchemaCollection, ObjectKind.Role, ObjectKind.User,
            ObjectKind.LegacyRuleDefault, ObjectKind.Database,
        };
        // Express and LocalDB refuse plan guides, so the script only creates one on other editions.
        if (!await IntegrationDatabase.IsExpressEditionAsync()) kinds.Add(ObjectKind.PlanGuide);
        foreach (var kind in kinds)
        {
            Assert.Contains(result.Source.Objects.Keys, k => k.Kind == kind);
        }
    }

    [SkippableFact]
    public async Task A_change_in_each_new_class_is_reported_on_its_owner()
    {
        IntegrationDatabase.SkipWhenUnavailable();
        await using var source = await IntegrationDatabase.CreateAsync("Source", CatalogExtractionTests.Script);
        await using var target = await IntegrationDatabase.CreateAsync("Target", CatalogExtractionTests.Script);
        await target.ExecuteAsync("""
            ALTER SEQUENCE dbo.OrderNumber INCREMENT BY 10;
            GO
            GRANT INSERT ON dbo.Customer TO app_reader;
            GO
            DROP STATISTICS dbo.Customer.ST_Customer_Region_Name;
            GO
            EXEC sys.sp_updateextendedproperty N'Owner', N'finance', N'SCHEMA', N'app';
            GO
            ALTER ROLE app_reader DROP MEMBER app_user;
            GO
            ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 4;
            GO
            """);

        var result = await SchemaDiffService.CompareAsync(source.ConnectionString, target.ConnectionString);

        Assert.Equal(
            [
                "Changed SCHEMA [app] extendedProperties",
                "Changed Table [dbo].[Customer] permissions,statistics",
                "Changed Sequence [dbo].[OrderNumber] definition",
                "Changed ROLE [app_reader] members",
                "Changed DATABASE scopedConfiguration",
            ],
            result.Differences.Select(d => $"{d.Kind} {d.Key} {string.Join(',', d.ChangedParts)}"));
    }
}
