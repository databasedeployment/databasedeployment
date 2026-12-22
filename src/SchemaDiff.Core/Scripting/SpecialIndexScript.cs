using System.Globalization;
using System.Text;
using SchemaDiff.Core.Model;
using static SchemaDiff.Core.Scripting.SqlName;

namespace SchemaDiff.Core.Scripting;

/// <summary>
/// CREATE and DROP for XML and spatial indexes. Their syntax has nothing in common with regular
/// indexes: no ASC or DESC, a single column, and options of their own.
/// </summary>
internal static class SpecialIndexScript
{
    /// <summary>
    /// <c>CREATE PRIMARY XML INDEX</c>, or a secondary index that names its primary and its kind
    /// (PATH, VALUE or PROPERTY). A secondary index needs its primary, so primaries are created first.
    /// </summary>
    public static string Create(string qualified, XmlIndexDefinition index) => index.IsPrimary
        ? $"CREATE PRIMARY XML INDEX {Id(index.Name)} ON {qualified} ({Id(index.Column)});"
        : $"CREATE XML INDEX {Id(index.Name)} ON {qualified} ({Id(index.Column)}) " +
          $"USING XML INDEX {Id(index.PrimaryIndexName!)} FOR {index.SecondaryType};";

    /// <summary>
    /// <c>CREATE SPATIAL INDEX</c>. A GEOMETRY grid needs its bounding box, and the AUTO_GRID schemes
    /// take no GRIDS clause because SQL Server picks the levels itself.
    /// </summary>
    public static string Create(string qualified, SpatialIndexDefinition index)
    {
        var sb = new StringBuilder($"CREATE SPATIAL INDEX {Id(index.Name)} ON {qualified} ({Id(index.Column)})")
            .Append(" USING ").Append(index.Tessellation);

        var options = new List<string>(3);
        if (index.HasBoundingBox)
            options.Add($"BOUNDING_BOX = ({Number(index.BoundingXMin)}, {Number(index.BoundingYMin)}, " +
                        $"{Number(index.BoundingXMax)}, {Number(index.BoundingYMax)})");
        if (!index.IsAutoGrid && index.Level1 is not null)
            options.Add($"GRIDS = (LEVEL_1 = {index.Level1}, LEVEL_2 = {index.Level2}, " +
                        $"LEVEL_3 = {index.Level3}, LEVEL_4 = {index.Level4})");
        if (index.CellsPerObject is { } cells)
            options.Add($"CELLS_PER_OBJECT = {cells.ToString(CultureInfo.InvariantCulture)}");

        if (options.Count > 0) sb.Append(" WITH (").Append(string.Join(", ", options)).Append(')');
        return sb.Append(';').ToString();
    }

    public static string Drop(string qualified, string name) => $"DROP INDEX {Id(name)} ON {qualified};";

    /// <summary>Every XML and spatial index of a new table, primaries before the secondaries that use them.</summary>
    public static IEnumerable<string> CreateAll(string qualified, ObjectSnapshot table) =>
        (table.XmlIndexes ?? []).OrderByDescending(x => x.IsPrimary).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => Create(qualified, x))
            .Concat((table.SpatialIndexes ?? []).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .Select(x => Create(qualified, x)));

    /// <summary>
    /// Changes between two versions of a table. An index whose definition differs is dropped and
    /// created again. Drops go secondary first, because a primary XML index cannot be dropped while a
    /// secondary uses it, and creates go primary first.
    /// </summary>
    public static (List<string> Drops, List<string> Creates) Diff(string qualified, ObjectSnapshot source, ObjectSnapshot target)
    {
        var drops = new List<string>();
        var creates = new List<string>();

        var sourceXml = (source.XmlIndexes ?? []).ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);
        var targetXml = (target.XmlIndexes ?? []).ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);
        var changedPrimaries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, index) in targetXml.OrderBy(x => x.Value.IsPrimary))
        {
            if (sourceXml.TryGetValue(name, out var wanted) && wanted == index) continue;
            drops.Add(Drop(qualified, name));
            if (index.IsPrimary) changedPrimaries.Add(name);
        }

        // Dropping a primary XML index drops its secondaries with it, so they are created again too.
        foreach (var (name, index) in sourceXml.OrderByDescending(x => x.Value.IsPrimary))
        {
            var unchanged = targetXml.TryGetValue(name, out var current) && current == index;
            var primaryRebuilt = !index.IsPrimary && index.PrimaryIndexName is { } primary && changedPrimaries.Contains(primary);
            if (!unchanged || primaryRebuilt) creates.Add(Create(qualified, index));
        }

        var sourceSpatial = (source.SpatialIndexes ?? []).ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);
        var targetSpatial = (target.SpatialIndexes ?? []).ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, index) in targetSpatial)
            if (!sourceSpatial.TryGetValue(name, out var wanted) || wanted != index)
                drops.Add(Drop(qualified, name));
        foreach (var (name, index) in sourceSpatial)
            if (!targetSpatial.TryGetValue(name, out var current) || current != index)
                creates.Add(Create(qualified, index));

        return (drops, creates);
    }

    private static string Number(double? value) =>
        (value ?? 0).ToString("0.############################", CultureInfo.InvariantCulture);
}
