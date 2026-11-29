using System;
using System.Collections.Generic;
using Engine;

namespace Game
{
    public partial class SubsystemMultiplayerBridge
    {
        // Legacy 0x0A counters kept at 0 for telemetry compatibility (replaced by authoritative 0x0B).
        private int m_pickupPushed;
        private int m_pickupPushRejected;
        private int m_pickupApplied;
        private int m_pickupMissed;
        private int m_pickupDuplicate;

        // Phase 12.1 Packet 0x0B authoritative Pickables telemetry.
        private int m_pick0bTx;
        private int m_pick0bRx;
        private int m_pick0bRejected;

        // Host authoritative Pickable registry (monotonic net_id starting at 1).
        private uint m_nextPickableNetId = 1;
        private readonly Dictionary<uint, Pickable> m_hostNetPickables = new();
        private readonly Dictionary<Pickable, uint> m_hostPickableToNetId = new();
        private readonly HashSet<Pickable> m_hostLivePickablesScratch = new();
        private readonly List<(Pickable pickable, uint netId)> m_hostMissingPickablesScratch = new();
        private readonly List<(float distSq, uint netId, Pickable pickable)> m_hostSnapshotScratch = new();

        // Client passive replicated Pickable registry.
        private struct ClientNetPickable
        {
            public Pickable Pickable;
            public double SpawnRealTime;
            public double MinPickupDelay;
            public double LastPickupReqTime;
        }

        private readonly Dictionary<uint, ClientNetPickable> m_clientNetPickables = new();
        private readonly Dictionary<Pickable, uint> m_clientPickableToNetId = new();
        private readonly List<uint> m_clientCleanupIdsScratch = new();
        private readonly List<uint> m_clientKeysScratch = new();

        // Shared FFI drain buffer & helper state.
        private readonly PickableEventFFI[] m_pickableEventsBuffer = new PickableEventFFI[64];
        private const int PickablePollMaxRounds = 16;
        private bool m_isSpawningNetworkPickable;
        private ComponentPickableGathererPlayer m_parkedClientGatherer;
        private int m_experienceBlockIndex = -1;

        // Validation & gameplay tuning constants (verified against Survivalcraft.dll IL).
        private const float PinnedDropVerticalVelocity = 0.2f;
        private const float HostDropRequestMaxDistance = 16.0f;
        private const float HostPickupRequestMaxDistance = 12.0f;
        private const float HostDropMaxVelocityMagnitude = 30.0f;
        private const int HostDropMaxCount = 999;
        private const float SnapshotMaxDistance = 96.0f;
        private const int SnapshotMaxItems = 128;

        private const double ClientSelfDropPickupDelaySeconds = 1.25;
        private const double ClientDefaultPickupDelaySeconds = 0.50;
        private const double ClientSnapshotPickupDelaySeconds = 0.15;
        private const double ClientPickupRequestCooldownSeconds = 0.40;
        private const float ClientPickupRequestMinRange = 1.15f;

        internal void ResetPickablesState()
        {
            RestoreClientGatherer();

            m_nextPickableNetId = 1;
            m_hostNetPickables.Clear();
            m_hostPickableToNetId.Clear();
            m_hostLivePickablesScratch.Clear();
            m_hostMissingPickablesScratch.Clear();
            m_hostSnapshotScratch.Clear();

            m_clientNetPickables.Clear();
            m_clientPickableToNetId.Clear();
            m_clientCleanupIdsScratch.Clear();
            m_clientKeysScratch.Clear();

            m_isSpawningNetworkPickable = false;
            m_experienceBlockIndex = -1;

            m_pickupPushed = 0;
            m_pickupPushRejected = 0;
            m_pickupApplied = 0;
            m_pickupMissed = 0;
            m_pickupDuplicate = 0;
            m_pick0bTx = 0;
            m_pick0bRx = 0;
            m_pick0bRejected = 0;
        }

        private int GetExperienceBlockIndex()
        {
            if (m_experienceBlockIndex < 0)
            {
                try
                {
                    m_experienceBlockIndex = BlocksManager.GetBlockIndex<ExperienceBlock>(false, false);
                }
                catch
                {
                    m_experienceBlockIndex = 248;
                }
            }
            return m_experienceBlockIndex;
        }

        private ComponentPlayer GetLocalPlayerForPickables()
        {
            return m_subsystemPlayers != null && m_subsystemPlayers.PlayersData.Count > 0
                ? m_subsystemPlayers.PlayersData[0].ComponentPlayer
                : null;
        }

        /// <summary>
        /// Parks the local player's native ComponentPickableGathererPlayer in SubsystemUpdate while
        /// connected as a Client so ground items can NEVER be absorbed into inventory without an
        /// authoritative Host PickupGrant (0x0B action 5). Restores it cleanly when Offline/Host.
        /// </summary>
        internal void EnsureClientGathererControl()
        {
            bool shouldPark = IsRoomActive && !IsHost;
            if (!shouldPark)
            {
                RestoreClientGatherer();
                return;
            }

            if (m_subsystemUpdate == null) return;
            ComponentPlayer localPlayer = GetLocalPlayerForPickables();
            ComponentPickableGathererPlayer gatherer = localPlayer?.Entity?.FindComponent<ComponentPickableGathererPlayer>();
            if (gatherer == null) return;

            if (ReferenceEquals(m_parkedClientGatherer, gatherer)) return;

            RestoreClientGatherer();
            m_subsystemUpdate.RemoveUpdateable(gatherer);
            m_parkedClientGatherer = gatherer;
            Log.Information("[SC2-NetCore] Parked local ComponentPickableGathererPlayer on Client (0x0B authoritative pickup mode).");
        }

        private void RestoreClientGatherer()
        {
            if (m_parkedClientGatherer != null)
            {
                try
                {
                    m_subsystemUpdate?.AddUpdateable(m_parkedClientGatherer);
                }
                catch { }
                m_parkedClientGatherer = null;
            }
        }

        private bool EmitPickableEvent(in PickableEventFFI ev)
        {
            if (!IsRoomActive) return false;
            if (NativeBridge.PushPickableEvent(in ev))
            {
                m_pick0bTx++;
                return true;
            }
            m_pick0bRejected++;
            return false;
        }

        /// <summary>
        /// Replaces the random drop impulse SubsystemPickables.AddPickable rolls for a freshly broken
        /// cell on the Host (or solo). On a connected Client, all local mining/cascade Pickables are
        /// suppressed via OnLocalPickableAdded and replaced by Host 0x0B Spawn (1).
        /// </summary>
        internal void PinDropOfBrokenCell(int x, int y, int z)
        {
            if (!IsRoomActive || m_subsystemPickables == null || m_subsystemGameInfo == null) return;

            double createdThisFrame = m_subsystemGameInfo.TotalElapsedGameTime;
            bool suppressAllOnClient = !IsHost;
            bool suppressCollateralDrop = s_terrainApplyDepth > 0 && m_suppressRemoteExplosionDrops;

            foreach (Pickable drop in m_subsystemPickables.Pickables)
            {
                if (drop == null || drop.ToRemove) continue;
                if (suppressAllOnClient && m_clientPickableToNetId.ContainsKey(drop)) continue;
                if (drop.CreationTime != createdThisFrame) continue;
                if (drop.Position.X < x || drop.Position.X >= x + 1f) continue;
                if (drop.Position.Y < y || drop.Position.Y >= y + 1f) continue;
                if (drop.Position.Z < z || drop.Position.Z >= z + 1f) continue;

                if (suppressAllOnClient || suppressCollateralDrop)
                {
                    drop.ToRemove = true;
                    continue;
                }

                drop.Position = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f);
                drop.Velocity = new Vector3(0f, PinnedDropVerticalVelocity, 0f);
            }
        }

        /// <summary>
        /// Sweeps any collateral local Pickable appended to SubsystemPickables during a remote
        /// explosion ChangeCell replay on the Client (never touching replicated 0x0B Pickables).
        /// </summary>
        private void PurgeSuppressedDropsSince(int pickablesCountBefore)
        {
            if (m_subsystemPickables == null || m_subsystemGameInfo == null) return;
            var pickables = m_subsystemPickables.Pickables;
            int count = pickables.Count;
            if (count <= pickablesCountBefore) return;

            double createdThisFrame = m_subsystemGameInfo.TotalElapsedGameTime;
            for (int i = pickablesCountBefore; i < count; i++)
            {
                Pickable drop = pickables[i];
                if (drop == null || drop.CreationTime != createdThisFrame) continue;
                if (m_clientPickableToNetId.ContainsKey(drop)) continue;
                drop.ToRemove = true;
            }
        }

        /// <summary>
        /// ModLoader OnPickableAdded hook (fires inside SubsystemPickables.AddPickable before the
        /// item enters m_pickables). On a connected Client:
        /// - Authoritative 0x0B Spawn materializations (m_isSpawningNetworkPickable) pass untouched.
        /// - Local player hand/inventory/clothing drops (OwnerEntity == localPlayer.Entity, verified
        ///   in Survivalcraft.dll IL across ComponentPlayer.Update, ViewWidget.DragDrop,
        ///   ComponentInventoryBase.DropSlotItems, ComponentClothing) are intercepted, marked ToRemove
        ///   without refunding inventory, and forwarded to the Host via DropRequest (0x0B action 3).
        /// - All other local Pickables (DestroyCell mining drops, cascades, etc.) are marked ToRemove
        ///   immediately so the Host remains the single source of truth via 0x0B Spawn (1).
        /// </summary>
        internal void OnLocalPickableAdded(Pickable pickable)
        {
            if (pickable == null || !IsRoomActive || IsHost) return;
            if (m_isSpawningNetworkPickable) return;

            PlayerData localPlayerData = m_subsystemPlayers != null && m_subsystemPlayers.PlayersData.Count > 0
                ? m_subsystemPlayers.PlayersData[0]
                : null;
            ComponentPlayer localPlayer = localPlayerData?.ComponentPlayer;
            bool isLocalPlayerDrop = s_isGameplayActive
                && pickable.OwnerEntity != null
                && ((localPlayer?.Entity != null && ReferenceEquals(pickable.OwnerEntity, localPlayer.Entity))
                    || (localPlayerData?.LastDeadPlayer != null && ReferenceEquals(pickable.OwnerEntity, localPlayerData.LastDeadPlayer)));

            // Cancel local instantiation immediately; Host will spawn & replicate via 0x0B Spawn (1).
            pickable.ToRemove = true;

            if (!isLocalPlayerDrop) return;
            if (pickable.Value == 0 || pickable.Count <= 0) return;

            Vector3 pos = pickable.Position;
            Vector3 vel = pickable.Velocity;
            if (!IsFiniteVector3(pos) || !IsFiniteVector3(vel)) return;

            EmitPickableEvent(new PickableEventFFI
            {
                Action = (byte)PickableAction.DropRequest,
                PlayerId = LocalPlayerId,
                Flags = 0,
                Reserved = 0,
                NetId = 0,
                ItemValue = pickable.Value,
                ItemCount = Math.Clamp(pickable.Count, 1, HostDropMaxCount),
                X = pos.X,
                Y = pos.Y,
                Z = pos.Z,
                VX = vel.X,
                VY = vel.Y,
                VZ = vel.Z
            });
        }

        private static bool IsFiniteVector3(in Vector3 v)
        {
            return float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
        }

        /// <summary>
        /// Main per-frame entry point for authoritative 0x0B Pickable synchronization.
        /// </summary>
        private void TickAuthoritativePickables(float dt)
        {
            EnsureClientGathererControl();

            if (!IsRoomActive || m_subsystemPickables == null)
            {
                if (m_hostNetPickables.Count > 0 || m_clientNetPickables.Count > 0)
                {
                    ResetPickablesState();
                }
                return;
            }

            if (IsHost)
            {
                HandleIncomingHostPickableEvents();
                SyncHostPickableRegistry();
            }
            else
            {
                HandleIncomingClientPickableEvents();
                TickClientPickableGather(dt);
            }
        }

        // =========================================================================================
        // HOST AUTHORITATIVE PIPELINE
        // =========================================================================================

        private void HandleIncomingHostPickableEvents()
        {
            int rounds = 0;
            int polled;
            do
            {
                polled = NativeBridge.PollPickableEvents(m_pickableEventsBuffer);
                for (int i = 0; i < polled; i++)
                {
                    ref readonly PickableEventFFI ev = ref m_pickableEventsBuffer[i];
                    m_pick0bRx++;
                    try
                    {
                        switch ((PickableAction)ev.Action)
                        {
                            case PickableAction.DropRequest:
                                HandleHostDropRequest(in ev);
                                break;
                            case PickableAction.PickupRequest:
                                HandleHostPickupRequest(in ev);
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[SC2-NetCore] Host 0x0B event (action={ev.Action}, net_id={ev.NetId}) failed: {ex.Message}");
                    }
                }
                rounds++;
            }
            while (polled == m_pickableEventsBuffer.Length && rounds < PickablePollMaxRounds);
        }

        private void HandleHostDropRequest(in PickableEventFFI ev)
        {
            if (ev.PlayerId == 0 || ev.PlayerId > 7) return;
            if (ev.ItemValue == 0 || ev.ItemCount < 1 || ev.ItemCount > HostDropMaxCount) return;

            int contents = Terrain.ExtractContents(ev.ItemValue);
            if (contents <= 0 || contents >= BlocksManager.Blocks.Length) return;

            Vector3 pos = new(ev.X, ev.Y, ev.Z);
            Vector3 vel = new(ev.VX, ev.VY, ev.VZ);
            if (!IsFiniteVector3(pos) || !IsFiniteVector3(vel)) return;

            float velLenSq = vel.LengthSquared();
            if (velLenSq > HostDropMaxVelocityMagnitude * HostDropMaxVelocityMagnitude)
            {
                vel = Vector3.Normalize(vel) * HostDropMaxVelocityMagnitude;
            }

            bool withinRange = false;
            if (m_puppets.TryGetValue(ev.PlayerId, out RemotePlayerPuppet puppet) && puppet?.Body != null)
            {
                withinRange = Vector3.DistanceSquared(pos, puppet.Body.Position)
                    <= HostDropRequestMaxDistance * HostDropRequestMaxDistance;
            }
            else
            {
                withinRange = IsWithinPlayerRadius(Terrain.ToCell(pos.X), Terrain.ToCell(pos.Y), Terrain.ToCell(pos.Z), 24f);
            }
            if (!withinRange) return;

            Pickable created = m_subsystemPickables.AddPickable(ev.ItemValue, ev.ItemCount, pos, vel, null);
            if (created == null) return;

            uint netId = m_nextPickableNetId++;
            if (m_nextPickableNetId == 0) m_nextPickableNetId = 1;
            m_hostNetPickables[netId] = created;
            m_hostPickableToNetId[created] = netId;

            // Broadcast Spawn (1) carrying the dropper's player_id (non-snapshot) so the dropping
            // Client applies a ~1.25s self-drop pickup cooldown and does not bounce the item right back.
            EmitPickableEvent(new PickableEventFFI
            {
                Action = (byte)PickableAction.Spawn,
                PlayerId = ev.PlayerId,
                Flags = (byte)PickableFlags.None,
                Reserved = 0,
                NetId = netId,
                ItemValue = created.Value,
                ItemCount = created.Count,
                X = created.Position.X,
                Y = created.Position.Y,
                Z = created.Position.Z,
                VX = created.Velocity.X,
                VY = created.Velocity.Y,
                VZ = created.Velocity.Z
            });
        }

        private void HandleHostPickupRequest(in PickableEventFFI ev)
        {
            if (ev.PlayerId == 0 || ev.PlayerId > 7 || ev.NetId == 0) return;

            if (!m_hostNetPickables.TryGetValue(ev.NetId, out Pickable pickable) || pickable == null)
            {
                return;
            }
            if (pickable.ToRemove || pickable.Count <= 0 || pickable.FlyToGatherer != null)
            {
                return;
            }

            // Proximity validation against the requesting Client's puppet on Host.
            if (m_puppets.TryGetValue(ev.PlayerId, out RemotePlayerPuppet puppet) && puppet?.Body != null)
            {
                if (Vector3.DistanceSquared(pickable.Position, puppet.Body.Position)
                    > HostPickupRequestMaxDistance * HostPickupRequestMaxDistance)
                {
                    return;
                }
            }
            else
            {
                return;
            }

            // Atomic arbitration on Host thread: claim and remove immediately so any concurrent
            // PickupRequest arriving next frame (or Host's own gatherer) cannot duplicate the item.
            int grantedValue = pickable.Value;
            int grantedCount = pickable.Count;
            Vector3 pos = pickable.Position;

            pickable.ToRemove = true;
            m_hostNetPickables.Remove(ev.NetId);
            m_hostPickableToNetId.Remove(pickable);

            // 1. Unicast PickupGrant (5) exclusively to the winning Client.
            EmitPickableEvent(new PickableEventFFI
            {
                Action = (byte)PickableAction.PickupGrant,
                PlayerId = ev.PlayerId,
                Flags = (byte)PickableFlags.PlayPickupSound,
                Reserved = 0,
                NetId = ev.NetId,
                ItemValue = grantedValue,
                ItemCount = grantedCount,
                X = pos.X,
                Y = pos.Y,
                Z = pos.Z,
                VX = 0f,
                VY = 0f,
                VZ = 0f
            });

            // 2. Broadcast Despawn (2) to remove the item for all other peers.
            EmitPickableEvent(new PickableEventFFI
            {
                Action = (byte)PickableAction.Despawn,
                PlayerId = 0,
                Flags = 0,
                Reserved = 0,
                NetId = ev.NetId,
                ItemValue = 0,
                ItemCount = 0,
                X = pos.X,
                Y = pos.Y,
                Z = pos.Z,
                VX = 0f,
                VY = 0f,
                VZ = 0f
            });

            // Subtle 3D pickup feedback on Host if nearby.
            if (m_subsystemAudio != null && IsSoundAudible3D(pos, 2f, 2f))
            {
                m_subsystemAudio.PlaySound("Audio/PickableCollected", 0.7f, -0.4f, pos, 2f, false);
            }
        }

        private void SyncHostPickableRegistry(bool emitBroadcast = true)
        {
            if (m_subsystemPickables == null) return;

            m_hostLivePickablesScratch.Clear();
            foreach (Pickable p in m_subsystemPickables.Pickables)
            {
                if (p == null || p.ToRemove || p.Value == 0 || p.Count <= 0) continue;
                m_hostLivePickablesScratch.Add(p);

                if (!m_hostPickableToNetId.ContainsKey(p))
                {
                    uint netId = m_nextPickableNetId++;
                    if (m_nextPickableNetId == 0) m_nextPickableNetId = 1;
                    m_hostNetPickables[netId] = p;
                    m_hostPickableToNetId[p] = netId;

                    if (emitBroadcast)
                    {
                        EmitPickableEvent(new PickableEventFFI
                        {
                            Action = (byte)PickableAction.Spawn,
                            PlayerId = 0,
                            Flags = 0,
                            Reserved = 0,
                            NetId = netId,
                            ItemValue = p.Value,
                            ItemCount = p.Count,
                            X = p.Position.X,
                            Y = p.Position.Y,
                            Z = p.Position.Z,
                            VX = p.Velocity.X,
                            VY = p.Velocity.Y,
                            VZ = p.Velocity.Z
                        });
                    }
                }
            }

            m_hostMissingPickablesScratch.Clear();
            foreach (KeyValuePair<Pickable, uint> entry in m_hostPickableToNetId)
            {
                if (!m_hostLivePickablesScratch.Contains(entry.Key))
                {
                    m_hostMissingPickablesScratch.Add((entry.Key, entry.Value));
                }
            }

            for (int i = 0; i < m_hostMissingPickablesScratch.Count; i++)
            {
                (Pickable vanished, uint netId) = m_hostMissingPickablesScratch[i];
                m_hostPickableToNetId.Remove(vanished);
                m_hostNetPickables.Remove(netId);

                if (emitBroadcast)
                {
                    EmitPickableEvent(new PickableEventFFI
                    {
                        Action = (byte)PickableAction.Despawn,
                        PlayerId = 0,
                        Flags = 0,
                        Reserved = 0,
                        NetId = netId,
                        ItemValue = 0,
                        ItemCount = 0,
                        X = vanished.Position.X,
                        Y = vanished.Position.Y,
                        Z = vanished.Position.Z,
                        VX = 0f,
                        VY = 0f,
                        VZ = 0f
                    });
                }
            }

            m_hostMissingPickablesScratch.Clear();
            m_hostLivePickablesScratch.Clear();
        }

        /// <summary>
        /// Sends a unicast snapshot (up to 128 nearest live Pickables within 96m) to a newly joined
        /// or reconnected Client via 0x0B Spawn (1) with PickableFlags.IsSnapshot.
        /// </summary>
        private void SendPickablesSnapshotToPeer(byte peerId, Vector3 referencePos)
        {
            if (!IsHost || !IsRoomActive || peerId == 0 || peerId > 7 || m_subsystemPickables == null)
            {
                return;
            }

            // Ensure any preexisting ground Pickables (e.g. from save file or same-frame loot) are registered.
            SyncHostPickableRegistry(emitBroadcast: false);

            if (m_hostNetPickables.Count == 0) return;

            m_hostSnapshotScratch.Clear();
            float maxDistSq = SnapshotMaxDistance * SnapshotMaxDistance;
            foreach (KeyValuePair<uint, Pickable> entry in m_hostNetPickables)
            {
                Pickable p = entry.Value;
                if (p == null || p.ToRemove || p.Value == 0 || p.Count <= 0) continue;
                float distSq = Vector3.DistanceSquared(p.Position, referencePos);
                if (distSq <= maxDistSq)
                {
                    m_hostSnapshotScratch.Add((distSq, entry.Key, p));
                }
            }

            if (m_hostSnapshotScratch.Count == 0) return;

            m_hostSnapshotScratch.Sort(static (a, b) =>
            {
                int cmp = a.distSq.CompareTo(b.distSq);
                return cmp != 0 ? cmp : a.netId.CompareTo(b.netId);
            });

            int limit = Math.Min(m_hostSnapshotScratch.Count, SnapshotMaxItems);
            int sent = 0;
            for (int i = 0; i < limit; i++)
            {
                (_, uint netId, Pickable p) = m_hostSnapshotScratch[i];
                if (EmitPickableEvent(new PickableEventFFI
                {
                    Action = (byte)PickableAction.Spawn,
                    PlayerId = peerId,
                    Flags = (byte)PickableFlags.IsSnapshot,
                    Reserved = 0,
                    NetId = netId,
                    ItemValue = p.Value,
                    ItemCount = p.Count,
                    X = p.Position.X,
                    Y = p.Position.Y,
                    Z = p.Position.Z,
                    VX = p.Velocity.X,
                    VY = p.Velocity.Y,
                    VZ = p.Velocity.Z
                }))
                {
                    sent++;
                }
            }

            m_hostSnapshotScratch.Clear();
            Log.Information($"[SC2-NetCore] Client {peerId} joined: queued {sent} authoritative 0x0B Pickable snapshot item(s) within {SnapshotMaxDistance:F0}m.");
        }

        // =========================================================================================
        // CLIENT PASSIVE REPLICA & ANTI-DUPLICATION GATHER PIPELINE
        // =========================================================================================

        private void HandleIncomingClientPickableEvents()
        {
            int rounds = 0;
            int polled;
            do
            {
                polled = NativeBridge.PollPickableEvents(m_pickableEventsBuffer);
                for (int i = 0; i < polled; i++)
                {
                    ref readonly PickableEventFFI ev = ref m_pickableEventsBuffer[i];
                    m_pick0bRx++;
                    try
                    {
                        switch ((PickableAction)ev.Action)
                        {
                            case PickableAction.Spawn:
                                ApplyClientPickableSpawn(in ev);
                                break;
                            case PickableAction.Despawn:
                                ApplyClientPickableDespawn(ev.NetId);
                                break;
                            case PickableAction.PickupGrant:
                                ApplyClientPickupGrant(in ev);
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[SC2-NetCore] Client 0x0B event (action={ev.Action}, net_id={ev.NetId}) failed: {ex.Message}");
                    }
                }
                rounds++;
            }
            while (polled == m_pickableEventsBuffer.Length && rounds < PickablePollMaxRounds);
        }

        private void ApplyClientPickableSpawn(in PickableEventFFI ev)
        {
            if (ev.NetId == 0 || ev.ItemValue == 0 || ev.ItemCount <= 0) return;
            if (m_clientNetPickables.ContainsKey(ev.NetId)) return;

            int contents = Terrain.ExtractContents(ev.ItemValue);
            if (contents <= 0 || contents >= BlocksManager.Blocks.Length) return;

            Vector3 pos = new(ev.X, ev.Y, ev.Z);
            Vector3 vel = new(ev.VX, ev.VY, ev.VZ);
            if (!IsFiniteVector3(pos) || !IsFiniteVector3(vel)) return;

            Pickable spawned = null;
            m_isSpawningNetworkPickable = true;
            try
            {
                spawned = m_subsystemPickables.AddPickable(ev.ItemValue, ev.ItemCount, pos, vel, null);
            }
            finally
            {
                m_isSpawningNetworkPickable = false;
            }

            if (spawned == null) return;

            // Keep Client replica lifecycle 100% Host-controlled (never expire, burn, or explode locally).
            spawned.MaxTimeExist = 36000f;
            spawned.IsFireProof = true;
            spawned.IsExplosionProof = true;

            bool isSnapshot = (ev.Flags & (byte)PickableFlags.IsSnapshot) != 0;
            bool isSelfDrop = !isSnapshot && ev.PlayerId == LocalPlayerId && LocalPlayerId != 0;
            double minDelay = isSelfDrop
                ? ClientSelfDropPickupDelaySeconds
                : (isSnapshot ? ClientSnapshotPickupDelaySeconds : ClientDefaultPickupDelaySeconds);

            m_clientNetPickables[ev.NetId] = new ClientNetPickable
            {
                Pickable = spawned,
                SpawnRealTime = Time.RealTime,
                MinPickupDelay = minDelay,
                LastPickupReqTime = -10.0
            };
            m_clientPickableToNetId[spawned] = ev.NetId;
        }

        private void ApplyClientPickableDespawn(uint netId)
        {
            if (netId == 0) return;
            if (!m_clientNetPickables.TryGetValue(netId, out ClientNetPickable entry)) return;

            m_clientNetPickables.Remove(netId);
            if (entry.Pickable != null)
            {
                m_clientPickableToNetId.Remove(entry.Pickable);
                entry.Pickable.ToRemove = true;
            }
        }

        private void ApplyClientPickupGrant(in PickableEventFFI ev)
        {
            if (ev.PlayerId != LocalPlayerId || ev.ItemValue == 0 || ev.ItemCount <= 0) return;

            ComponentPlayer localPlayer = GetLocalPlayerForPickables();
            if (localPlayer == null) return;

            int expIndex = GetExperienceBlockIndex();
            int contents = Terrain.ExtractContents(ev.ItemValue);
            int remaining = 0;

            if (contents == expIndex)
            {
                localPlayer.ComponentLevel?.AddExperience(ev.ItemCount, true);
            }
            else if (localPlayer.ComponentMiner?.Inventory != null)
            {
                remaining = ComponentInventoryBase.AcquireItems(localPlayer.ComponentMiner.Inventory, ev.ItemValue, ev.ItemCount);
            }
            else
            {
                remaining = ev.ItemCount;
            }

            // Play authentic vanilla pickup sound (ComponentPickableGathererPlayer.GatherPickable IL).
            if ((ev.Flags & (byte)PickableFlags.PlayPickupSound) != 0 && m_subsystemAudio != null)
            {
                Vector3 soundPos = localPlayer.ComponentBody != null
                    ? localPlayer.ComponentBody.Position + new Vector3(0f, 0.75f, 0f)
                    : new Vector3(ev.X, ev.Y, ev.Z);
                m_subsystemAudio.PlaySound("Audio/PickableCollected", 0.7f, -0.4f, soundPos, 2f, false);
            }

            // Remove the local replicated Pickable immediately (subsequent Despawn becomes a no-op).
            ApplyClientPickableDespawn(ev.NetId);

            // Rare safety valve: if the local inventory filled up during RTT, drop the overflow back
            // to the Host via DropRequest so zero items are ever destroyed.
            if (remaining > 0 && localPlayer.ComponentBody != null)
            {
                Vector3 dropPos = localPlayer.ComponentBody.Position + new Vector3(0f, 0.75f, 0f);
                EmitPickableEvent(new PickableEventFFI
                {
                    Action = (byte)PickableAction.DropRequest,
                    PlayerId = LocalPlayerId,
                    Flags = 0,
                    Reserved = 0,
                    NetId = 0,
                    ItemValue = ev.ItemValue,
                    ItemCount = Math.Clamp(remaining, 1, HostDropMaxCount),
                    X = dropPos.X,
                    Y = dropPos.Y,
                    Z = dropPos.Z,
                    VX = 0f,
                    VY = 1.0f,
                    VZ = 0f
                });
            }
        }

        private void TickClientPickableGather(float dt)
        {
            if (m_subsystemPickables == null) return;

            // Sweep any stray non-network Pickables that were not created via 0x0B Spawn (1).
            foreach (Pickable p in m_subsystemPickables.Pickables)
            {
                if (p == null || p.ToRemove) continue;
                if (!m_clientPickableToNetId.ContainsKey(p))
                {
                    p.ToRemove = true;
                }
            }

            if (m_clientNetPickables.Count == 0) return;

            ComponentPlayer localPlayer = GetLocalPlayerForPickables();
            IInventory inventory = localPlayer?.ComponentMiner?.Inventory;
            bool playerCanGather = localPlayer?.ComponentBody != null
                && localPlayer.ComponentHealth != null
                && localPlayer.ComponentHealth.Health > 0f
                && inventory != null;

            Vector3 gatherPos = playerCanGather
                ? localPlayer.ComponentBody.Position + new Vector3(0f, 0.75f, 0f)
                : Vector3.Zero;
            int expIndex = GetExperienceBlockIndex();
            double now = Time.RealTime;

            m_clientCleanupIdsScratch.Clear();
            m_clientKeysScratch.Clear();
            foreach (uint netId in m_clientNetPickables.Keys)
            {
                m_clientKeysScratch.Add(netId);
            }

            for (int i = 0; i < m_clientKeysScratch.Count; i++)
            {
                uint netId = m_clientKeysScratch[i];
                if (!m_clientNetPickables.TryGetValue(netId, out ClientNetPickable entry)) continue;

                Pickable p = entry.Pickable;
                if (p == null || p.ToRemove)
                {
                    m_clientCleanupIdsScratch.Add(netId);
                    continue;
                }

                if (!playerCanGather) continue;
                if (now - entry.SpawnRealTime < entry.MinPickupDelay) continue;

                float distSq = Vector3.DistanceSquared(gatherPos, p.Position);
                float attractRange = p.DistanceToFlyToTarget;
                if (distSq > attractRange * attractRange)
                {
                    if (p.FlyToPosition.HasValue) p.FlyToPosition = null;
                    continue;
                }

                bool canAcquire = Terrain.ExtractContents(p.Value) == expIndex
                    || ComponentInventoryBase.FindAcquireSlotForItem(inventory, p.Value) >= 0;
                if (!canAcquire)
                {
                    if (p.FlyToPosition.HasValue) p.FlyToPosition = null;
                    continue;
                }

                // Smooth visual magnetic pull toward player chest (matches ComponentPickableGatherer).
                p.FlyToPosition = gatherPos;

                float pickRange = MathF.Max(p.DistanceToPick, ClientPickupRequestMinRange);
                if (distSq <= pickRange * pickRange && (now - entry.LastPickupReqTime) >= ClientPickupRequestCooldownSeconds)
                {
                    entry.LastPickupReqTime = now;
                    m_clientNetPickables[netId] = entry;

                    EmitPickableEvent(new PickableEventFFI
                    {
                        Action = (byte)PickableAction.PickupRequest,
                        PlayerId = LocalPlayerId,
                        Flags = 0,
                        Reserved = 0,
                        NetId = netId,
                        ItemValue = p.Value,
                        ItemCount = p.Count,
                        X = p.Position.X,
                        Y = p.Position.Y,
                        Z = p.Position.Z,
                        VX = 0f,
                        VY = 0f,
                        VZ = 0f
                    });
                }
            }

            for (int i = 0; i < m_clientCleanupIdsScratch.Count; i++)
            {
                uint staleId = m_clientCleanupIdsScratch[i];
                if (m_clientNetPickables.TryGetValue(staleId, out ClientNetPickable stale))
                {
                    m_clientNetPickables.Remove(staleId);
                    if (stale.Pickable != null) m_clientPickableToNetId.Remove(stale.Pickable);
                }
            }
            m_clientCleanupIdsScratch.Clear();
            m_clientKeysScratch.Clear();
        }
    }
}
