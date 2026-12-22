namespace SchemaDiff.Cli.Tests;

public class CliArgumentsTests
{
    private static CliArguments Parse(params string[] args)
    {
        var (arguments, error) = CliArguments.Parse(args);
        Assert.True(arguments is not null, error);
        return arguments!;
    }

    private static string Error(params string[] args)
    {
        var (arguments, error) = CliArguments.Parse(args);
        Assert.Null(arguments);
        return error!;
    }

    [Theory]
    [InlineData]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("help")]
    public void No_command_or_help_shows_the_general_help(params string[] args)
    {
        var arguments = Parse(args);

        Assert.Equal(CliCommand.Help, arguments.Command);
        Assert.Null(arguments.HelpTopic);
    }

    [Theory]
    [InlineData("compare", "help", "compare")]
    [InlineData("script", "script", "--help")]
    [InlineData("list", "list", "-h")]
    [InlineData("init", "init", "--help")]
    public void Help_can_be_asked_for_one_command(string topic, params string[] args)
    {
        var arguments = Parse(args);

        Assert.Equal(CliCommand.Help, arguments.Command);
        Assert.True(CliArguments.TryParseCommand(topic, out var expected));
        Assert.Equal(expected, arguments.HelpTopic);
    }

    [Fact]
    public void Commands_are_not_case_sensitive()
    {
        Assert.Equal(CliCommand.Compare, Parse("COMPARE", "-c", "jobs.json").Command);
    }

    [Fact]
    public void An_unknown_command_is_an_error()
    {
        Assert.Contains("Unknown command 'diff'", Error("diff", "-c", "jobs.json"));
    }

    [Fact]
    public void Compare_reads_jobs_selection_and_options()
    {
        var arguments = Parse("compare", "-c", "jobs.json", "-j", "1,3-5", "-d", "10", "--max-queries", "4",
            "--parallel", "2", "--case-sensitive", "--respect-comments", "--ignore-index-physical");

        Assert.Equal(CliCommand.Compare, arguments.Command);
        Assert.Equal("jobs.json", arguments.Config);
        Assert.Equal("1,3-5", arguments.Selection);
        Assert.Equal(10, arguments.Details);
        Assert.Equal(4, arguments.MaxQueries);
        Assert.Equal(2, arguments.Parallel);
        Assert.True(arguments.CaseSensitive);
        Assert.True(arguments.RespectComments);
        Assert.True(arguments.IgnoreIndexPhysicalOptions);
    }

    [Fact]
    public void Comparison_options_reach_the_snapshot_options()
    {
        var options = Parse("compare", "-c", "jobs.json", "--case-sensitive", "--keep-system-names",
            "--respect-whitespace", "--ignore-column-order").ToSnapshotOptions();

        Assert.True(options.CaseSensitiveNames);
        Assert.False(options.IgnoreSystemNamedConstraints);
        Assert.False(options.Normalization.IgnoreWhitespace);
        Assert.True(options.Normalization.IgnoreComments);
        Assert.True(options.IgnoreColumnOrder);
        Assert.False(options.KeepDisplayScripts);
    }

    [Fact]
    public void Defaults_match_the_comparison_defaults()
    {
        var options = Parse("compare", "-c", "jobs.json").ToSnapshotOptions();

        Assert.True(options.IgnoreSystemNamedConstraints);
        Assert.True(options.Normalization.IgnoreWhitespace);
        Assert.False(options.CaseSensitiveNames);
    }

    [Fact]
    public void Script_keeps_the_definitions_it_needs()
    {
        var arguments = Parse("script", "-s", "a", "-t", "b", "--out", "deploy.sql");

        Assert.Equal("deploy.sql", arguments.OutputPath);
        Assert.True(arguments.ToSnapshotOptions().KeepDisplayScripts);
    }

    [Fact]
    public void Script_needs_an_output_file()
    {
        Assert.Contains("--out", Error("script", "-c", "jobs.json"));
    }

    [Fact]
    public void Databases_are_split_on_commas()
    {
        var arguments = Parse("compare", "-s", "a", "-t", "b", "--databases", "Sales, Billing,,Hr");

        Assert.Equal(["Sales", "Billing", "Hr"], arguments.Databases);
    }

    [Theory]
    [InlineData("compare")]
    [InlineData("compare", "-s", "a")]
    [InlineData("list", "-t", "b")]
    public void A_job_source_is_required(params string[] args)
    {
        Assert.Contains("--config", Error(args));
    }

    [Fact]
    public void Config_and_a_single_pair_cannot_be_mixed()
    {
        Assert.Contains("not both", Error("compare", "-c", "jobs.json", "-s", "a", "-t", "b"));
    }

    [Fact]
    public void All_and_jobs_cannot_be_mixed()
    {
        Assert.Contains("not both", Error("compare", "-c", "jobs.json", "--all", "--jobs", "1"));
    }

    [Theory]
    [InlineData("compare", "-c", "jobs.json", "--rollback", "x.sql")]
    [InlineData("compare", "-c", "jobs.json", "--allow-data-loss")]
    [InlineData("probe", "-s", "a", "--target", "b")]
    [InlineData("migrate", "drift", "-t", "a", "--dir", "m")]
    [InlineData("snapshot", "export", "-s", "a", "-o", "x", "--all")]
    [InlineData("script", "-c", "jobs.json", "--out", "x.sql", "--details", "5")]
    [InlineData("list", "-c", "jobs.json", "--all")]
    [InlineData("compare", "-c", "jobs.json", "--colour")]
    public void Options_that_do_not_belong_to_the_command_are_rejected(params string[] args)
    {
        Assert.Contains("Unknown option", Error(args));
    }

    [Theory]
    [InlineData("compare", "-c")]
    [InlineData("compare", "-c", "jobs.json", "--jobs", "--all")]
    public void A_missing_value_is_an_error(params string[] args)
    {
        Assert.Contains("needs a value", Error(args));
    }

    [Theory]
    [InlineData("--details", "many")]
    [InlineData("--details", "-1")]
    [InlineData("--max-queries", "0")]
    [InlineData("--parallel", "0")]
    [InlineData("-p", "two")]
    public void Numbers_are_validated(string option, string value)
    {
        Assert.Contains("whole number", Error("compare", "-c", "jobs.json", option, value));
    }

    [Fact]
    public void Four_jobs_run_at_the_same_time_by_default()
    {
        Assert.Equal(4, Parse("compare", "-c", "jobs.json").Parallel);
        Assert.Equal(1, Parse("script", "-c", "jobs.json", "-o", "x.sql", "-p", "1").Parallel);
        Assert.Contains("Unknown option '--parallel'", Error("list", "-c", "jobs.json", "--parallel", "2"));
    }

    [Fact]
    public void Script_reads_the_deployment_options()
    {
        var arguments = Parse("script", "-s", "a", "-t", "b", "-o", "deploy.sql", "--allow-data-loss", "--no-drops",
            "--include", "dbo.Customer,Table:sales.*", "--exclude", "Procedure:dbo.Legacy*", "--rollback", "undo.sql");

        Assert.True(arguments.AllowDataLoss);
        Assert.True(arguments.NoDrops);
        Assert.Equal(["dbo.Customer", "Table:sales.*"], arguments.Include.Select(p => p.Text));
        Assert.Equal("Procedure:dbo.Legacy*", Assert.Single(arguments.Exclude).Text);
        Assert.Equal("undo.sql", arguments.RollbackPath);
    }

    [Fact]
    public void Safe_mode_is_on_by_default()
    {
        var arguments = Parse("script", "-s", "a", "-t", "b", "-o", "deploy.sql");

        Assert.False(arguments.AllowDataLoss);
        Assert.Empty(arguments.Include);
        Assert.Null(arguments.RollbackPath);
    }

    [Fact]
    public void A_bad_object_pattern_is_an_argument_error()
    {
        Assert.Contains("--include: 'Widget' in 'Widget:dbo.X' is not an object kind",
            Error("script", "-s", "a", "-t", "b", "-o", "x.sql", "--include", "Widget:dbo.X"));
    }

    [Theory]
    [InlineData("html", "Html")]
    [InlineData("JSON", "Json")]
    public void Compare_reads_the_report_format(string format, string expectedName)
    {
        var expected = Enum.Parse<ReportFormat>(expectedName);
        var arguments = Parse("compare", "-c", "jobs.json", "--report", format, "--out", "r");

        Assert.Equal(expected, arguments.Report);
        Assert.Equal("r", arguments.OutputPath);
        Assert.True(arguments.ToSnapshotOptions().KeepDisplayScripts);
    }

    [Theory]
    [InlineData("compare", "-c", "jobs.json", "--report", "pdf", "--out", "r", "html or json")]
    [InlineData("compare", "-c", "jobs.json", "--report", "html", "go together")]
    [InlineData("compare", "-c", "jobs.json", "--out", "r.html", "go together")]
    public void Report_and_out_are_checked(params string[] args)
    {
        Assert.Contains(args[^1], Error(args[..^1]));
    }

    [Fact]
    public void A_snapshot_file_can_replace_either_side()
    {
        var target = Parse("compare", "-s", "a", "--target-snapshot", "prod.sdsnap");
        var both = Parse("script", "--source-snapshot", "dev.sdsnap", "--target-snapshot", "prod.sdsnap", "-o", "x.sql");

        Assert.Equal("prod.sdsnap", target.TargetSnapshot);
        Assert.True(target.UsesSnapshot);
        Assert.Equal("dev.sdsnap", both.SourceSnapshot);
    }

    [Theory]
    [InlineData("compare", "-s", "a", "--source-snapshot", "x", "-t", "b", "either --source or --source-snapshot")]
    [InlineData("compare", "-s", "a", "-t", "b", "--target-snapshot", "x", "either --target or --target-snapshot")]
    [InlineData("compare", "-c", "jobs.json", "--target-snapshot", "x", "not both")]
    [InlineData("compare", "-s", "a", "--target-snapshot", "x", "--databases", "A,B", "--databases only works")]
    public void Snapshot_inputs_are_checked(params string[] args)
    {
        Assert.Contains(args[^1], Error(args[..^1]));
    }

    [Theory]
    [InlineData("new", "New")]
    [InlineData("STATUS", "Status")]
    [InlineData("apply", "Apply")]
    [InlineData("drift", "Drift")]
    public void Migrate_reads_its_action(string action, string expectedName)
    {
        var expected = Enum.Parse<MigrateAction>(expectedName);
        var args = expected switch
        {
            MigrateAction.New => new[] { "migrate", action, "--dir", "m", "-s", "a", "-t", "b", "-n", "add phone" },
            MigrateAction.Drift => ["migrate", action, "-t", "b"],
            _ => ["migrate", action, "--dir", "m", "-t", "b"],
        };

        var arguments = Parse(args);

        Assert.Equal(CliCommand.Migrate, arguments.Command);
        Assert.Equal(expected, arguments.Migrate);
        Assert.Equal("b", arguments.Target);
    }

    [Theory]
    [InlineData("migrate", "one of new, status, apply or drift")]
    [InlineData("migrate", "undo", "one of new, status, apply or drift")]
    [InlineData("migrate", "new", "--dir", "m", "-s", "a", "-t", "b", "needs --dir <folder>, --source <conn>, --target <conn> and --name")]
    [InlineData("migrate", "status", "-t", "b", "needs --dir <folder> and --target")]
    [InlineData("migrate", "apply", "--dir", "m", "needs --dir <folder> and --target")]
    [InlineData("migrate", "drift", "needs --target")]
    [InlineData("snapshot", "needs 'export'")]
    [InlineData("snapshot", "export", "-s", "a", "needs --source <conn> and --out")]
    [InlineData("probe", "needs --source")]
    public void Required_options_of_the_server_commands_are_named(params string[] args)
    {
        Assert.Contains(args[^1], Error(args[..^1]));
    }

    [Fact]
    public void Snapshot_export_keeps_the_definitions_and_the_options()
    {
        var arguments = Parse("snapshot", "export", "-s", "a", "-o", "prod.sdsnap", "--ignore-column-order");

        Assert.Equal(CliCommand.Snapshot, arguments.Command);
        Assert.Equal("prod.sdsnap", arguments.OutputPath);
        Assert.True(arguments.ToSnapshotOptions().KeepDisplayScripts);
        Assert.True(arguments.ToSnapshotOptions().IgnoreColumnOrder);
    }

    [Theory]
    [InlineData("migrate", "migrate", "--help")]
    [InlineData("migrate", "migrate", "status", "-h")]
    [InlineData("snapshot", "help", "snapshot")]
    [InlineData("probe", "probe", "--help")]
    public void Help_works_for_the_server_commands(string topic, params string[] args)
    {
        var arguments = Parse(args);

        Assert.Equal(CliCommand.Help, arguments.Command);
        Assert.True(CliArguments.TryParseCommand(topic, out var expected));
        Assert.Equal(expected, arguments.HelpTopic);
    }

    [Fact]
    public void Init_takes_exactly_one_path()
    {
        Assert.Equal("jobs.json", Parse("init", "jobs.json").OutputPath);
        Assert.Contains("exactly one", Error("init"));
        Assert.Contains("exactly one", Error("init", "a.json", "b.json"));
    }

    [Fact]
    public void Help_for_an_unknown_topic_is_an_error()
    {
        Assert.Contains("no help topic", Error("help", "deploy"));
    }
}
