using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;
using Scio.Cad.Core;

namespace Scio.Cad.Core
{
    /// <summary>
    /// Reusable, clean-room AutoCAD drafting primitives, style helpers, and transactional
    /// guardrails shared by cad_draft, cad_arch_plan, cad_detail, and future discipline tools.
    /// </summary>
    internal static class CadDraftingKit
    {
        public static Document RequireActiveDocument(JObject args, bool dryRun, out string activeTitle)
        {
            DocumentCollection docs = Application.DocumentManager;
            Document activeDoc = docs.MdiActiveDocument;
            if (activeDoc == null)
                throw new InvalidOperationException("No active AutoCAD / Civil 3D drawing is open.");

            string targetDoc = ((string)args?["target_document"] ?? "").Trim();
            if (!string.IsNullOrEmpty(targetDoc))
            {
                var openNames = new List<string>();
                foreach (Document d in docs)
                {
                    if (d == null) continue;
                    string title = Path.GetFileName(d.Name);
                    openNames.Add(title);
                    if (string.Equals(targetDoc, title, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(targetDoc, d.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        activeTitle = title;
                        return d;
                    }
                }

                throw new InvalidOperationException(
                    "Requested target_document '" + targetDoc + "' is not open. Open drawings: [" +
                    string.Join(", ", openNames) + "]. Active drawing: '" + Path.GetFileName(activeDoc.Name) + "'.");
            }

            activeTitle = Path.GetFileName(activeDoc.Name);
            return activeDoc;
        }

        public static Point3d ReadPoint3d(JToken tok, string field)
        {
            var arr = tok as JArray;
            if (arr == null || arr.Count < 2)
                throw new ArgumentException("Field '" + field + "' must be a [x, y] or [x, y, z] coordinate array.");
            double x = (double)arr[0];
            double y = (double)arr[1];
            double z = arr.Count >= 3 ? (double)arr[2] : 0.0;
            return new Point3d(x, y, z);
        }

        public static Point3d ReadPoint3dOrDefault(JToken tok, Point3d fallback)
        {
            var arr = tok as JArray;
            if (arr == null || arr.Count < 2) return fallback;
            double x = (double)arr[0];
            double y = (double)arr[1];
            double z = arr.Count >= 3 ? (double)arr[2] : 0.0;
            return new Point3d(x, y, z);
        }

        public static bool TryResolveHandle(Database db, string hexHandle, out ObjectId oid)
        {
            oid = ObjectId.Null;
            if (string.IsNullOrWhiteSpace(hexHandle)) return false;
            if (!long.TryParse(hexHandle.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long val))
                return false;
            return db.TryGetObjectId(new Handle(val), out oid);
        }

        public static ObjectId EnsureLinetype(Database db, Transaction tr, string linetypeName)
        {
            if (string.IsNullOrWhiteSpace(linetypeName)) return ObjectId.Null;
            string name = linetypeName.Trim();
            var ltt = (LinetypeTable)tr.GetObject(db.LinetypeTableId, OpenMode.ForRead);
            if (ltt.Has(name)) return ltt[name];

            foreach (string file in new[] { "acadiso.lin", "acad.lin" })
            {
                try
                {
                    db.LoadLineTypeFile(name, file);
                    if (ltt.Has(name)) return ltt[name];
                }
                catch
                {
                    // Ignore missing .lin or unknown pattern and try next
                }
            }
            return ObjectId.Null;
        }

        public static void EnsureLayer(
            Database db,
            Transaction tr,
            string name,
            short? colorAci = null,
            string linetype = null,
            double? lineweightMm = null,
            string description = null,
            bool? isPlottable = null)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            string clean = name.Trim();
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            LayerTableRecord ltr;

            if (lt.Has(clean))
            {
                ltr = (LayerTableRecord)tr.GetObject(lt[clean], OpenMode.ForWrite);
            }
            else
            {
                lt.UpgradeOpen();
                ltr = new LayerTableRecord { Name = clean };
                lt.Add(ltr);
                tr.AddNewlyCreatedDBObject(ltr, true);
            }

            if (colorAci.HasValue && colorAci.Value >= 1 && colorAci.Value <= 255)
                ltr.Color = Color.FromColorIndex(ColorMethod.ByAci, colorAci.Value);

            if (!string.IsNullOrWhiteSpace(linetype))
            {
                ObjectId ltId = EnsureLinetype(db, tr, linetype);
                if (!ltId.IsNull) ltr.LinetypeObjectId = ltId;
            }

            if (lineweightMm.HasValue)
                ltr.LineWeight = MapLineWeight(lineweightMm.Value);

            if (!string.IsNullOrWhiteSpace(description))
                ltr.Description = description.Trim();

            if (isPlottable.HasValue)
                ltr.IsPlottable = isPlottable.Value;
        }

        public static LineWeight MapLineWeight(double mm)
        {
            int hundredths = (int)Math.Round(mm * 100.0);
            if (hundredths <= 5) return LineWeight.LineWeight005;
            if (hundredths <= 9) return LineWeight.LineWeight009;
            if (hundredths <= 13) return LineWeight.LineWeight013;
            if (hundredths <= 15) return LineWeight.LineWeight015;
            if (hundredths <= 18) return LineWeight.LineWeight018;
            if (hundredths <= 20) return LineWeight.LineWeight020;
            if (hundredths <= 25) return LineWeight.LineWeight025;
            if (hundredths <= 30) return LineWeight.LineWeight030;
            if (hundredths <= 35) return LineWeight.LineWeight035;
            if (hundredths <= 40) return LineWeight.LineWeight040;
            if (hundredths <= 50) return LineWeight.LineWeight050;
            if (hundredths <= 53) return LineWeight.LineWeight053;
            if (hundredths <= 60) return LineWeight.LineWeight060;
            if (hundredths <= 70) return LineWeight.LineWeight070;
            return LineWeight.LineWeight080;
        }

        public static ObjectId EnsureTextStyle(Database db, Transaction tr, string name, string fontName = "Arial", double textHeight = 0.0)
        {
            if (string.IsNullOrWhiteSpace(name)) return db.Textstyle;
            string clean = name.Trim();
            var tst = (TextStyleTable)tr.GetObject(db.TextStyleTableId, OpenMode.ForRead);
            TextStyleTableRecord tsr;
            if (tst.Has(clean))
            {
                tsr = (TextStyleTableRecord)tr.GetObject(tst[clean], OpenMode.ForWrite);
            }
            else
            {
                tst.UpgradeOpen();
                tsr = new TextStyleTableRecord { Name = clean };
                tst.Add(tsr);
                tr.AddNewlyCreatedDBObject(tsr, true);
            }

            if (!string.IsNullOrWhiteSpace(fontName))
            {
                if (fontName.EndsWith(".shx", StringComparison.OrdinalIgnoreCase))
                    tsr.FileName = fontName;
                else
                    tsr.Font = new Autodesk.AutoCAD.GraphicsInterface.FontDescriptor(fontName, false, false, 0, 0);
            }

            if (textHeight >= 0) tsr.TextSize = textHeight;
            return tsr.ObjectId;
        }

        public static ObjectId EnsureDimStyle(
            Database db,
            Transaction tr,
            string name,
            double textHeight = 0.18,
            double arrowSize = 0.15,
            double overallScale = 1.0,
            int precision = 2,
            double extOffset = 0.08,
            double extExtend = 0.08)
        {
            if (string.IsNullOrWhiteSpace(name)) return db.Dimstyle;
            string clean = name.Trim();
            var dst = (DimStyleTable)tr.GetObject(db.DimStyleTableId, OpenMode.ForRead);
            DimStyleTableRecord dsr;
            if (dst.Has(clean))
            {
                dsr = (DimStyleTableRecord)tr.GetObject(dst[clean], OpenMode.ForWrite);
            }
            else
            {
                dst.UpgradeOpen();
                dsr = new DimStyleTableRecord { Name = clean };
                dst.Add(dsr);
                tr.AddNewlyCreatedDBObject(dsr, true);
            }

            if (textHeight > 0) dsr.Dimtxt = textHeight;
            if (arrowSize > 0) dsr.Dimasz = arrowSize;
            if (overallScale > 0) dsr.Dimscale = overallScale;
            if (precision >= 0 && precision <= 8) dsr.Dimdec = precision;
            if (extOffset >= 0) dsr.Dimexo = extOffset;
            if (extExtend >= 0) dsr.Dimexe = extExtend;
            dsr.Dimtad = 1; // Text above dimension line
            dsr.Dimtih = false;
            dsr.Dimtoh = false;
            return dsr.ObjectId;
        }

        public static string Append(BlockTableRecord ms, Transaction tr, Database db, Entity ent, string layer = null, short? colorAci = null)
        {
            if (!string.IsNullOrWhiteSpace(layer))
            {
                EnsureLayer(db, tr, layer);
                ent.Layer = layer.Trim();
            }
            if (colorAci.HasValue && colorAci.Value >= 1 && colorAci.Value <= 255)
            {
                ent.Color = Color.FromColorIndex(ColorMethod.ByAci, colorAci.Value);
            }
            ms.AppendEntity(ent);
            tr.AddNewlyCreatedDBObject(ent, true);
            return ent.Handle.ToString();
        }

        public static string AddLine(BlockTableRecord ms, Transaction tr, Database db, Point3d p0, Point3d p1, string layer, short? colorAci = null)
        {
            var ln = new Line(p0, p1);
            return Append(ms, tr, db, ln, layer, colorAci);
        }

        public static string AddRectangle(BlockTableRecord ms, Transaction tr, Database db, Point2d minPt, double width, double height, string layer, double constantWidth = 0.0)
        {
            var pl = new Polyline();
            pl.AddVertexAt(0, minPt, 0, constantWidth, constantWidth);
            pl.AddVertexAt(1, new Point2d(minPt.X + width, minPt.Y), 0, constantWidth, constantWidth);
            pl.AddVertexAt(2, new Point2d(minPt.X + width, minPt.Y + height), 0, constantWidth, constantWidth);
            pl.AddVertexAt(3, new Point2d(minPt.X, minPt.Y + height), 0, constantWidth, constantWidth);
            pl.Closed = true;
            return Append(ms, tr, db, pl, layer);
        }

        public static string AddPolygonHatch(
            BlockTableRecord ms,
            Transaction tr,
            Database db,
            IList<Point2d> polygon,
            string patternName,
            double patternScale,
            double patternAngleDeg,
            string layer,
            short? colorAci = null)
        {
            if (polygon == null || polygon.Count < 3)
                throw new ArgumentException("Hatch boundary requires at least 3 points.");

            // Deduplicate consecutive identical points to prevent eInvalidInput in EvaluateHatch
            var cleanPts = new List<Point2d>(polygon.Count + 1);
            for (int i = 0; i < polygon.Count; i++)
            {
                if (cleanPts.Count == 0 || !polygon[i].IsEqualTo(cleanPts[cleanPts.Count - 1], new Tolerance(1e-6, 1e-6)))
                    cleanPts.Add(polygon[i]);
            }
            if (cleanPts.Count > 1 && cleanPts[0].IsEqualTo(cleanPts[cleanPts.Count - 1], new Tolerance(1e-6, 1e-6)))
                cleanPts.RemoveAt(cleanPts.Count - 1);

            if (cleanPts.Count < 3)
                throw new ArgumentException("Hatch boundary must have at least 3 distinct vertices.");

            var hatch = new Hatch();
            hatch.SetDatabaseDefaults();
            string handle = Append(ms, tr, db, hatch, layer, colorAci);

            string pat = string.IsNullOrWhiteSpace(patternName) ? "SOLID" : patternName.Trim().ToUpperInvariant();
            double scale = patternScale > 0 ? patternScale : 1.0;
            double angleRad = patternAngleDeg * Math.PI / 180.0;

            try
            {
                hatch.SetHatchPattern(HatchPatternType.PreDefined, pat);
                if (!string.Equals(pat, "SOLID", StringComparison.OrdinalIgnoreCase))
                {
                    hatch.PatternScale = scale;
                    hatch.PatternAngle = angleRad;
                    hatch.SetHatchPattern(HatchPatternType.PreDefined, pat);
                }
            }
            catch
            {
                // Fallback to SOLID if a custom pattern is not installed in acadiso.pat
                hatch.SetHatchPattern(HatchPatternType.PreDefined, "SOLID");
            }

            var pts = new Point2dCollection();
            var bulges = new DoubleCollection();
            for (int i = 0; i < cleanPts.Count; i++)
            {
                pts.Add(cleanPts[i]);
                bulges.Add(0.0);
            }
            // Explicitly close loop for HatchLoopTypes.Polyline
            pts.Add(cleanPts[0]);
            bulges.Add(0.0);

            hatch.Associative = false;
            hatch.AppendLoop(HatchLoopTypes.External | HatchLoopTypes.Polyline, pts, bulges);
            hatch.EvaluateHatch(true);
            return handle;
        }

        public static string AddMText(
            BlockTableRecord ms,
            Transaction tr,
            Database db,
            Point3d location,
            string contents,
            double height,
            double width,
            string layer,
            AttachmentPoint attachment = AttachmentPoint.TopLeft,
            double rotationDeg = 0.0,
            bool backgroundMask = false)
        {
            var mt = new MText
            {
                Location = location,
                Contents = contents ?? "",
                TextHeight = height > 0 ? height : 0.2,
                Width = width >= 0 ? width : 0.0,
                Attachment = attachment,
                Rotation = rotationDeg * Math.PI / 180.0
            };
            if (backgroundMask)
            {
                mt.BackgroundFill = true;
                mt.UseBackgroundColor = true;
                mt.BackgroundScaleFactor = 1.15;
            }
            return Append(ms, tr, db, mt, layer);
        }

        public static string AddLinearDim(
            BlockTableRecord ms,
            Transaction tr,
            Database db,
            Point3d p1,
            Point3d p2,
            Point3d dimLinePt,
            double rotationDeg,
            string layer,
            ObjectId dimStyleId,
            string overrideText = null)
        {
            var dim = new RotatedDimension(
                rotationDeg * Math.PI / 180.0,
                p1,
                p2,
                dimLinePt,
                overrideText ?? "",
                dimStyleId.IsNull ? db.Dimstyle : dimStyleId);
            return Append(ms, tr, db, dim, layer);
        }

        public static string AddAlignedDim(
            BlockTableRecord ms,
            Transaction tr,
            Database db,
            Point3d p1,
            Point3d p2,
            Point3d dimLinePt,
            string layer,
            ObjectId dimStyleId,
            string overrideText = null)
        {
            var dim = new AlignedDimension(
                p1,
                p2,
                dimLinePt,
                overrideText ?? "",
                dimStyleId.IsNull ? db.Dimstyle : dimStyleId);
            return Append(ms, tr, db, dim, layer);
        }

        public static List<string> AddCallout(
            BlockTableRecord ms,
            Transaction tr,
            Database db,
            Point3d arrowPoint,
            Point3d landingPoint,
            string text,
            double textHeight,
            double landingLength,
            string layer)
        {
            var handles = new List<string>();
            bool goesRight = landingPoint.X >= arrowPoint.X;
            double dir = goesRight ? 1.0 : -1.0;
            Point3d elbowEnd = new Point3d(landingPoint.X + dir * landingLength, landingPoint.Y, landingPoint.Z);

            // Leader polyline (arrow -> landing -> horizontal shelf)
            var pl = new Polyline();
            pl.AddVertexAt(0, new Point2d(arrowPoint.X, arrowPoint.Y), 0, 0, 0);
            pl.AddVertexAt(1, new Point2d(landingPoint.X, landingPoint.Y), 0, 0, 0);
            pl.AddVertexAt(2, new Point2d(elbowEnd.X, elbowEnd.Y), 0, 0, 0);
            handles.Add(Append(ms, tr, db, pl, layer));

            // Small filled dot at arrow tip (universal architectural/detail tick)
            double dotR = Math.Max(textHeight * 0.22, 0.015);
            var dotCircle = new Circle(arrowPoint, Vector3d.ZAxis, dotR);
            handles.Add(Append(ms, tr, db, dotCircle, layer));

            Point3d textPos = new Point3d(
                elbowEnd.X + dir * (textHeight * 0.4),
                elbowEnd.Y,
                elbowEnd.Z);
            AttachmentPoint att = goesRight ? AttachmentPoint.MiddleLeft : AttachmentPoint.MiddleRight;
            handles.Add(AddMText(ms, tr, db, textPos, text, textHeight, 0.0, layer, att));
            return handles;
        }

        public static string AddTable(
            BlockTableRecord ms,
            Transaction tr,
            Database db,
            Point3d position,
            string title,
            IList<string> headers,
            IList<IList<string>> rows,
            IList<double> colWidths,
            double textHeight,
            string layer)
        {
            int numCols = headers != null && headers.Count > 0 ? headers.Count : 1;
            int dataRows = rows != null ? rows.Count : 0;
            bool hasTitle = !string.IsNullOrWhiteSpace(title);
            int totalRows = (hasTitle ? 1 : 0) + 1 + dataRows;

            var tbl = new Table
            {
                TableStyle = db.Tablestyle,
                Position = position
            };
            tbl.SetSize(totalRows, numCols);

            double rowH = Math.Max(textHeight * 2.2, 0.35);
            for (int r = 0; r < totalRows; r++)
                tbl.Rows[r].Height = r == 0 && hasTitle ? rowH * 1.25 : rowH;

            for (int c = 0; c < numCols; c++)
            {
                double w = (colWidths != null && c < colWidths.Count && colWidths[c] > 0)
                    ? colWidths[c]
                    : Math.Max(textHeight * 14.0, 2.5);
                tbl.Columns[c].Width = w;
            }

            int rowIdx = 0;
            if (hasTitle)
            {
                tbl.Cells[0, 0].TextString = title;
                tbl.Cells[0, 0].TextHeight = textHeight * 1.15;
                tbl.Cells[0, 0].Alignment = CellAlignment.MiddleCenter;
                rowIdx = 1;
            }

            if (headers != null)
            {
                for (int c = 0; c < numCols; c++)
                {
                    tbl.Cells[rowIdx, c].TextString = headers[c] ?? "";
                    tbl.Cells[rowIdx, c].TextHeight = textHeight;
                    tbl.Cells[rowIdx, c].Alignment = CellAlignment.MiddleCenter;
                }
                rowIdx++;
            }

            if (rows != null)
            {
                foreach (var rVals in rows)
                {
                    for (int c = 0; c < numCols; c++)
                    {
                        string val = (rVals != null && c < rVals.Count) ? (rVals[c] ?? "") : "";
                        tbl.Cells[rowIdx, c].TextString = val;
                        tbl.Cells[rowIdx, c].TextHeight = textHeight * 0.92;
                        tbl.Cells[rowIdx, c].Alignment = CellAlignment.MiddleLeft;
                    }
                    rowIdx++;
                }
            }

            tbl.GenerateLayout();
            return Append(ms, tr, db, tbl, layer);
        }

        public static JArray VerifyHandles(Database db, IList<string> createdHandles)
        {
            var verified = new JArray();
            using (Transaction verifyTr = db.TransactionManager.StartTransaction())
            {
                foreach (string h in createdHandles)
                {
                    if (TryResolveHandle(db, h, out ObjectId oid) && !oid.IsErased)
                        verified.Add(h);
                }
                verifyTr.Commit();
            }
            return verified;
        }

        public static JArray ComputeHandlesBbox(Database db, IList<string> handles)
        {
            if (handles == null || handles.Count == 0) return null;
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            bool any = false;

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                foreach (string h in handles)
                {
                    if (!TryResolveHandle(db, h, out ObjectId oid) || oid.IsErased) continue;
                    if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent)
                    {
                        try
                        {
                            Extents3d ext = ent.GeometricExtents;
                            if (ext.MinPoint.X < minX) minX = ext.MinPoint.X;
                            if (ext.MinPoint.Y < minY) minY = ext.MinPoint.Y;
                            if (ext.MaxPoint.X > maxX) maxX = ext.MaxPoint.X;
                            if (ext.MaxPoint.Y > maxY) maxY = ext.MaxPoint.Y;
                            any = true;
                        }
                        catch
                        {
                            // Some entities (e.g. empty text or un-evaluated dims) may not have valid GeometricExtents
                        }
                    }
                }
                tr.Commit();
            }

            if (!any) return null;
            return new JArray
            {
                Math.Round(minX, 3),
                Math.Round(minY, 3),
                Math.Round(maxX, 3),
                Math.Round(maxY, 3)
            };
        }

        public static List<string> AddDimChain(
            BlockTableRecord ms,
            Transaction tr,
            Database db,
            IList<Point3d> points,
            double offset,
            bool includeTotal,
            double? rotationDeg,
            string layer,
            ObjectId dimStyleId)
        {
            var handles = new List<string>();
            if (points == null || points.Count < 2)
                throw new ArgumentException("dim_chain requires at least 2 points.");

            Vector3d span = points[points.Count - 1] - points[0];
            double angleRad;
            if (rotationDeg.HasValue)
            {
                angleRad = rotationDeg.Value * Math.PI / 180.0;
            }
            else if (span.Length > 1e-6)
            {
                angleRad = Math.Atan2(span.Y, span.X);
            }
            else
            {
                angleRad = 0.0;
            }

            double deg = angleRad * 180.0 / Math.PI;
            Vector3d perp = new Vector3d(-Math.Sin(angleRad), Math.Cos(angleRad), 0.0);
            double off = Math.Abs(offset) < 1e-6 ? 1.0 : offset;

            for (int i = 0; i < points.Count - 1; i++)
            {
                Point3d p1 = points[i];
                Point3d p2 = points[i + 1];
                Point3d mid = new Point3d((p1.X + p2.X) * 0.5, (p1.Y + p2.Y) * 0.5, (p1.Z + p2.Z) * 0.5);
                Point3d dimPt = mid + perp * off;
                handles.Add(AddLinearDim(ms, tr, db, p1, p2, dimPt, deg, layer, dimStyleId));
            }

            if (includeTotal && points.Count >= 3)
            {
                Point3d pFirst = points[0];
                Point3d pLast = points[points.Count - 1];
                Point3d mid = new Point3d((pFirst.X + pLast.X) * 0.5, (pFirst.Y + pLast.Y) * 0.5, (pFirst.Z + pLast.Z) * 0.5);
                double totalOff = off + Math.Sign(off) * Math.Max(Math.Abs(off) * 0.6, 0.5);
                Point3d totalPt = mid + perp * totalOff;
                handles.Add(AddLinearDim(ms, tr, db, pFirst, pLast, totalPt, deg, layer, dimStyleId));
            }

            return handles;
        }

        public static string AddBlockInsert(
            BlockTable bt,
            BlockTableRecord ms,
            Transaction tr,
            Database db,
            string blockName,
            Point3d position,
            double rotationDeg,
            double scaleX,
            double scaleY,
            double scaleZ,
            string layer,
            short? colorAci,
            JObject attributes)
        {
            string cleanName = (blockName ?? "").Trim();
            if (string.IsNullOrEmpty(cleanName) || !bt.Has(cleanName))
                throw new ArgumentException("Block '" + cleanName + "' was not found in the active drawing.");

            var br = new BlockReference(position, bt[cleanName])
            {
                ScaleFactors = new Scale3d(
                    Math.Abs(scaleX) < 1e-9 ? 1.0 : scaleX,
                    Math.Abs(scaleY) < 1e-9 ? 1.0 : scaleY,
                    Math.Abs(scaleZ) < 1e-9 ? 1.0 : scaleZ),
                Rotation = rotationDeg * Math.PI / 180.0
            };
            string handle = Append(ms, tr, db, br, layer, colorAci);

            var btr = (BlockTableRecord)tr.GetObject(bt[cleanName], OpenMode.ForRead);
            if (btr.HasAttributeDefinitions)
            {
                foreach (ObjectId id in btr)
                {
                    if (tr.GetObject(id, OpenMode.ForRead) is AttributeDefinition ad && !ad.Constant)
                    {
                        var ar = new AttributeReference();
                        ar.SetAttributeFromBlock(ad, br.BlockTransform);
                        ar.Position = ad.Position.TransformBy(br.BlockTransform);
                        if (attributes != null)
                        {
                            JToken val = attributes[ad.Tag];
                            if (val == null)
                            {
                                // Case-insensitive attribute tag lookup
                                foreach (JProperty prop in attributes.Properties())
                                {
                                    if (string.Equals(prop.Name, ad.Tag, StringComparison.OrdinalIgnoreCase))
                                    {
                                        val = prop.Value;
                                        break;
                                    }
                                }
                            }
                            if (val != null) ar.TextString = val.ToString();
                        }
                        br.AttributeCollection.AppendAttribute(ar);
                        tr.AddNewlyCreatedDBObject(ar, true);
                    }
                }
            }
            return handle;
        }

        public static AttachmentPoint ParseAttachment(string align)
        {
            switch (((align ?? "").Trim().ToLowerInvariant()))
            {
                case "tc":
                case "top_center": return AttachmentPoint.TopCenter;
                case "tr":
                case "top_right": return AttachmentPoint.TopRight;
                case "ml":
                case "middle_left": return AttachmentPoint.MiddleLeft;
                case "mc":
                case "middle_center": return AttachmentPoint.MiddleCenter;
                case "mr":
                case "middle_right": return AttachmentPoint.MiddleRight;
                case "bl":
                case "bottom_left": return AttachmentPoint.BottomLeft;
                case "bc":
                case "bottom_center": return AttachmentPoint.BottomCenter;
                case "br":
                case "bottom_right": return AttachmentPoint.BottomRight;
                default: return AttachmentPoint.TopLeft;
            }
        }

        public static bool WildcardMatch(string input, string pattern)
        {
            if (string.IsNullOrEmpty(pattern) || pattern == "*") return true;
            if (input == null) return false;

            string s = input.ToUpperInvariant();
            string p = pattern.ToUpperInvariant();
            int si = 0, pi = 0, starIdx = -1, matchIdx = 0;

            while (si < s.Length)
            {
                if (pi < p.Length && (p[pi] == '?' || p[pi] == s[si]))
                {
                    si++;
                    pi++;
                }
                else if (pi < p.Length && p[pi] == '*')
                {
                    starIdx = pi;
                    matchIdx = si;
                    pi++;
                }
                else if (starIdx != -1)
                {
                    pi = starIdx + 1;
                    matchIdx++;
                    si = matchIdx;
                }
                else
                {
                    return false;
                }
            }

            while (pi < p.Length && p[pi] == '*') pi++;
            return pi == p.Length;
        }
    }
}
