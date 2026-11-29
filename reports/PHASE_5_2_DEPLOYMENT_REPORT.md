# SC2-NetCore — Reporte de Auditoría Técnica y Despliegue Integral (Fase 5.2+)

**Fecha de Actualización:** 2026-11-08  
**Autor:** Ingeniero Principal de Sistemas (SC2-NetCore)  
**Estado:** **APROBADO AL 100% — MOTOR Y MOD UNIVERSAL DESPLEGADOS EN VIVO**  
**Alcance:** Enlace de ensamblados oficiales de Survivalcraft 2 (.NET 10), compilación cruzada Android (ARM64 y ARMv7), bypass de Mutex para multi-instancia en PC, corrección de routing en Anti-CGNAT Relay Hub, saneamiento de entidades puppet 3D y telemetría interactiva en pantalla.

---

## 1. Descubrimiento y Enlace con Binarios Oficiales (.NET 10)

Se completó el escaneo del sistema y la extracción de binarios de **Survivalcraft 2.4 (SC-API 1.9.5.1)**:
- **Entorno de Juego:** `%USERPROFILE%\Downloads\Survivalcraft_API_1.9.5.1_Windows`
- **Binarios Vinculados en `/csharp_bridge/libs/`:**
  - `Engine.dll` (675 KB) — Infraestructura matemática, gráficos, entrada y logging.
  - `EntitySystem.dll` (56 KB) — Arquitectura ECS (`GameEntitySystem.Entity`, `Project`, `Subsystem`, `Component`).
  - `Survivalcraft.dll` (2.40 MB) — Lógica de juego, minería, modelos 3D y widgets de UI.
- **Detección Condicional MSBuild:**
  `SC2NetCoreBridge.csproj` detecta automáticamente si existen los binarios reales en `libs/`, definiendo `<DefineConstants>$(DefineConstants);SC2_EXTERNAL_REFS</DefineConstants>` con `<Private>false</Private>` para evitar colisiones de ensamblados. Si no están presentes, mantiene compilación limpia con `SC2ApiReferenceStubs.cs`.

---

## 2. Compilación Cruzada Multi-Arquitectura (.scmod Universal)

El paquete generado `dist/SC2NetCore.scmod` (2.28 MB) incluye soporte nativo universal para todas las plataformas:

| Plataforma / Arquitectura | Binario Empaquetado | Herramienta de Compilación | Estado |
| :--- | :--- | :--- | :--- |
| **Windows x86_64** | `sc_net_core.native` / `.dll` | Rust `stable-x86_64-pc-windows-msvc` | **Listo** (0 warnings) |
| **Android ARM64 (`arm64-v8a`)** | `arm64-v8a/libsc_net_core.so` (699 KB) | Android NDK r26d Clang LLVM (`aarch64-linux-android`) | **Listo** |
| **Android ARMv7 32-bit (`armeabi-v7a`)**| `armeabi-v7a/libsc_net_core.so` (508 KB)| Android NDK r26d Clang LLVM (`armv7-linux-androideabi`) | **Listo** |
| **C# Bridge (MSIL .NET 10)** | `SC2NetCoreBridge.dll` (30 KB) | .NET 10 SDK (`dotnet build -c Release`) | **Listo** (0 errores) |

> [!NOTE]
> **Diagnóstico del Teléfono Android Xiaomi Redmi 9A:**
> Mediante comandos ADB sobre el dispositivo conectado por USB (`TG69IF9XKBOFPRUW`), se verificó que el modelo `M2006C3LG` corre una ROM MIUI de **32 bits (`armeabi-v7a`)**. La APK oficial de SC-API de AtomGit fallaba al instalar (`INSTALL_FAILED_NO_MATCHING_ABIS`) porque solo contenía bibliotecas de 64 bits. Al compilar e integrar los binarios ARMv7 de 32 bits, el `.scmod` queda preparado para instalarse en cualquier versión de Survivalcraft 2.

---

## 3. Entorno Multi-Instancia en PC (Side-by-Side sin Colisión)

- **Diagnóstico del Mutex Global:**
  SC-API calcula un Mutex global usando el hash de `Assembly.Location + "SurvivalcraftApi"`. Si se ejecutan dos instancias desde la misma carpeta, la segunda arroja el error *"This game is already running!"*.
- **Solución Implementada:**
  Se creó una instancia totalmente clonada e independiente en `%USERPROFILE%\Downloads\Survivalcraft_API_Instance2\`. Cada carpeta genera un hash de Mutex distinto, permitiendo ejecutar ambas ventanas en paralelo sin ningún error de entorno.
- **Despliegue Automatizado (`pack_scmod.rs`):**
  Cada ejecución de `pack_scmod` compila C#, actualiza Rust y copia de forma simultánea `SC2NetCore.scmod` y `sc_net_core.dll` en:
  - `Survivalcraft_API_1.9.5.1_Windows/Mods/` y raíz
  - `Survivalcraft_API_Instance2/Mods/` y raíz
  - Entornos estándar de Windows Apps y Saved Games.

---

## 4. Anti-CGNAT Relay Hub y Salas de 6 Caracteres

- **Relay Matchmaker Daemon:**
  Ejecutándose en segundo plano (`sc_relay_server.exe 28900`) en `0.0.0.0:28900`.
- **Corrección Crítica de Routing en `relay_hub.rs`:**
  - *Problema Identificado:* Cuando el Host enviaba su registro periódico de keepalive cada 5 segundos, la función `rooms_guard.insert` reemplazaba la sesión completa reinicializando `client_addrs: Vec::with_capacity(7)`, lo que desconectaba al cliente de la tabla de reenrutamiento.
  - *Solución:* Se actualizó la lógica para que, si la sala ya existe, únicamente actualice `host_addr` y `last_activity`, conservando la lista completa de clientes conectados.
- **Identificadores Únicos de Jugador:**
  El motor asigna `PlayerId = 0` al Host y `PlayerId = 1..=7` a los clientes remotos, evitando cualquier colisión de IDs en el motor de interpolación (`InterpolationEngine`).

---

## 5. Arquitectura del Puppet Remoto y Teletransporte Cara a Cara

- **Saneamiento de la Entidad Puppet (`RemotePlayerPuppet.Spawn`):**
  Al instanciar la plantilla `"MalePlayer"` para un jugador remoto, el juego por defecto incluía controladores de hardware local. Se desacoplaron programáticamente:
  - Se eliminó `ComponentInput` (para que el puppet no responda a las pulsaciones locales de teclado/ratón).
  - Se eliminó `ComponentGui` (evitando duplicar widgets de interfaz y barras de salud en pantalla).
  - Se eliminó `ComponentSpawn` y `ComponentIntro` (para que el motor no reubique al puppet en el spawn local).
  - Se estableció `ComponentBody.IsGravityEnabled = false` para que la posición sea gobernada 100% por los paquetes de red sin caer al vacío en chunks no cargados.
  - Se aseguró que `ComponentHumanModel` tenga `DisableDrawing = false` e `IsVisibleForCamera = true`.

- **Tecla de Teletransporte Inmediato (`F7`):**
  Debido a que el generador de mundos de Survivalcraft sitúa a los jugadores en distintas coordenadas dentro de un radio amplio (en la prueba real estaban a 44 metros de distancia entre la playa y el bosque), se añadió la tecla **`F7`**:
  - Al pulsar **`F7`**, el jugador local se teletransporta automáticamente a 1 metro de distancia del jugador remoto.

- **Banner HUD Amarillo en Pantalla:**
  Cada 2.5 segundos, el juego muestra en la parte superior:
  ```text
  [SC2] Peers: 1 | Ping: 1ms | Dist: 44.0m (Pulsa F7)
  ```

- **Actualización Dinámica del Diálogo `MultiplayerMenuDialog`:**
  Al pulsar "Unirse a Sala por Código", la interfaz ahora actualiza dinámicamente el estado en verde:
  ```text
  Conectado a Sala SC94CP! (Ping: 1ms)
  Toca [Cerrar Menu] y entra a Jugar
  ```
  Indicando claramente al usuario que el enlace de red se completó y que basta con cerrar el menú y entrar al mundo en `Play`.

---

## 6. Procedimiento Rápido de Prueba en Vivo

1. **Abrir ambas ventanas de Survivalcraft 2** en el PC (`Instancia 1` e `Instancia 2`).
2. **Método A (Salas con Código en Menú Principal):**
   - Ventana 1: Clic en **Multijugador** -> **Crear Sala (Host)** (Código e.g. `SC94CP`). Clic en **Cerrar Menú** -> **Play** -> Seleccionar mundo.
   - Ventana 2: Clic en **Multijugador** -> Toca código -> Escribe el código -> **Unirse a Sala por Código**. Clic en **Cerrar Menú** -> **Play** -> Seleccionar mundo.
3. **Método B (Directo LAN In-Game sin Diálogos):**
   - Entra al mundo en ambas ventanas.
   - En la Ventana 1 presiona **`F8`** (Inicia Host LAN 28910).
   - En la Ventana 2 presiona **`F9`** (Se une automáticamente a 127.0.0.1:28910).
4. **Verificación Visual:**
   - Observar el banner amarillo: `[SC2] Peers: 1 | Ping: 1ms | Dist: X.Xm`.
   - Presionar **`F7`** para teletransportarse frente al otro jugador.
