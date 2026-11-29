using System;
using System.Collections.Generic;
using System.Text;
using Engine;

namespace Game
{
    /// <summary>
    /// Phase 12.2 (Block B): Host-authoritative Container (Chest, Furnace, Dispenser) and Sign
    /// synchronization via Packet 0x10 (168 B wire / 160 B ContainerSyncFFI, reliable ACK 0x04).
    /// - Host scans active BlockEntities &amp; Signs within 96m, broadcasts FullSync (1) immediately on
    ///   slot/lit/mode/text mutations (and every 0.25s for continuous furnace smelting progress),
    ///   sends unicast snapshots to joining Clients, arbitrates SlotDeltaRequest (2) with atomic
    ///   Compare-And-Swap (sending ForceRevert on concurrent conflict), and serves OpenQuery (3)
    ///   and SignEditRequest (4).
    /// - Client parks every ComponentFurnace in SubsystemUpdate so smelting/fuel never diverges or
    ///   duplicates locally, diffs the currently open container against its authoritative shadow to
    ///   emit SlotDeltaRequest (2), emits OpenQuery (3) on container open, emits SignEditRequest (4)
    ///   when EditSignDialog updates local SignData, reverts inventory cleanly on ForceRevert, defers
    ///   FullSync packets for not-yet-spawned BlockEntities/Signs, and clears container slots before
    ///   block removal so SubsystemEntityBlockBehavior.OnBlockRemoved never drops ghost copies.
    /// </summary>
    public partial class SubsystemMultiplayerBridge
    {
        private SubsystemBlockEntities m_subsystemBlockEntities;
        private SubsystemSignBlockBehavior m_subsystemSignBlockBehavior;

        // Phase 12.2 Packet 0x10 telemetry counters (logged & reset every 2.5s in Hud.cs).
        private int m_cont10Tx;
        private int m_cont10Rx;
        private int m_cont10Rejected;

        // Constants verified against Survivalcraft.dll IL (Chest=16, Dispenser=9, Furnace=5).
        private const int MaxSyncedContainerSlots = 16;
        private const int MaxSignUtf8Bytes = 128;
        private const float ContainerSyncRadiusMetres = 96.0f;
        private const float HostContainerInteractMaxDistance = 12.0f;
        private const float HostOpenQueryMaxDistance = 16.0f;
        private const int ContainerSnapshotMaxEntities = 128;
        private const double HostFurnaceProgressIntervalSeconds = 0.25;
        private const double ClientPendingSlotOpGraceSeconds = 0.35;
        private const double ClientPendingSlotOpExpireSeconds = 2.0;
        private const int ContainerPollMaxRounds = 16;

        // Exact 8-color palette from Game.EditSignDialog..ctor (verified in Survivalcraft.dll IL).
        private static readonly Color[] s_signPalette = new Color[]
        {
            new Color(0, 0, 0),
            new Color(140, 0, 0),
            new Color(0, 112, 0),
            new Color(0, 0, 96),
            new Color(160, 0, 128),
            new Color(0, 112, 112),
            new Color(160, 112, 0),
            new Color(180, 180, 180)
        };

        private sealed class ContainerShadow
        {
            public ContainerEntityType EntityType;
            public int SlotCount;
            public readonly int[] Values = new int[MaxSyncedContainerSlots];
            public readonly int[] Counts = new int[MaxSyncedContainerSlots];
            public byte ModeByte;
            public bool IsLit;
            public float Progress;
            public float HeatLevel;
            public float FuelRemaining;
            public double LastContinuousSyncTime;
        }

        private struct SignShadow
        {
            public string JoinedText;
            public int PackedColors;
        }

        private struct ClientPendingSlotOp
        {
            public int OldValue;
            public int OldCount;
            public int NewValue;
            public int NewCount;
            public double SentTime;
        }

        private readonly ContainerSyncFFI[] m_containerSyncBuffer = new ContainerSyncFFI[32];

        // Host tracking tables.
        private readonly Dictionary<Point3, ContainerShadow> m_hostContainerShadows = new();
        private readonly Dictionary<Point3, SignShadow> m_hostSignShadows = new();
        private readonly List<Point3> m_staleContainerPointsScratch = new();
        private readonly List<(float distSq, Point3 point, ContainerEntityType type)> m_hostContainerSnapScratch = new();

        // Client tracking tables.
        private readonly Dictionary<Point3, ContainerShadow> m_clientContainerShadows = new();
        private readonly Dictionary<Point3, SignShadow> m_clientSignShadows = new();
        private readonly Dictionary<Point3, ContainerSyncFFI> m_clientDeferredContainerSyncs = new();
        private readonly Dictionary<Point3, ContainerSyncFFI> m_clientDeferredSignSyncs = new();
        private readonly Dictionary<(Point3 point, int slot), ClientPendingSlotOp> m_clientPendingSlotOps = new();
        private readonly List<(Point3 point, int slot)> m_expiredSlotOpsScratch = new();
        private readonly HashSet<ComponentFurnace> m_parkedClientFurnaces = new();
        private readonly List<ComponentFurnace> m_staleFurnacesScratch = new();
        private Widget m_clientLastModalWidget;
        private Point3? m_clientActiveOpenPoint;

        internal void ResetContainersState()
        {
            RestoreClientFurnaces();

            m_hostContainerShadows.Clear();
            m_hostSignShadows.Clear();
            m_staleContainerPointsScratch.Clear();
            m_hostContainerSnapScratch.Clear();

            m_clientContainerShadows.Clear();
            m_clientSignShadows.Clear();
            m_clientDeferredContainerSyncs.Clear();
            m_clientDeferredSignSyncs.Clear();
            m_clientPendingSlotOps.Clear();
            m_expiredSlotOpsScratch.Clear();
            m_clientLastModalWidget = null;
            m_clientActiveOpenPoint = null;

            m_cont10Tx = 0;
            m_cont10Rx = 0;
            m_cont10Rejected = 0;
        }

        internal static bool IsFurnacePair(int contentsA, int contentsB)
        {
            return (contentsA == FurnaceBlock.Index && contentsB == LitFurnaceBlock.Index)
                || (contentsA == LitFurnaceBlock.Index && contentsB == FurnaceBlock.Index);
        }

        internal static bool IsContainerBlockContents(int contents)
        {
            return contents == ChestBlock.Index
                || contents == FurnaceBlock.Index
                || contents == LitFurnaceBlock.Index
                || contents == DispenserBlock.Index;
        }

        /// <summary>
        /// Zeroes all slot counts of a Client-side Chest/Furnace/Dispenser right before the terrain
        /// block is broken or replaced so SubsystemEntityBlockBehavior.OnBlockRemoved -> DropAllItems
        /// never spawns local ghost copies (the Host drops all items authoritatively via Packet 0x0B).
        /// </summary>
        internal void ClearClientContainerBeforeRemoval(int x, int y, int z)
        {
            if (!IsRoomActive || IsHost) return;

            Point3 point = new(x, y, z);
            m_clientContainerShadows.Remove(point);
            m_clientDeferredContainerSyncs.Remove(point);

            if (m_clientPendingSlotOps.Count > 0)
            {
                m_expiredSlotOpsScratch.Clear();
                foreach (var key in m_clientPendingSlotOps.Keys)
                {
                    if (key.point == point) m_expiredSlotOpsScratch.Add(key);
                }
                for (int i = 0; i < m_expiredSlotOpsScratch.Count; i++)
                {
                    m_clientPendingSlotOps.Remove(m_expiredSlotOpsScratch[i]);
                }
                m_expiredSlotOpsScratch.Clear();
            }

            ComponentBlockEntity blockEntity = m_subsystemBlockEntities?.GetBlockEntity(x, y, z);
            if (blockEntity?.Entity == null) return;

            ComponentFurnace furnace = blockEntity.Entity.FindComponent<ComponentFurnace>();
            if (furnace != null)
            {
                if (furnace.m_fireParticleSystem != null && furnace.m_subsystemParticles != null)
                {
                    try
                    {
                        if (furnace.m_subsystemParticles.ContainsParticleSystem(furnace.m_fireParticleSystem))
                        {
                            furnace.m_subsystemParticles.RemoveParticleSystem(furnace.m_fireParticleSystem, false);
                        }
                    }
                    catch { }
                }
                if (m_parkedClientFurnaces.Remove(furnace))
                {
                    try { m_subsystemUpdate?.RemoveUpdateable(furnace); } catch { }
                }
            }

            ComponentInventoryBase inv = blockEntity.Entity.FindComponent<ComponentInventoryBase>();
            if (inv?.m_slots == null) return;

            for (int i = 0; i < inv.m_slots.Count; i++)
            {
                inv.m_slots[i].Value = 0;
                inv.m_slots[i].Count = 0;
            }
        }

        /// <summary>
        /// Parks every active ComponentFurnace in SubsystemUpdate while acting as a connected Client
        /// so the Client never burns fuel, smelts ingots, or flips FurnaceBlock/LitFurnaceBlock out
        /// of phase with the Host. Restores them cleanly when Offline or Host.
        /// </summary>
        internal void EnsureClientFurnacesParked()
        {
            bool shouldPark = IsRoomActive && !IsHost;
            if (!shouldPark)
            {
                RestoreClientFurnaces();
                return;
            }

            if (m_subsystemUpdate == null || m_subsystemBlockEntities?.m_blockEntities == null) return;

            // Prune removed/disposed furnaces from our parked tracking set.
            if (m_parkedClientFurnaces.Count > 0)
            {
                m_staleFurnacesScratch.Clear();
                foreach (ComponentFurnace f in m_parkedClientFurnaces)
                {
                    if (f == null || !f.IsAddedToProject)
                    {
                        m_staleFurnacesScratch.Add(f);
                    }
                }
                for (int i = 0; i < m_staleFurnacesScratch.Count; i++)
                {
                    m_parkedClientFurnaces.Remove(m_staleFurnacesScratch[i]);
                }
                m_staleFurnacesScratch.Clear();
            }

            foreach (ComponentBlockEntity be in m_subsystemBlockEntities.m_blockEntities.Values)
            {
                ComponentFurnace furnace = be?.Entity?.FindComponent<ComponentFurnace>();
                if (furnace != null && !m_parkedClientFurnaces.Contains(furnace))
                {
                    try
                    {
                        m_subsystemUpdate.RemoveUpdateable(furnace);
                        m_parkedClientFurnaces.Add(furnace);
                    }
                    catch { }
                }
            }
        }

        private void RestoreClientFurnaces()
        {
            if (m_parkedClientFurnaces.Count == 0) return;

            foreach (ComponentFurnace furnace in m_parkedClientFurnaces)
            {
                if (furnace != null && furnace.IsAddedToProject)
                {
                    try
                    {
                        m_subsystemUpdate?.AddUpdateable(furnace);
                    }
                    catch { }
                }
            }
            m_parkedClientFurnaces.Clear();
        }

        private bool EmitContainerSync(in ContainerSyncFFI packet)
        {
            if (!IsRoomActive) return false;
            if (NativeBridge.PushContainerSync(in packet))
            {
                m_cont10Tx++;
                return true;
            }
            m_cont10Rejected++;
            return false;
        }

        private static bool TryResolveContainer(
            ComponentBlockEntity be,
            out ContainerEntityType entityType,
            out ComponentInventoryBase inventory,
            out ComponentFurnace furnace)
        {
            entityType = 0;
            inventory = null;
            furnace = null;
            if (be?.Entity == null) return false;

            ComponentChest chest = be.Entity.FindComponent<ComponentChest>();
            if (chest != null)
            {
                entityType = ContainerEntityType.Chest;
                inventory = chest;
                return true;
            }

            furnace = be.Entity.FindComponent<ComponentFurnace>();
            if (furnace != null)
            {
                entityType = ContainerEntityType.Furnace;
                inventory = furnace;
                return true;
            }

            ComponentDispenser dispenser = be.Entity.FindComponent<ComponentDispenser>();
            if (dispenser != null)
            {
                entityType = ContainerEntityType.Dispenser;
                inventory = dispenser;
                return true;
            }

            return false;
        }

        private byte ReadDispenserModeByte(ComponentBlockEntity be)
        {
            if (be == null || m_subsystemTerrain?.Terrain == null) return 0;
            Point3 p = be.Coordinates;
            if ((uint)p.Y >= WorldHeightCells) return 0;
            int cellVal = m_subsystemTerrain.Terrain.GetCellValue(p.X, p.Y, p.Z);
            int data = Terrain.ExtractData(cellVal);
            int mode = (int)DispenserBlock.GetMode(data) & 0x01;
            int accepts = DispenserBlock.GetAcceptsDrops(data) ? 0x02 : 0;
            return (byte)(mode | accepts);
        }

        private unsafe ContainerSyncFFI BuildContainerFullSyncPacket(
            Point3 point,
            ContainerEntityType entityType,
            ComponentBlockEntity be,
            ComponentInventoryBase inv,
            ComponentFurnace furnace,
            byte targetPlayerId,
            ContainerSyncFlags extraFlags,
            byte opSlotOverride = 0)
        {
            int slotCount = Math.Min(inv.SlotsCount, MaxSyncedContainerSlots);
            ContainerSyncFlags flags = extraFlags;
            byte opSlot = opSlotOverride;
            float progress = 0f;
            float heat = 0f;
            float fuel = 0f;

            if (entityType == ContainerEntityType.Furnace && furnace != null)
            {
                progress = furnace.SmeltingProgress;
                heat = furnace.HeatLevel;
                fuel = furnace.FireTimeRemaining;
                if (heat > 0f) flags |= ContainerSyncFlags.IsLit;
            }
            else if (entityType == ContainerEntityType.Dispenser && opSlotOverride == 0)
            {
                opSlot = ReadDispenserModeByte(be);
            }

            ContainerSyncFFI pkt = new()
            {
                Action = (byte)ContainerAction.FullSync,
                EntityType = (byte)entityType,
                PlayerId = targetPlayerId,
                Flags = (byte)flags,
                X = point.X,
                Y = point.Y,
                Z = point.Z,
                Progress = progress,
                HeatLevel = heat,
                FuelRemaining = fuel,
                SlotCount = (byte)slotCount,
                OpSlot = opSlot,
                OpReserved = 0
            };

            for (int i = 0; i < slotCount; i++)
            {
                int cnt = inv.GetSlotCount(i);
                pkt.SlotCounts[i] = cnt;
                pkt.SlotValues[i] = cnt > 0 ? inv.GetSlotValue(i) : 0;
            }

            return pkt;
        }

        private static int FindClosestSignPaletteIndex(Color color)
        {
            int bestIdx = 0;
            int bestDist = int.MaxValue;
            for (int i = 0; i < s_signPalette.Length; i++)
            {
                Color c = s_signPalette[i];
                int dr = color.R - c.R;
                int dg = color.G - c.G;
                int db = color.B - c.B;
                int dist = dr * dr + dg * dg + db * db;
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        private static int PackSignColors(Color[] colors)
        {
            int packed = 0;
            if (colors == null) return 0;
            int count = Math.Min(colors.Length, 4);
            for (int i = 0; i < count; i++)
            {
                int idx = FindClosestSignPaletteIndex(colors[i]) & 0x07;
                packed |= idx << (i * 3);
            }
            return packed;
        }

        private static Color[] UnpackSignColors(int packed)
        {
            Color[] colors = new Color[4];
            for (int i = 0; i < 4; i++)
            {
                int idx = (packed >> (i * 3)) & 0x07;
                colors[i] = s_signPalette[idx];
            }
            return colors;
        }

        private static string JoinSignLines(string[] lines)
        {
            string l0 = (lines != null && lines.Length > 0 && lines[0] != null) ? lines[0].Replace('\n', ' ') : string.Empty;
            string l1 = (lines != null && lines.Length > 1 && lines[1] != null) ? lines[1].Replace('\n', ' ') : string.Empty;
            string l2 = (lines != null && lines.Length > 2 && lines[2] != null) ? lines[2].Replace('\n', ' ') : string.Empty;
            string l3 = (lines != null && lines.Length > 3 && lines[3] != null) ? lines[3].Replace('\n', ' ') : string.Empty;
            return $"{l0}\n{l1}\n{l2}\n{l3}";
        }

        private static string[] SplitSignLines(string joined)
        {
            string[] result = new string[] { string.Empty, string.Empty, string.Empty, string.Empty };
            if (string.IsNullOrEmpty(joined)) return result;
            string[] parts = joined.Split('\n');
            int count = Math.Min(parts.Length, 4);
            for (int i = 0; i < count; i++)
            {
                result[i] = parts[i] ?? string.Empty;
            }
            return result;
        }

        private static byte[] EncodeSignUtf8Bounded(string joined)
        {
            if (string.IsNullOrEmpty(joined)) return Array.Empty<byte>();
            byte[] raw = Encoding.UTF8.GetBytes(joined);
            if (raw.Length <= MaxSignUtf8Bytes) return raw;

            // Trim cleanly to a valid UTF-8 character boundary <= 128 bytes.
            int len = MaxSignUtf8Bytes;
            while (len > 0 && (raw[len] & 0xC0) == 0x80)
            {
                len--;
            }
            byte[] trimmed = new byte[len];
            Buffer.BlockCopy(raw, 0, trimmed, 0, len);
            return trimmed;
        }

        private static unsafe ContainerSyncFFI BuildSignSyncPacket(
            ContainerAction action,
            Point3 point,
            string joinedText,
            int packedColors,
            byte playerId,
            ContainerSyncFlags flags)
        {
            byte[] utf8 = EncodeSignUtf8Bounded(joinedText);
            ContainerSyncFFI pkt = new()
            {
                Action = (byte)action,
                EntityType = (byte)ContainerEntityType.Sign,
                PlayerId = playerId,
                Flags = (byte)flags,
                X = point.X,
                Y = point.Y,
                Z = point.Z,
                Progress = packedColors,
                HeatLevel = 0f,
                FuelRemaining = 0f,
                SlotCount = (byte)utf8.Length,
                OpSlot = 0,
                OpReserved = 0
            };

            byte* dst = (byte*)pkt.SlotValues;
            for (int i = 0; i < utf8.Length; i++)
            {
                dst[i] = utf8[i];
            }
            return pkt;
        }

        private static unsafe void DecodeSignPacket(in ContainerSyncFFI pkt, out string joinedText, out int packedColors)
        {
            int len = Math.Clamp((int)pkt.SlotCount, 0, MaxSignUtf8Bytes);
            if (len == 0)
            {
                joinedText = "\n\n\n";
            }
            else
            {
                byte[] bytes = new byte[len];
                fixed (int* pVals = pkt.SlotValues)
                {
                    byte* src = (byte*)pVals;
                    for (int i = 0; i < len; i++)
                    {
                        bytes[i] = src[i];
                    }
                }
                joinedText = Encoding.UTF8.GetString(bytes);
            }
            packedColors = float.IsFinite(pkt.Progress)
                ? Math.Clamp((int)MathF.Round(pkt.Progress), 0, 4095)
                : 0;
        }

        private static bool IsContainerNonEmptyOrActive(ComponentInventoryBase inv, ComponentFurnace furnace)
        {
            if (furnace != null && (furnace.HeatLevel > 0f || furnace.SmeltingProgress > 0f || furnace.FireTimeRemaining > 0f))
            {
                return true;
            }
            int count = Math.Min(inv.SlotsCount, MaxSyncedContainerSlots);
            for (int i = 0; i < count; i++)
            {
                if (inv.GetSlotCount(i) > 0) return true;
            }
            return false;
        }

        private static bool IsSignNonEmpty(SubsystemSignBlockBehavior.TextData td)
        {
            if (td?.Lines == null) return false;
            for (int i = 0; i < td.Lines.Length; i++)
            {
                if (!string.IsNullOrEmpty(td.Lines[i])) return true;
            }
            return false;
        }

        private static void CopyContainerToShadow(
            ContainerShadow shadow,
            ContainerEntityType type,
            ComponentInventoryBase inv,
            ComponentFurnace furnace,
            byte modeByte,
            double now)
        {
            int count = Math.Min(inv.SlotsCount, MaxSyncedContainerSlots);
            shadow.EntityType = type;
            shadow.SlotCount = count;
            for (int i = 0; i < count; i++)
            {
                int c = inv.GetSlotCount(i);
                shadow.Counts[i] = c;
                shadow.Values[i] = c > 0 ? inv.GetSlotValue(i) : 0;
            }
            for (int i = count; i < MaxSyncedContainerSlots; i++)
            {
                shadow.Counts[i] = 0;
                shadow.Values[i] = 0;
            }
            shadow.ModeByte = modeByte;
            if (furnace != null)
            {
                shadow.IsLit = furnace.HeatLevel > 0f;
                shadow.Progress = furnace.SmeltingProgress;
                shadow.HeatLevel = furnace.HeatLevel;
                shadow.FuelRemaining = furnace.FireTimeRemaining;
            }
            else
            {
                shadow.IsLit = false;
                shadow.Progress = 0f;
                shadow.HeatLevel = 0f;
                shadow.FuelRemaining = 0f;
            }
            shadow.LastContinuousSyncTime = now;
        }

        private bool IsWithinPeerOrHostRadius(Point3 point, float maxDist)
        {
            return IsWithinPlayerRadius(point.X, point.Y, point.Z, maxDist);
        }

        private bool IsWithinSpecificPeerReach(byte playerId, Point3 point, float maxDist)
        {
            Vector3 target = new(point.X + 0.5f, point.Y + 0.5f, point.Z + 0.5f);
            if (m_puppets.TryGetValue(playerId, out RemotePlayerPuppet puppet) && puppet?.Body != null)
            {
                return Vector3.DistanceSquared(puppet.Body.Position, target) <= maxDist * maxDist;
            }
            return IsWithinPlayerRadius(point.X, point.Y, point.Z, 128f);
        }

        /// <summary>
        /// Main per-frame entry point for Packet 0x10 container and sign synchronization.
        /// </summary>
        private void TickAuthoritativeContainers(float dt)
        {
            EnsureClientFurnacesParked();

            if (!IsRoomActive)
            {
                if (m_hostContainerShadows.Count > 0 || m_clientContainerShadows.Count > 0
                    || m_hostSignShadows.Count > 0 || m_clientSignShadows.Count > 0)
                {
                    ResetContainersState();
                }
                return;
            }

            if (IsHost)
            {
                HandleIncomingHostContainerEvents();
                TickHostContainerAndSignBroadcasts();
            }
            else
            {
                HandleIncomingClientContainerEvents();
                RetryDeferredClientContainerAndSignSyncs();
                TickClientOpenContainerAndSignCapture();
            }
        }

        // =========================================================================================
        // HOST AUTHORITATIVE PIPELINE
        // =========================================================================================

        /// <summary>
        /// Called on the Host when a Client puppet spawns (join/reconnect): sends unicast FullSync
        /// snapshots of non-empty containers, active furnaces, and written signs within 96m (capped
        /// at 128 entities ordered by proximity).
        /// </summary>
        internal void SendContainersSnapshotToPeer(byte peerId, Vector3 peerPos)
        {
            if (!IsHost || !IsRoomActive || peerId == 0 || peerId > 7) return;

            float maxDistSq = ContainerSyncRadiusMetres * ContainerSyncRadiusMetres;
            m_hostContainerSnapScratch.Clear();

            if (m_subsystemBlockEntities?.m_blockEntities != null)
            {
                foreach (KeyValuePair<Point3, ComponentBlockEntity> kv in m_subsystemBlockEntities.m_blockEntities)
                {
                    ComponentBlockEntity be = kv.Value;
                    if (!TryResolveContainer(be, out ContainerEntityType entityType, out ComponentInventoryBase inv, out ComponentFurnace furnace))
                    {
                        continue;
                    }
                    if (!IsContainerNonEmptyOrActive(inv, furnace)) continue;

                    Vector3 pos = new(kv.Key.X + 0.5f, kv.Key.Y + 0.5f, kv.Key.Z + 0.5f);
                    float distSq = Vector3.DistanceSquared(pos, peerPos);
                    if (distSq <= maxDistSq)
                    {
                        m_hostContainerSnapScratch.Add((distSq, kv.Key, entityType));
                    }
                }
            }

            if (m_subsystemSignBlockBehavior?.m_textsByPoint != null)
            {
                foreach (KeyValuePair<Point3, SubsystemSignBlockBehavior.TextData> kv in m_subsystemSignBlockBehavior.m_textsByPoint)
                {
                    if (!IsSignNonEmpty(kv.Value)) continue;
                    Vector3 pos = new(kv.Key.X + 0.5f, kv.Key.Y + 0.5f, kv.Key.Z + 0.5f);
                    float distSq = Vector3.DistanceSquared(pos, peerPos);
                    if (distSq <= maxDistSq)
                    {
                        m_hostContainerSnapScratch.Add((distSq, kv.Key, ContainerEntityType.Sign));
                    }
                }
            }

            if (m_hostContainerSnapScratch.Count == 0) return;

            m_hostContainerSnapScratch.Sort(static (a, b) => a.distSq.CompareTo(b.distSq));
            int limit = Math.Min(m_hostContainerSnapScratch.Count, ContainerSnapshotMaxEntities);
            int sent = 0;

            for (int i = 0; i < limit; i++)
            {
                var entry = m_hostContainerSnapScratch[i];
                if (entry.type == ContainerEntityType.Sign)
                {
                    if (m_subsystemSignBlockBehavior != null
                        && m_subsystemSignBlockBehavior.m_textsByPoint.TryGetValue(entry.point, out SubsystemSignBlockBehavior.TextData td))
                    {
                        string joined = JoinSignLines(td.Lines);
                        int colors = PackSignColors(td.Colors);
                        ContainerSyncFFI pkt = BuildSignSyncPacket(
                            ContainerAction.FullSync,
                            entry.point,
                            joined,
                            colors,
                            peerId,
                            ContainerSyncFlags.IsSnapshot);
                        if (EmitContainerSync(in pkt)) sent++;
                    }
                }
                else
                {
                    ComponentBlockEntity be = m_subsystemBlockEntities?.GetBlockEntity(entry.point);
                    if (TryResolveContainer(be, out ContainerEntityType entityType, out ComponentInventoryBase inv, out ComponentFurnace furnace))
                    {
                        ContainerSyncFFI pkt = BuildContainerFullSyncPacket(
                            entry.point,
                            entityType,
                            be,
                            inv,
                            furnace,
                            peerId,
                            ContainerSyncFlags.IsSnapshot);
                        if (EmitContainerSync(in pkt)) sent++;
                    }
                }
            }

            m_hostContainerSnapScratch.Clear();
            if (sent > 0)
            {
                Log.Information($"[SC2-NetCore] Sent {sent} authoritative 0x10 container/sign snapshot(s) to Client {peerId}.");
            }
        }

        private void HandleIncomingHostContainerEvents()
        {
            int rounds = 0;
            int polled;
            do
            {
                polled = NativeBridge.PollContainerSync(m_containerSyncBuffer);
                for (int i = 0; i < polled; i++)
                {
                    ref readonly ContainerSyncFFI ev = ref m_containerSyncBuffer[i];
                    m_cont10Rx++;
                    try
                    {
                        switch ((ContainerAction)ev.Action)
                        {
                            case ContainerAction.SlotDeltaRequest:
                                HandleHostSlotDeltaRequest(in ev);
                                break;
                            case ContainerAction.OpenQuery:
                                HandleHostOpenQuery(in ev);
                                break;
                            case ContainerAction.SignEditRequest:
                                HandleHostSignEditRequest(in ev);
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[SC2-NetCore] Host 0x10 event (action={ev.Action}, type={ev.EntityType}, pos={ev.X},{ev.Y},{ev.Z}) failed: {ex.Message}");
                    }
                }
                rounds++;
            }
            while (polled == m_containerSyncBuffer.Length && rounds < ContainerPollMaxRounds);
        }

        private void HandleHostOpenQuery(in ContainerSyncFFI ev)
        {
            if (ev.PlayerId == 0 || ev.PlayerId > 7) return;
            if ((uint)ev.Y >= WorldHeightCells) return;

            Point3 point = new(ev.X, ev.Y, ev.Z);
            if (!IsWithinSpecificPeerReach(ev.PlayerId, point, HostOpenQueryMaxDistance)) return;

            if ((ContainerEntityType)ev.EntityType == ContainerEntityType.Sign)
            {
                if (m_subsystemSignBlockBehavior != null
                    && m_subsystemSignBlockBehavior.m_textsByPoint.TryGetValue(point, out SubsystemSignBlockBehavior.TextData td))
                {
                    ContainerSyncFFI reply = BuildSignSyncPacket(
                        ContainerAction.FullSync,
                        point,
                        JoinSignLines(td.Lines),
                        PackSignColors(td.Colors),
                        ev.PlayerId,
                        ContainerSyncFlags.None);
                    EmitContainerSync(in reply);
                }
                return;
            }

            ComponentBlockEntity be = m_subsystemBlockEntities?.GetBlockEntity(point);
            if (!TryResolveContainer(be, out ContainerEntityType entityType, out ComponentInventoryBase inv, out ComponentFurnace furnace))
            {
                return;
            }

            ContainerSyncFFI full = BuildContainerFullSyncPacket(
                point,
                entityType,
                be,
                inv,
                furnace,
                ev.PlayerId,
                ContainerSyncFlags.None);
            EmitContainerSync(in full);
        }

        private unsafe void HandleHostSlotDeltaRequest(in ContainerSyncFFI ev)
        {
            if (ev.PlayerId == 0 || ev.PlayerId > 7) return;
            if ((uint)ev.Y >= WorldHeightCells) return;

            Point3 point = new(ev.X, ev.Y, ev.Z);
            if (!IsWithinSpecificPeerReach(ev.PlayerId, point, HostContainerInteractMaxDistance)) return;

            ComponentBlockEntity be = m_subsystemBlockEntities?.GetBlockEntity(point);
            if (!TryResolveContainer(be, out ContainerEntityType entityType, out ComponentInventoryBase inv, out ComponentFurnace furnace))
            {
                return;
            }

            int slotIndex = ev.OpSlot;
            int maxSlots = Math.Min(inv.SlotsCount, MaxSyncedContainerSlots);
            if (slotIndex < 0 || slotIndex >= maxSlots || inv.m_slots == null || slotIndex >= inv.m_slots.Count)
            {
                return;
            }

            int expectedOldCount = Math.Max(0, ev.SlotCounts[0]);
            int expectedOldValue = expectedOldCount > 0 ? ev.SlotValues[0] : 0;
            int newCount = ev.SlotCounts[1];
            int newValue = newCount > 0 ? ev.SlotValues[1] : 0;

            int curCount = inv.GetSlotCount(slotIndex);
            int curValue = curCount > 0 ? inv.GetSlotValue(slotIndex) : 0;

            bool validRequest = newCount >= 0 && newCount <= 999;
            if (validRequest && newCount > 0)
            {
                int contents = Terrain.ExtractContents(newValue);
                if (contents <= 0 || contents >= BlocksManager.Blocks.Length)
                {
                    validRequest = false;
                }
                else
                {
                    // Allow reducing an existing stack even in Furnace Result/Remains slots whose
                    // GetSlotCapacity returns 0; otherwise enforce GetSlotCapacity strictly.
                    bool isPureTakeFromSameItem = (newValue == curValue) && (newCount <= curCount);
                    if (!isPureTakeFromSameItem)
                    {
                        int cap = inv.GetSlotCapacity(slotIndex, newValue);
                        if (cap <= 0 || newCount > cap)
                        {
                            validRequest = false;
                        }
                    }
                }
            }

            bool casMatches = validRequest
                && curCount == expectedOldCount
                && (curCount == 0 || curValue == expectedOldValue);

            if (casMatches)
            {
                // Apply atomically to the Host's authoritative container slot.
                inv.m_slots[slotIndex].Value = newCount > 0 ? newValue : 0;
                inv.m_slots[slotIndex].Count = newCount;
                if (furnace != null)
                {
                    furnace.m_updateSmeltingRecipe = true;
                }

                // Refresh Host shadow and broadcast authoritative FullSync to the whole room.
                double now = Time.FrameStartTime;
                if (!m_hostContainerShadows.TryGetValue(point, out ContainerShadow shadow))
                {
                    shadow = new ContainerShadow();
                    m_hostContainerShadows[point] = shadow;
                }
                byte modeByte = entityType == ContainerEntityType.Dispenser ? ReadDispenserModeByte(be) : (byte)0;
                CopyContainerToShadow(shadow, entityType, inv, furnace, modeByte, now);

                ContainerSyncFFI bcast = BuildContainerFullSyncPacket(
                    point,
                    entityType,
                    be,
                    inv,
                    furnace,
                    targetPlayerId: 0,
                    extraFlags: ContainerSyncFlags.None);
                EmitContainerSync(in bcast);
            }
            else
            {
                // Concurrent conflict or invalid delta: reject and force-revert ONLY the requester.
                ContainerSyncFFI revert = BuildContainerFullSyncPacket(
                    point,
                    entityType,
                    be,
                    inv,
                    furnace,
                    targetPlayerId: ev.PlayerId,
                    extraFlags: ContainerSyncFlags.ForceRevert,
                    opSlotOverride: (byte)slotIndex);
                EmitContainerSync(in revert);
                Log.Information($"[SC2-NetCore] Host 0x10 CAS conflict at ({point.X},{point.Y},{point.Z}) slot={slotIndex} from Client {ev.PlayerId}: sent ForceRevert (cur={curValue}x{curCount}, exp={expectedOldValue}x{expectedOldCount}).");
            }
        }

        private void HandleHostSignEditRequest(in ContainerSyncFFI ev)
        {
            if (ev.PlayerId == 0 || ev.PlayerId > 7) return;
            if ((uint)ev.Y >= WorldHeightCells || m_subsystemSignBlockBehavior == null || m_subsystemTerrain?.Terrain == null) return;

            Point3 point = new(ev.X, ev.Y, ev.Z);
            if (!IsWithinSpecificPeerReach(ev.PlayerId, point, HostContainerInteractMaxDistance)) return;

            int cellVal = m_subsystemTerrain.Terrain.GetCellValue(point.X, point.Y, point.Z);
            int contents = Terrain.ExtractContents(cellVal);
            if (contents <= 0 || contents >= BlocksManager.Blocks.Length || BlocksManager.Blocks[contents] is not SignBlock)
            {
                return;
            }

            DecodeSignPacket(in ev, out string joinedText, out int packedColors);
            string[] lines = SplitSignLines(joinedText);
            Color[] colors = UnpackSignColors(packedColors);

            m_subsystemSignBlockBehavior.SetSignData(point, lines, colors, string.Empty, null);
            m_hostSignShadows[point] = new SignShadow { JoinedText = joinedText, PackedColors = packedColors };

            ContainerSyncFFI bcast = BuildSignSyncPacket(
                ContainerAction.FullSync,
                point,
                joinedText,
                packedColors,
                playerId: 0,
                flags: ContainerSyncFlags.None);
            EmitContainerSync(in bcast);
        }

        private void TickHostContainerAndSignBroadcasts()
        {
            double now = Time.FrameStartTime;

            // 1. Scan active BlockEntities (Chests, Furnaces, Dispensers) within 96m.
            if (m_subsystemBlockEntities?.m_blockEntities != null)
            {
                var entities = m_subsystemBlockEntities.m_blockEntities;

                if (m_hostContainerShadows.Count > 0)
                {
                    m_staleContainerPointsScratch.Clear();
                    foreach (Point3 p in m_hostContainerShadows.Keys)
                    {
                        if (!entities.ContainsKey(p)) m_staleContainerPointsScratch.Add(p);
                    }
                    for (int i = 0; i < m_staleContainerPointsScratch.Count; i++)
                    {
                        m_hostContainerShadows.Remove(m_staleContainerPointsScratch[i]);
                    }
                    m_staleContainerPointsScratch.Clear();
                }

                foreach (KeyValuePair<Point3, ComponentBlockEntity> kv in entities)
                {
                    Point3 point = kv.Key;
                    if (!IsWithinPeerOrHostRadius(point, ContainerSyncRadiusMetres)) continue;

                    ComponentBlockEntity be = kv.Value;
                    if (!TryResolveContainer(be, out ContainerEntityType entityType, out ComponentInventoryBase inv, out ComponentFurnace furnace))
                    {
                        continue;
                    }

                    byte modeByte = entityType == ContainerEntityType.Dispenser ? ReadDispenserModeByte(be) : (byte)0;
                    int slotCount = Math.Min(inv.SlotsCount, MaxSyncedContainerSlots);
                    bool isLit = furnace != null && furnace.HeatLevel > 0f;

                    if (!m_hostContainerShadows.TryGetValue(point, out ContainerShadow shadow))
                    {
                        shadow = new ContainerShadow();
                        CopyContainerToShadow(shadow, entityType, inv, furnace, modeByte, now);
                        m_hostContainerShadows[point] = shadow;

                        // If a newly discovered container already has items or heat, sync it immediately.
                        if (IsContainerNonEmptyOrActive(inv, furnace) && m_puppets.Count > 0)
                        {
                            ContainerSyncFFI full = BuildContainerFullSyncPacket(
                                point, entityType, be, inv, furnace, 0, ContainerSyncFlags.None);
                            EmitContainerSync(in full);
                        }
                        continue;
                    }

                    bool discreteChanged = shadow.EntityType != entityType
                        || shadow.SlotCount != slotCount
                        || shadow.ModeByte != modeByte
                        || shadow.IsLit != isLit;

                    if (!discreteChanged)
                    {
                        for (int i = 0; i < slotCount; i++)
                        {
                            int c = inv.GetSlotCount(i);
                            int v = c > 0 ? inv.GetSlotValue(i) : 0;
                            if (shadow.Counts[i] != c || shadow.Values[i] != v)
                            {
                                discreteChanged = true;
                                break;
                            }
                        }
                    }

                    bool continuousChanged = false;
                    if (!discreteChanged && furnace != null
                        && (now - shadow.LastContinuousSyncTime) >= HostFurnaceProgressIntervalSeconds)
                    {
                        if (MathF.Abs(furnace.SmeltingProgress - shadow.Progress) > 0.01f
                            || MathF.Abs(furnace.HeatLevel - shadow.HeatLevel) > 0.5f
                            || MathF.Abs(furnace.FireTimeRemaining - shadow.FuelRemaining) > 0.25f)
                        {
                            continuousChanged = true;
                        }
                    }

                    if (discreteChanged || continuousChanged)
                    {
                        CopyContainerToShadow(shadow, entityType, inv, furnace, modeByte, now);
                        if (m_puppets.Count > 0)
                        {
                            ContainerSyncFFI full = BuildContainerFullSyncPacket(
                                point, entityType, be, inv, furnace, 0, ContainerSyncFlags.None);
                            EmitContainerSync(in full);
                        }
                    }
                }
            }

            // 2. Scan active Signs within 96m.
            if (m_subsystemSignBlockBehavior?.m_textsByPoint != null)
            {
                var texts = m_subsystemSignBlockBehavior.m_textsByPoint;

                if (m_hostSignShadows.Count > 0)
                {
                    m_staleContainerPointsScratch.Clear();
                    foreach (Point3 p in m_hostSignShadows.Keys)
                    {
                        if (!texts.ContainsKey(p)) m_staleContainerPointsScratch.Add(p);
                    }
                    for (int i = 0; i < m_staleContainerPointsScratch.Count; i++)
                    {
                        m_hostSignShadows.Remove(m_staleContainerPointsScratch[i]);
                    }
                    m_staleContainerPointsScratch.Clear();
                }

                foreach (KeyValuePair<Point3, SubsystemSignBlockBehavior.TextData> kv in texts)
                {
                    Point3 point = kv.Key;
                    if (!IsWithinPeerOrHostRadius(point, ContainerSyncRadiusMetres)) continue;

                    string joined = JoinSignLines(kv.Value.Lines);
                    int packedColors = PackSignColors(kv.Value.Colors);

                    bool changed = !m_hostSignShadows.TryGetValue(point, out SignShadow prev)
                        || prev.JoinedText != joined
                        || prev.PackedColors != packedColors;

                    if (changed)
                    {
                        m_hostSignShadows[point] = new SignShadow { JoinedText = joined, PackedColors = packedColors };
                        if (m_puppets.Count > 0)
                        {
                            ContainerSyncFFI full = BuildSignSyncPacket(
                                ContainerAction.FullSync, point, joined, packedColors, 0, ContainerSyncFlags.None);
                            EmitContainerSync(in full);
                        }
                    }
                }
            }
        }

        // =========================================================================================
        // CLIENT PASSIVE REPLICA & OPTIMISTIC CAS PIPELINE
        // =========================================================================================

        private void HandleIncomingClientContainerEvents()
        {
            int rounds = 0;
            int polled;
            do
            {
                polled = NativeBridge.PollContainerSync(m_containerSyncBuffer);
                for (int i = 0; i < polled; i++)
                {
                    ref readonly ContainerSyncFFI ev = ref m_containerSyncBuffer[i];
                    m_cont10Rx++;
                    try
                    {
                        if ((ContainerAction)ev.Action == ContainerAction.FullSync)
                        {
                            ApplyClientFullSync(in ev);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[SC2-NetCore] Client 0x10 FullSync apply (type={ev.EntityType}, pos={ev.X},{ev.Y},{ev.Z}) failed: {ex.Message}");
                    }
                }
                rounds++;
            }
            while (polled == m_containerSyncBuffer.Length && rounds < ContainerPollMaxRounds);
        }

        private void ApplyClientFullSync(in ContainerSyncFFI ev)
        {
            if ((uint)ev.Y >= WorldHeightCells) return;
            Point3 point = new(ev.X, ev.Y, ev.Z);

            if ((ContainerEntityType)ev.EntityType == ContainerEntityType.Sign)
            {
                if (!TryApplyClientSignFullSync(point, in ev))
                {
                    m_clientDeferredSignSyncs[point] = ev;
                }
                return;
            }

            if (!TryApplyClientContainerFullSync(point, in ev))
            {
                m_clientDeferredContainerSyncs[point] = ev;
            }
        }

        private bool TryApplyClientSignFullSync(Point3 point, in ContainerSyncFFI ev)
        {
            if (m_subsystemSignBlockBehavior == null || m_subsystemTerrain?.Terrain == null) return false;

            TerrainChunk chunk = m_subsystemTerrain.Terrain.GetChunkAtCoords(point.X >> 4, point.Z >> 4);
            if (!IsChunkReadyForInjection(chunk)) return false;

            int cellVal = m_subsystemTerrain.Terrain.GetCellValue(point.X, point.Y, point.Z);
            int contents = Terrain.ExtractContents(cellVal);
            if (contents <= 0 || contents >= BlocksManager.Blocks.Length || BlocksManager.Blocks[contents] is not SignBlock)
            {
                return false;
            }

            DecodeSignPacket(in ev, out string joinedText, out int packedColors);
            string[] lines = SplitSignLines(joinedText);
            Color[] colors = UnpackSignColors(packedColors);

            m_subsystemSignBlockBehavior.SetSignData(point, lines, colors, string.Empty, null);
            m_clientSignShadows[point] = new SignShadow { JoinedText = joinedText, PackedColors = packedColors };
            return true;
        }

        private unsafe bool TryApplyClientContainerFullSync(Point3 point, in ContainerSyncFFI ev)
        {
            ComponentBlockEntity be = m_subsystemBlockEntities?.GetBlockEntity(point);
            if (!TryResolveContainer(be, out ContainerEntityType entityType, out ComponentInventoryBase inv, out ComponentFurnace furnace))
            {
                return false;
            }

            if (inv.m_slots == null) return false;

            double now = Time.FrameStartTime;
            bool forceRevert = (ev.Flags & (byte)ContainerSyncFlags.ForceRevert) != 0;

            if (forceRevert)
            {
                int conflictSlot = ev.OpSlot;
                if (m_clientPendingSlotOps.TryGetValue((point, conflictSlot), out ClientPendingSlotOp pendingOp))
                {
                    m_clientPendingSlotOps.Remove((point, conflictSlot));
                    RevertClientInventoryAfterConflict(in pendingOp);
                }
            }

            int slotCount = Math.Min(Math.Min((int)ev.SlotCount, inv.m_slots.Count), MaxSyncedContainerSlots);
            if (!m_clientContainerShadows.TryGetValue(point, out ContainerShadow shadow))
            {
                shadow = new ContainerShadow();
                m_clientContainerShadows[point] = shadow;
            }
            shadow.EntityType = entityType;
            shadow.SlotCount = slotCount;

            for (int i = 0; i < slotCount; i++)
            {
                int hostCount = Math.Max(0, ev.SlotCounts[i]);
                int hostVal = hostCount > 0 ? ev.SlotValues[i] : 0;

                if (!forceRevert && m_clientPendingSlotOps.TryGetValue((point, i), out ClientPendingSlotOp pending))
                {
                    if (pending.NewCount == hostCount && (hostCount == 0 || pending.NewValue == hostVal))
                    {
                        // Host confirmed our optimistic delta.
                        m_clientPendingSlotOps.Remove((point, i));
                    }
                    else if ((now - pending.SentTime) < ClientPendingSlotOpGraceSeconds)
                    {
                        // Stale periodic Host FullSync sent before our SlotDeltaRequest reached Host:
                        // keep optimistic slot briefly until Host confirms or ForceReverts.
                        continue;
                    }
                    else
                    {
                        m_clientPendingSlotOps.Remove((point, i));
                    }
                }

                inv.m_slots[i].Value = hostVal;
                inv.m_slots[i].Count = hostCount;
                shadow.Values[i] = hostVal;
                shadow.Counts[i] = hostCount;
            }

            if (entityType == ContainerEntityType.Furnace && furnace != null)
            {
                if (m_subsystemTerrain?.Terrain != null)
                {
                    TerrainChunk furnaceChunk = m_subsystemTerrain.Terrain.GetChunkAtCoords(point.X >> 4, point.Z >> 4);
                    if (!IsChunkReadyForInjection(furnaceChunk))
                    {
                        return false;
                    }
                }

                bool isLit = (ev.Flags & (byte)ContainerSyncFlags.IsLit) != 0 || ev.HeatLevel > 0f;
                furnace.m_smeltingProgress = float.IsFinite(ev.Progress) ? Math.Clamp(ev.Progress, 0f, 1f) : 0f;
                furnace.m_heatLevel = float.IsFinite(ev.HeatLevel) ? MathF.Max(0f, ev.HeatLevel) : 0f;
                furnace.m_fireTimeRemaining = float.IsFinite(ev.FuelRemaining) ? MathF.Max(0f, ev.FuelRemaining) : 0f;
                shadow.IsLit = isLit;
                shadow.Progress = furnace.m_smeltingProgress;
                shadow.HeatLevel = furnace.m_heatLevel;
                shadow.FuelRemaining = furnace.m_fireTimeRemaining;

                SyncClientFurnaceVisuals(point, be, furnace, isLit, forceUnpauseUpdater: false);
            }
            else if (entityType == ContainerEntityType.Dispenser && m_subsystemTerrain?.Terrain != null)
            {
                shadow.ModeByte = ev.OpSlot;
                int curCell = m_subsystemTerrain.Terrain.GetCellValue(point.X, point.Y, point.Z);
                if (Terrain.ExtractContents(curCell) == DispenserBlock.Index)
                {
                    int data = Terrain.ExtractData(curCell);
                    DispenserBlock.Mode targetMode = (ev.OpSlot & 0x01) != 0
                        ? DispenserBlock.Mode.Shoot
                        : DispenserBlock.Mode.Dispense;
                    bool targetAccepts = (ev.OpSlot & 0x02) != 0;
                    int nextData = DispenserBlock.SetAcceptsDrops(DispenserBlock.SetMode(data, targetMode), targetAccepts);
                    if (nextData != data)
                    {
                        s_terrainApplyDepth++;
                        try
                        {
                            m_subsystemTerrain.ChangeCell(point.X, point.Y, point.Z, Terrain.ReplaceData(curCell, nextData), true);
                        }
                        finally
                        {
                            s_terrainApplyDepth--;
                        }
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// Called from ApplyRemoteBlockChange (0x02) on a connected Client when the Host toggles a
        /// furnace between FurnaceBlock (64) and LitFurnaceBlock (65), ensuring fire particles,
        /// ComponentBlockEntity.m_blockValue, and lighting update immediately even ahead of 0x10.
        /// </summary>
        internal void SyncClientFurnaceVisualsFromBlockChange(int x, int y, int z, bool isLit)
        {
            if (!IsRoomActive || IsHost || (uint)y >= WorldHeightCells) return;

            Point3 point = new(x, y, z);
            ComponentBlockEntity be = m_subsystemBlockEntities?.GetBlockEntity(point);
            ComponentFurnace furnace = be?.Entity?.FindComponent<ComponentFurnace>();
            SyncClientFurnaceVisuals(point, be, furnace, isLit, forceUnpauseUpdater: true);
        }

        /// <summary>
        /// Mirrors vanilla ComponentFurnace.Update world visuals on a Client without unparking
        /// ComponentFurnace from SubsystemUpdate:
        /// - Adds/removes ComponentFurnace.m_fireParticleSystem in SubsystemParticles at
        ///   Position + (0.5, 0.2, 0.5) (verified in Survivalcraft.dll IL: SubsystemFurnaceBlockBehavior
        ///   AddFire/RemoveFire are empty stubs; ComponentFurnace owns the furnace mouth flames).
        /// - Applies FurnaceBlock (64) &lt;-&gt; LitFurnaceBlock (65) preserving rotation Data via
        ///   ChangeCell under s_terrainApplyDepth, keeps ComponentBlockEntity.m_blockValue aligned,
        ///   and wakes TerrainUpdater for immediate light/mesh recalculation.
        /// </summary>
        private void SyncClientFurnaceVisuals(Point3 point, ComponentBlockEntity be, ComponentFurnace furnace, bool isLit, bool forceUnpauseUpdater)
        {
            if (!IsRoomActive || IsHost || (uint)point.Y >= WorldHeightCells) return;

            EnsureClientFurnacesParked();

            if (furnace?.m_fireParticleSystem != null && furnace.m_subsystemParticles != null)
            {
                Vector3 anchorPos = be != null
                    ? be.Position
                    : new Vector3(point.X, point.Y, point.Z);
                furnace.m_fireParticleSystem.m_position = anchorPos + new Vector3(0.5f, 0.2f, 0.5f);

                if (isLit)
                {
                    if (!furnace.m_subsystemParticles.ContainsParticleSystem(furnace.m_fireParticleSystem))
                    {
                        furnace.m_subsystemParticles.AddParticleSystem(furnace.m_fireParticleSystem, false);
                    }
                }
                else
                {
                    if (furnace.m_subsystemParticles.ContainsParticleSystem(furnace.m_fireParticleSystem))
                    {
                        furnace.m_subsystemParticles.RemoveParticleSystem(furnace.m_fireParticleSystem, false);
                    }
                }
            }

            Terrain terrain = m_subsystemTerrain?.Terrain;
            if (terrain == null) return;

            int curCell = terrain.GetCellValue(point.X, point.Y, point.Z);
            int curContents = Terrain.ExtractContents(curCell);
            int targetContents = isLit ? LitFurnaceBlock.Index : FurnaceBlock.Index;
            if (curContents != FurnaceBlock.Index && curContents != LitFurnaceBlock.Index) return;

            int nextCell = Terrain.ReplaceContents(curCell, targetContents);
            if (be != null)
            {
                be.m_blockValue = nextCell;
            }

            bool cellChanged = false;
            if (curContents != targetContents)
            {
                s_terrainApplyDepth++;
                try
                {
                    m_subsystemTerrain.ChangeCell(point.X, point.Y, point.Z, nextCell, true);
                    cellChanged = true;
                }
                finally
                {
                    s_terrainApplyDepth--;
                }
            }

            if (cellChanged || forceUnpauseUpdater)
            {
                m_subsystemTerrain.TerrainUpdater?.UnpauseUpdateThread();
            }
        }

        private void RevertClientInventoryAfterConflict(in ClientPendingSlotOp op)
        {
            ComponentPlayer localPlayer = GetLocalPlayerForPickables();
            IInventory playerInv = localPlayer?.ComponentMiner?.Inventory;
            if (playerInv == null) return;

            bool sameItem = op.OldValue == op.NewValue && op.OldCount > 0 && op.NewCount > 0;
            int removeVal = 0;
            int removeCount = 0;
            int refundVal = 0;
            int refundCount = 0;

            if (sameItem)
            {
                if (op.OldCount > op.NewCount)
                {
                    removeVal = op.OldValue;
                    removeCount = op.OldCount - op.NewCount;
                }
                else if (op.NewCount > op.OldCount)
                {
                    refundVal = op.NewValue;
                    refundCount = op.NewCount - op.OldCount;
                }
            }
            else
            {
                if (op.OldCount > 0)
                {
                    removeVal = op.OldValue;
                    removeCount = op.OldCount;
                }
                if (op.NewCount > 0)
                {
                    refundVal = op.NewValue;
                    refundCount = op.NewCount;
                }
            }

            // 1. Remove optimistically withdrawn items so concurrent pickup from container never duplicates.
            if (removeVal != 0 && removeCount > 0 && playerInv is not ComponentCreativeInventory)
            {
                int remaining = removeCount;
                for (int s = 0; s < playerInv.SlotsCount && remaining > 0; s++)
                {
                    if (playerInv.GetSlotCount(s) > 0 && playerInv.GetSlotValue(s) == removeVal)
                    {
                        int removed = playerInv.RemoveSlotItems(s, remaining);
                        remaining -= removed;
                    }
                }
            }

            // 2. Refund optimistically deposited items so concurrent conflict never destroys player items.
            if (refundVal != 0 && refundCount > 0 && playerInv is not ComponentCreativeInventory)
            {
                int unacquired = ComponentInventoryBase.AcquireItems(playerInv, refundVal, refundCount);
                if (unacquired > 0 && localPlayer?.ComponentBody != null)
                {
                    Vector3 dropPos = localPlayer.ComponentBody.Position + new Vector3(0f, 1.0f, 0f);
                    EmitPickableEvent(new PickableEventFFI
                    {
                        Action = (byte)PickableAction.DropRequest,
                        PlayerId = LocalPlayerId,
                        Flags = 0,
                        Reserved = 0,
                        NetId = 0,
                        ItemValue = refundVal,
                        ItemCount = unacquired,
                        X = dropPos.X,
                        Y = dropPos.Y,
                        Z = dropPos.Z,
                        VX = 0f,
                        VY = 0.2f,
                        VZ = 0f
                    });
                }
            }

            localPlayer?.ComponentGui?.DisplaySmallMessage("Contenedor actualizado por otro jugador.", Color.Orange, false, false);
        }

        private void RetryDeferredClientContainerAndSignSyncs()
        {
            if (m_clientDeferredContainerSyncs.Count > 0)
            {
                m_staleContainerPointsScratch.Clear();
                foreach (KeyValuePair<Point3, ContainerSyncFFI> kv in m_clientDeferredContainerSyncs)
                {
                    if (TryApplyClientContainerFullSync(kv.Key, kv.Value))
                    {
                        m_staleContainerPointsScratch.Add(kv.Key);
                    }
                }
                for (int i = 0; i < m_staleContainerPointsScratch.Count; i++)
                {
                    m_clientDeferredContainerSyncs.Remove(m_staleContainerPointsScratch[i]);
                }
                m_staleContainerPointsScratch.Clear();
            }

            if (m_clientDeferredSignSyncs.Count > 0)
            {
                m_staleContainerPointsScratch.Clear();
                foreach (KeyValuePair<Point3, ContainerSyncFFI> kv in m_clientDeferredSignSyncs)
                {
                    if (TryApplyClientSignFullSync(kv.Key, kv.Value))
                    {
                        m_staleContainerPointsScratch.Add(kv.Key);
                    }
                }
                for (int i = 0; i < m_staleContainerPointsScratch.Count; i++)
                {
                    m_clientDeferredSignSyncs.Remove(m_staleContainerPointsScratch[i]);
                }
                m_staleContainerPointsScratch.Clear();
            }
        }

        private unsafe void TickClientOpenContainerAndSignCapture()
        {
            double now = Time.FrameStartTime;

            // Prune expired pending slot ops.
            if (m_clientPendingSlotOps.Count > 0)
            {
                m_expiredSlotOpsScratch.Clear();
                foreach (var kv in m_clientPendingSlotOps)
                {
                    if ((now - kv.Value.SentTime) > ClientPendingSlotOpExpireSeconds)
                    {
                        m_expiredSlotOpsScratch.Add(kv.Key);
                    }
                }
                for (int i = 0; i < m_expiredSlotOpsScratch.Count; i++)
                {
                    m_clientPendingSlotOps.Remove(m_expiredSlotOpsScratch[i]);
                }
                m_expiredSlotOpsScratch.Clear();
            }

            ComponentPlayer localPlayer = GetLocalPlayerForPickables();
            Widget modal = localPlayer?.ComponentGui?.ModalPanelWidget;

            ComponentBlockEntity openBlockEntity = null;
            ContainerEntityType openType = 0;
            ComponentInventoryBase openInv = null;
            ComponentFurnace openFurnace = null;

            if (modal is ChestWidget cw && cw.m_componentChest != null)
            {
                openBlockEntity = cw.m_componentChest.Entity?.FindComponent<ComponentBlockEntity>();
                openType = ContainerEntityType.Chest;
                openInv = cw.m_componentChest;
            }
            else if (modal is FurnaceWidget fw && fw.m_componentFurnace != null)
            {
                openBlockEntity = fw.m_componentFurnace.m_componentBlockEntity;
                openType = ContainerEntityType.Furnace;
                openInv = fw.m_componentFurnace;
                openFurnace = fw.m_componentFurnace;
            }
            else if (modal is DispenserWidget dw && dw.m_componentDispenser != null)
            {
                openBlockEntity = dw.m_componentBlockEntity ?? dw.m_componentDispenser.m_componentBlockEntity;
                openType = ContainerEntityType.Dispenser;
                openInv = dw.m_componentDispenser;
            }

            // Detect container open transition -> send OpenQuery (3) for fresh authoritative state.
            if (!ReferenceEquals(modal, m_clientLastModalWidget))
            {
                m_clientLastModalWidget = modal;
                if (openBlockEntity != null && openInv != null)
                {
                    Point3 openPoint = openBlockEntity.Coordinates;
                    m_clientActiveOpenPoint = openPoint;

                    if (!m_clientContainerShadows.ContainsKey(openPoint))
                    {
                        ContainerShadow initShadow = new();
                        byte modeByte = openType == ContainerEntityType.Dispenser ? ReadDispenserModeByte(openBlockEntity) : (byte)0;
                        CopyContainerToShadow(initShadow, openType, openInv, openFurnace, modeByte, now);
                        m_clientContainerShadows[openPoint] = initShadow;
                    }

                    EmitContainerSync(new ContainerSyncFFI
                    {
                        Action = (byte)ContainerAction.OpenQuery,
                        EntityType = (byte)openType,
                        PlayerId = LocalPlayerId,
                        Flags = 0,
                        X = openPoint.X,
                        Y = openPoint.Y,
                        Z = openPoint.Z
                    });
                }
                else
                {
                    m_clientActiveOpenPoint = null;
                }
            }

            // Diff currently open container slots against shadow -> emit SlotDeltaRequest (2).
            if (openBlockEntity != null && openInv != null && s_isGameplayActive)
            {
                Point3 point = openBlockEntity.Coordinates;
                if (!m_clientContainerShadows.TryGetValue(point, out ContainerShadow shadow))
                {
                    shadow = new ContainerShadow();
                    byte modeByte = openType == ContainerEntityType.Dispenser ? ReadDispenserModeByte(openBlockEntity) : (byte)0;
                    CopyContainerToShadow(shadow, openType, openInv, openFurnace, modeByte, now);
                    m_clientContainerShadows[point] = shadow;
                }

                int slotCount = Math.Min(openInv.SlotsCount, MaxSyncedContainerSlots);
                for (int i = 0; i < slotCount; i++)
                {
                    int curCount = openInv.GetSlotCount(i);
                    int curVal = curCount > 0 ? openInv.GetSlotValue(i) : 0;
                    int prevCount = shadow.Counts[i];
                    int prevVal = prevCount > 0 ? shadow.Values[i] : 0;

                    if (curCount != prevCount || curVal != prevVal)
                    {
                        ContainerSyncFFI req = new()
                        {
                            Action = (byte)ContainerAction.SlotDeltaRequest,
                            EntityType = (byte)openType,
                            PlayerId = LocalPlayerId,
                            Flags = 0,
                            X = point.X,
                            Y = point.Y,
                            Z = point.Z,
                            SlotCount = (byte)slotCount,
                            OpSlot = (byte)i,
                            OpReserved = 0
                        };
                        req.SlotValues[0] = prevVal;
                        req.SlotCounts[0] = prevCount;
                        req.SlotValues[1] = curVal;
                        req.SlotCounts[1] = curCount;

                        shadow.Values[i] = curVal;
                        shadow.Counts[i] = curCount;
                        m_clientPendingSlotOps[(point, i)] = new ClientPendingSlotOp
                        {
                            OldValue = prevVal,
                            OldCount = prevCount,
                            NewValue = curVal,
                            NewCount = curCount,
                            SentTime = now
                        };

                        EmitContainerSync(in req);
                    }
                }
            }

            // Capture local Client sign edits (EditSignDialog -> SetSignData) within 12m.
            if (s_isGameplayActive && m_subsystemSignBlockBehavior?.m_textsByPoint != null && localPlayer?.ComponentBody != null)
            {
                Vector3 playerPos = localPlayer.ComponentBody.Position;
                float maxDistSq = HostContainerInteractMaxDistance * HostContainerInteractMaxDistance;

                foreach (KeyValuePair<Point3, SubsystemSignBlockBehavior.TextData> kv in m_subsystemSignBlockBehavior.m_textsByPoint)
                {
                    Point3 point = kv.Key;
                    Vector3 signPos = new(point.X + 0.5f, point.Y + 0.5f, point.Z + 0.5f);
                    if (Vector3.DistanceSquared(playerPos, signPos) > maxDistSq) continue;

                    string joined = JoinSignLines(kv.Value.Lines);
                    int packedColors = PackSignColors(kv.Value.Colors);

                    bool changed = !m_clientSignShadows.TryGetValue(point, out SignShadow prev)
                        || prev.JoinedText != joined
                        || prev.PackedColors != packedColors;

                    if (changed)
                    {
                        m_clientSignShadows[point] = new SignShadow { JoinedText = joined, PackedColors = packedColors };
                        ContainerSyncFFI signReq = BuildSignSyncPacket(
                            ContainerAction.SignEditRequest,
                            point,
                            joined,
                            packedColors,
                            LocalPlayerId,
                            ContainerSyncFlags.None);
                        EmitContainerSync(in signReq);
                    }
                }
            }
        }
    }
}
