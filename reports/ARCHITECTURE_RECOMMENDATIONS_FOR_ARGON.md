# Auditoría Arquitectónica y Hoja de Ruta de Mejoras para `SC2-NetCore` (`sc2-rust-mp`)

> **Audiencia:** Argon (Arquitecto Principal y Orquestador de Sistemas)  
> **Base evaluada:** Commit `75eca7f` (post-Fase 9: `SC-VoxelDB` + protocolo `0x0D` + puente C# + Relay UDP).  
> **Objetivo:** Corregir riesgos de concurrencia multi-cliente en producción, escalar el Relay y `SC-VoxelDB`, presupuestar el remeshing en cliente y automatizar la paridad multiplataforma (Windows + Android).

---

## 1. Bugs Críticos de Concurrencia y Protocolo (Prioridad P0 — Hotfix Fase 10.1)

### 1.1 Colisión global de números de secuencia (`seq`) entre clientes distintos
- **Dónde:** [`rust_core/src/net_worker.rs`](../rust_core/src/net_worker.rs) (líneas `623-644`, `724`, `987-993`, `1021-1027` y `1066-1070`).
- **Problema observado:** Todas las instancias inicializan sus contadores locales en `0` (`seq_block = 0`, `seq_pickup = 0`, `seq_subchunk = 0`). Sin embargo, el receptor mantiene colas globales únicas: `recent_block_seqs: VecDeque<u32>` (cap `64`), `recent_pickup_seqs: VecDeque<u32>` (cap `64`) y `recent_subchunk_seqs: VecDeque<u32>` (`SUBCHUNK_DEDUP_CAP = 256`), sin clave de remitente.
- **Impacto:** En una sala de 3+ jugadores, si el Cliente 1 y el Cliente 2 realizan su primer cambio de bloque (`seq = 1`), el Host acepta el del Cliente 1 e inserta `1` en `recent_block_seqs`; cuando llega el `seq = 1` del Cliente 2, `.contains(&packet.seq)` da positivo y **descarta silenciosamente** el bloque del Cliente 2. Lo mismo aplica para `PacketPickupEvent (0x0A)` y `PacketSubChunkSync (0x0D)`.
- **Recomendación para Argon:** Indexar la deduplicación por remitente (`VecDeque<(SocketAddr, u32)>` o tabla por `SocketAddr`/`player_id` con ventana deslizante de bits `u64`). En el caso de tráfico vía Relay (donde `src` es el mismo socket del Relay), añadir `sender_id: u8` o `origin_seq` por jugador.

### 1.2 Cancelación prematura de retransmisiones `0x0D` (y desajuste de `target` en `0x02`) en multi-cliente
- **Dónde:** [`rust_core/src/net_worker.rs`](../rust_core/src/net_worker.rs) (líneas `830-836` y `1044-1059`).
- **Problema observado:**
  1. `PendingSubChunkAck` guarda `targets: Vec<SocketAddr>`. Al recibir un `PacketAck (0x04)` con `SUBCHUNK_ACK_FLAG`, el manejador ejecuta `in_flight_subchunks.retain(|p| !(p.seq_id == raw_seq && (p.targets.contains(&src) || Some(src) == remote_addr)))`. En cuanto el **primer** cliente confirma recepción, el registro entero se elimina y los demás clientes en `targets` dejan de recibir retransmisiones si perdieron su datagrama.
  2. Para `PacketBlockChange (0x02)`, `pending_acks.retain(|p| !(p.packet.seq == ack.ack_seq && p.target == src))` compara `p.target == src`: si el bloque salió hacia `peer.addr` y el ACK volvió por el Relay (o viceversa), el pendiente queda retransmitiéndose hasta agotar los 10 reintentos.
- **Recomendación para Argon:** En `PendingSubChunkAck`, eliminar únicamente `src` (o resolver `targets` como pendientes individuales por peer) y retirar el `PendingSubChunkAck` solo cuando `targets.is_empty()` — idealmente migrando a una cola `in_flight` por par conectado.

### 1.3 Envío duplicado por ruta directa P2P + Relay cuando el Hole-Punching tiene éxito
- **Dónde:** [`rust_core/src/net_worker.rs`](../rust_core/src/net_worker.rs) (líneas `559-597`, `671-695`, `707-715`, `728-748`, `769-777`, `966-975`).
- **Problema observado:** En modo Host con código de sala, `remote_addr` mantiene la dirección del servidor Relay. Aunque un cliente aparezca en `connected_peers` vía P2P directo (`PACKET_TYPE_ROOM_PEER_INFO`), `!connected_peers.iter().any(|p| p.addr == target)` suele cumplirse para `remote_addr == Some(relay_addr)` y `resolve_subchunk_targets` añade explícitamente tanto `peer.addr` como `remote_addr` cuando `has_room_code` es `true`.
- **Impacto:** Cada paquete (`0x01`, `0x02`, `0x09`, `0x0A`, `0x0D`) puede enviarse tanto directamente al cliente como duplicado al Relay, multiplicando ancho de banda y contención en `playit.gg`.
- **Recomendación para Argon:** Asociar a cada `ConnectedPeer` su estado de conectividad (`direct_verified: bool` + `via_relay: bool`). Solo enrutar por `remote_addr` (Relay) hacia peers que no hayan respondido recientemente por P2P directo.

---

## 2. Escalabilidad, Enrutamiento y Seguridad del Relay (`rust_core/src/relay_hub.rs`)

### 2.1 Búsqueda lineal $O(N_{\text{rooms}})$ bajo `Mutex` en cada paquete UDP
- **Dónde:** [`rust_core/src/relay_hub.rs`](../rust_core/src/relay_hub.rs) (líneas `104-288`).
- **Problema observado:** Por cada datagrama (incluyendo `0x01` a alta frecuencia), `forward_to_room_peers` adquiere `rooms.lock().unwrap()` y recorre todas las salas comparando `room.host_addr == src` y `room.client_addrs.contains(&src)`.
- **Recomendación para Argon:** Mantener un índice inverso `peer_to_room: HashMap<SocketAddr, [u8; 6]>` para enrutamiento en $O(1)$ y convertir el estado principal de `relay_hub_loop` en propietario exclusivo del hilo de red, exponiendo `active_room_count` mediante un `AtomicUsize`.

### 2.2 Amplificación broadcast de `0x04` (ACK) y `0x0D` (Full Sync) en el Relay
- **Dónde:** [`rust_core/src/relay_hub.rs`](../rust_core/src/relay_hub.rs) (líneas `217-232` y `259-288`).
- **Problema observado:**
  1. Cuando un cliente envía `PACKET_TYPE_ACK (0x04)`, `forward_to_room_peers` lo reenvía al Host **y también a todos los demás clientes** (`for client in &room.client_addrs`).
  2. Cuando el Host llama a `VoxelQueueFullSyncForPeer(remoteState.PlayerId)` para un cliente recién unido, el Relay hace broadcast de todos esos `0x0D` a todos los clientes de la sala (líneas `270-272`), causando trabajo redundante de decodificación/deduplicación en los clientes antiguos.
- **Recomendación para Argon:**
  - Enrutar `PACKET_TYPE_ACK` de cliente únicamente hacia `room.host_addr`.
  - Aprovechar el byte `encoding_mode` (bits altos reservables en `SubChunkSyncHeader`) o un prefijo/campo `target_peer_id: u8` (`0 = broadcast`, `1..=7 = unicast` hacia `client_addrs[id - 1]`) para que el Relay envíe en unicast el catch-up inicial `0x0D`.

### 2.3 Secuestro de sala (`Room Hijacking`) en `PACKET_TYPE_ROOM_REGISTER`
- **Dónde:** [`rust_core/src/relay_hub.rs`](../rust_core/src/relay_hub.rs) (líneas `122-140`).
- **Problema observado:** Cualquier socket que envíe `PacketRoomRegister` con `role == 1` y un `room_code` ya activo sobrescribe `existing.host_addr = src` sin validación.
- **Recomendación para Argon:** Incorporar un token de sesión del Host generado aleatoriamente al crear la sala para autenticar renovaciones de `host_addr` (por ejemplo en caso de cambio de puerto NAT/IP) y rechazar registros `role == 1` sin coincidencia de token mientras la sala siga activa.

---

## 3. Evolución del Motor `SC-VoxelDB` (`rust_core/src/voxel_db/`)

### 3.1 Escritura síncrona por celda en `world.wal` (Group Commit / Canal I/O)
- **Dónde:** [`rust_core/src/lib.rs`](../rust_core/src/lib.rs) (`sc_voxel_record_cell`) y [`rust_core/src/voxel_db/wal.rs`](../rust_core/src/voxel_db/wal.rs) (líneas `83-95`).
- **Problema observado:** Cada llamada a `sc_voxel_record_cell` ejecuta `WalWriter::append_record`, que hace `self.file.write_all(&rec)` (24 bytes) de forma síncrona bajo `Mutex` en el hilo principal del juego en C#. Ante ráfagas grandes (explosiones de TNT, caída de arena/agua dentro de alcance o herramientas masivas), esto produce cientos de syscalls bloqueantes en un único frame.
- **Recomendación para Argon:** Separar la actualización en memoria del volcado a disco mediante un buffer de escritura agrupada (Group Commit por tick desde un hilo I/O dedicado vía `crossbeam_channel`) y compactación automática en segundo plano cuando `world.wal` supere un umbral configurado (ej. `4 MiB`).

### 3.2 Prioridad espacial radial en `VoxelQueueFullSyncForPeer`
- **Dónde:** [`rust_core/src/voxel_db/mod.rs`](../rust_core/src/voxel_db/mod.rs) y [`rust_core/src/lib.rs`](../rust_core/src/lib.rs).
- **Problema observado:** Al entrar un cliente, el `SubChunkDeltaStore` se serializa en el orden lexicográfico de `BTreeMap<SubChunkKey, ...>` (`chunk_x, chunk_z, sub_y`). En mundos muy explorados, el cliente puede recibir cientos de sub-chunks lejanos antes de recibir las construcciones alrededor del spawn.
- **Recomendación para Argon:** Extender `sc_voxel_queue_full_sync_for_peer` (o crear `sc_voxel_queue_sync_near(peer_id, center_cx, center_cz)`) para ordenar los `EncodedSubChunkPacket` por distancia creciente `(chunk_x - center_cx, chunk_z - center_cz)` al punto de aparición.

### 3.3 Sincronización incremental por revisión (`revision / wal_seq`) ante reconexiones
- **Dónde:** [`csharp_bridge/SubsystemMultiplayerBridge.cs`](../csharp_bridge/SubsystemMultiplayerBridge.cs) (líneas `1668-1705`) y [`rust_core/src/net_worker.rs`](../rust_core/src/net_worker.rs) (línea `1146`).
- **Problema observado:** Si un cliente sufre un microcorte de > 4 s (`active_remotes.retain`), su puppet se destruye en el Host y, al volver a aparecer, se dispara de nuevo `VoxelQueueFullSyncForPeer`, reenviando todo `SC-VoxelDB` desde cero.
- **Recomendación para Argon:** Mantener en cada sub-chunk un contador monotónico `revision: u64` (incrementado al mutar) o un hash de estado, y enviar solo sub-chunks modificados tras la última revisión confirmada por ese cliente.

---

## 4. Arquitectura C#, Presupuesto de Malla y Empaquetado (`csharp_bridge/` y `pack_scmod.rs`)

### 4.1 Presupuesto por frame para `DowngradeChunkNeighborhoodState`
- **Dónde:** [`csharp_bridge/SubsystemMultiplayerBridge.cs`](../csharp_bridge/SubsystemMultiplayerBridge.cs) (líneas `484-485` y `1124-1214`).
- **Problema observado:** `ApplyIncomingVoxelDeltasBatch()` drena hasta `256 * 16 = 4096` celdas por frame (`m_voxelDeltaBuffer` × `VoxelDeltaDrainMaxRounds`) y en ese mismo frame llama `DowngradeChunkNeighborhoodState(touched.Coords, 1, TerrainChunkState.InvalidLight, true)` para todos los chunks en `m_touchedChunksScratch`. Si llegan deltas de muchos chunks simultáneamente (por ejemplo al cargar una base grande), se disparan decenas de reconstrucciones de luz/malla a la vez.
- **Recomendación para Argon:** Aplicar `SetCellValueFast` inmediatamente en RAM (no cuesta CPU de malla), pero mover los `TerrainChunk` tocados a una cola `m_pendingRemeshChunks` ordenada por cercanía a la cámara local, degradando un máximo acotado (ej. `2` a `4` chunks por frame).

### 4.2 Modularización de `SubsystemMultiplayerBridge.cs` (`2,145` líneas) e IDs deterministas de `Pickables`
- **Dónde:** [`csharp_bridge/SubsystemMultiplayerBridge.cs`](../csharp_bridge/SubsystemMultiplayerBridge.cs) (líneas `1850-2145`).
- **Problema observado:** El archivo supera las `2,145` líneas combinando ciclo de vida de red, puppets, deltas de terreno, pickables (`FindPickupTwin` heurístico por radio en líneas `1977-2000`), paridad de clima/fauna y renderizado HUD (`Draw`). En pickables, el emparejamiento por radio (`RemoteMatchRadius` / `RemoteMatchRadiusRelaxed`) puede borrar el ítem equivocado cuando varios drops del mismo bloque caen juntos.
- **Recomendación para Argon:**
  - Dividir `SubsystemMultiplayerBridge.cs` en submódulos parciales o clases dedicadas (`VoxelSyncManager`, `RemotePuppetManager`, `PickableSyncManager`, `WorldParityManager`, `MultiplayerHudRenderer`).
  - Evolucionar `PacketPickupEvent (0x0A)` hacia un ID determinista (por celda/instante de creación) o autoridad del Host sobre inventario/drops.

### 4.3 Verificación y compilación cruzada Android en `pack_scmod`
- **Dónde:** [`rust_core/src/bin/pack_scmod.rs`](../rust_core/src/bin/pack_scmod.rs).
- **Problema observado:** En entornos Windows sin paso explícito de NDK, `pack_scmod` empaqueta binarios `libsc_net_core.so` (ARM64 y ARMv7) preexistentes. Si un `.so` antiguo no contiene los nuevos `#[no_mangle] pub extern "C" fn sc_voxel_*`, Android lanzará `EntryPointNotFoundException` en tiempo de ejecución al cargar un mundo.
- **Recomendación para Argon:** Añadir en `pack_scmod.rs` un chequeo obligatorio de tabla de símbolos ELF (buscando `sc_voxel_init_store`, `sc_voxel_record_cell`, `sc_voxel_queue_full_sync_for_peer`, `sc_voxel_poll_incoming_deltas`, `sc_voxel_flush_to_disk`) en cada `libsc_net_core.so` antes de empaquetar — fallando con mensaje claro o invocando `cargo ndk` si está disponible —, además de validar `VoxelDB` de punta a punta en el cliente/host Android tras los cambios.

---

## 5. Prompt Listo para Entregar a Argon (Fase 10)

```markdown
Actúa como el Arquitecto Principal y Orquestador de Sistemas de `SC2-NetCore` (`sc2-rust-mp`).
Toma como entrada el reporte técnico en `reports/ARCHITECTURE_RECOMMENDATIONS_FOR_ARGON.md` y diseña e implementa la **Fase 10: Hardening Multi-Cliente, Prioridad Espacial y Remeshing Presupuestado**.

### OBJETIVOS DE FASE 10
1. **Concurrencia Multi-Cliente y Relay (`P0`):**
   - Corregir colisiones globales de `seq` en `recent_block_seqs`, `recent_pickup_seqs` y `recent_subchunk_seqs` (`rust_core/src/net_worker.rs`) indexando por remitente.
   - Corregir `PendingSubChunkAck` para retirar únicamente al peer que confirmó ACK y eliminar el vuelo solo cuando todos los `targets` hayan confirmado.
   - Evitar envío duplicado P2P + Relay cuando el túnel directo está activo, y hacer `0x04` (ACK) y `0x0D` unicast hacia su destinatario real en `RelayHub` (`rust_core/src/relay_hub.rs`) con búsqueda `O(1)` (`peer_to_room`) y token de sesión del Host en `PacketRoomRegister`.
2. **Rendimiento y Prioridad Espacial en `SC-VoxelDB`:**
   - Añadir escritura agrupada / asíncrona en `world.wal` (Group Commit sin bloquear el hilo principal por cada celda) y auto-compactación al superar 4 MiB.
   - Ordenar la cola de `VoxelQueueFullSyncForPeer` por distancia radial al spawn/posición del jugador destino y evitar reenvíos completos innecesarios ante micro-desconexiones mediante revisión/checksum por sub-chunk.
3. **Fluidez en Cliente C# y Validación Multiplataforma:**
   - Implementar presupuesto de invalidación de malla por frame (`2..4` chunks por tick cercanos a la cámara) en `ApplyIncomingVoxelDeltasBatch` (`SubsystemMultiplayerBridge.cs`).
   - Modularizar `SubsystemMultiplayerBridge.cs` en archivos/clases enfocadas sin romper `SC2_EXTERNAL_REFS` ni API 1.9.5.1.
   - En `pack_scmod.rs`, verificar que los `.so` de Android exporten los símbolos `sc_voxel_*` (y recompilar vía `cargo ndk` si está disponible) antes de generar `SC2NetCore.scmod`.

### METODOLOGÍA OBLIGATORIA
- **Etapa 1 (Secuencial):** Verifica con `Mono.Cecil` (`tools/inspect_sc`) o lectura directa cualquier API/campo necesario y congela los cambios de contrato (`#[repr(C)]` con tests de `size_of` y `offset_of`).
- **Etapa 2 (3 Subagentes en Paralelo con fronteras de archivos estrictas):**
  - **Subagente A (`rust_core/src/net_protocol.rs`, `net_worker.rs`, `relay_hub.rs`, `bin/sc_relay_server.rs`)**
  - **Subagente B (`rust_core/src/voxel_db/*`, `lib.rs`, `bin/pack_scmod.rs`)**
  - **Subagente C (`csharp_bridge/*`)**
- **Etapa 3 (QA, Empaquetado y Despliegue):** Ejecuta `cargo test --release`, `dotnet build -c Release` (0 errores, 0 warnings), `pack_scmod`, reinicia `sc_relay_server.exe` en el puerto `28900`, documenta en `reports/PHASE_10_HARDENING_REPORT.md` y haz commit en `main`.
```
