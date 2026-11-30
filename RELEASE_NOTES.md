## IvanTools 1.1.0

Export to GLB with explicit units. The unit is chosen before export and baked
into the geometry, so the file measures the same in every viewer and in tools
that ignore node transforms.

### Added

- Units dialog: Revit project units, meters, millimeters, centimeters, feet or
  inches. The last choice is remembered in `%APPDATA%\IvanTools\ExportToGlb.ini`.
- Summary lines `Units`, `1 glTF unit = ...` and `Extents`; the model size is
  printed in the chosen unit.
- `asset.extras` with `units` and `unitsPerMeter` for pipelines that read the
  file programmatically.
- Warning in the summary when the model is exported in non-meter units (glTF 2.0
  assumes meters).

### Changed

- Export to GLB: the feet-to-meters conversion is baked into every vertex and
  normal instead of a scaling matrix on the root node. Accessor bounds and world
  coordinates now carry the same unit: the model is written as 106.4 m (or
  106400 mm / 349.081 ft, depending on the choice) instead of raw feet with a
  0.3048 matrix.
- The units dialog sizes itself to the wrapped warning text, so the buttons are
  not clipped at 125 % / 150 % DPI; the unit list mirrors the project unit while
  the checkbox is on.

### Install

1. Download `IvanTools-1.1.0.zip`.
2. Extract the contents (not the wrapper folder) so that `IvanTools.addin` and the
   `IvanTools` folder are directly in `C:\ProgramData\Autodesk\Revit\Addins\2023`
   (or `%APPDATA%\Autodesk\Revit\Addins\2023`).
3. Start Revit -> Add-Ins -> External Tools.

Requires Autodesk Revit 2023. Sources and changelog: this repository.

SHA256: EB52BBE144366FFA96F74D858D2AB5A5425166D0904D8FD8CF489893D275ADB1

---

## IvanTools 1.0.0

First public release: seven commands for Autodesk Revit 2023, available in
Add-Ins > External Tools as `IvanTools.*` (no ribbon tab).

### Included

- Renumber Sheets - batch renumbering of selected sheets, "General Data" first
- Room Counter - click-to-number rooms, custom step, prefixes and leading zeros kept
- Split Wall - split a compound wall into single-layer walls, hosted elements preserved
- Adjust to Face - align shape-edited slab/roof vertices to a picked planar face
- Export to GLB - active 3D view to glTF 2.0 binary
- Hot Loader / Hot Loader Rerun - compile and run .cs scripts without restarting Revit

### Install

1. Download `IvanTools-1.0.0.zip`.
2. Extract the contents (not the wrapper folder) so that `IvanTools.addin` and the
   `IvanTools` folder are directly in `C:\ProgramData\Autodesk\Revit\Addins\2023`
   (or `%APPDATA%\Autodesk\Revit\Addins\2023`).
3. Start Revit -> Add-Ins -> External Tools.

Requires Autodesk Revit 2023. Sources and changelog: this repository.

SHA256: 8534259D494F04E06FCB731F3C2CEFA5F0D4012C5459D32DFC53DC5C7CFB9C6F
