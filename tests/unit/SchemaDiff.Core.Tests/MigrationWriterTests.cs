using SchemaDiff.Core.Migrations;

namespace SchemaDiff.Core.Tests;

/// <summary>
/// Migration files: <c>V###__description.sql</c> with a rollback file next to it, the next free
/// version, a name that is safe on every file system, and never an overwrite.
/// </summary>
public sealed class MigrationWriterTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "schemadiff-migrations-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void First_migration_gets_version_one_and_a_rollback_file()
    {
        var migration = MigrationWriter.Write(_folder, "Add phone column", "SELECT 1;", "SELECT 2;");

        Assert.Equal(1, migration.Version);
        Assert.Equal("V001__add_phone_column.sql", migration.FileName);
        Assert.Equal(Path.Combine(_folder, "V001__add_phone_column.rollback.sql"), migration.RollbackPath);
        Assert.Equal("SELECT 1;", File.ReadAllText(migration.Path));
        Assert.Equal("SELECT 2;", File.ReadAllText(migration.RollbackPath!));
    }

    [Fact]
    public void Next_migration_follows_the_highest_version_in_the_folder()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "V007__old.sql"), "SELECT 7;");
        File.WriteAllText(Path.Combine(_folder, "V010__newer.sql"), "SELECT 10;");

        var migration = MigrationWriter.Write(_folder, "next", "SELECT 11;", "SELECT 0;");

        Assert.Equal(11, migration.Version);
        Assert.Equal("V011__next.sql", migration.FileName);
    }

    [Fact]
    public void Existing_version_is_never_overwritten()
    {
        var first = MigrationWriter.Write(_folder, "first", "SELECT 1;", "SELECT 0;");

        var error = Assert.Throws<IOException>(() => MigrationWriter.Write(_folder, "other", "SELECT 9;", "SELECT 9;", version: 1));

        Assert.Contains("Version 1 already exists", error.Message);
        Assert.Equal("SELECT 1;", File.ReadAllText(first.Path));
    }

    [Fact]
    public void Leftover_rollback_file_blocks_the_write_and_nothing_is_left_behind()
    {
        Directory.CreateDirectory(_folder);
        var stray = Path.Combine(_folder, "V001__first.rollback.sql");
        File.WriteAllText(stray, "SELECT 'stray';");

        Assert.Throws<IOException>(() => MigrationWriter.Write(_folder, "first", "SELECT 1;", "SELECT 0;"));

        Assert.Equal("SELECT 'stray';", File.ReadAllText(stray));
        Assert.False(File.Exists(Path.Combine(_folder, "V001__first.sql")));
    }

    [Fact]
    public void Files_are_written_as_utf8_without_a_byte_order_mark()
    {
        var migration = MigrationWriter.Write(_folder, "unicode", "SELECT N'\u00e7a\u011f';", "SELECT 0;");

        var bytes = File.ReadAllBytes(migration.Path);
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.Equal("SELECT N'\u00e7a\u011f';", System.Text.Encoding.UTF8.GetString(bytes));
    }

    [Theory]
    [InlineData("Add phone column", "add_phone_column")]
    [InlineData("  drop   LEGACY/proc!! ", "drop_legacy_proc")]
    [InlineData("M\u00fc\u015fteri kay\u0131t \u0130ndeksi", "musteri_kayit_indeksi")]
    [InlineData("../../etc/passwd", "etc_passwd")]
    [InlineData("con:aux*?|<>", "con_aux")]
    [InlineData("!!!", "migration")]
    [InlineData("", "migration")]
    public void Description_becomes_a_safe_file_name(string description, string expected)
    {
        Assert.Equal(expected, MigrationWriter.SafeName(description));
    }

    [Fact]
    public void Long_description_is_cut_without_a_trailing_underscore()
    {
        var name = MigrationWriter.SafeName(string.Join(' ', Enumerable.Repeat("word", 40)));

        Assert.True(name.Length <= MigrationWriter.MaxNameLength);
        Assert.False(name.EndsWith('_'));
    }
}
