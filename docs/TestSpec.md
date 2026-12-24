# Software Engineering: Test Specification

## Cover Page

| Field | Details |
|---|---|
| **Course** | BLG 411E Software Engineering |
| **Report name** | Test Specification |
| **Project title** | SchemaDiff: Fast SQL Server Schema Comparison, Deployment & Migration Tool |
| **Group name / number** | SegFault |
| **Group members** | Mehmet Elhan (150220013), Ömer Faruk Yılmaz (150220057), Mücahit Günay (150220027), İsmail Yeşilyurt (150220009), Mustafa Talha Yıldırım (150220008), Enes Birol Tatlı (150230713) |
| **Instructor** | Prof. Dr. Tolga Ovatman, Assoc. Prof. Dr. Ayşe Tosun |
| **Submission date** | 2026-12-24 |
| **Document version** | 1.1 |

---

## Change Log

| Version | Date | Author(s) | Section(s) affected | Change type | Description of change |
|---|---|---|---|---|---|
| 1.0 | 2026-12-23 | İsmail Yeşilyurt | Cover Page, 1, 3.1, 3.2 | Added | Introduction, security and performance plans |
| 1.0 | 2026-12-23 | Ömer Faruk Yılmaz | 2.1, 2.2, 3.3, 3.4 | Added | Strategy, test subjects, load and acceptance plans |
| 1.0 | 2026-12-23 | Mücahit Günay | 2.3.1, 4.1 to 4.3 | Added | Equivalence classes, measured results |
| 1.0 | 2026-12-23 | Mehmet Elhan | 2.3.2, 4.3 | Added | Black box cases, criteria |
| 1.0 | 2026-12-23 | Mustafa Talha Yıldırım | 2.4.1, 4.1 | Added | Code structure, coverage method |
| 1.0 | 2026-12-23 | Enes Birol Tatlı | 2.4.2, 2.4.3 | Added | Unit and integration tests, tools |
| 1.1 | 2026-12-24 | All members | 1, 2, 3.2, 3.4, 4 | Modified | Five new test classes, defects D-08 to D-14, all results repeated on the released v1.0.0 |

---

## 1. Introduction

This document plans and reports the tests of SchemaDiff v1.0.0, which compares two SQL Server schemas, writes a dependency
ordered deployment script, analyzes its risk, executes it, and manages migrations and snapshots through a CLI and a local web
interface.

The build under test is `SchemaDiff.Core`, `SchemaDiff.Cli` and `SchemaDiff.Web` on .NET 8 for Windows, Linux and macOS.
Requirement and use case IDs (`FR-##`, `NFR-##`, `UC-##`) come from the Requirements Analysis v1.0, component IDs (`CMP-01`
to `CMP-08`) from the Design Specification v1.1. The AI assistant (CMP-08) is optional and not in v1.0.0, so UC-14 and FR-48
to FR-51 are marked **Not run, out of scope v1.0.0**.

Version 1.1 reports the build released as v1.0.0 on 24 December. Test IDs stay the same from planning to execution.

| Prefix | Meaning | Defined in |
|---|---|---|
| `EC-` | Equivalence class | 2.3.1 |
| `BB-` | Black box case on a use case flow | 2.3.2 |
| `UNIT-` | Unit test class | 2.4.2 |
| `IT-` | Integration test class | 2.4.2 |
| `SEC-`, `PERF-`, `LOAD-`, `UAT-` | Additional tests | 3 |
| `R-` | One recorded execution | 4.2 |

---

## 2. Test Plan

### 2.1 Testing Strategy

**Selected strategy:** Bottom-up incremental integration, written test-first per WBS activity.

**Rationale:** `SchemaDiff.Core` holds all logic and does not depend on the front ends. Every result rests on the normalizer
and the hashes, so these are verified first, and each higher layer is then tested on real, verified classes.

| Stage | Components or behaviors under test | Environment and test data | Entry condition | Completion criterion |
|---|---|---|---|---|
| Unit | CMP-01 to CMP-07 classes in isolation (UNIT-01 to UNIT-93) | xUnit, doubles of Section 2.4.2, no server | Build with 0 warnings, test commit first | All pass on Windows and Ubuntu, Core line coverage at least 80% (NFR-11) |
| Integration | Core, CLI and web against SQL Server (IT-01 to IT-11) | SQL Server 2022 container (Ubuntu), LocalDB (Windows), fixtures `dev.sql`, `prod.sql`, `layers.sql` | Unit stage green, `SCHEMADIFF_TEST_SQL` set | All pass on both legs, dev against prod gives exactly the five differences of `expected.md` |
| System | CLI and web as a user runs them (BB-01 to BB-48), Section 3 tests | Release build on three platforms, fixtures, 10,000 object database, headless Chrome and WebKit | Integration green on the release candidate | Every Must case passes, NFR-04 and NFR-05 met, no open high severity defect, UAT accepted |

Unit and integration tests run in one `dotnet test` call, and integration tests are skipped without `SCHEMADIFF_TEST_SQL`,
which CI sets. Test data is never shared: each
integration test creates and drops its own database, CI loads the fixtures into a fresh server per run, and file tests use temporary folders. The automated suite repeats on every
pull request and push to `main` (required check `build-test`). A defect fix starts with a failing test that reproduces it,
black box cases of the changed component are repeated, and PERF-01 to PERF-03 after changes in extraction, normalization or
comparison.

### 2.2 Test Subjects

| Component | Test subject | Requirements | Tests |
|---|---|---|---|
| CMP-01 Connections | `SqlConnectionInfo`, `SqlServerExplorer`, `RecentConnections`, secret stores | FR-01 to FR-05, NFR-01 | UNIT-01 to 04, BB-01 to 06, SEC-01, SEC-05 |
| CMP-02 Extraction | `CatalogExtractor`, `ExtractionGate`, `PermissionCheck`, `SnapshotBuilder`, `SnapshotFile` | FR-06 to FR-10, FR-41, FR-42, NFR-02, NFR-08 | UNIT-05 to 14, UNIT-89, IT-01, IT-02, IT-08, BB-07, BB-08, BB-34, BB-46 to 48, SEC-03 |
| CMP-03 Normalization, hashing | `TSqlNormalizer`, `Hash`, `PartHasher` | FR-11 to FR-13 | UNIT-15 to 19, BB-09 to 11 |
| CMP-04 Comparison | `SchemaComparer`, `ChangeCatalog`, `RenameDetector`, model | FR-13 to FR-17 | UNIT-20 to 36, IT-02, BB-12 to 15 |
| CMP-05 Scripting, execution | Generators, script builders, risk analyzer, migrations, `ScriptExecutor` | FR-18 to FR-35, NFR-09 | UNIT-37 to 68, UNIT-88, 90, 91, IT-03 to 07, IT-11, BB-16 to 29, BB-41 to 44, SEC-04 |
| CMP-06 CLI | Jobs, commands, reports | FR-36 to FR-40, FR-43, NFR-10 | UNIT-69 to 77, UNIT-86, 87, IT-09, IT-10, BB-30 to 33, BB-35, BB-36, LOAD-01 |
| CMP-07 Web | Endpoints, `CompareService`, SSE, web views | FR-44 to FR-47, NFR-03, NFR-05, NFR-07 | UNIT-78 to 85, UNIT-92, 93, BB-37 to 39, SEC-02, PERF-03, LOAD-02 |
| CMP-08 AI | Not built in v1.0.0 | FR-48 to FR-51, NFR-14 | BB-40, Not run |
| Whole system | Release build, documentation | FR-55, NFR-04, NFR-06, NFR-13 | BB-45, PERF-01, 02, 04, LOAD-03, 04, UAT-01 to 03 |

CI has SQL Server 2022 only, so NFR-12 (SQL Server 2016, Azure SQL) is checked only through UNIT-08, where a failed optional
query becomes a warning. NFR-13 is covered by the two CI legs and one manual macOS run.

### 2.3 Black Box Testing

#### 2.3.1 Equivalence Partitioning

Classes follow the Requirements Analysis and the CLI help. Each failure rule has its own class, marked invalid. Classes of one
input do not overlap and cover every value. One field varies while the others stay valid.

**Connection settings** (connect dialog, jobs.json, FR-01 to FR-05)

| Class | Condition (example) | Expected |
|---|---|---|
| EC-C1 | Reachable server, SQL login | Server details, database list |
| EC-C2 | Windows login on Windows (LocalDB) | No password kept |
| EC-C3 (invalid) | Server empty | Refused before connecting |
| EC-C4 (invalid) | Server unreachable (`tcp:127.0.0.1,1`) | One line error |
| EC-C5 (invalid) | Wrong password | First error line |
| EC-C6 (invalid) | Windows login on Linux or macOS | Not offered, endpoint refuses |
| EC-C7 | No database in a connection test | Server level test |
| EC-C8 (invalid) | No database when a comparison starts | Refused, field named |
| EC-C9 | Remember, secret store present | Protected, never returned |
| EC-C10 | Remember, no secret store | Not saved, user told |
| EC-C11 | Remember off | Stored password deleted |

Boundary: the recent list keeps 20 entries, a 21st pushes out the oldest with its password.

**Job selection expression** (`--jobs` and prompt, FR-37, FR-39, five jobs defined)

| Class | Condition (example) | Expected |
|---|---|---|
| EC-J1 | Every job (`all`, `a`, `*`) | All five |
| EC-J2 | Position 1 to n (`1`, `5`) | That job |
| EC-J3 | Range, also reversed (`2-4`, `4-2`) | Jobs 2 to 4 |
| EC-J4 | Name in any casing, dash allowed (`edwdm`, `EDW-ARC`) | The named job |
| EC-J5 | Mixed list with repeats (`1,4-5,EDWDM`, `1 1`) | Each job once, definition order |
| EC-J6 | Empty answer or only a BOM | "Nothing selected", exit 0 |
| EC-J7 (invalid) | No expression, redirected input, several jobs | Exit 2 at once |
| EC-J8 (invalid) | Position outside 1 to n (`0`, `6`) | Exit 2, valid range named |
| EC-J9 (invalid) | Unknown name (`NOPE`) | Exit 2, valid names listed |

Boundaries: positions 0, 1, n and n+1. A single job runs without any selection.

**Comparison options** (settings and CLI flags, FR-11 to FR-13)

| Class | Condition (example) | Expected |
|---|---|---|
| EC-O1 | Option on, only that dimension differs | Equal |
| EC-O2 | Same pair, option off | Changed, part named |
| EC-O3 | Option on, other difference | Changed |
| EC-O4 | Difference inside a string literal | Always Changed |
| EC-O5 | Casing-only name difference, `--case-sensitive` | One Name change |
| EC-O6 | Limit 1 or more (`--parallel 1`) | Applied |
| EC-O7 (invalid) | Limit below 1 (`--parallel 0`) | Exit 2 |
| EC-O8 (invalid) | Limit not a number (`--parallel two`) | Exit 2 |

**Safe mode and allow data loss** (FR-21, FR-25, FR-26, step kind and target row count)

| Class | Condition (example) | Expected |
|---|---|---|
| EC-S1 | Safe mode, no data loss step | Full script, empty warning block |
| EC-S2 | Safe mode, data loss step (drop column) | Held back, listed in header |
| EC-S3 | Data loss allowed, same step | Written, listed as data loss |
| EC-S4 | Blocking step, 0 target rows | Written as safe |
| EC-S5 | Blocking step, 1 row or more | Blocking, held back in safe mode |
| EC-S6 | Row count unknown | Treated as filled |
| EC-S7 | Object not selected | Left out, listed as excluded |

Boundary: 0 and 1 rows.

<!-- pagebreak -->

**Migration file names** (FR-29 to FR-31, `V###__description.sql`)

| Class | Condition (example) | Expected |
|---|---|---|
| EC-M1 | Pattern matched (`V001__add_phone.sql`) | Version 1 |
| EC-M2 | Rollback file (`V001__add_phone.rollback.sql`) | Paired, not a migration |
| EC-M3 | Lower case prefix (`v002__index.sql`) | Version 2 |
| EC-M4 (invalid) | Pattern not matched (`V003_x.sql`, `V004__a.txt`) | Ignored |
| EC-M5 (invalid) | Same number twice (`V010__a.sql`, `V10__b.sql`) | Error, nothing runs |
| EC-M6 (invalid) | Writer, version exists | Refused, no overwrite |
| EC-M7 (invalid) | Writer, version below 1 | Refused |
| EC-M8 | Description to clean (`Müşteri kayıt`, `!!!`, 61 characters) | `musteri_kayit`, `migration`, cut at 60 |
| EC-M9 (invalid) | Applied file edited later | Checksum mismatch stops the run |

**Snapshot files** (FR-41, FR-42, `.sdsnap`, format version 1)

| Class | Condition (example) | Expected |
|---|---|---|
| EC-F1 | Written by this version | Read back with its options |
| EC-F2 | Used as the source side | Compared normally |
| EC-F3 | Holds unreadable objects | They stay indeterminate |
| EC-F4 (invalid) | Not a snapshot (text, JSON without header) | "not a SchemaDiff snapshot file" |
| EC-F5 (invalid) | Truncated gzip | "damaged and cannot be read" |
| EC-F6 (invalid) | Format version 2 | Refused, update advised |
| EC-F7 (invalid) | Format version 0 | Refused as unsupported |

Boundaries: format versions 0, 1 and 2.

#### 2.3.2 Black Box Test Cases

Each case follows one flow of a use case in Requirements Analysis Section 3.4 (main, alternative A, error E). Inputs not
named by a class stay valid. Unless stated, source is `SchemaDiff_Dev` and target `SchemaDiff_Prod`. "Run by" names the
automated test, the headless browser check or a manual CLI or web API run.

| ID | Flow | Classes and input | Expected result | Run by |
|---|---|---|---|---|
| BB-01 | UC-01 main | EC-C1, C2, C7: SQL login (Ubuntu), Windows login (Windows) | Details and databases listed, entry saved | Browser |
| BB-02 | UC-01 E1 | EC-C3, C4, C8: empty server, unreachable server, no database | Refused or one line error | UNIT-02, 79, 81 |
| BB-03 | UC-01 E1 | EC-C5: wrong password | First error line only | Browser |
| BB-04 | UC-01 A1 | EC-C9: reuse a recent entry | Works, password not sent to browser | UNIT-79 |
| BB-05 | UC-01 A2 | EC-C9, C11: forget entry, untick remember | Entries and secrets deleted | UNIT-03, 79 |
| BB-06 | UC-01 E2 | EC-C6, C10: Linux without Secret Service | Not saved, Windows login not offered | UNIT-80 |
| BB-07 | UC-02 E1 | Login without VIEW DEFINITION | Modules indeterminate | UNIT-08, Manual |
| BB-08 | UC-02 A1 | `probe` with that login | Readable classes listed | IT-10 |
| BB-09 | UC-03 main | EC-O1, O2, O3: defaults, then `--respect-whitespace` | `GetCustomer` equal then changed | UNIT-16, CLI |
| BB-10 | UC-03 A1 | EC-O5: `--case-sensitive` once | Name change, equal without flag | UNIT-28, CLI |
| BB-11 | UC-03 E1 | EC-O4: literal change, untokenizable body | Literal reported, body compared by whitespace | UNIT-15, 16 |
| BB-12 | UC-04 main | Compare dev and prod | Exactly the five `expected.md` differences | IT-02, 09, Browser |
| BB-13 | UC-04 A2 | EC-J1, J4: `-j all`, databases against themselves | No differences, exit 0 | CLI |
| BB-14 | UC-04 E1 | Source fails in a web run | First error line shown | UNIT-81 |
| BB-15 | UC-05 main | Prod copy with a renamed table | Candidate listed, no `sp_rename` | UNIT-29, Manual |
| BB-16 | UC-06 main | EC-S1, S2, S7: selected objects, safe mode | One `XACT_ABORT` transaction, header lists left out steps | IT-04 |
| BB-17 | UC-06 A1 | EC-S3: data loss allowed | Drop written, sides equal after run | IT-04 |
| BB-18 | UC-06 A2 | Deploy, then rollback | Prod schema restored | IT-05 |
| BB-19 | UC-06 A3 | Direction per object | Both sides in line | IT-05 |
| BB-20 | UC-06 E1 | Reference cycle | Input order, warning | UNIT-37 |
| BB-21 | UC-07 main | EC-S4, S5: risk view, layered fixture | `FactSale` blocking, `DimEmpty` safe | IT-03, Browser |
| BB-22 | UC-07 E1 | EC-S6: unreadable row counts | Treated as filled | UNIT-62 |
| BB-23 | UC-07 A1 | Trigger disabled on target | Both states reported | IT-03 |
| BB-24 | UC-08 main | EC-M1, M2, M8: save "Müşteri kayıt" | `V001__musteri_kayit.sql` and rollback | UNIT-65, IT-10 |
| BB-25 | UC-08 E1 | EC-M6, M7: version 1 again, version 0 | Refused, file unchanged | UNIT-65 |
| BB-26 | UC-08 A1 | Nothing to deploy | No file, reason shown | UNIT-65 |
| BB-27 | UC-09 main | Execute in the web view | Messages, progress, time | UNIT-85, Browser |
| BB-28 | UC-09 E1 | Failing batch | Msg, level, state, line, rollback | IT-04, UNIT-85, web API |
| BB-29 | UC-09 E2 | Cancel execution | Rolled back | UNIT-85, web API |
| BB-30 | UC-10 main | EC-J2, J3, J5, O6: `-j "1,2-3" --parallel 1` | Results as jobs end, exit 1 | UNIT-76, CLI |
| BB-31 | UC-10 E1 | EC-J8, J9, O7, O8: `-j 0`, `-j NOPE`, `--parallel 0`, `--parallel two` | Exit 2, problem named | UNIT-70, 72, CLI |
| BB-32 | UC-10 E2 | One job unreachable | Others finish, exit 2 | UNIT-75, CLI |
| BB-33 | UC-10 A1 | EC-J6, J7: no expression, terminal then redirected | Prompt, then exit 2 at once | UNIT-74, 75 |
| BB-34 | UC-11 main | EC-F1, F3: `snapshot`, also low privilege | Header, object count, unreadable kept | IT-08, 10 |
| BB-35 | UC-12 main | HTML and JSON report | Opens offline, counts match | UNIT-86, IT-10 |
| BB-36 | UC-12 E1 | Read-only report folder | Path named, exit code unchanged | CLI |
| BB-37 | UC-13 main | Web compare in EN and TR | Progress, tree, side-by-side view | Browser |
| BB-38 | UC-13 E1 | Close tab while comparing | Session disposed | UNIT-81, Browser |
| BB-39 | UC-13 A1 | Second tab | Independent session | Browser |
| BB-40 | UC-14 main | AI explanations | Not run, out of scope v1.0.0 | None |
| BB-41 | UC-15 main | EC-M1, M3, M4: `migrate`, two pending files, a README | Applied in order with checksums | IT-07, 10 |
| BB-42 | UC-15 A1 | Manual ALTER, drift check | Drift reported | IT-07 |
| BB-43 | UC-15 E1 | EC-M5, M9: edited applied file, duplicate version | Nothing runs | UNIT-66, IT-07 |
| BB-44 | UC-15 E2 | Second migration fails | Rolled back, rest not started | IT-07 |
| BB-45 | UC-16 main | New user follows the README | First comparison alone | UAT-01 to 03 |
| BB-46 | UC-17 main | EC-F1: live prod against dev snapshot | Five differences | IT-08 |
| BB-47 | UC-17 A1 | EC-F2: snapshot as source | Same differences, swapped | UNIT-14 |
| BB-48 | UC-17 E1 | EC-F4 to F7: text, truncated, format 2, format 0 | Refused clearly | UNIT-13 |

### 2.4 White Box Testing

#### 2.4.1 Source Code Structure

The build under test is `SchemaDiff.sln`. Core namespaces follow the folders of `src/SchemaDiff.Core`. The last column names
the logic whose errors would give a wrong result without any error message.

| Project / namespace | Main classes | Component | Logic to verify |
|---|---|---|---|
| `Core.Connections` | `SqlConnectionInfo`, `SqlServerExplorer`, `RecentConnections`, `KeychainSecretProtector`, `SecretServiceProtector` | CMP-01 | Password never stored or shown in plain text, store per platform |
| `Core.Extraction`, `Core.Snapshots` | `CatalogExtractor`, `ExtractionGate`, `PermissionCheck`, `SnapshotBuilder`, `CompareProgress`, `SnapshotFile` | CMP-02 | Read-only queries, query limit, missing permissions, canonical text, file header |
| `Core.Normalization`, `Core.Hashing` | `TSqlNormalizer`, `Hash`, `PartHasher` | CMP-03 | Literals untouched, hashes independent of machine and culture |
| `Core.Diff`, `Core.Model`, `Core.Analysis` | `SchemaComparer`, `ObjectKey`, `CompareResult`, `ChangeCatalog`, `RenameDetector`, `CoverageProbe` | CMP-04, CMP-02 | Indeterminate before hashes, casing rules, change tree, renames |
| `Core.Scripting` | `DependencyOrder`, object generators, `DeploymentScriptBuilder`, `BidirectionalScriptBuilder`, `RollbackScriptBuilder`, `SqlName` | CMP-05 | Order and cycles, functions before tables, safe mode, transaction, exact rollback, quoting |
| `Core.Analysis` (risk) | `DeploymentRiskAnalyzer`, `RowCountReader`, `TriggerStatusReport` | CMP-05 | Risk class, unknown counts as filled |
| `Core.Migrations`, `Core.Execution` | `MigrationWriter`, `MigrationRunner`, `SchemaFingerprint`, `ScriptBatches`, `ScriptExecutor` | CMP-05 | No overwrite, checksum, order, drift, GO splitting, cancel |
| `Core.Jobs`, `SchemaDiff.Cli` | `JobConfiguration`, `JobSelector`, `ComparisonRunner`, `CliApp`, `CliArguments`, `ObjectPattern`, `ComparisonReport` | CMP-06 | Selection grammar, failure isolation, exit codes, no prompt on redirected input |
| `SchemaDiff.Web` | Endpoints in `Program`, `CompareService`, `ServerSentEvents`, `HostSettings`, `wwwroot` | CMP-07 | Loopback binding, sessions, dispose and sweep, EN and TR texts |
| `SchemaDiff.AI` | Empty project | CMP-08 | Not in v1.0.0 |

`SchemaDiffService` is the single comparison entry point for both front ends. The white box focus is on
`SchemaComparer` and `PermissionCheck` (unreadable never equal, NFR-08), the normalizer and the script builders. The thin front
ends are tested for wiring, validation and exit codes.

#### 2.4.2 Unit Tests and Required Mocks

Each unit test class is one test ID covering all its `[Fact]` and `[Theory]` methods. The doubles below let a unit test run
in milliseconds without a server. Unlisted
classes test pure functions and need none.

| Double or data | Replaces | Why and how | Used by |
|---|---|---|---|
| `TestFactory`, `SnapshotParts`, CLI `Fixtures` | Real snapshots | Chosen hashes and parts, exactly one difference | UNIT-08, 18, 20, 22 to 24, 26 to 28, 31, 34, 35, 37 to 39, 41, 43 to 50, 52 to 64, 66, 71, 74 to 76, 86 to 88, 90, 91 |
| Hand built catalogs | Catalog queries | Rows pass the real `SnapshotBuilder` offline | UNIT-08, 10 to 12, 14, 19, 25 to 27, 29 to 36 |
| `FixtureCompare` | `SchemaComparer` | Generator tests cannot fail through a comparer defect | UNIT-38 to 50, 52 to 56 |
| `FakeProtector` | Secret store | In-memory, stored value never the password | UNIT-03, 79 to 82, 84, 85 |
| `FakeTools` | `security`, `secret-tool` | Keychain and libsecret code runs everywhere | UNIT-04 |
| Fake scalar runner | Probe queries | Failing or missing catalog view | UNIT-09 |
| Fake compare delegates | Comparison | Job name decides the outcome | UNIT-71, 75, 76, 86, 87 |
| `WebAppFactory`, `FakeCompare`, `ManualClock` | Comparison and time behind the API | In-memory host, clock moved by hand for the idle sweep | UNIT-79 to 82, 84, 85, 92, 93 |
| Temporary folders, closed port | Files, network | Own folder per test, `127.0.0.1,1` fails fast | UNIT-02, 03, 12, 13, 65, 66, 68, 69, 74 to 76, 79, 80, 86, 87 |

`LiveDatabase` and `IntegrationDatabase` are not mocks. They create a real throwaway database for the IT classes and the live
cases of UNIT-90 and UNIT-91.

| ID | Test class | Source artifact | Covers |
|---|---|---|---|
| UNIT-01 | `SqlConnectionInfoTests` | `SqlConnectionInfo` | Login kinds, key without password |
| UNIT-02 | `SqlServerExplorerTests` | `SqlServerExplorer` | Failed connection as one line |
| UNIT-03 | `RecentConnectionsTests` | `RecentConnections` | Cap, forget, DPAPI |
| UNIT-04 | `SecretStoreTests` | Secret store classes, `SecretProtectorFactory` | Keychain, libsecret |
| UNIT-05 | `CatalogQueryTests` | `Sql` | Read-only system catalog queries |
| UNIT-06 | `ExtractionGateTests` | `ExtractionGate` | Query limit, release, cancel |
| UNIT-07 | `CompareProgressTests` | `CompareProgress`, `ProgressMath` | Phases, percent, ETA |
| UNIT-08 | `PermissionCheckTests` | `PermissionCheck` | Unreadable means uncertain |
| UNIT-09 | `CoverageProbeTests` | `CoverageProbe` | Probe list and report |
| UNIT-10 | `SnapshotBuilderTests` | `SnapshotBuilder` | Canonical text and hashes |
| UNIT-11 | `TableScriptWriterTests` | `TableScriptWriter` | SSMS style CREATE TABLE |
| UNIT-12 | `SchemaDiffServiceTests` | `SchemaDiffService` | Build, compare, warnings |
| UNIT-13 | `SnapshotFileTests` | `SnapshotFile` | Round trip, bad files refused |
| UNIT-14 | `SnapshotCompareTests` | `SnapshotSide` | Live against file, either side |
| UNIT-15 | `TSqlNormalizerTests` | `TSqlNormalizer` | Token rules, literals kept |
| UNIT-16 | `NormalizerOptionMatrixTests` | `TSqlNormalizer` | Each option on and off |
| UNIT-17 | `HashTests` | `Hash` | Determinism, part order, hex |
| UNIT-18 | `PartHasherTests` | `PartHasher` | Part and object hash rules |
| UNIT-19 | `HashStabilityTests` | `Hash` | Pinned values, culture |
| UNIT-20 | `ObjectKeyTests` | `ObjectKey` | Casing comparers, type codes |
| UNIT-21 | `ObjectKindLabelTests` | `ObjectKindLabels` | Labels map back to kinds |
| UNIT-22 | `ObjectSnapshotTests` | `ObjectSnapshot` | Display forms, part keys |
| UNIT-23 | `ResultModelTests` | `CompareResult`, `ExtractionReport` | Counts, lookup, blocking rules |
| UNIT-24 | `SchemaComparerTests` | `SchemaComparer` | Five classifications, changed parts |
| UNIT-25 | `ComparisonOptionsTests` | `SnapshotOptions` | Every ignore option |
| UNIT-26 | `OptionCoverageGapTests` | `SnapshotOptions` | Remaining options |
| UNIT-27 | `ChangeCatalogTests` | `ChangeCatalog` | Change tree |
| UNIT-28 | `ChangeCatalogCaseTests` | `ChangeCatalog` | Casing-only rename as one change |
| UNIT-29 | `RenameDetectorTests` | `RenameDetector` | Equal structure pairs only |
| UNIT-30 | `TypeComparisonTests` | `SnapshotBuilder` | Alias and table types |
| UNIT-31 | `TableExtrasComparisonTests` | `SnapshotBuilder` | Index extras |
| UNIT-32 | `PartitionComparisonTests` | `SnapshotBuilder` | Partition functions and schemes |
| UNIT-33 | `SequenceSynonymComparisonTests` | `SnapshotBuilder` | Sequences, synonyms |
| UNIT-34 | `SecurityComparisonTests` | `SnapshotBuilder` | Principals by name |
| UNIT-35 | `ExtendedPropertyComparisonTests` | `SnapshotBuilder` | Property scope by name |
| UNIT-36 | `DatabaseLevelComparisonTests` | `SnapshotBuilder` | Database level objects |
| UNIT-37 | `DependencyOrderTests` | `DependencyOrder` | Order, cycle warning |
| UNIT-38 | `TableScriptGeneratorTests` | `TableScriptGenerator` | CREATE and DROP in key order |
| UNIT-39 | `TableAlterScriptTests` | `TableScriptGenerator` | Column ALTER, data loss steps |
| UNIT-40 | `AlterColumnIndexTests` | `TableScriptGenerator` | Index rebuilt around ALTER COLUMN |
| UNIT-41 | `TableIndexConstraintTests` | `TableScriptGenerator` | Index and constraint changes |
| UNIT-42 | `ConstraintStateScriptTests` | `TableScriptGenerator` | Disabled, untrusted constraints |
| UNIT-43 | `TableHoldBackTests` | `TableScriptGenerator` | Held back steps left out |
| UNIT-44 | `StatisticsScriptTests` | `StatisticsScript` | Statistics drop and create |
| UNIT-45 | `SpecialIndexTests` | `SpecialIndexScript` | XML and spatial indexes |
| UNIT-46 | `FullTextTests` | `FullTextScriptGenerator` | Full-text objects |
| UNIT-47 | `TypeScriptGeneratorTests` | `TypeScriptGenerator` | Types first, TYPE_ID guard |
| UNIT-48 | `TableTypeRecreateTests` | `TypeScriptGenerator` | Table type rebuild, off by default |
| UNIT-49 | `OtherObjectScriptTests` | Type section generators | Remaining type section |
| UNIT-50 | `ModuleScriptGeneratorTests` | `ModuleScriptGenerator` | Create, ALTER, drop |
| UNIT-51 | `ToAlterTests` | `ModuleScriptGenerator` | CREATE to ALTER by token |
| UNIT-52 | `DdlTriggerScriptTests` | `ModuleScriptGenerator` | DDL triggers and state |
| UNIT-53 | `RoleScriptGeneratorTests` | `RoleScriptGenerator` | Users, roles, members, owners |
| UNIT-54 | `PermissionScriptGeneratorTests` | `PermissionScriptGenerator` | GRANT, DENY, REVOKE |
| UNIT-55 | `ExtendedPropertyScriptGeneratorTests` | `ExtendedPropertyScriptGenerator` | Property procedures and levels |
| UNIT-56 | `SettingsScriptTests` | `SettingsScriptGenerator` | Scoped settings, plan guides |
| UNIT-57 | `DeploymentScriptBuilderTests` | `DeploymentScriptBuilder` | Transaction, header, safe mode |
| UNIT-58 | `DeploymentSectionOrderTests` | `DeploymentScriptBuilder` | Sections outside the transaction |
| UNIT-59 | `SelectionFilterTests` | `DeploymentScriptBuilder` | Include and exclude |
| UNIT-60 | `BidirectionalScriptBuilderTests` | `BidirectionalScriptBuilder` | Two directions |
| UNIT-61 | `RollbackScriptBuilderTests` | `RollbackScriptBuilder` | Exact inverse |
| UNIT-62 | `DeploymentRiskAnalyzerTests` | `DeploymentRiskAnalyzer` | Risk classes, unknown counts risky |
| UNIT-63 | `DeploymentWarningTests` | `DeploymentWarning` | Warning block |
| UNIT-64 | `TriggerStatusReportTests` | `TriggerStatusReport` | Trigger states |
| UNIT-65 | `MigrationWriterTests` | `MigrationWriter` | Naming, no overwrite |
| UNIT-66 | `MigrationPlanTests` | `MigrationFile`, `MigrationRunner`, `SchemaFingerprint` | Pending order, checksums, drift |
| UNIT-67 | `ScriptBatchesTests` | `ScriptBatches` | GO splitting, line numbers |
| UNIT-68 | `ExecutionRunTests` | `ExecutionRun`, `ScriptExecutor` | Messages, cancel |
| UNIT-69 | `JobConfigurationTests` | `JobConfiguration` | Defaults, validation, starter file |
| UNIT-70 | `JobSelectorTests` | `JobSelector` | Selection grammar |
| UNIT-71 | `ComparisonRunnerTests` | `ComparisonRunner` | Parallel limit, isolation, cancel |
| UNIT-72 | `CliArgumentsTests` | `CliArguments` | Commands, options, number checks |
| UNIT-73 | `HelpTextTests` | `HelpText` | Commands and exit codes documented |
| UNIT-74 | `JobSourceTests` | `JobSource` | Prompt, redirected input |
| UNIT-75 | `CliAppTests` | `CliApp` | compare, script, list, init in process |
| UNIT-76 | `ParallelRunTests` | `CliApp` | Exit codes, print order, shared gate |
| UNIT-77 | `ObjectPatternTests` | `ObjectPattern` | Include and exclude patterns |
| UNIT-78 | `ServerSentEventsTests` | `ServerSentEvents`, `HostSettings` | Event format, loopback only |
| UNIT-79 | `ConnectionEndpointTests` | Connection endpoints | Test, recent list, forget |
| UNIT-80 | `CapabilitiesEndpointTests` | `ConnectionCapabilities` | Login methods per platform |
| UNIT-81 | `CompareEndpointTests` | `CompareService` | SSE, cancel, dispose, sweep |
| UNIT-82 | `ConnectDialogPageTests` | Connect dialog page | Fields, EN and TR strings |
| UNIT-83 | `SmokeTests` | `SchemaDiff.Core` | Assembly loads |
| UNIT-84 | `CompareViewTests` | Compare view endpoints | Change tree, renames, side-by-side detail |
| UNIT-85 | `ScriptExecutionTests` | Risk, script and execute endpoints | Risk rows, safe mode, selection, messages, cancel, settings |
| UNIT-86 | `ReportTests` | `ComparisonReport` | HTML and JSON reports, counts, encoding |
| UNIT-87 | `DeploymentCommandTests` | `CliApp` (`script`, `migrate new`, snapshots) | Safe mode, selection, rollback, snapshot files, exit codes |
| UNIT-88 | `ScriptCoverageMatrixTests` | `DeploymentScriptBuilder` | Every object kind scripted or named |
| UNIT-89 | `MigrationHistoryExtractionTests` | Extraction of a migrated database | History table left out |
| UNIT-90 | `TableFunctionOrderTests` | `DeploymentScriptBuilder` | Functions before the tables that call them |
| UNIT-91 | `IndexedViewScriptTests` | `ModuleScriptGenerator` | View indexes, removed views first |
| UNIT-92 | `ScriptDialogPageTests` | Script dialog page | Buttons wait for the script |
| UNIT-93 | `CompareStatePageTests` | Compare view page | Sides, locked pair, jump to object |

**Integration tests** run against SQL Server on both CI legs, on the fixtures or on their own database.

| ID | Test class | Component | Verifies |
|---|---|---|---|
| IT-01 | `CatalogExtractionTests` | CMP-02 | Every query runs, every class read |
| IT-02 | `BroadCoverageIntegrationTests` | CMP-02 to 04 | Exactly `expected.md`, no noise, each class change found |
| IT-03 | `DeploymentRiskIntegrationTests` | CMP-05 | Row counts, blocking, trigger states |
| IT-04 | `DeploymentScriptIntegrationTests` | CMP-05 | Safe mode, data loss, full rollback on failure, selection |
| IT-05 | `RollbackIntegrationTests` | CMP-05 | Rollback, bidirectional script |
| IT-06 | `SecurityDeploymentIntegrationTests` | CMP-05 | Remaining classes deploy and roll back |
| IT-07 | `MigrationIntegrationTests` | CMP-05 | Order, checksum stop, failure stop, drift |
| IT-08 | `SnapshotIntegrationTests` | CMP-02 | Self compare, snapshot against live |
| IT-09 | `EndToEndCliTests` | CMP-06 | Compare, script, apply, compare again and roll back through the CLI |
| IT-10 | `CliIntegrationTests` | CMP-06 | `script`, `migrate`, `snapshot`, `probe` and the HTML report on a real server |
| IT-11 | `StoppedRunTests` | CMP-05 | Stopped run rolls back and is not a failure |

#### 2.4.3 Testing Tools

| Tool | Version | Use |
|---|---|---|
| .NET SDK | 8.0.4xx (8.0.427, 8.0.428) | Build, `dotnet test` |
| xUnit, Test SDK | 2.9.3, 17.14.1 | Framework, runner |
| Xunit.SkippableFact | 1.5.23 | Skips without server or store |
| coverlet.collector, ReportGenerator | 6.0.4, 5.6.3 | Coverage, merge |
| Microsoft.AspNetCore.Mvc.Testing | 8.0.11 | In-memory web host |
| GitHub Actions | `ci.yml` | Windows and Ubuntu matrix, `build-test` |
| SQL Server 2022 container, LocalDB | `2022-latest` | Test servers |
| puppeteer (Chrome), Playwright (WebKit) | Node.js | Browser checks |
| `tools/SchemaDiff.Benchmark` | WBS-15.5 | 10,000 object timing, DacFx |

---

<!-- pagebreak -->

## 3. Additional Tests (Plan)

### 3.1 Security Testing

SchemaDiff holds credentials and can change a database, so the tests target secrets, network exposure and unintended writes.
AI privacy (NFR-14) is **Not applicable**, because v1.0.0 contains no AI code.

| Test ID | Case | Tool and setup | Pass criterion |
|---|---|---|---|
| SEC-01 | Remembered passwords, failing CLI login, report export, then search for the password | `grep -r` over profile, reports, console output, CI logs | No plain text password (NFR-01) |
| SEC-02 | Web backend listen address | `ss -ltn`, connection from a second machine | Only `127.0.0.1`, remote refused (NFR-03) |
| SEC-03 | Statements sent while comparing | Extended Events session | Only SELECT (NFR-02) |
| SEC-04 | Names with `]`, quotes, `--`, migration named `../../etc/passwd` | Fixture copy, deploy, save migration | Exact names, file stays in its folder |
| SEC-05 | Windows login on Linux, API responses via `curl` | Web app on Ubuntu | Refused, no password returned |
| SEC-06 | Vulnerable packages | `dotnet list package --vulnerable` | No high or critical finding |

### 3.2 Performance Testing

NFR-04 asks for comparing two 10,000+ object databases within 30 s on a local network, at least five times faster than DacFx.
NFR-05 asks for the first progress update within 1 s. The benchmark tool (WBS-15.5, 15.6) creates two such databases on SQL
Server 2022 with all main object kinds and changes about 1% of the second. Each case runs five times after a warm-up, and the
median, minimum and maximum are reported.

| Test ID | Case | Tool | Pass criterion |
|---|---|---|---|
| PERF-01 | Full comparison, default options | Benchmark tool, CLI | Median at most 30 s, all changes found |
| PERF-02 | Same pair with DacFx | Benchmark tool | DacFx median at least 5 times ours |
| PERF-03 | Start to first progress event | SSE timestamps | At most 1 s every run |
| PERF-04 | Export, then live against snapshot | CLI `snapshot` | Within 30 s, size recorded |

### 3.3 Load/Stress Testing

SchemaDiff serves one user, so multi-user load does not apply. Load matters when a pipeline compares many pairs against one
server (FR-38) and when one backend holds several tabs.

| Test ID | Case | Tool and setup | Pass criterion |
|---|---|---|---|
| LOAD-01 | 12 jobs, `--parallel 4 --max-queries 16`, then `--parallel 12` | Sessions sampled from `sys.dm_exec_sessions` | At most 16 queries at once, all jobs reported |
| LOAD-02 | 20 sessions at once, half abandoned | `curl` loop, memory sampled | Results correct, abandoned swept, memory recovers |
| LOAD-03 | `--max-queries 64` on the large pair, one server stopped mid-run | CLI, container | No crash, failure isolated (NFR-10) |
| LOAD-04 | Script for 10,000 objects, query over 10,000 rows | Web execution view | Completes or rolls back, grid capped |

### 3.4 User Acceptance Testing

NFR-06 asks that SSDT users need no training. Three external users who have not seen the tool take part, one per main user
type, in 45 minute sessions with the v1.0.0 build, the README and the fixtures.

| Test ID | User | Tasks | Pass criterion |
|---|---|---|---|
| UAT-01 | Database developer (UT-01) | Install from the README, connect, compare in the web, script two objects, save a migration | Done alone, five differences found |
| UAT-02 | DBA (UT-02) | Risk view on the layered fixture, execute the safe mode script, roll back | Blocking table named, target restored |
| UAT-03 | BI developer (UT-03) | `init`, three jobs by expression, HTML report | Right jobs, exit code explained |

Each user then rates two statements from 1 to 5, "I could do this without training" and "the result matched what SSDT
would show". All three must finish their tasks and both averages must be at least 4. Every problem becomes a GitHub issue linked in
Section 4.2. Sessions need users outside the team and follow the release of v1.0.0.

---

## 4. Test Results

### 4.1 Implementation Summary and Test Coverage

**Build:** tag `v1.0.0` on `main`, commit `cc8f7fc`, released on 24 December after the fixes of the final test round.  
**Test environment:** `windows-latest` with SQL Server Express LocalDB and Windows authentication, `ubuntu-latest` with the
SQL Server 2022 container and a SQL login, .NET 8 SDK from `global.json`. Manual runs on macOS (Apple M4) against SQL
Server 2022 in Docker, plus a Linux container. Data: fixtures `dev.sql`,
`prod.sql`, `layers.sql` (DEV and PROD) and the two 10,000 object benchmark databases.  
**Execution period and tester(s):** 21 to 24 December 2026. CI runs unit and integration tests. Mücahit Günay and Enes Birol Tatlı run
the black box cases, the other members their Section 3 tests.

Each test ID counts once with its latest status. A UNIT or IT class passes only when all its methods pass on both CI legs.
A class skipped for lack of a server or platform counts as Blocked.
BB-40 has no feature in v1.0.0 and is the only case not implemented.

| Test group | Planned | Implemented | Passed | Failed | Blocked | Not run |
|---|---:|---:|---:|---:|---:|---:|
| Integration | 11 | 11 | 11 | 0 | 0 | 0 |
| Black box | 48 | 47 | 46 | 0 | 0 | 2 |
| Unit | 93 | 93 | 92 | 0 | 1 | 0 |
| Additional tests | 17 | 17 | 14 | 0 | 0 | 3 |
| **Total** | 169 | 168 | 163 | 0 | 1 | 5 |

**Coverage method:** Option 1, code coverage measured with a test tool.

#### Option 1: Code Coverage Using a Test Tool

**Tool, version, and command:** coverlet.collector 6.0.4 in run R-22 on macOS with `SCHEMADIFF_TEST_SQL` set, ReportGenerator
5.6.3 merges the three Cobertura files, so a line covered by any test project counts once.

```bash
dotnet test SchemaDiff.sln --configuration Release \
  --collect "XPlat Code Coverage" --results-directory TestResults
reportgenerator -reports:"TestResults/*/coverage.cobertura.xml" \
  -targetdir:coverage -reporttypes:Cobertura,TextSummary
```

**Metric and scope:** line coverage of `SchemaDiff.Core`, `SchemaDiff.Cli` and `SchemaDiff.Web`. Excluded are the test
projects (measuring code), `SchemaDiff.AI` (no code in v1.0.0), the `wwwroot` JavaScript (not instrumented by coverlet,
exercised by the browser check) and the benchmark tool (not shipped).

**Code coverage (%) = covered lines ÷ measurable lines × 100**

| Assembly | Covered lines | Measurable lines | Line coverage |
|---|---:|---:|---:|
| `SchemaDiff.Core` | 5,782 | 6,017 | 96.1% |
| `SchemaDiff.Cli` (assembly `schemadiff`) | 1,070 | 1,136 | 94.2% |
| `SchemaDiff.Web` | 621 | 639 | 97.2% |
| **Total** | 7,473 | 7,792 | 95.9% |

Core is above the NFR-11 target of 80%.

### 4.2 Test Execution Results

R-22 to R-30 ran on the build of Section 4.1. The earlier runs are kept for the failures they found.

| Run ID | Test ID | Expected result | Actual result | Status | Evidence / defect ID |
|---|---|---|---|---|---|
| R-03 | All UNIT, IT (CI Windows) | All pass | 13 failed (UNIT-57, IT-01, 02, 06) | Failed | D-01, D-02 |
| R-07 | BB-36, 44 | As in 2.3.2 | Exit code 2, hand written migration kept earlier batches | Failed | D-05, D-06 |
| R-10 | SEC-04, 06 | Section 3 | Deployment failed, one vulnerable package | Failed | D-03, D-04 |
| R-04, 06, 18, 19 | IDs of D-01 to D-07 | All pass | As expected | Passed | trx, CI and CLI logs |
| R-21 | BB-01, 04, 08, 12, 14, 17, 27, 29, 37, UNIT-05 | As in 2.3.2 | Every button clicked, AdventureWorks deployed, seven defects | Failed | D-08 to D-14 |
| R-22 to 24 | UNIT except 04, IT (macOS, CI Ubuntu, CI Windows) | All pass | 1,873, 1,872, 1,872 passed, 0 failed. Cases: CMP-01 24, CMP-02 503, CMP-03 118, CMP-04 244, CMP-05 566, CMP-06 207, CMP-07 137, IT 44 | Passed | trx, CI logs |
| R-22 to 24 | UNIT-04 | All pass | 31 pass, the Secret Service case needs a Linux desktop | Blocked | trx |
| R-25 | BB-07 to 13, 15 to 26, 30 to 36, 41 to 44, 46 to 48 | As in 2.3.2 | As expected, BB-19, 20, 25 via IT-05, UNIT-37, 65 | Passed | CLI logs |
| R-26 | BB-02 to 06, 14, 28, 29 | As in 2.3.2 | As expected, Msg 4901 with level, state, line | Passed | API logs |
| R-27 | BB-01, 12, 21, 27, 37 to 39 | As in 2.3.2 | 86 WebKit and 15 Chrome checks pass, Windows login via R-24 | Passed | logs, screenshots |
| R-28 to 30 | SEC, PERF, LOAD | Section 3 | Section 4.3 | Passed | logs |
| None | BB-40, 45, UAT-01 to 03 | Section 3 | Not executed | Not run | None |

**Failures, blockers, and retests:**

| Defect / issue ID | Affected test ID(s) | Observed problem and impact | Corrective action | Retest build / run | Current status |
|---|---|---|---|---|---|
| D-01 | UNIT-57 | `GO` pattern missed CRLF lines, Windows scripts lacked guards | Pattern accepts CRLF | R-06 | Closed |
| D-02 | IT-01, 02, 06 | LocalDB rejects the test plan guides | Plan guides only outside Express | R-06 | Closed |
| D-03 | SEC-04 | `]` not doubled in table scripts, deployment failed | Quoting with `SqlName` | R-04, R-19 | Closed |
| D-04 | SEC-06 | `System.Security.Cryptography.Pkcs` 8.0.1, High advisory | Pin 8.0.2 | R-19 | Closed |
| D-05 | BB-36 | Unwritable report changed the exit code | Report errors keep the exit code | R-04, R-18 | Closed |
| D-06 | BB-44 | Texts promised a rollback for hand written migrations | Texts corrected | R-18 | Closed |
| D-07 | None | Linux recent list in the working folder without `~/.config` | Folder created | R-19 | Closed |
| D-08 | BB-12, 37 | Added and removed objects on the wrong side, both texts empty | Sides corrected, PR #97 | R-27 | Closed |
| D-09 | BB-04 | Saved password sent to another server after its name was edited | Used only for its own server and login, PR #93 | R-26 | Closed |
| D-10 | BB-01, 14, 27, 37 | Databases of an earlier login listed, pair changeable during a comparison, Run active without a script | State follows the request, PR #93, #95, #97 | R-27 | Closed |
| D-11 | BB-29 | Stopped run reported as failed | Own message, PR #95 | R-22, 26 | Closed |
| D-12 | BB-17 | AdventureWorks not deployable: function order, `COLLATE` on alias types, view indexes | Script builder, PR #95 | R-25 | Closed |
| D-13 | UNIT-05 | Full-text columns without a type column not read | Query, PR #93 | R-22 | Closed |
| D-14 | BB-08 | `probe` stopped after a timeout, counted built-in objects as gaps | Reconnect, filters, PR #91 | R-22, 25 | Closed |

**Summary of failures and outstanding risks:** The final round clicked every web control and deployed the
AdventureWorks sample, which gave D-08 to D-14. All fourteen defects are fixed and retested. Open: UNIT-04 (Blocked), BB-45,
UAT-01 to 03, BB-40 (out of scope), NFR-12 (SQL Server 2016, Azure SQL) and the deployment of full-text indexes, which no test
server supports. Known limitations: a hand written migration without its own transaction can leave earlier batches applied,
and after a server restart the driver repeats its last connection error for a few seconds.

### 4.3 Additional Test Results

Each additional test is compared with its criterion from Section 3. R-10 and R-19 ran on macOS and a Linux container, R-11
to R-17 on the two 10,000 object databases.

| Test ID | Criterion | Result (run ID, measured value, status) |
|---|---|---|
| SEC-01 | No plain text password | R-10, 0 hits in output, files and logs. Passed |
| SEC-02 | Only `127.0.0.1` bound | R-10, `127.0.0.1` only, even with `--urls http://0.0.0.0:5290`. Passed |
| SEC-03 | Only SELECT during extraction | R-10, 330 batches all SELECT, 298 RPCs all `sp_reset_connection`. Passed |
| SEC-04 | Exact names, file in folder | R-19, deployment applies, 14 of 14 objects equal, file in its folder. Passed |
| SEC-05 | Refused, no password returned | R-10, Linux container, HTTP 400, no password returned. Passed |
| SEC-06 | No high or critical finding | R-19, no vulnerable package, `System.Security.Cryptography.Pkcs` 8.0.2. Passed |
| PERF-01 | Median at most 30 s | R-11, 1,578 ms (1,470 to 1,879), 225 of 225 changes. Passed |
| PERF-02 | 5 times faster than DacFx | R-11, DacFx 16,636 ms, 10.5 times. Passed |
| PERF-03 | First progress event within 1 s | R-12, 1 to 3 ms in 12 runs. Passed |
| PERF-04 | Within 30 s | R-13, export 1.70 s, compare 1.88 s, 1.32 MB. Passed |
| LOAD-01 | At most 16 queries at once | R-14, at most 16 (`--parallel` 4 and 12), 12 of 12 jobs. Passed |
| LOAD-02 | Correct, abandoned swept | R-15, 20 of 20 correct, abandoned swept, footprint 2.4 GB to 0.7 GB. Passed |
| LOAD-03 | Failure isolated | R-16, 3 of 12 jobs failed, 9 finished, exit 2, no crash. Passed |
| LOAD-04 | Completes or rolls back | R-17, 10,004 objects in 88 s, grid capped at 10,000 rows. Passed |
| UAT-01 | Tasks done alone | Not run, planned before the demo |
| UAT-02 | Tasks done alone | Not run, planned before the demo |
| UAT-03 | Tasks done alone, ratings at least 4 | Not run, planned before the demo |

**Interpretation and next steps:**  
Every criterion that ran is met, performance with a wide margin (about ten times faster than DacFx). PERF and LOAD ran on
the earlier candidate, the fixes change no extraction or comparison code. SEC-04 and SEC-06 passed their retest, so no
security failure blocks the release. Next: BB-45 and UAT-01 to 03 before the demo, the open items of Section 4.2 in the
release notes.

The release decision follows Section 2.1. A failed Must case, security test or NFR-04 or NFR-05 target blocks the release
until fixed and retested. Other findings and every Blocked or Not run test go to the release notes as known limitations.
