using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;

namespace Scio.Cad.Commands
{
    /// <summary>
    /// Late-bound Civil 3D Station &amp; Offset calculator against an Alignment (AeccDbMgd.dll).
    /// Supports bidirectional conversion:
    ///   - point_to_station: (Easting, Northing) or entity handles -> station, PK string, offset, side, projected point, bearing
    ///   - station_to_point: (station, offset) -> Easting, Northing, bearing
    ///   - sample_stations: uniform station sampling along an alignment with optional lateral offsets
    /// </summary>
    internal static class Civil3DStationOffsetCommand
    {
        private static Assembly _aeccAssembly;
        private static bool _probed;
        private static readonly Regex PkRegex = new Regex(
            @"^\s*(?:(?:PK|KM|STA|PROG\.?)\s*)?([+-]?\d+)\s*\+\s*(\d+(?:\.\d+)?)\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static JObject Execute(JObject args)
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            if (doc == null)
                throw new InvalidOperationException("No active drawing is open.");

            object cdoc = GetCivilDocument();
            if (cdoc == null)
            {
                return new JObject
                {
                    ["civil3d_loaded"] = false,
                    ["note"] = "Civil 3D (AeccDbMgd) is not active in this session. Open Civil 3D to run scio_c3d_station_offset."
                };
            }

            string op = ((string)args["operation"] ?? "point_to_station").Trim().ToLowerInvariant();
            string alignmentName = ((string)args["alignment_name"] ?? "").Trim();
            string alignmentHandle = ((string)args["alignment_handle"] ?? "").Trim();
            int precision = Math.Max(0, Math.Min(6, (int?)args["station_precision"] ?? 3));
            double clTolerance = Math.Max(0.0, (double?)args["centerline_tolerance"] ?? 0.005);

            using (doc.LockDocument())
            using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
            {
                DBObject alignment = ResolveAlignment(doc.Database, tr, cdoc, alignmentHandle, alignmentName);
                string resolvedName = GetProp(alignment, "Name") as string ?? "";
                double startSta = Convert.ToDouble(GetProp(alignment, "StartingStation") ?? 0.0);
                double endSta = Convert.ToDouble(GetProp(alignment, "EndingStation") ?? 0.0);
                double length = Convert.ToDouble(GetProp(alignment, "Length") ?? (endSta - startSta));

                JObject result;
                switch (op)
                {
                    case "point_to_station":
                        result = RunPointToStation(doc.Database, tr, alignment, startSta, endSta, precision, clTolerance, args);
                        break;
                    case "station_to_point":
                        result = RunStationToPoint(alignment, startSta, endSta, precision, args);
                        break;
                    case "sample_stations":
                        result = RunSampleStations(alignment, startSta, endSta, precision, args);
                        break;
                    default:
                        throw new ArgumentException("Unsupported station/offset operation '" + op + "'. Expected: point_to_station, station_to_point, sample_stations.");
                }

                result["civil3d_loaded"] = true;
                result["operation"] = op;
                result["alignment"] = new JObject
                {
                    ["handle"] = alignment.Handle.ToString(),
                    ["name"] = resolvedName,
                    ["starting_station"] = Math.Round(startSta, 4),
                    ["starting_station_formatted"] = FormatStation(startSta, precision),
                    ["ending_station"] = Math.Round(endSta, 4),
                    ["ending_station_formatted"] = FormatStation(endSta, precision),
                    ["length"] = Math.Round(length, 4)
                };

                tr.Commit();
                return result;
            }
        }

        private static JObject RunPointToStation(
            Database db,
            Transaction tr,
            DBObject alignment,
            double startSta,
            double endSta,
            int precision,
            double clTolerance,
            JObject args)
        {
            MethodInfo staOffMethod = FindStationOffsetMethod(alignment.GetType(), out int staOffParamCount);
            if (staOffMethod == null)
                throw new InvalidOperationException("Alignment.StationOffset method was not found in AeccDbMgd.");

            MethodInfo ptLoc4 = FindPointLocation4(alignment.GetType());
            MethodInfo ptLoc6 = FindPointLocation6(alignment.GetType());
            double tolerance = (double?)args["tolerance"] ?? 0.001;

            var queries = new List<(string Label, string Handle, double E, double N, double? Z)>();

            if (args["points"] is JArray ptsArr)
            {
                int idx = 0;
                foreach (JToken tok in ptsArr)
                {
                    idx++;
                    if (tok is JArray pair && pair.Count >= 2)
                    {
                        double e = pair[0].Value<double>();
                        double n = pair[1].Value<double>();
                        double? z = pair.Count >= 3 ? (double?)pair[2].Value<double>() : null;
                        queries.Add(("#" + idx, null, e, n, z));
                    }
                    else if (tok is JObject obj)
                    {
                        double e = (double?)obj["easting"] ?? (double?)obj["x"] ?? throw new ArgumentException("Each point object requires 'easting' (or 'x').");
                        double n = (double?)obj["northing"] ?? (double?)obj["y"] ?? throw new ArgumentException("Each point object requires 'northing' (or 'y').");
                        double? z = (double?)obj["elevation"] ?? (double?)obj["z"];
                        string label = ((string)obj["label"] ?? (string)obj["name"] ?? ("#" + idx)).Trim();
                        queries.Add((label, null, e, n, z));
                    }
                }
            }

            var unresolvedHandles = new JArray();
            if (args["handles"] is JArray handlesArr)
            {
                foreach (JToken tok in handlesArr)
                {
                    string h = (tok?.ToString() ?? "").Trim();
                    if (!TryResolveHandle(db, h, out ObjectId oid) || oid.IsErased)
                    {
                        unresolvedHandles.Add(h);
                        continue;
                    }
                    DBObject obj = tr.GetObject(oid, OpenMode.ForRead);
                    if (TryExtractReferencePoint(obj, out Point3d pt))
                    {
                        string label = (GetProp(obj, "PointName") as string)
                            ?? (GetProp(obj, "Name") as string)
                            ?? obj.GetType().Name + ":" + h;
                        queries.Add((label, h, pt.X, pt.Y, pt.Z));
                    }
                    else
                    {
                        unresolvedHandles.Add(h);
                    }
                }
            }

            if (queries.Count == 0 && unresolvedHandles.Count == 0)
                throw new ArgumentException("point_to_station requires a non-empty 'points' or 'handles' array.");

            var items = new JArray();
            int okCount = 0;

            foreach (var q in queries)
            {
                var item = new JObject
                {
                    ["label"] = q.Label,
                    ["easting"] = Math.Round(q.E, 4),
                    ["northing"] = Math.Round(q.N, 4)
                };
                if (!string.IsNullOrEmpty(q.Handle)) item["handle"] = q.Handle;
                if (q.Z.HasValue) item["elevation"] = Math.Round(q.Z.Value, 4);

                try
                {
                    object[] invokeArgs = staOffParamCount == 5
                        ? new object[] { q.E, q.N, tolerance, 0.0, 0.0 }
                        : new object[] { q.E, q.N, 0.0, 0.0 };

                    staOffMethod.Invoke(alignment, invokeArgs);
                    double sta = Convert.ToDouble(invokeArgs[staOffParamCount - 2]);
                    double off = Convert.ToDouble(invokeArgs[staOffParamCount - 1]);

                    item["in_range"] = sta >= startSta - 1e-4 && sta <= endSta + 1e-4;
                    item["station"] = Math.Round(sta, 4);
                    item["station_formatted"] = FormatStation(sta, precision);
                    item["offset"] = Math.Round(off, 4);
                    item["side"] = Math.Abs(off) <= clTolerance ? "CL" : (off < 0 ? "L" : "R");

                    if (TryComputePointLocation(alignment, ptLoc4, ptLoc6, sta, 0.0, tolerance, out double onE, out double onN, out double? bearingDeg))
                    {
                        item["on_alignment_easting"] = Math.Round(onE, 4);
                        item["on_alignment_northing"] = Math.Round(onN, 4);
                        if (bearingDeg.HasValue)
                            item["bearing_deg"] = Math.Round(bearingDeg.Value, 4);
                    }

                    okCount++;
                }
                catch (Exception ex)
                {
                    item["in_range"] = false;
                    item["error"] = ex.InnerException?.Message ?? ex.Message;
                }

                items.Add(item);
            }

            var res = new JObject
            {
                ["count"] = items.Count,
                ["resolved_count"] = okCount,
                ["items"] = items
            };
            if (unresolvedHandles.Count > 0)
                res["unresolved_handles"] = unresolvedHandles;
            return res;
        }

        private static JObject RunStationToPoint(
            DBObject alignment,
            double startSta,
            double endSta,
            int precision,
            JObject args)
        {
            MethodInfo ptLoc4 = FindPointLocation4(alignment.GetType());
            MethodInfo ptLoc6 = FindPointLocation6(alignment.GetType());
            if (ptLoc4 == null && ptLoc6 == null)
                throw new InvalidOperationException("Alignment.PointLocation method was not found in AeccDbMgd.");

            double tolerance = (double?)args["tolerance"] ?? 0.001;
            var stationsArr = args["stations"] as JArray;
            if (stationsArr == null || stationsArr.Count == 0)
                throw new ArgumentException("station_to_point requires a non-empty 'stations' array.");

            var items = new JArray();
            int okCount = 0;

            foreach (JToken tok in stationsArr)
            {
                double sta;
                double off = 0.0;
                string label = null;

                if (tok is JObject obj)
                {
                    JToken sTok = obj["station"];
                    if (sTok == null || !TryParseStation(sTok, out sta))
                        throw new ArgumentException("Invalid station value in 'stations' array.");
                    off = (double?)obj["offset"] ?? 0.0;
                    label = ((string)obj["label"] ?? "").Trim();
                }
                else
                {
                    if (!TryParseStation(tok, out sta))
                        throw new ArgumentException("Invalid station value '" + tok + "' in 'stations' array.");
                }

                var item = new JObject
                {
                    ["station"] = Math.Round(sta, 4),
                    ["station_formatted"] = FormatStation(sta, precision),
                    ["offset"] = Math.Round(off, 4)
                };
                if (!string.IsNullOrEmpty(label)) item["label"] = label;

                bool inRange = sta >= startSta - 1e-4 && sta <= endSta + 1e-4;
                item["in_range"] = inRange;

                if (TryComputePointLocation(alignment, ptLoc4, ptLoc6, sta, off, tolerance, out double e, out double n, out double? bearingDeg))
                {
                    item["easting"] = Math.Round(e, 4);
                    item["northing"] = Math.Round(n, 4);
                    if (bearingDeg.HasValue)
                        item["bearing_deg"] = Math.Round(bearingDeg.Value, 4);
                    okCount++;
                }
                else
                {
                    item["error"] = "Station is outside alignment range or PointLocation failed.";
                }

                items.Add(item);
            }

            return new JObject
            {
                ["count"] = items.Count,
                ["resolved_count"] = okCount,
                ["items"] = items
            };
        }

        private static JObject RunSampleStations(
            DBObject alignment,
            double startSta,
            double endSta,
            int precision,
            JObject args)
        {
            MethodInfo ptLoc4 = FindPointLocation4(alignment.GetType());
            MethodInfo ptLoc6 = FindPointLocation6(alignment.GetType());
            if (ptLoc4 == null && ptLoc6 == null)
                throw new InvalidOperationException("Alignment.PointLocation method was not found in AeccDbMgd.");

            double fromSta = args["start_station"] != null && TryParseStation(args["start_station"], out double parsedStart)
                ? Math.Max(startSta, parsedStart) : startSta;
            double toSta = args["end_station"] != null && TryParseStation(args["end_station"], out double parsedEnd)
                ? Math.Min(endSta, parsedEnd) : endSta;
            double interval = Math.Max(0.1, (double?)args["interval"] ?? 20.0);
            int limit = Math.Max(1, Math.Min(2000, (int?)args["limit"] ?? 500));
            double tolerance = (double?)args["tolerance"] ?? 0.001;

            var offsets = new List<double>();
            if (args["offsets"] is JArray offArr && offArr.Count > 0)
            {
                foreach (JToken t in offArr) offsets.Add(t.Value<double>());
            }
            else
            {
                offsets.Add(0.0);
            }

            var items = new JArray();
            for (double sta = fromSta; sta <= toSta + 1e-6 && items.Count < limit; sta += interval)
            {
                double s = Math.Min(sta, toSta);
                foreach (double off in offsets)
                {
                    if (items.Count >= limit) break;
                    if (TryComputePointLocation(alignment, ptLoc4, ptLoc6, s, off, tolerance, out double e, out double n, out double? bearingDeg))
                    {
                        var item = new JObject
                        {
                            ["station"] = Math.Round(s, 4),
                            ["station_formatted"] = FormatStation(s, precision),
                            ["offset"] = Math.Round(off, 4),
                            ["easting"] = Math.Round(e, 4),
                            ["northing"] = Math.Round(n, 4)
                        };
                        if (bearingDeg.HasValue)
                            item["bearing_deg"] = Math.Round(bearingDeg.Value, 4);
                        items.Add(item);
                    }
                }
                if (Math.Abs(s - toSta) < 1e-6) break;
            }

            return new JObject
            {
                ["interval"] = interval,
                ["count"] = items.Count,
                ["items"] = items
            };
        }

        // ---- Alignment & geometry helpers ----

        private static DBObject ResolveAlignment(Database db, Transaction tr, object cdoc, string handle, string name)
        {
            if (!string.IsNullOrEmpty(handle))
            {
                if (!TryResolveHandle(db, handle, out ObjectId oid) || oid.IsErased)
                    throw new InvalidOperationException("Alignment handle '" + handle + "' was not found.");
                DBObject obj = tr.GetObject(oid, OpenMode.ForRead);
                if (obj.GetType().Name.IndexOf("Alignment", StringComparison.OrdinalIgnoreCase) < 0)
                    throw new InvalidOperationException("Handle '" + handle + "' is '" + obj.GetType().Name + "', not a Civil 3D Alignment.");
                return obj;
            }

            ObjectIdCollection ids = Invoke0(cdoc, "GetAlignmentIds") as ObjectIdCollection;
            if (ids == null || ids.Count == 0)
                throw new InvalidOperationException("No Civil 3D alignments exist in the active drawing.");

            var available = new List<string>();
            DBObject exactMatch = null;
            DBObject partialMatch = null;
            DBObject first = null;

            foreach (ObjectId id in ids)
            {
                if (id.IsNull || id.IsErased) continue;
                DBObject obj = tr.GetObject(id, OpenMode.ForRead);
                string n = GetProp(obj, "Name") as string ?? "";
                available.Add(n);
                if (first == null) first = obj;

                if (!string.IsNullOrEmpty(name))
                {
                    if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                        exactMatch = obj;
                    else if (partialMatch == null && n.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                        partialMatch = obj;
                }
            }

            if (!string.IsNullOrEmpty(name))
            {
                if (exactMatch != null) return exactMatch;
                if (partialMatch != null) return partialMatch;
                throw new InvalidOperationException("Alignment '" + name + "' not found. Available alignments: " + string.Join(", ", available));
            }

            if (available.Count == 1 && first != null)
                return first;

            throw new ArgumentException("Multiple alignments exist in the drawing; specify 'alignment_name' or 'alignment_handle'. Available: " + string.Join(", ", available));
        }

        private static bool TryExtractReferencePoint(DBObject obj, out Point3d pt)
        {
            pt = Point3d.Origin;
            if (obj == null) return false;

            // Civil 3D COGO point
            object eObj = GetProp(obj, "Easting");
            object nObj = GetProp(obj, "Northing");
            if (eObj != null && nObj != null)
            {
                object zObj = GetProp(obj, "Elevation");
                pt = new Point3d(Convert.ToDouble(eObj), Convert.ToDouble(nObj), zObj != null ? Convert.ToDouble(zObj) : 0.0);
                return true;
            }

            if (obj is DBPoint dbPt) { pt = dbPt.Position; return true; }
            if (obj is BlockReference blk) { pt = blk.Position; return true; }
            if (obj is DBText txt) { pt = txt.Position; return true; }
            if (obj is MText mtxt) { pt = mtxt.Location; return true; }
            if (obj is Circle cir) { pt = cir.Center; return true; }
            if (obj is Line ln)
            {
                pt = new Point3d((ln.StartPoint.X + ln.EndPoint.X) * 0.5, (ln.StartPoint.Y + ln.EndPoint.Y) * 0.5, (ln.StartPoint.Z + ln.EndPoint.Z) * 0.5);
                return true;
            }
            if (obj is Curve curve)
            {
                try
                {
                    double midParam = (curve.StartParam + curve.EndParam) * 0.5;
                    pt = curve.GetPointAtParameter(midParam);
                    return true;
                }
                catch { }
            }
            if (obj is Entity ent)
            {
                try
                {
                    Extents3d ext = ent.GeometricExtents;
                    pt = new Point3d(
                        (ext.MinPoint.X + ext.MaxPoint.X) * 0.5,
                        (ext.MinPoint.Y + ext.MaxPoint.Y) * 0.5,
                        (ext.MinPoint.Z + ext.MaxPoint.Z) * 0.5);
                    return true;
                }
                catch { }
            }
            return false;
        }

        private static bool TryComputePointLocation(
            DBObject alignment,
            MethodInfo ptLoc4,
            MethodInfo ptLoc6,
            double station,
            double offset,
            double tolerance,
            out double easting,
            out double northing,
            out double? bearingDeg)
        {
            easting = 0.0;
            northing = 0.0;
            bearingDeg = null;

            if (ptLoc6 != null)
            {
                try
                {
                    object[] callArgs = new object[] { station, offset, tolerance, 0.0, 0.0, 0.0 };
                    ptLoc6.Invoke(alignment, callArgs);
                    easting = Convert.ToDouble(callArgs[3]);
                    northing = Convert.ToDouble(callArgs[4]);
                    double bearingRad = Convert.ToDouble(callArgs[5]);
                    bearingDeg = bearingRad * (180.0 / Math.PI);
                    return true;
                }
                catch { }
            }

            if (ptLoc4 != null)
            {
                try
                {
                    object[] callArgs = new object[] { station, offset, 0.0, 0.0 };
                    ptLoc4.Invoke(alignment, callArgs);
                    easting = Convert.ToDouble(callArgs[2]);
                    northing = Convert.ToDouble(callArgs[3]);
                    return true;
                }
                catch { }
            }

            return false;
        }

        internal static string FormatStation(double station, int decimals)
        {
            bool neg = station < 0;
            double abs = Math.Abs(station);
            int km = (int)Math.Floor(abs / 1000.0);
            double rem = abs - km * 1000.0;
            string remFmt = decimals > 0
                ? "000." + new string('0', decimals)
                : "000";
            string remStr = rem.ToString(remFmt, CultureInfo.InvariantCulture);
            // Handle rounding rollover e.g. 999.9999 -> 1000.000
            if (remStr.StartsWith("1000", StringComparison.Ordinal))
            {
                km++;
                remStr = (0.0).ToString(remFmt, CultureInfo.InvariantCulture);
            }
            return (neg ? "-" : "") + km.ToString(CultureInfo.InvariantCulture) + "+" + remStr;
        }

        internal static bool TryParseStation(JToken token, out double station)
        {
            station = 0.0;
            if (token == null || token.Type == JTokenType.Null) return false;
            if (token.Type == JTokenType.Float || token.Type == JTokenType.Integer)
            {
                station = token.Value<double>();
                return true;
            }
            string s = token.ToString().Trim();
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out station))
                return true;

            Match m = PkRegex.Match(s);
            if (m.Success)
            {
                double km = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                double rem = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                station = km < 0 ? km * 1000.0 - rem : km * 1000.0 + rem;
                return true;
            }
            return false;
        }

        // ---- Reflection helpers ----

        private static object GetCivilDocument()
        {
            try
            {
                if (!_probed)
                {
                    _probed = true;
                    foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (string.Equals(asm.GetName().Name, "AeccDbMgd", StringComparison.OrdinalIgnoreCase))
                        {
                            _aeccAssembly = asm;
                            break;
                        }
                    }
                }
                if (_aeccAssembly == null) return null;
                Type appType = _aeccAssembly.GetType("Autodesk.Civil.ApplicationServices.CivilApplication", false);
                return appType?.GetProperty("ActiveDocument", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            }
            catch { return null; }
        }

        private static MethodInfo FindStationOffsetMethod(Type t, out int paramCount)
        {
            // Prefer 4-param overload: StationOffset(double easting, double northing, ref double station, ref double offset)
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "StationOffset") continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 4 && ps[0].ParameterType == typeof(double) && ps[1].ParameterType == typeof(double) &&
                    ps[2].ParameterType.IsByRef && ps[3].ParameterType.IsByRef)
                {
                    paramCount = 4;
                    return m;
                }
            }
            // Fallback to 5-param overload: StationOffset(double easting, double northing, double tolerance, ref double station, ref double offset)
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "StationOffset") continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 5 && ps[0].ParameterType == typeof(double) && ps[1].ParameterType == typeof(double) &&
                    ps[2].ParameterType == typeof(double) && ps[3].ParameterType.IsByRef && ps[4].ParameterType.IsByRef)
                {
                    paramCount = 5;
                    return m;
                }
            }
            paramCount = 0;
            return null;
        }

        private static MethodInfo FindPointLocation4(Type t)
        {
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "PointLocation") continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 4 && ps[0].ParameterType == typeof(double) && ps[1].ParameterType == typeof(double) &&
                    ps[2].ParameterType.IsByRef && ps[3].ParameterType.IsByRef)
                    return m;
            }
            return null;
        }

        private static MethodInfo FindPointLocation6(Type t)
        {
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "PointLocation") continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 6 && ps[0].ParameterType == typeof(double) && ps[1].ParameterType == typeof(double) &&
                    ps[2].ParameterType == typeof(double) && ps[3].ParameterType.IsByRef && ps[4].ParameterType.IsByRef &&
                    ps[5].ParameterType.IsByRef)
                    return m;
            }
            return null;
        }

        private static bool TryResolveHandle(Database db, string hexHandle, out ObjectId oid)
        {
            oid = ObjectId.Null;
            if (string.IsNullOrWhiteSpace(hexHandle)) return false;
            try
            {
                long raw = Convert.ToInt64(hexHandle.Trim(), 16);
                return db.TryGetObjectId(new Handle(raw), out oid);
            }
            catch { return false; }
        }

        private static object GetProp(object obj, string name)
        {
            if (obj == null) return null;
            try { return obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj); }
            catch { return null; }
        }

        private static object Invoke0(object obj, string name)
        {
            if (obj == null) return null;
            try { return obj.GetType().GetMethod(name, BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null)?.Invoke(obj, null); }
            catch { return null; }
        }
    }
}
