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
