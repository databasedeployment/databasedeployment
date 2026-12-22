using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Views, procedures, functions and DML triggers, and the schemas they need. New modules are
/// created in dependency order, changed ones are altered, removed ones dropped behind an existence
/// check. Modules cannot lose data, so nothing here is gated.
/// </summary>
public class ModuleScriptGeneratorTests
{
    private static ObjectKey Function(string name, string schema = "dbo") => new(schema, name, ObjectKind.ScalarFunction);

    private static ObjectKey InlineFunction(string name, string schema = "dbo") => new(schema, name, ObjectKind.InlineTableFunction);

    private static ScriptResult Generate(DatabaseSnapshot source, DatabaseSnapshot target, ScriptOptions? options = null) =>
        ModuleScriptGenerator.Generate(FixtureCompare.Compare(source, target), options ?? NoTransaction);

    private static readonly ScriptOptions NoTransaction = new() { WrapInTransaction = false };

    private static int At(string sql, string text) => sql.IndexOf(text, StringComparison.Ordinal);

    private static ObjectSnapshot TriggerObj(ObjectKey key, UInt128 hash, ObjectKey parent, bool disabled, string? body = null)
    {
        var snapshot = Obj(key, hash, body ?? $"CREATE TRIGGER [{key.Schema}].[{key.Name}] ON [{parent.Schema}].[{parent.Name}] AFTER INSERT AS SELECT 1",
            parent: parent);
        snapshot.IsDisabled = disabled;
        return snapshot;
    }

    [Fact]
    public void Added_view_is_created_from_its_definition()
    {
        var key = View("NewView");
        var script = Generate(Database("dev", [Obj(key, 1, "CREATE VIEW [dbo].[NewView] AS SELECT 1 AS x")]), Database("prod", []));

        Assert.Contains(key, script.Included);
        Assert.Contains("CREATE VIEW [dbo].[NewView] AS SELECT 1 AS x" + Environment.NewLine + "GO", script.Sql);
    }

    [Fact]
    public void Changed_procedure_is_altered_not_created()
    {
        var key = Proc("P");
        var script = Generate(
            Database("dev", [Obj(key, 1, "CREATE PROCEDURE [dbo].[P] AS SELECT 2")]),
            Database("prod", [Obj(key, 2, "CREATE PROCEDURE [dbo].[P] AS SELECT 1")]));

        Assert.Contains(key, script.Included);
        Assert.Contains("ALTER PROCEDURE [dbo].[P] AS SELECT 2", script.Sql);
        Assert.DoesNotContain("CREATE PROCEDURE", script.Sql);
    }

    [Fact]
    public void Every_module_batch_starts_with_its_own_set_options()
    {
        var key = View("V");
        var source = Database("dev", [Obj(key, 1, "CREATE VIEW [dbo].[V] AS SELECT 1 AS x", ansiNulls: true, quotedIdentifier: false)]);

        var sql = Generate(source, Database("prod", [])).Sql;

        var expected = string.Join(Environment.NewLine,
            "SET ANSI_NULLS ON;", "SET QUOTED_IDENTIFIER OFF;", "GO", "CREATE VIEW [dbo].[V] AS SELECT 1 AS x", "GO");
        Assert.Contains(expected, sql);
    }

    [Fact]
    public void Removed_module_is_dropped_behind_an_object_id_check()
    {
        var key = View("Legacy");
        var script = Generate(Database("dev", []), Database("prod", [Obj(key, 1, "CREATE VIEW [dbo].[Legacy] AS SELECT 1 AS x")]));

        Assert.Contains(key, script.Included);
        Assert.Contains("IF OBJECT_ID(N'[dbo].[Legacy]', N'V') IS NOT NULL" + Environment.NewLine + "    DROP VIEW [dbo].[Legacy];", script.Sql);
    }

    [Theory]
    [InlineData(ObjectKind.Procedure, "P", "PROCEDURE")]
    [InlineData(ObjectKind.ScalarFunction, "FN", "FUNCTION")]
    [InlineData(ObjectKind.InlineTableFunction, "IF", "FUNCTION")]
    [InlineData(ObjectKind.TableFunction, "TF", "FUNCTION")]
    [InlineData(ObjectKind.Trigger, "TR", "TRIGGER")]
    public void Drop_uses_the_type_code_and_keyword_of_the_kind(ObjectKind kind, string typeCode, string keyword)
    {
        var key = new ObjectKey("dbo", "Old", kind);
        var sql = Generate(Database("dev", []), Database("prod", [Obj(key, 1)])).Sql;

        Assert.Contains($"IF OBJECT_ID(N'[dbo].[Old]', N'{typeCode}') IS NOT NULL", sql);
        Assert.Contains($"    DROP {keyword} [dbo].[Old];", sql);
    }

    [Fact]
    public void Removed_module_is_left_alone_when_drops_are_off()
    {
        var key = View("Legacy");
        var script = Generate(Database("dev", []), Database("prod", [Obj(key, 1)]),
            NoTransaction with { IncludeDrops = false });

        Assert.DoesNotContain("DROP VIEW", script.Sql);
        Assert.Contains(key, script.OutOfScope);
    }

    [Fact]
    public void Names_with_brackets_and_quotes_are_escaped()
    {
        var key = View("Odd]Na'me");
        var sql = Generate(Database("dev", []), Database("prod", [Obj(key, 1)])).Sql;

        Assert.Contains("IF OBJECT_ID(N'[dbo].[Odd]]Na''me]', N'V') IS NOT NULL", sql);
        Assert.Contains("DROP VIEW [dbo].[Odd]]Na'me];", sql);
    }

    [Fact]
    public void New_modules_are_created_after_the_modules_they_reference()
    {
        var a = View("ViewA");
        var b = View("ViewB");
        var f = Function("Total");
        var references = new Dictionary<ObjectKey, List<ObjectKey>>(ObjectKeyComparer.CaseInsensitive)
        {
            [a] = [b],
            [b] = [f],
        };
        var source = Database("dev",
        [
            Obj(a, 1, "CREATE VIEW [dbo].[ViewA] AS SELECT x FROM [dbo].[ViewB]"),
            Obj(b, 2, "CREATE VIEW [dbo].[ViewB] AS SELECT [dbo].[Total]() AS x"),
            Obj(f, 3, "CREATE FUNCTION [dbo].[Total]() RETURNS int AS BEGIN RETURN 1 END"),
        ], references);

        var script = Generate(source, Database("prod", []));

        Assert.True(At(script.Sql, "CREATE FUNCTION [dbo].[Total]") < At(script.Sql, "CREATE VIEW [dbo].[ViewB]"));
        Assert.True(At(script.Sql, "CREATE VIEW [dbo].[ViewB]") < At(script.Sql, "CREATE VIEW [dbo].[ViewA]"));
        Assert.False(script.HadDependencyCycle);
    }

    [Fact]
    public void A_reference_cycle_is_reported_and_everything_is_still_written()
    {
        var a = Proc("A");
        var b = Proc("B");
        var references = new Dictionary<ObjectKey, List<ObjectKey>>(ObjectKeyComparer.CaseInsensitive)
        {
            [a] = [b],
            [b] = [a],
        };
        var source = Database("dev",
        [
            Obj(a, 1, "CREATE PROCEDURE [dbo].[A] AS EXEC [dbo].[B]"),
            Obj(b, 2, "CREATE PROCEDURE [dbo].[B] AS EXEC [dbo].[A]"),
        ], references);

        var script = Generate(source, Database("prod", []));

        Assert.True(script.HadDependencyCycle);
        Assert.Equal(2, script.Included.Count);
    }

    [Fact]
    public void Removed_modules_are_dropped_before_the_modules_they_reference()
    {
        var outer = View("Outer");
        var inner = View("Inner");
        var references = new Dictionary<ObjectKey, List<ObjectKey>>(ObjectKeyComparer.CaseInsensitive)
        {
            [outer] = [inner],
        };
        var target = Database("prod", [Obj(inner, 1), Obj(outer, 2)], references);

        var sql = Generate(Database("dev", []), target).Sql;

        Assert.True(At(sql, "DROP VIEW [dbo].[Outer]") < At(sql, "DROP VIEW [dbo].[Inner]"),
            "a schema bound view blocks the drop of the view it reads, so it goes first");
    }

    [Fact]
    public void Drops_run_before_creates_and_creates_before_alters()
    {
        var gone = Proc("Gone");
        var added = Proc("Added");
        var changed = Proc("Changed");
        var source = Database("dev",
        [
            Obj(added, 1, "CREATE PROCEDURE [dbo].[Added] AS SELECT 1"),
            Obj(changed, 2, "CREATE PROCEDURE [dbo].[Changed] AS EXEC [dbo].[Added]"),
        ]);
        var target = Database("prod", [Obj(gone, 3), Obj(changed, 4, "CREATE PROCEDURE [dbo].[Changed] AS SELECT 0")]);

        var sql = Generate(source, target).Sql;

        Assert.True(At(sql, "DROP PROCEDURE [dbo].[Gone]") < At(sql, "CREATE PROCEDURE [dbo].[Added]"));
        Assert.True(At(sql, "CREATE PROCEDURE [dbo].[Added]") < At(sql, "ALTER PROCEDURE [dbo].[Changed]"));
    }

    [Fact]
    public void Inline_function_is_scripted_like_any_other_module()
    {
        var key = InlineFunction("Rows");
        var script = Generate(
            Database("dev", [Obj(key, 1, "CREATE FUNCTION [dbo].[Rows]() RETURNS TABLE AS RETURN SELECT 2 AS x")]),
            Database("prod", [Obj(key, 2, "CREATE FUNCTION [dbo].[Rows]() RETURNS TABLE AS RETURN SELECT 1 AS x")]));

        Assert.Contains("ALTER FUNCTION [dbo].[Rows]() RETURNS TABLE AS RETURN SELECT 2 AS x", script.Sql);
    }

    [Fact]
    public void Module_without_a_definition_is_skipped_with_a_reason()
    {
        var key = Proc("Hidden");
        var script = Generate(Database("dev", [Obj(key, 1)]), Database("prod", []));

        Assert.Empty(script.Included);
        Assert.Contains(script.Skipped, s => s.Key == key && s.Reason.Contains("definition", StringComparison.Ordinal));
    }

    [Fact]
    public void Module_that_could_not_be_compared_is_skipped()
    {
        var key = Proc("Encrypted");
        var script = Generate(Database("dev", [Obj(key, 1, incomparable: true)]), Database("prod", [Obj(key, 1, incomparable: true)]));

        Assert.Empty(script.Sql);
        Assert.Contains(script.Skipped, s => s.Key == key);
    }

    [Fact]
    public void Changed_module_that_cannot_be_tokenized_is_skipped()
    {
        var key = Proc("Broken");
        var script = Generate(
            Database("dev", [Obj(key, 1, "CREATE PROCEDURE [dbo].[Broken] AS SELECT 'open")]),
            Database("prod", [Obj(key, 2, "CREATE PROCEDURE [dbo].[Broken] AS SELECT 1")]));

        Assert.Empty(script.Included);
        Assert.Contains(script.Skipped, s => s.Key == key && s.Reason.Contains("ALTER", StringComparison.Ordinal));
    }

    [Fact]
    public void Added_schema_is_created_before_any_module()
    {
        var schema = Schema("staging");
        var view = View("V", "staging");
        var source = Database("dev", [Obj(schema, 1), Obj(view, 2, "CREATE VIEW [staging].[V] AS SELECT 1 AS x")]);

        var script = Generate(source, Database("prod", []));

        Assert.Contains(schema, script.Included);
        Assert.Contains("IF SCHEMA_ID(N'staging') IS NULL" + Environment.NewLine + "    EXECUTE (N'CREATE SCHEMA [staging]');", script.Sql);
        Assert.True(At(script.Sql, "CREATE SCHEMA") < At(script.Sql, "CREATE VIEW"));
    }

    [Fact]
    public void Schema_with_odd_characters_is_quoted_inside_the_dynamic_sql()
    {
        var sql = Generate(Database("dev", [Obj(Schema("it's]odd"), 1)]), Database("prod", [])).Sql;

        Assert.Contains("IF SCHEMA_ID(N'it''s]odd') IS NULL", sql);
        Assert.Contains("EXECUTE (N'CREATE SCHEMA [it''s]]odd]');", sql);
    }

    [Fact]
    public void Removed_schema_is_dropped_after_the_modules()
    {
        var schema = Schema("old");
        var view = View("V", "old");
        var target = Database("prod", [Obj(schema, 1), Obj(view, 2)]);

        var script = Generate(Database("dev", []), target);

        Assert.Contains("IF SCHEMA_ID(N'old') IS NOT NULL" + Environment.NewLine + "    DROP SCHEMA [old];", script.Sql);
        Assert.True(At(script.Sql, "DROP VIEW [old].[V]") < At(script.Sql, "DROP SCHEMA [old]"));
    }

    [Fact]
    public void Schemas_only_writes_the_new_schemas_and_nothing_else()
    {
        var source = Database("dev", [Obj(Schema("staging"), 1), Obj(View("V"), 2, "CREATE VIEW [dbo].[V] AS SELECT 1 AS x")]);
        var target = Database("prod", [Obj(Schema("old"), 3)]);

        var script = Generate(source, target, NoTransaction with { SchemasOnly = true });

        Assert.Contains("CREATE SCHEMA [staging]", script.Sql);
        Assert.DoesNotContain("DROP SCHEMA", script.Sql);
        Assert.DoesNotContain("VIEW", script.Sql);
        Assert.Equal([Schema("staging")], script.Included);
        Assert.Empty(script.OutOfScope);
    }

    [Fact]
    public void Missing_schemas_are_left_out_when_turned_off()
    {
        var script = Generate(Database("dev", [Obj(Schema("staging"), 1)]), Database("prod", []),
            NoTransaction with { CreateMissingSchemas = false });

        Assert.DoesNotContain("CREATE SCHEMA", script.Sql);
        Assert.Empty(script.OutOfScope);
    }

    [Fact]
    public void Tables_and_other_kinds_are_reported_as_out_of_scope()
    {
        var table = Table("Orders");
        var sequence = new ObjectKey("dbo", "Numbers", ObjectKind.Sequence);
        var source = Database("dev", [Obj(table, 1, columns: [Column("Id")]), Obj(sequence, 2)]);
        var target = Database("prod", [Obj(table, 3, columns: [Column("Id"), Column("Old")])]);

        var script = Generate(source, target);

        Assert.Contains(table, script.OutOfScope);
        Assert.Contains(sequence, script.OutOfScope);
        Assert.Empty(script.Sql);
    }

    [Fact]
    public void Kinds_handled_by_other_sections_are_not_out_of_scope()
    {
        var table = Table("Orders");
        var type = new ObjectKey("dbo", "Money", ObjectKind.UserDefinedType);
        var source = Database("dev", [Obj(table, 1), Obj(type, 2)]);

        var script = Generate(source, Database("prod", []), NoTransaction with
        {
            TablesHandledElsewhere = true,
            HandledElsewhere = new HashSet<ObjectKind> { ObjectKind.UserDefinedType },
        });

        Assert.Empty(script.OutOfScope);
    }

    [Fact]
    public void Standalone_script_is_wrapped_in_one_transaction()
    {
        var key = Proc("P");
        var sql = ModuleScriptGenerator.Generate(FixtureCompare.Compare(
            Database("dev", [Obj(key, 1, "CREATE PROCEDURE [dbo].[P] AS SELECT 1")]), Database("prod", []))).Sql;

        Assert.StartsWith("SET XACT_ABORT ON;", sql);
        Assert.True(At(sql, "BEGIN TRANSACTION;") < At(sql, "CREATE PROCEDURE"));
        Assert.True(At(sql, "CREATE PROCEDURE") < At(sql, "IF @@TRANCOUNT > 0 COMMIT TRANSACTION;"));
    }

    [Fact]
    public void Nothing_to_do_gives_an_empty_script_even_with_a_transaction()
    {
        var script = ModuleScriptGenerator.Generate(FixtureCompare.Compare(Database("dev", []), Database("prod", [])));

        Assert.Equal(string.Empty, script.Sql);
        Assert.True(script.IsEmpty);
    }

    // DML triggers

    [Fact]
    public void New_trigger_on_an_existing_table_is_created()
    {
        var table = Table("T");
        var trigger = Trigger("TR");
        var source = Database("dev", [Obj(table, 9), TriggerObj(trigger, 1, table, disabled: false)]);

        var script = Generate(source, Database("prod", [Obj(table, 9)]));

        Assert.Contains(trigger, script.Included);
        Assert.Contains("CREATE TRIGGER [dbo].[TR] ON [dbo].[T]", script.Sql);
        Assert.DoesNotContain("ENABLE TRIGGER", script.Sql);
    }

    [Fact]
    public void New_trigger_that_is_disabled_in_the_source_is_disabled_after_create()
    {
        var table = Table("T");
        var trigger = Trigger("TR");
        var source = Database("dev", [Obj(table, 9), TriggerObj(trigger, 1, table, disabled: true)]);

        var sql = Generate(source, Database("prod", [Obj(table, 9)])).Sql;

        Assert.True(At(sql, "CREATE TRIGGER") < At(sql, "DISABLE TRIGGER [dbo].[TR] ON [dbo].[T];"));
    }

    [Fact]
    public void Changed_trigger_disabled_in_the_source_is_disabled_explicitly()
    {
        var table = Table("T");
        var trigger = Trigger("TR");
        var source = Database("dev", [Obj(table, 9), TriggerObj(trigger, 1, table, disabled: true, "CREATE TRIGGER [dbo].[TR] ON [dbo].[T] AFTER INSERT AS SELECT 2")]);
        var target = Database("prod", [Obj(table, 9), TriggerObj(trigger, 2, table, disabled: false)]);

        var sql = Generate(source, target).Sql;

        Assert.Contains("ALTER TRIGGER [dbo].[TR]", sql);
        Assert.Contains("DISABLE TRIGGER [dbo].[TR] ON [dbo].[T];", sql);
    }

    [Fact]
    public void Changed_trigger_enabled_in_the_source_is_enabled_explicitly()
    {
        // ALTER TRIGGER keeps the disabled state of the target, so the source state is set again.
        var table = Table("T");
        var trigger = Trigger("TR");
        var source = Database("dev", [Obj(table, 9), TriggerObj(trigger, 1, table, disabled: false, "CREATE TRIGGER [dbo].[TR] ON [dbo].[T] AFTER INSERT AS SELECT 2")]);
        var target = Database("prod", [Obj(table, 9), TriggerObj(trigger, 2, table, disabled: true)]);

        var sql = Generate(source, target).Sql;

        Assert.True(At(sql, "ALTER TRIGGER") < At(sql, "ENABLE TRIGGER [dbo].[TR] ON [dbo].[T];"));
    }

    [Fact]
    public void Trigger_whose_only_change_is_its_state_is_not_altered()
    {
        var table = Table("T");
        var trigger = Trigger("TR");
        var sourceTrigger = TriggerObj(trigger, 1, table, disabled: true);
        var targetTrigger = TriggerObj(trigger, 2, table, disabled: false);
        sourceTrigger.Parts["body"] = 7;
        targetTrigger.Parts["body"] = 7;
        sourceTrigger.Parts["attributes"] = 1;
        targetTrigger.Parts["attributes"] = 2;

        var script = Generate(Database("dev", [Obj(table, 9), sourceTrigger]), Database("prod", [Obj(table, 9), targetTrigger]));

        Assert.Contains(trigger, script.Included);
        Assert.DoesNotContain("ALTER TRIGGER", script.Sql);
        Assert.Contains("DISABLE TRIGGER [dbo].[TR] ON [dbo].[T];", script.Sql);
    }

    [Fact]
    public void Trigger_on_a_table_missing_from_the_target_is_skipped()
    {
        var table = Table("NewTable");
        var trigger = Trigger("trg_NewTable");
        var source = Database("dev", [Obj(table, 1), TriggerObj(trigger, 2, table, disabled: false)]);

        var script = Generate(source, Database("prod", []));

        Assert.DoesNotContain(trigger, script.Included);
        Assert.Contains(script.Skipped, s => s.Key == trigger && s.Reason.Contains("NewTable", StringComparison.Ordinal));
    }

    [Fact]
    public void Trigger_on_a_new_table_is_created_when_tables_are_scripted_in_the_same_run()
    {
        var table = Table("NewTable");
        var trigger = Trigger("trg_NewTable");
        var source = Database("dev", [Obj(table, 1), TriggerObj(trigger, 2, table, disabled: false)]);

        var script = Generate(source, Database("prod", []), NoTransaction with { TablesHandledElsewhere = true });

        Assert.Contains(trigger, script.Included);
    }
}
