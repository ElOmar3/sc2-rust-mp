using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Engine;

namespace Game
{
    public partial class SubsystemMultiplayerBridge
    {
        // Terrain::GetCellValueFast answers 0 for a chunk that is not loaded, but it forwards y to the
        // chunk verbatim, so a change the engine was about to reject as out of bounds would reach the
        // chunk array with our read first. The hook fires before ChangeCell's own IsCellValid check.
        private const uint WorldHeightCells = 256;

        // Saturation telemetry, reported as raw counts every 2.5 seconds and reset with them. Rejected
        // is the only observable of a dropped change - NativeBridge.PushBlockChange returns false when
        // the native try_send met a full queue - so a live session that shows Rejected climbing is
        // proof the wire and not the engine is what froze. Suppressed counts the pushes the no-op
        // filter removed, which is how the terrain-hook flood is measured rather than guessed at.
        private int m_blockPushed;
        private int m_blockPushRejected;
        private int m_blockPushSuppressed;
        private int m_blockApplied;

        // Re-entry depth of the remote-apply path, incremented for the whole span in which we write a
        // peer's blocks into our own terrain. SubsystemTerrain.ChangeCell fires the TerrainChangeCell
        // hook as its very first statement - before IsCellValid and before the oldValue == newValue
        // early return - and then calls block behaviors that can nest a second ChangeCell inside the
        // first, so this counts instead of toggling: a bool cleared by the inner change would let the
        // outer one re-push. A depth above zero means "this write came from the network", and the
        // change must never go back onto the wire.
        private static int s_terrainApplyDepth;

        // World-load emission gate. "World project loaded" is followed by ~2.5s in which the procedural
        // generator and the chunk light propagation fire TerrainChangeCell ~18000 times; those are not
        // player edits, but they saturate the bounded native queue (1024 block changes) and the overflow
        // silently drops the legitimate placements that come after them, desyncing which blocks are
        // broken. The gate stays shut across that window and only opens once gameplay has actually
        // settled: 2.0s of continuous simulation AND a live local player body. Reset to false on every
        // project load (see Load), so a fresh world always re-arms it.
        private static bool s_isGameplayActive = false;
        private float m_gameplayGateTimer = 0f;
        private const float GameplayGateDelaySeconds = 2.0f;

        // Autonomous-emission block. The load gate only covers the first seconds after "World project
        // loaded"; a Client that is still streaming chunks when its gate opens (its load runs longer than
        // the Host's) then fires TerrainChangeCell for every generated cell, which is what produced the
        // 11244-block / rejected=181 burst from Client to Host. Chunk generation, light propagation, water
        // flow, leaf decay and vegetation growth all reproduce deterministically from the Seed on every
        // machine, so none of it is worth a packet - and in a Host-authoritative model neither endpoint
        // should ever push it. The only change that belongs on the wire is one the local player caused by
        // digging or placing, and that is always within mining reach of the player's own body. This is the
        // filter that tells the two apart, for both roles: it keeps the Client's push at real edit volume
        // (a handful per second, rejected pinned at 0) and keeps the Host's session history to real builds.
        private const float LocalEditReachMetres = 12.0f;

        // SC-VoxelDB delta sync and direct TerrainChunk injection scratch buffers (Phase 9 / 10.2).
        // Chunks still in states 0..4 (NotLoaded..InvalidContents4) are actively being generated or
        // loaded by TerrainUpdater and would overwrite Cells, so incoming edits for unready chunks are
        // queued per chunk coordinate and deduplicated by packed local cell key until InvalidLight (5).
        private readonly BlockChangeFFI[] m_voxelDeltaBuffer = new BlockChangeFFI[256];
        private const int VoxelDeltaDrainMaxRounds = 16;
        private readonly Dictionary<Point2, Dictionary<int, int>> m_deferredChunkEdits = new();
        private readonly List<Point2> m_readyDeferredChunkKeysScratch = new();
        private readonly HashSet<TerrainChunk> m_touchedChunksScratch = new();

        // Periodic light WAL BufWriter flush while solo (pre-room) so edits reach OS page cache
        // even before saving or opening a room.
        private bool m_soloWalDirty;
        private float m_soloWalFlushTimer;
        private const float SoloWalFlushIntervalSeconds = 2.0f;

        // Per-frame remote block audio budget (Phase 10.5) & sliding-window remote break burst
        // detector (Phase 11.2): replaces per-frame counter reset with a 150 ms sliding window
        // (>= 4 breaks) so split UDP bursts never leak DestroyCell drops, plus explicit cascade
        // drop suppression during explosion crater ChangeCell replays.
        private int m_remoteBlockSoundsThisFrame;
        private readonly Queue<double> m_recentRemoteBreakTimes = new();
        private bool m_suppressRemoteExplosionDrops;
        private const int MaxRemoteBlockSoundsPerFrame = 4;
        private const double RemoteBreakBurstWindowSeconds = 0.15;
        private const int ExplosionBurstBreakThreshold = 4;
        private const float RemoteBlockPlaceMinDistance = 5f;
        private const float RemoteBlockBreakLoudness = 2f;
        private const float RemoteBlockBreakMinDistance = 5f * RemoteBlockBreakLoudness;

        // Per-frame remesh budget (Phase 10 Fix 4.1): queuing touched chunk coordinates and
        // downgrading at most MaxRemeshChunksPerFrame closest to the local player spreads
        // TerrainUpdater light/mesh rebuilds across frames without losing any cell injection.
        private readonly HashSet<Point2> m_pendingRemeshChunks = new();
        private readonly List<(long distSq, Point2 coords)> m_remeshSortScratch = new();
        private const int MaxRemeshChunksPerFrame = 4;

        // Preexisting-world Baseline Seed Diff (Phase 10.3 Option A):
        // Runs on solo/Host worlds using an isolated shadow Terrain + shadow SubsystemTerrain +
        // shadow ITerrainContentsGenerator (never mutating the active world). Compares every loaded
        // chunk in radius 3 (7x7 around Host and active puppets, extensible as players explore)
        // against its deterministic procedural baseline ignoring the 4-bit light nibble (0x3C00),
        // recording any preexisting player-built blocks or dug-out air (0) into SC-VoxelDB.
        private const int LightBitsMask = 0x3C00;
        private const int BaselineScanRadiusChunks = 3;
        private const int BaselineScanMaxChunksPerFrame = 2;
        private const double BaselineScanFrameBudgetMs = 10.0;
        private const float BaselineDiscoveryIntervalSeconds = 0.5f;
        private readonly HashSet<Point2> m_baselineScannedChunks = new();
        private readonly HashSet<Point2> m_baselineQueuedSet = new();
        private readonly List<Point2> m_baselinePendingQueue = new();
        private Terrain m_baselineShadowTerrain;
        private SubsystemTerrain m_baselineShadowSubTerrain;
        private ITerrainContentsGenerator m_baselineGenerator;
        private bool m_baselineGeneratorInitFailed;
        private float m_baselineDiscoveryTimer;
        private Point2? m_lastBaselineHostChunk;
        private int m_baselineTotalChunksScanned;
        private int m_baselineTotalCellsRecorded;

        // Phase 13.2: Tracks persisted FireBlock overrides loaded from SC-VoxelDB (world.scdb + world.wal)
        // grouped by chunk coordinate so that whenever those chunks are loaded on Host (or right before
        // sending a peer's 0x0D snapshot), any cell that is no longer FireBlock in live SubsystemTerrain
        // is overwritten in SC-VoxelDB with its true CellValue (purging legacy ghost fires from old sessions).
        private readonly Dictionary<Point2, List<Point3>> m_hostPendingFireSanitizeByChunk = new();
        private readonly List<Point2> m_fireSanitizeReadyChunksScratch = new();
        private bool m_voxelStoreInitialized;
        private string m_voxelStoreSystemPath = string.Empty;

        internal string EnsureHostVoxelStoreInitialized(bool resetBaselineForReopen)
        {
            if (IsRoomActive && !IsHost) return string.Empty;

            try
            {
                string systemPath = m_voxelStoreSystemPath;
                if (string.IsNullOrEmpty(systemPath))
                {
                    string worldDir = m_subsystemGameInfo?.DirectoryName;
                    if (!string.IsNullOrEmpty(worldDir))
                    {
                        try
                        {
                            systemPath = Engine.Storage.GetSystemPath(worldDir) ?? string.Empty;
                        }
                        catch
                        {
                            systemPath = string.Empty;
                        }
                    }

                    if (!IsDirectoryWritableForStore(systemPath))
                    {
                        string fallbackRoot = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                        if (string.IsNullOrEmpty(fallbackRoot))
                        {
                            fallbackRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                        }
                        if (!string.IsNullOrEmpty(fallbackRoot))
                        {
                            string worldTag = SanitizeStoreFolderName(m_subsystemGameInfo?.WorldSettings?.Name ?? worldDir ?? "world");
                            string fallbackDir = Path.Combine(fallbackRoot, "SC2NetCore", "worlds", worldTag);
                            if (IsDirectoryWritableForStore(fallbackDir))
                            {
                                Log.Warning($"[SC2-NetCore] World path '{systemPath}' not writable; using fallback store '{fallbackDir}'.");
                                systemPath = fallbackDir;
                            }
                        }
                    }
                }
                if (string.IsNullOrEmpty(systemPath)) return string.Empty;

                NativeBridge.VoxelGetStats(out uint existingSubchunks, out uint existingWalKb);
                bool needInit = !m_voxelStoreInitialized
                    || !string.Equals(m_voxelStoreSystemPath, systemPath, StringComparison.OrdinalIgnoreCase)
                    || (resetBaselineForReopen && existingSubchunks == 0 && existingWalKb == 0
                        && File.Exists(Path.Combine(systemPath, "world.scdb")));

                if (needInit)
                {
                    if (NativeBridge.VoxelInitStore(systemPath))
                    {
                        m_voxelStoreInitialized = true;
                        m_voxelStoreSystemPath = systemPath;
                        NativeBridge.VoxelGetStats(out uint loadedSubchunks, out uint loadedWalKb);
                        Log.Information($"[SC2-NetCore] SC-VoxelDB store initialized for '{systemPath}' (subchunks={loadedSubchunks}, wal_kb={loadedWalKb}, reopen={resetBaselineForReopen}).");
                        LoadPersistedFireCellsForSanitization(systemPath);
                    }
                    else
                    {
                        Log.Warning($"[SC2-NetCore] SC-VoxelDB store initialization returned false for '{systemPath}'.");
                    }
                }

                if (resetBaselineForReopen)
                {
                    // Re-scan nearby loaded chunks on room reopen so any snow/ice/terrain changes
                    // that occurred while Offline (or beyond 64m) are captured before Clients join.
                    m_baselineScannedChunks.Clear();
                    m_baselineQueuedSet.Clear();
                    m_baselinePendingQueue.Clear();
                    m_lastBaselineHostChunk = null;
                    m_baselineDiscoveryTimer = BaselineDiscoveryIntervalSeconds;
                }

                return systemPath;
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] SC-VoxelDB store initialization failed: {ex.Message}");
                return string.Empty;
            }
        }

        private static bool IsDirectoryWritableForStore(string dirPath)
        {
            if (string.IsNullOrEmpty(dirPath)) return false;
            try
            {
                if (!Directory.Exists(dirPath)) Directory.CreateDirectory(dirPath);
                string probe = Path.Combine(dirPath, ".sc2_write_probe");
                File.WriteAllText(probe, "1");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string SanitizeStoreFolderName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "world";
            char[] invalid = Path.GetInvalidFileNameChars();
            char[] buf = raw.Trim().ToCharArray();
            for (int i = 0; i < buf.Length; i++)
            {
                char c = buf[i];
                if (c == '/' || c == '\\' || c == ':' || Array.IndexOf(invalid, c) >= 0)
                {
                    buf[i] = '_';
                }
            }
            string cleaned = new string(buf).Trim('_');
            return string.IsNullOrEmpty(cleaned) ? "world" : cleaned;
        }

        internal void ResetBaselineScannerState()
        {
            m_voxelStoreInitialized = false;
            m_voxelStoreSystemPath = string.Empty;
            m_baselineScannedChunks.Clear();
            m_baselineQueuedSet.Clear();
            m_baselinePendingQueue.Clear();
            m_hostPendingFireSanitizeByChunk.Clear();
            m_fireSanitizeReadyChunksScratch.Clear();
            m_lastBaselineHostChunk = null;
            m_baselineDiscoveryTimer = BaselineDiscoveryIntervalSeconds;
            m_baselineGeneratorInitFailed = false;
            m_baselineTotalChunksScanned = 0;
            m_baselineTotalCellsRecorded = 0;
            m_baselineGenerator = null;
            m_baselineShadowSubTerrain = null;

            if (m_baselineShadowTerrain != null)
            {
                try
                {
                    m_baselineShadowTerrain.Dispose();
                }
                catch { }
                m_baselineShadowTerrain = null;
            }
        }

        private bool EnsureBaselineGeneratorReady()
        {
            if (m_baselineGeneratorInitFailed) return false;
            if (m_baselineGenerator != null && m_baselineShadowTerrain != null) return true;
            if (m_subsystemTerrain == null || m_subsystemGameInfo == null || Project == null) return false;

            ITerrainContentsGenerator liveGen = m_subsystemTerrain.TerrainContentsGenerator;
            if (liveGen == null) return false;

            try
            {
                m_baselineShadowTerrain = new Terrain();
                m_baselineShadowSubTerrain = new SubsystemTerrain
                {
                    m_project = Project,
                    Terrain = m_baselineShadowTerrain,
                    SubsystemGameInfo = m_subsystemGameInfo
                };

                m_baselineGenerator = liveGen switch
                {
                    TerrainContentsGenerator24 => new TerrainContentsGenerator24(m_baselineShadowSubTerrain),
                    TerrainContentsGenerator23 => new TerrainContentsGenerator23(m_baselineShadowSubTerrain),
                    TerrainContentsGenerator22 => new TerrainContentsGenerator22(m_baselineShadowSubTerrain),
                    TerrainContentsGenerator21 => new TerrainContentsGenerator21(m_baselineShadowSubTerrain),
                    TerrainContentsGeneratorFlat => new TerrainContentsGeneratorFlat(m_baselineShadowSubTerrain),
                    _ => Activator.CreateInstance(liveGen.GetType(), m_baselineShadowSubTerrain) as ITerrainContentsGenerator
                };

                if (m_baselineGenerator == null)
                {
                    throw new InvalidOperationException($"Unsupported generator type {liveGen.GetType().FullName}");
                }

                Log.Information($"[SC2-NetCore] Baseline seed-diff engine ready ({m_baselineGenerator.GetType().Name}, Seed={m_subsystemGameInfo.WorldSeed}).");
                return true;
            }
            catch (Exception ex)
            {
                m_baselineGeneratorInitFailed = true;
                m_baselineGenerator = null;
                m_baselineShadowSubTerrain = null;
                if (m_baselineShadowTerrain != null)
                {
                    try { m_baselineShadowTerrain.Dispose(); } catch { }
                    m_baselineShadowTerrain = null;
                }
                Log.Warning($"[SC2-NetCore] Baseline seed-diff disabled (shadow generator init failed): {ex.Message}");
                return false;
            }
        }

        private void EnqueueBaselineChunksAround(int centerCx, int centerCz, int radius)
        {
            Terrain terrain = m_subsystemTerrain?.Terrain;
            if (terrain == null) return;

            for (int dx = -radius; dx <= radius; dx++)
            {
                for (int dz = -radius; dz <= radius; dz++)
                {
                    Point2 coords = new(centerCx + dx, centerCz + dz);
                    if (m_baselineScannedChunks.Contains(coords) || m_baselineQueuedSet.Contains(coords))
                    {
                        continue;
                    }

                    TerrainChunk liveChunk = terrain.GetChunkAtCoords(coords.X, coords.Y);
                    if (!IsChunkReadyForInjection(liveChunk)) continue;

                    m_baselineQueuedSet.Add(coords);
                    m_baselinePendingQueue.Add(coords);
                }
            }
        }

        private int ScanSingleBaselineChunk(TerrainChunk liveChunk)
        {
            if (liveChunk?.Cells == null || !EnsureBaselineGeneratorReady()) return 0;

            Point2 coords = liveChunk.Coords;
            if (m_baselineScannedChunks.Contains(coords)) return 0;

            TerrainChunk baseline = null;
            int newlyRecorded = 0;
            try
            {
                baseline = m_baselineShadowTerrain.AllocateChunk(coords.X, coords.Y);
                m_baselineGenerator.GenerateChunkContentsPass1(baseline);
                m_baselineGenerator.GenerateChunkContentsPass2(baseline);
                m_baselineGenerator.GenerateChunkContentsPass3(baseline);
                m_baselineGenerator.GenerateChunkContentsPass4(baseline);

                int[] liveCells = liveChunk.Cells;
                int[] baseCells = baseline.Cells;
                int originX = liveChunk.Origin.X;
                int originZ = liveChunk.Origin.Y;

                for (int lx = 0; lx < TerrainChunk.Size; lx++)
                {
                    int wx = originX + lx;
                    for (int lz = 0; lz < TerrainChunk.Size; lz++)
                    {
                        int wz = originZ + lz;
                        int colBase = TerrainChunk.CalculateCellIndex(lx, 0, lz);
                        for (int y = 0; y < TerrainChunk.Height; y++)
                        {
                            int liveMasked = liveCells[colBase + y] & ~LightBitsMask;
                            int baseMasked = baseCells[colBase + y] & ~LightBitsMask;
                            if (liveMasked != baseMasked)
                            {
                                if (NativeBridge.VoxelRecordBaselineCell(wx, y, wz, liveMasked))
                                {
                                    newlyRecorded++;
                                }
                            }
                        }
                    }
                }

                m_baselineScannedChunks.Add(coords);
                m_baselineTotalChunksScanned++;
                m_baselineTotalCellsRecorded += newlyRecorded;
            }
            catch (Exception ex)
            {
                // Mark as scanned on failure so a malformed modded chunk cannot spin every frame.
                m_baselineScannedChunks.Add(coords);
                Log.Warning($"[SC2-NetCore] Baseline seed-diff skipped chunk ({coords.X},{coords.Y}): {ex.Message}");
            }
            finally
            {
                if (baseline != null && m_baselineShadowTerrain != null)
                {
                    try { m_baselineShadowTerrain.FreeChunk(baseline); } catch { }
                }
            }

            return newlyRecorded;
        }

        private void NotifyPeersOfBaselineDelta(int newlyRecorded)
        {
            if (newlyRecorded <= 0) return;

            if (!IsRoomActive)
            {
                m_soloWalDirty = true;
                return;
            }

            if (IsHost && m_puppets.Count > 0)
            {
                foreach (byte peerId in m_puppets.Keys)
                {
                    int queued = NativeBridge.VoxelQueueFullSyncForPeer(peerId);
                    if (queued > 0)
                    {
                        Log.Information($"[SC2-NetCore] Baseline diff pushed {queued} incremental 0x0D sub-chunk packet(s) to Client {peerId}.");
                    }
                }
            }
        }

        private Point2 GetLocalPlayerChunkCoords()
        {
            ComponentPlayer localPlayer = m_subsystemPlayers != null && m_subsystemPlayers.PlayersData.Count > 0
                ? m_subsystemPlayers.PlayersData[0].ComponentPlayer
                : null;
            if (localPlayer?.ComponentBody != null)
            {
                Vector3 pos = localPlayer.ComponentBody.Position;
                return new Point2((int)MathF.Floor(pos.X) >> 4, (int)MathF.Floor(pos.Z) >> 4);
            }
            return new Point2(0, 0);
        }

        private void SortPendingBaselineRadially(Point2 center)
        {
            if (m_baselinePendingQueue.Count <= 1) return;
            m_baselinePendingQueue.Sort((a, b) =>
            {
                long dax = (long)a.X - center.X;
                long daz = (long)a.Y - center.Y;
                long dbx = (long)b.X - center.X;
                long dbz = (long)b.Y - center.Y;
                long distA = dax * dax + daz * daz;
                long distB = dbx * dbx + dbz * dbz;
                int cmp = distA.CompareTo(distB);
                if (cmp != 0) return cmp;
                cmp = a.X.CompareTo(b.X);
                return cmp != 0 ? cmp : a.Y.CompareTo(b.Y);
            });
        }

        /// <summary>
        /// Time-budgeted Host/solo baseline seed-diff scanner. Gradually discovers preexisting
        /// player structures inside loaded chunks around the Host and every active remote puppet
        /// (radius 3 = 7x7 chunks, extensible as players explore) and records diffs into SC-VoxelDB.
        /// </summary>
        private void TickHostBaselineScan(float dt)
        {
            if (IsRoomActive && !IsHost) return;

            // Phase 13.2: Reconcile any legacy persisted FireBlock overrides in loaded chunks against
            // live Host terrain so dead fires from prior sessions never linger in SC-VoxelDB.
            if (m_hostPendingFireSanitizeByChunk.Count > 0)
            {
                SanitizePersistedFireCellsInLoadedChunks(broadcastToPeers: true);
            }

            if (m_baselineGeneratorInitFailed) return;

            Terrain terrain = m_subsystemTerrain?.Terrain;
            if (terrain == null) return;

            Point2 hostChunk = GetLocalPlayerChunkCoords();
            m_baselineDiscoveryTimer += dt;
            bool movedChunk = !m_lastBaselineHostChunk.HasValue || m_lastBaselineHostChunk.Value != hostChunk;

            if (movedChunk || m_baselineDiscoveryTimer >= BaselineDiscoveryIntervalSeconds)
            {
                m_baselineDiscoveryTimer = 0f;
                m_lastBaselineHostChunk = hostChunk;
                EnqueueBaselineChunksAround(hostChunk.X, hostChunk.Y, BaselineScanRadiusChunks);

                if (IsHost && m_puppets.Count > 0)
                {
                    foreach (RemotePlayerPuppet puppet in m_puppets.Values)
                    {
                        if (puppet.Body != null)
                        {
                            Vector3 p = puppet.Body.Position;
                            EnqueueBaselineChunksAround((int)MathF.Floor(p.X) >> 4, (int)MathF.Floor(p.Z) >> 4, BaselineScanRadiusChunks);
                        }
                    }
                }
            }

            if (m_baselinePendingQueue.Count == 0) return;
            if (!EnsureBaselineGeneratorReady()) return;

            SortPendingBaselineRadially(hostChunk);

            Stopwatch sw = Stopwatch.StartNew();
            int scannedThisFrame = 0;
            int recordedThisFrame = 0;

            while (m_baselinePendingQueue.Count > 0 && scannedThisFrame < BaselineScanMaxChunksPerFrame)
            {
                Point2 coords = m_baselinePendingQueue[0];
                m_baselinePendingQueue.RemoveAt(0);
                m_baselineQueuedSet.Remove(coords);

                if (m_baselineScannedChunks.Contains(coords)) continue;

                TerrainChunk liveChunk = terrain.GetChunkAtCoords(coords.X, coords.Y);
                if (!IsChunkReadyForInjection(liveChunk)) continue;

                recordedThisFrame += ScanSingleBaselineChunk(liveChunk);
                scannedThisFrame++;

                if (sw.Elapsed.TotalMilliseconds >= BaselineScanFrameBudgetMs) break;
            }

            if (recordedThisFrame > 0)
            {
                Log.Information($"[SC2-NetCore] Baseline seed-diff recorded {recordedThisFrame} preexisting cell(s) across {scannedThisFrame} chunk(s) (total scanned={m_baselineTotalChunksScanned}, cells={m_baselineTotalCellsRecorded}, pending={m_baselinePendingQueue.Count}).");
                NotifyPeersOfBaselineDelta(recordedThisFrame);
            }
        }

        /// <summary>
        /// Runs a short bounded baseline catch-up right before queueing a new peer's first 0x0D
        /// snapshot so preexisting structures immediately around Host/Client are already in SC-VoxelDB.
        /// </summary>
        private void ScanImmediateBaselineBeforePeerSync(Vector3 peerPos)
        {
            if (!IsHost || m_baselineGeneratorInitFailed) return;
            Terrain terrain = m_subsystemTerrain?.Terrain;
            if (terrain == null || !EnsureBaselineGeneratorReady()) return;

            Point2 hostChunk = GetLocalPlayerChunkCoords();
            Point2 peerChunk = new((int)MathF.Floor(peerPos.X) >> 4, (int)MathF.Floor(peerPos.Z) >> 4);

            EnqueueBaselineChunksAround(hostChunk.X, hostChunk.Y, BaselineScanRadiusChunks);
            EnqueueBaselineChunksAround(peerChunk.X, peerChunk.Y, BaselineScanRadiusChunks);
            if (m_baselinePendingQueue.Count == 0) return;

            SortPendingBaselineRadially(peerChunk);

            Stopwatch sw = Stopwatch.StartNew();
            int scanned = 0;
            int recorded = 0;
            while (m_baselinePendingQueue.Count > 0 && scanned < 9 && sw.Elapsed.TotalMilliseconds < 25.0)
            {
                Point2 coords = m_baselinePendingQueue[0];
                m_baselinePendingQueue.RemoveAt(0);
                m_baselineQueuedSet.Remove(coords);

                if (m_baselineScannedChunks.Contains(coords)) continue;

                TerrainChunk liveChunk = terrain.GetChunkAtCoords(coords.X, coords.Y);
                if (!IsChunkReadyForInjection(liveChunk)) continue;

                recorded += ScanSingleBaselineChunk(liveChunk);
                scanned++;
            }

            if (scanned > 0)
            {
                Log.Information($"[SC2-NetCore] Pre-join baseline catch-up scanned {scanned} chunk(s), recorded {recorded} preexisting cell(s) (remaining={m_baselinePendingQueue.Count}).");
            }
        }

        internal void FlushVoxelDbToDisk()
        {
            if (IsRoomActive && !IsHost) return;

            try
            {
                NativeBridge.VoxelFlushToDisk();
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] SC-VoxelDB flush warning: {ex.Message}");
            }
        }

        // =========================================================================================
        // PHASE 13.2: SC-VOXELDB RESIDUAL FIREBLOCK SANITIZER (PURE C#, ZERO RUST CHANGES)
        // =========================================================================================

        private static byte[] DecompressLz4SizePrepended(byte[] src, int offset, int length, int maxOutBytes)
        {
            if (length < 4 || offset + length > src.Length) return null;
            int uncompressedLen = BitConverter.ToInt32(src, offset);
            if (uncompressedLen < 0 || uncompressedLen > maxOutBytes) return null;
            if (uncompressedLen == 0) return Array.Empty<byte>();

            byte[] dst = new byte[uncompressedLen];
            int sp = offset + 4;
            int sEnd = offset + length;
            int dp = 0;

            while (sp < sEnd)
            {
                int token = src[sp++];
                int litLen = token >> 4;
                if (litLen == 15)
                {
                    while (sp < sEnd)
                    {
                        int add = src[sp++];
                        litLen += add;
                        if (add != 255) break;
                    }
                }
                if (sp + litLen > sEnd || dp + litLen > uncompressedLen) return null;
                Buffer.BlockCopy(src, sp, dst, dp, litLen);
                sp += litLen;
                dp += litLen;

                if (sp >= sEnd) break;
                if (sp + 2 > sEnd) return null;
                int matchOffset = src[sp] | (src[sp + 1] << 8);
                sp += 2;
                if (matchOffset == 0 || matchOffset > dp) return null;

                int matchLen = (token & 0x0F) + 4;
                if ((token & 0x0F) == 15)
                {
                    while (sp < sEnd)
                    {
                        int add = src[sp++];
                        matchLen += add;
                        if (add != 255) break;
                    }
                }
                if (dp + matchLen > uncompressedLen) return null;
                int matchPos = dp - matchOffset;
                for (int i = 0; i < matchLen; i++)
                {
                    dst[dp++] = dst[matchPos++];
                }
            }

            return dp == uncompressedLen ? dst : null;
        }

        private static void ApplyScdbFireScan(string scdbPath, HashSet<Point3> persistedFires)
        {
            if (!File.Exists(scdbPath)) return;

            using FileStream fs = new(scdbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using BinaryReader br = new(fs);
            if (fs.Length < 16) return;

            byte[] header = br.ReadBytes(16);
            if (header.Length < 16
                || header[0] != (byte)'S'
                || header[1] != (byte)'C'
                || header[2] != (byte)'D'
                || header[3] != (byte)'B')
            {
                return;
            }
            uint version = BitConverter.ToUInt32(header, 4);
            if (version != 1u) return;

            uint subchunkCount = BitConverter.ToUInt32(header, 8);
            int fireIndex = FireBlock.Index;

            for (uint idx = 0; idx < subchunkCount; idx++)
            {
                if (fs.Position + 15 > fs.Length) break;
                int chunkX = br.ReadInt32();
                int chunkZ = br.ReadInt32();
                byte subY = br.ReadByte();
                byte tag = br.ReadByte();
                byte encodingMode = br.ReadByte();
                int payloadLen = br.ReadInt32();
                if (payloadLen <= 0 || payloadLen > 128 * 1024 || fs.Position + payloadLen + 4 > fs.Length) break;

                byte[] payload = br.ReadBytes(payloadLen);
                _ = br.ReadUInt32(); // trailing CRC32
                if (tag != 0x01) continue;

                byte[] raw = DecompressLz4SizePrepended(payload, 0, payload.Length, 65536);
                if (raw == null) continue;

                int baseX = chunkX * 16;
                int baseY = subY * 16;
                int baseZ = chunkZ * 16;

                if (encodingMode == 0)
                {
                    // ENCODING_SPARSE: u16 count + count * (u16 local_idx, i32 cell_value)
                    if (raw.Length < 2) continue;
                    int count = BitConverter.ToUInt16(raw, 0);
                    if (raw.Length < 2 + count * 6) continue;
                    for (int i = 0; i < count; i++)
                    {
                        int off = 2 + i * 6;
                        ushort localIdx = BitConverter.ToUInt16(raw, off);
                        if (localIdx >= 4096) continue;
                        int val = BitConverter.ToInt32(raw, off + 2);
                        if (Terrain.ExtractContents(val) == fireIndex)
                        {
                            persistedFires.Add(new Point3(
                                baseX + (localIdx & 0xF),
                                baseY + ((localIdx >> 8) & 0xF),
                                baseZ + ((localIdx >> 4) & 0xF)));
                        }
                    }
                }
                else if (encodingMode == 1)
                {
                    // ENCODING_PALETTED: u8 bits, u16 palette_len, i32[palette_len], u16 words_len, u64[words_len]
                    if (raw.Length < 3) continue;
                    byte bits = raw[0];
                    int paletteLen = BitConverter.ToUInt16(raw, 1);
                    int wordsLenOff = 3 + paletteLen * 4;
                    if (paletteLen == 0 || paletteLen > 4096 || raw.Length < wordsLenOff + 2) continue;

                    bool hasFireInPalette = false;
                    int[] palette = new int[paletteLen];
                    for (int p = 0; p < paletteLen; p++)
                    {
                        int pv = BitConverter.ToInt32(raw, 3 + p * 4);
                        palette[p] = pv;
                        if (pv != int.MinValue && Terrain.ExtractContents(pv) == fireIndex)
                        {
                            hasFireInPalette = true;
                        }
                    }
                    if (!hasFireInPalette) continue;

                    int wordsLen = BitConverter.ToUInt16(raw, wordsLenOff);
                    int wordsOff = wordsLenOff + 2;
                    if (bits == 0)
                    {
                        for (int c = 0; c < 4096; c++)
                        {
                            persistedFires.Add(new Point3(
                                baseX + (c & 0xF),
                                baseY + ((c >> 8) & 0xF),
                                baseZ + ((c >> 4) & 0xF)));
                        }
                    }
                    else if (bits == 4 || bits == 8 || bits == 16)
                    {
                        int entriesPerWord = 64 / bits;
                        int expectedWords = 4096 / entriesPerWord;
                        if (wordsLen != expectedWords || raw.Length < wordsOff + wordsLen * 8) continue;
                        ulong mask = (1UL << bits) - 1UL;
                        for (int c = 0; c < 4096; c++)
                        {
                            int wordIdx = c / entriesPerWord;
                            int bitOffset = (c % entriesPerWord) * bits;
                            ulong word = BitConverter.ToUInt64(raw, wordsOff + wordIdx * 8);
                            int pIdx = (int)((word >> bitOffset) & mask);
                            if ((uint)pIdx < (uint)paletteLen)
                            {
                                int pv = palette[pIdx];
                                if (pv != int.MinValue && Terrain.ExtractContents(pv) == fireIndex)
                                {
                                    persistedFires.Add(new Point3(
                                        baseX + (c & 0xF),
                                        baseY + ((c >> 8) & 0xF),
                                        baseZ + ((c >> 4) & 0xF)));
                                }
                            }
                        }
                    }
                }
            }
        }

        private static void ApplyWalFireScan(string walPath, HashSet<Point3> persistedFires)
        {
            if (!File.Exists(walPath)) return;

            using FileStream fs = new(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] buf = new byte[24 * 256];
            int fireIndex = FireBlock.Index;
            int leftover = 0;

            while (true)
            {
                int read = fs.Read(buf, leftover, buf.Length - leftover);
                int total = leftover + read;
                int fullRecords = total / 24;
                bool invalidMagic = false;

                for (int r = 0; r < fullRecords; r++)
                {
                    int off = r * 24;
                    if (buf[off] != 0x57 || buf[off + 1] != 0x4C || buf[off + 2] != 0x01 || buf[off + 3] != 0x00)
                    {
                        invalidMagic = true;
                        break;
                    }
                    int x = BitConverter.ToInt32(buf, off + 4);
                    int y = BitConverter.ToInt32(buf, off + 8);
                    int z = BitConverter.ToInt32(buf, off + 12);
                    int val = BitConverter.ToInt32(buf, off + 16);
                    if ((uint)y >= WorldHeightCells) continue;

                    Point3 p = new(x, y, z);
                    if (Terrain.ExtractContents(val) == fireIndex)
                    {
                        persistedFires.Add(p);
                    }
                    else
                    {
                        persistedFires.Remove(p);
                    }
                }

                if (invalidMagic || read == 0) break;

                int consumed = fullRecords * 24;
                leftover = total - consumed;
                if (leftover > 0)
                {
                    Buffer.BlockCopy(buf, consumed, buf, 0, leftover);
                }
            }
        }

        /// <summary>
        /// Scans persisted SC-VoxelDB files (world.scdb + world.wal) right after store init on Host/Solo
        /// to index every coordinate whose latest recorded override is FireBlock. Loaded chunks are then
        /// reconciled against live SubsystemTerrain so dead legacy fires are purged automatically.
        /// </summary>
        private void LoadPersistedFireCellsForSanitization(string worldSystemPath)
        {
            m_hostPendingFireSanitizeByChunk.Clear();
            if (string.IsNullOrEmpty(worldSystemPath) || (IsRoomActive && !IsHost)) return;

            try
            {
                HashSet<Point3> persistedFires = new();
                ApplyScdbFireScan(Path.Combine(worldSystemPath, "world.scdb"), persistedFires);
                ApplyWalFireScan(Path.Combine(worldSystemPath, "world.wal"), persistedFires);

                if (persistedFires.Count == 0) return;

                foreach (Point3 p in persistedFires)
                {
                    Point2 chunkCoords = new(p.X >> 4, p.Z >> 4);
                    if (!m_hostPendingFireSanitizeByChunk.TryGetValue(chunkCoords, out List<Point3> list))
                    {
                        list = new List<Point3>();
                        m_hostPendingFireSanitizeByChunk[chunkCoords] = list;
                    }
                    list.Add(p);
                }

                Log.Information($"[SC2-NetCore] SC-VoxelDB fire sanitizer indexed {persistedFires.Count} persisted FireBlock cell(s) across {m_hostPendingFireSanitizeByChunk.Count} chunk(s) for terrain verification.");
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] SC-VoxelDB fire sanitizer scan warning: {ex.Message}");
            }
        }

        /// <summary>
        /// Reconciles indexed persisted FireBlock cells inside currently loaded Host chunks against
        /// live SubsystemTerrain. Any cell no longer burning in real terrain is overwritten in
        /// SC-VoxelDB with its live CellValue so Clients never receive ghost fires from old sessions.
        /// </summary>
        private int SanitizePersistedFireCellsInLoadedChunks(bool broadcastToPeers)
        {
            if (m_hostPendingFireSanitizeByChunk.Count == 0) return 0;
            if (IsRoomActive && !IsHost) return 0;

            Terrain terrain = m_subsystemTerrain?.Terrain;
            if (terrain == null) return 0;

            m_fireSanitizeReadyChunksScratch.Clear();
            int fireIndex = FireBlock.Index;
            int cleared = 0;
            int stillBurning = 0;

            foreach (KeyValuePair<Point2, List<Point3>> entry in m_hostPendingFireSanitizeByChunk)
            {
                TerrainChunk chunk = terrain.GetChunkAtCoords(entry.Key.X, entry.Key.Y);
                if (!IsChunkReadyForInjection(chunk)) continue;

                List<Point3> cells = entry.Value;
                for (int i = 0; i < cells.Count; i++)
                {
                    Point3 p = cells[i];
                    if ((uint)p.Y >= WorldHeightCells) continue;

                    int liveMasked = chunk.GetCellValueFast(p.X & 15, p.Y, p.Z & 15) & ~LightBitsMask;
                    if (Terrain.ExtractContents(liveMasked) != fireIndex)
                    {
                        if (NativeBridge.VoxelRecordCell(p.X, p.Y, p.Z, liveMasked))
                        {
                            cleared++;
                        }
                    }
                    else
                    {
                        // Fire really is still active in Host terrain; register it so its eventual
                        // extinction replicates even if players move > 64m away.
                        m_hostSyncedFireCells.Add(p);
                        stillBurning++;
                    }
                }

                m_fireSanitizeReadyChunksScratch.Add(entry.Key);
            }

            for (int i = 0; i < m_fireSanitizeReadyChunksScratch.Count; i++)
            {
                m_hostPendingFireSanitizeByChunk.Remove(m_fireSanitizeReadyChunksScratch[i]);
            }
            int chunksChecked = m_fireSanitizeReadyChunksScratch.Count;
            m_fireSanitizeReadyChunksScratch.Clear();

            if (cleared > 0)
            {
                if (!IsRoomActive)
                {
                    m_soloWalDirty = true;
                }
                else if (broadcastToPeers && IsHost && m_puppets.Count > 0)
                {
                    foreach (byte peerId in m_puppets.Keys)
                    {
                        NativeBridge.VoxelQueueFullSyncForPeer(peerId);
                    }
                }
                Log.Information($"[SC2-NetCore] SC-VoxelDB fire sanitizer: purged {cleared} stale FireBlock override(s) (active={stillBurning}) across {chunksChecked} chunk(s) (pending chunks={m_hostPendingFireSanitizeByChunk.Count}).");
            }

            return cleared;
        }

        /// <summary>
        /// The ModLoader's TerrainChangeCell hook, the only place a block change becomes a packet. The
        /// engine fires it as the first statement of ChangeCell, ahead of IsCellValid and ahead of the
        /// oldValue == newValue early return, so a ChangeCell call that the engine then discards still
        /// reaches here looking like a real mutation. A chain of filters stands between that and the wire,
        /// because the native queue is bounded and a full queue silently loses the placements that come
        /// after whatever filled it: the replay depth (never echo a peer's write back), the world-load
        /// gate, the local-player reach filter (only the player's own dig/place, never generation/light/
        /// water/vegetation), the y-bounds guard and the no-op guard. Past all of them the Host records the
        /// edit into its session history regardless of room state, and emission follows only if a room is
        /// active.
        /// </summary>
        internal void ReportTerrainChange(int x, int y, int z, int value)
        {
            // Runs first and unconditionally: the cube DestroyCell just spawned has to be pinned on
            // this machine whether the break was ours or a peer's we are replaying.
            if (value == 0) PinDropOfBrokenCell(x, y, z);

            // A write we are replaying for a peer must never go back onto the wire (anti-echo).
            if (s_terrainApplyDepth > 0) return;

            // World-load gate: until gameplay has settled, every TerrainChangeCell here is procedural
            // generation or startup light propagation, not a player edit.
            if (!s_isGameplayActive || m_subsystemTerrain == null) return;

            if ((uint)y >= WorldHeightCells)
            {
                m_blockPushSuppressed++;
                return;
            }

            int current = m_subsystemTerrain.Terrain.GetCellValueFast(x, y, z);
            int oldContents = Terrain.ExtractContents(current);
            int newContents = Terrain.ExtractContents(value);

            // ExtractContents is value & 0x3FF (bits 0-9) and ExtractData is value >> 14 (bits 14-31),
            // so together they are every bit of the cell except the light nibble at 10-13, which each
            // machine recomputes for itself and which ChangeCell strips from the incoming value before
            // it even decides whether to write. A change that leaves both equal is one the engine was
            // about to discard, and on the peer it would be discarded too.
            if (oldContents == newContents &&
                Terrain.ExtractData(current) == Terrain.ExtractData(value))
            {
                m_blockPushSuppressed++;
                return;
            }

            // Phase 12.2: on a connected Client, if the local player is breaking/replacing a container
            // block (Chest/Furnace/Dispenser, excluding FurnaceBlock <-> LitFurnaceBlock toggle), zero
            // out its local slots BEFORE ChangeCell triggers SubsystemEntityBlockBehavior.OnBlockRemoved
            // -> DropAllItems, so no ghost Pickables spawn locally (Host drops all items via 0x0B).
            if (IsRoomActive && !IsHost
                && oldContents != newContents
                && !IsFurnacePair(oldContents, newContents)
                && IsContainerBlockContents(oldContents))
            {
                try
                {
                    ClearClientContainerBeforeRemoval(x, y, z);
                }
                catch (Exception ex)
                {
                    Log.Warning($"[SC2-NetCore] ClearClientContainerBeforeRemoval({x},{y},{z}) failed: {ex.Message}");
                }
            }

            // Client fire ignition authority (Phase 11.1): forward client-initiated fire placements
            // (matches, incendiary arrows/bombs, up to 48m reach for Creative & projectiles) as an
            // authoritative FireIgnite (0x0E) request so the Host runs SetCellOnFire and replicates
            // real fire propagation/burn-away across the room.
            if (IsRoomActive && !IsHost && newContents == FireBlock.Index)
            {
                TryForwardClientFireIgnite(x, y, z, value);
                return;
            }

            // Autonomous-emission block: only a change within mining reach of the local player — or a
            // Host-authoritative simulation edit (active explosion crater or nearby fire spread/burn) —
            // belongs on the wire. Everything else (chunk generation, light, water, leaves, vegetation)
            // reproduces deterministically from the Seed and must never flood the bounded queue.
            bool isLocalEdit = IsLocalPlayerEdit(x, y, z);
            if (!isLocalEdit && !IsHostAuthoritativeSimEdit(x, y, z, current, oldContents, newContents))
            {
                return;
            }

            BlockChangeFFI change = new()
            {
                X = x,
                Y = y,
                Z = z,
                CellValue = value
            };

            // SC-VoxelDB records every real player edit when solo or Host (never on a connected Client),
            // persisting across sessions without any 8192 eviction cap. Recorded before the room check
            // and before the push, so neither a pre-room build nor a rejected live packet is lost.
            RecordSessionBlockChange(change);

            if (!IsRoomActive || IsHost)
            {
                TrackHostFireCellTransition(x, y, z, oldContents, newContents);
            }

            // Emission needs a peer to send to; with no active room the edit is local-only.
            if (!IsRoomActive) return;

            m_blockPushed++;
            bool pushed = NativeBridge.PushBlockChange(change);
            if (!pushed) m_blockPushRejected++;
            if (IsHost)
            {
                OnHostBlockBroadcasted(x, y, z, oldContents, newContents, value, pushed);
            }
        }

        /// <summary>
        /// True when the cell change at (x,y,z) sits within mining reach of the local player, which is how
        /// a real dig/place is told apart from the procedural generation, light propagation, water flow and
        /// vegetation growth that fire the same hook all over the map. No live player body means nothing the
        /// player caused, so it returns false and the change is dropped.
        /// </summary>
        private bool IsLocalPlayerEdit(int x, int y, int z)
        {
            ComponentPlayer localPlayer = m_subsystemPlayers?.PlayersData.Count > 0
                ? m_subsystemPlayers.PlayersData[0].ComponentPlayer
                : null;
            if (localPlayer?.ComponentBody == null) return false;

            Vector3 eyePos = localPlayer.ComponentCreatureModel != null
                ? localPlayer.ComponentCreatureModel.EyePosition
                : localPlayer.ComponentBody.Position + new Vector3(0f, 1.5f, 0f);
            Vector3 cellCentre = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f);
            return Vector3.Distance(cellCentre, eyePos) <= LocalEditReachMetres;
        }

        /// <summary>
        /// Persists one valid in-game block mutation into SC-VoxelDB (SubChunkDeltaStore + world.wal)
        /// when solo or acting as Host. No-op on a connected Client.
        /// </summary>
        private void RecordSessionBlockChange(BlockChangeFFI change)
        {
            if (IsRoomActive && !IsHost) return;
            if ((uint)change.Y >= WorldHeightCells) return;

            if (NativeBridge.VoxelRecordCell(change.X, change.Y, change.Z, change.CellValue) && !IsRoomActive)
            {
                m_soloWalDirty = true;
            }
        }

        private void TickSoloWalFlush(float dt)
        {
            if (!m_soloWalDirty) return;
            m_soloWalFlushTimer += dt;
            if (m_soloWalFlushTimer < SoloWalFlushIntervalSeconds) return;

            m_soloWalFlushTimer = 0f;
            m_soloWalDirty = false;
            NativeBridge.VoxelGetStats(out _, out _);
        }

        private static int PackLocalChunkKey(int x, int y, int z)
        {
            return (x & 15) | ((z & 15) << 4) | (y << 8);
        }

        private void EnqueueDeferredEdit(int x, int y, int z, int cellValue)
        {
            if ((uint)y >= WorldHeightCells) return;
            Point2 chunkCoords = new(x >> 4, z >> 4);
            if (!m_deferredChunkEdits.TryGetValue(chunkCoords, out Dictionary<int, int> deferredMap))
            {
                deferredMap = new Dictionary<int, int>();
                m_deferredChunkEdits[chunkCoords] = deferredMap;
            }
            deferredMap[PackLocalChunkKey(x, y, z)] = cellValue;
        }

        private bool IsChunkReadyForInjection(TerrainChunk chunk)
        {
            if (chunk == null
                || chunk.Cells == null
                || chunk.State < TerrainChunkState.InvalidLight
                || chunk.ThreadState < TerrainChunkState.InvalidLight)
            {
                return false;
            }

            // Secondary shield (Phase 11.2): on a connected Client, wait until TerrainUpdater has
            // finished its one-shot NotifyBlockBehaviors / ChunkInitialized pass (State >= 7,
            // AreBehaviorsNotified == true) before injecting 0x0D deltas. Because AreBehaviorsNotified
            // stays true across subsequent InvalidLight remeshes, ChunkInitialized can never overwrite
            // injected 0x0D cells (such as explosion-cleared snow craters) afterward.
            if (IsRoomActive && !IsHost && !chunk.AreBehaviorsNotified)
            {
                return false;
            }

            return true;
        }

        private void InjectCellFast(TerrainChunk chunk, in BlockChangeFFI cell)
        {
            int lx = cell.X & 15;
            int lz = cell.Z & 15;
            if (m_subsystemFire != null)
            {
                int prevContents = Terrain.ExtractContents(chunk.GetCellValueFast(lx, cell.Y, lz));
                int nextContents = Terrain.ExtractContents(cell.CellValue);
                if (prevContents == FireBlock.Index && nextContents != FireBlock.Index)
                {
                    m_subsystemFire.RemoveFire(cell.X, cell.Y, cell.Z);
                }
                else if (prevContents != FireBlock.Index && nextContents == FireBlock.Index)
                {
                    m_subsystemFire.AddFire(cell.X, cell.Y, cell.Z, IsHost ? 1f : 0f);
                    if (!IsHost) ParkClientFireCell(cell.X, cell.Y, cell.Z);
                }
            }
            chunk.SetCellValueFast(lx, cell.Y, lz, Terrain.ReplaceLight(cell.CellValue, 0));
        }

        private int FlushDeferredMapToChunk(TerrainChunk chunk, Dictionary<int, int> pending)
        {
            int originX = chunk.Origin.X;
            int originZ = chunk.Origin.Y;
            foreach (KeyValuePair<int, int> kv in pending)
            {
                int key = kv.Key;
                int lx = key & 15;
                int lz = (key >> 4) & 15;
                int y = key >> 8;
                if (m_subsystemFire != null)
                {
                    int prevContents = Terrain.ExtractContents(chunk.GetCellValueFast(lx, y, lz));
                    int nextContents = Terrain.ExtractContents(kv.Value);
                    if (prevContents == FireBlock.Index && nextContents != FireBlock.Index)
                    {
                        m_subsystemFire.RemoveFire(originX + lx, y, originZ + lz);
                    }
                    else if (prevContents != FireBlock.Index && nextContents == FireBlock.Index)
                    {
                        m_subsystemFire.AddFire(originX + lx, y, originZ + lz, IsHost ? 1f : 0f);
                        if (!IsHost) ParkClientFireCell(originX + lx, y, originZ + lz);
                    }
                }
                chunk.SetCellValueFast(lx, y, lz, Terrain.ReplaceLight(kv.Value, 0));
            }
            m_touchedChunksScratch.Add(chunk);
            return pending.Count;
        }

        /// <summary>
        /// Drains decompressed 0x0D sub-chunk deltas directly into loaded TerrainChunk.Cells without
        /// triggering ChangeCell or TerrainChangeCell, deferring edits whose chunks are still in states
        /// 0..4 until TerrainUpdater finishes generating/loading them. Touched chunks are queued into
        /// m_pendingRemeshChunks so TickRemeshBudget can downgrade them incrementally.
        /// </summary>
        private void ApplyIncomingVoxelDeltasBatch()
        {
            Terrain terrain = m_subsystemTerrain?.Terrain;
            if (terrain == null) return;

            m_touchedChunksScratch.Clear();
            int injectedCells = 0;

            try
            {
                if (m_deferredChunkEdits.Count > 0)
                {
                    m_readyDeferredChunkKeysScratch.Clear();
                    foreach (KeyValuePair<Point2, Dictionary<int, int>> entry in m_deferredChunkEdits)
                    {
                        TerrainChunk chunk = terrain.GetChunkAtCoords(entry.Key.X, entry.Key.Y);
                        if (!IsChunkReadyForInjection(chunk)) continue;

                        injectedCells += FlushDeferredMapToChunk(chunk, entry.Value);
                        m_readyDeferredChunkKeysScratch.Add(entry.Key);
                    }

                    for (int i = 0; i < m_readyDeferredChunkKeysScratch.Count; i++)
                    {
                        m_deferredChunkEdits.Remove(m_readyDeferredChunkKeysScratch[i]);
                    }
                    m_readyDeferredChunkKeysScratch.Clear();
                }

                int rounds = 0;
                int polled;
                do
                {
                    polled = NativeBridge.VoxelPollIncomingDeltas(m_voxelDeltaBuffer);
                    for (int i = 0; i < polled; i++)
                    {
                        BlockChangeFFI cell = m_voxelDeltaBuffer[i];
                        if ((uint)cell.Y >= WorldHeightCells) continue;

                        int chunkX = cell.X >> 4;
                        int chunkZ = cell.Z >> 4;
                        Point2 chunkCoords = new(chunkX, chunkZ);
                        TerrainChunk chunk = terrain.GetChunkAtCoords(chunkX, chunkZ);

                        if (IsChunkReadyForInjection(chunk))
                        {
                            if (m_deferredChunkEdits.TryGetValue(chunkCoords, out Dictionary<int, int> pending))
                            {
                                injectedCells += FlushDeferredMapToChunk(chunk, pending);
                                m_deferredChunkEdits.Remove(chunkCoords);
                            }

                            InjectCellFast(chunk, cell);
                            m_touchedChunksScratch.Add(chunk);
                            injectedCells++;
                        }
                        else
                        {
                            EnqueueDeferredEdit(cell.X, cell.Y, cell.Z, cell.CellValue);
                        }
                    }
                    rounds++;
                }
                while (polled == m_voxelDeltaBuffer.Length && rounds < VoxelDeltaDrainMaxRounds);

                if (m_touchedChunksScratch.Count > 0)
                {
                    foreach (TerrainChunk touched in m_touchedChunksScratch)
                    {
                        touched.ModificationCounter++;
                        m_pendingRemeshChunks.Add(touched.Coords);
                    }
                    m_blockApplied += injectedCells;
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] Direct chunk delta injection failed: {ex.Message}");
            }
            finally
            {
                m_touchedChunksScratch.Clear();
            }
        }

        /// <summary>
        /// Pops up to MaxRemeshChunksPerFrame chunks closest to the local player from
        /// m_pendingRemeshChunks and schedules light/mesh rebuilds on TerrainUpdater.
        /// </summary>
        private void TickRemeshBudget()
        {
            if (m_pendingRemeshChunks.Count == 0) return;

            TerrainUpdater updater = m_subsystemTerrain?.TerrainUpdater;
            if (updater == null) return;

            int playerCx = 0;
            int playerCz = 0;
            ComponentPlayer localPlayer = m_subsystemPlayers != null && m_subsystemPlayers.PlayersData.Count > 0
                ? m_subsystemPlayers.PlayersData[0].ComponentPlayer
                : null;
            if (localPlayer?.ComponentBody != null)
            {
                Vector3 pos = localPlayer.ComponentBody.Position;
                playerCx = (int)MathF.Floor(pos.X) >> 4;
                playerCz = (int)MathF.Floor(pos.Z) >> 4;
            }

            m_remeshSortScratch.Clear();
            try
            {
                foreach (Point2 coords in m_pendingRemeshChunks)
                {
                    long dx = (long)coords.X - playerCx;
                    long dz = (long)coords.Y - playerCz;
                    long distSq = dx * dx + dz * dz;
                    m_remeshSortScratch.Add((distSq, coords));
                }

                m_remeshSortScratch.Sort(static (a, b) =>
                {
                    int cmp = a.distSq.CompareTo(b.distSq);
                    if (cmp != 0) return cmp;
                    cmp = a.coords.X.CompareTo(b.coords.X);
                    return cmp != 0 ? cmp : a.coords.Y.CompareTo(b.coords.Y);
                });

                int count = Math.Min(MaxRemeshChunksPerFrame, m_remeshSortScratch.Count);
                int processed = 0;
                for (int i = 0; i < count; i++)
                {
                    Point2 coords = m_remeshSortScratch[i].coords;
                    m_pendingRemeshChunks.Remove(coords);
                    updater.DowngradeChunkNeighborhoodState(coords, 1, TerrainChunkState.InvalidLight, true);
                    processed++;
                }

                if (processed > 0)
                {
                    updater.UnpauseUpdateThread();
                }
            }
            finally
            {
                m_remeshSortScratch.Clear();
            }
        }

        /// <summary>
        /// Emits symmetric, zero-delay 3D positional audio for a real live 0x02 remote block mutation:
        /// - Placement/breaking (`oldContents != newContents`): mirrors ComponentMiner.DoPlace / Dig,
        ///   excluding FurnaceBlock &lt;-&gt; LitFurnaceBlock state toggles and FireBlock.
        /// - Interactive `Data`-state mechanisms (`oldContents == newContents` and `oldData != newData`):
        ///   reproduces exact vanilla IL sounds for DoorBlock / TrapdoorBlock / FenceGateBlock
        ///   ("Audio/Doors/DoorOpen" / "Audio/Doors/DoorClose"), SwitchBlock / ButtonBlock
        ///   ("Audio/Click"), and CampfireBlock ("Audio/BlockPlaced" / "Audio/Sizzles"), never playing
        ///   "Audio/BlockPlaced" for doors, switches, or dispenser mode updates.
        /// Never called from 0x0D bulk sync or deferred chunk edits.
        /// </summary>
        private void PlayRemoteBlockSound(int x, int y, int z, int oldCellValue, int newCellValue, int oldContents, int newContents)
        {
            if (!s_isGameplayActive) return;
            if (m_remoteBlockSoundsThisFrame >= MaxRemoteBlockSoundsPerFrame) return;
            if (m_subsystemAudio == null) return;

            if (oldContents == newContents)
            {
                int oldData = Terrain.ExtractData(oldCellValue);
                int newData = Terrain.ExtractData(newCellValue);
                if (oldData == newData) return;
                if (newContents <= 0 || newContents >= BlocksManager.Blocks.Length) return;

                Block block = BlocksManager.Blocks[newContents];
                Vector3 pos = new(x, y, z);

                if (block is DoorBlock)
                {
                    bool oldOpen = DoorBlock.GetOpen(oldData);
                    bool newOpen = DoorBlock.GetOpen(newData);
                    if (oldOpen != newOpen)
                    {
                        m_subsystemAudio.PlaySound(
                            newOpen ? "Audio/Doors/DoorOpen" : "Audio/Doors/DoorClose",
                            0.7f,
                            m_worldSimRandom.Float(-0.1f, 0.1f),
                            pos,
                            4f,
                            true);
                        m_remoteBlockSoundsThisFrame++;
                    }
                }
                else if (block is TrapdoorBlock)
                {
                    bool oldOpen = TrapdoorBlock.GetOpen(oldData);
                    bool newOpen = TrapdoorBlock.GetOpen(newData);
                    if (oldOpen != newOpen)
                    {
                        m_subsystemAudio.PlaySound(
                            newOpen ? "Audio/Doors/DoorOpen" : "Audio/Doors/DoorClose",
                            0.7f,
                            m_worldSimRandom.Float(-0.1f, 0.1f),
                            pos,
                            4f,
                            true);
                        m_remoteBlockSoundsThisFrame++;
                    }
                }
                else if (block is FenceGateBlock)
                {
                    bool oldOpen = FenceGateBlock.GetOpen(oldData);
                    bool newOpen = FenceGateBlock.GetOpen(newData);
                    if (oldOpen != newOpen)
                    {
                        m_subsystemAudio.PlaySound(
                            newOpen ? "Audio/Doors/DoorOpen" : "Audio/Doors/DoorClose",
                            0.7f,
                            m_worldSimRandom.Float(-0.1f, 0.1f),
                            pos,
                            4f,
                            true);
                        m_remoteBlockSoundsThisFrame++;
                    }
                }
                else if (newContents == SwitchBlock.Index)
                {
                    if (SwitchBlock.GetLeverState(oldCellValue) != SwitchBlock.GetLeverState(newCellValue))
                    {
                        m_subsystemAudio.PlaySound("Audio/Click", 1f, 0f, pos, 2f, true);
                        m_remoteBlockSoundsThisFrame++;
                    }
                }
                else if (newContents == ButtonBlock.Index)
                {
                    m_subsystemAudio.PlaySound("Audio/Click", 1f, 0f, pos, 2f, true);
                    m_remoteBlockSoundsThisFrame++;
                }
                else if (newContents == CampfireBlock.Index)
                {
                    if (newData > oldData)
                    {
                        m_subsystemAudio.PlaySound("Audio/BlockPlaced", 1f, 0f, pos, 3f, false);
                        m_remoteBlockSoundsThisFrame++;
                    }
                    else if (newData < oldData)
                    {
                        m_subsystemAudio.PlayRandomSound("Audio/Sizzles", 1f, 0f, pos, 3f, true);
                        m_remoteBlockSoundsThisFrame++;
                    }
                }
                return;
            }

            // Lighting or extinguishing a furnace swaps FurnaceBlock <-> LitFurnaceBlock without a
            // solid placement thud.
            if (IsFurnacePair(oldContents, newContents)) return;

            Vector3 soundPos = new(x + 0.5f, y + 0.5f, z + 0.5f);

            if (newContents != 0)
            {
                // Fire blocks do not make a solid block-placement thud (ignition audio comes via FireIgnite).
                if (newContents == FireBlock.Index) return;

                float dist = m_subsystemAudio.CalculateListenerDistance(soundPos);
                if (m_subsystemAudio.CalculateVolume(dist, RemoteBlockPlaceMinDistance, 2f) * SettingsManager.SoundsVolume <= AudioManager.MinAudibleVolume)
                {
                    return;
                }

                // Exact vanilla ComponentMiner.DoPlace route: "Audio/BlockPlaced", vol=1f, pitch=0f,
                // minDistance=5f, autoDelay=false (instant 3D placement feedback).
                m_subsystemAudio.PlaySound("Audio/BlockPlaced", 1f, 0f, soundPos, RemoteBlockPlaceMinDistance, false);
                m_remoteBlockSoundsThisFrame++;
            }
            else if (oldContents > 0 && oldContents != FireBlock.Index && oldContents < BlocksManager.Blocks.Length && m_subsystemSoundMaterials != null)
            {
                float dist = m_subsystemAudio.CalculateListenerDistance(soundPos);
                if (m_subsystemAudio.CalculateVolume(dist, RemoteBlockBreakMinDistance, 2f) * SettingsManager.SoundsVolume <= AudioManager.MinAudibleVolume)
                {
                    return;
                }

                // Exact vanilla ComponentMiner.Dig route: SubsystemSoundMaterials.PlayImpactSound resolves
                // Block.GetSoundMaterialName -> ImpactSounds directory with loudnessMultiplier=2f.
                m_subsystemSoundMaterials.PlayImpactSound(oldCellValue, soundPos, RemoteBlockBreakLoudness);
                m_remoteBlockSoundsThisFrame++;
            }
        }

        private bool RecordRemoteBreakAndCheckBurst()
        {
            double now = Time.FrameStartTime;
            while (m_recentRemoteBreakTimes.Count > 0 && (now - m_recentRemoteBreakTimes.Peek()) > RemoteBreakBurstWindowSeconds)
            {
                m_recentRemoteBreakTimes.Dequeue();
            }
            m_recentRemoteBreakTimes.Enqueue(now);
            return m_recentRemoteBreakTimes.Count >= ExplosionBurstBreakThreshold;
        }

        /// <summary>
        /// Writes one of the peer's block mutations into our terrain. Each change is isolated: a throw
        /// that escaped would take the rest of Update() - pickups, telemetry, puppets - down with it,
        /// so the bad coordinate is named in the log instead of ending the frame.
        /// </summary>
        private void ApplyRemoteBlockChange(BlockChangeFFI block)
        {
            try
            {
                if ((uint)block.Y >= WorldHeightCells) return;

                TerrainChunk chunk = m_subsystemTerrain.Terrain.GetChunkAtCoords(block.X >> 4, block.Z >> 4);
                if (!IsChunkReadyForInjection(chunk))
                {
                    EnqueueDeferredEdit(block.X, block.Y, block.Z, block.CellValue);
                    RecordSessionBlockChange(block);
                    return;
                }

                int oldCellValue = m_subsystemTerrain.Terrain.GetCellValue(block.X, block.Y, block.Z);
                int oldContents = Terrain.ExtractContents(oldCellValue);
                int newContents = Terrain.ExtractContents(block.CellValue);

                // Phase 12.2: on a connected Client, empty any Chest/Furnace/Dispenser inventory
                // immediately before remote removal/replacement so SubsystemEntityBlockBehavior.OnBlockRemoved
                // -> DropAllItems never spawns local ghost drops (Host already drops items via 0x0B).
                if (!IsHost
                    && oldContents != newContents
                    && !IsFurnacePair(oldContents, newContents)
                    && IsContainerBlockContents(oldContents))
                {
                    try
                    {
                        ClearClientContainerBeforeRemoval(block.X, block.Y, block.Z);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[SC2-NetCore] ClearClientContainerBeforeRemoval({block.X},{block.Y},{block.Z}) failed: {ex.Message}");
                    }
                }

                if (newContents == 0)
                {
                    if (oldContents < 0 || oldContents >= BlocksManager.Blocks.Length) return;

                    if (oldContents != 0)
                    {
                        bool isFireClear = oldContents == FireBlock.Index;
                        bool isBurstClear = !IsHost && !isFireClear && RecordRemoteBreakAndCheckBurst();
                        bool isRemoteExplosionClear = !IsHost
                            && (IsInsideRemoteExplosionVolume(block.X, block.Y, block.Z) || isBurstClear);

                        if (isFireClear || isRemoteExplosionClear)
                        {
                            // Vanilla SubsystemExplosions calls DestroyCell(..., noDrop: true, noParticleSystem: true)
                            // so crater cells NEVER spawn block/snowball Pickable drops via DestroyCell.
                            // Using ChangeCell directly eliminates direct drops, and guarding with
                            // m_suppressRemoteExplosionDrops + PurgeSuppressedDropsSince catches any
                            // collateral DestroyCell(..., noDrop: false) fired by OnNeighborBlockChanged
                            // (e.g. SnowBlock at y+1, plants, torches, carpets).
                            bool suppressCascades = !IsHost && isRemoteExplosionClear;
                            int pickablesBefore = suppressCascades && m_subsystemPickables != null
                                ? m_subsystemPickables.Pickables.Count
                                : -1;
                            bool prevSuppress = m_suppressRemoteExplosionDrops;
                            if (suppressCascades) m_suppressRemoteExplosionDrops = true;
                            try
                            {
                                m_subsystemTerrain.ChangeCell(block.X, block.Y, block.Z, 0, true);
                                if (isFireClear)
                                {
                                    m_subsystemFire?.RemoveFire(block.X, block.Y, block.Z);
                                }
                            }
                            finally
                            {
                                if (pickablesBefore >= 0)
                                {
                                    PurgeSuppressedDropsSince(pickablesBefore);
                                }
                                m_suppressRemoteExplosionDrops = prevSuppress;
                            }
                        }
                        else
                        {
                            // Phase 12.1: on a connected Client, ground Pickables are 100% Host-authoritative
                            // (Packet 0x0B), so remote breaks pass noDrop: true (preserving debris particles and
                            // 3D audio while preventing local ghost drops). On the Host, noDrop: false spawns the
                            // authoritative drop which TickAuthoritativePickables broadcasts via 0x0B Spawn (1).
                            m_subsystemTerrain.DestroyCell(BlocksManager.Blocks[oldContents].RequiredToolLevel, block.X, block.Y, block.Z, 0, !IsHost, false, null);

                            if (IsHost)
                            {
                                PinDropOfBrokenCell(block.X, block.Y, block.Z);
                            }

                            PlayRemoteBlockSound(block.X, block.Y, block.Z, oldCellValue, block.CellValue, oldContents, newContents);
                        }
                    }
                }
                else
                {
                    m_subsystemTerrain.ChangeCell(block.X, block.Y, block.Z, block.CellValue, true);
                    if (newContents == FireBlock.Index)
                    {
                        if (IsHost)
                        {
                            m_subsystemFire?.AddFire(block.X, block.Y, block.Z, 1f);
                        }
                        else
                        {
                            ParkClientFireCell(block.X, block.Y, block.Z);
                        }
                    }
                    else if (!IsHost && IsFurnacePair(oldContents, newContents))
                    {
                        SyncClientFurnaceVisualsFromBlockChange(block.X, block.Y, block.Z, newContents == LitFurnaceBlock.Index);
                    }
                    PlayRemoteBlockSound(block.X, block.Y, block.Z, oldCellValue, block.CellValue, oldContents, newContents);
                }

                m_blockApplied++;

                // On the Host this is an earlier Client's edit landing in the shared world, so it belongs
                // in the session history too: a Client that joins afterwards must replay it as well. The
                // apply runs under s_terrainApplyDepth, so the hook path above stays silent and this is
                // the only recording point for it - no double-count.
                RecordSessionBlockChange(block);
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] Remote block change {block.X},{block.Y},{block.Z} -> {block.CellValue} failed: {ex.Message}");
            }
        }
    }
}
