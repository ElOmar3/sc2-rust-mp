# Changelog — SC2-NetCore

Todos los cambios notables de **SC2-NetCore** se documentan en este archivo.

El formato sigue el estándar [Keep a Changelog](https://keepachangelog.com/es-ES/1.1.0/) y el versionado semántico [SemVer 2.0.0](https://semver.org/).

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
