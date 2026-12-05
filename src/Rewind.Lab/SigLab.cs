using System.Diagnostics;
using Rewind.Analysis;
using Rewind.Analysis.Runtime;
using Rewind.Binary;
using Rewind.Model;

namespace Rewind.Lab;

/// <summary>Research commands for recognizing runtime support functions in binaries that have no symbols.</summary>
internal static class SigLab
{
    private static (ModelCodeContext Context, CodeIndex Index) Open(Il2CppModel model)
    {
        var sw = Stopwatch.StartNew();
        var context = new ModelCodeContext(model);
        int added = context.DiscoverCallTargets();
        Console.WriteLine($"  {context.FunctionStarts.Count} function starts ({added} found as call targets, {sw.ElapsedMilliseconds} ms)");
        return (context, new CodeIndex(context));
    }

    /// <summary>
    /// role-check &lt;input&gt; &lt;sig&gt;: what is named without a library, held against what the library names. Every
    /// function both name must be named the same ("WRONG" otherwise); and how much of what the compiled methods call
    /// each way gives a name to.
    /// </summary>
    public static int RoleCheck(Il2CppModel model, string libraryPath)
    {
        var (context, index) = Open(model);
        HelperLibrary library = HelperLibrary.Load(libraryPath);
        RuntimeHelpers withLibrary = library.Match(index, model.Image, context.FunctionStarts.Where(a => !context.IsManaged(a)), out HelperMatchReport report,
            context.FunctionStarts.Where(context.IsManaged));
        HelperDiscovery.AddImportStubs(model.Image, withLibrary);
        HelperDiscovery.Complete(model, context, index, withLibrary);
        Console.WriteLine($"with {Path.GetFileName(libraryPath)}: {report.ToString().Split(';')[0]}");

        var without = new RuntimeHelpers();
        HelperDiscovery.AddImportStubs(model.Image, without);
        foreach (string line in HelperDiscovery.Complete(model, context, index, without)) Console.WriteLine(line);

        // (The two metadata initializers are one thing to what reads the code; so are a helper and what it jumps to.)
        static HelperKind Same(HelperKind kind) => kind == HelperKind.MetadataInit ? HelperKind.MetadataInitInline : kind;
        HelperKind? Library(ulong address) => (withLibrary.At(address) ?? withLibrary.At(index.ThunkTarget(address)))?.Kind;
        int agree = 0, wrong = 0, alone = 0;
        foreach (var (address, info) in without.ByAddress.OrderBy(kv => kv.Key))
        {
            HelperKind? other = Library(address);
            if (other == null)
            {
                alone++;
                Console.WriteLine($"  only without a library: 0x{address:X} {info.Kind} ({info.Name})");
            }
            else if (Same(other.Value) == Same(info.Kind)) agree++;
            else
            {
                wrong++;
                Console.WriteLine($"  WRONG: 0x{address:X} named {info.Kind} without a library, {other} by the library");
            }
        }
        Console.WriteLine($"addresses named without a library: {without.ByAddress.Count}; the library agrees on {agree}, has no name for {alone}, WRONG {wrong}");

        Dictionary<ulong, int> calls = CallCensus.Count(model, context);
        long toRuntime = 0, namedWith = 0, namedWithout = 0;
        var missed = new Dictionary<HelperKind, long>();
        foreach (var (target, count) in calls)
        {
            if (context.IsManaged(target) || context.IsManaged(index.ThunkTarget(target))) continue;
            toRuntime += count;
            HelperKind? known = Library(target);
            if (known != null) namedWith += count;
            bool here = without.At(target) != null || without.At(index.ThunkTarget(target)) != null;
            if (here) namedWithout += count;
            else if (known != null) missed[known.Value] = missed.GetValueOrDefault(known.Value) + count;
        }
        Console.WriteLine($"calls of functions that are no methods: {toRuntime}; named with the library {namedWith} ({100.0 * namedWith / Math.Max(1, toRuntime):F1}%), without {namedWithout} ({100.0 * namedWithout / Math.Max(1, toRuntime):F1}%)");
        Console.WriteLine("named by the library only, by calls: " + string.Join(", ", missed.OrderByDescending(kv => kv.Value).Take(24).Select(kv => $"{kv.Key} {kv.Value}")));
        return wrong == 0 ? 0 : 1;
    }

    /// <summary>
    /// role-census &lt;input&gt; &lt;sig|none&gt; [symbols.tsv] [count]: for the functions without a name that a sample of the
    /// compiled methods calls most, what their calls look like (see RoleCensus): the share of calls with each trait.
    /// With symbols, each function's real name: what the rules that recognize functions by their use are made from.
    /// </summary>
    public static int Census(Il2CppModel model, string libraryPath, string? symbolsPath, int count)
    {
        ProgramAnalysis program = LiftLab.MakeProgram(model, libraryPath);
        var index = new CodeIndex(program.Context);
        Dictionary<ulong, List<string>>? symbols = symbolsPath is null or "-" ? null : CallStats.LoadSymbols(model.Image, symbolsPath);
        // (REWIND_CENSUS_LIBRARY=<sig>: what that library calls each function, where the build has no symbols.)
        RuntimeHelpers? named = Environment.GetEnvironmentVariable("REWIND_CENSUS_LIBRARY") is { Length: > 0 } reference
            ? HelperLibrary.Load(reference).Match(index, model.Image, program.Context.FunctionStarts.Where(a => !program.Context.IsManaged(a)), out _,
                program.Context.FunctionStarts.Where(program.Context.IsManaged))
            : null;
        var watch = Stopwatch.StartNew();
        Dictionary<ulong, FunctionRole> roles = RoleCensus.Take(model, program.Context, index, program.Helpers);
        Console.WriteLine($"census: {roles.Count} functions without a name called from the sample ({watch.ElapsedMilliseconds} ms)");
        SiteTrait[] traits = Enum.GetValues<SiteTrait>().Where(t => t != SiteTrait.None).ToArray();
        foreach (FunctionRole role in roles.Values.OrderByDescending(r => r.Sites).Take(count))
        {
            string name = symbols != null && symbols.TryGetValue(role.Address, out List<string>? names) ? names[0] : "";
            if (name.Length > 90) name = name[..90];
            if (named?.At(role.Address) is { } known) name = $"[{known.Kind}] {name}";
            Console.WriteLine($"0x{role.Address:X}  {role.Sites} calls  {name}");
            var shown = traits.Where(t => role.Share(t) >= 0.05).Select(t => $"{t} {role.Share(t) * 100:F0}%");
            Console.WriteLine("    " + string.Join(", ", shown));
            if (role.FlagOffsets.Count != 0)
                Console.WriteLine("    read before the test: " + string.Join(", ", role.FlagOffsets.OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"+0x{kv.Key:X} x{kv.Value}")));
        }
        return 0;
    }

    /// <summary>
    /// helper-use &lt;input&gt; &lt;sig|none&gt; [symbols.tsv]: how often the game's compiled methods call each kind of runtime
    /// function, and which functions they call most that have no name. What matters for recognizing a runtime
    /// without a library is in the first lines; with symbols, the unnamed ones are given their names.
    /// </summary>
    public static int Use(Il2CppModel model, string libraryPath, string? symbolsPath)
    {
        ProgramAnalysis program = LiftLab.MakeProgram(model, libraryPath);
        var index = new CodeIndex(program.Context);
        Dictionary<ulong, List<string>>? symbols = symbolsPath == null ? null : CallStats.LoadSymbols(model.Image, symbolsPath);
        Dictionary<ulong, int> calls = CallCensus.Count(model, program.Context);
        var byKind = new Dictionary<HelperKind, (int Sites, HashSet<ulong> Functions)>();
        var unknown = new Dictionary<ulong, int>();
        long managed = 0, total = 0;
        foreach (var (target, count) in calls)
        {
            total += count;
            if (program.Context.IsManaged(target)) { managed += count; continue; }
            ulong onward = index.ThunkTarget(target);
            ulong function = onward != 0 ? onward : target;
            HelperInfo? info = program.Helpers.At(target) ?? program.Helpers.At(function);
            if (info == null && program.Context.IsManaged(function)) { managed += count; continue; }
            if (info == null) { unknown[function] = unknown.GetValueOrDefault(function) + count; continue; }
            if (!byKind.TryGetValue(info.Kind, out var entry)) entry = (0, []);
            entry.Functions.Add(function);
            byKind[info.Kind] = (entry.Sites + count, entry.Functions);
        }
        long named = byKind.Values.Sum(e => (long)e.Sites), unnamed = unknown.Values.Sum(c => (long)c);
        Console.WriteLine($"direct calls from compiled methods: {total}; to other methods {managed}, to named runtime functions {named}, to functions without a name {unnamed}");
        Console.WriteLine("calls by kind of runtime function (call sites, functions):");
        foreach (var (kind, entry) in byKind.OrderByDescending(kv => kv.Value.Sites))
            Console.WriteLine($"  {entry.Sites,9}  {entry.Functions.Count,4}  {kind}");
        Console.WriteLine("most called functions without a name:");
        foreach (var (address, count) in unknown.OrderByDescending(kv => kv.Value).Take(40))
        {
            string name = symbols != null && symbols.TryGetValue(address, out List<string>? names) ? string.Join(" / ", names.Take(2)) : "";
            Console.WriteLine($"  {count,9}  0x{address:X}  {name}");
        }
        return 0;
    }

    /// <summary>
    /// How close each library signature comes to the functions at the given addresses: the near-identical-code
    /// stage's score (CodeIndex.Similarity of the sketches) and whether the instruction counts are close enough for
    /// that stage to compare them at all. For finding out why a helper was not identified.
    /// </summary>
    public static int Near(string libraryPath, Il2CppModel target, string[] addresses)
    {
        HelperLibrary library = HelperLibrary.Load(libraryPath);
        var (context, index) = Open(target);
        // The identical-code stage, level by level: which functions have each fingerprint (callees taken in to that depth).
        ulong[] candidates = context.FunctionStarts.Where(a => !context.IsManaged(a)).ToArray();
        var levels = new Dictionary<Fingerprint, List<ulong>>?[CodeIndex.DefaultDepth + 1];
        Dictionary<Fingerprint, List<ulong>> Level(int depth)
        {
            if (levels[depth] is { } ready) return ready;
            var map = new Dictionary<Fingerprint, List<ulong>>();
            foreach (ulong candidate in candidates)
            {
                if (index.Deep(candidate, depth) is not { } fingerprint) continue;
                if (!map.TryGetValue(fingerprint, out List<ulong>? list)) map[fingerprint] = list = [];
                list.Add(candidate);
            }
            return levels[depth] = map;
        }
        foreach (string text in addresses)
        {
            ulong address = Convert.ToUInt64(text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text, 16);
            if (index.Get(address) is not { } code) { Console.WriteLine($"=== 0x{address:X}: no code"); continue; }
            Console.WriteLine($"=== 0x{address:X}: {code.Instructions} instructions{(code.IsThunk ? $", thunk to 0x{index.ThunkTarget(address):X}" : "")}");
            foreach (var (entry, score) in library.Entries
                         .Where(e => !e.IsThunk)
                         .Select(e => (e, CodeIndex.Similarity(e.Sketch, code.Sketch)))
                         .OrderByDescending(x => x.Item2).Take(8))
            {
                bool window = code.Instructions >= entry.Instructions * 3 / 4 && code.Instructions <= entry.Instructions * 4 / 3 + 1;
                Console.WriteLine($"  {score:F3}  {entry.Info.Kind,-24} {entry.Instructions,5} ins {(window ? "" : "(outside the size window) ")}{entry.Info.Name}");
                if (score < 0.95) continue;
                var parts = new List<string>();
                for (int d = 0; d < levels.Length && d < entry.Depths.Length; d++)
                {
                    Level(d).TryGetValue(entry.Depths[d], out List<ulong>? hits);
                    parts.Add($"depth {d}: {hits?.Count ?? 0} function(s){(hits != null && hits.Contains(address) ? ", this one among them" : "")}");
                    if (hits == null) break;
                }
                Console.WriteLine($"         identical code ({entry.Depths[0].Length} bytes): {string.Join("; ", parts)}");
            }
            // REWIND_SIG_ALIKE: every function with the same code as this one - what it calls, how close that is to
            // what the best signature calls, and from where it is called.
            if (Environment.GetEnvironmentVariable("REWIND_SIG_ALIKE") != null &&
                library.Entries.Where(e => !e.IsThunk && e.Depths.Length > 1).OrderByDescending(e => CodeIndex.Similarity(e.Sketch, code.Sketch)).FirstOrDefault() is { } top &&
                Level(0).TryGetValue(top.Depths[0], out List<ulong>? alike))
            {
                var callers = new Dictionary<ulong, (int Managed, int Other)>();
                foreach (ulong start in context.FunctionStarts)
                {
                    if (index.Get(start) is not { } from) continue;
                    bool managed = context.IsManaged(start);
                    foreach (ulong to in from.Callees.Distinct())
                    {
                        var (m, o) = callers.GetValueOrDefault(to);
                        callers[to] = managed ? (m + 1, o) : (m, o + 1);
                    }
                }
                // What the signature calls, told by its fingerprint one level down (see HelperLibrary.Match, 1b).
                var expected = new List<HelperSignature>();
                if (code.Callees.Count == 1)
                    foreach (HelperSignature e in library.Entries)
                        if (index.WithCallees(address, [e.Depths[0]]) == top.Depths[1])
                            expected.Add(e);
                Console.WriteLine($"  {alike.Count} functions with the code of {Short(top.Info.Name)}; it calls: {(expected.Count == 0 ? "not among the signatures" : string.Join(", ", expected.Select(e => $"{Short(e.Info.Name)} ({e.Instructions} ins)")))}");
                foreach (ulong other in alike)
                {
                    FunctionCode same = index.Get(other)!;
                    var (m, o) = callers.GetValueOrDefault(other);
                    string calls = string.Join("; ", same.Callees.Select(c => index.Get(c) is { } cc
                        ? $"0x{c:X} {cc.Instructions} ins" + (expected.Count != 0 ? $" {expected.Max(e => CodeIndex.Similarity(e.Sketch, cc.Sketch)):F3}" : "")
                        : $"0x{c:X} no code"));
                    Console.WriteLine($"    0x{other:X}{(other == address ? "*" : " ")} called from {m,5} managed, {o,4} other; calls {calls}");
                }
            }
            // What it calls, and the signatures closest to each: a changed callee is what breaks the levels below 0.
            foreach (ulong callee in code.Callees)
            {
                if (index.Get(callee) is not { } called) { Console.WriteLine($"  calls 0x{callee:X}: no code"); continue; }
                string closest = string.Join(", ", library.Entries
                    .Where(e => !e.IsThunk)
                    .Select(e => (e, CodeIndex.Similarity(e.Sketch, called.Sketch)))
                    .OrderByDescending(x => x.Item2).Take(3)
                    .Select(x => $"{x.Item2:F3} {Short(x.e.Info.Name)} ({x.e.Instructions} ins{(index.Deep(callee, 0) == x.e.Depths[0] ? ", identical" : "")})"));
                Console.WriteLine($"  calls 0x{callee:X}: {called.Instructions} instructions{(called.IsThunk ? $", thunk to 0x{index.ThunkTarget(callee):X}" : "")}; closest {closest}");
            }
        }
        return 0;
    }

    private static RuntimeHelpers FromSymbols(Il2CppModel model, string symbolsPath)
    {
        Dictionary<ulong, List<string>> symbols = CallStats.LoadSymbols(model.Image, symbolsPath);
        // Only code can be a helper; data symbols with similar names are not.
        var named = RuntimeHelpers.FromSymbols(symbols, a => model.MethodsByAddress.ContainsKey(a) || model.InstsByAddress.ContainsKey(a));
        var code = new RuntimeHelpers();
        foreach (var (address, info) in named.ByAddress)
            if (model.Image.IsCodeAddress(address))
                code.Add(address, info);
        return code;
    }

    /// <summary>
    /// sig-build &lt;out.sig&gt; (&lt;reference input&gt; &lt;symbols.tsv&gt;)+: writes the signature library of one or more builds
    /// that have symbols (several build configurations of one Unity version go into one library).
    /// </summary>
    public static int Build(string outPath, string[] pairs)
    {
        HelperLibrary? merged = null;
        for (int i = 0; i + 1 < pairs.Length; i += 2)
        {
            Il2CppModel reference = Program.LoadModel(pairs[i]);
            RuntimeHelpers named = FromSymbols(reference, pairs[i + 1]);
            var (context, index) = Open(reference);
            HelperLibrary library = HelperLibrary.Build(named, index, reference.Image, context.IsManaged,
                reference.UnityVersion?.ToString() ?? "unknown", reference.Image.Os.ToString(), reference.Image.Arch.ToString());
            Console.WriteLine($"  {named.ByAddress.Count} named helpers -> {library.Entries.Count} signatures");
            if (merged == null) merged = library;
            else merged.Merge(library);
        }
        if (merged == null) return 2;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        merged.Save(outPath);
        Console.WriteLine($"{merged.Entries.Count} signatures written to {outPath}");
        return 0;
    }

    /// <summary>
    /// sig-apply &lt;library.sig&gt; &lt;target input&gt; [symbols.tsv]: finds the library's functions in the target. With a
    /// symbol file for the target, every identification is checked against the name the symbols give that address.
    /// </summary>
    public static int Apply(string libraryPath, Il2CppModel target, string? symbolsPath)
    {
        HelperLibrary library = HelperLibrary.Load(libraryPath);
        Console.WriteLine($"library: {library.Entries.Count} signatures from Unity {library.Unity} {library.Platform}/{library.Arch}");
        var (context, index) = Open(target);
        var sw = Stopwatch.StartNew();
        RuntimeHelpers matched = library.Match(index, target.Image, context.FunctionStarts.Where(a => !context.IsManaged(a)), out HelperMatchReport report,
            context.FunctionStarts.Where(context.IsManaged));
        Console.WriteLine($"{report} ({sw.ElapsedMilliseconds} ms)");
        // What matters is whether each kind of helper was found at all; a library holds several variants of each.
        var identifiedKinds = matched.ByAddress.Values.GroupBy(i => i.Kind).ToDictionary(g => g.Key, g => g.Count());
        var libraryKinds = library.Entries.Select(e => e.Info.Kind).Distinct().ToList();
        Console.WriteLine($"helper kinds: {identifiedKinds.Count} of {libraryKinds.Count} identified");
        Console.WriteLine("  identified: " + string.Join(", ", identifiedKinds.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} x{kv.Value}")));
        Console.WriteLine("  NOT identified: " + string.Join(", ", libraryKinds.Where(k => !identifiedKinds.ContainsKey(k))));

        if (Environment.GetEnvironmentVariable("REWIND_SIG_LIST") is { Length: > 0 } filter)
            foreach (var (address, info) in matched.ByAddress.OrderBy(kv => kv.Value.Kind).ThenBy(kv => kv.Key))
                if (filter == "*" || info.Kind.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    FunctionCode? code = index.Get(address);
                    Console.WriteLine($"  {info.Kind,-24} 0x{address:X} {report.Stage[address],-7} {code?.Instructions,4} ins -> 0x{index.ThunkTarget(address):X}  {Short(info.Name)}");
                }

        if (symbolsPath == null) return 0;
        RuntimeHelpers truth = FromSymbols(target, symbolsPath);
        var agree = new Dictionary<MatchStage, int>();
        var unnamed = new Dictionary<MatchStage, int>();
        int wrong = 0;
        // (The two metadata initializers as one function - each name a jump into the same code: the one whose result
        // the code uses, as RuntimeHelpers names it from symbols.)
        var inlineBodies = new HashSet<ulong>(truth.ByAddress.Where(kv => kv.Value.Kind == HelperKind.MetadataInitInline).Select(kv => index.ThunkTarget(kv.Key)));
        foreach (var (address, info) in matched.ByAddress)
        {
            MatchStage stage = report.Stage[address];
            HelperKind expected = truth.KindAt(address);
            if (expected == HelperKind.MetadataInit && info.Kind == HelperKind.MetadataInitInline && inlineBodies.Contains(index.ThunkTarget(address)))
                expected = HelperKind.MetadataInitInline;
            if (expected == info.Kind) agree[stage] = agree.GetValueOrDefault(stage) + 1;
            else if (expected == HelperKind.None) unnamed[stage] = unnamed.GetValueOrDefault(stage) + 1;
            else
            {
                wrong++;
                Console.WriteLine($"  WRONG ({stage}) at 0x{address:X}: identified as {info.Kind}, symbols say {expected} ({Short(truth.At(address)!.Name)})");
            }
        }
        var missedKinds = new Dictionary<HelperKind, int>();
        int missed = 0;
        foreach (var (address, info) in truth.ByAddress)
            if (matched.At(address) == null)
            {
                missed++;
                missedKinds[info.Kind] = missedKinds.GetValueOrDefault(info.Kind) + 1;
            }
        string Show(Dictionary<MatchStage, int> d) => d.Count == 0 ? "0" : string.Join(", ", d.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key} {kv.Value}"));
        Console.WriteLine($"against symbols: agree [{Show(agree)}]; WRONG {wrong}; identified but not a named helper [{Show(unnamed)}]; named helpers not identified {missed}");
        if (missed != 0)
            Console.WriteLine("  not identified: " + string.Join(", ", missedKinds.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} x{kv.Value}")));
        return wrong == 0 ? 0 : 1;
    }

    private static string Short(string name) => name.Length > 100 ? name[..100] : name;
}
