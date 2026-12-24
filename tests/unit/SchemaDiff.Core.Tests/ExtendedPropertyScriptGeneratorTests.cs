using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// sp_addextendedproperty, sp_updateextendedproperty and sp_dropextendedproperty with the right
/// level arguments for every kind of host.
/// </summary>
public class ExtendedPropertyScriptGeneratorTests
{
    private static ObjectSnapshot WithProperties(ObjectSnapshot snapshot, params string[] lines) =>
        snapshot.WithPart("extendedProperties", string.Join('\n', lines));

    private static ExtendedPropertyScriptResult Generate(DatabaseSnapshot source, DatabaseSnapshot target, IReadOnlySet<ObjectKey>? created = null) =>
        ExtendedPropertyScriptGenerator.Generate(FixtureCompare.Compare(source, target), created);

    private static string Sql(ObjectSnapshot source, ObjectSnapshot target) =>
        Generate(Database("dev", [source]), Database("prod", [target])).Sql;

    [Fact]
    public void New_property_on_a_table_is_added()
    {
        var sql = Sql(WithProperties(Obj(Table("Orders"), 1), "ep|obj|MS_Description=Customer orders"), Obj(Table("Orders"), 2));

        Assert.Contains("EXEC sys.sp_addextendedproperty @name = N'MS_Description', @value = N'Customer orders', " +
                        "@level0type = N'SCHEMA', @level0name = N'dbo', @level1type = N'TABLE', @level1name = N'Orders';", sql);
    }

    [Fact]
    public void Changed_value_is_updated_and_a_missing_one_dropped()
    {
        var sql = Sql(
            WithProperties(Obj(Table("T"), 1), "ep|obj|MS_Description=new"),
            WithProperties(Obj(Table("T"), 2), "ep|obj|MS_Description=old", "ep|obj|Owner=team"));

        Assert.Contains("sp_updateextendedproperty @name = N'MS_Description', @value = N'new'", sql);
        Assert.Contains("sp_dropextendedproperty @name = N'Owner', @level0type", sql);
        Assert.True(sql.IndexOf("sp_dropextendedproperty", StringComparison.Ordinal) < sql.IndexOf("sp_updateextendedproperty", StringComparison.Ordinal));
    }

    [Fact]
    public void Column_property_uses_level2_and_a_guard()
    {
        var sql = Sql(WithProperties(Obj(Table("T"), 1), "ep|col:Email|MS_Description=Contact"), Obj(Table("T"), 2));

        Assert.Contains("IF COL_LENGTH(N'[dbo].[T]', N'Email') IS NOT NULL", sql);
        Assert.Contains("@level2type = N'COLUMN', @level2name = N'Email';", sql);
    }

    [Fact]
    public void Parameter_and_index_properties_use_their_level2_type()
    {
        var proc = Sql(WithProperties(Obj(Proc("P"), 1), "ep|param:@id|MS_Description=Key"), Obj(Proc("P"), 2));
        var index = Sql(WithProperties(Obj(Table("T"), 1), "ep|index:IX_T|MS_Description=Lookup"), Obj(Table("T"), 2));

        Assert.Contains("@level1type = N'PROCEDURE', @level1name = N'P', @level2type = N'PARAMETER', @level2name = N'@id';", proc);
        Assert.Contains("@level2type = N'INDEX', @level2name = N'IX_T';", index);
    }

    [Fact]
    public void An_index_property_depends_on_the_index_at_run_time()
    {
        // Dropping the index has already removed the property, a second drop would fail (Msg 15217).
        var removed = Sql(Obj(Table("T"), 1), WithProperties(Obj(Table("T"), 2), "ep|index:IX_T|MS_Description=Lookup"));
        var added = Sql(WithProperties(Obj(Table("T"), 1), "ep|index:IX_T|MS_Description=Lookup"), Obj(Table("T"), 2));

        Assert.Contains("IF EXISTS (SELECT 1 FROM sys.indexes AS i INNER JOIN sys.extended_properties AS p", removed);
        Assert.Contains("EXEC sys.sp_dropextendedproperty", removed);
        Assert.Contains("ELSE IF EXISTS (SELECT 1 FROM sys.indexes AS i WHERE i.object_id = OBJECT_ID(N'[dbo].[T]') AND i.name = N'IX_T')", added);
    }

    [Fact]
    public void Trigger_property_hangs_under_its_table()
    {
        var source = Obj(Trigger("trg"), 1, parent: Table("Orders"));
        var target = Obj(Trigger("trg"), 2, parent: Table("Orders"));

        var sql = Sql(WithProperties(source, "ep|obj|MS_Description=Audit"), target);

        Assert.Contains("@level0type = N'SCHEMA', @level0name = N'dbo', @level1type = N'TABLE', @level1name = N'Orders', " +
                        "@level2type = N'TRIGGER', @level2name = N'trg';", sql);
    }

    [Theory]
    [InlineData(ObjectKind.Schema, "@level0type = N'SCHEMA', @level0name = N'sales';")]
    [InlineData(ObjectKind.User, "@level0type = N'USER', @level0name = N'sales';")]
    [InlineData(ObjectKind.Role, "@level0type = N'USER', @level0name = N'sales';")]
    [InlineData(ObjectKind.Sequence, "@level1type = N'SEQUENCE', @level1name = N'sales';")]
    [InlineData(ObjectKind.Synonym, "@level1type = N'SYNONYM', @level1name = N'sales';")]
    [InlineData(ObjectKind.ScalarFunction, "@level1type = N'FUNCTION', @level1name = N'sales';")]
    public void Hosts_get_their_level_arguments(ObjectKind kind, string expected)
    {
        var key = new ObjectKey(kind is ObjectKind.Schema or ObjectKind.User or ObjectKind.Role ? string.Empty : "dbo", "sales", kind);

        var sql = Sql(WithProperties(Obj(key, 1), "ep|obj|Note=x"), Obj(key, 2));

        Assert.Contains(expected, sql);
    }

    [Fact]
    public void Database_property_takes_no_level_arguments()
    {
        var key = new ObjectKey(string.Empty, "(database)", ObjectKind.Database);

        var sql = Sql(WithProperties(Obj(key, 1), "ep|database|Version=2.1"), Obj(key, 2));

        Assert.Contains("EXEC sys.sp_addextendedproperty @name = N'Version', @value = N'2.1';", sql);
    }

    [Fact]
    public void Values_with_quotes_and_line_breaks_survive()
    {
        var sql = Sql(WithProperties(Obj(Table("T"), 1), "ep|obj|MS_Description=It's\nsecond line", "ep|obj|Other=y"), Obj(Table("T"), 2));

        Assert.Contains("@value = N'It''s\nsecond line'", sql);
        Assert.Contains("@name = N'Other', @value = N'y'", sql);
    }

    [Fact]
    public void New_object_gets_all_its_properties()
    {
        var source = Database("dev", [WithProperties(Obj(View("V"), 1), "ep|obj|MS_Description=New view")]);

        var script = Generate(source, Database("prod", []));

        Assert.Contains("sp_addextendedproperty @name = N'MS_Description', @value = N'New view'", script.Sql);
        Assert.Contains(View("V"), script.Included);
    }

    [Fact]
    public void New_object_that_the_script_does_not_create_gets_nothing()
    {
        var source = Database("dev", [WithProperties(Obj(View("V"), 1), "ep|obj|MS_Description=New view")]);

        var script = Generate(source, Database("prod", []), new HashSet<ObjectKey>());

        Assert.Empty(script.Sql);
        Assert.Contains(script.Skipped, s => s.Key == View("V"));
    }

    [Fact]
    public void Unsupported_host_is_reported()
    {
        var key = new ObjectKey(string.Empty, "pf", ObjectKind.PartitionFunction);

        var script = Generate(Database("dev", [WithProperties(Obj(key, 1), "ep|obj|Note=x")]), Database("prod", [Obj(key, 2)]));

        Assert.Empty(script.Sql);
        Assert.Contains(script.Skipped, s => s.Key == key);
    }

    [Fact]
    public void Equal_properties_write_nothing()
    {
        Assert.Empty(Sql(WithProperties(Obj(Table("T"), 1), "ep|obj|A=1"), WithProperties(Obj(Table("T"), 2), "ep|obj|A=1")));
    }
}
