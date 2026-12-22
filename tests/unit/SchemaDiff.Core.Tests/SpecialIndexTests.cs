using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Statistics, XML indexes and spatial indexes. A new table gets them after its CREATE TABLE, a
/// changed table drops and creates the ones whose definition differs.
/// </summary>
public class SpecialIndexTests
{
    private const string CreateTable = "CREATE TABLE [dbo].[Docs] ([Id] int NOT NULL, [Body] xml NULL, [Shape] geometry NULL);";

    private static readonly XmlIndexDefinition Primary = new("PXML_Docs", "Body", true, null, null);
    private static readonly XmlIndexDefinition Path = new("IXML_Docs_Path", "Body", false, "PATH", "PXML_Docs");
    private static readonly SpatialIndexDefinition Grid = new("SIX_Docs", "Shape", "GEOMETRY_GRID", 0, 0, 100, 100,
        "MEDIUM", "MEDIUM", "MEDIUM", "MEDIUM", 16);

    private static TableScriptResult Generate(DatabaseSnapshot source, DatabaseSnapshot target) =>
        TableScriptGenerator.Generate(FixtureCompare.Compare(source, target));

    private static ObjectSnapshot Docs(int hash, IReadOnlyList<XmlIndexDefinition>? xml = null,
        IReadOnlyList<SpatialIndexDefinition>? spatial = null, IReadOnlyList<StatisticsDefinition>? statistics = null)
    {
        var snapshot = Obj(Table("Docs"), (UInt128)hash, CreateTable, columns: [Column("Id", nullable: false)]);
        snapshot.XmlIndexes = xml ?? [];
        snapshot.SpatialIndexes = spatial ?? [];
        snapshot.StatisticsDefinitions = statistics ?? [];
        return snapshot;
    }

    private static int At(string sql, string text) => sql.IndexOf(text, StringComparison.Ordinal);

    [Fact]
    public void Primary_and_secondary_xml_index_statements()
    {
        Assert.Equal("CREATE PRIMARY XML INDEX [PXML_Docs] ON [dbo].[Docs] ([Body]);", SpecialIndexScript.Create("[dbo].[Docs]", Primary));
        Assert.Equal("CREATE XML INDEX [IXML_Docs_Path] ON [dbo].[Docs] ([Body]) USING XML INDEX [PXML_Docs] FOR PATH;",
            SpecialIndexScript.Create("[dbo].[Docs]", Path));
    }

    [Fact]
    public void Geometry_grid_has_a_bounding_box_grids_and_cells()
    {
        Assert.Equal(
            "CREATE SPATIAL INDEX [SIX_Docs] ON [dbo].[Docs] ([Shape]) USING GEOMETRY_GRID WITH (BOUNDING_BOX = (0, 0, 100, 100), " +
            "GRIDS = (LEVEL_1 = MEDIUM, LEVEL_2 = MEDIUM, LEVEL_3 = MEDIUM, LEVEL_4 = MEDIUM), CELLS_PER_OBJECT = 16);",
            SpecialIndexScript.Create("[dbo].[Docs]", Grid));
    }

    [Fact]
    public void Auto_grid_takes_no_grids_and_geography_no_bounding_box()
    {
        var auto = new SpatialIndexDefinition("SIX_Geo", "Place", "GEOGRAPHY_AUTO_GRID", 1, 2, 3, 4, "LOW", "LOW", "LOW", "LOW", 12);

        Assert.Equal("CREATE SPATIAL INDEX [SIX_Geo] ON [dbo].[Docs] ([Place]) USING GEOGRAPHY_AUTO_GRID WITH (CELLS_PER_OBJECT = 12);",
            SpecialIndexScript.Create("[dbo].[Docs]", auto));
    }

    [Fact]
    public void New_table_gets_statistics_and_special_indexes_after_its_create()
    {
        var statistic = new StatisticsDefinition("ST_Docs_Id", ["Id"], null, NoRecompute: true, IsIncremental: false);
        var sql = Generate(Database("dev", [Docs(1, [Path, Primary], [Grid], [statistic])]), Database("prod", [])).Sql;

        Assert.True(At(sql, "CREATE TABLE [dbo].[Docs]") < At(sql, "CREATE STATISTICS [ST_Docs_Id] ON [dbo].[Docs] ([Id]) WITH NORECOMPUTE;"));
        Assert.True(At(sql, "CREATE PRIMARY XML INDEX [PXML_Docs]") < At(sql, "CREATE XML INDEX [IXML_Docs_Path]"));
        Assert.Contains("CREATE SPATIAL INDEX [SIX_Docs]", sql);
    }

    [Fact]
    public void New_table_without_extras_is_unchanged()
    {
        var sql = Generate(Database("dev", [Docs(1)]), Database("prod", [])).Sql;

        Assert.Equal(CreateTable + Environment.NewLine + "GO" + Environment.NewLine + Environment.NewLine, sql);
    }

    [Fact]
    public void Added_xml_index_on_a_changed_table_is_created()
    {
        var sql = Generate(Database("dev", [Docs(1, [Primary])]), Database("prod", [Docs(2)])).Sql;

        Assert.Contains("CREATE PRIMARY XML INDEX [PXML_Docs] ON [dbo].[Docs] ([Body]);", sql);
        Assert.DoesNotContain("DROP INDEX", sql);
    }

    [Fact]
    public void Removed_special_indexes_are_dropped_secondary_first()
    {
        var sql = Generate(Database("dev", [Docs(1)]), Database("prod", [Docs(2, [Primary, Path], [Grid])])).Sql;

        Assert.True(At(sql, "DROP INDEX [IXML_Docs_Path] ON [dbo].[Docs];") < At(sql, "DROP INDEX [PXML_Docs] ON [dbo].[Docs];"));
        Assert.Contains("DROP INDEX [SIX_Docs] ON [dbo].[Docs];", sql);
    }

    [Fact]
    public void Changed_primary_xml_index_brings_its_secondaries_back()
    {
        var oldPrimary = Primary with { Column = "OldBody" };
        var sql = Generate(Database("dev", [Docs(1, [Primary, Path])]), Database("prod", [Docs(2, [oldPrimary, Path])])).Sql;

        Assert.Contains("DROP INDEX [PXML_Docs] ON [dbo].[Docs];", sql);
        Assert.True(At(sql, "CREATE PRIMARY XML INDEX [PXML_Docs]") < At(sql, "CREATE XML INDEX [IXML_Docs_Path]"));
    }

    [Fact]
    public void Changed_spatial_index_is_dropped_and_created()
    {
        var sql = Generate(Database("dev", [Docs(1, spatial: [Grid with { CellsPerObject = 8 }])]), Database("prod", [Docs(2, spatial: [Grid])])).Sql;

        Assert.True(At(sql, "DROP INDEX [SIX_Docs]") < At(sql, "CELLS_PER_OBJECT = 8"));
    }

    [Fact]
    public void Equal_special_indexes_write_nothing()
    {
        var source = Docs(1, [Primary], [Grid]).WithPart("fullText", "ft|a");
        var target = Docs(2, [Primary], [Grid]).WithPart("fullText", "ft|b");

        var script = Generate(Database("dev", [source]), Database("prod", [target]));

        Assert.Empty(script.Sql);
        Assert.Empty(script.Skipped);
    }
}
