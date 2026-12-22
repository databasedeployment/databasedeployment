using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Sequences and synonyms are schema bound objects from sys.objects. Their definition comes from
/// sys.sequences and sys.synonyms and is compared as one "definition" part.
/// </summary>
public class SequenceSynonymComparisonTests
{
    private const int SequenceId = 10;
    private const int SynonymId = 20;

    private static SequenceRow Sequence(string start = "1000", string increment = "1", bool cycling = false, int? cache = null) =>
        new(SequenceId, "bigint", 19, 0, start, increment, "1", "9223372036854775807", cycling, cache is not null, cache);

    private static CatalogSet Catalog(SequenceRow? sequence = null, string? synonymBase = "[dbo].[Customer]") => new()
    {
        DatabaseName = "test",
        ServerName = "TESTSRV",
        Objects =
        [
            new ObjectRow(SequenceId, "dbo", "OrderNumber", "SO", DateTime.UnixEpoch, 0),
            new ObjectRow(SynonymId, "dbo", "CustomerAlias", "SN", DateTime.UnixEpoch, 0),
        ],
        Sequences = sequence is null ? [] : [sequence],
        Synonyms = synonymBase is null ? [] : [new SynonymRow(SynonymId, synonymBase)],
    };

    private static DatabaseSnapshot Build(CatalogSet catalog, SnapshotOptions? options = null) =>
        SnapshotBuilder.Build(catalog, new ExtractionReport(), options ?? SnapshotOptions.Default);

    private static readonly ObjectKey SequenceKey = new("dbo", "OrderNumber", ObjectKind.Sequence);
    private static readonly ObjectKey SynonymKey = new("dbo", "CustomerAlias", ObjectKind.Synonym);

    [Fact]
    public void Identical_sequences_and_synonyms_produce_no_difference()
    {
        var result = SchemaComparer.Compare(Build(Catalog(Sequence())), Build(Catalog(Sequence())));

        Assert.Empty(result.Differences);
        Assert.Contains(SequenceKey, result.Source.Objects.Keys);
        Assert.Contains(SynonymKey, result.Source.Objects.Keys);
    }

    [Theory]
    [InlineData("2000", "1", false, null)]
    [InlineData("1000", "5", false, null)]
    [InlineData("1000", "1", true, null)]
    [InlineData("1000", "1", false, 50)]
    public void Any_sequence_setting_difference_is_Changed(string start, string increment, bool cycling, int? cache)
    {
        var result = SchemaComparer.Compare(
            Build(Catalog(Sequence(start, increment, cycling, cache))), Build(Catalog(Sequence())));

        var diff = Assert.Single(result.Differences);
        Assert.Equal((SequenceKey, DiffKind.Changed), (diff.Key, diff.Kind));
        Assert.Equal(["definition"], diff.ChangedParts);
    }

    [Fact]
    public void A_different_base_object_changes_the_synonym()
    {
        var result = SchemaComparer.Compare(
            Build(Catalog(Sequence(), "[dbo].[CustomerV2]")), Build(Catalog(Sequence())));

        var diff = Assert.Single(result.Differences);
        Assert.Equal((SynonymKey, DiffKind.Changed), (diff.Key, diff.Kind));
    }

    [Fact]
    public void A_missing_definition_row_is_indeterminate_not_equal()
    {
        // Both sides miss the sys.sequences row. Their placeholder text would hash the same.
        var result = SchemaComparer.Compare(Build(Catalog()), Build(Catalog()));

        var diff = Assert.Single(result.Differences);
        Assert.Equal((SequenceKey, DiffKind.Indeterminate), (diff.Key, diff.Kind));
    }

    [Fact]
    public void Display_scripts_are_readable_create_statements()
    {
        var snapshot = Build(Catalog(Sequence(cache: 20)), SnapshotOptions.Default with { KeepDisplayScripts = true });

        var sequence = snapshot.Objects[SequenceKey].DisplayScript!;
        Assert.Contains("CREATE SEQUENCE [dbo].[OrderNumber]", sequence);
        Assert.Contains("START WITH 1000", sequence);
        Assert.Contains("CACHE 20", sequence);
        Assert.Equal("CREATE SYNONYM [dbo].[CustomerAlias] FOR [dbo].[Customer];", snapshot.Objects[SynonymKey].DisplayScript);
    }
}
