using Rewind.Analysis.Hir;
using Rewind.Model;
using Rewind.Runtime;

namespace Rewind.Analysis.Recover;

/// <summary>
/// The machine moves a float through general registers and stack slots as plain bits. Where a fold puts such a
/// move together after the values were typed - a struct filled field by field from locals, a constant local folded
/// into its use - an integer of the float's size can end up assigned to a float place (or the other way round)
/// with nothing in between. As C# that would convert the number (0x3F000000 would become 1.06e9, not 0.5f); what
/// the machine did is copy the bits. Such an assignment is written with BitConverter (a constant as the float it
/// stands for). Numeric conversions are explicit in the recovered code (HConv), so a bare integer here is a move.
/// </summary>
internal static class FloatBitMoves
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_FLOAT_BIT_MOVES") != null;

    public static int Run(HMethod method, Il2CppModel model)
    {
        if (Disabled) return 0;
        TypeDef? converter = model.FindType("System.BitConverter");
        if (converter == null) return 0;
        MethodDef? Named(string name) => converter.Methods.FirstOrDefault(m => m.Name == name && m.IsStatic && m.Parameters.Length == 1);
        int fixedUp = 0;
        foreach (HBlock block in method.Blocks)
            foreach (HStmt s in block.Statements)
            {
                if (s is not HAssign assign) continue;
                TypeSig? target = TypeOf(assign.Target), value = TypeOf(assign.Value);
                if (Element(target) is not { } to || Element(value) is not { } from) continue;
                HExpr? moved = (to, from) switch
                {
                    (Il2CppTypeEnum.R4, Il2CppTypeEnum.I4 or Il2CppTypeEnum.U4) => assign.Value is HConst { Value: int or uint } c
                        ? new HConst(BitConverter.Int32BitsToSingle(unchecked((int)Convert.ToInt64(c.Value))), target)
                        : Call(Named("Int32BitsToSingle"), assign.Value, target!),
                    (Il2CppTypeEnum.R8, Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8) => assign.Value is HConst { Value: long or ulong } d
                        ? new HConst(BitConverter.Int64BitsToDouble(d.Value is long l ? l : unchecked((long)(ulong)d.Value!)), target)
                        : Call(Named("Int64BitsToDouble"), assign.Value, target!),
                    (Il2CppTypeEnum.I4, Il2CppTypeEnum.R4) => Call(Named("SingleToInt32Bits"), assign.Value, target!),
                    (Il2CppTypeEnum.I8, Il2CppTypeEnum.R8) => Call(Named("DoubleToInt64Bits"), assign.Value, target!),
                    _ => null,
                };
                if (moved == null) continue;
                assign.Value = moved;
                fixedUp++;
            }
        return fixedUp;
    }

    private static HExpr? Call(MethodDef? method, HExpr argument, TypeSig type) =>
        method == null ? null : new HCall { Method = method, Arguments = [argument], Type = type };

    private static Il2CppTypeEnum? Element(TypeSig? type) => type is PrimitiveSig { Element: var e } ? e : null;

    private static TypeSig? TypeOf(HExpr e) => e switch
    {
        HLocal { Variable: var v } local => v.Type ?? local.Type,
        _ => e.Type,
    };
}
