using Iced.Intel;
using Rewind.Model;
using Decoder = Iced.Intel.Decoder;

namespace Rewind.Analysis.Runtime;

/// <summary>
/// Finds runtime support functions whose own few instructions say what they are, where no signature library
/// recognized them.
/// </summary>
public static class HelperShapes
{
    private static readonly bool NoWidened = Environment.GetEnvironmentVariable("REWIND_NO_WIDENED_HELPERS") != null;

    /// <summary>Adds what the code shows to <paramref name="helpers"/>; returns a line for the log, or null.</summary>
    public static string? Identify(Il2CppModel model, ModelCodeContext context, CodeIndex code, RuntimeHelpers helpers)
    {
        if (model.Image.Arch != Rewind.Binary.CpuArch.X64) return null;
        var found = new List<string>();
        if (!NoWidened && AddWidenedTargets(model, context, code, helpers) is > 0 and var widened)
            found.Add($"{widened} called through a function that only widens arguments");
        if (!NoAccessors && AddArrayAccessors(model, context, code, helpers) is { Count: > 0 } accessors)
            found.Add($"{accessors.Count} array element accessors (" + string.Join(", ", accessors.Take(8).Select(a => $"0x{a:X}")) + (accessors.Count > 8 ? ", ...)" : ")"));
        if (AddCxxThrow(model, context, code, helpers) is { } cxxThrow)
            found.Add($"_CxxThrowException at 0x{cxxThrow:X}");
        if (AddPInvokeResolver(model, context, code, helpers) is { } pinvoke)
            found.Add($"il2cpp_codegen_resolve at 0x{pinvoke:X}");
        return found.Count == 0 ? null : "shapes:   found by their code: " + string.Join("; ", found);
    }

    private const uint MsvcEhMagic = 0x19930520;
    private const uint MsvcEhExceptionCode = 0xE06D7363;

    /// <summary>
    /// MSVC's _CxxThrowException on Windows x64: a small non-managed function that loads both the C++ EH magic
    /// constant 0x19930520 and the SEH exception code 0xE06D7363 (into ECX for RaiseException).
    /// Other functions of the C++ runtime have both as well: they compare an exception's code with the one and its
    /// magic with the other. This one hands the code to RaiseException, which the image imports by name.
    /// </summary>
    private static ulong? AddCxxThrow(Il2CppModel model, ModelCodeContext context, CodeIndex code, RuntimeHelpers helpers)
    {
        if (model.Image.Os != Rewind.Binary.TargetOs.Windows || helpers.ByAddress.Values.Any(i => i.Kind == HelperKind.CxxThrow))
            return null;
        var hits = new HashSet<ulong>();
        foreach (ulong start in context.FunctionStarts)
        {
            if (context.IsManaged(start) || helpers.At(start) != null) continue;
            if (code.Get(start) is not { Instructions: >= 10 and <= 80, IsThunk: false }) continue;
            List<Instruction> body = Decode(model, start, 80);
            bool hasMagic = false, hasCode = false, loaded = false;
            foreach (Instruction ins in body)
            {
                if (loaded && ins.Mnemonic == Mnemonic.Call)
                {
                    loaded = false;
                    hasCode |= ins.IsIPRelativeMemoryOperand && model.Image.ImportSlots.TryGetValue(ins.IPRelativeMemoryAddress, out string? import) &&
                               import.EndsWith("!RaiseException", StringComparison.OrdinalIgnoreCase);
                }
                if (ins.Mnemonic != Mnemonic.Mov || ins.OpCount < 2 ||
                    ins.Op1Kind is not (OpKind.Immediate32 or OpKind.Immediate32to64)) continue;
                if (ins.Immediate32 == MsvcEhMagic) hasMagic = true;
                else if (ins.Immediate32 == MsvcEhExceptionCode && ins.Op0Kind == OpKind.Register && ins.Op0Register == Register.ECX) loaded = true;
            }
            if (hasMagic && hasCode) hits.Add(start);
        }
        if (hits.Count != 1) return null;
        ulong address = hits.First();
        var info = new HelperInfo(HelperKind.CxxThrow, 2, true, false, "_CxxThrowException (by its code)");
        helpers.Add(address, info);
        foreach (ulong start in context.FunctionStarts)
            if (!context.IsManaged(start) && helpers.At(start) == null && code.ThunkTarget(start) == address)
                helpers.Add(start, info);
        return address;
    }

    /// <summary>
    /// Finds il2cpp_codegen_resolve on x64 from P/Invoke declaration wrappers when the signature library missed it,
    /// so both PInvokeImports and method recovery recognize calls to the resolver.
    /// </summary>
    private static ulong? AddPInvokeResolver(Il2CppModel model, ModelCodeContext context, CodeIndex code, RuntimeHelpers helpers)
    {
        if (helpers.ByAddress.Values.Any(i => i.Kind == HelperKind.ResolvePInvoke)) return null;
        var declarations = new List<MethodDef>();
        foreach (MethodDef method in model.Methods)
            if ((method.Flags & MethodDef.PInvokeImpl) != 0 && method.Address != 0)
                declarations.Add(method);
        if (declarations.Count < 3) return null;
        ulong address = PInvokeImports.ResolverByUseX64(model.Image, declarations);
        if (address == 0 || context.IsManaged(address) || helpers.At(address) != null) return null;
        var info = new HelperInfo(HelperKind.ResolvePInvoke, 1, false, true, "il2cpp_codegen_resolve (by its use)");
        helpers.Add(address, info);
        ulong onward = code.ThunkTarget(address);
        if (onward != 0 && onward != address && !context.IsManaged(onward) && helpers.At(onward) == null)
            helpers.Add(onward, info);
        return address;
    }

    private static readonly bool NoAccessors = Environment.GetEnvironmentVariable("REWIND_NO_ACCESSOR_SHAPES") != null;

    /// <summary>
    /// An array type's own element accessors (GetAt, SetAt, GetAddressAt), which the compiler keeps as functions
    /// of their own, one per element type: the library has those of the types its builds used. Each is the
    /// bounds check and one access, and nothing else: "cmp edx, [rcx+max_length]; jae throw; one load, store or
    /// lea of [rcx+rdx*size+elements] from or into the argument or result register; ret", the throw being a call
    /// to the identified index-out-of-range thrower. Only accessors of values in one register come out this way
    /// (references go through a write barrier, structs are copied), which is what the translation takes.
    /// </summary>
    private static List<ulong> AddArrayAccessors(Il2CppModel model, ModelCodeContext context, CodeIndex code, RuntimeHelpers helpers)
    {
        var added = new List<ulong>();
        if (!helpers.ByAddress.Values.Any(i => i.Kind == HelperKind.ThrowIndexOutOfRange)) return added;
        foreach (ulong start in context.FunctionStarts)
        {
            if (context.IsManaged(start) || helpers.At(start) != null || ArrayAccessor(model, code, helpers, start) is not { } kind) continue;
            string name = kind switch { HelperKind.ArrayGetAt => "GetAt", HelperKind.ArraySetAt => "SetAt", _ => "GetAddressAt" };
            helpers.Add(start, kind == HelperKind.ArraySetAt
                ? new HelperInfo(kind, 3, false, false, name + " (by its code)")
                : new HelperInfo(kind, 2, false, true, name + " (by its code)"));
            added.Add(start);
        }
        return added;
    }

    private const int ArrayLengthOffset = 0x18, ArrayElementsOffset = 0x20;

    private static HelperKind? ArrayAccessor(Il2CppModel model, CodeIndex code, RuntimeHelpers helpers, ulong start)
    {
        List<Instruction> body = Decode(model, start, 8);
        int i = 0;
        int frame = 0;
        if (i < body.Count && body[i] is { Mnemonic: Mnemonic.Sub, Op0Register: Register.RSP, Op1Kind: OpKind.Immediate8to64 or OpKind.Immediate32to64 } sub)
        {
            frame = (int)sub.GetImmediate(1);
            i++;
        }
        // The bounds check.
        if (i + 1 >= body.Count || body[i] is not { Mnemonic: Mnemonic.Cmp, Op0Kind: OpKind.Register, Op1Kind: OpKind.Memory } check ||
            check.Op0Register is not (Register.EDX or Register.RDX) || check.MemoryBase != Register.RCX || check.MemoryIndex != Register.None ||
            check.MemoryDisplacement64 != ArrayLengthOffset)
            return null;
        if (body[i + 1] is not { Mnemonic: Mnemonic.Jae, Op0Kind: OpKind.NearBranch64 } jump || !Throws(model, code, helpers, jump.NearBranchTarget)) return null;
        i += 2;
        // The access.
        if (i >= body.Count) return null;
        Instruction access = body[i++];
        HelperKind kind;
        bool element(int operand) =>
            access.GetOpKind(operand) == OpKind.Memory && access.MemoryBase == Register.RCX && access.MemoryIndex == Register.RDX &&
            access.MemoryDisplacement64 == ArrayElementsOffset && access.MemorySegment == Register.DS;
        if (access.Mnemonic == Mnemonic.Lea && access.Op0Register == Register.RAX && element(1)) kind = HelperKind.ArrayGetAddressAt;
        else if (access.Mnemonic is Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd && element(0) && access.Op1Kind == OpKind.Register &&
                 access.Op1Register.GetFullRegister() is Register.R8 or Register.ZMM2)
            kind = HelperKind.ArraySetAt;
        else if (access.Mnemonic is Mnemonic.Mov or Mnemonic.Movzx or Mnemonic.Movsx or Mnemonic.Movss or Mnemonic.Movsd && element(1) &&
                 access.Op0Kind == OpKind.Register && access.Op0Register.GetFullRegister() is Register.RAX or Register.ZMM0)
            kind = HelperKind.ArrayGetAt;
        else return null;
        // Nothing else before the return.
        if (frame != 0)
        {
            if (i >= body.Count || body[i] is not { Mnemonic: Mnemonic.Add, Op0Register: Register.RSP } add || (int)add.GetImmediate(1) != frame) return null;
            i++;
        }
        return i < body.Count && body[i].Mnemonic == Mnemonic.Ret && body[i].OpCount == 0 ? kind : null;
    }

    /// <summary>Whether the code at the address calls or jumps to the index-out-of-range thrower first thing.</summary>
    private static bool Throws(Il2CppModel model, CodeIndex code, RuntimeHelpers helpers, ulong at)
    {
        List<Instruction> body = Decode(model, at, 1);
        return body.Count == 1 && body[0].Mnemonic is Mnemonic.Call or Mnemonic.Jmp && body[0].Op0Kind == OpKind.NearBranch64 &&
               (helpers.KindAt(body[0].NearBranchTarget) == HelperKind.ThrowIndexOutOfRange ||
                helpers.KindAt(code.ThunkTarget(body[0].NearBranchTarget)) == HelperKind.ThrowIndexOutOfRange);
    }

    private static List<Instruction> Decode(Il2CppModel model, ulong start, int count)
    {
        var list = new List<Instruction>();
        ReadOnlySpan<byte> bytes = model.Image.SpanToSectionEnd(start);
        if (bytes.Length == 0) return list;
        var decoder = Decoder.Create(64, new ByteArrayCodeReader(bytes[..Math.Min(bytes.Length, count * 15)].ToArray()), start);
        while (list.Count < count)
        {
            decoder.Decode(out Instruction ins);
            if (ins.IsInvalid) break;
            list.Add(ins);
            if (ins.FlowControl is FlowControl.Return or FlowControl.UnconditionalBranch) break;
        }
        return list;
    }

    /// <summary>
    /// A support function can be a wrapper that does nothing but widen its 32-bit arguments to 64 bits and jump to
    /// the function that does the work: SZArrayNew(klass, uint32 length) is "mov edx, edx; jmp Array::NewSpecific".
    /// The library recognizes the wrapper, but code built with whole-program optimization mostly calls the function
    /// behind it, passing the length already widened. That function does what the wrapper does, for every argument
    /// the wrapper can pass on, and is the same helper. (Not where something else is known to be there, nor a
    /// compiled method, nor where the wrapper does anything but widen a register into itself.)
    /// </summary>
    private static int AddWidenedTargets(Il2CppModel model, ModelCodeContext context, CodeIndex code, RuntimeHelpers helpers)
    {
        int added = 0;
        foreach (var (address, info) in helpers.ByAddress.ToList())
        {
            if (info.Kind == HelperKind.None || WidenedJumpTarget(model, address) is not { } next) continue;
            ulong target = code.ThunkTarget(next);
            foreach (ulong at in new[] { next, target }.Distinct())
            {
                if (at == address || context.IsManaged(at) || helpers.At(at) != null) continue;
                helpers.Add(at, info with { Name = info.Name + " (the function it widens its arguments for)" });
                added++;
            }
        }
        return added;
    }

    /// <summary>Where the function jumps when all it does before is "mov r32, r32" of an argument register into itself.</summary>
    private static ulong? WidenedJumpTarget(Il2CppModel model, ulong start)
    {
        ReadOnlySpan<byte> bytes = model.Image.SpanToSectionEnd(start);
        if (bytes.Length == 0) return null;
        var decoder = Decoder.Create(64, new ByteArrayCodeReader(bytes[..Math.Min(bytes.Length, 64)].ToArray()), start);
        bool widens = false;
        for (int i = 0; i < 5; i++)
        {
            decoder.Decode(out Instruction ins);
            if (ins.IsInvalid) return null;
            if (ins.Mnemonic == Mnemonic.Jmp && ins.Op0Kind == OpKind.NearBranch64)
                return widens ? ins.NearBranchTarget : null;
            if (ins.Mnemonic != Mnemonic.Mov || ins.Op0Kind != OpKind.Register || ins.Op1Kind != OpKind.Register ||
                ins.Op0Register != ins.Op1Register || ins.Op0Register is not (Register.ECX or Register.EDX or Register.R8D or Register.R9D))
                return null;
            widens = true;
        }
        return null;
    }
}
