using System.Security.Cryptography;
using System.Text;
using SchemaDiff.Core.Hashing;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Migrations;

/// <summary>
/// One hash for the whole schema of a database, built from the hash of every object. Two
/// databases with the same fingerprint compare equal object by object. The migration history
/// table is left out, it changes with every run and is not part of the schema being managed.
/// </summary>
public static class SchemaFingerprint
{
    public static string Of(DatabaseSnapshot snapshot)
    {
        var lines = snapshot.Objects
            .Where(o => !ObjectKeyComparer.CaseInsensitive.Equals(o.Key, MigrationHistory.Key))
            .Select(o => $"{(int)o.Key.Kind}|{o.Key.Schema.ToLowerInvariant()}|{o.Key.Name.ToLowerInvariant()}|" +
                         (o.Value.Incomparable ? "?" : Hash.ToHex(o.Value.Hash)))
            .Order(StringComparer.Ordinal);

        var text = string.Join('\n', lines);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}
