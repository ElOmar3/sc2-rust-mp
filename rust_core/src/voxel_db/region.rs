//! Compacted `world.scdb` region file writer and reader with CRC-32 and atomic rename.

use super::{palette, wal, SubChunkDeltaStore, SubChunkKey};
use std::collections::BTreeMap;
use std::fs::{File, OpenOptions};
use std::io::{self, BufReader, BufWriter, Read, Write};
use std::path::Path;

/// 4-byte file header magic for compacted region snapshots.
pub const SCDB_MAGIC: [u8; 4] = *b"SCDB";

/// Current `world.scdb` binary format version.
pub const SCDB_VERSION: u32 = 1;

/// Fixed 16-byte `world.scdb` header size.
pub const SCDB_HEADER_SIZE: usize = 16;

/// Defensive maximum compressed payload size for a single subchunk record (128 KiB).
const MAX_RECORD_PAYLOAD_LEN: usize = 128 * 1024;

fn write_region_file(tmp_path: &Path, entries: &[(&SubChunkKey, &BTreeMap<u16, i32>)]) -> io::Result<()> {
    let subchunk_count = u32::try_from(entries.len())
        .map_err(|_| io::Error::new(io::ErrorKind::InvalidInput, "too many subchunks for SCDB"))?;

    let file = OpenOptions::new()
        .create(true)
        .write(true)
        .truncate(true)
        .open(tmp_path)?;
    let mut writer = BufWriter::new(file);

    // 16-byte header: magic("SCDB"), version(1), subchunk_count, reserved(0).
    let mut header = [0u8; SCDB_HEADER_SIZE];
    header[0..4].copy_from_slice(&SCDB_MAGIC);
    header[4..8].copy_from_slice(&SCDB_VERSION.to_le_bytes());
    header[8..12].copy_from_slice(&subchunk_count.to_le_bytes());
    header[12..16].copy_from_slice(&0u32.to_le_bytes());
    writer.write_all(&header)?;

    let mut record_body = Vec::new();
    for &(key, deltas) in entries {
        let (encoding_mode, payload) = palette::encode_subchunk_unbounded(deltas);
        let payload_len = u32::try_from(payload.len())
            .map_err(|_| io::Error::new(io::ErrorKind::InvalidInput, "subchunk payload too large"))?;

        record_body.clear();
        record_body.reserve(15 + payload.len());
        record_body.extend_from_slice(&key.to_bytes());
        record_body.push(encoding_mode);
        record_body.extend_from_slice(&payload_len.to_le_bytes());
        record_body.extend_from_slice(&payload);

        let checksum = wal::crc32(&record_body);
        writer.write_all(&record_body)?;
        writer.write_all(&checksum.to_le_bytes())?;
    }

    writer.flush()?;
    let file = writer.into_inner().map_err(|e| e.into_error())?;
    file.sync_all()?;
    Ok(())
}

/// Atomically writes `world.scdb` via `world.scdb.tmp` + `sync_all()` + rename.
pub fn save_region(world_dir: &Path, store: &SubChunkDeltaStore) -> io::Result<()> {
    let entries: Vec<(&SubChunkKey, &BTreeMap<u16, i32>)> = store
        .iter()
        .filter(|(_, deltas)| !deltas.is_empty())
        .collect();

    let tmp_path = world_dir.join("world.scdb.tmp");
    let final_path = world_dir.join("world.scdb");

    if let Err(err) = write_region_file(&tmp_path, &entries) {
        let _ = std::fs::remove_file(&tmp_path);
        return Err(err);
    }

    std::fs::rename(&tmp_path, &final_path)?;
    Ok(())
}

/// Reads and CRC-verifies a `world.scdb` snapshot into a `SubChunkDeltaStore`.
pub fn load_region(path: &Path) -> io::Result<SubChunkDeltaStore> {
    let file = File::open(path)?;
    let mut reader = BufReader::new(file);

    let mut header = [0u8; SCDB_HEADER_SIZE];
    reader.read_exact(&mut header)?;

    if header[0..4] != SCDB_MAGIC {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "invalid SCDB header magic",
        ));
    }

    let version = u32::from_le_bytes([header[4], header[5], header[6], header[7]]);
    if version != SCDB_VERSION {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            format!("unsupported SCDB version: {version}"),
        ));
    }

    let subchunk_count = u32::from_le_bytes([header[8], header[9], header[10], header[11]]) as usize;
    let mut store = SubChunkDeltaStore::new();
    let mut prefix = [0u8; 15];
    let mut crc_bytes = [0u8; 4];

    for idx in 0..subchunk_count {
        reader.read_exact(&mut prefix)?;
        let key_bytes: [u8; 10] = prefix[0..10]
            .try_into()
            .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "bad key slice"))?;
        let key = SubChunkKey::from_bytes(&key_bytes);
        let encoding_mode = prefix[10];
        let payload_len =
            u32::from_le_bytes([prefix[11], prefix[12], prefix[13], prefix[14]]) as usize;

        if payload_len > MAX_RECORD_PAYLOAD_LEN {
            return Err(io::Error::new(
                io::ErrorKind::InvalidData,
                format!("SCDB record {idx} payload_len {payload_len} exceeds safety limit"),
            ));
        }

        let mut record_body = vec![0u8; 15 + payload_len];
        record_body[0..15].copy_from_slice(&prefix);
        reader.read_exact(&mut record_body[15..])?;
        reader.read_exact(&mut crc_bytes)?;

        let expected_crc = u32::from_le_bytes(crc_bytes);
        let actual_crc = wal::crc32(&record_body);
        if actual_crc != expected_crc {
            return Err(io::Error::new(
                io::ErrorKind::InvalidData,
                format!(
                    "SCDB record {idx} CRC32 mismatch: expected {expected_crc:#010x}, got {actual_crc:#010x}"
                ),
            ));
        }

        let entries = palette::decode_subchunk_payload(encoding_mode, &record_body[15..])
            .map_err(|msg| io::Error::new(io::ErrorKind::InvalidData, msg))?;
        store.insert_subchunk_cells(key, entries);
    }

    Ok(store)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;
    use std::sync::atomic::{AtomicU64, Ordering};

    static TEST_COUNTER: AtomicU64 = AtomicU64::new(0);

    struct TempDirGuard {
        path: PathBuf,
    }

    impl TempDirGuard {
        fn new(name: &str) -> Self {
            let id = TEST_COUNTER.fetch_add(1, Ordering::Relaxed);
            let path = std::env::temp_dir().join(format!(
                "sc2_region_test_{name}_{}_{}",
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
    fn test_region_save_load_roundtrip_sparse_and_unbounded_paletted() {
        let dir = TempDirGuard::new("roundtrip");
        let mut store = SubChunkDeltaStore::new();

        // Sparse subchunk at negative coordinates.
        store.record_cell(-17, 65, -3, 101);
        store.record_cell(-18, 66, -4, 202);
        store.record_cell(-19, 67, -5, 303);

        // Dense 4096-cell subchunk (uncompressed/compressed > UDP MTU, proving region is unbounded).
        for ly in 0..16u32 {
            for lz in 0..16u32 {
                for lx in 0..16u32 {
                    let val = (ly * 256 + lz * 16 + lx).wrapping_mul(2_654_435_761u32) as i32;
                    let safe_val = if val == palette::UNMODIFIED_SENTINEL {
                        1
                    } else {
                        val
                    };
                    assert!(store.record_cell(16 + lx as i32, 16 + ly as i32, 32 + lz as i32, safe_val));
                }
            }
        }

        save_region(&dir.path, &store).expect("save_region");
        let scdb_path = dir.path.join("world.scdb");
        let tmp_path = dir.path.join("world.scdb.tmp");
        assert!(scdb_path.exists());
        assert!(!tmp_path.exists(), ".tmp must be renamed away cleanly");

        let loaded = load_region(&scdb_path).expect("load_region");
        assert_eq!(loaded, store);
        assert_eq!(loaded.subchunk_count(), 2);
        assert_eq!(loaded.total_cell_count(), 4099);
    }

    #[test]
    fn test_region_detects_crc_corruption() {
        let dir = TempDirGuard::new("crc_corrupt");
        let mut store = SubChunkDeltaStore::new();
        store.record_cell(5, 70, 8, 999);
        save_region(&dir.path, &store).expect("save_region");

        let scdb_path = dir.path.join("world.scdb");
        let mut bytes = std::fs::read(&scdb_path).unwrap();
        let last_idx = bytes.len() - 5; // Flip a payload byte just before the trailing CRC.
        bytes[last_idx] ^= 0x80;
        std::fs::write(&scdb_path, &bytes).unwrap();

        let err = load_region(&scdb_path).unwrap_err();
        assert_eq!(err.kind(), io::ErrorKind::InvalidData);
    }

    #[test]
    fn test_region_empty_store_roundtrip() {
        let dir = TempDirGuard::new("empty");
        let store = SubChunkDeltaStore::new();
        save_region(&dir.path, &store).expect("save empty region");

        let scdb_path = dir.path.join("world.scdb");
        assert_eq!(std::fs::metadata(&scdb_path).unwrap().len(), SCDB_HEADER_SIZE as u64);

        let loaded = load_region(&scdb_path).expect("load empty region");
        assert_eq!(loaded.subchunk_count(), 0);
        assert_eq!(loaded.total_cell_count(), 0);
    }
}
