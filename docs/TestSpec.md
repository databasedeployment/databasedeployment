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
| **Submission date** | 2026-12-23 |
| **Document version** | 1.0 |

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

---

## 1. Introduction

This document plans and reports the tests of SchemaDiff v1.0.0, which compares two SQL Server schemas, writes a dependency
ordered deployment script, analyzes its risk, executes it, and manages migrations and snapshots through a CLI and a local web
interface.

The build under test is `SchemaDiff.Core`, `SchemaDiff.Cli` and `SchemaDiff.Web` on .NET 8 for Windows, Linux and macOS.
Requirement and use case IDs (`FR-##`, `NFR-##`, `UC-##`) come from the Requirements Analysis v1.0, component IDs (`CMP-01`
to `CMP-08`) from the Design Specification v1.1. The AI assistant (CMP-08) is optional and not in v1.0.0, so UC-14 and FR-48
to FR-51 are marked **Not run, out of scope v1.0.0**.

Every WBS pull request was written test-first, so the tests run in CI on every change. All parts of v1.0.0 are merged
and their tests are in the same tables. Test IDs stay the same from planning to execution.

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

**Selected strategy:** Bottom-up incremental integration, written test-first per WBS activity and repeated in CI on every change.

**Rationale:** `SchemaDiff.Core` holds all logic and does not depend on the front ends. Every result rests on the normalizer
and the hashes, so these are verified first, and each higher layer is then tested on real, verified classes. Only system
boundaries are replaced: SQL Server, the secret store, the clock and, for CLI and web tests, the comparison.

| Stage | Components or behaviors under test | Environment and test data | Entry condition | Completion criterion |
|---|---|---|---|---|
| Unit | CMP-01 to CMP-07 classes in isolation (UNIT-01 to UNIT-89) | xUnit, doubles of Section 2.4.2, no server | Build with 0 warnings, test commit first | All pass on Windows and Ubuntu, Core line coverage at least 80% (NFR-11) |
| Integration | Core, CLI and web against SQL Server (IT-01 to IT-10) | SQL Server 2022 container (Ubuntu), LocalDB (Windows), fixtures `dev.sql`, `prod.sql`, `layers.sql` | Unit stage green, `SCHEMADIFF_TEST_SQL` set | All pass on both legs, dev against prod gives exactly the five differences of `expected.md` |
| System | CLI and web as a user runs them (BB-01 to BB-48), Section 3 tests | Release build on three platforms, fixtures, 10,000 object database, headless Chrome | Integration green on the release candidate | Every Must case passes, NFR-04 and NFR-05 met, no open high severity defect, UAT accepted |

Unit and integration tests run in one `dotnet test` call, and integration tests are skipped without `SCHEMADIFF_TEST_SQL`,
which CI sets. The system stage and user acceptance follow on the release candidate. Test
data is never shared: each integration test creates and drops its own database (`LiveDatabase`, `IntegrationDatabase`), CI
loads the fixtures into a fresh server per run, and file tests use temporary folders. The automated suite repeats on every
pull request and push to `main` (required check `build-test`). A defect fix starts with a failing test that reproduces it,
black box cases of the changed component are repeated, and PERF-01 to PERF-03 after changes in extraction, normalization or
comparison.

### 2.2 Test Subjects

Each design component with its classes, requirements and tests:

| Component | Test subject | Requirements | Tests |
|---|---|---|---|
| CMP-01 Connections | `SqlConnectionInfo`, `SqlServerExplorer`, `RecentConnections`, secret stores | FR-01 to FR-05, NFR-01 | UNIT-01 to 04, BB-01 to 06, SEC-01, SEC-05 |
| CMP-02 Extraction | `CatalogExtractor`, `ExtractionGate`, `PermissionCheck`, `SnapshotBuilder`, `SnapshotFile` | FR-06 to FR-10, FR-41, FR-42, NFR-02, NFR-08 | UNIT-05 to 14, UNIT-89, IT-01, IT-02, IT-08, BB-07, BB-08, BB-34, BB-46 to 48, SEC-03 |
| CMP-03 Normalization, hashing | `TSqlNormalizer`, `Hash`, `PartHasher` | FR-11 to FR-13 | UNIT-15 to 19, BB-09 to 11 |
| CMP-04 Comparison | `SchemaComparer`, `ChangeCatalog`, `RenameDetector`, model | FR-13 to FR-17 | UNIT-20 to 36, IT-02, BB-12 to 15 |
| CMP-05 Scripting, execution | Generators, script builders, risk analyzer, migrations, `ScriptExecutor` | FR-18 to FR-35, NFR-09 | UNIT-37 to 68, UNIT-88, IT-03 to 07, BB-16 to 29, BB-41 to 44, SEC-04 |
| CMP-06 CLI | Jobs, commands, reports | FR-36 to FR-40, FR-43, NFR-10 | UNIT-69 to 77, UNIT-86, 87, IT-09, IT-10, BB-30 to 33, BB-35, BB-36, LOAD-01 |
| CMP-07 Web | Endpoints, `CompareService`, SSE, web views | FR-44 to FR-47, NFR-03, NFR-05, NFR-07 | UNIT-78 to 85, BB-37 to 39, SEC-02, PERF-03, LOAD-02 |
| CMP-08 AI | Not built in v1.0.0 | FR-48 to FR-51, NFR-14 | BB-40, Not run |
| Whole system | Release build, documentation | FR-55, NFR-04, NFR-06, NFR-13 | BB-45, PERF-01, 02, 04, LOAD-03, 04, UAT-01 to 03 |

CI has SQL Server 2022 only, so NFR-12 (SQL Server 2016, Azure SQL) is checked only through UNIT-08, where a failed optional
query becomes a warning. NFR-13 is covered by the two CI legs and one manual macOS run.
