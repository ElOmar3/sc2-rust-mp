using System;
using System.Collections.Generic;
using System.Reflection;
using Engine;
using GameEntitySystem;

namespace Game
{
    public partial class SubsystemMultiplayerBridge
    {
        // Sky parity (Phase 10.3).
        // IL-verified SC 2.4 formula in SubsystemTimeOfDay:
        //   CalculateDay(t) = (t + (TimeOfDayOffset + DayStart) * DayDuration) / DayDuration
        //                   = t / DayDuration + TimeOfDayOffset + DayStart
        //   TimeOfDay       = Day - Math.Floor(Day) in [0.0, 1.0)
        // SubsystemSky.Update derives MoonPhase from Day and SkyLightIntensity/SkyLightValue from
        // TimeOfDay, while SubsystemSeasons tilts the celestial arc from WorldSettings.TimeOfYear.
        // We hold a single atomic Host sky target (m_targetHostElapsed, m_targetHostTodOffset,
        // m_targetHostTimeOfYear), advance m_targetHostElapsed by dt between 0x09 packets so the
        // target never pulls the Client backward, and align using shortest circular arc in [-0.5, +0.5]
        // with direct atomic snap whenever |deltaTOD| > 0.10 or |deltaDay| > 0.5.
        private bool m_hasSyncedSkyTarget;
        private double m_targetHostElapsed;
        private double m_targetHostTodOffset;
        private float m_targetHostTimeOfYear;
        private bool m_forceInitialSkySnap = true;
        private float m_lastObservedHostTod = -1f;
        private float m_lastObservedClientTod = -1f;
        private float m_todDiagLogCooldown;
        private const double TodSnapThreshold = 0.10;
        private const double TodDiagLogThreshold = 0.015;
        private const double TodSmoothRatio = 0.15;
        private const double TodMaxStepPerFrame = 0.0025;
        private const double TodDeadband = 0.0002;

        // SubsystemWeather rolls its own fog and precipitation windows off its own RNG, so a Client
        // that only has its outputs overwritten keeps fighting the engine. Freezing pushes the local
        // windows past the horizon and makes the ramps so long that dt/rampTime rounds to nothing,
        // leaving the Host's handshake as the only writer of the three renderer inputs.
        // In addition, SubsystemWeather.Load subscribes <Load>b__85_0 to TerrainUpdater.ChunkInitialized
        // (which runs FreezeThawAndDepositSnow(chunk, 1.0f, 1.0f, forceDepositSnow: true) at State 7,
        // overwriting 0x0D-cleared snow craters on reconnect) and <Load>b__85_1 to
        // SubsystemBlocksScanner.ScanningChunkCompleted. Parking both delegates from Load() ensures
        // the Client never re-deposits autonomous snow or ice over Host terrain deltas.
        private bool m_weatherScheduleFrozen;
        private readonly List<Action<TerrainChunk>> m_parkedWeatherChunkInitHandlers = new();
        private readonly List<Action<TerrainChunk>> m_parkedWeatherScanHandlers = new();
        private static readonly FieldInfo s_chunkInitializedField = typeof(TerrainUpdater).GetField(
            "ChunkInitialized",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo s_fixedTimeStepField = typeof(SubsystemTime).GetField(
            "<FixedTimeStep>k__BackingField",
            BindingFlags.Instance | BindingFlags.NonPublic);

        private static void ClearSubsystemTimeFixedStep(SubsystemTime subsystemTime)
        {
            if (subsystemTime == null || s_fixedTimeStepField == null) return;
            try
            {
                s_fixedTimeStepField.SetValue(subsystemTime, null);
            }
            catch { }
        }
        private const double WeatherFreezeHorizonSeconds = 1e9;
        private const float WeatherFreezeRampSeconds = 1e6f;

        // Wildlife is not replicated, so the Client's locally spawned animals are ghosts the Host
        // never sees. One sweep per second is cheap next to a per-frame entity walk.
        private readonly List<Entity> m_faunaPurgeScratch = new();
        private float m_faunaPurgeTimer = 0f;
        private const float FaunaPurgeIntervalSeconds = 1.0f;

        // SubsystemCreatureSpawn.Load owns SubsystemSpawn.SpawningChunk and SubsystemSpawn.SpawnChunks
        // skips a chunk when it is null, so parking the delegate there stops new wildlife without
        // tripping the engine. It is put back the moment the endpoint stops being a client (or Host
        // finishes sleeping + post-wakeup grace window).
        private Action<SpawnChunk> m_originalSpawningChunk;
        private bool m_faunaSpawnDisabled;

        // Phase 15.4: Multiplayer sleep control (Client rested wake-up without local time-accel;
        // Host atomic dawn advance with creature-spawn suppression).
        private float m_localSleepRealElapsed;
        private float m_hostSleepSpawnSuppressTimer;
        private const double ClientTimeJumpSnapSeconds = 20.0;

        /// <summary>
        /// Worlds written by builds that persisted puppets still carry those entity nodes in
        /// Project.xml. Puppets are RAM-only, so every survivor is dropped before the first frame.
        /// </summary>
        private void PurgeSavedPuppets()
        {
            List<Entity> residuals = null;
            foreach (Entity entity in Project.Entities)
            {
                if (entity.ValuesDictionary?.DatabaseObject?.Name == RemotePlayerPuppet.TemplateName)
                {
                    residuals ??= new List<Entity>();
                    residuals.Add(entity);
                }
            }
            if (residuals == null) return;

            foreach (Entity entity in residuals) Project.RemoveEntity(entity, true);
            m_puppets.Clear();
            Log.Information($"[SC2-NetCore] Purged {residuals.Count} leftover RemotePlayerPuppet entit{(residuals.Count == 1 ? "y" : "ies")} from the loaded world.");
        }

        /// <summary>
        /// Wildlife is spawned locally per endpoint by SubsystemSpawn; with no entity replication a
        /// Client invents animals the Host never sees. SubsystemSpawn.SpawnChunks invokes
        /// SubsystemCreatureSpawn's SpawningChunk callback only when it is non-null, so parking the
        /// delegate (never clearing m_chunks) suppresses new fauna while leaving the subsystem intact.
        /// </summary>
        private void ApplyFaunaSpawnControl()
        {
            if (m_subsystemSpawn == null) return;

            bool hostSleepSuppressed = IsHost && IsRoomActive && m_hostSleepSpawnSuppressTimer > 0f;
            bool wantDisabled = (!IsHost && IsRoomActive) || hostSleepSuppressed;
            if (hostSleepSuppressed)
            {
                m_subsystemCreatureSpawn?.m_newSpawnChunks?.Clear();
                m_subsystemCreatureSpawn?.m_spawnChunks?.Clear();
            }

            if (wantDisabled == m_faunaSpawnDisabled) return;

            if (wantDisabled)
            {
                m_originalSpawningChunk = m_subsystemSpawn.SpawningChunk;
                m_subsystemSpawn.SpawningChunk = null;
                m_faunaSpawnDisabled = true;
                Log.Information(hostSleepSuppressed
                    ? "[SC2-NetCore] Host sleeping: creature spawning temporarily suppressed until wake-up."
                    : "[SC2-NetCore] Client: spontaneous local wildlife spawning parked (Host owns fauna via Packet 0x0C).");
            }
            else
            {
                m_subsystemSpawn.SpawningChunk = m_originalSpawningChunk;
                m_originalSpawningChunk = null;
                m_faunaSpawnDisabled = false;
                Log.Information("[SC2-NetCore] Wildlife spawning restored.");
            }
        }

        private void TickFaunaPurge(float dt)
        {
            if (!IsRoomActive || IsHost)
            {
                m_faunaPurgeTimer = 0f;
                return;
            }

            m_faunaPurgeTimer += dt;
            if (m_faunaPurgeTimer < FaunaPurgeIntervalSeconds) return;
            m_faunaPurgeTimer = 0f;

            PurgeClientFaunaPass();
        }

        /// <summary>
        /// Deletes spontaneous/saved local wildlife on a Client while protecting local players,
        /// RemotePlayerPuppets, and Host-replicated 0x0C creature puppets.
        /// </summary>
        private void PurgeClientFaunaPass()
        {
            m_faunaPurgeScratch.Clear();
            foreach (Entity entity in Project.Entities)
            {
                if (entity.FindComponent<ComponentPlayer>() != null) continue;
                if (RemotePlayerPuppet.IsPuppet(entity)) continue;
                if (IsClientCreaturePuppet(entity)) continue;
                if (entity.FindComponent<ComponentCreature>() == null) continue;
                m_faunaPurgeScratch.Add(entity);
            }

            RemovePurgedFauna("unreplicated creature");
        }

        private void RemovePurgedFauna(string noun)
        {
            if (m_faunaPurgeScratch.Count == 0) return;

            int purged = m_faunaPurgeScratch.Count;
            try
            {
                foreach (Entity entity in m_faunaPurgeScratch)
                {
                    CleanupEntityParticles(entity);
                    Project.RemoveEntity(entity, true);
                }
            }
            catch (Exception ex)
            {
                // A quest or a rider can still be holding the animal we just deleted. The sweep retries
                // on the next tick, so losing one entity must not take the subsystem down with it.
                Log.Error($"[SC2-NetCore] Fauna purge ({noun}) stopped early:{RemotePlayerPuppet.Describe(ex)}");
                return;
            }

            Log.Information($"[SC2-NetCore] {(IsHost ? "Host" : "Client")}: purged {purged} {noun} entit{(purged == 1 ? "y" : "ies")}.");
        }

        /// <summary>
        /// Overwrites the Client's weather from the Host handshake. The ModLoader calls it from its
        /// SubsystemUpdate hook, which the engine fires after the whole updateable loop, so nothing
        /// downstream can re-derive the fog from the Client's own schedule again this frame.
        /// </summary>
        internal void ApplyClientWeatherOverride()
        {
            if (IsHost || !IsRoomActive || m_subsystemWeather == null || !CachedHandshake.HasValue)
            {
                ReleaseClientWeatherFreeze();
                return;
            }

            FreezeClientWeatherSchedule();

            WorldHandshakeFFI hw = CachedHandshake.Value;
            m_subsystemWeather.FogIntensity = hw.FogIntensity;
            m_subsystemWeather.FogProgress = hw.FogProgress;
            m_subsystemWeather.PrecipitationIntensity = hw.PrecipitationIntensity;
        }

        internal static double NormalizeUnitPhase(double phase)
        {
            if (double.IsNaN(phase) || double.IsInfinity(phase)) return 0.0;
            double wrapped = phase - Math.Floor(phase);
            return (wrapped >= 1.0 || wrapped < 0.0) ? 0.0 : wrapped;
        }

        internal static double ShortestCircularTodDelta(double targetTod, double currentTod)
        {
            double t = NormalizeUnitPhase(targetTod);
            double c = NormalizeUnitPhase(currentTod);
            double delta = NormalizeUnitPhase(t - c);
            if (delta > 0.5) delta -= 1.0;
            return delta;
        }

        internal void ResetClientSkySyncState()
        {
            m_hasSyncedSkyTarget = false;
            m_targetHostElapsed = 0.0;
            m_targetHostTodOffset = 0.0;
            m_targetHostTimeOfYear = 0f;
            m_forceInitialSkySnap = true;
            m_lastObservedHostTod = -1f;
            m_lastObservedClientTod = -1f;
            m_todDiagLogCooldown = 0f;
            m_localSleepRealElapsed = 0f;
            m_hostSleepSpawnSuppressTimer = 0f;
        }

        /// <summary>
        /// ModLoader.ChangeGameTimeDelta hook: prevents vanilla sleep acceleration from multiplying
        /// GameTimeDelta or running dozens of SubsystemUpdate iterations per frame while in a
        /// multiplayer room (both Host and Client), eliminating creature spawn bursts and erratic days.
        /// </summary>
        internal void OnChangeGameTimeDelta(SubsystemTime subsystemTime, ref float dt)
        {
            if (!IsRoomActive || subsystemTime == null) return;

            ComponentPlayer lp = GetLocalPlayerForEvents();
            ComponentSleep sleep = lp?.ComponentSleep;
            if (sleep != null && sleep.IsSleeping)
            {
                float maxRealDt = Math.Clamp(Time.FrameDuration, 0.001f, 0.1f);
                if (dt > maxRealDt)
                {
                    dt = maxRealDt;
                }
                ClearSubsystemTimeFixedStep(subsystemTime);
                subsystemTime.m_gameTimeFactor = subsystemTime.BasicGameTimeFactor;
                if (m_subsystemUpdate != null && m_subsystemUpdate.UpdatesPerFrame != 1)
                {
                    m_subsystemUpdate.UpdatesPerFrame = 1;
                }
            }
        }

        /// <summary>
        /// Phase 15.4: Authoritative multiplayer sleep state machine executed once per rendered frame
        /// from ModLoader.SubsystemUpdate (using real wall-clock FrameDuration).
        /// - Client: blocks local SubsystemTime acceleration, smoothly restores VitalStats.Sleep over
        ///   ~3.5-4.5s real time, allows manual wake-up on tap/key after 0.6s, and auto-wakes cleanly.
        /// - Host: blocks 50x sleep fast-forward &amp; suppresses SubsystemCreatureSpawn/SubsystemSpawn
        ///   while sleeping (+2.0s grace), then applies an atomic dawn jump in TotalElapsedGameTime,
        ///   syncs 0x09 immediately, and announces the rest in room chat.
        /// </summary>
        internal void TickMultiplayerSleepControl()
        {
            float realDt = float.IsFinite(Time.FrameDuration) ? Math.Clamp(Time.FrameDuration, 0f, 0.25f) : 0f;

            if (!IsRoomActive)
            {
                m_localSleepRealElapsed = 0f;
                if (m_hostSleepSpawnSuppressTimer > 0f)
                {
                    m_hostSleepSpawnSuppressTimer = 0f;
                    ApplyFaunaSpawnControl();
                }
                return;
            }

            ComponentPlayer lp = GetLocalPlayerForEvents();
            ComponentSleep sleep = lp?.ComponentSleep;
            bool isSleeping = sleep != null && sleep.IsSleeping && lp.ComponentHealth != null && lp.ComponentHealth.Health > 0f;

            if (!isSleeping)
            {
                m_localSleepRealElapsed = 0f;
                if (m_hostSleepSpawnSuppressTimer > 0f)
                {
                    m_hostSleepSpawnSuppressTimer = MathF.Max(0f, m_hostSleepSpawnSuppressTimer - realDt);
                    ApplyFaunaSpawnControl();
                }
                return;
            }

            // Always block vanilla multi-step sleep fast-forward in multiplayer rooms so neither
            // Host nor Client triggers spawn storms or erratic clock acceleration.
            if (m_subsystemTime != null)
            {
                ClearSubsystemTimeFixedStep(m_subsystemTime);
                m_subsystemTime.m_gameTimeFactor = m_subsystemTime.BasicGameTimeFactor;
            }
            if (m_subsystemUpdate != null && m_subsystemUpdate.UpdatesPerFrame != 1)
            {
                m_subsystemUpdate.UpdatesPerFrame = 1;
            }

            m_localSleepRealElapsed += realDt;

            // Allow clean manual wake-up at any time after a 0.6s debounce so input that started
            // sleep doesn't immediately cancel it.
            if (m_localSleepRealElapsed >= 0.6f
                && lp.GameWidget?.Input != null
                && lp.GameWidget.Input.Any
                && !DialogsManager.HasDialogs(lp.GameWidget))
            {
                lp.GameWidget.Input.Clear();
                sleep.WakeUp();
                m_localSleepRealElapsed = 0f;
                lp.ComponentGui?.DisplaySmallMessage("[SC2] Te has levantado.", Color.White, false, false);
                return;
            }

            if (IsHost)
            {
                // Keep creature spawning suppressed throughout Host sleep + 2.0s post-wakeup grace.
                m_hostSleepSpawnSuppressTimer = 2.0f;
                ApplyFaunaSpawnControl();
                if (m_subsystemSpawn != null && m_subsystemTime != null)
                {
                    m_subsystemSpawn.m_nextChunkSpawnTime = Math.Max(m_subsystemSpawn.m_nextChunkSpawnTime, m_subsystemTime.GameTime + 6.0);
                }

                if (lp.ComponentVitalStats != null)
                {
                    lp.ComponentVitalStats.Sleep = MathF.Min(1f, lp.ComponentVitalStats.Sleep + realDt * 0.45f);
                }

                if (lp.ComponentScreenOverlays != null)
                {
                    lp.ComponentScreenOverlays.Message = "Durmiendo hasta el amanecer...";
                    lp.ComponentScreenOverlays.MessageFactor = MathF.Min(1f, m_localSleepRealElapsed * 0.7f);
                }

                // Wait until blackout fade completes (~2.2s real time), then advance atomically to dawn.
                if (sleep.SleepFactor >= 0.96f && m_localSleepRealElapsed >= 2.2f)
                {
                    if (lp.ComponentVitalStats != null)
                    {
                        lp.ComponentVitalStats.Sleep = 1f;
                        lp.ComponentVitalStats.m_lastSleep = 1f;
                    }

                    bool advancedToDawn = false;
                    WorldSettings ws = m_subsystemGameInfo?.WorldSettings;
                    if (m_subsystemGameInfo != null && m_subsystemTimeOfDay != null && (ws == null || ws.TimeOfDayMode == TimeOfDayMode.Changing))
                    {
                        double currentTod = NormalizeUnitPhase(m_subsystemTimeOfDay.TimeOfDay);
                        double dawnTod = NormalizeUnitPhase(m_subsystemTimeOfDay.DayStart + 0.02);
                        double forwardFrac = NormalizeUnitPhase(dawnTod - currentTod);
                        if (forwardFrac > 0.05)
                        {
                            double dayDuration = Math.Max(1.0, (double)m_subsystemTimeOfDay.DayDuration);
                            double advanceSeconds = forwardFrac * dayDuration;
                            m_subsystemGameInfo.TotalElapsedGameTime += advanceSeconds;
                            m_subsystemGameInfo.m_lastTotalElapsedGameTime = m_subsystemGameInfo.TotalElapsedGameTime;
                            m_subsystemTimeOfDay.UpdateStarts();
                            m_subsystemSky?.UpdateMoonPhase();
                            m_subsystemSky?.UpdateLightAndViewParameters();
                            advancedToDawn = true;
                            Log.Information($"[SC2-NetCore] Host sleep atomic dawn jump: +{advanceSeconds:F1}s (TOD {currentTod:F3} -> {NormalizeUnitPhase(m_subsystemTimeOfDay.TimeOfDay):F3}).");
                        }
                    }

                    sleep.WakeUp();
                    m_localSleepRealElapsed = 0f;
                    BroadcastHostWorldInfo(Project);
                    BroadcastSystemChat(
                        advancedToDawn
                            ? $"{LocalNickname} durmio hasta el amanecer."
                            : $"{LocalNickname} descanso.",
                        Color.Cyan);
                }
            }
            else
            {
                // Client: recover sleep vitals smoothly over ~3.5-4.5s real time without touching world time.
                bool isCreative = m_subsystemGameInfo?.WorldSettings?.GameMode == GameMode.Creative;
                if (lp.ComponentVitalStats != null)
                {
                    lp.ComponentVitalStats.Sleep = MathF.Min(1f, lp.ComponentVitalStats.Sleep + realDt * 0.28f);
                }

                if (lp.ComponentScreenOverlays != null)
                {
                    lp.ComponentScreenOverlays.Message = "Descansando... (toca o pulsa para levantarte)";
                    lp.ComponentScreenOverlays.MessageFactor = MathF.Min(1f, m_localSleepRealElapsed * 0.7f);
                }

                bool rested = isCreative
                    ? m_localSleepRealElapsed >= 3.0f
                    : ((lp.ComponentVitalStats == null || lp.ComponentVitalStats.Sleep >= 0.995f) && m_localSleepRealElapsed >= 2.5f)
                        || m_localSleepRealElapsed >= 4.8f;

                if (rested)
                {
                    if (lp.ComponentVitalStats != null)
                    {
                        lp.ComponentVitalStats.Sleep = 1f;
                        lp.ComponentVitalStats.m_lastSleep = 1f;
                    }
                    sleep.WakeUp();
                    m_localSleepRealElapsed = 0f;
                    lp.ComponentGui?.DisplaySmallMessage("[SC2] Has descansado!", Color.LightGreen, false, false);
                }
            }
        }

        internal void AdvanceSyncedHostClock(float dt)
        {
            if (m_todDiagLogCooldown > 0f)
            {
                m_todDiagLogCooldown = Math.Max(0f, m_todDiagLogCooldown - dt);
            }

            if (m_hasSyncedSkyTarget && dt > 0f)
            {
                m_targetHostElapsed += dt;
            }
        }

        internal void OnClientHandshakeReceived(in WorldHandshakeFFI hostInfo)
        {
            CachedHandshake = hostInfo;
            m_targetHostElapsed = hostInfo.GetTotalElapsedGameTime();
            m_targetHostTodOffset = hostInfo.TimeOfDayOffset;
            m_targetHostTimeOfYear = hostInfo.TimeOfYear;
            m_hasSyncedSkyTarget = true;
        }

        /// <summary>
        /// Immediately synchronizes SubsystemSeasons (Season, TimeOfSeason) and Terrain seasonal
        /// temperature/humidity offsets with the Host's live TimeOfYear, downgrading loaded chunks
        /// to InvalidVertices1 whenever seasonal tint offsets change.
        /// </summary>
        internal void SyncClientSeasonSubsystems(float timeOfYear)
        {
            if (!float.IsFinite(timeOfYear)) return;

            WorldSettings ws = m_subsystemGameInfo?.WorldSettings;
            if (ws != null)
            {
                ws.TimeOfYear = timeOfYear;
            }

            if (m_subsystemSeasons != null)
            {
                SubsystemSeasons.TimeOfYearToSeason(timeOfYear, out Season season, out float timeOfSeason);
                m_subsystemSeasons.Season = season;
                m_subsystemSeasons.TimeOfSeason = timeOfSeason;
            }

            TerrainUpdater updater = m_subsystemTerrain?.TerrainUpdater;
            Terrain terrain = m_subsystemTerrain?.Terrain;
            if (updater != null && terrain != null)
            {
                int seasonTemp = (int)MathF.Round(updater.TemperatureCurve.Sample(timeOfYear));
                int seasonHumid = (int)MathF.Round(updater.HumidityCurve.Sample(timeOfYear));
                if (terrain.SeasonTemperature != seasonTemp || terrain.SeasonHumidity != seasonHumid)
                {
                    terrain.SeasonTemperature = seasonTemp;
                    terrain.SeasonHumidity = seasonHumid;
                    updater.DowngradeAllChunksState(TerrainChunkState.InvalidVertices1, false);
                }
            }
        }

        /// <summary>
        /// Aligns the Client's sky inputs atomically with the Host's latest handshake after the
        /// engine's updateable loop finishes. Uses shortest circular arc in [-0.5, +0.5] across
        /// the 0.0/1.0 midnight wrap, snaps atomically whenever |deltaTOD| > 0.10 (sleep, Creative
        /// time switch, initial sync) while keeping SubsystemGameInfo.m_lastTotalElapsedGameTime
        /// aligned to prevent TotalElapsedGameTimeDelta spikes, and refreshes SubsystemSky on the
        /// same frame so SkyLightIntensity/SkyLightValue/MoonPhase never lag behind Draw().
        /// </summary>
        internal void ApplyClientSkyOverride()
        {
            if (IsHost || !IsRoomActive || m_subsystemGameInfo == null || m_subsystemTimeOfDay == null)
            {
                if (m_hasSyncedSkyTarget) ResetClientSkySyncState();
                return;
            }

            if (!m_hasSyncedSkyTarget)
            {
                if (!CachedHandshake.HasValue) return;
                WorldHandshakeFFI initialHw = CachedHandshake.Value;
                OnClientHandshakeReceived(in initialHw);
            }

            SubsystemGameInfo sgi = m_subsystemGameInfo;
            SubsystemTimeOfDay st = m_subsystemTimeOfDay;

            // Keep season tilt, SubsystemSeasons, Terrain seasonal temperature/humidity, and
            // seasonal Dawn/Dusk/Night boundaries aligned first.
            if (sgi.WorldSettings != null)
            {
                bool seasonChanged = MathF.Abs(sgi.WorldSettings.TimeOfYear - m_targetHostTimeOfYear) > 0.0005f;
                SyncClientSeasonSubsystems(m_targetHostTimeOfYear);
                if (seasonChanged)
                {
                    st.UpdateStarts();
                }
            }

            double dayDuration = Math.Max(1.0, (double)st.DayDuration);
            double dayStart = (double)st.DayStart;
            double hostDay = (m_targetHostElapsed + (m_targetHostTodOffset + dayStart) * dayDuration) / dayDuration;
            double todHost = NormalizeUnitPhase(hostDay);

            double clientElapsedBefore = sgi.TotalElapsedGameTime;
            double clientOffsetBefore = st.TimeOfDayOffset;
            double clientDay = st.CalculateDay(clientElapsedBefore);
            double todClientBefore = NormalizeUnitPhase(clientDay);
            double circularDeltaTod = ShortestCircularTodDelta(todHost, todClientBefore);
            double offsetDiffBefore = m_targetHostTodOffset - clientOffsetBefore;

            double elapsedDiff = m_targetHostElapsed - clientElapsedBefore;
            bool bigTimeJump = Math.Abs(elapsedDiff) > ClientTimeJumpSnapSeconds;
            bool needSnap = m_forceInitialSkySnap
                || bigTimeJump
                || Math.Abs(circularDeltaTod) > TodSnapThreshold
                || Math.Abs(hostDay - clientDay) > 0.5
                || Math.Abs(offsetDiffBefore) > 0.01;

            if (needSnap)
            {
                sgi.TotalElapsedGameTime = m_targetHostElapsed;
                sgi.m_lastTotalElapsedGameTime = m_targetHostElapsed;
                st.TimeOfDayOffset = m_targetHostTodOffset;
                st.UpdateStarts();
                m_forceInitialSkySnap = false;

                // If Host skipped ahead (e.g. slept to dawn), immediately wake a sleeping Client.
                if (bigTimeJump && elapsedDiff > ClientTimeJumpSnapSeconds)
                {
                    ComponentPlayer lp = GetLocalPlayerForEvents();
                    if (lp?.ComponentSleep != null && lp.ComponentSleep.IsSleeping)
                    {
                        if (lp.ComponentVitalStats != null)
                        {
                            lp.ComponentVitalStats.Sleep = 1f;
                            lp.ComponentVitalStats.m_lastSleep = 1f;
                        }
                        lp.ComponentSleep.WakeUp();
                        m_localSleepRealElapsed = 0f;
                        lp.ComponentGui?.DisplaySmallMessage("[SC2] Amanecio! Te has despertado.", Color.Cyan, false, false);
                    }
                }
            }
            else
            {
                // Align TimeOfDayOffset atomically with compensating TotalElapsedGameTime adjustment
                // so the effective orbital phase stays continuous (zero competition between the two).
                double offsetDiff = m_targetHostTodOffset - st.TimeOfDayOffset;
                if (Math.Abs(offsetDiff) > 1e-7)
                {
                    sgi.TotalElapsedGameTime = Math.Max(0.0, sgi.TotalElapsedGameTime - offsetDiff * dayDuration);
                    st.TimeOfDayOffset = m_targetHostTodOffset;
                    sgi.m_lastTotalElapsedGameTime = sgi.TotalElapsedGameTime;
                }

                if (Math.Abs(circularDeltaTod) > TodDeadband)
                {
                    double stepTod = Math.Clamp(circularDeltaTod * TodSmoothRatio, -TodMaxStepPerFrame, TodMaxStepPerFrame);
                    sgi.TotalElapsedGameTime = Math.Max(0.0, sgi.TotalElapsedGameTime + stepTod * dayDuration);
                    sgi.m_lastTotalElapsedGameTime = sgi.TotalElapsedGameTime;
                }
            }

            double todClientAfter = NormalizeUnitPhase(st.CalculateDay(sgi.TotalElapsedGameTime));
            m_lastObservedHostTod = (float)todHost;
            m_lastObservedClientTod = (float)todClientAfter;

            // Refresh SubsystemSky cached MoonPhase / SkyLightIntensity / SkyLightValue on THIS frame.
            if (m_subsystemSky != null)
            {
                m_subsystemSky.UpdateMoonPhase();
                m_subsystemSky.UpdateLightAndViewParameters();
            }

            if (Math.Abs(circularDeltaTod) > TodDiagLogThreshold && (needSnap || m_todDiagLogCooldown <= 0f))
            {
                m_todDiagLogCooldown = 0.5f;
                Log.Information($"[SC2-NetCore SkySync] TOD_H={todHost:F4} TOD_C={todClientBefore:F4}->{todClientAfter:F4} delta={circularDeltaTod:+0.0000;-0.0000} mode={(needSnap ? "SNAP" : "SMOOTH")} clock_H={m_targetHostElapsed:F2} clock_C={clientElapsedBefore:F2}->{sgi.TotalElapsedGameTime:F2} off_H={m_targetHostTodOffset:F4} off_C={clientOffsetBefore:F4}->{st.TimeOfDayOffset:F4}");
            }
        }

        /// <summary>
        /// Unsubscribes SubsystemWeather's TerrainUpdater.ChunkInitialized (&lt;Load&gt;b__85_0) and
        /// SubsystemBlocksScanner.ScanningChunkCompleted (&lt;Load&gt;b__85_1) delegates while acting as
        /// a Client so FreezeThawAndDepositSnow never overwrites 0x0D-cleared snow/ice craters on
        /// chunk initialization (State 7) or during background chunk scans.
        /// </summary>
        private void ParkClientWeatherTerrainCallbacks()
        {
            if (m_subsystemWeather == null) return;

            int parkedChunkInit = 0;
            TerrainUpdater updater = m_subsystemTerrain?.TerrainUpdater;
            if (updater != null && s_chunkInitializedField != null)
            {
                try
                {
                    if (s_chunkInitializedField.GetValue(updater) is Action<TerrainChunk> multicast)
                    {
                        foreach (Delegate d in multicast.GetInvocationList())
                        {
                            if (ReferenceEquals(d.Target, m_subsystemWeather) && d is Action<TerrainChunk> handler)
                            {
                                updater.ChunkInitialized -= handler;
                                m_parkedWeatherChunkInitHandlers.Add(handler);
                                parkedChunkInit++;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning($"[SC2-NetCore] Notice parking TerrainUpdater.ChunkInitialized weather callback: {ex.Message}");
                }
            }

            int parkedScan = 0;
            if (m_subsystemBlocksScanner?.ScanningChunkCompleted != null)
            {
                try
                {
                    foreach (Delegate d in m_subsystemBlocksScanner.ScanningChunkCompleted.GetInvocationList())
                    {
                        if (ReferenceEquals(d.Target, m_subsystemWeather) && d is Action<TerrainChunk> handler)
                        {
                            m_subsystemBlocksScanner.ScanningChunkCompleted -= handler;
                            m_parkedWeatherScanHandlers.Add(handler);
                            parkedScan++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning($"[SC2-NetCore] Notice parking SubsystemBlocksScanner.ScanningChunkCompleted weather callback: {ex.Message}");
                }
            }

            if (parkedChunkInit > 0 || parkedScan > 0)
            {
                Log.Information($"[SC2-NetCore] Parked SubsystemWeather client terrain callbacks: ChunkInitialized={parkedChunkInit}, ScanningChunkCompleted={parkedScan}.");
            }
        }

        private void RestoreClientWeatherTerrainCallbacks()
        {
            TerrainUpdater updater = m_subsystemTerrain?.TerrainUpdater;
            if (m_parkedWeatherChunkInitHandlers.Count > 0)
            {
                if (updater != null)
                {
                    for (int i = 0; i < m_parkedWeatherChunkInitHandlers.Count; i++)
                    {
                        updater.ChunkInitialized += m_parkedWeatherChunkInitHandlers[i];
                    }
                }
                m_parkedWeatherChunkInitHandlers.Clear();
            }

            if (m_parkedWeatherScanHandlers.Count > 0)
            {
                if (m_subsystemBlocksScanner != null)
                {
                    for (int i = 0; i < m_parkedWeatherScanHandlers.Count; i++)
                    {
                        m_subsystemBlocksScanner.ScanningChunkCompleted += m_parkedWeatherScanHandlers[i];
                    }
                }
                m_parkedWeatherScanHandlers.Clear();
            }
        }

        /// <summary>
        /// UpdateFog and UpdatePrecipitation only roll a new event once the clock passes
        /// m_fogEndTime/m_precipitationEndTime, and otherwise nudge the intensities by dt over
        /// m_fogRampTime/m_precipitationRampTime. Putting the windows a billion seconds out and the
        /// ramps at 1e6 makes both branches inert: the handshake becomes the only writer. In addition,
        /// parking SubsystemWeather's ChunkInitialized and ScanningChunkCompleted delegates from Load()
        /// guarantees FreezeThawAndDepositSnow never re-deposits snow over 0x0D crater deltas.
        /// </summary>
        private void FreezeClientWeatherSchedule()
        {
            if (m_subsystemWeather == null) return;

            // Always ensure terrain snow-deposit callbacks are parked (idempotent once unsubscribed).
            ParkClientWeatherTerrainCallbacks();

            if (m_weatherScheduleFrozen) return;
            m_weatherScheduleFrozen = true;

            SubsystemWeather weather = m_subsystemWeather;
            double now = weather.m_subsystemGameInfo != null ? weather.m_subsystemGameInfo.TotalElapsedGameTime : 0.0;
            weather.m_fogStartTime = now;
            weather.m_fogEndTime = now + WeatherFreezeHorizonSeconds;
            weather.m_fogRampTime = WeatherFreezeRampSeconds;
            weather.m_precipitationStartTime = now;
            weather.m_precipitationEndTime = now + WeatherFreezeHorizonSeconds;
            weather.m_precipitationRampTime = WeatherFreezeRampSeconds;

            // Lightning rolls are not on the wire, so a Client storm the Host never had is worse than
            // no thunder at all.
            weather.m_lightningIntensity = 0f;
            Log.Information($"[SC2-NetCore] Client weather schedule frozen; Host handshake is the only writer (parked ChunkInitialized={m_parkedWeatherChunkInitHandlers.Count}, ScanningChunkCompleted={m_parkedWeatherScanHandlers.Count}).");
        }

        private void ReleaseClientWeatherFreeze()
        {
            RestoreClientWeatherTerrainCallbacks();

            if (!m_weatherScheduleFrozen || m_subsystemWeather == null)
            {
                m_weatherScheduleFrozen = false;
                return;
            }
            m_weatherScheduleFrozen = false;

            // Zero windows are what the engine leaves behind before its first roll, so the next frame
            // schedules a fresh local event instead of idling in the frozen one forever.
            m_subsystemWeather.m_fogStartTime = 0.0;
            m_subsystemWeather.m_fogEndTime = 0.0;
            m_subsystemWeather.m_precipitationStartTime = 0.0;
            m_subsystemWeather.m_precipitationEndTime = 0.0;
            m_subsystemWeather.m_fogRampTime = 30f;
            m_subsystemWeather.m_precipitationRampTime = 30f;
            Log.Information("[SC2-NetCore] Client weather schedule released back to the engine.");
        }
    }
}
