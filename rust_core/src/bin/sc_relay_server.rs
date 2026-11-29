//! SC2-NetCore Dedicated Matchmaker & Anti-CGNAT Relay Server
//!
//! Ultralight standalone binary ready to deploy 24/7 on any Linux VPS or local machine.
//! Bind address can be configured via `SC2_RELAY_BIND` (default: `0.0.0.0:28900`) or CLI arg 1.

use sc_net_core::relay_hub::{parse_relay_bind_addr, RelayHub};
use std::env;
use std::io;
use std::thread;
use std::time::{Duration, Instant};

const DEFAULT_BIND_SPEC: &str = "0.0.0.0:28900";
const STATUS_HEARTBEAT_INTERVAL: Duration = Duration::from_secs(300);

fn main() -> io::Result<()> {
    let args: Vec<String> = env::args().collect();
    let bind_spec = env::var("SC2_RELAY_BIND")
        .ok()
        .filter(|s| !s.trim().is_empty())
        .or_else(|| args.get(1).cloned().filter(|s| !s.trim().is_empty()))
        .unwrap_or_else(|| DEFAULT_BIND_SPEC.to_string());

    let bind_addr = parse_relay_bind_addr(&bind_spec)
        .map_err(|msg| io::Error::new(io::ErrorKind::InvalidInput, msg))?;

    println!("============================================================");
    println!("  SC2-NetCore — Dedicated Matchmaker & Anti-CGNAT Relay Hub ");
    println!("============================================================");
    println!("  Listening on UDP: {}", bind_addr);
    println!("  Routing: Lock-free O(1) peer-to-room lookup & anti-hijack sessions.");
    println!("  Protocols: Full SC2-NetCore wire suite (0x01-0x12).");
    println!("  Press Ctrl+C to terminate server.");
    println!("============================================================");

    let hub = RelayHub::start_with_bind(bind_addr)?;
    let mut last_logged_count: usize = 0;
    let mut last_status_log = Instant::now();

    loop {
        thread::sleep(Duration::from_secs(10));
        let count = hub.get_active_room_count();
        if count != last_logged_count
            || (count > 0 && last_status_log.elapsed() >= STATUS_HEARTBEAT_INTERVAL)
        {
            println!("  [Status] Active game rooms registered: {}", count);
            last_logged_count = count;
            last_status_log = Instant::now();
        }
    }
}
