using SchemaDiff.Core.Model;
using SchemaDiff.Core.Scripting;
using static SchemaDiff.Core.Tests.TestFactory;

namespace SchemaDiff.Core.Tests;

/// <summary>Database scoped configurations and plan guides.</summary>
public class SettingsScriptTests
{
    private static readonly ObjectKey DatabaseKey = new(string.Empty, "(database)", ObjectKind.Database);

    private static ObjectKey Guide(string name) => new(string.Empty, name, ObjectKind.PlanGuide);

    private static ObjectSnapshot Settings(int hash, params string[] lines)
    {
        var snapshot = Obj(DatabaseKey, (UInt128)hash).WithPart("definition", "database");
        return lines.Length == 0 ? snapshot : snapshot.WithPart("scopedConfiguration", string.Join('\n', lines));
    }

    private static ObjectSnapshot GuideObj(string name, int hash, bool disabled, string hints = "OPTION (MAXDOP 1)")
    {
        var snapshot = Obj(Guide(name), (UInt128)hash)
            .WithPart("definition", $"planguide|type=SQL|scope=-|batch=-|params=-|hints={hints}|query=SELECT 1|disabled={(disabled ? 1 : 0)}")
            .WithScript($"EXEC sp_create_plan_guide\n    @name = N'{name}',\n    @stmt = N'SELECT 1',\n    @type = N'SQL',\n    @hints = N'{hints}';");
        snapshot.IsDisabled = disabled;
        return snapshot;
    }

    private static string Scoped(ObjectSnapshot source, ObjectSnapshot target) =>
        SettingsScriptGenerator.ScopedConfiguration(FixtureCompare.Compare(Database("dev", [source]), Database("prod", [target]))).Sql;

    [Fact]
    public void Changed_setting_is_set_to_the_source_value()
    {
        var sql = Scoped(Settings(1, "dbconfig|MAXDOP|value=4|secondary=-"), Settings(2, "dbconfig|MAXDOP|value=8|secondary=-"));

        Assert.Contains("ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 4;", sql);
    }

    [Fact]
    public void Setting_that_is_default_on_the_target_is_set()
    {
        var sql = Scoped(Settings(1, "dbconfig|LEGACY_CARDINALITY_ESTIMATION|value=1|secondary=-"), Settings(2));

        Assert.Contains("ALTER DATABASE SCOPED CONFIGURATION SET LEGACY_CARDINALITY_ESTIMATION = ON;", sql);
    }

    [Fact]
    public void Setting_back_at_its_default_in_the_source_is_reported()
    {
        var script = SettingsScriptGenerator.ScopedConfiguration(FixtureCompare.Compare(
            Database("dev", [Settings(1)]), Database("prod", [Settings(2, "dbconfig|MAXDOP|value=8|secondary=-")])));

        Assert.Empty(script.Sql);
        Assert.Contains(script.Skipped, s => s.Reason.Contains("MAXDOP", StringComparison.Ordinal));
    }

    [Fact]
    public void Secondary_value_is_set_or_returned_to_primary()
    {
        var set = Scoped(Settings(1, "dbconfig|MAXDOP|value=4|secondary=2"), Settings(2, "dbconfig|MAXDOP|value=4|secondary=-"));
        var back = Scoped(Settings(1, "dbconfig|MAXDOP|value=4|secondary=-"), Settings(2, "dbconfig|MAXDOP|value=4|secondary=2"));

        Assert.Contains("ALTER DATABASE SCOPED CONFIGURATION FOR SECONDARY SET MAXDOP = 2;", set);
        Assert.DoesNotContain("SET MAXDOP = 4", set);
        Assert.Contains("ALTER DATABASE SCOPED CONFIGURATION FOR SECONDARY SET MAXDOP = PRIMARY;", back);
    }

    [Theory]
    [InlineData("MAXDOP", "4", "4")]
    [InlineData("IDENTITY_CACHE", "0", "OFF")]
    [InlineData("PARAMETER_SNIFFING", "1", "ON")]
    [InlineData("ELEVATE_ONLINE", "WHEN_SUPPORTED", "WHEN_SUPPORTED")]
    [InlineData("LEDGER_DIGEST_STORAGE_ENDPOINT", "https://x.example/y", "N'https://x.example/y'")]
    public void Values_are_rendered_as_t_sql(string name, string value, string expected)
    {
        Assert.Equal(expected, SettingsScriptGenerator.Render(name, value));
    }

    [Fact]
    public void New_plan_guide_is_created_from_its_script()
    {
        var script = SettingsScriptGenerator.PlanGuides(FixtureCompare.Compare(Database("dev", [GuideObj("pg", 1, false)]), Database("prod", [])));

        Assert.Contains("EXEC sp_create_plan_guide", script.Sql);
        Assert.Contains(Guide("pg"), script.Included);
    }

    [Fact]
    public void Changed_plan_guide_is_dropped_first_and_created_again()
    {
        var result = FixtureCompare.Compare(
            Database("dev", [GuideObj("pg", 1, false, "OPTION (MAXDOP 2)")]),
            Database("prod", [GuideObj("pg", 2, false)]));

        Assert.Contains("EXEC sys.sp_control_plan_guide N'DROP', N'pg';", SettingsScriptGenerator.PlanGuideDrops(result).Sql);
        Assert.Contains("@hints = N'OPTION (MAXDOP 2)'", SettingsScriptGenerator.PlanGuides(result).Sql);
    }

    [Fact]
    public void Plan_guide_whose_only_change_is_its_state_is_switched()
    {
        var result = FixtureCompare.Compare(Database("dev", [GuideObj("pg", 1, true)]), Database("prod", [GuideObj("pg", 2, false)]));

        Assert.Empty(SettingsScriptGenerator.PlanGuideDrops(result).Sql);
        Assert.Equal("EXEC sys.sp_control_plan_guide N'DISABLE', N'pg';", SettingsScriptGenerator.PlanGuides(result).Sql.Split('\n')[0].TrimEnd());
    }

    [Fact]
    public void Removed_plan_guide_is_dropped_unless_drops_are_off()
    {
        var result = FixtureCompare.Compare(Database("dev", []), Database("prod", [GuideObj("old", 1, false)]));

        Assert.Contains("IF EXISTS (SELECT 1 FROM sys.plan_guides WHERE name = N'old')", SettingsScriptGenerator.PlanGuideDrops(result).Sql);
        var off = SettingsScriptGenerator.PlanGuideDrops(result, includeDrops: false);
        Assert.Empty(off.Sql);
        Assert.Single(off.Skipped);
    }
}
