using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Parts of a table beyond columns, indexes and constraints: user statistics, XML and spatial indexes
/// and the full-text index. Each has its own canonical part, so the comparison can say which of them
/// changed, and its own structural definition for script generation.
/// </summary>
public class TableExtrasComparisonTests
{
    private const int TableId = 100;
    private static readonly ObjectKey Customer = TestFactory.Table("Customer");
    private static readonly SnapshotOptions WithScripts = SnapshotOptions.Default with { KeepDisplayScripts = true };

    private static ColumnRow Col(int id, string name, string type = "int") => new(
        TableId, id, name, "sys", type, 4, 10, 0, true, null, false, false, null, null, null, null, null, null, null);

    private static CatalogSet Table(Action<CatalogSet>? change = null)
    {
        var catalog = new CatalogSet
        {
            DatabaseName = "test",
            ServerName = "TESTSRV",
            Objects = [new ObjectRow(TableId, "dbo", "Customer", "U", DateTime.UnixEpoch, 0)],
            Columns = [Col(1, "Id"), Col(2, "Name", "nvarchar"), Col(3, "Email", "nvarchar"), Col(4, "Doc", "xml"), Col(5, "Shape", "geometry")],
            Indexes = [new IndexRow(TableId, 1, "PK_Customer", "CLUSTERED", true, true, false, 0, false, false, null)],
            IndexColumns = [new IndexColumnRow(TableId, 1, 1, 1, 1, false, false)],
            KeyConstraints = [new KeyConstraintRow(TableId, 1, "PK_Customer", "PK", false)],
        };
        change?.Invoke(catalog);
        return catalog;
    }

    private static DatabaseSnapshot Build(CatalogSet catalog, SnapshotOptions? options = null, ExtractionReport? report = null) =>
        SnapshotBuilder.Build(catalog, report ?? new ExtractionReport(), options ?? WithScripts);

    private static ObjectDiff SingleDiff(CatalogSet source, CatalogSet target, SnapshotOptions? options = null) =>
        Assert.Single(SchemaComparer.Compare(Build(source, options), Build(target, options)).Differences);

    // Statistics

    private static StatisticRow Stat(int statsId, string name, bool noRecompute = false, string? filter = null) =>
        new(TableId, statsId, name, noRecompute, filter, false);

    private static StatisticColumnRow StatCol(int statsId, int columnId, int ordinal) => new(TableId, statsId, ordinal, columnId);

    private static CatalogSet WithEmailStat(bool noRecompute = false, string? filter = null) => Table(c =>
    {
        c.Statistics = [Stat(2, "ST_Customer_Email", noRecompute, filter)];
        c.StatisticColumns = [StatCol(2, 3, 1)];
    });

    [Fact]
    public void Identical_statistics_are_equal()
    {
        Assert.Empty(SchemaComparer.Compare(Build(WithEmailStat()), Build(WithEmailStat())).Differences);
    }

    [Fact]
    public void Statistics_are_their_own_part_with_folded_column_names()
    {
        var snapshot = Build(WithEmailStat()).Objects[Customer];

        // Column references are lowercased like in the columns part, the statistic name keeps its casing.
        Assert.Equal("stat|ST_Customer_Email|cols=email|noRecompute=0|incremental=0", snapshot.PartCanonical["statistics"]);
    }

    [Fact]
    public void A_missing_statistic_changes_the_statistics_part()
    {
        Assert.Equal(["statistics"], SingleDiff(WithEmailStat(), Table()).ChangedParts);
    }

    [Fact]
    public void Column_order_inside_a_statistic_matters()
    {
        // The first column carries the histogram. (Name, Email) and (Email, Name) are different statistics.
        var source = Table(c => { c.Statistics = [Stat(2, "ST_Multi")]; c.StatisticColumns = [StatCol(2, 2, 1), StatCol(2, 3, 2)]; });
        var target = Table(c => { c.Statistics = [Stat(2, "ST_Multi")]; c.StatisticColumns = [StatCol(2, 3, 1), StatCol(2, 2, 2)]; });

        Assert.Equal(["statistics"], SingleDiff(source, target).ChangedParts);
    }

    [Fact]
    public void Norecompute_and_filter_differences_are_detected()
    {
        Assert.Single(SchemaComparer.Compare(Build(WithEmailStat(noRecompute: true)), Build(WithEmailStat())).Differences);
        Assert.Single(SchemaComparer.Compare(Build(WithEmailStat(filter: "([Id]>(0))")), Build(WithEmailStat())).Differences);
    }

    [Fact]
    public void Statistic_order_in_the_catalog_does_not_affect_the_hash()
    {
        var a = Table(c => { c.Statistics = [Stat(2, "ST_A"), Stat(3, "ST_B")]; c.StatisticColumns = [StatCol(2, 2, 1), StatCol(3, 3, 1)]; });
        var b = Table(c => { c.Statistics = [Stat(3, "ST_B"), Stat(2, "ST_A")]; c.StatisticColumns = [StatCol(3, 3, 1), StatCol(2, 2, 1)]; });

        Assert.Empty(SchemaComparer.Compare(Build(a), Build(b)).Differences);
    }

    [Fact]
    public void IgnoreStatistics_suppresses_the_difference_and_the_definitions()
    {
        var options = WithScripts with { IgnoreStatistics = true };

        Assert.Empty(SchemaComparer.Compare(Build(WithEmailStat(), options), Build(Table(), options)).Differences);
        Assert.Empty(Build(WithEmailStat(), options).Objects[Customer].StatisticsDefinitions!);
        Assert.False(SnapshotOptions.Default.IgnoreStatistics);
    }

    [Fact]
    public void Statistics_definitions_keep_the_real_column_names_for_scripting()
    {
        var definition = Assert.Single(Build(WithEmailStat(noRecompute: true)).Objects[Customer].StatisticsDefinitions!);

        Assert.Equal(("ST_Customer_Email", true, false), (definition.Name, definition.NoRecompute, definition.IsIncremental));
        Assert.Equal(["Email"], definition.Columns);
        Assert.Null(Build(WithEmailStat(), SnapshotOptions.Default).Objects[Customer].StatisticsDefinitions);
    }

    [Fact]
    public void A_statistic_without_readable_columns_is_not_kept_for_scripting()
    {
        var snapshot = Build(Table(c => c.Statistics = [Stat(2, "ST_Lost")]));

        Assert.Empty(snapshot.Objects[Customer].StatisticsDefinitions!);
    }

    [Fact]
    public void Unreadable_statistics_are_left_out_and_reported()
    {
        // A failed query must not read as "no statistics", that would drop the ones on the target.
        var report = new ExtractionReport();
        report.FailedQueries.Add("statistics");

        var unreadable = Build(WithEmailStat(), report: report);

        Assert.False(unreadable.Objects[Customer].Parts.ContainsKey("statistics"));
        Assert.Contains(report.Warnings, w => w.Contains("statistics", StringComparison.OrdinalIgnoreCase));
    }

    // XML and spatial indexes

    private static XmlIndexRow PrimaryXml() => new(TableId, 2, "PXML_Customer_Doc", null, null, null);

    private static XmlIndexRow SecondaryXml(string forType = "PATH") => new(TableId, 3, "SXML_Customer_Doc", 2, forType, "PXML_Customer_Doc");

    private static SpatialIndexRow Spatial(int? cells = 16, double xmax = 100) =>
        new(TableId, 4, "SIX_Customer_Shape", "GEOMETRY_GRID", 0, 0, xmax, 100, "MEDIUM", "MEDIUM", "MEDIUM", "MEDIUM", cells);

    private static IndexColumnRow Key(int indexId, int columnId) => new(TableId, indexId, 1, columnId, 1, false, false);

    private static CatalogSet WithXml(string forType = "PATH") => Table(c =>
    {
        c.XmlIndexes = [PrimaryXml(), SecondaryXml(forType)];
        c.IndexColumns.AddRange([Key(2, 4), Key(3, 4)]);
    });

    private static CatalogSet WithSpatial(int? cells = 16, double xmax = 100) => Table(c =>
    {
        c.SpatialIndexes = [Spatial(cells, xmax)];
        c.IndexColumns.Add(Key(4, 5));
    });

    [Fact]
    public void Xml_indexes_are_their_own_part()
    {
        var snapshot = Build(WithXml()).Objects[Customer];

        Assert.Equal(
            "xmlIdx|PXML_Customer_Doc|col=doc|primary=1|for=-|using=-\n" +
            "xmlIdx|SXML_Customer_Doc|col=doc|primary=0|for=PATH|using=PXML_Customer_Doc",
            snapshot.PartCanonical["xmlIndexes"]);
        Assert.Equal(["xmlIndexes"], SingleDiff(WithXml(), Table()).ChangedParts);
    }

    [Fact]
    public void A_secondary_type_difference_is_detected()
    {
        Assert.Equal(["xmlIndexes"], SingleDiff(WithXml("PATH"), WithXml("VALUE")).ChangedParts);
    }

    [Fact]
    public void An_orphan_secondary_without_a_readable_primary_is_skipped()
    {
        var snapshot = Build(Table(c =>
        {
            c.XmlIndexes = [new XmlIndexRow(TableId, 3, "SXML_Orphan", 99, null, null)];
            c.IndexColumns.Add(Key(3, 4));
        }));

        Assert.False(snapshot.Objects[Customer].Parts.ContainsKey("xmlIndexes"));
    }

    [Fact]
    public void Xml_index_definitions_are_kept_for_scripting()
    {
        var definitions = Build(WithXml()).Objects[Customer].XmlIndexes!;

        Assert.Equal(
            [new XmlIndexDefinition("PXML_Customer_Doc", "Doc", true, null, null),
             new XmlIndexDefinition("SXML_Customer_Doc", "Doc", false, "PATH", "PXML_Customer_Doc")],
            definitions);
    }

    [Fact]
    public void Spatial_indexes_are_their_own_part()
    {
        Assert.Equal(
            "spatialIdx|SIX_Customer_Shape|col=shape|using=GEOMETRY_GRID|box=0,0,100,100|grids=MEDIUM,MEDIUM,MEDIUM,MEDIUM|cells=16",
            Build(WithSpatial()).Objects[Customer].PartCanonical["spatialIndexes"]);
        Assert.Equal(["spatialIndexes"], SingleDiff(WithSpatial(), Table()).ChangedParts);
    }

    [Fact]
    public void Spatial_cells_and_bounding_box_differences_are_detected()
    {
        Assert.Equal(["spatialIndexes"], SingleDiff(WithSpatial(cells: 16), WithSpatial(cells: 32)).ChangedParts);
        Assert.Equal(["spatialIndexes"], SingleDiff(WithSpatial(xmax: 100), WithSpatial(xmax: 100.5)).ChangedParts);
    }

    [Fact]
    public void Fractional_coordinates_use_the_invariant_culture()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("tr-TR");
        try
        {
            Assert.Contains("box=0,0,10.75,100", Build(WithSpatial(xmax: 10.75)).Objects[Customer].PartCanonical["spatialIndexes"]);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    // Full-text index

    private static FullTextIndexRow FullText(string? keyIndex = "PK_Customer", string changeTracking = "AUTO", int? stoplistId = 0) =>
        new(TableId, keyIndex, "ftCatalog", true, changeTracking, stoplistId, null);

    private static CatalogSet WithFullText(string? keyIndex = "PK_Customer", string changeTracking = "AUTO", int? stoplistId = 0) => Table(c =>
    {
        c.FullTextIndexes = [FullText(keyIndex, changeTracking, stoplistId)];
        c.FullTextIndexColumns = [new FullTextIndexColumnRow(TableId, 2, 0, 1033)];
    });

    [Fact]
    public void Identical_full_text_indexes_are_equal()
    {
        Assert.Empty(SchemaComparer.Compare(Build(WithFullText()), Build(WithFullText())).Differences);
    }

    [Fact]
    public void A_missing_full_text_index_changes_the_full_text_part()
    {
        Assert.Equal(["fullText"], SingleDiff(WithFullText(), Table()).ChangedParts);
        Assert.Equal("ft|PK_Customer|catalog=ftCatalog|cols=name@1033|changeTracking=AUTO|stoplist=SYSTEM|enabled=1",
            Build(WithFullText()).Objects[Customer].PartCanonical["fullText"]);
    }

    [Fact]
    public void Change_tracking_and_stoplist_differences_are_detected()
    {
        Assert.Single(SchemaComparer.Compare(Build(WithFullText(changeTracking: "MANUAL")), Build(WithFullText())).Differences);
        Assert.Single(SchemaComparer.Compare(Build(WithFullText(stoplistId: null)), Build(WithFullText())).Differences);
    }

    [Fact]
    public void A_full_text_index_without_its_key_index_is_left_out()
    {
        // Half a canonical text would produce a false difference.
        var snapshot = Build(WithFullText(keyIndex: null)).Objects[Customer];

        Assert.False(snapshot.Parts.ContainsKey("fullText"));
        Assert.Null(snapshot.FullTextIndex);
    }

    [Fact]
    public void The_full_text_definition_is_kept_for_scripting()
    {
        var definition = Build(WithFullText()).Objects[Customer].FullTextIndex!;

        Assert.Equal(("PK_Customer", "ftCatalog", "AUTO", "SYSTEM", true),
            (definition.KeyIndexName, definition.CatalogName, definition.ChangeTracking, definition.Stoplist, definition.IsEnabled));
        Assert.Equal(new FullTextIndexColumn("Name", null, 1033), Assert.Single(definition.Columns));
    }
}
