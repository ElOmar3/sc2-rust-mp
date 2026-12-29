//! SC2-NetCore Automatic .scmod Distribution Packager
//!
//! Gathers release native binaries (.dll for Windows x64, .so for Android ARM64),
//! C# bridge source files, modinfo.json, Database.xml and RemotePlayerPuppet.xdb into the official
//! Survivalcraft 2 .scmod distribution package.

use std::fs::{self, File};
use std::io::{self, Read, Seek, Write};
use std::path::Path;
use std::process::{Command, Stdio};

const MOD_VERSION: &str = "1.0.0-beta.2";

const REQUIRED_ANDROID_VOXEL_SYMBOLS: &[&str] = &[
    "sc_rust_init",
    "sc_rust_start_network_endpoint",
    "sc_rust_join_or_host_room_endpoint",
    "sc_voxel_init_store",
    "sc_voxel_record_cell",
    "sc_voxel_record_baseline_cell",
    "sc_voxel_queue_full_sync_for_peer",
    "sc_voxel_poll_incoming_deltas",
    "sc_voxel_flush_to_disk",
    "sc_voxel_get_stats",
    "sc_voxel_reset_peer_sync",
    "sc_rust_get_assigned_player_id",
    "sc_rust_get_active_room_code",
    "sc_rust_get_last_error",
    "sc_rust_lan_start_broadcast",
    "sc_rust_lan_stop_broadcast",
    "sc_rust_lan_start_scan",
    "sc_rust_lan_stop_scan",
    "sc_rust_lan_poll_hosts",
    "sc_rust_push_pickup_event",
    "sc_rust_poll_pickup_events",
    "sc_rust_push_world_event",
    "sc_rust_poll_world_events",
    "sc_rust_push_pickable_event",
    "sc_rust_poll_pickable_events",
    "sc_rust_push_container_sync",
    "sc_rust_poll_container_sync",
    "sc_rust_push_projectile_sync",
    "sc_rust_poll_projectile_sync",
    "sc_rust_push_combat_event",
    "sc_rust_poll_combat_event",
    "sc_rust_push_creature_sync",
    "sc_rust_poll_creature_sync",
    "sc_rust_push_room_social",
    "sc_rust_poll_room_social",
];

fn main() -> io::Result<()> {
    println!("============================================================");
    println!("  SC2-NetCore v{} — Universal .scmod Packager", MOD_VERSION);
    println!("============================================================");

    let exe_dir = std::env::current_dir()?;
    let workspace_root = if exe_dir.ends_with("rust_core") {
        exe_dir.parent().unwrap().to_path_buf()
    } else {
        exe_dir
    };

    let dist_dir = workspace_root.join("dist");
    let staging_dir = dist_dir.join("staging");
    let scmod_output = dist_dir.join("SC2NetCore.scmod");

    if dist_dir.exists() {
        fs::remove_dir_all(&dist_dir)?;
    }
    fs::create_dir_all(&staging_dir)?;

    // 1. Compile and Pack C# Managed Assembly (SC2NetCoreBridge.dll)
    let csharp_dir = workspace_root.join("csharp_bridge");
    let csproj = csharp_dir.join("SC2NetCoreBridge.csproj");

    if csproj.exists() {
        println!("  [*] Compiling C# Bridge via `dotnet build -c Release`...");
        let build_status = std::process::Command::new("dotnet")
            .args(["build", csproj.to_str().unwrap(), "-c", "Release"])
            .status();

        match build_status {
            Ok(status) if status.success() => println!("  [+] C# compilation succeeded."),
            Ok(status) => println!("  [!] dotnet build exited with code {:?}", status.code()),
            Err(e) => println!("  [!] Warning: failed to run dotnet build: {}", e),
        }

        let compiled_dll_net10 = csharp_dir
            .join("bin")
            .join("Release")
            .join("net10.0")
            .join("SC2NetCoreBridge.dll");

        let compiled_dll = if compiled_dll_net10.exists() {
            compiled_dll_net10
        } else {
            csharp_dir
                .join("bin")
                .join("Release")
                .join("net8.0")
                .join("SC2NetCoreBridge.dll")
        };

        if compiled_dll.exists() {
            let dest_csharp = staging_dir.join("SC2NetCoreBridge.dll");
            fs::copy(&compiled_dll, &dest_csharp)?;
            println!(
                "  [+] Packed: SC2NetCoreBridge.dll (.NET MSIL Assembly: {} bytes)",
                fs::metadata(&dest_csharp)?.len()
            );
        } else {
            println!("  [!] Warning: Compiled SC2NetCoreBridge.dll not found in bin/Release/net8.0/");
        }
    }

    // 2. Pack Windows x86_64 Native DLL as native/win-x64/sc_net_core.bin
    // (SC-API's ModEntity.GetAssemblies calls GetFiles(".dll") and runs Assembly.Load on every
    // *.dll inside a .scmod or loose inside Mods/, throwing BadImageFormatException on native PE
    // binaries. Packing as .bin and self-extracting at runtime outside Mods/ eliminates this completely.)
    let release_dll = workspace_root
        .join("rust_core")
        .join("target")
        .join("release")
        .join("sc_net_core.dll");

    if release_dll.exists() {
        let win_native_dir = staging_dir.join("native").join("win-x64");
        fs::create_dir_all(&win_native_dir)?;
        let dest_native = win_native_dir.join("sc_net_core.bin");
        fs::copy(&release_dll, &dest_native)?;
        println!(
            "  [+] Packed: native/win-x64/sc_net_core.bin (Windows x86_64: {} bytes)",
            fs::metadata(&dest_native)?.len()
        );
    } else {
        println!("  [!] Warning: Windows sc_net_core.dll not found in target/release/");
    }

    // 2. Pack Android Native Shared Objects (ARM64 and ARMv7)
    let android_so_arm64 = workspace_root
        .join("rust_core")
        .join("target")
        .join("aarch64-linux-android")
        .join("release")
        .join("libsc_net_core.so");

    let android_so_armv7 = workspace_root
        .join("rust_core")
        .join("target")
        .join("armv7-linux-androideabi")
        .join("release")
        .join("libsc_net_core.so");

    let android_targets: [(&str, &Path); 2] = [
        ("arm64-v8a", &android_so_arm64),
        ("armeabi-v7a", &android_so_armv7),
    ];

    let any_missing_symbols = android_targets
        .iter()
        .any(|&(_, so_path)| so_path.exists() && verify_android_elf_symbols(so_path).is_err());

    if any_missing_symbols {
        let _ = try_rebuild_android_ndk(&workspace_root.join("rust_core"));
    }

    for &(abi, so_path) in &android_targets {
        if so_path.exists() {
            match verify_android_elf_symbols(so_path) {
                Ok(()) => {
                    println!("  [+] Android ELF symbols verified ({}): {}", abi, so_path.display());
                }
                Err(missing) => {
                    println!(
                        "  [WARN/ANDROID-ABI] {} ({}) is missing required symbols: {}",
                        so_path.display(),
                        abi,
                        missing.join(", ")
                    );
                }
            }
            if abi == "arm64-v8a" {
                match verify_arm64_16kb_page_alignment(so_path) {
                    Ok(min_align) => {
                        println!(
                            "  [+] Android arm64-v8a 16 KB ELF alignment verified (min PT_LOAD p_align=0x{:X}): {}",
                            min_align,
                            so_path.display()
                        );
                    }
                    Err(msg) => {
                        println!("  [WARN/ANDROID-16KB] {}: {}", so_path.display(), msg);
                    }
                }
            }
        }
    }

    if android_so_arm64.exists() {
        let arm64_dir = staging_dir.join("lib").join("arm64-v8a");
        fs::create_dir_all(&arm64_dir)?;
        let dest_arm64 = arm64_dir.join("libsc_net_core.so");
        fs::copy(&android_so_arm64, &dest_arm64)?;
        println!(
            "  [+] Packed: lib/arm64-v8a/libsc_net_core.so (Android ARM64: {} bytes)",
            fs::metadata(&dest_arm64)?.len()
        );
    }

    if android_so_armv7.exists() {
        let armv7_dir = staging_dir.join("lib").join("armeabi-v7a");
        fs::create_dir_all(&armv7_dir)?;
        let dest_armv7 = armv7_dir.join("libsc_net_core.so");
        fs::copy(&android_so_armv7, &dest_armv7)?;
        println!(
            "  [+] Packed: lib/armeabi-v7a/libsc_net_core.so (Android ARMv7 32-bit: {} bytes)",
            fs::metadata(&dest_armv7)?.len()
        );
    }

    // 3. Copy Mod Metadata & database patch
    let csharp_dir = workspace_root.join("csharp_bridge");
    let modinfo = csharp_dir.join("modinfo.json");
    let database_xml = csharp_dir.join("Database.xml");
    let puppet_xdb = csharp_dir.join("RemotePlayerPuppet.xdb");

    if modinfo.exists() {
        fs::copy(&modinfo, staging_dir.join("modinfo.json"))?;
        println!("  [+] Packed: modinfo.json");
    }
    // Kept for packaging parity with the project's documented layout. ModEntity.LoadXdb merges only
    // *.xdb streams into the live database, so this file is inert at runtime.
    if database_xml.exists() {
        fs::copy(&database_xml, staging_dir.join("Database.xml"))?;
        println!("  [+] Packed: Database.xml");
    }
    if puppet_xdb.exists() {
        fs::copy(&puppet_xdb, staging_dir.join("RemotePlayerPuppet.xdb"))?;
        println!("  [+] Packed: RemotePlayerPuppet.xdb");
    }

    // 4. Copy C# Bridge and GUI Dialog sources
    for file_name in &[
        "NativeBridge.cs",
        "SubsystemMultiplayerBridge.cs",
        "SubsystemMultiplayerBridge.Voxel.cs",
        "SubsystemMultiplayerBridge.Pickables.cs",
        "SubsystemMultiplayerBridge.Containers.cs",
        "SubsystemMultiplayerBridge.Projectiles.cs",
        "SubsystemMultiplayerBridge.Combat.cs",
        "SubsystemMultiplayerBridge.Creatures.cs",
        "SubsystemMultiplayerBridge.Social.cs",
        "SubsystemMultiplayerBridge.Atmosphere.cs",
        "SubsystemMultiplayerBridge.Events.cs",
        "SubsystemMultiplayerBridge.WorldSim.cs",
        "SubsystemMultiplayerBridge.Hud.cs",
        "SC2NetCoreModLoader.cs",
        "SC2AutoUpdater.cs",
        "MultiplayerMenuDialog.cs",
        "SC2ApiReferenceStubs.cs",
    ] {
        let src = csharp_dir.join(file_name);
        if src.exists() {
            fs::copy(&src, staging_dir.join(file_name))?;
            println!("  [+] Packed: {}", file_name);
        }
    }

    // 5. Generate .scmod ZIP Archive
    create_zip_store(&staging_dir, &scmod_output)?;
    println!("\n  [SUCCESS] Generated .scmod Package:");
    println!("  -> Location: {}", scmod_output.display());
    println!("  -> Package Size: {} bytes", fs::metadata(&scmod_output)?.len());

    // 6. Auto-Deploy self-contained .scmod to Survivalcraft 2 Mods Directory (if detected)
    deploy_to_game_mods(&scmod_output)?;

    println!("============================================================");

    Ok(())
}

fn deploy_to_game_mods(scmod_path: &Path) -> io::Result<()> {
    let mut candidate_mods_dirs = Vec::new();

    // Check environment variable
    if let Ok(env_mods) = std::env::var("SC2_MODS_DIR") {
        candidate_mods_dirs.push(std::path::PathBuf::from(env_mods));
    }

    // Check Microsoft Store (UWP) package LocalState/Mods
    if let Ok(local_appdata) = std::env::var("LOCALAPPDATA") {
        let packages_dir = std::path::PathBuf::from(local_appdata).join("Packages");
        if packages_dir.exists() {
            if let Ok(entries) = fs::read_dir(&packages_dir) {
                for entry in entries.flatten() {
                    let p = entry.path();
                    if let Some(name) = p.file_name().and_then(|n| n.to_str()) {
                        if name.contains("Survivalcraft2") || name.contains("Survivalcraft") {
                            let local_state = p.join("LocalState");
                            if local_state.exists() {
                                let mods_dir = local_state.join("Mods");
                                let _ = fs::create_dir_all(&mods_dir);
                                candidate_mods_dirs.push(mods_dir);
                            }
                        }
                    }
                }
            }
        }
    }

    // Check standard Windows user paths
    if let Ok(user_profile) = std::env::var("USERPROFILE") {
        let up = std::path::PathBuf::from(user_profile);
        let saved_games = up.join("Saved Games");
        if saved_games.exists() {
            let sc23_mods = saved_games.join("Survivalcraft 2.3").join("Mods");
            let _ = fs::create_dir_all(&sc23_mods);
            candidate_mods_dirs.push(sc23_mods);

            let sc22_mods = saved_games.join("Survivalcraft 2.2").join("Mods");
            candidate_mods_dirs.push(sc22_mods);

            let sc_mods = saved_games.join("Survivalcraft").join("Mods");
            candidate_mods_dirs.push(sc_mods);
        }
    }

    if let Ok(appdata) = std::env::var("APPDATA") {
        let ad = std::path::PathBuf::from(appdata);
        candidate_mods_dirs.push(ad.join("Survivalcraft 2.3").join("Mods"));
        candidate_mods_dirs.push(ad.join("Survivalcraft 2.2").join("Mods"));
        candidate_mods_dirs.push(ad.join("Survivalcraft 2").join("Mods"));
    }

    // Check downloaded SC-API standalone desktop directory
    if let Ok(user_profile) = std::env::var("USERPROFILE") {
        let downloads = std::path::PathBuf::from(&user_profile).join("Downloads");
        let api_windows_mods = downloads.join("Survivalcraft_API_1.9.5.1_Windows").join("Mods");
        if api_windows_mods.parent().map(|p| p.exists()).unwrap_or(false) {
            let _ = fs::create_dir_all(&api_windows_mods);
            candidate_mods_dirs.push(api_windows_mods);
        }

        let api_instance2_mods = downloads.join("Survivalcraft_API_Instance2").join("Mods");
        if api_instance2_mods.parent().map(|p| p.exists()).unwrap_or(false) {
            let _ = fs::create_dir_all(&api_instance2_mods);
            candidate_mods_dirs.push(api_instance2_mods);
        }
    }

    let mut deployed = false;
    for mods_dir in candidate_mods_dirs {
        if mods_dir.exists() && mods_dir.is_dir() {
            let dest_scmod = mods_dir.join("SC2NetCore.scmod");
            fs::copy(scmod_path, &dest_scmod)?;
            println!("\n  [AUTO-DEPLOY] Successfully deployed SC2NetCore.scmod to:");
            println!("  -> {}", dest_scmod.display());

            // SC2NetCore.scmod is now 100% self-contained: NativeBridge extracts native/win-x64/sc_net_core.bin
            // into %LOCALAPPDATA%\SC2NetCore\native\win-x64\ outside Mods/.
            // Remove any stale loose native binaries in Mods/ (which trigger FastDebugModEntity BadImageFormatException)
            // or in the game root directory so only the self-contained .scmod is needed.
            for stale_in_mods in &["sc_net_core.dll", "sc_net_core.native"] {
                let stale = mods_dir.join(stale_in_mods);
                if stale.exists() {
                    if fs::remove_file(&stale).is_ok() {
                        println!("  -> Removed stale file from Mods/: {}", stale.display());
                    }
                }
            }
            if let Some(game_root) = mods_dir.parent() {
                let stale_root_dll = game_root.join("sc_net_core.dll");
                if stale_root_dll.exists() && fs::remove_file(&stale_root_dll).is_ok() {
                    println!("  -> Removed obsolete loose sc_net_core.dll from root: {}", stale_root_dll.display());
                }
            }

            deployed = true;
        }
    }

    if !deployed {
        println!("\n  [*] Auto-Deploy Info: Survivalcraft 2 Mods folder not detected in default paths.");
        println!("  -> To deploy automatically, set the SC2_MODS_DIR environment variable or place");
        println!(r#"     SC2NetCore.scmod into "%USERPROFILE%\Saved Games\Survivalcraft 2.3\Mods\""#);
    }

    Ok(())
}

fn crc32(data: &[u8]) -> u32 {
    let mut crc = 0xFFFF_FFFFu32;
    for &b in data {
        crc ^= b as u32;
        for _ in 0..8 {
            if crc & 1 != 0 {
                crc = (crc >> 1) ^ 0xEDB8_8320;
            } else {
                crc >>= 1;
            }
        }
    }
    !crc
}

fn create_zip_store(source_dir: &Path, output_zip: &Path) -> io::Result<()> {
    let mut zip_file = File::create(output_zip)?;
    let mut central_directory = Vec::new();

    let mut entries = Vec::new();
    collect_files_recursive(source_dir, source_dir, &mut entries)?;

    for (rel_path, abs_path) in entries {
        let name_bytes = rel_path.replace('\\', "/").into_bytes();

        let mut data = Vec::new();
        File::open(&abs_path)?.read_to_end(&mut data)?;

        let local_header_offset = zip_file.stream_position()? as u32;
        let file_crc = crc32(&data);
        let size = data.len() as u32;

        // Valid MS-DOS Time/Date (2026-01-01 12:00:00) so SC-API's ZipArchive.DosTimeToDateTime doesn't throw ArgumentOutOfRangeException
        const DOS_TIME: u16 = 0x6000;
        const DOS_DATE: u16 = (46 << 9) | (1 << 5) | 1;

        // Local header
        zip_file.write_all(&0x04034b50u32.to_le_bytes())?;
        zip_file.write_all(&20u16.to_le_bytes())?;
        zip_file.write_all(&0u16.to_le_bytes())?;
        zip_file.write_all(&0u16.to_le_bytes())?; // store
        zip_file.write_all(&DOS_TIME.to_le_bytes())?;
        zip_file.write_all(&DOS_DATE.to_le_bytes())?;
        zip_file.write_all(&file_crc.to_le_bytes())?;
        zip_file.write_all(&size.to_le_bytes())?;
        zip_file.write_all(&size.to_le_bytes())?;
        zip_file.write_all(&(name_bytes.len() as u16).to_le_bytes())?;
        zip_file.write_all(&0u16.to_le_bytes())?;
        zip_file.write_all(&name_bytes)?;
        zip_file.write_all(&data)?;

        // Central directory entry
        central_directory.write_all(&0x02014b50u32.to_le_bytes())?;
        central_directory.write_all(&20u16.to_le_bytes())?;
        central_directory.write_all(&20u16.to_le_bytes())?;
        central_directory.write_all(&0u16.to_le_bytes())?;
        central_directory.write_all(&0u16.to_le_bytes())?;
        central_directory.write_all(&DOS_TIME.to_le_bytes())?;
        central_directory.write_all(&DOS_DATE.to_le_bytes())?;
        central_directory.write_all(&file_crc.to_le_bytes())?;
        central_directory.write_all(&size.to_le_bytes())?;
        central_directory.write_all(&size.to_le_bytes())?;
        central_directory.write_all(&(name_bytes.len() as u16).to_le_bytes())?;
        central_directory.write_all(&0u16.to_le_bytes())?;
        central_directory.write_all(&0u16.to_le_bytes())?;
        central_directory.write_all(&0u16.to_le_bytes())?;
        central_directory.write_all(&0u16.to_le_bytes())?;
        central_directory.write_all(&0u32.to_le_bytes())?;
        central_directory.write_all(&local_header_offset.to_le_bytes())?;
        central_directory.write_all(&name_bytes)?;
    }

    let cd_offset = zip_file.stream_position()? as u32;
    let cd_size = central_directory.len() as u32;
    zip_file.write_all(&central_directory)?;

    let num_entries = entries_count(source_dir)? as u16;
    zip_file.write_all(&0x06054b50u32.to_le_bytes())?;
    zip_file.write_all(&0u16.to_le_bytes())?;
    zip_file.write_all(&0u16.to_le_bytes())?;
    zip_file.write_all(&num_entries.to_le_bytes())?;
    zip_file.write_all(&num_entries.to_le_bytes())?;
    zip_file.write_all(&cd_size.to_le_bytes())?;
    zip_file.write_all(&cd_offset.to_le_bytes())?;
    zip_file.write_all(&0u16.to_le_bytes())?;

    Ok(())
}

fn collect_files_recursive(
    base: &Path,
    current: &Path,
    list: &mut Vec<(String, std::path::PathBuf)>,
) -> io::Result<()> {
    for entry in fs::read_dir(current)? {
        let entry = entry?;
        let path = entry.path();
        if path.is_dir() {
            collect_files_recursive(base, &path, list)?;
        } else if path.is_file() {
            let rel = path.strip_prefix(base).unwrap().to_str().unwrap().to_string();
            list.push((rel, path));
        }
    }
    Ok(())
}

fn entries_count(dir: &Path) -> io::Result<usize> {
    let mut count = 0;
    for entry in fs::read_dir(dir)? {
        let entry = entry?;
        let path = entry.path();
        if path.is_dir() {
            count += entries_count(&path)?;
        } else if path.is_file() {
            count += 1;
        }
    }
    Ok(count)
}

fn check_elf_symbols_bytes(bytes: &[u8]) -> Result<(), Vec<&'static str>> {
    if bytes.len() < 4 || &bytes[0..4] != b"\x7FELF" {
        return Err(REQUIRED_ANDROID_VOXEL_SYMBOLS.to_vec());
    }

    let missing: Vec<&'static str> = REQUIRED_ANDROID_VOXEL_SYMBOLS
        .iter()
        .copied()
        .filter(|sym| !bytes.windows(sym.len()).any(|w| w == sym.as_bytes()))
        .collect();

    if missing.is_empty() {
        Ok(())
    } else {
        Err(missing)
    }
}

fn verify_android_elf_symbols(so_path: &Path) -> Result<(), Vec<&'static str>> {
    match fs::read(so_path) {
        Ok(bytes) => check_elf_symbols_bytes(&bytes),
        Err(_) => Err(REQUIRED_ANDROID_VOXEL_SYMBOLS.to_vec()),
    }
}

fn check_elf64_16kb_alignment_bytes(bytes: &[u8]) -> Result<u64, String> {
    if bytes.len() < 64 || &bytes[0..4] != b"\x7FELF" || bytes[4] != 2 || bytes[5] != 1 {
        return Err("Not a little-endian ELF64 binary".to_string());
    }
    let e_phoff = u64::from_le_bytes(bytes[32..40].try_into().unwrap()) as usize;
    let e_phentsize = u16::from_le_bytes(bytes[54..56].try_into().unwrap()) as usize;
    let e_phnum = u16::from_le_bytes(bytes[56..58].try_into().unwrap()) as usize;
    if e_phentsize < 56 || e_phnum == 0 {
        return Err("Invalid ELF64 program header table".to_string());
    }
    let mut min_align = u64::MAX;
    let mut load_count = 0usize;
    for i in 0..e_phnum {
        let off = e_phoff
            .checked_add(i * e_phentsize)
            .ok_or_else(|| "ELF64 phoff overflow".to_string())?;
        if off + 56 > bytes.len() {
            return Err("Truncated ELF64 program header".to_string());
        }
        let p_type = u32::from_le_bytes(bytes[off..off + 4].try_into().unwrap());
        if p_type == 1 {
            // PT_LOAD
            let p_align = u64::from_le_bytes(bytes[off + 48..off + 56].try_into().unwrap());
            load_count += 1;
            if p_align < min_align {
                min_align = p_align;
            }
            if p_align < 16384 {
                return Err(format!(
                    "PT_LOAD[{}] has p_align=0x{:X} ({} B) < 16384 B; rebuild with -Wl,-z,max-page-size=16384",
                    i, p_align, p_align
                ));
            }
        }
    }
    if load_count == 0 {
        return Err("No PT_LOAD segments found in ELF64".to_string());
    }
    Ok(min_align)
}

fn verify_arm64_16kb_page_alignment(so_path: &Path) -> Result<u64, String> {
    let bytes = fs::read(so_path).map_err(|e| format!("Failed to read {}: {}", so_path.display(), e))?;
    check_elf64_16kb_alignment_bytes(&bytes)
}

fn try_rebuild_android_ndk(rust_core_dir: &Path) -> bool {
    let has_ndk = Command::new("cargo")
        .args(["ndk", "--version"])
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .status()
        .map(|s| s.success())
        .unwrap_or(false);

    if !has_ndk {
        println!("  [WARN/ANDROID-ABI] `cargo ndk` is unavailable; cannot rebuild stale Android .so files.");
        return false;
    }

    println!("  [*] Rebuilding Android targets once via `cargo ndk -p 24 -t arm64-v8a -t armeabi-v7a build --release --lib`...");
    match Command::new("cargo")
        .args(["ndk", "-p", "24", "-t", "arm64-v8a", "-t", "armeabi-v7a", "build", "--release", "--lib"])
        .current_dir(rust_core_dir)
        .status()
    {
        Ok(status) if status.success() => {
            println!("  [+] Android NDK release build succeeded.");
            true
        }
        Ok(status) => {
            println!("  [WARN/ANDROID-ABI] `cargo ndk` build exited with code {:?}.", status.code());
            false
        }
        Err(e) => {
            println!("  [WARN/ANDROID-ABI] Failed to execute `cargo ndk`: {}", e);
            false
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn check_elf_symbols_accepts_valid_elf_with_all_symbols() {
        let mut buf = b"\x7FELF\x02\x01\x01\x00".to_vec();
        for sym in REQUIRED_ANDROID_VOXEL_SYMBOLS {
            buf.push(0);
            buf.extend_from_slice(sym.as_bytes());
        }
        buf.push(0);

        assert_eq!(check_elf_symbols_bytes(&buf), Ok(()));
    }

    #[test]
    fn check_elf_symbols_rejects_invalid_elf_magic() {
        let mut buf = b"MZ\x90\x00".to_vec();
        for sym in REQUIRED_ANDROID_VOXEL_SYMBOLS {
            buf.extend_from_slice(sym.as_bytes());
        }

        assert_eq!(
            check_elf_symbols_bytes(&buf),
            Err(REQUIRED_ANDROID_VOXEL_SYMBOLS.to_vec())
        );
        assert_eq!(
            check_elf_symbols_bytes(b"\x7FEL"),
            Err(REQUIRED_ANDROID_VOXEL_SYMBOLS.to_vec())
        );
    }

    #[test]
    fn check_elf_symbols_reports_exact_missing_symbols() {
        let mut buf = b"\x7FELF\x02\x01\x01\x00".to_vec();
        for &sym in REQUIRED_ANDROID_VOXEL_SYMBOLS {
            if sym != "sc_voxel_flush_to_disk" && sym != "sc_voxel_get_stats" {
                buf.push(0);
                buf.extend_from_slice(sym.as_bytes());
            }
        }
        buf.push(0);

        assert_eq!(
            check_elf_symbols_bytes(&buf),
            Err(vec!["sc_voxel_flush_to_disk", "sc_voxel_get_stats"])
        );
    }

    #[test]
    fn check_elf64_16kb_alignment_accepts_16kb_and_rejects_4kb() {
        let build_minimal_elf64 = |p_align: u64| -> Vec<u8> {
            let mut elf = vec![0u8; 64 + 56];
            elf[0..4].copy_from_slice(b"\x7FELF");
            elf[4] = 2; // ELFCLASS64
            elf[5] = 1; // ELFDATA2LSB
            elf[32..40].copy_from_slice(&64u64.to_le_bytes()); // e_phoff
            elf[54..56].copy_from_slice(&56u16.to_le_bytes()); // e_phentsize
            elf[56..58].copy_from_slice(&1u16.to_le_bytes()); // e_phnum
            // PT_LOAD program header at offset 64
            elf[64..68].copy_from_slice(&1u32.to_le_bytes()); // p_type = PT_LOAD
            elf[64 + 48..64 + 56].copy_from_slice(&p_align.to_le_bytes()); // p_align
            elf
        };

        let ok_elf = build_minimal_elf64(16384);
        assert_eq!(check_elf64_16kb_alignment_bytes(&ok_elf), Ok(16384));

        let bad_elf = build_minimal_elf64(4096);
        assert!(check_elf64_16kb_alignment_bytes(&bad_elf).is_err());
    }
}
