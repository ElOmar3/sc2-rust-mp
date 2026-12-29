# Changelog — SC2-NetCore

Todos los cambios notables de **SC2-NetCore** se documentan en este archivo.

El formato sigue el estándar [Keep a Changelog](https://keepachangelog.com/es-ES/1.1.0/) y el versionado semántico [SemVer 2.0.0](https://semver.org/).

---

## [1.0.0-beta.2] - 2026-12-29

Actualización enfocada en **Modo LAN Directo multiplataforma (Android y Windows)**, compatibilidad con dispositivos **Android 15/16 de páginas de 16 KB** y diagnósticos claros en pantalla. Mantiene 100 % compatibilidad de cable (`PROTOCOL_VERSION = 1`).

### Añadido
- **Modo 2: LAN Directo (Wi-Fi / Hotspot sin Internet ni Relay):**
  - Nueva sección táctil en `MultiplayerMenuDialog` con botón **`Hostear LAN`** (`0.0.0.0:28910`), detección automática de IPv4 Wi-Fi/Hotspot local (filtrando loopback y datos móviles `rmnet`/`ccmni`) y respaldo manual **`Unirse por IP LAN`**.
  - Descubrimiento automático ligero por UDP broadcast (`:28911`, subred + `255.255.255.255` + respuesta unicast a sondeos) con lista de partidas LAN y unión en 1 toque; degrada limpiamente a entrada manual de IP si el router filtra broadcasts.
- **Diagnóstico de errores nativos y de red:**
  - Nuevo canal FFI `sc_rust_get_last_error` en Rust y captura real de `dlerror()` en `NativeBridge` (`IsNativeCoreReady` / `LastNativeLoadError`), evitando fallos silenciosos o excepciones sin capturar al abrir Multijugador.
- **Pruebas automatizadas LAN:** Suite `lan_direct_and_discovery_tests.rs` cubriendo handshake LAN sin `sync_tick`, multi-cliente directo con IDs distintos, espacios/saltos de línea de teclados Android, descubrimiento UDP broadcast y diagnósticos FFI.

### Corregido
- **Android 15/16 (páginas de 16 KB) y W^X (Android 14+):** Compilación de `lib/arm64-v8a/libsc_net_core.so` con `-Wl,-z,max-page-size=16384` (verificado `PT_LOAD p_align >= 0x4000` en `pack_scmod` y CI) y extracción nativa segura con permisos solo lectura ejecutables `0555` (con reemplazo atómico seguro al actualizar el mod).
- **Handshake directo instantáneo y multi-cliente LAN:** El cliente directo envía un `PacketHeartbeat` inicial inmediato y el Host responde al instante con `WorldHandshake` (`0x09`), eliminando la espera inicial y la colisión temporal de `player_id = 1` con 2+ clientes.
- **Teclados Android y estados de UI:** Tolerancia a espacios alrededor de `:`, `.` y códigos `PLY-...`; rollback limpio si falla `ConnectPlayit`; mensajes de timeout diferenciados por modo (incluyendo aviso en Host si el Relay no responde) y transición correcta al mundo del Host al unirse desde el botón táctil `MP` en partida.
- **Documentación Android:** Aclarada la diferencia entre **Modo 2: LAN Directo** y **Relay Propio (Local)**, permiso `MANAGE_EXTERNAL_STORAGE` en Android 11–16 y ruta de `Bugs/Game.log`.

---

## [1.0.0-beta.1] - 2026-11-28

Primera beta pública multiplataforma (**Windows x64 y Android**) para **Survivalcraft 2.4 (SC-API 1.9.5.1)** con protocolo binario `PROTOCOL_VERSION = 1`.

### Añadido
- **Códigos de sala de 6 caracteres con 30 bits de entropía:** Generación criptográfica sin prefijo fijo usando alfabeto limpio de 32 símbolos (sin `0/O` ni `1/I`), normalización flexible de entrada y compatibilidad con códigos alfanuméricos de 6 caracteres.
- **Protección del Relay Hub (`sc_relay_server`):**
  - Detección explícita de colisiones de sala activa (`STATUS_ROOM_CODE_CONFLICT`) con reintento automático y transparente del Host (hasta 3 intentos).
  - *Rate-limit* anti-fuerza bruta por IP origen en intentos fallidos de unión a salas inexistentes (máximo 10 fallos en 10 s → bloqueo silencioso de 30 s con registro acotado y limpieza periódica de memoria).
- **Auto-updater in-game (Windows y Android):**
  - Consulta asíncrona al iniciar hacia `https://laniatek.online/sc2/version.json` (timeout de 5 s, silenciosa sin internet) y botón manual **"Buscar actualizaciones"** en el menú Multijugador.
  - Comparación semántica SemVer, aviso discreto en el menú principal y actualización en 1 toque con barra de progreso y verificación obligatoria de tamaño y hash **SHA-256**.
  - Reemplazo atómico en Android y Windows, con respaldo automático `.pending` + reinicio asistido si Windows bloquea el archivo `.scmod`.
- **Núcleo nativo Rust (`sc_net_core`) multiplataforma:**
  - Compilación nativa para Windows x64 (`win-x64`) y Android NDK (`arm64-v8a` y `armeabi-v7a`) empaquetada de forma autocontenida dentro de `SC2NetCore.scmod` con auto-extracción fuera de `Mods/`.
  - Motor UDP no bloqueante, resolución DNS de Relay WAN (`relay.laniatek.online:28900` por defecto), conmutador WAN/Local persistente y soporte **Playit.gg** (*Smart Codes* `PLY-...`).
  - Persistencia incremental de terreno **SC-VoxelDB** (WAL + archivos de región) y sincronización fiable de bloques (`0x02`) y sub-chunks (`0x0D`) con ACK y deduplicación por emisor.
- **Sincronización completa de mundo y entidades (autoridad del Host):**
  - Avatares remotos interpolados con ítem en mano, etiquetas, género, **skins personalizadas (PNG)** y **ropa interior/exterior**.
  - Ítems en el suelo (`0x0B`), fauna y criaturas vivas (`0x0C`), eventos de mundo/explosiones/fuego (`0x0E`), cofres/hornos/dispensadores/carteles (`0x10`), proyectiles (`0x11`) y combate/daño/PvP/reaparición (`0x12`).
  - Clima (niebla y precipitación), ciclo del día, estaciones del año (`TimeOfYear`) y **sueño multijugador** coordinado.
  - Sistema social (`0x0F`): apodo persistente, chat en tiempo real, lista de conectados, expulsión (*Kick*), teletransporte **`Ir al Host`** (incluido desde pantalla de muerte) y cierre limpio de sala con persistencia de inventario y posición de clientes.
- **Interfaz adaptada a teclado/ratón y pantallas táctiles Android:** Menú Multijugador con desplazamiento vertical, botones en menú de pausa y barra rápida táctil en el HUD.
