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
