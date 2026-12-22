using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Snapshots;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Comparing a live database with a snapshot file. The live side is extracted, the other side comes
/// from the file, and both must be hashed with the same options.
/// </summary>
public class SnapshotCompareTests
{
    private static async Task<LoadedSnapshot> StoredAsync(CatalogSet catalog, SnapshotOptions options)
    {
        using var stream = new MemoryStream();
        await SnapshotFile.WriteAsync(stream, SnapshotBuilder.Build(catalog, new ExtractionReport(), options), options);
        stream.Position = 0;
        return await SnapshotFile.ReadAsync(stream);
    }

    private static CatalogSet Live(Action<CatalogSet>? change = null)
    {
        var catalog = SnapshotFileTests.RichCatalog();
        change?.Invoke(catalog);
        return catalog;
    }

    private static readonly SnapshotOptions Options = SnapshotOptions.Default with { KeepDisplayScripts = true };

    private static readonly ObjectKey Hidden = new("dbo", "Hidden", ObjectKind.Procedure);

    [Fact]
    public async Task A_database_compared_with_its_own_snapshot_only_keeps_unreadable_objects_open()
    {
        var stored = await StoredAsync(Live(), Options);

        var result = SchemaDiffService.CompareWithSnapshot((Live(), new ExtractionReport()), stored, SnapshotSide.Target, stored.Options);

        var undecided = Assert.Single(result.Differences);
        Assert.Equal((Hidden, DiffKind.Indeterminate), (undecided.Key, undecided.Kind));
    }

    [Fact]
    public async Task The_snapshot_side_decides_the_direction()
    {
        var stored = await StoredAsync(Live(), Options);
        var live = Live(c => c.Schemas.Add(new SchemaRow(6, "staging")));
        var staging = new ObjectKey("staging", "staging", ObjectKind.Schema);

        var asTarget = SchemaDiffService.CompareWithSnapshot((live, new ExtractionReport()), stored, SnapshotSide.Target, stored.Options);
        var asSource = SchemaDiffService.CompareWithSnapshot((Live(c => c.Schemas.Add(new SchemaRow(6, "staging"))), new ExtractionReport()),
            stored, SnapshotSide.Source, stored.Options);

        Assert.Equal(DiffKind.Added, Assert.Single(asTarget.Differences, d => d.Key == staging).Kind);
        Assert.Equal(DiffKind.Removed, Assert.Single(asSource.Differences, d => d.Key == staging).Kind);
        Assert.Same(stored.Snapshot, asTarget.Target);
        Assert.Same(stored.Snapshot, asSource.Source);
    }

    [Fact]
    public async Task Without_options_the_stored_options_are_used()
    {
        var stored = await StoredAsync(Live(), Options with { IgnoreCollation = true });

        Assert.Same(stored.Options, SchemaDiffService.ResolveSnapshotOptions(stored, null));
    }

    [Fact]
    public async Task Options_that_only_differ_in_display_scripts_are_accepted()
    {
        var stored = await StoredAsync(Live(), Options);
        var requested = Options with { KeepDisplayScripts = false };

        Assert.Same(requested, SchemaDiffService.ResolveSnapshotOptions(stored, requested));
    }

    [Fact]
    public async Task Options_that_change_hashes_are_rejected()
    {
        var stored = await StoredAsync(Live(), Options);

        var error = Assert.Throws<InvalidOperationException>(() =>
            SchemaDiffService.ResolveSnapshotOptions(stored, Options with { IgnoreExtendedProperties = true }));

        Assert.Contains("Sales", error.Message);
        Assert.Contains("other comparison options", error.Message);
    }

    [Fact]
    public async Task Progress_moves_from_building_to_done()
    {
        var stored = await StoredAsync(Live(), Options);
        var phases = new List<ComparePhase>();
        var progress = new CompareProgress(p => { lock (phases) phases.Add(p.Phase); });

        SchemaDiffService.CompareWithSnapshot((Live(), new ExtractionReport()), stored, SnapshotSide.Target, stored.Options, progress);

        Assert.Equal([ComparePhase.Building, ComparePhase.Comparing, ComparePhase.Done], phases.Distinct());
    }
}
