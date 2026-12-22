using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Partition functions are compared by input type, range direction and boundary values in order.
/// Partition schemes are compared by their function and the filegroup of each partition.
/// </summary>
public class PartitionComparisonTests
{
    private static CatalogSet Function(string name, bool right, string type, params string[] bounds) => new()
    {
        PartitionFunctions = [new PartitionFunctionRow(1, name, right, type)],
        PartitionRangeValues = [.. bounds.Select((b, i) => new PartitionRangeValueRow(1, i + 1, b))],
    };

    private static CatalogSet Scheme(string name, string function, params string[] filegroups) => new()
    {
        PartitionSchemes = [new PartitionSchemeRow(70, name, function)],
        PartitionSchemeFiles = [.. filegroups.Select((f, i) => new PartitionSchemeFileRow(70, i + 1, f))],
    };

    private static DatabaseSnapshot Build(CatalogSet catalog, SnapshotOptions? options = null) =>
        SnapshotBuilder.Build(catalog, new ExtractionReport(), options ?? SnapshotOptions.Default);

    private static CompareResult Compare(CatalogSet source, CatalogSet target) =>
        SchemaComparer.Compare(Build(source), Build(target));

    [Fact]
    public void Function_only_in_the_source_is_Added()
    {
        var diff = Assert.Single(Compare(Function("pfMonthly", true, "datetime2", "2025-01-01", "2025-02-01"), new CatalogSet()).Differences);

        Assert.Equal((DiffKind.Added, ObjectKind.PartitionFunction, "pfMonthly"), (diff.Kind, diff.Key.Kind, diff.Key.Name));
    }

    [Fact]
    public void Identical_functions_are_equal()
    {
        Assert.Empty(Compare(Function("pf", true, "int", "10", "20", "30"), Function("pf", true, "int", "10", "20", "30")).Differences);
    }

    [Fact]
    public void Different_boundary_values_are_Changed()
    {
        Assert.Single(Compare(Function("pf", true, "int", "10", "20", "30"), Function("pf", true, "int", "10", "20")).Differences,
            d => d.Kind == DiffKind.Changed);
    }

    [Fact]
    public void Different_range_direction_is_Changed()
    {
        Assert.Single(Compare(Function("pf", true, "int", "10"), Function("pf", false, "int", "10")).Differences,
            d => d.Kind == DiffKind.Changed);
    }

    [Fact]
    public void Boundary_order_comes_from_the_boundary_id_not_the_row_order()
    {
        var ordered = Function("pf", true, "int", "10", "20");
        var shuffled = Function("pf", true, "int", "10", "20");
        shuffled.PartitionRangeValues.Reverse();

        Assert.Empty(Compare(ordered, shuffled).Differences);
    }

    [Fact]
    public void Scheme_only_in_the_source_is_Added()
    {
        var diff = Assert.Single(Compare(Scheme("psMonthly", "pfMonthly", "PRIMARY", "FG1", "FG2"), new CatalogSet()).Differences);

        Assert.Equal((DiffKind.Added, ObjectKind.PartitionScheme), (diff.Kind, diff.Key.Kind));
    }

    [Fact]
    public void Scheme_bound_to_another_function_is_Changed()
    {
        Assert.Single(Compare(Scheme("ps", "pfNew", "PRIMARY"), Scheme("ps", "pfOld", "PRIMARY")).Differences,
            d => d.Kind == DiffKind.Changed);
    }

    [Fact]
    public void Scheme_with_another_filegroup_mapping_is_Changed()
    {
        Assert.Single(Compare(Scheme("ps", "pf", "FG1", "FG2"), Scheme("ps", "pf", "FG2", "FG1")).Differences,
            d => d.Kind == DiffKind.Changed);
    }

    [Fact]
    public void Display_scripts_follow_the_ssms_layout()
    {
        var options = SnapshotOptions.Default with { KeepDisplayScripts = true };
        var function = Build(Function("pfDate", true, "datetime", "2010-01-01T00:00:00"), options)
            .Objects[new ObjectKey(string.Empty, "pfDate", ObjectKind.PartitionFunction)];
        var scheme = Build(Scheme("psDate", "pfDate", "PRIMARY", "FG1"), options)
            .Objects[new ObjectKey(string.Empty, "psDate", ObjectKind.PartitionScheme)];

        Assert.Equal("CREATE PARTITION FUNCTION [pfDate](datetime) AS RANGE RIGHT FOR VALUES (N'2010-01-01T00:00:00.000');",
            function.DisplayScript);
        Assert.Equal("CREATE PARTITION SCHEME [psDate] AS PARTITION [pfDate] TO ([PRIMARY], [FG1]);", scheme.DisplayScript);
    }
}
