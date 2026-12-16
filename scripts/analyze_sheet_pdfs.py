#!/usr/bin/env python3
"""
Lightweight, low-token analyzer for large multi-page CAD/BIM sheet PDFs.

Extracts paper formats, vector vs. raster classification, titleblock fields,
sheet index, viewport/schedule/legend cues, and layout archetypes without
rendering every page. Optionally renders only 1 representative sample per
detected archetype for visual inspection.
"""

from __future__ import annotations

import argparse
import json
import math
import re
import sys
import time
from collections import Counter, defaultdict
from pathlib import Path
from typing import Any

import pymupdf

PT_TO_MM = 25.4 / 72.0

ISO_FORMATS_MM = [
    ("A0", 1189.0, 841.0),
    ("A1", 841.0, 594.0),
    ("A2", 594.0, 420.0),
    ("A3", 420.0, 297.0),
    ("A4", 297.0, 210.0),
    ("ARCH E", 1219.2, 914.4),
    ("ARCH D", 914.4, 609.6),
    ("ARCH C", 609.6, 457.2),
]

SCALE_RE = re.compile(r"\b1\s*[:/]\s*(\d{1,4})\b")
SHEET_CODE_RE = re.compile(
    r"\b([A-Z]{1,4}(?:-[A-Z0-9]{1,4})?-\d{1,4}[A-Z]?)\b"
)
VIEW_CUE_RE = re.compile(
    r"\b(PLANTA|CORTE|SECCI[ÓO]N|ELEVACI[ÓO]N|FACHADA|DETALLE|ISOM[ÉE]TRIC[OA]|"
    r"CUADRO|LEYENDA|NOTAS?\s+GENERALES|ESPECIFICACIONES|UBICACI[ÓO]N|LOCALIZACI[ÓO]N|"
    r"ESQUEMA|DIAGRAMA|MEMORIA)\b",
    re.IGNORECASE,
)


def classify_paper(w_mm: float, h_mm: float) -> tuple[str, str]:
    orient = "landscape" if w_mm >= h_mm else "portrait"
    long_s, short_s = max(w_mm, h_mm), min(w_mm, h_mm)
    best_name = f"CUSTOM ({round(long_s)}x{round(short_s)}mm)"
    best_err = 9999.0
    for name, fw, fh in ISO_FORMATS_MM:
        err = abs(long_s - fw) + abs(short_s - fh)
        if err < 35.0 and err < best_err:
            best_name = name
            best_err = err
    return best_name, orient


def extract_page_info(page: pymupdf.Page, page_num: int) -> dict[str, Any]:
    rect = page.rect
    w_mm = round(rect.width * PT_TO_MM, 1)
    h_mm = round(rect.height * PT_TO_MM, 1)
    paper, orient = classify_paper(w_mm, h_mm)

    # Fast image & text inspection
    images = page.get_images(full=False)
    image_count = len(images)

    text_dict = page.get_text("dict", flags=pymupdf.TEXTFLAGS_TEXT)
    blocks = text_dict.get("blocks", [])

    total_chars = 0
    font_counter: Counter[str] = Counter()
    all_lines: list[tuple[float, float, float, float, str, float]] = []

    for b in blocks:
        if b.get("type") != 0:
            continue
        for line in b.get("lines", []):
            spans = line.get("spans", [])
            if not spans:
                continue
            txt = "".join(s.get("text", "") for s in spans).strip()
            if not txt:
                continue
            total_chars += len(txt)
            bbox = line.get("bbox", (0, 0, 0, 0))
            max_size = max(float(s.get("size", 0.0)) for s in spans)
            for s in spans:
                fname = s.get("font", "")
                if fname:
                    font_counter[fname] += len(s.get("text", ""))
            nx0 = bbox[0] / rect.width if rect.width else 0.0
            ny0 = bbox[1] / rect.height if rect.height else 0.0
            nx1 = bbox[2] / rect.width if rect.width else 0.0
            ny1 = bbox[3] / rect.height if rect.height else 0.0
            all_lines.append((nx0, ny0, nx1, ny1, txt, round(max_size * PT_TO_MM, 2)))

    # Classify vector vs scanned raster
    # Check if a single large image covers most of the page
    is_raster_scan = False
    if total_chars < 40 and image_count >= 1:
        img_infos = page.get_image_info(xrefs=False)
        page_area = max(rect.width * rect.height, 1.0)
        max_img_cov = 0.0
        for info in img_infos:
            ib = info.get("bbox")
            if ib:
                cov = ((ib[2] - ib[0]) * (ib[3] - ib[1])) / page_area
                if cov > max_img_cov:
                    max_img_cov = cov
        if max_img_cov > 0.55:
            is_raster_scan = True

    # Titleblock heuristic zones:
    # - right strip: x >= 0.78
    # - bottom strip: y >= 0.80
    # - bottom-right corner: x >= 0.68 and y >= 0.72
    tb_br_lines: list[str] = []
    tb_right_lines: list[str] = []
    tb_bottom_lines: list[str] = []
    scales: list[str] = []
    sheet_codes: list[str] = []
    view_cues: Counter[str] = Counter()
    view_cue_positions: list[dict[str, Any]] = []

    for nx0, ny0, nx1, ny1, txt, h_txt_mm in all_lines:
        cx = 0.5 * (nx0 + nx1)
        cy = 0.5 * (ny0 + ny1)
        if cx >= 0.68 and cy >= 0.72:
            tb_br_lines.append(txt)
        if cx >= 0.80:
            tb_right_lines.append(txt)
        if cy >= 0.82:
            tb_bottom_lines.append(txt)

        for m in SCALE_RE.finditer(txt):
            scales.append(f"1:{m.group(1)}")

        # Look for sheet codes primarily in titleblock zones
        if (cx >= 0.65 and cy >= 0.68) or cx >= 0.80 or cy >= 0.82:
            for m in SHEET_CODE_RE.finditer(txt):
                code = m.group(1)
                if not code.startswith(("ISO-", "NTP-", "RNE-")):
                    sheet_codes.append(code)

        # Look for view title cues in main drawing area
        if cx < 0.82 and cy < 0.86:
            m = VIEW_CUE_RE.search(txt)
            if m and len(txt) <= 90:
                cue = m.group(1).upper()
                view_cues[cue] += 1
                if len(view_cue_positions) < 25:
                    view_cue_positions.append(
                        {
                            "cue": cue,
                            "text": txt[:70],
                            "x_pct": round(cx * 100, 1),
                            "y_pct": round(cy * 100, 1),
                            "h_mm": h_txt_mm,
                        }
                    )

    # Deduplicate keeping order
    scales = list(dict.fromkeys(scales))[:8]
    sheet_codes = list(dict.fromkeys(sheet_codes))[:6]

    # Decide titleblock layout hint
    if len(tb_right_lines) > len(tb_bottom_lines) * 1.4 and len(tb_right_lines) >= 8:
        tb_zone = "right_strip"
    elif len(tb_bottom_lines) > len(tb_right_lines) * 1.4 and len(tb_bottom_lines) >= 8:
        tb_zone = "bottom_strip"
    elif len(tb_br_lines) >= 4:
        tb_zone = "bottom_right"
    else:
        tb_zone = "unknown_or_raster"

    # Extract concise titleblock snippet
    tb_snippet = " | ".join(tb_br_lines[:12])[:260]

    # Discipline prefix from primary sheet code
    primary_code = sheet_codes[0] if sheet_codes else ""
    discipline = primary_code.split("-")[0] if "-" in primary_code else "UNKNOWN"

    # Dominant view composition signature
    top_cues = sorted(view_cues.keys())[:4]
    cue_sig = "+".join(top_cues) if top_cues else ("RASTER" if is_raster_scan else "NO_TEXT_CUES")

    return {
        "page": page_num,
        "w_mm": w_mm,
        "h_mm": h_mm,
        "paper": paper,
        "orient": orient,
        "is_raster_scan": is_raster_scan,
        "chars": total_chars,
        "images": image_count,
        "tb_zone": tb_zone,
        "primary_code": primary_code,
        "sheet_codes": sheet_codes,
        "discipline": discipline,
        "scales": scales,
        "view_cues": dict(view_cues),
        "cue_sig": cue_sig,
        "tb_snippet": tb_snippet,
        "top_fonts": [f for f, _ in font_counter.most_common(3)],
        "view_cue_positions": view_cue_positions,
    }


def analyze_pdf(pdf_path: Path, out_dir: Path, render_samples: bool, max_samples: int, dpi: int) -> dict[str, Any]:
    t0 = time.time()
    doc = pymupdf.open(pdf_path)
    total_pages = len(doc)

    pages_data: list[dict[str, Any]] = []
    paper_counter: Counter[str] = Counter()
    tb_zone_counter: Counter[str] = Counter()
    disc_counter: Counter[str] = Counter()
    scale_counter: Counter[str] = Counter()
    font_counter: Counter[str] = Counter()
    archetypes: dict[str, list[int]] = defaultdict(list)
    raster_pages = 0

    for idx in range(total_pages):
        info = extract_page_info(doc[idx], idx + 1)
        pages_data.append(info)
        paper_counter[f"{info['paper']} ({info['orient']})"] += 1
        tb_zone_counter[info["tb_zone"]] += 1
        disc_counter[info["discipline"]] += 1
        for sc in info["scales"]:
            scale_counter[sc] += 1
        for fn in info["top_fonts"]:
            font_counter[fn] += 1
        if info["is_raster_scan"]:
            raster_pages += 1

        arch_key = f"{info['paper']}|{info['orient']}|{info['tb_zone']}|{info['discipline']}|{info['cue_sig']}"
        archetypes[arch_key].append(info["page"])

    # Pick representative pages (top archetypes by frequency)
    sorted_archs = sorted(archetypes.items(), key=lambda kv: len(kv[1]), reverse=True)
    sample_pages: list[dict[str, Any]] = []

    samples_dir = out_dir / f"{pdf_path.stem}_samples"
    if render_samples:
        samples_dir.mkdir(parents=True, exist_ok=True)

    for arch_idx, (arch_key, pnums) in enumerate(sorted_archs[:max_samples], start=1):
        # Pick the median page of the archetype
        rep_page = pnums[len(pnums) // 2]
        entry: dict[str, Any] = {
            "archetype_id": arch_idx,
            "key": arch_key,
            "count": len(pnums),
            "sample_page": rep_page,
            "example_pages": pnums[:8],
        }
        if render_samples:
            page = doc[rep_page - 1]
            # Scale so longest edge is ~1600px max to keep files lightweight
            long_pt = max(page.rect.width, page.rect.height)
            scale = min(dpi / 72.0, 1600.0 / max(long_pt, 1.0))
            mat = pymupdf.Matrix(scale, scale)
            pix = page.get_pixmap(matrix=mat, alpha=False)
            img_path = samples_dir / f"arch{arch_idx:02d}_p{rep_page:03d}.png"
            pix.save(str(img_path))
            entry["sample_image"] = str(img_path)

            # Also crop bottom-right titleblock at higher resolution for the first archetype
            if arch_idx == 1:
                tb_rect = pymupdf.Rect(
                    page.rect.width * 0.65,
                    page.rect.height * 0.65,
                    page.rect.width,
                    page.rect.height,
                )
                tb_pix = page.get_pixmap(matrix=pymupdf.Matrix(2.0, 2.0), clip=tb_rect, alpha=False)
                tb_path = samples_dir / f"arch01_p{rep_page:03d}_titleblock.png"
                tb_pix.save(str(tb_path))
                entry["titleblock_image"] = str(tb_path)

        sample_pages.append(entry)

    elapsed = round(time.time() - t0, 2)
    doc.close()

    return {
        "file": pdf_path.name,
        "path": str(pdf_path),
        "size_mb": round(pdf_path.stat().st_size / (1024 * 1024), 1),
        "total_pages": total_pages,
        "raster_pages": raster_pages,
        "vector_or_text_pages": total_pages - raster_pages,
        "elapsed_sec": elapsed,
        "paper_formats": dict(paper_counter.most_common(10)),
        "titleblock_zones": dict(tb_zone_counter.most_common(10)),
        "disciplines": dict(disc_counter.most_common(20)),
        "top_scales": dict(scale_counter.most_common(15)),
        "top_fonts": dict(font_counter.most_common(10)),
        "total_archetypes": len(sorted_archs),
        "top_archetypes": sample_pages,
        "pages": pages_data,
    }


def write_summary_md(results: list[dict[str, Any]], out_md: Path) -> None:
    lines: list[str] = ["# Resumen de Análisis de Planos PDF\n"]
    for res in results:
        lines.append(f"## {res['file']} ({res['size_mb']} MB · {res['total_pages']} páginas · {res['elapsed_sec']}s)")
        lines.append(
            f"- **Tipo:** {res['vector_or_text_pages']} páginas con texto/vectores | "
            f"{res['raster_pages']} páginas raster/escaneadas"
        )
        lines.append(f"- **Formatos de papel:** {json.dumps(res['paper_formats'], ensure_ascii=False)}")
        lines.append(f"- **Zona de cajetín detectada:** {json.dumps(res['titleblock_zones'], ensure_ascii=False)}")
        lines.append(f"- **Disciplinas / prefijos:** {json.dumps(res['disciplines'], ensure_ascii=False)}")
        lines.append(f"- **Escalas más frecuentes:** {json.dumps(res['top_scales'], ensure_ascii=False)}")
        lines.append(f"- **Fuentes principales:** {json.dumps(res['top_fonts'], ensure_ascii=False)}")
        lines.append(f"- **Arquetipos de laminado detectados:** {res['total_archetypes']} (mostrando top {len(res['top_archetypes'])})\n")

        lines.append("| # | Arquetipo (Papel\\|Orient\\|Cajetín\\|Disc\\|Vistas) | Págs | Muestra | Código muestra |")
        lines.append("|---:|---|---:|---:|---|")
        pages_by_num = {p["page"]: p for p in res["pages"]}
        for a in res["top_archetypes"]:
            sp = pages_by_num[a["sample_page"]]
            code = sp["primary_code"] or "-"
            lines.append(f"| {a['archetype_id']} | `{a['key']}` | {a['count']} | p.{a['sample_page']} | `{code}` |")

        # Show sample titleblock snippets (first 5 unique)
        snippets = []
        seen = set()
        for p in res["pages"]:
            sn = p["tb_snippet"]
            if sn and sn not in seen:
                seen.add(sn)
                snippets.append((p["page"], p["primary_code"], sn))
            if len(snippets) >= 6:
                break
        if snippets:
            lines.append("\n**Muestras de texto en cajetín (zona inferior derecha):**")
            for pg, code, sn in snippets:
                lines.append(f"- p.{pg} (`{code or '-'}`): {sn}")
        lines.append("")

    out_md.write_text("\n".join(lines), encoding="utf-8")


def main() -> int:
    parser = argparse.ArgumentParser(description="Analyze large CAD/BIM sheet PDFs with minimal token footprint.")
    parser.add_argument("input_path", help="PDF file or directory containing PDFs")
    parser.add_argument("--out", default="", help="Output directory (default: <input_dir>/_analysis)")
    parser.add_argument("--render-samples", action="store_true", help="Render 1 PNG sample per top archetype")
    parser.add_argument("--max-samples", type=int, default=8, help="Max archetypes to report/render per PDF")
    parser.add_argument("--dpi", type=int, default=100, help="Target DPI for sample PNGs")
    args = parser.parse_args()

    inp = Path(args.input_path)
    if inp.is_file():
        pdfs = [inp]
        out_dir = Path(args.out) if args.out else inp.parent / "_analysis"
    elif inp.is_dir():
        pdfs = sorted(inp.glob("*.pdf"))
        out_dir = Path(args.out) if args.out else inp / "_analysis"
    else:
        print(f"Path not found: {inp}", file=sys.stderr)
        return 1

    if not pdfs:
        print(f"No PDF files found in {inp}", file=sys.stderr)
        return 1

    out_dir.mkdir(parents=True, exist_ok=True)
    results = []
    for pdf in pdfs:
        print(f"Analyzing {pdf.name} ...", flush=True)
        res = analyze_pdf(pdf, out_dir, args.render_samples, args.max_samples, args.dpi)
        results.append(res)
        # Write per-PDF JSON
        json_path = out_dir / f"{pdf.stem}.analysis.json"
        json_path.write_text(json.dumps(res, ensure_ascii=False, indent=2), encoding="utf-8")
        print(
            f"  Done: {res['total_pages']} pages "
            f"({res['vector_or_text_pages']} text/vec, {res['raster_pages']} raster) "
            f"in {res['elapsed_sec']}s -> {json_path.name}",
            flush=True,
        )

    summary_md = out_dir / "summary.md"
    write_summary_md(results, summary_md)
    print(f"Summary written to: {summary_md}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
