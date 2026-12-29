//! SC2-NetCore Integration Tests: Direct LAN Mode, Multi-Client LAN, Android Keyboard Whitespace,
//! Lightweight UDP Broadcast LAN Discovery, and FFI Last-Error Diagnostics.

use bytemuck::Zeroable;
use sc_net_core::ffi_types::{BlockChangeFFI, LanHostEntryFFI, PlayerStateFFI, WorldHandshakeFFI};
use sc_net_core::lan_discovery::{LanBeaconBroadcaster, LanDiscoveryScanner, LanHostMeta};
use sc_net_core::net_worker::{resolve_ipv4_endpoint, NetworkMode, NetworkRuntime};
use sc_net_core::playit_support::{
    decode_playit_smart_code, encode_endpoint_to_smart_code, resolve_or_decode,
    resolve_playit_endpoint,
};
use sc_net_core::{
    sc_rust_connect_playit, sc_rust_get_last_error, sc_rust_init, sc_rust_lan_poll_hosts,
    sc_rust_lan_start_broadcast, sc_rust_lan_start_scan, sc_rust_lan_stop_broadcast,
    sc_rust_lan_stop_scan, sc_rust_shutdown, sc_rust_start_network_endpoint,
};
use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4};
use std::sync::Mutex;
use std::thread;
use std::time::{Duration, Instant};

static TEST_LOCK: Mutex<()> = Mutex::new(());

fn read_last_error() -> String {
    let mut buf = [0u8; 256];
    let written = unsafe { sc_rust_get_last_error(buf.as_mut_ptr(), buf.len()) };
    std::str::from_utf8(&buf[..written])
        .unwrap_or("")
        .to_string()
}

/// Reproduces a real Direct LAN Android/PC client joining from the Main Menu (where C# does NOT
/// call `sc_rust_sync_tick` yet). The client must immediately probe the Host and receive the
/// Host's cached `WorldHandshake` (0x09) + assigned player ID + status=1 without waiting 2-3s.
#[test]
fn test_direct_lan_host_and_client_world_handshake_without_sync_tick() {
    let _guard = TEST_LOCK.lock().unwrap();

    let host = NetworkRuntime::start(NetworkMode::Host, 0, None).expect("LAN Host bind failed");
    let host_port = host.local_port();
    assert_ne!(host_port, 0);

    let handshake = WorldHandshakeFFI::new(4242, 0.5, 1, 0, 15.0, 68.0, -24.0, b"LANSEED");
    assert!(host.set_host_world_info(handshake));
    // Give the Host worker loop a moment to cache the outgoing handshake.
    thread::sleep(Duration::from_millis(30));

    let host_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, host_port));
    let client = NetworkRuntime::start(NetworkMode::Client, 0, Some(host_addr))
        .expect("LAN Client bind failed");

    // Do NOT call client.sync_tick(): simulate Main Menu waiting for 0x09.
    let deadline = Instant::now() + Duration::from_millis(800);
    let mut received: Option<WorldHandshakeFFI> = None;
    while Instant::now() < deadline {
        if let Some(hw) = client.poll_world_info() {
            received = Some(hw);
            break;
        }
        thread::sleep(Duration::from_millis(10));
    }

    let got = received.expect("Direct LAN Client on Main Menu must receive WorldHandshake quickly");
    assert_eq!(got.seed_int, 4242);
    assert_eq!(got.get_seed_string(), "LANSEED");
    assert_eq!(got.host_x, 15.0);
    assert_eq!(got.host_y, 68.0);
    assert_eq!(got.host_z, -24.0);
    assert_eq!(client.assigned_player_id(), 1);
    assert_eq!(
        client.get_stats().2,
        1,
        "Direct LAN Client must report status=1"
    );
}

/// Verifies 2 direct LAN clients connecting to a Host (`remote_addr = None`, `room_code = None`)
/// receive distinct IDs (`1` and `2`), both get `WorldHandshake`, and exchange reliable blocks.
#[test]
fn test_direct_lan_multi_client_distinct_ids_and_block_sync() {
    let _guard = TEST_LOCK.lock().unwrap();

    let host = NetworkRuntime::start(NetworkMode::Host, 0, None).expect("LAN Host bind failed");
    let host_addr = SocketAddr::V4(SocketAddrV4::new(Ipv4Addr::LOCALHOST, host.local_port()));

    let handshake = WorldHandshakeFFI::new(7777, 0.25, 0, 0, 1.0, 65.0, 2.0, b"MULTI");
    assert!(host.set_host_world_info(handshake));
    thread::sleep(Duration::from_millis(25));

    let client1 =
        NetworkRuntime::start(NetworkMode::Client, 0, Some(host_addr)).expect("Client 1 failed");
    let deadline1 = Instant::now() + Duration::from_secs(1);
    while Instant::now() < deadline1 && client1.poll_world_info().is_none() {
        thread::sleep(Duration::from_millis(10));
    }

    let client2 =
        NetworkRuntime::start(NetworkMode::Client, 0, Some(host_addr)).expect("Client 2 failed");
    let deadline2 = Instant::now() + Duration::from_secs(1);
    let mut c2_got_hs = false;
    while Instant::now() < deadline2 {
        if client2.poll_world_info().is_some() {
            c2_got_hs = true;
            break;
        }
        thread::sleep(Duration::from_millis(10));
    }
    assert!(
        c2_got_hs,
        "Second direct LAN client must also receive WorldHandshake"
    );

    // Allow Host's PacketHeartbeat(id) assignment to settle on both clients.
    let id_deadline = Instant::now() + Duration::from_millis(500);
    while Instant::now() < id_deadline && client2.assigned_player_id() == 1 {
        thread::sleep(Duration::from_millis(10));
    }

    assert_eq!(client1.assigned_player_id(), 1);
    assert_eq!(client2.assigned_player_id(), 2);

    // Sync player ticks and verify Host sees 2 distinct peers.
    let mut dummy = [PlayerStateFFI::zeroed(); 4];
    let p1 = PlayerStateFFI {
        player_id: client1.assigned_player_id(),
        pos_x: 10.0,
        pos_y: 65.0,
        pos_z: 10.0,
        ..PlayerStateFFI::zeroed()
    };
    let p2 = PlayerStateFFI {
        player_id: client2.assigned_player_id(),
        pos_x: 20.0,
        pos_y: 65.0,
        pos_z: 20.0,
        ..PlayerStateFFI::zeroed()
    };
    client1.sync_tick(p1, dummy.as_mut_ptr(), dummy.len());
    client2.sync_tick(p2, dummy.as_mut_ptr(), dummy.len());
    thread::sleep(Duration::from_millis(60));

    let mut host_remotes = [PlayerStateFFI::zeroed(); 8];
    let host_seen = host.sync_tick(
        PlayerStateFFI::zeroed(),
        host_remotes.as_mut_ptr(),
        host_remotes.len(),
    );
    assert_eq!(host_seen, 2, "Host must track both direct LAN clients");

    // Client 1 pushes a block mutation -> Host & Client 2 must receive it.
    let block = BlockChangeFFI {
        x: 33,
        y: 66,
        z: -12,
        cell_value: 45,
    };
    assert!(client1.push_block_change(block));
    thread::sleep(Duration::from_millis(60));

    let mut hb = [BlockChangeFFI::zeroed(); 4];
    assert_eq!(host.poll_block_changes(hb.as_mut_ptr(), hb.len()), 1);
    assert_eq!(hb[0], block);

    let mut c2b = [BlockChangeFFI::zeroed(); 4];
    assert_eq!(client2.poll_block_changes(c2b.as_mut_ptr(), c2b.len()), 1);
    assert_eq!(c2b[0], block);
}

/// Validates Android soft-keyboard whitespace/newline quirks around `:`, `.`, and `PLY-` codes.
#[test]
fn test_android_keyboard_whitespace_endpoint_and_playit_parsing() {
    let _guard = TEST_LOCK.lock().unwrap();

    // Spaces around ':' and trailing CRLF from Android keyboards
    assert_eq!(
        resolve_ipv4_endpoint("  192.168.1.50 : 28910 \r\n", 28910).unwrap(),
        SocketAddrV4::new(Ipv4Addr::new(192, 168, 1, 50), 28910)
    );
    assert_eq!(
        resolve_playit_endpoint(" 192.168.1.50: 28910 \n").unwrap(),
        SocketAddrV4::new(Ipv4Addr::new(192, 168, 1, 50), 28910)
    );
    // Spaces auto-inserted after dots in IPv4 on mobile keyboards
    assert_eq!(
        resolve_playit_endpoint("192. 168. 1. 50 : 28910").unwrap(),
        SocketAddrV4::new(Ipv4Addr::new(192, 168, 1, 50), 28910)
    );
    // Spaces/newlines inside Playit Smart Code
    assert_eq!(
        decode_playit_smart_code(" PLY- 93B9 DD14 D431 \r\n").unwrap(),
        SocketAddrV4::new(Ipv4Addr::new(147, 185, 221, 20), 54321)
    );
    assert_eq!(
        encode_endpoint_to_smart_code(" ply- 93b9dd14d431 \n").unwrap(),
        "PLY-93B9DD14D431"
    );
    assert_eq!(
        resolve_or_decode("  PLY- 93B9DD14D431  ").unwrap(),
        SocketAddrV4::new(Ipv4Addr::new(147, 185, 221, 20), 54321)
    );

    // Non-IPv4 hostnames with spaces must still be rejected cleanly
    assert!(resolve_playit_endpoint("bad host:28910").is_err());
    assert!(resolve_playit_endpoint("192.168.1.50:0").is_err());
}

/// Validates lightweight UDP broadcast + ClientProbe -> unicast HostAnnounce LAN discovery
/// both directly via Rust structs and through the C FFI surface.
#[test]
fn test_lan_discovery_beacon_probe_and_poll_ffi() {
    let _guard = TEST_LOCK.lock().unwrap();
    sc_rust_shutdown();

    // 1. Direct Rust unit/integration check on a dedicated ephemeral discovery port
    let discovery_port = 28991;
    let meta = LanHostMeta::new(
        28910,
        3,
        8,
        1,
        "HostAndroid".as_bytes(),
        "SurvivalLAN".as_bytes(),
    );
    let mut host_beacon =
        LanBeaconBroadcaster::start(discovery_port, meta, "127.0.0.1").expect("beacon start");
    let mut scanner =
        LanDiscoveryScanner::start(discovery_port, "127.0.0.1").expect("scanner start");

    let deadline = Instant::now() + Duration::from_secs(2);
    let mut found = Vec::new();
    while Instant::now() < deadline {
        found = scanner.snapshot_hosts(8);
        if !found.is_empty() {
            break;
        }
        thread::sleep(Duration::from_millis(25));
    }

    assert!(
        !found.is_empty(),
        "LAN scanner must discover local LAN host beacon"
    );
    assert_eq!(found[0].port, 28910);
    assert_eq!(found[0].player_count, 3);
    assert_eq!(found[0].max_players, 8);
    assert_eq!(found[0].game_mode, 1);
    assert_eq!(
        std::str::from_utf8(&found[0].host_name[..found[0].host_name_len as usize]).unwrap(),
        "HostAndroid"
    );
    assert_eq!(
        std::str::from_utf8(&found[0].world_name[..found[0].world_name_len as usize]).unwrap(),
        "SurvivalLAN"
    );

    scanner.shutdown();
    host_beacon.shutdown();

    // 2. C FFI LAN discovery surface on standard port 28911
    assert_eq!(sc_rust_init(), 0);
    let host_name = b"POCO_Host";
    let world_name = b"MiIsla";
    let extra = b"127.0.0.1";
    unsafe {
        assert_eq!(
            sc_rust_lan_start_broadcast(
                28910,
                2,
                8,
                0,
                host_name.as_ptr(),
                host_name.len(),
                world_name.as_ptr(),
                world_name.len(),
                extra.as_ptr(),
                extra.len(),
            ),
            0
        );
        assert_eq!(sc_rust_lan_start_scan(extra.as_ptr(), extra.len()), 0);
    }

    let mut poll_buf = [LanHostEntryFFI::zeroed(); 8];
    let ffi_deadline = Instant::now() + Duration::from_secs(2);
    let mut polled = 0usize;
    while Instant::now() < ffi_deadline {
        polled = unsafe { sc_rust_lan_poll_hosts(poll_buf.as_mut_ptr(), poll_buf.len()) };
        if polled > 0 {
            break;
        }
        thread::sleep(Duration::from_millis(25));
    }
    assert!(
        polled >= 1,
        "FFI LAN scanner must discover active LAN broadcaster"
    );
    assert_eq!(poll_buf[0].port, 28910);
    assert_eq!(
        std::str::from_utf8(&poll_buf[0].host_name[..poll_buf[0].host_name_len as usize]).unwrap(),
        "POCO_Host"
    );

    sc_rust_lan_stop_scan();
    sc_rust_lan_stop_broadcast();
    sc_rust_shutdown();
}

/// Verifies `sc_rust_get_last_error` surfaces actionable errors instead of silent `-1` failures,
/// and clears on subsequent successful startup.
#[test]
fn test_ffi_last_error_diagnostics() {
    let _guard = TEST_LOCK.lock().unwrap();
    sc_rust_shutdown();
    assert_eq!(sc_rust_init(), 0);

    let bad_ep = b"192.168.1.50:99999";
    let rc = unsafe { sc_rust_start_network_endpoint(2, 0, bad_ep.as_ptr(), bad_ep.len(), 28910) };
    assert_eq!(rc, -1);
    let err1 = read_last_error();
    assert!(
        err1.contains("Invalid port"),
        "Expected descriptive port error, got '{}'",
        err1
    );

    let bad_playit = b"PLY-ZZZZZZZZZZZZ";
    let rc2 = unsafe { sc_rust_connect_playit(bad_playit.as_ptr(), bad_playit.len()) };
    assert_eq!(rc2, -1);
    let err2 = read_last_error();
    assert!(
        err2.contains("hex"),
        "Expected descriptive hex error, got '{}'",
        err2
    );

    // Valid call clears the last error.
    let good_ep = b"127.0.0.1:28910";
    let rc3 =
        unsafe { sc_rust_start_network_endpoint(2, 0, good_ep.as_ptr(), good_ep.len(), 28910) };
    assert_eq!(rc3, 0);
    assert_eq!(read_last_error(), "");

    sc_rust_shutdown();
}
