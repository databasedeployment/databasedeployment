using SchemaDiff.Core.Analysis;
using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// The change tree is built from a comparison of real snapshots, so these tests go through the
/// snapshot builder and the comparer like the web drill-down and the reports do.
/// </summary>
public class ChangeCatalogTests
{
    private const int CustomerId = 100;
    private const int ProcId = 300;

    private static ColumnRow Col(int columnId, string name, string type = "int", short maxLength = 4, bool nullable = true,
        string? defaultName = null, string? defaultDefinition = null) =>
        new(CustomerId, columnId, name, "sys", type, maxLength, 10, 0, nullable, null, false, false,
            defaultName, defaultDefinition, defaultName is null ? null : false, null, null, null, null);

    private static CatalogSet Catalog(Action<CatalogSet>? change = null)
    {
        var catalog = new CatalogSet
        {
            ServerName = "TESTSRV",
            DatabaseName = "Sales",
            Schemas = [new SchemaRow(5, "sales")],
            Objects =
            [
                new ObjectRow(CustomerId, "dbo", "Customer", "U", DateTime.UnixEpoch, 0),
                new ObjectRow(ProcId, "dbo", "GetCustomer", "P", DateTime.UnixEpoch, 0),
            ],
            Columns =
            [
                Col(1, "Id", nullable: false),
                Col(2, "Name", "nvarchar", 200),
                Col(3, "CreatedAt", "datetime2", 8, false, "DF_Customer_CreatedAt", "(sysutcdatetime())"),
            ],
            Indexes =
            [
                new IndexRow(CustomerId, 1, "PK_Customer", "CLUSTERED", true, true, false, 0, false, false, null),
                new IndexRow(CustomerId, 2, "IX_Customer_Name", "NONCLUSTERED", false, false, false, 0, false, false, null),
            ],
            IndexColumns =
            [
                new IndexColumnRow(CustomerId, 1, 1, 1, 1, false, false),
                new IndexColumnRow(CustomerId, 2, 1, 2, 1, false, false),
            ],
            KeyConstraints = [new KeyConstraintRow(CustomerId, 1, "PK_Customer", "PK", false)],
            Modules = [new ModuleRow(ProcId, "CREATE PROCEDURE dbo.GetCustomer AS SELECT Id FROM dbo.Customer", true, true)],
        };
        change?.Invoke(catalog);
        return catalog;
    }

    private static IReadOnlyList<ObjectChange> Tree(CatalogSet source, CatalogSet target, IEnumerable<TableRisk>? risks = null) =>
        ChangeCatalog.Build(Compare(source, target), risks);

    private static CompareResult Compare(CatalogSet source, CatalogSet target) =>
        SchemaComparer.Compare(
            SnapshotBuilder.Build(source, new ExtractionReport(), SnapshotOptions.Default),
            SnapshotBuilder.Build(target, new ExtractionReport(), SnapshotOptions.Default));

    private static ObjectChange Customer(IReadOnlyList<ObjectChange> tree) =>
        Assert.Single(tree, c => c is { ObjectType: "Table", Name: "Customer" });

    [Fact]
    public void Every_difference_becomes_one_object_change_with_its_action_and_type()
    {
        var tree = Tree(
            Catalog(c => c.Schemas.Add(new SchemaRow(6, "staging"))),
            Catalog(c =>
            {
                c.Objects.RemoveAll(o => o.ObjectId == ProcId);
                c.Modules.Clear();
            }));

        Assert.Equal(
            ["Add Schema staging", "Add Procedure GetCustomer"],
            tree.Select(c => $"{c.Action} {c.ObjectType} {c.Name}"));
    }

    [Fact]
    public void An_added_table_lists_its_columns_default_key_and_indexes()
    {
        var change = Customer(Tree(Catalog(), Catalog(c => c.Objects.RemoveAll(o => o.ObjectId == CustomerId))));

        Assert.Equal(ChangeAction.Add, change.Action);
        Assert.All(change.Children, c => Assert.Equal(ChangeAction.Add, c.Action));
        Assert.Equal(
            [
                "Columns/Id", "Columns/Name", "Columns/CreatedAt", "Default Constraints/DF_Customer_CreatedAt",
                "Indexes/IX_Customer_Name", "Primary Key/PK_Customer",
            ],
            change.Children.Select(c => $"{c.Category}/{c.Name}"));
        Assert.Equal("nvarchar(100) NULL", change.Children.Single(c => c.Name == "Name").Detail);
    }

    [Fact]
    public void A_removed_table_lists_what_would_be_lost()
    {
        var change = Customer(Tree(Catalog(c => c.Objects.RemoveAll(o => o.ObjectId == CustomerId)), Catalog()));

        Assert.Equal(ChangeAction.Delete, change.Action);
        Assert.Contains(change.Children, c => c is { Action: ChangeAction.Delete, Category: "Columns", Name: "Id" });
        Assert.Contains(change.Children, c => c is { Action: ChangeAction.Delete, Category: "Primary Key" });
    }

    [Fact]
    public void Column_changes_name_the_type_and_nullability()
    {
        var change = Customer(Tree(
            Catalog(c =>
            {
                c.Columns[1] = Col(2, "Name", "nvarchar", 400, nullable: false);
                c.Columns.Add(Col(4, "Email", "nvarchar", 512));
            }),
            Catalog(c => c.Columns.Add(Col(5, "Legacy")))));

        Assert.Contains(change.Children, c => c is { Action: ChangeAction.Change, Name: "Name", Detail: "nvarchar(100) → nvarchar(200), NULL → NOT NULL" });
        Assert.Contains(change.Children, c => c is { Action: ChangeAction.Add, Name: "Email", Detail: "nvarchar(256) NULL" });
        Assert.Contains(change.Children, c => c is { Action: ChangeAction.Delete, Name: "Legacy", Detail: "int NULL" });
    }

    [Fact]
    public void A_default_is_its_own_item_and_not_part_of_the_column()
    {
        var change = Customer(Tree(
            Catalog(c => c.Columns[2] = Col(3, "CreatedAt", "datetime2", 8, false, "DF_Customer_CreatedAt", "(getdate())")),
            Catalog()));

        var item = Assert.Single(change.Children);
        Assert.Equal(("Default Constraints", ChangeAction.Change), (item.Category, item.Action));
        Assert.Equal("DEFAULT (sysutcdatetime()) → (getdate())", item.Detail);
    }

    [Fact]
    public void A_default_that_only_exists_on_the_target_is_a_delete()
    {
        var change = Customer(Tree(
            Catalog(c => c.Columns[2] = Col(3, "CreatedAt", "datetime2", 8, false)),
            Catalog()));

        var item = Assert.Single(change.Children);
        Assert.Equal((ChangeAction.Delete, "DF_Customer_CreatedAt"), (item.Action, item.Name));
    }

    [Fact]
    public void Index_lines_are_matched_by_name_and_say_which_field_changed()
    {
        var change = Customer(Tree(
            Catalog(c =>
            {
                c.Indexes[1] = c.Indexes[1] with { IsUnique = true };
                c.Indexes.Add(new IndexRow(CustomerId, 3, "IX_Customer_New", "NONCLUSTERED", false, false, false, 0, false, false, null));
                c.IndexColumns.Add(new IndexColumnRow(CustomerId, 3, 1, 3, 1, true, false));
            }),
            Catalog()));

        Assert.Contains(change.Children, c => c is { Action: ChangeAction.Change, Category: "Indexes", Name: "IX_Customer_Name", Detail: "unique changed" });
        Assert.Contains(change.Children, c => c is { Action: ChangeAction.Add, Name: "IX_Customer_New", Detail: "createdat DESC" });
    }

    [Fact]
    public void A_module_body_change_is_a_body_child()
    {
        var tree = Tree(
            Catalog(c => c.Modules[0] = c.Modules[0] with { Definition = "CREATE PROCEDURE dbo.GetCustomer AS SELECT Name FROM dbo.Customer" }),
            Catalog());

        var change = Assert.Single(tree);
        Assert.Equal("Procedure", change.ObjectType);
        Assert.Equal(("Properties", "Body"), (Assert.Single(change.Children).Category, change.Children[0].ItemType));
    }

    [Fact]
    public void An_unreadable_object_is_indeterminate_with_its_reason_and_no_children()
    {
        var hidden = Catalog(c => c.Modules[0] = c.Modules[0] with { Definition = null });

        var change = Assert.Single(Tree(hidden, hidden));

        Assert.True(change.Indeterminate);
        Assert.Equal(ChangeAction.Change, change.Action);
        Assert.Contains("NULL", change.Note);
        Assert.Empty(change.Children);
    }

    [Fact]
    public void Risk_fields_come_from_the_supplied_table_risks()
    {
        var source = Catalog(c => c.Columns.Add(Col(4, "Email", "nvarchar", 512, nullable: false)));
        var risk = new TableRisk(TestFactory.Table("Customer"), DeploymentRisk.BlockedIfNotEmpty, 42,
            [new RiskFinding("Email", DeploymentRisk.BlockedIfNotEmpty, "NOT NULL column without a default")]);

        var change = Customer(Tree(source, Catalog(), [risk]));

        Assert.Equal((DeploymentRisk.BlockedIfNotEmpty, 42L, true, false),
            (change.Risk, change.TargetRowCount, change.WillBlock, change.ConditionalOnly));
    }

    [Fact]
    public void Without_risks_the_change_is_safe_and_keeps_the_target_row_count()
    {
        var target = Catalog(c => c.RowCounts = [new RowCountRow(CustomerId, 7)]);
        var change = Customer(Tree(Catalog(c => c.Columns.Add(Col(4, "Email"))), target));

        Assert.Equal((DeploymentRisk.Safe, 7L, false), (change.Risk, change.TargetRowCount, change.WillBlock));
    }

    // Parts that came with the broad object coverage

    [Fact]
    public void New_object_kinds_use_their_display_label()
    {
        var tree = Tree(
            new CatalogSet
            {
                PartitionSchemes = [new PartitionSchemeRow(70, "psMonthly", "pfMonthly")],
                TableTypes = [new TableTypeRow(1, "dbo", "IdList", 500)],
                UserDefinedTypes = [new UserDefinedTypeRow(2, "dbo", "Amount", "decimal", 9, 19, 4, true, null)],
            },
            new CatalogSet());

        Assert.Equal(["Partition Scheme", "Table Type", "User-Defined Type"], tree.Select(c => c.ObjectType).Order());
    }

    [Fact]
    public void Permissions_are_listed_as_add_and_delete()
    {
        var change = Customer(Tree(
            Catalog(c => c.Permissions = [new PermissionRow(1, CustomerId, 0, "SELECT", "DENY", "Reader")]),
            Catalog(c => c.Permissions = [new PermissionRow(1, CustomerId, 0, "SELECT", "GRANT", "Reader")])));

        Assert.Equal(
            ["Add DENY SELECT TO Reader", "Delete GRANT SELECT TO Reader"],
            change.Children.Where(c => c.Category == "Permissions").Select(c => $"{c.Action} {c.Name}"));
    }

    [Fact]
    public void A_column_permission_names_its_column()
    {
        var change = Customer(Tree(
            Catalog(c => c.Permissions = [new PermissionRow(1, CustomerId, 2, "SELECT", "GRANT", "Reader")]),
            Catalog()));

        Assert.Equal("GRANT SELECT TO Reader (col:Name)", Assert.Single(change.Children).Name);
    }

    [Fact]
    public void Extended_properties_are_added_changed_and_deleted_by_scope_and_name()
    {
        var change = Customer(Tree(
            Catalog(c => c.ExtendedProperties =
            [
                new ExtendedPropertyRow(1, CustomerId, 0, "MS_Description", "Customers"),
                new ExtendedPropertyRow(1, CustomerId, 2, "MS_Description", "Display name"),
            ]),
            Catalog(c => c.ExtendedProperties =
            [
                new ExtendedPropertyRow(1, CustomerId, 0, "MS_Description", "Clients"),
                new ExtendedPropertyRow(1, CustomerId, 0, "Owner", "sales"),
            ])));

        Assert.Equal(
            [
                "Add MS_Description col:Name Display name",
                "Change MS_Description obj Clients → Customers",
                "Delete Owner obj sales",
            ],
            change.Children.Select(c => $"{c.Action} {c.Name} {c.QualifiedName.Split(" · ")[1]} {c.Detail}"));
    }

    [Fact]
    public void Role_membership_changes_are_listed_per_member()
    {
        var tree = Tree(
            new CatalogSet { Roles = [new RoleRow(5, "Reader", "dbo")], RoleMembers = [new RoleMemberRow(5, "AppUser")] },
            new CatalogSet { Roles = [new RoleRow(5, "Reader", "dbo")], RoleMembers = [new RoleMemberRow(5, "OldUser")] });

        var change = Assert.Single(tree, c => c.ObjectType == "Role");
        Assert.Equal(["Add AppUser", "Delete OldUser"], change.Children.Select(c => $"{c.Action} {c.Name}"));
        Assert.All(change.Children, c => Assert.Equal("Membership", c.Category));
    }

    [Fact]
    public void Database_level_changes_are_listed_under_the_database_object()
    {
        var tree = Tree(
            new CatalogSet
            {
                ExtendedProperties = [new ExtendedPropertyRow(0, 0, 0, "MS_Description", "Warehouse")],
                DatabaseScopedConfigurations = [new DatabaseScopedConfigurationRow(1, "MAXDOP", "4", null)],
            },
            new CatalogSet { DatabaseScopedConfigurations = [new DatabaseScopedConfigurationRow(1, "MAXDOP", "8", null)] });

        var change = Assert.Single(tree, c => c.ObjectType == "Database");
        Assert.Contains(change.Children, c => c is { Category: "Extended Properties", Action: ChangeAction.Add });
        Assert.Contains(change.Children, c => c is { Category: "Database Settings", Name: "MAXDOP", Detail: "value changed" });
    }

    [Fact]
    public void Statistics_and_special_indexes_get_their_own_folders()
    {
        var tree = Tree(
            Catalog(c =>
            {
                c.Statistics = [new StatisticRow(CustomerId, 5, "ST_Customer_Name", false, null, false)];
                c.StatisticColumns = [new StatisticColumnRow(CustomerId, 5, 1, 2)];
                c.SpatialIndexes = [new SpatialIndexRow(CustomerId, 6, "SIX_Customer", "GEOGRAPHY_GRID", null, null, null, null, "LOW", "LOW", "LOW", "LOW", 16)];
                c.IndexColumns.Add(new IndexColumnRow(CustomerId, 6, 1, 2, 1, false, false));
            }),
            Catalog());

        var change = Customer(tree);
        Assert.Equal(["Spatial Indexes/SIX_Customer", "Statistics/ST_Customer_Name"],
            change.Children.Select(c => $"{c.Category}/{c.Name}").Order());
    }
}
