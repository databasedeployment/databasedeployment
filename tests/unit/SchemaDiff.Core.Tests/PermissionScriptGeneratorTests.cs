using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// GRANT, DENY and REVOKE from the permissions part of objects, schemas and the database. Revokes
/// run first, a grantee that does not exist is reported, and a column permission is guarded.
/// </summary>
public class PermissionScriptGeneratorTests
{
    private static readonly ObjectKey DatabaseKey = new(string.Empty, "(database)", ObjectKind.Database);

    private static ObjectKey User(string name) => new(string.Empty, name, ObjectKind.User);

    private static ObjectSnapshot UserObj(string name) =>
        Obj(User(name), 1).WithPart("definition", "user|type=S|schema=dbo");

    private static ObjectSnapshot WithPermissions(ObjectSnapshot snapshot, params string[] lines) =>
        snapshot.WithPart("permissions", string.Join('\n', lines));

    private static PermissionScriptResult Generate(DatabaseSnapshot source, DatabaseSnapshot target, IReadOnlySet<ObjectKey>? created = null) =>
        PermissionScriptGenerator.Generate(FixtureCompare.Compare(source, target), created);

    [Fact]
    public void New_grant_on_an_object_is_written()
    {
        var source = Database("dev", [UserObj("app"), WithPermissions(Obj(Table("Orders"), 1), "perm|obj|GRANT SELECT TO app")]);
        var target = Database("prod", [UserObj("app"), Obj(Table("Orders"), 2)]);

        var script = Generate(source, target);

        Assert.Contains("GRANT SELECT ON OBJECT::[dbo].[Orders] TO [app];", script.Sql);
        Assert.Contains(Table("Orders"), script.Included);
    }

    [Fact]
    public void Permission_only_on_the_target_is_revoked()
    {
        var source = Database("dev", [UserObj("app"), Obj(Proc("P"), 1)]);
        var target = Database("prod", [UserObj("app"), WithPermissions(Obj(Proc("P"), 2), "perm|obj|GRANT EXECUTE TO app")]);

        Assert.Contains("REVOKE EXECUTE ON OBJECT::[dbo].[P] FROM [app];", Generate(source, target).Sql);
    }

    [Fact]
    public void Grant_that_becomes_a_deny_is_revoked_first()
    {
        var source = Database("dev", [UserObj("app"), WithPermissions(Obj(Table("T"), 1), "perm|obj|DENY DELETE TO app")]);
        var target = Database("prod", [UserObj("app"), WithPermissions(Obj(Table("T"), 2), "perm|obj|GRANT DELETE TO app")]);

        var sql = Generate(source, target).Sql;

        Assert.True(sql.IndexOf("REVOKE DELETE", StringComparison.Ordinal) < sql.IndexOf("DENY DELETE ON OBJECT::[dbo].[T] TO [app];", StringComparison.Ordinal));
    }

    [Fact]
    public void Grant_option_is_kept_and_revoked_with_cascade()
    {
        var source = Database("dev", [UserObj("app"), WithPermissions(Obj(Table("A"), 1), "perm|obj|GRANT_WITH_GRANT_OPTION SELECT TO app")]);
        var target = Database("prod", [UserObj("app"), WithPermissions(Obj(Table("A"), 2), "perm|obj|GRANT_WITH_GRANT_OPTION UPDATE TO app")]);

        var sql = Generate(source, target).Sql;

        Assert.Contains("GRANT SELECT ON OBJECT::[dbo].[A] TO [app] WITH GRANT OPTION;", sql);
        Assert.Contains("REVOKE UPDATE ON OBJECT::[dbo].[A] FROM [app] CASCADE;", sql);
    }

    [Fact]
    public void Column_permission_names_the_column_and_is_guarded()
    {
        var source = Database("dev", [UserObj("app"), WithPermissions(Obj(Table("T"), 1), "perm|col:Salary|DENY SELECT TO app")]);
        var target = Database("prod", [UserObj("app"), Obj(Table("T"), 2)]);

        var sql = Generate(source, target).Sql;

        Assert.Contains("IF COL_LENGTH(N'[dbo].[T]', N'Salary') IS NOT NULL", sql);
        Assert.Contains("    DENY SELECT ON OBJECT::[dbo].[T] ([Salary]) TO [app];", sql);
    }

    [Fact]
    public void Schema_and_database_permissions_use_their_own_target()
    {
        var source = Database("dev",
        [
            UserObj("app"),
            WithPermissions(Obj(Schema("sales"), 1), "perm|schema|GRANT SELECT TO app"),
            WithPermissions(Obj(DatabaseKey, 2), "perm|database|GRANT VIEW DEFINITION TO app"),
        ]);
        var target = Database("prod", [UserObj("app"), Obj(Schema("sales"), 3), Obj(DatabaseKey, 4)]);

        var sql = Generate(source, target).Sql;

        Assert.Contains("GRANT SELECT ON SCHEMA::[sales] TO [app];", sql);
        Assert.Contains("GRANT VIEW DEFINITION TO [app];", sql);
    }

    [Fact]
    public void New_object_gets_its_grants()
    {
        var source = Database("dev", [UserObj("app"), WithPermissions(Obj(View("V"), 1, "CREATE VIEW [dbo].[V] AS SELECT 1 AS x"), "perm|obj|GRANT SELECT TO app")]);
        var target = Database("prod", [UserObj("app")]);

        Assert.Contains("GRANT SELECT ON OBJECT::[dbo].[V] TO [app];", Generate(source, target).Sql);
    }

    [Fact]
    public void New_object_that_the_script_does_not_create_gets_nothing()
    {
        var source = Database("dev", [UserObj("app"), WithPermissions(Obj(View("V"), 1), "perm|obj|GRANT SELECT TO app")]);
        var created = new HashSet<ObjectKey>();

        var script = Generate(source, Database("prod", [UserObj("app")]), created);

        Assert.Empty(script.Sql);
        Assert.Contains(script.Skipped, s => s.Key == View("V"));
    }

    [Fact]
    public void Grantee_that_will_not_exist_is_reported()
    {
        var source = Database("dev", [WithPermissions(Obj(Table("T"), 1), "perm|obj|GRANT SELECT TO ghost")]);
        var target = Database("prod", [Obj(Table("T"), 2)]);

        var script = Generate(source, target);

        Assert.Empty(script.Sql);
        Assert.Contains(script.Skipped, s => s.Reason.Contains("ghost", StringComparison.Ordinal));
    }

    [Fact]
    public void Built_in_principals_and_principals_created_by_the_script_are_valid_grantees()
    {
        var source = Database("dev",
        [
            UserObj("newbie"),
            WithPermissions(Obj(Table("T"), 1), "perm|obj|GRANT SELECT TO newbie", "perm|obj|GRANT SELECT TO public"),
        ]);
        var target = Database("prod", [Obj(Table("T"), 2)]);

        var sql = Generate(source, target).Sql;

        Assert.Contains("TO [newbie];", sql);
        Assert.Contains("TO [public];", sql);
    }

    [Fact]
    public void Permission_name_with_spaces_and_odd_grantee_names_are_quoted()
    {
        var source = Database("dev", [UserObj("we]ird"), WithPermissions(Obj(DatabaseKey, 1), "perm|database|GRANT ALTER ANY USER TO we]ird")]);
        var target = Database("prod", [UserObj("we]ird"), Obj(DatabaseKey, 2)]);

        Assert.Contains("GRANT ALTER ANY USER TO [we]]ird];", Generate(source, target).Sql);
    }

    [Fact]
    public void Removed_objects_lose_their_permissions_with_the_drop()
    {
        var target = Database("prod", [UserObj("app"), WithPermissions(Obj(Table("Gone"), 1), "perm|obj|GRANT SELECT TO app")]);

        Assert.Empty(Generate(Database("dev", [UserObj("app")]), target).Sql);
    }
}
