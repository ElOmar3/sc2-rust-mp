using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Engine;
using Engine.Input;

namespace Game
{
    /// <summary>
    /// Phase 14 (Block D): Packet 0x0F — Real-time UTF-8 Chat, Persistent Player Profiles
    /// (Nickname + 64-bit PlayerUid), Host-side Per-World Player Inventory/Clothing/Vitals/Position
    /// Persistence (sc2_players.json), and Room UX (Kick, Clean Room Closing, live TimeOfDayMode).
    /// </summary>
    public partial class SubsystemMultiplayerBridge
    {
        private const int SocialPollMaxRounds = 16;
        private const int SocialMaxChunks = 32;
        private const double HostChatMinIntervalSeconds = 0.50;
        private const double ClientChatMinIntervalSeconds = 0.45;
        private const double ChatDisplayDurationSeconds = 10.0;
        private const double ChatFadeWindowSeconds = 1.5;
        private const double ChatReopenCooldownSeconds = 0.25;
        private const int MaxChatHistoryEntries = 24;
        private const int MaxVisibleChatLines = 6;
        private const float ClientInventorySaveDebounceSeconds = 2.5f;
        private const float ClientPeriodicStateSaveIntervalSeconds = 15.0f;
        private const float HostPlayersJsonFlushIntervalSeconds = 5.0f;
        private const byte PlayerStateWireVersion = 1;
        private const byte ProfileAppearanceWireVersion = 2;
        private const int CurrentProfileVersion = 2;
        private const int MaxCustomSkinPngBytes = 16384;
        private const int MaxCustomSkinChunks = 128;
        private const float LocalAppearancePollIntervalSeconds = 0.45f;
        private const int SkinChunksSendBudgetPerFrame = 6;

        public const string ModVersion = "1.0.0-beta.2";
        public const string DefaultWanRelayHost = "relay.laniatek.online";
        public const ushort DefaultRelayPort = 28900;
        public const string DefaultWanRelayEndpoint = "relay.laniatek.online:28900";
        public const string DefaultLocalRelayHost = "127.0.0.1";
        public const string DefaultLocalRelayEndpoint = "127.0.0.1:28900";
        public const ushort DefaultLanPort = 28910;

        private sealed class LocalProfileConfig
        {
            public int ProfileVersion { get; set; }
            public ulong PlayerUid { get; set; }
            public string Nickname { get; set; } = string.Empty;
            public string RelayEndpoint { get; set; } = string.Empty;
            public string LastWanRelayEndpoint { get; set; } = string.Empty;
            public string LastLanEndpoint { get; set; } = string.Empty;
        }

        private sealed class PersistedSlotEntry
        {
            public int SlotIndex { get; set; }
            public int Value { get; set; }
            public int Count { get; set; }
        }

        private sealed class PersistedPlayerRecord
        {
            public ulong PlayerUid { get; set; }
            public string Nickname { get; set; } = string.Empty;
            public string LastSeenUtc { get; set; } = string.Empty;
            public bool HasSavedPosition { get; set; }
            public float PosX { get; set; }
            public float PosY { get; set; }
            public float PosZ { get; set; }
            public float Yaw { get; set; }
            public float Health { get; set; } = 1f;
            public float Food { get; set; } = 1f;
            public float Stamina { get; set; } = 1f;
            public float Sleep { get; set; } = 1f;
            public float Temperature { get; set; } = 12f;
            public float Wetness { get; set; } = 0f;
            public int ActiveSlotIndex { get; set; }
            public List<PersistedSlotEntry> Slots { get; set; } = new();
            public Dictionary<string, int[]> Clothing { get; set; } = new();
        }

        private sealed class PersistedPlayersFile
        {
            public int Version { get; set; } = 1;
            public Dictionary<string, PersistedPlayerRecord> Players { get; set; } = new();
        }

        internal sealed class ChatFeedEntry
        {
            public string Sender;
            public string Text;
            public bool IsSystem;
            public Color Color;
            public double CreatedRealTime;
        }

        private sealed class ChunkAssemblyBuffer
        {
            public byte SenderId;
            public int TransferId;
            public ulong Uid;
            public byte Flags;
            public byte TotalChunks;
            public byte[][] Chunks;
            public int ReceivedCount;
            public double CreatedRealTime;
        }

        // Static persistent local profile (per-installation sc2_profile.json)
        private static readonly object s_profileLock = new();
        private static bool s_localProfileLoaded;
        private static ulong s_localPlayerUid;
        private static string s_localNickname = "Jugador";
        private static string s_localRelayHost = DefaultWanRelayHost;
        private static ushort s_localRelayPort = DefaultRelayPort;
        private static string s_lastWanRelayEndpoint = DefaultWanRelayEndpoint;
        private static string s_lastLanEndpoint = string.Empty;
        private static string s_localProfilePath = string.Empty;
        private static bool s_isLanDirectMode;
        private static ushort s_activeLanPort = DefaultLanPort;

        public static bool IsLanDirectMode
        {
            get => s_isLanDirectMode;
            internal set => s_isLanDirectMode = value;
        }

        public static ushort ActiveLanPort => s_activeLanPort;

        public static string LastLanEndpoint
        {
            get
            {
                EnsureLocalProfileLoaded();
                lock (s_profileLock)
                {
                    return s_lastLanEndpoint;
                }
            }
        }

        // Per-session Packet 0x0F buffers & telemetry
        private readonly RoomSocialFFI[] m_socialPollBuffer = new RoomSocialFFI[64];
        private int m_social0fTx;
        private int m_social0fRx;
        private int m_social0fRejected;

        // Room roster (nicknames, UIDs, appearances & custom skins) + chat history
        private readonly Dictionary<byte, string> m_peerNicknames = new();
        private readonly Dictionary<byte, ulong> m_peerUids = new();
        private readonly Dictionary<byte, RemotePlayerAppearance> m_peerAppearances = new();
        private readonly Dictionary<byte, (uint SkinHash, byte[] PngBytes)> m_peerCustomSkinPngs = new();
        private readonly Dictionary<long, ChunkAssemblyBuffer> m_skinChunkAssemblies = new();
        private readonly Queue<RoomSocialFFI> m_outgoingSkinChunkQueue = new();
        private ulong m_lastLocalAppearanceHash;
        private bool m_hasLocalAppearanceHash;
        private float m_localAppearancePollTimer;
        private string m_cachedLocalCustomSkinName = string.Empty;
        private uint m_cachedLocalCustomSkinHash;
        private byte[] m_cachedLocalCustomSkinPng;
        private uint m_lastAnnouncedLocalSkinHash;
        private readonly Dictionary<byte, double> m_hostChatLastTime = new();
        private readonly Dictionary<byte, double> m_hostRecentlyKickedUntil = new();
        private readonly List<ChatFeedEntry> m_chatHistory = new();
        private double m_lastLocalChatSentTime;
        private bool m_wasEnterKeyDown;
        private double m_chatReopenBlockedUntilRealTime;
        private TextBoxDialog m_activeChatDialog;

        // Profile announce tracking
        private bool m_localProfileAnnounced;
        private float m_profileAnnounceRetryTimer;

        // Host per-world player persistence (sc2_players.json)
        private string m_hostWorldSystemPath = string.Empty;
        private readonly Dictionary<ulong, PersistedPlayerRecord> m_persistedPlayers = new();
        private bool m_persistedPlayersDirty;
        private float m_persistedPlayersFlushTimer;
        private readonly Dictionary<long, ChunkAssemblyBuffer> m_chunkAssemblies = new();
        private int m_nextSocialTransferId;

        // Client inventory/clothing/position persistence sync state
        private ulong m_lastClientStateHash;
        private bool m_hasClientStateHash;
        private float m_clientStateDebounceTimer = -1f;
        private float m_clientPeriodicStateSaveTimer;
        private PersistedPlayerRecord m_pendingClientStateRestore;
        private bool m_clientStateRestoreApplied;
        private bool m_clientWaitingInitialRestore;
        private float m_clientRestoreGraceTimer;
        private bool m_clientDisconnectTriggered;
        private bool m_hostRoomClosingSent;

        private static readonly JsonSerializerOptions s_socialJsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        // =========================================================================================
        // LOCAL PROFILE (sc2_profile.json — PER-INSTALLATION ISOLATED)
        // =========================================================================================

        public static ulong LocalPlayerUid
        {
            get
            {
                EnsureLocalProfileLoaded();
                return s_localPlayerUid;
            }
        }

        public static string LocalNickname
        {
            get
            {
                EnsureLocalProfileLoaded();
                return s_localNickname;
            }
        }

        public static string LocalProfilePath
        {
            get
            {
                EnsureLocalProfileLoaded();
                return s_localProfilePath;
            }
        }

        public static string LocalRelayEndpoint
        {
            get
            {
                EnsureLocalProfileLoaded();
                lock (s_profileLock)
                {
                    return $"{s_localRelayHost}:{s_localRelayPort}";
                }
            }
        }

        public static string LastWanRelayEndpoint
        {
            get
            {
                EnsureLocalProfileLoaded();
                lock (s_profileLock)
                {
                    return s_lastWanRelayEndpoint;
                }
            }
        }

        public static bool IsUsingLocalRelay
        {
            get
            {
                EnsureLocalProfileLoaded();
                lock (s_profileLock)
                {
                    return IsLocalRelayHost(s_localRelayHost);
                }
            }
        }

        public static bool IsLocalRelayHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return true;
            string h = host.Trim();
            return string.Equals(h, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(h, "localhost", StringComparison.OrdinalIgnoreCase);
        }

        public static bool TryParseRelayEndpoint(string raw, out string host, out ushort port, out string normalized, out string error)
        {
            host = DefaultLocalRelayHost;
            port = DefaultRelayPort;
            normalized = DefaultLocalRelayEndpoint;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(raw))
            {
                error = "Direccion Relay vacia.";
                return false;
            }

            string trimmed = raw.Trim();
            if (trimmed.Length > 128)
            {
                error = "Direccion Relay demasiado larga.";
                return false;
            }

            string hostPart = trimmed;
            ushort parsedPort = DefaultRelayPort;
            int colonIdx = trimmed.LastIndexOf(':');
            if (colonIdx >= 0)
            {
                hostPart = trimmed.Substring(0, colonIdx).Trim();
                string portPart = trimmed.Substring(colonIdx + 1).Trim();
                if (!ushort.TryParse(portPart, out parsedPort) || parsedPort == 0)
                {
                    error = "Puerto invalido (usa 1-65535).";
                    return false;
                }
            }

            if (string.IsNullOrEmpty(hostPart))
            {
                error = "Host/IP del Relay vacio.";
                return false;
            }

            for (int i = 0; i < hostPart.Length; i++)
            {
                char c = hostPart[i];
                bool ok = (c >= 'a' && c <= 'z')
                    || (c >= 'A' && c <= 'Z')
                    || (c >= '0' && c <= '9')
                    || c == '.'
                    || c == '-';
                if (!ok)
                {
                    error = "Usa solo host DNS o IPv4 (ej. host:28900).";
                    return false;
                }
            }

            if (hostPart.StartsWith(".") || hostPart.EndsWith(".") || hostPart.Contains(".."))
            {
                error = "Formato de host/IP invalido.";
                return false;
            }

            host = hostPart;
            port = parsedPort;
            normalized = $"{hostPart}:{parsedPort}";
            return true;
        }

        public static bool TrySetLocalRelayEndpoint(string raw, out string normalized, out string error)
        {
            EnsureLocalProfileLoaded();
            if (!TryParseRelayEndpoint(raw, out string host, out ushort port, out normalized, out error))
            {
                return false;
            }

            lock (s_profileLock)
            {
                s_localRelayHost = host;
                s_localRelayPort = port;
                if (!IsLocalRelayHost(host))
                {
                    s_lastWanRelayEndpoint = normalized;
                }
                MultiplayerMenuDialog.RelayServerIp = host;
                MultiplayerMenuDialog.RelayServerPort = port;
                SaveLocalProfileUnlocked();
            }

            Log.Information($"[SC2-NetCore] Relay endpoint updated: {normalized}");
            return true;
        }

        /// <summary>
        /// Parses a LAN host endpoint (`192.168.1.50` or `192.168.1.50:28910`) with tolerance for
        /// stray spaces/newlines injected by Android soft keyboards around `.` and `:`.
        /// </summary>
        public static bool TryParseLanEndpoint(
            string raw,
            out string host,
            out ushort port,
            out string normalized,
            out string error)
        {
            host = string.Empty;
            port = DefaultLanPort;
            normalized = string.Empty;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(raw))
            {
                error = "Ingresa la IP LAN del Host (ej. 192.168.1.50).";
                return false;
            }

            string trimmed = raw.Trim();
            if (trimmed.Length > 128)
            {
                error = "Direccion LAN demasiado larga.";
                return false;
            }

            string rawHost = trimmed;
            ushort parsedPort = DefaultLanPort;
            int colonIdx = trimmed.LastIndexOf(':');
            if (colonIdx >= 0)
            {
                rawHost = trimmed.Substring(0, colonIdx).Trim();
                string portPart = trimmed.Substring(colonIdx + 1).Trim();
                if (!ushort.TryParse(portPart, out parsedPort) || parsedPort == 0)
                {
                    error = "Puerto LAN invalido (usa 1-65535, por defecto 28910).";
                    return false;
                }
            }

            // Mobile soft keyboards often auto-insert a space after '.' (e.g. "192. 168. 1. 50").
            bool looksNumericIpv4 = true;
            for (int i = 0; i < rawHost.Length; i++)
            {
                char c = rawHost[i];
                if (!((c >= '0' && c <= '9') || c == '.' || char.IsWhiteSpace(c)))
                {
                    looksNumericIpv4 = false;
                    break;
                }
            }

            string cleanHost;
            if (looksNumericIpv4)
            {
                StringBuilder sb = new(rawHost.Length);
                for (int i = 0; i < rawHost.Length; i++)
                {
                    char c = rawHost[i];
                    if (!char.IsWhiteSpace(c) && !char.IsControl(c))
                    {
                        sb.Append(c);
                    }
                }
                cleanHost = sb.ToString();
            }
            else
            {
                cleanHost = rawHost;
            }

            if (string.IsNullOrEmpty(cleanHost))
            {
                error = "Host/IP LAN vacio.";
                return false;
            }

            if (IPAddress.TryParse(cleanHost, out IPAddress parsedIp))
            {
                if (parsedIp.AddressFamily != AddressFamily.InterNetwork)
                {
                    error = "LAN Directo usa IPv4 (ej. 192.168.1.50).";
                    return false;
                }
                cleanHost = parsedIp.ToString();
            }
            else
            {
                for (int i = 0; i < cleanHost.Length; i++)
                {
                    char c = cleanHost[i];
                    bool ok = (c >= 'a' && c <= 'z')
                        || (c >= 'A' && c <= 'Z')
                        || (c >= '0' && c <= '9')
                        || c == '.'
                        || c == '-';
                    if (!ok)
                    {
                        error = "Formato IP LAN invalido (ej. 192.168.1.50:28910).";
                        return false;
                    }
                }
                if (cleanHost.StartsWith(".") || cleanHost.EndsWith(".") || cleanHost.Contains(".."))
                {
                    error = "Formato IP/Host LAN invalido.";
                    return false;
                }
            }

            host = cleanHost;
            port = parsedPort;
            normalized = $"{cleanHost}:{parsedPort}";
            return true;
        }

        public static void SaveLastLanEndpoint(string normalized)
        {
            if (string.IsNullOrWhiteSpace(normalized)) return;
            EnsureLocalProfileLoaded();
            lock (s_profileLock)
            {
                s_lastLanEndpoint = normalized.Trim();
                SaveLocalProfileUnlocked();
            }
        }

        private static bool IsPrivateLanIpv4(IPAddress ip)
        {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = ip.GetAddressBytes();
            if (b.Length != 4) return false;
            if (b[0] == 10) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            return false;
        }

        private static bool IsIgnoredLanInterfaceName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = name.ToLowerInvariant();
            return n.StartsWith("lo")
                || n.StartsWith("rmnet")
                || n.StartsWith("ccmni")
                || n.StartsWith("pdp")
                || n.StartsWith("wwan")
                || n.StartsWith("tun")
                || n.StartsWith("tap")
                || n.StartsWith("ppp")
                || n.StartsWith("dummy")
                || n.StartsWith("v4-rmnet")
                || n.Contains("cellular")
                || n.Contains("vpn")
                || n.Contains("loopback");
        }

        private static int ScoreLanInterface(NetworkInterface ni, IPAddress ip)
        {
            string name = (ni?.Name ?? string.Empty).ToLowerInvariant();
            string desc = (ni?.Description ?? string.Empty).ToLowerInvariant();
            if (IsIgnoredLanInterfaceName(name) || IsIgnoredLanInterfaceName(desc))
            {
                return -1000;
            }

            byte[] b = ip.GetAddressBytes();
            if (b.Length != 4 || b[0] == 127 || (b[0] == 169 && b[1] == 254))
            {
                return -1000;
            }

            int score = 0;
            if (IsPrivateLanIpv4(ip)) score += 100;
            if (b[0] == 192 && b[1] == 168) score += 25;

            if (name.StartsWith("wlan") || name.StartsWith("swlan") || name.StartsWith("ap") || name.Contains("wifi") || name.Contains("softap"))
            {
                score += 80;
            }
            else if (ni != null && ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            {
                score += 70;
            }
            else if (ni != null && ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet)
            {
                score += 50;
            }

            if (desc.Contains("virtual") || desc.Contains("vethernet") || desc.Contains("wsl") || desc.Contains("hyper-v") || desc.Contains("vmware") || desc.Contains("virtualbox"))
            {
                score -= 60;
            }

            return score;
        }

        /// <summary>
        /// Detects the best local LAN IPv4 address (preferring Wi-Fi/Hotspot wlan0/ap0/Ethernet
        /// RFC1918 addresses and filtering out loopback, link-local, and cellular rmnet interfaces)
        /// plus subnet broadcast addresses for Android/Windows LAN discovery.
        /// </summary>
        public static void DetectLocalLanNetwork(out string bestLocalIpv4, out string broadcastTargetsCsv)
        {
            bestLocalIpv4 = string.Empty;
            int bestScore = int.MinValue;
            List<string> broadcasts = new();

            try
            {
                NetworkInterface[] interfaces = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < interfaces.Length; i++)
                {
                    NetworkInterface ni = interfaces[i];
                    try
                    {
                        if (ni == null || ni.OperationalStatus != OperationalStatus.Up) continue;
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                        IPInterfaceProperties props = ni.GetIPProperties();
                        if (props?.UnicastAddresses == null) continue;

                        foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                        {
                            IPAddress ip = uni?.Address;
                            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork) continue;

                            int score = ScoreLanInterface(ni, ip);
                            if (score < 0) continue;

                            string ipStr = ip.ToString();
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestLocalIpv4 = ipStr;
                            }

                            try
                            {
                                IPAddress mask = uni.IPv4Mask;
                                if (mask != null && mask.AddressFamily == AddressFamily.InterNetwork)
                                {
                                    byte[] ipBytes = ip.GetAddressBytes();
                                    byte[] maskBytes = mask.GetAddressBytes();
                                    if (ipBytes.Length == 4 && maskBytes.Length == 4)
                                    {
                                        byte[] bcast = new byte[4];
                                        for (int k = 0; k < 4; k++)
                                        {
                                            bcast[k] = (byte)(ipBytes[k] | (~maskBytes[k] & 0xFF));
                                        }
                                        string bcastStr = new IPAddress(bcast).ToString();
                                        if (bcastStr != "0.0.0.0" && !broadcasts.Contains(bcastStr))
                                        {
                                            broadcasts.Add(bcastStr);
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] LAN NetworkInterface enumeration notice: {ex.Message}");
            }

            // Fallback UDP routing probe (does NOT transmit packets; queries OS routing table)
            if (string.IsNullOrEmpty(bestLocalIpv4))
            {
                try
                {
                    using Socket probe = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    probe.Connect(new IPEndPoint(IPAddress.Parse("192.168.255.254"), DefaultLanPort));
                    if (probe.LocalEndPoint is IPEndPoint localEp
                        && localEp.Address.AddressFamily == AddressFamily.InterNetwork
                        && !IPAddress.IsLoopback(localEp.Address))
                    {
                        byte[] b = localEp.Address.GetAddressBytes();
                        if (!(b[0] == 169 && b[1] == 254))
                        {
                            bestLocalIpv4 = localEp.Address.ToString();
                            string guessBcast = $"{b[0]}.{b[1]}.{b[2]}.255";
                            if (!broadcasts.Contains(guessBcast)) broadcasts.Add(guessBcast);
                        }
                    }
                }
                catch { }
            }

            if (!broadcasts.Contains("255.255.255.255"))
            {
                broadcasts.Add("255.255.255.255");
            }
            broadcastTargetsCsv = string.Join(",", broadcasts);
        }

        public static bool StartLanDirectHost(ushort port, out string localEndpointDisplay, out string error)
        {
            error = string.Empty;
            localEndpointDisplay = string.Empty;
            if (!NativeBridge.IsNativeCoreReady)
            {
                error = string.IsNullOrEmpty(NativeBridge.LastNativeLoadError)
                    ? "Motor nativo Rust no inicializado."
                    : NativeBridge.LastNativeLoadError;
                return false;
            }

            ushort bindPort = port > 0 ? port : DefaultLanPort;
            NativeBridge.LanStopScan();
            int rc = NativeBridge.StartNetwork(NetworkMode.Host, bindPort, null, 0);
            if (rc != 0)
            {
                string nativeErr = NativeBridge.GetLastNativeError();
                error = string.IsNullOrEmpty(nativeErr)
                    ? $"No se pudo abrir puerto UDP {bindPort} para LAN."
                    : $"Error LAN (puerto {bindPort}): {nativeErr}";
                return false;
            }

            s_isLanDirectMode = true;
            s_activeLanPort = bindPort;
            SetActiveRoom(true, $"LAN:{bindPort}");
            DetectLocalLanNetwork(out string localIp, out string bcastCsv);
            localEndpointDisplay = string.IsNullOrEmpty(localIp) ? $"<IP Wi-Fi>:{bindPort}" : $"{localIp}:{bindPort}";

            RefreshLanHostBeaconMetadata(bcastCsv);
            Log.Information($"[SC2-NetCore] Direct LAN Host started on 0.0.0.0:{bindPort} (local={localEndpointDisplay}, broadcasts='{bcastCsv}').");
            return true;
        }

        public static bool StartLanDirectClient(string rawEndpoint, out string normalizedEndpoint, out string error)
        {
            normalizedEndpoint = string.Empty;
            error = string.Empty;

            if (!NativeBridge.IsNativeCoreReady)
            {
                error = string.IsNullOrEmpty(NativeBridge.LastNativeLoadError)
                    ? "Motor nativo Rust no inicializado."
                    : NativeBridge.LastNativeLoadError;
                return false;
            }

            if (!TryParseLanEndpoint(rawEndpoint, out string host, out ushort port, out normalizedEndpoint, out error))
            {
                return false;
            }

            StopLanHostBeacon();
            int rc = NativeBridge.StartNetwork(NetworkMode.Client, 0, host, port);
            if (rc != 0)
            {
                string nativeErr = NativeBridge.GetLastNativeError();
                error = string.IsNullOrEmpty(nativeErr)
                    ? $"No se pudo conectar por LAN a {normalizedEndpoint}."
                    : $"Error LAN ({normalizedEndpoint}): {nativeErr}";
                return false;
            }

            SaveLastLanEndpoint(normalizedEndpoint);
            s_isLanDirectMode = true;
            s_activeLanPort = port;
            SetActiveRoom(false, $"LAN:{host}:{port}");
            Log.Information($"[SC2-NetCore] Direct LAN Client connecting to {normalizedEndpoint}...");
            return true;
        }

        public static void RefreshLanHostBeaconMetadata(string precomputedBroadcastsCsv = null)
        {
            if (!s_isLanDirectMode || !IsRoomActive || !IsHost || !NativeBridge.IsNativeCoreReady)
            {
                return;
            }

            SubsystemMultiplayerBridge bridge = s_activeBridgeInstance;
            byte players = (byte)Math.Clamp((int)((bridge?.ConnectedPeers ?? 0) + 1), 1, 8);
            GameMode? mode = GetCurrentWorldGameMode();
            byte gameModeByte = mode.HasValue ? (byte)mode.Value : (byte)0;
            string worldName = bridge?.m_subsystemGameInfo?.WorldSettings?.Name;
            if (string.IsNullOrWhiteSpace(worldName))
            {
                worldName = "Esperando mundo...";
            }

            string bcastCsv = precomputedBroadcastsCsv;
            if (string.IsNullOrEmpty(bcastCsv))
            {
                DetectLocalLanNetwork(out _, out bcastCsv);
            }

            NativeBridge.LanStartBroadcast(
                s_activeLanPort,
                players,
                8,
                gameModeByte,
                LocalNickname,
                worldName,
                bcastCsv);
        }

        public static void StopLanHostBeacon()
        {
            s_isLanDirectMode = false;
            NativeBridge.LanStopBroadcast();
        }

        public static bool TryToggleLocalVsWanRelay(out string activeEndpoint, out bool isLocal)
        {
            EnsureLocalProfileLoaded();
            lock (s_profileLock)
            {
                if (!IsLocalRelayHost(s_localRelayHost))
                {
                    s_lastWanRelayEndpoint = $"{s_localRelayHost}:{s_localRelayPort}";
                    s_localRelayHost = DefaultLocalRelayHost;
                    s_localRelayPort = DefaultRelayPort;
                    MultiplayerMenuDialog.RelayServerIp = s_localRelayHost;
                    MultiplayerMenuDialog.RelayServerPort = s_localRelayPort;
                    SaveLocalProfileUnlocked();
                    activeEndpoint = DefaultLocalRelayEndpoint;
                    isLocal = true;
                    return true;
                }

                string wanCandidate = !string.IsNullOrWhiteSpace(s_lastWanRelayEndpoint)
                    ? s_lastWanRelayEndpoint
                    : DefaultWanRelayEndpoint;

                if (TryParseRelayEndpoint(wanCandidate, out string wanHost, out ushort wanPort, out string wanNormalized, out _)
                    && !IsLocalRelayHost(wanHost))
                {
                    s_localRelayHost = wanHost;
                    s_localRelayPort = wanPort;
                    s_lastWanRelayEndpoint = wanNormalized;
                    MultiplayerMenuDialog.RelayServerIp = wanHost;
                    MultiplayerMenuDialog.RelayServerPort = wanPort;
                    SaveLocalProfileUnlocked();
                    activeEndpoint = wanNormalized;
                    isLocal = false;
                    return true;
                }

                activeEndpoint = $"{s_localRelayHost}:{s_localRelayPort}";
                isLocal = true;
                return false;
            }
        }

        public static void EnsureLocalProfileLoaded()
        {
            lock (s_profileLock)
            {
                if (s_localProfileLoaded) return;
                s_localProfileLoaded = true;

                s_localProfilePath = ResolveLocalProfilePath();
                bool loaded = false;

                try
                {
                    if (!string.IsNullOrEmpty(s_localProfilePath) && File.Exists(s_localProfilePath))
                    {
                        string json = File.ReadAllText(s_localProfilePath, Encoding.UTF8);
                        LocalProfileConfig cfg = JsonSerializer.Deserialize<LocalProfileConfig>(json, s_socialJsonOptions);
                        if (cfg != null && cfg.PlayerUid != 0)
                        {
                            s_localPlayerUid = cfg.PlayerUid;
                            s_localNickname = SanitizeNickname(cfg.Nickname, fallback: GenerateDefaultNickname(cfg.PlayerUid));
                            bool needsMigrationSave = false;

                            if (!string.IsNullOrWhiteSpace(cfg.RelayEndpoint)
                                && TryParseRelayEndpoint(cfg.RelayEndpoint, out string rHost, out ushort rPort, out string rNorm, out _))
                            {
                                s_localRelayHost = rHost;
                                s_localRelayPort = rPort;
                                if (!IsLocalRelayHost(rHost))
                                {
                                    s_lastWanRelayEndpoint = rNorm;
                                }
                            }
                            else
                            {
                                s_localRelayHost = DefaultWanRelayHost;
                                s_localRelayPort = DefaultRelayPort;
                                needsMigrationSave = true;
                            }

                            if (!string.IsNullOrWhiteSpace(cfg.LastWanRelayEndpoint)
                                && TryParseRelayEndpoint(cfg.LastWanRelayEndpoint, out string wHost, out _, out string wNorm, out _)
                                && !IsLocalRelayHost(wHost))
                            {
                                s_lastWanRelayEndpoint = wNorm;
                            }
                            else if (string.IsNullOrWhiteSpace(s_lastWanRelayEndpoint))
                            {
                                s_lastWanRelayEndpoint = DefaultWanRelayEndpoint;
                            }

                            if (!string.IsNullOrWhiteSpace(cfg.LastLanEndpoint)
                                && TryParseLanEndpoint(cfg.LastLanEndpoint, out _, out _, out string lanNorm, out _))
                            {
                                s_lastLanEndpoint = lanNorm;
                            }

                            // Phase 15.4: One-time migration for legacy profiles (ProfileVersion < 2) that
                            // defaulted to localhost or a raw numeric IPv4 relay endpoint. Once upgraded
                            // to ProfileVersion = 2, an explicit user click on "Usar Local" or custom IP is respected.
                            if (cfg.ProfileVersion < CurrentProfileVersion)
                            {
                                string currentNorm = $"{s_localRelayHost}:{s_localRelayPort}";
                                bool wasLegacyDefault = string.Equals(currentNorm, DefaultLocalRelayEndpoint, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(currentNorm, $"localhost:{DefaultRelayPort}", StringComparison.OrdinalIgnoreCase)
                                    || (s_localRelayPort == DefaultRelayPort && System.Net.IPAddress.TryParse(s_localRelayHost, out _));
                                if (wasLegacyDefault)
                                {
                                    s_localRelayHost = DefaultWanRelayHost;
                                    s_localRelayPort = DefaultRelayPort;
                                    Log.Information($"[SC2-NetCore] Migrated legacy sc2_profile.json (v{cfg.ProfileVersion}->v{CurrentProfileVersion}) Relay '{currentNorm}' -> '{DefaultWanRelayEndpoint}'.");
                                }
                                if (string.IsNullOrWhiteSpace(s_lastWanRelayEndpoint)
                                    || (TryParseRelayEndpoint(s_lastWanRelayEndpoint, out string lastWanHost, out ushort lastWanPort, out _, out _)
                                        && lastWanPort == DefaultRelayPort
                                        && System.Net.IPAddress.TryParse(lastWanHost, out _)))
                                {
                                    s_lastWanRelayEndpoint = DefaultWanRelayEndpoint;
                                }
                                needsMigrationSave = true;
                            }

                            if (needsMigrationSave)
                            {
                                SaveLocalProfileUnlocked();
                            }
                            loaded = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning($"[SC2-NetCore] Notice reading sc2_profile.json: {ex.Message}");
                }

                if (!loaded)
                {
                    s_localPlayerUid = GenerateRandomNonZeroUid();
                    s_localNickname = GenerateDefaultNickname(s_localPlayerUid);
                    s_localRelayHost = DefaultWanRelayHost;
                    s_localRelayPort = DefaultRelayPort;
                    s_lastWanRelayEndpoint = DefaultWanRelayEndpoint;
                    SaveLocalProfileUnlocked();
                }

                MultiplayerMenuDialog.RelayServerIp = s_localRelayHost;
                MultiplayerMenuDialog.RelayServerPort = s_localRelayPort;

                Log.Information($"[SC2-NetCore] Local profile loaded: Nick='{s_localNickname}', UID=0x{s_localPlayerUid:X16}, Relay='{s_localRelayHost}:{s_localRelayPort}', Path='{s_localProfilePath}'");
            }
        }

        public static string SetLocalNickname(string rawNickname)
        {
            EnsureLocalProfileLoaded();
            string sanitized;
            lock (s_profileLock)
            {
                sanitized = SanitizeNickname(rawNickname, fallback: s_localNickname);
                s_localNickname = sanitized;
                SaveLocalProfileUnlocked();
            }

            SubsystemMultiplayerBridge bridge = s_activeBridgeInstance;
            if (bridge != null && IsRoomActive)
            {
                bridge.SendLocalProfileAnnounce(targetId: 255, isSnapshot: false);
                bridge.m_peerNicknames[LocalPlayerId] = sanitized;
            }
            return sanitized;
        }

        private static string ResolveLocalProfilePath()
        {
            List<string> candidates = new();

            if (OperatingSystem.IsWindows())
            {
                // Keep Windows Instance 1 and Instance 2 strictly isolated by using BaseDirectory/Mods first.
                string baseDir = AppDomain.CurrentDomain.BaseDirectory ?? string.Empty;
                if (!string.IsNullOrEmpty(baseDir))
                {
                    string modsDir = Path.Combine(baseDir, "Mods");
                    if (Directory.Exists(modsDir))
                    {
                        candidates.Add(Path.Combine(modsDir, "sc2_profile.json"));
                    }
                    candidates.Add(Path.Combine(baseDir, "sc2_profile.json"));
                }

                try
                {
                    string appPath = Engine.Storage.GetSystemPath("app:");
                    if (!string.IsNullOrEmpty(appPath))
                    {
                        candidates.Add(Path.Combine(appPath, "sc2_profile.json"));
                    }
                }
                catch { }
            }
            else
            {
                // Android / Unix: never assume AppDomain.BaseDirectory is writable, and never place loose
                // files inside Mods/ so FastDebugModEntity does not scan them. Prefer SC-API's writable
                // external data folder (e.g. /sdcard/Survivalcraft2.4_API1.9/sc2_profile.json), then app
                // private storage (Environment.SpecialFolder.Personal).
                try
                {
                    string docPath = Engine.Storage.GetSystemPath(ModsManager.DocPath);
                    if (!string.IsNullOrEmpty(docPath))
                    {
                        candidates.Add(Path.Combine(docPath, "sc2_profile.json"));
                    }
                }
                catch { }

                try
                {
                    string modsPath = Engine.Storage.GetSystemPath(ModsManager.ModsPath);
                    if (!string.IsNullOrEmpty(modsPath))
                    {
                        string parentDir = Path.GetDirectoryName(modsPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        if (!string.IsNullOrEmpty(parentDir))
                        {
                            candidates.Add(Path.Combine(parentDir, "sc2_profile.json"));
                        }
                    }
                }
                catch { }

                try
                {
                    string dataPath = Engine.Storage.GetSystemPath("data:");
                    if (!string.IsNullOrEmpty(dataPath))
                    {
                        candidates.Add(Path.Combine(dataPath, "sc2_profile.json"));
                    }
                }
                catch { }

                try
                {
                    string personal = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                    if (!string.IsNullOrEmpty(personal))
                    {
                        candidates.Add(Path.Combine(personal, "SC2NetCore", "sc2_profile.json"));
                    }
                }
                catch { }
            }

            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(localAppData))
                {
                    candidates.Add(Path.Combine(localAppData, "SC2NetCore", "sc2_profile.json"));
                }
            }
            catch { }

            foreach (string path in candidates)
            {
                try
                {
                    string dir = Path.GetDirectoryName(path);
                    if (string.IsNullOrEmpty(dir)) continue;
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    if (File.Exists(path)) return path;

                    // Probe writability safely
                    string probe = path + ".probe";
                    File.WriteAllText(probe, "1", Encoding.UTF8);
                    File.Delete(probe);
                    return path;
                }
                catch { }
            }

            return candidates.Count > 0 ? candidates[0] : "sc2_profile.json";
        }

        private static void SaveLocalProfileUnlocked()
        {
            if (string.IsNullOrEmpty(s_localProfilePath)) return;
            try
            {
                string dir = Path.GetDirectoryName(s_localProfilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                LocalProfileConfig cfg = new()
                {
                    ProfileVersion = CurrentProfileVersion,
                    PlayerUid = s_localPlayerUid,
                    Nickname = s_localNickname,
                    RelayEndpoint = $"{s_localRelayHost}:{s_localRelayPort}",
                    LastWanRelayEndpoint = s_lastWanRelayEndpoint,
                    LastLanEndpoint = s_lastLanEndpoint
                };
                string json = JsonSerializer.Serialize(cfg, s_socialJsonOptions);
                AtomicWriteUtf8File(s_localProfilePath, json);
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] Failed to save sc2_profile.json: {ex.Message}");
            }
        }

        private static ulong GenerateRandomNonZeroUid()
        {
            byte[] buf = new byte[8];
            ulong uid = 0;
            while (uid == 0)
            {
                RandomNumberGenerator.Fill(buf);
                uid = BitConverter.ToUInt64(buf, 0);
            }
            return uid;
        }

        private static string GenerateDefaultNickname(ulong uid)
        {
            return $"Jugador_{(uid % 10000UL):D4}";
        }

        public static string SanitizeNickname(string raw, string fallback = "Jugador")
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            StringBuilder sb = new(24);
            bool lastSpace = false;
            for (int i = 0; i < raw.Length && sb.Length < 20; i++)
            {
                char c = raw[i];
                if (c == '\r' || c == '\n' || c == '\t' || char.IsControl(c)) continue;
                if (char.IsWhiteSpace(c))
                {
                    if (sb.Length == 0 || lastSpace) continue;
                    sb.Append(' ');
                    lastSpace = true;
                }
                else
                {
                    sb.Append(c);
                    lastSpace = false;
                }
            }
            string result = sb.ToString().Trim();
            if (result.Length == 0) return fallback;
            // Also clamp UTF-8 byte length <= 32 for ProfileAnnounce
            while (result.Length > 1 && Encoding.UTF8.GetByteCount(result) > 32)
            {
                result = result.Substring(0, result.Length - 1);
            }
            return result.Length > 0 ? result : fallback;
        }

        public static string SanitizeChatText(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            StringBuilder sb = new(128);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c == '\r' || c == '\n' || c == '\t')
                {
                    sb.Append(' ');
                    continue;
                }
                if (char.IsControl(c)) continue;
                sb.Append(c);
            }
            string cleaned = sb.ToString().Trim();
            while (cleaned.Length > 0 && Encoding.UTF8.GetByteCount(cleaned) > 120)
            {
                cleaned = cleaned.Substring(0, cleaned.Length - 1);
            }
            return cleaned.Trim();
        }

        private static void AtomicWriteUtf8File(string targetPath, string content)
        {
            string tmpPath = targetPath + ".tmp";
            File.WriteAllText(tmpPath, content, Encoding.UTF8);
            File.Move(tmpPath, targetPath, overwrite: true);
        }

        // =========================================================================================
        // LIFECYCLE & RESET
        // =========================================================================================

        private void InitSocialState(string hostWorldSystemPath)
        {
            EnsureLocalProfileLoaded();
            ResetSocialState();

            m_hostWorldSystemPath = hostWorldSystemPath ?? string.Empty;
            m_peerNicknames[LocalPlayerId] = LocalNickname;
            m_peerUids[LocalPlayerId] = LocalPlayerUid;

            if (!string.IsNullOrEmpty(m_hostWorldSystemPath) && (!IsRoomActive || IsHost))
            {
                LoadHostPersistedPlayers();
            }

            if (IsRoomActive)
            {
                if (!IsHost)
                {
                    m_clientWaitingInitialRestore = true;
                    m_clientRestoreGraceTimer = 3.0f;
                }
                SendLocalProfileAnnounce(targetId: IsHost ? (byte)255 : (byte)0, isSnapshot: false);
            }
        }

        internal void ResetSocialState()
        {
            m_peerNicknames.Clear();
            m_peerUids.Clear();
            m_peerAppearances.Clear();
            m_peerCustomSkinPngs.Clear();
            m_skinChunkAssemblies.Clear();
            m_outgoingSkinChunkQueue.Clear();
            m_lastLocalAppearanceHash = 0;
            m_hasLocalAppearanceHash = false;
            m_localAppearancePollTimer = 0f;
            m_lastAnnouncedLocalSkinHash = 0;
            m_hostChatLastTime.Clear();
            m_hostRecentlyKickedUntil.Clear();
            m_chatHistory.Clear();
            m_chunkAssemblies.Clear();
            m_persistedPlayers.Clear();
            m_persistedPlayersDirty = false;
            m_persistedPlayersFlushTimer = 0f;
            m_hostWorldSystemPath = string.Empty;
            m_lastLocalChatSentTime = 0.0;
            m_wasEnterKeyDown = false;
            m_chatReopenBlockedUntilRealTime = 0.0;
            m_activeChatDialog = null;
            m_localProfileAnnounced = false;
            m_profileAnnounceRetryTimer = 0f;
            m_lastClientStateHash = 0;
            m_hasClientStateHash = false;
            m_clientStateDebounceTimer = -1f;
            m_clientPeriodicStateSaveTimer = 0f;
            m_pendingClientStateRestore = null;
            m_clientStateRestoreApplied = false;
            m_clientWaitingInitialRestore = false;
            m_clientRestoreGraceTimer = 0f;
            m_clientDisconnectTriggered = false;
            m_hostRoomClosingSent = false;
            m_nextSocialTransferId = 0;
            m_social0fTx = 0;
            m_social0fRx = 0;
            m_social0fRejected = 0;
        }

        internal void OnSocialRoomActivated()
        {
            EnsureLocalProfileLoaded();
            m_localProfileAnnounced = false;
            m_profileAnnounceRetryTimer = 0f;
            m_hostRoomClosingSent = false;
            m_clientDisconnectTriggered = false;
            m_peerNicknames[LocalPlayerId] = LocalNickname;
            m_peerUids[LocalPlayerId] = LocalPlayerUid;

            if (IsHost && !string.IsNullOrEmpty(m_hostWorldSystemPath) && m_persistedPlayers.Count == 0)
            {
                LoadHostPersistedPlayers();
            }

            if (IsRoomActive)
            {
                SendLocalProfileAnnounce(targetId: IsHost ? (byte)255 : (byte)0, isSnapshot: false);
            }
        }

        public string GetPlayerDisplayName(byte playerId)
        {
            if (playerId == LocalPlayerId)
            {
                return LocalNickname;
            }
            if (m_peerNicknames.TryGetValue(playerId, out string nick) && !string.IsNullOrEmpty(nick))
            {
                return nick;
            }
            return playerId == 0 ? "Anfitrion" : $"Jugador #{playerId}";
        }

        public static string GetPlayerDisplayNameStatic(byte playerId)
        {
            SubsystemMultiplayerBridge bridge = s_activeBridgeInstance;
            if (bridge != null) return bridge.GetPlayerDisplayName(playerId);
            return playerId == 0 ? "Anfitrion" : $"Jugador #{playerId}";
        }

        public static List<(byte PlayerId, string DisplayName)> GetConnectedClientsForMenu()
        {
            List<(byte, string)> result = new();
            SubsystemMultiplayerBridge bridge = s_activeBridgeInstance;
            if (bridge == null || !IsRoomActive) return result;

            foreach (byte id in bridge.m_puppets.Keys)
            {
                if (id >= 1 && id <= 7)
                {
                    result.Add((id, bridge.GetPlayerDisplayName(id)));
                }
            }
            result.Sort((a, b) => a.Item1.CompareTo(b.Item1));
            return result;
        }

        public static bool IsChatInputOpen
        {
            get
            {
                SubsystemMultiplayerBridge bridge = s_activeBridgeInstance;
                if (bridge?.m_activeChatDialog == null) return false;
                ReadOnlyList<Dialog> dialogs = DialogsManager.Dialogs;
                for (int i = 0; i < dialogs.Count; i++)
                {
                    if (ReferenceEquals(dialogs[i], bridge.m_activeChatDialog)) return true;
                }
                bridge.m_activeChatDialog = null;
                return false;
            }
        }

        internal bool IsPeerRecentlyKicked(byte playerId)
        {
            if (!m_hostRecentlyKickedUntil.TryGetValue(playerId, out double until)) return false;
            if (Time.RealTime <= until) return true;
            m_hostRecentlyKickedUntil.Remove(playerId);
            return false;
        }

        // =========================================================================================
        // TIME OF DAY MODE LIVE SELECTOR (HOST-AUTHORITATIVE)
        // =========================================================================================

        public static TimeOfDayMode? GetCurrentWorldTimeOfDayMode()
        {
            return s_activeBridgeInstance?.m_subsystemGameInfo?.WorldSettings?.TimeOfDayMode;
        }

        public static string FormatTimeOfDayModeLabel(TimeOfDayMode mode)
        {
            return mode switch
            {
                TimeOfDayMode.Changing => "Normal",
                TimeOfDayMode.Day => "Dia",
                TimeOfDayMode.Night => "Noche",
                TimeOfDayMode.Sunrise => "Amanecer",
                TimeOfDayMode.Sunset => "Atardecer",
                _ => mode.ToString()
            };
        }

        public static bool CycleHostTimeOfDayMode(out TimeOfDayMode newMode)
        {
            newMode = TimeOfDayMode.Changing;
            SubsystemMultiplayerBridge bridge = s_activeBridgeInstance;
            WorldSettings ws = bridge?.m_subsystemGameInfo?.WorldSettings;
            if (bridge == null || ws == null) return false;
            if (IsRoomActive && !IsHost) return false;

            int next = ((int)ws.TimeOfDayMode + 1) % 5;
            newMode = (TimeOfDayMode)next;
            bridge.ApplyLiveTimeOfDayMode(newMode, broadcastToPeers: IsRoomActive && IsHost, announceInChat: true);
            return true;
        }

        internal void ApplyLiveTimeOfDayMode(TimeOfDayMode targetMode, bool broadcastToPeers, bool announceInChat)
        {
            if ((int)targetMode < (int)TimeOfDayMode.Changing || (int)targetMode > (int)TimeOfDayMode.Sunset) return;
            WorldSettings ws = m_subsystemGameInfo?.WorldSettings;
            if (ws == null) return;

            TimeOfDayMode prev = ws.TimeOfDayMode;
            ws.TimeOfDayMode = targetMode;

            // Refresh SubsystemSky immediately so sun/moon/lighting match on the very next Draw().
            if (m_subsystemSky != null)
            {
                m_subsystemSky.UpdateMoonPhase();
                m_subsystemSky.UpdateLightAndViewParameters();
            }

            string label = FormatTimeOfDayModeLabel(targetMode);
            if (broadcastToPeers && IsRoomActive && IsHost)
            {
                SendTimeOfDayModeToPeer(255, targetMode);
                BroadcastHostWorldInfo(Project);
                if (announceInChat)
                {
                    BroadcastSystemChat($"Ciclo del dia cambiado a: {label}.", Color.Cyan);
                }
            }
            else if (announceInChat && prev != targetMode)
            {
                AddChatEntry("Sistema", $"Ciclo del dia: {label}.", isSystem: true, Color.Cyan);
            }

            Log.Information($"[SC2-NetCore] Live TimeOfDayMode updated: {prev} -> {targetMode} ({label})");
        }

        private void SendTimeOfDayModeToPeer(byte targetId, TimeOfDayMode mode)
        {
            if (!IsHost || !IsRoomActive) return;
            RoomSocialFFI pkt = new()
            {
                Action = (byte)SocialAction.TimeOfDayModeSync,
                SenderId = 0,
                TargetId = targetId,
                Flags = (byte)(targetId != 255 ? SocialFlags.IsSnapshot : SocialFlags.None),
                ParamI32 = (int)mode,
                ChunkIndex = 0,
                TotalChunks = 1
            };
            EmitRoomSocial(in pkt);
        }

        // =========================================================================================
        // KICK & CLEAN ROOM CLOSING (HOST UX)
        // =========================================================================================

        public static bool HostKickPlayer(byte targetId, string reason = "Expulsado por el Host.")
        {
            SubsystemMultiplayerBridge bridge = s_activeBridgeInstance;
            if (bridge == null || !IsRoomActive || !IsHost) return false;
            if (targetId < 1 || targetId > 7) return false;

            string displayName = bridge.GetPlayerDisplayName(targetId);
            string cleanReason = SanitizeChatText(reason);
            if (string.IsNullOrEmpty(cleanReason)) cleanReason = "Expulsado por el Host.";

            RoomSocialFFI kickPkt = new()
            {
                Action = (byte)SocialAction.KickPlayer,
                SenderId = 0,
                TargetId = targetId,
                Flags = (byte)SocialFlags.IsImmediateDisconnect,
                ParamI32 = 0,
                ChunkIndex = 0,
                TotalChunks = 1
            };
            kickPkt.SetPayloadUtf8(cleanReason, 120);
            bridge.EmitRoomSocial(in kickPkt);

            bridge.BroadcastSystemChat($"{displayName} fue expulsado por el Host.", Color.Orange);

            bridge.m_hostRecentlyKickedUntil[targetId] = Time.RealTime + 4.0;
            if (bridge.m_puppets.TryGetValue(targetId, out RemotePlayerPuppet puppet))
            {
                puppet.Despawn(bridge.Project);
                bridge.m_puppets.Remove(targetId);
            }
            bridge.m_peerNicknames.Remove(targetId);
            bridge.m_peerUids.Remove(targetId);
            bridge.m_peerAppearances.Remove(targetId);
            bridge.m_peerCustomSkinPngs.Remove(targetId);
            bridge.m_hostChatLastTime.Remove(targetId);
            bridge.m_hostMeleeLastAttackTime.Remove(targetId);
            bridge.m_hostCreatureLastAttackTime.Remove(targetId);
            NativeBridge.VoxelResetPeerSync(targetId);
            bridge.FlushHostPersistedPlayers(force: true);

            Log.Information($"[SC2-NetCore] Host kicked peer {targetId} ('{displayName}'): {cleanReason}");
            return true;
        }

        public static void CloseHostRoomCleanly(bool fromDispose = false)
        {
            SubsystemMultiplayerBridge bridge = s_activeBridgeInstance;
            if (!IsRoomActive || !IsHost) return;

            if (bridge != null && !bridge.m_hostRoomClosingSent)
            {
                bridge.m_hostRoomClosingSent = true;
                RoomSocialFFI closePkt = new()
                {
                    Action = (byte)SocialAction.RoomClosing,
                    SenderId = 0,
                    TargetId = 255,
                    Flags = (byte)SocialFlags.IsImmediateDisconnect,
                    ParamI32 = 0,
                    ChunkIndex = 0,
                    TotalChunks = 1
                };
                closePkt.SetPayloadUtf8("La sala fue cerrada por el Host.", 120);
                bridge.EmitRoomSocial(in closePkt);
                bridge.FlushHostPersistedPlayers(force: true);
                bridge.FlushVoxelDbToDisk();
                Log.Information($"[SC2-NetCore] Host sent RoomClosing (0x0F) to all clients and flushed sc2_players.json (fromDispose={fromDispose}, windowActive={Window.IsActive}).");

                // Brief flush window so the Rust UDP worker sends the RoomClosing datagram before shutdown.
                Thread.Sleep(85);
            }

            if (!fromDispose)
            {
                if (bridge != null)
                {
                    foreach (RemotePlayerPuppet puppet in bridge.m_puppets.Values)
                    {
                        puppet.Despawn(bridge.Project);
                    }
                    bridge.m_puppets.Clear();
                    bridge.m_peerNicknames.Clear();
                    bridge.m_peerUids.Clear();
                    bridge.m_peerAppearances.Clear();
                    bridge.m_peerCustomSkinPngs.Clear();
                    bridge.m_skinChunkAssemblies.Clear();
                    bridge.m_outgoingSkinChunkQueue.Clear();
                    bridge.m_lastAnnouncedLocalSkinHash = 0;
                    bridge.m_peerNicknames[0] = LocalNickname;
                    bridge.m_peerUids[0] = LocalPlayerUid;
                    bridge.AddChatEntry("Sistema", "Has cerrado la sala. Ahora estas en modo Offline.", isSystem: true, Color.Orange);
                }

                // Transition ONLY the network worker to Offline while keeping SC-VoxelDB open and intact
                // in RAM for this loaded world, so reopening a Host room never loses preexisting terrain/snow/ice deltas!
                StopLanHostBeacon();
                NativeBridge.StartNetwork(NetworkMode.Offline, 0, null, 0);
                SetActiveRoom(false, string.Empty);
                IsHost = false;
                LocalPlayerId = 0;
                MultiplayerMenuDialog.ClearActiveSessionCodes();
                Log.Information("[SC2-NetCore] Host room closed cleanly -> Offline mode (SC-VoxelDB preserved for same-world reopen).");
            }
        }

        // =========================================================================================
        // CHAT INPUT & FEED
        // =========================================================================================

        public static void OpenChatInputDialog()
        {
            SubsystemMultiplayerBridge bridge = s_activeBridgeInstance;
            if (bridge == null) return;
            if (!IsRoomActive)
            {
                ComponentPlayer lpOffline = bridge.GetLocalPlayerForEvents();
                lpOffline?.ComponentGui?.DisplaySmallMessage("[SC2] Abre o unete a una sala para usar el chat.", Color.Yellow, false, false);
                return;
            }
            if (IsChatInputOpen) return;

            ComponentPlayer lp = bridge.GetLocalPlayerForEvents();
            ContainerWidget parent = lp?.GuiWidget;
            string chatPromptTitle = OperatingSystem.IsAndroid()
                ? "Chat de Sala"
                : "Chat de Sala (Enter para enviar)";
            TextBoxDialog dlg = new(chatPromptTitle, string.Empty, 120, submitted =>
            {
                bridge.m_activeChatDialog = null;
                // Anti-bounce: Enter used to submit (or Escape to cancel) must never re-open chat immediately.
                bridge.m_wasEnterKeyDown = true;
                bridge.m_chatReopenBlockedUntilRealTime = Time.RealTime + ChatReopenCooldownSeconds;
                if (!string.IsNullOrWhiteSpace(submitted))
                {
                    bridge.SendLocalChatMessage(submitted);
                }
            });
            bridge.m_activeChatDialog = dlg;
            bridge.m_wasEnterKeyDown = true;
            DialogsManager.ShowDialog(parent, dlg);
            TryOpenTouchVirtualKeyboard(dlg);
        }

        internal static void TryOpenTouchVirtualKeyboard(TextBoxDialog dialog)
        {
            if (dialog == null || !OperatingSystem.IsAndroid()) return;
            try
            {
                if (dialog.m_textBoxWidget != null)
                {
                    dialog.m_textBoxWidget.HasFocus = true;
                    TextBoxWidget.ShowInputMethod();
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] Virtual keyboard notice: {ex.Message}");
            }
        }

        internal void AddChatEntry(string sender, string text, bool isSystem, Color color)
        {
            string cleanText = SanitizeChatText(text);
            if (string.IsNullOrEmpty(cleanText)) return;

            m_chatHistory.Add(new ChatFeedEntry
            {
                Sender = isSystem ? "Sistema" : (string.IsNullOrEmpty(sender) ? "Jugador" : sender),
                Text = cleanText,
                IsSystem = isSystem,
                Color = color,
                CreatedRealTime = Time.RealTime
            });
            while (m_chatHistory.Count > MaxChatHistoryEntries)
            {
                m_chatHistory.RemoveAt(0);
            }
        }

        internal void BroadcastSystemChat(string text, Color? colorOverride = null)
        {
            string clean = SanitizeChatText(text);
            if (string.IsNullOrEmpty(clean)) return;

            Color c = colorOverride ?? new Color(255, 220, 120, 255);
            AddChatEntry("Sistema", clean, isSystem: true, c);

            if (IsRoomActive && IsHost)
            {
                RoomSocialFFI pkt = new()
                {
                    Action = (byte)SocialAction.ChatMessage,
                    SenderId = 0,
                    TargetId = 255,
                    Flags = (byte)SocialFlags.IsSystemMessage,
                    ParamI32 = 0,
                    ChunkIndex = 0,
                    TotalChunks = 1
                };
                pkt.SetUid(LocalPlayerUid);
                pkt.SetPayloadUtf8(clean, 120);
                EmitRoomSocial(in pkt);
            }
        }

        internal void SendLocalChatMessage(string rawText)
        {
            if (!IsRoomActive) return;
            string clean = SanitizeChatText(rawText);
            if (string.IsNullOrEmpty(clean)) return;

            double now = Time.RealTime;
            if (!IsHost && (now - m_lastLocalChatSentTime) < ClientChatMinIntervalSeconds)
            {
                AddChatEntry("Sistema", "Espera un momento antes de enviar otro mensaje.", isSystem: true, Color.Yellow);
                return;
            }
            m_lastLocalChatSentTime = now;

            AddChatEntry(LocalNickname, clean, isSystem: false, Color.White);

            RoomSocialFFI pkt = new()
            {
                Action = (byte)SocialAction.ChatMessage,
                SenderId = LocalPlayerId,
                TargetId = IsHost ? (byte)255 : (byte)0,
                Flags = (byte)SocialFlags.None,
                ParamI32 = 0,
                ChunkIndex = 0,
                TotalChunks = 1
            };
            pkt.SetUid(LocalPlayerUid);
            pkt.SetPayloadUtf8(clean, 120);
            EmitRoomSocial(in pkt);
        }

        internal IReadOnlyList<ChatFeedEntry> GetChatHistoryForHud() => m_chatHistory;

        // =========================================================================================
        // PROFILE ANNOUNCE, APPEARANCE (SKIN/GENDER/CLOTHING) & PEER JOIN / LEAVE HOOKS
        // =========================================================================================

        private static uint ComputeFnv1a32(byte[] data)
        {
            uint h = 2166136261u;
            if (data != null)
            {
                for (int i = 0; i < data.Length; i++)
                {
                    h ^= data[i];
                    h *= 16777619u;
                }
            }
            return h == 0 ? 1u : h;
        }

        private bool TryLoadLocalCustomSkinPng(string skinName, out uint skinHash, out byte[] pngBytes)
        {
            skinHash = 0;
            pngBytes = null;
            if (string.IsNullOrWhiteSpace(skinName) || CharacterSkinsManager.IsBuiltIn(skinName))
            {
                return false;
            }

            if (string.Equals(m_cachedLocalCustomSkinName, skinName, StringComparison.Ordinal)
                && m_cachedLocalCustomSkinPng != null
                && m_cachedLocalCustomSkinHash != 0)
            {
                skinHash = m_cachedLocalCustomSkinHash;
                pngBytes = m_cachedLocalCustomSkinPng;
                return true;
            }

            try
            {
                string fileName = CharacterSkinsManager.GetFileName(skinName);
                if (string.IsNullOrEmpty(fileName)) return false;

                using Stream stream = Engine.Storage.OpenFile(fileName, OpenFileMode.Read);
                if (stream == null || stream.Length <= 0 || stream.Length > MaxCustomSkinPngBytes)
                {
                    Log.Warning($"[SC2-NetCore] Custom skin '{skinName}' skipped (size={stream?.Length ?? 0}B > {MaxCustomSkinPngBytes}B limit).");
                    return false;
                }

                byte[] raw = new byte[stream.Length];
                int readTotal = 0;
                while (readTotal < raw.Length)
                {
                    int r = stream.Read(raw, readTotal, raw.Length - readTotal);
                    if (r <= 0) break;
                    readTotal += r;
                }
                if (readTotal <= 0 || readTotal > MaxCustomSkinPngBytes) return false;
                if (readTotal < raw.Length)
                {
                    Array.Resize(ref raw, readTotal);
                }

                using MemoryStream verifyMs = new(raw);
                Engine.Media.Image img = Engine.Media.Image.Load(verifyMs);
                if (img == null
                    || img.Width <= 0 || img.Height <= 0
                    || img.Width > 512 || img.Height > 512
                    || !MathUtils.IsPowerOf2(img.Width) || !MathUtils.IsPowerOf2(img.Height))
                {
                    return false;
                }

                uint h = ComputeFnv1a32(raw);
                m_cachedLocalCustomSkinName = skinName;
                m_cachedLocalCustomSkinHash = h;
                m_cachedLocalCustomSkinPng = raw;
                skinHash = h;
                pngBytes = raw;
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] Notice loading local custom skin '{skinName}': {ex.Message}");
                return false;
            }
        }

        private void CaptureLocalAppearance(out RemotePlayerAppearance appearance, out byte[] customPngBytes)
        {
            customPngBytes = null;
            appearance = new RemotePlayerAppearance();

            PlayerData pd = m_subsystemPlayers?.PlayersData.Count > 0 ? m_subsystemPlayers.PlayersData[0] : null;
            if (pd != null)
            {
                appearance.PlayerClass = pd.PlayerClass;
                string rawSkin = pd.CharacterSkinName ?? string.Empty;
                if (string.IsNullOrWhiteSpace(rawSkin))
                {
                    rawSkin = pd.PlayerClass == PlayerClass.Female ? "$Female1" : "$Male1";
                }
                appearance.SkinName = rawSkin;

                if (!CharacterSkinsManager.IsBuiltIn(rawSkin)
                    && TryLoadLocalCustomSkinPng(rawSkin, out uint skinHash, out byte[] rawPng))
                {
                    appearance.IsCustomSkin = true;
                    appearance.SkinHash = skinHash;
                    customPngBytes = rawPng;
                }
                else
                {
                    appearance.IsCustomSkin = false;
                    appearance.SkinHash = 0;
                    if (!CharacterSkinsManager.IsBuiltIn(rawSkin))
                    {
                        appearance.SkinName = pd.PlayerClass == PlayerClass.Female ? "$Female1" : "$Male1";
                    }
                }
            }

            ComponentPlayer lp = pd?.ComponentPlayer;
            ComponentClothing clothing = lp?.ComponentClothing ?? lp?.Entity?.FindComponent<ComponentClothing>();
            if (clothing != null && ClothingSlot.ClothingSlots != null)
            {
                foreach (ClothingSlot slot in ClothingSlot.ClothingSlots.Values)
                {
                    try
                    {
                        ReadOnlyList<int> items = clothing.GetClothes(slot);
                        for (int i = 0; i < items.Count; i++)
                        {
                            if (items[i] != 0)
                            {
                                appearance.Clothing.Add(((byte)Math.Clamp(slot.StableId, 0, 255), items[i]));
                            }
                        }
                    }
                    catch { }
                }
            }
        }

        private static ulong ComputeAppearanceHash(RemotePlayerAppearance app)
        {
            ulong h = 14695981039346656037UL;
            if (app == null) return h;
            h = (h ^ (ulong)(byte)app.PlayerClass) * 1099511628211UL;
            h = (h ^ (app.IsCustomSkin ? 1UL : 0UL)) * 1099511628211UL;
            h = (h ^ app.SkinHash) * 1099511628211UL;
            if (!string.IsNullOrEmpty(app.SkinName))
            {
                for (int i = 0; i < app.SkinName.Length; i++)
                {
                    h = (h ^ app.SkinName[i]) * 1099511628211UL;
                }
            }
            if (app.Clothing != null)
            {
                for (int i = 0; i < app.Clothing.Count; i++)
                {
                    h = (h ^ app.Clothing[i].SlotStableId) * 1099511628211UL;
                    h = (h ^ (uint)app.Clothing[i].BlockValue) * 1099511628211UL;
                }
            }
            return h;
        }

        private static byte[] SerializeProfileAppearanceV2(string nickname, RemotePlayerAppearance app)
        {
            byte[] nickBytes = Encoding.UTF8.GetBytes(nickname ?? string.Empty);
            int nickLen = Math.Min(nickBytes.Length, 32);

            string skinName = app?.SkinName ?? "$Male1";
            byte[] skinBytes = Encoding.UTF8.GetBytes(skinName);
            int skinLen = Math.Min(skinBytes.Length, 36);

            // Header = 1(ver) + 1(nickLen) + nickLen + 1(class) + 1(skinLen) + skinLen + 1(skinFlags) + 4(skinHash) + 1(clothCount)
            int headerBytes = 10 + nickLen + skinLen;
            int maxClothingEntries = Math.Max(0, (RoomSocialFFI.MaxPayloadBytes - headerBytes) / 5);
            int clothCount = app?.Clothing != null ? Math.Min(app.Clothing.Count, Math.Min(maxClothingEntries, 16)) : 0;

            byte[] buf = new byte[headerBytes + clothCount * 5];
            int p = 0;
            buf[p++] = ProfileAppearanceWireVersion;
            buf[p++] = (byte)nickLen;
            if (nickLen > 0)
            {
                Buffer.BlockCopy(nickBytes, 0, buf, p, nickLen);
                p += nickLen;
            }
            buf[p++] = (byte)(app != null ? app.PlayerClass : PlayerClass.Male);
            buf[p++] = (byte)skinLen;
            if (skinLen > 0)
            {
                Buffer.BlockCopy(skinBytes, 0, buf, p, skinLen);
                p += skinLen;
            }
            buf[p++] = (byte)(app != null && app.IsCustomSkin ? 1 : 0);
            uint skinHash = app != null && app.IsCustomSkin ? app.SkinHash : 0u;
            buf[p++] = (byte)(skinHash & 0xFF);
            buf[p++] = (byte)((skinHash >> 8) & 0xFF);
            buf[p++] = (byte)((skinHash >> 16) & 0xFF);
            buf[p++] = (byte)((skinHash >> 24) & 0xFF);
            buf[p++] = (byte)clothCount;

            for (int i = 0; i < clothCount; i++)
            {
                var item = app.Clothing[i];
                buf[p++] = item.SlotStableId;
                int v = item.BlockValue;
                buf[p++] = (byte)(v & 0xFF);
                buf[p++] = (byte)((v >> 8) & 0xFF);
                buf[p++] = (byte)((v >> 16) & 0xFF);
                buf[p++] = (byte)((v >> 24) & 0xFF);
            }
            return buf;
        }

        private static bool TryDeserializeProfileAppearanceV2(byte[] data, out string nickname, out RemotePlayerAppearance appearance)
        {
            nickname = string.Empty;
            appearance = null;
            if (data == null || data.Length < 10) return false;
            int p = 0;
            byte ver = data[p++];
            if (ver != ProfileAppearanceWireVersion) return false;

            int nickLen = data[p++];
            if (p + nickLen + 8 > data.Length) return false;
            nickname = nickLen > 0 ? Encoding.UTF8.GetString(data, p, nickLen) : string.Empty;
            p += nickLen;

            byte rawClass = data[p++];
            PlayerClass playerClass = rawClass == (byte)PlayerClass.Female ? PlayerClass.Female : PlayerClass.Male;

            int skinLen = data[p++];
            if (p + skinLen + 6 > data.Length) return false;
            string skinName = skinLen > 0 ? Encoding.UTF8.GetString(data, p, skinLen) : string.Empty;
            p += skinLen;

            bool isCustom = (data[p++] & 0x01) != 0;
            uint skinHash = (uint)(data[p] | (data[p + 1] << 8) | (data[p + 2] << 16) | (data[p + 3] << 24));
            p += 4;
            int clothCount = data[p++];
            if (clothCount > 16 || p + clothCount * 5 > data.Length) return false;

            var app = new RemotePlayerAppearance
            {
                PlayerClass = playerClass,
                SkinName = string.IsNullOrWhiteSpace(skinName)
                    ? (playerClass == PlayerClass.Female ? "$Female1" : "$Male1")
                    : skinName,
                IsCustomSkin = isCustom && skinHash != 0,
                SkinHash = isCustom ? skinHash : 0u
            };

            int maxBlocks = BlocksManager.Blocks != null ? BlocksManager.Blocks.Length : 1024;
            for (int i = 0; i < clothCount; i++)
            {
                byte slotId = data[p++];
                int val = data[p] | (data[p + 1] << 8) | (data[p + 2] << 16) | (data[p + 3] << 24);
                p += 4;
                int contents = Terrain.ExtractContents(val);
                if (slotId < 8 && contents > 0 && contents < maxBlocks)
                {
                    app.Clothing.Add((slotId, val));
                }
            }

            appearance = app;
            return true;
        }

        private void QueueCustomSkinPngChunks(byte ownerSenderId, byte targetId, ulong uid, uint skinHash, byte[] pngBytes, bool isSnapshot)
        {
            if (!IsRoomActive || pngBytes == null || pngBytes.Length == 0 || pngBytes.Length > MaxCustomSkinPngBytes || skinHash == 0)
            {
                return;
            }

            int totalChunks = (pngBytes.Length + RoomSocialFFI.MaxPayloadBytes - 1) / RoomSocialFFI.MaxPayloadBytes;
            if (totalChunks < 1 || totalChunks > MaxCustomSkinChunks) return;

            SocialFlags flags = SocialFlags.IsSkinChunk;
            if (isSnapshot) flags |= SocialFlags.IsSnapshot;

            for (int idx = 0; idx < totalChunks; idx++)
            {
                int offset = idx * RoomSocialFFI.MaxPayloadBytes;
                int count = Math.Min(RoomSocialFFI.MaxPayloadBytes, pngBytes.Length - offset);
                RoomSocialFFI pkt = new()
                {
                    Action = (byte)SocialAction.ProfileAnnounce,
                    SenderId = ownerSenderId,
                    TargetId = targetId,
                    Flags = (byte)flags,
                    ParamI32 = (int)skinHash,
                    ChunkIndex = (byte)idx,
                    TotalChunks = (byte)totalChunks
                };
                pkt.SetUid(uid);
                pkt.SetPayloadBytes(pngBytes, offset, count);
                m_outgoingSkinChunkQueue.Enqueue(pkt);
            }
        }

        private void DrainOutgoingSkinChunkQueue()
        {
            if (!IsRoomActive || m_outgoingSkinChunkQueue.Count == 0) return;

            int sent = 0;
            while (sent < SkinChunksSendBudgetPerFrame && m_outgoingSkinChunkQueue.Count > 0)
            {
                RoomSocialFFI next = m_outgoingSkinChunkQueue.Peek();
                if (!EmitRoomSocial(in next))
                {
                    break;
                }
                m_outgoingSkinChunkQueue.Dequeue();
                sent++;
            }
        }

        private void TickLocalAppearanceWatch(float dt)
        {
            if (!IsRoomActive || !m_localProfileAnnounced) return;

            m_localAppearancePollTimer += dt;
            if (m_localAppearancePollTimer < LocalAppearancePollIntervalSeconds) return;
            m_localAppearancePollTimer = 0f;

            ComponentPlayer lp = GetLocalPlayerForEvents();
            if (lp?.Entity == null) return;

            CaptureLocalAppearance(out RemotePlayerAppearance app, out byte[] customPng);
            ulong hash = ComputeAppearanceHash(app);
            if (!m_hasLocalAppearanceHash)
            {
                m_lastLocalAppearanceHash = hash;
                m_hasLocalAppearanceHash = true;
                // Re-announce once local player entity & clothing finish loading so initial clothes sync immediately.
                SendLocalProfileAnnounce(targetId: IsHost ? (byte)255 : (byte)0, isSnapshot: false, forceSendCustomSkin: customPng != null && app.SkinHash != m_lastAnnouncedLocalSkinHash);
                return;
            }

            if (hash != m_lastLocalAppearanceHash)
            {
                m_lastLocalAppearanceHash = hash;
                bool skinChanged = app.IsCustomSkin && customPng != null && app.SkinHash != m_lastAnnouncedLocalSkinHash;
                SendLocalProfileAnnounce(targetId: IsHost ? (byte)255 : (byte)0, isSnapshot: false, forceSendCustomSkin: skinChanged);
            }
        }

        internal void ApplyCachedAppearanceToPuppet(byte peerId, RemotePlayerPuppet puppet)
        {
            if (puppet == null) return;
            if (m_peerCustomSkinPngs.TryGetValue(peerId, out var skin) && skin.PngBytes != null && skin.SkinHash != 0)
            {
                puppet.SetCustomSkinPng(skin.SkinHash, skin.PngBytes);
            }
            if (m_peerAppearances.TryGetValue(peerId, out RemotePlayerAppearance app) && app != null)
            {
                puppet.SetAppearance(app);
            }
        }

        private void SendLocalProfileAnnounce(byte targetId, bool isSnapshot, bool forceSendCustomSkin = true)
        {
            if (!IsRoomActive) return;
            EnsureLocalProfileLoaded();

            CaptureLocalAppearance(out RemotePlayerAppearance app, out byte[] customPng);
            byte[] payload = SerializeProfileAppearanceV2(LocalNickname, app);
            m_peerAppearances[LocalPlayerId] = app;
            if (app.IsCustomSkin && customPng != null)
            {
                m_peerCustomSkinPngs[LocalPlayerId] = (app.SkinHash, customPng);
            }

            SocialFlags flags = SocialFlags.HasAppearanceV2;
            if (isSnapshot) flags |= SocialFlags.IsSnapshot;

            RoomSocialFFI pkt = new()
            {
                Action = (byte)SocialAction.ProfileAnnounce,
                SenderId = LocalPlayerId,
                TargetId = targetId,
                Flags = (byte)flags,
                ParamI32 = 0,
                ChunkIndex = 0,
                TotalChunks = 1
            };
            pkt.SetUid(LocalPlayerUid);
            pkt.SetPayloadBytes(payload, 0, payload.Length);
            if (EmitRoomSocial(in pkt))
            {
                m_localProfileAnnounced = true;
                if (app.IsCustomSkin && customPng != null && (forceSendCustomSkin || isSnapshot || app.SkinHash != m_lastAnnouncedLocalSkinHash))
                {
                    QueueCustomSkinPngChunks(LocalPlayerId, targetId, LocalPlayerUid, app.SkinHash, customPng, isSnapshot);
                    m_lastAnnouncedLocalSkinHash = app.SkinHash;
                }
            }
        }

        internal void OnHostSocialPeerJoined(byte peerId)
        {
            if (!IsHost || !IsRoomActive) return;

            // 1. Send Host's own full appearance + custom skin snapshot to the newly joined Client.
            SendLocalProfileAnnounce(targetId: peerId, isSnapshot: true, forceSendCustomSkin: true);

            // 2. Send all currently connected other Clients' nicknames, appearances & custom skins to the newly joined Client.
            foreach (KeyValuePair<byte, string> kv in m_peerNicknames)
            {
                if (kv.Key == 0 || kv.Key == peerId) continue;
                ulong uid = m_peerUids.TryGetValue(kv.Key, out ulong knownUid) ? knownUid : 0UL;

                if (m_peerAppearances.TryGetValue(kv.Key, out RemotePlayerAppearance peerApp) && peerApp != null)
                {
                    byte[] payload = SerializeProfileAppearanceV2(kv.Value, peerApp);
                    RoomSocialFFI rosterPkt = new()
                    {
                        Action = (byte)SocialAction.ProfileAnnounce,
                        SenderId = kv.Key,
                        TargetId = peerId,
                        Flags = (byte)(SocialFlags.IsSnapshot | SocialFlags.HasAppearanceV2),
                        ParamI32 = 0,
                        ChunkIndex = 0,
                        TotalChunks = 1
                    };
                    rosterPkt.SetUid(uid);
                    rosterPkt.SetPayloadBytes(payload, 0, payload.Length);
                    EmitRoomSocial(in rosterPkt);

                    if (peerApp.IsCustomSkin
                        && m_peerCustomSkinPngs.TryGetValue(kv.Key, out var peerSkin)
                        && peerSkin.PngBytes != null
                        && peerSkin.SkinHash == peerApp.SkinHash)
                    {
                        QueueCustomSkinPngChunks(kv.Key, peerId, uid, peerSkin.SkinHash, peerSkin.PngBytes, isSnapshot: true);
                    }
                }
                else
                {
                    RoomSocialFFI rosterPkt = new()
                    {
                        Action = (byte)SocialAction.ProfileAnnounce,
                        SenderId = kv.Key,
                        TargetId = peerId,
                        Flags = (byte)SocialFlags.IsSnapshot,
                        ParamI32 = 0,
                        ChunkIndex = 0,
                        TotalChunks = 1
                    };
                    rosterPkt.SetUid(uid);
                    rosterPkt.SetPayloadUtf8(kv.Value, 32);
                    EmitRoomSocial(in rosterPkt);
                }
            }

            // 3. Replicate live TimeOfDayMode to the newly joined Client.
            WorldSettings ws = m_subsystemGameInfo?.WorldSettings;
            if (ws != null)
            {
                SendTimeOfDayModeToPeer(peerId, ws.TimeOfDayMode);
            }
        }

        internal void OnHostSocialPeerLeft(byte peerId)
        {
            if (!IsHost) return;
            string name = GetPlayerDisplayName(peerId);
            bool wasKnown = m_peerNicknames.Remove(peerId);
            m_peerUids.Remove(peerId);
            m_peerAppearances.Remove(peerId);
            m_peerCustomSkinPngs.Remove(peerId);
            m_hostChatLastTime.Remove(peerId);

            if (wasKnown && !IsPeerRecentlyKicked(peerId))
            {
                BroadcastSystemChat($"{name} salio de la sala.", Color.Orange);
            }
            FlushHostPersistedPlayers(force: true);
        }

        // =========================================================================================
        // HOST PERSISTENCE (sc2_players.json) & COMPACT BINARY CHUNKING
        // =========================================================================================

        private string GetHostPlayersJsonPath()
        {
            return string.IsNullOrEmpty(m_hostWorldSystemPath)
                ? string.Empty
                : Path.Combine(m_hostWorldSystemPath, "sc2_players.json");
        }

        private void LoadHostPersistedPlayers()
        {
            m_persistedPlayers.Clear();
            string path = GetHostPlayersJsonPath();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                PersistedPlayersFile file = JsonSerializer.Deserialize<PersistedPlayersFile>(json, s_socialJsonOptions);
                if (file?.Players == null) return;

                foreach (KeyValuePair<string, PersistedPlayerRecord> kv in file.Players)
                {
                    if (kv.Value == null) continue;
                    ulong uid = kv.Value.PlayerUid;
                    if (uid == 0 && ulong.TryParse(kv.Key, out ulong parsed)) uid = parsed;
                    if (uid == 0) continue;
                    kv.Value.PlayerUid = uid;
                    kv.Value.Slots ??= new List<PersistedSlotEntry>();
                    kv.Value.Clothing ??= new Dictionary<string, int[]>();
                    m_persistedPlayers[uid] = kv.Value;
                }
                Log.Information($"[SC2-NetCore] Loaded {m_persistedPlayers.Count} persisted player profile(s) from '{path}'.");
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] Notice loading sc2_players.json: {ex.Message}");
            }
        }

        internal void FlushHostPersistedPlayers(bool force)
        {
            if (!IsHost && IsRoomActive) return;
            if (!m_persistedPlayersDirty && !force) return;
            if (!m_persistedPlayersDirty && m_persistedPlayers.Count == 0) return;

            string path = GetHostPlayersJsonPath();
            if (string.IsNullOrEmpty(path)) return;

            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                PersistedPlayersFile file = new()
                {
                    Version = 1,
                    Players = new Dictionary<string, PersistedPlayerRecord>(m_persistedPlayers.Count)
                };
                foreach (KeyValuePair<ulong, PersistedPlayerRecord> kv in m_persistedPlayers)
                {
                    file.Players[kv.Key.ToString()] = kv.Value;
                }

                string json = JsonSerializer.Serialize(file, s_socialJsonOptions);
                AtomicWriteUtf8File(path, json);
                m_persistedPlayersDirty = false;
                m_persistedPlayersFlushTimer = 0f;
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] Failed to flush sc2_players.json: {ex.Message}");
            }
        }

        private static byte[] SerializePlayerStateBinary(PersistedPlayerRecord rec, bool isDeadEmptyDrop = false)
        {
            using MemoryStream ms = new(256);
            using BinaryWriter bw = new(ms, Encoding.UTF8, leaveOpen: true);

            bw.Write(PlayerStateWireVersion);
            byte stateFlags = 0;
            if (rec.HasSavedPosition && !isDeadEmptyDrop) stateFlags |= 0x01;
            if (isDeadEmptyDrop) stateFlags |= 0x02;
            bw.Write(stateFlags);

            bw.Write(rec.PosX);
            bw.Write(rec.PosY);
            bw.Write(rec.PosZ);
            bw.Write(rec.Yaw);

            bw.Write(rec.Health);
            bw.Write(rec.Food);
            bw.Write(rec.Stamina);
            bw.Write(rec.Sleep);
            bw.Write(rec.Temperature);
            bw.Write(rec.Wetness);

            bw.Write((byte)Math.Clamp(rec.ActiveSlotIndex, 0, 255));

            int slotCount = isDeadEmptyDrop || rec.Slots == null ? 0 : Math.Min(rec.Slots.Count, 64);
            bw.Write((byte)slotCount);
            for (int i = 0; i < slotCount; i++)
            {
                PersistedSlotEntry s = rec.Slots[i];
                bw.Write((byte)Math.Clamp(s.SlotIndex, 0, 255));
                bw.Write(s.Value);
                bw.Write(s.Count);
            }

            List<(byte StableId, int[] Items)> clothingGroups = new();
            if (!isDeadEmptyDrop && rec.Clothing != null)
            {
                foreach (KeyValuePair<string, int[]> kv in rec.Clothing)
                {
                    if (kv.Value == null || kv.Value.Length == 0) continue;
                    if (ClothingSlot.ClothingSlots != null && ClothingSlot.ClothingSlots.TryGetValue(kv.Key, out ClothingSlot slot))
                    {
                        clothingGroups.Add(((byte)Math.Clamp(slot.StableId, 0, 255), kv.Value));
                    }
                    else if (int.TryParse(kv.Key, out int numericId))
                    {
                        clothingGroups.Add(((byte)Math.Clamp(numericId, 0, 255), kv.Value));
                    }
                }
            }

            int groupCount = Math.Min(clothingGroups.Count, 8);
            bw.Write((byte)groupCount);
            for (int i = 0; i < groupCount; i++)
            {
                bw.Write(clothingGroups[i].StableId);
                int[] items = clothingGroups[i].Items;
                int itemCount = Math.Min(items.Length, 16);
                bw.Write((byte)itemCount);
                for (int j = 0; j < itemCount; j++)
                {
                    bw.Write(items[j]);
                }
            }

            bw.Flush();
            return ms.ToArray();
        }

        private static PersistedPlayerRecord DeserializePlayerStateBinary(byte[] data, ulong uid, string nickname)
        {
            if (data == null || data.Length < 44) return null;
            try
            {
                using MemoryStream ms = new(data);
                using BinaryReader br = new(ms, Encoding.UTF8, leaveOpen: true);

                byte version = br.ReadByte();
                if (version != PlayerStateWireVersion) return null;
                byte stateFlags = br.ReadByte();
                bool hasPos = (stateFlags & 0x01) != 0;
                bool isDeadEmptyDrop = (stateFlags & 0x02) != 0;

                float px = br.ReadSingle();
                float py = br.ReadSingle();
                float pz = br.ReadSingle();
                float yaw = br.ReadSingle();

                float health = br.ReadSingle();
                float food = br.ReadSingle();
                float stamina = br.ReadSingle();
                float sleep = br.ReadSingle();
                float temp = br.ReadSingle();
                float wetness = br.ReadSingle();

                int activeSlot = br.ReadByte();
                int slotCount = br.ReadByte();
                if (slotCount > 64) return null;

                int maxBlocks = BlocksManager.Blocks != null ? BlocksManager.Blocks.Length : 1024;
                List<PersistedSlotEntry> slots = new(slotCount);
                for (int i = 0; i < slotCount; i++)
                {
                    if (ms.Position + 9 > ms.Length) return null;
                    int idx = br.ReadByte();
                    int val = br.ReadInt32();
                    int cnt = br.ReadInt32();
                    if (isDeadEmptyDrop) continue;
                    int contents = Terrain.ExtractContents(val);
                    if (idx >= 0 && idx < 64 && contents > 0 && contents < maxBlocks && cnt > 0 && cnt <= 4096)
                    {
                        slots.Add(new PersistedSlotEntry { SlotIndex = idx, Value = val, Count = cnt });
                    }
                }

                Dictionary<string, int[]> clothing = new();
                if (ms.Position < ms.Length)
                {
                    int groupCount = br.ReadByte();
                    if (groupCount > 8) return null;
                    for (int g = 0; g < groupCount; g++)
                    {
                        if (ms.Position + 2 > ms.Length) return null;
                        int stableId = br.ReadByte();
                        int itemCount = br.ReadByte();
                        if (itemCount > 16 || ms.Position + itemCount * 4 > ms.Length) return null;

                        List<int> validItems = new(itemCount);
                        for (int j = 0; j < itemCount; j++)
                        {
                            int val = br.ReadInt32();
                            if (isDeadEmptyDrop) continue;
                            int contents = Terrain.ExtractContents(val);
                            if (contents > 0 && contents < maxBlocks)
                            {
                                validItems.Add(val);
                            }
                        }

                        if (!isDeadEmptyDrop && validItems.Count > 0)
                        {
                            string slotKey = stableId.ToString();
                            if (ClothingSlot.ClothingSlotsByInt != null && ClothingSlot.ClothingSlotsByInt.TryGetValue(stableId, out ClothingSlot cs) && !string.IsNullOrEmpty(cs.Name))
                            {
                                slotKey = cs.Name;
                            }
                            clothing[slotKey] = validItems.ToArray();
                        }
                    }
                }

                bool validPos = hasPos
                    && !isDeadEmptyDrop
                    && float.IsFinite(px) && float.IsFinite(py) && float.IsFinite(pz) && float.IsFinite(yaw)
                    && py >= 2f && py <= 252f
                    && MathF.Abs(px) < 100000f && MathF.Abs(pz) < 100000f;

                return new PersistedPlayerRecord
                {
                    PlayerUid = uid,
                    Nickname = SanitizeNickname(nickname, fallback: $"Jugador_{(uid % 10000UL):D4}"),
                    LastSeenUtc = DateTime.UtcNow.ToString("O"),
                    HasSavedPosition = validPos,
                    PosX = validPos ? px : 0f,
                    PosY = validPos ? py : 65f,
                    PosZ = validPos ? pz : 0f,
                    Yaw = float.IsFinite(yaw) ? yaw : 0f,
                    Health = isDeadEmptyDrop ? 1f : (float.IsFinite(health) ? Math.Clamp(health, 0.1f, 1f) : 1f),
                    Food = isDeadEmptyDrop ? 1f : (float.IsFinite(food) ? Math.Clamp(food, 0f, 1f) : 1f),
                    Stamina = isDeadEmptyDrop ? 1f : (float.IsFinite(stamina) ? Math.Clamp(stamina, 0f, 1f) : 1f),
                    Sleep = isDeadEmptyDrop ? 1f : (float.IsFinite(sleep) ? Math.Clamp(sleep, 0f, 1f) : 1f),
                    Temperature = isDeadEmptyDrop ? 12f : (float.IsFinite(temp) ? Math.Clamp(temp, 0f, 24f) : 12f),
                    Wetness = isDeadEmptyDrop ? 0f : (float.IsFinite(wetness) ? Math.Clamp(wetness, 0f, 1f) : 0f),
                    ActiveSlotIndex = Math.Clamp(activeSlot, 0, 15),
                    Slots = slots,
                    Clothing = clothing
                };
            }
            catch
            {
                return null;
            }
        }

        private void SendPlayerStateChunks(byte targetId, ulong uid, PersistedPlayerRecord rec, bool isSnapshot, bool isDeadEmptyDrop = false)
        {
            if (!IsRoomActive || rec == null) return;
            byte[] wire = SerializePlayerStateBinary(rec, isDeadEmptyDrop);
            if (wire.Length == 0) return;

            int totalChunks = (wire.Length + RoomSocialFFI.MaxPayloadBytes - 1) / RoomSocialFFI.MaxPayloadBytes;
            if (totalChunks < 1 || totalChunks > SocialMaxChunks)
            {
                Log.Warning($"[SC2-NetCore] PlayerState payload too large ({wire.Length}B, {totalChunks} chunks); skipped.");
                return;
            }

            int transferId = ++m_nextSocialTransferId;
            SocialFlags flags = SocialFlags.None;
            if (isSnapshot) flags |= SocialFlags.IsSnapshot;
            if (rec.HasSavedPosition && !isDeadEmptyDrop) flags |= SocialFlags.HasSavedPosition;

            for (int idx = 0; idx < totalChunks; idx++)
            {
                int offset = idx * RoomSocialFFI.MaxPayloadBytes;
                int count = Math.Min(RoomSocialFFI.MaxPayloadBytes, wire.Length - offset);
                RoomSocialFFI pkt = new()
                {
                    Action = (byte)SocialAction.PlayerStateChunk,
                    SenderId = LocalPlayerId,
                    TargetId = targetId,
                    Flags = (byte)flags,
                    ParamI32 = transferId,
                    ChunkIndex = (byte)idx,
                    TotalChunks = (byte)totalChunks
                };
                pkt.SetUid(uid);
                pkt.SetPayloadBytes(wire, offset, count);
                EmitRoomSocial(in pkt);
            }
        }

        private PersistedPlayerRecord CaptureLocalPlayerStateRecord(ComponentPlayer lp, bool isDeadEmptyDrop = false)
        {
            if (lp?.Entity == null) return null;

            PersistedPlayerRecord rec = new()
            {
                PlayerUid = LocalPlayerUid,
                Nickname = LocalNickname,
                LastSeenUtc = DateTime.UtcNow.ToString("O"),
                HasSavedPosition = false
            };

            if (!isDeadEmptyDrop && lp.ComponentBody != null)
            {
                Vector3 pos = lp.ComponentBody.Position;
                if (float.IsFinite(pos.X) && float.IsFinite(pos.Y) && float.IsFinite(pos.Z) && pos.Y >= 2f && pos.Y <= 252f)
                {
                    rec.HasSavedPosition = true;
                    rec.PosX = pos.X;
                    rec.PosY = pos.Y;
                    rec.PosZ = pos.Z;
                    rec.Yaw = lp.ComponentBody.Rotation.ToYawPitchRoll().X;
                }
            }

            if (isDeadEmptyDrop)
            {
                rec.Health = 1f;
                rec.Food = 1f;
                rec.Stamina = 1f;
                rec.Sleep = 1f;
                rec.Temperature = 12f;
                rec.Wetness = 0f;
                return rec;
            }

            if (lp.ComponentHealth != null)
            {
                rec.Health = Math.Clamp(lp.ComponentHealth.Health, 0.1f, 1f);
            }
            if (lp.ComponentVitalStats != null)
            {
                rec.Food = Math.Clamp(lp.ComponentVitalStats.Food, 0f, 1f);
                rec.Stamina = Math.Clamp(lp.ComponentVitalStats.Stamina, 0f, 1f);
                rec.Sleep = Math.Clamp(lp.ComponentVitalStats.Sleep, 0f, 1f);
                rec.Temperature = Math.Clamp(lp.ComponentVitalStats.Temperature, 0f, 24f);
                rec.Wetness = Math.Clamp(lp.ComponentVitalStats.Wetness, 0f, 1f);
            }

            // Strictly capture survival ComponentInventory (never ComponentCreativeInventory)
            ComponentInventory inv = lp.Entity.FindComponent<ComponentInventory>();
            if (inv != null)
            {
                rec.ActiveSlotIndex = inv.ActiveSlotIndex;
                int slotsCount = Math.Min(inv.SlotsCount, 64);
                for (int i = 0; i < slotsCount; i++)
                {
                    int val = inv.GetSlotValue(i);
                    int cnt = inv.GetSlotCount(i);
                    if (val != 0 && cnt > 0)
                    {
                        rec.Slots.Add(new PersistedSlotEntry
                        {
                            SlotIndex = i,
                            Value = val,
                            Count = cnt
                        });
                    }
                }
            }

            ComponentClothing clothing = lp.ComponentClothing ?? lp.Entity.FindComponent<ComponentClothing>();
            if (clothing != null && ClothingSlot.ClothingSlots != null)
            {
                foreach (KeyValuePair<string, ClothingSlot> kv in ClothingSlot.ClothingSlots)
                {
                    try
                    {
                        ReadOnlyList<int> items = clothing.GetClothes(kv.Value);
                        if (items.Count > 0)
                        {
                            int[] arr = new int[items.Count];
                            for (int j = 0; j < items.Count; j++) arr[j] = items[j];
                            rec.Clothing[kv.Key] = arr;
                        }
                    }
                    catch { }
                }
            }

            return rec;
        }

        private static ulong ComputeLocalInventoryClothingHash(ComponentPlayer lp)
        {
            ulong h = 14695981039346656037UL;
            if (lp?.Entity == null) return h;

            ComponentInventory inv = lp.Entity.FindComponent<ComponentInventory>();
            if (inv != null)
            {
                h = (h ^ (ulong)inv.ActiveSlotIndex) * 1099511628211UL;
                int count = Math.Min(inv.SlotsCount, 64);
                for (int i = 0; i < count; i++)
                {
                    int val = inv.GetSlotValue(i);
                    int cnt = inv.GetSlotCount(i);
                    if (val != 0 && cnt > 0)
                    {
                        h = (h ^ (ulong)(uint)i) * 1099511628211UL;
                        h = (h ^ (ulong)(uint)val) * 1099511628211UL;
                        h = (h ^ (ulong)(uint)cnt) * 1099511628211UL;
                    }
                }
            }

            ComponentClothing clothing = lp.ComponentClothing ?? lp.Entity.FindComponent<ComponentClothing>();
            if (clothing != null && ClothingSlot.ClothingSlots != null)
            {
                foreach (ClothingSlot slot in ClothingSlot.ClothingSlots.Values)
                {
                    try
                    {
                        h = (h ^ (ulong)(uint)slot.StableId) * 1099511628211UL;
                        ReadOnlyList<int> items = clothing.GetClothes(slot);
                        for (int j = 0; j < items.Count; j++)
                        {
                            h = (h ^ (ulong)(uint)items[j]) * 1099511628211UL;
                        }
                    }
                    catch { }
                }
            }
            return h;
        }

        internal void NotifyClientLocalPlayerDiedForPersistence(ComponentPlayer lp)
        {
            if (!IsRoomActive || IsHost || m_clientDisconnectTriggered) return;
            PersistedPlayerRecord emptyRec = CaptureLocalPlayerStateRecord(lp, isDeadEmptyDrop: true);
            if (emptyRec != null)
            {
                SendPlayerStateChunks(targetId: 0, uid: LocalPlayerUid, emptyRec, isSnapshot: false, isDeadEmptyDrop: true);
                m_hasClientStateHash = false;
                m_clientStateDebounceTimer = -1f;
                Log.Information("[SC2-NetCore] Client died: sent immediate empty inventory/clothing snapshot to Host to prevent drop duplication.");
            }
        }

        internal void FlushClientStateBeforeVoluntaryDisconnect()
        {
            if (!IsRoomActive || IsHost || m_clientDisconnectTriggered) return;
            ComponentPlayer lp = GetLocalPlayerForEvents();
            if (lp?.ComponentHealth == null || lp.ComponentHealth.Health <= 0f) return;
            if (!s_isGameplayActive) return;

            PersistedPlayerRecord rec = CaptureLocalPlayerStateRecord(lp, isDeadEmptyDrop: false);
            if (rec != null)
            {
                SendPlayerStateChunks(targetId: 0, uid: LocalPlayerUid, rec, isSnapshot: false, isDeadEmptyDrop: false);
                Thread.Sleep(60);
            }
        }

        private bool TryApplyPendingClientStateRestore(ComponentPlayer lp)
        {
            if (m_pendingClientStateRestore == null || lp?.Entity == null || lp.ComponentBody == null) return false;
            if (lp.Entity.FindComponent<ComponentIntro>() != null) return false;

            PersistedPlayerRecord rec = m_pendingClientStateRestore;
            m_pendingClientStateRestore = null;
            m_clientStateRestoreApplied = true;
            m_clientWaitingInitialRestore = false;

            // 1. Restore survival ComponentInventory without disturbing ComponentCreativeInventory
            ComponentInventory inv = lp.Entity.FindComponent<ComponentInventory>();
            if (inv != null)
            {
                int slotsCount = inv.SlotsCount;
                for (int i = 0; i < slotsCount; i++)
                {
                    int cur = inv.GetSlotCount(i);
                    if (cur > 0) inv.RemoveSlotItems(i, cur);
                }

                if (rec.Slots != null)
                {
                    int maxBlocks = BlocksManager.Blocks != null ? BlocksManager.Blocks.Length : 1024;
                    foreach (PersistedSlotEntry s in rec.Slots)
                    {
                        int contents = Terrain.ExtractContents(s.Value);
                        if (s.SlotIndex >= 0 && s.SlotIndex < slotsCount && contents > 0 && contents < maxBlocks && s.Count > 0)
                        {
                            try
                            {
                                int cap = inv.GetSlotCapacity(s.SlotIndex, s.Value);
                                int toAdd = cap > 0 ? Math.Min(s.Count, cap) : s.Count;
                                if (toAdd > 0)
                                {
                                    inv.AddSlotItems(s.SlotIndex, s.Value, toAdd);
                                }
                            }
                            catch { }
                        }
                    }
                }
                inv.ActiveSlotIndex = Math.Clamp(rec.ActiveSlotIndex, 0, Math.Max(0, slotsCount - 1));
            }

            // 2. Restore ComponentClothing across all registered ClothingSlots
            ComponentClothing clothing = lp.ComponentClothing ?? lp.Entity.FindComponent<ComponentClothing>();
            if (clothing != null && ClothingSlot.ClothingSlots != null)
            {
                int maxBlocks = BlocksManager.Blocks != null ? BlocksManager.Blocks.Length : 1024;
                foreach (KeyValuePair<string, ClothingSlot> kv in ClothingSlot.ClothingSlots)
                {
                    List<int> items = new();
                    if (rec.Clothing != null && rec.Clothing.TryGetValue(kv.Key, out int[] saved) && saved != null)
                    {
                        for (int j = 0; j < saved.Length; j++)
                        {
                            int contents = Terrain.ExtractContents(saved[j]);
                            if (contents > 0 && contents < maxBlocks)
                            {
                                items.Add(saved[j]);
                            }
                        }
                    }
                    try
                    {
                        clothing.SetClothes(kv.Value, items);
                    }
                    catch { }
                }
            }

            // 3. Restore vitals (only meaningful in Survival; keep Creative invulnerable/full)
            bool isCreative = m_subsystemGameInfo?.WorldSettings?.GameMode == GameMode.Creative;
            if (!isCreative)
            {
                if (lp.ComponentHealth != null)
                {
                    float hp = Math.Clamp(rec.Health, 0.1f, 1f);
                    lp.ComponentHealth.Health = hp;
                    lp.ComponentHealth.m_lastHealth = hp;
                    lp.ComponentHealth.m_redScreenFactor = 0f;
                }
                if (lp.ComponentVitalStats != null)
                {
                    lp.ComponentVitalStats.Food = Math.Clamp(rec.Food, 0f, 1f);
                    lp.ComponentVitalStats.m_lastFood = lp.ComponentVitalStats.Food;
                    lp.ComponentVitalStats.Stamina = Math.Clamp(rec.Stamina, 0f, 1f);
                    lp.ComponentVitalStats.m_lastStamina = lp.ComponentVitalStats.Stamina;
                    lp.ComponentVitalStats.Sleep = Math.Clamp(rec.Sleep, 0f, 1f);
                    lp.ComponentVitalStats.m_lastSleep = lp.ComponentVitalStats.Sleep;
                    lp.ComponentVitalStats.Temperature = Math.Clamp(rec.Temperature, 0f, 24f);
                    lp.ComponentVitalStats.m_lastTemperature = lp.ComponentVitalStats.Temperature;
                    lp.ComponentVitalStats.Wetness = Math.Clamp(rec.Wetness, 0f, 1f);
                    lp.ComponentVitalStats.m_lastWetness = lp.ComponentVitalStats.Wetness;
                }
            }

            // 4. Restore saved position & yaw (suppressing default Host-anchor overwrite; F7 stays available)
            if (rec.HasSavedPosition && float.IsFinite(rec.PosX) && float.IsFinite(rec.PosY) && float.IsFinite(rec.PosZ) && rec.PosY >= 2f && rec.PosY <= 252f)
            {
                lp.ComponentBody.Position = new Vector3(rec.PosX, rec.PosY, rec.PosZ);
                lp.ComponentBody.Velocity = Vector3.Zero;
                lp.ComponentBody.Rotation = Quaternion.CreateFromYawPitchRoll(rec.Yaw, 0f, 0f);
                m_clientSpawnApplied = true;
                m_clientSpawnAnchorPosition = null;
                PendingSpawnHostPosition = null;
            }

            EnsureClientGathererControl();
            m_lastClientStateHash = ComputeLocalInventoryClothingHash(lp);
            m_hasClientStateHash = true;
            m_clientStateDebounceTimer = -1f;

            AddChatEntry("Sistema", "Perfil restaurado (inventario, ropa y posicion).", isSystem: true, Color.LightGreen);
            Log.Information($"[SC2-NetCore] Restored persisted Client profile: slots={rec.Slots?.Count ?? 0}, clothing={rec.Clothing?.Count ?? 0}, savedPos={rec.HasSavedPosition} ({rec.PosX:F1},{rec.PosY:F1},{rec.PosZ:F1})");
            return true;
        }

        // =========================================================================================
        // PER-FRAME SOCIAL, CHAT, PERSISTENCE & UX TICK
        // =========================================================================================

        private bool EmitRoomSocial(in RoomSocialFFI pkt)
        {
            if (!IsRoomActive) return false;
            if (NativeBridge.PushRoomSocial(in pkt))
            {
                m_social0fTx++;
                return true;
            }
            m_social0fRejected++;
            return false;
        }

        private void TickRoomSocial(float dt)
        {
            TickChatHotkey();

            if (!IsRoomActive) return;

            // Announce local profile once connected / assigned id is known.
            if (!m_localProfileAnnounced)
            {
                m_profileAnnounceRetryTimer += dt;
                if (m_profileAnnounceRetryTimer >= 0.5f)
                {
                    m_profileAnnounceRetryTimer = 0f;
                    SendLocalProfileAnnounce(targetId: IsHost ? (byte)255 : (byte)0, isSnapshot: false);
                }
            }

            DrainIncomingRoomSocial();
            DrainOutgoingSkinChunkQueue();
            TickLocalAppearanceWatch(dt);
            EvictStaleChunkAssemblies();

            if (IsHost)
            {
                if (m_persistedPlayersDirty)
                {
                    m_persistedPlayersFlushTimer += dt;
                    if (m_persistedPlayersFlushTimer >= HostPlayersJsonFlushIntervalSeconds)
                    {
                        FlushHostPersistedPlayers(force: false);
                    }
                }
            }
            else
            {
                TickClientPersistenceSync(dt);
            }
        }

        private void TickChatHotkey()
        {
            if (!Window.IsActive)
            {
                m_wasEnterKeyDown = false;
                return;
            }

            bool isDown = Keyboard.IsKeyDown(Key.Enter);
            if (IsChatInputOpen)
            {
                // Keep Enter latched and refresh anti-bounce window while the chat dialog is open.
                m_wasEnterKeyDown = true;
                m_chatReopenBlockedUntilRealTime = Time.RealTime + ChatReopenCooldownSeconds;
                return;
            }

            bool pressed = isDown && !m_wasEnterKeyDown;
            m_wasEnterKeyDown = isDown;

            if (!pressed || !IsRoomActive) return;
            if (Time.RealTime < m_chatReopenBlockedUntilRealTime) return;

            ComponentPlayer lp = GetLocalPlayerForEvents();
            if (lp == null) return;
            if (DialogsManager.Dialogs.Count > 0) return;
            if (DialogsManager.HasDialogs(null) || DialogsManager.HasDialogs(lp.GuiWidget)) return;
            if (lp.ComponentGui?.ModalPanelWidget != null) return;
            if (TextBoxWidget.FocusedTextBox != null) return;

            OpenChatInputDialog();
        }

        private void TickClientPersistenceSync(float dt)
        {
            if (m_clientDisconnectTriggered) return;

            ComponentPlayer lp = GetLocalPlayerForEvents();
            if (lp == null) return;

            // Apply pending Host-restored profile as soon as player entity is ready.
            if (m_pendingClientStateRestore != null)
            {
                TryApplyPendingClientStateRestore(lp);
            }

            // Wait briefly for initial Host restore snapshot before overwriting Host save with fresh spawn state.
            if (m_clientWaitingInitialRestore)
            {
                m_clientRestoreGraceTimer -= dt;
                if (m_clientRestoreGraceTimer <= 0f)
                {
                    m_clientWaitingInitialRestore = false;
                }
                else
                {
                    return;
                }
            }

            if (!s_isGameplayActive || lp.ComponentHealth == null || lp.ComponentHealth.Health <= 0f)
            {
                return;
            }

            ulong currentHash = ComputeLocalInventoryClothingHash(lp);
            if (!m_hasClientStateHash)
            {
                m_lastClientStateHash = currentHash;
                m_hasClientStateHash = true;
            }
            else if (currentHash != m_lastClientStateHash)
            {
                m_lastClientStateHash = currentHash;
                m_clientStateDebounceTimer = ClientInventorySaveDebounceSeconds;
            }

            bool shouldSend = false;
            if (m_clientStateDebounceTimer > 0f)
            {
                m_clientStateDebounceTimer -= dt;
                if (m_clientStateDebounceTimer <= 0f)
                {
                    m_clientStateDebounceTimer = -1f;
                    shouldSend = true;
                }
            }

            m_clientPeriodicStateSaveTimer += dt;
            if (m_clientPeriodicStateSaveTimer >= ClientPeriodicStateSaveIntervalSeconds)
            {
                m_clientPeriodicStateSaveTimer = 0f;
                shouldSend = true;
            }

            if (shouldSend)
            {
                m_clientPeriodicStateSaveTimer = 0f;
                PersistedPlayerRecord rec = CaptureLocalPlayerStateRecord(lp, isDeadEmptyDrop: false);
                if (rec != null)
                {
                    SendPlayerStateChunks(targetId: 0, uid: LocalPlayerUid, rec, isSnapshot: false, isDeadEmptyDrop: false);
                }
            }
        }

        private void DrainIncomingRoomSocial()
        {
            int rounds = 0;
            int polled;
            do
            {
                polled = NativeBridge.PollRoomSocial(m_socialPollBuffer);
                for (int i = 0; i < polled; i++)
                {
                    ref readonly RoomSocialFFI ev = ref m_socialPollBuffer[i];
                    m_social0fRx++;
                    try
                    {
                        switch ((SocialAction)ev.Action)
                        {
                            case SocialAction.ChatMessage:
                                HandleIncomingChatMessage(in ev);
                                break;
                            case SocialAction.ProfileAnnounce:
                                HandleIncomingProfileAnnounce(in ev);
                                break;
                            case SocialAction.KickPlayer:
                                if (!IsHost) HandleClientKicked(in ev);
                                break;
                            case SocialAction.RoomClosing:
                                if (!IsHost) HandleClientRoomClosing(in ev);
                                break;
                            case SocialAction.TimeOfDayModeSync:
                                if (!IsHost) HandleClientTimeOfDayModeSync(in ev);
                                break;
                            case SocialAction.PlayerStateChunk:
                                HandleIncomingPlayerStateChunk(in ev);
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[SC2-NetCore] Social 0x0F (action={ev.Action}, sender={ev.SenderId}) failed: {ex.Message}");
                    }
                }
                rounds++;
            }
            while (polled == m_socialPollBuffer.Length && rounds < SocialPollMaxRounds);
        }

        private void HandleIncomingChatMessage(in RoomSocialFFI ev)
        {
            bool isSystem = (ev.Flags & (byte)SocialFlags.IsSystemMessage) != 0;
            string text = SanitizeChatText(ev.GetPayloadUtf8());
            if (string.IsNullOrEmpty(text)) return;

            if (IsHost)
            {
                // Client -> Host chat message: rate-limit (>= 0.5s), sanitize, display locally, and broadcast to room.
                if (ev.SenderId == 0 || ev.SenderId > 7) return;
                double now = Time.RealTime;
                if (m_hostChatLastTime.TryGetValue(ev.SenderId, out double last) && (now - last) < HostChatMinIntervalSeconds)
                {
                    return;
                }
                m_hostChatLastTime[ev.SenderId] = now;

                string authorName = GetPlayerDisplayName(ev.SenderId);
                AddChatEntry(authorName, text, isSystem: false, Color.White);

                RoomSocialFFI fwd = new()
                {
                    Action = (byte)SocialAction.ChatMessage,
                    SenderId = ev.SenderId,
                    TargetId = 255,
                    Flags = (byte)SocialFlags.None,
                    ParamI32 = 0,
                    UidLo = ev.UidLo,
                    UidHi = ev.UidHi,
                    ChunkIndex = 0,
                    TotalChunks = 1
                };
                fwd.SetPayloadUtf8(text, 120);
                EmitRoomSocial(in fwd);
            }
            else
            {
                if (isSystem)
                {
                    AddChatEntry("Sistema", text, isSystem: true, new Color(255, 220, 120, 255));
                }
                else
                {
                    // Skip our own non-system echo since SendLocalChatMessage already added it locally.
                    if (ev.SenderId == LocalPlayerId) return;
                    string authorName = GetPlayerDisplayName(ev.SenderId);
                    AddChatEntry(authorName, text, isSystem: false, Color.White);
                }
            }
        }

        private void HandleIncomingProfileAnnounce(in RoomSocialFFI ev)
        {
            if ((ev.Flags & (byte)SocialFlags.IsSkinChunk) != 0)
            {
                HandleIncomingSkinChunk(in ev);
                return;
            }

            ulong uid = ev.GetUid();
            string fallbackNick = ev.SenderId == 0 ? "Anfitrion" : $"Jugador #{ev.SenderId}";
            string nick;
            RemotePlayerAppearance parsedAppearance = null;
            bool hasV2 = (ev.Flags & (byte)SocialFlags.HasAppearanceV2) != 0;

            if (hasV2)
            {
                byte[] rawPayload = ev.GetPayloadBytes();
                if (TryDeserializeProfileAppearanceV2(rawPayload, out string v2Nick, out RemotePlayerAppearance v2App))
                {
                    nick = SanitizeNickname(v2Nick, fallback: fallbackNick);
                    parsedAppearance = v2App;
                }
                else
                {
                    nick = fallbackNick;
                }
            }
            else
            {
                nick = SanitizeNickname(ev.GetPayloadUtf8(), fallback: fallbackNick);
            }

            if (IsHost)
            {
                if (ev.SenderId == 0 || ev.SenderId > 7) return;
                bool isFirstAnnounce = !m_peerNicknames.ContainsKey(ev.SenderId);
                string prevNick = isFirstAnnounce ? null : m_peerNicknames[ev.SenderId];
                m_peerNicknames[ev.SenderId] = nick;
                if (uid != 0) m_peerUids[ev.SenderId] = uid;
                if (parsedAppearance != null)
                {
                    m_peerAppearances[ev.SenderId] = parsedAppearance;
                    if (m_puppets.TryGetValue(ev.SenderId, out RemotePlayerPuppet puppet))
                    {
                        ApplyCachedAppearanceToPuppet(ev.SenderId, puppet);
                    }
                }

                // Broadcast the peer's profile (including appearance V2 if present) to the entire room
                RoomSocialFFI bcast = new()
                {
                    Action = (byte)SocialAction.ProfileAnnounce,
                    SenderId = ev.SenderId,
                    TargetId = 255,
                    Flags = (byte)(parsedAppearance != null ? SocialFlags.HasAppearanceV2 : SocialFlags.None),
                    ParamI32 = 0,
                    ChunkIndex = 0,
                    TotalChunks = 1
                };
                bcast.SetUid(uid);
                if (parsedAppearance != null)
                {
                    byte[] v2Payload = SerializeProfileAppearanceV2(nick, parsedAppearance);
                    bcast.SetPayloadBytes(v2Payload, 0, v2Payload.Length);
                }
                else
                {
                    bcast.SetPayloadUtf8(nick, 32);
                }
                EmitRoomSocial(in bcast);

                if (isFirstAnnounce)
                {
                    BroadcastSystemChat($"{nick} se unio a la sala.", Color.LightGreen);

                    // Restore saved profile for this player_uid if one exists in sc2_players.json
                    if (uid != 0 && m_persistedPlayers.TryGetValue(uid, out PersistedPlayerRecord savedRec))
                    {
                        savedRec.Nickname = nick;
                        SendPlayerStateChunks(targetId: ev.SenderId, uid: uid, savedRec, isSnapshot: true, isDeadEmptyDrop: false);
                        Log.Information($"[SC2-NetCore] Sent saved profile snapshot for '{nick}' (UID=0x{uid:X16}, slots={savedRec.Slots?.Count ?? 0}) to peer {ev.SenderId}.");
                    }
                }
                else if (prevNick != nick)
                {
                    BroadcastSystemChat($"{prevNick} cambio su apodo a {nick}.", Color.Cyan);
                    if (uid != 0 && m_persistedPlayers.TryGetValue(uid, out PersistedPlayerRecord rec))
                    {
                        rec.Nickname = nick;
                        m_persistedPlayersDirty = true;
                    }
                }
            }
            else
            {
                if (ev.SenderId == LocalPlayerId) return;
                m_peerNicknames[ev.SenderId] = nick;
                if (uid != 0) m_peerUids[ev.SenderId] = uid;
                if (parsedAppearance != null)
                {
                    m_peerAppearances[ev.SenderId] = parsedAppearance;
                    if (m_puppets.TryGetValue(ev.SenderId, out RemotePlayerPuppet puppet))
                    {
                        ApplyCachedAppearanceToPuppet(ev.SenderId, puppet);
                    }
                }
            }
        }

        private void HandleIncomingSkinChunk(in RoomSocialFFI ev)
        {
            if (ev.TotalChunks < 1 || ev.TotalChunks > MaxCustomSkinChunks) return;
            if (ev.ChunkIndex >= ev.TotalChunks) return;
            if (ev.PayloadLen > RoomSocialFFI.MaxPayloadBytes) return;

            byte ownerId = ev.SenderId;
            if (ownerId > 7) return;
            if (IsHost && ownerId == 0) return;
            if (!IsHost && ownerId == LocalPlayerId) return;

            uint skinHash = (uint)ev.ParamI32;
            if (skinHash == 0) return;

            long key = ((long)ownerId << 32) | skinHash;
            if (!m_skinChunkAssemblies.TryGetValue(key, out ChunkAssemblyBuffer asm) || asm.TotalChunks != ev.TotalChunks)
            {
                asm = new ChunkAssemblyBuffer
                {
                    SenderId = ownerId,
                    TransferId = ev.ParamI32,
                    Uid = ev.GetUid(),
                    Flags = ev.Flags,
                    TotalChunks = ev.TotalChunks,
                    Chunks = new byte[ev.TotalChunks][],
                    ReceivedCount = 0,
                    CreatedRealTime = Time.RealTime
                };
                m_skinChunkAssemblies[key] = asm;
            }

            if (asm.Chunks[ev.ChunkIndex] == null)
            {
                asm.Chunks[ev.ChunkIndex] = ev.GetPayloadBytes();
                asm.ReceivedCount++;
            }

            if (asm.ReceivedCount < asm.TotalChunks) return;
            m_skinChunkAssemblies.Remove(key);

            int totalLen = 0;
            for (int i = 0; i < asm.TotalChunks; i++) totalLen += asm.Chunks[i]?.Length ?? 0;
            if (totalLen <= 0 || totalLen > MaxCustomSkinPngBytes) return;

            byte[] combined = new byte[totalLen];
            int cursor = 0;
            for (int i = 0; i < asm.TotalChunks; i++)
            {
                byte[] part = asm.Chunks[i];
                if (part != null && part.Length > 0)
                {
                    Buffer.BlockCopy(part, 0, combined, cursor, part.Length);
                    cursor += part.Length;
                }
            }

            if (ComputeFnv1a32(combined) != skinHash) return;

            m_peerCustomSkinPngs[ownerId] = (skinHash, combined);
            if (m_puppets.TryGetValue(ownerId, out RemotePlayerPuppet puppet))
            {
                puppet.SetCustomSkinPng(skinHash, combined);
            }

            Log.Information($"[SC2-NetCore] Received custom skin PNG for peer {ownerId} ({combined.Length}B, hash=0x{skinHash:X8}).");

            // Host forwards completed custom skin PNG to all other clients in the room.
            if (IsHost && ownerId >= 1 && ownerId <= 7)
            {
                QueueCustomSkinPngChunks(ownerId, targetId: 255, asm.Uid, skinHash, combined, isSnapshot: false);
            }
        }

        private void HandleIncomingPlayerStateChunk(in RoomSocialFFI ev)
        {
            if (ev.TotalChunks < 1 || ev.TotalChunks > SocialMaxChunks) return;
            if (ev.ChunkIndex >= ev.TotalChunks) return;
            if (ev.PayloadLen > RoomSocialFFI.MaxPayloadBytes) return;

            byte keySender = IsHost ? ev.SenderId : (byte)0;
            if (IsHost && (keySender == 0 || keySender > 7)) return;

            long key = ((long)keySender << 32) | (uint)ev.ParamI32;
            if (!m_chunkAssemblies.TryGetValue(key, out ChunkAssemblyBuffer asm) || asm.TotalChunks != ev.TotalChunks)
            {
                asm = new ChunkAssemblyBuffer
                {
                    SenderId = keySender,
                    TransferId = ev.ParamI32,
                    Uid = ev.GetUid(),
                    Flags = ev.Flags,
                    TotalChunks = ev.TotalChunks,
                    Chunks = new byte[ev.TotalChunks][],
                    ReceivedCount = 0,
                    CreatedRealTime = Time.RealTime
                };
                m_chunkAssemblies[key] = asm;
            }

            if (asm.Chunks[ev.ChunkIndex] == null)
            {
                asm.Chunks[ev.ChunkIndex] = ev.GetPayloadBytes();
                asm.ReceivedCount++;
            }

            if (asm.ReceivedCount < asm.TotalChunks) return;
            m_chunkAssemblies.Remove(key);

            int totalLen = 0;
            for (int i = 0; i < asm.TotalChunks; i++) totalLen += asm.Chunks[i]?.Length ?? 0;
            if (totalLen <= 0 || totalLen > SocialMaxChunks * RoomSocialFFI.MaxPayloadBytes) return;

            byte[] combined = new byte[totalLen];
            int cursor = 0;
            for (int i = 0; i < asm.TotalChunks; i++)
            {
                byte[] part = asm.Chunks[i];
                if (part != null && part.Length > 0)
                {
                    Buffer.BlockCopy(part, 0, combined, cursor, part.Length);
                    cursor += part.Length;
                }
            }

            if (IsHost)
            {
                ulong uid = asm.Uid;
                if (uid == 0 && m_peerUids.TryGetValue(keySender, out ulong knownUid)) uid = knownUid;
                if (uid == 0) return;

                string nick = GetPlayerDisplayName(keySender);
                PersistedPlayerRecord rec = DeserializePlayerStateBinary(combined, uid, nick);
                if (rec == null) return;

                m_persistedPlayers[uid] = rec;
                m_persistedPlayersDirty = true;
            }
            else
            {
                if (m_clientStateRestoreApplied) return;
                PersistedPlayerRecord rec = DeserializePlayerStateBinary(combined, LocalPlayerUid, LocalNickname);
                if (rec == null) return;

                m_pendingClientStateRestore = rec;
                ComponentPlayer lp = GetLocalPlayerForEvents();
                if (lp != null)
                {
                    TryApplyPendingClientStateRestore(lp);
                }
            }
        }

        private void EvictStaleChunkAssemblies()
        {
            double now = Time.RealTime;
            if (m_chunkAssemblies.Count > 0)
            {
                List<long> stale = null;
                foreach (KeyValuePair<long, ChunkAssemblyBuffer> kv in m_chunkAssemblies)
                {
                    if ((now - kv.Value.CreatedRealTime) > 15.0)
                    {
                        stale ??= new List<long>();
                        stale.Add(kv.Key);
                    }
                }
                if (stale != null)
                {
                    foreach (long k in stale) m_chunkAssemblies.Remove(k);
                }
            }

            if (m_skinChunkAssemblies.Count > 0)
            {
                List<long> staleSkins = null;
                foreach (KeyValuePair<long, ChunkAssemblyBuffer> kv in m_skinChunkAssemblies)
                {
                    if ((now - kv.Value.CreatedRealTime) > 20.0)
                    {
                        staleSkins ??= new List<long>();
                        staleSkins.Add(kv.Key);
                    }
                }
                if (staleSkins != null)
                {
                    foreach (long k in staleSkins) m_skinChunkAssemblies.Remove(k);
                }
            }
        }

        private void HandleClientTimeOfDayModeSync(in RoomSocialFFI ev)
        {
            if (ev.ParamI32 < (int)TimeOfDayMode.Changing || ev.ParamI32 > (int)TimeOfDayMode.Sunset) return;
            bool isSnapshot = (ev.Flags & (byte)SocialFlags.IsSnapshot) != 0;
            ApplyLiveTimeOfDayMode((TimeOfDayMode)ev.ParamI32, broadcastToPeers: false, announceInChat: !isSnapshot);
        }

        private void HandleClientKicked(in RoomSocialFFI ev)
        {
            if (ev.TargetId != LocalPlayerId) return;
            string reason = SanitizeChatText(ev.GetPayloadUtf8());
            if (string.IsNullOrEmpty(reason)) reason = "Has sido expulsado por el Host.";
            TriggerClientCleanDisconnect("Desconectado", reason);
        }

        private void HandleClientRoomClosing(in RoomSocialFFI ev)
        {
            string reason = SanitizeChatText(ev.GetPayloadUtf8());
            if (string.IsNullOrEmpty(reason)) reason = "La sala fue cerrada por el Host.";
            TriggerClientCleanDisconnect("Sala Cerrada", reason);
        }

        private void TriggerClientCleanDisconnect(string title, string message)
        {
            if (m_clientDisconnectTriggered) return;
            m_clientDisconnectTriggered = true;

            Log.Information($"[SC2-NetCore] Client clean disconnect triggered: {title} — {message}");

            // Shut down network immediately so no ghost retries or stale packets fire.
            try { NativeBridge.sc_rust_shutdown(); } catch { }
            SetActiveRoom(false, string.Empty);
            IsHost = false;
            LocalPlayerId = 0;
            CachedHandshake = null;
            PendingSpawnHostPosition = null;
            MultiplayerMenuDialog.ClearActiveSessionCodes();

            // Dispatch screen transition cleanly outside SubsystemUpdate's update loop.
            Dispatcher.Dispatch(() =>
            {
                try
                {
                    DialogsManager.HideAllDialogs();
                    GameManager.DisposeProject();
                    ScreensManager.SwitchScreen("MainMenu");
                    DialogsManager.ShowDialog(null, new MessageDialog(title, message, "OK", null, null));
                }
                catch (Exception ex)
                {
                    Log.Warning($"[SC2-NetCore] Clean MainMenu exit notice: {ex.Message}");
                }
            }, false);
        }
    }
}
