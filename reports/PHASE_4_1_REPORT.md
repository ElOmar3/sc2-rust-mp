# SC2-NetCore — Reporte de Auditoría Técnica: Fase 4.1 (Integración Playit.gg, Resolución DNS y Smart Codes de 48 Bits)

**Proyecto:** SC2-NetCore (Motor Multijugador Multiplataforma para Survivalcraft 2 / SC-API 1.8 y 1.9)  
**Fecha:** 2026-11-08  
**Autor:** Ingeniero Principal de Sistemas  
**Estado:** Fase 4.1 Completada con Éxito (32/32 tests en verde, 0 errores, 0 advertencias, Integración Nativa con Playit.gg, Resolución DNS y Smart Codes)

---

## 1. Árbol de Archivos Actualizado y Tamaño de los Binarios

Estructura de archivos nativos en Rust, puente C# y paquete de distribución `.scmod`:

```text
sc2-rust-mp/
├── csharp_bridge/
│   ├── Database.xml                         # Inyección de SubsystemMultiplayerBridge en el Project template
│   ├── modinfo.json                         # Metadatos oficiales del mod para SC-API 1.8 / 1.9
│   ├── MultiplayerMenuDialog.cs             # GUI táctil/ratón: Salas Relay + Modo Playit.gg (Smart Codes)
│   ├── NativeBridge.cs                      # 12 funciones FFI P/Invoke + wrappers seguros de alto rendimiento
│   ├── SC2NetCoreModLoader.cs               # ModLoader oficial con ganchos OnMinerDig/Place
│   └── SubsystemMultiplayerBridge.cs        # Subsystem con puppets, hotkeys 'M', F8/F9/F10 y telemetría
├── dist/
│   ├── SC2NetCore.scmod                     # Paquete universal de distribución (324,329 bytes)
│   └── staging/                             # Carpeta de ensamble temporal (.dll, .xml, .json, .cs)
├── reports/
│   ├── PHASE_1_REPORT.md                    # Reporte Fase 1 (PoC "El Clon Espejo")
│   ├── PHASE_2_REPORT.md                    # Reporte Fase 2 (Motor UDP Lock-Free e Interpolación)
│   ├── PHASE_3_REPORT.md                    # Reporte Fase 3 (Hub Multi-Cliente, Chunks RLE y pack_scmod)
│   ├── PHASE_4_REPORT.md                    # Reporte Fase 4 (Salas por Código, Relay Anti-CGNAT y GUI)
│   └── PHASE_4_1_REPORT.md                  # Reporte Fase 4.1 (Túneles Playit.gg, DNS y Smart Codes)
└── rust_core/
    ├── Cargo.lock
    ├── Cargo.toml                           # Crate cdylib + rlib
    ├── src/
    │   ├── bin/
    │   │   ├── pack_scmod.rs                # Empaquetador automático .scmod
    │   │   └── sc_relay_server.rs           # Servidor Relay Anti-CGNAT independiente
    │   ├── chunk_codec.rs                   # Compresor RLE determinista y fragmentador MTU
    │   ├── ffi_types.rs                     # PlayerStateFFI (24B) y BlockChangeFFI (16B)
    │   ├── lib.rs                           # 12 funciones FFI C ABI exportadas
    │   ├── net_protocol.rs                  # Protocolo binario UDP (0x01 a 0x08)
    │   ├── net_worker.rs                    # Motor UDP, cola ACK, ping RTT y lógica de salas
    │   ├── playit_support.rs                # Resolvedor DNS/IP, Codec Playit Smart Code (48 bits)
    │   └── relay_hub.rs                     # Hub de enrutamiento zero-copy en memoria
    ├── tests/
    │   ├── ffi_integration_tests.rs         # Tests FFI a 60 FPS (Fase 1)
    │   ├── multi_client_and_chunk_tests.rs  # Tests Hub 3 jugadores simultáneos y Chunks UDP
    │   ├── playit_tunnel_tests.rs           # Tests Integración Playit.gg, Smart Code y UDP Real
    │   ├── room_relay_and_ping_tests.rs     # Tests Salas por código, Relay Fallback y Ping RTT
    │   └── udp_loopback_tests.rs            # Tests Loopback UDP real OS Host <-> Client
    └── target/
        └── release/
            ├── sc_net_core.dll              # 295,424 bytes (~288.5 KB)
            ├── sc_relay_server.exe          # 189,440 bytes (~185.0 KB)
            └── pack_scmod.exe               # 187,392 bytes (~183.0 KB)
```

### Métricas de Distribución:
- **`sc_net_core.dll` (Windows x86_64 Release):** 295,424 bytes.
- **`dist/SC2NetCore.scmod` (Paquete ZIP Oficial):** 324,329 bytes.

---

## 2. Especificación del Algoritmo "Playit Smart Code" (48 Bits) y Resolución DNS

### 2.1. El Reto de Entrada en Dispositivos Móviles (Android Touch)
Cuando un jugador crea un túnel UDP con [playit.gg](https://playit.gg), se le asigna un endpoint público como:
- `147.185.221.20:54321` (Dirección IPv4 + Puerto)
- `auto.at.ply.gg:54321` (Dominio Anycast Playit + Puerto)

Teclear direcciones largas con puntos y dos puntos en teclados táctiles de pantallas móviles resulta propenso a errores y frustrante para los usuarios. Para solucionar esto sin depender de servidores web HTTP externos, diseñamos el **Playit Smart Code**: un codificador reversible determinista y sin pérdidas de 48 bits.

### 2.2. Anatomía de los 48 Bits
Una dirección de red IPv4 y un puerto UDP constan exactamente de 6 bytes (48 bits):
- **IPv4:** 4 octetos (`[b0, b1, b2, b3]`) = 32 bits.
- **Puerto UDP:** Entero de 16 bits sin signo en orden de red Big-Endian (`[p0, p1]`) = 16 bits.
- **Total:** 48 bits exactos (6 bytes).

```text
+-------------------+-------------------+-------------------+-------------------+-------------------+-------------------+
|  IPv4 Byte 0 (8b) |  IPv4 Byte 1 (8b) |  IPv4 Byte 2 (8b) |  IPv4 Byte 3 (8b) | Port Byte 0 (MSB) | Port Byte 1 (LSB) |
+-------------------+-------------------+-------------------+-------------------+-------------------+-------------------+
|        147        |        185        |        221        |        20         |        212        |        49         |
|       0x93        |       0xB9        |       0xDD        |       0x14        |       0xD4        |       0x31        |
+-------------------+-------------------+-------------------+-------------------+-------------------+-------------------+
                                                                                     |
                                                 Base16 Uppercase + Prefijo "PLY-"  |
                                                                                     v
                                                                           PLY-93B9DD14D431
                                                                         (16 Caracteres ASCII)
```

### 2.3. Ejemplo Matemático Canónico
- **Endpoint:** `147.185.221.20:54321`
  - $147 = \text{0x93}$
  - $185 = \text{0xB9}$
  - $221 = \text{0xDD}$
  - $20 = \text{0x14}$
  - $54321 = \text{0xD431}$ (Byte Alto: 212 = 0xD4, Byte Bajo: 49 = 0x31)
- **Representación Hexadecimal:** `93B9DD14D431` (12 caracteres).
- **Código Canónico Generado:** `PLY-93B9DD14D431` (16 caracteres).

### 2.4. Resolución DNS de Dominios (`resolve_playit_endpoint`)
Para dominios como `example.at.ply.gg:54321` o `localhost:28915`:
1. El resolvedor separa el nombre de host y el puerto. Si no se especifica puerto, asume por defecto `28910` (puerto estándar de Survivalcraft 2).
2. Se invoca `std::net::ToSocketAddrs`, el cual aprovecha el sistema de resolución DNS nativo del sistema operativo (Windows Winsock o Linux/Android `libc getaddrinfo`).
3. Filtra la primera dirección `SocketAddr::V4` resultante y la suministra directamente a `encode_socket_addr_to_smart_code`.
4. En caso de recibir directamente un Smart Code (`PLY-93B9DD14D431`), se decodifica en sub-microsegundos sin consultar la red DNS.

---

## 3. Tabla Completa de las 12 Funciones FFI Exportadas (`lib.rs` y `NativeBridge.cs`)

Todas las funciones utilizan la convención de llamada C estándar (`extern "C"`, `CallingConvention.Cdecl`), punteros crudos (`fixed`), estructuras con `#[repr(C)]` y están blindadas contra punteros nulos y desbordamiento de búferes:

| # | Función FFI (`lib.rs`) | Declaración en C# (`NativeBridge.cs`) | Propósito & Garantías de Rendimiento |
|---|---|---|---|
| 1 | `sc_rust_init() -> i32` | `int sc_rust_init()` | Inicializa el estado estático global del motor en modo LocalMirror seguro. |
| 2 | `sc_rust_start_network(mode, bind_port, ip_u32, port) -> i32` | `int sc_rust_start_network(byte, ushort, uint, ushort)` | Inicia socket UDP en hilo dedicado (Host o Cliente directo IP:Puerto). |
| 3 | `sc_rust_sync_tick(local, remotes_out, max) -> usize` | `nuint sc_rust_sync_tick(PlayerStateFFI*, PlayerStateFFI*, nuint)` | **Bucle principal de 60 FPS:** Transfiere estado local, muestrea interpolación suave a 60 FPS de jugadores remotos. Cero asignaciones de memoria. |
| 4 | `sc_rust_push_block_change(change) -> i32` | `int sc_rust_push_block_change(BlockChangeFFI*)` | Encola evento de minado/colocación de bloques con entrega confiable (ACK 0x04). |
| 5 | `sc_rust_poll_block_changes(out, max) -> usize` | `nuint sc_rust_poll_block_changes(BlockChangeFFI*, nuint)` | Extrae mutaciones de bloques remotas recibidas por la red para aplicar en `SubsystemTerrain`. |
| 6 | `sc_rust_compress_and_queue_chunk(x, z, ptr, len) -> i32` | `int sc_rust_compress_and_queue_chunk(int, int, int*, nuint)` | Comprime celdas de chunk (128 KB) mediante RLE puro y las fragmenta en paquetes de 1,042B (MTU-safe). |
| 7 | `sc_rust_poll_decompressed_chunk(x, z, out, max) -> usize` | `nuint sc_rust_poll_decompressed_chunk(int*, int*, int*, nuint)` | Extrae chunks remotos completamente reensamblados y descomprimidos en memoria. |
| 8 | `sc_rust_join_or_host_room(mode, port, relay_ip, relay_port, code) -> i32` | `int sc_rust_join_or_host_room(byte, ushort, uint, ushort, byte*)` | Conecta o aloja una sala mediante código de 6 letras a través del servidor Relay Anti-CGNAT. |
| 9 | `sc_rust_get_network_stats(ping, peers, status) -> i32` | `int sc_rust_get_network_stats(uint*, uint*, byte*)` | Telemetría en tiempo real: RTT de Ping en ms, peers conectados y estado de conexión. |
| **10** | `sc_rust_connect_playit(endpoint_ptr, len) -> i32` | `int sc_rust_connect_playit(byte*, nuint)` | **Nuevo en Fase 4.1:** Cliente se conecta vía Smart Code (`PLY-...`), IP directa o dominio `*.ply.gg`. |
| **11** | `sc_rust_generate_playit_code(endpoint_ptr, len, out, max) -> usize` | `nuint sc_rust_generate_playit_code(byte*, nuint, byte*, nuint)` | **Nuevo en Fase 4.1:** Inicia Host en puerto local 28910 y codifica el endpoint público de playit en Smart Code `PLY-...`. |
| 12 | `sc_rust_shutdown()` | `void sc_rust_shutdown()` | Cierra sockets, detiene hilos de red en segundo plano y libera recursos nativos de forma limpia. |

---

## 4. Flujo de Usuario con Playit.gg (Host en PC -> Cliente en Android/PC)

```mermaid
sequenceDiagram
    autonumber
    actor Host as Jugador Anfitrión (PC con Playit.gg)
    participant MenuH as MultiplayerMenuDialog (Host)
    participant CoreH as Rust Native Core (Host)
    participant Playit as Servidor Anycast Playit.gg
    actor Client as Jugador Cliente (Android / PC)
    participant MenuC as MultiplayerMenuDialog (Cliente)
    participant CoreC as Rust Native Core (Cliente)

    Note over Host,Playit: El Host ejecuta playit.exe apuntando UDP al puerto 28910.<br/>Playit le asigna el endpoint "147.185.221.20:54321".
    Host->>MenuH: Pega "147.185.221.20:54321" y presiona "Hostear con Playit.gg"
    MenuH->>CoreH: sc_rust_generate_playit_code("147.185.221.20:54321")
    CoreH->>CoreH: Inicia UDP Socket en 0.0.0.0:28910
    CoreH->>CoreH: Codifica a Smart Code 48-bit: "PLY-93B9DD14D431"
    CoreH-->>MenuH: Retorna "PLY-93B9DD14D431"
    MenuH-->>Host: Muestra en pantalla: "Host Playit Activo: PLY-93B9DD14D431"

    Host->>Client: Comparte el código corto: "PLY-93B9DD14D431" (WhatsApp / Discord)
    Client->>MenuC: Escribe "PLY-93B9DD14D431" y pulsa "Unirse via Playit.gg"
    MenuC->>CoreC: sc_rust_connect_playit("PLY-93B9DD14D431")
    CoreC->>CoreC: Decodifica Smart Code -> 147.185.221.20:54321
    CoreC->>CoreC: Inicia UDP Socket (Cliente) apuntando a 147.185.221.20:54321

    rect rgb(20, 40, 20)
        Note over CoreC,CoreH: Tráfico de Juego Directo a través del Túnel Playit (Sin Port-Forwarding en Router)
        CoreC->>Playit: UDP PacketHeartbeat (0x03)
        Playit->>CoreH: Reenvía paquete UDP a 127.0.0.1:28910
        CoreH->>Playit: UDP PacketHeartbeat (ACK)
        Playit->>CoreC: Reenvía a Cliente
        CoreC->>Playit: UDP PacketPlayerState (0x01) a 60 FPS
        Playit->>CoreH: Entrega a Host
        CoreH->>Playit: UDP PacketBlockChange (0x02) con ACK (0x04)
        Playit->>CoreC: Entrega a Cliente
    end
```

---

## 5. Log Literal de `cargo test`

Ejecución de la suite completa de pruebas unitarias y de integración (32 tests aprobados al 100%):

```text
    Finished `test` profile [unoptimized + debuginfo] target(s) in 0.05s
     Running unittests src\lib.rs (rust_core\target\debug\deps\sc_net_core-6f5ff273ea946256.exe)

running 20 tests
test ffi_types::tests::test_block_change_ffi_layout ... ok
test net_protocol::tests::test_packet_ack_layout ... ok
test net_protocol::tests::test_packet_chunk_fragment_layout ... ok
test net_protocol::tests::test_packet_heartbeat_layout ... ok
test ffi_types::tests::test_player_state_ffi_layout ... ok
test net_protocol::tests::test_packet_player_state_layout ... ok
test net_protocol::tests::test_packet_block_change_layout ... ok
test ffi_types::tests::test_bytemuck_cast_safety ... ok
test net_protocol::tests::test_packet_room_peer_info_layout ... ok
test chunk_codec::tests::test_rle_compression_and_decompression_roundtrip ... ok
test net_protocol::tests::test_packet_ping_pong_layout ... ok
test net_protocol::tests::test_packet_room_register_layout ... ok
test playit_support::tests::test_boundary_addresses ... ok
test playit_support::tests::test_encode_endpoint_to_smart_code ... ok
test playit_support::tests::test_invalid_smart_code_errors ... ok
test playit_support::tests::test_playit_smart_code_canonical_example ... ok
test playit_support::tests::test_smart_code_case_insensitivity_and_raw_hex ... ok
test playit_support::tests::test_universal_resolve_or_decode ... ok
test chunk_codec::tests::test_fragmentation_and_assembly_pipeline ... ok
test playit_support::tests::test_resolve_direct_ip_and_localhost ... ok

test result: ok. 20 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.01s

     Running unittests src\bin\pack_scmod.rs (rust_core\target\debug\deps\pack_scmod-8d84476aea077a33.exe)

running 0 tests

test result: ok. 0 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s

     Running unittests src\bin\sc_relay_server.rs (rust_core\target\debug\deps\sc_relay_server-9384a5bcc4dbea94.exe)

running 0 tests

test result: ok. 0 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s

     Running tests\ffi_integration_tests.rs (rust_core\target\debug\deps\ffi_integration_tests-cea8ec15aa86a6d3.exe)

running 3 tests
test test_60fps_simulation_mirror_clone_and_memory_stability ... ok
test test_ffi_null_and_bounds_safety ... ok
test test_ffi_init_and_shutdown_cycle ... ok

test result: ok. 3 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s

     Running tests\multi_client_and_chunk_tests.rs (rust_core\target\debug\deps\multi_client_and_chunk_tests-eb31dae57530a697.exe)

running 3 tests
test test_chunk_ffi_contracts ... ok
test test_chunk_streaming_compression_and_reassembly_over_udp ... ok
test test_multi_client_hub_broadcast_and_reliable_blocks ... ok

test result: ok. 3 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.31s

     Running tests\playit_tunnel_tests.rs (rust_core\target\debug\deps\playit_tunnel_tests-02c26fbe951e82ca.exe)

running 2 tests
test test_playit_smart_code_encoding_decoding_and_dns ... ok
test test_playit_udp_real_connection_with_smart_code ... ok

test result: ok. 2 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.17s

     Running tests\room_relay_and_ping_tests.rs (rust_core\target\debug\deps\room_relay_and_ping_tests-6ff4f9551f152b0e.exe)

running 2 tests
test test_room_code_signaling_relay_fallback_and_ping ... ok
test test_room_ffi_contracts_and_telemetry ... ok

test result: ok. 2 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.26s

     Running tests\udp_loopback_tests.rs (rust_core\target\debug\deps\udp_loopback_tests-913e83ab784ce3e9.exe)

running 2 tests
test test_udp_ffi_start_network_and_blocks_contract ... ok
test test_udp_real_os_loopback_host_and_client ... ok

test result: ok. 2 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.11s

   Doc-tests sc_net_core

running 0 tests

test result: ok. 0 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s
```

---

## 6. Conclusión y Preparación para Fase 5

Con la finalización de la **Fase 4.1**, **SC2-NetCore** ahora cuenta con:
1. **Doble Mecanismo Anti-CGNAT y Sin Apertura de Puertos:**
   - **Modo 1:** Servidor Relay Standalone (`sc_relay_server`) con códigos de sala de 6 letras (`SCXXXX`).
   - **Modo 2:** Servidorless con túneles de [playit.gg](https://playit.gg) y **Smart Codes de 48 bits** (`PLY-93B9DD14D431`), ideal para usuarios que no desean alquilar un VPS ni configurar túneles manuales.
2. **Cero Dependencias C en Rust:** Todo el sistema se basa 100% en `std::net`, `crossbeam-channel` y `bytemuck`, garantizando compatibilidad total con compilación cruzada a Android NDK (`aarch64-linux-android`).
3. **Paquete Listo para Distribución:** `dist/SC2NetCore.scmod` integra los binarios actualizados y la interfaz gráfica lista para producción.
