use sc_net_core::ffi_types::PlayerStateFFI;
use sc_net_core::{sc_rust_get_network_stats, sc_rust_init, sc_rust_shutdown, sc_rust_sync_tick};
use std::f32::consts::PI;
use std::ptr;
use std::sync::Mutex;

/// Global lock to serialize integration tests that mutate process-wide native engine state.
static TEST_LOCK: Mutex<()> = Mutex::new(());

#[test]
fn test_ffi_init_and_shutdown_cycle() {
    let _guard = TEST_LOCK.lock().unwrap();

    // 1. Initial initialization
    assert_eq!(sc_rust_init(), 0);

    // 2. Redundant initialization should be idempotent and return 0
    assert_eq!(sc_rust_init(), 0);

    // 3. Clean shutdown
    sc_rust_shutdown();

    // 4. Calls after shutdown should fail gracefully (return 0)
    let local = PlayerStateFFI {
        player_id: 1,
        action_flags: 0,
        held_item_id: 0,
        pos_x: 0.0,
        pos_y: 0.0,
        pos_z: 0.0,
        yaw: 0.0,
        pitch: 0.0,
    };
    let mut remote = [PlayerStateFFI {
        player_id: 0,
        action_flags: 0,
        held_item_id: 0,
        pos_x: 0.0,
        pos_y: 0.0,
        pos_z: 0.0,
        yaw: 0.0,
        pitch: 0.0,
    }; 4];

    unsafe {
        let count = sc_rust_sync_tick(&local, remote.as_mut_ptr(), remote.len());
        assert_eq!(count, 0, "Ticks after shutdown must safely return 0");
    }

    // 5. Re-init after shutdown
    assert_eq!(sc_rust_init(), 0);
    sc_rust_shutdown();
}

#[test]
fn test_ffi_null_and_bounds_safety() {
    let _guard = TEST_LOCK.lock().unwrap();
    assert_eq!(sc_rust_init(), 0);

    let local = PlayerStateFFI {
        player_id: 1,
        action_flags: 0,
        held_item_id: 0,
        pos_x: 10.0,
        pos_y: 64.0,
        pos_z: 10.0,
        yaw: 1.5,
        pitch: 0.2,
    };
    let mut remote_buffer = [PlayerStateFFI {
        player_id: 0,
        action_flags: 0,
        held_item_id: 0,
        pos_x: 0.0,
        pos_y: 0.0,
        pos_z: 0.0,
        yaw: 0.0,
        pitch: 0.0,
    }; 2];

    unsafe {
        // Null local player pointer
        assert_eq!(
            sc_rust_sync_tick(ptr::null(), remote_buffer.as_mut_ptr(), 2),
            0
        );

        // Null remote players buffer pointer
        assert_eq!(sc_rust_sync_tick(&local, ptr::null_mut(), 2), 0);

        // Zero max_remotes capacity
        assert_eq!(
            sc_rust_sync_tick(&local, remote_buffer.as_mut_ptr(), 0),
            0
        );
    }

    sc_rust_shutdown();
}

#[test]
fn test_60fps_simulation_offline_tick_and_memory_stability() {
    let _guard = TEST_LOCK.lock().unwrap();
    assert_eq!(sc_rust_init(), 0);

    // Setup local player initial state
    let mut local = PlayerStateFFI {
        player_id: 0,
        action_flags: 0b0000_0001,
        held_item_id: 0,
        pos_x: 100.0,
        pos_y: 65.0,
        pos_z: 200.0,
        yaw: 0.785, // ~45 degrees
        pitch: 0.1,
    };

    // Pre-allocate buffer for up to 8 remote players (exact zero allocation in tick loop)
    const MAX_REMOTES: usize = 8;
    let mut remotes_out = [PlayerStateFFI {
        player_id: 0xFF,
        action_flags: 0xFF,
        held_item_id: 0xFFFF,
        pos_x: f32::NAN,
        pos_y: f32::NAN,
        pos_z: f32::NAN,
        yaw: f32::NAN,
        pitch: f32::NAN,
    }; MAX_REMOTES];

    // Canary value in the second slot to verify zero buffer overrun
    let canary_slot = remotes_out[1];

    // Simulate 300 ticks (5 seconds at 60 FPS)
    const TICKS: usize = 300;
    const DT: f32 = 1.0 / 60.0;

    for tick in 0..TICKS {
        // Simulate local player movement (walking forward + bobbing)
        local.pos_x += 2.5 * DT;
        local.pos_z += 1.0 * DT;
        local.yaw = ((tick as f32) * 0.02) % (2.0 * PI);
        local.pitch = (tick as f32 * 0.01).sin() * 0.5;
        local.action_flags = if tick % 30 < 15 { 0x01 } else { 0x00 };

        // Call the FFI boundary exactly as C# will call it
        let remotes_count = unsafe {
            sc_rust_sync_tick(
                &local as *const PlayerStateFFI,
                remotes_out.as_mut_ptr(),
                MAX_REMOTES,
            )
        };

        // Offline contract: a solo world reports zero remotes, so the C# bridge can never turn a
        // tick into a phantom "Jugador #100" puppet.
        assert_eq!(remotes_count, 0, "Offline runtime must publish no remote players");

        // Every slot of the caller's buffer must remain untouched, including slot 0.
        assert!(remotes_out[0].pos_x.is_nan(), "Slot 0 was written by an offline tick");
        assert_eq!(remotes_out[0].player_id, 0xFF);
        assert!(remotes_out[1].pos_x.is_nan());
        assert_eq!(remotes_out[1].player_id, canary_slot.player_id);
    }

    // Telemetry must stay silent as well: no peers, no relay status, no ping.
    let mut ping_ms = 999;
    let mut peers = 999;
    let mut status = 99;
    unsafe {
        sc_rust_get_network_stats(&mut ping_ms, &mut peers, &mut status);
    }
    assert_eq!(peers, 0, "Offline runtime must report zero connected peers");
    assert_eq!(status, 0, "Offline runtime must report no relay status");

    sc_rust_shutdown();
}
