using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Where the security, settings and full-text sections sit in the combined script, and which of
/// them run outside the transaction.
/// </summary>
public class DeploymentSectionOrderTests
{
    private static readonly ObjectKey DatabaseKey = new(string.Empty, "(database)", ObjectKind.Database);

    private static ObjectKey User(string name) => new(string.Empty, name, ObjectKind.User);

    private static ObjectSnapshot UserObj(string name, int hash) =>
        Obj(User(name), (UInt128)hash).WithPart("definition", "user|type=S|schema=dbo");

    private static DeploymentScript Build(DatabaseSnapshot source, DatabaseSnapshot target, DeploymentOptions? options = null) =>
        DeploymentScriptBuilder.Build(SchemaComparer.Compare(source, target), options);

    private static int At(string sql, string text) => sql.IndexOf(text, StringComparison.Ordinal);

    [Fact]
    public void Users_come_before_modules_and_grants_after_them()
    {
        var source = Database("dev",
        [
            UserObj("app", 1),
            Obj(Proc("P"), 2, "CREATE PROCEDURE [dbo].[P] WITH EXECUTE AS 'app' AS SELECT 1")
                .WithPart("permissions", "perm|obj|GRANT EXECUTE TO app")
                .WithPart("extendedProperties", "ep|obj|MS_Description=Entry point"),
        ]);

        var sql = Build(source, Database("prod", [])).Sql;

        Assert.True(At(sql, "CREATE USER [app]") < At(sql, "CREATE PROCEDURE [dbo].[P]"));
        Assert.True(At(sql, "CREATE PROCEDURE [dbo].[P]") < At(sql, "GRANT EXECUTE ON OBJECT::[dbo].[P] TO [app];"));
        Assert.True(At(sql, "GRANT EXECUTE") < At(sql, "sp_addextendedproperty"));
    }

    [Fact]
    public void Removed_principals_go_after_revokes_and_removed_types_after_tables()
    {
        var sequence = new ObjectKey("dbo", "Old", ObjectKind.Sequence);
        var source = Database("dev", [Obj(Table("T"), 1, columns: [Column("Id")])]);
        var target = Database("prod",
        [
            UserObj("gone", 2),
            Obj(Table("T"), 3, columns: [Column("Id")]).WithPart("permissions", "perm|obj|GRANT SELECT TO gone"),
            Obj(sequence, 4),
        ]);

        var sql = Build(source, target).Sql;

        Assert.True(At(sql, "REVOKE SELECT ON OBJECT::[dbo].[T] FROM [gone];") < At(sql, "DROP USER [gone];"));
        Assert.True(At(sql, "-- Removed types") < At(sql, "-- Removed users and roles"));
        Assert.Contains("DROP SEQUENCE [dbo].[Old];", sql);
    }

    [Fact]
    public void Scoped_configuration_runs_after_the_commit()
    {
        var source = Database("dev", [Obj(DatabaseKey, 1).WithPart("scopedConfiguration", "dbconfig|MAXDOP|value=2|secondary=-")]);
        var target = Database("prod", [Obj(DatabaseKey, 2)]);

        var script = Build(source, target);

        Assert.True(script.HasStepsOutsideTransaction);
        Assert.DoesNotContain("BEGIN TRANSACTION;", script.Sql);
        Assert.Contains("ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 2;", script.Sql);
        Assert.Contains("-- Database scoped configuration, outside the transaction", script.Sql);
        Assert.Contains("not allowed in a transaction", script.Sql);
    }

    [Fact]
    public void Full_text_index_is_dropped_before_the_transaction_and_created_after_it()
    {
        var index = new FullTextIndexDefinition("PK_Docs", "Cat", [new FullTextIndexColumn("Body", null, 0)], "AUTO", "SYSTEM", true);
        var source = Obj(Table("Docs"), 1, columns: [Column("Id"), Column("Body", "nvarchar", 2000)]).WithPart("fullText", "ft|new");
        source.FullTextIndex = index;
        var target = Obj(Table("Docs"), 2, columns: [Column("Id"), Column("Body", "nvarchar", 200)]).WithPart("fullText", "ft|new");
        target.FullTextIndex = index;

        var sql = Build(Database("dev", [source]), Database("prod", [target])).Sql;

        Assert.True(At(sql, "DROP FULLTEXT INDEX ON [dbo].[Docs];") < At(sql, "BEGIN TRANSACTION;"));
        Assert.True(At(sql, "ALTER COLUMN [Body]") < At(sql, "COMMIT TRANSACTION;"));
        Assert.True(At(sql, "COMMIT TRANSACTION;") < At(sql, "CREATE FULLTEXT INDEX ON [dbo].[Docs]"));
        Assert.True(At(sql, "CREATE FULLTEXT INDEX") < At(sql, "SET NOEXEC OFF;"));
    }

    [Fact]
    public void Plan_guide_drops_run_before_modules_and_creates_after_them()
    {
        var guide = new ObjectKey(string.Empty, "pg", ObjectKind.PlanGuide);
        var source = Database("dev", [Obj(Proc("P"), 1, "CREATE PROCEDURE [dbo].[P] AS SELECT 2"),
            Obj(guide, 2, "EXEC sp_create_plan_guide @name = N'pg', @stmt = N'SELECT 2', @type = N'OBJECT', @module_or_batch = N'dbo.P', @hints = N'OPTION (MAXDOP 1)';")
                .WithPart("definition", "planguide|new")]);
        var target = Database("prod", [Obj(Proc("P"), 3, "CREATE PROCEDURE [dbo].[P] AS SELECT 1"),
            Obj(guide, 4).WithPart("definition", "planguide|old")]);

        var sql = Build(source, target).Sql;

        Assert.True(At(sql, "sp_control_plan_guide N'DROP', N'pg'") < At(sql, "ALTER PROCEDURE [dbo].[P]"));
        Assert.True(At(sql, "ALTER PROCEDURE [dbo].[P]") < At(sql, "EXEC sp_create_plan_guide"));
    }

    [Fact]
    public void Every_extracted_kind_has_a_section()
    {
        var handled = DeploymentScriptBuilder.Sections.SelectMany(s => s.Kinds).ToHashSet();

        foreach (var kind in Enum.GetValues<ObjectKind>().Where(k => k != ObjectKind.Unknown))
            Assert.Contains(kind, handled);
    }

    [Fact]
    public void A_table_changed_only_in_its_permissions_is_not_reported_as_skipped()
    {
        var source = Database("dev", [UserObj("app", 1), Obj(Table("T"), 2, columns: [Column("Id")]).WithPart("permissions", "perm|obj|GRANT SELECT TO app")]);
        var target = Database("prod", [UserObj("app", 1), Obj(Table("T"), 3, columns: [Column("Id")])]);

        var script = Build(source, target);

        Assert.Empty(script.Skipped);
        Assert.Contains(Table("T"), script.Included);
        Assert.Contains("GRANT SELECT ON OBJECT::[dbo].[T] TO [app];", script.Sql);
    }
}
