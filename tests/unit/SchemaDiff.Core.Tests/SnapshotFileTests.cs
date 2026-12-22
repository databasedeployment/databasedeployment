using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Hashing;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Snapshots;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// A snapshot written to a file and read back must be the same snapshot: same keys, hashes, parts,
/// display scripts and structural definitions. A file that is not a snapshot, is damaged or comes
/// from a newer format must fail with a clear message.
/// </summary>
public class SnapshotFileTests
{
    private const int CustomerId = 100;
    private const int OrderId = 200;
    private const int ProcId = 300;
    private const int TriggerId = 310;
    private const int HiddenId = 320;
    private const int SequenceId = 330;
    private const int SynonymId = 340;

    private static readonly SnapshotOptions Options = SnapshotOptions.Default with { KeepDisplayScripts = true };

    private static ColumnRow Col(int objectId, int columnId, string name, string type = "int", short maxLength = 4,
        bool nullable = true, string? defaultName = null, string? defaultDefinition = null, bool identity = false) =>
        new(objectId, columnId, name, "sys", type, maxLength, 10, 0, nullable, null, identity, false,
            defaultName, defaultDefinition, defaultName is null ? null : false, null, null,
            identity ? "1" : null, identity ? "1" : null);

    /// <summary>A catalog with at least one object of every class the builder knows.</summary>
    internal static CatalogSet RichCatalog() => new()
    {
        ServerName = "SRV01",
        DatabaseName = "Sales",
        Schemas = [new SchemaRow(5, "sales")],
        Objects =
        [
            new ObjectRow(CustomerId, "dbo", "Customer", "U", new DateTime(2026, 1, 2, 3, 4, 5), 0),
            new ObjectRow(OrderId, "sales", "Order", "U", DateTime.UnixEpoch, 0),
            new ObjectRow(ProcId, "dbo", "GetCustomer", "P", DateTime.UnixEpoch, 0),
            new ObjectRow(TriggerId, "dbo", "trg_Customer", "TR", DateTime.UnixEpoch, CustomerId),
            new ObjectRow(HiddenId, "dbo", "Hidden", "P", DateTime.UnixEpoch, 0),
            new ObjectRow(SequenceId, "dbo", "OrderNumber", "SO", DateTime.UnixEpoch, 0),
            new ObjectRow(SynonymId, "dbo", "CustomerAlias", "SN", DateTime.UnixEpoch, 0),
        ],
        Columns =
        [
            Col(CustomerId, 1, "Id", nullable: false, identity: true),
            Col(CustomerId, 2, "Name", "nvarchar", 200),
            Col(CustomerId, 3, "Shape", "geometry", -1),
            Col(CustomerId, 4, "CreatedAt", "datetime2", 8, false, "DF_Customer_CreatedAt", "(sysutcdatetime())"),
            Col(OrderId, 1, "Id", nullable: false),
            Col(OrderId, 2, "CustomerId", nullable: false),
        ],
        Indexes =
        [
            new IndexRow(CustomerId, 1, "PK_Customer", "CLUSTERED", true, true, false, 0, false, false, null),
            new IndexRow(CustomerId, 2, "IX_Customer_Name", "NONCLUSTERED", false, false, false, 90, false, false, "([Name] IS NOT NULL)", "PAGE"),
        ],
        IndexColumns =
        [
            new IndexColumnRow(CustomerId, 1, 1, 1, 1, false, false),
            new IndexColumnRow(CustomerId, 2, 1, 2, 1, true, false),
            new IndexColumnRow(CustomerId, 2, 2, 4, 0, false, true),
            new IndexColumnRow(CustomerId, 6, 1, 3, 1, false, false),
        ],
        KeyConstraints = [new KeyConstraintRow(CustomerId, 1, "PK_Customer", "PK", false)],
        ForeignKeys = [new ForeignKeyRow(900, OrderId, "FK_Order_Customer", false, CustomerId, 1, 0, false, false)],
        ForeignKeyColumns = [new ForeignKeyColumnRow(900, 1, OrderId, 2, CustomerId, 1)],
        CheckConstraints = [new CheckConstraintRow(CustomerId, "CK_Customer_Name", false, "(len([Name])>(0))", false, false)],
        Statistics = [new StatisticRow(CustomerId, 5, "ST_Customer_Name", true, null, false)],
        StatisticColumns = [new StatisticColumnRow(CustomerId, 5, 1, 2)],
        SpatialIndexes = [new SpatialIndexRow(CustomerId, 6, "SIX_Customer_Shape", "GEOMETRY_GRID", -0.5, 0.25, 10.75, 20.125, "LOW", "MEDIUM", "HIGH", "LOW", 16)],
        FullTextIndexes = [new FullTextIndexRow(CustomerId, "PK_Customer", "ftCatalog", true, "AUTO", 7, "CustomStop")],
        FullTextIndexColumns = [new FullTextIndexColumnRow(CustomerId, 2, 0, 1033)],
        RowCounts = [new RowCountRow(CustomerId, 1234)],
        Modules =
        [
            new ModuleRow(ProcId, "CREATE PROCEDURE dbo.GetCustomer @ids dbo.IdList READONLY AS SELECT Id FROM dbo.Customer", true, true),
            new ModuleRow(TriggerId, "CREATE TRIGGER dbo.trg_Customer ON dbo.Customer AFTER INSERT AS SELECT 1", true, false),
            new ModuleRow(HiddenId, null, true, true),
        ],
        Triggers = [new TriggerRow(TriggerId, true, false)],
        Dependencies = [new DependencyRow(ProcId, CustomerId)],
        Sequences = [new SequenceRow(SequenceId, "bigint", 19, 0, "1000", "5", "1000", "999999", true, true, 20)],
        Synonyms = [new SynonymRow(SynonymId, "[dbo].[Customer]")],
        DdlTriggers = [new DdlTriggerRow("trg_Audit", false, "CREATE TRIGGER trg_Audit ON DATABASE FOR CREATE_TABLE AS SELECT 1", true, true)],
        UserDefinedTypes = [new UserDefinedTypeRow(1, "dbo", "Amount", "decimal", 9, 19, 4, false, null)],
        TableTypes = [new TableTypeRow(2, "dbo", "IdList", 500)],
        TableTypeColumns = [new TableTypeColumnRow(500, 1, "Id", "sys", "int", 4, 10, 0, false, null, false, false)],
        TableTypeIndexes = [new TableTypeIndexRow(500, 1, "PK__IdList__1", "CLUSTERED", true, true, false, "PK__IdList__1", true)],
        TableTypeIndexColumns = [new IndexColumnRow(500, 1, 1, 1, 1, false, false)],
        TableTypeDependents = [new TableTypeDependentRow(2, ProcId)],
        PartitionFunctions = [new PartitionFunctionRow(1, "pfYear", true, "int")],
        PartitionRangeValues = [new PartitionRangeValueRow(1, 1, "2024"), new PartitionRangeValueRow(1, 2, "2025")],
        PartitionSchemes = [new PartitionSchemeRow(70, "psYear", "pfYear")],
        PartitionSchemeFiles = [new PartitionSchemeFileRow(70, 1, "PRIMARY"), new PartitionSchemeFileRow(70, 2, "FG1")],
        XmlSchemaCollections = [new XmlSchemaCollectionRow(65536, "dbo", "OrderSchema")],
        XmlSchemaNamespaces = [new XmlSchemaNamespaceRow(65536, "urn:orders")],
        XmlSchemaContents = [new XmlSchemaContentRow(65536, "<xsd:schema targetNamespace='urn:orders'/>")],
        FullTextCatalogs = [new FullTextCatalogRow(5, "ftCatalog", false, true)],
        FullTextStoplists = [new FullTextStoplistRow(7, "CustomStop")],
        FullTextStopwords = [new FullTextStopwordRow(7, "acme", 1033)],
        Roles = [new RoleRow(50, "Reader", "dbo")],
        RoleMembers = [new RoleMemberRow(50, "app_user")],
        Users = [new UserRow("app_user", "S", "sales", 7)],
        Permissions =
        [
            new PermissionRow(1, CustomerId, 0, "SELECT", "GRANT", "Reader"),
            new PermissionRow(3, 5, 0, "EXECUTE", "GRANT", "Reader"),
            new PermissionRow(0, 0, 0, "VIEW DEFINITION", "GRANT_WITH_GRANT_OPTION", "Reader"),
        ],
        Parameters = [new ParameterRow(ProcId, 1, "@ids")],
        ExtendedProperties =
        [
            new ExtendedPropertyRow(0, 0, 0, "MS_Description", "Sales database"),
            new ExtendedPropertyRow(1, CustomerId, 2, "MS_Description", "Display name with é and \"quotes\""),
            new ExtendedPropertyRow(2, ProcId, 1, "MS_Description", "Ids"),
        ],
        PlanGuides = [new PlanGuideRow(1, "PG_GetCustomer", false, "OBJECT", "dbo", "GetCustomer", null, null, "OPTION (MAXDOP 1)", "SELECT Id FROM dbo.Customer")],
        DatabaseScopedConfigurations = [new DatabaseScopedConfigurationRow(1, "MAXDOP", "2", null)],
        LegacyRuleDefaults = [new LegacyRuleDefaultRow(600, "dbo", "PositiveRule", "R", "CREATE RULE dbo.PositiveRule AS @x > 0")],
    };

    internal static DatabaseSnapshot RichSnapshot()
    {
        var report = new ExtractionReport { TotalExtraction = TimeSpan.FromMilliseconds(1234) };
        report.QueryTimings["objects"] = TimeSpan.FromMilliseconds(12);
        report.RowCounts["objects"] = 7;
        report.FailedQueries.Add("rowCountsByPartition");
        report.Warnings.Add("Query 'rowCountsByPartition' could not run.");
        return SnapshotBuilder.Build(RichCatalog(), report, Options);
    }

    private static async Task<(byte[] Bytes, LoadedSnapshot Loaded)> RoundTripAsync(DatabaseSnapshot snapshot, SnapshotOptions? options = null)
    {
        using var stream = new MemoryStream();
        await SnapshotFile.WriteAsync(stream, snapshot, options ?? Options);
        var bytes = stream.ToArray();
        stream.Position = 0;
        return (bytes, await SnapshotFile.ReadAsync(stream));
    }

    /// <summary>Everything a snapshot object carries, as JSON, so two objects can be compared in one assertion.</summary>
    private static string Fingerprint(ObjectSnapshot o) => JsonSerializer.Serialize(new
    {
        o.Key,
        Hash = Hash.ToHex(o.Hash),
        o.ModifyDate,
        o.Canonical,
        Parts = o.Parts.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={Hash.ToHex(p.Value)}"),
        PartCanonical = o.PartCanonical.OrderBy(p => p.Key, StringComparer.Ordinal),
        o.Incomparable,
        o.IncomparableReason,
        o.Columns,
        o.RowCount,
        o.IsDisabled,
        o.DisplayScript,
        o.UsesAnsiNulls,
        o.UsesQuotedIdentifier,
        o.Parent,
        o.IndexDefinitions,
        o.Placement,
        o.CheckDefinitions,
        o.ForeignKeyDefinitions,
        o.StatisticsDefinitions,
        o.FullTextIndex,
        o.DependentModules,
        o.Stopwords,
        o.XmlIndexes,
        o.SpatialIndexes,
    });

    [Fact]
    public async Task A_round_trip_keeps_every_object_exactly()
    {
        var original = RichSnapshot();

        var (_, loaded) = await RoundTripAsync(original);
        var copy = loaded.Snapshot;

        Assert.Equal(original.Objects.Count, copy.Count);
        foreach (var (key, o) in original.Objects)
            Assert.Equal(Fingerprint(o), Fingerprint(copy.Objects[key]));

        // Only the unreadable procedure differs, and it stays undecided instead of turning equal.
        var undecided = Assert.Single(SchemaComparer.Compare(original, copy).Differences);
        Assert.Equal((new ObjectKey("dbo", "Hidden", ObjectKind.Procedure), DiffKind.Indeterminate), (undecided.Key, undecided.Kind));
    }

    [Fact]
    public async Task A_round_trip_keeps_the_snapshot_level_data()
    {
        var original = RichSnapshot();

        var copy = (await RoundTripAsync(original)).Loaded.Snapshot;

        Assert.Equal((original.Server, original.Database), (copy.Server, copy.Database));
        Assert.Equal(
            (original.IgnoredColumnOrder, original.IgnoredCollation, original.CaseSensitiveNames, original.CaseSensitiveColumnNames),
            (copy.IgnoredColumnOrder, copy.IgnoredCollation, copy.CaseSensitiveNames, copy.CaseSensitiveColumnNames));
        Assert.Equal(
            original.References.OrderBy(r => r.Key.ToString()).Select(r => $"{r.Key}>{string.Join(',', r.Value)}"),
            copy.References.OrderBy(r => r.Key.ToString()).Select(r => $"{r.Key}>{string.Join(',', r.Value)}"));
        Assert.Equal(original.Report.FailedQueries.Order(), copy.Report.FailedQueries.Order());
        Assert.Equal(original.Report.Warnings, copy.Report.Warnings);
        Assert.Equal(original.Report.TotalExtraction, copy.Report.TotalExtraction);
    }

    [Fact]
    public async Task Keys_still_match_case_insensitively_after_reading()
    {
        var copy = (await RoundTripAsync(RichSnapshot())).Loaded.Snapshot;

        Assert.True(copy.Objects.ContainsKey(new ObjectKey("DBO", "customer", ObjectKind.Table)));
        Assert.True(copy.References.ContainsKey(new ObjectKey("dbo", "GETCUSTOMER", ObjectKind.Procedure)));
    }

    [Fact]
    public async Task The_header_names_the_format_tool_time_server_and_database()
    {
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);

        var header = (await RoundTripAsync(RichSnapshot())).Loaded.Header;

        Assert.Equal(SnapshotFile.FormatName, header.Format);
        Assert.Equal(SnapshotFile.CurrentFormatVersion, header.FormatVersion);
        Assert.False(string.IsNullOrWhiteSpace(header.ToolVersion));
        Assert.DoesNotContain("+", header.ToolVersion);
        Assert.InRange(header.CreatedAt, before, DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Equal(("SRV01", "Sales"), (header.Server, header.Database));
    }

    [Fact]
    public async Task The_options_are_stored_with_the_snapshot()
    {
        var options = Options with { IgnoreCollation = true, IgnorePermissions = true };

        var loaded = (await RoundTripAsync(RichSnapshot(), options)).Loaded;

        Assert.Equal(options, loaded.Options);
    }

    [Fact]
    public async Task The_file_is_gzip_compressed_json_with_the_header_first()
    {
        var (bytes, _) = await RoundTripAsync(RichSnapshot());

        Assert.Equal([0x1f, 0x8b], bytes[..2]);
        using var json = JsonDocument.Parse(Decompress(bytes));
        Assert.Equal("header", json.RootElement.EnumerateObject().First().Name);
        Assert.Equal(1, json.RootElement.GetProperty("header").GetProperty("formatVersion").GetInt32());
    }

    [Fact]
    public async Task The_same_schema_always_gives_the_same_content()
    {
        // Two separate builds, so dictionary order cannot leak into the file. Timings in the report
        // differ between builds and are left out of the comparison.
        var a = Decompress((await RoundTripAsync(RichSnapshot())).Bytes);
        var b = Decompress((await RoundTripAsync(RichSnapshot())).Bytes);

        Assert.Equal(WithoutTimings(a), WithoutTimings(b));
    }

    [Fact]
    public async Task Files_on_disk_round_trip_as_well()
    {
        var path = Path.Combine(Path.GetTempPath(), $"schemadiff-{Guid.NewGuid():N}{SnapshotFile.Extension}");
        try
        {
            await SnapshotFile.WriteAsync(path, RichSnapshot(), Options);
            var loaded = await SnapshotFile.ReadAsync(path);

            Assert.Equal(RichSnapshot().Count, loaded.Snapshot.Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Version check and damaged files

    [Fact]
    public async Task A_newer_format_version_is_rejected_with_a_clear_message()
    {
        var bytes = Rewrite((await RoundTripAsync(RichSnapshot())).Bytes, json => json.Replace("\"formatVersion\":1", "\"formatVersion\":7"));

        var error = await Assert.ThrowsAsync<SnapshotFileException>(() => SnapshotFile.ReadAsync(new MemoryStream(bytes), "prod.sdsnap"));

        Assert.Contains("'prod.sdsnap'", error.Message);
        Assert.Contains("format 7", error.Message);
        Assert.Contains($"reads format {SnapshotFile.CurrentFormatVersion}", error.Message);
    }

    [Fact]
    public async Task A_format_version_below_one_is_rejected()
    {
        var bytes = Rewrite((await RoundTripAsync(RichSnapshot())).Bytes, json => json.Replace("\"formatVersion\":1", "\"formatVersion\":0"));

        var error = await Assert.ThrowsAsync<SnapshotFileException>(() => SnapshotFile.ReadAsync(new MemoryStream(bytes)));

        Assert.Contains("unsupported snapshot format version 0", error.Message);
    }

    [Fact]
    public async Task A_plain_text_file_is_not_a_snapshot()
    {
        var error = await Assert.ThrowsAsync<SnapshotFileException>(() =>
            SnapshotFile.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes("CREATE TABLE dbo.T (Id int);")), "script.sql"));

        Assert.Contains("'script.sql' is not a SchemaDiff snapshot file", error.Message);
    }

    [Fact]
    public async Task Compressed_json_without_our_header_is_not_a_snapshot()
    {
        var error = await Assert.ThrowsAsync<SnapshotFileException>(() =>
            SnapshotFile.ReadAsync(new MemoryStream(Compress("{\"name\":\"something else\"}"))));

        Assert.Contains("header is missing", error.Message);
    }

    [Fact]
    public async Task A_truncated_file_is_reported_as_damaged()
    {
        var bytes = (await RoundTripAsync(RichSnapshot())).Bytes;

        var error = await Assert.ThrowsAsync<SnapshotFileException>(() =>
            SnapshotFile.ReadAsync(new MemoryStream(bytes[..(bytes.Length / 2)])));

        Assert.Contains("damaged", error.Message);
    }

    [Fact]
    public async Task Compressed_garbage_is_reported_as_damaged()
    {
        await Assert.ThrowsAsync<SnapshotFileException>(() =>
            SnapshotFile.ReadAsync(new MemoryStream(Compress("{\"header\": [1, 2"))));
    }

    [Fact]
    public async Task A_valid_header_with_a_broken_body_is_reported_as_damaged()
    {
        var bytes = Rewrite((await RoundTripAsync(RichSnapshot())).Bytes,
            json => json[..json.IndexOf("\"snapshot\":", StringComparison.Ordinal)] + "\"snapshot\":{\"objects\":[{\"hash\":\"zz\"}]}}");

        var error = await Assert.ThrowsAsync<SnapshotFileException>(() => SnapshotFile.ReadAsync(new MemoryStream(bytes)));

        Assert.Contains("header is valid", error.Message);
    }

    private static string Decompress(byte[] bytes)
    {
        using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static byte[] Compress(string json)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(json));
        return output.ToArray();
    }

    private static byte[] Rewrite(byte[] bytes, Func<string, string> change) => Compress(change(Decompress(bytes)));

    private static string WithoutTimings(string json)
    {
        var start = json.IndexOf("\"createdAt\":\"", StringComparison.Ordinal);
        var end = json.IndexOf('"', start + 13);
        var withoutTime = json[..start] + json[(end + 1)..];
        return withoutTime[..withoutTime.IndexOf("\"report\":", StringComparison.Ordinal)];
    }
}
