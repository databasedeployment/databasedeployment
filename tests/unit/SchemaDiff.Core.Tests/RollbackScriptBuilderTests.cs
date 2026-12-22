using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// The rollback reverses exactly what the deployment did: what it created is dropped, what it
/// dropped is created again and what it altered gets its old definition back. Whatever the
/// deployment left alone is left alone again.
/// </summary>
public class RollbackScriptBuilderTests
{
    private const string OldProc = "CREATE PROCEDURE [dbo].[P] AS SELECT 1";
    private const string NewProc = "CREATE PROCEDURE [dbo].[P] AS SELECT 2";

    private static (DatabaseSnapshot Source, DatabaseSnapshot Target) Mixed()
    {
        var source = Database("dev",
        [
            Obj(View("Added"), 1, "CREATE VIEW [dbo].[Added] AS SELECT 1 AS x"),
            Obj(Proc("P"), 2, NewProc),
            Obj(Table("Orders"), 3, columns: [Column("Id"), Column("Phone", nullable: true)]),
        ]);
        var target = Database("prod",
        [
            Obj(Proc("P"), 4, OldProc),
            Obj(Proc("Gone"), 5, "CREATE PROCEDURE [dbo].[Gone] AS SELECT 0"),
            Obj(Table("Orders"), 6, columns: [Column("Id"), Column("Legacy")], rowCount: 10),
        ]);
        return (source, target);
    }

    private static (CompareResult Result, DeploymentScript Deployment, DeploymentScript Rollback) Run(
        DatabaseSnapshot source, DatabaseSnapshot target, DeploymentOptions? options = null)
    {
        var result = SchemaComparer.Compare(source, target);
        var deployment = DeploymentScriptBuilder.Build(result, options);
        return (result, deployment, RollbackScriptBuilder.Build(result, deployment));
    }

    [Fact]
    public void Expected_state_holds_what_the_deployment_wrote()
    {
        var (source, target) = Mixed();
        var result = SchemaComparer.Compare(source, target);
        var deployment = DeploymentScriptBuilder.Build(result);

        var expected = RollbackScriptBuilder.ExpectedState(result, deployment);

        Assert.Same(source.Objects[View("Added")], expected.Objects[View("Added")]);
        Assert.Same(source.Objects[Proc("P")], expected.Objects[Proc("P")]);
        Assert.False(expected.Objects.ContainsKey(Proc("Gone")));
        Assert.Equal("prod", expected.Database);
    }

    [Fact]
    public void Expected_state_keeps_the_column_whose_drop_was_held_back()
    {
        var (source, target) = Mixed();
        var result = SchemaComparer.Compare(source, target);
        var deployment = DeploymentScriptBuilder.Build(result);

        var orders = RollbackScriptBuilder.ExpectedState(result, deployment).Objects[Table("Orders")];

        Assert.Equal(["Id", "Phone", "Legacy"], orders.Columns!.Select(c => c.Name));
        Assert.Equal(source.Objects[Table("Orders")].Hash, orders.Hash);
    }

    [Fact]
    public void Expected_state_leaves_unselected_objects_as_they_were()
    {
        var (source, target) = Mixed();
        var result = SchemaComparer.Compare(source, target);
        var include = new HashSet<ObjectKey>(ObjectKeyComparer.CaseInsensitive) { View("Added") };
        var deployment = DeploymentScriptBuilder.Build(result, new DeploymentOptions { Include = include });

        var expected = RollbackScriptBuilder.ExpectedState(result, deployment);

        Assert.Same(target.Objects[Proc("P")], expected.Objects[Proc("P")]);
        Assert.True(expected.Objects.ContainsKey(Proc("Gone")));
    }

    [Fact]
    public void Rollback_drops_what_the_deployment_created()
    {
        var (source, target) = Mixed();
        var (_, _, rollback) = Run(source, target);

        Assert.Contains("DROP VIEW [dbo].[Added];", rollback.Sql);
        Assert.Contains("ALTER TABLE [dbo].[Orders] DROP COLUMN [Phone];", rollback.Sql);
    }

    [Fact]
    public void Rollback_creates_again_what_the_deployment_dropped()
    {
        var (source, target) = Mixed();
        var (_, _, rollback) = Run(source, target);

        Assert.Contains("CREATE PROCEDURE [dbo].[Gone] AS SELECT 0", rollback.Sql);
    }

    [Fact]
    public void Rollback_alters_a_changed_module_back_to_its_old_text()
    {
        var (source, target) = Mixed();
        var (_, _, rollback) = Run(source, target);

        Assert.Contains("ALTER PROCEDURE [dbo].[P] AS SELECT 1", rollback.Sql);
        Assert.DoesNotContain("SELECT 2", rollback.Sql);
    }

    [Fact]
    public void Rollback_leaves_a_held_back_step_alone()
    {
        var (source, target) = Mixed();
        var (_, deployment, rollback) = Run(source, target);

        Assert.Equal("Legacy", Assert.Single(deployment.HeldBack).Column);
        Assert.DoesNotContain("[Legacy]", rollback.Sql);
        Assert.Empty(rollback.HeldBack);
    }

    [Fact]
    public void Rollback_of_a_data_loss_deployment_adds_the_dropped_column_back()
    {
        var (source, target) = Mixed();
        var (_, _, rollback) = Run(source, target, new DeploymentOptions { AllowDataLoss = true });

        Assert.Contains("ALTER TABLE [dbo].[Orders] ADD [Legacy] int NULL;", rollback.Sql);
    }

    [Fact]
    public void Column_added_back_keeps_its_named_default()
    {
        var key = Table("Orders");
        var source = Database("dev", [Obj(key, 1, columns: [Column("Id")])]);
        var target = Database("prod", [Obj(key, 2, columns:
            [Column("Id"), Column("Status", defaultDefinition: "((1))", defaultName: "DF_Orders_Status")], rowCount: 1)]);

        var (_, _, rollback) = Run(source, target, new DeploymentOptions { AllowDataLoss = true });

        Assert.Contains("ALTER TABLE [dbo].[Orders] ADD [Status] int NULL CONSTRAINT [DF_Orders_Status] DEFAULT ((1));", rollback.Sql);
    }

    [Fact]
    public void Rollback_reverses_only_the_selected_objects()
    {
        var (source, target) = Mixed();
        var include = new HashSet<ObjectKey>(ObjectKeyComparer.CaseInsensitive) { Proc("P") };
        var (_, _, rollback) = Run(source, target, new DeploymentOptions { Include = include });

        Assert.Equal([Proc("P")], rollback.Included);
    }

    [Fact]
    public void Rollback_runs_on_the_target_and_says_what_it_is()
    {
        var (source, target) = Mixed();
        var (_, _, rollback) = Run(source, target);

        Assert.Contains("   " + RollbackScriptBuilder.Title, rollback.Sql);
        Assert.Contains("USE [prod];", rollback.Sql);
        Assert.Contains("Mode      : data loss allowed", rollback.Sql);
    }

    [Fact]
    public void Rollback_of_a_new_schema_drops_it_after_its_objects()
    {
        var source = Database("dev", [Obj(Schema("staging"), 1), Obj(View("V", "staging"), 2, "CREATE VIEW [staging].[V] AS SELECT 1 AS x")]);
        var (_, _, rollback) = Run(source, Database("prod", []));

        var dropView = rollback.Sql.IndexOf("DROP VIEW [staging].[V];", StringComparison.Ordinal);
        var dropSchema = rollback.Sql.IndexOf("DROP SCHEMA [staging];", StringComparison.Ordinal);
        Assert.True(dropView > 0 && dropView < dropSchema);
    }

    [Fact]
    public void Rollback_of_an_empty_deployment_is_empty()
    {
        var key = Proc("Same");
        var (_, deployment, rollback) = Run(Database("dev", [Obj(key, 1)]), Database("prod", [Obj(key, 1)]));

        Assert.True(deployment.IsEmpty);
        Assert.Equal(string.Empty, rollback.Sql);
    }
}
