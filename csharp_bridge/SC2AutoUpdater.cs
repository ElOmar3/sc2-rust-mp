using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Engine;

namespace Game
{
    /// <summary>
    /// Parsed remote update manifest from https://laniatek.online/sc2/version.json.
    /// </summary>
    public sealed class SC2UpdateManifest
    {
        public string Version { get; set; } = string.Empty;
        public int ProtocolVersion { get; set; }
        public string MinApiVersion { get; set; } = string.Empty;
        public string ReleasedAt { get; set; } = string.Empty;
        public string DownloadUrl { get; set; } = string.Empty;
        public string ReleaseNotesUrl { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public string Changelog { get; set; } = string.Empty;
    }

    public enum SC2UpdateState
    {
        Idle = 0,
        Checking = 1,
        UpToDate = 2,
        UpdateAvailable = 3,
        Downloading = 4,
        InstalledRestartRequired = 5,
        PendingRestartRequired = 6,
        Failed = 7
    }

    /// <summary>
    /// Asynchronous in-game auto-updater for SC2-NetCore (Windows &amp; Android).
    /// - Queries https://laniatek.online/sc2/version.json with a 5s timeout at startup (silent on offline).
    /// - Performs SemVer 2.0.0 comparison and protocol_version validation.
    /// - Downloads .scmod to SC2NetCore.scmod.tmp with progress and mandatory SHA-256 + size validation.
    /// - Replaces directly when unlocked (Android &amp; SC-API 1.9.5.1 Windows) or stages SC2NetCore.scmod.pending
    ///   with a silent post-exit updater script on Windows if the file is locked.
    /// </summary>
    public static class SC2AutoUpdater
    {
        public const string ManifestUrl = "https://laniatek.online/sc2/version.json";
        public const int CurrentProtocolVersion = 1;
        private const long MaxDownloadBytes = 128L * 1024L * 1024L;
        private const string ModPackageName = "com.sc2.netcore";

        private static readonly object s_lock = new();
        private static readonly HttpClient s_checkClient = CreateHttpClient(TimeSpan.FromSeconds(5));
        private static readonly HttpClient s_downloadClient = CreateHttpClient(TimeSpan.FromSeconds(90));

        private static SC2UpdateState s_state = SC2UpdateState.Idle;
        private static SC2UpdateManifest s_latestManifest;
        private static string s_statusMessage = string.Empty;
        private static string s_lastError = string.Empty;
        private static string s_targetScmodPath = string.Empty;
        private static string s_pendingScmodPath = string.Empty;
        private static float s_downloadProgress;
        private static long s_downloadedBytes;
        private static long s_totalBytes;
        private static bool s_startupCheckStarted;

        // Main-thread UI action queue so background tasks never mutate Survivalcraft widgets directly.
        private static readonly Queue<Action> s_mainThreadActions = new();
#if SC2_EXTERNAL_REFS
        private static BusyDialog s_activeBusyDialog;
#endif

        public static SC2UpdateState State
        {
            get { lock (s_lock) return s_state; }
        }

        public static SC2UpdateManifest LatestManifest
        {
            get { lock (s_lock) return s_latestManifest; }
        }

        public static bool IsUpdateAvailable
        {
            get
            {
                lock (s_lock)
                {
                    return s_state == SC2UpdateState.UpdateAvailable && s_latestManifest != null;
                }
            }
        }

        public static bool IsRestartRequired
        {
            get
            {
                lock (s_lock)
                {
                    return s_state == SC2UpdateState.InstalledRestartRequired
                        || s_state == SC2UpdateState.PendingRestartRequired;
                }
            }
        }

        public static bool IsPendingWindowsApply
        {
            get
            {
                lock (s_lock)
                {
                    return s_state == SC2UpdateState.PendingRestartRequired
                        && !string.IsNullOrEmpty(s_pendingScmodPath);
                }
            }
        }

        public static string StatusMessage
        {
            get { lock (s_lock) return s_statusMessage; }
        }

        public static string AvailableVersionText
        {
            get
            {
                lock (s_lock)
                {
                    return s_latestManifest?.Version ?? string.Empty;
                }
            }
        }

        private static HttpClient CreateHttpClient(TimeSpan timeout)
        {
            var client = new HttpClient { Timeout = timeout };
            try
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd($"SC2-NetCore/{SubsystemMultiplayerBridge.ModVersion}");
                client.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue
                {
                    NoCache = true
                };
            }
            catch { }
            return client;
        }

        /// <summary>
        /// Fires a single non-blocking startup check (5s timeout, completely silent when offline).
        /// </summary>
        public static void StartBackgroundCheck()
        {
            lock (s_lock)
            {
                if (s_startupCheckStarted) return;
                s_startupCheckStarted = true;
            }
            CheckForUpdatesAsync(userInitiated: false);
        }

        /// <summary>
        /// Checks https://laniatek.online/sc2/version.json asynchronously.
        /// When userInitiated is false, network errors fail silently.
        /// </summary>
        public static void CheckForUpdatesAsync(bool userInitiated)
        {
            lock (s_lock)
            {
                if (s_state == SC2UpdateState.Checking || s_state == SC2UpdateState.Downloading)
                {
                    return;
                }
                s_state = SC2UpdateState.Checking;
                s_lastError = string.Empty;
                s_statusMessage = userInitiated ? "Buscando actualizaciones..." : string.Empty;
            }

            Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    string cacheBustUrl = $"{ManifestUrl}?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
                    using HttpResponseMessage resp = await s_checkClient.GetAsync(cacheBustUrl, cts.Token).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        HandleCheckFailure(userInitiated, $"HTTP {(int)resp.StatusCode}");
                        return;
                    }

                    string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    if (!TryParseManifest(json, out SC2UpdateManifest manifest, out string parseError))
                    {
                        HandleCheckFailure(userInitiated, parseError);
                        return;
                    }

                    int cmp = CompareSemVer(manifest.Version, SubsystemMultiplayerBridge.ModVersion);
                    if (cmp > 0)
                    {
                        lock (s_lock)
                        {
                            s_latestManifest = manifest;
                            s_state = SC2UpdateState.UpdateAvailable;
                            s_statusMessage = $"Nueva version disponible: v{manifest.Version}";
                        }
                        Log.Information($"[SC2-Updater] Update available: v{manifest.Version} (current: v{SubsystemMultiplayerBridge.ModVersion}, protocol={manifest.ProtocolVersion}).");
                    }
                    else
                    {
                        lock (s_lock)
                        {
                            s_latestManifest = manifest;
                            s_state = SC2UpdateState.UpToDate;
                            s_statusMessage = $"Actualizado (v{SubsystemMultiplayerBridge.ModVersion})";
                        }
                        if (userInitiated)
                        {
                            Log.Information($"[SC2-Updater] Already up to date (local=v{SubsystemMultiplayerBridge.ModVersion}, remote=v{manifest.Version}).");
                        }
                    }
                }
                catch (Exception ex)
                {
                    HandleCheckFailure(userInitiated, ex.Message);
                }
            });
        }

        private static void HandleCheckFailure(bool userInitiated, string reason)
        {
            lock (s_lock)
            {
                if (userInitiated)
                {
                    s_state = SC2UpdateState.Failed;
                    s_lastError = reason ?? "Error de red";
                    s_statusMessage = "Sin conexion al servidor de actualizaciones.";
                }
                else
                {
                    // Silent failure on startup when offline
                    s_state = SC2UpdateState.Idle;
                    s_lastError = string.Empty;
                    s_statusMessage = string.Empty;
                }
            }

            if (userInitiated)
            {
                Log.Warning($"[SC2-Updater] Manual update check failed: {reason}");
            }
        }

        /// <summary>
        /// Pumps main-thread dialogs and download progress updates safely.
        /// Call from MainMenuScreen / MultiplayerMenuDialog / SubsystemUpdate on the UI thread.
        /// </summary>
        public static void TickUi()
        {
            while (true)
            {
                Action action = null;
                lock (s_lock)
                {
                    if (s_mainThreadActions.Count > 0)
                    {
                        action = s_mainThreadActions.Dequeue();
                    }
                }
                if (action == null) break;
                try { action(); } catch (Exception ex) { Log.Warning($"[SC2-Updater] UI action error: {ex.Message}"); }
            }

#if SC2_EXTERNAL_REFS
            if (s_activeBusyDialog != null)
            {
                SC2UpdateState st;
                float pct;
                long dl;
                long tot;
                string ver;
                lock (s_lock)
                {
                    st = s_state;
                    pct = s_downloadProgress;
                    dl = s_downloadedBytes;
                    tot = s_totalBytes;
                    ver = s_latestManifest?.Version ?? string.Empty;
                }

                if (st == SC2UpdateState.Downloading)
                {
                    string mbDl = (dl / (1024.0 * 1024.0)).ToString("F2", CultureInfo.InvariantCulture);
                    if (tot > 0)
                    {
                        string mbTot = (tot / (1024.0 * 1024.0)).ToString("F2", CultureInfo.InvariantCulture);
                        int p = Math.Clamp((int)MathF.Round(pct * 100f), 0, 100);
                        s_activeBusyDialog.SmallMessage = $"Descargando SC2-NetCore v{ver}... {p}% ({mbDl} / {mbTot} MB)\nVerificacion SHA-256 obligatoria al finalizar.";
                    }
                    else
                    {
                        s_activeBusyDialog.SmallMessage = $"Descargando SC2-NetCore v{ver}... ({mbDl} MB)";
                    }
                }
            }
#endif
        }

        /// <summary>
        /// Opens the 1-tap update confirmation dialog (or restart prompt if already downloaded).
        /// </summary>
        public static void OpenUpdatePromptDialog()
        {
#if SC2_EXTERNAL_REFS
            SC2UpdateManifest manifest;
            SC2UpdateState state;
            lock (s_lock)
            {
                manifest = s_latestManifest;
                state = s_state;
            }

            if (state == SC2UpdateState.PendingRestartRequired)
            {
                ShowPendingWindowsRestartDialog(manifest?.Version ?? string.Empty);
                return;
            }

            if (state == SC2UpdateState.InstalledRestartRequired)
            {
                ShowInstalledRestartDialog(manifest?.Version ?? string.Empty);
                return;
            }

            if (manifest == null || state != SC2UpdateState.UpdateAvailable)
            {
                return;
            }

            string changelog = SummarizeChangelog(manifest.Changelog, 260);
            string sizeLabel = manifest.SizeBytes > 0
                ? $"{(manifest.SizeBytes / (1024.0 * 1024.0)).ToString("F2", CultureInfo.InvariantCulture)} MB"
                : "desconocido";
            string protoNote = manifest.ProtocolVersion != CurrentProtocolVersion
                ? $"\nAviso: cambia protocolo de red v{CurrentProtocolVersion} -> v{manifest.ProtocolVersion}."
                : string.Empty;

            string body = $"Version actual: v{SubsystemMultiplayerBridge.ModVersion}\n"
                + $"Nueva version: v{manifest.Version} ({sizeLabel})\n\n"
                + $"Novedades:\n{changelog}{protoNote}";

            var dlg = new MessageDialog(
                $"Actualizar a v{manifest.Version}",
                body,
                "Actualizar ahora",
                "Mas tarde",
                new Vector2(540f, 360f),
                btn =>
                {
                    if (btn == MessageDialogButton.Button1)
                    {
                        BeginDownloadAndInstall(manifest);
                    }
                });
            DialogsManager.ShowDialog(null, dlg);
#endif
        }

        private static void BeginDownloadAndInstall(SC2UpdateManifest manifest)
        {
#if SC2_EXTERNAL_REFS
            if (manifest == null) return;

            string targetPath = ResolveCurrentScmodSystemPath();
            if (string.IsNullOrEmpty(targetPath))
            {
                DialogsManager.ShowDialog(null, new MessageDialog(
                    "Error de actualizacion",
                    "No se pudo localizar la ruta de SC2NetCore.scmod en la carpeta Mods.",
                    "Aceptar",
                    null,
                    null));
                return;
            }

            lock (s_lock)
            {
                if (s_state == SC2UpdateState.Downloading) return;
                s_state = SC2UpdateState.Downloading;
                s_downloadProgress = 0f;
                s_downloadedBytes = 0;
                s_totalBytes = manifest.SizeBytes;
                s_targetScmodPath = targetPath;
                s_statusMessage = $"Descargando v{manifest.Version}...";
            }

            s_activeBusyDialog = new BusyDialog(
                $"Actualizando a v{manifest.Version}",
                "Conectando con el servidor de descargas...");
            DialogsManager.ShowDialog(null, s_activeBusyDialog);

            Task.Run(async () => await DownloadVerifyAndInstallAsync(manifest, targetPath).ConfigureAwait(false));
#endif
        }

        private static async Task DownloadVerifyAndInstallAsync(SC2UpdateManifest manifest, string targetScmodPath)
        {
            string tmpPath = targetScmodPath + ".tmp";
            try
            {
                string dir = Path.GetDirectoryName(targetScmodPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                TryDeleteFileSilent(tmpPath);

                using HttpResponseMessage resp = await s_downloadClient
                    .GetAsync(manifest.DownloadUrl, HttpCompletionOption.ResponseHeadersRead)
                    .ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    throw new IOException($"Servidor respondio HTTP {(int)resp.StatusCode}");
                }

                long contentLen = resp.Content.Headers.ContentLength ?? manifest.SizeBytes;
                if (contentLen > MaxDownloadBytes)
                {
                    throw new IOException("El archivo excede el tamano maximo permitido.");
                }

                long downloaded = 0;
                using (Stream remoteStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (FileStream fs = new(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    byte[] buffer = new byte[65536];
                    int read;
                    while ((read = await remoteStream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                    {
                        downloaded += read;
                        if (downloaded > MaxDownloadBytes)
                        {
                            throw new IOException("La descarga excedio el limite de seguridad.");
                        }
                        await fs.WriteAsync(buffer, 0, read).ConfigureAwait(false);
                        lock (s_lock)
                        {
                            s_downloadedBytes = downloaded;
                            s_totalBytes = contentLen > 0 ? contentLen : manifest.SizeBytes;
                            s_downloadProgress = s_totalBytes > 0 ? Math.Clamp((float)downloaded / s_totalBytes, 0f, 1f) : 0f;
                        }
                    }
                    await fs.FlushAsync().ConfigureAwait(false);
                }

                // Mandatory size verification
                FileInfo fi = new(tmpPath);
                if (!fi.Exists || fi.Length <= 0)
                {
                    throw new IOException("El archivo descargado esta vacio.");
                }
                if (manifest.SizeBytes > 0 && fi.Length != manifest.SizeBytes)
                {
                    TryDeleteFileSilent(tmpPath);
                    throw new IOException($"Tamano invalido (esperado {manifest.SizeBytes} B, recibido {fi.Length} B). Descarga descartada.");
                }

                // Mandatory SHA-256 verification
                string actualSha256;
                using (FileStream verifyStream = File.OpenRead(tmpPath))
                {
                    byte[] hash = await SHA256.HashDataAsync(verifyStream).ConfigureAwait(false);
                    actualSha256 = Convert.ToHexString(hash);
                }

                if (!string.Equals(actualSha256, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFileSilent(tmpPath);
                    throw new IOException("El hash SHA-256 no coincide con el manifiesto oficial. Descarga abortada por seguridad.");
                }

                Log.Information($"[SC2-Updater] Verified SHA-256 ({actualSha256}) and size ({fi.Length} B) for v{manifest.Version}.");

                // Platform-aware installation
                if (!OperatingSystem.IsWindows())
                {
                    // Android / Unix: atomic replacement over the active .scmod
                    ReplaceFileAtomicOrCopy(tmpPath, targetScmodPath);
                    lock (s_lock)
                    {
                        s_state = SC2UpdateState.InstalledRestartRequired;
                        s_statusMessage = $"v{manifest.Version} instalada: reinicia Survivalcraft.";
                    }
                    EnqueueMainThread(() =>
                    {
                        HideBusyDialog();
                        ShowInstalledRestartDialog(manifest.Version);
                    });
                }
                else
                {
                    // Windows: try direct atomic replace first; fall back to .pending + post-exit script if locked
                    bool replacedDirectly = TryDirectReplaceWindows(tmpPath, targetScmodPath);
                    if (replacedDirectly)
                    {
                        lock (s_lock)
                        {
                            s_state = SC2UpdateState.InstalledRestartRequired;
                            s_pendingScmodPath = string.Empty;
                            s_statusMessage = $"v{manifest.Version} instalada: reinicia Survivalcraft.";
                        }
                        EnqueueMainThread(() =>
                        {
                            HideBusyDialog();
                            ShowInstalledRestartDialog(manifest.Version);
                        });
                    }
                    else
                    {
                        string pendingPath = targetScmodPath + ".pending";
                        File.Move(tmpPath, pendingPath, overwrite: true);
                        lock (s_lock)
                        {
                            s_state = SC2UpdateState.PendingRestartRequired;
                            s_pendingScmodPath = pendingPath;
                            s_statusMessage = $"v{manifest.Version} lista: reinicia para aplicar.";
                        }
                        Log.Information($"[SC2-Updater] Target .scmod is locked on Windows; staged pending update at '{pendingPath}'.");
                        EnqueueMainThread(() =>
                        {
                            HideBusyDialog();
                            ShowPendingWindowsRestartDialog(manifest.Version);
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                TryDeleteFileSilent(tmpPath);
                Log.Warning($"[SC2-Updater] Update install aborted: {ex.Message}");
                lock (s_lock)
                {
                    s_state = s_latestManifest != null ? SC2UpdateState.UpdateAvailable : SC2UpdateState.Failed;
                    s_lastError = ex.Message;
                    s_statusMessage = "Error al descargar/verificar actualizacion.";
                }
                EnqueueMainThread(() =>
                {
                    HideBusyDialog();
#if SC2_EXTERNAL_REFS
                    DialogsManager.ShowDialog(null, new MessageDialog(
                        "Actualizacion cancelada",
                        $"No se pudo completar la actualizacion:\n{ex.Message}",
                        "Aceptar",
                        null,
                        null));
#endif
                });
            }
        }

        private static bool TryDirectReplaceWindows(string tmpPath, string targetPath)
        {
            try
            {
                File.Move(tmpPath, targetPath, overwrite: true);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static void ReplaceFileAtomicOrCopy(string tmpPath, string targetPath)
        {
            try
            {
                File.Move(tmpPath, targetPath, overwrite: true);
            }
            catch
            {
                File.Copy(tmpPath, targetPath, overwrite: true);
                TryDeleteFileSilent(tmpPath);
            }
        }

        private static void ShowInstalledRestartDialog(string version)
        {
#if SC2_EXTERNAL_REFS
            if (OperatingSystem.IsWindows())
            {
                var dlg = new MessageDialog(
                    "Actualizacion instalada",
                    $"SC2-NetCore v{version} se instalo correctamente.\nReinicia Survivalcraft para aplicar la nueva version.",
                    "Reiniciar ahora",
                    "Mas tarde",
                    btn =>
                    {
                        if (btn == MessageDialogButton.Button1)
                        {
                            TriggerWindowsRestart(applyPending: false);
                        }
                    });
                DialogsManager.ShowDialog(null, dlg);
            }
            else
            {
                var dlg = new MessageDialog(
                    "Actualizacion instalada",
                    $"SC2-NetCore v{version} instalada correctamente.\nReinicia Survivalcraft para aplicarla.",
                    "Aceptar",
                    null,
                    null);
                DialogsManager.ShowDialog(null, dlg);
            }
#endif
        }

        private static void ShowPendingWindowsRestartDialog(string version)
        {
#if SC2_EXTERNAL_REFS
            var dlg = new MessageDialog(
                "Reiniciar para aplicar actualizacion",
                $"SC2-NetCore v{version} fue descargada y verificada.\nEl archivo .scmod esta en uso por Windows; al reiniciar se reemplazara automaticamente.",
                "Reiniciar y aplicar actualizacion",
                "Mas tarde",
                btn =>
                {
                    if (btn == MessageDialogButton.Button1)
                    {
                        TriggerWindowsRestart(applyPending: true);
                    }
                });
            DialogsManager.ShowDialog(null, dlg);
#endif
        }

        /// <summary>
        /// Launches a short silent Windows batch helper that waits for this Survivalcraft.exe PID to exit,
        /// replaces SC2NetCore.scmod from SC2NetCore.scmod.pending (when applyPending is true), relaunches
        /// the game executable, and deletes itself.
        /// </summary>
        public static void TriggerWindowsRestart(bool applyPending)
        {
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                string exePath = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exePath))
                {
                    exePath = Process.GetCurrentProcess().MainModule?.FileName;
                }
                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                {
                    Log.Warning("[SC2-Updater] Could not determine Survivalcraft executable path for auto-restart.");
                    return;
                }

                string targetPath;
                string pendingPath;
                lock (s_lock)
                {
                    targetPath = s_targetScmodPath;
                    pendingPath = s_pendingScmodPath;
                }

                int pid = Environment.ProcessId;
                string scriptPath = Path.Combine(Path.GetTempPath(), $"sc2_apply_update_{pid}.cmd");
                string exeDir = Path.GetDirectoryName(exePath) ?? string.Empty;

                var sb = new StringBuilder();
                sb.AppendLine("@echo off");
                sb.AppendLine("setlocal");
                sb.AppendLine($"set \"PID={pid}\"");
                sb.AppendLine("for /L %%i in (1,1,40) do (");
                sb.AppendLine("  tasklist /FI \"PID eq %PID%\" 2>NUL | find \"%PID%\" >NUL");
                sb.AppendLine("  if errorlevel 1 goto :exited");
                sb.AppendLine("  ping -n 1 -w 500 127.0.0.1 >NUL");
                sb.AppendLine(")");
                sb.AppendLine(":exited");
                if (applyPending && !string.IsNullOrEmpty(pendingPath) && !string.IsNullOrEmpty(targetPath))
                {
                    sb.AppendLine($"set \"PENDING={EscapeCmdValue(pendingPath)}\"");
                    sb.AppendLine($"set \"TARGET={EscapeCmdValue(targetPath)}\"");
                    sb.AppendLine("for /L %%r in (1,1,10) do (");
                    sb.AppendLine("  if exist \"%PENDING%\" (");
                    sb.AppendLine("    move /Y \"%PENDING%\" \"%TARGET%\" >NUL 2>&1");
                    sb.AppendLine("    if not errorlevel 1 goto :relaunch");
                    sb.AppendLine("    ping -n 1 -w 300 127.0.0.1 >NUL");
                    sb.AppendLine("  )");
                    sb.AppendLine(")");
                }
                sb.AppendLine(":relaunch");
                sb.AppendLine($"start \"\" /D \"{EscapeCmdValue(exeDir)}\" \"{EscapeCmdValue(exePath)}\"");
                sb.AppendLine("del \"%~f0\" >NUL 2>&1");

                File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(false));

                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c \"\"{scriptPath}\"\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                Process.Start(psi);

#if SC2_EXTERNAL_REFS
                Window.Close();
#endif
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-Updater] Failed to launch Windows restart helper: {ex.Message}");
            }
        }

        private static string EscapeCmdValue(string value)
        {
            return (value ?? string.Empty).Replace("\"", string.Empty).Replace("%", "%%");
        }

        private static string ResolveCurrentScmodSystemPath()
        {
#if SC2_EXTERNAL_REFS
            try
            {
                if (ModsManager.GetModEntity(ModPackageName, out ModEntity entity) && entity != null)
                {
                    string resolved = TryResolveStoragePath(entity.ModFilePath);
                    if (!string.IsNullOrEmpty(resolved))
                    {
                        return resolved;
                    }
                }

                if (ModsManager.ModListAll != null)
                {
                    for (int i = 0; i < ModsManager.ModListAll.Count; i++)
                    {
                        ModEntity candidate = ModsManager.ModListAll[i];
                        if (candidate?.modInfo != null
                            && string.Equals(candidate.modInfo.PackageName, ModPackageName, StringComparison.OrdinalIgnoreCase))
                        {
                            string resolved = TryResolveStoragePath(candidate.ModFilePath);
                            if (!string.IsNullOrEmpty(resolved))
                            {
                                return resolved;
                            }
                        }
                    }
                }

                if (!string.IsNullOrEmpty(ModsManager.ModsPath))
                {
                    string combined = Storage.CombinePaths(ModsManager.ModsPath, "SC2NetCore.scmod");
                    string resolved = TryResolveStoragePath(combined);
                    if (!string.IsNullOrEmpty(resolved))
                    {
                        return resolved;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-Updater] Path resolution notice: {ex.Message}");
            }
#endif
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                if (!string.IsNullOrEmpty(baseDir))
                {
                    return Path.Combine(baseDir, "Mods", "SC2NetCore.scmod");
                }
            }
            catch { }
            return string.Empty;
        }

#if SC2_EXTERNAL_REFS
        private static string TryResolveStoragePath(string storageOrOsPath)
        {
            if (string.IsNullOrWhiteSpace(storageOrOsPath)) return string.Empty;
            try
            {
                if (Path.IsPathRooted(storageOrOsPath) && !storageOrOsPath.StartsWith("app:", StringComparison.OrdinalIgnoreCase) && !storageOrOsPath.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && !storageOrOsPath.StartsWith("android:", StringComparison.OrdinalIgnoreCase))
                {
                    return storageOrOsPath;
                }
                string sys = Storage.GetSystemPath(storageOrOsPath);
                if (!string.IsNullOrWhiteSpace(sys))
                {
                    return sys;
                }
            }
            catch { }
            return string.Empty;
        }
#endif

        private static void EnqueueMainThread(Action action)
        {
            if (action == null) return;
            lock (s_lock)
            {
                s_mainThreadActions.Enqueue(action);
            }
        }

        private static void HideBusyDialog()
        {
#if SC2_EXTERNAL_REFS
            if (s_activeBusyDialog != null)
            {
                try { DialogsManager.HideDialog(s_activeBusyDialog); } catch { }
                s_activeBusyDialog = null;
            }
#endif
        }

        private static void TryDeleteFileSilent(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch { }
        }

        private static string SummarizeChangelog(string changelog, int maxChars)
        {
            if (string.IsNullOrWhiteSpace(changelog))
            {
                return "Mejoras de estabilidad y correcciones.";
            }
            string trimmed = changelog.Trim();
            if (trimmed.Length <= maxChars) return trimmed;
            return trimmed.Substring(0, maxChars - 3).TrimEnd() + "...";
        }

        public static bool TryParseManifest(string json, out SC2UpdateManifest manifest, out string error)
        {
            manifest = null;
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "Manifiesto vacio.";
                return false;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    error = "Formato JSON invalido.";
                    return false;
                }

                string version = ReadString(root, "version");
                int protocolVersion = ReadInt(root, "protocol_version");
                string downloadUrl = ReadString(root, "download_url");
                string sha256 = ReadString(root, "sha256").Trim();
                long sizeBytes = ReadLong(root, "size_bytes");

                if (string.IsNullOrWhiteSpace(version))
                {
                    error = "Falta campo version.";
                    return false;
                }
                if (protocolVersion <= 0)
                {
                    error = "protocol_version invalido.";
                    return false;
                }
                if (string.IsNullOrWhiteSpace(downloadUrl)
                    || !downloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    error = "download_url debe usar HTTPS.";
                    return false;
                }
                if (sha256.Length != 64 || !IsHexString(sha256))
                {
                    error = "Campo sha256 invalido.";
                    return false;
                }

                manifest = new SC2UpdateManifest
                {
                    Version = version.Trim(),
                    ProtocolVersion = protocolVersion,
                    MinApiVersion = ReadString(root, "min_api_version"),
                    ReleasedAt = ReadString(root, "released_at"),
                    DownloadUrl = downloadUrl.Trim(),
                    ReleaseNotesUrl = ReadString(root, "release_notes_url"),
                    Sha256 = sha256.ToUpperInvariant(),
                    SizeBytes = sizeBytes,
                    Changelog = ReadString(root, "changelog")
                };
                return true;
            }
            catch (Exception ex)
            {
                error = $"Error JSON: {ex.Message}";
                return false;
            }
        }

        private static string ReadString(JsonElement root, string name)
        {
            return root.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
                ? (prop.GetString() ?? string.Empty)
                : string.Empty;
        }

        private static int ReadInt(JsonElement root, string name)
        {
            return root.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v)
                ? v
                : 0;
        }

        private static long ReadLong(JsonElement root, string name)
        {
            return root.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long v)
                ? v
                : 0L;
        }

        private static bool IsHexString(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        /// <summary>
        /// SemVer 2.0.0 comparison (e.g. 1.0.0-beta.1 &lt; 1.0.0-beta.2 &lt; 1.0.0-beta.10 &lt; 1.0.0-rc.1 &lt; 1.0.0).
        /// Returns &gt; 0 when a &gt; b, &lt; 0 when a &lt; b, 0 when equal.
        /// </summary>
        public static int CompareSemVer(string a, string b)
        {
            ParseSemVer(a, out int aMaj, out int aMin, out int aPat, out string[] aPre);
            ParseSemVer(b, out int bMaj, out int bMin, out int bPat, out string[] bPre);

            int c = aMaj.CompareTo(bMaj);
            if (c != 0) return c;
            c = aMin.CompareTo(bMin);
            if (c != 0) return c;
            c = aPat.CompareTo(bPat);
            if (c != 0) return c;

            bool aHasPre = aPre.Length > 0;
            bool bHasPre = bPre.Length > 0;
            if (!aHasPre && !bHasPre) return 0;
            if (!aHasPre) return 1;
            if (!bHasPre) return -1;

            int minLen = Math.Min(aPre.Length, bPre.Length);
            for (int i = 0; i < minLen; i++)
            {
                bool aNum = long.TryParse(aPre[i], NumberStyles.None, CultureInfo.InvariantCulture, out long aVal);
                bool bNum = long.TryParse(bPre[i], NumberStyles.None, CultureInfo.InvariantCulture, out long bVal);

                if (aNum && bNum)
                {
                    c = aVal.CompareTo(bVal);
                    if (c != 0) return c;
                }
                else if (aNum != bNum)
                {
                    return aNum ? -1 : 1;
                }
                else
                {
                    c = string.Compare(aPre[i], bPre[i], StringComparison.OrdinalIgnoreCase);
                    if (c != 0) return c;
                }
            }

            return aPre.Length.CompareTo(bPre.Length);
        }

        private static void ParseSemVer(string raw, out int major, out int minor, out int patch, out string[] prerelease)
        {
            major = 0;
            minor = 0;
            patch = 0;
            prerelease = Array.Empty<string>();
            if (string.IsNullOrWhiteSpace(raw)) return;

            string s = raw.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(1);
            }

            int plusIdx = s.IndexOf('+');
            if (plusIdx >= 0)
            {
                s = s.Substring(0, plusIdx);
            }

            string core = s;
            int dashIdx = s.IndexOf('-');
            if (dashIdx >= 0)
            {
                core = s.Substring(0, dashIdx);
                string prePart = s.Substring(dashIdx + 1);
                if (!string.IsNullOrEmpty(prePart))
                {
                    prerelease = prePart.Split('.', StringSplitOptions.RemoveEmptyEntries);
                }
            }

            string[] nums = core.Split('.');
            if (nums.Length > 0) int.TryParse(nums[0], NumberStyles.None, CultureInfo.InvariantCulture, out major);
            if (nums.Length > 1) int.TryParse(nums[1], NumberStyles.None, CultureInfo.InvariantCulture, out minor);
            if (nums.Length > 2) int.TryParse(nums[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch);
        }
    }
}
