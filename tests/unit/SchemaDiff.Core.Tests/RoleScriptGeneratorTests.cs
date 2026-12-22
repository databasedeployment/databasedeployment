using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Users and roles: created before everything else, owners and memberships kept, and removed ones
/// dropped at the very end after their memberships and owned schemas are handed over.
/// </summary>
public class RoleScriptGeneratorTests
{
    private static ObjectKey Role(string name) => new(string.Empty, name, ObjectKind.Role);

    private static ObjectKey User(string name) => new(string.Empty, name, ObjectKind.User);

    private static ObjectSnapshot RoleObj(string name, int hash, string? owner = "dbo", params string[] members)
    {
        var snapshot = Obj(Role(name), (UInt128)hash);
        if (owner is not null) snapshot.WithPart("owner", $"owner|{owner}");
        if (members.Length > 0) snapshot.WithPart("members", string.Join('\n', members.Select(m => $"member|{m}")));
        return snapshot;
    }

    private static ObjectSnapshot UserObj(string name, int hash, string type = "S", string schema = "dbo") =>
        Obj(User(name), (UInt128)hash).WithPart("definition", $"user|type={type}|schema={schema}");

    private static RoleScriptResult Generate(DatabaseSnapshot source, DatabaseSnapshot target) =>
        RoleScriptGenerator.Generate(FixtureCompare.Compare(source, target));

    private static RoleScriptResult Drops(DatabaseSnapshot source, DatabaseSnapshot target, bool includeDrops = true) =>
        RoleScriptGenerator.GenerateDrops(FixtureCompare.Compare(source, target), new RoleScriptOptions { IncludeDrops = includeDrops });

    private static int At(string sql, string text) => sql.IndexOf(text, StringComparison.Ordinal);

    [Fact]
    public void New_sql_user_is_created_without_login()
    {
        var script = Generate(Database("dev", [UserObj("app", 1)]), Database("prod", []));

        Assert.Contains("CREATE USER [app] WITHOUT LOGIN;", script.Sql);
        Assert.Contains(User("app"), script.Included);
    }

    [Fact]
    public void New_user_keeps_its_default_schema()
    {
        var sql = Generate(Database("dev", [UserObj("app", 1, schema: "sales")]), Database("prod", [])).Sql;

        Assert.Contains("CREATE USER [app] WITHOUT LOGIN WITH DEFAULT_SCHEMA = [sales];", sql);
    }

    [Fact]
    public void New_windows_user_is_created_only_when_the_login_exists()
    {
        var sql = Generate(Database("dev", [UserObj(@"CORP\ops", 1, type: "G")]), Database("prod", [])).Sql;

        Assert.Contains(@"IF SUSER_ID(N'CORP\ops') IS NOT NULL", sql);
        Assert.Contains(@"    CREATE USER [CORP\ops] FOR LOGIN [CORP\ops];", sql);
    }

    [Fact]
    public void External_user_is_left_for_a_manual_step()
    {
        var script = Generate(Database("dev", [UserObj("someone@example.com", 1, type: "E")]), Database("prod", []));

        Assert.Empty(script.Sql);
        Assert.Contains(script.Skipped, s => s.Reason.Contains("identity provider", StringComparison.Ordinal));
    }

    [Fact]
    public void Changed_default_schema_is_altered()
    {
        var script = Generate(Database("dev", [UserObj("app", 1, schema: "sales")]), Database("prod", [UserObj("app", 2)]));

        Assert.Contains("ALTER USER [app] WITH DEFAULT_SCHEMA = [sales];", script.Sql);
    }

    [Fact]
    public void Changed_user_type_is_reported()
    {
        var script = Generate(Database("dev", [UserObj("app", 1, type: "U")]), Database("prod", [UserObj("app", 2, type: "S")]));

        Assert.Empty(script.Sql);
        Assert.Contains(script.Skipped, s => s.Key == User("app") && s.Reason.Contains("S to U", StringComparison.Ordinal));
    }

    [Fact]
    public void New_role_is_created_with_its_owner_and_members_after_the_users()
    {
        var source = Database("dev", [UserObj("app", 1), RoleObj("readers", 2, "app", "app")]);

        var sql = Generate(source, Database("prod", [])).Sql;

        Assert.True(At(sql, "CREATE USER [app]") < At(sql, "CREATE ROLE [readers] AUTHORIZATION [app];"));
        Assert.True(At(sql, "CREATE ROLE [readers]") < At(sql, "ALTER ROLE [readers] ADD MEMBER [app];"));
    }

    [Fact]
    public void A_new_role_can_be_a_member_of_another_new_role()
    {
        var source = Database("dev", [RoleObj("a_outer", 1, "dbo", "b_inner"), RoleObj("b_inner", 2)]);

        var sql = Generate(source, Database("prod", [])).Sql;

        Assert.True(At(sql, "CREATE ROLE [b_inner];") < At(sql, "ALTER ROLE [a_outer] ADD MEMBER [b_inner];"));
    }

    [Fact]
    public void Membership_changes_add_and_drop_members()
    {
        var source = Database("dev", [UserObj("a", 1), UserObj("b", 1), RoleObj("readers", 2, "dbo", "b")]);
        var target = Database("prod", [UserObj("a", 1), UserObj("b", 1), RoleObj("readers", 3, "dbo", "a")]);

        var sql = Generate(source, target).Sql;

        Assert.True(At(sql, "ALTER ROLE [readers] DROP MEMBER [a];") < At(sql, "ALTER ROLE [readers] ADD MEMBER [b];"));
    }

    [Fact]
    public void Fixed_role_memberships_are_scripted_too()
    {
        var source = Database("dev", [UserObj("app", 1), RoleObj("db_datareader", 2, null, "app")]);
        var target = Database("prod", [UserObj("app", 1), RoleObj("db_datareader", 3, null)]);

        var script = Generate(source, target);

        Assert.Contains("ALTER ROLE [db_datareader] ADD MEMBER [app];", script.Sql);
        Assert.DoesNotContain("AUTHORIZATION", script.Sql);
    }

    [Fact]
    public void Owner_change_is_altered()
    {
        var source = Database("dev", [UserObj("owner2", 1), RoleObj("readers", 2, "owner2")]);
        var target = Database("prod", [UserObj("owner2", 1), RoleObj("readers", 3, "dbo")]);

        Assert.Contains("ALTER AUTHORIZATION ON ROLE::[readers] TO [owner2];", Generate(source, target).Sql);
    }

    [Fact]
    public void Member_that_will_not_exist_is_reported_instead_of_failing()
    {
        var script = Generate(Database("dev", [RoleObj("readers", 1, "dbo", "ghost")]), Database("prod", []));

        Assert.DoesNotContain("ghost", script.Sql);
        Assert.Contains(script.Skipped, s => s.Reason.Contains("ghost", StringComparison.Ordinal));
    }

    [Fact]
    public void Change_of_extended_properties_alone_is_left_to_their_section()
    {
        var source = Database("dev", [UserObj("app", 1).WithPart("extendedProperties", "ep|principal|MS_Description=new")]);
        var target = Database("prod", [UserObj("app", 1).WithPart("extendedProperties", "ep|principal|MS_Description=old")]);

        var script = Generate(source, target);

        Assert.Empty(script.Sql);
        Assert.Empty(script.Included);
    }

    [Fact]
    public void Removed_role_loses_its_members_and_owned_schemas_before_the_drop()
    {
        var script = Drops(Database("dev", []), Database("prod", [RoleObj("old_role", 1, "dbo", "x")]));

        Assert.Contains("IF DATABASE_PRINCIPAL_ID(N'old_role') IS NOT NULL", script.Sql);
        Assert.Contains("ALTER AUTHORIZATION ON SCHEMA::", script.Sql);
        Assert.Contains("DROP MEMBER", script.Sql);
        Assert.True(At(script.Sql, "EXEC sys.sp_executesql @handOver;") < At(script.Sql, "DROP ROLE [old_role];"));
    }

    [Fact]
    public void Roles_are_dropped_before_users()
    {
        var sql = Drops(Database("dev", []), Database("prod", [UserObj("a_user", 1), RoleObj("z_role", 2)])).Sql;

        Assert.True(At(sql, "DROP ROLE [z_role];") < At(sql, "DROP USER [a_user];"));
    }

    [Fact]
    public void Removed_principals_stay_when_drops_are_off()
    {
        var script = Drops(Database("dev", []), Database("prod", [UserObj("app", 1)]), includeDrops: false);

        Assert.Empty(script.Sql);
        Assert.Contains(script.Skipped, s => s.Key == User("app"));
    }

    [Fact]
    public void Generate_never_drops_and_drops_never_create()
    {
        var source = Database("dev", [UserObj("new", 1)]);
        var target = Database("prod", [UserObj("old", 2)]);

        Assert.DoesNotContain("DROP USER", Generate(source, target).Sql);
        Assert.DoesNotContain("CREATE USER", Drops(source, target).Sql);
    }
}
