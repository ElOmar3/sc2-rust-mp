using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Engine;
using Engine.Graphics;
using Engine.Input;
using Engine.Media;
using GameEntitySystem;
using TemplatesDatabase;

namespace Game
{
    public sealed class RemotePlayerAppearance
    {
        public PlayerClass PlayerClass = PlayerClass.Male;
        public string SkinName = "$Male1";
        public bool IsCustomSkin;
        public uint SkinHash;
        public List<(byte SlotStableId, int BlockValue)> Clothing = new();
    }

    public class RemotePlayerPuppet
    {
        /// <summary>
        /// Mod-declared entity template (RemotePlayerPuppet.xdb). It inherits the vanilla MalePlayer
        /// template and adds the "Factors" component, which ComponentHealth.Load demands whenever the
        /// entity resolves its creature through the ComponentCreature branch instead of ComponentPlayer.
        /// </summary>
        public const string TemplateName = "RemotePlayerPuppet";

        public byte PlayerId { get; }
        public Entity Entity { get; }
        public ComponentBody Body { get; }
        public ComponentCreatureModel Model { get; }
        public ComponentOuterClothingModel OuterClothingModel { get; }
        public ComponentMiner Miner { get; }
        public ComponentCreature Creature { get; }
        public ComponentHealth Health { get; }
        public ComponentOnFire OnFire { get; }

        // Authoritative Phase 12.3 vital state replicated via Packet 0x12.
        public bool IsDead { get; set; }
        public float RemoteHealth { get; set; } = 1f;
        public bool RemoteIsOnFire { get; set; }

        // Phase 15.4: Remote player appearance (gender, vanilla/custom skin, inner+outer clothing).
        private PlayerClass m_appliedPlayerClass = PlayerClass.Male;
        private RemotePlayerAppearance m_appearance;
        private byte[] m_customSkinPngBytes;
        private uint m_customSkinPngHash;
        private Texture2D m_customSkinTexture;
        private uint m_customSkinTextureHash;
        private RenderTarget2D m_innerClothedRt;
        private RenderTarget2D m_outerClothedRt;
        private PrimitivesRenderer2D m_clothingRenderer;
        private bool m_appearanceDirty;
        private Action m_deviceResetHandler;

        /// <summary>
        /// Every puppet entity this process created. Predator AI resolves a candidate through
        /// ComponentChaseBehavior.ScoreTarget with nothing but a ComponentCreature in hand, and
        /// ModLoader.UpdateComponentBody resolves the puppet in O(1) to drive kinematic immersion
        /// splashes while skipping vanilla gravity/collision.
        /// </summary>
        private static readonly Dictionary<Entity, RemotePlayerPuppet> s_livePuppets = new();

        public static bool IsPuppet(Entity entity)
        {
            return entity != null && s_livePuppets.ContainsKey(entity);
        }

        // Remote pitch arrives unfiltered once per packet; the head is lerped with the same factor
        // as the body so it never snaps ahead of the avatar it belongs to.
        private float m_smoothedPitch;

        // Kinematic velocity derived from frame-to-frame puppet displacement (used for water/magma
        // splash audio without enabling vanilla ComponentBody gravity or collision integration).
        public Vector3 KinematicVelocity { get; private set; }
        public float FluidSplashCooldown;
        public float SwimSplashCooldown;

        // Remote puppet footstep audio tracking (Phase 11, driven by SubsystemMultiplayerBridge.Events.cs).
        public float FootstepDistance;
        public float FootstepCooldown;
        public bool WasGrounded = true;

        public RemotePlayerPuppet(
            byte playerId,
            Entity entity,
            ComponentBody body,
            ComponentCreatureModel model,
            ComponentOuterClothingModel outerClothingModel,
            ComponentMiner miner,
            ComponentCreature creature,
            ComponentHealth health,
            ComponentOnFire onFire)
        {
            PlayerId = playerId;
            Entity = entity;
            Body = body;
            Model = model;
            OuterClothingModel = outerClothingModel;
            Miner = miner;
            Creature = creature;
            Health = health;
            OnFire = onFire;

            m_deviceResetHandler = () => { m_appearanceDirty = true; };
            try { Display.DeviceReset += m_deviceResetHandler; } catch { }
        }

        public void SetAppearance(RemotePlayerAppearance appearance)
        {
            if (appearance == null) return;
            m_appearance = appearance;
            m_appearanceDirty = true;
        }

        public void SetCustomSkinPng(uint skinHash, byte[] pngBytes)
        {
            if (skinHash == 0 || pngBytes == null || pngBytes.Length == 0) return;
            if (m_customSkinPngHash == skinHash && m_customSkinPngBytes != null && m_customSkinPngBytes.Length == pngBytes.Length)
            {
                return;
            }
            m_customSkinPngBytes = pngBytes;
            m_customSkinPngHash = skinHash;
            m_appearanceDirty = true;
        }

        public void EnsureAppearanceRenderTargets(SubsystemTerrain subsystemTerrain)
        {
            if (!m_appearanceDirty || m_appearance == null || Model == null) return;
            m_appearanceDirty = false;

            try
            {
                // 1. Switch 3D body + outer clothing models if gender (PlayerClass) changed.
                PlayerClass desiredClass = m_appearance.PlayerClass;
                if (desiredClass != m_appliedPlayerClass)
                {
                    try
                    {
                        Model playerModel = CharacterSkinsManager.GetPlayerModel(desiredClass);
                        if (playerModel != null)
                        {
                            Model.SetModel(playerModel);
                        }
                        Model outerModel = CharacterSkinsManager.GetOuterClothingModel(desiredClass);
                        if (outerModel != null && OuterClothingModel != null)
                        {
                            OuterClothingModel.SetModel(outerModel);
                        }
                        m_appliedPlayerClass = desiredClass;
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[SC2-NetCore] Notice switching puppet {PlayerId} PlayerClass to {desiredClass}: {ex.Message}");
                    }
                }

                // 2. Resolve base skin Texture2D (custom PNG bytes -> built-in -> PlayerClass fallback).
                Texture2D baseSkinTex = null;
                if (m_appearance.IsCustomSkin
                    && m_appearance.SkinHash != 0
                    && m_customSkinPngBytes != null
                    && m_customSkinPngHash == m_appearance.SkinHash)
                {
                    if (m_customSkinTexture != null && m_customSkinTextureHash == m_appearance.SkinHash)
                    {
                        baseSkinTex = m_customSkinTexture;
                    }
                    else
                    {
                        try
                        {
                            using MemoryStream ms = new(m_customSkinPngBytes);
                            Image img = Image.Load(ms);
                            if (img != null
                                && img.Width > 0 && img.Height > 0
                                && img.Width <= 512 && img.Height <= 512
                                && MathUtils.IsPowerOf2(img.Width) && MathUtils.IsPowerOf2(img.Height))
                            {
                                ms.Position = 0;
                                Texture2D loaded = Texture2D.Load(ms, false, 1);
                                if (loaded != null)
                                {
                                    Utilities.Dispose(ref m_customSkinTexture);
                                    m_customSkinTexture = loaded;
                                    m_customSkinTextureHash = m_appearance.SkinHash;
                                    baseSkinTex = loaded;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Warning($"[SC2-NetCore] Notice decoding custom skin for puppet {PlayerId}: {ex.Message}");
                        }
                    }
                }

                if (baseSkinTex == null && !string.IsNullOrEmpty(m_appearance.SkinName) && CharacterSkinsManager.IsBuiltIn(m_appearance.SkinName))
                {
                    try
                    {
                        baseSkinTex = CharacterSkinsManager.LoadTexture(m_appearance.SkinName);
                    }
                    catch { }
                }

                if (baseSkinTex == null)
                {
                    string fallbackSkin = desiredClass == PlayerClass.Female ? "$Female1" : "$Male1";
                    try
                    {
                        baseSkinTex = CharacterSkinsManager.LoadTexture(fallbackSkin);
                    }
                    catch
                    {
                        baseSkinTex = ContentManager.Get<Texture2D>("Textures/Creatures/HumanMale1");
                    }
                }

                if (baseSkinTex == null) return;

                // 3. Allocate/resize inner + outer RenderTarget2D to match base skin resolution.
                int rtW = Math.Clamp(baseSkinTex.Width, 32, 512);
                int rtH = Math.Clamp(baseSkinTex.Height, 16, 512);
                if (m_innerClothedRt == null || m_innerClothedRt.Width != rtW || m_innerClothedRt.Height != rtH)
                {
                    Utilities.Dispose(ref m_innerClothedRt);
                    m_innerClothedRt = new RenderTarget2D(rtW, rtH, 1, ColorFormat.Rgba8888, DepthFormat.None);
                }
                if (m_outerClothedRt == null || m_outerClothedRt.Width != rtW || m_outerClothedRt.Height != rtH)
                {
                    Utilities.Dispose(ref m_outerClothedRt);
                    m_outerClothedRt = new RenderTarget2D(rtW, rtH, 1, ColorFormat.Rgba8888, DepthFormat.None);
                }

                m_clothingRenderer ??= new PrimitivesRenderer2D();

                // 4. Composite base skin + inner clothing -> m_innerClothedRt and outer clothing -> m_outerClothedRt
                //    (mirroring ComponentClothing.UpdateRenderTargets while safely avoiding null ComponentClothing).
                Rectangle savedScissor = Display.ScissorRectangle;
                RenderTarget2D savedTarget = Display.RenderTarget;
                bool hasOuter = false;
                try
                {
                    // Inner pass
                    Display.RenderTarget = m_innerClothedRt;
                    Display.Clear(new Vector4(Color.Transparent));
                    int layer = 0;
                    TexturedBatch2D skinBatch = m_clothingRenderer.TexturedBatch(
                        baseSkinTex, false, layer++, DepthStencilState.None, null, BlendState.NonPremultiplied, SamplerState.PointClamp);
                    skinBatch.QueueQuad(Vector2.Zero, new Vector2(rtW, rtH), 0f, Vector2.Zero, Vector2.One, Color.White);

                    Block[] blocks = BlocksManager.Blocks;
                    if (m_appearance.Clothing != null && m_appearance.Clothing.Count > 0 && blocks != null)
                    {
                        // Inner order: Head (0), Torso (1), Feet (3), Legs (2) matching ComponentClothing.m_innerSlotsOrder
                        byte[] innerOrder = new byte[] { 0, 1, 3, 2 };
                        for (int oi = 0; oi < innerOrder.Length; oi++)
                        {
                            byte slotId = innerOrder[oi];
                            for (int i = 0; i < m_appearance.Clothing.Count; i++)
                            {
                                var item = m_appearance.Clothing[i];
                                if (item.SlotStableId != slotId) continue;
                                int contents = Terrain.ExtractContents(item.BlockValue);
                                if (contents <= 0 || contents >= blocks.Length) continue;
                                ClothingData cd = blocks[contents].GetClothingData(item.BlockValue);
                                if (cd == null || cd.IsOuter) continue;
                                Texture2D cTex = cd.Texture;
                                if (cTex == null && !string.IsNullOrEmpty(cd._textureName))
                                {
                                    cTex = ContentManager.Get<Texture2D>(cd._textureName);
                                    cd.Texture = cTex;
                                }
                                if (cTex == null) continue;
                                int data = Terrain.ExtractData(item.BlockValue);
                                Color tint = SubsystemPalette.GetFabricColor(subsystemTerrain, ClothingBlock.GetClothingColor(data));
                                TexturedBatch2D batch = m_clothingRenderer.TexturedBatch(
                                    cTex, false, layer++, DepthStencilState.None, null, BlendState.NonPremultiplied, SamplerState.PointClamp);
                                batch.QueueQuad(Vector2.Zero, new Vector2(rtW, rtH), 0f, Vector2.Zero, Vector2.One, tint);
                            }
                        }
                    }
                    m_clothingRenderer.Flush(true, int.MaxValue);

                    // Outer pass
                    Display.RenderTarget = m_outerClothedRt;
                    Display.Clear(new Vector4(Color.Transparent));
                    layer = 0;
                    if (m_appearance.Clothing != null && m_appearance.Clothing.Count > 0 && blocks != null)
                    {
                        // Outer order: Head (0), Torso (1), Legs (2), Feet (3)
                        for (byte slotId = 0; slotId < 4; slotId++)
                        {
                            for (int i = 0; i < m_appearance.Clothing.Count; i++)
                            {
                                var item = m_appearance.Clothing[i];
                                if (item.SlotStableId != slotId) continue;
                                int contents = Terrain.ExtractContents(item.BlockValue);
                                if (contents <= 0 || contents >= blocks.Length) continue;
                                ClothingData cd = blocks[contents].GetClothingData(item.BlockValue);
                                if (cd == null || !cd.IsOuter) continue;
                                Texture2D cTex = cd.Texture;
                                if (cTex == null && !string.IsNullOrEmpty(cd._textureName))
                                {
                                    cTex = ContentManager.Get<Texture2D>(cd._textureName);
                                    cd.Texture = cTex;
                                }
                                if (cTex == null) continue;
                                int data = Terrain.ExtractData(item.BlockValue);
                                Color tint = SubsystemPalette.GetFabricColor(subsystemTerrain, ClothingBlock.GetClothingColor(data));
                                TexturedBatch2D batch = m_clothingRenderer.TexturedBatch(
                                    cTex, false, layer++, DepthStencilState.None, null, BlendState.NonPremultiplied, SamplerState.PointClamp);
                                batch.QueueQuad(Vector2.Zero, new Vector2(rtW, rtH), 0f, Vector2.Zero, Vector2.One, tint);
                                hasOuter = true;
                            }
                        }
                    }
                    m_clothingRenderer.Flush(true, int.MaxValue);
                }
                finally
                {
                    Display.RenderTarget = savedTarget;
                    Display.ScissorRectangle = savedScissor;
                }

                Model.TextureOverride = m_innerClothedRt;
                if (OuterClothingModel != null)
                {
                    OuterClothingModel.TextureOverride = m_outerClothedRt;
                    OuterClothingModel.DisableDrawing = !hasOuter;
                    OuterClothingModel.IsVisibleForCamera = hasOuter;
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] Notice compositing appearance for puppet {PlayerId}: {ex.Message}");
            }
        }

        public static RemotePlayerPuppet Spawn(Project project, byte playerId, in PlayerStateFFI initial)
        {
            try
            {
                DatabaseObject dbObj = DatabaseManager.GameDatabase.Database.FindDatabaseObject(TemplateName, DatabaseManager.GameDatabase.EntityTemplateType, false);
                if (dbObj == null)
                {
                    // throwIfNotFound=false: a missing template means ModEntity.LoadXdb never merged
                    // RemotePlayerPuppet.xdb (disabled mod, conflicting package), which no MalePlayer
                    // reconstruction can fix safely. Returning null lets the retry backoff log once.
                    Log.Error($"[SC2-NetCore] Entity template '{TemplateName}' is missing from the live database: RemotePlayerPuppet.xdb was not merged. Puppet {playerId} will not spawn.");
                    return null;
                }

                // Populate a private copy: DatabaseManager caches the template's ValuesDictionary and
                // mutating the cached instance would corrupt MalePlayer spawns for the engine itself.
                ValuesDictionary valuesDictionary = new ValuesDictionary();
                valuesDictionary.PopulateFromDatabaseObject(dbObj);

                // Morph "Player" component into pure "ComponentCreature":
                // In Survivalcraft, Entity..ctor requires every component to have a valid DatabaseObject of type MemberComponentTemplate.
                // valuesDictionary["Player"] already possesses this valid DatabaseObject.
                // By changing Class to "Game.ComponentCreature", Entity instantiates a real ComponentCreature,
                // satisfying ComponentLocomotion, ComponentCreatureModel, ComponentHumanModel, ComponentMiner, and ComponentOuterClothingModel,
                // while completely bypassing ComponentPlayer.Load (which requires local PlayerData).
                ValuesDictionary playerDict = valuesDictionary.GetValue<ValuesDictionary>("Player");
                playerDict.SetValue("Class", "Game.ComponentCreature");
                playerDict.SetValue("ConstantSpawn", false);
                playerDict.SetValue("Category", CreatureCategory.LandOther);
                playerDict.SetValue("DisplayName", $"Jugador #{playerId}");
                playerDict.SetValue("KillVerbs", "slain,killed");

                // Remove player-exclusive GUI, input, cutscene and camera components that require ComponentPlayer:
                string[] playerOnlyComponents = new[]
                {
                    "AimingSights",
                    "BlockHighlight",
                    "Clothing",
                    "FirstPersonModel",
                    "Flu",
                    "Gui",
                    "Input",
                    "Intro",
                    "Level",
                    "PickableGathererPlayer",
                    "ScreenOverlays",
                    "Sickness",
                    "Sleep",
                    "VitalStats",
                    "VrHandsModel"
                };
                foreach (string comp in playerOnlyComponents)
                {
                    valuesDictionary.Remove(comp);
                }

                Entity entity = project.CreateEntity(valuesDictionary);

                ComponentBody body = entity.FindComponent<ComponentBody>(true);
                ComponentCreatureModel model = entity.FindComponent<ComponentCreatureModel>(true);
                ComponentOuterClothingModel outerClothingModel = entity.FindComponent<ComponentOuterClothingModel>();
                ComponentCreature creature = entity.FindComponent<ComponentCreature>();
                ComponentMiner miner = entity.FindComponent<ComponentMiner>();
                ComponentHealth health = entity.FindComponent<ComponentHealth>();
                ComponentOnFire onFire = entity.FindComponent<ComponentOnFire>();
                if (outerClothingModel != null)
                {
                    outerClothingModel.DisableDrawing = true;
                    outerClothingModel.IsVisibleForCamera = false;
                }
                if (onFire != null)
                {
                    onFire.m_nextCheckTime = double.MaxValue;
                }
                ComponentSpawn spawn = entity.FindComponent<ComponentSpawn>();
                if (spawn != null) spawn.AutoDespawn = false;

                // MalePlayer ships a ComponentPickableGathererPlayer, and its Update walks every live
                // pickable each frame. The morph leaves it with a null ComponentPlayer and a null
                // IInventory, so the avatar would claim ground items it can never hold. The template
                // strip above usually deletes it; this catches any variant that survives it.
                ComponentPickableGatherer gatherer = entity.FindComponent<ComponentPickableGatherer>();
                if (gatherer != null)
                {
                    entity.RemoveComponent(gatherer);
                    Log.Warning($"[SC2-NetCore] Puppet {playerId} kept {gatherer.GetType().Name} after the template strip; removed it at runtime.");
                }

                // ComponentHealth starts at Health=0, Air=0 (verified by reflection on the shipped
                // assembly), and MalePlayer inherits HumanDeathDriver. An untouched puppet is
                // therefore born dead and collapses face-down on the floor.
                if (health != null)
                {
                    health.Health = 1f;
                    health.Air = 1f;
                    health.AirCapacity = 1f;
                    health.IsInvulnerable = true;
                    health.CorpseDuration = 0f;
                    health.DeathTime = null;
                }

                body.Position = new Vector3(initial.PosX, initial.PosY, initial.PosZ);
                // Pitch belongs to the camera/head, not to the body: baking it into the body
                // quaternion tilted every remote forward as if it had fallen over.
                body.Rotation = Quaternion.CreateFromYawPitchRoll(initial.Yaw, 0f, 0f);
                // Phase 12.3.2: ComponentLocomotion.NormalMovement runs every frame (UpdateOrder=1)
                // and unconditionally sets Body.IsGravityEnabled = true unless input movement and
                // death/stun gravity are disabled. Lock both locomotion and body physics so remote
                // puppets stay purely network-driven in mid-air while keeping BoundingBox hitboxes.
                ComponentLocomotion locomotion = entity.FindComponent<ComponentLocomotion>();
                if (locomotion != null)
                {
                    locomotion.DisableInputMovement = true;
                    locomotion.EnableGravityOnDeathOrStun = false;
                }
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

                if (model != null)
                {
                    model.DisableDrawing = false;
                    model.IsVisibleForCamera = true;
                    // The puppet resolves as a ComponentCreature, so the creature brain would keep
                    // issuing random glances that fight the replicated aim point.
                    model.LookRandomOrder = false;
                }

                if (miner != null)
                {
                    miner.AutoInteractRate = 0f;
                    if (miner.Inventory != null && miner.Inventory.SlotsCount > 0 && initial.HeldItemId != 0)
                    {
                        miner.Inventory.AddSlotItems(miner.Inventory.ActiveSlotIndex, initial.HeldItemId, 1);
                    }
                }

                // MalePlayer hands the puppet the LandOther category, and ComponentChaseBehavior gates
                // both its auto-chase scan and its bump-attack on (target.Category & m_autoChaseMask).
                // Zeroing the category after Load (which asserts a single power-of-two value) takes the
                // avatar out of every hunter mask at once; ComponentPrey, which would name this role
                // explicitly, does not exist in the SC 2.4 API.
                if (creature != null) creature.Category = (CreatureCategory)0;

                RemotePlayerPuppet puppet = new(playerId, entity, body, model, outerClothingModel, miner, creature, health, onFire);
                s_livePuppets[entity] = puppet;
                project.AddEntity(entity);
                Log.Information($"[SC2-NetCore] RemotePlayerPuppet {playerId} successfully spawned at {body.Position}!");

                return puppet;
            }
            catch (Exception ex)
            {
                Log.Error($"[SC2-NetCore] RemotePlayerPuppet {playerId} spawn failed:{Describe(ex)}");
                return null;
            }
        }

        /// <summary>
        /// Renders the complete exception chain. SC 2.4 wraps component-Load failures in
        /// TargetInvocationException, so only the innermost frames name the missing component.
        /// </summary>
        internal static string Describe(Exception ex)
        {
            StringBuilder sb = new();
            Exception current = ex;
            for (int depth = 0; current != null; depth++)
            {
                sb.Append('\n');
                sb.Append(' ', depth * 2);
                sb.Append("#").Append(depth).Append(' ')
                  .Append(current.GetType().FullName).Append(": ").Append(current.Message);
                if (!string.IsNullOrEmpty(current.StackTrace))
                {
                    sb.Append('\n').Append(current.StackTrace.TrimEnd());
                }
                if (current is TargetInvocationException && current.InnerException == null)
                {
                    break;
                }
                current = current.InnerException;
            }
            return sb.ToString();
        }

        /// <summary>
        /// ModLoader.UpdateComponentBody hook handler: skips vanilla gravity, velocity integration,
        /// and MoveToFreeSpace / MoveWithCollision on network puppets so airborne puppets stay locked
        /// to their exact replicated (X, Y, Z), while preserving SubsystemBodies spatial-hash hitboxes
        /// and executing exact vanilla fluid-entry splash audio/particles (WaterFallIn / SizzleLong)
        /// plus kinematic swimming splash audio (Phase 12.3.3).
        /// </summary>
        public static void HandleUpdateComponentBody(ComponentBody componentBody, out bool skipVanilla)
        {
            skipVanilla = false;
            if (componentBody == null || componentBody.Entity == null) return;
            if (!s_livePuppets.TryGetValue(componentBody.Entity, out RemotePlayerPuppet puppet)) return;

            componentBody.IsGravityEnabled = false;
            componentBody.IsGroundDragEnabled = false;
            componentBody.IsWaterDragEnabled = false;
            componentBody.DisabledPhysicalEffects = PhysicalEffects.Gravity | PhysicalEffects.AirDrag | PhysicalEffects.WaterDrag | PhysicalEffects.GroundDrag;
            componentBody.Velocity = Vector3.Zero;
            componentBody.m_totalImpulse = Vector3.Zero;
            componentBody.m_directMove = Vector3.Zero;
            componentBody.m_shakingStrength = 0f;

            componentBody.UpdateImmersionData();
            UpdatePuppetFluidAudioAndParticles(componentBody, puppet);
            skipVanilla = true;
        }

        private static void UpdatePuppetFluidAudioAndParticles(ComponentBody body, RemotePlayerPuppet puppet)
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
                            puppet.FluidSplashCooldown = 0.45f;
                            puppet.SwimSplashCooldown = 0.55f;

                            if (body.m_subsystemAudio != null && body.m_random != null)
                            {
                                float entrySpeed = puppet.KinematicVelocity.Length();
                                float volScale = Math.Clamp(0.85f + entrySpeed * 0.03f, 0.85f, 1.0f);
                                body.m_subsystemAudio.PlayRandomSound(
                                    "Audio/WaterFallIn",
                                    body.m_random.Float(0.75f, 1f) * volScale,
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
                        && puppet.KinematicVelocity.LengthSquared() > 2.25f
                        && body.m_subsystemAudio != null
                        && body.m_random != null)
                    {
                        puppet.SwimSplashCooldown = 0.65f;
                        body.m_subsystemAudio.PlayRandomSound(
                            "Audio/Splashes",
                            body.m_random.Float(0.55f, 0.75f),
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
                        puppet.FluidSplashCooldown = 0.6f;
                        body.m_subsystemAudio?.PlaySound("Audio/SizzleLong", 1f, 0f, pos, 4f, true);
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

        public void UpdateState(in PlayerStateFFI state, float dt)
        {
            Vector3 prevPos = Body.Position;
            Vector3 targetPos = new(state.PosX, state.PosY, state.PosZ);
            Quaternion targetRot = Quaternion.CreateFromYawPitchRoll(state.Yaw, 0f, 0f);

            float moved = Vector3.Distance(prevPos, targetPos);

            if (dt > 0f)
            {
                FluidSplashCooldown = MathF.Max(0f, FluidSplashCooldown - dt);
                SwimSplashCooldown = MathF.Max(0f, SwimSplashCooldown - dt);
            }

            // Enforce pure network-driven kinematics every frame (zero residual velocity or gravity).
            Body.IsGravityEnabled = false;
            Body.IsGroundDragEnabled = false;
            Body.IsWaterDragEnabled = false;
            Body.DisabledPhysicalEffects = PhysicalEffects.Gravity | PhysicalEffects.AirDrag | PhysicalEffects.WaterDrag | PhysicalEffects.GroundDrag;
            Body.Velocity = Vector3.Zero;
            Body.m_totalImpulse = Vector3.Zero;
            Body.m_directMove = Vector3.Zero;
            Body.m_shakingStrength = 0f;

            // Smooth interpolation towards target position to eliminate jitter (snap on teleports/respawns).
            float lerp = Math.Clamp(dt * 20f, 0.15f, 1f);
            Vector3 nextPos = moved > 12f ? targetPos : Vector3.Lerp(prevPos, targetPos, lerp);
            Body.Position = nextPos;
            Body.Rotation = Quaternion.Slerp(Body.Rotation, targetRot, lerp);

            if (moved > 12f || dt <= 0.0001f)
            {
                KinematicVelocity = Vector3.Zero;
            }
            else
            {
                Vector3 instVel = (nextPos - prevPos) / dt;
                KinematicVelocity = Vector3.Lerp(KinematicVelocity, instVel, Math.Clamp(dt * 12f, 0.2f, 1f));
            }

            if (Model != null)
            {
                if (moved > 0.02f)
                {
                    Model.MovementAnimationPhase += moved * 0.75f;
                }

                // Head aim: LookAtOrder is a WORLD point, and the engine derives the head pitch from
                // it as Asin(Normalize(target - EyePosition).Y). Rebuilding the direction from the
                // body's own basis (exactly what ComponentLocomotion.NormalMovement does:
                // Transform(Matrix.Forward, CreateFromAxisAngle(Matrix.Right, pitch))) keeps torso and
                // head agreeing and inherits the engine's pitch sign, instead of guessing a +Z axis.
                m_smoothedPitch += (state.Pitch - m_smoothedPitch) * lerp;
                Matrix bodyFrame = Body.Matrix;
                Vector3 lookDir = Vector3.Transform(bodyFrame.Forward, Quaternion.CreateFromAxisAngle(bodyFrame.Right, m_smoothedPitch));
                Model.LookAtOrder = Model.EyePosition + lookDir * 8f;

                // Sync held hotbar item in 3D hand
                if (Miner?.Inventory != null && Miner.Inventory.SlotsCount > 0)
                {
                    int slot = Miner.Inventory.ActiveSlotIndex;
                    int curVal = Miner.Inventory.GetSlotValue(slot);
                    if (curVal != state.HeldItemId)
                    {
                        Miner.Inventory.RemoveSlotItems(slot, Miner.Inventory.GetSlotCount(slot));
                        if (state.HeldItemId != 0)
                        {
                            Miner.Inventory.AddSlotItems(slot, state.HeldItemId, 1);
                        }
                    }
                }

                // Attack / Mine swinging action (pure visual animation; remote block audio fires
                // directly and symmetrically from 0x02 ApplyRemoteBlockChange to avoid 0x01 lag).
                if (IsDead)
                {
                    Model.DeathPhase = 1f;
                }
                else if ((state.ActionFlags & 0x02) != 0)
                {
                    Model.AttackOrder = true;
                    Miner?.Poke(false);
                }
            }
        }

        public void Despawn(Project project)
        {
            try
            {
                if (m_deviceResetHandler != null)
                {
                    Display.DeviceReset -= m_deviceResetHandler;
                    m_deviceResetHandler = null;
                }
                Utilities.Dispose(ref m_innerClothedRt);
                Utilities.Dispose(ref m_outerClothedRt);
                Utilities.Dispose(ref m_customSkinTexture);
                if (OnFire != null)
                {
                    OnFire.Extinguish();
                    OnFire.m_fireDuration = 0f;
                    OnFire.m_soundVolume = 0f;
                    if (OnFire.m_onFireParticleSystem != null)
                    {
                        OnFire.m_onFireParticleSystem.IsStopped = true;
                        OnFire.m_subsystemParticles?.RemoveParticleSystem(OnFire.m_onFireParticleSystem, false);
                        OnFire.m_onFireParticleSystem = null;
                    }
                }
            }
            catch { }

            s_livePuppets.Remove(Entity);
            project.RemoveEntity(Entity, true);
        }
    }

    /// <summary>
    /// Survivalcraft 2 Multiplayer Subsystem bridge.
    /// Orchestrates zero-copy FFI synchronization with Rust, entity puppets, block mutations,
    /// permanent in-game HUD telemetry, and 3D floating waypoints.
    /// </summary>
    public partial class SubsystemMultiplayerBridge : Subsystem, IUpdateable, IDrawable
    {
        private SubsystemPlayers m_subsystemPlayers;
        private SubsystemUpdate m_subsystemUpdate;
        private SubsystemTerrain m_subsystemTerrain;
        private SubsystemWeather m_subsystemWeather;
        private SubsystemBlocksScanner m_subsystemBlocksScanner;
        private SubsystemGrassBlockBehavior m_subsystemGrass;
        private SubsystemSpawn m_subsystemSpawn;
        private SubsystemTime m_subsystemTime;
        private SubsystemPickables m_subsystemPickables;
        private SubsystemTimeOfDay m_subsystemTimeOfDay;
        private SubsystemSeasons m_subsystemSeasons;
        private SubsystemSky m_subsystemSky;
        private SubsystemGameInfo m_subsystemGameInfo;
        private SubsystemAudio m_subsystemAudio;
        private SubsystemSoundMaterials m_subsystemSoundMaterials;

        private readonly Dictionary<byte, RemotePlayerPuppet> m_puppets = new();
        // Per-player cooldown after a failed entity construction; an entry that reaches zero is
        // removed so the very next frame attempts the spawn again.
        private readonly Dictionary<byte, float> m_spawnRetryTimers = new();
        private readonly List<byte> m_staleRetryIds = new();
        private const float SpawnRetryDelaySeconds = 5f;
        private readonly PlayerStateFFI[] m_remotePlayersBuffer = new PlayerStateFFI[16];
        private readonly BlockChangeFFI[] m_blockChangesBuffer = new BlockChangeFFI[32];

        // Rust's queues are bounded (1024 block changes, 256 pickups) and a push that meets a full one
        // is dropped by try_send with no error the game thread can see. A fixed 32-per-frame drain lets
        // a burst outrun the consumer, and once the queue is full the genuine placement behind it is
        // the thing that gets lost. So drain until the queue reports itself empty - but with a ceiling,
        // because a runaway producer must never turn one frame into an unbounded loop on the game
        // thread. 16 rounds of 32 is 512 block changes and 256 pickups per frame.
        private const int DrainMaxRounds = 16;

        private float m_hostBroadcastTimer = 0f;
        private double m_lastBroadcastTodOffset = double.NaN;
        private float m_clientIntroSuppressionTimer = 0f;
        private Vector3? m_clientSpawnAnchorPosition = null;
        private bool m_clientSpawnApplied = false;

        public static Vector3? PendingSpawnHostPosition { get; set; } = null;
        public static WorldHandshakeFFI? CachedHandshake { get; set; } = null;
        public static bool IsHost { get; set; } = false;
        internal static bool PreserveNetworkAcrossClientWorldSwitch { get; set; } = false;
        private float m_lanBeaconRefreshTimer = 0f;

        /// <summary>
        /// A room was activated through the menu or F8/F9. This is deliberately NOT a connectivity claim:
        /// NetworkStatus is the Relay Hub's answer relayed by Rust, and ConnectedPeers is real traffic.
        /// </summary>
        public static bool IsRoomActive { get; private set; } = false;
        public static string ActiveRoomCode { get; private set; } = string.Empty;

        // Phase 15.4: Death/respawn quick-teleport state (works seamlessly on Android touch & Windows).
        private static bool s_pendingRespawnTeleportToHost;
        private static double s_postRespawnTeleportHighlightUntil;

        public static bool IsPendingRespawnTeleportToHost => s_pendingRespawnTeleportToHost;

        public static bool ShouldHighlightPostRespawnTeleport
            => IsRoomActive && !IsHost && Time.RealTime <= s_postRespawnTeleportHighlightUntil;

        public static void RequestTeleportToHostOnRespawn()
        {
            if (!IsRoomActive || IsHost) return;
            s_pendingRespawnTeleportToHost = true;
            s_postRespawnTeleportHighlightUntil = Time.RealTime + 12.0;

            SubsystemMultiplayerBridge bridge = s_activeBridgeInstance;
            ComponentPlayer lp = bridge?.GetLocalPlayerForEvents();
            if (lp?.ComponentHealth != null && lp.ComponentHealth.Health > 0f && lp.ComponentBody != null)
            {
                if (TryTeleportLocalPlayerToFriendOrHost(out _))
                {
                    s_pendingRespawnTeleportToHost = false;
                }
            }
        }

        internal void OnLocalClientRespawned(ComponentPlayer componentPlayer)
        {
            if (IsHost || !IsRoomActive) return;
            s_postRespawnTeleportHighlightUntil = Time.RealTime + 12.0;
            // Force appearance re-announce after respawn so fresh clothes replicate immediately.
            m_hasLocalAppearanceHash = false;

            if (s_pendingRespawnTeleportToHost && componentPlayer?.ComponentBody != null)
            {
                if (TryTeleportLocalPlayerToFriendOrHost(out _))
                {
                    s_pendingRespawnTeleportToHost = false;
                }
            }
        }

        private Vector3 FindSafeTeleportPositionNear(Vector3 anchor)
        {
            float baseY = float.IsFinite(anchor.Y) ? Math.Clamp(anchor.Y, 2f, 250f) : 65f;
            Vector3 clampedAnchor = new(
                float.IsFinite(anchor.X) ? anchor.X : 0f,
                baseY,
                float.IsFinite(anchor.Z) ? anchor.Z : 0f);

            Terrain terrain = m_subsystemTerrain?.Terrain;
            Block[] blocks = BlocksManager.Blocks;
            if (terrain == null || blocks == null)
            {
                return clampedAnchor + new Vector3(0f, 0.35f, 0f);
            }

            Vector2[] offsets = new[]
            {
                new Vector2(0f, 0f),
                new Vector2(1.5f, 0f),
                new Vector2(-1.5f, 0f),
                new Vector2(0f, 1.5f),
                new Vector2(0f, -1.5f),
                new Vector2(1.2f, 1.2f),
                new Vector2(-1.2f, -1.2f)
            };

            bool IsCellOpen(int cx, int cy, int cz)
            {
                if (cy < 1 || cy >= TerrainChunk.Height - 1) return false;
                int contents = terrain.GetCellContents(cx, cy, cz);
                if (contents <= 0 || contents >= blocks.Length) return true;
                return !blocks[contents].IsCollidable;
            }

            for (int oi = 0; oi < offsets.Length; oi++)
            {
                float tx = clampedAnchor.X + offsets[oi].X;
                float tz = clampedAnchor.Z + offsets[oi].Y;
                int cx = Terrain.ToCell(tx);
                int cz = Terrain.ToCell(tz);
                if (terrain.GetChunkAtCell(cx, cz) == null) continue;

                int startY = Math.Clamp((int)MathF.Floor(clampedAnchor.Y), 2, TerrainChunk.Height - 3);
                // Check exact level first, then slightly above (+1..+4), then slightly below (-1..-2)
                int[] yDeltas = new[] { 0, 1, 2, 3, -1, -2, 4 };
                for (int yi = 0; yi < yDeltas.Length; yi++)
                {
                    int cy = startY + yDeltas[yi];
                    if (cy < 2 || cy >= TerrainChunk.Height - 2) continue;
                    if (IsCellOpen(cx, cy, cz) && IsCellOpen(cx, cy + 1, cz))
                    {
                        float finalY = (oi == 0 && yi == 0) ? MathF.Max(clampedAnchor.Y + 0.15f, cy + 0.05f) : (cy + 0.1f);
                        return new Vector3(tx, finalY, tz);
                    }
                }
            }

            return clampedAnchor + new Vector3(0f, 0.4f, 0f);
        }

        /// <summary>
        /// Shared teleport helper used by PC hotkey F7 and touch buttons ("Ir al Host").
        /// Prefers the Host puppet (PlayerId 0) when running as Client, otherwise teleports to
        /// the first active remote puppet, or falls back to CachedHandshake Host spawn position.
        /// If the local player is dead, queues automatic teleport immediately upon respawn.
        /// </summary>
        public static bool TryTeleportLocalPlayerToFriendOrHost(out string feedbackMessage)
        {
            feedbackMessage = "Entra primero a un mundo con sala activa.";
            SubsystemMultiplayerBridge bridge = s_activeBridgeInstance;
            if (bridge == null) return false;

            ComponentPlayer lp = bridge.m_subsystemPlayers?.PlayersData.Count > 0
                ? bridge.m_subsystemPlayers.PlayersData[0].ComponentPlayer
                : null;
            if (lp?.ComponentBody == null)
            {
                if (!IsHost && IsRoomActive)
                {
                    s_pendingRespawnTeleportToHost = true;
                    feedbackMessage = "Teletransporte al Host programado al reaparecer.";
                    return true;
                }
                feedbackMessage = "Jugador local no disponible todavia.";
                return false;
            }

            if (lp.ComponentHealth != null && lp.ComponentHealth.Health <= 0f)
            {
                if (!IsHost && IsRoomActive)
                {
                    s_pendingRespawnTeleportToHost = true;
                    feedbackMessage = "Reapareciendo junto al Host...";
                    return true;
                }
                feedbackMessage = "Espera a reaparecer para teletransportarte.";
                return false;
            }

            RemotePlayerPuppet targetPuppet = null;
            if (!IsHost && bridge.m_puppets.TryGetValue(0, out RemotePlayerPuppet hostPuppet) && hostPuppet?.Body != null)
            {
                targetPuppet = hostPuppet;
            }
            else
            {
                foreach (RemotePlayerPuppet puppet in bridge.m_puppets.Values)
                {
                    if (puppet?.Body != null)
                    {
                        targetPuppet = puppet;
                        break;
                    }
                }
            }

            if (targetPuppet != null && targetPuppet.Body != null)
            {
                Vector3 targetPos = bridge.FindSafeTeleportPositionNear(targetPuppet.Body.Position);
                lp.ComponentBody.Position = targetPos;
                lp.ComponentBody.Velocity = Vector3.Zero;
                s_pendingRespawnTeleportToHost = false;
                s_postRespawnTeleportHighlightUntil = 0.0;
                string targetName = bridge.GetPlayerDisplayName(targetPuppet.PlayerId);
                feedbackMessage = $"Teletransportado a {targetName}!";
                lp.ComponentGui?.DisplaySmallMessage($"[SC2] {feedbackMessage}", Color.White, false, false);
                Log.Information($"[SC2-NetCore] Teleported local player to Puppet {targetPuppet.PlayerId} ('{targetName}') at {targetPos}");
                return true;
            }

            if (CachedHandshake.HasValue && !IsHost)
            {
                Vector3 rawHostSpawn = new(CachedHandshake.Value.HostX, CachedHandshake.Value.HostY, CachedHandshake.Value.HostZ);
                Vector3 hostSpawn = bridge.FindSafeTeleportPositionNear(rawHostSpawn);
                lp.ComponentBody.Position = hostSpawn;
                lp.ComponentBody.Velocity = Vector3.Zero;
                s_pendingRespawnTeleportToHost = false;
                s_postRespawnTeleportHighlightUntil = 0.0;
                feedbackMessage = "Teletransportado a la posicion del Anfitrion!";
                lp.ComponentGui?.DisplaySmallMessage($"[SC2] {feedbackMessage}", Color.White, false, false);
                Log.Information($"[SC2-NetCore] Teleported to Host spawn: {hostSpawn}");
                return true;
            }

            feedbackMessage = "No hay otros jugadores en la sala.";
            lp.ComponentGui?.DisplaySmallMessage($"[SC2] {feedbackMessage}", Color.White, false, false);
            return false;
        }

        public static void SetActiveRoom(bool isHost, string roomCode)
        {
            IsHost = isHost;
            ActiveRoomCode = roomCode ?? string.Empty;
            IsRoomActive = ActiveRoomCode.Length > 0;
            LocalPlayerId = (byte)(isHost ? 0 : 1);

            if (IsRoomActive && isHost)
            {
                // Phase 14.1: If the Host closed and reopened a room within the same loaded world,
                // guarantee SC-VoxelDB is open and baseline snow/ice/terrain deltas are ready before
                // publishing the handshake and accepting clients.
                s_activeBridgeInstance?.EnsureHostVoxelStoreInitialized(resetBaselineForReopen: true);
                BroadcastHostWorldInfo(GameManager.Project);
            }

            if (IsRoomActive)
            {
                s_activeBridgeInstance?.OnSocialRoomActivated();
            }
        }

        /// <summary>
        /// Syncs ActiveRoomCode (and MultiplayerMenuDialog.CurrentRoomCode) if the native Rust
        /// Host worker automatically rotated the 6-character code after a Relay collision.
        /// </summary>
        public static void SyncActiveRoomCodeFromNative()
        {
            if (!IsRoomActive || !IsHost) return;
            if (ActiveRoomCode.Length != 6) return;
            try
            {
                string nativeCode = NativeBridge.GetActiveRoomCode();
                if (!string.IsNullOrEmpty(nativeCode)
                    && nativeCode.Length == 6
                    && !string.Equals(nativeCode, ActiveRoomCode, StringComparison.Ordinal))
                {
                    Log.Information($"[SC2-NetCore] Relay room code collision auto-resolved: '{ActiveRoomCode}' -> '{nativeCode}'.");
                    ActiveRoomCode = nativeCode;
                    MultiplayerMenuDialog.SyncRotatedRoomCode(nativeCode);
                }
            }
            catch { }
        }

        /// <summary>
        /// Re-arms the world-load emission gate. Called from the ModLoader's OnProjectLoaded hook so the
        /// gate is shut for a fresh world even on the path where the bridge subsystem already existed and
        /// its own Load() did not run again this load.
        /// </summary>
        internal static void ResetGameplayGate()
        {
            s_isGameplayActive = false;
        }

        public uint PingMs { get; private set; }
        public uint ConnectedPeers { get; private set; }
        public byte NetworkStatus { get; private set; }

        /// <summary>
        /// Player id this endpoint puts on the wire, owned by Rust: 0 for the Host and 1..7 for
        /// Relay-assigned clients. Only packets carrying THIS id are the local player's own echo.
        /// </summary>
        public static byte LocalPlayerId { get; private set; } = 0;

        public UpdateOrder UpdateOrder => UpdateOrder.Default;

        public override void Load(ValuesDictionary valuesDictionary)
        {
            base.Load(valuesDictionary);

            // A fresh world load re-arms the emission gate and drops any previous session's history: the
            // gate stays shut until Update() has seen 2.0s of settled simulation with a live local player,
            // so the procedural-generation and light-propagation flood never reaches the wire.
            s_isGameplayActive = false;
            PreserveNetworkAcrossClientWorldSwitch = false;
            s_pendingRespawnTeleportToHost = false;
            s_postRespawnTeleportHighlightUntil = 0.0;
            m_gameplayGateTimer = 0f;
            m_deferredChunkEdits.Clear();
            m_touchedChunksScratch.Clear();
            m_pendingRemeshChunks.Clear();
            m_remeshSortScratch.Clear();
            m_remoteBlockSoundsThisFrame = 0;
            m_recentRemoteBreakTimes.Clear();
            m_suppressRemoteExplosionDrops = false;
            ResetBaselineScannerState();
            ResetClientSkySyncState();
            ResetEventsState();
            ResetWorldSimState();
            ResetPickablesState();
            ResetContainersState();
            ResetProjectilesState();
            ResetCombatState();
            ResetCreaturesState();
            ResetSocialState();

            m_subsystemPlayers = Project.FindSubsystem<SubsystemPlayers>(throwOnError: false);
            m_subsystemUpdate = Project.FindSubsystem<SubsystemUpdate>(throwOnError: false);
            m_subsystemTerrain = Project.FindSubsystem<SubsystemTerrain>(throwOnError: false);
            m_subsystemWeather = Project.FindSubsystem<SubsystemWeather>(throwOnError: false);
            m_subsystemBlocksScanner = Project.FindSubsystem<SubsystemBlocksScanner>(throwOnError: false);
            m_subsystemGrass = Project.FindSubsystem<SubsystemGrassBlockBehavior>(throwOnError: false);
            m_subsystemSpawn = Project.FindSubsystem<SubsystemSpawn>(throwOnError: false);
            m_subsystemCreatureSpawn = Project.FindSubsystem<SubsystemCreatureSpawn>(throwOnError: false);
            m_subsystemTime = Project.FindSubsystem<SubsystemTime>(throwOnError: false);
            m_subsystemPickables = Project.FindSubsystem<SubsystemPickables>(throwOnError: false);
            m_subsystemBlockEntities = Project.FindSubsystem<SubsystemBlockEntities>(throwOnError: false);
            m_subsystemSignBlockBehavior = Project.FindSubsystem<SubsystemSignBlockBehavior>(throwOnError: false);
            m_subsystemTimeOfDay = Project.FindSubsystem<SubsystemTimeOfDay>(throwOnError: false);
            m_subsystemSeasons = Project.FindSubsystem<SubsystemSeasons>(throwOnError: false);
            m_subsystemSky = Project.FindSubsystem<SubsystemSky>(throwOnError: false);
            m_subsystemGameInfo = Project.FindSubsystem<SubsystemGameInfo>(throwOnError: false);
            m_subsystemAudio = Project.FindSubsystem<SubsystemAudio>(throwOnError: false);
            m_subsystemSoundMaterials = Project.FindSubsystem<SubsystemSoundMaterials>(throwOnError: false);
            InitWorldSimSubsystems();
            InitProjectilesSubsystems();
            InitCombatSubsystems();
            InitCreaturesSubsystems();
            m_lastBroadcastTodOffset = m_subsystemTimeOfDay != null ? m_subsystemTimeOfDay.TimeOfDayOffset : double.NaN;

            // Critical lifecycle ordering (Phase 11.2): park SubsystemWeather's ChunkInitialized
            // and ScanningChunkCompleted delegates right here in Load() — BEFORE the very first
            // TerrainUpdater.Update() — so initial Client chunks transitioning InvalidLight (5) ->
            // InvalidVertices1 (7) never run FreezeThawAndDepositSnow(forceDepositSnow: true) on top
            // of incoming 0x0D crater deltas.
            if (!IsHost && IsRoomActive && m_subsystemWeather != null)
            {
                FreezeClientWeatherSchedule();
            }
            EnsureClientGathererControl();
            EnsureClientFurnacesParked();

            PurgeSavedPuppets();

            // On a Client, purge spontaneous/saved local wildlife immediately (Host owns all fauna via 0x0C).
            if (IsRoomActive && !IsHost)
            {
                PurgeClientFaunaPass();
            }

            try
            {
                m_font = ContentManager.Get<BitmapFont>("Fonts/Pericles");
            }
            catch
            {
                m_font = BitmapFont.DebugFont;
            }
            if (m_font == null) m_font = BitmapFont.DebugFont;

            if (!NativeBridge.IsNativeCoreReady)
            {
                NativeBridge.TryInitializeNativeCore(out _);
            }

            string hostWorldSystemPath = string.Empty;
            if (!IsRoomActive || IsHost)
            {
                hostWorldSystemPath = EnsureHostVoxelStoreInitialized(resetBaselineForReopen: false);
            }
            InitSocialState(hostWorldSystemPath);

            if (IsHost)
            {
                BroadcastHostWorldInfo(Project);
                if (IsLanDirectMode)
                {
                    RefreshLanHostBeaconMetadata();
                }
            }
            else
            {
                if (PendingSpawnHostPosition.HasValue)
                {
                    m_clientSpawnAnchorPosition = PendingSpawnHostPosition.Value + new Vector3(1.5f, 0.2f, 0f);
                }

                if (CachedHandshake.HasValue)
                {
                    WorldHandshakeFFI hw = CachedHandshake.Value;

                    // Force runtime subsystems to match Host metadata & live season BEFORE initial chunks mesh.
                    SubsystemGameInfo sgi = Project.FindSubsystem<SubsystemGameInfo>(false);
                    if (sgi != null)
                    {
                        sgi.WorldSeed = hw.SeedInt;
                        double initialElapsed = hw.GetTotalElapsedGameTime();
                        sgi.TotalElapsedGameTime = initialElapsed;
                        sgi.m_lastTotalElapsedGameTime = initialElapsed;
                        if (sgi.WorldSettings != null)
                        {
                            sgi.WorldSettings.AreSeasonsChanging = true;
                            sgi.WorldSettings.TimeOfYear = hw.TimeOfYear;
                        }
                    }
                    SyncClientSeasonSubsystems(hw.TimeOfYear);
                    SubsystemTimeOfDay st = Project.FindSubsystem<SubsystemTimeOfDay>(false);
                    if (st != null)
                    {
                        st.TimeOfDayOffset = hw.TimeOfDayOffset;
                        st.UpdateStarts();
                    }
                    m_subsystemSky?.UpdateMoonPhase();
                    m_subsystemSky?.UpdateLightAndViewParameters();

                    OnClientHandshakeReceived(in hw);
                    m_forceInitialSkySnap = false;
                    Log.Information($"[SC2-NetCore] Client loaded world matching Host Seed={hw.SeedInt}, Clock={hw.GetTotalElapsedGameTime():F2}, TOD_Offset={hw.TimeOfDayOffset}, TimeOfYear={hw.TimeOfYear:F4}");
                }
            }
        }

        public static void BroadcastHostWorldInfo(Project project)
        {
            if (project == null) return;
            try
            {
                SubsystemGameInfo sgi = project.FindSubsystem<SubsystemGameInfo>(false);
                if (sgi?.WorldSettings == null) return;

                SubsystemTimeOfDay st = project.FindSubsystem<SubsystemTimeOfDay>(false);
                SubsystemPlayers sp = project.FindSubsystem<SubsystemPlayers>(false);

                Vector3 hostPos = Vector3.Zero;
                if (sp?.PlayersData.Count > 0 && sp.PlayersData[0].ComponentPlayer?.ComponentBody != null)
                {
                    hostPos = sp.PlayersData[0].ComponentPlayer.ComponentBody.Position;
                }

                WorldSettings ws = sgi.WorldSettings;
                int numericSeed = sgi.WorldSeed;
                if (numericSeed == 0 && ws != null) numericSeed = ws.WorldSeed;

                float timeOfDay = st != null ? st.TimeOfDay : 0.5f;
                float todOffset = st != null ? (float)st.TimeOfDayOffset : 0f;

                WorldHandshakeFFI info = new()
                {
                    SeedInt = numericSeed,
                    TimeOfDayOffset = todOffset,
                    GameMode = (byte)ws.GameMode,
                    TerrainGenMode = (byte)ws.TerrainGenerationMode,
                    SeaLevelOffset = (short)ws.SeaLevelOffset,
                    TemperatureOffset = ws.TemperatureOffset,
                    HumidityOffset = ws.HumidityOffset,
                    BiomeSize = ws.BiomeSize,
                    HostX = hostPos.X,
                    HostY = hostPos.Y,
                    HostZ = hostPos.Z
                };

                // The clock the sky is solved from, plus the season accumulator that tilts it.
                info.SetTotalElapsedGameTime(sgi.TotalElapsedGameTime);
                info.TimeOfYear = ws.TimeOfYear;

                // Weather parity: every instance runs SubsystemWeather on its own RNG, so left alone a
                // Client in a clear Host world keeps rolling dense fog. The three renderer inputs are
                // all a Client needs; FogSeed and the ramp times stay local and only shape the fog.
                SubsystemWeather weather = project.FindSubsystem<SubsystemWeather>(false);
                if (weather != null)
                {
                    info.FogIntensity = weather.FogIntensity;
                    info.FogProgress = weather.FogProgress;
                    info.PrecipitationIntensity = weather.PrecipitationIntensity;
                }

                info.SetSeedString(ws.Seed ?? string.Empty);
                NativeBridge.SetHostWorldInfo(info);
                Log.Information($"[SC2-NetCore] Published Host World Handshake: NumericSeed={numericSeed}, SeedStr='{info.GetSeedString()}', Mode={ws.GameMode}, TOD={timeOfDay:F2}, TOY={ws.TimeOfYear:F4}, Pos={hostPos}");
            }
            catch (Exception ex)
            {
                Log.Warning($"[SC2-NetCore] Error broadcasting host world info: {ex.Message}");
            }
        }

        public override void Dispose()
        {
            bool preserveClientSession = PreserveNetworkAcrossClientWorldSwitch;
            PreserveNetworkAcrossClientWorldSwitch = false;

            if (IsRoomActive && !preserveClientSession)
            {
                if (IsHost)
                {
                    CloseHostRoomCleanly(fromDispose: true);
                }
                else
                {
                    FlushClientStateBeforeVoluntaryDisconnect();
                }
            }

            foreach (RemotePlayerPuppet puppet in m_puppets.Values)
            {
                puppet.Despawn(Project);
            }
            m_puppets.Clear();
            m_spawnRetryTimers.Clear();
            m_deferredChunkEdits.Clear();
            m_touchedChunksScratch.Clear();
            m_pendingRemeshChunks.Clear();
            m_remeshSortScratch.Clear();
            m_recentRemoteBreakTimes.Clear();
            m_suppressRemoteExplosionDrops = false;
            ReleaseClientWeatherFreeze();
            ResetBaselineScannerState();
            ResetClientSkySyncState();
            ResetEventsState();
            ResetWorldSimState();
            ResetPickablesState();
            ResetContainersState();
            ResetProjectilesState();
            ResetCombatState();
            ResetCreaturesState();
            ResetSocialState();

            if (!preserveClientSession)
            {
                // Clear static handshake and spawn positions for clean next session
                CachedHandshake = null;
                PendingSpawnHostPosition = null;

                FlushVoxelDbToDisk();
                StopLanHostBeacon();
                NativeBridge.LanStopScan();
                if (NativeBridge.IsNativeCoreReady)
                {
                    NativeBridge.sc_rust_shutdown();
                }

                // Reset static room/session state so reopening a world never inherits a stale Online HUD
                // or Client role after Rust's NetworkRuntime was torn down to Offline.
                SetActiveRoom(false, string.Empty);
                IsHost = false;
                LocalPlayerId = 0;
                MultiplayerMenuDialog.ClearActiveSessionCodes();
            }

            m_soloWalDirty = false;
            m_soloWalFlushTimer = 0f;

            base.Dispose();
        }

        private void TickSpawnRetryBackoff(float dt)
        {
            if (m_spawnRetryTimers.Count == 0) return;

            m_staleRetryIds.Clear();
            foreach (KeyValuePair<byte, float> entry in m_spawnRetryTimers)
            {
                float remaining = entry.Value - dt;
                if (remaining > 0f) m_spawnRetryTimers[entry.Key] = remaining;
                else m_staleRetryIds.Add(entry.Key);
            }
            foreach (byte id in m_staleRetryIds) m_spawnRetryTimers.Remove(id);
        }

        public unsafe void Update(float dt)
        {
            // Guard against huge frame-delta spikes after Alt+Tab / synchronous saves so timers and
            // interpolation never jump wildly or cause false timeouts.
            dt = float.IsFinite(dt) ? Math.Clamp(dt, 0f, 0.25f) : 0f;

            // 0. World-load emission gate. Opens only once gameplay has settled - 2.0s of continuous
            // simulation AND a live local player body - so the ~18000 TerrainChangeCell calls the
            // procedural generator and chunk light propagation fire right after "World project loaded"
            // never reach ReportTerrainChange. The terrain hook reads this flag for the rest of the
            // session; it is re-armed false on every project load.
            if (!s_isGameplayActive)
            {
                m_gameplayGateTimer += dt;
                ComponentPlayer gatePlayer = m_subsystemPlayers?.PlayersData.Count > 0
                    ? m_subsystemPlayers.PlayersData[0].ComponentPlayer
                    : null;
                if (m_gameplayGateTimer >= GameplayGateDelaySeconds && gatePlayer?.ComponentBody != null)
                {
                    s_isGameplayActive = true;
                    Log.Information($"[SC2-NetCore] Gameplay gate OPEN after {m_gameplayGateTimer:F2}s: terrain changes now emit to peers (world-load chunk/light flood settled).");
                }
            }

            // 1. Host world-info receipt. Advance our local estimate of the Host clock every frame
            // and drain to the newest 0x09 packet so we never lag behind queued handshakes. Writing
            // into SubsystemGameInfo / SubsystemTimeOfDay / SubsystemSky still happens in
            // ApplyClientSkyOverride() from the ModLoader's SubsystemUpdate hook.
            if (!IsHost)
            {
                AdvanceSyncedHostClock(dt);
                while (NativeBridge.PollWorldInfo(out WorldHandshakeFFI hostInfo))
                {
                    OnClientHandshakeReceived(in hostInfo);
                }
            }

            // 1b. Weather parity is deliberately NOT applied here. SubsystemUpdate.SortUpdateables uses
            // an unstable List.Sort over FloatUpdateOrder and both SubsystemWeather and this subsystem
            // report Default (0), so which one wrote the fog last was fixed once per session by the
            // sort - on the unlucky ordering the engine's own state machine overwrote us every frame.
            // ApplyClientWeatherOverride() runs from the ModLoader's SubsystemUpdate hook instead,
            // which the engine fires after the whole updateable loop.

            // 1c. Fauna parity. SubsystemSpawn spawns wildlife per-endpoint from local chunk data, so a
            // Client grows animals the Host never sees (there is no entity replication yet). Park the
            // SpawningChunk callback while acting as a Client and restore it the instant we don't, then
            // delete the wildlife that parking did not reach: on the Client everything the save or an
            // earlier session put in memory, on the Host only the predators, so the two machines never
            // trade damage with animals the other one cannot see.
            ApplyFaunaSpawnControl();
            TickFaunaPurge(dt);
            TickWorldSimAuthority(dt);

            // 2. Kill ComponentIntro, boat entities, and place the client at the Host spawn once
            if (!IsHost && m_clientIntroSuppressionTimer < 3.5f && m_subsystemPlayers?.PlayersData.Count > 0)
            {
                m_clientIntroSuppressionTimer += dt;
                ComponentPlayer lp = m_subsystemPlayers.PlayersData[0].ComponentPlayer;
                if (lp != null)
                {
                    // Cancel ship cutscene at runtime
                    if (lp.Entity != null)
                    {
                        ComponentIntro intro = lp.Entity.FindComponent<ComponentIntro>();
                        if (intro != null)
                        {
                            try
                            {
                                lp.Entity.RemoveComponent(intro);
                                Log.Information("[SC2-NetCore] Removed ComponentIntro from client local player.");
                            }
                            catch (Exception ex)
                            {
                                Log.Warning($"[SC2-NetCore] Notice removing ComponentIntro: {ex.Message}");
                            }
                        }

                        // Force active camera to FppCamera or TppCamera (cancelling IntroCamera)
                        if (lp.GameWidget != null)
                        {
                            var fppCam = lp.GameWidget.FindCamera<FppCamera>(false);
                            if (fppCam != null && lp.GameWidget.ActiveCamera != fppCam)
                            {
                                lp.GameWidget.ActiveCamera = fppCam;
                            }
                        }
                    }

                    // Remove any intro boat entities in world
                    List<Entity> shipsToDespawn = null;
                    foreach (Entity e in Project.Entities)
                    {
                        string templateName = e.ValuesDictionary?.DatabaseObject?.Name ?? string.Empty;
                        if (templateName.Contains("IntroShip") || templateName.Contains("Boat") || e.FindComponent<ComponentIntro>() != null)
                        {
                            if (e != lp.Entity)
                            {
                                shipsToDespawn ??= new List<Entity>();
                                shipsToDespawn.Add(e);
                            }
                        }
                    }
                    if (shipsToDespawn != null)
                    {
                        foreach (Entity ship in shipsToDespawn)
                        {
                            Project.RemoveEntity(ship, true);
                            Log.Information("[SC2-NetCore] Despawned intro boat entity.");
                        }
                    }

                    // Apply the Host spawn exactly once, and only after the cutscene is gone (no
                    // ComponentIntro left and no boat removed this frame). Rewriting Position and
                    // Velocity every frame fought SubsystemBodies and made the client stutter.
                    bool cutsceneCleared = lp.Entity?.FindComponent<ComponentIntro>() == null && shipsToDespawn == null;
                    if (!m_clientSpawnApplied && cutsceneCleared && m_clientSpawnAnchorPosition.HasValue && lp.ComponentBody != null)
                    {
                        lp.ComponentBody.Position = m_clientSpawnAnchorPosition.Value;
                        lp.ComponentBody.Velocity = Vector3.Zero;
                        m_clientSpawnApplied = true;
                        Log.Information($"[SC2-NetCore] Client spawn applied once at {m_clientSpawnAnchorPosition.Value}.");
                    }
                }

                if (m_clientIntroSuppressionTimer >= 3.5f)
                {
                    PendingSpawnHostPosition = null;
                    m_clientSpawnAnchorPosition = null;
                }
            }

            // Periodic Host World Handshake broadcast (every 1.0s, or immediately when
            // TimeOfDayOffset jumps discretely from Creative time switch / sleep).
            if (IsHost)
            {
                m_hostBroadcastTimer += dt;
                bool todOffsetJumped = m_subsystemTimeOfDay != null
                    && (double.IsNaN(m_lastBroadcastTodOffset)
                        || Math.Abs(m_subsystemTimeOfDay.TimeOfDayOffset - m_lastBroadcastTodOffset) > 1e-4);
                if (m_hostBroadcastTimer >= 1.0f || todOffsetJumped)
                {
                    m_hostBroadcastTimer = 0f;
                    if (m_subsystemTimeOfDay != null)
                    {
                        m_lastBroadcastTodOffset = m_subsystemTimeOfDay.TimeOfDayOffset;
                    }
                    BroadcastHostWorldInfo(Project);
                }

                if (IsLanDirectMode)
                {
                    m_lanBeaconRefreshTimer += dt;
                    if (m_lanBeaconRefreshTimer >= 3.0f)
                    {
                        m_lanBeaconRefreshTimer = 0f;
                        RefreshLanHostBeaconMetadata();
                    }
                }
            }

            // Polling 'M' here as well used to stack a second menu on top of the ModLoader's on every press.
            // Teleport directly to remote puppet on PC keyboard 'F7' (with instant fallback to Host spawn)
            bool textBoxFocused = TextBoxWidget.FocusedTextBox != null;
            if (!textBoxFocused && Keyboard.IsKeyDownOnce(Key.F7))
            {
                TryTeleportLocalPlayerToFriendOrHost(out _);
            }

            // Quick Debug Hotkeys
            if (!textBoxFocused && Keyboard.IsKeyDownOnce(Key.F8))
            {
                ComponentPlayer lp = m_subsystemPlayers?.PlayersData.Count > 0 ? m_subsystemPlayers.PlayersData[0].ComponentPlayer : null;
                if (StartLanDirectHost(DefaultLanPort, out string localEp, out string lanErr))
                {
                    lp?.ComponentGui?.DisplaySmallMessage($"[SC2] HOST LAN ACTIVO ({localEp})", Color.White, false, false);
                    Log.Information($"[SC2-NetCore] Host started via F8 on {localEp}");
                }
                else
                {
                    lp?.ComponentGui?.DisplaySmallMessage($"[SC2] {lanErr}", Color.Red, false, false);
                }
            }
            else if (!textBoxFocused && Keyboard.IsKeyDownOnce(Key.F9))
            {
                ComponentPlayer lp = m_subsystemPlayers?.PlayersData.Count > 0 ? m_subsystemPlayers.PlayersData[0].ComponentPlayer : null;
                if (StartLanDirectClient($"127.0.0.1:{DefaultLanPort}", out string normEp, out string lanErr))
                {
                    lp?.ComponentGui?.DisplaySmallMessage($"[SC2] CONECTANDO A HOST LOCAL ({normEp})...", Color.White, false, false);
                    Log.Information($"[SC2-NetCore] Client started via F9 connecting to {normEp}");
                }
                else
                {
                    lp?.ComponentGui?.DisplaySmallMessage($"[SC2] {lanErr}", Color.Red, false, false);
                }
            }
            else if (!textBoxFocused && Keyboard.IsKeyDownOnce(Key.F10))
            {
                // Quick Playit Loopback Test
                NativeBridge.ConnectPlayit("127.0.0.1:28910");
                ComponentPlayer lp = m_subsystemPlayers?.PlayersData.Count > 0 ? m_subsystemPlayers.PlayersData[0].ComponentPlayer : null;
                lp?.ComponentGui?.DisplaySmallMessage("[SC2] Conectando via Playit loopback...", Color.White, false, false);
            }

            if (!NativeBridge.IsNativeCoreReady)
            {
                return;
            }

            // 1. Gather local player state
            if (NativeBridge.GetAssignedPlayerId(out byte assignedId))
            {
                LocalPlayerId = assignedId;
            }

            PlayerStateFFI localState = new()
            {
                PlayerId = LocalPlayerId,
                ActionFlags = 0,
                HeldItemId = 0,
                PosX = 0f,
                PosY = 64f,
                PosZ = 0f,
                Yaw = 0f,
                Pitch = 0f
            };

            if (m_subsystemPlayers != null && m_subsystemPlayers.PlayersData.Count > 0)
            {
                ComponentPlayer localPlayer = m_subsystemPlayers.PlayersData[0].ComponentPlayer;
                if (localPlayer != null && localPlayer.ComponentBody != null)
                {
                    Vector3 pos = localPlayer.ComponentBody.Position;
                    localState.PosX = pos.X;
                    localState.PosY = pos.Y;
                    localState.PosZ = pos.Z;

                    Vector3 euler = localPlayer.ComponentBody.Rotation.ToYawPitchRoll();
                    localState.Yaw = euler.X;

                    // ComponentLocomotion.Update rebuilds the player body as a pure UnitY yaw
                    // quaternion, so the body can never report the aim pitch. LookAngles.Y is where
                    // the engine actually keeps it, in the same radians the puppet re-applies.
                    localState.Pitch = localPlayer.ComponentLocomotion?.LookAngles.Y ?? 0f;

                    byte flags = 0;
                    if (localPlayer.ComponentLocomotion != null && localPlayer.ComponentLocomotion.IsCreativeFlyEnabled)
                    {
                        flags |= 0x01;
                    }

                    if (localPlayer.ComponentMiner != null)
                    {
                        localState.HeldItemId = (ushort)(localPlayer.ComponentMiner.ActiveBlockValue & 0xFFFF);
                        if (localPlayer.ComponentMiner.DigCellFace != null || localPlayer.ComponentMiner.PokingPhase > 0f)
                        {
                            flags |= 0x02; // Bit 1 = swinging / digging
                        }
                    }

                    if (localPlayer.ComponentCreatureModel != null && (localPlayer.ComponentCreatureModel.AttackOrder || localPlayer.ComponentCreatureModel.AttackPhase > 0f))
                    {
                        flags |= 0x02;
                    }

                    localState.ActionFlags = flags;
                }
            }

            // 2. Perform zero-copy FFI sync tick
            nuint remoteCount = 0;
            if (IsRoomActive)
            {
                PlayerStateFFI* pLocal = &localState;
                fixed (PlayerStateFFI* pRemotes = m_remotePlayersBuffer)
                {
                    remoteCount = NativeBridge.sc_rust_sync_tick(pLocal, pRemotes, (nuint)m_remotePlayersBuffer.Length);
                }
            }
            // With no room there is no tick, so activeIds below stays empty and the sweep removes
            // every puppet that survived from the previous session in the same frame.

            // 3. Update or instantiate remote player puppets (Zero Split-Screen)
            TickSpawnRetryBackoff(dt);
            HashSet<byte> activeIds = new();
            for (nuint i = 0; i < remoteCount; i++)
            {
                ref readonly PlayerStateFFI remoteState = ref m_remotePlayersBuffer[i];

                // CRITICAL FILTER: skip only our own echo. Both roles used to assume id 0 locally,
                // so the client threw away every Host packet (the Host's wire id is 0) and showed
                // REMOTOS: 0 while the Host happily rendered the client.
                if (remoteState.PlayerId == LocalPlayerId)
                {
                    continue;
                }
                if (IsHost && IsPeerRecentlyKicked(remoteState.PlayerId))
                {
                    continue;
                }

                activeIds.Add(remoteState.PlayerId);

                if (m_puppets.TryGetValue(remoteState.PlayerId, out RemotePlayerPuppet puppet))
                {
                    Vector3 prevPos = puppet.Body != null ? puppet.Body.Position : Vector3.Zero;
                    puppet.UpdateState(remoteState, dt);
                    TickPuppetFootsteps(puppet, in remoteState, prevPos, dt);
                }
                else
                {
                    if (m_spawnRetryTimers.ContainsKey(remoteState.PlayerId))
                    {
                        continue;
                    }

                    RemotePlayerPuppet newPuppet = RemotePlayerPuppet.Spawn(Project, remoteState.PlayerId, remoteState);
                    if (newPuppet != null)
                    {
                        m_puppets.Add(remoteState.PlayerId, newPuppet);
                        m_spawnRetryTimers.Remove(remoteState.PlayerId);
                        ApplyCachedAppearanceToPuppet(remoteState.PlayerId, newPuppet);

                        // A puppet just materialised for a remote player: on the Host that is a Client
                        // which has completed the handshake and appeared in the world, so it is missing
                        // everything built before it joined. Run a quick baseline catch-up for any
                        // unscanned chunks nearby before queueing the SC-VoxelDB 0x0D snapshot.
                        if (IsHost)
                        {
                            Vector3 peerPos = newPuppet.Body != null ? newPuppet.Body.Position : Vector3.Zero;
                            SanitizePersistedFireCellsInLoadedChunks(broadcastToPeers: false);
                            ScanImmediateBaselineBeforePeerSync(peerPos);
                            int queuedPackets = NativeBridge.VoxelQueueFullSyncForPeer(remoteState.PlayerId);
                            if (queuedPackets >= 0)
                            {
                                Log.Information($"[SC2-NetCore] Client {remoteState.PlayerId} joined: queued {queuedPackets} compressed 0x0D sub-chunk packets from SC-VoxelDB.");
                            }
                            else
                            {
                                Log.Warning($"[SC2-NetCore] Client {remoteState.PlayerId} joined: failed to queue SC-VoxelDB full sync (rc={queuedPackets}).");
                            }
                            SendPickablesSnapshotToPeer(remoteState.PlayerId, peerPos);
                            SendContainersSnapshotToPeer(remoteState.PlayerId, peerPos);
                            SendProjectilesSnapshotToPeer(remoteState.PlayerId, peerPos);
                            SendCreaturesSnapshotToPeer(remoteState.PlayerId, peerPos);
                            SendPvpConfigToPeer(remoteState.PlayerId);
                            SendHostVitalSnapshotToRoom();
                            OnHostSocialPeerJoined(remoteState.PlayerId);
                        }
                    }
                    else
                    {
                        m_spawnRetryTimers[remoteState.PlayerId] = SpawnRetryDelaySeconds;
                    }
                }
            }

            // Remove disconnected puppets
            List<byte> toRemove = null;
            foreach (byte id in m_puppets.Keys)
            {
                if (!activeIds.Contains(id))
                {
                    toRemove ??= new List<byte>();
                    toRemove.Add(id);
                }
            }
            if (toRemove != null)
            {
                foreach (byte id in toRemove)
                {
                    m_puppets[id].Despawn(Project);
                    m_puppets.Remove(id);
                    m_hostMeleeLastAttackTime.Remove(id);
                    m_hostCreatureLastAttackTime.Remove(id);
                    if (IsHost)
                    {
                        NativeBridge.VoxelResetPeerSync(id);
                        OnHostSocialPeerLeft(id);
                    }
                }
            }

            if (m_spawnRetryTimers.Count > 0)
            {
                m_staleRetryIds.Clear();
                foreach (byte id in m_spawnRetryTimers.Keys)
                {
                    if (!activeIds.Contains(id)) m_staleRetryIds.Add(id);
                }
                foreach (byte id in m_staleRetryIds) m_spawnRetryTimers.Remove(id);
            }

            // 3b. Preexisting-world baseline seed-diff scanner (solo or Host only; time-budgeted).
            if (!IsRoomActive || IsHost)
            {
                TickHostBaselineScan(dt);
            }

            // 3c. Poll & dispatch discrete world events (0x0E) BEFORE draining 0x02 block mutations so
            // an incoming Host ExplosionFx registers the Client's remote explosion volume ahead of the
            // same frame's crater cell removals (preventing phantom DestroyCell drops).
            TickLocalAndRemoteEvents(dt);

            // 4. Drain incoming SC-VoxelDB sub-chunk deltas (direct chunk injection) and live remote
            // block mutations into terrain. The re-entry depth is held across the live ChangeCell/
            // DestroyCell drain so nested block behaviors never echo a peer's write back onto the wire.
            if (IsRoomActive && m_subsystemTerrain != null)
            {
                ApplyIncomingVoxelDeltasBatch();
                TickRemeshBudget();

                m_remoteBlockSoundsThisFrame = 0;
                s_terrainApplyDepth++;
                try
                {
                    int rounds = 0;
                    nuint polledBlocks;
                    do
                    {
                        // Pinned only across the copy out of native memory: the drain then hands cells
                        // to the engine, which allocates, and a buffer held pinned across that would
                        // stall a compacting collection for no reason.
                        fixed (BlockChangeFFI* pBlocks = m_blockChangesBuffer)
                        {
                            polledBlocks = NativeBridge.sc_rust_poll_block_changes(pBlocks, (nuint)m_blockChangesBuffer.Length);
                        }

                        for (nuint i = 0; i < polledBlocks; i++)
                        {
                            ApplyRemoteBlockChange(m_blockChangesBuffer[i]);
                        }
                        rounds++;
                    }
                    while (polledBlocks == (nuint)m_blockChangesBuffer.Length && rounds < DrainMaxRounds);
                }
                finally
                {
                    s_terrainApplyDepth--;
                }
            }
            else if (!IsRoomActive)
            {
                if (m_deferredChunkEdits.Count > 0) m_deferredChunkEdits.Clear();
                if (m_pendingRemeshChunks.Count > 0) m_pendingRemeshChunks.Clear();
                TickSoloWalFlush(dt);
            }

            // 4b. Authoritative ground-item (Pickables) synchronization via Packet 0x0B (Phase 12.1).
            TickAuthoritativePickables(dt);

            // 4c. Authoritative containers (Chest/Furnace/Dispenser) & Signs via Packet 0x10 (Phase 12.2).
            TickAuthoritativeContainers(dt);

            // 4d. Authoritative projectiles (0x11) & combat/damage/vitals/PvP (0x12) (Phase 12.3).
            TickAuthoritativeProjectiles(dt);
            TickAuthoritativeCombat(dt);

            // 4e. Authoritative fauna & living creatures (0x0C) (Phase 13).
            TickAuthoritativeCreatures(dt);

            // 4f. Authoritative room social, chat, profiles, persistence & UX (0x0F) (Phase 14).
            TickRoomSocial(dt);

            // 4g. Fulfill deferred death-screen "Ir al Host" teleport on the first living frame after respawn.
            if (s_pendingRespawnTeleportToHost && IsRoomActive && !IsHost)
            {
                ComponentPlayer aliveLp = GetLocalPlayerForEvents();
                if (aliveLp?.ComponentBody != null
                    && aliveLp.ComponentHealth != null
                    && aliveLp.ComponentHealth.Health > 0f
                    && aliveLp.Entity?.FindComponent<ComponentIntro>() == null)
                {
                    if (TryTeleportLocalPlayerToFriendOrHost(out _))
                    {
                        s_pendingRespawnTeleportToHost = false;
                    }
                }
            }

            // 5. Update Real-time Network Telemetry (Ping RTT, Peers, Status)
            NativeBridge.GetNetworkStats(out uint ping, out uint peers, out byte status);
            PingMs = ping;
            ConnectedPeers = peers;
            NetworkStatus = status;

            // 6. Detect Player Connection / Disconnection events & 7. Periodic In-Game Telemetry Log
            TickConnectionBannersAndTelemetry(dt);
        }
    }
}
