//! SC2-NetCore Integration Tests: Playit.gg Tunnel & Smart Code Networking
//!
//! Validates:
//! 1. DNS / IP resolution and 48-bit Smart Code encoding/decoding (`PLY-XXXXXXXXXXXX`).
//! 2. End-to-end real OS UDP loopback networking using `sc_rust_generate_playit_code` (Host)
//!    and `sc_rust_connect_playit` (Client), verifying player state and block synchronization.

use bytemuck::Zeroable;
use sc_net_core::ffi_types::{BlockChangeFFI, PlayerStateFFI};
use sc_net_core::net_worker::{NetworkMode, NetworkRuntime};
use sc_net_core::playit_support::{decode_playit_smart_code, encode_endpoint_to_smart_code};
use sc_net_core::{
    sc_rust_connect_playit, sc_rust_generate_playit_code, sc_rust_poll_block_changes,
    sc_rust_push_block_change, sc_rust_shutdown, sc_rust_sync_tick,
};
use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4};
use std::sync::Mutex;
use std::thread;
use std::time::Duration;

static TEST_LOCK: Mutex<()> = Mutex::new(());

#[test]
fn test_playit_smart_code_encoding_decoding_and_dns() {
    let _guard = TEST_LOCK.lock().unwrap();

    // 1. Direct IP:port conversion matching architectural specification
    // 147.185.221.20:54321 <-> PLY-93B9DD14D431
    let code_spec = encode_endpoint_to_smart_code("147.185.221.20:54321")
        .expect("Direct IP encoding must succeed");
    assert_eq!(code_spec, "PLY-93B9DD14D431");
    assert_eq!(code_spec.len(), 16);

    let decoded_spec =
        decode_playit_smart_code(&code_spec).expect("Smart code decoding must succeed");
    assert_eq!(
        decoded_spec,
        SocketAddrV4::new(Ipv4Addr::new(147, 185, 221, 20), 54321)
    );

    // 2. Localhost DNS resolution with port
    let local_code = encode_endpoint_to_smart_code("localhost:28915")
        .expect("Localhost endpoint encoding must succeed");
    assert_eq!(local_code, "PLY-7F00000170F3");

    let decoded_local =
        decode_playit_smart_code(&local_code).expect("Localhost code decoding must succeed");
    assert_eq!(
        decoded_local,
        SocketAddrV4::new(Ipv4Addr::new(127, 0, 0, 1), 28915)
    );

    // 3. Case insensitivity and 12-char hex fallback
    let lower_decoded =
        decode_playit_smart_code("ply-93b9dd14d431").expect("Lowercase must decode");
    assert_eq!(lower_decoded, decoded_spec);

    let raw_decoded = decode_playit_smart_code("93B9DD14D431").expect("Raw hex must decode");
    assert_eq!(raw_decoded, decoded_spec);
}

#[test]
fn test_playit_udp_real_connection_with_smart_code() {
    let _guard = TEST_LOCK.lock().unwrap();
    sc_rust_shutdown();

    // =========================================================================
    // PART A: Host initialized via `sc_rust_generate_playit_code`
    // Client connects using the decoded Smart Code.
    // =========================================================================
    let host_endpoint = b"127.0.0.1:28910";
    let mut code_buf = [0u8; 32];
    let written = unsafe {
        sc_rust_generate_playit_code(
            host_endpoint.as_ptr(),
            host_endpoint.len(),
            code_buf.as_mut_ptr(),
            code_buf.len(),
        )
    };
    assert_eq!(written, 16, "Host must write exactly 16 bytes for Smart Code");
    let smart_code_str = std::str::from_utf8(&code_buf[..written]).unwrap();
    assert_eq!(smart_code_str, "PLY-7F00000170EE");

    // Client runtime binds ephemeral port (0) and targets Host address decoded from Smart Code
    let target_addr = decode_playit_smart_code(smart_code_str).unwrap();
    let client = NetworkRuntime::start(NetworkMode::Client, 0, Some(SocketAddr::V4(target_addr)))
        .expect("Client UDP runtime start failed");

    thread::sleep(Duration::from_millis(25));

    // Client sends player state to Host
    let client_player = PlayerStateFFI {
        player_id: 17,
        action_flags: 0x01,
        held_item_id: 0,
        pos_x: 250.0,
        pos_y: 70.0,
        pos_z: 350.0,
        yaw: 1.5,
        pitch: -0.3,
    };
    let mut dummy_remotes = [PlayerStateFFI::zeroed(); 4];
    client.sync_tick(
        client_player,
        dummy_remotes.as_mut_ptr(),
        dummy_remotes.len(),
    );

    // Client pushes a block mutation
    let block = BlockChangeFFI {
        x: 10,
        y: 65,
        z: -20,
        cell_value: 55,
    };
    assert!(client.push_block_change(block));

    // Allow UDP packet to transit OS loopback
    thread::sleep(Duration::from_millis(40));

    // Host ticks via FFI and polls remotes and block changes
    let host_player = PlayerStateFFI::zeroed();
    let mut host_remotes = [PlayerStateFFI::zeroed(); 8];
    let count = unsafe {
        sc_rust_sync_tick(
            &host_player,
            host_remotes.as_mut_ptr(),
            host_remotes.len(),
        )
    };
    assert_eq!(count, 1, "Host must receive 1 remote client");
    assert_eq!(host_remotes[0].player_id, 17);
    assert!(
        (host_remotes[0].pos_x - 250.0).abs() < 1e-3,
        "Host received pos_x expected 250.0, got {}",
        host_remotes[0].pos_x
    );

    let mut polled_blocks = [BlockChangeFFI::zeroed(); 8];
    let blocks_count = unsafe {
        sc_rust_poll_block_changes(polled_blocks.as_mut_ptr(), polled_blocks.len())
    };
    assert_eq!(blocks_count, 1, "Host must receive 1 block mutation");
    assert_eq!(polled_blocks[0].cell_value, 55);
    assert_eq!(polled_blocks[0].x, 10);
    assert_eq!(polled_blocks[0].y, 65);
    assert_eq!(polled_blocks[0].z, -20);

    drop(client);
    sc_rust_shutdown();
    thread::sleep(Duration::from_millis(25));

    // =========================================================================
    // PART B: Client initialized via `sc_rust_connect_playit`
    // Connecting to an independent Host runtime using the Smart Code.
    // =========================================================================
    let host_runtime = NetworkRuntime::start(NetworkMode::Host, 28910, None)
        .expect("Host UDP socket bind failed");

    let client_code = b"PLY-7F00000170EE";
    let connect_res = unsafe { sc_rust_connect_playit(client_code.as_ptr(), client_code.len()) };
    assert_eq!(
        connect_res, 0,
        "sc_rust_connect_playit must return SC_NET_OK (0)"
    );

    thread::sleep(Duration::from_millis(25));

    // Client ticks via FFI
    let client_state = PlayerStateFFI {
        player_id: 33,
        action_flags: 0,
        held_item_id: 0,
        pos_x: 50.0,
        pos_y: 64.0,
        pos_z: 75.0,
        yaw: 0.0,
        pitch: 0.0,
    };
    unsafe {
        sc_rust_sync_tick(
            &client_state,
            dummy_remotes.as_mut_ptr(),
            dummy_remotes.len(),
        );
    }

    let client_block = BlockChangeFFI {
        x: 5,
        y: 64,
        z: 5,
        cell_value: 99,
    };
    let push_res = unsafe { sc_rust_push_block_change(&client_block) };
    assert_eq!(push_res, 0);

    thread::sleep(Duration::from_millis(40));

    // Host receives client state and block mutation
    let host_state = PlayerStateFFI::zeroed();
    let mut host_remotes_b = [PlayerStateFFI::zeroed(); 8];
    let host_rcv = host_runtime.sync_tick(
        host_state,
        host_remotes_b.as_mut_ptr(),
        host_remotes_b.len(),
    );
    assert_eq!(host_rcv, 1, "Host must receive client 33");
    assert_eq!(host_remotes_b[0].player_id, 33);

    let mut host_blocks_b = [BlockChangeFFI::zeroed(); 8];
    let b_count = host_runtime.poll_block_changes(
        host_blocks_b.as_mut_ptr(),
        host_blocks_b.len(),
    );
    assert_eq!(b_count, 1, "Host must receive block change 99");
    assert_eq!(host_blocks_b[0].cell_value, 99);

    drop(host_runtime);
    sc_rust_shutdown();
}
