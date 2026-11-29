using System;
using System.Collections.Generic;
using Engine;
using GameEntitySystem;

namespace Game
{
    /// <summary>
    /// Phase 12.3 (Block B): Host-authoritative Combat, Damage, Death, Respawn &amp; Configurable PvP
    /// via Packet 0x12 (44 B wire / 36 B CombatEventFFI, reliable ACK 0x04).
    /// - Host owns PvP ON/OFF setting (default ON), broadcasts PvpConfig (5) on toggle and peer join,
    ///   arbitrates Client melee AttackRequests (1) with range (&lt;= 6.5m) &amp; rate (&gt;= 0.25s) guards,
    ///   arbitrates Host melee and projectile hits on RemotePlayerPuppets, forwards occluded vanilla
    ///   SubsystemExplosions damage &amp; radial impulse to affected Clients (independent of PvP), and
    ///   relays VitalSync (3) / RespawnNotice (4) across the room.
    /// - Client applies DamageApply (2) via ComponentHealth.Injure + ComponentBody.ApplyImpulse +
    ///   ComponentOnFire.SetOnFire (respecting Creative / IsInvulnerable), emits VitalSync (3) on
    ///   health/fire/death changes and RespawnNotice (4) on respawn, and renders remote health/fire/
    ///   death/respawn cleanly on RemotePlayerPuppets.
    /// </summary>
    public partial class SubsystemMultiplayerBridge
    {
        private static SubsystemMultiplayerBridge s_activeBridgeInstance;

        /// <summary>
        /// Room-wide PvP toggle (Host-authoritative; default ON). Replicated to Clients via 0x12 PvpConfig (5).
        /// </summary>
        public static bool IsPvpEnabled { get; private set; } = true;

        private SubsystemParticles m_subsystemParticles;
        private readonly Game.Random m_combatRandom = new();

        // Phase 12.3 Packet 0x12 telemetry counters (logged & reset every 2.5s in Hud.cs).
        private int m_combat12Tx;
        private int m_combat12Rx;
        private int m_combat12Rejected;

        private readonly CombatEventFFI[] m_combatEventsBuffer = new CombatEventFFI[64];
        private const int CombatPollMaxRounds = 16;

        // Host melee anti-spam cooldowns per Client id (seconds).
        private readonly Dictionary<byte, double> m_hostMeleeLastAttackTime = new();
        private const double HostMeleeMinIntervalSeconds = 0.25;
        private const float HostMeleeMaxDistance = 6.5f;
        private const float MaxDamageImpulseMagnitude = 35.0f;

        // Local vital state tracker for VitalSync (3) & RespawnNotice (4).
        private bool m_hasSentInitialVital;
        private float m_lastSentHealth = 1f;
        private bool m_lastSentIsDead;
        private bool m_lastSentIsOnFire;
        private Entity m_lastTrackedLocalEntity;

        // Phase 12.3.1 live Creative <-> Survival toggle state.
        private GameMode m_originalSurvivalMode = GameMode.Challenging;
        private double m_modeSwitchSafeFallStart;
        private double m_modeSwitchSafeFallUntil;

        public static void SetHostPvpEnabled(bool enabled)
        {
            IsPvpEnabled = enabled;
            SubsystemMultiplayerBridge bridge = s_activeBridgeInstance;
            if (bridge != null && IsRoomActive && IsHost)
            {
                bridge.SendPvpConfigToPeer(255);
                bridge.BroadcastSystemChat($"PvP cambiado a: {(enabled ? "ON" : "OFF")}.", enabled ? Color.Orange : Color.LightGreen);
                ComponentPlayer lp = bridge.GetLocalPlayerForEvents();
                lp?.ComponentGui?.DisplaySmallMessage($"[SC2] PvP cambiado a: {(enabled ? "ON" : "OFF")}", enabled ? Color.Orange : Color.LightGreen, false, false);
                Log.Information($"[SC2-NetCore] Host toggled PvP -> {(enabled ? "ON" : "OFF")}");
            }
        }

        public static GameMode? GetCurrentWorldGameMode()
        {
            return s_activeBridgeInstance?.m_subsystemGameInfo?.WorldSettings?.GameMode;
        }

        public static bool ToggleHostGameMode(out GameMode newMode)
        {
            newMode = GameMode.Challenging;
            SubsystemMultiplayerBridge bridge = s_activeBridgeInstance;
            WorldSettings ws = bridge?.m_subsystemGameInfo?.WorldSettings;
            if (bridge == null || ws == null) return false;
            if (IsRoomActive && !IsHost) return false;

            GameMode current = ws.GameMode;
            GameMode target = current == GameMode.Creative
                ? (bridge.m_originalSurvivalMode != GameMode.Creative ? bridge.m_originalSurvivalMode : GameMode.Challenging)
                : GameMode.Creative;

            bridge.ApplyLiveGameMode(target, broadcastToPeers: IsRoomActive && IsHost, sourceLabel: IsHost ? "Host" : "Offline");
            newMode = target;
            return true;
        }

        private void InitCombatSubsystems()
        {
            s_activeBridgeInstance = this;
            m_subsystemParticles = Project.FindSubsystem<SubsystemParticles>(throwOnError: false);

            WorldSettings ws = m_subsystemGameInfo?.WorldSettings;
            m_originalSurvivalMode = (ws != null && ws.GameMode != GameMode.Creative)
                ? ws.GameMode
                : GameMode.Challenging;
            m_modeSwitchSafeFallStart = 0.0;
            m_modeSwitchSafeFallUntil = 0.0;
        }

        internal void ResetCombatState()
        {
            if (ReferenceEquals(s_activeBridgeInstance, this))
            {
                s_activeBridgeInstance = null;
            }

            m_hostMeleeLastAttackTime.Clear();
            m_hasSentInitialVital = false;
            m_lastSentHealth = 1f;
            m_lastSentIsDead = false;
            m_lastSentIsOnFire = false;
            m_lastTrackedLocalEntity = null;

            m_originalSurvivalMode = GameMode.Challenging;
            m_modeSwitchSafeFallStart = 0.0;
            m_modeSwitchSafeFallUntil = 0.0;

            m_combat12Tx = 0;
            m_combat12Rx = 0;
            m_combat12Rejected = 0;
        }

        /// <summary>
        /// Phase 12.3.1: Switches GameMode live without leaving the world, preserving position,
        /// rotation, clothing, and survival inventory (both ComponentInventory and ComponentCreativeInventory
        /// coexist permanently on the player Entity). Re-syncs all components that cache GameMode in Load()
        /// and keeps Client's ComponentPickableGathererPlayer parked for 0x0B authority.
        /// </summary>
        internal void ApplyLiveGameMode(GameMode targetMode, bool broadcastToPeers, string sourceLabel)
        {
            if ((int)targetMode < (int)GameMode.Creative || (int)targetMode > (int)GameMode.Adventure) return;

            WorldSettings ws = m_subsystemGameInfo?.WorldSettings;
            if (ws == null) return;

            GameMode prevMode = ws.GameMode;
            if (prevMode != GameMode.Creative)
            {
                m_originalSurvivalMode = prevMode;
            }
            if (targetMode != GameMode.Creative)
            {
                m_originalSurvivalMode = targetMode;
            }

            if (prevMode == targetMode)
            {
                EnsureClientGathererControl();
                return;
            }

            ws.GameMode = targetMode;
            bool isCreative = targetMode == GameMode.Creative;
            bool survivalMech = ws.AreAdventureSurvivalMechanicsEnabled;

            // Keep food-rot subsystem parity with live mode (caches GameMode in Load).
            SubsystemRotBlockBehavior rotBehavior = Project.FindSubsystem<SubsystemRotBlockBehavior>(false);
            if (rotBehavior != null)
            {
                rotBehavior.m_isRotEnabled = targetMode != GameMode.Creative && targetMode != GameMode.Adventure;
            }

            ComponentPlayer lp = GetLocalPlayerForEvents();
            if (lp?.Entity != null)
            {
                // 1. Close any open modal panel (CreativeInventoryWidget / FullInventoryWidget) before swapping inventories.
                ComponentGui gui = lp.ComponentGui;
                if (gui != null)
                {
                    gui.ModalPanelWidget = null;
                }

                // 2. Swap active IInventory between ComponentCreativeInventory and ComponentInventory in-place,
                // preserving the player's survival inventory untouched in memory and in world saves.
                IInventory targetInv = isCreative
                    ? (IInventory)lp.Entity.FindComponent<ComponentCreativeInventory>()
                    : (IInventory)lp.Entity.FindComponent<ComponentInventory>();
                if (lp.ComponentMiner != null && targetInv != null)
                {
                    lp.ComponentMiner.Inventory = targetInv;
                    lp.ComponentMiner.DigCellFace = null;
                    lp.ComponentMiner.m_digProgress = 0f;
                }

                // 3. Rebuild hotbar for the newly bound inventory (10 creative slots vs survival hotbar).
                if (gui?.ShortInventoryWidget != null && lp.ComponentMiner?.Inventory != null)
                {
                    gui.ShortInventoryWidget.AssignComponents(lp.ComponentMiner.Inventory);
                }

                // 4. Keep ComponentPickableGathererPlayer bound to the active inventory (and parked on Client for 0x0B).
                ComponentPickableGathererPlayer gatherer = lp.Entity.FindComponent<ComponentPickableGathererPlayer>();
                if (gatherer != null && lp.ComponentMiner?.Inventory != null)
                {
                    gatherer.m_inventory = lp.ComponentMiner.Inventory;
                }
                EnsureClientGathererControl();

                // 5. Refresh ComponentGui widgets that were initialized from WorldSettings.GameMode in Load().
                if (gui != null)
                {
                    if (gui.m_creativeFlyButtonWidget != null) gui.m_creativeFlyButtonWidget.IsVisible = isCreative;
                    if (gui.m_timeOfDayButtonWidget != null) gui.m_timeOfDayButtonWidget.IsVisible = isCreative;
                    if (gui.m_lightningButtonWidget != null) gui.m_lightningButtonWidget.IsVisible = isCreative;
                    if (gui.m_precipitationButtonWidget != null) gui.m_precipitationButtonWidget.IsVisible = isCreative && ws.AreWeatherEffectsEnabled;
                    if (gui.m_fogButtonWidget != null) gui.m_fogButtonWidget.IsVisible = isCreative && ws.AreWeatherEffectsEnabled;
                    if (gui.HealthBarWidget != null) gui.HealthBarWidget.IsVisible = !isCreative;
                    if (gui.FoodBarWidget != null) gui.FoodBarWidget.IsVisible = !isCreative && survivalMech;
                    if (gui.TemperatureBarWidget != null) gui.TemperatureBarWidget.IsVisible = !isCreative && survivalMech;
                    if (gui.LevelLabelWidget != null) gui.LevelLabelWidget.IsVisible = !isCreative && survivalMech;
                }

                // 6. Refresh ComponentClothing dress limit & ComponentLevel cached mode label.
                if (lp.ComponentClothing != null)
                {
                    lp.ComponentClothing.EnableDressLimit = !isCreative && survivalMech;
                }
                if (lp.ComponentLevel != null)
                {
                    try
                    {
                        lp.ComponentLevel.m_cachedGameModeString = string.Format(
                            LanguageControl.Get(ComponentLevel.fName, 12),
                            LanguageControl.Get("GameMode", targetMode.ToString()));
                    }
                    catch { }
                }

                // 7. Apply mode-specific flight, invulnerability, and clean vitals restoration.
                if (isCreative)
                {
                    m_modeSwitchSafeFallStart = 0.0;
                    m_modeSwitchSafeFallUntil = 0.0;

                    if (lp.ComponentHealth != null)
                    {
                        lp.ComponentHealth.IsInvulnerable = true;
                        if (lp.ComponentHealth.Health > 0f)
                        {
                            lp.ComponentHealth.Health = 1f;
                            lp.ComponentHealth.m_lastHealth = 1f;
                            lp.ComponentHealth.Air = 1f;
                            lp.ComponentHealth.m_redScreenFactor = 0f;
                        }
                    }
                    GetPlayerOnFire(lp)?.Extinguish();
                }
                else
                {
                    bool wasFlying = lp.ComponentLocomotion?.IsCreativeFlyEnabled ?? false;
                    if (lp.ComponentLocomotion != null)
                    {
                        lp.ComponentLocomotion.IsCreativeFlyEnabled = false;
                        lp.ComponentLocomotion.FlyOrder = null;
                    }
                    if (lp.ComponentBody != null)
                    {
                        lp.ComponentBody.IsGravityEnabled = true;
                        lp.ComponentBody.IsGroundDragEnabled = true;
                        lp.ComponentBody.IsWaterDragEnabled = true;
                        if (wasFlying || lp.ComponentBody.Velocity.Y < 0f)
                        {
                            lp.ComponentBody.Velocity = new Vector3(
                                lp.ComponentBody.Velocity.X * 0.25f,
                                0f,
                                lp.ComponentBody.Velocity.Z * 0.25f);
                        }
                    }

                    if (lp.ComponentHealth != null)
                    {
                        lp.ComponentHealth.IsInvulnerable = false;
                        if (lp.ComponentHealth.Health > 0f)
                        {
                            lp.ComponentHealth.Health = 1f;
                            lp.ComponentHealth.m_lastHealth = 1f;
                            lp.ComponentHealth.Air = 1f;
                            lp.ComponentHealth.m_redScreenFactor = 0f;
                            lp.ComponentHealth.m_wasStanding = true;
                        }
                    }

                    GetPlayerOnFire(lp)?.Extinguish();

                    if (lp.ComponentVitalStats != null)
                    {
                        lp.ComponentVitalStats.Food = 1f;
                        lp.ComponentVitalStats.m_lastFood = 1f;
                        lp.ComponentVitalStats.Stamina = 1f;
                        lp.ComponentVitalStats.m_lastStamina = 1f;
                        lp.ComponentVitalStats.Sleep = 1f;
                        lp.ComponentVitalStats.m_lastSleep = 1f;
                        lp.ComponentVitalStats.Temperature = 12f;
                        lp.ComponentVitalStats.m_lastTemperature = 12f;
                        lp.ComponentVitalStats.Wetness = 0f;
                        lp.ComponentVitalStats.m_lastWetness = 0f;
                        lp.ComponentVitalStats.m_sleepBlackoutDuration = 0f;
                        lp.ComponentVitalStats.m_sleepBlackoutFactor = 0f;
                        lp.ComponentVitalStats.m_temperatureBlackoutDuration = 0f;
                        lp.ComponentVitalStats.m_temperatureBlackoutFactor = 0f;
                    }

                    // Protect player from lethal fall damage if Creative was turned off mid-air.
                    double now = Time.RealTime;
                    m_modeSwitchSafeFallStart = now;
                    m_modeSwitchSafeFallUntil = now + 8.0;
                }
            }
            else
            {
                EnsureClientGathererControl();
            }

            string displayMode = isCreative ? "Creativo" : $"Supervivencia ({targetMode})";
            lp?.ComponentGui?.DisplaySmallMessage($"[SC2] Modo de juego: {displayMode}", isCreative ? Color.Cyan : Color.LightGreen, false, false);
            Log.Information($"[SC2-NetCore] Live GameMode changed ({sourceLabel}): {prevMode} -> {targetMode}");

            if (broadcastToPeers && IsRoomActive && IsHost)
            {
                SendPvpConfigToPeer(255);
                BroadcastHostWorldInfo(Project);
                BroadcastSystemChat($"Modo de juego cambiado a: {displayMode}.", isCreative ? Color.Cyan : Color.LightGreen);
            }
        }

        /// <summary>
        /// ModLoader.CalculateFallDamage hook: absorbs fall damage during the brief grace window
        /// right after switching Creative -> Survival so a mid-air player lands safely without dying.
        /// </summary>
        internal void OnCombatCalculateFallDamage(ComponentHealth componentHealth, ref float fallDamage)
        {
            if (m_modeSwitchSafeFallUntil <= 0.0 || componentHealth == null) return;

            double now = Time.RealTime;
            if (now > m_modeSwitchSafeFallUntil)
            {
                m_modeSwitchSafeFallUntil = 0.0;
                return;
            }

            ComponentPlayer lp = GetLocalPlayerForEvents();
            if (lp?.Entity != null && ReferenceEquals(componentHealth.Entity, lp.Entity))
            {
                if (fallDamage > 0f)
                {
                    fallDamage = 0f;
                    // End grace shortly after absorbing the landing impact.
                    m_modeSwitchSafeFallUntil = Math.Min(m_modeSwitchSafeFallUntil, now + 0.25);
                }
                else if (now > m_modeSwitchSafeFallStart + 0.5
                    && lp.ComponentBody != null
                    && (lp.ComponentBody.StandingOnValue.HasValue
                        || lp.ComponentBody.StandingOnBody != null
                        || lp.ComponentBody.ImmersionFactor > 0.25f))
                {
                    m_modeSwitchSafeFallUntil = 0.0;
                }
            }
        }

        private bool EmitCombatEvent(in CombatEventFFI ev)
        {
            if (!IsRoomActive) return false;
            if (NativeBridge.PushCombatEvent(in ev))
            {
                m_combat12Tx++;
                return true;
            }
            m_combat12Rejected++;
            return false;
        }

        private bool TryFindPuppetByEntity(Entity entity, out RemotePlayerPuppet found)
        {
            if (entity != null)
            {
                foreach (RemotePlayerPuppet puppet in m_puppets.Values)
                {
                    if (ReferenceEquals(puppet.Entity, entity))
                    {
                        found = puppet;
                        return true;
                    }
                }
            }
            found = null;
            return false;
        }

        /// <summary>
        /// Sends PvpConfig (5) from Host to a specific joining Client (1..=7) or broadcast (255),
        /// piggybacking the authoritative live GameMode via CombatFlags.HasGameMode (0x08) in ItemValue.
        /// </summary>
        private void SendPvpConfigToPeer(byte targetId)
        {
            if (!IsHost || !IsRoomActive) return;

            WorldSettings ws = m_subsystemGameInfo?.WorldSettings;
            bool hasGameMode = ws != null;
            int gameModeValue = hasGameMode ? (int)ws.GameMode : 0;

            EmitCombatEvent(new CombatEventFFI
            {
                Action = (byte)CombatAction.PvpConfig,
                AttackerId = 0,
                TargetId = targetId,
                Flags = NativeBridge.PackCombatFlags(IsPvpEnabled, false, false, DamageCause.Unknown, hasGameMode),
                Amount = 0f,
                ItemValue = gameModeValue,
                X = 0f,
                Y = 0f,
                Z = 0f,
                IX = 0f,
                IY = 0f,
                IZ = 0f
            });
        }

        private static ComponentOnFire GetPlayerOnFire(ComponentPlayer player)
        {
            return player?.Entity?.FindComponent<ComponentOnFire>();
        }

        /// <summary>
        /// Sends Host's current vital status to peers (called when a new Client joins).
        /// </summary>
        private void SendHostVitalSnapshotToRoom()
        {
            if (!IsHost || !IsRoomActive) return;
            ComponentPlayer lp = GetLocalPlayerForEvents();
            if (lp?.ComponentHealth == null) return;

            float hp = Math.Clamp(lp.ComponentHealth.Health, 0f, 1f);
            bool dead = hp <= 0f;
            bool onFire = !dead && (GetPlayerOnFire(lp)?.IsOnFire ?? false);
            Vector3 pos = lp.ComponentBody != null ? lp.ComponentBody.Position : Vector3.Zero;

            EmitCombatEvent(new CombatEventFFI
            {
                Action = (byte)CombatAction.VitalSync,
                AttackerId = 0,
                TargetId = 0,
                Flags = NativeBridge.PackCombatFlags(IsPvpEnabled, dead, onFire, DamageCause.Unknown),
                Amount = hp,
                ItemValue = 0,
                X = pos.X,
                Y = pos.Y,
                Z = pos.Z,
                IX = 0f,
                IY = 0f,
                IZ = 0f
            });
        }

        // =========================================================================================
        // MODLOADER COMBAT & EXPLOSION HOOKS
        // =========================================================================================

        /// <summary>
        /// ModLoader.OnMinerHit hook:
        /// - Preserves Phase 11 ToolUse melee swoosh audio.
        /// - Blocks PvP hits cleanly when IsPvpEnabled == false.
        /// - On a Client with PvP ON, emits AttackRequest (0x12 action 1) to Host when hitting a puppet.
        /// </summary>
        internal void OnCombatMinerHit(
            ComponentMiner miner,
            ComponentBody componentBody,
            Vector3 hitPoint,
            Vector3 hitDirection,
            ref float attackPower,
            ref float playerProbability,
            ref float creatureProbability)
        {
            OnLocalMinerHit(miner, hitPoint);

            if (!IsRoomActive || !s_isGameplayActive || miner == null || componentBody == null) return;

            // Phase 13: Client melee hunting against replicated 0x0C creature puppets.
            if (!IsHost && TryHandleClientCreatureMeleeHit(miner, componentBody, hitPoint, hitDirection, ref attackPower, ref playerProbability, ref creatureProbability))
            {
                return;
            }

            if (!TryFindPuppetByEntity(componentBody.Entity, out RemotePlayerPuppet targetPuppet)) return;

            if (!IsPvpEnabled || targetPuppet.IsDead)
            {
                attackPower = 0f;
                playerProbability = 0f;
                creatureProbability = 0f;
                return;
            }

            if (!IsHost)
            {
                ComponentPlayer localPlayer = GetLocalPlayerForEvents();
                if (localPlayer != null && ReferenceEquals(miner.ComponentPlayer, localPlayer) && attackPower > 0f)
                {
                    float effectivePower = attackPower * miner.StrengthFactor;
                    Vector3 dir = hitDirection.LengthSquared() > 1e-4f
                        ? Vector3.Normalize(hitDirection)
                        : Vector3.UnitZ;

                    EmitCombatEvent(new CombatEventFFI
                    {
                        Action = (byte)CombatAction.AttackRequest,
                        AttackerId = LocalPlayerId,
                        TargetId = targetPuppet.PlayerId,
                        Flags = NativeBridge.PackCombatFlags(IsPvpEnabled, false, false, DamageCause.Melee),
                        Amount = effectivePower,
                        ItemValue = miner.ActiveBlockValue,
                        X = hitPoint.X,
                        Y = hitPoint.Y,
                        Z = hitPoint.Z,
                        IX = dir.X,
                        IY = dir.Y,
                        IZ = dir.Z
                    });
                }

                // Never deal local damage to a puppet on Client; Host arbitrates and sends DamageApply.
                attackPower = 0f;
                playerProbability = 0f;
                creatureProbability = 0f;
            }
        }

        /// <summary>
        /// ModLoader.OnProjectileHitBody hook:
        /// - On Client: suppresses all local projectile body damage/ignition.
        /// - On Host: enforces PvP ON/OFF for player-owned projectiles hitting Host or RemotePlayerPuppets,
        ///   and emits DamageApply (0x12 action 2) when a projectile hits a RemotePlayerPuppet.
        /// </summary>
        internal void OnCombatProjectileHitBody(
            Projectile projectile,
            BodyRaycastResult bodyRaycastResult,
            ref Attackment attackment,
            ref bool ignoreBody)
        {
            if (!IsRoomActive || projectile == null) return;

            if (!IsHost)
            {
                ignoreBody = true;
                if (attackment != null)
                {
                    attackment.AttackPower = 0f;
                    attackment.ImpulseFactor = 0f;
                    attackment.AllowImpulseAndStunWhenDamageIsZero = false;
                }
                return;
            }

            Entity targetEntity = bodyRaycastResult.ComponentBody?.Entity;
            if (targetEntity == null) return;

            TryGetHostProjectileMeta(projectile, out byte ownerId, out bool isFromDispenser, out double spawnRealTime);

            // Case 1: Projectile hits a RemotePlayerPuppet (a Client player).
            if (TryFindPuppetByEntity(targetEntity, out RemotePlayerPuppet targetPuppet))
            {
                // Ignore dead puppets or immediate self-collision at launch.
                if (targetPuppet.IsDead
                    || (!isFromDispenser && ownerId == targetPuppet.PlayerId && (Time.RealTime - spawnRealTime) < 0.25))
                {
                    ignoreBody = true;
                    if (attackment != null)
                    {
                        attackment.AttackPower = 0f;
                        attackment.ImpulseFactor = 0f;
                        attackment.AllowImpulseAndStunWhenDamageIsZero = false;
                    }
                    return;
                }

                bool isPlayerProjectile = !isFromDispenser;
                if (isPlayerProjectile && !IsPvpEnabled)
                {
                    ignoreBody = true;
                    if (attackment != null)
                    {
                        attackment.AttackPower = 0f;
                        attackment.ImpulseFactor = 0f;
                        attackment.AllowImpulseAndStunWhenDamageIsZero = false;
                    }
                    return;
                }

                float rawPower = attackment != null ? attackment.AttackPower : 0f;
                if (rawPower > 0f || projectile.IsIncendiary)
                {
                    float resilience = targetPuppet.Health != null && targetPuppet.Health.AttackResilience > 0f
                        ? targetPuppet.Health.AttackResilience
                        : 20f;
                    float injuryAmount = rawPower > 0f ? rawPower / resilience : 0f;
                    Vector3 hitDir = projectile.Velocity.LengthSquared() > 1e-4f
                        ? Vector3.Normalize(projectile.Velocity)
                        : Vector3.UnitZ;
                    float impFactor = attackment != null ? attackment.ImpulseFactor : 2.0f;
                    Vector3 impulse = impFactor * Vector3.Normalize(hitDir + new Vector3(0f, 0.2f, 0f));
                    Vector3 hitPt = bodyRaycastResult.HitPoint();

                    EmitCombatEvent(new CombatEventFFI
                    {
                        Action = (byte)CombatAction.DamageApply,
                        AttackerId = isFromDispenser ? (byte)255 : ownerId,
                        TargetId = targetPuppet.PlayerId,
                        Flags = NativeBridge.PackCombatFlags(IsPvpEnabled, false, projectile.IsIncendiary, DamageCause.Projectile),
                        Amount = injuryAmount,
                        ItemValue = projectile.Value,
                        X = hitPt.X,
                        Y = hitPt.Y,
                        Z = hitPt.Z,
                        IX = impulse.X,
                        IY = impulse.Y,
                        IZ = impulse.Z
                    });

                    // Play authentic body impact audio & flash puppet red on Host.
                    if (m_subsystemAudio != null && IsSoundAudible3D(hitPt, 4f, 2f))
                    {
                        m_subsystemAudio.PlayRandomSound("Audio/Impacts/Body", 1f, m_combatRandom.Float(-0.3f, 0.3f), hitPt, 4f, false);
                    }
                    if (targetPuppet.Model != null)
                    {
                        targetPuppet.Model.m_injuryColorFactor = 1f;
                    }
                }

                // Prevent local impulse/injury on the Host puppet itself.
                if (attackment != null)
                {
                    attackment.AttackPower = 0f;
                    attackment.ImpulseFactor = 0f;
                    attackment.AllowImpulseAndStunWhenDamageIsZero = false;
                }
                return;
            }

            // Case 2: Client projectile hits the Host's local player.
            ComponentPlayer localHost = GetLocalPlayerForEvents();
            if (localHost?.Entity != null && ReferenceEquals(targetEntity, localHost.Entity))
            {
                bool fromRemotePlayer = ownerId != 0 && !isFromDispenser;
                if (fromRemotePlayer && !IsPvpEnabled)
                {
                    ignoreBody = true;
                    if (attackment != null)
                    {
                        attackment.AttackPower = 0f;
                        attackment.ImpulseFactor = 0f;
                        attackment.AllowImpulseAndStunWhenDamageIsZero = false;
                    }
                }
            }
        }

        /// <summary>
        /// ModLoader.ProcessAttackment hook:
        /// - Keeps RemotePlayerPuppets immune to local knockback jitter.
        /// - On Host, converts Host's melee hits against a RemotePlayerPuppet into DamageApply (2).
        /// </summary>
        internal void OnCombatProcessAttackment(Attackment attackment)
        {
            if (!IsRoomActive || attackment?.Target == null) return;
            if (!TryFindPuppetByEntity(attackment.Target, out RemotePlayerPuppet targetPuppet)) return;

            // Puppets are network-driven: never apply local impulse/stun.
            float originalImpulseFactor = attackment.ImpulseFactor;
            attackment.ImpulseFactor = 0f;
            attackment.AllowImpulseAndStunWhenDamageIsZero = false;

            if (!IsHost)
            {
                attackment.AttackPower = 0f;
                return;
            }

            if (attackment is MeleeAttackment)
            {
                if (targetPuppet.IsDead || attackment.AttackPower <= 0f)
                {
                    attackment.AttackPower = 0f;
                    return;
                }

                ComponentPlayer localHost = GetLocalPlayerForEvents();
                bool isHostPlayerAttacker = localHost?.Entity != null && ReferenceEquals(attackment.Attacker, localHost.Entity);
                bool isRemotePlayerAttacker = attackment.Attacker != null && RemotePlayerPuppet.IsPuppet(attackment.Attacker);

                if (isHostPlayerAttacker)
                {
                    if (!IsPvpEnabled)
                    {
                        attackment.AttackPower = 0f;
                        return;
                    }

                    float resilience = targetPuppet.Health != null && targetPuppet.Health.AttackResilience > 0f
                        ? targetPuppet.Health.AttackResilience
                        : 20f;
                    float injuryAmount = attackment.AttackPower / resilience;
                    Vector3 hitDir = attackment.HitDirection.LengthSquared() > 1e-4f
                        ? Vector3.Normalize(attackment.HitDirection)
                        : Vector3.UnitZ;
                    Vector3 impulse = MathF.Max(originalImpulseFactor, 5.5f) * Vector3.Normalize(hitDir + new Vector3(0f, 0.2f, 0f));

                    EmitCombatEvent(new CombatEventFFI
                    {
                        Action = (byte)CombatAction.DamageApply,
                        AttackerId = 0,
                        TargetId = targetPuppet.PlayerId,
                        Flags = NativeBridge.PackCombatFlags(IsPvpEnabled, false, false, DamageCause.Melee),
                        Amount = injuryAmount,
                        ItemValue = localHost.ComponentMiner?.ActiveBlockValue ?? 0,
                        X = attackment.HitPoint.X,
                        Y = attackment.HitPoint.Y,
                        Z = attackment.HitPoint.Z,
                        IX = impulse.X,
                        IY = impulse.Y,
                        IZ = impulse.Z
                    });

                    // Authentic feedback on Host screen (sound + red flash on puppet).
                    if (m_subsystemAudio != null && IsSoundAudible3D(attackment.HitPoint, 4f, 2f))
                    {
                        m_subsystemAudio.PlayRandomSound("Audio/Impacts/Body", 1f, m_combatRandom.Float(-0.3f, 0.3f), attackment.HitPoint, 4f, false);
                    }
                    if (targetPuppet.Model != null)
                    {
                        targetPuppet.Model.m_injuryColorFactor = 1f;
                    }
                }
                else if (attackment.Attacker != null && !isRemotePlayerAttacker)
                {
                    // Phase 13: Wild Host predator (wolf, bear, boar, hyena, shark, etc.) attacking
                    // a Client's RemotePlayerPuppet — ALWAYS forwarded via 0x12 DamageApply
                    // (attacker_id = 255), even when PvP == OFF.
                    float resilience = targetPuppet.Health != null && targetPuppet.Health.AttackResilience > 0f
                        ? targetPuppet.Health.AttackResilience
                        : 20f;
                    float injuryAmount = Math.Clamp(attackment.AttackPower / resilience, 0.01f, 5f);
                    Vector3 hitDir = attackment.HitDirection.LengthSquared() > 1e-4f
                        ? Vector3.Normalize(attackment.HitDirection)
                        : Vector3.UnitZ;
                    Vector3 impulse = MathF.Max(originalImpulseFactor, 4.5f) * Vector3.Normalize(hitDir + new Vector3(0f, 0.25f, 0f));
                    float impLen = impulse.Length();
                    if (impLen > MaxDamageImpulseMagnitude)
                    {
                        impulse = Vector3.Normalize(impulse) * MaxDamageImpulseMagnitude;
                    }

                    EmitCombatEvent(new CombatEventFFI
                    {
                        Action = (byte)CombatAction.DamageApply,
                        AttackerId = 255,
                        TargetId = targetPuppet.PlayerId,
                        Flags = NativeBridge.PackCombatFlags(IsPvpEnabled, false, false, DamageCause.Melee),
                        Amount = injuryAmount,
                        ItemValue = 0,
                        X = attackment.HitPoint.X,
                        Y = attackment.HitPoint.Y,
                        Z = attackment.HitPoint.Z,
                        IX = impulse.X,
                        IY = impulse.Y,
                        IZ = impulse.Z
                    });

                    if (m_subsystemAudio != null && IsSoundAudible3D(attackment.HitPoint, 4f, 2f))
                    {
                        m_subsystemAudio.PlayRandomSound("Audio/Impacts/Body", 1f, m_combatRandom.Float(-0.3f, 0.3f), attackment.HitPoint, 4f, false);
                    }
                    if (targetPuppet.Model != null)
                    {
                        targetPuppet.Model.m_injuryColorFactor = 1f;
                    }

                    NotifyHostCreatureAttackedPuppet(attackment.Attacker);
                }

                attackment.AttackPower = 0f;
            }
        }

        /// <summary>
        /// ModLoader.OnComponentBodyExploded hook (fired from ComponentBody.UnderExplosion after
        /// SubsystemExplosions.CalculateImpulseAndDamage computes exact occluded blast damage &amp; impulse):
        /// - On Client: zeroes local explosion injury/impulse (Host sends DamageApply).
        /// - On Host: captures explosion damage, radial impulse, and fire ignition for every
        ///   affected RemotePlayerPuppet and emits DamageApply (cause = Explosion, ignores PvP).
        /// </summary>
        internal void OnCombatBodyExploded(
            ComponentBody componentBody,
            ref Injury explosionInjury,
            ref Vector3 impulse,
            ref bool setOnFire)
        {
            if (!IsRoomActive || componentBody == null) return;

            if (!IsHost)
            {
                if (explosionInjury != null) explosionInjury.Amount = 0f;
                impulse = Vector3.Zero;
                setOnFire = false;
                return;
            }

            if (!TryFindPuppetByEntity(componentBody.Entity, out RemotePlayerPuppet targetPuppet)) return;

            float dmg = explosionInjury != null ? explosionInjury.Amount : 0f;
            Vector3 blastImpulse = impulse;
            bool ignite = setOnFire && dmg > 0.1f && m_combatRandom.Float(0f, 1f) < MathUtils.Min(dmg - 0.1f, 0.5f);

            // Prevent local knockback/fire on the Host's puppet entity.
            if (explosionInjury != null) explosionInjury.Amount = 0f;
            impulse = Vector3.Zero;
            setOnFire = false;

            if (targetPuppet.IsDead) return;
            if (!float.IsFinite(dmg) || !IsFiniteVector3(blastImpulse)) return;
            if (dmg <= 0.005f && blastImpulse.LengthSquared() <= 0.01f) return;

            float impLen = blastImpulse.Length();
            if (impLen > MaxDamageImpulseMagnitude)
            {
                blastImpulse = Vector3.Normalize(blastImpulse) * MaxDamageImpulseMagnitude;
            }

            Vector3 pos = componentBody.Position;
            EmitCombatEvent(new CombatEventFFI
            {
                Action = (byte)CombatAction.DamageApply,
                AttackerId = 255,
                TargetId = targetPuppet.PlayerId,
                Flags = NativeBridge.PackCombatFlags(IsPvpEnabled, false, ignite, DamageCause.Explosion),
                Amount = Math.Clamp(dmg, 0f, 5f),
                ItemValue = 0,
                X = pos.X,
                Y = pos.Y,
                Z = pos.Z,
                IX = blastImpulse.X,
                IY = blastImpulse.Y,
                IZ = blastImpulse.Z
            });
        }

        /// <summary>
        /// ModLoader.DeadBeforeDrops hook: prevents RemotePlayerPuppets and Client 0x0C creature
        /// puppets from ever dropping phantom items.
        /// </summary>
        internal void OnCombatDeadBeforeDrops(ComponentHealth componentHealth, ref bool dropAllItems)
        {
            if (componentHealth != null
                && (RemotePlayerPuppet.IsPuppet(componentHealth.Entity)
                    || IsClientCreaturePuppet(componentHealth.Entity)))
            {
                dropAllItems = false;
                return;
            }

            if (IsRoomActive && !IsHost && componentHealth?.Entity != null)
            {
                ComponentPlayer lp = GetLocalPlayerForEvents();
                if (lp?.Entity != null && ReferenceEquals(componentHealth.Entity, lp.Entity))
                {
                    NotifyClientLocalPlayerDiedForPersistence(lp);
                }
            }
        }

        /// <summary>
        /// ModLoader.OnPlayerSpawned hook: immediately announces respawn via RespawnNotice (4)
        /// and re-parks the freshly created Client player's ComponentPickableGathererPlayer.
        /// </summary>
        internal void OnCombatPlayerSpawned(PlayerData.SpawnMode spawnMode, ComponentPlayer componentPlayer, Vector3 position)
        {
            if (!IsRoomActive || componentPlayer == null) return;

            // Re-park gatherer immediately whenever a Client respawns with a brand new player Entity.
            EnsureClientGathererControl();

            ComponentPlayer localPlayer = GetLocalPlayerForEvents();
            if (localPlayer != null && !ReferenceEquals(componentPlayer, localPlayer)) return;

            if (spawnMode == PlayerData.SpawnMode.Respawn || m_lastSentIsDead)
            {
                EmitLocalRespawnAndVitals(componentPlayer, position);
                OnLocalClientRespawned(componentPlayer);
            }
        }

        // =========================================================================================
        // PER-FRAME COMBAT & VITAL TICK
        // =========================================================================================

        private void TickAuthoritativeCombat(float dt)
        {
            if (!IsRoomActive) return;

            DrainIncomingCombatEvents();
            TickLocalVitalSync();
            TickRemotePuppetVitals();
        }

        private void DrainIncomingCombatEvents()
        {
            int rounds = 0;
            int polled;
            do
            {
                polled = NativeBridge.PollCombatEvent(m_combatEventsBuffer);
                for (int i = 0; i < polled; i++)
                {
                    ref readonly CombatEventFFI ev = ref m_combatEventsBuffer[i];
                    m_combat12Rx++;
                    try
                    {
                        switch ((CombatAction)ev.Action)
                        {
                            case CombatAction.AttackRequest:
                                if (IsHost) HandleHostAttackRequest(in ev);
                                break;
                            case CombatAction.DamageApply:
                                if (!IsHost) ApplyClientDamage(in ev);
                                break;
                            case CombatAction.VitalSync:
                                ApplyRemoteVitalSync(in ev);
                                break;
                            case CombatAction.RespawnNotice:
                                ApplyRemoteRespawnNotice(in ev);
                                break;
                            case CombatAction.PvpConfig:
                                if (!IsHost) ApplyClientPvpConfig(in ev);
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[SC2-NetCore] Combat 0x12 event (action={ev.Action}, attacker={ev.AttackerId}, target={ev.TargetId}) failed: {ex.Message}");
                    }
                }
                rounds++;
            }
            while (polled == m_combatEventsBuffer.Length && rounds < CombatPollMaxRounds);
        }

        private void HandleHostAttackRequest(in CombatEventFFI ev)
        {
            if (!IsHost || !s_isGameplayActive || !IsPvpEnabled) return;
            if (ev.AttackerId == 0 || ev.AttackerId > 7) return;
            if (ev.TargetId > 7 || ev.TargetId == ev.AttackerId) return;
            if (!float.IsFinite(ev.Amount) || ev.Amount <= 0f) return;

            double now = Time.RealTime;
            if (m_hostMeleeLastAttackTime.TryGetValue(ev.AttackerId, out double lastTime)
                && (now - lastTime) < HostMeleeMinIntervalSeconds)
            {
                return;
            }

            if (!m_puppets.TryGetValue(ev.AttackerId, out RemotePlayerPuppet attackerPuppet)
                || attackerPuppet?.Body == null
                || attackerPuppet.IsDead)
            {
                return;
            }

            // Compute authoritative upper bound for melee power from weapon block value.
            float weaponPower = 1f;
            if (ev.ItemValue != 0)
            {
                int contents = Terrain.ExtractContents(ev.ItemValue);
                if (contents > 0 && contents < BlocksManager.Blocks.Length)
                {
                    weaponPower = MathF.Max(1f, BlocksManager.Blocks[contents].GetMeleePower(ev.ItemValue));
                }
            }
            float maxPower = Math.Clamp(weaponPower * 4.0f, 6.0f, 60.0f);
            float clampedPower = Math.Clamp(ev.Amount, 0.1f, maxPower);

            Vector3 attackerPos = attackerPuppet.Body.Position;
            Vector3 reqHitPoint = new(ev.X, ev.Y, ev.Z);
            Vector3 reqDir = new(ev.IX, ev.IY, ev.IZ);

            if (ev.TargetId == 0)
            {
                // Client attacking Host
                ComponentPlayer hostPlayer = GetLocalPlayerForEvents();
                if (hostPlayer?.ComponentBody == null || hostPlayer.ComponentHealth == null) return;
                if (hostPlayer.ComponentHealth.Health <= 0f) return;

                Vector3 targetPos = hostPlayer.ComponentBody.Position;
                if (Vector3.DistanceSquared(attackerPos, targetPos) > HostMeleeMaxDistance * HostMeleeMaxDistance)
                {
                    return;
                }

                m_hostMeleeLastAttackTime[ev.AttackerId] = now;

                Vector3 hitPoint = IsFiniteVector3(reqHitPoint) ? reqHitPoint : targetPos + new Vector3(0f, 1.0f, 0f);
                Vector3 hitDir = IsFiniteVector3(reqDir) && reqDir.LengthSquared() > 1e-4f
                    ? Vector3.Normalize(reqDir)
                    : Vector3.Normalize(targetPos - attackerPos + new Vector3(0f, 0.01f, 0f));

                ComponentMiner.AttackBody(new MeleeAttackment(
                    hostPlayer.ComponentBody,
                    attackerPuppet.Entity,
                    hitPoint,
                    hitDir,
                    clampedPower));
            }
            else
            {
                // Client attacking another Client
                if (!m_puppets.TryGetValue(ev.TargetId, out RemotePlayerPuppet victimPuppet)
                    || victimPuppet?.Body == null
                    || victimPuppet.IsDead)
                {
                    return;
                }

                Vector3 targetPos = victimPuppet.Body.Position;
                if (Vector3.DistanceSquared(attackerPos, targetPos) > HostMeleeMaxDistance * HostMeleeMaxDistance)
                {
                    return;
                }

                m_hostMeleeLastAttackTime[ev.AttackerId] = now;

                Vector3 hitPoint = IsFiniteVector3(reqHitPoint) ? reqHitPoint : targetPos + new Vector3(0f, 1.0f, 0f);
                Vector3 hitDir = IsFiniteVector3(reqDir) && reqDir.LengthSquared() > 1e-4f
                    ? Vector3.Normalize(reqDir)
                    : Vector3.Normalize(targetPos - attackerPos + new Vector3(0f, 0.01f, 0f));

                float resilience = victimPuppet.Health != null && victimPuppet.Health.AttackResilience > 0f
                    ? victimPuppet.Health.AttackResilience
                    : 20f;
                float injuryAmount = clampedPower / resilience;
                Vector3 impulse = 5.5f * Vector3.Normalize(hitDir + new Vector3(0f, 0.2f, 0f));

                EmitCombatEvent(new CombatEventFFI
                {
                    Action = (byte)CombatAction.DamageApply,
                    AttackerId = ev.AttackerId,
                    TargetId = ev.TargetId,
                    Flags = NativeBridge.PackCombatFlags(IsPvpEnabled, false, false, DamageCause.Melee),
                    Amount = injuryAmount,
                    ItemValue = ev.ItemValue,
                    X = hitPoint.X,
                    Y = hitPoint.Y,
                    Z = hitPoint.Z,
                    IX = impulse.X,
                    IY = impulse.Y,
                    IZ = impulse.Z
                });

                if (victimPuppet.Model != null)
                {
                    victimPuppet.Model.m_injuryColorFactor = 1f;
                }
            }
        }

        private void ApplyClientDamage(in CombatEventFFI ev)
        {
            if (IsHost || !s_isGameplayActive) return;
            if (ev.TargetId != LocalPlayerId) return;

            ComponentPlayer localPlayer = GetLocalPlayerForEvents();
            if (localPlayer?.ComponentHealth == null) return;
            if (localPlayer.ComponentHealth.Health <= 0f) return;
            if (localPlayer.ComponentHealth.IsInvulnerable) return;
            if (m_subsystemGameInfo?.WorldSettings?.GameMode == GameMode.Creative) return;

            DamageCause cause = NativeBridge.ExtractDamageCause(ev.Flags);
            string causeText = FormatDamageCauseText(cause, ev.AttackerId);

            if (float.IsFinite(ev.Amount) && ev.Amount > 0f)
            {
                float dmg = Math.Clamp(ev.Amount, 0f, 5f);
                localPlayer.ComponentHealth.Injure(dmg, null, false, causeText);

                if ((cause == DamageCause.Melee || cause == DamageCause.Projectile)
                    && m_subsystemAudio != null
                    && localPlayer.ComponentBody != null)
                {
                    m_subsystemAudio.PlayRandomSound("Audio/Impacts/Body", 1f, m_combatRandom.Float(-0.3f, 0.3f), localPlayer.ComponentBody.Position, 4f, false);
                }
            }

            Vector3 impulse = new(ev.IX, ev.IY, ev.IZ);
            if (localPlayer.ComponentBody != null && IsFiniteVector3(impulse) && impulse.LengthSquared() > 1e-4f)
            {
                float len = impulse.Length();
                if (len > MaxDamageImpulseMagnitude)
                {
                    impulse = Vector3.Normalize(impulse) * MaxDamageImpulseMagnitude;
                }
                localPlayer.ComponentBody.ApplyImpulse(impulse);
            }

            ComponentOnFire localOnFire = GetPlayerOnFire(localPlayer);
            if ((ev.Flags & (byte)CombatFlags.IsOnFire) != 0 && localOnFire != null)
            {
                localOnFire.SetOnFire(null, m_combatRandom.Float(6f, 8f));
            }
        }

        private static string FormatDamageCauseText(DamageCause cause, byte attackerId)
        {
            string attackerLabel = attackerId <= 7
                ? GetPlayerDisplayNameStatic(attackerId)
                : "el entorno";
            return cause switch
            {
                DamageCause.Melee => $"Derrotado en combate por {attackerLabel}",
                DamageCause.Projectile => attackerId <= 7
                    ? $"Alcanzado por un proyectil de {attackerLabel}"
                    : "Alcanzado por un proyectil",
                DamageCause.Explosion => "Alcanzado por una explosion",
                DamageCause.Fire => "Quemado vivo",
                DamageCause.Fall => "Caida mortal",
                _ => $"Herido por {attackerLabel}"
            };
        }

        private void ApplyClientPvpConfig(in CombatEventFFI ev)
        {
            bool enabled = (ev.Flags & (byte)CombatFlags.PvpEnabled) != 0;
            bool changed = IsPvpEnabled != enabled;
            IsPvpEnabled = enabled;

            if (changed)
            {
                ComponentPlayer lp = GetLocalPlayerForEvents();
                lp?.ComponentGui?.DisplaySmallMessage($"[SC2] PvP de la sala: {(enabled ? "ON" : "OFF")}", enabled ? Color.Orange : Color.LightGreen, false, false);
                Log.Information($"[SC2-NetCore] Received Host PvP config: {(enabled ? "ON" : "OFF")}");
            }

            if ((ev.Flags & (byte)CombatFlags.HasGameMode) != 0
                && ev.ItemValue >= (int)GameMode.Creative
                && ev.ItemValue <= (int)GameMode.Adventure)
            {
                ApplyLiveGameMode((GameMode)ev.ItemValue, broadcastToPeers: false, sourceLabel: "Host-0x12");
            }
        }

        private void EmitLocalRespawnAndVitals(ComponentPlayer lp, Vector3 pos)
        {
            if (!IsRoomActive || lp == null) return;

            m_lastSentIsDead = false;
            m_lastSentHealth = Math.Clamp(lp.ComponentHealth?.Health ?? 1f, 0f, 1f);
            m_lastSentIsOnFire = GetPlayerOnFire(lp)?.IsOnFire ?? false;
            m_lastTrackedLocalEntity = lp.Entity;
            m_hasSentInitialVital = true;

            EmitCombatEvent(new CombatEventFFI
            {
                Action = (byte)CombatAction.RespawnNotice,
                AttackerId = 0,
                TargetId = LocalPlayerId,
                Flags = NativeBridge.PackCombatFlags(IsPvpEnabled, false, false, DamageCause.Unknown),
                Amount = m_lastSentHealth,
                ItemValue = 0,
                X = pos.X,
                Y = pos.Y,
                Z = pos.Z,
                IX = 0f,
                IY = 0f,
                IZ = 0f
            });

            EmitCombatEvent(new CombatEventFFI
            {
                Action = (byte)CombatAction.VitalSync,
                AttackerId = 0,
                TargetId = LocalPlayerId,
                Flags = NativeBridge.PackCombatFlags(IsPvpEnabled, false, m_lastSentIsOnFire, DamageCause.Unknown),
                Amount = m_lastSentHealth,
                ItemValue = 0,
                X = pos.X,
                Y = pos.Y,
                Z = pos.Z,
                IX = 0f,
                IY = 0f,
                IZ = 0f
            });
        }

        private void TickLocalVitalSync()
        {
            if (!s_isGameplayActive) return;

            ComponentPlayer lp = GetLocalPlayerForEvents();
            if (lp == null)
            {
                // Player entity is currently despawned while waiting to respawn.
                if (m_hasSentInitialVital && !m_lastSentIsDead)
                {
                    m_lastSentIsDead = true;
                    m_lastSentHealth = 0f;
                    m_lastSentIsOnFire = false;
                    EmitCombatEvent(new CombatEventFFI
                    {
                        Action = (byte)CombatAction.VitalSync,
                        AttackerId = 0,
                        TargetId = LocalPlayerId,
                        Flags = NativeBridge.PackCombatFlags(IsPvpEnabled, true, false, DamageCause.Unknown),
                        Amount = 0f,
                        ItemValue = 0,
                        X = 0f,
                        Y = 0f,
                        Z = 0f,
                        IX = 0f,
                        IY = 0f,
                        IZ = 0f
                    });
                }
                return;
            }

            float hp = Math.Clamp(lp.ComponentHealth?.Health ?? 1f, 0f, 1f);
            bool isDead = hp <= 0f;
            bool isOnFire = !isDead && (GetPlayerOnFire(lp)?.IsOnFire ?? false);
            Vector3 pos = lp.ComponentBody != null ? lp.ComponentBody.Position : Vector3.Zero;

            bool entitySwappedAfterDeath = m_lastTrackedLocalEntity != null
                && !ReferenceEquals(lp.Entity, m_lastTrackedLocalEntity)
                && !isDead;

            if ((m_lastSentIsDead && !isDead) || entitySwappedAfterDeath)
            {
                EmitLocalRespawnAndVitals(lp, pos);
                return;
            }

            bool changed = !m_hasSentInitialVital
                || MathF.Abs(hp - m_lastSentHealth) >= 0.02f
                || isDead != m_lastSentIsDead
                || isOnFire != m_lastSentIsOnFire;

            if (changed)
            {
                bool justDied = isDead && !m_lastSentIsDead;
                m_hasSentInitialVital = true;
                m_lastSentHealth = hp;
                m_lastSentIsDead = isDead;
                m_lastSentIsOnFire = isOnFire;
                m_lastTrackedLocalEntity = lp.Entity;

                if (justDied && IsHost)
                {
                    BroadcastSystemChat($"{LocalNickname} ha muerto.", Color.Red);
                }

                EmitCombatEvent(new CombatEventFFI
                {
                    Action = (byte)CombatAction.VitalSync,
                    AttackerId = 0,
                    TargetId = LocalPlayerId,
                    Flags = NativeBridge.PackCombatFlags(IsPvpEnabled, isDead, isOnFire, DamageCause.Unknown),
                    Amount = hp,
                    ItemValue = 0,
                    X = pos.X,
                    Y = pos.Y,
                    Z = pos.Z,
                    IX = 0f,
                    IY = 0f,
                    IZ = 0f
                });
            }
        }

        private void ApplyRemoteVitalSync(in CombatEventFFI ev)
        {
            if (ev.TargetId == LocalPlayerId) return;
            if (!m_puppets.TryGetValue(ev.TargetId, out RemotePlayerPuppet puppet) || puppet == null) return;

            float newHealth = float.IsFinite(ev.Amount) ? Math.Clamp(ev.Amount, 0f, 1f) : 1f;
            bool isDead = (ev.Flags & (byte)CombatFlags.IsDead) != 0 || newHealth <= 0f;
            bool isOnFire = !isDead && (ev.Flags & (byte)CombatFlags.IsOnFire) != 0;

            float prevHealth = puppet.RemoteHealth;
            bool wasDead = puppet.IsDead;

            puppet.RemoteHealth = newHealth;
            puppet.IsDead = isDead;
            puppet.RemoteIsOnFire = isOnFire;

            if (isDead && !wasDead)
            {
                if (puppet.Health != null)
                {
                    puppet.Health.CorpseDuration = 0f;
                    puppet.Health.Health = 0f;
                    puppet.Health.m_lastHealth = 0f;
                    puppet.Health.DeathTime = m_subsystemGameInfo != null ? m_subsystemGameInfo.TotalElapsedGameTime : 0.0;
                }
                if (puppet.Model != null)
                {
                    puppet.Model.DeathPhase = 1f;
                }
                if (puppet.OnFire != null)
            {
                puppet.OnFire.m_nextCheckTime = double.MaxValue;
                puppet.OnFire.Extinguish();
                puppet.OnFire.m_fireDuration = 0f;
                puppet.OnFire.m_fireTouchCount = 0;
                puppet.OnFire.m_soundVolume = 0f;
                if (puppet.OnFire.m_onFireParticleSystem != null)
                {
                    puppet.OnFire.m_onFireParticleSystem.IsStopped = true;
                    puppet.OnFire.m_subsystemParticles?.RemoveParticleSystem(puppet.OnFire.m_onFireParticleSystem, false);
                    puppet.OnFire.m_onFireParticleSystem = null;
                }
            }

                if (m_subsystemParticles != null && m_subsystemTerrain != null && puppet.Body != null)
                {
                    Vector3 center = puppet.Body.Position + new Vector3(0f, puppet.Body.StanceBoxSize.Y * 0.5f, 0f);
                    m_subsystemParticles.AddParticleSystem(new KillParticleSystem(m_subsystemTerrain, center, puppet.Body.StanceBoxSize.X), false);
                }

                ComponentPlayer lp = GetLocalPlayerForEvents();
                string who = GetPlayerDisplayName(ev.TargetId);
                lp?.ComponentGui?.DisplaySmallMessage($"[SC2] {who} ha muerto.", Color.Red, false, false);
                if (IsHost)
                {
                    BroadcastSystemChat($"{who} ha muerto.", Color.Red);
                }
                else
                {
                    AddChatEntry("Sistema", $"{who} ha muerto.", isSystem: true, Color.Red);
                }
                Log.Information($"[SC2-NetCore] Remote player {ev.TargetId} ('{who}') died.");
            }
            else if (!isDead && wasDead)
            {
                RestorePuppetAlive(puppet, newHealth, null);
            }
            else if (!isDead)
            {
                if (newHealth < prevHealth - 0.01f && puppet.Model != null)
                {
                    puppet.Model.m_injuryColorFactor = 1f;
                }
                if (puppet.Health != null)
                {
                    float clamped = Math.Clamp(newHealth, 0.01f, 1f);
                    puppet.Health.Health = clamped;
                    puppet.Health.m_lastHealth = clamped;
                }
            }

            if (puppet.OnFire != null)
            {
                puppet.OnFire.m_nextCheckTime = double.MaxValue;
                if (puppet.RemoteIsOnFire)
                {
                    puppet.OnFire.SetOnFire(null, 3.0f);
                }
                else if (puppet.OnFire.IsOnFire || puppet.OnFire.m_onFireParticleSystem != null)
                {
                    ForceExtinguishOnFire(puppet.OnFire);
                }
            }
        }

        private void ApplyRemoteRespawnNotice(in CombatEventFFI ev)
        {
            if (ev.TargetId == LocalPlayerId) return;
            if (!m_puppets.TryGetValue(ev.TargetId, out RemotePlayerPuppet puppet) || puppet == null) return;

            Vector3 respawnPos = new(ev.X, ev.Y, ev.Z);
            Vector3? snapPos = IsFiniteVector3(respawnPos) ? respawnPos : null;
            RestorePuppetAlive(puppet, 1f, snapPos);

            ComponentPlayer lp = GetLocalPlayerForEvents();
            string who = GetPlayerDisplayName(ev.TargetId);
            lp?.ComponentGui?.DisplaySmallMessage($"[SC2] {who} ha reaparecido.", Color.LightGreen, false, false);
            Log.Information($"[SC2-NetCore] Remote player {ev.TargetId} ('{who}') respawned at {respawnPos}.");
        }

        private static void RestorePuppetAlive(RemotePlayerPuppet puppet, float health, Vector3? snapPos)
        {
            puppet.IsDead = false;
            puppet.RemoteHealth = Math.Clamp(health, 0.01f, 1f);
            puppet.RemoteIsOnFire = false;

            if (puppet.Health != null)
            {
                puppet.Health.Health = puppet.RemoteHealth;
                puppet.Health.m_lastHealth = puppet.RemoteHealth;
                puppet.Health.DeathTime = null;
                puppet.Health.IsInvulnerable = true;
                puppet.Health.CorpseDuration = 0f;
            }
            if (puppet.Model != null)
            {
                puppet.Model.DeathPhase = 0f;
                puppet.Model.DisableDrawing = false;
                puppet.Model.m_injuryColorFactor = 0f;
            }
            if (puppet.OnFire != null)
            {
                puppet.OnFire.m_nextCheckTime = double.MaxValue;
                puppet.OnFire.Extinguish();
                puppet.OnFire.m_fireDuration = 0f;
                puppet.OnFire.m_fireTouchCount = 0;
                puppet.OnFire.m_soundVolume = 0f;
                if (puppet.OnFire.m_onFireParticleSystem != null)
                {
                    puppet.OnFire.m_onFireParticleSystem.IsStopped = true;
                    puppet.OnFire.m_subsystemParticles?.RemoveParticleSystem(puppet.OnFire.m_onFireParticleSystem, false);
                    puppet.OnFire.m_onFireParticleSystem = null;
                }
            }

            if (snapPos.HasValue && puppet.Body != null)
            {
                puppet.Body.Position = snapPos.Value;
                puppet.Body.Velocity = Vector3.Zero;
            }
        }

        private void TickRemotePuppetVitals()
        {
            foreach (RemotePlayerPuppet puppet in m_puppets.Values)
            {
                if (puppet.OnFire != null)
                {
                    puppet.OnFire.m_nextCheckTime = double.MaxValue;
                    if (puppet.RemoteIsOnFire && !puppet.IsDead)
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

                if (puppet.IsDead && puppet.Model != null && puppet.Model.DeathPhase < 1f)
                {
                    puppet.Model.DeathPhase = 1f;
                }
            }
        }
    }
}
