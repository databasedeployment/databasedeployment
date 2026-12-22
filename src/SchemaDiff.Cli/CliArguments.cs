using SchemaDiff.Core.Extraction;
using SchemaDiff.Core.Jobs;
using SchemaDiff.Core.Normalization;

namespace SchemaDiff.Cli;

internal enum CliCommand { Help, Compare, Script, List, Init, Migrate, Snapshot, Probe }

internal enum MigrateAction { New, Status, Apply, Drift }

internal enum ReportFormat { None, Html, Json }

/// <summary>Parsed command line. Each command accepts only the options that mean something for it.</summary>
internal sealed class CliArguments
{
    public CliCommand Command { get; private init; }

    /// <summary>Command whose help was asked for with <c>help &lt;command&gt;</c> or <c>&lt;command&gt; --help</c>.</summary>
    public CliCommand? HelpTopic { get; private init; }

    public MigrateAction? Migrate { get; private init; }

    public string? Source { get; private init; }
    public string? Target { get; private init; }
    public string? Config { get; private init; }
    public IReadOnlyList<string> Databases { get; private init; } = [];

    /// <summary>Snapshot file used instead of a live source or target.</summary>
    public string? SourceSnapshot { get; private init; }
    public string? TargetSnapshot { get; private init; }

    public string? Selection { get; private init; }
    public bool All { get; private init; }
    public bool Interactive { get; private init; }

    /// <summary>Script file for <c>script</c>, report for <c>compare</c>, snapshot for <c>snapshot export</c>, configuration for <c>init</c>.</summary>
    public string? OutputPath { get; private init; }

    public ReportFormat Report { get; private init; }
    public bool ShowTriggers { get; private init; }

    public bool AllowDataLoss { get; private init; }
    public bool NoDrops { get; private init; }
    public IReadOnlyList<ObjectPattern> Include { get; private init; } = [];
    public IReadOnlyList<ObjectPattern> Exclude { get; private init; } = [];
    public string? RollbackPath { get; private init; }

    public string? MigrationsDirectory { get; private init; }
    public string? MigrationName { get; private init; }

    public int Details { get; private init; } = 30;
    public int MaxQueries { get; private init; } = 16;

    /// <summary>Jobs compared at the same time.</summary>
    public int Parallel { get; private init; } = ComparisonRunner.DefaultParallelJobs;

    public bool CaseSensitive { get; private init; }
    public bool KeepSystemNames { get; private init; }
    public bool RespectWhitespace { get; private init; }
    public bool RespectComments { get; private init; }
    public bool IgnoreIndexPhysicalOptions { get; private init; }
    public bool IgnoreColumnOrder { get; private init; }
    public bool Verbose { get; private init; }

    /// <summary>True when one side comes from a snapshot file.</summary>
    public bool UsesSnapshot => SourceSnapshot is not null || TargetSnapshot is not null;

    /// <summary>True when any comparison option differs from its default.</summary>
    public bool HasComparisonOptions =>
        CaseSensitive || KeepSystemNames || RespectWhitespace || RespectComments || IgnoreIndexPhysicalOptions || IgnoreColumnOrder;

    public SnapshotOptions ToSnapshotOptions() => new()
    {
        Normalization = new NormalizationOptions(
            IgnoreWhitespace: !RespectWhitespace,
            IgnoreComments: !RespectComments),
        IgnoreSystemNamedConstraints = !KeepSystemNames,
        IgnoreIndexPhysicalOptions = IgnoreIndexPhysicalOptions,
        IgnoreColumnOrder = IgnoreColumnOrder,
        CaseSensitiveNames = CaseSensitive,
        // Scripts, migrations and reports need the original text of the objects.
        KeepDisplayScripts = Command is CliCommand.Script or CliCommand.Migrate or CliCommand.Snapshot
                             || Report != ReportFormat.None,
    };

    private static readonly Dictionary<string, CliCommand> Commands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["compare"] = CliCommand.Compare,
        ["script"] = CliCommand.Script,
        ["list"] = CliCommand.List,
        ["init"] = CliCommand.Init,
        ["migrate"] = CliCommand.Migrate,
        ["snapshot"] = CliCommand.Snapshot,
        ["probe"] = CliCommand.Probe,
        ["help"] = CliCommand.Help,
    };

    private static readonly Dictionary<string, MigrateAction> MigrateActions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["new"] = MigrateAction.New,
        ["status"] = MigrateAction.Status,
        ["apply"] = MigrateAction.Apply,
        ["drift"] = MigrateAction.Drift,
    };

    public static bool TryParseCommand(string name, out CliCommand command) =>
        Commands.TryGetValue(name, out command);

    /// <summary>Returns the parsed arguments, or null with an error message for the user.</summary>
    public static (CliArguments? Arguments, string? Error) Parse(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "/?")
            return (new CliArguments { Command = CliCommand.Help }, null);

        if (!TryParseCommand(args[0], out var command))
            return (null, $"Unknown command '{args[0]}'.");

        if (command == CliCommand.Help)
        {
            if (args.Length == 1) return (new CliArguments { Command = CliCommand.Help }, null);
            if (args.Length == 2 && TryParseCommand(args[1], out var topic) && topic != CliCommand.Help)
                return (new CliArguments { Command = CliCommand.Help, HelpTopic = topic }, null);
            return (null, $"There is no help topic '{string.Join(' ', args[1..])}'.");
        }

        if (args.Skip(1).Any(a => a is "--help" or "-h"))
            return (new CliArguments { Command = CliCommand.Help, HelpTopic = command }, null);

        return command switch
        {
            CliCommand.Init => ParseInit(args),
            CliCommand.Migrate => ParseMigrate(args),
            CliCommand.Snapshot => ParseSnapshot(args),
            _ => ParseOptions(command, null, args, 1),
        };
    }

    private static (CliArguments?, string?) ParseInit(string[] args)
    {
        if (args.Length != 2 || args[1].StartsWith('-'))
            return (null, "init needs exactly one argument, the path of the file to write.");

        return (new CliArguments { Command = CliCommand.Init, OutputPath = args[1] }, null);
    }

    private static (CliArguments?, string?) ParseMigrate(string[] args)
    {
        if (args.Length < 2 || !MigrateActions.TryGetValue(args[1], out var action))
            return (null, "migrate needs one of new, status, apply or drift, for example 'schemadiff migrate status'.");
        return ParseOptions(CliCommand.Migrate, action, args, 2);
    }

    private static (CliArguments?, string?) ParseSnapshot(string[] args)
    {
        if (args.Length < 2 || !string.Equals(args[1], "export", StringComparison.OrdinalIgnoreCase))
            return (null, "snapshot needs 'export', for example 'schemadiff snapshot export -s <conn> --out prod.sdsnap'.");
        return ParseOptions(CliCommand.Snapshot, null, args, 2);
    }

    /// <summary>The options every command and sub command accepts.</summary>
    private static HashSet<string> Allowed(CliCommand command, MigrateAction? action)
    {
        string[] comparison =
        [
            "--case-sensitive", "--keep-system-names", "--respect-whitespace", "--respect-comments",
            "--ignore-index-physical", "--ignore-column-order", "--max-queries",
        ];
        string[] deployment = ["--allow-data-loss", "--include", "--exclude", "--no-drops"];
        string[] jobs = ["--source", "--target", "--config", "--databases"];
        string[] running = ["--jobs", "--all", "--select", "--parallel", "--source-snapshot", "--target-snapshot"];

        IEnumerable<string> options = command switch
        {
            CliCommand.Compare => [.. jobs, .. running, .. comparison, "--details", "--report", "--out", "--triggers"],
            CliCommand.Script => [.. jobs, .. running, .. comparison, .. deployment, "--out", "--rollback"],
            CliCommand.List => jobs,
            CliCommand.Migrate => action switch
            {
                MigrateAction.New => [.. comparison, .. deployment, "--dir", "--source", "--target", "--name"],
                MigrateAction.Status or MigrateAction.Apply => ["--dir", "--target"],
                _ => ["--target"],
            },
            CliCommand.Snapshot => [.. comparison, "--source", "--out"],
            CliCommand.Probe => ["--source"],
            _ => [],
        };
        return [.. options, "--verbose"];
    }

    private static readonly Dictionary<string, string> ShortNames = new(StringComparer.Ordinal)
    {
        ["-s"] = "--source",
        ["-t"] = "--target",
        ["-c"] = "--config",
        ["-j"] = "--jobs",
        ["-a"] = "--all",
        ["-p"] = "--parallel",
        ["-d"] = "--details",
        ["-o"] = "--out",
        ["-n"] = "--name",
        ["-v"] = "--verbose",
    };

    private static (CliArguments?, string?) ParseOptions(CliCommand command, MigrateAction? action, string[] args, int start)
    {
        string? source = null, target = null, config = null, selection = null, output = null;
        string? sourceSnapshot = null, targetSnapshot = null, rollback = null, directory = null, name = null;
        var databases = new List<string>();
        IReadOnlyList<ObjectPattern> include = [], exclude = [];
        var report = ReportFormat.None;
        int details = 30, maxQueries = 16, parallel = ComparisonRunner.DefaultParallelJobs;
        bool all = false, interactive = false, verbose = false, triggers = false, allowDataLoss = false, noDrops = false;
        bool caseSensitive = false, keepSystemNames = false, respectWhitespace = false;
        bool respectComments = false, ignoreIndexPhysical = false, ignoreColumnOrder = false;

        var allowed = Allowed(command, action);
        var commandName = action is null ? command.ToString().ToLowerInvariant() : $"migrate {action.ToString()!.ToLowerInvariant()}";

        for (var i = start; i < args.Length; i++)
        {
            var given = args[i];
            var option = ShortNames.GetValueOrDefault(given, given);
            string? error = null;

            if (!allowed.Contains(option))
                return (null, $"Unknown option '{given}' for {commandName}.");

            string? Value()
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) return args[++i];
                error = $"{given} needs a value.";
                return null;
            }

            int Number(int minimum)
            {
                var text = Value();
                if (text is null) return minimum;
                if (int.TryParse(text, out var parsed) && parsed >= minimum) return parsed;
                error = $"{given} needs a whole number of at least {minimum}, '{text}' is not one.";
                return minimum;
            }

            IReadOnlyList<ObjectPattern> Patterns()
            {
                var text = Value();
                if (text is null) return [];
                try
                {
                    return ObjectPattern.ParseList(text);
                }
                catch (ArgumentException ex)
                {
                    error = $"{given}: {ex.Message}";
                    return [];
                }
            }

            switch (option)
            {
                case "--source": source = Value(); break;
                case "--target": target = Value(); break;
                case "--config": config = Value(); break;
                case "--databases":
                    databases.AddRange((Value() ?? string.Empty)
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--source-snapshot": sourceSnapshot = Value(); break;
                case "--target-snapshot": targetSnapshot = Value(); break;
                case "--verbose": verbose = true; break;

                case "--jobs": selection = Value(); break;
                case "--all": all = true; break;
                case "--select": interactive = true; break;
                case "--parallel": parallel = Number(1); break;
                case "--max-queries": maxQueries = Number(1); break;
                case "--case-sensitive": caseSensitive = true; break;
                case "--keep-system-names": keepSystemNames = true; break;
                case "--respect-whitespace": respectWhitespace = true; break;
                case "--respect-comments": respectComments = true; break;
                case "--ignore-index-physical": ignoreIndexPhysical = true; break;
                case "--ignore-column-order": ignoreColumnOrder = true; break;

                case "--details": details = Number(0); break;
                case "--triggers": triggers = true; break;
                case "--out": output = Value(); break;
                case "--report":
                    var format = Value();
                    if (format is null) break;
                    report = format.ToLowerInvariant() switch
                    {
                        "html" => ReportFormat.Html,
                        "json" => ReportFormat.Json,
                        _ => ReportFormat.None,
                    };
                    if (report == ReportFormat.None) error = $"--report is html or json, '{format}' is neither.";
                    break;

                case "--allow-data-loss": allowDataLoss = true; break;
                case "--no-drops": noDrops = true; break;
                case "--include": include = Patterns(); break;
                case "--exclude": exclude = Patterns(); break;
                case "--rollback": rollback = Value(); break;

                case "--dir": directory = Value(); break;
                case "--name": name = Value(); break;
            }

            if (error is not null) return (null, error);
        }

        var arguments = new CliArguments
        {
            Command = command,
            Migrate = action,
            Source = source,
            Target = target,
            Config = config,
            Databases = databases,
            SourceSnapshot = sourceSnapshot,
            TargetSnapshot = targetSnapshot,
            Selection = selection,
            All = all,
            Interactive = interactive,
            OutputPath = output,
            Report = report,
            ShowTriggers = triggers,
            AllowDataLoss = allowDataLoss,
            NoDrops = noDrops,
            Include = include,
            Exclude = exclude,
            RollbackPath = rollback,
            MigrationsDirectory = directory,
            MigrationName = name,
            Details = details,
            MaxQueries = maxQueries,
            Parallel = parallel,
            CaseSensitive = caseSensitive,
            KeepSystemNames = keepSystemNames,
            RespectWhitespace = respectWhitespace,
            RespectComments = respectComments,
            IgnoreIndexPhysicalOptions = ignoreIndexPhysical,
            IgnoreColumnOrder = ignoreColumnOrder,
            Verbose = verbose,
        };

        var problem = command switch
        {
            CliCommand.Compare or CliCommand.Script or CliCommand.List => CheckJobs(arguments),
            CliCommand.Migrate => CheckMigrate(arguments),
            CliCommand.Snapshot => source is null || output is null
                ? "snapshot export needs --source <conn> and --out <file>."
                : null,
            CliCommand.Probe => source is null ? "probe needs --source <conn>, the database to probe." : null,
            _ => null,
        };
        return problem is null ? (arguments, null) : (null, problem);
    }

    private static string? CheckJobs(CliArguments a)
    {
        if (a.Source is not null && a.SourceSnapshot is not null)
            return "Use either --source or --source-snapshot, not both.";
        if (a.Target is not null && a.TargetSnapshot is not null)
            return "Use either --target or --target-snapshot, not both.";

        var hasSource = a.Source is not null || a.SourceSnapshot is not null;
        var hasTarget = a.Target is not null || a.TargetSnapshot is not null;

        if (a.Config is not null && (hasSource || hasTarget))
            return "Use either --config or --source with --target, not both.";

        if (a.Config is null && (!hasSource || !hasTarget))
            return "Give the jobs with --config <file>, or a single pair with --source and --target " +
                   "(either side may be a snapshot file with --source-snapshot or --target-snapshot).";

        if (a.Databases.Count > 0 && (a.Config is not null || a.UsesSnapshot))
            return "--databases only works with --source and --target.";

        if (a.All && a.Selection is not null)
            return "Use either --all or --jobs, not both.";

        if (a.Command == CliCommand.Script && a.OutputPath is null)
            return "script needs --out <file> for the generated script.";

        if (a.Command == CliCommand.Compare && (a.Report == ReportFormat.None) != (a.OutputPath is null))
            return "--report and --out go together, for example --report html --out report.html.";

        return null;
    }

    private static string? CheckMigrate(CliArguments a) => a.Migrate switch
    {
        MigrateAction.New when a.MigrationsDirectory is null || a.Source is null || a.Target is null || string.IsNullOrWhiteSpace(a.MigrationName) =>
            "migrate new needs --dir <folder>, --source <conn>, --target <conn> and --name <description>.",
        MigrateAction.Status or MigrateAction.Apply when a.MigrationsDirectory is null || a.Target is null =>
            $"migrate {a.Migrate.ToString()!.ToLowerInvariant()} needs --dir <folder> and --target <conn>.",
        MigrateAction.Drift when a.Target is null =>
            "migrate drift needs --target <conn>.",
        _ => null,
    };
}
