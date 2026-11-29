using System;
using System.Collections.Generic;
using Engine;
using Engine.Graphics;
using Engine.Media;

namespace Game
{
    public partial class SubsystemMultiplayerBridge
    {
        private float m_hudTimer = 0f;

        private readonly PrimitivesRenderer2D m_primitivesRenderer = new();
        private BitmapFont m_font;
        private readonly int[] m_drawOrders = new int[] { -10, 2000 };
        public int[] DrawOrders => m_drawOrders;

        private uint m_lastConnectedPeers = 0;
        private string m_hudBannerMessage = null;
        private float m_hudBannerTimer = 0f;

        private void TickConnectionBannersAndTelemetry(float dt)
        {
            SyncActiveRoomCodeFromNative();

            // 6. Detect Player Connection / Disconnection events & fire Banner/Notifications
            if (m_hudBannerTimer > 0f)
            {
                m_hudBannerTimer -= dt;
                if (m_hudBannerTimer <= 0f)
                {
                    m_hudBannerMessage = null;
                }
            }

            if (ConnectedPeers != m_lastConnectedPeers)
            {
                ComponentPlayer lp = m_subsystemPlayers?.PlayersData.Count > 0 ? m_subsystemPlayers.PlayersData[0].ComponentPlayer : null;
                if (ConnectedPeers > m_lastConnectedPeers)
                {
                    uint totalInRoom = ConnectedPeers + 1;
                    m_hudBannerMessage = $"¡JUGADOR CONECTADO A LA SALA! (Total: {totalInRoom})";
                    m_hudBannerTimer = 4.0f;
                    lp?.ComponentGui?.DisplaySmallMessage(m_hudBannerMessage, Color.LightGreen, false, false);
                    Log.Information($"[SC2-NetCore] Player connected. Total in room: {totalInRoom}");
                }
                else if (ConnectedPeers < m_lastConnectedPeers)
                {
                    uint totalInRoom = ConnectedPeers + 1;
                    m_hudBannerMessage = $"¡JUGADOR DESCONECTADO! (Total: {totalInRoom})";
                    m_hudBannerTimer = 4.0f;
                    lp?.ComponentGui?.DisplaySmallMessage(m_hudBannerMessage, Color.Red, false, false);
                    Log.Information($"[SC2-NetCore] Player disconnected. Total in room: {totalInRoom}");
                }
                m_lastConnectedPeers = ConnectedPeers;
            }

            // 7. Periodic In-Game Telemetry Log (every 2.5 seconds)
            m_hudTimer += dt;
            if (m_hudTimer >= 2.5f)
            {
                m_hudTimer = 0f;
                bool reporting = ConnectedPeers > 0 || m_puppets.Count > 0;
                if (reporting)
                {
                    // The four block counters are the wire's own health report: Pushed and Applied
                    // should track each other across the two machines, Rejected above zero means a
                    // native queue filled and something was lost for good, and Suppressed is the
                    // volume of engine no-op writes the filter kept off the wire. Gate and VoxelDB
                    // report the load gate state, stored sub-chunks, WAL size, deferred chunks, and remesh queue.
                    NativeBridge.VoxelGetStats(out uint voxelSubchunks, out uint voxelWalKb);
                    string todDiag = !IsHost && m_lastObservedHostTod >= 0f
                        ? $" TOD_H={m_lastObservedHostTod:F4} TOD_C={m_lastObservedClientTod:F4}"
                        : (m_subsystemTimeOfDay != null ? $" TOD={m_subsystemTimeOfDay.TimeOfDay:F4}" : string.Empty);
                    string baselineDiag = (!IsRoomActive || IsHost)
                        ? $" baseline_chunks={m_baselineTotalChunksScanned} baseline_cells={m_baselineTotalCellsRecorded}"
                        : string.Empty;
                    int netPicksCount = IsRoomActive ? (IsHost ? m_hostNetPickables.Count : m_clientNetPickables.Count) : 0;
                    int netMobsCount = IsRoomActive ? (IsHost ? m_hostNetCreatures.Count : m_clientCreaturePuppets.Count) : 0;
                    string modeDiag = m_subsystemGameInfo?.WorldSettings?.GameMode == GameMode.Creative ? "Creative" : "Survival";
                    Log.Information($"[SC2-NetCore Telemetry] OwnId={LocalPlayerId}, Peers={ConnectedPeers}, Ping={PingMs}ms, Puppets={m_puppets.Count}, PvP={(IsPvpEnabled ? "ON" : "OFF")}, Mode={modeDiag}, " +
                        $"Blocks push={m_blockPushed} apply={m_blockApplied} rejected={m_blockPushRejected} noop={m_blockPushSuppressed}, " +
                        $"Pickups push={m_pickupPushed} apply={m_pickupApplied} rejected={m_pickupPushRejected} miss={m_pickupMissed} dup={m_pickupDuplicate}, " +
                        $"pick0b_tx={m_pick0bTx} pick0b_rx={m_pick0bRx} net_picks={netPicksCount}, " +
                        $"cont10_tx={m_cont10Tx} cont10_rx={m_cont10Rx}, " +
                        $"proj11_tx={m_proj11Tx} proj11_rx={m_proj11Rx}, " +
                        $"combat12_tx={m_combat12Tx} combat12_rx={m_combat12Rx}, " +
                        $"fauna0c_tx={m_fauna0cTx} fauna0c_rx={m_fauna0cRx} net_mobs={netMobsCount}, " +
                        $"social0f_tx={m_social0fTx} social0f_rx={m_social0fRx}, " +
                        $"events_tx={m_eventsTx} events_rx={m_eventsRx}, " +
                        $"Gate={(s_isGameplayActive ? "open" : "shut")} VoxelDB subchunks={voxelSubchunks} wal_kb={voxelWalKb} deferred_chunks={m_deferredChunkEdits.Count} remesh_q={m_pendingRemeshChunks.Count}{baselineDiag}{todDiag}");

                    if (m_blockPushRejected > 0 || m_pickupPushRejected > 0 || m_pick0bRejected > 0 || m_cont10Rejected > 0 || m_proj11Rejected > 0 || m_combat12Rejected > 0 || m_fauna0cRejected > 0 || m_social0fRejected > 0)
                    {
                        Log.Warning($"[SC2-NetCore] FFI queue overflow: {m_blockPushRejected} block changes, {m_pickupPushRejected} legacy pickups, {m_pick0bRejected} 0x0B pickables, {m_cont10Rejected} 0x10 containers, {m_proj11Rejected} 0x11 projectiles, {m_combat12Rejected} 0x12 combat events, {m_fauna0cRejected} 0x0C fauna, and {m_social0fRejected} 0x0F social packets were dropped in the last 2.5s.");
                    }
                }

                // Reset on the window whether or not anything was logged, or the counters of a room
                // that momentarily lost its peers would grow forever.
                m_blockPushed = 0;
                m_blockPushRejected = 0;
                m_blockPushSuppressed = 0;
                m_blockApplied = 0;
                m_pickupPushed = 0;
                m_pickupPushRejected = 0;
                m_pickupApplied = 0;
                m_pickupMissed = 0;
                m_pickupDuplicate = 0;
                m_pick0bTx = 0;
                m_pick0bRx = 0;
                m_pick0bRejected = 0;
                m_cont10Tx = 0;
                m_cont10Rx = 0;
                m_cont10Rejected = 0;
                m_proj11Tx = 0;
                m_proj11Rx = 0;
                m_proj11Rejected = 0;
                m_combat12Tx = 0;
                m_combat12Rx = 0;
                m_combat12Rejected = 0;
                m_fauna0cTx = 0;
                m_fauna0cRx = 0;
                m_fauna0cRejected = 0;
                m_social0fTx = 0;
                m_social0fRx = 0;
                m_social0fRejected = 0;
                m_eventsTx = 0;
                m_eventsRx = 0;
            }
        }

        public void Draw(Camera camera, int drawOrder)
        {
            if (drawOrder == -10)
            {
                if (m_puppets.Count > 0)
                {
                    foreach (RemotePlayerPuppet puppet in m_puppets.Values)
                    {
                        puppet?.EnsureAppearanceRenderTargets(m_subsystemTerrain);
                    }
                }
                return;
            }

            if (camera?.GameWidget == null) return;

            BitmapFont font = m_font ?? BitmapFont.DebugFont;
            FlatBatch2D flatBatch = m_primitivesRenderer.FlatBatch(0, DepthStencilState.None, RasterizerState.CullNone, BlendState.AlphaBlend);
            FontBatch2D fontBatch = m_primitivesRenderer.FontBatch(font, 1, DepthStencilState.None, RasterizerState.CullNone, BlendState.AlphaBlend, SamplerState.LinearClamp);

            // 1. Permanent HUD Panel in Top-Left Corner (offset right of vanilla touch buttons on Android)
            bool isTouchUi = OperatingSystem.IsAndroid();
            float hudLeft = isTouchUi ? MathF.Max(148f, camera.ViewportSize.X * 0.085f) : 10f;
            float hudWidth = isTouchUi ? MathF.Min(490f, MathF.Max(360f, camera.ViewportSize.X * 0.42f)) : 500f;
            float hudRight = hudLeft + hudWidth;
            float textX = hudLeft + 8f;

            flatBatch.QueueRectangle(new Vector2(hudLeft, 10f), new Vector2(hudRight, 104f), 0f, new Color(15, 20, 28, 215));
            flatBatch.QueueRectangle(new Vector2(hudLeft, 10f), new Vector2(hudRight, 13f), 0f, new Color(45, 80, 125, 255)); // top border accent

            // HUD Line 1: Status & Room Code & Role & Nickname
            string statusStr;
            Color statusColor;
            if (!IsRoomActive)
            {
                statusStr = isTouchUi
                    ? $"[SC2] {LocalNickname} | OFFLINE (Toca MP)"
                    : $"[SC2] {LocalNickname} | OFFLINE (M: Menu | F8: LAN)";
                statusColor = Color.Gray;
            }
            else if (ConnectedPeers > 0 || NetworkStatus != 0)
            {
                string role = IsHost ? "HOST" : "CLIENTE";
                statusStr = isTouchUi
                    ? $"[SC2] {LocalNickname} | SALA: {ActiveRoomCode} ({role}) | Toca Chat"
                    : $"[SC2] {LocalNickname} | SALA: {ActiveRoomCode} ({role}) | Enter: Chat";
                statusColor = Color.LightGreen;
            }
            else
            {
                statusStr = IsHost
                    ? $"[SC2] {LocalNickname} | SALA {ActiveRoomCode} (HOST) - esperando"
                    : $"[SC2] {LocalNickname} | SALA {ActiveRoomCode} (CLIENTE) - esperando";
                statusColor = Color.Orange;
            }
            fontBatch.QueueText(statusStr, new Vector2(textX, 16f), 0f, statusColor, TextAnchor.Left, new Vector2(0.58f), Vector2.Zero, 0f);

            // HUD Line 2: Players in Room, Remote Avatars, PvP, Mode & TimeOfDayMode
            uint totalPeers = IsRoomActive ? ConnectedPeers + 1u : 1u;
            int remotesInWorld = IsRoomActive ? m_puppets.Count : 0;
            string pvpStr = IsPvpEnabled ? "ON" : "OFF";
            string modeStr = m_subsystemGameInfo?.WorldSettings?.GameMode == GameMode.Creative ? "Creative" : "Survival";
            string cycleStr = m_subsystemGameInfo?.WorldSettings != null
                ? FormatTimeOfDayModeLabel(m_subsystemGameInfo.WorldSettings.TimeOfDayMode)
                : "Normal";
            string peersStr = $"JUGADORES: {totalPeers}/8 (Remotos: {remotesInWorld}) | PvP: {pvpStr} | {modeStr} | Ciclo: {cycleStr}";
            fontBatch.QueueText(peersStr, new Vector2(textX, 38f), 0f, Color.Yellow, TextAnchor.Left, new Vector2(0.52f), Vector2.Zero, 0f);

            // HUD Line 3: Latency, Local Pos, and Nearest Friend distance
            Vector3 myPos = Vector3.Zero;
            if (m_subsystemPlayers?.PlayersData.Count > 0 && m_subsystemPlayers.PlayersData[0].ComponentPlayer?.ComponentBody != null)
            {
                myPos = m_subsystemPlayers.PlayersData[0].ComponentPlayer.ComponentBody.Position;
            }

            string friendDistStr = "Buscando amigo...";
            if (m_puppets.Count > 0)
            {
                float minDist = float.MaxValue;
                byte nearestId = 0;
                foreach (RemotePlayerPuppet p in m_puppets.Values)
                {
                    if (p.Body != null)
                    {
                        float d = Vector3.Distance(myPos, p.Body.Position);
                        if (d < minDist)
                        {
                            minDist = d;
                            nearestId = p.PlayerId;
                        }
                    }
                }
                if (minDist < float.MaxValue)
                {
                    friendDistStr = isTouchUi
                        ? $"{GetPlayerDisplayName(nearestId)}: a {minDist:F1}m (MP: Ir)"
                        : $"{GetPlayerDisplayName(nearestId)}: a {minDist:F1}m (F7 TP)";
                }
            }

            string statsStr = $"PING: {PingMs}ms | Pos: ({myPos.X:F0}, {myPos.Y:F0}, {myPos.Z:F0})";
            fontBatch.QueueText(statsStr, new Vector2(textX, 58f), 0f, Color.White, TextAnchor.Left, new Vector2(0.52f), Vector2.Zero, 0f);
            fontBatch.QueueText(friendDistStr, new Vector2(textX, 78f), 0f, Color.Cyan, TextAnchor.Left, new Vector2(0.52f), Vector2.Zero, 0f);

            // 2. Large Alert Banner on Join/Leave (Top Center)
            if (!string.IsNullOrEmpty(m_hudBannerMessage))
            {
                Vector2 viewSize = camera.ViewportSize;
                Vector2 bannerCenter = new Vector2(viewSize.X * 0.5f, 42f);
                Vector2 bannerTextSize = font.MeasureText(m_hudBannerMessage, new Vector2(0.75f), Vector2.Zero);
                Vector2 bMin = bannerCenter - new Vector2(bannerTextSize.X * 0.5f + 16f, 12f);
                Vector2 bMax = bannerCenter + new Vector2(bannerTextSize.X * 0.5f + 16f, bannerTextSize.Y + 12f);

                flatBatch.QueueRectangle(bMin, bMax, 0f, new Color(12, 18, 28, 230));
                flatBatch.QueueRectangle(new Vector2(bMin.X, bMin.Y), new Vector2(bMax.X, bMin.Y + 3f), 0f, new Color(80, 140, 210, 255));

                Color bColor = m_hudBannerMessage.Contains("CONECTADO") ? Color.LightGreen : Color.Red;
                fontBatch.QueueText(m_hudBannerMessage, bannerCenter, 0f, bColor, TextAnchor.HorizontalCenter, new Vector2(0.75f), Vector2.Zero, 0f);
            }

            // 3. 3D Floating Waypoint / Nametag Marker over each Remote Player Puppet
            foreach (RemotePlayerPuppet puppet in m_puppets.Values)
            {
                if (puppet.Body == null) continue;

                Vector3 headPos = puppet.Body.Position + new Vector3(0f, 1.95f, 0f);
                Vector3 toHead = headPos - camera.ViewPosition;

                if (Vector3.Dot(toHead, camera.ViewDirection) > 0.1f)
                {
                    Vector3 screen = camera.WorldToScreen(headPos, Matrix.Identity);
                    if (screen.Z > 0f)
                    {
                        float dist = toHead.Length();
                        string tag = $"[ {GetPlayerDisplayName(puppet.PlayerId)} — {dist:F1}m ]";
                        Vector2 tagScale = new Vector2(0.55f);
                        Vector2 tagSize = font.MeasureText(tag, tagScale, Vector2.Zero);

                        Vector2 tagCenter = new Vector2(screen.X, screen.Y - 14f);
                        Vector2 bgMin = tagCenter - new Vector2(tagSize.X * 0.5f + 8f, tagSize.Y + 4f);
                        Vector2 bgMax = tagCenter + new Vector2(tagSize.X * 0.5f + 8f, 4f);

                        // Floating badge background
                        flatBatch.QueueRectangle(bgMin, bgMax, 0f, new Color(15, 22, 32, 210));
                        flatBatch.QueueRectangle(new Vector2(bgMin.X, bgMin.Y), new Vector2(bgMax.X, bgMin.Y + 2f), 0f, new Color(0, 200, 255, 255));

                        // Downward indicator triangle pointing directly at puppet's head
                        Vector2 p1 = new Vector2(screen.X - 5f, bgMax.Y);
                        Vector2 p2 = new Vector2(screen.X + 5f, bgMax.Y);
                        Vector2 p3 = new Vector2(screen.X, screen.Y);
                        flatBatch.QueueTriangle(p1, p2, p3, 0f, new Color(0, 200, 255, 230));

                        // Nametag Text
                        fontBatch.QueueText(tag, new Vector2(tagCenter.X, bgMin.Y + 4f), 0f, Color.Cyan, TextAnchor.HorizontalCenter, tagScale, Vector2.Zero, 0f);
                    }
                }
            }

            // 4. Real-Time Chat Feed (Bottom-Left, above hotbar / vital bars, fading smoothly after 10s)
            DrawChatFeedOverlay(camera, font, flatBatch, fontBatch);

            // Flush all batches to GPU
            m_primitivesRenderer.Flush(true, int.MaxValue);
        }

        private void DrawChatFeedOverlay(Camera camera, BitmapFont font, FlatBatch2D flatBatch, FontBatch2D fontBatch)
        {
            IReadOnlyList<ChatFeedEntry> history = GetChatHistoryForHud();
            if (history == null || history.Count == 0) return;

            bool chatOpen = IsChatInputOpen;
            double now = Time.RealTime;
            int startIdx = Math.Max(0, history.Count - MaxVisibleChatLines);

            List<(string Line, Color TextColor, float Alpha)> visible = null;
            for (int i = startIdx; i < history.Count; i++)
            {
                ChatFeedEntry entry = history[i];
                double age = Math.Max(0.0, now - entry.CreatedRealTime);
                float alpha;
                if (chatOpen)
                {
                    alpha = 1f;
                }
                else if (age >= ChatDisplayDurationSeconds)
                {
                    continue;
                }
                else if (age > ChatDisplayDurationSeconds - ChatFadeWindowSeconds)
                {
                    alpha = (float)Math.Clamp((ChatDisplayDurationSeconds - age) / ChatFadeWindowSeconds, 0.0, 1.0);
                }
                else
                {
                    alpha = 1f;
                }

                string formatted = entry.IsSystem
                    ? $"[Sistema] {entry.Text}"
                    : $"[{entry.Sender}]: {entry.Text}";

                visible ??= new List<(string, Color, float)>(MaxVisibleChatLines);
                visible.Add((formatted, entry.Color, alpha));
            }

            if (visible == null || visible.Count == 0) return;

            Vector2 viewSize = camera.ViewportSize;
            Vector2 textScale = new Vector2(0.56f);
            float lineHeight = 22f;
            float baseX = 14f;
            // Position safely above bottom hotbar / health / food bars (~150px from bottom)
            float bottomY = MathF.Max(140f, viewSize.Y - 155f);

            for (int i = 0; i < visible.Count; i++)
            {
                var item = visible[i];
                int reverseIdx = visible.Count - 1 - i;
                float y = bottomY - reverseIdx * lineHeight;
                Vector2 size = font.MeasureText(item.Line, textScale, Vector2.Zero);

                byte bgAlpha = (byte)Math.Clamp((int)(165f * item.Alpha), 0, 255);
                byte fgAlpha = (byte)Math.Clamp((int)(255f * item.Alpha), 0, 255);

                flatBatch.QueueRectangle(
                    new Vector2(baseX - 6f, y - 3f),
                    new Vector2(baseX + MathF.Min(size.X + 10f, viewSize.X * 0.62f), y + lineHeight - 3f),
                    0f,
                    new Color((byte)10, (byte)15, (byte)22, bgAlpha));

                Color fg = new Color(item.TextColor.R, item.TextColor.G, item.TextColor.B, fgAlpha);
                fontBatch.QueueText(item.Line, new Vector2(baseX, y), 0f, fg, TextAnchor.Left, textScale, Vector2.Zero, 0f);
            }
        }
    }
}
