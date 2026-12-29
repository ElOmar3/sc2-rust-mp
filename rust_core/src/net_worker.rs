//! SC2-NetCore Background UDP Worker & Native Entity Interpolation Engine
//!
//! Features:
//! - 100% non-blocking UDP network thread (std::net::UdpSocket).
//! - Multi-client Host Hub (broadcasts to up to 8 peers: Host = 0, Clients = 1..=7).
//! - 6-character room code matchmaking and Anti-CGNAT Relay Fallback.
//! - RTT Ping measurement (PacketPingPong 0x08).
//! - Reliable block delivery with ACK (0x04) and 150ms retransmission.
//! - Chunk fragment streaming (0x05) and background reassembly.
//! - Lock-free communication with game render thread via crossbeam-channel.

use crate::chunk_codec::{compress_rle, fragment_chunk, ChunkAssembler, CompletedChunk};
use crate::ffi_types::{
    BlockChangeFFI, CombatEventFFI, ContainerSyncFFI, CreatureSyncFFI, PickableEventFFI,
    PickupEventFFI, PlayerStateFFI, ProjectileSyncFFI, RoomSocialFFI, WorldEventFFI,
    WorldHandshakeFFI, COMBAT_ACTION_ATTACK_REQUEST, COMBAT_ACTION_DAMAGE_APPLY,
    COMBAT_ACTION_PVP_CONFIG, COMBAT_ACTION_RESPAWN_NOTICE, COMBAT_ACTION_VITAL_SYNC,
    CONTAINER_ACTION_FULL_SYNC, CONTAINER_ACTION_OPEN_QUERY, CONTAINER_ACTION_SIGN_EDIT_REQUEST,
    CONTAINER_ACTION_SLOT_DELTA_REQUEST, CREATURE_ACTION_ATTACK_REQUEST, CREATURE_ACTION_DESPAWN,
    CREATURE_ACTION_EVENT, CREATURE_ACTION_SPAWN, CREATURE_ACTION_STATE,
    CREATURE_FLAG_IS_SNAPSHOT, PICKABLE_ACTION_DESPAWN, PICKABLE_ACTION_DROP_REQUEST,
    PICKABLE_ACTION_PICKUP_GRANT, PICKABLE_ACTION_PICKUP_REQUEST, PICKABLE_ACTION_SPAWN,
    PICKABLE_FLAG_IS_SNAPSHOT, PROJECTILE_ACTION_DESPAWN, PROJECTILE_ACTION_SPAWN,
    PROJECTILE_ACTION_SPAWN_REQUEST, PROJECTILE_ACTION_STATE, PROJECTILE_FLAG_IS_SNAPSHOT,
    PROJECTILE_FLAG_IS_STUCK, SOCIAL_ACTION_CHAT_MESSAGE, SOCIAL_ACTION_KICK_PLAYER,
    SOCIAL_ACTION_PLAYER_STATE_CHUNK, SOCIAL_ACTION_PROFILE_ANNOUNCE, SOCIAL_ACTION_ROOM_CLOSING,
    SOCIAL_ACTION_TIME_OF_DAY_MODE_SYNC, SOCIAL_FLAG_IS_SYSTEM_MESSAGE, WORLD_EVENT_EXPLOSION_FX,
    WORLD_EVENT_EXPLOSION_REQUEST, WORLD_EVENT_FIRE_IGNITE,
};
use crate::net_protocol::{
    PacketAck, PacketBlockChange, PacketChunkFragment, PacketCombatEvent, PacketContainerSync,
    PacketCreatureSync, PacketHeartbeat, PacketItemDrop, PacketPickupEvent, PacketPingPong,
    PacketPlayerState, PacketProjectileSync, PacketRoomPeerInfo, PacketRoomRegister,
    PacketRoomSocial, PacketSubChunkSync, PacketWorldEvent, PacketWorldHandshake,
    SubChunkSyncHeader, PACKET_TYPE_ACK, PACKET_TYPE_BLOCK_CHANGE, PACKET_TYPE_CHUNK_FRAGMENT,
    PACKET_TYPE_COMBAT_EVENT, PACKET_TYPE_CONTAINER_SYNC, PACKET_TYPE_CREATURE_SYNC,
    PACKET_TYPE_HEARTBEAT, PACKET_TYPE_ITEM_DROP, PACKET_TYPE_PICKUP_EVENT,
    PACKET_TYPE_PING_PONG, PACKET_TYPE_PLAYER_STATE, PACKET_TYPE_PROJECTILE_SYNC,
    PACKET_TYPE_ROOM_PEER_INFO, PACKET_TYPE_ROOM_SOCIAL, PACKET_TYPE_SUBCHUNK_SYNC,
    PACKET_TYPE_WORLD_EVENT, PACKET_TYPE_WORLD_HANDSHAKE, SEQ_MASK_25,
};
use crate::voxel_db::EncodedSubChunkPacket;
use crossbeam_channel::{Receiver, Sender};
use std::collections::{HashMap, VecDeque};
use std::f32::consts::PI;
use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4, ToSocketAddrs, UdpSocket};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU8, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

pub const MAX_PLAYERS: usize = 8;
pub const MAX_SUBCHUNK_IN_FLIGHT: usize = 8;
const SUBCHUNK_RETRANSMIT_TIMEOUT: Duration = Duration::from_millis(200);
const SUBCHUNK_MAX_RETRIES: u8 = 10;
const SUBCHUNK_DEDUP_CAP: usize = 256;
const PICKABLE_DEDUP_CAP: usize = 128;
const CONTAINER_DEDUP_CAP: usize = 128;
const PROJECTILE_DEDUP_CAP: usize = 128;
const COMBAT_DEDUP_CAP: usize = 128;
const CREATURE_DEDUP_CAP: usize = 128;
const SOCIAL_DEDUP_CAP: usize = 128;
const DIRECT_P2P_TTL: Duration = Duration::from_secs(3);
const TRACKER_EXPIRE_TTL: Duration = Duration::from_secs(12);
const TRACKER_SEQ_RESET_TTL: Duration = Duration::from_secs(3);
const ACTIVE_REMOTE_TTL: Duration = Duration::from_secs(12);
const CONNECTED_PEER_TTL: Duration = Duration::from_secs(25);
const CLIENT_HOST_ALIVE_TTL: Duration = Duration::from_secs(15);
const AUTONOMOUS_KEEPALIVE_INTERVAL: Duration = Duration::from_millis(1500);
const CLIENT_PUNCH_INTERVAL: Duration = Duration::from_secs(2);
const RELAY_HANDSHAKE_REFRESH_INTERVAL: Duration = Duration::from_secs(4);

/// Resolves a numeric IPv4 or DNS hostname endpoint (`"host:port"`, `"ip:port"`, or bare `"host"`/`"ip"`
/// using `default_port`) via `std::net::ToSocketAddrs`, selecting the first IPv4 address returned.
pub fn resolve_ipv4_endpoint(endpoint: &str, default_port: u16) -> Result<SocketAddrV4, String> {
    let trimmed = endpoint.trim();
    if trimmed.is_empty() {
        return Err("Empty endpoint".to_string());
    }

    let (host, port): (&str, u16) = match trimmed.rfind(':') {
        Some(idx) => {
            let h = trimmed[..idx].trim();
            let p_str = trimmed[idx + 1..].trim();
            let p: u16 = p_str
                .parse()
                .map_err(|_| format!("Invalid port '{}'", p_str))?;
            (h, p)
        }
        None => (trimmed, default_port),
    };

    if host.is_empty() || host.chars().any(|c| c.is_whitespace() || c.is_control()) {
        return Err(format!("Invalid host '{}'", host));
    }
    if port == 0 {
        return Err("Port must be in 1..=65535".to_string());
    }

    if let Ok(ip) = host.parse::<Ipv4Addr>() {
        return Ok(SocketAddrV4::new(ip, port));
    }

    let addrs = (host, port)
        .to_socket_addrs()
        .map_err(|e| format!("DNS resolution failed for '{}:{}': {}", host, port, e))?;

    for addr in addrs {
        if let SocketAddr::V4(v4) = addr {
            return Ok(v4);
        }
    }

    Err(format!("No IPv4 address resolved for '{}:{}'", host, port))
}

#[repr(u8)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NetworkMode {
    /// No socket, no worker thread, no remotes. What `sc_rust_init` leaves running in a solo world.
    Offline = 0,
    Host = 1,
    Client = 2,
}

impl From<u8> for NetworkMode {
    fn from(value: u8) -> Self {
        match value {
            1 => NetworkMode::Host,
            2 => NetworkMode::Client,
            _ => NetworkMode::Offline,
        }
    }
}

#[derive(Debug, Clone, Copy)]
pub struct ConnectedPeer {
    pub player_id: u8,
    pub addr: SocketAddr,
    pub last_seen: Instant,
    pub last_direct_rx: Option<Instant>,
}

#[derive(Debug, Clone)]
pub struct PendingBlockAck {
    pub packet: PacketBlockChange,
    pub raw_seq: u32,
    pub pending_peer_mask: u8,
    pub direct_targets: Vec<SocketAddr>,
    pub relay_target: Option<SocketAddr>,
    pub sent_at: Instant,
    pub retries: u8,
}

#[derive(Debug, Clone)]
pub struct PendingPickableAck {
    pub packet: PacketItemDrop,
    pub raw_seq: u32,
    pub pending_peer_mask: u8,
    pub direct_targets: Vec<SocketAddr>,
    pub relay_target: Option<SocketAddr>,
    pub sent_at: Instant,
    pub retries: u8,
}

#[derive(Debug, Clone)]
pub struct PendingContainerAck {
    pub packet: PacketContainerSync,
    pub raw_seq: u32,
    pub pending_peer_mask: u8,
    pub direct_targets: Vec<SocketAddr>,
    pub relay_target: Option<SocketAddr>,
    pub sent_at: Instant,
    pub retries: u8,
}

#[derive(Debug, Clone)]
pub struct PendingProjectileAck {
    pub packet: PacketProjectileSync,
    pub raw_seq: u32,
    pub pending_peer_mask: u8,
    pub direct_targets: Vec<SocketAddr>,
    pub relay_target: Option<SocketAddr>,
    pub sent_at: Instant,
    pub retries: u8,
}

#[derive(Debug, Clone)]
pub struct PendingCombatAck {
    pub packet: PacketCombatEvent,
    pub raw_seq: u32,
    pub pending_peer_mask: u8,
    pub direct_targets: Vec<SocketAddr>,
    pub relay_target: Option<SocketAddr>,
    pub sent_at: Instant,
    pub retries: u8,
}

#[derive(Debug, Clone)]
pub struct PendingCreatureAck {
    pub packet: PacketCreatureSync,
    pub raw_seq: u32,
    pub pending_peer_mask: u8,
    pub direct_targets: Vec<SocketAddr>,
    pub relay_target: Option<SocketAddr>,
    pub sent_at: Instant,
    pub retries: u8,
}

#[derive(Debug, Clone)]
pub struct PendingSocialAck {
    pub packet: PacketRoomSocial,
    pub raw_seq: u32,
    pub pending_peer_mask: u8,
    pub direct_targets: Vec<SocketAddr>,
    pub relay_target: Option<SocketAddr>,
    pub sent_at: Instant,
    pub retries: u8,
}

#[derive(Debug, Clone)]
pub struct PendingSubChunkAck {
    pub seq_id: u32,
    pub wire_bytes: Vec<u8>,
    pub pending_peer_mask: u8,
    pub direct_targets: Vec<SocketAddr>,
    pub relay_target: Option<SocketAddr>,
    pub sent_at: Instant,
    pub retries: u8,
}

#[derive(Debug, Clone, Copy)]
pub struct RemotePlayerTracker {
    pub player_id: u8,
    pub last_seq: u32,
    pub prev_state: PlayerStateFFI,
    pub target_state: PlayerStateFFI,
    pub last_packet_time: Instant,
    pub snapshot_duration: Duration,
    pub active: bool,
}

impl RemotePlayerTracker {
    pub fn new(player_id: u8, initial_state: PlayerStateFFI, seq: u32) -> Self {
        Self {
            player_id,
            last_seq: seq,
            prev_state: initial_state,
            target_state: initial_state,
            last_packet_time: Instant::now(),
            snapshot_duration: Duration::from_millis(50),
            active: true,
        }
    }

    pub fn update_snapshot(&mut self, new_state: PlayerStateFFI, seq: u32) {
        let now = Instant::now();
        let elapsed = now.duration_since(self.last_packet_time);

        let current_interp = self.sample_at(now);

        self.prev_state = current_interp;
        self.target_state = new_state;
        self.last_seq = seq;
        self.last_packet_time = now;

        if elapsed >= Duration::from_millis(10) && elapsed <= Duration::from_millis(200) {
            self.snapshot_duration = elapsed;
        }
    }

    pub fn sample_at(&self, at: Instant) -> PlayerStateFFI {
        let elapsed = at.duration_since(self.last_packet_time).as_secs_f32();
        let duration = self.snapshot_duration.as_secs_f32().max(0.001);
        let t = (elapsed / duration).clamp(0.0, 1.0);

        PlayerStateFFI {
            player_id: self.target_state.player_id,
            action_flags: self.target_state.action_flags,
            held_item_id: self.target_state.held_item_id,
            pos_x: lerp(self.prev_state.pos_x, self.target_state.pos_x, t),
            pos_y: lerp(self.prev_state.pos_y, self.target_state.pos_y, t),
            pos_z: lerp(self.prev_state.pos_z, self.target_state.pos_z, t),
            yaw: lerp_angle(self.prev_state.yaw, self.target_state.yaw, t),
            pitch: lerp(self.prev_state.pitch, self.target_state.pitch, t),
        }
    }
}

pub struct InterpolationEngine {
    trackers: [Option<RemotePlayerTracker>; 256],
}

impl InterpolationEngine {
    pub const fn new() -> Self {
        Self {
            trackers: [None; 256],
        }
    }

    pub fn feed_snapshot(&mut self, seq: u32, state: PlayerStateFFI) -> bool {
        let id = state.player_id as usize;
        let now = Instant::now();
        if let Some(ref mut tracker) = self.trackers[id] {
            let stale = !tracker.active
                || now.duration_since(tracker.last_packet_time) > TRACKER_SEQ_RESET_TTL;
            if stale {
                *tracker = RemotePlayerTracker::new(state.player_id, state, seq);
                return true;
            }
            let diff = seq.wrapping_sub(tracker.last_seq) as i32;
            if diff <= 0 {
                return false;
            }
            tracker.update_snapshot(state, seq);
        } else {
            self.trackers[id] = Some(RemotePlayerTracker::new(state.player_id, state, seq));
        }
        true
    }

    pub fn sample_all(&mut self, out: &mut [PlayerStateFFI]) -> usize {
        let now = Instant::now();
        let mut count = 0;
        for tracker_opt in self.trackers.iter_mut() {
            if let Some(ref mut tracker) = tracker_opt {
                if tracker.active
                    && now.duration_since(tracker.last_packet_time) > TRACKER_EXPIRE_TTL
                {
                    tracker.active = false;
                }
                if tracker.active && count < out.len() {
                    out[count] = tracker.sample_at(now);
                    count += 1;
                }
            }
        }
        count
    }
}

#[inline(always)]
pub fn lerp(a: f32, b: f32, t: f32) -> f32 {
    a + (b - a) * t
}

#[inline(always)]
pub fn lerp_angle(a: f32, b: f32, t: f32) -> f32 {
    let mut diff = (b - a) % (2.0 * PI);
    if diff < -PI {
        diff += 2.0 * PI;
    } else if diff > PI {
        diff -= 2.0 * PI;
    }
    a + diff * t
}

fn current_epoch_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis() as u64
}

/// Complete standalone network runtime for SC2-NetCore.
pub struct NetworkRuntime {
    pub mode: NetworkMode,
    pub bound_port: u16,
    running: Arc<AtomicBool>,
    worker_handle: Option<JoinHandle<()>>,
    pub outgoing_players_tx: Sender<PlayerStateFFI>,
    pub incoming_players_rx: Receiver<PacketPlayerState>,
    pub outgoing_blocks_tx: Sender<BlockChangeFFI>,
    pub incoming_blocks_rx: Receiver<BlockChangeFFI>,
    pub outgoing_pickups_tx: Sender<PickupEventFFI>,
    pub incoming_pickups_rx: Receiver<PickupEventFFI>,
    pub outgoing_pickables_tx: Sender<PickableEventFFI>,
    pub incoming_pickables_rx: Receiver<PickableEventFFI>,
    pub outgoing_containers_tx: Sender<ContainerSyncFFI>,
    pub incoming_containers_rx: Receiver<ContainerSyncFFI>,
    pub outgoing_projectiles_tx: Sender<ProjectileSyncFFI>,
    pub incoming_projectiles_rx: Receiver<ProjectileSyncFFI>,
    pub outgoing_combat_tx: Sender<CombatEventFFI>,
    pub incoming_combat_rx: Receiver<CombatEventFFI>,
    pub outgoing_creatures_tx: Sender<CreatureSyncFFI>,
    pub incoming_creatures_rx: Receiver<CreatureSyncFFI>,
    pub outgoing_social_tx: Sender<RoomSocialFFI>,
    pub incoming_social_rx: Receiver<RoomSocialFFI>,
    pub outgoing_world_events_tx: Sender<WorldEventFFI>,
    pub incoming_world_events_rx: Receiver<WorldEventFFI>,
    pub outgoing_chunks_tx: Sender<PacketChunkFragment>,
    pub incoming_chunks_rx: Receiver<CompletedChunk>,
    pub outgoing_world_info_tx: Sender<WorldHandshakeFFI>,
    pub incoming_world_info: Arc<Mutex<Option<WorldHandshakeFFI>>>,
    pub outgoing_subchunks_tx: Sender<(u8, EncodedSubChunkPacket)>,
    pub incoming_voxel_deltas_rx: Receiver<BlockChangeFFI>,
    pub interpolation: Mutex<InterpolationEngine>,
    pub current_ping_ms: Arc<AtomicU32>,
    pub connected_peers_count: Arc<AtomicU32>,
    pub network_status: Arc<AtomicU8>,
    pub assigned_player_id: Arc<AtomicU8>,
    pub active_room_code: Arc<Mutex<Option<[u8; 6]>>>,
}

impl NetworkRuntime {
    pub fn start(
        mode: NetworkMode,
        bind_port: u16,
        remote_addr: Option<SocketAddr>,
    ) -> std::io::Result<Self> {
        Self::start_internal(mode, bind_port, remote_addr, None)
    }

    pub fn start_with_room(
        mode: NetworkMode,
        bind_port: u16,
        relay_addr: SocketAddr,
        room_code: [u8; 6],
    ) -> std::io::Result<Self> {
        Self::start_internal(mode, bind_port, Some(relay_addr), Some(room_code))
    }

    fn start_internal(
        mode: NetworkMode,
        bind_port: u16,
        remote_addr: Option<SocketAddr>,
        room_code: Option<[u8; 6]>,
    ) -> std::io::Result<Self> {
        let (out_player_tx, out_player_rx) = crossbeam_channel::bounded::<PlayerStateFFI>(256);
        let (in_player_tx, in_player_rx) = crossbeam_channel::bounded::<PacketPlayerState>(256);
        let (out_block_tx, out_block_rx) = crossbeam_channel::bounded::<BlockChangeFFI>(1024);
        let (in_block_tx, in_block_rx) = crossbeam_channel::bounded::<BlockChangeFFI>(1024);
        let (out_pickup_tx, out_pickup_rx) = crossbeam_channel::bounded::<PickupEventFFI>(256);
        let (in_pickup_tx, in_pickup_rx) = crossbeam_channel::bounded::<PickupEventFFI>(256);
        let (out_pickable_tx, out_pickable_rx) =
            crossbeam_channel::bounded::<PickableEventFFI>(512);
        let (in_pickable_tx, in_pickable_rx) = crossbeam_channel::bounded::<PickableEventFFI>(512);
        let (out_container_tx, out_container_rx) =
            crossbeam_channel::bounded::<ContainerSyncFFI>(512);
        let (in_container_tx, in_container_rx) =
            crossbeam_channel::bounded::<ContainerSyncFFI>(512);
        let (out_projectile_tx, out_projectile_rx) =
            crossbeam_channel::bounded::<ProjectileSyncFFI>(512);
        let (in_projectile_tx, in_projectile_rx) =
            crossbeam_channel::bounded::<ProjectileSyncFFI>(512);
        let (out_combat_tx, out_combat_rx) =
            crossbeam_channel::bounded::<CombatEventFFI>(512);
        let (in_combat_tx, in_combat_rx) =
            crossbeam_channel::bounded::<CombatEventFFI>(512);
        let (out_creature_tx, out_creature_rx) =
            crossbeam_channel::bounded::<CreatureSyncFFI>(1024);
        let (in_creature_tx, in_creature_rx) =
            crossbeam_channel::bounded::<CreatureSyncFFI>(1024);
        let (out_social_tx, out_social_rx) =
            crossbeam_channel::bounded::<RoomSocialFFI>(512);
        let (in_social_tx, in_social_rx) =
            crossbeam_channel::bounded::<RoomSocialFFI>(512);
        let (out_world_event_tx, out_world_event_rx) =
            crossbeam_channel::bounded::<WorldEventFFI>(256);
        let (in_world_event_tx, in_world_event_rx) =
            crossbeam_channel::bounded::<WorldEventFFI>(256);
        let (out_chunk_tx, out_chunk_rx) = crossbeam_channel::bounded::<PacketChunkFragment>(2048);
        let (in_chunk_tx, in_chunk_rx) = crossbeam_channel::bounded::<CompletedChunk>(32);
        let (out_world_tx, out_world_rx) = crossbeam_channel::bounded::<WorldHandshakeFFI>(8);
        let incoming_world_info = Arc::new(Mutex::new(None::<WorldHandshakeFFI>));
        let incoming_world_info_clone = incoming_world_info.clone();
        let (out_subchunk_tx, out_subchunk_rx) =
            crossbeam_channel::unbounded::<(u8, EncodedSubChunkPacket)>();
        let (in_voxel_deltas_tx, in_voxel_deltas_rx) =
            crossbeam_channel::unbounded::<BlockChangeFFI>();

        let running = Arc::new(AtomicBool::new(true));
        let running_clone = running.clone();

        let ping_stat = Arc::new(AtomicU32::new(0));
        let peers_stat = Arc::new(AtomicU32::new(0));
        let status_stat = Arc::new(AtomicU8::new(0));
        // Host keeps id 0, the Relay Hub hands clients ids from 1 upwards. C# must know it to drop
        // only its own packets instead of assuming every endpoint is id 0.
        let assigned_stat = Arc::new(AtomicU8::new(if mode == NetworkMode::Host {
            0
        } else {
            1
        }));
        let active_room_code = Arc::new(Mutex::new(room_code));

        let ping_clone = ping_stat.clone();
        let peers_clone = peers_stat.clone();
        let status_clone = status_stat.clone();
        let assigned_clone = assigned_stat.clone();
        let active_room_code_clone = active_room_code.clone();

        let (worker_handle, bound_port) = if mode != NetworkMode::Offline {
            let socket_addr = SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, bind_port);
            let socket = UdpSocket::bind(socket_addr)?;
            let actual_port = socket.local_addr()?.port();
            socket.set_nonblocking(true)?;

            let handle = thread::Builder::new()
                .name("SC2-UdpWorker".to_string())
                .spawn(move || {
                    udp_worker_loop(
                        mode,
                        socket,
                        remote_addr,
                        room_code,
                        running_clone,
                        out_player_rx,
                        in_player_tx,
                        out_block_rx,
                        in_block_tx,
                        out_pickup_rx,
                        in_pickup_tx,
                        out_pickable_rx,
                        in_pickable_tx,
                        out_container_rx,
                        in_container_tx,
                        out_projectile_rx,
                        in_projectile_tx,
                        out_combat_rx,
                        in_combat_tx,
                        out_creature_rx,
                        in_creature_tx,
                        out_social_rx,
                        in_social_tx,
                        out_world_event_rx,
                        in_world_event_tx,
                        out_chunk_rx,
                        in_chunk_tx,
                        out_world_rx,
                        incoming_world_info_clone,
                        out_subchunk_rx,
                        in_voxel_deltas_tx,
                        ping_clone,
                        peers_clone,
                        status_clone,
                        assigned_clone,
                        active_room_code_clone,
                    );
                })?;
            (Some(handle), actual_port)
        } else {
            (None, 0)
        };

        Ok(Self {
            mode,
            bound_port,
            running,
            worker_handle,
            outgoing_players_tx: out_player_tx,
            incoming_players_rx: in_player_rx,
            outgoing_blocks_tx: out_block_tx,
            incoming_blocks_rx: in_block_rx,
            outgoing_pickups_tx: out_pickup_tx,
            incoming_pickups_rx: in_pickup_rx,
            outgoing_pickables_tx: out_pickable_tx,
            incoming_pickables_rx: in_pickable_rx,
            outgoing_containers_tx: out_container_tx,
            incoming_containers_rx: in_container_rx,
            outgoing_projectiles_tx: out_projectile_tx,
            incoming_projectiles_rx: in_projectile_rx,
            outgoing_combat_tx: out_combat_tx,
            incoming_combat_rx: in_combat_rx,
            outgoing_creatures_tx: out_creature_tx,
            incoming_creatures_rx: in_creature_rx,
            outgoing_social_tx: out_social_tx,
            incoming_social_rx: in_social_rx,
            outgoing_world_events_tx: out_world_event_tx,
            incoming_world_events_rx: in_world_event_rx,
            outgoing_chunks_tx: out_chunk_tx,
            incoming_chunks_rx: in_chunk_rx,
            outgoing_world_info_tx: out_world_tx,
            incoming_world_info,
            outgoing_subchunks_tx: out_subchunk_tx,
            incoming_voxel_deltas_rx: in_voxel_deltas_rx,
            interpolation: Mutex::new(InterpolationEngine::new()),
            current_ping_ms: ping_stat,
            connected_peers_count: peers_stat,
            network_status: status_stat,
            assigned_player_id: assigned_stat,
            active_room_code,
        })
    }

    pub fn get_stats(&self) -> (u32, u32, u8) {
        (
            self.current_ping_ms.load(Ordering::Relaxed),
            self.connected_peers_count.load(Ordering::Relaxed),
            self.network_status.load(Ordering::Relaxed),
        )
    }

    /// Actual local UDP port bound by this runtime (`0` when `NetworkMode::Offline`).
    pub fn local_port(&self) -> u16 {
        self.bound_port
    }

    /// Id this endpoint puts on the wire: 0 for the Host, 1..7 for Relay-assigned clients.
    pub fn assigned_player_id(&self) -> u8 {
        self.assigned_player_id.load(Ordering::Relaxed)
    }

    /// Returns the currently active 6-byte room code (reflecting any automatic collision retry).
    pub fn active_room_code(&self) -> Option<[u8; 6]> {
        self.active_room_code.lock().ok().and_then(|g| *g)
    }

    pub fn sync_tick(
        &self,
        local: PlayerStateFFI,
        remote_players_out: *mut PlayerStateFFI,
        max_remotes: usize,
    ) -> usize {
        if max_remotes == 0 || remote_players_out.is_null() {
            return 0;
        }

        match self.mode {
            // A solo world must report zero remotes. This arm used to fabricate a clone of the
            // local player at player_id + 100, which every C# client turned into a "Jugador #100"
            // puppet plus a phantom entry in the remote counter.
            NetworkMode::Offline => 0,
            NetworkMode::Host | NetworkMode::Client => {
                let _ = self.outgoing_players_tx.try_send(local);

                let mut interp_guard = self.interpolation.lock().unwrap();
                while let Ok(packet) = self.incoming_players_rx.try_recv() {
                    interp_guard.feed_snapshot(packet.seq, packet.state);
                }

                let slice =
                    unsafe { std::slice::from_raw_parts_mut(remote_players_out, max_remotes) };
                interp_guard.sample_all(slice)
            }
        }
    }

    pub fn push_block_change(&self, change: BlockChangeFFI) -> bool {
        self.outgoing_blocks_tx.try_send(change).is_ok()
    }

    pub fn poll_block_changes(&self, changes_out: *mut BlockChangeFFI, max_changes: usize) -> usize {
        if changes_out.is_null() || max_changes == 0 {
            return 0;
        }

        let mut count = 0;
        while count < max_changes {
            match self.incoming_blocks_rx.try_recv() {
                Ok(change) => unsafe {
                    std::ptr::write(changes_out.add(count), change);
                    count += 1;
                },
                Err(_) => break,
            }
        }
        count
    }

    pub fn push_pickup_event(&self, pickup: PickupEventFFI) -> bool {
        self.outgoing_pickups_tx.try_send(pickup).is_ok()
    }

    pub fn poll_pickup_events(&self, events_out: *mut PickupEventFFI, max_events: usize) -> usize {
        if events_out.is_null() || max_events == 0 {
            return 0;
        }

        let mut count = 0;
        while count < max_events {
            match self.incoming_pickups_rx.try_recv() {
                Ok(event) => unsafe {
                    std::ptr::write(events_out.add(count), event);
                    count += 1;
                },
                Err(_) => break,
            }
        }
        count
    }

    pub fn push_pickable_event(&self, event: PickableEventFFI) -> bool {
        self.outgoing_pickables_tx.try_send(event).is_ok()
    }

    pub fn poll_pickable_events(
        &self,
        events_out: *mut PickableEventFFI,
        max_events: usize,
    ) -> usize {
        if events_out.is_null() || max_events == 0 {
            return 0;
        }
        let align = std::mem::align_of::<PickableEventFFI>();
        if (events_out as usize) % align != 0 {
            return 0;
        }

        let mut count = 0;
        while count < max_events {
            match self.incoming_pickables_rx.try_recv() {
                Ok(event) => unsafe {
                    std::ptr::write(events_out.add(count), event);
                    count += 1;
                },
                Err(_) => break,
            }
        }
        count
    }

    pub fn push_container_sync(&self, data: ContainerSyncFFI) -> bool {
        self.outgoing_containers_tx.try_send(data).is_ok()
    }

    pub fn poll_container_sync(
        &self,
        out_ptr: *mut ContainerSyncFFI,
        max_len: usize,
    ) -> usize {
        if out_ptr.is_null() || max_len == 0 {
            return 0;
        }
        let align = std::mem::align_of::<ContainerSyncFFI>();
        if (out_ptr as usize) % align != 0 {
            return 0;
        }

        let mut count = 0;
        while count < max_len {
            match self.incoming_containers_rx.try_recv() {
                Ok(item) => unsafe {
                    std::ptr::write(out_ptr.add(count), item);
                    count += 1;
                },
                Err(_) => break,
            }
        }
        count
    }

    pub fn push_projectile_sync(&self, data: ProjectileSyncFFI) -> bool {
        self.outgoing_projectiles_tx.try_send(data).is_ok()
    }

    pub fn poll_projectile_sync(
        &self,
        out_ptr: *mut ProjectileSyncFFI,
        max_len: usize,
    ) -> usize {
        if out_ptr.is_null() || max_len == 0 {
            return 0;
        }
        let align = std::mem::align_of::<ProjectileSyncFFI>();
        if (out_ptr as usize) % align != 0 {
            return 0;
        }

        let mut count = 0;
        while count < max_len {
            match self.incoming_projectiles_rx.try_recv() {
                Ok(item) => unsafe {
                    std::ptr::write(out_ptr.add(count), item);
                    count += 1;
                },
                Err(_) => break,
            }
        }
        count
    }

    pub fn push_combat_event(&self, data: CombatEventFFI) -> bool {
        self.outgoing_combat_tx.try_send(data).is_ok()
    }

    pub fn poll_combat_event(
        &self,
        out_ptr: *mut CombatEventFFI,
        max_len: usize,
    ) -> usize {
        if out_ptr.is_null() || max_len == 0 {
            return 0;
        }
        let align = std::mem::align_of::<CombatEventFFI>();
        if (out_ptr as usize) % align != 0 {
            return 0;
        }

        let mut count = 0;
        while count < max_len {
            match self.incoming_combat_rx.try_recv() {
                Ok(item) => unsafe {
                    std::ptr::write(out_ptr.add(count), item);
                    count += 1;
                },
                Err(_) => break,
            }
        }
        count
    }

    pub fn push_creature_sync(&self, data: CreatureSyncFFI) -> bool {
        self.outgoing_creatures_tx.try_send(data).is_ok()
    }

    pub fn poll_creature_sync(
        &self,
        out_ptr: *mut CreatureSyncFFI,
        max_len: usize,
    ) -> usize {
        if out_ptr.is_null() || max_len == 0 {
            return 0;
        }
        let align = std::mem::align_of::<CreatureSyncFFI>();
        if (out_ptr as usize) % align != 0 {
            return 0;
        }

        let mut count = 0;
        while count < max_len {
            match self.incoming_creatures_rx.try_recv() {
                Ok(item) => unsafe {
                    std::ptr::write(out_ptr.add(count), item);
                    count += 1;
                },
                Err(_) => break,
            }
        }
        count
    }

    pub fn push_room_social(&self, data: RoomSocialFFI) -> bool {
        self.outgoing_social_tx.try_send(data).is_ok()
    }

    pub fn poll_room_social(
        &self,
        out_ptr: *mut RoomSocialFFI,
        max_len: usize,
    ) -> usize {
        if out_ptr.is_null() || max_len == 0 {
            return 0;
        }
        let align = std::mem::align_of::<RoomSocialFFI>();
        if (out_ptr as usize) % align != 0 {
            return 0;
        }

        let mut count = 0;
        while count < max_len {
            match self.incoming_social_rx.try_recv() {
                Ok(item) => unsafe {
                    std::ptr::write(out_ptr.add(count), item);
                    count += 1;
                },
                Err(_) => break,
            }
        }
        count
    }

    pub fn push_world_event(&self, event: WorldEventFFI) -> bool {
        self.outgoing_world_events_tx.try_send(event).is_ok()
    }

    pub fn poll_world_events(&self, events_out: *mut WorldEventFFI, max_events: usize) -> usize {
        if events_out.is_null() || max_events == 0 {
            return 0;
        }
        let align = std::mem::align_of::<WorldEventFFI>();
        if (events_out as usize) % align != 0 {
            return 0;
        }

        let mut count = 0;
        while count < max_events {
            match self.incoming_world_events_rx.try_recv() {
                Ok(event) => unsafe {
                    std::ptr::write(events_out.add(count), event);
                    count += 1;
                },
                Err(_) => break,
            }
        }
        count
    }

    pub fn compress_and_queue_chunk(
        &self,
        chunk_x: i32,
        chunk_z: i32,
        cells: &[i32],
    ) -> bool {
        let compressed = compress_rle(cells);
        let fragments = fragment_chunk(chunk_x, chunk_z, &compressed);
        for frag in fragments {
            if self.outgoing_chunks_tx.try_send(frag).is_err() {
                return false;
            }
        }
        true
    }

    pub fn poll_decompressed_chunk(&self) -> Option<CompletedChunk> {
        self.incoming_chunks_rx.try_recv().ok()
    }

    pub fn set_host_world_info(&self, info: WorldHandshakeFFI) -> bool {
        let _ = self.outgoing_world_info_tx.try_send(info);
        true
    }

    pub fn poll_world_info(&self) -> Option<WorldHandshakeFFI> {
        self.incoming_world_info
            .lock()
            .ok()
            .and_then(|mut slot| slot.take())
    }

    pub fn queue_subchunk_packets(&self, peer_id: u8, packets: Vec<EncodedSubChunkPacket>) -> usize {
        if self.mode == NetworkMode::Offline {
            return 0;
        }
        let mut queued = 0;
        for pkt in packets {
            if self.outgoing_subchunks_tx.send((peer_id, pkt)).is_ok() {
                queued += 1;
            } else {
                break;
            }
        }
        queued
    }

    pub fn poll_incoming_voxel_deltas(
        &self,
        out_cells: *mut BlockChangeFFI,
        max_len: usize,
    ) -> usize {
        if out_cells.is_null() || max_len == 0 {
            return 0;
        }
        let align = std::mem::align_of::<BlockChangeFFI>();
        if (out_cells as usize) % align != 0 {
            return 0;
        }

        let mut count = 0;
        while count < max_len {
            match self.incoming_voxel_deltas_rx.try_recv() {
                Ok(cell) => unsafe {
                    std::ptr::write(out_cells.add(count), cell);
                    count += 1;
                },
                Err(_) => break,
            }
        }
        count
    }

    pub fn shutdown(&mut self) {
        self.running.store(false, Ordering::Release);
        if let Some(handle) = self.worker_handle.take() {
            let _ = handle.join();
        }
    }
}

impl Drop for NetworkRuntime {
    fn drop(&mut self) {
        self.shutdown();
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct ResolvedTargets {
    direct_targets: Vec<SocketAddr>,
    relay_target: Option<SocketAddr>,
}

#[inline]
fn is_peer_direct_active(peer: &ConnectedPeer, now: Instant) -> bool {
    matches!(peer.last_direct_rx, Some(t) if now.duration_since(t) <= DIRECT_P2P_TTL)
}

#[inline]
fn mark_direct_rx(peers: &mut [ConnectedPeer], src: SocketAddr, now: Instant) {
    for peer in peers.iter_mut() {
        if peer.addr == src {
            peer.last_seen = now;
            peer.last_direct_rx = Some(now);
        }
    }
}

#[inline]
fn touch_peer_by_id(peers: &mut [ConnectedPeer], peer_id: u8, now: Instant) {
    if !(1..=7).contains(&peer_id) {
        return;
    }
    for peer in peers.iter_mut() {
        if peer.player_id == peer_id {
            peer.last_seen = now;
        }
    }
}

#[inline]
fn resolve_client_target(
    direct_host_addr: Option<SocketAddr>,
    last_direct_host_rx: Option<Instant>,
    relay_target: Option<SocketAddr>,
    remote_addr: Option<SocketAddr>,
    now: Instant,
) -> Option<SocketAddr> {
    if let (Some(direct), Some(last_rx)) = (direct_host_addr, last_direct_host_rx) {
        if now.duration_since(last_rx) <= DIRECT_P2P_TTL {
            return Some(direct);
        }
    }
    relay_target.or(remote_addr)
}

fn generate_host_secret(socket: &UdpSocket) -> u32 {
    static HOST_SECRET_COUNTER: AtomicU32 = AtomicU32::new(1);
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_nanos() as u64;
    let port = socket.local_addr().map(|a| a.port() as u64).unwrap_or(0);
    let seq = HOST_SECRET_COUNTER.fetch_add(1, Ordering::Relaxed) as u64;
    let mixed =
        (nanos ^ (nanos >> 32) ^ (port << 16) ^ seq.wrapping_mul(0x9E37_79B9)) as u32;
    if mixed == 0 {
        0xA5A5_5A5A
    } else {
        mixed
    }
}

/// Registers or updates a Relay-matched peer with its authoritative `peer_id` (`1..=7`)
/// without falsely marking `last_direct_rx` until a direct datagram actually arrives from `addr`.
/// Returns `true` when `peer_id` is newly registered or its socket address changed (reconnection).
fn register_peer_with_id(
    peers: &mut Vec<ConnectedPeer>,
    peer_id: u8,
    addr: SocketAddr,
    now: Instant,
) -> bool {
    if !(1..=7).contains(&peer_id) {
        return false;
    }

    if let Some(peer) = peers.iter_mut().find(|p| p.player_id == peer_id) {
        let addr_changed = peer.addr != addr;
        if addr_changed {
            peer.addr = addr;
            peer.last_direct_rx = None;
        }
        peer.last_seen = now;
        peers.retain(|p| p.player_id == peer_id || p.addr != addr);
        return addr_changed;
    }

    if let Some(peer) = peers.iter_mut().find(|p| p.addr == addr) {
        let id_changed = peer.player_id != peer_id;
        peer.player_id = peer_id;
        peer.last_seen = now;
        return id_changed;
    }

    if peers.len() < 7 {
        peers.push(ConnectedPeer {
            player_id: peer_id,
            addr,
            last_seen: now,
            last_direct_rx: None,
        });
        return true;
    }

    false
}

fn get_or_register_client_with_status(
    peers: &mut Vec<ConnectedPeer>,
    src: SocketAddr,
    socket: &UdpSocket,
    relay_addr: Option<SocketAddr>,
) -> Option<(u8, bool)> {
    if Some(src) == relay_addr {
        return None;
    }

    let now = Instant::now();
    for peer in peers.iter_mut() {
        if peer.addr == src {
            peer.last_seen = now;
            peer.last_direct_rx = Some(now);
            return Some((peer.player_id, false));
        }
    }

    if peers.len() < 7 {
        for candidate_id in 1u8..=7 {
            if !peers.iter().any(|p| p.player_id == candidate_id) {
                peers.push(ConnectedPeer {
                    player_id: candidate_id,
                    addr: src,
                    last_seen: now,
                    last_direct_rx: Some(now),
                });

                let handshake = PacketHeartbeat::new(candidate_id);
                let _ = socket.send_to(bytemuck::bytes_of(&handshake), src);
                return Some((candidate_id, true));
            }
        }
    }

    None
}

fn get_or_register_client(
    peers: &mut Vec<ConnectedPeer>,
    src: SocketAddr,
    socket: &UdpSocket,
    relay_addr: Option<SocketAddr>,
) -> Option<u8> {
    get_or_register_client_with_status(peers, src, socket, relay_addr).map(|(id, _)| id)
}

static SESSION_SEQ_COUNTER: AtomicU32 = AtomicU32::new(0);

/// Produces a non-zero initial 25-bit sequence (`1..=SEQ_MASK_25`) seeded from `current_epoch_ms()`
/// and a monotonic per-runtime counter so reconnecting Clients never reuse `raw_seq = 1, 2, ...`
/// from a prior session (even on fast `< 4s` reconnects).
#[inline]
fn seed_seq_25(salt: u32) -> u32 {
    let bump = SESSION_SEQ_COUNTER.fetch_add(1, Ordering::Relaxed);
    let ms = current_epoch_ms() as u32;
    let mixed = ms
        .wrapping_mul(16_381)
        .wrapping_add(bump.wrapping_mul(65_537))
        .wrapping_add(salt.wrapping_mul(257));
    (mixed & SEQ_MASK_25).max(1)
}

/// Produces a monotonic time-based initial 32-bit sequence for `0x01` PlayerState so a fast
/// reconnect (`< TRACKER_SEQ_RESET_TTL`) advances strictly ahead of the prior session's `last_seq`.
#[inline]
fn seed_player_seq_32() -> u32 {
    let bump = SESSION_SEQ_COUNTER.fetch_add(1, Ordering::Relaxed);
    (current_epoch_ms() as u32).wrapping_add(bump.wrapping_mul(4096))
}

#[inline]
fn clear_peer_dedup_seqs(
    peer_id: u8,
    recent_block_seqs: &mut [VecDeque<u32>; MAX_PLAYERS],
    recent_pickup_seqs: &mut [VecDeque<u32>; MAX_PLAYERS],
    recent_pickable_seqs: &mut [VecDeque<u32>; MAX_PLAYERS],
    recent_container_seqs: &mut [VecDeque<u32>; MAX_PLAYERS],
    recent_projectile_seqs: &mut [VecDeque<u32>; MAX_PLAYERS],
    recent_combat_seqs: &mut [VecDeque<u32>; MAX_PLAYERS],
    recent_creature_seqs: &mut [VecDeque<u32>; MAX_PLAYERS],
    recent_social_seqs: &mut [VecDeque<u32>; MAX_PLAYERS],
    recent_world_event_seqs: &mut [VecDeque<u32>; MAX_PLAYERS],
    recent_subchunk_seqs: &mut [VecDeque<u32>; MAX_PLAYERS],
) {
    let idx = peer_id as usize;
    if idx < MAX_PLAYERS {
        recent_block_seqs[idx].clear();
        recent_pickup_seqs[idx].clear();
        recent_pickable_seqs[idx].clear();
        recent_container_seqs[idx].clear();
        recent_projectile_seqs[idx].clear();
        recent_combat_seqs[idx].clear();
        recent_creature_seqs[idx].clear();
        recent_social_seqs[idx].clear();
        recent_world_event_seqs[idx].clear();
        recent_subchunk_seqs[idx].clear();
    }
}

#[inline]
fn next_seq_25(seq: &mut u32) -> u32 {
    let cur = *seq & SEQ_MASK_25;
    let next = if cur >= SEQ_MASK_25 { 1 } else { cur + 1 };
    *seq = next;
    next
}

#[inline]
fn next_subchunk_seq(seq: &mut u32) -> u32 {
    next_seq_25(seq)
}

fn resolve_room_targets(
    connected_peers: &[ConnectedPeer],
    active_remotes: &HashMap<u8, Instant>,
    relay_addr: Option<SocketAddr>,
    now: Instant,
    exclude_peer_id: Option<u8>,
    exclude_addr: Option<SocketAddr>,
    allow_relay: bool,
) -> ResolvedTargets {
    let mut direct_targets = Vec::new();
    let mut needs_relay = false;

    for peer in connected_peers {
        if Some(peer.player_id) == exclude_peer_id || Some(peer.addr) == exclude_addr {
            continue;
        }
        if is_peer_direct_active(peer, now) {
            if !direct_targets.contains(&peer.addr) {
                direct_targets.push(peer.addr);
            }
        } else {
            needs_relay = true;
        }
    }

    for &remote_id in active_remotes.keys() {
        if !(1..=7).contains(&remote_id) || Some(remote_id) == exclude_peer_id {
            continue;
        }
        let has_direct = connected_peers.iter().any(|p| {
            p.player_id == remote_id
                && Some(p.addr) != exclude_addr
                && is_peer_direct_active(p, now)
        });
        if !has_direct {
            needs_relay = true;
            break;
        }
    }

    if connected_peers.is_empty()
        && exclude_peer_id.is_none()
        && exclude_addr.is_none()
    {
        needs_relay = true;
    }

    let relay_target = if allow_relay && needs_relay {
        relay_addr.filter(|addr| Some(*addr) != exclude_addr && !direct_targets.contains(addr))
    } else {
        None
    };

    ResolvedTargets {
        direct_targets,
        relay_target,
    }
}

#[inline]
fn send_to_room_targets(socket: &UdpSocket, bytes: &[u8], targets: &ResolvedTargets) {
    for addr in &targets.direct_targets {
        let _ = socket.send_to(bytes, *addr);
    }
    if let Some(relay) = targets.relay_target {
        let _ = socket.send_to(bytes, relay);
    }
}

fn resolve_subchunk_targets(
    target_peer_id: u8,
    connected_peers: &[ConnectedPeer],
    active_remotes: &HashMap<u8, Instant>,
    remote_addr: Option<SocketAddr>,
    has_room_code: bool,
    now: Instant,
) -> ResolvedTargets {
    if target_peer_id > 0 {
        let mut direct_targets = Vec::new();
        let mut matched_peer = false;
        let mut needs_relay = false;

        for peer in connected_peers {
            if peer.player_id == target_peer_id {
                matched_peer = true;
                if is_peer_direct_active(peer, now) {
                    if !direct_targets.contains(&peer.addr) {
                        direct_targets.push(peer.addr);
                    }
                } else {
                    needs_relay = true;
                }
            }
        }

        if matched_peer {
            let relay_target = if needs_relay && has_room_code {
                remote_addr.filter(|addr| !direct_targets.contains(addr))
            } else {
                None
            };
            return ResolvedTargets {
                direct_targets,
                relay_target,
            };
        }

        let relay_target = if has_room_code || connected_peers.is_empty() {
            remote_addr
        } else {
            None
        };
        return ResolvedTargets {
            direct_targets,
            relay_target,
        };
    }

    resolve_room_targets(
        connected_peers,
        active_remotes,
        remote_addr,
        now,
        None,
        None,
        has_room_code || connected_peers.is_empty(),
    )
}

fn compute_host_broadcast_mask(
    connected_peers: &[ConnectedPeer],
    active_remotes: &HashMap<u8, Instant>,
    targets: &ResolvedTargets,
    exclude_peer_id: Option<u8>,
    remote_addr: Option<SocketAddr>,
    has_room_code: bool,
) -> u8 {
    let mut mask: u8 = 0;
    let has_relay = targets.relay_target.is_some();

    for peer in connected_peers {
        if !(1..=7).contains(&peer.player_id) || Some(peer.player_id) == exclude_peer_id {
            continue;
        }
        if has_relay || targets.direct_targets.contains(&peer.addr) {
            mask |= 1u8 << peer.player_id;
        }
    }

    if has_relay {
        for &remote_id in active_remotes.keys() {
            if (1..=7).contains(&remote_id) && Some(remote_id) != exclude_peer_id {
                mask |= 1u8 << remote_id;
            }
        }
    }

    if mask == 0
        && !has_room_code
        && exclude_peer_id.is_none()
        && connected_peers.is_empty()
        && active_remotes.is_empty()
        && remote_addr.is_some()
        && (has_relay || !targets.direct_targets.is_empty())
    {
        mask = 1u8 << 0;
    }

    mask
}

/// Dedicated background UDP worker loop with Room Matchmaking, Ping and Relay support.
fn udp_worker_loop(
    mode: NetworkMode,
    socket: UdpSocket,
    mut remote_addr: Option<SocketAddr>,
    mut room_code: Option<[u8; 6]>,
    running: Arc<AtomicBool>,
    out_player_rx: Receiver<PlayerStateFFI>,
    in_player_tx: Sender<PacketPlayerState>,
    out_block_rx: Receiver<BlockChangeFFI>,
    in_block_tx: Sender<BlockChangeFFI>,
    out_pickup_rx: Receiver<PickupEventFFI>,
    in_pickup_tx: Sender<PickupEventFFI>,
    out_pickable_rx: Receiver<PickableEventFFI>,
    in_pickable_tx: Sender<PickableEventFFI>,
    out_container_rx: Receiver<ContainerSyncFFI>,
    in_container_tx: Sender<ContainerSyncFFI>,
    out_projectile_rx: Receiver<ProjectileSyncFFI>,
    in_projectile_tx: Sender<ProjectileSyncFFI>,
    out_combat_rx: Receiver<CombatEventFFI>,
    in_combat_tx: Sender<CombatEventFFI>,
    out_creature_rx: Receiver<CreatureSyncFFI>,
    in_creature_tx: Sender<CreatureSyncFFI>,
    out_social_rx: Receiver<RoomSocialFFI>,
    in_social_tx: Sender<RoomSocialFFI>,
    out_world_event_rx: Receiver<WorldEventFFI>,
    in_world_event_tx: Sender<WorldEventFFI>,
    out_chunk_rx: Receiver<PacketChunkFragment>,
    in_chunk_tx: Sender<CompletedChunk>,
    out_world_rx: Receiver<WorldHandshakeFFI>,
    incoming_world_info: Arc<Mutex<Option<WorldHandshakeFFI>>>,
    out_subchunk_rx: Receiver<(u8, EncodedSubChunkPacket)>,
    in_voxel_deltas_tx: Sender<BlockChangeFFI>,
    ping_stat: Arc<AtomicU32>,
    peers_stat: Arc<AtomicU32>,
    status_stat: Arc<AtomicU8>,
    assigned_id_stat: Arc<AtomicU8>,
    active_room_code_stat: Arc<Mutex<Option<[u8; 6]>>>,
) {
    let mut seq_player: u32 = seed_player_seq_32();
    let mut seq_block: u32 = seed_seq_25(1);
    let mut seq_pickup: u32 = seed_seq_25(2);
    let mut seq_world_event: u32 = seed_seq_25(3);
    let mut seq_creature_state: u32 = seed_seq_25(4);
    let mut seq_subchunk: u32 = 0;
    let mut recv_buf = [0u8; 1500];
    let mut last_ping = Instant::now();
    let mut last_registration = Instant::now() - Duration::from_secs(10);
    let mut last_handshake_broadcast = Instant::now() - Duration::from_secs(10);

    let mut connected_peers: Vec<ConnectedPeer> = Vec::with_capacity(8);
    let mut pending_acks: Vec<PendingBlockAck> = Vec::with_capacity(64);
    let mut pending_pickable_acks: Vec<PendingPickableAck> = Vec::with_capacity(64);
    let mut pending_container_acks: Vec<PendingContainerAck> = Vec::with_capacity(64);
    let mut pending_projectile_acks: Vec<PendingProjectileAck> = Vec::with_capacity(64);
    let mut pending_combat_acks: Vec<PendingCombatAck> = Vec::with_capacity(64);
    let mut pending_creature_acks: Vec<PendingCreatureAck> = Vec::with_capacity(64);
    let mut pending_social_acks: Vec<PendingSocialAck> = Vec::with_capacity(64);
    let mut pending_subchunk_queue: VecDeque<(u8, EncodedSubChunkPacket)> = VecDeque::new();
    let mut in_flight_subchunks: Vec<PendingSubChunkAck> =
        Vec::with_capacity(MAX_SUBCHUNK_IN_FLIGHT);
    let mut chunk_assembler = ChunkAssembler::new();
    let mut assigned_id: u8 = assigned_id_stat.load(Ordering::Relaxed);
    let mut has_assigned_room_id = false;
    let mut last_host_packet: Option<Instant> = None;
    let mut cached_world_handshake: Option<PacketWorldHandshake> = None;
    let mut last_local_player_state: Option<PlayerStateFFI> = None;
    let mut last_player_tx = Instant::now();
    // In direct/LAN client mode (no Relay room code), trigger an immediate initial Heartbeat so
    // a client waiting on the Main Menu registers with the Host right away instead of stalling 1.5s.
    let mut last_autonomous_keepalive =
        if mode == NetworkMode::Client && room_code.is_none() && remote_addr.is_some() {
            Instant::now() - AUTONOMOUS_KEEPALIVE_INTERVAL
        } else {
            Instant::now()
        };
    let mut last_socket_err_report = Instant::now() - Duration::from_secs(5);
    let mut last_accepted_handshake: Option<(i32, f64, f32)> = None;
    let mut last_relay_handshake_refresh = Instant::now() - RELAY_HANDSHAKE_REFRESH_INTERVAL;
    let mut last_relay_handshake_tod_offset: Option<f32> = None;
    let mut active_remotes: HashMap<u8, Instant> = HashMap::new();
    let mut recent_block_seqs: [VecDeque<u32>; MAX_PLAYERS] =
        std::array::from_fn(|_| VecDeque::with_capacity(64));
    let mut recent_pickup_seqs: [VecDeque<u32>; MAX_PLAYERS] =
        std::array::from_fn(|_| VecDeque::with_capacity(64));
    let mut recent_pickable_seqs: [VecDeque<u32>; MAX_PLAYERS] =
        std::array::from_fn(|_| VecDeque::with_capacity(PICKABLE_DEDUP_CAP));
    let mut recent_container_seqs: [VecDeque<u32>; MAX_PLAYERS] =
        std::array::from_fn(|_| VecDeque::with_capacity(CONTAINER_DEDUP_CAP));
    let mut recent_projectile_seqs: [VecDeque<u32>; MAX_PLAYERS] =
        std::array::from_fn(|_| VecDeque::with_capacity(PROJECTILE_DEDUP_CAP));
    let mut recent_combat_seqs: [VecDeque<u32>; MAX_PLAYERS] =
        std::array::from_fn(|_| VecDeque::with_capacity(COMBAT_DEDUP_CAP));
    let mut recent_creature_seqs: [VecDeque<u32>; MAX_PLAYERS] =
        std::array::from_fn(|_| VecDeque::with_capacity(CREATURE_DEDUP_CAP));
    let mut recent_social_seqs: [VecDeque<u32>; MAX_PLAYERS] =
        std::array::from_fn(|_| VecDeque::with_capacity(SOCIAL_DEDUP_CAP));
    let mut recent_world_event_seqs: [VecDeque<u32>; MAX_PLAYERS] =
        std::array::from_fn(|_| VecDeque::with_capacity(64));
    let mut recent_subchunk_seqs: [VecDeque<u32>; MAX_PLAYERS] =
        std::array::from_fn(|_| VecDeque::with_capacity(SUBCHUNK_DEDUP_CAP));

    // Initial signaling registration only applies when connecting via a room relay
    let relay_target = if room_code.is_some() {
        remote_addr
    } else {
        None
    };
    let mut direct_host_addr: Option<SocketAddr> = None;
    let mut last_direct_host_rx: Option<Instant> = None;
    let mut last_client_punch = Instant::now() - CLIENT_PUNCH_INTERVAL;
    let mut host_secret: u32 = if mode == NetworkMode::Host {
        generate_host_secret(&socket)
    } else {
        0
    };
    const MAX_HOST_CODE_COLLISION_RETRIES: u8 = 3;
    let mut host_collision_retries: u8 = 0;
    let mut host_room_conflict_exhausted = false;

    while running.load(Ordering::Acquire) {
        let mut had_activity = false;
        let now = Instant::now();

        // 1. Periodic Room Registration with Relay Hub (every 5 seconds until connected)
        // Runs BEFORE the handshake drain: the Relay Hub caches a WorldHandshake only for a room it
        // already knows, so a Host that publishes its world in the same frame it created the room
        // would otherwise have its first handshake dropped and recover only on the next 2s re-broadcast.
        if !host_room_conflict_exhausted {
            if let (Some(code), Some(relay)) = (room_code, relay_target) {
                if last_registration.elapsed() >= Duration::from_secs(5) {
                    let role = if mode == NetworkMode::Host { 1 } else { 2 };
                    let mut reg_packet = PacketRoomRegister::new(role, 0, code);
                    if mode == NetworkMode::Host {
                        reg_packet.reserved = (host_secret & 0xFFFF) as u16;
                        reg_packet.padding = ((host_secret >> 16) & 0xFFFF) as u16;
                    }
                    let _ = socket.send_to(bytemuck::bytes_of(&reg_packet), relay);
                    last_registration = now;
                }
            }
        }

        // 1b. Client periodic hole-punch probe toward direct Host address while falling back to Relay
        if mode == NetworkMode::Client {
            if let Some(direct) = direct_host_addr {
                let direct_alive = matches!(
                    last_direct_host_rx,
                    Some(t) if now.duration_since(t) <= DIRECT_P2P_TTL
                );
                if !direct_alive && now.duration_since(last_client_punch) >= CLIENT_PUNCH_INTERVAL {
                    let punch = PacketHeartbeat::new(assigned_id);
                    let _ = socket.send_to(bytemuck::bytes_of(&punch), direct);
                    last_client_punch = now;
                }
            }
        }

        // Check for outgoing world handshake updates (from Host Project)
        while let Ok(info) = out_world_rx.try_recv() {
            let packet = PacketWorldHandshake::new(info);
            let bytes = bytemuck::bytes_of(&packet);
            cached_world_handshake = Some(packet);
            if mode == NetworkMode::Host {
                let targets = resolve_room_targets(
                    &connected_peers,
                    &active_remotes,
                    remote_addr,
                    now,
                    None,
                    None,
                    true,
                );
                send_to_room_targets(&socket, bytes, &targets);
                // Keep RelayHub's cached room.world_handshake fresh even while existing peers use direct P2P
                // so late-joining clients or CGNAT fallback never receive a frozen T_join snapshot.
                if room_code.is_some() {
                    if let Some(relay) = relay_target {
                        if targets.relay_target.is_some() {
                            last_relay_handshake_refresh = now;
                            last_relay_handshake_tod_offset = Some(info.time_of_day_offset);
                        } else {
                            let offset_changed = last_relay_handshake_tod_offset
                                .map(|prev| (info.time_of_day_offset - prev).abs() > 1e-4)
                                .unwrap_or(true);
                            if offset_changed
                                || now.duration_since(last_relay_handshake_refresh)
                                    >= RELAY_HANDSHAKE_REFRESH_INTERVAL
                            {
                                let _ = socket.send_to(bytes, relay);
                                last_relay_handshake_refresh = now;
                                last_relay_handshake_tod_offset = Some(info.time_of_day_offset);
                            }
                        }
                    }
                }
                // Reset keepalive timer so the 2s rebroadcast only fires if C# stops publishing
                last_handshake_broadcast = now;
            }
            had_activity = true;
        }

        // Periodic broadcast of world handshake by Host (every 2 seconds)
        if mode == NetworkMode::Host {
            if let Some(ref packet) = cached_world_handshake {
                if last_handshake_broadcast.elapsed() >= Duration::from_secs(2) {
                    let bytes = bytemuck::bytes_of(packet);
                    let targets = resolve_room_targets(
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        now,
                        None,
                        None,
                        true,
                    );
                    send_to_room_targets(&socket, bytes, &targets);
                    if room_code.is_some() {
                        if let Some(relay) = relay_target {
                            if targets.relay_target.is_some() {
                                last_relay_handshake_refresh = now;
                                last_relay_handshake_tod_offset =
                                    Some(packet.handshake.time_of_day_offset);
                            } else if now.duration_since(last_relay_handshake_refresh)
                                >= RELAY_HANDSHAKE_REFRESH_INTERVAL
                            {
                                let _ = socket.send_to(bytes, relay);
                                last_relay_handshake_refresh = now;
                                last_relay_handshake_tod_offset =
                                    Some(packet.handshake.time_of_day_offset);
                            }
                        }
                    }
                    last_handshake_broadcast = now;
                }
            }
        }

        // 2. Process outgoing player states
        while let Ok(mut player_state) = out_player_rx.try_recv() {
            if mode == NetworkMode::Client && player_state.player_id == 0 {
                player_state.player_id = assigned_id;
            }
            last_local_player_state = Some(player_state);
            last_player_tx = now;
            seq_player = seq_player.wrapping_add(1);
            let packet = PacketPlayerState::new(seq_player, player_state);
            let bytes = bytemuck::bytes_of(&packet);

            if mode == NetworkMode::Host {
                let targets = resolve_room_targets(
                    &connected_peers,
                    &active_remotes,
                    remote_addr,
                    now,
                    None,
                    None,
                    true,
                );
                send_to_room_targets(&socket, bytes, &targets);
            } else if let Some(target) = resolve_client_target(
                direct_host_addr,
                last_direct_host_rx,
                relay_target,
                remote_addr,
                now,
            ) {
                let _ = socket.send_to(bytes, target);
            }
            had_activity = true;
        }

        // 2b. Autonomous background presence keepalive (Phase 14.1):
        // Keep the room, Relay slots, connected peers, and remote puppets alive even if C# stops
        // calling Update()/sc_rust_sync_tick() while the window is unfocused, minimized, paused,
        // or stalled in a synchronous Window.Deactivated save.
        let need_hb = now.duration_since(last_autonomous_keepalive) >= AUTONOMOUS_KEEPALIVE_INTERVAL;
        let need_idle_player = last_local_player_state.is_some()
            && now.duration_since(last_player_tx) >= AUTONOMOUS_KEEPALIVE_INTERVAL;
        if need_hb || need_idle_player {
            let hb_packet = if need_hb {
                last_autonomous_keepalive = now;
                let hb_sender_id =
                    if mode == NetworkMode::Client && room_code.is_none() && !has_assigned_room_id {
                        0
                    } else {
                        assigned_id
                    };
                Some(PacketHeartbeat::new(hb_sender_id))
            } else {
                None
            };
            let idle_player_pkt = if need_idle_player {
                last_player_tx = now;
                last_local_player_state.map(|mut state| {
                    if mode == NetworkMode::Client && state.player_id == 0 {
                        state.player_id = assigned_id;
                    }
                    // Clear transient attack/swing bit while idle in background so puppets do not loop swings.
                    state.action_flags &= !0x02;
                    seq_player = seq_player.wrapping_add(1);
                    PacketPlayerState::new(seq_player, state)
                })
            } else {
                None
            };

            if mode == NetworkMode::Host {
                if !connected_peers.is_empty() || !active_remotes.is_empty() || room_code.is_none()
                {
                    let targets = resolve_room_targets(
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        now,
                        None,
                        None,
                        true,
                    );
                    if let Some(ref hb) = hb_packet {
                        send_to_room_targets(&socket, bytemuck::bytes_of(hb), &targets);
                    }
                    if let Some(ref pkt) = idle_player_pkt {
                        send_to_room_targets(&socket, bytemuck::bytes_of(pkt), &targets);
                    }
                }
            } else if let Some(target) = resolve_client_target(
                direct_host_addr,
                last_direct_host_rx,
                relay_target,
                remote_addr,
                now,
            ) {
                if let Some(ref hb) = hb_packet {
                    if let Err(e) = socket.send_to(bytemuck::bytes_of(hb), target) {
                        if now.duration_since(last_socket_err_report) >= Duration::from_secs(1) {
                            crate::set_last_error(format!("UDP send_to {} failed: {}", target, e));
                            last_socket_err_report = now;
                        }
                    }
                }
                if let Some(ref pkt) = idle_player_pkt {
                    let _ = socket.send_to(bytemuck::bytes_of(pkt), target);
                }
            }
        }

        // 3a. Process outgoing discrete world events (Packet 0x0E) BEFORE 0x02 block mutations so
        // ExplosionFx reaches Clients ahead of same-tick crater block bursts, eliminating phantom
        // DestroyCell drops caused by 0x02 arriving before 0x0E on the wire.
        while let Ok(event) = out_world_event_rx.try_recv() {
            // Authoritative egress guards:
            // - Only Host emits ExplosionFx (1)
            // - Only Clients emit ExplosionRequest (5)
            if (mode == NetworkMode::Client && event.event_type == WORLD_EVENT_EXPLOSION_FX)
                || (mode == NetworkMode::Host && event.event_type == WORLD_EVENT_EXPLOSION_REQUEST)
            {
                continue;
            }
            let raw_seq = next_seq_25(&mut seq_world_event);
            let own_id = if mode == NetworkMode::Host {
                0
            } else {
                assigned_id & 0x07
            };
            let packet = PacketWorldEvent::with_sender(own_id, raw_seq, event);
            let bytes = bytemuck::bytes_of(&packet);

            if mode == NetworkMode::Host {
                let targets = resolve_room_targets(
                    &connected_peers,
                    &active_remotes,
                    remote_addr,
                    now,
                    None,
                    None,
                    true,
                );
                send_to_room_targets(&socket, bytes, &targets);
            } else if let Some(target) = resolve_client_target(
                direct_host_addr,
                last_direct_host_rx,
                relay_target,
                remote_addr,
                now,
            ) {
                let _ = socket.send_to(bytes, target);
            }
            had_activity = true;
        }

        // 3b. Process outgoing block mutations (Reliable with ACK tracking)
        while let Ok(block_change) = out_block_rx.try_recv() {
            let raw_seq = next_seq_25(&mut seq_block);
            let own_id = if mode == NetworkMode::Host {
                0
            } else {
                assigned_id & 0x07
            };
            let packet = PacketBlockChange::with_sender(own_id, raw_seq, block_change);
            let bytes = bytemuck::bytes_of(&packet);

            if mode == NetworkMode::Host {
                let targets = resolve_room_targets(
                    &connected_peers,
                    &active_remotes,
                    remote_addr,
                    now,
                    None,
                    None,
                    true,
                );
                if !targets.direct_targets.is_empty() || targets.relay_target.is_some() {
                    send_to_room_targets(&socket, bytes, &targets);
                    let pending_peer_mask = compute_host_broadcast_mask(
                        &connected_peers,
                        &active_remotes,
                        &targets,
                        None,
                        remote_addr,
                        room_code.is_some(),
                    );
                    if pending_peer_mask != 0 {
                        pending_acks.push(PendingBlockAck {
                            packet,
                            raw_seq,
                            pending_peer_mask,
                            direct_targets: targets.direct_targets,
                            relay_target: targets.relay_target,
                            sent_at: now,
                            retries: 0,
                        });
                    }
                }
            } else if let Some(target) = resolve_client_target(
                direct_host_addr,
                last_direct_host_rx,
                relay_target,
                remote_addr,
                now,
            ) {
                let _ = socket.send_to(bytes, target);
                let (direct_targets, relay) = if Some(target) == relay_target {
                    (Vec::new(), Some(target))
                } else {
                    (vec![target], relay_target)
                };
                pending_acks.push(PendingBlockAck {
                    packet,
                    raw_seq,
                    pending_peer_mask: 1u8 << 0,
                    direct_targets,
                    relay_target: relay,
                    sent_at: now,
                    retries: 0,
                });
            }
            had_activity = true;
        }

        // 3c. Process outgoing ground-item pickups. Unreliable by design: a lost packet leaves the
        // item on the ground, which is exactly the pre-sync behaviour, whereas retransmitting could
        // delete an item the peer already replaced with a new drop at the same spot.
        while let Ok(pickup) = out_pickup_rx.try_recv() {
            let raw_seq = next_seq_25(&mut seq_pickup);
            let own_id = if mode == NetworkMode::Host {
                0
            } else {
                assigned_id & 0x07
            };
            let packet = PacketPickupEvent::with_sender(own_id, raw_seq, pickup);
            let bytes = bytemuck::bytes_of(&packet);

            if mode == NetworkMode::Host {
                let targets = resolve_room_targets(
                    &connected_peers,
                    &active_remotes,
                    remote_addr,
                    now,
                    None,
                    None,
                    true,
                );
                send_to_room_targets(&socket, bytes, &targets);
            } else if let Some(target) = resolve_client_target(
                direct_host_addr,
                last_direct_host_rx,
                relay_target,
                remote_addr,
                now,
            ) {
                let _ = socket.send_to(bytes, target);
            }
            had_activity = true;
        }

        // 3c-2. Process outgoing authoritative Pickable events (Packet 0x0B, Reliable with ACK 0x04).
        // Shares the monotonic 25-bit `seq_block` sequence counter with 0x02 so non-subchunk
        // PacketAck (0x04) `(origin_sender_id, raw_seq)` pairs never collide between 0x02 and 0x0B.
        while let Ok(event) = out_pickable_rx.try_recv() {
            let action = event.action;
            let allowed = if mode == NetworkMode::Host {
                matches!(
                    action,
                    PICKABLE_ACTION_SPAWN | PICKABLE_ACTION_DESPAWN | PICKABLE_ACTION_PICKUP_GRANT
                )
            } else {
                matches!(
                    action,
                    PICKABLE_ACTION_DROP_REQUEST | PICKABLE_ACTION_PICKUP_REQUEST
                )
            };
            if !allowed {
                continue;
            }

            let own_id = if mode == NetworkMode::Host {
                0
            } else {
                assigned_id & 0x07
            };
            let raw_seq = next_seq_25(&mut seq_block);
            let packet = PacketItemDrop::with_sender(own_id, raw_seq, event);
            let bytes = bytemuck::bytes_of(&packet);

            if mode == NetworkMode::Host {
                let is_snapshot = (event.flags & PICKABLE_FLAG_IS_SNAPSHOT) != 0;
                let unicast_target_id = if action == PICKABLE_ACTION_PICKUP_GRANT {
                    if !(1..=7).contains(&event.player_id) {
                        continue;
                    }
                    Some(event.player_id)
                } else if action == PICKABLE_ACTION_SPAWN
                    && is_snapshot
                    && (1..=7).contains(&event.player_id)
                {
                    Some(event.player_id)
                } else {
                    None
                };

                let (targets, pending_peer_mask) = if let Some(target_id) = unicast_target_id {
                    let t = resolve_subchunk_targets(
                        target_id,
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        room_code.is_some(),
                        now,
                    );
                    let mask = if !t.direct_targets.is_empty() || t.relay_target.is_some() {
                        1u8 << target_id
                    } else {
                        0
                    };
                    (t, mask)
                } else {
                    let t = resolve_room_targets(
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        now,
                        None,
                        None,
                        true,
                    );
                    let mask = if !t.direct_targets.is_empty() || t.relay_target.is_some() {
                        compute_host_broadcast_mask(
                            &connected_peers,
                            &active_remotes,
                            &t,
                            None,
                            remote_addr,
                            room_code.is_some(),
                        )
                    } else {
                        0
                    };
                    (t, mask)
                };

                if !targets.direct_targets.is_empty() || targets.relay_target.is_some() {
                    send_to_room_targets(&socket, bytes, &targets);
                    if pending_peer_mask != 0 {
                        pending_pickable_acks.push(PendingPickableAck {
                            packet,
                            raw_seq,
                            pending_peer_mask,
                            direct_targets: targets.direct_targets,
                            relay_target: targets.relay_target,
                            sent_at: now,
                            retries: 0,
                        });
                    }
                }
            } else if let Some(target) = resolve_client_target(
                direct_host_addr,
                last_direct_host_rx,
                relay_target,
                remote_addr,
                now,
            ) {
                let _ = socket.send_to(bytes, target);
                let (direct_targets, relay) = if Some(target) == relay_target {
                    (Vec::new(), Some(target))
                } else {
                    (vec![target], relay_target)
                };
                pending_pickable_acks.push(PendingPickableAck {
                    packet,
                    raw_seq,
                    pending_peer_mask: 1u8 << 0,
                    direct_targets,
                    relay_target: relay,
                    sent_at: now,
                    retries: 0,
                });
            }
            had_activity = true;
        }

        // 3c-3. Process outgoing authoritative Container & Sign sync packets (Packet 0x10, Reliable with ACK 0x04).
        // Shares the monotonic 25-bit `seq_block` sequence counter with 0x02 and 0x0B so non-subchunk
        // PacketAck (0x04) `(origin_sender_id, raw_seq)` pairs never collide across reliable packet types.
        while let Ok(data) = out_container_rx.try_recv() {
            let action = data.action;
            let allowed = if mode == NetworkMode::Host {
                action == CONTAINER_ACTION_FULL_SYNC
            } else {
                matches!(
                    action,
                    CONTAINER_ACTION_SLOT_DELTA_REQUEST
                        | CONTAINER_ACTION_OPEN_QUERY
                        | CONTAINER_ACTION_SIGN_EDIT_REQUEST
                )
            };
            if !allowed {
                continue;
            }

            let own_id = if mode == NetworkMode::Host {
                0
            } else {
                assigned_id & 0x07
            };
            let raw_seq = next_seq_25(&mut seq_block);
            let packet = PacketContainerSync::with_sender(own_id, raw_seq, data);
            let bytes = bytemuck::bytes_of(&packet);

            if mode == NetworkMode::Host {
                let unicast_target_id = if (1..=7).contains(&data.player_id) {
                    Some(data.player_id)
                } else {
                    None
                };

                let (targets, pending_peer_mask) = if let Some(target_id) = unicast_target_id {
                    let t = resolve_subchunk_targets(
                        target_id,
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        room_code.is_some(),
                        now,
                    );
                    let mask = if !t.direct_targets.is_empty() || t.relay_target.is_some() {
                        1u8 << target_id
                    } else {
                        0
                    };
                    (t, mask)
                } else {
                    let t = resolve_room_targets(
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        now,
                        None,
                        None,
                        true,
                    );
                    let mask = if !t.direct_targets.is_empty() || t.relay_target.is_some() {
                        compute_host_broadcast_mask(
                            &connected_peers,
                            &active_remotes,
                            &t,
                            None,
                            remote_addr,
                            room_code.is_some(),
                        )
                    } else {
                        0
                    };
                    (t, mask)
                };

                if !targets.direct_targets.is_empty() || targets.relay_target.is_some() {
                    send_to_room_targets(&socket, bytes, &targets);
                    if pending_peer_mask != 0 {
                        pending_container_acks.push(PendingContainerAck {
                            packet,
                            raw_seq,
                            pending_peer_mask,
                            direct_targets: targets.direct_targets,
                            relay_target: targets.relay_target,
                            sent_at: now,
                            retries: 0,
                        });
                    }
                }
            } else if let Some(target) = resolve_client_target(
                direct_host_addr,
                last_direct_host_rx,
                relay_target,
                remote_addr,
                now,
            ) {
                let _ = socket.send_to(bytes, target);
                let (direct_targets, relay) = if Some(target) == relay_target {
                    (Vec::new(), Some(target))
                } else {
                    (vec![target], relay_target)
                };
                pending_container_acks.push(PendingContainerAck {
                    packet,
                    raw_seq,
                    pending_peer_mask: 1u8 << 0,
                    direct_targets,
                    relay_target: relay,
                    sent_at: now,
                    retries: 0,
                });
            }
            had_activity = true;
        }

        // 3c-4. Process outgoing authoritative Projectile Sync packets (Packet 0x11).
        // Spawn, Despawn, SpawnRequest, and stuck State use reliable ACK (0x04) sharing `seq_block`;
        // non-stuck State updates are fire-and-forget to keep flight bandwidth lean.
        while let Ok(data) = out_projectile_rx.try_recv() {
            let action = data.action;
            let allowed = if mode == NetworkMode::Host {
                matches!(
                    action,
                    PROJECTILE_ACTION_SPAWN | PROJECTILE_ACTION_STATE | PROJECTILE_ACTION_DESPAWN
                )
            } else {
                action == PROJECTILE_ACTION_SPAWN_REQUEST
            };
            if !allowed {
                continue;
            }

            let own_id = if mode == NetworkMode::Host {
                0
            } else {
                assigned_id & 0x07
            };
            let raw_seq = next_seq_25(&mut seq_block);
            let packet = PacketProjectileSync::with_sender(own_id, raw_seq, data);
            let bytes = bytemuck::bytes_of(&packet);
            let is_reliable = action != PROJECTILE_ACTION_STATE
                || (data.flags & PROJECTILE_FLAG_IS_STUCK) != 0;

            if mode == NetworkMode::Host {
                let is_snapshot = (data.flags & PROJECTILE_FLAG_IS_SNAPSHOT) != 0;
                let unicast_target_id = if action == PROJECTILE_ACTION_SPAWN
                    && is_snapshot
                    && (1..=7).contains(&data.owner_id)
                {
                    Some(data.owner_id)
                } else {
                    None
                };

                let (targets, pending_peer_mask) = if let Some(target_id) = unicast_target_id {
                    let t = resolve_subchunk_targets(
                        target_id,
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        room_code.is_some(),
                        now,
                    );
                    let mask = if !t.direct_targets.is_empty() || t.relay_target.is_some() {
                        1u8 << target_id
                    } else {
                        0
                    };
                    (t, mask)
                } else {
                    let t = resolve_room_targets(
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        now,
                        None,
                        None,
                        true,
                    );
                    let mask = if !t.direct_targets.is_empty() || t.relay_target.is_some() {
                        compute_host_broadcast_mask(
                            &connected_peers,
                            &active_remotes,
                            &t,
                            None,
                            remote_addr,
                            room_code.is_some(),
                        )
                    } else {
                        0
                    };
                    (t, mask)
                };

                if !targets.direct_targets.is_empty() || targets.relay_target.is_some() {
                    send_to_room_targets(&socket, bytes, &targets);
                    if is_reliable && pending_peer_mask != 0 {
                        pending_projectile_acks.push(PendingProjectileAck {
                            packet,
                            raw_seq,
                            pending_peer_mask,
                            direct_targets: targets.direct_targets,
                            relay_target: targets.relay_target,
                            sent_at: now,
                            retries: 0,
                        });
                    }
                }
            } else if let Some(target) = resolve_client_target(
                direct_host_addr,
                last_direct_host_rx,
                relay_target,
                remote_addr,
                now,
            ) {
                let _ = socket.send_to(bytes, target);
                let (direct_targets, relay) = if Some(target) == relay_target {
                    (Vec::new(), Some(target))
                } else {
                    (vec![target], relay_target)
                };
                pending_projectile_acks.push(PendingProjectileAck {
                    packet,
                    raw_seq,
                    pending_peer_mask: 1u8 << 0,
                    direct_targets,
                    relay_target: relay,
                    sent_at: now,
                    retries: 0,
                });
            }
            had_activity = true;
        }

        // 3c-5. Process outgoing authoritative Combat, Damage, VitalSync, Respawn & PvP packets (Packet 0x12).
        // Reliable with ACK (0x04) sharing the monotonic 25-bit `seq_block` counter.
        while let Ok(data) = out_combat_rx.try_recv() {
            let action = data.action;
            let allowed = if mode == NetworkMode::Host {
                matches!(
                    action,
                    COMBAT_ACTION_DAMAGE_APPLY
                        | COMBAT_ACTION_VITAL_SYNC
                        | COMBAT_ACTION_RESPAWN_NOTICE
                        | COMBAT_ACTION_PVP_CONFIG
                )
            } else {
                matches!(
                    action,
                    COMBAT_ACTION_ATTACK_REQUEST
                        | COMBAT_ACTION_VITAL_SYNC
                        | COMBAT_ACTION_RESPAWN_NOTICE
                )
            };
            if !allowed {
                continue;
            }

            let own_id = if mode == NetworkMode::Host {
                0
            } else {
                assigned_id & 0x07
            };
            let raw_seq = next_seq_25(&mut seq_block);
            let packet = PacketCombatEvent::with_sender(own_id, raw_seq, data);
            let bytes = bytemuck::bytes_of(&packet);

            if mode == NetworkMode::Host {
                let unicast_target_id = if action == COMBAT_ACTION_DAMAGE_APPLY {
                    if !(1..=7).contains(&data.target_id) {
                        continue;
                    }
                    Some(data.target_id)
                } else if action == COMBAT_ACTION_PVP_CONFIG && (1..=7).contains(&data.target_id) {
                    Some(data.target_id)
                } else {
                    None
                };

                let exclude_peer_id = if matches!(
                    action,
                    COMBAT_ACTION_VITAL_SYNC | COMBAT_ACTION_RESPAWN_NOTICE
                ) && (1..=7).contains(&data.target_id)
                {
                    Some(data.target_id)
                } else {
                    None
                };

                let (targets, pending_peer_mask) = if let Some(target_id) = unicast_target_id {
                    let t = resolve_subchunk_targets(
                        target_id,
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        room_code.is_some(),
                        now,
                    );
                    let mask = if !t.direct_targets.is_empty() || t.relay_target.is_some() {
                        1u8 << target_id
                    } else {
                        0
                    };
                    (t, mask)
                } else {
                    let t = resolve_room_targets(
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        now,
                        exclude_peer_id,
                        None,
                        true,
                    );
                    let mask = if !t.direct_targets.is_empty() || t.relay_target.is_some() {
                        compute_host_broadcast_mask(
                            &connected_peers,
                            &active_remotes,
                            &t,
                            exclude_peer_id,
                            remote_addr,
                            room_code.is_some(),
                        )
                    } else {
                        0
                    };
                    (t, mask)
                };

                if !targets.direct_targets.is_empty() || targets.relay_target.is_some() {
                    send_to_room_targets(&socket, bytes, &targets);
                    if pending_peer_mask != 0 {
                        pending_combat_acks.push(PendingCombatAck {
                            packet,
                            raw_seq,
                            pending_peer_mask,
                            direct_targets: targets.direct_targets,
                            relay_target: targets.relay_target,
                            sent_at: now,
                            retries: 0,
                        });
                    }
                }
            } else if let Some(target) = resolve_client_target(
                direct_host_addr,
                last_direct_host_rx,
                relay_target,
                remote_addr,
                now,
            ) {
                let _ = socket.send_to(bytes, target);
                let (direct_targets, relay) = if Some(target) == relay_target {
                    (Vec::new(), Some(target))
                } else {
                    (vec![target], relay_target)
                };
                pending_combat_acks.push(PendingCombatAck {
                    packet,
                    raw_seq,
                    pending_peer_mask: 1u8 << 0,
                    direct_targets,
                    relay_target: relay,
                    sent_at: now,
                    retries: 0,
                });
            }
            had_activity = true;
        }

        // 3c-6. Process outgoing authoritative Fauna & Living Creature packets (Packet 0x0C).
        // Hybrid reliability:
        // - Spawn (1), Despawn (3), Event (4), AttackRequest (5): reliable with ACK (0x04)
        //   sharing the monotonic 25-bit `seq_block` counter.
        // - State (2): fire-and-forget (no ACK, no retransmit) using `seq_creature_state` so
        //   continuous 20-40 mob locomotion stays lean and never pollutes reliable dedup rings.
        while let Ok(data) = out_creature_rx.try_recv() {
            let action = data.action;
            let allowed = if mode == NetworkMode::Host {
                matches!(
                    action,
                    CREATURE_ACTION_SPAWN
                        | CREATURE_ACTION_STATE
                        | CREATURE_ACTION_DESPAWN
                        | CREATURE_ACTION_EVENT
                )
            } else {
                action == CREATURE_ACTION_ATTACK_REQUEST
            };
            if !allowed {
                continue;
            }

            let own_id = if mode == NetworkMode::Host {
                0
            } else {
                assigned_id & 0x07
            };
            let is_reliable = action != CREATURE_ACTION_STATE;
            let raw_seq = if is_reliable {
                next_seq_25(&mut seq_block)
            } else {
                next_seq_25(&mut seq_creature_state)
            };
            let packet = PacketCreatureSync::with_sender(own_id, raw_seq, data);
            let bytes = bytemuck::bytes_of(&packet);

            if mode == NetworkMode::Host {
                let is_snapshot = (data.flags & CREATURE_FLAG_IS_SNAPSHOT) != 0;
                let unicast_target_id = if action == CREATURE_ACTION_SPAWN
                    && is_snapshot
                    && (1..=7).contains(&data.player_id)
                {
                    Some(data.player_id)
                } else {
                    None
                };

                let (targets, pending_peer_mask) = if let Some(target_id) = unicast_target_id {
                    let t = resolve_subchunk_targets(
                        target_id,
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        room_code.is_some(),
                        now,
                    );
                    let mask = if !t.direct_targets.is_empty() || t.relay_target.is_some() {
                        1u8 << target_id
                    } else {
                        0
                    };
                    (t, mask)
                } else {
                    let t = resolve_room_targets(
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        now,
                        None,
                        None,
                        true,
                    );
                    let mask = if !t.direct_targets.is_empty() || t.relay_target.is_some() {
                        compute_host_broadcast_mask(
                            &connected_peers,
                            &active_remotes,
                            &t,
                            None,
                            remote_addr,
                            room_code.is_some(),
                        )
                    } else {
                        0
                    };
                    (t, mask)
                };

                if !targets.direct_targets.is_empty() || targets.relay_target.is_some() {
                    send_to_room_targets(&socket, bytes, &targets);
                    if is_reliable && pending_peer_mask != 0 {
                        pending_creature_acks.push(PendingCreatureAck {
                            packet,
                            raw_seq,
                            pending_peer_mask,
                            direct_targets: targets.direct_targets,
                            relay_target: targets.relay_target,
                            sent_at: now,
                            retries: 0,
                        });
                    }
                }
            } else if let Some(target) = resolve_client_target(
                direct_host_addr,
                last_direct_host_rx,
                relay_target,
                remote_addr,
                now,
            ) {
                let _ = socket.send_to(bytes, target);
                let (direct_targets, relay) = if Some(target) == relay_target {
                    (Vec::new(), Some(target))
                } else {
                    (vec![target], relay_target)
                };
                pending_creature_acks.push(PendingCreatureAck {
                    packet,
                    raw_seq,
                    pending_peer_mask: 1u8 << 0,
                    direct_targets,
                    relay_target: relay,
                    sent_at: now,
                    retries: 0,
                });
            }
            had_activity = true;
        }

        // 3c-7. Process outgoing authoritative Room Social packets (Packet 0x0F).
        // All 0x0F packets travel reliably with ACK (0x04) sharing the monotonic 25-bit `seq_block`
        // counter (150ms retransmit, max 10 retries).
        while let Ok(data) = out_social_rx.try_recv() {
            let action = data.action;
            let allowed = if mode == NetworkMode::Host {
                matches!(
                    action,
                    SOCIAL_ACTION_CHAT_MESSAGE
                        | SOCIAL_ACTION_PROFILE_ANNOUNCE
                        | SOCIAL_ACTION_KICK_PLAYER
                        | SOCIAL_ACTION_ROOM_CLOSING
                        | SOCIAL_ACTION_TIME_OF_DAY_MODE_SYNC
                        | SOCIAL_ACTION_PLAYER_STATE_CHUNK
                )
            } else {
                matches!(
                    action,
                    SOCIAL_ACTION_CHAT_MESSAGE
                        | SOCIAL_ACTION_PROFILE_ANNOUNCE
                        | SOCIAL_ACTION_PLAYER_STATE_CHUNK
                )
            };
            if !allowed {
                continue;
            }

            let own_id = if mode == NetworkMode::Host {
                0
            } else {
                assigned_id & 0x07
            };
            let raw_seq = next_seq_25(&mut seq_block);
            let packet = PacketRoomSocial::with_sender(own_id, raw_seq, data);
            let bytes = bytemuck::bytes_of(&packet);

            if mode == NetworkMode::Host {
                let unicast_target_id = if action == SOCIAL_ACTION_PLAYER_STATE_CHUNK {
                    if !(1..=7).contains(&packet.data.target_id) {
                        continue;
                    }
                    Some(packet.data.target_id)
                } else if (1..=7).contains(&packet.data.target_id) {
                    Some(packet.data.target_id)
                } else {
                    None
                };

                let (targets, pending_peer_mask) = if let Some(target_id) = unicast_target_id {
                    let t = resolve_subchunk_targets(
                        target_id,
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        room_code.is_some(),
                        now,
                    );
                    let mask = if !t.direct_targets.is_empty() || t.relay_target.is_some() {
                        1u8 << target_id
                    } else {
                        0
                    };
                    (t, mask)
                } else {
                    let t = resolve_room_targets(
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        now,
                        None,
                        None,
                        true,
                    );
                    let mask = if !t.direct_targets.is_empty() || t.relay_target.is_some() {
                        compute_host_broadcast_mask(
                            &connected_peers,
                            &active_remotes,
                            &t,
                            None,
                            remote_addr,
                            room_code.is_some(),
                        )
                    } else {
                        0
                    };
                    (t, mask)
                };

                if !targets.direct_targets.is_empty() || targets.relay_target.is_some() {
                    send_to_room_targets(&socket, bytes, &targets);
                    if pending_peer_mask != 0 {
                        pending_social_acks.push(PendingSocialAck {
                            packet,
                            raw_seq,
                            pending_peer_mask,
                            direct_targets: targets.direct_targets,
                            relay_target: targets.relay_target,
                            sent_at: now,
                            retries: 0,
                        });
                    }
                }
            } else if let Some(target) = resolve_client_target(
                direct_host_addr,
                last_direct_host_rx,
                relay_target,
                remote_addr,
                now,
            ) {
                let _ = socket.send_to(bytes, target);
                let (direct_targets, relay) = if Some(target) == relay_target {
                    (Vec::new(), Some(target))
                } else {
                    (vec![target], relay_target)
                };
                pending_social_acks.push(PendingSocialAck {
                    packet,
                    raw_seq,
                    pending_peer_mask: 1u8 << 0,
                    direct_targets,
                    relay_target: relay,
                    sent_at: now,
                    retries: 0,
                });
            }
            had_activity = true;
        }

        // 4. Process outgoing chunk fragments
        while let Ok(frag) = out_chunk_rx.try_recv() {
            let bytes = bytemuck::bytes_of(&frag);
            if mode == NetworkMode::Host {
                let targets = resolve_room_targets(
                    &connected_peers,
                    &active_remotes,
                    remote_addr,
                    now,
                    None,
                    None,
                    true,
                );
                send_to_room_targets(&socket, bytes, &targets);
            } else if let Some(target) = resolve_client_target(
                direct_host_addr,
                last_direct_host_rx,
                relay_target,
                remote_addr,
                now,
            ) {
                let _ = socket.send_to(bytes, target);
            }
            had_activity = true;
        }

        // 4b. Process outgoing SC-VoxelDB SubChunkSync (0x0D) sliding window
        while let Ok(item) = out_subchunk_rx.try_recv() {
            pending_subchunk_queue.push_back(item);
            had_activity = true;
        }
        while in_flight_subchunks.len() < MAX_SUBCHUNK_IN_FLIGHT {
            let Some((target_peer_id, encoded)) = pending_subchunk_queue.pop_front() else {
                break;
            };
            let seq_id = next_subchunk_seq(&mut seq_subchunk);
            let packed_mode = SubChunkSyncHeader::pack_encoding_mode(
                encoded.encoding_mode & 0x0F,
                target_peer_id,
            );
            let pkt = PacketSubChunkSync::new(
                seq_id,
                encoded.chunk_x,
                encoded.chunk_z,
                encoded.sub_y,
                packed_mode,
                encoded.payload,
            );
            let wire_bytes = pkt.encode_wire();
            let targets = resolve_subchunk_targets(
                target_peer_id,
                &connected_peers,
                &active_remotes,
                remote_addr,
                room_code.is_some(),
                now,
            );
            if !targets.direct_targets.is_empty() || targets.relay_target.is_some() {
                send_to_room_targets(&socket, &wire_bytes, &targets);
                let pending_peer_mask = if mode == NetworkMode::Client {
                    1u8 << 0
                } else if (1..=7).contains(&target_peer_id) {
                    1u8 << target_peer_id
                } else {
                    compute_host_broadcast_mask(
                        &connected_peers,
                        &active_remotes,
                        &targets,
                        None,
                        remote_addr,
                        room_code.is_some(),
                    )
                };
                if pending_peer_mask != 0 {
                    in_flight_subchunks.push(PendingSubChunkAck {
                        seq_id,
                        wire_bytes,
                        pending_peer_mask,
                        direct_targets: targets.direct_targets,
                        relay_target: targets.relay_target,
                        sent_at: now,
                        retries: 0,
                    });
                }
                had_activity = true;
            }
        }

        // 5. Periodic Ping / RTT Measurement (every 1 second)
        if last_ping.elapsed() >= Duration::from_millis(1000) {
            let ping_sender_id =
                if mode == NetworkMode::Client && room_code.is_none() && !has_assigned_room_id {
                    0
                } else {
                    assigned_id
                };
            let ping_packet = PacketPingPong::new(0, ping_sender_id, current_epoch_ms());
            let bytes = bytemuck::bytes_of(&ping_packet);

            if mode == NetworkMode::Host {
                if !connected_peers.is_empty() || !active_remotes.is_empty() || room_code.is_none() {
                    let targets = resolve_room_targets(
                        &connected_peers,
                        &active_remotes,
                        remote_addr,
                        now,
                        None,
                        None,
                        true,
                    );
                    send_to_room_targets(&socket, bytes, &targets);
                }
            } else if let Some(target) = resolve_client_target(
                direct_host_addr,
                last_direct_host_rx,
                relay_target,
                remote_addr,
                now,
            ) {
                let _ = socket.send_to(bytes, target);
            }
            last_ping = now;
        }

        // 6. Reliable ACK Retransmission Check (150ms timeout, max 10 retries)
        for pending in pending_acks.iter_mut() {
            if now.duration_since(pending.sent_at) >= Duration::from_millis(150) {
                if pending.retries < 10 {
                    let bytes = bytemuck::bytes_of(&pending.packet);
                    if mode == NetworkMode::Client {
                        if let Some(target) = resolve_client_target(
                            direct_host_addr,
                            last_direct_host_rx,
                            relay_target,
                            remote_addr,
                            now,
                        ) {
                            let _ = socket.send_to(bytes, target);
                        }
                    } else {
                        for addr in &pending.direct_targets {
                            let _ = socket.send_to(bytes, *addr);
                        }
                        if let Some(relay) = pending.relay_target {
                            let _ = socket.send_to(bytes, relay);
                        }
                    }
                    pending.sent_at = now;
                    pending.retries += 1;
                    had_activity = true;
                } else {
                    pending.retries = pending.retries.saturating_add(1);
                }
            }
        }
        pending_acks.retain(|p| p.retries <= 10);

        // 6a-2. Reliable Pickable (0x0B) Retransmission Check (150ms timeout, max 10 retries)
        for pending in pending_pickable_acks.iter_mut() {
            if now.duration_since(pending.sent_at) >= Duration::from_millis(150) {
                if pending.retries < 10 {
                    let bytes = bytemuck::bytes_of(&pending.packet);
                    if mode == NetworkMode::Client {
                        if let Some(target) = resolve_client_target(
                            direct_host_addr,
                            last_direct_host_rx,
                            relay_target,
                            remote_addr,
                            now,
                        ) {
                            let _ = socket.send_to(bytes, target);
                        }
                    } else {
                        for addr in &pending.direct_targets {
                            let _ = socket.send_to(bytes, *addr);
                        }
                        if let Some(relay) = pending.relay_target {
                            let _ = socket.send_to(bytes, relay);
                        }
                    }
                    pending.sent_at = now;
                    pending.retries += 1;
                    had_activity = true;
                } else {
                    pending.retries = pending.retries.saturating_add(1);
                }
            }
        }
        pending_pickable_acks.retain(|p| p.retries <= 10);

        // 6a-3. Reliable Container/Sign (0x10) Retransmission Check (150ms timeout, max 10 retries)
        for pending in pending_container_acks.iter_mut() {
            if now.duration_since(pending.sent_at) >= Duration::from_millis(150) {
                if pending.retries < 10 {
                    let bytes = bytemuck::bytes_of(&pending.packet);
                    if mode == NetworkMode::Client {
                        if let Some(target) = resolve_client_target(
                            direct_host_addr,
                            last_direct_host_rx,
                            relay_target,
                            remote_addr,
                            now,
                        ) {
                            let _ = socket.send_to(bytes, target);
                        }
                    } else {
                        for addr in &pending.direct_targets {
                            let _ = socket.send_to(bytes, *addr);
                        }
                        if let Some(relay) = pending.relay_target {
                            let _ = socket.send_to(bytes, relay);
                        }
                    }
                    pending.sent_at = now;
                    pending.retries += 1;
                    had_activity = true;
                } else {
                    pending.retries = pending.retries.saturating_add(1);
                }
            }
        }
        pending_container_acks.retain(|p| p.retries <= 10);

        // 6a-4. Reliable Projectile (0x11) Retransmission Check (150ms timeout, max 10 retries)
        for pending in pending_projectile_acks.iter_mut() {
            if now.duration_since(pending.sent_at) >= Duration::from_millis(150) {
                if pending.retries < 10 {
                    let bytes = bytemuck::bytes_of(&pending.packet);
                    if mode == NetworkMode::Client {
                        if let Some(target) = resolve_client_target(
                            direct_host_addr,
                            last_direct_host_rx,
                            relay_target,
                            remote_addr,
                            now,
                        ) {
                            let _ = socket.send_to(bytes, target);
                        }
                    } else {
                        for addr in &pending.direct_targets {
                            let _ = socket.send_to(bytes, *addr);
                        }
                        if let Some(relay) = pending.relay_target {
                            let _ = socket.send_to(bytes, relay);
                        }
                    }
                    pending.sent_at = now;
                    pending.retries += 1;
                    had_activity = true;
                } else {
                    pending.retries = pending.retries.saturating_add(1);
                }
            }
        }
        pending_projectile_acks.retain(|p| p.retries <= 10);

        // 6a-5. Reliable Combat (0x12) Retransmission Check (150ms timeout, max 10 retries)
        for pending in pending_combat_acks.iter_mut() {
            if now.duration_since(pending.sent_at) >= Duration::from_millis(150) {
                if pending.retries < 10 {
                    let bytes = bytemuck::bytes_of(&pending.packet);
                    if mode == NetworkMode::Client {
                        if let Some(target) = resolve_client_target(
                            direct_host_addr,
                            last_direct_host_rx,
                            relay_target,
                            remote_addr,
                            now,
                        ) {
                            let _ = socket.send_to(bytes, target);
                        }
                    } else {
                        for addr in &pending.direct_targets {
                            let _ = socket.send_to(bytes, *addr);
                        }
                        if let Some(relay) = pending.relay_target {
                            let _ = socket.send_to(bytes, relay);
                        }
                    }
                    pending.sent_at = now;
                    pending.retries += 1;
                    had_activity = true;
                } else {
                    pending.retries = pending.retries.saturating_add(1);
                }
            }
        }
        pending_combat_acks.retain(|p| p.retries <= 10);

        // 6a-6. Reliable Creature (0x0C) Retransmission Check (150ms timeout, max 10 retries)
        for pending in pending_creature_acks.iter_mut() {
            if now.duration_since(pending.sent_at) >= Duration::from_millis(150) {
                if pending.retries < 10 {
                    let bytes = bytemuck::bytes_of(&pending.packet);
                    if mode == NetworkMode::Client {
                        if let Some(target) = resolve_client_target(
                            direct_host_addr,
                            last_direct_host_rx,
                            relay_target,
                            remote_addr,
                            now,
                        ) {
                            let _ = socket.send_to(bytes, target);
                        }
                    } else {
                        for addr in &pending.direct_targets {
                            let _ = socket.send_to(bytes, *addr);
                        }
                        if let Some(relay) = pending.relay_target {
                            let _ = socket.send_to(bytes, relay);
                        }
                    }
                    pending.sent_at = now;
                    pending.retries += 1;
                    had_activity = true;
                } else {
                    pending.retries = pending.retries.saturating_add(1);
                }
            }
        }
        pending_creature_acks.retain(|p| p.retries <= 10);

        // 6a-7. Reliable Room Social (0x0F) Retransmission Check (150ms timeout, max 10 retries)
        for pending in pending_social_acks.iter_mut() {
            if now.duration_since(pending.sent_at) >= Duration::from_millis(150) {
                if pending.retries < 10 {
                    let bytes = bytemuck::bytes_of(&pending.packet);
                    if mode == NetworkMode::Client {
                        if let Some(target) = resolve_client_target(
                            direct_host_addr,
                            last_direct_host_rx,
                            relay_target,
                            remote_addr,
                            now,
                        ) {
                            let _ = socket.send_to(bytes, target);
                        }
                    } else {
                        for addr in &pending.direct_targets {
                            let _ = socket.send_to(bytes, *addr);
                        }
                        if let Some(relay) = pending.relay_target {
                            let _ = socket.send_to(bytes, relay);
                        }
                    }
                    pending.sent_at = now;
                    pending.retries += 1;
                    had_activity = true;
                } else {
                    pending.retries = pending.retries.saturating_add(1);
                }
            }
        }
        pending_social_acks.retain(|p| p.retries <= 10);

        // 6b. Reliable SubChunkSync (0x0D) Retransmission Check (200ms timeout, max 10 retries)
        for pending in in_flight_subchunks.iter_mut() {
            if now.duration_since(pending.sent_at) >= SUBCHUNK_RETRANSMIT_TIMEOUT {
                if pending.retries < SUBCHUNK_MAX_RETRIES {
                    for addr in &pending.direct_targets {
                        let _ = socket.send_to(&pending.wire_bytes, *addr);
                    }
                    if let Some(relay) = pending.relay_target {
                        let _ = socket.send_to(&pending.wire_bytes, relay);
                    }
                    pending.sent_at = now;
                    pending.retries += 1;
                    had_activity = true;
                } else {
                    pending.retries = pending.retries.saturating_add(1);
                }
            }
        }
        in_flight_subchunks.retain(|p| p.retries <= SUBCHUNK_MAX_RETRIES);

        // 7. Ingest incoming UDP datagrams
        loop {
            match socket.recv_from(&mut recv_buf) {
                Ok((len, src)) => {
                    had_activity = true;

                    if mode == NetworkMode::Host && Some(src) != relay_target {
                        mark_direct_rx(&mut connected_peers, src, now);
                    } else if mode == NetworkMode::Client
                        && Some(src) == direct_host_addr
                        && Some(src) != relay_target
                    {
                        last_direct_host_rx = Some(now);
                    }
                    let mut direct_src_peer_id: Option<u8> = None;
                    if mode == NetworkMode::Host && remote_addr != Some(src) && room_code.is_none() {
                        if let Some((new_peer_id, is_new)) = get_or_register_client_with_status(
                            &mut connected_peers,
                            src,
                            &socket,
                            relay_target,
                        ) {
                            direct_src_peer_id = Some(new_peer_id);
                            if is_new {
                                clear_peer_dedup_seqs(
                                    new_peer_id,
                                    &mut recent_block_seqs,
                                    &mut recent_pickup_seqs,
                                    &mut recent_pickable_seqs,
                                    &mut recent_container_seqs,
                                    &mut recent_projectile_seqs,
                                    &mut recent_combat_seqs,
                                    &mut recent_creature_seqs,
                                    &mut recent_social_seqs,
                                    &mut recent_world_event_seqs,
                                    &mut recent_subchunk_seqs,
                                );
                                // Immediately dispatch cached WorldHandshake to new direct/LAN client
                                // so Main Menu clients load the Host's world without waiting 2 seconds.
                                if let Some(ref hs) = cached_world_handshake {
                                    let _ = socket.send_to(bytemuck::bytes_of(hs), src);
                                }
                            }
                        }
                    } else if remote_addr.is_none() {
                        remote_addr = Some(src);
                    }
                    if mode == NetworkMode::Host
                        && room_code.is_none()
                        && direct_src_peer_id.is_none()
                    {
                        direct_src_peer_id = connected_peers
                            .iter()
                            .find(|p| p.addr == src)
                            .map(|p| p.player_id);
                    }

                    if len >= 4 && recv_buf[0] == 0x53 && recv_buf[1] == 0x43 && recv_buf[2] == 1 {
                        if mode == NetworkMode::Client && room_code.is_none() {
                            status_stat.store(
                                crate::relay_hub::STATUS_MATCHED_DIRECT_P2P,
                                Ordering::Relaxed,
                            );
                        }
                        let packet_type = recv_buf[3];
                        match packet_type {
                            PACKET_TYPE_ROOM_PEER_INFO => {
                                if len >= 20 {
                                    let info: PacketRoomPeerInfo =
                                        bytemuck::pod_read_unaligned(&recv_buf[..20]);

                                    if mode == NetworkMode::Host
                                        && info.status == crate::relay_hub::STATUS_ROOM_CODE_CONFLICT
                                    {
                                        if room_code == Some(info.room_code) {
                                            if host_collision_retries < MAX_HOST_CODE_COLLISION_RETRIES {
                                                host_collision_retries += 1;
                                                let mut next_code = crate::relay_hub::generate_room_code();
                                                if next_code == info.room_code {
                                                    next_code = crate::relay_hub::generate_room_code();
                                                }
                                                room_code = Some(next_code);
                                                if let Ok(mut guard) = active_room_code_stat.lock() {
                                                    *guard = Some(next_code);
                                                }
                                                host_secret = generate_host_secret(&socket);
                                                status_stat.store(0, Ordering::Relaxed);
                                                if let Some(relay) = relay_target {
                                                    let mut reg_packet = PacketRoomRegister::new(1, 0, next_code);
                                                    reg_packet.reserved = (host_secret & 0xFFFF) as u16;
                                                    reg_packet.padding = ((host_secret >> 16) & 0xFFFF) as u16;
                                                    let _ = socket.send_to(bytemuck::bytes_of(&reg_packet), relay);
                                                    last_registration = now;
                                                }
                                            } else {
                                                host_room_conflict_exhausted = true;
                                                status_stat.store(
                                                    crate::relay_hub::STATUS_ROOM_CODE_CONFLICT,
                                                    Ordering::Relaxed,
                                                );
                                            }
                                        }
                                        continue;
                                    }

                                    if mode == NetworkMode::Host
                                        && info.status == crate::relay_hub::STATUS_MATCHED_DIRECT_P2P
                                        && room_code == Some(info.room_code)
                                    {
                                        host_collision_retries = 0;
                                        host_room_conflict_exhausted = false;
                                    }

                                    status_stat.store(info.status, Ordering::Relaxed);

                                    if info.status == 1 && info.peer_port > 0 {
                                        // Direct P2P Hole Punching endpoint received
                                        let peer_ip = Ipv4Addr::from(info.peer_ipv4.to_be_bytes());
                                        let peer_addr = SocketAddr::V4(SocketAddrV4::new(
                                            peer_ip,
                                            info.peer_port,
                                        ));

                                        if mode == NetworkMode::Client {
                                            // Keep relay_target intact for Anti-CGNAT fallback; only upgrade to
                                            // direct_host_addr once direct packets actually arrive from peer_addr.
                                            direct_host_addr = Some(peer_addr);
                                            if info.assigned_client_id > 0 {
                                                assigned_id = info.assigned_client_id;
                                                assigned_id_stat.store(assigned_id, Ordering::Relaxed);
                                                has_assigned_room_id = true;
                                            }
                                            // Send punch heartbeat
                                            let punch = PacketHeartbeat::new(info.assigned_client_id);
                                            let _ = socket.send_to(bytemuck::bytes_of(&punch), peer_addr);
                                            last_client_punch = now;
                                        } else if mode == NetworkMode::Host && info.assigned_client_id > 0 {
                                            if register_peer_with_id(
                                                &mut connected_peers,
                                                info.assigned_client_id,
                                                peer_addr,
                                                now,
                                            ) {
                                                clear_peer_dedup_seqs(
                                                    info.assigned_client_id,
                                                    &mut recent_block_seqs,
                                                    &mut recent_pickup_seqs,
                                                    &mut recent_pickable_seqs,
                                                    &mut recent_container_seqs,
                                                    &mut recent_projectile_seqs,
                                                    &mut recent_combat_seqs,
                                                    &mut recent_creature_seqs,
                                                    &mut recent_social_seqs,
                                                    &mut recent_world_event_seqs,
                                                    &mut recent_subchunk_seqs,
                                                );
                                            }
                                        }
                                    }
                                }
                            }
                            PACKET_TYPE_PING_PONG => {
                                if len >= 16 {
                                    let ping: PacketPingPong =
                                        bytemuck::pod_read_unaligned(&recv_buf[..16]);
                                    if mode == NetworkMode::Host {
                                        let effective_ping_id = if room_code.is_none() {
                                            direct_src_peer_id.unwrap_or(ping.player_id)
                                        } else {
                                            ping.player_id
                                        };
                                        if (1..=7).contains(&effective_ping_id) {
                                            touch_peer_by_id(
                                                &mut connected_peers,
                                                effective_ping_id,
                                                now,
                                            );
                                            active_remotes.insert(effective_ping_id, now);
                                        }
                                    } else if mode == NetworkMode::Client {
                                        last_host_packet = Some(now);
                                        if ping.player_id == 0 {
                                            active_remotes.insert(0, now);
                                        }
                                    }
                                    if ping.is_pong == 0 {
                                        // Reply with Pong carrying our assigned_id so peers refresh liveness
                                        let pong = PacketPingPong::new(
                                            1,
                                            assigned_id,
                                            ping.timestamp_ms,
                                        );
                                        let _ = socket.send_to(bytemuck::bytes_of(&pong), src);
                                    } else {
                                        // Calculate RTT
                                        let now_ms = current_epoch_ms();
                                        let rtt = now_ms.saturating_sub(ping.timestamp_ms) as u32;
                                        ping_stat.store(rtt.max(1), Ordering::Relaxed);
                                    }
                                }
                            }
                            PACKET_TYPE_PLAYER_STATE => {
                                if len >= 32 {
                                    let packet: PacketPlayerState =
                                        bytemuck::pod_read_unaligned(&recv_buf[..32]);
                                    let _ = in_player_tx.try_send(packet);

                                    if packet.state.player_id != assigned_id {
                                        active_remotes.insert(packet.state.player_id, now);
                                    }
                                    if mode == NetworkMode::Client && packet.state.player_id == 0 {
                                        last_host_packet = Some(now);
                                    }

                                    if mode == NetworkMode::Host {
                                        touch_peer_by_id(
                                            &mut connected_peers,
                                            packet.state.player_id,
                                            now,
                                        );
                                        if room_code.is_some()
                                            && Some(src) != relay_target
                                            && (1..=7).contains(&packet.state.player_id)
                                        {
                                            if register_peer_with_id(
                                                &mut connected_peers,
                                                packet.state.player_id,
                                                src,
                                                now,
                                            ) {
                                                clear_peer_dedup_seqs(
                                                    packet.state.player_id,
                                                    &mut recent_block_seqs,
                                                    &mut recent_pickup_seqs,
                                                    &mut recent_pickable_seqs,
                                                    &mut recent_container_seqs,
                                                    &mut recent_projectile_seqs,
                                                    &mut recent_combat_seqs,
                                                    &mut recent_creature_seqs,
                                                    &mut recent_social_seqs,
                                                    &mut recent_world_event_seqs,
                                                    &mut recent_subchunk_seqs,
                                                );
                                            }
                                            mark_direct_rx(&mut connected_peers, src, now);
                                        } else {
                                            get_or_register_client(
                                                &mut connected_peers,
                                                src,
                                                &socket,
                                                relay_target,
                                            );
                                        }
                                        let exclude_peer_id = if packet.state.player_id > 0 {
                                            Some(packet.state.player_id)
                                        } else {
                                            None
                                        };
                                        let targets = resolve_room_targets(
                                            &connected_peers,
                                            &active_remotes,
                                            relay_target,
                                            now,
                                            exclude_peer_id,
                                            Some(src),
                                            Some(src) != relay_target,
                                        );
                                        send_to_room_targets(&socket, &recv_buf[..32], &targets);
                                    }
                                }
                            }
                            PACKET_TYPE_BLOCK_CHANGE => {
                                if len >= 24 {
                                    let packet: PacketBlockChange =
                                        bytemuck::pod_read_unaligned(&recv_buf[..24]);
                                    let sender_id = packet.player_id();
                                    let raw_seq = packet.raw_seq();
                                    let own_id = if mode == NetworkMode::Host {
                                        0
                                    } else {
                                        assigned_id & 0x07
                                    };
                                    let is_self_echo = mode == NetworkMode::Client
                                        && room_code.is_some()
                                        && has_assigned_room_id
                                        && sender_id == own_id;

                                    if !is_self_echo {
                                        let should_ack = mode == NetworkMode::Host || sender_id == 0;
                                        if should_ack {
                                            let ack = PacketAck::from_parts(
                                                false,
                                                own_id,
                                                sender_id,
                                                raw_seq,
                                            );
                                            let ack_dest = if mode == NetworkMode::Client {
                                                resolve_client_target(
                                                    direct_host_addr,
                                                    last_direct_host_rx,
                                                    relay_target,
                                                    remote_addr,
                                                    now,
                                                )
                                                .unwrap_or(src)
                                            } else {
                                                src
                                            };
                                            let _ = socket.send_to(bytemuck::bytes_of(&ack), ack_dest);
                                        }

                                        let sender_idx = (sender_id as usize).min(MAX_PLAYERS - 1);
                                        let dedup = &mut recent_block_seqs[sender_idx];
                                        if !dedup.contains(&raw_seq) {
                                            if dedup.len() >= 64 {
                                                dedup.pop_front();
                                            }
                                            dedup.push_back(raw_seq);
                                            let _ = in_block_tx.try_send(packet.block_change);
                                        }

                                        if mode == NetworkMode::Host {
                                            touch_peer_by_id(&mut connected_peers, sender_id, now);
                                            if room_code.is_some()
                                                && Some(src) != relay_target
                                                && (1..=7).contains(&sender_id)
                                            {
                                                register_peer_with_id(
                                                    &mut connected_peers,
                                                    sender_id,
                                                    src,
                                                    now,
                                                );
                                                mark_direct_rx(&mut connected_peers, src, now);
                                            } else {
                                                get_or_register_client(
                                                    &mut connected_peers,
                                                    src,
                                                    &socket,
                                                    relay_target,
                                                );
                                            }
                                            if sender_id > 0 {
                                                active_remotes.insert(sender_id, now);
                                            }

                                            let exclude_peer_id = if sender_id > 0 {
                                                Some(sender_id)
                                            } else {
                                                None
                                            };
                                            let targets = resolve_room_targets(
                                                &connected_peers,
                                                &active_remotes,
                                                relay_target,
                                                now,
                                                exclude_peer_id,
                                                Some(src),
                                                Some(src) != relay_target,
                                            );
                                            if !targets.direct_targets.is_empty()
                                                || targets.relay_target.is_some()
                                            {
                                                // Preserve original sender bytes (`packet.seq`) on forward.
                                                // Clients only ACK Host-originated (`sender_id == 0`) 0x02 packets,
                                                // so forwarded client edits are not tracked in Host `pending_acks`.
                                                send_to_room_targets(
                                                    &socket,
                                                    &recv_buf[..24],
                                                    &targets,
                                                );
                                            }
                                        }
                                    }
                                }
                            }
                            PACKET_TYPE_PICKUP_EVENT => {
                                if len >= 24 {
                                    let packet: PacketPickupEvent =
                                        bytemuck::pod_read_unaligned(&recv_buf[..24]);
                                    let picker_id = packet.picker_id();
                                    let raw_seq = packet.raw_seq();
                                    let own_id = if mode == NetworkMode::Host {
                                        0
                                    } else {
                                        assigned_id & 0x07
                                    };
                                    let is_self_echo = mode == NetworkMode::Client
                                        && room_code.is_some()
                                        && has_assigned_room_id
                                        && picker_id == own_id;

                                    if !is_self_echo {
                                        let picker_idx = (picker_id as usize).min(MAX_PLAYERS - 1);
                                        let dedup = &mut recent_pickup_seqs[picker_idx];
                                        if !dedup.contains(&raw_seq) {
                                            if dedup.len() >= 64 {
                                                dedup.pop_front();
                                            }
                                            dedup.push_back(raw_seq);
                                            let _ = in_pickup_tx.try_send(packet.pickup);
                                        }

                                        if mode == NetworkMode::Host {
                                            touch_peer_by_id(&mut connected_peers, picker_id, now);
                                            if room_code.is_some()
                                                && Some(src) != relay_target
                                                && (1..=7).contains(&picker_id)
                                            {
                                                register_peer_with_id(
                                                    &mut connected_peers,
                                                    picker_id,
                                                    src,
                                                    now,
                                                );
                                                mark_direct_rx(&mut connected_peers, src, now);
                                            } else {
                                                get_or_register_client(
                                                    &mut connected_peers,
                                                    src,
                                                    &socket,
                                                    relay_target,
                                                );
                                            }
                                            if picker_id > 0 {
                                                active_remotes.insert(picker_id, now);
                                            }

                                            let exclude_peer_id = if picker_id > 0 {
                                                Some(picker_id)
                                            } else {
                                                None
                                            };
                                            let targets = resolve_room_targets(
                                                &connected_peers,
                                                &active_remotes,
                                                relay_target,
                                                now,
                                                exclude_peer_id,
                                                Some(src),
                                                Some(src) != relay_target,
                                            );
                                            send_to_room_targets(&socket, &recv_buf[..24], &targets);
                                        }
                                    }
                                }
                            }
                            PACKET_TYPE_ITEM_DROP => {
                                if len >= 48 {
                                    let packet: PacketItemDrop =
                                        bytemuck::pod_read_unaligned(&recv_buf[..48]);
                                    if packet.is_valid() {
                                        let sender_id = packet.sender_id();
                                        let raw_seq = packet.raw_seq();
                                        let own_id = if mode == NetworkMode::Host {
                                            0
                                        } else {
                                            assigned_id & 0x07
                                        };
                                        let action = packet.event.action;

                                        if mode == NetworkMode::Host {
                                            // Host accepts ONLY client-originated DropRequest (3)
                                            // and PickupRequest (4), never forwarded raw to other clients.
                                            let authorized = sender_id != 0
                                                && matches!(
                                                    action,
                                                    PICKABLE_ACTION_DROP_REQUEST
                                                        | PICKABLE_ACTION_PICKUP_REQUEST
                                                );
                                            if authorized {
                                                touch_peer_by_id(
                                                    &mut connected_peers,
                                                    sender_id,
                                                    now,
                                                );
                                                if room_code.is_some()
                                                    && Some(src) != relay_target
                                                    && (1..=7).contains(&sender_id)
                                                {
                                                    register_peer_with_id(
                                                        &mut connected_peers,
                                                        sender_id,
                                                        src,
                                                        now,
                                                    );
                                                    mark_direct_rx(&mut connected_peers, src, now);
                                                } else {
                                                    get_or_register_client(
                                                        &mut connected_peers,
                                                        src,
                                                        &socket,
                                                        relay_target,
                                                    );
                                                }
                                                active_remotes.insert(sender_id, now);

                                                let ack = PacketAck::from_parts(
                                                    false,
                                                    0,
                                                    sender_id,
                                                    raw_seq,
                                                );
                                                let _ = socket.send_to(bytemuck::bytes_of(&ack), src);

                                                let sender_idx =
                                                    (sender_id as usize).min(MAX_PLAYERS - 1);
                                                let dedup = &mut recent_pickable_seqs[sender_idx];
                                                if !dedup.contains(&raw_seq) {
                                                    if dedup.len() >= PICKABLE_DEDUP_CAP {
                                                        dedup.pop_front();
                                                    }
                                                    dedup.push_back(raw_seq);
                                                    let mut ev = packet.event;
                                                    ev.player_id = sender_id;
                                                    let _ = in_pickable_tx.try_send(ev);
                                                }
                                            }
                                        } else {
                                            // Client accepts ONLY Host-originated (sender_id == 0)
                                            // Spawn (1), Despawn (2), and PickupGrant (5).
                                            let is_snapshot =
                                                (packet.event.flags & PICKABLE_FLAG_IS_SNAPSHOT) != 0;
                                            let addressed_to_me = match action {
                                                PICKABLE_ACTION_PICKUP_GRANT => {
                                                    packet.event.player_id == own_id
                                                }
                                                PICKABLE_ACTION_SPAWN
                                                    if is_snapshot && packet.event.player_id != 0 =>
                                                {
                                                    packet.event.player_id == own_id
                                                }
                                                PICKABLE_ACTION_SPAWN | PICKABLE_ACTION_DESPAWN => {
                                                    true
                                                }
                                                _ => false,
                                            };

                                            if sender_id == 0 && addressed_to_me {
                                                let ack = PacketAck::from_parts(
                                                    false,
                                                    own_id,
                                                    0,
                                                    raw_seq,
                                                );
                                                let ack_dest = resolve_client_target(
                                                    direct_host_addr,
                                                    last_direct_host_rx,
                                                    relay_target,
                                                    remote_addr,
                                                    now,
                                                )
                                                .unwrap_or(src);
                                                let _ =
                                                    socket.send_to(bytemuck::bytes_of(&ack), ack_dest);

                                                let dedup = &mut recent_pickable_seqs[0];
                                                if !dedup.contains(&raw_seq) {
                                                    if dedup.len() >= PICKABLE_DEDUP_CAP {
                                                        dedup.pop_front();
                                                    }
                                                    dedup.push_back(raw_seq);
                                                    let _ = in_pickable_tx.try_send(packet.event);
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            PACKET_TYPE_CONTAINER_SYNC => {
                                if len >= 168 {
                                    let packet: PacketContainerSync =
                                        bytemuck::pod_read_unaligned(&recv_buf[..168]);
                                    if packet.is_valid() {
                                        let sender_id = packet.sender_id();
                                        let raw_seq = packet.raw_seq();
                                        let own_id = if mode == NetworkMode::Host {
                                            0
                                        } else {
                                            assigned_id & 0x07
                                        };
                                        let action = packet.data.action;

                                        if mode == NetworkMode::Host {
                                            // Host accepts ONLY client-originated SlotDeltaRequest (2),
                                            // OpenQuery (3), and SignEditRequest (4), never forwarded raw.
                                            let authorized = sender_id != 0
                                                && matches!(
                                                    action,
                                                    CONTAINER_ACTION_SLOT_DELTA_REQUEST
                                                        | CONTAINER_ACTION_OPEN_QUERY
                                                        | CONTAINER_ACTION_SIGN_EDIT_REQUEST
                                                );
                                            if authorized {
                                                touch_peer_by_id(
                                                    &mut connected_peers,
                                                    sender_id,
                                                    now,
                                                );
                                                if room_code.is_some()
                                                    && Some(src) != relay_target
                                                    && (1..=7).contains(&sender_id)
                                                {
                                                    register_peer_with_id(
                                                        &mut connected_peers,
                                                        sender_id,
                                                        src,
                                                        now,
                                                    );
                                                    mark_direct_rx(&mut connected_peers, src, now);
                                                } else {
                                                    get_or_register_client(
                                                        &mut connected_peers,
                                                        src,
                                                        &socket,
                                                        relay_target,
                                                    );
                                                }
                                                active_remotes.insert(sender_id, now);

                                                let ack = PacketAck::from_parts(
                                                    false,
                                                    0,
                                                    sender_id,
                                                    raw_seq,
                                                );
                                                let _ = socket.send_to(bytemuck::bytes_of(&ack), src);

                                                let sender_idx =
                                                    (sender_id as usize).min(MAX_PLAYERS - 1);
                                                let dedup = &mut recent_container_seqs[sender_idx];
                                                if !dedup.contains(&raw_seq) {
                                                    if dedup.len() >= CONTAINER_DEDUP_CAP {
                                                        dedup.pop_front();
                                                    }
                                                    dedup.push_back(raw_seq);
                                                    let mut ev = packet.data;
                                                    ev.player_id = sender_id;
                                                    let _ = in_container_tx.try_send(ev);
                                                }
                                            }
                                        } else {
                                            // Client accepts ONLY Host-originated (sender_id == 0)
                                            // FullSync (1) addressed to broadcast (0) or own_id.
                                            let addressed_to_me = action == CONTAINER_ACTION_FULL_SYNC
                                                && (packet.data.player_id == 0
                                                    || packet.data.player_id == own_id);

                                            if sender_id == 0 && addressed_to_me {
                                                let ack = PacketAck::from_parts(
                                                    false,
                                                    own_id,
                                                    0,
                                                    raw_seq,
                                                );
                                                let ack_dest = resolve_client_target(
                                                    direct_host_addr,
                                                    last_direct_host_rx,
                                                    relay_target,
                                                    remote_addr,
                                                    now,
                                                )
                                                .unwrap_or(src);
                                                let _ =
                                                    socket.send_to(bytemuck::bytes_of(&ack), ack_dest);

                                                let dedup = &mut recent_container_seqs[0];
                                                if !dedup.contains(&raw_seq) {
                                                    if dedup.len() >= CONTAINER_DEDUP_CAP {
                                                        dedup.pop_front();
                                                    }
                                                    dedup.push_back(raw_seq);
                                                    let _ = in_container_tx.try_send(packet.data);
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            PACKET_TYPE_PROJECTILE_SYNC => {
                                if len >= 56 {
                                    let packet: PacketProjectileSync =
                                        bytemuck::pod_read_unaligned(&recv_buf[..56]);
                                    if packet.is_valid() {
                                        let sender_id = packet.sender_id();
                                        let raw_seq = packet.raw_seq();
                                        let own_id = if mode == NetworkMode::Host {
                                            0
                                        } else {
                                            assigned_id & 0x07
                                        };
                                        let action = packet.data.action;

                                        if mode == NetworkMode::Host {
                                            // Host accepts ONLY client-originated SpawnRequest (4), never forwarded raw.
                                            let authorized = sender_id != 0
                                                && action == PROJECTILE_ACTION_SPAWN_REQUEST;
                                            if authorized {
                                                touch_peer_by_id(
                                                    &mut connected_peers,
                                                    sender_id,
                                                    now,
                                                );
                                                if room_code.is_some()
                                                    && Some(src) != relay_target
                                                    && (1..=7).contains(&sender_id)
                                                {
                                                    register_peer_with_id(
                                                        &mut connected_peers,
                                                        sender_id,
                                                        src,
                                                        now,
                                                    );
                                                    mark_direct_rx(&mut connected_peers, src, now);
                                                } else {
                                                    get_or_register_client(
                                                        &mut connected_peers,
                                                        src,
                                                        &socket,
                                                        relay_target,
                                                    );
                                                }
                                                active_remotes.insert(sender_id, now);

                                                let ack = PacketAck::from_parts(
                                                    false,
                                                    0,
                                                    sender_id,
                                                    raw_seq,
                                                );
                                                let _ = socket.send_to(bytemuck::bytes_of(&ack), src);

                                                let sender_idx =
                                                    (sender_id as usize).min(MAX_PLAYERS - 1);
                                                let dedup = &mut recent_projectile_seqs[sender_idx];
                                                if !dedup.contains(&raw_seq) {
                                                    if dedup.len() >= PROJECTILE_DEDUP_CAP {
                                                        dedup.pop_front();
                                                    }
                                                    dedup.push_back(raw_seq);
                                                    let mut ev = packet.data;
                                                    ev.owner_id = sender_id;
                                                    let _ = in_projectile_tx.try_send(ev);
                                                }
                                            }
                                        } else {
                                            // Client accepts ONLY Host-originated (sender_id == 0)
                                            // Spawn (1), State (2), and Despawn (3).
                                            let is_snapshot = (packet.data.flags
                                                & PROJECTILE_FLAG_IS_SNAPSHOT)
                                                != 0;
                                            let addressed_to_me = match action {
                                                PROJECTILE_ACTION_SPAWN
                                                    if is_snapshot && packet.data.owner_id != 0 =>
                                                {
                                                    packet.data.owner_id == own_id
                                                }
                                                PROJECTILE_ACTION_SPAWN
                                                | PROJECTILE_ACTION_STATE
                                                | PROJECTILE_ACTION_DESPAWN => true,
                                                _ => false,
                                            };

                                            if sender_id == 0 && addressed_to_me {
                                                let is_reliable = action != PROJECTILE_ACTION_STATE
                                                    || (packet.data.flags & PROJECTILE_FLAG_IS_STUCK)
                                                        != 0;
                                                if is_reliable {
                                                    let ack = PacketAck::from_parts(
                                                        false,
                                                        own_id,
                                                        0,
                                                        raw_seq,
                                                    );
                                                    let ack_dest = resolve_client_target(
                                                        direct_host_addr,
                                                        last_direct_host_rx,
                                                        relay_target,
                                                        remote_addr,
                                                        now,
                                                    )
                                                    .unwrap_or(src);
                                                    let _ = socket.send_to(
                                                        bytemuck::bytes_of(&ack),
                                                        ack_dest,
                                                    );
                                                }

                                                let dedup = &mut recent_projectile_seqs[0];
                                                if !dedup.contains(&raw_seq) {
                                                    if dedup.len() >= PROJECTILE_DEDUP_CAP {
                                                        dedup.pop_front();
                                                    }
                                                    dedup.push_back(raw_seq);
                                                    let _ = in_projectile_tx.try_send(packet.data);
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            PACKET_TYPE_COMBAT_EVENT => {
                                if len >= 44 {
                                    let packet: PacketCombatEvent =
                                        bytemuck::pod_read_unaligned(&recv_buf[..44]);
                                    if packet.is_valid() {
                                        let sender_id = packet.sender_id();
                                        let raw_seq = packet.raw_seq();
                                        let own_id = if mode == NetworkMode::Host {
                                            0
                                        } else {
                                            assigned_id & 0x07
                                        };
                                        let action = packet.data.action;

                                        if mode == NetworkMode::Host {
                                            // Host accepts ONLY client-originated AttackRequest (1),
                                            // VitalSync (3), and RespawnNotice (4).
                                            // Client-spoofed DamageApply (2) or PvpConfig (5) are rejected.
                                            let authorized = sender_id != 0
                                                && matches!(
                                                    action,
                                                    COMBAT_ACTION_ATTACK_REQUEST
                                                        | COMBAT_ACTION_VITAL_SYNC
                                                        | COMBAT_ACTION_RESPAWN_NOTICE
                                                );
                                            if authorized {
                                                touch_peer_by_id(
                                                    &mut connected_peers,
                                                    sender_id,
                                                    now,
                                                );
                                                if room_code.is_some()
                                                    && Some(src) != relay_target
                                                    && (1..=7).contains(&sender_id)
                                                {
                                                    register_peer_with_id(
                                                        &mut connected_peers,
                                                        sender_id,
                                                        src,
                                                        now,
                                                    );
                                                    mark_direct_rx(&mut connected_peers, src, now);
                                                } else {
                                                    get_or_register_client(
                                                        &mut connected_peers,
                                                        src,
                                                        &socket,
                                                        relay_target,
                                                    );
                                                }
                                                active_remotes.insert(sender_id, now);

                                                let ack = PacketAck::from_parts(
                                                    false,
                                                    0,
                                                    sender_id,
                                                    raw_seq,
                                                );
                                                let _ = socket.send_to(bytemuck::bytes_of(&ack), src);

                                                let sender_idx =
                                                    (sender_id as usize).min(MAX_PLAYERS - 1);
                                                let dedup = &mut recent_combat_seqs[sender_idx];
                                                if !dedup.contains(&raw_seq) {
                                                    if dedup.len() >= COMBAT_DEDUP_CAP {
                                                        dedup.pop_front();
                                                    }
                                                    dedup.push_back(raw_seq);

                                                    let mut ev = packet.data;
                                                    if action == COMBAT_ACTION_ATTACK_REQUEST {
                                                        ev.attacker_id = sender_id;
                                                        let _ = in_combat_tx.try_send(ev);
                                                    } else {
                                                        // VitalSync / RespawnNotice: stamp target_id = sender_id,
                                                        // deliver to Host C#, and re-broadcast reliably as Host
                                                        // (sender_id == 0) to all OTHER clients.
                                                        ev.target_id = sender_id;
                                                        let _ = in_combat_tx.try_send(ev);

                                                        let fwd_seq = next_seq_25(&mut seq_block);
                                                        let fwd_pkt =
                                                            PacketCombatEvent::with_sender(
                                                                0, fwd_seq, ev,
                                                            );
                                                        let fwd_bytes =
                                                            bytemuck::bytes_of(&fwd_pkt);
                                                        let targets = resolve_room_targets(
                                                            &connected_peers,
                                                            &active_remotes,
                                                            remote_addr,
                                                            now,
                                                            Some(sender_id),
                                                            None,
                                                            true,
                                                        );
                                                        if !targets.direct_targets.is_empty()
                                                            || targets.relay_target.is_some()
                                                        {
                                                            send_to_room_targets(
                                                                &socket,
                                                                fwd_bytes,
                                                                &targets,
                                                            );
                                                            let mask = compute_host_broadcast_mask(
                                                                &connected_peers,
                                                                &active_remotes,
                                                                &targets,
                                                                Some(sender_id),
                                                                remote_addr,
                                                                room_code.is_some(),
                                                            );
                                                            if mask != 0 {
                                                                pending_combat_acks.push(
                                                                    PendingCombatAck {
                                                                        packet: fwd_pkt,
                                                                        raw_seq: fwd_seq,
                                                                        pending_peer_mask: mask,
                                                                        direct_targets: targets
                                                                            .direct_targets,
                                                                        relay_target: targets
                                                                            .relay_target,
                                                                        sent_at: now,
                                                                        retries: 0,
                                                                    },
                                                                );
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        } else {
                                            // Client accepts ONLY Host-originated (sender_id == 0)
                                            // DamageApply (2), VitalSync (3), RespawnNotice (4), and PvpConfig (5).
                                            let addressed_to_me = match action {
                                                COMBAT_ACTION_DAMAGE_APPLY => {
                                                    packet.data.target_id == own_id
                                                }
                                                COMBAT_ACTION_PVP_CONFIG => {
                                                    packet.data.target_id == 255
                                                        || packet.data.target_id == 0
                                                        || packet.data.target_id == own_id
                                                }
                                                COMBAT_ACTION_VITAL_SYNC
                                                | COMBAT_ACTION_RESPAWN_NOTICE => {
                                                    packet.data.target_id != own_id
                                                }
                                                _ => false,
                                            };

                                            if sender_id == 0 && addressed_to_me {
                                                let ack = PacketAck::from_parts(
                                                    false,
                                                    own_id,
                                                    0,
                                                    raw_seq,
                                                );
                                                let ack_dest = resolve_client_target(
                                                    direct_host_addr,
                                                    last_direct_host_rx,
                                                    relay_target,
                                                    remote_addr,
                                                    now,
                                                )
                                                .unwrap_or(src);
                                                let _ = socket
                                                    .send_to(bytemuck::bytes_of(&ack), ack_dest);

                                                let dedup = &mut recent_combat_seqs[0];
                                                if !dedup.contains(&raw_seq) {
                                                    if dedup.len() >= COMBAT_DEDUP_CAP {
                                                        dedup.pop_front();
                                                    }
                                                    dedup.push_back(raw_seq);
                                                    let _ = in_combat_tx.try_send(packet.data);
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            PACKET_TYPE_CREATURE_SYNC => {
                                if len >= 64 {
                                    let packet: PacketCreatureSync =
                                        bytemuck::pod_read_unaligned(&recv_buf[..64]);
                                    if packet.is_valid() {
                                        let sender_id = packet.sender_id();
                                        let raw_seq = packet.raw_seq();
                                        let own_id = if mode == NetworkMode::Host {
                                            0
                                        } else {
                                            assigned_id & 0x07
                                        };
                                        let action = packet.data.action;

                                        if mode == NetworkMode::Host {
                                            // Host accepts ONLY client-originated AttackRequest (5),
                                            // forcing player_id = sender_id and never forwarding raw.
                                            let authorized = sender_id != 0
                                                && action == CREATURE_ACTION_ATTACK_REQUEST;
                                            if authorized {
                                                touch_peer_by_id(
                                                    &mut connected_peers,
                                                    sender_id,
                                                    now,
                                                );
                                                if room_code.is_some()
                                                    && Some(src) != relay_target
                                                    && (1..=7).contains(&sender_id)
                                                {
                                                    register_peer_with_id(
                                                        &mut connected_peers,
                                                        sender_id,
                                                        src,
                                                        now,
                                                    );
                                                    mark_direct_rx(&mut connected_peers, src, now);
                                                } else {
                                                    get_or_register_client(
                                                        &mut connected_peers,
                                                        src,
                                                        &socket,
                                                        relay_target,
                                                    );
                                                }
                                                active_remotes.insert(sender_id, now);

                                                let ack = PacketAck::from_parts(
                                                    false,
                                                    0,
                                                    sender_id,
                                                    raw_seq,
                                                );
                                                let _ = socket.send_to(bytemuck::bytes_of(&ack), src);

                                                let sender_idx =
                                                    (sender_id as usize).min(MAX_PLAYERS - 1);
                                                let dedup = &mut recent_creature_seqs[sender_idx];
                                                if !dedup.contains(&raw_seq) {
                                                    if dedup.len() >= CREATURE_DEDUP_CAP {
                                                        dedup.pop_front();
                                                    }
                                                    dedup.push_back(raw_seq);
                                                    let mut ev = packet.data;
                                                    ev.player_id = sender_id;
                                                    let _ = in_creature_tx.try_send(ev);
                                                }
                                            }
                                        } else {
                                            // Client accepts ONLY Host-originated (sender_id == 0)
                                            // Spawn (1), State (2), Despawn (3), and Event (4).
                                            let is_snapshot = (packet.data.flags
                                                & CREATURE_FLAG_IS_SNAPSHOT)
                                                != 0;
                                            let addressed_to_me = match action {
                                                CREATURE_ACTION_SPAWN
                                                    if is_snapshot && packet.data.player_id != 0 =>
                                                {
                                                    packet.data.player_id == own_id
                                                }
                                                CREATURE_ACTION_SPAWN
                                                | CREATURE_ACTION_STATE
                                                | CREATURE_ACTION_DESPAWN
                                                | CREATURE_ACTION_EVENT => true,
                                                _ => false,
                                            };

                                            if sender_id == 0 && addressed_to_me {
                                                let is_reliable = action != CREATURE_ACTION_STATE;
                                                if is_reliable {
                                                    let ack = PacketAck::from_parts(
                                                        false,
                                                        own_id,
                                                        0,
                                                        raw_seq,
                                                    );
                                                    let ack_dest = resolve_client_target(
                                                        direct_host_addr,
                                                        last_direct_host_rx,
                                                        relay_target,
                                                        remote_addr,
                                                        now,
                                                    )
                                                    .unwrap_or(src);
                                                    let _ = socket.send_to(
                                                        bytemuck::bytes_of(&ack),
                                                        ack_dest,
                                                    );

                                                    let dedup = &mut recent_creature_seqs[0];
                                                    if !dedup.contains(&raw_seq) {
                                                        if dedup.len() >= CREATURE_DEDUP_CAP {
                                                            dedup.pop_front();
                                                        }
                                                        dedup.push_back(raw_seq);
                                                        let _ =
                                                            in_creature_tx.try_send(packet.data);
                                                    }
                                                } else {
                                                    // Fire-and-forget State (2): deliver immediately
                                                    // without ACK or polluting the reliable dedup ring.
                                                    let _ = in_creature_tx.try_send(packet.data);
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            PACKET_TYPE_ROOM_SOCIAL => {
                                if len >= 156 {
                                    let packet: PacketRoomSocial =
                                        bytemuck::pod_read_unaligned(&recv_buf[..156]);
                                    if packet.is_valid() {
                                        let sender_id = packet.sender_id();
                                        let raw_seq = packet.raw_seq();
                                        let own_id = if mode == NetworkMode::Host {
                                            0
                                        } else {
                                            assigned_id & 0x07
                                        };
                                        let action = packet.data.action;

                                        if mode == NetworkMode::Host {
                                            // Host accepts ONLY client-originated ChatMessage (1),
                                            // ProfileAnnounce (2), and PlayerStateChunk (6).
                                            // Client-spoofed Kick/RoomClosing/TimeOfDayModeSync are dropped.
                                            let authorized = sender_id != 0
                                                && matches!(
                                                    action,
                                                    SOCIAL_ACTION_CHAT_MESSAGE
                                                        | SOCIAL_ACTION_PROFILE_ANNOUNCE
                                                        | SOCIAL_ACTION_PLAYER_STATE_CHUNK
                                                );
                                            if authorized {
                                                touch_peer_by_id(
                                                    &mut connected_peers,
                                                    sender_id,
                                                    now,
                                                );
                                                if room_code.is_some()
                                                    && Some(src) != relay_target
                                                    && (1..=7).contains(&sender_id)
                                                {
                                                    register_peer_with_id(
                                                        &mut connected_peers,
                                                        sender_id,
                                                        src,
                                                        now,
                                                    );
                                                    mark_direct_rx(&mut connected_peers, src, now);
                                                } else {
                                                    get_or_register_client(
                                                        &mut connected_peers,
                                                        src,
                                                        &socket,
                                                        relay_target,
                                                    );
                                                }
                                                active_remotes.insert(sender_id, now);

                                                let ack = PacketAck::from_parts(
                                                    false,
                                                    0,
                                                    sender_id,
                                                    raw_seq,
                                                );
                                                let _ = socket.send_to(bytemuck::bytes_of(&ack), src);

                                                let sender_idx =
                                                    (sender_id as usize).min(MAX_PLAYERS - 1);
                                                let dedup = &mut recent_social_seqs[sender_idx];
                                                if !dedup.contains(&raw_seq) {
                                                    if dedup.len() >= SOCIAL_DEDUP_CAP {
                                                        dedup.pop_front();
                                                    }
                                                    dedup.push_back(raw_seq);
                                                    let mut ev = packet.data;
                                                    ev.sender_id = sender_id;
                                                    if action == SOCIAL_ACTION_CHAT_MESSAGE {
                                                        ev.flags &= !SOCIAL_FLAG_IS_SYSTEM_MESSAGE;
                                                    } else if action
                                                        == SOCIAL_ACTION_PLAYER_STATE_CHUNK
                                                    {
                                                        ev.target_id = 0;
                                                    }
                                                    let _ = in_social_tx.try_send(ev);
                                                }
                                            }
                                        } else {
                                            // Client accepts ONLY Host-originated (sender_id == 0)
                                            // packets addressed to this Client or broadcast (255/0).
                                            let addressed_to_me = match action {
                                                SOCIAL_ACTION_PLAYER_STATE_CHUNK => {
                                                    packet.data.target_id == own_id
                                                }
                                                SOCIAL_ACTION_KICK_PLAYER => {
                                                    packet.data.target_id == own_id
                                                        || packet.data.target_id == 255
                                                }
                                                SOCIAL_ACTION_CHAT_MESSAGE
                                                | SOCIAL_ACTION_PROFILE_ANNOUNCE
                                                | SOCIAL_ACTION_ROOM_CLOSING
                                                | SOCIAL_ACTION_TIME_OF_DAY_MODE_SYNC => {
                                                    packet.data.target_id == 255
                                                        || packet.data.target_id == 0
                                                        || packet.data.target_id == own_id
                                                }
                                                _ => false,
                                            };

                                            if sender_id == 0 && addressed_to_me {
                                                let ack = PacketAck::from_parts(
                                                    false,
                                                    own_id,
                                                    0,
                                                    raw_seq,
                                                );
                                                let ack_dest = resolve_client_target(
                                                    direct_host_addr,
                                                    last_direct_host_rx,
                                                    relay_target,
                                                    remote_addr,
                                                    now,
                                                )
                                                .unwrap_or(src);
                                                let _ = socket
                                                    .send_to(bytemuck::bytes_of(&ack), ack_dest);

                                                let dedup = &mut recent_social_seqs[0];
                                                if !dedup.contains(&raw_seq) {
                                                    if dedup.len() >= SOCIAL_DEDUP_CAP {
                                                        dedup.pop_front();
                                                    }
                                                    dedup.push_back(raw_seq);
                                                    let _ = in_social_tx.try_send(packet.data);
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            PACKET_TYPE_WORLD_EVENT => {
                                if len >= 36 {
                                    let packet: PacketWorldEvent =
                                        bytemuck::pod_read_unaligned(&recv_buf[..36]);
                                    if packet.is_valid() {
                                        let sender_id = packet.sender_id();
                                        let raw_seq = packet.raw_seq();
                                        let own_id = if mode == NetworkMode::Host {
                                            0
                                        } else {
                                            assigned_id & 0x07
                                        };
                                        let is_self_echo = (mode == NetworkMode::Client
                                            && room_code.is_some()
                                            && has_assigned_room_id
                                            && sender_id == own_id)
                                            || (mode == NetworkMode::Host && sender_id == 0);

                                        // Authoritative security checks:
                                        // - ExplosionFx (1): Host -> Clients only (sender_id == 0).
                                        // - ExplosionRequest (5): Client -> Host only (sender_id != 0).
                                        // - FireIgnite (4): Client -> Host request (sender_id != 0) or Host -> Clients FX (sender_id == 0).
                                        let is_unauthorized_event =
                                            (packet.event.event_type == WORLD_EVENT_EXPLOSION_FX
                                                && (mode == NetworkMode::Host || sender_id != 0))
                                            || (packet.event.event_type == WORLD_EVENT_EXPLOSION_REQUEST
                                                && (mode == NetworkMode::Client || sender_id == 0))
                                            || (packet.event.event_type == WORLD_EVENT_FIRE_IGNITE
                                                && mode == NetworkMode::Client
                                                && sender_id != 0);

                                        if !is_self_echo && !is_unauthorized_event {
                                            let sender_idx =
                                                (sender_id as usize).min(MAX_PLAYERS - 1);
                                            let dedup = &mut recent_world_event_seqs[sender_idx];
                                            if !dedup.contains(&raw_seq) {
                                                if dedup.len() >= 64 {
                                                    dedup.pop_front();
                                                }
                                                dedup.push_back(raw_seq);
                                                let _ = in_world_event_tx.try_send(packet.event);

                                                if mode == NetworkMode::Host {
                                                    touch_peer_by_id(
                                                        &mut connected_peers,
                                                        sender_id,
                                                        now,
                                                    );
                                                    if room_code.is_some()
                                                        && Some(src) != relay_target
                                                        && (1..=7).contains(&sender_id)
                                                    {
                                                        register_peer_with_id(
                                                            &mut connected_peers,
                                                            sender_id,
                                                            src,
                                                            now,
                                                        );
                                                        mark_direct_rx(
                                                            &mut connected_peers,
                                                            src,
                                                            now,
                                                        );
                                                    } else {
                                                        get_or_register_client(
                                                            &mut connected_peers,
                                                            src,
                                                            &socket,
                                                            relay_target,
                                                        );
                                                    }
                                                    if sender_id > 0 {
                                                        active_remotes.insert(sender_id, now);
                                                    }

                                                    // ExplosionRequest and Client FireIgnite are Host-only authoritative
                                                    // requests: never forward them raw to other clients.
                                                    let should_forward = packet.event.event_type
                                                        != WORLD_EVENT_EXPLOSION_REQUEST
                                                        && packet.event.event_type
                                                            != WORLD_EVENT_FIRE_IGNITE;
                                                    if should_forward {
                                                        let exclude_peer_id = if sender_id > 0 {
                                                            Some(sender_id)
                                                        } else {
                                                            None
                                                        };
                                                        let targets = resolve_room_targets(
                                                            &connected_peers,
                                                            &active_remotes,
                                                            relay_target,
                                                            now,
                                                            exclude_peer_id,
                                                            Some(src),
                                                            Some(src) != relay_target,
                                                        );
                                                        send_to_room_targets(
                                                            &socket,
                                                            &recv_buf[..36],
                                                            &targets,
                                                        );
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            PACKET_TYPE_ACK => {
                                if len >= 8 {
                                    let ack: PacketAck = bytemuck::pod_read_unaligned(&recv_buf[..8]);
                                    let (is_subchunk, ack_sender_id, origin_sender_id, raw_seq) =
                                        ack.unpack();
                                    let own_id = if mode == NetworkMode::Host {
                                        0
                                    } else {
                                        assigned_id & 0x07
                                    };

                                    let effective_sender = if mode == NetworkMode::Host
                                        && ack_sender_id == 0
                                        && connected_peers.len() == 1
                                        && src == connected_peers[0].addr
                                    {
                                        connected_peers[0].player_id
                                    } else {
                                        ack_sender_id
                                    };
                                    if mode == NetworkMode::Host {
                                        touch_peer_by_id(&mut connected_peers, effective_sender, now);
                                    }

                                    // Only clear entries originated by this endpoint (prevents cross-client false ACKs).
                                    if origin_sender_id == own_id {
                                        let bit = 1u8 << (effective_sender & 0x07);
                                        let allow_direct_fallback_bit0 = mode == NetworkMode::Host
                                            && room_code.is_none()
                                            && connected_peers.len() <= 1
                                            && (Some(src) == remote_addr
                                                || (connected_peers.len() == 1
                                                    && src == connected_peers[0].addr));

                                        if is_subchunk {
                                            let mut cleared = false;
                                            for pending in in_flight_subchunks.iter_mut() {
                                                if pending.seq_id == raw_seq {
                                                    if (pending.pending_peer_mask & bit) != 0 {
                                                        pending.pending_peer_mask &= !bit;
                                                        cleared = true;
                                                        break;
                                                    } else if allow_direct_fallback_bit0
                                                        && (pending.pending_peer_mask & (1u8 << 0))
                                                            != 0
                                                        && (ack_sender_id == 0
                                                            || ack_sender_id == 1)
                                                    {
                                                        pending.pending_peer_mask &= !(1u8 << 0);
                                                        cleared = true;
                                                        break;
                                                    }
                                                }
                                            }
                                            if cleared {
                                                in_flight_subchunks
                                                    .retain(|p| p.pending_peer_mask != 0);
                                            }
                                        } else {
                                            let mut cleared = false;
                                            for pending in pending_acks.iter_mut() {
                                                if pending.raw_seq == raw_seq
                                                    && pending.packet.player_id()
                                                        == origin_sender_id
                                                {
                                                    if (pending.pending_peer_mask & bit) != 0 {
                                                        pending.pending_peer_mask &= !bit;
                                                        cleared = true;
                                                        break;
                                                    } else if allow_direct_fallback_bit0
                                                        && (pending.pending_peer_mask & (1u8 << 0))
                                                            != 0
                                                        && (ack_sender_id == 0
                                                            || ack_sender_id == 1)
                                                    {
                                                        pending.pending_peer_mask &= !(1u8 << 0);
                                                        cleared = true;
                                                        break;
                                                    }
                                                }
                                            }
                                            if cleared {
                                                pending_acks
                                                    .retain(|p| p.pending_peer_mask != 0);
                                            } else {
                                                let mut pickable_cleared = false;
                                                for pending in pending_pickable_acks.iter_mut() {
                                                    if pending.raw_seq == raw_seq
                                                        && pending.packet.sender_id()
                                                            == origin_sender_id
                                                    {
                                                        if (pending.pending_peer_mask & bit) != 0 {
                                                            pending.pending_peer_mask &= !bit;
                                                            pickable_cleared = true;
                                                            break;
                                                        } else if allow_direct_fallback_bit0
                                                            && (pending.pending_peer_mask
                                                                & (1u8 << 0))
                                                                != 0
                                                            && (ack_sender_id == 0
                                                                || ack_sender_id == 1)
                                                        {
                                                            pending.pending_peer_mask &= !(1u8 << 0);
                                                            pickable_cleared = true;
                                                            break;
                                                        }
                                                    }
                                                }
                                                if pickable_cleared {
                                                    pending_pickable_acks
                                                        .retain(|p| p.pending_peer_mask != 0);
                                                } else {
                                                    let mut container_cleared = false;
                                                    for pending in pending_container_acks.iter_mut() {
                                                        if pending.raw_seq == raw_seq
                                                            && pending.packet.sender_id()
                                                                == origin_sender_id
                                                        {
                                                            if (pending.pending_peer_mask & bit) != 0 {
                                                                pending.pending_peer_mask &= !bit;
                                                                container_cleared = true;
                                                                break;
                                                            } else if allow_direct_fallback_bit0
                                                                && (pending.pending_peer_mask
                                                                    & (1u8 << 0))
                                                                    != 0
                                                                && (ack_sender_id == 0
                                                                    || ack_sender_id == 1)
                                                            {
                                                                pending.pending_peer_mask &=
                                                                    !(1u8 << 0);
                                                                container_cleared = true;
                                                                break;
                                                            }
                                                        }
                                                    }
                                                    if container_cleared {
                                                        pending_container_acks
                                                            .retain(|p| p.pending_peer_mask != 0);
                                                    } else {
                                                        let mut proj_cleared = false;
                                                        for pending in
                                                            pending_projectile_acks.iter_mut()
                                                        {
                                                            if pending.raw_seq == raw_seq
                                                                && pending.packet.sender_id()
                                                                    == origin_sender_id
                                                            {
                                                                if (pending.pending_peer_mask & bit)
                                                                    != 0
                                                                {
                                                                    pending.pending_peer_mask &=
                                                                        !bit;
                                                                    proj_cleared = true;
                                                                    break;
                                                                } else if allow_direct_fallback_bit0
                                                                    && (pending.pending_peer_mask
                                                                        & (1u8 << 0))
                                                                        != 0
                                                                    && (ack_sender_id == 0
                                                                        || ack_sender_id == 1)
                                                                {
                                                                    pending.pending_peer_mask &=
                                                                        !(1u8 << 0);
                                                                    proj_cleared = true;
                                                                    break;
                                                                }
                                                            }
                                                        }
                                                        if proj_cleared {
                                                            pending_projectile_acks.retain(|p| {
                                                                p.pending_peer_mask != 0
                                                            });
                                                        } else {
                                                            let mut combat_cleared = false;
                                                            for pending in
                                                                pending_combat_acks.iter_mut()
                                                            {
                                                                if pending.raw_seq == raw_seq
                                                                    && pending.packet.sender_id()
                                                                        == origin_sender_id
                                                                {
                                                                    if (pending.pending_peer_mask
                                                                        & bit)
                                                                        != 0
                                                                    {
                                                                        pending.pending_peer_mask &=
                                                                            !bit;
                                                                        combat_cleared = true;
                                                                        break;
                                                                    } else if allow_direct_fallback_bit0
                                                                        && (pending
                                                                            .pending_peer_mask
                                                                            & (1u8 << 0))
                                                                            != 0
                                                                        && (ack_sender_id == 0
                                                                            || ack_sender_id == 1)
                                                                    {
                                                                        pending.pending_peer_mask &=
                                                                            !(1u8 << 0);
                                                                        combat_cleared = true;
                                                                        break;
                                                                    }
                                                                }
                                                            }
                                                            if combat_cleared {
                                                                pending_combat_acks.retain(|p| {
                                                                    p.pending_peer_mask != 0
                                                                });
                                                            } else {
                                                                let mut creature_cleared = false;
                                                                for pending in
                                                                    pending_creature_acks.iter_mut()
                                                                {
                                                                    if pending.raw_seq == raw_seq
                                                                        && pending
                                                                            .packet
                                                                            .sender_id()
                                                                            == origin_sender_id
                                                                    {
                                                                        if (pending
                                                                            .pending_peer_mask
                                                                            & bit)
                                                                            != 0
                                                                        {
                                                                            pending
                                                                                .pending_peer_mask &=
                                                                                !bit;
                                                                            creature_cleared = true;
                                                                            break;
                                                                        } else if allow_direct_fallback_bit0
                                                                            && (pending
                                                                                .pending_peer_mask
                                                                                & (1u8 << 0))
                                                                                != 0
                                                                            && (ack_sender_id == 0
                                                                                || ack_sender_id
                                                                                    == 1)
                                                                        {
                                                                            pending
                                                                                .pending_peer_mask &=
                                                                                !(1u8 << 0);
                                                                            creature_cleared = true;
                                                                            break;
                                                                        }
                                                                    }
                                                                }
                                                                if creature_cleared {
                                                                    pending_creature_acks.retain(
                                                                        |p| {
                                                                            p.pending_peer_mask != 0
                                                                        },
                                                                    );
                                                                } else {
                                                                    let mut social_cleared = false;
                                                                    for pending in
                                                                        pending_social_acks.iter_mut()
                                                                    {
                                                                        if pending.raw_seq == raw_seq
                                                                            && pending
                                                                                .packet
                                                                                .sender_id()
                                                                                == origin_sender_id
                                                                        {
                                                                            if (pending
                                                                                .pending_peer_mask
                                                                                & bit)
                                                                                != 0
                                                                            {
                                                                                pending
                                                                                    .pending_peer_mask &=
                                                                                    !bit;
                                                                                social_cleared =
                                                                                    true;
                                                                                break;
                                                                            } else if allow_direct_fallback_bit0
                                                                                && (pending
                                                                                    .pending_peer_mask
                                                                                    & (1u8 << 0))
                                                                                    != 0
                                                                                && (ack_sender_id
                                                                                    == 0
                                                                                    || ack_sender_id
                                                                                        == 1)
                                                                            {
                                                                                pending
                                                                                    .pending_peer_mask &=
                                                                                    !(1u8 << 0);
                                                                                social_cleared =
                                                                                    true;
                                                                                break;
                                                                            }
                                                                        }
                                                                    }
                                                                    if social_cleared {
                                                                        pending_social_acks.retain(
                                                                            |p| {
                                                                                p.pending_peer_mask
                                                                                    != 0
                                                                            },
                                                                        );
                                                                    }
                                                                }
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            PACKET_TYPE_SUBCHUNK_SYNC => {
                                if let Some(pkt) = PacketSubChunkSync::decode_wire(&recv_buf[..len]) {
                                    let target_peer = pkt.header.target_peer_id();
                                    let is_for_me = !(mode == NetworkMode::Client
                                        && assigned_id > 0
                                        && target_peer != 0
                                        && target_peer != assigned_id);
                                    if is_for_me {
                                        let raw_seq = pkt.header.seq_id & SEQ_MASK_25;
                                        let own_id = if mode == NetworkMode::Host {
                                            0
                                        } else {
                                            assigned_id & 0x07
                                        };
                                        let ack = PacketAck::from_parts(true, own_id, 0, raw_seq);
                                        let ack_dest = if mode == NetworkMode::Client {
                                            resolve_client_target(
                                                direct_host_addr,
                                                last_direct_host_rx,
                                                relay_target,
                                                remote_addr,
                                                now,
                                            )
                                            .unwrap_or(src)
                                        } else {
                                            src
                                        };
                                        let _ = socket.send_to(bytemuck::bytes_of(&ack), ack_dest);

                                        let dedup = &mut recent_subchunk_seqs[0];
                                        if !dedup.contains(&raw_seq) {
                                            if dedup.len() >= SUBCHUNK_DEDUP_CAP {
                                                dedup.pop_front();
                                            }
                                            dedup.push_back(raw_seq);

                                            if let Ok(cells) = crate::voxel_db::decode_subchunk_packet(
                                                pkt.header.chunk_x,
                                                pkt.header.chunk_z,
                                                pkt.header.sub_y,
                                                pkt.header.base_encoding_mode(),
                                                &pkt.payload,
                                            ) {
                                                for cell in cells {
                                                    let _ = in_voxel_deltas_tx.send(cell);
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            PACKET_TYPE_CHUNK_FRAGMENT => {
                                if len >= 1042 {
                                    let frag: PacketChunkFragment =
                                        bytemuck::pod_read_unaligned(&recv_buf[..1042]);
                                    if let Some(chunk) = chunk_assembler.feed_fragment(&frag) {
                                        let _ = in_chunk_tx.try_send(chunk);
                                    }

                                    if mode == NetworkMode::Host {
                                        let targets = resolve_room_targets(
                                            &connected_peers,
                                            &active_remotes,
                                            relay_target,
                                            now,
                                            None,
                                            Some(src),
                                            Some(src) != relay_target,
                                        );
                                        send_to_room_targets(&socket, &recv_buf[..1042], &targets);
                                    }
                                }
                            }
                            PACKET_TYPE_HEARTBEAT => {
                                if mode == NetworkMode::Host {
                                    let raw_hb_id = if len >= 5 { recv_buf[4] } else { 0 };
                                    let hb_id = if room_code.is_none() {
                                        direct_src_peer_id.unwrap_or(raw_hb_id)
                                    } else {
                                        raw_hb_id
                                    };
                                    touch_peer_by_id(&mut connected_peers, hb_id, now);
                                    if (1..=7).contains(&hb_id) {
                                        active_remotes.insert(hb_id, now);
                                    }
                                    if room_code.is_some()
                                        && Some(src) != relay_target
                                        && (1..=7).contains(&hb_id)
                                    {
                                        if register_peer_with_id(
                                            &mut connected_peers,
                                            hb_id,
                                            src,
                                            now,
                                        ) {
                                            clear_peer_dedup_seqs(
                                                hb_id,
                                                &mut recent_block_seqs,
                                                &mut recent_pickup_seqs,
                                                &mut recent_pickable_seqs,
                                                &mut recent_container_seqs,
                                                &mut recent_projectile_seqs,
                                                &mut recent_combat_seqs,
                                                &mut recent_creature_seqs,
                                                &mut recent_social_seqs,
                                                &mut recent_world_event_seqs,
                                                &mut recent_subchunk_seqs,
                                            );
                                        }
                                        mark_direct_rx(&mut connected_peers, src, now);
                                    } else {
                                        get_or_register_client(
                                            &mut connected_peers,
                                            src,
                                            &socket,
                                            relay_target,
                                        );
                                    }
                                } else if mode == NetworkMode::Client {
                                    last_host_packet = Some(now);
                                    active_remotes.insert(0, now);
                                    if len >= 5 && recv_buf[4] > 0 {
                                        // Id 0 always belongs to the Host; adopting it would make this
                                        // client filter its own packets and the Host's as duplicates.
                                        assigned_id = recv_buf[4];
                                        assigned_id_stat.store(assigned_id, Ordering::Relaxed);
                                        has_assigned_room_id = true;
                                    }
                                }
                            }
                            PACKET_TYPE_WORLD_HANDSHAKE => {
                                if len >= 96 {
                                    let packet: PacketWorldHandshake =
                                        bytemuck::pod_read_unaligned(&recv_buf[..96]);
                                    let incoming_seed = packet.handshake.seed_int;
                                    let incoming_elapsed = (packet.handshake.total_elapsed_whole as f64)
                                        + (packet.handshake.total_elapsed_remainder as f64);
                                    let incoming_tod_offset = packet.handshake.time_of_day_offset;

                                    let should_drop = if mode == NetworkMode::Client {
                                        if let Some((prev_seed, prev_elapsed, prev_tod_offset)) =
                                            last_accepted_handshake
                                        {
                                            if incoming_seed == prev_seed {
                                                // TotalElapsedGameTime is strictly monotonic within a world:
                                                // unconditionally reject any backward elapsed timestamp (no 30s backdoor).
                                                let is_stale_backward =
                                                    incoming_elapsed + 0.001 < prev_elapsed;
                                                let direct_alive = matches!(
                                                    last_direct_host_rx,
                                                    Some(t) if now.duration_since(t) <= DIRECT_P2P_TTL
                                                );
                                                let is_redundant_relay_echo = Some(src)
                                                    == relay_target
                                                    && direct_alive
                                                    && incoming_elapsed <= prev_elapsed + 0.05
                                                    && (incoming_tod_offset - prev_tod_offset).abs()
                                                        < 1e-6;
                                                is_stale_backward || is_redundant_relay_echo
                                            } else {
                                                false
                                            }
                                        } else {
                                            false
                                        }
                                    } else {
                                        false
                                    };

                                    if !should_drop {
                                        if mode == NetworkMode::Client {
                                            last_accepted_handshake = Some((
                                                incoming_seed,
                                                incoming_elapsed,
                                                incoming_tod_offset,
                                            ));
                                        }
                                        if let Ok(mut slot) = incoming_world_info.lock() {
                                            *slot = Some(packet.handshake);
                                        }
                                    }

                                    if mode == NetworkMode::Host {
                                        let targets = resolve_room_targets(
                                            &connected_peers,
                                            &active_remotes,
                                            relay_target,
                                            now,
                                            None,
                                            Some(src),
                                            Some(src) != relay_target,
                                        );
                                        send_to_room_targets(&socket, &recv_buf[..96], &targets);
                                    }
                                }
                            }
                            _ => {}
                        }
                    }

                    if mode == NetworkMode::Client {
                        last_host_packet = Some(now);
                    }
                }
                Err(ref e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                    break;
                }
                Err(e) => {
                    if now.duration_since(last_socket_err_report) >= Duration::from_secs(1) {
                        crate::set_last_error(format!("UDP recv_from error: {}", e));
                        last_socket_err_report = now;
                    }
                    break;
                }
            }
        }

        // Retain active remotes that sent a packet within ACTIVE_REMOTE_TTL.
        // Clear per-sender dedup queues for any expired peer so a reconnecting Client reusing
        // the same player_id never has its new edits/events dropped as stale duplicates.
        active_remotes.retain(|&peer_id, time| {
            let alive = now.duration_since(*time) <= ACTIVE_REMOTE_TTL;
            if !alive && (1..=7).contains(&peer_id) {
                clear_peer_dedup_seqs(
                    peer_id,
                    &mut recent_block_seqs,
                    &mut recent_pickup_seqs,
                    &mut recent_pickable_seqs,
                    &mut recent_container_seqs,
                    &mut recent_projectile_seqs,
                    &mut recent_combat_seqs,
                    &mut recent_creature_seqs,
                    &mut recent_social_seqs,
                    &mut recent_world_event_seqs,
                    &mut recent_subchunk_seqs,
                );
            }
            alive
        });

        // Prune dead peers from connected_peers (> 10s), clear their pending ACK bits, and
        // wipe their per-sender dedup queues.
        if mode == NetworkMode::Host && !connected_peers.is_empty() {
            let mut expired_mask: u8 = 0;
            connected_peers.retain(|peer| {
                let alive = now.duration_since(peer.last_seen) <= CONNECTED_PEER_TTL;
                if !alive && (1..=7).contains(&peer.player_id) {
                    expired_mask |= 1u8 << peer.player_id;
                    clear_peer_dedup_seqs(
                        peer.player_id,
                        &mut recent_block_seqs,
                        &mut recent_pickup_seqs,
                        &mut recent_pickable_seqs,
                        &mut recent_container_seqs,
                        &mut recent_projectile_seqs,
                        &mut recent_combat_seqs,
                        &mut recent_creature_seqs,
                        &mut recent_social_seqs,
                        &mut recent_world_event_seqs,
                        &mut recent_subchunk_seqs,
                    );
                }
                alive
            });
            if expired_mask != 0 {
                for pending in pending_acks.iter_mut() {
                    pending.pending_peer_mask &= !expired_mask;
                }
                pending_acks.retain(|p| p.pending_peer_mask != 0);
                for pending in pending_pickable_acks.iter_mut() {
                    pending.pending_peer_mask &= !expired_mask;
                }
                pending_pickable_acks.retain(|p| p.pending_peer_mask != 0);
                for pending in pending_container_acks.iter_mut() {
                    pending.pending_peer_mask &= !expired_mask;
                }
                pending_container_acks.retain(|p| p.pending_peer_mask != 0);
                for pending in pending_projectile_acks.iter_mut() {
                    pending.pending_peer_mask &= !expired_mask;
                }
                pending_projectile_acks.retain(|p| p.pending_peer_mask != 0);
                for pending in pending_combat_acks.iter_mut() {
                    pending.pending_peer_mask &= !expired_mask;
                }
                pending_combat_acks.retain(|p| p.pending_peer_mask != 0);
                for pending in pending_creature_acks.iter_mut() {
                    pending.pending_peer_mask &= !expired_mask;
                }
                pending_creature_acks.retain(|p| p.pending_peer_mask != 0);
                for pending in pending_social_acks.iter_mut() {
                    pending.pending_peer_mask &= !expired_mask;
                }
                pending_social_acks.retain(|p| p.pending_peer_mask != 0);
                for pending in in_flight_subchunks.iter_mut() {
                    pending.pending_peer_mask &= !expired_mask;
                }
                in_flight_subchunks.retain(|p| p.pending_peer_mask != 0);
            }
        }

        // Update telemetry stats
        let active_peers = if mode == NetworkMode::Host {
            connected_peers.len().max(active_remotes.len()) as u32
        } else if let Some(last) = last_host_packet {
            if now.duration_since(last) <= CLIENT_HOST_ALIVE_TTL {
                1
            } else {
                active_remotes.len() as u32
            }
        } else {
            active_remotes.len() as u32
        };
        peers_stat.store(active_peers, Ordering::Relaxed);

        if !had_activity {
            thread::sleep(Duration::from_millis(1));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::net_protocol::{ACK_SEQ_MASK, MAX_SUBCHUNK_PAYLOAD_LEN, SUBCHUNK_ACK_FLAG};
    use crate::relay_hub::RelayHub;
    use crate::voxel_db::VoxelDbEngine;
    use bytemuck::Zeroable;
    use std::collections::HashSet;

    #[test]
    fn test_subchunk_seq_wrapping() {
        let mut seq = 0u32;
        assert_eq!(next_subchunk_seq(&mut seq), 1);
        assert_eq!(next_subchunk_seq(&mut seq), 2);

        seq = ACK_SEQ_MASK - 1;
        assert_eq!(next_subchunk_seq(&mut seq), ACK_SEQ_MASK);
        assert_eq!(next_subchunk_seq(&mut seq), 1);
        assert_eq!(seq & SUBCHUNK_ACK_FLAG, 0);
        assert_eq!(seq & !ACK_SEQ_MASK, 0);
    }

    #[test]
    fn test_resolve_subchunk_targets() {
        let now = Instant::now();
        let peer1: SocketAddr = "127.0.0.1:28911".parse().unwrap();
        let peer2: SocketAddr = "127.0.0.1:28912".parse().unwrap();
        let relay: SocketAddr = "127.0.0.1:28900".parse().unwrap();
        let active_remotes: HashMap<u8, Instant> = HashMap::new();

        // Both peers have active direct P2P within 3s
        let direct_peers = vec![
            ConnectedPeer {
                player_id: 1,
                addr: peer1,
                last_seen: now,
                last_direct_rx: Some(now),
            },
            ConnectedPeer {
                player_id: 2,
                addr: peer2,
                last_seen: now,
                last_direct_rx: Some(now),
            },
        ];

        // Specific peer with active direct P2P -> ONLY peer1, NO relay copy
        assert_eq!(
            resolve_subchunk_targets(1, &direct_peers, &active_remotes, Some(relay), false, now),
            ResolvedTargets {
                direct_targets: vec![peer1],
                relay_target: None,
            }
        );
        assert_eq!(
            resolve_subchunk_targets(1, &direct_peers, &active_remotes, Some(relay), true, now),
            ResolvedTargets {
                direct_targets: vec![peer1],
                relay_target: None,
            }
        );

        // Broadcast when all peers have active direct P2P -> direct to all, NO relay copy
        assert_eq!(
            resolve_subchunk_targets(0, &direct_peers, &active_remotes, Some(relay), true, now),
            ResolvedTargets {
                direct_targets: vec![peer1, peer2],
                relay_target: None,
            }
        );

        // Mixed peers: peer1 active P2P, peer2 missing or expired (> 3s) direct_rx
        let mixed_peers = vec![
            ConnectedPeer {
                player_id: 1,
                addr: peer1,
                last_seen: now,
                last_direct_rx: Some(now),
            },
            ConnectedPeer {
                player_id: 2,
                addr: peer2,
                last_seen: now,
                last_direct_rx: None,
            },
        ];
        // Specific peer 2 without direct P2P -> relay ONLY, never peer2 direct addr
        assert_eq!(
            resolve_subchunk_targets(2, &mixed_peers, &active_remotes, Some(relay), true, now),
            ResolvedTargets {
                direct_targets: Vec::new(),
                relay_target: Some(relay),
            }
        );
        // Broadcast with mixed peers -> direct to peer1 + single relay copy for peer2
        assert_eq!(
            resolve_subchunk_targets(0, &mixed_peers, &active_remotes, Some(relay), true, now),
            ResolvedTargets {
                direct_targets: vec![peer1],
                relay_target: Some(relay),
            }
        );

        // Expired direct P2P (> 3s) falls back to relay without direct send
        let expired_peers = vec![ConnectedPeer {
            player_id: 1,
            addr: peer1,
            last_seen: now,
            last_direct_rx: Some(now - Duration::from_secs(4)),
        }];
        assert_eq!(
            resolve_subchunk_targets(1, &expired_peers, &active_remotes, Some(relay), true, now),
            ResolvedTargets {
                direct_targets: Vec::new(),
                relay_target: Some(relay),
            }
        );

        // Unknown peer id in room -> single relay copy
        assert_eq!(
            resolve_subchunk_targets(5, &direct_peers, &active_remotes, Some(relay), true, now),
            ResolvedTargets {
                direct_targets: Vec::new(),
                relay_target: Some(relay),
            }
        );

        // No peers, no remote
        assert_eq!(
            resolve_subchunk_targets(0, &[], &active_remotes, None, false, now),
            ResolvedTargets {
                direct_targets: Vec::new(),
                relay_target: None,
            }
        );
    }

    #[test]
    fn test_sliding_window_subchunk_transport_over_relay() {
        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"SWIN09";

        let mut host = NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay_addr, room_code)
            .expect("host start_with_room failed");
        let mut client =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("client start_with_room failed");

        let wait_start = Instant::now();
        while wait_start.elapsed() < Duration::from_secs(2) {
            if host.get_stats().2 != 0 && client.get_stats().2 != 0 {
                break;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert_ne!(host.get_stats().2, 0, "Host must register with RelayHub");
        assert_ne!(client.get_stats().2, 0, "Client must register with RelayHub");

        let temp_dir = std::env::temp_dir().join(format!(
            "sc_net_worker_subchunk_{}_{}",
            std::process::id(),
            current_epoch_ms()
        ));
        let _ = std::fs::remove_dir_all(&temp_dir);
        std::fs::create_dir_all(&temp_dir).unwrap();

        let mut db = VoxelDbEngine::new();
        let loaded = db.init_store(&temp_dir).expect("init_store failed");
        assert_eq!(loaded, 0);

        // Record 12 cells in 12 distinct subchunks (> MAX_SUBCHUNK_IN_FLIGHT = 8)
        let mut expected: HashSet<(i32, i32, i32, i32)> = HashSet::new();
        for i in 0..12i32 {
            let x = i * 16 + (i % 5);
            let y = 10 + (i % 7) * 16;
            let z = -i * 16 + 3;
            let val = 100 + i;
            assert!(db.record_cell(x, y, z, val));
            expected.insert((x, y, z, val));
        }

        let packets = db.build_full_sync_packets(MAX_SUBCHUNK_PAYLOAD_LEN);
        assert!(
            packets.len() > MAX_SUBCHUNK_IN_FLIGHT,
            "Expected > 8 subchunk packets to exercise sliding window, got {}",
            packets.len()
        );
        let expected_pkt_count = packets.len();
        let queued = host.queue_subchunk_packets(1, packets);
        assert_eq!(queued, expected_pkt_count);

        let mut received: HashSet<(i32, i32, i32, i32)> = HashSet::new();
        let mut poll_buf = [BlockChangeFFI::zeroed(); 32];
        let deadline = Instant::now() + Duration::from_secs(3);
        while received.len() < expected.len() && Instant::now() < deadline {
            let n = client.poll_incoming_voxel_deltas(poll_buf.as_mut_ptr(), poll_buf.len());
            for cell in &poll_buf[..n] {
                received.insert((cell.x, cell.y, cell.z, cell.cell_value));
            }
            if received.len() < expected.len() {
                thread::sleep(Duration::from_millis(10));
            }
        }

        assert_eq!(received, expected, "All subchunk voxel deltas must arrive accurately");

        host.shutdown();
        client.shutdown();
        relay.shutdown();
        let _ = std::fs::remove_dir_all(&temp_dir);
    }

    #[test]
    fn test_multi_client_concurrent_seq_and_staggered_subchunk_acks_over_relay() {
        // Part 1: 1 Host + 3 NetworkRuntime Clients behind 1 RelayHub.
        // All 3 clients start at seq_block = 0 so their first block edits all carry raw_seq = 1.
        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"SW10MC";

        let mut host = NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay_addr, room_code)
            .expect("host start_with_room failed");
        let room_wait = Instant::now();
        while relay.get_active_room_count() == 0 && room_wait.elapsed() < Duration::from_secs(2) {
            thread::sleep(Duration::from_millis(5));
        }
        assert_eq!(relay.get_active_room_count(), 1, "Host room must register before clients join");
        let mut c1 =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("client1 start_with_room failed");
        let mut c2 =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("client2 start_with_room failed");
        let mut c3 =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("client3 start_with_room failed");

        let wait_start = Instant::now();
        while wait_start.elapsed() < Duration::from_secs(3) {
            let ids: HashSet<u8> = [
                c1.assigned_player_id(),
                c2.assigned_player_id(),
                c3.assigned_player_id(),
            ]
            .into_iter()
            .collect();
            if host.get_stats().2 != 0
                && c1.get_stats().2 != 0
                && c2.get_stats().2 != 0
                && c3.get_stats().2 != 0
                && host.get_stats().1 >= 3
                && ids.len() == 3
                && ids.iter().all(|id| (1..=7).contains(id))
            {
                break;
            }
            thread::sleep(Duration::from_millis(10));
        }

        assert!(host.get_stats().1 >= 3, "Host must see all 3 clients");
        let assigned_ids: HashSet<u8> = [
            c1.assigned_player_id(),
            c2.assigned_player_id(),
            c3.assigned_player_id(),
        ]
        .into_iter()
        .collect();
        assert_eq!(assigned_ids.len(), 3, "Clients must get 3 distinct IDs");

        let edit1 = BlockChangeFFI {
            x: 11,
            y: 64,
            z: -5,
            cell_value: 101,
        };
        let edit2 = BlockChangeFFI {
            x: 22,
            y: 65,
            z: -6,
            cell_value: 202,
        };
        let edit3 = BlockChangeFFI {
            x: 33,
            y: 66,
            z: -7,
            cell_value: 303,
        };

        assert!(c1.push_block_change(edit1));
        assert!(c2.push_block_change(edit2));
        assert!(c3.push_block_change(edit3));

        let key = |b: &BlockChangeFFI| (b.x, b.y, b.z, b.cell_value);
        let expected_all: HashSet<(i32, i32, i32, i32)> =
            [key(&edit1), key(&edit2), key(&edit3)].into_iter().collect();

        let mut host_edits: HashSet<(i32, i32, i32, i32)> = HashSet::new();
        let mut c1_edits: HashSet<(i32, i32, i32, i32)> = HashSet::new();
        let mut c2_edits: HashSet<(i32, i32, i32, i32)> = HashSet::new();
        let mut c3_edits: HashSet<(i32, i32, i32, i32)> = HashSet::new();
        let mut poll_buf = [BlockChangeFFI::zeroed(); 16];

        let deadline = Instant::now() + Duration::from_secs(3);
        while (host_edits.len() < 3
            || c1_edits.len() < 2
            || c2_edits.len() < 2
            || c3_edits.len() < 2)
            && Instant::now() < deadline
        {
            let n = host.poll_block_changes(poll_buf.as_mut_ptr(), poll_buf.len());
            for b in &poll_buf[..n] {
                host_edits.insert(key(b));
            }
            let n1 = c1.poll_block_changes(poll_buf.as_mut_ptr(), poll_buf.len());
            for b in &poll_buf[..n1] {
                c1_edits.insert(key(b));
            }
            let n2 = c2.poll_block_changes(poll_buf.as_mut_ptr(), poll_buf.len());
            for b in &poll_buf[..n2] {
                c2_edits.insert(key(b));
            }
            let n3 = c3.poll_block_changes(poll_buf.as_mut_ptr(), poll_buf.len());
            for b in &poll_buf[..n3] {
                c3_edits.insert(key(b));
            }
            thread::sleep(Duration::from_millis(10));
        }

        assert_eq!(
            host_edits, expected_all,
            "Host must receive all 3 concurrent seq=1 edits"
        );
        assert_eq!(
            c1_edits,
            [key(&edit2), key(&edit3)].into_iter().collect(),
            "Client 1 must receive Client 2 and 3 edits without self-echo"
        );
        assert_eq!(
            c2_edits,
            [key(&edit1), key(&edit3)].into_iter().collect(),
            "Client 2 must receive Client 1 and 3 edits without self-echo"
        );
        assert_eq!(
            c3_edits,
            [key(&edit1), key(&edit2)].into_iter().collect(),
            "Client 3 must receive Client 1 and 2 edits without self-echo"
        );

        let temp_dir = std::env::temp_dir().join(format!(
            "sc_net_worker_multi_{}_{}",
            std::process::id(),
            current_epoch_ms()
        ));
        let _ = std::fs::remove_dir_all(&temp_dir);
        std::fs::create_dir_all(&temp_dir).unwrap();

        let mut db = VoxelDbEngine::new();
        assert_eq!(db.init_store(&temp_dir).expect("init_store failed"), 0);
        let expected_voxel = BlockChangeFFI {
            x: 7,
            y: 42,
            z: -13,
            cell_value: 999,
        };
        assert!(db.record_cell(
            expected_voxel.x,
            expected_voxel.y,
            expected_voxel.z,
            expected_voxel.cell_value
        ));
        let packets = db.build_full_sync_packets(MAX_SUBCHUNK_PAYLOAD_LEN);
        assert_eq!(packets.len(), 1);
        assert_eq!(host.queue_subchunk_packets(0, packets.clone()), 1);

        let mut got_c1 = false;
        let mut got_c2 = false;
        let mut got_c3 = false;
        let sub_deadline = Instant::now() + Duration::from_secs(3);
        while !(got_c1 && got_c2 && got_c3) && Instant::now() < sub_deadline {
            let n1 = c1.poll_incoming_voxel_deltas(poll_buf.as_mut_ptr(), poll_buf.len());
            if poll_buf[..n1].contains(&expected_voxel) {
                got_c1 = true;
            }
            let n2 = c2.poll_incoming_voxel_deltas(poll_buf.as_mut_ptr(), poll_buf.len());
            if poll_buf[..n2].contains(&expected_voxel) {
                got_c2 = true;
            }
            let n3 = c3.poll_incoming_voxel_deltas(poll_buf.as_mut_ptr(), poll_buf.len());
            if poll_buf[..n3].contains(&expected_voxel) {
                got_c3 = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(
            got_c1 && got_c2 && got_c3,
            "All 3 clients must receive broadcast 0x0D voxel deltas"
        );

        host.shutdown();
        c1.shutdown();
        c2.shutdown();
        c3.shutdown();
        relay.shutdown();

        // Part 2: Strict Relay-only staggered ACK & zero-P2P verification (last_direct_rx == None).
        // 3 controlled client sockets register with RelayHub without punching Host directly.
        let mut relay2 = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay2_addr =
            SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay2.bind_port));
        let room_code2 = *b"SW10ST";

        let mut host2 =
            NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay2_addr, room_code2)
                .expect("host2 start_with_room failed");
        let reg_deadline = Instant::now() + Duration::from_secs(2);
        while host2.get_stats().2 == 0 && Instant::now() < reg_deadline {
            thread::sleep(Duration::from_millis(10));
        }
        assert_ne!(host2.get_stats().2, 0);

        let recv_peer_info = |sock: &UdpSocket| -> u8 {
            sock.set_read_timeout(Some(Duration::from_secs(2))).unwrap();
            let mut buf = [0u8; 1500];
            loop {
                let (n, src) = sock.recv_from(&mut buf).expect("expected PacketRoomPeerInfo");
                assert_eq!(src, relay2_addr, "must receive PeerInfo from RelayHub");
                if n >= 20 && buf[0] == 0x53 && buf[1] == 0x43 && buf[3] == PACKET_TYPE_ROOM_PEER_INFO {
                    let info: PacketRoomPeerInfo = bytemuck::pod_read_unaligned(&buf[..20]);
                    if info.assigned_client_id > 0 {
                        return info.assigned_client_id;
                    }
                }
            }
        };

        let sock1 = UdpSocket::bind("127.0.0.1:0").unwrap();
        let sock2 = UdpSocket::bind("127.0.0.1:0").unwrap();
        let sock3 = UdpSocket::bind("127.0.0.1:0").unwrap();
        let reg_pkt = PacketRoomRegister::new(2, 0, room_code2);
        sock1.send_to(bytemuck::bytes_of(&reg_pkt), relay2_addr).unwrap();
        let id1 = recv_peer_info(&sock1);
        sock2.send_to(bytemuck::bytes_of(&reg_pkt), relay2_addr).unwrap();
        let id2 = recv_peer_info(&sock2);
        sock3.send_to(bytemuck::bytes_of(&reg_pkt), relay2_addr).unwrap();
        let id3 = recv_peer_info(&sock3);
        assert_eq!([id1, id2, id3], [1, 2, 3]);

        let peers_deadline = Instant::now() + Duration::from_secs(2);
        while host2.get_stats().1 < 3 && Instant::now() < peers_deadline {
            thread::sleep(Duration::from_millis(10));
        }
        assert_eq!(host2.get_stats().1, 3, "Host must register all 3 relay peers");

        // All 3 relay-only clients simultaneously send seq=1 block changes
        for (cid, edit) in [(id1, edit1), (id2, edit2), (id3, edit3)] {
            let pkt = PacketBlockChange::with_sender(cid, 1, edit);
            let sock = match cid {
                1 => &sock1,
                2 => &sock2,
                _ => &sock3,
            };
            sock.send_to(bytemuck::bytes_of(&pkt), relay2_addr).unwrap();
        }
        let mut host2_edits: HashSet<(i32, i32, i32, i32)> = HashSet::new();
        let b_deadline = Instant::now() + Duration::from_secs(2);
        while host2_edits.len() < 3 && Instant::now() < b_deadline {
            let n = host2.poll_block_changes(poll_buf.as_mut_ptr(), poll_buf.len());
            for b in &poll_buf[..n] {
                host2_edits.insert(key(b));
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert_eq!(host2_edits, expected_all);

        let drain_socket = |sock: &UdpSocket| {
            sock.set_nonblocking(true).unwrap();
            let mut buf = [0u8; 1500];
            while sock.recv_from(&mut buf).is_ok() {}
            sock.set_nonblocking(false).unwrap();
        };
        thread::sleep(Duration::from_millis(30));
        drain_socket(&sock1);
        drain_socket(&sock2);
        drain_socket(&sock3);

        let recv_next_subchunk =
            |sock: &UdpSocket, timeout: Duration| -> Option<PacketSubChunkSync> {
                sock.set_read_timeout(Some(Duration::from_millis(50))).unwrap();
                let mut buf = [0u8; 1500];
                let end = Instant::now() + timeout;
                while Instant::now() < end {
                    match sock.recv_from(&mut buf) {
                        Ok((n, src)) => {
                            assert_eq!(
                                src, relay2_addr,
                                "Host must route exclusively via Relay when last_direct_rx is None"
                            );
                            if n >= 20 && buf[0] == 0x53 && buf[1] == 0x43 && buf[3] == PACKET_TYPE_SUBCHUNK_SYNC {
                                if let Some(pkt) = PacketSubChunkSync::decode_wire(&buf[..n]) {
                                    return Some(pkt);
                                }
                            }
                        }
                        Err(ref e)
                            if e.kind() == std::io::ErrorKind::WouldBlock
                                || e.kind() == std::io::ErrorKind::TimedOut => {}
                        Err(_) => break,
                    }
                }
                None
            };

        // Host broadcasts 1 subchunk packet (target_peer_id = 0)
        assert_eq!(host2.queue_subchunk_packets(0, packets), 1);

        let p1 = recv_next_subchunk(&sock1, Duration::from_secs(1))
            .expect("client 1 must receive initial 0x0D");
        let p2 = recv_next_subchunk(&sock2, Duration::from_secs(1))
            .expect("client 2 must receive initial 0x0D");
        let p3 = recv_next_subchunk(&sock3, Duration::from_secs(1))
            .expect("client 3 must receive initial 0x0D");
        assert_eq!(p1.header.target_peer_id(), 0);
        assert_eq!(p1.header.seq_id, p2.header.seq_id);
        assert_eq!(p2.header.seq_id, p3.header.seq_id);
        let seq_id = p1.header.seq_id & ACK_SEQ_MASK;

        // Client 1 ACKs immediately -> must NOT cancel retransmission for Clients 2 & 3
        let ack1 = PacketAck::from_parts(true, id1, 0, seq_id);
        sock1.send_to(bytemuck::bytes_of(&ack1), relay2_addr).unwrap();

        let r1_c2 = recv_next_subchunk(&sock2, Duration::from_millis(600))
            .expect("Host must retransmit 0x0D after only client 1 ACKed");
        let r1_c3 = recv_next_subchunk(&sock3, Duration::from_millis(600))
            .expect("Client 3 must receive retransmit #1");
        assert_eq!(r1_c2.header.seq_id & ACK_SEQ_MASK, seq_id);
        assert_eq!(r1_c3.header.seq_id & ACK_SEQ_MASK, seq_id);

        // Client 2 ACKs now -> must STILL retransmit for Client 3
        let ack2 = PacketAck::from_parts(true, id2, 0, seq_id);
        sock2.send_to(bytemuck::bytes_of(&ack2), relay2_addr).unwrap();

        let r2_c3 = recv_next_subchunk(&sock3, Duration::from_millis(600))
            .expect("Host must still retransmit 0x0D until client 3 ACKs");
        assert_eq!(r2_c3.header.seq_id & ACK_SEQ_MASK, seq_id);

        // Client 3 ACKs last -> Host must clear pending entry and stop retransmitting
        let ack3 = PacketAck::from_parts(true, id3, 0, seq_id);
        sock3.send_to(bytemuck::bytes_of(&ack3), relay2_addr).unwrap();

        thread::sleep(Duration::from_millis(40));
        drain_socket(&sock1);
        drain_socket(&sock2);
        drain_socket(&sock3);

        assert!(
            recv_next_subchunk(&sock3, Duration::from_millis(350)).is_none(),
            "Host must stop retransmitting 0x0D once all 3 clients ACKed"
        );

        host2.shutdown();
        relay2.shutdown();
        let _ = std::fs::remove_dir_all(&temp_dir);
    }

    #[test]
    fn test_interpolation_expiry_and_seq_reset_on_reconnect() {
        let mut interp = InterpolationEngine::new();
        let mut state = PlayerStateFFI::zeroed();
        state.player_id = 1;
        state.pos_x = -98.0;
        state.pos_y = 65.0;
        state.pos_z = -45.0;

        assert!(interp.feed_snapshot(5000, state));
        let mut out = [PlayerStateFFI::zeroed(); 4];
        assert_eq!(interp.sample_all(&mut out), 1);

        // Simulate > TRACKER_EXPIRE_TTL of silence -> sample_all must expire the tracker so C# despawns the puppet
        interp.trackers[1].as_mut().unwrap().last_packet_time =
            Instant::now() - (TRACKER_EXPIRE_TTL + Duration::from_secs(1));
        assert_eq!(interp.sample_all(&mut out), 0);
        assert!(!interp.trackers[1].as_ref().unwrap().active);

        // Reconnected client restarts at seq_player = 1 -> feed_snapshot must accept it immediately
        state.pos_x = -90.0;
        assert!(interp.feed_snapshot(1, state));
        assert_eq!(interp.sample_all(&mut out), 1);
        assert_eq!(out[0].player_id, 1);
        assert!((out[0].pos_x - (-90.0)).abs() < 0.01);
    }

    #[test]
    fn test_host_sends_nonzero_secret_and_client_relay_fallback_cgnat() {
        // Part 1: Verify Host NetworkRuntime sends a non-zero host_secret in PacketRoomRegister
        let mock_relay = UdpSocket::bind("127.0.0.1:0").unwrap();
        mock_relay
            .set_read_timeout(Some(Duration::from_secs(2)))
            .unwrap();
        let mock_relay_addr = mock_relay.local_addr().unwrap();

        let mut secret_host =
            NetworkRuntime::start_with_room(NetworkMode::Host, 0, mock_relay_addr, *b"SEC102")
                .expect("host start_with_room failed");
        let mut buf = [0u8; 1500];
        let (n, _) = mock_relay.recv_from(&mut buf).expect("expected PacketRoomRegister");
        assert_eq!(n, 16);
        let reg: PacketRoomRegister = bytemuck::pod_read_unaligned(&buf[..16]);
        let req_secret = ((reg.padding as u32) << 16) | (reg.reserved as u32);
        assert_ne!(
            req_secret, 0,
            "Host PacketRoomRegister must populate non-zero anti-hijacking host_secret"
        );
        secret_host.shutdown();

        // Part 2: Verify Client -> Host falls back to Relay when direct P2P never responds (CGNAT)
        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"CGNAT2";

        // Host registers with RelayHub on a controlled socket that NEVER replies directly to Client
        let host_sock = UdpSocket::bind("127.0.0.1:0").unwrap();
        host_sock
            .set_read_timeout(Some(Duration::from_secs(2)))
            .unwrap();
        let mut host_reg = PacketRoomRegister::new(1, 0, room_code);
        host_reg.reserved = 0xBEEF;
        host_reg.padding = 0xCAFE;
        host_sock
            .send_to(bytemuck::bytes_of(&host_reg), relay_addr)
            .unwrap();
        let (n, _) = host_sock.recv_from(&mut buf).unwrap();
        assert_eq!(n, 20);

        let mut client =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("client start_with_room failed");

        let wait_start = Instant::now();
        while client.get_stats().2 == 0 && wait_start.elapsed() < Duration::from_secs(2) {
            thread::sleep(Duration::from_millis(10));
        }
        assert_ne!(client.get_stats().2, 0, "Client must register with RelayHub");

        // Client sends a block change; since direct P2P never answered, it MUST arrive via relay_addr
        let edit = BlockChangeFFI {
            x: -98,
            y: 65,
            z: -45,
            cell_value: 18,
        };
        assert!(client.push_block_change(edit));

        let mut got_via_relay = false;
        let deadline = Instant::now() + Duration::from_secs(2);
        while Instant::now() < deadline {
            if let Ok((n, src)) = host_sock.recv_from(&mut buf) {
                if n >= 24
                    && buf[0] == 0x53
                    && buf[1] == 0x43
                    && buf[3] == PACKET_TYPE_BLOCK_CHANGE
                {
                    let pkt: PacketBlockChange = bytemuck::pod_read_unaligned(&buf[..24]);
                    if pkt.block_change == edit {
                        assert_eq!(
                            src, relay_addr,
                            "Client BlockChange must route via Relay when direct P2P has no rx"
                        );
                        got_via_relay = true;
                        // Host ACKs back via Relay with origin_sender_id = pkt.player_id()
                        let ack = PacketAck::from_parts(false, 0, pkt.player_id(), pkt.raw_seq());
                        host_sock
                            .send_to(bytemuck::bytes_of(&ack), relay_addr)
                            .unwrap();
                        break;
                    }
                }
            }
        }
        assert!(
            got_via_relay,
            "Host must receive Client BlockChange via Relay fallback under CGNAT"
        );

        client.shutdown();
        relay.shutdown();
    }

    #[test]
    fn test_world_handshake_latest_wins_and_rejects_stale_reorder() {
        let client = NetworkRuntime::start(NetworkMode::Client, 0, None)
            .expect("client start failed");
        // Bind a fake Host UDP socket and send directly to the client's socket via loopback
        let mut client_rt = client;
        client_rt.shutdown();

        let host_sock = UdpSocket::bind("127.0.0.1:0").unwrap();
        let host_addr = host_sock.local_addr().unwrap();
        let mut client_rt =
            NetworkRuntime::start(NetworkMode::Client, 0, Some(host_addr)).expect("client start");

        // Wait for Client to send an initial ping/heartbeat so host_sock learns client_addr
        host_sock
            .set_read_timeout(Some(Duration::from_secs(2)))
            .unwrap();
        let mut tmp_buf = [0u8; 64];
        let (_, client_addr) = host_sock.recv_from(&mut tmp_buf).expect("receive client probe");

        let make_hs = |elapsed_whole: f32, elapsed_rem: f32, tod_offset: f32| {
            let mut hs = WorldHandshakeFFI::new(42, elapsed_rem, 0, 0, 0.0, 64.0, 0.0, b"seed");
            hs.total_elapsed_whole = elapsed_whole;
            hs.time_of_day_offset = tod_offset;
            PacketWorldHandshake::new(hs)
        };

        // Burst 10 handshakes while C# is not polling -> latest-wins slot must keep #10 (elapsed=110.0)
        for i in 1..=10u32 {
            let pkt = make_hs(100.0 + i as f32, 0.25, 0.5);
            host_sock
                .send_to(bytemuck::bytes_of(&pkt), client_addr)
                .unwrap();
        }
        thread::sleep(Duration::from_millis(80));
        let polled = client_rt
            .poll_world_info()
            .expect("client must receive latest handshake");
        assert_eq!(polled.total_elapsed_whole, 110.0);
        assert_eq!(polled.time_of_day_offset, 0.5);
        assert!(
            client_rt.poll_world_info().is_none(),
            "latest-wins slot must not retain stale queued handshakes"
        );

        // Now send a delayed/reordered stale Relay packet (elapsed=108.0, night offset=0.0) -> MUST be rejected
        let stale_pkt = make_hs(108.0, 0.0, 0.0);
        host_sock
            .send_to(bytemuck::bytes_of(&stale_pkt), client_addr)
            .unwrap();
        thread::sleep(Duration::from_millis(60));
        assert!(
            client_rt.poll_world_info().is_none(),
            "stale reordered handshake must be dropped to prevent Night/Day oscillation"
        );

        // Sending a newer handshake (elapsed=111.0, offset=0.75) -> MUST be accepted
        let fresh_pkt = make_hs(111.0, 0.0, 0.75);
        host_sock
            .send_to(bytemuck::bytes_of(&fresh_pkt), client_addr)
            .unwrap();
        thread::sleep(Duration::from_millis(60));
        let fresh = client_rt
            .poll_world_info()
            .expect("newer handshake must be accepted");
        assert_eq!(fresh.total_elapsed_whole, 111.0);
        assert_eq!(fresh.time_of_day_offset, 0.75);

        client_rt.shutdown();
    }

    #[test]
    fn test_client_rejects_stale_handshake_beyond_30_seconds_same_seed() {
        let host_sock = UdpSocket::bind("127.0.0.1:0").unwrap();
        let host_addr = host_sock.local_addr().unwrap();
        let mut client_rt =
            NetworkRuntime::start(NetworkMode::Client, 0, Some(host_addr)).expect("client start");

        host_sock
            .set_read_timeout(Some(Duration::from_secs(2)))
            .unwrap();
        let mut tmp_buf = [0u8; 64];
        let (_, client_addr) = host_sock
            .recv_from(&mut tmp_buf)
            .expect("receive client probe");

        let make_hs = |seed: i32, elapsed_whole: f32, elapsed_rem: f32, tod_offset: f32| {
            let mut hs = WorldHandshakeFFI::new(seed, elapsed_rem, 0, 0, 0.0, 64.0, 0.0, b"");
            hs.total_elapsed_whole = elapsed_whole;
            hs.time_of_day_offset = tod_offset;
            PacketWorldHandshake::new(hs)
        };

        // 1. Live Host handshake at elapsed=6585.0s
        let live_pkt = make_hs(69453, 6585.0, 0.0, 16.887);
        host_sock
            .send_to(bytemuck::bytes_of(&live_pkt), client_addr)
            .unwrap();
        thread::sleep(Duration::from_millis(60));
        let accepted = client_rt
            .poll_world_info()
            .expect("initial live handshake must be accepted");
        assert_eq!(accepted.total_elapsed_whole, 6585.0);

        // 2. Stale Relay-style handshake 39.83s behind (> 30s!) with SAME seed -> MUST be rejected
        let stale_40s = make_hs(69453, 6545.0, 0.17, 16.15);
        host_sock
            .send_to(bytemuck::bytes_of(&stale_40s), client_addr)
            .unwrap();
        thread::sleep(Duration::from_millis(60));
        assert!(
            client_rt.poll_world_info().is_none(),
            "stale handshake > 30s behind with same seed must be unconditionally rejected"
        );

        // 3. Ancient stale handshake 6000s behind with SAME seed -> MUST still be rejected
        let stale_ancient = make_hs(69453, 585.0, 0.0, 0.0);
        host_sock
            .send_to(bytemuck::bytes_of(&stale_ancient), client_addr)
            .unwrap();
        thread::sleep(Duration::from_millis(60));
        assert!(
            client_rt.poll_world_info().is_none(),
            "ancient backward handshake with same seed must be rejected"
        );

        // 4. Subsequent newer handshake (elapsed=6586.0, new offset=17.13) -> MUST be accepted
        let newer_pkt = make_hs(69453, 6586.0, 0.0, 17.13);
        host_sock
            .send_to(bytemuck::bytes_of(&newer_pkt), client_addr)
            .unwrap();
        thread::sleep(Duration::from_millis(60));
        let newer = client_rt
            .poll_world_info()
            .expect("monotonic forward handshake must be accepted");
        assert_eq!(newer.total_elapsed_whole, 6586.0);
        assert_eq!(newer.time_of_day_offset, 17.13);

        // 5. Genuine new world (different seed_int) with smaller elapsed -> MUST be accepted
        let new_world_pkt = make_hs(99999, 12.0, 0.5, 0.0);
        host_sock
            .send_to(bytemuck::bytes_of(&new_world_pkt), client_addr)
            .unwrap();
        thread::sleep(Duration::from_millis(60));
        let new_world = client_rt
            .poll_world_info()
            .expect("handshake for a different seed_int must reset monotonic watermark");
        assert_eq!(new_world.seed_int, 99999);
        assert_eq!(new_world.total_elapsed_whole, 12.0);

        client_rt.shutdown();
    }

    #[test]
    fn test_host_refreshes_relay_handshake_while_direct_p2p_active() {
        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"P2PRLY";

        let mut host = NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay_addr, room_code)
            .expect("host start_with_room failed");

        let wait_start = Instant::now();
        while host.get_stats().2 == 0 && wait_start.elapsed() < Duration::from_secs(2) {
            thread::sleep(Duration::from_millis(10));
        }
        assert_ne!(host.get_stats().2, 0, "Host must register with RelayHub");

        let make_hs = |whole: f32, tod_offset: f32| {
            let mut hs = WorldHandshakeFFI::new(69453, 0.25, 0, 0, -76.0, 66.0, -31.0, b"");
            hs.total_elapsed_whole = whole;
            hs.time_of_day_offset = tod_offset;
            hs
        };

        // 1. Host publishes initial handshake (6500s, offset=16.0)
        assert!(host.set_host_world_info(make_hs(6500.0, 16.0)));
        thread::sleep(Duration::from_millis(50));

        // 2. Client 1 joins and establishes active direct P2P on loopback
        let mut c1 =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("c1 start_with_room failed");

        let mut c1_initial = None;
        let deadline = Instant::now() + Duration::from_secs(2);
        let mut dummy_remotes = [PlayerStateFFI::zeroed(); 4];
        while Instant::now() < deadline {
            let _ = host.sync_tick(PlayerStateFFI::zeroed(), dummy_remotes.as_mut_ptr(), 4);
            let _ = c1.sync_tick(
                PlayerStateFFI {
                    player_id: c1.assigned_player_id(),
                    ..PlayerStateFFI::zeroed()
                },
                dummy_remotes.as_mut_ptr(),
                4,
            );
            if c1_initial.is_none() {
                c1_initial = c1.poll_world_info();
            }
            if c1_initial.is_some() && host.get_stats().1 >= 1 && c1.get_stats().1 >= 1 {
                break;
            }
            thread::sleep(Duration::from_millis(15));
        }
        assert_eq!(
            c1_initial
                .expect("Client 1 must receive initial handshake")
                .total_elapsed_whole,
            6500.0
        );

        // 3. While Client 1 has active direct P2P, Host advances clock & TimeOfDayOffset (Creative jump)
        assert!(host.set_host_world_info(make_hs(7000.0, 16.25)));
        thread::sleep(Duration::from_millis(100));

        // 4. Late-joining Client 2 connects via Relay -> MUST receive fresh 7000.0 / 16.25 from Relay cache
        let mut c2 =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("c2 start_with_room failed");

        let mut c2_hs = None;
        let deadline2 = Instant::now() + Duration::from_secs(2);
        while Instant::now() < deadline2 {
            if let Some(hs) = c2.poll_world_info() {
                c2_hs = Some(hs);
                break;
            }
            thread::sleep(Duration::from_millis(15));
        }

        let c2_hs = c2_hs.expect("Client 2 must immediately receive refreshed handshake from Relay");
        assert_eq!(
            c2_hs.total_elapsed_whole, 7000.0,
            "Relay cache must be refreshed even while Client 1 uses direct P2P"
        );
        assert_eq!(c2_hs.time_of_day_offset, 16.25);

        c2.shutdown();
        c1.shutdown();
        host.shutdown();
        relay.shutdown();
    }

    #[test]
    fn test_world_event_host_explosion_delivery_and_per_sender_dedup() {
        use crate::ffi_types::{WORLD_EVENT_EAT_FOOD, WORLD_EVENT_EXPLOSION_FX};

        // Direct loopback controlled sender -> Client NetworkRuntime
        let host_sock = UdpSocket::bind("127.0.0.1:0").unwrap();
        let host_addr = host_sock.local_addr().unwrap();
        let mut client =
            NetworkRuntime::start(NetworkMode::Client, 0, Some(host_addr)).expect("client start");

        host_sock
            .set_read_timeout(Some(Duration::from_secs(2)))
            .unwrap();
        let mut tmp_buf = [0u8; 64];
        let (_, client_addr) = host_sock
            .recv_from(&mut tmp_buf)
            .expect("receive client probe");

        let explosion = WorldEventFFI {
            event_type: WORLD_EVENT_EXPLOSION_FX,
            player_id: 0,
            flags: 1,
            reserved: 0,
            x: 12.5,
            y: 64.0,
            z: -33.25,
            param_i32: 1,
            param_f32: 200.0,
            extra_u32: 7,
        };
        let pkt_host_seq1 = PacketWorldEvent::with_sender(0, 1, explosion);
        // Send duplicate seq=1 from sender 0 twice -> Client must deliver exactly once
        host_sock
            .send_to(bytemuck::bytes_of(&pkt_host_seq1), client_addr)
            .unwrap();
        host_sock
            .send_to(bytemuck::bytes_of(&pkt_host_seq1), client_addr)
            .unwrap();

        // Non-host ExplosionFx (sender 2) -> Client must drop as unauthorized
        let spoofed_exp = PacketWorldEvent::with_sender(2, 5, explosion);
        host_sock
            .send_to(bytemuck::bytes_of(&spoofed_exp), client_addr)
            .unwrap();

        // Different senders (2 and 3) both using raw_seq = 1 with EatFood -> BOTH accepted independently
        let eat_s2 = WorldEventFFI {
            event_type: WORLD_EVENT_EAT_FOOD,
            player_id: 2,
            flags: 0,
            reserved: 0,
            x: 1.0,
            y: 65.0,
            z: 2.0,
            param_i32: 169,
            param_f32: 1.0,
            extra_u32: 0,
        };
        let eat_s3 = WorldEventFFI {
            player_id: 3,
            param_i32: 170,
            ..eat_s2
        };
        let pkt_s2_seq1 = PacketWorldEvent::with_sender(2, 1, eat_s2);
        let pkt_s3_seq1 = PacketWorldEvent::with_sender(3, 1, eat_s3);
        host_sock
            .send_to(bytemuck::bytes_of(&pkt_s2_seq1), client_addr)
            .unwrap();
        host_sock
            .send_to(bytemuck::bytes_of(&pkt_s2_seq1), client_addr)
            .unwrap();
        host_sock
            .send_to(bytemuck::bytes_of(&pkt_s3_seq1), client_addr)
            .unwrap();

        let mut received = Vec::new();
        let mut poll_buf = [WorldEventFFI::zeroed(); 8];
        let deadline = Instant::now() + Duration::from_secs(2);
        while received.len() < 3 && Instant::now() < deadline {
            let n = client.poll_world_events(poll_buf.as_mut_ptr(), poll_buf.len());
            received.extend_from_slice(&poll_buf[..n]);
            thread::sleep(Duration::from_millis(10));
        }
        // Small grace period to make sure no duplicates or spoofed events sneak in
        thread::sleep(Duration::from_millis(60));
        let extra = client.poll_world_events(poll_buf.as_mut_ptr(), poll_buf.len());
        received.extend_from_slice(&poll_buf[..extra]);

        assert_eq!(
            received.len(),
            3,
            "Expected exactly 3 unique authorized events (Host ExplosionFx + sender 2 & 3 seq=1)"
        );
        assert_eq!(received[0], explosion);
        assert_eq!(received[1], eat_s2);
        assert_eq!(received[2], eat_s3);

        client.shutdown();
    }

    #[test]
    fn test_world_event_spoofed_client_explosion_rejected_and_client_events_forwarded() {
        use crate::ffi_types::{
            WORLD_EVENT_EAT_FOOD, WORLD_EVENT_EXPLOSION_FX, WORLD_EVENT_TOOL_USE,
        };

        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"WEVT11";

        let mut host = NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay_addr, room_code)
            .expect("host start_with_room failed");
        let room_wait = Instant::now();
        while relay.get_active_room_count() == 0 && room_wait.elapsed() < Duration::from_secs(2) {
            thread::sleep(Duration::from_millis(5));
        }
        assert_eq!(relay.get_active_room_count(), 1, "Host room must register before clients join");
        let mut c1 =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("c1 start_with_room failed");
        let mut c2 =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("c2 start_with_room failed");

        let wait_start = Instant::now();
        while wait_start.elapsed() < Duration::from_secs(3) {
            if host.get_stats().2 != 0
                && c1.get_stats().2 != 0
                && c2.get_stats().2 != 0
                && host.get_stats().1 >= 2
                && c1.assigned_player_id() != c2.assigned_player_id()
            {
                break;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(host.get_stats().1 >= 2, "Host must see both clients");

        // 1. Client 1 tries to push ExplosionFx -> dropped on Client egress; neither Host nor C2 sees it
        let client_explosion = WorldEventFFI {
            event_type: WORLD_EVENT_EXPLOSION_FX,
            player_id: c1.assigned_player_id(),
            flags: 1,
            reserved: 0,
            x: 5.0,
            y: 64.0,
            z: 5.0,
            param_i32: 1,
            param_f32: 500.0,
            extra_u32: 0,
        };
        assert!(c1.push_world_event(client_explosion));

        // 2. Also test raw spoofed ExplosionFx arriving directly at a Host NetworkRuntime (sender 1 and sender 0)
        let mut direct_host = NetworkRuntime::start(NetworkMode::Host, 0, None)
            .expect("direct host start failed");
        // Establish peer on direct_host by binding raw attacker socket & using a roomless Host
        // For direct Host ingress test, use a dedicated Host on a known ephemeral port via a second client
        let spoofer_sock = UdpSocket::bind("127.0.0.1:0").unwrap();
        let direct_host_port = {
            // Find an open port, drop listener, and bind Host to it
            let probe = UdpSocket::bind("127.0.0.1:0").unwrap();
            let port = probe.local_addr().unwrap().port();
            drop(probe);
            direct_host.shutdown();
            direct_host = NetworkRuntime::start(NetworkMode::Host, port, None)
                .expect("direct host bind failed");
            port
        };
        let direct_host_addr =
            SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, direct_host_port));
        let victim_sock = UdpSocket::bind("127.0.0.1:0").unwrap();
        victim_sock
            .set_read_timeout(Some(Duration::from_millis(100)))
            .unwrap();
        // Register victim_sock as a peer on direct_host via Heartbeat
        let hb = PacketHeartbeat::new(2);
        victim_sock
            .send_to(bytemuck::bytes_of(&hb), direct_host_addr)
            .unwrap();
        let mut drain_buf = [0u8; 64];
        let _ = victim_sock.recv_from(&mut drain_buf);

        let spoof_s1 = PacketWorldEvent::with_sender(1, 10, client_explosion);
        let spoof_s0 = PacketWorldEvent::with_sender(0, 11, client_explosion);
        spoofer_sock
            .send_to(bytemuck::bytes_of(&spoof_s1), direct_host_addr)
            .unwrap();
        spoofer_sock
            .send_to(bytemuck::bytes_of(&spoof_s0), direct_host_addr)
            .unwrap();

        thread::sleep(Duration::from_millis(80));
        let mut poll_buf = [WorldEventFFI::zeroed(); 8];
        assert_eq!(
            direct_host.poll_world_events(poll_buf.as_mut_ptr(), poll_buf.len()),
            0,
            "Host must reject spoofed client ExplosionFx (both sender_id=1 and sender_id=0)"
        );
        // Ensure direct_host did not forward spoofed ExplosionFx to victim_sock
        let mut saw_forwarded_explosion = false;
        let check_end = Instant::now() + Duration::from_millis(120);
        while Instant::now() < check_end {
            match victim_sock.recv_from(&mut drain_buf) {
                Ok((n, _)) if n >= 36 && drain_buf[3] == PACKET_TYPE_WORLD_EVENT => {
                    saw_forwarded_explosion = true;
                }
                _ => break,
            }
        }
        assert!(
            !saw_forwarded_explosion,
            "Host must NOT forward spoofed ExplosionFx to other clients"
        );
        direct_host.shutdown();

        // 3. Client 1 sends legitimate EatFood & ToolUse -> delivered to Host AND forwarded to C2 (never echoed to C1)
        let eat_evt = WorldEventFFI {
            event_type: WORLD_EVENT_EAT_FOOD,
            player_id: c1.assigned_player_id(),
            flags: 0,
            reserved: 0,
            x: 10.0,
            y: 66.0,
            z: -4.0,
            param_i32: 169,
            param_f32: 1.0,
            extra_u32: 0,
        };
        let tool_evt = WorldEventFFI {
            event_type: WORLD_EVENT_TOOL_USE,
            player_id: c1.assigned_player_id(),
            flags: 2,
            reserved: 0,
            x: 11.0,
            y: 66.0,
            z: -3.0,
            param_i32: 38,
            param_f32: 0.75,
            extra_u32: 1,
        };
        assert!(c1.push_world_event(eat_evt));
        assert!(c1.push_world_event(tool_evt));

        let mut host_events = Vec::new();
        let mut c2_events = Vec::new();
        let mut c1_events = Vec::new();
        let deadline = Instant::now() + Duration::from_secs(3);
        while (host_events.len() < 2 || c2_events.len() < 2) && Instant::now() < deadline {
            let nh = host.poll_world_events(poll_buf.as_mut_ptr(), poll_buf.len());
            host_events.extend_from_slice(&poll_buf[..nh]);
            let n2 = c2.poll_world_events(poll_buf.as_mut_ptr(), poll_buf.len());
            c2_events.extend_from_slice(&poll_buf[..n2]);
            let n1 = c1.poll_world_events(poll_buf.as_mut_ptr(), poll_buf.len());
            c1_events.extend_from_slice(&poll_buf[..n1]);
            thread::sleep(Duration::from_millis(10));
        }

        assert_eq!(host_events.len(), 2, "Host must receive EatFood and ToolUse (never ExplosionFx)");
        assert!(host_events.contains(&eat_evt));
        assert!(host_events.contains(&tool_evt));

        assert_eq!(c2_events.len(), 2, "Client 2 must receive forwarded EatFood and ToolUse");
        assert!(c2_events.contains(&eat_evt));
        assert!(c2_events.contains(&tool_evt));

        assert!(
            c1_events.is_empty(),
            "Client 1 must not receive self-echoed world events"
        );

        // 4. Legitimate Host ExplosionFx -> delivered to BOTH C1 and C2
        let host_explosion = WorldEventFFI {
            event_type: WORLD_EVENT_EXPLOSION_FX,
            player_id: 0,
            flags: 1,
            reserved: 0,
            x: -20.0,
            y: 64.0,
            z: 15.0,
            param_i32: 1,
            param_f32: 240.0,
            extra_u32: 0,
        };
        assert!(host.push_world_event(host_explosion));

        let mut c1_got_exp = false;
        let mut c2_got_exp = false;
        let exp_deadline = Instant::now() + Duration::from_secs(2);
        while !(c1_got_exp && c2_got_exp) && Instant::now() < exp_deadline {
            let n1 = c1.poll_world_events(poll_buf.as_mut_ptr(), poll_buf.len());
            if poll_buf[..n1].contains(&host_explosion) {
                c1_got_exp = true;
            }
            let n2 = c2.poll_world_events(poll_buf.as_mut_ptr(), poll_buf.len());
            if poll_buf[..n2].contains(&host_explosion) {
                c2_got_exp = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(c1_got_exp && c2_got_exp, "Both clients must receive authoritative Host ExplosionFx");

        c2.shutdown();
        c1.shutdown();
        host.shutdown();
        relay.shutdown();
    }

    #[test]
    fn test_world_event_client_explosion_request_and_fire_ignite_host_authority() {
        use crate::ffi_types::{
            WORLD_EVENT_EXPLOSION_FX, WORLD_EVENT_EXPLOSION_REQUEST, WORLD_EVENT_FIRE_IGNITE,
        };

        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"WREQ11";

        let mut host = NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay_addr, room_code)
            .expect("host start_with_room failed");
        let room_wait = Instant::now();
        while relay.get_active_room_count() == 0 && room_wait.elapsed() < Duration::from_secs(2) {
            thread::sleep(Duration::from_millis(5));
        }
        assert_eq!(relay.get_active_room_count(), 1);

        let mut c1 =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("c1 start_with_room failed");
        let mut c2 =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("c2 start_with_room failed");

        let wait_start = Instant::now();
        while wait_start.elapsed() < Duration::from_secs(3) {
            if host.get_stats().2 != 0
                && c1.get_stats().2 != 0
                && c2.get_stats().2 != 0
                && host.get_stats().1 >= 2
                && c1.assigned_player_id() != c2.assigned_player_id()
            {
                break;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(host.get_stats().1 >= 2, "Host must see both clients");

        // 1. Client 1 pushes ExplosionRequest (5) + FireIgnite (4) + blocked ExplosionFx (1)
        let req_exp = WorldEventFFI {
            event_type: WORLD_EVENT_EXPLOSION_REQUEST,
            player_id: c1.assigned_player_id(),
            flags: 1,
            reserved: 0,
            x: 12.5,
            y: 65.5,
            z: -8.5,
            param_i32: 0,
            param_f32: 180.0,
            extra_u32: 0,
        };
        let req_fire = WorldEventFFI {
            event_type: WORLD_EVENT_FIRE_IGNITE,
            player_id: c1.assigned_player_id(),
            flags: 1,
            reserved: 0,
            x: 14.5,
            y: 66.5,
            z: -9.5,
            param_i32: 104,
            param_f32: 1.0,
            extra_u32: 0,
        };
        let blocked_fx = WorldEventFFI {
            event_type: WORLD_EVENT_EXPLOSION_FX,
            player_id: c1.assigned_player_id(),
            flags: 0,
            reserved: 0,
            x: 12.5,
            y: 65.5,
            z: -8.5,
            param_i32: 50000,
            param_f32: 180.0,
            extra_u32: 0,
        };

        assert!(c1.push_world_event(req_exp));
        assert!(c1.push_world_event(req_fire));
        assert!(c1.push_world_event(blocked_fx));

        let mut poll_buf = [WorldEventFFI::zeroed(); 8];
        let mut host_events = Vec::new();
        let mut c2_events = Vec::new();
        let deadline = Instant::now() + Duration::from_secs(2);
        while host_events.len() < 2 && Instant::now() < deadline {
            let nh = host.poll_world_events(poll_buf.as_mut_ptr(), poll_buf.len());
            host_events.extend_from_slice(&poll_buf[..nh]);
            let n2 = c2.poll_world_events(poll_buf.as_mut_ptr(), poll_buf.len());
            c2_events.extend_from_slice(&poll_buf[..n2]);
            thread::sleep(Duration::from_millis(10));
        }
        // Drain briefly to prove C2 never receives ExplosionRequest, Client FireIgnite, or spoofed ExplosionFx
        thread::sleep(Duration::from_millis(80));
        let n2 = c2.poll_world_events(poll_buf.as_mut_ptr(), poll_buf.len());
        c2_events.extend_from_slice(&poll_buf[..n2]);

        assert_eq!(host_events.len(), 2, "Host must receive ExplosionRequest and FireIgnite only");
        assert!(host_events.contains(&req_exp));
        assert!(host_events.contains(&req_fire));
        assert!(
            c2_events.is_empty(),
            "Client 2 must NEVER receive Client 1's ExplosionRequest, FireIgnite, or blocked ExplosionFx"
        );

        // 2. Host emits authoritative FireIgnite (4) -> BOTH C1 and C2 receive it
        let host_fire = WorldEventFFI {
            event_type: WORLD_EVENT_FIRE_IGNITE,
            player_id: 0,
            flags: 0,
            reserved: 0,
            x: 14.5,
            y: 67.5,
            z: -9.5,
            param_i32: 104,
            param_f32: 1.0,
            extra_u32: 0,
        };
        assert!(host.push_world_event(host_fire));

        let mut c1_got_fire = false;
        let mut c2_got_fire = false;
        let fire_deadline = Instant::now() + Duration::from_secs(2);
        while !(c1_got_fire && c2_got_fire) && Instant::now() < fire_deadline {
            let n1 = c1.poll_world_events(poll_buf.as_mut_ptr(), poll_buf.len());
            if poll_buf[..n1].contains(&host_fire) {
                c1_got_fire = true;
            }
            let n2 = c2.poll_world_events(poll_buf.as_mut_ptr(), poll_buf.len());
            if poll_buf[..n2].contains(&host_fire) {
                c2_got_fire = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(c1_got_fire && c2_got_fire, "Both clients must receive authoritative Host FireIgnite");

        c2.shutdown();
        c1.shutdown();
        host.shutdown();
        relay.shutdown();
    }

    #[test]
    fn test_world_event_0x0e_dispatched_before_0x02_block_burst() {
        use crate::ffi_types::{BlockChangeFFI, WORLD_EVENT_EXPLOSION_FX};
        use crate::net_protocol::{PACKET_TYPE_BLOCK_CHANGE, PACKET_TYPE_WORLD_EVENT};

        // Start a direct P2P Host on a free loopback port and attach a raw UDP observer
        // acting as Client 1 so we observe the exact wire transmission order of 0x0E vs 0x02.
        let host_port = {
            let probe = UdpSocket::bind("127.0.0.1:0").expect("probe bind failed");
            probe.local_addr().expect("probe local_addr failed").port()
        };
        let observer = UdpSocket::bind("127.0.0.1:0").expect("observer bind failed");
        observer
            .set_read_timeout(Some(Duration::from_millis(250)))
            .expect("set_read_timeout failed");
        let observer_addr = observer.local_addr().expect("observer local_addr failed");

        let mut host = NetworkRuntime::start(NetworkMode::Host, host_port, Some(observer_addr))
            .expect("host start failed");
        let host_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, host_port));

        let hb = PacketHeartbeat::new(1);
        observer
            .send_to(bytemuck::bytes_of(&hb), host_addr)
            .expect("heartbeat send failed");

        // Wait for Host to register the observer peer and reply with its handshake heartbeat,
        // then let the worker settle into its idle sleep so all queued pushes land in one tick.
        let mut buf = [0u8; 256];
        let reg_deadline = Instant::now() + Duration::from_secs(2);
        while host.get_stats().1 == 0 && Instant::now() < reg_deadline {
            let _ = observer.recv_from(&mut buf);
            thread::sleep(Duration::from_millis(5));
        }
        assert!(host.get_stats().1 >= 1, "Host must register observer peer");
        thread::sleep(Duration::from_millis(15));
        // Drain any initial handshake/ping datagrams.
        observer
            .set_nonblocking(true)
            .expect("set_nonblocking failed");
        while observer.recv_from(&mut buf).is_ok() {}
        observer
            .set_nonblocking(false)
            .expect("restore blocking failed");
        observer
            .set_read_timeout(Some(Duration::from_millis(500)))
            .expect("set_read_timeout failed");

        // Enqueue a 64-block crater burst (0x02) BEFORE pushing ExplosionFx (0x0E), mirroring
        // Survivalcraft's SimulateExplosion -> PostprocessExplosions call order.
        const BURST_LEN: usize = 64;
        for i in 0..BURST_LEN {
            assert!(host.push_block_change(BlockChangeFFI {
                x: -80 + (i as i32 % 8),
                y: 65,
                z: -20 + (i as i32 / 8),
                cell_value: 0,
            }));
        }
        let exp_fx = WorldEventFFI {
            event_type: WORLD_EVENT_EXPLOSION_FX,
            player_id: 0,
            flags: 0,
            reserved: 0,
            x: -76.5,
            y: 65.5,
            z: -16.5,
            param_i32: 40000,
            param_f32: 120.0,
            extra_u32: 0,
        };
        assert!(host.push_world_event(exp_fx));

        // Capture arriving 0x0E and 0x02 wire packet types in arrival order.
        let mut observed_types = Vec::with_capacity(BURST_LEN + 1);
        let mut saw_0x0e_index: Option<usize> = None;
        let mut block_count = 0usize;
        let recv_deadline = Instant::now() + Duration::from_secs(2);
        while (saw_0x0e_index.is_none() || block_count < BURST_LEN) && Instant::now() < recv_deadline
        {
            match observer.recv_from(&mut buf) {
                Ok((len, _)) if len >= 4 && buf[0] == 0x53 && buf[1] == 0x43 && buf[2] == 1 => {
                    match buf[3] {
                        PACKET_TYPE_WORLD_EVENT => {
                            if saw_0x0e_index.is_none() {
                                saw_0x0e_index = Some(observed_types.len());
                            }
                            observed_types.push(PACKET_TYPE_WORLD_EVENT);
                        }
                        PACKET_TYPE_BLOCK_CHANGE => {
                            block_count += 1;
                            observed_types.push(PACKET_TYPE_BLOCK_CHANGE);
                        }
                        _ => {}
                    }
                }
                _ => {}
            }
        }

        assert_eq!(block_count, BURST_LEN, "All 64 0x02 crater blocks must arrive");
        let idx = saw_0x0e_index.expect("0x0E ExplosionFx must arrive on the wire");
        assert!(
            idx < BURST_LEN,
            "0x0E ExplosionFx must be dispatched ahead of the 0x02 burst tail (observed index={idx}/{BURST_LEN})"
        );

        host.shutdown();
    }

    #[test]
    fn test_item_drop_0x0b_authority_unicast_and_routing_over_relay() {
        use crate::ffi_types::{
            PickableEventFFI, PICKABLE_ACTION_DESPAWN, PICKABLE_ACTION_DROP_REQUEST,
            PICKABLE_ACTION_PICKUP_GRANT, PICKABLE_ACTION_PICKUP_REQUEST, PICKABLE_ACTION_SPAWN,
            PICKABLE_FLAG_IS_SNAPSHOT, PICKABLE_FLAG_PLAY_PICKUP_SOUND,
        };

        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"PK0B99";

        let mut host = NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay_addr, room_code)
            .expect("host start failed");
        let mut c1 =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("client 1 start failed");
        let mut c2 =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("client 2 start failed");

        let mut out_players = [PlayerStateFFI::zeroed(); 8];
        let deadline = Instant::now() + Duration::from_secs(3);
        while Instant::now() < deadline {
            host.sync_tick(
                PlayerStateFFI {
                    player_id: 0,
                    ..PlayerStateFFI::zeroed()
                },
                out_players.as_mut_ptr(),
                8,
            );
            c1.sync_tick(
                PlayerStateFFI {
                    player_id: c1.assigned_player_id(),
                    ..PlayerStateFFI::zeroed()
                },
                out_players.as_mut_ptr(),
                8,
            );
            c2.sync_tick(
                PlayerStateFFI {
                    player_id: c2.assigned_player_id(),
                    ..PlayerStateFFI::zeroed()
                },
                out_players.as_mut_ptr(),
                8,
            );
            if host.get_stats().1 >= 2
                && c1.assigned_player_id() != c2.assigned_player_id()
                && c1.assigned_player_id() > 0
                && c2.assigned_player_id() > 0
            {
                break;
            }
            thread::sleep(Duration::from_millis(15));
        }
        let id1 = c1.assigned_player_id();
        let id2 = c2.assigned_player_id();
        assert!(id1 > 0 && id2 > 0 && id1 != id2);
        assert!(host.get_stats().1 >= 2);

        let mut poll_buf = [PickableEventFFI::zeroed(); 16];

        // 1. Host broadcast Spawn (1) -> BOTH C1 and C2 receive it
        let spawn = PickableEventFFI {
            action: PICKABLE_ACTION_SPAWN,
            player_id: 0,
            flags: 0,
            reserved: 0,
            net_id: 42,
            item_value: 21,
            item_count: 8,
            x: 10.5,
            y: 65.0,
            z: -3.5,
            vx: 0.0,
            vy: 0.2,
            vz: 0.0,
        };
        assert!(host.push_pickable_event(spawn));

        let (mut c1_got, mut c2_got) = (false, false);
        let d = Instant::now() + Duration::from_secs(2);
        while !(c1_got && c2_got) && Instant::now() < d {
            let n1 = c1.poll_pickable_events(poll_buf.as_mut_ptr(), poll_buf.len());
            if poll_buf[..n1].contains(&spawn) {
                c1_got = true;
            }
            let n2 = c2.poll_pickable_events(poll_buf.as_mut_ptr(), poll_buf.len());
            if poll_buf[..n2].contains(&spawn) {
                c2_got = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(c1_got && c2_got, "Both clients must receive Host Spawn (1)");

        // 2. Host unicast snapshot Spawn (1, is_snapshot, player_id=id2) -> ONLY C2
        let snap = PickableEventFFI {
            action: PICKABLE_ACTION_SPAWN,
            player_id: id2,
            flags: PICKABLE_FLAG_IS_SNAPSHOT,
            net_id: 43,
            ..spawn
        };
        assert!(host.push_pickable_event(snap));
        let mut c2_got_snap = false;
        let d = Instant::now() + Duration::from_secs(2);
        while !c2_got_snap && Instant::now() < d {
            let n2 = c2.poll_pickable_events(poll_buf.as_mut_ptr(), poll_buf.len());
            if poll_buf[..n2].contains(&snap) {
                c2_got_snap = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(c2_got_snap, "Target client 2 must receive unicast snapshot Spawn");
        thread::sleep(Duration::from_millis(60));
        let n1 = c1.poll_pickable_events(poll_buf.as_mut_ptr(), poll_buf.len());
        assert!(
            !poll_buf[..n1].contains(&snap),
            "Client 1 must NOT receive Client 2 unicast snapshot Spawn"
        );

        // 3. Client 1 DropRequest (3) and PickupRequest (4) -> Host ONLY, NEVER C2
        let drop_req = PickableEventFFI {
            action: PICKABLE_ACTION_DROP_REQUEST,
            player_id: id1,
            flags: 0,
            reserved: 0,
            net_id: 0,
            item_value: 4,
            item_count: 3,
            x: 11.0,
            y: 65.5,
            z: -4.0,
            vx: 2.0,
            vy: 1.5,
            vz: 0.0,
        };
        let pickup_req = PickableEventFFI {
            action: PICKABLE_ACTION_PICKUP_REQUEST,
            player_id: id1,
            flags: 0,
            reserved: 0,
            net_id: 42,
            item_value: 21,
            item_count: 8,
            x: 10.5,
            y: 65.0,
            z: -3.5,
            vx: 0.0,
            vy: 0.0,
            vz: 0.0,
        };
        assert!(c1.push_pickable_event(drop_req));
        assert!(c1.push_pickable_event(pickup_req));

        let (mut got_drop, mut got_pick) = (false, false);
        let d = Instant::now() + Duration::from_secs(2);
        while !(got_drop && got_pick) && Instant::now() < d {
            let nh = host.poll_pickable_events(poll_buf.as_mut_ptr(), poll_buf.len());
            if poll_buf[..nh].contains(&drop_req) {
                got_drop = true;
            }
            if poll_buf[..nh].contains(&pickup_req) {
                got_pick = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(
            got_drop && got_pick,
            "Host must receive Client 1 DropRequest and PickupRequest"
        );
        thread::sleep(Duration::from_millis(60));
        let n2 = c2.poll_pickable_events(poll_buf.as_mut_ptr(), poll_buf.len());
        assert_eq!(n2, 0, "Client 2 must NEVER receive Client 1 Drop/PickupRequest");

        // 4. Host PickupGrant (5) -> unicast ONLY to C1, NEVER C2
        let grant = PickableEventFFI {
            action: PICKABLE_ACTION_PICKUP_GRANT,
            player_id: id1,
            flags: PICKABLE_FLAG_PLAY_PICKUP_SOUND,
            reserved: 0,
            net_id: 42,
            item_value: 21,
            item_count: 8,
            x: 10.5,
            y: 65.0,
            z: -3.5,
            vx: 0.0,
            vy: 0.0,
            vz: 0.0,
        };
        assert!(host.push_pickable_event(grant));
        let mut c1_got_grant = false;
        let d = Instant::now() + Duration::from_secs(2);
        while !c1_got_grant && Instant::now() < d {
            let n1 = c1.poll_pickable_events(poll_buf.as_mut_ptr(), poll_buf.len());
            if poll_buf[..n1].contains(&grant) {
                c1_got_grant = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(c1_got_grant, "Client 1 must receive its unicast PickupGrant");
        thread::sleep(Duration::from_millis(60));
        let n2 = c2.poll_pickable_events(poll_buf.as_mut_ptr(), poll_buf.len());
        assert!(
            !poll_buf[..n2].contains(&grant),
            "Client 2 must NEVER receive Client 1 PickupGrant"
        );

        // 5. Spoofed Spawn / Despawn / PickupGrant pushed on Client 1 -> silently blocked
        for spoof_action in [
            PICKABLE_ACTION_SPAWN,
            PICKABLE_ACTION_DESPAWN,
            PICKABLE_ACTION_PICKUP_GRANT,
        ] {
            let _ = c1.push_pickable_event(PickableEventFFI {
                action: spoof_action,
                player_id: id2,
                net_id: 999,
                ..spawn
            });
        }
        thread::sleep(Duration::from_millis(100));
        assert_eq!(
            host.poll_pickable_events(poll_buf.as_mut_ptr(), poll_buf.len()),
            0,
            "Host must not receive client-spoofed Spawn/Despawn/PickupGrant"
        );
        assert_eq!(
            c2.poll_pickable_events(poll_buf.as_mut_ptr(), poll_buf.len()),
            0,
            "Client 2 must not receive client-spoofed Spawn/Despawn/PickupGrant"
        );

        c2.shutdown();
        c1.shutdown();
        host.shutdown();
        relay.shutdown();
    }

    #[test]
    fn test_item_drop_0x0b_reliable_ack_retransmission_and_per_sender_dedup() {
        use crate::ffi_types::{
            PickableEventFFI, PICKABLE_ACTION_PICKUP_REQUEST, PICKABLE_ACTION_SPAWN,
        };
        use crate::net_protocol::{PacketAck, PacketItemDrop, PACKET_TYPE_ACK, PACKET_TYPE_ITEM_DROP};

        let host_port = {
            let probe = UdpSocket::bind("127.0.0.1:0").expect("probe bind failed");
            probe.local_addr().unwrap().port()
        };
        let observer = UdpSocket::bind("127.0.0.1:0").expect("observer bind failed");
        observer
            .set_read_timeout(Some(Duration::from_millis(400)))
            .unwrap();
        let observer_addr = observer.local_addr().unwrap();

        let mut host = NetworkRuntime::start(NetworkMode::Host, host_port, Some(observer_addr))
            .expect("host start failed");
        let host_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, host_port));

        // Register observer as direct peer 1 via Heartbeat
        let hb = PacketHeartbeat::new(1);
        observer.send_to(bytemuck::bytes_of(&hb), host_addr).unwrap();
        let mut buf = [0u8; 256];
        let reg_deadline = Instant::now() + Duration::from_secs(2);
        while host.get_stats().1 == 0 && Instant::now() < reg_deadline {
            let _ = observer.recv_from(&mut buf);
            thread::sleep(Duration::from_millis(5));
        }
        assert!(host.get_stats().1 >= 1);

        // Drain initial datagrams
        observer.set_nonblocking(true).unwrap();
        while observer.recv_from(&mut buf).is_ok() {}
        observer.set_nonblocking(false).unwrap();
        observer
            .set_read_timeout(Some(Duration::from_millis(500)))
            .unwrap();

        // 1. Push a Host Spawn (1) and withhold ACK -> Host must retransmit it after ~150ms
        let spawn = PickableEventFFI {
            action: PICKABLE_ACTION_SPAWN,
            player_id: 0,
            flags: 0,
            reserved: 0,
            net_id: 77,
            item_value: 21,
            item_count: 1,
            x: 1.0,
            y: 64.0,
            z: 2.0,
            vx: 0.0,
            vy: 0.2,
            vz: 0.0,
        };
        assert!(host.push_pickable_event(spawn));

        let mut seen_spawn_count = 0usize;
        let mut spawn_raw_seq = 0u32;
        let retx_deadline = Instant::now() + Duration::from_secs(2);
        while seen_spawn_count < 2 && Instant::now() < retx_deadline {
            if let Ok((len, _)) = observer.recv_from(&mut buf) {
                if len >= 48 && buf[3] == PACKET_TYPE_ITEM_DROP {
                    let pkt: PacketItemDrop = bytemuck::pod_read_unaligned(&buf[..48]);
                    assert_eq!(pkt.event, spawn);
                    assert_eq!(pkt.sender_id(), 0);
                    spawn_raw_seq = pkt.raw_seq();
                    seen_spawn_count += 1;
                }
            }
        }
        assert!(
            seen_spawn_count >= 2,
            "Host must retransmit un-ACKed 0x0B packet (observed {seen_spawn_count})"
        );

        // Send 0x04 ACK from peer 1 for Host's raw_seq -> retransmission must stop
        let ack = PacketAck::from_parts(false, 1, 0, spawn_raw_seq);
        observer
            .send_to(bytemuck::bytes_of(&ack), host_addr)
            .unwrap();
        thread::sleep(Duration::from_millis(30));
        observer.set_nonblocking(true).unwrap();
        while observer.recv_from(&mut buf).is_ok() {}
        observer.set_nonblocking(false).unwrap();
        observer
            .set_read_timeout(Some(Duration::from_millis(260)))
            .unwrap();

        let silence_deadline = Instant::now() + Duration::from_millis(260);
        while Instant::now() < silence_deadline {
            if let Ok((len, _)) = observer.recv_from(&mut buf) {
                if len >= 48 && buf[3] == PACKET_TYPE_ITEM_DROP {
                    panic!("Host kept retransmitting 0x0B after receiving 0x04 ACK");
                }
            }
        }

        // 2. Per-sender deduplication (senders 1..=7) + Host ACK reply for incoming 0x0B PickupRequest
        let mut poll_buf = [PickableEventFFI::zeroed(); 16];
        for sender_id in 1u8..=7 {
            let req_evt = PickableEventFFI {
                action: PICKABLE_ACTION_PICKUP_REQUEST,
                player_id: sender_id,
                flags: 0,
                reserved: 0,
                net_id: 500 + sender_id as u32,
                item_value: 21,
                item_count: 1,
                x: 0.0,
                y: 64.0,
                z: 0.0,
                vx: 0.0,
                vy: 0.0,
                vz: 0.0,
            };
            // Deliberately reuse identical raw_seq = 999 across all 7 senders AND send each twice!
            let pkt = PacketItemDrop::with_sender(sender_id, 999, req_evt);
            let bytes = bytemuck::bytes_of(&pkt);
            observer.send_to(bytes, host_addr).unwrap();
            observer.send_to(bytes, host_addr).unwrap();

            // Expect Host 0x04 ACK with origin_sender_id == sender_id and raw_seq == 999
            let mut got_ack = false;
            let ack_deadline = Instant::now() + Duration::from_secs(1);
            while !got_ack && Instant::now() < ack_deadline {
                if let Ok((len, _)) = observer.recv_from(&mut buf) {
                    if len >= 8 && buf[3] == PACKET_TYPE_ACK {
                        let a: PacketAck = bytemuck::pod_read_unaligned(&buf[..8]);
                        if a.unpack() == (false, 0, sender_id, 999) {
                            got_ack = true;
                        }
                    }
                }
            }
            assert!(got_ack, "Host must send 0x04 ACK for sender {sender_id}'s 0x0B");
        }

        // Wait briefly and verify Host delivered exactly 7 events (1 per sender, duplicates suppressed)
        let mut received = Vec::new();
        let collect_deadline = Instant::now() + Duration::from_millis(500);
        while received.len() < 7 && Instant::now() < collect_deadline {
            let n = host.poll_pickable_events(poll_buf.as_mut_ptr(), poll_buf.len());
            received.extend_from_slice(&poll_buf[..n]);
            thread::sleep(Duration::from_millis(10));
        }
        thread::sleep(Duration::from_millis(50));
        let extra = host.poll_pickable_events(poll_buf.as_mut_ptr(), poll_buf.len());
        received.extend_from_slice(&poll_buf[..extra]);

        assert_eq!(
            received.len(),
            7,
            "Each sender 1..=7 with identical raw_seq=999 must be delivered once (duplicates dropped)"
        );
        let senders: HashSet<u8> = received.iter().map(|e| e.player_id).collect();
        assert_eq!(senders.len(), 7);

        host.shutdown();
    }

    #[test]
    fn test_container_sync_0x10_authority_unicast_and_routing_over_relay() {
        use crate::ffi_types::{
            ContainerSyncFFI, CONTAINER_ACTION_FULL_SYNC, CONTAINER_ACTION_OPEN_QUERY,
            CONTAINER_ACTION_SIGN_EDIT_REQUEST, CONTAINER_ACTION_SLOT_DELTA_REQUEST,
            CONTAINER_ENTITY_CHEST, CONTAINER_ENTITY_FURNACE, CONTAINER_ENTITY_SIGN,
            CONTAINER_FLAG_FORCE_REVERT, CONTAINER_FLAG_IS_LIT, CONTAINER_FLAG_IS_SNAPSHOT,
        };

        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"SC10NW";

        let mut host = NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay_addr, room_code)
            .expect("host start failed");
        let mut c1 = NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
            .expect("client1 start failed");
        let mut c2 = NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
            .expect("client2 start failed");

        let join_deadline = Instant::now() + Duration::from_secs(3);
        while (host.get_stats().1 < 2
            || c1.assigned_player_id() == 0
            || c2.assigned_player_id() == 0
            || c1.assigned_player_id() == c2.assigned_player_id())
            && Instant::now() < join_deadline
        {
            let mut scratch = [PlayerStateFFI::zeroed(); 8];
            let _ = host.sync_tick(PlayerStateFFI::zeroed(), scratch.as_mut_ptr(), 8);
            let _ = c1.sync_tick(PlayerStateFFI::zeroed(), scratch.as_mut_ptr(), 8);
            let _ = c2.sync_tick(PlayerStateFFI::zeroed(), scratch.as_mut_ptr(), 8);
            thread::sleep(Duration::from_millis(15));
        }

        let id1 = c1.assigned_player_id();
        let id2 = c2.assigned_player_id();
        assert_ne!(id1, 0);
        assert_ne!(id2, 0);
        assert_ne!(id1, id2);

        let mut poll_buf = [ContainerSyncFFI::zeroed(); 16];

        // 1. Client 1 sends SlotDeltaRequest (2), OpenQuery (3), SignEditRequest (4) -> Host ONLY
        for (action, entity_type) in [
            (CONTAINER_ACTION_SLOT_DELTA_REQUEST, CONTAINER_ENTITY_CHEST),
            (CONTAINER_ACTION_OPEN_QUERY, CONTAINER_ENTITY_FURNACE),
            (CONTAINER_ACTION_SIGN_EDIT_REQUEST, CONTAINER_ENTITY_SIGN),
        ] {
            let mut req = ContainerSyncFFI::zeroed();
            req.action = action;
            req.entity_type = entity_type;
            req.x = 5;
            req.y = 64;
            req.z = -12;
            req.op_slot = 2;
            assert!(c1.push_container_sync(req));
        }

        let mut host_reqs = Vec::new();
        let deadline = Instant::now() + Duration::from_secs(2);
        while host_reqs.len() < 3 && Instant::now() < deadline {
            let n = host.poll_container_sync(poll_buf.as_mut_ptr(), poll_buf.len());
            host_reqs.extend_from_slice(&poll_buf[..n]);
            thread::sleep(Duration::from_millis(10));
        }
        assert_eq!(host_reqs.len(), 3);
        for ev in &host_reqs {
            assert_eq!(ev.player_id, id1);
        }
        thread::sleep(Duration::from_millis(60));
        assert_eq!(
            c2.poll_container_sync(poll_buf.as_mut_ptr(), poll_buf.len()),
            0,
            "Client 2 must NEVER receive Client 1 container requests"
        );

        // 2. Host broadcasts FullSync (player_id == 0) -> reaches BOTH Client 1 and Client 2
        let mut full_bcast = ContainerSyncFFI::zeroed();
        full_bcast.action = CONTAINER_ACTION_FULL_SYNC;
        full_bcast.entity_type = CONTAINER_ENTITY_FURNACE;
        full_bcast.player_id = 0;
        full_bcast.flags = CONTAINER_FLAG_IS_LIT;
        full_bcast.x = 5;
        full_bcast.y = 64;
        full_bcast.z = -12;
        full_bcast.progress = 0.6;
        full_bcast.heat_level = 1100.0;
        full_bcast.fuel_remaining = 40.0;
        full_bcast.slot_count = 5;
        full_bcast.slot_values[0] = 21;
        full_bcast.slot_counts[0] = 8;
        assert!(host.push_container_sync(full_bcast));

        let mut c1_got = None;
        let mut c2_got = None;
        let bcast_deadline = Instant::now() + Duration::from_secs(2);
        while (c1_got.is_none() || c2_got.is_none()) && Instant::now() < bcast_deadline {
            if c1_got.is_none() {
                if c1.poll_container_sync(poll_buf.as_mut_ptr(), 1) == 1 {
                    c1_got = Some(poll_buf[0]);
                }
            }
            if c2_got.is_none() {
                if c2.poll_container_sync(poll_buf.as_mut_ptr(), 1) == 1 {
                    c2_got = Some(poll_buf[0]);
                }
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert_eq!(c1_got, Some(full_bcast));
        assert_eq!(c2_got, Some(full_bcast));

        // 3. Host unicast snapshot / force_revert FullSync (player_id == id2) -> ONLY Client 2
        let mut full_uni = full_bcast;
        full_uni.player_id = id2;
        full_uni.flags = CONTAINER_FLAG_IS_SNAPSHOT | CONTAINER_FLAG_FORCE_REVERT;
        full_uni.slot_counts[0] = 9;
        assert!(host.push_container_sync(full_uni));

        let mut c2_uni = None;
        let uni_deadline = Instant::now() + Duration::from_secs(2);
        while c2_uni.is_none() && Instant::now() < uni_deadline {
            if c2.poll_container_sync(poll_buf.as_mut_ptr(), 1) == 1 {
                c2_uni = Some(poll_buf[0]);
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert_eq!(c2_uni, Some(full_uni));
        thread::sleep(Duration::from_millis(60));
        assert_eq!(
            c1.poll_container_sync(poll_buf.as_mut_ptr(), poll_buf.len()),
            0,
            "Client 1 must NOT receive Client 2 unicast FullSync"
        );

        // 4. Client 1 tries to spoof FullSync (1) -> blocked at egress
        let mut spoof = full_bcast;
        spoof.player_id = 0;
        assert!(c1.push_container_sync(spoof));
        thread::sleep(Duration::from_millis(80));
        assert_eq!(
            host.poll_container_sync(poll_buf.as_mut_ptr(), poll_buf.len()),
            0,
            "Host must not receive client-spoofed FullSync"
        );
        assert_eq!(
            c2.poll_container_sync(poll_buf.as_mut_ptr(), poll_buf.len()),
            0,
            "Client 2 must not receive client-spoofed FullSync"
        );

        c2.shutdown();
        c1.shutdown();
        host.shutdown();
        relay.shutdown();
    }

    #[test]
    fn test_container_sync_0x10_reliable_ack_retransmission_and_per_sender_dedup() {
        use crate::ffi_types::{
            ContainerSyncFFI, CONTAINER_ACTION_FULL_SYNC, CONTAINER_ACTION_SLOT_DELTA_REQUEST,
            CONTAINER_ENTITY_CHEST,
        };
        use crate::net_protocol::{
            PacketAck, PacketContainerSync, PACKET_TYPE_ACK, PACKET_TYPE_CONTAINER_SYNC,
        };

        let host_port = {
            let probe = UdpSocket::bind("127.0.0.1:0").expect("probe bind failed");
            probe.local_addr().unwrap().port()
        };
        let observer = UdpSocket::bind("127.0.0.1:0").expect("observer bind failed");
        observer
            .set_read_timeout(Some(Duration::from_millis(400)))
            .unwrap();
        let observer_addr = observer.local_addr().unwrap();

        let mut host = NetworkRuntime::start(NetworkMode::Host, host_port, Some(observer_addr))
            .expect("host start failed");
        let host_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, host_port));

        // Register observer as direct peer 1 via Heartbeat
        let hb = PacketHeartbeat::new(1);
        observer.send_to(bytemuck::bytes_of(&hb), host_addr).unwrap();
        let mut buf = [0u8; 512];
        let reg_deadline = Instant::now() + Duration::from_secs(2);
        while host.get_stats().1 == 0 && Instant::now() < reg_deadline {
            let _ = observer.recv_from(&mut buf);
            thread::sleep(Duration::from_millis(5));
        }
        assert!(host.get_stats().1 >= 1);

        observer.set_nonblocking(true).unwrap();
        while observer.recv_from(&mut buf).is_ok() {}
        observer.set_nonblocking(false).unwrap();
        observer
            .set_read_timeout(Some(Duration::from_millis(500)))
            .unwrap();

        // 1. Push Host FullSync and withhold ACK -> Host must retransmit after ~150ms
        let mut full = ContainerSyncFFI::zeroed();
        full.action = CONTAINER_ACTION_FULL_SYNC;
        full.entity_type = CONTAINER_ENTITY_CHEST;
        full.x = 1;
        full.y = 64;
        full.z = 2;
        full.slot_count = 16;
        full.slot_values[0] = 45;
        full.slot_counts[0] = 3;
        assert!(host.push_container_sync(full));

        let mut seen_count = 0usize;
        let mut full_raw_seq = 0u32;
        let retx_deadline = Instant::now() + Duration::from_secs(2);
        while seen_count < 2 && Instant::now() < retx_deadline {
            if let Ok((len, _)) = observer.recv_from(&mut buf) {
                if len >= 168 && buf[3] == PACKET_TYPE_CONTAINER_SYNC {
                    let pkt: PacketContainerSync = bytemuck::pod_read_unaligned(&buf[..168]);
                    assert_eq!(pkt.data, full);
                    assert_eq!(pkt.sender_id(), 0);
                    full_raw_seq = pkt.raw_seq();
                    seen_count += 1;
                }
            }
        }
        assert!(
            seen_count >= 2,
            "Host must retransmit un-ACKed 0x10 packet (observed {seen_count})"
        );

        // Send 0x04 ACK from peer 1 -> retransmission must stop
        let ack = PacketAck::from_parts(false, 1, 0, full_raw_seq);
        observer
            .send_to(bytemuck::bytes_of(&ack), host_addr)
            .unwrap();
        thread::sleep(Duration::from_millis(30));
        observer.set_nonblocking(true).unwrap();
        while observer.recv_from(&mut buf).is_ok() {}
        observer.set_nonblocking(false).unwrap();
        observer
            .set_read_timeout(Some(Duration::from_millis(260)))
            .unwrap();

        let silence_deadline = Instant::now() + Duration::from_millis(260);
        while Instant::now() < silence_deadline {
            if let Ok((len, _)) = observer.recv_from(&mut buf) {
                if len >= 168 && buf[3] == PACKET_TYPE_CONTAINER_SYNC {
                    panic!("Host kept retransmitting 0x10 after receiving 0x04 ACK");
                }
            }
        }

        // 2. Per-sender deduplication (senders 1..=7) + Host ACK reply for incoming 0x10 SlotDeltaRequest
        let mut poll_buf = [ContainerSyncFFI::zeroed(); 16];
        for sender_id in 1u8..=7 {
            let mut req = ContainerSyncFFI::zeroed();
            req.action = CONTAINER_ACTION_SLOT_DELTA_REQUEST;
            req.entity_type = CONTAINER_ENTITY_CHEST;
            req.player_id = sender_id;
            req.x = sender_id as i32;
            req.y = 64;
            req.z = 0;
            req.op_slot = 0;
            // Reuse identical raw_seq = 777 across all 7 senders AND send each twice!
            let pkt = PacketContainerSync::with_sender(sender_id, 777, req);
            let bytes = bytemuck::bytes_of(&pkt);
            observer.send_to(bytes, host_addr).unwrap();
            observer.send_to(bytes, host_addr).unwrap();

            let mut got_ack = false;
            let ack_deadline = Instant::now() + Duration::from_secs(1);
            while !got_ack && Instant::now() < ack_deadline {
                if let Ok((len, _)) = observer.recv_from(&mut buf) {
                    if len >= 8 && buf[3] == PACKET_TYPE_ACK {
                        let a: PacketAck = bytemuck::pod_read_unaligned(&buf[..8]);
                        if a.unpack() == (false, 0, sender_id, 777) {
                            got_ack = true;
                        }
                    }
                }
            }
            assert!(
                got_ack,
                "Host must send 0x04 ACK for sender {sender_id}'s 0x10"
            );
        }

        let mut received = Vec::new();
        let collect_deadline = Instant::now() + Duration::from_millis(500);
        while received.len() < 7 && Instant::now() < collect_deadline {
            let n = host.poll_container_sync(poll_buf.as_mut_ptr(), poll_buf.len());
            received.extend_from_slice(&poll_buf[..n]);
            thread::sleep(Duration::from_millis(10));
        }
        thread::sleep(Duration::from_millis(50));
        let extra = host.poll_container_sync(poll_buf.as_mut_ptr(), poll_buf.len());
        received.extend_from_slice(&poll_buf[..extra]);

        assert_eq!(
            received.len(),
            7,
            "Each sender 1..=7 with identical raw_seq=777 must be delivered once (duplicates dropped)"
        );
        let senders: HashSet<u8> = received.iter().map(|e| e.player_id).collect();
        assert_eq!(senders.len(), 7);

        host.shutdown();
    }

    #[test]
    fn test_seed_seq_25_nonzero_masked_and_wraps_within_25_bits() {
        let mut seen = HashSet::new();
        for salt in 0..32u32 {
            let s = seed_seq_25(salt);
            assert!(s >= 1 && s <= SEQ_MASK_25, "seed {s} out of 1..=SEQ_MASK_25");
            assert_eq!(s & !SEQ_MASK_25, 0, "seed must never set sender_id bits 25..31");
            seen.insert(s);
        }
        assert!(seen.len() >= 16, "consecutive seeds should spread across 25-bit space");

        // Wrap-around safety at SEQ_MASK_25 and sanitization of dirty upper bits.
        let mut seq = SEQ_MASK_25;
        assert_eq!(next_seq_25(&mut seq), 1);
        let mut dirty = 0xE000_0000 | (SEQ_MASK_25 - 1);
        assert_eq!(next_seq_25(&mut dirty), SEQ_MASK_25);
        assert_eq!(dirty & !SEQ_MASK_25, 0);
        assert_eq!(next_seq_25(&mut dirty), 1);
        assert_eq!(dirty & !SEQ_MASK_25, 0);

        // Fast <3s 0x01 PlayerState reconnect on same player_id must advance ahead of last_seq.
        let mut interp = InterpolationEngine::new();
        let mut st = PlayerStateFFI::zeroed();
        st.player_id = 1;
        let s1 = seed_player_seq_32();
        for i in 1..=20u32 {
            st.pos_x = i as f32;
            assert!(interp.feed_snapshot(s1.wrapping_add(i), st));
        }
        let s2 = seed_player_seq_32();
        st.pos_x = 99.0;
        assert!(
            interp.feed_snapshot(s2.wrapping_add(1), st),
            "Fast <3s reconnect 0x01 sequence must advance ahead of prior session's last_seq"
        );
    }

    #[test]
    fn test_client_reconnect_same_peer_id_block_break_and_fast_reconnect() {
        use crate::ffi_types::CONTAINER_ENTITY_FURNACE;

        // Part 1: Deterministic fast (<4s) reconnect reusing the EXACT same peer_id = 1 and
        // identical raw_seq = 1 (0x02 furnace break) & raw_seq = 2 (0x10 container request).
        let mock_relay = UdpSocket::bind("127.0.0.1:0").unwrap();
        let mock_relay_addr = mock_relay.local_addr().unwrap();
        mock_relay.set_nonblocking(false).unwrap();
        mock_relay
            .set_read_timeout(Some(Duration::from_millis(500)))
            .unwrap();

        let mut host = NetworkRuntime::start_with_room(
            NetworkMode::Host,
            0,
            mock_relay_addr,
            *b"RCNCT1",
        )
        .expect("Host start failed");

        // Wait for Host's initial PacketRoomRegister so we learn Host's bound UDP address.
        let mut buf = [0u8; 1500];
        let mut host_addr = None;
        let reg_deadline = Instant::now() + Duration::from_secs(2);
        while host_addr.is_none() && Instant::now() < reg_deadline {
            if let Ok((len, src)) = mock_relay.recv_from(&mut buf) {
                if len >= 12 && buf[0] == 0x53 && buf[1] == 0x43 && buf[2] == 1 {
                    host_addr = Some(src);
                }
            }
        }
        let host_addr = host_addr.expect("Mock relay must receive Host registration");

        let client1_ip = u32::from_be_bytes([127, 0, 0, 1]);
        let peer_info_session1 = PacketRoomPeerInfo::new(1, 1, 41001, client1_ip, *b"RCNCT1");
        mock_relay
            .send_to(bytemuck::bytes_of(&peer_info_session1), host_addr)
            .unwrap();
        thread::sleep(Duration::from_millis(30));

        // Session 1: Client 1 sends 0x02 (raw_seq=1) and 0x10 (raw_seq=2).
        let edit1 = BlockChangeFFI {
            x: 10,
            y: 65,
            z: 20,
            cell_value: 64,
        };
        let pkt_b1 = PacketBlockChange::with_sender(1, 1, edit1);
        mock_relay
            .send_to(bytemuck::bytes_of(&pkt_b1), host_addr)
            .unwrap();
        // Duplicate of raw_seq=1 during the SAME session must be deduplicated.
        mock_relay
            .send_to(bytemuck::bytes_of(&pkt_b1), host_addr)
            .unwrap();

        let mut c_req1 = ContainerSyncFFI::zeroed();
        c_req1.action = CONTAINER_ACTION_SLOT_DELTA_REQUEST;
        c_req1.entity_type = CONTAINER_ENTITY_FURNACE;
        c_req1.player_id = 1;
        c_req1.x = 10;
        c_req1.y = 65;
        c_req1.z = 20;
        c_req1.op_slot = 2;
        let pkt_c1 = PacketContainerSync::with_sender(1, 2, c_req1);
        mock_relay
            .send_to(bytemuck::bytes_of(&pkt_c1), host_addr)
            .unwrap();

        let mut b_buf = [BlockChangeFFI::zeroed(); 8];
        let mut c_buf = [ContainerSyncFFI::zeroed(); 8];
        let mut got_b1 = Vec::new();
        let mut got_c1 = Vec::new();
        let s1_deadline = Instant::now() + Duration::from_secs(1);
        while (got_b1.is_empty() || got_c1.is_empty()) && Instant::now() < s1_deadline {
            let nb = host.poll_block_changes(b_buf.as_mut_ptr(), b_buf.len());
            got_b1.extend_from_slice(&b_buf[..nb]);
            let nc = host.poll_container_sync(c_buf.as_mut_ptr(), c_buf.len());
            got_c1.extend_from_slice(&c_buf[..nc]);
            thread::sleep(Duration::from_millis(10));
        }
        thread::sleep(Duration::from_millis(40));
        let extra_b = host.poll_block_changes(b_buf.as_mut_ptr(), b_buf.len());
        got_b1.extend_from_slice(&b_buf[..extra_b]);
        assert_eq!(got_b1.len(), 1, "Session 1 duplicate raw_seq=1 must be dropped");
        assert_eq!(got_b1[0], edit1);
        assert_eq!(got_c1.len(), 1);

        // Fast (<4s) reconnect of Client 1 on a new UDP port (41002) reusing peer_id = 1!
        let peer_info_session2 = PacketRoomPeerInfo::new(1, 1, 41002, client1_ip, *b"RCNCT1");
        mock_relay
            .send_to(bytemuck::bytes_of(&peer_info_session2), host_addr)
            .unwrap();
        thread::sleep(Duration::from_millis(30));

        // Reconnected Client 1 breaks the furnace (cell_value=0) reusing raw_seq=1, and sends 0x10 reusing raw_seq=2!
        let furnace_break = BlockChangeFFI {
            x: 10,
            y: 65,
            z: 20,
            cell_value: 0,
        };
        let pkt_break = PacketBlockChange::with_sender(1, 1, furnace_break);
        mock_relay
            .send_to(bytemuck::bytes_of(&pkt_break), host_addr)
            .unwrap();

        let mut c_req2 = c_req1;
        c_req2.op_slot = 3;
        let pkt_c2 = PacketContainerSync::with_sender(1, 2, c_req2);
        mock_relay
            .send_to(bytemuck::bytes_of(&pkt_c2), host_addr)
            .unwrap();

        let mut got_break = false;
        let mut got_c2 = false;
        let s2_deadline = Instant::now() + Duration::from_secs(1);
        while (!got_break || !got_c2) && Instant::now() < s2_deadline {
            let nb = host.poll_block_changes(b_buf.as_mut_ptr(), b_buf.len());
            for b in &b_buf[..nb] {
                if *b == furnace_break {
                    got_break = true;
                }
            }
            let nc = host.poll_container_sync(c_buf.as_mut_ptr(), c_buf.len());
            for c in &c_buf[..nc] {
                if c.op_slot == 3 && c.x == 10 && c.y == 65 && c.z == 20 {
                    got_c2 = true;
                }
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(
            got_break,
            "Host must accept reconnected Client 1's 0x02 furnace break even when raw_seq=1 repeats after <4s reconnect"
        );
        assert!(
            got_c2,
            "Host must accept reconnected Client 1's 0x10 request even when raw_seq=2 repeats after <4s reconnect"
        );

        host.shutdown();

        // Part 2: End-to-end real NetworkRuntime reconnect over RelayHub (<4s) verifying seeded sequences.
        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room = *b"RCNCT2";

        let mut host2 = NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay_addr, room)
            .expect("Host2 start failed");
        thread::sleep(Duration::from_millis(80));

        let mut client_a = NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room)
            .expect("Client A start failed");
        let join_a_deadline = Instant::now() + Duration::from_secs(2);
        while client_a.assigned_player_id() == 0 && Instant::now() < join_a_deadline {
            thread::sleep(Duration::from_millis(10));
        }
        assert!(client_a.assigned_player_id() > 0);

        let place_furnace = BlockChangeFFI {
            x: 33,
            y: 66,
            z: 44,
            cell_value: 64,
        };
        assert!(client_a.push_block_change(place_furnace));
        let mut saw_place = false;
        let place_deadline = Instant::now() + Duration::from_secs(2);
        while !saw_place && Instant::now() < place_deadline {
            let nb = host2.poll_block_changes(b_buf.as_mut_ptr(), b_buf.len());
            if b_buf[..nb].contains(&place_furnace) {
                saw_place = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(saw_place, "Host must receive initial furnace placement from Client A");
        client_a.shutdown();

        // Fast reconnect (<1s): spin up fresh Client B and break the furnace.
        let mut client_b = NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room)
            .expect("Client B start failed");
        let join_b_deadline = Instant::now() + Duration::from_secs(2);
        while client_b.assigned_player_id() == 0 && Instant::now() < join_b_deadline {
            thread::sleep(Duration::from_millis(10));
        }
        assert!(client_b.assigned_player_id() > 0);

        let break_furnace = BlockChangeFFI {
            x: 33,
            y: 66,
            z: 44,
            cell_value: 0,
        };
        assert!(client_b.push_block_change(break_furnace));
        let mut saw_break = false;
        let break_deadline = Instant::now() + Duration::from_secs(2);
        while !saw_break && Instant::now() < break_deadline {
            let nb = host2.poll_block_changes(b_buf.as_mut_ptr(), b_buf.len());
            if b_buf[..nb].contains(&break_furnace) {
                saw_break = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(saw_break, "Host must apply furnace break from reconnected Client B");

        client_b.shutdown();
        host2.shutdown();
        relay.shutdown();
    }

    #[test]
    fn test_projectile_0x11_and_combat_0x12_routing_spoof_and_reconnect_dedup() {
        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room = *b"CMB123";

        let mut host = NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay_addr, room)
            .expect("Host start failed");
        thread::sleep(Duration::from_millis(80));

        let mut c1 = NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room)
            .expect("Client 1 start failed");
        let mut c2 = NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room)
            .expect("Client 2 start failed");

        let join_deadline = Instant::now() + Duration::from_secs(2);
        while (c1.assigned_player_id() == 0 || c2.assigned_player_id() == 0 || c1.assigned_player_id() == c2.assigned_player_id())
            && Instant::now() < join_deadline
        {
            thread::sleep(Duration::from_millis(15));
        }
        let id1 = c1.assigned_player_id();
        let id2 = c2.assigned_player_id();
        assert!((1..=7).contains(&id1));
        assert!((1..=7).contains(&id2));
        assert_ne!(id1, id2);

        // Exchange one player tick so Host registers both peers in active_remotes
        let mut out_players = [PlayerStateFFI::zeroed(); 8];
        let p1 = PlayerStateFFI {
            player_id: id1,
            pos_x: 10.0,
            pos_y: 65.0,
            pos_z: 10.0,
            ..PlayerStateFFI::zeroed()
        };
        let p2 = PlayerStateFFI {
            player_id: id2,
            pos_x: 12.0,
            pos_y: 65.0,
            pos_z: 10.0,
            ..PlayerStateFFI::zeroed()
        };
        c1.sync_tick(p1, out_players.as_mut_ptr(), out_players.len());
        c2.sync_tick(p2, out_players.as_mut_ptr(), out_players.len());
        thread::sleep(Duration::from_millis(80));

        // 1. Client 1 sends 0x11 SpawnRequest -> reaches Host ONLY (never Client 2)
        let req_proj = ProjectileSyncFFI {
            action: PROJECTILE_ACTION_SPAWN_REQUEST,
            owner_id: id1,
            flags: 0,
            reserved: 0,
            net_id: 0,
            item_value: 228,
            x: 10.0,
            y: 66.5,
            z: 10.0,
            vx: 14.0,
            vy: 3.0,
            vz: 0.0,
            avx: 0.0,
            avy: 0.0,
            avz: 0.0,
        };
        assert!(c1.push_projectile_sync(req_proj));

        let mut p_buf = [ProjectileSyncFFI::zeroed(); 16];
        let mut host_got_proj = false;
        let deadline = Instant::now() + Duration::from_secs(2);
        while !host_got_proj && Instant::now() < deadline {
            let n = host.poll_projectile_sync(p_buf.as_mut_ptr(), p_buf.len());
            for item in &p_buf[..n] {
                if item.action == PROJECTILE_ACTION_SPAWN_REQUEST && item.owner_id == id1 && item.item_value == 228 {
                    host_got_proj = true;
                }
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(host_got_proj, "Host must receive Client 1 SpawnRequest");
        assert_eq!(c2.poll_projectile_sync(p_buf.as_mut_ptr(), p_buf.len()), 0);

        // 2. Host broadcasts 0x11 Spawn -> reaches BOTH Clients
        let host_spawn = ProjectileSyncFFI {
            action: PROJECTILE_ACTION_SPAWN,
            owner_id: id1,
            flags: 0,
            reserved: 0,
            net_id: 42,
            ..req_proj
        };
        assert!(host.push_projectile_sync(host_spawn));
        let (mut c1_got, mut c2_got) = (false, false);
        let deadline = Instant::now() + Duration::from_secs(2);
        while (!c1_got || !c2_got) && Instant::now() < deadline {
            let n1 = c1.poll_projectile_sync(p_buf.as_mut_ptr(), p_buf.len());
            if p_buf[..n1].iter().any(|p| p.action == PROJECTILE_ACTION_SPAWN && p.net_id == 42) {
                c1_got = true;
            }
            let n2 = c2.poll_projectile_sync(p_buf.as_mut_ptr(), p_buf.len());
            if p_buf[..n2].iter().any(|p| p.action == PROJECTILE_ACTION_SPAWN && p.net_id == 42) {
                c2_got = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(c1_got && c2_got, "Both Clients must receive Host 0x11 Spawn");

        // 3. Client 1 sends 0x12 AttackRequest -> Host ONLY
        let atk_req = CombatEventFFI {
            action: COMBAT_ACTION_ATTACK_REQUEST,
            attacker_id: id1,
            target_id: id2,
            flags: 0,
            amount: 4.0,
            item_value: 100,
            x: 12.0,
            y: 66.0,
            z: 10.0,
            ix: 1.0,
            iy: 0.2,
            iz: 0.0,
        };
        assert!(c1.push_combat_event(atk_req));
        let mut c_buf = [CombatEventFFI::zeroed(); 16];
        let mut host_got_atk = false;
        let deadline = Instant::now() + Duration::from_secs(2);
        while !host_got_atk && Instant::now() < deadline {
            let n = host.poll_combat_event(c_buf.as_mut_ptr(), c_buf.len());
            if c_buf[..n].iter().any(|e| e.action == COMBAT_ACTION_ATTACK_REQUEST && e.attacker_id == id1 && e.target_id == id2) {
                host_got_atk = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(host_got_atk, "Host must receive Client 1 AttackRequest");
        assert_eq!(c2.poll_combat_event(c_buf.as_mut_ptr(), c_buf.len()), 0);

        // 4. Host sends 0x12 DamageApply unicast to Client 2 -> Client 2 ONLY (never Client 1)
        let dmg = CombatEventFFI {
            action: COMBAT_ACTION_DAMAGE_APPLY,
            attacker_id: id1,
            target_id: id2,
            flags: 0x10,
            amount: 0.25,
            item_value: 100,
            x: 12.0,
            y: 66.0,
            z: 10.0,
            ix: 3.0,
            iy: 1.5,
            iz: 0.0,
        };
        assert!(host.push_combat_event(dmg));
        let mut c2_got_dmg = false;
        let deadline = Instant::now() + Duration::from_secs(2);
        while !c2_got_dmg && Instant::now() < deadline {
            let n = c2.poll_combat_event(c_buf.as_mut_ptr(), c_buf.len());
            if c_buf[..n].iter().any(|e| e.action == COMBAT_ACTION_DAMAGE_APPLY && e.target_id == id2) {
                c2_got_dmg = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(c2_got_dmg, "Client 2 must receive Host DamageApply");
        thread::sleep(Duration::from_millis(50));
        assert_eq!(c1.poll_combat_event(c_buf.as_mut_ptr(), c_buf.len()), 0, "Client 1 must NOT receive Client 2 DamageApply");

        // 5. Client 1 VitalSync -> reaches Host AND is re-broadcast to Client 2 (not echoed back to Client 1)
        let vital = CombatEventFFI {
            action: COMBAT_ACTION_VITAL_SYNC,
            attacker_id: 255,
            target_id: id1,
            flags: 0x04, // is_on_fire
            amount: 0.65,
            item_value: 0,
            x: 10.0,
            y: 65.0,
            z: 10.0,
            ix: 0.0,
            iy: 0.0,
            iz: 0.0,
        };
        assert!(c1.push_combat_event(vital));
        let (mut host_got_vital, mut c2_got_vital) = (false, false);
        let deadline = Instant::now() + Duration::from_secs(2);
        while (!host_got_vital || !c2_got_vital) && Instant::now() < deadline {
            let nh = host.poll_combat_event(c_buf.as_mut_ptr(), c_buf.len());
            if c_buf[..nh].iter().any(|e| e.action == COMBAT_ACTION_VITAL_SYNC && e.target_id == id1) {
                host_got_vital = true;
            }
            let n2 = c2.poll_combat_event(c_buf.as_mut_ptr(), c_buf.len());
            if c_buf[..n2].iter().any(|e| e.action == COMBAT_ACTION_VITAL_SYNC && e.target_id == id1) {
                c2_got_vital = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(host_got_vital && c2_got_vital, "Host and Client 2 must receive Client 1 VitalSync");
        assert_eq!(c1.poll_combat_event(c_buf.as_mut_ptr(), c_buf.len()), 0);

        // 6. Client-spoofed Spawn / DamageApply / PvpConfig must be dropped by egress guards
        assert!(c1.push_projectile_sync(host_spawn));
        assert!(c1.push_combat_event(dmg));
        assert!(c1.push_combat_event(CombatEventFFI {
            action: COMBAT_ACTION_PVP_CONFIG,
            target_id: 255,
            ..dmg
        }));
        thread::sleep(Duration::from_millis(80));
        assert_eq!(host.poll_projectile_sync(p_buf.as_mut_ptr(), p_buf.len()), 0);
        assert_eq!(c2.poll_projectile_sync(p_buf.as_mut_ptr(), p_buf.len()), 0);
        assert_eq!(host.poll_combat_event(c_buf.as_mut_ptr(), c_buf.len()), 0);
        assert_eq!(c2.poll_combat_event(c_buf.as_mut_ptr(), c_buf.len()), 0);

        // 7. Verify clear_peer_dedup_seqs wipes recent_projectile_seqs & recent_combat_seqs for peer_id
        let mut b: [VecDeque<u32>; MAX_PLAYERS] = std::array::from_fn(|_| VecDeque::new());
        let mut p: [VecDeque<u32>; MAX_PLAYERS] = std::array::from_fn(|_| VecDeque::new());
        let mut pk: [VecDeque<u32>; MAX_PLAYERS] = std::array::from_fn(|_| VecDeque::new());
        let mut ct: [VecDeque<u32>; MAX_PLAYERS] = std::array::from_fn(|_| VecDeque::new());
        let mut pr: [VecDeque<u32>; MAX_PLAYERS] = std::array::from_fn(|_| VecDeque::new());
        let mut cb: [VecDeque<u32>; MAX_PLAYERS] = std::array::from_fn(|_| VecDeque::new());
        let mut cr: [VecDeque<u32>; MAX_PLAYERS] = std::array::from_fn(|_| VecDeque::new());
        let mut so: [VecDeque<u32>; MAX_PLAYERS] = std::array::from_fn(|_| VecDeque::new());
        let mut we: [VecDeque<u32>; MAX_PLAYERS] = std::array::from_fn(|_| VecDeque::new());
        let mut sc: [VecDeque<u32>; MAX_PLAYERS] = std::array::from_fn(|_| VecDeque::new());
        pr[1].push_back(1);
        cb[1].push_back(2);
        cr[1].push_back(3);
        so[1].push_back(4);
        pr[2].push_back(9);
        cb[2].push_back(10);
        cr[2].push_back(11);
        so[2].push_back(12);
        clear_peer_dedup_seqs(1, &mut b, &mut p, &mut pk, &mut ct, &mut pr, &mut cb, &mut cr, &mut so, &mut we, &mut sc);
        assert!(pr[1].is_empty() && cb[1].is_empty() && cr[1].is_empty() && so[1].is_empty(), "Peer 1 projectile, combat, creature & social dedup queues must be cleared");
        assert_eq!(pr[2].len(), 1);
        assert_eq!(cb[2].len(), 1);
        assert_eq!(cr[2].len(), 1);
        assert_eq!(so[2].len(), 1);

        c1.shutdown();
        c2.shutdown();
        host.shutdown();
        relay.shutdown();
    }

    #[test]
    fn test_creature_0x0c_hybrid_reliability_authority_and_reconnect_dedup() {
        use crate::ffi_types::{
            CREATURE_FLAG_IS_DEAD, CREATURE_FLAG_IS_HURT, CREATURE_FLAG_IS_ON_FIRE,
            CREATURE_SOUND_PAIN,
        };

        let mut relay = RelayHub::start(0).expect("RelayHub start failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"SC0CNW";

        let mut host = NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay_addr, room_code)
            .expect("Host start failed");
        thread::sleep(Duration::from_millis(80));
        let mut c1 = NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
            .expect("Client 1 start failed");
        let mut c2 = NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
            .expect("Client 2 start failed");

        let join_deadline = Instant::now() + Duration::from_secs(2);
        while (c1.assigned_player_id() == 0
            || c2.assigned_player_id() == 0
            || c1.assigned_player_id() == c2.assigned_player_id())
            && Instant::now() < join_deadline
        {
            thread::sleep(Duration::from_millis(15));
        }
        let id1 = c1.assigned_player_id();
        let id2 = c2.assigned_player_id();
        assert!((1..=7).contains(&id1));
        assert!((1..=7).contains(&id2));
        assert_ne!(id1, id2);

        // Register both clients in Host active_remotes
        let mut out_players = [PlayerStateFFI::zeroed(); 8];
        c1.sync_tick(
            PlayerStateFFI {
                player_id: id1,
                pos_x: 10.0,
                pos_y: 65.0,
                pos_z: 10.0,
                ..PlayerStateFFI::zeroed()
            },
            out_players.as_mut_ptr(),
            out_players.len(),
        );
        c2.sync_tick(
            PlayerStateFFI {
                player_id: id2,
                pos_x: 15.0,
                pos_y: 65.0,
                pos_z: 10.0,
                ..PlayerStateFFI::zeroed()
            },
            out_players.as_mut_ptr(),
            out_players.len(),
        );
        thread::sleep(Duration::from_millis(80));

        let base_mob = CreatureSyncFFI {
            action: CREATURE_ACTION_SPAWN,
            player_id: 0,
            flags: 0,
            health_u8: 255,
            net_id: 501,
            template_hash_lo: 0x1234_5678,
            template_hash_hi: 0x9ABC_DEF0,
            x: 12.0,
            y: 65.0,
            z: 11.0,
            vx: 1.5,
            vy: 0.0,
            vz: -0.5,
            yaw: 0.75,
            pitch: 0.1,
            param_f32: 1.0,
            param_i32: 0,
        };

        // 1. Host broadcasts Spawn (reliable) + State (fire-and-forget) + Event (reliable) -> BOTH Clients
        assert!(host.push_creature_sync(base_mob));
        assert!(host.push_creature_sync(CreatureSyncFFI {
            action: CREATURE_ACTION_STATE,
            x: 13.0,
            flags: CREATURE_FLAG_IS_ON_FIRE,
            ..base_mob
        }));
        assert!(host.push_creature_sync(CreatureSyncFFI {
            action: CREATURE_ACTION_EVENT,
            flags: CREATURE_FLAG_IS_HURT,
            health_u8: 180,
            param_i32: CREATURE_SOUND_PAIN,
            ..base_mob
        }));

        let mut buf = [CreatureSyncFFI::zeroed(); 32];
        let (mut c1_spawn, mut c1_state, mut c1_evt) = (false, false, false);
        let (mut c2_spawn, mut c2_state, mut c2_evt) = (false, false, false);
        let deadline = Instant::now() + Duration::from_secs(2);
        while !(c1_spawn && c1_state && c1_evt && c2_spawn && c2_state && c2_evt)
            && Instant::now() < deadline
        {
            let n1 = c1.poll_creature_sync(buf.as_mut_ptr(), buf.len());
            for item in &buf[..n1] {
                if item.net_id == 501 {
                    if item.action == CREATURE_ACTION_SPAWN {
                        c1_spawn = true;
                    } else if item.action == CREATURE_ACTION_STATE {
                        c1_state = true;
                    } else if item.action == CREATURE_ACTION_EVENT && item.health_u8 == 180 {
                        c1_evt = true;
                    }
                }
            }
            let n2 = c2.poll_creature_sync(buf.as_mut_ptr(), buf.len());
            for item in &buf[..n2] {
                if item.net_id == 501 {
                    if item.action == CREATURE_ACTION_SPAWN {
                        c2_spawn = true;
                    } else if item.action == CREATURE_ACTION_STATE {
                        c2_state = true;
                    } else if item.action == CREATURE_ACTION_EVENT && item.health_u8 == 180 {
                        c2_evt = true;
                    }
                }
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(
            c1_spawn && c1_state && c1_evt && c2_spawn && c2_state && c2_evt,
            "Both Clients must receive Host Spawn, fire-and-forget State, and reliable Event"
        );

        // 2. Host unicast snapshot Spawn to Client 2 -> Client 2 ONLY (never Client 1)
        assert!(host.push_creature_sync(CreatureSyncFFI {
            action: CREATURE_ACTION_SPAWN,
            player_id: id2,
            flags: CREATURE_FLAG_IS_SNAPSHOT,
            net_id: 502,
            ..base_mob
        }));
        let mut c2_snap = false;
        let deadline = Instant::now() + Duration::from_secs(2);
        while !c2_snap && Instant::now() < deadline {
            let n2 = c2.poll_creature_sync(buf.as_mut_ptr(), buf.len());
            if buf[..n2]
                .iter()
                .any(|m| m.action == CREATURE_ACTION_SPAWN && m.net_id == 502)
            {
                c2_snap = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(c2_snap, "Client 2 must receive unicast snapshot Spawn");
        thread::sleep(Duration::from_millis(60));
        assert_eq!(
            c1.poll_creature_sync(buf.as_mut_ptr(), buf.len()),
            0,
            "Client 1 must NOT receive Client 2 unicast snapshot Spawn"
        );

        // 3. Client 1 AttackRequest -> Host ONLY (player_id forced to id1, never reaches Client 2)
        assert!(c1.push_creature_sync(CreatureSyncFFI {
            action: CREATURE_ACTION_ATTACK_REQUEST,
            player_id: 7, // should be forced to id1
            net_id: 501,
            param_f32: 5.5,
            param_i32: 120,
            ..base_mob
        }));
        let mut host_got_atk = false;
        let deadline = Instant::now() + Duration::from_secs(2);
        while !host_got_atk && Instant::now() < deadline {
            let nh = host.poll_creature_sync(buf.as_mut_ptr(), buf.len());
            if buf[..nh].iter().any(|m| {
                m.action == CREATURE_ACTION_ATTACK_REQUEST
                    && m.net_id == 501
                    && m.player_id == id1
            }) {
                host_got_atk = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(
            host_got_atk,
            "Host must receive Client 1 AttackRequest with enforced player_id"
        );
        assert_eq!(c2.poll_creature_sync(buf.as_mut_ptr(), buf.len()), 0);

        // 4. Client-spoofed Spawn/State/Despawn/Event dropped by egress guards
        for action in [
            CREATURE_ACTION_SPAWN,
            CREATURE_ACTION_STATE,
            CREATURE_ACTION_DESPAWN,
            CREATURE_ACTION_EVENT,
        ] {
            assert!(c1.push_creature_sync(CreatureSyncFFI {
                action,
                flags: CREATURE_FLAG_IS_DEAD,
                net_id: 999,
                ..base_mob
            }));
        }
        thread::sleep(Duration::from_millis(80));
        assert_eq!(host.poll_creature_sync(buf.as_mut_ptr(), buf.len()), 0);
        assert_eq!(c2.poll_creature_sync(buf.as_mut_ptr(), buf.len()), 0);

        // 5. Host Despawn (reliable) -> BOTH Clients
        assert!(host.push_creature_sync(CreatureSyncFFI {
            action: CREATURE_ACTION_DESPAWN,
            net_id: 501,
            ..base_mob
        }));
        let (mut c1_despawn, mut c2_despawn) = (false, false);
        let deadline = Instant::now() + Duration::from_secs(2);
        while !(c1_despawn && c2_despawn) && Instant::now() < deadline {
            let n1 = c1.poll_creature_sync(buf.as_mut_ptr(), buf.len());
            if buf[..n1]
                .iter()
                .any(|m| m.action == CREATURE_ACTION_DESPAWN && m.net_id == 501)
            {
                c1_despawn = true;
            }
            let n2 = c2.poll_creature_sync(buf.as_mut_ptr(), buf.len());
            if buf[..n2]
                .iter()
                .any(|m| m.action == CREATURE_ACTION_DESPAWN && m.net_id == 501)
            {
                c2_despawn = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(
            c1_despawn && c2_despawn,
            "Both Clients must receive Host Despawn"
        );

        c1.shutdown();
        c2.shutdown();
        host.shutdown();
        relay.shutdown();
    }

    #[test]
    fn test_room_social_0x0f_reliable_authority_and_reconnect_dedup() {
        use crate::ffi_types::{
            SOCIAL_FLAG_HAS_SAVED_POSITION, SOCIAL_FLAG_IS_IMMEDIATE_DISCONNECT,
            SOCIAL_FLAG_IS_SNAPSHOT,
        };

        let mut relay = RelayHub::start(0).expect("RelayHub start failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"SOC14T";

        let mut host = NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay_addr, room_code)
            .expect("host start failed");
        let mut c1 =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("client 1 start failed");
        let mut c2 =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("client 2 start failed");

        let wait_start = Instant::now();
        while wait_start.elapsed() < Duration::from_secs(2) {
            if host.get_stats().2 != 0 && c1.get_stats().2 != 0 && c2.get_stats().2 != 0 {
                break;
            }
            thread::sleep(Duration::from_millis(10));
        }

        let mut dummy_out = [PlayerStateFFI::zeroed(); 8];
        for _ in 0..5 {
            let _ = host.sync_tick(PlayerStateFFI::zeroed(), dummy_out.as_mut_ptr(), 8);
            let _ = c1.sync_tick(PlayerStateFFI::zeroed(), dummy_out.as_mut_ptr(), 8);
            let _ = c2.sync_tick(PlayerStateFFI::zeroed(), dummy_out.as_mut_ptr(), 8);
            thread::sleep(Duration::from_millis(20));
        }

        let id1 = c1.assigned_player_id();
        let id2 = c2.assigned_player_id();
        assert_ne!(id1, 0);
        assert_ne!(id2, 0);
        assert_ne!(id1, id2);

        let mut buf = [RoomSocialFFI::zeroed(); 32];

        // 1. Client 1 sends ChatMessage with spoofed IsSystemMessage -> arrives ONLY at Host
        //    with sender_id == id1 and IsSystemMessage stripped.
        let chat_bytes = "¡Hola ñandú desde cliente!".as_bytes();
        assert!(c1.push_room_social(RoomSocialFFI::with_payload(
            SOCIAL_ACTION_CHAT_MESSAGE,
            0,
            255,
            SOCIAL_FLAG_IS_SYSTEM_MESSAGE,
            0,
            0x1010_2020_3030_4040,
            0,
            1,
            chat_bytes,
        )));

        let mut host_got_chat = false;
        let deadline = Instant::now() + Duration::from_secs(2);
        while !host_got_chat && Instant::now() < deadline {
            let n = host.poll_room_social(buf.as_mut_ptr(), buf.len());
            if buf[..n].iter().any(|m| {
                m.action == SOCIAL_ACTION_CHAT_MESSAGE
                    && m.sender_id == id1
                    && (m.flags & SOCIAL_FLAG_IS_SYSTEM_MESSAGE) == 0
                    && m.payload_slice() == chat_bytes
            }) {
                host_got_chat = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(host_got_chat, "Host must receive sanitized Client 1 ChatMessage");
        assert_eq!(c2.poll_room_social(buf.as_mut_ptr(), buf.len()), 0);

        // 2. Host broadcasts TimeOfDayModeSync (Night = 2) -> BOTH Clients receive it
        assert!(host.push_room_social(RoomSocialFFI::with_payload(
            SOCIAL_ACTION_TIME_OF_DAY_MODE_SYNC,
            0,
            255,
            0,
            2,
            0,
            0,
            1,
            b"",
        )));
        let (mut c1_tod, mut c2_tod) = (false, false);
        let deadline = Instant::now() + Duration::from_secs(2);
        while !(c1_tod && c2_tod) && Instant::now() < deadline {
            let n1 = c1.poll_room_social(buf.as_mut_ptr(), buf.len());
            if buf[..n1]
                .iter()
                .any(|m| m.action == SOCIAL_ACTION_TIME_OF_DAY_MODE_SYNC && m.param_i32 == 2)
            {
                c1_tod = true;
            }
            let n2 = c2.poll_room_social(buf.as_mut_ptr(), buf.len());
            if buf[..n2]
                .iter()
                .any(|m| m.action == SOCIAL_ACTION_TIME_OF_DAY_MODE_SYNC && m.param_i32 == 2)
            {
                c2_tod = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(c1_tod && c2_tod, "Both Clients must receive Host TimeOfDayModeSync");

        // 3. Host unicast PlayerStateChunk to Client 2 -> ONLY Client 2 receives it
        let inv_payload = b"SC2P|slots=1:21:64";
        assert!(host.push_room_social(RoomSocialFFI::with_payload(
            SOCIAL_ACTION_PLAYER_STATE_CHUNK,
            0,
            id2,
            SOCIAL_FLAG_IS_SNAPSHOT | SOCIAL_FLAG_HAS_SAVED_POSITION,
            5,
            0xAAAA_BBBB_CCCC_DDDD,
            0,
            1,
            inv_payload,
        )));
        let mut c2_got_inv = false;
        let deadline = Instant::now() + Duration::from_secs(2);
        while !c2_got_inv && Instant::now() < deadline {
            let n2 = c2.poll_room_social(buf.as_mut_ptr(), buf.len());
            if buf[..n2].iter().any(|m| {
                m.action == SOCIAL_ACTION_PLAYER_STATE_CHUNK
                    && m.target_id == id2
                    && m.param_i32 == 5
                    && m.payload_slice() == inv_payload
            }) {
                c2_got_inv = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(c2_got_inv, "Client 2 must receive unicast PlayerStateChunk");
        assert_eq!(c1.poll_room_social(buf.as_mut_ptr(), buf.len()), 0);

        // 4. Client 1 spoofed KickPlayer / RoomClosing / TimeOfDayModeSync -> dropped by egress guards
        for action in [
            SOCIAL_ACTION_KICK_PLAYER,
            SOCIAL_ACTION_ROOM_CLOSING,
            SOCIAL_ACTION_TIME_OF_DAY_MODE_SYNC,
        ] {
            assert!(c1.push_room_social(RoomSocialFFI::with_payload(
                action,
                0,
                255,
                SOCIAL_FLAG_IS_IMMEDIATE_DISCONNECT,
                1,
                0,
                0,
                1,
                b"spoof",
            )));
        }
        thread::sleep(Duration::from_millis(80));
        assert_eq!(host.poll_room_social(buf.as_mut_ptr(), buf.len()), 0);
        assert_eq!(c2.poll_room_social(buf.as_mut_ptr(), buf.len()), 0);

        // 5. Host KickPlayer unicast to Client 1 -> ONLY Client 1 receives it
        assert!(host.push_room_social(RoomSocialFFI::with_payload(
            SOCIAL_ACTION_KICK_PLAYER,
            0,
            id1,
            SOCIAL_FLAG_IS_IMMEDIATE_DISCONNECT,
            0,
            0,
            0,
            1,
            b"Expulsado por el Host",
        )));
        let mut c1_kicked = false;
        let deadline = Instant::now() + Duration::from_secs(2);
        while !c1_kicked && Instant::now() < deadline {
            let n1 = c1.poll_room_social(buf.as_mut_ptr(), buf.len());
            if buf[..n1]
                .iter()
                .any(|m| m.action == SOCIAL_ACTION_KICK_PLAYER && m.target_id == id1)
            {
                c1_kicked = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(c1_kicked, "Client 1 must receive unicast KickPlayer");
        assert_eq!(c2.poll_room_social(buf.as_mut_ptr(), buf.len()), 0);

        // 6. Host RoomClosing broadcast -> BOTH Clients receive it
        assert!(host.push_room_social(RoomSocialFFI::with_payload(
            SOCIAL_ACTION_ROOM_CLOSING,
            0,
            255,
            SOCIAL_FLAG_IS_IMMEDIATE_DISCONNECT,
            0,
            0,
            0,
            1,
            b"Sala cerrada",
        )));
        let (mut c1_close, mut c2_close) = (false, false);
        let deadline = Instant::now() + Duration::from_secs(2);
        while !(c1_close && c2_close) && Instant::now() < deadline {
            let n1 = c1.poll_room_social(buf.as_mut_ptr(), buf.len());
            if buf[..n1]
                .iter()
                .any(|m| m.action == SOCIAL_ACTION_ROOM_CLOSING)
            {
                c1_close = true;
            }
            let n2 = c2.poll_room_social(buf.as_mut_ptr(), buf.len());
            if buf[..n2]
                .iter()
                .any(|m| m.action == SOCIAL_ACTION_ROOM_CLOSING)
            {
                c2_close = true;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(c1_close && c2_close, "Both Clients must receive Host RoomClosing");

        c1.shutdown();
        c2.shutdown();
        host.shutdown();
        relay.shutdown();
    }

    #[test]
    fn test_autonomous_keepalive_keeps_room_and_peers_alive_without_csharp_ticks() {
        let mut relay = RelayHub::start(0).expect("relay failed");
        let relay_addr: SocketAddr = format!("127.0.0.1:{}", relay.bind_port).parse().unwrap();
        let room_code = *b"SCALTT";

        let mut host = NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay_addr, room_code)
            .expect("host failed");
        thread::sleep(Duration::from_millis(60));
        let mut client =
            NetworkRuntime::start_with_room(NetworkMode::Client, 0, relay_addr, room_code)
                .expect("client failed");

        let host_state = PlayerStateFFI {
            player_id: 0,
            action_flags: 0x02, // transient swing bit must be stripped by autonomous idle keepalive
            held_item_id: 42,
            pos_x: 10.0,
            pos_y: 65.0,
            pos_z: -20.0,
            yaw: 0.5,
            pitch: 0.1,
        };
        let client_state = PlayerStateFFI {
            player_id: 1,
            action_flags: 0x02,
            held_item_id: 7,
            pos_x: 12.0,
            pos_y: 65.0,
            pos_z: -18.0,
            yaw: -0.5,
            pitch: 0.0,
        };

        // Initial handshake / first state exchange while both C# loops are active
        let mut out_h = [PlayerStateFFI::zeroed(); 4];
        let mut out_c = [PlayerStateFFI::zeroed(); 4];
        let deadline = Instant::now() + Duration::from_secs(2);
        let mut connected = false;
        while Instant::now() < deadline {
            let nh = host.sync_tick(host_state, out_h.as_mut_ptr(), out_h.len());
            let nc = client.sync_tick(client_state, out_c.as_mut_ptr(), out_c.len());
            if nh >= 1 && nc >= 1 {
                connected = true;
                break;
            }
            thread::sleep(Duration::from_millis(20));
        }
        assert!(connected, "Host and Client must see each other initially");

        // Now STOP calling host.sync_tick() completely for 2.1s (simulating Alt+Tab / paused C# UI)
        // while Client keeps polling: autonomous native keepalives (1.5s) must keep Host alive on Client
        // and strip transient swing bit 0x02 from idle PlayerStateFFI.
        let idle_end = Instant::now() + Duration::from_millis(2100);
        let mut saw_idle_stripped_flags = false;
        while Instant::now() < idle_end {
            let nc = client.sync_tick(client_state, out_c.as_mut_ptr(), out_c.len());
            assert!(nc >= 1, "Client must keep seeing Host during Host background pause");
            if (out_c[0].action_flags & 0x02) == 0 {
                saw_idle_stripped_flags = true;
            }
            thread::sleep(Duration::from_millis(50));
        }
        assert!(
            saw_idle_stripped_flags,
            "Host autonomous keepalive must re-emit cached PlayerState with transient swing bit cleared"
        );
        let (_, c_peers, _) = client.get_stats();
        assert_eq!(c_peers, 1, "Client must still report Host connected");
        assert_eq!(relay.get_active_room_count(), 1, "Relay room must remain active");

        // Symmetrically STOP calling client.sync_tick() for 2.1s while Host polls:
        // Client's autonomous keepalive must keep Host's peer count and puppet alive.
        let idle_end_2 = Instant::now() + Duration::from_millis(2100);
        while Instant::now() < idle_end_2 {
            let nh = host.sync_tick(host_state, out_h.as_mut_ptr(), out_h.len());
            assert!(nh >= 1, "Host must keep seeing Client during Client background pause");
            thread::sleep(Duration::from_millis(50));
        }
        let (_, h_peers, _) = host.get_stats();
        assert!(h_peers >= 1, "Host must still report Client connected");

        client.shutdown();
        host.shutdown();
        relay.shutdown();
    }

    #[test]
    fn test_resolve_ipv4_endpoint_dns_and_numeric() {
        let numeric = resolve_ipv4_endpoint("127.0.0.1", 28900).expect("numeric IPv4");
        assert_eq!(numeric, SocketAddrV4::new(Ipv4Addr::LOCALHOST, 28900));

        let numeric_port =
            resolve_ipv4_endpoint("192.0.2.10:29999", 28900).expect("numeric IPv4:port");
        assert_eq!(
            numeric_port,
            SocketAddrV4::new(Ipv4Addr::new(192, 0, 2, 10), 29999)
        );

        let dns_bare = resolve_ipv4_endpoint("localhost", 28900).expect("DNS localhost bare");
        assert_eq!(dns_bare, SocketAddrV4::new(Ipv4Addr::LOCALHOST, 28900));

        let dns_with_port =
            resolve_ipv4_endpoint("  localhost:28915  ", 28900).expect("DNS localhost:port");
        assert_eq!(dns_with_port, SocketAddrV4::new(Ipv4Addr::LOCALHOST, 28915));

        assert!(resolve_ipv4_endpoint("", 28900).is_err());
        assert!(resolve_ipv4_endpoint("localhost:0", 28900).is_err());
        assert!(resolve_ipv4_endpoint("localhost:99999", 28900).is_err());
        assert!(resolve_ipv4_endpoint("bad host:28900", 28900).is_err());
        assert!(resolve_ipv4_endpoint("nonexistent.invalid.sc2.local:28900", 28900).is_err());
    }

    #[test]
    fn test_host_auto_retries_new_room_code_on_relay_collision() {
        let mut relay = crate::relay_hub::RelayHub::start(0).expect("relay failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let colliding_code = *b"K9M4X2";

        // Host A claims colliding_code
        let mut host_a =
            NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay_addr, colliding_code)
                .expect("host_a failed");

        let deadline_a = Instant::now() + Duration::from_secs(2);
        while Instant::now() < deadline_a {
            let (_, _, st) = host_a.get_stats();
            if st == crate::relay_hub::STATUS_MATCHED_DIRECT_P2P {
                break;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert_eq!(host_a.get_stats().2, crate::relay_hub::STATUS_MATCHED_DIRECT_P2P);
        assert_eq!(relay.get_active_room_count(), 1);

        // Host B attempts the exact same code -> receives STATUS_ROOM_CODE_CONFLICT, auto-rotates
        // to a fresh 6-char code and registers cleanly as a second room.
        let mut host_b =
            NetworkRuntime::start_with_room(NetworkMode::Host, 0, relay_addr, colliding_code)
                .expect("host_b failed");

        let deadline_b = Instant::now() + Duration::from_secs(2);
        while Instant::now() < deadline_b {
            let (_, _, st) = host_b.get_stats();
            if st == crate::relay_hub::STATUS_MATCHED_DIRECT_P2P
                && host_b.active_room_code() != Some(colliding_code)
            {
                break;
            }
            thread::sleep(Duration::from_millis(10));
        }

        assert_eq!(
            host_b.get_stats().2,
            crate::relay_hub::STATUS_MATCHED_DIRECT_P2P,
            "Host B must recover transparently after room code collision"
        );
        let new_code = host_b
            .active_room_code()
            .expect("Host B must expose rotated active_room_code");
        assert_ne!(
            new_code, colliding_code,
            "Host B must have rotated away from the colliding room code"
        );
        for &ch in &new_code {
            assert!(crate::relay_hub::ROOM_CODE_ALPHABET.contains(&ch));
        }
        assert_eq!(
            relay.get_active_room_count(),
            2,
            "Both Host A and Host B must hold distinct active rooms"
        );

        host_b.shutdown();
        host_a.shutdown();
        relay.shutdown();
    }
}
