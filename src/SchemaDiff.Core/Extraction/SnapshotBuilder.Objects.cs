using System.Globalization;
using System.Text;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Normalization;

namespace SchemaDiff.Core.Extraction;

// Object classes that are not in sys.objects or that have their own catalog views: types,
// partitioning, XML schema collections, plan guides, legacy rules and defaults, full-text
// catalogs and stoplists, DDL triggers and sequences.
internal static partial class SnapshotBuilder
{
    /// <summary>
    /// Alias types are compared by base type and facets. Table types are compared by their columns and
    /// constraints. A table type cannot be altered, so a difference means drop and create, which makes
    /// the list of modules using the type part of the snapshot as well.
    /// </summary>
    private static void AddTypes(
        CatalogSet catalog, Dictionary<int, ObjectKey> keyById,
        Dictionary<ObjectKey, ObjectSnapshot> objects, SnapshotOptions options)
    {
        foreach (var udt in catalog.UserDefinedTypes)
        {
            var key = new ObjectKey(udt.SchemaName, udt.Name, ObjectKind.UserDefinedType);
            var snapshot = new ObjectSnapshot { Key = key, Hash = UInt128.Zero };
            var collation = udt.Collation is not null && !options.IgnoreCollation ? $"|coll={udt.Collation}" : string.Empty;
            SetPart(snapshot, "definition",
                $"udt|base={udt.BaseType}|len={udt.MaxLength.ToString(CultureInfo.InvariantCulture)}" +
                $"|prec={udt.Precision}|scale={udt.Scale}|null={Flag(udt.IsNullable)}{collation}");
            if (options.KeepDisplayScripts)
                snapshot.DisplayScript =
                    $"CREATE TYPE [{udt.SchemaName}].[{udt.Name}] FROM " +
                    $"{RenderFacetType(udt.BaseType, udt.MaxLength, udt.Precision, udt.Scale)} " +
                    $"{(udt.IsNullable ? "NULL" : "NOT NULL")};";
            Finalize(snapshot);
            objects[key] = snapshot;
        }

        var dependentsBy = GroupBy(catalog.TableTypeDependents, d => d.UserTypeId);
        var columnsBy = GroupBy(catalog.TableTypeColumns, c => c.ObjectId);
        var indexesBy = GroupBy(catalog.TableTypeIndexes, i => i.ObjectId);
        var indexColumnsBy = GroupBy(catalog.TableTypeIndexColumns, ic => Pair(ic.ObjectId, ic.IndexId));
        var checksBy = GroupBy(catalog.TableTypeChecks, c => c.ObjectId);
        var columnNames = new Dictionary<long, string>(catalog.TableTypeColumns.Count);
        foreach (var c in catalog.TableTypeColumns) columnNames[Pair(c.ObjectId, c.ColumnId)] = c.Name;

        foreach (var tt in catalog.TableTypes)
        {
            var key = new ObjectKey(tt.SchemaName, tt.Name, ObjectKind.TableType);
            var snapshot = new ObjectSnapshot { Key = key, Hash = UInt128.Zero };
            var columns = columnsBy.GetValueOrDefault(tt.TypeTableObjectId);
            var constraints = BuildTableTypeConstraints(
                tt.TypeTableObjectId, indexesBy, indexColumnsBy, checksBy, columnNames, options);

            snapshot.DependentModules = (dependentsBy.GetValueOrDefault(tt.UserTypeId) ?? [])
                .Select(d => keyById.GetValueOrDefault(d.ObjectId))
                .Where(k => k.Kind != ObjectKind.Unknown)
                .Distinct()
                .OrderBy(k => k.Schema, StringComparer.OrdinalIgnoreCase)
                .ThenBy(k => k.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            SetPart(snapshot, "columns", BuildTableTypeColumns(columns, options));
            SetPart(snapshot, "constraints", string.Join('\n', constraints));
            if (options.KeepDisplayScripts)
                snapshot.DisplayScript = RenderTableType(tt, columns, constraints, options);
            Finalize(snapshot);
            objects[key] = snapshot;
        }
    }

    private static string BuildTableTypeColumns(List<TableTypeColumnRow>? columns, SnapshotOptions options)
    {
        if (columns is null || columns.Count == 0) return string.Empty;

        var ordered = options.IgnoreColumnOrder
            ? columns.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            : columns.OrderBy(c => c.ColumnId);

        var sb = new StringBuilder(columns.Count * 80);
        foreach (var c in ordered)
        {
            var columnName = options.CaseSensitiveColumnNames ? c.Name : c.Name.ToLowerInvariant();
            sb.Append("col|").Append(columnName)
              .Append('|').Append(c.TypeSchema).Append('.').Append(c.TypeName)
              .Append("|len=").Append(c.MaxLength.ToString(CultureInfo.InvariantCulture))
              .Append("|prec=").Append(c.Precision.ToString(CultureInfo.InvariantCulture))
              .Append("|scale=").Append(c.Scale.ToString(CultureInfo.InvariantCulture))
              .Append("|null=").Append(Flag(c.IsNullable));
            if (c.Collation is not null && !options.IgnoreCollation) sb.Append("|coll=").Append(c.Collation);
            if (c.IsIdentity) sb.Append("|identity");
            if (c.IsComputed) sb.Append("|computed");
            if (c.DefaultDefinition is not null) sb.Append("|default=").Append(NormalizeExpression(c.DefaultDefinition, options));
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// PRIMARY KEY, UNIQUE, CHECK and index lines of a table type. The same list is used for the
    /// canonical text and for the CREATE TYPE body, so the two cannot drift apart. Constraint names of
    /// table types are almost always system generated. Leaving them out gives the line SSMS writes.
    /// </summary>
    private static List<string> BuildTableTypeConstraints(
        int objectId,
        Dictionary<int, List<TableTypeIndexRow>> indexesBy,
        Dictionary<long, List<IndexColumnRow>> indexColumnsBy,
        Dictionary<int, List<TableTypeCheckRow>> checksBy,
        Dictionary<long, string> columnNames,
        SnapshotOptions options)
    {
        var lines = new List<string>();

        foreach (var index in indexesBy.GetValueOrDefault(objectId) ?? [])
        {
            var cols = indexColumnsBy.GetValueOrDefault(Pair(objectId, index.IndexId)) ?? [];
            var keys = string.Join(", ", cols
                .Where(c => !c.IsIncluded)
                .OrderBy(c => c.KeyOrdinal)
                .Select(c => $"[{Column(columnNames, objectId, c.ColumnId)}] {(c.IsDescending ? "DESC" : "ASC")}"));
            if (keys.Length == 0) continue;

            var clustered = index.TypeDesc.Contains("CLUSTERED", StringComparison.OrdinalIgnoreCase)
                            && !index.TypeDesc.StartsWith("NON", StringComparison.OrdinalIgnoreCase)
                ? "CLUSTERED" : "NONCLUSTERED";

            if (index.IsPrimaryKey || index.IsUniqueConstraint)
            {
                var named = index.ConstraintName is { } name
                            && !(options.IgnoreSystemNamedConstraints && index.ConstraintIsSystemNamed == true)
                    ? $"CONSTRAINT [{name}] " : string.Empty;
                var kind = index.IsPrimaryKey ? "PRIMARY KEY" : "UNIQUE";
                lines.Add($"{named}{kind} {clustered} ({keys})");
            }
            else if (index.Name is { } name)
            {
                // An inline index of a table type (SQL Server 2014 and later).
                var unique = index.IsUnique ? "UNIQUE " : string.Empty;
                lines.Add($"{unique}INDEX [{name}] {clustered} ({keys})");
            }
        }

        foreach (var check in checksBy.GetValueOrDefault(objectId) ?? [])
        {
            if (check.Definition is null) continue;
            var named = !(options.IgnoreSystemNamedConstraints && check.IsSystemNamed)
                ? $"CONSTRAINT [{check.Name}] " : string.Empty;
            lines.Add($"{named}CHECK {check.Definition}");
        }

        lines.Sort(StringComparer.Ordinal);
        return lines;
    }

    private static string RenderTableType(
        TableTypeRow tt, List<TableTypeColumnRow>? columns, List<string> constraints, SnapshotOptions options)
    {
        var sb = new StringBuilder(256);
        sb.Append("CREATE TYPE [").Append(tt.SchemaName).Append("].[").Append(tt.Name).AppendLine("] AS TABLE (");
        var body = new List<string>();
        foreach (var c in (columns ?? []).OrderBy(c => c.ColumnId))
        {
            var line = new StringBuilder("    [").Append(c.Name).Append("] ")
                .Append(RenderFacetType(c.TypeName, c.MaxLength, c.Precision, c.Scale));
            if (c.Collation is not null && !options.IgnoreCollation) line.Append(" COLLATE ").Append(c.Collation);
            if (c.IsIdentity) line.Append(" IDENTITY");
            line.Append(c.IsNullable ? " NULL" : " NOT NULL");
            if (c.DefaultDefinition is not null) line.Append(" DEFAULT ").Append(c.DefaultDefinition);
            body.Add(line.ToString());
        }

        body.AddRange(constraints.Select(c => "    " + c));

        for (var i = 0; i < body.Count; i++)
            sb.Append(body[i]).AppendLine(i < body.Count - 1 ? "," : string.Empty);

        sb.Append(");");
        return sb.ToString();
    }

    /// <summary>Base type and facets as a T-SQL type: varchar(20), decimal(19,4), datetime2(3) and so on.</summary>
    private static string RenderFacetType(string baseType, short maxLength, byte precision, byte scale)
    {
        var name = baseType.ToLowerInvariant();
        var length = maxLength.ToString(CultureInfo.InvariantCulture);
        return name switch
        {
            "varchar" or "char" or "varbinary" or "binary" => maxLength == -1 ? $"[{name}](max)" : $"[{name}]({length})",
            "nvarchar" or "nchar" => maxLength == -1 ? $"[{name}](max)" : $"[{name}]({maxLength / 2})",
            "decimal" or "numeric" => $"[{name}]({precision},{scale})",
            "datetime2" or "time" or "datetimeoffset" => $"[{name}]({scale})",
            _ => $"[{name}]",
        };
    }

    /// <summary>
    /// Partition functions are compared by input type, range direction and boundary values in order.
    /// Partition schemes are compared by their function and the filegroup of each partition.
    /// </summary>
    private static void AddPartitioning(
        CatalogSet catalog, Dictionary<ObjectKey, ObjectSnapshot> objects, SnapshotOptions options)
    {
        var rangeValuesBy = GroupBy(catalog.PartitionRangeValues, v => v.FunctionId);
        foreach (var pf in catalog.PartitionFunctions)
        {
            var key = new ObjectKey(string.Empty, pf.Name, ObjectKind.PartitionFunction);
            var snapshot = new ObjectSnapshot { Key = key, Hash = UInt128.Zero };
            var bounds = (rangeValuesBy.GetValueOrDefault(pf.FunctionId) ?? [])
                .OrderBy(v => v.BoundaryId).Select(v => v.Value ?? "NULL").ToList();
            SetPart(snapshot, "definition",
                $"pf|type={pf.InputType ?? "-"}|range={(pf.BoundaryOnRight ? "RIGHT" : "LEFT")}" +
                $"|bounds={string.Join(',', bounds)}");
            if (options.KeepDisplayScripts)
                snapshot.DisplayScript = RenderPartitionFunction(
                    pf.Name, pf.InputType, pf.BoundaryOnRight, bounds.Select(v => PartitionLiteral(pf.InputType, v)).ToList());
            Finalize(snapshot);
            objects[key] = snapshot;
        }

        var filesBy = GroupBy(catalog.PartitionSchemeFiles, f => f.SchemeId);
        foreach (var ps in catalog.PartitionSchemes)
        {
            var key = new ObjectKey(string.Empty, ps.Name, ObjectKind.PartitionScheme);
            var snapshot = new ObjectSnapshot { Key = key, Hash = UInt128.Zero };
            var files = (filesBy.GetValueOrDefault(ps.SchemeId) ?? [])
                .OrderBy(f => f.DestinationId).Select(f => f.Filegroup).ToList();
            SetPart(snapshot, "definition", $"ps|function={ps.FunctionName}|files={string.Join(',', files)}");
            if (options.KeepDisplayScripts)
                snapshot.DisplayScript =
                    $"CREATE PARTITION SCHEME [{ps.Name}] AS PARTITION [{ps.FunctionName}] TO (" +
                    $"{string.Join(", ", files.Select(f => $"[{f}]"))});";
            Finalize(snapshot);
            objects[key] = snapshot;
        }
    }

    private static readonly HashSet<string> NumericPartitionTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "int", "bigint", "smallint", "tinyint", "decimal", "numeric",
        "money", "smallmoney", "float", "real", "bit",
    };

    /// <summary>A boundary value as a literal: numbers stay bare, everything else becomes N'...'.</summary>
    private static string PartitionLiteral(string? type, string value)
    {
        if (value == "NULL") return "NULL";
        if (type is not null && NumericPartitionTypes.Contains(type)) return value;
        // Style 126 drops a zero millisecond part. SSMS always writes three digits for datetime.
        if (type is "datetime" or "smalldatetime" && value.Contains('T') && !value.Contains('.'))
            value += ".000";
        return $"N'{value.Replace("'", "''")}'";
    }

    /// <summary>CREATE PARTITION FUNCTION in the form SSMS writes it, long value lists wrapped at about 180 characters.</summary>
    private static string RenderPartitionFunction(string name, string? inputType, bool right, List<string> literals)
    {
        var sb = new StringBuilder("CREATE PARTITION FUNCTION [")
            .Append(name).Append("](").Append(inputType ?? "sql_variant").Append(") AS RANGE ")
            .Append(right ? "RIGHT" : "LEFT").Append(" FOR VALUES (");
        var lineLength = sb.Length;
        for (var i = 0; i < literals.Count; i++)
        {
            var piece = literals[i] + (i < literals.Count - 1 ? ", " : string.Empty);
            if (i > 0 && lineLength + piece.Length > 180)
            {
                sb.Append('\n');
                lineLength = 0;
            }
            sb.Append(piece);
            lineLength += piece.Length;
        }
        return sb.Append(");").ToString();
    }

    /// <summary>
    /// XML schema collections are schema bound. Typed XML columns refer to them by name, so a missing
    /// collection breaks the CREATE TABLE on the target. The namespace list is always compared, the XSD
    /// content only when it could be read.
    /// </summary>
    private static void AddXmlSchemaCollections(
        CatalogSet catalog, Dictionary<ObjectKey, ObjectSnapshot> objects, SnapshotOptions options)
    {
        var namespacesBy = GroupBy(catalog.XmlSchemaNamespaces, n => n.CollectionId);
        var contentBy = catalog.XmlSchemaContents
            .Where(c => c.Content is not null)
            .ToDictionary(c => c.CollectionId, c => c.Content!);

        foreach (var xsc in catalog.XmlSchemaCollections)
        {
            // The built in collection in the sys schema is not a user object.
            if (xsc.SchemaName is "sys") continue;

            var key = new ObjectKey(xsc.SchemaName, xsc.Name, ObjectKind.XmlSchemaCollection);
            var snapshot = new ObjectSnapshot { Key = key, Hash = UInt128.Zero };

            var namespaces = (namespacesBy.GetValueOrDefault(xsc.CollectionId) ?? [])
                .Select(n => n.Namespace).Order(StringComparer.Ordinal).ToList();
            SetPart(snapshot, "definition", $"xmlschema|namespaces={string.Join(',', namespaces)}");

            // A collection whose namespaces stay the same while its content changes is only caught here.
            if (contentBy.TryGetValue(xsc.CollectionId, out var content))
            {
                SetPart(snapshot, "content", content);
                if (options.KeepDisplayScripts)
                    snapshot.DisplayScript =
                        $"CREATE XML SCHEMA COLLECTION [{xsc.SchemaName}].[{xsc.Name}] AS " +
                        $"N'{content.Replace("'", "''")}';";
            }

            Finalize(snapshot);
            objects[key] = snapshot;
        }
    }

    /// <summary>Plan guides have no schema. A module scoped guide refers to its module by name.</summary>
    private static void AddPlanGuides(
        CatalogSet catalog, Dictionary<ObjectKey, ObjectSnapshot> objects, SnapshotOptions options)
    {
        foreach (var pg in catalog.PlanGuides)
        {
            var key = new ObjectKey(string.Empty, pg.Name, ObjectKind.PlanGuide);
            var snapshot = new ObjectSnapshot { Key = key, Hash = UInt128.Zero };
            var scope = pg.ScopeObject is null ? "-" : $"[{pg.ScopeSchema}].[{pg.ScopeObject}]";
            SetPart(snapshot, "definition",
                $"planguide|type={pg.ScopeType}|scope={scope}|batch={pg.ScopeBatch ?? "-"}" +
                $"|params={pg.Parameters ?? "-"}|hints={pg.Hints ?? "-"}|query={pg.QueryText ?? "-"}" +
                $"|disabled={Flag(pg.IsDisabled)}");
            snapshot.IsDisabled = pg.IsDisabled;
            if (options.KeepDisplayScripts) snapshot.DisplayScript = RenderPlanGuide(pg);
            Finalize(snapshot);
            objects[key] = snapshot;
        }
    }

    /// <summary>
    /// A plan guide is created with <c>sp_create_plan_guide</c>, not with DDL. Query text and hints are
    /// free text, so single quotes have to be escaped.
    /// </summary>
    private static string RenderPlanGuide(PlanGuideRow pg)
    {
        var sb = new StringBuilder(512);
        sb.Append("EXEC sp_create_plan_guide").Append('\n')
          .Append("    @name = N'").Append(Quote(pg.Name)).Append("',").Append('\n')
          .Append("    @stmt = N'").Append(Quote(pg.QueryText)).Append("',").Append('\n')
          .Append("    @type = N'").Append(Quote(pg.ScopeType)).Append('\'');

        var moduleOrBatch = pg.ScopeObject is not null ? $"[{pg.ScopeSchema}].[{pg.ScopeObject}]" : pg.ScopeBatch;
        if (moduleOrBatch is not null)
            sb.Append(",\n    @module_or_batch = N'").Append(Quote(moduleOrBatch)).Append('\'');
        if (pg.Parameters is not null)
            sb.Append(",\n    @params = N'").Append(Quote(pg.Parameters)).Append('\'');
        if (pg.Hints is not null)
            sb.Append(",\n    @hints = N'").Append(Quote(pg.Hints)).Append('\'');
        sb.Append(';');

        // A new plan guide is always enabled. Disabling it is a separate call.
        if (pg.IsDisabled)
            sb.Append("\nEXEC sp_control_plan_guide N'DISABLE', N'").Append(Quote(pg.Name)).Append("';");

        return sb.ToString();
    }

    private static string Quote(string? value) => (value ?? string.Empty).Replace("'", "''");

    /// <summary>Legacy CREATE RULE and CREATE DEFAULT objects. Their body is normalized like a module.</summary>
    private static void AddLegacyRulesAndDefaults(
        CatalogSet catalog, Dictionary<ObjectKey, ObjectSnapshot> objects,
        NormalizationOptions norm, SnapshotOptions options)
    {
        foreach (var rd in catalog.LegacyRuleDefaults)
        {
            var key = new ObjectKey(rd.SchemaName, rd.Name, ObjectKind.LegacyRuleDefault);
            var snapshot = new ObjectSnapshot { Key = key, Hash = UInt128.Zero };
            if (rd.Definition is null)
            {
                SetPart(snapshot, "body",
                    MarkIncomparable(snapshot, "definition is NULL, the object is encrypted or VIEW DEFINITION is missing"));
            }
            else
            {
                SetPart(snapshot, "body", TSqlNormalizer.Normalize(rd.Definition, true, norm));
                SetPart(snapshot, "definition", $"legacy|type={rd.Type}");
                if (options.KeepDisplayScripts) snapshot.DisplayScript = rd.Definition;
            }
            Finalize(snapshot);
            objects[key] = snapshot;
        }
    }

    /// <summary>
    /// Full-text stoplists and catalogs are database level objects. Full-text indexes refer to them by
    /// name, so a missing one breaks the CREATE FULLTEXT INDEX on the target.
    /// </summary>
    private static void AddFullTextObjects(
        CatalogSet catalog, Dictionary<ObjectKey, ObjectSnapshot> objects, SnapshotOptions options)
    {
        var wordsBy = GroupBy(catalog.FullTextStopwords, w => w.StoplistId);
        foreach (var sl in catalog.FullTextStoplists)
        {
            var key = new ObjectKey(string.Empty, sl.Name, ObjectKind.FullTextStoplist);
            var snapshot = new ObjectSnapshot { Key = key, Hash = UInt128.Zero };

            var words = (wordsBy.GetValueOrDefault(sl.StoplistId) ?? [])
                .Select(w => new StopwordDefinition(w.Stopword, w.LanguageId))
                .OrderBy(w => w.LanguageId)
                .ThenBy(w => w.Word, StringComparer.Ordinal)
                .ToList();

            // An empty stoplist is a valid object. The part is always written, so "empty stoplist" and
            // "no stoplist" cannot be confused.
            SetPart(snapshot, "definition",
                $"ftstoplist|words={string.Join(',', words.Select(w => $"{w.LanguageId}:{w.Word}"))}");
            snapshot.Stopwords = words;
            if (options.KeepDisplayScripts) snapshot.DisplayScript = RenderStoplist(sl.Name, words);
            Finalize(snapshot);
            objects[key] = snapshot;
        }

        foreach (var ftc in catalog.FullTextCatalogs)
        {
            var key = new ObjectKey(string.Empty, ftc.Name, ObjectKind.FullTextCatalog);
            var snapshot = new ObjectSnapshot { Key = key, Hash = UInt128.Zero };
            SetPart(snapshot, "definition", $"ftcatalog|accent={Flag(ftc.AccentSensitive)}|default={Flag(ftc.IsDefault)}");
            if (options.KeepDisplayScripts)
                snapshot.DisplayScript =
                    $"CREATE FULLTEXT CATALOG [{ftc.Name}]\n    WITH ACCENT_SENSITIVITY = {(ftc.AccentSensitive ? "ON" : "OFF")}" +
                    (ftc.IsDefault ? "\n    AS DEFAULT" : string.Empty) + ";";
            Finalize(snapshot);
            objects[key] = snapshot;
        }
    }

    /// <summary>
    /// A stoplist is created empty and its words are added with separate ALTER statements.
    /// <c>FROM SYSTEM STOPLIST</c> is not used because the system list depends on the server version.
    /// </summary>
    internal static string RenderStoplist(string name, IReadOnlyList<StopwordDefinition> words)
    {
        var lines = new List<string> { $"CREATE FULLTEXT STOPLIST [{name}];" };
        lines.AddRange(words.Select(w => StopwordStatement(name, w, add: true)));
        return string.Join('\n', lines);
    }

    internal static string StopwordStatement(string name, StopwordDefinition word, bool add) =>
        $"ALTER FULLTEXT STOPLIST [{name}] {(add ? "ADD" : "DROP")} " +
        $"N'{word.Word.Replace("'", "''")}' LANGUAGE {word.LanguageId.ToString(CultureInfo.InvariantCulture)};";

    /// <summary>Database level DDL triggers have no schema. They are compared like modules plus their enabled state.</summary>
    private static void AddDdlTriggers(
        CatalogSet catalog, Dictionary<ObjectKey, ObjectSnapshot> objects,
        NormalizationOptions norm, SnapshotOptions options)
    {
        foreach (var dt in catalog.DdlTriggers)
        {
            var key = new ObjectKey(string.Empty, dt.Name, ObjectKind.DdlTrigger);
            var snapshot = new ObjectSnapshot { Key = key, Hash = UInt128.Zero };
            if (dt.Definition is null)
            {
                SetPart(snapshot, "body",
                    MarkIncomparable(snapshot, "definition is NULL, the object is encrypted or VIEW DEFINITION is missing"));
            }
            else
            {
                SetPart(snapshot, "body", TSqlNormalizer.Normalize(dt.Definition, dt.UsesQuotedIdentifier, norm));
                SetPart(snapshot, "setOptions", SetOptions(dt.UsesAnsiNulls, dt.UsesQuotedIdentifier, options));
                SetPart(snapshot, "attributes", $"disabled={Flag(dt.IsDisabled)}");
                snapshot.UsesAnsiNulls = dt.UsesAnsiNulls;
                snapshot.UsesQuotedIdentifier = dt.UsesQuotedIdentifier;
                snapshot.IsDisabled = dt.IsDisabled;
                if (options.KeepDisplayScripts) snapshot.DisplayScript = dt.Definition;
            }
            Finalize(snapshot);
            objects[key] = snapshot;
        }
    }

    private static string BuildSequence(SequenceRow s) =>
        $"sequence|type={s.TypeName}|prec={s.Precision}|scale={s.Scale}" +
        $"|start={s.StartValue}|increment={s.Increment}|min={s.MinValue}|max={s.MaxValue}" +
        $"|cycling={Flag(s.IsCycling)}|cached={Flag(s.IsCached)}" +
        $"|cacheSize={s.CacheSize?.ToString(CultureInfo.InvariantCulture) ?? "-"}";

    private static string RenderSequence(ObjectKey key, SequenceRow s)
    {
        var type = s.TypeName.Equals("decimal", StringComparison.OrdinalIgnoreCase)
                   || s.TypeName.Equals("numeric", StringComparison.OrdinalIgnoreCase)
            ? $"[{s.TypeName}]({s.Precision},{s.Scale})"
            : $"[{s.TypeName}]";

        var cache = s switch
        {
            { IsCached: true, CacheSize: > 0 } => $"CACHE {s.CacheSize}",
            { IsCached: true } => "CACHE",
            _ => "NO CACHE",
        };

        return $"""
            CREATE SEQUENCE [{key.Schema}].[{key.Name}]
                AS {type}
                START WITH {s.StartValue ?? "1"}
                INCREMENT BY {s.Increment ?? "1"}
                MINVALUE {s.MinValue ?? "0"}
                MAXVALUE {s.MaxValue ?? "0"}
                {(s.IsCycling ? "CYCLE" : "NO CYCLE")}
                {cache};
            """;
    }
}
