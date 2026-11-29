using System;
using System.IO;
using System.Linq;
using Mono.Cecil;

namespace InspectSC
{
    class Program
    {
        static void Main(string[] args)
        {
            string dllPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "csharp_bridge", "libs", "Survivalcraft.dll"));
            if (!File.Exists(dllPath))
            {
                dllPath = Path.GetFullPath(Path.Combine("csharp_bridge", "libs", "Survivalcraft.dll"));
            }
            if (!File.Exists(dllPath))
            {
                Console.Error.WriteLine($"Survivalcraft.dll not found at {dllPath}");
                Environment.ExitCode = 1;
                return;
            }

            Console.WriteLine($"[inspect_sc] Inspecting IL from: {dllPath}");
            using var asm = AssemblyDefinition.ReadAssembly(dllPath);

            InspectType(asm, "Game.TerrainChunk");
            InspectType(asm, "Game.TerrainChunkState");
            InspectMethodIL(asm, "Game.TerrainChunk", "CalculateCellIndex");
            InspectMethodIL(asm, "Game.TerrainChunk", "SetCellValueFast");
            InspectMethodIL(asm, "Game.TerrainUpdater", "DowngradeChunkNeighborhoodState");
            InspectMethodIL(asm, "Game.SubsystemTerrain", "ChangeCell");
        }

        static void InspectType(AssemblyDefinition asm, string fullName)
        {
            var type = asm.MainModule.GetType(fullName);
            Console.WriteLine($"\n=== TYPE: {fullName} ===");
            if (type == null)
            {
                Console.WriteLine("  <NOT FOUND>");
                return;
            }

            if (type.IsEnum)
            {
                foreach (var f in type.Fields.Where(f => f.IsStatic))
                {
                    Console.WriteLine($"  ENUM {f.Name} = {f.Constant}");
                }
                return;
            }

            foreach (var f in type.Fields)
            {
                string constant = f.HasConstant ? $" = {f.Constant}" : "";
                Console.WriteLine($"  FIELD {f.Attributes} {f.FieldType.FullName} {f.Name}{constant}");
            }
        }

        static void InspectMethodIL(AssemblyDefinition asm, string typeName, string methodName)
        {
            var type = asm.MainModule.GetType(typeName);
            if (type == null) return;

            foreach (var m in type.Methods.Where(m => m.Name == methodName))
            {
                string parameters = string.Join(", ", m.Parameters.Select(p => $"{p.ParameterType.Name} {p.Name}"));
                Console.WriteLine($"\n=== METHOD IL: {typeName}.{methodName}({parameters}) ===");
                if (m.HasBody)
                {
                    foreach (var ins in m.Body.Instructions)
                    {
                        Console.WriteLine($"  {ins}");
                    }
                }
            }
        }
    }
}
