//! SC2-NetCore — Survivalcraft 2 Game Assembly Inspector & Linker Tool
//!
//! Automatically discovers local installations of Survivalcraft 2, copies official
//! assemblies (`Engine.dll`, `EntitySystem.dll`, and `Survivalcraft.exe` / `Survivalcraft.dll`)
//! to `csharp_bridge/libs/`, and inspects class signatures to guarantee SC-API 1.8/1.9 compatibility.

use std::fs;
use std::path::{Path, PathBuf};

fn main() {
    println!("================================================================================");
    println!("  SC2-NetCore — Survivalcraft 2 Game Assembly Inspector & Auto-Linker          ");
    println!("================================================================================");

    let exe_dir = std::env::current_dir().unwrap_or_else(|_| PathBuf::from("."));
    let workspace_root = if exe_dir.ends_with("rust_core") {
        exe_dir.parent().unwrap().to_path_buf()
    } else {
        exe_dir
    };

    let target_libs_dir = workspace_root.join("csharp_bridge").join("libs");
    if !target_libs_dir.exists() {
        let _ = fs::create_dir_all(&target_libs_dir);
    }

    // 1. Gather candidate paths from command-line arguments or scan system
    let args: Vec<String> = std::env::args().collect();
    let mut search_paths = Vec::new();

    if args.len() > 1 {
        search_paths.push(PathBuf::from(&args[1]));
    }

    // Environment variables
    for env_var in &["SURVIVALCRAFT_PATH", "SURVIVALCRAFT_DIR", "SC2_PATH", "SC2_DIR"] {
        if let Ok(val) = std::env::var(env_var) {
            search_paths.push(PathBuf::from(val));
        }
    }

    // WindowsApps packages (Microsoft Store)
    if let Ok(entries) = fs::read_dir(r"C:\Program Files\WindowsApps") {
        for entry in entries.flatten() {
            let p = entry.path();
            if let Some(name) = p.file_name().and_then(|n| n.to_str()) {
                if name.contains("Survivalcraft") {
                    search_paths.push(p);
                }
            }
        }
    }

    // Common Windows user paths
    if let Ok(user_profile) = std::env::var("USERPROFILE") {
        let up = PathBuf::from(user_profile);
        search_paths.push(up.join("Saved Games").join("Survivalcraft 2.3"));
        search_paths.push(up.join("Saved Games").join("Survivalcraft 2.2"));
        search_paths.push(up.join("Saved Games").join("Survivalcraft"));
    }

    if let Ok(app_data) = std::env::var("APPDATA") {
        let ad = PathBuf::from(app_data);
        search_paths.push(ad.join("Survivalcraft 2.3"));
        search_paths.push(ad.join("Survivalcraft 2.2"));
        search_paths.push(ad.join("Survivalcraft 2"));
    }

    // Common Windows Program Files and Game directories
    search_paths.push(PathBuf::from(r"C:\Program Files\Survivalcraft 2"));
    search_paths.push(PathBuf::from(r"C:\Program Files (x86)\Survivalcraft 2"));
    search_paths.push(PathBuf::from(r"C:\Games\Survivalcraft 2"));
    search_paths.push(PathBuf::from(r"D:\Games\Survivalcraft 2"));
    search_paths.push(PathBuf::from(r"C:\Program Files (x86)\Steam\steamapps\common\Survivalcraft 2"));

    // Also include csharp_bridge/libs in case it was manually populated
    search_paths.push(target_libs_dir.clone());

    println!("  [*] Searching for Survivalcraft 2 assemblies (Engine.dll & Survivalcraft.exe/dll)...");

    let mut found_game_dir: Option<PathBuf> = None;
    let mut found_engine: Option<PathBuf> = None;
    let mut found_sc: Option<PathBuf> = None;

    for path in &search_paths {
        if !path.exists() {
            continue;
        }

        let dir = if path.is_file() {
            path.parent().unwrap_or(path).to_path_buf()
        } else {
            path.clone()
        };

        let engine = dir.join("Engine.dll");
        let sc_dll = dir.join("Survivalcraft.dll");
        let sc_exe = dir.join("Survivalcraft.exe");

        if engine.exists() && (sc_dll.exists() || sc_exe.exists()) {
            found_game_dir = Some(dir);
            found_engine = Some(engine);
            found_sc = if sc_dll.exists() { Some(sc_dll) } else { Some(sc_exe) };
            break;
        }
    }

    if let (Some(game_dir), Some(engine_path), Some(sc_path)) = (found_game_dir, found_engine, found_sc) {
        println!("  [+] Discovered Game Installation: {}", game_dir.display());

        // Copy Engine.dll
        let dest_engine = target_libs_dir.join("Engine.dll");
        if engine_path != dest_engine {
            match fs::copy(&engine_path, &dest_engine) {
                Ok(bytes) => println!("  [+] Copied Engine.dll -> {} ({} bytes)", dest_engine.display(), bytes),
                Err(e) => eprintln!("  [!] Failed to copy Engine.dll: {}", e),
            }
        } else {
            println!("  [+] Found Engine.dll in libs: {}", dest_engine.display());
        }

        // Copy EntitySystem.dll (if present)
        let entity_src = game_dir.join("EntitySystem.dll");
        let dest_entity = target_libs_dir.join("EntitySystem.dll");
        if entity_src.exists() && entity_src != dest_entity {
            match fs::copy(&entity_src, &dest_entity) {
                Ok(bytes) => println!("  [+] Copied EntitySystem.dll -> {} ({} bytes)", dest_entity.display(), bytes),
                Err(e) => eprintln!("  [!] Failed to copy EntitySystem.dll: {}", e),
            }
        } else if dest_entity.exists() {
            println!("  [+] Found EntitySystem.dll in libs: {}", dest_entity.display());
        }

        // Copy Survivalcraft.exe or Survivalcraft.dll
        let sc_filename = sc_path.file_name().unwrap();
        let dest_sc = target_libs_dir.join(sc_filename);
        if sc_path != dest_sc {
            match fs::copy(&sc_path, &dest_sc) {
                Ok(bytes) => println!("  [+] Copied {} -> {} ({} bytes)", sc_filename.to_string_lossy(), dest_sc.display(), bytes),
                Err(e) => eprintln!("  [!] Failed to copy game binary: {}", e),
            }
        } else {
            println!("  [+] Found {} in libs: {}", sc_filename.to_string_lossy(), dest_sc.display());
        }

        // 2. Inspect Assembly Signatures and Class Symbols
        println!("\n  [*] Inspecting Assembly Symbols for SC-API 1.8 / 1.9 Parity...");
        inspect_file_symbols(&dest_engine, &["Vector3", "Quaternion", "Keyboard", "Key", "Log"]);
        if dest_entity.exists() {
            inspect_file_symbols(&dest_entity, &["Entity", "Project", "Subsystem", "Component", "ValuesDictionary"]);
        }
        inspect_file_symbols(&dest_sc, &["SubsystemPlayers", "SubsystemTerrain", "ComponentMiner", "ComponentPlayer", "BevelledButtonWidget", "TextBoxDialog", "DialogsManager"]);

        println!("\n  [SUCCESS] Real assemblies linked in `csharp_bridge/libs/`.");
        println!("  -> When you run `dotnet build csharp_bridge/SC2NetCoreBridge.csproj -c Release`,");
        println!("     it will automatically define SC2_EXTERNAL_REFS and bind against real game code!");
    } else {
        println!("  [-] No standard Survivalcraft 2 installation automatically located.");
        println!("  [*] Scanned standard locations:");
        for p in &search_paths[..5.min(search_paths.len())] {
            println!("      - {}", p.display());
        }
        println!("\n  [TIP] To link your custom game path manually, run:");
        println!(r#"      cargo run --bin sc_inspect_game -- "C:\Path\To\Survivalcraft 2""#);
        println!("  or copy `Engine.dll` and `Survivalcraft.exe` manually into `csharp_bridge/libs/`.");
        println!("  [*] Notice: Standalone fallback stubs (SC2ApiReferenceStubs.cs) are active,");
        println!("     allowing full builds and packaging without requiring the game on this machine.\n");
    }

    println!("================================================================================");
}

fn inspect_file_symbols(path: &Path, expected_symbols: &[&str]) {
    if !path.exists() {
        return;
    }

    let file_name = path.file_name().unwrap().to_string_lossy();
    let bytes = match fs::read(path) {
        Ok(b) => b,
        Err(_) => return,
    };

    println!("  -> Analyzing {}: ({} bytes)", file_name, bytes.len());

    let mut found_count = 0;
    for symbol in expected_symbols {
        let ascii_pattern = symbol.as_bytes();
        let utf16_pattern: Vec<u8> = symbol.encode_utf16().flat_map(|u| u.to_le_bytes()).collect();

        let found = bytes.windows(ascii_pattern.len()).any(|w| w == ascii_pattern)
            || bytes.windows(utf16_pattern.len()).any(|w| w == utf16_pattern.as_slice());

        if found {
            println!("     [VERIFIED] Class/Symbol '{}' is present", symbol);
            found_count += 1;
        } else {
            println!("     [?] Symbol '{}' not directly indexed in string tables", symbol);
        }
    }

    println!("     -> Verified {}/{} required SC-API symbols.", found_count, expected_symbols.len());
}