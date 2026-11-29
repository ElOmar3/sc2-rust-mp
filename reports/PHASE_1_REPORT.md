# SC2-NetCore — Reporte de Auditoría Técnica: Fase 1 (PoC "El Clon Espejo" Local)

**Proyecto:** SC2-NetCore (Motor Multijugador Multiplataforma para Survivalcraft 2 / SC-API 1.8 y 1.9)  
**Fecha:** 2026-11-08  
**Autor:** Ingeniero Principal de Sistemas  
**Estado:** Fase 1 Completada con Éxito (Zero-Copy FFI, Lock-Free Memory Bridge y Tests al 100%)

---

## 1. Árbol de Archivos Generados

Estructura completa de código nativo, puente gestionado y binarios generados en el espacio de trabajo:

```text
sc2-rust-mp/
├── csharp_bridge/
│   └── NativeBridge.cs                      # Puente C# P/Invoke ultradelgado (90 líneas)
├── reports/
│   └── PHASE_1_REPORT.md                    # Reporte de auditoría técnica y contratos FFI
└── rust_core/
    ├── Cargo.lock
    ├── Cargo.toml                           # Configuración cdylib + rlib, deps ligeras
    ├── src/
    │   ├── ffi_types.rs                     # Structs #[repr(C)] alineados (24B y 16B)
    │   └── lib.rs                           # FFI ABI, validación defensiva, estado lock-free
    ├── tests/
    │   └── ffi_integration_tests.rs         # Simulación de ciclo FFI a 60 FPS
    └── target/
        └── release/
            ├── sc_net_core.dll              # Binario nativo Windows x86_64 (129,536 bytes)
            ├── sc_net_core.dll.lib          # Biblioteca de importación MSVC (2,194 bytes)
            └── libsc_net_core.rlib          # Biblioteca estática Rust (156,990 bytes)
```

### Binarios Compilados (Release)
- **Biblioteca Dinámica (`cdylib`):** `rust_core/target/release/sc_net_core.dll` — **129,536 bytes (~126.5 KB)**
- **Biblioteca Estática (`rlib`):** `rust_core/target/release/libsc_net_core.rlib` — **156,990 bytes (~153.3 KB)**
- **C# Bridge:** `csharp_bridge/NativeBridge.cs` — **90 líneas** (cumple estrictamente el límite de < 100 líneas).

---

## 2. Auditoría de Memoria FFI (Tabla de Offsets)

Se verificó matemáticamente y mediante pruebas en tiempo de ejecución tanto en Rust (`std::mem::size_of`, `std::mem::align_of`, `core::mem::offset_of!`) como en el runtime de .NET (`Marshal.SizeOf`, `Marshal.OffsetOf`).

Ambos entornos presentan paridad binaria exacta sin padding implícito (`0 padding bytes`).

### 2.1. Estructura `PlayerStateFFI`
- **Tamaño Total:** **24 bytes**
- **Alineación:** **4 bytes**
- **Atributos:** Rust `#[repr(C)]`, C# `[StructLayout(LayoutKind.Sequential, Pack = 1)]`

| Campo | Tipo Rust | Tipo C# | Tamaño (Bytes) | Offset Rust | Offset C# | Propósito |
|---|---|---|---|---|---|---|
| `player_id` / `PlayerId` | `u8` | `byte` | 1 | **0** | **0** | ID de entidad (0 = local) |
| `action_flags` / `ActionFlags` | `u8` | `byte` | 1 | **1** | **1** | Bitmask de acciones (salto, agachado, ataque) |
| `padding` / `Padding` | `u16` | `ushort` | 2 | **2** | **2** | Padding explícito para alinear floats a 4 bytes |
| `pos_x` / `PosX` | `f32` | `float` | 4 | **4** | **4** | Posición en coordenada X del mundo |
| `pos_y` / `PosY` | `f32` | `float` | 4 | **8** | **8** | Posición en coordenada Y (altura) |
| `pos_z` / `PosZ` | `f32` | `float` | 4 | **12** | **12** | Posición en coordenada Z del mundo |
| `yaw` / `Yaw` | `f32` | `float` | 4 | **16** | **16** | Rotación horizontal (radianes/grados) |
| `pitch` / `Pitch` | `f32` | `float` | 4 | **20** | **20** | Elevación vertical de la mirada |

> **Garantía Zero-Copy:** La presencia del campo explícito `padding: u16` garantiza que `pos_x` comience exactamente en el byte 4, satisfaciendo la alineación natural de los números en coma flotante IEEE 754 de 32 bits en arquitecturas x86_64 y ARM64 sin requerir relleno artificial del compilador.

---

### 2.2. Estructura `BlockChangeFFI`
- **Tamaño Total:** **16 bytes**
- **Alineación:** **4 bytes**
- **Atributos:** Rust `#[repr(C)]`, C# `[StructLayout(LayoutKind.Sequential, Pack = 1)]`

| Campo | Tipo Rust | Tipo C# | Tamaño (Bytes) | Offset Rust | Offset C# | Propósito |
|---|---|---|---|---|---|---|
| `x` / `X` | `i32` | `int` | 4 | **0** | **0** | Coordenada entera X del bloque |
| `y` / `Y` | `i32` | `int` | 4 | **4** | **4** | Coordenada entera Y (0..255) |
| `z` / `Z` | `i32` | `int` | 4 | **8** | **8** | Coordenada entera Z del bloque |
| `cell_value` / `CellValue` | `i32` | `int` | 4 | **12** | **12** | Valor de celda nativo de SC2 (BlockIndex + datos) |

---

## 3. Contratos FFI Expuestos

### 3.1. Firmas en Rust (`rust_core/src/lib.rs`)

```rust
/// Inicializa el runtime nativo de SC2-NetCore y los canales lock-free.
/// Retorna 0 (SC_NET_OK) en caso de éxito.
#[no_mangle]
pub extern "C" fn sc_rust_init() -> i32;

/// Sincronización de cuadro llamada en cada Update(dt) de Survivalcraft 2.
/// - local_player: Puntero de solo lectura al estado del jugador local.
/// - remote_players_out: Puntero al buffer de salida preasignado en C#.
/// - max_remotes: Capacidad máxima del buffer (usize = nuint en C#).
/// Retorna el número de jugadores remotos poblados.
#[no_mangle]
pub unsafe extern "C" fn sc_rust_sync_tick(
    local_player: *const PlayerStateFFI,
    remote_players_out: *mut PlayerStateFFI,
    max_remotes: usize,
) -> usize;

/// Cierre limpio y liberación de recursos de memoria y canales.
#[no_mangle]
pub extern "C" fn sc_rust_shutdown();
```

### 3.2. Firmas en C# (`csharp_bridge/NativeBridge.cs`)

```csharp
public static unsafe class NativeBridge
{
    // Se declara sin extensión para que el CLR resuelva sc_net_core.dll (Windows) o libsc_net_core.so (Android)
    private const string DllName = "sc_net_core";

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int sc_rust_init();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint sc_rust_sync_tick(
        PlayerStateFFI* localPlayer,
        PlayerStateFFI* remotePlayersOut,
        nuint maxRemotes
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void sc_rust_shutdown();
}
```

### 3.3. Garantías de Seguridad y Rendimiento
1. **Defensa en Profundidad:** `sc_rust_sync_tick` verifica explícitamente punteros nulos (`is_null()`), alineación de memoria (`ptr % align == 0`), estado inicializado mediante operaciones atómicas con ordenamiento `Acquire`, y capacidad del buffer (`max_remotes > 0`).
2. **Cero Bloqueos en el Render Thread:** No se usan Mutex pesados ni llamadas a socket síncronas en el tick. El estado local se despacha a un buffer lock-free acotado mediante `crossbeam_channel::try_send()`.
3. **Cero Alojamientos en el Bucle de Juego:** En el lado de C#, el buffer `RemotePlayers` está preasignado en memoria heap administrada y se pasa a Rust usando punteros fijos (`fixed`), evitando trabajo para el recolector de basura (GC gen 0).

---

## 4. Log de Compilación y Tests

Salida literal de la ejecución de `cargo test`:

```text
PS %USERPROFILE%\Documents\Programacion\sc2-rust-mp> cargo test --manifest-path rust_core/Cargo.toml
   Compiling sc_net_core v0.1.0 (rust_core)
    Finished `test` profile [unoptimized + debuginfo] target(s) in 0.69s
     Running unittests src\lib.rs (rust_core\target\debug\deps\sc_net_core-6f5ff273ea946256.exe)

running 3 tests
test ffi_types::tests::test_block_change_ffi_layout ... ok
test ffi_types::tests::test_bytemuck_cast_safety ... ok
test ffi_types::tests::test_player_state_ffi_layout ... ok

test result: ok. 3 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s

     Running tests\ffi_integration_tests.rs (rust_core\target\debug\deps\ffi_integration_tests-27c38058b7630988.exe)

running 3 tests
test test_60fps_simulation_mirror_clone_and_memory_stability ... ok
test test_ffi_null_and_bounds_safety ... ok
test test_ffi_init_and_shutdown_cycle ... ok

test result: ok. 3 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s

   Doc-tests sc_net_core

running 0 tests

test result: ok. 0 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s
```

---

## 5. Pendientes / Puntos de Enganche para Fase 2

Para avanzar a la **Fase 2 (Inyección de Entidades y Transporte UDP/QUIC)**, el puente C# necesitará interactuar con los siguientes subsistemas y componentes de la API de Survivalcraft 2:

### 1. `SubsystemPlayers` y `PlayerData`
- **Punto de Enganche:** En `Load(ValuesDictionary valuesDictionary)` del subsistema puente:
  ```csharp
  m_subsystemPlayers = Project.FindSubsystem<SubsystemPlayers>(throwOnError: true);
  ```
- **Uso:** Obtener el jugador activo mediante `m_subsystemPlayers.PlayersData[0].ComponentPlayer`.

### 2. `ComponentPlayer` y Componentes Asociados
- **`ComponentBody`:**
  - Extraer posición real en cada frame: `Vector3 pos = componentPlayer.ComponentBody.Position;` (`PosX = pos.X`, `PosY = pos.Y`, `PosZ = pos.Z`).
  - Extraer rotación horizontal y elevación de la cámara: `componentPlayer.ComponentBody.Rotation` o `componentPlayer.ComponentCreatureModel.EyeRotation`.
- **`ComponentLocomotion`:**
  - Mapear el estado físico del jugador a la máscara `ActionFlags`:
    - Bit 0: `IsJumping` / `IsFalling`
    - Bit 1: `IsSneaking`
    - Bit 2: Ataque / Minado activo
    - Bit 3: Nadando / En agua

### 3. Inyección y Renderizado del Clon Espejo en el Mundo de SC2
- **`SubsystemBodies` y Plantilla de Entidad:**
  - Para renderizar el clon remoto sin duplicar la lógica de input del jugador local, se instanciará una entidad basada en una plantilla simplificada (`RemotePlayer.xml` o clon de criatura humana) sin componentes de control directo por usuario (`ComponentInput`).
  - En cada `Update(float dt)`, iterar sobre `RemotePlayers[0..RemotePlayerCount]` y sincronizar la posición (`ComponentBody.Position`) y rotación (`ComponentBody.Rotation`) de la entidad marioneta.

### 4. `SubsystemTerrain` (Para `BlockChangeFFI`)
- **Punto de Enganche:** Interceptar o emitir cambios de bloques:
  - Leer bloques: `m_subsystemTerrain.Terrain.GetCellValue(x, y, z)`
  - Escribir bloques remotos: `m_subsystemTerrain.ChangeCell(x, y, z, cellValue)`

### 5. Motor de Red en Rust (Background UDP Loop)
- Configurar un hilo de fondo dedicado en Rust que consuma de `CoreState.player_sender` y envíe datagramas UDP binarios empaquetados hacia el servidor remoto, así como un bucle de recepción que deserialice datagramas en `remote_players_out`.
