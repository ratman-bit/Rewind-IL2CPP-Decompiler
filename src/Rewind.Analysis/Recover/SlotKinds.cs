using Rewind.Analysis.Hir;
using Rewind.Model;
using Rewind.Runtime;

namespace Rewind.Analysis.Recover;

/// <summary>
/// Takes apart a variable that holds a small number at one time and a reference at another.
///
/// The compiler gives two variables of the source one stack slot where only one of them is alive at a time - an
/// enum used before an exception is caught, and the exception caught. StackSplitting tells such lifetimes apart
/// before the code is typed; where it cannot (a handler, or a gap in the method, hides where one ends), the slot
/// comes out as one variable of the number's type, and the reference stored into it as 64 bits is cut to that
/// type's 32 or 8.
///
/// Which of the two a use means is plain from the use: an argument taken as an object, the owner of a field, an
/// operand of arithmetic. A slot read as a reference holds what was stored as a reference last, so each kind gets
/// a variable of its own: every store goes to the variable of what it stores (a zero to both: it is null as well
/// as 0), every read to the one of what it is read as.
/// </summary>
internal static class SlotKinds
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_SLOT_KINDS") != null;
    private static readonly bool Trace = Environment.GetEnvironmentVariable("REWIND_SLOT_KINDS_TRACE") != null;

    public const string Left = "a reference kept in the stack slot of a number";

    /// <summary>How many variables were taken apart. One whose address is taken cannot be: that is reported.</summary>
    public static int Run(HMethod method, Il2CppModel model)
    {
        if (Disabled) return 0;
        // The references each variable is given, and whether its address is taken (then a use through the address
        // may be of either kind).
        Dictionary<HVar, List<TypeSig>>? given = null;
        foreach (HBlock block in method.Blocks)
            foreach (HStmt s in block.Statements)
                if (s is HAssign { Target: HLocal { Variable: var v }, Value: var value } && IsNarrow(v.Type) && IsObject(value))
                {
                    given ??= [];
                    if (!given.TryGetValue(v, out List<TypeSig>? types)) given[v] = types = [];
                    types.Add(value.Type!);
                }
        if (given == null) return 0;
        foreach (HTryRegion region in method.TryRegions.Values)
            if (region.Exception != null) given.Remove(region.Exception);
        bool left = false;
        foreach (HBlock block in method.Blocks)
            foreach (HStmt s in block.Statements)
                FinallyFolding.Visit(s, e =>
                {
                    if (e is HAddressOf { Target: HLocal { Variable: var taken } }) left |= given.Remove(taken);
                });
        if (left && method.Problems.Count < 64 && !method.Problems.Contains(Left)) method.Problems.Add(Left);
        if (given.Count == 0) return 0;

        var references = new Dictionary<HVar, HVar>();
        foreach (var (v, types) in given)
        {
            TypeSig type = types.All(t => t.Key == types[0].Key) ? types[0] : Common(types) ?? model.Sigs.Primitive(Il2CppTypeEnum.Object);
            references[v] = method.NewLocal(type, "r");
            if (Trace) Console.Error.WriteLine($"[slot-kinds] {method.Method.FullName}: {v.Name} ({v.Type.ShortName}) also holds {string.Join(", ", types.Select(t => t.ShortName).Distinct())}");
        }

        foreach (HBlock block in method.Blocks)
            for (int i = 0; i < block.Statements.Count; i++)
                switch (block.Statements[i])
                {
                    case HAssign { Target: HLocal { Variable: var v } } a when references.TryGetValue(v, out HVar? r):
                        if (a.Value is HConst { Value: null or 0 or 0L or false })
                        {
                            block.Statements.Insert(i + 1, new HAssign(new HLocal(r) { Type = r.Type }, new HConst(null, r.Type)) { Address = a.Address });
                            i++;
                        }
                        else if (IsObject(a.Value))
                        {
                            a.Value = Use(a.Value, true, references);
                            a.Target = new HLocal(r) { Type = r.Type };
                        }
                        else a.Value = Use(a.Value, false, references);
                        break;
                    case HAssign a:
                        a.Value = Use(a.Value, HirBuilder.IsReference(a.Target is HLocal { Variable.Type: var t } ? t : a.Target.Type), references);
                        a.Target = Use(a.Target, false, references);
                        break;
                    case HEval e: e.Expression = Use(e.Expression, false, references); break;
                    case HReturn { Value: { } value } ret: ret.Value = Use(value, HirBuilder.IsReference(method.Method.ReturnType), references); break;
                    case HThrow { Exception: { } thrown } raise: raise.Exception = Use(thrown, true, references); break;
                    case HBranch b: b.Condition = Use(b.Condition, false, references); break;
                    case HSwitch sw: sw.Value = Use(sw.Value, false, references); break;
                }
        return references.Count;
    }

    /// <summary>A reference to something, not the null a zero may stand for.</summary>
    private static bool IsObject(HExpr value) => HirBuilder.IsReference(value.Type) && value is not HConst { Value: not string };

    /// <summary>A number a reference does not fit in.</summary>
    private static bool IsNarrow(TypeSig? type) => type switch
    {
        PrimitiveSig p => p.Element is Il2CppTypeEnum.Boolean or Il2CppTypeEnum.Char or Il2CppTypeEnum.I1 or Il2CppTypeEnum.U1 or Il2CppTypeEnum.I2 or Il2CppTypeEnum.U2 or
            Il2CppTypeEnum.I4 or Il2CppTypeEnum.U4 or Il2CppTypeEnum.R4 or Il2CppTypeEnum.R8,
        { Definition: { IsEnum: true } } => true,
        _ => false,
    };

    /// <summary>The first of the types all the others derive from, or null.</summary>
    private static TypeSig? Common(List<TypeSig> types)
    {
        foreach (TypeSig wide in types)
        {
            if (wide.Definition is not { } ancestor || wide is SzArraySig) continue;
            if (types.All(t => t is not SzArraySig && t.Definition is { } d && DerivesFrom(d, ancestor))) return wide;
        }
        return null;
    }

    private static bool DerivesFrom(TypeDef type, TypeDef ancestor)
    {
        int guard = 0;
        for (TypeDef? t = type; t != null && guard++ < 64; t = t.BaseType?.Definition)
            if (ReferenceEquals(t, ancestor)) return true;
        return false;
    }

    /// <summary>An expression with every read of such a variable made one of the kind it is used as.</summary>
    private static HExpr Use(HExpr e, bool asReference, Dictionary<HVar, HVar> references)
    {
        HExpr In(HExpr inner, bool reference) => Use(inner, reference, references);
        switch (e)
        {
            case HLocal l:
                return references.TryGetValue(l.Variable, out HVar? r) && (asReference || HirBuilder.IsReference(l.Type)) ? new HLocal(r) { Type = r.Type } : e;
            case HField f: if (f.Object != null) f.Object = In(f.Object, (f.DeclaringType ?? f.Field.DeclaringType.Sig).IsValueType == false); break;
            case HElement el: el.Array = In(el.Array, true); el.Index = In(el.Index, false); break;
            case HArrayLength len: len.Array = In(len.Array, true); break;
            case HAddressOf a: a.Target = In(a.Target, false); break;
            case HDeref d: d.Pointer = In(d.Pointer, false); break;
            case HUnary u: u.Operand = In(u.Operand, false); break;
            case HBinary b: b.Left = In(b.Left, false); b.Right = In(b.Right, false); break;
            case HCompare c:
            {
                bool Object(HExpr x) => x is HConst { Value: null or string } || (x is not HConst && !(x is HLocal { Variable: var v } && references.ContainsKey(v)) && HirBuilder.IsReference(x.Type));
                bool objects = Object(c.Left) || Object(c.Right);
                c.Left = In(c.Left, objects);
                c.Right = In(c.Right, objects);
                break;
            }
            case HConv c: c.Operand = In(c.Operand, false); break;
            case HCall call:
                if (call.This != null) call.This = In(call.This, !call.Method.DeclaringType.IsValueType);
                Arguments(call.Method, call.Arguments);
                break;
            case HNewObject made: Arguments(made.Constructor, made.Arguments); break;
            case HNewArray na: na.Length = In(na.Length, false); break;
            case HTypeExpr t: if (t.Operand != null) t.Operand = In(t.Operand, t.Op is HTypeOp.IsInst or HTypeOp.CastClass or HTypeOp.UnboxAny); break;
            case HSelect s: s.Condition = In(s.Condition, false); s.WhenTrue = In(s.WhenTrue, asReference); s.WhenFalse = In(s.WhenFalse, asReference); break;
            case HOpaque o:
                for (int i = 0; i < o.Operands.Length; i++) o.Operands[i] = In(o.Operands[i], false);
                break;
        }
        return e;

        void Arguments(MethodDef callee, HExpr[] arguments)
        {
            for (int i = 0; i < arguments.Length; i++)
                if (arguments[i] != null)
                    arguments[i] = In(arguments[i], i < callee.Parameters.Length && HirBuilder.IsReference(callee.Parameters[i].Type) && callee.Parameters[i].Type is not GenericParamSig);
        }
    }
}
