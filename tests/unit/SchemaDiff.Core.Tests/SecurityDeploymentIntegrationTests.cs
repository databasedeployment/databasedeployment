using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Execution;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// The remaining object classes on a real server: users, roles, permissions, extended properties,
/// sequences, synonyms, partitioning, XML schema collections, XML and spatial indexes, statistics,
/// DDL triggers, plan guides and scoped configurations. The deployment brings prod in line with
/// dev and the rollback brings prod back. Full-text is not covered here because the test server
/// may run without the full-text feature, and the plan guide is left out on Express and LocalDB,
/// which refuse plan guides. Skipped unless SCHEMADIFF_TEST_SQL is set.
/// </summary>
public class SecurityDeploymentIntegrationTests
{
    private static readonly SnapshotOptions WithScripts = new() { KeepDisplayScripts = true };

    private const string DevExtras = """
        CREATE USER app_user WITHOUT LOGIN WITH DEFAULT_SCHEMA = sales;
        CREATE ROLE app_readers;
        ALTER ROLE app_readers ADD MEMBER app_user;
        ALTER ROLE db_datareader ADD MEMBER app_user;
        GRANT SELECT ON SCHEMA::sales TO app_readers;
        GRANT EXECUTE ON OBJECT::dbo.GetCustomer TO app_user;
        DENY SELECT ON OBJECT::dbo.Customer (Email) TO app_user;
        GRANT VIEW DEFINITION TO app_readers;
        EXEC sys.sp_addextendedproperty N'MS_Description', N'People who buy', N'SCHEMA', N'dbo', N'TABLE', N'Customer';
        EXEC sys.sp_addextendedproperty N'MS_Description', N'Where invoices go', N'SCHEMA', N'dbo', N'TABLE', N'Customer', N'COLUMN', N'Email';
        EXEC sys.sp_addextendedproperty N'MS_Description', N'Order data', N'SCHEMA', N'sales';
        EXEC sys.sp_addextendedproperty N'Version', N'2.0';
        EXEC sys.sp_addextendedproperty N'MS_Description', N'Read only access', N'USER', N'app_readers';
        GO
        CREATE PARTITION FUNCTION pfYear (int) AS RANGE RIGHT FOR VALUES (2024, 2025);
        GO
        CREATE PARTITION SCHEME psYear AS PARTITION pfYear ALL TO ([PRIMARY]);
        GO
        CREATE TABLE dbo.Archive (Id int NOT NULL, Yr int NOT NULL, CONSTRAINT PK_Archive PRIMARY KEY (Id, Yr)) ON psYear (Yr);
        GO
        CREATE XML SCHEMA COLLECTION dbo.NoteSchema AS N'<xsd:schema xmlns:xsd="http://www.w3.org/2001/XMLSchema"><xsd:element name="note" type="xsd:string"/></xsd:schema>';
        GO
        CREATE TABLE dbo.Note (Id int NOT NULL CONSTRAINT PK_Note PRIMARY KEY, Body xml (CONTENT dbo.NoteSchema) NULL, Shape geometry NULL);
        GO
        CREATE PRIMARY XML INDEX PXML_Note ON dbo.Note (Body);
        GO
        CREATE XML INDEX IXML_Note_Path ON dbo.Note (Body) USING XML INDEX PXML_Note FOR PATH;
        GO
        CREATE SPATIAL INDEX SIX_Note ON dbo.Note (Shape) USING GEOMETRY_GRID WITH (BOUNDING_BOX = (0, 0, 100, 100));
        GO
        CREATE STATISTICS ST_Note_Id ON dbo.Note (Id) WITH NORECOMPUTE;
        CREATE STATISTICS ST_Customer_Name ON dbo.Customer (Name);
        GO
        CREATE SEQUENCE dbo.InvoiceNumber AS int START WITH 1 INCREMENT BY 1;
        ALTER SEQUENCE dbo.OrderNumber INCREMENT BY 5;
        GO
        CREATE SYNONYM dbo.OrderAlias FOR sales.[Order];
        GO
        CREATE TRIGGER trg_ddl_audit ON DATABASE FOR CREATE_TABLE AS BEGIN SET NOCOUNT ON; END
        GO
        DISABLE TRIGGER trg_ddl_audit ON DATABASE;
        GO
        CREATE PROCEDURE dbo.CustomerCount AS SELECT COUNT(*) AS Total FROM dbo.Customer;
        GO
        IF CAST(SERVERPROPERTY('EngineEdition') AS int) <> 4
        EXEC sys.sp_create_plan_guide @name = N'pg_CustomerCount', @stmt = N'SELECT COUNT(*) AS Total FROM dbo.Customer',
            @type = N'OBJECT', @module_or_batch = N'dbo.CustomerCount', @params = NULL, @hints = N'OPTION (MAXDOP 1)';
        """;

    private const string ProdExtras = """
        CREATE USER old_user WITHOUT LOGIN;
        CREATE ROLE old_role AUTHORIZATION old_user;
        ALTER ROLE old_role ADD MEMBER old_user;
        GRANT SELECT ON OBJECT::dbo.AuditLog TO old_user;
        EXEC sys.sp_addextendedproperty N'MS_Description', N'Old text', N'SCHEMA', N'dbo', N'TABLE', N'AuditLog';
        GO
        CREATE SYNONYM dbo.LegacyAlias FOR dbo.AuditLog;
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

    private static async Task Apply(string connectionString, string sql)
    {
        var run = new ExecutionRun();
        await ScriptExecutor.RunAsync(connectionString, sql, run, CancellationToken.None);
        Assert.True(run.Success, string.Join(Environment.NewLine, run.MessagesFrom(0).Select(m => $"{m.Kind}: {m.Text}")) + Environment.NewLine + sql);
    }

    private static string Describe(CompareResult result) => string.Join(Environment.NewLine, result.Differences.Select(d =>
        $"{d.Kind} {d.Key} {string.Join("/", d.ChangedParts)}"));

    [SkippableFact]
    public async Task Deployment_and_rollback_cover_the_remaining_object_classes()
    {
        var (dev, prod) = Fixtures("objects");
        using var _ = dev;
        using var __ = prod;
        dev.Execute(DevExtras);
        prod.Execute(ProdExtras);

        var original = await SchemaDiffService.CaptureAsync(prod.ConnectionString, WithScripts);
        var result = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, WithScripts);
        var deployment = DeploymentScriptBuilder.Build(result, new DeploymentOptions { DropRemovedTypes = true });
        var rollback = RollbackScriptBuilder.Build(result, deployment);

        Assert.Empty(deployment.OutOfScope);
        await Apply(prod.ConnectionString, deployment.Sql);

        // ALTER TABLE ADD puts Phone last on prod, which SQL Server cannot reorder.
        var after = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, WithScripts with { IgnoreColumnOrder = true });
        Assert.True(after.Differences.Count == 0, Describe(after));

        await Apply(prod.ConnectionString, rollback.Sql);
        var restored = SchemaComparer.Compare(original, await SchemaDiffService.CaptureAsync(prod.ConnectionString, WithScripts));
        Assert.True(restored.Differences.Count == 0, Describe(restored));
    }

    [SkippableFact]
    public async Task Scoped_configuration_is_set_after_the_commit()
    {
        var (dev, prod) = Fixtures("settings");
        using var _ = dev;
        using var __ = prod;
        dev.Execute("ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 2;");

        var result = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, WithScripts);
        var deployment = DeploymentScriptBuilder.Build(result);
        Assert.True(deployment.HasStepsOutsideTransaction);
        await Apply(prod.ConnectionString, deployment.Sql);

        Assert.Equal("2", prod.Scalar<string>("SELECT CONVERT(nvarchar(10), value) FROM sys.database_scoped_configurations WHERE name = N'MAXDOP';"));
        var after = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, WithScripts with { IgnoreColumnOrder = true });
        Assert.True(after.Differences.Count == 0, Describe(after));
    }
}
