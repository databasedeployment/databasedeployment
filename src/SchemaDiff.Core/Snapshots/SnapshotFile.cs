using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Hashing;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Snapshots;

/// <summary>Identifies a snapshot file before anything else in it is read.</summary>
/// <param name="Format">Always <see cref="SnapshotFile.FormatName"/>. Anything else is not a snapshot file.</param>
/// <param name="FormatVersion">Version of the file layout, not of the tool.</param>
/// <param name="ToolVersion">Version of SchemaDiff that wrote the file, for diagnostics.</param>
public sealed record SnapshotFileHeader(
    string Format,
    int FormatVersion,
    string ToolVersion,
    DateTimeOffset CreatedAt,
    string Server,
    string Database);

/// <summary>A snapshot read back from a file, with the options it was taken with.</summary>
public sealed record LoadedSnapshot(SnapshotFileHeader Header, SnapshotOptions Options, DatabaseSnapshot Snapshot);

/// <summary>The file is not a snapshot, is damaged, or was written in a format this version cannot read.</summary>
public sealed class SnapshotFileException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Writes a <see cref="DatabaseSnapshot"/> to a gzip compressed JSON file and reads it back, so a
/// database can be compared offline against an earlier state or against a server that is not
/// reachable from where the comparison runs.
///
/// The file starts with a header (format name and version, tool version, creation time, server and
/// database). The header is checked before the rest is read, so a file from a newer SchemaDiff or a
/// file that is not a snapshot at all fails with a clear message instead of a deserialization error.
/// The options the snapshot was taken with are stored too, because a comparison is only meaningful
/// when both sides were hashed with the same options.
/// </summary>
public static class SnapshotFile
{
    public const string FormatName = "SchemaDiff.Snapshot";

    /// <summary>The layout this version writes. Raise it whenever a change makes old readers misread the file.</summary>
    public const int CurrentFormatVersion = 1;

    /// <summary>Conventional file extension, a gzip compressed JSON document.</summary>
    public const string Extension = ".sdsnap";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        // Computed properties (ColumnInfo.TypeDisplay and the like) are derived on read, not stored.
        IgnoreReadOnlyProperties = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(), new HexUInt128Converter() },
    };

    public static async Task WriteAsync(
        string path, DatabaseSnapshot snapshot, SnapshotOptions options, CancellationToken ct = default)
    {
        await using var file = File.Create(path);
        await WriteAsync(file, snapshot, options, ct);
    }

    /// <summary>Writes the snapshot to <paramref name="stream"/>. The stream is left open.</summary>
    public static async Task WriteAsync(
        Stream stream, DatabaseSnapshot snapshot, SnapshotOptions options, CancellationToken ct = default)
    {
        var document = new SnapshotDocument
        {
            Header = new SnapshotFileHeader(
                FormatName, CurrentFormatVersion, ToolVersion(), DateTimeOffset.UtcNow, snapshot.Server, snapshot.Database),
            Options = options,
            Snapshot = SnapshotData.From(snapshot),
        };

        await using var gzip = new GZipStream(stream, CompressionLevel.Optimal, leaveOpen: true);
        await JsonSerializer.SerializeAsync(gzip, document, Json, ct);
    }

    public static async Task<LoadedSnapshot> ReadAsync(string path, CancellationToken ct = default)
    {
        await using var file = File.OpenRead(path);
        return await ReadAsync(file, Path.GetFileName(path), ct);
    }

    /// <summary>Reads a snapshot from <paramref name="stream"/>. <paramref name="name"/> is only used in error messages.</summary>
    public static async Task<LoadedSnapshot> ReadAsync(Stream stream, string name = "snapshot", CancellationToken ct = default)
    {
        JsonDocument document;
        try
        {
            await using var gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
            document = await JsonDocument.ParseAsync(gzip, cancellationToken: ct);
        }
        catch (InvalidDataException ex)
        {
            throw new SnapshotFileException(
                $"'{name}' is not a SchemaDiff snapshot file. It is not gzip compressed or it is damaged.", ex);
        }
        catch (JsonException ex)
        {
            throw new SnapshotFileException($"'{name}' is damaged and cannot be read as a SchemaDiff snapshot.", ex);
        }

        using (document)
        {
            var header = ReadHeader(document.RootElement, name);
            try
            {
                var options = document.RootElement.GetProperty("options").Deserialize<SnapshotOptions>(Json)
                              ?? throw new JsonException("options are missing");
                var data = document.RootElement.GetProperty("snapshot").Deserialize<SnapshotData>(Json)
                           ?? throw new JsonException("snapshot is missing");
                return new LoadedSnapshot(header, options, data.ToSnapshot());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new SnapshotFileException(
                    $"'{name}' is damaged. Its header is valid but the snapshot content cannot be read.", ex);
            }
        }
    }

    private static SnapshotFileHeader ReadHeader(JsonElement root, string name)
    {
        SnapshotFileHeader? header = null;
        try
        {
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("header", out var element))
                header = element.Deserialize<SnapshotFileHeader>(Json);
        }
        catch (JsonException)
        {
            // Treated like a missing header below.
        }

        if (header is null || header.Format != FormatName)
            throw new SnapshotFileException($"'{name}' is not a SchemaDiff snapshot file. Its header is missing.");

        if (header.FormatVersion > CurrentFormatVersion)
            throw new SnapshotFileException(
                $"'{name}' was written by SchemaDiff {header.ToolVersion} in snapshot format {header.FormatVersion}. " +
                $"This version reads format {CurrentFormatVersion}. Update SchemaDiff or take the snapshot again.");

        if (header.FormatVersion < 1)
            throw new SnapshotFileException(
                $"'{name}' has an unsupported snapshot format version {header.FormatVersion}.");

        return header;
    }

    private static string ToolVersion()
    {
        var assembly = typeof(SnapshotFile).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? assembly.GetName().Version?.ToString()
                      ?? "0.0.0";
        // Drop the source revision that the SDK appends after a '+'.
        var plus = version.IndexOf('+');
        return plus > 0 ? version[..plus] : version;
    }

    /// <summary>Hashes are written as 32 hex digits, the same form <see cref="Hash.ToHex"/> shows.</summary>
    private sealed class HexUInt128Converter : JsonConverter<UInt128>
    {
        public override UInt128 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            UInt128.Parse(reader.GetString() ?? throw new JsonException("hash is null"),
                NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);

        public override void Write(Utf8JsonWriter writer, UInt128 value, JsonSerializerOptions options) =>
            writer.WriteStringValue(Hash.ToHex(value));
    }
}

// File layout. These types mirror the model, so a model change never silently changes the file format.

internal sealed class SnapshotDocument
{
    public required SnapshotFileHeader Header { get; init; }
    public required SnapshotOptions Options { get; init; }
    public required SnapshotData Snapshot { get; init; }
}

internal sealed record KeyData(string Schema, string Name, ObjectKind Kind)
{
    public static KeyData From(ObjectKey key) => new(key.Schema, key.Name, key.Kind);

    public ObjectKey ToKey() => new(Schema, Name, Kind);
}

internal sealed record ReferenceData(KeyData From, List<KeyData> To);

internal sealed record ReportData(
    Dictionary<string, TimeSpan> QueryTimings,
    Dictionary<string, int> RowCounts,
    List<string> FailedQueries,
    TimeSpan TotalExtraction,
    TimeSpan Normalization,
    List<string> Warnings);

internal sealed class ObjectData
{
    public required KeyData Key { get; init; }
    public required UInt128 Hash { get; init; }
    public DateTime ModifyDate { get; init; }
    public string Canonical { get; init; } = string.Empty;
    public SortedDictionary<string, UInt128> Parts { get; init; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, string> PartCanonical { get; init; } = new(StringComparer.Ordinal);
    public bool Incomparable { get; init; }
    public string? IncomparableReason { get; init; }
    public List<ColumnInfo>? Columns { get; init; }
    public long? RowCount { get; init; }
    public bool? IsDisabled { get; init; }
    public string? DisplayScript { get; init; }
    public bool? UsesAnsiNulls { get; init; }
    public bool? UsesQuotedIdentifier { get; init; }
    public KeyData? Parent { get; init; }
    public List<IndexDefinition>? IndexDefinitions { get; init; }
    public string? Placement { get; init; }
    public List<CheckDefinition>? CheckDefinitions { get; init; }
    public List<ForeignKeyDefinition>? ForeignKeyDefinitions { get; init; }
    public List<StatisticsDefinition>? StatisticsDefinitions { get; init; }
    public FullTextIndexDefinition? FullTextIndex { get; init; }
    public List<KeyData>? DependentModules { get; init; }
    public List<StopwordDefinition>? Stopwords { get; init; }
    public List<XmlIndexDefinition>? XmlIndexes { get; init; }
    public List<SpatialIndexDefinition>? SpatialIndexes { get; init; }

    public static ObjectData From(ObjectSnapshot o) => new()
    {
        Key = KeyData.From(o.Key),
        Hash = o.Hash,
        ModifyDate = o.ModifyDate,
        Canonical = o.Canonical,
        Parts = new SortedDictionary<string, UInt128>(o.Parts, StringComparer.Ordinal),
        PartCanonical = new SortedDictionary<string, string>(o.PartCanonical, StringComparer.Ordinal),
        Incomparable = o.Incomparable,
        IncomparableReason = o.IncomparableReason,
        Columns = o.Columns?.ToList(),
        RowCount = o.RowCount,
        IsDisabled = o.IsDisabled,
        DisplayScript = o.DisplayScript,
        UsesAnsiNulls = o.UsesAnsiNulls,
        UsesQuotedIdentifier = o.UsesQuotedIdentifier,
        Parent = o.Parent is { } parent ? KeyData.From(parent) : null,
        IndexDefinitions = o.IndexDefinitions?.ToList(),
        Placement = o.Placement,
        CheckDefinitions = o.CheckDefinitions?.ToList(),
        ForeignKeyDefinitions = o.ForeignKeyDefinitions?.ToList(),
        StatisticsDefinitions = o.StatisticsDefinitions?.ToList(),
        FullTextIndex = o.FullTextIndex,
        DependentModules = o.DependentModules?.Select(KeyData.From).ToList(),
        Stopwords = o.Stopwords?.ToList(),
        XmlIndexes = o.XmlIndexes?.ToList(),
        SpatialIndexes = o.SpatialIndexes?.ToList(),
    };

    public ObjectSnapshot ToSnapshot()
    {
        var snapshot = new ObjectSnapshot
        {
            Key = Key.ToKey(),
            Hash = Hash,
            ModifyDate = ModifyDate,
            Canonical = Canonical,
            Incomparable = Incomparable,
            IncomparableReason = IncomparableReason,
            Columns = Columns,
            RowCount = RowCount,
            IsDisabled = IsDisabled,
            DisplayScript = DisplayScript,
            UsesAnsiNulls = UsesAnsiNulls,
            UsesQuotedIdentifier = UsesQuotedIdentifier,
            Parent = Parent?.ToKey(),
            IndexDefinitions = IndexDefinitions,
            Placement = Placement,
            CheckDefinitions = CheckDefinitions,
            ForeignKeyDefinitions = ForeignKeyDefinitions,
            StatisticsDefinitions = StatisticsDefinitions,
            FullTextIndex = FullTextIndex,
            DependentModules = DependentModules?.Select(k => k.ToKey()).ToList(),
            Stopwords = Stopwords,
            XmlIndexes = XmlIndexes,
            SpatialIndexes = SpatialIndexes,
        };
        foreach (var (name, hash) in Parts) snapshot.Parts[name] = hash;
        foreach (var (name, text) in PartCanonical) snapshot.PartCanonical[name] = text;
        return snapshot;
    }
}

internal sealed class SnapshotData
{
    public required string Server { get; init; }
    public required string Database { get; init; }
    public bool IgnoredColumnOrder { get; init; }
    public bool IgnoredCollation { get; init; }
    public bool CaseSensitiveNames { get; init; }
    public bool CaseSensitiveColumnNames { get; init; }
    public List<ObjectData> Objects { get; init; } = [];
    public List<ReferenceData> References { get; init; } = [];
    public ReportData? Report { get; init; }

    public static SnapshotData From(DatabaseSnapshot snapshot) => new()
    {
        Server = snapshot.Server,
        Database = snapshot.Database,
        IgnoredColumnOrder = snapshot.IgnoredColumnOrder,
        IgnoredCollation = snapshot.IgnoredCollation,
        CaseSensitiveNames = snapshot.CaseSensitiveNames,
        CaseSensitiveColumnNames = snapshot.CaseSensitiveColumnNames,
        // Sorted, so the same snapshot always gives the same file.
        Objects = [.. snapshot.Objects.Values.OrderBy(o => o.Key, KeyOrder.Instance).Select(ObjectData.From)],
        References = [.. snapshot.References
            .OrderBy(r => r.Key, KeyOrder.Instance)
            .Select(r => new ReferenceData(KeyData.From(r.Key), [.. r.Value.Select(KeyData.From)]))],
        Report = new ReportData(
            new Dictionary<string, TimeSpan>(snapshot.Report.QueryTimings),
            new Dictionary<string, int>(snapshot.Report.RowCounts),
            [.. snapshot.Report.FailedQueries.Order(StringComparer.Ordinal)],
            snapshot.Report.TotalExtraction,
            snapshot.Report.Normalization,
            [.. snapshot.Report.Warnings]),
    };

    public DatabaseSnapshot ToSnapshot()
    {
        // Same key matching as the snapshot builder: always case-insensitive.
        var comparer = ObjectKeyComparer.CaseInsensitive;

        var objects = new Dictionary<ObjectKey, ObjectSnapshot>(Objects.Count, comparer);
        foreach (var data in Objects)
        {
            var o = data.ToSnapshot();
            objects[o.Key] = o;
        }

        var references = new Dictionary<ObjectKey, List<ObjectKey>>(comparer);
        foreach (var r in References) references[r.From.ToKey()] = [.. r.To.Select(k => k.ToKey())];

        var report = new ExtractionReport
        {
            TotalExtraction = Report?.TotalExtraction ?? TimeSpan.Zero,
            Normalization = Report?.Normalization ?? TimeSpan.Zero,
        };
        if (Report is not null)
        {
            foreach (var (query, time) in Report.QueryTimings) report.QueryTimings[query] = time;
            foreach (var (query, rows) in Report.RowCounts) report.RowCounts[query] = rows;
            report.FailedQueries.UnionWith(Report.FailedQueries);
            report.Warnings.AddRange(Report.Warnings);
        }

        return new DatabaseSnapshot
        {
            Server = Server,
            Database = Database,
            Objects = objects,
            Report = report,
            References = references,
            IgnoredColumnOrder = IgnoredColumnOrder,
            IgnoredCollation = IgnoredCollation,
            CaseSensitiveNames = CaseSensitiveNames,
            CaseSensitiveColumnNames = CaseSensitiveColumnNames,
        };
    }
}

/// <summary>Stable order for keys in the file: kind, then schema and name ordinally.</summary>
internal sealed class KeyOrder : IComparer<ObjectKey>
{
    public static readonly KeyOrder Instance = new();

    public int Compare(ObjectKey x, ObjectKey y)
    {
        var byKind = x.Kind.CompareTo(y.Kind);
        if (byKind != 0) return byKind;
        var bySchema = string.CompareOrdinal(x.Schema, y.Schema);
        return bySchema != 0 ? bySchema : string.CompareOrdinal(x.Name, y.Name);
    }
}
