using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Alias types are compared by base type and facets, table types by columns and constraints.
/// A table type cannot be altered, so the modules that take it as a parameter are kept with it.
/// </summary>
public class TypeComparisonTests
{
    private const int InnerObjectId = 500;
    private const int ProcId = 300;

    private static readonly ObjectKey IdList = new("dbo", "IdList", ObjectKind.TableType);

    private static UserDefinedTypeRow Alias(
        string name, string baseType, short maxLength = 9, byte precision = 19, byte scale = 4, bool nullable = true) =>
        new(1, "dbo", name, baseType, maxLength, precision, scale, nullable, null);

    private static TableTypeColumnRow Col(
        int columnId, string name, string typeName = "int", short maxLength = 4, string? defaultDefinition = null) =>
        new(InnerObjectId, columnId, name, "sys", typeName, maxLength, 10, 0, true, null, false, false, defaultDefinition);

    private static TableTypeIndexRow PrimaryKey(bool systemNamed = true, string name = "PK__IdList__3214EC07") =>
        new(InnerObjectId, 1, name, "CLUSTERED", true, true, false, name, systemNamed);

    private static IndexColumnRow Key(int indexId, int columnId, byte ordinal = 1) =>
        new(InnerObjectId, indexId, ordinal, columnId, ordinal, false, false);

    private static CatalogSet Catalog(Action<CatalogSet>? change = null)
    {
        var catalog = new CatalogSet
        {
            DatabaseName = "test",
            ServerName = "TESTSRV",
            TableTypes = [new TableTypeRow(7, "dbo", "IdList", InnerObjectId)],
            TableTypeColumns = [Col(1, "Id"), Col(2, "Label", "nvarchar", 40)],
        };
        change?.Invoke(catalog);
        return catalog;
    }

    private static DatabaseSnapshot Build(CatalogSet catalog, SnapshotOptions? options = null) =>
        SnapshotBuilder.Build(catalog, new ExtractionReport(), options ?? SnapshotOptions.Default);

    private static ObjectDiff SingleDiff(CatalogSet source, CatalogSet target) =>
        Assert.Single(SchemaComparer.Compare(Build(source), Build(target)).Differences);

    // Alias types

    [Fact]
    public void Alias_type_only_in_the_source_is_Added()
    {
        var diff = SingleDiff(new CatalogSet { UserDefinedTypes = [Alias("Amount", "decimal")] }, new CatalogSet());

        Assert.Equal((DiffKind.Added, ObjectKind.UserDefinedType, "Amount"), (diff.Kind, diff.Key.Kind, diff.Key.Name));
    }

    [Fact]
    public void Alias_type_only_in_the_target_is_Removed()
    {
        Assert.Equal(DiffKind.Removed,
            SingleDiff(new CatalogSet(), new CatalogSet { UserDefinedTypes = [Alias("Legacy", "int")] }).Kind);
    }

    [Fact]
    public void Identical_alias_types_are_equal()
    {
        var catalog = new CatalogSet { UserDefinedTypes = [Alias("Amount", "decimal")] };
        var result = SchemaComparer.Compare(Build(catalog), Build(catalog));

        Assert.Empty(result.Differences);
        // The type and the synthetic database object.
        Assert.Equal(2, result.EqualCount);
    }

    [Theory]
    [InlineData((byte)10, (byte)2, true)]
    [InlineData((byte)19, (byte)4, false)]
    public void Precision_scale_and_nullability_differences_are_Changed(byte precision, byte scale, bool nullable)
    {
        var diff = SingleDiff(
            new CatalogSet { UserDefinedTypes = [Alias("Amount", "decimal")] },
            new CatalogSet { UserDefinedTypes = [Alias("Amount", "decimal", precision: precision, scale: scale, nullable: nullable)] });

        Assert.Equal(DiffKind.Changed, diff.Kind);
    }

    [Fact]
    public void Alias_type_display_script_writes_the_facets()
    {
        var snapshot = Build(new CatalogSet { UserDefinedTypes = [Alias("Code", "varchar", maxLength: 10, nullable: false)] },
            SnapshotOptions.Default with { KeepDisplayScripts = true });

        Assert.Equal("CREATE TYPE [dbo].[Code] FROM [varchar](10) NOT NULL;",
            snapshot.Objects[new ObjectKey("dbo", "Code", ObjectKind.UserDefinedType)].DisplayScript);
    }

    // Table types

    [Fact]
    public void Table_type_only_in_the_source_is_Added()
    {
        var diff = SingleDiff(Catalog(), new CatalogSet());

        Assert.Equal((DiffKind.Added, IdList), (diff.Kind, diff.Key));
    }

    [Fact]
    public void Identical_table_types_are_equal()
    {
        Assert.Empty(SchemaComparer.Compare(Build(Catalog()), Build(Catalog())).Differences);
    }

    [Fact]
    public void An_extra_column_changes_the_columns_part()
    {
        var diff = SingleDiff(Catalog(c => c.TableTypeColumns.Add(Col(3, "Extra"))), Catalog());

        Assert.Equal(["columns"], diff.ChangedParts);
    }

    [Fact]
    public void A_column_type_change_is_detected()
    {
        var diff = SingleDiff(Catalog(c => c.TableTypeColumns[0] = Col(1, "Id", "bigint", 8)), Catalog());

        Assert.Equal(DiffKind.Changed, diff.Kind);
    }

    [Fact]
    public void A_column_default_difference_is_detected()
    {
        var diff = SingleDiff(
            Catalog(c => c.TableTypeColumns[1] = Col(2, "Label", "nvarchar", 40, "(N'x')")), Catalog());

        Assert.Equal(["columns"], diff.ChangedParts);
    }

    [Fact]
    public void A_primary_key_difference_changes_the_constraints_part()
    {
        var withKey = Catalog(c =>
        {
            c.TableTypeIndexes = [PrimaryKey()];
            c.TableTypeIndexColumns = [Key(1, 1)];
        });

        Assert.Equal(["constraints"], SingleDiff(withKey, Catalog()).ChangedParts);
    }

    [Fact]
    public void A_key_column_difference_is_detected()
    {
        var onId = Catalog(c => { c.TableTypeIndexes = [PrimaryKey()]; c.TableTypeIndexColumns = [Key(1, 1)]; });
        var onLabel = Catalog(c => { c.TableTypeIndexes = [PrimaryKey()]; c.TableTypeIndexColumns = [Key(1, 2)]; });

        Assert.Equal(["constraints"], SingleDiff(onId, onLabel).ChangedParts);
    }

    [Fact]
    public void System_generated_key_names_do_not_make_a_difference()
    {
        var a = Catalog(c => { c.TableTypeIndexes = [PrimaryKey(name: "PK__IdList__AAAA")]; c.TableTypeIndexColumns = [Key(1, 1)]; });
        var b = Catalog(c => { c.TableTypeIndexes = [PrimaryKey(name: "PK__IdList__BBBB")]; c.TableTypeIndexColumns = [Key(1, 1)]; });

        Assert.Empty(SchemaComparer.Compare(Build(a), Build(b)).Differences);
    }

    [Fact]
    public void Check_and_inline_index_differences_are_detected()
    {
        var withCheck = Catalog(c => c.TableTypeChecks = [new TableTypeCheckRow(InnerObjectId, "CK__IdList__1", true, "([Id]>(0))")]);
        var withIndex = Catalog(c =>
        {
            c.TableTypeIndexes = [new TableTypeIndexRow(InnerObjectId, 2, "IX_Label", "NONCLUSTERED", false, false, false, null, null)];
            c.TableTypeIndexColumns = [Key(2, 2)];
        });

        Assert.Equal(["constraints"], SingleDiff(withCheck, Catalog()).ChangedParts);
        Assert.Equal(["constraints"], SingleDiff(withIndex, Catalog()).ChangedParts);
    }

    [Fact]
    public void Constraint_order_in_the_catalog_does_not_affect_the_hash()
    {
        var checks = new[]
        {
            new TableTypeCheckRow(InnerObjectId, "CK_A", false, "([Id]>(0))"),
            new TableTypeCheckRow(InnerObjectId, "CK_B", false, "([Id]<(100))"),
        };
        var a = Catalog(c => c.TableTypeChecks = [checks[0], checks[1]]);
        var b = Catalog(c => c.TableTypeChecks = [checks[1], checks[0]]);

        Assert.Empty(SchemaComparer.Compare(Build(a), Build(b)).Differences);
    }

    [Fact]
    public void Display_script_writes_columns_then_constraints_without_system_names()
    {
        var catalog = Catalog(c =>
        {
            c.TableTypeIndexes = [PrimaryKey()];
            c.TableTypeIndexColumns = [Key(1, 1)];
            c.TableTypeChecks = [new TableTypeCheckRow(InnerObjectId, "CK_IdList_Positive", false, "([Id]>(0))")];
        });

        var script = Build(catalog, SnapshotOptions.Default with { KeepDisplayScripts = true }).Objects[IdList].DisplayScript;

        Assert.Equal(
            "CREATE TYPE [dbo].[IdList] AS TABLE (\n" +
            "    [Id] [int] NULL,\n" +
            "    [Label] [nvarchar](20) NULL,\n" +
            "    CONSTRAINT [CK_IdList_Positive] CHECK ([Id]>(0)),\n" +
            "    PRIMARY KEY CLUSTERED ([Id] ASC)\n" +
            ");",
            script!.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Modules_that_take_the_type_as_a_parameter_are_its_dependents()
    {
        // sys.sql_expression_dependencies does not see a parameter type, the dependents come from sys.parameters.
        var catalog = Catalog(c =>
        {
            c.Objects = [new ObjectRow(ProcId, "dbo", "UseList", "P", DateTime.UnixEpoch, 0)];
            c.Modules = [new ModuleRow(ProcId, "CREATE PROCEDURE dbo.UseList @ids dbo.IdList READONLY AS SELECT 1", true, true)];
            c.TableTypeDependents = [new TableTypeDependentRow(7, ProcId), new TableTypeDependentRow(7, 999)];
        });

        var dependents = Build(catalog).Objects[IdList].DependentModules;

        Assert.Equal(new ObjectKey("dbo", "UseList", ObjectKind.Procedure), Assert.Single(dependents!));
    }
}
