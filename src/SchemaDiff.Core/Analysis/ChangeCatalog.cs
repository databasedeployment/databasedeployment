using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Analysis;

/// <summary>Top level groups of the SSDT result tree.</summary>
public enum ChangeAction { Add, Change, Delete }

/// <summary>
/// A single item inside an object. <paramref name="Category"/> is the folder in the tree
/// ("Columns", "Indexes", "Primary Key" and so on), <paramref name="ItemType"/> the kind of item.
/// Both use the SSDT wording.
/// </summary>
public sealed record ChildChange(
    ChangeAction Action,
    string Category,
    string ItemType,
    string Name,
    string QualifiedName,
    string? Detail);

/// <summary>
/// One changed object with its sub-changes. The risk fields come from the deployment risk analysis.
/// When no risk is supplied for a table they keep their safe defaults and <see cref="TargetRowCount"/>
/// falls back to the row count of the target snapshot.
/// </summary>
public sealed record ObjectChange(
    ChangeAction Action,
    string ObjectType,
    string Schema,
    string Name,
    IReadOnlyList<ChildChange> Children,
    DeploymentRisk Risk,
    long? TargetRowCount,
    bool WillBlock,
    bool ConditionalOnly,
    bool Indeterminate,
    string? Note);

/// <summary>
/// Turns a comparison result into the tree SSDT shows: grouped by action (Add, Change, Delete) and
/// object type, with the sub-changes of every object. The web drill-down and the reports read it.
///
/// Added and removed objects can be expanded as well. Clicking a table that will be dropped shows its
/// columns, primary key and indexes, which answers "what do I lose?".
/// </summary>
public static class ChangeCatalog
{
    /// <param name="result">The comparison to describe.</param>
    /// <param name="risks">
    /// Deployment risks per table, usually from the risk analysis. Optional, so the tree can be built
    /// before or without that analysis.
    /// </param>
    public static IReadOnlyList<ObjectChange> Build(CompareResult result, IEnumerable<TableRisk>? risks = null)
    {
        // The source snapshot's own key comparer is used, so a case-sensitive comparison where
        // [T_CASE] and [t_case] are two objects does not collide here.
        var risksByKey = new Dictionary<ObjectKey, TableRisk>(result.Source.Objects.Comparer);
        foreach (var risk in risks ?? []) risksByKey[risk.Table] = risk;

        // In case-insensitive mode a line whose name only differs in casing (UCIDX_...holder... and
        // ...Holder...) is not a change. Only real field differences become children.
        var caseSensitiveNames = result.Source.CaseSensitiveNames;

        var changes = new List<ObjectChange>(result.Differences.Count);
        foreach (var diff in result.Differences)
        {
            result.Source.Objects.TryGetValue(diff.Key, out var source);
            result.Target.Objects.TryGetValue(diff.Key, out var target);
            risksByKey.TryGetValue(diff.Key, out var risk);

            var (action, indeterminate, note) = diff.Kind switch
            {
                DiffKind.Added => (ChangeAction.Add, false, (string?)null),
                DiffKind.Removed => (ChangeAction.Delete, false, null),
                DiffKind.Indeterminate => (ChangeAction.Change, true,
                    diff.ChangedParts.Count > 0 ? diff.ChangedParts[0] : "could not be compared"),
                _ => (ChangeAction.Change, false, null),
            };

            var children = (action, indeterminate) switch
            {
                (ChangeAction.Add, _) => Enumerate(diff.Key, source, ChangeAction.Add),
                (ChangeAction.Delete, _) => Enumerate(diff.Key, target, ChangeAction.Delete),
                (_, false) => BuildChildren(diff, source, target, caseSensitiveNames),
                _ => [],
            };

            changes.Add(new ObjectChange(
                action,
                ObjectKindLabels.Display(diff.Key.Kind),
                diff.Key.Schema,
                diff.Key.Name,
                children,
                risk?.Risk ?? DeploymentRisk.Safe,
                risk?.TargetRowCount ?? target?.RowCount,
                risk?.WillBlock ?? false,
                risk?.ConditionalOnly ?? false,
                indeterminate,
                note));
        }

        return changes;
    }

    /// <summary>Parts made of "kind|name|field=value" lines, compared line by line.</summary>
    private static readonly string[] LineParts =
        ["indexes", "statistics", "xmlIndexes", "spatialIndexes", "fullText", "checks", "foreignKeys"];

    // Contents of an added or removed object

    private static IReadOnlyList<ChildChange> Enumerate(ObjectKey key, ObjectSnapshot? snapshot, ChangeAction action)
    {
        var children = new List<ChildChange>();
        if (snapshot is null) return children;

        foreach (var column in snapshot.Columns ?? [])
        {
            children.Add(new ChildChange(action, "Columns", "Column", column.Name,
                $"{key.Schema}.{key.Name}.{column.Name}", ColumnSummary(column)));

            // The DEFAULT of a column shows up in its own folder, like the Constraints folder in SSMS.
            if (column.DefaultDefinition is not null)
                children.Add(new ChildChange(action, "Default Constraints", "Default Constraint",
                    column.DefaultName ?? "(default)", $"{key.Schema}.{column.DefaultName ?? column.Name}",
                    $"DEFAULT {column.DefaultDefinition}"));
        }

        foreach (var part in LineParts)
        {
            foreach (var (name, line) in LinesByName(snapshot.PartCanonical.GetValueOrDefault(part)))
            {
                var (category, itemType) = Classify(part, line);
                children.Add(new ChildChange(action, category, itemType, name, $"{key.Schema}.{name}", Summarize(line)));
            }
        }

        if (snapshot.PartCanonical.ContainsKey("body"))
            children.Add(new ChildChange(action, "Properties", "Body", "definition", $"{key.Schema}.{key.Name}", null));

        if (snapshot.PartCanonical.ContainsKey("temporal"))
            children.Add(new ChildChange(action, "Properties", "System Versioning", "temporal",
                $"{key.Schema}.{key.Name}", "SYSTEM_VERSIONING = ON"));

        foreach (var (id, value) in ExtendedMap(snapshot.PartCanonical.GetValueOrDefault("extendedProperties")))
        {
            var (scope, name) = SplitPropertyId(id);
            children.Add(new ChildChange(action, "Extended Properties", "Extended Property", name,
                $"{key.Schema}.{key.Name} · {scope}", TrimValue(value)));
        }

        foreach (var (_, entry) in PermissionMap(snapshot.PartCanonical.GetValueOrDefault("permissions")))
            children.Add(new ChildChange(action, "Permissions", "Permission", entry.Display,
                $"{key.Schema}.{key.Name} · {entry.Scope}", null));

        foreach (var member in MemberList(snapshot.PartCanonical.GetValueOrDefault("members")))
            children.Add(new ChildChange(action, "Membership", "Member", member, $"{key.Name}\\{member}", null));

        return children;
    }

    // Differences of a changed object

    private static IReadOnlyList<ChildChange> BuildChildren(
        ObjectDiff diff, ObjectSnapshot? source, ObjectSnapshot? target, bool caseSensitiveNames)
    {
        var children = new List<ChildChange>();
        if (source is null || target is null) return children;

        var key = diff.Key;
        var qualified = $"{key.Schema}.{key.Name}";

        foreach (var part in diff.ChangedParts)
        {
            switch (part)
            {
                case "columns":
                    children.AddRange(CompareColumns(key, source.Columns, target.Columns));
                    break;

                case "indexes" or "statistics" or "xmlIndexes" or "spatialIndexes" or "fullText"
                    or "checks" or "foreignKeys" or "scopedConfiguration":
                    children.AddRange(CompareLines(key, source, target, part, caseSensitiveNames));
                    break;

                case "body":
                    children.Add(new ChildChange(ChangeAction.Change, "Properties", "Body", "definition",
                        qualified, "body text changed"));
                    break;

                case "setOptions":
                    children.Add(new ChildChange(ChangeAction.Change, "Properties", "Set Options",
                        "ANSI_NULLS and QUOTED_IDENTIFIER", qualified, null));
                    break;

                case "placement":
                    children.Add(new ChildChange(ChangeAction.Change, "Storage", "Placement",
                        "filegroup or partition scheme", qualified,
                        $"{target.PartCanonical.GetValueOrDefault("placement", "-")} → " +
                        $"{source.PartCanonical.GetValueOrDefault("placement", "-")}"));
                    break;

                case "temporal":
                    children.Add(new ChildChange(ChangeAction.Change, "Properties", "System Versioning",
                        "temporal setting", qualified,
                        DescribeTemporalChange(source.PartCanonical.GetValueOrDefault("temporal"),
                                               target.PartCanonical.GetValueOrDefault("temporal"))));
                    break;

                case "attributes":
                    children.Add(new ChildChange(ChangeAction.Change, "Properties", "State",
                        "enabled or disabled", qualified, null));
                    break;

                case "content":
                    children.Add(new ChildChange(ChangeAction.Change, "Properties", "Schema Content",
                        "XSD content", qualified, "content changed"));
                    break;

                case "extendedProperties":
                    children.AddRange(CompareExtendedProperties(key, source, target));
                    break;

                case "permissions":
                    children.AddRange(ComparePermissions(key, source, target));
                    break;

                case "members":
                    children.AddRange(CompareMembers(key, source, target));
                    break;

                case "owner":
                    children.Add(new ChildChange(ChangeAction.Change, "Properties", "Owner", "owner", key.Name,
                        $"{OwnerOf(target)} → {OwnerOf(source)}"));
                    break;

                case "name":
                    // Only the casing of the name differs (case-sensitive names). Show target and source spelling.
                    children.Add(new ChildChange(ChangeAction.Change, "Properties", "Name", "name casing",
                        qualified, $"{target.Key.Name} → {source.Key.Name}"));
                    break;

                default:
                    children.Add(new ChildChange(ChangeAction.Change, "Properties", part, part, qualified, null));
                    break;
            }
        }

        return children;
    }

    private static string ColumnSummary(ColumnInfo column) =>
        $"{column.TypeDisplay} {(column.IsNullable ? "NULL" : "NOT NULL")}";

    private static IEnumerable<ChildChange> CompareColumns(
        ObjectKey key, IReadOnlyList<ColumnInfo>? source, IReadOnlyList<ColumnInfo>? target)
    {
        if (source is null || target is null) yield break;

        var targetByName = target.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var sourceByName = source.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var column in source)
        {
            var qualified = $"{key.Schema}.{key.Name}.{column.Name}";

            if (!targetByName.TryGetValue(column.Name, out var existing))
            {
                yield return new ChildChange(ChangeAction.Add, "Columns", "Column", column.Name, qualified, ColumnSummary(column));
                continue;
            }

            if (DescribeColumnChange(existing, column) is { } detail)
                yield return new ChildChange(ChangeAction.Change, "Columns", "Column", column.Name, qualified, detail);

            // The DEFAULT is not folded into the column line. Like CHECK, FK and PK it is its own item,
            // so a default that exists only on the target shows up as a Delete.
            if (CompareColumnDefault(key, existing, column) is { } defaultChange)
                yield return defaultChange;
        }

        foreach (var column in target)
        {
            if (!sourceByName.ContainsKey(column.Name))
                yield return new ChildChange(ChangeAction.Delete, "Columns", "Column", column.Name,
                    $"{key.Schema}.{key.Name}.{column.Name}", ColumnSummary(column));
        }
    }

    /// <summary>
    /// The DEFAULT difference of a column that exists on both sides, as one item in "Default Constraints",
    /// or null. A difference in the name alone is ignored on purpose: generated names differ between
    /// environments and the hash already decided whether the definition changed.
    /// </summary>
    /// <param name="target">The column as it is on the target now.</param>
    /// <param name="source">The column as it should be.</param>
    private static ChildChange? CompareColumnDefault(ObjectKey key, ColumnInfo target, ColumnInfo source)
    {
        var inSource = source.DefaultDefinition is not null;
        var inTarget = target.DefaultDefinition is not null;
        if (!inSource && !inTarget) return null;

        var name = (inSource ? source.DefaultName : target.DefaultName) ?? "(default)";
        var qualified = $"{key.Schema}.{name}";

        if (inSource && !inTarget)
            return new ChildChange(ChangeAction.Add, "Default Constraints", "Default Constraint",
                name, qualified, $"DEFAULT {source.DefaultDefinition}");

        if (!inSource)
            return new ChildChange(ChangeAction.Delete, "Default Constraints", "Default Constraint",
                name, qualified, $"DEFAULT {target.DefaultDefinition}");

        return string.Equals(target.DefaultDefinition, source.DefaultDefinition, StringComparison.Ordinal)
            ? null
            : new ChildChange(ChangeAction.Change, "Default Constraints", "Default Constraint",
                name, qualified, $"DEFAULT {target.DefaultDefinition} → {source.DefaultDefinition}");
    }

    /// <param name="target">The column as it is on the target now.</param>
    /// <param name="source">The column as it should be.</param>
    private static string? DescribeColumnChange(ColumnInfo target, ColumnInfo source)
    {
        var parts = new List<string>();

        if (!string.Equals(target.TypeDisplay, source.TypeDisplay, StringComparison.OrdinalIgnoreCase))
            parts.Add($"{target.TypeDisplay} → {source.TypeDisplay}");

        if (target.IsNullable != source.IsNullable)
            parts.Add(target.IsNullable ? "NULL → NOT NULL" : "NOT NULL → NULL");

        if (target.IsIdentity != source.IsIdentity)
            parts.Add(source.IsIdentity ? "IDENTITY added" : "IDENTITY removed");

        if (target.IsComputed != source.IsComputed)
            parts.Add(source.IsComputed ? "becomes computed" : "no longer computed");

        // Storage attributes change the canonical text, so they have to be named here as well.
        // Otherwise the table shows as changed without any line telling why.
        foreach (var (name, from, to) in new[]
                 {
                     ("SPARSE", target.IsSparse, source.IsSparse),
                     ("FILESTREAM", target.IsFileStream, source.IsFileStream),
                     ("ROWGUIDCOL", target.IsRowGuidCol, source.IsRowGuidCol),
                     ("COLUMN_SET", target.IsColumnSet, source.IsColumnSet),
                 })
        {
            if (from != to) parts.Add(to ? $"{name} added" : $"{name} removed");
        }

        if (!string.Equals(target.Collation, source.Collation, StringComparison.OrdinalIgnoreCase))
            parts.Add($"collation {target.Collation ?? "-"} → {source.Collation ?? "-"}");

        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    private static IEnumerable<ChildChange> CompareLines(
        ObjectKey key, ObjectSnapshot source, ObjectSnapshot target, string part, bool caseSensitiveNames)
    {
        var sourceLines = LinesByName(source.PartCanonical.GetValueOrDefault(part));
        var targetLines = LinesByName(target.PartCanonical.GetValueOrDefault(part));

        foreach (var (name, line) in sourceLines)
        {
            var (category, itemType) = Classify(part, line);
            var qualified = $"{key.Schema}.{name}";

            if (!targetLines.TryGetValue(name, out var existing))
            {
                yield return new ChildChange(ChangeAction.Add, category, itemType, name, qualified, Summarize(line));
                continue;
            }

            // Lines are matched by name, case-insensitively. Without case-sensitive names a difference in
            // the casing of the name alone is not a change, only the fields after the name count.
            var detail = DescribeLineChange(existing, line);
            var changed = caseSensitiveNames
                ? !string.Equals(existing, line, StringComparison.Ordinal)
                : detail is not null;
            if (changed)
                yield return new ChildChange(ChangeAction.Change, category, itemType, name, qualified, detail);
        }

        foreach (var (name, line) in targetLines)
        {
            if (sourceLines.ContainsKey(name)) continue;
            var (category, itemType) = Classify(part, line);
            yield return new ChildChange(ChangeAction.Delete, category, itemType, name, $"{key.Schema}.{name}", Summarize(line));
        }
    }

    private static string DescribeTemporalChange(string? source, string? target)
    {
        var on = !string.IsNullOrEmpty(source);
        var was = !string.IsNullOrEmpty(target);
        if (on && !was) return "SYSTEM_VERSIONING turned on";
        if (!on && was) return "SYSTEM_VERSIONING turned off";
        return "history table or PERIOD columns change";
    }

    /// <summary>
    /// Extended properties are matched by scope and name. SSDT shows them in an "Extended Properties"
    /// folder under their host object.
    /// </summary>
    private static IEnumerable<ChildChange> CompareExtendedProperties(ObjectKey key, ObjectSnapshot source, ObjectSnapshot target)
    {
        var inSource = ExtendedMap(source.PartCanonical.GetValueOrDefault("extendedProperties"));
        var inTarget = ExtendedMap(target.PartCanonical.GetValueOrDefault("extendedProperties"));

        foreach (var (id, value) in inSource)
        {
            var (scope, name) = SplitPropertyId(id);
            var qualified = $"{key.Schema}.{key.Name} · {scope}";

            if (!inTarget.TryGetValue(id, out var existing))
                yield return new ChildChange(ChangeAction.Add, "Extended Properties", "Extended Property",
                    name, qualified, TrimValue(value));
            else if (!string.Equals(existing, value, StringComparison.Ordinal))
                yield return new ChildChange(ChangeAction.Change, "Extended Properties", "Extended Property",
                    name, qualified, $"{TrimValue(existing)} → {TrimValue(value)}");
        }

        foreach (var (id, value) in inTarget)
        {
            if (inSource.ContainsKey(id)) continue;
            var (scope, name) = SplitPropertyId(id);
            yield return new ChildChange(ChangeAction.Delete, "Extended Properties", "Extended Property",
                name, $"{key.Schema}.{key.Name} · {scope}", TrimValue(value));
        }
    }

    /// <summary>Indexes "ep|scope|name=value" lines as "scope|name" to the value.</summary>
    private static Dictionary<string, string> ExtendedMap(string? canonical)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(canonical)) return map;

        foreach (var line in canonical.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split('|', 3);
            if (fields.Length < 3) continue;
            var equals = fields[2].IndexOf('=');
            var name = equals >= 0 ? fields[2][..equals] : fields[2];
            var value = equals >= 0 ? fields[2][(equals + 1)..] : string.Empty;
            map[$"{fields[1]}|{name}"] = value;
        }
        return map;
    }

    private static (string Scope, string Name) SplitPropertyId(string id)
    {
        var bar = id.IndexOf('|');
        return bar >= 0 ? (id[..bar], id[(bar + 1)..]) : (string.Empty, id);
    }

    private static string TrimValue(string value) => value.Length > 80 ? value[..77] + "..." : value;

    /// <summary>
    /// A permission either exists or not, there is no "changed" permission. Differences are reported
    /// as Add or Delete in a "Permissions" folder under the host object, like SSDT does.
    /// </summary>
    private static IEnumerable<ChildChange> ComparePermissions(ObjectKey key, ObjectSnapshot source, ObjectSnapshot target)
    {
        var inSource = PermissionMap(source.PartCanonical.GetValueOrDefault("permissions"));
        var inTarget = PermissionMap(target.PartCanonical.GetValueOrDefault("permissions"));
        var host = key.Kind == ObjectKind.Schema ? key.Name : $"{key.Schema}.{key.Name}";

        foreach (var (id, entry) in inSource)
            if (!inTarget.ContainsKey(id))
                yield return new ChildChange(ChangeAction.Add, "Permissions", "Permission",
                    entry.Display, $"{host} · {entry.Scope}", null);

        foreach (var (id, entry) in inTarget)
            if (!inSource.ContainsKey(id))
                yield return new ChildChange(ChangeAction.Delete, "Permissions", "Permission",
                    entry.Display, $"{host} · {entry.Scope}", null);
    }

    /// <summary>Indexes "perm|scope|statement" lines by "scope|statement".</summary>
    private static Dictionary<string, (string Scope, string Display)> PermissionMap(string? canonical)
    {
        var map = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(canonical)) return map;

        foreach (var line in canonical.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split('|', 3);
            if (fields.Length < 3) continue;
            var scope = fields[1];
            // A column permission names its column, for an object or schema the statement is enough.
            var display = scope.StartsWith("col:", StringComparison.Ordinal) ? $"{fields[2]} ({scope})" : fields[2];
            map[$"{scope}|{fields[2]}"] = (scope, display);
        }
        return map;
    }

    private static IEnumerable<ChildChange> CompareMembers(ObjectKey key, ObjectSnapshot source, ObjectSnapshot target)
    {
        var inSource = new HashSet<string>(MemberList(source.PartCanonical.GetValueOrDefault("members")), StringComparer.OrdinalIgnoreCase);
        var inTarget = new HashSet<string>(MemberList(target.PartCanonical.GetValueOrDefault("members")), StringComparer.OrdinalIgnoreCase);

        foreach (var member in inSource.Where(m => !inTarget.Contains(m)).Order(StringComparer.OrdinalIgnoreCase))
            yield return new ChildChange(ChangeAction.Add, "Membership", "Member", member, $"{key.Name}\\{member}", null);

        foreach (var member in inTarget.Where(m => !inSource.Contains(m)).Order(StringComparer.OrdinalIgnoreCase))
            yield return new ChildChange(ChangeAction.Delete, "Membership", "Member", member, $"{key.Name}\\{member}", null);
    }

    private static IEnumerable<string> MemberList(string? canonical)
    {
        if (string.IsNullOrEmpty(canonical)) yield break;
        foreach (var line in canonical.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split('|', 2);
            if (fields.Length == 2) yield return fields[1];
        }
    }

    private static string OwnerOf(ObjectSnapshot snapshot)
    {
        var owner = snapshot.PartCanonical.GetValueOrDefault("owner");
        return owner is null ? "-" : owner.Split('|', 2) is [_, var name] ? name : owner;
    }

    /// <summary>
    /// Folder and item type of a line. The pk and uq flags of an index line decide between
    /// "Primary Key", "Unique Constraints" and "Indexes", the same folders SSDT shows.
    /// </summary>
    private static (string Category, string ItemType) Classify(string part, string line) => part switch
    {
        "checks" => ("Check Constraints", "Check Constraint"),
        "statistics" => ("Statistics", "Statistics"),
        "scopedConfiguration" => ("Database Settings", "Scoped Configuration"),
        "fullText" => ("Full-Text", "Full-Text Index"),
        "xmlIndexes" => ("XML Indexes", "XML Index"),
        "spatialIndexes" => ("Spatial Indexes", "Spatial Index"),
        "foreignKeys" => ("Foreign Keys", "Foreign Key"),
        "indexes" when line.Contains("|pk=1", StringComparison.Ordinal) => ("Primary Key", "Primary Key"),
        "indexes" when line.Contains("|uq=1", StringComparison.Ordinal) => ("Unique Constraints", "Unique Constraint"),
        "indexes" => ("Indexes", "Index"),
        _ => ("Properties", part),
    };

    /// <summary>Canonical lines look like "kind|name|field=value|...". They are indexed by name.</summary>
    private static Dictionary<string, string> LinesByName(string? canonical)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(canonical)) return result;

        foreach (var line in canonical.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split('|');
            if (fields.Length < 2) continue;
            result.TryAdd(fields[1], line);
        }
        return result;
    }

    /// <summary>Names the fields that changed. The full text is in the diff below the tree anyway.</summary>
    private static string? DescribeLineChange(string target, string source)
    {
        var changed = new List<string>();
        var targetFields = FieldMap(target);
        var sourceFields = FieldMap(source);

        foreach (var (name, value) in sourceFields)
            if (!targetFields.TryGetValue(name, out var other) || !string.Equals(other, value, StringComparison.Ordinal))
                changed.Add(name);

        foreach (var (name, _) in targetFields)
            if (!sourceFields.ContainsKey(name)) changed.Add(name);

        return changed.Count == 0 ? null : string.Join(", ", changed.Distinct()) + " changed";
    }

    private static Dictionary<string, string> FieldMap(string line)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var fields = line.Split('|');
        for (var i = 2; i < fields.Length; i++)
        {
            var equals = fields[i].IndexOf('=');
            if (equals > 0) map[fields[i][..equals]] = fields[i][(equals + 1)..];
            else map[$"field{i}"] = fields[i];
        }
        return map;
    }

    private static string? Summarize(string line)
    {
        var fields = line.Split('|');
        if (fields.Length < 3) return null;

        var keys = fields.FirstOrDefault(f => f.StartsWith("keys=", StringComparison.Ordinal));
        if (keys is not null && keys.Length > 5) return keys[5..];

        var cols = fields.FirstOrDefault(f => f.StartsWith("cols=", StringComparison.Ordinal));
        return cols is not null ? cols[5..] : fields[2];
    }
}
