using System.Text;
using SchemaDiff.Core.Model;
using static SchemaDiff.Core.Scripting.SqlName;

namespace SchemaDiff.Core.Scripting;

public sealed record FullTextScriptResult(
    string Sql,
    IReadOnlyList<ObjectKey> Included,
    IReadOnlyList<SkippedObject> Skipped)
{
    public bool IsEmpty => Included.Count == 0;
}

/// <summary>
/// Full-text catalogs, stoplists and the full-text index of each table. SQL Server does not allow
/// full-text DDL inside a user transaction, so this section runs around the transaction:
/// <see cref="Before"/> drops the full-text indexes that are about to change, before the
/// transaction alters their tables, and <see cref="After"/> creates catalogs, stoplists and
/// indexes once the tables exist. A full-text index is also rebuilt when its KEY INDEX or one of
/// its columns changes, because SQL Server refuses to touch either while the index exists.
/// </summary>
public static class FullTextScriptGenerator
{
    public const string Part = "fullText";

    public static readonly IReadOnlySet<ObjectKind> HandledKinds = new HashSet<ObjectKind>
    {
        ObjectKind.FullTextCatalog,
        ObjectKind.FullTextStoplist,
    };

    /// <summary>Drops the full-text indexes that are rebuilt or removed on tables that stay.</summary>
    public static FullTextScriptResult Before(CompareResult result)
    {
        var included = new List<ObjectKey>();
        var sb = new StringBuilder();

        foreach (var (key, source, target) in ChangedTables(result))
        {
            if (target.FullTextIndex is null) continue;
            if (source.FullTextIndex is not null && !NeedsRebuild(source, target)) continue;

            sb.AppendLine(FullTextScript.Drop(Qualified(key)));
            included.Add(key);
        }

        if (sb.Length > 0)
        {
            sb.AppendLine("GO");
            sb.AppendLine();
        }
        return new FullTextScriptResult(sb.ToString(), included, []);
    }

    /// <summary>Catalogs and stoplists, then the indexes, then removed catalogs and stoplists.</summary>
    public static FullTextScriptResult After(CompareResult result, bool includeDrops = true)
    {
        var included = new List<ObjectKey>();
        var skipped = new List<SkippedObject>();
        var sb = new StringBuilder();

        var objects = result.Differences
            .Where(d => HandledKinds.Contains(d.Key.Kind) && !ScriptParts.OnlyShared(d))
            .OrderByDescending(d => d.Key.Kind == ObjectKind.FullTextStoplist)
            .ThenBy(d => d.Key.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Stoplists and catalogs first, a full-text index names both.
        foreach (var diff in objects.Where(d => d.Kind is DiffKind.Added or DiffKind.Changed))
        {
            var statements = diff.Kind == DiffKind.Added ? Create(diff.Key, result) : Change(diff.Key, result);
            if (statements is null)
            {
                skipped.Add(new SkippedObject(diff.Key, diff.Kind == DiffKind.Added
                    ? "no CREATE text, the snapshot was taken without a display script"
                    : "the change could not be read, apply it by hand"));
                continue;
            }
            if (statements.Count == 0) continue;
            Batch(sb, statements);
            included.Add(diff.Key);
        }

        var newTables = result.Differences.Where(d => d.Key.Kind == ObjectKind.Table && d.Kind == DiffKind.Added)
            .Select(d => d.Key).OrderBy(k => k.Schema, StringComparer.OrdinalIgnoreCase).ThenBy(k => k.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var key in newTables)
        {
            if (result.Source.Objects[key].FullTextIndex is not { } index) continue;
            Batch(sb, IndexStatements(Qualified(key), index));
            included.Add(key);
        }

        foreach (var (key, source, target) in ChangedTables(result))
        {
            if (source.FullTextIndex is not { } index) continue;
            var qualified = Qualified(key);
            if (target.FullTextIndex is null || NeedsRebuild(source, target))
                Batch(sb, IndexStatements(qualified, index));
            else if (index.IsEnabled != target.FullTextIndex.IsEnabled)
                Batch(sb, [FullTextScript.SetEnabled(qualified, index.IsEnabled)]);
            else continue;
            included.Add(key);
        }

        foreach (var diff in objects.Where(d => d.Kind == DiffKind.Removed).OrderBy(d => d.Key.Kind == ObjectKind.FullTextStoplist))
        {
            if (!includeDrops)
            {
                skipped.Add(new SkippedObject(diff.Key, "drops are turned off, the object stays on the target"));
                continue;
            }
            var name = Literal(diff.Key.Name);
            Batch(sb, diff.Key.Kind == ObjectKind.FullTextCatalog
                ? [$"IF EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE name = N'{name}')", "    " + FullTextScript.DropCatalog(diff.Key.Name)]
                : [$"IF EXISTS (SELECT 1 FROM sys.fulltext_stoplists WHERE name = N'{name}')", "    " + FullTextScript.DropStoplist(diff.Key.Name)]);
            included.Add(diff.Key);
        }

        return new FullTextScriptResult(sb.ToString(), included, skipped);
    }

    /// <summary>
    /// The definition differs, or the KEY INDEX or a full-text column changes with the table. In
    /// every case the index has to go before the transaction and come back after it.
    /// </summary>
    private static bool NeedsRebuild(ObjectSnapshot source, ObjectSnapshot target)
    {
        var wanted = source.FullTextIndex!;
        var current = target.FullTextIndex!;
        if (wanted.KeyIndexName != current.KeyIndexName || wanted.CatalogName != current.CatalogName
            || wanted.ChangeTracking != current.ChangeTracking || wanted.Stoplist != current.Stoplist
            || !wanted.Columns.SequenceEqual(current.Columns))
            return true;

        var sourceKey = source.IndexDefinitions?.FirstOrDefault(i => i.Name.Equals(wanted.KeyIndexName, StringComparison.OrdinalIgnoreCase));
        var targetKey = target.IndexDefinitions?.FirstOrDefault(i => i.Name.Equals(current.KeyIndexName, StringComparison.OrdinalIgnoreCase));
        if (sourceKey is not null && targetKey is not null && Signature(sourceKey) != Signature(targetKey)) return true;

        var columns = wanted.Columns.Select(c => c.Column).Concat(wanted.Columns.Select(c => c.TypeColumn).OfType<string>())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sourceColumns = (source.Columns ?? []).Where(c => columns.Contains(c.Name)).ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var targetColumns = (target.Columns ?? []).Where(c => columns.Contains(c.Name)).ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        return sourceColumns.Any(c => !targetColumns.TryGetValue(c.Key, out var t) || t != c.Value);
    }

    private static string Signature(IndexDefinition index) =>
        $"{index.IsUnique}|{index.TypeDesc}|{string.Join(",", index.KeyColumns.Select(k => k.Column))}|{index.FilterDefinition}";

    private static IEnumerable<(ObjectKey Key, ObjectSnapshot Source, ObjectSnapshot Target)> ChangedTables(CompareResult result) =>
        result.Differences
            .Where(d => d.Key.Kind == ObjectKind.Table && d.Kind == DiffKind.Changed)
            .OrderBy(d => d.Key.Schema, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Key.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => (d.Key, result.Source.Objects[d.Key], result.Target.Objects[d.Key]));

    private static List<string> IndexStatements(string qualified, FullTextIndexDefinition index)
    {
        var statements = new List<string> { FullTextScript.Create(qualified, index) };
        if (!index.IsEnabled) statements.Add(FullTextScript.SetEnabled(qualified, enabled: false));
        return statements;
    }

    private static List<string>? Create(ObjectKey key, CompareResult result)
    {
        var script = result.Source.Objects[key].DisplayScript;
        if (string.IsNullOrWhiteSpace(script)) return null;
        var exists = key.Kind == ObjectKind.FullTextCatalog
            ? $"IF NOT EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE name = N'{Literal(key.Name)}')"
            : $"IF NOT EXISTS (SELECT 1 FROM sys.fulltext_stoplists WHERE name = N'{Literal(key.Name)}')";
        var lines = new List<string> { exists, "BEGIN" };
        lines.AddRange(script.TrimEnd().Split('\n').Select(l => "    " + l.TrimEnd('\r')));
        lines.Add("END");
        return lines;
    }

    /// <summary>
    /// A stoplist changes word by word. A catalog changes its accent sensitivity with REBUILD and
    /// becomes the default with AS DEFAULT. Null when the change cannot be read.
    /// </summary>
    private static List<string>? Change(ObjectKey key, CompareResult result)
    {
        var source = result.Source.Objects[key];
        var target = result.Target.Objects[key];

        if (key.Kind == ObjectKind.FullTextStoplist)
        {
            if (source.Stopwords is null || target.Stopwords is null) return null;
            var current = target.Stopwords.ToHashSet();
            var wanted = source.Stopwords.ToHashSet();
            return source.Stopwords.Where(w => !current.Contains(w)).Select(w => FullTextScript.Stopword(key.Name, w, add: true))
                .Concat(target.Stopwords.Where(w => !wanted.Contains(w)).Select(w => FullTextScript.Stopword(key.Name, w, add: false)))
                .ToList();
        }

        var sourceDefinition = source.PartCanonical.GetValueOrDefault("definition");
        var targetDefinition = target.PartCanonical.GetValueOrDefault("definition");
        if (sourceDefinition is null || targetDefinition is null) return null;

        var statements = new List<string>();
        if (Flag(sourceDefinition, "accent") is { } accent && accent != Flag(targetDefinition, "accent"))
            statements.Add($"ALTER FULLTEXT CATALOG {Id(key.Name)} REBUILD WITH ACCENT_SENSITIVITY = {(accent ? "ON" : "OFF")};");
        if (Flag(sourceDefinition, "default") == true && Flag(targetDefinition, "default") != true)
            statements.Add($"ALTER FULLTEXT CATALOG {Id(key.Name)} AS DEFAULT;");
        return statements;
    }

    private static bool? Flag(string definition, string name)
    {
        foreach (var field in definition.Split('|'))
            if (field.StartsWith(name + "=", StringComparison.Ordinal)) return field[(name.Length + 1)..] == "1";
        return null;
    }

    private static void Batch(StringBuilder sb, IEnumerable<string> statements)
    {
        foreach (var statement in statements) sb.AppendLine(statement);
        sb.AppendLine("GO");
        sb.AppendLine();
    }
}
