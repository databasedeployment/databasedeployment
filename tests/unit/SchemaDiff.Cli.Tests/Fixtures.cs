using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Cli.Tests;

/// <summary>Small snapshots and consoles for the command tests. No database is involved.</summary>
internal static class Fixtures
{
    public const string Dev = "Server=dev01;Database=Sales;Integrated Security=true";
    public const string Prod = "Server=prod01;Database=Sales;Integrated Security=true";

    public static ObjectSnapshot Obj(ObjectKey key, UInt128 hash, string? script = null, bool incomparable = false,
        IReadOnlyList<ColumnInfo>? columns = null, long? rowCount = null, bool? disabled = null, ObjectKey? parent = null)
    {
        var snapshot = new ObjectSnapshot
        {
            Key = key,
            Hash = hash,
            DisplayScript = script,
            Incomparable = incomparable,
            IncomparableReason = incomparable ? "definition is not readable" : null,
            UsesAnsiNulls = key.Kind.IsModule() ? true : null,
            UsesQuotedIdentifier = key.Kind.IsModule() ? true : null,
            Columns = columns,
            RowCount = rowCount,
            IsDisabled = disabled,
            Parent = parent,
        };
        // The rename detection reads the column list from the canonical text of the columns part.
        if (columns is not null)
            snapshot.PartCanonical["columns"] = string.Join("|", columns.Select(c => $"{c.Name}:{c.TypeName}:{c.IsNullable}"));
        return snapshot;
    }

    public static ColumnInfo Column(string name, bool nullable = false) =>
        new(name, "sys", "int", 4, 10, 0, nullable, null, false, false, null);

    public static DatabaseSnapshot Database(
        string name, IEnumerable<ObjectSnapshot> objects, Dictionary<ObjectKey, List<ObjectKey>>? references = null)
    {
        var dict = new Dictionary<ObjectKey, ObjectSnapshot>(ObjectKeyComparer.CaseInsensitive);
        foreach (var o in objects) dict[o.Key] = o;
        return new DatabaseSnapshot { Server = "srv", Database = name, Objects = dict, References = references ?? [] };
    }

    public static ObjectKey Table(string name) => new("dbo", name, ObjectKind.Table);
    public static ObjectKey View(string name) => new("dbo", name, ObjectKind.View);
    public static ObjectKey Proc(string name) => new("dbo", name, ObjectKind.Procedure);
    public static ObjectKey Schema(string name) => new(name, name, ObjectKind.Schema);
    public static ObjectKey Trigger(string name) => new("dbo", name, ObjectKind.Trigger);

    /// <summary>Sales on dev has a new table and a new view, a changed procedure and drops an old one.</summary>
    public static CompareResult SalesComparison()
    {
        var source = Database("Sales",
        [
            Obj(Table("Customer"), 1, "CREATE TABLE [dbo].[Customer] ([Id] int NOT NULL);"),
            Obj(Table("Invoice"), 2, "CREATE TABLE [dbo].[Invoice] ([Id] int NOT NULL);"),
            Obj(View("OpenInvoices"), 3, "CREATE VIEW dbo.OpenInvoices AS SELECT Id FROM dbo.Invoice"),
            Obj(Proc("GetCustomer"), 4, "CREATE PROCEDURE dbo.GetCustomer AS SELECT 1"),
        ],
        new() { [View("OpenInvoices")] = [Table("Invoice")] });

        var target = Database("Sales",
        [
            Obj(Table("Customer"), 1),
            Obj(Proc("GetCustomer"), 40),
            Obj(Proc("LegacyReport"), 5),
        ]);

        return SchemaComparer.Compare(source, target);
    }

    /// <summary>
    /// Orders on prod has a column with rows that dev no longer has, so dropping it loses data.
    /// OldCustomers on prod and CustomerArchive on dev have the same columns, a likely rename.
    /// The audit trigger is disabled on prod and enabled on dev.
    /// </summary>
    public static CompareResult RiskyComparison()
    {
        var source = Database("Sales",
        [
            Obj(Table("Orders"), 1, columns: [Column("Id"), Column("Note", nullable: true)]),
            Obj(Table("CustomerArchive"), 3, "CREATE TABLE [dbo].[CustomerArchive] ([Id] int NOT NULL, [Name] int NOT NULL);",
                columns: [Column("Id"), Column("Name")]),
            Obj(Trigger("trg_Orders_Audit"), 5, "CREATE TRIGGER dbo.trg_Orders_Audit ON dbo.Orders AFTER INSERT AS SET NOCOUNT ON",
                disabled: false, parent: Table("Orders")),
        ]);

        var target = Database("Sales",
        [
            Obj(Table("Orders"), 2, columns: [Column("Id"), Column("Old")], rowCount: 4),
            Obj(Table("OldCustomers"), 4, columns: [Column("Id"), Column("Name")], rowCount: 0),
            Obj(Trigger("trg_Orders_Audit"), 6, disabled: true, parent: Table("Orders")),
        ]);

        return SchemaComparer.Compare(source, target);
    }

    /// <summary>Billing is the same on both sides.</summary>
    public static CompareResult EqualComparison()
    {
        DatabaseSnapshot Side() => Database("Billing", [Obj(Table("Invoice"), 7), Obj(Proc("Bill"), 8)]);
        return SchemaComparer.Compare(Side(), Side());
    }

    public static (CliConsole Console, StringWriter Out, StringWriter Error) Console(
        string input = "", bool inputRedirected = true)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        return (new CliConsole(new StringReader(input), output, error, inputRedirected), output, error);
    }
}
