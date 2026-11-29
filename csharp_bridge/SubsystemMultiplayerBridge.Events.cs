using System;
using Engine;

namespace Game
{
    public partial class SubsystemMultiplayerBridge
    {
        private int m_eventsTx;
        private int m_eventsRx;
        private int m_remoteEventSoundsThisFrame;
        private const int MaxRemoteEventSoundsPerFrame = 4;
        private const int WorldEventPollMaxRounds = 8;

        private const double MeleeHitCooldownSeconds = 0.12;
        private const double ProjectileCooldownSeconds = 0.08;
        private const double ToolPokeCooldownSeconds = 0.15;
        private const double RemoteFireIgniteSoundCooldownSeconds = 0.45;

        private readonly WorldEventFFI[] m_worldEventsBuffer = new WorldEventFFI[32];
        private readonly Game.Random m_eventAudioRandom = new();

        private ComponentVitalStats m_hookedVitalStats;
        private float m_lastObservedPokingPhase;
        private int m_lastObservedActiveSlotCount;
        private int m_lastObservedActiveBlockValue;
        private double m_lastToolUseEmitTime;
        private double m_lastRemoteFireIgniteSoundTime;

        private void ResetEventsState()
        {
            if (m_hookedVitalStats != null)
            {
                m_hookedVitalStats.FoodEaten -= OnLocalFoodEaten;
                m_hookedVitalStats = null;
            }

            m_eventsTx = 0;
            m_eventsRx = 0;
            m_remoteEventSoundsThisFrame = 0;
            m_lastObservedPokingPhase = 0f;
            m_lastObservedActiveSlotCount = 0;
            m_lastObservedActiveBlockValue = 0;
            m_lastToolUseEmitTime = 0.0;
            m_lastRemoteFireIgniteSoundTime = 0.0;
        }

        private ComponentPlayer GetLocalPlayerForEvents()
        {
            return m_subsystemPlayers != null && m_subsystemPlayers.PlayersData.Count > 0
                ? m_subsystemPlayers.PlayersData[0].ComponentPlayer
                : null;
        }

        private void EmitWorldEvent(WorldEventType type, Vector3 pos, int paramI32 = 0, float paramF32 = 0f, byte flags = 0, uint extraU32 = 0)
        {
            if (!IsRoomActive || !s_isGameplayActive) return;

            WorldEventFFI ev = new()
            {
                EventType = (byte)type,
                PlayerId = LocalPlayerId,
                Flags = flags,
                Reserved = 0,
                X = pos.X,
                Y = pos.Y,
                Z = pos.Z,
                ParamI32 = paramI32,
                ParamF32 = paramF32,
                ExtraU32 = extraU32
            };

            if (NativeBridge.PushWorldEvent(in ev))
            {
                m_eventsTx++;
            }
        }

        private void EnsureLocalFoodListener(ComponentPlayer localPlayer)
        {
            ComponentVitalStats vitalStats = localPlayer?.ComponentVitalStats;
            if (ReferenceEquals(vitalStats, m_hookedVitalStats)) return;

            if (m_hookedVitalStats != null)
            {
                m_hookedVitalStats.FoodEaten -= OnLocalFoodEaten;
                m_hookedVitalStats = null;
            }

            if (vitalStats != null)
            {
                vitalStats.FoodEaten += OnLocalFoodEaten;
                m_hookedVitalStats = vitalStats;
            }
        }

        private void OnLocalFoodEaten(int foodValue)
        {
            if (!IsRoomActive || !s_isGameplayActive) return;

            ComponentPlayer localPlayer = GetLocalPlayerForEvents();
            if (localPlayer?.ComponentBody == null) return;

            Vector3 pos = localPlayer.ComponentCreatureModel != null
                ? localPlayer.ComponentCreatureModel.EyePosition
                : localPlayer.ComponentBody.Position + new Vector3(0f, 1.5f, 0f);

            EmitWorldEvent(WorldEventType.EatFood, pos, paramI32: foodValue);
        }

        internal void OnLocalMinerHit(ComponentMiner miner, Vector3 hitPoint)
        {
            if (!IsRoomActive || !s_isGameplayActive) return;
            if (miner?.ComponentPlayer == null) return;

            ComponentPlayer localPlayer = GetLocalPlayerForEvents();
            if (localPlayer == null || miner.ComponentPlayer != localPlayer) return;

            double now = Time.RealTime;
            if (now - m_lastToolUseEmitTime < MeleeHitCooldownSeconds) return;
            m_lastToolUseEmitTime = now;

            EmitWorldEvent(WorldEventType.ToolUse, hitPoint, paramI32: miner.ActiveBlockValue, paramF32: 1f, flags: 1);
        }

        internal void OnLocalProjectileAdded(Projectile projectile)
        {
            if (!IsRoomActive || !s_isGameplayActive) return;
            if (projectile?.Owner == null) return;

            ComponentPlayer localPlayer = GetLocalPlayerForEvents();
            if (localPlayer == null || projectile.Owner != localPlayer) return;

            double now = Time.RealTime;
            if (now - m_lastToolUseEmitTime < ProjectileCooldownSeconds) return;
            m_lastToolUseEmitTime = now;

            int itemVal = localPlayer.ComponentMiner != null && localPlayer.ComponentMiner.ActiveBlockValue != 0
                ? localPlayer.ComponentMiner.ActiveBlockValue
                : projectile.Value;

            EmitWorldEvent(WorldEventType.ToolUse, projectile.Position, paramI32: itemVal, paramF32: 1f, flags: 2);
        }

        private static bool IsUsableNonBlockTool(int blockValue)
        {
            int contents = Terrain.ExtractContents(blockValue);
            if (contents <= 0 || contents >= BlocksManager.Blocks.Length) return false;

            Block block = BlocksManager.Blocks[contents];
            return block is MatchBlock
                || block is WhistleBlock
                || block is RakeBlock
                || block is BucketBlock
                || block is SaltpeterChunkBlock;
        }

        private void MonitorLocalToolUse(ComponentPlayer localPlayer)
        {
            ComponentMiner miner = localPlayer?.ComponentMiner;
            if (miner == null)
            {
                m_lastObservedPokingPhase = 0f;
                m_lastObservedActiveSlotCount = 0;
                m_lastObservedActiveBlockValue = 0;
                return;
            }

            float currentPoke = miner.PokingPhase;
            int currentActiveVal = miner.ActiveBlockValue;
            int currentSlotCount = 0;
            if (miner.Inventory != null && miner.Inventory.SlotsCount > 0)
            {
                int slot = miner.Inventory.ActiveSlotIndex;
                if (slot >= 0 && slot < miner.Inventory.SlotsCount)
                {
                    currentSlotCount = miner.Inventory.GetSlotCount(slot);
                }
            }

            bool pokeRisingEdge = m_lastObservedPokingPhase <= 0f && currentPoke > 0f;
            if (pokeRisingEdge && miner.DigCellFace == null && IsRoomActive && s_isGameplayActive)
            {
                int candidateVal = currentActiveVal;
                if (!IsUsableNonBlockTool(candidateVal)
                    && currentSlotCount < m_lastObservedActiveSlotCount
                    && IsUsableNonBlockTool(m_lastObservedActiveBlockValue))
                {
                    candidateVal = m_lastObservedActiveBlockValue;
                }

                if (IsUsableNonBlockTool(candidateVal))
                {
                    double now = Time.RealTime;
                    if (now - m_lastToolUseEmitTime >= ToolPokeCooldownSeconds)
                    {
                        m_lastToolUseEmitTime = now;
                        Vector3 pos = localPlayer.ComponentCreatureModel != null
                            ? localPlayer.ComponentCreatureModel.EyePosition
                            : (localPlayer.ComponentBody != null
                                ? localPlayer.ComponentBody.Position + new Vector3(0f, 1.5f, 0f)
                                : Vector3.Zero);

                        EmitWorldEvent(WorldEventType.ToolUse, pos, paramI32: candidateVal, paramF32: 1f, flags: 3);
                    }
                }
            }

            m_lastObservedPokingPhase = currentPoke;
            m_lastObservedActiveSlotCount = currentSlotCount;
            m_lastObservedActiveBlockValue = currentActiveVal;
        }

        private void TickLocalAndRemoteEvents(float dt)
        {
            ComponentPlayer localPlayer = GetLocalPlayerForEvents();
            EnsureLocalFoodListener(localPlayer);
            MonitorLocalToolUse(localPlayer);

            m_remoteEventSoundsThisFrame = 0;
            if (!IsRoomActive) return;

            int rounds = 0;
            int polled;
            do
            {
                polled = NativeBridge.PollWorldEvents(m_worldEventsBuffer);
                for (int i = 0; i < polled; i++)
                {
                    ref readonly WorldEventFFI ev = ref m_worldEventsBuffer[i];
                    m_eventsRx++;
                    if (ev.PlayerId == LocalPlayerId) continue;

                    try
                    {
                        switch ((WorldEventType)ev.EventType)
                        {
                            case WorldEventType.ExplosionFx:
                                ApplyRemoteExplosionFx(in ev);
                                break;
                            case WorldEventType.ExplosionRequest:
                                HandleClientExplosionRequest(in ev);
                                break;
                            case WorldEventType.EatFood:
                                PlayRemoteEatSound(in ev);
                                break;
                            case WorldEventType.ToolUse:
                                PlayRemoteToolSound(in ev);
                                break;
                            case WorldEventType.FireIgnite:
                                if (IsHost)
                                {
                                    HandleClientFireIgniteRequest(in ev);
                                }
                                else
                                {
                                    PlayRemoteFireIgniteSound(in ev);
                                }
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[SC2-NetCore] Remote world event (type={ev.EventType}) failed: {ex.Message}");
                    }
                }
                rounds++;
            }
            while (polled == m_worldEventsBuffer.Length && rounds < WorldEventPollMaxRounds);
        }

        private bool IsSoundAudible3D(Vector3 pos, float minDistance, float rolloff = 2f)
        {
            if (m_subsystemAudio == null) return false;
            float dist = m_subsystemAudio.CalculateListenerDistance(pos);
            return m_subsystemAudio.CalculateVolume(dist, minDistance, rolloff) * SettingsManager.SoundsVolume > AudioManager.MinAudibleVolume;
        }

        private void PlayRemoteEatSound(in WorldEventFFI ev)
        {
            if (!s_isGameplayActive || m_subsystemAudio == null) return;
            if (m_remoteEventSoundsThisFrame >= MaxRemoteEventSoundsPerFrame) return;

            Vector3 pos = new(ev.X, ev.Y, ev.Z);
            if (!IsSoundAudible3D(pos, 2f, 2f)) return;

            m_subsystemAudio.PlayRandomSound("Audio/Creatures/HumanEat", 1f, m_eventAudioRandom.Float(-0.2f, 0.2f), pos, 2f, 0f);
            m_remoteEventSoundsThisFrame++;
        }

        private void PlayRemoteToolSound(in WorldEventFFI ev)
        {
            if (!s_isGameplayActive || m_subsystemAudio == null) return;
            if (m_remoteEventSoundsThisFrame >= MaxRemoteEventSoundsPerFrame) return;

            Vector3 pos = new(ev.X, ev.Y, ev.Z);
            int contents = Terrain.ExtractContents(ev.ParamI32);
            Block block = contents > 0 && contents < BlocksManager.Blocks.Length
                ? BlocksManager.Blocks[contents]
                : null;

            string soundName;
            float volume;
            float minDist;
            bool isRandomDir = false;

            switch (ev.Flags)
            {
                case 1:
                    soundName = "Audio/Swoosh";
                    volume = 1f;
                    minDist = 3f;
                    break;

                case 2:
                    if (block is MusketBlock)
                    {
                        soundName = "Audio/MusketFire";
                        volume = 1f;
                        minDist = 12f;
                    }
                    else if (block is CrossbowBlock)
                    {
                        soundName = "Audio/CrossbowBoing";
                        volume = 1f;
                        minDist = 5f;
                    }
                    else if (block is BowBlock)
                    {
                        soundName = "Audio/Bow";
                        volume = 1f;
                        minDist = 5f;
                    }
                    else
                    {
                        soundName = "Audio/Throw";
                        volume = 1f;
                        minDist = 5f;
                    }
                    break;

                case 3:
                    if (block is MatchBlock)
                    {
                        soundName = "Audio/Match";
                        volume = 1f;
                        minDist = 3f;
                    }
                    else if (block is WhistleBlock)
                    {
                        soundName = "Audio/Whistle";
                        volume = 1f;
                        minDist = 10f;
                        isRandomDir = true;
                    }
                    else if (block is RakeBlock)
                    {
                        soundName = "Audio/Impacts/Dirt";
                        volume = 0.75f;
                        minDist = 5f;
                        isRandomDir = true;
                    }
                    else
                    {
                        soundName = "Audio/Swoosh";
                        volume = 0.8f;
                        minDist = 3f;
                    }
                    break;

                default:
                    return;
            }

            if (!IsSoundAudible3D(pos, minDist, 2f)) return;

            float pitch = m_eventAudioRandom.Float(-0.2f, 0.2f);
            if (isRandomDir)
            {
                m_subsystemAudio.PlayRandomSound(soundName, volume, pitch, pos, minDist, false);
            }
            else
            {
                m_subsystemAudio.PlaySound(soundName, volume, pitch, pos, minDist, false);
            }
            m_remoteEventSoundsThisFrame++;
        }

        private void PlayRemoteFireIgniteSound(in WorldEventFFI ev)
        {
            if (!s_isGameplayActive || m_subsystemAudio == null) return;
            if (m_remoteEventSoundsThisFrame >= MaxRemoteEventSoundsPerFrame) return;

            double now = Time.RealTime;
            if (now - m_lastRemoteFireIgniteSoundTime < RemoteFireIgniteSoundCooldownSeconds) return;

            Vector3 pos = new(ev.X, ev.Y, ev.Z);
            if (!IsSoundAudible3D(pos, 4f, 2f)) return;

            m_lastRemoteFireIgniteSoundTime = now;
            float pitch = m_eventAudioRandom.Float(-0.2f, 0.2f);
            if ((ev.Flags & 0x01) != 0)
            {
                m_subsystemAudio.PlaySound("Audio/Match", 0.85f, pitch, pos, 4f, true);
            }
            else
            {
                m_subsystemAudio.PlayRandomSound("Audio/Sizzles", 0.85f, pitch, pos, 4f, true);
            }
            m_remoteEventSoundsThisFrame++;
        }

        /// <summary>
        /// Drives authentic 3D surface footsteps for remote player puppets purely from replicated
        /// 0x01 motion and local terrain sound materials (zero extra network packets).
        /// </summary>
        private void TickPuppetFootsteps(RemotePlayerPuppet puppet, in PlayerStateFFI state, Vector3 prevPos, float dt)
        {
            if (!s_isGameplayActive
                || puppet?.Body == null
                || m_subsystemTerrain == null
                || m_subsystemSoundMaterials == null
                || m_subsystemAudio == null
                || dt <= 0f)
            {
                return;
            }

            puppet.FootstepCooldown = MathF.Max(0f, puppet.FootstepCooldown - dt);

            // Creative flying or deep swimming suppresses surface footsteps.
            if ((state.ActionFlags & 0x01) != 0 || puppet.Body.ImmersionDepth > 0.5f)
            {
                puppet.FootstepDistance = 0f;
                puppet.WasGrounded = false;
                return;
            }

            Vector3 pos = puppet.Body.Position;
            float dx = pos.X - prevPos.X;
            float dy = pos.Y - prevPos.Y;
            float dz = pos.Z - prevPos.Z;
            float dxz = MathF.Sqrt(dx * dx + dz * dz);

            // Ignore teleports / spawn snaps.
            if (dxz > 6f)
            {
                puppet.FootstepDistance = 0f;
                return;
            }

            Terrain terrain = m_subsystemTerrain.Terrain;
            if (terrain == null) return;

            int cx = Terrain.ToCell(pos.X);
            int cz = Terrain.ToCell(pos.Z);
            int cyAt = Terrain.ToCell(pos.Y + 0.1f);
            int cyBelow = Terrain.ToCell(pos.Y - 0.15f);
            if ((uint)cyAt >= WorldHeightCells || (uint)cyBelow >= WorldHeightCells)
            {
                puppet.WasGrounded = false;
                puppet.FootstepDistance = 0f;
                return;
            }

            int valAt = terrain.GetCellValueFast(cx, cyAt, cz);
            int valBelow = terrain.GetCellValueFast(cx, cyBelow, cz);
            int atContents = Terrain.ExtractContents(valAt);
            int belowContents = Terrain.ExtractContents(valBelow);
            bool belowCollidable = belowContents > 0
                && belowContents < BlocksManager.Blocks.Length
                && BlocksManager.Blocks[belowContents].IsCollidable_(valBelow);

            bool grounded = puppet.Body.StandingOnValue.HasValue || (belowCollidable && MathF.Abs(dy) < 0.25f);
            if (!grounded)
            {
                puppet.WasGrounded = false;
                puppet.FootstepDistance = 0f;
                return;
            }

            if (!puppet.WasGrounded)
            {
                // ComponentLocomotion already handles landing audio; avoid duplicate footstep on touchdown.
                puppet.WasGrounded = true;
                puppet.FootstepDistance = 0f;
                puppet.FootstepCooldown = 0.22f;
                return;
            }

            if (dxz < 0.005f) return;

            puppet.FootstepDistance += dxz;
            float speed = dxz / MathF.Max(dt, 0.001f);
            float stride = speed > 4.2f ? 1.55f : 1.75f;
            float loudness = speed > 4.2f ? 1.15f : 0.9f;

            if (puppet.FootstepDistance >= stride && puppet.FootstepCooldown <= 0f)
            {
                puppet.FootstepDistance = MathF.Max(0f, puppet.FootstepDistance - stride);
                puppet.FootstepCooldown = 0.18f;

                string material = null;
                if (puppet.Body.ImmersionDepth > 0.2f && puppet.Body.ImmersionFluidBlock is WaterBlock)
                {
                    material = "Water";
                }
                else
                {
                    if (atContents > 0 && atContents < BlocksManager.Blocks.Length)
                    {
                        material = BlocksManager.Blocks[atContents].GetSoundMaterialName(m_subsystemTerrain, valAt);
                    }
                    if (string.IsNullOrEmpty(material) && belowContents > 0 && belowContents < BlocksManager.Blocks.Length)
                    {
                        material = BlocksManager.Blocks[belowContents].GetSoundMaterialName(m_subsystemTerrain, valBelow);
                    }
                    if (string.IsNullOrEmpty(material) && puppet.Body.StandingOnValue.HasValue)
                    {
                        int standVal = puppet.Body.StandingOnValue.Value;
                        int standContents = Terrain.ExtractContents(standVal);
                        if (standContents > 0 && standContents < BlocksManager.Blocks.Length)
                        {
                            material = BlocksManager.Blocks[standContents].GetSoundMaterialName(m_subsystemTerrain, standVal);
                        }
                    }
                }

                if (string.IsNullOrEmpty(material)) return;

                string soundDir = m_subsystemSoundMaterials.m_footstepSoundsValuesDictionary?.GetValue<string>(material, null);
                if (string.IsNullOrEmpty(soundDir)) return;

                float minDist = 2f * loudness;
                if (!IsSoundAudible3D(pos, minDist, 2f)) return;

                m_subsystemAudio.PlayRandomSound(soundDir, 0.75f * loudness, m_eventAudioRandom.Float(-0.2f, 0.2f), pos, minDist, true);
            }
        }
    }
}
