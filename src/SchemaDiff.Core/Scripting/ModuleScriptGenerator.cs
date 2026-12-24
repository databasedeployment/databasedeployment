using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SchemaDiff.Core.Model;
using static SchemaDiff.Core.Scripting.SqlName;

namespace SchemaDiff.Core.Scripting;

/// <summary>
/// Produces the deployment script for modules (views, procedures, functions, DML triggers and
/// database level DDL triggers) and for the schemas they need. A new module is created from its source definition, a changed one is
/// altered so its permissions and object id stay, and a removed one is dropped behind an existence
/// check. Modules hold no data, so nothing in this section can lose data.
///
/// Every module runs in its own batch, preceded by the SET ANSI_NULLS and SET QUOTED_IDENTIFIER
/// values it was created with. CREATE and ALTER of a module must be the first statement of a batch
/// and the two settings are stored with the module, so a different session setting would change
/// its behavior.
///
/// Order: new schemas, module drops (dependents first), new modules (referenced objects first),
/// changed modules, removed schemas. Everything else is listed as out of scope unless another
/// section handles it, so nothing disappears silently.
/// </summary>
public static class ModuleScriptGenerator
{
    /// <summary>Module kinds this generator writes. Schemas are handled here as well.</summary>
    public static readonly IReadOnlySet<ObjectKind> HandledKinds = new HashSet<ObjectKind>
    {
        ObjectKind.View,
        ObjectKind.Procedure,
        ObjectKind.ScalarFunction,
        ObjectKind.InlineTableFunction,
        ObjectKind.TableFunction,
        ObjectKind.Trigger,
        ObjectKind.DdlTrigger,
    };

    public static ScriptResult Generate(CompareResult result, ScriptOptions? options = null)
    {
        options ??= ScriptOptions.Default;
        var comparer = ObjectKeyComparer.CaseInsensitive;

        var included = new List<ObjectKey>();
        var outOfScope = new List<ObjectKey>();
        var skipped = new List<SkippedObject>();

        var schemasToAdd = new List<ObjectKey>();
        var schemasToDrop = new List<ObjectKey>();
        var drops = new List<ObjectKey>();
        var creates = new List<ObjectKey>();
        var alters = new List<ObjectDiff>();

        foreach (var diff in result.Differences)
        {
            // Only the new schemas are wanted, the rest belongs to a later pass.
            if (options.SchemasOnly && !(diff.Key.Kind == ObjectKind.Schema && diff.Kind == DiffKind.Added)) continue;

            // Extended properties and permissions have their own sections.
            if (ScriptParts.OnlyShared(diff)) continue;

            if (diff.Key.Kind == ObjectKind.Schema)
            {
                switch (diff.Kind)
                {
                    case DiffKind.Added when options.CreateMissingSchemas:
                        schemasToAdd.Add(diff.Key);
                        break;
                    case DiffKind.Added:
                        break;   // created by an earlier pass of the combined script
                    case DiffKind.Removed when options.IncludeDrops:
                        schemasToDrop.Add(diff.Key);
                        break;
                    default:
                        outOfScope.Add(diff.Key);
                        break;
                }
                continue;
            }

            if (!HandledKinds.Contains(diff.Key.Kind))
            {
                var handled = (diff.Key.Kind == ObjectKind.Table && options.TablesHandledElsewhere)
                              || (options.HandledElsewhere?.Contains(diff.Key.Kind) ?? false);
                if (!handled) outOfScope.Add(diff.Key);
                continue;
            }

            switch (diff.Kind)
            {
                case DiffKind.Indeterminate:
                    skipped.Add(new SkippedObject(diff.Key, "could not be compared because its definition is not readable"));
                    break;
                case DiffKind.Added:
                    creates.Add(diff.Key);
                    break;
                case DiffKind.Removed when options.IncludeDrops:
                    drops.Add(diff.Key);
                    break;
                case DiffKind.Removed:
                    outOfScope.Add(diff.Key);
                    break;
                case DiffKind.Changed:
                    alters.Add(diff);
                    break;
            }
        }

        var body = new StringBuilder(8192);

        foreach (var schema in schemasToAdd.OrderBy(k => k.Name, StringComparer.OrdinalIgnoreCase))
        {
            body.AppendLine($"IF SCHEMA_ID(N'{Literal(schema.Name)}') IS NULL");
            body.AppendLine($"    EXECUTE (N'CREATE SCHEMA {Literal(Id(schema.Name))}');");
            body.AppendLine("GO");
            body.AppendLine();
            included.Add(schema);
        }

        // A module that reads another one is dropped first. With SCHEMABINDING the referenced
        // module cannot be dropped while the dependent one exists. Removed modules exist on the
        // target, so the target's reference graph decides.
        var orderedDrops = DependencyOrder.Order(drops, result.Target.References, comparer, out _);
        orderedDrops.Reverse();
        foreach (var key in orderedDrops)
        {
            body.AppendLine(DropModule(key));
            body.AppendLine("GO");
            body.AppendLine();
            included.Add(key);
        }

        // Procedures resolve names late, but views and functions do not, so new modules are
        // created after the modules they reference.
        var orderedCreates = DependencyOrder.Order(creates, result.Source.References, comparer, out var hadCycle);
        foreach (var key in orderedCreates)
            EmitModule(body, key, result, options, isCreate: true, stateOnly: false, included, skipped);

        var alterKeys = DependencyOrder.Order(alters.Select(d => d.Key).ToList(), result.Source.References, comparer, out var alterCycle);
        hadCycle |= alterCycle;
        var alterByKey = alters.ToDictionary(d => d.Key, comparer);
        foreach (var key in alterKeys)
        {
            if (IsIndexOnlyChange(alterByKey[key]))
            {
                EmitViewIndexes(body, key, result);
                included.Add(key);
                continue;
            }
            EmitModule(body, key, result, options, isCreate: false, IsStateOnlyChange(alterByKey[key], result), included, skipped);
        }

        // DROP SCHEMA only works on an empty schema, so it runs after everything in it is gone.
        foreach (var schema in schemasToDrop.OrderBy(k => k.Name, StringComparer.OrdinalIgnoreCase))
        {
            body.AppendLine($"IF SCHEMA_ID(N'{Literal(schema.Name)}') IS NOT NULL");
            body.AppendLine($"    DROP SCHEMA {Id(schema.Name)};");
            body.AppendLine("GO");
            body.AppendLine();
            included.Add(schema);
        }

        var sql = body.Length == 0 || !options.WrapInTransaction ? body.ToString() : InTransaction(body);
        return new ScriptResult(sql, included, outOfScope, skipped, hadCycle);
    }

    private static string InTransaction(StringBuilder body)
    {
        var sb = new StringBuilder(body.Length + 256);
        sb.AppendLine("SET XACT_ABORT ON;");
        sb.AppendLine("SET NOCOUNT ON;");
        sb.AppendLine("GO");
        sb.AppendLine();
        sb.AppendLine("BEGIN TRANSACTION;");
        sb.AppendLine("GO");
        sb.AppendLine();
        sb.Append(body);
        sb.AppendLine("IF @@TRANCOUNT > 0 COMMIT TRANSACTION;");
        sb.AppendLine("GO");
        return sb.ToString();
    }

    private static void EmitModule(
        StringBuilder sb, ObjectKey key, CompareResult result, ScriptOptions options,
        bool isCreate, bool stateOnly, List<ObjectKey> included, List<SkippedObject> skipped)
    {
        var snapshot = result.Source.Objects[key];

        if (stateOnly)
        {
            sb.AppendLine(TriggerState(key, snapshot));
            sb.AppendLine("GO");
            sb.AppendLine();
            included.Add(key);
            return;
        }

        if (string.IsNullOrWhiteSpace(snapshot.DisplayScript))
        {
            skipped.Add(new SkippedObject(key,
                "no definition text, the object is encrypted, VIEW DEFINITION is missing or the snapshot was " +
                "taken without display scripts"));
            return;
        }

        if (key.Kind == ObjectKind.Trigger && snapshot.Parent is { } parent && !ParentWillExist(parent, result, options))
        {
            skipped.Add(new SkippedObject(key,
                $"its table {parent} does not exist on the target. Deploy the table first"));
            return;
        }

        var definition = snapshot.DisplayScript!.TrimEnd();
        if (!isCreate)
        {
            var altered = ToAlter(definition, snapshot.UsesQuotedIdentifier ?? true);
            if (altered is null)
            {
                skipped.Add(new SkippedObject(key,
                    "the definition could not be read as T-SQL, so CREATE could not be turned into ALTER"));
                return;
            }
            definition = altered;
        }

        sb.AppendLine($"SET ANSI_NULLS {OnOff(snapshot.UsesAnsiNulls)};");
        sb.AppendLine($"SET QUOTED_IDENTIFIER {OnOff(snapshot.UsesQuotedIdentifier)};");
        sb.AppendLine("GO");
        sb.AppendLine(definition);
        sb.AppendLine("GO");

        // CREATE VIEW has no indexes and ALTER VIEW drops the ones there are, so an indexed view gets
        // all of its indexes back.
        if (key.Kind == ObjectKind.View && snapshot.IndexDefinitions is { Count: > 0 } indexes)
        {
            foreach (var statement in TableScriptGenerator.ViewIndexes(Qualified(key), indexes))
                sb.AppendLine(statement);
            sb.AppendLine("GO");
        }

        // A new trigger starts enabled and ALTER TRIGGER keeps the state the target had, so the
        // state of the source is written whenever the result would differ from it.
        if ((key.Kind == ObjectKind.DdlTrigger || (key.Kind == ObjectKind.Trigger && snapshot.Parent is not null))
            && (snapshot.IsDisabled == true || (!isCreate && snapshot.IsDisabled == false)))
        {
            sb.AppendLine(TriggerState(key, snapshot));
            sb.AppendLine("GO");
        }

        sb.AppendLine();
        included.Add(key);
    }

    /// <summary>
    /// A trigger whose text and parent are equal and whose only change is the enabled state. The
    /// attributes part carries the state, so a change limited to that part with equal bodies and
    /// different states needs ENABLE or DISABLE only, not an ALTER.
    /// </summary>
    private static bool IsStateOnlyChange(ObjectDiff diff, CompareResult result)
    {
        if (diff.Key.Kind is not (ObjectKind.Trigger or ObjectKind.DdlTrigger)) return false;
        if (!diff.ChangedParts.Contains("attributes")
            || diff.ChangedParts.Any(p => p != "attributes" && !ScriptParts.Shared.Contains(p))) return false;

        var source = result.Source.Objects[diff.Key];
        var target = result.Target.Objects[diff.Key];
        if (diff.Key.Kind == ObjectKind.DdlTrigger)
            return source.IsDisabled is not null && source.IsDisabled != target.IsDisabled;

        return source.Parent is { } parent
               && target.Parent is { } targetParent
               && ObjectKeyComparer.CaseInsensitive.Equals(parent, targetParent)
               && source.IsDisabled is not null
               && source.IsDisabled != target.IsDisabled;
    }

    /// <summary>
    /// A view whose text is equal and whose indexes differ. It needs no ALTER VIEW, which would drop the
    /// equal indexes as well.
    /// </summary>
    private static bool IsIndexOnlyChange(ObjectDiff diff) =>
        diff.Key.Kind == ObjectKind.View && diff.ChangedParts.Contains("indexes")
        && diff.ChangedParts.All(p => p == "indexes" || ScriptParts.Shared.Contains(p));

    private static void EmitViewIndexes(StringBuilder sb, ObjectKey key, CompareResult result)
    {
        // Indexes of a view need both settings ON, whatever the module before it was created with.
        sb.AppendLine("SET ANSI_NULLS ON;");
        sb.AppendLine("SET QUOTED_IDENTIFIER ON;");
        sb.AppendLine("GO");
        foreach (var statement in TableScriptGenerator.ViewIndexChanges(
                     Qualified(key), result.Source.Objects[key], result.Target.Objects[key]))
            sb.AppendLine(statement);
        sb.AppendLine("GO");
        sb.AppendLine();
    }

    private static bool ParentWillExist(ObjectKey parent, CompareResult result, ScriptOptions options)
    {
        if (result.Target.Objects.ContainsKey(parent)) return true;
        return options.TablesHandledElsewhere && result.Differences.Any(d =>
            d.Kind == DiffKind.Added && ObjectKeyComparer.CaseInsensitive.Equals(d.Key, parent));
    }

    private static string TriggerState(ObjectKey key, ObjectSnapshot snapshot) =>
        $"{(snapshot.IsDisabled == true ? "DISABLE" : "ENABLE")} TRIGGER " + (key.Kind == ObjectKind.DdlTrigger
            ? $"{Id(key.Name)} ON DATABASE;"
            : $"{Qualified(key)} ON {Qualified(snapshot.Parent!.Value)};");

    private static string DropModule(ObjectKey key)
    {
        // A DDL trigger has no schema and lives in sys.triggers with parent_class 0, not in sys.objects.
        if (key.Kind == ObjectKind.DdlTrigger)
            return $"IF EXISTS (SELECT 1 FROM sys.triggers WHERE parent_class = 0 AND name = N'{Literal(key.Name)}'){Environment.NewLine}" +
                   $"    DROP TRIGGER {Id(key.Name)} ON DATABASE;";

        var name = Qualified(key);
        return $"IF OBJECT_ID(N'{Literal(name)}', N'{TypeCode(key.Kind)}') IS NOT NULL{Environment.NewLine}" +
               $"    DROP {DropKeyword(key.Kind)} {name};";
    }

    /// <summary>
    /// Turns the CREATE of a module definition into ALTER. The keyword is found in the token stream,
    /// not by text search, so a "create" inside a comment or a string literal is never touched.
    /// <c>CREATE OR ALTER</c> becomes a plain <c>ALTER</c>. Only the first CREATE is replaced, a
    /// procedure body may hold CREATE TABLE statements of its own.
    /// </summary>
    /// <returns>The altered definition, or null when the text cannot be tokenized or has no CREATE.</returns>
    internal static string? ToAlter(string definition, bool quotedIdentifiers)
    {
        var parser = new TSql160Parser(quotedIdentifiers);
        IList<TSqlParserToken> tokens;
        IList<ParseError> errors;
        using (var reader = new StringReader(definition))
            tokens = parser.GetTokenStream(reader, out errors);

        if (errors.Count > 0) return null;

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment)
                continue;
            if (token.TokenType != TSqlTokenType.Create) return null;

            var end = token.Offset + token.Text.Length;

            // CREATE OR ALTER: everything up to and including ALTER is replaced.
            var next = NextSignificant(tokens, i + 1);
            if (next >= 0 && tokens[next].TokenType == TSqlTokenType.Or)
            {
                var alter = NextSignificant(tokens, next + 1);
                if (alter >= 0 && tokens[alter].TokenType == TSqlTokenType.Alter)
                    end = tokens[alter].Offset + tokens[alter].Text.Length;
            }

            return string.Concat(definition.AsSpan(0, token.Offset), "ALTER", definition.AsSpan(end));
        }

        return null;
    }

    private static int NextSignificant(IList<TSqlParserToken> tokens, int from)
    {
        for (var i = from; i < tokens.Count; i++)
            if (tokens[i].TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment))
                return i;
        return -1;
    }

    private static string OnOff(bool? value) => value == false ? "OFF" : "ON";

    private static string TypeCode(ObjectKind kind) => kind switch
    {
        ObjectKind.View => "V",
        ObjectKind.Procedure => "P",
        ObjectKind.ScalarFunction => "FN",
        ObjectKind.InlineTableFunction => "IF",
        ObjectKind.TableFunction => "TF",
        ObjectKind.Trigger => "TR",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "not a module kind"),
    };

    private static string DropKeyword(ObjectKind kind) => kind switch
    {
        ObjectKind.View => "VIEW",
        ObjectKind.Procedure => "PROCEDURE",
        ObjectKind.Trigger => "TRIGGER",
        _ => "FUNCTION",
    };
}
