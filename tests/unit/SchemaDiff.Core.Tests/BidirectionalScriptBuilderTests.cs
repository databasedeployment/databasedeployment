using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// One script, two directions chosen per object. Each direction is its own section with its own
/// USE and transaction, forward first.
/// </summary>
public class BidirectionalScriptBuilderTests
{
    private static CompareResult Mixed() => SchemaComparer.Compare(
        Database("dev",
        [
            Obj(View("NewInDev"), 1, "CREATE VIEW [dbo].[NewInDev] AS SELECT 1 AS x"),
            Obj(Proc("Shared"), 2, "CREATE PROCEDURE [dbo].[Shared] AS SELECT 'dev'"),
        ]),
        Database("prod",
        [
            Obj(Proc("Shared"), 3, "CREATE PROCEDURE [dbo].[Shared] AS SELECT 'prod'"),
            Obj(Proc("HotFix"), 4, "CREATE PROCEDURE [dbo].[HotFix] AS SELECT 'fix'"),
        ]));

    private static Dictionary<ObjectKey, ScriptDirection> Reverse(params ObjectKey[] keys) =>
        keys.ToDictionary(k => k, _ => ScriptDirection.TargetToSource);

    [Fact]
    public void Objects_without_a_direction_go_from_source_to_target()
    {
        var script = BidirectionalScriptBuilder.Build(Mixed(), new Dictionary<ObjectKey, ScriptDirection>());

        Assert.Equal(3, script.Forward.Included.Count);
        Assert.True(script.Reverse.IsEmpty);
        Assert.Equal(string.Empty, script.Reverse.Sql);
        Assert.Equal(script.Forward.Sql, script.Sql);
    }

    [Fact]
    public void A_reversed_object_moves_to_the_reverse_section()
    {
        var script = BidirectionalScriptBuilder.Build(Mixed(), Reverse(Proc("HotFix"), Proc("Shared")));

        Assert.Equal([View("NewInDev")], script.Forward.Included);
        Assert.Equal(2, script.Reverse.Included.Count);
        Assert.Contains("CREATE PROCEDURE [dbo].[HotFix]", script.Reverse.Sql);
        Assert.Contains("ALTER PROCEDURE [dbo].[Shared] AS SELECT 'prod'", script.Reverse.Sql);
        Assert.DoesNotContain("HotFix", script.Forward.Sql[script.Forward.Sql.IndexOf("BEGIN TRANSACTION", StringComparison.Ordinal)..]);
    }

    [Fact]
    public void Each_section_selects_its_own_database_and_transaction()
    {
        var script = BidirectionalScriptBuilder.Build(Mixed(), Reverse(Proc("HotFix")));
        var sql = script.Sql;

        var forwardUse = sql.IndexOf("USE [prod];", StringComparison.Ordinal);
        var reverseUse = sql.IndexOf("USE [dev];", StringComparison.Ordinal);
        Assert.True(forwardUse >= 0 && forwardUse < reverseUse, "forward runs on the target first");
        Assert.Equal(2, sql.Split("BEGIN TRANSACTION;").Length - 1);
        Assert.Contains(BidirectionalScriptBuilder.ForwardTitle, script.Forward.Sql);
        Assert.Contains(BidirectionalScriptBuilder.ReverseTitle, script.Reverse.Sql);
    }

    [Fact]
    public void Reversing_an_object_that_only_the_source_has_drops_it_from_the_source()
    {
        var script = BidirectionalScriptBuilder.Build(Mixed(), Reverse(View("NewInDev")));

        Assert.Contains("DROP VIEW [dbo].[NewInDev];", script.Reverse.Sql);
        Assert.DoesNotContain(View("NewInDev"), script.Forward.Included);
    }

    [Fact]
    public void Directions_match_names_case_insensitively()
    {
        var script = BidirectionalScriptBuilder.Build(Mixed(), Reverse(Proc("hotfix")));

        Assert.Equal([Proc("HotFix")], script.Reverse.Included);
    }

    [Fact]
    public void Exclude_applies_to_both_directions()
    {
        var exclude = new HashSet<ObjectKey>(ObjectKeyComparer.CaseInsensitive) { Proc("HotFix"), View("NewInDev") };

        var script = BidirectionalScriptBuilder.Build(Mixed(), Reverse(Proc("HotFix")), new DeploymentOptions { Exclude = exclude });

        Assert.Equal([Proc("Shared")], script.Forward.Included);
        Assert.True(script.Reverse.IsEmpty);
    }

    [Fact]
    public void Sections_do_not_list_the_objects_of_the_other_section_as_left_out()
    {
        var script = BidirectionalScriptBuilder.Build(Mixed(), Reverse(Proc("HotFix")));

        Assert.DoesNotContain("Left out by the selection", script.Sql);
    }
}
