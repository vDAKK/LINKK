# Task 3 Report — Scanner extensions (pure check helpers + wiring + volumétrie)

## Status: COMPLETE

---

## Pure helpers implemented

`src/App.Workers.Discovery/Assessment/AssessmentChecks.cs` created with three static helpers:

- `GeolocationField(string listTitle, string fieldTitle, string internalName, string typeAsString)`
- `UniquePermissions(string listTitle, int uniqueItemCount, int itemCount, int scanCap)`
- `CustomForm(string listTitle, bool formCustomized)`

**Signature deviation from brief:** The brief specified `GeolocationField(..., FieldType kind)` using `FieldType.Geolocation`. PnP.Core 1.15.0's `FieldType` enum does NOT contain a `Geolocation` member (SP type ID 31 is absent from the enum — confirmed via PnP.Core.xml). The parameter was changed to `string typeAsString` to accept `IField.TypeAsString` directly. The test was updated accordingly (`"Geolocation"` string literal). All other helper signatures are exactly as the brief specifies.

---

## Wiring into AssessmentService — per check

### 1. Geolocation check — WIRED
- **PnP property used:** `IField.TypeAsString` (confirmed present in PnP.Core 1.15.0 XML docs)
- **Load mechanism:** Added `f => f.TypeAsString` to the existing `Fields.QueryProperties(...)` call in `GetByIdAsync`
- **Where called:** `ScanListFields`, after the `UnsupportedFieldTypes` block, iterates every non-hidden, non-system field and calls `AssessmentChecks.GeolocationField(list.Title, f.Title, f.InternalName, f.TypeAsString)`
- **Status:** Fully wired, compiles, no extra round-trips

### 2. Item unique permissions — WIRED (with defensive fallback)
- **PnP property used:** `ISecurableObject.HasUniqueRoleAssignments` — `IListItem` implements `ISecurableObject`
- **Load mechanism:** Changed `LoadItemsByCamlQueryAsync` from the no-selector overload to the selector overload: `i => ((ISecurableObject)i).HasUniqueRoleAssignments`. This includes the property in the single CAML batch load — no per-item round-trip.
- **Where called:** `ScanListItems` (now returns `(int ItemsScanned, long ListBytes)` tuple). For each item, casts to `ISecurableObject`, reads `HasUniqueRoleAssignments` inside a `catch (ClientException)` guard in case SP returns an item for which the property wasn't loaded. After the item loop, calls `AssessmentChecks.UniquePermissions(list.Title, uniquePermCount, (int)list.ItemCount, ListViewThreshold)`.
- **Sampling note:** `list.ItemCount` is the real total; `ListViewThreshold` (5000) is the scan cap. The helper automatically notes "échantillon" in the finding detail when `itemCount > scanCap`.
- **Status:** Fully wired, compiles clean

### 3. Custom form — WIRED (Power Apps only, heuristic)
- **PnP property used:** `IList.DefaultNewFormUrl` — confirmed present in PnP.Core 1.15.0 XML docs
- **Load mechanism:** Added `l => l.DefaultNewFormUrl` to the existing `GetByIdAsync` property selector list
- **Detection logic:** A Power Apps form customization changes `DefaultNewFormUrl` from the standard relative SP path to an absolute Power Apps URL containing `"/PowerApps/"`. The `formCustomized` bool is true when the URL is non-empty and contains `/PowerApps/` (case-insensitive). This is documented as a heuristic in both the code comment and `AssessmentChecks.CustomForm`'s Detail text.
- **Limitation:** JSON column/field formatting does NOT change `DefaultNewFormUrl` — pure JSON formatting will NOT trigger this finding. Only Power Apps form customizations are detected. This limitation is noted inline in `ScanListMetadata`.
- **Status:** Wired, compiles clean. Heuristic signal, not exhaustive.

### 4. Volumétrie (`TotalBytes` / `SizeSampled`) — WIRED
- **Mechanism:** `ScanListItems` signature changed from `int` to `(int ItemsScanned, long ListBytes)`. The `listBytes` accumulator sums `File_x0020_Size` for each document library item (same `item["File_x0020_Size"]` pattern as before). In `ScanAsync`, `totalBytes += listBytes` and `sizeSampled = true` whenever `list.ItemCount > ListViewThreshold`.
- **Report:** `AssessmentReport` now always sets `TotalBytes` and `SizeSampled` from the accumulated values.
- **Status:** Fully wired, compiles clean

---

## TDD evidence

| Phase | Command | Result |
|-------|---------|--------|
| RED | `dotnet test tests/App.Workers.Discovery.Tests --filter AssessmentChecksTests` | FAIL — `AssessmentChecks` does not exist (7 compile errors) |
| GREEN | Same after creating `AssessmentChecks.cs` | PASS — 7/7 |
| Full suite | `dotnet test tests/App.Workers.Discovery.Tests` | PASS — 18/18 |
| Worker build | `dotnet build src/App.Workers.Discovery/App.Workers.Discovery.csproj -c Debug` | 0 errors |
| Solution build | `dotnet build LINKK.sln -c Debug` | 0 errors (41 pre-existing Avalonia XAML AVLN5001 warnings, not from this task) |

---

## Files changed

| File | Change |
|------|--------|
| `src/App.Workers.Discovery/Assessment/AssessmentChecks.cs` | **Created** — pure helpers |
| `src/App.Workers.Discovery/Assessment/AssessmentService.cs` | **Modified** — `using PnP.Core;` added; `GetByIdAsync` adds `DefaultNewFormUrl` + `TypeAsString`; `ScanListMetadata` wires CustomForm; `ScanListFields` wires GeolocationField; `ScanListItems` returns tuple + volumes + UniquePermissions; `ScanAsync` accumulates `totalBytes`/`sizeSampled` and sets on report |
| `tests/App.Workers.Discovery.Tests/AssessmentChecksTests.cs` | **Created** — 7 unit tests |

---

## Self-review

- `TreatWarningsAsErrors` compliance: only NU1903 NuGet security warnings appear (pre-existing, documented in `Directory.Packages.props` as unactionable upstream gap). Zero new compiler warnings.
- Decision logic stays 100% in `AssessmentChecks`; `AssessmentService` only extracts values and dispatches.
- `ScanListItems` return type change is backward-compatible within the file (only one call site in `ScanAsync`).
- Custom form detection is honestly documented as heuristic (Power Apps only via `DefaultNewFormUrl`).
- Item unique-perms detection uses a single CAML batch with the `HasUniqueRoleAssignments` selector — no per-item round-trips.
