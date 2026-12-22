using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Execution;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// The combined script: sections in dependency order inside one transaction, a header that names
/// everything left out, and safe mode that holds back data loss.
/// </summary>
public class DeploymentScriptBuilderTests
{
    private static ObjectKey Alias(string name) => new("dbo", name, ObjectKind.UserDefinedType);

    private static DeploymentScript Build(DatabaseSnapshot source, DatabaseSnapshot target, DeploymentOptions? options = null) =>
        DeploymentScriptBuilder.Build(SchemaComparer.Compare(source, target), options);

    private static int At(string sql, string text) => sql.IndexOf(text, StringComparison.Ordinal);

    /// <summary>A source with one of each section: a schema, a type, a table, a view, and a target with a column to drop.</summary>
    private static (DatabaseSnapshot Source, DatabaseSnapshot Target) Mixed()
    {
        var source = Database("dev",
        [
            Obj(Schema("staging"), 1),
            Obj(Alias("Money"), 2, "CREATE TYPE [dbo].[Money] FROM [decimal](19,4) NOT NULL;"),
            Obj(Table("Orders"), 3, columns: [Column("Id")]),
            Obj(Table("Audit", "staging"), 4, "CREATE TABLE [staging].[Audit] ([Id] int NOT NULL);", columns: [Column("Id", nullable: false)]),
            Obj(View("Totals"), 5, "CREATE VIEW [dbo].[Totals] AS SELECT 1 AS x"),
        ]);
        var target = Database("prod",
        [
            Obj(Table("Orders"), 6, columns: [Column("Id"), Column("Legacy")], rowCount: 10),
        ]);
        return (source, target);
    }

    [Fact]
    public void Sections_run_in_dependency_order()
    {
        var (source, target) = Mixed();
        var sql = Build(source, target, new DeploymentOptions { AllowDataLoss = true }).Sql;

        var schema = At(sql, "CREATE SCHEMA [staging]");
        var type = At(sql, "CREATE TYPE [dbo].[Money]");
        var table = At(sql, "CREATE TABLE [staging].[Audit]");
        var alter = At(sql, "DROP COLUMN [Legacy]");
        var view = At(sql, "CREATE VIEW [dbo].[Totals]");
        Assert.True(schema > 0 && schema < type, "schemas first");
        Assert.True(type < table && type < alter, "types before tables");
        Assert.True(table < view && alter < view, "tables before modules");
    }

    [Fact]
    public void Everything_runs_in_one_transaction_with_xact_abort()
    {
        var (source, target) = Mixed();
        var sql = Build(source, target).Sql;

        Assert.True(At(sql, "USE [prod];") < At(sql, "SET XACT_ABORT ON;"));
        Assert.True(At(sql, "SET XACT_ABORT ON;") < At(sql, "BEGIN TRANSACTION;"));
        Assert.True(At(sql, "BEGIN TRANSACTION;") < At(sql, "CREATE SCHEMA"));
        Assert.True(At(sql, "CREATE VIEW") < At(sql, "IF @@TRANCOUNT > 0 COMMIT TRANSACTION;"));
        Assert.EndsWith("SET NOEXEC OFF;" + Environment.NewLine + "GO" + Environment.NewLine, sql);
        Assert.Equal(1, sql.Split("BEGIN TRANSACTION").Length - 1);
    }

    [Fact]
    public void Every_batch_inside_the_transaction_is_followed_by_a_guard()
    {
        var (source, target) = Mixed();
        var batches = ScriptBatches.Split(Build(source, target).Sql);

        var begin = batches.FindIndex(b => b.Contains("BEGIN TRANSACTION", StringComparison.Ordinal));
        var commit = batches.FindIndex(b => b.Contains("COMMIT TRANSACTION", StringComparison.Ordinal));
        for (var i = begin + 1; i < commit; i += 2)
        {
            Assert.DoesNotContain("SET NOEXEC ON", batches[i], StringComparison.Ordinal);
            Assert.Equal("IF @@TRANCOUNT = 0 SET NOEXEC ON;", batches[i + 1].Trim());
        }
    }

    [Fact]
    public void Use_database_can_be_left_out()
    {
        var (source, target) = Mixed();

        Assert.DoesNotContain("USE [", Build(source, target, new DeploymentOptions { UseTargetDatabase = false }).Sql);
    }

    [Fact]
    public void Header_names_source_target_time_and_mode()
    {
        var (source, target) = Mixed();
        var sql = Build(source, target, new DeploymentOptions { GeneratedAt = "2026-12-21 10:00:00" }).Sql;

        Assert.StartsWith("/*", sql);
        Assert.Contains("Source    : TESTSRV / dev", sql);
        Assert.Contains("Target    : TESTSRV / prod", sql);
        Assert.Contains("Generated : 2026-12-21 10:00:00", sql);
        Assert.Contains("Mode      : safe mode", sql);
        Assert.True(At(sql, "*/") < At(sql, "BEGIN TRANSACTION"));
    }

    [Fact]
    public void Same_input_gives_the_same_script()
    {
        var (source, target) = Mixed();
        var options = new DeploymentOptions { GeneratedAt = "fixed" };

        Assert.Equal(Build(source, target, options).Sql, Build(source, target, options).Sql);
    }

    [Fact]
    public void No_difference_gives_an_empty_script()
    {
        var key = Table("Same");
        var script = Build(Database("dev", [Obj(key, 1)]), Database("prod", [Obj(key, 1)]));

        Assert.Equal(string.Empty, script.Sql);
        Assert.True(script.IsEmpty);
    }

    // Safe mode

    [Fact]
    public void Safe_mode_holds_back_a_column_drop_and_lists_it_in_the_header()
    {
        var (source, target) = Mixed();
        var script = Build(source, target);

        Assert.DoesNotContain("DROP COLUMN [Legacy]", script.Sql);
        var held = Assert.Single(script.HeldBack);
        Assert.Equal((Table("Orders"), "Legacy"), (held.Table, held.Column));
        Assert.Contains("Held back by safe mode (1):", script.Sql);
        Assert.Contains("[dbo].[Orders].[Legacy]: Column is dropped (int), its data is lost", script.Sql);
        Assert.Empty(script.DataLossSteps);
    }

    [Fact]
    public void Safe_mode_holds_back_a_table_drop()
    {
        var script = Build(Database("dev", []), Database("prod", [Obj(Table("Old"), 1, columns: [Column("Id")], rowCount: 0)]));

        Assert.DoesNotContain("DROP TABLE", script.Sql);
        Assert.Equal("(table)", Assert.Single(script.HeldBack).Column);
        Assert.Contains("[dbo].[Old]: Table is dropped", script.Sql);
    }

    [Fact]
    public void Safe_mode_holds_back_narrowing_but_writes_widening()
    {
        var key = Table("T");
        var source = Database("dev", [Obj(key, 1, columns: [Column("Short", "varchar", 10), Column("Wide", "bigint", 8)])]);
        var target = Database("prod", [Obj(key, 2, columns: [Column("Short", "varchar", 50), Column("Wide", "int", 4)], rowCount: 5)]);

        var script = Build(source, target);

        Assert.DoesNotContain("ALTER COLUMN [Short]", script.Sql);
        Assert.Contains("ALTER TABLE [dbo].[T] ALTER COLUMN [Wide] bigint NULL;", script.Sql);
        Assert.Equal("Short", Assert.Single(script.HeldBack).Column);
    }

    [Fact]
    public void Safe_mode_holds_back_a_not_null_column_that_will_fail_on_rows()
    {
        var key = Table("T");
        var source = Database("dev", [Obj(key, 1, columns: [Column("Id"), Column("Code", nullable: false)])]);

        var withRows = Build(source, Database("prod", [Obj(key, 2, columns: [Column("Id")], rowCount: 3)]));
        var unknown = Build(source, Database("prod", [Obj(key, 2, columns: [Column("Id")])]));
        var empty = Build(source, Database("prod", [Obj(key, 2, columns: [Column("Id")], rowCount: 0)]));

        Assert.Equal("Code", Assert.Single(withRows.HeldBack).Column);
        Assert.Equal("Code", Assert.Single(unknown.HeldBack).Column);
        Assert.Empty(empty.HeldBack);
        Assert.Contains("ADD [Code] int NOT NULL;", empty.Sql);
    }

    [Fact]
    public void Conditional_steps_are_written_and_warned_about()
    {
        var key = Table("T");
        var source = Database("dev", [Obj(key, 1, columns: [Column("C", nullable: false)])]);
        var target = Database("prod", [Obj(key, 2, columns: [Column("C", nullable: true)], rowCount: 3)]);

        var script = Build(source, target);

        Assert.Contains("ALTER COLUMN [C] int NOT NULL;", script.Sql);
        Assert.Empty(script.HeldBack);
        Assert.Equal(1, script.BlockingCount);
        Assert.Contains("[CHECK    ] [dbo].[T]", script.Sql);
    }

    [Fact]
    public void Held_back_steps_no_longer_count_as_blocking()
    {
        var (source, target) = Mixed();

        var safe = Build(source, target);
        var all = Build(source, target, new DeploymentOptions { AllowDataLoss = true });

        Assert.Equal(0, safe.BlockingCount);
        Assert.DoesNotContain("[WILL FAIL]", safe.Sql);
        Assert.Equal(1, all.BlockingCount);
        Assert.Contains("[WILL FAIL] [dbo].[Orders] (prod, about 10 rows)", all.Sql);
    }

    [Fact]
    public void Allowing_data_loss_writes_the_step_and_lists_it()
    {
        var (source, target) = Mixed();
        var script = Build(source, target, new DeploymentOptions { AllowDataLoss = true });

        Assert.Contains("ALTER TABLE [dbo].[Orders] DROP COLUMN [Legacy];", script.Sql);
        Assert.Empty(script.HeldBack);
        Assert.Equal("Legacy", Assert.Single(script.DataLossSteps).Column);
        Assert.Contains("Mode      : data loss allowed", script.Sql);
        Assert.Contains("Data loss steps in this script (1):", script.Sql);
    }

    [Fact]
    public void Fresh_row_counts_decide_what_safe_mode_holds_back()
    {
        var key = Table("T");
        var source = Database("dev", [Obj(key, 1, columns: [Column("Id"), Column("Code", nullable: false)])]);
        var target = Database("prod", [Obj(key, 2, columns: [Column("Id")], rowCount: 0)]);
        var counts = new Dictionary<ObjectKey, long>(ObjectKeyComparer.CaseInsensitive) { [key] = 7 };

        var script = Build(source, target, new DeploymentOptions { RowCounts = counts });

        Assert.Equal("Code", Assert.Single(script.HeldBack).Column);
    }

    [Fact]
    public void A_table_with_every_step_held_back_is_neither_included_nor_skipped()
    {
        var key = Table("T");
        var script = Build(
            Database("dev", [Obj(key, 1, columns: [Column("Id")])]),
            Database("prod", [Obj(key, 2, columns: [Column("Id"), Column("Old")], rowCount: 1)]));

        Assert.DoesNotContain(key, script.Included);
        Assert.Empty(script.Skipped);
        Assert.Single(script.HeldBack);
        Assert.DoesNotContain("BEGIN TRANSACTION", script.Sql);
        Assert.Contains("Held back by safe mode (1):", script.Sql);
    }

    // Removed schemas

    [Fact]
    public void Removed_schema_is_dropped_after_its_objects()
    {
        var target = Database("prod", [Obj(Schema("old"), 1), Obj(View("V", "old"), 2), Obj(Table("T", "old"), 3, rowCount: 0)]);

        var sql = Build(Database("dev", []), target, new DeploymentOptions { AllowDataLoss = true }).Sql;

        Assert.True(At(sql, "DROP TABLE [old].[T]") < At(sql, "DROP SCHEMA [old]"));
        Assert.True(At(sql, "DROP VIEW [old].[V]") < At(sql, "DROP SCHEMA [old]"));
    }

    [Fact]
    public void Removed_schema_stays_when_safe_mode_keeps_a_table_in_it()
    {
        var target = Database("prod", [Obj(Schema("old"), 1), Obj(Table("T", "old"), 2, rowCount: 5)]);

        var script = Build(Database("dev", []), target);

        Assert.DoesNotContain("DROP SCHEMA [old];", script.Sql);
        Assert.Contains(script.Skipped, s => s.Key == Schema("old") && s.Reason.Contains("1 object", StringComparison.Ordinal));
    }

    [Fact]
    public void Drops_can_be_turned_off_for_every_section()
    {
        var target = Database("prod", [Obj(Schema("old"), 1), Obj(View("V"), 2), Obj(Table("T"), 3, rowCount: 0)]);

        var script = Build(Database("dev", []), target, new DeploymentOptions { IncludeDrops = false, AllowDataLoss = true });

        Assert.DoesNotContain("DROP ", script.Sql);
        Assert.Empty(script.Included);
    }

    [Fact]
    public void Removed_types_are_only_dropped_on_request()
    {
        var target = Database("prod", [Obj(Alias("Old"), 1)]);

        Assert.DoesNotContain("DROP TYPE", Build(Database("dev", []), target).Sql);
        Assert.Contains("DROP TYPE [dbo].[Old]", Build(Database("dev", []), target, new DeploymentOptions { DropRemovedTypes = true }).Sql);
    }

    // What is not scripted

    [Fact]
    public void Kinds_without_a_section_are_out_of_scope_and_named_in_the_header()
    {
        var sequence = new ObjectKey("dbo", "Numbers", ObjectKind.Sequence);
        var (source, target) = Mixed();
        source.Objects[sequence] = Obj(sequence, 9);

        var script = Build(source, target);

        Assert.Equal([sequence], script.OutOfScope);
        Assert.Contains("Not scripted, no generator for the object kind yet (1):", script.Sql);
        Assert.Contains("Sequence [dbo].[Numbers]", script.Sql);
    }

    [Fact]
    public void Skipped_objects_are_named_in_the_header_with_their_reason()
    {
        var (source, target) = Mixed();
        source.Objects[Proc("Hidden")] = Obj(Proc("Hidden"), 9);

        var script = Build(source, target);

        Assert.Contains(script.Skipped, s => s.Key == Proc("Hidden"));
        Assert.Contains("Skipped (1):", script.Sql);
        Assert.Contains("Procedure [dbo].[Hidden]: no definition text", script.Sql);
    }

    [Fact]
    public void Header_text_cannot_close_its_comment_early()
    {
        var key = Proc("Odd*/Name");
        var script = Build(Database("dev", [Obj(key, 1)]), Database("prod", []));

        var header = script.Sql[..(script.Sql.IndexOf("*/" + Environment.NewLine, StringComparison.Ordinal) + 2)];
        Assert.Contains("Odd* /Name", header);
    }

    [Fact]
    public void Validation_of_new_constraints_is_passed_to_the_table_section()
    {
        var key = Table("T");
        var source = Obj(key, 1, columns: [Column("Id")]);
        source.CheckDefinitions = [new CheckDefinition("CK_Positive", "([Id]>(0))", IsSystemNamed: false)];
        var target = Obj(key, 2, columns: [Column("Id")], rowCount: 0);
        target.CheckDefinitions = [];

        var sql = Build(Database("dev", [source]), Database("prod", [target]), new DeploymentOptions { ValidateNewConstraints = false }).Sql;

        Assert.Contains("WITH NOCHECK ADD CONSTRAINT [CK_Positive]", sql);
    }
}
