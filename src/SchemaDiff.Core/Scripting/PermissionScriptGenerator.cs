using System.Text;
using SchemaDiff.Core.Model;
using static SchemaDiff.Core.Scripting.SqlName;

namespace SchemaDiff.Core.Scripting;

public sealed record PermissionScriptResult(
    string Sql,
    IReadOnlyList<ObjectKey> Included,
    IReadOnlyList<SkippedObject> Skipped)
{
    public bool IsEmpty => Included.Count == 0;
}

/// <summary>
/// GRANT, DENY and REVOKE for the permissions part of every object: object and column
/// permissions, schema permissions and database permissions. A permission the target has and the
/// source does not is revoked, a permission the source has is granted or denied. Revokes run first,
/// so a GRANT that turns into a DENY ends as a DENY.
///
/// The section runs after every object exists and before removed users and roles are dropped, so
/// both the secured object and the grantee are there. A grantee that neither exists on the target
/// nor is created by the script is reported instead of failing the whole deployment.
/// </summary>
public static class PermissionScriptGenerator
{
    /// <param name="created">
    /// Objects the script creates. A new object outside this set has nothing to grant on. Null
    /// means every new object is created.
    /// </param>
    public static PermissionScriptResult Generate(CompareResult result, IReadOnlySet<ObjectKey>? created = null)
    {
        var included = new List<ObjectKey>();
        var skipped = new List<SkippedObject>();
        var sb = new StringBuilder(2048);
        var principals = RoleScriptGenerator.Principals(result);

        foreach (var diff in result.Differences
                     .Where(d => d.Kind is DiffKind.Added or DiffKind.Changed)
                     .OrderBy(d => d.Key.Kind).ThenBy(d => d.Key.Schema, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(d => d.Key.Name, StringComparer.OrdinalIgnoreCase))
        {
            var host = diff.Key;
            var wanted = Entries(result.Source.Objects.GetValueOrDefault(host));
            var current = diff.Kind == DiffKind.Added ? [] : Entries(result.Target.Objects.GetValueOrDefault(host));
            if (wanted.Count == current.Count && wanted.Keys.All(current.ContainsKey)) continue;

            if (diff.Kind == DiffKind.Added && created is not null && !created.Contains(host))
            {
                skipped.Add(new SkippedObject(host, "its permissions are not granted because the object is not created by this script"));
                continue;
            }

            var statements = new List<string>();
            foreach (var (_, entry) in current.Where(e => !wanted.ContainsKey(e.Key)).OrderBy(e => e.Key, StringComparer.Ordinal))
                if (Statement(host, entry, revoke: true) is { } revoke) statements.Add(revoke);

            foreach (var (_, entry) in wanted.Where(e => !current.ContainsKey(e.Key)).OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                if (!principals.Contains(entry.Grantee))
                {
                    skipped.Add(new SkippedObject(host,
                        $"{entry.State} {entry.Permission} to {entry.Grantee} is left out, the principal does not exist on the target"));
                    continue;
                }
                if (Statement(host, entry, revoke: false) is { } grant) statements.Add(grant);
            }

            if (statements.Count == 0) continue;
            foreach (var statement in statements) sb.AppendLine(statement);
            sb.AppendLine("GO");
            sb.AppendLine();
            included.Add(host);
        }

        return new PermissionScriptResult(sb.ToString(), included, skipped);
    }

    private static string? Statement(ObjectKey host, Entry entry, bool revoke)
    {
        string on;
        string? columnGuard = null;
        switch (host.Kind)
        {
            case ObjectKind.Database:
                on = string.Empty;
                break;
            case ObjectKind.Schema:
                on = $" ON SCHEMA::{Id(host.Name)}";
                break;
            default:
                on = entry.Column is null
                    ? $" ON OBJECT::{Qualified(host)}"
                    : $" ON OBJECT::{Qualified(host)} ({Id(entry.Column)})";
                // A column held back by safe mode may not exist, the statement would fail the deployment.
                if (entry.Column is not null)
                    columnGuard = $"IF COL_LENGTH(N'{Literal(Qualified(host))}', N'{Literal(entry.Column)}') IS NOT NULL";
                break;
        }

        var grantee = Id(entry.Grantee);
        string statement;
        if (revoke)
        {
            // CASCADE takes back what the grantee passed on with its grant option.
            var cascade = entry.State == "GRANT_WITH_GRANT_OPTION" ? " CASCADE" : string.Empty;
            statement = $"REVOKE {entry.Permission}{on} FROM {grantee}{cascade};";
        }
        else
        {
            statement = entry.State switch
            {
                "DENY" => $"DENY {entry.Permission}{on} TO {grantee};",
                "GRANT_WITH_GRANT_OPTION" => $"GRANT {entry.Permission}{on} TO {grantee} WITH GRANT OPTION;",
                _ => $"GRANT {entry.Permission}{on} TO {grantee};",
            };
        }

        return columnGuard is null ? statement : $"{columnGuard}{Environment.NewLine}    {statement}";
    }

    /// <summary>The permissions part, one entry per <c>perm|scope|STATE PERMISSION TO grantee</c> line.</summary>
    private static Dictionary<string, Entry> Entries(ObjectSnapshot? snapshot)
    {
        var map = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var line in ScriptParts.Entries(snapshot, ScriptParts.Permissions, "perm|"))
        {
            var fields = line.Split('|', 3);
            if (fields.Length < 3) continue;

            var statement = fields[2];
            var space = statement.IndexOf(' ');
            var to = statement.LastIndexOf(" TO ", StringComparison.Ordinal);
            if (space < 0 || to <= space) continue;

            var column = fields[1].StartsWith("col:", StringComparison.Ordinal) ? fields[1][4..] : null;
            map[$"{fields[1]}|{statement}"] = new Entry(statement[..space], statement[(space + 1)..to], statement[(to + 4)..], column);
        }
        return map;
    }

    private sealed record Entry(string State, string Permission, string Grantee, string? Column);
}
