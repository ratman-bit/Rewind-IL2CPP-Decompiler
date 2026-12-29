using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Text;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.OutputVisitor;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;
using Rewind.Analysis;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Recover;
using Rewind.Model;

namespace Rewind.Output;

public sealed class DecompileOptions
{
    public string OutputDirectory = "out";
    /// <summary>Assemblies whose method bodies are recovered; null means all of them.</summary>
    public Func<AssemblyModel, bool>? Assemblies;
    /// <summary>Also turn the rebuilt assemblies into C# source files.</summary>
    public bool WriteSource = true;
    /// <summary>Also write a C# project for each assembly with source and a solution of them (see ProjectFiles).</summary>
    public bool WriteProjects = true;
    /// <summary>
    /// The C# version the source is written in. A game's source compiled with the compiler of its Unity version
    /// (C# 9 for Unity 2021.2 and later), and source that is to go back into such a project must not use anything
    /// newer (the unsigned shift operator, file-scoped namespaces, ...).
    /// </summary>
    public LanguageVersion Language = LanguageVersion.Latest;
    /// <summary>
    /// Write iterators and async methods as the state machine classes the compiler made of them, instead of
    /// turning them back into "yield return" and "await". That turning back succeeds only where the recovered
    /// code has exactly the shape the C# compiler gives such a class; the class itself is always what ran.
    /// </summary>
    public bool StateMachines;
    /// <summary>
    /// Write every name that is no C# identifier (what the compiler makes up for generated members, what a
    /// renaming tool left) as a legal one in the source, and list them in name-map.tsv (see NameSanitizer). The
    /// rebuilt assemblies keep the metadata's names.
    /// </summary>
    public bool SanitizeNames;
    /// <summary>
    /// How many threads recover method bodies; zero for the default (REWIND_THREADS, else one per processor).
    /// What comes out is the same for any number.
    /// </summary>
    public int Threads;
    public Action<string> Log = _ => { };
}

public sealed class DecompileResult
{
    public int Methods, Recovered, Clean, WithGaps, NotEmitted, Crashed;
    /// <summary>Methods of generic types and generic methods: with a body their reference-type instantiations share, and how many of those were recovered completely.</summary>
    public int GenericShared, GenericClean, GenericWithGaps;
    public int Types, TypesWithErrors;
    public Dictionary<string, int> EmitFailures = [];
    public List<string> AssembliesWritten = [];
}

/// <summary>Runs the whole pipeline: recover method bodies, rebuild the assemblies with them, write C# source.</summary>
public static class Decompiler
{
    public static DecompileResult Run(Il2CppModel model, ProgramAnalysis? program, DecompileOptions options)
    {
        var result = new DecompileResult();
        var sw = Stopwatch.StartNew();
        var emitter = new AssemblyEmitter(model);
        emitter.Build();
        options.Log($"rebuilt {model.Assemblies.Length} assemblies ({sw.ElapsedMilliseconds} ms)");

        var selected = new HashSet<AssemblyModel>(model.Assemblies.Where(a => options.Assemblies?.Invoke(a) ?? true));
        var report = new StringBuilder();

        if (program != null)
        {
            sw.Restart();
            foreach (Rewind.Analysis.Runtime.PInvokeImport import in program.PInvokeDeclarations) emitter.SetImport(import);
            foreach (var (declaration, symbol) in program.LinkedImports) emitter.SetEntryPoint(declaration, symbol);
            var bodies = new BodyEmitter(emitter, model) { RawAllocator = program.RawAllocator, TypeFromHandle = program.TypeFromHandle };
            bool genericBodies = Environment.GetEnvironmentVariable("REWIND_NO_GENERIC_BODIES") == null;
            bool genericGaps = Environment.GetEnvironmentVariable("REWIND_NO_GENERIC_GAPS") == null;
            // What is to be recovered, in the order of the methods: a method's own code, or - for a generic
            // definition, which has no single compiled body, only its instantiations have - the one that its
            // instantiations over reference types share. That one does the same whatever those types are:
            // recovered with the definition's own type parameters as the arguments, it is the definition's body.
            // Where parts of it are left open they are marked as in any other method (the placeholder said
            // nothing of what the method does; what was recovered around a gap does).
            var work = new List<(MethodDef Method, MethodInst? Shared)>();
            foreach (MethodDef method in model.Methods)
            {
                if (!selected.Contains(method.DeclaringType.Assembly)) continue;
                if (!AssemblyEmitter.HasIlBody(method)) continue;
                if (method.DeclaringType.GenericParameters.Length != 0 || method.GenericParameters.Length != 0)
                {
                    if (genericBodies && SharedBody(model, program, method) is { } open) work.Add((method, open));
                }
                else if (method.Address != 0) work.Add((method, null));
            }
            // (Most of the time a big game takes goes by here: said how far it is.)
            int told = 0;
            void Progress(int done)
            {
                int tenth = (int)(10L * done / Math.Max(1, work.Count));
                if (work.Count < 5000 || tenth <= told || tenth >= 10) return;
                told = tenth;
                options.Log($"progress: {tenth * 10}% of the methods recovered ({done} of {work.Count}, {sw.Elapsed.TotalSeconds:F0} s)");
            }
            // Recovered on several threads; written into the assemblies, counted and reported here, one after
            // the other in the order of the methods, so that the output does not depend on the threads.
            RecoveryThreads.Run(program, work.Count, options.Threads,
                (pipeline, i) =>
                {
                    try
                    {
                        return (Recovered: work[i].Shared is { } open ? pipeline.Recover(open) : pipeline.Recover(work[i].Method), Failure: (Exception?)null);
                    }
                    catch (Exception e)
                    {
                        return (Recovered: (HMethod?)null, Failure: e);
                    }
                },
                (i, recovered) =>
                {
                    Progress(i);
                    MethodDef method = work[i].Method;
                    if (work[i].Shared != null)
                    {
                        result.GenericShared++;
                        try
                        {
                            if (recovered.Failure != null) throw recovered.Failure;
                            HMethod generic = recovered.Recovered!;
                            if (generic.Problems.Count != 0)
                            {
                                report.AppendLine($"generic, gaps\t{method.FullName}\t{string.Join(" | ", generic.Problems.Distinct().Take(6))}");
                                if (!genericGaps) return;
                            }
                            string? refused = bodies.Emit(method, generic);
                            if (refused != null) report.AppendLine($"generic, not emitted\t{method.FullName}\t{refused}");
                            else if (generic.Problems.Count == 0) result.GenericClean++;
                            else result.GenericWithGaps++;
                        }
                        catch (Exception e)
                        {
                            report.AppendLine($"generic, failed\t{method.FullName}\t{e.GetType().Name}: {e.Message}");
                        }
                        return;
                    }
                    result.Methods++;
                    try
                    {
                        if (recovered.Failure != null) throw recovered.Failure;
                        HMethod h = recovered.Recovered!;
                        result.Recovered++;
                        string? why = bodies.Emit(method, h);
                        if (why != null)
                        {
                            result.NotEmitted++;
                            result.EmitFailures[why] = result.EmitFailures.GetValueOrDefault(why) + 1;
                            report.AppendLine($"not emitted\t{method.FullName}\t{why}");
                        }
                        else if (h.Problems.Count == 0) result.Clean++;
                        else
                        {
                            result.WithGaps++;
                            report.AppendLine($"gaps\t{method.FullName}\t{string.Join(" | ", h.Problems.Distinct().Take(6))}");
                        }
                    }
                    catch (Exception e)
                    {
                        result.Crashed++;
                        report.AppendLine($"failed\t{method.FullName}\t{e.GetType().Name}: {e.Message}");
                    }
                }, i => work[i].Method.FullName);
            // The constructors of base classes that lie in assemblies not asked for, where all they do is fill the
            // object with constants (or nothing at all): written as what they are. A constructor that calls one
            // of them may run it first with the same result, which is what C# asks of a constructor - and the
            // source step tells by the code of the constructor called (ConstructorInitializers.PlaceCalls).
            int baseBodies = 0;
            if (selected.Count != model.Assemblies.Length && Environment.GetEnvironmentVariable("REWIND_NO_BASE_CONSTRUCTOR_BODIES") == null)
            {
                var seen = new HashSet<TypeDef>();
                var above = new List<(MethodDef Method, MethodInst? Shared)>();
                foreach (TypeDef type in model.Types)
                {
                    if (!selected.Contains(type.Assembly) || type.IsValueType) continue;
                    int guard = 0;
                    for (TypeDef? t = type.BaseType?.Definition; t != null && guard++ < 64 && seen.Add(t); t = t.BaseType?.Definition)
                    {
                        if (selected.Contains(t.Assembly)) continue;
                        foreach (MethodDef m in t.Methods)
                        {
                            if (m.Name != ".ctor" || m.IsStatic || !AssemblyEmitter.HasIlBody(m)) continue;
                            if (t.GenericParameters.Length != 0)
                            {
                                if (genericBodies && SharedBody(model, program, m) is { } open) above.Add((m, open));
                            }
                            else if (m.Address != 0) above.Add((m, null));
                        }
                    }
                }
                var pipeline = new MethodPipeline(program);
                foreach (var (method, shared) in above)
                {
                    try
                    {
                        if (!pipeline.ConstructorOnlyFills(method)) continue;
                        HMethod filled = shared is { } open ? pipeline.Recover(open) : pipeline.Recover(method);
                        if (filled.Problems.Count == 0 && bodies.Emit(method, filled) == null) baseBodies++;
                    }
                    catch (Exception)
                    {
                        // (It stays the placeholder it was.)
                    }
                }
            }
            if (Environment.GetEnvironmentVariable("REWIND_NO_MARKERS_EVERYWHERE") == null)
                foreach (var (asm, definition) in emitter.Assemblies)
                    if (selected.Contains(asm))
                        bodies.EnsureMarkers(definition.MainModule);
            options.Log($"method bodies: {result.Methods} with native code, {result.Clean} recovered completely, {result.WithGaps} with gaps marked in the output, " +
                        $"{result.NotEmitted + result.Crashed} left as stubs ({sw.ElapsedMilliseconds} ms)");
            if (result.GenericShared != 0)
                options.Log($"generic definitions: {result.GenericShared} with a body shared by their reference-type instantiations, {result.GenericClean} of them recovered completely, " +
                            $"{result.GenericWithGaps} with gaps marked in the output");
            if (baseBodies != 0)
                options.Log($"note:     {baseBodies} constructors of base classes in other assemblies that only fill the object with constants are written with their bodies (a constructor that calls one is told by it)");
        }

        sw.Restart();
        string assemblyDirectory = Path.Combine(options.OutputDirectory, "assemblies");
        result.AssembliesWritten = emitter.Write(assemblyDirectory);
        foreach (string warning in emitter.Warnings.Take(20)) options.Log("warning: " + warning);
        options.Log($"wrote {result.AssembliesWritten.Count} assemblies to {assemblyDirectory} ({sw.ElapsedMilliseconds} ms)");

        Directory.CreateDirectory(options.OutputDirectory);
        File.WriteAllText(Path.Combine(options.OutputDirectory, "recovery-report.tsv"), report.ToString());

        if (options.WriteSource)
        {
            sw.Restart();
            string sourceDirectory = Path.Combine(options.OutputDirectory, "src");
            NameSanitizer? sanitizer = options.SanitizeNames ? new NameSanitizer(model) : null;
            var sources = new List<(AssemblyModel Assembly, string Path)>();
            foreach (AssemblyModel asm in model.Assemblies)
            {
                if (!selected.Contains(asm)) continue;
                string path = result.AssembliesWritten.FirstOrDefault(p =>
                    string.Equals(Path.GetFileNameWithoutExtension(p), Path.GetFileNameWithoutExtension(asm.ImageName), StringComparison.OrdinalIgnoreCase)) ?? "";
                if (path.Length == 0) continue;
                WriteSource(path, assemblyDirectory, Path.Combine(sourceDirectory, asm.Name), result, options, sanitizer);
                sources.Add((asm, path));
            }
            if (options.WriteProjects && sources.Count != 0)
            {
                string solution = ProjectFiles.Write(model, sources, options.OutputDirectory, sourceDirectory, options.Language);
                options.Log($"projects: {sources.Count} C# projects and the solution {solution}, to read the source in an IDE");
            }
            if (sanitizer != null)
            {
                string map = Path.Combine(options.OutputDirectory, "name-map.tsv");
                sanitizer.WriteMap(map);
                options.Log($"names:    {sanitizer.Written} names that are no C# identifiers written as legal ones in the source; the list is {map}");
                if (sanitizer.Clashes.Renamed != 0)
                {
                    string clashes = Path.Combine(options.OutputDirectory, "name-clashes.tsv");
                    sanitizer.Clashes.WriteMap(clashes);
                    options.Log($"names:    {sanitizer.Clashes.Renamed} members whose names clash in C# (with another member, their type, a parameter) renamed in the source; the list is {clashes}");
                }
            }
            options.Log($"C# source: {result.Types} types written to {sourceDirectory}, {result.TypesWithErrors} with parts the C# decompiler rejected ({sw.ElapsedMilliseconds} ms)");
        }
        return result;
    }

    /// <summary>
    /// The compiled body that a generic definition's instantiations share, as an instantiation over the
    /// definition's own type parameters; null when there is none (the definition is not used at all).
    /// Instantiations over reference types share one body. With full generic sharing (Unity 2022 and later)
    /// those over value types share another, compiled for IL2CPP's placeholder types
    /// (Unity.IL2CPP.Metadata.__Il2CppFullySharedGenericType / __Il2CppFullySharedGenericStructType): a
    /// definition only ever used with value types still has that one, and what it does with its type
    /// parameters (typeof(T) and the like) reads back the same way. The reference-type body comes first.
    /// </summary>
    public static MethodInst? SharedBody(Il2CppModel model, ProgramAnalysis program, MethodDef method)
    {
        static bool IsObject(TypeSig t) => t is PrimitiveSig { Element: Rewind.Runtime.Il2CppTypeEnum.Object };
        static bool IsFullyShared(TypeSig t) => t is TypeDefSig { Definition: { Namespace: "Unity.IL2CPP.Metadata" } d }
            && d.Name.StartsWith("__Il2CppFullyShared", StringComparison.Ordinal);
        ulong fullyShared = 0;
        foreach (MethodInst inst in program.InstsOf(method))
        {
            if (inst.Address == 0) continue;
            if (inst.ClassArguments.All(IsObject) && inst.MethodArguments.All(IsObject)) return Open(inst.Address);
            if (fullyShared == 0 && Environment.GetEnvironmentVariable("REWIND_NO_FULLY_SHARED_BODIES") == null
                && inst.ClassArguments.Concat(inst.MethodArguments).All(a => IsObject(a) || IsFullyShared(a)))
                fullyShared = inst.Address;
        }
        return fullyShared == 0 ? null : Open(fullyShared);

        MethodInst Open(ulong address) => new MethodInst
        {
            Method = method,
            ClassArguments = method.DeclaringType.GenericParameters.Select(p => (TypeSig)model.Sigs.GenericParam(p)).ToArray(),
            MethodArguments = method.GenericParameters.Select(p => (TypeSig)model.Sigs.GenericParam(p)).ToArray(),
            Address = address,
        };
    }

    private static string SafeName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(char.IsLetterOrDigit(c) || c is '_' or '.' or '-' ? c : '_');
        string s = sb.ToString();
        return s.Length > 120 ? s[..120] : s.Length == 0 ? "_" : s;
    }

    /// <param name="keptIterators">
    /// Iterators are turned back into "yield return" but for the methods with these metadata tokens, which stay
    /// the statements that create their state machine, with that class written (see IteratorCheck).
    /// </param>
    private static CSharpDecompiler NewDecompiler(string assemblyPath, string assemblyDirectory, LanguageVersion language, bool stateMachines, bool iteratorsOnly = false,
        bool closures = false, HashSet<int>? keptIterators = null, bool usings = true)
    {
        var module = new PEFile(assemblyPath);
        var resolver = new UniversalAssemblyResolver(assemblyPath, false, module.Metadata.DetectTargetFrameworkId());
        resolver.AddSearchDirectory(assemblyDirectory);
        var settings = new DecompilerSettings(language)
        {
            ThrowOnAssemblyResolveErrors = false,
            // Compiler-generated members are part of what was compiled; keep the names as they are.
            ShowXmlDocumentation = false,
        };
        if (stateMachines)
        {
            settings.YieldReturn = false;
            if (!iteratorsOnly) settings.AsyncAwait = false;
        }
        // Every name written out in full: for a type that is put into another type's file (see HiddenTypes), where
        // the file's own "using" lines are not the ones it was written for.
        if (!usings) settings.UsingDeclarations = false;
        // Lambdas and local functions as the closure classes the compiler made (see ClosureCheck).
        if (closures)
        {
            settings.AnonymousMethods = false;
            settings.LocalFunctions = false;
            settings.ExpressionTrees = false;
        }
        var decompiler = new CSharpDecompiler(module, resolver, settings);
        if (keptIterators != null)
        {
            for (int i = 0; i < decompiler.ILTransforms.Count; i++)
                if (decompiler.ILTransforms[i] is ICSharpCode.Decompiler.IL.ControlFlow.YieldReturnDecompiler yields)
                    decompiler.ILTransforms[i] = new SelectiveYield(yields, keptIterators);
        }
        return decompiler;
    }

    /// <summary>
    /// The C# source of one assembly that was rebuilt before (a "decompile" output's assemblies folder), written
    /// again: what the source step alone makes of it, without recovering anything. Names stay as they are.
    /// </summary>
    public static DecompileResult WriteSourceAgain(string assemblyPath, string targetDirectory, DecompileOptions options)
    {
        var result = new DecompileResult();
        WriteSource(assemblyPath, Path.GetDirectoryName(Path.GetFullPath(assemblyPath))!, targetDirectory, result, options, null);
        return result;
    }

    /// <summary>Decompiles one rebuilt assembly into one C# file per top-level type.</summary>
    private static void WriteSource(string assemblyPath, string assemblyDirectory, string targetDirectory, DecompileResult result, DecompileOptions options,
        NameSanitizer? sanitizer)
    {
        Action<string> log = options.Log;
        List<(string File, FullTypeName Name)> types = [];
        // Whether the assembly has the markers' class with "Unset<T>" in it (see RefLocals).
        bool hasMarkers = false;
        try
        {
            using var probe = new PEFile(assemblyPath);
            MetadataReader reader = probe.Metadata;
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
            {
                TypeDefinition definition = reader.GetTypeDefinition(handle);
                if (!definition.GetDeclaringType().IsNil) continue; // nested types come with their parent
                string name = reader.GetString(definition.Name), ns = reader.GetString(definition.Namespace);
                // (The markers' own class is written too: source that names "__Rewind.Opaque" compiles with it.)
                if (name == "<Module>") continue;
                if (name == "__Rewind" && ns.Length == 0)
                    hasMarkers = definition.GetNestedTypes().Any(n => reader.GetString(reader.GetTypeDefinition(n).Name) == "Unset`1");
                // (Files are named as the source names the type: with legal names where those are asked for.)
                string Written(string part)
                {
                    if (sanitizer == null) return part;
                    int arity = part.IndexOf('`');
                    return arity > 0 ? sanitizer.Map(part[..arity]) + part[arity..] : sanitizer.Map(part);
                }
                string relative = Path.Combine(ns.Length == 0 ? "" : Path.Combine(ns.Split('.').Select(part => SafeName(Written(part))).ToArray()), SafeName(Written(name)));
                string unique = relative;
                for (int n = 2; !used.Add(unique); n++) unique = relative + "_" + n;
                types.Add((unique + ".cs", handle.GetFullTypeName(reader)));
            }
        }
        catch (Exception e)
        {
            log($"warning: {Path.GetFileName(assemblyPath)} could not be opened for source output: {e.Message}");
            return;
        }

        int errors = 0, iteratorsKept = 0, iteratorMethodsKept = 0, lambdaIteratorsKept = 0, closuresKept = 0, storageNamed = 0, hiddenDeclared = 0, hiddenNamed = 0,
            refLocalsGiven = 0, initializersMoved = 0, callsPlaced = 0, rawCalls = 0;
        var work = new ConcurrentQueue<(string File, FullTypeName Name)>(types);
        int workers = Math.Max(1, Math.Min(Environment.ProcessorCount, 1 + types.Count / 64));
        var threads = new List<Thread>();
        for (int w = 0; w < workers; w++)
        {
            var thread = new Thread(() =>
            {
                CSharpDecompiler decompiler;
                CSharpDecompiler? machines = null, closures = null, selective = null, qualified = null;
                var keptIterators = new HashSet<int>();
                var backingFields = new BackingFieldUses();
                bool machinesUsed = false, selectiveUsed = false;
                // (What DecompileTypeAsString writes with: the formatting of these settings, which NewDecompiler keeps.)
                var languageSettings = new DecompilerSettings(options.Language);
                CSharpFormattingOptions format = languageSettings.CSharpFormattingOptions;
                // (C# 14's "field": see BackingFieldUses.)
                bool fieldKeyword = languageSettings.FieldKeyword;
                try
                {
                    decompiler = NewDecompiler(assemblyPath, assemblyDirectory, options.Language, options.StateMachines);
                }
                catch (Exception e)
                {
                    log($"warning: C# decompiler could not load {Path.GetFileName(assemblyPath)}: {e.Message}");
                    return;
                }
                while (work.TryDequeue(out var item))
                {
                    string text;
                    bool failed = false;
                    try
                    {
                        SyntaxTree tree = decompiler.DecompileType(item.Name);
                        // The class the C# compiler makes for its own helpers (ComputeStringHash for a switch on a
                        // string, the data of array initializers) is left out by the C# decompiler as compiler-made:
                        // the file came out empty, and code that calls into it did not compile. Written by its handle.
                        if (!NoPrivateDetails && item.Name.TopLevelTypeName.Name.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal) &&
                            !tree.Descendants.OfType<TypeDeclaration>().Any() &&
                            decompiler.TypeSystem.MainModule.GetTypeDefinition(item.Name) is { } details)
                        {
                            tree = decompiler.Decompile(new[] { details.MetadataToken });
                            // (Its fields are internal and of its private nested structs: allowed in IL, not in C#.)
                            foreach (TypeDeclaration nested in tree.Descendants.OfType<TypeDeclaration>().Where(t => t.Parent is TypeDeclaration))
                                if ((nested.Modifiers & Modifiers.Private) != 0)
                                    nested.Modifiers = (nested.Modifiers & ~Modifiers.Private) | Modifiers.Internal;
                        }
                        // An iterator whose rebuilt "yield return"s could never advance: the type is written with its
                        // state machines as classes instead (see IteratorCheck).
                        if (!options.StateMachines && !NoIteratorCheck)
                        {
                            List<int>? unfit = IteratorCheck.Unfit(tree);
                            bool inLambda = IteratorCheck.YieldsInAnonymousFunction(tree);
                            // Those methods alone as state machines, every other iterator as "yield return" still.
                            if (!NoSelectiveIterators && unfit != null && (unfit.Count != 0 || inLambda))
                            {
                                keptIterators.Clear();
                                keptIterators.UnionWith(unfit);
                                selective ??= NewDecompiler(assemblyPath, assemblyDirectory, options.Language, stateMachines: true, iteratorsOnly: true, keptIterators: keptIterators);
                                SyntaxTree chosen = selective.DecompileType(item.Name);
                                IteratorCheck.RemoveUnusedMachines(chosen);
                                if (IteratorCheck.Unfit(chosen) is { Count: 0 } && !IteratorCheck.YieldsInAnonymousFunction(chosen))
                                {
                                    tree = chosen;
                                    selectiveUsed = true;
                                    Interlocked.Add(ref iteratorMethodsKept, unfit.Count);
                                    if (inLambda) Interlocked.Increment(ref lambdaIteratorsKept);
                                }
                            }
                            // (Not settled that way: the whole type with its state machines as classes.)
                            if (!selectiveUsed && (unfit == null || unfit.Count != 0 || inLambda))
                            {
                                machines ??= NewDecompiler(assemblyPath, assemblyDirectory, options.Language, stateMachines: true, iteratorsOnly: true);
                                tree = machines.DecompileType(item.Name);
                                machinesUsed = true;
                                Interlocked.Increment(ref iteratorsKept);
                            }
                        }
                        // A closure class named and not written: the type with its closures as classes.
                        if (!NoClosureCheck && ClosureCheck.NamesMissingClosure(tree))
                        {
                            CSharpDecompiler with = selectiveUsed
                                ? NewDecompiler(assemblyPath, assemblyDirectory, options.Language, stateMachines: true, iteratorsOnly: true, closures: true, keptIterators: keptIterators)
                                : machinesUsed
                                ? NewDecompiler(assemblyPath, assemblyDirectory, options.Language, stateMachines: true, iteratorsOnly: true, closures: true)
                                : closures ??= NewDecompiler(assemblyPath, assemblyDirectory, options.Language, options.StateMachines, closures: true);
                            tree = with.DecompileType(item.Name);
                            if (selectiveUsed) IteratorCheck.RemoveUnusedMachines(tree);
                            Interlocked.Increment(ref closuresKept);
                        }
                        machinesUsed = false;
                        selectiveUsed = false;
                        var (typesDeclared, typesNamed) = HiddenTypes.Apply(tree,
                            () => qualified ??= NewDecompiler(assemblyPath, assemblyDirectory, options.Language, options.StateMachines, usings: false));
                        Interlocked.Add(ref hiddenDeclared, typesDeclared);
                        Interlocked.Add(ref hiddenNamed, typesNamed);
                        if (!fieldKeyword) Interlocked.Add(ref storageNamed, backingFields.Apply(tree));
                        Interlocked.Add(ref initializersMoved, ConstructorInitializers.Apply(tree));
                        Interlocked.Add(ref callsPlaced, ConstructorInitializers.PlaceCalls(tree));
                        Interlocked.Add(ref rawCalls, RawConstructorCalls.Apply(tree));
                        if (hasMarkers) Interlocked.Add(ref refLocalsGiven, RefLocals.Apply(tree));
                        sanitizer?.Apply(tree);
                        var writer = new StringWriter();
                        tree.AcceptVisitor(new CSharpOutputVisitor(writer, format));
                        text = writer.ToString();
                    }
                    catch (Exception e)
                    {
                        failed = true;
                        text = DecompileMemberwise(decompiler, item.Name, e, sanitizer, format);
                    }
                    if (MarkFailedMembers(ref text)) failed = true;
                    if (failed) Interlocked.Increment(ref errors);
                    string file = Path.Combine(targetDirectory, item.File);
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllText(file, text);
                }
            }, 256 << 20);
            thread.Start();
            threads.Add(thread);
        }
        foreach (Thread t in threads) t.Join();
        if (iteratorsKept != 0)
            log($"note:     {iteratorsKept} types written with their iterators as state machine classes: the C# decompiler's \"yield return\" for them could not advance");
        if (iteratorMethodsKept != 0)
            log($"note:     {iteratorMethodsKept} iterators written as the state machine class the compiler made of them: the C# decompiler's 'yield return' for them could not advance, or needed pointers");
        if (lambdaIteratorsKept != 0)
            log($"note:     {lambdaIteratorsKept} types have a lambda that creates an iterator's state machine itself (a pasted-in copy of the iterator's first statements); that class is written as well");
        if (closuresKept != 0)
            log($"note:     {closuresKept} types written with their lambdas and local functions as closure classes: a body named a closure class the C# decompiler left out");
        if (hiddenDeclared != 0)
            log($"note:     {hiddenDeclared} compiler-made types (state machines, closures) written out: the code names them and the C# decompiler had left them out");
        if (hiddenNamed != 0)
            log($"note:     {hiddenNamed} types in attributes named by the type itself: the C# decompiler had not found them by the name kept there");
        if (initializersMoved != 0)
            log($"note:     {initializersMoved} initializers that stood in constructors before the base class's constructor call written on their declarations");
        if (callsPlaced != 0)
            log($"note:     {callsPlaced} constructors' calls of the base class's constructor that had statements before them written as \": base(...)\": running them first is the same thing there");
        if (rawCalls != 0)
            log($"note:     {rawCalls} constructors run on an object that was allocated before are written through reflection (ConstructorInfo.Invoke): C# has no other way to say it (an exception one throws arrives inside a TargetInvocationException)");
        if (refLocalsGiven != 0)
            log($"note:     {refLocalsGiven} \"ref\" variables that are set on more than one way declared as referring to __Rewind.Unset<T>.Value first: C# has no declaration of one without a place");
        if (storageNamed != 0)
            log($"note:     {storageNamed} uses of an automatic property's storage written as the property (found by its accessor's code: its name does not say which property it belongs to)");
        lock (result)
        {
            result.Types += types.Count;
            result.TypesWithErrors += errors;
        }
    }

    private static readonly bool NoClosureCheck = Environment.GetEnvironmentVariable("REWIND_NO_CLOSURE_CHECK") != null;
    private static readonly bool NoIteratorCheck = Environment.GetEnvironmentVariable("REWIND_NO_ITERATOR_CHECK") != null;
    private static readonly bool NoPrivateDetails = Environment.GetEnvironmentVariable("REWIND_NO_PRIVATE_DETAILS") != null;
    /// <summary>The whole type as state machines where one iterator is not fit, as it was before single methods could be kept.</summary>
    private static readonly bool NoSelectiveIterators = Environment.GetEnvironmentVariable("REWIND_NO_SELECTIVE_ITERATORS") != null;

    private const string FailedMember = "// ILSpy could not decompile this member";

    /// <summary>
    /// A member the C# decompiler gave up on comes out as a body of comments: an empty method, which compiles and
    /// does nothing. That must not pass for recovered code, so the body is given the marker a gap has. True when
    /// there was such a member.
    /// </summary>
    private static bool MarkFailedMembers(ref string text)
    {
        if (!text.Contains(FailedMember, StringComparison.Ordinal)) return false;
        var sb = new StringBuilder(text.Length + 256);
        int at = 0;
        while (at < text.Length)
        {
            int end = text.IndexOf('\n', at);
            end = end < 0 ? text.Length : end + 1;
            ReadOnlySpan<char> line = text.AsSpan(at, end - at);
            ReadOnlySpan<char> trimmed = line.TrimStart();
            if (trimmed.StartsWith(FailedMember, StringComparison.Ordinal))
            {
                sb.Append(line[..(line.Length - trimmed.Length)]);
                sb.Append("__Rewind.Note(\"the C# decompiler could not write this member: its code is in the rebuilt assembly only\");");
                sb.Append(line.EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n");
            }
            sb.Append(line);
            at = end;
        }
        text = sb.ToString();
        return true;
    }

    /// <summary>
    /// When a whole type cannot be decompiled because one member trips the C# decompiler, decompile the members
    /// one by one so that a single bad method costs only itself.
    /// </summary>
    private static string DecompileMemberwise(CSharpDecompiler decompiler, FullTypeName name, Exception whole, NameSanitizer? sanitizer,
        CSharpFormattingOptions format)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"// The C# decompiler could not process this type as a whole ({whole.GetType().Name}); members follow one by one.");
        try
        {
            ITypeDefinition? type = decompiler.TypeSystem.MainModule.GetTypeDefinition(name);
            if (type == null) return sb.AppendLine("// type not found").ToString();
            sb.AppendLine($"// {type.FullName}");
            foreach (IMember member in type.Members)
            {
                if (member.MetadataToken.IsNil) continue;
                try
                {
                    if (sanitizer == null) sb.AppendLine(decompiler.DecompileAsString(member.MetadataToken));
                    else
                    {
                        SyntaxTree tree = decompiler.Decompile(member.MetadataToken);
                        sanitizer.Apply(tree);
                        var writer = new StringWriter();
                        tree.AcceptVisitor(new CSharpOutputVisitor(writer, format));
                        sb.AppendLine(writer.ToString());
                    }
                }
                catch (Exception e)
                {
                    string reason = (e.InnerException ?? e).Message.Split('\n')[0];
                    sb.AppendLine($"// {member.Name}: not decompiled ({reason})");
                }
            }
        }
        catch (Exception e)
        {
            sb.AppendLine("// " + e.Message.Split('\n')[0]);
        }
        return sb.ToString();
    }
}
