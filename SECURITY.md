# Política de Seguridad — SC2-NetCore

La seguridad del protocolo de red, del servidor Relay (`sc_relay_server`) y del sistema de actualización in-game es una prioridad en **SC2-NetCore**.

## Versiones soportadas

| Versión | Estado de soporte de seguridad |
| --- | --- |
| `1.0.0-beta.1` (y última beta/release) | Soportada activamente |
| Versiones anteriores / no oficiales | No soportadas |

## Cómo reportar una vulnerabilidad de forma privada

**Por favor, NO abras un Issue público ni publiques detalles explotables en redes o foros** si descubres una vulnerabilidad de red, denegación de servicio, falsificación de paquetes, escalación de privilegios en el Relay o fallo de integridad en el auto-updater.

Para reportar una vulnerabilidad de manera privada y responsable:

1. **GitHub Private Vulnerability Reporting (método preferido):**
   - Ve a la pestaña **Security** del repositorio en GitHub → **Advisories** → **Report a vulnerability**.
2. **Si el canal privado de GitHub no estuviera disponible:**
   - Utiliza el formulario o contacto oficial indicado en [https://laniatek.online](https://laniatek.online) indicando en el asunto `[SECURITY] SC2-NetCore`.

## Qué incluir en tu reporte

Para ayudarnos a reproducir y corregir el problema rápidamente, incluye:
- Descripción clara del impacto y vector de ataque (protocolo UDP, Relay, cliente C#, FFI Rust o auto-updater).
- Versión exacta de SC2-NetCore y plataforma afectada (Windows / Android / Linux Relay).
- Pasos mínimos para reproducir el fallo o prueba de concepto (PoC) segura.

## Compromiso de respuesta

- Confirmaremos la recepción del reporte lo antes posible y evaluaremos su severidad.
- Te mantendremos informado del progreso hasta publicar el parche correspondiente y coordinar la divulgación responsable.
- Verifica siempre la autenticidad de tus descargas oficiales comparando el hash **SHA-256** publicado en `https://laniatek.online/sc2/version.json` y en los Releases oficiales de GitHub.
