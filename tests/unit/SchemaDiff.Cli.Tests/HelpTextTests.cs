namespace SchemaDiff.Cli.Tests;

public class HelpTextTests
{
    [Fact]
    public void General_help_lists_every_command()
    {
        foreach (var command in new[] { "compare", "script", "list", "init", "migrate", "snapshot", "probe", "help" })
            Assert.Contains($"  {command} ", HelpText.General);
    }

    [Fact]
    public void General_help_states_the_exit_codes()
    {
        Assert.Contains("0   no job found a difference", HelpText.General);
        Assert.Contains("1   at least one job found a difference", HelpText.General);
        Assert.Contains("2   invalid arguments or at least one failed job", HelpText.General);
    }

    [Theory]
    [InlineData("compare", new[] { "--config", "--jobs", "--all", "--select", "--details", "--case-sensitive", "--max-queries", "--parallel" })]
    [InlineData("compare", new[] { "--report", "--out", "--triggers", "--source-snapshot", "--target-snapshot" })]
    [InlineData("script", new[] { "--config", "--out", "--jobs", "--ignore-index-physical", "--parallel" })]
    [InlineData("script", new[] { "--allow-data-loss", "--include", "--exclude", "--rollback", "--no-drops", "Kind:schema.name" })]
    [InlineData("migrate", new[] { "migrate new", "migrate status", "migrate apply", "migrate drift", "--dir", "--name", "__SchemaDiffMigrations" })]
    [InlineData("snapshot", new[] { "snapshot export", "--source", "--out", "--source-snapshot" })]
    [InlineData("probe", new[] { "probe --source", "gap" })]
    [InlineData("list", new[] { "--config", "--source", "--databases" })]
    [InlineData("init", new[] { "init <file>" })]
    public void Command_help_describes_its_options(string command, string[] expected)
    {
        Assert.True(CliArguments.TryParseCommand(command, out var parsed));
        var help = HelpText.For(parsed);

        foreach (var text in expected) Assert.Contains(text, help);
        Assert.Contains($"usage: schemadiff {command}", help);
    }

    [Fact]
    public void Options_of_other_commands_are_not_offered()
    {
        Assert.DoesNotContain("--rollback", HelpText.Compare);
        Assert.DoesNotContain("--allow-data-loss", HelpText.Compare);
        Assert.DoesNotContain("--report", HelpText.Script);
        Assert.DoesNotContain("--jobs", HelpText.Migrate);
        Assert.DoesNotContain("--target", HelpText.Probe);
        Assert.DoesNotContain("--details", HelpText.Script);
        Assert.DoesNotContain("--jobs", HelpText.List);
        Assert.DoesNotContain("--parallel", HelpText.List);
    }
}
