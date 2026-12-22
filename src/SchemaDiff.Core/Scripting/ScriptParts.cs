using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Scripting;

/// <summary>
/// Canonical parts that belong to every kind of object but are scripted by their own sections:
/// extended properties and permissions. An object whose change is limited to these parts needs no
/// CREATE, ALTER or drop of its own, so the object generators leave it to those sections.
/// </summary>
internal static class ScriptParts
{
    public const string ExtendedProperties = "extendedProperties";
    public const string Permissions = "permissions";

    public static readonly IReadOnlySet<string> Shared = new HashSet<string>(StringComparer.Ordinal)
    {
        ExtendedProperties,
        Permissions,
    };

    /// <summary>True when every changed part is one that another section scripts.</summary>
    public static bool OnlyShared(ObjectDiff diff, IReadOnlySet<string>? alsoHandled = null) =>
        diff.Kind == DiffKind.Changed
        && diff.ChangedParts.Count > 0
        && diff.ChangedParts.All(p => Shared.Contains(p) || (alsoHandled?.Contains(p) ?? false));

    /// <summary>
    /// Splits a canonical part into entries. An entry starts with <paramref name="prefix"/>, a line
    /// without it continues the previous entry, because a value can hold line breaks of its own.
    /// </summary>
    public static List<string> Entries(ObjectSnapshot? snapshot, string part, string prefix)
    {
        var entries = new List<string>();
        if (snapshot is null || !snapshot.PartCanonical.TryGetValue(part, out var canonical)) return entries;

        foreach (var line in canonical.Split('\n'))
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal) || entries.Count == 0) entries.Add(line);
            else entries[^1] += "\n" + line;
        }
        return entries.Where(e => e.Length > 0).ToList();
    }
}
