using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Objects without a schema or outside sys.objects: the synthetic database object with its scoped
/// configurations, plan guides, DDL triggers, full-text catalogs and stoplists, XML schema
/// collections and legacy rules and defaults.
/// </summary>
public class DatabaseLevelComparisonTests
{
    private static readonly SnapshotOptions WithScripts = SnapshotOptions.Default with { KeepDisplayScripts = true };

    private static DatabaseSnapshot Build(CatalogSet catalog, SnapshotOptions? options = null) =>
        SnapshotBuilder.Build(catalog, new ExtractionReport(), options ?? WithScripts);

    private static CompareResult Compare(CatalogSet source, CatalogSet target, SnapshotOptions? options = null) =>
        SchemaComparer.Compare(Build(source, options), Build(target, options));

    // The database object

    [Fact]
    public void Different_database_names_alone_make_no_difference()
    {
        var result = Compare(new CatalogSet { DatabaseName = "DevDb" }, new CatalogSet { DatabaseName = "ProdDb" });

        Assert.Empty(result.Differences);
        Assert.Contains(SnapshotBuilder.DatabaseKey, result.Source.Objects.Keys);
    }

    [Fact]
    public void A_database_permission_changes_the_database_object()
    {
        var diff = Assert.Single(Compare(
            new CatalogSet { Permissions = [new PermissionRow(0, 0, 0, "VIEW DEFINITION", "GRANT", "app_reader")] },
            new CatalogSet()).Differences);

        Assert.Equal((SnapshotBuilder.DatabaseKey, DiffKind.Changed), (diff.Key, diff.Kind));
        Assert.Equal(["permissions"], diff.ChangedParts);
    }

    private static DatabaseScopedConfigurationRow Setting(int id, string name, string value) => new(id, name, value, null);

    [Fact]
    public void Scoped_configurations_are_a_part_of_the_database_object()
    {
        var snapshot = Build(new CatalogSet { DatabaseScopedConfigurations = [Setting(1, "MAXDOP", "4")] });

        Assert.Equal("dbconfig|MAXDOP|value=4|secondary=-",
            snapshot.Objects[SnapshotBuilder.DatabaseKey].PartCanonical["scopedConfiguration"]);
        Assert.Contains("ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 4;",
            snapshot.Objects[SnapshotBuilder.DatabaseKey].DisplayScript);
    }

    [Fact]
    public void A_scoped_configuration_difference_is_detected()
    {
        var diff = Assert.Single(Compare(
            new CatalogSet { DatabaseScopedConfigurations = [Setting(1, "MAXDOP", "4")] },
            new CatalogSet { DatabaseScopedConfigurations = [Setting(1, "MAXDOP", "8")] }).Differences);

        Assert.Equal(["scopedConfiguration"], diff.ChangedParts);
    }

    [Fact]
    public void Setting_order_does_not_affect_the_hash()
    {
        Assert.Empty(Compare(
            new CatalogSet { DatabaseScopedConfigurations = [Setting(1, "MAXDOP", "4"), Setting(2, "LEGACY_CARDINALITY_ESTIMATION", "1")] },
            new CatalogSet { DatabaseScopedConfigurations = [Setting(2, "LEGACY_CARDINALITY_ESTIMATION", "1"), Setting(1, "MAXDOP", "4")] }).Differences);
    }

    // Plan guides

    private static PlanGuideRow Guide(string hints = "OPTION (MAXDOP 1)", bool disabled = false) =>
        new(1, "PG_Slow", disabled, "OBJECT", "dbo", "GetCustomer", null, null, hints, "SELECT * FROM dbo.Customer WHERE Id = @Id");

    private static readonly ObjectKey PlanGuide = new(string.Empty, "PG_Slow", ObjectKind.PlanGuide);

    [Fact]
    public void A_plan_guide_refers_to_its_module_by_name()
    {
        var snapshot = Build(new CatalogSet { PlanGuides = [Guide()] }).Objects[PlanGuide];

        Assert.Contains("scope=[dbo].[GetCustomer]", snapshot.PartCanonical["definition"], StringComparison.Ordinal);
    }

    [Fact]
    public void Plan_guide_hint_and_state_differences_are_detected()
    {
        Assert.Single(Compare(new CatalogSet { PlanGuides = [Guide("OPTION (MAXDOP 2)")] }, new CatalogSet { PlanGuides = [Guide()] }).Differences);
        Assert.Single(Compare(new CatalogSet { PlanGuides = [Guide(disabled: true)] }, new CatalogSet { PlanGuides = [Guide()] }).Differences);
    }

    [Fact]
    public void Plan_guide_display_script_calls_sp_create_plan_guide_and_escapes_quotes()
    {
        var guide = Guide() with { QueryText = "SELECT 'a' AS x", IsDisabled = true };
        var script = Build(new CatalogSet { PlanGuides = [guide] }).Objects[PlanGuide].DisplayScript!;

        Assert.StartsWith("EXEC sp_create_plan_guide", script);
        Assert.Contains("@stmt = N'SELECT ''a'' AS x'", script);
        Assert.Contains("@module_or_batch = N'[dbo].[GetCustomer]'", script);
        Assert.EndsWith("EXEC sp_control_plan_guide N'DISABLE', N'PG_Slow';", script);
    }

    // DDL triggers

    private static DdlTriggerRow DdlTrigger(string body = "CREATE TRIGGER trg_Audit ON DATABASE FOR CREATE_TABLE AS SELECT 1", bool disabled = false) =>
        new("trg_Audit", disabled, body, true, true);

    private static readonly ObjectKey AuditTrigger = new(string.Empty, "trg_Audit", ObjectKind.DdlTrigger);

    [Fact]
    public void A_ddl_trigger_only_in_the_source_is_Added()
    {
        var diff = Assert.Single(Compare(new CatalogSet { DdlTriggers = [DdlTrigger()] }, new CatalogSet()).Differences);

        Assert.Equal((AuditTrigger, DiffKind.Added), (diff.Key, diff.Kind));
    }

    [Fact]
    public void Ddl_trigger_body_and_state_differences_are_detected()
    {
        var body = Assert.Single(Compare(
            new CatalogSet { DdlTriggers = [DdlTrigger("CREATE TRIGGER trg_Audit ON DATABASE FOR CREATE_TABLE AS SELECT 2")] },
            new CatalogSet { DdlTriggers = [DdlTrigger()] }).Differences);
        var state = Assert.Single(Compare(
            new CatalogSet { DdlTriggers = [DdlTrigger(disabled: true)] },
            new CatalogSet { DdlTriggers = [DdlTrigger()] }).Differences);

        Assert.Equal(["body"], body.ChangedParts);
        Assert.Equal(["attributes"], state.ChangedParts);
    }

    [Fact]
    public void A_comment_only_ddl_trigger_difference_is_ignored()
    {
        Assert.Empty(Compare(
            new CatalogSet { DdlTriggers = [DdlTrigger("CREATE TRIGGER trg_Audit ON DATABASE FOR CREATE_TABLE AS /* audit */ SELECT 1")] },
            new CatalogSet { DdlTriggers = [DdlTrigger()] }).Differences);
    }

    [Fact]
    public void IgnoreDdlTriggers_leaves_them_out()
    {
        var options = WithScripts with { IgnoreDdlTriggers = true };

        Assert.Empty(Compare(new CatalogSet { DdlTriggers = [DdlTrigger()] }, new CatalogSet(), options).Differences);
    }

    [Fact]
    public void An_unreadable_ddl_trigger_is_indeterminate()
    {
        var hidden = new CatalogSet { DdlTriggers = [new DdlTriggerRow("trg_Audit", false, null, true, true)] };

        Assert.Equal(DiffKind.Indeterminate, Assert.Single(Compare(hidden, hidden).Differences).Kind);
    }

    // Full-text catalogs and stoplists

    [Fact]
    public void Full_text_catalogs_have_no_schema_and_compare_their_settings()
    {
        var accentOn = new CatalogSet { FullTextCatalogs = [new FullTextCatalogRow(5, "ftCatalog", true, true)] };
        var accentOff = new CatalogSet { FullTextCatalogs = [new FullTextCatalogRow(9, "ftCatalog", false, true)] };

        var diff = Assert.Single(Compare(accentOn, accentOff).Differences);
        Assert.Equal(new ObjectKey(string.Empty, "ftCatalog", ObjectKind.FullTextCatalog), diff.Key);
        Assert.Equal("CREATE FULLTEXT CATALOG [ftCatalog]\n    WITH ACCENT_SENSITIVITY = ON\n    AS DEFAULT;",
            Build(accentOn).Objects[diff.Key].DisplayScript);
    }

    private static CatalogSet Stoplist(params (string Word, int Language)[] words) => new()
    {
        FullTextStoplists = [new FullTextStoplistRow(5, "CustomStop")],
        FullTextStopwords = [.. words.Select(w => new FullTextStopwordRow(5, w.Word, w.Language))],
    };

    private static readonly ObjectKey CustomStop = new(string.Empty, "CustomStop", ObjectKind.FullTextStoplist);

    [Fact]
    public void An_empty_stoplist_is_still_an_object()
    {
        var diff = Assert.Single(Compare(Stoplist(), new CatalogSet()).Differences);

        Assert.Equal((CustomStop, DiffKind.Added), (diff.Key, diff.Kind));
    }

    [Fact]
    public void Stopword_order_does_not_matter_but_the_language_does()
    {
        Assert.Empty(Compare(Stoplist(("acme", 1033), ("corp", 1033)), Stoplist(("corp", 1033), ("acme", 1033))).Differences);
        Assert.Single(Compare(Stoplist(("acme", 1033)), Stoplist(("acme", 1055))).Differences);
    }

    [Fact]
    public void Stopwords_are_kept_for_word_level_scripts()
    {
        var snapshot = Build(Stoplist(("o'neil", 1033))).Objects[CustomStop];

        Assert.Equal(new StopwordDefinition("o'neil", 1033), Assert.Single(snapshot.Stopwords!));
        Assert.Equal(
            "CREATE FULLTEXT STOPLIST [CustomStop];\nALTER FULLTEXT STOPLIST [CustomStop] ADD N'o''neil' LANGUAGE 1033;",
            snapshot.DisplayScript);
    }

    // XML schema collections

    private static CatalogSet Collection(string schema = "dbo", string? content = "<xsd:schema/>", params string[] namespaces) => new()
    {
        XmlSchemaCollections = [new XmlSchemaCollectionRow(65536, schema, "OrderSchema")],
        XmlSchemaNamespaces = [.. namespaces.Select(n => new XmlSchemaNamespaceRow(65536, n))],
        XmlSchemaContents = content is null ? [] : [new XmlSchemaContentRow(65536, content)],
    };

    private static readonly ObjectKey OrderSchema = new("dbo", "OrderSchema", ObjectKind.XmlSchemaCollection);

    [Fact]
    public void A_collection_is_a_schema_bound_object_and_sys_is_left_out()
    {
        Assert.Contains(OrderSchema, Build(Collection("dbo", "<x/>", "urn:orders")).Objects.Keys);
        Assert.DoesNotContain(Build(Collection("sys", "<x/>", "urn:sys")).Objects.Keys, k => k.Kind == ObjectKind.XmlSchemaCollection);
    }

    [Fact]
    public void Namespace_differences_count_but_their_order_does_not()
    {
        Assert.Equal(["definition"],
            Assert.Single(Compare(Collection("dbo", "<x/>", "urn:a", "urn:b"), Collection("dbo", "<x/>", "urn:a")).Differences).ChangedParts);
        Assert.Empty(Compare(Collection("dbo", "<x/>", "urn:a", "urn:b"), Collection("dbo", "<x/>", "urn:b", "urn:a")).Differences);
    }

    [Fact]
    public void A_content_difference_is_found_even_with_the_same_namespaces()
    {
        var diff = Assert.Single(Compare(Collection("dbo", "<v2/>", "urn:a"), Collection("dbo", "<v1/>", "urn:a")).Differences);

        Assert.Equal(["content"], diff.ChangedParts);
    }

    [Fact]
    public void A_collection_without_readable_content_is_still_compared_by_namespace()
    {
        var snapshot = Build(Collection("dbo", null, "urn:a")).Objects[OrderSchema];

        Assert.Equal("xmlschema|namespaces=urn:a", snapshot.PartCanonical["definition"]);
        Assert.Null(snapshot.DisplayScript);
    }

    [Fact]
    public void Collection_display_script_escapes_quotes()
    {
        Assert.Equal("CREATE XML SCHEMA COLLECTION [dbo].[OrderSchema] AS N'<x a=''1''/>';",
            Build(Collection("dbo", "<x a='1'/>", "urn:a")).Objects[OrderSchema].DisplayScript);
    }

    // Legacy rules and defaults

    private static readonly ObjectKey PositiveRule = new("dbo", "PositiveRule", ObjectKind.LegacyRuleDefault);

    private static CatalogSet Legacy(string type = "R", string? definition = "CREATE RULE dbo.PositiveRule AS @x > 0") => new()
    {
        LegacyRuleDefaults = [new LegacyRuleDefaultRow(500, "dbo", "PositiveRule", type, definition)],
    };

    [Fact]
    public void A_legacy_rule_is_compared_by_its_body()
    {
        Assert.True(Build(Legacy()).Objects[PositiveRule].Parts.ContainsKey("body"));
        Assert.Equal(["body"],
            Assert.Single(Compare(Legacy(definition: "CREATE RULE dbo.PositiveRule AS @x > 10"), Legacy()).Differences).ChangedParts);
    }

    [Fact]
    public void A_rule_and_a_default_of_the_same_name_keep_their_type()
    {
        Assert.Single(Compare(Legacy("R"), Legacy("D", "CREATE RULE dbo.PositiveRule AS @x > 0")).Differences);
    }

    [Fact]
    public void An_unreadable_legacy_body_is_indeterminate()
    {
        Assert.Equal(DiffKind.Indeterminate, Assert.Single(Compare(Legacy(definition: null), Legacy(definition: null)).Differences).Kind);
    }
}
