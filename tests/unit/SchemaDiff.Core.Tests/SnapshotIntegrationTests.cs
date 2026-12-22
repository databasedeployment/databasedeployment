using SchemaDiff.Core.Model;
using SchemaDiff.Core.Snapshots;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Export a fixture database to a snapshot file and compare live databases against it.
/// Skipped when SCHEMADIFF_TEST_SQL is not set.
/// </summary>
public class SnapshotIntegrationTests
{
    private static string TempFile() =>
        Path.Combine(Path.GetTempPath(), $"schemadiff-{Guid.NewGuid():N}{SnapshotFile.Extension}");

    [SkippableFact]
    public async Task A_database_compared_with_its_own_export_has_no_differences()
    {
        IntegrationDatabase.SkipWhenUnavailable();
        await using var dev = await IntegrationDatabase.FromFixtureAsync("dev.sql", "SchemaDiff_Dev", "SnapDev");
        var path = TempFile();
        try
        {
            var exported = await SchemaDiffService.ExportSnapshotAsync(dev.ConnectionString, path);
            var loaded = await SnapshotFile.ReadAsync(path);

            var result = await SchemaDiffService.CompareWithSnapshotAsync(dev.ConnectionString, path);

            Assert.Empty(result.Differences);
            Assert.Equal(dev.Name, loaded.Header.Database);
            Assert.True(loaded.Options.KeepDisplayScripts);
            Assert.Equal(exported.Count, loaded.Snapshot.Count);
            Assert.NotNull(loaded.Snapshot.Objects[new ObjectKey("dbo", "GetCustomer", ObjectKind.Procedure)].DisplayScript);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [SkippableFact]
    public async Task A_snapshot_of_dev_against_live_prod_gives_the_documented_differences()
    {
        IntegrationDatabase.SkipWhenUnavailable();
        await using var dev = await IntegrationDatabase.FromFixtureAsync("dev.sql", "SchemaDiff_Dev", "SnapDev");
        await using var prod = await IntegrationDatabase.FromFixtureAsync("prod.sql", "SchemaDiff_Prod", "SnapProd");
        var path = TempFile();
        try
        {
            await SchemaDiffService.ExportSnapshotAsync(dev.ConnectionString, path);

            var offline = await SchemaDiffService.CompareWithSnapshotAsync(prod.ConnectionString, path, SnapshotSide.Source);
            var live = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString);

            Assert.Equal(5, offline.Differences.Count);
            Assert.Equal(
                live.Differences.Select(d => $"{d.Kind} {d.Key} {string.Join(',', d.ChangedParts)}"),
                offline.Differences.Select(d => $"{d.Kind} {d.Key} {string.Join(',', d.ChangedParts)}"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
