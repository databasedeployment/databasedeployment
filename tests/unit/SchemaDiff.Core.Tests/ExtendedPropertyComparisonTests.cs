using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Extended properties are a part of the object they describe, not objects of their own. Their scope
/// is built from names (column, parameter, index, principal) and never from ids, because ids differ
/// between environments and would turn every comparison into noise.
/// </summary>
public class ExtendedPropertyComparisonTests
{
    private const int TableId = 100;
    private const int ProcId = 300;

    private static CatalogSet Catalog(params ExtendedPropertyRow[] properties) => Catalog(10, 2, properties);

    private static CatalogSet Catalog(int principalId, int indexId, params ExtendedPropertyRow[] properties) => new()
    {
        DatabaseName = "test",
        ServerName = "TESTSRV",
        Schemas = [new SchemaRow(5, "sales")],
        Objects =
        [
            new ObjectRow(TableId, "dbo", "Customer", "U", DateTime.UnixEpoch, 0),
            new ObjectRow(ProcId, "dbo", "GetCustomer", "P", DateTime.UnixEpoch, 0),
        ],
        Modules = [new ModuleRow(ProcId, "CREATE PROCEDURE dbo.GetCustomer @Id int AS SELECT 1", true, true)],
        Columns =
        [
            new ColumnRow(TableId, 1, "Id", "sys", "int", 4, 10, 0, false, null, false, false, null, null, null, null, null, null, null),
            new ColumnRow(TableId, 2, "Email", "sys", "nvarchar", 200, 0, 0, true, null, false, false, null, null, null, null, null, null, null),
        ],
        Indexes = [new IndexRow(TableId, indexId, "IX_Customer_Email", "NONCLUSTERED", false, false, false, 0, false, false, null)],
        IndexColumns = [new IndexColumnRow(TableId, indexId, 1, 2, 1, false, false)],
        Parameters = [new ParameterRow(ProcId, 1, "@Id")],
        Users = [new UserRow("AppUser", "S", "dbo", principalId)],
        ExtendedProperties = [.. properties],
    };

    private static DatabaseSnapshot Build(CatalogSet catalog, SnapshotOptions? options = null) =>
        SnapshotBuilder.Build(catalog, new ExtractionReport(), options ?? SnapshotOptions.Default);

    private static string Canonical(DatabaseSnapshot snapshot, ObjectKey key) =>
        snapshot.Objects[key].PartCanonical.GetValueOrDefault("extendedProperties", string.Empty);

    private static readonly ObjectKey Customer = TestFactory.Table("Customer");
    private static readonly ObjectKey GetCustomer = TestFactory.Proc("GetCustomer");
    private static readonly ObjectKey AppUser = new(string.Empty, "AppUser", ObjectKind.User);
    private static readonly ObjectKey Sales = new("sales", "sales", ObjectKind.Schema);

    private static ExtendedPropertyRow Description(byte propertyClass, int major, int minor, string value) =>
        new(propertyClass, major, minor, "MS_Description", value);

    [Fact]
    public void An_object_property_makes_its_object_Changed()
    {
        var diff = Assert.Single(SchemaComparer.Compare(
            Build(Catalog(Description(1, TableId, 0, "Customers"))), Build(Catalog())).Differences);

        Assert.Equal((Customer, DiffKind.Changed), (diff.Key, diff.Kind));
        Assert.Equal(["extendedProperties"], diff.ChangedParts);
    }

    [Fact]
    public void Identical_properties_are_equal()
    {
        var property = Description(1, TableId, 0, "Customers");

        Assert.Empty(SchemaComparer.Compare(Build(Catalog(property)), Build(Catalog(property))).Differences);
    }

    [Fact]
    public void A_changed_value_is_detected()
    {
        Assert.Single(SchemaComparer.Compare(
            Build(Catalog(Description(1, TableId, 0, "Customers"))),
            Build(Catalog(Description(1, TableId, 0, "Clients")))).Differences);
    }

    [Fact]
    public void A_column_property_is_scoped_to_the_column_name()
    {
        Assert.Equal("ep|col:Email|MS_Description=Contact address",
            Canonical(Build(Catalog(Description(1, TableId, 2, "Contact address"))), Customer));
    }

    [Fact]
    public void A_schema_property_belongs_to_the_schema()
    {
        var diff = Assert.Single(SchemaComparer.Compare(
            Build(Catalog(Description(3, 5, 0, "Sales data"))), Build(Catalog())).Differences);

        Assert.Equal(Sales, diff.Key);
    }

    [Fact]
    public void A_parameter_property_belongs_to_its_module()
    {
        Assert.Equal("ep|param:@Id|MS_Description=Customer number",
            Canonical(Build(Catalog(Description(2, ProcId, 1, "Customer number"))), GetCustomer));
    }

    [Fact]
    public void An_index_property_is_matched_by_index_name_not_index_id()
    {
        var left = Build(Catalog(10, 2, Description(7, TableId, 2, "Lookup by email")));
        var right = Build(Catalog(10, 5, Description(7, TableId, 5, "Lookup by email")));

        Assert.Equal("ep|index:IX_Customer_Email|MS_Description=Lookup by email", Canonical(left, Customer));
        Assert.Empty(SchemaComparer.Compare(left, right).Differences);
    }

    [Fact]
    public void A_principal_property_is_matched_by_principal_name_not_id()
    {
        var left = Build(Catalog(10, 2, Description(4, 10, 0, "Application login")));
        var right = Build(Catalog(42, 2, Description(4, 42, 0, "Application login")));

        Assert.Equal("ep|principal|MS_Description=Application login", Canonical(left, AppUser));
        Assert.Empty(SchemaComparer.Compare(left, right).Differences);
    }

    [Fact]
    public void A_principal_property_without_a_known_principal_is_skipped()
    {
        var snapshot = Build(Catalog(Description(4, 999, 0, "Unknown")));

        Assert.DoesNotContain(snapshot.Objects.Values,
            o => o.PartCanonical.GetValueOrDefault("extendedProperties", string.Empty).Contains("principal", StringComparison.Ordinal));
    }

    [Fact]
    public void A_property_on_an_unknown_object_is_ignored()
    {
        Assert.Empty(SchemaComparer.Compare(
            Build(Catalog(Description(1, 999, 0, "Orphan"))), Build(Catalog())).Differences);
    }

    [Fact]
    public void A_database_property_belongs_to_the_database_object()
    {
        var diff = Assert.Single(SchemaComparer.Compare(
            Build(Catalog(Description(0, 0, 0, "Warehouse"))), Build(Catalog())).Differences);

        Assert.Equal((SnapshotBuilder.DatabaseKey, DiffKind.Changed), (diff.Key, diff.Kind));
        Assert.Equal(["extendedProperties"], diff.ChangedParts);
    }

    [Fact]
    public void IgnoreExtendedProperties_suppresses_the_difference()
    {
        var options = SnapshotOptions.Default with { IgnoreExtendedProperties = true };

        Assert.Empty(SchemaComparer.Compare(
            Build(Catalog(Description(1, TableId, 0, "Customers"), Description(0, 0, 0, "Warehouse")), options),
            Build(Catalog(), options)).Differences);
    }
}
