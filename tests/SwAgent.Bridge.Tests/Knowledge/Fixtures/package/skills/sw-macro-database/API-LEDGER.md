# API ledger

A table before the first section is not a ledger table:

| Member | Purpose | Status |
|---|---|---|
| `BeforeAnySection` | Never indexed | Verified |

## ISldWorks (the application)

| Member | Purpose | Status |
|---|---|---|
| `RevisionNumber` | Version string, e.g. `"34.0.0"` | Verified, SW 2024/2025/2026 |
| `VersionHistory(path)` | Saved versions of a closed file, `11000[2018/134] \| 14000[2021/85]` | Verified, SW 2026 SP1.1 |
| `CloseDoc(title)` / `QuitDoc(title)` on an assembly with unsaved changes | Close one document without a prompt | Verified |
| `InsertRefPlane(8 \| 256, d, 0, 0, 0, 0)` | Plane at a distance, flipped | Verified, SW 2026 (34.0.0) |
| `GetTitle` | The document's title | Verified |
| `GetTitle2` | Only starts like GetTitle | Unverified |
| `GetName` | Not `Name` | Unverified |
| `CommandInProgress = True` | Suppress rebuilds during a batch | Verified, SW 2026 |

## Geometry interrogation

| Member | On | Purpose | Status |
|---|---|---|---|
| `GetPoint` | IVertex, IRefPoint | A point's coordinates, in metres | Verified |
| `Transform` → `ArrayData` | IRefPlane feature | Sixteen doubles | Verified |
| `IFace2.GetBox` | IFace2 | The face's box, metres | Verified, SW 2024 SP5 (32.5.0) |

## INote, IAnnotation and ICenterMark (drawing annotations)

| Status | Member | Purpose |
|---|---|---|
| Unverified | `GetText` | The note's text, `a \| b` |

## A heading followed by a pipe line that is not a table

| Member | Status |
not a delimiter row
| `NotInATable` | Verified |

## Constants used

Relations: `sgCOINCIDENT`, `sgTANGENT`.
