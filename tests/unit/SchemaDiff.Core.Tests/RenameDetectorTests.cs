using SchemaDiff.Core.Analysis;
using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Rename detection pairs a removed and an added object with an identical structure. It only warns,
/// so every test checks that ambiguous or doubtful pairs are left alone.
/// </summary>
public class RenameDetectorTests
{
    private static ColumnRow Col(int objectId, int columnId, string name, string type = "int") => new(
        objectId, columnId, name, "sys", type, 4, 10, 0, true, null, false, false, null, null, null, null, null, null, null);

    private static CatalogSet Tables(params (int Id, string Name, string[] Columns)[] tables) => new()
    {
        DatabaseName = "test",
        ServerName = "TESTSRV",
        Objects = [.. tables.Select(t => new ObjectRow(t.Id, "dbo", t.Name, "U", DateTime.UnixEpoch, 0))],
        Columns = [.. tables.SelectMany(t => t.Columns.Select((c, i) => Col(t.Id, i + 1, c)))],
    };

    private static CatalogSet Procedures(params (int Id, string Schema, string Name, string? Body)[] procs) => new()
    {
        DatabaseName = "test",
        ServerName = "TESTSRV",
        Schemas = [new SchemaRow(5, "sales")],
        Objects = [.. procs.Select(p => new ObjectRow(p.Id, p.Schema, p.Name, "P", DateTime.UnixEpoch, 0))],
        Modules = [.. procs.Select(p => new ModuleRow(p.Id, p.Body, true, true))],
    };

    private static IReadOnlyList<RenameCandidate> Detect(CatalogSet source, CatalogSet target) =>
        RenameDetector.Detect(SchemaComparer.Compare(
            SnapshotBuilder.Build(source, new ExtractionReport(), SnapshotOptions.Default),
            SnapshotBuilder.Build(target, new ExtractionReport(), SnapshotOptions.Default)));

    // Tables

    [Fact]
    public void A_table_with_identical_columns_under_a_new_name_is_a_candidate()
    {
        // Source has the new name, the target still has the old one.
        var rename = Assert.Single(Detect(
            Tables((1, "CustomerV2", ["Id", "Name"])),
            Tables((1, "Customer", ["Id", "Name"]))));

        Assert.Equal(new ObjectKey("dbo", "Customer", ObjectKind.Table), rename.Removed);
        Assert.Equal(new ObjectKey("dbo", "CustomerV2", ObjectKind.Table), rename.Added);
        Assert.Equal("identical column structure", rename.Basis);
    }

    [Fact]
    public void Different_columns_are_not_a_rename()
    {
        Assert.Empty(Detect(Tables((1, "CustomerV2", ["Id", "Email"])), Tables((1, "Customer", ["Id", "Name"]))));
    }

    [Fact]
    public void Ambiguous_matches_are_skipped()
    {
        // Two removed and two added tables with the same columns cannot be paired safely.
        Assert.Empty(Detect(
            Tables((1, "A2", ["Id"]), (2, "B2", ["Id"])),
            Tables((1, "A", ["Id"]), (2, "B", ["Id"]))));
    }

    [Fact]
    public void One_clear_pair_is_still_found_next_to_unrelated_changes()
    {
        var renames = Detect(
            Tables((1, "OrderLine", ["OrderId", "LineNo", "Qty"]), (2, "NewAudit", ["At"])),
            Tables((1, "OrderItem", ["OrderId", "LineNo", "Qty"]), (2, "OldLog", ["Message"])));

        var rename = Assert.Single(renames);
        Assert.Equal(("OrderItem", "OrderLine"), (rename.Removed.Name, rename.Added.Name));
    }

    [Fact]
    public void Nothing_is_reported_when_nothing_was_added_or_removed()
    {
        var tables = Tables((1, "Customer", ["Id"]));

        Assert.Empty(Detect(tables, tables));
    }

    [Fact]
    public void Tables_without_columns_are_never_paired()
    {
        Assert.Empty(Detect(Tables((1, "New", [])), Tables((1, "Old", []))));
    }

    [Fact]
    public void A_removed_table_and_an_added_view_are_not_paired()
    {
        var source = new CatalogSet
        {
            Objects = [new ObjectRow(1, "dbo", "CustomerView", "V", DateTime.UnixEpoch, 0)],
            Modules = [new ModuleRow(1, "CREATE VIEW dbo.CustomerView AS SELECT 1 AS Id", true, true)],
        };

        Assert.Empty(Detect(source, Tables((1, "Customer", ["Id"]))));
    }

    // Modules

    [Fact]
    public void A_procedure_whose_body_only_differs_in_its_own_name_is_a_candidate()
    {
        var rename = Assert.Single(Detect(
            Procedures((1, "dbo", "GetCustomerById", "CREATE PROCEDURE dbo.GetCustomerById @id int AS SELECT @id")),
            Procedures((1, "dbo", "GetCustomer", "CREATE PROCEDURE [dbo].[GetCustomer] @id int AS SELECT @id"))));

        Assert.Equal(("GetCustomer", "GetCustomerById"), (rename.Removed.Name, rename.Added.Name));
        Assert.Equal("identical body apart from the name", rename.Basis);
    }

    [Fact]
    public void A_procedure_moved_to_another_schema_is_a_candidate()
    {
        var rename = Assert.Single(Detect(
            Procedures((1, "sales", "GetCustomer", "CREATE PROCEDURE sales.GetCustomer AS SELECT 1")),
            Procedures((1, "dbo", "GetCustomer", "CREATE PROCEDURE dbo.GetCustomer AS SELECT 1"))));

        Assert.Equal(("dbo", "sales"), (rename.Removed.Schema, rename.Added.Schema));
    }

    [Fact]
    public void A_procedure_with_a_different_body_is_not_a_rename()
    {
        Assert.Empty(Detect(
            Procedures((1, "dbo", "GetCustomerById", "CREATE PROCEDURE dbo.GetCustomerById AS SELECT 2")),
            Procedures((1, "dbo", "GetCustomer", "CREATE PROCEDURE dbo.GetCustomer AS SELECT 1"))));
    }

    [Fact]
    public void Unreadable_modules_are_never_paired()
    {
        // Both bodies are hidden. Their placeholders are equal, which says nothing about the objects.
        Assert.Empty(Detect(
            Procedures((1, "dbo", "Encrypted2", null)),
            Procedures((1, "dbo", "Encrypted1", null))));
    }
}
