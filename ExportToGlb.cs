// =============================================================================
// ExportToGlb - export the active Revit 2023 3D view to glTF 2.0 (.glb)
// =============================================================================
// Triangular geometry is collected from the active View3D (IExportContext via
// CustomExporter), together with PBR materials (color / texture / transparency /
// glossiness / metallic) and a node tree per model element. The .glb file is
// written by a minimal built-in glTF 2.0 writer - no external NuGet libraries.
//
// Environment : Autodesk Revit 2023 (.NET Framework 4.8), C# 5
//
// Implementation notes:
//   - IncludeGeometricObjects = false: face callbacks (OnFaceBegin/OnFaceEnd)
//     never arrive, but triangulation still arrives in OnPolymesh.
//     This is documented behavior and an export speed-up, not a bug.
//   - Section Box, hidden categories/elements and phases are handled by Revit:
//     exactly what is visible in the view gets exported.
//   - Units and axes: Revit works in feet with Z-up, glTF expects meters with
//     Y-up. The unit is chosen in the command dialog (project units or a fixed
//     unit) and baked into every vertex and normal while the polymesh is read:
//         p' = (k*x, k*z, -k*y),  k = feet -> selected unit
//     The node tree carries no scale or rotation: tools that ignore node
//     transforms still measure the model correctly. Determinant +1 => the
//     triangle winding order is NOT inverted.
//   - UV: V' = -V (not 1-V: otherwise tiling breaks for UV outside [0..1]).
//     The UV range is not defined in the Revit documentation, so the plugin
//     writes a debug log %TEMP%\ExportToGlb_uv.log (first 30 polymeshes) -
//     it is used to decide whether RealWorldScale is needed.
//   - An error on a single element does not cancel the export: warnings are collected.
//
// Running:
//   1) via IvanTools.HotLoader (Run Script) - put this .cs into
//      C:\ProgramData\Autodesk\Revit\Addins\2023\IvanTools\
//   2) or compile ExportToGlb.dll and add an <AddIn> entry to IvanTools.addin:
//      csc /target:library /out:ExportToGlb.dll ^
//          /reference:"%ProgramFiles%\Autodesk\Revit 2023\RevitAPI.dll" ^
//          /reference:"%ProgramFiles%\Autodesk\Revit 2023\RevitAPIUI.dll" ^
//          /reference:System.Drawing.dll ^
//          /reference:System.Windows.Forms.dll ExportToGlb.cs
//
// Credits:
//   Ivan Rodionov - idea, requirements, testing
//
// License: MIT
// =============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Visual;
using Autodesk.Revit.UI;
using WinForms = System.Windows.Forms;

namespace IvanTools
{
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class ExportToGlb : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            if (commandData == null || commandData.Application == null)
                return Result.Cancelled;

            UIApplication uiapp = commandData.Application;
            UIDocument uidoc = uiapp.ActiveUIDocument;
            if (uidoc == null)
            {
                TaskDialog.Show("IvanTools - Export to GLB",
                    "No active document.");
                return Result.Cancelled;
            }

            Document doc = uidoc.Document;
            View3D view3d = uidoc.ActiveView as View3D;
            if (view3d == null || view3d.IsTemplate)
            {
                TaskDialog.Show("IvanTools - Export to GLB",
                    "The active view is not a 3D view (or it is a view template).\n\n" +
                    "Open a 3D view (for example {3D}) and run the command again.");
                return Result.Cancelled;
            }

            // Export units: the Revit project units or a fixed unit from the dialog
            GlbUnits projectUnits = GlbUnits.FromProject(doc);
            string savedUnitId;
            bool savedUseProjectUnits = GlbSettings.LoadUseProjectUnits(out savedUnitId);
            GlbUnits units;
            using (GlbUnitsDialog unitsDialog = new GlbUnitsDialog(projectUnits, savedUseProjectUnits, savedUnitId))
            {
                if (unitsDialog.ShowDialog() != WinForms.DialogResult.OK)
                    return Result.Cancelled;

                units = unitsDialog.UseProjectUnits
                    ? projectUnits
                    : GlbUnits.FromId(unitsDialog.SelectedUnitId);
            }
            GlbSettings.Save(units.IsFromProject, units.Id);

            string fileName = Sanitize(Path.GetFileName(doc.Title + "_" + view3d.Name)) + ".glb";
            string path;
            using (System.Windows.Forms.SaveFileDialog dlg = new System.Windows.Forms.SaveFileDialog())
            {
                dlg.Title = "Export the active 3D view to GLB";
                dlg.Filter = "glTF Binary (*.glb)|*.glb";
                dlg.DefaultExt = "glb";
                dlg.AddExtension = true;
                dlg.OverwritePrompt = true;
                dlg.FileName = fileName;
                if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK)
                    return Result.Cancelled;
                path = dlg.FileName;
            }
            DateTime started = DateTime.Now;
            GlbExportContext ctx = null;
            try
            {
                ctx = new GlbExportContext(doc, view3d, units);
                using (CustomExporter exporter = new CustomExporter(doc, ctx))
                {
                    exporter.IncludeGeometricObjects = false;
                    exporter.ShouldStopOnError = false;
                    exporter.Export(view3d);
                }

                if (ctx.Scene.TriangleCount == 0)
                {
                    TaskDialog.Show("IvanTools - Export to GLB",
                        "No triangles found in the view.\n\n" +
                        "A view in Wireframe mode produces no faces: switch the view to\n" +
                        "Hidden Line, Shaded or Realistic and run the export again.\n\n" +
                        "The file was not created.");
                    return Result.Cancelled;
                }

                ctx.Scene.WriteTo(path);
                double seconds = (DateTime.Now - started).TotalSeconds;
                TaskDialog.Show("IvanTools - Export to GLB", BuildReport(path, ctx.Scene, seconds));
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                TaskDialog.Show("IvanTools - Export to GLB",
                    "Export aborted with an error:\n\n" + ex.ToString());
                return Result.Failed;
            }
        }

        private static string BuildReport(string path, GlbScene scene, double seconds)
        {
            long size = 0;
            try { size = new FileInfo(path).Length; }
            catch { size = 0; }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("File: " + path);
            sb.AppendLine("Size: " + (size / 1024.0 / 1024.0).ToString("0.00", CultureInfo.InvariantCulture) +
                " MB (" + size.ToString() + " bytes)");
            sb.AppendLine("Time: " + seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            sb.AppendLine("Units: " + scene.UnitsLabel + " (" + scene.UnitsSource + ")");
            string unitsLine = "  1 glTF unit = 1 " + scene.UnitsSymbol;
            if (Math.Abs(scene.UnitsFeetToUnit - 1.0) > 1e-9)
                unitsLine += ", 1 ft = " +
                    scene.UnitsFeetToUnit.ToString("0.######", CultureInfo.InvariantCulture) +
                    " " + scene.UnitsSymbol;
            sb.AppendLine(unitsLine);
            double sizeX, sizeY, sizeZ;
            scene.GetExtents(out sizeX, out sizeY, out sizeZ);
            sb.AppendLine("Extents X x Y x Z: " +
                sizeX.ToString("0.###", CultureInfo.InvariantCulture) + " x " +
                sizeY.ToString("0.###", CultureInfo.InvariantCulture) + " x " +
                sizeZ.ToString("0.###", CultureInfo.InvariantCulture) + " " + scene.UnitsSymbol);
            if (!string.Equals(scene.UnitsId, "meters", StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine();
                sb.AppendLine("Note: glTF assumes meters; in a spec-compliant viewer this model is " +
                    scene.UnitsPerMeter.ToString("0.###", CultureInfo.InvariantCulture) + "x larger.");
            }
            sb.AppendLine();
            sb.AppendLine("Elements: " + scene.ElementCount.ToString() +
                " (without geometry: " + scene.ElementsWithoutGeometry.ToString() + ")");
            sb.AppendLine("Meshes: " + scene.Meshes.Count.ToString());
            sb.AppendLine("Primitives: " + scene.PrimitiveCount.ToString());
            sb.AppendLine("Triangles: " + scene.TriangleCount.ToString());
            sb.AppendLine("Materials: " + scene.Materials.Count.ToString() +
                " (with texture: " + scene.MaterialsWithTexture.ToString() +
                ", flat color: " + scene.MaterialsFlatColor.ToString() + ")");
            sb.AppendLine("Embedded textures: " + scene.Images.Count.ToString() +
                " (missing: " + scene.TexturesMissing.ToString() + ")");

            if (scene.Warnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Warnings (" + scene.Warnings.Count.ToString() + "):");
                int max = scene.Warnings.Count < 10 ? scene.Warnings.Count : 10;
                for (int i = 0; i < max; i++)
                    sb.AppendLine("  - " + scene.Warnings[i]);
                if (scene.Warnings.Count > max)
                    sb.AppendLine("  ... and " + (scene.Warnings.Count - max).ToString() + " more");
            }

            return sb.ToString();
        }

        // File name / node name: no line breaks or characters that break XML/JSON
        internal static string Sanitize(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "Value";

            StringBuilder sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '\r' || c == '\n' || c == '\t' || c == ':' || c == '"' ||
                    c == '/' || c == '\\' || c == '|' || c == '*' || c == '?' ||
                    c == '<' || c == '>')
                    sb.Append('_');
                else
                    sb.Append(c);
            }

            string result = sb.ToString();
            while (result.IndexOf("__", StringComparison.Ordinal) >= 0)
                result = result.Replace("__", "_");
            return result.Trim();
        }
    }
    // =========================================================================
    // Units of the exported geometry
    // =========================================================================
    // The factor is baked into every vertex and normal (see GetVertexIndex), so
    // the file never needs a scaling node. glTF 2.0 assumes meters; the other
    // options are for pipelines that expect a different unit and are recorded in
    // the summary and in asset.extras.
    internal sealed class GlbUnits
    {
        // Order used by the units dialog
        internal static readonly string[] Ids =
        {
            "meters", "millimeters", "centimeters", "feet", "inches"
        };

        public readonly string Id;
        public readonly string Label;
        public readonly string Symbol;
        public readonly double FeetToUnit;
        public readonly bool IsFromProject;
        public readonly bool ProjectFallback;

        private GlbUnits(string id, string label, string symbol,
            double feetToUnit, bool fromProject, bool projectFallback)
        {
            Id = id;
            Label = label;
            Symbol = symbol;
            FeetToUnit = feetToUnit;
            IsFromProject = fromProject;
            ProjectFallback = projectFallback;
        }

        public double UnitsPerMeter
        {
            get { return FeetToUnit / GlbExportContext.FeetToMeters; }
        }

        public bool IsMeters
        {
            get { return string.Equals(Id, "meters", StringComparison.OrdinalIgnoreCase); }
        }

        internal static GlbUnits FromId(string id)
        {
            if (string.Equals(id, "millimeters", StringComparison.OrdinalIgnoreCase))
                return Create(UnitTypeId.Millimeters, "millimeters", "mm");
            if (string.Equals(id, "centimeters", StringComparison.OrdinalIgnoreCase))
                return Create(UnitTypeId.Centimeters, "centimeters", "cm");
            if (string.Equals(id, "feet", StringComparison.OrdinalIgnoreCase))
                return Create(UnitTypeId.Feet, "feet", "ft");
            if (string.Equals(id, "inches", StringComparison.OrdinalIgnoreCase))
                return Create(UnitTypeId.Inches, "inches", "in");
            return Create(UnitTypeId.Meters, "meters", "m");
        }
        internal static GlbUnits FromProject(Document doc)
        {
            try
            {
                Units units = doc.GetUnits();
                FormatOptions options = units.GetFormatOptions(SpecTypeId.Length);
                if (!options.UseDefault)
                {
                    ForgeTypeId unitTypeId = options.GetUnitTypeId();
                    if (unitTypeId != null && UnitUtils.IsValidUnit(SpecTypeId.Length, unitTypeId))
                    {
                        double factor = UnitUtils.ConvertFromInternalUnits(1.0, unitTypeId);
                        string id = IdFor(unitTypeId);
                        return new GlbUnits(id, LabelFor(unitTypeId, id),
                            SymbolFor(id), factor, true, false);
                    }
                }
            }
            catch
            {
                // custom or unsupported project units fall through to meters
            }

            GlbUnits fallback = FromId("meters");
            return new GlbUnits(fallback.Id, fallback.Label, fallback.Symbol,
                fallback.FeetToUnit, true, true);
        }

        internal static string LabelForId(string id)
        {
            return FromId(id).Label;
        }

        private static GlbUnits Create(ForgeTypeId unitTypeId, string id, string symbol)
        {
            double factor;
            try
            {
                factor = UnitUtils.ConvertFromInternalUnits(1.0, unitTypeId);
            }
            catch
            {
                factor = 1.0;
            }
            return new GlbUnits(id, LabelFor(unitTypeId, id), symbol, factor, false, false);
        }

        private static string LabelFor(ForgeTypeId unitTypeId, string fallback)
        {
            try
            {
                string label = LabelUtils.GetLabelForUnit(unitTypeId);
                if (!string.IsNullOrEmpty(label))
                    return label;
            }
            catch
            {
            }
            return fallback;
        }

        private static string IdFor(ForgeTypeId unitTypeId)
        {
            if (Same(unitTypeId, UnitTypeId.Millimeters)) return "millimeters";
            if (Same(unitTypeId, UnitTypeId.Centimeters)) return "centimeters";
            if (Same(unitTypeId, UnitTypeId.Feet)) return "feet";
            if (Same(unitTypeId, UnitTypeId.Inches)) return "inches";
            if (Same(unitTypeId, UnitTypeId.Meters)) return "meters";
            try
            {
                string catalog = UnitUtils.GetTypeCatalogStringForUnit(unitTypeId);
                if (!string.IsNullOrEmpty(catalog))
                    return catalog.ToLowerInvariant();
            }
            catch
            {
            }
            return "meters";
        }

        private static string SymbolFor(string id)
        {
            if (id == "meters") return "m";
            if (id == "millimeters") return "mm";
            if (id == "centimeters") return "cm";
            if (id == "feet") return "ft";
            if (id == "inches") return "in";
            return id;
        }

        private static bool Same(ForgeTypeId left, ForgeTypeId right)
        {
            try
            {
                return string.Equals(left.TypeId, right.TypeId, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }
    // =========================================================================
    // Last choice of the units dialog: %APPDATA%\IvanTools\ExportToGlb.ini
    // =========================================================================
    internal static class GlbSettings
    {
        private static string FolderPath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "IvanTools");
            }
        }

        private static string FilePath
        {
            get { return Path.Combine(FolderPath, "ExportToGlb.ini"); }
        }

        internal static bool LoadUseProjectUnits(out string unitId)
        {
            unitId = "meters";
            bool useProjectUnits = true;
            try
            {
                string path = FilePath;
                if (!File.Exists(path))
                    return useProjectUnits;

                string[] lines = File.ReadAllLines(path);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    int separator = line.IndexOf('=');
                    if (separator <= 0)
                        continue;

                    string key = line.Substring(0, separator).Trim();
                    string value = line.Substring(separator + 1).Trim();
                    if (string.Equals(key, "use_project_units", StringComparison.OrdinalIgnoreCase))
                        useProjectUnits = value != "0";
                    else if (string.Equals(key, "unit", StringComparison.OrdinalIgnoreCase) && value.Length > 0)
                        unitId = value.ToLowerInvariant();
                }
            }
            catch
            {
                // a broken settings file must not block the export
            }
            return useProjectUnits;
        }

        internal static void Save(bool useProjectUnits, string unitId)
        {
            try
            {
                Directory.CreateDirectory(FolderPath);
                File.WriteAllText(FilePath,
                    "use_project_units=" + (useProjectUnits ? "1" : "0") + Environment.NewLine +
                    "unit=" + unitId + Environment.NewLine);
            }
            catch
            {
                // saving the preference is optional
            }
        }
    }
    // =========================================================================
    // Units dialog (shown before the file dialog)
    // =========================================================================
    internal sealed class GlbUnitsDialog : WinForms.Form
    {
        private readonly GlbUnits _projectUnits;
        private readonly WinForms.CheckBox _project;
        private readonly WinForms.ComboBox _units;
        private readonly WinForms.Label _preview;
        private readonly WinForms.Label _note;
        private readonly WinForms.Button _ok;
        private readonly WinForms.Button _cancel;
        private int _manualIndex;
        private bool _updating;

        public bool UseProjectUnits
        {
            get { return _project.Checked; }
        }

        public string SelectedUnitId
        {
            get
            {
                int index = _units.SelectedIndex;
                if (index < 0 || index >= GlbUnits.Ids.Length)
                    return "meters";
                return GlbUnits.Ids[index];
            }
        }

        public GlbUnitsDialog(GlbUnits projectUnits, bool useProjectUnits, string unitId)
        {
            _projectUnits = projectUnits;

            Text = "IvanTools - Export to GLB: units";
            FormBorderStyle = WinForms.FormBorderStyle.FixedDialog;
            StartPosition = WinForms.FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            Width = 480;
            Height = 272;

            _project = new WinForms.CheckBox();
            _project.Text = "Use units from the Revit project: " + projectUnits.Label;
            _project.Left = 12;
            _project.Top = 12;
            _project.Width = 444;
            _project.Height = 24;
            _project.Checked = useProjectUnits;
            _project.CheckedChanged += OnProjectChanged;
            Controls.Add(_project);

            _units = new WinForms.ComboBox();
            _units.DropDownStyle = WinForms.ComboBoxStyle.DropDownList;
            _units.Left = 32;
            _units.Top = 44;
            _units.Width = 220;
            for (int i = 0; i < GlbUnits.Ids.Length; i++)
                _units.Items.Add(GlbUnits.LabelForId(GlbUnits.Ids[i]));
            int selected = 0;
            for (int i = 0; i < GlbUnits.Ids.Length; i++)
            {
                if (string.Equals(GlbUnits.Ids[i], unitId, StringComparison.OrdinalIgnoreCase))
                    selected = i;
            }
            _units.SelectedIndex = selected;
            _manualIndex = selected;
            _units.SelectedIndexChanged += OnUnitChanged;
            Controls.Add(_units);
            _preview = new WinForms.Label();
            _preview.AutoSize = false;
            _preview.Left = 12;
            _preview.Top = 82;
            _preview.Width = 444;
            _preview.Height = 20;
            Controls.Add(_preview);

            _note = new WinForms.Label();
            _note.AutoSize = false;
            _note.Left = 12;
            _note.Top = 108;
            _note.Width = 444;
            _note.Height = 80;
            Controls.Add(_note);

            _ok = new WinForms.Button();
            _ok.Text = "Export";
            _ok.DialogResult = WinForms.DialogResult.OK;
            _ok.Left = 296;
            _ok.Top = 196;
            _ok.Width = 76;
            _ok.Height = 28;
            Controls.Add(_ok);

            _cancel = new WinForms.Button();
            _cancel.Text = "Cancel";
            _cancel.DialogResult = WinForms.DialogResult.Cancel;
            _cancel.Left = 380;
            _cancel.Top = 196;
            _cancel.Width = 76;
            _cancel.Height = 28;
            Controls.Add(_cancel);

            AcceptButton = _ok;
            CancelButton = _cancel;

            UpdateState();
        }

        private void OnProjectChanged(object sender, EventArgs e)
        {
            UpdateState();
        }

        private void OnUnitChanged(object sender, EventArgs e)
        {
            if (_updating || _project.Checked)
                return;
            _manualIndex = _units.SelectedIndex;
            UpdateState();
        }

        private void UpdateState()
        {
            _units.Enabled = !_project.Checked;
            if (_project.Checked)
            {
                // show the project unit in the disabled list instead of the manual choice
                _updating = true;
                _units.SelectedIndex = IndexOfId(_projectUnits.Id);
                _updating = false;
            }
            else if (_units.SelectedIndex != _manualIndex)
            {
                _updating = true;
                _units.SelectedIndex = _manualIndex;
                _updating = false;
            }

            GlbUnits units = _project.Checked ? _projectUnits : GlbUnits.FromId(SelectedUnitId);

            _preview.Text = "1 glTF unit = 1 " + units.Symbol +
                ";  1 ft = " + units.FeetToUnit.ToString("0.######", CultureInfo.InvariantCulture) +
                " " + units.Symbol;

            if (units.IsMeters)
            {
                _note.Text = "glTF 2.0 assumes meters: the export matches the standard.";
            }
            else
            {
                string note = "glTF 2.0 assumes meters. In a spec-compliant viewer this model will be " +
                    units.UnitsPerMeter.ToString("0.###", CultureInfo.InvariantCulture) +
                    "x larger; the unit is recorded in asset.extras and in the summary.";
                if (_project.Checked && _projectUnits.ProjectFallback)
                    note = "Project units are custom or unsupported: meters are used." +
                        Environment.NewLine + note;
                _note.Text = note;
            }

            FitToContent();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            UpdateState();
        }

        // The warning wraps differently at 100 % / 125 % / 150 % DPI and in other
        // UI languages, so the height is measured instead of hard-coded.
        private void FitToContent()
        {
            int width = _note.Width;
            if (width <= 0)
                width = 444;

            int measured = WinForms.TextRenderer.MeasureText(_note.Text, _note.Font,
                new System.Drawing.Size(width, int.MaxValue),
                WinForms.TextFormatFlags.WordBreak).Height;
            if (measured < 20)
                measured = 20;
            _note.Height = measured;

            int top = _note.Top + measured + 12;
            _ok.Top = top;
            _cancel.Top = top;

            if (IsHandleCreated)
            {
                int frame = Height - ClientSize.Height;
                int wanted = top + _ok.Height + frame + 12;
                if (Height != wanted)
                    Height = wanted;
            }
        }

        private static int IndexOfId(string id)
        {
            for (int i = 0; i < GlbUnits.Ids.Length; i++)
            {
                if (string.Equals(GlbUnits.Ids[i], id, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }
    }
    // =========================================================================
    // IExportContext: walking the Revit scene
    // =========================================================================
    internal sealed class GlbExportContext : IExportContext
    {
        // Revit feet to meters (the glTF standard unit)
        internal const double FeetToMeters = 0.3048;

        private readonly Document _doc;
        private readonly View3D _view;
        private readonly GlbUnits _units;
        private readonly GlbScene _scene = new GlbScene();
        private readonly MaterialLibrary _materials;
        private readonly List<Transform> _transforms = new List<Transform>();
        private readonly List<Document> _docs = new List<Document>();
        private readonly List<ElementState> _elements = new List<ElementState>();
        private readonly List<GlbNode> _nodePath = new List<GlbNode>();

        private GlbMaterial _currentMaterial;
        private int _uvProbeCount;
        private bool _canceled = false;

        public GlbExportContext(Document doc, View3D view, GlbUnits units)
        {
            _doc = doc;
            _view = view;
            _units = units;
            _materials = new MaterialLibrary(_scene);
        }

        public GlbScene Scene { get { return _scene; } }

        private Transform CurrentTransform
        {
            get { return _transforms[_transforms.Count - 1]; }
        }

        private Document CurrentDoc
        {
            get { return _docs[_docs.Count - 1]; }
        }

        private GlbNode CurrentParent
        {
            get { return _nodePath[_nodePath.Count - 1]; }
        }

        // ---------------------------------------------------------------------
        // Service callbacks
        // ---------------------------------------------------------------------
        public bool Start()
        {
            _scene.Name = _view.Name;
            _transforms.Clear();
            _transforms.Add(Transform.Identity);
            _docs.Clear();
            _docs.Add(_doc);
            _elements.Clear();
            _nodePath.Clear();

            _scene.UnitsLabel = _units.Label;
            _scene.UnitsId = _units.Id;
            _scene.UnitsSymbol = _units.Symbol;
            _scene.UnitsFeetToUnit = _units.FeetToUnit;
            _scene.UnitsPerMeter = _units.UnitsPerMeter;
            _scene.UnitsSource = _units.IsFromProject
                ? (_units.ProjectFallback ? "project units are custom, meters used" : "project units")
                : "selected";

            // Root group node: geometry is already converted to the selected unit
            // and Y-up while it is read (see GetVertexIndex), so the node tree
            // carries no scale or rotation. Keeping the named group preserves the
            // hierarchy written by earlier versions.
            GlbNode basis = new GlbNode("BasisTransform");
            _scene.Roots.Add(basis);
            _nodePath.Add(basis);

            _scene.StartTime = DateTime.Now;
            UvProbe.Begin();
            return true;
        }

        public void Finish()
        {
            _scene.EndTime = DateTime.Now;
        }

        // Progress/cancel: CustomExporter has no progress callbacks; returning true
        // here aborts the export (there is no UI cancel in the current version).
        public bool IsCanceled()
        {
            return _canceled;
        }

        public RenderNodeAction OnViewBegin(ViewNode node)
        {
            return RenderNodeAction.Proceed;
        }

        public void OnViewEnd(ElementId elementId)
        {
        }

        // ---------------------------------------------------------------------
        // Elements
        // ---------------------------------------------------------------------
        public RenderNodeAction OnElementBegin(ElementId elementId)
        {
            try
            {
                ElementState state = new ElementState();
                state.Mesh = new GlbMesh(MakeElementName(elementId));
                _elements.Add(state);
                _scene.ElementCount++;
            }
            catch (Exception ex)
            {
                Warn("OnElementBegin: " + ex.Message);
            }

            return RenderNodeAction.Proceed;
        }

        public void OnElementEnd(ElementId elementId)
        {
            try
            {
                if (_elements.Count == 0)
                    return;

                ElementState state = _elements[_elements.Count - 1];
                _elements.RemoveAt(_elements.Count - 1);

                // An empty mesh (element fully outside the Section Box / no faces) is skipped
                if (!state.Mesh.HasGeometry())
                {
                    _scene.ElementsWithoutGeometry++;
                    return;
                }

                int meshIndex = _scene.AddMesh(state.Mesh);
                GlbNode node = new GlbNode(state.Mesh.Name);
                node.Mesh = meshIndex;
                CurrentParent.Children.Add(node);
            }
            catch (Exception ex)
            {
                Warn("OnElementEnd: " + ex.Message);
            }
        }

        private string MakeElementName(ElementId id)
        {
            if (id == ElementId.InvalidElementId)
                return "Default";

            string category = "NoCategory";
            string name = "Element";
            try
            {
                Element e = CurrentDoc.GetElement(id);
                if (e != null)
                {
                    if (e.Category != null && !string.IsNullOrEmpty(e.Category.Name))
                        category = e.Category.Name;
                    if (!string.IsNullOrEmpty(e.Name))
                        name = e.Name;
                }
            }
            catch
            {
                // a name is not a reason to abort the export
            }

            return ExportToGlb.Sanitize(category + "_" + name + "_" + id.ToString());
        }
        // ---------------------------------------------------------------------
        // Instances (transformations) and links
        // ---------------------------------------------------------------------
        public RenderNodeAction OnInstanceBegin(InstanceNode node)
        {
            try
            {
                // GetTransform() is declared on the base GroupNode (shared by InstanceNode and LinkNode)
                _transforms.Add(CurrentTransform.Multiply(node.GetTransform()));
            }
            catch (Exception ex)
            {
                Warn("OnInstanceBegin: " + ex.Message);
                _transforms.Add(CurrentTransform);
            }

            return RenderNodeAction.Proceed;
        }

        public void OnInstanceEnd(InstanceNode node)
        {
            PopTransform();
        }

        public RenderNodeAction OnLinkBegin(LinkNode node)
        {
            try
            {
                _transforms.Add(CurrentTransform.Multiply(node.GetTransform()));

                Document linkDoc = node.GetDocument();
                _docs.Add(linkDoc != null ? linkDoc : CurrentDoc);

                // Grouping node for the link: link elements become its children
                string linkName = "Link";
                try
                {
                    if (!string.IsNullOrEmpty(node.NodeName))
                        linkName = node.NodeName;
                    else if (linkDoc != null && !string.IsNullOrEmpty(linkDoc.Title))
                        linkName = linkDoc.Title;
                }
                catch
                {
                }

                GlbNode linkNode = new GlbNode("Link_" + ExportToGlb.Sanitize(linkName));
                CurrentParent.Children.Add(linkNode);
                _nodePath.Add(linkNode);
            }
            catch (Exception ex)
            {
                Warn("OnLinkBegin: " + ex.Message);
                _transforms.Add(CurrentTransform);
                _docs.Add(CurrentDoc);
                _nodePath.Add(CurrentParent);
            }

            return RenderNodeAction.Proceed;
        }

        public void OnLinkEnd(LinkNode node)
        {
            if (_nodePath.Count > 1)
                _nodePath.RemoveAt(_nodePath.Count - 1);
            if (_docs.Count > 1)
                _docs.RemoveAt(_docs.Count - 1);
            PopTransform();
        }

        private void PopTransform()
        {
            if (_transforms.Count > 1)
                _transforms.RemoveAt(_transforms.Count - 1);
        }

        private void Warn(string text)
        {
            if (_scene.Warnings.Count < 200)
                _scene.Warnings.Add(text);
        }
        // ---------------------------------------------------------------------
        // Faces, materials, polymeshes
        // ---------------------------------------------------------------------
        public RenderNodeAction OnFaceBegin(FaceNode node)
        {
            // With IncludeGeometricObjects = false this method is never called
            return RenderNodeAction.Proceed;
        }

        public void OnFaceEnd(FaceNode node)
        {
        }

        public void OnRPC(RPCNode node)
        {
        }

        public void OnLight(LightNode node)
        {
        }

        public void OnMaterial(MaterialNode node)
        {
            try
            {
                _currentMaterial = _materials.Get(node, CurrentDoc);
            }
            catch (Exception ex)
            {
                Warn("OnMaterial: " + ex.Message);
                _currentMaterial = _materials.DefaultMaterial;
            }
        }

        public void OnPolymesh(PolymeshTopology node)
        {
            try
            {
                BuildPolymesh(node);
            }
            catch (Exception ex)
            {
                Warn("OnPolymesh: " + ex.Message);
            }
        }

        private void BuildPolymesh(PolymeshTopology node)
        {
            if (_elements.Count == 0 || node == null)
                return;

            ElementState state = _elements[_elements.Count - 1];
            GlbMaterial material = _currentMaterial != null ? _currentMaterial : _materials.DefaultMaterial;

            int pointCount = node.NumberOfPoints;
            int facetCount = node.NumberOfFacets;
            int normalCount = node.NumberOfNormals;
            int uvCount = node.NumberOfUVs;
            if (pointCount <= 0 || facetCount <= 0)
                return;

            Transform xf = CurrentTransform;
            DistributionOfNormals normalsMode = node.DistributionOfNormals;

            GlbPrimitive prim = state.GetPrimitive(material, uvCount > 0);
            int baseIndex = prim.Positions.Count / 3;
            Dictionary<long, int> vertexMap = new Dictionary<long, int>();

            // Stage 0: measure the UV range (see PLAN.md section 8)
            if (_uvProbeCount < UvProbe.MaxPolymeshes)
            {
                UvProbe.Log(state.Mesh.Name, node, xf, material);
                _uvProbeCount++;
            }

            for (int f = 0; f < facetCount; f++)
            {
                PolymeshFacet facet = node.GetFacet(f);
                int i0 = facet.V1;
                int i1 = facet.V2;
                int i2 = facet.V3;

                XYZ p0 = xf.OfPoint(node.GetPoint(i0));
                XYZ p1 = xf.OfPoint(node.GetPoint(i1));
                XYZ p2 = xf.OfPoint(node.GetPoint(i2));

                // Degenerate triangles appear when clipped by the Section Box
                XYZ cross = (p1 - p0).CrossProduct(p2 - p0);
                if (cross.DotProduct(cross) <= 1e-12)
                    continue;

                int v0 = GetVertexIndex(prim, material, vertexMap, baseIndex, node, xf, normalsMode,
                    normalCount, uvCount, pointCount, i0, f);
                int v1 = GetVertexIndex(prim, material, vertexMap, baseIndex, node, xf, normalsMode,
                    normalCount, uvCount, pointCount, i1, f);
                int v2 = GetVertexIndex(prim, material, vertexMap, baseIndex, node, xf, normalsMode,
                    normalCount, uvCount, pointCount, i2, f);

                prim.Indices.Add(v0);
                prim.Indices.Add(v1);
                prim.Indices.Add(v2);
                _scene.TriangleCount++;
            }
        }
        // One primitive vertex per unique combination of (point, normal, UV)
        private int GetVertexIndex(
            GlbPrimitive prim,
            GlbMaterial material,
            Dictionary<long, int> vertexMap,
            int baseIndex,
            PolymeshTopology node,
            Transform xf,
            DistributionOfNormals normalsMode,
            int normalCount,
            int uvCount,
            int pointCount,
            int pointIndex,
            int facetIndex)
        {
            int normalIndex;
            switch (normalsMode)
            {
                case DistributionOfNormals.OnePerFace:
                    normalIndex = 0;
                    break;
                case DistributionOfNormals.OnEachFacet:
                    normalIndex = facetIndex;
                    break;
                default:
                    normalIndex = pointIndex;
                    break;
            }
            if (normalCount <= 0)
                normalIndex = -1;
            else if (normalIndex >= normalCount)
                normalIndex = 0;

            int uvIndex = -1;
            if (uvCount > 0)
            {
                if (uvCount == pointCount) uvIndex = pointIndex;
                else if (uvCount == 1) uvIndex = 0;
                else uvIndex = pointIndex < uvCount ? pointIndex : 0;
            }

            long key = ((long)((normalIndex + 1) & 0x1FFFFF) << 42)
                     | ((long)((uvIndex + 1) & 0x1FFFFF) << 21)
                     | (long)((uint)pointIndex & 0x1FFFFF);
            int existing;
            if (vertexMap.TryGetValue(key, out existing))
                return existing;

            // Revit gives feet with Z-up; the export uses the selected unit with
            // Y-up. The conversion is baked per vertex, so the accessor data, its
            // min/max bounds and the world result are all in the same unit; no
            // node transform is needed for scale or orientation.
            double s = _units.FeetToUnit;
            XYZ p = xf.OfPoint(node.GetPoint(pointIndex));
            prim.Positions.Add((float)(s * p.X));
            prim.Positions.Add((float)(s * p.Z));
            prim.Positions.Add((float)(-s * p.Y));

            if (normalIndex >= 0)
            {
                XYZ n = xf.OfVector(node.GetNormal(normalIndex)).Normalize();
                prim.Normals.Add((float)n.X);
                prim.Normals.Add((float)n.Z);
                prim.Normals.Add((float)(-n.Y));
            }
            else
            {
                prim.Normals.Add(0f);
                prim.Normals.Add(0f);
                prim.Normals.Add(1f);
            }

            if (prim.HasUv)
            {
                UV uv = node.GetUV(uvIndex);
                // Revit returns UV in feet: divide by the real tile size (RealWorldScale),
                // apply the repeat, and invert V (glTF texture origin is at the top).
                prim.Uvs.Add((float)(uv.U * material.UvMulU));
                prim.Uvs.Add((float)(-uv.V * material.UvMulV));
            }

            int index = baseIndex + vertexMap.Count;
            vertexMap[key] = index;
            return index;
        }
    }

    // Mesh assembly state of the current element (one primitive per material)
    internal sealed class ElementState
    {
        public GlbMesh Mesh;

        public GlbPrimitive GetPrimitive(GlbMaterial material, bool hasUv)
        {
            for (int i = 0; i < Mesh.Primitives.Count; i++)
            {
                GlbPrimitive p = Mesh.Primitives[i];
                if (object.ReferenceEquals(p.Material, material) && p.HasUv == hasUv)
                    return p;
            }

            GlbPrimitive prim = new GlbPrimitive();
            prim.Material = material;
            prim.HasUv = hasUv;
            Mesh.Primitives.Add(prim);
            return prim;
        }
    }
    // =========================================================================
    // Materials: color, texture, transparency, glossiness, metallic
    // =========================================================================
    internal sealed class MaterialLibrary
    {
        // Revit asset keys: values are verified in practice (see PLAN.md section 7.2),
        // so known variants are enumerated instead of relying on a single one.
        private static readonly string[] DiffuseKeys =
        {
            "generic_diffuse", "wallpaint_color", "masonrycmu_color", "metal_color",
            "wood_color", "plasticvinyl_color", "ceramic_color", "stone_color",
            "concrete_color", "glazing_transmittance_color"
        };

        private static readonly string[] BitmapKeys =
        {
            "unifiedbitmap_Bitmap", "unifiedbitmap_bitmap", "bitmap"
        };

        // Revit color is sRGB, while the glTF baseColorFactor is linear.
        // Without conversion the model looks lighter and washed out (paler/bluer).
        private const bool ConvertSrgbToLinear = true;

        // Texture scale/repeat keys in the UnifiedBitmap asset
        private const string KeyScaleU = "texture_RealWorldScaleX";
        private const string KeyScaleV = "texture_RealWorldScaleY";
        private const string KeyRepeatU = "texture_URepeat";
        private const string KeyRepeatV = "texture_VRepeat";

        private readonly GlbScene _scene;
        private readonly Dictionary<string, GlbMaterial> _cache = new Dictionary<string, GlbMaterial>();
        private readonly Dictionary<string, int> _imageCache = new Dictionary<string, int>();
        private readonly Dictionary<string, string> _pathCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, bool> _missing = new Dictionary<string, bool>();
        private readonly GlbMaterial _defaultMaterial;
        private Dictionary<string, string> _textureIndexByName;
        private static string _texturesRoot;

        public MaterialLibrary(GlbScene scene)
        {
            _scene = scene;
            _defaultMaterial = new GlbMaterial();
            _defaultMaterial.Name = "Default";
            _defaultMaterial.R = SrgbToLinear(0.72f);
            _defaultMaterial.G = SrgbToLinear(0.72f);
            _defaultMaterial.B = SrgbToLinear(0.72f);
            _defaultMaterial.A = 1f;
            _defaultMaterial.Roughness = 0.6f;
            _defaultMaterial.Metallic = 0f;
            _defaultMaterial.DoubleSided = true;
            _defaultMaterial.ImageIndex = -1;
            _scene.Materials.Add(_defaultMaterial);
            MaterialProbe.Begin();
        }

        public GlbMaterial DefaultMaterial
        {
            get { return _defaultMaterial; }
        }

        public GlbMaterial Get(MaterialNode node, Document doc)
        {
            if (node == null)
                return _defaultMaterial;

            double transparency = node.Transparency;
            if (transparency < 0) transparency = 0;
            if (transparency > 1) transparency = 1;
            float alpha = (float)(1.0 - transparency);
            if (alpha < 0.02f) alpha = 0.02f;

            Color nodeColor = null;
            try { nodeColor = node.Color; }
            catch { nodeColor = null; }

            bool isDefault = node.MaterialId == ElementId.InvalidElementId;
            string alphaKey = alpha.ToString("0.###", CultureInfo.InvariantCulture);

            // Color is part of the cache key: one material may be overridden in the view
            // with different colors on different elements (filters / V/G overrides).
            string colorKey = nodeColor == null
                ? "nc"
                : nodeColor.Red.ToString(CultureInfo.InvariantCulture) + "_" +
                  nodeColor.Green.ToString(CultureInfo.InvariantCulture) + "_" +
                  nodeColor.Blue.ToString(CultureInfo.InvariantCulture);

            string key = (isDefault
                ? "default"
                : (doc != null ? doc.GetHashCode().ToString(CultureInfo.InvariantCulture) : "0") +
                  ":" + node.MaterialId.ToString()) + ":" + alphaKey + ":" + colorKey;

            GlbMaterial cached;
            if (_cache.TryGetValue(key, out cached))
                return cached;

            GlbMaterial material = Build(node, doc, nodeColor, transparency, alpha);
            _cache[key] = material;
            return material;
        }

        private GlbMaterial Build(MaterialNode node, Document doc, Color nodeColor, double transparency, float alpha)
        {
            GlbMaterial m = new GlbMaterial();
            m.A = alpha;
            m.Blend = alpha < 0.999f;
            m.DoubleSided = true;
            m.Metallic = 0f;
            m.Roughness = 0.5f;
            m.ImageIndex = -1;

            // ---- Color selection rule ------------------------------------------------
            // Revit (Material.UseRenderAppearanceForShading):
            //   true  -> the shaded view is built from the render appearance (texture);
            //   false -> from the material color and transparency, the texture is NOT used.
            // Taking the texture always makes "bright red concrete" with finishing turned off
            // turn gray (a regression noticed on a staircase).
            Material element = null;
            try
            {
                if (doc != null && node.MaterialId != ElementId.InvalidElementId)
                    element = doc.GetElement(node.MaterialId) as Material;
            }
            catch
            {
                element = null;
            }

            bool useAppearance = true;
            Color materialColor = null;
            bool colorOverridden = false;
            if (element != null)
            {
                try { useAppearance = element.UseRenderAppearanceForShading; }
                catch { useAppearance = true; }
                try { materialColor = element.Color; }
                catch { materialColor = null; }
                try
                {
                    colorOverridden = materialColor != null && nodeColor != null &&
                                      !SameColor(materialColor, nodeColor);
                }
                catch
                {
                    colorOverridden = false;
                }
            }

            Color flatColor = nodeColor != null ? nodeColor : materialColor;
            if (flatColor != null)
            {
                m.R = ConvertColor(flatColor.Red / 255f);
                m.G = ConvertColor(flatColor.Green / 255f);
                m.B = ConvertColor(flatColor.Blue / 255f);
            }
            else
            {
                m.R = SrgbToLinear(0.72f);
                m.G = SrgbToLinear(0.72f);
                m.B = SrgbToLinear(0.72f);
            }
            string title = null;
            Asset asset = null;
            try
            {
                asset = node.HasOverriddenAppearance ? node.GetAppearanceOverride() : node.GetAppearance();
            }
            catch
            {
                asset = null;
            }

            TextureInfo info = null;
            if (asset != null)
            {
                try { title = asset.Title; }
                catch { title = null; }

                // Glossiness -> roughness (documented range 0..1)
                try
                {
                    AssetPropertyDouble glossiness = asset.FindByName("generic_glossiness") as AssetPropertyDouble;
                    if (glossiness != null && glossiness.Value >= 0 && glossiness.Value <= 1)
                        m.Roughness = (float)(1.0 - glossiness.Value);
                }
                catch
                {
                }

                // Metallic: the metal_color channel or the generic_is_metal flag
                try
                {
                    if (asset.FindByName("metal_color") != null)
                    {
                        m.Metallic = 0.9f;
                    }
                    else
                    {
                        AssetPropertyInteger isMetal = asset.FindByName("generic_is_metal") as AssetPropertyInteger;
                        if (isMetal != null && isMetal.Value != 0)
                            m.Metallic = 0.9f;
                    }
                }
                catch
                {
                }

                // Texture - only if the view is built from finishing (see the rule above)
                if (useAppearance)
                {
                    try
                    {
                        info = TryApplyTexture(asset, m);
                    }
                    catch
                    {
                        info = null;
                    }
                }
            }

            if (m.Roughness < 0.02f) m.Roughness = 0.02f;
            if (m.Roughness > 1f) m.Roughness = 1f;

            string id = node.MaterialId == ElementId.InvalidElementId
                ? "Default"
                : node.MaterialId.ToString();
            string baseName = string.IsNullOrEmpty(title) ? "Material" : title;
            m.Name = ExportToGlb.Sanitize(baseName + "_" + id);

            bool hasTexture = info != null && info.Found && m.ImageIndex >= 0;
            if (hasTexture) _scene.MaterialsWithTexture++;
            else _scene.MaterialsFlatColor++;

            MaterialProbe.Log(id + ";" + m.Name + ";" +
                FormatColor(materialColor) + ";" + FormatColor(nodeColor) + ";" +
                useAppearance.ToString() + ";" + colorOverridden.ToString() + ";" +
                transparency.ToString("0.###", CultureInfo.InvariantCulture) + ";" +
                node.HasOverriddenAppearance.ToString() + ";" + (asset != null).ToString() + ";" +
                (info == null ? "-" : info.DiffuseKey) + ";" +
                (info == null ? 0 : info.Candidates).ToString(CultureInfo.InvariantCulture) + ";" +
                hasTexture.ToString() + ";" +
                (!useAppearance ? "appearance-off" : (hasTexture ? "texture" : "color")) + ";" +
                m.R.ToString("0.###", CultureInfo.InvariantCulture) + "," +
                m.G.ToString("0.###", CultureInfo.InvariantCulture) + "," +
                m.B.ToString("0.###", CultureInfo.InvariantCulture));

            _scene.Materials.Add(m);
            return m;
        }
        // Texture plus its real scale/repeat and tint from the UnifiedBitmap asset
        private TextureInfo TryApplyTexture(Asset rootAsset, GlbMaterial m)
        {
            TextureInfo info = new TextureInfo();
            info.DiffuseKey = "-";

            for (int i = 0; i < DiffuseKeys.Length; i++)
            {
                AssetProperty prop = null;
                try { prop = rootAsset.FindByName(DiffuseKeys[i]); }
                catch { prop = null; }
                if (prop == null)
                    continue;

                Asset connected = null;
                try { connected = prop.GetSingleConnectedAsset(); }
                catch { connected = null; }
                if (connected == null)
                    continue;

                List<string> candidates = GetBitmapPaths(connected);
                if (candidates.Count == 0)
                    continue;

                info.DiffuseKey = DiffuseKeys[i];
                info.Candidates = candidates.Count;

                int imageIndex = GetImageIndex(candidates);
                if (imageIndex < 0)
                    continue;

                m.ImageIndex = imageIndex;
                info.Found = true;

                // Texture tint: in Revit the color is multiplied by the image;
                // without this "red concrete" turns gray.
                info.TintEnabled = ReadBool(connected, "common_tint_toggle", false) ||
                                   ReadBool(rootAsset, "common_tint_toggle", false);
                if (info.TintEnabled)
                {
                    info.Tint = ReadColor(connected, "common_tint_color");
                    if (info.Tint == null)
                        info.Tint = ReadColor(rootAsset, "common_tint_color");
                }

                if (info.Tint != null)
                {
                    m.R = ConvertColor(info.Tint.Red / 255f);
                    m.G = ConvertColor(info.Tint.Green / 255f);
                    m.B = ConvertColor(info.Tint.Blue / 255f);
                }
                else
                {
                    m.R = 1f;
                    m.G = 1f;
                    m.B = 1f;
                }

                // Revit returns UV in feet, so the tile is RealWorldScale (feet)
                float scaleU = ReadDistance(connected, KeyScaleU, 1f);
                float scaleV = ReadDistance(connected, KeyScaleV, 1f);
                float repeatU = ReadNumber(connected, KeyRepeatU, 1f);
                float repeatV = ReadNumber(connected, KeyRepeatV, 1f);
                m.UvMulU = repeatU / scaleU;
                m.UvMulV = repeatV / scaleV;
                return info;
            }

            return info;
        }

        // In AssetPropertyString Revit stores several path variants separated by '|'
        private static List<string> GetBitmapPaths(Asset asset)
        {
            List<string> result = new List<string>();
            for (int i = 0; i < BitmapKeys.Length; i++)
            {
                AssetPropertyString text = null;
                try { text = asset.FindByName(BitmapKeys[i]) as AssetPropertyString; }
                catch { text = null; }
                if (text == null || string.IsNullOrEmpty(text.Value))
                    continue;

                string[] parts = text.Value.Split('|');
                for (int p = 0; p < parts.Length; p++)
                {
                    string candidate = NormalizePathCandidate(parts[p]);
                    if (!string.IsNullOrEmpty(candidate) && !result.Contains(candidate))
                        result.Add(candidate);
                }
            }
            return result;
        }

        // Mixed slashes ("Textures\/1/Mats/..."), double separators, extra spaces
        private static string NormalizePathCandidate(string value)
        {
            if (string.IsNullOrEmpty(value))
                return null;

            string path = value.Trim().Replace('/', '\\');
            while (path.IndexOf("\\\\", StringComparison.Ordinal) >= 0)
                path = path.Replace("\\\\", "\\");
            path = path.Replace("\\/", "\\").Replace("/\\", "\\");
            path = path.Trim('\\');
            return path.Length == 0 ? null : path;
        }

        private static float ReadDistance(Asset asset, string key, float fallback)
        {
            try
            {
                AssetPropertyDistance distance = asset.FindByName(key) as AssetPropertyDistance;
                if (distance != null && distance.Value > 0)
                    return (float)distance.Value;
            }
            catch
            {
            }

            return ReadNumber(asset, key, fallback);
        }

        private static float ReadNumber(Asset asset, string key, float fallback)
        {
            try
            {
                AssetPropertyInteger integer = asset.FindByName(key) as AssetPropertyInteger;
                if (integer != null && integer.Value > 0)
                    return integer.Value;
            }
            catch
            {
            }

            try
            {
                AssetPropertyDouble number = asset.FindByName(key) as AssetPropertyDouble;
                if (number != null && number.Value > 0)
                    return (float)number.Value;
            }
            catch
            {
            }

            return fallback;
        }

        private static bool ReadBool(Asset asset, string key, bool fallback)
        {
            try
            {
                AssetPropertyBoolean flag = asset.FindByName(key) as AssetPropertyBoolean;
                if (flag != null)
                    return flag.Value;
            }
            catch
            {
            }

            return fallback;
        }

        // common_tint_color - AssetPropertyDoubleArray4d (RGBA)
        private static Color ReadColor(Asset asset, string key)
        {
            try
            {
                AssetPropertyDoubleArray4d array = asset.FindByName(key) as AssetPropertyDoubleArray4d;
                if (array != null)
                    return array.GetValueAsColor();
            }
            catch
            {
            }

            return null;
        }

        private static bool SameColor(Color a, Color b)
        {
            return a.Red == b.Red && a.Green == b.Green && a.Blue == b.Blue;
        }

        private static string FormatColor(Color color)
        {
            if (color == null)
                return "-";
            return color.Red.ToString(CultureInfo.InvariantCulture) + "," +
                   color.Green.ToString(CultureInfo.InvariantCulture) + "," +
                   color.Blue.ToString(CultureInfo.InvariantCulture);
        }

        private static float ConvertColor(float sRGB)
        {
            return ConvertSrgbToLinear ? SrgbToLinear(sRGB) : sRGB;
        }

        private static float SrgbToLinear(float value)
        {
            if (value <= 0f) return 0f;
            if (value >= 1f) return 1f;
            return value <= 0.04045f
                ? value / 12.92f
                : (float)Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        private int GetImageIndex(List<string> candidates)
        {
            if (candidates == null || candidates.Count == 0)
                return -1;

            string path = null;
            for (int i = 0; i < candidates.Count && path == null; i++)
                path = ResolveImagePath(candidates[i]);

            if (path == null)
            {
                ReportMissingTexture(string.Join(" | ", candidates.ToArray()));
                return -1;
            }

            int cachedIndex;
            if (_imageCache.TryGetValue(path, out cachedIndex))
                return cachedIndex;

            byte[] data;
            string mimeType;
            if (!TryLoadImage(path, out data, out mimeType))
            {
                ReportMissingTexture(string.Join(" | ", candidates.ToArray()));
                return -1;
            }

            GlbImage image = new GlbImage();
            image.Data = data;
            image.MimeType = mimeType;

            int index = _scene.Images.Count;
            _scene.Images.Add(image);
            _imageCache[path] = index;
            return index;
        }

        // An absolute path is accepted as is; otherwise a file with the same name is
        // searched for in the Autodesk texture library (%ProgramFiles(x86)%\Common Files\Autodesk Shared\...)
        private string ResolveImagePath(string candidate)
        {
            if (string.IsNullOrEmpty(candidate))
                return null;

            string cached;
            if (_pathCache.TryGetValue(candidate, out cached))
                return cached.Length == 0 ? null : cached;

            string resolved = ResolveImagePathCore(candidate);
            _pathCache[candidate] = resolved == null ? string.Empty : resolved;
            return resolved;
        }

        private string ResolveImagePathCore(string candidate)
        {
            string path = NormalizePathCandidate(candidate);
            if (string.IsNullOrEmpty(path))
                return null;

            try
            {
                if (Path.IsPathRooted(path) && File.Exists(path))
                    return path;
            }
            catch
            {
            }

            string fileName = null;
            try { fileName = Path.GetFileName(path); }
            catch { fileName = null; }

            if (!string.IsNullOrEmpty(fileName))
            {
                string indexedPath;
                if (TextureIndexByName.TryGetValue(fileName, out indexedPath))
                    return indexedPath;
            }

            try
            {
                if (File.Exists(path))
                    return Path.GetFullPath(path);
            }
            catch
            {
            }

            return null;
        }

        // A single texture library scan per export: lookup by file name without touching the disk for each material
        private Dictionary<string, string> TextureIndexByName
        {
            get
            {
                if (_textureIndexByName == null)
                {
                    _textureIndexByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    string root = TexturesRoot;
                    if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
                    {
                        try
                        {
                            string[] files = Directory.GetFiles(root, "*.jpg", SearchOption.AllDirectories);
                            AddToTextureIndex(files);
                            files = Directory.GetFiles(root, "*.jpeg", SearchOption.AllDirectories);
                            AddToTextureIndex(files);
                            files = Directory.GetFiles(root, "*.png", SearchOption.AllDirectories);
                            AddToTextureIndex(files);
                            files = Directory.GetFiles(root, "*.bmp", SearchOption.AllDirectories);
                            AddToTextureIndex(files);
                            files = Directory.GetFiles(root, "*.tif", SearchOption.AllDirectories);
                            AddToTextureIndex(files);
                        }
                        catch
                        {
                        }
                    }
                }
                return _textureIndexByName;
            }
        }

        private void AddToTextureIndex(string[] files)
        {
            for (int i = 0; i < files.Length; i++)
            {
                string name = Path.GetFileName(files[i]);
                if (!string.IsNullOrEmpty(name) && !_textureIndexByName.ContainsKey(name))
                    _textureIndexByName[name] = files[i];
            }
        }

        private static string TexturesRoot
        {
            get
            {
                if (_texturesRoot == null)
                {
                    string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86);
                    if (string.IsNullOrEmpty(common))
                        common = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
                    _texturesRoot = Path.Combine(common, "Autodesk Shared\\Materials\\Textures");
                }
                return _texturesRoot;
            }
        }

        // glTF 2.0 supports PNG and JPEG only: everything else is converted to PNG
        private static bool TryLoadImage(string path, out byte[] data, out string mimeType)
        {
            data = null;
            mimeType = null;

            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension == ".png")
            {
                data = File.ReadAllBytes(path);
                mimeType = "image/png";
                return data.Length > 0;
            }
            if (extension == ".jpg" || extension == ".jpeg")
            {
                data = File.ReadAllBytes(path);
                mimeType = "image/jpeg";
                return data.Length > 0;
            }

            byte[] raw = File.ReadAllBytes(path);
            using (MemoryStream input = new MemoryStream(raw))
            using (System.Drawing.Image image = System.Drawing.Image.FromStream(input))
            using (MemoryStream output = new MemoryStream())
            {
                image.Save(output, System.Drawing.Imaging.ImageFormat.Png);
                data = output.ToArray();
                mimeType = "image/png";
            }

            return data.Length > 0;
        }

        private void ReportMissingTexture(string rawPath)
        {
            if (_missing.ContainsKey(rawPath))
                return;
            _missing[rawPath] = true;
            _scene.TexturesMissing++;
            if (_scene.Warnings.Count < 200)
                _scene.Warnings.Add("Texture not found: " + rawPath);
        }
    }

    // =========================================================================
    // Scene data (separate classes instead of tuples: C# 5)
    // =========================================================================
    internal sealed class GlbScene
    {
        public string Name = "";

        // Export unit (asset.extras) and the values used by the summary
        public string UnitsLabel = "Meters";
        public string UnitsId = "meters";
        public string UnitsSymbol = "m";
        public string UnitsSource = "glTF standard";
        public double UnitsFeetToUnit = 1.0;
        public double UnitsPerMeter = 1.0;
        public readonly List<GlbNode> Roots = new List<GlbNode>();
        public readonly List<GlbMesh> Meshes = new List<GlbMesh>();
        public readonly List<GlbMaterial> Materials = new List<GlbMaterial>();
        public readonly List<GlbImage> Images = new List<GlbImage>();
        public readonly List<string> Warnings = new List<string>();

        public int ElementCount;
        public int ElementsWithoutGeometry;
        public int TriangleCount;
        public int TexturesMissing;
        public int MaterialsWithTexture;
        public int MaterialsFlatColor;
        public DateTime StartTime;
        public DateTime EndTime;

        public int PrimitiveCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < Meshes.Count; i++)
                    count += Meshes[i].Primitives.Count;
                return count;
            }
        }

        public int AddMesh(GlbMesh mesh)
        {
            Meshes.Add(mesh);
            return Meshes.Count - 1;
        }

        // Bounding box of the written geometry (already in the export unit and Y-up).
        // Used by the summary so the exported size can be verified against Revit.
        public void GetExtents(out double sizeX, out double sizeY, out double sizeZ)
        {
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;

            for (int m = 0; m < Meshes.Count; m++)
            {
                GlbMesh mesh = Meshes[m];
                for (int p = 0; p < mesh.Primitives.Count; p++)
                {
                    List<float> positions = mesh.Primitives[p].Positions;
                    for (int i = 0; i + 2 < positions.Count; i += 3)
                    {
                        double x = positions[i];
                        double y = positions[i + 1];
                        double z = positions[i + 2];
                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (z < minZ) minZ = z;
                        if (x > maxX) maxX = x;
                        if (y > maxY) maxY = y;
                        if (z > maxZ) maxZ = z;
                    }
                }
            }

            if (minX > maxX)
            {
                sizeX = 0;
                sizeY = 0;
                sizeZ = 0;
                return;
            }

            sizeX = maxX - minX;
            sizeY = maxY - minY;
            sizeZ = maxZ - minZ;
        }

        public void WriteTo(string path)
        {
            GlbWriter writer = new GlbWriter(this);
            writer.Save(path);
        }
    }
    internal sealed class GlbNode
    {
        public string Name;
        public int Mesh = -1;
        public readonly List<GlbNode> Children = new List<GlbNode>();

        public GlbNode(string name)
        {
            Name = name;
        }
    }

    internal sealed class GlbMesh
    {
        public string Name;
        public readonly List<GlbPrimitive> Primitives = new List<GlbPrimitive>();

        public GlbMesh(string name)
        {
            Name = name;
        }

        public bool HasGeometry()
        {
            for (int i = 0; i < Primitives.Count; i++)
            {
                if (Primitives[i].Indices.Count > 0)
                    return true;
            }
            return false;
        }
    }

    internal sealed class GlbPrimitive
    {
        public GlbMaterial Material;
        public bool HasUv;
        public readonly List<float> Positions = new List<float>();
        public readonly List<float> Normals = new List<float>();
        public readonly List<float> Uvs = new List<float>();
        public readonly List<int> Indices = new List<int>();
    }

    internal sealed class GlbMaterial
    {
        public string Name = "Material";
        public float R = 0.72f;
        public float G = 0.72f;
        public float B = 0.72f;
        public float A = 1f;
        public float Metallic;
        public float Roughness = 0.5f;
        public bool DoubleSided = true;
        public bool Blend;
        public int ImageIndex = -1;

        // UV multipliers: repeat / RealWorldScale (Revit returns UV in feet)
        public float UvMulU = 1f;
        public float UvMulV = 1f;
    }

    internal sealed class GlbImage
    {
        public byte[] Data;
        public string MimeType = "image/png";
    }

    // Result of the texture search for a material (color rule + diagnostics)
    internal sealed class TextureInfo
    {
        public string DiffuseKey = "-";
        public int Candidates;
        public bool Found;
        public bool TintEnabled;
        public Color Tint;
    }

    // Material diagnostics: %TEMP%\ExportToGlb_materials.log
    internal static class MaterialProbe
    {
        private static string _path;

        internal static void Begin()
        {
            try
            {
                _path = Path.Combine(Path.GetTempPath(), "ExportToGlb_materials.log");
                File.WriteAllText(_path,
                    "ExportToGlb: materials (id; name; Material.Color; node.Color; UseRenderAppearance; " +
                    "colorOverridden; transparency; HasOverriddenAppearance; asset; diffuseKey; candidates; " +
                    "texture; decision; linearRGB)" + Environment.NewLine);
            }
            catch
            {
                _path = null;
            }
        }

        internal static void Log(string line)
        {
            if (_path == null)
                return;
            try
            {
                File.AppendAllText(_path, line + Environment.NewLine);
            }
            catch
            {
                _path = null;
            }
        }
    }

    // =========================================================================
    // Stage 0: UV measurement (PLAN.md section 8). Log: %TEMP%\ExportToGlb_uv.log
    // =========================================================================
    internal static class UvProbe
    {
        internal const int MaxPolymeshes = 30;
        private static string _path;
        private static int _written;

        internal static void Begin()
        {
            _written = 0;
            try
            {
                _path = Path.Combine(Path.GetTempPath(), "ExportToGlb_uv.log");
                File.WriteAllText(_path,
                    "ExportToGlb: UV measurement (element; points; UV; minU; maxU; minV; maxV; polymesh extent, feet; UvMulU; UvMulV)" +
                    Environment.NewLine);
            }
            catch
            {
                _path = null;
            }
        }

        internal static void Log(string elementName, PolymeshTopology node, Transform xf, GlbMaterial material)
        {
            if (_path == null || _written >= MaxPolymeshes)
                return;

            try
            {
                double minU = double.MaxValue, maxU = double.MinValue;
                double minV = double.MaxValue, maxV = double.MinValue;
                int uvCount = node.NumberOfUVs;
                for (int i = 0; i < uvCount; i++)
                {
                    UV uv = node.GetUV(i);
                    if (uv.U < minU) minU = uv.U;
                    if (uv.U > maxU) maxU = uv.U;
                    if (uv.V < minV) minV = uv.V;
                    if (uv.V > maxV) maxV = uv.V;
                }

                // Polymesh extent: shows whether UV grow together with the face size
                XYZ min = new XYZ(double.MaxValue, double.MaxValue, double.MaxValue);
                XYZ max = new XYZ(double.MinValue, double.MinValue, double.MinValue);
                for (int i = 0; i < node.NumberOfPoints; i++)
                {
                    XYZ p = xf.OfPoint(node.GetPoint(i));
                    min = new XYZ(Math.Min(min.X, p.X), Math.Min(min.Y, p.Y), Math.Min(min.Z, p.Z));
                    max = new XYZ(Math.Max(max.X, p.X), Math.Max(max.Y, p.Y), Math.Max(max.Z, p.Z));
                }
                double size = (max - min).GetLength();

                string line = string.Format(CultureInfo.InvariantCulture,
                    "{0};{1};{2};{3:0.####};{4:0.####};{5:0.####};{6:0.####};{7:0.###};{8:0.####};{9:0.####}",
                    elementName, node.NumberOfPoints, uvCount,
                    uvCount > 0 ? minU : 0, uvCount > 0 ? maxU : 0,
                    uvCount > 0 ? minV : 0, uvCount > 0 ? maxV : 0, size,
                    material != null ? material.UvMulU : 1f,
                    material != null ? material.UvMulV : 1f);

                File.AppendAllText(_path, line + Environment.NewLine);
                _written++;
            }
            catch
            {
                // logging must not break the export
            }
        }
    }
    // =========================================================================
    // GLB writing (glTF 2.0, binary): container + JSON + BIN
    // =========================================================================
    internal sealed class GlbWriter
    {
        private readonly GlbScene _scene;
        private readonly MemoryStream _bin = new MemoryStream();
        private readonly List<string> _bufferViews = new List<string>();
        private readonly List<string> _accessors = new List<string>();
        private readonly List<string> _meshesJson = new List<string>();

        public GlbWriter(GlbScene scene)
        {
            _scene = scene;
        }

        public void Save(string path)
        {
            _bin.SetLength(0);
            _bufferViews.Clear();
            _accessors.Clear();
            _meshesJson.Clear();

            BuildMeshes();
            BuildImages();

            string json = BuildJson();
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            int jsonLength = jsonBytes.Length;
            int jsonPadded = (jsonLength + 3) & ~3;

            byte[] binary = _bin.ToArray();
            int binaryPadded = (binary.Length + 3) & ~3;
            int total = 12 + 8 + jsonPadded + (binary.Length > 0 ? 8 + binaryPadded : 0);

            using (FileStream stream = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (BinaryWriter writer = new BinaryWriter(stream))
            {
                writer.Write(0x46546C67u);          // "glTF"
                writer.Write(2u);                   // container version
                writer.Write((uint)total);

                writer.Write((uint)jsonPadded);
                writer.Write(0x4E4F534Au);          // "JSON"
                writer.Write(jsonBytes);
                for (int i = jsonLength; i < jsonPadded; i++)   // pad with spaces
                    writer.Write((byte)0x20);

                if (binary.Length > 0)
                {
                    writer.Write((uint)binaryPadded);
                    writer.Write(0x004E4942u);      // "BIN\0"
                    writer.Write(binary);
                    for (int i = binary.Length; i < binaryPadded; i++)   // pad with zeros
                        writer.Write((byte)0);
                }

                writer.Flush();
            }
        }

        private void BuildMeshes()
        {
            for (int mi = 0; mi < _scene.Meshes.Count; mi++)
            {
                GlbMesh mesh = _scene.Meshes[mi];
                StringBuilder primitives = new StringBuilder();

                for (int pi = 0; pi < mesh.Primitives.Count; pi++)
                {
                    GlbPrimitive prim = mesh.Primitives[pi];
                    if (prim.Indices.Count == 0 || prim.Positions.Count == 0)
                        continue;

                    int positionAccessor = WriteFloatAccessor(prim.Positions, 3, true);
                    int normalAccessor = WriteFloatAccessor(prim.Normals, 3, false);
                    int uvAccessor = prim.HasUv && prim.Uvs.Count > 0
                        ? WriteFloatAccessor(prim.Uvs, 2, false)
                        : -1;
                    int indexAccessor = WriteIndexAccessor(prim.Indices);

                    if (primitives.Length > 0)
                        primitives.Append(',');
                    primitives.Append("{\"attributes\":{\"POSITION\":").Append(positionAccessor);
                    primitives.Append(",\"NORMAL\":").Append(normalAccessor);
                    if (uvAccessor >= 0)
                        primitives.Append(",\"TEXCOORD_0\":").Append(uvAccessor);
                    primitives.Append("},\"indices\":").Append(indexAccessor);

                    int materialIndex = _scene.Materials.IndexOf(prim.Material);
                    if (materialIndex >= 0)
                        primitives.Append(",\"material\":").Append(materialIndex);

                    primitives.Append(",\"mode\":4}");
                }

                if (primitives.Length == 0)
                {
                    _meshesJson.Add("{\"name\":\"" + JsonEscape(mesh.Name) + "\",\"primitives\":[]}");
                    continue;
                }

                _meshesJson.Add("{\"name\":\"" + JsonEscape(mesh.Name) +
                    "\",\"primitives\":[" + primitives.ToString() + "]}");
            }
        }
        private int WriteFloatAccessor(List<float> data, int components, bool withBounds)
        {
            float[] values = data.ToArray();
            byte[] bytes = new byte[values.Length * 4];
            Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);

            int offset = (int)_bin.Position;
            _bin.Write(bytes, 0, bytes.Length);

            _bufferViews.Add("{\"buffer\":0,\"byteOffset\":" + offset.ToString(CultureInfo.InvariantCulture) +
                ",\"byteLength\":" + bytes.Length.ToString(CultureInfo.InvariantCulture) + ",\"target\":34962}");

            int count = values.Length / components;
            StringBuilder fragment = new StringBuilder();
            fragment.Append("{\"bufferView\":").Append(_bufferViews.Count - 1);
            fragment.Append(",\"componentType\":5126,\"count\":").Append(count);
            fragment.Append(",\"type\":\"").Append(components == 3 ? "VEC3" : "VEC2").Append('"');

            if (withBounds && count > 0)
            {
                // POSITION must contain min/max per the glTF specification
                fragment.Append(",\"min\":[");
                fragment.Append(Float(MinComponent(values, components, 0))).Append(',');
                fragment.Append(Float(MinComponent(values, components, 1))).Append(',');
                fragment.Append(Float(MinComponent(values, components, 2)));
                fragment.Append("],\"max\":[");
                fragment.Append(Float(MaxComponent(values, components, 0))).Append(',');
                fragment.Append(Float(MaxComponent(values, components, 1))).Append(',');
                fragment.Append(Float(MaxComponent(values, components, 2)));
                fragment.Append(']');
            }

            fragment.Append('}');
            _accessors.Add(fragment.ToString());
            return _accessors.Count - 1;
        }

        private int WriteIndexAccessor(List<int> data)
        {
            int[] values = data.ToArray();

            int maxIndex = 0;
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] > maxIndex)
                    maxIndex = values[i];
            }

            // uint16 is twice as short as uint32; allowed while a primitive has < 65536 vertices
            bool small = maxIndex < 65536;
            byte[] bytes;
            int componentType;
            if (small)
            {
                ushort[] shorts = new ushort[values.Length];
                for (int i = 0; i < values.Length; i++)
                    shorts[i] = (ushort)values[i];
                bytes = new byte[shorts.Length * 2];
                Buffer.BlockCopy(shorts, 0, bytes, 0, bytes.Length);
                componentType = 5123;
            }
            else
            {
                bytes = new byte[values.Length * 4];
                Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
                componentType = 5125;
            }

            int offset = (int)_bin.Position;
            _bin.Write(bytes, 0, bytes.Length);
            // uint16 indices may produce a length not divisible by 4 -> align the next bufferView
            PadTo4();

            _bufferViews.Add("{\"buffer\":0,\"byteOffset\":" + offset.ToString(CultureInfo.InvariantCulture) +
                ",\"byteLength\":" + bytes.Length.ToString(CultureInfo.InvariantCulture) + ",\"target\":34963}");

            _accessors.Add("{\"bufferView\":" + (_bufferViews.Count - 1).ToString(CultureInfo.InvariantCulture) +
                ",\"componentType\":" + componentType.ToString(CultureInfo.InvariantCulture) +
                ",\"count\":" + values.Length.ToString(CultureInfo.InvariantCulture) +
                ",\"type\":\"SCALAR\"}");
            return _accessors.Count - 1;
        }

        private void BuildImages()
        {
            for (int i = 0; i < _scene.Images.Count; i++)
            {
                GlbImage image = _scene.Images[i];
                if (image.Data == null || image.Data.Length == 0)
                {
                    _bufferViews.Add("{\"buffer\":0,\"byteOffset\":0,\"byteLength\":0}");
                    continue;
                }

                int offset = (int)_bin.Position;
                _bin.Write(image.Data, 0, image.Data.Length);
                _bufferViews.Add("{\"buffer\":0,\"byteOffset\":" + offset.ToString(CultureInfo.InvariantCulture) +
                    ",\"byteLength\":" + image.Data.Length.ToString(CultureInfo.InvariantCulture) + "}");

                PadTo4();
            }
        }

        private void PadTo4()
        {
            while ((_bin.Position & 3) != 0)
                _bin.WriteByte(0);
        }

        private string BuildJson()
        {
            // Node numbering: traverse the tree from the roots (children always follow their parent)
            List<GlbNode> flat = new List<GlbNode>();
            Dictionary<GlbNode, int> indexByNode = new Dictionary<GlbNode, int>();
            for (int i = 0; i < _scene.Roots.Count; i++)
                NumberNodes(_scene.Roots[i], flat, indexByNode);

            StringBuilder json = new StringBuilder(64 * 1024);
            json.Append("{\"asset\":{\"version\":\"2.0\",\"generator\":\"IvanTools ExportToGlb (Revit 2023)\"");
            json.Append(",\"extras\":{\"units\":\"").Append(JsonEscape(_scene.UnitsId)).Append('"');
            json.Append(",\"unitsPerMeter\":").Append(_scene.UnitsPerMeter.ToString("R", CultureInfo.InvariantCulture));
            json.Append("}}");
            json.Append(",\"scene\":0");

            json.Append(",\"scenes\":[{\"name\":\"").Append(JsonEscape(_scene.Name)).Append("\",\"nodes\":[");
            for (int i = 0; i < _scene.Roots.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append(indexByNode[_scene.Roots[i]]);
            }
            json.Append("]}]");

            json.Append(",\"nodes\":[");
            for (int i = 0; i < flat.Count; i++)
            {
                if (i > 0) json.Append(',');
                AppendNodeJson(json, flat[i], indexByNode);
            }
            json.Append(']');

            json.Append(",\"meshes\":[");
            for (int i = 0; i < _meshesJson.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append(_meshesJson[i]);
            }
            json.Append(']');

            AppendMaterialsJson(json);
            AppendTexturesJson(json);

            json.Append(",\"accessors\":[");
            for (int i = 0; i < _accessors.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append(_accessors[i]);
            }
            json.Append(']');

            json.Append(",\"bufferViews\":[");
            for (int i = 0; i < _bufferViews.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append(_bufferViews[i]);
            }
            json.Append(']');

            long binaryLength = _bin.Length;
            json.Append(",\"buffers\":[{\"byteLength\":").Append(binaryLength.ToString(CultureInfo.InvariantCulture));
            json.Append("}]}");

            return json.ToString();
        }
        private static void NumberNodes(GlbNode node, List<GlbNode> flat, Dictionary<GlbNode, int> indexByNode)
        {
            if (indexByNode.ContainsKey(node))
                return;

            indexByNode[node] = flat.Count;
            flat.Add(node);
            for (int i = 0; i < node.Children.Count; i++)
                NumberNodes(node.Children[i], flat, indexByNode);
        }

        private static void AppendNodeJson(StringBuilder json, GlbNode node, Dictionary<GlbNode, int> indexByNode)
        {
            json.Append("{\"name\":\"").Append(JsonEscape(node.Name)).Append('"');

            if (node.Mesh >= 0)
                json.Append(",\"mesh\":").Append(node.Mesh);

            if (node.Children.Count > 0)
            {
                json.Append(",\"children\":[");
                for (int i = 0; i < node.Children.Count; i++)
                {
                    if (i > 0) json.Append(',');
                    json.Append(indexByNode[node.Children[i]]);
                }
                json.Append(']');
            }

            json.Append('}');
        }
        private void AppendMaterialsJson(StringBuilder json)
        {
            json.Append(",\"materials\":[");
            for (int i = 0; i < _scene.Materials.Count; i++)
            {
                GlbMaterial m = _scene.Materials[i];
                if (i > 0) json.Append(',');

                json.Append("{\"name\":\"").Append(JsonEscape(m.Name)).Append('"');

                if (m.DoubleSided)
                    json.Append(",\"doubleSided\":true");

                if (m.Blend)
                {
                    json.Append(",\"alphaMode\":\"BLEND\"");
                    json.Append(",\"alphaCutoff\":0.01");
                }

                json.Append(",\"pbrMetallicRoughness\":{");
                json.Append("\"baseColorFactor\":[").Append(Float(m.R)).Append(',')
                    .Append(Float(m.G)).Append(',').Append(Float(m.B)).Append(',')
                    .Append(Float(m.A)).Append(']');
                json.Append(",\"metallicFactor\":").Append(Float(m.Metallic));
                json.Append(",\"roughnessFactor\":").Append(Float(m.Roughness));

                if (m.ImageIndex >= 0 && m.ImageIndex < _scene.Images.Count)
                    json.Append(",\"baseColorTexture\":{\"index\":").Append(m.ImageIndex).Append('}');

                json.Append("}}");
            }
            json.Append(']');
        }

        private void AppendTexturesJson(StringBuilder json)
        {
            if (_scene.Images.Count == 0)
                return;

            json.Append(",\"textures\":[");
            for (int i = 0; i < _scene.Images.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append("{\"sampler\":0,\"source\":").Append(i).Append('}');
            }
            json.Append(']');

            // BufferViews of images come last (after geometry buffers)
            int firstImageBufferView = _bufferViews.Count - _scene.Images.Count;

            json.Append(",\"images\":[");
            for (int i = 0; i < _scene.Images.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append("{\"bufferView\":").Append(firstImageBufferView + i);
                json.Append(",\"mimeType\":\"").Append(_scene.Images[i].MimeType).Append("\"}");
            }
            json.Append(']');

            json.Append(",\"samplers\":[{\"wrapS\":10497,\"wrapT\":10497," +
                "\"magFilter\":9729,\"minFilter\":9987}]");
        }
        private static float MinComponent(float[] values, int components, int component)
        {
            float result = float.MaxValue;
            for (int i = component; i < values.Length; i += components)
            {
                if (values[i] < result)
                    result = values[i];
            }
            return result == float.MaxValue ? 0f : result;
        }

        private static float MaxComponent(float[] values, int components, int component)
        {
            float result = float.MinValue;
            for (int i = component; i < values.Length; i += components)
            {
                if (values[i] > result)
                    result = values[i];
            }
            return result == float.MinValue ? 0f : result;
        }

        private static string Float(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                value = 0f;
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private static string JsonEscape(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            StringBuilder sb = new StringBuilder(text.Length + 8);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 32)
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
