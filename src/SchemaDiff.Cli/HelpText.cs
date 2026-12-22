namespace SchemaDiff.Cli;

internal static class HelpText
{
    public static string For(CliCommand? command) => command switch
    {
        CliCommand.Compare => Compare,
        CliCommand.Script => Script,
        CliCommand.List => List,
        CliCommand.Init => Init,
        CliCommand.Migrate => Migrate,
        CliCommand.Snapshot => Snapshot,
        CliCommand.Probe => Probe,
        _ => General,
    };

    private const string JobOptions = """
        Jobs:
          -c, --config <file>       jobs from a jobs.json file (recommended)
          -s, --source <conn>       source connection string, together with --target
          -t, --target <conn>       target connection string, together with --source
              --databases A,B,C     with --source and --target: one job per database name,
                                    for the same database names on two servers
        """;

    private const string SnapshotInputs = """
        Snapshot files (see 'schemadiff help snapshot'):
              --source-snapshot <file>  use a snapshot file as the source instead of --source
              --target-snapshot <file>  use a snapshot file as the target instead of --target
        One side may be live and the other a file, or both may be files. The live side is
        read with the comparison options stored in the file.
        """;

    private const string SelectionOptions = """
        Selection:
          -j, --jobs <expr>         "1,3" | "2-5" | "NAME1,NAME2" | "1,4-6,NAME" | "all"
          -a, --all                 every job
              --select              choose interactively (the default in a terminal)
          -p, --parallel <n>        jobs compared at the same time (default 4)
        A single job runs without asking. With redirected input a selection is required.
        The jobs run in parallel and each result is printed as soon as its job finishes.
        """;

    private const string ComparisonOptions = """
        Comparison options:
              --case-sensitive         report differences in the casing of object names
              --keep-system-names      compare system generated constraint names too
              --respect-whitespace     count whitespace differences in module bodies
              --respect-comments       count comment differences in module bodies
              --ignore-index-physical  ignore fill factor and padding of indexes
              --ignore-column-order    ignore the order of table columns
              --max-queries <n>        catalog queries running at the same time over all jobs (default 16)
        """;

    private const string DeploymentOptions = """
        Deployment options:
              --allow-data-loss     also script steps that lose data or fail on a table with rows.
                                    Without it safe mode holds them back and lists them.
              --no-drops            do not drop objects that only exist on the target
              --include <list>      only deploy these objects
              --exclude <list>      never deploy these objects, even when --include names them
        A list is comma separated. Each entry is name, schema.name or Kind:schema.name, with
        * and ? as wildcards and [brackets] around names that contain a dot or a comma:
          --include "dbo.Customer,sales.*"   --exclude "Procedure:dbo.Legacy*"
          --include "Table:dbo.Orders,Schema:staging"
        Kinds are Table, View, Procedure, Scalar Function, Inline Function, Table Function,
        Trigger, Synonym, Sequence, Schema, Role, User, User-Defined Type, Table Type and the
        other SSDT object types. Matching ignores case.
        """;

    private const string Common = """
        Other:
          -v, --verbose             print the full error with its stack trace
          -h, --help                help for this command
        """;

    public static readonly string General = $"""
        SchemaDiff - SQL Server schema compare

        usage: schemadiff <command> [options]

        Commands:
          compare   compare the selected jobs, list the differences, write HTML or JSON reports
          script    write a deployment script (safe mode by default) and its rollback
          list      list the defined jobs
          init      write a starter jobs.json
          migrate   manage versioned migrations: new, status, apply, drift
          snapshot  export a database schema to a snapshot file for offline comparison
          probe     show which object classes of a database the comparison covers
          help      show help, "schemadiff help <command>" for one command

        A job is a named source and target pair. The two sides may be on different
        servers and may use different database names. The source is what the schema
        should be, the target is the database that gets changed.

        Exit codes of compare and script:
          0   no job found a difference
          1   at least one job found a difference (indeterminate objects count)
          2   invalid arguments or at least one failed job, even if others found differences
        migrate status, migrate drift and probe use 1 for pending migrations, drift and
        coverage gaps. Every command exits with 2 on an error.

        Examples:
          schemadiff init jobs.json
          schemadiff list -c jobs.json
          schemadiff compare -c jobs.json --jobs "1,3"
          schemadiff compare -s "<conn>" -t "<conn>" --report html --out report.html
          schemadiff script -c jobs.json -j Sales --out sales.sql --rollback sales.rollback.sql
          schemadiff snapshot export -s "<conn>" --out prod.sdsnap
          schemadiff compare -s "<conn>" --target-snapshot prod.sdsnap
          schemadiff migrate new --dir migrations -s "<dev>" -t "<test>" --name "add phone"
          schemadiff migrate apply --dir migrations -t "<prod>"
        """;

    public static readonly string Compare = $"""
        usage: schemadiff compare (--config <file> | --source <conn> --target <conn>) [options]

        Compares each selected job and prints the number of equal, added, removed, changed
        and indeterminate objects, the differences, the tables whose deployment fails or
        loses data while they hold rows, possible renames and triggers whose state changes
        or stays disabled. Objects whose definition cannot be read (encrypted, no VIEW
        DEFINITION) are indeterminate, never equal.

        {JobOptions}

        {SnapshotInputs}

        {SelectionOptions}

        Output:
          -d, --details <n>         differences and risky tables listed per job (default 30, 0 = none)
              --triggers            list the state of every DML trigger, not only the notable ones
              --report <format>     also write a report, html or json, together with --out
          -o, --out <file>          report file. With several jobs the job name goes before
                                    the extension: report.html becomes report.<job>.html
        The HTML report is a single file without external resources. The JSON report holds
        the counts, the differences, the change tree, table risks, renames and triggers.

        {ComparisonOptions}

        {Common}
        """;

    public static readonly string Script = $"""
        usage: schemadiff script (--config <file> | --source <conn> --target <conn>) --out <file> [options]

        Compares each selected job and writes the deployment script that turns the target into
        the source: in dependency order, in one transaction with SET XACT_ABORT ON. Safe mode
        is on by default and leaves out every step that loses data or fails on a table with
        rows. Those steps are listed in the script header and in the output. Everything the
        script does not cover is listed by name.
        With more than one job the job name goes into the file name: sales.sql becomes
        sales.<job>.sql, the same for the rollback file.

          -o, --out <file>          script file to write (required)
              --rollback <file>     also write the script that restores the target schema
                                    as it was before the deployment (not its data)

        {DeploymentOptions}

        {JobOptions}

        {SnapshotInputs}

        {SelectionOptions}

        {ComparisonOptions}

        {Common}
        """;

    public static readonly string List = $"""
        usage: schemadiff list (--config <file> | --source <conn> --target <conn>)

        Lists the defined jobs with their position. compare and script select jobs by
        position or by name.
        Only server and database names are shown, never credentials.

        {JobOptions}

        {Common}
        """;

    public static readonly string Init = """
        usage: schemadiff init <file>

        Writes a starter jobs.json with shared default connections, jobs that use the same
        database name on both sides and examples for different names and servers.
        Edit the connection strings, then use the file with --config.
        """;

    public static readonly string Migrate = $"""
        usage: schemadiff migrate new    --dir <folder> --source <conn> --target <conn> --name <text> [options]
               schemadiff migrate status --dir <folder> --target <conn>
               schemadiff migrate apply  --dir <folder> --target <conn>
               schemadiff migrate drift  --target <conn>

        Versioned migrations live in a folder as V001__description.sql with a
        V001__description.rollback.sql next to it. The target database records every run in
        the table dbo.__SchemaDiffMigrations with the checksum of the file. Comparisons leave
        that table out.

          new      compare the desired schema (--source) with a database at the current
                   migration level (--target) and save the deployment and its rollback as
                   the next version. Safe mode and the selection work as in 'script'.
          status   list applied, pending and changed migrations.
                   Exit code 0 when up to date, 1 when migrations are pending, 2 when an
                   applied file changed after it ran.
          apply    run the pending migrations in version order, each file as written. Generated
                   migrations carry their own transaction, so a failing one leaves nothing
                   behind. The first failure stops the run and is recorded as failed. Nothing
                   runs while an applied file changed.
          drift    check whether the schema changed outside the migrations since the last one
                   ran. Exit code 0 without drift, 1 with drift.

              --dir <folder>        migrations folder
          -s, --source <conn>       desired schema, for 'new'
          -t, --target <conn>       database the migrations are for
          -n, --name <text>         description of a new migration, it becomes part of the file name

        {DeploymentOptions}

        {ComparisonOptions}

        {Common}
        """;

    public static readonly string Snapshot = $"""
        usage: schemadiff snapshot export --source <conn> --out <file> [comparison options]

        Writes the schema of a database to a compressed snapshot file (.sdsnap) with a version
        header and the comparison options it was taken with. compare and script read it with
        --source-snapshot or --target-snapshot, so a database can be compared later, offline,
        or from a machine that cannot reach it. A snapshot keeps the object definitions, so a
        deployment script can be generated against it as well.

          -s, --source <conn>       database to export
          -o, --out <file>          snapshot file to write

        {ComparisonOptions}

        {Common}
        """;

    public static readonly string Probe = $"""
        usage: schemadiff probe --source <conn>

        Counts the objects of every class in a database and shows which classes the comparison
        covers and which it would skip. A class that exists in the database but is not compared
        is a gap: differences in it stay invisible. Also reports modules whose definition cannot
        be read and a missing VIEW DEFINITION permission.
        Exit code 0 when there is no gap, 1 when there are gaps or probes failed.

          -s, --source <conn>       database to probe

        {Common}
        """;
}
