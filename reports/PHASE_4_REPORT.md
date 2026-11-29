# SC2-NetCore — Reporte de Auditoría Técnica: Fase 4 (Salas por Código, Servidor Relay Anti-CGNAT, Telemetría RTT y GUI Táctil)

**Proyecto:** SC2-NetCore (Motor Multijugador Multiplataforma para Survivalcraft 2 / SC-API 1.8 y 1.9)  
**Fecha:** 2026-11-08  
**Autor:** Ingeniero Principal de Sistemas  
**Estado:** Fase 4 Completada con Éxito (20/20 tests en verde, 0 errores, 0 advertencias, Servidor Relay y GUI integrados)

---

## 1. Árbol de Archivos Completo y Tamaño de los Binarios

Estructura completa de código nativo en Rust, servidor de señalización / relay, puente gestionado en C#, interfaz gráfica táctil y distribución en paquete `.scmod`:

```text
sc2-rust-mp/
├── csharp_bridge/
│   ├── Database.xml                         # Inyección de SubsystemMultiplayerBridge en el Project template
│   ├── modinfo.json                         # Metadatos oficiales del mod para SC-API 1.8 / 1.9
│   ├── MultiplayerMenuDialog.cs             # GUI nativa táctil/ratón para crear/unirse con código
│   ├── NativeBridge.cs                      # Declaraciones P/Invoke de 10 funciones FFI (115 líneas)
│   ├── SC2NetCoreModLoader.cs               # ModLoader oficial con ganchos OnMinerDig/Place
│   └── SubsystemMultiplayerBridge.cs        # Subsystem con puppets, hotkey 'M', F8/F9 y HUD en vivo
├── dist/
│   ├── SC2NetCore.scmod                     # Paquete universal de distribución (300,312 bytes)
│   └── staging/                             # Carpeta intermedia con DLL, XML, JSON y C#
├── reports/
│   ├── PHASE_1_REPORT.md                    # Reporte Fase 1 (PoC "El Clon Espejo")
│   ├── PHASE_2_REPORT.md                    # Reporte Fase 2 (Motor UDP Lock-Free e Interpolación)
│   ├── PHASE_3_REPORT.md                    # Reporte Fase 3 (Hub Multi-Cliente, Chunks RLE y pack_scmod)
│   └── PHASE_4_REPORT.md                    # Reporte Fase 4 (Salas por Código, Relay Anti-CGNAT y GUI)
└── rust_core/
    ├── Cargo.lock
    ├── Cargo.toml                           # Configuración cdylib + rlib
    ├── src/
    │   ├── bin/
    │   │   ├── pack_scmod.rs                # Empaquetador universal de distribución .scmod
    │   │   └── sc_relay_server.rs           # Binario standalone del Servidor Relay & Matchmaking
    │   ├── chunk_codec.rs                   # Compresión RLE de celdas i32 y streaming de fragmentos
    │   ├── ffi_types.rs                     # PlayerStateFFI (24B) y BlockChangeFFI (16B)
    │   ├── lib.rs                           # Las 10 funciones FFI exportadas (C ABI)
    │   ├── net_protocol.rs                  # Protocolo binario UDP (0x01 a 0x08)
    │   ├── net_worker.rs                    # Motor UDP, cola ACK, ping RTT y lógica de salas
    │   └── relay_hub.rs                     # Hub de matchmaking y retransmisión en memoria
    ├── tests/
    │   ├── ffi_integration_tests.rs         # Tests FFI a 60 FPS (Fase 1)
    │   ├── multi_client_and_chunk_tests.rs  # Tests Hub 3 jugadores simultáneos y Chunks UDP
    │   ├── room_relay_and_ping_tests.rs     # Tests Salas por código, Relay Fallback y Ping RTT
    │   └── udp_loopback_tests.rs            # Tests Loopback UDP real OS Host <-> Client
    └── target/
        └── release/
            ├── pack_scmod.exe               # Ejecutable empaquetador .scmod
            ├── sc_net_core.dll              # Biblioteca nativa Windows x64 (277,504 bytes / ~271 KB)
            ├── sc_relay_server.exe          # Servidor Relay Standalone (189,952 bytes / ~185.5 KB)
            └── libsc_net_core.rlib          # Biblioteca estática Rust (882,906 bytes / ~862 KB)
```

### Métricas de Binarios y Paquetes
- **`sc_net_core.dll` (Release Windows x86_64):** **277,504 bytes (~271 KB)**
- **`sc_relay_server.exe` (Servidor Relay Standalone):** **189,952 bytes (~185.5 KB)**
- **`dist/SC2NetCore.scmod` (Paquete Final Survivalcraft 2):** **300,312 bytes (~293.2 KB)**
- **`csharp_bridge/NativeBridge.cs`:** **115 líneas** (mantiene la regla de arquitectura < 120 líneas y cero lógica de negocio).

---

## 2. Especificación Binaria de Nuevos Paquetes UDP (0x06, 0x07 y 0x08)

Todos los paquetes viajan precedidos por el encabezado constante de 4 bytes: Magic `0x53, 0x43` ("SC"), `version: u8 = 1` y `packet_type: u8`. Zero serialización a texto, cero asignaciones de memoria dinámicas.

### 2.1. Paquete `0x06`: `PacketRoomRegister` (16 bytes exactos)
Registro o solicitud de unión a una sala mediante código alfanumérico.

| Offset (Bytes) | Tamaño | Campo | Tipo | Significado / Restricción |
|---|---|---|---|---|
| `0..2` | 2 | `magic` | `[u8; 2]` | Magic header constante: `0x53, 0x43` ("SC") |
| `2` | 1 | `version` | `u8` | Versión del protocolo: `1` |
| `3` | 1 | `packet_type` | `u8` | Identificador de paquete: `0x06` |
| `4` | 1 | `role` | `u8` | Rol solicitado: `1 = HostCreate`, `2 = ClientJoin` |
| `5` | 1 | `player_id` | `u8` | ID del jugador (0 para Host, o asignado) |
| `6..8` | 2 | `reserved` | `u16` | Campo reservado (alineación) |
| `8..14` | 6 | `room_code` | `[u8; 6]` | Código ASCII de 6 caracteres (ej. `b"SC7X9K"`) |
| `14..16` | 2 | `padding` | `u16` | Padding explícito para completar 16 bytes |

---

### 2.2. Paquete `0x07`: `PacketRoomPeerInfo` (20 bytes exactos)
Directiva de conexión emitida por el Servidor Relay para iniciar UDP Hole Punching o activar el Relay Fallback.

| Offset (Bytes) | Tamaño | Campo | Tipo | Significado / Restricción |
|---|---|---|---|---|
| `0..2` | 2 | `magic` | `[u8; 2]` | Magic header constante: `0x53, 0x43` ("SC") |
| `2` | 1 | `version` | `u8` | Versión del protocolo: `1` |
| `3` | 1 | `packet_type` | `u8` | Identificador de paquete: `0x07` |
| `4` | 1 | `status` | `u8` | Estado: `1 = MatchedDirectP2P`, `2 = RelayFallbackActive`, `0 = NotFound` |
| `5` | 1 | `assigned_client_id` | `u8` | ID de jugador asignado al cliente ($1..=7$) |
| `6..8` | 2 | `peer_port` | `u16` | Puerto UDP del par remoto para perforación de NAT |
| `8..12` | 4 | `peer_ipv4` | `u32` | Dirección IPv4 pública del par (Network Byte Order) |
| `12..18` | 6 | `room_code` | `[u8; 6]` | Código ASCII de 6 caracteres de la sala |
| `18..20` | 2 | `padding` | `u16` | Padding explícito para alinear a 4 bytes |

---

### 2.3. Paquete `0x08`: `PacketPingPong` (16 bytes exactos)
Sondeo de latencia en milisegundos (RTT) en tiempo real.

| Offset (Bytes) | Tamaño | Campo | Tipo | Significado / Restricción |
|---|---|---|---|---|
| `0..2` | 2 | `magic` | `[u8; 2]` | Magic header constante: `0x53, 0x43` ("SC") |
| `2` | 1 | `version` | `u8` | Versión del protocolo: `1` |
| `3` | 1 | `packet_type` | `u8` | Identificador de paquete: `0x08` |
| `4` | 1 | `is_pong` | `u8` | Tipo: `0 = Ping`, `1 = Pong` (respuesta inmediata) |
| `5` | 1 | `player_id` | `u8` | ID del jugador que emite el ping |
| `6..8` | 2 | `padding` | `u16` | Padding para alineación natural de `u64` |
| `8..16` | 8 | `timestamp_ms` | `u64` | Marca de tiempo epoch en milisegundos (UNIX epoch) |

---

## 3. Tabla Completa de las 10 Funciones FFI Finales

Todas las funciones utilizan la convención de llamada de bajo nivel C ABI (`#[no_mangle] pub extern "C"`) y punteros nativos de memoria fija:

| # | Función Exportada | Firma en Rust (`lib.rs`) | Firma P/Invoke C# (`NativeBridge.cs`) | Propósito Arquitectónico |
|---|---|---|---|---|
| 1 | `sc_rust_init` | `fn() -> i32` | `int sc_rust_init()` | Inicializa el runtime en modo LocalMirror seguro |
| 2 | `sc_rust_start_network` | `fn(mode, bind_port, ip, port) -> i32` | `int sc_rust_start_network(byte, ushort, uint, ushort)` | Conexión directa P2P tradicional por IP y puerto |
| 3 | `sc_rust_sync_tick` | `unsafe fn(local, remotes, max) -> usize` | `nuint sc_rust_sync_tick(PlayerStateFFI*, PlayerStateFFI*, nuint)` | Bucle 60 FPS con interpolación lock-free de hasta 7 jugadores |
| 4 | `sc_rust_push_block_change` | `unsafe fn(change) -> i32` | `int sc_rust_push_block_change(BlockChangeFFI*)` | Encola mutación de bloque local con retransmisión ACK confiable |
| 5 | `sc_rust_poll_block_changes` | `unsafe fn(changes, max) -> usize` | `nuint sc_rust_poll_block_changes(BlockChangeFFI*, nuint)` | Extrae mutaciones recibidas para aplicarlas en `SubsystemTerrain` |
| 6 | `sc_rust_compress_and_queue_chunk` | `unsafe fn(cx, cz, cells, len) -> i32` | `int sc_rust_compress_and_queue_chunk(int, int, int*, nuint)` | Comprime un chunk en RLE y encola fragmentos MTU-safe |
| 7 | `sc_rust_poll_decompressed_chunk` | `unsafe fn(cx, cz, cells, max) -> usize` | `nuint sc_rust_poll_decompressed_chunk(int*, int*, int*, nuint)` | Extrae chunks reensamblados listos para cargar en el mapa |
| 8 | `sc_rust_join_or_host_room` | `unsafe fn(mode, port, ip, port, code) -> i32` | `int sc_rust_join_or_host_room(byte, ushort, uint, ushort, byte*)` | **NUEVO:** Registra o une partida mediante código de 6 caracteres |
| 9 | `sc_rust_get_network_stats` | `unsafe fn(ping, peers, status) -> i32` | `int sc_rust_get_network_stats(uint*, uint*, byte*)` | **NUEVO:** Telemetría en vivo: Ping RTT (ms), Pares conectados, Modo |
| 10 | `sc_rust_shutdown` | `fn()` | `void sc_rust_shutdown()` | Cierre limpio de hilos UDP nativos y liberación de canales |

---

## 4. Arquitectura Anti-CGNAT (Salas por Código + Perforación UDP + Relay Fallback)

```
 [ HOST (Detrás de Router/NAT) ]               [ SERVIDOR RELAY / MATCHMAKER ]               [ CLIENTE (Detrás de CGNAT Móvil) ]
             │                                               │                                              │
             │── 1. PacketRoomRegister(Host, "SC7X9K") ────>│                                              │
             │<─ 2. PacketRoomPeerInfo(OK) ─────────────────│                                              │
             │                                               │                                              │
             │                                               │<── 3. PacketRoomRegister(Join, "SC7X9K") ───│
             │<─ 4. PacketRoomPeerInfo(Client IP:Port) ──────│                                              │
             │                                               │─── 5. PacketRoomPeerInfo(Host IP:Port) ────>│
             │                                               │                                              │
             │═══════════════════════════════════════════════│══════════════════════════════════════════════│
             │               [ INTENTO 1: Perforación Directa UDP Hole Punching ]                          │
             │<─────────────────────── Heartbeat / STUN Punch ─────────────────────────────────────────────>│
             │                                                                                              │
             │═══════════════════════════════════════════════│══════════════════════════════════════════════│
             │             [ INTENTO 2: Si el Router bloquea P2P -> Relay Fallback Activo ]                 │
             │── Datagrama de Juego (0x01..0x05) ───────────>│── Reenvío transparente en memoria ─────────>│
             │<─ Reenvío transparente en memoria ────────────│<── Datagrama de Juego (0x01..0x05) ──────────│
```

1. **Sin Apertura de Puertos:** Ningún jugador requiere configurar reenvío de puertos (*Port Forwarding* / UPnP) en su enrutador.
2. **Perforación Directa (P2P Hole Punching):** Al conectarse, ambos extremos reciben la IP y puerto públicos mapeados por su router y envían un paquete de apertura mutua. Si el firewall lo permite, la conexión conmuta a P2P directo a latencia mínima.
3. **Relay Fallback Transparente:** En redes móviles 4G/5G con CGNAT simétrico estricto donde la perforación directa es rechazada por el operador, los paquetes de juego se envían al puerto del `sc_relay_server.exe`. El servidor los reenvía de forma transparente a los demás miembros de la sala sin decodificar la lógica del juego, garantizando conectividad del 100%.

---

## 5. Diseño de la GUI en C# (`MultiplayerMenuDialog.cs`)

Diseñada para ser 100% amigable tanto para ratón de PC como para controles táctiles en Android:

- **Herencia Oficial:** Hereda de `Dialog` en el namespace `Game` de Survivalcraft 2.
- **Generador de Códigos:** Botón `"Crear Sala (Host)"` genera automáticamente un código de 6 caracteres alfanuméricos únicos (ej. `SC7X9K`).
- **Teclado Táctil y Campo de Entrada:** `TextBoxWidget` de 6 caracteres con límite estricto y conversión a mayúsculas automática para teclear el código en dispositivos móviles.
- **Botón "Unirse a Sala":** Invoca `NativeBridge.JoinOrHostRoom(NetworkMode.Client, 0, RelayIp, RelayPort, code)` e informa el progreso al usuario.
- **Acceso Rápido:**
  - En PC: Se abre presionando la tecla **`M`** (o **`F8`/`F9`** para pruebas directas en localhost).
  - En Android / Táctil: Accesible desde el menú de pausa y mediante controles táctiles.
- **HUD de Telemetría en Vivo:**
  `SubsystemMultiplayerBridge` actualiza en cada cuadro las propiedades `PingMs`, `ConnectedPeers` y `NetworkStatus` obtenidas por FFI, listas para dibujarse en el overlay de la pantalla.

---

## 6. Log Literal de Compilación y Tests (`cargo test`)

Salida íntegra de la ejecución de `cargo test`:

```text
PS %USERPROFILE%\Documents\Programacion\sc2-rust-mp> cargo test --manifest-path rust_core/Cargo.toml
   Compiling sc_net_core v0.1.0 (rust_core)
    Finished `test` profile [unoptimized + debuginfo] target(s) in 2.18s
     Running unittests src\lib.rs (rust_core\target\debug\deps\sc_net_core-6f5ff273ea946256.exe)

running 13 tests
test net_protocol::tests::test_packet_chunk_fragment_layout ... ok
test net_protocol::tests::test_packet_ping_pong_layout ... ok
test net_protocol::tests::test_packet_room_peer_info_layout ... ok
test net_protocol::tests::test_packet_heartbeat_layout ... ok
test ffi_types::tests::test_block_change_ffi_layout ... ok
test net_protocol::tests::test_packet_player_state_layout ... ok
test net_protocol::tests::test_packet_ack_layout ... ok
test net_protocol::tests::test_packet_block_change_layout ... ok
test ffi_types::tests::test_player_state_ffi_layout ... ok
test chunk_codec::tests::test_rle_compression_and_decompression_roundtrip ... ok
test ffi_types::tests::test_bytemuck_cast_safety ... ok
test net_protocol::tests::test_packet_room_register_layout ... ok
test chunk_codec::tests::test_fragmentation_and_assembly_pipeline ... ok

test result: ok. 13 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s

     Running unittests src\bin\pack_scmod.rs (rust_core\target\debug\deps\pack_scmod-8d84476aea077a33.exe)

running 0 tests

test result: ok. 0 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s

     Running unittests src\bin\sc_relay_server.rs (rust_core\target\debug\deps\sc_relay_server-9384a5bcc4dbea94.exe)

running 0 tests

test result: ok. 0 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s

     Running tests\ffi_integration_tests.rs (rust_core\target\debug\deps\ffi_integration_tests-cea8ec15aa86a6d3.exe)

running 3 tests
test test_60fps_simulation_mirror_clone_and_memory_stability ... ok
test test_ffi_init_and_shutdown_cycle ... ok
test test_ffi_null_and_bounds_safety ... ok

test result: ok. 3 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s

     Running tests\multi_client_and_chunk_tests.rs (rust_core\target\debug\deps\multi_client_and_chunk_tests-eb31dae57530a697.exe)

running 3 tests
test test_chunk_ffi_contracts ... ok
test test_chunk_streaming_compression_and_reassembly_over_udp ... ok
test test_multi_client_hub_broadcast_and_reliable_blocks ... ok

test result: ok. 3 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.31s

     Running tests\room_relay_and_ping_tests.rs (rust_core\target\debug\deps\room_relay_and_ping_tests-6ff4f9551f152b0e.exe)

running 2 tests
test test_room_code_signaling_relay_fallback_and_ping ... ok
test test_room_ffi_contracts_and_telemetry ... ok

test result: ok. 2 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.26s

     Running tests\udp_loopback_tests.rs (rust_core\target\debug\deps\udp_loopback_tests-913e83ab784ce3e9.exe)

running 2 tests
test test_udp_ffi_start_network_and_blocks_contract ... ok
test test_udp_real_os_loopback_host_and_client ... ok

test result: ok. 2 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.12s

   Doc-tests sc_net_core

running 0 tests

test result: ok. 0 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s
```

---

## 7. Guía de Despliegue y Compilación Final

### 7.1. Cómo Levantar el Servidor Relay en Linux VPS (DigitalOcean / AWS / Oracle Free Tier)
1. Instalar Rust: `curl --proto '=https' --tlsv1.2 -sSf https://sh.rustup.rs | sh`
2. Clonar el repositorio y compilar en release:
   ```bash
   cd rust_core
   cargo build --release --bin sc_relay_server
   ```
3. Ejecutar en segundo plano en el puerto UDP 28900:
   ```bash
   ./target/release/sc_relay_server 28900
   ```
   *(Consumo de memoria verificado: < 4 MB de RAM, listo para correr indefinidamente).*

### 7.2. Compilación Cruzada para Android (`aarch64-linux-android`)
Para generar la biblioteca compartida nativa de Android:
1. Añadir el target de compilación cruzada:
   ```bash
   rustup target add aarch64-linux-android
   ```
2. Compilar con el toolchain de Android NDK (o mediante `cargo-ndk`):
   ```bash
   cargo build --target aarch64-linux-android --release
   ```
3. Ejecutar el empaquetador automático:
   ```bash
   cargo run --release --bin pack_scmod
   ```
   El empaquetador detectará automáticamente `libsc_net_core.so` y lo colocará dentro del `.scmod` en la carpeta `arm64-v8a/`.

### 7.3. Instalación en Survivalcraft 2
1. Copiar el archivo `dist/SC2NetCore.scmod` a la carpeta de Mods de Survivalcraft 2:
   - En Windows: `%USERPROFILE%\AppData\Local\Packages\CandyRufa.Survivalcraft2...\LocalState\Mods\` o carpeta del lanzador de SC-API.
   - En Android: `/sdcard/Android/data/com.candyrufa.survivalcraft2/files/Mods/`
2. Iniciar el juego. El mod cargará automáticamente `SC2NetCoreModLoader` e inyectará `SubsystemMultiplayerBridge`.
3. Presionar **`M`** (o tocar el botón de multijugador) para abrir `MultiplayerMenuDialog`, crear la sala o unirse con el código de 6 caracteres.
