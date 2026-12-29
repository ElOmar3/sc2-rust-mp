//! SC2-NetCore Playit.gg Tunnel Support & Smart Code Codec
//!
//! Provides zero-dependency native resolution for playit.gg tunnels:
//! - DNS and IPv4 resolution (`std::net::ToSocketAddrs`).
//! - 48-bit lossless Smart Code codec (`PLY-XXXXXXXXXXXX`).
//!   An IPv4 address (4 bytes) + UDP port (2 bytes) = 6 bytes (48 bits).
//!   Encoded in Base16 uppercase with a `PLY-` prefix (16 characters total).
//!   Example: `147.185.221.20:54321` -> `PLY-93B9DD14D431`.
//! - Flexible input decoding accepting Smart Codes, raw IPs, and DNS domains (*.ply.gg).

use std::fmt;
use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4, ToSocketAddrs};

/// Standard Survivalcraft 2 multiplayer UDP port forwarded by playit.gg.
pub const DEFAULT_PLAYIT_LOCAL_PORT: u16 = 28910;

/// Length of the canonical Smart Code string (e.g., "PLY-93B9DD14D431").
pub const SMART_CODE_LEN: usize = 16;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PlayitError {
    InvalidFormat,
    InvalidHex,
    InvalidLength,
    ResolutionFailed,
    NoIpv4Found,
    BufferTooSmall,
}

impl fmt::Display for PlayitError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            PlayitError::InvalidFormat => write!(f, "Invalid playit endpoint or code format"),
            PlayitError::InvalidHex => write!(f, "Invalid hex character in smart code"),
            PlayitError::InvalidLength => {
                write!(f, "Invalid smart code length (expected 16 chars like PLY-XXXXXXXXXXXX)")
            }
            PlayitError::ResolutionFailed => write!(f, "DNS or IP resolution failed"),
            PlayitError::NoIpv4Found => write!(f, "No IPv4 address resolved from endpoint"),
            PlayitError::BufferTooSmall => write!(f, "Output buffer is too small for smart code"),
        }
    }
}

impl std::error::Error for PlayitError {}

/// Resolves an endpoint string (e.g., "147.185.221.20:54321", "example.at.ply.gg:54321", or "localhost:28915")
/// to a valid `SocketAddrV4`. If no port is specified, defaults to `DEFAULT_PLAYIT_LOCAL_PORT` (28910).
/// Tolerates stray whitespace around `:` or `.` commonly inserted by mobile soft keyboards.
pub fn resolve_playit_endpoint(endpoint_str: &str) -> Result<SocketAddrV4, PlayitError> {
    let trimmed = endpoint_str.trim();
    if trimmed.is_empty() {
        return Err(PlayitError::InvalidFormat);
    }

    let (raw_host, port): (&str, u16) = match trimmed.rfind(':') {
        Some(idx) => {
            let h = trimmed[..idx].trim();
            let p_str = trimmed[idx + 1..].trim();
            let p: u16 = p_str.parse().map_err(|_| PlayitError::InvalidFormat)?;
            if p == 0 {
                return Err(PlayitError::InvalidFormat);
            }
            (h, p)
        }
        None => (trimmed, DEFAULT_PLAYIT_LOCAL_PORT),
    };

    // Android soft keyboards (Gboard/Samsung) often auto-insert spaces after dots in IPv4s
    // (e.g. "192. 168. 1. 5"). Compact whitespace only when the host looks like an IPv4 address.
    let compact_host: String = if raw_host
        .chars()
        .all(|c| c.is_ascii_digit() || c == '.' || c.is_whitespace())
    {
        raw_host.chars().filter(|c| !c.is_whitespace()).collect()
    } else {
        raw_host.to_string()
    };
    if compact_host.is_empty()
        || compact_host
            .chars()
            .any(|c| c.is_whitespace() || c.is_control())
    {
        return Err(PlayitError::InvalidFormat);
    }

    if let Ok(ip) = compact_host.parse::<Ipv4Addr>() {
        return Ok(SocketAddrV4::new(ip, port));
    }

    let iter = (compact_host.as_str(), port)
        .to_socket_addrs()
        .map_err(|_| PlayitError::ResolutionFailed)?;

    for addr in iter {
        if let SocketAddr::V4(v4) = addr {
            return Ok(v4);
        }
    }

    Err(PlayitError::NoIpv4Found)
}

/// Encodes a `SocketAddrV4` (4-byte IPv4 + 2-byte big-endian port) into a 16-character Smart Code.
/// Example: `147.185.221.20:54321` -> `PLY-93B9DD14D431`.
pub fn encode_socket_addr_to_smart_code(addr: &SocketAddrV4) -> String {
    let oct = addr.ip().octets();
    let port_bytes = addr.port().to_be_bytes();
    format!(
        "PLY-{:02X}{:02X}{:02X}{:02X}{:02X}{:02X}",
        oct[0], oct[1], oct[2], oct[3], port_bytes[0], port_bytes[1]
    )
}

/// Decodes a Smart Code into a `SocketAddrV4`.
/// Supports:
/// - Canonical 16-character format: `PLY-93B9DD14D431` (case-insensitive prefix `PLY-` or `ply-`).
/// - Raw 12-character hex format: `93B9DD14D431`.
///
/// Strips stray whitespace/newlines that mobile keyboards or clipboard paste may inject.
pub fn decode_playit_smart_code(code: &str) -> Result<SocketAddrV4, PlayitError> {
    let compact: String = code
        .chars()
        .filter(|c| !c.is_whitespace() && !c.is_control())
        .collect();
    let trimmed = compact.as_str();

    let hex_part = if trimmed.len() == SMART_CODE_LEN {
        if !trimmed[..4].eq_ignore_ascii_case("ply-") {
            return Err(PlayitError::InvalidFormat);
        }
        &trimmed[4..]
    } else if trimmed.len() == 12 {
        trimmed
    } else {
        return Err(PlayitError::InvalidLength);
    };

    let mut bytes = [0u8; 6];
    let hex_bytes = hex_part.as_bytes();
    for i in 0..6 {
        let high = decode_hex_nibble(hex_bytes[i * 2])?;
        let low = decode_hex_nibble(hex_bytes[i * 2 + 1])?;
        bytes[i] = (high << 4) | low;
    }

    let ip = Ipv4Addr::new(bytes[0], bytes[1], bytes[2], bytes[3]);
    let port = u16::from_be_bytes([bytes[4], bytes[5]]);
    Ok(SocketAddrV4::new(ip, port))
}

#[inline(always)]
fn decode_hex_nibble(byte: u8) -> Result<u8, PlayitError> {
    match byte {
        b'0'..=b'9' => Ok(byte - b'0'),
        b'a'..=b'f' => Ok(byte - b'a' + 10),
        b'A'..=b'F' => Ok(byte - b'A' + 10),
        _ => Err(PlayitError::InvalidHex),
    }
}

/// Resolves a domain/IP or validates an existing smart code, and returns the canonical Smart Code.
pub fn encode_endpoint_to_smart_code(endpoint_str: &str) -> Result<String, PlayitError> {
    let compact: String = endpoint_str
        .chars()
        .filter(|c| !c.is_whitespace() && !c.is_control())
        .collect();
    let trimmed = compact.as_str();
    if trimmed.is_empty() {
        return Err(PlayitError::InvalidFormat);
    }

    // If it is already a smart code, decode then re-encode in canonical uppercase format
    if (trimmed.len() == SMART_CODE_LEN && trimmed[..4].eq_ignore_ascii_case("ply-"))
        || (trimmed.len() == 12 && trimmed.chars().all(|c| c.is_ascii_hexdigit()))
    {
        let addr = decode_playit_smart_code(trimmed)?;
        return Ok(encode_socket_addr_to_smart_code(&addr));
    }

    let addr = resolve_playit_endpoint(endpoint_str)?;
    Ok(encode_socket_addr_to_smart_code(&addr))
}

/// Universal resolver: accepts either a Smart Code (`PLY-XXXXXXXXXXXX`), an IP:port, or a DNS domain:port.
pub fn resolve_or_decode(input: &str) -> Result<SocketAddrV4, PlayitError> {
    let compact: String = input
        .chars()
        .filter(|c| !c.is_whitespace() && !c.is_control())
        .collect();
    let trimmed = compact.as_str();
    if (trimmed.len() == SMART_CODE_LEN && trimmed[..4].eq_ignore_ascii_case("ply-"))
        || (trimmed.len() == 12 && trimmed.chars().all(|c| c.is_ascii_hexdigit()))
    {
        decode_playit_smart_code(trimmed)
    } else {
        resolve_playit_endpoint(input)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_playit_smart_code_canonical_example() {
        // Test example from architecture specifications:
        // 147.185.221.20:54321 <-> PLY-93B9DD14D431
        let ip = Ipv4Addr::new(147, 185, 221, 20);
        let port = 54321;
        let addr = SocketAddrV4::new(ip, port);

        let code = encode_socket_addr_to_smart_code(&addr);
        assert_eq!(code, "PLY-93B9DD14D431");
        assert_eq!(code.len(), 16);

        let decoded = decode_playit_smart_code(&code).expect("Decoding must succeed");
        assert_eq!(decoded, addr);
        assert_eq!(decoded.ip(), &ip);
        assert_eq!(decoded.port(), port);
    }

    #[test]
    fn test_smart_code_case_insensitivity_and_raw_hex() {
        let expected_addr = SocketAddrV4::new(Ipv4Addr::new(147, 185, 221, 20), 54321);

        // Lowercase prefix and hex
        let decoded_lower =
            decode_playit_smart_code("ply-93b9dd14d431").expect("Lowercase must decode");
        assert_eq!(decoded_lower, expected_addr);

        // Mixed case
        let decoded_mixed =
            decode_playit_smart_code("PLY-93b9DD14d431").expect("Mixed case must decode");
        assert_eq!(decoded_mixed, expected_addr);

        // Raw 12 hex chars without prefix
        let decoded_raw =
            decode_playit_smart_code("93B9DD14D431").expect("Raw 12 hex chars must decode");
        assert_eq!(decoded_raw, expected_addr);
    }

    #[test]
    fn test_boundary_addresses() {
        // 0.0.0.0:0
        let zero_addr = SocketAddrV4::new(Ipv4Addr::new(0, 0, 0, 0), 0);
        let zero_code = encode_socket_addr_to_smart_code(&zero_addr);
        assert_eq!(zero_code, "PLY-000000000000");
        assert_eq!(
            decode_playit_smart_code(&zero_code).unwrap(),
            zero_addr
        );

        // 255.255.255.255:65535
        let max_addr = SocketAddrV4::new(Ipv4Addr::new(255, 255, 255, 255), 65535);
        let max_code = encode_socket_addr_to_smart_code(&max_addr);
        assert_eq!(max_code, "PLY-FFFFFFFFFFFF");
        assert_eq!(
            decode_playit_smart_code(&max_code).unwrap(),
            max_addr
        );
    }

    #[test]
    fn test_resolve_direct_ip_and_localhost() {
        let addr = resolve_playit_endpoint("127.0.0.1:28910").expect("Direct IP resolution");
        assert_eq!(addr, SocketAddrV4::new(Ipv4Addr::new(127, 0, 0, 1), 28910));

        // Localhost domain resolution with port
        let local = resolve_playit_endpoint("localhost:28915").expect("Localhost resolution");
        assert_eq!(local.ip(), &Ipv4Addr::new(127, 0, 0, 1));
        assert_eq!(local.port(), 28915);
    }

    #[test]
    fn test_encode_endpoint_to_smart_code() {
        let code = encode_endpoint_to_smart_code("147.185.221.20:54321")
            .expect("Endpoint to smart code");
        assert_eq!(code, "PLY-93B9DD14D431");

        // Pass existing code -> normalized canonical code
        let normalized = encode_endpoint_to_smart_code("ply-93b9dd14d431").unwrap();
        assert_eq!(normalized, "PLY-93B9DD14D431");
    }

    #[test]
    fn test_universal_resolve_or_decode() {
        // Smart code input
        let addr1 = resolve_or_decode("PLY-93B9DD14D431").expect("Must decode code");
        assert_eq!(
            addr1,
            SocketAddrV4::new(Ipv4Addr::new(147, 185, 221, 20), 54321)
        );

        // Direct IP:port input
        let addr2 = resolve_or_decode("127.0.0.1:28910").expect("Must resolve IP");
        assert_eq!(
            addr2,
            SocketAddrV4::new(Ipv4Addr::new(127, 0, 0, 1), 28910)
        );
    }

    #[test]
    fn test_invalid_smart_code_errors() {
        assert_eq!(
            decode_playit_smart_code("PLY-93B9ZZ14D431"),
            Err(PlayitError::InvalidHex)
        );
        assert_eq!(
            decode_playit_smart_code("PLY-123"),
            Err(PlayitError::InvalidLength)
        );
        assert_eq!(
            decode_playit_smart_code("WRG-93B9DD14D431"),
            Err(PlayitError::InvalidFormat)
        );
    }
}
