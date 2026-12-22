using SchemaDiff.Core.Model;
using static SchemaDiff.Cli.Tests.Fixtures;

namespace SchemaDiff.Cli.Tests;

public class ObjectPatternTests
{
    private static bool Match(string pattern, ObjectKey key) => ObjectPattern.Parse(pattern).Matches(key);

    [Theory]
    [InlineData("dbo.Customer", true)]
    [InlineData("DBO.customer", true)]
    [InlineData("Customer", true)]
    [InlineData("sales.Customer", false)]
    [InlineData("dbo.Cust*", true)]
    [InlineData("*.Customer", true)]
    [InlineData("dbo.Custom?r", true)]
    [InlineData("dbo.Cust", false)]
    [InlineData("Table:dbo.Customer", true)]
    [InlineData("table:dbo.Customer", true)]
    [InlineData("View:dbo.Customer", false)]
    [InlineData("[dbo].[Customer]", true)]
    public void A_pattern_matches_schema_name_and_kind(string pattern, bool expected)
    {
        Assert.Equal(expected, Match(pattern, Table("Customer")));
    }

    [Fact]
    public void Kinds_use_the_ssdt_names_with_or_without_spaces()
    {
        var function = new ObjectKey("dbo", "Total", ObjectKind.ScalarFunction);

        Assert.True(Match("Scalar Function:dbo.Total", function));
        Assert.True(Match("ScalarFunction:dbo.Total", function));
        Assert.False(Match("Procedure:dbo.Total", function));
    }

    [Fact]
    public void Single_part_names_match_schemas_roles_and_users()
    {
        Assert.True(Match("Schema:staging", Schema("staging")));
        Assert.True(Match("Role:app_reader", new ObjectKey(string.Empty, "app_reader", ObjectKind.Role)));
        Assert.False(Match("Schema:staging", Table("staging")));
    }

    [Fact]
    public void Brackets_keep_dots_and_commas_inside_a_name()
    {
        var patterns = ObjectPattern.ParseList("[dbo].[Order.Lines], [dbo].[A,B]");

        Assert.Equal(2, patterns.Count);
        Assert.True(patterns[0].Matches(Table("Order.Lines")));
        Assert.True(patterns[1].Matches(Table("A,B")));
        Assert.False(patterns[0].Matches(Table("Order")));
    }

    [Theory]
    [InlineData("Widget:dbo.Customer", "not an object kind")]
    [InlineData("3:dbo.Customer", "not an object kind")]
    [InlineData("a.b.c", "not an object name")]
    [InlineData("dbo.", "not an object name")]
    [InlineData(" , ", "at least one object")]
    public void Malformed_patterns_are_explained(string text, string message)
    {
        var error = Assert.Throws<ArgumentException>(() => ObjectPattern.ParseList(text));

        Assert.Contains(message, error.Message);
    }

    [Fact]
    public void Selection_resolves_patterns_to_the_differences_that_match()
    {
        var result = SalesComparison();

        var include = ObjectSelection.Resolve(result, ObjectPattern.ParseList("Table:*.Invoice,dbo.Legacy*"));

        Assert.NotNull(include);
        Assert.Equal(2, include!.Count);
        Assert.Contains(Table("Invoice"), include);
        Assert.Contains(Proc("LegacyReport"), include);
        Assert.Null(ObjectSelection.Resolve(result, []));
    }
}
