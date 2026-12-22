using System.Text.RegularExpressions;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Cli;

/// <summary>
/// One entry of <c>--include</c> or <c>--exclude</c>: <c>[Kind:]name</c> or <c>[Kind:]schema.name</c>.
///
/// <list type="bullet">
/// <item><c>dbo.Customer</c> is every object named Customer in schema dbo, whatever its kind.</item>
/// <item><c>Customer</c> without a schema matches that name in any schema, and single part names
/// such as schemas, roles and users.</item>
/// <item><c>Table:dbo.Customer</c> or <c>Procedure:sales.*</c> also restrict the kind. The kind is the
/// SSDT name (<c>Table</c>, <c>View</c>, <c>Procedure</c>, <c>Scalar Function</c> ...) with or
/// without spaces, in any casing.</item>
/// <item><c>*</c> and <c>?</c> are wildcards. <c>[dbo].[Order.Lines]</c> brackets a name that contains a dot.</item>
/// </list>
///
/// Matching ignores case, like SQL Server with its default collation.
/// </summary>
internal sealed class ObjectPattern
{
    private readonly Regex? _schema;
    private readonly Regex _name;

    private ObjectPattern(string text, ObjectKind? kind, Regex? schema, Regex name)
    {
        Text = text;
        Kind = kind;
        _schema = schema;
        _name = name;
    }

    public string Text { get; }

    public ObjectKind? Kind { get; }

    public bool Matches(ObjectKey key)
    {
        if (Kind is { } kind && key.Kind != kind) return false;
        if (_schema is null) return _name.IsMatch(key.Name);
        return _schema.IsMatch(key.Schema) && _name.IsMatch(key.Name);
    }

    /// <summary>A comma separated list of patterns. Throws <see cref="ArgumentException"/> with a message for the user.</summary>
    public static IReadOnlyList<ObjectPattern> ParseList(string text)
    {
        var patterns = SplitOutsideBrackets(text, ',')
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .Select(Parse)
            .ToList();
        if (patterns.Count == 0) throw new ArgumentException("an object pattern list must name at least one object.");
        return patterns;
    }

    public static ObjectPattern Parse(string text)
    {
        ObjectKind? kind = null;
        var rest = text;

        var colon = IndexOutsideBrackets(text, ':');
        if (colon >= 0)
        {
            var label = text[..colon].Trim();
            var resolved = ObjectKindLabels.Resolve(label);
            if (label.Length == 0 || label.All(char.IsAsciiDigit) || resolved is ObjectKind.Unknown or ObjectKind.Database)
                throw new ArgumentException($"'{label}' in '{text}' is not an object kind. Use Table, View, Procedure and so on.");
            kind = resolved;
            rest = text[(colon + 1)..].Trim();
        }

        var parts = SplitOutsideBrackets(rest, '.').Select(Unbracket).ToList();
        if (parts.Count is 0 or > 2 || parts.Any(p => p.Length == 0))
            throw new ArgumentException($"'{text}' is not an object name. Use name, schema.name or Kind:schema.name.");

        return parts.Count == 1
            ? new ObjectPattern(text, kind, null, Wildcard(parts[0]))
            : new ObjectPattern(text, kind, Wildcard(parts[0]), Wildcard(parts[1]));
    }

    private static Regex Wildcard(string value) =>
        new("^" + Regex.Escape(value).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string Unbracket(string part)
    {
        var trimmed = part.Trim();
        return trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']'
            ? trimmed[1..^1].Replace("]]", "]")
            : trimmed;
    }

    private static int IndexOutsideBrackets(string text, char separator)
    {
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '[') depth++;
            else if (text[i] == ']' && depth > 0) depth--;
            else if (text[i] == separator && depth == 0) return i;
        }
        return -1;
    }

    private static List<string> SplitOutsideBrackets(string text, char separator)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '[') depth++;
            else if (text[i] == ']' && depth > 0) depth--;
            else if (text[i] == separator && depth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }
        parts.Add(text[start..]);
        return parts;
    }
}

/// <summary>Turns <c>--include</c> and <c>--exclude</c> into the key sets of <c>DeploymentOptions</c> for one comparison.</summary>
internal static class ObjectSelection
{
    /// <returns>The keys of the differences that match, or null when no pattern was given.</returns>
    public static ISet<ObjectKey>? Resolve(CompareResult result, IReadOnlyList<ObjectPattern> patterns)
    {
        if (patterns.Count == 0) return null;
        return result.Differences
            .Select(d => d.Key)
            .Where(key => patterns.Any(p => p.Matches(key)))
            .ToHashSet(ObjectKeyComparer.CaseInsensitive);
    }
}
