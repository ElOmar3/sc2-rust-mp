using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Game
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct PlayerStateFFI
    {
        public byte PlayerId;
        public byte ActionFlags;
        public ushort HeldItemId;
        public float PosX;
        public float PosY;
        public float PosZ;
        public float Yaw;
        public float Pitch;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct BlockChangeFFI
    {
        public int X;
        public int Y;
        public int Z;
        public int CellValue;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct SubChunkCoordFFI
    {
        public int ChunkX;
        public int ChunkZ;
        public byte SubY;
        public byte Flags;
        public ushort CellCount;
    }

    /// <summary>
    /// A ground item the local player collected. Pickables exist independently on every endpoint
    /// (each world spawned its own from the same block break), so there is no shared id to send:
    /// the receiver matches on contents value plus position.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct PickupEventFFI
    {
        public float PosX;
        public float PosY;
        public float PosZ;
        public int Value;
    }

    public enum WorldEventType : byte
    {
        ExplosionFx = 1,
        EatFood = 2,
        ToolUse = 3,
        FireIgnite = 4,
        ExplosionRequest = 5
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct WorldEventFFI
    {
        public byte EventType;
        public byte PlayerId;
        public byte Flags;
        public byte Reserved;
        public float X;
        public float Y;
        public float Z;
        public int ParamI32;
        public float ParamF32;
        public uint ExtraU32;
    }

    public enum PickableAction : byte
    {
        Spawn = 1,
        Despawn = 2,
        DropRequest = 3,
        PickupRequest = 4,
        PickupGrant = 5
    }

    [Flags]
    public enum PickableFlags : byte
    {
        None = 0,
        IsSnapshot = 0x01,
        PlayPickupSound = 0x02,
        SuppressLocalBounce = 0x04
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct PickableEventFFI
    {
        public byte Action;
        public byte PlayerId;
        public byte Flags;
        public byte Reserved;
        public uint NetId;
        public int ItemValue;
        public int ItemCount;
        public float X;
        public float Y;
        public float Z;
        public float VX;
        public float VY;
        public float VZ;
    }

    public enum ContainerAction : byte
    {
        FullSync = 1,
        SlotDeltaRequest = 2,
        OpenQuery = 3,
        SignEditRequest = 4
    }

    public enum ContainerEntityType : byte
    {
        Chest = 1,
        Furnace = 2,
        Dispenser = 3,
        Sign = 4
    }

    [Flags]
    public enum ContainerSyncFlags : byte
    {
        None = 0,
        IsSnapshot = 0x01,
        IsLit = 0x02,
        ForceRevert = 0x04
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public unsafe struct ContainerSyncFFI
    {
        public byte Action;
        public byte EntityType;
        public byte PlayerId;
        public byte Flags;
        public int X;
        public int Y;
        public int Z;
        public float Progress;
        public float HeatLevel;
        public float FuelRemaining;
        public byte SlotCount;
        public byte OpSlot;
        public ushort OpReserved;
        public fixed int SlotValues[16];
        public fixed int SlotCounts[16];
    }

    public enum ProjectileAction : byte
    {
        Spawn = 1,
        State = 2,
        Despawn = 3,
        SpawnRequest = 4
    }

    [Flags]
    public enum ProjectileFlags : byte
    {
        None = 0,
        IsStuck = 0x01,
        NoChunk = 0x02,
        IsFromDispenser = 0x04,
        IsSnapshot = 0x08,
        IsIncendiary = 0x10
    }

    /// <summary>
    /// Authoritative projectile lifecycle &amp; state synchronization payload (48 bytes, align 4).
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct ProjectileSyncFFI
    {
        public byte Action;
        public byte OwnerId;
        public byte Flags;
        public byte Reserved;
        public uint NetId;
        public int ItemValue;
        public float X;
        public float Y;
        public float Z;
        public float VX;
        public float VY;
        public float VZ;
        public float AVX;
        public float AVY;
        public float AVZ;
    }

    public enum CombatAction : byte
    {
        AttackRequest = 1,
        DamageApply = 2,
        VitalSync = 3,
        RespawnNotice = 4,
        PvpConfig = 5
    }

    [Flags]
    public enum CombatFlags : byte
    {
        None = 0,
        PvpEnabled = 0x01,
        IsDead = 0x02,
        IsOnFire = 0x04,
        HasGameMode = 0x08
    }

    public enum DamageCause : byte
    {
        Unknown = 0,
        Melee = 1,
        Projectile = 2,
        Explosion = 3,
        Fire = 4,
        Fall = 5
    }

    /// <summary>
    /// Authoritative combat, damage, vital sync, respawn &amp; PvP config payload (36 bytes, align 4).
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct CombatEventFFI
    {
        public byte Action;
        public byte AttackerId;
        public byte TargetId;
        public byte Flags;
        public float Amount;
        public int ItemValue;
        public float X;
        public float Y;
        public float Z;
        public float IX;
        public float IY;
        public float IZ;
    }

    public enum CreatureAction : byte
    {
        Spawn = 1,
        State = 2,
        Despawn = 3,
        Event = 4,
        AttackRequest = 5
    }

    [Flags]
    public enum CreatureFlags : byte
    {
        None = 0,
        IsSnapshot = 0x01,
        IsDead = 0x02,
        IsOnFire = 0x04,
        IsAttacking = 0x08,
        IsInWater = 0x10,
        IsAirborne = 0x20,
        IsHurt = 0x40,
        IsBabyOrVariant = 0x80
    }

    public enum CreatureSoundKind : int
    {
        None = 0,
        Idle = 1,
        Pain = 2,
        Attack = 3
    }

    /// <summary>
    /// Authoritative fauna &amp; living creature synchronization payload (56 bytes, align 4).
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct CreatureSyncFFI
    {
        public byte Action;
        public byte PlayerId;
        public byte Flags;
        public byte HealthU8;
        public uint NetId;
        public uint TemplateHashLo;
        public uint TemplateHashHi;
        public float X;
        public float Y;
        public float Z;
        public float VX;
        public float VY;
        public float VZ;
        public float Yaw;
        public float Pitch;
        public float ParamF32;
        public int ParamI32;
    }

    public enum SocialAction : byte
    {
        ChatMessage = 1,
        ProfileAnnounce = 2,
        KickPlayer = 3,
        RoomClosing = 4,
        TimeOfDayModeSync = 5,
        PlayerStateChunk = 6
    }

    [Flags]
    public enum SocialFlags : byte
    {
        None = 0,
        IsSystemMessage = 0x01,
        IsSnapshot = 0x02,
        HasSavedPosition = 0x04,
        IsImmediateDisconnect = 0x08,
        HasAppearanceV2 = 0x10,
        IsSkinChunk = 0x20
    }

    /// <summary>
    /// Authoritative room chat, player profile, kick/close UX, TimeOfDayMode, and chunked
    /// player persistence payload via Packet 0x0F (148 bytes, align 4, zero padding).
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public unsafe struct RoomSocialFFI
    {
        public const int MaxPayloadBytes = 128;

        public byte Action;
        public byte SenderId;
        public byte TargetId;
        public byte Flags;
        public int ParamI32;
        public uint UidLo;
        public uint UidHi;
        public ushort PayloadLen;
        public byte ChunkIndex;
        public byte TotalChunks;
        public fixed byte Payload[128];

        public ulong GetUid()
        {
            return ((ulong)UidHi << 32) | UidLo;
        }

        public void SetUid(ulong uid)
        {
            UidLo = (uint)(uid & 0xFFFF_FFFFUL);
            UidHi = (uint)(uid >> 32);
        }

        public void SetPayloadBytes(byte[] src, int offset, int count)
        {
            fixed (byte* p = Payload)
            {
                for (int i = 0; i < MaxPayloadBytes; i++) p[i] = 0;
                if (src == null || count <= 0 || offset < 0 || offset >= src.Length)
                {
                    PayloadLen = 0;
                    return;
                }
                int clamped = Math.Min(count, Math.Min(MaxPayloadBytes, src.Length - offset));
                Marshal.Copy(src, offset, (IntPtr)p, clamped);
                PayloadLen = (ushort)clamped;
            }
        }

        public byte[] GetPayloadBytes()
        {
            int len = Math.Min((int)PayloadLen, MaxPayloadBytes);
            if (len <= 0) return Array.Empty<byte>();
            byte[] dst = new byte[len];
            fixed (byte* p = Payload)
            {
                Marshal.Copy((IntPtr)p, dst, 0, len);
            }
            return dst;
        }

        public void SetPayloadUtf8(string text, int maxBytes = MaxPayloadBytes)
        {
            int limit = Math.Clamp(maxBytes, 0, MaxPayloadBytes);
            if (string.IsNullOrEmpty(text) || limit == 0)
            {
                SetPayloadBytes(null, 0, 0);
                return;
            }

            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            int len = utf8.Length;
            if (len > limit)
            {
                // Avoid slicing in the middle of a multi-byte UTF-8 sequence.
                len = limit;
                while (len > 0 && (utf8[len - 1] & 0xC0) == 0x80)
                {
                    len--;
                }
                if (len > 0 && (utf8[len - 1] & 0x80) != 0)
                {
                    int expected = (utf8[len - 1] & 0xE0) == 0xC0 ? 2
                        : (utf8[len - 1] & 0xF0) == 0xE0 ? 3
                        : (utf8[len - 1] & 0xF8) == 0xF0 ? 4 : 1;
                    if (len - 1 + expected > limit)
                    {
                        len--;
                    }
                }
            }
            SetPayloadBytes(utf8, 0, len);
        }

        public string GetPayloadUtf8()
        {
            int len = Math.Min((int)PayloadLen, MaxPayloadBytes);
            if (len <= 0) return string.Empty;
            fixed (byte* p = Payload)
            {
                return Encoding.UTF8.GetString(p, len);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public unsafe struct WorldHandshakeFFI
    {
        public int SeedInt;

        // Host clock, split in two floats: TotalElapsedWhole holds the whole seconds and
        // TotalElapsedRemainder the fraction left over. One float was not enough - SubsystemSky
        // derives the sun and moon from this number, and a long world's clock quantised to a float
        // puts the two machines on different orbits. Two floats are exact up to 2^24 whole seconds
        // (about 194 days of play), they keep the struct 4-byte aligned, and above all they keep it at
        // 92 bytes so the handshake packet the Relay already caches verbatim stays 96 bytes.
        // An f64 field would have forced the packet to 100 bytes and broken the running relay.
        public float TotalElapsedRemainder;
        public float TimeOfDayOffset;
        public float TotalElapsedWhole;
        public byte GameMode;
        public byte TerrainGenMode;
        public short SeaLevelOffset;
        public float TemperatureOffset;
        public float HumidityOffset;
        public float BiomeSize;
        public float HostX;
        public float HostY;
        public float HostZ;

        // Host weather mirror. These three floats replace the old 16 reserved bytes at offset 44;
        // SubsystemWeather has no "FogDensity" — its renderer reads FogIntensity, FogProgress and
        // PrecipitationIntensity, so those are what the client is forced to match.
        public float FogIntensity;
        public float FogProgress;
        public float PrecipitationIntensity;

        // WorldSettings.TimeOfYear. SubsystemSeasons reads it and SubsystemSky turns it into the
        // season tilt that raises or lowers the whole sun/moon arc, so two worlds whose clocks match
        // but whose year positions differ still show the celestial bodies at different altitudes.
        public float TimeOfYear;

        public fixed byte SeedStr[32];

        public double GetTotalElapsedGameTime() => (double)TotalElapsedWhole + TotalElapsedRemainder;

        public void SetTotalElapsedGameTime(double totalElapsedGameTime)
        {
            double whole = Math.Floor(totalElapsedGameTime);
            TotalElapsedWhole = (float)whole;
            TotalElapsedRemainder = (float)(totalElapsedGameTime - whole);
        }

        public string GetSeedString()
        {
            fixed (byte* p = SeedStr)
            {
                int len = 0;
                while (len < 32 && p[len] != 0) len++;
                return len > 0 ? Encoding.UTF8.GetString(p, len) : string.Empty;
            }
        }

        public void SetSeedString(string seed)
        {
            fixed (byte* p = SeedStr)
            {
                for (int i = 0; i < 32; i++) p[i] = 0;
                if (!string.IsNullOrEmpty(seed))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(seed);
                    int len = Math.Min(bytes.Length, 31);
                    Marshal.Copy(bytes, 0, (IntPtr)p, len);
                }
            }
        }
    }

    public enum NetworkMode : byte
    {
        Offline = 0,
        Host = 1,
        Client = 2
    }

    public static unsafe class NativeBridge
    {
        private const string DllName = "sc_net_core";
        private const string ModPackageName = "com.sc2.netcore";

        private static readonly object s_nativeExtractLock = new();
#if SC2_EXTERNAL_REFS
        private static ModEntity s_modEntity;

        public static void RegisterModEntity(ModEntity entity)
        {
            if (entity != null)
            {
                s_modEntity = entity;
            }
        }
#endif

        static NativeBridge()
        {
            InitializeNativeLibraryResolver();
        }

        private static void InitializeNativeLibraryResolver()
        {
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(NativeBridge).Assembly, ResolveNativeLibrary);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SC2-NetCore] DllImportResolver registration warning: {ex.Message}");
            }
        }

        private static IntPtr ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (libraryName == DllName || libraryName == "libsc_net_core" || libraryName == "sc_net_core.dll" || libraryName == "libsc_net_core.so")
            {
                bool isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

                // 1. Primary path (Windows & Android): extract native binary directly from SC2NetCore.scmod
                //    into a safe persistent directory OUTSIDE Mods/ (so SC-API's FastDebugModEntity never
                //    scans a native .dll as a managed .NET assembly and throws BadImageFormatException).
                IntPtr extractedHandle = TryExtractAndLoadFromModArchive(isWin);
                if (extractedHandle != IntPtr.Zero)
                {
                    return extractedHandle;
                }

                // 2. Portable fallback: check standard runtime directories (never write into Mods/).
                string targetFileName = isWin ? "sc_net_core.dll" : "libsc_net_core.so";

                string asmDir = string.Empty;
                try
                {
                    if (!string.IsNullOrEmpty(assembly.Location))
                    {
                        asmDir = Path.GetDirectoryName(assembly.Location) ?? string.Empty;
                    }
                }
                catch { }

                string baseDir = AppDomain.CurrentDomain.BaseDirectory ?? string.Empty;
                string cwd = string.Empty;
                try
                {
                    cwd = Directory.GetCurrentDirectory();
                }
                catch { }

                List<string> searchDirs = new()
                {
                    asmDir,
                    baseDir,
                    cwd
                };

                string abiSubdir = RuntimeInformation.ProcessArchitecture == Architecture.Arm
                    ? "armeabi-v7a"
                    : "arm64-v8a";

                foreach (string dir in searchDirs)
                {
                    if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;

                    string candidate = Path.Combine(dir, targetFileName);
                    if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out IntPtr handle))
                    {
                        return handle;
                    }

                    if (!isWin)
                    {
                        string abiCandidate = Path.Combine(dir, "lib", abiSubdir, "libsc_net_core.so");
                        if (File.Exists(abiCandidate) && NativeLibrary.TryLoad(abiCandidate, out IntPtr abiHandle))
                        {
                            return abiHandle;
                        }

                        string flatAbiCandidate = Path.Combine(dir, abiSubdir, "libsc_net_core.so");
                        if (File.Exists(flatAbiCandidate) && NativeLibrary.TryLoad(flatAbiCandidate, out IntPtr flatAbiHandle))
                        {
                            return flatAbiHandle;
                        }
                    }
                }
            }

            if (NativeLibrary.TryLoad(DllName, assembly, searchPath, out IntPtr defaultHandle))
            {
                return defaultHandle;
            }

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                && NativeLibrary.TryLoad("libsc_net_core.so", assembly, searchPath, out IntPtr soHandle))
            {
                return soHandle;
            }

            return IntPtr.Zero;
        }

        private static IntPtr TryExtractAndLoadFromModArchive(bool isWin)
        {
#if SC2_EXTERNAL_REFS
            lock (s_nativeExtractLock)
            {
                ModEntity modEntity = ResolveOwnModEntity();
                if (modEntity == null) return IntPtr.Zero;

                string[] entryCandidates;
                string abiFolder;
                string targetFileName;

                if (isWin)
                {
                    abiFolder = "win-x64";
                    targetFileName = "sc_net_core.dll";
                    entryCandidates = new[]
                    {
                        "native/win-x64/sc_net_core.bin",
                        "sc_net_core.native"
                    };
                }
                else
                {
                    targetFileName = "libsc_net_core.so";
                    if (RuntimeInformation.ProcessArchitecture == Architecture.Arm)
                    {
                        abiFolder = "armeabi-v7a";
                        entryCandidates = new[]
                        {
                            "lib/armeabi-v7a/libsc_net_core.so",
                            "armeabi-v7a/libsc_net_core.so"
                        };
                    }
                    else
                    {
                        abiFolder = "arm64-v8a";
                        entryCandidates = new[]
                        {
                            "lib/arm64-v8a/libsc_net_core.so",
                            "arm64-v8a/libsc_net_core.so",
                            "libsc_net_core.so"
                        };
                    }
                }

                byte[] payload = null;
                string matchedEntry = null;
                foreach (string entry in entryCandidates)
                {
                    if (TryReadModArchiveEntry(modEntity, entry, out byte[] bytes))
                    {
                        payload = bytes;
                        matchedEntry = entry;
                        break;
                    }
                }

                if (payload == null || payload.Length == 0)
                {
                    return IntPtr.Zero;
                }

                byte[] expectedHash = SHA256.HashData(payload);
                string hashPrefix = Convert.ToHexString(expectedHash).Substring(0, 12).ToLowerInvariant();

                foreach (string extractDir in GetSafeNativeExtractDirs(isWin, abiFolder))
                {
                    try
                    {
                        Directory.CreateDirectory(extractDir);
                        string primaryPath = Path.Combine(extractDir, targetFileName);
                        string loadPath = EnsureNativeFileOnDisk(primaryPath, extractDir, targetFileName, hashPrefix, payload, expectedHash, isWin);
                        if (!string.IsNullOrEmpty(loadPath))
                        {
                            if (NativeLibrary.TryLoad(loadPath, out IntPtr handle))
                            {
                                Engine.Log.Information($"[SC2-NetCore] Loaded native core ({matchedEntry}, sha256={hashPrefix}) from '{loadPath}'.");
                                return handle;
                            }
                            Engine.Log.Warning($"[SC2-NetCore] NativeLibrary.TryLoad returned false for '{loadPath}', trying next candidate directory...");
                        }
                    }
                    catch (Exception ex)
                    {
                        Engine.Log.Warning($"[SC2-NetCore] Native extraction fallback notice in '{extractDir}': {ex.Message}");
                    }
                }
            }
#endif
            return IntPtr.Zero;
        }

#if SC2_EXTERNAL_REFS
        private static ModEntity ResolveOwnModEntity()
        {
            if (s_modEntity != null) return s_modEntity;
            try
            {
                if (ModsManager.GetModEntity(ModPackageName, out ModEntity found) && found != null)
                {
                    s_modEntity = found;
                    return found;
                }

                if (ModsManager.ModListAll != null)
                {
                    for (int i = 0; i < ModsManager.ModListAll.Count; i++)
                    {
                        ModEntity candidate = ModsManager.ModListAll[i];
                        if (candidate?.modInfo != null
                            && string.Equals(candidate.modInfo.PackageName, ModPackageName, StringComparison.OrdinalIgnoreCase))
                        {
                            s_modEntity = candidate;
                            return candidate;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static bool TryReadModArchiveEntry(ModEntity modEntity, string entryName, out byte[] data)
        {
            byte[] captured = null;
            try
            {
                // Note: ModEntity.GetFile returns false when the entry IS found and true when missing.
                // Track success explicitly via the callback instead of relying on the inverted bool return.
                modEntity.GetFile(entryName, stream =>
                {
                    if (stream == null) return;
                    using MemoryStream ms = new();
                    stream.CopyTo(ms);
                    captured = ms.ToArray();
                });
            }
            catch
            {
                captured = null;
            }

            data = captured;
            return captured != null && captured.Length > 0;
        }

        private static IEnumerable<string> GetSafeNativeExtractDirs(bool isWin, string abiFolder)
        {
            List<string> dirs = new();
            if (isWin)
            {
                try
                {
                    string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (!string.IsNullOrEmpty(localAppData))
                    {
                        dirs.Add(Path.Combine(localAppData, "SC2NetCore", "native", abiFolder));
                    }
                }
                catch { }

                try
                {
                    string tempPath = Path.GetTempPath();
                    if (!string.IsNullOrEmpty(tempPath))
                    {
                        dirs.Add(Path.Combine(tempPath, "SC2NetCore", "native", abiFolder));
                    }
                }
                catch { }
            }
            else
            {
                // Android / Unix: dlopen requires an internal private executable directory (never /sdcard,
                // which is mounted noexec, and never Engine.Storage.GetSystemPath("app:") on Android
                // where GetAppDirectory throws Access denied).
                bool isAndroid = OperatingSystem.IsAndroid();

                try
                {
                    string personal = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                    if (!string.IsNullOrEmpty(personal))
                    {
                        dirs.Add(Path.Combine(personal, "sc2_native", abiFolder));
                    }
                }
                catch { }

                try
                {
                    string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (!string.IsNullOrEmpty(localAppData))
                    {
                        dirs.Add(Path.Combine(localAppData, "sc2_native", abiFolder));
                    }
                }
                catch { }

                if (!isAndroid)
                {
                    try
                    {
                        string appPath = Engine.Storage.GetSystemPath("app:");
                        if (!string.IsNullOrEmpty(appPath))
                        {
                            dirs.Add(Path.Combine(appPath, "sc2_native", abiFolder));
                        }
                    }
                    catch { }
                }

                try
                {
                    string dataPath = Engine.Storage.GetSystemPath("data:");
                    if (!string.IsNullOrEmpty(dataPath)
                        && !dataPath.StartsWith("/sdcard", StringComparison.OrdinalIgnoreCase)
                        && !dataPath.StartsWith("/storage/emulated", StringComparison.OrdinalIgnoreCase))
                    {
                        dirs.Add(Path.Combine(dataPath, "sc2_native", abiFolder));
                    }
                }
                catch { }

                try
                {
                    string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                    if (!string.IsNullOrEmpty(baseDir) && baseDir != "/")
                    {
                        dirs.Add(Path.Combine(baseDir, "sc2_native", abiFolder));
                    }
                }
                catch { }
            }
            return dirs;
        }

        private static string EnsureNativeFileOnDisk(
            string primaryPath,
            string extractDir,
            string targetFileName,
            string hashPrefix,
            byte[] payload,
            byte[] expectedHash,
            bool isWin)
        {
            if (FileMatchesHash(primaryPath, payload.Length, expectedHash))
            {
                TryMarkUnixExecutable(primaryPath, isWin);
                return primaryPath;
            }

            string tmpPath = $"{primaryPath}.{Environment.ProcessId}.tmp";
            try
            {
                File.WriteAllBytes(tmpPath, payload);
                File.Move(tmpPath, primaryPath, overwrite: true);
                TryMarkUnixExecutable(primaryPath, isWin);
                return primaryPath;
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }

            // If primaryPath is locked by another running game instance (e.g., side-by-side Windows testing
            // right after an update), extract to a content-addressed filename in the same safe folder.
            string stem = Path.GetFileNameWithoutExtension(targetFileName);
            string ext = Path.GetExtension(targetFileName);
            string versionedPath = Path.Combine(extractDir, $"{stem}_{hashPrefix}{ext}");
            if (FileMatchesHash(versionedPath, payload.Length, expectedHash))
            {
                TryMarkUnixExecutable(versionedPath, isWin);
                return versionedPath;
            }

            string versionedTmp = $"{versionedPath}.{Environment.ProcessId}.tmp";
            try
            {
                File.WriteAllBytes(versionedTmp, payload);
                File.Move(versionedTmp, versionedPath, overwrite: true);
                TryMarkUnixExecutable(versionedPath, isWin);
                return versionedPath;
            }
            catch
            {
                try { if (File.Exists(versionedTmp)) File.Delete(versionedTmp); } catch { }
                return File.Exists(versionedPath) ? versionedPath : string.Empty;
            }
        }

        private static bool FileMatchesHash(string path, int expectedLength, byte[] expectedHash)
        {
            try
            {
                FileInfo fi = new(path);
                if (!fi.Exists || fi.Length != expectedLength) return false;
                using FileStream fs = File.OpenRead(path);
                byte[] actualHash = SHA256.HashData(fs);
                return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
            }
            catch
            {
                return false;
            }
        }

        private static void TryMarkUnixExecutable(string path, bool isWin)
        {
            if (isWin) return;
            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(
                        path,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }
            }
            catch { }
        }
#endif

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_init();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_start_network(byte mode, ushort bindPort, uint remoteIpPackedU32, ushort remotePort);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_start_network_endpoint(byte mode, ushort bindPort, byte* endpointPtr, nuint endpointLen, ushort defaultPort);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern nuint sc_rust_sync_tick(PlayerStateFFI* localPlayer, PlayerStateFFI* remotePlayersOut, nuint maxRemotes);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_push_block_change(BlockChangeFFI* change);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern nuint sc_rust_poll_block_changes(BlockChangeFFI* changesOut, nuint maxChanges);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_push_pickup_event(PickupEventFFI* pickup);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern nuint sc_rust_poll_pickup_events(PickupEventFFI* pickupsOut, nuint maxPickups);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_push_world_event(WorldEventFFI* ev);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_poll_world_events(WorldEventFFI* outPtr, int maxLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_push_pickable_event(PickableEventFFI* ev);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_poll_pickable_events(PickableEventFFI* outPtr, int maxLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_push_container_sync(ContainerSyncFFI* data);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_poll_container_sync(ContainerSyncFFI* outPtr, int maxLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_push_projectile_sync(ProjectileSyncFFI* data);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_poll_projectile_sync(ProjectileSyncFFI* outPtr, int maxLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_push_combat_event(CombatEventFFI* data);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_poll_combat_event(CombatEventFFI* outPtr, int maxLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_push_creature_sync(CreatureSyncFFI* data);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_poll_creature_sync(CreatureSyncFFI* outPtr, int maxLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_push_room_social(RoomSocialFFI* data);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_poll_room_social(RoomSocialFFI* outPtr, int maxLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_compress_and_queue_chunk(int chunkX, int chunkZ, int* cellsPtr, nuint cellsLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern nuint sc_rust_poll_decompressed_chunk(int* chunkXOut, int* chunkZOut, int* cellsOut, nuint maxCells);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_join_or_host_room(byte mode, ushort bindPort, uint relayIpPackedU32, ushort relayPort, byte* roomCodePtr);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_join_or_host_room_endpoint(byte mode, ushort bindPort, byte* relayEndpointPtr, nuint relayEndpointLen, ushort defaultPort, byte* roomCodePtr);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_get_network_stats(uint* pingMsOut, uint* connectedPeersOut, byte* statusOut);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_get_assigned_player_id(byte* assignedIdOut);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern nuint sc_rust_get_active_room_code(byte* codeOut, nuint maxLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_connect_playit(byte* endpointOrCodePtr, nuint len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern nuint sc_rust_generate_playit_code(byte* publicEndpointPtr, nuint len, byte* codeOutPtr, nuint maxOut);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_set_host_world_info(WorldHandshakeFFI* infoPtr);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_rust_poll_world_info(WorldHandshakeFFI* infoOutPtr);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_voxel_init_store(byte* worldPathPtr, int pathLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_voxel_record_cell(int x, int y, int z, int value);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_voxel_record_baseline_cell(int x, int y, int z, int value);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_voxel_queue_full_sync_for_peer(byte peerId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_voxel_poll_incoming_deltas(BlockChangeFFI* outCellsPtr, int maxLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_voxel_flush_to_disk();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_voxel_get_stats(uint* subchunksOut, uint* walKbOut);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int sc_voxel_reset_peer_sync(byte peerId);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void sc_rust_shutdown();

        public static int StartNetwork(NetworkMode mode, ushort bindPort, string remoteIp, ushort remotePort)
        {
            if (mode == NetworkMode.Offline || string.IsNullOrWhiteSpace(remoteIp))
            {
                uint packedIp = ParseIp(remoteIp);
                return sc_rust_start_network((byte)mode, bindPort, packedIp, remotePort);
            }

            byte[] endpointUtf8 = Encoding.UTF8.GetBytes(remoteIp.Trim());
            fixed (byte* pEndpoint = endpointUtf8)
            {
                return sc_rust_start_network_endpoint((byte)mode, bindPort, pEndpoint, (nuint)endpointUtf8.Length, remotePort);
            }
        }

        public static int JoinOrHostRoom(NetworkMode mode, ushort bindPort, string relayHostOrEndpoint, ushort relayPort, string roomCode)
        {
            string target = string.IsNullOrWhiteSpace(relayHostOrEndpoint)
                ? SubsystemMultiplayerBridge.DefaultWanRelayHost
                : relayHostOrEndpoint.Trim();
            byte[] endpointUtf8 = Encoding.UTF8.GetBytes(target);
            byte[] codeBytes = Encoding.ASCII.GetBytes((roomCode ?? "SC0000").PadRight(6).Substring(0, 6));
            fixed (byte* pEndpoint = endpointUtf8)
            fixed (byte* pCode = codeBytes)
            {
                return sc_rust_join_or_host_room_endpoint((byte)mode, bindPort, pEndpoint, (nuint)endpointUtf8.Length, relayPort, pCode);
            }
        }

        public static void GetNetworkStats(out uint pingMs, out uint connectedPeers, out byte status)
        {
            uint ping = 0, peers = 0;
            byte stat = 0;
            sc_rust_get_network_stats(&ping, &peers, &stat);
            pingMs = ping;
            connectedPeers = peers;
            status = stat;
        }

        public static bool GetAssignedPlayerId(out byte assignedId)
        {
            byte id = 0;
            int res = sc_rust_get_assigned_player_id(&id);
            assignedId = id;
            return res == 0;
        }

        public static string GetActiveRoomCode()
        {
            byte* buf = stackalloc byte[8];
            nuint written = sc_rust_get_active_room_code(buf, 8);
            if (written == 6)
            {
                return Encoding.ASCII.GetString(buf, 6);
            }
            return string.Empty;
        }

        public static bool SetHostWorldInfo(in WorldHandshakeFFI info)
        {
            fixed (WorldHandshakeFFI* pInfo = &info)
            {
                return sc_rust_set_host_world_info(pInfo) == 0;
            }
        }

        public static bool PollWorldInfo(out WorldHandshakeFFI info)
        {
            info = default;
            fixed (WorldHandshakeFFI* pInfo = &info)
            {
                return sc_rust_poll_world_info(pInfo) == 0;
            }
        }

        public static bool PushBlockChange(in BlockChangeFFI change)
        {
            fixed (BlockChangeFFI* pChange = &change)
            {
                return sc_rust_push_block_change(pChange) == 0;
            }
        }

        public static bool PushPickupEvent(in PickupEventFFI pickup)
        {
            fixed (PickupEventFFI* pPickup = &pickup)
            {
                return sc_rust_push_pickup_event(pPickup) == 0;
            }
        }

        public static bool PushWorldEvent(in WorldEventFFI ev)
        {
            fixed (WorldEventFFI* pEv = &ev)
            {
                return sc_rust_push_world_event(pEv) == 0;
            }
        }

        public static int PollWorldEvents(WorldEventFFI[] buffer)
        {
            if (buffer == null || buffer.Length == 0) return 0;
            fixed (WorldEventFFI* pBuffer = buffer)
            {
                int count = sc_rust_poll_world_events(pBuffer, buffer.Length);
                if (count <= 0) return 0;
                return count > buffer.Length ? buffer.Length : count;
            }
        }

        public static bool PushPickableEvent(in PickableEventFFI ev)
        {
            fixed (PickableEventFFI* pEv = &ev)
            {
                return sc_rust_push_pickable_event(pEv) == 0;
            }
        }

        public static int PollPickableEvents(PickableEventFFI[] buffer)
        {
            if (buffer == null || buffer.Length == 0) return 0;
            fixed (PickableEventFFI* pBuffer = buffer)
            {
                int count = sc_rust_poll_pickable_events(pBuffer, buffer.Length);
                if (count <= 0) return 0;
                return count > buffer.Length ? buffer.Length : count;
            }
        }

        public static bool PushContainerSync(in ContainerSyncFFI data)
        {
            fixed (ContainerSyncFFI* pData = &data)
            {
                return sc_rust_push_container_sync(pData) == 0;
            }
        }

        public static int PollContainerSync(ContainerSyncFFI[] buffer)
        {
            if (buffer == null || buffer.Length == 0) return 0;
            fixed (ContainerSyncFFI* pBuffer = buffer)
            {
                int count = sc_rust_poll_container_sync(pBuffer, buffer.Length);
                if (count <= 0) return 0;
                return count > buffer.Length ? buffer.Length : count;
            }
        }

        public static bool PushProjectileSync(in ProjectileSyncFFI data)
        {
            fixed (ProjectileSyncFFI* pData = &data)
            {
                return sc_rust_push_projectile_sync(pData) == 0;
            }
        }

        public static int PollProjectileSync(ProjectileSyncFFI[] buffer)
        {
            if (buffer == null || buffer.Length == 0) return 0;
            fixed (ProjectileSyncFFI* pBuffer = buffer)
            {
                int count = sc_rust_poll_projectile_sync(pBuffer, buffer.Length);
                if (count <= 0) return 0;
                return count > buffer.Length ? buffer.Length : count;
            }
        }

        public static bool PushCombatEvent(in CombatEventFFI data)
        {
            fixed (CombatEventFFI* pData = &data)
            {
                return sc_rust_push_combat_event(pData) == 0;
            }
        }

        public static int PollCombatEvent(CombatEventFFI[] buffer)
        {
            if (buffer == null || buffer.Length == 0) return 0;
            fixed (CombatEventFFI* pBuffer = buffer)
            {
                int count = sc_rust_poll_combat_event(pBuffer, buffer.Length);
                if (count <= 0) return 0;
                return count > buffer.Length ? buffer.Length : count;
            }
        }

        public static bool PushCreatureSync(in CreatureSyncFFI data)
        {
            fixed (CreatureSyncFFI* pData = &data)
            {
                return sc_rust_push_creature_sync(pData) == 0;
            }
        }

        public static int PollCreatureSync(CreatureSyncFFI[] buffer)
        {
            if (buffer == null || buffer.Length == 0) return 0;
            fixed (CreatureSyncFFI* pBuffer = buffer)
            {
                int count = sc_rust_poll_creature_sync(pBuffer, buffer.Length);
                if (count <= 0) return 0;
                return count > buffer.Length ? buffer.Length : count;
            }
        }

        public static bool PushRoomSocial(in RoomSocialFFI data)
        {
            fixed (RoomSocialFFI* pData = &data)
            {
                return sc_rust_push_room_social(pData) == 0;
            }
        }

        public static int PollRoomSocial(RoomSocialFFI[] buffer)
        {
            if (buffer == null || buffer.Length == 0) return 0;
            fixed (RoomSocialFFI* pBuffer = buffer)
            {
                int count = sc_rust_poll_room_social(pBuffer, buffer.Length);
                if (count <= 0) return 0;
                return count > buffer.Length ? buffer.Length : count;
            }
        }

        public static byte PackCombatFlags(bool pvpEnabled, bool isDead, bool isOnFire, DamageCause cause, bool hasGameMode = false)
        {
            byte f = 0;
            if (pvpEnabled) f |= (byte)CombatFlags.PvpEnabled;
            if (isDead) f |= (byte)CombatFlags.IsDead;
            if (isOnFire) f |= (byte)CombatFlags.IsOnFire;
            if (hasGameMode) f |= (byte)CombatFlags.HasGameMode;
            f |= (byte)(((byte)cause & 0x0F) << 4);
            return f;
        }

        public static DamageCause ExtractDamageCause(byte flags)
        {
            return (DamageCause)((flags >> 4) & 0x0F);
        }

        public static bool CompressAndQueueChunk(int chunkX, int chunkZ, int[] cells)
        {
            if (cells == null || cells.Length == 0) return false;
            fixed (int* pCells = cells)
            {
                return sc_rust_compress_and_queue_chunk(chunkX, chunkZ, pCells, (nuint)cells.Length) == 0;
            }
        }

        public static bool PollDecompressedChunk(out int chunkX, out int chunkZ, int[] cellsOut, out int cellsWritten)
        {
            chunkX = 0;
            chunkZ = 0;
            cellsWritten = 0;
            if (cellsOut == null || cellsOut.Length == 0) return false;
            int cx = 0, cz = 0;
            fixed (int* pCells = cellsOut)
            {
                nuint written = sc_rust_poll_decompressed_chunk(&cx, &cz, pCells, (nuint)cellsOut.Length);
                if (written > 0)
                {
                    chunkX = cx;
                    chunkZ = cz;
                    cellsWritten = (int)written;
                    return true;
                }
            }
            return false;
        }

        public static int ConnectPlayit(string endpointOrCode)
        {
            if (string.IsNullOrEmpty(endpointOrCode)) return -1;
            byte[] utf8 = Encoding.UTF8.GetBytes(endpointOrCode.Trim());
            fixed (byte* pStr = utf8)
            {
                return sc_rust_connect_playit(pStr, (nuint)utf8.Length);
            }
        }

        public static string GeneratePlayitCode(string publicEndpoint)
        {
            if (string.IsNullOrEmpty(publicEndpoint)) return string.Empty;
            byte[] utf8 = Encoding.UTF8.GetBytes(publicEndpoint.Trim());
            byte[] codeBuf = new byte[32];
            fixed (byte* pInput = utf8)
            fixed (byte* pOut = codeBuf)
            {
                nuint written = sc_rust_generate_playit_code(pInput, (nuint)utf8.Length, pOut, (nuint)codeBuf.Length);
                if (written > 0)
                {
                    return Encoding.ASCII.GetString(codeBuf, 0, (int)written);
                }
            }
            return string.Empty;
        }

        public static bool VoxelInitStore(string worldDirectoryPath)
        {
            if (string.IsNullOrEmpty(worldDirectoryPath)) return false;
            byte[] utf8 = Encoding.UTF8.GetBytes(worldDirectoryPath);
            if (utf8.Length == 0) return false;
            fixed (byte* pPath = utf8)
            {
                return sc_voxel_init_store(pPath, utf8.Length) >= 0;
            }
        }

        public static bool VoxelRecordCell(int x, int y, int z, int value)
        {
            return sc_voxel_record_cell(x, y, z, value) > 0;
        }

        public static bool VoxelRecordBaselineCell(int x, int y, int z, int value)
        {
            return sc_voxel_record_baseline_cell(x, y, z, value) > 0;
        }

        public static int VoxelQueueFullSyncForPeer(byte peerId)
        {
            return sc_voxel_queue_full_sync_for_peer(peerId);
        }

        public static int VoxelPollIncomingDeltas(BlockChangeFFI[] buffer)
        {
            if (buffer == null || buffer.Length == 0) return 0;
            fixed (BlockChangeFFI* pBuffer = buffer)
            {
                int count = sc_voxel_poll_incoming_deltas(pBuffer, buffer.Length);
                if (count <= 0) return 0;
                return count > buffer.Length ? buffer.Length : count;
            }
        }

        public static bool VoxelFlushToDisk()
        {
            return sc_voxel_flush_to_disk() == 0;
        }

        public static void VoxelGetStats(out uint subchunks, out uint walKb)
        {
            uint sub = 0, wal = 0;
            if (sc_voxel_get_stats(&sub, &wal) == 0)
            {
                subchunks = sub;
                walKb = wal;
            }
            else
            {
                subchunks = 0;
                walKb = 0;
            }
        }

        public static bool VoxelResetPeerSync(byte peerId)
        {
            return sc_voxel_reset_peer_sync(peerId) == 0;
        }

        private static uint ParseIp(string ip)
        {
            if (!string.IsNullOrEmpty(ip) && IPAddress.TryParse(ip, out IPAddress address))
            {
                byte[] bytes = address.GetAddressBytes();
                if (bytes.Length == 4) return (uint)((bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3]);
            }
            return 0;
        }
    }
}
