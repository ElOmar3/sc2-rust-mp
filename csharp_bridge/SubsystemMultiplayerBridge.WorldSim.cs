using System;
using System.Collections.Generic;
using Engine;

namespace Game
{
    /// <summary>
    /// Host-authoritative world simulation (Phase 11 / 11.1): explosions and fire.
    /// - Host simulates explosions and fire normally, expands the terrain broadcast filter for
    ///   explosion craters (3.0s, generous radius) and nearby fire propagation/burn-away (<= 48m),
    ///   emits ExplosionFx / FireIgnite world events, and forces an incremental SC-VoxelDB 0x0D
    ///   convergence pass after every explosion so Client craters match 100% bit-for-bit.
    /// - Clients intercept local explosion queues (bombs, ignited kegs, detonators) and forward them
    ///   as ExplosionRequest (0x0E type 5) to the Host before clearing m_queuedExplosions; forward
    ///   local fire ignitions (matches, incendiary hits) as FireIgnite (0x0E type 4) to the Host;
    ///   suppress autonomous fire spread/burn-away while preserving visuals and ambient crackling;
    ///   and track active remote explosion volumes to prevent phantom DestroyCell drops on 0x02.
    /// </summary>
    public partial class SubsystemMultiplayerBridge
    {
        private SubsystemExplosions m_subsystemExplosions;
        private SubsystemFireBlockBehavior m_subsystemFire;
        private bool m_isApplyingRemoteExplosionFx;
        private readonly Game.Random m_worldSimRandom = new();

        private struct ActiveExplosionVolume
        {
            public Vector3 Center;
            public float Radius;
            public double ExpiryTime;
            public float InitialPressure;
            public bool IsIncendiary;
            public bool NoExplosionSound;
            public bool FxEmitted;
        }

        private struct RemoteExplosionVolume
        {
            public Vector3 Center;
            public float Radius;
            public double ExpiryTime;
        }

        private readonly List<ActiveExplosionVolume> m_activeExplosions = new();
        private readonly List<RemoteExplosionVolume> m_remoteExplosions = new();
        private readonly Dictionary<Point3, double> m_recentExplosionRequests = new();
        private readonly Dictionary<Point3, double> m_recentFireIgniteRequests = new();
        private readonly List<Point3> m_expiredDedupKeysScratch = new();

        // Phase 13.1: Tracks every FireBlock cell replicated/recorded by the Host so its later
        // extinction (FireBlock -> 0) and adjacent flammable burnout ALWAYS bypass the 64m player
        // radius filter, even if all players walked/flew far away after ignition.
        private readonly HashSet<Point3> m_hostSyncedFireCells = new();

        // Phase 13.1: Deduplicated Host 0x02 block retry backlog for burst overflows (such as
        // 5-second forest fire pulses exceeding Rust's 1024-entry outgoing_blocks queue). Retains
        // the latest CellValue per cell, drains smoothly per frame, and schedules a debounced
        // SC-VoxelDB 0x0D convergence pass so no fire extinction or burned tree is ever dropped.
        private readonly Dictionary<Point3, int> m_hostBlockRetryValues = new();
        private readonly Queue<Point3> m_hostBlockRetryOrder = new();
        private bool m_hostBlockOverflowNeedsSync;
        private double m_lastHostRetryDrainFrameTime = -1.0;
        private double m_lastOverflowVoxelSyncTime = -10.0;
        private const int MaxHostBlockRetryCapacity = 8192;
        private const int MaxHostBlockRetryDrainPerFrame = 192;
        private const double OverflowVoxelSyncCooldownSeconds = 1.5;

        private bool m_explosionOverflowNeedsSync;
        private bool m_postExplosionSyncPending;
        private double m_lastFireIgniteEventTime;

        private const float FireAuthorityPlayerRadius = 64f;
        private const float ClientFireForwardReachMetres = 64f;
        private const double ExplosionVolumeLifetimeSeconds = 3.0;
        private const double RemoteExplosionVolumeLifetimeSeconds = 3.0;
        private const double ClientExplosionRequestPreRegisterSeconds = 3.5;
        private const double ClientExplosionRequestDedupSeconds = 0.5;
        private const double ClientFireIgniteDedupSeconds = 0.3;
        private const float MaxClientExplosionPressure = 2000f;
        private const float MaxClientExplosionDistance = 96f;
        private const float MaxClientFireIgniteDistance = 64f;

        private void InitWorldSimSubsystems()
        {
            m_subsystemExplosions = Project.FindSubsystem<SubsystemExplosions>(throwOnError: false);
            m_subsystemFire = Project.FindSubsystem<SubsystemFireBlockBehavior>(throwOnError: false);
        }

        private void ResetWorldSimState()
        {
            m_activeExplosions.Clear();
            m_remoteExplosions.Clear();
            m_recentExplosionRequests.Clear();
            m_recentFireIgniteRequests.Clear();
            m_expiredDedupKeysScratch.Clear();
            m_hostSyncedFireCells.Clear();
            m_hostBlockRetryValues.Clear();
            m_hostBlockRetryOrder.Clear();
            m_hostBlockOverflowNeedsSync = false;
            m_lastHostRetryDrainFrameTime = -1.0;
            m_lastOverflowVoxelSyncTime = -10.0;
            m_isApplyingRemoteExplosionFx = false;
            m_explosionOverflowNeedsSync = false;
            m_postExplosionSyncPending = false;
            m_lastFireIgniteEventTime = 0.0;
        }

        private static float ComputeHostExplosionRadius(float pressure)
        {
            float clamped = MathF.Max(pressure, 1f);
            return Math.Clamp(12f + MathF.Sqrt(clamped) * 1.15f, 16f, 40f);
        }

        private bool ShouldAcceptDeduped(Dictionary<Point3, double> map, Point3 key, double now, double windowSeconds)
        {
            if (map.Count > 64)
            {
                m_expiredDedupKeysScratch.Clear();
                foreach (KeyValuePair<Point3, double> kv in map)
                {
                    if (now - kv.Value > windowSeconds)
                    {
                        m_expiredDedupKeysScratch.Add(kv.Key);
                    }
                }
                for (int i = 0; i < m_expiredDedupKeysScratch.Count; i++)
                {
                    map.Remove(m_expiredDedupKeysScratch[i]);
                }
                m_expiredDedupKeysScratch.Clear();
            }

            if (map.TryGetValue(key, out double lastTime) && (now - lastTime) < windowSeconds)
            {
                return false;
            }

            map[key] = now;
            return true;
        }

        private void RegisterActiveExplosion(Vector3 center, float pressure, bool isIncendiary, bool noExplosionSound)
        {
            double now = Time.FrameStartTime;
            float radius = ComputeHostExplosionRadius(pressure);
            double expiry = now + ExplosionVolumeLifetimeSeconds;

            for (int i = 0; i < m_activeExplosions.Count; i++)
            {
                ActiveExplosionVolume existing = m_activeExplosions[i];
                if (Vector3.DistanceSquared(existing.Center, center) < 1.0f && now < existing.ExpiryTime - 2.5)
                {
                    if (radius > existing.Radius) existing.Radius = radius;
                    if (pressure > existing.InitialPressure) existing.InitialPressure = pressure;
                    existing.ExpiryTime = expiry;
                    existing.IsIncendiary |= isIncendiary;
                    existing.NoExplosionSound &= noExplosionSound;
                    m_activeExplosions[i] = existing;
                    return;
                }
            }

            m_activeExplosions.Add(new ActiveExplosionVolume
            {
                Center = center,
                Radius = radius,
                ExpiryTime = expiry,
                InitialPressure = pressure,
                IsIncendiary = isIncendiary,
                NoExplosionSound = noExplosionSound,
                FxEmitted = false
            });
        }

        /// <summary>
        /// On a connected Client, intercepts every queued local explosion (thrown bombs, ignited
        /// gunpowder kegs, detonators, impact explosives), forwards a deduplicated ExplosionRequest
        /// (0x0E type 5) to the Host, and clears the local queue so the Client never computes an
        /// unsynchronized crater.
        /// </summary>
        private void InterceptAndForwardClientExplosions()
        {
            List<SubsystemExplosions.ExplosionData> queued = m_subsystemExplosions?.m_queuedExplosions;
            if (queued == null || queued.Count == 0) return;

            double now = Time.FrameStartTime;
            if (s_isGameplayActive)
            {
                for (int i = 0; i < queued.Count; i++)
                {
                    SubsystemExplosions.ExplosionData ed = queued[i];
                    if (ed.Pressure <= 0f || (uint)ed.Y >= WorldHeightCells) continue;

                    Point3 cell = new(ed.X, ed.Y, ed.Z);
                    if (!ShouldAcceptDeduped(m_recentExplosionRequests, cell, now, ClientExplosionRequestDedupSeconds))
                    {
                        continue;
                    }

                    byte flags = (byte)((ed.IsIncendiary ? 0x01 : 0) | (ed.NoExplosionSound ? 0x02 : 0));
                    float clampedPressure = Math.Clamp(ed.Pressure, 1f, MaxClientExplosionPressure);
                    Vector3 center = new(ed.X + 0.5f, ed.Y + 0.5f, ed.Z + 0.5f);
                    EmitWorldEvent(
                        WorldEventType.ExplosionRequest,
                        center,
                        paramI32: 0,
                        paramF32: clampedPressure,
                        flags: flags,
                        extraU32: 0u);

                    // Pre-register the blast zone immediately (3.5s) so any Host 0x02 crater cells
                    // arriving ahead of ExplosionFx (0x0E) during the RTT are guaranteed to bypass
                    // DestroyCell drops and cascade Pickables on this Client.
                    RegisterRemoteExplosionVolume(center, clampedPressure, ClientExplosionRequestPreRegisterSeconds);
                }
            }

            queued.Clear();
        }

        /// <summary>
        /// Executes a validated Client ExplosionRequest (0x0E type 5) inside the Host's authoritative
        /// SubsystemExplosions pipeline, producing one identical crater, SC-VoxelDB recording, and
        /// ExplosionFx broadcast for the entire room.
        /// </summary>
        private void HandleClientExplosionRequest(in WorldEventFFI ev)
        {
            if (!IsHost || !IsRoomActive || !s_isGameplayActive || m_subsystemExplosions == null) return;
            if (!float.IsFinite(ev.X) || !float.IsFinite(ev.Y) || !float.IsFinite(ev.Z) || !float.IsFinite(ev.ParamF32)) return;
            if (ev.ParamF32 <= 0f || ev.ParamF32 > MaxClientExplosionPressure) return;

            int ix = Terrain.ToCell(ev.X);
            int iy = Terrain.ToCell(ev.Y);
            int iz = Terrain.ToCell(ev.Z);
            if ((uint)iy >= WorldHeightCells) return;

            Vector3 reqPos = new(ix + 0.5f, iy + 0.5f, iz + 0.5f);
            bool withinRange = false;
            if (m_puppets.TryGetValue(ev.PlayerId, out RemotePlayerPuppet requester) && requester?.Body != null)
            {
                withinRange = Vector3.DistanceSquared(reqPos, requester.Body.Position)
                    <= MaxClientExplosionDistance * MaxClientExplosionDistance;
            }
            else
            {
                withinRange = IsWithinPlayerRadius(ix, iy, iz, 128f);
            }
            if (!withinRange) return;

            Point3 cell = new(ix, iy, iz);
            if (!ShouldAcceptDeduped(m_recentExplosionRequests, cell, Time.FrameStartTime, ClientExplosionRequestDedupSeconds))
            {
                return;
            }

            float pressure = Math.Clamp(ev.ParamF32, 1f, MaxClientExplosionPressure);
            bool isIncendiary = (ev.Flags & 0x01) != 0;
            bool noExplosionSound = (ev.Flags & 0x02) != 0;

            m_subsystemExplosions.AddExplosion(ix, iy, iz, pressure, isIncendiary, noExplosionSound);
        }

        /// <summary>
        /// ModLoader hook fired from ComponentBody.UnderExplosionStart during SubsystemExplosions.AddExplosion.
        /// On Clients, forwards any queued explosions to the Host as ExplosionRequest before clearing
        /// m_queuedExplosions and zeroing local shake (unless replaying Host ExplosionFx).
        /// On Host/Solo, captures the active explosion volume and flags.
        /// </summary>
        internal void OnBodyExplodedStart(ComponentBody body, Vector3 center, float pressure, ref float shakeStrength)
        {
            if (IsRoomActive && !IsHost)
            {
                if (!m_isApplyingRemoteExplosionFx)
                {
                    InterceptAndForwardClientExplosions();
                    shakeStrength = 0f;
                }
                return;
            }

            bool isIncendiary = false;
            bool noExplosionSound = false;
            List<SubsystemExplosions.ExplosionData> queued = m_subsystemExplosions?.m_queuedExplosions;
            if (queued != null && queued.Count > 0)
            {
                float bestDistSq = 4.0f;
                for (int i = 0; i < queued.Count; i++)
                {
                    SubsystemExplosions.ExplosionData ed = queued[i];
                    Vector3 edCenter = new(ed.X + 0.5f, ed.Y + 0.5f, ed.Z + 0.5f);
                    float dSq = Vector3.DistanceSquared(edCenter, center);
                    if (dSq > 1.0f)
                    {
                        float dCornerSq = Vector3.DistanceSquared(new Vector3(ed.X, ed.Y, ed.Z), center);
                        if (dCornerSq < dSq) dSq = dCornerSq;
                    }
                    if (dSq <= bestDistSq)
                    {
                        bestDistSq = dSq;
                        isIncendiary = ed.IsIncendiary;
                        noExplosionSound = ed.NoExplosionSound;
                    }
                }
            }

            RegisterActiveExplosion(center, pressure, isIncendiary, noExplosionSound);
        }

        /// <summary>
        /// ModLoader hook fired from SubsystemExplosions.PostprocessExplosions after summing total
        /// explosion pressure across m_pressureByPoint. On Client, zeroes power as a safety guard.
        /// On Host, emits one consolidated ExplosionFx world event and schedules an unconditional
        /// incremental SC-VoxelDB 0x0D sync so Client craters converge 100% identically.
        /// </summary>
        internal void OnCalculateExplosionPower(SubsystemExplosions subExplosions, ref float explosionPower)
        {
            if (IsRoomActive && !IsHost)
            {
                explosionPower = 0f;
                return;
            }

            if (!IsRoomActive || !IsHost || !s_isGameplayActive) return;

            // Always schedule an incremental SC-VoxelDB 0x0D convergence pass after explosion
            // postprocessing completes (including post-hook fire ignitions and any dropped 0x02).
            m_postExplosionSyncPending = true;

            int anchorIdx = -1;
            for (int i = 0; i < m_activeExplosions.Count; i++)
            {
                if (!m_activeExplosions[i].FxEmitted)
                {
                    anchorIdx = i;
                    break;
                }
            }

            if (anchorIdx < 0) return;

            ActiveExplosionVolume anchor = m_activeExplosions[anchorIdx];
            Vector3 center = anchor.Center;
            float initialPressure = anchor.InitialPressure;
            bool isIncendiary = anchor.IsIncendiary;
            bool noExplosionSound = anchor.NoExplosionSound;

            // Mark all unemitted active explosion volumes within 6m of anchor.Center as emitted
            // (matches SubsystemExplosions.Update clustering within 4 blocks so 1 cluster = 1 FX).
            const float clusterRadiusSq = 36f;
            for (int i = 0; i < m_activeExplosions.Count; i++)
            {
                ActiveExplosionVolume vol = m_activeExplosions[i];
                if (!vol.FxEmitted && Vector3.DistanceSquared(vol.Center, center) <= clusterRadiusSq)
                {
                    if (vol.InitialPressure > initialPressure) initialPressure = vol.InitialPressure;
                    isIncendiary |= vol.IsIncendiary;
                    noExplosionSound &= vol.NoExplosionSound;
                    vol.FxEmitted = true;
                    m_activeExplosions[i] = vol;
                }
            }

            byte flags = (byte)((isIncendiary ? 0x01 : 0) | (noExplosionSound ? 0x02 : 0));
            int paramI32 = (int)MathF.Min(MathF.Max(explosionPower, 1f), int.MaxValue - 1);
            EmitWorldEvent(WorldEventType.ExplosionFx, center, paramI32, initialPressure, flags, 0u);
        }

        private void RegisterRemoteExplosionVolume(Vector3 center, float initialPressure, double lifetimeSeconds = RemoteExplosionVolumeLifetimeSeconds)
        {
            float radius = Math.Clamp(ComputeHostExplosionRadius(initialPressure) + 4f, 20f, 44f);
            double expiry = Time.FrameStartTime + lifetimeSeconds;

            for (int i = 0; i < m_remoteExplosions.Count; i++)
            {
                RemoteExplosionVolume existing = m_remoteExplosions[i];
                if (Vector3.DistanceSquared(existing.Center, center) < 4.0f)
                {
                    if (radius > existing.Radius) existing.Radius = radius;
                    if (expiry > existing.ExpiryTime) existing.ExpiryTime = expiry;
                    m_remoteExplosions[i] = existing;
                    return;
                }
            }

            m_remoteExplosions.Add(new RemoteExplosionVolume
            {
                Center = center,
                Radius = radius,
                ExpiryTime = expiry
            });
        }

        private bool IsInsideRemoteExplosionVolume(int x, int y, int z)
        {
            if (m_remoteExplosions.Count == 0) return false;

            double now = Time.FrameStartTime;
            Vector3 cellCenter = new(x + 0.5f, y + 0.5f, z + 0.5f);
            for (int i = 0; i < m_remoteExplosions.Count; i++)
            {
                RemoteExplosionVolume vol = m_remoteExplosions[i];
                if (now <= vol.ExpiryTime && Vector3.DistanceSquared(cellCenter, vol.Center) <= vol.Radius * vol.Radius)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Replays Host-authoritative explosion audiovisuals and camera/body shake on a Client
        /// without invoking SubsystemExplosions simulation or mutating local terrain. Also registers
        /// a remote explosion volume so incoming 0x02 air cells bypass DestroyCell drops.
        /// </summary>
        private void ApplyRemoteExplosionFx(in WorldEventFFI ev)
        {
            if (IsHost || !s_isGameplayActive) return;

            Vector3 center = new(ev.X, ev.Y, ev.Z);
            float initialPressure = ev.ParamF32 > 0f ? ev.ParamF32 : 80f;
            float totalPower = ev.ParamI32 > 0 ? (float)ev.ParamI32 : initialPressure * 50f;
            bool noSound = (ev.Flags & 0x02) != 0;

            // Register generous remote blast zone before same-frame 0x02 crater cells are applied.
            RegisterRemoteExplosionVolume(center, initialPressure);

            float listenerDist = float.MaxValue;

            // 1. Exact vanilla 3D explosion sound selection + speed-of-sound delay
            if (m_subsystemAudio != null)
            {
                listenerDist = m_subsystemAudio.CalculateListenerDistance(center);
                if (!noSound)
                {
                    string soundName;
                    float minDist;
                    if (totalPower > 2000000f)
                    {
                        soundName = "Audio/Explosion7";
                        minDist = 53f;
                    }
                    else if (totalPower > 400000f)
                    {
                        soundName = "Audio/Explosion6";
                        minDist = 45f;
                    }
                    else if (totalPower > 80000f)
                    {
                        soundName = "Audio/Explosion5";
                        minDist = 38f;
                    }
                    else if (totalPower > 16000f)
                    {
                        soundName = "Audio/Explosion4";
                        minDist = 32f;
                    }
                    else if (totalPower > 3500f)
                    {
                        soundName = "Audio/Explosion3";
                        minDist = 27f;
                    }
                    else if (totalPower > 80f)
                    {
                        soundName = "Audio/Explosion2";
                        minDist = 23f;
                    }
                    else
                    {
                        soundName = "Audio/Explosion1";
                        minDist = 20f;
                    }

                    float delay = m_subsystemAudio.CalculateDelay(listenerDist);
                    m_subsystemAudio.PlaySound(soundName, 1f, m_worldSimRandom.Float(-0.1f, 0.1f), center, minDist, delay);
                }
            }

            // 2. Explosion particle cloud within 96m (capped at 160 cells)
            ExplosionParticleSystem particleSystem = m_subsystemExplosions?.m_explosionParticleSystem;
            if (particleSystem != null && listenerDist < 96f)
            {
                int cx = (int)MathF.Floor(center.X);
                int cy = (int)MathF.Floor(center.Y);
                int cz = (int)MathF.Floor(center.Z);
                int r = Math.Clamp((int)MathF.Ceiling(1.5f + MathF.Pow(initialPressure, 0.35f)), 2, 7);
                int rSq = r * r;
                int emitted = 0;

                for (int dy = -r; dy <= r && emitted < 160; dy++)
                {
                    int py = cy + dy;
                    if ((uint)py >= WorldHeightCells) continue;

                    for (int dx = -r; dx <= r && emitted < 160; dx++)
                    {
                        for (int dz = -r; dz <= r && emitted < 160; dz++)
                        {
                            int dSq = dx * dx + dy * dy + dz * dz;
                            if (dSq > rSq) continue;

                            float norm = MathF.Sqrt(dSq) / r;
                            if (norm > 0.65f && m_worldSimRandom.Float(0f, 1f) < 0.45f) continue;

                            float strength = MathUtils.Saturate(1f - norm) * m_worldSimRandom.Float(0.4f, 1f);
                            if (strength < 0.2f) strength = 0.2f;

                            particleSystem.SetExplosionCell(new Point3(cx + dx, py, cz + dz), strength);
                            emitted++;
                        }
                    }
                }
            }

            // 3. Local camera / body shake (UnderExplosionStart only computes shake, no damage/impulse)
            ComponentPlayer localPlayer = m_subsystemPlayers != null && m_subsystemPlayers.PlayersData.Count > 0
                ? m_subsystemPlayers.PlayersData[0].ComponentPlayer
                : null;
            ComponentBody localBody = localPlayer?.ComponentBody;
            if (localBody != null)
            {
                m_isApplyingRemoteExplosionFx = true;
                try
                {
                    localBody.UnderExplosionStart(center, initialPressure);
                }
                finally
                {
                    m_isApplyingRemoteExplosionFx = false;
                }
            }
        }

        private bool IsFlammableCell(int x, int y, int z)
        {
            if ((uint)y >= WorldHeightCells) return false;
            Terrain terrain = m_subsystemTerrain?.Terrain;
            if (terrain == null) return false;

            int val = terrain.GetCellValueFast(x, y, z);
            int contents = Terrain.ExtractContents(val);
            return contents > 0
                && contents < BlocksManager.Blocks.Length
                && BlocksManager.Blocks[contents].GetFireDuration(val) > 0f;
        }

        /// <summary>
        /// Resolves the flammable solid block ignited by a FireBlock cell using Survivalcraft's
        /// exact fire data bitmask (bit 0 = +Z, bit 1 = +X, bit 2 = -Z, bit 3 = -X, data == 0 = -Y),
        /// falling back to a 5-neighbor scan for any flammable neighbor.
        /// </summary>
        private bool ResolveIgnitedFlammableBlock(int fx, int fy, int fz, int fireValue, out Point3 target)
        {
            int data = Terrain.ExtractData(fireValue);
            if ((data & 1) != 0 && IsFlammableCell(fx, fy, fz + 1)) { target = new Point3(fx, fy, fz + 1); return true; }
            if ((data & 2) != 0 && IsFlammableCell(fx + 1, fy, fz)) { target = new Point3(fx + 1, fy, fz); return true; }
            if ((data & 4) != 0 && IsFlammableCell(fx, fy, fz - 1)) { target = new Point3(fx, fy, fz - 1); return true; }
            if ((data & 8) != 0 && IsFlammableCell(fx - 1, fy, fz)) { target = new Point3(fx - 1, fy, fz); return true; }
            if (data == 0 && IsFlammableCell(fx, fy - 1, fz)) { target = new Point3(fx, fy - 1, fz); return true; }

            if (IsFlammableCell(fx, fy - 1, fz)) { target = new Point3(fx, fy - 1, fz); return true; }
            if (IsFlammableCell(fx, fy, fz + 1)) { target = new Point3(fx, fy, fz + 1); return true; }
            if (IsFlammableCell(fx + 1, fy, fz)) { target = new Point3(fx + 1, fy, fz); return true; }
            if (IsFlammableCell(fx, fy, fz - 1)) { target = new Point3(fx, fy, fz - 1); return true; }
            if (IsFlammableCell(fx - 1, fy, fz)) { target = new Point3(fx - 1, fy, fz); return true; }

            target = default;
            return false;
        }

        /// <summary>
        /// Phase 12.3.3: Immediately parks a Client FireData entry right when a FireBlock enters
        /// Client terrain (0x02/0x0D/local match) so SubsystemFireBlockBehavior.Update (UpdateOrder=0)
        /// can never run a 5-second autonomous expansion/burn-away cycle before TickWorldSimAuthority
        /// clears m_toExpand, preventing Client->Host FireIgnite echo storms and audio channel flood.
        /// </summary>
        private void ParkClientFireCell(int x, int y, int z)
        {
            if (!IsRoomActive || IsHost || m_subsystemFire?.m_fireData == null) return;
            if (m_subsystemFire.m_fireData.TryGetValue(new Point3(x, y, z), out SubsystemFireBlockBehavior.FireData fd) && fd != null)
            {
                fd.FireExpandability = 0f;
                if (fd.Time0 < 100f) fd.Time0 = 999f;
                if (fd.Time1 < 100f) fd.Time1 = 999f;
                if (fd.Time2 < 100f) fd.Time2 = 999f;
                if (fd.Time3 < 100f) fd.Time3 = 999f;
                if (fd.Time5 < 100f) fd.Time5 = 999f;
            }
        }

        /// <summary>
        /// Called on a connected Client when local gameplay places a FireBlock (MatchBlock.OnUse).
        /// Forwards the ignited flammable target block as FireIgnite (0x0E) so the Host runs
        /// SetCellOnFire authoritatively, registers m_fireData, and replicates fire spread and
        /// burn-away to the whole room. Client FireArrow / IncendiaryBomb already execute on Host via 0x11.
        /// </summary>
        private void TryForwardClientFireIgnite(int fx, int fy, int fz, int fireValue)
        {
            if (!IsRoomActive || IsHost || !s_isGameplayActive) return;

            // Never echo autonomous SubsystemFireBlockBehavior.Update 5-second spread/burn ticks back to Host.
            if (m_subsystemFire != null
                && ((m_subsystemFire.m_toExpand != null && m_subsystemFire.m_toExpand.Count > 0)
                    || (m_subsystemFire.m_toBurnAway != null && m_subsystemFire.m_toBurnAway.Count > 0)))
            {
                ParkClientFireCell(fx, fy, fz);
                return;
            }

            ComponentPlayer localPlayer = m_subsystemPlayers != null && m_subsystemPlayers.PlayersData.Count > 0
                ? m_subsystemPlayers.PlayersData[0].ComponentPlayer
                : null;
            if (localPlayer?.ComponentBody == null) return;

            // Local client FireBlock writes only come from MatchBlock within mining reach (12m).
            Vector3 fireCenter = new(fx + 0.5f, fy + 0.5f, fz + 0.5f);
            if (Vector3.DistanceSquared(fireCenter, localPlayer.ComponentBody.Position)
                > LocalEditReachMetres * LocalEditReachMetres)
            {
                ParkClientFireCell(fx, fy, fz);
                return;
            }

            ParkClientFireCell(fx, fy, fz);

            Point3 targetCell;
            if (!ResolveIgnitedFlammableBlock(fx, fy, fz, fireValue, out targetCell))
            {
                targetCell = new Point3(fx, fy, fz);
            }

            if (!ShouldAcceptDeduped(m_recentFireIgniteRequests, targetCell, Time.FrameStartTime, ClientFireIgniteDedupSeconds))
            {
                return;
            }

            EmitWorldEvent(
                WorldEventType.FireIgnite,
                new Vector3(targetCell.X + 0.5f, targetCell.Y + 0.5f, targetCell.Z + 0.5f),
                paramI32: fireValue,
                paramF32: 1f,
                flags: 1,
                extraU32: 0u);
        }

        /// <summary>
        /// Executes a Client FireIgnite (0x0E type 4) request inside the Host's authoritative
        /// SubsystemFireBlockBehavior.SetCellOnFire pipeline (outside s_terrainApplyDepth so every
        /// ignited FireBlock cell is recorded in SC-VoxelDB and broadcast to all peers).
        /// </summary>
        private void HandleClientFireIgniteRequest(in WorldEventFFI ev)
        {
            if (!IsHost || !IsRoomActive || !s_isGameplayActive || m_subsystemFire == null) return;
            if (!float.IsFinite(ev.X) || !float.IsFinite(ev.Y) || !float.IsFinite(ev.Z)) return;

            int bx = Terrain.ToCell(ev.X);
            int by = Terrain.ToCell(ev.Y);
            int bz = Terrain.ToCell(ev.Z);
            if ((uint)by >= WorldHeightCells) return;

            Vector3 reqPos = new(bx + 0.5f, by + 0.5f, bz + 0.5f);
            bool withinRange = false;
            if (m_puppets.TryGetValue(ev.PlayerId, out RemotePlayerPuppet requester) && requester?.Body != null)
            {
                withinRange = Vector3.DistanceSquared(reqPos, requester.Body.Position)
                    <= MaxClientFireIgniteDistance * MaxClientFireIgniteDistance;
            }
            else
            {
                withinRange = IsWithinPlayerRadius(bx, by, bz, 96f);
            }
            if (!withinRange) return;

            Point3 key = new(bx, by, bz);
            if (!ShouldAcceptDeduped(m_recentFireIgniteRequests, key, Time.FrameStartTime, ClientFireIgniteDedupSeconds))
            {
                return;
            }

            float expandability = float.IsFinite(ev.ParamF32) && ev.ParamF32 > 0f
                ? Math.Clamp(ev.ParamF32, 0.25f, 1f)
                : 1f;

            bool lit = m_subsystemFire.SetCellOnFire(bx, by, bz, expandability);
            if (!lit && ResolveIgnitedFlammableBlock(bx, by, bz, ev.ParamI32, out Point3 fallbackTarget))
            {
                lit = m_subsystemFire.SetCellOnFire(fallbackTarget.X, fallbackTarget.Y, fallbackTarget.Z, expandability);
            }

            if (lit)
            {
                PlayRemoteFireIgniteSound(in ev);
            }
        }

        /// <summary>
        /// Enforces Host-authoritative explosions and fire simulation.
        /// Called both from SubsystemMultiplayerBridge.Update and SC2NetCoreModLoader.SubsystemUpdate
        /// so Client suppression also catches state queued during SubsystemExplosions /
        /// SubsystemFireBlockBehavior earlier in the same frame.
        /// </summary>
        internal void TickWorldSimAuthority(float dt)
        {
            double now = Time.FrameStartTime;

            if (IsRoomActive && !IsHost)
            {
                InterceptAndForwardClientExplosions();

                for (int i = m_remoteExplosions.Count - 1; i >= 0; i--)
                {
                    if (now > m_remoteExplosions[i].ExpiryTime)
                    {
                        m_remoteExplosions.RemoveAt(i);
                    }
                }

                if (m_subsystemFire != null)
                {
                    m_subsystemFire.m_toBurnAway?.Clear();
                    m_subsystemFire.m_toExpand?.Clear();

                    Dictionary<Point3, SubsystemFireBlockBehavior.FireData> fireData = m_subsystemFire.m_fireData;
                    if (fireData != null && fireData.Count > 0)
                    {
                        foreach (SubsystemFireBlockBehavior.FireData fd in fireData.Values)
                        {
                            fd.FireExpandability = 0f;
                            if (fd.Time0 < 100f) fd.Time0 = 999f;
                            if (fd.Time1 < 100f) fd.Time1 = 999f;
                            if (fd.Time2 < 100f) fd.Time2 = 999f;
                            if (fd.Time3 < 100f) fd.Time3 = 999f;
                            if (fd.Time5 < 100f) fd.Time5 = 999f;
                        }
                    }
                }

                // Suppress autonomous client-side grass spread and spontaneous flower spawning
                // (SubsystemGrassBlockBehavior.OnPoll uses an unseeded local Random). The Host
                // replicates natural flora/grass changes within 48m via SC-VoxelDB + 0x02.
                m_subsystemGrass?.m_toUpdate?.Clear();
                return;
            }

            // Host / Solo: prune expired explosion volumes
            for (int i = m_activeExplosions.Count - 1; i >= 0; i--)
            {
                if (now > m_activeExplosions[i].ExpiryTime)
                {
                    m_activeExplosions.RemoveAt(i);
                }
            }

            // Fallback registration for explosions queued with no loaded ComponentBodies nearby
            List<SubsystemExplosions.ExplosionData> hostQueued = m_subsystemExplosions?.m_queuedExplosions;
            if (hostQueued != null && hostQueued.Count > 0)
            {
                for (int i = 0; i < hostQueued.Count; i++)
                {
                    SubsystemExplosions.ExplosionData ed = hostQueued[i];
                    RegisterActiveExplosion(
                        new Vector3(ed.X + 0.5f, ed.Y + 0.5f, ed.Z + 0.5f),
                        ed.Pressure,
                        ed.IsIncendiary,
                        ed.NoExplosionSound);
                }
            }

            // Phase 13.1: Smoothly drain any Host 0x02 block edits that overflowed Rust's 1024-entry
            // channel during large forest-fire pulses (at most once per frame).
            DrainHostBlockRetryQueue(now);

            // Guaranteed post-explosion and post-overflow SC-VoxelDB 0x0D incremental convergence:
            // once the Host finishes draining m_queuedExplosions after a blast, or after a wildfire
            // 0x02 queue overflow settles, push exact dirty sub-chunk deltas so Clients never diverge.
            bool explosionsSettled = hostQueued == null || hostQueued.Count == 0;
            bool explosionSyncReady = (m_postExplosionSyncPending || m_explosionOverflowNeedsSync) && explosionsSettled;
            bool overflowSyncReady = m_hostBlockOverflowNeedsSync
                && m_hostBlockRetryValues.Count == 0
                && (now - m_lastOverflowVoxelSyncTime) >= OverflowVoxelSyncCooldownSeconds;

            if ((explosionSyncReady || overflowSyncReady)
                && IsRoomActive
                && IsHost
                && m_puppets.Count > 0)
            {
                if (explosionSyncReady)
                {
                    m_postExplosionSyncPending = false;
                    m_explosionOverflowNeedsSync = false;
                }
                if (overflowSyncReady)
                {
                    m_hostBlockOverflowNeedsSync = false;
                    m_lastOverflowVoxelSyncTime = now;
                }
                foreach (byte peerId in m_puppets.Keys)
                {
                    NativeBridge.VoxelQueueFullSyncForPeer(peerId);
                }
            }
        }

        private void TrackHostFireCellTransition(int x, int y, int z, int oldContents, int newContents)
        {
            if (IsRoomActive && !IsHost) return;

            if (newContents == FireBlock.Index)
            {
                m_hostSyncedFireCells.Add(new Point3(x, y, z));
            }
            else if (oldContents == FireBlock.Index)
            {
                m_hostSyncedFireCells.Remove(new Point3(x, y, z));
            }
        }

        private bool HasAdjacentTrackedFireCell(int x, int y, int z)
        {
            if (m_hostSyncedFireCells.Count == 0) return false;
            return m_hostSyncedFireCells.Contains(new Point3(x + 1, y, z))
                || m_hostSyncedFireCells.Contains(new Point3(x - 1, y, z))
                || m_hostSyncedFireCells.Contains(new Point3(x, y, z + 1))
                || m_hostSyncedFireCells.Contains(new Point3(x, y, z - 1))
                || ((uint)(y + 1) < WorldHeightCells && m_hostSyncedFireCells.Contains(new Point3(x, y + 1, z)))
                || ((uint)(y - 1) < WorldHeightCells && m_hostSyncedFireCells.Contains(new Point3(x, y - 1, z)));
        }

        private void EnqueueHostBlockRetry(int x, int y, int z, int cellValue)
        {
            if (!IsHost || !IsRoomActive) return;

            Point3 key = new(x, y, z);
            if (m_hostBlockRetryValues.ContainsKey(key))
            {
                m_hostBlockRetryValues[key] = cellValue;
            }
            else if (m_hostBlockRetryValues.Count < MaxHostBlockRetryCapacity)
            {
                m_hostBlockRetryValues[key] = cellValue;
                m_hostBlockRetryOrder.Enqueue(key);
            }
            m_hostBlockOverflowNeedsSync = true;
        }

        private void DrainHostBlockRetryQueue(double now)
        {
            if (!IsHost || !IsRoomActive)
            {
                if (m_hostBlockRetryValues.Count > 0)
                {
                    m_hostBlockRetryValues.Clear();
                    m_hostBlockRetryOrder.Clear();
                }
                return;
            }

            if (m_hostBlockRetryValues.Count == 0) return;
            if (now == m_lastHostRetryDrainFrameTime) return;
            m_lastHostRetryDrainFrameTime = now;

            int sent = 0;
            while (sent < MaxHostBlockRetryDrainPerFrame && m_hostBlockRetryOrder.Count > 0)
            {
                Point3 key = m_hostBlockRetryOrder.Peek();
                if (!m_hostBlockRetryValues.TryGetValue(key, out int cellValue))
                {
                    m_hostBlockRetryOrder.Dequeue();
                    continue;
                }

                BlockChangeFFI retryChange = new()
                {
                    X = key.X,
                    Y = key.Y,
                    Z = key.Z,
                    CellValue = cellValue
                };

                if (!NativeBridge.PushBlockChange(retryChange))
                {
                    // Native queue is still saturated; preserve key at the head for next frame.
                    break;
                }

                m_hostBlockRetryOrder.Dequeue();
                m_hostBlockRetryValues.Remove(key);
                m_blockPushed++;
                sent++;
            }

            if (m_hostBlockRetryValues.Count == 0 && m_hostBlockRetryOrder.Count > 0)
            {
                m_hostBlockRetryOrder.Clear();
            }
        }

        private bool IsInsideActiveExplosionVolume(int x, int y, int z)
        {
            if (m_activeExplosions.Count == 0) return false;

            double now = Time.FrameStartTime;
            Vector3 cellCenter = new(x + 0.5f, y + 0.5f, z + 0.5f);
            for (int i = 0; i < m_activeExplosions.Count; i++)
            {
                ActiveExplosionVolume vol = m_activeExplosions[i];
                if (now <= vol.ExpiryTime && Vector3.DistanceSquared(cellCenter, vol.Center) <= vol.Radius * vol.Radius)
                {
                    return true;
                }
            }
            return false;
        }

        private bool IsWithinPlayerRadius(int x, int y, int z, float maxDist)
        {
            float maxDistSq = maxDist * maxDist;
            Vector3 cellCenter = new(x + 0.5f, y + 0.5f, z + 0.5f);

            ComponentPlayer localPlayer = m_subsystemPlayers != null && m_subsystemPlayers.PlayersData.Count > 0
                ? m_subsystemPlayers.PlayersData[0].ComponentPlayer
                : null;
            if (localPlayer?.ComponentBody != null
                && Vector3.DistanceSquared(cellCenter, localPlayer.ComponentBody.Position) <= maxDistSq)
            {
                return true;
            }

            foreach (RemotePlayerPuppet puppet in m_puppets.Values)
            {
                if (puppet.Body != null && Vector3.DistanceSquared(cellCenter, puppet.Body.Position) <= maxDistSq)
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsFlammableBlockBurnedByFire(int x, int y, int z, int oldCellValue, int oldContents, int newContents)
        {
            if (newContents != 0) return false;
            if (oldContents <= 0 || oldContents >= BlocksManager.Blocks.Length) return false;
            if (BlocksManager.Blocks[oldContents].GetFireDuration(oldCellValue) <= 0f) return false;

            Terrain terrain = m_subsystemTerrain?.Terrain;
            if (terrain == null) return false;

            int fireIndex = FireBlock.Index;
            if (Terrain.ExtractContents(terrain.GetCellValueFast(x + 1, y, z)) == fireIndex) return true;
            if (Terrain.ExtractContents(terrain.GetCellValueFast(x - 1, y, z)) == fireIndex) return true;
            if (Terrain.ExtractContents(terrain.GetCellValueFast(x, y, z + 1)) == fireIndex) return true;
            if (Terrain.ExtractContents(terrain.GetCellValueFast(x, y, z - 1)) == fireIndex) return true;
            if ((uint)(y + 1) < WorldHeightCells && Terrain.ExtractContents(terrain.GetCellValueFast(x, y + 1, z)) == fireIndex) return true;
            if ((uint)(y - 1) < WorldHeightCells && Terrain.ExtractContents(terrain.GetCellValueFast(x, y - 1, z)) == fireIndex) return true;

            return false;
        }

        private static bool IsHostAuthoritativeFloraOrWeatherBlock(int contents)
        {
            return contents == GrassBlock.Index
                || contents == TallGrassBlock.Index
                || contents == RedFlowerBlock.Index
                || contents == PurpleFlowerBlock.Index
                || contents == WhiteFlowerBlock.Index
                || contents == SnowBlock.Index
                || contents == IceBlock.Index;
        }

        private static bool IsHostAuthoritativeInteractiveStateBlock(int oldContents, int newContents)
        {
            if (IsFurnacePair(oldContents, newContents)) return true;
            if (oldContents != newContents) return false;
            if (newContents <= 0 || newContents >= BlocksManager.Blocks.Length) return false;
            if (newContents == SwitchBlock.Index
                || newContents == ButtonBlock.Index
                || newContents == CampfireBlock.Index
                || newContents == DispenserBlock.Index)
            {
                return true;
            }
            Block blk = BlocksManager.Blocks[newContents];
            return blk is DoorBlock || blk is TrapdoorBlock || blk is FenceGateBlock;
        }

        private bool IsHostAuthoritativeSimEdit(int x, int y, int z, int oldCellValue, int oldContents, int newContents)
        {
            if (IsRoomActive && !IsHost) return false;

            if (IsInsideActiveExplosionVolume(x, y, z))
            {
                return true;
            }

            // Phase 13.1: Always replicate FireBlock extinctions (FireBlock -> non-FireBlock) on Host
            // regardless of player distance, so parked FireBlock cells on Clients never burn forever
            // after players move beyond FireAuthorityPlayerRadius (64m).
            if (oldContents == FireBlock.Index && newContents != FireBlock.Index)
            {
                return s_isGameplayActive;
            }

            if (newContents == FireBlock.Index
                && (IsWithinPlayerRadius(x, y, z, FireAuthorityPlayerRadius)
                    || m_hostSyncedFireCells.Contains(new Point3(x, y, z))))
            {
                return true;
            }

            if (IsFlammableBlockBurnedByFire(x, y, z, oldCellValue, oldContents, newContents)
                && (IsWithinPlayerRadius(x, y, z, FireAuthorityPlayerRadius)
                    || HasAdjacentTrackedFireCell(x, y, z)))
            {
                return true;
            }

            // Phase 12.2: Host-authoritative FurnaceBlock <-> LitFurnaceBlock transitions, Campfire
            // fuel decay/resize, and electrically actuated Door/Trapdoor/FenceGate/Switch/Button
            // Data-state mutations within 48m of active players.
            if (s_isGameplayActive
                && IsHostAuthoritativeInteractiveStateBlock(oldContents, newContents)
                && IsWithinPlayerRadius(x, y, z, FireAuthorityPlayerRadius))
            {
                return true;
            }

            // Host-authoritative spontaneous flora growth (GrassBlock spread -> flowers/tall grass)
            // and live snow/ice changes within 48m of active players, strictly gated behind
            // s_isGameplayActive so startup chunk generation never floods SC-VoxelDB or 0x02.
            if (s_isGameplayActive
                && (IsHostAuthoritativeFloraOrWeatherBlock(newContents) || IsHostAuthoritativeFloraOrWeatherBlock(oldContents))
                && IsWithinPlayerRadius(x, y, z, FireAuthorityPlayerRadius))
            {
                return true;
            }

            return false;
        }

        private void OnHostBlockBroadcasted(int x, int y, int z, int oldContents, int newContents, int newValue, bool pushSucceeded)
        {
            if (!pushSucceeded)
            {
                if (IsInsideActiveExplosionVolume(x, y, z))
                {
                    m_explosionOverflowNeedsSync = true;
                }
                EnqueueHostBlockRetry(x, y, z, newValue);
            }
            else if (m_hostBlockRetryValues.Count > 0)
            {
                // Newer mutation for this cell already entered the wire; discard any stale queued retry.
                m_hostBlockRetryValues.Remove(new Point3(x, y, z));
            }

            if (IsRoomActive && IsHost && newContents == FireBlock.Index && oldContents != FireBlock.Index)
            {
                double now = Time.FrameStartTime;
                if (now - m_lastFireIgniteEventTime >= 0.25)
                {
                    m_lastFireIgniteEventTime = now;
                    EmitWorldEvent(
                        WorldEventType.FireIgnite,
                        new Vector3(x + 0.5f, y + 0.5f, z + 0.5f),
                        paramI32: newValue,
                        paramF32: 1f,
                        flags: 0);
                }
            }
        }
    }
}
