using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server.Local
{
    /// <summary>
    /// T78: Generates a SCIO DC branded BIM Coordination Report (HTML print-ready + Markdown)
    /// combining model audit, Clash Detective KPIs (new/active/resolved), viewpoint PNG gallery,
    /// 4D progress notes, open RFIs, and tracked pending items.
    /// </summary>
    internal static class CoordReportTool
    {
        public static JObject Handle(JObject args)
        {
            string project = (args.Value<string>("project") ?? "Proyecto BIM").Trim();
            string delivery = (args.Value<string>("delivery") ?? DateTime.Now.ToString("yyyy-MM-dd")).Trim();
            string author = (args.Value<string>("author") ?? "SCIO DC / Sutra").Trim();
            string outPath = (args.Value<string>("output_path") ?? string.Empty).Trim();

            var models = args["models"] as JArray ?? new JArray();
            var clashSummary = args["clash_summary"] as JArray ?? new JArray();
            var viewpointImages = args["viewpoint_images"] as JArray ?? new JArray();
            var rfis = args["rfis"] as JArray ?? new JArray();
            var pendings = args["pendings"] as JArray ?? new JArray();
            string progress4d = (args.Value<string>("progress_4d") ?? string.Empty).Trim();

            int totalClashes = 0, newClashes = 0, activeClashes = 0, resolvedClashes = 0;
            foreach (var c in clashSummary.OfType<JObject>())
            {
                totalClashes += c.Value<int?>("total") ?? c.Value<int?>("valid") ?? 0;
                newClashes += c.Value<int?>("new") ?? 0;
                activeClashes += c.Value<int?>("active") ?? 0;
                resolvedClashes += c.Value<int?>("resolved") ?? 0;
            }

            if (string.IsNullOrEmpty(outPath))
            {
                string dir = Path.Combine(ScioPaths.SalidasDir(), "coord_reports");
                Directory.CreateDirectory(dir);
                string safeProj = Sanitize(project);
                outPath = Path.Combine(dir, $"coord_report_{safeProj}_{DateTime.Now:yyyyMMdd_HHmmss}.html");
            }
            else
            {
                outPath = Path.GetFullPath(outPath);
                string? dir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }

            var html = new StringBuilder();
            html.AppendLine("<!DOCTYPE html><html lang=\"es\"><head><meta charset=\"utf-8\">");
            html.AppendLine($"<title>Informe de Coordinación BIM — {Enc(project)}</title>");
            html.AppendLine("<style>");
            html.AppendLine("body{font-family:'DM Sans','Segoe UI',Arial,sans-serif;color:#111;margin:32px;background:#fff;line-height:1.45;}");
            html.AppendLine("h1{color:#111;border-bottom:3px solid #E06400;padding-bottom:8px;margin-bottom:4px;}");
            html.AppendLine("h2{color:#E06400;margin-top:28px;border-bottom:1px solid #eee;padding-bottom:4px;}");
            html.AppendLine(".meta{color:#555;font-size:13px;margin-bottom:20px;}");
            html.AppendLine(".kpis{display:flex;gap:14px;flex-wrap:wrap;margin:16px 0;}");
            html.AppendLine(".kpi{border:1px solid #e5e5e5;border-top:3px solid #E06400;border-radius:6px;padding:12px 18px;min-width:130px;}");
            html.AppendLine(".kpi .val{font-size:26px;font-weight:700;color:#111;} .kpi .lbl{font-size:12px;color:#666;text-transform:uppercase;}");
            html.AppendLine("table{border-collapse:collapse;width:100%;margin-top:10px;font-size:13px;}");
            html.AppendLine("th{background:#111;color:#fff;text-align:left;padding:8px;} td{border-bottom:1px solid #e5e5e5;padding:7px 8px;}");
            html.AppendLine(".gallery{display:grid;grid-template-columns:repeat(auto-fill,minmax(320px,1fr));gap:14px;margin-top:12px;}");
            html.AppendLine(".card{border:1px solid #ddd;border-radius:6px;overflow:hidden;} .card img{width:100%;display:block;} .card .cap{padding:6px 10px;font-size:12px;background:#f8f8f8;}");
            html.AppendLine("</style></head><body>");
            html.AppendLine($"<h1>Informe de Coordinación BIM — {Enc(project)}</h1>");
            html.AppendLine($"<div class=\"meta\">Corte / Entrega: <b>{Enc(delivery)}</b> · Elaborado por: {Enc(author)} · Generado por Sutra (SCIO DC)</div>");

            html.AppendLine("<div class=\"kpis\">");
            html.AppendLine($"<div class=\"kpi\"><div class=\"val\">{models.Count}</div><div class=\"lbl\">Modelos</div></div>");
            html.AppendLine($"<div class=\"kpi\"><div class=\"val\">{totalClashes}</div><div class=\"lbl\">Colisiones totales</div></div>");
            html.AppendLine($"<div class=\"kpi\"><div class=\"val\" style=\"color:#E06400\">{newClashes}</div><div class=\"lbl\">Nuevas</div></div>");
            html.AppendLine($"<div class=\"kpi\"><div class=\"val\">{activeClashes}</div><div class=\"lbl\">Activas</div></div>");
            html.AppendLine($"<div class=\"kpi\"><div class=\"val\" style=\"color:#1b7f3a\">{resolvedClashes}</div><div class=\"lbl\">Resueltas</div></div>");
            html.AppendLine($"<div class=\"kpi\"><div class=\"val\">{rfis.Count}</div><div class=\"lbl\">RFIs abiertos</div></div>");
            html.AppendLine("</div>");

            if (models.Count > 0)
            {
                html.AppendLine("<h2>1. Modelos y versiones</h2><table><tr><th>Modelo</th><th>Estado</th><th>Caché</th><th>Fecha origen</th></tr>");
                foreach (var m in models.OfType<JObject>())
                {
                    string fn = Path.GetFileName(m.Value<string>("file_name") ?? m.Value<string>("name") ?? string.Empty);
                    bool ex = m.Value<bool?>("exists") ?? true;
                    bool stale = m.Value<bool?>("cache_stale") ?? false;
                    html.AppendLine($"<tr><td>{Enc(fn)}</td><td>{(ex ? "OK" : "Faltante")}</td><td>{(stale ? "Desactualizada" : "Vigente")}</td><td>{Enc(m.Value<string>("source_modified_utc") ?? "")}</td></tr>");
                }
                html.AppendLine("</table>");
            }

            if (clashSummary.Count > 0)
            {
                html.AppendLine("<h2>2. Matriz de colisiones</h2><table><tr><th>Prueba</th><th>Total</th><th>Nuevas</th><th>Activas</th><th>Resueltas</th></tr>");
                foreach (var c in clashSummary.OfType<JObject>())
                {
                    html.AppendLine($"<tr><td>{Enc(c.Value<string>("test") ?? "")}</td><td>{c.Value<int?>("total") ?? c.Value<int?>("valid") ?? 0}</td><td>{c.Value<int?>("new") ?? 0}</td><td>{c.Value<int?>("active") ?? 0}</td><td>{c.Value<int?>("resolved") ?? 0}</td></tr>");
                }
                html.AppendLine("</table>");
            }

            if (!string.IsNullOrEmpty(progress4d))
            {
                html.AppendLine($"<h2>3. Avance 4D</h2><p>{Enc(progress4d)}</p>");
            }

            if (viewpointImages.Count > 0)
            {
                html.AppendLine("<h2>4. Vistas de coordinación</h2><div class=\"gallery\">");
                foreach (var imgTok in viewpointImages)
                {
                    string p = imgTok?.ToString() ?? string.Empty;
                    if (string.IsNullOrEmpty(p)) continue;
                    string cap = Path.GetFileNameWithoutExtension(p);
                    string uri = "file:///" + p.Replace("\\", "/");
                    html.AppendLine($"<div class=\"card\"><img src=\"{Enc(uri)}\" alt=\"{Enc(cap)}\"><div class=\"cap\">{Enc(cap)}</div></div>");
                }
                html.AppendLine("</div>");
            }

            if (rfis.Count > 0)
            {
                html.AppendLine("<h2>5. RFIs abiertos</h2><table><tr><th>Código</th><th>Especialidad</th><th>Descripción</th><th>Estado</th></tr>");
                foreach (var r in rfis.OfType<JObject>())
                    html.AppendLine($"<tr><td>{Enc(r.Value<string>("code") ?? "")}</td><td>{Enc(r.Value<string>("discipline") ?? "")}</td><td>{Enc(r.Value<string>("description") ?? "")}</td><td>{Enc(r.Value<string>("status") ?? "Abierto")}</td></tr>");
                html.AppendLine("</table>");
            }

            if (pendings.Count > 0)
            {
                html.AppendLine("<h2>6. Pendientes</h2><table><tr><th>Código</th><th>Responsable</th><th>Detalle</th></tr>");
                foreach (var p in pendings.OfType<JObject>())
                    html.AppendLine($"<tr><td>{Enc(p.Value<string>("code") ?? "")}</td><td>{Enc(p.Value<string>("owner") ?? "")}</td><td>{Enc(p.Value<string>("detail") ?? "")}</td></tr>");
                html.AppendLine("</table>");
            }

            html.AppendLine("</body></html>");
            File.WriteAllText(outPath, html.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            string mdPath = Path.ChangeExtension(outPath, ".md");
            var md = new StringBuilder();
            md.AppendLine($"# Informe de Coordinación BIM — {project}");
            md.AppendLine($"- **Entrega:** {delivery} · **Autor:** {author}");
            md.AppendLine($"- **KPIs:** {models.Count} modelos | {totalClashes} colisiones ({newClashes} nuevas, {activeClashes} activas, {resolvedClashes} resueltas) | {rfis.Count} RFIs");
            File.WriteAllText(mdPath, md.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            return new JObject
            {
                ["html_path"] = outPath,
                ["markdown_path"] = mdPath,
                ["project"] = project,
                ["delivery"] = delivery,
                ["kpis"] = new JObject
                {
                    ["models"] = models.Count,
                    ["total_clashes"] = totalClashes,
                    ["new"] = newClashes,
                    ["active"] = activeClashes,
                    ["resolved"] = resolvedClashes,
                    ["rfis"] = rfis.Count,
                    ["pendings"] = pendings.Count
                }
            };
        }

        private static string Enc(string s) => WebUtility.HtmlEncode(s ?? string.Empty);

        private static string Sanitize(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s.Replace(' ', '_').Trim();
        }
    }
}
