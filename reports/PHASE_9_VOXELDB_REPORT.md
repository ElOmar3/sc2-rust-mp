# SC2-NetCore — Reporte Técnico de Fase 9: `SC-VoxelDB` (Almacenamiento Persistente en Sub-Chunks, Compresión Híbrida LZ4 y Paquete `0x0D`)

**Fecha:** 13 de Noviembre de 2026  
**Versión de Runtime Objetivo:** Survivalcraft 2.4 / SC-API 1.9.5.1 (.NET 10)  
**Estado:** Implementado, verificado con pruebas unitarias e integración, empaquetado, desplegado y Relay Server activo en puerto UDP `28900`.

---

## 1. Resumen Ejecutivo

La Fase 9 introduce **`SC-VoxelDB`**, un motor en Rust para almacenamiento persistente e incremental de modificaciones de vóxeles organizado por sub-chunks de `16 × 16 × 16` (`4096` celdas), sustituyendo la dependencia exclusiva de la ventana circular en memoria de `8192` ediciones en C# (`m_sessionBlockHistory`) y la reproducción bloque por bloque mediante `SubsystemTerrain.ChangeCell`.

Componentes entregados:
- **Almacenamiento en Rust (`rust_core/src/voxel_db/`)**: índice en memoria (`SubChunkDeltaStore`), codificación híbrida Sparse / Paletizada adaptativa con `lz4_flex` (`0.11`), Write-Ahead Log (`world.wal`) con verificación IEEE CRC-32 y compactación atómica de snapshot en disco (`world.scdb`).
- **Protocolo de Red `0x0D` (`rust_core/src/net_protocol.rs`, `net_worker.rs`, `relay_hub.rs`)**: paquete `PacketSubChunkSync` de longitud variable acotada (`<= 1172` bytes en cable, por debajo del límite MTU de `1200` bytes), control de flujo por ventana deslizante (`8` paquetes en vuelo) sobre `PacketAck (0x04)` con `SUBCHUNK_ACK_FLAG = 0x8000_0000` y enrutamiento completo en `RelayHub` / `sc_relay_server.exe`.
- **Puente FFI e Inyección Directa en C# (`csharp_bridge/`)**: contrato FFI `sc_voxel_*` en `NativeBridge.cs`, persistencia automática en `SubsystemMultiplayerBridge.cs` y `SC2NetCoreModLoader.cs`, e inyección directa en cliente mediante `TerrainChunk.SetCellValueFast` + diferido para chunks aún no cargados (`m_deferredChunkEdits`) + invalidación agrupada de iluminación y malla sin disparar `TerrainChangeCell`.

---

## 2. Sondeo IL de `Survivalcraft.dll` (Etapa 1)

La sonda [`tools/inspect_sc/Program.cs`](../tools/inspect_sc/Program.cs) inspeccionó `csharp_bridge/libs/Survivalcraft.dll` con `Mono.Cecil` y confirmó los símbolos y layouts exactos del motor:

- **`Game.TerrainChunk`**:
  - Dimensiones: `Size = 16`, `Height = 256`, `SliceHeight = 16`, `SlicesCount = 16`.
  - Buffer `Cells`: arreglo lineal `int[65536]` indexado mediante `CalculateCellIndex` con fórmula `y + x * 256 + z * 4096`.
  - **`SetCellValueFast(x, y, z, value)`**: escribe directamente en `Cells[y + x * 256 + z * 4096] = value` sin invocar `SubsystemTerrain.ChangeCell` ni disparar el hook `TerrainChangeCell`.
- **`Game.TerrainChunkState`**:
  - Estados observados: `NotLoaded = 0`, `InvalidContents1..4 = 1..4`, `InvalidLight = 5`, `InvalidPropagatedLight = 6`, `InvalidVertices1..2 = 7..8`, `Valid = 9`.
  - La generación y carga de terreno en `TerrainUpdater.UpdateChunkSingleStep` ocurre en los estados `0..4`, por lo que la inyección directa en cliente solo opera cuando `chunk != null && chunk.Cells != null && chunk.State >= TerrainChunkState.InvalidLight && chunk.ThreadState >= TerrainChunkState.InvalidLight`.
- **`Game.TerrainUpdater.DowngradeChunkNeighborhoodState(Point2 coordinates, int radius, TerrainChunkState state, bool forceRebuild)`**:
  - Retrocede el estado a `TerrainChunkState.InvalidLight`, invalida los hashes de slice (`InvalidateSliceContentsHashes()`), marca `WasDowngraded = true`, y con `UnpauseUpdateThread()` programa la regeneración asíncrona de luz y vértices de malla sin regenerar bloque por bloque en el hilo principal.
- **`Engine.Storage.GetSystemPath(m_subsystemGameInfo.DirectoryName)`**:
  - Resuelve rutas virtuales del mundo (como `data:/...`) hacia la ruta real en disco para almacenar `world.wal` y `world.scdb`.

---

## 3. Contratos Binarios: FFI y Protocolo `0x0D`

### 3.1 Descriptor FFI `SubChunkCoordFFI` (`#[repr(C)]`)
Definido en [`rust_core/src/ffi_types.rs`](../rust_core/src/ffi_types.rs) (`12` bytes, alineación `4` bytes, `bytemuck::Pod + Zeroable`, cero padding implícito):

| Offset | Tamaño | Campo | Tipo | Descripción |
|---|---|---|---|---|
| `0` | 4 B | `chunk_x` | `i32` | Coordenada X del chunk |
| `4` | 4 B | `chunk_z` | `i32` | Coordenada Z del chunk |
| `8` | 1 B | `sub_y` | `u8` | Índice vertical de sub-chunk (`y / 16`, rango `0..15`) |
| `9` | 1 B | `flags` | `u8` | Banderas de codificación/estado |
| `10` | 2 B | `cell_count` | `u16` | Número de celdas modificadas en el sub-chunk |

### 3.2 Funciones FFI Exportadas (`rust_core/src/lib.rs`)
- `sc_voxel_init_store(world_path_ptr: *const u8, path_len: i32) -> i32`: inicializa `VoxelDbEngine` sobre el directorio del mundo, carga `world.scdb` y reproduce `world.wal`; devuelve la cantidad de sub-chunks cargados (`>= 0`) o `-1` en error.
- `sc_voxel_record_cell(x: i32, y: i32, z: i32, value: i32) -> i32`: registra el delta en memoria y en `world.wal`; devuelve `1` si se registró, `0` si `y` está fuera de rango o `-1` en error.
- `sc_voxel_queue_full_sync_for_peer(peer_id: u8) -> i32`: empaqueta los sub-chunks modificados y los encola en `NetworkRuntime` hacia el par destino (o broadcast si `peer_id == 0`).
- `sc_voxel_poll_incoming_deltas(out_cells_ptr: *mut BlockChangeFFI, max_len: i32) -> i32`: entrega lotes de celdas descomprimidas en Rust listas para inyectar en `TerrainChunk`.
- `sc_voxel_flush_to_disk() -> i32`: compacta a `world.scdb` vía escritura temporal + `sync_all()` + rename atómico y trunca/reinicia `world.wal`.
- `sc_voxel_get_stats(out_subchunk_count: *mut u32, out_wal_bytes: *mut u64) -> i32`: reporta métricas para la telemetría cada `2.5` s.

> En [`csharp_bridge/NativeBridge.cs`](../csharp_bridge/NativeBridge.cs), los wrappers `VoxelInitStore` y `VoxelRecordCell` validan `>= 0` y `> 0` respectivamente para reflejar los códigos de retorno no negativos de Rust.

### 3.3 Paquete de Red `0x0D` (`PacketSubChunkSync`)
Definido en [`rust_core/src/net_protocol.rs`](../rust_core/src/net_protocol.rs):
- **Constantes de cable:** `PACKET_TYPE_SUBCHUNK_SYNC = 0x0D`, `SUBCHUNK_HEADER_SIZE = 20`, `MAX_SUBCHUNK_PAYLOAD_LEN = 1152`, `MAX_SUBCHUNK_WIRE_BYTES = 1200`, `SUBCHUNK_ACK_FLAG = 0x8000_0000`.
- **Tamaño máximo en cable:** `20 + 1152 = 1172 bytes <= 1200 bytes`, evitando fragmentación UDP en túneles WAN (`playit.gg`).

**Layout de `SubChunkSyncHeader` (`20` bytes, alineación `4` bytes):**

| Offset | Tamaño | Campo | Tipo | Descripción |
|---|---|---|---|---|
| `0..2` | 2 B | `magic` | `[u8; 2]` | `"SC"` (`[0x53, 0x43]`) |
| `2` | 1 B | `version` | `u8` | `1` (`PROTOCOL_VERSION`) |
| `3` | 1 B | `packet_type` | `u8` | `0x0D` |
| `4..8` | 4 B | `seq_id` | `u32` | Secuencia por paquete (bit alto reservado en ACKs con `SUBCHUNK_ACK_FLAG`) |
| `8..12` | 4 B | `chunk_x` | `i32` | Coordenada X del chunk |
| `12..16` | 4 B | `chunk_z` | `i32` | Coordenada Z del chunk |
| `16` | 1 B | `sub_y` | `u8` | Slice vertical (`0..15`) |
| `17` | 1 B | `encoding_mode` | `u8` | `ENCODING_SPARSE` o `ENCODING_PALETTED` |
| `18..20` | 2 B | `payload_len` | `u16` | Longitud del payload comprimido LZ4 (`<= 1152`) |

- **Ventana y Relay:** `net_worker.rs` mantiene una ventana de hasta `8` paquetes `0x0D` en vuelo por destino (retransmisión a los `200 ms`, hasta `10` reintentos). `RelayHub` (`relay_hub.rs`) reenvía datagramas `0x0D` de longitud variable hasta `1200` bytes entre Host y Clientes dentro de la sala y enruta `PacketAck (0x04)`.

---

## 4. Diseño del Motor `SC-VoxelDB` (`rust_core/src/voxel_db/`)

1. **`SubChunkKey` y `SubChunkDeltaStore` (`mod.rs`)**:
   - Llave compacta de `10` bytes (`chunk_x: i32`, `chunk_z: i32`, `sub_y: u8`, `tag: u8`) en `#[repr(C, packed)]` con implementaciones manuales de `PartialEq`, `Eq`, `PartialOrd`, `Ord` y `Hash` (sin referencias desalineadas).
   - Almacena por sub-chunk un `BTreeMap<u16, i32>` con índice local `0..4095`.
2. **Codificación Híbrida + LZ4 (`palette.rs`)**:
   - `< 256` celdas modificadas: modo Sparse como pares `(u16, i32)` comprimidos con `lz4_flex::compress_prepend_size`, dividiendo automáticamente en múltiples paquetes si supera `MAX_SUBCHUNK_PAYLOAD_LEN = 1152` bytes.
   - `>= 256` celdas modificadas: `PalettedSubChunk` con ancho de bit adaptativo (`0`, `4`, `8` o `16` bits por celda empaquetados en `Vec<u64>`), usando `UNMODIFIED_SENTINEL = i32::MIN` para preservar celdas no modificadas y respetando el presupuesto MTU por fragmento de red.
3. **Persistencia WAL + Snapshot Compactado (`wal.rs`, `region.rs`)**:
   - **`world.wal`**: registros fijos de `24` bytes (`WAL_MAGIC = [0x57, 0x4C, 0x01, 0x00]`, `x`, `y`, `z`, `value` y checksum IEEE CRC-32). La reproducción tolera colas truncadas por cierre abrupto y recupera el prefijo válido ante corrupción de CRC.
   - **`world.scdb`**: cabecera de `16` bytes (`SCDB_MAGIC = *b"SCDB"`, versión `1`) + registros CRC-32 por sub-chunk, escrita en `world.scdb.tmp` con `flush()` + `sync_all()` + `std::fs::rename`.

---

## 5. Integración en C# (`csharp_bridge/`)

- **[`SubsystemMultiplayerBridge.cs`](../csharp_bridge/SubsystemMultiplayerBridge.cs)**:
  - En `Load`: inicializa `VoxelInitStore` con la ruta física del mundo (`Storage.GetSystemPath`).
  - En Host (`ReportTerrainChange` -> `RecordSessionBlockChange`): registra cada cambio en `NativeBridge.VoxelRecordCell(x, y, z, newValue)`. Cuando un cliente entra a la partida, invoca `NativeBridge.VoxelQueueFullSyncForPeer`.
  - En Cliente (`ApplyIncomingVoxelDeltasBatch`): drena deltas desde `sc_voxel_poll_incoming_deltas`; si el chunk está cargado (`State >= TerrainChunkState.InvalidLight && ThreadState >= TerrainChunkState.InvalidLight`), aplica `chunk.SetCellValueFast(localX, y, localZ, value)` e invalida vencindario con `DowngradeChunkNeighborhoodState(coords, 1, TerrainChunkState.InvalidLight, true)` y `UnpauseUpdateThread()` sin pasar por `ChangeCell`. Los cambios destinados a chunks aún no cargados se guardan en `m_deferredChunkEdits` y se aplican automáticamente cuando alcanzan estado cargado.
  - En `Dispose()` y en [`SC2NetCoreModLoader.cs`](../csharp_bridge/SC2NetCoreModLoader.cs) (`OnProjectXmlSaved`): ejecuta `FlushVoxelDbToDisk()` antes de `sc_rust_shutdown()`.
  - Telemetría de `2.5` s extendida con `VoxelDB subchunks=... wal_kb=... deferred_chunks=...`.

---

## 6. Verificación, Empaquetado y Despliegue Observados

### 6.1 Pruebas Rust (`cargo test --release --manifest-path rust_core/Cargo.toml`)
- **`src/lib.rs` (unit tests):** **48 passed, 0 failed**, cubriendo layouts FFI (`test_sub_chunk_coord_ffi_layout`, etc.), layouts de protocolo `0x0D` (`test_sub_chunk_sync_header_layout`, `test_packet_sub_chunk_sync_roundtrip_and_limits`), `PalettedSubChunk` 0/4/8/16 bits y peor caso de `4096` celdas aleatorias bajo MTU, WAL (`test_wal_write_and_replay_roundtrip`, detección de magia inválida, cola truncada y corrupción CRC), `region` (`world.scdb`), `test_relay_routes_subchunk_sync_packets`, `test_sliding_window_subchunk_transport_over_relay`, `test_engine_wal_recovery_compaction_and_restart` y `test_voxel_ffi_safety_and_persistence_across_runtime_restart`.
- **Tests de integración (`tests/`):** **13 passed, 0 failed** (`ffi_integration_tests`: 3; `multi_client_and_chunk_tests`: 3; `playit_tunnel_tests`: 2; `room_relay_and_ping_tests`: 3; `udp_loopback_tests`: 2).
- **Total observado:** **61/61 pruebas aprobadas, 0 fallos.**

### 6.2 Compilación C# (`dotnet build csharp_bridge/SC2NetCoreBridge.csproj -c Release`)
- Resultado observado: **`0 Errores`, `0 Advertencia(s)`** con `SC2_EXTERNAL_REFS` activo contra los ensamblados reales en `csharp_bridge/libs/`.

### 6.3 Empaquetado y Auto-Despliegue (`pack_scmod`)
- Ejecución de `cargo run --release --manifest-path rust_core/Cargo.toml --bin pack_scmod`:
  - Paquete generado: `dist/SC2NetCore.scmod` (`2645136` bytes), conteniendo `SC2NetCoreBridge.dll` (`77312` bytes), `sc_net_core.native` Windows x86_64 (`476672` bytes), librerías Android preexistentes (`699088` y `508720` bytes) y código/recursos del mod.
  - Auto-despliegue verificado en las 4 rutas destino (`SC2NetCore.scmod` en `Mods/` + `sc_net_core.dll` en raíz):
    1. `%USERPROFILE%\AppData\Local\Packages\20961CandyRufusGames.Survivalcraft2_c7jxg4av36ap6\LocalState\`
    2. `%USERPROFILE%\Saved Games\Survivalcraft 2.3\`
    3. `%USERPROFILE%\Downloads\Survivalcraft_API_1.9.5.1_Windows\`
    4. `%USERPROFILE%\Downloads\Survivalcraft_API_Instance2\`

### 6.4 Relay Server en Ejecución
- `rust_core/target/release/sc_relay_server.exe 28900` iniciado en segundo plano (PID `20940`) y verificado escuchando en `UDP 0.0.0.0:28900` con soporte para `0x01-0x0A` y `0x0D`.
