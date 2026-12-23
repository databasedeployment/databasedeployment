# SchemaDiff User Guide

Version 1.0.0. SchemaDiff compares two SQL Server schemas, explains the differences and deploys
them safely. This guide describes the command line tool (`schemadiff`) and the web interface.
Installation is described in the [README](../README.md#install).

Contents:

1. [Concepts](#1-concepts)
2. [Command line reference](#2-command-line-reference)
3. [Web interface](#3-web-interface)
4. [Migrations](#4-migrations)
5. [Snapshots](#5-snapshots)
6. [Benchmark](#6-benchmark)
7. [Troubleshooting](#7-troubleshooting)

## 1. Concepts

**Source and target.** The source is what the schema should be, the target is the database that
gets changed. Every script turns the target into the source.

**Job.** A named source and target pair. The two sides may be on different servers and may use
different database names. Several jobs live in a `jobs.json` file.

**Result.** Every object is added (only in the source), deleted (only on the target), changed,
equal or **indeterminate**. Indeterminate means that its definition could not be read on at least
one side, for example an encrypted module or a login without VIEW DEFINITION. Such an object is
never counted as equal and never deployed.

**Safe mode.** On by default. Steps that lose data or are certain to fail on a table with rows
(dropping a column or a table, narrowing a type, a NOT NULL column without a default) are left out
of the script and listed in its header. Turn it off with `--allow-data-loss` or in the web
interface, after you have checked the steps.

**Deployment script.** Dependency ordered, in one transaction with `SET XACT_ABORT ON`. After
every batch a guard stops later batches when the transaction is gone, so a failed script never
runs half outside the transaction. Full-text DDL and database scoped configurations cannot run in
a transaction, they run before or after it and the header says so.

**Rollback script.** Restores the schema the target had before the deployment. It does not bring
back data that a deployment deleted, which is one more reason for safe mode.

**Connection strings.** Standard SqlClient connection strings. Windows Authentication
(`Integrated Security=true`) works on Windows. On Linux and macOS use a SQL login
(`User ID=...;Password=...`). Add `TrustServerCertificate=True` for servers with a self signed
certificate.

## 2. Command line reference

```
schemadiff <command> [options]
```

| Command | Purpose |
|---|---|
| `compare` | compare the selected jobs, list the differences, write HTML or JSON reports |
| `script` | write a deployment script (safe mode by default) and its rollback |
| `list` | list the defined jobs |
| `init` | write a starter `jobs.json` |
| `migrate` | versioned migrations: `new`, `status`, `apply`, `drift` |
| `snapshot` | export a schema to a snapshot file for offline comparison |
| `probe` | show which object classes of a database the comparison covers |
| `help` | `schemadiff help <command>` shows the help of one command |

Every command accepts `-h` / `--help` and `-v` / `--verbose` (full error with stack trace).

### 2.1 Exit codes

| Code | compare, script | migrate status | migrate drift | probe |
|---|---|---|---|---|
| 0 | no job found a difference | up to date | no drift | no coverage gap |
| 1 | at least one job found a difference, indeterminate objects included | migrations pending | drift found | gaps or failed probes |
| 2 | invalid arguments or at least one failed job | an applied file changed | error | error |

When several jobs run, any failed job gives 2 even if other jobs found differences, otherwise any
difference gives 1. A report that cannot be written is named on the error output but does not change
the exit code, because the comparison itself worked. A deployment script that cannot be written gives 2.

### 2.2 Choosing jobs (compare, script, list)

| Option | Meaning |
|---|---|
| `-c`, `--config <file>` | jobs from a `jobs.json` file (recommended) |
| `-s`, `--source <conn>` | source connection string, together with `--target` |
| `-t`, `--target <conn>` | target connection string, together with `--source` |
| `--databases A,B,C` | with `--source` and `--target`: one job per database name, same names on both servers |
| `--source-snapshot <file>` | use a snapshot file as the source (compare, script) |
| `--target-snapshot <file>` | use a snapshot file as the target (compare, script) |
| `-j`, `--jobs <expr>` | `"1,3"`, `"2-5"`, `"Sales,Billing"`, `"1,4-6,Sales"` or `"all"` |
| `-a`, `--all` | every job |
| `--select` | choose interactively (the default in a terminal) |
| `-p`, `--parallel <n>` | jobs compared at the same time (default 4) |

A single job runs without asking. With redirected input (a pipeline) a selection is required.
The jobs run in parallel and each result is printed as soon as its job finishes. With more than
one job a summary in selection order follows.

### 2.3 Comparison options (compare, script, migrate, snapshot)

| Option | Meaning |
|---|---|
| `--case-sensitive` | report differences in the casing of object names |
| `--keep-system-names` | compare system generated constraint names too |
| `--respect-whitespace` | count whitespace differences in module bodies |
| `--respect-comments` | count comment differences in module bodies |
| `--ignore-index-physical` | ignore fill factor and padding of indexes |
| `--ignore-column-order` | ignore the order of table columns |
| `--max-queries <n>` | catalog queries running at the same time over all jobs (default 16) |

### 2.4 compare

```
schemadiff compare (--config <file> | --source <conn> --target <conn>) [options]
```

Prints for every job the number of objects, equal, added, removed, changed and indeterminate
objects, then the differences, the tables whose deployment fails or loses data while they hold
rows, possible renames and triggers whose state changes or stays disabled.

| Option | Meaning |
|---|---|
| `-d`, `--details <n>` | differences and risky tables listed per job (default 30, 0 = none) |
| `--triggers` | list the state of every DML trigger, not only the notable ones |
| `--report html\|json` | also write a report, together with `--out` |
| `-o`, `--out <file>` | report file. With several jobs the job name goes before the extension: `report.html` becomes `report.<job>.html` |

The HTML report is one file without external resources, it can be mailed or attached to a change
request. The JSON report holds the counts, the differences, the change tree, the table risks, the
renames and the trigger states, for further processing in a pipeline.

Example on the fixture databases:

```
$ schemadiff compare -s "<conn>;Database=SchemaDiff_LayersDev" -t "<conn>;Database=SchemaDiff_LayersProd" -d 5
  Source objects : 15
  Target objects : 15
  Equal          : 12
  Added          : 0
  Removed        : 0
  Changed        : 3

  ~ Table [dbo].[DimEmpty]   [columns]
  ~ Table [dbo].[FactSale]   [columns]
  ~ Trigger [dbo].[trg_FactSale_Guard]   [attributes]

  Deployment risk:
    [DATA LOSS] Table [dbo].[FactSale]  (5,000 rows)
        Description: nvarchar(500) to nvarchar(100) (narrowed, longer values are cut)
        ...
```

### 2.5 script

```
schemadiff script (--config <file> | --source <conn> --target <conn>) --out <file> [options]
```

Writes the deployment script that turns the target into the source. Everything the script does
not cover (held back steps, objects a generator cannot script) is listed by name in the header and
in the output. With more than one job the job name goes into the file names.

| Option | Meaning |
|---|---|
| `-o`, `--out <file>` | script file to write (required) |
| `--rollback <file>` | also write the script that restores the target schema as it was before the deployment |
| `--allow-data-loss` | also script steps that lose data or fail on a table with rows |
| `--no-drops` | do not drop objects that only exist on the target |
| `--include <list>` | only deploy these objects |
| `--exclude <list>` | never deploy these objects, even when `--include` names them |

An object list is comma separated. Each entry is `name`, `schema.name` or `Kind:schema.name`, with
`*` and `?` as wildcards and `[brackets]` around names that contain a dot or a comma. Matching
ignores case. Kinds are the SSDT object types: Table, View, Procedure, Scalar Function, Inline
Function, Table Function, Trigger, Synonym, Sequence, Schema, Role, User, User-Defined Type, Table
Type and the others.

```bash
schemadiff script -c jobs.json -j Sales --out sales.sql --include "dbo.Customer,sales.*"
schemadiff script -c jobs.json -j Sales --out sales.sql --exclude "Procedure:dbo.Legacy*"
```

Example output in safe mode:

```
  Script written : layers.sql
  Safe mode      : on
  Objects        : 3
  Held back      : 7 steps that lose data or fail on a table with rows
      Table [dbo].[FactSale] TenantId: NOT NULL column without a default is added to a table with 5000 rows, it needs a backfill first
      Table [dbo].[FactSale] ObsoleteCode: Column is dropped (varchar(10)), its data is lost
      ...
      Run again with --allow-data-loss to script them.
  Rollback       : layers.rollback.sql  (3 objects restored to the state before the script)
```

Run the script with `sqlcmd -b -i deploy.sql`, in SSMS or from the web interface.

### 2.6 list and init

```
schemadiff init jobs.json
schemadiff list -c jobs.json
```

`init` writes a starter file with shared default connections, jobs with the same database name on
both sides and examples for different names and servers. `list` shows the jobs with their
position, never their credentials. Format of `jobs.json`:

| Field | Where | Meaning |
|---|---|---|
| `defaults.source`, `defaults.target` | top level | connection strings every job starts from |
| `name` | job | name used by `--jobs` and in file names, defaults to the database name |
| `database` | job | same database name on both sides |
| `sourceDatabase`, `targetDatabase` | job | different database names |
| `source`, `target` | job | full connection strings of this job, override the defaults |

### 2.7 migrate

See [Migrations](#4-migrations).

| Subcommand | Usage |
|---|---|
| `new` | `schemadiff migrate new --dir <folder> --source <conn> --target <conn> --name <text> [options]` |
| `status` | `schemadiff migrate status --dir <folder> --target <conn>` |
| `apply` | `schemadiff migrate apply --dir <folder> --target <conn>` |
| `drift` | `schemadiff migrate drift --target <conn>` |

| Option | Meaning |
|---|---|
| `--dir <folder>` | migrations folder |
| `-s`, `--source <conn>` | desired schema, for `new` |
| `-t`, `--target <conn>` | database the migrations are for |
| `-n`, `--name <text>` | description of a new migration, it becomes part of the file name |

`new` also accepts the deployment options of `script` and the comparison options.

### 2.8 snapshot

```
schemadiff snapshot export --source <conn> --out <file> [comparison options]
```

See [Snapshots](#5-snapshots).

### 2.9 probe

```
schemadiff probe --source <conn>
```

Counts the objects of every class in a database and shows which classes the comparison covers. A
class that exists in the database but is not compared is a gap, differences in it would stay
invisible. It also reports modules whose definition cannot be read and a missing VIEW DEFINITION
permission. Run it once on a new database before you rely on the comparison.

## 3. Web interface

Start the web interface and open <http://127.0.0.1:5290>:

```bash
web/SchemaDiff.Web                    # published build
web/SchemaDiff.Web --port 5300        # another port
dotnet run --project src/SchemaDiff.Web -c Release   # from source
```

The server listens on 127.0.0.1 only. Connection details and saved passwords stay on the machine
and a password is never sent back to the browser. Several tabs can compare different pairs at the
same time. Closing a tab releases its comparison on the server.

### 3.1 Connect

Press **Source** or **Target** to open the connect dialog. It has the fields of the SSDT dialog:
server name, authentication, user name and password, database, encryption and trust server
certificate. The database list loads by itself once the server and the login are complete.
**Test connection** shows the server version and the login.

![Connect dialog](images/user-guide/connect-dialog.png)

- **Windows Authentication** is only offered when the web server runs on Windows.
- **Remember password** saves the password in the store of the operating system: DPAPI on Windows,
  the login keychain on macOS, the Secret Service on Linux. Without a store the option is hidden.
- **Recent connections** on the left fill in the dialog with one click. The ✕ removes an entry and
  its saved password.

### 3.2 Compare

Press **Compare**. A progress bar shows the phase (connecting, reading the catalogs, building the
models, comparing) and the elapsed time. **Cancel** stops the comparison.

![Compare view](images/user-guide/compare-view.png)

- The **summary** shows how many objects are deleted, changed, added, not comparable and equal.
- The **tree** groups the differences like SSDT: Delete, Change, Add and Could not compare, then
  by object type. Expand an object with ▸ to see its columns, indexes, keys, constraints and
  properties with what happens to each of them.
- **Check boxes** choose what goes into the script. Everything is selected after a comparison.
  The group and type boxes select or clear a whole group, **Select all** and **Clear selection**
  work on the objects that match the filter.
- **Filter** by object type or search by schema and name.
- **Keyboard:** ↑ and ↓ move through the objects, → and ← open and close one, space includes or
  leaves out the selected object.
- **Possible renames** lists removed and added objects with the same structure. A drop and create
  loses the data of a table, rename it with `sp_rename` before you deploy.
- Objects that **could not be compared** show their reason, for example an encrypted module.

### 3.3 Object definitions

Selecting an object shows both definitions side by side. Lines that only the source has are green
(they are added to the target), lines that only the target has are red (they are removed). ▲ and
▼, or F8 and Shift+F8, jump between the blocks of differences. **Canonical text** shows the
normalized text the comparison used, which also covers differences that do not appear in the
CREATE statement, such as permissions or extended properties.

### 3.4 Deployment risk

The **Deployment risk** tab lists every changed table with its risk, the row count of the target
and every finding. A table that loses data or stops the deployment while it holds rows is marked
red, the badge on the tab counts them. Below the table the steps that need attention are listed
with their SQL: with **Safe mode** on these are the steps that are held back, with safe mode off
the data loss steps that the script will run.

![Deployment risk](images/user-guide/risk-view.png)

The ⚠ next to an object in the tree jumps to its risk.

### 3.5 Settings

The ⚙ button opens the comparison settings, the options of the SSDT Schema Compare dialog that
SchemaDiff applies: module text (whitespace, comments, keyword casing, semicolons), tables (column
order, collation, identity seed and increment), indexes (physical options, fill factor, padding,
compression), modules and triggers (ANSI_NULLS, QUOTED_IDENTIFIER, trigger state), names and
constraints (system generated names, name casing) and the number of catalog queries at the same
time. The settings are kept in this browser only. Compare again to apply them.

![Settings](images/user-guide/settings.png)

### 3.6 Script and execution

**Generate script** builds the deployment script for the selected objects, with its rollback.

![Script view](images/user-guide/script-view.png)

- **Safe mode** and **Drop objects missing in the source** change the script, **Generate again**
  rebuilds it. The chips above the script show how many objects it covers, what safe mode held back
  and anything that could not be scripted.
- **Deployment** and **Rollback** switch between the two scripts. **Copy** puts the script on the
  clipboard, **Download** saves it as a `.sql` file.
- **Run on target…** runs the script on the target database after a confirmation. The
  **Messages** tab shows the output like SSMS: row counts, PRINT output, result grids and errors in
  the form `Msg 2714, Level 16, State 6, Line 12`. **Stop** cancels the run and rolls the open
  transaction back. The run goes on on the server when the tab is closed, a deployment is never
  left half done.
- **Compare again** refreshes the comparison after a run.

![Execution messages](images/user-guide/execution-messages.png)

### 3.7 Language

The **TR** / **EN** button switches between English and Turkish. Every label is translated,
including the risk descriptions and the messages of the script run. Names, SQL and messages of
SQL Server stay as they are.

![Risk view in Turkish](images/user-guide/risk-view-tr.png)

## 4. Migrations

Migrations put schema changes under version control. A migrations folder holds pairs of files:

```
migrations/
  V001__customer_phone.sql
  V001__customer_phone.rollback.sql
  V002__orders_index.sql
  V002__orders_index.rollback.sql
```

The target database records every applied migration in `dbo.__SchemaDiffMigrations` with the
checksum of its file. Comparisons ignore this table, so a migrated database compares equal to its
source.

1. **Create** a migration from the difference between the desired schema and a database at the
   current migration level:

   ```
   $ schemadiff migrate new --dir migrations -s "<dev>" -t "<test>" --name "customer phone"
     Migration      : migrations/V001__customer_phone.sql
     Rollback       : migrations/V001__customer_phone.rollback.sql
     Safe mode      : on
     Objects        : 5
   ```

   Review the file and commit it to source control.
2. **Check** a database:

   ```
   $ schemadiff migrate status --dir migrations -t "<prod>"
     pending   V001__customer_phone.sql
     0 applied, 1 pending, 0 changed, 0 missing files
   ```

3. **Apply** the pending migrations in version order. Each file runs as written: generated
   migrations carry their own transaction, so a failing one leaves nothing behind, while a hand
   written file without `BEGIN TRANSACTION` may leave its earlier batches applied. The first
   failure stops the run and is recorded as failed. Nothing runs while an applied file changed
   after it ran.

   ```
   $ schemadiff migrate apply --dir migrations -t "<prod>"
     applied   V001__customer_phone.sql
   1 migrations applied.
   ```

4. **Detect drift**, changes made outside the migrations since the last one ran:

   ```
   $ schemadiff migrate drift -t "<prod>"
   No drift. The schema is what migration V001 left behind.
   ```

## 5. Snapshots

A snapshot is the schema of a database in a compressed file (`.sdsnap`) with a version header and
the comparison options it was taken with. Use it to compare later, offline, or from a machine that
cannot reach the database, and to keep a baseline of production.

```bash
schemadiff snapshot export -s "<prod>" --out prod-2026-12-23.sdsnap
schemadiff compare -s "<dev>" --target-snapshot prod-2026-12-23.sdsnap
schemadiff script  -s "<dev>" --target-snapshot prod-2026-12-23.sdsnap --out deploy.sql
schemadiff compare --source-snapshot before.sdsnap --target-snapshot after.sdsnap
```

The live side is read with the options stored in the snapshot. Comparing with other options is
refused, because the hashes would not be comparable. Take a new snapshot with the options you need
instead.

## 6. Benchmark

`tools/SchemaDiff.Benchmark` generates two large databases with a controlled set of differences and
times SchemaDiff on them, optionally next to DacFx, the engine of SSDT Schema Compare. The login
needs CREATE DATABASE.

```bash
dotnet run -c Release --project tools/SchemaDiff.Benchmark -- all --server "<conn>" \
  --objects 10000 --prefix SchemaDiffBench_ --runs 5 --dacfx --markdown benchmark.md
```

| Command | Purpose |
|---|---|
| `all --server <conn>` | create `<prefix>Source` and `<prefix>Target`, time them, drop them unless `--keep` |
| `generate --server <conn> --database <name> [--drift]` | create one database, `--drift` makes the variant with differences |
| `run --source <conn> --target <conn>` | time existing databases |

Options: `--objects <n>` (default 10,000), `--runs <n>` (measured runs after one warm-up, default 5),
`--parallel <n>` (connections used to create the objects, default 8), `--dacfx`, `--json <file>`,
`--markdown <file>`.

### Measured result

Run on 22 December 2026 with `--objects 10000 --runs 5 --dacfx`.

Each generated database has 2,500 tables, 1,800 views, 3,000 procedures, 800 scalar and 600 inline
functions, 700 triggers, 300 synonyms and 300 sequences:

| Database | sys.objects | Tables | Views | Procedures | Functions | Triggers | Indexes | Columns | Snapshot objects |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Source | 23,333 | 2,500 | 1,800 | 3,000 | 1,400 | 700 | 6,250 | 19,315 | 10,014 |
| Target | 23,254 | 2,495 | 1,775 | 3,000 | 1,400 | 700 | 6,208 | 19,272 | 9,984 |

Five measured runs after one warm-up run:

| Measurement | Min | Median | Max |
|---|---:|---:|---:|
| SchemaDiff extraction, one database | 923 ms | 1,080 ms | 1,181 ms |
| SchemaDiff comparison, both databases | 1,470 ms | 1,578 ms | 1,879 ms |
| DacFx SchemaComparison | 14,692 ms | 16,636 ms | 18,071 ms |

The warm-up run took 1,907 ms (extraction), 2,242 ms (comparison) and 26,828 ms (DacFx). SchemaDiff
and DacFx both found 225 differences. Creating the two databases took 4.4 s and 5.7 s.

- Client: Apple M4 (4 performance and 6 efficiency cores), 16 GB, macOS 26.5, .NET 8.0.33 Arm64.
- Server: SQL Server 2022 RTM-CU28-GDR (16.0.4335.5) in Docker Desktop. The image is x64 and runs
  under emulation on the Arm64 host. The server reports 10 CPUs and 6,349 MB.

The server under emulation is slower than native hardware, so the absolute numbers are on the safe
side. The ratio between SchemaDiff and DacFx is the meaningful part.

## 7. Troubleshooting

| Symptom | Cause and fix |
|---|---|
| Many objects are "could not compare" | The login lacks VIEW DEFINITION or the modules are encrypted. Grant `VIEW DEFINITION` on the database, `schemadiff probe` shows what is unreadable. |
| `Login failed` on Linux or macOS with `Integrated Security` | Windows Authentication is Windows only. Use a SQL login. |
| Certificate errors | Add `TrustServerCertificate=True` to the connection string, or install the server certificate. |
| A table still differs after the deployment | `ALTER TABLE` adds a new column at the end, so the column order differs from the source. Compare with `--ignore-column-order` or the matching setting. |
| Held back steps are needed | Review them in the script header or the risk view, back up the table, then run with `--allow-data-loss` or safe mode off. |
| The web page does not open | Another program uses port 5290. Start with `--port 5300`. |
| Comparing with a snapshot is refused | The snapshot was taken with other comparison options. Leave the options out or export a new snapshot. |
