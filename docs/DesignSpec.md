# Design Specification

## Cover Page

| Field | Details |
|---|---|
| **Course** | BLG 411E Software Engineering |
| **Report name** | Design Specification |
| **Project title** | SchemaDiff: Fast SQL Server Schema Comparison, Deployment & Migration Tool |
| **Group name / number** | SegFault |
| **Group members** | Mehmet Elhan (150220013), Ömer Faruk Yılmaz (150220057), Mücahit Günay (150220027), İsmail Yeşilyurt (150220009), Mustafa Talha Yıldırım (150220008), Enes Birol Tatlı (150230713) |
| **Instructor** | Prof. Dr. Tolga Ovatman, Assoc. Prof. Dr. Ayşe Tosun |
| **Submission date** | 2026-12-20 |
| **Document version** | 1.1 |

## Change Log

| Version | Date | Author(s) | Section(s) affected | Change type | Description of change |
|---|---|---|---|---|---|
| 1.0 | 2026-12-20 | Team SegFault | All | Added | First version of the design, based on Requirements Analysis v1.0 and the code merged on main. |
| 1.1 | 2026-12-20 | Team SegFault | 1, 2.1, 2.2, 2.3, 3.2, 3.3, 4 | Updated / Added | Cross-platform design (Windows, Linux, macOS), AI assistant moved to optional scope, implementation plan for 21 to 24 Dec added. |
| 1.0 | 2026-12-20 | Team SegFault | 3.3.2 | Updated | Level 1 DFD: process 8.0 split into 8.0 Report and 9.0 Explain with AI, as asked in the review of the Requirements Analysis. |

## 1. Introduction

SchemaDiff compares the schemas of two SQL Server databases in seconds and turns the difference into a dependency ordered
deployment script. This document describes how the system is built: the architecture and its components (Section 2), the main
classes and the interactions behind the key use cases (Section 3.1 and 3.2), and the data flows (Section 3.3). Use case,
requirement and task IDs are the same as in the Requirements Analysis and Project Plan v1.3. Components are numbered CMP-01 to
CMP-08. Where a part is already implemented, the class names are the ones in the repository.

Version 1.1 makes two design decisions. First, SchemaDiff runs on Windows, Linux and macOS on .NET 8, so every platform specific part sits behind an interface (Section 2.3). Second, all remaining work is planned for 21 to 24 December before the code freeze (Section 4). To fit this, the AI assistant (T-14, WBS-14.1 and 14.2) moves to optional scope and is not part of release v1.0.0. All other features stay.

## 2. System Architecture

### 2.1 System Architecture Diagram

![System architecture](images/design-spec/arch.png)

SchemaDiff runs on the user's machine, on Windows, Linux or macOS. There is no server of our own and no database of our own: the tool reads the two SQL
Server databases being compared and keeps only small local files. The same Core library serves two front ends, a CLI for
scripts and CI pipelines and a local web interface. The web back end listens on 127.0.0.1 only (NFR-03), so nothing is
reachable from the network.

#### Internal Components

| ID | Component | Responsibility |
|---|---|---|
| CMP-01 | Connections | Builds connection strings, tests a connection, lists databases, stores recent connections with passwords protected by the platform secret store (FR-01 to FR-05). |
| CMP-02 | Extraction | Reads the system catalog with one read-only query per object class on parallel connections under a global limit, checks VIEW DEFINITION and marks unreadable objects as incomparable (FR-06 to FR-10). |
| CMP-03 | Normalization and hashing | Normalizes T-SQL with ScriptDom tokens and computes XxHash128 hashes per object and per sub-part (FR-11 to FR-13). |
| CMP-04 | Comparison | Classifies objects as added, removed, changed or indeterminate and lists the changed sub-parts (FR-14 to FR-17). |
| CMP-05 | Scripting and execution | Writes dependency ordered CREATE, ALTER and DROP scripts, reports data loss steps, and runs scripts batch by batch with SSMS style messages (FR-18 to FR-35). |
| CMP-06 | CLI | Commands `compare`, `script`, `list`, `init`, job selection from jobs.json, exit codes (FR-36 to FR-40). |
| CMP-07 | Web API and SPA | Minimal API endpoints, SSE progress, per tab sessions, connect dialog and result views in EN and TR (FR-44 to FR-47). |
| CMP-08 | AI assistant (optional, not in v1.0.0) | Release notes, risk explanations and script review from schema metadata only (FR-48 to FR-51). Built only if time remains after the code freeze tasks. |

#### External Components

| External component | Interface | Use |
|---|---|---|
| SQL Server 2016+ / Azure SQL | Microsoft.Data.SqlClient, TDS | Source and target databases. Extraction is read-only. Only an explicit deployment changes the target. |
| Platform secret store | DPAPI (Windows), Keychain (macOS), libsecret (Linux) | Encrypts saved passwords for the current user. |
| Ollama or an OpenAI compatible endpoint (optional) | Microsoft.Extensions.AI | Optional language model, only with CMP-08. Receives schema metadata, never row data. |
| CI/CD pipeline | Process exit code, report files | Runs the CLI and reacts to the exit code. |

### 2.2 Component (Package) Diagram

![Component diagram](images/design-spec/comp.png)

The solution has four projects. `SchemaDiff.Core` holds all logic and has no dependency on the front ends. `SchemaDiff.Cli` and
`SchemaDiff.Web` depend only on Core, and `SchemaDiff.AI` reads the Core model. Inside Core, `SchemaDiffService` is the single
entry point for a comparison, so the CLI and the web interface compare in exactly the same way.

#### Component and Service Responsibilities

| Package | Main classes | Provided service |
|---|---|---|
| Connections | `SqlConnectionInfo`, `SqlServerExplorer`, `RecentConnections` | Connection strings, connection test with server name, version and login, database list, recent connections. |
| Extraction | `CatalogExtractor`, `ExtractionGate`, `PermissionCheck`, `SnapshotBuilder`, `CoverageProbe` | Parallel catalog reading, permission checks, snapshot building, coverage report. |
| Normalization, Hashing | `TSqlNormalizer`, `Hash`, `PartHasher` | Canonical module text, object and sub-part hashes. |
| Diff | `SchemaComparer` | Comparison result with changed parts. |
| Scripting | `DependencyOrder`, `TableScriptGenerator`, `TypeScriptGenerator`, `StatisticsScript`, `SqlName` | Ordered deployment script, data loss list, skipped objects. |
| Execution | `ScriptBatches`, `ScriptExecutor`, `ExecutionRun` | GO splitting, batch execution, messages with script line numbers. |
| Jobs | `JobConfiguration`, `JobSelector` | jobs.json loading and selection expressions. |
| Web | `CompareService`, endpoints in `Program` | Background runs, SSE, session store with idle timeout and dispose. |

### 2.3 Platform Design

The comparison, scripting and execution logic is plain .NET 8 and the same on every platform. Four points depend on the
operating system, and each has one design decision:

| Concern | Windows | Linux | macOS | Design |
|---|---|---|---|---|
| Saved passwords | DPAPI | libsecret (Secret Service) | Keychain | `ISecretProtector` (already in `Connections/SecretProtector.cs`) with one implementation per platform, chosen at start. If no store is available the password is not saved and is asked every time. |
| Authentication | Windows Authentication, SQL login | SQL login, Kerberos | SQL login, Kerberos | The connect dialog offers only the methods the platform supports. jobs.json samples show both forms. |
| Test database | LocalDB or SQL Server | SQL Server container | SQL Server container | The same fixture scripts run on all three, `tests/fixtures/README.md` lists the commands. |
| Build and release | CI job | CI job | Local check | CI runs on windows-latest and ubuntu-latest. Integration tests on Ubuntu use a SQL Server service container. The CLI and the web app are published as self-contained builds for win-x64, linux-x64 and osx-arm64. |

The web back end binds to 127.0.0.1 on every platform, and file paths use the per-user application data folder of each system.

## 3. Low Level Design

### 3.1 Class Diagrams

![Core class diagram](images/design-spec/class.png)

A `DatabaseSnapshot` holds one `ObjectSnapshot` per object, keyed by `ObjectKey` (kind, schema, name). Each object has a
hash and a map of sub-part hashes (columns, indexes, constraints, body). `SchemaComparer.Compare` matches the two snapshots by key
and returns a `CompareResult` with one `ObjectDiff` per difference. An object flagged `Incomparable` on either side becomes
`Indeterminate` before the hashes are compared, so an unreadable object is never reported as equal (NFR-08).
`TableScriptGenerator` reads a `CompareResult` and returns the script together with the data loss steps (`GatedAction`) that the
risk analyzer and safe mode use. `ScriptExecutor` fills an `ExecutionRun` with messages that the web interface streams.

### 3.2 Sequence or Collaboration Diagrams

#### 3.2.1 Use Case Design Coverage Matrix

| Use case ID | Use case name | Related functional requirement ID(s) | Participating component ID(s) | Diagram reference |
|---|---|---|---|---|
| UC-01 | Connect to a database | FR-01 to FR-05 | CMP-01, CMP-07 | 2.1 (connection flow inside 3.2.2) |
| UC-02 | Extract a schema | FR-06 to FR-10 | CMP-02, CMP-03 | 3.2.2 |
| UC-04 | Compare two databases | FR-14 to FR-16 | CMP-02 to CMP-04, CMP-07 | 3.2.2 |
| UC-06 | Generate a deployment script | FR-18 to FR-24 | CMP-04, CMP-05, CMP-06 | 3.2.3 |
| UC-09 | Execute a deployment script | FR-33 to FR-35 | CMP-05, CMP-07 | 3.2.4 |
| UC-10 | Run comparison jobs from the CLI | FR-36 to FR-40 | CMP-06 | 3.2.3 |
| UC-13 | Review differences in the web interface | FR-44 to FR-47 | CMP-07 | 3.2.2 |
| UC-14 | Get AI explanations (optional, not in v1.0.0) | FR-48 to FR-51 | CMP-08 | 3.3.2 (process 9.0) |

#### 3.2.2 UC-04 — Compare two databases

| Field | Description |
|---|---|
| **Use case ID** | UC-04 (includes UC-02, shown through UC-13) |
| **Use case name** | Compare two databases |
| **Related Project Plan task(s)** | T-02 to T-04, T-13 / WBS-2.2, 2.3, 3.1, 3.2, 4.1, 13.1 |
| **Related functional requirement(s)** | FR-06 to FR-16, FR-44 to FR-47 |
| **Actor(s)** | UT-01 Database Developer, UT-06 SQL Server |
| **Participating components** | CMP-02, CMP-03, CMP-04, CMP-07 |
| **Pre-condition(s)** | Source and target connections were tested in the connect dialog (UC-01). |
| **Post-condition(s)** | The browser shows the differences, and the session data is removed when the tab closes. |

![Compare sequence](images/design-spec/seq-compare.png)

The browser starts a run and gets a run id back at once. Both sides are extracted in parallel, then normalized, hashed and
compared. Progress events (`extracting`, `building`, `comparing`, `done`) and the final `result` event reach the browser over SSE.
Closing the tab sends `dispose`, which cancels a running comparison and frees the session. On the fixture databases this run
takes about 140 ms and returns the five documented differences.

#### 3.2.3 UC-06 / UC-10 — Generate a deployment script from the CLI

| Field | Description |
|---|---|
| **Use case ID** | UC-06, UC-10 |
| **Use case name** | Generate a deployment script / Run comparison jobs from the CLI |
| **Related Project Plan task(s)** | T-06, T-10 / WBS-6.1, 6.2, 10.1 |
| **Related functional requirement(s)** | FR-18 to FR-22, FR-36 to FR-40 |
| **Actor(s)** | UT-01 Database Developer, UT-05 CI/CD pipeline |
| **Participating components** | CMP-04, CMP-05, CMP-06 |
| **Pre-condition(s)** | A jobs.json file defines at least one job. |
| **Post-condition(s)** | The script file is written, data loss steps are listed, the exit code reports the outcome. |

![Script sequence](images/design-spec/seq-script.png)

`JobSelector` resolves expressions such as `1,3-5` or job names. Without a selection and without a terminal the CLI stops with
exit code 2 instead of waiting. The generator writes foreign key drops first, then per table the index and constraint drops,
column changes and creates, and foreign key adds last. New tables follow the reference order from `DependencyOrder`. A cycle
keeps the input order and puts a warning in the script header (FR-18).

#### 3.2.4 UC-09 — Execute a deployment script

| Field | Description |
|---|---|
| **Use case ID** | UC-09 |
| **Use case name** | Execute a deployment script |
| **Related Project Plan task(s)** | T-09 / WBS-9.1, 9.2 |
| **Related functional requirement(s)** | FR-33 to FR-35 |
| **Actor(s)** | UT-02 DBA, UT-06 SQL Server |
| **Participating components** | CMP-05, CMP-07 |
| **Pre-condition(s)** | A generated script and a target connection exist. |
| **Post-condition(s)** | Every batch ran or the run stopped at the first error, and all messages are shown. |

![Execution sequence](images/design-spec/seq-exec.png)

The script is split at GO lines, `GO n` repeats a batch, and all batches run on one connection so a transaction in the script
spans them. Errors carry the line number in the whole script, not in the batch.

### 3.3 Data Flow Diagram

#### 3.3.1 Level 0 — Context Diagram

![DFD level 0](images/design-spec/dfd-level0.png)

SchemaDiff exchanges connection details, options and results with the user, job selections and reports with the CI/CD pipeline,
catalog queries, scripts and messages with SQL Server, and schema metadata prompts with the optional AI provider.

#### 3.3.2 Level 1 — Main System Processes

![DFD level 1](images/design-spec/dfd-level1.png)

Dashed elements belong to the optional AI assistant, which is not part of release v1.0.0.

| Process ID | Process name | Input data flows | Output data flows | Related data store(s) | Related FR / UC ID(s) |
|---|---|---|---|---|---|
| 1.0 | Manage connections | connection details, recent entry | validated connection, database list | D1 Recent connections | FR-01 to FR-05 / UC-01 |
| 2.0 | Extract schema | catalog rows, imported snapshot | snapshots, exported snapshot | D3 Snapshot files | FR-06 to FR-10, FR-41 / UC-02, UC-11 |
| 3.0 | Compare snapshots | source and target snapshots | comparison result | D4 Comparison sessions | FR-14 to FR-17 / UC-04 |
| 4.0 | Analyze deployment risk | changed tables, row counts | risk findings | D4 | FR-25 to FR-28 / UC-07 |
| 5.0 | Generate deployment script | comparison result, selection, risk findings | deployment and rollback scripts, migration pair | D5 Migration files | FR-18 to FR-24, FR-29 / UC-06, UC-08 |
| 6.0 | Execute scripts and migrations | script batches, pending migrations | server messages, history records | D5 | FR-30 to FR-35 / UC-09, UC-15 |
| 7.0 | Orchestrate CLI jobs | job definitions, selection | job results, exit code | D2 Job configuration | FR-36 to FR-40 / UC-10 |
| 8.0 | Report | comparison and risk results | HTML and JSON reports | D4 | FR-43 / UC-12 |
| 9.0 | Explain with AI (optional) | comparison and risk results, AI request | metadata prompt, explanations | D4 | FR-48 to FR-51 / UC-14 |

#### 3.3.3 Level 2 — Generate deployment script

| Field | Description |
|---|---|
| **Parent process ID and name** | 5.0 — Generate deployment script |
| **Related Project Plan subtask** | T-06 / WBS-6.1 to 6.5 |
| **Related use case(s)** | UC-06 |
| **Related functional requirement(s)** | FR-18 to FR-24 |
| **Reason for decomposition** | Ordering and safe mode decide whether a deployment succeeds and whether data is lost. |

![DFD level 2](images/design-spec/dfd-level2.png)

| Subprocess ID | Subprocess name | Input data | Output data | Purpose |
|---|---|---|---|---|
| 5.1 | Resolve selection and direction | comparison result, object selection | selected changes | Keep only the objects the user chose, per direction. |
| 5.2 | Order by dependency | selected changes, reference graph | ordered changes, cycle warning | Create every object after the objects it references. |
| 5.3 | Write object statements | ordered changes, snapshots | statements | CREATE, ALTER, DROP per object and sub-part. |
| 5.4 | Apply safe mode | statements, risk findings | kept and excluded statements | Hold back data loss steps unless allowed. |
| 5.5 | Generate rollback statements | comparison result | inverse statements | Restore the target schema after a deployment. |
| 5.6 | Assemble transaction scripts | kept statements, inverse statements | deployment and rollback scripts | One XACT_ABORT transaction with a header that lists excluded steps. |

#### DFD Updates from Requirements Analysis

| Diagram / process affected | Change from Requirements Specification | Reason for change | Related requirement or design component |
|---|---|---|---|
| Level 1, process 8.0 | Split into 8.0 Report and 9.0 Explain with AI | Report generation and AI explanation are two unrelated functions (review of the Requirements Analysis). | FR-43, FR-48 to FR-51 / CMP-06, CMP-08 |
| Level 1, D2 Job configuration | jobs.json is only read by 7.0, the CLI `init` command writes the starter file | The user edits the file outside the system, so no flow from the user enters D2 directly. | FR-36 / CMP-06 |

## 4. Implementation Plan (21 to 24 December)

The remaining work is planned for the last week before the code freeze. Tasks on the same day run in parallel, each with one owner.
Every task ends with its tests passing on the Windows and Ubuntu CI jobs.

| Day | Tasks (owner) |
|---|---|
| Mon 21 Dec | Change tree WBS-4.2 (MG), broad object coverage WBS-4.3 (ÖFY, MG, ME), module and security generators WBS-6.3 (İY), risk analyzer WBS-7.1 (MTY), compare view WBS-13.2 (EBT) |
| Tue 22 Dec | Transaction wrapper and safe mode WBS-6.4 (İY), rollback WBS-6.5 (İY, MTY), migrations WBS-8.1, 8.2 (MTY), parallel runner and exit codes WBS-10.2 (ME), rename detection WBS-5.1 (MG), snapshot export WBS-11.1 (ÖFY) |
| Wed 23 Dec | Reports WBS-12.1 (ME), risk view and settings WBS-13.3 (EBT, ME), execution view WBS-9.2 (EBT), trigger report WBS-7.2 (MTY), platform secret stores and Ubuntu CI (EBT, ÖFY), coverage and end-to-end tests WBS-15.3, 15.4, 15.9 (MG, all), benchmark and assessment WBS-15.5 to 15.8 (ÖFY, MG) |
| Thu 24 Dec | Stabilization, documentation WBS-16.1 (ME, MG), demo material WBS-16.2 (ME), release v1.0.0 on main |
| Optional | AI assistant WBS-14.1, 14.2 (EBT), only if every task above is done |

Risks of this plan: the week has no buffer, so a slipping task is cut to its tested core instead of moving the release.
Features that are not finished by 24 December are listed in the release notes as not included.
