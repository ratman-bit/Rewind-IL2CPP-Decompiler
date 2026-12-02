using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Rewind.Lab;

/// <summary>il &lt;assembly&gt; &lt;type name part&gt; &lt;method name part&gt;: the IL of matching methods of a rebuilt assembly, instruction by instruction.</summary>
internal static class IlDump
{
    public static int Run(string assemblyPath, string typePart, string methodPart)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(assemblyPath);
        int shown = 0;
        foreach (TypeDefinition type in assembly.MainModule.GetTypes())
        {
            if (!type.FullName.Contains(typePart, StringComparison.Ordinal)) continue;
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.Name.Contains(methodPart, StringComparison.Ordinal) || !method.HasBody) continue;
                Console.WriteLine($"=== {method.FullName}");
                foreach (VariableDefinition v in method.Body.Variables) Console.WriteLine($"    local {v.Index}: {v.VariableType.FullName}");
                foreach (Instruction i in method.Body.Instructions) Console.WriteLine("  " + i);
                if (++shown >= 6) return 0;
            }
        }
        return 0;
    }
}
