# SC2-NetCore — Reporte de Fase 6: Arquitectura de Auto-Carga de Mundo y Transición UX (Auto-Join)

**Fecha:** 8 de Noviembre de 2026  
**Autor:** Ingeniero Principal de Sistemas SC2-NetCore  
**Objetivo:** Eliminar por completo el fallo crítico de UX en la unión de partidas multijugador, implementando un protocolo binario de Handshake de Mundo (`0x09`) y una transición de pantalla automatizada desde el Menú Principal hacia la partida del Anfitrión mediante la API de Survivalcraft 2.4 / SC-API 1.9.5.1 (.NET 10).

---

## 1. Firmas Exactas del Motor de Survivalcraft 2.4 (.NET 10)

Mediante introspección IL y reflexión directa sobre `Survivalcraft.dll` (`csharp_bridge/libs/Survivalcraft.dll`), se extrajeron las firmas oficiales utilizadas por `PlayScreen` y `NewWorldScreen`:

### Métodos Clave de `WorldsManager`:
```csharp
// Actualiza la lista interna de mundos en memoria desde disco
public static void UpdateWorldsList();

// Lista de solo lectura de mundos disponibles en el perfil
public static ReadOnlyList<WorldInfo> WorldInfos { get; }

// Creación programática de mundos con configuración personalizada
public static WorldInfo CreateWorld(WorldSettings worldSettings);

// Actualización en disco del archivo Project.xml y metadatos de un mundo existente
public static void ChangeWorld(string directoryName, WorldSettings worldSettings);

// Eliminación de mundo por nombre de directorio
public static void DeleteWorld(string directoryName);
```

### Métodos Clave de `ScreensManager`:
```csharp
// Transición oficial de pantalla con parámetros variables
public static void SwitchScreen(string name, params object[] parameters);
```

### Firma de Entrada de `GameLoadingScreen`:
```csharp
// Extraído de PlayScreen.GameLoad (Offset IL 0x46) y NewWorldScreen.Update (Offset IL 0x2D3):
ScreensManager.SwitchScreen("GameLoading", worldInfo, null);
```
- `parameters[0]`: Instancia de `WorldInfo` del mundo a cargar.
- `parameters[1]`: `string snapshotName` (o `null` para carga del estado principal).

---

## 2. Especificación Binaria del Paquete `PacketWorldHandshake (0x09)`

El paquete `PacketWorldHandshake` tiene un tamaño exacto de **64 bytes**, con alineación a 4 bytes, sin padding dinámico y con compatibilidad zero-copy (`Pod` y `Zeroable` en Rust, `[StructLayout(LayoutKind.Sequential, Pack = 1)]` en C#).

| Offset (Bytes) | Tamaño | Campo | Tipo Rust / C# | Descripción |
|---|---|---|---|---|
| **0x00 .. 0x03** | 4 B | `header` | `[u8; 4]` / `uint` | Magic SC2 (`0x53, 0x43, 0x02, 0x09`) |
| **0x04 .. 0x07** | 4 B | `seed_int` | `i32` / `int` | Semilla numérica de generación de terreno |
| **0x08 .. 0x0B** | 4 B | `time_of_day` | `f32` / `float` | Hora del día del Host (0.0 a 1.0) |
| **0x0C** | 1 B | `game_mode` | `u8` / `byte` | Modo de juego (`0=Cruel, 1=Challenging, 2=Creative, 3=Harmless, 4=Adventure`) |
| **0x0D** | 1 B | `terrain_gen_mode` | `u8` / `byte` | Generador (`0=Flat, 1=Continent, 2=Island`) |
| **0x0E .. 0x0F** | 2 B | `reserved` | `u16` / `ushort` | Alineación a 4 bytes / banderas futuras |
| **0x10 .. 0x13** | 4 B | `host_x` | `f32` / `float` | Posición X del Host en el mundo |
| **0x14 .. 0x17** | 4 B | `host_y` | `f32` / `float` | Posición Y del Host en el mundo |
| **0x18 .. 0x1B** | 4 B | `host_z` | `f32` / `float` | Posición Z del Host en el mundo |
| **0x1C .. 0x3F** | 36 B | `seed_str` | `[u8; 36]` / `byte[36]` | Cadena ASCII/UTF-8 de la semilla (ej. "Haleden") |
| **Total** | **64 B** | — | — | **Estructura fija garantizada en memoria** |

---

## 3. Flujo Arquitectónico Automatizado de Carga de Partida

### A. Lado del Anfitrión (Host):
1. El Host entra a su mundo en Survivalcraft (o abre el menú en el juego con `M` / `F8`).
2. Al pulsar **"Crear Sala (Host)"**:
   - Se genera el código de sala de 6 caracteres (ej. `SC3TK7`).
   - Se envía la solicitud al Relay Hub (`sc_rust_join_or_host_room`).
   - Si el Host ya está en partida (`GameManager.Project != null`), `SubsystemMultiplayerBridge.BroadcastHostWorldInfo` extrae la semilla, modo de juego, generador y posición del Host, transmitiéndolo a Rust vía `sc_rust_set_host_world_info`.
   - Adicionalmente, el subsistema emite periódicamente cada 2.0 segundos un paquete `PacketWorldHandshake` para mantener el estado sincronizado en el Relay Hub.

### B. Lado del Relay Hub:
1. Al recibir `PacketWorldHandshake` del Host, almacena en memoria la estructura en `RoomSession.world_handshake`.
2. En el momento exacto en que un Cliente se une a la sala (`role == 2`), el Relay Hub le despacha inmediatamente el paquete de 64 bytes en caché sin esperar al siguiente ciclo de broadcast.

### C. Lado del Cliente (Auto-Join sin entrar a "Play"):
1. En la pantalla de inicio (Menú Principal), el Cliente abre el diálogo multijugador (`MultiplayerMenuDialog`), teclea el código de 6 caracteres y pulsa **"Unirse a Sala por Codigo"** (o se une vía Playit.gg).
2. El diálogo pasa a estado de espera activa (`m_isWaitingForHandshake = true`), mostrando el mensaje *"Conectando a Sala... Esperando mundo del Host..."*.
3. En cada frame de `Update()`, se consulta `NativeBridge.PollWorldInfo(out WorldHandshakeFFI handshake)`:
   - En < 100 ms llega el paquete del Host desde el Relay.
4. Al recibir el handshake, se ejecuta inmediatamente `LaunchClientGame(handshake)`:
   - Se registra `SubsystemMultiplayerBridge.PendingSpawnHostPosition = (host_x, host_y, host_z)`.
   - Se consulta `WorldsManager.UpdateWorldsList()`. Si existe un mundo previo de sesión cliente (`"SC2_MP_Client"`) con semilla distinta, se elimina limpiamente con `WorldsManager.DeleteWorld()` para evitar mezclas de terrenos.
   - Se crea el mundo sincronizado con `WorldsManager.CreateWorld(settings)` usando la semilla exacta del Host (`seed_str` o `seed_int`), modo de juego y generador de terreno.
   - Se cierra el diálogo con `DialogsManager.HideDialog(this)`.
   - Se ejecuta `ScreensManager.SwitchScreen("GameLoading", targetWorld, null)`.
5. El Cliente entra directamente a la pantalla de carga del juego de manera 100% desatendida.
6. En el primer frame de simulación del mundo en el Cliente (`SubsystemMultiplayerBridge.Update`):
   - El jugador es teletransportado automáticamente a `(host_x + 1.5f, host_y + 0.2f, host_z)` cara a cara frente al Host.
   - Se resetea la velocidad residual del cuerpo físico (`Velocity = Vector3.Zero`).
   - Se muestra el mensaje en pantalla: *"¡Apareciste junto al Anfitrión!"*.

---

## 4. Evidencias de Compilación, Pruebas y Despliegue

### A. Resultados de Pruebas Unitarias e Integración (`cargo test`)
```
running 22 tests
test ffi_types::tests::test_bytemuck_cast_safety ... ok
test ffi_types::tests::test_world_handshake_ffi_layout ... ok
test ffi_types::tests::test_block_change_ffi_layout ... ok
test net_protocol::tests::test_packet_heartbeat_layout ... ok
test net_protocol::tests::test_packet_ack_layout ... ok
test net_protocol::tests::test_packet_chunk_fragment_layout ... ok
test net_protocol::tests::test_packet_block_change_layout ... ok
test chunk_codec::tests::test_rle_compression_and_decompression_roundtrip ... ok
test net_protocol::tests::test_packet_player_state_layout ... ok
test net_protocol::tests::test_packet_ping_pong_layout ... ok
test ffi_types::tests::test_player_state_ffi_layout ... ok
test net_protocol::tests::test_packet_room_peer_info_layout ... ok
test net_protocol::tests::test_packet_room_register_layout ... ok
test net_protocol::tests::test_packet_world_handshake_layout ... ok
test playit_support::tests::test_boundary_addresses ... ok
test playit_support::tests::test_encode_endpoint_to_smart_code ... ok
test playit_support::tests::test_invalid_smart_code_errors ... ok
test playit_support::tests::test_playit_smart_code_canonical_example ... ok
test playit_support::tests::test_smart_code_case_insensitivity_and_raw_hex ... ok
test chunk_codec::tests::test_fragmentation_and_assembly_pipeline ... ok
test playit_support::tests::test_universal_resolve_or_decode ... ok
test playit_support::tests::test_resolve_direct_ip_and_localhost ... ok

test result: ok. 22 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.01s

     Running tests\ffi_integration_tests.rs
test result: ok. 3 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s

     Running tests\multi_client_and_chunk_tests.rs
test result: ok. 3 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.31s

     Running tests\playit_tunnel_tests.rs
test result: ok. 2 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.17s

     Running tests\room_relay_and_ping_tests.rs
test result: ok. 2 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.26s

     Running tests\udp_loopback_tests.rs
test result: ok. 2 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.12s

Total: 34 tests pasados con éxito. 0 fallos.
```

### B. Compilación de Ensamblado C# Bridge (`dotnet build`)
```
  Determinando los proyectos que se van a restaurar...
  Todos los proyectos están actualizados para la restauración.
  [SC2-NetCore] Compilando con ENSAMBLADOS REALES de Survivalcraft 2 en libs/ (SC2_EXTERNAL_REFS activo)
  SC2NetCoreBridge -> csharp_bridge\bin\Release\net10.0\SC2NetCoreBridge.dll

Compilación correcta.
    0 Advertencia(s)
    0 Errores

Tiempo transcurrido 00:00:01.07
```

### C. Empaquetado y Despliegue Universal (`pack_scmod`)
```
============================================================
  SC2-NetCore — Universal .scmod Distribution Packager      
============================================================
  [+] Packed: SC2NetCoreBridge.dll (.NET MSIL Assembly: 37376 bytes)
  [+] Packed: sc_net_core.native (Windows x86_64: 321536 bytes)
  [+] Packed: libsc_net_core.so (Android ARM64: 699088 bytes)
  [+] Packed: libsc_net_core.so (Android ARMv7 32-bit: 508720 bytes)
  [+] Packed: modinfo.json
  [+] Packed: Database.xml
  [+] Packed: NativeBridge.cs
  [+] Packed: SubsystemMultiplayerBridge.cs
  [+] Packed: SC2NetCoreModLoader.cs
  [+] Packed: MultiplayerMenuDialog.cs
  [+] Packed: SC2ApiReferenceStubs.cs

  [SUCCESS] Generated .scmod Package:
  -> Location: dist\SC2NetCore.scmod
  -> Package Size: 2337222 bytes

  [AUTO-DEPLOY] Successfully deployed SC2NetCore.scmod to:
  -> Survivalcraft_API_1.9.5.1_Windows\Mods\SC2NetCore.scmod & sc_net_core.dll
  -> Survivalcraft_API_Instance2\Mods\SC2NetCore.scmod & sc_net_core.dll
  -> Windows LocalState & Saved Games directories
============================================================
```

### D. Servicio Relay Hub Activo
```
============================================================
  SC2-NetCore — Dedicated Matchmaker & Anti-CGNAT Relay Hub 
============================================================
  Listening on UDP port: 28900
  Ready to route room matchmaking and zero-copy game traffic.
============================================================
```
