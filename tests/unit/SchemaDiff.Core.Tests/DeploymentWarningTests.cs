using SchemaDiff.Core.Analysis;
using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Model;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// The warning block on top of a deployment script lists the tables that stop the deployment or
/// lose data because the target has rows. Without such tables the block is empty.
/// </summary>
public class DeploymentWarningTests
{
    private static (int Count, string Text) Build(DatabaseSnapshot source, DatabaseSnapshot target,
        ISet<ObjectKey>? selection = null) =>
        DeploymentWarning.Build([(SchemaComparer.Compare(source, target), selection)]);

    [Fact]
    public void No_blocking_table_gives_an_empty_warning()
    {
        var key = Table("T");
        var (count, text) = Build(
            Database("dev", [Obj(key, 1, columns: [Column("Id"), Column("Note", nullable: true)])]),
            Database("prod", [Obj(key, 2, columns: [Column("Id")], rowCount: 1000)]));

        Assert.Equal(0, count);
        Assert.Equal(string.Empty, text);
    }

    [Fact]
    public void Certain_block_is_labelled_will_fail()
    {
        var key = Table("Customer");
        var (count, text) = Build(
            Database("dev", [Obj(key, 1, columns: [Column("Id"), Column("TaxNumber", nullable: false)])]),
            Database("prod", [Obj(key, 2, columns: [Column("Id")], rowCount: 3)]));

        Assert.Equal(1, count);
        Assert.StartsWith("/*", text);
        Assert.EndsWith("*/" + Environment.NewLine, text);
        Assert.Contains("[WILL FAIL] [dbo].[Customer] (prod, about 3 rows)", text);
        Assert.Contains("- TaxNumber: NOT NULL column without a default", text);
    }

    [Fact]
    public void Conditional_only_block_is_labelled_check()
    {
        var key = Table("Customer");
        var (count, text) = Build(
            Database("dev", [Obj(key, 1, columns: [Column("Id")],
                indexes: "idx|UQ_Email|NONCLUSTERED|unique=1|pk=0|uq=1|keys=Email ASC|include=")]),
            Database("prod", [Obj(key, 2, columns: [Column("Id")], rowCount: 3)]));

        Assert.Equal(1, count);
        Assert.Contains("[CHECK    ] [dbo].[Customer]", text);
    }

    [Fact]
    public void Data_loss_on_a_full_table_is_listed()
    {
        var key = Table("Orders");
        var (count, text) = Build(
            Database("dev", [Obj(key, 1, columns: [Column("Id")])]),
            Database("prod", [Obj(key, 2, columns: [Column("Id"), Column("Legacy")], rowCount: 40)]));

        Assert.Equal(1, count);
        Assert.Contains("- Legacy: Column is dropped (int), its data is lost", text);
    }

    [Fact]
    public void Selection_leaves_out_tables_that_are_not_scripted()
    {
        var source = Database("dev", [Obj(Table("Customer"), 1, columns: [Column("Id"), Column("TaxNumber", nullable: false)])]);
        var target = Database("prod", [Obj(Table("Customer"), 2, columns: [Column("Id")], rowCount: 3)]);
        var selection = new HashSet<ObjectKey>(ObjectKeyComparer.CaseInsensitive) { Table("Other") };

        Assert.Equal(0, Build(source, target, selection).Count);
    }

    [Fact]
    public void Unknown_row_count_is_named_in_the_text()
    {
        var key = Table("T");
        var (count, text) = Build(
            Database("dev", [Obj(key, 1, columns: [Column("Id"), Column("Req", nullable: false)])]),
            Database("prod", [Obj(key, 2, columns: [Column("Id")], rowCount: null)]));

        Assert.Equal(1, count);
        Assert.Contains("row count unknown", text);
    }

    [Fact]
    public void Fresh_row_counts_are_used_when_given()
    {
        var key = Table("T");
        var comparison = SchemaComparer.Compare(
            Database("dev", [Obj(key, 1, columns: [Column("Id"), Column("Req", nullable: false)])]),
            Database("prod", [Obj(key, 2, columns: [Column("Id")], rowCount: 0)]));
        var fresh = new Dictionary<ObjectKey, long>(ObjectKeyComparer.CaseInsensitive) { [key] = 1234 };

        Assert.Equal(0, DeploymentWarning.Build([(comparison, null)]).Count);
        var (count, text) = DeploymentWarning.Build([(comparison, null)], fresh);
        Assert.Equal(1, count);
        Assert.Contains("about 1,234 rows", text);
    }

    [Fact]
    public void Every_segment_adds_its_blocking_tables()
    {
        var forward = SchemaComparer.Compare(
            Database("dev", [Obj(Table("T"), 1, columns: [Column("Id"), Column("Req", nullable: false)])]),
            Database("prod", [Obj(Table("T"), 2, columns: [Column("Id")], rowCount: 3)]));
        var reverse = SchemaComparer.Compare(
            Database("prod", [Obj(Table("R"), 1, columns: [Column("Id"), Column("Req2", nullable: false)])]),
            Database("dev", [Obj(Table("R"), 2, columns: [Column("Id")], rowCount: 8)]));

        var (count, text) = DeploymentWarning.Build([(forward, null), (reverse, null)]);

        Assert.Equal(2, count);
        Assert.Contains("[dbo].[T] (prod,", text);
        Assert.Contains("[dbo].[R] (dev,", text);
    }

    [Fact]
    public void Removed_schema_that_still_holds_objects_is_named_as_a_schema()
    {
        var target = Database("prod",
        [
            Obj(Schema("archive"), 1),
            Obj(new ObjectKey("archive", "Log", ObjectKind.View), 2),
        ]);

        var (count, text) = Build(Database("dev", []), target);

        Assert.Equal(1, count);
        Assert.Contains("SCHEMA [archive]", text);
    }
}
