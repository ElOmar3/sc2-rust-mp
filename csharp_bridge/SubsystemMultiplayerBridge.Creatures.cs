using System;
using System.Collections.Generic;
using System.Text;
using Engine;
using GameEntitySystem;
using TemplatesDatabase;

namespace Game
{
    /// <summary>
    /// Phase 13 (Block C): Host-authoritative Fauna &amp; Living Creature Synchronization via Packet 0x0C
    /// (64 B wire / 56 B CreatureSyncFFI, hybrid reliability: ACK 0x04 for Spawn/Despawn/Event/AttackRequest,
    /// fire-and-forget for State).
    /// - Builds a deterministic FNV-1a 64-bit template registry from DatabaseManager.m_valueDictionaries
    ///   (all ComponentCreature templates excluding players/puppets).
    /// - Host tracks up to 40 real creatures within 48m (56m exit hysteresis) around Host or any
    ///   connected RemotePlayerPuppet, emits adaptive State updates (10 Hz <= 16m, 4 Hz 16-48m) with
    ///   dirty filtering, broadcasts hurt/death/3D sound Events, serves unicast Spawn snapshots on peer
    ///   join/reconnect, and arbitrates Client melee AttackRequests (<= 7.5m, >= 0.25s, <= 40 power).
    /// - Client instantiates passive animated creature puppets (AI parked, ComponentBody physics skipped
    ///   via UpdateComponentBody while keeping hitboxes and kinematic immersion splashes, zero phantom
    ///   ComponentLoot/DeadBeforeDrops drops), interpolates smoothly, drives all 5 vanilla
    ///   ComponentCreatureModel subclasses natively, and forwards Client melee hits as AttackRequest (5).
    /// </summary>
    public partial class SubsystemMultiplayerBridge
    {
        private SubsystemCreatureSpawn m_subsystemCreatureSpawn;
        private readonly Game.Random m_creatureRandom = new();

        // Phase 13 Packet 0x0C telemetry counters (logged & reset every 2.5s in Hud.cs).
        private int m_fauna0cTx;
        private int m_fauna0cRx;
        private int m_fauna0cRejected;

        // Deterministic FNV-1a 64-bit template hash registry shared identically by Host and Clients.
        private readonly Dictionary<ulong, string> m_creatureHashToTemplate = new();
        private readonly Dictionary<string, ulong> m_creatureTemplateToHash = new(StringComparer.Ordinal);
        private bool m_creatureRegistryBuilt;

        // Interest management & network budget constants (Phase 13.2: 20 Hz <= 20m, ~9 Hz 20-48m).
        private const float HostCreatureEnterRadius = 48f;
        private const float HostCreatureExitRadius = 56f;
        private const float HostCreatureNearRadius = 20f;
        private const int HostCreatureMaxTracked = 40;
        private const double HostCreatureNearIntervalSeconds = 0.05;
        private const double HostCreatureFarIntervalSeconds = 0.11;
        private const double HostCreatureKeepaliveSeconds = 1.25;
        private const float HostCreatureDirtyPosSq = 0.02f * 0.02f;
        private const float HostCreatureDirtyVelSq = 0.08f * 0.08f;
        private const float HostCreatureDirtyAngleRad = 0.03f;

        // Client 60 FPS kinematic prediction, smoothing & animation rest hysteresis (Phase 13.2).
        private const float ClientCreatureLinearExtrapCapSeconds = 0.15f;
        private const float ClientCreatureExtraDampedExtrapSeconds = 0.05f;
        private const float ClientCreatureStaleVelCutoffSeconds = 0.45f;
        private const float ClientCreatureSnapDistanceSq = 8f * 8f;
        private const float ClientCreatureAnimStartSpeed = 0.18f;
        private const float ClientCreatureAnimStopSpeed = 0.06f;
        private const float ClientCreatureAnimFloorSpeed = 0.25f;

        // Phase 13.3: Secondary behavior animation bitmask packed inside ParamI32 for Spawn (1) and
        // State (2) packets (Event (4) preserves ParamI32 = CreatureSoundKind; AttackRequest (5)
        // preserves ParamI32 = ActiveBlockValue). Upper byte (bits 16..23) carries quantized signed
        // LookAngles.X [-1.5..+1.5 rad] when HasLookAngleX is set.
        [Flags]
        private enum CreatureAnimBits : int
        {
            None = 0,
            FeedOrder = 1 << 0,
            AttackOrder = 1 << 1,
            HeadShake = 1 << 2,
            DigInMud = 1 << 3,
            FishFlopping = 1 << 4,
            IsCrouching = 1 << 5,
            IsSleeping = 1 << 6,
            IsJumping = 1 << 7,
            RowLeft = 1 << 8,
            RowRight = 1 << 9,
            HasLookAngleX = 1 << 15
        }

        private const int CreatureAnimBitsMask = 0x7FFF;
        private const double HostCreatureAnimPulseSeconds = 0.18;
        private const double HostCreatureAttackPulseSeconds = 0.20;
        private const double HostCreatureJumpPulseSeconds = 0.15;
        private const float CreatureLookAngleXMaxRad = 1.5f;
        private const int HostCreatureDirtyLookXQuant = 3;

        // Host melee arbitration & sound throttling.
        private const float HostCreatureMeleeMaxDistance = 7.5f;
        private const double HostCreatureMeleeMinIntervalSeconds = 0.25;
        private const float HostCreatureMaxAttackPower = 40f;
        private const double HostCreatureIdleSoundCooldownSeconds = 6.0;
        private const double HostCreatureAttackSoundCooldownSeconds = 1.5;
        private const double HostCreatureGlobalSoundCooldownSeconds = 0.40;
        private double m_hostLastGlobalCreatureSoundTime;
        private readonly Dictionary<byte, double> m_hostCreatureLastAttackTime = new();

        // Host tracked creatures state.
        private sealed class TrackedHostCreature
        {
            public uint NetId;
            public ulong TemplateHash;
            public ComponentCreature Creature;
            public Entity Entity;
            public ComponentBody Body;
            public ComponentHealth Health;
            public ComponentCreatureModel Model;
            public ComponentOnFire OnFire;
            public ComponentCreatureSounds Sounds;
            public ComponentLocomotion Locomotion;
            public ComponentChaseBehavior Chase;
            public ComponentSleep Sleep;

            public double LastStateSentTime;
            public Vector3 LastSentPos;
            public Vector3 LastSentVel;
            public float LastSentYaw;
            public float LastSentPitch;
            public byte LastSentFlags;
            public byte LastSentHealthU8;
            public int LastSentAnimBits;
            public sbyte LastSentLookXQuant;

            public float LastObservedHealth;
            public bool LastObservedDead;
            public double LastObservedSoundTime;
            public double LastIdleSoundSentTime;
            public double LastAttackSoundSentTime;
            public bool WasAttacking;

            // Phase 13.3: Secondary behavior animation pulse latches & phase trackers.
            public float LastObservedFeedFactor;
            public float LastObservedDigInDepth;
            public double FeedPulseUntil;
            public double AttackPulseUntil;
            public double HeadShakePulseUntil;
            public double JumpPulseUntil;
        }

        private uint m_nextCreatureNetId = 1;
        private readonly Dictionary<uint, TrackedHostCreature> m_hostNetCreatures = new();
        private readonly Dictionary<Entity, TrackedHostCreature> m_hostEntityToCreature = new();
        private readonly List<uint> m_hostDespawnCreatureScratch = new();
        private readonly List<(float distSq, ComponentCreature creature, string templateName, ulong hash)> m_hostCandidateCreaturesScratch = new();
        private readonly List<(float distSq, TrackedHostCreature mob)> m_hostSnapshotCreaturesScratch = new();

        // Client animated passive creature puppets.
        private sealed class ClientCreaturePuppet
        {
            public uint NetId;
            public string TemplateName;
            public Entity Entity;
            public ComponentCreature Creature;
            public ComponentBody Body;
            public ComponentCreatureModel Model;
            public ComponentLocomotion Locomotion;
            public ComponentHealth Health;
            public ComponentOnFire OnFire;
            public ComponentCreatureSounds Sounds;
            public ComponentBehaviorSelector BehaviorSelector;
            public ComponentSleep Sleep;

            public Vector3 ServerPos;
            public Vector3 ServerVel;
            public float ServerYaw;
            public float ServerPitch;
            public float ServerLookX;
            public double LastPacketTime;

            public float CurrentYaw;
            public float PrevYaw;
            public float SmoothedPitch;
            public float SmoothedLookX;
            public Vector3 SmoothedServerVel;
            public Vector3 KinematicVelocity;
            public bool IsAnimMoving;
            public bool LocomotionParked;

            public byte RemoteFlags;
            public byte RemoteHealthU8;
            public int RemoteAnimBits;
            public bool IsDead;
            public bool IsOnFire;
            public bool KillParticlesPlayed;
            public float FeedOrderTimer;
            public float AttackOrderTimer;
            public float HeadShakeTimer;
            public float FluidSplashCooldown;
            public float SwimSplashCooldown;
        }

        private readonly Dictionary<uint, ClientCreaturePuppet> m_clientCreaturePuppets = new();
        private readonly List<uint> m_clientStaleCreaturesScratch = new();
        private static readonly Dictionary<Entity, ClientCreaturePuppet> s_clientCreaturePuppetsByEntity = new();

        private readonly CreatureSyncFFI[] m_creatureSyncBuffer = new CreatureSyncFFI[64];
        private const int CreaturePollMaxRounds = 16;

        // Phase 15.4: Client orphan particle watchdog (eliminates stuck OnFire/Shapeshift/Fire particles).
        private readonly Dictionary<ParticleSystemBase, double> m_clientParticleFirstSeen = new();
        private readonly HashSet<OnFireParticleSystem> m_liveOnFireParticlesScratch = new();
        private readonly List<ParticleSystemBase> m_orphanParticlesToRemoveScratch = new();
        private float m_clientParticleWatchdogTimer;
        private const float ClientParticleWatchdogIntervalSeconds = 0.5f;
        private const double ClientShapeshiftParticleMaxTtlSeconds = 2.0;
        private const double ClientStoppedFireParticleMaxTtlSeconds = 2.2;

        // =========================================================================================
        // LIFECYCLE & DETERMINISTIC TEMPLATE REGISTRY
        // =========================================================================================

        private void InitCreaturesSubsystems()
        {
            m_subsystemCreatureSpawn = Project.FindSubsystem<SubsystemCreatureSpawn>(throwOnError: false);
            BuildCreatureTemplateRegistry();
        }

        internal void ResetCreaturesState()
        {
            // Cleanly remove all active Client creature puppets from Project on disconnect/dispose.
            if (m_clientCreaturePuppets.Count > 0)
            {
                foreach (ClientCreaturePuppet puppet in m_clientCreaturePuppets.Values)
                {
                    if (puppet?.Entity != null)
                    {
                        s_clientCreaturePuppetsByEntity.Remove(puppet.Entity);
                        try
                        {
                            CleanupEntityParticles(puppet.Entity, puppet.Body?.Position);
                            if (Project != null && puppet.Entity.IsAddedToProject)
                            {
                                Project.RemoveEntity(puppet.Entity, true);
                            }
                        }
                        catch { }
                    }
                }
                m_clientCreaturePuppets.Clear();
            }
            s_clientCreaturePuppetsByEntity.Clear();
            m_clientStaleCreaturesScratch.Clear();
            m_clientParticleFirstSeen.Clear();
            m_liveOnFireParticlesScratch.Clear();
            m_orphanParticlesToRemoveScratch.Clear();
            m_clientParticleWatchdogTimer = 0f;

            m_nextCreatureNetId = 1;
            m_hostNetCreatures.Clear();
            m_hostEntityToCreature.Clear();
            m_hostDespawnCreatureScratch.Clear();
            m_hostCandidateCreaturesScratch.Clear();
            m_hostSnapshotCreaturesScratch.Clear();
            m_hostCreatureLastAttackTime.Clear();
            m_hostLastGlobalCreatureSoundTime = 0.0;

            m_fauna0cTx = 0;
            m_fauna0cRx = 0;
            m_fauna0cRejected = 0;
        }

        private static ulong ComputeTemplateHash64(string templateName)
        {
            const ulong fnvOffsetBasis = 14695981039346656037UL;
            const ulong fnvPrime = 1099511628211UL;
            ulong hash = fnvOffsetBasis;
            byte[] bytes = Encoding.UTF8.GetBytes(templateName);
            for (int i = 0; i < bytes.Length; i++)
            {
                hash ^= bytes[i];
                hash *= fnvPrime;
            }
            return hash;
        }

        private void BuildCreatureTemplateRegistry()
        {
            if (m_creatureRegistryBuilt && m_creatureHashToTemplate.Count > 0) return;

            m_creatureHashToTemplate.Clear();
            m_creatureTemplateToHash.Clear();

            Dictionary<string, ValuesDictionary> allDicts = DatabaseManager.m_valueDictionaries;
            if (allDicts == null || allDicts.Count == 0)
            {
                Log.Warning("[SC2-NetCore] DatabaseManager.m_valueDictionaries is empty; creature 0x0C registry deferred.");
                return;
            }

            List<string> sortedNames = new(allDicts.Keys);
            sortedNames.Sort(StringComparer.Ordinal);

            int collisions = 0;
            for (int i = 0; i < sortedNames.Count; i++)
            {
                string name = sortedNames[i];
                if (string.IsNullOrEmpty(name)) continue;
                if (name == "MalePlayer" || name == "FemalePlayer" || name == RemotePlayerPuppet.TemplateName) continue;

                ValuesDictionary vd = allDicts[name];
                if (vd == null) continue;
                if (DatabaseManager.FindValuesDictionaryForComponent(vd, typeof(ComponentPlayer)) != null) continue;
                if (DatabaseManager.FindValuesDictionaryForComponent(vd, typeof(ComponentCreature)) == null) continue;

                ulong hash = ComputeTemplateHash64(name);
                if (m_creatureHashToTemplate.TryGetValue(hash, out string existing) && existing != name)
                {
                    collisions++;
                    Log.Error($"[SC2-NetCore] Creature template FNV-1a 64-bit hash collision: '{existing}' vs '{name}' (0x{hash:X16}).");
                    continue;
                }

                m_creatureHashToTemplate[hash] = name;
                m_creatureTemplateToHash[name] = hash;
            }

            m_creatureRegistryBuilt = true;
            Log.Information($"[SC2-NetCore] Registered {m_creatureHashToTemplate.Count} creature entity templates for Packet 0x0C (collisions={collisions}).");
        }

        // =========================================================================================
        // STATIC MODLOADER HOOK HELPERS (O(1) LOOKUP)
        // =========================================================================================

        internal static bool IsClientCreaturePuppet(Entity entity)
        {
            return entity != null && s_clientCreaturePuppetsByEntity.ContainsKey(entity);
        }

        internal static bool TryGetClientCreatureNetId(Entity entity, out uint netId)
        {
            if (entity != null && s_clientCreaturePuppetsByEntity.TryGetValue(entity, out ClientCreaturePuppet puppet))
            {
                netId = puppet.NetId;
                return true;
            }
            netId = 0;
            return false;
        }

        /// <summary>
        /// ModLoader.UpdateComponentBody handler for Client 0x0C creature puppets:
        /// skips vanilla gravity/collision integration so creatures follow Host coordinates smoothly
        /// without sinking or drifting, while keeping SubsystemBodies spatial-hash hitboxes active,
        /// preserving kinematic velocity for ComponentCreatureModel animations, and firing authentic
        /// 3D water/magma immersion splashes.
        /// </summary>
        internal static void HandleClientCreatureUpdateComponentBody(ComponentBody componentBody, out bool skipVanilla)
        {
            skipVanilla = false;
            if (componentBody?.Entity == null) return;
            if (!s_clientCreaturePuppetsByEntity.TryGetValue(componentBody.Entity, out ClientCreaturePuppet puppet)) return;

            componentBody.IsGravityEnabled = false;
            componentBody.IsGroundDragEnabled = false;
            componentBody.IsWaterDragEnabled = false;
            componentBody.DisabledPhysicalEffects = PhysicalEffects.Gravity | PhysicalEffects.AirDrag | PhysicalEffects.WaterDrag | PhysicalEffects.GroundDrag;
            componentBody.TerrainCollidable = false;
            componentBody.CanBePushedByOtherBodies = false;
            componentBody.m_totalImpulse = Vector3.Zero;
            componentBody.m_directMove = Vector3.Zero;
            componentBody.m_shakingStrength = 0f;

            // Keep kinematic velocity exposed on Body.Velocity so ComponentBirdModel /
            // ComponentFourLeggedModel / ComponentFlightlessBirdModel drive native walk/run/fly
            // animation phases without vanilla body physics ever integrating Position.
            bool isDead = puppet.IsDead;
            bool isAirborne = !isDead && (puppet.RemoteFlags & (byte)CreatureFlags.IsAirborne) != 0;
            bool isInWater = (puppet.RemoteFlags & (byte)CreatureFlags.IsInWater) != 0;

            Vector3 kvel = puppet.KinematicVelocity;
            if (!IsFiniteVector3(kvel) || isDead)
            {
                kvel = Vector3.Zero;
            }
            else if (!isAirborne && !isInWater)
            {
                kvel.Y = 0f;
            }
            componentBody.Velocity = kvel;

            // Phase 13.1: Mirror Host grounded/airborne state onto StandingOnValue so
            // ComponentCreatureModel.SyncAnimationParameters sets IsOnGround accurately
            // (preventing grounded birds from flapping in SC 2.4 AnimationController) and
            // grounded fauna footsteps resolve authentic terrain sound materials.
            componentBody.StandingOnValue = ResolveClientCreatureStandingOnValue(
                componentBody.m_subsystemTerrain?.Terrain,
                componentBody.Position,
                isAirborne,
                isInWater);

            componentBody.UpdateImmersionData();
            UpdateClientCreatureFluidAudioAndParticles(componentBody, puppet);
            skipVanilla = true;
        }

        private static int? ResolveClientCreatureStandingOnValue(Terrain terrain, Vector3 pos, bool isAirborne, bool isInWater)
        {
            if (isAirborne || isInWater) return null;

            if (terrain != null && IsFiniteVector3(pos))
            {
                int cx = Terrain.ToCell(pos.X);
                int cy = Terrain.ToCell(pos.Y - 0.1f);
                int cz = Terrain.ToCell(pos.Z);
                if ((uint)cy < WorldHeightCells)
                {
                    int cellVal = terrain.GetCellValueFast(cx, cy, cz);
                    if (Terrain.ExtractContents(cellVal) != 0)
                    {
                        return cellVal;
                    }
                }
            }

            // Fallback non-zero solid cell value guarantees StandingOnValue.HasValue == true when grounded.
            return 1;
        }

        private static void UpdateClientCreatureFluidAudioAndParticles(ComponentBody body, ClientCreaturePuppet puppet)
        {
            FluidBlock fluid = body.ImmersionFluidBlock;
            Vector3 pos = body.Position;

            if (fluid is WaterBlock)
            {
                if (body.ImmersionDepth > 0.3f)
                {
                    if (!body.m_fluidEffectsPlayed)
                    {
                        body.m_fluidEffectsPlayed = true;
                        if (puppet.FluidSplashCooldown <= 0f)
                        {
                            puppet.FluidSplashCooldown = 0.55f;
                            puppet.SwimSplashCooldown = 0.75f;

                            if (body.m_subsystemAudio != null && body.m_random != null)
                            {
                                body.m_subsystemAudio.PlayRandomSound(
                                    "Audio/WaterFallIn",
                                    body.m_random.Float(0.65f, 0.9f),
                                    body.m_random.Float(-0.3f, 0f),
                                    pos,
                                    4f,
                                    true);
                            }

                            if (body.m_subsystemParticles != null
                                && body.m_subsystemTerrain != null
                                && WaterSplashParticleSystem.TryBeginInstantiation())
                            {
                                BoundingBox bb = body.BoundingBox;
                                bool large = (bb.Max - bb.Min).Length() > 0.8f;
                                body.m_subsystemParticles.AddParticleSystem(
                                    new WaterSplashParticleSystem(body.m_subsystemTerrain, pos, large),
                                    false);
                            }
                        }
                    }
                    else if (puppet.SwimSplashCooldown <= 0f
                        && puppet.KinematicVelocity.LengthSquared() > 4.0f
                        && (puppet.Creature == null || (puppet.Creature.Category & (CreatureCategory.WaterPredator | CreatureCategory.WaterOther)) == 0)
                        && body.m_subsystemAudio != null
                        && body.m_random != null)
                    {
                        puppet.SwimSplashCooldown = 0.85f;
                        body.m_subsystemAudio.PlayRandomSound(
                            "Audio/Splashes",
                            body.m_random.Float(0.45f, 0.65f),
                            body.m_random.Float(-0.2f, 0.2f),
                            pos,
                            4f,
                            true);
                    }
                }
            }
            else if (fluid is MagmaBlock)
            {
                if (body.ImmersionDepth > 0f && !body.m_fluidEffectsPlayed)
                {
                    body.m_fluidEffectsPlayed = true;
                    if (puppet.FluidSplashCooldown <= 0f)
                    {
                        puppet.FluidSplashCooldown = 0.75f;
                        body.m_subsystemAudio?.PlaySound("Audio/SizzleLong", 0.9f, 0f, pos, 4f, true);
                        if (body.m_subsystemParticles != null && body.m_subsystemTerrain != null)
                        {
                            BoundingBox bb = body.BoundingBox;
                            bool large = (bb.Max - bb.Min).Length() > 0.8f;
                            body.m_subsystemParticles.AddParticleSystem(
                                new MagmaSplashParticleSystem(body.m_subsystemTerrain, pos, large),
                                false);
                        }
                    }
                }
            }
            else if (fluid == null)
            {
                body.m_fluidEffectsPlayed = false;
            }
        }

        /// <summary>
        /// ModLoader.ChaseBehaviorScoreTarget handler:
        /// - On Client: keeps all RemotePlayerPuppets untargetable (score = 0).
        /// - On Host: allows real predators (wolves, bears, boars, hyenas, sharks, piranhas, etc.)
        ///   to score and chase living RemotePlayerPuppets exactly like a local player in Survival
        ///   (Challenging/Cruel/Adventure) or whenever provoked (componentCreature == chaseBehavior.Target).
        /// </summary>
        internal void OnChaseBehaviorScoreTarget(
            ComponentChaseBehavior chaseBehavior,
            ComponentCreature componentCreature,
            ref float score)
        {
            if (componentCreature?.Entity == null) return;
            if (!RemotePlayerPuppet.IsPuppet(componentCreature.Entity)) return;

            if (!IsHost || !IsRoomActive || chaseBehavior == null)
            {
                score = 0f;
                return;
            }

            if (!TryFindPuppetByEntity(componentCreature.Entity, out RemotePlayerPuppet puppet)
                || puppet == null
                || puppet.IsDead
                || puppet.Body == null)
            {
                score = 0f;
                return;
            }

            ComponentCreature predator = chaseBehavior.m_componentCreature;
            if (predator?.ComponentBody == null || ReferenceEquals(predator, componentCreature))
            {
                score = 0f;
                return;
            }

            bool isCurrentTarget = ReferenceEquals(componentCreature, chaseBehavior.Target);
            GameMode mode = m_subsystemGameInfo?.WorldSettings?.GameMode ?? GameMode.Creative;
            bool canChasePlayer = isCurrentTarget || (chaseBehavior.AttacksPlayer && mode > GameMode.Harmless);
            if (!canChasePlayer)
            {
                score = 0f;
                return;
            }

            bool isWaterPredator = predator.Category == CreatureCategory.WaterPredator
                || predator.Category == CreatureCategory.WaterOther;
            if (isWaterPredator && !chaseBehavior.IsTargetInWater(puppet.Body))
            {
                score = 0f;
                return;
            }

            float dist = Vector3.Distance(predator.ComponentBody.Position, puppet.Body.Position);
            score = dist < chaseBehavior.m_range ? (chaseBehavior.m_range - dist) : 0f;
        }

        /// <summary>
        /// Called from OnCombatProcessAttackment when a wild Host predator bites a RemotePlayerPuppet,
        /// emitting an immediate 0x0C Event so the Client sees the attack lunge and hears the bite sound.
        /// </summary>
        internal void NotifyHostCreatureAttackedPuppet(Entity attackerEntity)
        {
            if (!IsHost || !IsRoomActive || attackerEntity == null) return;
            if (!m_hostEntityToCreature.TryGetValue(attackerEntity, out TrackedHostCreature mob) || mob?.Body == null) return;

            double now = Time.RealTime;
            mob.LastAttackSoundSentTime = now;
            byte flags = (byte)(BuildCreatureFlags(mob, out byte healthU8) | (byte)CreatureFlags.IsAttacking);
            Vector3 pos = mob.Body.Position;
            Vector3 vel = mob.Body.Velocity;
            ExtractCreatureAngles(mob, out float yaw, out float pitch);

            EmitCreatureSync(new CreatureSyncFFI
            {
                Action = (byte)CreatureAction.Event,
                PlayerId = 0,
                Flags = flags,
                HealthU8 = healthU8,
                NetId = mob.NetId,
                TemplateHashLo = (uint)(mob.TemplateHash & 0xFFFFFFFFUL),
                TemplateHashHi = (uint)(mob.TemplateHash >> 32),
                X = pos.X,
                Y = pos.Y,
                Z = pos.Z,
                VX = vel.X,
                VY = vel.Y,
                VZ = vel.Z,
                Yaw = yaw,
                Pitch = pitch,
                ParamF32 = 0f,
                ParamI32 = (int)CreatureSoundKind.Attack
            });
        }

        /// <summary>
        /// Called from OnCombatMinerHit on a Client when the local player swings at a 0x0C creature puppet:
        /// emits reliable AttackRequest (5) to Host, plays local hit feedback, and suppresses local damage.
        /// </summary>
        internal bool TryHandleClientCreatureMeleeHit(
            ComponentMiner miner,
            ComponentBody componentBody,
            Vector3 hitPoint,
            Vector3 hitDirection,
            ref float attackPower,
            ref float playerProbability,
            ref float creatureProbability)
        {
            if (IsHost || !IsRoomActive || componentBody?.Entity == null) return false;
            if (!s_clientCreaturePuppetsByEntity.TryGetValue(componentBody.Entity, out ClientCreaturePuppet puppet)) return false;

            ComponentPlayer localPlayer = GetLocalPlayerForEvents();
            if (!puppet.IsDead
                && s_isGameplayActive
                && localPlayer != null
                && ReferenceEquals(miner.ComponentPlayer, localPlayer)
                && attackPower > 0f)
            {
                float effectivePower = Math.Clamp(attackPower * miner.StrengthFactor, 0.5f, HostCreatureMaxAttackPower);
                Vector3 dir = hitDirection.LengthSquared() > 1e-4f
                    ? Vector3.Normalize(hitDirection)
                    : Vector3.UnitZ;

                EmitCreatureSync(new CreatureSyncFFI
                {
                    Action = (byte)CreatureAction.AttackRequest,
                    PlayerId = LocalPlayerId,
                    Flags = 0,
                    HealthU8 = puppet.RemoteHealthU8,
                    NetId = puppet.NetId,
                    TemplateHashLo = 0,
                    TemplateHashHi = 0,
                    X = hitPoint.X,
                    Y = hitPoint.Y,
                    Z = hitPoint.Z,
                    VX = dir.X,
                    VY = dir.Y,
                    VZ = dir.Z,
                    Yaw = 0f,
                    Pitch = 0f,
                    ParamF32 = effectivePower,
                    ParamI32 = miner.ActiveBlockValue
                });

                // Crisp immediate visual/audio feedback on Client while Host arbitrates real damage & loot.
                if (m_subsystemAudio != null && IsSoundAudible3D(hitPoint, 4f, 2f))
                {
                    m_subsystemAudio.PlayRandomSound("Audio/Impacts/Body", 1f, m_creatureRandom.Float(-0.3f, 0.3f), hitPoint, 4f, false);
                }
                if (puppet.Model != null)
                {
                    puppet.Model.m_injuryColorFactor = 1f;
                }
            }

            // Never mutate local Client creature puppet health or drop phantom items.
            attackPower = 0f;
            playerProbability = 0f;
            creatureProbability = 0f;
            return true;
        }

        // =========================================================================================
        // MAIN PER-FRAME TICK
        // =========================================================================================

        private bool EmitCreatureSync(in CreatureSyncFFI data)
        {
            if (!IsRoomActive) return false;
            if (NativeBridge.PushCreatureSync(in data))
            {
                m_fauna0cTx++;
                return true;
            }
            m_fauna0cRejected++;
            return false;
        }

        private void TickAuthoritativeCreatures(float dt)
        {
            if (!IsRoomActive)
            {
                if (m_hostNetCreatures.Count > 0 || m_clientCreaturePuppets.Count > 0)
                {
                    ResetCreaturesState();
                }
                return;
            }

            if (!m_creatureRegistryBuilt)
            {
                BuildCreatureTemplateRegistry();
            }

            if (IsHost)
            {
                TickHostCreatures(dt);
            }
            else
            {
                TickClientCreatures(dt);
                TickClientParticleWatchdog(dt);
            }
        }

        internal void ForceExtinguishOnFire(ComponentOnFire onFire)
        {
            if (onFire == null) return;
            try
            {
                onFire.Extinguish();
                onFire.m_fireDuration = 0f;
                onFire.m_fireTouchCount = 0;
                onFire.m_soundVolume = 0f;
                if (onFire.m_onFireParticleSystem != null)
                {
                    OnFireParticleSystem ps = onFire.m_onFireParticleSystem;
                    ps.IsStopped = true;
                    m_subsystemParticles?.RemoveParticleSystem(ps, false);
                    onFire.m_onFireParticleSystem = null;
                }
            }
            catch { }
        }

        internal void CleanupEntityParticles(Entity entity, Vector3? fallbackPos = null)
        {
            if (entity == null && !fallbackPos.HasValue) return;

            Vector3? pos = fallbackPos;
            try
            {
                if (entity != null)
                {
                    if (!pos.HasValue)
                    {
                        ComponentBody body = entity.FindComponent<ComponentBody>();
                        if (body != null) pos = body.Position;
                    }

                    ComponentOnFire onFire = entity.FindComponent<ComponentOnFire>();
                    if (onFire != null)
                    {
                        ForceExtinguishOnFire(onFire);
                    }

                    // ComponentShapeshifter has no OnEntityRemoved() in Survivalcraft 2.4: removing a
                    // wolf/werewolf while shapeshifting leaks ShapeshiftParticleSystem forever unless
                    // we explicitly stop and remove it here.
                    ComponentShapeshifter shapeshifter = entity.FindComponent<ComponentShapeshifter>();
                    if (shapeshifter != null)
                    {
                        shapeshifter.IsEnabled = false;
                        shapeshifter.m_spawnEntityTemplateName = null;
                        if (shapeshifter.m_particleSystem != null)
                        {
                            ShapeshiftParticleSystem sps = shapeshifter.m_particleSystem;
                            sps.Stopped = true;
                            m_subsystemParticles?.RemoveParticleSystem(sps, false);
                            shapeshifter.m_particleSystem = null;
                        }
                    }
                }

                if (pos.HasValue && m_subsystemParticles?.m_particleSystems != null && m_subsystemParticles.m_particleSystems.Count > 0)
                {
                    Vector3 targetPos = pos.Value;
                    m_orphanParticlesToRemoveScratch.Clear();
                    foreach (ParticleSystemBase ps in m_subsystemParticles.m_particleSystems.Keys)
                    {
                        if (ps is ShapeshiftParticleSystem sps)
                        {
                            Vector3 center = sps.BoundingBox.Center();
                            if (Vector3.DistanceSquared(center, targetPos) <= 12.25f) // <= 3.5m
                            {
                                sps.Stopped = true;
                                m_orphanParticlesToRemoveScratch.Add(sps);
                            }
                        }
                        else if (ps is OnFireParticleSystem ofps)
                        {
                            if (Vector3.DistanceSquared(ofps.Position, targetPos) <= 6.25f) // <= 2.5m
                            {
                                // Only remove if not actively owned by a different live burning entity.
                                bool ownedByOtherLive = false;
                                if (Project != null)
                                {
                                    foreach (Entity other in Project.Entities)
                                    {
                                        if (ReferenceEquals(other, entity)) continue;
                                        ComponentOnFire otherFire = other.FindComponent<ComponentOnFire>();
                                        if (otherFire != null && otherFire.IsOnFire && ReferenceEquals(otherFire.m_onFireParticleSystem, ofps))
                                        {
                                            ownedByOtherLive = true;
                                            break;
                                        }
                                    }
                                }
                                if (!ownedByOtherLive)
                                {
                                    ofps.IsStopped = true;
                                    m_orphanParticlesToRemoveScratch.Add(ofps);
                                }
                            }
                        }
                    }

                    for (int i = 0; i < m_orphanParticlesToRemoveScratch.Count; i++)
                    {
                        ParticleSystemBase ps = m_orphanParticlesToRemoveScratch[i];
                        m_subsystemParticles.RemoveParticleSystem(ps, false);
                        m_clientParticleFirstSeen.Remove(ps);
                    }
                    m_orphanParticlesToRemoveScratch.Clear();
                }
            }
            catch { }
        }

        private void TickClientParticleWatchdog(float dt)
        {
            if (IsHost || !IsRoomActive || m_subsystemParticles?.m_particleSystems == null) return;

            m_clientParticleWatchdogTimer += dt;
            if (m_clientParticleWatchdogTimer < ClientParticleWatchdogIntervalSeconds) return;
            m_clientParticleWatchdogTimer = 0f;

            if (m_subsystemParticles.m_particleSystems.Count == 0)
            {
                if (m_clientParticleFirstSeen.Count > 0) m_clientParticleFirstSeen.Clear();
                return;
            }

            double now = Time.RealTime;
            m_liveOnFireParticlesScratch.Clear();
            if (Project != null)
            {
                foreach (Entity e in Project.Entities)
                {
                    ComponentOnFire onFire = e.FindComponent<ComponentOnFire>();
                    if (onFire != null && onFire.IsOnFire && onFire.m_onFireParticleSystem != null)
                    {
                        m_liveOnFireParticlesScratch.Add(onFire.m_onFireParticleSystem);
                    }
                }
            }

            m_orphanParticlesToRemoveScratch.Clear();
            Terrain terrain = m_subsystemTerrain?.Terrain;

            foreach (ParticleSystemBase ps in m_subsystemParticles.m_particleSystems.Keys)
            {
                if (ps is ShapeshiftParticleSystem sps)
                {
                    if (!m_clientParticleFirstSeen.TryGetValue(ps, out double firstSeen))
                    {
                        m_clientParticleFirstSeen[ps] = now;
                        firstSeen = now;
                    }
                    if (sps.Stopped || (now - firstSeen) >= ClientShapeshiftParticleMaxTtlSeconds)
                    {
                        sps.Stopped = true;
                        m_orphanParticlesToRemoveScratch.Add(ps);
                    }
                }
                else if (ps is OnFireParticleSystem ofps)
                {
                    if (!m_liveOnFireParticlesScratch.Contains(ofps))
                    {
                        ofps.IsStopped = true;
                        m_orphanParticlesToRemoveScratch.Add(ps);
                    }
                    else if (ofps.IsStopped)
                    {
                        if (!m_clientParticleFirstSeen.TryGetValue(ps, out double firstSeen))
                        {
                            m_clientParticleFirstSeen[ps] = now;
                            firstSeen = now;
                        }
                        if ((now - firstSeen) >= ClientStoppedFireParticleMaxTtlSeconds)
                        {
                            m_orphanParticlesToRemoveScratch.Add(ps);
                        }
                    }
                }
                else if (ps is FireParticleSystem fps)
                {
                    if (fps.IsStopped)
                    {
                        if (!m_clientParticleFirstSeen.TryGetValue(ps, out double firstSeen))
                        {
                            m_clientParticleFirstSeen[ps] = now;
                            firstSeen = now;
                        }
                        if ((now - firstSeen) >= ClientStoppedFireParticleMaxTtlSeconds)
                        {
                            m_orphanParticlesToRemoveScratch.Add(ps);
                        }
                    }
                    else if (terrain != null)
                    {
                        Point3 cell = Terrain.ToCell(fps.m_position);
                        if (cell.Y >= 0 && cell.Y < TerrainChunk.Height
                            && terrain.GetChunkAtCell(cell.X, cell.Z) != null)
                        {
                            int contents = terrain.GetCellContents(cell.X, cell.Y, cell.Z);
                            if (contents == 0)
                            {
                                // Floating block-fire particle system in pure air with no source block.
                                if (!m_clientParticleFirstSeen.TryGetValue(ps, out double firstSeen))
                                {
                                    m_clientParticleFirstSeen[ps] = now;
                                    firstSeen = now;
                                }
                                if ((now - firstSeen) >= 1.5)
                                {
                                    fps.IsStopped = true;
                                    m_orphanParticlesToRemoveScratch.Add(ps);
                                }
                            }
                            else
                            {
                                m_clientParticleFirstSeen.Remove(ps);
                            }
                        }
                    }
                }
            }

            for (int i = 0; i < m_orphanParticlesToRemoveScratch.Count; i++)
            {
                ParticleSystemBase ps = m_orphanParticlesToRemoveScratch[i];
                m_subsystemParticles.RemoveParticleSystem(ps, false);
                m_clientParticleFirstSeen.Remove(ps);
            }
            m_orphanParticlesToRemoveScratch.Clear();

            // Prune stale entries from tracking dictionary so it never leaks references.
            if (m_clientParticleFirstSeen.Count > 0)
            {
                foreach (ParticleSystemBase tracked in m_clientParticleFirstSeen.Keys)
                {
                    if (!m_subsystemParticles.m_particleSystems.ContainsKey(tracked))
                    {
                        m_orphanParticlesToRemoveScratch.Add(tracked);
                    }
                }
                for (int i = 0; i < m_orphanParticlesToRemoveScratch.Count; i++)
                {
                    m_clientParticleFirstSeen.Remove(m_orphanParticlesToRemoveScratch[i]);
                }
                m_orphanParticlesToRemoveScratch.Clear();
            }
        }

        // =========================================================================================
        // HOST AUTHORITATIVE FAUNA PIPELINE
        // =========================================================================================

        private static byte QuantizeCreatureHealth(float health)
        {
            if (!float.IsFinite(health) || health <= 0f) return 0;
            return (byte)Math.Clamp((int)MathF.Round(health * 255f), 1, 255);
        }

        private static byte BuildCreatureFlags(TrackedHostCreature mob, out byte healthU8)
        {
            float hp = mob.Health != null ? mob.Health.Health : 1f;
            healthU8 = QuantizeCreatureHealth(hp);
            bool isDead = hp <= 0f;
            bool isOnFire = !isDead && (mob.OnFire?.IsOnFire ?? false);
            bool isAttacking = !isDead && mob.Model != null && (mob.Model.AttackOrder || mob.Model.AttackPhase > 0.05f || mob.Model.AttackFactor > 0.25f);
            bool isInWater = mob.Body != null && mob.Body.ImmersionFactor > 0.2f;
            bool offGround = !isDead
                && mob.Body != null
                && !isInWater
                && !mob.Body.StandingOnValue.HasValue
                && mob.Body.StandingOnBody == null;
            // Phase 13.1: For flying birds (ComponentBirdModel), IsAirborne tracks actual flight
            // orders (LastFlyOrder / m_flying) while off-ground so perched or terrain-stepping birds
            // never falsely trigger Client wing-flapping.
            bool isAirborne = offGround && (mob.Model is ComponentBirdModel
                ? ((mob.Locomotion?.LastFlyOrder.HasValue ?? false) || (mob.Locomotion?.m_flying ?? false))
                : ((mob.Locomotion?.LastFlyOrder.HasValue ?? false) || MathF.Abs(mob.Body.Velocity.Y) > 0.55f));

            byte flags = 0;
            if (isDead) flags |= (byte)CreatureFlags.IsDead;
            if (isOnFire) flags |= (byte)CreatureFlags.IsOnFire;
            if (isAttacking) flags |= (byte)CreatureFlags.IsAttacking;
            if (isInWater) flags |= (byte)CreatureFlags.IsInWater;
            if (isAirborne) flags |= (byte)CreatureFlags.IsAirborne;
            return flags;
        }

        private static float WrapAngle(float angle)
        {
            if (!float.IsFinite(angle)) return 0f;
            angle %= 2f * MathF.PI;
            if (angle > MathF.PI) angle -= 2f * MathF.PI;
            else if (angle < -MathF.PI) angle += 2f * MathF.PI;
            return angle;
        }

        private static float ExtractBodyYaw(Quaternion q)
        {
            // Exact yaw formula used by ComponentLocomotion.Update (IL_038d-03e9),
            // exact inverse of Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw).
            float yaw = MathF.Atan2(
                2f * (q.Y * q.W - q.X * q.Z),
                1f - 2f * (q.Y * q.Y + q.Z * q.Z));
            return WrapAngle(yaw);
        }

        private static void ExtractCreatureAngles(TrackedHostCreature mob, out float yaw, out float pitch)
        {
            yaw = mob.Body != null ? ExtractBodyYaw(mob.Body.Rotation) : 0f;
            float rawPitch = mob.Locomotion != null ? mob.Locomotion.LookAngles.Y : 0f;
            pitch = float.IsFinite(rawPitch) ? Math.Clamp(rawPitch, -1.4f, 1.4f) : 0f;
        }

        private static float ShortestAngleAbsDiff(float a, float b)
        {
            return MathF.Abs(WrapAngle(b - a));
        }

        private float ComputeMinDistSqToPlayers(Vector3 pos, out float minClientDistSq)
        {
            float minAll = float.MaxValue;
            minClientDistSq = float.MaxValue;

            ComponentPlayer hostPlayer = GetLocalPlayerForEvents();
            if (hostPlayer?.ComponentBody != null)
            {
                float d = Vector3.DistanceSquared(pos, hostPlayer.ComponentBody.Position);
                if (d < minAll) minAll = d;
            }

            foreach (RemotePlayerPuppet puppet in m_puppets.Values)
            {
                if (puppet?.Body == null) continue;
                float d = Vector3.DistanceSquared(pos, puppet.Body.Position);
                if (d < minClientDistSq) minClientDistSq = d;
                if (d < minAll) minAll = d;
            }

            return minAll;
        }

        private void TickHostCreatures(float dt)
        {
            HandleIncomingHostCreatureEvents();
            SyncHostCreaturesRegistry();
        }

        private void HandleIncomingHostCreatureEvents()
        {
            int rounds = 0;
            int polled;
            do
            {
                polled = NativeBridge.PollCreatureSync(m_creatureSyncBuffer);
                for (int i = 0; i < polled; i++)
                {
                    ref readonly CreatureSyncFFI ev = ref m_creatureSyncBuffer[i];
                    m_fauna0cRx++;
                    try
                    {
                        if ((CreatureAction)ev.Action == CreatureAction.AttackRequest)
                        {
                            HandleHostCreatureAttackRequest(in ev);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[SC2-NetCore] Host 0x0C event (action={ev.Action}, player={ev.PlayerId}, netId={ev.NetId}) failed: {ex.Message}");
                    }
                }
                rounds++;
            }
            while (polled == m_creatureSyncBuffer.Length && rounds < CreaturePollMaxRounds);
        }

        private void HandleHostCreatureAttackRequest(in CreatureSyncFFI ev)
        {
            if (!IsHost || !s_isGameplayActive) return;
            if (ev.PlayerId == 0 || ev.PlayerId > 7) return;
            if (!float.IsFinite(ev.ParamF32) || ev.ParamF32 <= 0f) return;

            double now = Time.RealTime;
            if (m_hostCreatureLastAttackTime.TryGetValue(ev.PlayerId, out double lastTime)
                && (now - lastTime) < HostCreatureMeleeMinIntervalSeconds)
            {
                return;
            }

            if (!m_puppets.TryGetValue(ev.PlayerId, out RemotePlayerPuppet attackerPuppet)
                || attackerPuppet?.Body == null
                || attackerPuppet.IsDead)
            {
                return;
            }

            if (!m_hostNetCreatures.TryGetValue(ev.NetId, out TrackedHostCreature mob)
                || mob?.Entity == null
                || !mob.Entity.IsAddedToProject
                || mob.Body == null
                || mob.Health == null
                || mob.Health.Health <= 0f)
            {
                return;
            }

            Vector3 attackerPos = attackerPuppet.Body.Position;
            Vector3 mobPos = mob.Body.Position;
            if (Vector3.DistanceSquared(attackerPos, mobPos)
                > HostCreatureMeleeMaxDistance * HostCreatureMeleeMaxDistance)
            {
                return;
            }

            m_hostCreatureLastAttackTime[ev.PlayerId] = now;

            // Clamp melee attack power against weapon capability and hard cap (<= 40f).
            float weaponPower = 1f;
            if (ev.ParamI32 != 0)
            {
                int contents = Terrain.ExtractContents(ev.ParamI32);
                if (contents > 0 && contents < BlocksManager.Blocks.Length)
                {
                    weaponPower = MathF.Max(1f, BlocksManager.Blocks[contents].GetMeleePower(ev.ParamI32));
                }
            }
            float upperPower = Math.Clamp(weaponPower * 4.0f, 6.0f, HostCreatureMaxAttackPower);
            float clampedPower = Math.Clamp(ev.ParamF32, 0.5f, upperPower);

            float resilience = mob.Health.AttackResilience > 0f ? mob.Health.AttackResilience : 10f;
            float injuryAmount = clampedPower / resilience;

            mob.Health.Injure(injuryAmount, attackerPuppet.Creature, false, $"Killed by Player #{ev.PlayerId}");

            Vector3 reqDir = new(ev.VX, ev.VY, ev.VZ);
            Vector3 hitDir = IsFiniteVector3(reqDir) && reqDir.LengthSquared() > 1e-4f
                ? Vector3.Normalize(reqDir)
                : Vector3.Normalize(mobPos - attackerPos + new Vector3(0f, 0.01f, 0f));
            Vector3 impulse = 4.5f * Vector3.Normalize(hitDir + new Vector3(0f, 0.25f, 0f));
            mob.Body.ApplyImpulse(impulse);

            Vector3 hitPt = new(ev.X, ev.Y, ev.Z);
            if (!IsFiniteVector3(hitPt)) hitPt = mobPos + new Vector3(0f, 0.6f, 0f);
            if (m_subsystemAudio != null && IsSoundAudible3D(hitPt, 4f, 2f))
            {
                m_subsystemAudio.PlayRandomSound("Audio/Impacts/Body", 1f, m_creatureRandom.Float(-0.3f, 0.3f), hitPt, 4f, false);
            }

            // Immediately push hurt/death Event (4) so Clients see red flash & death with zero delay.
            EmitHostCreatureEvent(mob, isHurt: true, isDeadEvent: mob.Health.Health <= 0f, soundKind: CreatureSoundKind.Pain);
            mob.LastObservedHealth = mob.Health.Health;
            mob.LastObservedDead = mob.Health.Health <= 0f;
        }

        private void SyncHostCreaturesRegistry()
        {
            if (!s_isGameplayActive) return;

            double now = Time.RealTime;
            float enterRadiusSq = HostCreatureEnterRadius * HostCreatureEnterRadius;
            float exitRadiusSq = HostCreatureExitRadius * HostCreatureExitRadius;
            float nearRadiusSq = HostCreatureNearRadius * HostCreatureNearRadius;

            // 1. Prune despawned or out-of-range (> 56m hysteresis) tracked creatures.
            m_hostDespawnCreatureScratch.Clear();
            foreach (KeyValuePair<uint, TrackedHostCreature> kv in m_hostNetCreatures)
            {
                TrackedHostCreature mob = kv.Value;
                if (mob?.Entity == null || !mob.Entity.IsAddedToProject || mob.Body == null)
                {
                    m_hostDespawnCreatureScratch.Add(kv.Key);
                    continue;
                }

                float minAllSq = ComputeMinDistSqToPlayers(mob.Body.Position, out _);
                if (minAllSq > exitRadiusSq)
                {
                    m_hostDespawnCreatureScratch.Add(kv.Key);
                }
            }

            for (int i = 0; i < m_hostDespawnCreatureScratch.Count; i++)
            {
                uint netId = m_hostDespawnCreatureScratch[i];
                if (m_hostNetCreatures.TryGetValue(netId, out TrackedHostCreature removed))
                {
                    m_hostNetCreatures.Remove(netId);
                    if (removed.Entity != null) m_hostEntityToCreature.Remove(removed.Entity);

                    if (m_puppets.Count > 0)
                    {
                        EmitCreatureSync(new CreatureSyncFFI
                        {
                            Action = (byte)CreatureAction.Despawn,
                            PlayerId = 0,
                            Flags = 0,
                            HealthU8 = 0,
                            NetId = netId,
                            TemplateHashLo = (uint)(removed.TemplateHash & 0xFFFFFFFFUL),
                            TemplateHashHi = (uint)(removed.TemplateHash >> 32),
                            X = 0f,
                            Y = 0f,
                            Z = 0f,
                            VX = 0f,
                            VY = 0f,
                            VZ = 0f,
                            Yaw = 0f,
                            Pitch = 0f,
                            ParamF32 = 0f,
                            ParamI32 = 0
                        });
                    }
                }
            }

            // 2. Discover new creatures within 48m of Host or any RemotePlayerPuppet up to 40 tracked.
            if (m_hostNetCreatures.Count < HostCreatureMaxTracked && m_subsystemCreatureSpawn != null)
            {
                m_hostCandidateCreaturesScratch.Clear();
                foreach (ComponentCreature creature in m_subsystemCreatureSpawn.Creatures)
                {
                    if (creature?.Entity == null || !creature.Entity.IsAddedToProject) continue;
                    if (creature is ComponentPlayer) continue;
                    if (RemotePlayerPuppet.IsPuppet(creature.Entity)) continue;
                    if (m_hostEntityToCreature.ContainsKey(creature.Entity)) continue;

                    ComponentBody body = creature.ComponentBody;
                    if (body == null) continue;
                    if (creature.ComponentHealth != null && creature.ComponentHealth.Health <= 0f) continue;

                    string templateName = creature.Entity.ValuesDictionary?.DatabaseObject?.Name;
                    if (string.IsNullOrEmpty(templateName)) continue;
                    if (!m_creatureTemplateToHash.TryGetValue(templateName, out ulong hash)) continue;

                    float distSq = ComputeMinDistSqToPlayers(body.Position, out _);
                    if (distSq <= enterRadiusSq)
                    {
                        m_hostCandidateCreaturesScratch.Add((distSq, creature, templateName, hash));
                    }
                }

                if (m_hostCandidateCreaturesScratch.Count > 1)
                {
                    m_hostCandidateCreaturesScratch.Sort((a, b) => a.distSq.CompareTo(b.distSq));
                }

                for (int i = 0; i < m_hostCandidateCreaturesScratch.Count && m_hostNetCreatures.Count < HostCreatureMaxTracked; i++)
                {
                    var cand = m_hostCandidateCreaturesScratch[i];
                    RegisterAndBroadcastHostCreature(cand.creature, cand.hash, now);
                }
            }

            // Skip network State/Event broadcasts when no Clients are in the room,
            // while still keeping LastObservedHealth/Sound synced cleanly.
            bool hasClients = m_puppets.Count > 0;

            // 3. Emit discrete Events (hurt/death/sounds) and adaptive dirty State (2) updates.
            foreach (TrackedHostCreature mob in m_hostNetCreatures.Values)
            {
                if (mob?.Body == null || !mob.Entity.IsAddedToProject) continue;

                float curHealth = mob.Health != null ? mob.Health.Health : 1f;
                bool isDead = curHealth <= 0f;
                byte flags = BuildCreatureFlags(mob, out byte healthU8);
                bool isAttacking = (flags & (byte)CreatureFlags.IsAttacking) != 0;

                if (hasClients)
                {
                    if (isDead && !mob.LastObservedDead)
                    {
                        EmitHostCreatureEvent(mob, isHurt: true, isDeadEvent: true, soundKind: CreatureSoundKind.Pain);
                    }
                    else if (!isDead && curHealth < mob.LastObservedHealth - 0.005f)
                    {
                        EmitHostCreatureEvent(mob, isHurt: true, isDeadEvent: false, soundKind: CreatureSoundKind.Pain);
                    }
                    else if (!isDead && mob.Sounds != null && mob.Sounds.m_lastSoundTime > mob.LastObservedSoundTime + 0.001)
                    {
                        mob.LastObservedSoundTime = mob.Sounds.m_lastSoundTime;
                        bool angrySound = isAttacking || (mob.Chase != null && mob.Chase.IsActive);
                        if (angrySound)
                        {
                            if ((now - mob.LastAttackSoundSentTime) >= HostCreatureAttackSoundCooldownSeconds
                                && (now - m_hostLastGlobalCreatureSoundTime) >= HostCreatureGlobalSoundCooldownSeconds)
                            {
                                mob.LastAttackSoundSentTime = now;
                                m_hostLastGlobalCreatureSoundTime = now;
                                EmitHostCreatureEvent(mob, isHurt: false, isDeadEvent: false, soundKind: CreatureSoundKind.Attack);
                            }
                        }
                        else if ((now - mob.LastIdleSoundSentTime) >= HostCreatureIdleSoundCooldownSeconds
                            && (now - m_hostLastGlobalCreatureSoundTime) >= HostCreatureGlobalSoundCooldownSeconds)
                        {
                            mob.LastIdleSoundSentTime = now;
                            m_hostLastGlobalCreatureSoundTime = now;
                            EmitHostCreatureEvent(mob, isHurt: false, isDeadEvent: false, soundKind: CreatureSoundKind.Idle);
                        }
                    }
                    else if (!isDead && isAttacking && !mob.WasAttacking)
                    {
                        // Propagate attack lunge start promptly even if State interval hasn't elapsed.
                        EmitHostCreatureEvent(mob, isHurt: false, isDeadEvent: false, soundKind: CreatureSoundKind.None);
                    }
                }
                else if (mob.Sounds != null)
                {
                    mob.LastObservedSoundTime = mob.Sounds.m_lastSoundTime;
                }

                mob.LastObservedHealth = curHealth;
                mob.LastObservedDead = isDead;
                mob.WasAttacking = isAttacking;

                // Phase 13.3: Sample secondary behavior animations every frame (even before State
                // interval checks) so rise/plateau trackers & pulses stay exact and any transition
                // triggers an immediate dirty State (2) even on a stationary animal.
                bool isInWater = (flags & (byte)CreatureFlags.IsInWater) != 0;
                int animParam = SampleHostCreatureAnimState(mob, now, isDead, isInWater, out int animBits, out sbyte lookXQuant);

                if (!hasClients) continue;

                ComputeMinDistSqToPlayers(mob.Body.Position, out float minClientDistSq);
                double interval = minClientDistSq <= nearRadiusSq
                    ? HostCreatureNearIntervalSeconds
                    : HostCreatureFarIntervalSeconds;
                double elapsed = now - mob.LastStateSentTime;
                bool animBitsChanged = animBits != mob.LastSentAnimBits;
                if (elapsed < interval && !animBitsChanged) continue;

                Vector3 pos = mob.Body.Position;
                Vector3 vel = mob.Body.Velocity;
                ExtractCreatureAngles(mob, out float yaw, out float pitch);

                bool dirty = animBitsChanged
                    || Math.Abs(lookXQuant - mob.LastSentLookXQuant) >= HostCreatureDirtyLookXQuant
                    || Vector3.DistanceSquared(pos, mob.LastSentPos) >= HostCreatureDirtyPosSq
                    || Vector3.DistanceSquared(vel, mob.LastSentVel) >= HostCreatureDirtyVelSq
                    || ShortestAngleAbsDiff(mob.LastSentYaw, yaw) >= HostCreatureDirtyAngleRad
                    || MathF.Abs(mob.LastSentPitch - pitch) >= HostCreatureDirtyAngleRad
                    || flags != mob.LastSentFlags
                    || healthU8 != mob.LastSentHealthU8
                    || elapsed >= HostCreatureKeepaliveSeconds;

                if (!dirty) continue;

                mob.LastStateSentTime = now;
                mob.LastSentPos = pos;
                mob.LastSentVel = vel;
                mob.LastSentYaw = yaw;
                mob.LastSentPitch = pitch;
                mob.LastSentFlags = flags;
                mob.LastSentHealthU8 = healthU8;
                mob.LastSentAnimBits = animBits;
                mob.LastSentLookXQuant = lookXQuant;

                EmitCreatureSync(new CreatureSyncFFI
                {
                    Action = (byte)CreatureAction.State,
                    PlayerId = 0,
                    Flags = flags,
                    HealthU8 = healthU8,
                    NetId = mob.NetId,
                    TemplateHashLo = (uint)(mob.TemplateHash & 0xFFFFFFFFUL),
                    TemplateHashHi = (uint)(mob.TemplateHash >> 32),
                    X = pos.X,
                    Y = pos.Y,
                    Z = pos.Z,
                    VX = vel.X,
                    VY = vel.Y,
                    VZ = vel.Z,
                    Yaw = yaw,
                    Pitch = pitch,
                    ParamF32 = mob.Model != null ? mob.Model.DeathPhase : 0f,
                    ParamI32 = animParam
                });
            }
        }

        private static int SampleHostCreatureAnimState(
            TrackedHostCreature mob,
            double now,
            bool isDead,
            bool isInWater,
            out int animBitsOut,
            out sbyte lookXQuantOut)
        {
            if (isDead || mob == null)
            {
                animBitsOut = 0;
                lookXQuantOut = 0;
                if (mob != null)
                {
                    mob.LastObservedFeedFactor = 0f;
                    mob.LastObservedDigInDepth = 0f;
                    mob.FeedPulseUntil = 0.0;
                    mob.AttackPulseUntil = 0.0;
                    mob.HeadShakePulseUntil = 0.0;
                    mob.JumpPulseUntil = 0.0;
                }
                return (int)CreatureAnimBits.HasLookAngleX;
            }

            CreatureAnimBits bits = CreatureAnimBits.None;
            ComponentCreatureModel model = mob.Model;

            // 1. FeedOrder (pecking in birds, grazing in four-legged/flightless birds, eat-biting in fish).
            //    Models clear FeedOrder at UpdateOrder=10, so observe persistent phase/factor fields too
            //    regardless of SubsystemUpdate ordering between our bridge (0) and behaviors (0).
            bool rawFeed = model != null && model.FeedOrder;
            if (model is ComponentBirdModel birdModel)
            {
                if (birdModel.m_peckPhase > 0.001f && birdModel.m_peckPhase <= 0.76f)
                {
                    rawFeed = true;
                }
            }
            else if (model is ComponentFourLeggedModel fourModel)
            {
                float ff = fourModel.m_feedFactor;
                if (ff > 0.01f && (ff > mob.LastObservedFeedFactor + 0.0005f || ff >= 0.985f))
                {
                    rawFeed = true;
                }
                mob.LastObservedFeedFactor = ff;
            }
            else if (model is ComponentFlightlessBirdModel flModel)
            {
                float ff = flModel.m_feedFactor;
                if (ff > 0.01f && (ff > mob.LastObservedFeedFactor + 0.0005f || ff >= 0.985f))
                {
                    rawFeed = true;
                }
                mob.LastObservedFeedFactor = ff;
            }
            else if (model is ComponentFishModel fishFeedModel)
            {
                if (fishFeedModel.m_bitingPhase > 0.01f && fishFeedModel.m_tailWagPhase <= 0.01f)
                {
                    rawFeed = true;
                }
            }
            if (rawFeed)
            {
                mob.FeedPulseUntil = now + HostCreatureAnimPulseSeconds;
            }
            if (rawFeed || now < mob.FeedPulseUntil)
            {
                bits |= CreatureAnimBits.FeedOrder;
            }

            // 2. AttackOrder across all 5 ComponentCreatureModel subclasses.
            bool rawAttack = model != null && (model.AttackOrder || model.AttackPhase > 0.05f || model.AttackFactor > 0.25f);
            if (model is ComponentFourLeggedModel fourAtk)
            {
                if (fourAtk.m_buttFactor > 0.15f || fourAtk.m_buttPhase > 0.01f) rawAttack = true;
            }
            else if (model is ComponentBirdModel birdAtk)
            {
                if (birdAtk.m_kickPhase > 0.01f) rawAttack = true;
            }
            else if (model is ComponentFlightlessBirdModel flAtk)
            {
                if (flAtk.m_kickFactor > 0.15f || flAtk.m_kickPhase > 0.01f) rawAttack = true;
            }
            else if (model is ComponentFishModel fishAtk)
            {
                if (fishAtk.m_tailWagPhase > 0.01f) rawAttack = true;
            }
            else if (model is ComponentHumanModel humanAtk)
            {
                if (humanAtk.m_punchFactor > 0.15f || humanAtk.m_punchPhase > 0.01f) rawAttack = true;
            }
            if (rawAttack)
            {
                mob.AttackPulseUntil = now + HostCreatureAttackPulseSeconds;
            }
            if (rawAttack || now < mob.AttackPulseUntil)
            {
                bits |= CreatureAnimBits.AttackOrder;
            }

            // 3. HeadShakeOrder (stubborn steeds shaking head).
            bool rawShake = model != null && model.HeadShakeOrder > 0.02f;
            if (rawShake)
            {
                mob.HeadShakePulseUntil = now + HostCreatureAttackPulseSeconds;
            }
            if (rawShake || now < mob.HeadShakePulseUntil)
            {
                bits |= CreatureAnimBits.HeadShake;
            }

            // 4. Fish mud-digging & out-of-water flopping.
            if (model is ComponentFishModel fishModel)
            {
                float depth = fishModel.m_digInDepth;
                bool rawDig = fishModel.DigInOrder > 0.02f
                    || (depth > 0.02f && depth >= mob.LastObservedDigInDepth - 0.0005f);
                mob.LastObservedDigInDepth = depth;
                if (rawDig)
                {
                    bits |= CreatureAnimBits.DigInMud;
                }

                if (!isInWater && (fishModel.BendOrder.HasValue
                    || MathF.Abs(fishModel.m_tailTurn.X) > 0.25f
                    || MathF.Abs(fishModel.m_tailTurn.Y) > 0.25f))
                {
                    bits |= CreatureAnimBits.FishFlopping;
                }
            }

            // 5. Crouch, sleep, jump, and humanoid rowing orders.
            if (mob.Body != null && mob.Body.IsCrouching)
            {
                bits |= CreatureAnimBits.IsCrouching;
            }
            if (mob.Sleep != null && mob.Sleep.IsSleeping)
            {
                bits |= CreatureAnimBits.IsSleeping;
            }
            bool rawJump = mob.Locomotion != null && (mob.Locomotion.LastJumpOrder > 0.05f || mob.Locomotion.JumpOrder > 0.05f);
            if (rawJump)
            {
                mob.JumpPulseUntil = now + HostCreatureJumpPulseSeconds;
            }
            if (rawJump || now < mob.JumpPulseUntil)
            {
                bits |= CreatureAnimBits.IsJumping;
            }
            if (model is ComponentHumanModel humanModel)
            {
                if (humanModel.m_rowLeft || humanModel.RowLeftOrder) bits |= CreatureAnimBits.RowLeft;
                if (humanModel.m_rowRight || humanModel.RowRightOrder) bits |= CreatureAnimBits.RowRight;
            }

            // 6. Quantized horizontal head look angle (LookAngles.X in [-1.5, +1.5] rad) in bits 16..23.
            float lookX = mob.Locomotion != null && float.IsFinite(mob.Locomotion.LookAngles.X)
                ? Math.Clamp(mob.Locomotion.LookAngles.X, -CreatureLookAngleXMaxRad, CreatureLookAngleXMaxRad)
                : 0f;
            sbyte qLookX = (sbyte)Math.Clamp((int)MathF.Round((lookX / CreatureLookAngleXMaxRad) * 127f), -127, 127);

            animBitsOut = (int)bits & CreatureAnimBitsMask;
            lookXQuantOut = qLookX;
            return animBitsOut | (int)CreatureAnimBits.HasLookAngleX | (((int)(byte)qLookX) << 16);
        }

        private static void DecodeCreatureAnimParam(int paramI32, out int animBits, out bool hasLookX, out float lookX)
        {
            animBits = paramI32 & CreatureAnimBitsMask;
            hasLookX = (paramI32 & (int)CreatureAnimBits.HasLookAngleX) != 0;
            if (hasLookX)
            {
                sbyte q = (sbyte)((paramI32 >> 16) & 0xFF);
                lookX = (q / 127f) * CreatureLookAngleXMaxRad;
            }
            else
            {
                lookX = 0f;
            }
        }

        private void RegisterAndBroadcastHostCreature(ComponentCreature creature, ulong templateHash, double now)
        {
            uint netId = m_nextCreatureNetId++;
            if (m_nextCreatureNetId == 0) m_nextCreatureNetId = 1;

            Entity entity = creature.Entity;
            ComponentBody body = creature.ComponentBody;
            ComponentHealth health = creature.ComponentHealth;
            ComponentCreatureSounds sounds = creature.ComponentCreatureSounds;

            TrackedHostCreature mob = new()
            {
                NetId = netId,
                TemplateHash = templateHash,
                Creature = creature,
                Entity = entity,
                Body = body,
                Health = health,
                Model = creature.ComponentCreatureModel,
                OnFire = entity.FindComponent<ComponentOnFire>(),
                Sounds = sounds,
                Locomotion = creature.ComponentLocomotion,
                Chase = entity.FindComponent<ComponentChaseBehavior>(),
                Sleep = entity.FindComponent<ComponentSleep>(),
                LastStateSentTime = now,
                LastSentPos = body.Position,
                LastSentVel = body.Velocity,
                LastObservedHealth = health != null ? health.Health : 1f,
                LastObservedDead = health != null && health.Health <= 0f,
                LastObservedSoundTime = sounds != null ? sounds.m_lastSoundTime : 0.0
            };

            byte flags = BuildCreatureFlags(mob, out byte healthU8);
            ExtractCreatureAngles(mob, out float yaw, out float pitch);
            bool isDeadInit = mob.LastObservedDead;
            bool isInWaterInit = (flags & (byte)CreatureFlags.IsInWater) != 0;
            _ = SampleHostCreatureAnimState(mob, now, isDeadInit, isInWaterInit, out int initAnimBits, out sbyte initLookXQuant);
            mob.LastSentYaw = yaw;
            mob.LastSentPitch = pitch;
            mob.LastSentFlags = flags;
            mob.LastSentHealthU8 = healthU8;
            mob.LastSentAnimBits = initAnimBits;
            mob.LastSentLookXQuant = initLookXQuant;

            m_hostNetCreatures[netId] = mob;
            m_hostEntityToCreature[entity] = mob;

            if (m_puppets.Count > 0)
            {
                EmitHostCreatureSpawn(mob, targetPeerId: 0, isSnapshot: false);
            }
        }

        private void EmitHostCreatureSpawn(TrackedHostCreature mob, byte targetPeerId, bool isSnapshot)
        {
            if (mob?.Body == null) return;

            byte flags = BuildCreatureFlags(mob, out byte healthU8);
            if (isSnapshot) flags |= (byte)CreatureFlags.IsSnapshot;
            Vector3 pos = mob.Body.Position;
            Vector3 vel = mob.Body.Velocity;
            ExtractCreatureAngles(mob, out float yaw, out float pitch);
            bool isDead = (flags & (byte)CreatureFlags.IsDead) != 0 || healthU8 == 0;
            bool isInWater = (flags & (byte)CreatureFlags.IsInWater) != 0;
            int animParam = SampleHostCreatureAnimState(mob, Time.RealTime, isDead, isInWater, out _, out _);

            EmitCreatureSync(new CreatureSyncFFI
            {
                Action = (byte)CreatureAction.Spawn,
                PlayerId = targetPeerId,
                Flags = flags,
                HealthU8 = healthU8,
                NetId = mob.NetId,
                TemplateHashLo = (uint)(mob.TemplateHash & 0xFFFFFFFFUL),
                TemplateHashHi = (uint)(mob.TemplateHash >> 32),
                X = pos.X,
                Y = pos.Y,
                Z = pos.Z,
                VX = vel.X,
                VY = vel.Y,
                VZ = vel.Z,
                Yaw = yaw,
                Pitch = pitch,
                ParamF32 = mob.Model != null ? mob.Model.DeathPhase : 0f,
                ParamI32 = animParam
            });
        }

        private void EmitHostCreatureEvent(TrackedHostCreature mob, bool isHurt, bool isDeadEvent, CreatureSoundKind soundKind)
        {
            if (mob?.Body == null) return;

            byte flags = BuildCreatureFlags(mob, out byte healthU8);
            if (isHurt) flags |= (byte)CreatureFlags.IsHurt;
            if (isDeadEvent)
            {
                flags |= (byte)CreatureFlags.IsDead;
                healthU8 = 0;
            }
            if (soundKind == CreatureSoundKind.Attack)
            {
                flags |= (byte)CreatureFlags.IsAttacking;
            }

            Vector3 pos = mob.Body.Position;
            Vector3 vel = mob.Body.Velocity;
            ExtractCreatureAngles(mob, out float yaw, out float pitch);

            EmitCreatureSync(new CreatureSyncFFI
            {
                Action = (byte)CreatureAction.Event,
                PlayerId = 0,
                Flags = flags,
                HealthU8 = healthU8,
                NetId = mob.NetId,
                TemplateHashLo = (uint)(mob.TemplateHash & 0xFFFFFFFFUL),
                TemplateHashHi = (uint)(mob.TemplateHash >> 32),
                X = pos.X,
                Y = pos.Y,
                Z = pos.Z,
                VX = vel.X,
                VY = vel.Y,
                VZ = vel.Z,
                Yaw = yaw,
                Pitch = pitch,
                ParamF32 = mob.Model != null ? mob.Model.DeathPhase : 0f,
                ParamI32 = (int)soundKind
            });
        }

        /// <summary>
        /// Sends a unicast snapshot (Spawn with IsSnapshot) of all currently tracked Host creatures
        /// within interest radius of a joining or reconnecting Client (up to 40).
        /// </summary>
        private void SendCreaturesSnapshotToPeer(byte peerId, Vector3 peerPos)
        {
            if (!IsHost || !IsRoomActive || peerId == 0 || peerId > 7) return;
            if (!m_creatureRegistryBuilt) BuildCreatureTemplateRegistry();

            // Refresh registry first so creatures near the joining Client are already tracked.
            SyncHostCreaturesRegistry();

            m_hostSnapshotCreaturesScratch.Clear();
            float maxDistSq = HostCreatureExitRadius * HostCreatureExitRadius;
            foreach (TrackedHostCreature mob in m_hostNetCreatures.Values)
            {
                if (mob?.Body == null || !mob.Entity.IsAddedToProject) continue;
                float dSq = Vector3.DistanceSquared(mob.Body.Position, peerPos);
                if (dSq <= maxDistSq)
                {
                    m_hostSnapshotCreaturesScratch.Add((dSq, mob));
                }
            }

            if (m_hostSnapshotCreaturesScratch.Count > 1)
            {
                m_hostSnapshotCreaturesScratch.Sort((a, b) => a.distSq.CompareTo(b.distSq));
            }

            int sent = 0;
            for (int i = 0; i < m_hostSnapshotCreaturesScratch.Count && sent < HostCreatureMaxTracked; i++)
            {
                EmitHostCreatureSpawn(m_hostSnapshotCreaturesScratch[i].mob, peerId, isSnapshot: true);
                sent++;
            }

            if (sent > 0)
            {
                Log.Information($"[SC2-NetCore] Sent {sent} 0x0C creature snapshot(s) to Client {peerId}.");
            }
        }

        // =========================================================================================
        // CLIENT PASSIVE ANIMATED CREATURE PUPPET PIPELINE
        // =========================================================================================

        private void TickClientCreatures(float dt)
        {
            HandleIncomingClientCreatureEvents();
            UpdateClientCreaturePuppets(dt);
        }

        private void HandleIncomingClientCreatureEvents()
        {
            int rounds = 0;
            int polled;
            do
            {
                polled = NativeBridge.PollCreatureSync(m_creatureSyncBuffer);
                for (int i = 0; i < polled; i++)
                {
                    ref readonly CreatureSyncFFI ev = ref m_creatureSyncBuffer[i];
                    m_fauna0cRx++;
                    try
                    {
                        switch ((CreatureAction)ev.Action)
                        {
                            case CreatureAction.Spawn:
                                ApplyClientCreatureSpawn(in ev);
                                break;
                            case CreatureAction.State:
                                ApplyClientCreatureState(in ev);
                                break;
                            case CreatureAction.Despawn:
                                ApplyClientCreatureDespawn(ev.NetId);
                                break;
                            case CreatureAction.Event:
                                ApplyClientCreatureEvent(in ev);
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[SC2-NetCore] Client 0x0C event (action={ev.Action}, netId={ev.NetId}) failed: {ex.Message}");
                    }
                }
                rounds++;
            }
            while (polled == m_creatureSyncBuffer.Length && rounds < CreaturePollMaxRounds);
        }

        private void ApplyClientCreatureSpawn(in CreatureSyncFFI ev)
        {
            if (IsHost || ev.NetId == 0) return;

            Vector3 pos = new(ev.X, ev.Y, ev.Z);
            Vector3 vel = new(ev.VX, ev.VY, ev.VZ);
            if (!IsFiniteVector3(pos)) return;
            if (!IsFiniteVector3(vel)) vel = Vector3.Zero;

            // Idempotent update if this net_id already exists (e.g. reconnect snapshot).
            if (m_clientCreaturePuppets.TryGetValue(ev.NetId, out ClientCreaturePuppet existing))
            {
                if (existing?.Entity != null && existing.Entity.IsAddedToProject)
                {
                    ApplyClientCreatureState(in ev);
                    return;
                }
                ApplyClientCreatureDespawn(ev.NetId);
            }

            ulong hash = ((ulong)ev.TemplateHashHi << 32) | ev.TemplateHashLo;
            if (!m_creatureHashToTemplate.TryGetValue(hash, out string templateName))
            {
                Log.Warning($"[SC2-NetCore] Unknown 0x0C creature template hash 0x{hash:X16} for netId={ev.NetId}.");
                return;
            }

            Entity entity = DatabaseManager.CreateEntity(Project, templateName, throwIfNotFound: false);
            if (entity == null) return;

            ComponentCreature creature = entity.FindComponent<ComponentCreature>();
            ComponentBody body = entity.FindComponent<ComponentBody>();
            if (creature == null || body == null)
            {
                entity.Dispose();
                return;
            }

            ComponentCreatureModel model = entity.FindComponent<ComponentCreatureModel>();
            ComponentLocomotion locomotion = entity.FindComponent<ComponentLocomotion>();
            ComponentHealth health = entity.FindComponent<ComponentHealth>();
            ComponentOnFire onFire = entity.FindComponent<ComponentOnFire>();
            ComponentCreatureSounds sounds = entity.FindComponent<ComponentCreatureSounds>();
            ComponentBehaviorSelector selector = entity.FindComponent<ComponentBehaviorSelector>();
            ComponentSpawn spawn = entity.FindComponent<ComponentSpawn>();
            ComponentPathfinding pathfinding = entity.FindComponent<ComponentPathfinding>();
            ComponentLoot loot = entity.FindComponent<ComponentLoot>();
            ComponentShapeshifter shapeshifter = entity.FindComponent<ComponentShapeshifter>();

            // 1. Prevent autonomous despawning, local shapeshifting (Host owns werewolf transforms),
            //    autonomous fire ignition, and phantom loot drops.
            if (spawn != null)
            {
                spawn.AutoDespawn = false;
                spawn.DespawnTime = null;
            }
            if (shapeshifter != null)
            {
                shapeshifter.IsEnabled = false;
                shapeshifter.m_spawnEntityTemplateName = null;
            }
            if (onFire != null)
            {
                onFire.m_nextCheckTime = double.MaxValue;
            }
            if (loot != null)
            {
                loot.m_lootDropped = true;
                loot.m_lootList?.Clear();
                loot.m_lootOnFireList?.Clear();
            }

            // 2. Park all AI behaviors so the Client creature never thinks, wanders, chases, or flees autonomously.
            if (selector != null)
            {
                selector.m_behaviors?.Clear();
            }
            foreach (ComponentBehavior behavior in entity.FindComponents<ComponentBehavior>())
            {
                behavior.IsActive = false;
                if (behavior is ComponentChaseBehavior chase)
                {
                    chase.Suppressed = true;
                }
            }
            pathfinding?.Stop();

            // 3. Lock locomotion & body physics (exact same pattern as RemotePlayerPuppet).
            if (locomotion != null)
            {
                locomotion.DisableInputMovement = true;
                locomotion.EnableGravityOnDeathOrStun = false;
                locomotion.WalkOrder = null;
                locomotion.FlyOrder = null;
                locomotion.SwimOrder = null;
                locomotion.JumpOrder = 0f;
                locomotion.TurnOrder = Vector2.Zero;
                locomotion.LookOrder = Vector2.Zero;
                locomotion.SlipSpeed = 0f;
            }

            float yaw = WrapAngle(ev.Yaw);
            float pitch = float.IsFinite(ev.Pitch) ? Math.Clamp(ev.Pitch, -1.4f, 1.4f) : 0f;
            if (vel.LengthSquared() > 25f * 25f)
            {
                vel = Vector3.Normalize(vel) * 25f;
            }
            body.Position = pos;
            body.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
            body.IsGravityEnabled = false;
            body.IsGroundDragEnabled = false;
            body.IsWaterDragEnabled = false;
            body.DisabledPhysicalEffects = PhysicalEffects.Gravity | PhysicalEffects.AirDrag | PhysicalEffects.WaterDrag | PhysicalEffects.GroundDrag;
            body.TerrainCollidable = false;
            body.CanBePushedByOtherBodies = false;
            body.Velocity = Vector3.Zero;
            body.m_totalImpulse = Vector3.Zero;
            body.m_directMove = Vector3.Zero;
            body.m_shakingStrength = 0f;

            bool isDead = (ev.Flags & (byte)CreatureFlags.IsDead) != 0 || ev.HealthU8 == 0;
            bool isOnFire = !isDead && (ev.Flags & (byte)CreatureFlags.IsOnFire) != 0;
            bool isAirborne = !isDead && (ev.Flags & (byte)CreatureFlags.IsAirborne) != 0;
            bool isInWater = (ev.Flags & (byte)CreatureFlags.IsInWater) != 0;

            body.StandingOnValue = ResolveClientCreatureStandingOnValue(
                m_subsystemTerrain?.Terrain,
                pos,
                isAirborne,
                isInWater);

            DecodeCreatureAnimParam(ev.ParamI32, out int initAnimBits, out bool hasInitLookX, out float initLookX);
            float initialLookX = hasInitLookX ? initLookX : 0f;
            ComponentSleep sleep = entity.FindComponent<ComponentSleep>();

            if (locomotion != null)
            {
                locomotion.LastWalkOrder = null;
                locomotion.LastFlyOrder = null;
                locomotion.LastSwimOrder = null;
                locomotion.LastTurnOrder = Vector2.Zero;
                locomotion.LookAngles = new Vector2(initialLookX, pitch);
                locomotion.m_flying = isAirborne;
                locomotion.m_swimming = !isDead && isInWater;
            }

            if (health != null)
            {
                float hp = isDead ? 0f : Math.Clamp(ev.HealthU8 / 255f, 0.01f, 1f);
                health.IsInvulnerable = true;
                health.CorpseDuration = 0f;
                health.m_regenerateLifeEnabled = false;
                health.Air = 1f;
                health.AirCapacity = 1000f;
                health.Health = hp;
                health.m_lastHealth = hp;
                health.DeathTime = isDead && m_subsystemGameInfo != null ? m_subsystemGameInfo.TotalElapsedGameTime : null;
            }

            if (model != null)
            {
                model.DisableDrawing = false;
                model.IsVisibleForCamera = true;
                model.LookRandomOrder = false;
                model.LookAtOrder = null;
                if (model is ComponentBirdModel birdModel)
                {
                    // Fold wings immediately (FlyPhase = 1f) when spawning perched/grounded on Client.
                    birdModel.FlyPhase = isAirborne ? 0.5f : 1f;
                }
                if (isDead)
                {
                    model.DeathPhase = float.IsFinite(ev.ParamF32) ? Math.Clamp(ev.ParamF32, 0.1f, 1f) : 1f;
                }
            }

            Vector3 initialAnimVel = isDead ? Vector3.Zero : vel;
            if (!isAirborne && !isInWater) initialAnimVel.Y = 0f;
            bool initialMoving = !isDead && initialAnimVel.LengthSquared() > ClientCreatureAnimStartSpeed * ClientCreatureAnimStartSpeed;

            ClientCreaturePuppet puppet = new()
            {
                NetId = ev.NetId,
                TemplateName = templateName,
                Entity = entity,
                Creature = creature,
                Body = body,
                Model = model,
                Locomotion = locomotion,
                Health = health,
                OnFire = onFire,
                Sounds = sounds,
                BehaviorSelector = selector,
                Sleep = sleep,
                ServerPos = pos,
                ServerVel = isDead ? Vector3.Zero : vel,
                ServerYaw = yaw,
                ServerPitch = pitch,
                ServerLookX = initialLookX,
                LastPacketTime = Time.RealTime,
                CurrentYaw = yaw,
                PrevYaw = yaw,
                SmoothedPitch = pitch,
                SmoothedLookX = initialLookX,
                SmoothedServerVel = initialAnimVel,
                KinematicVelocity = initialAnimVel,
                IsAnimMoving = initialMoving,
                RemoteFlags = ev.Flags,
                RemoteHealthU8 = ev.HealthU8,
                RemoteAnimBits = isDead ? 0 : initAnimBits,
                IsDead = isDead,
                IsOnFire = isOnFire,
                KillParticlesPlayed = isDead,
                FeedOrderTimer = (!isDead && (initAnimBits & (int)CreatureAnimBits.FeedOrder) != 0) ? 0.22f : 0f,
                AttackOrderTimer = (!isDead && (initAnimBits & (int)CreatureAnimBits.AttackOrder) != 0) ? 0.25f : 0f,
                HeadShakeTimer = (!isDead && (initAnimBits & (int)CreatureAnimBits.HeadShake) != 0) ? 0.22f : 0f
            };

            m_clientCreaturePuppets[ev.NetId] = puppet;
            s_clientCreaturePuppetsByEntity[entity] = puppet;
            Project.AddEntity(entity);

            // Phase 13.2 / 15.4: Park ComponentLocomotion (and ComponentShapeshifter) in SubsystemUpdate
            // right after AddEntity so ComponentLocomotion never overwrites animation orders and
            // ComponentShapeshifter never spawns orphan werewolf ShapeshiftParticleSystems on Client.
            SubsystemUpdate subUpdateOnSpawn = m_subsystemUpdate ?? Project.FindSubsystem<SubsystemUpdate>(throwOnError: false);
            if (locomotion != null && subUpdateOnSpawn != null)
            {
                subUpdateOnSpawn.RemoveUpdateable(locomotion);
                puppet.LocomotionParked = true;
            }
            if (shapeshifter != null && subUpdateOnSpawn != null)
            {
                subUpdateOnSpawn.RemoveUpdateable(shapeshifter);
            }

            if (isOnFire && onFire != null)
            {
                onFire.SetOnFire(null, 3.0f);
            }
        }

        private void ApplyClientCreatureState(in CreatureSyncFFI ev)
        {
            if (IsHost || ev.NetId == 0) return;
            if (!m_clientCreaturePuppets.TryGetValue(ev.NetId, out ClientCreaturePuppet puppet) || puppet == null) return;

            Vector3 pos = new(ev.X, ev.Y, ev.Z);
            Vector3 vel = new(ev.VX, ev.VY, ev.VZ);
            if (IsFiniteVector3(pos)) puppet.ServerPos = pos;
            if (IsFiniteVector3(vel))
            {
                if (vel.LengthSquared() > 25f * 25f)
                {
                    vel = Vector3.Normalize(vel) * 25f;
                }
                puppet.ServerVel = vel;
            }
            if (float.IsFinite(ev.Yaw)) puppet.ServerYaw = WrapAngle(ev.Yaw);
            if (float.IsFinite(ev.Pitch)) puppet.ServerPitch = Math.Clamp(ev.Pitch, -1.4f, 1.4f);

            puppet.RemoteFlags = ev.Flags;
            puppet.RemoteHealthU8 = ev.HealthU8;
            puppet.LastPacketTime = Time.RealTime;

            bool isDead = (ev.Flags & (byte)CreatureFlags.IsDead) != 0 || ev.HealthU8 == 0;
            bool isOnFire = !isDead && (ev.Flags & (byte)CreatureFlags.IsOnFire) != 0;
            bool isAttacking = !isDead && (ev.Flags & (byte)CreatureFlags.IsAttacking) != 0;

            puppet.IsOnFire = isOnFire;
            if (isAttacking)
            {
                puppet.AttackOrderTimer = MathF.Max(puppet.AttackOrderTimer, 0.45f);
            }

            // Phase 13.3: Decode secondary behavior animations & horizontal head angle ONLY from
            // Spawn (1) / State (2) packets (Event (4) carries CreatureSoundKind in ParamI32).
            CreatureAction action = (CreatureAction)ev.Action;
            if (action == CreatureAction.State || action == CreatureAction.Spawn)
            {
                DecodeCreatureAnimParam(ev.ParamI32, out int animBits, out bool hasLookX, out float lookX);
                puppet.RemoteAnimBits = isDead ? 0 : animBits;
                if (hasLookX)
                {
                    puppet.ServerLookX = isDead ? 0f : lookX;
                }

                if (!isDead && (animBits & (int)CreatureAnimBits.FeedOrder) != 0)
                {
                    puppet.FeedOrderTimer = 0.22f;
                }
                else
                {
                    puppet.FeedOrderTimer = 0f;
                }

                if (!isDead && (animBits & (int)CreatureAnimBits.AttackOrder) != 0)
                {
                    puppet.AttackOrderTimer = MathF.Max(puppet.AttackOrderTimer, 0.25f);
                }

                if (!isDead && (animBits & (int)CreatureAnimBits.HeadShake) != 0)
                {
                    puppet.HeadShakeTimer = 0.22f;
                }
                else
                {
                    puppet.HeadShakeTimer = 0f;
                }
            }

            if (isDead && !puppet.IsDead)
            {
                MarkClientCreatureDead(puppet);
            }
            else if (!isDead && puppet.Health != null)
            {
                float hp = Math.Clamp(ev.HealthU8 / 255f, 0.01f, 1f);
                puppet.Health.Health = hp;
                puppet.Health.m_lastHealth = hp;
            }
        }

        private void ApplyClientCreatureEvent(in CreatureSyncFFI ev)
        {
            if (IsHost || ev.NetId == 0) return;
            if (!m_clientCreaturePuppets.TryGetValue(ev.NetId, out ClientCreaturePuppet puppet) || puppet == null) return;

            ApplyClientCreatureState(in ev);

            bool isHurt = (ev.Flags & (byte)CreatureFlags.IsHurt) != 0;
            bool isDead = (ev.Flags & (byte)CreatureFlags.IsDead) != 0 || ev.HealthU8 == 0;
            bool isAttacking = (ev.Flags & (byte)CreatureFlags.IsAttacking) != 0;

            if (isHurt && puppet.Model != null)
            {
                puppet.Model.m_injuryColorFactor = 1f;
            }
            if (isAttacking && !isDead)
            {
                puppet.AttackOrderTimer = 0.45f;
            }
            if (isDead && !puppet.IsDead)
            {
                MarkClientCreatureDead(puppet);
            }

            if (puppet.Sounds != null && puppet.Body != null)
            {
                CreatureSoundKind soundKind = (CreatureSoundKind)ev.ParamI32;
                switch (soundKind)
                {
                    case CreatureSoundKind.Idle:
                        if (m_subsystemAudio == null || m_subsystemAudio.CalculateListenerDistance(puppet.Body.Position) <= 36f)
                        {
                            puppet.Sounds.PlayIdleSound(skipIfRecentlyPlayed: false);
                        }
                        break;
                    case CreatureSoundKind.Pain:
                        puppet.Sounds.PlayPainSound();
                        break;
                    case CreatureSoundKind.Attack:
                        puppet.Sounds.PlayAttackSound();
                        break;
                }
            }
        }

        private void MarkClientCreatureDead(ClientCreaturePuppet puppet)
        {
            puppet.IsDead = true;
            puppet.IsOnFire = false;
            puppet.RemoteAnimBits = 0;
            puppet.FeedOrderTimer = 0f;
            puppet.AttackOrderTimer = 0f;
            puppet.HeadShakeTimer = 0f;
            puppet.ServerLookX = 0f;
            puppet.ServerVel = Vector3.Zero;
            puppet.SmoothedServerVel = Vector3.Zero;
            puppet.KinematicVelocity = Vector3.Zero;
            puppet.IsAnimMoving = false;

            if (puppet.Health != null)
            {
                puppet.Health.CorpseDuration = 0f;
                puppet.Health.Health = 0f;
                puppet.Health.m_lastHealth = 0f;
                puppet.Health.DeathTime = m_subsystemGameInfo != null ? m_subsystemGameInfo.TotalElapsedGameTime : 0.0;
            }

            ForceExtinguishOnFire(puppet.OnFire);

            if (!puppet.KillParticlesPlayed
                && m_subsystemParticles != null
                && m_subsystemTerrain != null
                && puppet.Body != null)
            {
                puppet.KillParticlesPlayed = true;
                Vector3 center = puppet.Body.Position + new Vector3(0f, puppet.Body.StanceBoxSize.Y * 0.5f, 0f);
                m_subsystemParticles.AddParticleSystem(
                    new KillParticleSystem(m_subsystemTerrain, center, puppet.Body.StanceBoxSize.X),
                    false);
            }
        }

        private void ApplyClientCreatureDespawn(uint netId)
        {
            if (!m_clientCreaturePuppets.TryGetValue(netId, out ClientCreaturePuppet puppet)) return;
            m_clientCreaturePuppets.Remove(netId);

            if (puppet?.Entity != null)
            {
                puppet.LocomotionParked = false;
                s_clientCreaturePuppetsByEntity.Remove(puppet.Entity);
                try
                {
                    CleanupEntityParticles(puppet.Entity, puppet.Body?.Position);
                    if (Project != null && puppet.Entity.IsAddedToProject)
                    {
                        Project.RemoveEntity(puppet.Entity, true);
                    }
                }
                catch { }
            }
        }

        private void UpdateClientCreaturePuppets(float dt)
        {
            if (m_clientCreaturePuppets.Count == 0) return;

            double now = Time.RealTime;
            float safeDt = Math.Clamp(dt, 0.001f, 0.1f);
            float posAlpha = 1f - MathF.Exp(-18f * safeDt);
            float rotAlpha = 1f - MathF.Exp(-16f * safeDt);
            float velAlpha = 1f - MathF.Exp(-12f * safeDt);

            SubsystemUpdate subUpdate = m_subsystemUpdate ?? Project?.FindSubsystem<SubsystemUpdate>(throwOnError: false);
            m_clientStaleCreaturesScratch.Clear();

            foreach (KeyValuePair<uint, ClientCreaturePuppet> kv in m_clientCreaturePuppets)
            {
                ClientCreaturePuppet puppet = kv.Value;
                if (puppet?.Entity == null || !puppet.Entity.IsAddedToProject || puppet.Body == null)
                {
                    m_clientStaleCreaturesScratch.Add(kv.Key);
                    continue;
                }

                if (dt > 0f)
                {
                    puppet.FluidSplashCooldown = MathF.Max(0f, puppet.FluidSplashCooldown - dt);
                    puppet.SwimSplashCooldown = MathF.Max(0f, puppet.SwimSplashCooldown - dt);
                }

                // Keep AI permanently parked and ensure ComponentLocomotion stays parked in SubsystemUpdate.
                if (puppet.BehaviorSelector?.m_behaviors != null && puppet.BehaviorSelector.m_behaviors.Count > 0)
                {
                    puppet.BehaviorSelector.m_behaviors.Clear();
                }
                if (!puppet.LocomotionParked && puppet.Locomotion != null && subUpdate != null)
                {
                    subUpdate.RemoveUpdateable(puppet.Locomotion);
                    puppet.LocomotionParked = true;
                }

                bool isAirborne = !puppet.IsDead && (puppet.RemoteFlags & (byte)CreatureFlags.IsAirborne) != 0;
                bool isInWater = (puppet.RemoteFlags & (byte)CreatureFlags.IsInWater) != 0;

                // 1. Bounded kinematic prediction (linear dead-reckoning up to 0.15s, asymptotically damped
                //    up to 0.20s max so creatures glide at full 60 FPS between packets without braking or
                //    clipping through walls if a creature stops).
                float timeSincePacket = (float)Math.Max(0.0, now - puppet.LastPacketTime);
                float extrapDt = timeSincePacket <= ClientCreatureLinearExtrapCapSeconds
                    ? timeSincePacket
                    : ClientCreatureLinearExtrapCapSeconds
                        + ClientCreatureExtraDampedExtrapSeconds
                            * (1f - MathF.Exp(-(timeSincePacket - ClientCreatureLinearExtrapCapSeconds) * 8f));

                Vector3 extrapVel = puppet.IsDead ? Vector3.Zero : puppet.ServerVel;
                if (!isAirborne && !isInWater && MathF.Abs(extrapVel.Y) < 0.25f)
                {
                    extrapVel.Y = 0f;
                }
                Vector3 predictedTargetPos = puppet.ServerPos + extrapVel * extrapDt;

                // 2. Framerate-independent exponential correction (snap only when error > 8m).
                Vector3 prevPos = puppet.Body.Position;
                float errSq = Vector3.DistanceSquared(prevPos, predictedTargetPos);
                bool snapped = errSq > ClientCreatureSnapDistanceSq;
                Vector3 nextPos = snapped
                    ? predictedTargetPos
                    : Vector3.Lerp(prevPos, predictedTargetPos, posAlpha);

                // 3. Shortest-angle Yaw & Pitch interpolation (never spins 360° across ±π).
                float yawDiff = WrapAngle(puppet.ServerYaw - puppet.CurrentYaw);
                puppet.CurrentYaw = snapped
                    ? puppet.ServerYaw
                    : WrapAngle(puppet.CurrentYaw + yawDiff * rotAlpha);

                puppet.Body.Position = nextPos;
                puppet.Body.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, puppet.CurrentYaw);

                float yawDelta = snapped ? 0f : WrapAngle(puppet.CurrentYaw - puppet.PrevYaw);
                puppet.PrevYaw = puppet.CurrentYaw;
                float yawRate = Math.Clamp(yawDelta / safeDt, -5f, 5f);

                puppet.SmoothedPitch = snapped
                    ? puppet.ServerPitch
                    : puppet.SmoothedPitch + (puppet.ServerPitch - puppet.SmoothedPitch) * rotAlpha;

                puppet.SmoothedLookX = snapped
                    ? puppet.ServerLookX
                    : puppet.SmoothedLookX + (puppet.ServerLookX - puppet.SmoothedLookX) * rotAlpha;

                if (dt > 0f)
                {
                    if (puppet.FeedOrderTimer > 0f) puppet.FeedOrderTimer = MathF.Max(0f, puppet.FeedOrderTimer - safeDt);
                    if (puppet.HeadShakeTimer > 0f) puppet.HeadShakeTimer = MathF.Max(0f, puppet.HeadShakeTimer - safeDt);
                }

                int animBits = puppet.IsDead ? 0 : puppet.RemoteAnimBits;
                bool feedActive = !puppet.IsDead && ((animBits & (int)CreatureAnimBits.FeedOrder) != 0 || puppet.FeedOrderTimer > 0f);
                bool attackActive = !puppet.IsDead && ((animBits & (int)CreatureAnimBits.AttackOrder) != 0 || puppet.AttackOrderTimer > 0f);
                bool headShakeActive = !puppet.IsDead && ((animBits & (int)CreatureAnimBits.HeadShake) != 0 || puppet.HeadShakeTimer > 0f);
                bool digInMudActive = !puppet.IsDead && (animBits & (int)CreatureAnimBits.DigInMud) != 0;
                bool fishFlopping = !puppet.IsDead && (animBits & (int)CreatureAnimBits.FishFlopping) != 0;
                bool isCrouching = !puppet.IsDead && (animBits & (int)CreatureAnimBits.IsCrouching) != 0;
                bool isSleeping = !puppet.IsDead && (animBits & (int)CreatureAnimBits.IsSleeping) != 0;

                // Mirror crouch state onto Body (since ComponentBody.Update is skipped on puppets).
                puppet.Body.IsCrouching = isCrouching;
                puppet.Body.CrouchFactor = isCrouching
                    ? MathF.Min(1f, puppet.Body.CrouchFactor + 4f * safeDt)
                    : MathF.Max(0f, puppet.Body.CrouchFactor - 4f * safeDt);

                // 4. Low-pass-filtered animation velocity driven strictly by Host ServerVel (never from
                //    noisy frame-to-frame lerp deltas), with rest hysteresis (0.18 m/s start, 0.06 m/s stop)
                //    so legs/wings/tails never flicker across SC 2.4's 0.20 m/s phase-reset cliff.
                Vector3 desiredAnimVel = (puppet.IsDead || timeSincePacket > ClientCreatureStaleVelCutoffSeconds)
                    ? Vector3.Zero
                    : puppet.ServerVel;
                if (!isAirborne && !isInWater)
                {
                    desiredAnimVel.Y = 0f;
                }
                puppet.SmoothedServerVel = snapped
                    ? desiredAnimVel
                    : Vector3.Lerp(puppet.SmoothedServerVel, desiredAnimVel, velAlpha);

                Matrix bodyFrame = puppet.Body.Matrix;
                float rawForwardSpeed = Vector3.Dot(puppet.SmoothedServerVel, bodyFrame.Forward);
                float rawHorizSpeed = MathF.Sqrt(
                    puppet.SmoothedServerVel.X * puppet.SmoothedServerVel.X
                    + puppet.SmoothedServerVel.Z * puppet.SmoothedServerVel.Z);
                float rawTotalSpeed = puppet.SmoothedServerVel.Length();
                float motionMetric = (isAirborne || isInWater)
                    ? rawTotalSpeed
                    : MathF.Max(MathF.Abs(rawForwardSpeed), rawHorizSpeed);

                if (puppet.IsDead)
                {
                    puppet.IsAnimMoving = false;
                }
                else if (puppet.IsAnimMoving)
                {
                    if (motionMetric < ClientCreatureAnimStopSpeed) puppet.IsAnimMoving = false;
                }
                else
                {
                    if (motionMetric > ClientCreatureAnimStartSpeed) puppet.IsAnimMoving = true;
                }

                float animForwardSpeed = 0f;
                Vector3 animBodyVel = Vector3.Zero;
                if (puppet.IsAnimMoving)
                {
                    if (isAirborne || isInWater)
                    {
                        animForwardSpeed = rawForwardSpeed;
                        animBodyVel = puppet.SmoothedServerVel;
                    }
                    else
                    {
                        float absFwd = MathF.Abs(rawForwardSpeed);
                        float sign = rawForwardSpeed < -0.15f ? -1f : 1f;
                        float effectiveMag = MathF.Max(absFwd, rawHorizSpeed);
                        if (effectiveMag < ClientCreatureAnimFloorSpeed)
                        {
                            effectiveMag = ClientCreatureAnimFloorSpeed;
                        }
                        animForwardSpeed = sign * effectiveMag;
                        animBodyVel = bodyFrame.Forward * animForwardSpeed;
                    }
                }

                puppet.KinematicVelocity = animBodyVel;
                puppet.Body.Velocity = animBodyVel;
                puppet.Body.StandingOnValue = ResolveClientCreatureStandingOnValue(
                    m_subsystemTerrain?.Terrain,
                    nextPos,
                    isAirborne,
                    isInWater);

                // 5. Drive exact Locomotion & Model fields expected by all 5 ComponentCreatureModel
                //    subclasses and SC 2.4 AnimationDrivers (with ComponentLocomotion parked so nothing
                //    overwrites SlipSpeed or Last*Order before UpdateOrder=10).
                if (puppet.Locomotion != null)
                {
                    puppet.Locomotion.DisableInputMovement = true;
                    puppet.Locomotion.EnableGravityOnDeathOrStun = false;
                    float effectiveLookX = puppet.SmoothedLookX;
                    if (headShakeActive && MathF.Abs(puppet.ServerLookX) < 0.08f)
                    {
                        effectiveLookX = MathF.Sin((float)now * 16f) * 0.45f;
                    }
                    puppet.Locomotion.LookAngles = new Vector2(effectiveLookX, puppet.SmoothedPitch);
                    puppet.Locomotion.LookOrder = Vector2.Zero;
                    puppet.Locomotion.WalkOrder = null;
                    puppet.Locomotion.FlyOrder = null;
                    puppet.Locomotion.SwimOrder = null;
                    puppet.Locomotion.TurnOrder = Vector2.Zero;

                    float turnSpeed = puppet.Locomotion.TurnSpeed > 0.1f ? puppet.Locomotion.TurnSpeed : 2f;
                    float turnOrderX = Math.Clamp(-yawRate / turnSpeed, -1f, 1f);
                    puppet.Locomotion.LastTurnOrder = new Vector2(turnOrderX, 0f);

                    puppet.Locomotion.SlipSpeed = (!puppet.IsDead && puppet.IsAnimMoving) ? animForwardSpeed : 0f;

                    float walkSpeed = puppet.Locomotion.WalkSpeed > 0.1f ? puppet.Locomotion.WalkSpeed : 3f;
                    puppet.Locomotion.LastWalkOrder = (!puppet.IsDead && !isAirborne && !isInWater && puppet.IsAnimMoving)
                        ? new Vector2(0f, Math.Clamp(animForwardSpeed / walkSpeed, -1f, 1.5f))
                        : null;

                    if (puppet.Model is ComponentBirdModel)
                    {
                        // Strictly driven by Host IsAirborne: folded wings on ground, flapping/gliding in air.
                        puppet.Locomotion.LastFlyOrder = isAirborne
                            ? new Vector3(
                                0f,
                                Math.Clamp(puppet.SmoothedServerVel.Y * 0.25f, -0.5f, 1f),
                                rawTotalSpeed > 3f ? 1.2f : 0.8f)
                            : null;
                        puppet.Locomotion.LastSwimOrder = null;
                        puppet.Locomotion.m_flying = isAirborne;
                        puppet.Locomotion.m_swimming = false;
                    }
                    else if (puppet.Model is ComponentFishModel fishModel)
                    {
                        bool activelySwimming = !puppet.IsDead && isInWater && puppet.IsAnimMoving;
                        float swimSpeed = puppet.Locomotion.SwimSpeed > 0.1f ? puppet.Locomotion.SwimSpeed : 3.5f;
                        puppet.Locomotion.LastFlyOrder = null;
                        puppet.Locomotion.LastSwimOrder = activelySwimming
                            ? new Vector3(0f, 0f, Math.Clamp(rawTotalSpeed / swimSpeed, 0.35f, 1.4f))
                            : null;
                        puppet.Locomotion.m_flying = false;
                        puppet.Locomotion.m_swimming = !puppet.IsDead && isInWater;
                        // Phase 13.3: Drive fish mud-digging and out-of-water flopping; otherwise leave
                        // BendOrder null so ComponentFishModel.Update smoothly lerps m_tailTurn.X from LastTurnOrder.X.
                        fishModel.DigInOrder = digInMudActive ? 0.5f : 0f;
                        fishModel.BendOrder = fishFlopping ? MathF.Sin((float)now * 18f) : null;
                    }
                    else
                    {
                        puppet.Locomotion.LastFlyOrder = null;
                        puppet.Locomotion.LastSwimOrder = null;
                        puppet.Locomotion.m_flying = false;
                        puppet.Locomotion.m_swimming = !puppet.IsDead && isInWater;
                    }
                }

                if (puppet.Model != null)
                {
                    puppet.Model.LookRandomOrder = false;
                    // Keep LookAtOrder null on fauna puppets so ComponentCreatureModel.SyncAnimationParameters
                    // does not inject world-space Atan2 into LookAngleX; Locomotion.LookAngles drives head yaw/pitch.
                    puppet.Model.LookAtOrder = null;

                    if (puppet.IsDead)
                    {
                        puppet.Model.DeathPhase = MathF.Min(1f, puppet.Model.DeathPhase + 3f * safeDt);
                    }
                    else
                    {
                        if (feedActive)
                        {
                            puppet.Model.FeedOrder = true;
                        }
                        if (attackActive)
                        {
                            if (puppet.AttackOrderTimer > 0f)
                            {
                                puppet.AttackOrderTimer = MathF.Max(0f, puppet.AttackOrderTimer - safeDt);
                            }
                            puppet.Model.AttackOrder = true;
                        }
                        if (headShakeActive)
                        {
                            puppet.Model.HeadShakeOrder = 0.25f;
                        }
                        if (puppet.Model is ComponentHumanModel humanModel)
                        {
                            if ((animBits & (int)CreatureAnimBits.RowLeft) != 0) humanModel.RowLeftOrder = true;
                            if ((animBits & (int)CreatureAnimBits.RowRight) != 0) humanModel.RowRightOrder = true;
                            if (isSleeping)
                            {
                                if (puppet.Sleep != null)
                                {
                                    puppet.Sleep.m_sleepStartTime ??= m_subsystemGameInfo != null ? m_subsystemGameInfo.TotalElapsedGameTime : 0.0;
                                }
                                else
                                {
                                    humanModel.m_lieDownFactorModel = MathF.Min(1f, humanModel.m_lieDownFactorModel + 3f * safeDt);
                                }
                            }
                            else if (puppet.Sleep != null)
                            {
                                puppet.Sleep.m_sleepStartTime = null;
                            }
                        }
                    }
                }

                // Sync ComponentOnFire visual flames strictly with Host state (block local fire checks
                // and explicitly stop/remove OnFireParticleSystem whenever IsOnFire turns false).
                if (puppet.OnFire != null)
                {
                    puppet.OnFire.m_nextCheckTime = double.MaxValue;
                    if (puppet.IsOnFire && !puppet.IsDead)
                    {
                        if (puppet.OnFire.m_fireDuration < 1.5f)
                        {
                            puppet.OnFire.SetOnFire(null, 3.0f);
                        }
                    }
                    else if (puppet.OnFire.IsOnFire || puppet.OnFire.m_onFireParticleSystem != null)
                    {
                        ForceExtinguishOnFire(puppet.OnFire);
                    }
                }
            }

            for (int i = 0; i < m_clientStaleCreaturesScratch.Count; i++)
            {
                ApplyClientCreatureDespawn(m_clientStaleCreaturesScratch[i]);
            }
        }
    }
}
