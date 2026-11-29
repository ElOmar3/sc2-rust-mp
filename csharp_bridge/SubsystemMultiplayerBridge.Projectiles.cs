using System;
using System.Collections.Generic;
using Engine;

namespace Game
{
    /// <summary>
    /// Phase 12.3 (Block B): Host-authoritative Projectile synchronization via Packet 0x11
    /// (56 B wire / 48 B ProjectileSyncFFI).
    /// - Host assigns monotonic net_ids to real projectiles (thrown bombs, arrows, bolts, spears,
    ///   stones, snowballs, musket bullets, dispenser shots), filters out explosion debris
    ///   (m_subsystemExplosions.m_generatedProjectiles), validates Client SpawnRequests (4),
    ///   broadcasts Spawn (1), throttled/stuck State (2), and Despawn (3), and lets vanilla Host
    ///   simulation own TurnIntoPickable (0x0B), bomb 5s fuses (0x0E), and body impacts (0x12).
    /// - Client intercepts local player projectiles in OnProjectileAdded, suppresses local
    ///   physics/collision/explosion while keeping vanilla ammo deduction, forwards SpawnRequest (4),
    ///   and spawns passive visual replicas from Host Spawn (1) (removing bomb replicas from
    ///   SubsystemBombBlockBehavior.m_projectiles after their smoke trail attaches so bombs never
    ///   detonate locally on Clients).
    /// </summary>
    public partial class SubsystemMultiplayerBridge
    {
        private SubsystemProjectiles m_subsystemProjectiles;
        private SubsystemBombBlockBehavior m_subsystemBombBlockBehavior;

        // Phase 12.3 Packet 0x11 telemetry counters (logged & reset every 2.5s in Hud.cs).
        private int m_proj11Tx;
        private int m_proj11Rx;
        private int m_proj11Rejected;

        private struct HostProjectileMeta
        {
            public uint NetId;
            public byte OwnerId;
            public bool IsFromDispenser;
            public bool IsBomb;
            public double SpawnRealTime;
            public double LastStateSentTime;
            public Vector3 LastSentPos;
            public Vector3 LastSentVel;
            public bool LastStuck;
            public bool LastNoChunk;
        }

        private uint m_nextProjectileNetId = 1;
        private readonly Dictionary<uint, Projectile> m_hostNetProjectiles = new();
        private readonly Dictionary<Projectile, HostProjectileMeta> m_hostProjectileMeta = new();
        private readonly HashSet<Projectile> m_hostIgnoredDebris = new();
        private readonly HashSet<Projectile> m_hostLiveProjectilesScratch = new();
        private readonly List<(Projectile projectile, HostProjectileMeta meta)> m_hostMissingProjectilesScratch = new();
        private readonly List<(float distSq, uint netId, Projectile projectile, HostProjectileMeta meta)> m_hostProjSnapshotScratch = new();
        private readonly List<Projectile> m_hostPendingUpdateScratch = new();

        private readonly Dictionary<uint, Projectile> m_clientNetProjectiles = new();
        private readonly Dictionary<Projectile, uint> m_clientProjectileToNetId = new();
        private readonly List<uint> m_clientStaleProjIdsScratch = new();

        private readonly ProjectileSyncFFI[] m_projectileSyncBuffer = new ProjectileSyncFFI[64];
        private const int ProjectilePollMaxRounds = 16;
        private bool m_isSpawningNetworkProjectile;

        // Validation & bandwidth limits (verified against Survivalcraft.dll IL).
        private const float HostProjectileMaxSpeed = 80.0f;
        private const float HostProjectileMaxAngularSpeed = 60.0f;
        private const float HostProjectileSpawnMaxDistance = 8.0f;
        private const float ProjectileSnapshotMaxDistance = 96.0f;
        private const int ProjectileSnapshotMaxItems = 64;
        private const double HostProjectileStateIntervalSeconds = 0.15;
        private const int HostMaxNonPlayerProjectilesPerTick = 8;

        private void InitProjectilesSubsystems()
        {
            m_subsystemProjectiles = Project.FindSubsystem<SubsystemProjectiles>(throwOnError: false);
            m_subsystemBombBlockBehavior = Project.FindSubsystem<SubsystemBombBlockBehavior>(throwOnError: false);
        }

        internal void ResetProjectilesState()
        {
            m_nextProjectileNetId = 1;
            m_hostNetProjectiles.Clear();
            m_hostProjectileMeta.Clear();
            m_hostIgnoredDebris.Clear();
            m_hostLiveProjectilesScratch.Clear();
            m_hostMissingProjectilesScratch.Clear();
            m_hostProjSnapshotScratch.Clear();
            m_hostPendingUpdateScratch.Clear();

            m_clientNetProjectiles.Clear();
            m_clientProjectileToNetId.Clear();
            m_clientStaleProjIdsScratch.Clear();

            m_isSpawningNetworkProjectile = false;
            m_proj11Tx = 0;
            m_proj11Rx = 0;
            m_proj11Rejected = 0;
        }

        private static bool IsBombBlockValue(int blockValue)
        {
            int contents = Terrain.ExtractContents(blockValue);
            if (contents <= 0 || contents >= BlocksManager.Blocks.Length) return false;
            Block block = BlocksManager.Blocks[contents];
            return block is BombBlock || block is IncendiaryBombBlock;
        }

        /// <summary>
        /// Phase 12.3.2: Derives incendiary status directly from the full BlockValue (Contents + Data).
        /// Vanilla SubsystemProjectiles.FireProjectileFast runs SubsystemBlockBehavior.OnFiredAsProjectile
        /// AFTER AddProjectile / ModLoader.OnProjectileAdded, so projectile.IsIncendiary is still false
        /// at interception time for ArrowBlock.ArrowType.FireArrow.
        /// </summary>
        private static bool IsFireArrowBlockValue(int blockValue)
        {
            int contents = Terrain.ExtractContents(blockValue);
            if (contents <= 0 || contents >= BlocksManager.Blocks.Length) return false;
            return BlocksManager.Blocks[contents] is ArrowBlock
                && ArrowBlock.GetArrowType(Terrain.ExtractData(blockValue)) == ArrowBlock.ArrowType.FireArrow;
        }

        private static bool IsIncendiaryProjectileValue(int blockValue)
        {
            int contents = Terrain.ExtractContents(blockValue);
            if (contents <= 0 || contents >= BlocksManager.Blocks.Length) return false;
            if (IsFireArrowBlockValue(blockValue)) return true;
            return BlocksManager.Blocks[contents] is IncendiaryBombBlock;
        }

        private bool EmitProjectileSync(in ProjectileSyncFFI data)
        {
            if (!IsRoomActive) return false;
            if (NativeBridge.PushProjectileSync(in data))
            {
                m_proj11Tx++;
                return true;
            }
            m_proj11Rejected++;
            return false;
        }

        internal bool TryGetHostProjectileMeta(Projectile projectile, out byte ownerId, out bool isFromDispenser, out double spawnRealTime)
        {
            if (projectile != null && m_hostProjectileMeta.TryGetValue(projectile, out HostProjectileMeta meta))
            {
                ownerId = meta.OwnerId;
                isFromDispenser = meta.IsFromDispenser;
                spawnRealTime = meta.SpawnRealTime;
                return true;
            }
            ownerId = 0;
            isFromDispenser = projectile?.Creator is ComponentDispenser;
            spawnRealTime = 0.0;
            return false;
        }

        /// <summary>
        /// Called from ModLoader.OnProjectileAdded (fires inside SubsystemProjectiles.AddProjectile
        /// before the projectile enters m_projectiles). On a connected Client, intercepts local
        /// player shots/throws, forwards SpawnRequest (0x11 action 4) to the Host, and suppresses
        /// local simulation while letting vanilla deduct ammo and play the local throw/fire sound.
        /// </summary>
        internal void OnAuthoritativeProjectileAdded(Projectile projectile)
        {
            if (projectile == null || !IsRoomActive) return;

            if (IsHost)
            {
                // Still emit ToolUse audio event for Host's own shots (Phase 11).
                OnLocalProjectileAdded(projectile);
                return;
            }

            // Client path: allow passive replicas created by ApplyClientProjectileSpawn.
            if (m_isSpawningNetworkProjectile) return;

            ComponentPlayer localPlayer = GetLocalPlayerForEvents();
            bool isLocalPlayerShot = localPlayer != null
                && s_isGameplayActive
                && (ReferenceEquals(projectile.Owner, localPlayer)
                    || (localPlayer.Entity != null && ReferenceEquals(projectile.OwnerEntity, localPlayer.Entity)));

            if (isLocalPlayerShot)
            {
                // Emit ToolUse audio event for remote peers (bow/crossbow/musket/throw sound).
                OnLocalProjectileAdded(projectile);

                Vector3 pos = projectile.Position;
                Vector3 vel = projectile.Velocity;
                Vector3 angVel = projectile.AngularVelocity;
                if (projectile.Value != 0 && IsFiniteVector3(pos) && IsFiniteVector3(vel) && IsFiniteVector3(angVel))
                {
                    bool isIncendiary = projectile.IsIncendiary || IsIncendiaryProjectileValue(projectile.Value);
                    byte reqFlags = isIncendiary ? (byte)ProjectileFlags.IsIncendiary : (byte)0;

                    EmitProjectileSync(new ProjectileSyncFFI
                    {
                        Action = (byte)ProjectileAction.SpawnRequest,
                        OwnerId = LocalPlayerId,
                        Flags = reqFlags,
                        Reserved = 0,
                        NetId = 0,
                        ItemValue = projectile.Value,
                        X = pos.X,
                        Y = pos.Y,
                        Z = pos.Z,
                        VX = vel.X,
                        VY = vel.Y,
                        VZ = vel.Z,
                        AVX = angVel.X,
                        AVY = angVel.Y,
                        AVZ = angVel.Z
                    });
                }
            }

            // Neutralize local Client projectile immediately so only the Host simulates impacts,
            // bomb fuses, and TurnIntoPickable. Keep the object non-null so vanilla FireProjectile
            // still deducts 1 item/arrow/bullet from the Client's inventory.
            projectile.ToRemove = true;
            projectile.BodyCollidable = false;
            projectile.TerrainCollidable = false;
            projectile.IsIncendiary = false;
            projectile.ProjectileStoppedAction = ProjectileStoppedAction.Disappear;
            projectile.Velocity = Vector3.Zero;
        }

        /// <summary>
        /// ModLoader.OnProjectileHitTerrain hook: prevents passive Client projectile replicas from
        /// triggering block behaviors, destroying cells, or spawning ghost stuck Pickables.
        /// </summary>
        internal void OnProjectileHitTerrainHook(
            Projectile projectile,
            ref bool triggerBlocksBehavior,
            ref bool destroyCell,
            ref bool projectileGetStuck)
        {
            if (!IsRoomActive || IsHost || projectile == null) return;

            triggerBlocksBehavior = false;
            destroyCell = false;
            projectileGetStuck = false;
        }

        /// <summary>
        /// ModLoader.OnDispenserShoot hook: on a connected Client, suppresses autonomous local
        /// dispenser shooting (Host owns dispensers via 0x10 + 0x11).
        /// </summary>
        internal void OnDispenserShootHook(ref Projectile projectile, ref bool canDispensePickable, ref int removeSlotCount)
        {
            if (!IsRoomActive || IsHost) return;

            projectile = null;
            canDispensePickable = false;
            removeSlotCount = 0;
        }

        /// <summary>
        /// Per-frame authoritative 0x11 projectile tick (called from SubsystemMultiplayerBridge.Update).
        /// </summary>
        private void TickAuthoritativeProjectiles(float dt)
        {
            if (!IsRoomActive || m_subsystemProjectiles == null)
            {
                if (m_hostNetProjectiles.Count > 0 || m_clientNetProjectiles.Count > 0)
                {
                    ResetProjectilesState();
                }
                return;
            }

            if (IsHost)
            {
                HandleIncomingHostProjectileEvents();
                SyncHostProjectileRegistry();
            }
            else
            {
                HandleIncomingClientProjectileEvents();
                SweepClientStrayProjectiles();
            }
        }

        // =========================================================================================
        // HOST AUTHORITATIVE PROJECTILE PIPELINE
        // =========================================================================================

        private void HandleIncomingHostProjectileEvents()
        {
            int rounds = 0;
            int polled;
            do
            {
                polled = NativeBridge.PollProjectileSync(m_projectileSyncBuffer);
                for (int i = 0; i < polled; i++)
                {
                    ref readonly ProjectileSyncFFI ev = ref m_projectileSyncBuffer[i];
                    m_proj11Rx++;
                    try
                    {
                        if ((ProjectileAction)ev.Action == ProjectileAction.SpawnRequest)
                        {
                            HandleHostProjectileSpawnRequest(in ev);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[SC2-NetCore] Host 0x11 event (action={ev.Action}, owner={ev.OwnerId}) failed: {ex.Message}");
                    }
                }
                rounds++;
            }
            while (polled == m_projectileSyncBuffer.Length && rounds < ProjectilePollMaxRounds);
        }

        private void HandleHostProjectileSpawnRequest(in ProjectileSyncFFI ev)
        {
            if (!IsHost || !s_isGameplayActive || m_subsystemProjectiles == null) return;
            if (ev.OwnerId == 0 || ev.OwnerId > 7 || ev.ItemValue == 0) return;

            int contents = Terrain.ExtractContents(ev.ItemValue);
            if (contents <= 0 || contents >= BlocksManager.Blocks.Length) return;

            Vector3 pos = new(ev.X, ev.Y, ev.Z);
            Vector3 vel = new(ev.VX, ev.VY, ev.VZ);
            Vector3 angVel = new(ev.AVX, ev.AVY, ev.AVZ);
            if (!IsFiniteVector3(pos) || !IsFiniteVector3(vel) || !IsFiniteVector3(angVel)) return;

            float speedSq = vel.LengthSquared();
            if (speedSq > HostProjectileMaxSpeed * HostProjectileMaxSpeed)
            {
                vel = Vector3.Normalize(vel) * HostProjectileMaxSpeed;
            }
            float angSq = angVel.LengthSquared();
            if (angSq > HostProjectileMaxAngularSpeed * HostProjectileMaxAngularSpeed)
            {
                angVel = Vector3.Normalize(angVel) * HostProjectileMaxAngularSpeed;
            }

            if (!m_puppets.TryGetValue(ev.OwnerId, out RemotePlayerPuppet ownerPuppet) || ownerPuppet?.Body == null)
            {
                return;
            }
            if (ownerPuppet.IsDead) return;

            if (Vector3.DistanceSquared(pos, ownerPuppet.Body.Position)
                > HostProjectileSpawnMaxDistance * HostProjectileSpawnMaxDistance)
            {
                return;
            }

            // Spawn the real authoritative projectile on the Host owned by the Client's puppet creature.
            Projectile created = m_subsystemProjectiles.AddProjectile(
                ev.ItemValue,
                pos,
                vel,
                angVel,
                ownerPuppet.Creature);

            if (created == null) return;

            // Phase 12.3.2: Vanilla SubsystemProjectiles.FireProjectileFast invokes OnFiredAsProjectile
            // on all block behaviors AFTER AddProjectile — that is where SubsystemArrowBlockBehavior sets
            // FireArrow's IsIncendiary = true, ProjectileStoppedAction = Disappear, and SmokeTrailParticleSystem
            // (and where SubsystemFireworksBlockBehavior configures fireworks trails & detonation timers).
            SubsystemBlockBehavior[] behaviors = m_subsystemProjectiles.m_subsystemBlockBehaviors?.GetBlockBehaviors(contents);
            if (behaviors != null)
            {
                for (int i = 0; i < behaviors.Length; i++)
                {
                    behaviors[i].OnFiredAsProjectile(created);
                }
            }

            // Guarantee incendiary flag & smoke trail for FireArrow or explicitly flagged incendiary projectiles
            // (bombs keep their 5s fuse in SubsystemBombBlockBehavior -> incendiary TryExplodeBlock).
            bool isBomb = IsBombBlockValue(ev.ItemValue);
            bool isFireArrow = IsFireArrowBlockValue(ev.ItemValue);
            bool isIncendiary = created.IsIncendiary
                || (ev.Flags & (byte)ProjectileFlags.IsIncendiary) != 0
                || isFireArrow;
            if (!isBomb && isIncendiary)
            {
                created.IsIncendiary = true;
                if (isFireArrow)
                {
                    created.ProjectileStoppedAction = ProjectileStoppedAction.Disappear;
                }
                if (created.TrailParticleSystem == null && BlocksManager.Blocks[contents] is ArrowBlock)
                {
                    m_subsystemProjectiles.AddTrail(
                        created,
                        Vector3.Zero,
                        new SmokeTrailParticleSystem(20, 0.5f, float.MaxValue, Color.White));
                }
            }

            // Ignore the shooter's own puppet body on spawn so point-blank throws/arrows clear smoothly.
            if (created.BodiesToIgnore != null && ownerPuppet.Body != null && !created.BodiesToIgnore.Contains(ownerPuppet.Body))
            {
                created.BodiesToIgnore.Add(ownerPuppet.Body);
            }

            RegisterAndBroadcastHostProjectile(created, ev.OwnerId, isFromDispenser: false, emitBroadcast: true);
        }

        private void RegisterAndBroadcastHostProjectile(Projectile p, byte ownerId, bool isFromDispenser, bool emitBroadcast)
        {
            if (p == null || m_hostProjectileMeta.ContainsKey(p)) return;

            uint netId = m_nextProjectileNetId++;
            if (m_nextProjectileNetId == 0) m_nextProjectileNetId = 1;

            bool isBomb = IsBombBlockValue(p.Value);
            double now = Time.RealTime;
            HostProjectileMeta meta = new()
            {
                NetId = netId,
                OwnerId = ownerId,
                IsFromDispenser = isFromDispenser,
                IsBomb = isBomb,
                SpawnRealTime = now,
                LastStateSentTime = now,
                LastSentPos = p.Position,
                LastSentVel = p.Velocity,
                LastStuck = false,
                LastNoChunk = p.NoChunk
            };

            m_hostNetProjectiles[netId] = p;
            m_hostProjectileMeta[p] = meta;

            if (emitBroadcast)
            {
                byte flags = 0;
                if (p.NoChunk) flags |= (byte)ProjectileFlags.NoChunk;
                if (isFromDispenser) flags |= (byte)ProjectileFlags.IsFromDispenser;
                if (p.IsIncendiary || IsIncendiaryProjectileValue(p.Value)) flags |= (byte)ProjectileFlags.IsIncendiary;

                EmitProjectileSync(new ProjectileSyncFFI
                {
                    Action = (byte)ProjectileAction.Spawn,
                    OwnerId = ownerId,
                    Flags = flags,
                    Reserved = 0,
                    NetId = netId,
                    ItemValue = p.Value,
                    X = p.Position.X,
                    Y = p.Position.Y,
                    Z = p.Position.Z,
                    VX = p.Velocity.X,
                    VY = p.Velocity.Y,
                    VZ = p.Velocity.Z,
                    AVX = p.AngularVelocity.X,
                    AVY = p.AngularVelocity.Y,
                    AVZ = p.AngularVelocity.Z
                });
            }
        }

        private bool IsExplosionDebrisProjectile(Projectile p)
        {
            if (p == null) return true;
            if (m_hostIgnoredDebris.Contains(p)) return true;
            if (m_subsystemExplosions?.m_generatedProjectiles != null
                && m_subsystemExplosions.m_generatedProjectiles.ContainsKey(p))
            {
                m_hostIgnoredDebris.Add(p);
                return true;
            }
            if (p.ProjectileStoppedAction == ProjectileStoppedAction.Disappear
                && p.Owner == null
                && !(p.Creator is ComponentDispenser)
                && !IsBombBlockValue(p.Value))
            {
                m_hostIgnoredDebris.Add(p);
                return true;
            }
            return false;
        }

        private void SyncHostProjectileRegistry(bool emitBroadcast = true)
        {
            if (m_subsystemProjectiles == null) return;

            double now = Time.RealTime;
            int nonPlayerSpawnedThisTick = 0;
            m_hostLiveProjectilesScratch.Clear();
            m_hostPendingUpdateScratch.Clear();

            foreach (Projectile p in m_subsystemProjectiles.Projectiles)
            {
                if (p == null || p.ToRemove || p.Value == 0) continue;

                if (m_hostProjectileMeta.TryGetValue(p, out HostProjectileMeta meta))
                {
                    m_hostLiveProjectilesScratch.Add(p);

                    // Release shooter self-ignore after 0.25s so arrows shot straight up can hit back down.
                    if (meta.OwnerId != 0
                        && now - meta.SpawnRealTime >= 0.25
                        && p.BodiesToIgnore != null
                        && p.BodiesToIgnore.Count > 0
                        && m_puppets.TryGetValue(meta.OwnerId, out RemotePlayerPuppet op)
                        && op?.Body != null)
                    {
                        p.BodiesToIgnore.Remove(op.Body);
                    }

                    if (emitBroadcast)
                    {
                        m_hostPendingUpdateScratch.Add(p);
                    }
                    continue;
                }

                if (IsExplosionDebrisProjectile(p)) continue;

                bool isFromDispenser = p.Creator is ComponentDispenser;
                bool isHostPlayer = p.Owner != null;
                if (!isHostPlayer && !isFromDispenser)
                {
                    // Cap ambient/cascade non-player projectiles per tick to protect UDP bandwidth.
                    if (nonPlayerSpawnedThisTick >= HostMaxNonPlayerProjectilesPerTick)
                    {
                        m_hostIgnoredDebris.Add(p);
                        continue;
                    }
                    nonPlayerSpawnedThisTick++;
                }

                m_hostLiveProjectilesScratch.Add(p);
                RegisterAndBroadcastHostProjectile(p, ownerId: 0, isFromDispenser: isFromDispenser, emitBroadcast: emitBroadcast);
            }

            // Broadcast State (2) when a projectile slows/bounces/sticks or for active bombs.
            for (int i = 0; i < m_hostPendingUpdateScratch.Count; i++)
            {
                Projectile p = m_hostPendingUpdateScratch[i];
                if (!m_hostProjectileMeta.TryGetValue(p, out HostProjectileMeta meta)) continue;

                float velSq = p.Velocity.LengthSquared();
                bool isStuck = !meta.IsBomb && velSq < 0.04f && (now - meta.SpawnRealTime) > 0.10;
                bool stuckTransition = isStuck && !meta.LastStuck;
                bool noChunkChanged = p.NoChunk != meta.LastNoChunk;
                bool intervalReady = (now - meta.LastStateSentTime) >= HostProjectileStateIntervalSeconds;
                bool significantDelta = Vector3.DistanceSquared(p.Position, meta.LastSentPos) > 0.09f
                    || Vector3.DistanceSquared(p.Velocity, meta.LastSentVel) > 2.25f;

                if (stuckTransition || noChunkChanged || (intervalReady && (meta.IsBomb || significantDelta)))
                {
                    byte flags = 0;
                    if (isStuck) flags |= (byte)ProjectileFlags.IsStuck;
                    if (p.NoChunk) flags |= (byte)ProjectileFlags.NoChunk;
                    if (meta.IsFromDispenser) flags |= (byte)ProjectileFlags.IsFromDispenser;

                    EmitProjectileSync(new ProjectileSyncFFI
                    {
                        Action = (byte)ProjectileAction.State,
                        OwnerId = meta.OwnerId,
                        Flags = flags,
                        Reserved = 0,
                        NetId = meta.NetId,
                        ItemValue = p.Value,
                        X = p.Position.X,
                        Y = p.Position.Y,
                        Z = p.Position.Z,
                        VX = p.Velocity.X,
                        VY = p.Velocity.Y,
                        VZ = p.Velocity.Z,
                        AVX = p.AngularVelocity.X,
                        AVY = p.AngularVelocity.Y,
                        AVZ = p.AngularVelocity.Z
                    });

                    meta.LastStateSentTime = now;
                    meta.LastSentPos = p.Position;
                    meta.LastSentVel = p.Velocity;
                    meta.LastStuck = isStuck;
                    meta.LastNoChunk = p.NoChunk;
                    m_hostProjectileMeta[p] = meta;
                }
            }
            m_hostPendingUpdateScratch.Clear();

            // Detect vanished/despawned projectiles and emit Despawn (3).
            m_hostMissingProjectilesScratch.Clear();
            foreach (KeyValuePair<Projectile, HostProjectileMeta> entry in m_hostProjectileMeta)
            {
                if (!m_hostLiveProjectilesScratch.Contains(entry.Key))
                {
                    m_hostMissingProjectilesScratch.Add((entry.Key, entry.Value));
                }
            }

            for (int i = 0; i < m_hostMissingProjectilesScratch.Count; i++)
            {
                (Projectile vanished, HostProjectileMeta meta) = m_hostMissingProjectilesScratch[i];
                m_hostProjectileMeta.Remove(vanished);
                m_hostNetProjectiles.Remove(meta.NetId);

                if (emitBroadcast)
                {
                    EmitProjectileSync(new ProjectileSyncFFI
                    {
                        Action = (byte)ProjectileAction.Despawn,
                        OwnerId = meta.OwnerId,
                        Flags = 0,
                        Reserved = 0,
                        NetId = meta.NetId,
                        ItemValue = vanished.Value,
                        X = vanished.Position.X,
                        Y = vanished.Position.Y,
                        Z = vanished.Position.Z,
                        VX = 0f,
                        VY = 0f,
                        VZ = 0f,
                        AVX = 0f,
                        AVY = 0f,
                        AVZ = 0f
                    });
                }
            }

            m_hostMissingProjectilesScratch.Clear();
            m_hostLiveProjectilesScratch.Clear();

            if (m_hostIgnoredDebris.Count > 256)
            {
                m_hostIgnoredDebris.RemoveWhere(static pr => pr == null || pr.ToRemove);
            }
        }

        private void SendProjectilesSnapshotToPeer(byte peerId, Vector3 referencePos)
        {
            if (!IsHost || !IsRoomActive || peerId == 0 || peerId > 7 || m_subsystemProjectiles == null)
            {
                return;
            }

            SyncHostProjectileRegistry(emitBroadcast: false);
            if (m_hostProjectileMeta.Count == 0) return;

            m_hostProjSnapshotScratch.Clear();
            float maxDistSq = ProjectileSnapshotMaxDistance * ProjectileSnapshotMaxDistance;
            foreach (KeyValuePair<Projectile, HostProjectileMeta> entry in m_hostProjectileMeta)
            {
                Projectile p = entry.Key;
                if (p == null || p.ToRemove || p.Value == 0) continue;
                float distSq = Vector3.DistanceSquared(p.Position, referencePos);
                if (distSq <= maxDistSq)
                {
                    m_hostProjSnapshotScratch.Add((distSq, entry.Value.NetId, p, entry.Value));
                }
            }

            if (m_hostProjSnapshotScratch.Count == 0) return;

            m_hostProjSnapshotScratch.Sort(static (a, b) => a.distSq.CompareTo(b.distSq));
            int limit = Math.Min(m_hostProjSnapshotScratch.Count, ProjectileSnapshotMaxItems);
            for (int i = 0; i < limit; i++)
            {
                (_, uint netId, Projectile p, HostProjectileMeta meta) = m_hostProjSnapshotScratch[i];
                byte flags = (byte)ProjectileFlags.IsSnapshot;
                if (meta.LastStuck) flags |= (byte)ProjectileFlags.IsStuck;
                if (p.NoChunk) flags |= (byte)ProjectileFlags.NoChunk;
                if (meta.IsFromDispenser) flags |= (byte)ProjectileFlags.IsFromDispenser;
                if (p.IsIncendiary || IsIncendiaryProjectileValue(p.Value)) flags |= (byte)ProjectileFlags.IsIncendiary;

                EmitProjectileSync(new ProjectileSyncFFI
                {
                    Action = (byte)ProjectileAction.Spawn,
                    OwnerId = peerId,
                    Flags = flags,
                    Reserved = 0,
                    NetId = netId,
                    ItemValue = p.Value,
                    X = p.Position.X,
                    Y = p.Position.Y,
                    Z = p.Position.Z,
                    VX = p.Velocity.X,
                    VY = p.Velocity.Y,
                    VZ = p.Velocity.Z,
                    AVX = p.AngularVelocity.X,
                    AVY = p.AngularVelocity.Y,
                    AVZ = p.AngularVelocity.Z
                });
            }

            m_hostProjSnapshotScratch.Clear();
        }

        // =========================================================================================
        // CLIENT PASSIVE PROJECTILE REPLICA PIPELINE
        // =========================================================================================

        private void HandleIncomingClientProjectileEvents()
        {
            int rounds = 0;
            int polled;
            do
            {
                polled = NativeBridge.PollProjectileSync(m_projectileSyncBuffer);
                for (int i = 0; i < polled; i++)
                {
                    ref readonly ProjectileSyncFFI ev = ref m_projectileSyncBuffer[i];
                    m_proj11Rx++;
                    try
                    {
                        switch ((ProjectileAction)ev.Action)
                        {
                            case ProjectileAction.Spawn:
                                ApplyClientProjectileSpawn(in ev);
                                break;
                            case ProjectileAction.State:
                                ApplyClientProjectileState(in ev);
                                break;
                            case ProjectileAction.Despawn:
                                ApplyClientProjectileDespawn(ev.NetId);
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[SC2-NetCore] Client 0x11 event (action={ev.Action}, net_id={ev.NetId}) failed: {ex.Message}");
                    }
                }
                rounds++;
            }
            while (polled == m_projectileSyncBuffer.Length && rounds < ProjectilePollMaxRounds);
        }

        private void ApplyClientProjectileSpawn(in ProjectileSyncFFI ev)
        {
            if (ev.NetId == 0 || ev.ItemValue == 0 || m_subsystemProjectiles == null) return;
            if (m_clientNetProjectiles.ContainsKey(ev.NetId)) return;

            int contents = Terrain.ExtractContents(ev.ItemValue);
            if (contents <= 0 || contents >= BlocksManager.Blocks.Length) return;

            Vector3 pos = new(ev.X, ev.Y, ev.Z);
            Vector3 vel = new(ev.VX, ev.VY, ev.VZ);
            Vector3 angVel = new(ev.AVX, ev.AVY, ev.AVZ);
            if (!IsFiniteVector3(pos) || !IsFiniteVector3(vel) || !IsFiniteVector3(angVel)) return;

            Projectile replica = null;
            m_isSpawningNetworkProjectile = true;
            try
            {
                replica = m_subsystemProjectiles.AddProjectile(ev.ItemValue, pos, vel, angVel, null);
            }
            finally
            {
                m_isSpawningNetworkProjectile = false;
            }

            if (replica == null) return;

            bool isBomb = IsBombBlockValue(ev.ItemValue);
            bool isStuck = (ev.Flags & (byte)ProjectileFlags.IsStuck) != 0;
            bool isFromDispenser = (ev.Flags & (byte)ProjectileFlags.IsFromDispenser) != 0;
            bool isSnapshot = (ev.Flags & (byte)ProjectileFlags.IsSnapshot) != 0;

            // Keep replica 100% passive: never damages local bodies, never ignites fire, never spawns
            // local Pickables, and bombs never trigger local fuses/explosions (smoke trail already attached).
            replica.BodyCollidable = false;
            replica.IsIncendiary = false;
            replica.ProjectileStoppedAction = isBomb ? ProjectileStoppedAction.DoNothing : ProjectileStoppedAction.Disappear;
            replica.MaxTimeExist = 120f;
            replica.NoChunk = (ev.Flags & (byte)ProjectileFlags.NoChunk) != 0;

            if (isBomb)
            {
                m_subsystemBombBlockBehavior?.m_projectiles?.Remove(replica);
            }
            else if (((ev.Flags & (byte)ProjectileFlags.IsIncendiary) != 0 || IsFireArrowBlockValue(ev.ItemValue))
                && replica.TrailParticleSystem == null)
            {
                // Visual smoke trail for FireArrow replicas (physics/ignition remain Host-authoritative).
                m_subsystemProjectiles.AddTrail(
                    replica,
                    Vector3.Zero,
                    new SmokeTrailParticleSystem(20, 0.5f, float.MaxValue, Color.White));
            }

            if (isStuck)
            {
                replica.Velocity = Vector3.Zero;
                replica.AngularVelocity = Vector3.Zero;
                replica.Gravity = 0f;
                replica.TerrainCollidable = false;
            }

            if (isFromDispenser && !isSnapshot && m_subsystemAudio != null && IsSoundAudible3D(pos, 4f, 2f))
            {
                m_subsystemAudio.PlaySound("Audio/DispenserShoot", 1f, 0f, pos, 4f, true);
            }

            m_clientNetProjectiles[ev.NetId] = replica;
            m_clientProjectileToNetId[replica] = ev.NetId;
        }

        private void ApplyClientProjectileState(in ProjectileSyncFFI ev)
        {
            if (ev.NetId == 0) return;
            if (!m_clientNetProjectiles.TryGetValue(ev.NetId, out Projectile replica) || replica == null || replica.ToRemove)
            {
                return;
            }

            Vector3 pos = new(ev.X, ev.Y, ev.Z);
            Vector3 vel = new(ev.VX, ev.VY, ev.VZ);
            Vector3 angVel = new(ev.AVX, ev.AVY, ev.AVZ);
            if (!IsFiniteVector3(pos) || !IsFiniteVector3(vel) || !IsFiniteVector3(angVel)) return;

            bool isStuck = (ev.Flags & (byte)ProjectileFlags.IsStuck) != 0;
            replica.Position = pos;
            replica.NoChunk = (ev.Flags & (byte)ProjectileFlags.NoChunk) != 0;

            if (isStuck)
            {
                replica.Velocity = Vector3.Zero;
                replica.AngularVelocity = Vector3.Zero;
                replica.Gravity = 0f;
                replica.TerrainCollidable = false;
                replica.ProjectileStoppedAction = ProjectileStoppedAction.DoNothing;
            }
            else
            {
                replica.Velocity = vel;
                replica.AngularVelocity = angVel;
            }
        }

        private void ApplyClientProjectileDespawn(uint netId)
        {
            if (netId == 0) return;
            if (!m_clientNetProjectiles.TryGetValue(netId, out Projectile replica)) return;

            m_clientNetProjectiles.Remove(netId);
            if (replica != null)
            {
                m_clientProjectileToNetId.Remove(replica);
                m_subsystemBombBlockBehavior?.m_projectiles?.Remove(replica);
                replica.ToRemove = true;
            }
        }

        private void SweepClientStrayProjectiles()
        {
            if (m_subsystemProjectiles == null) return;

            // Ensure no bomb projectile can ever detonate locally on a Client.
            if (m_subsystemBombBlockBehavior?.m_projectiles != null && m_subsystemBombBlockBehavior.m_projectiles.Count > 0)
            {
                m_subsystemBombBlockBehavior.m_projectiles.Clear();
            }

            foreach (Projectile p in m_subsystemProjectiles.Projectiles)
            {
                if (p == null || p.ToRemove) continue;
                if (!m_clientProjectileToNetId.ContainsKey(p))
                {
                    p.ToRemove = true;
                    p.BodyCollidable = false;
                    p.TerrainCollidable = false;
                    p.IsIncendiary = false;
                }
            }

            if (m_clientNetProjectiles.Count > 0)
            {
                m_clientStaleProjIdsScratch.Clear();
                foreach (KeyValuePair<uint, Projectile> entry in m_clientNetProjectiles)
                {
                    if (entry.Value == null || entry.Value.ToRemove)
                    {
                        m_clientStaleProjIdsScratch.Add(entry.Key);
                    }
                }
                for (int i = 0; i < m_clientStaleProjIdsScratch.Count; i++)
                {
                    uint id = m_clientStaleProjIdsScratch[i];
                    if (m_clientNetProjectiles.TryGetValue(id, out Projectile dead))
                    {
                        if (dead != null) m_clientProjectileToNetId.Remove(dead);
                        m_clientNetProjectiles.Remove(id);
                    }
                }
                m_clientStaleProjIdsScratch.Clear();
            }
        }
    }
}
