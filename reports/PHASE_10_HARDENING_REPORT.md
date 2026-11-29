# Phase 10 Hardening Report — `SC2-NetCore` (`sc2-rust-mp`)

Base commit: `75eca7f` on `main`  
Architecture specification: [ARCHITECTURE_RECOMMENDATIONS_FOR_ARGON.md](../reports/ARCHITECTURE_RECOMMENDATIONS_FOR_ARGON.md)

---

## 1. P0 Multi-Client Protocol & Worker (`net_protocol.rs`, `net_worker.rs`)

- **Fix 1.1 — Per-Sender Sequence Deduplication (`0..=7`)**
  - In [net_protocol.rs](../rust_core/src/net_protocol.rs), added `ACK_SENDER_SHIFT` (`28`), `ACK_SENDER_MASK` (`0x7000_0000`), `ACK_SEQ_MASK` (`0x0FFF_FFFF`), and `pack_seq_with_sender`, along with sender-aware constructors/accessors on `PacketBlockChange` (`0x02`) and `PacketPickupEvent` (`0x0A`) while preserving their 24-byte wire layout.
  - In [net_worker.rs](../rust_core/src/net_worker.rs), replaced global deduplication queues with per-sender `[VecDeque<u32>; 8]` (`MAX_PLAYERS = 8`) indexed by `PacketBlockChange.player_id`, `PacketPickupEvent.picker_id`, and Host `0` for `PacketSubChunkSync` (`0x0D`).
- **Fix 1.2 — Compact 32-Bit `PacketAck (0x04)` & Multi-Client ACK Bitmask**
  - Packed `(is_subchunk, sender_id, raw_seq)` inside the existing 8-byte `PacketAck.ack_seq` using `SUBCHUNK_ACK_FLAG` (`0x8000_0000`), `pack_ack_seq`, `unpack_ack_seq`, `PacketAck::from_parts`, and `PacketAck::unpack`.
  - Replaced single-endpoint ACK completion checks with `pending_peer_mask: u8` on `PendingBlockAck` and `PendingSubChunkAck`, retiring reliable packets only when all targeted peers clear their bit.
  - Fixed direct 1-on-1 UDP fallback in `net_worker.rs`: restricted initial `relay_target` assignment to `room_code.is_some()` and removed the stale `&& active_remotes.is_empty()` guard in `resolve_room_targets` so direct peers register in `connected_peers` cleanly.
- **Fix 1.3 — P2P vs. Relay Duplicate Suppression**
  - Added `last_direct_rx: Option<Instant>` on `ConnectedPeer` with `DIRECT_P2P_TTL` (`3` seconds). `resolve_room_targets` and `resolve_subchunk_targets` send via Relay only if at least one targeted peer lacks verified direct P2P (or when `connected_peers` is empty in room mode).

---

## 2. Relay Hub Scalability, Unicast & Anti-Hijack (`relay_hub.rs`, `sc_relay_server.rs`)

- **Fix 2.1 — Lock-Free O(1) Lookup & Telemetry**
  - In [relay_hub.rs](../rust_core/src/relay_hub.rs), `relay_hub_loop` maintains an inverse `peer_to_room: HashMap<SocketAddr, [u8; 6]>` synchronized across `handle_room_register`, `detach_client_from_old_room`, `lookup_room_mut`, and `cleanup_expired_rooms`.
  - Exposed room telemetry via lock-free `active_room_count: Arc<AtomicUsize>` (`RelayHub::get_active_room_count()`).
- **Fix 2.2 — Unicast Routing for `0x04` ACKs & `0x0D` SubChunkSync**
  - `route_ack` routes client-originated `PACKET_TYPE_ACK` (`0x04`) exclusively to `room.host_addr`, eliminating client-to-client ACK broadcast amplification.
  - `route_subchunk_sync` reads `target_peer_id = (header.encoding_mode >> 4) & 0x0F` on Host-originated `PACKET_TYPE_SUBCHUNK_SYNC` (`0x0D`): `1..=7` routes unicast to `room.client_addrs[(target_peer_id - 1) as usize]`, while `0` broadcasts to all room clients.
- **Fix 2.3 — Anti-Room Hijacking**
  - `RoomSession` records `host_secret: u32` (packed from `PacketRoomRegister` `padding` and `reserved`). `handle_room_register` rejects `role == 1` takeover attempts on active rooms unless `src == existing.host_addr` or matching non-zero `host_secret`.
  - Updated startup banner in [sc_relay_server.rs](../rust_core/src/bin/sc_relay_server.rs).

---

## 3. SC-VoxelDB Performance & Incremental Sync (`voxel_db/`, `lib.rs`)

- **Fix 3.1 — Buffered WAL Group Commit & 4 MiB Auto-Compaction**
  - In [wal.rs](../rust_core/src/voxel_db/wal.rs), `WalWriter` wraps file appends in a `BufWriter` with `WAL_BUFFER_CAPACITY` (`64 * 1024` bytes) and exposes non-blocking `flush_buffer()`.
  - In [mod.rs](../rust_core/src/voxel_db/mod.rs), `WAL_AUTO_COMPACT_THRESHOLD_BYTES` (`4 * 1024 * 1024` bytes) triggers `flush_to_disk()` compaction into `world.scdb`.
  - In [lib.rs](../rust_core/src/lib.rs), `sc_voxel_poll_incoming_deltas` and `sc_voxel_get_stats` trigger `flush_wal_buffer()` per frame/poll without blocking on `sync_all`.
- **Fix 3.2 — Radial Chunk Priority & Target Peer Nibble**
  - `sc_rust_set_host_world_info` invokes `VoxelDbEngine::set_spawn_chunk` using the Host's chunk coordinates `(cx, cz)`.
  - `encode_sorted_subchunks` sorts non-empty sub-chunks by `radial_dist_sq` around `spawn_chunk` and encodes `target_peer_nibble` into bits `4..=7` of `encoding_mode` (keeping `SubChunkSyncHeader` at 20 bytes and masking `& 0x0F` in `decode_subchunk_packet`).
- **Fix 3.3 — Monotonic Incremental Sync per Peer**
  - `SubChunkDeltaStore` tracks monotonic `revision: u64` and `subchunk_revisions` per `SubChunkKey`.
  - `VoxelDbEngine` maintains `peer_synced_revision: [u64; 8]`, and `build_sync_packets_for_peer` emits only sub-chunks modified after that peer's last synced revision for `peer_id` in `1..=7`.

---

## 4. C# Bridge Modularization, Remesh Budget & Packager (`csharp_bridge/`, `pack_scmod.rs`)

- **Fix 4.1 — Frame-Bounded Chunk Remesh Budget**
  - In [SubsystemMultiplayerBridge.Voxel.cs](../csharp_bridge/SubsystemMultiplayerBridge.Voxel.cs) and [SubsystemMultiplayerBridge.cs](../csharp_bridge/SubsystemMultiplayerBridge.cs), `ApplyIncomingVoxelDeltasBatch()` queues touched `TerrainChunk.Coords` into `m_pendingRemeshChunks`, and `TickRemeshBudget()` drains up to `MaxRemeshChunksPerFrame = 4` chunks closest to the local player per frame via `DowngradeChunkNeighborhoodState(coords, 1, TerrainChunkState.InvalidLight, true)` + `UnpauseUpdateThread()`.
  - In [SubsystemMultiplayerBridge.Hud.cs](../csharp_bridge/SubsystemMultiplayerBridge.Hud.cs), `[SC2-NetCore Telemetry]` logs `remesh_q={m_pendingRemeshChunks.Count}`.
- **Fix 4.2 — `partial class` Split & Deterministic `FindPickupTwin`**
  - Modularized `SubsystemMultiplayerBridge` across 5 files:
    - [SubsystemMultiplayerBridge.cs](../csharp_bridge/SubsystemMultiplayerBridge.cs)
    - [SubsystemMultiplayerBridge.Voxel.cs](../csharp_bridge/SubsystemMultiplayerBridge.Voxel.cs)
    - [SubsystemMultiplayerBridge.Pickables.cs](../csharp_bridge/SubsystemMultiplayerBridge.Pickables.cs)
    - [SubsystemMultiplayerBridge.Atmosphere.cs](../csharp_bridge/SubsystemMultiplayerBridge.Atmosphere.cs)
    - [SubsystemMultiplayerBridge.Hud.cs](../csharp_bridge/SubsystemMultiplayerBridge.Hud.cs)
  - Updated `FindPickupTwin` to quantize candidate distance into 1 cm buckets (`DistanceBucketScale = 100f`) and break ties by earliest `CreationTime` then exact distance.
- **Fix 4.3 — Android ELF Symbol Verification in `pack_scmod`**
  - In [pack_scmod.rs](../rust_core/src/bin/pack_scmod.rs), added `check_elf_symbols_bytes`, `verify_android_elf_symbols`, and `try_rebuild_android_ndk` to detect missing `sc_voxel_*` exports in `arm64-v8a` / `armeabi-v7a` `.so` artifacts (with 3 unit tests).

---

## 5. Verification & Deployment Evidence

### Tests & Builds (Post-Edit)
- **Rust release test suite (`cargo test --release --manifest-path rust_core/Cargo.toml`)**: **76 passed, 0 failed**
  - `sc_net_core` unit tests: 60 passed, 0 failed
  - `pack_scmod` unit tests: 3 passed, 0 failed
  - `ffi_integration_tests`: 3 passed, 0 failed
  - `multi_client_and_chunk_tests`: 3 passed, 0 failed
  - `playit_tunnel_tests`: 2 passed, 0 failed
  - `room_relay_and_ping_tests`: 3 passed, 0 failed
  - `udp_loopback_tests`: 2 passed, 0 failed
- **C# Release build (`dotnet build csharp_bridge/SC2NetCoreBridge.csproj -c Release`)**:
  - `SC2NetCoreBridge.dll` (`78,848` bytes), `SC2_EXTERNAL_REFS` active — **0 Warnings, 0 Errors**.

### Packaging, Auto-Deploy & Android ABI Status (`pack_scmod`)
- Generated package: [SC2NetCore.scmod](../dist/SC2NetCore.scmod) (`2,691,092` bytes) containing all 5 `SubsystemMultiplayerBridge*.cs` source files, `SC2NetCoreBridge.dll`, and Windows native library `sc_net_core.native` (`515,584` bytes).
- Auto-deployed `SC2NetCore.scmod` + root `sc_net_core.dll` to all 4 detected directories:
  1. `%USERPROFILE%\AppData\Local\Packages\20961CandyRufusGames.Survivalcraft2_c7jxg4av36ap6\LocalState\`
  2. `%USERPROFILE%\Saved Games\Survivalcraft 2.3\`
  3. `%USERPROFILE%\Downloads\Survivalcraft_API_1.9.5.1_Windows\`
  4. `%USERPROFILE%\Downloads\Survivalcraft_API_Instance2\`
- **Android ABI Warning Observed**: `pack_scmod` emitted `[WARN/ANDROID-ABI]` because `cargo ndk` is unavailable on this Windows host; pre-existing Android `.so` files (`aarch64-linux-android` at `699,088` bytes and `armv7-linux-androideabi` at `508,720` bytes) lack `sc_voxel_init_store`, `sc_voxel_record_cell`, `sc_voxel_queue_full_sync_for_peer`, `sc_voxel_poll_incoming_deltas`, `sc_voxel_flush_to_disk`, and `sc_voxel_get_stats` and must be rebuilt with Android NDK before Android deployment.

### Active Relay Daemon
- Executable: [sc_relay_server.exe](../rust_core/target/release/sc_relay_server.exe)
- Process PID: `22516` (`sc_relay_server`)
- Verified UDP socket binding (`Get-NetUDPEndpoint`): `0.0.0.0:28900` (`OwningProcess: 22516`)
