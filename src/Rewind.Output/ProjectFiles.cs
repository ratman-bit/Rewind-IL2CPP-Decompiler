using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security;
using System.Text;
using ICSharpCode.Decompiler.CSharp;
using Rewind.Model;

namespace Rewind.Output;

/// <summary>
/// Writes a C# project for each assembly whose source was written, and a solution of them, so that an IDE finds its
/// way from a use to a declaration across the whole game.
///
/// A project refers to the projects of the assemblies its own refers to, and to the rebuilt assembly where there is no
/// project of it (its source was not asked for) or where the reference would close a circle, which assemblies may do
/// and projects may not (System and System.Xml each use the other). The class library is the game's own - its
/// mscorlib, not the .NET SDK's - so what the source names is what was there.
/// </summary>
internal static class ProjectFiles
{
    /// <summary>Writes them; the solution's path. <paramref name="written"/>: each assembly that has source, and its rebuilt file.</summary>
    public static string Write(Il2CppModel model, IReadOnlyList<(AssemblyModel Assembly, string Path)> written, string outputDirectory, string sourceDirectory, LanguageVersion language)
    {
        var projects = written.ToDictionary(w => w.Assembly.Name, w => w, StringComparer.OrdinalIgnoreCase);
        var files = model.Assemblies.ToDictionary(a => a.Index, a => a.ImageName.Length != 0 ? a.ImageName : a.Name + ".dll");
        // Who refers to whom: what the metadata says first, then what the recovered code names besides (it holds code
        // the compiler pasted in from other assemblies).
        var references = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (assembly, path) in written)
        {
            List<string> names = assembly.References.Select(r => r.Name).ToList();
            // (The class library itself, which refers to nothing, stays so: the compiler knows it by that.)
            if (names.Count != 0)
                foreach (string more in Named(path))
                    if (!names.Contains(more, StringComparer.OrdinalIgnoreCase)) names.Add(more);
            names.RemoveAll(n => string.Equals(n, assembly.Name, StringComparison.OrdinalIgnoreCase));
            references[assembly.Name] = names;
        }
        var linked = projects.Keys.ToDictionary(k => k, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        bool Reaches(string from, string to, HashSet<string> seen) =>
            string.Equals(from, to, StringComparison.OrdinalIgnoreCase) || (seen.Add(from) && linked[from].Any(next => Reaches(next, to, seen)));
        for (int place = 0; ; place++)
        {
            bool any = false;
            foreach (var (assembly, _) in written)
            {
                if (place >= references[assembly.Name].Count) continue;
                any = true;
                string to = references[assembly.Name][place];
                if (projects.ContainsKey(to) && !Reaches(to, assembly.Name, new HashSet<string>(StringComparer.OrdinalIgnoreCase))) linked[assembly.Name].Add(to);
            }
            if (!any) break;
        }

        foreach (var (assembly, _) in written)
        {
            var xml = new StringBuilder();
            xml.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
            xml.AppendLine("  <PropertyGroup>");
            xml.AppendLine("    <TargetFramework>netstandard2.1</TargetFramework>");
            xml.AppendLine($"    <AssemblyName>{SecurityElement.Escape(assembly.Name)}</AssemblyName>");
            xml.AppendLine("    <RootNamespace></RootNamespace>");
            xml.AppendLine($"    <LangVersion>{Version(language)}</LangVersion>");
            xml.AppendLine("    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>");
            xml.AppendLine("    <Nullable>disable</Nullable>");
            xml.AppendLine("    <ImplicitUsings>disable</ImplicitUsings>");
            xml.AppendLine("    <GenerateAssemblyInfo>false</GenerateAssemblyInfo>");
            xml.AppendLine("    <GenerateTargetFrameworkAttribute>false</GenerateTargetFrameworkAttribute>");
            xml.AppendLine("    <!-- The game's own class library, not .NET's. -->");
            xml.AppendLine("    <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>");
            xml.AppendLine("    <NoStdLib>true</NoStdLib>");
            xml.AppendLine("    <NoCompilerStandardLib>true</NoCompilerStandardLib>");
            xml.AppendLine("    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>");
            xml.AppendLine("  </PropertyGroup>");
            List<string> names = references[assembly.Name];
            if (names.Count != 0)
            {
                xml.AppendLine("  <ItemGroup>");
                foreach (string name in names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                {
                    string shown = SecurityElement.Escape(name)!;
                    if (linked[assembly.Name].Contains(name)) xml.AppendLine($"    <ProjectReference Include=\"../{shown}/{shown}.csproj\" />");
                    else if (model.Assemblies.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)) is { } other)
                        xml.AppendLine($"    <Reference Include=\"{shown}\" HintPath=\"../../assemblies/{SecurityElement.Escape(files[other.Index])}\" Private=\"false\" />");
                }
                xml.AppendLine("  </ItemGroup>");
            }
            xml.AppendLine("</Project>");
            string folder = Path.Combine(sourceDirectory, assembly.Name);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, assembly.Name + ".csproj"), xml.ToString());
        }

        var solution = new StringBuilder();
        solution.AppendLine("<Solution>");
        foreach (string name in projects.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            solution.AppendLine($"  <Project Path=\"src/{SecurityElement.Escape(name)}/{SecurityElement.Escape(name)}.csproj\" />");
        solution.AppendLine("</Solution>");
        string title = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputDirectory)));
        string file = Path.Combine(outputDirectory, (title.Length != 0 ? title : "out") + ".slnx");
        File.WriteAllText(file, solution.ToString());
        return file;
    }

    /// <summary>The assemblies a rebuilt one refers to.</summary>
    private static List<string> Named(string path)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(path));
            MetadataReader reader = pe.GetMetadataReader();
            return reader.AssemblyReferences.Select(h => reader.GetString(reader.GetAssemblyReference(h).Name)).ToList();
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>A C# version as a project names it: "9.0", "latest".</summary>
    private static string Version(LanguageVersion language)
    {
        string text = language.ToString();
        if (!text.StartsWith("CSharp", StringComparison.Ordinal)) return "latest";
        string[] parts = text["CSharp".Length..].Split('_');
        return parts.Length > 1 ? parts[0] + "." + parts[1] : parts[0] + ".0";
    }
}
