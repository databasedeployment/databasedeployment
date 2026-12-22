using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Full-text catalogs, stoplists and indexes. They are scripted around the transaction: changed
/// indexes are dropped before it and everything is created after it.
/// </summary>
public class FullTextTests
{
    private static ObjectKey Catalog(string name) => new(string.Empty, name, ObjectKind.FullTextCatalog);

    private static ObjectKey Stoplist(string name) => new(string.Empty, name, ObjectKind.FullTextStoplist);

    private static FullTextIndexDefinition Index(string changeTracking = "AUTO", string stoplist = "SYSTEM", bool enabled = true,
        params FullTextIndexColumn[] columns) =>
        new("PK_Docs", "DocsCatalog", columns.Length > 0 ? columns : [new FullTextIndexColumn("Body", null, 1033)],
            changeTracking, stoplist, enabled);

    private static ObjectSnapshot Docs(int hash, FullTextIndexDefinition? index, string? create = null)
    {
        var snapshot = Obj(Table("Docs"), (UInt128)hash, create, columns: [Column("Id", nullable: false), Column("Body", "nvarchar", -1)]);
        snapshot.FullTextIndex = index;
        if (index is not null) snapshot.WithPart("fullText", $"ft|{index.KeyIndexName}|{index.ChangeTracking}|{index.Stoplist}|{index.IsEnabled}");
        return snapshot;
    }

    private static CompareResult Compare(DatabaseSnapshot source, DatabaseSnapshot target) => FixtureCompare.Compare(source, target);

    [Fact]
    public void Index_statement_names_columns_key_index_catalog_and_options()
    {
        var index = Index("MANUAL", "Words", true,
            new FullTextIndexColumn("Body", null, 1033), new FullTextIndexColumn("File", "Extension", 0));

        Assert.Equal(
            "CREATE FULLTEXT INDEX ON [dbo].[Docs] ([Body] LANGUAGE 1033, [File] TYPE COLUMN [Extension]) KEY INDEX [PK_Docs] " +
            "ON [DocsCatalog] WITH (CHANGE_TRACKING = MANUAL, STOPLIST = [Words]);",
            FullTextScript.Create("[dbo].[Docs]", index));
    }

    [Fact]
    public void New_table_gets_its_index_after_the_transaction()
    {
        var result = Compare(Database("dev", [Docs(1, Index(), "CREATE TABLE [dbo].[Docs] ([Id] int NOT NULL);")]), Database("prod", []));

        Assert.Empty(FullTextScriptGenerator.Before(result).Sql);
        Assert.Contains("CREATE FULLTEXT INDEX ON [dbo].[Docs]", FullTextScriptGenerator.After(result).Sql);
    }

    [Fact]
    public void Disabled_index_is_disabled_after_create()
    {
        var sql = FullTextScriptGenerator.After(Compare(Database("dev", [Docs(1, Index(enabled: false))]), Database("prod", [Docs(2, null)]))).Sql;

        Assert.True(sql.IndexOf("CREATE FULLTEXT INDEX", StringComparison.Ordinal)
                    < sql.IndexOf("ALTER FULLTEXT INDEX ON [dbo].[Docs] DISABLE;", StringComparison.Ordinal));
    }

    [Fact]
    public void Changed_definition_is_dropped_before_and_created_after()
    {
        var result = Compare(Database("dev", [Docs(1, Index("MANUAL"))]), Database("prod", [Docs(2, Index("AUTO"))]));

        Assert.Contains("DROP FULLTEXT INDEX ON [dbo].[Docs];", FullTextScriptGenerator.Before(result).Sql);
        Assert.Contains("CHANGE_TRACKING = MANUAL", FullTextScriptGenerator.After(result).Sql);
    }

    [Fact]
    public void Only_a_state_change_is_enabled_or_disabled_in_place()
    {
        var result = Compare(Database("dev", [Docs(1, Index(enabled: true))]), Database("prod", [Docs(2, Index(enabled: false))]));

        Assert.Empty(FullTextScriptGenerator.Before(result).Sql);
        Assert.Contains("ALTER FULLTEXT INDEX ON [dbo].[Docs] ENABLE;", FullTextScriptGenerator.After(result).Sql);
    }

    [Fact]
    public void Removed_index_on_a_table_that_stays_is_dropped()
    {
        var result = Compare(Database("dev", [Docs(1, null)]), Database("prod", [Docs(2, Index())]));

        Assert.Contains("DROP FULLTEXT INDEX ON [dbo].[Docs];", FullTextScriptGenerator.Before(result).Sql);
        Assert.Empty(FullTextScriptGenerator.After(result).Sql);
    }

    [Fact]
    public void Index_is_rebuilt_when_its_key_index_changes()
    {
        var source = Docs(1, Index());
        source.IndexDefinitions = [new IndexDefinition("PK_Docs", true, false, true, "CLUSTERED", false, [new IndexKeyColumn("Id", false)], [], null)];
        var target = Docs(2, Index());
        target.IndexDefinitions = [new IndexDefinition("PK_Docs", true, false, true, "NONCLUSTERED", false, [new IndexKeyColumn("Id", false)], [], null)];

        var result = Compare(Database("dev", [source]), Database("prod", [target]));

        Assert.Contains("DROP FULLTEXT INDEX", FullTextScriptGenerator.Before(result).Sql);
        Assert.Contains("CREATE FULLTEXT INDEX", FullTextScriptGenerator.After(result).Sql);
    }

    [Fact]
    public void Index_is_rebuilt_when_a_full_text_column_changes()
    {
        var source = Docs(1, Index());
        source.Columns = [Column("Id", nullable: false), Column("Body", "nvarchar", 2000)];

        var result = Compare(Database("dev", [source]), Database("prod", [Docs(2, Index())]));

        Assert.Contains("DROP FULLTEXT INDEX", FullTextScriptGenerator.Before(result).Sql);
    }

    [Fact]
    public void Catalogs_and_stoplists_come_before_the_indexes()
    {
        var catalog = Obj(Catalog("DocsCatalog"), 1).WithPart("definition", "ftcatalog|accent=0|default=0")
            .WithScript("CREATE FULLTEXT CATALOG [DocsCatalog]\n    WITH ACCENT_SENSITIVITY = OFF;");
        var stoplist = Obj(Stoplist("Words"), 2).WithPart("definition", "ftstoplist|words=1033:foo")
            .WithScript("CREATE FULLTEXT STOPLIST [Words];\nALTER FULLTEXT STOPLIST [Words] ADD N'foo' LANGUAGE 1033;");

        var sql = FullTextScriptGenerator.After(Compare(Database("dev", [catalog, stoplist, Docs(3, Index())]), Database("prod", [Docs(4, null)]))).Sql;

        Assert.Contains("IF NOT EXISTS (SELECT 1 FROM sys.fulltext_stoplists WHERE name = N'Words')", sql);
        Assert.True(sql.IndexOf("CREATE FULLTEXT STOPLIST", StringComparison.Ordinal) < sql.IndexOf("CREATE FULLTEXT CATALOG", StringComparison.Ordinal));
        Assert.True(sql.IndexOf("CREATE FULLTEXT CATALOG", StringComparison.Ordinal) < sql.IndexOf("CREATE FULLTEXT INDEX", StringComparison.Ordinal));
    }

    [Fact]
    public void Changed_stoplist_adds_and_drops_words()
    {
        var source = Obj(Stoplist("Words"), 1);
        source.Stopwords = [new StopwordDefinition("foo", 1033), new StopwordDefinition("bar", 1033)];
        var target = Obj(Stoplist("Words"), 2);
        target.Stopwords = [new StopwordDefinition("foo", 1033), new StopwordDefinition("old", 1031)];

        var sql = FullTextScriptGenerator.After(Compare(Database("dev", [source]), Database("prod", [target]))).Sql;

        Assert.Contains("ALTER FULLTEXT STOPLIST [Words] ADD N'bar' LANGUAGE 1033;", sql);
        Assert.Contains("ALTER FULLTEXT STOPLIST [Words] DROP N'old' LANGUAGE 1031;", sql);
        Assert.DoesNotContain("N'foo'", sql);
    }

    [Fact]
    public void Changed_catalog_is_rebuilt_or_made_default()
    {
        var source = Obj(Catalog("C"), 1).WithPart("definition", "ftcatalog|accent=1|default=1");
        var target = Obj(Catalog("C"), 2).WithPart("definition", "ftcatalog|accent=0|default=0");

        var sql = FullTextScriptGenerator.After(Compare(Database("dev", [source]), Database("prod", [target]))).Sql;

        Assert.Contains("ALTER FULLTEXT CATALOG [C] REBUILD WITH ACCENT_SENSITIVITY = ON;", sql);
        Assert.Contains("ALTER FULLTEXT CATALOG [C] AS DEFAULT;", sql);
    }

    [Fact]
    public void Removed_catalog_is_dropped_after_the_index_changes_unless_drops_are_off()
    {
        var result = Compare(Database("dev", [Docs(1, Index())]), Database("prod", [Docs(2, null), Obj(Catalog("Old"), 3)]));

        var sql = FullTextScriptGenerator.After(result).Sql;
        Assert.True(sql.IndexOf("CREATE FULLTEXT INDEX", StringComparison.Ordinal) < sql.IndexOf("DROP FULLTEXT CATALOG [Old];", StringComparison.Ordinal));

        var off = FullTextScriptGenerator.After(result, includeDrops: false);
        Assert.DoesNotContain("DROP FULLTEXT CATALOG", off.Sql);
        Assert.Contains(off.Skipped, s => s.Key == Catalog("Old"));
    }
}
