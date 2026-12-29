# SC2-NetCore (`sc2-rust-mp`)

[![Discord oficial](https://img.shields.io/badge/Discord-SC2--NetCore%20Oficial-5865F2?logo=discord&logoColor=white)](https://discord.gg/hatBFdYh6w)
[![Web oficial](https://img.shields.io/badge/Web-laniatek.online-10B981)](https://laniatek.online)

> **English summary:** SC2-NetCore is an authoritative, cross-platform multiplayer mod (**Windows x64 & Android**) for **Survivalcraft 2.4 (API 1.9.5.1)**, powered by a native Rust UDP networking & voxel persistence core (`sc_net_core`) and a lightweight C# SC-API bridge. Official website: [laniatek.online](https://laniatek.online) · Official Discord: [discord.gg/hatBFdYh6w](https://discord.gg/hatBFdYh6w). **Note:** This repository is source-available and read-only for code contributions — external Pull Requests are closed automatically; please use **Issues** or our **Discord** for bug reports and feature suggestions.

---

**SC2-NetCore** trae multijugador autoritativo y multiplataforma (**Windows y Android**, con *crossplay* real) a **Survivalcraft 2.4 (SC-API 1.9.5.1)**. Combina un núcleo nativo de red UDP escrito en **Rust** con un puente gestionado en **C#** y un servidor Relay anti-CGNAT (`relay.laniatek.online`) para jugar con amigos mediante códigos de sala de 6 caracteres sin abrir puertos en el router.

- **Web oficial y descargas:** [https://laniatek.online](https://laniatek.online)
- **Discord oficial (soporte, reportes de errores, descargas y códigos de sala):** [https://discord.gg/hatBFdYh6w](https://discord.gg/hatBFdYh6w)
- **Descarga directa (última versión):** [SC2NetCore.scmod](https://github.com/ElOmar3/sc2-rust-mp/releases/latest/download/SC2NetCore.scmod)
- **Versión actual:** `v1.0.0-beta.2` (`PROTOCOL_VERSION = 1`)
- **Compatibilidad:** Survivalcraft 2.4 · SC-API `1.9.5.1` · Windows x64 y Android (`arm64-v8a` / `armeabi-v7a`)

> [!IMPORTANT]
> **Repositorio de solo lectura para código:** Este proyecto es mantenido al 100 % por su autor (**ElOmar3**). **No se aceptan Pull Requests externos** (se cierran automáticamente). Si encuentras un error o quieres proponer una mejora, abre un [Issue](https://github.com/ElOmar3/sc2-rust-mp/issues).

---

## Características principales

### Conectividad y salas
- **Salas por código de 6 caracteres (30 bits de entropía):** Códigos aleatorios generados criptográficamente con alfabeto limpio de 32 símbolos sin caracteres ambiguos (`0/O`, `1/I`), con resolución automática de colisiones y protección anti-fuerza bruta por IP en el Relay.
- **Modo LAN Directo (Wi-Fi / Hotspot sin Internet ni Relay):** Descubrimiento automático ligero por UDP broadcast (`:28911`) con botón de unión en 1 toque, detección de IP Wi-Fi local y respaldo manual por IPv4 (`ip:28910`) si el router o el teléfono filtra broadcasts.
- **Crossplay Windows ↔ Android:** Paquete `.scmod` autocontenido que incluye los binarios nativos para Windows x64 (`win-x64`) y Android (`arm64-v8a` con alineación ELF de 16 KB para Android 15/16, y `armeabi-v7a`).
- **Relay anti-CGNAT + Hole Punching UDP:** Funciona detrás de NAT simétrico, datos móviles 4G/5G y redes domésticas sin abrir puertos, usando `relay.laniatek.online:28900` por defecto (o tu propio Relay local/personalizado).
- **Soporte Playit.gg (Smart Codes):** Conexión directa sin servidor intermedio mediante códigos `PLY-...` o endpoints `*.ply.gg:puerto`.
- **Auto-updater in-game:** Comprobación silenciosa de nuevas versiones desde `https://laniatek.online/sc2/version.json` con descarga en 1 toque, verificación obligatoria **SHA-256** y reemplazo seguro en Windows y Android.

### Mundo y jugabilidad sincronizada (arquitectura autoritativa del Host)
- **Terreno y persistencia (`SC-VoxelDB`):** Sincronización fiable de bloques (`0x02`) y deltas de sub-chunks comprimidos (`0x0D`) con base de datos WAL/regiones por mundo.
- **Jugadores remotos:** Interpolación fluida de posición/rotación, animaciones de brazo/ataque, ítem en mano, etiquetas de apodo, género, **skins personalizadas (PNG)** y **ropa interior/exterior**.
- **Cofres, hornos, dispensadores y carteles (`0x10`):** Inventarios compartidos, cocción autoritativa en el Host, disparos de dispensadores y texto de letreros sincronizado.
- **Ítems en el suelo (`0x0B`):** Ciclo de vida autoritativo de *pickables* (aparición, recogida única sin duplicación y desaparición).
- **Fauna y criaturas (`0x0C`):** Sincronización de entidades vivas, salud, estados y ataques hacia criaturas gestionados por el Host.
- **Proyectiles (`0x11`) y Combate / PvP (`0x12`):** Flechas, lanzas, bolas de nieve, explosiones, fuego, daño, empuje, reaparición y control de PvP activable/desactivable en vivo por el Host.
- **Clima, estaciones, ciclo del día y sueño multijugador:** Sincronización exacta de hora, órbita solar/lunar, estación del año, niebla/lluvia y descanso coordinado.
- **Funciones sociales (`0x0F`):** Apodo persistente, chat en tiempo real, lista de jugadores conectados, expulsión (*Kick*) y cierre limpio de sala con guardado de inventario/posición de clientes en el mundo del Host.

---

## Guía de instalación

### Requisitos previos
- **Survivalcraft 2.4** con **SC-API 1.9.5.1** instalado (Windows o Android).
- Descargar el archivo oficial **`SC2NetCore.scmod`** desde [laniatek.online](https://laniatek.online) o la sección de [Releases](https://github.com/ElOmar3/sc2-rust-mp/releases).

### Windows (x64)
1. Abre la carpeta `Mods/` dentro del directorio de tu instalación de **Survivalcraft 2.4 (API 1.9.5.1)**.
2. Copia **`SC2NetCore.scmod`** directamente dentro de `Mods/`.
   - *No descomprimas el archivo `.scmod` ni coloques DLLs sueltas dentro de `Mods/`.* El mod extrae automáticamente su núcleo nativo en una ruta segura fuera de `Mods/`.
3. Inicia Survivalcraft. Verás el botón **`Multijugador`** en el menú principal.

### Android (`arm64-v8a` y `armeabi-v7a`)
1. Descarga **`SC2NetCore.scmod`** en tu dispositivo Android.
2. En **Android 11–16**, asegúrate de conceder a **Survivalcraft 2.4 (API 1.9.5.1)** el permiso de acceso a todos los archivos (*All files access* / `MANAGE_EXTERNAL_STORAGE`) para que pueda leer la carpeta `Mods/` y guardar `sc2_profile.json`.
3. Ábrelo o impórtalo desde el gestor de mods de **Survivalcraft 2.4 (API 1.9.5.1)**, o cópialo manualmente en `/sdcard/Survivalcraft2.4_API1.9/Mods/SC2NetCore.scmod`.
4. Inicia el juego. En el menú principal aparecerá el botón táctil **`Multijugador`** y, dentro de partida, la barra rápida táctil (**`MP`**, **`Chat`** e **`Ir al Host`**).
   - *Diagnóstico / reportes de errores:* el registro del motor se guarda en `/sdcard/Survivalcraft2.4_API1.9/Bugs/Game.log`.

---

## Cómo jugar y controles

### Modo 1 — Salas por código (Internet / Crossplay vía Relay)
1. **Anfitrión (Host):** Abre **`Multijugador`** → pulsa **`Crear Sala (Host)`** → comparte el código de 6 caracteres generado y entra a tu mundo en **Jugar**.
2. **Cliente:** Abre **`Multijugador`** → pulsa **`Codigo`** para escribir los 6 caracteres del Host → pulsa **`Unirse por Codigo`**. El mundo se sincronizará y cargará automáticamente con la semilla, clima y posición del Host.

### Modo 2 — LAN Directo (Wi-Fi o Zona Wi-Fi / Hotspot, sin Internet)
1. Conecta ambos dispositivos (Android ↔ Android o Android ↔ Windows) al **mismo Wi-Fi** o al **Hotspot** de uno de los teléfonos.
2. **Anfitrión (Host):** Abre **`Multijugador`** → en **Modo 2: LAN Directo** pulsa **`Hostear LAN`** (el menú mostrará tu IP local, p. ej. `192.168.1.42:28910`) y entra a tu mundo en **Jugar**.
3. **Cliente:** Abre **`Multijugador`** → el mod busca automáticamente partidas LAN en la red y muestra un botón verde **`Unirse: ...`** en 1 toque.
   - Si tu router o red bloquea broadcasts UDP, toca **`IP LAN`**, escribe la IP que muestra el Host (p. ej. `192.168.1.42`) y pulsa **`Unirse por IP LAN`**.
   - *Nota:* **`Relay Propio (Local)`** en Modo 1 es solo para usuarios avanzados que ejecutan su propio servidor `sc_relay_server` en un PC/VPS; para jugar en Wi-Fi sin servidor externo, usa siempre **Modo 2: LAN Directo**.

### Controles rápidos
| Acción | Windows (Teclado) | Android (Táctil) |
| --- | --- | --- |
| Abrir menú Multijugador | Tecla **`M`** o botón **`Multijugador`** | Botón **`Multijugador`** / **`MP`** (HUD o pausa) |
| Abrir chat de sala | Tecla **`Enter`** (en partida) | Botón **`Chat`** (HUD o pausa) |
| Teletransportarse al Host | Tecla **`F7`** | Botón **`Ir al Host`** (HUD, pausa o pantalla de muerte) |
| Host LAN directo (`:28910`) | Tecla **`F8`** o **`Hostear LAN`** | Menú Multijugador → **Modo 2: `Hostear LAN`** |
| Unirse por LAN directo | Menú → **Modo 2: LAN** (`F9` solo loopback `127.0.0.1`) | Menú Multijugador → **Modo 2: partida detectada o `Unirse por IP LAN`** |

---

## Arquitectura de alto nivel

SC2-NetCore separa la lógica del motor del juego del procesamiento de red de alto rendimiento:

```text
+-----------------------------------+        FFI (C ABI)        +-----------------------------------+
|   C# SC-API Bridge (Managed)      | <-----------------------> |   Rust Core (`sc_net_core`)       |
| - SC2NetCoreModLoader / Hooks     |   Zero-copy structs       | - Hilo UDP no bloqueante          |
| - SubsystemMultiplayerBridge.*    |   Lock-free channels      | - Motor de interpolación          |
| - MultiplayerMenuDialog (UI)      |                           | - ACK fiable + deduplicación      |
| - SC2AutoUpdater (SHA-256)        |                           | - SC-VoxelDB (WAL + regiones)     |
+-----------------------------------+                           +-----------------+-----------------+
                                                                                  | UDP binario (v1)
                                                                                  v
                                                                +-----------------------------------+
                                                                |   Relay Hub (`sc_relay_server`)   |
                                                                | - Señalización Hole Punching      |
                                                                | - Fallback anti-CGNAT O(1)        |
                                                                | - Anti-colisión y Rate-Limit IP   |
                                                                +-----------------------------------+
```

- **Protocolo binario v1 (`0x01`–`0x12`):** Paquetes compactos con cabecera `"SC"` + versión `1`, tamaño fijo verificado en compilación (`bytemuck`) y enrutamiento estricto según autoridad del Host.
- **Sin dependencias pesadas en el servidor Relay:** `sc_relay_server` está escrito en Rust estándar, consume menos de 5 MB de RAM y puede desplegarse en cualquier servidor Linux o en red local.

---

## Compilación desde el código fuente (solo auditoría / uso personal)

Si deseas auditar o compilar localmente:
- **Requisitos:** Rust estable (`cargo`), `.NET 10 SDK` y (para Android) Android NDK r26d+ con los targets `aarch64-linux-android` y `armv7-linux-androideabi`.
- **Ensamblados del juego:** Coloca `Engine.dll`, `EntitySystem.dll` y `Survivalcraft.dll` de tu propia instalación de SC-API 1.9.5.1 en `csharp_bridge/libs/` (no se redistribuyen en el repositorio; consulta [csharp_bridge/libs/README.txt](csharp_bridge/libs/README.txt)).
- **Pruebas del núcleo Rust:**
  ```bash
  cargo test --release --manifest-path rust_core/Cargo.toml
  ```
- **Empaquetado `.scmod`:**
  ```bash
  cargo build --release --manifest-path rust_core/Cargo.toml
  cargo run --release --manifest-path rust_core/Cargo.toml --bin pack_scmod
  ```

---

## Contribuciones, seguridad y licencia

- **Reportar errores / sugerencias:** Consulta [CONTRIBUTING.md](CONTRIBUTING.md) y abre un Issue usando las plantillas oficiales. **No se aceptan Pull Requests externos.**
- **Seguridad:** Consulta [SECURITY.md](SECURITY.md) para reportar vulnerabilidades de red de forma privada.
- **Historial de cambios:** Consulta [CHANGELOG.md](CHANGELOG.md).
- **Licencia:** Código fuente disponible para auditoría y uso gratuito de los lanzamientos oficiales — todos los derechos reservados. Consulta [LICENSE](LICENSE).
