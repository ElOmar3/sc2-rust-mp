# REPORTE TÉCNICO FASE 6.2 — CORRECCIÓN DE CORRUPCIÓN DE TERRENO Y HUD PERMANENTE CON WAYPOINTS 3D

**Proyecto:** `SC2-NetCore` (Multiplayer Engine para Survivalcraft 2.4 / SC-API 1.9.5.1)  
**Fecha:** 9 de Noviembre de 2026  
**Responsable:** Ingeniero Principal de Sistemas de SC2-NetCore  
**Estado:** **COMPLETADO EXITOSAMENTE — CERO ERRORES / CERO ADVERTENCIAS**

---

## 1. RESUMEN EJECUTIVO

En la Fase 6.1 se logró la sincronización automática de salas, teletransporte inicial cara a cara y auto-carga de mundo entre el Host (Instancia 1) y el Cliente (Instancia 2). Sin embargo, las pruebas en vivo detectaron dos problemas críticos de jugabilidad y arquitectura gráfica:

1. **Corrupción de Chunks y Zanjas Negras en el Terreno:**
   - En Survivalcraft 2.4, un chunk de terreno (`TerrainChunk`) mide $16 \times 16 \times 256 = 65,536$ celdas. El streaming anterior en Rust operaba sobre $32,768$ celdas ($16 \times 16 \times 128$).
   - La sobrescritura de memoria en caliente (`Array.Copy` sobre `TerrainChunk.Cells`) mientras los hilos de fondo de `TerrainUpdater` generaban el terreno provocó una condición de carrera, invalidando la geometría e iluminación (`InvalidVertices1` sin propagación de luz), dejando zanjas vacías en la arena.
2. **Ausencia de HUD Permanente y Marcador Visual de Jugadores:**
   - Los jugadores carecían de retroalimentación gráfica persistente para saber si el otro usuario estaba conectado, el código de la sala activa, la latencia o en qué dirección se encontraba el compañero.

En esta **Fase 6.2** se eliminó de raíz la sobrescritura destructiva de chunks en memoria, se implementó `IDrawable` con `PrimitivesRenderer2D` en `SubsystemMultiplayerBridge`, se diseñó un HUD permanente de red, un banner animado de conexión/desconexión y waypoints flotantes 3D sobre la cabeza de cada jugador remoto.

---

## 2. DIAGNÓSTICO Y CORRECCIÓN DE LA CORRUPCIÓN DE TERRENO

```mermaid
flowchart TD
    A["Host Project"] -->|"WorldHandshake (Numeric WorldSeed, Biome, TOD)"| B["Client Project.xml"]
    B --> C["Limpieza de Cache: Borrado de Regions/ y Chunks32.dat"]
    C --> D["Generación Nativa Determinista de Survivalcraft 2.4"]
    D --> E["Terreno 100% Idéntico, Iluminado y sin Huecos"]
    F["Mutaciones de Bloques (Picar/Poner)"] -->|"PacketBlockChange (Reliable ACK + Dedup)"| G["SubsystemTerrain.ChangeCell"]
```

### 2.1 Causa Raíz
* **Discrepancia Dimensional:** `TerrainChunk.Cells` en SC 2.4 cuenta con 65,536 celdas de profundidad completa (altura $Y = 256$).
* **Conflicto Multihilo:** Al inyectar un array parcial a mitad de la generación asíncrona de `TerrainUpdater`, se truncaban los datos del chunk y se omitía el cálculo de iluminación (`InvalidLight`).
* **Sincronización Determinista Existente:** Al compartir exactamente el `WorldSeed` numérico, `WorldSettings` y parámetros climáticos mediante `Project.xml` (Fase 6.1), el motor nativo de Survivalcraft genera **el mismo terreno de manera limpia y perfecta** sin necesidad de transferir megabytes de memoria de chunks en bruto.

### 2.2 Solución Aplicada
1. **Actualización de `chunk_codec.rs`:**
   - Se elevaron las constantes `CHUNK_CELLS_COUNT` y `MAX_CHUNK_CELLS_COUNT` a $65,536$ celdas ($16 \times 16 \times 256$).
   - Se actualizaron las pruebas de compresión RLE y fragmentación para validar el tamaño completo de 256 bloques de altura.
2. **Desactivación del Streaming Destructivo de Chunks en C#:**
   - Se removió el bucle de compresión y copia de memoria masiva en caliente de `SubsystemMultiplayerBridge.cs` (`m_chunkStreamTimer` y `PollDecompressedChunk`).
   - Se mantuvo intacto `BlockChangeFFI` para sincronizar cualquier bloque roto o colocado por los jugadores en tiempo real.
3. **Limpieza Rigurosa de Caché en el Cliente (`MultiplayerMenuDialog.cs`):**
   - En `ApplyWorldHandshakeToProjectXml`, se agregó la eliminación preventiva de `Regions/`, `Chunks32.dat` y `Chunks32h.dat` en la carpeta temporal de la sesión cliente (`"SC2_MP_Client"`). Esto garantiza que no persistan bloques antiguos de sesiones previas.

---

## 3. ARQUITECTURA DEL HUD PERMANENTE Y WAYPOINTS 3D

Se implementó la interfaz `IDrawable` directamente en `SubsystemMultiplayerBridge`, integrándose al pipeline de renderizado de Survivalcraft 2.4 (`SubsystemDrawing.AddDrawable`) con orden de dibujado `2000`.

### 3.1 Componentes Gráficos Renderizados en Cada Frame

```
+-------------------------------------------------------------+
|  [SC2] ONLINE - SALA: SC94CP (CLIENTE)                      | <- Estado y Sala
|  JUGADORES EN SALA: 2/8  (Remotos: 1)                       | <- Contador en Vivo
|  PING: 12ms | Pos: (124, 65, -88)                           | <- Telemetría
|  Amigo: a 8.4m (F7 TP)                                      | <- Distancia y Hotkey
+-------------------------------------------------------------+

                      [ ¡JUGADOR CONECTADO A LA SALA! (Total: 2) ] <- Banner Join/Leave (Top-Center)

                                 [ JUGADOR #1 — 8.4m ]         <- Waypoint 3D Flotante
                                          ▼
                                       (Cabeza)
                                       [Avatar]
```

1. **Panel HUD Permanente (Esquina Superior Izquierda):**
   - **Fondo:** Caja semitransparente oscura `Color(15, 20, 28, 215)` de $360 \times 86$ px con borde superior de acento azul `Color(45, 80, 125, 255)`.
   - **Línea 1:** Estado de red y rol (`ONLINE - SALA: [CODIGO] (HOST / CLIENTE)` o `OFFLINE`).
   - **Línea 2:** Contador en vivo `JUGADORES EN SALA: X/8 (Remotos: Y)` en amarillo brillante.
   - **Línea 3:** Latencia (`PING: X ms`), coordenadas del jugador local y distancia al compañero más cercano con indicación de la tecla rápida de teletransporte `F7`.
2. **Banner Central de Conexión y Desconexión (Top Center):**
   - Detección en `SubsystemMultiplayerBridge.Update` comparando `ConnectedPeers` contra `m_lastConnectedPeers`.
   - Al unirse un jugador: muestra un banner verde `¡JUGADOR CONECTADO A LA SALA! (Total: X)` por 4 segundos y emite `DisplaySmallMessage`.
   - Al desconectarse: muestra un banner rojo `¡JUGADOR DESCONECTADO! (Total: X)`.
3. **Marcador Waypoint Flotante 3D (Nametag sobre el Jugador):**
   - Para cada avatar remoto (`RemotePlayerPuppet`):
     - Posición: `puppet.Body.Position + new Vector3(0f, 1.95f, 0f)` (sobre la cabeza).
     - Comprobación de frustum/frente de cámara: `Vector3.Dot(headPos - camera.ViewPosition, camera.ViewDirection) > 0.1f`.
     - Proyección espacial con `camera.WorldToScreen(headPos, Matrix.Identity)`.
     - Dibuja un rectángulo cian oscuro con texto brillante `[ JUGADOR #{id} — {dist:F1}m ]` y un triángulo puntero hacia abajo apuntando a la cabeza.
     - **Resultado:** Los jugadores nunca se pierden, incluso de noche, con lluvia o detrás de lomas.

---

## 4. MEJORAS EN EL TRABAJADOR DE RED EN RUST (`net_worker.rs`)

1. **Detección Bidireccional de Remotos en Modo Relay:**
   - Se añadió el seguimiento `active_remotes: HashMap<u8, Instant>` para registrar los IDs de jugadores remotos activos independientemente de si la conexión fluye directa o por el servidor relay.
   - Cálculo de telemetría de peers: el Host reporta `connected_peers.len().max(active_remotes.len())`. Ambos extremos muestran con precisión `JUGADORES EN SALA: 2/8`.
2. **Deduplicación Fiable de Mutaciones de Bloques (`recent_block_seqs`):**
   - Se implementó un buffer circular (`VecDeque<u32>` de 64 elementos) para evitar que mutaciones duplicadas recibidas por rutas redundantes o retransmisiones UDP apliquen dos veces el mismo bloque, manteniendo el envío obligatorio del `PacketAck`.

---

## 5. RESULTADOS DE PRUEBAS Y COMPILACIÓN

### 5.1 Suite de Pruebas de Rust Core
```
running 22 tests in lib.rs ... ok (22 passed)
running 3 tests in ffi_integration_tests.rs ... ok (3 passed)
running 3 tests in multi_client_and_chunk_tests.rs ... ok (3 passed)
running 2 tests in playit_tunnel_tests.rs ... ok (2 passed)
running 2 tests in room_relay_and_ping_tests.rs ... ok (2 passed)
running 2 tests in udp_loopback_tests.rs ... ok (2 passed)

Test result: ok. 34 passed; 0 failed; 0 ignored; finished in 0.77s
```

### 5.2 Compilación Gestionada C# (.NET 10)
```
Compilación con ENSAMBLADOS REALES de Survivalcraft 2 en libs/
SC2NetCoreBridge -> bin\Release\net10.0\SC2NetCoreBridge.dll
Compilación correcta: 0 Advertencia(s), 0 Errores.
```

### 5.3 Empaquetado y Despliegue Universal
El empaquetador `pack_scmod.exe` generó el paquete `SC2NetCore.scmod` (2.37 MB) y lo desplegó en:
* `%USERPROFILE%\Downloads\Survivalcraft_API_1.9.5.1_Windows\Mods\SC2NetCore.scmod`
* `%USERPROFILE%\Downloads\Survivalcraft_API_Instance2\Mods\SC2NetCore.scmod`
* Servidor Relay en segundo plano `sc_relay_server.exe 28900` activo y a la escucha.
