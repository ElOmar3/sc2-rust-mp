//! SC2-NetCore Lightweight IPv4 UDP Broadcast LAN Discovery
//!
//! Enables zero-configuration Wi-Fi / Hotspot LAN host discovery on Android and Windows
//! without requiring multicast or Android `MulticastLock`:
//! - Uses compact 77-byte UDP datagrams (`"SCLD"` + v1) on UDP port `28911`.
//! - Host broadcaster announces periodically to `255.255.255.255:28911` plus any
//!   caller-supplied subnet broadcast addresses (e.g. `192.168.1.255`, `192.168.43.255`),
//!   and also answers incoming `ClientProbe` datagrams directly via unicast.
//! - Client scanner listens on `:28911` (falling back to an ephemeral port if `:28911`
//!   is already bound on the same device) and actively sends `ClientProbe` broadcasts.
//! - Degrades cleanly if the OS/router denies `SO_BROADCAST` (manual IP entry always works).

use crate::ffi_types::LanHostEntryFFI;
use std::collections::HashMap;
use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4, UdpSocket};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

/// Dedicated UDP port for LAN host discovery beacons and probes.
pub const LAN_DISCOVERY_PORT: u16 = 28911;

/// Magic header for LAN discovery datagrams: `"SCLD"` (Survivalcraft LAN Discovery).
pub const LAN_BEACON_MAGIC: [u8; 4] = *b"SCLD";
pub const LAN_BEACON_VERSION: u8 = 1;
pub const LAN_BEACON_KIND_ANNOUNCE: u8 = 1;
pub const LAN_BEACON_KIND_PROBE: u8 = 2;

/// Exact wire size of an Announce packet:
/// 4 (magic) + 1 (ver) + 1 (kind) + 2 (port LE) + 1 (players) + 1 (max)
/// + 1 (game_mode) + 1 (host_len) + 1 (world_len) + 32 (host) + 32 (world) = 77 bytes.
pub const LAN_ANNOUNCE_WIRE_LEN: usize = 77;
pub const LAN_PROBE_WIRE_LEN: usize = 6;

const HOST_ANNOUNCE_INTERVAL: Duration = Duration::from_millis(1200);
const CLIENT_PROBE_INTERVAL: Duration = Duration::from_millis(1500);
const DISCOVERED_HOST_TTL: Duration = Duration::from_secs(6);
const MAX_DISCOVERED_HOSTS: usize = 32;

/// Metadata broadcast by an active LAN Host.
#[derive(Debug, Clone)]
pub struct LanHostMeta {
    pub host_port: u16,
    pub player_count: u8,
    pub max_players: u8,
    pub game_mode: u8,
    pub host_name: [u8; 32],
    pub host_name_len: u8,
    pub world_name: [u8; 32],
    pub world_name_len: u8,
}

impl LanHostMeta {
    pub fn new(
        host_port: u16,
        player_count: u8,
        max_players: u8,
        game_mode: u8,
        host_name_utf8: &[u8],
        world_name_utf8: &[u8],
    ) -> Self {
        let (host_name, host_name_len) = copy_clamped_utf8_32(host_name_utf8);
        let (world_name, world_name_len) = copy_clamped_utf8_32(world_name_utf8);
        Self {
            host_port,
            player_count,
            max_players: max_players.max(1),
            game_mode,
            host_name,
            host_name_len,
            world_name,
            world_name_len,
        }
    }

    pub fn encode_announce(&self) -> [u8; LAN_ANNOUNCE_WIRE_LEN] {
        let mut buf = [0u8; LAN_ANNOUNCE_WIRE_LEN];
        buf[0..4].copy_from_slice(&LAN_BEACON_MAGIC);
        buf[4] = LAN_BEACON_VERSION;
        buf[5] = LAN_BEACON_KIND_ANNOUNCE;
        buf[6..8].copy_from_slice(&self.host_port.to_le_bytes());
        buf[8] = self.player_count;
        buf[9] = self.max_players;
        buf[10] = self.game_mode;
        buf[11] = self.host_name_len;
        buf[12] = self.world_name_len;
        buf[13..45].copy_from_slice(&self.host_name);
        buf[45..77].copy_from_slice(&self.world_name);
        buf
    }
}

pub fn encode_probe() -> [u8; LAN_PROBE_WIRE_LEN] {
    [
        LAN_BEACON_MAGIC[0],
        LAN_BEACON_MAGIC[1],
        LAN_BEACON_MAGIC[2],
        LAN_BEACON_MAGIC[3],
        LAN_BEACON_VERSION,
        LAN_BEACON_KIND_PROBE,
    ]
}

pub fn is_valid_probe(buf: &[u8]) -> bool {
    buf.len() >= LAN_PROBE_WIRE_LEN
        && buf[0..4] == LAN_BEACON_MAGIC
        && buf[4] == LAN_BEACON_VERSION
        && buf[5] == LAN_BEACON_KIND_PROBE
}

pub fn decode_announce(buf: &[u8], src_ip: Ipv4Addr) -> Option<LanHostEntryFFI> {
    if buf.len() < LAN_ANNOUNCE_WIRE_LEN
        || buf[0..4] != LAN_BEACON_MAGIC
        || buf[4] != LAN_BEACON_VERSION
        || buf[5] != LAN_BEACON_KIND_ANNOUNCE
    {
        return None;
    }

    let port = u16::from_le_bytes([buf[6], buf[7]]);
    if port == 0 {
        return None;
    }
    let player_count = buf[8];
    let max_players = buf[9].max(1);
    let game_mode = buf[10];
    let host_name_len = buf[11].min(32);
    let world_name_len = buf[12].min(32);
    let mut host_name = [0u8; 32];
    let mut world_name = [0u8; 32];
    host_name[..host_name_len as usize].copy_from_slice(&buf[13..13 + host_name_len as usize]);
    world_name[..world_name_len as usize].copy_from_slice(&buf[45..45 + world_name_len as usize]);

    Some(LanHostEntryFFI {
        ipv4_be: u32::from_be_bytes(src_ip.octets()),
        port,
        player_count,
        max_players,
        game_mode,
        host_name_len,
        world_name_len,
        reserved: 0,
        host_name,
        world_name,
    })
}

/// Parses a comma/semicolon/whitespace-separated list of IPv4 broadcast targets,
/// always ensuring `255.255.255.255` is included as a fallback.
pub fn parse_broadcast_targets(csv: &str, discovery_port: u16) -> Vec<SocketAddrV4> {
    let mut out = Vec::new();
    for token in csv.split(|c: char| c == ',' || c == ';' || c.is_whitespace()) {
        let trimmed = token.trim();
        if trimmed.is_empty() {
            continue;
        }
        if let Ok(ip) = trimmed.parse::<Ipv4Addr>() {
            if !ip.is_unspecified() {
                let target = SocketAddrV4::new(ip, discovery_port);
                if !out.contains(&target) {
                    out.push(target);
                }
            }
        }
    }
    let limited = SocketAddrV4::new(Ipv4Addr::BROADCAST, discovery_port);
    if !out.contains(&limited) {
        out.push(limited);
    }
    out
}

fn copy_clamped_utf8_32(src: &[u8]) -> ([u8; 32], u8) {
    let mut out = [0u8; 32];
    let mut len = src.len().min(32);
    // Avoid slicing inside a multi-byte UTF-8 character.
    while len > 0 && std::str::from_utf8(&src[..len]).is_err() {
        len -= 1;
    }
    out[..len].copy_from_slice(&src[..len]);
    (out, len as u8)
}

/// Background LAN Host beacon broadcaster + probe responder.
pub struct LanBeaconBroadcaster {
    running: Arc<AtomicBool>,
    meta: Arc<Mutex<LanHostMeta>>,
    targets: Arc<Mutex<Vec<SocketAddrV4>>>,
    worker: Option<JoinHandle<()>>,
}

impl LanBeaconBroadcaster {
    pub fn start(
        discovery_port: u16,
        meta: LanHostMeta,
        extra_targets_csv: &str,
    ) -> std::io::Result<Self> {
        let send_socket = UdpSocket::bind(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, 0))?;
        let _ = send_socket.set_nonblocking(true);
        let _ = send_socket.set_broadcast(true);

        // Best-effort listener on `discovery_port` so Host can immediately unicast-reply to
        // ClientProbe datagrams even when Host->Client broadcasts are filtered by the Wi-Fi AP.
        let listen_socket =
            UdpSocket::bind(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, discovery_port))
                .ok()
                .inspect(|sock| {
                    let _ = sock.set_nonblocking(true);
                    let _ = sock.set_broadcast(true);
                });

        let running = Arc::new(AtomicBool::new(true));
        let running_clone = running.clone();
        let meta_arc = Arc::new(Mutex::new(meta));
        let meta_clone = meta_arc.clone();
        let targets_arc = Arc::new(Mutex::new(parse_broadcast_targets(
            extra_targets_csv,
            discovery_port,
        )));
        let targets_clone = targets_arc.clone();

        let worker = thread::Builder::new()
            .name("SC2-LanBeaconHost".to_string())
            .spawn(move || {
                let mut last_broadcast = Instant::now() - HOST_ANNOUNCE_INTERVAL;
                let mut recv_buf = [0u8; 128];

                while running_clone.load(Ordering::Acquire) {
                    let mut had_activity = false;

                    if last_broadcast.elapsed() >= HOST_ANNOUNCE_INTERVAL {
                        if let Ok(m) = meta_clone.lock() {
                            let packet = m.encode_announce();
                            if let Ok(tgts) = targets_clone.lock() {
                                for addr in tgts.iter() {
                                    let _ = send_socket.send_to(&packet, *addr);
                                }
                            }
                        }
                        last_broadcast = Instant::now();
                        had_activity = true;
                    }

                    if let Some(ref listener) = listen_socket {
                        loop {
                            match listener.recv_from(&mut recv_buf) {
                                Ok((len, src)) => {
                                    had_activity = true;
                                    if is_valid_probe(&recv_buf[..len]) {
                                        if let Ok(m) = meta_clone.lock() {
                                            let packet = m.encode_announce();
                                            let _ = listener.send_to(&packet, src);
                                        }
                                    }
                                }
                                Err(ref e) if e.kind() == std::io::ErrorKind::WouldBlock => break,
                                Err(_) => break,
                            }
                        }
                    }

                    if !had_activity {
                        thread::sleep(Duration::from_millis(25));
                    }
                }
            })?;

        Ok(Self {
            running,
            meta: meta_arc,
            targets: targets_arc,
            worker: Some(worker),
        })
    }

    pub fn update_meta(&self, new_meta: LanHostMeta, extra_targets_csv: &str, discovery_port: u16) {
        if let Ok(mut guard) = self.meta.lock() {
            *guard = new_meta;
        }
        if !extra_targets_csv.is_empty() {
            if let Ok(mut guard) = self.targets.lock() {
                *guard = parse_broadcast_targets(extra_targets_csv, discovery_port);
            }
        }
    }

    pub fn shutdown(&mut self) {
        self.running.store(false, Ordering::Release);
        if let Some(handle) = self.worker.take() {
            let _ = handle.join();
        }
    }
}

impl Drop for LanBeaconBroadcaster {
    fn drop(&mut self) {
        self.shutdown();
    }
}

#[derive(Debug, Clone, Copy)]
struct TrackedLanHost {
    entry: LanHostEntryFFI,
    last_seen: Instant,
}

/// Background LAN Client scanner that listens for HostAnnounce datagrams and sends ClientProbes.
pub struct LanDiscoveryScanner {
    running: Arc<AtomicBool>,
    discovered: Arc<Mutex<HashMap<(u32, u16), TrackedLanHost>>>,
    worker: Option<JoinHandle<()>>,
}

impl LanDiscoveryScanner {
    pub fn start(discovery_port: u16, extra_targets_csv: &str) -> std::io::Result<Self> {
        // Prefer binding `discovery_port` to hear passive Host broadcasts directly; if another
        // process on the same device already holds `discovery_port`, fall back to an ephemeral
        // port and rely on ClientProbe -> unicast HostAnnounce replies.
        let socket = match UdpSocket::bind(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, discovery_port))
        {
            Ok(sock) => sock,
            Err(_) => UdpSocket::bind(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, 0))?,
        };
        let _ = socket.set_nonblocking(true);
        let _ = socket.set_broadcast(true);

        let mut probe_targets = parse_broadcast_targets(extra_targets_csv, discovery_port);
        // Also probe loopback so same-device / local tests discover a local Host immediately.
        let loopback = SocketAddrV4::new(Ipv4Addr::LOCALHOST, discovery_port);
        if !probe_targets.contains(&loopback) {
            probe_targets.push(loopback);
        }

        let running = Arc::new(AtomicBool::new(true));
        let running_clone = running.clone();
        let discovered = Arc::new(Mutex::new(HashMap::<(u32, u16), TrackedLanHost>::new()));
        let discovered_clone = discovered.clone();

        let worker = thread::Builder::new()
            .name("SC2-LanScanner".to_string())
            .spawn(move || {
                let probe_bytes = encode_probe();
                let mut last_probe = Instant::now() - CLIENT_PROBE_INTERVAL;
                let mut recv_buf = [0u8; 256];

                while running_clone.load(Ordering::Acquire) {
                    let mut had_activity = false;
                    let now = Instant::now();

                    if last_probe.elapsed() >= CLIENT_PROBE_INTERVAL {
                        for target in &probe_targets {
                            let _ = socket.send_to(&probe_bytes, *target);
                        }
                        last_probe = now;
                        had_activity = true;
                    }

                    loop {
                        match socket.recv_from(&mut recv_buf) {
                            Ok((len, src)) => {
                                had_activity = true;
                                if let SocketAddr::V4(v4) = src {
                                    if let Some(entry) = decode_announce(&recv_buf[..len], *v4.ip())
                                    {
                                        if let Ok(mut map) = discovered_clone.lock() {
                                            if map.len() < MAX_DISCOVERED_HOSTS
                                                || map.contains_key(&(entry.ipv4_be, entry.port))
                                            {
                                                map.insert(
                                                    (entry.ipv4_be, entry.port),
                                                    TrackedLanHost {
                                                        entry,
                                                        last_seen: now,
                                                    },
                                                );
                                            }
                                        }
                                    }
                                }
                            }
                            Err(ref e) if e.kind() == std::io::ErrorKind::WouldBlock => break,
                            Err(_) => break,
                        }
                    }

                    if let Ok(mut map) = discovered_clone.lock() {
                        map.retain(|_, v| now.duration_since(v.last_seen) <= DISCOVERED_HOST_TTL);
                    }

                    if !had_activity {
                        thread::sleep(Duration::from_millis(25));
                    }
                }
            })?;

        Ok(Self {
            running,
            discovered,
            worker: Some(worker),
        })
    }

    pub fn snapshot_hosts(&self, max_len: usize) -> Vec<LanHostEntryFFI> {
        let now = Instant::now();
        let Ok(mut map) = self.discovered.lock() else {
            return Vec::new();
        };
        map.retain(|_, v| now.duration_since(v.last_seen) <= DISCOVERED_HOST_TTL);
        let mut items: Vec<LanHostEntryFFI> = map.values().map(|v| v.entry).collect();
        items.sort_by_key(|e| (e.ipv4_be, e.port));
        items.truncate(max_len);
        items
    }

    pub fn shutdown(&mut self) {
        self.running.store(false, Ordering::Release);
        if let Some(handle) = self.worker.take() {
            let _ = handle.join();
        }
    }
}

impl Drop for LanDiscoveryScanner {
    fn drop(&mut self) {
        self.shutdown();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_lan_beacon_encode_decode_roundtrip() {
        let meta = LanHostMeta::new(
            28910,
            2,
            8,
            1,
            "Omar Android".as_bytes(),
            "Mi Mundo".as_bytes(),
        );
        let wire = meta.encode_announce();
        assert_eq!(wire.len(), LAN_ANNOUNCE_WIRE_LEN);

        let ip = Ipv4Addr::new(192, 168, 1, 42);
        let decoded = decode_announce(&wire, ip).expect("Valid announce must decode");
        assert_eq!(decoded.ipv4_be, u32::from_be_bytes([192, 168, 1, 42]));
        assert_eq!(decoded.port, 28910);
        assert_eq!(decoded.player_count, 2);
        assert_eq!(decoded.max_players, 8);
        assert_eq!(decoded.game_mode, 1);
        assert_eq!(
            std::str::from_utf8(&decoded.host_name[..decoded.host_name_len as usize]).unwrap(),
            "Omar Android"
        );
        assert_eq!(
            std::str::from_utf8(&decoded.world_name[..decoded.world_name_len as usize]).unwrap(),
            "Mi Mundo"
        );
    }

    #[test]
    fn test_parse_broadcast_targets_includes_subnet_and_limited_broadcast() {
        let targets =
            parse_broadcast_targets("192.168.1.255, 192.168.43.255; invalid 0.0.0.0", 28911);
        assert_eq!(targets.len(), 3);
        assert!(targets.contains(&SocketAddrV4::new(Ipv4Addr::new(192, 168, 1, 255), 28911)));
        assert!(targets.contains(&SocketAddrV4::new(Ipv4Addr::new(192, 168, 43, 255), 28911)));
        assert!(targets.contains(&SocketAddrV4::new(Ipv4Addr::BROADCAST, 28911)));
    }
}
