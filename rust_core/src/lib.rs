//! SC2-NetCore - High-Performance Cross-Platform Multiplayer Core for Survivalcraft 2
//!
//! Provides zero-copy FFI contracts, non-blocking UDP background I/O, multi-client hub,
//! 6-character room codes with Anti-CGNAT relay fallback, playit.gg serverless tunnel support
//! with 48-bit Smart Codes (PLY-XXXXXXXXXXXX), RTT ping telemetry, reliable block delivery (ACK),
//! and MTU-safe chunk streaming between Survivalcraft 2 and Rust.

#![allow(linker_messages)]

pub mod chunk_codec;
pub mod ffi_types;
pub mod lan_discovery;
pub mod net_protocol;
pub mod net_worker;
pub mod playit_support;
pub mod relay_hub;
pub mod voxel_db;

use ffi_types::{
    BlockChangeFFI, CombatEventFFI, ContainerSyncFFI, CreatureSyncFFI, LanHostEntryFFI,
    PickableEventFFI, PickupEventFFI, PlayerStateFFI, ProjectileSyncFFI, RoomSocialFFI,
    WorldEventFFI, WorldHandshakeFFI,
};
use lan_discovery::{LanBeaconBroadcaster, LanDiscoveryScanner, LanHostMeta, LAN_DISCOVERY_PORT};
use net_worker::{NetworkMode, NetworkRuntime};
use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4};
use std::path::Path;
use std::sync::atomic::{AtomicPtr, AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock, RwLock};

/// Internal state container for the SC2-NetCore native engine.
pub struct CoreState {
    pub runtime: RwLock<NetworkRuntime>,
    pub ticks_processed: AtomicU64,
}

static STATE: AtomicPtr<CoreState> = AtomicPtr::new(std::ptr::null_mut());
static VOXEL_DB: OnceLock<Mutex<voxel_db::VoxelDbEngine>> = OnceLock::new();
static LAST_ERROR: OnceLock<Mutex<String>> = OnceLock::new();
static LAN_BROADCASTER: OnceLock<Mutex<Option<LanBeaconBroadcaster>>> = OnceLock::new();
static LAN_SCANNER: OnceLock<Mutex<Option<LanDiscoveryScanner>>> = OnceLock::new();

pub(crate) fn set_last_error(msg: impl Into<String>) {
    let lock = LAST_ERROR.get_or_init(|| Mutex::new(String::new()));
    if let Ok(mut guard) = lock.lock() {
        *guard = msg.into();
    }
}

pub(crate) fn clear_last_error() {
    if let Some(lock) = LAST_ERROR.get() {
        if let Ok(mut guard) = lock.lock() {
            guard.clear();
        }
    }
}

#[inline]
fn lan_broadcaster() -> &'static Mutex<Option<LanBeaconBroadcaster>> {
    LAN_BROADCASTER.get_or_init(|| Mutex::new(None))
}

#[inline]
fn lan_scanner() -> &'static Mutex<Option<LanDiscoveryScanner>> {
    LAN_SCANNER.get_or_init(|| Mutex::new(None))
}

#[inline]
fn voxel_db() -> &'static Mutex<voxel_db::VoxelDbEngine> {
    VOXEL_DB.get_or_init(|| Mutex::new(voxel_db::VoxelDbEngine::new()))
}

#[inline]
fn reset_voxel_peer_revisions() {
    if let Some(db_mutex) = VOXEL_DB.get() {
        if let Ok(mut db) = db_mutex.lock() {
            db.reset_all_peer_revisions();
        }
    }
}

pub const SC_NET_OK: i32 = 0;
pub const SC_NET_ERR: i32 = -1;

/// 1. Initializes the SC2-NetCore native engine in Offline mode: no sockets, no remotes.
#[no_mangle]
pub extern "C" fn sc_rust_init() -> i32 {
    let existing = STATE.load(Ordering::Acquire);
    if !existing.is_null() {
        return SC_NET_OK;
    }

    let runtime = match NetworkRuntime::start(NetworkMode::Offline, 0, None) {
        Ok(rt) => rt,
        Err(e) => {
            set_last_error(format!("Failed to initialize offline runtime: {}", e));
            return SC_NET_ERR;
        }
    };

    let state = Box::new(CoreState {
        runtime: RwLock::new(runtime),
        ticks_processed: AtomicU64::new(0),
    });

    let raw = Box::into_raw(state);
    match STATE.compare_exchange(
        std::ptr::null_mut(),
        raw,
        Ordering::AcqRel,
        Ordering::Acquire,
    ) {
        Ok(_) => SC_NET_OK,
        Err(_) => {
            unsafe {
                drop(Box::from_raw(raw));
            }
            SC_NET_OK
        }
    }
}

/// 2. Starts or configures the network background engine (Host Hub or Client).
#[no_mangle]
pub extern "C" fn sc_rust_start_network(
    mode: u8,
    bind_port: u16,
    remote_ip_packed_u32: u32,
    remote_port: u16,
) -> i32 {
    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        if sc_rust_init() != SC_NET_OK {
            return SC_NET_ERR;
        }
    }
    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = unsafe { &*state_ptr };

    let net_mode = NetworkMode::from(mode);
    let remote_addr = if remote_port > 0 {
        let ip = if remote_ip_packed_u32 == 0 {
            Ipv4Addr::LOCALHOST
        } else {
            Ipv4Addr::from(remote_ip_packed_u32.to_be_bytes())
        };
        Some(SocketAddr::V4(SocketAddrV4::new(ip, remote_port)))
    } else {
        None
    };

    let mut guard = state.runtime.write().unwrap();
    guard.shutdown();

    match NetworkRuntime::start(net_mode, bind_port, remote_addr) {
        Ok(new_runtime) => {
            *guard = new_runtime;
            reset_voxel_peer_revisions();
            clear_last_error();
            SC_NET_OK
        }
        Err(e) => {
            set_last_error(format!("UDP bind/start failed on port {}: {}", bind_port, e));
            SC_NET_ERR
        }
    }
}

/// 2b. Starts or configures the network background engine using a UTF-8 hostname/IP[:port] endpoint
/// resolved via `ToSocketAddrs` (preferring IPv4).
#[no_mangle]
pub unsafe extern "C" fn sc_rust_start_network_endpoint(
    mode: u8,
    bind_port: u16,
    endpoint_ptr: *const u8,
    endpoint_len: usize,
    default_port: u16,
) -> i32 {
    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        if sc_rust_init() != SC_NET_OK {
            return SC_NET_ERR;
        }
    }
    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let net_mode = NetworkMode::from(mode);
    let remote_addr = if !endpoint_ptr.is_null() && endpoint_len > 0 && endpoint_len <= 256 {
        let slice = std::slice::from_raw_parts(endpoint_ptr, endpoint_len);
        let endpoint_str = match std::str::from_utf8(slice) {
            Ok(s) => s.trim(),
            Err(_) => {
                set_last_error("Invalid UTF-8 in network endpoint");
                return SC_NET_ERR;
            }
        };
        if endpoint_str.is_empty() {
            None
        } else {
            match net_worker::resolve_ipv4_endpoint(endpoint_str, default_port) {
                Ok(v4) => Some(SocketAddr::V4(v4)),
                Err(e) => {
                    set_last_error(e);
                    return SC_NET_ERR;
                }
            }
        }
    } else if default_port > 0 && net_mode == NetworkMode::Client {
        Some(SocketAddr::V4(SocketAddrV4::new(
            Ipv4Addr::LOCALHOST,
            default_port,
        )))
    } else {
        None
    };

    let mut guard = state.runtime.write().unwrap();
    guard.shutdown();

    match NetworkRuntime::start(net_mode, bind_port, remote_addr) {
        Ok(new_runtime) => {
            *guard = new_runtime;
            reset_voxel_peer_revisions();
            clear_last_error();
            SC_NET_OK
        }
        Err(e) => {
            set_last_error(format!("UDP bind/start failed on port {}: {}", bind_port, e));
            SC_NET_ERR
        }
    }
}

/// 3. Core per-frame synchronization tick called from Survivalcraft 2's `Update(float dt)`.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_sync_tick(
    local_player: *const PlayerStateFFI,
    remote_players_out: *mut PlayerStateFFI,
    max_remotes: usize,
) -> usize {
    if local_player.is_null() || remote_players_out.is_null() || max_remotes == 0 {
        return 0;
    }

    let align = std::mem::align_of::<PlayerStateFFI>();
    if (local_player as usize) % align != 0 || (remote_players_out as usize) % align != 0 {
        return 0;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return 0;
    }
    let state = &*state_ptr;

    let local = *local_player;
    state.ticks_processed.fetch_add(1, Ordering::Relaxed);

    let guard = state.runtime.read().unwrap();
    guard.sync_tick(local, remote_players_out, max_remotes)
}

/// 4. Pushes a local block mutation event to the network queue with reliable delivery (ACK).
#[no_mangle]
pub unsafe extern "C" fn sc_rust_push_block_change(change: *const BlockChangeFFI) -> i32 {
    if change.is_null() {
        return SC_NET_ERR;
    }

    let align = std::mem::align_of::<BlockChangeFFI>();
    if (change as usize) % align != 0 {
        return SC_NET_ERR;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let val = *change;
    let guard = state.runtime.read().unwrap();
    if guard.push_block_change(val) {
        SC_NET_OK
    } else {
        SC_NET_ERR
    }
}

/// 5. Polls pending remote block mutation events received over the network.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_poll_block_changes(
    changes_out: *mut BlockChangeFFI,
    max_changes: usize,
) -> usize {
    if changes_out.is_null() || max_changes == 0 {
        return 0;
    }

    let align = std::mem::align_of::<BlockChangeFFI>();
    if (changes_out as usize) % align != 0 {
        return 0;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return 0;
    }
    let state = &*state_ptr;

    let guard = state.runtime.read().unwrap();
    guard.poll_block_changes(changes_out, max_changes)
}

/// 5b. Pushes a ground-item pickup performed by the local player, so peers can delete the matching
/// `Pickable` on their own world instead of leaving a ghost on the ground.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_push_pickup_event(event: *const PickupEventFFI) -> i32 {
    if event.is_null() {
        return SC_NET_ERR;
    }

    let align = std::mem::align_of::<PickupEventFFI>();
    if (event as usize) % align != 0 {
        return SC_NET_ERR;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let val = *event;
    let guard = state.runtime.read().unwrap();
    if guard.push_pickup_event(val) {
        SC_NET_OK
    } else {
        SC_NET_ERR
    }
}

/// 5c. Polls pending ground-item pickups reported by remote players.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_poll_pickup_events(
    events_out: *mut PickupEventFFI,
    max_events: usize,
) -> usize {
    if events_out.is_null() || max_events == 0 {
        return 0;
    }

    let align = std::mem::align_of::<PickupEventFFI>();
    if (events_out as usize) % align != 0 {
        return 0;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return 0;
    }
    let state = &*state_ptr;

    let guard = state.runtime.read().unwrap();
    guard.poll_pickup_events(events_out, max_events)
}

/// 5d. Pushes a discrete world event (Packet 0x0E) to the outgoing network queue.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_push_world_event(event: *const WorldEventFFI) -> i32 {
    if event.is_null() {
        return SC_NET_ERR;
    }

    let align = std::mem::align_of::<WorldEventFFI>();
    if (event as usize) % align != 0 {
        return SC_NET_ERR;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let val = *event;
    let guard = state.runtime.read().unwrap();
    if guard.push_world_event(val) {
        SC_NET_OK
    } else {
        SC_NET_ERR
    }
}

/// 5e. Polls pending discrete world events (Packet 0x0E) received from remote peers.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_poll_world_events(
    out_ptr: *mut WorldEventFFI,
    max_len: i32,
) -> i32 {
    if out_ptr.is_null() || max_len <= 0 {
        return 0;
    }

    let align = std::mem::align_of::<WorldEventFFI>();
    if (out_ptr as usize) % align != 0 {
        return 0;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return 0;
    }
    let state = &*state_ptr;

    let guard = state.runtime.read().unwrap();
    let count = guard.poll_world_events(out_ptr, max_len as usize);
    count.min(i32::MAX as usize) as i32
}

/// 5f. Pushes an authoritative Pickable lifecycle event (Packet 0x0B) to the reliable outgoing queue.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_push_pickable_event(event: *const PickableEventFFI) -> i32 {
    if event.is_null() {
        return SC_NET_ERR;
    }

    let align = std::mem::align_of::<PickableEventFFI>();
    if (event as usize) % align != 0 {
        return SC_NET_ERR;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let val = *event;
    let guard = state.runtime.read().unwrap();
    if guard.push_pickable_event(val) {
        SC_NET_OK
    } else {
        SC_NET_ERR
    }
}

/// 5g. Polls pending authoritative Pickable lifecycle events (Packet 0x0B) received from remote peers.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_poll_pickable_events(
    out_ptr: *mut PickableEventFFI,
    max_len: i32,
) -> i32 {
    if out_ptr.is_null() || max_len <= 0 {
        return 0;
    }

    let align = std::mem::align_of::<PickableEventFFI>();
    if (out_ptr as usize) % align != 0 {
        return 0;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return 0;
    }
    let state = &*state_ptr;

    let guard = state.runtime.read().unwrap();
    let count = guard.poll_pickable_events(out_ptr, max_len as usize);
    count.min(i32::MAX as usize) as i32
}

/// 5h. Pushes an authoritative container/sign sync packet (Packet 0x10) to the reliable outgoing queue.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_push_container_sync(data: *const ContainerSyncFFI) -> i32 {
    if data.is_null() {
        return SC_NET_ERR;
    }

    let align = std::mem::align_of::<ContainerSyncFFI>();
    if (data as usize) % align != 0 {
        return SC_NET_ERR;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let val = *data;
    let guard = state.runtime.read().unwrap();
    if guard.push_container_sync(val) {
        SC_NET_OK
    } else {
        SC_NET_ERR
    }
}

/// 5i. Polls pending authoritative container/sign sync packets (Packet 0x10) received from remote peers.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_poll_container_sync(
    out_ptr: *mut ContainerSyncFFI,
    max_len: i32,
) -> i32 {
    if out_ptr.is_null() || max_len <= 0 {
        return 0;
    }

    let align = std::mem::align_of::<ContainerSyncFFI>();
    if (out_ptr as usize) % align != 0 {
        return 0;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return 0;
    }
    let state = &*state_ptr;

    let guard = state.runtime.read().unwrap();
    let count = guard.poll_container_sync(out_ptr, max_len as usize);
    count.min(i32::MAX as usize) as i32
}

/// 5j. Pushes an authoritative projectile sync packet (Packet 0x11) to the outgoing queue.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_push_projectile_sync(data: *const ProjectileSyncFFI) -> i32 {
    if data.is_null() {
        return SC_NET_ERR;
    }

    let align = std::mem::align_of::<ProjectileSyncFFI>();
    if (data as usize) % align != 0 {
        return SC_NET_ERR;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let val = *data;
    let guard = state.runtime.read().unwrap();
    if guard.push_projectile_sync(val) {
        SC_NET_OK
    } else {
        SC_NET_ERR
    }
}

/// 5k. Polls pending authoritative projectile sync packets (Packet 0x11) received from remote peers.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_poll_projectile_sync(
    out_ptr: *mut ProjectileSyncFFI,
    max_len: i32,
) -> i32 {
    if out_ptr.is_null() || max_len <= 0 {
        return 0;
    }

    let align = std::mem::align_of::<ProjectileSyncFFI>();
    if (out_ptr as usize) % align != 0 {
        return 0;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return 0;
    }
    let state = &*state_ptr;

    let guard = state.runtime.read().unwrap();
    let count = guard.poll_projectile_sync(out_ptr, max_len as usize);
    count.min(i32::MAX as usize) as i32
}

/// 5l. Pushes an authoritative combat/damage/vital/respawn/PvP packet (Packet 0x12) to the reliable outgoing queue.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_push_combat_event(data: *const CombatEventFFI) -> i32 {
    if data.is_null() {
        return SC_NET_ERR;
    }

    let align = std::mem::align_of::<CombatEventFFI>();
    if (data as usize) % align != 0 {
        return SC_NET_ERR;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let val = *data;
    let guard = state.runtime.read().unwrap();
    if guard.push_combat_event(val) {
        SC_NET_OK
    } else {
        SC_NET_ERR
    }
}

/// 5m. Polls pending authoritative combat/damage/vital/respawn/PvP packets (Packet 0x12) received from remote peers.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_poll_combat_event(
    out_ptr: *mut CombatEventFFI,
    max_len: i32,
) -> i32 {
    if out_ptr.is_null() || max_len <= 0 {
        return 0;
    }

    let align = std::mem::align_of::<CombatEventFFI>();
    if (out_ptr as usize) % align != 0 {
        return 0;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return 0;
    }
    let state = &*state_ptr;

    let guard = state.runtime.read().unwrap();
    let count = guard.poll_combat_event(out_ptr, max_len as usize);
    count.min(i32::MAX as usize) as i32
}

/// 5n. Pushes an authoritative creature sync packet (Packet 0x0C) to the outgoing queue.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_push_creature_sync(data: *const CreatureSyncFFI) -> i32 {
    if data.is_null() {
        return SC_NET_ERR;
    }

    let align = std::mem::align_of::<CreatureSyncFFI>();
    if (data as usize) % align != 0 {
        return SC_NET_ERR;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let val = *data;
    let guard = state.runtime.read().unwrap();
    if guard.push_creature_sync(val) {
        SC_NET_OK
    } else {
        SC_NET_ERR
    }
}

/// 5o. Polls pending authoritative creature sync packets (Packet 0x0C) received from remote peers.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_poll_creature_sync(
    out_ptr: *mut CreatureSyncFFI,
    max_len: i32,
) -> i32 {
    if out_ptr.is_null() || max_len <= 0 {
        return 0;
    }

    let align = std::mem::align_of::<CreatureSyncFFI>();
    if (out_ptr as usize) % align != 0 {
        return 0;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return 0;
    }
    let state = &*state_ptr;

    let guard = state.runtime.read().unwrap();
    let count = guard.poll_creature_sync(out_ptr, max_len as usize);
    count.min(i32::MAX as usize) as i32
}

/// 5p. Pushes an authoritative room social/chat/profile/UX/persistence packet (Packet 0x0F) to the reliable outgoing queue.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_push_room_social(data: *const RoomSocialFFI) -> i32 {
    if data.is_null() {
        return SC_NET_ERR;
    }

    let align = std::mem::align_of::<RoomSocialFFI>();
    if (data as usize) % align != 0 {
        return SC_NET_ERR;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let val = *data;
    let guard = state.runtime.read().unwrap();
    if guard.push_room_social(val) {
        SC_NET_OK
    } else {
        SC_NET_ERR
    }
}

/// 5q. Polls pending authoritative room social/chat/profile/UX/persistence packets (Packet 0x0F) received from remote peers.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_poll_room_social(
    out_ptr: *mut RoomSocialFFI,
    max_len: i32,
) -> i32 {
    if out_ptr.is_null() || max_len <= 0 {
        return 0;
    }

    let align = std::mem::align_of::<RoomSocialFFI>();
    if (out_ptr as usize) % align != 0 {
        return 0;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return 0;
    }
    let state = &*state_ptr;

    let guard = state.runtime.read().unwrap();
    let count = guard.poll_room_social(out_ptr, max_len as usize);
    count.min(i32::MAX as usize) as i32
}

/// 6. Compresses and fragments a terrain chunk for MTU-safe streaming.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_compress_and_queue_chunk(
    chunk_x: i32,
    chunk_z: i32,
    cells_ptr: *const i32,
    cells_len: usize,
) -> i32 {
    if cells_ptr.is_null() || cells_len == 0 {
        return SC_NET_ERR;
    }
    let align = std::mem::align_of::<i32>();
    if (cells_ptr as usize) % align != 0 {
        return SC_NET_ERR;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let cells = std::slice::from_raw_parts(cells_ptr, cells_len);
    let guard = state.runtime.read().unwrap();
    if guard.compress_and_queue_chunk(chunk_x, chunk_z, cells) {
        SC_NET_OK
    } else {
        SC_NET_ERR
    }
}

/// 7. Polls fully reassembled and decompressed chunks received over the network.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_poll_decompressed_chunk(
    chunk_x_out: *mut i32,
    chunk_z_out: *mut i32,
    cells_out: *mut i32,
    max_cells: usize,
) -> usize {
    if chunk_x_out.is_null() || chunk_z_out.is_null() || cells_out.is_null() || max_cells == 0 {
        return 0;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return 0;
    }
    let state = &*state_ptr;

    let guard = state.runtime.read().unwrap();
    if let Some(chunk) = guard.poll_decompressed_chunk() {
        *chunk_x_out = chunk.chunk_x;
        *chunk_z_out = chunk.chunk_z;
        let count = chunk.cells.len().min(max_cells);
        std::ptr::copy_nonoverlapping(chunk.cells.as_ptr(), cells_out, count);
        count
    } else {
        0
    }
}

/// 8. Joins or hosts a game room using a 6-character room code via the Anti-CGNAT Relay Hub.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_join_or_host_room(
    mode: u8,
    bind_port: u16,
    relay_ip_u32: u32,
    relay_port: u16,
    room_code_ptr: *const u8,
) -> i32 {
    if room_code_ptr.is_null() {
        return SC_NET_ERR;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        if sc_rust_init() != SC_NET_OK {
            return SC_NET_ERR;
        }
    }
    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let mut room_code = [0u8; 6];
    std::ptr::copy_nonoverlapping(room_code_ptr, room_code.as_mut_ptr(), 6);

    let net_mode = NetworkMode::from(mode);
    let relay_ip = if relay_ip_u32 == 0 {
        Ipv4Addr::LOCALHOST
    } else {
        Ipv4Addr::from(relay_ip_u32.to_be_bytes())
    };
    let relay_addr = SocketAddr::V4(SocketAddrV4::new(relay_ip, relay_port));

    let mut guard = state.runtime.write().unwrap();
    guard.shutdown();

    match NetworkRuntime::start_with_room(net_mode, bind_port, relay_addr, room_code) {
        Ok(new_runtime) => {
            *guard = new_runtime;
            reset_voxel_peer_revisions();
            SC_NET_OK
        }
        Err(_) => SC_NET_ERR,
    }
}

/// 8b. Joins or hosts a game room using a UTF-8 Relay hostname/IP[:port] endpoint resolved via DNS (`ToSocketAddrs` -> IPv4).
#[no_mangle]
pub unsafe extern "C" fn sc_rust_join_or_host_room_endpoint(
    mode: u8,
    bind_port: u16,
    relay_endpoint_ptr: *const u8,
    relay_endpoint_len: usize,
    default_port: u16,
    room_code_ptr: *const u8,
) -> i32 {
    if room_code_ptr.is_null()
        || relay_endpoint_ptr.is_null()
        || relay_endpoint_len == 0
        || relay_endpoint_len > 256
    {
        return SC_NET_ERR;
    }

    let endpoint_slice = std::slice::from_raw_parts(relay_endpoint_ptr, relay_endpoint_len);
    let endpoint_str = match std::str::from_utf8(endpoint_slice) {
        Ok(s) => s.trim(),
        Err(_) => {
            set_last_error("Invalid UTF-8 in relay endpoint");
            return SC_NET_ERR;
        }
    };

    let relay_v4 = match net_worker::resolve_ipv4_endpoint(endpoint_str, default_port) {
        Ok(v4) => v4,
        Err(e) => {
            set_last_error(e);
            return SC_NET_ERR;
        }
    };

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        if sc_rust_init() != SC_NET_OK {
            return SC_NET_ERR;
        }
    }
    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let mut room_code = [0u8; 6];
    std::ptr::copy_nonoverlapping(room_code_ptr, room_code.as_mut_ptr(), 6);

    let net_mode = NetworkMode::from(mode);
    let relay_addr = SocketAddr::V4(relay_v4);

    let mut guard = state.runtime.write().unwrap();
    guard.shutdown();

    match NetworkRuntime::start_with_room(net_mode, bind_port, relay_addr, room_code) {
        Ok(new_runtime) => {
            *guard = new_runtime;
            reset_voxel_peer_revisions();
            clear_last_error();
            SC_NET_OK
        }
        Err(e) => {
            set_last_error(format!(
                "Failed to start room socket on port {}: {}",
                bind_port, e
            ));
            SC_NET_ERR
        }
    }
}

/// 9. Retrieves real-time network telemetry (Ping in ms, connected peer count, and status).
#[no_mangle]
pub unsafe extern "C" fn sc_rust_get_network_stats(
    ping_ms_out: *mut u32,
    connected_peers_out: *mut u32,
    status_out: *mut u8,
) -> i32 {
    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let guard = state.runtime.read().unwrap();
    let (ping, peers, status) = guard.get_stats();

    if !ping_ms_out.is_null() {
        *ping_ms_out = ping;
    }
    if !connected_peers_out.is_null() {
        *connected_peers_out = peers;
    }
    if !status_out.is_null() {
        *status_out = status;
    }

    SC_NET_OK
}

/// 9b. Reads the player id this endpoint stamps on its outgoing packets (0 = Host, 1..7 = clients).
/// C# needs it to drop only its own state updates instead of assuming every peer is id 0.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_get_assigned_player_id(assigned_id_out: *mut u8) -> i32 {
    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let guard = state.runtime.read().unwrap();
    if !assigned_id_out.is_null() {
        *assigned_id_out = guard.assigned_player_id();
    }

    SC_NET_OK
}

/// 9c. Writes the currently active 6-byte room code into `code_out` (reflecting any automatic
/// Host collision retry). Returns 6 on success, or 0 if no room code is active.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_get_active_room_code(
    code_out: *mut u8,
    max_len: usize,
) -> usize {
    if code_out.is_null() || max_len < 6 {
        return 0;
    }
    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return 0;
    }
    let state = &*state_ptr;
    let guard = state.runtime.read().unwrap();
    match guard.active_room_code() {
        Some(code) => {
            std::ptr::copy_nonoverlapping(code.as_ptr(), code_out, 6);
            6
        }
        None => 0,
    }
}

/// 10. Connects to a Host via playit.gg using either a Smart Code (PLY-XXXXXXXXXXXX) or public endpoint (domain/IP:port).
#[no_mangle]
pub unsafe extern "C" fn sc_rust_connect_playit(
    endpoint_or_code_ptr: *const u8,
    len: usize,
) -> i32 {
    if endpoint_or_code_ptr.is_null() || len == 0 || len > 256 {
        return SC_NET_ERR;
    }

    let slice = std::slice::from_raw_parts(endpoint_or_code_ptr, len);
    let input_str = match std::str::from_utf8(slice) {
        Ok(s) => s.trim(),
        Err(_) => {
            set_last_error("Invalid UTF-8 in Playit endpoint");
            return SC_NET_ERR;
        }
    };

    let target_addr = match playit_support::resolve_or_decode(input_str) {
        Ok(addr) => SocketAddr::V4(addr),
        Err(e) => {
            set_last_error(format!("Playit/endpoint error: {}", e));
            return SC_NET_ERR;
        }
    };

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        if sc_rust_init() != SC_NET_OK {
            return SC_NET_ERR;
        }
    }
    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let mut guard = state.runtime.write().unwrap();
    guard.shutdown();

    match NetworkRuntime::start(NetworkMode::Client, 0, Some(target_addr)) {
        Ok(new_runtime) => {
            *guard = new_runtime;
            reset_voxel_peer_revisions();
            clear_last_error();
            SC_NET_OK
        }
        Err(e) => {
            set_last_error(format!("Failed to start client socket: {}", e));
            SC_NET_ERR
        }
    }
}

/// 11. Starts local Host UDP engine on port 28910 and generates a 16-character Playit Smart Code (PLY-XXXXXXXXXXXX).
#[no_mangle]
pub unsafe extern "C" fn sc_rust_generate_playit_code(
    public_endpoint_ptr: *const u8,
    len: usize,
    code_out_ptr: *mut u8,
    max_out: usize,
) -> usize {
    if public_endpoint_ptr.is_null() || code_out_ptr.is_null() || len == 0 || max_out < playit_support::SMART_CODE_LEN {
        return 0;
    }

    let slice = std::slice::from_raw_parts(public_endpoint_ptr, len);
    let input_str = match std::str::from_utf8(slice) {
        Ok(s) => s.trim(),
        Err(_) => {
            set_last_error("Invalid UTF-8 in Playit endpoint");
            return 0;
        }
    };

    let smart_code = match playit_support::encode_endpoint_to_smart_code(input_str) {
        Ok(code) => code,
        Err(e) => {
            set_last_error(format!("Playit endpoint error: {}", e));
            return 0;
        }
    };

    let code_bytes = smart_code.as_bytes();
    if code_bytes.len() > max_out {
        set_last_error("Output buffer too small for Playit Smart Code");
        return 0;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        if sc_rust_init() != SC_NET_OK {
            return 0;
        }
    }
    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return 0;
    }
    let state = &*state_ptr;

    let mut guard = state.runtime.write().unwrap();
    guard.shutdown();

    // Start UDP Host engine on port 28910 (standard Survivalcraft 2 multiplayer port forwarded by playit.gg)
    match NetworkRuntime::start(NetworkMode::Host, playit_support::DEFAULT_PLAYIT_LOCAL_PORT, None) {
        Ok(new_runtime) => {
            *guard = new_runtime;
            reset_voxel_peer_revisions();
            clear_last_error();
        }
        Err(e) => {
            set_last_error(format!(
                "Failed to bind UDP port {}: {}",
                playit_support::DEFAULT_PLAYIT_LOCAL_PORT,
                e
            ));
            return 0;
        }
    }

    std::ptr::copy_nonoverlapping(code_bytes.as_ptr(), code_out_ptr, code_bytes.len());
    code_bytes.len()
}

/// 12. Gracefully shuts down the SC2-NetCore runtime, flushes & closes SC-VoxelDB, stops LAN
/// discovery threads, and cleans up resources.
#[no_mangle]
pub extern "C" fn sc_rust_shutdown() {
    sc_rust_lan_stop_broadcast();
    sc_rust_lan_stop_scan();
    if let Some(db_mutex) = VOXEL_DB.get() {
        if let Ok(mut db) = db_mutex.lock() {
            let _ = db.close();
        }
    }
    let old = STATE.swap(std::ptr::null_mut(), Ordering::AcqRel);
    if !old.is_null() {
        unsafe {
            drop(Box::from_raw(old));
        }
    }
}

/// 12b. Copies the last native network/FFI diagnostic error message (UTF-8) into `buf_out`.
/// Returns the number of bytes written (`0` if no error is recorded).
///
/// # Safety
/// `buf_out` must be valid for writes of `max_len` bytes when non-null.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_get_last_error(buf_out: *mut u8, max_len: usize) -> usize {
    if buf_out.is_null() || max_len == 0 {
        return 0;
    }
    let Some(lock) = LAST_ERROR.get() else {
        return 0;
    };
    let Ok(guard) = lock.lock() else {
        return 0;
    };
    if guard.is_empty() {
        return 0;
    }
    let bytes = guard.as_bytes();
    let mut len = bytes.len().min(max_len);
    while len > 0 && std::str::from_utf8(&bytes[..len]).is_err() {
        len -= 1;
    }
    std::ptr::copy_nonoverlapping(bytes.as_ptr(), buf_out, len);
    len
}

/// 12c. Starts or updates lightweight UDP broadcast LAN host announcements on port 28911.
/// Degrades gracefully if broadcast is restricted by the OS/Wi-Fi AP.
///
/// # Safety
/// Non-null buffer pointers must be valid for reads of their corresponding `*_len` bytes.
#[allow(clippy::too_many_arguments)]
#[no_mangle]
pub unsafe extern "C" fn sc_rust_lan_start_broadcast(
    host_port: u16,
    player_count: u8,
    max_players: u8,
    game_mode: u8,
    host_name_ptr: *const u8,
    host_name_len: usize,
    world_name_ptr: *const u8,
    world_name_len: usize,
    extra_broadcasts_ptr: *const u8,
    extra_broadcasts_len: usize,
) -> i32 {
    if host_port == 0 {
        set_last_error("Invalid LAN host port 0");
        return SC_NET_ERR;
    }
    let host_name = if !host_name_ptr.is_null() && host_name_len > 0 {
        std::slice::from_raw_parts(host_name_ptr, host_name_len.min(128))
    } else {
        b"Host"
    };
    let world_name = if !world_name_ptr.is_null() && world_name_len > 0 {
        std::slice::from_raw_parts(world_name_ptr, world_name_len.min(128))
    } else {
        b"LAN"
    };
    let extra_csv = if !extra_broadcasts_ptr.is_null() && extra_broadcasts_len > 0 {
        let slice = std::slice::from_raw_parts(extra_broadcasts_ptr, extra_broadcasts_len.min(512));
        std::str::from_utf8(slice).unwrap_or("")
    } else {
        ""
    };

    let meta = LanHostMeta::new(
        host_port,
        player_count,
        max_players,
        game_mode,
        host_name,
        world_name,
    );

    let Ok(mut guard) = lan_broadcaster().lock() else {
        return SC_NET_ERR;
    };
    if let Some(ref existing) = *guard {
        existing.update_meta(meta, extra_csv, LAN_DISCOVERY_PORT);
        return SC_NET_OK;
    }
    match LanBeaconBroadcaster::start(LAN_DISCOVERY_PORT, meta, extra_csv) {
        Ok(b) => {
            *guard = Some(b);
            SC_NET_OK
        }
        Err(e) => {
            set_last_error(format!("LAN broadcast init failed: {}", e));
            SC_NET_ERR
        }
    }
}

/// 12d. Stops LAN host UDP broadcast announcements.
#[no_mangle]
pub extern "C" fn sc_rust_lan_stop_broadcast() {
    if let Some(lock) = LAN_BROADCASTER.get() {
        if let Ok(mut guard) = lock.lock() {
            if let Some(mut b) = guard.take() {
                b.shutdown();
            }
        }
    }
}

/// 12e. Starts lightweight UDP broadcast LAN host scanning on port 28911 (with ephemeral fallback).
///
/// # Safety
/// `extra_broadcasts_ptr` must be valid for reads of `extra_broadcasts_len` bytes when non-null.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_lan_start_scan(
    extra_broadcasts_ptr: *const u8,
    extra_broadcasts_len: usize,
) -> i32 {
    let extra_csv = if !extra_broadcasts_ptr.is_null() && extra_broadcasts_len > 0 {
        let slice = std::slice::from_raw_parts(extra_broadcasts_ptr, extra_broadcasts_len.min(512));
        std::str::from_utf8(slice).unwrap_or("")
    } else {
        ""
    };

    let Ok(mut guard) = lan_scanner().lock() else {
        return SC_NET_ERR;
    };
    if let Some(mut old) = guard.take() {
        old.shutdown();
    }
    match LanDiscoveryScanner::start(LAN_DISCOVERY_PORT, extra_csv) {
        Ok(scanner) => {
            *guard = Some(scanner);
            SC_NET_OK
        }
        Err(e) => {
            set_last_error(format!("LAN scan init failed: {}", e));
            SC_NET_ERR
        }
    }
}

/// 12f. Stops LAN host UDP scanning.
#[no_mangle]
pub extern "C" fn sc_rust_lan_stop_scan() {
    if let Some(lock) = LAN_SCANNER.get() {
        if let Ok(mut guard) = lock.lock() {
            if let Some(mut s) = guard.take() {
                s.shutdown();
            }
        }
    }
}

/// 12g. Polls currently discovered LAN hosts into `out_ptr` (up to `max_len` entries).
///
/// # Safety
/// `out_ptr` must be aligned to `LanHostEntryFFI` and valid for writes of `max_len` entries.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_lan_poll_hosts(
    out_ptr: *mut LanHostEntryFFI,
    max_len: usize,
) -> usize {
    if out_ptr.is_null() || max_len == 0 {
        return 0;
    }
    let align = std::mem::align_of::<LanHostEntryFFI>();
    if !(out_ptr as usize).is_multiple_of(align) {
        return 0;
    }
    let Some(lock) = LAN_SCANNER.get() else {
        return 0;
    };
    let Ok(guard) = lock.lock() else {
        return 0;
    };
    let Some(ref scanner) = *guard else {
        return 0;
    };
    let entries = scanner.snapshot_hosts(max_len);
    for (i, entry) in entries.iter().enumerate() {
        std::ptr::write(out_ptr.add(i), *entry);
    }
    entries.len()
}

/// 13. Sets Host world metadata (seed, time of day, game mode, host position) for transmission to clients.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_set_host_world_info(info: *const WorldHandshakeFFI) -> i32 {
    if info.is_null() {
        return SC_NET_ERR;
    }

    let handshake = std::ptr::read_unaligned(info);
    if handshake.host_x.is_finite() && handshake.host_z.is_finite() {
        if let Ok(mut db) = voxel_db().lock() {
            let cx = (handshake.host_x.floor() as i32).div_euclid(16);
            let cz = (handshake.host_z.floor() as i32).div_euclid(16);
            db.set_spawn_chunk(cx, cz);
        }
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        if sc_rust_init() != SC_NET_OK {
            return SC_NET_ERR;
        }
    }
    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let guard = state.runtime.read().unwrap();
    if guard.set_host_world_info(handshake) {
        SC_NET_OK
    } else {
        SC_NET_ERR
    }
}

/// 14. Polls incoming World Handshake received from Host (returns SC_NET_OK if available, SC_NET_ERR otherwise).
#[no_mangle]
pub unsafe extern "C" fn sc_rust_poll_world_info(info_out: *mut WorldHandshakeFFI) -> i32 {
    if info_out.is_null() {
        return SC_NET_ERR;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }
    let state = &*state_ptr;

    let guard = state.runtime.read().unwrap();
    if let Some(info) = guard.poll_world_info() {
        std::ptr::write_unaligned(info_out, info);
        SC_NET_OK
    } else {
        SC_NET_ERR
    }
}

/// 15. Initializes or opens the persistent SC-VoxelDB store for a world directory.
/// Returns the number of restored voxel cells (`>= 0`) on success, or `SC_NET_ERR` (`-1`) on failure.
#[no_mangle]
pub unsafe extern "C" fn sc_voxel_init_store(world_path_ptr: *const u8, path_len: i32) -> i32 {
    if world_path_ptr.is_null() || path_len <= 0 {
        return SC_NET_ERR;
    }
    let len = path_len as usize;
    if len > 32768 {
        return SC_NET_ERR;
    }

    let slice = std::slice::from_raw_parts(world_path_ptr, len);
    let path_str = match std::str::from_utf8(slice) {
        Ok(s) => s.trim_end_matches('\0'),
        Err(_) => return SC_NET_ERR,
    };
    if path_str.is_empty() {
        return SC_NET_ERR;
    }

    let Ok(mut db) = voxel_db().lock() else {
        return SC_NET_ERR;
    };
    match db.init_store(Path::new(path_str)) {
        Ok(loaded_subchunks) => loaded_subchunks.min(i32::MAX as usize) as i32,
        Err(_) => SC_NET_ERR,
    }
}

/// 16. Records a voxel cell mutation into the persistent SC-VoxelDB store.
/// Returns `1` if the cell was recorded/updated, `0` if unchanged or out-of-bounds, or `SC_NET_ERR` (`-1`) on error.
#[no_mangle]
pub extern "C" fn sc_voxel_record_cell(x: i32, y: i32, z: i32, value: i32) -> i32 {
    let Ok(mut db) = voxel_db().lock() else {
        return SC_NET_ERR;
    };
    if db.record_cell(x, y, z, value) {
        1
    } else {
        0
    }
}

/// 16b. Records a preexisting-world baseline diff cell only if absent or different from the stored value.
/// Returns `1` if newly inserted/updated, `0` if already identical or out-of-bounds, or `SC_NET_ERR` (`-1`) on error.
#[no_mangle]
pub extern "C" fn sc_voxel_record_baseline_cell(x: i32, y: i32, z: i32, value: i32) -> i32 {
    let Ok(mut db) = voxel_db().lock() else {
        return SC_NET_ERR;
    };
    if db.record_baseline_cell(x, y, z, value) {
        1
    } else {
        0
    }
}

/// 17. Builds MTU-safe SC-VoxelDB sync packets (`0x0D`) and queues them for reliable delivery to `peer_id` (`0` = all peers).
/// Returns the number of queued packets (`>= 0`), or `SC_NET_ERR` (`-1`) if the network runtime is uninitialized.
#[no_mangle]
pub extern "C" fn sc_voxel_queue_full_sync_for_peer(peer_id: u8) -> i32 {
    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return SC_NET_ERR;
    }

    let packets = {
        let Ok(mut db) = voxel_db().lock() else {
            return SC_NET_ERR;
        };
        db.build_sync_packets_for_peer(peer_id, net_protocol::MAX_SUBCHUNK_PAYLOAD_LEN)
    };

    let state = unsafe { &*state_ptr };
    let guard = state.runtime.read().unwrap();
    let queued = guard.queue_subchunk_packets(peer_id, packets);
    queued.min(i32::MAX as usize) as i32
}

/// 18. Polls decoded incoming voxel cell deltas received via Packet `0x0D` (`SubChunkSync`).
/// Also acts as a per-frame Group Commit boundary, flushing buffered WAL writes to the OS.
/// Returns the number of `BlockChangeFFI` items written (`>= 0`).
#[no_mangle]
pub unsafe extern "C" fn sc_voxel_poll_incoming_deltas(
    out_cells_ptr: *mut BlockChangeFFI,
    max_len: i32,
) -> i32 {
    if out_cells_ptr.is_null() || max_len <= 0 {
        return 0;
    }
    let align = std::mem::align_of::<BlockChangeFFI>();
    if (out_cells_ptr as usize) % align != 0 {
        return 0;
    }

    let state_ptr = STATE.load(Ordering::Acquire);
    if state_ptr.is_null() {
        return 0;
    }

    if let Ok(mut db) = voxel_db().try_lock() {
        let _ = db.flush_wal_buffer();
    }

    let state = &*state_ptr;
    let guard = state.runtime.read().unwrap();
    let count = guard.poll_incoming_voxel_deltas(out_cells_ptr, max_len as usize);
    count.min(i32::MAX as usize) as i32
}

/// 19. Flushes dirty SC-VoxelDB sub-chunks and WAL segments to disk.
/// Returns `SC_NET_OK` (`0`) on success, or `SC_NET_ERR` (`-1`) on error.
#[no_mangle]
pub extern "C" fn sc_voxel_flush_to_disk() -> i32 {
    let Ok(mut db) = voxel_db().lock() else {
        return SC_NET_ERR;
    };
    match db.flush_to_disk() {
        Ok(()) => SC_NET_OK,
        Err(_) => SC_NET_ERR,
    }
}

/// 20. Retrieves SC-VoxelDB telemetry (`subchunks_count` and `wal_kb`).
/// Flushes buffered WAL writes non-blockingly so OS file size and telemetry remain aligned.
/// Returns `SC_NET_OK` (`0`) on success, or `SC_NET_ERR` (`-1`) on error.
#[no_mangle]
pub unsafe extern "C" fn sc_voxel_get_stats(
    subchunks_out: *mut u32,
    wal_kb_out: *mut u32,
) -> i32 {
    let align = std::mem::align_of::<u32>();
    if (!subchunks_out.is_null() && (subchunks_out as usize) % align != 0)
        || (!wal_kb_out.is_null() && (wal_kb_out as usize) % align != 0)
    {
        return SC_NET_ERR;
    }

    let Ok(mut db) = voxel_db().lock() else {
        return SC_NET_ERR;
    };
    let _ = db.flush_wal_buffer();
    let (subchunks, wal_kb) = db.stats();

    if !subchunks_out.is_null() {
        *subchunks_out = subchunks;
    }
    if !wal_kb_out.is_null() {
        *wal_kb_out = wal_kb;
    }
    SC_NET_OK
}

/// 21. Resets SC-VoxelDB incremental sync revision tracking for `peer_id` (`0` = all peers, `1..=7` = specific peer).
/// Returns `SC_NET_OK` (`0`) on success, or `SC_NET_ERR` (`-1`) on error.
#[no_mangle]
pub extern "C" fn sc_voxel_reset_peer_sync(peer_id: u8) -> i32 {
    let Ok(mut db) = voxel_db().lock() else {
        return SC_NET_ERR;
    };
    if peer_id == 0 {
        db.reset_all_peer_revisions();
    } else {
        db.reset_peer_revision(peer_id);
    }
    SC_NET_OK
}

#[cfg(test)]
mod tests {
    use super::*;
    use bytemuck::Zeroable;
    use std::time::{SystemTime, UNIX_EPOCH};

    static FFI_TEST_LOCK: Mutex<()> = Mutex::new(());

    #[test]
    fn test_voxel_ffi_safety_and_persistence_across_runtime_restart() {
        let _guard = FFI_TEST_LOCK.lock().unwrap();
        sc_rust_shutdown();

        // Null / invalid pointer guards
        unsafe {
            assert_eq!(sc_voxel_init_store(std::ptr::null(), 10), SC_NET_ERR);
            assert_eq!(sc_voxel_init_store(b"abc".as_ptr(), 0), SC_NET_ERR);
            assert_eq!(sc_voxel_init_store(b"abc".as_ptr(), -5), SC_NET_ERR);
            let bad_utf8 = [0xFFu8, 0xFE];
            assert_eq!(
                sc_voxel_init_store(bad_utf8.as_ptr(), bad_utf8.len() as i32),
                SC_NET_ERR
            );
            assert_eq!(sc_voxel_poll_incoming_deltas(std::ptr::null_mut(), 8), 0);
            let mut single = BlockChangeFFI::zeroed();
            assert_eq!(sc_voxel_poll_incoming_deltas(&mut single, 0), 0);
            assert_eq!(sc_voxel_poll_incoming_deltas(&mut single, -1), 0);
        }
        assert_eq!(sc_voxel_queue_full_sync_for_peer(0), SC_NET_ERR);

        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        let temp_dir = std::env::temp_dir().join(format!(
            "sc_lib_voxel_ffi_{}_{}",
            std::process::id(),
            nanos
        ));
        let _ = std::fs::remove_dir_all(&temp_dir);
        std::fs::create_dir_all(&temp_dir).unwrap();
        let path_bytes = temp_dir.to_string_lossy().into_owned().into_bytes();

        assert_eq!(sc_rust_init(), SC_NET_OK);
        let loaded = unsafe {
            sc_voxel_init_store(path_bytes.as_ptr(), path_bytes.len() as i32)
        };
        assert_eq!(loaded, 0);

        assert_eq!(sc_voxel_record_cell(1, 64, 2, 77), 1);
        assert_eq!(sc_voxel_record_cell(17, 64, 2, 88), 1);

        let mut subchunks = 0u32;
        let mut wal_kb = 0u32;
        unsafe {
            assert_eq!(sc_voxel_get_stats(&mut subchunks, &mut wal_kb), SC_NET_OK);
        }
        assert!(subchunks >= 2);

        // Restart NetworkRuntime in Offline mode; VoxelDB must persist across restart.
        assert_eq!(sc_rust_start_network(0, 0, 0, 0), SC_NET_OK);
        let mut subchunks_after = 0u32;
        unsafe {
            assert_eq!(
                sc_voxel_get_stats(&mut subchunks_after, std::ptr::null_mut()),
                SC_NET_OK
            );
        }
        assert_eq!(subchunks_after, subchunks);

        assert_eq!(sc_voxel_flush_to_disk(), SC_NET_OK);
        sc_rust_shutdown();
        let _ = std::fs::remove_dir_all(&temp_dir);
    }

    #[test]
    fn test_voxel_ffi_spawn_chunk_incremental_sync_and_wal_flush() {
        let _guard = FFI_TEST_LOCK.lock().unwrap();
        sc_rust_shutdown();

        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        let temp_dir = std::env::temp_dir().join(format!(
            "sc_lib_voxel_phase10_{}_{}",
            std::process::id(),
            nanos
        ));
        let _ = std::fs::remove_dir_all(&temp_dir);
        std::fs::create_dir_all(&temp_dir).unwrap();
        let path_bytes = temp_dir.to_string_lossy().into_owned().into_bytes();

        // Start Host runtime on ephemeral UDP port so queue_subchunk_packets accepts packets.
        assert_eq!(sc_rust_start_network(1, 0, 0, 0), SC_NET_OK);
        let loaded = unsafe {
            sc_voxel_init_store(path_bytes.as_ptr(), path_bytes.len() as i32)
        };
        assert_eq!(loaded, 0);

        let handshake = WorldHandshakeFFI::new(1234, 0.0, 0, 0, -32.2, 70.0, 48.9, b"seed");
        unsafe {
            assert_eq!(sc_rust_set_host_world_info(&handshake), SC_NET_OK);
        }

        // Record 2 cells in distinct subchunks; verify 64 KiB BufWriter buffers them until poll/stats.
        assert_eq!(sc_voxel_record_cell(0, 64, 0, 11), 1);
        assert_eq!(sc_voxel_record_cell(16, 64, 0, 22), 1);
        let wal_path = temp_dir.join("world.wal");
        assert_eq!(std::fs::metadata(&wal_path).unwrap().len(), 0);

        let mut delta_buf = BlockChangeFFI::zeroed();
        unsafe {
            assert_eq!(sc_voxel_poll_incoming_deltas(&mut delta_buf, 1), 0);
        }
        assert_eq!(
            std::fs::metadata(&wal_path).unwrap().len(),
            (2 * voxel_db::wal::WAL_RECORD_SIZE) as u64
        );

        assert_eq!(sc_voxel_record_cell(32, 64, 0, 33), 1);
        let mut subchunks = 0u32;
        let mut wal_kb = 0u32;
        unsafe {
            assert_eq!(sc_voxel_get_stats(&mut subchunks, &mut wal_kb), SC_NET_OK);
        }
        assert_eq!(subchunks, 3);
        assert_eq!(wal_kb, 1);
        assert_eq!(
            std::fs::metadata(&wal_path).unwrap().len(),
            (3 * voxel_db::wal::WAL_RECORD_SIZE) as u64
        );

        // First sync for peer 2 queues 3 packets; repeated sync with no mutations queues 0.
        assert_eq!(sc_voxel_queue_full_sync_for_peer(2), 3);
        assert_eq!(sc_voxel_queue_full_sync_for_peer(2), 0);

        // Mutating a 4th subchunk queues only 1 incremental packet for peer 2.
        assert_eq!(sc_voxel_record_cell(48, 64, 0, 44), 1);
        assert_eq!(sc_voxel_queue_full_sync_for_peer(2), 1);

        // Baseline diff recording deduplicates identical values (0 queued) and accepts new/changed ones (1 queued).
        assert_eq!(sc_voxel_record_baseline_cell(48, 64, 0, 44), 0);
        assert_eq!(sc_voxel_queue_full_sync_for_peer(2), 0);
        assert_eq!(sc_voxel_record_baseline_cell(64, 64, 0, 55), 1);
        assert_eq!(sc_voxel_queue_full_sync_for_peer(2), 1);

        // Resetting peer 2 via FFI forces full 5-subchunk resync on reconnect.
        assert_eq!(sc_voxel_reset_peer_sync(2), SC_NET_OK);
        assert_eq!(sc_voxel_queue_full_sync_for_peer(2), 5);
        assert_eq!(sc_voxel_queue_full_sync_for_peer(2), 0);

        // Shutting down must close VOXEL_DB and release the world.wal handle on Windows.
        sc_rust_shutdown();
        std::fs::remove_file(&wal_path).expect("world.wal must be removable after sc_rust_shutdown");
        assert!(temp_dir.join("world.scdb").exists());
        let _ = std::fs::remove_dir_all(&temp_dir);
    }

    #[test]
    fn test_world_event_ffi_safety() {
        let _guard = FFI_TEST_LOCK.lock().unwrap();
        sc_rust_shutdown();

        let evt = WorldEventFFI {
            event_type: ffi_types::WORLD_EVENT_EAT_FOOD,
            player_id: 1,
            flags: 0,
            reserved: 0,
            x: 1.0,
            y: 64.0,
            z: -2.0,
            param_i32: 169,
            param_f32: 1.0,
            extra_u32: 0,
        };
        let mut out_buf = [WorldEventFFI::zeroed(); 4];
        let mut raw_unaligned = [0u8; 64];
        let unaligned_ptr = unsafe { raw_unaligned.as_mut_ptr().add(1) };

        // Uninitialized state + null / unaligned / invalid max_len guards
        unsafe {
            assert_eq!(sc_rust_push_world_event(std::ptr::null()), SC_NET_ERR);
            assert_eq!(
                sc_rust_push_world_event(unaligned_ptr as *const WorldEventFFI),
                SC_NET_ERR
            );
            assert_eq!(sc_rust_push_world_event(&evt), SC_NET_ERR);

            assert_eq!(sc_rust_poll_world_events(std::ptr::null_mut(), 4), 0);
            assert_eq!(
                sc_rust_poll_world_events(unaligned_ptr as *mut WorldEventFFI, 4),
                0
            );
            assert_eq!(sc_rust_poll_world_events(out_buf.as_mut_ptr(), 0), 0);
            assert_eq!(sc_rust_poll_world_events(out_buf.as_mut_ptr(), -3), 0);
            assert_eq!(sc_rust_poll_world_events(out_buf.as_mut_ptr(), 4), 0);
        }

        // Offline mode has no worker thread (channel disconnected -> safe SC_NET_ERR)
        assert_eq!(sc_rust_init(), SC_NET_OK);
        unsafe {
            assert_eq!(sc_rust_push_world_event(std::ptr::null()), SC_NET_ERR);
            assert_eq!(
                sc_rust_push_world_event(unaligned_ptr as *const WorldEventFFI),
                SC_NET_ERR
            );
            assert_eq!(sc_rust_push_world_event(&evt), SC_NET_ERR);
            assert_eq!(sc_rust_poll_world_events(out_buf.as_mut_ptr(), 4), 0);
        }

        // Active Host runtime accepts push and safely returns 0 on empty poll
        assert_eq!(sc_rust_start_network(1, 0, 0, 0), SC_NET_OK);
        unsafe {
            assert_eq!(sc_rust_push_world_event(std::ptr::null()), SC_NET_ERR);
            assert_eq!(
                sc_rust_push_world_event(unaligned_ptr as *const WorldEventFFI),
                SC_NET_ERR
            );
            assert_eq!(sc_rust_push_world_event(&evt), SC_NET_OK);
            assert_eq!(sc_rust_poll_world_events(out_buf.as_mut_ptr(), 0), 0);
            assert_eq!(sc_rust_poll_world_events(out_buf.as_mut_ptr(), -1), 0);
            assert_eq!(sc_rust_poll_world_events(out_buf.as_mut_ptr(), 4), 0);
        }

        sc_rust_shutdown();
    }

    #[test]
    fn test_pickable_event_ffi_safety() {
        let _guard = FFI_TEST_LOCK.lock().unwrap();
        sc_rust_shutdown();

        let evt = PickableEventFFI {
            action: ffi_types::PICKABLE_ACTION_SPAWN,
            player_id: 0,
            flags: 0,
            reserved: 0,
            net_id: 1,
            item_value: 21,
            item_count: 3,
            x: 10.5,
            y: 65.0,
            z: -4.25,
            vx: 0.0,
            vy: 0.2,
            vz: 0.0,
        };
        let mut out_buf = [PickableEventFFI::zeroed(); 4];
        let mut raw_unaligned = [0u8; 64];
        let unaligned_ptr = unsafe { raw_unaligned.as_mut_ptr().add(1) };

        unsafe {
            assert_eq!(sc_rust_push_pickable_event(std::ptr::null()), SC_NET_ERR);
            assert_eq!(
                sc_rust_push_pickable_event(unaligned_ptr as *const PickableEventFFI),
                SC_NET_ERR
            );
            assert_eq!(sc_rust_push_pickable_event(&evt), SC_NET_ERR);

            assert_eq!(sc_rust_poll_pickable_events(std::ptr::null_mut(), 4), 0);
            assert_eq!(
                sc_rust_poll_pickable_events(unaligned_ptr as *mut PickableEventFFI, 4),
                0
            );
            assert_eq!(sc_rust_poll_pickable_events(out_buf.as_mut_ptr(), 0), 0);
            assert_eq!(sc_rust_poll_pickable_events(out_buf.as_mut_ptr(), -2), 0);
            assert_eq!(sc_rust_poll_pickable_events(out_buf.as_mut_ptr(), 4), 0);
        }

        assert_eq!(sc_rust_init(), SC_NET_OK);
        unsafe {
            assert_eq!(sc_rust_push_pickable_event(&evt), SC_NET_ERR);
            assert_eq!(sc_rust_poll_pickable_events(out_buf.as_mut_ptr(), 4), 0);
        }

        assert_eq!(sc_rust_start_network(1, 0, 0, 0), SC_NET_OK);
        unsafe {
            assert_eq!(sc_rust_push_pickable_event(std::ptr::null()), SC_NET_ERR);
            assert_eq!(
                sc_rust_push_pickable_event(unaligned_ptr as *const PickableEventFFI),
                SC_NET_ERR
            );
            assert_eq!(sc_rust_push_pickable_event(&evt), SC_NET_OK);
            assert_eq!(sc_rust_poll_pickable_events(out_buf.as_mut_ptr(), 0), 0);
            assert_eq!(sc_rust_poll_pickable_events(out_buf.as_mut_ptr(), -1), 0);
            assert_eq!(sc_rust_poll_pickable_events(out_buf.as_mut_ptr(), 4), 0);
        }

        sc_rust_shutdown();
    }

    #[test]
    fn test_container_sync_ffi_safety() {
        let _guard = FFI_TEST_LOCK.lock().unwrap();
        sc_rust_shutdown();

        let sync = ContainerSyncFFI {
            action: ffi_types::CONTAINER_ACTION_FULL_SYNC,
            entity_type: ffi_types::CONTAINER_ENTITY_CHEST,
            player_id: 0,
            flags: 0,
            x: 10,
            y: 65,
            z: -4,
            progress: 0.0,
            heat_level: 0.0,
            fuel_remaining: 0.0,
            slot_count: 16,
            op_slot: 0,
            op_reserved: 0,
            slot_values: [0; 16],
            slot_counts: [0; 16],
        };
        let mut out_buf = [ContainerSyncFFI::zeroed(); 4];
        let mut raw_unaligned = [0u8; 256];
        let unaligned_ptr = unsafe { raw_unaligned.as_mut_ptr().add(1) };

        unsafe {
            assert_eq!(sc_rust_push_container_sync(std::ptr::null()), SC_NET_ERR);
            assert_eq!(
                sc_rust_push_container_sync(unaligned_ptr as *const ContainerSyncFFI),
                SC_NET_ERR
            );
            assert_eq!(sc_rust_push_container_sync(&sync), SC_NET_ERR);

            assert_eq!(sc_rust_poll_container_sync(std::ptr::null_mut(), 4), 0);
            assert_eq!(
                sc_rust_poll_container_sync(unaligned_ptr as *mut ContainerSyncFFI, 4),
                0
            );
            assert_eq!(sc_rust_poll_container_sync(out_buf.as_mut_ptr(), 0), 0);
            assert_eq!(sc_rust_poll_container_sync(out_buf.as_mut_ptr(), -2), 0);
            assert_eq!(sc_rust_poll_container_sync(out_buf.as_mut_ptr(), 4), 0);
        }

        assert_eq!(sc_rust_init(), SC_NET_OK);
        unsafe {
            assert_eq!(sc_rust_push_container_sync(&sync), SC_NET_ERR);
            assert_eq!(sc_rust_poll_container_sync(out_buf.as_mut_ptr(), 4), 0);
        }

        assert_eq!(sc_rust_start_network(1, 0, 0, 0), SC_NET_OK);
        unsafe {
            assert_eq!(sc_rust_push_container_sync(std::ptr::null()), SC_NET_ERR);
            assert_eq!(
                sc_rust_push_container_sync(unaligned_ptr as *const ContainerSyncFFI),
                SC_NET_ERR
            );
            assert_eq!(sc_rust_push_container_sync(&sync), SC_NET_OK);
            assert_eq!(sc_rust_poll_container_sync(out_buf.as_mut_ptr(), 0), 0);
            assert_eq!(sc_rust_poll_container_sync(out_buf.as_mut_ptr(), -1), 0);
            assert_eq!(sc_rust_poll_container_sync(out_buf.as_mut_ptr(), 4), 0);
        }

        sc_rust_shutdown();
    }

    #[test]
    fn test_projectile_and_combat_ffi_safety() {
        let _lock = FFI_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        sc_rust_shutdown();

        let proj = ProjectileSyncFFI {
            action: ffi_types::PROJECTILE_ACTION_SPAWN,
            owner_id: 0,
            flags: ffi_types::PROJECTILE_FLAG_IS_STUCK,
            reserved: 0,
            net_id: 42,
            item_value: 228,
            x: 10.0,
            y: 66.0,
            z: -5.0,
            vx: 1.0,
            vy: 2.0,
            vz: 3.0,
            avx: 0.0,
            avy: 0.0,
            avz: 0.0,
        };
        let combat = CombatEventFFI {
            action: ffi_types::COMBAT_ACTION_PVP_CONFIG,
            attacker_id: 0,
            target_id: 255,
            flags: ffi_types::COMBAT_FLAG_PVP_ENABLED,
            amount: 0.0,
            item_value: 0,
            x: 0.0,
            y: 0.0,
            z: 0.0,
            ix: 0.0,
            iy: 0.0,
            iz: 0.0,
        };

        let mut proj_out = [ProjectileSyncFFI::zeroed(); 4];
        let mut combat_out = [CombatEventFFI::zeroed(); 4];
        let mut raw_unaligned = [0u8; 128];
        let unaligned_ptr = unsafe { raw_unaligned.as_mut_ptr().add(1) };

        unsafe {
            assert_eq!(sc_rust_push_projectile_sync(std::ptr::null()), SC_NET_ERR);
            assert_eq!(
                sc_rust_push_projectile_sync(unaligned_ptr as *const ProjectileSyncFFI),
                SC_NET_ERR
            );
            assert_eq!(sc_rust_push_projectile_sync(&proj), SC_NET_ERR);
            assert_eq!(sc_rust_poll_projectile_sync(std::ptr::null_mut(), 4), 0);
            assert_eq!(
                sc_rust_poll_projectile_sync(unaligned_ptr as *mut ProjectileSyncFFI, 4),
                0
            );
            assert_eq!(sc_rust_poll_projectile_sync(proj_out.as_mut_ptr(), 0), 0);
            assert_eq!(sc_rust_poll_projectile_sync(proj_out.as_mut_ptr(), -1), 0);

            assert_eq!(sc_rust_push_combat_event(std::ptr::null()), SC_NET_ERR);
            assert_eq!(
                sc_rust_push_combat_event(unaligned_ptr as *const CombatEventFFI),
                SC_NET_ERR
            );
            assert_eq!(sc_rust_push_combat_event(&combat), SC_NET_ERR);
            assert_eq!(sc_rust_poll_combat_event(std::ptr::null_mut(), 4), 0);
            assert_eq!(
                sc_rust_poll_combat_event(unaligned_ptr as *mut CombatEventFFI, 4),
                0
            );
            assert_eq!(sc_rust_poll_combat_event(combat_out.as_mut_ptr(), 0), 0);
            assert_eq!(sc_rust_poll_combat_event(combat_out.as_mut_ptr(), -3), 0);
        }

        assert_eq!(sc_rust_init(), SC_NET_OK);
        assert_eq!(sc_rust_start_network(1, 0, 0, 0), SC_NET_OK);
        unsafe {
            assert_eq!(sc_rust_push_projectile_sync(&proj), SC_NET_OK);
            assert_eq!(sc_rust_push_combat_event(&combat), SC_NET_OK);
            assert_eq!(sc_rust_poll_projectile_sync(proj_out.as_mut_ptr(), 4), 0);
            assert_eq!(sc_rust_poll_combat_event(combat_out.as_mut_ptr(), 4), 0);
        }

        sc_rust_shutdown();
    }

    #[test]
    fn test_dns_endpoint_ffi_start_and_join_room() {
        let _lock = FFI_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        sc_rust_shutdown();

        let mut relay = relay_hub::RelayHub::start(0).expect("relay failed");
        let dns_endpoint = format!("localhost:{}", relay.bind_port);
        let room_code = *b"SCDNS1";

        unsafe {
            assert_eq!(
                sc_rust_join_or_host_room_endpoint(
                    1,
                    0,
                    dns_endpoint.as_ptr(),
                    dns_endpoint.len(),
                    28900,
                    room_code.as_ptr(),
                ),
                SC_NET_OK
            );

            // Invalid/unresolvable DNS must return SC_NET_ERR instead of falling back to localhost.
            let bad = b"nonexistent.invalid.sc2.local:28900";
            assert_eq!(
                sc_rust_join_or_host_room_endpoint(
                    2,
                    0,
                    bad.as_ptr(),
                    bad.len(),
                    28900,
                    room_code.as_ptr(),
                ),
                SC_NET_ERR
            );

            let local_host = b"localhost";
            assert_eq!(
                sc_rust_start_network_endpoint(
                    2,
                    0,
                    local_host.as_ptr(),
                    local_host.len(),
                    relay.bind_port,
                ),
                SC_NET_OK
            );
            assert_eq!(
                sc_rust_start_network_endpoint(2, 0, bad.as_ptr(), bad.len(), 28900),
                SC_NET_ERR
            );
        }

        sc_rust_shutdown();
        relay.shutdown();
    }
}
