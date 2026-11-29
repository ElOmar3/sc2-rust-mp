//! SC2-NetCore Standalone Matchmaker & Anti-CGNAT Relay Hub
//!
//! Features:
//! - 100% Standard Rust (zero heavy external dependencies, < 5MB RAM usage).
//! - 6-character ASCII room code routing (e.g. b"SC7X9K").
//! - Direct UDP Hole Punching signaling (PacketRoomPeerInfo).
//! - Sub-millisecond zero-copy memory relay fallback for clients behind symmetric CGNAT.

use crate::ffi_types::{
    COMBAT_ACTION_ATTACK_REQUEST, COMBAT_ACTION_DAMAGE_APPLY, COMBAT_ACTION_PVP_CONFIG,
    COMBAT_ACTION_RESPAWN_NOTICE, COMBAT_ACTION_VITAL_SYNC, CONTAINER_ACTION_FULL_SYNC,
    CONTAINER_ACTION_OPEN_QUERY, CONTAINER_ACTION_SIGN_EDIT_REQUEST,
    CONTAINER_ACTION_SLOT_DELTA_REQUEST, CREATURE_ACTION_ATTACK_REQUEST, CREATURE_ACTION_DESPAWN,
    CREATURE_ACTION_EVENT, CREATURE_ACTION_SPAWN, CREATURE_ACTION_STATE,
    CREATURE_FLAG_IS_SNAPSHOT, PICKABLE_ACTION_DESPAWN, PICKABLE_ACTION_DROP_REQUEST,
    PICKABLE_ACTION_PICKUP_GRANT, PICKABLE_ACTION_PICKUP_REQUEST, PICKABLE_ACTION_SPAWN,
    PICKABLE_FLAG_IS_SNAPSHOT, PROJECTILE_ACTION_DESPAWN, PROJECTILE_ACTION_SPAWN,
    PROJECTILE_ACTION_SPAWN_REQUEST, PROJECTILE_ACTION_STATE, PROJECTILE_FLAG_IS_SNAPSHOT,
    SOCIAL_ACTION_CHAT_MESSAGE, SOCIAL_ACTION_KICK_PLAYER, SOCIAL_ACTION_PLAYER_STATE_CHUNK,
    SOCIAL_ACTION_PROFILE_ANNOUNCE, SOCIAL_ACTION_ROOM_CLOSING,
    SOCIAL_ACTION_TIME_OF_DAY_MODE_SYNC, SOCIAL_FLAG_IS_SYSTEM_MESSAGE,
    WORLD_EVENT_EXPLOSION_FX, WORLD_EVENT_EXPLOSION_REQUEST, WORLD_EVENT_FIRE_IGNITE,
};
use crate::net_protocol::{
    PacketAck, PacketCombatEvent, PacketContainerSync, PacketCreatureSync, PacketItemDrop,
    PacketProjectileSync, PacketRoomPeerInfo, PacketRoomRegister, PacketRoomSocial,
    PacketWorldEvent, PacketWorldHandshake, SubChunkSyncHeader, MAX_SUBCHUNK_WIRE_BYTES,
    PACKET_TYPE_ACK, PACKET_TYPE_COMBAT_EVENT, PACKET_TYPE_CONTAINER_SYNC,
    PACKET_TYPE_CREATURE_SYNC, PACKET_TYPE_ITEM_DROP, PACKET_TYPE_PROJECTILE_SYNC,
    PACKET_TYPE_ROOM_REGISTER, PACKET_TYPE_ROOM_SOCIAL, PACKET_TYPE_SUBCHUNK_SYNC,
    PACKET_TYPE_WORLD_EVENT, PACKET_TYPE_WORLD_HANDSHAKE, SUBCHUNK_HEADER_SIZE,
};
use std::collections::HashMap;
use std::net::{IpAddr, Ipv4Addr, SocketAddr, SocketAddrV4, UdpSocket};
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::Arc;
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

/// Status codes for PacketRoomPeerInfo
pub const STATUS_ROOM_NOT_FOUND: u8 = 0;
pub const STATUS_MATCHED_DIRECT_P2P: u8 = 1;
pub const STATUS_RELAY_FALLBACK_ACTIVE: u8 = 2;
pub const STATUS_ROOM_CODE_CONFLICT: u8 = 3;

/// Clean 32-symbol room code alphabet (no ambiguous 0/O or 1/I characters -> 5 bits/char = 30 bits).
pub const ROOM_CODE_ALPHABET: &[u8; 32] = b"ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

/// Anti-sniping join rate-limit parameters (per source IP).
pub const JOIN_FAIL_WINDOW: Duration = Duration::from_secs(10);
pub const JOIN_FAIL_MAX_ATTEMPTS: u32 = 10;
pub const JOIN_BLOCK_DURATION: Duration = Duration::from_secs(30);
const JOIN_RATE_LIMITER_MAX_ENTRIES: usize = 8192;

#[cfg(windows)]
fn fill_os_random(buf: &mut [u8]) -> std::io::Result<()> {
    #[link(name = "bcrypt")]
    extern "system" {
        fn BCryptGenRandom(
            h_algorithm: *mut std::ffi::c_void,
            pb_buffer: *mut u8,
            cb_buffer: u32,
            dw_flags: u32,
        ) -> i32;
    }
    const BCRYPT_USE_SYSTEM_PREFERRED_RNG: u32 = 0x0000_0002;
    let status = unsafe {
        BCryptGenRandom(
            std::ptr::null_mut(),
            buf.as_mut_ptr(),
            buf.len() as u32,
            BCRYPT_USE_SYSTEM_PREFERRED_RNG,
        )
    };
    if status == 0 {
        Ok(())
    } else {
        Err(std::io::Error::new(
            std::io::ErrorKind::Other,
            format!("BCryptGenRandom failed: 0x{:08X}", status as u32),
        ))
    }
}

#[cfg(unix)]
fn fill_os_random(buf: &mut [u8]) -> std::io::Result<()> {
    use std::fs::File;
    use std::io::Read;
    let mut f = File::open("/dev/urandom")?;
    f.read_exact(buf)
}

#[cfg(not(any(windows, unix)))]
fn fill_os_random(_buf: &mut [u8]) -> std::io::Result<()> {
    Err(std::io::Error::new(
        std::io::ErrorKind::Unsupported,
        "OS RNG unavailable",
    ))
}

/// Generates a cryptographically random 6-character room code (30 bits of entropy, no fixed prefix)
/// using `ROOM_CODE_ALPHABET` (32 unambiguous ASCII symbols, zero modulo bias).
pub fn generate_room_code() -> [u8; 6] {
    let mut raw = [0u8; 6];
    if fill_os_random(&mut raw).is_err() {
        use std::collections::hash_map::RandomState;
        use std::hash::{BuildHasher, Hasher};
        let state = RandomState::new();
        let mut hasher = state.build_hasher();
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos() as u64;
        hasher.write_u64(nanos);
        let fallback = hasher.finish().to_le_bytes();
        raw.copy_from_slice(&fallback[..6]);
    }
    let mut code = [0u8; 6];
    for i in 0..6 {
        code[i] = ROOM_CODE_ALPHABET[(raw[i] & 0x1F) as usize];
    }
    code
}

/// Normalizes a user-supplied room code: strips whitespace, uppercases ASCII letters,
/// and validates that exactly 6 ASCII alphanumeric characters remain.
/// Compatible with both new 30-bit random codes and legacy `SCxxxx` codes.
pub fn normalize_room_code(input: &str) -> Option<[u8; 6]> {
    let mut out = [0u8; 6];
    let mut idx = 0usize;
    for b in input.bytes() {
        if b.is_ascii_whitespace() {
            continue;
        }
        if !b.is_ascii_alphanumeric() || idx >= 6 {
            return None;
        }
        out[idx] = b.to_ascii_uppercase();
        idx += 1;
    }
    if idx == 6 {
        Some(out)
    } else {
        None
    }
}

#[derive(Debug, Clone, Copy)]
struct IpJoinRateEntry {
    window_start: Instant,
    fail_count: u32,
    blocked_until: Option<Instant>,
}

/// Per-source-IP rate limiter protecting `RelayHub` against brute-force room code sniping.
pub struct JoinRateLimiter {
    entries: HashMap<IpAddr, IpJoinRateEntry>,
    window: Duration,
    max_failures: u32,
    block_duration: Duration,
    max_entries: usize,
}

impl JoinRateLimiter {
    pub fn new() -> Self {
        Self::with_config(
            JOIN_FAIL_WINDOW,
            JOIN_FAIL_MAX_ATTEMPTS,
            JOIN_BLOCK_DURATION,
            JOIN_RATE_LIMITER_MAX_ENTRIES,
        )
    }

    pub fn with_config(
        window: Duration,
        max_failures: u32,
        block_duration: Duration,
        max_entries: usize,
    ) -> Self {
        Self {
            entries: HashMap::new(),
            window,
            max_failures,
            block_duration,
            max_entries: max_entries.max(1),
        }
    }

    /// Returns `true` if `ip` is currently silenced/blocked at `now`.
    pub fn is_blocked(&mut self, ip: IpAddr, now: Instant) -> bool {
        if let Some(entry) = self.entries.get(&ip).copied() {
            if let Some(until) = entry.blocked_until {
                if now < until {
                    return true;
                }
                self.entries.remove(&ip);
            }
        }
        false
    }

    /// Records a failed Join attempt to a non-existent room from `ip` at `now`.
    /// Returns `(just_blocked, is_blocked)`:
    /// - `(false, false)` while `fail_count <= max_failures` in the active window.
    /// - `(true, true)` on the exact attempt that exceeds `max_failures` (caller logs once).
    /// - `(false, true)` on subsequent attempts while already blocked.
    pub fn record_failed_join(&mut self, ip: IpAddr, now: Instant) -> (bool, bool) {
        if self.entries.len() >= self.max_entries && !self.entries.contains_key(&ip) {
            self.prune(now);
            if self.entries.len() >= self.max_entries {
                if let Some((&evict_ip, _)) = self
                    .entries
                    .iter()
                    .min_by_key(|(_, e)| e.window_start)
                {
                    self.entries.remove(&evict_ip);
                }
            }
        }

        let entry = self.entries.entry(ip).or_insert(IpJoinRateEntry {
            window_start: now,
            fail_count: 0,
            blocked_until: None,
        });

        if let Some(until) = entry.blocked_until {
            if now < until {
                return (false, true);
            }
            entry.window_start = now;
            entry.fail_count = 0;
            entry.blocked_until = None;
        } else if now.duration_since(entry.window_start) >= self.window {
            entry.window_start = now;
            entry.fail_count = 0;
        }

        entry.fail_count = entry.fail_count.saturating_add(1);
        if entry.fail_count > self.max_failures {
            entry.blocked_until = Some(now + self.block_duration);
            (true, true)
        } else {
            (false, false)
        }
    }

    /// Removes expired window & block entries so the tracking map stays bounded in memory.
    pub fn prune(&mut self, now: Instant) {
        let window = self.window;
        self.entries.retain(|_, entry| match entry.blocked_until {
            Some(until) => now < until,
            None => now.duration_since(entry.window_start) < window,
        });
    }

    pub fn len(&self) -> usize {
        self.entries.len()
    }

    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }
}

impl Default for JoinRateLimiter {
    fn default() -> Self {
        Self::new()
    }
}

/// Maximum concurrent client slots per room (`client_id = 1..=7`).
pub const MAX_ROOM_CLIENTS: usize = 7;

/// Inactivity window after which a client slot is reclaimed for new/reconnecting peers.
const CLIENT_SLOT_TTL: Duration = Duration::from_secs(45);

/// Occupied client slot inside a `RoomSession`.
#[derive(Debug, Clone, Copy)]
pub struct ClientSlot {
    pub addr: SocketAddr,
    pub last_seen: Instant,
}

/// In-memory session representation of an active game room.
#[derive(Debug, Clone)]
pub struct RoomSession {
    pub room_code: [u8; 6],
    pub host_addr: SocketAddr,
    pub host_secret: u32,
    pub client_slots: [Option<ClientSlot>; MAX_ROOM_CLIENTS],
    pub last_activity: Instant,
    pub world_handshake: Option<PacketWorldHandshake>,
}

impl RoomSession {
    fn active_client_addrs(&self) -> impl Iterator<Item = SocketAddr> + '_ {
        self.client_slots.iter().flatten().map(|slot| slot.addr)
    }

    fn find_client_slot(&self, addr: SocketAddr) -> Option<usize> {
        self.client_slots
            .iter()
            .position(|slot| matches!(slot, Some(s) if s.addr == addr))
    }

    fn touch_client(&mut self, addr: SocketAddr, now: Instant) -> bool {
        if let Some(slot) = self
            .client_slots
            .iter_mut()
            .flatten()
            .find(|s| s.addr == addr)
        {
            slot.last_seen = now;
            true
        } else {
            false
        }
    }

    fn remove_client_addr(&mut self, addr: SocketAddr) {
        for slot in self.client_slots.iter_mut() {
            if matches!(slot, Some(s) if s.addr == addr) {
                *slot = None;
            }
        }
    }

    fn prune_inactive_clients(
        &mut self,
        room_code: &[u8; 6],
        peer_to_room: &mut HashMap<SocketAddr, [u8; 6]>,
        cutoff: Instant,
    ) {
        for slot in self.client_slots.iter_mut() {
            if let Some(existing) = *slot {
                if existing.last_seen <= cutoff {
                    *slot = None;
                    if peer_to_room.get(&existing.addr) == Some(room_code) {
                        peer_to_room.remove(&existing.addr);
                    }
                }
            }
        }
    }
}

/// Standalone Relay Hub service.
pub struct RelayHub {
    pub bind_port: u16,
    running: Arc<AtomicBool>,
    active_room_count: Arc<AtomicUsize>,
    worker_handle: Option<JoinHandle<()>>,
}

/// Parses `SC2_RELAY_BIND` / CLI bind specs (`"0.0.0.0:28900"`, `":28900"`, or `"28900"`).
pub fn parse_relay_bind_addr(spec: &str) -> Result<SocketAddr, String> {
    let trimmed = spec.trim();
    if trimmed.is_empty() {
        return Err("Empty bind address".to_string());
    }
    if let Ok(addr) = trimmed.parse::<SocketAddr>() {
        return Ok(addr);
    }
    if let Some(port_str) = trimmed.strip_prefix(':') {
        let port: u16 = port_str
            .parse()
            .map_err(|_| format!("Invalid port in '{}'", trimmed))?;
        return Ok(SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, port)));
    }
    if let Ok(port) = trimmed.parse::<u16>() {
        return Ok(SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, port)));
    }
    Err(format!(
        "Invalid SC2_RELAY_BIND value '{}' (expected ip:port, :port, or port)",
        trimmed
    ))
}

impl RelayHub {
    /// Launches the non-blocking UDP relay & matchmaking server on `0.0.0.0:<bind_port>`.
    pub fn start(bind_port: u16) -> std::io::Result<Self> {
        let bind_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, bind_port));
        Self::start_with_bind(bind_addr)
    }

    /// Launches the non-blocking UDP relay & matchmaking server bound to an explicit `SocketAddr`.
    pub fn start_with_bind(bind_addr: SocketAddr) -> std::io::Result<Self> {
        let socket = UdpSocket::bind(bind_addr)?;
        socket.set_nonblocking(true)?;

        let actual_port = socket.local_addr()?.port();
        let running = Arc::new(AtomicBool::new(true));
        let running_clone = running.clone();

        let active_room_count = Arc::new(AtomicUsize::new(0));
        let active_room_count_clone = active_room_count.clone();

        let worker_handle = thread::Builder::new()
            .name("SC2-RelayHub".to_string())
            .spawn(move || {
                relay_hub_loop(socket, running_clone, active_room_count_clone);
            })?;

        Ok(Self {
            bind_port: actual_port,
            running,
            active_room_count,
            worker_handle: Some(worker_handle),
        })
    }

    /// Returns the number of currently active registered rooms.
    pub fn get_active_room_count(&self) -> usize {
        self.active_room_count.load(Ordering::Relaxed)
    }

    /// Stops the server and releases the socket.
    pub fn shutdown(&mut self) {
        self.running.store(false, Ordering::Release);
        if let Some(handle) = self.worker_handle.take() {
            let _ = handle.join();
        }
    }
}

impl Drop for RelayHub {
    fn drop(&mut self) {
        self.shutdown();
    }
}

fn ipv4_to_u32(addr: SocketAddr) -> u32 {
    match addr {
        SocketAddr::V4(v4) => u32::from_be_bytes(v4.ip().octets()),
        SocketAddr::V6(_) => 0x7F000001, // fallback to loopback for v6
    }
}

/// Looks up the active room session for `src` in O(1) via `peer_to_room`.
fn lookup_room_mut<'a>(
    rooms: &'a mut HashMap<[u8; 6], RoomSession>,
    peer_to_room: &HashMap<SocketAddr, [u8; 6]>,
    src: SocketAddr,
) -> Option<&'a mut RoomSession> {
    let room_code = peer_to_room.get(&src)?;
    rooms.get_mut(room_code)
}

/// Removes `src` from any previous room's client slot when switching rooms without shifting other IDs.
fn detach_client_from_old_room(
    rooms: &mut HashMap<[u8; 6], RoomSession>,
    peer_to_room: &HashMap<SocketAddr, [u8; 6]>,
    src: SocketAddr,
    new_room_code: [u8; 6],
) {
    if let Some(&old_code) = peer_to_room.get(&src) {
        if old_code != new_room_code {
            if let Some(old_room) = rooms.get_mut(&old_code) {
                old_room.remove_client_addr(src);
            }
        }
    }
}

/// Handles `PACKET_TYPE_ROOM_REGISTER` (0x06) for hosts (`role == 1`) and clients (`role == 2`).
fn handle_room_register(
    socket: &UdpSocket,
    rooms: &mut HashMap<[u8; 6], RoomSession>,
    peer_to_room: &mut HashMap<SocketAddr, [u8; 6]>,
    join_rate_limiter: &mut JoinRateLimiter,
    active_room_count: &AtomicUsize,
    src: SocketAddr,
    reg: PacketRoomRegister,
) {
    let room_str = std::str::from_utf8(&reg.room_code).unwrap_or("??????");
    let now = Instant::now();

    if reg.role == 1 {
        let req_secret = ((reg.padding as u32) << 16) | (reg.reserved as u32);
        let mut is_new_room = false;

        if let Some(existing) = rooms.get(&reg.room_code) {
            let authorized = src == existing.host_addr
                || (existing.host_secret != 0 && req_secret == existing.host_secret);
            if !authorized {
                println!(
                    "  [RelayHub] Rejected host creation/hijack for active room '{}' from {}",
                    room_str, src
                );
                let conflict = PacketRoomPeerInfo::new(
                    STATUS_ROOM_CODE_CONFLICT,
                    0,
                    0,
                    0,
                    reg.room_code,
                );
                let _ = socket.send_to(bytemuck::bytes_of(&conflict), src);
                return;
            }
        } else {
            is_new_room = true;
        }

        detach_client_from_old_room(rooms, peer_to_room, src, reg.room_code);

        if is_new_room {
            println!("  [RelayHub] Host created room '{}' from {}", room_str, src);
            rooms.insert(
                reg.room_code,
                RoomSession {
                    room_code: reg.room_code,
                    host_addr: src,
                    host_secret: req_secret,
                    client_slots: [None; MAX_ROOM_CLIENTS],
                    last_activity: now,
                    world_handshake: None,
                },
            );
            active_room_count.store(rooms.len(), Ordering::Relaxed);
        } else if let Some(existing) = rooms.get_mut(&reg.room_code) {
            if existing.host_addr != src {
                let old_host = existing.host_addr;
                if peer_to_room.get(&old_host) == Some(&reg.room_code) {
                    peer_to_room.remove(&old_host);
                }
                existing.host_addr = src;
            }
            existing.last_activity = now;
        }

        peer_to_room.insert(src, reg.room_code);

        // Confirm to Host (peer_port: 0 because no clients are connected yet)
        let resp = PacketRoomPeerInfo::new(
            STATUS_MATCHED_DIRECT_P2P,
            0,
            0,
            0,
            reg.room_code,
        );
        let _ = socket.send_to(bytemuck::bytes_of(&resp), src);
    } else if reg.role == 2 {
        if join_rate_limiter.is_blocked(src.ip(), now) {
            return;
        }

        if !rooms.contains_key(&reg.room_code) {
            let (just_blocked, is_blocked) = join_rate_limiter.record_failed_join(src.ip(), now);
            if just_blocked {
                println!(
                    "  [RelayHub] Rate-limited IP {} for {}s after exceeding {} failed room joins in {}s",
                    src.ip(),
                    JOIN_BLOCK_DURATION.as_secs(),
                    JOIN_FAIL_MAX_ATTEMPTS,
                    JOIN_FAIL_WINDOW.as_secs()
                );
                return;
            }
            if is_blocked {
                return;
            }
            println!(
                "  [RelayHub] Client from {} tried to join non-existent room '{}'",
                src, room_str
            );
            let not_found = PacketRoomPeerInfo::new(
                STATUS_ROOM_NOT_FOUND,
                0,
                0,
                0,
                reg.room_code,
            );
            let _ = socket.send_to(bytemuck::bytes_of(&not_found), src);
            return;
        }

        detach_client_from_old_room(rooms, peer_to_room, src, reg.room_code);

        let room = rooms
            .get_mut(&reg.room_code)
            .expect("room existence verified above");
        room.last_activity = now;

        if let Some(cutoff) = now.checked_sub(CLIENT_SLOT_TTL) {
            room.prune_inactive_clients(&reg.room_code, peer_to_room, cutoff);
        }

        let is_new_client = room.find_client_slot(src).is_none();

        let client_id = if let Some(pos) = room.find_client_slot(src) {
            room.client_slots[pos] = Some(ClientSlot {
                addr: src,
                last_seen: now,
            });
            (pos + 1) as u8
        } else if let Some(free_idx) = room.client_slots.iter().position(|s| s.is_none()) {
            room.client_slots[free_idx] = Some(ClientSlot {
                addr: src,
                last_seen: now,
            });
            (free_idx + 1) as u8
        } else {
            println!(
                "  [RelayHub] Rejected client from {} for room '{}': all {} slots occupied",
                src, room_str, MAX_ROOM_CLIENTS
            );
            let full_resp = PacketRoomPeerInfo::new(
                STATUS_ROOM_NOT_FOUND,
                0,
                0,
                0,
                reg.room_code,
            );
            let _ = socket.send_to(bytemuck::bytes_of(&full_resp), src);
            return;
        };
        peer_to_room.insert(src, reg.room_code);

        if is_new_client {
            println!(
                "  [RelayHub] Client {} from {} joined room '{}' (Host: {})",
                client_id, src, room_str, room.host_addr
            );
        }

        // 1. Send PeerInfo to Client (giving Host's address)
        let to_client = PacketRoomPeerInfo::new(
            STATUS_MATCHED_DIRECT_P2P,
            client_id,
            room.host_addr.port(),
            ipv4_to_u32(room.host_addr),
            reg.room_code,
        );
        let _ = socket.send_to(bytemuck::bytes_of(&to_client), src);

        // Only dispatch cached WorldHandshake and notify Host on initial join (or reconnect after TTL).
        // Periodic 5s keepalive 0x06 refreshes must NEVER re-inject cached handshakes into live clients.
        if is_new_client {
            if let Some(ref hs) = room.world_handshake {
                let _ = socket.send_to(bytemuck::bytes_of(hs), src);
                println!(
                    "  [RelayHub] Immediately dispatched cached WorldHandshake (96B) to Client {}",
                    client_id
                );
            }

            // 2. Send PeerInfo to Host (giving Client's address)
            let to_host = PacketRoomPeerInfo::new(
                STATUS_MATCHED_DIRECT_P2P,
                client_id,
                src.port(),
                ipv4_to_u32(src),
                reg.room_code,
            );
            let _ = socket.send_to(bytemuck::bytes_of(&to_host), room.host_addr);
        }
    }
}

/// Expires inactive client slots (> `CLIENT_SLOT_TTL`) without shifting remaining client indices.
fn cleanup_inactive_clients(
    rooms: &mut HashMap<[u8; 6], RoomSession>,
    peer_to_room: &mut HashMap<SocketAddr, [u8; 6]>,
    cutoff: Instant,
) {
    for (room_code, room) in rooms.iter_mut() {
        room.prune_inactive_clients(room_code, peer_to_room, cutoff);
    }
}

/// Expires rooms whose `last_activity` is at or before `cutoff` and prunes `peer_to_room`.
fn cleanup_expired_rooms(
    rooms: &mut HashMap<[u8; 6], RoomSession>,
    peer_to_room: &mut HashMap<SocketAddr, [u8; 6]>,
    active_room_count: &AtomicUsize,
    cutoff: Instant,
) {
    let mut removed_any = false;
    rooms.retain(|room_code, room| {
        if room.last_activity > cutoff {
            true
        } else {
            removed_any = true;
            let room_str = std::str::from_utf8(room_code).unwrap_or("??????");
            println!(
                "  [RelayHub] Expired inactive room '{}' (Host: {})",
                room_str, room.host_addr
            );
            if peer_to_room.get(&room.host_addr) == Some(room_code) {
                peer_to_room.remove(&room.host_addr);
            }
            for client in room.active_client_addrs() {
                if peer_to_room.get(&client) == Some(room_code) {
                    peer_to_room.remove(&client);
                }
            }
            false
        }
    });
    if removed_any {
        active_room_count.store(rooms.len(), Ordering::Relaxed);
    }
}

fn relay_hub_loop(
    socket: UdpSocket,
    running: Arc<AtomicBool>,
    active_room_count: Arc<AtomicUsize>,
) {
    let mut rooms: HashMap<[u8; 6], RoomSession> = HashMap::new();
    let mut peer_to_room: HashMap<SocketAddr, [u8; 6]> = HashMap::new();
    let mut join_rate_limiter = JoinRateLimiter::new();
    let mut buf = [0u8; 1500];
    let mut last_cleanup = Instant::now();
    let mut last_client_prune = Instant::now();

    while running.load(Ordering::Acquire) {
        let mut had_activity = false;

        match socket.recv_from(&mut buf) {
            Ok((len, src)) => {
                had_activity = true;

                // Validate SC header (magic "SC", version 1)
                if len >= 4 && buf[0] == 0x53 && buf[1] == 0x43 && buf[2] == 1 {
                    let packet_type = buf[3];

                    if packet_type == PACKET_TYPE_ROOM_REGISTER && len >= 16 {
                        let reg: PacketRoomRegister = bytemuck::pod_read_unaligned(&buf[..16]);
                        handle_room_register(
                            &socket,
                            &mut rooms,
                            &mut peer_to_room,
                            &mut join_rate_limiter,
                            &active_room_count,
                            src,
                            reg,
                        );
                    } else if packet_type == PACKET_TYPE_WORLD_HANDSHAKE && len >= 96 {
                        let hs: PacketWorldHandshake = bytemuck::pod_read_unaligned(&buf[..96]);
                        if let Some(room) = lookup_room_mut(&mut rooms, &peer_to_room, src) {
                            if room.host_addr == src {
                                room.last_activity = Instant::now();
                                let incoming_elapsed = (hs.handshake.total_elapsed_whole as f64)
                                    + (hs.handshake.total_elapsed_remainder as f64);
                                let (should_update, should_log) = match room.world_handshake {
                                    None => (true, true),
                                    Some(prev) => {
                                        let prev_elapsed = (prev.handshake.total_elapsed_whole as f64)
                                            + (prev.handshake.total_elapsed_remainder as f64);
                                        let seed_changed = prev.handshake.seed_int != hs.handshake.seed_int;
                                        (
                                            seed_changed || incoming_elapsed >= prev_elapsed,
                                            seed_changed,
                                        )
                                    }
                                };
                                if should_update {
                                    room.world_handshake = Some(hs);
                                    if should_log {
                                        let room_str =
                                            std::str::from_utf8(&room.room_code).unwrap_or("??????");
                                        println!(
                                            "  [RelayHub] Cached WorldHandshake from Host {} for room '{}' (Seed: {})",
                                            src,
                                            room_str,
                                            hs.handshake.get_seed_string()
                                        );
                                    }
                                    for client in room.active_client_addrs() {
                                        let _ = socket.send_to(&buf[..96], client);
                                    }
                                }
                            }
                        }
                    } else if packet_type == PACKET_TYPE_SUBCHUNK_SYNC {
                        // Validate variable-length SC-VoxelDB SubChunkSync (0x0D) packets and route cleanly
                        if len >= SUBCHUNK_HEADER_SIZE && len <= MAX_SUBCHUNK_WIRE_BYTES {
                            let header: SubChunkSyncHeader =
                                bytemuck::pod_read_unaligned(&buf[..SUBCHUNK_HEADER_SIZE]);
                            let payload_len = header.payload_len as usize;
                            if header.is_valid() && SUBCHUNK_HEADER_SIZE + payload_len <= len {
                                let target_peer_id = (header.encoding_mode >> 4) & 0x0F;
                                route_subchunk_sync(
                                    &socket,
                                    &mut rooms,
                                    &peer_to_room,
                                    src,
                                    &buf[..len],
                                    target_peer_id,
                                );
                            }
                        }
                    } else if packet_type == PACKET_TYPE_ACK {
                        // Route reliable ACKs (0x04) cleanly without client-to-client amplification
                        if len >= 8 {
                            route_ack(&socket, &mut rooms, &peer_to_room, src, &buf[..len]);
                        }
                    } else if packet_type == PACKET_TYPE_ITEM_DROP {
                        // Validate Packet 0x0B (48B) with strict Host-authoritative routing:
                        // - Spawn (1) & Despawn (2): Host -> all Clients (or unicast to player_id
                        //   when Spawn has PICKABLE_FLAG_IS_SNAPSHOT && player_id in 1..=7).
                        //   Drop client-spoofed Spawn/Despawn.
                        // - PickupGrant (5): Host -> unicast Client player_id ONLY.
                        //   Drop client-spoofed PickupGrant.
                        // - DropRequest (3) & PickupRequest (4): Client -> unicast Host ONLY
                        //   (never forwarded to other Clients).
                        if len >= 48 {
                            let pkt: PacketItemDrop = bytemuck::pod_read_unaligned(&buf[..48]);
                            if pkt.is_valid() {
                                route_item_drop(
                                    &socket,
                                    &mut rooms,
                                    &peer_to_room,
                                    src,
                                    &buf[..48],
                                    &pkt,
                                );
                            }
                        }
                    } else if packet_type == PACKET_TYPE_CONTAINER_SYNC {
                        // Validate Packet 0x10 (168B) with strict Host-authoritative routing:
                        // - FullSync (1): Host -> all Clients (player_id == 0) or unicast to
                        //   target Client (player_id in 1..=7). Drop client-spoofed FullSync.
                        // - SlotDeltaRequest (2), OpenQuery (3), SignEditRequest (4):
                        //   Client -> unicast Host ONLY (never forwarded to other Clients).
                        if len >= 168 {
                            let pkt: PacketContainerSync =
                                bytemuck::pod_read_unaligned(&buf[..168]);
                            if pkt.is_valid() {
                                route_container_sync(
                                    &socket,
                                    &mut rooms,
                                    &peer_to_room,
                                    src,
                                    &buf[..168],
                                    &pkt,
                                );
                            }
                        }
                    } else if packet_type == PACKET_TYPE_PROJECTILE_SYNC {
                        // Validate Packet 0x11 (56B) with strict Host-authoritative routing:
                        // - Spawn (1), State (2), Despawn (3): Host -> Clients (or unicast to
                        //   owner_id when Spawn has PROJECTILE_FLAG_IS_SNAPSHOT && owner_id in 1..=7).
                        //   Drop client-spoofed Spawn/State/Despawn.
                        // - SpawnRequest (4): Client -> unicast Host ONLY.
                        if len >= 56 {
                            let pkt: PacketProjectileSync =
                                bytemuck::pod_read_unaligned(&buf[..56]);
                            if pkt.is_valid() {
                                route_projectile_sync(
                                    &socket,
                                    &mut rooms,
                                    &peer_to_room,
                                    src,
                                    &buf[..56],
                                    &pkt,
                                );
                            }
                        }
                    } else if packet_type == PACKET_TYPE_COMBAT_EVENT {
                        // Validate Packet 0x12 (44B) with strict Host-authoritative routing:
                        // - AttackRequest (1): Client -> unicast Host ONLY.
                        // - DamageApply (2): Host -> unicast Client target_id ONLY.
                        // - PvpConfig (5): Host -> broadcast or unicast Client target_id.
                        // - VitalSync (3) & RespawnNotice (4): Client -> Host unicast ONLY;
                        //   Host -> all active Clients (excluding target_id if 1..=7).
                        if len >= 44 {
                            let pkt: PacketCombatEvent =
                                bytemuck::pod_read_unaligned(&buf[..44]);
                            if pkt.is_valid() {
                                route_combat_event(
                                    &socket,
                                    &mut rooms,
                                    &peer_to_room,
                                    src,
                                    &buf[..44],
                                    &pkt,
                                );
                            }
                        }
                    } else if packet_type == PACKET_TYPE_CREATURE_SYNC {
                        // Validate Packet 0x0C (64B) with strict Host-authoritative routing:
                        // - Spawn (1), State (2), Despawn (3), Event (4): Host -> Clients
                        //   (unicast to player_id when Spawn has CREATURE_FLAG_IS_SNAPSHOT && 1..=7).
                        //   Drop client-spoofed Spawn/State/Despawn/Event.
                        // - AttackRequest (5): Client -> unicast Host ONLY, forcing player_id = sender_id.
                        if len >= 64 {
                            let pkt: PacketCreatureSync =
                                bytemuck::pod_read_unaligned(&buf[..64]);
                            if pkt.is_valid() {
                                route_creature_sync(
                                    &socket,
                                    &mut rooms,
                                    &peer_to_room,
                                    src,
                                    &buf[..64],
                                    &pkt,
                                );
                            }
                        }
                    } else if packet_type == PACKET_TYPE_ROOM_SOCIAL {
                        // Validate Packet 0x0F (156B) with strict Host authority & unicast/broadcast isolation:
                        // - Client -> Host unicast ONLY: ChatMessage (1) [strips IsSystemMessage],
                        //   ProfileAnnounce (2), PlayerStateChunk (6) [forces target_id = 0]; forces sender_id.
                        // - Host -> Clients: KickPlayer (3), RoomClosing (4), TimeOfDayModeSync (5),
                        //   ChatMessage (1), ProfileAnnounce (2), PlayerStateChunk (6) [strictly unicast 1..=7].
                        if len >= 156 {
                            let pkt: PacketRoomSocial =
                                bytemuck::pod_read_unaligned(&buf[..156]);
                            if pkt.is_valid() {
                                route_room_social(
                                    &socket,
                                    &mut rooms,
                                    &peer_to_room,
                                    src,
                                    &buf[..156],
                                    &pkt,
                                );
                            }
                        }
                    } else if packet_type == PACKET_TYPE_WORLD_EVENT {
                        // Validate Packet 0x0E (36B) with authoritative routing:
                        // - ExplosionFx (1): Host -> all Clients only (drop client-spoofed).
                        // - ExplosionRequest (5): Client -> Host unicast only (never other clients).
                        // - FireIgnite (4): Host -> all Clients, or Client -> Host unicast only.
                        // - Other events (EatFood, ToolUse): forward_to_room_peers.
                        if len >= 36 {
                            let evt: PacketWorldEvent = bytemuck::pod_read_unaligned(&buf[..36]);
                            if evt.is_valid() {
                                match evt.event.event_type {
                                    WORLD_EVENT_EXPLOSION_FX => {
                                        let is_host = peer_to_room
                                            .get(&src)
                                            .and_then(|code| rooms.get(code))
                                            .map(|room| room.host_addr == src)
                                            .unwrap_or(false);
                                        if is_host {
                                            forward_to_room_peers(
                                                &socket,
                                                &mut rooms,
                                                &peer_to_room,
                                                src,
                                                &buf[..36],
                                            );
                                        }
                                    }
                                    WORLD_EVENT_EXPLOSION_REQUEST => {
                                        let now = Instant::now();
                                        if let Some(room) =
                                            lookup_room_mut(&mut rooms, &peer_to_room, src)
                                        {
                                            if room.host_addr != src && room.touch_client(src, now) {
                                                room.last_activity = now;
                                                let _ = socket.send_to(&buf[..36], room.host_addr);
                                            }
                                        }
                                    }
                                    WORLD_EVENT_FIRE_IGNITE => {
                                        let now = Instant::now();
                                        if let Some(room) =
                                            lookup_room_mut(&mut rooms, &peer_to_room, src)
                                        {
                                            if room.host_addr == src {
                                                room.last_activity = now;
                                                for client in room.active_client_addrs() {
                                                    let _ = socket.send_to(&buf[..36], client);
                                                }
                                            } else if room.touch_client(src, now) {
                                                room.last_activity = now;
                                                let _ = socket.send_to(&buf[..36], room.host_addr);
                                            }
                                        }
                                    }
                                    _ => {
                                        forward_to_room_peers(
                                            &socket,
                                            &mut rooms,
                                            &peer_to_room,
                                            src,
                                            &buf[..36],
                                        );
                                    }
                                }
                            }
                        }
                    } else {
                        // TRANSPARENT RELAY FALLBACK:
                        // If this is a game packet (0x01..=0x05, 0x08, 0x09, 0x0A), forward it directly to other room members!
                        forward_to_room_peers(&socket, &mut rooms, &peer_to_room, src, &buf[..len]);
                    }
                }
            }
            Err(ref e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                // Yield when no packets
            }
            Err(_) => {}
        }

        // Periodic pruning of inactive client slots (> 20s without traffic) without shifting other IDs
        if last_client_prune.elapsed() >= Duration::from_secs(5) {
            if let Some(cutoff) = Instant::now().checked_sub(CLIENT_SLOT_TTL) {
                cleanup_inactive_clients(&mut rooms, &mut peer_to_room, cutoff);
            }
            last_client_prune = Instant::now();
        }

        // Periodic cleanup of abandoned rooms (inactive for > 15 minutes) and expired rate-limit entries
        if last_cleanup.elapsed() >= Duration::from_secs(60) {
            let now = Instant::now();
            if let Some(cutoff) = now.checked_sub(Duration::from_secs(900)) {
                cleanup_expired_rooms(&mut rooms, &mut peer_to_room, &active_room_count, cutoff);
            }
            join_rate_limiter.prune(now);
            last_cleanup = now;
        }

        if !had_activity {
            thread::sleep(Duration::from_millis(1));
        }
    }
}

/// Routes `0x0D` SubChunkSync packets via O(1) lookup, unicasting when the host specifies `target_peer_id` in `1..=7`.
fn route_subchunk_sync(
    socket: &UdpSocket,
    rooms: &mut HashMap<[u8; 6], RoomSession>,
    peer_to_room: &HashMap<SocketAddr, [u8; 6]>,
    src: SocketAddr,
    data: &[u8],
    target_peer_id: u8,
) {
    let Some(room) = lookup_room_mut(rooms, peer_to_room, src) else {
        return;
    };
    if room.host_addr == src {
        room.last_activity = Instant::now();
        if (1..=7).contains(&target_peer_id) {
            if let Some(slot) = room.client_slots[(target_peer_id - 1) as usize] {
                let _ = socket.send_to(data, slot.addr);
            }
            return;
        }
        if target_peer_id == 0 {
            for client in room.active_client_addrs() {
                let _ = socket.send_to(data, client);
            }
            return;
        }
    }
    forward_to_room_peers(socket, rooms, peer_to_room, src, data);
}

/// Routes `0x0B` PacketItemDrop with strict Host authority and unicast/broadcast isolation.
fn route_item_drop(
    socket: &UdpSocket,
    rooms: &mut HashMap<[u8; 6], RoomSession>,
    peer_to_room: &HashMap<SocketAddr, [u8; 6]>,
    src: SocketAddr,
    data: &[u8],
    pkt: &PacketItemDrop,
) {
    let Some(room) = lookup_room_mut(rooms, peer_to_room, src) else {
        return;
    };
    let now = Instant::now();
    let action = pkt.event.action;

    if room.host_addr == src {
        // Host may only send Spawn (1), Despawn (2), or PickupGrant (5), with sender_id == 0.
        if pkt.sender_id() != 0 {
            return;
        }
        match action {
            PICKABLE_ACTION_SPAWN => {
                room.last_activity = now;
                let is_snapshot = (pkt.event.flags & PICKABLE_FLAG_IS_SNAPSHOT) != 0;
                let target_id = pkt.event.player_id;
                if is_snapshot && (1..=7).contains(&target_id) {
                    if let Some(slot) = room.client_slots[(target_id - 1) as usize] {
                        let _ = socket.send_to(data, slot.addr);
                    }
                } else {
                    for client in room.active_client_addrs() {
                        let _ = socket.send_to(data, client);
                    }
                }
            }
            PICKABLE_ACTION_DESPAWN => {
                room.last_activity = now;
                for client in room.active_client_addrs() {
                    let _ = socket.send_to(data, client);
                }
            }
            PICKABLE_ACTION_PICKUP_GRANT => {
                let target_id = pkt.event.player_id;
                if (1..=7).contains(&target_id) {
                    room.last_activity = now;
                    if let Some(slot) = room.client_slots[(target_id - 1) as usize] {
                        let _ = socket.send_to(data, slot.addr);
                    }
                }
            }
            _ => {}
        }
    } else if room.touch_client(src, now) {
        // Clients may only send DropRequest (3) or PickupRequest (4), unicast to Host only.
        if pkt.sender_id() == 0 {
            return;
        }
        if action == PICKABLE_ACTION_DROP_REQUEST || action == PICKABLE_ACTION_PICKUP_REQUEST {
            room.last_activity = now;
            let _ = socket.send_to(data, room.host_addr);
        }
    }
}

/// Routes `0x10` PacketContainerSync with strict Host authority and unicast/broadcast isolation.
fn route_container_sync(
    socket: &UdpSocket,
    rooms: &mut HashMap<[u8; 6], RoomSession>,
    peer_to_room: &HashMap<SocketAddr, [u8; 6]>,
    src: SocketAddr,
    data: &[u8],
    pkt: &PacketContainerSync,
) {
    let Some(room) = lookup_room_mut(rooms, peer_to_room, src) else {
        return;
    };
    let now = Instant::now();
    let action = pkt.data.action;

    if room.host_addr == src {
        // Host may only send FullSync (1) with sender_id == 0.
        if pkt.sender_id() != 0 || action != CONTAINER_ACTION_FULL_SYNC {
            return;
        }
        room.last_activity = now;
        let target_id = pkt.data.player_id;
        if (1..=7).contains(&target_id) {
            if let Some(slot) = room.client_slots[(target_id - 1) as usize] {
                let _ = socket.send_to(data, slot.addr);
            }
        } else if target_id == 0 {
            for client in room.active_client_addrs() {
                let _ = socket.send_to(data, client);
            }
        }
    } else if room.touch_client(src, now) {
        // Clients may only send SlotDeltaRequest (2), OpenQuery (3), or SignEditRequest (4), unicast to Host only.
        if pkt.sender_id() == 0 {
            return;
        }
        if matches!(
            action,
            CONTAINER_ACTION_SLOT_DELTA_REQUEST
                | CONTAINER_ACTION_OPEN_QUERY
                | CONTAINER_ACTION_SIGN_EDIT_REQUEST
        ) {
            room.last_activity = now;
            let _ = socket.send_to(data, room.host_addr);
        }
    }
}

/// Routes `0x11` PacketProjectileSync with strict Host authority and unicast/broadcast isolation.
fn route_projectile_sync(
    socket: &UdpSocket,
    rooms: &mut HashMap<[u8; 6], RoomSession>,
    peer_to_room: &HashMap<SocketAddr, [u8; 6]>,
    src: SocketAddr,
    data: &[u8],
    pkt: &PacketProjectileSync,
) {
    let Some(room) = lookup_room_mut(rooms, peer_to_room, src) else {
        return;
    };
    let now = Instant::now();
    let action = pkt.data.action;

    if room.host_addr == src {
        if pkt.sender_id() != 0 {
            return;
        }
        match action {
            PROJECTILE_ACTION_SPAWN => {
                room.last_activity = now;
                let is_snapshot = (pkt.data.flags & PROJECTILE_FLAG_IS_SNAPSHOT) != 0;
                let target_id = pkt.data.owner_id;
                if is_snapshot && (1..=7).contains(&target_id) {
                    if let Some(slot) = room.client_slots[(target_id - 1) as usize] {
                        let _ = socket.send_to(data, slot.addr);
                    }
                } else {
                    for client in room.active_client_addrs() {
                        let _ = socket.send_to(data, client);
                    }
                }
            }
            PROJECTILE_ACTION_STATE | PROJECTILE_ACTION_DESPAWN => {
                room.last_activity = now;
                for client in room.active_client_addrs() {
                    let _ = socket.send_to(data, client);
                }
            }
            _ => {}
        }
    } else if room.touch_client(src, now) {
        if pkt.sender_id() == 0 {
            return;
        }
        if action == PROJECTILE_ACTION_SPAWN_REQUEST {
            room.last_activity = now;
            let _ = socket.send_to(data, room.host_addr);
        }
    }
}

/// Routes `0x12` PacketCombatEvent with strict Host authority and unicast/broadcast isolation.
fn route_combat_event(
    socket: &UdpSocket,
    rooms: &mut HashMap<[u8; 6], RoomSession>,
    peer_to_room: &HashMap<SocketAddr, [u8; 6]>,
    src: SocketAddr,
    data: &[u8],
    pkt: &PacketCombatEvent,
) {
    let Some(room) = lookup_room_mut(rooms, peer_to_room, src) else {
        return;
    };
    let now = Instant::now();
    let action = pkt.data.action;

    if room.host_addr == src {
        if pkt.sender_id() != 0 {
            return;
        }
        match action {
            COMBAT_ACTION_DAMAGE_APPLY => {
                let target_id = pkt.data.target_id;
                if (1..=7).contains(&target_id) {
                    room.last_activity = now;
                    if let Some(slot) = room.client_slots[(target_id - 1) as usize] {
                        let _ = socket.send_to(data, slot.addr);
                    }
                }
            }
            COMBAT_ACTION_PVP_CONFIG => {
                room.last_activity = now;
                let target_id = pkt.data.target_id;
                if (1..=7).contains(&target_id) {
                    if let Some(slot) = room.client_slots[(target_id - 1) as usize] {
                        let _ = socket.send_to(data, slot.addr);
                    }
                } else {
                    for client in room.active_client_addrs() {
                        let _ = socket.send_to(data, client);
                    }
                }
            }
            COMBAT_ACTION_VITAL_SYNC | COMBAT_ACTION_RESPAWN_NOTICE => {
                room.last_activity = now;
                let exclude_id = if (1..=7).contains(&pkt.data.target_id) {
                    Some(pkt.data.target_id)
                } else {
                    None
                };
                for (idx, slot_opt) in room.client_slots.iter().enumerate() {
                    if let Some(slot) = slot_opt {
                        let slot_id = (idx + 1) as u8;
                        if Some(slot_id) != exclude_id {
                            let _ = socket.send_to(data, slot.addr);
                        }
                    }
                }
            }
            _ => {}
        }
    } else if room.touch_client(src, now) {
        if pkt.sender_id() == 0 {
            return;
        }
        if matches!(
            action,
            COMBAT_ACTION_ATTACK_REQUEST
                | COMBAT_ACTION_VITAL_SYNC
                | COMBAT_ACTION_RESPAWN_NOTICE
        ) {
            room.last_activity = now;
            let _ = socket.send_to(data, room.host_addr);
        }
    }
}

/// Routes `0x0C` PacketCreatureSync with strict Host authority and unicast/broadcast isolation.
fn route_creature_sync(
    socket: &UdpSocket,
    rooms: &mut HashMap<[u8; 6], RoomSession>,
    peer_to_room: &HashMap<SocketAddr, [u8; 6]>,
    src: SocketAddr,
    data: &[u8],
    pkt: &PacketCreatureSync,
) {
    let Some(room) = lookup_room_mut(rooms, peer_to_room, src) else {
        return;
    };
    let now = Instant::now();
    let action = pkt.data.action;

    if room.host_addr == src {
        if pkt.sender_id() != 0 {
            return;
        }
        match action {
            CREATURE_ACTION_SPAWN => {
                room.last_activity = now;
                let is_snapshot = (pkt.data.flags & CREATURE_FLAG_IS_SNAPSHOT) != 0;
                let target_id = pkt.data.player_id;
                if is_snapshot && (1..=7).contains(&target_id) {
                    if let Some(slot) = room.client_slots[(target_id - 1) as usize] {
                        let _ = socket.send_to(data, slot.addr);
                    }
                } else {
                    for client in room.active_client_addrs() {
                        let _ = socket.send_to(data, client);
                    }
                }
            }
            CREATURE_ACTION_STATE | CREATURE_ACTION_DESPAWN | CREATURE_ACTION_EVENT => {
                room.last_activity = now;
                for client in room.active_client_addrs() {
                    let _ = socket.send_to(data, client);
                }
            }
            _ => {}
        }
    } else if room.touch_client(src, now) {
        let sender_id = pkt.sender_id();
        if sender_id == 0 {
            return;
        }
        if action == CREATURE_ACTION_ATTACK_REQUEST {
            room.last_activity = now;
            let mut forwarded = *pkt;
            forwarded.data.player_id = sender_id;
            let _ = socket.send_to(bytemuck::bytes_of(&forwarded), room.host_addr);
        }
    }
}

/// Routes `0x0F` PacketRoomSocial with strict Host authority, anti-spoof sanitization,
/// and unicast/broadcast isolation.
fn route_room_social(
    socket: &UdpSocket,
    rooms: &mut HashMap<[u8; 6], RoomSession>,
    peer_to_room: &HashMap<SocketAddr, [u8; 6]>,
    src: SocketAddr,
    data: &[u8],
    pkt: &PacketRoomSocial,
) {
    let Some(room) = lookup_room_mut(rooms, peer_to_room, src) else {
        return;
    };
    let now = Instant::now();
    let action = pkt.data.action;

    if room.host_addr == src {
        if pkt.sender_id() != 0 {
            return;
        }
        match action {
            SOCIAL_ACTION_PLAYER_STATE_CHUNK => {
                let target_id = pkt.data.target_id;
                if (1..=7).contains(&target_id) {
                    room.last_activity = now;
                    if let Some(slot) = room.client_slots[(target_id - 1) as usize] {
                        let _ = socket.send_to(data, slot.addr);
                    }
                }
            }
            SOCIAL_ACTION_CHAT_MESSAGE
            | SOCIAL_ACTION_PROFILE_ANNOUNCE
            | SOCIAL_ACTION_KICK_PLAYER
            | SOCIAL_ACTION_ROOM_CLOSING
            | SOCIAL_ACTION_TIME_OF_DAY_MODE_SYNC => {
                room.last_activity = now;
                let target_id = pkt.data.target_id;
                if (1..=7).contains(&target_id) {
                    if let Some(slot) = room.client_slots[(target_id - 1) as usize] {
                        let _ = socket.send_to(data, slot.addr);
                    }
                } else if target_id == 255 || target_id == 0 {
                    for client in room.active_client_addrs() {
                        let _ = socket.send_to(data, client);
                    }
                }
            }
            _ => {}
        }
    } else if room.touch_client(src, now) {
        let sender_id = pkt.sender_id();
        if sender_id == 0 {
            return;
        }
        if matches!(
            action,
            SOCIAL_ACTION_CHAT_MESSAGE
                | SOCIAL_ACTION_PROFILE_ANNOUNCE
                | SOCIAL_ACTION_PLAYER_STATE_CHUNK
        ) {
            room.last_activity = now;
            let mut forwarded = *pkt;
            forwarded.data.sender_id = sender_id;
            if action == SOCIAL_ACTION_CHAT_MESSAGE {
                forwarded.data.flags &= !SOCIAL_FLAG_IS_SYSTEM_MESSAGE;
            } else if action == SOCIAL_ACTION_PLAYER_STATE_CHUNK {
                forwarded.data.target_id = 0;
            }
            let _ = socket.send_to(bytemuck::bytes_of(&forwarded), room.host_addr);
        }
    }
}

/// Routes `0x04` ACK packets via O(1) lookup:
/// - Client ACKs go only to the host.
/// - Host ACKs with `origin_sender_id` in `1..=7` are unicast ONLY to that client slot,
///   preventing cross-client false ACKs; `origin_sender_id == 0` broadcasts to active slots.
fn route_ack(
    socket: &UdpSocket,
    rooms: &mut HashMap<[u8; 6], RoomSession>,
    peer_to_room: &HashMap<SocketAddr, [u8; 6]>,
    src: SocketAddr,
    data: &[u8],
) {
    let Some(room) = lookup_room_mut(rooms, peer_to_room, src) else {
        return;
    };
    let now = Instant::now();
    if room.host_addr == src {
        room.last_activity = now;
        if data.len() >= 8 {
            let ack: PacketAck = bytemuck::pod_read_unaligned(&data[..8]);
            let (_, _, origin_sender_id, _) = ack.unpack();
            if (1..=7).contains(&origin_sender_id) {
                if let Some(slot) = room.client_slots[(origin_sender_id - 1) as usize] {
                    let _ = socket.send_to(data, slot.addr);
                }
                return;
            }
        }
        for client in room.active_client_addrs() {
            let _ = socket.send_to(data, client);
        }
    } else if room.touch_client(src, now) {
        room.last_activity = now;
        let _ = socket.send_to(data, room.host_addr);
    }
}

fn forward_to_room_peers(
    socket: &UdpSocket,
    rooms: &mut HashMap<[u8; 6], RoomSession>,
    peer_to_room: &HashMap<SocketAddr, [u8; 6]>,
    src: SocketAddr,
    data: &[u8],
) {
    let now = Instant::now();
    if let Some(room) = lookup_room_mut(rooms, peer_to_room, src) {
        if room.host_addr == src {
            room.last_activity = now;
            // Host -> All Clients
            for client in room.active_client_addrs() {
                let _ = socket.send_to(data, client);
            }
        } else if room.touch_client(src, now) {
            room.last_activity = now;
            // Client -> Host
            let _ = socket.send_to(data, room.host_addr);

            // Client -> Other Clients
            for client in room.active_client_addrs() {
                if client != src {
                    let _ = socket.send_to(data, client);
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::net_protocol::{
        PacketAck, PacketSubChunkSync, MAX_SUBCHUNK_PAYLOAD_LEN, PACKET_TYPE_ROOM_PEER_INFO,
        SUBCHUNK_ACK_FLAG,
    };

    fn make_host_register(room_code: [u8; 6], secret: u32) -> PacketRoomRegister {
        let mut reg = PacketRoomRegister::new(1, 0, room_code);
        reg.reserved = (secret & 0xFFFF) as u16;
        reg.padding = ((secret >> 16) & 0xFFFF) as u16;
        reg
    }

    fn bind_test_socket() -> UdpSocket {
        let sock = UdpSocket::bind("127.0.0.1:0").expect("test socket bind failed");
        sock.set_read_timeout(Some(Duration::from_secs(2))).unwrap();
        sock
    }

    fn assert_no_packet(sock: &UdpSocket, label: &str) {
        let mut buf = [0u8; 1500];
        sock.set_read_timeout(Some(Duration::from_millis(80)))
            .unwrap();
        match sock.recv_from(&mut buf) {
            Err(ref e)
                if matches!(
                    e.kind(),
                    std::io::ErrorKind::WouldBlock | std::io::ErrorKind::TimedOut
                ) => {}
            Ok((n, src)) => panic!("{label} unexpectedly received {n} bytes from {src}"),
            Err(e) => panic!("{label} recv failed unexpectedly: {e}"),
        }
        sock.set_read_timeout(Some(Duration::from_secs(2))).unwrap();
    }

    fn register_host(
        host_sock: &UdpSocket,
        relay_addr: SocketAddr,
        room_code: [u8; 6],
        secret: u32,
    ) {
        let reg = make_host_register(room_code, secret);
        host_sock
            .send_to(bytemuck::bytes_of(&reg), relay_addr)
            .unwrap();
        let mut recv_buf = [0u8; 1500];
        let (n, _) = host_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 20);
        let info: PacketRoomPeerInfo = bytemuck::pod_read_unaligned(&recv_buf[..20]);
        assert_eq!(info.packet_type, PACKET_TYPE_ROOM_PEER_INFO);
        assert_eq!(info.status, STATUS_MATCHED_DIRECT_P2P);
    }

    fn register_client(
        client_sock: &UdpSocket,
        host_sock: &UdpSocket,
        relay_addr: SocketAddr,
        room_code: [u8; 6],
    ) -> u8 {
        let reg = PacketRoomRegister::new(2, 0, room_code);
        client_sock
            .send_to(bytemuck::bytes_of(&reg), relay_addr)
            .unwrap();

        let mut recv_buf = [0u8; 1500];
        let (n, _) = client_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 20);
        let client_info: PacketRoomPeerInfo = bytemuck::pod_read_unaligned(&recv_buf[..20]);
        assert_eq!(client_info.packet_type, PACKET_TYPE_ROOM_PEER_INFO);
        assert_eq!(client_info.status, STATUS_MATCHED_DIRECT_P2P);

        let (n, _) = host_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 20);
        let host_info: PacketRoomPeerInfo = bytemuck::pod_read_unaligned(&recv_buf[..20]);
        assert_eq!(host_info.packet_type, PACKET_TYPE_ROOM_PEER_INFO);
        assert_eq!(host_info.status, STATUS_MATCHED_DIRECT_P2P);

        client_info.assigned_client_id
    }

    #[test]
    fn test_relay_routes_subchunk_sync_packets() {
        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));

        let host_sock = UdpSocket::bind("127.0.0.1:0").expect("host bind failed");
        let client_sock = UdpSocket::bind("127.0.0.1:0").expect("client bind failed");
        host_sock
            .set_read_timeout(Some(Duration::from_secs(2)))
            .unwrap();
        client_sock
            .set_read_timeout(Some(Duration::from_secs(2)))
            .unwrap();

        let room_code = *b"VXSYNC";
        let mut recv_buf = [0u8; 1500];

        // 1. Register Host and wait for PeerInfo confirmation
        let reg_host = PacketRoomRegister::new(1, 0, room_code);
        host_sock
            .send_to(bytemuck::bytes_of(&reg_host), relay_addr)
            .unwrap();
        let (n, _) = host_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 20);
        assert_eq!(recv_buf[3], PACKET_TYPE_ROOM_PEER_INFO);

        // 2. Register Client and drain PeerInfo notifications on both sockets
        let reg_client = PacketRoomRegister::new(2, 0, room_code);
        client_sock
            .send_to(bytemuck::bytes_of(&reg_client), relay_addr)
            .unwrap();
        let (n, _) = client_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 20);
        assert_eq!(recv_buf[3], PACKET_TYPE_ROOM_PEER_INFO);

        let (n, _) = host_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 20);
        assert_eq!(recv_buf[3], PACKET_TYPE_ROOM_PEER_INFO);

        // 3. Host sends 300B 0x0D packet (20B header + 280B payload) -> Client
        let payload_300: Vec<u8> = (0..280).map(|i| ((i * 7) & 0xFF) as u8).collect();
        let pkt_300 = PacketSubChunkSync::new(1, -4, 9, 3, 1, payload_300);
        let wire_300 = pkt_300.encode_wire();
        assert_eq!(wire_300.len(), 300);

        host_sock.send_to(&wire_300, relay_addr).unwrap();
        let (n, _) = client_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, wire_300.len());
        assert_eq!(&recv_buf[..n], wire_300.as_slice());

        // Client sends 0x04 ACK back -> Host
        let ack_1 = PacketAck::new(SUBCHUNK_ACK_FLAG | 1);
        client_sock
            .send_to(bytemuck::bytes_of(&ack_1), relay_addr)
            .unwrap();
        let (n, _) = host_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 8);
        assert_eq!(&recv_buf[..n], bytemuck::bytes_of(&ack_1));

        // 4. Host sends 1172B 0x0D packet (20B header + 1152B max payload) -> Client
        let payload_1172: Vec<u8> = (0..MAX_SUBCHUNK_PAYLOAD_LEN)
            .map(|i| ((i * 13 + 5) & 0xFF) as u8)
            .collect();
        let pkt_1172 = PacketSubChunkSync::new(2, 12, -33, 7, 2, payload_1172);
        let wire_1172 = pkt_1172.encode_wire();
        assert_eq!(wire_1172.len(), 1172);

        host_sock.send_to(&wire_1172, relay_addr).unwrap();
        let (n, _) = client_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, wire_1172.len());
        assert_eq!(&recv_buf[..n], wire_1172.as_slice());

        // Client sends 0x04 ACK back -> Host
        let ack_2 = PacketAck::new(SUBCHUNK_ACK_FLAG | 2);
        client_sock
            .send_to(bytemuck::bytes_of(&ack_2), relay_addr)
            .unwrap();
        let (n, _) = host_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 8);
        assert_eq!(&recv_buf[..n], bytemuck::bytes_of(&ack_2));

        relay.shutdown();
    }

    #[test]
    fn test_relay_unicasts_subchunk_sync_and_client_acks() {
        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));

        let host_sock = bind_test_socket();
        let c1_sock = bind_test_socket();
        let c2_sock = bind_test_socket();
        let c3_sock = bind_test_socket();
        let room_code = *b"UNI001";

        register_host(&host_sock, relay_addr, room_code, 0);
        assert_eq!(register_client(&c1_sock, &host_sock, relay_addr, room_code), 1);
        assert_eq!(register_client(&c2_sock, &host_sock, relay_addr, room_code), 2);
        assert_eq!(register_client(&c3_sock, &host_sock, relay_addr, room_code), 3);
        assert_eq!(relay.get_active_room_count(), 1);

        // Host sends 0x0D with target_peer_id = 2 ((2 << 4) | 1) -> ONLY c2 must receive it
        let pkt = PacketSubChunkSync::new(10, 1, 2, 3, (2 << 4) | 1, vec![0xAB; 64]);
        let wire = pkt.encode_wire();
        host_sock.send_to(&wire, relay_addr).unwrap();

        let mut recv_buf = [0u8; 1500];
        let (n, _) = c2_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, wire.len());
        assert_eq!(&recv_buf[..n], wire.as_slice());

        assert_no_packet(&c1_sock, "c1 during unicast 0x0D to peer 2");
        assert_no_packet(&c3_sock, "c3 during unicast 0x0D to peer 2");

        // c1 sends 0x04 ACK -> ONLY Host must receive it (never c2 or c3)
        let ack = PacketAck::new(SUBCHUNK_ACK_FLAG | 10);
        c1_sock
            .send_to(bytemuck::bytes_of(&ack), relay_addr)
            .unwrap();

        let (n, _) = host_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 8);
        assert_eq!(&recv_buf[..n], bytemuck::bytes_of(&ack));

        assert_no_packet(&c2_sock, "c2 during client 0x04 ACK");
        assert_no_packet(&c3_sock, "c3 during client 0x04 ACK");

        relay.shutdown();
    }

    #[test]
    fn test_relay_rejects_room_hijack_attempt() {
        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let mut recv_buf = [0u8; 1500];

        // Case 1: secret == 0 (unauthenticated IP/port takeover blocked)
        let room_zero = *b"HIJK00";
        let host_zero = bind_test_socket();
        let client_zero = bind_test_socket();
        let attacker = bind_test_socket();

        register_host(&host_zero, relay_addr, room_zero, 0);
        assert_eq!(register_client(&client_zero, &host_zero, relay_addr, room_zero), 1);

        // Attacker tries role=1 with secret=0 and bogus non-zero secret -> receives explicit STATUS_ROOM_CODE_CONFLICT
        for bogus_secret in [0u32, 0xDEAD_BEEF] {
            let hijack = make_host_register(room_zero, bogus_secret);
            attacker
                .send_to(bytemuck::bytes_of(&hijack), relay_addr)
                .unwrap();
            let (n, _) = attacker.recv_from(&mut recv_buf).unwrap();
            assert_eq!(n, 20);
            let resp: PacketRoomPeerInfo = bytemuck::pod_read_unaligned(&recv_buf[..20]);
            assert_eq!(resp.status, STATUS_ROOM_CODE_CONFLICT);
            assert_eq!(resp.room_code, room_zero);
        }

        // Legitimate host continues routing normally
        let wire_zero = PacketSubChunkSync::new(1, 0, 0, 0, 1, vec![0x5A; 32]).encode_wire();
        host_zero.send_to(&wire_zero, relay_addr).unwrap();
        let (n, _) = client_zero.recv_from(&mut recv_buf).unwrap();
        assert_eq!(&recv_buf[..n], wire_zero.as_slice());

        let ack_zero = PacketAck::new(SUBCHUNK_ACK_FLAG | 1);
        client_zero
            .send_to(bytemuck::bytes_of(&ack_zero), relay_addr)
            .unwrap();
        let (n, _) = host_zero.recv_from(&mut recv_buf).unwrap();
        assert_eq!(&recv_buf[..n], bytemuck::bytes_of(&ack_zero));
        assert_no_packet(&attacker, "attacker after legitimate client ACK (secret=0)");

        // Case 2: non-zero secret (wrong secret rejected; matching secret permits migration)
        let room_sec = *b"HIJK01";
        let secret = 0xCAFE_BABEu32;
        let host_sec = bind_test_socket();
        let client_sec = bind_test_socket();

        register_host(&host_sec, relay_addr, room_sec, secret);
        assert_eq!(register_client(&client_sec, &host_sec, relay_addr, room_sec), 1);
        assert_eq!(relay.get_active_room_count(), 2);

        for bogus_secret in [0u32, 0xDEAD_BEEF] {
            let hijack = make_host_register(room_sec, bogus_secret);
            attacker
                .send_to(bytemuck::bytes_of(&hijack), relay_addr)
                .unwrap();
            let (n, _) = attacker.recv_from(&mut recv_buf).unwrap();
            assert_eq!(n, 20);
            let resp: PacketRoomPeerInfo = bytemuck::pod_read_unaligned(&recv_buf[..20]);
            assert_eq!(resp.status, STATUS_ROOM_CODE_CONFLICT);
            assert_eq!(resp.room_code, room_sec);
        }

        let wire_sec = PacketSubChunkSync::new(2, 4, -8, 1, 1, vec![0x7C; 32]).encode_wire();
        host_sec.send_to(&wire_sec, relay_addr).unwrap();
        let (n, _) = client_sec.recv_from(&mut recv_buf).unwrap();
        assert_eq!(&recv_buf[..n], wire_sec.as_slice());

        let ack_sec = PacketAck::new(SUBCHUNK_ACK_FLAG | 2);
        client_sec
            .send_to(bytemuck::bytes_of(&ack_sec), relay_addr)
            .unwrap();
        let (n, _) = host_sec.recv_from(&mut recv_buf).unwrap();
        assert_eq!(&recv_buf[..n], bytemuck::bytes_of(&ack_sec));
        assert_no_packet(&attacker, "attacker after legitimate client ACK (non-zero secret)");

        // Legitimate host migration with matching non-zero secret updates host_addr & peer_to_room
        let migrated_host = bind_test_socket();
        register_host(&migrated_host, relay_addr, room_sec, secret);

        let ack_migrated = PacketAck::new(SUBCHUNK_ACK_FLAG | 3);
        client_sec
            .send_to(bytemuck::bytes_of(&ack_migrated), relay_addr)
            .unwrap();
        let (n, _) = migrated_host.recv_from(&mut recv_buf).unwrap();
        assert_eq!(&recv_buf[..n], bytemuck::bytes_of(&ack_migrated));
        assert_no_packet(&host_sec, "old host socket after legitimate migration");

        relay.shutdown();
    }

    #[test]
    fn test_cleanup_expired_rooms_clears_peer_to_room() {
        let base = Instant::now();
        let h1: SocketAddr = "127.0.0.1:41001".parse().unwrap();
        let c1: SocketAddr = "127.0.0.1:41002".parse().unwrap();
        let h2: SocketAddr = "127.0.0.1:41003".parse().unwrap();
        let c2: SocketAddr = "127.0.0.1:41004".parse().unwrap();
        let moved_client: SocketAddr = "127.0.0.1:41005".parse().unwrap();

        let code_exp = *b"EXP001";
        let code_act = *b"ACT002";

        let mut rooms = HashMap::new();
        let mut exp_slots = [None; MAX_ROOM_CLIENTS];
        exp_slots[0] = Some(ClientSlot { addr: c1, last_seen: base });
        exp_slots[1] = Some(ClientSlot { addr: moved_client, last_seen: base });
        rooms.insert(
            code_exp,
            RoomSession {
                room_code: code_exp,
                host_addr: h1,
                host_secret: 0,
                client_slots: exp_slots,
                last_activity: base,
                world_handshake: None,
            },
        );
        let mut act_slots = [None; MAX_ROOM_CLIENTS];
        act_slots[0] = Some(ClientSlot {
            addr: c2,
            last_seen: base + Duration::from_secs(950),
        });
        act_slots[1] = Some(ClientSlot {
            addr: moved_client,
            last_seen: base + Duration::from_secs(950),
        });
        rooms.insert(
            code_act,
            RoomSession {
                room_code: code_act,
                host_addr: h2,
                host_secret: 42,
                client_slots: act_slots,
                last_activity: base + Duration::from_secs(950),
                world_handshake: None,
            },
        );

        let mut peer_to_room = HashMap::new();
        peer_to_room.insert(h1, code_exp);
        peer_to_room.insert(c1, code_exp);
        peer_to_room.insert(h2, code_act);
        peer_to_room.insert(c2, code_act);
        peer_to_room.insert(moved_client, code_act);

        let active_room_count = AtomicUsize::new(2);
        let cutoff = base + Duration::from_secs(900);

        cleanup_expired_rooms(&mut rooms, &mut peer_to_room, &active_room_count, cutoff);

        assert_eq!(rooms.len(), 1);
        assert!(!rooms.contains_key(&code_exp));
        assert!(rooms.contains_key(&code_act));
        assert_eq!(active_room_count.load(Ordering::Relaxed), 1);
        assert!(!peer_to_room.contains_key(&h1));
        assert!(!peer_to_room.contains_key(&c1));
        assert_eq!(peer_to_room.get(&h2), Some(&code_act));
        assert_eq!(peer_to_room.get(&c2), Some(&code_act));
        assert_eq!(peer_to_room.get(&moved_client), Some(&code_act));
    }

    #[test]
    fn test_relay_unicasts_host_ack_by_origin_sender_no_false_ack() {
        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));

        let host_sock = bind_test_socket();
        let c1_sock = bind_test_socket();
        let c2_sock = bind_test_socket();
        let c3_sock = bind_test_socket();
        let room_code = *b"ACKUNI";

        register_host(&host_sock, relay_addr, room_code, 0x1234_5678);
        assert_eq!(register_client(&c1_sock, &host_sock, relay_addr, room_code), 1);
        assert_eq!(register_client(&c2_sock, &host_sock, relay_addr, room_code), 2);
        assert_eq!(register_client(&c3_sock, &host_sock, relay_addr, room_code), 3);

        // Host confirms Client 1's raw_seq=1 -> ONLY Client 1 must receive the ACK
        let ack_for_c1 = PacketAck::from_parts(false, 0, 1, 1);
        host_sock
            .send_to(bytemuck::bytes_of(&ack_for_c1), relay_addr)
            .unwrap();

        let mut recv_buf = [0u8; 1500];
        let (n, _) = c1_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 8);
        assert_eq!(&recv_buf[..n], bytemuck::bytes_of(&ack_for_c1));
        assert_no_packet(&c2_sock, "c2 must NOT receive Host ACK intended for c1");
        assert_no_packet(&c3_sock, "c3 must NOT receive Host ACK intended for c1");

        // Host confirms Client 2's raw_seq=1 -> ONLY Client 2 must receive the ACK
        let ack_for_c2 = PacketAck::from_parts(false, 0, 2, 1);
        host_sock
            .send_to(bytemuck::bytes_of(&ack_for_c2), relay_addr)
            .unwrap();

        let (n, _) = c2_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 8);
        assert_eq!(&recv_buf[..n], bytemuck::bytes_of(&ack_for_c2));
        assert_no_packet(&c1_sock, "c1 must NOT receive Host ACK intended for c2");
        assert_no_packet(&c3_sock, "c3 must NOT receive Host ACK intended for c2");

        relay.shutdown();
    }

    #[test]
    fn test_relay_fixed_slots_preserve_indices_and_reject_eighth_client() {
        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));

        let host1 = bind_test_socket();
        let host2 = bind_test_socket();
        let room1 = *b"SLOT01";
        let room2 = *b"SLOT02";

        register_host(&host1, relay_addr, room1, 0xAAAA_0001);
        register_host(&host2, relay_addr, room2, 0xAAAA_0002);

        let c1 = bind_test_socket();
        let c2 = bind_test_socket();
        assert_eq!(register_client(&c1, &host1, relay_addr, room1), 1);
        assert_eq!(register_client(&c2, &host1, relay_addr, room1), 2);

        // Client 1 switches to room2 -> frees slot 1 in room1 WITHOUT shifting Client 2 from slot 2
        assert_eq!(register_client(&c1, &host2, relay_addr, room2), 1);

        // Host1 sends unicast 0x0D targeting peer_id = 2 -> Client 2 MUST still receive it
        let pkt_p2 = PacketSubChunkSync::new(77, -7, -3, 4, (2 << 4) | 1, vec![0xCD; 24]);
        let wire_p2 = pkt_p2.encode_wire();
        host1.send_to(&wire_p2, relay_addr).unwrap();
        let mut recv_buf = [0u8; 1500];
        let (n, _) = c2.recv_from(&mut recv_buf).unwrap();
        assert_eq!(&recv_buf[..n], wire_p2.as_slice());
        assert_no_packet(&c1, "c1 moved to room2 and must not receive room1 packets");

        // New client joins room1 -> reclaims freed slot 1
        let c_new1 = bind_test_socket();
        assert_eq!(register_client(&c_new1, &host1, relay_addr, room1), 1);

        // Fill remaining slots 3..=7
        let mut extra_clients = Vec::new();
        for expected_id in 3u8..=7 {
            let sock = bind_test_socket();
            assert_eq!(register_client(&sock, &host1, relay_addr, room1), expected_id);
            extra_clients.push(sock);
        }

        // 8th client must be rejected cleanly with STATUS_ROOM_NOT_FOUND (never assigned id 8)
        let c8 = bind_test_socket();
        let reg8 = PacketRoomRegister::new(2, 0, room1);
        c8.send_to(bytemuck::bytes_of(&reg8), relay_addr).unwrap();
        let (n, _) = c8.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 20);
        let resp8: PacketRoomPeerInfo = bytemuck::pod_read_unaligned(&recv_buf[..20]);
        assert_eq!(resp8.status, STATUS_ROOM_NOT_FOUND);
        assert_eq!(resp8.assigned_client_id, 0);

        relay.shutdown();
    }

    #[test]
    fn test_relay_keepalive_does_not_redispatch_world_handshake() {
        use crate::ffi_types::WorldHandshakeFFI;

        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"KEEP09";

        let host_sock = bind_test_socket();
        let c1_sock = bind_test_socket();
        register_host(&host_sock, relay_addr, room_code, 0x1040_0001);

        let make_hs = |seed: i32, whole: f32, rem: f32, offset: f32| {
            let mut hs = WorldHandshakeFFI::new(seed, rem, 0, 0, -76.0, 66.0, -31.0, b"");
            hs.total_elapsed_whole = whole;
            hs.time_of_day_offset = offset;
            PacketWorldHandshake::new(hs)
        };

        // Host caches initial handshake (6545.17s)
        let hs_initial = make_hs(69453, 6545.0, 0.17, 16.887);
        host_sock
            .send_to(bytemuck::bytes_of(&hs_initial), relay_addr)
            .unwrap();
        thread::sleep(Duration::from_millis(20));

        // Out-of-order older handshake (6500.0s, same seed) MUST NOT regress Relay cache
        let hs_older = make_hs(69453, 6500.0, 0.0, 16.0);
        host_sock
            .send_to(bytemuck::bytes_of(&hs_older), relay_addr)
            .unwrap();
        thread::sleep(Duration::from_millis(20));

        // Initial client join -> receives PeerInfo (20B) + cached WorldHandshake (96B, 6545.17s)
        let reg_c1 = PacketRoomRegister::new(2, 0, room_code);
        c1_sock
            .send_to(bytemuck::bytes_of(&reg_c1), relay_addr)
            .unwrap();

        let mut recv_buf = [0u8; 1500];
        let mut got_peer_info = false;
        let mut got_handshake = None;
        for _ in 0..2 {
            let (n, _) = c1_sock.recv_from(&mut recv_buf).unwrap();
            if n == 20 && recv_buf[3] == PACKET_TYPE_ROOM_PEER_INFO {
                got_peer_info = true;
            } else if n == 96 && recv_buf[3] == PACKET_TYPE_WORLD_HANDSHAKE {
                let pkt: PacketWorldHandshake = bytemuck::pod_read_unaligned(&recv_buf[..96]);
                got_handshake = Some(pkt);
            }
        }
        assert!(got_peer_info, "Client must receive initial PeerInfo");
        let cached = got_handshake.expect("Client must receive initial cached WorldHandshake");
        assert_eq!(cached.handshake.total_elapsed_whole, 6545.0);
        assert!((cached.handshake.time_of_day_offset - 16.887).abs() < 1e-4);

        // Host receives PeerInfo for the new client
        let (n, _) = host_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 20);
        assert_eq!(recv_buf[3], PACKET_TYPE_ROOM_PEER_INFO);

        // Client sends periodic 5s keepalive 0x06 from the SAME socket address
        c1_sock
            .send_to(bytemuck::bytes_of(&reg_c1), relay_addr)
            .unwrap();

        // Client receives ONLY PeerInfo (20B) — NEVER a re-dispatched WorldHandshake (96B)
        let (n, _) = c1_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 20);
        assert_eq!(recv_buf[3], PACKET_TYPE_ROOM_PEER_INFO);
        assert_no_packet(
            &c1_sock,
            "Relay must NOT re-dispatch cached WorldHandshake on client keepalive 0x06",
        );

        // Host must NOT receive redundant PeerInfo signaling on client keepalive
        assert_no_packet(
            &host_sock,
            "Relay must NOT re-send PeerInfo to Host on existing client keepalive 0x06",
        );

        relay.shutdown();
    }

    #[test]
    fn test_relay_routes_world_event_packets() {
        use crate::ffi_types::{
            WorldEventFFI, WORLD_EVENT_EAT_FOOD, WORLD_EVENT_EXPLOSION_FX, WORLD_EVENT_TOOL_USE,
        };

        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"WEVT0E";

        let host_sock = bind_test_socket();
        let c1_sock = bind_test_socket();
        let c2_sock = bind_test_socket();

        register_host(&host_sock, relay_addr, room_code, 0x2026_000E);
        assert_eq!(register_client(&c1_sock, &host_sock, relay_addr, room_code), 1);
        assert_eq!(register_client(&c2_sock, &host_sock, relay_addr, room_code), 2);

        let mut recv_buf = [0u8; 1500];

        // 1. Host sends ExplosionFx (0x0E, 36B) -> BOTH Client 1 and Client 2 receive it
        let explosion = PacketWorldEvent::with_sender(
            0,
            1,
            WorldEventFFI {
                event_type: WORLD_EVENT_EXPLOSION_FX,
                player_id: 0,
                flags: 1,
                reserved: 0,
                x: 10.5,
                y: 64.0,
                z: -22.25,
                param_i32: 1,
                param_f32: 240.0,
                extra_u32: 0,
            },
        );
        let explosion_bytes = bytemuck::bytes_of(&explosion);
        assert_eq!(explosion_bytes.len(), 36);
        host_sock.send_to(explosion_bytes, relay_addr).unwrap();

        let (n1, _) = c1_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n1, 36);
        assert_eq!(&recv_buf[..n1], explosion_bytes);

        let (n2, _) = c2_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n2, 36);
        assert_eq!(&recv_buf[..n2], explosion_bytes);

        // 2. Client 1 sends EatFood / ToolUse -> Host and Client 2 receive it, Client 1 does not
        for (seq, ev_type, item_id) in [(1u32, WORLD_EVENT_EAT_FOOD, 169i32), (2u32, WORLD_EVENT_TOOL_USE, 38i32)] {
            let evt = PacketWorldEvent::with_sender(
                1,
                seq,
                WorldEventFFI {
                    event_type: ev_type,
                    player_id: 1,
                    flags: 0,
                    reserved: 0,
                    x: 4.0,
                    y: 65.0,
                    z: 8.0,
                    param_i32: item_id,
                    param_f32: 1.0,
                    extra_u32: 0,
                },
            );
            let bytes = bytemuck::bytes_of(&evt);
            c1_sock.send_to(bytes, relay_addr).unwrap();

            let (nh, _) = host_sock.recv_from(&mut recv_buf).unwrap();
            assert_eq!(nh, 36);
            assert_eq!(&recv_buf[..nh], bytes);

            let (nc2, _) = c2_sock.recv_from(&mut recv_buf).unwrap();
            assert_eq!(nc2, 36);
            assert_eq!(&recv_buf[..nc2], bytes);

            assert_no_packet(&c1_sock, "c1 must not receive self-echo from Relay");
        }

        // 3. Client 1 spoofing ExplosionFx -> Relay drops it (neither Host nor Client 2 receives it)
        let spoofed = PacketWorldEvent::with_sender(
            0,
            99,
            WorldEventFFI {
                event_type: WORLD_EVENT_EXPLOSION_FX,
                player_id: 0,
                flags: 1,
                reserved: 0,
                x: 0.0,
                y: 64.0,
                z: 0.0,
                param_i32: 1,
                param_f32: 500.0,
                extra_u32: 0,
            },
        );
        c1_sock
            .send_to(bytemuck::bytes_of(&spoofed), relay_addr)
            .unwrap();
        assert_no_packet(&host_sock, "Host must not receive spoofed client ExplosionFx via Relay");
        assert_no_packet(&c2_sock, "Client 2 must not receive spoofed client ExplosionFx via Relay");

        // 4. Client 1 sends ExplosionRequest (5) -> unicast ONLY to Host, NEVER to Client 2
        let exp_req = PacketWorldEvent::with_sender(
            1,
            100,
            WorldEventFFI {
                event_type: WORLD_EVENT_EXPLOSION_REQUEST,
                player_id: 1,
                flags: 1,
                reserved: 0,
                x: 20.5,
                y: 65.5,
                z: -10.5,
                param_i32: 0,
                param_f32: 200.0,
                extra_u32: 0,
            },
        );
        let exp_req_bytes = bytemuck::bytes_of(&exp_req);
        c1_sock.send_to(exp_req_bytes, relay_addr).unwrap();
        let (nh, _) = host_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(nh, 36);
        assert_eq!(&recv_buf[..nh], exp_req_bytes);
        assert_no_packet(&c2_sock, "Client 2 must NEVER receive Client 1 ExplosionRequest via Relay");

        // 5. Client 1 sends FireIgnite (4) -> unicast ONLY to Host, NEVER to Client 2
        let client_fire = PacketWorldEvent::with_sender(
            1,
            101,
            WorldEventFFI {
                event_type: WORLD_EVENT_FIRE_IGNITE,
                player_id: 1,
                flags: 1,
                reserved: 0,
                x: 22.5,
                y: 66.5,
                z: -11.5,
                param_i32: 104,
                param_f32: 1.0,
                extra_u32: 0,
            },
        );
        let client_fire_bytes = bytemuck::bytes_of(&client_fire);
        c1_sock.send_to(client_fire_bytes, relay_addr).unwrap();
        let (nh, _) = host_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(nh, 36);
        assert_eq!(&recv_buf[..nh], client_fire_bytes);
        assert_no_packet(&c2_sock, "Client 2 must NEVER receive Client 1 FireIgnite via Relay");

        // 6. Host sends authoritative FireIgnite (4) -> broadcast to BOTH Client 1 and Client 2
        let host_fire = PacketWorldEvent::with_sender(
            0,
            102,
            WorldEventFFI {
                event_type: WORLD_EVENT_FIRE_IGNITE,
                player_id: 0,
                flags: 0,
                reserved: 0,
                x: 22.5,
                y: 67.5,
                z: -11.5,
                param_i32: 104,
                param_f32: 1.0,
                extra_u32: 0,
            },
        );
        let host_fire_bytes = bytemuck::bytes_of(&host_fire);
        host_sock.send_to(host_fire_bytes, relay_addr).unwrap();
        let (n1, _) = c1_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n1, 36);
        assert_eq!(&recv_buf[..n1], host_fire_bytes);
        let (n2, _) = c2_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n2, 36);
        assert_eq!(&recv_buf[..n2], host_fire_bytes);

        relay.shutdown();
    }

    #[test]
    fn test_relay_routes_item_drop_0x0b_authority_and_unicast() {
        use crate::ffi_types::{
            PickableEventFFI, PICKABLE_ACTION_DESPAWN, PICKABLE_ACTION_DROP_REQUEST,
            PICKABLE_ACTION_PICKUP_GRANT, PICKABLE_ACTION_PICKUP_REQUEST, PICKABLE_ACTION_SPAWN,
            PICKABLE_FLAG_IS_SNAPSHOT, PICKABLE_FLAG_PLAY_PICKUP_SOUND,
        };

        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"PK0B12";

        let host_sock = bind_test_socket();
        let c1_sock = bind_test_socket();
        let c2_sock = bind_test_socket();

        register_host(&host_sock, relay_addr, room_code, 0xCAFE_1201);
        let id1 = register_client(&c1_sock, &host_sock, relay_addr, room_code);
        let id2 = register_client(&c2_sock, &host_sock, relay_addr, room_code);
        assert_eq!(id1, 1);
        assert_eq!(id2, 2);

        let mut recv_buf = [0u8; 1500];
        let base_evt = PickableEventFFI {
            action: PICKABLE_ACTION_SPAWN,
            player_id: 0,
            flags: 0,
            reserved: 0,
            net_id: 101,
            item_value: 21,
            item_count: 5,
            x: 12.5,
            y: 65.0,
            z: -8.5,
            vx: 0.5,
            vy: 1.0,
            vz: -0.25,
        };

        // 1. Host broadcast Spawn (1) -> reaches BOTH Client 1 and Client 2
        let spawn_bcast = PacketItemDrop::with_sender(0, 1, base_evt);
        let bytes = bytemuck::bytes_of(&spawn_bcast);
        host_sock.send_to(bytes, relay_addr).unwrap();
        let (n1, _) = c1_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n1, 48);
        assert_eq!(&recv_buf[..n1], bytes);
        let (n2, _) = c2_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n2, 48);
        assert_eq!(&recv_buf[..n2], bytes);

        // 2. Host unicast snapshot Spawn (1, is_snapshot=true, player_id=2) -> ONLY Client 2
        let snap_pkt = PacketItemDrop::with_sender(
            0,
            2,
            PickableEventFFI {
                action: PICKABLE_ACTION_SPAWN,
                player_id: 2,
                flags: PICKABLE_FLAG_IS_SNAPSHOT,
                net_id: 102,
                ..base_evt
            },
        );
        let snap_bytes = bytemuck::bytes_of(&snap_pkt);
        host_sock.send_to(snap_bytes, relay_addr).unwrap();
        let (n2, _) = c2_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n2, 48);
        assert_eq!(&recv_buf[..n2], snap_bytes);
        assert_no_packet(&c1_sock, "Client 1 must NOT receive Client 2 snapshot Spawn");

        // 3. Host PickupGrant (5, player_id=1) -> unicast ONLY to Client 1, NEVER Client 2
        let grant_pkt = PacketItemDrop::with_sender(
            0,
            3,
            PickableEventFFI {
                action: PICKABLE_ACTION_PICKUP_GRANT,
                player_id: 1,
                flags: PICKABLE_FLAG_PLAY_PICKUP_SOUND,
                net_id: 101,
                ..base_evt
            },
        );
        let grant_bytes = bytemuck::bytes_of(&grant_pkt);
        host_sock.send_to(grant_bytes, relay_addr).unwrap();
        let (n1, _) = c1_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n1, 48);
        assert_eq!(&recv_buf[..n1], grant_bytes);
        assert_no_packet(&c2_sock, "Client 2 must NEVER receive Client 1 PickupGrant");

        // 4. Host Despawn (2) -> broadcast to BOTH Clients
        let despawn_pkt = PacketItemDrop::with_sender(
            0,
            4,
            PickableEventFFI {
                action: PICKABLE_ACTION_DESPAWN,
                player_id: 0,
                net_id: 101,
                ..base_evt
            },
        );
        let despawn_bytes = bytemuck::bytes_of(&despawn_pkt);
        host_sock.send_to(despawn_bytes, relay_addr).unwrap();
        let (n1, _) = c1_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(&recv_buf[..n1], despawn_bytes);
        let (n2, _) = c2_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(&recv_buf[..n2], despawn_bytes);

        // 5. Client 1 DropRequest (3) and PickupRequest (4) -> unicast ONLY to Host, NEVER Client 2
        for (seq, action) in [
            (10, PICKABLE_ACTION_DROP_REQUEST),
            (11, PICKABLE_ACTION_PICKUP_REQUEST),
        ] {
            let req = PacketItemDrop::with_sender(
                1,
                seq,
                PickableEventFFI {
                    action,
                    player_id: 1,
                    net_id: 102,
                    ..base_evt
                },
            );
            let req_bytes = bytemuck::bytes_of(&req);
            c1_sock.send_to(req_bytes, relay_addr).unwrap();
            let (nh, _) = host_sock.recv_from(&mut recv_buf).unwrap();
            assert_eq!(nh, 48);
            assert_eq!(&recv_buf[..nh], req_bytes);
            assert_no_packet(&c2_sock, "Client 2 must NEVER receive Client 1 Drop/PickupRequest");
        }

        // 6. Client 1 spoofing Spawn (1), Despawn (2), PickupGrant (5) -> ALL dropped by Relay
        for (seq, spoof_sender, action) in [
            (20, 0, PICKABLE_ACTION_SPAWN),
            (21, 1, PICKABLE_ACTION_SPAWN),
            (22, 0, PICKABLE_ACTION_DESPAWN),
            (23, 0, PICKABLE_ACTION_PICKUP_GRANT),
        ] {
            let spoof = PacketItemDrop::with_sender(
                spoof_sender,
                seq,
                PickableEventFFI {
                    action,
                    player_id: 2,
                    net_id: 999,
                    ..base_evt
                },
            );
            c1_sock
                .send_to(bytemuck::bytes_of(&spoof), relay_addr)
                .unwrap();
        }
        assert_no_packet(&host_sock, "Host must drop client-spoofed Spawn/Despawn/Grant");
        assert_no_packet(&c2_sock, "Client 2 must drop client-spoofed Spawn/Despawn/Grant");

        relay.shutdown();
    }

    #[test]
    fn test_relay_routes_container_sync_0x10_authority_and_unicast() {
        use crate::ffi_types::{
            ContainerSyncFFI, CONTAINER_ACTION_FULL_SYNC, CONTAINER_ACTION_OPEN_QUERY,
            CONTAINER_ACTION_SIGN_EDIT_REQUEST, CONTAINER_ACTION_SLOT_DELTA_REQUEST,
            CONTAINER_ENTITY_CHEST, CONTAINER_FLAG_FORCE_REVERT, CONTAINER_FLAG_IS_SNAPSHOT,
        };
        use crate::net_protocol::PacketContainerSync;

        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"SC10CT";

        let host_sock = bind_test_socket();
        let c1_sock = bind_test_socket();
        let c2_sock = bind_test_socket();

        register_host(&host_sock, relay_addr, room_code, 0x1010_2020);
        let id1 = register_client(&c1_sock, &host_sock, relay_addr, room_code);
        let id2 = register_client(&c2_sock, &host_sock, relay_addr, room_code);
        assert_eq!(id1, 1);
        assert_eq!(id2, 2);

        let mut recv_buf = [0u8; 1500];
        let base_data = ContainerSyncFFI {
            action: CONTAINER_ACTION_FULL_SYNC,
            entity_type: CONTAINER_ENTITY_CHEST,
            player_id: 0,
            flags: 0,
            x: 12,
            y: 65,
            z: -8,
            progress: 0.0,
            heat_level: 0.0,
            fuel_remaining: 0.0,
            slot_count: 16,
            op_slot: 0,
            op_reserved: 0,
            slot_values: [0; 16],
            slot_counts: [0; 16],
        };

        // 1. Host broadcast FullSync (player_id == 0) -> reaches BOTH Client 1 and Client 2
        let bcast = PacketContainerSync::with_sender(0, 1, base_data);
        let bytes = bytemuck::bytes_of(&bcast);
        host_sock.send_to(bytes, relay_addr).unwrap();
        let (n1, _) = c1_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n1, 168);
        assert_eq!(&recv_buf[..n1], bytes);
        let (n2, _) = c2_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n2, 168);
        assert_eq!(&recv_buf[..n2], bytes);

        // 2. Host unicast snapshot/revert FullSync (player_id == 2) -> ONLY Client 2
        let uni = PacketContainerSync::with_sender(
            0,
            2,
            ContainerSyncFFI {
                player_id: 2,
                flags: CONTAINER_FLAG_IS_SNAPSHOT | CONTAINER_FLAG_FORCE_REVERT,
                ..base_data
            },
        );
        let uni_bytes = bytemuck::bytes_of(&uni);
        host_sock.send_to(uni_bytes, relay_addr).unwrap();
        let (n2, _) = c2_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n2, 168);
        assert_eq!(&recv_buf[..n2], uni_bytes);
        assert_no_packet(&c1_sock, "Client 1 must NOT receive Client 2 unicast FullSync");

        // 3. Client 1 SlotDeltaRequest / OpenQuery / SignEditRequest -> unicast ONLY to Host
        for (seq, action) in [
            (10, CONTAINER_ACTION_SLOT_DELTA_REQUEST),
            (11, CONTAINER_ACTION_OPEN_QUERY),
            (12, CONTAINER_ACTION_SIGN_EDIT_REQUEST),
        ] {
            let req = PacketContainerSync::with_sender(
                1,
                seq,
                ContainerSyncFFI {
                    action,
                    player_id: 1,
                    ..base_data
                },
            );
            let req_bytes = bytemuck::bytes_of(&req);
            c1_sock.send_to(req_bytes, relay_addr).unwrap();
            let (nh, _) = host_sock.recv_from(&mut recv_buf).unwrap();
            assert_eq!(nh, 168);
            assert_eq!(&recv_buf[..nh], req_bytes);
            assert_no_packet(&c2_sock, "Client 2 must NEVER receive Client 1 0x10 requests");
        }

        // 4. Client 1 spoofing FullSync (1) -> dropped by Relay
        for (seq, spoof_sender) in [(20, 0u8), (21, 1u8)] {
            let spoof = PacketContainerSync::with_sender(
                spoof_sender,
                seq,
                ContainerSyncFFI {
                    action: CONTAINER_ACTION_FULL_SYNC,
                    player_id: 0,
                    ..base_data
                },
            );
            c1_sock
                .send_to(bytemuck::bytes_of(&spoof), relay_addr)
                .unwrap();
        }
        assert_no_packet(&host_sock, "Host must drop client-spoofed FullSync");
        assert_no_packet(&c2_sock, "Client 2 must drop client-spoofed FullSync");

        relay.shutdown();
    }

    #[test]
    fn test_relay_routes_projectile_0x11_and_combat_0x12_authority() {
        use crate::ffi_types::{
            CombatEventFFI, ProjectileSyncFFI, COMBAT_ACTION_ATTACK_REQUEST,
            COMBAT_ACTION_DAMAGE_APPLY, COMBAT_ACTION_PVP_CONFIG, COMBAT_ACTION_RESPAWN_NOTICE,
            COMBAT_ACTION_VITAL_SYNC, COMBAT_FLAG_PVP_ENABLED, PROJECTILE_ACTION_DESPAWN,
            PROJECTILE_ACTION_SPAWN, PROJECTILE_ACTION_SPAWN_REQUEST, PROJECTILE_ACTION_STATE,
            PROJECTILE_FLAG_IS_SNAPSHOT,
        };
        use crate::net_protocol::{PacketCombatEvent, PacketProjectileSync};

        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"SC1112";

        let host_sock = bind_test_socket();
        let c1_sock = bind_test_socket();
        let c2_sock = bind_test_socket();

        register_host(&host_sock, relay_addr, room_code, 0x1112_3344);
        assert_eq!(register_client(&c1_sock, &host_sock, relay_addr, room_code), 1);
        assert_eq!(register_client(&c2_sock, &host_sock, relay_addr, room_code), 2);

        let mut recv_buf = [0u8; 1500];
        let base_proj = ProjectileSyncFFI {
            action: PROJECTILE_ACTION_SPAWN,
            owner_id: 0,
            flags: 0,
            reserved: 0,
            net_id: 77,
            item_value: 228,
            x: 1.0,
            y: 65.0,
            z: 2.0,
            vx: 10.0,
            vy: 2.0,
            vz: -5.0,
            avx: 0.0,
            avy: 1.0,
            avz: 0.0,
        };

        // 1. 0x11 Host Spawn broadcast -> both Clients
        let p_spawn = PacketProjectileSync::with_sender(0, 1, base_proj);
        host_sock.send_to(bytemuck::bytes_of(&p_spawn), relay_addr).unwrap();
        let (n1, _) = c1_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n1, 56);
        let (n2, _) = c2_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n2, 56);

        // 2. 0x11 Host snapshot unicast -> ONLY Client 2
        let p_snap = PacketProjectileSync::with_sender(
            0,
            2,
            ProjectileSyncFFI {
                owner_id: 2,
                flags: PROJECTILE_FLAG_IS_SNAPSHOT,
                ..base_proj
            },
        );
        host_sock.send_to(bytemuck::bytes_of(&p_snap), relay_addr).unwrap();
        let (n2, _) = c2_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n2, 56);
        assert_no_packet(&c1_sock, "Client 1 must not receive Client 2 projectile snapshot");

        // 3. 0x11 Client 1 SpawnRequest -> unicast Host ONLY
        let p_req = PacketProjectileSync::with_sender(
            1,
            3,
            ProjectileSyncFFI {
                action: PROJECTILE_ACTION_SPAWN_REQUEST,
                net_id: 0,
                ..base_proj
            },
        );
        c1_sock.send_to(bytemuck::bytes_of(&p_req), relay_addr).unwrap();
        let (nh, _) = host_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(nh, 56);
        assert_no_packet(&c2_sock, "Client 2 must never receive Client 1 SpawnRequest");

        // 4. 0x11 Client 1 spoofed Spawn/State/Despawn -> dropped
        for (seq, action) in [
            (4, PROJECTILE_ACTION_SPAWN),
            (5, PROJECTILE_ACTION_STATE),
            (6, PROJECTILE_ACTION_DESPAWN),
        ] {
            let spoof = PacketProjectileSync::with_sender(
                0,
                seq,
                ProjectileSyncFFI {
                    action,
                    ..base_proj
                },
            );
            c1_sock.send_to(bytemuck::bytes_of(&spoof), relay_addr).unwrap();
        }
        assert_no_packet(&host_sock, "Host must drop client-spoofed 0x11 Spawn/State/Despawn");
        assert_no_packet(&c2_sock, "Client 2 must drop client-spoofed 0x11 Spawn/State/Despawn");

        // 5. 0x12 Client 1 AttackRequest -> unicast Host ONLY
        let base_combat = CombatEventFFI {
            action: COMBAT_ACTION_ATTACK_REQUEST,
            attacker_id: 1,
            target_id: 2,
            flags: 0,
            amount: 4.0,
            item_value: 100,
            x: 5.0,
            y: 65.0,
            z: 6.0,
            ix: 1.0,
            iy: 0.5,
            iz: 0.0,
        };
        let c_atk = PacketCombatEvent::with_sender(1, 10, base_combat);
        c1_sock.send_to(bytemuck::bytes_of(&c_atk), relay_addr).unwrap();
        let (nh, _) = host_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(nh, 44);
        assert_no_packet(&c2_sock, "Client 2 must never receive Client 1 AttackRequest");

        // 6. 0x12 Host DamageApply -> unicast Client 2 ONLY
        let c_dmg = PacketCombatEvent::with_sender(
            0,
            11,
            CombatEventFFI {
                action: COMBAT_ACTION_DAMAGE_APPLY,
                attacker_id: 1,
                target_id: 2,
                amount: 0.25,
                ..base_combat
            },
        );
        host_sock.send_to(bytemuck::bytes_of(&c_dmg), relay_addr).unwrap();
        let (n2, _) = c2_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n2, 44);
        assert_no_packet(&c1_sock, "Client 1 must never receive Client 2 DamageApply");

        // 7. 0x12 Host PvpConfig broadcast -> both Clients
        let c_pvp = PacketCombatEvent::with_sender(
            0,
            12,
            CombatEventFFI {
                action: COMBAT_ACTION_PVP_CONFIG,
                attacker_id: 0,
                target_id: 255,
                flags: COMBAT_FLAG_PVP_ENABLED,
                ..base_combat
            },
        );
        host_sock.send_to(bytemuck::bytes_of(&c_pvp), relay_addr).unwrap();
        assert_eq!(c1_sock.recv_from(&mut recv_buf).unwrap().0, 44);
        assert_eq!(c2_sock.recv_from(&mut recv_buf).unwrap().0, 44);

        // 8. 0x12 Host re-broadcast VitalSync for Client 1 -> reaches ONLY Client 2 (excludes target_id=1)
        let c_vital = PacketCombatEvent::with_sender(
            0,
            13,
            CombatEventFFI {
                action: COMBAT_ACTION_VITAL_SYNC,
                attacker_id: 0,
                target_id: 1,
                amount: 0.5,
                ..base_combat
            },
        );
        host_sock.send_to(bytemuck::bytes_of(&c_vital), relay_addr).unwrap();
        assert_eq!(c2_sock.recv_from(&mut recv_buf).unwrap().0, 44);
        assert_no_packet(&c1_sock, "Client 1 must not receive echo of its own Host-relayed VitalSync");

        // 9. 0x12 Client 1 RespawnNotice -> unicast Host ONLY
        let c_resp = PacketCombatEvent::with_sender(
            1,
            14,
            CombatEventFFI {
                action: COMBAT_ACTION_RESPAWN_NOTICE,
                ..base_combat
            },
        );
        c1_sock.send_to(bytemuck::bytes_of(&c_resp), relay_addr).unwrap();
        assert_eq!(host_sock.recv_from(&mut recv_buf).unwrap().0, 44);
        assert_no_packet(&c2_sock, "Client 2 must not receive raw Client 1 RespawnNotice before Host");

        // 10. 0x12 Client 1 spoofed DamageApply & PvpConfig -> dropped
        for (seq, action) in [
            (20, COMBAT_ACTION_DAMAGE_APPLY),
            (21, COMBAT_ACTION_PVP_CONFIG),
        ] {
            let spoof = PacketCombatEvent::with_sender(
                0,
                seq,
                CombatEventFFI {
                    action,
                    target_id: 2,
                    ..base_combat
                },
            );
            c1_sock.send_to(bytemuck::bytes_of(&spoof), relay_addr).unwrap();
        }
        assert_no_packet(&host_sock, "Host must drop client-spoofed DamageApply/PvpConfig");
        assert_no_packet(&c2_sock, "Client 2 must drop client-spoofed DamageApply/PvpConfig");

        relay.shutdown();
    }

    #[test]
    fn test_relay_routes_creature_0x0c_authority() {
        use crate::ffi_types::{
            CreatureSyncFFI, CREATURE_ACTION_ATTACK_REQUEST, CREATURE_ACTION_DESPAWN,
            CREATURE_ACTION_EVENT, CREATURE_ACTION_SPAWN, CREATURE_ACTION_STATE,
            CREATURE_FLAG_IS_HURT, CREATURE_FLAG_IS_SNAPSHOT, CREATURE_SOUND_PAIN,
        };
        use crate::net_protocol::PacketCreatureSync;

        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"SC0CFA";

        let host_sock = bind_test_socket();
        let c1_sock = bind_test_socket();
        let c2_sock = bind_test_socket();

        register_host(&host_sock, relay_addr, room_code, 0x0C0C_1234);
        assert_eq!(register_client(&c1_sock, &host_sock, relay_addr, room_code), 1);
        assert_eq!(register_client(&c2_sock, &host_sock, relay_addr, room_code), 2);

        let mut recv_buf = [0u8; 1500];
        let base_mob = CreatureSyncFFI {
            action: CREATURE_ACTION_SPAWN,
            player_id: 0,
            flags: 0,
            health_u8: 255,
            net_id: 101,
            template_hash_lo: 0xAAAA_BBBB,
            template_hash_hi: 0xCCCC_DDDD,
            x: 10.0,
            y: 66.0,
            z: -15.0,
            vx: 1.0,
            vy: 0.0,
            vz: 2.0,
            yaw: 0.5,
            pitch: 0.0,
            param_f32: 1.0,
            param_i32: 0,
        };

        // 1. Host broadcast Spawn / State / Event / Despawn -> BOTH Clients
        for (seq, action) in [
            (1, CREATURE_ACTION_SPAWN),
            (2, CREATURE_ACTION_STATE),
            (3, CREATURE_ACTION_EVENT),
            (4, CREATURE_ACTION_DESPAWN),
        ] {
            let pkt = PacketCreatureSync::with_sender(
                0,
                seq,
                CreatureSyncFFI {
                    action,
                    flags: if action == CREATURE_ACTION_EVENT {
                        CREATURE_FLAG_IS_HURT
                    } else {
                        0
                    },
                    param_i32: if action == CREATURE_ACTION_EVENT {
                        CREATURE_SOUND_PAIN
                    } else {
                        0
                    },
                    ..base_mob
                },
            );
            host_sock
                .send_to(bytemuck::bytes_of(&pkt), relay_addr)
                .unwrap();
            assert_eq!(c1_sock.recv_from(&mut recv_buf).unwrap().0, 64);
            assert_eq!(c2_sock.recv_from(&mut recv_buf).unwrap().0, 64);
        }

        // 2. Host Spawn with IsSnapshot + player_id=2 -> ONLY Client 2
        let snap = PacketCreatureSync::with_sender(
            0,
            5,
            CreatureSyncFFI {
                action: CREATURE_ACTION_SPAWN,
                player_id: 2,
                flags: CREATURE_FLAG_IS_SNAPSHOT,
                ..base_mob
            },
        );
        host_sock
            .send_to(bytemuck::bytes_of(&snap), relay_addr)
            .unwrap();
        assert_eq!(c2_sock.recv_from(&mut recv_buf).unwrap().0, 64);
        assert_no_packet(&c1_sock, "Client 1 must NOT receive Client 2 creature snapshot");

        // 3. Client 1 AttackRequest (even with tampered player_id=7) -> Host ONLY, player_id forced to 1
        let mut atk = PacketCreatureSync::with_sender(
            1,
            10,
            CreatureSyncFFI {
                action: CREATURE_ACTION_ATTACK_REQUEST,
                player_id: 7,
                param_f32: 6.0,
                param_i32: 120,
                ..base_mob
            },
        );
        atk.data.player_id = 7; // simulate wire tampering
        c1_sock
            .send_to(bytemuck::bytes_of(&atk), relay_addr)
            .unwrap();
        let (nh, _) = host_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(nh, 64);
        let received: PacketCreatureSync = bytemuck::pod_read_unaligned(&recv_buf[..64]);
        assert_eq!(received.data.action, CREATURE_ACTION_ATTACK_REQUEST);
        assert_eq!(
            received.data.player_id, 1,
            "Relay must force AttackRequest player_id = sender_id"
        );
        assert_no_packet(&c2_sock, "Client 2 must NEVER receive Client 1 AttackRequest");

        // 4. Client 1 spoofed Spawn / State / Despawn / Event -> dropped
        for (seq, action) in [
            (20, CREATURE_ACTION_SPAWN),
            (21, CREATURE_ACTION_STATE),
            (22, CREATURE_ACTION_DESPAWN),
            (23, CREATURE_ACTION_EVENT),
        ] {
            for spoof_sender in [0u8, 1u8] {
                let spoof = PacketCreatureSync::with_sender(
                    spoof_sender,
                    seq,
                    CreatureSyncFFI { action, ..base_mob },
                );
                c1_sock
                    .send_to(bytemuck::bytes_of(&spoof), relay_addr)
                    .unwrap();
            }
        }
        assert_no_packet(&host_sock, "Host must drop client-spoofed 0x0C Host actions");
        assert_no_packet(&c2_sock, "Client 2 must drop client-spoofed 0x0C Host actions");

        relay.shutdown();
    }

    #[test]
    fn test_relay_routes_room_social_authoritatively() {
        use crate::ffi_types::{RoomSocialFFI, SOCIAL_FLAG_IS_SNAPSHOT};

        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"SOC00F";

        let host_sock = bind_test_socket();
        let c1_sock = bind_test_socket();
        let c2_sock = bind_test_socket();
        let mut recv_buf = [0u8; 1500];

        register_host(&host_sock, relay_addr, room_code, 0x1400_0001);
        assert_eq!(register_client(&c1_sock, &host_sock, relay_addr, room_code), 1);
        assert_eq!(register_client(&c2_sock, &host_sock, relay_addr, room_code), 2);

        // 1. Client 1 sends ChatMessage with tampered sender_id=0 and spoofed IsSystemMessage ->
        //    must arrive ONLY at Host with sender_id=1 and IsSystemMessage stripped.
        let mut chat = PacketRoomSocial::with_sender(
            1,
            10,
            RoomSocialFFI::with_payload(
                SOCIAL_ACTION_CHAT_MESSAGE,
                0,
                255,
                SOCIAL_FLAG_IS_SYSTEM_MESSAGE,
                0,
                0x1111,
                0,
                1,
                "¡Hola!".as_bytes(),
            ),
        );
        // Simulate raw wire tampering after construction
        chat.data.sender_id = 0;
        chat.data.flags = SOCIAL_FLAG_IS_SYSTEM_MESSAGE;
        c1_sock
            .send_to(bytemuck::bytes_of(&chat), relay_addr)
            .unwrap();
        let (nh, _) = host_sock.recv_from(&mut recv_buf).unwrap();
        assert_eq!(nh, 156);
        let rx_chat: PacketRoomSocial = bytemuck::pod_read_unaligned(&recv_buf[..156]);
        assert_eq!(rx_chat.data.sender_id, 1);
        assert_eq!(rx_chat.data.flags & SOCIAL_FLAG_IS_SYSTEM_MESSAGE, 0);
        assert_no_packet(&c2_sock, "Client 2 must NOT receive raw Client 1 ChatMessage");

        // 2. Host broadcasts ChatMessage (target_id=255) -> BOTH Clients receive it
        let host_chat = PacketRoomSocial::with_sender(
            0,
            20,
            RoomSocialFFI::with_payload(
                SOCIAL_ACTION_CHAT_MESSAGE,
                1,
                255,
                0,
                0,
                0x1111,
                0,
                1,
                "¡Hola!".as_bytes(),
            ),
        );
        host_sock
            .send_to(bytemuck::bytes_of(&host_chat), relay_addr)
            .unwrap();
        assert_eq!(c1_sock.recv_from(&mut recv_buf).unwrap().0, 156);
        assert_eq!(c2_sock.recv_from(&mut recv_buf).unwrap().0, 156);

        // 3. Host unicast KickPlayer (target_id=2) -> ONLY Client 2 receives it
        let kick = PacketRoomSocial::with_sender(
            0,
            21,
            RoomSocialFFI::with_payload(
                SOCIAL_ACTION_KICK_PLAYER,
                0,
                2,
                0,
                0,
                0,
                0,
                1,
                b"Expulsado",
            ),
        );
        host_sock
            .send_to(bytemuck::bytes_of(&kick), relay_addr)
            .unwrap();
        assert_eq!(c2_sock.recv_from(&mut recv_buf).unwrap().0, 156);
        assert_no_packet(&c1_sock, "Client 1 must NOT receive unicast KickPlayer for Client 2");

        // 4. Host unicast PlayerStateChunk (target_id=1) -> ONLY Client 1; broadcast PlayerStateChunk dropped
        let state_c1 = PacketRoomSocial::with_sender(
            0,
            22,
            RoomSocialFFI::with_payload(
                SOCIAL_ACTION_PLAYER_STATE_CHUNK,
                0,
                1,
                SOCIAL_FLAG_IS_SNAPSHOT,
                7,
                0xABCD,
                0,
                1,
                b"inv_data",
            ),
        );
        host_sock
            .send_to(bytemuck::bytes_of(&state_c1), relay_addr)
            .unwrap();
        assert_eq!(c1_sock.recv_from(&mut recv_buf).unwrap().0, 156);
        assert_no_packet(&c2_sock, "Client 2 must NOT receive Client 1 saved inventory chunk");

        let bad_bcast_state = PacketRoomSocial::with_sender(
            0,
            23,
            RoomSocialFFI::with_payload(
                SOCIAL_ACTION_PLAYER_STATE_CHUNK,
                0,
                255,
                0,
                8,
                0xABCD,
                0,
                1,
                b"bad",
            ),
        );
        host_sock
            .send_to(bytemuck::bytes_of(&bad_bcast_state), relay_addr)
            .unwrap();
        assert_no_packet(&c1_sock, "Broadcast PlayerStateChunk must be dropped");
        assert_no_packet(&c2_sock, "Broadcast PlayerStateChunk must be dropped");

        // 5. Client-spoofed KickPlayer / RoomClosing / TimeOfDayModeSync -> dropped
        for (seq, action) in [
            (30, SOCIAL_ACTION_KICK_PLAYER),
            (31, SOCIAL_ACTION_ROOM_CLOSING),
            (32, SOCIAL_ACTION_TIME_OF_DAY_MODE_SYNC),
        ] {
            for spoof_sender in [0u8, 1u8] {
                let spoof = PacketRoomSocial::with_sender(
                    spoof_sender,
                    seq,
                    RoomSocialFFI::with_payload(action, 0, 255, 0, 1, 0, 0, 1, b"spoof"),
                );
                c1_sock
                    .send_to(bytemuck::bytes_of(&spoof), relay_addr)
                    .unwrap();
            }
        }
        assert_no_packet(&host_sock, "Host must drop client-spoofed 0x0F Host actions");
        assert_no_packet(&c2_sock, "Client 2 must drop client-spoofed 0x0F Host actions");

        relay.shutdown();
    }

    #[test]
    fn test_relay_keeps_room_and_client_alive_on_autonomous_keepalives() {
        let mut relay = RelayHub::start(0).expect("relay failed");
        let relay_addr: SocketAddr = format!("127.0.0.1:{}", relay.bind_port).parse().unwrap();
        let room_code = *b"SCKEEP";

        let host_sock = UdpSocket::bind("127.0.0.1:0").unwrap();
        host_sock
            .set_read_timeout(Some(Duration::from_secs(1)))
            .unwrap();
        let client_sock = UdpSocket::bind("127.0.0.1:0").unwrap();
        client_sock
            .set_read_timeout(Some(Duration::from_secs(1)))
            .unwrap();

        let reg_host = PacketRoomRegister::new(1, 0, room_code);
        host_sock
            .send_to(bytemuck::bytes_of(&reg_host), relay_addr)
            .unwrap();
        let mut buf = [0u8; 64];
        let _ = host_sock.recv_from(&mut buf).unwrap();

        let reg_client = PacketRoomRegister::new(2, 0, room_code);
        client_sock
            .send_to(bytemuck::bytes_of(&reg_client), relay_addr)
            .unwrap();
        let (n, _) = client_sock.recv_from(&mut buf).unwrap();
        assert_eq!(n, 20);
        let peer_info: PacketRoomPeerInfo = bytemuck::pod_read_unaligned(&buf[..20]);
        assert_eq!(peer_info.assigned_client_id, 1);

        // Drain host peer info notification
        let _ = host_sock.recv_from(&mut buf).unwrap();

        // Client sends autonomous Heartbeat (0x03) -> Relay forwards it to Host and keeps room alive
        let hb = crate::net_protocol::PacketHeartbeat::new(1);
        client_sock
            .send_to(bytemuck::bytes_of(&hb), relay_addr)
            .unwrap();
        let (hn, _) = host_sock.recv_from(&mut buf).unwrap();
        assert_eq!(hn, 5);
        assert_eq!(buf[3], crate::net_protocol::PACKET_TYPE_HEARTBEAT);
        assert_eq!(buf[4], 1);
        assert_eq!(relay.get_active_room_count(), 1);

        relay.shutdown();
    }

    #[test]
    fn test_parse_relay_bind_addr() {
        assert_eq!(
            parse_relay_bind_addr("0.0.0.0:28900").unwrap(),
            SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, 28900))
        );
        assert_eq!(
            parse_relay_bind_addr("127.0.0.1:29001").unwrap(),
            SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, 29001))
        );
        assert_eq!(
            parse_relay_bind_addr(":28900").unwrap(),
            SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, 28900))
        );
        assert_eq!(
            parse_relay_bind_addr("28900").unwrap(),
            SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, 28900))
        );
        assert!(parse_relay_bind_addr("").is_err());
        assert!(parse_relay_bind_addr("not-an-addr").is_err());
    }

    #[test]
    fn test_generate_room_code_6_chars_no_prefix_and_normalize() {
        let mut non_sc_prefix_count = 0usize;
        let mut seen = std::collections::HashSet::new();

        for _ in 0..64 {
            let code = generate_room_code();
            assert_eq!(code.len(), 6);
            for &b in &code {
                assert!(
                    ROOM_CODE_ALPHABET.contains(&b),
                    "Generated byte {:?} outside unambiguous 32-char alphabet",
                    b as char
                );
                assert!(!matches!(b, b'0' | b'O' | b'1' | b'I'));
            }
            if &code[0..2] != b"SC" {
                non_sc_prefix_count += 1;
            }
            seen.insert(code);
        }

        assert!(
            non_sc_prefix_count >= 50,
            "Room codes must not use a fixed 'SC' prefix (got {}/64 non-SC)",
            non_sc_prefix_count
        );
        assert!(
            seen.len() >= 60,
            "30-bit random room codes should be unique across 64 samples"
        );

        // Normalization compatibility: lowercase, spaces, new 6-char codes and legacy SCxxxx codes
        assert_eq!(normalize_room_code("  k9m 4x2 "), Some(*b"K9M4X2"));
        assert_eq!(normalize_room_code("sc7e9w"), Some(*b"SC7E9W"));
        assert_eq!(normalize_room_code("A B C D E F"), Some(*b"ABCDEF"));
        assert_eq!(normalize_room_code("ABC12"), None);
        assert_eq!(normalize_room_code("ABC1234"), None);
        assert_eq!(normalize_room_code("AB$123"), None);
    }

    #[test]
    fn test_relay_rejects_active_room_collision_with_explicit_status() {
        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let room_code = *b"K9M4X2";

        let host_a = bind_test_socket();
        let host_b = bind_test_socket();
        register_host(&host_a, relay_addr, room_code, 0x1111_2222);

        // Second Host tries to create a room with the same active code -> explicit conflict
        let reg_b = make_host_register(room_code, 0x3333_4444);
        host_b
            .send_to(bytemuck::bytes_of(&reg_b), relay_addr)
            .unwrap();

        let mut recv_buf = [0u8; 64];
        let (n, _) = host_b.recv_from(&mut recv_buf).unwrap();
        assert_eq!(n, 20);
        let resp: PacketRoomPeerInfo = bytemuck::pod_read_unaligned(&recv_buf[..20]);
        assert_eq!(resp.packet_type, PACKET_TYPE_ROOM_PEER_INFO);
        assert_eq!(resp.status, STATUS_ROOM_CODE_CONFLICT);
        assert_eq!(resp.room_code, room_code);
        assert_eq!(relay.get_active_room_count(), 1);

        // Host B retries with a different fresh code -> succeeds cleanly
        let alt_code = *b"Q7W8R9";
        register_host(&host_b, relay_addr, alt_code, 0x3333_4444);
        assert_eq!(relay.get_active_room_count(), 2);

        relay.shutdown();
    }

    #[test]
    fn test_relay_join_rate_limit_blocks_failed_joins_and_prunes() {
        // 1. Unit test JoinRateLimiter window, blocking, expiry and memory pruning
        let mut limiter = JoinRateLimiter::with_config(
            Duration::from_secs(10),
            10,
            Duration::from_secs(30),
            128,
        );
        let ip = IpAddr::V4(Ipv4Addr::new(198, 51, 100, 42));
        let t0 = Instant::now();

        for i in 1..=10 {
            assert!(!limiter.is_blocked(ip, t0));
            let (just_blocked, is_blocked) = limiter.record_failed_join(ip, t0);
            assert!(
                !just_blocked && !is_blocked,
                "Attempt {} of 10 should not block yet",
                i
            );
        }

        // 11th failed join within 10s triggers 30s block
        let (just_blocked, is_blocked) = limiter.record_failed_join(ip, t0 + Duration::from_secs(1));
        assert!(just_blocked && is_blocked);
        assert!(limiter.is_blocked(ip, t0 + Duration::from_secs(10)));
        assert!(limiter.is_blocked(ip, t0 + Duration::from_secs(30)));

        // After 30s block expires, IP is unblocked and pruned cleanly
        let after_block = t0 + Duration::from_secs(32);
        limiter.prune(after_block);
        assert_eq!(limiter.len(), 0, "Expired rate-limit entry must be pruned");
        assert!(!limiter.is_blocked(ip, after_block));

        // 2. Live UDP RelayHub test: 10 failed joins return STATUS_ROOM_NOT_FOUND, 11th+ silenced
        let mut relay = RelayHub::start(0).expect("RelayHub::start(0) failed");
        let relay_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, relay.bind_port));
        let scanner = bind_test_socket();
        let mut recv_buf = [0u8; 64];

        for attempt in 0..JOIN_FAIL_MAX_ATTEMPTS {
            let fake_code = [
                b'X',
                b'Y',
                b'Z',
                b'2',
                b'3',
                b'A' + (attempt as u8),
            ];
            let reg = PacketRoomRegister::new(2, 0, fake_code);
            scanner
                .send_to(bytemuck::bytes_of(&reg), relay_addr)
                .unwrap();
            let (n, _) = scanner.recv_from(&mut recv_buf).unwrap();
            assert_eq!(n, 20);
            let resp: PacketRoomPeerInfo = bytemuck::pod_read_unaligned(&recv_buf[..20]);
            assert_eq!(resp.status, STATUS_ROOM_NOT_FOUND);
        }

        // 11th failed join exceeds threshold -> silenced/blocked (no reply)
        let reg_over = PacketRoomRegister::new(2, 0, *b"SNIPE9");
        scanner
            .send_to(bytemuck::bytes_of(&reg_over), relay_addr)
            .unwrap();
        assert_no_packet(&scanner, "11th failed join must be silenced by rate limiter");

        // Even from a different UDP port on the same source IP, requests remain silenced while blocked
        let scanner_port2 = bind_test_socket();
        scanner_port2
            .send_to(bytemuck::bytes_of(&reg_over), relay_addr)
            .unwrap();
        assert_no_packet(
            &scanner_port2,
            "second port from same rate-limited IP must also be silenced",
        );

        relay.shutdown();
    }
}
