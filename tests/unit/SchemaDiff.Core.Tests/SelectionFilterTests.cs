using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Per object selection: an object that is not picked, or that is excluded, stays out of the
/// script whether it is added, changed or removed.
/// </summary>
public class SelectionFilterTests
{
    private static (DatabaseSnapshot Source, DatabaseSnapshot Target, ObjectKey Add, ObjectKey Change, ObjectKey Delete) Mixed()
    {
        var add = View("AddedView");
        var change = Proc("ChangedProc");
        var delete = Table("DeletedTable");

        var source = Database("dev",
        [
            Obj(add, 1, "CREATE VIEW [dbo].[AddedView] AS SELECT 1 AS x"),
            Obj(change, 2, "CREATE PROCEDURE [dbo].[ChangedProc] AS SELECT 2"),
        ]);
        var target = Database("prod",
        [
            Obj(change, 3, "CREATE PROCEDURE [dbo].[ChangedProc] AS SELECT 1"),
            Obj(delete, 4, columns: [Column("Id")], rowCount: 0),
        ]);
        return (source, target, add, change, delete);
    }

    private static ISet<ObjectKey> Keys(params ObjectKey[] keys) => new HashSet<ObjectKey>(keys, ObjectKeyComparer.CaseInsensitive);

    private static DeploymentScript Build(DatabaseSnapshot source, DatabaseSnapshot target, DeploymentOptions options) =>
        DeploymentScriptBuilder.Build(SchemaComparer.Compare(source, target), options with { AllowDataLoss = true });

    [Fact]
    public void Including_one_object_leaves_out_the_others_of_every_kind()
    {
        var (source, target, add, change, delete) = Mixed();

        var script = Build(source, target, new DeploymentOptions { Include = Keys(add) });

        Assert.Equal([add], script.Included);
        Assert.DoesNotContain("ChangedProc", script.Sql[script.Sql.IndexOf("BEGIN TRANSACTION", StringComparison.Ordinal)..]);
        Assert.DoesNotContain("DROP TABLE", script.Sql);
        Assert.Equal(Keys(change, delete), Keys([.. script.Excluded]));
    }

    [Fact]
    public void Including_only_a_change_writes_only_the_alter()
    {
        var (source, target, _, change, _) = Mixed();

        var script = Build(source, target, new DeploymentOptions { Include = Keys(change) });

        Assert.Equal([change], script.Included);
        Assert.Contains("ALTER PROCEDURE [dbo].[ChangedProc]", script.Sql);
        Assert.DoesNotContain("CREATE VIEW", script.Sql);
    }

    [Fact]
    public void Including_only_a_removal_writes_only_the_drop()
    {
        var (source, target, _, _, delete) = Mixed();

        var script = Build(source, target, new DeploymentOptions { Include = Keys(delete) });

        Assert.Equal([delete], script.Included);
        Assert.Contains("DROP TABLE [dbo].[DeletedTable];", script.Sql);
    }

    [Fact]
    public void Exclude_wins_over_include()
    {
        var (source, target, add, change, _) = Mixed();

        var script = Build(source, target, new DeploymentOptions { Include = Keys(add, change), Exclude = Keys(change) });

        Assert.Equal([add], script.Included);
    }

    [Fact]
    public void Excluding_an_object_keeps_every_other_difference()
    {
        var (source, target, add, change, delete) = Mixed();

        var script = Build(source, target, new DeploymentOptions { Exclude = Keys(delete) });

        Assert.Equal(Keys(add, change), Keys([.. script.Included]));
        Assert.Equal([delete], script.Excluded);
        Assert.Contains("Left out by the selection (1):", script.Sql);
    }

    [Fact]
    public void No_selection_writes_every_difference()
    {
        var (source, target, add, change, delete) = Mixed();

        var script = Build(source, target, new DeploymentOptions());

        Assert.Equal(Keys(add, change, delete), Keys([.. script.Included]));
        Assert.Empty(script.Excluded);
    }

    [Fact]
    public void Empty_include_writes_nothing()
    {
        var (source, target, _, _, _) = Mixed();

        var script = Build(source, target, new DeploymentOptions { Include = Keys() });

        Assert.Empty(script.Included);
        Assert.DoesNotContain("BEGIN TRANSACTION", script.Sql);
        Assert.Equal(3, script.Excluded.Count);
    }

    [Fact]
    public void A_new_schema_needed_by_a_selected_object_comes_along()
    {
        var view = View("V", "staging");
        var source = Database("dev", [Obj(Schema("staging"), 1), Obj(view, 2, "CREATE VIEW [staging].[V] AS SELECT 1 AS x")]);

        var script = Build(source, Database("prod", []), new DeploymentOptions { Include = Keys(view) });

        Assert.Contains(Schema("staging"), script.Included);
        Assert.True(script.Sql.IndexOf("CREATE SCHEMA [staging]", StringComparison.Ordinal)
                    < script.Sql.IndexOf("CREATE VIEW [staging].[V]", StringComparison.Ordinal));
    }

    [Fact]
    public void An_excluded_schema_is_not_brought_back()
    {
        var view = View("V", "staging");
        var source = Database("dev", [Obj(Schema("staging"), 1), Obj(view, 2, "CREATE VIEW [staging].[V] AS SELECT 1 AS x")]);

        var script = Build(source, Database("prod", []), new DeploymentOptions { Exclude = Keys(Schema("staging")) });

        Assert.DoesNotContain(Schema("staging"), script.Included);
        Assert.DoesNotContain("CREATE SCHEMA", script.Sql);
    }

    [Fact]
    public void Selection_matches_names_case_insensitively()
    {
        var (source, target, add, _, _) = Mixed();

        var script = Build(source, target, new DeploymentOptions { Include = Keys(View("addedview")) });

        Assert.Equal([add], script.Included);
    }
}
