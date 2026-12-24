# Changelog

All notable changes of SchemaDiff. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/)
and the project uses [Semantic Versioning](https://semver.org/).

## [1.0.0] - 2026-12-24

First release.

### Comparison

- Bulk extraction of the SQL Server catalog with a limit on concurrent queries, progress reporting
  and cancellation.
- T-SQL normalization with ScriptDom: whitespace, comments, keyword casing and semicolons can be
  ignored, so formatting changes are not reported.
- XxHash128 hashes per object and per part (columns, indexes, keys, constraints, statistics, body,
  permissions, extended properties and more), with a drill-down into every changed object.
- Coverage of tables, views, procedures, functions, triggers (DML and DDL), schemas, sequences,
  synonyms, alias and table types, partition functions and schemes, full-text catalogs, stoplists
  and indexes, XML and spatial indexes, XML schema collections, plan guides, rules and defaults,
  users, roles, permissions, extended properties and database settings.
- Objects that cannot be read are reported as indeterminate with their reason, never as equal.
- Comparison options aligned with SSDT Schema Compare (column order, collation, identity, index
  physical options, ANSI_NULLS, QUOTED_IDENTIFIER, trigger state, system generated names, name
  casing).
- Rename candidates for tables and modules with the same structure.
- `probe` command that shows which object classes a database contains and which are compared.

### Deployment

- Deployment scripts in dependency order, in one transaction with `SET XACT_ABORT ON` and a guard
  that stops later batches after a failure.
- Safe mode, on by default: steps that lose data or fail on a table with rows are held back and
  listed in the header. `--allow-data-loss` turns it off.
- Risk analysis per table with the row counts of the target.
- Rollback scripts that restore the target schema.
- Selection of objects with `--include` and `--exclude` (CLI) or check boxes (web).
- Script execution with SSMS style messages, row counts, result grids, errors and cancellation.

### Migrations and snapshots

- Versioned migrations `V###__description.sql` with a rollback file, history table
  `__SchemaDiffMigrations` with checksums, `migrate new`, `status`, `apply` and `drift`.
- The history table is left out of every comparison.
- Compressed snapshot files with a version header and the comparison options, compare and script
  against a snapshot, or between two snapshots.

### Command line

- Commands `compare`, `script`, `list`, `init`, `migrate`, `snapshot`, `probe` and `help`, with
  help for every command and option.
- Jobs from `jobs.json`, selection by number, range or name, parallel runs with streamed results
  and a summary.
- Exit codes 0 (no differences), 1 (differences), 2 (error), also for a mix of jobs.
- Standalone HTML reports and JSON reports with the change tree, risks, renames and trigger states.

### Web interface

- Local web interface on 127.0.0.1 with an SSDT style connect dialog and recent connections.
- Result tree grouped by action and object type, side by side definitions with highlighting and
  navigation between differences, rename and indeterminate notices.
- Deployment risk view with safe mode, comparison settings kept per browser, script view with
  rollback, copy and download, execution with live messages.
- English and Turkish.

### Platforms

- Windows, Linux and macOS. Windows Authentication is offered on Windows only.
- Saved passwords in DPAPI (Windows), the login keychain (macOS) or the Secret Service (Linux).
- Self-contained single file builds for win-x64, linux-x64 and osx-arm64 (`tools/publish.sh`,
  `tools/publish.ps1`).
- CI on Windows (LocalDB) and Linux (SQL Server 2022 container) with the integration tests.

### Tools

- `tools/SchemaDiff.Benchmark` generates databases with 10,000 or more objects and times
  SchemaDiff, optionally next to DacFx. On the reference machine a full comparison of two such
  databases took 1.6 s (median) against 16.6 s for DacFx.

### Fixed in the final test round

- The definitions panel showed added and removed objects on the wrong side, with an empty text.
- The pair can no longer be changed while a comparison or a script runs, and a comparison that does
  not start leaves no old result on the screen.
- Run, copy and download wait for the script. A new comparison clears the messages of the last run,
  and a late answer never replaces a newer one. A stopped run is reported as stopped, not as failed.
- The database list follows the login that is typed, and Escape closes the connect dialog in Safari.
- A saved password is only sent to the server and login it was saved for.
- Columns with an alias type or `sysname` are created without `COLLATE`, functions that a table calls
  are created before the table, and the script sets `QUOTED_IDENTIFIER` itself, so it also runs with
  plain `sqlcmd`.
- Indexes of views are scripted, and a removed view is dropped before the tables it is bound to.
- Descriptions of indexes that are dropped or rebuilt no longer stop the deployment.
- Full-text indexes without a type column are read.
- `probe` continues after a timeout and no longer counts built-in contracts and automatic statistics
  as gaps.

With these changes the AdventureWorks sample database deploys to an empty database and rolls back
again, apart from its full-text indexes, which the test server did not support.

### Known limitations

- A rollback restores the schema, not data that the deployment deleted.
- `ALTER TABLE` adds new columns at the end of a table. When the source has them elsewhere the
  column order still differs after a deployment, use the option to ignore column order.
- Full-text indexes are created after the transaction. A procedure that uses `CONTAINS` or `FREETEXT`
  on a new full-text index fails in the same script, leave it out with `--exclude` and deploy it in a
  second run.
- Extended properties of constraints, XML schema collections and filegroups are not compared.
- A full-text catalog whose only change is losing `AS DEFAULT` is not scripted.
- `migrate apply` runs each file as written. A hand written migration without its own transaction
  may leave its earlier batches applied when a later batch fails.
- Single file builds are not compressed, a compressed osx-arm64 build failed on its first
  connection.
- AI features of the original plan are not part of this release.

[1.0.0]: https://github.com/databasedeployment/databasedeployment/releases/tag/v1.0.0
