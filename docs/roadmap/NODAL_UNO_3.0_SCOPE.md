# Nodal: Uno · BIMBRIDGE 3.0

> Documento rector de **Nodal: Uno (3.0)**, la salida oficial. Los nombres de cliente y de proyecto se anonimizaron (Proyecto A–E). Análisis de brechas y plan de entrega: [NODAL_UNO_3.0_GAP_ANALYSIS.md](NODAL_UNO_3.0_GAP_ANALYSIS.md).
## Scope of Work oficial · salida pública de Nodal · Desarrollo de producto

**Solicitante** · Cliente de producción (anonimizado)  
**Destinatario** · Equipo de desarrollo de Nodal  
**Fecha** · 17 de diciembre de 2026  
**Referencia** · BIMBRIDGE 2.5.0 Volta · Revit 2025 · AutoCAD 2027 · Navisworks Manage

## 1. Encargo

Queremos que **Nodal: Uno** pueda completar un encargo de Revit, AutoCAD o Navisworks sin tomar el control de la pantalla. El usuario debe poder seguir trabajando en otra ventana. El agente debe poder desconectarse y otro agente autorizado debe poder continuar con el identificador del trabajo.

Hay dos entregables prioritarios.

1. **Resolución autónoma de bloqueos.** Si Revit o AutoCAD quedan esperando una respuesta, Nodal debe detectar qué ocurre, resolver o cerrar el diálogo, liberar la operación y continuar desde el último paso válido. Incluye bloqueos que ya estaban presentes al conectar.
2. **Detección integral de interferencias (clash detection) en Navisworks Manage.** Desde una sola solicitud, Nodal debe preparar los modelos, federarlos, definir y ejecutar las pruebas de interferencias, documentar los resultados, localizar los elementos de origen y actualizar el análisis después de las correcciones. No debe quedar ningún paso operativo que requiera manejar la interfaz.

La prioridad transversal es **reducir los tokens y el tiempo por encargo completo**, conservando calidad, trazabilidad y control sobre los cambios. Mantener la visión de BIMBRIDGE como puente entre aplicaciones y agentes externos. Retirar BIMBRIDGE Assistant de la solución, sus dependencias y el instalador.

**Límite de este encargo.** Este documento define el alcance de desarrollo. No autoriza pruebas, ejecución sobre proyectos del cliente, instalación de componentes, cambios en modelos ni sincronizaciones. Los casos citados son antecedentes y los criterios de cierre describen el resultado esperado para una fase posterior.

### Restricciones de arquitectura

- Mantener un contrato común para Claude, ChatGPT y Codex. No depender de un proveedor, una conversación ni una memoria privada del agente.
- Excluir Computer Use de OpenAI y Anthropic, BIMBRIDGE Operator y cualquier sustituto que controle la interfaz. Esto incluye clics, teclas simuladas, OCR de ventanas, automatización de controles de escritorio y macros de pantalla, incluso si el usuario no las ve.
- Utilizar API y SDK, eventos de aplicación, procesos de automatización, comandos documentados y archivos estructurados. Admitir imágenes y PDF obtenidos por exportación nativa para revisar entregables. Mantener el flujo independiente del foco de ventana, resolución, zoom e idioma.
- Conservar la extensión mediante C# para casos especiales. El agente debe poder solicitar una operación habitual sin escribir ni transmitir su implementación en cada ocasión.
- Distinguir entre capacidades **existentes, parciales, ausentes, condicionadas por versión y no documentadas**. Ampliar las que ya funcionan. Los nombres de comandos nuevos que aparecen aquí son propuestas de interfaz.

## 2. P0 · Resolver cualquier bloqueo operativo de Revit y AutoCAD

### 2.1 Qué falta cubrir

En Volta ya existen `ui.status`, `ui.dialogs`, `ui.active_command` y `ui.resolve_dialog`. Necesitamos que la recuperación funcione de oficio, incluso si el hilo que procesa las llamadas está esperando una respuesta. El agente no debería tener que preguntar repetidamente si la aplicación está libre.

| Situación | Comportamiento requerido |
|---|---|
| Avisos informativos, selección por ID, mensajes encadenados o confirmaciones conocidas | Responder con la opción apropiada, cerrar cada aviso y continuar la petición pendiente una sola vez. |
| Comando de colocación, selección, solicitud de punto, atributo o archivo | Proporcionar la entrada por API. Cuando corresponda, cancelar el comando propio y retomar la operación por una vía no interactiva. |
| Boceto, familia, grupo, edición in situ o comando inconcluso | Reconocer el modo y a quién pertenece. Finalizar la operación propia si está completa o cancelarla sin perder cambios del usuario. |
| Tipos duplicados, números de hoja, fallos de regeneración o conflictos de carga | Prevenir entradas inválidas, comparar definiciones, aplicar la regla del proyecto y resolver o revertir el lote afectado. |
| Archivos existentes, rutas, fuentes, vínculos o XREF faltantes | Resolver referencias, usar destinos autorizados y versionados e identificar exactamente qué contenido no pudo cargarse. |
| Ventanas auxiliares, espera de cálculo o regeneración prolongada | Distinguir disponibilidad de lectura, escritura y exportación. Evitar cerrar ventanas que no bloquean el trabajo. |
| Proceso colgado, caída, pérdida de conexión o respuesta tardía | Reconectar al proceso y documento correctos, comprobar el resultado anterior y reanudar sin duplicar operaciones. |
| Bloqueo de propiedad, licencia, autenticación o permiso | Conservar el progreso y continuar las tareas independientes. Exponer la condición precisa y reanudar cuando se resuelva. |

### 2.2 Componentes a desarrollar

1. **Supervisor externo con diagnóstico independiente.** Mantener un canal de estado aunque la cola principal esté bloqueada. Distinguir conexión perdida, aplicación ocupada, ventana modal, modo de edición, espera de entrada, tarea en Hold y respuesta caducada. Informar cuánto tiempo se pasó en cola y cuánto ejecutando.
2. **Adaptador residente por aplicación.** Instalar manejadores desde el arranque, registrar estados previos a la conexión del agente y correlacionar cada bloqueo con aplicación, versión, proceso, documento, tarea y propietario. Respetar el contexto de ejecución admitido por cada API.
3. **Política de respuesta local.** Identificar cada diálogo por ID, evento, comando y opciones válidas. Incluir idiomas español e inglés. Resolver los casos conocidos sin llamar al modelo de lenguaje. Verificar que el diálogo sigue siendo el mismo antes de responder.
4. **Recuperación automática.** Confirmar que el modal desapareció, el comando terminó y el documento conserva su identidad. Consultar el efecto real de la operación antes de reintentar. Limitar los reintentos por causa y evitar bucles. Reiniciar únicamente procesos desechables creados por Nodal y recuperables desde un punto guardado.
5. **Aviso de carencias.** Si una operación aún exige pantalla, informar de inmediato al agente y al usuario. Registrar aplicación, versión, comando, evento o diálogo, causa, vía intentada, resultado y función pendiente de implementar. Generar un resumen para el desarrollador sin adjuntar modelos ni credenciales.

**Revit.** Integrar [DialogBoxShowing](https://help.autodesk.com/cloudhelp/2026/ENU/Revit-API-MainReference/files/html/cb46ea4c-2b80-0ec2-063f-dda6f662948a.htm) y [OverrideResult](https://help.autodesk.com/cloudhelp/2026/ENU/Revit-API-MainReference/files/html/49ba2725-74c9-02b3-4321-eac1f2295bd3.htm) donde sean aplicables. Incorporar [gestión de fallos](https://help.autodesk.com/cloudhelp/2024/ENU/Revit-API/files/Revit_API_Developers_Guide/Advanced_Topics/Failure_Posting_and_Handling/Revit_API_Revit_API_Developers_Guide_Advanced_Topics_Failure_Posting_and_Handling_Handling_Failures_html.html), `IFailuresPreprocessor` y `IDuplicateTypeNamesHandler`. Diferenciar la aceptación de un comando en la cola de la finalización de su trabajo. Evitar operaciones que dependan de que el usuario complete un boceto tras [PostCommand](https://help.autodesk.com/cloudhelp/2025/CHS/Revit-API/files/Revit_API_Developers_Guide/Advanced_Topics/Revit_API_Revit_API_Developers_Guide_Advanced_Topics_Commands_html.html).

**AutoCAD.** Utilizar [eventos de aplicación](https://help.autodesk.com/cloudhelp/2022/ENU/OARX-DevGuide-Managed/files/GUID-4BD5D384-5448-4D19-9023-DA12A55FAEF0.htm), [eventos de documento](https://help.autodesk.com/cloudhelp/2027/ESP/OARX-DevGuide-Managed/files/GUID-F432E285-8B94-4ACD-A186-89E1218DEC07.htm) y [bloqueos de documento](https://help.autodesk.com/view/OARX/2027/ENU/?guid=GUID-A2CD7540-69C5-4085-BCE8-2A8ACE16BFDD) según el contexto. Resolver solicitudes de entrada, terminaciones y cancelaciones. Priorizar operaciones directas en la base de datos. Si hay que cambiar `FILEDIA` o `CMDDIA`, restaurar sus valores originales incluso tras un fallo.

**Límite técnico y de autoridad.** El objetivo es cubrir todos los bloqueos. La documentación de eventos citada no garantiza una respuesta programática para cada cuadro de terceros ya abierto. Cuando un cuadro no admita respuesta programática, diseñar una ruta que lo evite o aislar la operación en un proceso propio recuperable. Si aún exige intervención, conservarlo como carencia abierta. Nunca descartar trabajo ajeno, aceptar indiscriminadamente advertencias, saltarse Hold, sincronizar o sobrescribir por el mero hecho de desbloquear.

### 2.3 Caso prioritario de Revit · Regiones de plano

En Proyecto A, E03 y E04, se pudo iniciar Región de plano, pero dibujar y finalizar el rectángulo requirió Computer Use. La copia posterior de una región existente sí se pudo hacer por API.

Incluir creación desde un rectángulo, polígono o conjunto de elementos con margen, copia entre vistas, edición del rango local, consulta y eliminación. Resolver también el caso de un proyecto sin región previa. Contemplar una plantilla de regiones nativas reutilizables cuando la versión de la API lo requiera. Identificar las limitaciones de modificación de contornos por versión.

**Resultado esperado en el caso de la TV.** Conservar las salidas de fuerza y datos en losa de cielo, sus conectores y sus llamadas en las vistas 592456 y 592475. El cambio de visibilidad debe quedar limitado a las regiones. Mantener el corte general de 1 200 mm. Los antecedentes identifican el toma sustituido 872602, el actual 874150 y la salida de datos 862538. Documentar esa equivalencia para que otro agente pueda retomar el trabajo.

## 3. P0 · Integración completa de Navisworks Manage

### 3.1 Adaptador propio

Desarrollar un adaptador `navis` con la misma facilidad de acceso que `acad` y `revit`. Debe descubrir instalaciones y documentos, negociar versiones, iniciar o conectar una instancia, abrir y cerrar archivos, gestionar trabajos y devolver resultados estructurados. Separar canales por aplicación, proceso y sesión. Una respuesta de otro anfitrión nunca debe aceptarse como válida.

El objetivo es [Clash Detective de Navisworks Manage](https://help.autodesk.com/cloudhelp/2027/ENU/Navisworks-Clash-Detective/files/GUID-36D9904E-12F3-4F82-8DD3-C2103DB0BC29.htm). Distinguir la instalación de Manage, la disponibilidad de licencia, el SDK y los exportadores NWC. Tener el exportador instalado por sí solo no acredita que pueda ejecutarse Clash Detective.

Utilizar [Automation y un complemento .NET de Navisworks](https://aps.autodesk.com/developer/overview/navisworks-api) para realizar las operaciones dentro del anfitrión. Considerar los [parámetros de arranque documentados](https://help.autodesk.com/cloudhelp/2023/ENU/Navisworks-Quick-Start/files/GUID-3891FB9F-7BF1-4510-A1EE-121E975C0ACE.htm) como `-NoGui`, `-ExecuteAddInPlugin` y `-Exit` según la versión y el tipo de trabajo. La condición obligatoria es autonomía sin control de pantalla. Una instancia con ventana gestionada íntegramente por API sigue siendo válida si alguna función requiere contexto gráfico.

El instalador debe detectar versiones compatibles, registrar los adaptadores y declarar las dependencias que falten. Si el agente pide trabajo en Navisworks, Nodal debe poder arrancarlo sin pedir que alguien abra el programa, el archivo o el panel de interferencias.

### 3.2 De la solicitud al informe final

| Fase | Trabajo que Nodal debe asumir de forma autónoma |
|---|---|
| 01 · Alcance | Identificar el proyecto, nivel, zona, disciplinas y revisiones. Diferenciar modelo abierto con cambios locales, central y versión publicada. Permitir usar un NWF existente o crear uno desde cero. |
| 02 · Preparación | Obtener RVT, DWG, IFC, NWC u otras entradas compatibles. Desde Revit, preparar la vista de coordinación sin alterar las láminas y [exportar NWC](https://help.autodesk.com/cloudhelp/2026/ENU/Revit-API-MainReference/files/html/1b9538a9-a76b-0a40-2aed-e02f6974a43a.htm) con propiedades y referencias recuperables. Resolver XREF y vínculos. Evitar incorporar dos veces un mismo modelo. |
| 03 · Federación | Abrir, anexar, sustituir y refrescar modelos. Registrar unidades, coordenadas, rotación, elevación y transformaciones de cada instancia. Comparar puntos de control y niveles. Si la alineación es dudosa, separar la incidencia antes de emitir conclusiones. |
| 04 · Selecciones | Crear y actualizar conjuntos de búsqueda y selección por modelo, disciplina, categoría, sistema, familia, nivel, zona y parámetros. Registrar el número esperado, cargado, oculto, excluido y evaluado por grupo. |
| 05 · Matriz | Crear, editar, importar y reutilizar pruebas con sus dos selecciones, tolerancias en unidades explícitas, geometría, reglas de exclusión y responsable. Conservar pruebas y decisiones existentes del coordinador. |
| 06 · Ejecución | Ejecutar una prueba, una disciplina o toda la matriz. Informar progreso, permitir cancelación y reanudación. Distinguir prueba completa, omitida, obsoleta, parcial o fallida. |
| 07 · Resultados | Extraer ambos objetos, punto del conflicto, distancia o penetración cuando esté disponible, unidad, modelo, nivel, zona, sistema y fuente. Separar resultados brutos de incidencias agrupadas. |
| 08 · Gestión | Agrupar y desagrupar por causa, elementos, zona o proximidad. Mantener responsable, prioridad, comentarios, estado nativo, excepciones y justificación. Conservar resultados y asignaciones existentes al actualizar. |
| 09 · Evidencia | Generar automáticamente vistas guardadas, encuadre 3D, sección local y contexto, con los dos elementos diferenciados. Renderizar mediante API. Restaurar visibilidad, aislamiento y punto de vista tras documentar. |
| 10 · Retorno al origen | Desde una incidencia, localizar y seleccionar en Revit o AutoCAD los objetos exactos, incluidos vínculos repetidos. Poder crear una vista 3D recortada en Revit cuando esté autorizado. |
| 11 · Corrección | Preparar una propuesta con impacto en hospedaje, conectores, circuitos y documentación. Aplicar únicamente cambios autorizados en el modelo de origen. Reexportar lo modificado y refrescar la federación. |
| 12 · Comparación | Repetir las pruebas afectadas y comparar revisiones. Señalar nuevas, persistentes, reabiertas, resueltas y no comparables. Una entrada ausente no puede resolver artificialmente una incidencia. |
| 13 · Entrega y cierre | Guardar resultados, federación e informes. Incluir dependencias, manifiesto y registro de incidencias. Cerrar archivos y procesos propios y liberar recursos, sin cerrar sesiones ajenas. |

**Referencias de implementación.** Autodesk documenta el [flujo de Clash Detective](https://help.autodesk.com/cloudhelp/2026/ENU/Navisworks-Clash-Detective/files/GUID-69869C23-A4A9-4FB0-A4F8-7E1E4F3A7970.htm), las [selecciones mediante conjuntos](https://blog.autodesk.io/create-clash-selection-with-selection-set/) y la [configuración de tipos de geometría](https://blog.autodesk.io/setting-multiple-primitivetypes-for-clash-testing-via-navisworks-api/). Registrar expresamente las selecciones A y B. Según la [configuración de selección de Autodesk](https://help.autodesk.com/cloudhelp/2026/ENU/Navisworks-Clash-Detective/files/GUID-F72265A1-A934-4533-9377-87DC3DB1519A.htm), los elementos ocultos quedan fuera de las pruebas y una prueba de holgura también puede incluir intersecciones. Evitar dobles conteos y falsos informes de cero conflictos.

### 3.3 matriz inicial de referencia

| Grupo A | Grupo B | Qué distinguir |
|---|---|---|
| Cajas de desconectadores | Pilares, muros, vigas, equipos y ductos | Intersección física, proximidad y espacio de acceso. |
| Soportes en toda su altura | Estructura, losas, tuberías, aislamiento y ductos | Contacto previsto en la cara de anclaje, penetración de viga, soporte corto o apoyo en un elemento incorrecto. |
| Bandejas, uniones y conduits físicos | HVAC, incendio, arquitectura y estructura | Cruce real, espacio de montaje, aislamiento y volumen reservado. |
| Luminarias, detectores y equipos de cielo | Losa, cielo, luminarias, ductos, tuberías y rociadores disponibles | Empotramiento previsto, orientación incorrecta, invasión del equipo y espacio de mantenimiento. |
| Tomas, datos, paneles y previstas | Muros, acabados, carpintería, perfiles, losas y columnas | Alojamiento válido, equipo flotante, equipo enterrado o cara de atención obstruida. |
| Cada disciplina y sus referencias | Sí misma y el resto de la federación | Duplicados reales, importaciones repetidas, conflictos internos y elementos pertenecientes al mismo montaje. |

Implementar intersección física, intersección conservadora cuando proceda, holgura y duplicados. Los controles de hospedaje, orientación, alcance de un soporte y volúmenes de servicio pueden necesitar geometría adicional en el adaptador de origen. Declarar qué motor produjo cada hallazgo. Los símbolos, etiquetas y cables de representación 2D se auditan en documentación y se excluyen del análisis de sólidos.

Las tolerancias y excepciones estarán en un perfil versionado por proyecto. Una excepción debe limitarse al contacto, par de elementos o regla que la justifica. Permitir distinguir caja y soporte aunque pertenezcan a una misma instancia. No excluir una familia completa porque parte de ella toque su hospedaje.

**Ejemplo de Proyecto A E07.** El alcance de coordinación registrado fue de 18 desconectadores con sus soportes. La duda sobre el equipo 861447 frente al pilar 188141 ilustra por qué hace falta informar distancias. El cierre R2 de Revit registró 102,59 mm después de desplazar la caja 100 mm. También hubo antecedentes de soportes de UE-2.7 y UE-2.5 en vigas, INY-01 en muro e INY-03 junto al aislamiento de una tubería. Una caja libre no garantiza que el soporte completo esté libre. Los 50 mm considerados en esa revisión son una referencia de proyecto pendiente de validación, sin carácter de norma general.

### 3.4 Identidad, seguimiento y entregables

- **Referencia de origen.** Combinar identidad del modelo, ruta de instancias vinculadas, `UniqueId` de Revit o identidad del DWG y `handle`, más ID local legible. Conservar transformaciones y versión de origen. Si el exportador omite identificadores, generar un índice auxiliar al exportar y marcar asociaciones inciertas.
- **Incidencia estable.** Relacionar regla, par de objetos y zona de contacto. Permitir más de un choque entre los mismos elementos. Mantener separada la revisión del modelo para comparar iteraciones. Conservar el ID nativo si existe y documentar sustituciones de elementos.
- **Estados.** Mantener los [estados nativos de Navisworks](https://help.autodesk.com/cloudhelp/2026/ENU/Navisworks-Clash-Detective/files/GUID-FCC9E5E1-2717-48D2-8DBE-2055CF2DC61E.htm) separados de la clasificación entre revisiones. Ejecutar una prueba no equivale a aprobar una excepción. Conservar autor, comentario, fecha y alcance de cada aprobación.
- **Paquete.** Entregar NWF con referencias resolubles y sus archivos de coordinación, NWD cuando se solicite, incidencias JSON y CSV, informe legible HTML o PDF e intercambio BCF con vistas cuando corresponda. Si un formato requiere conversión propia, incluirla en Nodal. Distinguir [NWC, NWF y NWD](https://help.autodesk.com/cloudhelp/2026/ENU/Navisworks/files/GUID-C6936A0B-1597-4880-83F9-7041894A4204.htm) y documentar qué se puede reabrir y actualizar.
- **Cobertura.** Un informe debe separar conflictos detectados de geometría ausente, selecciones vacías, referencias desactualizadas, pruebas pendientes y elementos sin correspondencia. Mostrar «sin interferencias detectadas» solo para el alcance efectivamente ejecutado.

### 3.5 Interfaz de agente propuesta

La operación principal `navis.run` debe completar todo el flujo solicitado. Los pasos también deben ser accesibles por separado para continuar, investigar o reparar una fase sin repetir el trabajo completo.

```json
{
  "operation": "navis.run",
  "project": "Proyecto A",
  "scope": "N800",
  "sources": ["$ELE", "$ARQ", "$HVAC", "$INC"],
  "matrix": "CLIENTE.coordinacion.v1",
  "baseline": "last_complete",
  "source_edits": false,
  "sync": false,
  "outputs": ["nwf_package", "json", "csv", "html", "bcf"],
  "response": "summary_and_exceptions"
}
```

Los alias se resuelven contra el registro del proyecto. El agente recibe `job_id`, fase, cobertura, conteos, bloqueos y referencias a entregables. El detalle se consulta por incidencia. Las operaciones específicas deben cubrir sesión, exportación, federación, conjuntos, matriz, ejecución, resultados, vistas, asignación, retorno al origen, comparación, informe y cierre.

## 4. P0 · Integridad, recuperación y colaboración entre agentes

| Entregable | Alcance funcional |
|---|---|
| Identidad de sesión | Negociar aplicación, proceso, versión, generación de sesión, documento, GUID de proyecto y revisión. Resolver referencias al reconectar. Evitar elegir el documento activo por defecto cuando hay varios abiertos. |
| Escritura coordinada | Un escritor por documento con reserva temporal, caducidad y revisión de partida. Permitir lecturas consistentes y trabajo paralelo en otras fuentes. Si cambia el documento durante el encargo, informar de la diferencia antes de escribir. |
| Hold, Live y simulación | Respetar el modo elegido. Preservar la cola, mostrar dependencias y permitir aplicar o descartar por lote. Poder previsualizar sin perder cambios locales previos mediante análisis sin escritura o copia aislada. Declarar cuándo la previsualización sea parcial. |
| Recibos fiables | Distinguir validación, simulación, confirmación, reversión, resultado parcial e incierto. Esperar el resultado del grupo exterior y comprobar las condiciones finales. Separar cambios temporales, efectivos y persistidos. |
| Eliminaciones y reemplazos | Registrar IDs, identidad estable, categoría, tipo, propietario y relaciones anteriores. Mantener un índice previo y reconciliarlo con [DocumentChanged de Revit](https://help.autodesk.com/cloudhelp/2025/DEU/Revit-API/files/Revit_API_Developers_Guide/Advanced_Topics/Events/Database_Events/Revit_API_Revit_API_Developers_Guide_Advanced_Topics_Events_Database_Events_DocumentChanged_event_html.html), incluyendo deshacer y rehacer. Identificar bajas indirectas o de causa desconocida y conservar el mapa anterior → nuevo. |
| Recuperación | Clave de idempotencia por operación, puntos de recuperación, comparación y restauración selectiva. Reutilizar el recibo al recibir la misma petición. Evitar repetir una escritura tras un tiempo de espera incierto. Documentar la compensación si una tarea entre aplicaciones queda parcial. |
| ACC | Separar modificación local, guardado, sincronización y publicación. Registrar central de destino y evidencia de cada acción. No inferir quién sincronizó a partir del usuario activo o de `IsModified=false`. |
| Autoría y relevo | Mantener actor iniciador, agente ejecutor, usuario de Autodesk, identificador de encargo, lote, operación, versiones, hora, revisión anterior y posterior, advertencias y archivos. Conservar la autoría en C# con transacciones propias. Admitir actor desconocido cuando no haya evidencia. |
| Historial de trabajo | Ofrecer un resumen diario por proyecto, archivo, lámina, cambio y responsable. Separar lo realizado, pendiente, revertido, guardado y sincronizado. Permitir exportar el historial para otra persona o agente. |

**Relevo mínimo.** Con un `job_id` y autorización sobre el proyecto, Claude o Codex debe poder obtener objetivos, decisiones, fuentes, último paso confirmado, cambios, incidencias, archivos y siguiente paso permitido. El relevo debe sobrevivir al cierre del chat y al reinicio del anfitrión. Las decisiones profesionales pendientes conservan su autor y su estado.

## 5. P0 · Optimización del consumo y rendimiento

1. **Catálogo bajo demanda.** Publicar solo capacidades relevantes para la aplicación, versión y tarea. Recuperar esquemas completos cuando se soliciten.
2. **Caché incremental.** Mantener índices por documento, revisión, tipo, instancia, vista, vínculos y dependencias. Invalidar ante edición, recarga, reversión, sincronización o cambio de transformación. Reutilizar geometría común sin perder diferencias de instancia.
3. **Referencias persistentes.** Reutilizar conjuntos como `$luminarias` o `$circuitos_E07` entre operaciones y agentes. Resolver el contexto internamente y detectar referencias caducadas.
4. **Respuestas compactas.** Devolver por defecto totales, excepciones, advertencias y referencias a evidencia. Permitir selección de campos, paginación y diferencias desde la última revisión. Guardar geometría, imágenes y registros extensos fuera del chat.
5. **Lotes y recetas.** Reutilizar operaciones parametrizadas, revisadas y versionadas. Agrupar escrituras compatibles y regenerar solo cuando lo requieran las dependencias. Ejecutar cálculos independientes fuera del hilo de aplicación sin acceder a objetos del SDK desde contextos inválidos.
6. **Trabajos asíncronos.** Unificar avance, notificación, cancelación, reanudación y resultado. Evitar consultas continuas mientras el programa trabaja. Reprocesar solo documentos, reglas, vistas o conjuntos afectados.
7. **Cierre de auditoría.** Distinguir bloqueantes, observaciones técnicas y preferencias gráficas. Una observación aceptada no debe abrir otra ronda mientras no cambie su causa. No volver a analizar una lámina completa por el movimiento aislado de una etiqueta si se puede acotar el impacto.

**Indicadores para desarrollo.** Registrar tokens de entrada y salida cuando el cliente los exponga, bytes transferidos en el resto de los casos, llamadas por tarea, tiempos de cola y ejecución, percentiles p50 y p95, regeneraciones, memoria, reintentos, intervenciones manuales y errores omitidos. Diferenciar caché fría y caliente. Comparar con 2.5.0 solo en operaciones equivalentes y con el mismo alcance. Para Navisworks establecer una línea base propia. El ahorro no debe ocultar errores ni reducir cobertura.

## 6. P1 · Carencias de producción que debe cubrir la versión

Estas solicitudes consolidan el trabajo de Proyecto A, Proyecto B, Proyecto C, Proyecto D y Proyecto E. Parte del catálogo ya existe en Volta. La tarea de desarrollo es cerrar las diferencias funcionales y de fiabilidad.

### 6.1 Revit y AutoCAD

| Área | Capacidad requerida |
|---|---|
| Comunicación | Adaptadores independientes por aplicación y proceso, incluso con varias versiones y dibujos abiertos. Recuperar modelo, presentación, selección y referencias sin confundir el canal de AutoCAD con Revit. |
| Lectura de DWG | Resolver nombres efectivos de bloques dinámicos como `*U290`, atributos, visibilidad, geometría anidada, escalas, giros, centro visible, inserción, capas, colores y duplicados. Incluir espacio modelo, presentaciones y XREF. |
| Correspondencia CAD–BIM | Unidades, transformación, rotación, reflexión, puntos de control y error residual. Conservar relación entre bloque e instancia. Comparar revisiones, identificar ambigüedades, preservar ajustes locales y actualizar únicamente los cambios aceptados. |
| Conversión eléctrica | Interpretar arcos, polilíneas, derivaciones, marcas, flechas, identificadores y conectividad. Conservar textos y referencias. Diferenciar cruce gráfico de conexión, y marcar decisiones ambiguas. |
| Tablas y portadas | Extraer tablas CAD y Excel incrustado mediante OLE, trasladar símbolos, unifilares y detalles como vectores editables donde sea posible. Recortar cajetines de PDF sin alterar escala. Indicar cualquier rasterización necesaria. |
| Transferencia entre proyectos | Comparar dependencias, familias, tipos, hospedajes, sistemas, referencias de cotas, cables, vistas, láminas y posiciones. Conservar cambios del destino y presentar los conflictos antes de reemplazar información. |

### 6.2 Familias, sistemas eléctricos y coordinación 3D

- **Biblioteca de familias.** Indexar RFA, familias cargadas y proyectos de referencia por versión, fabricante, modelo, dimensiones, hospedaje, parámetros, conectores y representación. Priorizar reutilizar, después adaptar y por último crear. Conservar la referencia de origen.
- **Editor paramétrico.** Geometría, vacíos, restricciones, planos de referencia, materiales, subcategorías, familias anidadas, fórmulas, parámetros de tipo e instancia, conectores MEP y asociación a cargas. Conservar información de compra y campos pendientes sin inventar datos.
- **Recarga de familias.** Mostrar diferencias por tipo, valores de visibilidad, parámetros y conectores antes y después. Proteger tipos no editados, confirmar geometría física en Fino y simbología en Bajo y Medio según vista. Mantener contornos, rellenos y textos GFCI, AP, BE, S1 y potencias al rotar o cambiar de escala.
- **Alojamiento.** Resolver caras de elementos locales y vinculados, orientación, centro, distancia a acabado e inserción en muro, perfil, mueble, piso o losa de cielo. Detectar equipos invertidos, flotantes, ocultos dentro del anfitrión o con símbolos visibles en 3D.
- **Cableado.** Comprobar por separado circuito lógico, conector físico, continuidad visual y llegada al contorno del símbolo. Ajustar curvas, vértices, giros y extremos conservando conexiones nativas. Evitar cables fantasma y líneas de detalle que simulen conexiones.
- **Retornos y etiquetas.** Flecha nativa hacia el tablero, curvatura, marcas de conductores y rótulo tablero–circuito vinculado. Si una versión obliga a usar texto auxiliar, mantener la referencia y advertir al cambiar el circuito.
- **Tableros y controles.** Reasignar sin perder conexiones. Comparar número, posición, polos, tensión, miembros, espacios, cargas y balance. Propagar renombres como TP → TA y TS → TB únicamente en el proyecto correspondiente. Distinguir relación nativa de apagadores y termostatos, asociación gráfica y dato pendiente.
- **Información de ingeniería.** Diferenciar datos confirmados, inferidos, provisionales y predeterminados por Revit. En E07 los 0 VA, la protección predeterminada de 20 A y la tensión supuesta de ventilación no constituyen aprobación de diseño.

### 6.3 Documentación y calidad gráfica

- **Legibilidad a escala de impresión.** Detectar colisiones de textos, cotas, símbolos, cables y directrices, extremos truncados, notas fuera del recorte y diferencias entre la vista y el PDF. Evaluar con grosores efectivos. Corregir primero las anotaciones y conservar la geometría del modelo.
- **Etiquetas de vínculos.** Resolver el equipo visible, su contorno y la punta real de la directriz. Una asociación interna válida puede seguir siendo confusa en papel.
- **Cotas y elevaciones.** Referencias al acabado, centro real de familias y piso terminado. Separar cadenas y textos. Generar cortes orientados al anfitrión y conservar referencias tras sustituciones.
- **Láminas y leyendas.** Calcular área útil, márgenes, cajetín, escala, títulos y líneas de descripción. Generar leyendas con la misma simbología y especificaciones de las familias usadas. Gestionar visibilidad de anotaciones y categorías de vínculos por vista.
- **Revisiones.** Relacionar comentarios nativos de PDF y marcas gráficas con cambios. En Revision Cloud Paint informar vista, objetos afectados, área, color, duración y mecanismo aplicado. Diferenciar nube nativa, superposición temporal y cambio de modelo. Permitir limpiar únicamente la revisión propia.
- **Estándares del cliente.** Perfiles versionados por proyecto con plantillas, filtros, colores, pesos, patrones, familias, etiquetas, cotas y exportación. Mantener excepciones por lámina. Conservar la revisión visual como capacidad modular e independiente del agente.
- **Entregas.** PDF por hoja, color, tamaño real, zoom 100 % y vectores donde sea posible. DWG editable con nomenclatura definida, referencias resueltas y archivos auxiliares identificados. Empaquetar versiones, registrar faltantes y distinguir archivo generado de entrega completa.

## 7. Registro de antecedentes para el desarrollador

Usar estos casos para entender la necesidad. No todos corresponden a uso de Computer Use ni todos demuestran una carencia de la versión actual.

| Ref. | Antecedente documentado | Implicación para Claude |
|---|---|---|
| B01 | `ui.status` informó bloqueo por una ventana `…Monitor` sin texto mientras las consultas de documentos seguían respondiendo. | Distinguir indicio de bloqueo y disponibilidad por operación. No cerrar una ventana auxiliar por su título. |
| B02 | En Proyecto A quedó abierto «ID de elemento de selección» para 604036. Se agotó la espera de 5 s con 0 ms de ejecución en Revit. | Necesidad de un canal de recuperación independiente de la misma cola bloqueada. |
| B03 | Las regiones de plano E03 y E04 requirieron interacción de pantalla para dibujar y terminar el boceto. | Cubrir el ciclo completo, incluida la primera región del proyecto. |
| B04 | En Proyecto B y en un antecedente de E07 hubo discrepancias entre el recibo de una reversión y el estado final del modelo. | Informar el resultado del grupo exterior y comprobar las condiciones finales. |
| B05 | El recibo R2-4 `7d2119dfcc874c8ea3dd13fba7edb5c2` registró dos bajas sin ID. El script movía equipos y ajustaba soportes. | Conservar identidad previa. La causa y el impacto de las bajas siguen sin determinar. |
| B06 | De 34 filas del registro normalizado de E07, 29 carecían de revisión inicial, 32 de final, 13 de clave y 3 de recibo o trabajo. | Generar el relevo desde el motor. Los vacíos del archivo por sí solos no prueban pérdida en el servidor. |
| B07 | El historial atribuyó a `user` operaciones iniciadas por el agente, entre ellas «Restablecer rango general E03» y «Región local de cielo E04». | Propagar autoría cuando el script maneje sus propias transacciones. |
| B08 | El parámetro «TV en piso» afectó tipos convencionales al recargar. Desaparecieron contornos mientras los rellenos permanecían visibles. | Verificar parámetros, geometría y representación independientemente de la conectividad. |
| B09 | En E07 la etiqueta 861485 apuntaba internamente a UE-1.1, pero la directriz y su punta no permitían reconocer el destino. | Evaluar el resultado gráfico de la llamada y su referencia. |
| B10 | AutoCAD 2027 reportó `The pipe server is not Revit (acad): connection rejected.` Se recurrió a COM, AutoLISP y DXF. | Aislar el enrutamiento entre anfitriones. Esas alternativas no acreditan uso de control de pantalla. |
| B11 | En E07 cambió el estado del modelo entre sesiones sin evidencia concluyente sobre quién sincronizó. | Separar estado observado y acción atribuible. |
| B12 | Tras desplazar 861483, consultar solo objetos `RevisionCloud` no permitía saber si Revision Cloud Paint había dibujado una marca temporal. | Dar al agente un recibo específico del cambio gráfico. |

**Referencias internas del cliente.** Los archivos de antecedentes (alcance previo, operaciones normalizadas, QC y cierres de revisión) se conservan fuera del repositorio. Los ID de elementos corresponden al modelo y revisión en que se registraron.

## 8. Orden de entrega y definición de terminado

| Orden | Entrega de desarrollo | Resultado comprometido |
|---|---|---|
| 1 | Contrato común, estado y recuperación | Cada agente entiende qué aplicación atiende, qué impide continuar, qué se resolvió y qué cambió. |
| 2 | Adaptadores autónomos de Revit y AutoCAD | Las operaciones cubiertas completan también los pasos interactivos, recuperan el contexto y conservan el trabajo previo. |
| 3 | Adaptador de Navisworks Manage | Una solicitud permite pasar de las fuentes al informe de interferencias y volver a los elementos exactos, sin preparar manualmente el entorno. |
| 4 | Seguimiento entre revisiones y agentes | Otra sesión puede continuar, corregir dentro de su autorización y actualizar incidencias sin repetir lo ya resuelto. |
| 5 | Operaciones de producción y estándares | Las tareas habituales se resuelven con funciones reutilizables, salidas compactas y trazabilidad del resultado. |

Integrar la medición del consumo, los límites de autorización y el historial desde la primera entrega. Documentar en cada módulo las aplicaciones y versiones compatibles, operaciones, entradas, salidas, códigos de error, vías de recuperación y restricciones pendientes.

**Criterio de cierre del alcance.** Toda acción que todavía obligue a alguien a abrir un menú, cerrar un cuadro, seleccionar un objeto, pulsar Finalizar, preparar un conjunto en Navisworks o exportar un informe manualmente debe figurar como cobertura pendiente. La intervención del usuario se reserva para decisiones de proyecto, autorizaciones y datos que el sistema no tiene. Claude debe poder comunicar esas decisiones por el mismo canal del agente, conservando el estado del trabajo.
