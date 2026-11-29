use bytemuck::Zeroable;
use sc_net_core::chunk_codec::CHUNK_CELLS_COUNT;
use sc_net_core::ffi_types::{BlockChangeFFI, PlayerStateFFI};
use sc_net_core::net_worker::{NetworkMode, NetworkRuntime};
use sc_net_core::{
    sc_rust_compress_and_queue_chunk, sc_rust_init, sc_rust_poll_decompressed_chunk,
    sc_rust_shutdown, sc_rust_start_network,
};
use std::net::SocketAddr;
use std::sync::Mutex;
use std::thread;
use std::time::Duration;

static TEST_LOCK: Mutex<()> = Mutex::new(());

#[test]
fn test_multi_client_hub_broadcast_and_reliable_blocks() {
    let _guard = TEST_LOCK.lock().unwrap();

    let host_addr: SocketAddr = "127.0.0.1:28930".parse().unwrap();

    // 1. Start Host Hub on port 28930 (waits for clients dynamically)
    let host = NetworkRuntime::start(NetworkMode::Host, 28930, None)
        .expect("Host UDP socket bind failed");

    // 2. Start Client 1 on port 28931 targeting Host
    let client1 = NetworkRuntime::start(NetworkMode::Client, 28931, Some(host_addr))
        .expect("Client 1 UDP socket bind failed");

    // 3. Start Client 2 on port 28932 targeting Host
    let client2 = NetworkRuntime::start(NetworkMode::Client, 28932, Some(host_addr))
        .expect("Client 2 UDP socket bind failed");

    thread::sleep(Duration::from_millis(20));

    // Player States:
    // Host = ID 0
    let host_player = PlayerStateFFI {
        player_id: 0,
        action_flags: 0,
        held_item_id: 0,
        pos_x: 0.0,
        pos_y: 64.0,
        pos_z: 0.0,
        yaw: 0.0,
        pitch: 0.0,
    };

    // Client 1 = ID 1
    let client1_player = PlayerStateFFI {
        player_id: 1,
        action_flags: 0x01,
        held_item_id: 0,
        pos_x: 10.0,
        pos_y: 65.0,
        pos_z: 10.0,
        yaw: 1.0,
        pitch: 0.1,
    };

    // Client 2 = ID 2
    let client2_player = PlayerStateFFI {
        player_id: 2,
        action_flags: 0x02,
        held_item_id: 0,
        pos_x: 20.0,
        pos_y: 66.0,
        pos_z: 20.0,
        yaw: 2.0,
        pitch: 0.2,
    };

    let mut dummy_buf = [PlayerStateFFI::zeroed(); 8];

    // Tick all nodes to send their states
    client1.sync_tick(client1_player, dummy_buf.as_mut_ptr(), dummy_buf.len());
    client2.sync_tick(client2_player, dummy_buf.as_mut_ptr(), dummy_buf.len());
    host.sync_tick(host_player, dummy_buf.as_mut_ptr(), dummy_buf.len());

    // Allow UDP network packets to transmit and relay through Host
    thread::sleep(Duration::from_millis(60));

    // Tick Host again to process relays
    host.sync_tick(host_player, dummy_buf.as_mut_ptr(), dummy_buf.len());
    thread::sleep(Duration::from_millis(60));

    // Sample remotes at Host (Host should see Client 1 and Client 2)
    let mut host_remotes = [PlayerStateFFI::zeroed(); 8];
    let host_seen = host.sync_tick(host_player, host_remotes.as_mut_ptr(), host_remotes.len());
    assert!(
        host_seen >= 2,
        "Host must see at least 2 clients, got {}",
        host_seen
    );

    // Sample remotes at Client 1 (Client 1 should see Host and Client 2 relayed through Host)
    let mut client1_remotes = [PlayerStateFFI::zeroed(); 8];
    let c1_seen = client1.sync_tick(
        client1_player,
        client1_remotes.as_mut_ptr(),
        client1_remotes.len(),
    );
    assert!(
        c1_seen >= 1,
        "Client 1 must see other remote players, got {}",
        c1_seen
    );

    // 4. Test Reliable Block Delivery & Relay with ACK
    // Client 1 mutates a block
    let block = BlockChangeFFI {
        x: 45,
        y: 72,
        z: -19,
        cell_value: 88,
    };
    assert!(client1.push_block_change(block));

    // Wait for UDP transmission, ACK reply, and Host relay to Client 2
    thread::sleep(Duration::from_millis(60));

    // Host should receive the block change
    let mut host_blocks = [BlockChangeFFI::zeroed(); 4];
    let host_polled = host.poll_block_changes(host_blocks.as_mut_ptr(), host_blocks.len());
    assert_eq!(
        host_polled, 1,
        "Host must receive block change from Client 1"
    );
    assert_eq!(host_blocks[0], block);

    // Client 2 should receive the relayed block change from Host
    let mut c2_blocks = [BlockChangeFFI::zeroed(); 4];
    let c2_polled = client2.poll_block_changes(c2_blocks.as_mut_ptr(), c2_blocks.len());
    assert_eq!(
        c2_polled, 1,
        "Client 2 must receive relayed block change from Host"
    );
    assert_eq!(c2_blocks[0], block);
}

#[test]
fn test_chunk_streaming_compression_and_reassembly_over_udp() {
    let _guard = TEST_LOCK.lock().unwrap();

    let host_addr: SocketAddr = "127.0.0.1:28935".parse().unwrap();

    let host = NetworkRuntime::start(NetworkMode::Host, 28935, None)
        .expect("Host UDP socket bind failed");
    let client = NetworkRuntime::start(NetworkMode::Client, 28936, Some(host_addr))
        .expect("Client UDP socket bind failed");

    // Send initial packet from client to register with Host
    let dummy_player = PlayerStateFFI::zeroed();
    let mut dummy_buf = [PlayerStateFFI::zeroed(); 2];
    client.sync_tick(dummy_player, dummy_buf.as_mut_ptr(), dummy_buf.len());
    thread::sleep(Duration::from_millis(30));

    // 1. Generate realistic Survivalcraft 2 chunk (16x16x128 = 32,768 i32 cells)
    // 0..10240: Bedrock/Stone (1)
    // 10240..11520: Dirt/Grass (2)
    // 11520..32768: Air (0)
    let mut original_chunk = vec![0i32; CHUNK_CELLS_COUNT];
    original_chunk[0..10_240].fill(1);
    original_chunk[10_240..11_520].fill(2);
    original_chunk[11_520..CHUNK_CELLS_COUNT].fill(0);

    // Host compresses and streams chunk (chunk_x: 12, chunk_z: -34)
    assert!(host.compress_and_queue_chunk(12, -34, &original_chunk));

    // Wait for UDP fragments to transmit and reassemble on client
    thread::sleep(Duration::from_millis(60));

    // Client polls completed decompressed chunk
    let completed = client
        .poll_decompressed_chunk()
        .expect("Client must receive completed decompressed chunk");

    assert_eq!(completed.chunk_x, 12);
    assert_eq!(completed.chunk_z, -34);
    assert_eq!(completed.cells.len(), CHUNK_CELLS_COUNT);
    assert_eq!(
        completed.cells, original_chunk,
        "Reassembled chunk cells must match original exactly"
    );
}

#[test]
fn test_chunk_ffi_contracts() {
    let _guard = TEST_LOCK.lock().unwrap();

    assert_eq!(sc_rust_init(), 0);
    assert_eq!(sc_rust_start_network(1, 28937, 0, 0), 0); // Host mode

    let mut chunk_cells = vec![0i32; CHUNK_CELLS_COUNT];
    chunk_cells[0..5000].fill(3); // Water
    chunk_cells[5000..CHUNK_CELLS_COUNT].fill(0); // Air

    unsafe {
        // Compress and queue via FFI
        let queue_res = sc_rust_compress_and_queue_chunk(
            3,
            -7,
            chunk_cells.as_ptr(),
            chunk_cells.len(),
        );
        assert_eq!(queue_res, 0);

        // Null pointer safety checks
        assert_eq!(
            sc_rust_compress_and_queue_chunk(0, 0, std::ptr::null(), 100),
            -1
        );
        assert_eq!(
            sc_rust_compress_and_queue_chunk(0, 0, chunk_cells.as_ptr(), 0),
            -1
        );

        let mut cx = 0;
        let mut cz = 0;
        let mut out_cells = vec![0i32; CHUNK_CELLS_COUNT];

        // Null pointer safety checks
        assert_eq!(
            sc_rust_poll_decompressed_chunk(
                std::ptr::null_mut(),
                &mut cz,
                out_cells.as_mut_ptr(),
                out_cells.len()
            ),
            0
        );

        // When no completed chunk has arrived yet, returns 0
        let polled = sc_rust_poll_decompressed_chunk(
            &mut cx,
            &mut cz,
            out_cells.as_mut_ptr(),
            out_cells.len(),
        );
        assert_eq!(polled, 0);
    }

    sc_rust_shutdown();
}
