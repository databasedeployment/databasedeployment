using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SchemaDiff.Core.Migrations;

/// <summary>
/// A migration in the folder: <c>V###__description.sql</c> and, next to it, the
/// <c>V###__description.rollback.sql</c> that undoes it. The version decides the order in which
/// migrations run, the description is only for people.
/// </summary>
/// <param name="RollbackPath">Path of the rollback file, or null when there is none.</param>
public sealed record MigrationFile(int Version, string Description, string Path, string? RollbackPath)
{
    public const string Extension = ".sql";
    public const string RollbackExtension = ".rollback.sql";

    private static readonly Regex NamePattern = new(
        @"^V(?<version>\d+)__(?<name>.+?)(?<rollback>\.rollback)?\.sql$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public string FileName => System.IO.Path.GetFileName(Path);

    /// <summary>SHA-256 of the file bytes as lowercase hex. A changed byte gives a different checksum.</summary>
    public string Checksum() => ChecksumOf(File.ReadAllBytes(Path));

    public static string ChecksumOf(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    /// <summary><c>V001__add_phone.sql</c> for version 1 and the safe name <c>add_phone</c>.</summary>
    public static string FileNameFor(int version, string safeName, bool rollback = false) =>
        string.Create(CultureInfo.InvariantCulture, $"V{version:000}__{safeName}{(rollback ? RollbackExtension : Extension)}");

    /// <summary>Reads version and description from a file name. Null when the name does not follow the pattern.</summary>
    public static (int Version, string Description, bool IsRollback)? ParseName(string fileName)
    {
        var match = NamePattern.Match(fileName);
        if (!match.Success) return null;
        if (!int.TryParse(match.Groups["version"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var version)) return null;
        return (version, match.Groups["name"].Value.Replace('_', ' '), match.Groups["rollback"].Success);
    }

    /// <summary>
    /// Every migration in the folder in version order, each paired with its rollback file. Files
    /// that do not follow the pattern are ignored. Two migrations with the same version are an
    /// error, because their order would be undefined.
    /// </summary>
    public static IReadOnlyList<MigrationFile> Scan(string folder)
    {
        if (!Directory.Exists(folder)) return [];

        var forward = new Dictionary<int, string>();
        var rollbacks = new Dictionary<int, string>();
        foreach (var path in Directory.EnumerateFiles(folder, "V*" + Extension))
        {
            if (ParseName(System.IO.Path.GetFileName(path)) is not { } parsed) continue;
            var map = parsed.IsRollback ? rollbacks : forward;
            if (!map.TryAdd(parsed.Version, path))
                throw new InvalidOperationException(
                    $"Two migrations have version {parsed.Version}: {System.IO.Path.GetFileName(map[parsed.Version])} " +
                    $"and {System.IO.Path.GetFileName(path)}. Give one of them a new version.");
        }

        return forward
            .OrderBy(f => f.Key)
            .Select(f => new MigrationFile(f.Key, ParseName(System.IO.Path.GetFileName(f.Value))!.Value.Description,
                f.Value, rollbacks.GetValueOrDefault(f.Key)))
            .ToList();
    }
}
