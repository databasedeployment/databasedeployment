using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Migrations;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Migrations against a real server: pending ones run in order and are recorded, a changed file
/// stops the run, a failure stops at that migration, and a change made by hand shows up as drift.
/// Skipped unless SCHEMADIFF_TEST_SQL is set.
/// </summary>
public sealed class MigrationIntegrationTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "schemadiff-migrate-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private MigrationFile Add(string description, string sql) =>
        MigrationWriter.Write(_folder, description, sql, "SELECT 1;");

    [SkippableFact]
    public async Task Two_pending_migrations_run_in_order_and_are_recorded()
    {
        using var database = LiveDatabase.Create("migrate_two");
        Add("create customer", "CREATE TABLE dbo.Customer (Id int NOT NULL PRIMARY KEY, Name nvarchar(50) NULL);");
        Add("customer view", "CREATE VIEW dbo.CustomerNames AS SELECT Name FROM dbo.Customer;");

        Assert.Equal(2, (await MigrationRunner.StatusAsync(database.ConnectionString, _folder)).Pending.Count);
        var result = await MigrationRunner.ApplyPendingAsync(database.ConnectionString, _folder);

        Assert.True(result.Success, result.Error);
        Assert.Equal([1, 2], result.Applied.Select(m => m.Version));
        var history = await MigrationHistory.ReadAsync(database.ConnectionString);
        Assert.Equal([1, 2], history.Select(h => h.Version));
        Assert.All(history, h => Assert.True(h.Success));
        Assert.Equal(MigrationFile.Scan(_folder)[0].Checksum(), history[0].Checksum);
        Assert.Equal("customer view", history[1].Description);
        Assert.False(string.IsNullOrEmpty(history[1].AppliedBy));
        Assert.NotNull(history[1].SchemaHash);

        var again = await MigrationRunner.ApplyPendingAsync(database.ConnectionString, _folder);
        Assert.True(again.Success);
        Assert.Empty(again.Applied);
    }

    [SkippableFact]
    public async Task A_changed_applied_file_stops_every_pending_migration()
    {
        using var database = LiveDatabase.Create("migrate_checksum");
        var first = Add("create customer", "CREATE TABLE dbo.Customer (Id int NOT NULL PRIMARY KEY);");
        Assert.True((await MigrationRunner.ApplyPendingAsync(database.ConnectionString, _folder)).Success);

        File.AppendAllText(first.Path, Environment.NewLine + "-- edited later");
        Add("orders", "CREATE TABLE dbo.Orders (Id int NOT NULL PRIMARY KEY);");
        var result = await MigrationRunner.ApplyPendingAsync(database.ConnectionString, _folder);

        Assert.False(result.Success);
        Assert.Equal(1, Assert.Single(result.Mismatches).File.Version);
        Assert.Contains(first.FileName, result.Error);
        Assert.Empty(result.Applied);
        Assert.Equal(0, database.Scalar<int>("SELECT COUNT(*) FROM sys.tables WHERE name = N'Orders';"));
    }

    [SkippableFact]
    public async Task A_failing_migration_stops_the_run_and_is_recorded_as_failed()
    {
        using var database = LiveDatabase.Create("migrate_fail");
        Add("create customer", "CREATE TABLE dbo.Customer (Id int NOT NULL PRIMARY KEY);");
        Add("broken", "SET XACT_ABORT ON;\nBEGIN TRANSACTION;\nCREATE TABLE dbo.Half (Id int NOT NULL);\nINSERT dbo.Missing (Id) VALUES (1);\nCOMMIT;");
        Add("after", "CREATE TABLE dbo.After (Id int NOT NULL);");

        var result = await MigrationRunner.ApplyPendingAsync(database.ConnectionString, _folder);

        Assert.False(result.Success);
        Assert.Equal([1], result.Applied.Select(m => m.Version));
        Assert.Equal(2, result.Failed!.Version);
        Assert.Contains("Missing", result.Error);
        Assert.Equal(0, database.Scalar<int>("SELECT COUNT(*) FROM sys.tables WHERE name IN (N'Half', N'After');"));

        var history = await MigrationHistory.ReadAsync(database.ConnectionString);
        Assert.Equal([(1, true), (2, false)], history.Select(h => (h.Version, h.Success)));
        Assert.Equal([2, 3], (await MigrationRunner.StatusAsync(database.ConnectionString, _folder)).Pending.Select(m => m.Version));
    }

    [SkippableFact]
    public async Task A_manual_change_after_the_last_migration_is_drift()
    {
        using var database = LiveDatabase.Create("migrate_drift");
        Assert.False((await MigrationRunner.CheckDriftAsync(database.ConnectionString)).HasDrift);

        Add("create customer", "CREATE TABLE dbo.Customer (Id int NOT NULL PRIMARY KEY);");
        Assert.True((await MigrationRunner.ApplyPendingAsync(database.ConnectionString, _folder)).Success);

        var clean = await MigrationRunner.CheckDriftAsync(database.ConnectionString);
        Assert.Equal(1, clean.Version);
        Assert.False(clean.HasDrift);

        database.Execute("ALTER TABLE dbo.Customer ADD Note nvarchar(20) NULL;");

        var drift = await MigrationRunner.CheckDriftAsync(database.ConnectionString);
        Assert.True(drift.HasDrift);
        Assert.NotEqual(drift.Recorded, drift.Current);
    }

    [SkippableFact]
    public async Task A_written_deployment_migrates_prod_to_dev()
    {
        var dev = LiveDatabase.FromFixture("dev.sql", "SchemaDiff_Dev", "migrate_dev");
        using var _ = dev;
        using var prod = LiveDatabase.FromFixture("prod.sql", "SchemaDiff_Prod", "migrate_prod");
        var options = new SnapshotOptions { KeepDisplayScripts = true, IgnoreColumnOrder = true };

        var result = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, options);
        var migration = MigrationWriter.WriteDeployment(_folder, "dev to prod", result);

        Assert.DoesNotContain("USE [", File.ReadAllText(migration.Path));
        var run = await MigrationRunner.ApplyPendingAsync(prod.ConnectionString, _folder);
        Assert.True(run.Success, run.Error);

        // The history table lives in prod only. Extraction leaves it out, so prod now equals dev.
        var after = await SchemaDiffService.CompareAsync(dev.ConnectionString, prod.ConnectionString, options);
        Assert.Empty(after.Differences);
        Assert.Equal(1, prod.Scalar<int>("SELECT COUNT(*) FROM dbo.__SchemaDiffMigrations;"));
    }
}
