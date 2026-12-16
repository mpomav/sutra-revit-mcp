using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.Modeling
{
    /*
     *      +--------+
     *     /        /|
     *    +--------+ |   "Sin familia cargada no se para la entrega:
     *    |  SCIO  | +    se fabrica parametrica y se carga al vuelo." — Marco
     *    |  .rfa  |/
     *    +--------+
     */
    [ScioTool("scio_family_create", "modeling", "Create a simple parametric .rfa family from a Revit template (.rft) with a box extrusion (W x D x H mm) and type parameters, or clone/resize an existing .rfa (from_rfa), save to disk, and optionally load into the active project (T36).", ReadOnly = false)]
    public sealed class FamilyCreateCommand : IRevitCommand
    {
        [ScioParam("name", "Output family name (without .rfa extension, e.g. 'SCIO_Panel_Alarma_Direccionable').", Required = true)]
        public string Name { get; set; } = string.Empty;

        [ScioParam("template", "Template name or .rft path (e.g. 'Generic Model', 'Fire Alarm Device', 'Electrical Equipment', or full .rft path). Ignored when 'from_rfa' is provided.")]
        public string Template { get; set; } = "Generic Model";

        [ScioParam("from_rfa", "Optional path to an existing .rfa file to clone, rename, and update via FamilyManager instead of creating from a .rft template.")]
        public string FromRfa { get; set; } = string.Empty;

        [ScioParam("category", "Optional target Revit family category (e.g. 'Fire Alarm Devices', 'Electrical Equipment', 'Generic Models', or BuiltInCategory name).")]
        public string Category { get; set; } = string.Empty;

        [ScioParam("placement", "Placement behavior hint when selecting a .rft template: 'floor' (default), 'wall', 'face', or 'ceiling'.", EnumValues = new[] { "floor", "wall", "face", "ceiling" })]
        public string Placement { get; set; } = "floor";

        [ScioParam("width_mm", "Box width along X in mm (default 400).")]
        public double WidthMm { get; set; } = 400.0;

        [ScioParam("depth_mm", "Box depth along +Y in mm (default 150).")]
        public double DepthMm { get; set; } = 150.0;

        [ScioParam("height_mm", "Box height along +Z in mm (default 500).")]
        public double HeightMm { get; set; } = 500.0;

        [ScioParam("type_name", "Optional Revit family type name (defaults to '<W>x<H>x<D> mm').")]
        public string TypeName { get; set; } = string.Empty;

        [ScioParam("description", "Optional built-in Type Description value.")]
        public string Description { get; set; } = string.Empty;

        [ScioParam("model", "Optional built-in Type Model value.")]
        public string ModelProp { get; set; } = string.Empty;

        [ScioParam("manufacturer", "Optional built-in Type Manufacturer value.")]
        public string Manufacturer { get; set; } = string.Empty;

        [ScioParam("type_comments", "Optional built-in Type Comments value.")]
        public string TypeComments { get; set; } = string.Empty;

        [ScioParam("type_parameters", "Optional map of FamilyManager type parameter names -> values (lengths in mm).")]
        public JObject? TypeParameters { get; set; }

        [ScioParam("output_path", "Optional output .rfa path (defaults to ~/.scio/families/<name>.rfa).")]
        public string OutputPath { get; set; } = string.Empty;

        [ScioParam("load_into_document", "If true (default), loads the created .rfa into the active project.")]
        public bool LoadIntoDocument { get; set; } = true;

        [ScioParam("dry_run", "If true (default), previews template resolution and dimensions without writing .rfa or modifying the model.")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(FamilyCreateCommand));

        private sealed class OverwriteFamilyLoadOptions : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
            {
                overwriteParameterValues = true;
                return true;
            }

            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            {
                source = FamilySource.Family;
                overwriteParameterValues = true;
                return true;
            }
        }

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            var app = context.UiApplication?.Application
                ?? throw new InvalidOperationException("Revit Application is not available.");

            string rawName = (request.Arguments.Value<string>("name") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(rawName))
                return ToolResponse.Refusal(request.RequestId, "missing_name", "Provide a non-empty 'name' for the family.");

            string safeName = SanitizeFileName(rawName.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(rawName)
                : rawName);

            string fromRfa = (request.Arguments.Value<string>("from_rfa") ?? string.Empty).Trim();
            string templateArg = (request.Arguments.Value<string>("template") ?? "Generic Model").Trim();
            string categoryArg = (request.Arguments.Value<string>("category") ?? string.Empty).Trim();
            string placement = (request.Arguments.Value<string>("placement") ?? "floor").Trim().ToLowerInvariant();
            double widthMm = request.Arguments.Value<double?>("width_mm") ?? 400.0;
            double depthMm = request.Arguments.Value<double?>("depth_mm") ?? 150.0;
            double heightMm = request.Arguments.Value<double?>("height_mm") ?? 500.0;
            bool loadIntoDoc = request.Arguments.Value<bool?>("load_into_document") ?? true;
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            if (widthMm <= 0 || depthMm <= 0 || heightMm <= 0)
                return ToolResponse.Refusal(request.RequestId, "invalid_dimensions", "width_mm, depth_mm, and height_mm must all be > 0.");

            string typeName = (request.Arguments.Value<string>("type_name") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(typeName))
                typeName = $"{Math.Round(widthMm)}x{Math.Round(heightMm)}x{Math.Round(depthMm)} mm";

            string outputPath = (request.Arguments.Value<string>("output_path") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(outputPath))
            {
                string famDir = Path.Combine(ScioPaths.DataRoot(), "families");
                outputPath = Path.Combine(famDir, safeName + ".rfa");
            }
            else if (!outputPath.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase))
            {
                outputPath += ".rfa";
            }
            outputPath = Path.GetFullPath(outputPath);

            string sourcePath;
            bool isClone = !string.IsNullOrEmpty(fromRfa);
            if (isClone)
            {
                if (!File.Exists(fromRfa))
                    return ToolResponse.Refusal(request.RequestId, "file_not_found", $"Source .rfa not found: '{fromRfa}'.");
                sourcePath = Path.GetFullPath(fromRfa);
            }
            else
            {
                string? resolvedRft = ResolveFamilyTemplate(app, templateArg, placement);
                if (string.IsNullOrEmpty(resolvedRft) || !File.Exists(resolvedRft))
                    return ToolResponse.Refusal(request.RequestId, "template_not_found",
                        $"Could not locate a Revit family template (.rft) matching '{templateArg}' (placement='{placement}') under '{app.FamilyTemplatePath}'. Pass an explicit .rft path in 'template'.");
                sourcePath = resolvedRft!;
            }

            if (dryRun)
            {
                return ToolResponse.Success(request.RequestId, new JObject
                {
                    ["dry_run"] = true,
                    ["mode"] = isClone ? "clone_rfa" : "from_template",
                    ["name"] = safeName,
                    ["source_path"] = sourcePath,
                    ["output_path"] = outputPath,
                    ["category"] = categoryArg,
                    ["placement"] = placement,
                    ["type_name"] = typeName,
                    ["dimensions_mm"] = new JObject { ["width"] = widthMm, ["depth"] = depthMm, ["height"] = heightMm },
                    ["load_into_document"] = loadIntoDoc
                }, $"Dry-run preview: would create family '{safeName}' from '{Path.GetFileName(sourcePath)}' -> '{outputPath}'.");
            }

            string? outDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

            Document? famDoc = null;
            var appliedParams = new JArray();
            string finalCategory = string.Empty;

            try
            {
                famDoc = isClone ? app.OpenDocumentFile(sourcePath) : app.NewFamilyDocument(sourcePath);
                if (famDoc == null || !famDoc.IsFamilyDocument)
                    throw new InvalidOperationException($"Document '{sourcePath}' is not a valid Revit family document.");

                using (var tx = new Transaction(famDoc, $"SCIO Create Family {safeName}"))
                {
                    tx.Start();

                    // Optional category assignment
                    if (!string.IsNullOrEmpty(categoryArg))
                    {
                        var bic = RevitElementKit.ResolveBuiltInCategory(categoryArg);
                        if (bic.HasValue)
                        {
                            try
                            {
                                Category? cat = famDoc.Settings.Categories.get_Item(bic.Value);
                                if (cat != null && famDoc.OwnerFamily != null)
                                    famDoc.OwnerFamily.FamilyCategory = cat;
                            }
                            catch { }
                        }
                    }

                    finalCategory = famDoc.OwnerFamily?.FamilyCategory?.Name ?? string.Empty;

                    // Create solid box extrusion when building from a template
                    if (!isClone)
                    {
                        double wFt = UnitKit.MmToFeet(widthMm);
                        double dFt = UnitKit.MmToFeet(depthMm);
                        double hFt = UnitKit.MmToFeet(heightMm);

                        // Origin at bottom-back center (X in [-W/2, +W/2], Y in [0, +D] facing +Y, Z in [0, +H])
                        var p0 = new XYZ(-wFt * 0.5, 0.0, 0.0);
                        var p1 = new XYZ(wFt * 0.5, 0.0, 0.0);
                        var p2 = new XYZ(wFt * 0.5, dFt, 0.0);
                        var p3 = new XYZ(-wFt * 0.5, dFt, 0.0);

                        var profile = new CurveArray();
                        profile.Append(Line.CreateBound(p0, p1));
                        profile.Append(Line.CreateBound(p1, p2));
                        profile.Append(Line.CreateBound(p2, p3));
                        profile.Append(Line.CreateBound(p3, p0));

                        var arrArr = new CurveArrArray();
                        arrArr.Append(profile);

                        var plane = Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero);
                        var sp = SketchPlane.Create(famDoc, plane);
                        famDoc.FamilyCreate.NewExtrusion(true, arrArr, sp, hFt);
                    }

                    // Ensure target type exists and is active
                    FamilyManager fm = famDoc.FamilyManager;
                    FamilyType? targetType = null;
                    foreach (FamilyType ft in fm.Types)
                    {
                        if (string.Equals(ft.Name, typeName, StringComparison.OrdinalIgnoreCase))
                        {
                            targetType = ft;
                            break;
                        }
                    }
                    if (targetType == null)
                        targetType = fm.NewType(typeName);
                    fm.CurrentType = targetType;

                    // Apply built-in metadata shortcuts
                    ApplyFamilyParamIfPresent(fm, "Description", request.Arguments.Value<string>("description"), appliedParams);
                    ApplyFamilyParamIfPresent(fm, "Model", request.Arguments.Value<string>("model"), appliedParams);
                    ApplyFamilyParamIfPresent(fm, "Manufacturer", request.Arguments.Value<string>("manufacturer"), appliedParams);
                    ApplyFamilyParamIfPresent(fm, "Type Comments", request.Arguments.Value<string>("type_comments"), appliedParams);

                    // When cloning an existing parametric .rfa, also try to update W/D/H parameters if explicitly provided
                    if (isClone)
                    {
                        if (request.Arguments["width_mm"] != null)
                            TrySetAnyFamilyLengthMm(fm, new[] { "Width", "Ancho", "W" }, widthMm, appliedParams);
                        if (request.Arguments["depth_mm"] != null)
                            TrySetAnyFamilyLengthMm(fm, new[] { "Depth", "Profundidad", "D", "Thickness", "Espesor" }, depthMm, appliedParams);
                        if (request.Arguments["height_mm"] != null)
                            TrySetAnyFamilyLengthMm(fm, new[] { "Height", "Altura", "H" }, heightMm, appliedParams);
                    }

                    if (request.Arguments["type_parameters"] is JObject tpMap)
                    {
                        foreach (var prop in tpMap.Properties())
                        {
                            ApplyFamilyParamToken(fm, prop.Name, prop.Value, appliedParams);
                        }
                    }

                    tx.Commit();
                }

                var saveOpts = new SaveAsOptions { OverwriteExistingFile = true };
                famDoc.SaveAs(outputPath, saveOpts);
            }
            finally
            {
                if (famDoc != null && famDoc.IsValidObject)
                {
                    try { famDoc.Close(false); } catch { }
                }
            }

            var result = new JObject
            {
                ["dry_run"] = false,
                ["mode"] = isClone ? "clone_rfa" : "from_template",
                ["name"] = safeName,
                ["source_path"] = sourcePath,
                ["rfa_path"] = outputPath,
                ["category"] = finalCategory,
                ["type_name"] = typeName,
                ["dimensions_mm"] = new JObject { ["width"] = widthMm, ["depth"] = depthMm, ["height"] = heightMm },
                ["applied_parameters"] = appliedParams,
                ["loaded"] = false
            };

            if (loadIntoDoc)
            {
                using (var txLoad = new Transaction(doc, $"Load Family {safeName}"))
                {
                    txLoad.Start();
                    bool loaded = doc.LoadFamily(outputPath, new OverwriteFamilyLoadOptions(), out Family? loadedFam);
                    txLoad.Commit();

                    result["loaded"] = loaded || loadedFam != null;
                    if (loadedFam != null)
                    {
                        result["family_id"] = IdCompat.ToInt64(loadedFam.Id);
                        result["family_name"] = loadedFam.Name ?? safeName;
                        var symIds = new JArray();
                        foreach (ElementId sid in loadedFam.GetFamilySymbolIds())
                            symIds.Add(IdCompat.ToInt64(sid));
                        result["symbol_ids"] = symIds;
                    }
                }
            }

            return ToolResponse.Success(request.RequestId, result,
                $"Created family '{safeName}' ({typeName}) at '{outputPath}'" + (loadIntoDoc ? " and loaded into active project." : "."));
        }

        private static string SanitizeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name.Trim();
        }

        private static string? ResolveFamilyTemplate(Autodesk.Revit.ApplicationServices.Application app, string templateArg, string placement)
        {
            if (File.Exists(templateArg))
                return Path.GetFullPath(templateArg);

            var searchRoots = new List<string>();
            if (!string.IsNullOrWhiteSpace(app.FamilyTemplatePath) && Directory.Exists(app.FamilyTemplatePath))
                searchRoots.Add(app.FamilyTemplatePath);

            string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string rvtTemplates = Path.Combine(progData, "Autodesk", $"RVT {app.VersionNumber}", "Family Templates");
            if (Directory.Exists(rvtTemplates) && !searchRoots.Contains(rvtTemplates, StringComparer.OrdinalIgnoreCase))
                searchRoots.Add(rvtTemplates);

            var candidates = new List<string>();
            foreach (string root in searchRoots)
            {
                try
                {
                    candidates.AddRange(Directory.EnumerateFiles(root, "*.rft", SearchOption.AllDirectories));
                }
                catch { }
            }

            if (candidates.Count == 0)
                return null;

            string normArg = templateArg.EndsWith(".rft", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(templateArg)
                : templateArg;

            string? best = null;
            int bestScore = int.MinValue;
            foreach (string path in candidates)
            {
                string fn = Path.GetFileNameWithoutExtension(path);
                int score = 0;

                if (string.Equals(fn, normArg, StringComparison.OrdinalIgnoreCase))
                    score += 1000;
                else if (fn.IndexOf(normArg, StringComparison.OrdinalIgnoreCase) >= 0)
                    score += 500;
                else
                {
                    // Token-level match (e.g. "Fire Alarm Device" matches "Metric Fire Alarm Device")
                    var tokens = normArg.Split(new[] { ' ', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
                    int matchedTokens = tokens.Count(t => fn.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0);
                    if (matchedTokens == 0) continue;
                    score += matchedTokens * 120;
                }

                if (fn.IndexOf("Metric", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    path.IndexOf("Metric", StringComparison.OrdinalIgnoreCase) >= 0)
                    score += 60;

                if (placement == "wall" && fn.IndexOf("wall", StringComparison.OrdinalIgnoreCase) >= 0)
                    score += 150;
                else if (placement == "face" && fn.IndexOf("face", StringComparison.OrdinalIgnoreCase) >= 0)
                    score += 150;
                else if (placement == "ceiling" && fn.IndexOf("ceiling", StringComparison.OrdinalIgnoreCase) >= 0)
                    score += 150;
                else if (placement == "floor" &&
                    fn.IndexOf("wall", StringComparison.OrdinalIgnoreCase) < 0 &&
                    fn.IndexOf("face", StringComparison.OrdinalIgnoreCase) < 0 &&
                    fn.IndexOf("ceiling", StringComparison.OrdinalIgnoreCase) < 0)
                    score += 40;

                if (score > bestScore)
                {
                    bestScore = score;
                    best = path;
                }
            }

            return best;
        }

        private static FamilyParameter? FindFamilyParam(FamilyManager fm, string name)
        {
            foreach (FamilyParameter fp in fm.Parameters)
            {
                if (string.Equals(fp.Definition?.Name, name, StringComparison.OrdinalIgnoreCase))
                    return fp;
            }
            return null;
        }

        private static void ApplyFamilyParamIfPresent(FamilyManager fm, string name, string? value, JArray applied)
        {
            if (string.IsNullOrEmpty(value)) return;
            var fp = FindFamilyParam(fm, name);
            if (fp == null || fp.IsReadOnly || fp.StorageType != StorageType.String) return;
            try
            {
                fm.Set(fp, value);
                applied.Add(name);
            }
            catch { }
        }

        private static void TrySetAnyFamilyLengthMm(FamilyManager fm, string[] names, double mm, JArray applied)
        {
            foreach (string n in names)
            {
                var fp = FindFamilyParam(fm, n);
                if (fp != null && !fp.IsReadOnly && fp.StorageType == StorageType.Double)
                {
                    try
                    {
                        fm.Set(fp, UnitKit.MmToFeet(mm));
                        applied.Add(fp.Definition.Name);
                        return;
                    }
                    catch { }
                }
            }
        }

        private static void ApplyFamilyParamToken(FamilyManager fm, string name, JToken value, JArray applied)
        {
            var fp = FindFamilyParam(fm, name);
            if (fp == null || fp.IsReadOnly) return;
            try
            {
                switch (fp.StorageType)
                {
                    case StorageType.String:
                        fm.Set(fp, value.ToString());
                        applied.Add(fp.Definition.Name);
                        break;
                    case StorageType.Integer:
                        if (value.Type == JTokenType.Boolean)
                            fm.Set(fp, value.Value<bool>() ? 1 : 0);
                        else
                            fm.Set(fp, value.Value<int>());
                        applied.Add(fp.Definition.Name);
                        break;
                    case StorageType.Double:
                        // Treat numeric doubles as mm for lengths
                        fm.Set(fp, UnitKit.MmToFeet(value.Value<double>()));
                        applied.Add(fp.Definition.Name);
                        break;
                }
            }
            catch { }
        }
    }
}
