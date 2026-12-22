using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Analysis;

/// <summary>A removed and an added object whose structure matches exactly, most likely a rename.</summary>
/// <param name="Removed">The old name, found only on the target.</param>
/// <param name="Added">The new name, found only in the source.</param>
/// <param name="Basis">What matched, for the warning shown to the user.</param>
public sealed record RenameCandidate(ObjectKey Removed, ObjectKey Added, string Basis);

/// <summary>
/// Finds probable renames without a refactor log. A removed and an added object of the same kind
/// whose structure is identical (the column list of a table, the body of a module without its own
/// name) were most likely renamed. The point is to warn: for a table a drop and create loses the
/// data, where sp_rename would have kept it.
///
/// No sp_rename is generated. A wrong match between two objects that only happen to look the same
/// would be destructive, so only unambiguous one to one matches are reported, and the user decides.
/// </summary>
public static class RenameDetector
{
    public static IReadOnlyList<RenameCandidate> Detect(CompareResult result)
    {
        var removedByKind = new Dictionary<ObjectKind, List<ObjectKey>>();
        var addedByKind = new Dictionary<ObjectKind, List<ObjectKey>>();

        foreach (var diff in result.Differences)
        {
            var map = diff.Kind switch
            {
                DiffKind.Removed => removedByKind,
                DiffKind.Added => addedByKind,
                _ => null,
            };
            if (map is null || !HasSignature(diff.Key.Kind)) continue;
            if (!map.TryGetValue(diff.Key.Kind, out var list)) map[diff.Key.Kind] = list = [];
            list.Add(diff.Key);
        }

        var candidates = new List<RenameCandidate>();
        foreach (var (kind, removed) in removedByKind.OrderBy(k => k.Key))
        {
            if (!addedByKind.TryGetValue(kind, out var added)) continue;

            var removedBySignature = GroupBySignature(removed, result.Target);
            var addedBySignature = GroupBySignature(added, result.Source);

            foreach (var (signature, removedKeys) in removedBySignature)
            {
                // Two objects with the same signature on either side make the match ambiguous.
                if (removedKeys.Count != 1) continue;
                if (!addedBySignature.TryGetValue(signature, out var addedKeys) || addedKeys.Count != 1) continue;

                candidates.Add(new RenameCandidate(removedKeys[0], addedKeys[0], Basis(kind)));
            }
        }

        return candidates;
    }

    private static bool HasSignature(ObjectKind kind) => kind is ObjectKind.Table || kind.IsModule();

    private static string Basis(ObjectKind kind) =>
        kind == ObjectKind.Table ? "identical column structure" : "identical body apart from the name";

    private static Dictionary<string, List<ObjectKey>> GroupBySignature(List<ObjectKey> keys, DatabaseSnapshot snapshot)
    {
        var result = new Dictionary<string, List<ObjectKey>>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            // An unreadable object has a placeholder instead of a definition. Two placeholders would match.
            if (!snapshot.Objects.TryGetValue(key, out var obj) || obj.Incomparable) continue;

            var signature = Signature(obj);
            // An empty signature (a table without columns, a module without a body) says nothing.
            if (signature.Length == 0) continue;

            if (!result.TryGetValue(signature, out var list)) result[signature] = list = [];
            list.Add(key);
        }
        return result;
    }

    /// <summary>
    /// A signature that does not depend on the name. For a table it is the canonical column list,
    /// which never contains the table name. A module repeats its own name in its CREATE statement,
    /// so that name is replaced by a placeholder first.
    /// </summary>
    private static string Signature(ObjectSnapshot obj)
    {
        if (obj.Key.Kind == ObjectKind.Table)
            return obj.PartCanonical.GetValueOrDefault("columns", string.Empty);

        var body = obj.PartCanonical.GetValueOrDefault("body", string.Empty);
        if (body.Length == 0) return body;

        // The normalizer writes every identifier as [name], so the own name appears as [schema].[name]
        // or [name]. The schema qualified form goes first, so a schema move is handled as well.
        var name = Bracket(obj.Key.Name);
        return body
            .Replace($"{Bracket(obj.Key.Schema)}.{name}", "[(self)]", StringComparison.OrdinalIgnoreCase)
            .Replace(name, "[(self)]", StringComparison.OrdinalIgnoreCase);
    }

    private static string Bracket(string name) => $"[{name.Replace("]", "]]")}]";
}
