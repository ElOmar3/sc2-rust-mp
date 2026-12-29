using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Engine;
using Engine.Input;
using Game;
using GameEntitySystem;

namespace Game
{
    /// <summary>
    /// Survivalcraft 2 ModLoader entry point (SC-API 1.9.5.1 / SC 2.4).
    /// Explicitly registers SC-API hooks with ModsManager and manages UI & lifecycle.
    /// </summary>
    public class SC2NetCoreModLoader : ModLoader
    {
        private static BevelledButtonWidget s_mainMenuMpButton;
        private static BevelledButtonWidget s_mainMenuUpdateButton;
        private static SubsystemMultiplayerBridge s_activeBridge;
        private static bool s_wasMKeyDown;

        // In-game Pause menu (GameMenuDialog) injected touch buttons
        private static GameMenuDialog s_activePauseDialog;
        private static BevelledButtonWidget s_pauseMpButton;
        private static BevelledButtonWidget s_pauseChatButton;
        private static BevelledButtonWidget s_pauseTeleportButton;

        // In-game HUD touch quick-access bar (ComponentGui -> ControlsContainerWidget)
        private static ComponentGui s_activeTouchGui;
        private static StackPanelWidget s_hudTouchBar;
        private static BevelledButtonWidget s_hudMpButton;
        private static BevelledButtonWidget s_hudChatButton;
        private static BevelledButtonWidget s_hudTeleportButton;

        // Death-screen overlay ("Ir al Host") attached to ComponentPlayer.GuiWidget so it remains
        // visible & tappable while ControlsContainerWidget is hidden under DeathCamera (Android + Windows).
        private static ContainerWidget s_activeDeathGuiHost;
        private static StackPanelWidget s_deathTeleportOverlay;
        private static BevelledButtonWidget s_deathTeleportButton;

        public override void __ModInitialize()
        {
            Log.Information("[SC2-NetCore] Initializing high-performance multiplayer engine...");

            // 1. Explicitly register hooks with SC-API ModsManager FIRST
            try
            {
                ModsManager.RegisterHook("OnMainMenuScreenCreated", this);
                ModsManager.RegisterHook("OnShowDialog", this);
                ModsManager.RegisterHook("GuiUpdate", this);
                ModsManager.RegisterHook("AfterWidgetUpdate", this);
                ModsManager.RegisterHook("BeforeWidgetUpdate", this);
                ModsManager.RegisterHook("OnProjectLoaded", this);
                ModsManager.RegisterHook("OnProjectDisposed", this);
                ModsManager.RegisterHook("SubsystemUpdate", this);
                ModsManager.RegisterHook("ChangeGameTimeDelta", this);
                ModsManager.RegisterHook("UpdateDeathCameraWidget", this);
                ModsManager.RegisterHook("TerrainChangeCell", this);
                ModsManager.RegisterHook("OnProjectXmlSaved", this);
                ModsManager.RegisterHook("ChaseBehaviorScoreTarget", this);
                ModsManager.RegisterHook("OnComponentBodyExplodedStart", this);
                ModsManager.RegisterHook("OnComponentBodyExploded", this);
                ModsManager.RegisterHook("CalculateExplosionPower", this);
                ModsManager.RegisterHook("OnMinerHit", this);
                ModsManager.RegisterHook("ProcessAttackment", this);
                ModsManager.RegisterHook("OnProjectileAdded", this);
                ModsManager.RegisterHook("OnProjectileHitTerrain", this);
                ModsManager.RegisterHook("OnProjectileHitBody", this);
                ModsManager.RegisterHook("OnDispenserShoot", this);
                ModsManager.RegisterHook("OnPickableAdded", this);
                ModsManager.RegisterHook("DeadBeforeDrops", this);
                ModsManager.RegisterHook("DecideLoot", this);
                ModsManager.RegisterHook("OnPlayerSpawned", this);
                ModsManager.RegisterHook("CalculateFallDamage", this);
                ModsManager.RegisterHook("UpdateComponentBody", this);
                Log.Information("[SC2-NetCore] Registered hooks: OnMainMenuScreenCreated, OnShowDialog, GuiUpdate, AfterWidgetUpdate, OnProjectLoaded, OnProjectDisposed, SubsystemUpdate, TerrainChangeCell, OnProjectXmlSaved, ChaseBehaviorScoreTarget, OnComponentBodyExplodedStart, OnComponentBodyExploded, CalculateExplosionPower, OnMinerHit, ProcessAttackment, OnProjectileAdded, OnProjectileHitTerrain, OnProjectileHitBody, OnDispenserShoot, OnPickableAdded, DeadBeforeDrops, DecideLoot, OnPlayerSpawned, CalculateFallDamage, UpdateComponentBody.");
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] Failed to register some hooks: {ex.Message}");
            }

            // 2. Initialize native Rust core (self-extracting from SC2NetCore.scmod outside Mods/)
            try
            {
#if SC2_EXTERNAL_REFS
                NativeBridge.RegisterModEntity(this.Entity);
#endif
                if (NativeBridge.TryInitializeNativeCore(out string nativeErr))
                {
                    Log.Information("[SC2-NetCore] Native Rust core initialized successfully.");
                }
                else
                {
                    Log.Error($"[SC2-NetCore] Native Rust core failed to initialize: {nativeErr}");
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[SC2-NetCore] Native core startup error: {ex.Message}");
            }

            // 3. Eagerly load/create local player profile (sc2_profile.json) on writable platform path
            try
            {
                SubsystemMultiplayerBridge.EnsureLocalProfileLoaded();
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] Local profile startup notice: {ex.Message}");
            }

            // 4. Non-blocking startup update check (5s timeout, completely silent when offline)
            try
            {
                SC2AutoUpdater.StartBackgroundCheck();
            }
            catch { }
        }

        public override void OnMainMenuScreenCreated(MainMenuScreen mainMenuScreen, StackPanelWidget leftBottomBar, StackPanelWidget rightBottomBar)
        {
            try
            {
                s_mainMenuMpButton = new BevelledButtonWidget
                {
                    Text = "Multijugador",
                    Size = OperatingSystem.IsAndroid() ? new Vector2(176f, 48f) : new Vector2(160f, 40f),
                    Margin = new Vector2(4f, 0f)
                };

                s_mainMenuUpdateButton = new BevelledButtonWidget
                {
                    Text = "Nueva version",
                    Size = OperatingSystem.IsAndroid() ? new Vector2(176f, 48f) : new Vector2(164f, 40f),
                    Margin = new Vector2(4f, 0f),
                    CenterColor = new Color(24, 128, 175, 235),
                    BevelColor = new Color(80, 215, 255, 255),
                    Color = Color.White,
                    FontScale = 0.84f,
                    ClampToBounds = true,
                    IsVisible = false
                };

                if (leftBottomBar != null)
                {
                    leftBottomBar.Children.Add(s_mainMenuMpButton);
                    leftBottomBar.Children.Add(s_mainMenuUpdateButton);
                    Log.Information("[SC2-NetCore] Added 'Multijugador' button and discreet update indicator to MainMenuScreen leftBottomBar.");
                }
                else if (rightBottomBar != null)
                {
                    rightBottomBar.Children.Add(s_mainMenuMpButton);
                    rightBottomBar.Children.Add(s_mainMenuUpdateButton);
                    Log.Information("[SC2-NetCore] Added 'Multijugador' button and discreet update indicator to MainMenuScreen rightBottomBar.");
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] Failed to add main menu button: {ex.Message}");
            }
        }

        public override void OnShowDialog(ref ContainerWidget parentWidget, ref Dialog dialog)
        {
            if (dialog is GameMenuDialog gameMenu)
            {
                TryAttachPauseMenuButtons(gameMenu);
            }
        }

        private static void TryAttachPauseMenuButtons(GameMenuDialog gameMenu)
        {
            if (gameMenu == null || ReferenceEquals(s_activePauseDialog, gameMenu)) return;
            try
            {
                ButtonWidget resumeBtn = gameMenu.Children.Find<ButtonWidget>("Resume", false);
                ContainerWidget buttonsRow = resumeBtn?.ParentWidget;
                ContainerWidget buttonsHost = buttonsRow?.ParentWidget;
                if (buttonsHost == null) return;

                var mpRow = new StackPanelWidget
                {
                    Direction = LayoutDirection.Horizontal,
                    HorizontalAlignment = WidgetAlignment.Center,
                    Margin = new Vector2(0f, 8f)
                };

                s_pauseMpButton = new BevelledButtonWidget
                {
                    Text = "Multijugador",
                    Size = new Vector2(168f, 52f),
                    Margin = new Vector2(6f, 0f)
                };
                mpRow.Children.Add(s_pauseMpButton);

                s_pauseChatButton = new BevelledButtonWidget
                {
                    Text = "Chat",
                    Size = new Vector2(124f, 52f),
                    Margin = new Vector2(6f, 0f),
                    IsVisible = SubsystemMultiplayerBridge.IsRoomActive
                };
                mpRow.Children.Add(s_pauseChatButton);

                s_pauseTeleportButton = new BevelledButtonWidget
                {
                    Text = "Ir al Host",
                    Size = new Vector2(148f, 52f),
                    Margin = new Vector2(6f, 0f),
                    IsVisible = SubsystemMultiplayerBridge.IsRoomActive
                };
                mpRow.Children.Add(s_pauseTeleportButton);

                buttonsHost.Children.Add(mpRow);
                s_activePauseDialog = gameMenu;
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] Failed to attach pause menu touch buttons: {ex.Message}");
            }
        }

        public override void GuiUpdate(ComponentGui componentGui)
        {
            if (componentGui?.ControlsContainerWidget == null) return;
            try
            {
                if (!ReferenceEquals(s_activeTouchGui, componentGui) || s_hudTouchBar == null || s_hudTouchBar.ParentWidget != componentGui.ControlsContainerWidget)
                {
                    s_hudTouchBar = new StackPanelWidget
                    {
                        Name = "SC2NetCoreTouchBar",
                        Direction = LayoutDirection.Horizontal,
                        HorizontalAlignment = WidgetAlignment.Center,
                        VerticalAlignment = WidgetAlignment.Near,
                        Margin = new Vector2(0f, 6f)
                    };

                    s_hudMpButton = new BevelledButtonWidget
                    {
                        Text = "MP",
                        Size = new Vector2(84f, 44f),
                        Margin = new Vector2(4f, 0f)
                    };
                    s_hudTouchBar.Children.Add(s_hudMpButton);

                    s_hudChatButton = new BevelledButtonWidget
                    {
                        Text = "Chat",
                        Size = new Vector2(88f, 44f),
                        Margin = new Vector2(4f, 0f)
                    };
                    s_hudTouchBar.Children.Add(s_hudChatButton);

                    s_hudTeleportButton = new BevelledButtonWidget
                    {
                        Text = "Ir al Host",
                        Size = new Vector2(138f, 44f),
                        Margin = new Vector2(4f, 0f),
                        FontScale = 0.88f,
                        ClampToBounds = true
                    };
                    s_hudTouchBar.Children.Add(s_hudTeleportButton);

                    componentGui.ControlsContainerWidget.Children.Add(s_hudTouchBar);
                    s_activeTouchGui = componentGui;
                }

                bool roomActive = SubsystemMultiplayerBridge.IsRoomActive;
                bool isClientInRoom = roomActive && !SubsystemMultiplayerBridge.IsHost;
                bool highlightRespawnTp = SubsystemMultiplayerBridge.ShouldHighlightPostRespawnTeleport;
                bool isTouchMode = OperatingSystem.IsAndroid() || componentGui.ShowTouchWidget;

                bool showTouchBar = (isTouchMode || highlightRespawnTp)
                    && componentGui.ModalPanelWidget == null
                    && DialogsManager.Dialogs.Count == 0;
                s_hudTouchBar.IsVisible = showTouchBar;

                if (showTouchBar)
                {
                    s_hudMpButton.IsVisible = isTouchMode;
                    s_hudChatButton.IsVisible = isTouchMode && roomActive;
                    s_hudTeleportButton.IsVisible = isClientInRoom && (isTouchMode || highlightRespawnTp);

                    if (highlightRespawnTp)
                    {
                        s_hudTeleportButton.CenterColor = new Color(34, 150, 195, 240);
                        s_hudTeleportButton.BevelColor = new Color(90, 220, 255, 255);
                        s_hudTeleportButton.Color = Color.White;
                    }
                    else
                    {
                        s_hudTeleportButton.CenterColor = new Color(64, 64, 64, 200);
                        s_hudTeleportButton.BevelColor = new Color(128, 128, 128, 220);
                        s_hudTeleportButton.Color = Color.White;
                    }

                    if (s_hudMpButton.IsVisible && s_hudMpButton.IsClicked)
                    {
                        MultiplayerMenuDialog.Open();
                    }
                    else if (s_hudChatButton.IsVisible && s_hudChatButton.IsClicked)
                    {
                        SubsystemMultiplayerBridge.OpenChatInputDialog();
                    }
                    else if (s_hudTeleportButton.IsVisible && s_hudTeleportButton.IsClicked)
                    {
                        SubsystemMultiplayerBridge.TryTeleportLocalPlayerToFriendOrHost(out _);
                    }
                }

                // Death-screen "Ir al Host" overlay (attached directly to GuiWidget because
                // ControlsContainerWidget is hidden while DeathCamera is active).
                ComponentPlayer lp = componentGui.m_componentPlayer;
                ContainerWidget guiHost = lp?.GuiWidget;
                if (guiHost != null)
                {
                    if (!ReferenceEquals(s_activeDeathGuiHost, guiHost)
                        || s_deathTeleportOverlay == null
                        || s_deathTeleportOverlay.ParentWidget != guiHost)
                    {
                        s_deathTeleportOverlay = new StackPanelWidget
                        {
                            Name = "SC2NetCoreDeathTeleportOverlay",
                            Direction = LayoutDirection.Horizontal,
                            HorizontalAlignment = WidgetAlignment.Center,
                            VerticalAlignment = WidgetAlignment.Far,
                            Margin = new Vector2(0f, 72f)
                        };

                        s_deathTeleportButton = new BevelledButtonWidget
                        {
                            Text = "Ir al Host",
                            Size = new Vector2(228f, 54f),
                            CenterColor = new Color(28, 138, 185, 240),
                            BevelColor = new Color(85, 215, 255, 255),
                            Color = Color.White,
                            ClampToBounds = true
                        };
                        s_deathTeleportOverlay.Children.Add(s_deathTeleportButton);
                        guiHost.Children.Add(s_deathTeleportOverlay);
                        s_activeDeathGuiHost = guiHost;
                    }

                    bool isLocalDead = lp.ComponentHealth != null && lp.ComponentHealth.Health <= 0f;
                    bool showDeathTp = isClientInRoom && isLocalDead && DialogsManager.Dialogs.Count == 0;
                    s_deathTeleportOverlay.IsVisible = showDeathTp;

                    if (showDeathTp && s_deathTeleportButton != null && s_deathTeleportButton.IsClicked)
                    {
                        SubsystemMultiplayerBridge.RequestTeleportToHostOnRespawn();
                    }
                }
            }
            catch { }
        }

        public override void UpdateDeathCameraWidget(PlayerData playerData, ref bool disableVanillaTapToRespawnAction, ref bool respawn)
        {
            if (SubsystemMultiplayerBridge.IsPendingRespawnTeleportToHost
                && SubsystemMultiplayerBridge.IsRoomActive
                && !SubsystemMultiplayerBridge.IsHost)
            {
                respawn = true;
            }
        }

        public override void AfterWidgetUpdate(Widget widget)
        {
            if (widget is MainMenuScreen)
            {
                SC2AutoUpdater.TickUi();

                if (s_mainMenuUpdateButton != null)
                {
                    bool showUpdate = SC2AutoUpdater.IsUpdateAvailable || SC2AutoUpdater.IsRestartRequired;
                    s_mainMenuUpdateButton.IsVisible = showUpdate;
                    if (showUpdate)
                    {
                        string ver = SC2AutoUpdater.AvailableVersionText;
                        s_mainMenuUpdateButton.Text = SC2AutoUpdater.IsRestartRequired
                            ? (SC2AutoUpdater.IsPendingWindowsApply ? "Reiniciar y aplicar" : "Reiniciar mod")
                            : $"Nueva v{ver}";
                    }
                }

                if (s_mainMenuMpButton != null && s_mainMenuMpButton.IsClicked)
                {
                    Log.Information("[SC2-NetCore] Multiplayer button clicked on Main Menu! Opening dialog...");
                    MultiplayerMenuDialog.Open();
                }
                else if (s_mainMenuUpdateButton != null && s_mainMenuUpdateButton.IsVisible && s_mainMenuUpdateButton.IsClicked)
                {
                    SC2AutoUpdater.OpenUpdatePromptDialog();
                }
                else if (IsMPressEdge())
                {
                    Log.Information("[SC2-NetCore] Key 'M' detected on Main Menu! Opening dialog...");
                    MultiplayerMenuDialog.Open();
                }
            }
            else if (widget is GameMenuDialog gameMenu)
            {
                if (!ReferenceEquals(s_activePauseDialog, gameMenu))
                {
                    TryAttachPauseMenuButtons(gameMenu);
                }

                if (ReferenceEquals(s_activePauseDialog, gameMenu))
                {
                    bool roomActive = SubsystemMultiplayerBridge.IsRoomActive;
                    if (s_pauseChatButton != null) s_pauseChatButton.IsVisible = roomActive;
                    if (s_pauseTeleportButton != null) s_pauseTeleportButton.IsVisible = roomActive;

                    if (s_pauseMpButton != null && s_pauseMpButton.IsClicked)
                    {
                        DialogsManager.HideDialog(gameMenu);
                        MultiplayerMenuDialog.Open();
                    }
                    else if (roomActive && s_pauseChatButton != null && s_pauseChatButton.IsClicked)
                    {
                        DialogsManager.HideDialog(gameMenu);
                        SubsystemMultiplayerBridge.OpenChatInputDialog();
                    }
                    else if (roomActive && s_pauseTeleportButton != null && s_pauseTeleportButton.IsClicked)
                    {
                        DialogsManager.HideDialog(gameMenu);
                        SubsystemMultiplayerBridge.TryTeleportLocalPlayerToFriendOrHost(out _);
                    }
                }
            }
        }

        public override void OnProjectLoaded(Project project)
        {
            Log.Information("[SC2-NetCore] World project loaded! Attaching SubsystemMultiplayerBridge...");

            // Shut the terrain-emission gate for this fresh world before anything else: the procedural
            // generator and chunk light propagation are about to fire TerrainChangeCell thousands of
            // times, and none of it is a player edit worth putting on the wire.
            SubsystemMultiplayerBridge.ResetGameplayGate();

            try
            {
                s_activeBridge = project.FindSubsystem<SubsystemMultiplayerBridge>(false);
                if (s_activeBridge == null)
                {
                    s_activeBridge = new SubsystemMultiplayerBridge
                    {
                        m_project = project
                    };
                    project.Subsystems.Add(s_activeBridge);
                    s_activeBridge.Load(new TemplatesDatabase.ValuesDictionary());

                    var update = project.FindSubsystem<SubsystemUpdate>(false);
                    if (update != null)
                    {
                        update.AddUpdateable(s_activeBridge);
                        Log.Information("[SC2-NetCore] SubsystemMultiplayerBridge attached to SubsystemUpdate successfully!");
                    }

                    var drawing = project.FindSubsystem<SubsystemDrawing>(false);
                    if (drawing != null)
                    {
                        drawing.AddDrawable(s_activeBridge);
                        Log.Information("[SC2-NetCore] SubsystemMultiplayerBridge attached to SubsystemDrawing successfully!");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[SC2-NetCore] Error attaching SubsystemMultiplayerBridge: {ex}");
            }
        }

        public override void OnProjectDisposed()
        {
            Log.Information("[SC2-NetCore] World project disposed.");
            s_activeTouchGui = null;
            s_hudTouchBar = null;
            s_hudMpButton = null;
            s_hudChatButton = null;
            s_hudTeleportButton = null;
            s_activeDeathGuiHost = null;
            s_deathTeleportOverlay = null;
            s_deathTeleportButton = null;
            s_activePauseDialog = null;
            s_pauseMpButton = null;
            s_pauseChatButton = null;
            s_pauseTeleportButton = null;
            if (s_activeBridge != null)
            {
                try
                {
                    s_activeBridge.Dispose();
                }
                catch { }
                s_activeBridge = null;
            }
        }

        // Game.SubsystemUpdate.Update invokes BOTH SubsystemUpdate overloads on every registered loader,
        // so only this one may consume the hotkeys. The second overload used to run the same polling a
        // second time in the very same frame.
        public override void SubsystemUpdate(SubsystemUpdate subsystemUpdate, float dt)
        {
            SC2AutoUpdater.TickUi();
            CheckHotkeys();

            // This hook fires after SubsystemUpdate has finished walking m_sortedUpdateables, which is
            // the only point in the frame guaranteed to be downstream of SubsystemWeather.Update and
            // of the SubsystemSky/SubsystemSeasons updates that solve the celestial matrix. Writing the
            // Host's clock, season position and weather here means the frame's draw already uses them.
            s_activeBridge?.TickMultiplayerSleepControl();
            s_activeBridge?.ApplyClientSkyOverride();
            s_activeBridge?.ApplyClientWeatherOverride();
            s_activeBridge?.TickWorldSimAuthority(dt);
            s_activeBridge?.EnsureClientGathererControl();
            s_activeBridge?.EnsureClientFurnacesParked();
        }

        public override void ChangeGameTimeDelta(SubsystemTime subsystemTime, ref float dt)
        {
            s_activeBridge?.OnChangeGameTimeDelta(subsystemTime, ref dt);
        }

        public override void OnComponentBodyExplodedStart(ComponentBody componentBody, Vector3 explosionCenter, float explosionPressure, ref float shakeStrength)
        {
            s_activeBridge?.OnBodyExplodedStart(componentBody, explosionCenter, explosionPressure, ref shakeStrength);
        }

        public override void OnComponentBodyExploded(ComponentBody componentBody, ref Injury explosionInjury, ref Vector3 impulse, ref bool setOnFire, ref float fluctuation)
        {
            s_activeBridge?.OnCombatBodyExploded(componentBody, ref explosionInjury, ref impulse, ref setOnFire);
        }

        public override void CalculateExplosionPower(SubsystemExplosions subsystemExplosions, ref float explosionPower)
        {
            s_activeBridge?.OnCalculateExplosionPower(subsystemExplosions, ref explosionPower);
        }

        public override void OnMinerHit(ComponentMiner miner, ComponentBody componentBody, Vector3 hitPoint, Vector3 hitDirection, ref float attackPower, ref float playerProbability, ref float creatureProbability, out bool hitted)
        {
            hitted = false;
            s_activeBridge?.OnCombatMinerHit(miner, componentBody, hitPoint, hitDirection, ref attackPower, ref playerProbability, ref creatureProbability);
        }

        public override void ProcessAttackment(Attackment attackment)
        {
            s_activeBridge?.OnCombatProcessAttackment(attackment);
        }

        public override void OnProjectileAdded(SubsystemProjectiles subsystemProjectiles, ref Projectile projectile, TemplatesDatabase.ValuesDictionary loadValuesDictionary)
        {
            if (loadValuesDictionary == null)
            {
                s_activeBridge?.OnAuthoritativeProjectileAdded(projectile);
            }
        }

        public override void OnProjectileHitTerrain(Projectile projectile, TerrainRaycastResult terrainRaycastResult, ref bool triggerBlocksBehavior, ref bool destroyCell, ref float impactSoundLoudness, ref bool projectileGetStuck, ref Vector3 velocityAfterHit, ref Vector3 angularVelocityAfterHit)
        {
            s_activeBridge?.OnProjectileHitTerrainHook(projectile, ref triggerBlocksBehavior, ref destroyCell, ref projectileGetStuck);
        }

        public override void OnProjectileHitBody(Projectile projectile, BodyRaycastResult bodyRaycastResult, ref Attackment attackment, ref Vector3 velocityAfterAttack, ref Vector3 angularVelocityAfterAttack, ref bool ignoreBody)
        {
            s_activeBridge?.OnCombatProjectileHitBody(projectile, bodyRaycastResult, ref attackment, ref ignoreBody);
        }

        public override void OnDispenserShoot(ComponentDispenser componentDispenser, ref Projectile projectile, ref bool canDispensePickable, ref int removeSlotCount)
        {
            s_activeBridge?.OnDispenserShootHook(ref projectile, ref canDispensePickable, ref removeSlotCount);
        }

        public override void DeadBeforeDrops(ComponentHealth componentHealth, ref KillParticleSystem killParticleSystem, ref bool dropAllItems)
        {
            s_activeBridge?.OnCombatDeadBeforeDrops(componentHealth, ref dropAllItems);
        }

        public override void DecideLoot(ComponentLoot componentLoot, List<BlockDropValue> dropValues)
        {
            if (dropValues != null && SubsystemMultiplayerBridge.IsClientCreaturePuppet(componentLoot?.Entity))
            {
                dropValues.Clear();
            }
        }

        public override bool OnPlayerSpawned(PlayerData.SpawnMode spawnMode, ComponentPlayer componentPlayer, Vector3 position)
        {
            s_activeBridge?.OnCombatPlayerSpawned(spawnMode, componentPlayer, position);
            return false;
        }

        public override void CalculateFallDamage(ComponentHealth componentHealth, ref float fallDamage)
        {
            s_activeBridge?.OnCombatCalculateFallDamage(componentHealth, ref fallDamage);
        }

        public override void UpdateComponentBody(ComponentBody componentBody, float dt, bool skippedByOtherMods, out bool skipVanilla)
        {
            RemotePlayerPuppet.HandleUpdateComponentBody(componentBody, out skipVanilla);
            if (!skipVanilla)
            {
                SubsystemMultiplayerBridge.HandleClientCreatureUpdateComponentBody(componentBody, out skipVanilla);
            }
        }

        public override void OnPickableAdded(SubsystemPickables subsystemPickables, ref Pickable pickable, TemplatesDatabase.ValuesDictionary loadValuesDictionary)
        {
            if (loadValuesDictionary == null && pickable != null)
            {
                s_activeBridge?.OnLocalPickableAdded(pickable);
            }
        }

        public override void TerrainChangeCell(SubsystemTerrain subsystemTerrain, int x, int y, int z, int value, out bool skip)
        {
            // Never set skip: this hook is the engine's notification, not a veto, and the cell write
            // below it has to happen whether or not the change is worth a packet. The bridge decides
            // the rest - pin the drop this break just spawned, drop the write if it is one we are
            // replaying for a peer, drop it if the cell already says the same thing.
            skip = false;
            s_activeBridge?.ReportTerrainChange(x, y, z, value);
        }

        /// <summary>
        /// ComponentChaseBehavior.ScoreTarget writes its result into a display-class field, hands that
        /// field to this hook by reference and only then returns it, so zeroing the score here is the
        /// engine's own way of saying "not game meat". A hunter that bumped into a puppet calls
        /// Attack() directly and skips the category mask, which is why the avatar is also filtered by
        /// identity and not only by the zeroed CreatureCategory.
        /// </summary>
        public override void ChaseBehaviorScoreTarget(ComponentChaseBehavior componentChaseBehavior, ComponentCreature componentCreature, ref float score)
        {
            if (s_activeBridge != null)
            {
                s_activeBridge.OnChaseBehaviorScoreTarget(componentChaseBehavior, componentCreature, ref score);
            }
            else if (score > 0f && RemotePlayerPuppet.IsPuppet(componentCreature?.Entity))
            {
                score = 0f;
            }
        }

        /// <summary>
        /// Network puppets are RAM-only. GameManager.InternalSaveProject fires ProjectXmlSave on an
        /// empty XElement and only then serializes, so OnProjectXmlSaved is the last hook that still
        /// sees the saved entity nodes before Project.xml is written.
        /// </summary>
        public override void OnProjectXmlSaved(XElement projectXml)
        {
            s_activeBridge?.FlushVoxelDbToDisk();
            s_activeBridge?.FlushHostPersistedPlayers(force: true);

            XElement entities = projectXml.Element("Entities");
            if (entities == null) return;

            List<XElement> puppets = entities.Elements("Entity")
                .Where(e => (string)e.Attribute("Name") == RemotePlayerPuppet.TemplateName)
                .ToList();

            foreach (XElement puppet in puppets) puppet.Remove();

            if (puppets.Count > 0)
            {
                Log.Information($"[SC2-NetCore] Stripped {puppets.Count} ephemeral RemotePlayerPuppet entit{((puppets.Count == 1) ? "y" : "ies")} from the world save.");
            }
        }

        private void CheckHotkeys()
        {
            // F8/F9/F10 stay in SubsystemMultiplayerBridge, which also flips IsHost and answers on the
            // player HUD; polling them here too registered a second room per press.
            if (IsMPressEdge())
            {
                Log.Information("[SC2-NetCore] Key 'M' detected via ModLoader.SubsystemUpdate! Opening dialog...");
                MultiplayerMenuDialog.Open();
            }
        }

        /// <summary>
        /// Rising edge of the 'M' key. Keyboard.IsKeyDownOnce is frame-latched and re-fires on OS
        /// auto-repeat, so a held key kept reopening the menu.
        /// </summary>
        private static bool IsMPressEdge()
        {
            if (!Window.IsActive)
            {
                s_wasMKeyDown = false;
                return false;
            }
            bool isDown = Keyboard.IsKeyDown(Key.M);
            bool pressed = isDown && !s_wasMKeyDown;
            s_wasMKeyDown = isDown;
            if (!pressed) return false;

            // Never pop open MultiplayerMenuDialog while typing into any TextBoxWidget (chat,
            // nickname, room code, signs) or while another modal dialog is active.
            if (TextBoxWidget.FocusedTextBox != null || DialogsManager.Dialogs.Count > 0)
            {
                return false;
            }
            return true;
        }
    }
}
