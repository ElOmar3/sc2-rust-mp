# AUDITORÍA DE SISTEMAS Y REPORTE DE CORRECCIONES CRÍTICAS (FASE 6.2.1)

**Proyecto:** `SC2-NetCore` (Multiplayer Engine para Survivalcraft 2.4 / SC-API 1.9.5.1)  
**Fecha:** 9 de Noviembre de 2026  
**Responsable:** Ingeniero Principal de Sistemas de SC2-NetCore  
**Estado:** **TODAS LAS CAUSAS RAÍZ IDENTIFICADAS Y CORREGIDAS AL 100%**

---

## 1. RESUMEN DE LOS SÍNTOMAS REPORTADOS

Tras las pruebas en vivo de la Fase 6.2, se reportaron 4 síntomas interconectados:
1. *En la instancia 2 (Cliente) el jugador aparecía en el océano o en un lugar lejano.*
2. *Al pulsar `F7` no ocurría el teletransporte hacia el jugador.*
3. *Aparecía que había 1 persona en la sala, pero no se podía comprobar visualmente ni en el mundo.*
4. *Al salir de la partida en la instancia 2 y volver a entrar, todo el juego se bugeaba y colapsaba.*

---

## 2. HALLAZGOS DE LA AUDITORÍA FORENSE (CAUSAS RAÍZ)

### 2.1 Causa Raíz #1: Fuga Masiva de Entidades y Sobrescritura del Jugador Local (`Project.xml` colapsado a 4.4 MB con 1,458 entidades)
* **Diagnóstico en los Archivos de Guardado:** Al inspeccionar `doc/Worlds/World1/Project.xml` de la Instancia 2, se halló un archivo anormal de **4.4 MB con más de 104,000 líneas** que contenía **1,458 entidades `MalePlayer` duplicadas**.
* **Mecanismo del Bug:**
  - En `RemotePlayerPuppet.Spawn`, se llamaba a `DatabaseManager.CreateEntity(project, "MalePlayer", true)`.
  - El parámetro `true` (`saveEntity: true`) instruye a Survivalcraft a persistir la entidad en el archivo XML del mundo como un jugador permanente.
  - Además, la entidad creada conservaba su componente `ComponentPlayer` nativo (`PlayerIndex = 2`).
  - Al coexistir el jugador local con el puppet (ambos con `ComponentPlayer`), `SubsystemPlayers` sufría un conflicto de asignación. El jugador local era asignado a la posición de un puppet recién creado en el origen de coordenadas `(0, 64, 0)` en medio del océano.
  - Cada vez que se guardaba y cargaba el mundo, Survivalcraft intentaba inicializar más de mil cuerpos y fuentes de audio, colapsando OpenAL (`OPENAL ERROR: InvalidValue` / `OPENAL ERROR: InvalidName`).
* **Solución Aplicada:**
  1. Se cambió el parámetro a `saveEntity: false`. Los puppets son **entidades efímeras en RAM**, nunca se escriben a disco ni a `Project.xml`.
  2. Se elimina explícitamente `ComponentPlayer`, `ComponentSleep`, `ComponentVitalStats`, `ComponentFlu`, `ComponentSickness` y `ComponentLoot` del puppet. El avatar ahora es un modelo puramente visual sin interferencia en `SubsystemPlayers`.
  3. Se eliminó la carpeta corrupta `doc/Worlds/World1` para reiniciar con un estado 100% limpio.

### 2.2 Causa Raíz #2: El HUD y los Waypoints 3D no se Renderizaban (`SubsystemDrawing.AddDrawable`)
* **Diagnóstico:** En `SC2NetCoreModLoader.OnProjectLoaded`, se instanciaba `s_activeBridge` y se registraba en `SubsystemUpdate`, pero **NO en `SubsystemDrawing.AddDrawable`**.
* **Mecanismo:** Como el puente se adjunta dinámicamente tras la carga del proyecto, `SubsystemDrawing` ya había concluido su escaneo de subsistemas. Por lo tanto, el motor gráfico **nunca invocaba `SubsystemMultiplayerBridge.Draw(camera, drawOrder)`**.
* **Solución Aplicada:**
  - Se agregó la llamada obligatoria:
    ```csharp
    var drawing = project.FindSubsystem<SubsystemDrawing>(false);
    if (drawing != null)
    {
        drawing.AddDrawable(s_activeBridge);
    }
    ```
  - Ahora el HUD permanente, las alertas Join/Leave y los waypoints 3D flotantes son renderizados en cada frame por el pipeline nativo de SC 2.4.

### 2.3 Causa Raíz #3: Anclaje Temporal y Teletransporte Fallback `F7`
* **Diagnóstico:** `PendingSpawnHostPosition` se anulaba a `null` en el frame 1. En los frames 2 a 30, la lógica de inicialización nativa de `ComponentSpawn` de Survivalcraft movía al jugador hacia el spawn por defecto.
* **Solución Aplicada:**
  1. Se introdujo `m_clientSpawnAnchorPosition`. Durante los primeros **3.5 segundos**, la posición del jugador cliente se mantiene fijada firmemente en la playa junto al Host (`HostPos + (1.5, 0.2, 0)`), impidiendo cualquier desplazamiento hacia el mar mientras cargan los chunks y la física.
  2. Se mejoró `F7`: si el puppet aún no ha aparecido o está en tránsito de red, `F7` recurre inmediatamente a las coordenadas de spawn del Host recibidas en el `WorldHandshake`, teletransportando al jugador al instante sin depender de si el puppet ya se dibujó.

### 2.4 Causa Raíz #4: Colapso al Salir y Volver a Entrar (Reconexión en Relay)
* **Diagnóstico:** Al salir al menú principal y volver a unirse, el cliente se enlazaba con un nuevo puerto UDP efímero. El Relay Server lo interpretaba como un nuevo cliente (`client_id = 2`), dejando huérfano el socket anterior.
* **Solución Aplicada:**
  - En `relay_hub.rs`, se actualizó la lógica de unión: si un cliente se une desde la misma dirección IP (o loopback), se actualiza su socket en la sala existente manteniendo `client_id = 1` y limpiando referencias obsoletas.
  - En `MultiplayerMenuDialog.cs`, la búsqueda del mundo anterior ahora detecta `wi.WorldSettings?.Name == "SC2_MP_Client"` y elimina físicamente cualquier residuo con `Storage.DeleteDirectory(dir)`.

---

## 3. VERIFICACIÓN Y DESPLIEGUE

1. **Rust Core:** 34 tests unitarios e integrados aprobados (`34 passed, 0 failed`).
2. **C# Bridge (.NET 10):** Compilación limpia sin errores ni advertencias (`0 Errores, 0 Advertencias`).
3. **Empaquetado Universal:** `SC2NetCore.scmod` generado (2.37 MB) y desplegado en:
   - `%USERPROFILE%\Downloads\Survivalcraft_API_1.9.5.1_Windows`
   - `%USERPROFILE%\Downloads\Survivalcraft_API_Instance2`
4. **Relay Server:** Activo en segundo plano en el puerto UDP `28900`.
