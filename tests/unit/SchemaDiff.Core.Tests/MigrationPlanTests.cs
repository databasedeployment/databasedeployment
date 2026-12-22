using SchemaDiff.Core.Migrations;
using SchemaDiff.Core.Model;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// The folder against the history: what is pending, what ran, what changed after it ran. Also the
/// file name pattern and the schema fingerprint that drift detection compares.
/// </summary>
public class MigrationPlanTests
{
    private static MigrationFile File(int version) => new(version, $"step {version}", $"V{version:000}__step_{version}.sql", null);

    private static AppliedMigration Ran(int version, string checksum = "c", bool success = true) =>
        new(version, $"step {version}", checksum, DateTime.UnixEpoch, "tester", success, success ? "h" : null);

    private static MigrationPlan Plan(IReadOnlyList<MigrationFile> files, params AppliedMigration[] history) =>
        MigrationRunner.Plan(files, history, _ => "c");

    [Fact]
    public void Everything_is_pending_on_a_new_database()
    {
        var plan = Plan([File(1), File(2)]);

        Assert.Equal([1, 2], plan.Pending.Select(m => m.Version));
        Assert.Empty(plan.Applied);
        Assert.True(plan.CanApply);
    }

    [Fact]
    public void Pending_runs_in_numeric_version_order()
    {
        var plan = Plan([File(10), File(2), File(1)]);

        Assert.Equal([1, 2, 10], plan.Pending.Select(m => m.Version));
    }

    [Fact]
    public void Applied_migrations_are_not_pending_again()
    {
        var plan = Plan([File(1), File(2), File(3)], Ran(1), Ran(2));

        Assert.Equal([3], plan.Pending.Select(m => m.Version));
        Assert.Equal([1, 2], plan.Applied.Select(m => m.Version));
    }

    [Fact]
    public void A_failed_migration_is_pending_again()
    {
        var plan = Plan([File(1), File(2)], Ran(1), Ran(2, success: false));

        Assert.Equal([2], plan.Pending.Select(m => m.Version));
    }

    [Fact]
    public void A_changed_file_of_an_applied_migration_is_a_mismatch()
    {
        var plan = MigrationRunner.Plan([File(1), File(2)], [Ran(1, "old"), Ran(2, "c")], f => f.Version == 1 ? "new" : "c");

        var mismatch = Assert.Single(plan.Mismatches);
        Assert.Equal((1, "old", "new"), (mismatch.File.Version, mismatch.Recorded, mismatch.Current));
        Assert.False(plan.CanApply);
        Assert.Equal([2], plan.Applied.Select(m => m.Version));
    }

    [Fact]
    public void Checksums_compare_without_regard_to_case()
    {
        var plan = MigrationRunner.Plan([File(1)], [Ran(1, "ABCDEF")], _ => "abcdef");

        Assert.Empty(plan.Mismatches);
    }

    [Fact]
    public void Applied_versions_without_a_file_are_reported()
    {
        var plan = Plan([File(2)], Ran(1), Ran(2));

        Assert.Equal(1, Assert.Single(plan.MissingFiles).Version);
    }

    [Fact]
    public void Checksum_is_sha256_of_the_bytes()
    {
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            MigrationFile.ChecksumOf("abc"u8.ToArray()));
    }

    [Theory]
    [InlineData("V001__add_phone.sql", 1, "add phone", false)]
    [InlineData("V12__x.rollback.sql", 12, "x", true)]
    [InlineData("v003__Lower_Case.SQL", 3, "Lower Case", false)]
    public void File_names_follow_the_pattern(string name, int version, string description, bool rollback)
    {
        Assert.Equal((version, description, rollback), MigrationFile.ParseName(name));
    }

    [Theory]
    [InlineData("001__no_prefix.sql")]
    [InlineData("V1_single_underscore.sql")]
    [InlineData("V1__.sql")]
    [InlineData("Vx__name.sql")]
    [InlineData("V1__name.txt")]
    public void Other_file_names_are_ignored(string name)
    {
        Assert.Null(MigrationFile.ParseName(name));
    }

    [Fact]
    public void Scan_pairs_rollbacks_and_rejects_duplicate_versions()
    {
        var folder = Path.Combine(Path.GetTempPath(), "schemadiff-scan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            System.IO.File.WriteAllText(Path.Combine(folder, "V002__b.sql"), "");
            System.IO.File.WriteAllText(Path.Combine(folder, "V001__a.sql"), "");
            System.IO.File.WriteAllText(Path.Combine(folder, "V001__a.rollback.sql"), "");
            System.IO.File.WriteAllText(Path.Combine(folder, "notes.sql"), "");

            var files = MigrationFile.Scan(folder);
            Assert.Equal([1, 2], files.Select(f => f.Version));
            Assert.EndsWith("V001__a.rollback.sql", files[0].RollbackPath);
            Assert.Null(files[1].RollbackPath);

            System.IO.File.WriteAllText(Path.Combine(folder, "V2__again.sql"), "");
            Assert.Throws<InvalidOperationException>(() => MigrationFile.Scan(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Scan_of_a_missing_folder_is_empty()
    {
        Assert.Empty(MigrationFile.Scan(Path.Combine(Path.GetTempPath(), "schemadiff-none-" + Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void Fingerprint_ignores_object_order_and_the_history_table()
    {
        var a = Database("db", [Obj(Table("A"), 1), Obj(Proc("P"), 2)]);
        var b = Database("db", [Obj(Proc("P"), 2), Obj(Table("A"), 1), Obj(MigrationHistory.Key, 99)]);

        Assert.Equal(SchemaFingerprint.Of(a), SchemaFingerprint.Of(b));
        Assert.Equal(64, SchemaFingerprint.Of(a).Length);
    }

    [Fact]
    public void Fingerprint_changes_with_any_object()
    {
        var before = Database("db", [Obj(Table("A"), 1), Obj(Proc("P"), 2)]);
        var changed = Database("db", [Obj(Table("A"), 1), Obj(Proc("P"), 3)]);
        var added = Database("db", [Obj(Table("A"), 1), Obj(Proc("P"), 2), Obj(View("V"), 4)]);

        Assert.NotEqual(SchemaFingerprint.Of(before), SchemaFingerprint.Of(changed));
        Assert.NotEqual(SchemaFingerprint.Of(before), SchemaFingerprint.Of(added));
    }

    [Fact]
    public void Drift_needs_a_recorded_fingerprint()
    {
        Assert.False(new DriftReport(null, null, "abc").HasDrift);
        Assert.False(new DriftReport(1, "ABC", "abc").HasDrift);
        Assert.True(new DriftReport(1, "abc", "abd").HasDrift);
    }
}
