using System.Globalization;
using System.Text;
using SchemaDiff.Core.Model;
using static SchemaDiff.Core.Scripting.SqlName;

namespace SchemaDiff.Core.Scripting;

/// <summary>Statements for the full-text index of a table and for full-text catalogs and stoplists.</summary>
internal static class FullTextScript
{
    public static string Create(string qualified, FullTextIndexDefinition index)
    {
        var columns = index.Columns.Select(c =>
        {
            var sb = new StringBuilder(Id(c.Column));
            if (c.TypeColumn is not null) sb.Append(" TYPE COLUMN ").Append(Id(c.TypeColumn));
            // LCID 0 means the server default. Writing it would tie the script to one server.
            if (c.LanguageId != 0) sb.Append(" LANGUAGE ").Append(c.LanguageId.ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        });

        return $"CREATE FULLTEXT INDEX ON {qualified} ({string.Join(", ", columns)}) " +
               $"KEY INDEX {Id(index.KeyIndexName)} ON {Id(index.CatalogName)} " +
               $"WITH (CHANGE_TRACKING = {index.ChangeTracking}, STOPLIST = {Stoplist(index.Stoplist)});";
    }

    public static string Drop(string qualified) => $"DROP FULLTEXT INDEX ON {qualified};";

    public static string SetEnabled(string qualified, bool enabled) =>
        $"ALTER FULLTEXT INDEX ON {qualified} {(enabled ? "ENABLE" : "DISABLE")};";

    public static string DropCatalog(string name) => $"DROP FULLTEXT CATALOG {Id(name)};";

    public static string DropStoplist(string name) => $"DROP FULLTEXT STOPLIST {Id(name)};";

    public static string Stopword(string stoplist, StopwordDefinition word, bool add) =>
        $"ALTER FULLTEXT STOPLIST {Id(stoplist)} {(add ? "ADD" : "DROP")} " +
        $"N'{Literal(word.Word)}' LANGUAGE {word.LanguageId.ToString(CultureInfo.InvariantCulture)};";

    /// <summary>OFF and SYSTEM are keywords, any other stoplist is a name.</summary>
    private static string Stoplist(string stoplist) => stoplist is "OFF" or "SYSTEM" ? stoplist : Id(stoplist);
}
