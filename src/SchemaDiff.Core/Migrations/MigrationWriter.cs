using System.Text;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;

namespace SchemaDiff.Core.Migrations;

/// <summary>
/// Saves a deployment and its rollback as the next migration in a folder. Files are never
/// overwritten: a migration that may already have run somewhere must not change under the same
/// version, the checksum in the history would no longer match.
/// </summary>
public static class MigrationWriter
{
    /// <summary>Longest description part of a file name, so names stay readable and inside path limits.</summary>
    public const int MaxNameLength = 60;

    private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Builds the deployment and its rollback for a comparison and saves them as the next migration.
    /// Both scripts are built without <c>USE</c>, so the migration runs on whichever copy of the
    /// database the runner connects to.
    /// </summary>
    public static MigrationFile WriteDeployment(string folder, string description, CompareResult result,
        DeploymentOptions? options = null)
    {
        options = (options ?? DeploymentOptions.Default) with { UseTargetDatabase = false };
        var deployment = DeploymentScriptBuilder.Build(result, options);
        if (deployment.IsEmpty)
            throw new InvalidOperationException("The comparison has nothing to deploy, no migration was written.");

        var rollback = RollbackScriptBuilder.Build(result, deployment, options);
        return Write(folder, description, deployment.Sql, rollback.Sql);
    }

    /// <param name="version">Version to use. Null takes the next one after the highest in the folder.</param>
    /// <exception cref="IOException">A file with the same name already exists.</exception>
    public static MigrationFile Write(string folder, string description, string sql, string rollbackSql, int? version = null)
    {
        Directory.CreateDirectory(folder);

        var existing = MigrationFile.Scan(folder);
        var next = version ?? (existing.Count == 0 ? 1 : existing.Max(m => m.Version) + 1);
        if (next < 1) throw new ArgumentOutOfRangeException(nameof(version), version, "Versions start at 1.");
        if (existing.Any(m => m.Version == next))
            throw new IOException($"Version {next} already exists in {folder}. A written migration is never replaced.");

        var name = SafeName(description);
        var path = Path.Combine(folder, MigrationFile.FileNameFor(next, name));
        var rollbackPath = Path.Combine(folder, MigrationFile.FileNameFor(next, name, rollback: true));

        // The rollback goes first: if anything fails, no forward file exists without its rollback.
        WriteNew(rollbackPath, rollbackSql);
        try
        {
            WriteNew(path, sql);
        }
        catch
        {
            File.Delete(rollbackPath);
            throw;
        }

        return new MigrationFile(next, name.Replace('_', ' '), path, rollbackPath);
    }

    /// <summary>
    /// The description as a file name part: lower case letters and digits, everything else becomes
    /// a single underscore, cut at <see cref="MaxNameLength"/>. Letters outside ASCII are left out,
    /// so the name is the same on every file system.
    /// </summary>
    public static string SafeName(string description)
    {
        var sb = new StringBuilder(description.Length);
        foreach (var ch in description.Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            else if (ch == '\u0131') sb.Append('i');   // dotless i has no decomposition
            else if (char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            else if (sb.Length > 0 && sb[^1] != '_') sb.Append('_');
        }

        var name = sb.ToString().Trim('_');
        if (name.Length > MaxNameLength) name = name[..MaxNameLength].TrimEnd('_');
        return name.Length == 0 ? "migration" : name;
    }

    private static void WriteNew(string path, string content)
    {
        // CreateNew fails when the file exists, so a migration is never overwritten, not even in a race.
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream, Utf8WithoutBom);
        writer.Write(content);
    }
}
