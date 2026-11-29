use bytemuck::Zeroable;
use sc_net_core::ffi_types::{BlockChangeFFI, PlayerStateFFI};
use sc_net_core::net_worker::{NetworkMode, NetworkRuntime};
use sc_net_core::{
    sc_rust_init, sc_rust_poll_block_changes, sc_rust_push_block_change, sc_rust_shutdown,
    sc_rust_start_network, sc_rust_sync_tick,
};
use std::net::SocketAddr;
use std::sync::Mutex;
use std::thread;
use std::time::Duration;

/// Serializes tests to avoid port collisions and process-global static state mutation.
static TEST_LOCK: Mutex<()> = Mutex::new(());

#[test]
fn test_udp_real_os_loopback_host_and_client() {
    let _guard = TEST_LOCK.lock().unwrap();

    let host_addr: SocketAddr = "127.0.0.1:28910".parse().unwrap();
    let client_addr: SocketAddr = "127.0.0.1:28911".parse().unwrap();

    // 1. Launch Host on port 28910 targeting client 28911
    let host = NetworkRuntime::start(NetworkMode::Host, 28910, Some(client_addr))
        .expect("Host UDP socket bind failed");

    // 2. Launch Client on port 28911 targeting host 28910
    let client = NetworkRuntime::start(NetworkMode::Client, 28911, Some(host_addr))
        .expect("Client UDP socket bind failed");

    // Give OS sockets a moment to bind
    thread::sleep(Duration::from_millis(15));

    // 3. Client sends player states over UDP
    let client_player_p1 = PlayerStateFFI {
        player_id: 42,
        action_flags: 0x01,
        held_item_id: 0,
        pos_x: 100.0,
        pos_y: 65.0,
        pos_z: 200.0,
        yaw: 1.0,
        pitch: 0.2,
    };

    let mut dummy_remotes = [PlayerStateFFI::zeroed(); 4];

    // Client ticks and sends state over UDP
    client.sync_tick(
        client_player_p1,
        dummy_remotes.as_mut_ptr(),
        dummy_remotes.len(),
    );

    // Wait for UDP packet to travel through OS loopback stack
    thread::sleep(Duration::from_millis(30));

    // Host ticks and reads remote players
    let mut host_remotes = [PlayerStateFFI::zeroed(); 8];
    let host_local = PlayerStateFFI {
        player_id: 1,
        action_flags: 0,
        held_item_id: 0,
        pos_x: 0.0,
        pos_y: 64.0,
        pos_z: 0.0,
        yaw: 0.0,
        pitch: 0.0,
    };

    let remotes_received =
        host.sync_tick(host_local, host_remotes.as_mut_ptr(), host_remotes.len());
    assert_eq!(
        remotes_received, 1,
        "Host should have received exactly 1 remote client"
    );
    assert_eq!(host_remotes[0].player_id, 42);
    assert!(
        (host_remotes[0].pos_x - 100.0).abs() < 1e-4,
        "Host received pos_x expected 100.0, got {}",
        host_remotes[0].pos_x
    );

    // 4. Test Entity Interpolation: Client moves to new target position
    let client_player_p2 = PlayerStateFFI {
        player_id: 42,
        action_flags: 0x01,
        held_item_id: 0,
        pos_x: 120.0, // moved +20m along X
        pos_y: 66.0,
        pos_z: 200.0,
        yaw: 1.2,
        pitch: 0.2,
    };

    client.sync_tick(
        client_player_p2,
        dummy_remotes.as_mut_ptr(),
        dummy_remotes.len(),
    );
    thread::sleep(Duration::from_millis(30));

    // Host samples during interpolation window
    let count2 = host.sync_tick(host_local, host_remotes.as_mut_ptr(), host_remotes.len());
    assert_eq!(count2, 1);
    assert_eq!(host_remotes[0].player_id, 42);
    // Interpolated pos_x should be transitioning between 100.0 and 120.0
    assert!(
        host_remotes[0].pos_x >= 100.0 && host_remotes[0].pos_x <= 120.0,
        "Interpolated pos_x should be in [100.0, 120.0], got {}",
        host_remotes[0].pos_x
    );

    // 5. Test Bidirectional Block Mutations
    // Host -> Client block change
    let block_from_host = BlockChangeFFI {
        x: 15,
        y: 68,
        z: -42,
        cell_value: 99,
    };
    assert!(host.push_block_change(block_from_host));

    // Client -> Host block change
    let block_from_client = BlockChangeFFI {
        x: -100,
        y: 55,
        z: 300,
        cell_value: 204,
    };
    assert!(client.push_block_change(block_from_client));

    // Wait for UDP transmission
    thread::sleep(Duration::from_millis(30));

    // Poll at client
    let mut client_blocks = [BlockChangeFFI::zeroed(); 4];
    let polled_at_client =
        client.poll_block_changes(client_blocks.as_mut_ptr(), client_blocks.len());
    assert_eq!(
        polled_at_client, 1,
        "Client must poll exactly 1 block from Host"
    );
    assert_eq!(client_blocks[0].x, 15);
    assert_eq!(client_blocks[0].y, 68);
    assert_eq!(client_blocks[0].z, -42);
    assert_eq!(client_blocks[0].cell_value, 99);

    // Poll at host
    let mut host_blocks = [BlockChangeFFI::zeroed(); 4];
    let polled_at_host = host.poll_block_changes(host_blocks.as_mut_ptr(), host_blocks.len());
    assert_eq!(polled_at_host, 1, "Host must poll exactly 1 block from Client");
    assert_eq!(host_blocks[0].x, -100);
    assert_eq!(host_blocks[0].y, 55);
    assert_eq!(host_blocks[0].z, 300);
    assert_eq!(host_blocks[0].cell_value, 204);
}

#[test]
fn test_udp_ffi_start_network_and_blocks_contract() {
    let _guard = TEST_LOCK.lock().unwrap();

    assert_eq!(sc_rust_init(), 0);

    // Start network in Client mode on port 28912 targeting 127.0.0.1:28913
    // 127.0.0.1 in big-endian u32 is 0x7F000001
    let res = sc_rust_start_network(2, 28912, 0x7F000001, 28913);
    assert_eq!(res, 0, "sc_rust_start_network must return 0 on success");

    // Test FFI sync_tick under network mode
    let local = PlayerStateFFI {
        player_id: 10,
        action_flags: 0,
        held_item_id: 0,
        pos_x: 50.0,
        pos_y: 65.0,
        pos_z: 50.0,
        yaw: 0.0,
        pitch: 0.0,
    };
    let mut remote_buf = [PlayerStateFFI::zeroed(); 4];
    unsafe {
        let count = sc_rust_sync_tick(&local, remote_buf.as_mut_ptr(), remote_buf.len());
        // No remotes have connected yet, so count is 0
        assert_eq!(count, 0);
    }

    // Push block change through FFI
    let block = BlockChangeFFI {
        x: 1,
        y: 2,
        z: 3,
        cell_value: 4,
    };
    unsafe {
        let push_res = sc_rust_push_block_change(&block);
        assert_eq!(push_res, 0);

        // Poll when empty should return 0 without errors
        let mut out = [BlockChangeFFI::zeroed(); 2];
        let polled = sc_rust_poll_block_changes(out.as_mut_ptr(), out.len());
        assert_eq!(polled, 0);

        // Null checks
        assert_eq!(sc_rust_push_block_change(std::ptr::null()), -1);
        assert_eq!(sc_rust_poll_block_changes(std::ptr::null_mut(), 10), 0);
        assert_eq!(sc_rust_poll_block_changes(out.as_mut_ptr(), 0), 0);
    }

    sc_rust_shutdown();
}
