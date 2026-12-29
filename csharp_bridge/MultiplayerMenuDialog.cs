using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Engine;
using Game;
using TemplatesDatabase;

namespace Game
{
    /// <summary>
    /// Cross-platform Multiplayer Dialog compatible with both Mouse and Touch inputs.
    /// Uses native Survivalcraft 2 Widgets and TextBoxDialog for text entry.
    /// Supports:
    /// 1. Persistent Nickname (sc2_profile.json) &amp; Real-time Room Chat (Packet 0x0F).
    /// 2. 6-character room codes via Anti-CGNAT Relay Hub &amp; Playit.gg Smart Codes.
    /// 3. Host live controls: PvP, GameMode, TimeOfDayMode, Player Kick roster, and Clean Room Close.
    /// </summary>
    public class MultiplayerMenuDialog : Dialog
    {
        private enum PendingConnectionKind
        {
            None = 0,
            Relay = 1,
            LanDirect = 2,
            Playit = 3
        }

        // Profile, Chat & Touch Teleport controls (Phase 14 / Phase 15.3)
        private readonly ButtonWidget m_nicknameButton;
        private readonly ButtonWidget m_chatButton;
        private readonly ButtonWidget m_teleportToHostButton;

        // Relay Hub controls
        private readonly ButtonWidget m_relayEndpointButton;
        private readonly ButtonWidget m_relayModeToggleButton;
        private readonly ButtonWidget m_createHostButton;
        private readonly ButtonWidget m_enterRoomCodeButton;
        private readonly ButtonWidget m_joinRoomButton;

        // Direct LAN controls (Wi-Fi / Hotspot + UDP broadcast discovery with manual IP fallback)
        private readonly LabelWidget m_lanLocalIpLabel;
        private readonly ButtonWidget m_hostLanButton;
        private readonly ButtonWidget m_scanLanButton;
        private readonly StackPanelWidget m_lanHostsPanel;
        private readonly ButtonWidget m_enterLanIpButton;
        private readonly ButtonWidget m_joinLanButton;
        private readonly List<(string Endpoint, ButtonWidget JoinButton)> m_lanJoinButtons = new();
        private readonly LanHostEntryFFI[] m_lanPollBuffer = new LanHostEntryFFI[16];
        private string m_lastLanListSignature = string.Empty;
        private bool m_lanScanActive;
        private float m_lanPollTimer;
        private float m_lanIpRefreshTimer;
        private string m_detectedLanIp = string.Empty;
        private string m_detectedLanBroadcasts = string.Empty;

        // Playit.gg Serverless controls
        private readonly ButtonWidget m_enterPlayitButton;
        private readonly ButtonWidget m_hostPlayitButton;
        private readonly ButtonWidget m_joinPlayitButton;

        // Combat / PvP, GameMode & TimeOfDayMode authority toggles (Host-controlled)
        private readonly ButtonWidget m_pvpToggleButton;
        private readonly ButtonWidget m_gameModeToggleButton;
        private readonly ButtonWidget m_timeOfDayModeButton;

        // Connected players roster & Host Kick controls (Phase 14)
        private readonly LabelWidget m_rosterHeaderLabel;
        private readonly StackPanelWidget m_rosterPanel;
        private readonly List<(byte PlayerId, ButtonWidget KickButton)> m_kickButtons = new();
        private string m_lastRosterSignature = string.Empty;

        // Auto-updater controls (Phase 17)
        private readonly BevelledButtonWidget m_updateNowButton;
        private readonly ButtonWidget m_checkUpdatesButton;
        private bool m_manualUpdateCheckPending;

        // Host clean room close & dialog close
        private readonly ButtonWidget m_closeRoomButton;
        private readonly LabelWidget m_statusLabel;
        private readonly ButtonWidget m_closeButton;

        private bool m_isWaitingForHandshake = false;
        private float m_handshakeTimer = 0f;
        private float m_hostRelayWaitTimer = 0f;
        private PendingConnectionKind m_pendingConnectionKind = PendingConnectionKind.None;
        private string m_pendingTargetDisplay = string.Empty;

        public static string CurrentRoomCode { get; private set; } = string.Empty;
        public static string CurrentPlayitCode { get; private set; } = string.Empty;
        public static string CurrentLanEndpoint { get; private set; } = string.Empty;
        public static string RelayServerIp { get; set; } = SubsystemMultiplayerBridge.DefaultWanRelayHost;
        public static ushort RelayServerPort { get; set; } = SubsystemMultiplayerBridge.DefaultRelayPort;

        internal static void ClearActiveSessionCodes()
        {
            CurrentRoomCode = string.Empty;
            CurrentPlayitCode = string.Empty;
        }

        internal static void SyncRotatedRoomCode(string rotatedCode)
        {
            if (!string.IsNullOrEmpty(rotatedCode) && rotatedCode.Length == 6)
            {
                CurrentRoomCode = rotatedCode;
            }
        }

        /// <summary>
        /// SC-API has no generic HasDialog&lt;T&gt;, so the live list in DialogsManager.Dialogs is the
        /// only authoritative answer for "is our menu already on screen".
        /// </summary>
        public static bool IsOpen
        {
            get
            {
                ReadOnlyList<Dialog> dialogs = DialogsManager.Dialogs;
                for (int i = 0; i < dialogs.Count; i++)
                {
                    if (dialogs[i] is MultiplayerMenuDialog) return true;
                }
                return false;
            }
        }

        /// <summary>The only entry point allowed to put this dialog on screen.</summary>
        public static void Open()
        {
            if (IsOpen) return;
            DialogsManager.ShowDialog(null, new MultiplayerMenuDialog());
        }

        public MultiplayerMenuDialog()
        {
            SubsystemMultiplayerBridge.EnsureLocalProfileLoaded();
            if (string.IsNullOrEmpty(CurrentLanEndpoint) && !string.IsNullOrEmpty(SubsystemMultiplayerBridge.LastLanEndpoint))
            {
                CurrentLanEndpoint = SubsystemMultiplayerBridge.LastLanEndpoint;
            }
            SubsystemMultiplayerBridge.DetectLocalLanNetwork(out m_detectedLanIp, out m_detectedLanBroadcasts);

            bool isAndroid = OperatingSystem.IsAndroid();
            Vector2 rootSize = ScreensManager.RootWidget != null ? ScreensManager.RootWidget.ActualSize : Vector2.Zero;
            float availW = rootSize.X > 100f ? rootSize.X : 960f;
            float availH = rootSize.Y > 100f ? rootSize.Y : 640f;

            float dialogW = Math.Clamp(availW - 32f, 500f, 600f);
            float dialogH = Math.Clamp(availH - 28f, 320f, 680f);
            float innerW = dialogW - 28f;
            float btnRowFullW = MathF.Min(500f, innerW - 12f);
            float halfW = MathF.Floor((btnRowFullW - 8f) * 0.5f);
            float nickW = MathF.Floor(btnRowFullW * 0.66f);
            float chatW = btnRowFullW - nickW - 8f;
            float btnH = isAndroid ? 40f : 34f;
            float compactBtnH = isAndroid ? 36f : 31f;

            // Reserve pinned top title (~38px) + pinned bottom status & footer (~92px) so
            // Cerrar Sala / Cerrar Menu are ALWAYS visible and tappable on short phone screens.
            float scrollHeight = MathF.Max(160f, dialogH - 134f);

            var canvas = new CanvasWidget
            {
                Size = new Vector2(dialogW, dialogH),
                ClampToBounds = true,
                HorizontalAlignment = WidgetAlignment.Center,
                VerticalAlignment = WidgetAlignment.Center
            };

            var background = new RectangleWidget
            {
                Size = new Vector2(dialogW, dialogH),
                FillColor = new Color(18, 22, 28, 245),
                OutlineColor = new Color(85, 110, 145, 255),
                OutlineThickness = 2.5f
            };
            canvas.Children.Add(background);

            var rootStack = new StackPanelWidget
            {
                Direction = LayoutDirection.Vertical,
                HorizontalAlignment = WidgetAlignment.Center,
                VerticalAlignment = WidgetAlignment.Near,
                ClampToBounds = true,
                Margin = new Vector2(12f, 8f)
            };

            var titleLabel = new LabelWidget
            {
                Text = $"SC2-NetCore v{SubsystemMultiplayerBridge.ModVersion} — Multijugador",
                HorizontalAlignment = WidgetAlignment.Center,
                ClampToBounds = true,
                Ellipsis = true,
                MaxLines = 1,
                FontScale = 0.95f,
                Margin = new Vector2(0f, 4f)
            };
            rootStack.Children.Add(titleLabel);

            // Scrollable body for phone & desktop compatibility (CanvasWidget defines viewport bounds,
            // matching Survivalcraft's native GameMenuDialog layout).
            var scrollHost = new CanvasWidget
            {
                Size = new Vector2(innerW, scrollHeight),
                ClampToBounds = true,
                HorizontalAlignment = WidgetAlignment.Center,
                Margin = new Vector2(0f, 2f)
            };

            var scrollPanel = new ScrollPanelWidget
            {
                Direction = LayoutDirection.Vertical,
                HorizontalAlignment = WidgetAlignment.Stretch,
                VerticalAlignment = WidgetAlignment.Stretch,
                ClampToBounds = true
            };

            var stack = new StackPanelWidget
            {
                Direction = LayoutDirection.Vertical,
                HorizontalAlignment = WidgetAlignment.Center,
                VerticalAlignment = WidgetAlignment.Near,
                ClampToBounds = true,
                Margin = new Vector2(4f, 4f)
            };

            // =================================================================
            // SECCIÓN -1: ACTUALIZACIÓN IN-GAME (AUTO-UPDATER)
            // =================================================================
            m_updateNowButton = CreateMenuButton(
                GetUpdateNowButtonText(),
                btnRowFullW,
                btnH,
                new Vector2(0f, 3f),
                fontScale: 0.88f);
            m_updateNowButton.CenterColor = new Color(24, 134, 182, 242);
            m_updateNowButton.BevelColor = new Color(85, 220, 255, 255);
            m_updateNowButton.Color = Color.White;
            m_updateNowButton.IsVisible = SC2AutoUpdater.IsUpdateAvailable || SC2AutoUpdater.IsRestartRequired;
            stack.Children.Add(m_updateNowButton);

            // =================================================================
            // SECCIÓN 0: PERFIL LOCAL, CHAT Y TELETRANSPORTE AL HOST
            // =================================================================
            var profileRow = new StackPanelWidget
            {
                Direction = LayoutDirection.Horizontal,
                HorizontalAlignment = WidgetAlignment.Center,
                ClampToBounds = true,
                Margin = new Vector2(0f, 3f)
            };

            m_nicknameButton = CreateMenuButton(
                GetNicknameButtonText(),
                nickW,
                btnH,
                Vector2.Zero,
                fontScale: 0.86f);
            profileRow.Children.Add(m_nicknameButton);

            m_chatButton = CreateMenuButton(
                isAndroid ? "Chat" : "Chat (Enter)",
                chatW,
                btnH,
                new Vector2(8f, 0f),
                fontScale: 0.86f);
            profileRow.Children.Add(m_chatButton);
            stack.Children.Add(profileRow);

            m_teleportToHostButton = CreateMenuButton(
                isAndroid ? "Ir al Host (Teletransporte)" : "Ir al Host (F7)",
                btnRowFullW,
                compactBtnH,
                new Vector2(0f, 3f),
                fontScale: 0.86f);
            m_teleportToHostButton.IsVisible = SubsystemMultiplayerBridge.IsRoomActive && GameManager.Project != null;
            stack.Children.Add(m_teleportToHostButton);

            // =================================================================
            // SECCIÓN 1: SALAS ANTI-CGNAT (RELAY HUB)
            // =================================================================
            var relaySectionLabel = new LabelWidget
            {
                Text = "--- Modo 1: Salas con Codigo (Relay) ---",
                HorizontalAlignment = WidgetAlignment.Center,
                ClampToBounds = true,
                FontScale = 0.88f,
                Margin = new Vector2(0f, 3f)
            };
            stack.Children.Add(relaySectionLabel);

            // Full-width Relay endpoint row so domains like relay.laniatek.online:28900 never collide.
            m_relayEndpointButton = CreateMenuButton(
                GetRelayEndpointButtonText(),
                btnRowFullW,
                compactBtnH,
                new Vector2(0f, 2f),
                fontScale: 0.84f);
            stack.Children.Add(m_relayEndpointButton);

            // Dedicated toggle row for switching WAN <-> Local cleanly with ample breathing room.
            m_relayModeToggleButton = CreateMenuButton(
                GetRelayModeToggleButtonText(),
                btnRowFullW,
                compactBtnH,
                new Vector2(0f, 2f),
                fontScale: 0.86f);
            stack.Children.Add(m_relayModeToggleButton);

            m_enterRoomCodeButton = CreateMenuButton(
                GetRoomCodeButtonText(),
                btnRowFullW,
                compactBtnH,
                new Vector2(0f, 2f),
                fontScale: 0.86f);
            stack.Children.Add(m_enterRoomCodeButton);

            var relayButtonsRow = new StackPanelWidget
            {
                Direction = LayoutDirection.Horizontal,
                HorizontalAlignment = WidgetAlignment.Center,
                ClampToBounds = true,
                Margin = new Vector2(0f, 2f)
            };

            m_createHostButton = CreateMenuButton(
                "Crear Sala (Host)",
                halfW,
                btnH,
                Vector2.Zero,
                fontScale: 0.86f);
            relayButtonsRow.Children.Add(m_createHostButton);

            m_joinRoomButton = CreateMenuButton(
                "Unirse por Codigo",
                halfW,
                btnH,
                new Vector2(8f, 0f),
                fontScale: 0.86f);
            relayButtonsRow.Children.Add(m_joinRoomButton);
            stack.Children.Add(relayButtonsRow);

            // =================================================================
            // SECCIÓN 2: MODO LAN DIRECTO (WI-FI / HOTSPOT SIN RELAY)
            // =================================================================
            var lanSectionLabel = new LabelWidget
            {
                Text = "--- Modo 2: LAN Directo (Wi-Fi / Hotspot) ---",
                HorizontalAlignment = WidgetAlignment.Center,
                ClampToBounds = true,
                FontScale = 0.88f,
                Margin = new Vector2(0f, 5f)
            };
            stack.Children.Add(lanSectionLabel);

            m_lanLocalIpLabel = new LabelWidget
            {
                Text = GetLocalLanIpLabelText(),
                HorizontalAlignment = WidgetAlignment.Center,
                ClampToBounds = true,
                Ellipsis = true,
                MaxLines = 1,
                FontScale = 0.82f,
                Color = string.IsNullOrEmpty(m_detectedLanIp) ? Color.Yellow : Color.Cyan,
                Margin = new Vector2(0f, 2f)
            };
            stack.Children.Add(m_lanLocalIpLabel);

            var lanPrimaryRow = new StackPanelWidget
            {
                Direction = LayoutDirection.Horizontal,
                HorizontalAlignment = WidgetAlignment.Center,
                ClampToBounds = true,
                Margin = new Vector2(0f, 2f)
            };

            m_hostLanButton = CreateMenuButton(
                "Hostear LAN",
                halfW,
                btnH,
                Vector2.Zero,
                fontScale: 0.86f);
            lanPrimaryRow.Children.Add(m_hostLanButton);

            m_scanLanButton = CreateMenuButton(
                "Buscar LAN",
                halfW,
                btnH,
                new Vector2(8f, 0f),
                fontScale: 0.86f);
            lanPrimaryRow.Children.Add(m_scanLanButton);
            stack.Children.Add(lanPrimaryRow);

            m_lanHostsPanel = new StackPanelWidget
            {
                Direction = LayoutDirection.Vertical,
                HorizontalAlignment = WidgetAlignment.Center,
                ClampToBounds = true,
                Margin = new Vector2(0f, 2f)
            };
            stack.Children.Add(m_lanHostsPanel);

            m_enterLanIpButton = CreateMenuButton(
                GetLanEndpointButtonText(),
                btnRowFullW,
                compactBtnH,
                new Vector2(0f, 2f),
                fontScale: 0.84f);
            stack.Children.Add(m_enterLanIpButton);

            m_joinLanButton = CreateMenuButton(
                "Unirse por IP LAN",
                btnRowFullW,
                btnH,
                new Vector2(0f, 2f),
                fontScale: 0.86f);
            stack.Children.Add(m_joinLanButton);

            // =================================================================
            // SECCIÓN 3: MODO PLAYIT.GG (TÚNEL DIRECTO SERVERLESS)
            // =================================================================
            var playitSectionLabel = new LabelWidget
            {
                Text = "--- Modo 3: Playit.gg (Smart Code) ---",
                HorizontalAlignment = WidgetAlignment.Center,
                ClampToBounds = true,
                FontScale = 0.88f,
                Margin = new Vector2(0f, 5f)
            };
            stack.Children.Add(playitSectionLabel);

            m_enterPlayitButton = CreateMenuButton(
                GetPlayitButtonText(),
                btnRowFullW,
                compactBtnH,
                new Vector2(0f, 2f),
                fontScale: 0.84f);
            stack.Children.Add(m_enterPlayitButton);

            var playitButtonsRow = new StackPanelWidget
            {
                Direction = LayoutDirection.Horizontal,
                HorizontalAlignment = WidgetAlignment.Center,
                ClampToBounds = true,
                Margin = new Vector2(0f, 2f)
            };

            m_hostPlayitButton = CreateMenuButton(
                "Hostear Playit",
                halfW,
                btnH,
                Vector2.Zero,
                fontScale: 0.86f);
            playitButtonsRow.Children.Add(m_hostPlayitButton);

            m_joinPlayitButton = CreateMenuButton(
                "Unirse Playit",
                halfW,
                btnH,
                new Vector2(8f, 0f),
                fontScale: 0.86f);
            playitButtonsRow.Children.Add(m_joinPlayitButton);
            stack.Children.Add(playitButtonsRow);

            // =================================================================
            // SECCIÓN 3: REGLAS EN VIVO (PVP, MODO Y CICLO DEL DÍA — HOST)
            // =================================================================
            var rulesRow = new StackPanelWidget
            {
                Direction = LayoutDirection.Horizontal,
                HorizontalAlignment = WidgetAlignment.Center,
                ClampToBounds = true,
                Margin = new Vector2(0f, 5f)
            };

            m_pvpToggleButton = CreateMenuButton(
                GetPvpButtonText(),
                halfW,
                compactBtnH,
                Vector2.Zero,
                fontScale: 0.84f);
            rulesRow.Children.Add(m_pvpToggleButton);

            m_gameModeToggleButton = CreateMenuButton(
                GetGameModeButtonText(),
                halfW,
                compactBtnH,
                new Vector2(8f, 0f),
                fontScale: 0.84f);
            rulesRow.Children.Add(m_gameModeToggleButton);
            stack.Children.Add(rulesRow);

            m_timeOfDayModeButton = CreateMenuButton(
                GetTimeOfDayModeButtonText(),
                btnRowFullW,
                compactBtnH,
                new Vector2(0f, 3f),
                fontScale: 0.86f);
            stack.Children.Add(m_timeOfDayModeButton);

            // =================================================================
            // SECCIÓN 4: JUGADORES CONECTADOS Y EXPULSIÓN (KICK — SOLO HOST)
            // =================================================================
            m_rosterHeaderLabel = new LabelWidget
            {
                Text = "--- Jugadores Conectados ---",
                HorizontalAlignment = WidgetAlignment.Center,
                Margin = new Vector2(0f, 4f)
            };
            stack.Children.Add(m_rosterHeaderLabel);

            m_rosterPanel = new StackPanelWidget
            {
                Direction = LayoutDirection.Vertical,
                HorizontalAlignment = WidgetAlignment.Center,
                Margin = new Vector2(0f, 2f)
            };
            stack.Children.Add(m_rosterPanel);

            // =================================================================
            // SECCIÓN 5: ACTUALIZACIONES MANUALES
            // =================================================================
            m_checkUpdatesButton = CreateMenuButton(
                GetCheckUpdatesButtonText(),
                btnRowFullW,
                compactBtnH,
                new Vector2(0f, 5f),
                fontScale: 0.84f);
            stack.Children.Add(m_checkUpdatesButton);

            scrollPanel.Children.Add(stack);
            scrollHost.Children.Add(scrollPanel);
            rootStack.Children.Add(scrollHost);

            // =================================================================
            // TELEMETRÍA Y CONTROL DE SALA (SIEMPRE VISIBLE EN EL PIE)
            // =================================================================
            m_statusLabel = new LabelWidget
            {
                Text = GetInitialStatusText(),
                HorizontalAlignment = WidgetAlignment.Center,
                ClampToBounds = true,
                FontScale = 0.88f,
                Margin = new Vector2(0f, 4f)
            };
            rootStack.Children.Add(m_statusLabel);

            var footerRow = new StackPanelWidget
            {
                Direction = LayoutDirection.Horizontal,
                HorizontalAlignment = WidgetAlignment.Center,
                ClampToBounds = true,
                Margin = new Vector2(0f, 4f)
            };

            float footerBtnW = MathF.Min(210f, halfW);
            float footerBtnH = isAndroid ? 42f : 36f;

            m_closeRoomButton = CreateMenuButton("Cerrar Sala", footerBtnW, footerBtnH, Vector2.Zero, fontScale: 0.88f);
            m_closeRoomButton.IsVisible = SubsystemMultiplayerBridge.IsRoomActive && SubsystemMultiplayerBridge.IsHost;
            footerRow.Children.Add(m_closeRoomButton);

            m_closeButton = CreateMenuButton("Cerrar Menu", footerBtnW, footerBtnH, new Vector2(8f, 0f), fontScale: 0.88f);
            footerRow.Children.Add(m_closeButton);
            rootStack.Children.Add(footerRow);

            canvas.Children.Add(rootStack);
            Children.Add(canvas);

            if (NativeBridge.IsNativeCoreReady && !SubsystemMultiplayerBridge.IsRoomActive)
            {
                StartOrRefreshLanScan();
            }
            RefreshLanHostsPanel();
            RefreshRosterPanel();
        }

        private void CloseDialogCleanly()
        {
            StopLanScanIfActive();
            DialogsManager.HideDialog(this);
        }

        private void StartOrRefreshLanScan()
        {
            if (!NativeBridge.IsNativeCoreReady) return;
            SubsystemMultiplayerBridge.DetectLocalLanNetwork(out m_detectedLanIp, out m_detectedLanBroadcasts);
            m_lanLocalIpLabel.Text = GetLocalLanIpLabelText();
            m_lanLocalIpLabel.Color = string.IsNullOrEmpty(m_detectedLanIp) ? Color.Yellow : Color.Cyan;
            m_lanScanActive = NativeBridge.LanStartScan(m_detectedLanBroadcasts);
            m_lanPollTimer = 0.5f;
            m_lastLanListSignature = string.Empty;
        }

        private void StopLanScanIfActive()
        {
            if (m_lanScanActive)
            {
                m_lanScanActive = false;
                NativeBridge.LanStopScan();
            }
        }

        public override void Update()
        {
            base.Update();
            SC2AutoUpdater.TickUi();

            bool showUpdateBtn = SC2AutoUpdater.IsUpdateAvailable || SC2AutoUpdater.IsRestartRequired;
            m_updateNowButton.IsVisible = showUpdateBtn;
            if (showUpdateBtn)
            {
                m_updateNowButton.Text = GetUpdateNowButtonText();
            }
            m_checkUpdatesButton.Text = GetCheckUpdatesButtonText();

            if (m_manualUpdateCheckPending && SC2AutoUpdater.State != SC2UpdateState.Checking)
            {
                m_manualUpdateCheckPending = false;
                string updMsg = SC2AutoUpdater.StatusMessage;
                if (!string.IsNullOrEmpty(updMsg))
                {
                    m_statusLabel.Text = updMsg;
                    m_statusLabel.Color = SC2AutoUpdater.IsUpdateAvailable
                        ? Color.Cyan
                        : (SC2AutoUpdater.State == SC2UpdateState.UpToDate ? Color.LightGreen : Color.Yellow);
                }
            }

            if (!NativeBridge.IsNativeCoreReady)
            {
                string err = string.IsNullOrEmpty(NativeBridge.LastNativeLoadError)
                    ? "No se pudo cargar el nucleo nativo (libsc_net_core)."
                    : NativeBridge.LastNativeLoadError;
                m_statusLabel.Text = $"Error motor nativo:\n{TruncateLabel(err, 90)}";
                m_statusLabel.Color = Color.Red;
                if (Window.IsActive && m_closeButton.IsClicked)
                {
                    CloseDialogCleanly();
                }
                return;
            }

            // Periodically poll LAN discovery results and refresh local IP while menu is open
            m_lanIpRefreshTimer += 0.016f;
            if (m_lanIpRefreshTimer >= 5.0f)
            {
                m_lanIpRefreshTimer = 0f;
                SubsystemMultiplayerBridge.DetectLocalLanNetwork(out m_detectedLanIp, out m_detectedLanBroadcasts);
                m_lanLocalIpLabel.Text = GetLocalLanIpLabelText();
                m_lanLocalIpLabel.Color = string.IsNullOrEmpty(m_detectedLanIp) ? Color.Yellow : Color.Cyan;
            }

            if (m_lanScanActive)
            {
                m_lanPollTimer += 0.016f;
                if (m_lanPollTimer >= 0.45f)
                {
                    m_lanPollTimer = 0f;
                    RefreshLanHostsPanel();
                }
            }

            if (m_isWaitingForHandshake)
            {
                m_handshakeTimer += 0.016f;
                if (NativeBridge.PollWorldInfo(out WorldHandshakeFFI handshake))
                {
                    m_isWaitingForHandshake = false;
                    Log.Information($"[SC2-NetCore] World Handshake received from Host! Seed: '{handshake.GetSeedString()}', Mode: {handshake.GameMode}, Spawn: ({handshake.HostX:F2}, {handshake.HostY:F2}, {handshake.HostZ:F2})");
                    LaunchClientGame(in handshake);
                    return;
                }

                if (m_handshakeTimer > 15f)
                {
                    NativeBridge.GetNetworkStats(out _, out uint waitPeers, out byte netStatus);
                    string lastNativeErr = NativeBridge.GetLastNativeError();
                    if (m_pendingConnectionKind == PendingConnectionKind.LanDirect)
                    {
                        if (netStatus == 0 && waitPeers == 0)
                        {
                            string errSuffix = string.IsNullOrEmpty(lastNativeErr) ? string.Empty : $" ({TruncateLabel(lastNativeErr, 48)})";
                            m_statusLabel.Text = $"Sin respuesta LAN de {m_pendingTargetDisplay}{errSuffix}.\nMismo Wi-Fi/Hotspot + Hostear LAN + entrar al mundo.";
                        }
                        else
                        {
                            m_statusLabel.Text = $"Conectado a Host LAN {m_pendingTargetDisplay}.\nEsperando que el Host abra su partida...";
                        }
                    }
                    else if (m_pendingConnectionKind == PendingConnectionKind.Playit)
                    {
                        m_statusLabel.Text = (netStatus == 0 && waitPeers == 0)
                            ? $"Sin respuesta Playit de {TruncateLabel(m_pendingTargetDisplay, 28)}.\nVerifica el tunel Playit y que el Host este activo."
                            : $"Conectado via Playit.\nEsperando que el Host abra su partida...";
                    }
                    else
                    {
                        m_statusLabel.Text = netStatus == 0
                            ? $"Sala {CurrentRoomCode}: el Relay {RelayServerIp}:{RelayServerPort} no responde.\nPara Wi-Fi local usa 'Modo 2: LAN Directo'."
                            : $"Conectado a Sala {CurrentRoomCode}.\nEsperando que el Host abra su partida...";
                    }
                    m_statusLabel.Color = Color.Yellow;
                }
            }
            else
            {
                SubsystemMultiplayerBridge.SyncActiveRoomCodeFromNative();
                NativeBridge.GetNetworkStats(out uint ping, out uint peers, out byte status);
                if (SubsystemMultiplayerBridge.IsLanDirectMode && SubsystemMultiplayerBridge.IsRoomActive)
                {
                    string lanLabel = string.IsNullOrEmpty(m_detectedLanIp)
                        ? $"LAN:{SubsystemMultiplayerBridge.ActiveLanPort}"
                        : $"{m_detectedLanIp}:{SubsystemMultiplayerBridge.ActiveLanPort}";
                    if (SubsystemMultiplayerBridge.IsHost)
                    {
                        m_statusLabel.Text = peers > 0
                            ? $"Host LAN Activo: {lanLabel} (Peers: {peers}, Ping: {ping}ms)"
                            : (GameManager.Project != null
                                ? $"Host LAN Activo: {lanLabel} (esperando jugadores...)"
                                : $"Host LAN Activo: {lanLabel}\nEntra a tu mundo en 'Jugar'");
                        m_statusLabel.Color = Color.LightGreen;
                    }
                    else if (peers > 0 || status == 1)
                    {
                        m_statusLabel.Text = $"Conectado por LAN (Ping: {ping}ms)";
                        m_statusLabel.Color = Color.LightGreen;
                    }
                }
                else if (!string.IsNullOrEmpty(CurrentRoomCode))
                {
                    if (status == 3 && SubsystemMultiplayerBridge.IsHost)
                    {
                        m_statusLabel.Text = "No se pudo reservar codigo unico en el Relay. Toca Crear Sala de nuevo.";
                        m_statusLabel.Color = Color.Red;
                    }
                    else if (status == 1 || peers > 0)
                    {
                        m_hostRelayWaitTimer = 0f;
                        m_statusLabel.Text = $"Sala Activa: {CurrentRoomCode} (Ping: {ping}ms, Peers: {peers})";
                        m_statusLabel.Color = Color.LightGreen;
                    }
                    else if (status == 2)
                    {
                        m_hostRelayWaitTimer = 0f;
                        m_statusLabel.Text = $"Conectado via Relay {CurrentRoomCode} (Ping: {ping}ms)";
                        m_statusLabel.Color = Color.LightGreen;
                    }
                    else if (status == 0 && SubsystemMultiplayerBridge.IsHost)
                    {
                        m_hostRelayWaitTimer += 0.016f;
                        if (m_hostRelayWaitTimer > 8f)
                        {
                            m_statusLabel.Text = $"El Relay {RelayServerIp}:{RelayServerPort} no responde.\nEn Wi-Fi local usa 'Modo 2: LAN Directo'.";
                            m_statusLabel.Color = Color.Orange;
                        }
                    }
                }
            }

            m_nicknameButton.Text = GetNicknameButtonText();
            m_teleportToHostButton.IsVisible = SubsystemMultiplayerBridge.IsRoomActive && GameManager.Project != null;
            m_relayEndpointButton.Text = GetRelayEndpointButtonText();
            m_relayModeToggleButton.Text = GetRelayModeToggleButtonText();
            m_enterRoomCodeButton.Text = GetRoomCodeButtonText();
            m_enterLanIpButton.Text = GetLanEndpointButtonText();
            m_scanLanButton.Text = m_lanScanActive ? "Actualizar LAN" : "Buscar LAN";
            m_enterPlayitButton.Text = GetPlayitButtonText();
            m_pvpToggleButton.Text = GetPvpButtonText();
            m_gameModeToggleButton.Text = GetGameModeButtonText();
            m_timeOfDayModeButton.Text = GetTimeOfDayModeButtonText();
            m_closeRoomButton.IsVisible = SubsystemMultiplayerBridge.IsRoomActive && SubsystemMultiplayerBridge.IsHost;
            RefreshRosterPanel();

            // Never fire menu button clicks (especially Cerrar Sala / Expulsar) while window lacks OS focus.
            if (!Window.IsActive) return;

            // Check 1-tap discovered LAN host join buttons
            for (int i = 0; i < m_lanJoinButtons.Count; i++)
            {
                if (m_lanJoinButtons[i].JoinButton.IsClicked)
                {
                    CurrentLanEndpoint = m_lanJoinButtons[i].Endpoint;
                    m_enterLanIpButton.Text = GetLanEndpointButtonText();
                    OnJoinLanClicked();
                    return;
                }
            }

            // Check per-client Kick buttons (Host only)
            for (int i = 0; i < m_kickButtons.Count; i++)
            {
                if (m_kickButtons[i].KickButton.IsClicked)
                {
                    byte targetId = m_kickButtons[i].PlayerId;
                    string targetName = SubsystemMultiplayerBridge.GetPlayerDisplayNameStatic(targetId);
                    if (SubsystemMultiplayerBridge.HostKickPlayer(targetId, "Has sido expulsado por el Host."))
                    {
                        m_statusLabel.Text = $"Expulsado: {targetName} (#{targetId})";
                        m_statusLabel.Color = Color.Orange;
                        m_lastRosterSignature = string.Empty;
                        RefreshRosterPanel();
                    }
                    return;
                }
            }

            if (m_updateNowButton.IsVisible && m_updateNowButton.IsClicked)
            {
                SC2AutoUpdater.OpenUpdatePromptDialog();
                return;
            }
            else if (m_checkUpdatesButton.IsClicked)
            {
                m_manualUpdateCheckPending = true;
                m_statusLabel.Text = "Buscando actualizaciones en laniatek.online...";
                m_statusLabel.Color = Color.Cyan;
                SC2AutoUpdater.CheckForUpdatesAsync(userInitiated: true);
                return;
            }
            else if (m_nicknameButton.IsClicked)
            {
                TextBoxDialog dlg = new("Tu Apodo (max 20 caracteres)", SubsystemMultiplayerBridge.LocalNickname, 20, nick =>
                {
                    if (!string.IsNullOrWhiteSpace(nick))
                    {
                        string saved = SubsystemMultiplayerBridge.SetLocalNickname(nick);
                        m_nicknameButton.Text = $"Apodo: {saved}";
                        m_statusLabel.Text = $"Apodo guardado: {saved}";
                        m_statusLabel.Color = Color.LightGreen;
                    }
                });
                DialogsManager.ShowDialog(null, dlg);
                SubsystemMultiplayerBridge.TryOpenTouchVirtualKeyboard(dlg);
            }
            else if (m_chatButton.IsClicked)
            {
                if (!SubsystemMultiplayerBridge.IsRoomActive || GameManager.Project == null)
                {
                    m_statusLabel.Text = "Entra a un mundo con sala activa para chatear.";
                    m_statusLabel.Color = Color.Yellow;
                }
                else
                {
                    CloseDialogCleanly();
                    SubsystemMultiplayerBridge.OpenChatInputDialog();
                }
            }
            else if (m_teleportToHostButton.IsClicked)
            {
                if (SubsystemMultiplayerBridge.TryTeleportLocalPlayerToFriendOrHost(out string tpMsg))
                {
                    CloseDialogCleanly();
                }
                else
                {
                    m_statusLabel.Text = tpMsg;
                    m_statusLabel.Color = Color.Yellow;
                }
            }
            else if (m_relayEndpointButton.IsClicked)
            {
                OpenRelayEndpointInputDialog();
            }
            else if (m_relayModeToggleButton.IsClicked)
            {
                if (SubsystemMultiplayerBridge.TryToggleLocalVsWanRelay(out string activeEndpoint, out bool isLocal))
                {
                    m_relayEndpointButton.Text = GetRelayEndpointButtonText();
                    m_relayModeToggleButton.Text = GetRelayModeToggleButtonText();
                    m_statusLabel.Text = isLocal
                        ? $"Relay propio activo: {activeEndpoint} (requiere sc_relay_server)"
                        : $"Relay WAN activo: {activeEndpoint}";
                    m_statusLabel.Color = isLocal ? Color.Yellow : Color.Cyan;
                }
                else
                {
                    OpenRelayEndpointInputDialog();
                }
            }
            else if (m_createHostButton.IsClicked)
            {
                OnCreateHostClicked();
            }
            else if (m_enterRoomCodeButton.IsClicked)
            {
                TextBoxDialog dlg = new("Codigo de Sala (6 caracteres)", CurrentRoomCode, 12, code =>
                {
                    if (!string.IsNullOrWhiteSpace(code))
                    {
                        string normalized = NormalizeRoomCode(code);
                        if (!string.IsNullOrEmpty(normalized))
                        {
                            CurrentRoomCode = normalized;
                            m_enterRoomCodeButton.Text = $"Codigo: {CurrentRoomCode}";
                            m_statusLabel.Text = $"Codigo listo: {CurrentRoomCode}";
                            m_statusLabel.Color = Color.Cyan;
                        }
                        else
                        {
                            m_statusLabel.Text = "Codigo invalido: ingresa 6 caracteres alfanumericos.";
                            m_statusLabel.Color = Color.Red;
                        }
                    }
                });
                DialogsManager.ShowDialog(null, dlg);
                SubsystemMultiplayerBridge.TryOpenTouchVirtualKeyboard(dlg);
            }
            else if (m_joinRoomButton.IsClicked)
            {
                OnJoinRoomClicked();
            }
            else if (m_hostLanButton.IsClicked)
            {
                OnHostLanClicked();
            }
            else if (m_scanLanButton.IsClicked)
            {
                StartOrRefreshLanScan();
                RefreshLanHostsPanel();
                m_statusLabel.Text = "Buscando partidas LAN en Wi-Fi / Hotspot...";
                m_statusLabel.Color = Color.Cyan;
            }
            else if (m_enterLanIpButton.IsClicked)
            {
                string initialLan = !string.IsNullOrEmpty(CurrentLanEndpoint)
                    ? CurrentLanEndpoint
                    : (!string.IsNullOrEmpty(m_detectedLanIp) ? $"{m_detectedLanIp}:{SubsystemMultiplayerBridge.DefaultLanPort}" : "192.168.1.50:28910");
                TextBoxDialog dlg = new("IP LAN del Host (ej. 192.168.1.50:28910)", initialLan, 64, raw =>
                {
                    if (string.IsNullOrWhiteSpace(raw)) return;
                    if (SubsystemMultiplayerBridge.TryParseLanEndpoint(raw, out _, out _, out string norm, out string err))
                    {
                        CurrentLanEndpoint = norm;
                        SubsystemMultiplayerBridge.SaveLastLanEndpoint(norm);
                        m_enterLanIpButton.Text = GetLanEndpointButtonText();
                        m_statusLabel.Text = $"IP LAN lista: {norm}";
                        m_statusLabel.Color = Color.Cyan;
                    }
                    else
                    {
                        m_statusLabel.Text = err;
                        m_statusLabel.Color = Color.Red;
                    }
                });
                DialogsManager.ShowDialog(null, dlg);
                SubsystemMultiplayerBridge.TryOpenTouchVirtualKeyboard(dlg);
            }
            else if (m_joinLanButton.IsClicked)
            {
                OnJoinLanClicked();
            }
            else if (m_enterPlayitButton.IsClicked)
            {
                TextBoxDialog dlg = new("Endpoint Playit (*.ply.gg:12345) o Codigo PLY-...", CurrentPlayitCode, 64, endpoint =>
                {
                    if (!string.IsNullOrEmpty(endpoint))
                    {
                        CurrentPlayitCode = endpoint.Trim();
                        m_enterPlayitButton.Text = $"Playit: {CurrentPlayitCode}";
                    }
                });
                DialogsManager.ShowDialog(null, dlg);
                SubsystemMultiplayerBridge.TryOpenTouchVirtualKeyboard(dlg);
            }
            else if (m_hostPlayitButton.IsClicked)
            {
                OnCreatePlayitHostClicked();
            }
            else if (m_joinPlayitButton.IsClicked)
            {
                OnJoinPlayitClicked();
            }
            else if (m_pvpToggleButton.IsClicked)
            {
                if (!SubsystemMultiplayerBridge.IsRoomActive || SubsystemMultiplayerBridge.IsHost)
                {
                    bool nextPvp = !SubsystemMultiplayerBridge.IsPvpEnabled;
                    SubsystemMultiplayerBridge.SetHostPvpEnabled(nextPvp);
                    m_pvpToggleButton.Text = GetPvpButtonText();
                    m_statusLabel.Text = $"PvP actualizado a: {(nextPvp ? "ON (Combate Activo)" : "OFF (Sin Fuego Amigo)")}";
                    m_statusLabel.Color = nextPvp ? Color.Orange : Color.LightGreen;
                }
                else
                {
                    m_statusLabel.Text = "Solo el Anfitrion puede cambiar el ajuste PvP.";
                    m_statusLabel.Color = Color.Yellow;
                }
            }
            else if (m_gameModeToggleButton.IsClicked)
            {
                if (SubsystemMultiplayerBridge.GetCurrentWorldGameMode() == null)
                {
                    m_statusLabel.Text = "Entra primero a un mundo para cambiar el modo.";
                    m_statusLabel.Color = Color.Yellow;
                }
                else if (!SubsystemMultiplayerBridge.IsRoomActive || SubsystemMultiplayerBridge.IsHost)
                {
                    if (SubsystemMultiplayerBridge.ToggleHostGameMode(out GameMode newMode))
                    {
                        m_gameModeToggleButton.Text = GetGameModeButtonText();
                        m_statusLabel.Text = newMode == GameMode.Creative
                            ? "Modo actualizado a: Creativo (Vuelo e Inventario)"
                            : $"Modo actualizado a: Supervivencia ({newMode})";
                        m_statusLabel.Color = newMode == GameMode.Creative ? Color.Cyan : Color.LightGreen;
                    }
                }
                else
                {
                    m_statusLabel.Text = "Solo el Anfitrion puede cambiar el modo de juego.";
                    m_statusLabel.Color = Color.Yellow;
                }
            }
            else if (m_timeOfDayModeButton.IsClicked)
            {
                if (SubsystemMultiplayerBridge.GetCurrentWorldTimeOfDayMode() == null)
                {
                    m_statusLabel.Text = "Entra primero a un mundo para cambiar el ciclo.";
                    m_statusLabel.Color = Color.Yellow;
                }
                else if (!SubsystemMultiplayerBridge.IsRoomActive || SubsystemMultiplayerBridge.IsHost)
                {
                    if (SubsystemMultiplayerBridge.CycleHostTimeOfDayMode(out TimeOfDayMode newCycle))
                    {
                        string label = SubsystemMultiplayerBridge.FormatTimeOfDayModeLabel(newCycle);
                        m_timeOfDayModeButton.Text = GetTimeOfDayModeButtonText();
                        m_statusLabel.Text = $"Ciclo del dia actualizado a: {label}";
                        m_statusLabel.Color = Color.Cyan;
                    }
                }
                else
                {
                    m_statusLabel.Text = "Solo el Anfitrion puede cambiar el ciclo del dia.";
                    m_statusLabel.Color = Color.Yellow;
                }
            }
            else if (m_closeRoomButton.IsClicked)
            {
                if (SubsystemMultiplayerBridge.IsRoomActive && SubsystemMultiplayerBridge.IsHost)
                {
                    SubsystemMultiplayerBridge.CloseHostRoomCleanly(fromDispose: false);
                    m_enterRoomCodeButton.Text = "Codigo: [ Toca para escribir ]";
                    m_enterPlayitButton.Text = "Playit: [ Toca para escribir ]";
                    m_statusLabel.Text = "Sala cerrada limpiamente. Modo Offline.";
                    m_statusLabel.Color = Color.Orange;
                    m_lastRosterSignature = string.Empty;
                    RefreshRosterPanel();
                }
            }
            else if (m_closeButton.IsClicked)
            {
                CloseDialogCleanly();
            }
        }

        private void RefreshLanHostsPanel()
        {
            int count = m_lanScanActive ? NativeBridge.LanPollHosts(m_lanPollBuffer) : 0;
            StringBuilder sig = new();
            sig.Append(m_lanScanActive ? '1' : '0').Append('|').Append(count).Append('|');
            for (int i = 0; i < count; i++)
            {
                LanHostEntryFFI e = m_lanPollBuffer[i];
                sig.Append(e.Ipv4Be).Append(':').Append(e.Port).Append(':')
                   .Append(e.PlayerCount).Append(':').Append(e.GetHostName()).Append(':').Append(e.GetWorldName()).Append(';');
            }
            string sigStr = sig.ToString();
            if (sigStr == m_lastLanListSignature) return;
            m_lastLanListSignature = sigStr;

            m_lanHostsPanel.Children.Clear();
            m_lanJoinButtons.Clear();

            if (count == 0)
            {
                m_lanHostsPanel.Children.Add(new LabelWidget
                {
                    Text = m_lanScanActive
                        ? "Sin partidas LAN detectadas (o ingresa IP manual abajo)"
                        : "Toca 'Buscar LAN' o ingresa la IP del Host",
                    HorizontalAlignment = WidgetAlignment.Center,
                    ClampToBounds = true,
                    FontScale = 0.78f,
                    Color = Color.Gray,
                    Margin = new Vector2(0f, 2f)
                });
                return;
            }

            for (int i = 0; i < count; i++)
            {
                LanHostEntryFFI e = m_lanPollBuffer[i];
                string ep = $"{e.GetIpAddressString()}:{e.Port}";
                string label = $"Unirse: {TruncateLabel(e.GetHostName(), 12)} - {TruncateLabel(e.GetWorldName(), 12)} ({e.PlayerCount}/{e.MaxPlayers}) [{e.GetIpAddressString()}]";
                var joinBtn = CreateMenuButton(label, 460f, 36f, new Vector2(0f, 2f), fontScale: 0.78f);
                joinBtn.CenterColor = new Color(24, 118, 72, 235);
                joinBtn.BevelColor = new Color(70, 210, 130, 255);
                joinBtn.Color = Color.White;
                m_lanHostsPanel.Children.Add(joinBtn);
                m_lanJoinButtons.Add((ep, joinBtn));
            }
        }

        private void RefreshRosterPanel()
        {
            List<(byte PlayerId, string DisplayName)> clients = SubsystemMultiplayerBridge.GetConnectedClientsForMenu();
            bool isHostRoom = SubsystemMultiplayerBridge.IsRoomActive && SubsystemMultiplayerBridge.IsHost;

            string sig = $"{isHostRoom}|{clients.Count}|";
            for (int i = 0; i < clients.Count; i++)
            {
                sig += $"{clients[i].PlayerId}:{clients[i].DisplayName};";
            }
            if (sig == m_lastRosterSignature) return;
            m_lastRosterSignature = sig;

            m_rosterPanel.Children.Clear();
            m_kickButtons.Clear();

            if (!SubsystemMultiplayerBridge.IsRoomActive)
            {
                m_rosterHeaderLabel.Text = "--- Jugadores Conectados (Offline) ---";
                m_rosterPanel.Children.Add(new LabelWidget
                {
                    Text = $"Tu: {SubsystemMultiplayerBridge.LocalNickname}",
                    HorizontalAlignment = WidgetAlignment.Center,
                    Color = Color.Gray
                });
                return;
            }

            m_rosterHeaderLabel.Text = isHostRoom
                ? $"--- Clientes Conectados ({clients.Count}/7) ---"
                : $"--- Jugadores en Sala ({clients.Count + 1}/8) ---";

            if (clients.Count == 0)
            {
                m_rosterPanel.Children.Add(new LabelWidget
                {
                    Text = isHostRoom ? "Sin clientes conectados todavia." : $"Conectado como {SubsystemMultiplayerBridge.LocalNickname}",
                    HorizontalAlignment = WidgetAlignment.Center,
                    Color = Color.Gray
                });
                return;
            }

            for (int i = 0; i < clients.Count; i++)
            {
                var c = clients[i];
                var row = new StackPanelWidget
                {
                    Direction = LayoutDirection.Horizontal,
                    HorizontalAlignment = WidgetAlignment.Center,
                    Margin = new Vector2(0f, 2f)
                };

                row.Children.Add(new LabelWidget
                {
                    Text = $"{TruncateLabel(c.DisplayName, 18)} (#{c.PlayerId})",
                    Size = new Vector2(isHostRoom ? 320f : 440f, 28f),
                    VerticalAlignment = WidgetAlignment.Center,
                    ClampToBounds = true,
                    Ellipsis = true,
                    MaxLines = 1,
                    Color = Color.LightGreen
                });

                if (isHostRoom)
                {
                    var kickBtn = CreateMenuButton("Expulsar", 130f, 28f, new Vector2(8f, 0f), fontScale: 0.84f);
                    row.Children.Add(kickBtn);
                    m_kickButtons.Add((c.PlayerId, kickBtn));
                }

                m_rosterPanel.Children.Add(row);
            }
        }

        private static BevelledButtonWidget CreateMenuButton(string text, float width, float height, Vector2 margin, float fontScale = 0.88f)
        {
            var btn = new BevelledButtonWidget
            {
                Text = text,
                Size = new Vector2(width, height),
                Margin = margin,
                ClampToBounds = true,
                FontScale = fontScale
            };
            if (btn.m_labelWidget != null)
            {
                btn.m_labelWidget.ClampToBounds = true;
                btn.m_labelWidget.Ellipsis = true;
                btn.m_labelWidget.MaxLines = 1;
            }
            return btn;
        }

        private static string TruncateLabel(string value, int maxChars)
        {
            if (string.IsNullOrEmpty(value) || maxChars <= 3 || value.Length <= maxChars)
            {
                return value ?? string.Empty;
            }
            return value.Substring(0, maxChars - 3) + "...";
        }

        private static string GetNicknameButtonText()
        {
            return $"Apodo: {TruncateLabel(SubsystemMultiplayerBridge.LocalNickname, 18)}";
        }

        private static string GetRoomCodeButtonText()
        {
            return string.IsNullOrEmpty(CurrentRoomCode)
                ? "Codigo: [ Toca para escribir ]"
                : $"Codigo: {TruncateLabel(CurrentRoomCode, 16)}";
        }

        private static string GetPlayitButtonText()
        {
            return string.IsNullOrEmpty(CurrentPlayitCode)
                ? "Playit: [ Toca para escribir ]"
                : $"Playit: {TruncateLabel(CurrentPlayitCode, 30)}";
        }

        private static string GetTimeOfDayModeButtonText()
        {
            TimeOfDayMode? current = SubsystemMultiplayerBridge.GetCurrentWorldTimeOfDayMode();
            if (!current.HasValue)
            {
                return "Ciclo: Sin mundo";
            }

            string label = SubsystemMultiplayerBridge.FormatTimeOfDayModeLabel(current.Value);
            return (!SubsystemMultiplayerBridge.IsRoomActive || SubsystemMultiplayerBridge.IsHost)
                ? $"Ciclo: {label}"
                : $"Ciclo [Host]: {label}";
        }

        private static string GetPvpButtonText()
        {
            string state = SubsystemMultiplayerBridge.IsPvpEnabled ? "ON" : "OFF";
            return (!SubsystemMultiplayerBridge.IsRoomActive || SubsystemMultiplayerBridge.IsHost)
                ? $"PvP: {state}"
                : $"PvP [Host]: {state}";
        }

        private static string GetGameModeButtonText()
        {
            GameMode? current = SubsystemMultiplayerBridge.GetCurrentWorldGameMode();
            if (!current.HasValue)
            {
                return "Modo: Sin mundo";
            }

            string modeLabel = current.Value == GameMode.Creative ? "Creativo" : "Supervivencia";
            return (!SubsystemMultiplayerBridge.IsRoomActive || SubsystemMultiplayerBridge.IsHost)
                ? $"Modo: {modeLabel}"
                : $"Modo [Host]: {modeLabel}";
        }

        private static string GetInitialStatusText()
        {
            if (SubsystemMultiplayerBridge.IsLanDirectMode && SubsystemMultiplayerBridge.IsRoomActive)
                return SubsystemMultiplayerBridge.IsHost
                    ? $"Host LAN Activo (:{SubsystemMultiplayerBridge.ActiveLanPort})"
                    : $"LAN Activo: {TruncateLabel(CurrentLanEndpoint, 28)}";
            if (!string.IsNullOrEmpty(CurrentPlayitCode))
                return $"Playit Activo: {TruncateLabel(CurrentPlayitCode, 28)}";
            if (!string.IsNullOrEmpty(CurrentRoomCode))
                return $"Sala Activa: {CurrentRoomCode}";
            return "Estado: Desconectado";
        }

        private static string GetRelayEndpointButtonText()
        {
            string ep = TruncateLabel(SubsystemMultiplayerBridge.LocalRelayEndpoint, 36);
            return $"Relay: {ep}";
        }

        private static string GetRelayModeToggleButtonText()
        {
            return SubsystemMultiplayerBridge.IsUsingLocalRelay ? "Cambiar a Relay WAN" : "Relay Propio (Local)";
        }

        private string GetLocalLanIpLabelText()
        {
            return string.IsNullOrEmpty(m_detectedLanIp)
                ? "Tu IP LAN: No detectada (conecta Wi-Fi o Hotspot)"
                : $"Tu IP LAN: {m_detectedLanIp}:{SubsystemMultiplayerBridge.DefaultLanPort}";
        }

        private static string GetLanEndpointButtonText()
        {
            return string.IsNullOrEmpty(CurrentLanEndpoint)
                ? "IP LAN: [ Toca para escribir IP ]"
                : $"IP LAN: {TruncateLabel(CurrentLanEndpoint, 30)}";
        }

        private static string GetUpdateNowButtonText()
        {
            string ver = SC2AutoUpdater.AvailableVersionText;
            if (SC2AutoUpdater.IsPendingWindowsApply)
            {
                return "Reiniciar y aplicar actualizacion";
            }
            if (SC2AutoUpdater.IsRestartRequired)
            {
                return OperatingSystem.IsWindows()
                    ? $"Reiniciar para usar v{ver}"
                    : $"v{ver} instalada (reinicia el juego)";
            }
            return string.IsNullOrEmpty(ver)
                ? "Actualizar SC2-NetCore"
                : $"Actualizar a v{ver}";
        }

        private static string GetCheckUpdatesButtonText()
        {
            return SC2AutoUpdater.State switch
            {
                SC2UpdateState.Checking => "Buscando actualizaciones...",
                SC2UpdateState.Downloading => "Descargando actualizacion...",
                SC2UpdateState.UpToDate => $"Buscar actualizaciones (v{SubsystemMultiplayerBridge.ModVersion} al dia)",
                _ => "Buscar actualizaciones"
            };
        }

        private void OpenRelayEndpointInputDialog()
        {
            string initial = SubsystemMultiplayerBridge.LocalRelayEndpoint;
            TextBoxDialog dlg = new("Relay Host/IP:Puerto (ej. relay.laniatek.online:28900)", initial, 96, raw =>
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                if (SubsystemMultiplayerBridge.TrySetLocalRelayEndpoint(raw, out string normalized, out string error))
                {
                    m_relayEndpointButton.Text = GetRelayEndpointButtonText();
                    m_relayModeToggleButton.Text = GetRelayModeToggleButtonText();
                    m_statusLabel.Text = $"Relay guardado: {normalized}";
                    m_statusLabel.Color = SubsystemMultiplayerBridge.IsUsingLocalRelay ? Color.Yellow : Color.Cyan;
                }
                else
                {
                    m_statusLabel.Text = error;
                    m_statusLabel.Color = Color.Red;
                }
            });
            DialogsManager.ShowDialog(null, dlg);
            SubsystemMultiplayerBridge.TryOpenTouchVirtualKeyboard(dlg);
        }

        private void OnCreateHostClicked()
        {
            StopLanScanIfActive();
            SubsystemMultiplayerBridge.StopLanHostBeacon();
            CurrentRoomCode = GenerateRoomCode();
            m_enterRoomCodeButton.Text = $"Codigo: {CurrentRoomCode}";
            m_hostRelayWaitTimer = 0f;
            m_pendingConnectionKind = PendingConnectionKind.Relay;
            m_pendingTargetDisplay = $"{RelayServerIp}:{RelayServerPort}";
            Log.Information($"[SC2-NetCore] Creating Host room '{CurrentRoomCode}' via Relay {RelayServerIp}:{RelayServerPort}...");
            int res = NativeBridge.JoinOrHostRoom(NetworkMode.Host, 0, RelayServerIp, RelayServerPort, CurrentRoomCode);
            if (res != 0)
            {
                string nativeErr = NativeBridge.GetLastNativeError();
                CurrentRoomCode = string.Empty;
                m_enterRoomCodeButton.Text = "Codigo: [ Toca para escribir ]";
                m_statusLabel.Text = string.IsNullOrEmpty(nativeErr)
                    ? $"Error al resolver/conectar Relay {RelayServerIp}:{RelayServerPort}"
                    : $"Error Relay: {TruncateLabel(nativeErr, 72)}";
                m_statusLabel.Color = Color.Red;
                Log.Warning($"[SC2-NetCore] Failed to start Host room via Relay {RelayServerIp}:{RelayServerPort} (code={res}, err='{nativeErr}').");
                return;
            }
            SubsystemMultiplayerBridge.SetActiveRoom(true, CurrentRoomCode);

            if (GameManager.Project != null)
            {
                m_statusLabel.Text = $"Sala Creada: {CurrentRoomCode}\nTransmitiendo mundo a clientes...";
            }
            else
            {
                m_statusLabel.Text = $"Sala Creada: {CurrentRoomCode}\nEntra a tu mundo en 'Jugar'";
            }
            m_statusLabel.Color = Color.LightGreen;
        }

        private void OnJoinRoomClicked()
        {
            string normalized = NormalizeRoomCode(CurrentRoomCode);
            if (!string.IsNullOrEmpty(normalized))
            {
                StopLanScanIfActive();
                SubsystemMultiplayerBridge.StopLanHostBeacon();
                CurrentRoomCode = normalized;
                m_enterRoomCodeButton.Text = $"Codigo: {CurrentRoomCode}";
                m_pendingConnectionKind = PendingConnectionKind.Relay;
                m_pendingTargetDisplay = $"{RelayServerIp}:{RelayServerPort}";
                Log.Information($"[SC2-NetCore] Joining room '{CurrentRoomCode}' via Relay {RelayServerIp}:{RelayServerPort}...");
                int res = NativeBridge.JoinOrHostRoom(NetworkMode.Client, 0, RelayServerIp, RelayServerPort, CurrentRoomCode);
                if (res != 0)
                {
                    string nativeErr = NativeBridge.GetLastNativeError();
                    m_isWaitingForHandshake = false;
                    m_statusLabel.Text = string.IsNullOrEmpty(nativeErr)
                        ? $"Error al resolver/conectar Relay {RelayServerIp}:{RelayServerPort}"
                        : $"Error Relay: {TruncateLabel(nativeErr, 72)}";
                    m_statusLabel.Color = Color.Red;
                    Log.Warning($"[SC2-NetCore] Failed to join room via Relay {RelayServerIp}:{RelayServerPort} (code={res}, err='{nativeErr}').");
                    return;
                }
                SubsystemMultiplayerBridge.SetActiveRoom(false, CurrentRoomCode);
                m_isWaitingForHandshake = true;
                m_handshakeTimer = 0f;
                m_statusLabel.Text = $"Conectando a Sala {CurrentRoomCode}...\nEsperando mundo del Host...";
                m_statusLabel.Color = Color.Yellow;
            }
            else
            {
                m_statusLabel.Text = "Codigo invalido (debe tener 6 caracteres alfanumericos)";
                m_statusLabel.Color = Color.Red;
            }
        }

        private void OnHostLanClicked()
        {
            StopLanScanIfActive();
            CurrentRoomCode = string.Empty;
            CurrentPlayitCode = string.Empty;
            m_isWaitingForHandshake = false;
            m_pendingConnectionKind = PendingConnectionKind.LanDirect;

            if (SubsystemMultiplayerBridge.StartLanDirectHost(
                SubsystemMultiplayerBridge.DefaultLanPort,
                out string localEp,
                out string error))
            {
                SubsystemMultiplayerBridge.DetectLocalLanNetwork(out m_detectedLanIp, out m_detectedLanBroadcasts);
                m_lanLocalIpLabel.Text = GetLocalLanIpLabelText();
                m_lanLocalIpLabel.Color = Color.LightGreen;
                m_statusLabel.Text = GameManager.Project != null
                    ? $"Host LAN activo: {localEp}\nTransmitiendo mundo en Wi-Fi..."
                    : $"Host LAN activo: {localEp}\nEntra a tu mundo en 'Jugar'";
                m_statusLabel.Color = Color.LightGreen;
            }
            else
            {
                m_statusLabel.Text = error;
                m_statusLabel.Color = Color.Red;
            }
        }

        private void OnJoinLanClicked()
        {
            if (string.IsNullOrWhiteSpace(CurrentLanEndpoint))
            {
                m_statusLabel.Text = "Toca una partida LAN detectada o escribe la IP del Host.";
                m_statusLabel.Color = Color.Yellow;
                return;
            }

            StopLanScanIfActive();
            CurrentRoomCode = string.Empty;
            CurrentPlayitCode = string.Empty;
            if (!SubsystemMultiplayerBridge.StartLanDirectClient(CurrentLanEndpoint, out string normalizedEp, out string error))
            {
                m_isWaitingForHandshake = false;
                m_statusLabel.Text = error;
                m_statusLabel.Color = Color.Red;
                return;
            }

            CurrentLanEndpoint = normalizedEp;
            m_enterLanIpButton.Text = GetLanEndpointButtonText();
            m_pendingConnectionKind = PendingConnectionKind.LanDirect;
            m_pendingTargetDisplay = normalizedEp;
            m_isWaitingForHandshake = true;
            m_handshakeTimer = 0f;
            m_statusLabel.Text = $"Conectando por LAN a {normalizedEp}...\nEsperando mundo del Host...";
            m_statusLabel.Color = Color.Yellow;
        }

        private void OnCreatePlayitHostClicked()
        {
            if (string.IsNullOrEmpty(CurrentPlayitCode))
            {
                m_statusLabel.Text = "Toca [ Playit: Escribir ] para ingresar tu endpoint";
                return;
            }

            StopLanScanIfActive();
            SubsystemMultiplayerBridge.StopLanHostBeacon();
            string code = NativeBridge.GeneratePlayitCode(CurrentPlayitCode);
            if (!string.IsNullOrEmpty(code))
            {
                CurrentPlayitCode = code;
                m_enterPlayitButton.Text = $"Playit: {code}";
                SubsystemMultiplayerBridge.SetActiveRoom(true, code);
                if (GameManager.Project != null)
                {
                    m_statusLabel.Text = $"Host Playit Activo: {code}\nTransmitiendo mundo...";
                }
                else
                {
                    m_statusLabel.Text = $"Host Playit Activo: {code}\nEntra a tu mundo en 'Jugar'";
                }
                m_statusLabel.Color = Color.LightGreen;
            }
            else
            {
                string nativeErr = NativeBridge.GetLastNativeError();
                m_statusLabel.Text = string.IsNullOrEmpty(nativeErr)
                    ? "Error al resolver/iniciar Host con Playit.gg"
                    : $"Error Playit: {TruncateLabel(nativeErr, 72)}";
                m_statusLabel.Color = Color.Red;
            }
        }

        private void OnJoinPlayitClicked()
        {
            if (string.IsNullOrEmpty(CurrentPlayitCode))
            {
                m_statusLabel.Text = "Toca [ Playit: Escribir ] e introduce Smart Code o Endpoint";
                return;
            }

            StopLanScanIfActive();
            SubsystemMultiplayerBridge.StopLanHostBeacon();
            int res = NativeBridge.ConnectPlayit(CurrentPlayitCode);
            if (res != 0)
            {
                string nativeErr = NativeBridge.GetLastNativeError();
                m_isWaitingForHandshake = false;
                m_statusLabel.Text = string.IsNullOrEmpty(nativeErr)
                    ? "Error al conectar via Playit.gg"
                    : $"Error Playit: {TruncateLabel(nativeErr, 72)}";
                m_statusLabel.Color = Color.Red;
                return;
            }

            SubsystemMultiplayerBridge.SetActiveRoom(false, CurrentPlayitCode);
            m_pendingConnectionKind = PendingConnectionKind.Playit;
            m_pendingTargetDisplay = CurrentPlayitCode;
            m_isWaitingForHandshake = true;
            m_handshakeTimer = 0f;
            m_statusLabel.Text = $"Conectando via Playit a {CurrentPlayitCode}...\nEsperando mundo del Host...";
            m_statusLabel.Color = Color.Yellow;
        }

        private void LaunchClientGame(in WorldHandshakeFFI handshake)
        {
            StopLanScanIfActive();

            // Bypasses Survivalcraft's initial cinematic ship cutscene completely
            SettingsManager.AllowInitialIntro = false;

            string seedStr = handshake.GetSeedString();
            if (string.IsNullOrEmpty(seedStr))
            {
                seedStr = handshake.SeedInt.ToString();
            }

            string activeTag = !string.IsNullOrEmpty(CurrentRoomCode)
                ? CurrentRoomCode
                : (!string.IsNullOrEmpty(CurrentPlayitCode)
                    ? CurrentPlayitCode
                    : (!string.IsNullOrEmpty(CurrentLanEndpoint) ? $"LAN:{CurrentLanEndpoint}" : "LAN"));

            SubsystemMultiplayerBridge.PendingSpawnHostPosition = new Vector3(handshake.HostX, handshake.HostY, handshake.HostZ);
            SubsystemMultiplayerBridge.CachedHandshake = handshake;
            SubsystemMultiplayerBridge.SetActiveRoom(false, activeTag);

            bool switchingFromExistingWorld = GameManager.Project != null;

            m_statusLabel.Text = $"¡Mundo recibido!\nCargando partida (Semilla: {handshake.SeedInt})...";
            m_statusLabel.Color = Color.LightGreen;

            WorldsManager.UpdateWorldsList();
            const string worldName = "SC2_MP_Client";
            WorldInfo targetWorld = null;

            foreach (WorldInfo wi in WorldsManager.WorldInfos)
            {
                if (wi != null && (wi.WorldSettings?.Name == worldName || (!string.IsNullOrEmpty(wi.DirectoryName) && wi.DirectoryName.Contains(worldName))))
                {
                    targetWorld = wi;
                    break;
                }
            }

            if (targetWorld == null)
            {
                WorldSettings settings = new WorldSettings
                {
                    Name = worldName,
                    OriginalSerializationVersion = "2.4",
                    Seed = seedStr,
                    GameMode = (GameMode)handshake.GameMode,
                    TerrainGenerationMode = (TerrainGenerationMode)handshake.TerrainGenMode,
                    TemperatureOffset = handshake.TemperatureOffset,
                    HumidityOffset = handshake.HumidityOffset,
                    SeaLevelOffset = handshake.SeaLevelOffset,
                    BiomeSize = handshake.BiomeSize,
                    AreSeasonsChanging = true,
                    YearDays = 24f,
                    TimeOfYear = handshake.TimeOfYear,
                    StartingPositionMode = StartingPositionMode.Easy,
                    EnvironmentBehaviorMode = EnvironmentBehaviorMode.Living
                };
                targetWorld = WorldsManager.CreateWorld(settings);
                Log.Information($"[SC2-NetCore] Created new MP client world '{targetWorld?.DirectoryName}' with Seed '{seedStr}' (Numeric: {handshake.SeedInt}, TimeOfYear: {handshake.TimeOfYear:F4})");
            }
            else
            {
                targetWorld.WorldSettings.OriginalSerializationVersion = "2.4";
                targetWorld.WorldSettings.Seed = seedStr;
                targetWorld.WorldSettings.GameMode = (GameMode)handshake.GameMode;
                targetWorld.WorldSettings.TerrainGenerationMode = (TerrainGenerationMode)handshake.TerrainGenMode;
                targetWorld.WorldSettings.TemperatureOffset = handshake.TemperatureOffset;
                targetWorld.WorldSettings.HumidityOffset = handshake.HumidityOffset;
                targetWorld.WorldSettings.SeaLevelOffset = handshake.SeaLevelOffset;
                targetWorld.WorldSettings.BiomeSize = handshake.BiomeSize;
                targetWorld.WorldSettings.AreSeasonsChanging = true;
                targetWorld.WorldSettings.YearDays = 24f;
                targetWorld.WorldSettings.TimeOfYear = handshake.TimeOfYear;
                Log.Information($"[SC2-NetCore] Reusing existing MP client world '{targetWorld.DirectoryName}' with Seed '{seedStr}' (Numeric: {handshake.SeedInt}, TimeOfYear: {handshake.TimeOfYear:F4})");
            }

            if (targetWorld != null)
            {
                ApplyWorldHandshakeToProjectXml(targetWorld.DirectoryName, in handshake);
            }

            DialogsManager.HideDialog(this);

            if (targetWorld != null)
            {
                Log.Information($"[SC2-NetCore] Transitioning to GameLoading for world '{targetWorld.DirectoryName}' (fromExistingWorld={switchingFromExistingWorld})...");
                if (switchingFromExistingWorld)
                {
                    // Preserve active UDP socket & session across the old world's Dispose().
                    SubsystemMultiplayerBridge.PreserveNetworkAcrossClientWorldSwitch = true;
                }
                try
                {
                    ScreensManager.SwitchScreen("GameLoading", targetWorld, null);
                }
                catch (Exception ex)
                {
                    SubsystemMultiplayerBridge.PreserveNetworkAcrossClientWorldSwitch = false;
                    Log.Error($"[SC2-NetCore] Error transitioning to GameLoading: {ex}");
                }
            }
            else
            {
                Log.Error("[SC2-NetCore] Failed to create or retrieve WorldInfo for MP client session!");
            }
        }

        private static void ApplyWorldHandshakeToProjectXml(string directoryName, in WorldHandshakeFFI handshake)
        {
            try
            {
                string projectPath = Storage.CombinePaths(directoryName, "Project.xml");
                if (!Storage.FileExists(projectPath)) return;

                // Wipe any old cached chunks or regions to guarantee 100% clean terrain generation
                try
                {
                    string regionsDir = Storage.CombinePaths(directoryName, "Regions");
                    if (Storage.DirectoryExists(regionsDir))
                    {
                        foreach (string file in Storage.ListFileNames(regionsDir))
                        {
                            try { Storage.DeleteFile(Storage.CombinePaths(regionsDir, file)); } catch { }
                        }
                        try { Storage.DeleteDirectory(regionsDir); } catch { }
                    }
                    string chunks32 = Storage.CombinePaths(directoryName, "Chunks32.dat");
                    if (Storage.FileExists(chunks32)) Storage.DeleteFile(chunks32);
                    string chunks32h = Storage.CombinePaths(directoryName, "Chunks32h.dat");
                    if (Storage.FileExists(chunks32h)) Storage.DeleteFile(chunks32h);
                }
                catch (Exception dirEx)
                {
                    Log.Warning($"[SC2-NetCore] Clean chunk cache notice: {dirEx.Message}");
                }

                XElement projectNode;
                using (var stream = Storage.OpenFile(projectPath, OpenFileMode.Read))
                {
                    projectNode = XElement.Load(stream);
                }

                // 1. Force exact WorldSeed, version 2.4 and terrain parameters into GameInfo
                XElement gameInfoNode = WorldsManager.GetGameInfoNode(projectNode);
                if (gameInfoNode != null)
                {
                    SetXmlValue(gameInfoNode, "OriginalSerializationVersion", "string", "2.4");
                    SetXmlValue(gameInfoNode, "WorldSeed", "int", handshake.SeedInt.ToString());
                    SetXmlValue(gameInfoNode, "WorldSeedString", "string", handshake.GetSeedString());
                    SetXmlValue(gameInfoNode, "TerrainGenerationMode", "Game.TerrainGenerationMode", ((TerrainGenerationMode)handshake.TerrainGenMode).ToString());
                    SetXmlValue(gameInfoNode, "GameMode", "Game.GameMode", ((GameMode)handshake.GameMode).ToString());
                    SetXmlValue(gameInfoNode, "EnvironmentBehaviorMode", "Game.EnvironmentBehaviorMode", "Living");
                    SetXmlValue(gameInfoNode, "TimeOfDayMode", "Game.TimeOfDayMode", "Changing");
                    SetXmlValue(gameInfoNode, "AreWeatherEffectsEnabled", "bool", "True");
                    SetXmlValue(gameInfoNode, "AreSupernaturalCreaturesEnabled", "bool", "True");
                    SetXmlValue(gameInfoNode, "IsFriendlyFireEnabled", "bool", "True");
                    SetXmlValue(gameInfoNode, "TemperatureOffset", "float", handshake.TemperatureOffset.ToString(CultureInfo.InvariantCulture));
                    SetXmlValue(gameInfoNode, "HumidityOffset", "float", handshake.HumidityOffset.ToString(CultureInfo.InvariantCulture));
                    SetXmlValue(gameInfoNode, "SeaLevelOffset", "int", handshake.SeaLevelOffset.ToString());
                    SetXmlValue(gameInfoNode, "BiomeSize", "float", handshake.BiomeSize.ToString(CultureInfo.InvariantCulture));
                    SetXmlValue(gameInfoNode, "IslandSize", "Vector2", "400,400");
                    SetXmlValue(gameInfoNode, "TerrainLevel", "int", "64");
                    SetXmlValue(gameInfoNode, "ShoreRoughness", "float", "0.5");
                    SetXmlValue(gameInfoNode, "TerrainBlockIndex", "int", "8");
                    SetXmlValue(gameInfoNode, "TerrainOceanBlockIndex", "int", "18");
                    SetXmlValue(gameInfoNode, "StartingPositionMode", "Game.StartingPositionMode", "Easy");
                    SetXmlValue(gameInfoNode, "TotalElapsedGameTime", "double", handshake.GetTotalElapsedGameTime().ToString(CultureInfo.InvariantCulture));
                    // Align seasonal simulation parameters before GameLoading generates initial chunks.
                    SetXmlValue(gameInfoNode, "AreSeasonsChanging", "bool", "True");
                    SetXmlValue(gameInfoNode, "YearDays", "float", "24");
                    SetXmlValue(gameInfoNode, "TimeOfYear", "float", handshake.TimeOfYear.ToString(CultureInfo.InvariantCulture));
                }

                // 2. Force TimeOfDay offset to match Host
                XElement timeOfDayNode = WorldsManager.GetSubsystemNode(projectNode, "TimeOfDay", false);
                if (timeOfDayNode != null)
                {
                    SetXmlValue(timeOfDayNode, "TimeOfDayOffset", "double", handshake.TimeOfDayOffset.ToString(CultureInfo.InvariantCulture));
                }

                // 3. Neutralize Intro cinematic on local player so ship cutscene never triggers
                foreach (XElement el in projectNode.Descendants())
                {
                    if (el.Name.LocalName == "Values" && (string)el.Attribute("Name") == "Intro")
                    {
                        SetXmlValue(el, "PlayIntro", "bool", "False");
                    }
                }

                // 4. Inject Host spawn into Players node and existing Player entity
                XElement playersNode = WorldsManager.GetPlayersNode(projectNode);
                string hostPosStr = $"{handshake.HostX.ToString(CultureInfo.InvariantCulture)},{handshake.HostY.ToString(CultureInfo.InvariantCulture)},{handshake.HostZ.ToString(CultureInfo.InvariantCulture)}";
                string clientPosStr = $"{(handshake.HostX + 1.5f).ToString(CultureInfo.InvariantCulture)},{(handshake.HostY + 0.2f).ToString(CultureInfo.InvariantCulture)},{handshake.HostZ.ToString(CultureInfo.InvariantCulture)}";

                if (playersNode != null)
                {
                    SetXmlValue(playersNode, "GlobalSpawnPosition", "Vector3", hostPosStr);
                    foreach (XElement pVal in playersNode.Descendants())
                    {
                        if (pVal.Name.LocalName == "Value" && (string)pVal.Attribute("Name") == "SpawnPosition")
                        {
                            pVal.SetAttributeValue("Value", clientPosStr);
                        }
                    }
                }

                // If world was previously saved with player body, reposition body to client spawn
                foreach (XElement entityNode in projectNode.Descendants("Entity"))
                {
                    if ((string)entityNode.Attribute("Name") == "MalePlayer")
                    {
                        foreach (XElement bodyVal in entityNode.Descendants("Values"))
                        {
                            if ((string)bodyVal.Attribute("Name") == "Body")
                            {
                                SetXmlValue(bodyVal, "Position", "Vector3", clientPosStr);
                            }
                        }
                    }
                }

                using (var stream = Storage.OpenFile(projectPath, OpenFileMode.Create))
                {
                    projectNode.Save(stream);
                }
                Log.Information($"[SC2-NetCore] Patched Project.xml: WorldSeed={handshake.SeedInt}, PlayIntro=False, TOD_Offset={handshake.TimeOfDayOffset}, TimeOfYear={handshake.TimeOfYear:F4}");
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] Notice updating Project.xml: {ex.Message}");
            }
        }

        private static void SetXmlValue(XElement parent, string name, string type, string value)
        {
            XElement existing = null;
            foreach (XElement child in parent.Elements())
            {
                if (child.Name.LocalName == "Value" && (string)child.Attribute("Name") == name)
                {
                    existing = child;
                    break;
                }
            }
            if (existing != null)
            {
                existing.SetAttributeValue("Value", value);
                existing.SetAttributeValue("Type", type);
            }
            else
            {
                XElement newVal = new XElement("Value");
                newVal.SetAttributeValue("Name", name);
                newVal.SetAttributeValue("Type", type);
                newVal.SetAttributeValue("Value", value);
                parent.Add(newVal);
            }
        }

        /// <summary>
        /// Normalizes a user-entered room code (strips whitespace, uppercases, requires 6 ASCII
        /// alphanumeric chars). Keeps compatibility with both 30-bit random codes and legacy SCxxxx codes.
        /// </summary>
        public static string NormalizeRoomCode(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var sb = new StringBuilder(6);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (char.IsWhiteSpace(c)) continue;
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                {
                    if (sb.Length >= 6) return string.Empty;
                    sb.Append(char.ToUpperInvariant(c));
                }
                else
                {
                    return string.Empty;
                }
            }
            return sb.Length == 6 ? sb.ToString() : string.Empty;
        }

        /// <summary>
        /// Generates a cryptographically random 6-character room code (30 bits of entropy, no fixed prefix)
        /// using 32 unambiguous symbols (no 0/O or 1/I).
        /// </summary>
        public static string GenerateRoomCode()
        {
            const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            Span<byte> randomBytes = stackalloc byte[6];
            RandomNumberGenerator.Fill(randomBytes);
            char[] code = new char[6];
            for (int i = 0; i < 6; i++)
            {
                // 32 is a power of 2 -> low 5 bits have zero modulo bias (30 bits total entropy).
                code[i] = alphabet[randomBytes[i] & 0x1F];
            }
            return new string(code);
        }
    }
}
