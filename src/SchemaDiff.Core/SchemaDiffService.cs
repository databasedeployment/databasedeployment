using SchemaDiff.Core.Diff;
using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Model;
using SchemaDiff.Core.Snapshots;

namespace SchemaDiff.Core;

/// <summary>
/// Entry point for comparing one source and target pair. The CLI and the web backend call
/// this, so extraction, snapshot building and comparison always run in the same order.
/// </summary>
public static class SchemaDiffService
{
    /// <summary>Extracts one database and builds its snapshot.</summary>
    public static async Task<DatabaseSnapshot> CaptureAsync(
        string connectionString,
        SnapshotOptions? options = null,
        ExtractionGate? gate = null,
        CancellationToken ct = default,
        CompareProgress? progress = null)
    {
        options ??= SnapshotOptions.Default;
        var extractor = new CatalogExtractor(gate);
        var (catalog, report) = await extractor.ExtractAsync(connectionString, ct, progress);
        return SnapshotBuilder.Build(catalog, report, options);
    }

    /// <summary>
    /// Extracts both sides in parallel, so neither side waits for the other. Extraction and
    /// building run as separate steps to keep the progress phases clean: both sides are extracted
    /// first (Extracting), then the snapshots are built (Building) and finally compared (Comparing).
    /// </summary>
    public static async Task<CompareResult> CompareAsync(
        string sourceConnectionString,
        string targetConnectionString,
        SnapshotOptions? options = null,
        ExtractionGate? gate = null,
        CancellationToken ct = default,
        CompareProgress? progress = null)
    {
        options ??= SnapshotOptions.Default;
        progress ??= CompareProgress.None;

        var sourceExtractor = new CatalogExtractor(gate);
        var targetExtractor = new CatalogExtractor(gate);
        var sourceTask = sourceExtractor.ExtractAsync(sourceConnectionString, ct, progress);
        var targetTask = targetExtractor.ExtractAsync(targetConnectionString, ct, progress);
        await Task.WhenAll(sourceTask, targetTask);

        return CompareCatalogs(await sourceTask, await targetTask, options, progress);
    }

    /// <summary>
    /// Extracts one database and writes its snapshot to a gzip compressed file (see <see cref="SnapshotFile"/>).
    /// Display scripts are always kept, so deployment scripts can be generated from the file later.
    /// </summary>
    public static async Task<DatabaseSnapshot> ExportSnapshotAsync(
        string connectionString,
        string path,
        SnapshotOptions? options = null,
        ExtractionGate? gate = null,
        CancellationToken ct = default)
    {
        options = (options ?? SnapshotOptions.Default) with { KeepDisplayScripts = true };
        var snapshot = await CaptureAsync(connectionString, options, gate, ct);
        await SnapshotFile.WriteAsync(path, snapshot, options, ct);
        return snapshot;
    }

    /// <summary>
    /// Compares a live database with a snapshot file. The live side is built with the options stored in
    /// the file, because hashes taken with different options cannot be compared. Passing options that
    /// differ in anything but display scripts is an error.
    /// </summary>
    /// <param name="snapshotSide">Whether the file is the source or the target of the comparison.</param>
    public static async Task<CompareResult> CompareWithSnapshotAsync(
        string connectionString,
        string snapshotPath,
        SnapshotSide snapshotSide = SnapshotSide.Target,
        SnapshotOptions? options = null,
        ExtractionGate? gate = null,
        CancellationToken ct = default,
        CompareProgress? progress = null)
    {
        var stored = await SnapshotFile.ReadAsync(snapshotPath, ct);
        var effective = ResolveSnapshotOptions(stored, options);

        progress ??= CompareProgress.None;
        var live = await new CatalogExtractor(gate).ExtractAsync(connectionString, ct, progress);
        return CompareWithSnapshot(live, stored, snapshotSide, effective, progress);
    }

    /// <summary>
    /// Builds the live snapshot from an extracted catalog and compares it with a loaded snapshot.
    /// Kept apart from extraction so it can be tested without a database.
    /// </summary>
    internal static CompareResult CompareWithSnapshot(
        (CatalogSet Catalog, ExtractionReport Report) live,
        LoadedSnapshot stored,
        SnapshotSide snapshotSide,
        SnapshotOptions options,
        CompareProgress? progress = null)
    {
        progress ??= CompareProgress.None;
        progress.EnterPhase(ComparePhase.Building);
        progress.AddBuildItems(live.Catalog.Modules.Count);
        var liveSnapshot = SnapshotBuilder.Build(live.Catalog, live.Report, options, progress);

        progress.EnterPhase(ComparePhase.Comparing);
        var result = snapshotSide == SnapshotSide.Target
            ? SchemaComparer.Compare(liveSnapshot, stored.Snapshot)
            : SchemaComparer.Compare(stored.Snapshot, liveSnapshot);
        progress.EnterPhase(ComparePhase.Done);
        return result;
    }

    /// <summary>
    /// The options for the live side: the stored ones, or the requested ones when they only differ in
    /// <see cref="SnapshotOptions.KeepDisplayScripts"/>, which does not change any hash.
    /// </summary>
    internal static SnapshotOptions ResolveSnapshotOptions(LoadedSnapshot stored, SnapshotOptions? requested)
    {
        if (requested is null) return stored.Options;
        if (requested with { KeepDisplayScripts = stored.Options.KeepDisplayScripts } != stored.Options)
        {
            throw new InvalidOperationException(
                $"The snapshot of {stored.Header.Database} was taken with other comparison options, so its " +
                "hashes cannot be compared with these. Leave the options out to use the ones stored in the " +
                "snapshot, or take a new snapshot with these options.");
        }
        return requested;
    }

    /// <summary>
    /// Builds both snapshots from extracted catalogs and compares them. Kept separate from
    /// extraction so the build and compare steps can be tested without a database.
    /// </summary>
    internal static CompareResult CompareCatalogs(
        (CatalogSet Catalog, ExtractionReport Report) source,
        (CatalogSet Catalog, ExtractionReport Report) target,
        SnapshotOptions options,
        CompareProgress? progress = null)
    {
        progress ??= CompareProgress.None;
        progress.EnterPhase(ComparePhase.Building);

        // The build total is set from the module count of both sides up front. Otherwise the total
        // would grow when the second side starts building and the percentage would drop back.
        progress.AddBuildItems(source.Catalog.Modules.Count + target.Catalog.Modules.Count);

        var sourceSnapshot = SnapshotBuilder.Build(source.Catalog, source.Report, options, progress);
        var targetSnapshot = SnapshotBuilder.Build(target.Catalog, target.Report, options, progress);

        progress.EnterPhase(ComparePhase.Comparing);
        var result = SchemaComparer.Compare(sourceSnapshot, targetSnapshot);
        progress.EnterPhase(ComparePhase.Done);
        return result;
    }
}
