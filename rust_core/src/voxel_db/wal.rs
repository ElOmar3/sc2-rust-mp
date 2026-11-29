//! Append-only Write-Ahead Log (`world.wal`) with pure-Rust IEEE CRC-32 verification.

use std::fs::{File, OpenOptions};
use std::io::{self, BufReader, BufWriter, Read, Seek, SeekFrom, Write};
use std::path::Path;

/// 4-byte record header: "WL" + version 1 + record type 0.
pub const WAL_MAGIC: [u8; 4] = [0x57, 0x4C, 0x01, 0x00];

/// Fixed size of every WAL record in bytes.
pub const WAL_RECORD_SIZE: usize = 24;

/// User-space buffer capacity for WAL Group Commit batching (64 KiB).
pub const WAL_BUFFER_CAPACITY: usize = 64 * 1024;

const fn build_crc32_table() -> [u32; 256] {
    let mut table = [0u32; 256];
    let mut i = 0;
    while i < 256 {
        let mut crc = i as u32;
        let mut bit = 0;
        while bit < 8 {
            if (crc & 1) != 0 {
                crc = (crc >> 1) ^ 0xEDB8_8320;
            } else {
                crc >>= 1;
            }
            bit += 1;
        }
        table[i] = crc;
        i += 1;
    }
    table
}

const CRC32_TABLE: [u32; 256] = build_crc32_table();

/// Computes the standard IEEE 802.3 CRC-32 checksum in pure Rust.
pub fn crc32(data: &[u8]) -> u32 {
    let mut crc = 0xFFFF_FFFFu32;
    for &byte in data {
        let idx = ((crc ^ (byte as u32)) & 0xFF) as usize;
        crc = (crc >> 8) ^ CRC32_TABLE[idx];
    }
    !crc
}

/// Diagnostic detail describing why WAL replay stopped early.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum WalCorruption {
    TruncatedTail { offset: u64, remaining_bytes: usize },
    InvalidMagic { offset: u64, magic: [u8; 4] },
    CrcMismatch { offset: u64, expected: u32, actual: u32 },
}

/// Full replay result including valid entries, valid byte length, and any detected corruption.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct WalReplayReport {
    pub entries: Vec<(i32, i32, i32, i32)>,
    pub valid_bytes: u64,
    pub corruption: Option<WalCorruption>,
}

/// Append-only buffered writer for `world.wal`.
#[derive(Debug)]
pub struct WalWriter {
    writer: BufWriter<File>,
}

impl WalWriter {
    /// Opens `world.wal` for appending, optionally truncating a corrupt tail first.
    pub fn open_append(path: &Path, truncate_to: Option<u64>) -> io::Result<Self> {
        let mut file = OpenOptions::new()
            .create(true)
            .read(true)
            .write(true)
            .open(path)?;
        if let Some(valid_len) = truncate_to {
            file.set_len(valid_len)?;
        }
        file.seek(SeekFrom::End(0))?;
        Ok(Self {
            writer: BufWriter::with_capacity(WAL_BUFFER_CAPACITY, file),
        })
    }

    /// Appends a single 24-byte block-delta record into the 64 KiB WAL buffer.
    pub fn append_record(&mut self, x: i32, y: i32, z: i32, value: i32) -> io::Result<usize> {
        let mut rec = [0u8; WAL_RECORD_SIZE];
        rec[0..4].copy_from_slice(&WAL_MAGIC);
        rec[4..8].copy_from_slice(&x.to_le_bytes());
        rec[8..12].copy_from_slice(&y.to_le_bytes());
        rec[12..16].copy_from_slice(&z.to_le_bytes());
        rec[16..20].copy_from_slice(&value.to_le_bytes());
        let checksum = crc32(&rec[4..20]);
        rec[20..24].copy_from_slice(&checksum.to_le_bytes());

        self.writer.write_all(&rec)?;
        Ok(WAL_RECORD_SIZE)
    }

    /// Writes buffered WAL records to the OS without blocking on `sync_all`.
    pub fn flush_buffer(&mut self) -> io::Result<()> {
        self.writer.flush()
    }

    /// Flushes and syncs WAL file buffers to disk.
    pub fn flush(&mut self) -> io::Result<()> {
        self.writer.flush()?;
        self.writer.get_ref().sync_all()
    }

    /// Truncates the WAL to zero bytes after a successful `.scdb` compaction.
    pub fn reset(&mut self) -> io::Result<()> {
        self.writer.flush()?;
        let file = self.writer.get_mut();
        file.set_len(0)?;
        file.seek(SeekFrom::Start(0))?;
        file.sync_all()
    }
}

impl Drop for WalWriter {
    fn drop(&mut self) {
        let _ = self.writer.flush();
    }
}

fn read_frame_or_eof(reader: &mut BufReader<File>, buf: &mut [u8; WAL_RECORD_SIZE]) -> io::Result<usize> {
    let mut filled = 0;
    while filled < WAL_RECORD_SIZE {
        match reader.read(&mut buf[filled..]) {
            Ok(0) => break,
            Ok(n) => filled += n,
            Err(e) if e.kind() == io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(e),
        }
    }
    Ok(filled)
}

/// Replays `world.wal` and reports any tail truncation, magic mismatch, or CRC32 corruption.
pub fn replay_wal_checked(path: &Path) -> io::Result<WalReplayReport> {
    let file = File::open(path)?;
    let mut reader = BufReader::new(file);
    let mut entries = Vec::new();
    let mut valid_bytes = 0u64;
    let mut buf = [0u8; WAL_RECORD_SIZE];
    let mut corruption = None;

    loop {
        let n = read_frame_or_eof(&mut reader, &mut buf)?;
        if n == 0 {
            break;
        }
        if n < WAL_RECORD_SIZE {
            corruption = Some(WalCorruption::TruncatedTail {
                offset: valid_bytes,
                remaining_bytes: n,
            });
            break;
        }
        if buf[0..4] != WAL_MAGIC {
            corruption = Some(WalCorruption::InvalidMagic {
                offset: valid_bytes,
                magic: [buf[0], buf[1], buf[2], buf[3]],
            });
            break;
        }

        let expected_crc = u32::from_le_bytes([buf[20], buf[21], buf[22], buf[23]]);
        let actual_crc = crc32(&buf[4..20]);
        if actual_crc != expected_crc {
            corruption = Some(WalCorruption::CrcMismatch {
                offset: valid_bytes,
                expected: expected_crc,
                actual: actual_crc,
            });
            break;
        }

        let x = i32::from_le_bytes([buf[4], buf[5], buf[6], buf[7]]);
        let y = i32::from_le_bytes([buf[8], buf[9], buf[10], buf[11]]);
        let z = i32::from_le_bytes([buf[12], buf[13], buf[14], buf[15]]);
        let value = i32::from_le_bytes([buf[16], buf[17], buf[18], buf[19]]);
        entries.push((x, y, z, value));
        valid_bytes += WAL_RECORD_SIZE as u64;
    }

    Ok(WalReplayReport {
        entries,
        valid_bytes,
        corruption,
    })
}

/// Replays valid WAL entries, stopping cleanly on a truncated tail or CRC32 mismatch.
pub fn replay_wal(path: &Path) -> io::Result<(Vec<(i32, i32, i32, i32)>, u64)> {
    let report = replay_wal_checked(path)?;
    Ok((report.entries, report.valid_bytes))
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
                "sc2_wal_test_{name}_{}_{}",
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
    fn test_crc32_known_vectors() {
        assert_eq!(crc32(b""), 0x0000_0000);
        assert_eq!(crc32(b"123456789"), 0xCBF4_3926);
        assert_eq!(crc32(&[0x00]), 0xD202_EF8D);
        assert_ne!(crc32(b"123456789"), crc32(b"123456788"));
    }

    #[test]
    fn test_wal_write_and_replay_roundtrip() {
        let dir = TempDirGuard::new("roundtrip");
        let wal_path = dir.path.join("world.wal");

        let expected = vec![
            (0, 64, 0, 1),
            (-16, 0, -1, 42),
            (1024, 255, -2048, -123456),
            (i32::MIN, 128, i32::MAX, i32::MAX),
        ];

        {
            let mut writer = WalWriter::open_append(&wal_path, None).expect("open wal");
            for &(x, y, z, val) in &expected {
                let n = writer.append_record(x, y, z, val).expect("append");
                assert_eq!(n, WAL_RECORD_SIZE);
            }
            writer.flush().expect("flush");
        }

        let meta = std::fs::metadata(&wal_path).expect("metadata");
        assert_eq!(meta.len(), (expected.len() * WAL_RECORD_SIZE) as u64);

        let report = replay_wal_checked(&wal_path).expect("replay");
        assert_eq!(report.entries, expected);
        assert_eq!(report.valid_bytes, 96);
        assert_eq!(report.corruption, None);
    }

    #[test]
    fn test_wal_stops_cleanly_on_truncated_tail() {
        let dir = TempDirGuard::new("truncated_tail");
        let wal_path = dir.path.join("world.wal");

        {
            let mut writer = WalWriter::open_append(&wal_path, None).expect("open wal");
            writer.append_record(1, 2, 3, 10).unwrap();
            writer.append_record(4, 5, 6, 20).unwrap();
            writer.append_record(7, 8, 9, 30).unwrap();
            writer.flush().unwrap();
        }

        // Simulate crash mid-record by appending 11 partial bytes.
        {
            let mut file = OpenOptions::new().append(true).open(&wal_path).unwrap();
            file.write_all(&[0x57, 0x4C, 0x01, 0x00, 1, 2, 3, 4, 5, 6, 7])
                .unwrap();
        }

        let (entries, valid_bytes) = replay_wal(&wal_path).expect("replay");
        assert_eq!(entries, vec![(1, 2, 3, 10), (4, 5, 6, 20), (7, 8, 9, 30)]);
        assert_eq!(valid_bytes, 72);

        let report = replay_wal_checked(&wal_path).expect("checked replay");
        assert_eq!(
            report.corruption,
            Some(WalCorruption::TruncatedTail {
                offset: 72,
                remaining_bytes: 11,
            })
        );
    }

    #[test]
    fn test_wal_detects_crc_corruption_and_recovers_prefix() {
        let dir = TempDirGuard::new("crc_corrupt");
        let wal_path = dir.path.join("world.wal");

        {
            let mut writer = WalWriter::open_append(&wal_path, None).expect("open wal");
            writer.append_record(10, 20, 30, 100).unwrap();
            writer.append_record(11, 21, 31, 200).unwrap();
            writer.append_record(12, 22, 32, 300).unwrap();
            writer.append_record(13, 23, 33, 400).unwrap();
            writer.flush().unwrap();
        }

        // Flip 1 bit inside the payload of record #3 (byte offset 2 * 24 + 8 = 56).
        let mut raw = std::fs::read(&wal_path).unwrap();
        raw[56] ^= 0x01;
        std::fs::write(&wal_path, &raw).unwrap();

        let (entries, valid_bytes) = replay_wal(&wal_path).expect("replay");
        assert_eq!(entries, vec![(10, 20, 30, 100), (11, 21, 31, 200)]);
        assert_eq!(valid_bytes, 48);

        let report = replay_wal_checked(&wal_path).expect("checked replay");
        assert!(matches!(
            report.corruption,
            Some(WalCorruption::CrcMismatch { offset: 48, .. })
        ));
    }

    #[test]
    fn test_wal_detects_invalid_magic() {
        let dir = TempDirGuard::new("bad_magic");
        let wal_path = dir.path.join("world.wal");

        {
            let mut writer = WalWriter::open_append(&wal_path, None).expect("open wal");
            writer.append_record(1, 2, 3, 4).unwrap();
            writer.append_record(5, 6, 7, 8).unwrap();
            writer.flush().unwrap();
        }

        let mut raw = std::fs::read(&wal_path).unwrap();
        raw[24] = 0xFF;
        std::fs::write(&wal_path, &raw).unwrap();

        let report = replay_wal_checked(&wal_path).expect("checked replay");
        assert_eq!(report.entries, vec![(1, 2, 3, 4)]);
        assert_eq!(report.valid_bytes, 24);
        assert_eq!(
            report.corruption,
            Some(WalCorruption::InvalidMagic {
                offset: 24,
                magic: [0xFF, 0x4C, 0x01, 0x00],
            })
        );
    }

    #[test]
    fn test_wal_group_commit_buffer_flush_drop_and_reset() {
        let dir = TempDirGuard::new("group_commit");
        let wal_path = dir.path.join("world.wal");

        {
            let mut writer = WalWriter::open_append(&wal_path, None).expect("open wal");
            writer.append_record(1, 10, 2, 100).unwrap();
            writer.append_record(3, 20, 4, 200).unwrap();
            // Records remain in the 64 KiB user-space buffer until flush_buffer/flush/drop.
            assert_eq!(std::fs::metadata(&wal_path).unwrap().len(), 0);

            writer.flush_buffer().unwrap();
            assert_eq!(
                std::fs::metadata(&wal_path).unwrap().len(),
                (2 * WAL_RECORD_SIZE) as u64
            );

            writer.append_record(5, 30, 6, 300).unwrap();
            assert_eq!(
                std::fs::metadata(&wal_path).unwrap().len(),
                (2 * WAL_RECORD_SIZE) as u64
            );
            // Drop must flush the remaining buffered record cleanly.
        }

        let report = replay_wal_checked(&wal_path).expect("replay");
        assert_eq!(report.entries, vec![(1, 10, 2, 100), (3, 20, 4, 200), (5, 30, 6, 300)]);
        assert_eq!(report.corruption, None);

        {
            let mut writer = WalWriter::open_append(&wal_path, None).expect("reopen wal");
            writer.append_record(7, 40, 8, 400).unwrap();
            writer.reset().unwrap();
        }
        assert_eq!(std::fs::metadata(&wal_path).unwrap().len(), 0);
    }
}
