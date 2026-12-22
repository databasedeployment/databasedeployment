using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Roles, users and permissions. Roles and users are top level objects. Permissions are a part of the
/// object they are granted on, so a new GRANT makes that object Changed. Grantees and members are kept
/// by name because principal ids differ between environments.
/// </summary>
public class SecurityComparisonTests
{
    private const int CustomerId = 100;
    private const int ReaderRoleId = 50;

    private static CatalogSet Catalog(
        IEnumerable<RoleRow>? roles = null,
        IEnumerable<RoleMemberRow>? members = null,
        IEnumerable<PermissionRow>? permissions = null,
        IEnumerable<UserRow>? users = null) => new()
    {
        DatabaseName = "test",
        ServerName = "TESTSRV",
        Schemas = [new SchemaRow(5, "sales")],
        Objects = [new ObjectRow(CustomerId, "dbo", "Customer", "U", DateTime.UnixEpoch, 0)],
        Columns = [Column(1, "Id"), Column(2, "Email")],
        Roles = [.. roles ?? []],
        RoleMembers = [.. members ?? []],
        Permissions = [.. permissions ?? []],
        Users = [.. users ?? []],
    };

    private static ColumnRow Column(int columnId, string name) => new(
        CustomerId, columnId, name, "sys", "int", 4, 10, 0, true, null, false, false, null, null, null, null, null, null, null);

    private static DatabaseSnapshot Build(CatalogSet catalog, SnapshotOptions? options = null) =>
        SnapshotBuilder.Build(catalog, new ExtractionReport(), options ?? SnapshotOptions.Default);

    private static readonly ObjectKey Customer = TestFactory.Table("Customer");

    [Fact]
    public void Role_only_in_the_source_is_Added()
    {
        var result = SchemaComparer.Compare(Build(Catalog(roles: [new RoleRow(ReaderRoleId, "Reader", "dbo")])), Build(Catalog()));

        var diff = Assert.Single(result.Differences);
        Assert.Equal((DiffKind.Added, ObjectKind.Role, "Reader"), (diff.Kind, diff.Key.Kind, diff.Key.Name));
    }

    [Fact]
    public void A_new_member_makes_the_role_Changed()
    {
        var role = new RoleRow(ReaderRoleId, "Reader", "dbo");
        var result = SchemaComparer.Compare(
            Build(Catalog(roles: [role], members: [new RoleMemberRow(ReaderRoleId, "AppUser")])),
            Build(Catalog(roles: [role])));

        var diff = Assert.Single(result.Differences);
        Assert.Equal((DiffKind.Changed, ObjectKind.Role), (diff.Kind, diff.Key.Kind));
        Assert.Equal(["members"], diff.ChangedParts);
        Assert.Equal("member|AppUser", result.Source.Objects[diff.Key].PartCanonical["members"]);
    }

    [Fact]
    public void Roles_are_matched_by_name_not_by_principal_id()
    {
        var source = Catalog(roles: [new RoleRow(5, "Reader", "dbo")], members: [new RoleMemberRow(5, "AppUser")]);
        var target = Catalog(roles: [new RoleRow(9, "Reader", "dbo")], members: [new RoleMemberRow(9, "AppUser")]);

        Assert.Empty(SchemaComparer.Compare(Build(source), Build(target)).Differences);
    }

    [Fact]
    public void A_fixed_role_compares_only_its_membership()
    {
        // The owner of db_datareader is dbo everywhere. Only who is in it can differ.
        var source = Catalog(roles: [new RoleRow(16390, "db_datareader", "dbo", IsFixed: true)],
            members: [new RoleMemberRow(16390, "AppUser")]);
        var target = Catalog(roles: [new RoleRow(16390, "db_datareader", "sa", IsFixed: true)]);

        var diff = Assert.Single(SchemaComparer.Compare(Build(source), Build(target)).Differences);
        Assert.Equal(["members"], diff.ChangedParts);
    }

    [Fact]
    public void A_role_owner_difference_is_detected()
    {
        var diff = Assert.Single(SchemaComparer.Compare(
            Build(Catalog(roles: [new RoleRow(ReaderRoleId, "Reader", "dbo")])),
            Build(Catalog(roles: [new RoleRow(ReaderRoleId, "Reader", "AppOwner")]))).Differences);

        Assert.Equal(["owner"], diff.ChangedParts);
    }

    [Fact]
    public void Users_are_compared_by_type_and_default_schema()
    {
        var sqlUser = new UserRow("app_user", "S", "app", 7);
        var otherSchema = sqlUser with { DefaultSchema = "dbo" };

        Assert.Empty(SchemaComparer.Compare(Build(Catalog(users: [sqlUser])), Build(Catalog(users: [sqlUser with { PrincipalId = 8 }]))).Differences);
        var diff = Assert.Single(SchemaComparer.Compare(Build(Catalog(users: [sqlUser])), Build(Catalog(users: [otherSchema]))).Differences);
        Assert.Equal((DiffKind.Changed, ObjectKind.User), (diff.Kind, diff.Key.Kind));
    }

    [Fact]
    public void An_object_permission_makes_its_object_Changed()
    {
        var result = SchemaComparer.Compare(
            Build(Catalog(permissions: [new PermissionRow(1, CustomerId, 0, "SELECT", "GRANT", "Reader")])),
            Build(Catalog()));

        var diff = Assert.Single(result.Differences);
        Assert.Equal((Customer, DiffKind.Changed), (diff.Key, diff.Kind));
        Assert.Equal(["permissions"], diff.ChangedParts);
        Assert.Equal("perm|obj|GRANT SELECT TO Reader", result.Source.Objects[Customer].PartCanonical["permissions"]);
    }

    [Fact]
    public void Deny_and_grant_are_different_permissions()
    {
        var diff = Assert.Single(SchemaComparer.Compare(
            Build(Catalog(permissions: [new PermissionRow(1, CustomerId, 0, "SELECT", "DENY", "Reader")])),
            Build(Catalog(permissions: [new PermissionRow(1, CustomerId, 0, "SELECT", "GRANT", "Reader")]))).Differences);

        Assert.Equal(["permissions"], diff.ChangedParts);
    }

    [Fact]
    public void A_column_permission_is_scoped_to_the_column_name()
    {
        var snapshot = Build(Catalog(permissions: [new PermissionRow(1, CustomerId, 2, "SELECT", "GRANT", "Reader")]));

        Assert.Equal("perm|col:Email|GRANT SELECT TO Reader", snapshot.Objects[Customer].PartCanonical["permissions"]);
    }

    [Fact]
    public void A_schema_permission_belongs_to_the_schema()
    {
        var diff = Assert.Single(SchemaComparer.Compare(
            Build(Catalog(permissions: [new PermissionRow(3, 5, 0, "EXECUTE", "GRANT", "Reader")])),
            Build(Catalog())).Differences);

        Assert.Equal((ObjectKind.Schema, "sales"), (diff.Key.Kind, diff.Key.Name));
        Assert.Equal(["permissions"], diff.ChangedParts);
    }

    [Fact]
    public void Permission_order_in_the_catalog_does_not_affect_the_hash()
    {
        var select = new PermissionRow(1, CustomerId, 0, "SELECT", "GRANT", "Reader");
        var insert = new PermissionRow(1, CustomerId, 0, "INSERT", "GRANT", "Writer");

        Assert.Empty(SchemaComparer.Compare(
            Build(Catalog(permissions: [select, insert])), Build(Catalog(permissions: [insert, select]))).Differences);
    }

    [Fact]
    public void IgnorePermissions_leaves_out_roles_users_and_permissions()
    {
        var options = SnapshotOptions.Default with { IgnorePermissions = true };
        var catalog = Catalog(
            roles: [new RoleRow(ReaderRoleId, "Reader", "dbo")],
            members: [new RoleMemberRow(ReaderRoleId, "app_team")],
            users: [new UserRow("app_user", "S", "dbo")],
            permissions:
            [
                new PermissionRow(1, CustomerId, 0, "SELECT", "GRANT", "Reader"),
                new PermissionRow(0, 0, 0, "CONNECT", "GRANT", "app_team"),
            ]);

        var ignored = Build(catalog, options);
        Assert.DoesNotContain(ignored.Objects.Keys, k => k.Kind is ObjectKind.User or ObjectKind.Role);
        Assert.Empty(SchemaComparer.Compare(ignored, Build(Catalog(), options)).Differences);

        var kept = Build(catalog);
        Assert.Contains(kept.Objects.Keys, k => k.Kind == ObjectKind.User);
        Assert.Contains(kept.Objects.Keys, k => k.Kind == ObjectKind.Role);
    }

    [Fact]
    public void Database_permissions_are_shown_as_tsql_on_the_database_object()
    {
        var catalog = Catalog(permissions:
        [
            new PermissionRow(0, 0, 0, "CONNECT", "GRANT", "ReportUser"),
            new PermissionRow(0, 0, 0, "EXECUTE", "DENY", "TestUser"),
            new PermissionRow(0, 0, 0, "VIEW DEFINITION", "GRANT_WITH_GRANT_OPTION", "Auditor"),
        ]);

        var script = Build(catalog, SnapshotOptions.Default with { KeepDisplayScripts = true })
            .Objects[SnapshotBuilder.DatabaseKey].DisplayScript!;

        Assert.Contains("GRANT CONNECT TO [ReportUser];", script);
        Assert.Contains("DENY EXECUTE TO [TestUser];", script);
        Assert.Contains("GRANT VIEW DEFINITION TO [Auditor] WITH GRANT OPTION;", script);
        Assert.DoesNotContain("perm|database|", script);
    }

    [Fact]
    public void User_display_script_has_no_login_for_sql_users()
    {
        Assert.Equal("CREATE USER [app_user] WITHOUT LOGIN WITH DEFAULT_SCHEMA=[app];",
            SnapshotBuilder.UserCreateScript(new UserRow("app_user", "S", "app")));
        Assert.Equal("CREATE USER [DOMAIN\\Team];",
            SnapshotBuilder.UserCreateScript(new UserRow("DOMAIN\\Team", "G", "dbo")));
    }
}
