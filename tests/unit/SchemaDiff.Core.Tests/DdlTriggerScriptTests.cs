using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>Database level DDL triggers: no schema, ON DATABASE, and their enabled state.</summary>
public class DdlTriggerScriptTests
{
    private static readonly ObjectKey Key = new(string.Empty, "audit_ddl", ObjectKind.DdlTrigger);

    private const string Body = "CREATE TRIGGER [audit_ddl] ON DATABASE FOR CREATE_TABLE AS PRINT 'x'";

    private static ObjectSnapshot Ddl(int hash, bool disabled, string body = Body)
    {
        var snapshot = Obj(Key, (UInt128)hash, body).WithPart("attributes", $"disabled={(disabled ? 1 : 0)}");
        snapshot.IsDisabled = disabled;
        return snapshot;
    }

    private static string Generate(DatabaseSnapshot source, DatabaseSnapshot target) =>
        ModuleScriptGenerator.Generate(FixtureCompare.Compare(source, target), new ScriptOptions { WrapInTransaction = false }).Sql;

    [Fact]
    public void New_ddl_trigger_is_created()
    {
        Assert.Contains(Body, Generate(Database("dev", [Ddl(1, false)]), Database("prod", [])));
    }

    [Fact]
    public void New_disabled_ddl_trigger_is_disabled_on_the_database()
    {
        var sql = Generate(Database("dev", [Ddl(1, true)]), Database("prod", []));

        Assert.Contains("DISABLE TRIGGER [audit_ddl] ON DATABASE;", sql);
    }

    [Fact]
    public void Changed_ddl_trigger_is_altered_and_its_state_set()
    {
        var source = Ddl(1, false, Body + " -- v2").WithPart("body", "v2");
        var target = Ddl(2, true).WithPart("body", "v1");

        var sql = Generate(Database("dev", [source]), Database("prod", [target]));

        Assert.Contains("ALTER TRIGGER [audit_ddl] ON DATABASE", sql);
        Assert.Contains("ENABLE TRIGGER [audit_ddl] ON DATABASE;", sql);
    }

    [Fact]
    public void State_change_alone_is_not_an_alter()
    {
        var sql = Generate(Database("dev", [Ddl(1, true)]), Database("prod", [Ddl(2, false)]));

        Assert.DoesNotContain("ALTER TRIGGER", sql);
        Assert.Contains("DISABLE TRIGGER [audit_ddl] ON DATABASE;", sql);
    }

    [Fact]
    public void Removed_ddl_trigger_is_dropped_on_the_database()
    {
        var sql = Generate(Database("dev", []), Database("prod", [Ddl(1, false)]));

        Assert.Contains("IF EXISTS (SELECT 1 FROM sys.triggers WHERE parent_class = 0 AND name = N'audit_ddl')", sql);
        Assert.Contains("    DROP TRIGGER [audit_ddl] ON DATABASE;", sql);
    }
}
