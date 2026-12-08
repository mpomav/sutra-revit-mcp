# Sutra Web Bundle Schema (`v1.0`)

`scio_bi_export` con `operation: "export_web_bundle"` genera una carpeta autocontenida en `%USERPROFILE%\.scio\salidas\web_bundle_<timestamp>\` lista para consumirse desde cualquier visor o micro-app web BIM (costos, carbono, tablero QA, visores IFC/glTF) sin requerir un servidor backend ni exponer Revit.

## Estructura del paquete

```text
web_bundle_<timestamp>/
├── bundle.manifest.json   # Metadatos, conteos y hashes SHA-256 de cada archivo
├── metrados.json          # Filas agregadas de v_bi_fact_takeoff (partida, categoría, nivel, m3/m2/m)
├── elements.json          # Inventario de elementos (element_id, unique_id, categoría, familia, tipo, nivel)
├── qa_findings.json       # Hallazgos de auditoría QA (severity, count, summary)
├── audit_summary.json     # Resumen atribuible de audit_log (commits verificados, usuarios, tools)
└── geometry/              # Opcional: copia verificada de .ifc, .glb, .gltf o geometry.json (vía geometry_path)
```

## Ejemplo de invocación

```json
{
  "operation": "export_web_bundle",
  "model_name": "Torre_A_Estructuras",
  "geometry_path": "C:\\Users\\<you>\\.scio\\salidas\\modelo.glb",
  "output_dir": "torre_a_corte_05"
}
```
