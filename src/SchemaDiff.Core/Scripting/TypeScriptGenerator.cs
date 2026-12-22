using System.Text;
using SchemaDiff.Core.Model;
using static SchemaDiff.Core.Scripting.SqlName;

namespace SchemaDiff.Core.Scripting;

public enum TypeScriptPart
{
    /// <summary>Creates, changes and drops in one script, for a stand-alone type script.</summary>
    All = 0,

    /// <summary>Creates and changes only. The combined script runs them before the tables.</summary>
    CreatesAndChanges,

    /// <summary>Drops only. The combined script runs them after the tables and modules that used the objects.</summary>
    Drops,
}

public sealed record TypeScriptOptions
{
    /// <summary>
    /// Drop types that exist on the target but not in the source. Off by default, because DROP TYPE
    /// fails while a column, a parameter or a table type still uses the type, so it needs a deliberate choice.
    /// </summary>
    public bool IncludeDrops { get; init; }

    /// <summary>
    /// Drop removed sequences, synonyms, partition schemes and functions, XML schema collections and
    /// legacy rules and defaults. Off by default for the same reason as <see cref="IncludeDrops"/>:
    /// each of them fails while something still uses it.
    /// </summary>
    public bool IncludeOtherDrops { get; init; }

    /// <summary>
    /// Rebuild a changed table type: drop the modules that use it, drop and create the type, then
    /// create the modules again. Off by default, because a procedure that is dropped and cannot be
    /// created again (its definition is not readable) is a damage that cannot be repaired. Even when
    /// on, nothing is written unless every dependent module is readable.
    /// </summary>
    public bool RecreateChangedTableTypes { get; init; }

    /// <summary>Which statements to write. See <see cref="TypeScriptPart"/>.</summary>
    public TypeScriptPart Part { get; init; }

    public static readonly TypeScriptOptions Default = new();
}

public sealed record TypeScriptResult(
    string Sql,
    IReadOnlyList<ObjectKey> Included,
    IReadOnlyList<SkippedObject> Skipped)
{
    public bool IsEmpty => Included.Count == 0;
}

/// <summary>
/// Produces the deployment script for the objects tables and modules build on: XML schema
/// collections, partition functions and schemes, sequences, alias types, table types, synonyms and
/// legacy rules and defaults. Creates run before tables and modules, because a new column can use a
/// new type, collection or partition scheme, and a new default can use a sequence. Within the
/// section the order follows the same dependencies: collections, partition functions, schemes,
/// sequences, alias types, table types, synonyms.
///
/// A type cannot be altered. A changed alias type is reported as skipped with its reason. A changed
/// table type is either reported as well or, with <see cref="TypeScriptOptions.RecreateChangedTableTypes"/>,
/// rebuilt together with the modules that use it. A changed sequence is altered in place, a changed
/// synonym is dropped and created again, and the other kinds are reported. Removed objects are only
/// dropped on request, behind an existence check and in the reverse order.
/// </summary>
public static class TypeScriptGenerator
{
    /// <summary>
    /// Object kinds this generator handles. Other generators read the set to decide what is out of
    /// their scope, so a kind added here is never reported as skipped somewhere else.
    /// </summary>
    public static readonly IReadOnlySet<ObjectKind> HandledKinds = new HashSet<ObjectKind>
    {
        ObjectKind.UserDefinedType,
        ObjectKind.TableType,
        ObjectKind.XmlSchemaCollection,
        ObjectKind.PartitionFunction,
        ObjectKind.PartitionScheme,
        ObjectKind.Sequence,
        ObjectKind.Synonym,
        ObjectKind.LegacyRuleDefault,
    };

    public static TypeScriptResult Generate(CompareResult result, TypeScriptOptions? options = null)
    {
        options ??= TypeScriptOptions.Default;
        var comparer = ObjectKeyComparer.CaseInsensitive;
        var writeCreates = options.Part != TypeScriptPart.Drops;
        var writeDrops = options.Part != TypeScriptPart.CreatesAndChanges;

        var included = new List<ObjectKey>();
        var skipped = new List<SkippedObject>();

        var creates = new List<ObjectKey>();
        var drops = new List<ObjectKey>();
        var rebuilds = new List<ObjectKey>();
        var changes = new List<ObjectKey>();

        foreach (var diff in result.Differences)
        {
            if (!HandledKinds.Contains(diff.Key.Kind)) continue;
            if (ScriptParts.OnlyShared(diff)) continue;

            var isType = diff.Key.Kind is ObjectKind.UserDefinedType or ObjectKind.TableType;
            if (diff.Kind == DiffKind.Removed)
            {
                if (!writeDrops) continue;
                if (isType ? options.IncludeDrops : options.IncludeOtherDrops) drops.Add(diff.Key);
                else skipped.Add(new SkippedObject(diff.Key, "drops are turned off, the object stays on the target"));
                continue;
            }

            if (!writeCreates) continue;

            switch (diff.Kind)
            {
                case DiffKind.Indeterminate:
                    skipped.Add(new SkippedObject(diff.Key, "could not be compared because its definition is not readable"));
                    break;

                case DiffKind.Added:
                    creates.Add(diff.Key);
                    break;

                case DiffKind.Changed when diff.Key.Kind == ObjectKind.TableType && options.RecreateChangedTableTypes:
                    rebuilds.Add(diff.Key);
                    break;

                case DiffKind.Changed when diff.Key.Kind == ObjectKind.TableType:
                    skipped.Add(new SkippedObject(diff.Key,
                        "changed, but a table type cannot be altered. Turn on " +
                        $"{nameof(TypeScriptOptions.RecreateChangedTableTypes)} to drop the modules that use it, " +
                        "rebuild the type and create the modules again"));
                    break;

                case DiffKind.Changed when diff.Key.Kind is ObjectKind.Sequence or ObjectKind.Synonym:
                    changes.Add(diff.Key);
                    break;

                case DiffKind.Changed when diff.Key.Kind == ObjectKind.UserDefinedType:
                    skipped.Add(new SkippedObject(diff.Key,
                        "changed, but a type cannot be altered. Drop the objects that use it, then drop and " +
                        "create the type by hand"));
                    break;

                case DiffKind.Changed:
                    skipped.Add(new SkippedObject(diff.Key, ChangeReason(diff.Key.Kind)));
                    break;
            }
        }

        var sb = new StringBuilder(4096);

        foreach (var key in DependencyOrder.Order(creates, result.Source.References, comparer, out _, CreateOrder))
        {
            if (!result.Source.Objects.TryGetValue(key, out var snapshot)
                || string.IsNullOrWhiteSpace(snapshot.DisplayScript))
            {
                skipped.Add(new SkippedObject(key, "no CREATE text, the snapshot was taken without a display script"));
                continue;
            }

            WriteCreate(sb, key, snapshot.DisplayScript!);
            included.Add(key);
        }

        foreach (var key in rebuilds.OrderBy(k => k.Schema, StringComparer.OrdinalIgnoreCase)
                                    .ThenBy(k => k.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (RebuildTableType(sb, key, result) is { } reason) skipped.Add(new SkippedObject(key, reason));
            else included.Add(key);
        }

        foreach (var key in CreateOrder(changes))
        {
            if ((key.Kind == ObjectKind.Sequence ? AlterSequence(sb, key, result) : RecreateSynonym(sb, key, result)) is { } reason)
                skipped.Add(new SkippedObject(key, reason));
            else included.Add(key);
        }

        // Drops run in reverse: a synonym or table type before the alias type it may use, a scheme
        // before its function.
        var orderedDrops = DependencyOrder.Order(drops, result.Target.References, comparer, out _, CreateOrder);
        orderedDrops.Reverse();
        foreach (var key in orderedDrops)
        {
            sb.AppendLine(Drop(key, result.Target.Objects.GetValueOrDefault(key)));
            sb.AppendLine("GO");
            sb.AppendLine();
            included.Add(key);
        }

        return new TypeScriptResult(sb.ToString(), included, skipped);
    }

    private static string ChangeReason(ObjectKind kind) => kind switch
    {
        ObjectKind.PartitionFunction =>
            "changed, but boundaries are moved with SPLIT and MERGE RANGE, which moves data. Apply the change by hand",
        ObjectKind.PartitionScheme =>
            "changed, but a partition scheme cannot be altered beyond NEXT USED. Rebuild it by hand",
        ObjectKind.XmlSchemaCollection =>
            "changed, but components cannot be removed from an XML schema collection. Rebuild it by hand",
        _ => "changed, but a rule or default bound to columns cannot be replaced in place. Rebuild it by hand",
    };

    /// <summary>Dependency order between the kinds of this section. The references decide within it.</summary>
    private static IEnumerable<ObjectKey> CreateOrder(IEnumerable<ObjectKey> keys) => keys
        .OrderBy(k => Priority(k.Kind))
        .ThenBy(k => k.Schema, StringComparer.OrdinalIgnoreCase)
        .ThenBy(k => k.Name, StringComparer.OrdinalIgnoreCase);

    private static int Priority(ObjectKind kind) => kind switch
    {
        ObjectKind.XmlSchemaCollection => 0,
        ObjectKind.PartitionFunction => 1,
        ObjectKind.PartitionScheme => 2,
        ObjectKind.Sequence => 3,
        ObjectKind.UserDefinedType => 4,
        ObjectKind.TableType => 5,
        ObjectKind.Synonym => 6,
        _ => 7,
    };

    private static void WriteCreate(StringBuilder sb, ObjectKey key, string script)
    {
        // CREATE RULE and CREATE DEFAULT must be the first statement of a batch, so they cannot sit
        // inside IF ... BEGIN ... END. Like a new table they simply fail when the object exists.
        if (key.Kind == ObjectKind.LegacyRuleDefault)
        {
            sb.AppendLine(script.TrimEnd());
            sb.AppendLine("GO");
            sb.AppendLine();
            return;
        }

        sb.AppendLine($"IF {Exists(key, negate: true)}");
        sb.AppendLine("BEGIN");
        foreach (var line in script.TrimEnd().Split('\n'))
            sb.Append("    ").AppendLine(line.TrimEnd('\r'));
        sb.AppendLine("END");
        sb.AppendLine("GO");
        sb.AppendLine();
    }

    /// <summary>
    /// ALTER SEQUENCE changes increment, limits, cycling and cache in place, the current value stays.
    /// The data type cannot change, and a different start value is not applied, because restarting a
    /// sequence that is in use would hand out numbers twice.
    /// </summary>
    private static string? AlterSequence(StringBuilder sb, ObjectKey key, CompareResult result)
    {
        var source = Fields(result.Source.Objects[key], "definition");
        var target = Fields(result.Target.Objects[key], "definition");
        if (source.Count == 0 || target.Count == 0) return "the sequence definition could not be read";

        if (Get(source, "type") != Get(target, "type") || Get(source, "prec") != Get(target, "prec")
            || Get(source, "scale") != Get(target, "scale"))
            return "the data type changes, which ALTER SEQUENCE cannot do. Drop and create it by hand";

        var clauses = new List<string>();
        if (Get(source, "increment") != Get(target, "increment")) clauses.Add($"INCREMENT BY {Get(source, "increment")}");
        if (Get(source, "min") != Get(target, "min")) clauses.Add($"MINVALUE {Get(source, "min")}");
        if (Get(source, "max") != Get(target, "max")) clauses.Add($"MAXVALUE {Get(source, "max")}");
        if (Get(source, "cycling") != Get(target, "cycling")) clauses.Add(Get(source, "cycling") == "1" ? "CYCLE" : "NO CYCLE");
        if (Get(source, "cached") != Get(target, "cached") || Get(source, "cacheSize") != Get(target, "cacheSize"))
            clauses.Add(Get(source, "cached") != "1" ? "NO CACHE"
                : Get(source, "cacheSize") is { } size && size != "-" ? $"CACHE {size}" : "CACHE");

        if (clauses.Count == 0)
            return "only the start value differs. Restarting a sequence in use would repeat numbers, so it is left as it is";

        sb.AppendLine($"ALTER SEQUENCE {Qualified(key)} {string.Join(" ", clauses)};");
        sb.AppendLine("GO");
        sb.AppendLine();
        return null;
    }

    /// <summary>A synonym is only a name, so a changed one is dropped and created again.</summary>
    private static string? RecreateSynonym(StringBuilder sb, ObjectKey key, CompareResult result)
    {
        var script = result.Source.Objects[key].DisplayScript;
        if (string.IsNullOrWhiteSpace(script)) return "no CREATE text, the snapshot was taken without a display script";

        sb.AppendLine(Drop(key, null));
        sb.AppendLine(script.TrimEnd());
        sb.AppendLine("GO");
        sb.AppendLine();
        return null;
    }

    private static Dictionary<string, string> Fields(ObjectSnapshot snapshot, string part)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!snapshot.PartCanonical.TryGetValue(part, out var canonical)) return map;
        foreach (var field in canonical.Split('|'))
        {
            var eq = field.IndexOf('=');
            if (eq > 0) map[field[..eq]] = field[(eq + 1)..];
        }
        return map;
    }

    private static string? Get(Dictionary<string, string> fields, string name) => fields.GetValueOrDefault(name);

    /// <summary>
    /// Rebuilds a changed table type: drop the dependent modules, drop and create the type, then
    /// create the modules again from their source definition. Every dependent has to be readable,
    /// otherwise nothing is written.
    /// </summary>
    /// <returns>The reason when nothing could be written, otherwise null.</returns>
    private static string? RebuildTableType(StringBuilder sb, ObjectKey key, CompareResult result)
    {
        if (!result.Source.Objects.TryGetValue(key, out var source)
            || string.IsNullOrWhiteSpace(source.DisplayScript))
            return "no CREATE text, the snapshot was taken without a display script";

        result.Target.Objects.TryGetValue(key, out var target);

        // Dependents on the target are dropped and dependents in the source are created again,
        // so every module in either list has to have a readable source definition.
        var toDrop = target?.DependentModules ?? [];
        var toCreate = source.DependentModules ?? [];

        foreach (var dependent in toDrop.Concat(toCreate).Distinct())
        {
            if (!result.Source.Objects.TryGetValue(dependent, out var module)
                || string.IsNullOrWhiteSpace(module.DisplayScript) || module.Incomparable)
            {
                return $"the dependent module {dependent} cannot be restored because its definition is not " +
                       "readable. The type was not rebuilt, apply the change by hand";
            }
        }

        foreach (var dependent in toDrop)
        {
            var name = Qualified(dependent);
            sb.AppendLine($"IF OBJECT_ID(N'{Literal(name)}') IS NOT NULL");
            sb.AppendLine($"    DROP {ModuleVerb(dependent.Kind)} {name};");
        }
        sb.AppendLine(Drop(key, target));
        sb.AppendLine("GO");
        sb.AppendLine();

        sb.AppendLine(source.DisplayScript!.TrimEnd());
        sb.AppendLine("GO");
        sb.AppendLine();

        foreach (var dependent in toCreate)
        {
            var module = result.Source.Objects[dependent];
            // The module keeps the SET options it was created with, otherwise its behavior changes.
            sb.AppendLine($"SET ANSI_NULLS {(module.UsesAnsiNulls == false ? "OFF" : "ON")};");
            sb.AppendLine($"SET QUOTED_IDENTIFIER {(module.UsesQuotedIdentifier == false ? "OFF" : "ON")};");
            sb.AppendLine("GO");
            sb.AppendLine(module.DisplayScript!.TrimEnd());
            sb.AppendLine("GO");
            sb.AppendLine();
        }

        return null;
    }

    /// <summary>Existence check of an object of this section, or its negation for a create.</summary>
    private static string Exists(ObjectKey key, bool negate)
    {
        var name = Literal(key.Name);
        var check = key.Kind switch
        {
            ObjectKind.Sequence => $"OBJECT_ID(N'{Literal(Qualified(key))}', N'SO') IS NOT NULL",
            ObjectKind.Synonym => $"OBJECT_ID(N'{Literal(Qualified(key))}', N'SN') IS NOT NULL",
            ObjectKind.LegacyRuleDefault => $"OBJECT_ID(N'{Literal(Qualified(key))}') IS NOT NULL",
            ObjectKind.PartitionFunction => $"EXISTS (SELECT 1 FROM sys.partition_functions WHERE name = N'{name}')",
            ObjectKind.PartitionScheme => $"EXISTS (SELECT 1 FROM sys.partition_schemes WHERE name = N'{name}')",
            ObjectKind.XmlSchemaCollection =>
                "EXISTS (SELECT 1 FROM sys.xml_schema_collections AS c INNER JOIN sys.schemas AS s ON s.schema_id = c.schema_id " +
                $"WHERE s.name = N'{Literal(key.Schema)}' AND c.name = N'{name}')",
            _ => $"TYPE_ID(N'{Literal(Qualified(key))}') IS NOT NULL",
        };

        if (!negate) return check;
        return check.EndsWith(" IS NOT NULL", StringComparison.Ordinal)
            ? check[..^" IS NOT NULL".Length] + " IS NULL"
            : "NOT " + check;
    }

    private static string Drop(ObjectKey key, ObjectSnapshot? target)
    {
        var statement = key.Kind switch
        {
            ObjectKind.Sequence => $"DROP SEQUENCE {Qualified(key)};",
            ObjectKind.Synonym => $"DROP SYNONYM {Qualified(key)};",
            ObjectKind.PartitionFunction => $"DROP PARTITION FUNCTION {Id(key.Name)};",
            ObjectKind.PartitionScheme => $"DROP PARTITION SCHEME {Id(key.Name)};",
            ObjectKind.XmlSchemaCollection => $"DROP XML SCHEMA COLLECTION {Qualified(key)};",
            ObjectKind.LegacyRuleDefault =>
                (target?.PartCanonical.GetValueOrDefault("definition")?.Contains("type=D", StringComparison.Ordinal) == true
                    ? "DROP DEFAULT " : "DROP RULE ") + Qualified(key) + ";",
            _ => $"DROP TYPE {Qualified(key)};",
        };
        return $"IF {Exists(key, negate: false)}{Environment.NewLine}    {statement}";
    }

    private static string ModuleVerb(ObjectKind kind) => kind switch
    {
        ObjectKind.Procedure => "PROCEDURE",
        ObjectKind.Trigger => "TRIGGER",
        ObjectKind.View => "VIEW",
        _ => "FUNCTION",
    };
}
