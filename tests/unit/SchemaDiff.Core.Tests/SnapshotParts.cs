using SchemaDiff.Core.Hashing;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Tests;

/// <summary>Sets canonical parts on test snapshots the way the snapshot builder does, text and hash together.</summary>
internal static class SnapshotParts
{
    public static ObjectSnapshot WithPart(this ObjectSnapshot snapshot, string part, string canonical)
    {
        snapshot.PartCanonical[part] = canonical;
        snapshot.Parts[part] = Hash.Of(canonical);
        return snapshot;
    }

    public static ObjectSnapshot WithScript(this ObjectSnapshot snapshot, string script)
    {
        snapshot.DisplayScript = script;
        return snapshot;
    }
}
