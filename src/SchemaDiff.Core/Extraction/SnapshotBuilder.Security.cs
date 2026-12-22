using System.Text;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Extraction;

// Roles, users, extended properties, permissions and the synthetic database object. Properties and
// permissions are not objects of their own. They are canonical parts of the object they belong to,
// so a new or changed MS_Description or GRANT makes that object Changed.
internal static partial class SnapshotBuilder
{
    /// <summary>
    /// Roles and users are top level objects like schemas. A role is compared by owner and members,
    /// a user by type and default schema. The login and SID of a user are environment specific and
    /// stay out of the comparison.
    /// </summary>
    private static void AddPrincipals(
        CatalogSet catalog, Dictionary<ObjectKey, ObjectSnapshot> objects,
        Dictionary<ObjectKey, string> extendedByHost, SnapshotOptions options)
    {
        var membersByRole = new Dictionary<int, List<string>>();
        foreach (var m in catalog.RoleMembers)
        {
            if (!membersByRole.TryGetValue(m.RolePrincipalId, out var list)) membersByRole[m.RolePrincipalId] = list = [];
            if (m.MemberName is not null) list.Add(m.MemberName);
        }

        foreach (var role in catalog.Roles)
        {
            var key = new ObjectKey(string.Empty, role.Name, ObjectKind.Role);
            var snapshot = new ObjectSnapshot { Key = key, Hash = UInt128.Zero };

            // The owner of a fixed role never changes, only its membership is compared.
            if (!role.IsFixed) SetPart(snapshot, "owner", $"owner|{role.Owner ?? "-"}");

            var members = membersByRole.GetValueOrDefault(role.PrincipalId) ?? [];
            members.Sort(StringComparer.OrdinalIgnoreCase);
            if (members.Count > 0)
                SetPart(snapshot, "members", string.Join('\n', members.Select(m => $"member|{m}")));

            if (options.KeepDisplayScripts)
            {
                var lines = new List<string>();
                if (!role.IsFixed)
                    lines.Add(role.Owner is { } owner && owner != "-"
                        ? $"CREATE ROLE [{role.Name}] AUTHORIZATION [{owner}];"
                        : $"CREATE ROLE [{role.Name}];");
                lines.AddRange(members.Select(m => $"ALTER ROLE [{role.Name}] ADD MEMBER [{m}];"));
                snapshot.DisplayScript = lines.Count > 0
                    ? string.Join('\n', lines)
                    : $"-- ROLE [{role.Name}] has no members";
            }

            // Principal level (class 4) extended properties belong to the role or user.
            SetPart(snapshot, "extendedProperties", extendedByHost.GetValueOrDefault(key, string.Empty));
            Finalize(snapshot);
            objects[key] = snapshot;
        }

        foreach (var user in catalog.Users)
        {
            var key = new ObjectKey(string.Empty, user.Name, ObjectKind.User);
            var snapshot = new ObjectSnapshot { Key = key, Hash = UInt128.Zero };
            SetPart(snapshot, "definition", $"user|type={user.Type}|schema={user.DefaultSchema ?? "dbo"}");
            if (options.KeepDisplayScripts) snapshot.DisplayScript = UserCreateScript(user);
            SetPart(snapshot, "extendedProperties", extendedByHost.GetValueOrDefault(key, string.Empty));
            Finalize(snapshot);
            objects[key] = snapshot;
        }
    }

    /// <summary>
    /// Readable CREATE USER. Windows and external principals (U, G, E, X) match by name. A SQL user (S)
    /// is created WITHOUT LOGIN because the login mapping is environment specific. The DBA maps it later.
    /// </summary>
    internal static string UserCreateScript(UserRow user)
    {
        var login = user.Type == "S" ? " WITHOUT LOGIN" : string.Empty;
        var schema = user.DefaultSchema is { Length: > 0 } s && !s.Equals("dbo", StringComparison.OrdinalIgnoreCase)
            ? $" WITH DEFAULT_SCHEMA=[{s}]" : string.Empty;
        return $"CREATE USER [{user.Name}]{login}{schema};";
    }

    /// <summary>
    /// The synthetic "(database)" object holds database level (class 0) extended properties and
    /// permissions and the scoped configurations. It exists on both sides, so a difference shows up
    /// as Changed and never as Added or Removed.
    /// </summary>
    private static ObjectSnapshot BuildDatabaseObject(
        CatalogSet catalog,
        Dictionary<ObjectKey, string> extendedByHost,
        Dictionary<ObjectKey, string> permissionsByHost,
        Dictionary<ObjectKey, List<string>> permissionScriptsByHost,
        SnapshotOptions options)
    {
        var snapshot = new ObjectSnapshot { Key = DatabaseKey, Hash = UInt128.Zero };
        SetPart(snapshot, "definition", "database");
        SetPart(snapshot, "extendedProperties", extendedByHost.GetValueOrDefault(DatabaseKey, string.Empty));
        SetPart(snapshot, "permissions", permissionsByHost.GetValueOrDefault(DatabaseKey, string.Empty));

        // Scoped configurations are one ALTER DATABASE SCOPED CONFIGURATION family, so they are a part
        // of the database object and not objects of their own.
        SetPart(snapshot, "scopedConfiguration", string.Join('\n', catalog.DatabaseScopedConfigurations
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .Select(c => $"dbconfig|{c.Name}|value={c.Value ?? "-"}|secondary={c.ValueForSecondary ?? "-"}")));

        if (options.KeepDisplayScripts)
            snapshot.DisplayScript = RenderDatabaseScript(
                permissionScriptsByHost.GetValueOrDefault(DatabaseKey), catalog.DatabaseScopedConfigurations);

        Finalize(snapshot);
        return snapshot;
    }

    private static string RenderDatabaseScript(
        List<string>? permissions, IReadOnlyList<DatabaseScopedConfigurationRow> scopedConfigurations)
    {
        var sb = new StringBuilder();
        if (permissions is { Count: > 0 })
        {
            sb.Append("-- Database level permissions\n");
            foreach (var line in permissions) sb.Append(line).Append('\n');
        }
        if (scopedConfigurations.Count > 0)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("-- Database scoped configuration\n");
            foreach (var c in scopedConfigurations.OrderBy(c => c.Name, StringComparer.Ordinal))
            {
                sb.Append($"ALTER DATABASE SCOPED CONFIGURATION SET {c.Name} = {c.Value ?? "PRIMARY"};\n");
                if (c.ValueForSecondary is not null && c.ValueForSecondary != c.Value)
                    sb.Append($"ALTER DATABASE SCOPED CONFIGURATION FOR SECONDARY SET {c.Name} = {c.ValueForSecondary};\n");
            }
        }
        return sb.Length == 0 ? "-- no database level permissions or settings" : sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Assigns every extended property to its host (the object for object, column, parameter and index
    /// properties, the schema, the principal or the database) and builds one sorted canonical text per host.
    /// A line looks like <c>ep|col:Name|MS_Description=text</c>. Ids of principals are environment
    /// specific, so a principal property whose host cannot be resolved by name is skipped.
    /// </summary>
    private static Dictionary<ObjectKey, string> BuildExtendedProperties(
        CatalogSet catalog,
        Dictionary<int, ObjectKey> keyById,
        Dictionary<long, string> columnNames,
        ObjectKeyComparer comparer)
    {
        var schemaNameById = catalog.Schemas.ToDictionary(s => s.SchemaId, s => s.Name);

        var parameterNames = new Dictionary<long, string>(catalog.Parameters.Count);
        foreach (var p in catalog.Parameters) parameterNames[Pair(p.ObjectId, p.ParameterId)] = p.Name;

        var indexNames = new Dictionary<long, string>();
        foreach (var i in catalog.Indexes)
            if (i.Name is not null) indexNames[Pair(i.ObjectId, i.IndexId)] = i.Name;
        foreach (var i in catalog.XmlIndexes) indexNames[Pair(i.ObjectId, i.IndexId)] = i.Name;
        foreach (var i in catalog.SpatialIndexes) indexNames[Pair(i.ObjectId, i.IndexId)] = i.Name;

        var principalKeys = new Dictionary<int, ObjectKey>();
        foreach (var r in catalog.Roles)
            principalKeys[r.PrincipalId] = new ObjectKey(string.Empty, r.Name, ObjectKind.Role);
        foreach (var u in catalog.Users)
            if (u.PrincipalId > 0) principalKeys[u.PrincipalId] = new ObjectKey(string.Empty, u.Name, ObjectKind.User);

        var linesByHost = new Dictionary<ObjectKey, List<string>>(comparer);
        foreach (var ep in catalog.ExtendedProperties)
        {
            ObjectKey host;
            string scope;

            switch (ep.Class)
            {
                case 0:
                    host = DatabaseKey;
                    scope = "database";
                    break;

                case 2:
                    if (!keyById.TryGetValue(ep.MajorId, out var module) || module.Kind == ObjectKind.Unknown) continue;
                    host = module;
                    scope = $"param:{parameterNames.GetValueOrDefault(Pair(ep.MajorId, ep.MinorId), $"#{ep.MinorId}")}";
                    break;

                case 3:
                    if (!schemaNameById.TryGetValue(ep.MajorId, out var schemaName)) continue;
                    host = new ObjectKey(schemaName, schemaName, ObjectKind.Schema);
                    scope = "schema";
                    break;

                case 4:
                    if (!principalKeys.TryGetValue(ep.MajorId, out var principal)) continue;
                    host = principal;
                    scope = "principal";
                    break;

                case 7:
                    if (!keyById.TryGetValue(ep.MajorId, out var indexHost) || indexHost.Kind == ObjectKind.Unknown) continue;
                    host = indexHost;
                    scope = $"index:{indexNames.GetValueOrDefault(Pair(ep.MajorId, ep.MinorId), $"#{ep.MinorId}")}";
                    break;

                default:
                    if (!keyById.TryGetValue(ep.MajorId, out var key) || key.Kind == ObjectKind.Unknown) continue;
                    host = key;
                    scope = ep.MinorId == 0
                        ? "obj"
                        : $"col:{columnNames.GetValueOrDefault(Pair(ep.MajorId, ep.MinorId), $"#{ep.MinorId}")}";
                    break;
            }

            if (!linesByHost.TryGetValue(host, out var list)) linesByHost[host] = list = [];
            list.Add($"ep|{scope}|{ep.Name}={ep.Value ?? string.Empty}");
        }

        return SortedByHost(linesByHost, comparer);
    }

    /// <summary>
    /// Assigns every permission to its host (object or column to the object, schema to the schema,
    /// database to the database object) and builds one sorted canonical text per host, for example
    /// <c>perm|obj|GRANT SELECT TO app_reader</c>. The grantee is kept by name. The equivalent T-SQL
    /// statements are collected in <paramref name="scriptsByHost"/> for display.
    /// </summary>
    private static Dictionary<ObjectKey, string> BuildPermissions(
        CatalogSet catalog,
        Dictionary<int, ObjectKey> keyById,
        Dictionary<long, string> columnNames,
        ObjectKeyComparer comparer,
        Dictionary<ObjectKey, List<string>> scriptsByHost)
    {
        var schemaNameById = catalog.Schemas.ToDictionary(s => s.SchemaId, s => s.Name);
        var linesByHost = new Dictionary<ObjectKey, List<string>>(comparer);

        foreach (var p in catalog.Permissions)
        {
            ObjectKey host;
            string scope;
            string onClause;

            if (p.Class == 0)
            {
                host = DatabaseKey;
                scope = "database";
                onClause = string.Empty;
            }
            else if (p.Class == 3)
            {
                if (!schemaNameById.TryGetValue(p.MajorId, out var schemaName)) continue;
                host = new ObjectKey(schemaName, schemaName, ObjectKind.Schema);
                scope = "schema";
                onClause = $" ON SCHEMA::{Bracket(schemaName)}";
            }
            else
            {
                if (!keyById.TryGetValue(p.MajorId, out var key) || key.Kind == ObjectKind.Unknown) continue;
                host = key;
                if (p.MinorId == 0)
                {
                    scope = "obj";
                    onClause = $" ON {Bracket(key.Schema)}.{Bracket(key.Name)}";
                }
                else
                {
                    var column = columnNames.GetValueOrDefault(Pair(p.MajorId, p.MinorId), $"#{p.MinorId}");
                    scope = $"col:{column}";
                    onClause = $" ON {Bracket(key.Schema)}.{Bracket(key.Name)}({Bracket(column)})";
                }
            }

            var grantee = p.Grantee ?? "?";
            if (!linesByHost.TryGetValue(host, out var list)) linesByHost[host] = list = [];
            list.Add($"perm|{scope}|{p.State} {p.PermissionName} TO {grantee}");

            if (!scriptsByHost.TryGetValue(host, out var scripts)) scriptsByHost[host] = scripts = [];
            scripts.Add(PermissionStatement(p.State, p.PermissionName, onClause, grantee));
        }

        foreach (var scripts in scriptsByHost.Values) scripts.Sort(StringComparer.Ordinal);
        return SortedByHost(linesByHost, comparer);
    }

    /// <summary>GRANT or DENY {permission}[ ON ...] TO [grantee][ WITH GRANT OPTION];</summary>
    private static string PermissionStatement(string state, string permission, string onClause, string grantee)
    {
        var withGrant = state == "GRANT_WITH_GRANT_OPTION";
        var verb = withGrant ? "GRANT" : state;
        var suffix = withGrant ? " WITH GRANT OPTION" : string.Empty;
        return $"{verb} {permission}{onClause} TO {Bracket(grantee)}{suffix};";
    }

    private static string Bracket(string name) => $"[{name.Replace("]", "]]")}]";

    private static Dictionary<ObjectKey, string> SortedByHost(
        Dictionary<ObjectKey, List<string>> linesByHost, ObjectKeyComparer comparer)
    {
        var result = new Dictionary<ObjectKey, string>(comparer);
        foreach (var (host, lines) in linesByHost)
        {
            lines.Sort(StringComparer.Ordinal);
            result[host] = string.Join('\n', lines);
        }
        return result;
    }
}
