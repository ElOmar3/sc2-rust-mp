//! SC2-NetCore Deterministic Pure-Rust Chunk Codec & MTU-Safe Fragment Assembler
//!
//! Features:
//! - 100% Pure Rust with zero C dependencies (clean compilation to Android ARM64).
//! - Run-Length Encoding (RLE) designed for Survivalcraft 2 chunk layouts (16x16x128 = 32,768 i32 cells).
//! - 95% - 99% compression ratio on typical terrain (vast layers of air, stone, and water).
//! - MTU-safe fragmentation into 1,024-byte payloads (1,042-byte total UDP packets).
//! - Zero heap allocation during decompression into caller's pre-allocated memory.

use crate::net_protocol::PacketChunkFragment;
use std::collections::HashMap;
use std::time::Instant;

/// Exact number of cells in a standard Survivalcraft 2 chunk (16 * 16 * 256).
pub const CHUNK_CELLS_COUNT: usize = 16 * 16 * 256; // 65,536 cells (256 KB raw)

/// Maximum number of cells in a standard Survivalcraft 2.x chunk (16 * 16 * 256).
pub const MAX_CHUNK_CELLS_COUNT: usize = 16 * 16 * 256; // 65,536 cells (256 KB raw)

/// Maximum payload size per UDP chunk fragment.
pub const FRAGMENT_PAYLOAD_SIZE: usize = 1024;

/// Error types for chunk encoding/decoding.
#[derive(Debug, PartialEq, Eq)]
pub enum ChunkCodecError {
    InvalidDataLength,
    BufferTooSmall,
    CorruptedStream,
}

/// Compresses a slice of `i32` cell values using deterministic Run-Length Encoding (RLE).
///
/// Format: Sequence of `(count: u16, value: i32)` (6 bytes per run).
pub fn compress_rle(cells: &[i32]) -> Vec<u8> {
    if cells.is_empty() {
        return Vec::new();
    }

    // Reserve reasonable capacity (typically compressed to < 4 KB)
    let mut output = Vec::with_capacity(cells.len().min(4096));

    let mut current_val = cells[0];
    let mut current_run: u16 = 1;

    for &cell in &cells[1..] {
        if cell == current_val && current_run < u16::MAX {
            current_run += 1;
        } else {
            output.extend_from_slice(&current_run.to_le_bytes());
            output.extend_from_slice(&current_val.to_le_bytes());
            current_val = cell;
            current_run = 1;
        }
    }

    // Emit final run
    output.extend_from_slice(&current_run.to_le_bytes());
    output.extend_from_slice(&current_val.to_le_bytes());

    output
}

/// Decompresses an RLE byte stream directly into a pre-allocated slice of `i32` cell values.
///
/// Returns the number of cells written.
pub fn decompress_rle(compressed: &[u8], out_cells: &mut [i32]) -> Result<usize, ChunkCodecError> {
    if compressed.len() % 6 != 0 {
        return Err(ChunkCodecError::InvalidDataLength);
    }

    let mut cell_index = 0;
    let mut byte_index = 0;

    while byte_index < compressed.len() {
        let count_bytes: [u8; 2] = [compressed[byte_index], compressed[byte_index + 1]];
        let count = u16::from_le_bytes(count_bytes) as usize;

        let val_bytes: [u8; 4] = [
            compressed[byte_index + 2],
            compressed[byte_index + 3],
            compressed[byte_index + 4],
            compressed[byte_index + 5],
        ];
        let val = i32::from_le_bytes(val_bytes);

        if cell_index + count > out_cells.len() {
            return Err(ChunkCodecError::BufferTooSmall);
        }

        out_cells[cell_index..cell_index + count].fill(val);
        cell_index += count;
        byte_index += 6;
    }

    Ok(cell_index)
}

/// Splits a compressed chunk byte buffer into MTU-safe `PacketChunkFragment`s.
pub fn fragment_chunk(
    chunk_x: i32,
    chunk_z: i32,
    compressed: &[u8],
) -> Vec<PacketChunkFragment> {
    if compressed.is_empty() {
        return Vec::new();
    }

    let total_frags = ((compressed.len() + FRAGMENT_PAYLOAD_SIZE - 1) / FRAGMENT_PAYLOAD_SIZE) as u16;
    let mut fragments = Vec::with_capacity(total_frags as usize);

    for frag_index in 0..total_frags {
        let start = frag_index as usize * FRAGMENT_PAYLOAD_SIZE;
        let end = (start + FRAGMENT_PAYLOAD_SIZE).min(compressed.len());
        let slice = &compressed[start..end];

        fragments.push(PacketChunkFragment::new(
            chunk_x,
            chunk_z,
            frag_index,
            total_frags,
            slice,
        ));
    }

    fragments
}

/// State of a chunk currently being assembled from incoming UDP fragments.
struct PendingChunkAssembly {
    total_frags: u16,
    received_count: u16,
    fragments: Vec<Option<Vec<u8>>>,
    last_update: Instant,
}

/// Completed decompressed chunk ready for C# SubsystemTerrain application.
#[derive(Debug, Clone)]
pub struct CompletedChunk {
    pub chunk_x: i32,
    pub chunk_z: i32,
    pub cells: Vec<i32>,
}

/// Tracks and reassembles incoming `PacketChunkFragment`s.
pub struct ChunkAssembler {
    pending: HashMap<(i32, i32), PendingChunkAssembly>,
}

impl ChunkAssembler {
    pub fn new() -> Self {
        Self {
            pending: HashMap::new(),
        }
    }

    /// Feeds an incoming chunk fragment. If this fragment completes the chunk,
    /// decompresses it and returns the `CompletedChunk`.
    pub fn feed_fragment(&mut self, fragment: &PacketChunkFragment) -> Option<CompletedChunk> {
        if !fragment.is_valid() || fragment.total_frags == 0 || fragment.frag_index >= fragment.total_frags {
            return None;
        }

        let key = (fragment.chunk_x, fragment.chunk_z);
        let entry = self.pending.entry(key).or_insert_with(|| {
            PendingChunkAssembly {
                total_frags: fragment.total_frags,
                received_count: 0,
                fragments: vec![None; fragment.total_frags as usize],
                last_update: Instant::now(),
            }
        });

        // Ensure total_frags matches
        if entry.total_frags != fragment.total_frags {
            return None;
        }

        let idx = fragment.frag_index as usize;
        if entry.fragments[idx].is_none() {
            let len = fragment.payload_len as usize;
            entry.fragments[idx] = Some(fragment.data[..len].to_vec());
            entry.received_count += 1;
            entry.last_update = Instant::now();
        }

        // Check if all fragments have arrived
        if entry.received_count == entry.total_frags {
            let assembly = self.pending.remove(&key).unwrap();

            // Reconstruct full compressed buffer
            let total_len: usize = assembly.fragments.iter().filter_map(|f| f.as_ref().map(|v| v.len())).sum();
            let mut compressed = Vec::with_capacity(total_len);
            for frag in assembly.fragments {
                if let Some(bytes) = frag {
                    compressed.extend_from_slice(&bytes);
                }
            }

            // Decompress back to dynamic cells (supports 32,768 and 65,536 height)
            let mut cells = vec![0i32; MAX_CHUNK_CELLS_COUNT];
            if let Ok(written) = decompress_rle(&compressed, &mut cells) {
                if written > 0 {
                    cells.truncate(written);
                    return Some(CompletedChunk {
                        chunk_x: fragment.chunk_x,
                        chunk_z: fragment.chunk_z,
                        cells,
                    });
                }
            }
        }

        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_rle_compression_and_decompression_roundtrip() {
        // Build a simulated chunk of 65,536 cells:
        // - 20,480 cells of stone (1)
        // - 2,560 cells of dirt (2)
        // - 42,496 cells of air (0)
        let mut original = vec![0i32; CHUNK_CELLS_COUNT];
        original[0..20_480].fill(1); // Stone
        original[20_480..23_040].fill(2); // Dirt
        original[23_040..CHUNK_CELLS_COUNT].fill(0); // Air

        let compressed = compress_rle(&original);
        // 3 runs -> exactly 3 * 6 = 18 bytes!
        assert_eq!(compressed.len(), 18);

        // Calculate compression ratio: 18 bytes / 262,144 bytes -> 99.993% savings!
        let ratio = (1.0 - (compressed.len() as f64 / (CHUNK_CELLS_COUNT * 4) as f64)) * 100.0;
        assert!(ratio > 99.0);

        let mut reconstructed = vec![0i32; CHUNK_CELLS_COUNT];
        let written = decompress_rle(&compressed, &mut reconstructed).expect("Decompression failed");
        assert_eq!(written, CHUNK_CELLS_COUNT);
        assert_eq!(reconstructed, original);
    }

    #[test]
    fn test_fragmentation_and_assembly_pipeline() {
        // Construct a noisier chunk to generate multiple fragments
        let mut original = vec![0i32; CHUNK_CELLS_COUNT];
        for i in 0..CHUNK_CELLS_COUNT {
            original[i] = (i / 16) as i32; // Alternating blocks
        }

        let compressed = compress_rle(&original);
        let fragments = fragment_chunk(5, -3, &compressed);
        assert!(!fragments.is_empty());

        let mut assembler = ChunkAssembler::new();
        let mut completed = None;

        for frag in &fragments {
            if let Some(chunk) = assembler.feed_fragment(frag) {
                completed = Some(chunk);
            }
        }

        let chunk = completed.expect("Chunk should be fully assembled");
        assert_eq!(chunk.chunk_x, 5);
        assert_eq!(chunk.chunk_z, -3);
        assert_eq!(chunk.cells.len(), CHUNK_CELLS_COUNT);
        assert_eq!(chunk.cells, original);
    }
}
