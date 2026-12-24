using System.Text;
using SchemaDiff.Core.Model;
using static SchemaDiff.Core.Scripting.SqlName;

namespace SchemaDiff.Core.Scripting;

public sealed record ExtendedPropertyScriptResult(
    string Sql,
    IReadOnlyList<ObjectKey> Included,
    IReadOnlyList<SkippedObject> Skipped)
{
    public bool IsEmpty => Included.Count == 0;
}

/// <summary>
/// sp_addextendedproperty, sp_updateextendedproperty and sp_dropextendedproperty for the extended
/// properties (MS_Description and others) of every object, its columns, parameters and indexes, of
/// schemas, users and roles and of the database itself. A property is identified by its scope and
/// name, so a changed value is updated in place instead of dropped and added.
///
/// The section runs after every object exists. A property of a column that safe mode held back is
/// guarded by COL_LENGTH, so a missing column skips the statement instead of failing the deployment.
/// Dropping an index also drops its properties, so those statements look at what is there when they run
/// and an index that the script creates again gets its properties back.
/// </summary>
public static class ExtendedPropertyScriptGenerator
{
    /// <param name="created">
    /// Objects the script creates. A new object outside this set has nothing to describe. Null means
    /// every new object is created.
    /// </param>
    public static ExtendedPropertyScriptResult Generate(CompareResult result, IReadOnlySet<ObjectKey>? created = null)
    {
        var included = new List<ObjectKey>();
        var skipped = new List<SkippedObject>();
        var sb = new StringBuilder(2048);

        foreach (var diff in result.Differences
                     .Where(d => d.Kind is DiffKind.Added or DiffKind.Changed)
                     .OrderBy(d => d.Key.Kind).ThenBy(d => d.Key.Schema, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(d => d.Key.Name, StringComparer.OrdinalIgnoreCase))
        {
            var host = diff.Key;
            var source = result.Source.Objects.GetValueOrDefault(host);
            var wanted = Properties(source);
            var current = diff.Kind == DiffKind.Added ? [] : Properties(result.Target.Objects.GetValueOrDefault(host));
            var rebuilt = IndexesRebuilt(diff) && wanted.Keys.Any(k => IsIndex(k.Scope));
            if (!rebuilt && wanted.Count == current.Count && wanted.All(p => current.TryGetValue(p.Key, out var v) && v == p.Value)) continue;

            if (diff.Kind == DiffKind.Added && created is not null && !created.Contains(host))
            {
                skipped.Add(new SkippedObject(host, "its extended properties are not added because the object is not created by this script"));
                continue;
            }

            var parent = source?.Parent ?? result.Target.Objects.GetValueOrDefault(host)?.Parent;
            if (HostLevels(host, parent) is not { } levels)
            {
                skipped.Add(new SkippedObject(host, "extended properties of this kind of object are not scripted, apply them by hand"));
                continue;
            }

            var statements = new List<string>();
            foreach (var ((scope, name), _) in Sorted(current.Where(p => !wanted.ContainsKey(p.Key))))
                statements.Add(Call("sp_dropextendedproperty", host, levels, scope, name, null));
            foreach (var ((scope, name), value) in Sorted(wanted))
            {
                if (!current.TryGetValue((scope, name), out var existing))
                    statements.Add(Call("sp_addextendedproperty", host, levels, scope, name, value));
                else if (!string.Equals(existing, value, StringComparison.Ordinal))
                    statements.Add(Call("sp_updateextendedproperty", host, levels, scope, name, value));
                else if (rebuilt && IsIndex(scope))
                    statements.Add(Call("sp_addextendedproperty", host, levels, scope, name, value));
            }

            foreach (var statement in statements) sb.AppendLine(statement);
            sb.AppendLine("GO");
            sb.AppendLine();
            included.Add(host);
        }

        return new ExtendedPropertyScriptResult(sb.ToString(), included, skipped);
    }

    /// <summary>
    /// The level0 and level1 arguments of the host. A DML trigger hangs under its table or view,
    /// everything in a schema under the schema, principals under USER and the database needs none.
    /// </summary>
    private static List<(string Type, string Name)>? HostLevels(ObjectKey host, ObjectKey? parent) => host.Kind switch
    {
        ObjectKind.Database => [],
        ObjectKind.Schema => [("SCHEMA", host.Name)],
        ObjectKind.Role or ObjectKind.User => [("USER", host.Name)],
        ObjectKind.Table => [("SCHEMA", host.Schema), ("TABLE", host.Name)],
        ObjectKind.View => [("SCHEMA", host.Schema), ("VIEW", host.Name)],
        ObjectKind.Procedure => [("SCHEMA", host.Schema), ("PROCEDURE", host.Name)],
        ObjectKind.ScalarFunction or ObjectKind.InlineTableFunction or ObjectKind.TableFunction =>
            [("SCHEMA", host.Schema), ("FUNCTION", host.Name)],
        ObjectKind.Sequence => [("SCHEMA", host.Schema), ("SEQUENCE", host.Name)],
        ObjectKind.Synonym => [("SCHEMA", host.Schema), ("SYNONYM", host.Name)],
        ObjectKind.Trigger when parent is { } table =>
            [("SCHEMA", table.Schema), (table.Kind == ObjectKind.View ? "VIEW" : "TABLE", table.Name), ("TRIGGER", host.Name)],
        _ => null,
    };

    private static string Call(string procedure, ObjectKey host, List<(string Type, string Name)> levels,
        string scope, string name, string? value)
    {
        var args = new List<string> { $"@name = N'{Literal(name)}'" };
        if (value is not null) args.Add($"@value = N'{Literal(value)}'");

        var all = new List<(string Type, string Name)>(levels);
        string? column = null;
        if (scope.StartsWith("col:", StringComparison.Ordinal)) all.Add(("COLUMN", column = scope[4..]));
        else if (scope.StartsWith("param:", StringComparison.Ordinal)) all.Add(("PARAMETER", scope[6..]));
        else if (scope.StartsWith("index:", StringComparison.Ordinal)) all.Add(("INDEX", scope[6..]));

        for (var i = 0; i < all.Count; i++)
            args.Add($"@level{i}type = N'{all[i].Type}', @level{i}name = N'{Literal(all[i].Name)}'");

        if (IsIndex(scope)) return IndexCall(procedure, host, scope[6..], name, string.Join(", ", args));

        var call = $"EXEC sys.{procedure} {string.Join(", ", args)};";
        if (column is null || host.Kind is not (ObjectKind.Table or ObjectKind.View)) return call;

        // A column held back by safe mode is missing on the target, its property is left alone.
        return $"IF COL_LENGTH(N'{Literal(Qualified(host))}', N'{Literal(column)}') IS NOT NULL{Environment.NewLine}    {call}";
    }

    private static bool IsIndex(string scope) => scope.StartsWith("index:", StringComparison.Ordinal);

    /// <summary>Whether the script may have dropped and created indexes of the object. ALTER VIEW drops all of them.</summary>
    private static bool IndexesRebuilt(ObjectDiff diff) => diff.Kind == DiffKind.Changed
        && (diff.ChangedParts.Contains("indexes")
            || (diff.Key.Kind == ObjectKind.View && diff.ChangedParts.Any(p => !ScriptParts.Shared.Contains(p))));

    /// <summary>
    /// A property of an index. It is dropped or updated only when it is still there, and added only when
    /// the index exists without it.
    /// </summary>
    private static string IndexCall(string procedure, ObjectKey host, string index, string name, string args)
    {
        var onIndex = $"SELECT 1 FROM sys.indexes AS i WHERE i.object_id = OBJECT_ID(N'{Literal(Qualified(host))}') AND i.name = N'{Literal(index)}'";
        var withProperty = "SELECT 1 FROM sys.indexes AS i INNER JOIN sys.extended_properties AS p " +
            $"ON p.class = 7 AND p.major_id = i.object_id AND p.minor_id = i.index_id AND p.name = N'{Literal(name)}' " +
            $"WHERE i.object_id = OBJECT_ID(N'{Literal(Qualified(host))}') AND i.name = N'{Literal(index)}'";
        if (procedure == "sp_dropextendedproperty")
            return $"IF EXISTS ({withProperty}){Environment.NewLine}    EXEC sys.{procedure} {args};";
        return $"IF EXISTS ({withProperty}){Environment.NewLine}    EXEC sys.sp_updateextendedproperty {args};{Environment.NewLine}" +
               $"ELSE IF EXISTS ({onIndex}){Environment.NewLine}    EXEC sys.sp_addextendedproperty {args};";
    }

    private static IEnumerable<KeyValuePair<(string Scope, string Name), string>> Sorted(
        IEnumerable<KeyValuePair<(string Scope, string Name), string>> properties) =>
        properties.OrderBy(p => p.Key.Scope, StringComparer.Ordinal).ThenBy(p => p.Key.Name, StringComparer.Ordinal);

    /// <summary>The extended properties part, keyed by scope and name: <c>ep|col:Name|MS_Description=text</c>.</summary>
    private static Dictionary<(string Scope, string Name), string> Properties(ObjectSnapshot? snapshot)
    {
        var map = new Dictionary<(string, string), string>();
        foreach (var entry in ScriptParts.Entries(snapshot, ScriptParts.ExtendedProperties, "ep|"))
        {
            var fields = entry.Split('|', 3);
            if (fields.Length < 3) continue;
            var equals = fields[2].IndexOf('=');
            if (equals <= 0) continue;
            map[(fields[1], fields[2][..equals])] = fields[2][(equals + 1)..];
        }
        return map;
    }
}
