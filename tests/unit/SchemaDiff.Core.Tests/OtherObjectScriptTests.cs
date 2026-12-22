using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// The rest of the type section: XML schema collections, partition functions and schemes,
/// sequences, synonyms and legacy rules and defaults.
/// </summary>
public class OtherObjectScriptTests
{
    private static ObjectKey Key(ObjectKind kind, string name, string schema = "dbo") =>
        new(kind is ObjectKind.PartitionFunction or ObjectKind.PartitionScheme ? string.Empty : schema, name, kind);

    private static ObjectSnapshot Sequence(int hash, string increment = "1", string cache = "1|cacheSize=-", string start = "1") =>
        Obj(Key(ObjectKind.Sequence, "Numbers"), (UInt128)hash)
            .WithPart("definition", $"sequence|type=bigint|prec=19|scale=0|start={start}|increment={increment}|min=1|max=999|cycling=0|cached={cache}")
            .WithScript("CREATE SEQUENCE [dbo].[Numbers]\n    AS [bigint]\n    START WITH 1;");

    private static TypeScriptResult Generate(DatabaseSnapshot source, DatabaseSnapshot target, TypeScriptOptions? options = null) =>
        TypeScriptGenerator.Generate(FixtureCompare.Compare(source, target), options);

    private static int At(string sql, string text) => sql.IndexOf(text, StringComparison.Ordinal);

    [Fact]
    public void New_objects_are_created_in_dependency_order_behind_existence_checks()
    {
        var source = Database("dev",
        [
            Obj(Key(ObjectKind.Synonym, "Alias"), 1, "CREATE SYNONYM [dbo].[Alias] FOR [dbo].[T];"),
            Obj(Key(ObjectKind.PartitionScheme, "ps"), 2, "CREATE PARTITION SCHEME [ps] AS PARTITION [pf] ALL TO ([PRIMARY]);"),
            Obj(Key(ObjectKind.PartitionFunction, "pf"), 3, "CREATE PARTITION FUNCTION [pf](int) AS RANGE RIGHT FOR VALUES (1, 10);"),
            Obj(Key(ObjectKind.XmlSchemaCollection, "Docs"), 4, "CREATE XML SCHEMA COLLECTION [dbo].[Docs] AS N'<schema/>';"),
            Obj(Key(ObjectKind.Sequence, "Numbers"), 5, "CREATE SEQUENCE [dbo].[Numbers] AS [int];"),
        ]);

        var sql = Generate(source, Database("prod", [])).Sql;

        Assert.True(At(sql, "CREATE XML SCHEMA COLLECTION") < At(sql, "CREATE PARTITION FUNCTION"));
        Assert.True(At(sql, "CREATE PARTITION FUNCTION") < At(sql, "CREATE PARTITION SCHEME"));
        Assert.True(At(sql, "CREATE PARTITION SCHEME") < At(sql, "CREATE SEQUENCE"));
        Assert.True(At(sql, "CREATE SEQUENCE") < At(sql, "CREATE SYNONYM"));
        Assert.Contains("IF OBJECT_ID(N'[dbo].[Numbers]', N'SO') IS NULL", sql);
        Assert.Contains("IF OBJECT_ID(N'[dbo].[Alias]', N'SN') IS NULL", sql);
        Assert.Contains("IF NOT EXISTS (SELECT 1 FROM sys.partition_functions WHERE name = N'pf')", sql);
        Assert.Contains("IF NOT EXISTS (SELECT 1 FROM sys.xml_schema_collections AS c", sql);
    }

    [Fact]
    public void Legacy_rule_is_its_own_batch()
    {
        var rule = Obj(Key(ObjectKind.LegacyRuleDefault, "Positive"), 1, "CREATE RULE [dbo].[Positive] AS @value > 0");

        var sql = Generate(Database("dev", [rule]), Database("prod", [])).Sql;

        Assert.StartsWith("CREATE RULE [dbo].[Positive] AS @value > 0" + Environment.NewLine + "GO", sql);
    }

    [Fact]
    public void Changed_sequence_is_altered_in_place()
    {
        var sql = Generate(Database("dev", [Sequence(1, increment: "5", cache: "1|cacheSize=50")]), Database("prod", [Sequence(2)])).Sql;

        Assert.Contains("ALTER SEQUENCE [dbo].[Numbers] INCREMENT BY 5 CACHE 50;", sql);
    }

    [Fact]
    public void Sequence_without_cache_says_no_cache()
    {
        var sql = Generate(Database("dev", [Sequence(1, cache: "0|cacheSize=-")]), Database("prod", [Sequence(2)])).Sql;

        Assert.Contains("ALTER SEQUENCE [dbo].[Numbers] NO CACHE;", sql);
    }

    [Fact]
    public void Sequence_whose_start_value_alone_differs_is_left_alone()
    {
        var script = Generate(Database("dev", [Sequence(1, start: "1000")]), Database("prod", [Sequence(2)]));

        Assert.Empty(script.Sql);
        Assert.Contains(script.Skipped, s => s.Reason.Contains("start value", StringComparison.Ordinal));
    }

    [Fact]
    public void Changed_synonym_is_dropped_and_created()
    {
        var key = Key(ObjectKind.Synonym, "Alias");
        var sql = Generate(
            Database("dev", [Obj(key, 1, "CREATE SYNONYM [dbo].[Alias] FOR [dbo].[New];")]),
            Database("prod", [Obj(key, 2, "CREATE SYNONYM [dbo].[Alias] FOR [dbo].[Old];")])).Sql;

        Assert.True(At(sql, "DROP SYNONYM [dbo].[Alias];") < At(sql, "CREATE SYNONYM [dbo].[Alias] FOR [dbo].[New];"));
    }

    [Theory]
    [InlineData(ObjectKind.PartitionFunction, "SPLIT and MERGE")]
    [InlineData(ObjectKind.PartitionScheme, "NEXT USED")]
    [InlineData(ObjectKind.XmlSchemaCollection, "cannot be removed")]
    [InlineData(ObjectKind.LegacyRuleDefault, "bound to columns")]
    public void Changes_that_cannot_be_altered_are_reported(ObjectKind kind, string reason)
    {
        var key = Key(kind, "X");
        var script = Generate(Database("dev", [Obj(key, 1, "CREATE ...")]), Database("prod", [Obj(key, 2, "CREATE ...")]));

        Assert.Empty(script.Sql);
        Assert.Contains(script.Skipped, s => s.Key == key && s.Reason.Contains(reason, StringComparison.Ordinal));
    }

    [Fact]
    public void Removed_objects_are_dropped_in_reverse_order_only_on_request()
    {
        var target = Database("prod",
        [
            Obj(Key(ObjectKind.PartitionFunction, "pf"), 1),
            Obj(Key(ObjectKind.PartitionScheme, "ps"), 2),
            Obj(Key(ObjectKind.Synonym, "Alias"), 3),
            Obj(Key(ObjectKind.LegacyRuleDefault, "Zero"), 4).WithPart("definition", "legacy|type=D"),
        ]);

        Assert.DoesNotContain("DROP", Generate(Database("dev", []), target).Sql);
        var sql = Generate(Database("dev", []), target, new TypeScriptOptions { IncludeOtherDrops = true }).Sql;

        Assert.True(At(sql, "DROP SYNONYM [dbo].[Alias];") < At(sql, "DROP PARTITION SCHEME [ps];"));
        Assert.True(At(sql, "DROP PARTITION SCHEME [ps];") < At(sql, "DROP PARTITION FUNCTION [pf];"));
        Assert.Contains("DROP DEFAULT [dbo].[Zero];", sql);
    }

    [Fact]
    public void Part_option_splits_creates_from_drops()
    {
        var source = Database("dev", [Obj(Key(ObjectKind.Sequence, "New"), 1, "CREATE SEQUENCE [dbo].[New] AS [int];")]);
        var target = Database("prod", [Obj(Key(ObjectKind.Sequence, "Old"), 2)]);
        var options = new TypeScriptOptions { IncludeOtherDrops = true };

        var creates = Generate(source, target, options with { Part = TypeScriptPart.CreatesAndChanges }).Sql;
        var drops = Generate(source, target, options with { Part = TypeScriptPart.Drops }).Sql;

        Assert.Contains("CREATE SEQUENCE", creates);
        Assert.DoesNotContain("DROP SEQUENCE", creates);
        Assert.Contains("DROP SEQUENCE [dbo].[Old];", drops);
        Assert.DoesNotContain("CREATE SEQUENCE", drops);
    }

    [Fact]
    public void Change_of_permissions_alone_writes_nothing()
    {
        var key = Key(ObjectKind.Sequence, "Numbers");
        var source = Obj(key, 1).WithPart("permissions", "perm|obj|GRANT UPDATE TO app");
        var target = Obj(key, 2).WithPart("permissions", "perm|obj|GRANT SELECT TO app");

        var script = Generate(Database("dev", [source]), Database("prod", [target]));

        Assert.Empty(script.Sql);
        Assert.Empty(script.Skipped);
    }
}
