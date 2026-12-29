//! FFI Type Definitions for SC2-NetCore
//!
//! Strict memory layout specifications for cross-language FFI (Rust <-> C# / CLR).
//! Every struct is #[repr(C)] with exact alignment and explicit padding.

use bytemuck::{Pod, Zeroable};

/// State of a player synchronized across the FFI boundary.
///
/// Memory layout:
/// - Exact size: 24 bytes
/// - Alignment: 4 bytes
/// - Natural alignment: 1 byte (id) + 1 byte (flags) + 2 bytes (held_item_id) = 4-byte float boundary.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct PlayerStateFFI {
    /// Unique identifier for the player (0 = local player index in typical SC2 instance).
    pub player_id: u8,
    /// Packed bitflags for actions (bit 0: creative fly, bit 1: digging/swinging, bit 2: sneaking).
    pub action_flags: u8,
    /// ID / value of the item or block currently equipped in the player's active hand.
    pub held_item_id: u16,
    /// World position X (floating-point coordinates).
    pub pos_x: f32,
    /// World position Y (altitude / height).
    pub pos_y: f32,
    /// World position Z (floating-point coordinates).
    pub pos_z: f32,
    /// Camera / entity horizontal rotation in radians or degrees.
    pub yaw: f32,
    /// Camera / entity vertical elevation angle.
    pub pitch: f32,
}

/// Block change event synchronized across the FFI boundary.
///
/// Memory layout:
/// - Exact size: 16 bytes
/// - Alignment: 4 bytes
/// - Zero implicit padding.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Pod, Zeroable)]
pub struct BlockChangeFFI {
    /// Terrain block coordinate X.
    pub x: i32,
    /// Terrain block coordinate Y (altitude: 0..255).
    pub y: i32,
    /// Terrain block coordinate Z.
    pub z: i32,
    /// Survivalcraft 2 block cell value (block index + light + data values).
    pub cell_value: i32,
}

/// Ground item that a local player collected, synchronized across the FFI boundary.
///
/// A `Pickable` lives independently on each endpoint (both worlds spawn one from the same block
/// break), so the only shared identity is what it is and where it was. The receiver matches on
/// value + position instead of an id.
///
/// Memory layout:
/// - Exact size: 16 bytes
/// - Alignment: 4 bytes
/// - Zero implicit padding.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct PickupEventFFI {
    /// World position X of the item when it left the ground.
    pub pos_x: f32,
    /// World position Y of the item when it left the ground.
    pub pos_y: f32,
    /// World position Z of the item when it left the ground.
    pub pos_z: f32,
    /// Block/item contents value (`Terrain.ExtractContents` of the pickable).
    pub value: i32,
}

/// World handshake metadata synchronized across the FFI boundary.
///
/// Memory layout:
/// - Exact size: 92 bytes
/// - Alignment: 4 bytes
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct WorldHandshakeFFI {
    pub seed_int: i32,
    /// Whole-second part of the Host clock lives at offset 12; this is the sub-second remainder.
    /// Splitting the double across two f32s keeps the clock exact without breaking the 4-byte
    /// alignment or the 92-byte size the Relay hard-codes.
    pub total_elapsed_remainder: f32,
    pub time_of_day_offset: f32,
    pub total_elapsed_whole: f32,
    pub game_mode: u8,
    pub terrain_gen_mode: u8,
    pub sea_level_offset: i16,
    pub temperature_offset: f32,
    pub humidity_offset: f32,
    pub biome_size: f32,
    pub host_x: f32,
    pub host_y: f32,
    pub host_z: f32,
    /// Host weather mirror, packed into the former 16 reserved bytes so the packet stays 96 bytes.
    /// These are the exact values SubsystemWeather feeds its renderer; the client overwrites its own.
    pub fog_intensity: f32,
    pub fog_progress: f32,
    pub precipitation_intensity: f32,
    /// WorldSettings.TimeOfYear, the accumulator behind SubsystemSeasons and the sky's season tilt.
    pub time_of_year: f32,
    pub seed_str: [u8; 32],
}

unsafe impl Zeroable for WorldHandshakeFFI {}
unsafe impl Pod for WorldHandshakeFFI {}

impl WorldHandshakeFFI {
    pub fn new(
        seed_int: i32,
        total_elapsed_remainder: f32,
        game_mode: u8,
        terrain_gen_mode: u8,
        host_x: f32,
        host_y: f32,
        host_z: f32,
        seed_slice: &[u8],
    ) -> Self {
        let mut seed_str = [0u8; 32];
        let len = seed_slice.len().min(32);
        seed_str[..len].copy_from_slice(&seed_slice[..len]);
        Self {
            seed_int,
            total_elapsed_remainder,
            time_of_day_offset: 0.0,
            total_elapsed_whole: 0.0,
            game_mode,
            terrain_gen_mode,
            sea_level_offset: 0,
            temperature_offset: 0.0,
            humidity_offset: 0.0,
            biome_size: 1.0,
            host_x,
            host_y,
            host_z,
            fog_intensity: 0.0,
            fog_progress: 0.0,
            precipitation_intensity: 0.0,
            time_of_year: 0.0,
            seed_str,
        }
    }

    pub fn get_seed_string(&self) -> &str {
        let len = self.seed_str.iter().position(|&b| b == 0).unwrap_or(32);
        std::str::from_utf8(&self.seed_str[..len]).unwrap_or("")
    }
}

/// Sub-chunk coordinate & metadata descriptor synchronized across the FFI boundary.
///
/// Memory layout:
/// - Exact size: 12 bytes
/// - Alignment: 4 bytes
/// - Zero implicit padding.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Pod, Zeroable)]
pub struct SubChunkCoordFFI {
    /// Terrain chunk coordinate X.
    pub chunk_x: i32,
    /// Terrain chunk coordinate Z.
    pub chunk_z: i32,
    /// Vertical 16-block sub-chunk slice index (`y / 16`).
    pub sub_y: u8,
    /// Bitflags describing encoding/sync state.
    pub flags: u8,
    /// Number of modified voxel cells contained in this sub-chunk.
    pub cell_count: u16,
}

/// Discrete world event types synchronized via Packet 0x0E (`WorldEventFFI`).
pub const WORLD_EVENT_EXPLOSION_FX: u8 = 1;
pub const WORLD_EVENT_EAT_FOOD: u8 = 2;
pub const WORLD_EVENT_TOOL_USE: u8 = 3;
pub const WORLD_EVENT_FIRE_IGNITE: u8 = 4;
pub const WORLD_EVENT_EXPLOSION_REQUEST: u8 = 5;

/// Discrete world simulation/feedback event synchronized across the FFI boundary.
///
/// Memory layout:
/// - Exact size: 28 bytes
/// - Alignment: 4 bytes
/// - Zero implicit padding.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct WorldEventFFI {
    pub event_type: u8,
    pub player_id: u8,
    pub flags: u8,
    pub reserved: u8,
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub param_i32: i32,
    pub param_f32: f32,
    pub extra_u32: u32,
}

/// Authoritative pickable action types synchronized via Packet 0x0B (`PickableEventFFI`).
pub const PICKABLE_ACTION_SPAWN: u8 = 1;
pub const PICKABLE_ACTION_DESPAWN: u8 = 2;
pub const PICKABLE_ACTION_DROP_REQUEST: u8 = 3;
pub const PICKABLE_ACTION_PICKUP_REQUEST: u8 = 4;
pub const PICKABLE_ACTION_PICKUP_GRANT: u8 = 5;

/// Bitflags for `PickableEventFFI.flags`.
pub const PICKABLE_FLAG_IS_SNAPSHOT: u8 = 0x01;
pub const PICKABLE_FLAG_PLAY_PICKUP_SOUND: u8 = 0x02;
pub const PICKABLE_FLAG_SUPPRESS_LOCAL_BOUNCE: u8 = 0x04;

/// Authoritative ground-item (Pickable) lifecycle event synchronized across the FFI boundary.
///
/// Memory layout:
/// - Exact size: 40 bytes
/// - Alignment: 4 bytes
/// - Zero implicit padding.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct PickableEventFFI {
    pub action: u8,
    pub player_id: u8,
    pub flags: u8,
    pub reserved: u8,
    pub net_id: u32,
    pub item_value: i32,
    pub item_count: i32,
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub vx: f32,
    pub vy: f32,
    pub vz: f32,
}

/// Authoritative container & sign synchronization actions via Packet 0x10 (`ContainerSyncFFI`).
pub const CONTAINER_ACTION_FULL_SYNC: u8 = 1;
pub const CONTAINER_ACTION_SLOT_DELTA_REQUEST: u8 = 2;
pub const CONTAINER_ACTION_OPEN_QUERY: u8 = 3;
pub const CONTAINER_ACTION_SIGN_EDIT_REQUEST: u8 = 4;

/// Block-entity / interactive container types for `ContainerSyncFFI.entity_type`.
pub const CONTAINER_ENTITY_CHEST: u8 = 1;
pub const CONTAINER_ENTITY_FURNACE: u8 = 2;
pub const CONTAINER_ENTITY_DISPENSER: u8 = 3;
pub const CONTAINER_ENTITY_SIGN: u8 = 4;

/// Bitflags for `ContainerSyncFFI.flags`.
pub const CONTAINER_FLAG_IS_SNAPSHOT: u8 = 0x01;
pub const CONTAINER_FLAG_IS_LIT: u8 = 0x02;
pub const CONTAINER_FLAG_FORCE_REVERT: u8 = 0x04;

/// Authoritative container (Chest/Furnace/Dispenser) and Sign synchronization payload.
///
/// Memory layout:
/// - Exact size: 160 bytes
/// - Alignment: 4 bytes
/// - Zero implicit padding.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct ContainerSyncFFI {
    pub action: u8,
    pub entity_type: u8,
    pub player_id: u8,
    pub flags: u8,
    pub x: i32,
    pub y: i32,
    pub z: i32,
    pub progress: f32,
    pub heat_level: f32,
    pub fuel_remaining: f32,
    pub slot_count: u8,
    pub op_slot: u8,
    pub op_reserved: u16,
    pub slot_values: [i32; 16],
    pub slot_counts: [i32; 16],
}

/// Authoritative projectile synchronization actions via Packet 0x11 (`ProjectileSyncFFI`).
pub const PROJECTILE_ACTION_SPAWN: u8 = 1;
pub const PROJECTILE_ACTION_STATE: u8 = 2;
pub const PROJECTILE_ACTION_DESPAWN: u8 = 3;
pub const PROJECTILE_ACTION_SPAWN_REQUEST: u8 = 4;

/// Bitflags for `ProjectileSyncFFI.flags`.
pub const PROJECTILE_FLAG_IS_STUCK: u8 = 0x01;
pub const PROJECTILE_FLAG_NO_CHUNK: u8 = 0x02;
pub const PROJECTILE_FLAG_IS_FROM_DISPENSER: u8 = 0x04;
pub const PROJECTILE_FLAG_IS_SNAPSHOT: u8 = 0x08;

/// Authoritative projectile lifecycle & state synchronization payload.
///
/// Memory layout:
/// - Exact size: 48 bytes
/// - Alignment: 4 bytes
/// - Zero implicit padding.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct ProjectileSyncFFI {
    pub action: u8,
    pub owner_id: u8,
    pub flags: u8,
    pub reserved: u8,
    pub net_id: u32,
    pub item_value: i32,
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub vx: f32,
    pub vy: f32,
    pub vz: f32,
    pub avx: f32,
    pub avy: f32,
    pub avz: f32,
}

/// Authoritative combat, damage, death, respawn & PvP configuration actions via Packet 0x12 (`CombatEventFFI`).
pub const COMBAT_ACTION_ATTACK_REQUEST: u8 = 1;
pub const COMBAT_ACTION_DAMAGE_APPLY: u8 = 2;
pub const COMBAT_ACTION_VITAL_SYNC: u8 = 3;
pub const COMBAT_ACTION_RESPAWN_NOTICE: u8 = 4;
pub const COMBAT_ACTION_PVP_CONFIG: u8 = 5;

/// Bitflags for `CombatEventFFI.flags` (low nibble = state bits, high nibble = damage cause).
pub const COMBAT_FLAG_PVP_ENABLED: u8 = 0x01;
pub const COMBAT_FLAG_IS_DEAD: u8 = 0x02;
pub const COMBAT_FLAG_IS_ON_FIRE: u8 = 0x04;
pub const COMBAT_CAUSE_SHIFT: u8 = 4;
pub const COMBAT_CAUSE_MASK: u8 = 0xF0;

/// Damage cause nibble values packed into bits 4..7 of `CombatEventFFI.flags`.
pub const DAMAGE_CAUSE_UNKNOWN: u8 = 0;
pub const DAMAGE_CAUSE_MELEE: u8 = 1;
pub const DAMAGE_CAUSE_PROJECTILE: u8 = 2;
pub const DAMAGE_CAUSE_EXPLOSION: u8 = 3;
pub const DAMAGE_CAUSE_FIRE: u8 = 4;
pub const DAMAGE_CAUSE_FALL: u8 = 5;

/// Authoritative combat, damage, vital sync, respawn and PvP config payload.
///
/// Memory layout:
/// - Exact size: 36 bytes
/// - Alignment: 4 bytes
/// - Zero implicit padding.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct CombatEventFFI {
    pub action: u8,
    pub attacker_id: u8,
    pub target_id: u8,
    pub flags: u8,
    pub amount: f32,
    pub item_value: i32,
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub ix: f32,
    pub iy: f32,
    pub iz: f32,
}

/// Authoritative fauna & living creature synchronization actions via Packet 0x0C (`CreatureSyncFFI`).
pub const CREATURE_ACTION_SPAWN: u8 = 1;
pub const CREATURE_ACTION_STATE: u8 = 2;
pub const CREATURE_ACTION_DESPAWN: u8 = 3;
pub const CREATURE_ACTION_EVENT: u8 = 4;
pub const CREATURE_ACTION_ATTACK_REQUEST: u8 = 5;

/// Bitflags for `CreatureSyncFFI.flags`.
pub const CREATURE_FLAG_IS_SNAPSHOT: u8 = 0x01;
pub const CREATURE_FLAG_IS_DEAD: u8 = 0x02;
pub const CREATURE_FLAG_IS_ON_FIRE: u8 = 0x04;
pub const CREATURE_FLAG_IS_ATTACKING: u8 = 0x08;
pub const CREATURE_FLAG_IS_IN_WATER: u8 = 0x10;
pub const CREATURE_FLAG_IS_AIRBORNE: u8 = 0x20;
pub const CREATURE_FLAG_IS_HURT: u8 = 0x40;
pub const CREATURE_FLAG_IS_BABY_OR_VARIANT: u8 = 0x80;

/// Discrete creature sound kinds encoded in `CreatureSyncFFI.param_i32` for `CREATURE_ACTION_EVENT`.
pub const CREATURE_SOUND_NONE: i32 = 0;
pub const CREATURE_SOUND_IDLE: i32 = 1;
pub const CREATURE_SOUND_PAIN: i32 = 2;
pub const CREATURE_SOUND_ATTACK: i32 = 3;

/// Authoritative fauna & living creature synchronization payload.
///
/// Memory layout:
/// - Exact size: 56 bytes
/// - Alignment: 4 bytes
/// - Zero implicit padding.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct CreatureSyncFFI {
    pub action: u8,
    pub player_id: u8,
    pub flags: u8,
    pub health_u8: u8,
    pub net_id: u32,
    pub template_hash_lo: u32,
    pub template_hash_hi: u32,
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub vx: f32,
    pub vy: f32,
    pub vz: f32,
    pub yaw: f32,
    pub pitch: f32,
    pub param_f32: f32,
    pub param_i32: i32,
}

/// Authoritative room social, chat, profile, persistence & UX actions via Packet 0x0F (`RoomSocialFFI`).
pub const SOCIAL_ACTION_CHAT_MESSAGE: u8 = 1;
pub const SOCIAL_ACTION_PROFILE_ANNOUNCE: u8 = 2;
pub const SOCIAL_ACTION_KICK_PLAYER: u8 = 3;
pub const SOCIAL_ACTION_ROOM_CLOSING: u8 = 4;
pub const SOCIAL_ACTION_TIME_OF_DAY_MODE_SYNC: u8 = 5;
pub const SOCIAL_ACTION_PLAYER_STATE_CHUNK: u8 = 6;

/// Bitflags for `RoomSocialFFI.flags`.
pub const SOCIAL_FLAG_IS_SYSTEM_MESSAGE: u8 = 0x01;
pub const SOCIAL_FLAG_IS_SNAPSHOT: u8 = 0x02;
pub const SOCIAL_FLAG_HAS_SAVED_POSITION: u8 = 0x04;
pub const SOCIAL_FLAG_IS_IMMEDIATE_DISCONNECT: u8 = 0x08;

/// Maximum UTF-8 / binary payload bytes inside a single `RoomSocialFFI` packet.
pub const SOCIAL_MAX_PAYLOAD_LEN: usize = 128;

/// Authoritative room chat, player profile, kick/close UX, TimeOfDayMode, and chunked
/// per-player persistence payload synchronized via Packet 0x0F.
///
/// Memory layout:
/// - Exact size: 148 bytes
/// - Alignment: 4 bytes
/// - Zero implicit padding.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RoomSocialFFI {
    pub action: u8,
    pub sender_id: u8,
    pub target_id: u8,
    pub flags: u8,
    pub param_i32: i32,
    pub uid_lo: u32,
    pub uid_hi: u32,
    pub payload_len: u16,
    pub chunk_index: u8,
    pub total_chunks: u8,
    pub payload: [u8; SOCIAL_MAX_PAYLOAD_LEN],
}

unsafe impl Zeroable for RoomSocialFFI {}
unsafe impl Pod for RoomSocialFFI {}

impl RoomSocialFFI {
    pub fn with_payload(
        action: u8,
        sender_id: u8,
        target_id: u8,
        flags: u8,
        param_i32: i32,
        uid: u64,
        chunk_index: u8,
        total_chunks: u8,
        bytes: &[u8],
    ) -> Self {
        let mut payload = [0u8; SOCIAL_MAX_PAYLOAD_LEN];
        let len = bytes.len().min(SOCIAL_MAX_PAYLOAD_LEN);
        payload[..len].copy_from_slice(&bytes[..len]);
        Self {
            action,
            sender_id,
            target_id,
            flags,
            param_i32,
            uid_lo: uid as u32,
            uid_hi: (uid >> 32) as u32,
            payload_len: len as u16,
            chunk_index,
            total_chunks,
            payload,
        }
    }

    pub fn payload_slice(&self) -> &[u8] {
        let len = (self.payload_len as usize).min(SOCIAL_MAX_PAYLOAD_LEN);
        &self.payload[..len]
    }
}

/// Discovered LAN host entry synchronized across the FFI boundary.
///
/// Memory layout:
/// - Exact size: 76 bytes
/// - Alignment: 4 bytes
/// - Zero implicit padding.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Pod, Zeroable)]
pub struct LanHostEntryFFI {
    /// Big-endian IPv4 address octets (e.g. 192.168.1.42 -> 0xC0A8012A).
    pub ipv4_be: u32,
    /// Host UDP gameplay port (e.g. 28910).
    pub port: u16,
    /// Currently connected players (including host).
    pub player_count: u8,
    /// Maximum players supported by the host.
    pub max_players: u8,
    /// GameMode enum value.
    pub game_mode: u8,
    /// UTF-8 byte length of `host_name` (<= 32).
    pub host_name_len: u8,
    /// UTF-8 byte length of `world_name` (<= 32).
    pub world_name_len: u8,
    /// Explicit padding to 4-byte boundary.
    pub reserved: u8,
    /// UTF-8 encoded host display name.
    pub host_name: [u8; 32],
    /// UTF-8 encoded world name.
    pub world_name: [u8; 32],
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::mem::{align_of, offset_of, size_of};

    #[test]
    fn test_player_state_ffi_layout() {
        // Verify total size and alignment
        assert_eq!(
            size_of::<PlayerStateFFI>(),
            24,
            "PlayerStateFFI must be exactly 24 bytes"
        );
        assert_eq!(
            align_of::<PlayerStateFFI>(),
            4,
            "PlayerStateFFI must have 4-byte alignment"
        );

        // Verify explicit offsets for each field
        assert_eq!(offset_of!(PlayerStateFFI, player_id), 0);
        assert_eq!(offset_of!(PlayerStateFFI, action_flags), 1);
        assert_eq!(offset_of!(PlayerStateFFI, held_item_id), 2);
        assert_eq!(offset_of!(PlayerStateFFI, pos_x), 4);
        assert_eq!(offset_of!(PlayerStateFFI, pos_y), 8);
        assert_eq!(offset_of!(PlayerStateFFI, pos_z), 12);
        assert_eq!(offset_of!(PlayerStateFFI, yaw), 16);
        assert_eq!(offset_of!(PlayerStateFFI, pitch), 20);
    }

    #[test]
    fn test_block_change_ffi_layout() {
        // Verify total size and alignment
        assert_eq!(
            size_of::<BlockChangeFFI>(),
            16,
            "BlockChangeFFI must be exactly 16 bytes"
        );
        assert_eq!(
            align_of::<BlockChangeFFI>(),
            4,
            "BlockChangeFFI must have 4-byte alignment"
        );

        // Verify explicit offsets for each field
        assert_eq!(offset_of!(BlockChangeFFI, x), 0);
        assert_eq!(offset_of!(BlockChangeFFI, y), 4);
        assert_eq!(offset_of!(BlockChangeFFI, z), 8);
        assert_eq!(offset_of!(BlockChangeFFI, cell_value), 12);
    }

    #[test]
    fn test_bytemuck_cast_safety() {
        // Ensure Pod and Zeroable work cleanly without panics
        let state = PlayerStateFFI::zeroed();
        assert_eq!(state.player_id, 0);
        assert_eq!(state.pos_x, 0.0);

        let bytes = bytemuck::bytes_of(&state);
        assert_eq!(bytes.len(), 24);

        let reconstructed: PlayerStateFFI = *bytemuck::from_bytes(bytes);
        assert_eq!(reconstructed, state);
    }

    #[test]
    fn test_pickup_event_ffi_layout() {
        assert_eq!(
            size_of::<PickupEventFFI>(),
            16,
            "PickupEventFFI must be exactly 16 bytes"
        );
        assert_eq!(align_of::<PickupEventFFI>(), 4);
        assert_eq!(offset_of!(PickupEventFFI, pos_x), 0);
        assert_eq!(offset_of!(PickupEventFFI, pos_y), 4);
        assert_eq!(offset_of!(PickupEventFFI, pos_z), 8);
        assert_eq!(offset_of!(PickupEventFFI, value), 12);
    }

    #[test]
    fn test_world_handshake_ffi_layout() {
        assert_eq!(size_of::<WorldHandshakeFFI>(), 92);
        assert_eq!(align_of::<WorldHandshakeFFI>(), 4);
        assert_eq!(offset_of!(WorldHandshakeFFI, seed_int), 0);
        assert_eq!(offset_of!(WorldHandshakeFFI, total_elapsed_remainder), 4);
        assert_eq!(offset_of!(WorldHandshakeFFI, time_of_day_offset), 8);
        assert_eq!(offset_of!(WorldHandshakeFFI, total_elapsed_whole), 12);
        assert_eq!(offset_of!(WorldHandshakeFFI, game_mode), 16);
        assert_eq!(offset_of!(WorldHandshakeFFI, terrain_gen_mode), 17);
        assert_eq!(offset_of!(WorldHandshakeFFI, sea_level_offset), 18);
        assert_eq!(offset_of!(WorldHandshakeFFI, temperature_offset), 20);
        assert_eq!(offset_of!(WorldHandshakeFFI, humidity_offset), 24);
        assert_eq!(offset_of!(WorldHandshakeFFI, biome_size), 28);
        assert_eq!(offset_of!(WorldHandshakeFFI, host_x), 32);
        assert_eq!(offset_of!(WorldHandshakeFFI, host_y), 36);
        assert_eq!(offset_of!(WorldHandshakeFFI, host_z), 40);
        assert_eq!(offset_of!(WorldHandshakeFFI, fog_intensity), 44);
        assert_eq!(offset_of!(WorldHandshakeFFI, fog_progress), 48);
        assert_eq!(
            offset_of!(WorldHandshakeFFI, precipitation_intensity),
            52
        );
        assert_eq!(offset_of!(WorldHandshakeFFI, time_of_year), 56);
        assert_eq!(offset_of!(WorldHandshakeFFI, seed_str), 60);
    }

    #[test]
    fn test_sub_chunk_coord_ffi_layout() {
        assert_eq!(
            size_of::<SubChunkCoordFFI>(),
            12,
            "SubChunkCoordFFI must be exactly 12 bytes"
        );
        assert_eq!(
            align_of::<SubChunkCoordFFI>(),
            4,
            "SubChunkCoordFFI must have 4-byte alignment"
        );
        assert_eq!(offset_of!(SubChunkCoordFFI, chunk_x), 0);
        assert_eq!(offset_of!(SubChunkCoordFFI, chunk_z), 4);
        assert_eq!(offset_of!(SubChunkCoordFFI, sub_y), 8);
        assert_eq!(offset_of!(SubChunkCoordFFI, flags), 9);
        assert_eq!(offset_of!(SubChunkCoordFFI, cell_count), 10);

        let coord = SubChunkCoordFFI {
            chunk_x: -12,
            chunk_z: 34,
            sub_y: 4,
            flags: 0x03,
            cell_count: 512,
        };
        let bytes = bytemuck::bytes_of(&coord);
        assert_eq!(bytes.len(), 12);
        let recovered: &SubChunkCoordFFI = bytemuck::from_bytes(bytes);
        assert_eq!(recovered, &coord);
    }

    #[test]
    fn test_world_event_ffi_layout() {
        assert_eq!(
            size_of::<WorldEventFFI>(),
            28,
            "WorldEventFFI must be exactly 28 bytes"
        );
        assert_eq!(
            align_of::<WorldEventFFI>(),
            4,
            "WorldEventFFI must have 4-byte alignment"
        );
        assert_eq!(offset_of!(WorldEventFFI, event_type), 0);
        assert_eq!(offset_of!(WorldEventFFI, player_id), 1);
        assert_eq!(offset_of!(WorldEventFFI, flags), 2);
        assert_eq!(offset_of!(WorldEventFFI, reserved), 3);
        assert_eq!(offset_of!(WorldEventFFI, x), 4);
        assert_eq!(offset_of!(WorldEventFFI, y), 8);
        assert_eq!(offset_of!(WorldEventFFI, z), 12);
        assert_eq!(offset_of!(WorldEventFFI, param_i32), 16);
        assert_eq!(offset_of!(WorldEventFFI, param_f32), 20);
        assert_eq!(offset_of!(WorldEventFFI, extra_u32), 24);

        let evt = WorldEventFFI {
            event_type: WORLD_EVENT_EXPLOSION_FX,
            player_id: 2,
            flags: 0x05,
            reserved: 0,
            x: -14.25,
            y: 68.5,
            z: 102.75,
            param_i32: 42,
            param_f32: 120.0,
            extra_u32: 0xDEAD_BEEF,
        };
        let bytes = bytemuck::bytes_of(&evt);
        assert_eq!(bytes.len(), 28);
        let recovered: &WorldEventFFI = bytemuck::from_bytes(bytes);
        assert_eq!(recovered, &evt);
    }

    #[test]
    fn test_pickable_event_ffi_layout() {
        assert_eq!(
            size_of::<PickableEventFFI>(),
            40,
            "PickableEventFFI must be exactly 40 bytes"
        );
        assert_eq!(
            align_of::<PickableEventFFI>(),
            4,
            "PickableEventFFI must have 4-byte alignment"
        );
        assert_eq!(offset_of!(PickableEventFFI, action), 0);
        assert_eq!(offset_of!(PickableEventFFI, player_id), 1);
        assert_eq!(offset_of!(PickableEventFFI, flags), 2);
        assert_eq!(offset_of!(PickableEventFFI, reserved), 3);
        assert_eq!(offset_of!(PickableEventFFI, net_id), 4);
        assert_eq!(offset_of!(PickableEventFFI, item_value), 8);
        assert_eq!(offset_of!(PickableEventFFI, item_count), 12);
        assert_eq!(offset_of!(PickableEventFFI, x), 16);
        assert_eq!(offset_of!(PickableEventFFI, y), 20);
        assert_eq!(offset_of!(PickableEventFFI, z), 24);
        assert_eq!(offset_of!(PickableEventFFI, vx), 28);
        assert_eq!(offset_of!(PickableEventFFI, vy), 32);
        assert_eq!(offset_of!(PickableEventFFI, vz), 36);

        let evt = PickableEventFFI {
            action: PICKABLE_ACTION_SPAWN,
            player_id: 2,
            flags: PICKABLE_FLAG_IS_SNAPSHOT | PICKABLE_FLAG_PLAY_PICKUP_SOUND,
            reserved: 0,
            net_id: 1024,
            item_value: 21,
            item_count: 16,
            x: -12.5,
            y: 67.25,
            z: 99.75,
            vx: 1.5,
            vy: 3.25,
            vz: -0.75,
        };
        let bytes = bytemuck::bytes_of(&evt);
        assert_eq!(bytes.len(), 40);
        let recovered: &PickableEventFFI = bytemuck::from_bytes(bytes);
        assert_eq!(recovered, &evt);
    }

    #[test]
    fn test_container_sync_ffi_layout() {
        assert_eq!(
            size_of::<ContainerSyncFFI>(),
            160,
            "ContainerSyncFFI must be exactly 160 bytes"
        );
        assert_eq!(
            align_of::<ContainerSyncFFI>(),
            4,
            "ContainerSyncFFI must have 4-byte alignment"
        );
        assert_eq!(offset_of!(ContainerSyncFFI, action), 0);
        assert_eq!(offset_of!(ContainerSyncFFI, entity_type), 1);
        assert_eq!(offset_of!(ContainerSyncFFI, player_id), 2);
        assert_eq!(offset_of!(ContainerSyncFFI, flags), 3);
        assert_eq!(offset_of!(ContainerSyncFFI, x), 4);
        assert_eq!(offset_of!(ContainerSyncFFI, y), 8);
        assert_eq!(offset_of!(ContainerSyncFFI, z), 12);
        assert_eq!(offset_of!(ContainerSyncFFI, progress), 16);
        assert_eq!(offset_of!(ContainerSyncFFI, heat_level), 20);
        assert_eq!(offset_of!(ContainerSyncFFI, fuel_remaining), 24);
        assert_eq!(offset_of!(ContainerSyncFFI, slot_count), 28);
        assert_eq!(offset_of!(ContainerSyncFFI, op_slot), 29);
        assert_eq!(offset_of!(ContainerSyncFFI, op_reserved), 30);
        assert_eq!(offset_of!(ContainerSyncFFI, slot_values), 32);
        assert_eq!(offset_of!(ContainerSyncFFI, slot_counts), 96);

        let mut slot_values = [0i32; 16];
        let mut slot_counts = [0i32; 16];
        slot_values[0] = 45;
        slot_counts[0] = 12;
        slot_values[15] = 216;
        slot_counts[15] = 4;

        let sync = ContainerSyncFFI {
            action: CONTAINER_ACTION_FULL_SYNC,
            entity_type: CONTAINER_ENTITY_FURNACE,
            player_id: 2,
            flags: CONTAINER_FLAG_IS_SNAPSHOT | CONTAINER_FLAG_IS_LIT,
            x: -32,
            y: 65,
            z: 108,
            progress: 0.75,
            heat_level: 1100.0,
            fuel_remaining: 45.5,
            slot_count: 5,
            op_slot: 1,
            op_reserved: 0,
            slot_values,
            slot_counts,
        };
        let bytes = bytemuck::bytes_of(&sync);
        assert_eq!(bytes.len(), 160);
        let recovered: &ContainerSyncFFI = bytemuck::from_bytes(bytes);
        assert_eq!(recovered, &sync);
    }

    #[test]
    fn test_projectile_sync_ffi_layout() {
        assert_eq!(
            size_of::<ProjectileSyncFFI>(),
            48,
            "ProjectileSyncFFI must be exactly 48 bytes"
        );
        assert_eq!(
            align_of::<ProjectileSyncFFI>(),
            4,
            "ProjectileSyncFFI must have 4-byte alignment"
        );
        assert_eq!(offset_of!(ProjectileSyncFFI, action), 0);
        assert_eq!(offset_of!(ProjectileSyncFFI, owner_id), 1);
        assert_eq!(offset_of!(ProjectileSyncFFI, flags), 2);
        assert_eq!(offset_of!(ProjectileSyncFFI, reserved), 3);
        assert_eq!(offset_of!(ProjectileSyncFFI, net_id), 4);
        assert_eq!(offset_of!(ProjectileSyncFFI, item_value), 8);
        assert_eq!(offset_of!(ProjectileSyncFFI, x), 12);
        assert_eq!(offset_of!(ProjectileSyncFFI, y), 16);
        assert_eq!(offset_of!(ProjectileSyncFFI, z), 20);
        assert_eq!(offset_of!(ProjectileSyncFFI, vx), 24);
        assert_eq!(offset_of!(ProjectileSyncFFI, vy), 28);
        assert_eq!(offset_of!(ProjectileSyncFFI, vz), 32);
        assert_eq!(offset_of!(ProjectileSyncFFI, avx), 36);
        assert_eq!(offset_of!(ProjectileSyncFFI, avy), 40);
        assert_eq!(offset_of!(ProjectileSyncFFI, avz), 44);

        let proj = ProjectileSyncFFI {
            action: PROJECTILE_ACTION_SPAWN,
            owner_id: 2,
            flags: PROJECTILE_FLAG_IS_STUCK | PROJECTILE_FLAG_IS_FROM_DISPENSER,
            reserved: 0,
            net_id: 4096,
            item_value: 228,
            x: 14.5,
            y: 70.25,
            z: -33.75,
            vx: 18.0,
            vy: 4.5,
            vz: -12.25,
            avx: 2.0,
            avy: -1.5,
            avz: 3.25,
        };
        let bytes = bytemuck::bytes_of(&proj);
        assert_eq!(bytes.len(), 48);
        let recovered: &ProjectileSyncFFI = bytemuck::from_bytes(bytes);
        assert_eq!(recovered, &proj);
    }

    #[test]
    fn test_combat_event_ffi_layout() {
        assert_eq!(
            size_of::<CombatEventFFI>(),
            36,
            "CombatEventFFI must be exactly 36 bytes"
        );
        assert_eq!(
            align_of::<CombatEventFFI>(),
            4,
            "CombatEventFFI must have 4-byte alignment"
        );
        assert_eq!(offset_of!(CombatEventFFI, action), 0);
        assert_eq!(offset_of!(CombatEventFFI, attacker_id), 1);
        assert_eq!(offset_of!(CombatEventFFI, target_id), 2);
        assert_eq!(offset_of!(CombatEventFFI, flags), 3);
        assert_eq!(offset_of!(CombatEventFFI, amount), 4);
        assert_eq!(offset_of!(CombatEventFFI, item_value), 8);
        assert_eq!(offset_of!(CombatEventFFI, x), 12);
        assert_eq!(offset_of!(CombatEventFFI, y), 16);
        assert_eq!(offset_of!(CombatEventFFI, z), 20);
        assert_eq!(offset_of!(CombatEventFFI, ix), 24);
        assert_eq!(offset_of!(CombatEventFFI, iy), 28);
        assert_eq!(offset_of!(CombatEventFFI, iz), 32);

        let evt = CombatEventFFI {
            action: COMBAT_ACTION_DAMAGE_APPLY,
            attacker_id: 0,
            target_id: 3,
            flags: COMBAT_FLAG_PVP_ENABLED
                | COMBAT_FLAG_IS_ON_FIRE
                | (DAMAGE_CAUSE_PROJECTILE << COMBAT_CAUSE_SHIFT),
            amount: 0.35,
            item_value: 192,
            x: 10.0,
            y: 65.5,
            z: -20.25,
            ix: 2.5,
            iy: 1.75,
            iz: -3.0,
        };
        let bytes = bytemuck::bytes_of(&evt);
        assert_eq!(bytes.len(), 36);
        let recovered: &CombatEventFFI = bytemuck::from_bytes(bytes);
        assert_eq!(recovered, &evt);
    }

    #[test]
    fn test_creature_sync_ffi_layout() {
        assert_eq!(
            size_of::<CreatureSyncFFI>(),
            56,
            "CreatureSyncFFI must be exactly 56 bytes"
        );
        assert_eq!(
            align_of::<CreatureSyncFFI>(),
            4,
            "CreatureSyncFFI must have 4-byte alignment"
        );
        assert_eq!(offset_of!(CreatureSyncFFI, action), 0);
        assert_eq!(offset_of!(CreatureSyncFFI, player_id), 1);
        assert_eq!(offset_of!(CreatureSyncFFI, flags), 2);
        assert_eq!(offset_of!(CreatureSyncFFI, health_u8), 3);
        assert_eq!(offset_of!(CreatureSyncFFI, net_id), 4);
        assert_eq!(offset_of!(CreatureSyncFFI, template_hash_lo), 8);
        assert_eq!(offset_of!(CreatureSyncFFI, template_hash_hi), 12);
        assert_eq!(offset_of!(CreatureSyncFFI, x), 16);
        assert_eq!(offset_of!(CreatureSyncFFI, y), 20);
        assert_eq!(offset_of!(CreatureSyncFFI, z), 24);
        assert_eq!(offset_of!(CreatureSyncFFI, vx), 28);
        assert_eq!(offset_of!(CreatureSyncFFI, vy), 32);
        assert_eq!(offset_of!(CreatureSyncFFI, vz), 36);
        assert_eq!(offset_of!(CreatureSyncFFI, yaw), 40);
        assert_eq!(offset_of!(CreatureSyncFFI, pitch), 44);
        assert_eq!(offset_of!(CreatureSyncFFI, param_f32), 48);
        assert_eq!(offset_of!(CreatureSyncFFI, param_i32), 52);

        let mob = CreatureSyncFFI {
            action: CREATURE_ACTION_SPAWN,
            player_id: 2,
            flags: CREATURE_FLAG_IS_SNAPSHOT
                | CREATURE_FLAG_IS_ON_FIRE
                | CREATURE_FLAG_IS_IN_WATER,
            health_u8: 210,
            net_id: 1024,
            template_hash_lo: 0xDEAD_BEEF,
            template_hash_hi: 0xCAFE_BABE,
            x: -18.5,
            y: 66.25,
            z: 42.75,
            vx: 1.5,
            vy: -0.25,
            vz: 3.0,
            yaw: 1.25,
            pitch: -0.35,
            param_f32: 1.0,
            param_i32: CREATURE_SOUND_PAIN,
        };
        let bytes = bytemuck::bytes_of(&mob);
        assert_eq!(bytes.len(), 56);
        let recovered: &CreatureSyncFFI = bytemuck::from_bytes(bytes);
        assert_eq!(recovered, &mob);
    }

    #[test]
    fn test_room_social_ffi_layout() {
        assert_eq!(
            size_of::<RoomSocialFFI>(),
            148,
            "RoomSocialFFI must be exactly 148 bytes"
        );
        assert_eq!(
            align_of::<RoomSocialFFI>(),
            4,
            "RoomSocialFFI must have 4-byte alignment"
        );
        assert_eq!(offset_of!(RoomSocialFFI, action), 0);
        assert_eq!(offset_of!(RoomSocialFFI, sender_id), 1);
        assert_eq!(offset_of!(RoomSocialFFI, target_id), 2);
        assert_eq!(offset_of!(RoomSocialFFI, flags), 3);
        assert_eq!(offset_of!(RoomSocialFFI, param_i32), 4);
        assert_eq!(offset_of!(RoomSocialFFI, uid_lo), 8);
        assert_eq!(offset_of!(RoomSocialFFI, uid_hi), 12);
        assert_eq!(offset_of!(RoomSocialFFI, payload_len), 16);
        assert_eq!(offset_of!(RoomSocialFFI, chunk_index), 18);
        assert_eq!(offset_of!(RoomSocialFFI, total_chunks), 19);
        assert_eq!(offset_of!(RoomSocialFFI, payload), 20);

        let text = "¡Hola ñandú! ¿Todo bien?".as_bytes();
        let uid: u64 = 0x1122_3344_AABB_CCDD;
        let msg = RoomSocialFFI::with_payload(
            SOCIAL_ACTION_CHAT_MESSAGE,
            2,
            255,
            SOCIAL_FLAG_IS_SYSTEM_MESSAGE | SOCIAL_FLAG_IS_SNAPSHOT,
            42,
            uid,
            0,
            1,
            text,
        );
        assert_eq!(msg.uid_lo, 0xAABB_CCDD);
        assert_eq!(msg.uid_hi, 0x1122_3344);
        assert_eq!(msg.payload_slice(), text);

        let bytes = bytemuck::bytes_of(&msg);
        assert_eq!(bytes.len(), 148);
        let recovered: &RoomSocialFFI = bytemuck::from_bytes(bytes);
        assert_eq!(recovered, &msg);
    }

    #[test]
    fn test_lan_host_entry_ffi_layout() {
        assert_eq!(
            size_of::<LanHostEntryFFI>(),
            76,
            "LanHostEntryFFI must be exactly 76 bytes"
        );
        assert_eq!(
            align_of::<LanHostEntryFFI>(),
            4,
            "LanHostEntryFFI must have 4-byte alignment"
        );
        assert_eq!(offset_of!(LanHostEntryFFI, ipv4_be), 0);
        assert_eq!(offset_of!(LanHostEntryFFI, port), 4);
        assert_eq!(offset_of!(LanHostEntryFFI, player_count), 6);
        assert_eq!(offset_of!(LanHostEntryFFI, max_players), 7);
        assert_eq!(offset_of!(LanHostEntryFFI, game_mode), 8);
        assert_eq!(offset_of!(LanHostEntryFFI, host_name_len), 9);
        assert_eq!(offset_of!(LanHostEntryFFI, world_name_len), 10);
        assert_eq!(offset_of!(LanHostEntryFFI, reserved), 11);
        assert_eq!(offset_of!(LanHostEntryFFI, host_name), 12);
        assert_eq!(offset_of!(LanHostEntryFFI, world_name), 44);
    }
}
