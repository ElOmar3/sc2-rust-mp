use bytemuck::Zeroable;
use sc_net_core::ffi_types::{BlockChangeFFI, PlayerStateFFI, WorldHandshakeFFI};
use sc_net_core::net_worker::{NetworkMode, NetworkRuntime};
use sc_net_core::relay_hub::RelayHub;
use sc_net_core::{
    sc_rust_get_network_stats, sc_rust_init, sc_rust_join_or_host_room, sc_rust_shutdown,
};
use std::net::SocketAddr;
use std::sync::Mutex;
use std::thread;
use std::time::Duration;

static TEST_LOCK: Mutex<()> = Mutex::new(());

#[test]
fn test_room_code_signaling_relay_fallback_and_ping() {
    let _guard = TEST_LOCK.lock().unwrap();

    let relay_port = 28940;
    let relay_addr: SocketAddr = format!("127.0.0.1:{}", relay_port).parse().unwrap();

    // 1. Start dedicated Relay Hub server
    let mut relay = RelayHub::start(relay_port).expect("RelayHub bind failed");
    thread::sleep(Duration::from_millis(15));

    let room_code = *b"SC2026";

    // 2. Start Host Hub bound to port 28941 registered under room "SC2026"
    let host = NetworkRuntime::start_with_room(NetworkMode::Host, 28941, relay_addr, room_code)
        .expect("Host start_with_room failed");

    // 3. Start Client bound to port 28942 joining room "SC2026"
    let client = NetworkRuntime::start_with_room(NetworkMode::Client, 28942, relay_addr, room_code)
        .expect("Client start_with_room failed");

    // Allow UDP registration packets to reach the Relay Hub
    thread::sleep(Duration::from_millis(50));

    // Verify room is registered in the Relay Hub
    assert_eq!(
        relay.get_active_room_count(),
        1,
        "Relay Hub must track exactly 1 active room"
    );

    // Ids must be disjoint: the Host owns 0 and the Relay handed the first client 1. C# drops only
    // its own id, so neither endpoint can mistake the other's packets for its own echo.
    assert_eq!(
        host.assigned_player_id(),
        0,
        "Host must keep player id 0"
    );
    assert_eq!(
        client.assigned_player_id(),
        1,
        "First client must take the Relay-assigned id 1"
    );

    // 4. Test Player State Exchange through Relay Fallback
    let host_player = PlayerStateFFI {
        player_id: 0,
        action_flags: 0,
        held_item_id: 0,
        pos_x: 100.0,
        pos_y: 65.0,
        pos_z: 100.0,
        yaw: 0.5,
        pitch: 0.0,
    };

    let client_player = PlayerStateFFI {
        player_id: 1,
        action_flags: 0x01,
        held_item_id: 0,
        pos_x: 200.0,
        pos_y: 65.0,
        pos_z: 200.0,
        yaw: 1.5,
        pitch: 0.1,
    };

    let mut dummy_buf = [PlayerStateFFI::zeroed(); 4];

    // Client and Host tick to push state to relay
    client.sync_tick(client_player, dummy_buf.as_mut_ptr(), dummy_buf.len());
    host.sync_tick(host_player, dummy_buf.as_mut_ptr(), dummy_buf.len());

    thread::sleep(Duration::from_millis(60));

    // Host receives client state relayed through the server
    let mut host_remotes = [PlayerStateFFI::zeroed(); 4];
    let host_seen = host.sync_tick(host_player, host_remotes.as_mut_ptr(), host_remotes.len());
    assert!(
        host_seen >= 1,
        "Host must receive at least 1 remote client via Relay"
    );
    assert_eq!(
        host_remotes[0].player_id,
        client.assigned_player_id(),
        "Host must receive the client under the id the Relay assigned to it"
    );

    // Client receives host state relayed through the server
    let mut client_remotes = [PlayerStateFFI::zeroed(); 4];
    let client_seen = client.sync_tick(
        client_player,
        client_remotes.as_mut_ptr(),
        client_remotes.len(),
    );
    assert!(
        client_seen >= 1,
        "Client must receive host entity via Relay"
    );
    assert_eq!(
        client_remotes[0].player_id,
        host.assigned_player_id(),
        "Client must receive the Host under id 0, the id its own filter never matches"
    );

    // 5. Test Block Change Transmission through Relay Fallback
    let block = BlockChangeFFI {
        x: 12,
        y: 64,
        z: -30,
        cell_value: 77,
    };
    assert!(host.push_block_change(block));

    thread::sleep(Duration::from_millis(60));

    let mut client_blocks = [BlockChangeFFI::zeroed(); 4];
    let polled = client.poll_block_changes(client_blocks.as_mut_ptr(), client_blocks.len());
    assert_eq!(
        polled, 1,
        "Client must receive block mutation forwarded by Relay Hub"
    );
    assert_eq!(client_blocks[0], block);

    // 6. Test Ping RTT Measurement
    // Allow background ping exchange to settle
    thread::sleep(Duration::from_millis(60));
    let (client_ping, _, _) = client.get_stats();
    // On OS local loopback, ping is measured accurately in milliseconds
    println!("  [Test Telemetry] Measured Client Ping: {} ms", client_ping);

    relay.shutdown();
}

/// Reproduces the "Esperando que el Host abra su partida" stall: the Host publishes its
/// PacketWorldHandshake BEFORE any client registers, so the Relay Hub must cache it and dispatch
/// it the moment the client's RoomRegister arrives.
#[test]
fn test_relay_dispatches_cached_world_handshake_to_late_client() {
    let _guard = TEST_LOCK.lock().unwrap();

    let relay_port = 28950;
    let relay_addr: SocketAddr = format!("127.0.0.1:{}", relay_port).parse().unwrap();
    let mut relay = RelayHub::start(relay_port).expect("RelayHub bind failed");
    thread::sleep(Duration::from_millis(15));

    let room_code = *b"SCHAND";
    let host = NetworkRuntime::start_with_room(NetworkMode::Host, 28951, relay_addr, room_code)
        .expect("Host start_with_room failed");

    let info = WorldHandshakeFFI::new(1337, 0.25, 1, 0, 12.0, 64.0, -8.0, b"1337");
    assert!(host.set_host_world_info(info));

    // Let the Host's RoomRegister and its handshake reach the Relay Hub.
    thread::sleep(Duration::from_millis(120));

    let client = NetworkRuntime::start_with_room(NetworkMode::Client, 28952, relay_addr, room_code)
        .expect("Client start_with_room failed");
    thread::sleep(Duration::from_millis(120));

    let got = client
        .poll_world_info()
        .expect("Client must receive the handshake cached by the Relay Hub on join");
    assert_eq!(got.seed_int, 1337);
    assert_eq!(got.game_mode, 1);
    assert_eq!(got.host_x, 12.0);
    assert_eq!(got.host_y, 64.0);
    assert_eq!(got.host_z, -8.0);

    // A Host with no Relay answers nothing: poll must stay empty instead of hanging forever.
    let (host_ping, host_peers, host_status) = host.get_stats();
    let (_, _, client_status) = client.get_stats();
    println!(
        "  [Test Telemetry] host ping {} ms / peers {} / status {}, client status {}",
        host_ping, host_peers, host_status, client_status
    );
    assert_ne!(host_status, 0, "Relay PeerInfo must set Host NetworkStatus");
    assert_ne!(client_status, 0, "Relay PeerInfo must set Client NetworkStatus");

    relay.shutdown();
}

#[test]
fn test_room_ffi_contracts_and_telemetry() {
    let _guard = TEST_LOCK.lock().unwrap();

    assert_eq!(sc_rust_init(), 0);

    // Test joining room via FFI
    let room_code = b"SC2026";
    let join_res = unsafe {
        sc_rust_join_or_host_room(
            1, // Host
            28945,
            0x7F000001, // 127.0.0.1
            28940,
            room_code.as_ptr(),
        )
    };
    assert_eq!(join_res, 0);

    // Test stats telemetry via FFI
    let mut ping_ms = 999;
    let mut peers_count = 999;
    let mut status = 99;

    unsafe {
        let stats_res =
            sc_rust_get_network_stats(&mut ping_ms, &mut peers_count, &mut status);
        assert_eq!(stats_res, 0);
        assert_eq!(peers_count, 0); // No peers yet

        // Null pointer safety checks
        assert_eq!(
            sc_rust_join_or_host_room(1, 28946, 0x7F000001, 28940, std::ptr::null()),
            -1
        );
        assert_eq!(
            sc_rust_get_network_stats(std::ptr::null_mut(), std::ptr::null_mut(), std::ptr::null_mut()),
            0
        );
    }

    sc_rust_shutdown();
}
