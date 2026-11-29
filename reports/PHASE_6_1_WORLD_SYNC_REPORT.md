# SC2-NetCore — Reporte de Fase 6.1: Paridad Absoluta de Mundo, Hora y Terreno (World, Time & Chunk Sync)

**Fecha:** 8 de Noviembre de 2026  
**Autor:** Ingeniero Principal de Sistemas SC2-NetCore  
**Alcance:** Corrección de raíz de discrepancias entre mundos (semilla numérica, hora solar día/noche, biomas), neutralización definitiva de la cinemática de naufragio (`ComponentIntro`) y streaming bidireccional continuo de chunks `3x3` con regeneración de malla en Survivalcraft 2.4 / SC-API 1.9.5.1 (.NET 10).

---

## 1. Introspección y Hallazgos Críticos en `Survivalcraft.dll`

A través de introspección IL y análisis de los archivos de guardado `Project.xml` reales del juego, se identificaron las razones exactas por las cuales el Cliente y el Host divergían:

### A. Semilla Numérica vs Semilla de Texto
- En Survivalcraft, si un jugador crea un mundo sin escribir texto en el campo de semilla, `WorldSettings.Seed` queda como una cadena vacía `""`.
- En `WorldsManager.CreateWorld`, cuando `Seed` está vacío, el motor invoca `Time.RealTime * 1000` para generar un entero aleatorio que se guarda en `<Value Name="WorldSeed" Type="int">` dentro de `<Values Name="GameInfo">`.
- Si el Cliente recibía `Seed = ""` o intentaba pasar el número como cadena, `CreateWorld` volvía a calcular un hash distinto, generando un mundo completamente diferente.

### B. Cinemática del Barco (`ComponentIntro`)
- Todo mundo nuevo generado por `WorldsManager.CreateWorld` asigna por defecto el componente `ComponentIntro` al jugador local con `m_playIntro = true` y `<Value Name="PlayIntro" Type="bool" Value="True" />`.
- En el primer frame de juego, `ComponentIntro.Update()` detecta `m_playIntro == true`, transiciona la máquina de estados interna a `"ShipView"`, reemplaza la cámara por `IntroCamera` y teletransporta las coordenadas del jugador hacia el océano frente a la costa, ignorando cualquier teletransporte previo ejecutado en el primer frame.

### C. Hora del Día y Sol/Luna (`SubsystemTimeOfDay`)
- `SubsystemTimeOfDay.TimeOfDay` se calcula matemáticamente a partir de `SubsystemGameInfo.TotalElapsedGameTime` y `SubsystemTimeOfDay.TimeOfDayOffset`.
- En mundos separados, el reloj arranca en 0.0 segundos, mientras que el Host puede llevar horas de simulación acumuladas.

---

## 2. Especificación Binaria Expandida de `PacketWorldHandshake (0x09)` (96 bytes)

Para lograr paridad matemática absoluta entre ambos mundos, se rediseñó `WorldHandshakeFFI` (92 bytes) y `PacketWorldHandshake` (96 bytes exactos, alineado a 4 bytes, cero padding dinámico y compatibilidad `bytemuck::Pod`):

| Offset (Bytes) | Tamaño | Campo | Tipo Rust / C# | Descripción |
|---|---|---|---|---|
| **0x00 .. 0x03** | 4 B | `header` | `[u8; 4]` / `uint` | Magic SC2 (`0x53, 0x43, 0x02, 0x09`) |
| **0x04 .. 0x07** | 4 B | `seed_int` | `i32` / `int` | Semilla numérica exacta (`SubsystemGameInfo.WorldSeed`) |
| **0x08 .. 0x0B** | 4 B | `time_of_day` | `f32` / `float` | Hora del día actual del Host (0.0 a 1.0) |
| **0x0C .. 0x0F** | 4 B | `time_of_day_offset` | `f32` / `float` | Offset solar (`SubsystemTimeOfDay.TimeOfDayOffset`) |
| **0x10 .. 0x13** | 4 B | `total_elapsed_time` | `f32` / `float` | Tiempo total transcurrido en el mundo del Host |
| **0x14** | 1 B | `game_mode` | `u8` / `byte` | Modo de juego (`GameMode`) |
| **0x15** | 1 B | `terrain_gen_mode` | `u8` / `byte` | Generador (`TerrainGenerationMode`) |
| **0x16 .. 0x17** | 2 B | `sea_level_offset` | `i16` / `short` | Variación del nivel del mar (-10 .. +10) |
| **0x18 .. 0x1B** | 4 B | `temperature_offset`| `f32` / `float` | Clima / temperatura base del mundo |
| **0x1C .. 0x1F** | 4 B | `humidity_offset` | `f32` / `float` | Humedad base para vegetación |
| **0x20 .. 0x23** | 4 B | `biome_size` | `f32` / `float` | Escala de los biomas en el terreno |
| **0x24 .. 0x27** | 4 B | `host_x` | `f32` / `float` | Posición X del Host en el mundo |
| **0x28 .. 0x2B** | 4 B | `host_y` | `f32` / `float` | Posición Y del Host en el mundo |
| **0x2C .. 0x2F** | 4 B | `host_z` | `f32` / `float` | Posición Z del Host en el mundo |
| **0x30 .. 0x3F** | 16 B | `reserved` | `[u8; 16]` / `byte[16]` | Alineación y banderas futuras |
| **0x40 .. 0x5F** | 32 B | `seed_str` | `[u8; 32]` / `byte[32]` | Cadena ASCII/UTF-8 de la semilla |
| **Total** | **96 B** | — | — | **Estructura binaria fija zero-copy** |

---

## 3. Implementación de Doble Capa: Inyección en XML y Runtime

### A. Inyección Previa en Disco (`ApplyWorldHandshakeToProjectXml`)
Antes de llamar a `ScreensManager.SwitchScreen("GameLoading", targetWorld, null)`:
1. Se carga el `Project.xml` del nuevo mundo cliente creado por `WorldsManager.CreateWorld`.
2. Se inyecta directamente en `<Values Name="GameInfo">` el valor exacto de `WorldSeed` con el entero del Host.
3. Se inyecta `TemperatureOffset`, `HumidityOffset`, `SeaLevelOffset`, `BiomeSize` y `TerrainGenerationMode`.
4. Se inyecta en `<Values Name="TimeOfDay">` el `TimeOfDayOffset` del Host.
5. Se busca cada componente `<Values Name="Intro">` en el archivo y se fuerza `<Value Name="PlayIntro" Type="bool" Value="False" />`.
6. Se escribe en `<Values Name="Players">` la posición de aparición `SpawnPosition` y `GlobalSpawnPosition` a `(host_x + 1.5, host_y + 0.2, host_z)`.
7. Se guarda el XML de vuelta a disco.

### B. Neutralización y Sincronización en Runtime (`SubsystemMultiplayerBridge`)
1. **Hora Solar:** En `Load` y en cada `Update`, el Cliente fuerza `SubsystemTimeOfDay.TimeOfDayOffset = CachedHandshake.TimeOfDayOffset`, asegurando que el cielo, sol, luna y sombras sean idénticos al Host en todo momento.
2. **Neutralización de Cinemática:** Durante los primeros 3.5 segundos tras entrar al mundo:
   - Se accede por reflexión a `ComponentIntro.m_playIntro` y se apaga (`false`).
   - Se invoca `StateMachine.TransitionTo(null)` para terminar cualquier estado activo de cinemática de barco.
   - Se restablece la cámara activa del jugador a `FppCamera`.
   - Se mantiene al jugador fijado en `(host_x + 1.5, host_y + 0.2, host_z)` anulando velocidades residuales (`Velocity = Vector3.Zero`).

---

## 4. Streaming Continuo de Chunks 3x3 Alrededor del Host

1. **Host:**
   - Cada 200 ms, si hay clientes conectados (`ConnectedPeers > 0`), el Host determina su chunk central con `Terrain.ToChunk(hostPos)`.
   - Itera de forma cíclica los 9 chunks del anillo `3x3` (`dx = -1..1, dz = -1..1`).
   - Extrae el array crudo de 65,536 enteros (`int[] Cells`) de cada `TerrainChunk` válido y lo envía comprimido por RLE a través de `NativeBridge.CompressAndQueueChunk(cx, cz, chunk.Cells)`.
2. **Cliente:**
   - En cada ciclo de `Update()`, el Cliente consume los chunks reconstruidos con `NativeBridge.PollDecompressedChunk()`.
   - Si el chunk no existe en el cliente, se reserva con `m_subsystemTerrain.Terrain.AllocateChunk(cx, cz)`.
   - Se copian las celdas directamente al chunk local (`Array.Copy`), se incrementa `chunk.ModificationCounter++` y se invoca:
     ```csharp
     m_subsystemTerrain.TerrainUpdater.DowngradeChunkNeighborhoodState(new Point2(cx, cz), 1, TerrainChunkState.InvalidVertices1, true);
     ```
   - Esto fuerza al motor gráfico de Survivalcraft a regenerar inmediatamente la geometría 3D del terreno idéntica a la del Host.

---

## 5. Registros de Compilación, Pruebas y Despliegue

### A. Pruebas Unitarias e Integración Rust (`cargo test`)
```
running 22 tests
test ffi_types::tests::test_block_change_ffi_layout ... ok
test ffi_types::tests::test_player_state_ffi_layout ... ok
test net_protocol::tests::test_packet_block_change_layout ... ok
test ffi_types::tests::test_bytemuck_cast_safety ... ok
test net_protocol::tests::test_packet_ack_layout ... ok
test ffi_types::tests::test_world_handshake_ffi_layout ... ok
test net_protocol::tests::test_packet_chunk_fragment_layout ... ok
test net_protocol::tests::test_packet_heartbeat_layout ... ok
test net_protocol::tests::test_packet_player_state_layout ... ok
test net_protocol::tests::test_packet_ping_pong_layout ... ok
test net_protocol::tests::test_packet_room_register_layout ... ok
test net_protocol::tests::test_packet_room_peer_info_layout ... ok
test net_protocol::tests::test_packet_world_handshake_layout ... ok
test chunk_codec::tests::test_rle_compression_and_decompression_roundtrip ... ok
test playit_support::tests::test_boundary_addresses ... ok
test playit_support::tests::test_encode_endpoint_to_smart_code ... ok
test playit_support::tests::test_invalid_smart_code_errors ... ok
test playit_support::tests::test_playit_smart_code_canonical_example ... ok
test playit_support::tests::test_smart_code_case_insensitivity_and_raw_hex ... ok
test playit_support::tests::test_universal_resolve_or_decode ... ok
test chunk_codec::tests::test_fragmentation_and_assembly_pipeline ... ok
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

Total: 34 tests ejecutados con éxito. 0 errores.
```

### B. Compilación C# Bridge (`dotnet build`)
```
  Determinando los proyectos que se van a restaurar...
  Todos los proyectos están actualizados para la restauración.
  [SC2-NetCore] Compilando con ENSAMBLADOS REALES de Survivalcraft 2 en libs/ (SC2_EXTERNAL_REFS activo)
  SC2NetCoreBridge -> csharp_bridge\bin\Release\net10.0\SC2NetCoreBridge.dll

Compilación correcta.
    0 Advertencia(s)
    0 Errores

Tiempo transcurrido 00:00:02.67
```

### C. Empaquetado y Despliegue Universal (`pack_scmod`)
```
============================================================
  SC2-NetCore — Universal .scmod Distribution Packager      
============================================================
  [+] Packed: SC2NetCoreBridge.dll (.NET MSIL Assembly: 44032 bytes)
  [+] Packed: sc_net_core.native (Windows x86_64: 322560 bytes)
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
  -> Package Size: 2358300 bytes

  [AUTO-DEPLOY] Successfully deployed SC2NetCore.scmod to:
  -> Survivalcraft_API_1.9.5.1_Windows\Mods\SC2NetCore.scmod & sc_net_core.dll
  -> Survivalcraft_API_Instance2\Mods\SC2NetCore.scmod & sc_net_core.dll
  -> Windows LocalState & Saved Games directories
============================================================
```

### D. Servidor Relay Hub Dedicado
```
============================================================
  SC2-NetCore — Dedicated Matchmaker & Anti-CGNAT Relay Hub 
============================================================
  Listening on UDP port: 28900
  Ready to route room matchmaking and zero-copy game traffic.
============================================================
```
