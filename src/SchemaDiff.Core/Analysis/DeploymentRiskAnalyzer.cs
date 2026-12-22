using System.Globalization;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Analysis;

/// <summary>
/// Classifies every changed table by what the deployment will do to it, before the deployment runs.
/// A change that only fails on a table with rows is harmless on an empty table and a stop on a
/// full one, so the row count of the target is part of the answer.
///
/// Covered: column add, drop, type, nullability, identity, computed, collation and default
/// changes, a change of column order, and constraints that fail on existing rows (PRIMARY KEY,
/// UNIQUE, CHECK and FOREIGN KEY). A long running in-place ALTER on a large table gets its own
/// warning, and a removed schema that still holds objects is reported because DROP SCHEMA stops there.
///
/// Rule: whatever is uncertain rounds to the riskier side. An unknown row count counts as "has
/// rows", and a type change that is not a known widening counts as data loss. A false "risky"
/// costs a look, a false "safe" costs data.
/// </summary>
public static class DeploymentRiskAnalyzer
{
    /// <summary>Above this row count even an in-place ALTER holds locks for long and grows the log.</summary>
    public const long HeavyRewriteRows = 1_000_000;

    /// <summary>Name used in findings that are about the whole table.</summary>
    public const string WholeTable = "(table)";

    public static IReadOnlyList<TableRisk> Analyze(CompareResult result) => Analyze(result, rowCounts: null);

    /// <param name="rowCounts">
    /// Fresh row counts of the target, read right before the deployment with <see cref="RowCountReader"/>.
    /// They win over the counts in the snapshot, which may be hours old. A table missing from the
    /// dictionary keeps the count of its snapshot.
    /// </param>
    public static IReadOnlyList<TableRisk> Analyze(CompareResult result, IReadOnlyDictionary<ObjectKey, long>? rowCounts)
    {
        var risks = new List<TableRisk>();

        // A difference the user chose to ignore (column order, collation) is not brought back as a
        // risk. One side asking for it is enough.
        var ignoreOrder = result.Source.IgnoredColumnOrder || result.Target.IgnoredColumnOrder;
        var ignoreCollation = result.Source.IgnoredCollation || result.Target.IgnoredCollation;

        long? Rows(ObjectKey key, ObjectSnapshot target) =>
            rowCounts is not null && rowCounts.TryGetValue(key, out var fresh) ? fresh : target.RowCount;

        foreach (var diff in result.Differences)
        {
            if (diff.Key.Kind != ObjectKind.Table) continue;

            switch (diff.Kind)
            {
                case DiffKind.Added:
                {
                    var source = result.Source.Objects[diff.Key];
                    risks.Add(new TableRisk(diff.Key, DeploymentRisk.Safe, 0,
                    [
                        new RiskFinding(WholeTable, DeploymentRisk.Safe,
                            $"New table is created ({source.Columns?.Count ?? 0} columns), nothing exists on the target yet"),
                    ]));
                    break;
                }

                case DiffKind.Removed:
                {
                    var target = result.Target.Objects[diff.Key];
                    var rows = Rows(diff.Key, target);
                    risks.Add(new TableRisk(diff.Key, DeploymentRisk.DataLoss, rows,
                    [
                        new RiskFinding(WholeTable, DeploymentRisk.DataLoss,
                            rows is > 0 ? Invariant($"Table is dropped, its {rows:N0} {(rows == 1 ? "row is" : "rows are")} lost") : "Table is dropped"),
                    ]));
                    break;
                }

                case DiffKind.Changed:
                {
                    var source = result.Source.Objects[diff.Key];
                    var target = result.Target.Objects[diff.Key];
                    var rows = Rows(diff.Key, target);

                    var findings = CompareColumns(source.Columns, target.Columns, ignoreOrder, ignoreCollation);
                    findings.AddRange(CompareConstraints(source, target));

                    if (rows is long count && count >= HeavyRewriteRows && findings.Any(f => f.Risk == DeploymentRisk.InPlace))
                    {
                        findings.Add(new RiskFinding("(performance)", DeploymentRisk.InPlace,
                            Invariant($"About {count:N0} rows. The ALTER locks the table, can take long and grows the log")));
                    }

                    // A changed table without a risky finding still shows up. Leaving it out would
                    // suggest that the report did not look at it.
                    if (findings.Count == 0)
                    {
                        var parts = string.Join(", ", diff.ChangedParts);
                        findings.Add(new RiskFinding("(structure)", DeploymentRisk.Safe,
                            diff.ChangedParts.Contains("indexes")
                                ? $"Changed parts: {parts}. Data stays, index builds take time on a large table"
                                : $"Changed parts: {parts}. No column level risk found"));
                    }

                    risks.Add(new TableRisk(diff.Key, findings.Max(f => f.Risk), rows, findings));
                    break;
                }

                case DiffKind.Indeterminate:
                {
                    // Nothing can be said about a table that could not be read, so it counts as risky.
                    var target = result.Target.Objects.GetValueOrDefault(diff.Key);
                    var rows = target is null ? null : Rows(diff.Key, target);
                    risks.Add(new TableRisk(diff.Key, DeploymentRisk.BlockedIfNotEmpty, rows,
                    [
                        new RiskFinding(WholeTable, DeploymentRisk.BlockedIfNotEmpty,
                            "Could not be compared because a part of its definition is not readable. Review it by hand",
                            Conditional: true),
                    ]));
                    break;
                }
            }
        }

        risks.AddRange(RemovedSchemas(result));

        // Real stops first, then tables with rows or an unknown count, then the empty ones.
        return risks
            .OrderByDescending(r => r.WillBlock)
            .ThenByDescending(r => r.TargetRowCount is null or > 0)
            .ThenByDescending(r => r.Risk)
            .ThenByDescending(r => r.TargetRowCount ?? 0)
            .ThenBy(r => r.Table.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Table.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// DROP SCHEMA only works on an empty schema. A removed schema that still holds objects on the
    /// target stops the deployment unless every one of them is dropped first, so it is reported.
    /// The row count of such a finding is the number of objects in the schema.
    /// </summary>
    private static IEnumerable<TableRisk> RemovedSchemas(CompareResult result)
    {
        foreach (var diff in result.Differences)
        {
            if (diff.Key.Kind != ObjectKind.Schema || diff.Kind != DiffKind.Removed) continue;

            var contained = result.Target.Objects.Values.Count(o =>
                o.Key.Kind != ObjectKind.Schema &&
                string.Equals(o.Key.Schema, diff.Key.Name, StringComparison.OrdinalIgnoreCase));
            if (contained == 0) continue;

            yield return new TableRisk(diff.Key, DeploymentRisk.BlockedIfNotEmpty, contained,
            [
                new RiskFinding("(schema)", DeploymentRisk.BlockedIfNotEmpty,
                    $"DROP SCHEMA [{diff.Key.Name}] needs an empty schema. It holds {contained} {(contained == 1 ? "object" : "objects")}, the " +
                    "deployment stops here unless all of them are dropped before it",
                    Conditional: true),
            ]);
        }
    }

    private static List<RiskFinding> CompareColumns(
        IReadOnlyList<ColumnInfo>? source, IReadOnlyList<ColumnInfo>? target, bool ignoreOrder, bool ignoreCollation)
    {
        var findings = new List<RiskFinding>();
        if (source is null || target is null) return findings;

        var sourceByName = source.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var targetByName = target.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var column in source)
        {
            if (targetByName.TryGetValue(column.Name, out var existing))
            {
                findings.AddRange(CompareColumn(column, existing, ignoreCollation));
                continue;
            }

            if (column.IsComputed || column.IsNullable || column.IsIdentity || column.DefaultDefinition is not null)
                findings.Add(new RiskFinding(column.Name, DeploymentRisk.Safe, $"Column is added ({column.TypeDisplay})"));
            else
                findings.Add(new RiskFinding(column.Name, DeploymentRisk.BlockedIfNotEmpty,
                    $"NOT NULL column without a default is added ({column.TypeDisplay}), this fails on a table with rows"));
        }

        foreach (var column in target)
        {
            if (!sourceByName.ContainsKey(column.Name))
                findings.Add(new RiskFinding(column.Name, DeploymentRisk.DataLoss,
                    $"Column is dropped ({column.TypeDisplay}), its data is lost"));
        }

        // A changed column order is not applied by ALTER, the columns stay where they are on the
        // target. SSDT would rebuild the table. The user is told, unless the order is ignored.
        if (!ignoreOrder)
        {
            var commonInSource = source.Where(c => targetByName.ContainsKey(c.Name)).Select(c => c.Name);
            var commonInTarget = target.Where(c => sourceByName.ContainsKey(c.Name)).Select(c => c.Name);
            if (!commonInSource.SequenceEqual(commonInTarget, StringComparer.OrdinalIgnoreCase))
                findings.Add(new RiskFinding("(column order)", DeploymentRisk.InPlace,
                    "Column order changes. ALTER cannot move columns, so the order on the target stays as it is"));
        }

        return findings;
    }

    /// <param name="source">What the column should be.</param>
    /// <param name="target">What the column is now.</param>
    private static IEnumerable<RiskFinding> CompareColumn(ColumnInfo source, ColumnInfo target, bool ignoreCollation)
    {
        if (source.IsIdentity != target.IsIdentity)
            yield return new RiskFinding(source.Name, DeploymentRisk.DataLoss,
                "IDENTITY changes. ALTER COLUMN cannot do that, the table has to be recreated");

        if (source.IsComputed != target.IsComputed)
            yield return new RiskFinding(source.Name, DeploymentRisk.DataLoss,
                source.IsComputed
                    ? "A stored column becomes computed, its current values are lost"
                    : "A computed column becomes a stored column, the table has to be recreated");

        if (!source.IsNullable && target.IsNullable)
            yield return new RiskFinding(source.Name, DeploymentRisk.BlockedIfNotEmpty,
                "Column becomes NOT NULL, this fails when an existing row holds NULL", Conditional: true);

        if (!ignoreCollation && !string.Equals(source.Collation, target.Collation, StringComparison.OrdinalIgnoreCase))
            yield return new RiskFinding(source.Name, DeploymentRisk.InPlace,
                $"Collation changes ({target.Collation ?? "-"} to {source.Collation ?? "-"}), an index on the column is rebuilt");

        // A default only applies to rows inserted later, existing rows keep their values.
        if (!string.Equals(source.DefaultDefinition, target.DefaultDefinition, StringComparison.Ordinal))
            yield return new RiskFinding(source.Name, DeploymentRisk.Safe,
                $"DEFAULT changes ({target.DefaultDefinition ?? "none"} to {source.DefaultDefinition ?? "none"}), " +
                "only new rows are affected");

        if (ClassifyTypeChange(source, target) is { } typeChange) yield return typeChange;
    }

    /// <summary>
    /// Constraints that are new in the source. A PRIMARY KEY, UNIQUE, CHECK or FOREIGN KEY fails on
    /// existing rows that break it, so on a table with rows it is a conditional block. Constraints are
    /// matched by their structure, not by name, because a system generated name differs per database.
    /// </summary>
    private static IEnumerable<RiskFinding> CompareConstraints(ObjectSnapshot source, ObjectSnapshot target)
    {
        var targetIndexes = SignatureSet(target, "indexes", IndexSignature);
        var sourceIndexes = SignatureSet(source, "indexes", IndexSignature);
        foreach (var line in Lines(source, "indexes"))
        {
            if (targetIndexes.Contains(IndexSignature(line))) continue;

            var f = Fields(line);
            var name = f.GetValueOrDefault("_name", "(index)");
            var keys = f.GetValueOrDefault("keys", string.Empty);
            var isPrimaryKey = f.GetValueOrDefault("pk") == "1";
            var isUniqueConstraint = f.GetValueOrDefault("uq") == "1";

            if (isPrimaryKey || isUniqueConstraint || f.GetValueOrDefault("unique") == "1")
            {
                var kind = isPrimaryKey ? "PRIMARY KEY" : isUniqueConstraint ? "UNIQUE constraint" : "UNIQUE index";
                yield return new RiskFinding(name, DeploymentRisk.BlockedIfNotEmpty,
                    $"{kind} is added ({keys}), this fails when existing rows hold duplicate values", Conditional: true);
            }
            else
            {
                yield return new RiskFinding(name, DeploymentRisk.InPlace,
                    $"Index is added ({keys}). Data stays, but the build takes time and locks a large table");
            }
        }

        foreach (var line in Lines(target, "indexes"))
        {
            if (sourceIndexes.Contains(IndexSignature(line))) continue;
            var f = Fields(line);
            var isConstraint = f.GetValueOrDefault("pk") == "1" || f.GetValueOrDefault("uq") == "1";
            yield return new RiskFinding(f.GetValueOrDefault("_name", "(index)"), DeploymentRisk.Safe,
                $"{(isConstraint ? "Constraint" : "Index")} is removed ({f.GetValueOrDefault("keys", string.Empty)}), data stays");
        }

        var targetChecks = SignatureSet(target, "checks", CheckSignature);
        var sourceChecks = SignatureSet(source, "checks", CheckSignature);
        foreach (var line in Lines(source, "checks"))
        {
            if (targetChecks.Contains(CheckSignature(line))) continue;
            yield return new RiskFinding(Fields(line).GetValueOrDefault("_name", "(check)"), DeploymentRisk.BlockedIfNotEmpty,
                $"CHECK is added ({Shorten(CheckSignature(line))}), this fails when existing rows break it", Conditional: true);
        }

        foreach (var line in Lines(target, "checks"))
        {
            if (sourceChecks.Contains(CheckSignature(line))) continue;
            yield return new RiskFinding(Fields(line).GetValueOrDefault("_name", "(check)"), DeploymentRisk.Safe,
                "CHECK is removed, data stays");
        }

        var targetForeignKeys = SignatureSet(target, "foreignKeys", ForeignKeySignature);
        var sourceForeignKeys = SignatureSet(source, "foreignKeys", ForeignKeySignature);
        foreach (var line in Lines(source, "foreignKeys"))
        {
            if (targetForeignKeys.Contains(ForeignKeySignature(line))) continue;
            var f = Fields(line);
            yield return new RiskFinding(f.GetValueOrDefault("_name", "(foreign key)"), DeploymentRisk.BlockedIfNotEmpty,
                $"FOREIGN KEY is added ({f.GetValueOrDefault("cols", string.Empty)} to {f.GetValueOrDefault("ref", string.Empty)}), " +
                "this fails when a row points at a missing key", Conditional: true);
        }

        foreach (var line in Lines(target, "foreignKeys"))
        {
            if (sourceForeignKeys.Contains(ForeignKeySignature(line))) continue;
            yield return new RiskFinding(Fields(line).GetValueOrDefault("_name", "(foreign key)"), DeploymentRisk.Safe,
                "FOREIGN KEY is removed, data stays");
        }
    }

    private static HashSet<string> SignatureSet(ObjectSnapshot snapshot, string part, Func<string, string> signature) =>
        Lines(snapshot, part).Select(signature).ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<string> Lines(ObjectSnapshot snapshot, string part)
    {
        var canonical = snapshot.PartCanonical.GetValueOrDefault(part);
        return string.IsNullOrEmpty(canonical) ? [] : canonical.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    // Physical options (fill factor, padding) and the name stay out of the signature, so only a
    // change of uniqueness, keys or filter counts as a new index.
    private static string IndexSignature(string line)
    {
        var f = Fields(line);
        return $"pk={f.GetValueOrDefault("pk")}|uq={f.GetValueOrDefault("uq")}|unique={f.GetValueOrDefault("unique")}|" +
               $"keys={f.GetValueOrDefault("keys")}|cols={f.GetValueOrDefault("cols")}|filter={f.GetValueOrDefault("filter")}";
    }

    private static string ForeignKeySignature(string line)
    {
        var f = Fields(line);
        return $"ref={f.GetValueOrDefault("ref")}|cols={f.GetValueOrDefault("cols")}";
    }

    // chk|name|definition|disabled=..|notTrusted=.. The definition can hold '=' and '|', so the
    // text between the name and the disabled flag is cut out instead of split.
    private static string CheckSignature(string line)
    {
        var firstBar = line.IndexOf('|');
        if (firstBar < 0) return line;
        var secondBar = line.IndexOf('|', firstBar + 1);
        if (secondBar < 0) return line;

        var disabled = line.IndexOf("|disabled=", secondBar + 1, StringComparison.Ordinal);
        return disabled >= 0 ? line[(secondBar + 1)..disabled] : line[(secondBar + 1)..];
    }

    /// <summary>Splits a canonical line: _type, _name, then key=value fields.</summary>
    private static Dictionary<string, string> Fields(string line)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var parts = line.Split('|');
        if (parts.Length > 0) map["_type"] = parts[0];
        if (parts.Length > 1) map["_name"] = parts[1];

        for (var i = 2; i < parts.Length; i++)
        {
            var eq = parts[i].IndexOf('=');
            if (eq > 0) map[parts[i][..eq]] = parts[i][(eq + 1)..];
        }
        return map;
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static string Shorten(string value) => value.Length > 60 ? value[..57] + "..." : value;

    private static RiskFinding? ClassifyTypeChange(ColumnInfo source, ColumnInfo target)
    {
        var sameType = string.Equals(source.TypeName, target.TypeName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(source.TypeSchema, target.TypeSchema, StringComparison.OrdinalIgnoreCase);
        var change = $"{target.TypeDisplay} to {source.TypeDisplay}";

        if (sameType)
        {
            if (source.MaxLength == -1 && target.MaxLength != -1)
                return new RiskFinding(source.Name, DeploymentRisk.InPlace, $"{change} (widened)");
            if (target.MaxLength == -1 && source.MaxLength != -1)
                return new RiskFinding(source.Name, DeploymentRisk.DataLoss, $"{change} (narrowed from MAX, longer values are cut)");
            if (source.MaxLength != target.MaxLength)
                return source.MaxLength > target.MaxLength
                    ? new RiskFinding(source.Name, DeploymentRisk.InPlace, $"{change} (widened)")
                    : new RiskFinding(source.Name, DeploymentRisk.DataLoss, $"{change} (narrowed, longer values are cut)");
            if (source.Precision != target.Precision || source.Scale != target.Scale)
                return source.Precision >= target.Precision && source.Scale >= target.Scale
                    ? new RiskFinding(source.Name, DeploymentRisk.InPlace, $"{change} (widened)")
                    : new RiskFinding(source.Name, DeploymentRisk.DataLoss, $"{change} (precision drops, values are rounded or overflow)");
            return null;
        }

        return IsKnownWidening(target, source)
            ? new RiskFinding(source.Name, DeploymentRisk.InPlace, $"{change} (safe widening)")
            : new RiskFinding(source.Name, DeploymentRisk.DataLoss, $"{change} (type changes, the conversion can lose data)");
    }

    // Within a ladder, moving to a later type never loses data.
    private static readonly string[][] WideningLadders =
    [
        ["tinyint", "smallint", "int", "bigint"],
        ["smallmoney", "money"],
        ["real", "float"],
        ["smalldatetime", "datetime", "datetime2"],
        ["char", "varchar"],
        ["nchar", "nvarchar"],
        ["binary", "varbinary"],
    ];

    private static bool IsKnownWidening(ColumnInfo from, ColumnInfo to)
    {
        if (!IsWiderType(from.TypeName, to.TypeName)) return false;

        // A wider type can still be declared shorter: char(10) to varchar(5) cuts values.
        if (Characters(from) is { } before && Characters(to) is { } after && after < before) return false;

        // datetime keeps milliseconds, datetime2 with fewer than 3 fractional digits rounds them away.
        if (to.TypeName.Equals("datetime2", StringComparison.OrdinalIgnoreCase)
            && from.TypeName.Equals("datetime", StringComparison.OrdinalIgnoreCase) && to.Scale < 3) return false;

        return true;
    }

    private static bool IsWiderType(string from, string to)
    {
        foreach (var ladder in WideningLadders)
        {
            var fromIndex = Array.FindIndex(ladder, t => t.Equals(from, StringComparison.OrdinalIgnoreCase));
            var toIndex = Array.FindIndex(ladder, t => t.Equals(to, StringComparison.OrdinalIgnoreCase));
            if (fromIndex >= 0 && toIndex >= 0) return toIndex >= fromIndex;
        }

        // Moving to Unicode keeps every character.
        return (from.Equals("varchar", StringComparison.OrdinalIgnoreCase) && to.Equals("nvarchar", StringComparison.OrdinalIgnoreCase))
            || (from.Equals("char", StringComparison.OrdinalIgnoreCase) && to.Equals("nchar", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Declared length in characters (bytes for binary types), long.MaxValue for MAX, null for other types.</summary>
    private static long? Characters(ColumnInfo column) => column.TypeName.ToLowerInvariant() switch
    {
        _ when column.MaxLength == -1 && column.TypeName.Contains("var", StringComparison.OrdinalIgnoreCase) => long.MaxValue,
        "nchar" or "nvarchar" => column.MaxLength / 2,
        "char" or "varchar" or "binary" or "varbinary" => column.MaxLength,
        _ => null,
    };
}
