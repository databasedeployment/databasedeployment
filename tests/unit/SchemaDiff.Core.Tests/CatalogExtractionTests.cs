using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Runs the catalog extraction against a real SQL Server and checks that every object class beyond
/// tables and modules comes back with the details the comparison needs. The database is created by
/// the test class and dropped afterwards. Skipped when SCHEMADIFF_TEST_SQL is not set.
/// </summary>
public class CatalogExtractionTests(CatalogExtractionTests.Extracted extracted)
    : IClassFixture<CatalogExtractionTests.Extracted>
{
    // Full-text objects are not created here because the Linux SQL Server image ships without
    // Full-Text Search. Their queries still run and must not fail.
    // Express and LocalDB refuse plan guides, so the plan guide is only created on other editions.
    internal const string Script = """
        CREATE SCHEMA app;
        GO
        CREATE TABLE dbo.Customer (
            Id int NOT NULL CONSTRAINT PK_Customer PRIMARY KEY,
            Name nvarchar(100) NULL,
            Region int NOT NULL,
            Doc xml NULL,
            Shape geometry NULL);
        GO
        CREATE PRIMARY XML INDEX PXML_Customer_Doc ON dbo.Customer (Doc);
        GO
        CREATE XML INDEX SXML_Customer_Doc_Path ON dbo.Customer (Doc)
            USING XML INDEX PXML_Customer_Doc FOR PATH;
        GO
        CREATE SPATIAL INDEX SIX_Customer_Shape ON dbo.Customer (Shape) USING GEOMETRY_GRID
            WITH (BOUNDING_BOX = (0, 0, 100, 100), GRIDS = (LOW, MEDIUM, HIGH, LOW), CELLS_PER_OBJECT = 16);
        GO
        CREATE STATISTICS ST_Customer_Region_Name ON dbo.Customer (Region, Name) WITH NORECOMPUTE;
        GO
        CREATE SEQUENCE dbo.OrderNumber AS bigint
            START WITH 1000 INCREMENT BY 5 MINVALUE 1000 MAXVALUE 999999 CYCLE CACHE 20;
        GO
        CREATE SYNONYM app.CustomerAlias FOR dbo.Customer;
        GO
        CREATE TYPE dbo.Amount FROM decimal(19,4) NOT NULL;
        GO
        CREATE TYPE dbo.IdList AS TABLE (
            Id int NOT NULL PRIMARY KEY,
            Label nvarchar(20) NULL DEFAULT (N'x'),
            CHECK (Id > 0));
        GO
        CREATE PROCEDURE dbo.UseList @ids dbo.IdList READONLY, @limit int
        AS SELECT Id FROM @ids WHERE Id < @limit;
        GO
        CREATE PARTITION FUNCTION pfYear (int) AS RANGE RIGHT FOR VALUES (2024, 2025);
        GO
        CREATE PARTITION SCHEME psYear AS PARTITION pfYear ALL TO ([PRIMARY]);
        GO
        CREATE XML SCHEMA COLLECTION dbo.OrderSchema AS N'<xsd:schema xmlns:xsd="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:orders"><xsd:element name="order" type="xsd:string"/></xsd:schema>';
        GO
        CREATE TRIGGER trg_DdlAudit ON DATABASE FOR CREATE_TABLE AS BEGIN SET NOCOUNT ON; END;
        GO
        CREATE ROLE app_reader;
        CREATE USER app_user WITHOUT LOGIN WITH DEFAULT_SCHEMA = app;
        ALTER ROLE app_reader ADD MEMBER app_user;
        ALTER ROLE db_datareader ADD MEMBER app_user;
        GRANT SELECT ON dbo.Customer TO app_reader;
        GRANT SELECT ON dbo.Customer (Name) TO app_user;
        DENY DELETE ON dbo.Customer TO app_user;
        GRANT EXECUTE ON SCHEMA::app TO app_reader;
        GRANT VIEW DEFINITION TO app_reader;
        GO
        EXEC sys.sp_addextendedproperty @name = N'MS_Description', @value = N'Catalog test database';
        EXEC sys.sp_addextendedproperty N'MS_Description', N'Customers', N'SCHEMA', N'dbo', N'TABLE', N'Customer';
        EXEC sys.sp_addextendedproperty N'MS_Description', N'Display name', N'SCHEMA', N'dbo', N'TABLE', N'Customer', N'COLUMN', N'Name';
        EXEC sys.sp_addextendedproperty N'Owner', N'sales', N'SCHEMA', N'app';
        EXEC sys.sp_addextendedproperty N'MS_Description', N'Ids to read', N'SCHEMA', N'dbo', N'PROCEDURE', N'UseList', N'PARAMETER', N'@ids';
        EXEC sys.sp_addextendedproperty N'MS_Description', N'Application user', N'USER', N'app_user';
        EXEC sys.sp_addextendedproperty N'MS_Description', N'Primary key', N'SCHEMA', N'dbo', N'TABLE', N'Customer', N'INDEX', N'PK_Customer';
        GO
        CREATE RULE dbo.PositiveRule AS @value > 0;
        GO
        CREATE DEFAULT dbo.ZeroDefault AS 0;
        GO
        IF CAST(SERVERPROPERTY('EngineEdition') AS int) <> 4
        EXEC sp_create_plan_guide
            @name = N'PG_UseList',
            @stmt = N'SELECT Id FROM @ids WHERE Id < @limit;',
            @type = N'OBJECT',
            @module_or_batch = N'dbo.UseList',
            @params = NULL,
            @hints = N'OPTION (MAXDOP 1)';
        GO
        ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 2;
        GO
        """;

    private static readonly string[] NewQueries =
    [
        "synonyms", "sequences", "ddlTriggers", "userDefinedTypes", "tableTypes", "tableTypeColumns",
        "tableTypeDependents", "tableTypeIndexes", "tableTypeIndexColumns", "tableTypeChecks",
        "partitionFunctions", "partitionRangeValues", "partitionSchemes", "partitionSchemeFiles",
        "xmlSchemaNamespaces", "xmlSchemaContent", "xmlIndexes", "spatialIndexes", "statistics",
        "statisticColumns", "fullTextCatalogs", "fullTextStoplists", "fullTextStopwords",
        "fullTextIndexes", "fullTextIndexColumns", "roles", "roleMembers", "users", "permissions",
        "parameters", "extendedProperties", "planGuides", "databaseScopedConfigurations",
        "legacyRuleDefaults",
    ];

    /// <summary>Creates the database and extracts it once for the whole class.</summary>
    public sealed class Extracted : IAsyncLifetime
    {
        internal CatalogSet Catalog { get; private set; } = new();
        internal ExtractionReport Report { get; private set; } = new();
        internal bool Express { get; private set; }

        public async Task InitializeAsync()
        {
            if (IntegrationDatabase.ServerConnectionString is null) return;
            Express = await IntegrationDatabase.IsExpressEditionAsync();
            await using var database = await IntegrationDatabase.CreateAsync("Catalog", Script);
            (Catalog, Report) = await new CatalogExtractor().ExtractAsync(database.ConnectionString);
        }

        public Task DisposeAsync() => Task.CompletedTask;
    }

    private (CatalogSet Catalog, ExtractionReport Report) Extract()
    {
        IntegrationDatabase.SkipWhenUnavailable();
        return (extracted.Catalog, extracted.Report);
    }

    private static int ObjectId(CatalogSet catalog, string name) =>
        catalog.Objects.Single(o => o.Name == name).ObjectId;

    private static int ColumnId(CatalogSet catalog, string table, string column) =>
        catalog.Columns.Single(c => c.ObjectId == ObjectId(catalog, table) && c.Name == column).ColumnId;

    [SkippableFact]
    public void Every_new_query_runs_without_failing()
    {
        var (_, report) = Extract();

        Assert.Empty(report.FailedQueries);
        Assert.All(NewQueries, name => Assert.True(report.QueryTimings.ContainsKey(name), $"{name} did not run"));
    }

    [SkippableFact]
    public void Sequences_synonyms_and_ddl_triggers_are_read()
    {
        var (catalog, _) = Extract();

        var synonym = Assert.Single(catalog.Synonyms);
        Assert.Equal("[dbo].[Customer]", synonym.BaseObjectName);

        var sequence = Assert.Single(catalog.Sequences);
        Assert.Equal("bigint", sequence.TypeName);
        Assert.Equal(("1000", "5", "1000", "999999"),
            (sequence.StartValue, sequence.Increment, sequence.MinValue, sequence.MaxValue));
        Assert.True(sequence.IsCycling);
        Assert.Equal(20, sequence.CacheSize);

        var trigger = Assert.Single(catalog.DdlTriggers);
        Assert.Equal("trg_DdlAudit", trigger.Name);
        Assert.Contains("FOR CREATE_TABLE", trigger.Definition, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public void Alias_and_table_types_are_read_with_their_parts()
    {
        var (catalog, _) = Extract();

        var alias = Assert.Single(catalog.UserDefinedTypes);
        Assert.Equal(("Amount", "decimal", (byte)19, (byte)4, false),
            (alias.Name, alias.BaseType, alias.Precision, alias.Scale, alias.IsNullable));

        var type = Assert.Single(catalog.TableTypes);
        Assert.Equal("IdList", type.Name);
        Assert.Equal(["Id", "Label"],
            catalog.TableTypeColumns.Where(c => c.ObjectId == type.TypeTableObjectId)
                .OrderBy(c => c.ColumnId).Select(c => c.Name));
        Assert.Equal("(N'x')", catalog.TableTypeColumns.Single(c => c.Name == "Label").DefaultDefinition);

        var key = Assert.Single(catalog.TableTypeIndexes);
        Assert.True(key.IsPrimaryKey);
        Assert.True(key.ConstraintIsSystemNamed);
        Assert.Single(catalog.TableTypeIndexColumns, c => c.IndexId == key.IndexId);
        Assert.Contains("[Id]>(0)", Assert.Single(catalog.TableTypeChecks).Definition);

        var dependent = Assert.Single(catalog.TableTypeDependents);
        Assert.Equal(ObjectId(catalog, "UseList"), dependent.ObjectId);
    }

    [SkippableFact]
    public void Partition_functions_and_schemes_are_read_in_order()
    {
        var (catalog, _) = Extract();

        var function = Assert.Single(catalog.PartitionFunctions);
        Assert.Equal(("pfYear", true, "int"), (function.Name, function.BoundaryOnRight, function.InputType));
        Assert.Equal(["2024", "2025"], catalog.PartitionRangeValues.OrderBy(v => v.BoundaryId).Select(v => v.Value));

        var scheme = Assert.Single(catalog.PartitionSchemes);
        Assert.Equal(("psYear", "pfYear"), (scheme.Name, scheme.FunctionName));
        // Three partitions plus the filegroup marked NEXT USED.
        var files = catalog.PartitionSchemeFiles.Where(f => f.SchemeId == scheme.SchemeId).ToList();
        Assert.Equal(4, files.Count);
        Assert.All(files, f => Assert.Equal("PRIMARY", f.Filegroup));
    }

    [SkippableFact]
    public void Xml_schema_collections_and_special_indexes_are_read()
    {
        var (catalog, _) = Extract();

        var collection = Assert.Single(catalog.XmlSchemaCollections, c => c.Name == "OrderSchema");
        Assert.Contains(catalog.XmlSchemaNamespaces, n => n.CollectionId == collection.CollectionId && n.Namespace == "urn:orders");
        Assert.Contains("targetNamespace=\"urn:orders\"",
            catalog.XmlSchemaContents.Single(c => c.CollectionId == collection.CollectionId).Content);

        var primary = Assert.Single(catalog.XmlIndexes, x => x.UsingXmlIndexId is null);
        var secondary = Assert.Single(catalog.XmlIndexes, x => x.UsingXmlIndexId is not null);
        Assert.Equal("PXML_Customer_Doc", primary.Name);
        Assert.Equal(("PATH", "PXML_Customer_Doc"), (secondary.SecondaryType, secondary.PrimaryIndexName));

        var spatial = Assert.Single(catalog.SpatialIndexes);
        Assert.Equal("GEOMETRY_GRID", spatial.TessellationScheme);
        Assert.Equal((0d, 0d, 100d, 100d),
            (spatial.BoundingXMin, spatial.BoundingYMin, spatial.BoundingXMax, spatial.BoundingYMax));
        Assert.Equal(("LOW", "MEDIUM", "HIGH", "LOW"), (spatial.Level1, spatial.Level2, spatial.Level3, spatial.Level4));
        Assert.Equal(16, spatial.CellsPerObject);
    }

    [SkippableFact]
    public void User_statistics_keep_their_column_order()
    {
        var (catalog, _) = Extract();

        var statistic = Assert.Single(catalog.Statistics);
        Assert.Equal("ST_Customer_Region_Name", statistic.Name);
        Assert.True(statistic.NoRecompute);
        Assert.Equal(
            [ColumnId(catalog, "Customer", "Region"), ColumnId(catalog, "Customer", "Name")],
            catalog.StatisticColumns.Where(c => c.StatsId == statistic.StatsId)
                .OrderBy(c => c.StatsColumnId).Select(c => c.ColumnId));
    }

    [SkippableFact]
    public void Roles_users_and_permissions_are_read_by_name()
    {
        var (catalog, _) = Extract();

        var reader = Assert.Single(catalog.Roles, r => r.Name == "app_reader");
        Assert.False(reader.IsFixed);
        Assert.Equal("dbo", reader.Owner);
        Assert.True(catalog.Roles.Single(r => r.Name == "db_datareader").IsFixed);
        Assert.DoesNotContain(catalog.Roles, r => r.Name == "public");
        Assert.Contains(new RoleMemberRow(reader.PrincipalId, "app_user"), catalog.RoleMembers);

        var user = Assert.Single(catalog.Users);
        Assert.Equal(("app_user", "S", "app"), (user.Name, user.Type, user.DefaultSchema));

        var customer = ObjectId(catalog, "Customer");
        Assert.Contains(new PermissionRow(1, customer, 0, "SELECT", "GRANT", "app_reader"), catalog.Permissions);
        Assert.Contains(new PermissionRow(1, customer, ColumnId(catalog, "Customer", "Name"), "SELECT", "GRANT", "app_user"),
            catalog.Permissions);
        Assert.Contains(new PermissionRow(1, customer, 0, "DELETE", "DENY", "app_user"), catalog.Permissions);
        Assert.Contains(catalog.Permissions, p => p is { Class: 3, PermissionName: "EXECUTE", Grantee: "app_reader" });
        Assert.Contains(catalog.Permissions, p => p is { Class: 0, PermissionName: "VIEW DEFINITION", Grantee: "app_reader" });
    }

    [SkippableFact]
    public void Extended_properties_of_every_class_are_read()
    {
        var (catalog, _) = Extract();

        Assert.Equal([0, 1, 2, 3, 4, 7], catalog.ExtendedProperties.Select(p => (int)p.Class).Distinct().Order());
        Assert.Contains(catalog.ExtendedProperties,
            p => p is { Class: 1, MinorId: > 0, Value: "Display name" });

        var parameter = catalog.ExtendedProperties.Single(p => p.Class == 2);
        Assert.Contains(catalog.Parameters,
            p => p.ObjectId == parameter.MajorId && p.ParameterId == parameter.MinorId && p.Name == "@ids");
    }

    [SkippableFact]
    public void Plan_guides_settings_and_legacy_objects_are_read()
    {
        var (catalog, _) = Extract();

        if (extracted.Express)
        {
            Assert.Empty(catalog.PlanGuides);
        }
        else
        {
            var guide = Assert.Single(catalog.PlanGuides);
            Assert.Equal(("PG_UseList", "OBJECT", "dbo", "UseList", "OPTION (MAXDOP 1)"),
                (guide.Name, guide.ScopeType, guide.ScopeSchema, guide.ScopeObject, guide.Hints));
        }

        var maxdop = Assert.Single(catalog.DatabaseScopedConfigurations, c => c.Name == "MAXDOP");
        Assert.Equal("2", maxdop.Value);

        Assert.Equal(["PositiveRule:R", "ZeroDefault:D"],
            catalog.LegacyRuleDefaults.OrderBy(r => r.Name).Select(r => $"{r.Name}:{r.Type}"));
        Assert.Contains("@value > 0", catalog.LegacyRuleDefaults.Single(r => r.Type == "R").Definition);
    }
}
