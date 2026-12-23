# SchemaDiff

[![CI](https://github.com/databasedeployment/databasedeployment/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/databasedeployment/databasedeployment/actions/workflows/ci.yml)

SchemaDiff compares the schemas of two SQL Server databases, shows what changed and turns the
result into a safe, ordered deployment script with a rollback. It runs as a command line tool and
as a local web interface on Windows, Linux and macOS.

Instead of building a full semantic model like DacFx (SSDT Schema Compare), SchemaDiff reads the
system catalog in bulk, normalizes T-SQL with ScriptDom and compares objects by XxHash128 hashes.
On a database with 10,000 objects a full comparison takes about a second and a half, roughly ten
times faster than DacFx on the same machine (see [Performance](#performance)).

## Features

- **Schema comparison**: tables, columns, keys, indexes, constraints, statistics, modules, types,
  sequences, synonyms, security, full-text, partitioning, extended properties and more. Results
  are grouped like SSDT (Add, Change, Delete) with a drill-down into every changed object.
- **Never a silent "equal"**: an object whose definition cannot be read (encrypted, missing VIEW
  DEFINITION) is reported as indeterminate with the reason.
- **Deployment scripts**: dependency ordered, one transaction with `SET XACT_ABORT ON`.
  **Safe mode** is on by default and holds back every step that loses data or fails on a table
  with rows, and lists it in the header. A **rollback script** restores the target schema.
- **Risk analysis**: column drops, narrowing types, NOT NULL without a default, new constraints
  and table drops, rated with the row counts of the target.
- **Rename detection**: tables and modules that were probably renamed, because a drop and create
  of a table loses its data.
- **Migrations**: versioned `V###__description.sql` files with a rollback file, a
  `__SchemaDiffMigrations` history table with checksums and drift detection.
- **Snapshots**: export a schema to a compressed file and compare live databases against it later,
  offline.
- **Reports**: standalone HTML and JSON reports with the change tree, risks, renames and trigger
  states.
- **Web interface**: SSDT style connect dialog, result tree, side by side definitions, risk view,
  settings, script generation and script execution with SSMS style messages. English and Turkish.
- **Parallel jobs**: compare many database pairs from a `jobs.json` file in parallel, each result
  printed as soon as it is ready. Exit codes for pipelines.

SchemaDiff v1.0.0 supports Microsoft SQL Server 2016 or later and Azure SQL Database. It contains no
AI features.

## Install

### Ready to run builds (no .NET needed)

Self-contained single file builds are made with the publish script, for Windows (x64), Linux
(x64) and macOS (Apple Silicon):

```bash
tools/publish.sh --archive                 # Linux, macOS
pwsh tools/publish.ps1 -Archive            # Windows
```

Each build has two programs in `artifacts/publish/<runtime>/`: `cli/schemadiff` (the command
line tool) and `web/SchemaDiff.Web` (the web interface, keep `wwwroot` next to it).
With `--archive` the folder is also packed as `artifacts/schemadiff-1.0.0-<runtime>.zip` or
`.tar.gz`.

- **Windows**: unpack the zip and add the `cli` folder to `PATH`.
- **Linux**: unpack the archive and run `chmod +x cli/schemadiff web/SchemaDiff.Web` if needed.
- **macOS**: unpack the archive. An unsigned download is quarantined by Gatekeeper, remove the
  flag with `xattr -dr com.apple.quarantine <folder>`.

### From source

Requirements: .NET 8 SDK.

```bash
git clone https://github.com/databasedeployment/databasedeployment
cd databasedeployment
dotnet build SchemaDiff.sln -c Release
dotnet run --project src/SchemaDiff.Cli -c Release -- help
```

### Platform notes

| | Windows | Linux | macOS |
|---|---|---|---|
| Windows Authentication | yes | no, use a SQL login | no, use a SQL login |
| Saved passwords (web) | DPAPI | Secret Service (`secret-tool`) | login keychain |
| Local test server | LocalDB or SQL Server | SQL Server container | SQL Server container |

Without a secret store (for example a Linux server without a desktop session) the web interface
does not offer to remember passwords.

## Quick start: command line

```bash
# Compare two databases. Exit code 1 means there are differences.
schemadiff compare -s "Server=dev01;Database=Sales;Integrated Security=true;TrustServerCertificate=true" \
                   -t "Server=prod01;Database=Sales;Integrated Security=true;TrustServerCertificate=true"

# The same with an HTML report.
schemadiff compare -s "<source>" -t "<target>" --report html --out sales-report.html

# Deployment script in safe mode, with its rollback.
schemadiff script -s "<source>" -t "<target>" --out deploy.sql --rollback rollback.sql
```

Use SQL logins on Linux and macOS, for example
`"Server=localhost,1433;Database=Sales;User ID=deployer;Password=...;TrustServerCertificate=True"`.

### Many databases: jobs.json

```bash
schemadiff init jobs.json          # writes a starter file
schemadiff list -c jobs.json       # shows the jobs with their numbers
schemadiff compare -c jobs.json --all --parallel 4
schemadiff script -c jobs.json -j "Sales,Billing" --out deploy.sql
```

A job is a named source and target pair. The sides may be on different servers and use different
database names:

```json
{
  "defaults": {
    "source": "Server=DEV_SERVER;Integrated Security=true;TrustServerCertificate=true",
    "target": "Server=PROD_SERVER;Integrated Security=true;TrustServerCertificate=true"
  },
  "jobs": [
    { "database": "Sales" },
    { "name": "billing", "sourceDatabase": "Billing_Dev", "targetDatabase": "Billing" },
    { "name": "archive", "source": "Server=A;Database=X;...", "target": "Server=B;Database=Y;..." }
  ]
}
```

Credentials in the file are never printed, only server and database names are shown.

### Exit codes

| Code | compare and script | migrate status | migrate drift | probe |
|---|---|---|---|---|
| 0 | no job found a difference | up to date | no drift | no coverage gap |
| 1 | at least one job found a difference (indeterminate objects count) | migrations pending | drift found | gaps or failed probes |
| 2 | invalid arguments or at least one failed job | an applied file changed | error | error |

With several jobs a failed job gives 2 even when others found differences.

## Quick start: web interface

```bash
web/SchemaDiff.Web                                   # published build
dotnet run --project src/SchemaDiff.Web -c Release   # from source
```

Open <http://127.0.0.1:5290> (another port with `--port 5300`). The server only listens on
127.0.0.1, connections and saved passwords never leave the machine. Choose the source and the
target, press **Compare**, review the tree, the definitions and the risks, then **Generate
script**.

![Compare view](docs/images/user-guide/compare-view.png)

## Documentation

- [User guide](docs/user-guide.md): every command and option, the web interface step by step.
- [Demo scenario](docs/demo-scenario.md): a guided demo on the fixture databases.
- [Fixture databases](tests/fixtures/README.md): how to create the test databases on every platform.
- [Changelog](CHANGELOG.md)
- Course deliverables: see [docs/README.md](docs/README.md).

## Performance

Measured on 22 December 2026 with `tools/SchemaDiff.Benchmark` on two generated databases with
10,014 and 9,984 schema objects (2,500 tables, 1,800 views, 3,000 procedures, 1,400 functions,
700 triggers, synonyms and sequences, 6,250 indexes, 19,315 columns) and 225 differences between
them. Five runs after one warm-up run:

| Measurement | Min | Median | Max |
|---|---:|---:|---:|
| SchemaDiff extraction, one database | 923 ms | 1,080 ms | 1,181 ms |
| SchemaDiff comparison, both databases | 1,470 ms | 1,578 ms | 1,879 ms |
| DacFx SchemaComparison (SSDT engine) | 14,692 ms | 16,636 ms | 18,071 ms |

Both tools found the same 225 differences. Client: Apple M4 (10 cores, 16 GB), macOS, .NET 8.0.33.
Server: SQL Server 2022 CU28 in Docker (x64 image under emulation, 10 CPUs, 6.3 GB). Details and the
command line are in the [user guide](docs/user-guide.md#benchmark).

## Tests

```bash
dotnet test SchemaDiff.sln
```

Integration and end-to-end tests run against a real SQL Server when the environment variable
`SCHEMADIFF_TEST_SQL` holds a connection string, and are skipped otherwise. CI runs every test on
Windows (LocalDB) and on Linux (SQL Server 2022 container), see
[tests/fixtures/README.md](tests/fixtures/README.md).

## Tech stack

- .NET 8 / C# 12, ASP.NET Core Minimal API with Server-Sent Events
- Microsoft.Data.SqlClient, Microsoft.SqlServer.TransactSql.ScriptDom, System.IO.Hashing
- Vanilla JavaScript single page web interface, no build step
- xUnit, GitHub Actions on Windows and Linux

## Team: SegFault

| Member | Student ID | Development role | Management role |
|---|---|---|---|
| Mehmet Elhan | 150220013 | Job Orchestration / CLI Developer | Project Manager |
| Ömer Faruk Yılmaz | 150220057 | Catalog Extraction & Snapshot Engineer | Configuration Manager |
| Mücahit Günay | 150220027 | Comparison Engine Developer | QA & Code Review Lead |
| İsmail Yeşilyurt | 150220009 | Deployment Script Generation Developer | Product Owner |
| Mustafa Talha Yıldırım | 150220008 | Risk Analysis & Migration Developer | Customer Liaison & Meeting Secretary |
| Enes Birol Tatlı | 150230713 | Web UI & AI Integration Developer | AI Usage & Reporting Coordinator |

## Repository layout

- `src/SchemaDiff.Core`: extraction, normalization, comparison, scripts, risk analysis, migrations, snapshots
- `src/SchemaDiff.Cli`: command line tool (jobs, reports, exit codes)
- `src/SchemaDiff.Web`: local web interface (Minimal API with SSE, bound to 127.0.0.1)
- `src/SchemaDiff.AI`: reserved for a later version, empty in v1.0.0
- `tools/SchemaDiff.Benchmark`: generates large databases and times SchemaDiff against DacFx
- `tools/publish.sh`, `tools/publish.ps1`: self-contained builds
- `tests/`: unit, integration and end-to-end tests, fixture databases in `tests/fixtures`
- `docs/`: user guide, demo scenario and the course deliverables

## Workflow

- Nobody commits directly to `main`, every change goes through a branch and a pull request reviewed by another member.
- Each document is written on its own `docs/<name>` branch, the submission is a GitHub release whose target is that PR branch, not `main`.
- Every request from a customer meeting becomes an issue labelled `customer-requests` within 48 hours, the PR that resolves it says `Closes #<issue>`.
