//! Hybrid Sparse + Adaptive Paletted SubChunk Compression with LZ4 & UDP MTU Splitting.

use super::{
    EncodedSubChunkPacket, SubChunkKey, ENCODING_PALETTED, ENCODING_SPARSE, SPARSE_THRESHOLD,
    SUBCHUNK_CELL_COUNT,
};
use std::collections::{BTreeMap, HashMap};

/// Sentinel value representing an unmodified cell inside a 4096-cell paletted subchunk.
pub const UNMODIFIED_SENTINEL: i32 = i32::MIN;

/// Hard upper bound on decompressed subchunk payloads to guard against malformed size headers.
const MAX_DECOMPRESSED_BYTES: usize = 65_536;

/// Adaptive bit-packed 16x16x16 subchunk palette representation (`0`, `4`, `8`, or `16` bits/cell).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PalettedSubChunk {
    pub bits_per_block: u8,
    pub palette: Vec<i32>,
    pub words: Vec<u64>,
}

fn expected_word_count(bits_per_block: u8) -> Result<usize, String> {
    match bits_per_block {
        0 => Ok(0),
        4 => Ok(SUBCHUNK_CELL_COUNT / 16),
        8 => Ok(SUBCHUNK_CELL_COUNT / 8),
        16 => Ok(SUBCHUNK_CELL_COUNT / 4),
        other => Err(format!("invalid paletted bits_per_block: {other}")),
    }
}

impl PalettedSubChunk {
    /// Packs a full 4096-cell subchunk into the smallest valid bit width (`0`, `4`, `8`, or `16`).
    pub fn from_cells(cells: &[i32; SUBCHUNK_CELL_COUNT]) -> Self {
        let mut palette = Vec::new();
        let mut index_by_val: HashMap<i32, u16> = HashMap::new();

        for &cell in cells {
            if !index_by_val.contains_key(&cell) {
                let idx = palette.len() as u16;
                palette.push(cell);
                index_by_val.insert(cell, idx);
            }
        }

        let bits_per_block: u8 = match palette.len() {
            0 | 1 => 0,
            2..=16 => 4,
            17..=256 => 8,
            _ => 16,
        };

        if bits_per_block == 0 {
            return Self {
                bits_per_block,
                palette,
                words: Vec::new(),
            };
        }

        let b = bits_per_block as usize;
        let entries_per_word = 64 / b;
        let word_count = SUBCHUNK_CELL_COUNT / entries_per_word;
        let mut words = vec![0u64; word_count];

        for (cell_idx, &cell) in cells.iter().enumerate() {
            let p_idx = index_by_val[&cell] as u64;
            let word_idx = cell_idx / entries_per_word;
            let bit_offset = (cell_idx % entries_per_word) * b;
            words[word_idx] |= p_idx << bit_offset;
        }

        Self {
            bits_per_block,
            palette,
            words,
        }
    }

    /// Builds a `PalettedSubChunk` from sparse deltas, filling untouched cells with `UNMODIFIED_SENTINEL`.
    pub fn from_deltas(deltas: &BTreeMap<u16, i32>) -> Self {
        let mut cells = [UNMODIFIED_SENTINEL; SUBCHUNK_CELL_COUNT];
        for (&local_idx, &value) in deltas {
            if (local_idx as usize) < SUBCHUNK_CELL_COUNT {
                cells[local_idx as usize] = value;
            }
        }
        Self::from_cells(&cells)
    }

    /// Unpacks all 4096 cells from the bit-packed `u64` words.
    pub fn to_cells(&self) -> Result<[i32; SUBCHUNK_CELL_COUNT], String> {
        if self.palette.is_empty() || self.palette.len() > SUBCHUNK_CELL_COUNT {
            return Err(format!("invalid palette length: {}", self.palette.len()));
        }
        let expected_words = expected_word_count(self.bits_per_block)?;
        if self.words.len() != expected_words {
            return Err(format!(
                "invalid word count {}: expected {expected_words} for {}-bit palette",
                self.words.len(),
                self.bits_per_block
            ));
        }

        if self.bits_per_block == 0 {
            return Ok([self.palette[0]; SUBCHUNK_CELL_COUNT]);
        }

        let b = self.bits_per_block as usize;
        let entries_per_word = 64 / b;
        let mask = (1u64 << b) - 1;
        let mut cells = [0i32; SUBCHUNK_CELL_COUNT];

        for (cell_idx, out_cell) in cells.iter_mut().enumerate() {
            let word_idx = cell_idx / entries_per_word;
            let bit_offset = (cell_idx % entries_per_word) * b;
            let p_idx = ((self.words[word_idx] >> bit_offset) & mask) as usize;
            let &value = self.palette.get(p_idx).ok_or_else(|| {
                format!(
                    "palette index {p_idx} out of bounds (palette len {})",
                    self.palette.len()
                )
            })?;
            *out_cell = value;
        }

        Ok(cells)
    }

    /// Extracts all modified `(local_idx, cell_value)` deltas, filtering out `UNMODIFIED_SENTINEL`.
    pub fn to_deltas(&self) -> Result<Vec<(u16, i32)>, String> {
        let cells = self.to_cells()?;
        let mut deltas = Vec::new();
        for (idx, &val) in cells.iter().enumerate() {
            if val != UNMODIFIED_SENTINEL {
                deltas.push((idx as u16, val));
            }
        }
        Ok(deltas)
    }

    /// Serializes `(bits_per_block, palette_len, palette, words_len, words)` in little-endian order.
    pub fn serialize(&self) -> Vec<u8> {
        let cap = 1 + 2 + self.palette.len() * 4 + 2 + self.words.len() * 8;
        let mut out = Vec::with_capacity(cap);
        out.push(self.bits_per_block);
        out.extend_from_slice(&(self.palette.len() as u16).to_le_bytes());
        for &entry in &self.palette {
            out.extend_from_slice(&entry.to_le_bytes());
        }
        out.extend_from_slice(&(self.words.len() as u16).to_le_bytes());
        for &word in &self.words {
            out.extend_from_slice(&word.to_le_bytes());
        }
        out
    }

    /// Deserializes and validates a paletted subchunk byte buffer.
    pub fn deserialize(raw: &[u8]) -> Result<Self, String> {
        if raw.len() < 3 {
            return Err("paletted payload too short for header".to_string());
        }
        let bits_per_block = raw[0];
        let expected_words = expected_word_count(bits_per_block)?;
        let palette_len = u16::from_le_bytes([raw[1], raw[2]]) as usize;

        let max_entries_for_bits = 1usize << bits_per_block;
        if palette_len == 0
            || palette_len > SUBCHUNK_CELL_COUNT
            || palette_len > max_entries_for_bits
        {
            return Err(format!(
                "invalid palette_len {palette_len} for {bits_per_block}-bit palette"
            ));
        }

        let palette_bytes = palette_len * 4;
        let words_len_off = 3 + palette_bytes;
        if raw.len() < words_len_off + 2 {
            return Err("paletted payload truncated inside palette".to_string());
        }

        let mut palette = Vec::with_capacity(palette_len);
        for i in 0..palette_len {
            let off = 3 + i * 4;
            palette.push(i32::from_le_bytes([
                raw[off],
                raw[off + 1],
                raw[off + 2],
                raw[off + 3],
            ]));
        }

        let words_len = u16::from_le_bytes([raw[words_len_off], raw[words_len_off + 1]]) as usize;
        if words_len != expected_words {
            return Err(format!(
                "invalid words_len {words_len}: expected {expected_words}"
            ));
        }

        let words_off = words_len_off + 2;
        let expected_total = words_off + words_len * 8;
        if raw.len() != expected_total {
            return Err(format!(
                "paletted payload length mismatch: got {}, expected {expected_total}",
                raw.len()
            ));
        }

        let mut words = Vec::with_capacity(words_len);
        for i in 0..words_len {
            let off = words_off + i * 8;
            words.push(u64::from_le_bytes([
                raw[off],
                raw[off + 1],
                raw[off + 2],
                raw[off + 3],
                raw[off + 4],
                raw[off + 5],
                raw[off + 6],
                raw[off + 7],
            ]));
        }

        Ok(Self {
            bits_per_block,
            palette,
            words,
        })
    }
}

fn encode_sparse_entries(entries: &[(u16, i32)]) -> Vec<u8> {
    let mut raw = Vec::with_capacity(2 + entries.len() * 6);
    raw.extend_from_slice(&(entries.len() as u16).to_le_bytes());
    for &(local_idx, cell_value) in entries {
        raw.extend_from_slice(&local_idx.to_le_bytes());
        raw.extend_from_slice(&cell_value.to_le_bytes());
    }
    lz4_flex::block::compress_prepend_size(&raw)
}

/// Encodes a subchunk using the hybrid Sparse/Paletted rule without any UDP MTU constraint.
pub fn encode_subchunk_unbounded(deltas: &BTreeMap<u16, i32>) -> (u8, Vec<u8>) {
    if deltas.len() < SPARSE_THRESHOLD {
        let entries: Vec<(u16, i32)> = deltas.iter().map(|(&idx, &val)| (idx, val)).collect();
        (ENCODING_SPARSE, encode_sparse_entries(&entries))
    } else {
        let paletted = PalettedSubChunk::from_deltas(deltas);
        let serialized = paletted.serialize();
        (
            ENCODING_PALETTED,
            lz4_flex::block::compress_prepend_size(&serialized),
        )
    }
}

/// Encodes a subchunk's delta map into one or more MTU-bounded packets (`payload.len() <= max_payload_len`).
pub fn encode_subchunk_packets(
    key: SubChunkKey,
    deltas: &BTreeMap<u16, i32>,
    max_payload_len: usize,
) -> Vec<EncodedSubChunkPacket> {
    if deltas.is_empty() {
        return Vec::new();
    }

    let chunk_x = key.chunk_x;
    let chunk_z = key.chunk_z;
    let sub_y = key.sub_y;

    let (encoding_mode, payload) = encode_subchunk_unbounded(deltas);
    if payload.len() <= max_payload_len {
        return vec![EncodedSubChunkPacket {
            chunk_x,
            chunk_z,
            sub_y,
            encoding_mode,
            payload,
        }];
    }

    // Fallback to Sparse sub-batches so every UDP packet respects max_payload_len.
    let entries: Vec<(u16, i32)> = deltas.iter().map(|(&idx, &val)| (idx, val)).collect();
    let mut batch_size = (max_payload_len.saturating_sub(32) / 6).clamp(1, 180);

    loop {
        let mut packets = Vec::with_capacity((entries.len() + batch_size - 1) / batch_size);
        let mut exceeded = false;

        for chunk in entries.chunks(batch_size) {
            let chunk_payload = encode_sparse_entries(chunk);
            if chunk_payload.len() > max_payload_len && batch_size > 1 {
                exceeded = true;
                break;
            }
            packets.push(EncodedSubChunkPacket {
                chunk_x,
                chunk_z,
                sub_y,
                encoding_mode: ENCODING_SPARSE,
                payload: chunk_payload,
            });
        }

        if !exceeded {
            return packets;
        }
        batch_size = (batch_size / 2).max(1);
    }
}

/// Decompresses and decodes a Sparse or Paletted subchunk payload into `(local_idx, cell_value)` pairs.
pub fn decode_subchunk_payload(
    encoding_mode: u8,
    payload: &[u8],
) -> Result<Vec<(u16, i32)>, String> {
    let (declared_size, _) = lz4_flex::block::uncompressed_size(payload)
        .map_err(|e| format!("invalid lz4 size header: {e}"))?;
    if declared_size > MAX_DECOMPRESSED_BYTES {
        return Err(format!(
            "uncompressed payload size {declared_size} exceeds {MAX_DECOMPRESSED_BYTES} byte limit"
        ));
    }

    let raw = lz4_flex::block::decompress_size_prepended(payload)
        .map_err(|e| format!("lz4 decompression failed: {e}"))?;
    if raw.len() > MAX_DECOMPRESSED_BYTES {
        return Err(format!(
            "decompressed payload length {} exceeds {MAX_DECOMPRESSED_BYTES} byte limit",
            raw.len()
        ));
    }

    match encoding_mode {
        ENCODING_SPARSE => {
            if raw.len() < 2 {
                return Err("sparse payload too short for entry count".to_string());
            }
            let count = u16::from_le_bytes([raw[0], raw[1]]) as usize;
            let expected_len = 2 + count * 6;
            if raw.len() != expected_len {
                return Err(format!(
                    "sparse payload length mismatch: got {}, expected {expected_len}",
                    raw.len()
                ));
            }
            let mut entries = Vec::with_capacity(count);
            for i in 0..count {
                let off = 2 + i * 6;
                let local_idx = u16::from_le_bytes([raw[off], raw[off + 1]]);
                if (local_idx as usize) >= SUBCHUNK_CELL_COUNT {
                    return Err(format!(
                        "sparse local_idx {local_idx} out of range (0..{SUBCHUNK_CELL_COUNT})"
                    ));
                }
                let cell_value = i32::from_le_bytes([
                    raw[off + 2],
                    raw[off + 3],
                    raw[off + 4],
                    raw[off + 5],
                ]);
                entries.push((local_idx, cell_value));
            }
            Ok(entries)
        }
        ENCODING_PALETTED => {
            let paletted = PalettedSubChunk::deserialize(&raw)?;
            paletted.to_deltas()
        }
        other => Err(format!("unsupported subchunk encoding_mode: {other}")),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::voxel_db::TAG_VOXEL_DATA;

    fn test_key() -> SubChunkKey {
        SubChunkKey::new(-3, 7, 4, TAG_VOXEL_DATA)
    }

    fn mix_u32(mut x: u32) -> i32 {
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        x = x.wrapping_mul(0x9E37_79B9);
        // Avoid accidental collision with UNMODIFIED_SENTINEL in random cell tests.
        let val = x as i32;
        if val == UNMODIFIED_SENTINEL {
            0
        } else {
            val
        }
    }

    #[test]
    fn test_paletted_roundtrip_0_4_8_16_bits() {
        // 0-bit palette: 1 unique value across all 4096 cells.
        let cells_0 = [42i32; SUBCHUNK_CELL_COUNT];
        let p0 = PalettedSubChunk::from_cells(&cells_0);
        assert_eq!(p0.bits_per_block, 0);
        assert_eq!(p0.palette.len(), 1);
        assert_eq!(p0.words.len(), 0);
        let compressed_0 = lz4_flex::block::compress_prepend_size(&p0.serialize());
        let decoded_0 = decode_subchunk_payload(ENCODING_PALETTED, &compressed_0).unwrap();
        assert_eq!(decoded_0.len(), SUBCHUNK_CELL_COUNT);
        assert!(decoded_0.iter().all(|&(idx, v)| v == 42 && (idx as usize) < 4096));

        // 4-bit palette: 12 unique values.
        let mut cells_4 = [0i32; SUBCHUNK_CELL_COUNT];
        for (i, cell) in cells_4.iter_mut().enumerate() {
            *cell = ((i % 12) as i32) * 17 + 1;
        }
        let p4 = PalettedSubChunk::from_cells(&cells_4);
        assert_eq!(p4.bits_per_block, 4);
        assert_eq!(p4.palette.len(), 12);
        assert_eq!(p4.words.len(), 256);
        let compressed_4 = lz4_flex::block::compress_prepend_size(&p4.serialize());
        let raw_4 = lz4_flex::block::decompress_size_prepended(&compressed_4).unwrap();
        assert_eq!(
            PalettedSubChunk::deserialize(&raw_4).unwrap().to_cells().unwrap(),
            cells_4
        );

        // 8-bit palette: 200 unique values.
        let mut cells_8 = [0i32; SUBCHUNK_CELL_COUNT];
        for (i, cell) in cells_8.iter_mut().enumerate() {
            *cell = ((i % 200) as i32) * 31 - 500;
        }
        let p8 = PalettedSubChunk::from_cells(&cells_8);
        assert_eq!(p8.bits_per_block, 8);
        assert_eq!(p8.palette.len(), 200);
        assert_eq!(p8.words.len(), 512);
        let compressed_8 = lz4_flex::block::compress_prepend_size(&p8.serialize());
        let raw_8 = lz4_flex::block::decompress_size_prepended(&compressed_8).unwrap();
        assert_eq!(
            PalettedSubChunk::deserialize(&raw_8).unwrap().to_cells().unwrap(),
            cells_8
        );

        // 16-bit palette: 3000 unique values.
        let mut cells_16 = [0i32; SUBCHUNK_CELL_COUNT];
        for (i, cell) in cells_16.iter_mut().enumerate() {
            *cell = (i % 3000) as i32 + 10_000;
        }
        let p16 = PalettedSubChunk::from_cells(&cells_16);
        assert_eq!(p16.bits_per_block, 16);
        assert_eq!(p16.palette.len(), 3000);
        assert_eq!(p16.words.len(), 1024);
        let compressed_16 = lz4_flex::block::compress_prepend_size(&p16.serialize());
        let raw_16 = lz4_flex::block::decompress_size_prepended(&compressed_16).unwrap();
        assert_eq!(
            PalettedSubChunk::deserialize(&raw_16).unwrap().to_cells().unwrap(),
            cells_16
        );
    }

    #[test]
    fn test_hybrid_encoder_sparse_and_paletted() {
        // Sparse (< 256 deltas).
        let mut sparse_deltas = BTreeMap::new();
        for i in 0..50u16 {
            sparse_deltas.insert(i * 13, (i as i32) * 7 - 10);
        }
        let sparse_pkts = encode_subchunk_packets(test_key(), &sparse_deltas, 1152);
        assert_eq!(sparse_pkts.len(), 1);
        assert_eq!(sparse_pkts[0].encoding_mode, ENCODING_SPARSE);
        assert!(sparse_pkts[0].payload.len() <= 1152);
        let decoded_sparse =
            decode_subchunk_payload(sparse_pkts[0].encoding_mode, &sparse_pkts[0].payload).unwrap();
        let rebuilt_sparse: BTreeMap<u16, i32> = decoded_sparse.into_iter().collect();
        assert_eq!(rebuilt_sparse, sparse_deltas);

        // Paletted (>= 256 deltas, compressible into single MTU packet).
        let mut paletted_deltas = BTreeMap::new();
        for i in 0..600u16 {
            paletted_deltas.insert(i * 5, (i % 4) as i32 + 100);
        }
        let pal_pkts = encode_subchunk_packets(test_key(), &paletted_deltas, 1152);
        assert_eq!(pal_pkts.len(), 1);
        assert_eq!(pal_pkts[0].encoding_mode, ENCODING_PALETTED);
        assert!(pal_pkts[0].payload.len() <= 1152);
        let decoded_pal =
            decode_subchunk_payload(pal_pkts[0].encoding_mode, &pal_pkts[0].payload).unwrap();
        let rebuilt_pal: BTreeMap<u16, i32> = decoded_pal.into_iter().collect();
        assert_eq!(rebuilt_pal, paletted_deltas);
    }

    #[test]
    fn test_hybrid_encoder_worst_case_4096_random_mtu() {
        let mut deltas = BTreeMap::new();
        for idx in 0..SUBCHUNK_CELL_COUNT as u16 {
            deltas.insert(idx, mix_u32((idx as u32) + 1));
        }

        let packets = encode_subchunk_packets(test_key(), &deltas, 1152);
        assert!(
            packets.len() > 1,
            "4096 random cells must split across multiple MTU-bounded packets"
        );

        let mut recovered = BTreeMap::new();
        for pkt in &packets {
            assert!(
                pkt.payload.len() <= 1152,
                "packet payload {} exceeded MTU 1152",
                pkt.payload.len()
            );
            assert_eq!(pkt.encoding_mode, ENCODING_SPARSE);
            let entries = decode_subchunk_payload(pkt.encoding_mode, &pkt.payload).unwrap();
            for (idx, val) in entries {
                assert_eq!(recovered.insert(idx, val), None, "duplicate local_idx {idx}");
            }
        }
        assert_eq!(recovered, deltas);

        // Also stress-test a tight MTU (128 bytes) to verify adaptive batch halving.
        let small_pkts = encode_subchunk_packets(test_key(), &deltas, 128);
        let mut recovered_small = BTreeMap::new();
        for pkt in &small_pkts {
            assert!(pkt.payload.len() <= 128);
            for (idx, val) in decode_subchunk_payload(pkt.encoding_mode, &pkt.payload).unwrap() {
                recovered_small.insert(idx, val);
            }
        }
        assert_eq!(recovered_small, deltas);
    }

    #[test]
    fn test_decode_rejects_oversized_and_malformed_payloads() {
        // Malicious 4-byte LZ4 size prefix claiming > 65536 uncompressed bytes.
        let mut malicious = Vec::new();
        malicious.extend_from_slice(&(100_000u32).to_le_bytes());
        malicious.extend_from_slice(&[0u8; 16]);
        let err = decode_subchunk_payload(ENCODING_SPARSE, &malicious).unwrap_err();
        assert!(err.contains("exceeds"));

        // Unsupported encoding mode.
        let valid = encode_sparse_entries(&[(0, 123)]);
        assert!(decode_subchunk_payload(99, &valid).is_err());

        // Truncated payload.
        assert!(decode_subchunk_payload(ENCODING_SPARSE, &[1, 0]).is_err());
    }
}
