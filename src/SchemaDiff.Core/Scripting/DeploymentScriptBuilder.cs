using System.Text;
using System.Text.RegularExpressions;
using SchemaDiff.Core.Analysis;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Scripting;

public sealed record DeploymentOptions
{
    /// <summary>
    /// Write steps that lose data or are certain to fail on a table with rows. Off by default:
    /// safe mode leaves them out and lists them in the header, so a deployment never drops a
    /// column or a table without a deliberate choice.
    /// </summary>
    public bool AllowDataLoss { get; init; }

    /// <summary>Drop tables, modules and schemas that exist on the target but not in the source.</summary>
    public bool IncludeDrops { get; init; } = true;

    /// <summary>
    /// Also drop removed alias and table types. Off by default, because DROP TYPE fails while any
    /// column or parameter still uses the type.
    /// </summary>
    public bool DropRemovedTypes { get; init; }

    /// <summary>See <see cref="TypeScriptOptions.RecreateChangedTableTypes"/>.</summary>
    public bool RecreateChangedTableTypes { get; init; }

    /// <summary>See <see cref="TableScriptOptions.ValidateNewConstraints"/>.</summary>
    public bool ValidateNewConstraints { get; init; } = true;

    /// <summary>Only these objects are deployed. Null means every difference.</summary>
    public ISet<ObjectKey>? Include { get; init; }

    /// <summary>These objects are left out, even when <see cref="Include"/> names them.</summary>
    public ISet<ObjectKey>? Exclude { get; init; }

    /// <summary>
    /// Fresh row counts of the target (<see cref="RowCountReader"/>). The risk analysis and safe
    /// mode use them instead of the counts in the snapshot.
    /// </summary>
    public IReadOnlyDictionary<ObjectKey, long>? RowCounts { get; init; }

    /// <summary>Timestamp for the header. The caller passes it so the output stays deterministic.</summary>
    public string? GeneratedAt { get; init; }

    /// <summary>Write <c>USE [target]</c> at the top, so the script cannot run against the wrong database.</summary>
    public bool UseTargetDatabase { get; init; } = true;

    /// <summary>
    /// List the differences left out by the selection in the header. A bidirectional script turns
    /// it off, because there the other section carries those objects.
    /// </summary>
    public bool ListExcluded { get; init; } = true;

    /// <summary>First line of the header, so a rollback or a reverse section says what it is.</summary>
    public string Title { get; init; } = "SchemaDiff deployment script";

    public static readonly DeploymentOptions Default = new();
}

/// <summary>The combined deployment script and everything the caller needs to show next to it.</summary>
public sealed record DeploymentScript
{
    public required string Sql { get; init; }

    /// <summary>Objects that have at least one statement in the script.</summary>
    public required IReadOnlyList<ObjectKey> Included { get; init; }

    /// <summary>Objects a generator could not script, each with its reason.</summary>
    public required IReadOnlyList<SkippedObject> Skipped { get; init; }

    /// <summary>Differences of object kinds no section handles yet.</summary>
    public required IReadOnlyList<ObjectKey> OutOfScope { get; init; }

    /// <summary>Differences left out by the include and exclude selection.</summary>
    public required IReadOnlyList<ObjectKey> Excluded { get; init; }

    /// <summary>Steps safe mode left out. They are listed in the header as well.</summary>
    public required IReadOnlyList<GatedAction> HeldBack { get; init; }

    /// <summary>Steps in the script that the risk analysis rates as data loss or a certain failure.</summary>
    public required IReadOnlyList<GatedAction> DataLossSteps { get; init; }

    /// <summary>Risk of every selected table, after the held back steps are taken out.</summary>
    public required IReadOnlyList<TableRisk> Risks { get; init; }

    /// <summary>Tables on which the script will still stop or lose data because the target has rows.</summary>
    public int BlockingCount { get; init; }

    public bool HadDependencyCycle { get; init; }

    /// <summary>
    /// The script has statements that SQL Server does not allow inside a transaction (full-text
    /// DDL and scoped configurations). They run before BEGIN TRANSACTION or after COMMIT.
    /// </summary>
    public bool HasStepsOutsideTransaction { get; init; }

    public bool IsEmpty => Included.Count == 0;
}

/// <summary>Where a section runs relative to the deployment transaction.</summary>
public enum SectionPhase
{
    BeforeTransaction,
    InTransaction,
    AfterTransaction,
}

/// <summary>
/// Composes the section generators into one deployment script. Sections run in dependency order:
/// new schemas, users and roles, types and the other objects tables build on, removed views,
/// new functions that tables call, tables, modules, plan guides, permissions and extended properties, then the drops of removed types, principals
/// and schemas, which only work once nothing uses them any more. Every section sees the same
/// comparison, already reduced to the selected objects.
///
/// The script is one transaction with SET XACT_ABORT ON. After every batch a guard turns on
/// SET NOEXEC when the transaction is gone, so after a failure no later batch runs outside the
/// transaction, even in a client that does not stop at the first error.
///
/// Safe mode (the default) asks the risk analysis which table steps lose data or will certainly
/// fail on a table with rows, leaves those steps out and lists them in the header. A removed
/// schema whose objects are not all dropped by the script is kept as well, since DROP SCHEMA
/// would fail.
///
/// Full-text DDL and scoped configurations are not allowed in a transaction. Their sections run
/// before BEGIN TRANSACTION or after COMMIT, and the header says so.
///
/// New sections are added to <see cref="Sections"/> with the object kinds they handle.
/// </summary>
public static class DeploymentScriptBuilder
{
    /// <summary>Output of one section generator.</summary>
    internal sealed record SectionOutput(
        string Sql,
        IReadOnlyList<ObjectKey> Included,
        IReadOnlyList<SkippedObject> Skipped,
        bool HadCycle = false,
        IReadOnlyList<ObjectKey>? OutOfScope = null,
        IReadOnlyList<GatedAction>? HeldBack = null,
        IReadOnlyList<GatedAction>? Gated = null);

    /// <summary>What a section gets besides the comparison.</summary>
    internal sealed record SectionContext(
        DeploymentOptions Options,
        Func<GatedAction, bool>? HoldBack,
        IReadOnlySet<ObjectKind> HandledKinds,
        IReadOnlySet<ObjectKey> IncludedSoFar);

    private static readonly IReadOnlySet<ObjectKind> NoKinds = new HashSet<ObjectKind>();

    /// <param name="Title">Comment line above the section in the script.</param>
    /// <param name="Kinds">Object kinds the section handles. Anything no section handles is out of scope.</param>
    internal sealed record ScriptSection(
        string Title,
        DeploymentSection Section,
        IReadOnlySet<ObjectKind> Kinds,
        Func<CompareResult, SectionContext, SectionOutput> Write,
        SectionPhase Phase = SectionPhase.InTransaction);

    internal static readonly IReadOnlyList<ScriptSection> Sections =
    [
        new("Full-text indexes that are rebuilt", DeploymentSection.Tables, NoKinds, FullTextBefore, SectionPhase.BeforeTransaction),
        new("New schemas", DeploymentSection.Schemas, new HashSet<ObjectKind> { ObjectKind.Schema }, NewSchemas),
        new("Users and roles", DeploymentSection.Security, RoleScriptGenerator.HandledKinds, Principals),
        new("Types, sequences, synonyms and partitioning", DeploymentSection.Types, TypeScriptGenerator.HandledKinds, Types),
        new("Removed views", DeploymentSection.Modules, NoKinds, RemovedViews),
        new("Functions used by tables", DeploymentSection.Modules, NoKinds, TableFunctions),
        new("Tables", DeploymentSection.Tables, new HashSet<ObjectKind> { ObjectKind.Table }, Tables),
        new("Removed and changed plan guides", DeploymentSection.Settings, new HashSet<ObjectKind> { ObjectKind.PlanGuide }, PlanGuideDrops),
        new("Modules", DeploymentSection.Modules, ModuleScriptGenerator.HandledKinds, Modules),
        new("Plan guides", DeploymentSection.Settings, new HashSet<ObjectKind> { ObjectKind.PlanGuide }, PlanGuides),
        new("Permissions", DeploymentSection.Permissions, NoKinds, Permissions),
        new("Extended properties", DeploymentSection.Permissions, NoKinds, ExtendedProperties),
        new("Removed types, sequences, synonyms and partitioning", DeploymentSection.Types, TypeScriptGenerator.HandledKinds, RemovedTypes),
        new("Removed users and roles", DeploymentSection.Security, RoleScriptGenerator.HandledKinds, RemovedPrincipals),
        new("Removed schemas", DeploymentSection.Schemas, new HashSet<ObjectKind> { ObjectKind.Schema }, RemovedSchemas),
        new("Full-text catalogs, stoplists and indexes", DeploymentSection.Tables, FullTextScriptGenerator.HandledKinds, FullTextAfter, SectionPhase.AfterTransaction),
        new("Database scoped configuration", DeploymentSection.Settings, new HashSet<ObjectKind> { ObjectKind.Database }, ScopedConfiguration, SectionPhase.AfterTransaction),
    ];

    // The lookahead also accepts a carriage return, so scripts with Windows line endings get the guard too.
    private static readonly Regex GoLine = new(@"^[ \t]*GO[ \t]*(?=\r?$)", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    /// <summary>
    /// Indexes on computed columns, filtered and XML indexes and indexed views can only be created
    /// with these settings (Msg 1934). sqlcmd connects with QUOTED_IDENTIFIER OFF, so the script
    /// does not rely on the client.
    /// </summary>
    private static readonly string SessionSettings =
        $"SET ANSI_NULLS ON;{Environment.NewLine}SET QUOTED_IDENTIFIER ON;{Environment.NewLine}GO{Environment.NewLine}";

    private const string Guard = "IF @@TRANCOUNT = 0 SET NOEXEC ON;";

    public static DeploymentScript Build(CompareResult result, DeploymentOptions? options = null)
    {
        options ??= DeploymentOptions.Default;
        var comparer = ObjectKeyComparer.CaseInsensitive;

        var selected = Select(result, options, out var excluded);
        var selectedKeys = new HashSet<ObjectKey>(selected.Differences.Select(d => d.Key), comparer);

        // Safe mode holds back what the risk analysis rates as data loss or a certain failure.
        // A removed schema is not a risk here: its drop is only written once it is empty.
        var risks = DeploymentRiskAnalyzer.Analyze(result, options.RowCounts)
            .Where(r => r.Table.Kind != ObjectKind.Schema && selectedKeys.Contains(r.Table))
            .ToList();
        var risky = new HashSet<string>(
            risks.SelectMany(r => r.Findings.Where(f => IsHoldWorthy(r, f)).Select(f => StepKey(r.Table, f.Column))),
            StringComparer.OrdinalIgnoreCase);
        Func<GatedAction, bool>? holdBack = options.AllowDataLoss ? null : a => risky.Contains(StepKey(a.Table, a.Column));

        var handled = new HashSet<ObjectKind>(Sections.SelectMany(s => s.Kinds));
        var included = new List<ObjectKey>();
        var includedSet = new HashSet<ObjectKey>(comparer);
        var skipped = new List<SkippedObject>();
        var outOfScope = new List<ObjectKey>();
        var held = new List<GatedAction>();
        var gated = new List<GatedAction>();
        var hadCycle = false;

        var before = new StringBuilder();
        var body = new StringBuilder(16384);
        var after = new StringBuilder();
        foreach (var section in Sections)
        {
            var output = section.Write(selected, new SectionContext(options, holdBack, handled, includedSet));
            if (output.Sql.Length > 0)
            {
                var target = section.Phase switch
                {
                    SectionPhase.BeforeTransaction => before,
                    SectionPhase.AfterTransaction => after,
                    _ => body,
                };
                target.AppendLine($"-- {section.Title}{(section.Phase == SectionPhase.InTransaction ? string.Empty : ", outside the transaction")}");
                target.AppendLine();
                target.Append(section.Phase == SectionPhase.InTransaction
                    ? GoLine.Replace(output.Sql.TrimEnd(), "GO" + Environment.NewLine + Guard + Environment.NewLine + "GO")
                    : output.Sql.TrimEnd());
                target.AppendLine();
                target.AppendLine();
            }

            foreach (var key in output.Included)
                if (includedSet.Add(key)) included.Add(key);
            skipped.AddRange(output.Skipped);
            outOfScope.AddRange(output.OutOfScope ?? []);
            held.AddRange(output.HeldBack ?? []);
            gated.AddRange(output.Gated ?? []);
            hadCycle |= output.HadCycle;
        }

        var heldKeys = new HashSet<string>(held.Select(a => StepKey(a.Table, a.Column)), StringComparer.OrdinalIgnoreCase);
        var dataLossSteps = gated.Where(a => risky.Contains(StepKey(a.Table, a.Column)) && !heldKeys.Contains(StepKey(a.Table, a.Column))).ToList();
        var remainingRisks = risks.Select(r => WithoutHeld(r, heldKeys)).ToList();
        var (blockingCount, warning) = DeploymentWarning.Render(remainingRisks.Where(r => r.WillBlock).Select(r => (r, result.Target.Database)));

        var script = new DeploymentScript
        {
            Sql = string.Empty,
            Included = included,
            Skipped = skipped,
            OutOfScope = outOfScope,
            Excluded = excluded,
            HeldBack = held,
            DataLossSteps = dataLossSteps,
            Risks = remainingRisks,
            BlockingCount = blockingCount,
            HadDependencyCycle = hadCycle,
            HasStepsOutsideTransaction = before.Length > 0 || after.Length > 0,
        };

        var statements = before.Length + body.Length + after.Length;
        if (statements == 0 && held.Count == 0 && skipped.Count == 0 && outOfScope.Count == 0) return script;

        var sql = new StringBuilder(statements + 4096);
        sql.Append(DeploymentHeader.Comment(result, options, script));
        if (warning.Length > 0) sql.AppendLine().Append(warning);
        sql.AppendLine();
        if (statements > 0 && options.UseTargetDatabase)
            sql.Append(DeploymentHeader.UseDatabase(result.Target.Database)).AppendLine();
        if (statements > 0) sql.Append(SessionSettings).AppendLine();
        sql.Append(before);
        if (body.Length > 0)
        {
            sql.AppendLine("SET XACT_ABORT ON;");
            sql.AppendLine("SET NOCOUNT ON;");
            sql.AppendLine("GO");
            sql.AppendLine();
            sql.AppendLine("BEGIN TRANSACTION;");
            sql.AppendLine("GO");
            sql.AppendLine();
            sql.Append(body);
            sql.AppendLine("IF @@TRANCOUNT > 0 COMMIT TRANSACTION;");
            sql.AppendLine("GO");
            sql.AppendLine();
        }
        sql.Append(after);
        if (body.Length > 0)
        {
            sql.AppendLine("SET NOEXEC OFF;");
            sql.AppendLine("GO");
        }

        return script with { Sql = sql.ToString() };
    }

    /// <summary>
    /// Keeps the selected differences. A new schema that a selected new object lives in is kept as
    /// well, unless it was excluded by name, because the object could not be created without it.
    /// </summary>
    private static CompareResult Select(CompareResult result, DeploymentOptions options, out List<ObjectKey> excluded)
    {
        excluded = [];
        if (options.Include is null && options.Exclude is null) return result;

        bool Wanted(ObjectKey key) =>
            (options.Include?.Contains(key) ?? true) && !(options.Exclude?.Contains(key) ?? false);

        var kept = result.Differences.Where(d => Wanted(d.Key)).ToList();
        var keptSet = new HashSet<ObjectDiff>(kept, ReferenceEqualityComparer.Instance);

        var neededSchemas = kept
            .Where(d => d.Kind == DiffKind.Added && d.Key.Kind != ObjectKind.Schema)
            .Select(d => d.Key.Schema)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var diff in result.Differences)
        {
            if (diff.Key.Kind == ObjectKind.Schema && diff.Kind == DiffKind.Added && !keptSet.Contains(diff)
                && neededSchemas.Contains(diff.Key.Name) && !(options.Exclude?.Contains(diff.Key) ?? false)
                && keptSet.Add(diff))
                kept.Add(diff);
        }

        excluded.AddRange(result.Differences.Where(d => !keptSet.Contains(d)).Select(d => d.Key));
        return With(result, kept);
    }

    private static CompareResult With(CompareResult result, List<ObjectDiff> differences) => new()
    {
        Source = result.Source,
        Target = result.Target,
        Differences = differences,
        EqualCount = result.EqualCount,
        CompareTime = result.CompareTime,
    };

    /// <summary>Data loss, or a block that is certain on a table that has rows or may have them.</summary>
    private static bool IsHoldWorthy(TableRisk risk, RiskFinding finding) =>
        finding.Risk == DeploymentRisk.DataLoss
        || (finding.Risk == DeploymentRisk.BlockedIfNotEmpty && !finding.Conditional && risk.TargetRowCount is null or > 0);

    private static string StepKey(ObjectKey table, string column) => $"{table.Schema}\u001f{table.Name}\u001f{column}";

    private static TableRisk WithoutHeld(TableRisk risk, HashSet<string> heldKeys)
    {
        var findings = risk.Findings.Where(f => !heldKeys.Contains(StepKey(risk.Table, f.Column))).ToList();
        if (findings.Count == risk.Findings.Count) return risk;
        var level = findings.Count == 0 ? DeploymentRisk.Safe : findings.Max(f => f.Risk);
        return risk with { Risk = level, Findings = findings };
    }

    // Sections

    private static SectionOutput NewSchemas(CompareResult result, SectionContext context)
    {
        var script = ModuleScriptGenerator.Generate(result, new ScriptOptions
        {
            WrapInTransaction = false,
            SchemasOnly = true,
        });
        return new SectionOutput(script.Sql, script.Included, script.Skipped);
    }

    private static SectionOutput Types(CompareResult result, SectionContext context)
    {
        var script = TypeScriptGenerator.Generate(result, new TypeScriptOptions
        {
            RecreateChangedTableTypes = context.Options.RecreateChangedTableTypes,
            Part = TypeScriptPart.CreatesAndChanges,
        });
        return new SectionOutput(script.Sql, script.Included, script.Skipped);
    }

    private static SectionOutput RemovedTypes(CompareResult result, SectionContext context)
    {
        var script = TypeScriptGenerator.Generate(result, new TypeScriptOptions
        {
            IncludeDrops = context.Options.IncludeDrops && context.Options.DropRemovedTypes,
            IncludeOtherDrops = context.Options.IncludeDrops,
            Part = TypeScriptPart.Drops,
        });
        return new SectionOutput(script.Sql, script.Included, script.Skipped);
    }

    private static SectionOutput Principals(CompareResult result, SectionContext context)
    {
        var script = RoleScriptGenerator.Generate(result);
        return new SectionOutput(script.Sql, script.Included, script.Skipped);
    }

    private static SectionOutput RemovedPrincipals(CompareResult result, SectionContext context)
    {
        var script = RoleScriptGenerator.GenerateDrops(result, new RoleScriptOptions { IncludeDrops = context.Options.IncludeDrops });
        return new SectionOutput(script.Sql, script.Included, script.Skipped);
    }

    private static SectionOutput PlanGuideDrops(CompareResult result, SectionContext context)
    {
        var script = SettingsScriptGenerator.PlanGuideDrops(result, context.Options.IncludeDrops);
        return new SectionOutput(script.Sql, script.Included, script.Skipped);
    }

    private static SectionOutput PlanGuides(CompareResult result, SectionContext context)
    {
        var script = SettingsScriptGenerator.PlanGuides(result);
        return new SectionOutput(script.Sql, script.Included, script.Skipped);
    }

    private static SectionOutput Permissions(CompareResult result, SectionContext context)
    {
        var script = PermissionScriptGenerator.Generate(result, context.IncludedSoFar);
        return new SectionOutput(script.Sql, script.Included, script.Skipped);
    }

    private static SectionOutput ExtendedProperties(CompareResult result, SectionContext context)
    {
        var script = ExtendedPropertyScriptGenerator.Generate(result, context.IncludedSoFar);
        return new SectionOutput(script.Sql, script.Included, script.Skipped);
    }

    private static SectionOutput FullTextBefore(CompareResult result, SectionContext context)
    {
        var script = FullTextScriptGenerator.Before(result);
        return new SectionOutput(script.Sql, script.Included, script.Skipped);
    }

    private static SectionOutput FullTextAfter(CompareResult result, SectionContext context)
    {
        var script = FullTextScriptGenerator.After(result, context.Options.IncludeDrops);
        return new SectionOutput(script.Sql, script.Included, script.Skipped);
    }

    private static SectionOutput ScopedConfiguration(CompareResult result, SectionContext context)
    {
        var script = SettingsScriptGenerator.ScopedConfiguration(result);
        return new SectionOutput(script.Sql, script.Included, script.Skipped);
    }

    private static SectionOutput Tables(CompareResult result, SectionContext context)
    {
        var script = TableScriptGenerator.Generate(result, new TableScriptOptions
        {
            IncludeDrops = context.Options.IncludeDrops,
            ValidateNewConstraints = context.Options.ValidateNewConstraints,
            HoldBack = context.HoldBack,
        });
        return new SectionOutput(script.Sql, script.Included, script.Skipped, script.HadDependencyCycle,
            HeldBack: script.HeldBack, Gated: script.DataLossActions);
    }

    /// <summary>
    /// A computed column, CHECK or DEFAULT constraint can call a scalar function. SQL Server looks the
    /// function up when the table is created, so a new one has to exist before the tables (Msg 4121).
    /// </summary>
    private static SectionOutput TableFunctions(CompareResult result, SectionContext context)
    {
        var needed = FunctionsUsedByTables(result);
        if (needed.Count == 0) return new SectionOutput(string.Empty, [], []);
        var script = ModuleScriptGenerator.Generate(
            With(result, result.Differences.Where(d => needed.Contains(d.Key)).ToList()), ModuleOptions(context));

        // The session settings of the last function must not reach the tables that follow.
        var sql = script.Sql.Contains("SET QUOTED_IDENTIFIER OFF;", StringComparison.Ordinal)
                  || script.Sql.Contains("SET ANSI_NULLS OFF;", StringComparison.Ordinal)
            ? script.Sql + SessionSettings
            : script.Sql;
        return new SectionOutput(sql, script.Included, script.Skipped, script.HadDependencyCycle);
    }

    /// <summary>New functions that a new or changed table refers to, with the new functions those call.</summary>
    private static HashSet<ObjectKey> FunctionsUsedByTables(CompareResult result)
    {
        var comparer = ObjectKeyComparer.CaseInsensitive;
        var candidates = result.Differences
            .Where(d => d.Kind == DiffKind.Added && d.Key.Kind is ObjectKind.ScalarFunction
                or ObjectKind.InlineTableFunction or ObjectKind.TableFunction)
            .Select(d => d.Key)
            .ToHashSet(comparer);
        var needed = new HashSet<ObjectKey>(comparer);
        if (candidates.Count == 0) return needed;

        var pending = new Stack<ObjectKey>(result.Differences
            .Where(d => d.Key.Kind == ObjectKind.Table && d.Kind is DiffKind.Added or DiffKind.Changed)
            .Select(d => d.Key));
        while (pending.TryPop(out var key))
            foreach (var reference in result.Source.References.GetValueOrDefault(key) ?? [])
                if (candidates.Contains(reference) && needed.Add(reference)) pending.Push(reference);
        return needed;
    }

    /// <summary>
    /// A view WITH SCHEMABINDING blocks dropping and altering the tables it reads (Msg 3729), so removed
    /// views go before the tables. A view that a function reads stays in the module section, which
    /// drops the function first.
    /// </summary>
    private static SectionOutput RemovedViews(CompareResult result, SectionContext context)
    {
        var early = ViewsDroppedEarly(result, context.Options);
        if (early.Count == 0) return new SectionOutput(string.Empty, [], []);
        var script = ModuleScriptGenerator.Generate(
            With(result, result.Differences.Where(d => early.Contains(d.Key)).ToList()), ModuleOptions(context));
        return new SectionOutput(script.Sql, script.Included, script.Skipped, script.HadDependencyCycle);
    }

    private static HashSet<ObjectKey> ViewsDroppedEarly(CompareResult result, DeploymentOptions options)
    {
        var comparer = ObjectKeyComparer.CaseInsensitive;
        if (!options.IncludeDrops) return new HashSet<ObjectKey>(comparer);

        // Views that a function reads, directly or through another view.
        var blocked = new HashSet<ObjectKey>(comparer);
        var pending = new Stack<ObjectKey>(result.Target.References.Keys.Where(k => k.Kind
            is ObjectKind.ScalarFunction or ObjectKind.InlineTableFunction or ObjectKind.TableFunction));
        while (pending.TryPop(out var key))
            foreach (var reference in result.Target.References.GetValueOrDefault(key) ?? [])
                if (reference.Kind == ObjectKind.View && blocked.Add(reference)) pending.Push(reference);

        return result.Differences
            .Where(d => d.Kind == DiffKind.Removed && d.Key.Kind == ObjectKind.View && !blocked.Contains(d.Key))
            .Select(d => d.Key)
            .ToHashSet(comparer);
    }

    private static ScriptOptions ModuleOptions(SectionContext context) => new()
    {
        WrapInTransaction = false,
        IncludeDrops = context.Options.IncludeDrops,
        CreateMissingSchemas = false,
        TablesHandledElsewhere = true,
        HandledElsewhere = new HashSet<ObjectKind>(context.HandledKinds),
    };

    private static SectionOutput Modules(CompareResult result, SectionContext context)
    {
        var written = FunctionsUsedByTables(result);
        written.UnionWith(ViewsDroppedEarly(result, context.Options));
        var rest = With(result, result.Differences
            .Where(d => d.Key.Kind != ObjectKind.Schema && !written.Contains(d.Key)).ToList());
        var script = ModuleScriptGenerator.Generate(rest, ModuleOptions(context));
        var outOfScope = script.OutOfScope.Where(k => !context.HandledKinds.Contains(k.Kind)).ToList();
        return new SectionOutput(script.Sql, script.Included, script.Skipped, script.HadDependencyCycle, outOfScope);
    }

    /// <summary>
    /// Removed schemas go last. DROP SCHEMA fails while the schema holds anything, so a schema is
    /// only dropped when every object it holds on the target is dropped earlier in this script.
    /// </summary>
    private static SectionOutput RemovedSchemas(CompareResult result, SectionContext context)
    {
        var removed = result.Differences.Where(d => d.Key.Kind == ObjectKind.Schema && d.Kind == DiffKind.Removed).ToList();
        if (removed.Count == 0 || !context.Options.IncludeDrops)
            return new SectionOutput(string.Empty, [], [], OutOfScope: removed.Select(d => d.Key).ToList());

        var dropped = result.Differences
            .Where(d => d.Kind == DiffKind.Removed && context.IncludedSoFar.Contains(d.Key))
            .Select(d => d.Key)
            .ToHashSet(ObjectKeyComparer.CaseInsensitive);

        var droppable = new List<ObjectDiff>();
        var skipped = new List<SkippedObject>();
        foreach (var diff in removed)
        {
            var remaining = result.Target.Objects.Keys.Count(k =>
                k.Kind != ObjectKind.Schema
                && string.Equals(k.Schema, diff.Key.Name, StringComparison.OrdinalIgnoreCase)
                && !dropped.Contains(k));
            if (remaining == 0) droppable.Add(diff);
            else skipped.Add(new SkippedObject(diff.Key,
                $"the schema still holds {remaining} {(remaining == 1 ? "object" : "objects")} this script does not " +
                "drop, and DROP SCHEMA only works on an empty schema"));
        }

        var script = ModuleScriptGenerator.Generate(With(result, droppable), new ScriptOptions
        {
            WrapInTransaction = false,
            IncludeDrops = true,
            CreateMissingSchemas = false,
        });
        return new SectionOutput(script.Sql, script.Included, [.. script.Skipped, .. skipped]);
    }
}
