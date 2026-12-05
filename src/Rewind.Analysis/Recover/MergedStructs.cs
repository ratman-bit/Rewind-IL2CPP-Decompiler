using Rewind.Analysis.Hir;
using Rewind.Model;
using Rewind.Runtime;

namespace Rewind.Analysis.Recover;

/// <summary>
/// A struct that reaches a join in pieces, put back as one value.
///
/// Where two ways meet with a struct each ("x = flag ? a : b", a Nullable that holds a value on one way and none
/// on the other), the compiler carries the struct across in registers: on each way its fields go into the
/// registers (two ints side by side in one, a flag in another), and after the join the struct is filled from them
/// field by field. What comes out is variables that hold bits of fields, set on each way and read once after the
/// join - "d.flags = (int)m; d.hi = (int)(m >> 32)" - where the source handed the struct over whole; and the fields
/// named are often ones that cannot be named at all (a decimal's, a Nullable's).
///
/// Here such a run of stores - into every field of a struct variable, down to the fields of the structs inside it,
/// each from bits of a variable that is set once on every way into the block and read nowhere else - becomes one
/// assignment from a variable of the struct's type, which each way sets to what it carried: the struct whose
/// fields it put into those bits, each into its own place, or the default where all of them are zero.
/// </summary>
internal static class MergedStructs
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_MERGED_STRUCTS") != null;

    private sealed record Leaf(FieldDef[] Path, TypeSig Type, int Offset, int Bits, bool Flag);

    /// <summary>A field of the struct, and where its bits are in a variable that comes into a block.</summary>
    private sealed record Need(Leaf Leaf, HVar Carrier, int Offset);

    /// <summary>What is changed where the run is taken apart: per block, statements that go and one that is set.</summary>
    private sealed class Plan
    {
        public readonly HashSet<HStmt> Removed = [];
        public readonly List<(HBlock Block, HStmt Anchor, HExpr Value)> Sets = [];
        public readonly HashSet<HBlock> Seen = [];
    }

    public static bool Run(HMethod method, ProgramAnalysis program)
    {
        if (Disabled) return false;
        bool any = false;
        for (int round = 0; round < 16; round++)
        {
            if (!Once(method, program)) break;
            any = true;
        }
        if (any) HirCleanup.Run(method);
        return any;
    }

    private sealed class Facts(HMethod method)
    {
        public readonly HMethod Method = method;
        public readonly Dictionary<HBlock, List<HBlock>> Predecessors = MergedStructs.Predecessors(method);
        public readonly Dictionary<HVar, int> Reads = MergedStructs.Reads(method);
        public readonly Dictionary<HVar, List<(HBlock Block, int Index)>> Defs = MergedStructs.Defs(method);
    }

    private static bool Once(HMethod method, ProgramAnalysis program)
    {
        var facts = new Facts(method);
        foreach (HBlock block in method.Blocks)
        {
            if (!facts.Predecessors.TryGetValue(block, out List<HBlock>? into) || into.Count == 0) continue;
            for (int i = 0; i < block.Statements.Count; i++)
            {
                if (block.Statements[i] is not HAssign { Target: HField first } || Root(first, out _) is not HLocal { Variable: var whole } place) continue;
                if (TypeOf(place) is not { } type || !IsStruct(type) || Leaves(program, type) is not var (leaves, union)) continue;
                if (TryRun(method, block, i, type, whole, leaves, union, facts)) return true;
            }
        }
        return false;
    }

    /// <summary>A run of stores into the fields of one struct variable, each from bits of a variable.</summary>
    private sealed record StoreRun(HBlock Block, HVar Whole, List<Need> Needs, List<int> Stores);

    private static StoreRun? Scan(HBlock block, int start, HVar whole, List<Leaf> leaves, bool union)
    {
        List<HStmt> s = block.Statements;
        var needs = new List<Need>();
        var stores = new List<int>();
        var stored = new List<Leaf>();
        for (int j = start; j < s.Count && j - start < 64; j++)
        {
            if (s[j] is HAssign { Target: HField target, Value: var value } && Root(target, out List<FieldDef> path) is HLocal { Variable: var on } && ReferenceEquals(on, whole))
            {
                Leaf? leaf = leaves.FirstOrDefault(l => l.Path.SequenceEqual(path));
                // (In a union, a store over bytes already filled starts something else.)
                if (leaf == null || stored.Any(x => x.Offset < leaf.Offset + leaf.Bits / 8 && leaf.Offset < x.Offset + x.Bits / 8)) { Why(1); return null; }
                if (Carried(value, leaf) is not var (carrier, offset)) { Why(2); return null; }
                stored.Add(leaf);
                needs.Add(new Need(leaf, carrier, offset));
                stores.Add(j);
                if (Complete(leaves, stored, union)) break;
                continue;
            }
            // (A value on its way to somewhere else, worked out in between: it stays where it is.)
            if (s[j] is HAssign { Target: HLocal { Variable: var other }, Value: var computed } && !ReferenceEquals(other, whole) && HirBuilder.IsPure(computed) &&
                !Mentions(computed, whole) && !needs.Any(p => ReferenceEquals(p.Carrier, other)))
                continue;
            break;
        }
        if (!Complete(leaves, stored, union)) { Why(3); return null; }
        return new StoreRun(block, whole, needs, stores);
    }

    private static bool SameNeeds(List<Need> a, List<Need> b) =>
        a.Count == b.Count && a.All(x => b.Any(y => y.Leaf.Path.SequenceEqual(x.Leaf.Path) && ReferenceEquals(y.Carrier, x.Carrier) && y.Offset == x.Offset));

    private static bool TryRun(HMethod method, HBlock block, int start, TypeSig type, HVar whole, List<Leaf> leaves, bool union, Facts facts)
    {
        if (Scan(block, start, whole, leaves, union) is not { } first) return false;
        var runs = new List<StoreRun> { first };
        var carriers = first.Needs.Select(n => n.Carrier).Distinct().ToList();
        if (carriers.Any(c => ReferenceEquals(c, whole))) return Why(4);
        // The carriers are read by the run and nowhere else - or by other runs that take the same bits for the
        // same fields of a struct of the same type (one struct copied twice after the join).
        if (carriers.Any(c => facts.Reads.GetValueOrDefault(c) != first.Needs.Count(n => ReferenceEquals(n.Carrier, c))))
        {
            if (NoSharedCarriers) return Why(4);
            foreach (HBlock other in facts.Method.Blocks)
                for (int i = 0; i < other.Statements.Count; i++)
                {
                    if (ReferenceEquals(other, block) && first.Stores.Contains(i)) continue;
                    if (other.Statements[i] is not HAssign { Target: HField f } || Root(f, out _) is not HLocal { Variable: var into } place ||
                        ReferenceEquals(into, whole) && ReferenceEquals(other, block) || TypeOf(place)?.Key != type.Key) continue;
                    if (runs.Any(r => ReferenceEquals(r.Block, other) && r.Stores.Contains(i))) continue;
                    if (Scan(other, i, into, leaves, union) is not { } next || !SameNeeds(next.Needs, first.Needs)) continue;
                    if (ReferenceEquals(into, whole) || carriers.Contains(into)) return Why(4);
                    runs.Add(next);
                    i = next.Stores[^1];
                }
            foreach (HVar c in carriers)
                if (facts.Reads.GetValueOrDefault(c) != runs.Sum(r => r.Needs.Count(n => ReferenceEquals(n.Carrier, c))))
                    return Why(4);
        }

        var plan = new Plan();
        plan.Seen.Add(block);
        if (!Resolve(block, first.Needs, type, facts, plan, 0)) return false;
        // (A copy made on a way into the join, before the struct is there, is no copy of it.)
        if (runs.Any(r => !ReferenceEquals(r.Block, block) && plan.Seen.Contains(r.Block))) return Why(19);

        // One variable of the struct's type, set on each way; each run is the struct taken from it.
        HVar carried = method.NewLocal(type, "m");
        var setAt = plan.Sets.ToDictionary(x => x.Anchor, x => x.Value);
        foreach (HBlock touched in plan.Seen)
        {
            if (ReferenceEquals(touched, block)) continue;
            List<HStmt> f = touched.Statements;
            var rebuilt = new List<HStmt>(f.Count);
            foreach (HStmt statement in f)
            {
                if (setAt.TryGetValue(statement, out HExpr? value))
                    rebuilt.Add(new HAssign(new HLocal(carried) { Type = type }, value) { Address = statement.Address });
                else if (!plan.Removed.Contains(statement)) rebuilt.Add(statement);
            }
            f.Clear();
            f.AddRange(rebuilt);
        }
        foreach (var inBlock in runs.GroupBy(r => r.Block))
        {
            List<HStmt> s = inBlock.Key.Statements;
            var firstStores = inBlock.ToDictionary(r => r.Stores[0], r => r.Whole);
            var run = new HashSet<int>(inBlock.SelectMany(r => r.Stores));
            var replaced = new List<HStmt>(s.Count);
            for (int k = 0; k < s.Count; k++)
            {
                if (firstStores.TryGetValue(k, out HVar? into))
                    replaced.Add(new HAssign(new HLocal(into) { Type = type }, new HLocal(carried) { Type = type }) { Address = s[k].Address });
                else if (!run.Contains(k)) replaced.Add(s[k]);
            }
            s.Clear();
            s.AddRange(replaced);
        }
        return true;
    }

    private static readonly bool NoSharedCarriers = Environment.GetEnvironmentVariable("REWIND_NO_SHARED_CARRIERS") != null;

    /// <summary>
    /// What each way into a block carries in the variables the needs name: the struct whose fields they hold, or
    /// zeros - or, where a way only passes on variables that came into it ("m20 = m18" at a join before), what the
    /// ways into that one carry.
    /// </summary>
    private static bool Resolve(HBlock join, List<Need> needs, TypeSig type, Facts facts, Plan plan, int depth)
    {
        if (depth > 6 || !facts.Predecessors.TryGetValue(join, out List<HBlock>? into) || into.Count == 0) return Why(5);
        var carriers = needs.Select(n => n.Carrier).Distinct().ToList();
        // Each carrier: set once on each way in and nowhere else.
        foreach (HVar carrier in carriers)
        {
            if (carrier.AddressTaken) return Why(6);
            if (!facts.Defs.TryGetValue(carrier, out var sets) || sets.Count != into.Count) return Why(7);
            foreach (HBlock from in into)
                if (sets.Count(d => ReferenceEquals(d.Block, from)) != 1)
                    return Why(8);
        }
        foreach (HBlock from in into)
        {
            if (from.Scope != join.Scope || !plan.Seen.Add(from)) return Why(9);
            List<HStmt> f = from.Statements;
            int SetAt(HVar carrier) => facts.Defs[carrier].First(d => ReferenceEquals(d.Block, from)).Index;
            int at = carriers.Max(SetAt);
            HExpr? source = null;
            bool zero = true;
            var passed = new List<Need>();
            foreach (Need need in needs)
            {
                int set = SetAt(need.Carrier);
                if (Bits(((HAssign)f[set]).Value, need.Offset, need.Leaf.Bits, f, set) is not var (bits, readAt, inVariable, inOffset)) return Why(10);
                if (inVariable != null)
                {
                    // Bits of a variable that came into this block: a join further up.
                    passed.Add(new Need(need.Leaf, inVariable, inOffset));
                    continue;
                }
                if (IsZero(bits!))
                {
                    if (source != null) return Why(11);
                    continue;
                }
                zero = false;
                // The leaf's own field of some struct of the same type: its first fields lead to that struct.
                HExpr? of = bits;
                for (int k = need.Leaf.Path.Length - 1; k >= 0 && of != null; k--)
                    of = of is HField { Object: { } o } read && ReferenceEquals(read.Field, need.Leaf.Path[k]) ? o : null;
                if (of == null || TypeOf(of)?.Key != type.Key || !HirBuilder.IsPure(of)) return Why(12);
                if (source == null) source = of;
                else if (!HirCleanup.Same(source, of)) return Why(13);
                // Still what it was where the struct is handed over.
                if (!StructFolding.Movable(bits!, f, readAt, at, null)) return Why(14);
            }
            foreach (HVar carrier in carriers) plan.Removed.Add(f[SetAt(carrier)]);
            if (passed.Count != 0)
            {
                // All of it passed on, nothing of it made here; what passes it on reads nothing else.
                if (passed.Count != needs.Count) return Why(15);
                foreach (HVar inner in passed.Select(n => n.Carrier).Distinct())
                {
                    int uses = 0;
                    foreach (HVar carrier in carriers)
                        FinallyFolding.Visit(f[SetAt(carrier)], e => uses += e is HLocal { Variable: var v } && ReferenceEquals(v, inner) ? 1 : 0);
                    if (inner.AddressTaken || facts.Reads.GetValueOrDefault(inner) != uses) return Why(16);
                }
                foreach (HVar carrier in carriers)
                    if (!HirBuilder.IsPure(((HAssign)f[SetAt(carrier)]).Value)) return Why(17);
                if (!Resolve(from, passed, type, facts, plan, depth + 1)) return false;
                continue;
            }
            if (zero) source = new HTypeExpr(HTypeOp.Default, type, null) { Type = type };
            else if (source == null) return Why(18);
            plan.Sets.Add((from, f[at], source));
        }
        return true;
    }

    /// <summary>Whether the stored fields make up the whole struct: all of them, or - in a union - each byte some field has, once.</summary>
    private static bool Complete(List<Leaf> leaves, List<Leaf> stored, bool union)
    {
        if (!union) return stored.Count == leaves.Count;
        foreach (Leaf leaf in leaves)
            for (int b = leaf.Offset; b < leaf.Offset + leaf.Bits / 8; b++)
                if (!stored.Any(x => x.Offset <= b && b < x.Offset + x.Bits / 8))
                    return false;
        return true;
    }

    private static readonly bool Trace = Environment.GetEnvironmentVariable("REWIND_TRACE_MERGED") != null;

    private static bool Why(int at)
    {
        if (Trace) Console.Error.WriteLine($"[merged] refused at {at}");
        return false;
    }

    // ---- the struct's leaves -----------------------------------------------------------------------------------

    /// <summary>
    /// The scalar fields of a struct, down through the structs inside it, with where each lies; and whether some of
    /// them lie over others (a union). Null where the layout is not known.
    /// </summary>
    private static (List<Leaf>, bool)? Leaves(ProgramAnalysis program, TypeSig type)
    {
        var list = new List<Leaf>();
        bool union = false;
        return Collect(program, type, [], 0, list, ref union, 0) && list.Count is > 0 and <= 32 ? (list, union) : null;
    }

    private static bool Collect(ProgramAnalysis program, TypeSig type, List<FieldDef> path, int at, List<Leaf> list, ref bool union, int depth)
    {
        if (depth > 4) return false;
        TypeLayout layout = program.Layouts.Of(type);
        if (!layout.Known || layout.Fields.Length == 0) return false;
        for (int a = 0; a < layout.Fields.Length; a++)
            for (int b = a + 1; b < layout.Fields.Length; b++)
                if (layout.Fields[a].Offset < layout.Fields[b].Offset + layout.Fields[b].Size && layout.Fields[b].Offset < layout.Fields[a].Offset + layout.Fields[a].Size)
                    union = true;
        foreach (FieldSlot slot in layout.Fields)
        {
            if (slot.Offset < 0) return false;
            path.Add(slot.Field);
            if (IsStruct(slot.Type))
            {
                if (!Collect(program, slot.Type, path, at + slot.Offset, list, ref union, depth + 1)) return false;
            }
            else
            {
                if (slot.Size is not (1 or 2 or 4 or 8)) return false;
                bool flag = slot.Type is PrimitiveSig { Element: Il2CppTypeEnum.Boolean };
                list.Add(new Leaf([.. path], slot.Type, at + slot.Offset, slot.Size * 8, flag));
            }
            path.RemoveAt(path.Count - 1);
        }
        return true;
    }

    private static bool IsStruct(TypeSig? t) => t is { IsValueType: true } and not (PrimitiveSig or PointerSig or ByRefSig) && t.Definition is { IsValueType: true, IsEnum: false };

    /// <summary>The variable a place is in, and the fields that lead from it to the place.</summary>
    private static HExpr Root(HExpr e, out List<FieldDef> path)
    {
        path = [];
        while (e is HField { Object: { } inner } f && !f.Field.IsStatic && IsStruct(TypeOf(inner)))
        {
            path.Insert(0, f.Field);
            e = inner;
        }
        return e;
    }

    // ---- bits ----------------------------------------------------------------------------------------------------

    private static int Width(TypeSig? t)
    {
        if (t?.Definition is { IsEnum: true } e && e.Fields.FirstOrDefault(f => !f.IsStatic) is { } underlying) t = underlying.Type;
        return t switch
        {
            PrimitiveSig p => p.Element switch
            {
                Il2CppTypeEnum.Boolean or Il2CppTypeEnum.I1 or Il2CppTypeEnum.U1 => 8,
                Il2CppTypeEnum.Char or Il2CppTypeEnum.I2 or Il2CppTypeEnum.U2 => 16,
                Il2CppTypeEnum.I4 or Il2CppTypeEnum.U4 or Il2CppTypeEnum.R4 => 32,
                Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8 or Il2CppTypeEnum.R8 or Il2CppTypeEnum.I or Il2CppTypeEnum.U => 64,
                Il2CppTypeEnum.String or Il2CppTypeEnum.Object => 64,
                _ => 0,
            },
            null => 0,
            _ when !t.IsValueType => 64,
            PointerSig => 64,
            _ => 0,
        };
    }

    private static int ConvWidth(HConvKind kind) => kind switch
    {
        HConvKind.I1 or HConvKind.U1 => 8,
        HConvKind.I2 or HConvKind.U2 => 16,
        HConvKind.I4 or HConvKind.U4 => 32,
        HConvKind.I8 or HConvKind.U8 or HConvKind.I or HConvKind.U => 64,
        _ => 0,
    };

    private static bool IsFloat(TypeSig? t) => t is PrimitiveSig { Element: Il2CppTypeEnum.R4 or Il2CppTypeEnum.R8 };

    /// <summary>
    /// The variable whose bits a stored value is, and where in it they start: "(int)(m >> 32)" is m from bit 32.
    /// A flag is "(byte)m != 0" as well (a yes/no kept as a number); its bits are the low byte then.
    /// </summary>
    private static (HVar, int)? Carried(HExpr value, Leaf leaf)
    {
        if (leaf.Flag && value is HCompare { Op: HCompareOp.Ne, Right: HConst { Value: int or long or bool } zero } test && IsZero(zero))
            value = test.Left;
        if (IsFloat(leaf.Type) || IsFloat(TypeOf(value))) return null;
        int offset = 0;
        for (int depth = 0; depth < 8; depth++)
        {
            switch (value)
            {
                case HConv c when ConvWidth(c.Kind) >= leaf.Bits && !IsFloat(TypeOf(c.Operand)):
                    value = c.Operand;
                    continue;
                case HBinary { Op: HBinaryOp.ShrUn or HBinaryOp.Shr, Right: HConst { Value: int or long } amount } shifted when Amount(amount) is > 0 and < 64 and var by && Width(TypeOf(shifted.Left)) >= by + offset + leaf.Bits:
                    offset += by;
                    value = shifted.Left;
                    continue;
                case HLocal { Variable: var v } when Width(v.Type) >= offset + leaf.Bits && !IsFloat(v.Type):
                    return (v, offset);
                default:
                    return null;
            }
        }
        return null;
    }

    /// <summary>
    /// Bits [offset, offset + count) of a value, as an expression of their own: a field read, or a constant. A
    /// variable set before in the block (a temporary on its way) is followed to what it was given; one that came
    /// into the block is named with where in it the bits are. Also where in the statements the expression stands
    /// (to check that it is still what it was further down).
    /// </summary>
    private static (HExpr? Bits, int At, HVar? Variable, int Offset)? Bits(HExpr e, int offset, int count, List<HStmt> statements, int at, int depth = 0)
    {
        if (depth > 12) return null;
        switch (e)
        {
            case HConst { Value: int or long or uint or ulong or short or ushort or byte or sbyte or bool } c:
            {
                ulong v = c.Value switch { bool b => b ? 1UL : 0UL, _ => unchecked((ulong)Convert.ToInt64(c.Value)) };
                ulong part = offset >= 64 ? 0 : v >> offset;
                if (count < 64) part &= (1UL << count) - 1;
                return part == 0 ? (new HConst(0, c.Type), at, null, 0) : null;
            }
            case HConst { Value: null }:
                return (e, at, null, 0);
            case HConv c when !IsFloat(TypeOf(c.Operand)) && ConvWidth(c.Kind) > 0:
            {
                int width = ConvWidth(c.Kind), inner = Width(TypeOf(c.Operand));
                if (inner == 0) return null;
                // Bits the conversion keeps of its operand; above it, zeros (or copies of the sign).
                if (offset + count <= Math.Min(width, inner)) return Bits(c.Operand, offset, count, statements, at, depth + 1);
                bool unsigned = c.Kind is HConvKind.U1 or HConvKind.U2 or HConvKind.U4 or HConvKind.U8 or HConvKind.U;
                if (offset >= inner && offset + count <= width && (unsigned || IsUnsigned(TypeOf(c.Operand)))) return (new HConst(0, c.Type), at, null, 0);
                return null;
            }
            case HBinary { Op: HBinaryOp.Or } or:
            {
                if (Zero(or.Right, offset, count)) return Bits(or.Left, offset, count, statements, at, depth + 1);
                if (Zero(or.Left, offset, count)) return Bits(or.Right, offset, count, statements, at, depth + 1);
                return null;
            }
            case HBinary { Op: HBinaryOp.Shl, Right: HConst { Value: int or long } amount } moved when Amount(amount) is > 0 and < 64 and var by:
                if (offset + count <= by) return (new HConst(0, e.Type), at, null, 0);
                if (offset >= by) return Bits(moved.Left, offset - by, count, statements, at, depth + 1);
                return null;
            case HBinary { Op: HBinaryOp.ShrUn, Right: HConst { Value: int or long } amount } shifted when Amount(amount) is > 0 and < 64 and var by &&
                                                                                                         offset + by + count <= Width(TypeOf(shifted.Left)):
                return Bits(shifted.Left, offset + by, count, statements, at, depth + 1);
            case HLocal { Variable: var v } when !v.AddressTaken:
            {
                // A temporary set earlier in the block, and not again on the way.
                for (int k = at - 1; k >= 0; k--)
                {
                    if (statements[k] is HAssign { Target: HLocal { Variable: var set }, Value: var given } && ReferenceEquals(set, v))
                        return Bits(given, offset, count, statements, k, depth + 1);
                }
                return offset + count <= Width(v.Type) && !IsFloat(v.Type) ? (null, at, v, offset) : null;
            }
            default:
                return offset == 0 && count == Width(TypeOf(e)) ? (e, at, null, 0) : null;
        }
    }

    private static TypeSig? TypeOf(HExpr e) => e.Type ?? (e as HLocal)?.Variable.Type;

    private static int Amount(HConst c) => (int)Convert.ToInt64(c.Value);

    private static bool IsUnsigned(TypeSig? t) => t is PrimitiveSig { Element: Il2CppTypeEnum.U1 or Il2CppTypeEnum.U2 or Il2CppTypeEnum.U4 or Il2CppTypeEnum.U8 or Il2CppTypeEnum.U or Il2CppTypeEnum.Boolean or Il2CppTypeEnum.Char };

    /// <summary>Whether bits [offset, offset + count) of a value are certainly zero.</summary>
    private static bool Zero(HExpr e, int offset, int count) => e switch
    {
        HConst { Value: int or long or uint or ulong } c => (offset >= 64 ? 0 : (unchecked((ulong)Convert.ToInt64(c.Value)) >> offset) & (count >= 64 ? ulong.MaxValue : (1UL << count) - 1)) == 0,
        HConv c when ConvWidth(c.Kind) > 0 && Width(TypeOf(c.Operand)) is > 0 and var inner =>
            offset >= ConvWidth(c.Kind) ||
            (offset >= inner && (c.Kind is HConvKind.U1 or HConvKind.U2 or HConvKind.U4 or HConvKind.U8 or HConvKind.U || IsUnsigned(TypeOf(c.Operand)))) ||
            (offset + count <= Math.Min(ConvWidth(c.Kind), inner) && Zero(c.Operand, offset, count)),
        HBinary { Op: HBinaryOp.Shl, Right: HConst { Value: int or long } amount } moved when Amount(amount) is var by => offset + count <= by || (offset >= by && Zero(moved.Left, offset - by, count)),
        HBinary { Op: HBinaryOp.Or } or => Zero(or.Left, offset, count) && Zero(or.Right, offset, count),
        _ => false,
    };

    private static bool IsZero(HExpr e) => e switch
    {
        HConst { Value: null } => true,
        HConst { Value: bool b } => !b,
        HConst { Value: int or long or uint or ulong or short or ushort or byte or sbyte } c => Convert.ToInt64(c.Value) == 0,
        _ => false,
    };

    // ---- the method's variables --------------------------------------------------------------------------------

    private static bool Mentions(HExpr e, HVar v)
    {
        bool found = false;
        FinallyFolding.Visit(new HEval(e), x => found |= x is HLocal { Variable: var l } && ReferenceEquals(l, v));
        return found;
    }

    private static Dictionary<HVar, int> Reads(HMethod method)
    {
        var reads = new Dictionary<HVar, int>();
        foreach (HBlock b in method.Blocks)
            foreach (HStmt s in b.Statements)
            {
                HExpr? target = s is HAssign { Target: HLocal } a ? a.Target : null;
                FinallyFolding.Visit(s, e =>
                {
                    if (e is HLocal { Variable: var v } && !ReferenceEquals(e, target)) reads[v] = reads.GetValueOrDefault(v) + 1;
                });
            }
        return reads;
    }

    private static Dictionary<HVar, List<(HBlock, int)>> Defs(HMethod method)
    {
        var defs = new Dictionary<HVar, List<(HBlock, int)>>();
        foreach (HBlock b in method.Blocks)
            for (int i = 0; i < b.Statements.Count; i++)
                if (b.Statements[i] is HAssign { Target: HLocal { Variable: var v } })
                {
                    if (!defs.TryGetValue(v, out var list)) defs[v] = list = [];
                    list.Add((b, i));
                }
        return defs;
    }

    private static Dictionary<HBlock, List<HBlock>> Predecessors(HMethod method)
    {
        var predecessors = new Dictionary<HBlock, List<HBlock>>();
        foreach (HBlock b in method.Blocks)
        {
            if (b.Statements.Count == 0) continue;
            IEnumerable<HBlock> next = b.Statements[^1] switch
            {
                HJump j => [j.Target],
                HBranch br => [br.WhenTrue, br.WhenFalse],
                HSwitch sw => [.. sw.Targets, sw.Default],
                _ => [],
            };
            foreach (HBlock to in next.Distinct())
            {
                if (!predecessors.TryGetValue(to, out List<HBlock>? list)) predecessors[to] = list = [];
                list.Add(b);
            }
        }
        return predecessors;
    }
}
