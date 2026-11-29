# PHASE 6.3 — Regresión de diálogos apilados y pérdida de sala (corrección)

Fecha: 2026-11-09 · Build desplegado: `dist/SC2NetCore.scmod` (2 398 602 B, 13 archivos)

## 1. Causa raíz demostrada

Ambas regresiones salen del mismo defecto, verificado a nivel de IL y de logs:

`Game.SubsystemUpdate.Update` invoca **las dos sobrecargas** del hook sobre cada `ModLoader` registrado
(vía `<>c__DisplayClass19_0.<Update>b__0`):

- `ModLoader.SubsystemUpdate(float)`
- `ModLoader.SubsystemUpdate(SubsystemUpdate, float)`

Nuestro `SC2NetCoreModLoader` tenía **ambas** sobrecargas sobrescritas y las dos llamaban a
`CheckHotkeysAndSync(dt)`. Sumado al bloque `Key.M` propio de `SubsystemMultiplayerBridge`, en un solo
frame se ejecutaban **tres** `DialogsManager.ShowDialog(null, new MultiplayerMenuDialog())` → 3 diálogos
apilados. Cada diálogo pinta su propio fondo oscurecido, así que tres capas se leen como pantalla negra
sin botones útiles: eso es la "pantalla en negro del Host".

Evidencia en `Survivalcraft_API_1.9.5.1_Windows/Bugs/Game.log`: líneas 47-48, 111-112, 166-167 y 194-195
repiten `Key 'M' detected via ModLoader.SubsystemUpdate!` con **mismo milisegundo** (pares), y `Host
started via F8 on port 28910` aparece duplicado (160 y 164).

El cliente se quedaba en "Esperando que el Host abra su partida" por el mismo desdoblamiento:
`sc_rust_start_network` y `sc_rust_join_or_host_room` hacen `guard.shutdown()` y **reemplazan** el único
`NetworkRuntime` global (`rust_core/src/lib.rs:101-110` y `:291-300`). Al pulsar F8 dos veces en el mismo
frame, la sala de relay creada desde el diálogo (`JoinOrHostRoom`, código `SC5Y9H`) era sustituida por un
runtime Host-only sin relay: el Host seguía publicando handshake localmente, pero el relay nunca lo
recibía. El cliente, efectivamente, entra a un código de sala que el Host ya destruyó — de ahí los dos
intentos de `Joining room 'SC5Y9H'` sin `World Handshake received from Host!` (Instance2, líneas 661 y 664).

## 2. Cambios

| Archivo | Cambio |
|---|---|
| `csharp_bridge/SC2NetCoreModLoader.cs` | Eliminado el override duplicado `SubsystemUpdate(float)`; `F8/F9/F10` retirados (pertenecen al bridge, que además fija `IsHost` y responde en el HUD); `Key.M` ahora con flanco de subida (`IsMPressEdge()` + `s_wasMKeyDown`) y `MultiplayerMenuDialog.Open()` |
| `csharp_bridge/MultiplayerMenuDialog.cs` | Nuevos `IsOpen` y `Open()`: único punto que puede mostrar el menú, protegido por la lista real del motor |
| `csharp_bridge/SubsystemMultiplayerBridge.cs` | Bloque `Key.M` eliminado; `Spawn()` usa `throwIfNotFound=false` y loguea el motivo exacto si la plantilla no está en la base de datos viva |
| `csharp_bridge/SC2ApiReferenceStubs.cs` | `Engine.ReadOnlyList<T>` + `DialogsManager.Dialogs` para que el modo standalone siga compilando |
| `csharp_bridge/Database.xml` | Restaurado |
| `rust_core/src/bin/pack_scmod.rs` | Empaqueta **Database.xml y RemotePlayerPuppet.xdb** |

`DialogsManager.HasDialog<T>()` **no existe** en SC-API 1.9.5.1. Lo que existe (verificado con Cecil):
`Dialogs` (`ReadOnlyList<Dialog>`), `HasDialogs(Widget)`, `ShowDialog`, `HideDialog`, `HideAllDialogs`.
`Keyboard.IsKeyJustDown` tampoco existe; el flanco se hace con `Keyboard.IsKeyDown` + bandera.

## 3. Sobre `Database.xml`

Restaurado y empaquetado como pediste, pero hay que dejar constancia de por qué no puede ser la causa de
nada: `Game.ModEntity.LoadXdb(XElement&)` solo recorre `GetFiles(".xdb", …)` y llama a
`ModsManager.CombineDataBase(element, stream, PackageName)` por cada archivo `.xdb`. La variante que sí
leería un recurso `Database` es `Game.SurvivalCraftModEntity.LoadXdb`
(`ContentManager.Get<XElement>("Database")`), y esa **no** es la ruta de nuestro mod.

Correlación empírica en los logs: el mensaje `[SC2-NetCore] Loading .xdb database files.` no aparece en
ninguna sesión del 08/11 (cuando el paquete llevaba `Database.xml`) y aparece justo en las sesiones del
09/11, cuando el paquete lleva `RemotePlayerPuppet.xdb`. El mensaje se emite desde el closure por-archivo
de `ModEntity.LoadXdb`. El bridge se engancha vía `OnProjectLoaded` en todas las sesiones, con y sin
`Database.xml`.

## 4. Verificación realizada

- `dotnet build` → 0 errores, 0 advertencias, modo `SC2_EXTERNAL_REFS` (ensamblados reales de `libs/`).
- `cargo test --release` → 6/6 en verde (contratos FFI, sala, telemetry, loopback UDP real).
- IL del ensamblado generado: `SC2NetCoreModLoader` ya solo declara `SubsystemUpdate(SubsystemUpdate, Single)`;
  `get_IsOpen` enlaza con `Game.DialogsManager::get_Dialogs()` → `Engine.ReadOnlyList<Game.Dialog>`;
  `IsMPressEdge` enlaza con `Engine.Input.Keyboard::IsKeyDown(Key)`.
- Paquete: un único `ShowDialog(null, new MultiplayerMenuDialog())` en todo el `.scmod` (dentro de `Open()`).
- Desplegado en las 4 destinaciones (UWP LocalState, Saved Games y ambas instancias API).
- Cero excepciones en ambos `Bugs/Game.log`: el `.xdb` se mergea limpio y el mundo del Host carga de hecho
  (`Loaded world … WorldName=Haleden`) con `RemotePlayerPuppet 100 successfully spawned` — la corrección de
  la fase anterior sigue viva. No hay ninguna evidencia de pantalla negra por carga de mundo ni de fallo de
  base de datos.

## 5. Pendiente de tu confirmación en juego

No puedo manejar el cliente de Survivalcraft desde aquí, así que el "exactamente un diálogo" y el "el mundo
vuelve a abrir" quedan sin verificar en runtime. Prueba mínima:

1. Jugar → mundo local normal (sin tocar F8): debe cargar sin oscurecer.
2. Dentro del mundo, pulsar `M` una vez: **un** diálogo. Pulsarlo y soltarlo otra vez: otro (no tres).
3. Mantener `M` pulsado 2 s: debe seguir abriendo uno solo (el flanco de subida elimina el auto-repeat).
4. Host: crear sala desde el diálogo y **no** pulsar F8 después. F8 reconstruye el runtime y destruye la sala
   de relay; si quieres F8 como atajo de hosteo, debería llamar a `JoinOrHostRoom` con código, no a
   `StartNetwork`.
5. Cliente: unirse al código que aparece en el diálogo del Host.
