using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Migrations;
using SchemaDiff.Core.Model;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// The migration history table is written by SchemaDiff into every migrated database. It is not
/// part of the managed schema, so extraction leaves it and everything hanging off it out.
/// </summary>
public sealed class MigrationHistoryExtractionTests
{
    private static ObjectRow Row(int id, string schema, string name, string type, int parent = 0) =>
        new(id, schema, name, type, new DateTime(2026, 1, 1), parent);

    [Fact]
    public void The_history_table_and_its_triggers_are_left_out()
    {
        List<ObjectRow> rows =
        [
            Row(1, "dbo", "Customer", "U"),
            Row(2, "dbo", "__SchemaDiffMigrations", "U"),
            Row(3, "dbo", "trg_history_audit", "TR", parent: 2),
            Row(4, "dbo", "trg_customer_audit", "TR", parent: 1),
        ];

        var kept = CatalogExtractor.WithoutMigrationHistory(rows);

        Assert.Equal([1, 4], kept.Select(r => r.ObjectId));
    }

    [Theory]
    [InlineData("dbo", "__schemadiffmigrations", "U", false)]
    [InlineData("DBO", "__SchemaDiffMigrations", "U", false)]
    [InlineData("audit", "__SchemaDiffMigrations", "U", true)]
    [InlineData("dbo", "__SchemaDiffMigrations", "V", true)]
    [InlineData("dbo", "SchemaDiffMigrations", "U", true)]
    public void Only_the_history_table_itself_matches(string schema, string name, string type, bool kept)
    {
        var result = CatalogExtractor.WithoutMigrationHistory([Row(7, schema, name, type)]);

        Assert.Equal(kept, result.Count == 1);
    }

    [Fact]
    public void A_list_without_the_history_table_is_returned_unchanged()
    {
        List<ObjectRow> rows = [Row(1, "dbo", "Customer", "U")];

        Assert.Same(rows, CatalogExtractor.WithoutMigrationHistory(rows));
    }

    [SkippableFact]
    public async Task A_migrated_database_compares_equal_to_one_that_was_never_migrated()
    {
        using var migrated = LiveDatabase.Create("history_migrated");
        using var plain = LiveDatabase.Create("history_plain");
        const string schema = "CREATE TABLE dbo.Customer (Id int NOT NULL PRIMARY KEY, Name nvarchar(50) NULL);";
        migrated.Execute(schema);
        plain.Execute(schema);

        await MigrationHistory.EnsureAsync(migrated.ConnectionString);
        migrated.Execute("""
            CREATE TRIGGER dbo.trg_history_audit ON dbo.__SchemaDiffMigrations AFTER INSERT AS SET NOCOUNT ON;
            GO
            CREATE INDEX IX_history_applied ON dbo.__SchemaDiffMigrations (applied_at);
            """);

        var snapshot = await SchemaDiffService.CaptureAsync(migrated.ConnectionString);
        var result = await SchemaDiffService.CompareAsync(plain.ConnectionString, migrated.ConnectionString);

        Assert.DoesNotContain(snapshot.Objects.Keys, k => k.Name.Contains("SchemaDiffMigrations") || k.Name == "trg_history_audit");
        Assert.Contains(new ObjectKey("dbo", "Customer", ObjectKind.Table), snapshot.Objects.Keys);
        Assert.Empty(result.Differences);
    }
}
