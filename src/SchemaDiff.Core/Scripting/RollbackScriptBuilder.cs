using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Scripting;

/// <summary>
/// The script that turns a deployed target back into the target as it was before. It is built in
/// the reverse direction: the original target is the source, and the state the target has after
/// the deployment is the target. That state is worked out from the deployment itself, so only
/// what the deployment really changed is reversed. Steps that safe mode held back, objects left
/// out by the selection and objects a generator skipped stay as they are on both sides.
///
/// The rollback restores the schema, not the data. A column or a table the deployment added is
/// dropped again together with whatever was written into it, so data loss is allowed here. A
/// column the deployment dropped comes back empty.
/// </summary>
public static class RollbackScriptBuilder
{
    public const string Title = "SchemaDiff rollback script";

    /// <param name="result">The comparison the deployment was built from.</param>
    /// <param name="deployment">The deployment script as it was generated.</param>
    /// <param name="options">
    /// Options for the rollback script. Data loss is always allowed and the selection is ignored,
    /// because the rollback has to reverse exactly what the deployment did.
    /// </param>
    public static DeploymentScript Build(CompareResult result, DeploymentScript deployment, DeploymentOptions? options = null)
    {
        var reverse = SchemaComparer.Compare(result.Target, ExpectedState(result, deployment));
        return DeploymentScriptBuilder.Build(reverse, (options ?? DeploymentOptions.Default) with
        {
            AllowDataLoss = true,
            DropRemovedTypes = true,
            Include = null,
            Exclude = null,
            RowCounts = null,
            Title = Title,
        });
    }

    /// <summary>
    /// The target as it is after the deployment ran: every object the deployment included in its
    /// source version, dropped objects gone, everything else as it was. A table with held back
    /// steps keeps the columns those steps would have changed.
    /// </summary>
    public static DatabaseSnapshot ExpectedState(CompareResult result, DeploymentScript deployment)
    {
        var comparer = ObjectKeyComparer.CaseInsensitive;
        var objects = new Dictionary<ObjectKey, ObjectSnapshot>(result.Target.Objects, comparer);
        var references = new Dictionary<ObjectKey, List<ObjectKey>>(result.Target.References, comparer);
        var diffs = result.Differences.ToDictionary(d => d.Key, comparer);
        var heldByTable = deployment.HeldBack.ToLookup(a => a.Table, comparer);

        foreach (var key in deployment.Included)
        {
            if (!diffs.TryGetValue(key, out var diff)) continue;

            switch (diff.Kind)
            {
                case DiffKind.Removed:
                    objects.Remove(key);
                    references.Remove(key);
                    break;

                case DiffKind.Added:
                case DiffKind.Changed:
                    var source = result.Source.Objects[key];
                    objects[key] = heldByTable[key].Any() && result.Target.Objects.TryGetValue(key, out var before)
                        ? WithHeldColumns(source, before, heldByTable[key])
                        : source;
                    if (result.Source.References.TryGetValue(key, out var sourceReferences)) references[key] = sourceReferences;
                    else references.Remove(key);
                    break;
            }
        }

        return new DatabaseSnapshot
        {
            Server = result.Target.Server,
            Database = result.Target.Database,
            Objects = objects,
            Report = result.Target.Report,
            IgnoredColumnOrder = result.Target.IgnoredColumnOrder,
            IgnoredCollation = result.Target.IgnoredCollation,
            CaseSensitiveNames = result.Target.CaseSensitiveNames,
            CaseSensitiveColumnNames = result.Target.CaseSensitiveColumnNames,
            References = references,
        };
    }

    /// <summary>
    /// The source version of a changed table, with the columns of held back steps as they still
    /// are on the target: a column whose drop was held back stays, a held back ALTER keeps the old
    /// definition and a NOT NULL column that was not added is missing.
    /// </summary>
    private static ObjectSnapshot WithHeldColumns(ObjectSnapshot source, ObjectSnapshot target, IEnumerable<GatedAction> held)
    {
        var columns = (source.Columns ?? []).ToList();
        var targetColumns = (target.Columns ?? []).ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var action in held)
        {
            var index = columns.FindIndex(c => string.Equals(c.Name, action.Column, StringComparison.OrdinalIgnoreCase));
            var original = targetColumns.GetValueOrDefault(action.Column);

            if (index >= 0 && original is not null) columns[index] = original;      // ALTER held back
            else if (index >= 0) columns.RemoveAt(index);                           // ADD held back
            else if (original is not null) columns.Add(original);                   // DROP held back
        }

        var copy = new ObjectSnapshot
        {
            Key = source.Key,
            Hash = source.Hash,
            ModifyDate = source.ModifyDate,
            Canonical = source.Canonical,
            Incomparable = source.Incomparable,
            IncomparableReason = source.IncomparableReason,
            Columns = columns,
            RowCount = target.RowCount,
            IsDisabled = source.IsDisabled,
            DisplayScript = source.DisplayScript,
            UsesAnsiNulls = source.UsesAnsiNulls,
            UsesQuotedIdentifier = source.UsesQuotedIdentifier,
            Parent = source.Parent,
            IndexDefinitions = source.IndexDefinitions,
            Placement = source.Placement,
            CheckDefinitions = source.CheckDefinitions,
            ForeignKeyDefinitions = source.ForeignKeyDefinitions,
            StatisticsDefinitions = source.StatisticsDefinitions,
            FullTextIndex = source.FullTextIndex,
            DependentModules = source.DependentModules,
            Stopwords = source.Stopwords,
            XmlIndexes = source.XmlIndexes,
            SpatialIndexes = source.SpatialIndexes,
        };
        foreach (var (part, hash) in source.Parts) copy.Parts[part] = hash;
        foreach (var (part, text) in source.PartCanonical) copy.PartCanonical[part] = text;
        return copy;
    }
}
