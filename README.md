<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/rewind-banner-dark.svg">
    <img alt="Rewind: Unity IL2CPP decompiler" src="assets/rewind-banner.svg" width="100%">
  </picture>
</p>

A decompiler for Unity games built with IL2CPP.

When Unity builds a game with IL2CPP, it converts the C# to C++, compiles that to native code, and throws the
original .NET assemblies away. All that ships is a native binary and a metadata file. Rewind works backwards
from those two files and gives you .NET assemblies with real method bodies, plus C# source you can read.

Plenty of tools can recover the types and method signatures. Rewind's goal is to recover what the methods
actually do as well.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/screenshot-dark.png">
    <img alt="The Rewind desktop app" src="assets/screenshot-light.png" width="90%">
  </picture>
</p>

## Download

On Windows, get the installer from [Releases](https://github.com/ratman-bit/Rewind-IL2CPP-Decompiler/releases):

| Installer | Built from |
| --- | --- |
| `Rewind-main-Setup.exe`, in the newest release named `Rewind <version>` | the `main` branch: only work that passed the full test pass |
| `Rewind-experimental-Setup.exe`, in the newest release named `Rewind <version>-experimental` | the `experimental` branch: every change first, tested or not |

Once `main` has a release, the one marked "Latest" is always `main`'s newest.

It installs two things for your Windows account, with no administrator rights or .NET install needed:

- **the desktop app**, with a Start menu and desktop shortcut;
- **the `rewind` command**, put on your PATH so it works in any terminal you open afterwards.

The app keeps both up to date. It looks for a new build when it starts and every few hours, downloads it in the
background and installs it the next time it starts. In Settings you can switch which branch you update from
(switching installs that branch's newest build, even when it's older than yours) or turn automatic updates off.
Each release also has a `Portable.zip` that runs without installing, but doesn't update itself.

The installers aren't code-signed, so Windows SmartScreen may ask you to confirm the first time.

## The desktop app

The app is a window over the `rewind` command: it runs the same `rewind.exe` and shows what it prints, so it gives
exactly the output the command does. You choose the game (or drop it onto the window), choose between decompile,
`dump.cs` and info, and set every option the command has. The app shows the command line it will run, so you can
copy it into a terminal. While Rewind works, the app shows how far it got; afterwards it shows how many method
bodies were recovered and gives you buttons for the output, the C# source and the recovery report. If a game isn't
standard IL2CPP, it says so.

It's built after Material 3 Expressive: its colors are made from one color you pick (or Windows' accent color)
with the same algorithm Android uses, in light, dark or following Windows.

## Before you start

Rewind only reads standard IL2CPP builds. If a game's metadata is encrypted or modified, or the game is
protected in some other way, Rewind tells you so and stops. It has no decryption, memory dumping or anti-cheat
bypass features, and that's on purpose.

## What it reads

| Build | What you give Rewind | Types, signatures, `dump.cs` | Method bodies |
| --- | --- | --- | --- |
| Windows, x64 | the game folder, its `.exe`, or `GameAssembly.dll` | yes | yes |
| Android, ARM64 (`arm64-v8a`) | the APK, XAPK, APKS or AAB, or `libil2cpp.so` | yes | yes |
| Android, 32-bit ARM or x86 (`armeabi-v7a`, `x86`), and any other 32-bit build | the same | yes | placeholders |
| x64 for other systems (Android `x86_64`, Linux, macOS) | the same | yes | placeholders: that code passes arguments in other registers than Windows code |
| iOS and macOS (Mach-O) | the IPA or `UnityFramework` | written from the format, not tested | not tested |

A package that holds several ABIs is read as ARM64 when it has ARM64 code; `--abi` picks another one.

Both kinds of method body go through the same steps and come out in the same form. An ARM64 game needs nothing
extra: Rewind reads the APK as it is, and recognizes the runtime's functions with an Android signature library or,
where no library fits the game's Unity version, by the way the game's own code uses them (see "Android (ARM64)"
under "How well it works").

## Building

You need the .NET 10 SDK.

```
dotnet build Rewind.slnx -c Release
```

The command-line tool ends up in `src/Rewind.Cli/bin/Release/net10.0/rewind.dll`, and you run it with
`dotnet`:

```
dotnet src/Rewind.Cli/bin/Release/net10.0/rewind.dll info path/to/game
```

Run it from the repo folder so it finds the signature libraries in `signatures/`, or point at a library or a
folder of them with `--signatures`.

The desktop app (Windows only) builds to `src/Rewind.Gui/bin/Release/net10.0-windows/Rewind.Gui.exe`. Run from
there, it uses the command-line tool built in the same clone; you can point it at another `rewind.exe` in
Settings.

To build the installer yourself, install Velopack's packaging tool once and run the script:

```
dotnet tool install -g vpk --version 1.2.161
powershell -ExecutionPolicy Bypass -File installer/pack.ps1
```

It publishes both programs for Windows x64 into one folder and packs it into `artifacts/installer/`. The
`main` or `experimental` channel follows the branch you're on, and the version is `installer/version.txt` followed
by the number of commits (for example `0.1.80`, or `0.1.80-experimental`). You don't need to do this to get a
release: the workflow in `.github/workflows/release.yml` runs the same script on every push to `main` and
`experimental`, and publishes the result as a GitHub release.

## Using it

There are three commands:

```
rewind info <input>                   what the input is and whether Rewind can read it
rewind dump <input> [-o <dir>]        writes dump.cs: every type and member, with addresses and offsets
rewind decompile <input> [-o <dir>]   rebuilds the assemblies and writes C# source
```

`<input>` can be the game folder, the game's `.exe`, an APK, XAPK, APKS or AAB, an IPA, or the IL2CPP binary
itself (`GameAssembly.dll`, `libil2cpp.so` or `UnityFramework`). Rewind finds the metadata and the binary on
its own.

Options:

| Option | What it does |
| --- | --- |
| `-o`, `--out <dir>` | where to write the output (default `./rewind-out`) |
| `--assembly <name>` | only decompile this assembly; repeat it for more than one |
| `--no-source` | write the rebuilt assemblies only, skip the C# |
| `--no-projects` | skip the C# project files and the solution |
| `--csharp <version>` | write source for an older C# version. Unity's own compiler is C# 9 (Unity 2021.2 and later), so source that is to go back into a Unity project needs `--csharp 9` |
| `--state-machines` | show iterators and async methods as the classes the compiler made of them, instead of `yield return` and `await` |
| `--sanitize-names` | in the source, write every name that isn't a legal C# identifier as a legal one, and list them in `name-map.tsv` (see below) |
| `--signatures <path>` | the signature file or folder to use for recognizing runtime functions, or `none` to use no library at all |
| `--threads <n>` | how many threads recover method bodies (default: one per processor, or the `REWIND_THREADS` environment variable). The output is the same for any number |
| `--metadata <file>`, `--binary <file>` | use these files instead of searching for them |
| `--abi <name>` | which Android ABI to use from a package (`arm64-v8a`, `armeabi-v7a`, `x86_64`, `x86`) |
| `--unity <version>` | the Unity version, if Rewind can't work it out (for example `2022.3.33f1`) |
| `-v`, `--verbose` | print more progress details |

Running `rewind` with no arguments prints the same list.

## What you get

`decompile` writes:

| Path | What's in it |
| --- | --- |
| `assemblies/` | one .NET assembly per original assembly, with every type, member and attribute, and the method bodies Rewind recovered. Each has the original's name, version and public key (`mscorlib, Version=4.0.0.0, PublicKeyToken=b77a5c561934e089`), so what refers to the original finds it; it is not signed |
| `src/<Assembly>/` | C# source, one file per top-level type, and `__Rewind.cs` (the markers described below) |
| `<output folder>.slnx`, `src/<Assembly>/<Assembly>.csproj` | a solution with a C# project per assembly, so an IDE can jump from a use to its declaration across the whole game. They are for reading: a whole game's source doesn't build as it is |
| `recovery-report.tsv` | every method that wasn't fully recovered, and the reason |
| `name-map.tsv` | only with `--sanitize-names`: each name that was written differently, and what it was written as |

When Rewind can't fully work out part of a method, it doesn't guess. That part shows up as a call to
`__Rewind.Opaque<T>("...")` or `__Rewind.Effect("...")`, and the method starts with a `__Rewind.Note("...")`
that says what's missing. That way the gaps are easy to spot. Two more markers keep such code C# that
compiles: `__Rewind.Reference<T>(number)` where a value whose type wasn't found is used as an object, and
`ref T place = ref __Rewind.Unset<T>.Value` where a `ref` variable gets its place later, on more than one way
(C# can't declare one without a place). The markers are a small class in each rebuilt assembly, written to
`__Rewind.cs` with the rest of the source.

Run, a gap throws `NotSupportedException` with its text: one gap in a static constructor or an `Update` stops
the class it is in. To let rebuilt code run on past its gaps, set `__Rewind.Handler` (an `Action<string>`; each
assembly has its own `__Rewind`). A gap then hands it its text and goes on with the default value of what it
stands for. What runs after that is no longer what the game does there, so this is for seeing how far the
recovered code gets, not for trusting the result.

A P/Invoke declaration (`[DllImport]`) gets its library and entry point back. The metadata keeps neither; the
wrapper IL2CPP generates for the declaration names both, and Rewind reads them from there (x64 and ARM64). A
declaration the build links directly gets the name of the function it is linked to. This matters most where a
tool has renamed the methods: the method's name is then no longer the entry point.

Rewind keeps every name exactly as the game's metadata has it. Some of those names can't be written in C#: the
ones the C# compiler makes up for what it generates (`<>1__state`, `<Count>k__BackingField`), and whatever a
renaming tool turned a game's names into. Source with such names reads, but doesn't compile. `--sanitize-names`
("Legal C# names" in the app) writes them as legal identifiers in the source:

- a compiler-made name keeps what it says (`<interval>5__2` becomes `interval__5__2`, `<>1__state` becomes
  `__1__state`);
- a name with nothing legal in it becomes a placeholder that says what it names and carries a hash of the old
  name (`Type_3fa94c1b07`, `Method_…`, `field_…`).

The new name depends on the old name alone, so the same name gets the same new name in every file, every run and
every version of a game that keeps it, and everything that goes by name in C# still fits together (an override
and what it overrides, an interface's method and its implementation). Names that are already legal aren't
touched. Only the source changes: the rebuilt assemblies keep the original names, and so does everything in a
game's data that refers to code by name (serialized fields, methods called by name), which `name-map.tsv` is
there to help with. It doesn't bring original names back; where a tool removed them, they're gone.

## How it works

Roughly, in order:

1. **Reading the files.** Rewind parses the native binary (PE, ELF or Mach-O) and `global-metadata.dat`
   (metadata versions 24 to 39). It finds IL2CPP's registration tables by their structure, because shipped
   builds have no symbols to look them up by.
2. **Rebuilding the types.** The whole type system is rebuilt as real .NET assemblies with Mono.Cecil.
3. **Recognizing runtime functions.** Game code calls into the IL2CPP runtime all the time, and none of those
   functions have names in a shipped build. Rewind identifies them with a signature library. It uses
   position-independent fingerprints (which follow calls into other functions only as far as needed to be
   unique), the binary's own exported API names, a similarity sketch for builds that differ slightly, and
   jump thunks. A few functions that nearly every method needs are also found without any library, by the part
   they play in the game's code: the function a failed null check calls, the one a failed bounds check calls,
   the metadata initializer and, on x64, the object allocator.
4. **Lifting and cleaning up.** Each method's x64 or ARM64 machine code is lifted to SSA form, the same IR for
   both, and the calling convention (Win64 or AAPCS64) says where each argument and result is. Then Rewind removes the
   things IL2CPP added that weren't in the C#: metadata and class initialization, write barriers, and the
   null, bounds and cast checks that IL does implicitly. It also undoes some of the compiler's work on loops,
   like 64-bit copies of 32-bit variables, duplicated counters and pointers walking over arrays.
5. **Translating.** What's left becomes typed managed operations (fields, array elements, calls, allocations)
   checked against the type model. When several methods share one compiled body, Rewind picks the right one
   from the argument and receiver types.
6. **Writing C#.** The result is emitted as IL into the rebuilt assemblies, and ICSharpCode.Decompiler turns
   it into C#.

## How well it works

All of these numbers come from test games built specifically for checking Rewind (one real Android game, under
"Android (ARM64)", is the exception). With those, the original C# source, the IL, the generated C++ and the
debug symbols are all there to compare against.

| What was checked | Result |
| --- | --- |
| Method addresses against debug symbols | 39,257 of 39,257 (Windows x64, v39), 34,680 of 34,680 (Android ARM64, v39), 10,229 of 10,229 (Android, v31.1) |
| Rebuilt assemblies against the originals | identical type, field and method tokens and signatures; 43,141 of 43,141 overrides; 133,358 of 133,358 attributes |
| Runtime function identification | no wrong identifications in 5 build configurations, including 2 the library wasn't built from |
| Behavior of recovered code | 164 of 179 comparable test methods behave exactly like the original on up to 60 inputs each (the 6000.3.12f1 test project, both the Windows x64 and the Android ARM64 build) |

The behavior check is `rewind-lab diff-exec`. It loads the original assembly and the rebuilt one side by side,
calls the same static methods with the same inputs, and compares the results, any exceptions and any changes
to the arguments.

### Unity versions

One test project was built for Windows x64 with six Unity versions, and each Release build was decompiled
with the signature library for its version. A body counts as complete when all of it was recovered, with no
gap marked.

| Unity version | Metadata | Method addresses against debug symbols | Complete bodies, the project's own assembly | Complete bodies, whole game |
| --- | --- | --- | --- | --- |
| 2020.3.49f1 | v27.1 | 106,376 of 106,376 | 508 of 514 (98.8%) | 93,003 of 95,857 (97.0%) |
| 2021.3.45f2 | v31 | 117,312 of 117,312 | 506 of 514 (98.4%) | 101,643 of 105,241 (96.6%) |
| 2022.3.62f3 | v31.1 | 125,112 of 125,112 | 508 of 516 (98.4%) | 108,939 of 112,687 (96.7%) |
| 6000.0.85f2 | v31.1 | 136,870 of 136,870 | 506 of 514 (98.4%) | 118,300 of 123,449 (95.8%) |
| 6000.2.9f1 | v31.1 | 138,340 of 138,340 | 508 of 516 (98.4%) | 119,602 of 124,794 (95.8%) |
| 6000.3.12f1 | v39 | 146,603 of 146,603 | 508 of 516 (98.4%) | 126,556 of 132,027 (95.9%) |

The whole game includes Unity's and .NET's own class libraries, which is most of the code.

The libraries for 2020.3 to 6000.2 were each built from the project's Release build, Master build and
Release build without incremental garbage collection, and, from 2021.3 on, a Release build optimized for
size. One more configuration of each version was kept out of its library and used to check it against the
debug symbols (a Master build optimized for size; for 2020.3, a Master build without incremental garbage
collection). The 6000.3.12f1 library is an earlier one, built from another project, so both of this
project's builds were new to it. None of the six libraries made a wrong identification on a build it wasn't
built from.

Bodies in those held-out builds are a different matter: Master builds recover fewer. 85.6% to 86.7% of the
whole game is complete in the five Master builds optimized for size, and 88.1% in the 2020.3 one.

The behavior check gives the same picture on every version. On 6000.3.12f1, 164 of the project's 179
comparable methods behave exactly like the original, and the other versions are within two methods of
that (164 to 166 of 178 or 179). The methods that differ are mostly the same ones on every version. Some
return objects that are never equal between two runs (iterators, delegates) and some run into the time
limit. The rest are real differences: exception handling, generic code, async methods and a few array and
string methods.

Without a library for its own version, a game is read with whichever other library recognizes most of its
runtime. Taking each game's own library away left 77.2% of the 2020.3.49f1 game complete instead of 97.0%,
and 94.9% instead of 96.7% for 2022.3.62f3. For 2021.3.45f2 it made little difference (96.4% instead of
96.6%), and for the three Unity 6 versions next to none (9 methods at most).

### Android (ARM64)

The 6000.3.12f1 test project was also built for Android (ARM64, Release) and decompiled from its APK with the
library `unity-6000.3.12f1-android-arm64.sig`. That library was made from this same build's symbols, so these
numbers don't say how well it recognizes the runtime of other Android builds. A second Android library, for
6000.1.17f1, was made the same way from that version's builds of the project (Release and Master). Each of the
two libraries, applied to the other version's build, made no wrong identification; it recognized 147 of 184 and
149 of 185 functions there.

A third Android library, for 2021.3.30f1, was made from that version's Release and Master builds of the project
(118 signatures; on both builds every runtime function it names was found, with no wrong identification). The
Unity 6 libraries recognize only 21 and 22 of their functions on a 2021.3.30f1 build, and 2021.3's runtime folds
its two metadata initializers into one function; each of the three Android libraries on the other two versions'
builds made no wrong identification. On the 2021.3.30f1 build of the test project, the whole game came out
96.9% complete with its own library (100,542 of 103,792 bodies), against 89.2% with the 6000.1.17f1 library.

| What was checked | Android ARM64 | The same project for Windows x64 |
| --- | --- | --- |
| Complete bodies, the project's own assembly | 503 of 516 (97.5%) | 508 of 516 (98.4%) |
| Complete bodies, whole game | 125,566 of 130,615 (96.1%) | 126,556 of 132,027 (95.9%) |
| Behavior check: comparable methods that behave exactly like the original | 164 of 179 | 164 of 179 |

Most of what is left on ARM64 the x64 build has as well (fully shared generic code, code inlined from other
classes). On top of that come stack buffers handed around as pointers, and calls whose object clang stopped
passing because the method never reads it.

clang also keeps private copies of small methods next to their callers, which no table lists. Rewind tells
which method such a copy is by reading it as each method that refers to the same things: it is that method's
copy when it recovers to the method's own statements, one for one. Checked against this build's symbols, 45 of
the 47 copies found that way are the method the symbol names; the other two are a method with the same
statements on another struct. A call is only written as a call of the method when what it is called on fits
the method (an object of unknown class doesn't), so a copy can still be left as a gap.

A real game shows what happens without a library that fits. An Android ARM64 game, decompiled with its
developer's permission and called "Generic Game" here, was built with a Unity version Rewind had no Android
library for when this was measured. The 6000.3.12f1 library recognized most of its runtime, but not two functions that nearly every
method calls: the one a failed bounds check calls, and the metadata initializer. With those two unknown, 140,699
of the 162,306 bodies in the game's own assembly came out complete (86.7%). Rewind now finds both by the way the
game's code uses them, and 154,977 were complete (95.5%). On the test builds, where a library names these
functions, finding them by their use picks the same ones.

That game's binary is many times the size of the test builds', and it showed things they don't have. The
linker moves single instructions out of functions there (its fix for a processor erratum), which read as jumps
to unknown code. Addresses that the compiler builds in two steps were not put together inside loops. Calls that
return a `Vector3` or a `Color` through a pointer lost all but the first component - in some bodies that counted
as complete, the rest had been filled with zeros. With those fixed, more SIMD instructions read, the private
copies described above and `[ThreadStatic]` fields, 158,289 of the 162,306 bodies are complete (97.5%), and no
body that was complete before is incomplete now. A call on an object the code did not keep is now made on the
object checked for null before it (or on `this`) where the method's own code shows that it never reads its
object, and an object of a type the method cannot be called on is marked as a gap instead of being written out;
with that, 158,729 bodies are complete (97.8%). clang gives the calls of one `try` block several landing pads
that repeat the start of the handler (the test of the clause, the class test of the `catch`); read as copies of
one another, they no longer stop the `try` from being rebuilt, and 158,869 bodies are complete (97.9%). Pads
that do set registers to values of their own are told apart by what the handler code can read; where they still
differ, the `try` keeps them apart, by a number set before each call, and 159,031 bodies are complete (98.0%).
What is still open there is mostly calls on objects the code did not keep where the method does read its object,
addresses whose base has no known type, and stack buffers used as data.

## What it can't do yet

- ARM64 (Android) bodies come out a little less complete than x64 ones so far (the numbers are under "Android
  (ARM64)" above). On ARM64, some SIMD instructions and stack buffers handed around as pointers are marked as
  gaps. 32-bit ARM and x86 builds, and x64 builds for systems other than Windows, get complete types and
  signatures but placeholder bodies.
- Generic methods, and methods of generic types, are recovered from the code their instantiations over
  reference types share. A definition that is only compiled for value types is recovered from the fully shared
  code IL2CPP compiles for every type argument (Unity 2022.2 and later), which reads the size of `T` at run time
  and moves `T` with `memcpy`. Its copies, arrays and fields are read back, and so are the calls it makes
  through the runtime (invokers, constrained calls).
  Where the shared code doesn't say which instantiation a call is to, the call is marked as a gap.
- `try`/`catch`/`finally` blocks are rebuilt, but not always. A `catch` with a `when` filter, a `try` inside
  the code of a `catch`, and handlers whose end can't be found are flagged. A value kept in a register across a
  caught exception is read as it was when the exception was raised: the register is copied to a variable as it
  changes in the `try` block, and the `catch` block reads the variable.
- Structs copied in 8- or 16-byte pieces, and structs kept on the stack, often aren't resolved to their
  fields yet. In real games this is the most common kind of gap.
- Inlined code is folded back into a call where Rewind finds the method it came from: field accessors,
  constructors, small methods such as `list.Add(x)`, a call of an iterator method. That doesn't always work.
  What is left uses the other class's private members directly: it reads correctly, but it doesn't compile, and
  the rebuilt assembly fails at that spot when run.
- Signature libraries come with Rewind for the six Unity versions in the table above for Windows x64, and
  for 2021.3.30f1, 6000.1.17f1 and 6000.3.12f1 for Android ARM64. A game built with another version is read with whichever library
  recognizes most of its runtime, helped by the few functions Rewind finds by their use, and fewer bodies come
  out complete the further apart the versions are (the numbers are under the table). The best result needs a
  library built for the game's exact version (see below).
- A library used on another Unity version than its own can also get a function wrong. Each of the six
  libraries was tried on the other five versions' test games: 29 of the 30 pairings had no wrong
  identification, and one had a single wrong one (the 6000.3.12f1 library on the 2020.3.49f1 game).
- Builds made with the Master compiler configuration come out worse than Release builds. Of the 6000.2.9f1
  test game's bodies, 85.4% are complete for a Master build optimized for size (86.7% for a plain Master
  build), against 95.7% for a Release build and 93.1% for a Release build optimized for size.
- Code generated by Unity 2020.3 leaves a `finally` block by a number it keeps on the stack. In large
  methods with several `try` blocks Rewind often can't follow that, and those methods are marked as gaps.
- Metadata versions other than 27.1, 31, 31.1 and 39 are written from the format's history but haven't been
  tested. Unity 6.5 and later (metadata v104 and up) isn't supported. Mach-O input hasn't been tested either.

## Supporting another Unity version

Rewind names the runtime functions a game's code calls most without any library: by the API names the binary
exports, and by the part each function plays in the game's own code (what it is handed, what is done with what
it returns, what test leads to the call). That is what it falls back on for everything a library doesn't name,
and with `--signatures none` it uses nothing else. Without any library, 458 of the Windows test project's 516
bodies come out complete (508 with its library), 466 of the Android one's (502 with), and 91.2% of the real
Android game's own assembly (97.5% with). On the 25 test builds that have a library, no function was named
differently from what the library says. A library still gives the best result, because it also names the
functions that are called too rarely, or in too many forms, to be told by their use.

Rewind works best with a signature library for the exact Unity version a game was built with. It comes with
libraries for 2020.3.49f1, 2021.3.45f2, 2022.3.62f3, 6000.0.85f2, 6000.2.9f1 and 6000.3.12f1 (Windows x64),
and for 2021.3.30f1, 6000.1.17f1 and 6000.3.12f1 (Android ARM64). For any other version it tries every library it has, nearest version first, and uses the one that recognizes
the most kinds of runtime function. To make a library for another version:

1. Install that Unity version and build any project with IL2CPP for Windows x64. Keep the
   `<Game>_BackUpThisFolder_ButDontShipItWithYourGame` folder the build creates, because `GameAssembly.pdb`
   is in it.
2. Dump the PDB's public symbols to a `symbols.tsv`, one per line: the RVA in hex, `1` if it's a function or
   `0` if not, and the name, separated by tabs. (The script used for this, `pdbsyms.py`, isn't in this repo
   yet.)
3. Build the library:

```
rewind-lab sig-build signatures/unity-<version>-windows-x64.sig <build folder> symbols.tsv [<build2> <symbols2> ...]
```

You can put several build configurations of the same version into one library. The more you include, the
more games built with that version Rewind recognizes exactly.

For Android ARM64, build an APK with IL2CPP for ARM64 instead and use the unstripped library Unity leaves in
`Library/Bee/artifacts/Android/il2cppOutput/build/arm64-v8a/` (`libil2cpp.sym.so` or `libil2cpp.dbg.so`): dump
its ELF symbol table into the same `symbols.tsv` format and pass the APK as the build. Name the library
`unity-<version>-android-arm64.sig`.

`rewind-lab` is the development tool in `src/Rewind.Lab`. After building, it's at
`src/Rewind.Lab/bin/Release/net10.0/rewind-lab.dll`.

## What's in the repo

| Path | What's in it |
| --- | --- |
| `src/Rewind.Core` | binary and metadata readers, and the type model |
| `src/Rewind.Analysis` | the lifter, IR, cleanup passes, recovery to typed operations and signature matching |
| `src/Rewind.Output` | assembly rebuilding, IL emission, C# output and `dump.cs` |
| `src/Rewind.Cli` | the `rewind` command |
| `src/Rewind.Gui` | the desktop app (WPF): Material 3 Expressive controls, the updater, and Google Sans and Google Sans Code |
| `src/Rewind.Lab` | `rewind-lab`, commands for measuring things during development (`hir-stats`, `diff-exec`, `sig-apply` and more) |
| `installer/` | `pack.ps1`, which builds the installer, and the version number |
| `.github/workflows/` | the release workflow |
| `signatures/` | signature libraries |
| `assets/` | the logo and banner, in light and dark versions (SVG and PNG), the app icon and the screenshots |

The test games and their ground truth are kept separately and aren't included.

## License

Rewind is licensed under the [Apache License 2.0](LICENSE). You're free to use it, fork it and change it. If
you share it or a modified version, keep the [NOTICE](NOTICE) file so the original project gets credit, and
mark the files you changed.

The libraries and fonts Rewind is built with keep their own licenses; they're listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
