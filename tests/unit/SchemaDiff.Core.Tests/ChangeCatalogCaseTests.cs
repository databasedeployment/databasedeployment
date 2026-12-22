using SchemaDiff.Core.Analysis;
using SchemaDiff.Core.Diff;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Keys always match case-insensitively. With case-sensitive names a difference in the casing of a
/// name is a single change with a "Name" child, never an Add plus a Delete.
/// </summary>
public class ChangeCatalogCaseTests
{
    [Fact]
    public void A_case_only_name_difference_is_a_single_change_with_case_sensitive_names()
    {
        var source = Database("dev", [Obj(Table("T_CASE"), 1, columns: [Column("A")])], caseSensitive: true);
        var target = Database("prod", [Obj(Table("t_case"), 1, columns: [Column("A")])], caseSensitive: true);

        var change = Assert.Single(ChangeCatalog.Build(SchemaComparer.Compare(source, target)));

        Assert.Equal(ChangeAction.Change, change.Action);
        Assert.Equal("T_CASE", change.Name);
        var name = Assert.Single(change.Children, c => c.ItemType == "Name");
        Assert.Equal("t_case → T_CASE", name.Detail);
    }

    [Fact]
    public void A_case_only_name_difference_is_not_listed_by_default()
    {
        var source = Database("dev", [Obj(Table("T_CASE"), 1, columns: [Column("A")])]);
        var target = Database("prod", [Obj(Table("t_case"), 1, columns: [Column("A")])]);

        Assert.Empty(ChangeCatalog.Build(SchemaComparer.Compare(source, target)));
    }

    [Fact]
    public void The_same_name_and_content_is_equal()
    {
        var source = Database("dev", [Obj(Table("Same"), 1, columns: [Column("A")])]);
        var target = Database("prod", [Obj(Table("Same"), 1, columns: [Column("A")])]);

        Assert.Empty(ChangeCatalog.Build(SchemaComparer.Compare(source, target)));
    }
}
