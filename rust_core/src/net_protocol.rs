//! SC2-NetCore Binary Network Protocol Definition
//!
//! Compact, zero-allocation binary protocol running over UDP.
//! All packet headers feature the magic bytes `0x53, 0x43` ("SC") and version `1`.

use crate::ffi_types::{
    BlockChangeFFI, CombatEventFFI, ContainerSyncFFI, CreatureSyncFFI, PickableEventFFI,
    PickupEventFFI, PlayerStateFFI, ProjectileSyncFFI, RoomSocialFFI, WorldEventFFI,
    WorldHandshakeFFI, COMBAT_ACTION_ATTACK_REQUEST, COMBAT_ACTION_RESPAWN_NOTICE,
    COMBAT_ACTION_VITAL_SYNC, CONTAINER_ACTION_OPEN_QUERY, CONTAINER_ACTION_SIGN_EDIT_REQUEST,
    CONTAINER_ACTION_SLOT_DELTA_REQUEST, CREATURE_ACTION_ATTACK_REQUEST,
    PICKABLE_ACTION_DROP_REQUEST, PICKABLE_ACTION_PICKUP_REQUEST,
    PROJECTILE_ACTION_SPAWN_REQUEST, SOCIAL_ACTION_CHAT_MESSAGE, SOCIAL_ACTION_PLAYER_STATE_CHUNK,
    SOCIAL_FLAG_IS_SYSTEM_MESSAGE, SOCIAL_MAX_PAYLOAD_LEN,
};
use bytemuck::{Pod, Zeroable};

/// Magic identification bytes: "SC" (Survivalcraft).
pub const MAGIC: [u8; 2] = [0x53, 0x43];

/// Current protocol version.
pub const PROTOCOL_VERSION: u8 = 1;

/// Packet Type Identifiers
pub const PACKET_TYPE_PLAYER_STATE: u8 = 0x01;
pub const PACKET_TYPE_BLOCK_CHANGE: u8 = 0x02;
pub const PACKET_TYPE_HEARTBEAT: u8 = 0x03;
pub const PACKET_TYPE_ACK: u8 = 0x04;
pub const PACKET_TYPE_CHUNK_FRAGMENT: u8 = 0x05;
pub const PACKET_TYPE_ROOM_REGISTER: u8 = 0x06;
pub const PACKET_TYPE_ROOM_PEER_INFO: u8 = 0x07;
pub const PACKET_TYPE_PING_PONG: u8 = 0x08;
pub const PACKET_TYPE_WORLD_HANDSHAKE: u8 = 0x09;
pub const PACKET_TYPE_PICKUP_EVENT: u8 = 0x0A;
pub const PACKET_TYPE_ITEM_DROP: u8 = 0x0B;
pub const PACKET_TYPE_CREATURE_SYNC: u8 = 0x0C;
pub const PACKET_TYPE_SUBCHUNK_SYNC: u8 = 0x0D;
pub const PACKET_TYPE_WORLD_EVENT: u8 = 0x0E;
pub const PACKET_TYPE_ROOM_SOCIAL: u8 = 0x0F;
pub const PACKET_TYPE_CONTAINER_SYNC: u8 = 0x10;
pub const PACKET_TYPE_PROJECTILE_SYNC: u8 = 0x11;
pub const PACKET_TYPE_COMBAT_EVENT: u8 = 0x12;

/// Wire sizing & ACK flag constants for Packet 0x0D (SC-VoxelDB sub-chunk sync) and Packet 0x04.
pub const SUBCHUNK_HEADER_SIZE: usize = 20;
pub const MAX_SUBCHUNK_WIRE_BYTES: usize = 1200;
pub const MAX_SUBCHUNK_PAYLOAD_LEN: usize = 1152;
pub const SUBCHUNK_ACK_FLAG: u32 = 0x8000_0000;
pub const ACK_SENDER_SHIFT: u32 = 28;
pub const ACK_SENDER_MASK: u32 = 0x7000_0000;
pub const ACK_ORIGIN_SHIFT: u32 = 25;
pub const ACK_ORIGIN_MASK: u32 = 0x0E00_0000;
pub const SEQ_MASK_25: u32 = 0x01FF_FFFF;
pub const ACK_SEQ_MASK: u32 = SEQ_MASK_25;

/// Packs `(is_subchunk, acker_id (0..=7), origin_sender_id (0..=7), raw_seq (25-bit))`
/// into a 32-bit `PacketAck.ack_seq`.
pub const fn pack_ack_seq(
    is_subchunk: bool,
    acker_id: u8,
    origin_sender_id: u8,
    raw_seq: u32,
) -> u32 {
    let flag = if is_subchunk { SUBCHUNK_ACK_FLAG } else { 0 };
    flag | (((acker_id as u32) & 0x07) << ACK_SENDER_SHIFT)
        | (((origin_sender_id as u32) & 0x07) << ACK_ORIGIN_SHIFT)
        | (raw_seq & SEQ_MASK_25)
}

/// Unpacks a 32-bit `PacketAck.ack_seq` into `(is_subchunk, acker_id (0..=7), origin_sender_id (0..=7), raw_seq)`.
pub const fn unpack_ack_seq(ack_seq: u32) -> (bool, u8, u8, u32) {
    (
        (ack_seq & SUBCHUNK_ACK_FLAG) != 0,
        ((ack_seq & ACK_SENDER_MASK) >> ACK_SENDER_SHIFT) as u8,
        ((ack_seq & ACK_ORIGIN_MASK) >> ACK_ORIGIN_SHIFT) as u8,
        ack_seq & SEQ_MASK_25,
    )
}

/// Packs `(sender_id (0..=7), raw_seq (25-bit))` into a 32-bit sequence field for `0x02`/`0x0A`.
pub const fn pack_seq_with_sender(sender_id: u8, raw_seq: u32) -> u32 {
    (((sender_id as u32) & 0x07) << ACK_SENDER_SHIFT) | (raw_seq & SEQ_MASK_25)
}

/// Time-of-day circular phase snap threshold (fraction of a full SC2 day in `[0.0, 1.0)`).
pub const TOD_SNAP_THRESHOLD: f64 = 0.10;

/// Wraps any orbital/day phase into `[0.0, 1.0)` (matching `day - Math.Floor(day)` in SC2).
pub fn normalize_unit_phase(phase: f64) -> f64 {
    if !phase.is_finite() {
        return 0.0;
    }
    let wrapped = phase - phase.floor();
    if wrapped >= 1.0 || wrapped < 0.0 {
        0.0
    } else {
        wrapped
    }
}

/// Computes the signed shortest circular arc from `current_tod` to `target_tod` in `[-0.5, +0.5]`.
/// Never takes the long way around the `0.0 <-> 1.0` midnight boundary.
pub fn shortest_circular_tod_delta(target_tod: f64, current_tod: f64) -> f64 {
    let t = normalize_unit_phase(target_tod);
    let c = normalize_unit_phase(current_tod);
    let mut delta = (t - c).rem_euclid(1.0);
    if delta > 0.5 {
        delta -= 1.0;
    }
    delta
}

/// Returns `true` when the circular TimeOfDay discrepancy exceeds `TOD_SNAP_THRESHOLD` (`0.10`).
pub fn should_snap_tod(circular_delta: f64) -> bool {
    circular_delta.abs() > TOD_SNAP_THRESHOLD
}

/// Advances `current_tod` toward `target_tod` using direct snap (`|delta| > 0.10`) or shortest-arc smoothing.
pub fn step_circular_tod(
    current_tod: f64,
    target_tod: f64,
    lerp_ratio: f64,
    max_step: f64,
) -> (f64, bool) {
    let delta = shortest_circular_tod_delta(target_tod, current_tod);
    if should_snap_tod(delta) {
        return (normalize_unit_phase(target_tod), true);
    }
    let step = (delta * lerp_ratio).clamp(-max_step.abs(), max_step.abs());
    (normalize_unit_phase(current_tod + step), false)
}

/// Packet 0x01: Continuous Player Synchronization Snapshot.
/// Exact size: 32 bytes, Alignment: 4 bytes.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct PacketPlayerState {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub seq: u32,
    pub state: PlayerStateFFI,
}

impl PacketPlayerState {
    pub fn new(seq: u32, state: PlayerStateFFI) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_PLAYER_STATE,
            seq,
            state,
        }
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_PLAYER_STATE
    }
}

/// Packet 0x02: Discrete Block Mutation Event.
/// Exact size: 24 bytes, Alignment: 4 bytes.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Pod, Zeroable)]
pub struct PacketBlockChange {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub seq: u32,
    pub block_change: BlockChangeFFI,
}

impl PacketBlockChange {
    pub fn new(seq: u32, block_change: BlockChangeFFI) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_BLOCK_CHANGE,
            seq,
            block_change,
        }
    }

    /// Constructs a `PacketBlockChange` with `player_id` (0..=7) packed into bits 30..28 of `seq`.
    pub fn with_sender(player_id: u8, raw_seq: u32, block_change: BlockChangeFFI) -> Self {
        Self::new(pack_seq_with_sender(player_id, raw_seq), block_change)
    }

    pub const fn player_id(&self) -> u8 {
        ((self.seq & ACK_SENDER_MASK) >> ACK_SENDER_SHIFT) as u8
    }

    pub const fn raw_seq(&self) -> u32 {
        self.seq & ACK_SEQ_MASK
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_BLOCK_CHANGE
    }
}

/// Packet 0x03: Connection Handshake and Keepalive Heartbeat.
/// Exact size: 5 bytes, Alignment: 1 byte.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Pod, Zeroable)]
pub struct PacketHeartbeat {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub player_id: u8,
}

impl PacketHeartbeat {
    pub fn new(player_id: u8) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_HEARTBEAT,
            player_id,
        }
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_HEARTBEAT
    }
}

/// Packet 0x04: Reliable Delivery Acknowledgment (ACK).
/// Exact size: 8 bytes, Alignment: 4 bytes.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Pod, Zeroable)]
pub struct PacketAck {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub ack_seq: u32,
}

impl PacketAck {
    pub fn new(ack_seq: u32) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_ACK,
            ack_seq,
        }
    }

    pub fn from_parts(
        is_subchunk: bool,
        acker_id: u8,
        origin_sender_id: u8,
        raw_seq: u32,
    ) -> Self {
        Self::new(pack_ack_seq(is_subchunk, acker_id, origin_sender_id, raw_seq))
    }

    pub const fn unpack(&self) -> (bool, u8, u8, u32) {
        unpack_ack_seq(self.ack_seq)
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_ACK
    }
}

/// Packet 0x05: MTU-Safe Chunk Fragment (1,042 bytes exact).
/// Alignment: 1 byte (packed to preserve exact 1,042 byte wire size).
#[repr(C, packed)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PacketChunkFragment {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub chunk_x: i32,
    pub chunk_z: i32,
    pub frag_index: u16,
    pub total_frags: u16,
    pub payload_len: u16,
    pub data: [u8; 1024],
}

unsafe impl Zeroable for PacketChunkFragment {}
unsafe impl Pod for PacketChunkFragment {}

impl PacketChunkFragment {
    pub fn new(
        chunk_x: i32,
        chunk_z: i32,
        frag_index: u16,
        total_frags: u16,
        payload: &[u8],
    ) -> Self {
        let mut data = [0u8; 1024];
        let len = payload.len().min(1024);
        data[..len].copy_from_slice(&payload[..len]);

        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_CHUNK_FRAGMENT,
            chunk_x,
            chunk_z,
            frag_index,
            total_frags,
            payload_len: len as u16,
            data,
        }
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_CHUNK_FRAGMENT
            && self.payload_len <= 1024
    }
}

/// Packet 0x06: Room Registration & Matchmaking Request.
/// Exact size: 16 bytes, Alignment: 2 bytes.
/// role: 1 = HostCreate, 2 = ClientJoin.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Pod, Zeroable)]
pub struct PacketRoomRegister {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub role: u8,
    pub player_id: u8,
    pub reserved: u16,
    pub room_code: [u8; 6],
    pub padding: u16,
}

impl PacketRoomRegister {
    pub fn new(role: u8, player_id: u8, room_code: [u8; 6]) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_ROOM_REGISTER,
            role,
            player_id,
            reserved: 0,
            room_code,
            padding: 0,
        }
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_ROOM_REGISTER
    }
}

/// Packet 0x07: Room Peer Information & Hole Punching Directive.
/// Exact size: 20 bytes, Alignment: 4 bytes.
/// status: 1 = MatchedDirectP2P, 2 = RelayFallbackActive, 0 = NotFound.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Pod, Zeroable)]
pub struct PacketRoomPeerInfo {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub status: u8,
    pub assigned_client_id: u8,
    pub peer_port: u16,
    pub peer_ipv4: u32,
    pub room_code: [u8; 6],
    pub padding: u16,
}

impl PacketRoomPeerInfo {
    pub fn new(
        status: u8,
        assigned_client_id: u8,
        peer_port: u16,
        peer_ipv4: u32,
        room_code: [u8; 6],
    ) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_ROOM_PEER_INFO,
            status,
            assigned_client_id,
            peer_port,
            peer_ipv4,
            room_code,
            padding: 0,
        }
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_ROOM_PEER_INFO
    }
}

/// Packet 0x08: RTT Measurement (Ping/Pong).
/// Exact size: 16 bytes, Alignment: 8 bytes.
/// is_pong: 0 = Ping, 1 = Pong.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Pod, Zeroable)]
pub struct PacketPingPong {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub is_pong: u8,
    pub player_id: u8,
    pub padding: u16,
    pub timestamp_ms: u64,
}

impl PacketPingPong {
    pub fn new(is_pong: u8, player_id: u8, timestamp_ms: u64) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_PING_PONG,
            is_pong,
            player_id,
            padding: 0,
            timestamp_ms,
        }
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_PING_PONG
    }
}

/// Packet 0x09: World Handshake & Synchronization Metadata.
/// Exact size: 96 bytes, Alignment: 4 bytes.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct PacketWorldHandshake {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub handshake: WorldHandshakeFFI,
}

unsafe impl Zeroable for PacketWorldHandshake {}
unsafe impl Pod for PacketWorldHandshake {}

impl PacketWorldHandshake {
    pub fn new(handshake: WorldHandshakeFFI) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_WORLD_HANDSHAKE,
            handshake,
        }
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_WORLD_HANDSHAKE
    }
}

/// Packet 0x0A: Ground Item Collected By A Player.
/// Exact size: 24 bytes, Alignment: 4 bytes.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct PacketPickupEvent {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub seq: u32,
    pub pickup: PickupEventFFI,
}

impl PacketPickupEvent {
    pub fn new(seq: u32, pickup: PickupEventFFI) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_PICKUP_EVENT,
            seq,
            pickup,
        }
    }

    /// Constructs a `PacketPickupEvent` with `picker_id` (0..=7) packed into bits 30..28 of `seq`.
    pub fn with_sender(picker_id: u8, raw_seq: u32, pickup: PickupEventFFI) -> Self {
        Self::new(pack_seq_with_sender(picker_id, raw_seq), pickup)
    }

    pub const fn picker_id(&self) -> u8 {
        ((self.seq & ACK_SENDER_MASK) >> ACK_SENDER_SHIFT) as u8
    }

    pub const fn raw_seq(&self) -> u32 {
        self.seq & ACK_SEQ_MASK
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_PICKUP_EVENT
    }
}

/// Header for Packet 0x0D: SC-VoxelDB Sub-Chunk Sync.
/// Exact size: 20 bytes, Alignment: 4 bytes, zero implicit padding.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Pod, Zeroable)]
pub struct SubChunkSyncHeader {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub seq_id: u32,
    pub chunk_x: i32,
    pub chunk_z: i32,
    pub sub_y: u8,
    pub encoding_mode: u8,
    pub payload_len: u16,
}

impl SubChunkSyncHeader {
    /// Packs `base_mode` (low nibble) and `target_peer_id` (high nibble, 0 = broadcast, 1..=7 = peer).
    pub const fn pack_encoding_mode(base_mode: u8, target_peer_id: u8) -> u8 {
        ((target_peer_id & 0x0F) << 4) | (base_mode & 0x0F)
    }

    pub const fn base_encoding_mode(&self) -> u8 {
        self.encoding_mode & 0x0F
    }

    pub const fn target_peer_id(&self) -> u8 {
        (self.encoding_mode >> 4) & 0x0F
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_SUBCHUNK_SYNC
            && (self.payload_len as usize) <= MAX_SUBCHUNK_PAYLOAD_LEN
    }
}

/// Packet 0x0D: Variable-length MTU-safe Sub-Chunk Synchronization Packet.
/// Wire size: `20 + payload.len()` bytes (max `20 + 1152 = 1172 <= 1200`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PacketSubChunkSync {
    pub header: SubChunkSyncHeader,
    pub payload: Vec<u8>,
}

impl PacketSubChunkSync {
    pub fn new(
        seq_id: u32,
        chunk_x: i32,
        chunk_z: i32,
        sub_y: u8,
        encoding_mode: u8,
        mut payload: Vec<u8>,
    ) -> Self {
        if payload.len() > MAX_SUBCHUNK_PAYLOAD_LEN {
            payload.truncate(MAX_SUBCHUNK_PAYLOAD_LEN);
        }
        let header = SubChunkSyncHeader {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_SUBCHUNK_SYNC,
            seq_id,
            chunk_x,
            chunk_z,
            sub_y,
            encoding_mode,
            payload_len: payload.len() as u16,
        };
        Self { header, payload }
    }

    pub fn is_valid(&self) -> bool {
        self.header.is_valid() && self.payload.len() <= MAX_SUBCHUNK_PAYLOAD_LEN
    }

    /// Encodes the packet into a contiguous wire buffer (`<= MAX_SUBCHUNK_WIRE_BYTES`).
    pub fn encode_wire(&self) -> Vec<u8> {
        let payload_len = self.payload.len().min(MAX_SUBCHUNK_PAYLOAD_LEN);
        let mut header = self.header;
        header.payload_len = payload_len as u16;
        let mut wire = Vec::with_capacity(SUBCHUNK_HEADER_SIZE + payload_len);
        wire.extend_from_slice(bytemuck::bytes_of(&header));
        wire.extend_from_slice(&self.payload[..payload_len]);
        wire
    }

    /// Validates and decodes a wire datagram into `PacketSubChunkSync`.
    pub fn decode_wire(buf: &[u8]) -> Option<Self> {
        if buf.len() < SUBCHUNK_HEADER_SIZE || buf.len() > MAX_SUBCHUNK_WIRE_BYTES {
            return None;
        }
        let header: SubChunkSyncHeader = bytemuck::pod_read_unaligned(&buf[..SUBCHUNK_HEADER_SIZE]);
        if !header.is_valid() {
            return None;
        }
        let payload_len = header.payload_len as usize;
        if payload_len > MAX_SUBCHUNK_PAYLOAD_LEN {
            return None;
        }
        let expected_end = SUBCHUNK_HEADER_SIZE + payload_len;
        if expected_end > buf.len() {
            return None;
        }
        let payload = buf[SUBCHUNK_HEADER_SIZE..expected_end].to_vec();
        Some(Self { header, payload })
    }
}

/// Packet 0x0E: Discrete World Event (explosions FX, eating food, tool use, fire ignite).
/// Exact size: 36 bytes (4B SC header + 4B seq + 28B WorldEventFFI), Alignment: 4 bytes.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct PacketWorldEvent {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub seq: u32,
    pub event: WorldEventFFI,
}

impl PacketWorldEvent {
    pub fn new(seq: u32, event: WorldEventFFI) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_WORLD_EVENT,
            seq,
            event,
        }
    }

    /// Constructs a `PacketWorldEvent` with `player_id` (0..=7) packed into bits 30..28 of `seq`
    /// and stamped into `event.player_id` so header sender and payload stay consistent.
    pub fn with_sender(player_id: u8, raw_seq: u32, mut event: WorldEventFFI) -> Self {
        let masked_id = player_id & 0x07;
        event.player_id = masked_id;
        Self::new(pack_seq_with_sender(masked_id, raw_seq), event)
    }

    pub const fn sender_id(&self) -> u8 {
        ((self.seq & ACK_SENDER_MASK) >> ACK_SENDER_SHIFT) as u8
    }

    pub const fn raw_seq(&self) -> u32 {
        self.seq & SEQ_MASK_25
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_WORLD_EVENT
    }
}

/// Packet 0x0B: Authoritative Pickable / Ground Item Lifecycle Packet.
/// Exact size: 48 bytes (4B SC header + 4B seq + 40B PickableEventFFI), Alignment: 4 bytes.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct PacketItemDrop {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub seq: u32,
    pub event: PickableEventFFI,
}

impl PacketItemDrop {
    pub fn new(seq: u32, event: PickableEventFFI) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_ITEM_DROP,
            seq,
            event,
        }
    }

    /// Constructs a `PacketItemDrop` with `sender_id` (0..=7) packed into bits 30..28 of `seq`.
    /// For client-originated requests (`DropRequest`, `PickupRequest`), stamps `event.player_id`
    /// with `sender_id`. For Host-originated actions (`Spawn`, `Despawn`, `PickupGrant`), preserves
    /// `event.player_id` (target recipient for `PickupGrant`/snapshot or dropper id for broadcast).
    pub fn with_sender(sender_id: u8, raw_seq: u32, mut event: PickableEventFFI) -> Self {
        let masked_id = sender_id & 0x07;
        if event.action == PICKABLE_ACTION_DROP_REQUEST
            || event.action == PICKABLE_ACTION_PICKUP_REQUEST
        {
            event.player_id = masked_id;
        }
        Self::new(pack_seq_with_sender(masked_id, raw_seq), event)
    }

    pub const fn sender_id(&self) -> u8 {
        ((self.seq & ACK_SENDER_MASK) >> ACK_SENDER_SHIFT) as u8
    }

    pub const fn raw_seq(&self) -> u32 {
        self.seq & SEQ_MASK_25
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_ITEM_DROP
    }
}

/// Packet 0x10: Authoritative Container (Chest/Furnace/Dispenser) & Sign Sync Packet.
/// Exact size: 168 bytes (4B SC header + 4B seq + 160B ContainerSyncFFI), Alignment: 4 bytes.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct PacketContainerSync {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub seq: u32,
    pub data: ContainerSyncFFI,
}

impl PacketContainerSync {
    pub fn new(seq: u32, data: ContainerSyncFFI) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_CONTAINER_SYNC,
            seq,
            data,
        }
    }

    /// Constructs a `PacketContainerSync` with `sender_id` (0..=7) packed into bits 30..28 of `seq`.
    /// For client-originated requests (`SlotDeltaRequest`, `OpenQuery`, `SignEditRequest`), stamps
    /// `data.player_id` with `sender_id`. For Host-originated `FullSync`, preserves `data.player_id`
    /// (`0` = broadcast to all clients, `1..=7` = unicast to target client).
    pub fn with_sender(sender_id: u8, raw_seq: u32, mut data: ContainerSyncFFI) -> Self {
        let masked_id = sender_id & 0x07;
        if data.action == CONTAINER_ACTION_SLOT_DELTA_REQUEST
            || data.action == CONTAINER_ACTION_OPEN_QUERY
            || data.action == CONTAINER_ACTION_SIGN_EDIT_REQUEST
        {
            data.player_id = masked_id;
        }
        Self::new(pack_seq_with_sender(masked_id, raw_seq), data)
    }

    pub const fn sender_id(&self) -> u8 {
        ((self.seq & ACK_SENDER_MASK) >> ACK_SENDER_SHIFT) as u8
    }

    pub const fn raw_seq(&self) -> u32 {
        self.seq & SEQ_MASK_25
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_CONTAINER_SYNC
    }
}

/// Packet 0x11: Authoritative Projectile Sync Packet.
/// Exact size: 56 bytes (4B SC header + 4B seq + 48B ProjectileSyncFFI), Alignment: 4 bytes.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct PacketProjectileSync {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub seq: u32,
    pub data: ProjectileSyncFFI,
}

impl PacketProjectileSync {
    pub fn new(seq: u32, data: ProjectileSyncFFI) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_PROJECTILE_SYNC,
            seq,
            data,
        }
    }

    /// Constructs a `PacketProjectileSync` with `sender_id` (0..=7) packed into bits 30..28 of `seq`.
    /// For client-originated `SpawnRequest (4)`, stamps `data.owner_id = sender_id`.
    /// For Host-originated `Spawn/State/Despawn`, preserves `data.owner_id`.
    pub fn with_sender(sender_id: u8, raw_seq: u32, mut data: ProjectileSyncFFI) -> Self {
        let masked_id = sender_id & 0x07;
        if data.action == PROJECTILE_ACTION_SPAWN_REQUEST {
            data.owner_id = masked_id;
        }
        Self::new(pack_seq_with_sender(masked_id, raw_seq), data)
    }

    pub const fn sender_id(&self) -> u8 {
        ((self.seq & ACK_SENDER_MASK) >> ACK_SENDER_SHIFT) as u8
    }

    pub const fn raw_seq(&self) -> u32 {
        self.seq & SEQ_MASK_25
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_PROJECTILE_SYNC
    }
}

/// Packet 0x12: Authoritative Combat, Damage, Vital Sync, Respawn & PvP Config Packet.
/// Exact size: 44 bytes (4B SC header + 4B seq + 36B CombatEventFFI), Alignment: 4 bytes.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct PacketCombatEvent {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub seq: u32,
    pub data: CombatEventFFI,
}

impl PacketCombatEvent {
    pub fn new(seq: u32, data: CombatEventFFI) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_COMBAT_EVENT,
            seq,
            data,
        }
    }

    /// Constructs a `PacketCombatEvent` with `sender_id` (0..=7) packed into bits 30..28 of `seq`.
    /// - For Client `AttackRequest (1)`: stamps `data.attacker_id = sender_id`.
    /// - For Client `VitalSync (3)` / `RespawnNotice (4)` (`sender_id != 0`): stamps `data.target_id = sender_id`.
    /// - For Host packets (`sender_id == 0`): preserves `attacker_id` and `target_id`.
    pub fn with_sender(sender_id: u8, raw_seq: u32, mut data: CombatEventFFI) -> Self {
        let masked_id = sender_id & 0x07;
        if data.action == COMBAT_ACTION_ATTACK_REQUEST {
            data.attacker_id = masked_id;
        } else if masked_id != 0
            && (data.action == COMBAT_ACTION_VITAL_SYNC
                || data.action == COMBAT_ACTION_RESPAWN_NOTICE)
        {
            data.target_id = masked_id;
        }
        Self::new(pack_seq_with_sender(masked_id, raw_seq), data)
    }

    pub const fn sender_id(&self) -> u8 {
        ((self.seq & ACK_SENDER_MASK) >> ACK_SENDER_SHIFT) as u8
    }

    pub const fn raw_seq(&self) -> u32 {
        self.seq & SEQ_MASK_25
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_COMBAT_EVENT
    }
}

/// Packet 0x0C: Authoritative Fauna & Living Creature Synchronization Packet.
/// Exact size: 64 bytes (4B SC header + 4B seq + 56B CreatureSyncFFI), Alignment: 4 bytes.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct PacketCreatureSync {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub seq: u32,
    pub data: CreatureSyncFFI,
}

impl PacketCreatureSync {
    pub fn new(seq: u32, data: CreatureSyncFFI) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_CREATURE_SYNC,
            seq,
            data,
        }
    }

    /// Constructs a `PacketCreatureSync` with `sender_id` (0..=7) packed into bits 30..28 of `seq`.
    /// For client-originated `AttackRequest (5)`, stamps `data.player_id = sender_id`.
    /// For Host-originated `Spawn/State/Despawn/Event`, preserves `data.player_id`
    /// (`0` = broadcast, `1..=7` = unicast target when `IsSnapshot` is set on `Spawn`).
    pub fn with_sender(sender_id: u8, raw_seq: u32, mut data: CreatureSyncFFI) -> Self {
        let masked_id = sender_id & 0x07;
        if data.action == CREATURE_ACTION_ATTACK_REQUEST {
            data.player_id = masked_id;
        }
        Self::new(pack_seq_with_sender(masked_id, raw_seq), data)
    }

    pub const fn sender_id(&self) -> u8 {
        ((self.seq & ACK_SENDER_MASK) >> ACK_SENDER_SHIFT) as u8
    }

    pub const fn raw_seq(&self) -> u32 {
        self.seq & SEQ_MASK_25
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_CREATURE_SYNC
    }
}

/// Packet 0x0F: Authoritative Room Social, Chat, Profile, UX & Player Persistence Packet.
/// Exact size: 156 bytes (4B SC header + 4B seq + 148B RoomSocialFFI), Alignment: 4 bytes.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PacketRoomSocial {
    pub magic: [u8; 2],
    pub version: u8,
    pub packet_type: u8,
    pub seq: u32,
    pub data: RoomSocialFFI,
}

unsafe impl Zeroable for PacketRoomSocial {}
unsafe impl Pod for PacketRoomSocial {}

impl PacketRoomSocial {
    pub fn new(seq: u32, data: RoomSocialFFI) -> Self {
        Self {
            magic: MAGIC,
            version: PROTOCOL_VERSION,
            packet_type: PACKET_TYPE_ROOM_SOCIAL,
            seq,
            data,
        }
    }

    /// Constructs a `PacketRoomSocial` with `wire_sender_id` (`0..=7`) packed into bits 30..28 of `seq`.
    /// - For client-originated packets (`wire_sender_id != 0`): forces `data.sender_id = wire_sender_id`,
    ///   strips `SOCIAL_FLAG_IS_SYSTEM_MESSAGE` on `ChatMessage (1)`, and forces `data.target_id = 0`
    ///   on `PlayerStateChunk (6)`.
    /// - For Host-originated packets (`wire_sender_id == 0`): preserves `data.sender_id`, `data.target_id`,
    ///   and `data.flags` so Host can broadcast/unicast room chat, profiles, kicks, TimeOfDayMode,
    ///   and saved player profiles cleanly.
    pub fn with_sender(wire_sender_id: u8, raw_seq: u32, mut data: RoomSocialFFI) -> Self {
        let masked_id = wire_sender_id & 0x07;
        let clamped_len = (data.payload_len as usize).min(SOCIAL_MAX_PAYLOAD_LEN);
        data.payload_len = clamped_len as u16;
        if clamped_len < SOCIAL_MAX_PAYLOAD_LEN {
            data.payload[clamped_len..].fill(0);
        }
        if masked_id != 0 {
            data.sender_id = masked_id;
            if data.action == SOCIAL_ACTION_CHAT_MESSAGE {
                data.flags &= !SOCIAL_FLAG_IS_SYSTEM_MESSAGE;
            } else if data.action == SOCIAL_ACTION_PLAYER_STATE_CHUNK {
                data.target_id = 0;
            }
        }
        Self::new(pack_seq_with_sender(masked_id, raw_seq), data)
    }

    pub const fn sender_id(&self) -> u8 {
        ((self.seq & ACK_SENDER_MASK) >> ACK_SENDER_SHIFT) as u8
    }

    pub const fn raw_seq(&self) -> u32 {
        self.seq & SEQ_MASK_25
    }

    pub fn is_valid(&self) -> bool {
        self.magic == MAGIC
            && self.version == PROTOCOL_VERSION
            && self.packet_type == PACKET_TYPE_ROOM_SOCIAL
            && (self.data.payload_len as usize) <= SOCIAL_MAX_PAYLOAD_LEN
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::mem::{align_of, offset_of, size_of};

    #[test]
    fn test_packet_pickup_event_layout() {
        assert_eq!(size_of::<PacketPickupEvent>(), 24);
        assert_eq!(align_of::<PacketPickupEvent>(), 4);
        assert_eq!(offset_of!(PacketPickupEvent, magic), 0);
        assert_eq!(offset_of!(PacketPickupEvent, version), 2);
        assert_eq!(offset_of!(PacketPickupEvent, packet_type), 3);
        assert_eq!(offset_of!(PacketPickupEvent, seq), 4);
        assert_eq!(offset_of!(PacketPickupEvent, pickup), 8);

        let packet = PacketPickupEvent::new(
            7,
            PickupEventFFI {
                pos_x: 12.5,
                pos_y: 64.0,
                pos_z: -8.25,
                value: 42,
            },
        );
        assert!(packet.is_valid());
        let bytes = bytemuck::bytes_of(&packet);
        assert_eq!(bytes.len(), 24);
        let recovered: &PacketPickupEvent = bytemuck::from_bytes(bytes);
        assert_eq!(recovered, &packet);
    }

    #[test]
    fn test_packet_world_handshake_layout() {
        assert_eq!(size_of::<PacketWorldHandshake>(), 96);
        assert_eq!(align_of::<PacketWorldHandshake>(), 4);
        assert_eq!(offset_of!(PacketWorldHandshake, magic), 0);
        assert_eq!(offset_of!(PacketWorldHandshake, version), 2);
        assert_eq!(offset_of!(PacketWorldHandshake, packet_type), 3);
        assert_eq!(offset_of!(PacketWorldHandshake, handshake), 4);
    }

    #[test]
    fn test_packet_player_state_layout() {
        assert_eq!(size_of::<PacketPlayerState>(), 32);
        assert_eq!(align_of::<PacketPlayerState>(), 4);
        assert_eq!(offset_of!(PacketPlayerState, magic), 0);
        assert_eq!(offset_of!(PacketPlayerState, version), 2);
        assert_eq!(offset_of!(PacketPlayerState, packet_type), 3);
        assert_eq!(offset_of!(PacketPlayerState, seq), 4);
        assert_eq!(offset_of!(PacketPlayerState, state), 8);
    }

    #[test]
    fn test_packet_block_change_layout() {
        assert_eq!(size_of::<PacketBlockChange>(), 24);
        assert_eq!(align_of::<PacketBlockChange>(), 4);
        assert_eq!(offset_of!(PacketBlockChange, magic), 0);
        assert_eq!(offset_of!(PacketBlockChange, version), 2);
        assert_eq!(offset_of!(PacketBlockChange, packet_type), 3);
        assert_eq!(offset_of!(PacketBlockChange, seq), 4);
        assert_eq!(offset_of!(PacketBlockChange, block_change), 8);
    }

    #[test]
    fn test_packet_heartbeat_layout() {
        assert_eq!(size_of::<PacketHeartbeat>(), 5);
        assert_eq!(align_of::<PacketHeartbeat>(), 1);
        assert_eq!(offset_of!(PacketHeartbeat, magic), 0);
        assert_eq!(offset_of!(PacketHeartbeat, version), 2);
        assert_eq!(offset_of!(PacketHeartbeat, packet_type), 3);
        assert_eq!(offset_of!(PacketHeartbeat, player_id), 4);
    }

    #[test]
    fn test_packet_ack_layout() {
        assert_eq!(size_of::<PacketAck>(), 8);
        assert_eq!(align_of::<PacketAck>(), 4);
        assert_eq!(offset_of!(PacketAck, magic), 0);
        assert_eq!(offset_of!(PacketAck, version), 2);
        assert_eq!(offset_of!(PacketAck, packet_type), 3);
        assert_eq!(offset_of!(PacketAck, ack_seq), 4);
    }

    #[test]
    fn test_packet_chunk_fragment_layout() {
        assert_eq!(size_of::<PacketChunkFragment>(), 1042);
        assert_eq!(align_of::<PacketChunkFragment>(), 1);
        assert_eq!(offset_of!(PacketChunkFragment, magic), 0);
        assert_eq!(offset_of!(PacketChunkFragment, version), 2);
        assert_eq!(offset_of!(PacketChunkFragment, packet_type), 3);
        assert_eq!(offset_of!(PacketChunkFragment, chunk_x), 4);
        assert_eq!(offset_of!(PacketChunkFragment, chunk_z), 8);
        assert_eq!(offset_of!(PacketChunkFragment, frag_index), 12);
        assert_eq!(offset_of!(PacketChunkFragment, total_frags), 14);
        assert_eq!(offset_of!(PacketChunkFragment, payload_len), 16);
        assert_eq!(offset_of!(PacketChunkFragment, data), 18);
    }

    #[test]
    fn test_packet_room_register_layout() {
        assert_eq!(size_of::<PacketRoomRegister>(), 16);
        assert_eq!(align_of::<PacketRoomRegister>(), 2);
        assert_eq!(offset_of!(PacketRoomRegister, magic), 0);
        assert_eq!(offset_of!(PacketRoomRegister, version), 2);
        assert_eq!(offset_of!(PacketRoomRegister, packet_type), 3);
        assert_eq!(offset_of!(PacketRoomRegister, role), 4);
        assert_eq!(offset_of!(PacketRoomRegister, player_id), 5);
        assert_eq!(offset_of!(PacketRoomRegister, reserved), 6);
        assert_eq!(offset_of!(PacketRoomRegister, room_code), 8);
        assert_eq!(offset_of!(PacketRoomRegister, padding), 14);

        let packet = PacketRoomRegister::new(1, 0, *b"SC7X9K");
        assert!(packet.is_valid());
        let bytes = bytemuck::bytes_of(&packet);
        assert_eq!(bytes.len(), 16);
        let recovered: &PacketRoomRegister = bytemuck::from_bytes(bytes);
        assert_eq!(recovered, &packet);
    }

    #[test]
    fn test_packet_room_peer_info_layout() {
        assert_eq!(size_of::<PacketRoomPeerInfo>(), 20);
        assert_eq!(align_of::<PacketRoomPeerInfo>(), 4);
        assert_eq!(offset_of!(PacketRoomPeerInfo, magic), 0);
        assert_eq!(offset_of!(PacketRoomPeerInfo, version), 2);
        assert_eq!(offset_of!(PacketRoomPeerInfo, packet_type), 3);
        assert_eq!(offset_of!(PacketRoomPeerInfo, status), 4);
        assert_eq!(offset_of!(PacketRoomPeerInfo, assigned_client_id), 5);
        assert_eq!(offset_of!(PacketRoomPeerInfo, peer_port), 6);
        assert_eq!(offset_of!(PacketRoomPeerInfo, peer_ipv4), 8);
        assert_eq!(offset_of!(PacketRoomPeerInfo, room_code), 12);
        assert_eq!(offset_of!(PacketRoomPeerInfo, padding), 18);

        let packet = PacketRoomPeerInfo::new(1, 2, 28910, 0x7F000001, *b"SC7X9K");
        assert!(packet.is_valid());
        let bytes = bytemuck::bytes_of(&packet);
        assert_eq!(bytes.len(), 20);
        let recovered: &PacketRoomPeerInfo = bytemuck::from_bytes(bytes);
        assert_eq!(recovered, &packet);
    }

    #[test]
    fn test_packet_ping_pong_layout() {
        assert_eq!(size_of::<PacketPingPong>(), 16);
        assert_eq!(align_of::<PacketPingPong>(), 8);
        assert_eq!(offset_of!(PacketPingPong, magic), 0);
        assert_eq!(offset_of!(PacketPingPong, version), 2);
        assert_eq!(offset_of!(PacketPingPong, packet_type), 3);
        assert_eq!(offset_of!(PacketPingPong, is_pong), 4);
        assert_eq!(offset_of!(PacketPingPong, player_id), 5);
        assert_eq!(offset_of!(PacketPingPong, padding), 6);
        assert_eq!(offset_of!(PacketPingPong, timestamp_ms), 8);

        let packet = PacketPingPong::new(0, 1, 1700000000000);
        assert!(packet.is_valid());
        let bytes = bytemuck::bytes_of(&packet);
        assert_eq!(bytes.len(), 16);
        let recovered: &PacketPingPong = bytemuck::from_bytes(bytes);
        assert_eq!(recovered, &packet);
    }

    #[test]
    fn test_sub_chunk_sync_header_layout() {
        assert_eq!(size_of::<SubChunkSyncHeader>(), SUBCHUNK_HEADER_SIZE);
        assert_eq!(size_of::<SubChunkSyncHeader>(), 20);
        assert_eq!(align_of::<SubChunkSyncHeader>(), 4);
        assert_eq!(offset_of!(SubChunkSyncHeader, magic), 0);
        assert_eq!(offset_of!(SubChunkSyncHeader, version), 2);
        assert_eq!(offset_of!(SubChunkSyncHeader, packet_type), 3);
        assert_eq!(offset_of!(SubChunkSyncHeader, seq_id), 4);
        assert_eq!(offset_of!(SubChunkSyncHeader, chunk_x), 8);
        assert_eq!(offset_of!(SubChunkSyncHeader, chunk_z), 12);
        assert_eq!(offset_of!(SubChunkSyncHeader, sub_y), 16);
        assert_eq!(offset_of!(SubChunkSyncHeader, encoding_mode), 17);
        assert_eq!(offset_of!(SubChunkSyncHeader, payload_len), 18);
    }

    #[test]
    fn test_packet_sub_chunk_sync_roundtrip_and_limits() {
        // Variable payload roundtrip
        let payload = vec![0xABu8; 280];
        let pkt = PacketSubChunkSync::new(42, -7, 19, 5, 2, payload.clone());
        assert!(pkt.is_valid());
        let wire = pkt.encode_wire();
        assert_eq!(wire.len(), 300);
        assert!(wire.len() <= MAX_SUBCHUNK_WIRE_BYTES);

        let decoded = PacketSubChunkSync::decode_wire(&wire).expect("decode_wire must succeed");
        assert_eq!(decoded, pkt);
        assert_eq!(decoded.header.seq_id, 42);
        assert_eq!(decoded.header.chunk_x, -7);
        assert_eq!(decoded.header.chunk_z, 19);
        assert_eq!(decoded.header.sub_y, 5);
        assert_eq!(decoded.header.encoding_mode, 2);
        assert_eq!(decoded.header.payload_len, 280);
        assert_eq!(decoded.payload, payload);

        // Max payload roundtrip (20 + 1152 = 1172 <= 1200)
        let max_payload: Vec<u8> = (0..MAX_SUBCHUNK_PAYLOAD_LEN).map(|i| (i & 0xFF) as u8).collect();
        let max_pkt = PacketSubChunkSync::new(0x7FFF_FFFF, 100, -200, 15, 1, max_payload.clone());
        let max_wire = max_pkt.encode_wire();
        assert_eq!(max_wire.len(), SUBCHUNK_HEADER_SIZE + MAX_SUBCHUNK_PAYLOAD_LEN);
        assert!(max_wire.len() <= MAX_SUBCHUNK_WIRE_BYTES);
        let decoded_max = PacketSubChunkSync::decode_wire(&max_wire).expect("max decode must succeed");
        assert_eq!(decoded_max, max_pkt);

        // Validation failure cases
        assert!(PacketSubChunkSync::decode_wire(&max_wire[..19]).is_none());
        let oversized = vec![0u8; MAX_SUBCHUNK_WIRE_BYTES + 1];
        assert!(PacketSubChunkSync::decode_wire(&oversized).is_none());

        let mut bad_magic = wire.clone();
        bad_magic[0] = 0x00;
        assert!(PacketSubChunkSync::decode_wire(&bad_magic).is_none());

        let mut bad_type = wire.clone();
        bad_type[3] = PACKET_TYPE_ACK;
        assert!(PacketSubChunkSync::decode_wire(&bad_type).is_none());

        let mut bad_len = wire.clone();
        let over_payload = (MAX_SUBCHUNK_PAYLOAD_LEN as u16 + 1).to_le_bytes();
        bad_len[18] = over_payload[0];
        bad_len[19] = over_payload[1];
        assert!(PacketSubChunkSync::decode_wire(&bad_len).is_none());

        // Truncated wire relative to declared payload_len
        assert!(PacketSubChunkSync::decode_wire(&wire[..wire.len() - 1]).is_none());
    }

    #[test]
    fn test_pack_unpack_ack_seq_and_packet_ack_from_parts() {
        for is_subchunk in [false, true] {
            for acker_id in 0u8..=7 {
                for origin_id in 0u8..=7 {
                    for raw_seq in [0u32, 1, 42, 0x00FF_1234, SEQ_MASK_25] {
                        let packed = pack_ack_seq(is_subchunk, acker_id, origin_id, raw_seq);
                        assert_eq!((packed & SUBCHUNK_ACK_FLAG) != 0, is_subchunk);
                        assert_eq!(
                            unpack_ack_seq(packed),
                            (is_subchunk, acker_id, origin_id, raw_seq)
                        );

                        let ack = PacketAck::from_parts(is_subchunk, acker_id, origin_id, raw_seq);
                        assert!(ack.is_valid());
                        assert_eq!(ack.ack_seq, packed);
                        assert_eq!(ack.unpack(), (is_subchunk, acker_id, origin_id, raw_seq));
                    }
                }
            }
        }

        // Inputs exceeding 3-bit ids or 25-bit raw_seq are masked cleanly
        let masked = pack_ack_seq(true, 0xFF, 0xFE, 0xFFFF_FFFF);
        assert_eq!(unpack_ack_seq(masked), (true, 7, 6, SEQ_MASK_25));
        let masked_ack = PacketAck::from_parts(false, 9, 10, SEQ_MASK_25 + 5);
        assert_eq!(masked_ack.unpack(), (false, 1, 2, 4));
    }

    #[test]
    fn test_packet_block_change_and_pickup_with_sender() {
        let bc = BlockChangeFFI {
            x: -12,
            y: 64,
            z: 300,
            cell_value: 0x0001_0007,
        };
        for player_id in 0u8..=7 {
            for raw_seq in [1u32, 99, ACK_SEQ_MASK] {
                let pkt = PacketBlockChange::with_sender(player_id, raw_seq, bc);
                assert!(pkt.is_valid());
                assert_eq!(pkt.player_id(), player_id);
                assert_eq!(pkt.raw_seq(), raw_seq);
                assert_eq!(pkt.block_change, bc);
                assert_eq!(size_of::<PacketBlockChange>(), 24);
            }
        }
        let masked_bc = PacketBlockChange::with_sender(10, 0xF000_0005, bc);
        assert_eq!(masked_bc.player_id(), 2);
        assert_eq!(masked_bc.raw_seq(), 5);

        let pickup = PickupEventFFI {
            pos_x: 1.5,
            pos_y: 70.0,
            pos_z: -9.25,
            value: 17,
        };
        for picker_id in 0u8..=7 {
            for raw_seq in [1u32, 512, ACK_SEQ_MASK] {
                let pkt = PacketPickupEvent::with_sender(picker_id, raw_seq, pickup);
                assert!(pkt.is_valid());
                assert_eq!(pkt.picker_id(), picker_id);
                assert_eq!(pkt.raw_seq(), raw_seq);
                assert_eq!(pkt.pickup, pickup);
                assert_eq!(size_of::<PacketPickupEvent>(), 24);
            }
        }
        let masked_pickup = PacketPickupEvent::with_sender(15, 0x1000_0003, pickup);
        assert_eq!(masked_pickup.picker_id(), 7);
        assert_eq!(masked_pickup.raw_seq(), 3);
    }

    #[test]
    fn test_subchunk_sync_header_pack_encoding_mode() {
        for base_mode in [0u8, 1, 2, 15] {
            for target_peer_id in 0u8..=7 {
                let packed = SubChunkSyncHeader::pack_encoding_mode(base_mode, target_peer_id);
                let pkt = PacketSubChunkSync::new(
                    77,
                    -3,
                    11,
                    4,
                    packed,
                    vec![1, 2, 3, 4],
                );
                assert!(pkt.is_valid());
                assert_eq!(pkt.header.base_encoding_mode(), base_mode);
                assert_eq!(pkt.header.target_peer_id(), target_peer_id);

                let wire = pkt.encode_wire();
                let decoded = PacketSubChunkSync::decode_wire(&wire).expect("decode_wire must succeed");
                assert_eq!(decoded.header.base_encoding_mode(), base_mode);
                assert_eq!(decoded.header.target_peer_id(), target_peer_id);
            }
        }
    }

    #[test]
    fn test_circular_time_of_day_shortest_arc_and_snap() {
        // Wrap forward across 1.0 -> 0.0 (midnight): shortest arc is +0.04, never -0.96
        let d_fwd = shortest_circular_tod_delta(0.02, 0.98);
        assert!((d_fwd - 0.04).abs() < 1e-9, "expected +0.04, got {d_fwd}");
        assert!(!should_snap_tod(d_fwd));

        // Wrap backward across 0.0 -> 1.0: shortest arc is -0.04, never +0.96
        let d_bwd = shortest_circular_tod_delta(0.98, 0.02);
        assert!((d_bwd - (-0.04)).abs() < 1e-9, "expected -0.04, got {d_bwd}");
        assert!(!should_snap_tod(d_bwd));

        // Large jump (> 0.10, e.g. sleeping or Creative day button) must trigger direct snap
        let d_jump = shortest_circular_tod_delta(0.35, 0.90);
        assert!((d_jump - 0.45).abs() < 1e-9, "expected +0.45, got {d_jump}");
        assert!(should_snap_tod(d_jump));
        let (snapped, did_snap) = step_circular_tod(0.90, 0.35, 0.15, 0.02);
        assert!(did_snap);
        assert!((snapped - 0.35).abs() < 1e-9);

        // Smooth convergence across midnight never oscillates and converges to < 0.001
        let mut cur = 0.97;
        let target = 0.03;
        for _ in 0..80 {
            let (next, did_snap_iter) = step_circular_tod(cur, target, 0.15, 0.01);
            assert!(!did_snap_iter);
            cur = next;
        }
        assert!(
            shortest_circular_tod_delta(target, cur).abs() < 0.001,
            "failed to converge smoothly across 0.0/1.0 boundary: cur={cur}"
        );

        // Negative phase values normalize cleanly into [0.0, 1.0)
        assert!((normalize_unit_phase(-0.25) - 0.75).abs() < 1e-9);
        assert_eq!(normalize_unit_phase(f64::NAN), 0.0);
    }

    #[test]
    fn test_packet_world_event_layout_and_sender() {
        use crate::ffi_types::{
            WORLD_EVENT_EAT_FOOD, WORLD_EVENT_EXPLOSION_FX, WORLD_EVENT_FIRE_IGNITE,
            WORLD_EVENT_TOOL_USE,
        };

        assert_eq!(size_of::<PacketWorldEvent>(), 36);
        assert_eq!(align_of::<PacketWorldEvent>(), 4);
        assert_eq!(offset_of!(PacketWorldEvent, magic), 0);
        assert_eq!(offset_of!(PacketWorldEvent, version), 2);
        assert_eq!(offset_of!(PacketWorldEvent, packet_type), 3);
        assert_eq!(offset_of!(PacketWorldEvent, seq), 4);
        assert_eq!(offset_of!(PacketWorldEvent, event), 8);

        let base_event = WorldEventFFI {
            event_type: WORLD_EVENT_EXPLOSION_FX,
            player_id: 99,
            flags: 0x03,
            reserved: 0,
            x: -42.5,
            y: 70.25,
            z: 18.75,
            param_i32: 123,
            param_f32: 320.5,
            extra_u32: 0x1234_5678,
        };

        for player_id in 0u8..=7 {
            for raw_seq in [1u32, 77, SEQ_MASK_25] {
                let pkt = PacketWorldEvent::with_sender(player_id, raw_seq, base_event);
                assert!(pkt.is_valid());
                assert_eq!(pkt.packet_type, PACKET_TYPE_WORLD_EVENT);
                assert_eq!(pkt.sender_id(), player_id);
                assert_eq!(pkt.raw_seq(), raw_seq);
                assert_eq!(pkt.event.player_id, player_id);

                let bytes = bytemuck::bytes_of(&pkt);
                assert_eq!(bytes.len(), 36);
                let recovered: &PacketWorldEvent = bytemuck::from_bytes(bytes);
                assert_eq!(recovered, &pkt);
            }
        }

        // Inputs exceeding 3-bit sender_id or 25-bit raw_seq are masked cleanly
        let masked = PacketWorldEvent::with_sender(
            13,
            0xFE00_0009,
            WorldEventFFI {
                event_type: WORLD_EVENT_FIRE_IGNITE,
                ..base_event
            },
        );
        assert!(masked.is_valid());
        assert_eq!(masked.sender_id(), 5);
        assert_eq!(masked.event.player_id, 5);
        assert_eq!(masked.raw_seq(), 9);

        // Invalid magic / version / packet_type rejected
        let mut invalid = PacketWorldEvent::new(
            1,
            WorldEventFFI {
                event_type: WORLD_EVENT_EAT_FOOD,
                ..base_event
            },
        );
        assert!(invalid.is_valid());
        invalid.packet_type = PACKET_TYPE_PICKUP_EVENT;
        assert!(!invalid.is_valid());
        let mut bad_ver = PacketWorldEvent::new(
            2,
            WorldEventFFI {
                event_type: WORLD_EVENT_TOOL_USE,
                ..base_event
            },
        );
        bad_ver.version = 2;
        assert!(!bad_ver.is_valid());
    }

    #[test]
    fn test_packet_item_drop_layout_and_sender() {
        use crate::ffi_types::{
            PICKABLE_ACTION_DESPAWN, PICKABLE_ACTION_DROP_REQUEST, PICKABLE_ACTION_PICKUP_GRANT,
            PICKABLE_ACTION_PICKUP_REQUEST, PICKABLE_ACTION_SPAWN, PICKABLE_FLAG_IS_SNAPSHOT,
            PICKABLE_FLAG_PLAY_PICKUP_SOUND,
        };

        assert_eq!(size_of::<PacketItemDrop>(), 48);
        assert_eq!(align_of::<PacketItemDrop>(), 4);
        assert_eq!(offset_of!(PacketItemDrop, magic), 0);
        assert_eq!(offset_of!(PacketItemDrop, version), 2);
        assert_eq!(offset_of!(PacketItemDrop, packet_type), 3);
        assert_eq!(offset_of!(PacketItemDrop, seq), 4);
        assert_eq!(offset_of!(PacketItemDrop, event), 8);

        // Client DropRequest / PickupRequest stamps event.player_id = sender_id
        for action in [PICKABLE_ACTION_DROP_REQUEST, PICKABLE_ACTION_PICKUP_REQUEST] {
            for sender_id in 1u8..=7 {
                for raw_seq in [1u32, 42, SEQ_MASK_25] {
                    let evt = PickableEventFFI {
                        action,
                        player_id: 99,
                        flags: 0,
                        reserved: 0,
                        net_id: 55,
                        item_value: 21,
                        item_count: 4,
                        x: 10.5,
                        y: 65.0,
                        z: -3.25,
                        vx: 1.0,
                        vy: 2.0,
                        vz: -1.5,
                    };
                    let pkt = PacketItemDrop::with_sender(sender_id, raw_seq, evt);
                    assert!(pkt.is_valid());
                    assert_eq!(pkt.packet_type, PACKET_TYPE_ITEM_DROP);
                    assert_eq!(pkt.sender_id(), sender_id);
                    assert_eq!(pkt.raw_seq(), raw_seq);
                    assert_eq!(pkt.event.player_id, sender_id);

                    let bytes = bytemuck::bytes_of(&pkt);
                    assert_eq!(bytes.len(), 48);
                    let recovered: &PacketItemDrop = bytemuck::from_bytes(bytes);
                    assert_eq!(recovered, &pkt);
                }
            }
        }

        // Host PickupGrant / Spawn snapshot preserves recipient event.player_id while header sender_id == 0
        let grant_evt = PickableEventFFI {
            action: PICKABLE_ACTION_PICKUP_GRANT,
            player_id: 3,
            flags: PICKABLE_FLAG_PLAY_PICKUP_SOUND,
            reserved: 0,
            net_id: 777,
            item_value: 169,
            item_count: 2,
            x: 1.0,
            y: 64.0,
            z: 2.0,
            vx: 0.0,
            vy: 0.0,
            vz: 0.0,
        };
        let grant_pkt = PacketItemDrop::with_sender(0, 1234, grant_evt);
        assert!(grant_pkt.is_valid());
        assert_eq!(grant_pkt.sender_id(), 0);
        assert_eq!(grant_pkt.raw_seq(), 1234);
        assert_eq!(grant_pkt.event.player_id, 3);

        let snap_evt = PickableEventFFI {
            action: PICKABLE_ACTION_SPAWN,
            player_id: 4,
            flags: PICKABLE_FLAG_IS_SNAPSHOT,
            reserved: 0,
            net_id: 888,
            item_value: 4,
            item_count: 1,
            x: 5.0,
            y: 65.0,
            z: 6.0,
            vx: 0.0,
            vy: 0.2,
            vz: 0.0,
        };
        let snap_pkt = PacketItemDrop::with_sender(0, 1235, snap_evt);
        assert_eq!(snap_pkt.sender_id(), 0);
        assert_eq!(snap_pkt.event.player_id, 4);

        let mut invalid = PacketItemDrop::new(
            1,
            PickableEventFFI {
                action: PICKABLE_ACTION_DESPAWN,
                ..grant_evt
            },
        );
        assert!(invalid.is_valid());
        invalid.packet_type = PACKET_TYPE_WORLD_EVENT;
        assert!(!invalid.is_valid());
    }

    #[test]
    fn test_packet_container_sync_layout_and_sender() {
        use crate::ffi_types::{
            CONTAINER_ACTION_FULL_SYNC, CONTAINER_ACTION_OPEN_QUERY,
            CONTAINER_ACTION_SIGN_EDIT_REQUEST, CONTAINER_ACTION_SLOT_DELTA_REQUEST,
            CONTAINER_ENTITY_CHEST, CONTAINER_ENTITY_FURNACE, CONTAINER_FLAG_FORCE_REVERT,
            CONTAINER_FLAG_IS_LIT, CONTAINER_FLAG_IS_SNAPSHOT,
        };

        assert_eq!(size_of::<PacketContainerSync>(), 168);
        assert_eq!(align_of::<PacketContainerSync>(), 4);
        assert_eq!(offset_of!(PacketContainerSync, magic), 0);
        assert_eq!(offset_of!(PacketContainerSync, version), 2);
        assert_eq!(offset_of!(PacketContainerSync, packet_type), 3);
        assert_eq!(offset_of!(PacketContainerSync, seq), 4);
        assert_eq!(offset_of!(PacketContainerSync, data), 8);

        let mut base_data = ContainerSyncFFI {
            action: CONTAINER_ACTION_SLOT_DELTA_REQUEST,
            entity_type: CONTAINER_ENTITY_CHEST,
            player_id: 99,
            flags: 0,
            x: -10,
            y: 64,
            z: 22,
            progress: 0.0,
            heat_level: 0.0,
            fuel_remaining: 0.0,
            slot_count: 16,
            op_slot: 3,
            op_reserved: 0,
            slot_values: [0; 16],
            slot_counts: [0; 16],
        };
        base_data.slot_values[0] = 21;
        base_data.slot_counts[0] = 4;
        base_data.slot_values[1] = 21;
        base_data.slot_counts[1] = 3;

        // Client requests stamp data.player_id = sender_id
        for action in [
            CONTAINER_ACTION_SLOT_DELTA_REQUEST,
            CONTAINER_ACTION_OPEN_QUERY,
            CONTAINER_ACTION_SIGN_EDIT_REQUEST,
        ] {
            for sender_id in 1u8..=7 {
                for raw_seq in [1u32, 88, SEQ_MASK_25] {
                    let pkt = PacketContainerSync::with_sender(
                        sender_id,
                        raw_seq,
                        ContainerSyncFFI {
                            action,
                            ..base_data
                        },
                    );
                    assert!(pkt.is_valid());
                    assert_eq!(pkt.packet_type, PACKET_TYPE_CONTAINER_SYNC);
                    assert_eq!(pkt.sender_id(), sender_id);
                    assert_eq!(pkt.raw_seq(), raw_seq);
                    assert_eq!(pkt.data.player_id, sender_id);

                    let bytes = bytemuck::bytes_of(&pkt);
                    assert_eq!(bytes.len(), 168);
                    let recovered: &PacketContainerSync = bytemuck::from_bytes(bytes);
                    assert_eq!(recovered, &pkt);
                }
            }
        }

        // Host FullSync preserves recipient data.player_id (0 = broadcast, 1..=7 = unicast)
        let full_bcast = PacketContainerSync::with_sender(
            0,
            100,
            ContainerSyncFFI {
                action: CONTAINER_ACTION_FULL_SYNC,
                entity_type: CONTAINER_ENTITY_FURNACE,
                player_id: 0,
                flags: CONTAINER_FLAG_IS_LIT,
                progress: 0.5,
                heat_level: 1100.0,
                fuel_remaining: 32.0,
                ..base_data
            },
        );
        assert!(full_bcast.is_valid());
        assert_eq!(full_bcast.sender_id(), 0);
        assert_eq!(full_bcast.data.player_id, 0);

        let full_unicast = PacketContainerSync::with_sender(
            0,
            101,
            ContainerSyncFFI {
                action: CONTAINER_ACTION_FULL_SYNC,
                player_id: 4,
                flags: CONTAINER_FLAG_IS_SNAPSHOT | CONTAINER_FLAG_FORCE_REVERT,
                ..base_data
            },
        );
        assert_eq!(full_unicast.sender_id(), 0);
        assert_eq!(full_unicast.data.player_id, 4);

        let mut invalid = full_unicast;
        invalid.packet_type = PACKET_TYPE_ITEM_DROP;
        assert!(!invalid.is_valid());
    }

    #[test]
    fn test_packet_projectile_sync_layout_and_sender() {
        use crate::ffi_types::{
            PROJECTILE_ACTION_DESPAWN, PROJECTILE_ACTION_SPAWN, PROJECTILE_ACTION_SPAWN_REQUEST,
            PROJECTILE_ACTION_STATE, PROJECTILE_FLAG_IS_SNAPSHOT, PROJECTILE_FLAG_IS_STUCK,
        };

        assert_eq!(size_of::<PacketProjectileSync>(), 56);
        assert_eq!(align_of::<PacketProjectileSync>(), 4);
        assert_eq!(offset_of!(PacketProjectileSync, magic), 0);
        assert_eq!(offset_of!(PacketProjectileSync, version), 2);
        assert_eq!(offset_of!(PacketProjectileSync, packet_type), 3);
        assert_eq!(offset_of!(PacketProjectileSync, seq), 4);
        assert_eq!(offset_of!(PacketProjectileSync, data), 8);

        let base = ProjectileSyncFFI {
            action: PROJECTILE_ACTION_SPAWN_REQUEST,
            owner_id: 99,
            flags: 0,
            reserved: 0,
            net_id: 0,
            item_value: 228,
            x: 1.5,
            y: 66.0,
            z: -3.25,
            vx: 15.0,
            vy: 3.0,
            vz: -4.0,
            avx: 1.0,
            avy: 2.0,
            avz: 3.0,
        };

        for sender_id in 1u8..=7 {
            for raw_seq in [1u32, 77, SEQ_MASK_25] {
                let pkt = PacketProjectileSync::with_sender(sender_id, raw_seq, base);
                assert!(pkt.is_valid());
                assert_eq!(pkt.packet_type, PACKET_TYPE_PROJECTILE_SYNC);
                assert_eq!(pkt.sender_id(), sender_id);
                assert_eq!(pkt.raw_seq(), raw_seq);
                assert_eq!(pkt.data.owner_id, sender_id);

                let bytes = bytemuck::bytes_of(&pkt);
                assert_eq!(bytes.len(), 56);
                let recovered: &PacketProjectileSync = bytemuck::from_bytes(bytes);
                assert_eq!(recovered, &pkt);
            }
        }

        // Host Spawn/State/Despawn preserve data.owner_id
        for action in [
            PROJECTILE_ACTION_SPAWN,
            PROJECTILE_ACTION_STATE,
            PROJECTILE_ACTION_DESPAWN,
        ] {
            let pkt = PacketProjectileSync::with_sender(
                0,
                500,
                ProjectileSyncFFI {
                    action,
                    owner_id: 4,
                    flags: PROJECTILE_FLAG_IS_STUCK | PROJECTILE_FLAG_IS_SNAPSHOT,
                    net_id: 99,
                    ..base
                },
            );
            assert!(pkt.is_valid());
            assert_eq!(pkt.sender_id(), 0);
            assert_eq!(pkt.data.owner_id, 4);
        }

        let mut invalid = PacketProjectileSync::with_sender(0, 1, base);
        invalid.packet_type = PACKET_TYPE_COMBAT_EVENT;
        assert!(!invalid.is_valid());
    }

    #[test]
    fn test_packet_combat_event_layout_and_sender() {
        use crate::ffi_types::{
            COMBAT_ACTION_DAMAGE_APPLY, COMBAT_ACTION_PVP_CONFIG, COMBAT_FLAG_IS_ON_FIRE,
            COMBAT_FLAG_PVP_ENABLED, DAMAGE_CAUSE_EXPLOSION, COMBAT_CAUSE_SHIFT,
        };

        assert_eq!(size_of::<PacketCombatEvent>(), 44);
        assert_eq!(align_of::<PacketCombatEvent>(), 4);
        assert_eq!(offset_of!(PacketCombatEvent, magic), 0);
        assert_eq!(offset_of!(PacketCombatEvent, version), 2);
        assert_eq!(offset_of!(PacketCombatEvent, packet_type), 3);
        assert_eq!(offset_of!(PacketCombatEvent, seq), 4);
        assert_eq!(offset_of!(PacketCombatEvent, data), 8);

        let atk_req = CombatEventFFI {
            action: COMBAT_ACTION_ATTACK_REQUEST,
            attacker_id: 99,
            target_id: 0,
            flags: 0,
            amount: 4.5,
            item_value: 120,
            x: 10.0,
            y: 65.0,
            z: 20.0,
            ix: 1.0,
            iy: 0.2,
            iz: 0.0,
        };
        let pkt_req = PacketCombatEvent::with_sender(3, 42, atk_req);
        assert!(pkt_req.is_valid());
        assert_eq!(pkt_req.sender_id(), 3);
        assert_eq!(pkt_req.raw_seq(), 42);
        assert_eq!(pkt_req.data.attacker_id, 3);
        let bytes = bytemuck::bytes_of(&pkt_req);
        assert_eq!(bytes.len(), 44);
        let recovered: &PacketCombatEvent = bytemuck::from_bytes(bytes);
        assert_eq!(recovered, &pkt_req);

        // Client VitalSync / RespawnNotice stamp target_id = sender_id
        for action in [COMBAT_ACTION_VITAL_SYNC, COMBAT_ACTION_RESPAWN_NOTICE] {
            let pkt = PacketCombatEvent::with_sender(
                5,
                99,
                CombatEventFFI {
                    action,
                    target_id: 0,
                    ..atk_req
                },
            );
            assert_eq!(pkt.sender_id(), 5);
            assert_eq!(pkt.data.target_id, 5);
        }

        // Host DamageApply & PvpConfig preserve attacker_id and target_id
        let dmg = PacketCombatEvent::with_sender(
            0,
            100,
            CombatEventFFI {
                action: COMBAT_ACTION_DAMAGE_APPLY,
                attacker_id: 255,
                target_id: 2,
                flags: COMBAT_FLAG_IS_ON_FIRE | (DAMAGE_CAUSE_EXPLOSION << COMBAT_CAUSE_SHIFT),
                amount: 0.6,
                ..atk_req
            },
        );
        assert_eq!(dmg.sender_id(), 0);
        assert_eq!(dmg.data.attacker_id, 255);
        assert_eq!(dmg.data.target_id, 2);

        let pvp = PacketCombatEvent::with_sender(
            0,
            101,
            CombatEventFFI {
                action: COMBAT_ACTION_PVP_CONFIG,
                attacker_id: 0,
                target_id: 255,
                flags: COMBAT_FLAG_PVP_ENABLED,
                ..atk_req
            },
        );
        assert_eq!(pvp.sender_id(), 0);
        assert_eq!(pvp.data.target_id, 255);

        let mut invalid = pvp;
        invalid.packet_type = PACKET_TYPE_PROJECTILE_SYNC;
        assert!(!invalid.is_valid());
    }

    #[test]
    fn test_packet_creature_sync_layout_and_sender() {
        use crate::ffi_types::{
            CREATURE_ACTION_DESPAWN, CREATURE_ACTION_EVENT, CREATURE_ACTION_SPAWN,
            CREATURE_ACTION_STATE, CREATURE_FLAG_IS_HURT, CREATURE_FLAG_IS_SNAPSHOT,
            CREATURE_SOUND_PAIN,
        };

        assert_eq!(size_of::<PacketCreatureSync>(), 64);
        assert_eq!(align_of::<PacketCreatureSync>(), 4);
        assert_eq!(offset_of!(PacketCreatureSync, magic), 0);
        assert_eq!(offset_of!(PacketCreatureSync, version), 2);
        assert_eq!(offset_of!(PacketCreatureSync, packet_type), 3);
        assert_eq!(offset_of!(PacketCreatureSync, seq), 4);
        assert_eq!(offset_of!(PacketCreatureSync, data), 8);

        let base = CreatureSyncFFI {
            action: CREATURE_ACTION_ATTACK_REQUEST,
            player_id: 99,
            flags: 0,
            health_u8: 255,
            net_id: 77,
            template_hash_lo: 0x1122_3344,
            template_hash_hi: 0x5566_7788,
            x: 12.5,
            y: 65.0,
            z: -8.25,
            vx: 1.0,
            vy: 0.25,
            vz: -0.5,
            yaw: 0.75,
            pitch: -0.1,
            param_f32: 4.5,
            param_i32: 120,
        };

        for sender_id in 1u8..=7 {
            for raw_seq in [1u32, 42, SEQ_MASK_25] {
                let pkt = PacketCreatureSync::with_sender(sender_id, raw_seq, base);
                assert!(pkt.is_valid());
                assert_eq!(pkt.packet_type, PACKET_TYPE_CREATURE_SYNC);
                assert_eq!(pkt.sender_id(), sender_id);
                assert_eq!(pkt.raw_seq(), raw_seq);
                assert_eq!(pkt.data.player_id, sender_id);

                let bytes = bytemuck::bytes_of(&pkt);
                assert_eq!(bytes.len(), 64);
                let recovered: &PacketCreatureSync = bytemuck::from_bytes(bytes);
                assert_eq!(recovered, &pkt);
            }
        }

        // Host Spawn/State/Despawn/Event preserve data.player_id
        for action in [
            CREATURE_ACTION_SPAWN,
            CREATURE_ACTION_STATE,
            CREATURE_ACTION_DESPAWN,
            CREATURE_ACTION_EVENT,
        ] {
            let pkt = PacketCreatureSync::with_sender(
                0,
                321,
                CreatureSyncFFI {
                    action,
                    player_id: 3,
                    flags: CREATURE_FLAG_IS_SNAPSHOT | CREATURE_FLAG_IS_HURT,
                    param_i32: CREATURE_SOUND_PAIN,
                    ..base
                },
            );
            assert!(pkt.is_valid());
            assert_eq!(pkt.sender_id(), 0);
            assert_eq!(pkt.data.player_id, 3);
        }

        let mut invalid = PacketCreatureSync::with_sender(0, 1, base);
        invalid.packet_type = PACKET_TYPE_COMBAT_EVENT;
        assert!(!invalid.is_valid());
    }

    #[test]
    fn test_packet_room_social_layout() {
        use crate::ffi_types::{
            SOCIAL_ACTION_KICK_PLAYER, SOCIAL_ACTION_PROFILE_ANNOUNCE, SOCIAL_ACTION_ROOM_CLOSING,
            SOCIAL_ACTION_TIME_OF_DAY_MODE_SYNC, SOCIAL_FLAG_IS_SNAPSHOT,
        };

        assert_eq!(size_of::<PacketRoomSocial>(), 156);
        assert_eq!(align_of::<PacketRoomSocial>(), 4);
        assert_eq!(offset_of!(PacketRoomSocial, magic), 0);
        assert_eq!(offset_of!(PacketRoomSocial, version), 2);
        assert_eq!(offset_of!(PacketRoomSocial, packet_type), 3);
        assert_eq!(offset_of!(PacketRoomSocial, seq), 4);
        assert_eq!(offset_of!(PacketRoomSocial, data), 8);

        // Client chat strips spoofed sender_id and IsSystemMessage
        let spoof_chat = RoomSocialFFI::with_payload(
            SOCIAL_ACTION_CHAT_MESSAGE,
            0,
            255,
            SOCIAL_FLAG_IS_SYSTEM_MESSAGE,
            0,
            0xCAFE_BABE_0001_0002,
            0,
            1,
            "Hola España".as_bytes(),
        );
        let pkt_client = PacketRoomSocial::with_sender(3, 99, spoof_chat);
        assert!(pkt_client.is_valid());
        assert_eq!(pkt_client.packet_type, PACKET_TYPE_ROOM_SOCIAL);
        assert_eq!(pkt_client.sender_id(), 3);
        assert_eq!(pkt_client.raw_seq(), 99);
        assert_eq!(pkt_client.data.sender_id, 3);
        assert_eq!(pkt_client.data.flags & SOCIAL_FLAG_IS_SYSTEM_MESSAGE, 0);

        let bytes = bytemuck::bytes_of(&pkt_client);
        assert_eq!(bytes.len(), 156);
        let recovered: &PacketRoomSocial = bytemuck::from_bytes(bytes);
        assert_eq!(recovered, &pkt_client);

        // Client PlayerStateChunk forces target_id = 0 (Host)
        let chunk = RoomSocialFFI::with_payload(
            SOCIAL_ACTION_PLAYER_STATE_CHUNK,
            7,
            2,
            0,
            12,
            0x1234_5678_9ABC_DEF0,
            0,
            3,
            b"chunk0",
        );
        let pkt_chunk = PacketRoomSocial::with_sender(2, 100, chunk);
        assert_eq!(pkt_chunk.sender_id(), 2);
        assert_eq!(pkt_chunk.data.sender_id, 2);
        assert_eq!(pkt_chunk.data.target_id, 0);

        // Host packets preserve original author sender_id, target_id, and system flags
        for action in [
            SOCIAL_ACTION_CHAT_MESSAGE,
            SOCIAL_ACTION_PROFILE_ANNOUNCE,
            SOCIAL_ACTION_KICK_PLAYER,
            SOCIAL_ACTION_ROOM_CLOSING,
            SOCIAL_ACTION_TIME_OF_DAY_MODE_SYNC,
        ] {
            let data = RoomSocialFFI::with_payload(
                action,
                4,
                255,
                SOCIAL_FLAG_IS_SYSTEM_MESSAGE | SOCIAL_FLAG_IS_SNAPSHOT,
                2,
                999,
                0,
                1,
                b"ok",
            );
            let pkt_host = PacketRoomSocial::with_sender(0, 777, data);
            assert!(pkt_host.is_valid());
            assert_eq!(pkt_host.sender_id(), 0);
            assert_eq!(pkt_host.data.sender_id, 4);
            assert_eq!(pkt_host.data.target_id, 255);
            assert_ne!(pkt_host.data.flags & SOCIAL_FLAG_IS_SYSTEM_MESSAGE, 0);
        }

        let mut bad_len = pkt_client;
        bad_len.data.payload_len = 129;
        assert!(!bad_len.is_valid());
    }
}
