using System.Text;
using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Scripting;

public enum ScriptDirection
{
    /// <summary>The source version is deployed to the target. The default for every object.</summary>
    SourceToTarget = 0,

    /// <summary>The target version is deployed back to the source.</summary>
    TargetToSource = 1,
}

/// <param name="Sql">Both sections in one file, forward first.</param>
/// <param name="Forward">Objects deployed from the source to the target.</param>
/// <param name="Reverse">Objects deployed from the target back to the source.</param>
public sealed record BidirectionalScript(string Sql, DeploymentScript Forward, DeploymentScript Reverse)
{
    public bool IsEmpty => Forward.IsEmpty && Reverse.IsEmpty;
}

/// <summary>
/// One script that moves some objects from the source to the target and others the other way,
/// chosen per object. The two directions change two different databases, possibly on two
/// servers, so each one is a complete section of its own: its header, its USE and its own
/// transaction. The forward section runs on the target, the reverse section on the source.
/// </summary>
public static class BidirectionalScriptBuilder
{
    public const string ForwardTitle = "SchemaDiff deployment script, source to target section";
    public const string ReverseTitle = "SchemaDiff deployment script, target to source section";

    /// <param name="result">Comparison of the source against the target.</param>
    /// <param name="directions">Direction per object. Objects that are not listed go from the source to the target.</param>
    /// <param name="options">
    /// Options for both sections. Include and Exclude still apply, the direction only decides
    /// which section an object goes into.
    /// </param>
    public static BidirectionalScript Build(
        CompareResult result,
        IReadOnlyDictionary<ObjectKey, ScriptDirection> directions,
        DeploymentOptions? options = null)
    {
        options ??= DeploymentOptions.Default;
        var comparer = ObjectKeyComparer.CaseInsensitive;

        var reverseKeys = new HashSet<ObjectKey>(
            directions.Where(d => d.Value == ScriptDirection.TargetToSource).Select(d => d.Key), comparer);

        var forwardExclude = new HashSet<ObjectKey>(reverseKeys, comparer);
        if (options.Exclude is not null) forwardExclude.UnionWith(options.Exclude);

        var reverseInclude = new HashSet<ObjectKey>(reverseKeys, comparer);
        if (options.Include is not null) reverseInclude.IntersectWith(options.Include);

        var forward = DeploymentScriptBuilder.Build(result, options with
        {
            Exclude = forwardExclude,
            ListExcluded = false,
            Title = ForwardTitle,
        });

        // The reverse section is a comparison in the other direction, so new and removed swap:
        // an object that only the target has is created on the source.
        var reverse = DeploymentScriptBuilder.Build(SchemaComparer.Compare(result.Target, result.Source), options with
        {
            Include = reverseInclude,
            RowCounts = null,
            ListExcluded = false,
            Title = ReverseTitle,
        });

        var sb = new StringBuilder(forward.Sql.Length + reverse.Sql.Length + 512);
        sb.Append(forward.Sql);
        if (reverse.Sql.Length > 0)
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(reverse.Sql);
        }

        return new BidirectionalScript(sb.ToString(), forward, reverse);
    }
}
