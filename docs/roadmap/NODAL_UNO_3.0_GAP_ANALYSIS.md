# Nodal: Uno 3.0 · Análisis de brechas y plan de entrega

Base: `main` 6b6dfe3 (BIMBRIDGE: Volta 2.5.1). Fuente: [NODAL_UNO_3.0_SCOPE.md](NODAL_UNO_3.0_SCOPE.md).
Estado según el código, sin pruebas nativas. Leyenda: **E** existe · **P** parcial · **A** ausente · **V** condicionado por versión · **N** no documentado por Autodesk.

## 1. Restricciones transversales

| Requisito | Estado | Evidencia en el repo / trabajo |
|---|---|---|
| Contrato común Claude / ChatGPT / Codex | E | MCP stdio (`Bimbridge.Bridge`), perfiles compacto/completo. Mantener. |
| Sin Computer Use ni control de interfaz | P | El producto no usa UI automation. Falta: política explícita en `docs/security` y prueba que impida introducir dependencias de UIA/SendKeys. |
| BIMBRIDGE Assistant retirado | E | Eliminado en 2.3.0. Quedan referencias de texto en `NativeCapabilities.cs` y `SetupCore.cs`: limpiar. |
| Extensión C# sin retransmitir código | E | `recipe.save/run/review`, `exec`. |
| Clasificación de capacidades (E/P/A/V/N) | P | `PowerEngineCapabilityRegistry` y `CapabilityCatalog` tienen estados; añadir los estados del scope y publicarlos en `docs/CAPABILITY_MATRIX.md`. |

## 2. P0 · Bloqueos operativos (Revit / AutoCAD)

| Componente | Estado | Brecha |
|---|---|---|
| `ui.status/dialogs/active_command/resolve_dialog` | E | Responden a petición; no actúan de oficio. |
| `DialogBoxShowing` + `OverrideResult` | P | `DialogMonitor.OnShowing` registra; falta política local ES/EN por ID que responda sin el modelo. |
| `IFailuresPreprocessor` / `IDuplicateTypeNamesHandler` | P | Presentes en partes del add-in; unificar en un preprocesador común por lote con regla del proyecto. |
| Supervisor externo (canal fuera de la cola) | A | Caso B02: la espera expira con 0 ms de ejecución. Requiere canal de estado en el Bridge/AgentHost independiente del `ExternalEvent`, con tiempos cola/ejecución. |
| Estados previos a la conexión | A | Registrar desde `OnStartup` en un anillo persistente. |
| Recuperación verificada + reintento acotado | P | Hay idempotencia/journal (`OperationJournal`, `Reconciliation`); falta comprobar efecto real antes de reintentar tras modal. |
| Aviso de carencias (informe al desarrollador) | A | Nuevo `gap.report` sin modelos ni credenciales. |
| AutoCAD: eventos, `DocumentLock`, `FILEDIA/CMDDIA` con restauración | A | `AcadAddin` no gestiona solicitudes de entrada ni variables. |
| Enrutamiento por anfitrión (B10) | P | Canales separados existen; falta handshake que rechace respuesta del anfitrión equivocado con error tipado. |
| Regiones de plano (2.3) | A / V | `revit.plan_region_edit` = ApiLimitation (Revit 2024). Investigar por versión 2025–2027; alternativa: plantilla de regiones nativas copiables (`ElementTransformUtils.CopyElements`, ya comprobado) + edición de rango local. Crear desde cero puede quedar como carencia abierta. |

## 3. P0 · Navisworks Manage

| Componente | Estado | Brecha |
|---|---|---|
| Export NWC desde Revit | E | `ExportOps.Cad` (requiere exportador). |
| Adaptador `navis` (descubrimiento, arranque, sesión) | A | Proyecto nuevo `Bimbridge.NavisAddin` (.NET Framework, API de Navisworks + Automation), canal propio. |
| Clash Detective (selecciones, matriz, ejecución, resultados) | A | `Autodesk.Navisworks.Api.Clash`; perfil de tolerancias versionado. |
| Evidencia, BCF, HTML/CSV/JSON, NWF/NWD | A | BCF a implementar en Nodal. |
| Retorno al origen | P | `clash.show` existe del lado Revit; falta referencia de origen combinada (UniqueId + ruta de vínculo + handle). |
| Comparación entre revisiones | A | Identidad estable de incidencia. |
| Instalador: detección de Manage/licencia/SDK | A | `Bimbridge.Setup.Core`. |

Requiere en la PC de prueba Navisworks Manage instalado; sin él solo hay compilación y pruebas offline.

## 4. P0 · Integridad y colaboración

| Entregable | Estado | Nota |
|---|---|---|
| Identidad de sesión/documento | P | `Sessions`, `SourceBinding`; falta elegir documento explícito cuando hay varios abiertos. |
| Escritura coordinada (lease) | E | Leases y cola de escritura; añadir revisión de partida. |
| Hold / Live / simulación | E | Mantener; declarar previsualización parcial. |
| Recibos fiables (B04) | P | `WorkflowReceipt`; comprobar condiciones finales del grupo exterior. |
| Eliminaciones (B05) | P | `ChangeLedger` vía `DocumentChanged`; falta índice previo para bajas sin ID. |
| Idempotencia / recuperación | E | Ampliar a tareas entre aplicaciones. |
| ACC: guardar ≠ sincronizar ≠ publicar | P | Separar acciones y evidencia. |
| Autoría en C# con transacciones propias (B07) | P | Propagar actor del agente a `exec`. |
| Relevo con `job_id` / historial diario | P | 2.5.x: handoff, notas, log .md. Falta paquete completo por `job_id` y resumen diario. |

## 5. P0 · Consumo y rendimiento

Catálogo bajo demanda y perfil compacto (E), caché por documento (P: falta invalidación por revisión/vínculo), referencias `$conjunto` persistentes (A), respuestas por diferencias (P), trabajos asíncronos unificados (P), cierre de auditoría (A). Métricas: añadir tokens/bytes, p50/p95 y caché fría/caliente al harness `docs/performance`.

## 6. P1 · Producción

Ya hay base en Volta 2.x para DWG (bloques dinámicos, OLE, vectores, comparación), CAD→Revit, familias, cableado, QC visual (Glass) y Change Lens. Brechas principales: correspondencia CAD–BIM con error residual, transferencia entre proyectos con conflictos previos, diferencias de familia al recargar (B08), legibilidad de etiquetas de vínculo (B09), recibo específico de Revision Cloud Paint (B12), perfiles de estándares versionados por proyecto.

## 7. Pendientes de versiones anteriores que entran en 3.0

Paridad con el MCP oficial de Autodesk: soporte Revit 2027, export gbXML, Sheet Collections, Isolate Annotations, modo de permisos por flag (solo lectura / estable). Rebrand completo a **Nodal** (repo, instalador, ribbon, logo aprobado) y cambio de licencia a código cerrado antes de la salida pública; las versiones ≤ 1.2.0 siguen bajo GPL.

## 8. Plan de entrega

| Fase | Contenido | Verificación posible sin PC |
|---|---|---|
| U1 | Contrato común, supervisor externo, política local de diálogos, aviso de carencias, métricas | Pruebas unitarias + simulación de cola bloqueada |
| U2 | Adaptadores Revit/AutoCAD autónomos, regiones de plano por versión, FILEDIA/CMDDIA | Compilación 2022–2027; nativo pendiente |
| U3 | `Bimbridge.NavisAddin` + `navis.run` y pasos | Compilación contra SDK; nativo con Manage |
| U4 | Identidad de incidencias, comparación, relevo por `job_id` | Offline completo |
| U5 | P1 de producción, estándares, paridad Autodesk, rebrand y licencia | Offline + nativo |

Regla de cierre: toda acción que aún obligue a abrir un menú, cerrar un cuadro, seleccionar, pulsar Finalizar o preparar Navisworks a mano queda listada como cobertura pendiente en `docs/CAPABILITY_MATRIX.md`.
