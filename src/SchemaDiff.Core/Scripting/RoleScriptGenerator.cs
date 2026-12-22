using System.Text;
using SchemaDiff.Core.Model;
using static SchemaDiff.Core.Scripting.SqlName;

namespace SchemaDiff.Core.Scripting;

public sealed record RoleScriptOptions
{
    /// <summary>Drop users and roles that exist on the target but not in the source.</summary>
    public bool IncludeDrops { get; init; } = true;

    public static readonly RoleScriptOptions Default = new();
}

public sealed record RoleScriptResult(
    string Sql,
    IReadOnlyList<ObjectKey> Included,
    IReadOnlyList<SkippedObject> Skipped)
{
    public bool IsEmpty => Included.Count == 0;
}

/// <summary>
/// Database users and roles. <see cref="Generate"/> writes what has to exist before anything else
/// is deployed: new users, new roles, their owners and memberships. <see cref="GenerateDrops"/>
/// writes the removal of users and roles, which runs at the very end, after every permission that
/// mentions them is revoked and every schema they own is gone.
///
/// The login of a user is environment specific and is not compared. A new SQL user is created
/// WITHOUT LOGIN, the DBA maps it to a login later. A Windows user or group is only created when
/// the server knows a login of that name, and external users are left for a manual step.
/// </summary>
public static class RoleScriptGenerator
{
    public static readonly IReadOnlySet<ObjectKind> HandledKinds = new HashSet<ObjectKind>
    {
        ObjectKind.Role,
        ObjectKind.User,
    };

    /// <summary>Principals that every database has, so a grant or membership may always name them.</summary>
    internal static readonly IReadOnlySet<string> BuiltInPrincipals = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "public", "dbo", "guest",
    };

    /// <summary>New and changed users and roles.</summary>
    public static RoleScriptResult Generate(CompareResult result, RoleScriptOptions? options = null)
    {
        var included = new List<ObjectKey>();
        var skipped = new List<SkippedObject>();
        var sb = new StringBuilder(2048);

        var diffs = Relevant(result).Where(d => d.Kind is DiffKind.Added or DiffKind.Changed or DiffKind.Indeterminate).ToList();
        foreach (var diff in diffs.Where(d => d.Kind == DiffKind.Indeterminate))
            skipped.Add(new SkippedObject(diff.Key, "could not be compared because its definition is not readable"));

        var principals = Principals(result);

        // Users first: a role can be owned by a user, and users become role members.
        foreach (var diff in Ordered(diffs, ObjectKind.User))
        {
            var (type, schema) = UserDefinition(result.Source.Objects[diff.Key]);
            if (diff.Kind == DiffKind.Added)
            {
                if (CreateUser(diff.Key.Name, type, schema) is not { } create)
                {
                    skipped.Add(new SkippedObject(diff.Key,
                        $"an external user (type {type}) needs its identity provider. Create it by hand"));
                    continue;
                }
                sb.AppendLine(create);
            }
            else
            {
                var (targetType, targetSchema) = UserDefinition(result.Target.Objects[diff.Key]);
                if (!string.Equals(type, targetType, StringComparison.Ordinal))
                {
                    skipped.Add(new SkippedObject(diff.Key,
                        $"the user type changes ({targetType} to {type}), which ALTER USER cannot do. Recreate it by hand"));
                    continue;
                }
                if (string.Equals(schema, targetSchema, StringComparison.OrdinalIgnoreCase)) continue;
                sb.AppendLine($"ALTER USER {Id(diff.Key.Name)} WITH DEFAULT_SCHEMA = {Id(schema)};");
            }
            sb.AppendLine("GO");
            sb.AppendLine();
            included.Add(diff.Key);
        }

        // New roles before any membership, a role can be a member of another new role.
        var roles = Ordered(diffs, ObjectKind.Role).ToList();
        foreach (var diff in roles.Where(d => d.Kind == DiffKind.Added))
        {
            var owner = Owner(result.Source.Objects[diff.Key]);
            sb.AppendLine(owner is null || owner.Equals("dbo", StringComparison.OrdinalIgnoreCase)
                ? $"CREATE ROLE {Id(diff.Key.Name)};"
                : $"CREATE ROLE {Id(diff.Key.Name)} AUTHORIZATION {Id(owner)};");
        }
        if (roles.Any(d => d.Kind == DiffKind.Added))
        {
            sb.AppendLine("GO");
            sb.AppendLine();
        }

        foreach (var diff in roles)
        {
            var statements = new List<string>();
            var source = result.Source.Objects[diff.Key];
            var target = result.Target.Objects.GetValueOrDefault(diff.Key);

            if (target is not null && Owner(source) is { } owner
                && !string.Equals(owner, Owner(target), StringComparison.OrdinalIgnoreCase))
                statements.Add($"ALTER AUTHORIZATION ON ROLE::{Id(diff.Key.Name)} TO {Id(owner)};");

            var wanted = Members(source);
            var current = Members(target);
            foreach (var member in current.Where(m => !wanted.Contains(m)).Order(StringComparer.OrdinalIgnoreCase))
                statements.Add($"ALTER ROLE {Id(diff.Key.Name)} DROP MEMBER {Id(member)};");
            foreach (var member in wanted.Where(m => !current.Contains(m)).Order(StringComparer.OrdinalIgnoreCase))
            {
                if (principals.Contains(member))
                    statements.Add($"ALTER ROLE {Id(diff.Key.Name)} ADD MEMBER {Id(member)};");
                else
                    skipped.Add(new SkippedObject(diff.Key,
                        $"member {member} does not exist on the target and is not created by this script"));
            }

            if (statements.Count > 0)
            {
                foreach (var statement in statements) sb.AppendLine(statement);
                sb.AppendLine("GO");
                sb.AppendLine();
            }
            if (statements.Count > 0 || diff.Kind == DiffKind.Added) included.Add(diff.Key);
        }

        return new RoleScriptResult(sb.ToString(), included, skipped);
    }

    /// <summary>
    /// Removed roles and users. A role loses its members first, because DROP ROLE fails while it has
    /// any. Schemas and roles a principal owns are handed to dbo first, otherwise the drop fails.
    /// </summary>
    public static RoleScriptResult GenerateDrops(CompareResult result, RoleScriptOptions? options = null)
    {
        options ??= RoleScriptOptions.Default;
        var included = new List<ObjectKey>();
        var skipped = new List<SkippedObject>();
        var sb = new StringBuilder(1024);

        var removed = Relevant(result).Where(d => d.Kind == DiffKind.Removed).ToList();
        if (!options.IncludeDrops)
        {
            skipped.AddRange(removed.Select(d => new SkippedObject(d.Key, "drops are turned off, the principal stays on the target")));
            return new RoleScriptResult(string.Empty, included, skipped);
        }

        foreach (var diff in Ordered(removed, ObjectKind.Role).Concat(Ordered(removed, ObjectKind.User)))
        {
            var name = diff.Key.Name;
            sb.AppendLine($"IF DATABASE_PRINCIPAL_ID(N'{Literal(name)}') IS NOT NULL");
            sb.AppendLine("BEGIN");
            sb.AppendLine("    DECLARE @handOver nvarchar(max) = N'';");
            sb.AppendLine("    SELECT @handOver += N'ALTER AUTHORIZATION ON SCHEMA::' + QUOTENAME(s.name) + N' TO [dbo];'");
            sb.AppendLine($"    FROM sys.schemas AS s WHERE s.principal_id = DATABASE_PRINCIPAL_ID(N'{Literal(name)}');");
            sb.AppendLine("    SELECT @handOver += N'ALTER AUTHORIZATION ON ROLE::' + QUOTENAME(r.name) + N' TO [dbo];'");
            sb.AppendLine("    FROM sys.database_principals AS r");
            sb.AppendLine($"    WHERE r.type = 'R' AND r.owning_principal_id = DATABASE_PRINCIPAL_ID(N'{Literal(name)}');");
            if (diff.Key.Kind == ObjectKind.Role)
            {
                sb.AppendLine("    SELECT @handOver += N'ALTER ROLE ' + QUOTENAME(USER_NAME(m.role_principal_id)) + N' DROP MEMBER ' + QUOTENAME(USER_NAME(m.member_principal_id)) + N';'");
                sb.AppendLine($"    FROM sys.database_role_members AS m WHERE m.role_principal_id = DATABASE_PRINCIPAL_ID(N'{Literal(name)}');");
            }
            sb.AppendLine("    IF @handOver <> N'' EXEC sys.sp_executesql @handOver;");
            sb.AppendLine($"    DROP {(diff.Key.Kind == ObjectKind.Role ? "ROLE" : "USER")} {Id(name)};");
            sb.AppendLine("END");
            sb.AppendLine("GO");
            sb.AppendLine();
            included.Add(diff.Key);
        }

        return new RoleScriptResult(sb.ToString(), included, skipped);
    }

    /// <summary>
    /// Names a grant or membership may use: principals of the target that stay, principals this
    /// script creates and the built-in ones.
    /// </summary>
    internal static HashSet<string> Principals(CompareResult result)
    {
        var names = new HashSet<string>(BuiltInPrincipals, StringComparer.OrdinalIgnoreCase);
        var removed = result.Differences.Where(d => d.Kind == DiffKind.Removed).Select(d => d.Key)
            .ToHashSet(ObjectKeyComparer.CaseInsensitive);
        foreach (var key in result.Target.Objects.Keys)
            if (HandledKinds.Contains(key.Kind) && !removed.Contains(key)) names.Add(key.Name);
        foreach (var diff in result.Differences)
            if (diff.Kind == DiffKind.Added && HandledKinds.Contains(diff.Key.Kind)) names.Add(diff.Key.Name);
        return names;
    }

    private static IEnumerable<ObjectDiff> Relevant(CompareResult result) =>
        result.Differences.Where(d => HandledKinds.Contains(d.Key.Kind) && !ScriptParts.OnlyShared(d));

    private static IEnumerable<ObjectDiff> Ordered(IEnumerable<ObjectDiff> diffs, ObjectKind kind) =>
        diffs.Where(d => d.Key.Kind == kind && d.Kind != DiffKind.Indeterminate)
             .OrderBy(d => d.Key.Name, StringComparer.OrdinalIgnoreCase);

    private static string? CreateUser(string name, string type, string schema)
    {
        var defaultSchema = schema.Equals("dbo", StringComparison.OrdinalIgnoreCase)
            ? string.Empty : $" WITH DEFAULT_SCHEMA = {Id(schema)}";
        return type switch
        {
            "S" => $"CREATE USER {Id(name)} WITHOUT LOGIN{defaultSchema};",
            "U" or "G" =>
                $"IF SUSER_ID(N'{Literal(name)}') IS NOT NULL{Environment.NewLine}" +
                $"    CREATE USER {Id(name)} FOR LOGIN {Id(name)}{defaultSchema};",
            _ => null,
        };
    }

    /// <summary>Type and default schema from the <c>user|type=S|schema=dbo</c> definition.</summary>
    private static (string Type, string Schema) UserDefinition(ObjectSnapshot snapshot)
    {
        string type = "S", schema = "dbo";
        foreach (var field in snapshot.PartCanonical.GetValueOrDefault("definition", string.Empty).Split('|'))
        {
            if (field.StartsWith("type=", StringComparison.Ordinal)) type = field[5..];
            else if (field.StartsWith("schema=", StringComparison.Ordinal)) schema = field[7..];
        }
        return (type, schema);
    }

    private static string? Owner(ObjectSnapshot snapshot)
    {
        var owner = snapshot.PartCanonical.GetValueOrDefault("owner");
        return owner is null || !owner.StartsWith("owner|", StringComparison.Ordinal) || owner == "owner|-" ? null : owner[6..];
    }

    private static HashSet<string> Members(ObjectSnapshot? snapshot)
    {
        var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (snapshot is null) return members;
        foreach (var line in snapshot.PartCanonical.GetValueOrDefault("members", string.Empty).Split('\n'))
            if (line.StartsWith("member|", StringComparison.Ordinal)) members.Add(line[7..]);
        return members;
    }
}
