# Receta operativa: CAD de Mobiliario a BIM con Sutra

Protocolo estándar para modelar mobiliario desde planos CAD (DWG/DXF) en Autodesk Revit usando **Sutra — Revit MCP**, optimizado para **alta calidad de entregable**, **trazabilidad CAD→BIM**, **< 10 minutos de ejecución** y **bajo consumo de tokens** (~15–20 solicitudes totales).

---

## Principios de costo y calidad

1. **La palanca de costo es reducir solicitudes (turnos), no acortar respuestas.** Cada solicitud relee el contexto fijo y el historial acumulado. Agrupar lecturas en `scio_code_mode` con `trace_mode: "errors"` (o `"none"`) y usar `compact: true` en lotes evita inflar la caché.
2. **Fuente especializada primero.** Antes de leer la planta arquitectónica general (`1P_ARQ.dwg`), revisar si existen planos dedicados de mobiliario (p. ej. `MB1–MB8 PLANTAS GENERALES_MOBILIARIO.dwg`) que definan códigos, dimensiones y tipos oficiales.
3. **Compuerta de alcance al minuto 1.** Nunca colocar 200 sillas si faltan los escritorios. Cruzar el inventario de bloques CAD contra las familias cargadas **antes** de modelar y preguntar al usuario por las familias faltantes o discrepancias de tamaño (> 15 %).
4. **Trazabilidad obligatoria.** Cada instancia creada debe llevar el código del bloque CAD en `Mark` y la referencia de origen en `Comments` desde el momento de creación.
5. **Seguridad y limpieza.** Tomar snapshot con `scio_change_survey` antes de escribir, verificar choques con `scio_clash_detect` (`Furniture` vs `Walls`) y borrar cualquier vista temporal (`_SUTRA_*`, `_CLAUDE_*`) al cerrar.

---

## Protocolo en 6 pasos

### Paso 1 — Deslinde de fuentes y reconocimiento inicial (1 sola llamada `scio_code_mode`)

En una sola llamada `scio_code_mode` (`read_only: true`, `trace_mode: "none"`), obtener únicamente resúmenes y conteos (nunca listas completas de cientos de elementos ni miles de segmentos CAD):

```javascript
const info = scio.call("scio_project_info", {});
const levels = scio.call("scio_list_levels", {});
const cads = scio.call("scio_cad_inspect", { include_counts: false });
const furnitureTypes = scio.call("scio_catalog_lookup", {
  category: "Furniture",
  include_footprint: true,
  limit: 200
});
const existingByLevel = scio.call("scio_quantity_takeoff", { category: "Furniture" });
const floorsByLevel = scio.call("scio_quantity_takeoff", { category: "Floors" });

return {
  doc: info.title,
  levels,
  cads: cads.cad_instances.map(c => ({
    id: c.id, name: c.name, level: c.level_name, transform_mm: c.transform_mm, layer_count: c.layer_count
  })),
  furniture_types: furnitureTypes.types,
  existing_furniture: existingByLevel,
  floors: floorsByLevel
};
```

> **Regla de nivel:** Verificar siempre en qué nivel están los **pisos (`Floors`)** del nivel objetivo. Es frecuente que el vínculo CAD esté anclado al `Nivel 0` mientras los pisos reales del primer piso estén en `Nivel 1 (+0.75)`.

### Paso 2 — Inventario de bloques CAD y cruce contra catálogo

1. Elegir el vínculo CAD especializado de mobiliario (si existe) o el plano de planta correspondiente.
2. Extraer bloques con `scio_cad_inspect`:
   ```json
   {
     "import_id": 123456,
     "include_blocks": true,
     "layer_name": "MOBILIARIO",
     "max_block_instances": 2000
   }
   ```
   - `scio_cad_inspect` ya entrega `transform_mm` (`origin_mm`, `rotation_deg`, `scale`) y los bloques en coordenadas Revit `[x_mm, y_mm, rot_deg]` con `local_size_mm`.
   - Solo si el DWG no conserva bloques anidados (`total_block_instances == 0`), recurrir al archivo `.dxf` en disco usando `transform_mm.origin_mm` en lugar de calcular desfases a mano.
3. Comparar cada bloque (`local_size_mm`) contra `furniture_types` (`size_mm`, `center_offset_mm`, `placement_type`) obtenidos en el Paso 1 — **sin colocar instancias de prueba**.

### Paso 3 — Compuerta de alcance (preguntar antes de escribir)

Antes de ejecutar cualquier alta masiva, presentar al usuario una tabla compacta:
- **Cubiertos:** bloque CAD → familia Revit, cantidad y diferencia de tamaño si excede ±15 %.
- **Faltantes:** bloques sin familia cargada (especialmente piezas estructurales del espacio: escritorios, módulos de atención, equipos).
- **Decisiones concretas:** pedir ruta de `.rfa` faltantes o aprobación explícita de sustitutos/tolerancias antes de empezar.

### Paso 4 — Snapshot y prueba controlada de zona

1. Correr `scio_change_survey` para registrar el estado previo del modelo.
2. Ejecutar una **zona de prueba** (1 instancia por tipo de familia, o 1 ambiente completo) con `scio_create_elements`:
   - Pasar `rotation_deg`, `mark` (código del bloque CAD, p. ej. `S-1`), `comments` (p. ej. `CAD:1P_ARQ`), `deduplicate_tolerance_mm: 20` y `compact: true`.
   - `scio_create_elements` normaliza automáticamente el desfase Z según `FamilyPlacementType` (sin duplicar la cota del nivel).
3. Capturar la zona de prueba recortada (`scio_capture_view`, `pixel_size: 1200`, `inline_image: true`) **con la capa de mobiliario del CAD visible** para validar posición y orientación real (no solo contra etiquetas de texto).

### Paso 5 — Colocación en lote

Ejecutar el resto de piezas en 1–2 llamadas de `scio_create_elements` (con `dry_run: false`, `deduplicate_tolerance_mm: 20`, `compact: true`) o mediante `scio_execute_plan` / `scio_code_mode` con `trace_mode: "errors"` si el plan excede ~250 ítems.

Ejemplo de ítem en `scio_create_elements`:
```json
{
  "kind": "family_instance",
  "location_mm": [-5876, -6276],
  "level": "Nivel 1",
  "type_id": 456789,
  "rotation_deg": 90,
  "mark": "AR-1",
  "comments": "CAD:1P_ARQ"
}
```

### Paso 6 — QA objetivo y limpieza antes de entregar

1. **Choques:** correr `scio_clash_detect` entre `Furniture` y `Walls` (y mamparas/curtain walls si aplica) para detectar invasiones por familias sobredimensionadas.
2. **Verificación visual:** capturar la planta recortada al área de trabajo (`pixel_size: 1200`, `inline_image: true`).
3. **Conteo final:** verificar con `scio_quantity_takeoff` (`category: "Furniture"`) que el conteo por tipo y nivel coincide con el plan (descontando duplicados del CAD).
4. **Limpieza:** eliminar cualquier vista temporal creada para QA y **no guardar** el archivo sin instrucción explícita del usuario.

---

## Checklist rápido de entrega

- [ ] Fuente especializada (`MB*` / mobiliario) revisada antes que planta general.
- [ ] Alcance completo confirmado con el usuario (sin dejar escritorios/equipos clave fuera sin aviso).
- [ ] Snapshot previo con `scio_change_survey`.
- [ ] Todas las piezas con `Mark` (código CAD) y `Comments` (fuente).
- [ ] Cota Z verificada sobre el nivel de los `Floors`.
- [ ] `scio_clash_detect` (`Furniture` vs `Walls`) ejecutado y reportado.
- [ ] Vistas temporales eliminadas.
