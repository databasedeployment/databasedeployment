using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// The HoldBack hook of the table generator, which safe mode uses. A held back step is not
/// written, together with the statements that only exist for it, and it is reported instead.
/// </summary>
public class TableHoldBackTests
{
    private static readonly TableScriptOptions HoldAll = new() { HoldBack = _ => true };

    private static TableScriptResult Generate(DatabaseSnapshot source, DatabaseSnapshot target, TableScriptOptions? options = null) =>
        TableScriptGenerator.Generate(FixtureCompare.Compare(source, target), options);

    [Fact]
    public void Without_a_hook_every_step_is_written()
    {
        var key = Table("T");
        var script = Generate(
            Database("dev", [Obj(key, 1, columns: [Column("Id")])]),
            Database("prod", [Obj(key, 2, columns: [Column("Id"), Column("Old")], rowCount: 4)]));

        Assert.Contains("ALTER TABLE [dbo].[T] DROP COLUMN [Old];", script.Sql);
        Assert.Empty(script.HeldBack);
        Assert.Single(script.DataLossActions);
    }

    [Fact]
    public void Held_back_column_drop_is_reported_and_not_written()
    {
        var key = Table("T");
        var script = Generate(
            Database("dev", [Obj(key, 1, columns: [Column("Id"), Column("New", nullable: true)])]),
            Database("prod", [Obj(key, 2, columns: [Column("Id"), Column("Old")], rowCount: 4)]), HoldAll);

        Assert.DoesNotContain("DROP COLUMN", script.Sql);
        Assert.Contains("ADD [New] int NULL;", script.Sql);
        var held = Assert.Single(script.HeldBack);
        Assert.Equal(("Old", "ALTER TABLE [dbo].[T] DROP COLUMN [Old];"), (held.Column, held.Sql));
        Assert.Contains(key, script.Included);
    }

    [Fact]
    public void Dropped_column_loses_its_default_constraint_first()
    {
        var key = Table("T");
        var script = Generate(
            Database("dev", [Obj(key, 1, columns: [Column("Id")])]),
            Database("prod", [Obj(key, 2, columns: [Column("Id"), Column("Flag", defaultDefinition: "((0))", defaultName: "DF_T_Flag")])]));

        var dropDefault = script.Sql.IndexOf("ALTER TABLE [dbo].[T] DROP CONSTRAINT [DF_T_Flag];", StringComparison.Ordinal);
        var dropColumn = script.Sql.IndexOf("ALTER TABLE [dbo].[T] DROP COLUMN [Flag];", StringComparison.Ordinal);
        Assert.True(dropDefault >= 0 && dropDefault < dropColumn);
    }

    [Fact]
    public void Held_back_column_drop_keeps_its_default_as_well()
    {
        var key = Table("T");
        var script = Generate(
            Database("dev", [Obj(key, 1, columns: [Column("Id")])]),
            Database("prod", [Obj(key, 2, columns: [Column("Id"), Column("Flag", defaultDefinition: "((0))", defaultName: "DF_T_Flag")])]),
            HoldAll);

        Assert.DoesNotContain("DF_T_Flag", script.Sql);
    }

    [Fact]
    public void Held_back_alter_leaves_the_indexes_on_the_column_alone()
    {
        var key = Table("T");
        var index = new IndexDefinition("IX_T_Name", false, false, false, "NONCLUSTERED", false, [new IndexKeyColumn("Name", false)], [], null);
        var source = Obj(key, 1, columns: [Column("Name", "varchar", 10)]);
        source.IndexDefinitions = [index];
        var target = Obj(key, 2, columns: [Column("Name", "varchar", 50)], rowCount: 3);
        target.IndexDefinitions = [index];

        var script = Generate(Database("dev", [source]), Database("prod", [target]), HoldAll);

        Assert.DoesNotContain("IX_T_Name", script.Sql);
        Assert.DoesNotContain("ALTER COLUMN", script.Sql);
        Assert.Equal("Name", Assert.Single(script.HeldBack).Column);
    }

    [Fact]
    public void Not_null_column_with_unknown_rows_can_be_held_back()
    {
        var key = Table("T");
        var script = Generate(
            Database("dev", [Obj(key, 1, columns: [Column("Id"), Column("Code", nullable: false)])]),
            Database("prod", [Obj(key, 2, columns: [Column("Id")])]), HoldAll);

        Assert.DoesNotContain("[Code]", script.Sql);
        Assert.Contains("fails when the table has rows", Assert.Single(script.HeldBack).Description);
        Assert.Empty(script.DataLossActions);
    }

    [Fact]
    public void Table_with_every_step_held_back_is_not_reported_as_skipped()
    {
        var key = Table("T");
        var script = Generate(
            Database("dev", [Obj(key, 1, columns: [Column("Id")])]),
            Database("prod", [Obj(key, 2, columns: [Column("Id"), Column("Old")])]), HoldAll);

        Assert.Empty(script.Sql);
        Assert.Empty(script.Skipped);
        Assert.Empty(script.Included);
    }

    [Fact]
    public void Held_back_table_drop_is_not_written()
    {
        var script = Generate(Database("dev", []), Database("prod", [Obj(Table("Old"), 1, rowCount: 2)]), HoldAll);

        Assert.Empty(script.Sql);
        var held = Assert.Single(script.HeldBack);
        Assert.Equal("(table)", held.Column);
        Assert.Equal("Table is dropped, 2 rows are lost", held.Description);
    }

    [Fact]
    public void The_hook_decides_per_step()
    {
        var key = Table("T");
        var script = Generate(
            Database("dev", [Obj(key, 1, columns: [Column("Id")])]),
            Database("prod", [Obj(key, 2, columns: [Column("Id"), Column("Keep"), Column("Drop")])]),
            new TableScriptOptions { HoldBack = a => a.Column == "Keep" });

        Assert.Contains("DROP COLUMN [Drop];", script.Sql);
        Assert.DoesNotContain("DROP COLUMN [Keep];", script.Sql);
    }
}
