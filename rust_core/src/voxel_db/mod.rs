//! SC-VoxelDB: Pure-Rust subchunk delta storage engine with WAL + compacted region snapshots.

pub mod palette;
pub mod region;
pub mod wal;

use crate::ffi_types::BlockChangeFFI;
use bytemuck::{Pod, Zeroable};
use std::collections::BTreeMap;
use std::fmt;
use std::hash::{Hash, Hasher};
use std::io;
use std::path::{Path, PathBuf};

/// Subchunk record tag identifying terrain voxel delta data.
pub const TAG_VOXEL_DATA: u8 = 0x01;

/// Subchunk payload encoding mode: sparse `(local_idx: u16, cell_value: i32)` list + LZ4.
pub const ENCODING_SPARSE: u8 = 0;

/// Subchunk payload encoding mode: adaptive bit-packed palette + LZ4.
pub const ENCODING_PALETTED: u8 = 1;

/// Delta count threshold above/at which subchunk encoding switches from Sparse to Paletted.
pub const SPARSE_THRESHOLD: usize = 256;

/// Number of voxel cells inside a 16x16x16 subchunk (`16 * 16 * 16`).
pub const SUBCHUNK_CELL_COUNT: usize = 4096;

/// WAL size threshold triggering automatic compaction into `world.scdb` (4 MiB).
pub const WAL_AUTO_COMPACT_THRESHOLD_BYTES: u64 = 4 * 1024 * 1024;

/// Packed 10-byte deterministic key identifying a 16x16x16 subchunk in Survivalcraft 2.4 worlds.
#[repr(C, packed)]
#[derive(Clone, Copy, Pod, Zeroable)]
pub struct SubChunkKey {
    pub chunk_x: i32,
    pub chunk_z: i32,
    pub sub_y: u8,
    pub tag: u8,
}

impl SubChunkKey {
    /// Creates a new `SubChunkKey`.
    pub const fn new(chunk_x: i32, chunk_z: i32, sub_y: u8, tag: u8) -> Self {
        Self {
            chunk_x,
            chunk_z,
            sub_y,
            tag,
        }
    }

    /// Serializes the key into its canonical 10-byte little-endian representation.
    pub fn to_bytes(self) -> [u8; 10] {
        let chunk_x = self.chunk_x;
        let chunk_z = self.chunk_z;
        let sub_y = self.sub_y;
        let tag = self.tag;
        let mut out = [0u8; 10];
        out[0..4].copy_from_slice(&chunk_x.to_le_bytes());
        out[4..8].copy_from_slice(&chunk_z.to_le_bytes());
        out[8] = sub_y;
        out[9] = tag;
        out
    }

    /// Deserializes a `SubChunkKey` from its canonical 10-byte little-endian representation.
    pub fn from_bytes(bytes: &[u8; 10]) -> Self {
        let chunk_x = i32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]);
        let chunk_z = i32::from_le_bytes([bytes[4], bytes[5], bytes[6], bytes[7]]);
        let sub_y = bytes[8];
        let tag = bytes[9];
        Self {
            chunk_x,
            chunk_z,
            sub_y,
            tag,
        }
    }
}

impl fmt::Debug for SubChunkKey {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let chunk_x = self.chunk_x;
        let chunk_z = self.chunk_z;
        let sub_y = self.sub_y;
        let tag = self.tag;
        f.debug_struct("SubChunkKey")
            .field("chunk_x", &chunk_x)
            .field("chunk_z", &chunk_z)
            .field("sub_y", &sub_y)
            .field("tag", &tag)
            .finish()
    }
}

impl PartialEq for SubChunkKey {
    fn eq(&self, other: &Self) -> bool {
        let (ax, az, ay, at) = (self.chunk_x, self.chunk_z, self.sub_y, self.tag);
        let (bx, bz, by, bt) = (other.chunk_x, other.chunk_z, other.sub_y, other.tag);
        (ax, az, ay, at) == (bx, bz, by, bt)
    }
}

impl Eq for SubChunkKey {}

impl Ord for SubChunkKey {
    fn cmp(&self, other: &Self) -> std::cmp::Ordering {
        let (ax, az, ay, at) = (self.chunk_x, self.chunk_z, self.sub_y, self.tag);
        let (bx, bz, by, bt) = (other.chunk_x, other.chunk_z, other.sub_y, other.tag);
        (ax, az, ay, at).cmp(&(bx, bz, by, bt))
    }
}

impl PartialOrd for SubChunkKey {
    fn partial_cmp(&self, other: &Self) -> Option<std::cmp::Ordering> {
        Some(self.cmp(other))
    }
}

impl Hash for SubChunkKey {
    fn hash<H: Hasher>(&self, state: &mut H) {
        let chunk_x = self.chunk_x;
        let chunk_z = self.chunk_z;
        let sub_y = self.sub_y;
        let tag = self.tag;
        chunk_x.hash(state);
        chunk_z.hash(state);
        sub_y.hash(state);
        tag.hash(state);
    }
}

/// Converts world coordinates `(x, y, z)` into `(SubChunkKey, local_idx)` for Survivalcraft 2.4 (`16x16x256`).
///
/// Returns `None` if `y` is outside `0..256`.
pub fn world_to_subchunk(x: i32, y: i32, z: i32) -> Option<(SubChunkKey, u16)> {
    if !(0..256).contains(&y) {
        return None;
    }
    let chunk_x = x.div_euclid(16);
    let chunk_z = z.div_euclid(16);
    let sub_y = (y >> 4) as u8;

    let lx = x.rem_euclid(16) as u16;
    let lz = z.rem_euclid(16) as u16;
    let ly = (y & 15) as u16;
    let local_idx = lx | (lz << 4) | (ly << 8);

    Some((SubChunkKey::new(chunk_x, chunk_z, sub_y, TAG_VOXEL_DATA), local_idx))
}

/// Converts `(chunk_x, chunk_z, sub_y, local_idx)` back into world block coordinates `(x, y, z)`.
pub fn local_idx_to_world(chunk_x: i32, chunk_z: i32, sub_y: u8, local_idx: u16) -> (i32, i32, i32) {
    let lx = (local_idx & 0xF) as i32;
    let lz = ((local_idx >> 4) & 0xF) as i32;
    let ly = ((local_idx >> 8) & 0xF) as i32;
    (
        chunk_x.wrapping_mul(16).wrapping_add(lx),
        (sub_y as i32) * 16 + ly,
        chunk_z.wrapping_mul(16).wrapping_add(lz),
    )
}

/// Deterministic in-memory store of modified cells grouped by `SubChunkKey`.
#[derive(Debug, Clone, Default)]
pub struct SubChunkDeltaStore {
    subchunks: BTreeMap<SubChunkKey, BTreeMap<u16, i32>>,
    revision: u64,
    subchunk_revisions: BTreeMap<SubChunkKey, u64>,
}

impl PartialEq for SubChunkDeltaStore {
    fn eq(&self, other: &Self) -> bool {
        self.subchunks == other.subchunks
    }
}

impl Eq for SubChunkDeltaStore {}

impl SubChunkDeltaStore {
    /// Creates an empty `SubChunkDeltaStore`.
    pub fn new() -> Self {
        Self::default()
    }

    /// Records a single modified world cell; returns `false` if `y` is outside `0..256`.
    pub fn record_cell(&mut self, x: i32, y: i32, z: i32, value: i32) -> bool {
        let Some((key, local_idx)) = world_to_subchunk(x, y, z) else {
            return false;
        };
        self.subchunks
            .entry(key)
            .or_default()
            .insert(local_idx, value);
        self.revision += 1;
        self.subchunk_revisions.insert(key, self.revision);
        true
    }

    /// Records a baseline diff cell only if absent or differing from the stored value.
    /// Returns `true` if inserted/updated, `false` if out-of-bounds or already identical.
    pub fn record_cell_if_changed(&mut self, x: i32, y: i32, z: i32, value: i32) -> bool {
        let Some((key, local_idx)) = world_to_subchunk(x, y, z) else {
            return false;
        };
        if let Some(existing) = self.subchunks.get(&key).and_then(|cells| cells.get(&local_idx)) {
            if *existing == value {
                return false;
            }
        }
        self.subchunks
            .entry(key)
            .or_default()
            .insert(local_idx, value);
        self.revision += 1;
        self.subchunk_revisions.insert(key, self.revision);
        true
    }

    /// Inserts decoded `(local_idx, cell_value)` pairs directly under `key`.
    pub fn insert_subchunk_cells<I>(&mut self, key: SubChunkKey, cells: I)
    where
        I: IntoIterator<Item = (u16, i32)>,
    {
        let mut modified = false;
        for (local_idx, value) in cells {
            if (local_idx as usize) < SUBCHUNK_CELL_COUNT {
                self.subchunks
                    .entry(key)
                    .or_default()
                    .insert(local_idx, value);
                modified = true;
            }
        }
        if modified {
            self.revision += 1;
            self.subchunk_revisions.insert(key, self.revision);
        }
    }

    /// Returns the number of subchunks with at least one recorded delta.
    pub fn subchunk_count(&self) -> usize {
        self.subchunks.len()
    }

    /// Returns the total number of modified cells across all subchunks.
    pub fn total_cell_count(&self) -> usize {
        self.subchunks.values().map(|cells| cells.len()).sum()
    }

    /// Iterates deterministically over `(SubChunkKey, &BTreeMap<local_idx, cell_value>)`.
    pub fn iter(&self) -> std::collections::btree_map::Iter<'_, SubChunkKey, BTreeMap<u16, i32>> {
        self.subchunks.iter()
    }

    /// Removes all subchunks and cell deltas from memory and resets revisions.
    pub fn clear(&mut self) {
        self.subchunks.clear();
        self.subchunk_revisions.clear();
        self.revision = 0;
    }

    /// Returns the delta map for a specific `SubChunkKey`, if present.
    pub fn get_subchunk(&self, key: &SubChunkKey) -> Option<&BTreeMap<u16, i32>> {
        self.subchunks.get(key)
    }

    /// Returns the monotonically increasing store mutation revision.
    pub fn current_revision(&self) -> u64 {
        self.revision
    }

    /// Returns the revision at which `key` was last modified, or `0` if absent.
    pub fn subchunk_revision(&self, key: &SubChunkKey) -> u64 {
        self.subchunk_revisions.get(key).copied().unwrap_or(0)
    }
}

#[inline]
fn radial_dist_sq(key: &SubChunkKey, center_cx: i32, center_cz: i32) -> i64 {
    let dx = (key.chunk_x as i64) - (center_cx as i64);
    let dz = (key.chunk_z as i64) - (center_cz as i64);
    dx.saturating_mul(dx).saturating_add(dz.saturating_mul(dz))
}

/// Wire-ready compressed subchunk packet produced by `encode_subchunk_packets`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EncodedSubChunkPacket {
    pub chunk_x: i32,
    pub chunk_z: i32,
    pub sub_y: u8,
    pub encoding_mode: u8,
    pub payload: Vec<u8>,
}

/// Persistent voxel delta engine combining `SubChunkDeltaStore`, `world.wal`, and `world.scdb`.
#[derive(Debug, Default)]
pub struct VoxelDbEngine {
    store: SubChunkDeltaStore,
    world_dir: Option<PathBuf>,
    wal_writer: Option<wal::WalWriter>,
    wal_bytes: u64,
    spawn_chunk: Option<(i32, i32)>,
    peer_synced_revision: [u64; 8],
}

impl VoxelDbEngine {
    /// Creates an uninitialized in-memory `VoxelDbEngine`.
    pub fn new() -> Self {
        Self::default()
    }

    /// Initializes persistence at `world_dir`, loading `world.scdb`, replaying `world.wal`, and opening WAL append.
    pub fn init_store(&mut self, world_dir: &Path) -> io::Result<usize> {
        std::fs::create_dir_all(world_dir)?;

        self.store.clear();
        self.wal_writer = None;
        self.wal_bytes = 0;
        self.peer_synced_revision = [0; 8];
        self.world_dir = Some(world_dir.to_path_buf());

        let scdb_path = world_dir.join("world.scdb");
        if scdb_path.exists() {
            match region::load_region(&scdb_path) {
                Ok(loaded) => self.store = loaded,
                Err(err) => {
                    eprintln!(
                        "  [SC-VoxelDB] Warning: failed to load '{}' ({}); continuing with WAL replay.",
                        scdb_path.display(),
                        err
                    );
                }
            }
        }

        let wal_path = world_dir.join("world.wal");
        let mut valid_wal_bytes = 0u64;
        let mut truncate_to = None;

        if wal_path.exists() {
            let file_len = std::fs::metadata(&wal_path)?.len();
            let (entries, valid_bytes) = wal::replay_wal(&wal_path)?;
            for (x, y, z, value) in entries {
                self.store.record_cell(x, y, z, value);
            }
            valid_wal_bytes = valid_bytes;
            if valid_bytes < file_len {
                truncate_to = Some(valid_bytes);
            }
        }

        let writer = wal::WalWriter::open_append(&wal_path, truncate_to)?;
        self.wal_writer = Some(writer);
        self.wal_bytes = valid_wal_bytes;

        Ok(self.store.total_cell_count())
    }

    /// Sets the world spawn chunk `(chunk_x, chunk_z)` used as center for radial sync ordering.
    pub fn set_spawn_chunk(&mut self, chunk_x: i32, chunk_z: i32) {
        self.spawn_chunk = Some((chunk_x, chunk_z));
    }

    /// Flushes buffered WAL records to the OS without blocking on `sync_all`.
    pub fn flush_wal_buffer(&mut self) -> io::Result<()> {
        if let Some(w) = self.wal_writer.as_mut() {
            w.flush_buffer()?;
        }
        Ok(())
    }

    /// Records a block modification in memory and appends to `world.wal` if initialized.
    /// Automatically compacts to `world.scdb` when WAL size reaches `WAL_AUTO_COMPACT_THRESHOLD_BYTES`.
    pub fn record_cell(&mut self, x: i32, y: i32, z: i32, value: i32) -> bool {
        if !self.store.record_cell(x, y, z, value) {
            return false;
        }
        self.append_wal_and_maybe_compact(x, y, z, value);
        true
    }

    /// Records a preexisting-world baseline diff cell only if absent or different in memory.
    /// Avoids redundant WAL writes and spurious incremental sync revision bumps on world reload.
    pub fn record_baseline_cell(&mut self, x: i32, y: i32, z: i32, value: i32) -> bool {
        if !self.store.record_cell_if_changed(x, y, z, value) {
            return false;
        }
        self.append_wal_and_maybe_compact(x, y, z, value);
        true
    }

    fn append_wal_and_maybe_compact(&mut self, x: i32, y: i32, z: i32, value: i32) {
        if let Some(writer) = self.wal_writer.as_mut() {
            if let Ok(written) = writer.append_record(x, y, z, value) {
                self.wal_bytes = self.wal_bytes.saturating_add(written as u64);
            }
        }
        if self.wal_bytes >= WAL_AUTO_COMPACT_THRESHOLD_BYTES && self.world_dir.is_some() {
            let _ = self.flush_to_disk();
        }
    }

    fn encode_sorted_subchunks(
        &self,
        min_revision_exclusive: Option<u64>,
        target_peer_nibble: u8,
        max_payload_len: usize,
    ) -> Vec<EncodedSubChunkPacket> {
        let (center_cx, center_cz) = self.spawn_chunk.unwrap_or((0, 0));
        let mut entries: Vec<(i64, SubChunkKey, &BTreeMap<u16, i32>)> = self
            .store
            .iter()
            .filter(|(key, deltas)| {
                !deltas.is_empty()
                    && match min_revision_exclusive {
                        Some(rev) => self.store.subchunk_revision(key) > rev,
                        None => true,
                    }
            })
            .map(|(&key, deltas)| (radial_dist_sq(&key, center_cx, center_cz), key, deltas))
            .collect();

        entries.sort_by(|a, b| (a.0, a.1).cmp(&(b.0, b.1)));

        let nibble = (target_peer_nibble & 0x0F) << 4;
        let mut packets = Vec::new();
        for (_, key, deltas) in entries {
            for mut pkt in palette::encode_subchunk_packets(key, deltas, max_payload_len) {
                pkt.encoding_mode = nibble | (pkt.encoding_mode & 0x0F);
                packets.push(pkt);
            }
        }
        packets
    }

    /// Builds MTU-bounded sync packets for `peer_id`, prioritized radially from spawn.
    ///
    /// For `peer_id` in `1..=7`, encodes only subchunks modified since that peer's last sync,
    /// tags `peer_id` in the upper nibble of `encoding_mode`, and advances `peer_synced_revision`.
    /// For `0` or `>= 8`, encodes all non-empty subchunks with upper nibble `0`.
    pub fn build_sync_packets_for_peer(
        &mut self,
        peer_id: u8,
        max_payload_len: usize,
    ) -> Vec<EncodedSubChunkPacket> {
        if (1..=7).contains(&peer_id) {
            let since_rev = self.peer_synced_revision[peer_id as usize];
            let packets = self.encode_sorted_subchunks(Some(since_rev), peer_id, max_payload_len);
            self.peer_synced_revision[peer_id as usize] = self.store.current_revision();
            packets
        } else {
            self.encode_sorted_subchunks(None, 0, max_payload_len)
        }
    }

    /// Builds MTU-bounded sync packets for all modified subchunks currently held in memory,
    /// ordered radially around `spawn_chunk` (default `(0, 0)`).
    pub fn build_full_sync_packets(&self, max_payload_len: usize) -> Vec<EncodedSubChunkPacket> {
        self.encode_sorted_subchunks(None, 0, max_payload_len)
    }

    /// Resets incremental sync tracking for a single peer (`1..=7`), forcing a full resync on reconnect.
    pub fn reset_peer_revision(&mut self, peer_id: u8) {
        if (1..=7).contains(&peer_id) {
            self.peer_synced_revision[peer_id as usize] = 0;
        }
    }

    /// Resets incremental sync tracking for all peers (e.g., when starting a new room/network session).
    pub fn reset_all_peer_revisions(&mut self) {
        self.peer_synced_revision = [0; 8];
    }

    /// Flushes pending state to disk, releases the open `world.wal` file handle, and resets in-memory state.
    pub fn close(&mut self) -> io::Result<()> {
        let flush_res = if self.world_dir.is_some() {
            self.flush_to_disk()
        } else {
            Ok(())
        };
        self.wal_writer = None;
        self.world_dir = None;
        self.store.clear();
        self.wal_bytes = 0;
        self.peer_synced_revision = [0; 8];
        self.spawn_chunk = None;
        flush_res
    }

    /// Flushes WAL, atomically compacts state into `world.scdb`, and resets `world.wal`.
    pub fn flush_to_disk(&mut self) -> io::Result<()> {
        let world_dir = self.world_dir.as_ref().ok_or_else(|| {
            io::Error::new(
                io::ErrorKind::Other,
                "VoxelDbEngine not initialized (call init_store first)",
            )
        })?;

        if let Some(writer) = self.wal_writer.as_mut() {
            writer.flush()?;
        }

        region::save_region(world_dir, &self.store)?;

        if let Some(writer) = self.wal_writer.as_mut() {
            writer.reset()?;
        } else {
            let wal_path = world_dir.join("world.wal");
            self.wal_writer = Some(wal::WalWriter::open_append(&wal_path, Some(0))?);
        }

        self.wal_bytes = 0;
        Ok(())
    }

    /// Returns `(subchunk_count, wal_kb)` telemetry for FFI diagnostics.
    pub fn stats(&self) -> (u32, u32) {
        let subchunk_count = self.store.subchunk_count().min(u32::MAX as usize) as u32;
        let wal_kb = if self.wal_bytes == 0 {
            0
        } else {
            (self.wal_bytes.saturating_add(1023) / 1024).min(u32::MAX as u64) as u32
        };
        (subchunk_count, wal_kb)
    }

    /// Returns a read-only reference to the underlying `SubChunkDeltaStore`.
    pub fn store(&self) -> &SubChunkDeltaStore {
        &self.store
    }
}

/// Decodes a subchunk sync packet payload into world-coordinate `BlockChangeFFI` entries.
pub fn decode_subchunk_packet(
    chunk_x: i32,
    chunk_z: i32,
    sub_y: u8,
    encoding_mode: u8,
    payload: &[u8],
) -> Result<Vec<BlockChangeFFI>, String> {
    if sub_y >= 16 {
        return Err(format!("invalid sub_y {sub_y}: must be in 0..16"));
    }

    let entries = palette::decode_subchunk_payload(encoding_mode & 0x0F, payload)?;
    let mut changes = Vec::with_capacity(entries.len());
    for (local_idx, cell_value) in entries {
        let (x, y, z) = local_idx_to_world(chunk_x, chunk_z, sub_y, local_idx);
        changes.push(BlockChangeFFI {
            x,
            y,
            z,
            cell_value,
        });
    }
    Ok(changes)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::{BTreeSet, HashSet};
    use std::mem::{align_of, size_of};
    use std::sync::atomic::{AtomicU64, Ordering};

    static TEST_COUNTER: AtomicU64 = AtomicU64::new(0);

    struct TempDirGuard {
        path: PathBuf,
    }

    impl TempDirGuard {
        fn new(name: &str) -> Self {
            let id = TEST_COUNTER.fetch_add(1, Ordering::Relaxed);
            let path = std::env::temp_dir().join(format!(
                "sc2_voxel_db_test_{name}_{}_{}",
                std::process::id(),
                id
            ));
            let _ = std::fs::remove_dir_all(&path);
            std::fs::create_dir_all(&path).expect("create temp test dir");
            Self { path }
        }
    }

    impl Drop for TempDirGuard {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.path);
        }
    }

    #[test]
    fn test_subchunk_key_size_alignment_ord_and_hash() {
        assert_eq!(size_of::<SubChunkKey>(), 10);
        assert_eq!(align_of::<SubChunkKey>(), 1);

        let k1 = SubChunkKey::new(-2, -1, 0, TAG_VOXEL_DATA);
        let k2 = SubChunkKey::new(-2, -1, 1, TAG_VOXEL_DATA);
        let k3 = SubChunkKey::new(-1, -1, 0, TAG_VOXEL_DATA);
        let k4 = SubChunkKey::new(0, 0, 15, TAG_VOXEL_DATA);

        assert!(k1 < k2);
        assert!(k2 < k3);
        assert!(k3 < k4);
        assert_eq!(k1, SubChunkKey::from_bytes(&k1.to_bytes()));
        assert!(!format!("{k1:?}").is_empty());

        let mut btree = BTreeSet::new();
        btree.insert(k4);
        btree.insert(k1);
        btree.insert(k3);
        btree.insert(k2);
        btree.insert(k1);
        assert_eq!(btree.len(), 4);

        let mut hash_set = HashSet::new();
        hash_set.insert(k1);
        hash_set.insert(k2);
        hash_set.insert(k3);
        hash_set.insert(k4);
        hash_set.insert(k1);
        assert_eq!(hash_set.len(), 4);
    }

    #[test]
    fn test_world_to_subchunk_negative_coords_and_bounds() {
        assert_eq!(world_to_subchunk(0, -1, 0), None);
        assert_eq!(world_to_subchunk(0, 256, 0), None);

        let samples = [
            (0, 0, 0, 0, 0, 0),
            (-1, 0, -1, -1, -1, 0),
            (-16, 15, -16, -1, -1, 0),
            (-17, 16, -32, -2, -2, 1),
            (15, 255, 15, 0, 0, 15),
            (31, 143, -1, 1, -1, 8),
            (i32::MIN, 64, i32::MAX, i32::MIN / 16, i32::MAX / 16, 4),
        ];

        for (x, y, z, exp_cx, exp_cz, exp_sy) in samples {
            let (key, local_idx) = world_to_subchunk(x, y, z).expect("valid y");
            let cx = key.chunk_x;
            let cz = key.chunk_z;
            let sy = key.sub_y;
            let tag = key.tag;
            assert_eq!(cx, exp_cx);
            assert_eq!(cz, exp_cz);
            assert_eq!(sy, exp_sy);
            assert_eq!(tag, TAG_VOXEL_DATA);
            assert!(local_idx < 4096);
            assert_eq!(local_idx_to_world(cx, cz, sy, local_idx), (x, y, z));
        }
    }

    #[test]
    fn test_engine_wal_recovery_compaction_and_restart() {
        let dir = TempDirGuard::new("engine_restart");

        // Session 1: record sparse + paletted deltas, then simulate ungraceful shutdown (no flush_to_disk).
        {
            let mut engine = VoxelDbEngine::new();
            assert_eq!(engine.init_store(&dir.path).unwrap(), 0);
            assert_eq!(engine.stats(), (0, 0));

            // Out-of-bounds y rejected.
            assert!(!engine.record_cell(0, -1, 0, 1));
            assert!(!engine.record_cell(0, 256, 0, 1));

            // Negative-coord sparse subchunk with overwrite.
            assert!(engine.record_cell(-1, 64, -1, 111));
            assert!(engine.record_cell(-1, 64, -1, 222));
            assert!(engine.record_cell(-16, 79, -16, 333));

            // Paletted-threshold subchunk (300 cells in chunk (1, 2), sub_y = 3).
            for i in 0..300i32 {
                let lx = i & 15;
                let lz = (i >> 4) & 15;
                let ly = (i >> 8) & 15;
                assert!(engine.record_cell(16 + lx, 48 + ly, 32 + lz, (i % 5) + 50));
            }

            let (subchunks, wal_kb) = engine.stats();
            assert_eq!(subchunks, 2);
            assert!(wal_kb >= 1);
        }

        // Session 2: recover from WAL alone, verify packets, then compact to world.scdb.
        {
            let mut engine = VoxelDbEngine::new();
            let loaded_cells = engine.init_store(&dir.path).unwrap();
            assert_eq!(loaded_cells, 302);
            assert_eq!(engine.stats().0, 2);

            let packets = engine.build_full_sync_packets(1152);
            assert_eq!(packets.len(), 2);
            let mut decoded_map = BTreeMap::new();
            for pkt in &packets {
                assert!(pkt.payload.len() <= 1152);
                let changes = decode_subchunk_packet(
                    pkt.chunk_x,
                    pkt.chunk_z,
                    pkt.sub_y,
                    pkt.encoding_mode,
                    &pkt.payload,
                )
                .unwrap();
                for ch in changes {
                    decoded_map.insert((ch.x, ch.y, ch.z), ch.cell_value);
                }
            }
            assert_eq!(decoded_map.len(), 302);
            assert_eq!(decoded_map[&(-1, 64, -1)], 222);
            assert_eq!(decoded_map[&(-16, 79, -16)], 333);

            engine.flush_to_disk().unwrap();
            assert_eq!(engine.stats(), (2, 0));
            assert!(dir.path.join("world.scdb").exists());
            assert_eq!(std::fs::metadata(dir.path.join("world.wal")).unwrap().len(), 0);

            // Append new WAL updates on top of compacted snapshot, then drop without flush.
            assert!(engine.record_cell(-1, 64, -1, 999)); // overwrite existing cell from .scdb
            assert!(engine.record_cell(100, 120, -200, 777)); // new subchunk
        }

        // Session 3: load .scdb + replay WAL overlay on top.
        {
            let mut engine = VoxelDbEngine::new();
            let loaded_cells = engine.init_store(&dir.path).unwrap();
            assert_eq!(loaded_cells, 303);
            assert_eq!(engine.stats().0, 3);

            let (k_neg, idx_neg) = world_to_subchunk(-1, 64, -1).unwrap();
            assert_eq!(engine.store().get_subchunk(&k_neg).unwrap()[&idx_neg], 999);

            let (k_new, idx_new) = world_to_subchunk(100, 120, -200).unwrap();
            assert_eq!(engine.store().get_subchunk(&k_new).unwrap()[&idx_new], 777);

            // Re-initializing against a fresh empty directory must clear previous in-memory state.
            let empty_dir = TempDirGuard::new("engine_reinit_empty");
            assert_eq!(engine.init_store(&empty_dir.path).unwrap(), 0);
            assert_eq!(engine.stats(), (0, 0));
        }
    }

    #[test]
    fn test_decode_subchunk_packet_rejects_invalid_sub_y() {
        let payload = lz4_flex::block::compress_prepend_size(&[0, 0]);
        let err = decode_subchunk_packet(0, 0, 16, ENCODING_SPARSE, &payload).unwrap_err();
        assert!(err.contains("sub_y"));
    }

    #[test]
    fn test_radial_sync_priority_orders_nearest_subchunks_first() {
        let mut engine = VoxelDbEngine::new();
        engine.set_spawn_chunk(10, -5);

        // Insert out of radial order.
        assert!(engine.record_cell(20 * 16, 64, -5 * 16, 1)); // dist_sq = 100
        assert!(engine.record_cell(12 * 16, 64, -4 * 16, 2)); // dist_sq = 4 + 1 = 5
        assert!(engine.record_cell(11 * 16, 64, -5 * 16, 3)); // dist_sq = 1, chunk_x = 11
        assert!(engine.record_cell(10 * 16, 64, -4 * 16, 4)); // dist_sq = 1, chunk_x = 10
        assert!(engine.record_cell(10 * 16, 64, -5 * 16, 5)); // dist_sq = 0, sub_y = 4
        assert!(engine.record_cell(10 * 16, 0, -5 * 16, 6)); // dist_sq = 0, sub_y = 0

        let full_coords: Vec<(i32, i32, u8)> = engine
            .build_full_sync_packets(1152)
            .into_iter()
            .map(|p| (p.chunk_x, p.chunk_z, p.sub_y))
            .collect();

        assert_eq!(
            full_coords,
            vec![
                (10, -5, 0),
                (10, -5, 4),
                (10, -4, 4),
                (11, -5, 4),
                (12, -4, 4),
                (20, -5, 4),
            ]
        );

        let broadcast_pkts = engine.build_sync_packets_for_peer(0, 1152);
        let broadcast_coords: Vec<(i32, i32, u8)> = broadcast_pkts
            .iter()
            .map(|p| (p.chunk_x, p.chunk_z, p.sub_y))
            .collect();
        assert_eq!(broadcast_coords, full_coords);
        assert!(broadcast_pkts.iter().all(|p| (p.encoding_mode >> 4) == 0));
    }

    #[test]
    fn test_incremental_revision_sync_skips_unchanged_and_tags_target_nibble() {
        let mut engine = VoxelDbEngine::new();
        assert_eq!(engine.store().current_revision(), 0);

        // Subchunk A: chunk (0, 0), Subchunk B: chunk (1, 0)
        assert!(engine.record_cell(1, 64, 2, 10));
        assert!(engine.record_cell(17, 64, 2, 20));
        assert_eq!(engine.store().current_revision(), 2);

        // Initial incremental sync for peer 3 -> both subchunks, upper nibble = 3.
        let p3_first = engine.build_sync_packets_for_peer(3, 1152);
        assert_eq!(p3_first.len(), 2);
        for pkt in &p3_first {
            assert_eq!(pkt.encoding_mode >> 4, 3);
            assert_eq!(pkt.encoding_mode & 0x0F, ENCODING_SPARSE);
            let decoded = decode_subchunk_packet(
                pkt.chunk_x,
                pkt.chunk_z,
                pkt.sub_y,
                pkt.encoding_mode,
                &pkt.payload,
            )
            .expect("decode_subchunk_packet must mask upper nibble");
            assert_eq!(decoded.len(), 1);
        }

        // Second sync for peer 3 with no mutations -> 0 packets.
        assert!(engine.build_sync_packets_for_peer(3, 1152).is_empty());

        // Independent peer 2 hasn't synced yet -> receives both subchunks tagged for peer 2.
        let p2_first = engine.build_sync_packets_for_peer(2, 1152);
        assert_eq!(p2_first.len(), 2);
        assert!(p2_first.iter().all(|p| (p.encoding_mode >> 4) == 2));

        // Re-record even with the same value in Subchunk A + add Subchunk C (chunk (2, 0)).
        assert!(engine.record_cell(1, 64, 2, 10));
        assert!(engine.record_cell(33, 64, 2, 30));
        assert_eq!(engine.store().current_revision(), 4);

        // Peer 3 receives only A (0, 0) and C (2, 0), skipping unchanged B (1, 0).
        let p3_second = engine.build_sync_packets_for_peer(3, 1152);
        let p3_chunks: Vec<(i32, i32)> = p3_second.iter().map(|p| (p.chunk_x, p.chunk_z)).collect();
        assert_eq!(p3_chunks, vec![(0, 0), (2, 0)]);
        assert!(p3_second.iter().all(|p| (p.encoding_mode >> 4) == 3));

        // Explicit decode check with upper nibble 3 | ENCODING_SPARSE.
        let sample_pkt = &p3_second[0];
        let explicit_mode = (3 << 4) | ENCODING_SPARSE;
        assert_eq!(sample_pkt.encoding_mode, explicit_mode);
        let decoded = decode_subchunk_packet(
            sample_pkt.chunk_x,
            sample_pkt.chunk_z,
            sample_pkt.sub_y,
            explicit_mode,
            &sample_pkt.payload,
        )
        .unwrap();
        assert_eq!(decoded[0].cell_value, 10);

        // Peer 0 broadcast returns all 3 subchunks with upper nibble 0.
        let broadcast = engine.build_sync_packets_for_peer(0, 1152);
        assert_eq!(broadcast.len(), 3);
        assert!(broadcast.iter().all(|p| (p.encoding_mode >> 4) == 0));
    }

    #[test]
    fn test_wal_group_commit_and_auto_compaction_threshold() {
        let dir = TempDirGuard::new("wal_auto_compact");
        let wal_path = dir.path.join("world.wal");
        let scdb_path = dir.path.join("world.scdb");

        {
            let mut engine = VoxelDbEngine::new();
            assert_eq!(engine.init_store(&dir.path).unwrap(), 0);

            // First 100 writes stay inside the 64 KiB BufWriter until flush_wal_buffer().
            for i in 0..100i32 {
                assert!(engine.record_cell(i % 16, 64, (i / 16) % 16, i + 1));
            }
            assert_eq!(std::fs::metadata(&wal_path).unwrap().len(), 0);
            assert!(engine.stats().1 >= 1);

            engine.flush_wal_buffer().unwrap();
            assert_eq!(
                std::fs::metadata(&wal_path).unwrap().len(),
                (100 * wal::WAL_RECORD_SIZE) as u64
            );
            assert!(!scdb_path.exists());

            // Advance just shy of the 4 MiB auto-compaction threshold (174,762 * 24 = 4,194,288 bytes).
            let records_to_threshold_minus_one =
                (WAL_AUTO_COMPACT_THRESHOLD_BYTES / wal::WAL_RECORD_SIZE as u64) as i32;
            for i in 100..records_to_threshold_minus_one {
                assert!(engine.record_cell(i % 16, 64, (i / 16) % 16, i + 1));
            }
            assert!(!scdb_path.exists());
            assert!(engine.wal_bytes < WAL_AUTO_COMPACT_THRESHOLD_BYTES);

            // Crossing 4 MiB triggers automatic flush_to_disk() and resets world.wal.
            assert!(engine.record_cell(5, 65, 5, 98765));
            assert!(scdb_path.exists());
            assert_eq!(std::fs::metadata(&wal_path).unwrap().len(), 0);
            assert_eq!(engine.stats().1, 0);
        }

        // Reopen and confirm the auto-compacted world.scdb persisted the latest cell.
        let mut reopened = VoxelDbEngine::new();
        assert!(reopened.init_store(&dir.path).unwrap() > 0);
        let (key, idx) = world_to_subchunk(5, 65, 5).unwrap();
        assert_eq!(reopened.store().get_subchunk(&key).unwrap()[&idx], 98765);
    }

    #[test]
    fn test_peer_revision_reset_close_releases_wal_and_corrupt_scdb_fallback() {
        let dir = TempDirGuard::new("close_and_reset");
        let wal_path = dir.path.join("world.wal");
        let scdb_path = dir.path.join("world.scdb");

        let mut engine = VoxelDbEngine::new();
        assert_eq!(engine.init_store(&dir.path).unwrap(), 0);
        assert!(engine.record_cell(-98, 65, -45, 42));
        assert!(engine.record_cell(-97, 65, -45, 43));

        // Peer 1 receives full sync once, then 0 packets on immediate repeat
        assert_eq!(engine.build_sync_packets_for_peer(1, 1152).len(), 1);
        assert_eq!(engine.build_sync_packets_for_peer(1, 1152).len(), 0);

        // Reset peer 1 revision (disconnect/reconnect) -> receives full sync again
        engine.reset_peer_revision(1);
        assert_eq!(engine.build_sync_packets_for_peer(1, 1152).len(), 1);

        // Close must flush to world.scdb, clear state, and release the OS handle to world.wal
        engine.close().unwrap();
        assert_eq!(engine.stats(), (0, 0));
        assert!(scdb_path.exists());
        // Removing world.wal proves the File handle is closed on Windows
        std::fs::remove_file(&wal_path).expect("world.wal handle must be released after close()");

        // Reopen from world.scdb alone -> cells restored cleanly
        let restored = engine.init_store(&dir.path).unwrap();
        assert_eq!(restored, 2);
        let (k, idx) = world_to_subchunk(-98, 65, -45).unwrap();
        assert_eq!(engine.store().get_subchunk(&k).unwrap()[&idx], 42);
        engine.close().unwrap();

        // Corrupt world.scdb and write a fresh WAL record; init_store must warn, replay WAL, and stay writable
        std::fs::write(&scdb_path, b"CORRUPTED_SCDB_BYTES").unwrap();
        {
            let mut writer = wal::WalWriter::open_append(&wal_path, Some(0)).unwrap();
            writer.append_record(-98, 70, -45, 777).unwrap();
            writer.flush().unwrap();
        }
        let recovered = engine.init_store(&dir.path).unwrap();
        assert_eq!(recovered, 1);
        assert!(engine.record_cell(-98, 71, -45, 888));
        engine.flush_wal_buffer().unwrap();
        assert!(std::fs::metadata(&wal_path).unwrap().len() >= (2 * wal::WAL_RECORD_SIZE) as u64);
    }

    #[test]
    fn test_record_baseline_cell_deduplicates_without_bumping_revision_or_wal() {
        let dir = TempDirGuard::new("baseline_dedup");
        let wal_path = dir.path.join("world.wal");
        let mut engine = VoxelDbEngine::new();
        assert_eq!(engine.init_store(&dir.path).unwrap(), 0);

        // First insert of a preexisting structure cell + dug air cell (0)
        assert!(engine.record_baseline_cell(-98, 65, -45, 42));
        assert!(engine.record_baseline_cell(-98, 64, -45, 0));
        assert!(!engine.record_baseline_cell(0, -1, 0, 5));
        assert!(!engine.record_baseline_cell(0, 256, 0, 5));
        engine.flush_wal_buffer().unwrap();
        let rev_after_first = engine.store().current_revision();
        let wal_after_first = std::fs::metadata(&wal_path).unwrap().len();
        assert_eq!(rev_after_first, 2);
        assert_eq!(wal_after_first, (2 * wal::WAL_RECORD_SIZE) as u64);

        // Sync peer 1
        assert_eq!(engine.build_sync_packets_for_peer(1, 1152).len(), 1);
        assert_eq!(engine.build_sync_packets_for_peer(1, 1152).len(), 0);

        // Re-scanning the exact same baseline cells must be a strict no-op (0 WAL, 0 rev bump, 0 packets)
        assert!(!engine.record_baseline_cell(-98, 65, -45, 42));
        assert!(!engine.record_baseline_cell(-98, 64, -45, 0));
        engine.flush_wal_buffer().unwrap();
        assert_eq!(engine.store().current_revision(), rev_after_first);
        assert_eq!(std::fs::metadata(&wal_path).unwrap().len(), wal_after_first);
        assert_eq!(engine.build_sync_packets_for_peer(1, 1152).len(), 0);

        // Updating an existing cell to a new value must record, append WAL, and emit 1 incremental packet
        assert!(engine.record_baseline_cell(-98, 65, -45, 99));
        engine.flush_wal_buffer().unwrap();
        assert_eq!(engine.store().current_revision(), rev_after_first + 1);
        assert_eq!(
            std::fs::metadata(&wal_path).unwrap().len(),
            (3 * wal::WAL_RECORD_SIZE) as u64
        );
        assert_eq!(engine.build_sync_packets_for_peer(1, 1152).len(), 1);
    }
}
