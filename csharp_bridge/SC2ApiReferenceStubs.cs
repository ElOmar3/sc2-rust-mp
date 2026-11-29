#if SC2_EXTERNAL_REFS
// =============================================================================
// SC2-NetCore — Survivalcraft 2 External References Mode
// Real SC-API assemblies (Engine.dll, EntitySystem.dll, Survivalcraft.dll) are linked.
// ModLoader and all game classes are directly imported from Survivalcraft.dll.
// =============================================================================
#else
// =============================================================================
// SC2-NetCore — Standalone Fallback Reference Stubs
// Used when real game binaries are not present in `csharp_bridge/libs/`.
// =============================================================================

using System;
using System.Collections.Generic;

namespace Engine
{
    /// <summary>Compile-only mirror of the real read-only wrapper returned by DialogsManager.Dialogs.</summary>
    public class ReadOnlyList<T> : IReadOnlyList<T>
    {
        private readonly IList<T> m_items = new List<T>();

        public int Count => m_items.Count;
        public T this[int index] => m_items[index];

        public IEnumerator<T> GetEnumerator() => m_items.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public struct Vector2
    {
        public float X;
        public float Y;

        public Vector2(float x, float y)
        {
            X = x;
            Y = y;
        }
    }

    public struct Vector3
    {
        public float X;
        public float Y;
        public float Z;

        public Vector3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }
    }

    public struct Point3
    {
        public int X;
        public int Y;
        public int Z;

        public Point3(int x, int y, int z)
        {
            X = x;
            Y = y;
            Z = z;
        }
    }

    public struct Quaternion
    {
        public float X;
        public float Y;
        public float Z;
        public float W;

        public Quaternion(float x, float y, float z, float w)
        {
            X = x;
            Y = y;
            Z = z;
            W = w;
        }

        public static Quaternion CreateFromYawPitchRoll(float yaw, float pitch, float roll)
        {
            float cy = MathF.Cos(yaw * 0.5f);
            float sy = MathF.Sin(yaw * 0.5f);
            float cp = MathF.Cos(pitch * 0.5f);
            float sp = MathF.Sin(pitch * 0.5f);
            float cr = MathF.Cos(roll * 0.5f);
            float sr = MathF.Sin(roll * 0.5f);

            return new Quaternion(
                cy * sp * cr + sy * cp * sr,
                sy * cp * cr - cy * sp * sr,
                cy * cp * sr - sy * sp * cr,
                cy * cp * cr + sy * sp * sr
            );
        }

        public Vector3 ToYawPitchRoll()
        {
            float pitch = MathF.Asin(Math.Clamp(2.0f * (W * Y - Z * X), -1.0f, 1.0f));
            float yaw = MathF.Atan2(2.0f * (W * X + Y * Z), 1.0f - 2.0f * (X * X + Y * Y));
            float roll = MathF.Atan2(2.0f * (W * Z + X * Y), 1.0f - 2.0f * (Y * Y + Z * Z));
            return new Vector3(yaw, pitch, roll);
        }
    }

    public static class Log
    {
        public static void Information(string message) => Console.WriteLine($"[INFO] {message}");
        public static void Warning(string message) => Console.WriteLine($"[WARN] {message}");
        public static void Error(string message) => Console.Error.WriteLine($"[ERROR] {message}");
    }
}

namespace Engine.Input
{
    public enum Key
    {
        None = 0,
        M,
        F8,
        F9,
        F10,
        Escape,
        Enter,
        Space
    }

    public static class Keyboard
    {
        public static bool IsKeyDownOnce(Key key) => false;
        public static bool IsKeyDown(Key key) => false;
    }
}

namespace Engine.Graphics
{
}

namespace TemplatesDatabase
{
    public class ValuesDictionary : Dictionary<string, object> { }
}

namespace GameEntitySystem
{
    using TemplatesDatabase;

    public class Project
    {
        private readonly Dictionary<Type, Subsystem> m_subsystems = new();

        public T FindSubsystem<T>(bool throwOnError = true) where T : class
        {
            if (m_subsystems.TryGetValue(typeof(T), out Subsystem s))
                return s as T;
            return null;
        }

        public void RegisterSubsystem<T>(T subsystem) where T : Subsystem
        {
            m_subsystems[typeof(T)] = subsystem;
            subsystem.Project = this;
        }

        public void AddEntity(Entity entity)
        {
            entity.Project = this;
        }

        public void RemoveEntity(Entity entity, bool dispose = true)
        {
            entity.Project = null;
        }
    }

    public class Entity
    {
        public Project Project { get; internal set; }
        private readonly Dictionary<Type, Component> m_components = new();

        public T FindComponent<T>(bool throwOnError = false) where T : Component
        {
            if (m_components.TryGetValue(typeof(T), out Component c))
                return c as T;
            return null;
        }

        public void AddComponent<T>(T component) where T : Component
        {
            m_components[typeof(T)] = component;
            component.Entity = this;
            component.Project = Project;
        }
    }

    public abstract class Component
    {
        public Entity Entity { get; internal set; }
        public Project Project { get; internal set; }
    }

    public abstract class Subsystem
    {
        public Project m_project;
        public Project Project { get => m_project; internal set => m_project = value; }

        protected internal virtual void Load(ValuesDictionary valuesDictionary) { }
        public virtual void Dispose() { }
    }
}

namespace Game
{
    using Engine;
    using GameEntitySystem;
    using TemplatesDatabase;

    public enum UpdateOrder
    {
        First = 0,
        Default = 1,
        Last = 2
    }

    public interface IUpdateable
    {
        UpdateOrder UpdateOrder { get; }
        void Update(float dt);
    }

    public enum WidgetAlignment
    {
        Near = 0,
        Center = 1,
        Far = 2
    }

    public enum LayoutDirection
    {
        Horizontal = 0,
        Vertical = 1
    }

    public class Widget
    {
        public Vector2 Size { get; set; }
        public WidgetAlignment HorizontalAlignment { get; set; } = WidgetAlignment.Center;
        public WidgetAlignment VerticalAlignment { get; set; } = WidgetAlignment.Center;
        public Vector2 Margin { get; set; }
    }

    public class WidgetsList : List<Widget> { }

    public class ContainerWidget : Widget
    {
        public readonly WidgetsList Children = new WidgetsList();
    }

    public class CanvasWidget : ContainerWidget { }

    public class StackPanelWidget : ContainerWidget
    {
        public LayoutDirection Direction { get; set; } = LayoutDirection.Vertical;
    }

    public class LabelWidget : Widget
    {
        public string Text { get; set; } = string.Empty;
    }

    public class ButtonWidget : Widget
    {
        public string Text { get; set; } = string.Empty;
        public bool IsClicked { get; set; }
    }

    public class BevelledButtonWidget : ButtonWidget { }

    public class Dialog
    {
        public readonly WidgetsList Children = new WidgetsList();
        public virtual void Update() { }
    }

    public class TextBoxDialog : Dialog
    {
        public TextBoxDialog(string title, string defaultText, int maxLength, Action<string> onOk) { }
    }

    public static class DialogsManager
    {
        public static Engine.ReadOnlyList<Dialog> Dialogs => new Engine.ReadOnlyList<Dialog>();
        public static void ShowDialog(object parent, Dialog dialog) { }
        public static void HideDialog(Dialog dialog) { }
    }

    public class ComponentBody : Component
    {
        public Vector3 Position { get; set; }
        public Quaternion Rotation { get; set; }
    }

    public class ComponentCreatureModel : Component
    {
        public Quaternion EyeRotation { get; set; }
        public bool AttackOrder { get; set; }
    }

    public class ComponentInput : Component
    {
        public bool IsActive { get; set; } = true;
    }

    public class ComponentLocomotion : Component
    {
        public bool IsCreativeFlyEnabled { get; set; }
    }

    public class ComponentPlayer : Component
    {
        public ComponentBody ComponentBody { get; set; }
        public ComponentLocomotion ComponentLocomotion { get; set; }
        public ComponentMiner ComponentMiner { get; set; }
    }

    public interface IInventory
    {
        int SlotsCount { get; }
        int ActiveSlotIndex { get; set; }
        int GetSlotValue(int slotIndex);
        int GetSlotCount(int slotIndex);
        void AddSlotItems(int slotIndex, int value, int count);
        int RemoveSlotItems(int slotIndex, int count);
    }

    public class ComponentMiner : Component
    {
        public ComponentPlayer ComponentPlayer { get; set; }
        public int ActiveBlockValue { get; set; }
        public CellFace? DigCellFace { get; set; }
        public float PokingPhase { get; set; }
        public IInventory Inventory { get; set; }
    }

    public class PlayerData
    {
        public ComponentPlayer ComponentPlayer { get; set; }
    }

    public class SubsystemPlayers : Subsystem
    {
        public List<PlayerData> PlayersData { get; } = new List<PlayerData>();
    }

    public class TerrainChunk
    {
        public void SetCellValueFast(int x, int y, int z, int value) { }
    }

    public class Terrain
    {
        public TerrainChunk GetChunkAtCoords(int chunkX, int chunkZ) => new TerrainChunk();
    }

    public class SubsystemTerrain : Subsystem
    {
        public Terrain Terrain { get; } = new Terrain();
        public void ChangeCell(int x, int y, int z, int value, bool setupDrop = false) { }
    }

    public struct CellFace
    {
        public int X;
        public int Y;
        public int Z;
        public int Face;
    }

    public struct TerrainRaycastResult
    {
        public CellFace CellFace { get; set; }
    }

    public static class DatabaseManager
    {
        public static Entity CreateEntity(Project project, string templateName, bool throwOnError)
        {
            var entity = new Entity { Project = project };
            entity.AddComponent(new ComponentBody());
            entity.AddComponent(new ComponentCreatureModel());
            entity.AddComponent(new ComponentInput());
            entity.AddComponent(new ComponentMiner());
            return entity;
        }
    }

    public class MainMenuScreen : Screen { }
    public class SubsystemUpdate : Subsystem
    {
        public void AddUpdateable(IUpdateable updateable) { }
    }

    public static class ModsManager
    {
        public static void RegisterHook(string hookName, ModLoader modLoader) { }
        public static void RegisterHook(string hookName, ModLoader modLoader, int priority) { }
    }

    public abstract class ModLoader
    {
        public virtual void __ModInitialize() { }
        public virtual void OnMainMenuScreenCreated(MainMenuScreen mainMenuScreen, StackPanelWidget leftBottomBar, StackPanelWidget rightBottomBar) { }
        public virtual void OnMainMenuScreenUpdate(MainMenuScreen mainMenuScreen, StackPanelWidget leftBottomBar, StackPanelWidget rightBottomBar) { }
        public virtual void BeforeWidgetUpdate(Widget widget) { }
        public virtual void AfterWidgetUpdate(Widget widget) { }
        public virtual void OnProjectLoaded(Project project) { }
        public virtual void OnProjectDisposed() { }
        public virtual void SubsystemUpdate(float dt) { }
        public virtual void SubsystemUpdate(SubsystemUpdate subsystemUpdate, float dt) { }
        public virtual void TerrainChangeCell(SubsystemTerrain subsystemTerrain, int x, int y, int z, int value, out bool skip) { skip = false; }
    }
}
#endif
