using Rewind.Analysis.Ir;
using Rewind.Analysis.Passes;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class Normalizer
{
    private static readonly bool NoStringComparisons = Environment.GetEnvironmentVariable("REWIND_NO_STRING_COMPARISONS") != null;
    private static readonly bool StringComparisonTrace = Environment.GetEnvironmentVariable("REWIND_STRING_COMPARISON_TRACE") != null;

    private const int StringLength = 0x10, StringChars = 0x14;

    /// <summary>
    /// Puts back "a == b" of two strings where the class library's comparison was pasted in: the references compared,
    /// each tested for null, the lengths compared, then the characters, twelve at a time and two at a time (Unity 2020
    /// with whole-program optimization does it wherever a program compares strings).
    ///
    /// The compiler moves and merges such code freely, so it is not matched by its shape but by what it does: from the
    /// block a comparison may start in, the code is run on pairs of strings - equal ones of many lengths, ones that
    /// differ in each place, of different lengths, null, the same object twice. It has to read nothing but the two
    /// strings and change nothing, and every pair must end up in one block when the strings are equal and in another
    /// when they are not. Then the whole of it is the call.
    /// </summary>
    private bool FoldStringComparisons()
    {
        if (NoStringComparisons || _fn.Blocks.Count < 5 || program.StringEquality is not { } methods) return false;
        // (Not in the comparison itself.)
        if (program.Model.MethodsByAddress.TryGetValue(_fn.Address, out List<MethodDef>? own) && own.Any(m => m.DeclaringType.FullName == "System.String")) return false;
        bool any = false;
        var tried = new HashSet<(Node, Node, Block)>();
        for (int round = 0; round < 256; round++)
        {
            if (!FoldOneComparison(methods, tried)) break;
            any = true;
            RemoveUnreachable();
            DeadCode.Run(_fn);
            for (int i = 0; i < _fn.Blocks.Count; i++) _fn.Blocks[i].Id = i;
        }
        return any;
    }

    private bool FoldOneComparison((ulong Operator, ulong Instance) methods, HashSet<(Node, Node, Block)> tried)
    {
        Cfg? cfg = null;
        foreach (Block b in _fn.Blocks)
        {
            // Where the characters of two strings are about to be read.
            List<Node>? strings = null;
            foreach (Node n in b.Nodes)
                if (!n.Dead && n is { Op: Op.Add, Type: VT.I64 } && n.In[1].IsConstValue(StringChars) && !n.In[0].IsConst && !(strings ??= []).Contains(n.In[0])) strings.Add(n.In[0]);
            if (strings == null || strings.Count is < 2 or > 4) continue;
            for (int i = 0; i < strings.Count; i++)
                for (int k = i + 1; k < strings.Count; k++)
                {
                    if (!tried.Add((strings[i], strings[k], b))) continue;
                    cfg ??= new Cfg(_fn);
                    if (cfg.IsReachable(b) && FoldComparison(cfg, b, strings[i], strings[k], methods)) return true;
                }
        }
        return false;
    }

    private sealed class Comparison
    {
        public required Block Start, Equal, Different;
        public HashSet<Block> Inside = [];
        /// <summary>Null-safe on both sides ("a == b"); otherwise the string whose method it is, which throws where it is null.</summary>
        public Node? Receiver;
        /// <summary>For each way into the two blocks that was taken, the values their merges were given.</summary>
        public List<(Block From, Block To, Dictionary<Node, ulong> Merged)> Arrivals = [];
    }

    private bool FoldComparison(Cfg cfg, Block seed, Node a, Node b, (ulong Operator, ulong Instance) methods)
    {
        Comparison? found = null;
        Block? start = seed;
        for (int up = 0; up < 7 && start != null; up++, start = cfg.ImmediateDominator(start))
        {
            if (start.Scope != seed.Scope) break;
            if (!At(cfg, a, start) || !At(cfg, b, start)) break;
            if (start.Terminator is { Op: Op.Branch } && Behaves(cfg, start, a, b, whole: false) is { } comparison &&
                (found == null || (ReferenceEquals(found.Equal, comparison.Equal) && ReferenceEquals(found.Different, comparison.Different)))) found = comparison;
            // (Nothing reads two strings from here at all.)
            else if (up == 0 && start.Terminator is not { Op: Op.Branch or Op.Jump }) break;
        }
        if (found == null || (found.Receiver != null && methods.Instance == 0)) return false;
        // (A few pairs found where it starts; all of them have to agree.)
        found = Behaves(cfg, found.Start, a, b, whole: true);
        if (found == null) return false;
        return Replace(cfg, found, a, b, methods);
    }

    private static bool At(Cfg cfg, Node n, Block block) => n.Block == null || ReferenceEquals(n.Block, block) || (cfg.IsReachable(n.Block) && cfg.Dominates(n.Block, block));

    // ---- running it -----------------------------------------------------------------------------------------------

    private static readonly int[] FewLengths = [3, 0, 12, 14], TestLengths = [3, 0, 12, 1, 2, 4, 5, 7, 8, 11, 13, 14, 15, 23, 24, 25, 26, 36, 37, 49];
    private const ulong FirstAt = 0x10000, SecondAt = 0x40000;

    private static byte[] StringObject(int length, int changedAt, byte rest)
    {
        var bytes = new byte[StringChars + 2 * length + 2 + 24];
        Array.Fill(bytes, rest, StringChars + 2 * length + 2, 24);
        BitConverter.GetBytes(length).CopyTo(bytes, StringLength);
        for (int i = 0; i < length; i++) BitConverter.GetBytes((char)('a' + (i * 7 + 3) % 23 + (i == changedAt ? 0x100 : 0))).CopyTo(bytes, StringChars + 2 * i);
        return bytes;
    }

    /// <summary>
    /// The comparison the code from a block's branch on is, when it is one of these two strings - tried on a few pairs,
    /// or on all of them.
    /// </summary>
    private Comparison? Behaves(Cfg cfg, Block start, Node a, Node b, bool whole)
    {
        // (One that reads what is no string's memory after the two are told apart went on into other code of the
        // method; one that does so before never comes to the block all the others come to, and nothing is found.)
        List<Walk> equal = [], different = [], longer = [];
        foreach (int n in whole ? TestLengths : FewLengths)
        {
            Walk same = Execute(start, a, b, StringObject(n, -1, 0x11), StringObject(n, -1, 0x22));
            if (same.Trace.Count == 0) return null;
            equal.Add(same);
            for (int at = 0; at < n; at++)
            {
                if (n > 15 && at is not (0 or 1 or 11 or 12 or 13 or 23 or 24 or 25 or 35 or 36) && at < n - 3) continue;
                if (!whole && at is not (0 or 2 or 12) && at != n - 1) continue;
                different.Add(Execute(start, a, b, StringObject(n, -1, 0x11), StringObject(n, at, 0x22)));
            }
            foreach (int more in whole ? (int[])[n + 1, n + 2, n + 12] : [n + 1])
            {
                longer.Add(Execute(start, a, b, StringObject(n, -1, 0x11), StringObject(more, -1, 0x22)));
                longer.Add(Execute(start, a, b, StringObject(more, -1, 0x11), StringObject(n, -1, 0x22)));
            }
            // (Most code that reads two strings is told apart by the first few pairs.)
            if (equal.Count == 1 && Outcomes(equal, different, longer) == null) return null;
        }
        if (Outcomes(equal, different, longer) is not var (yes, no)) return null;
        // The same object twice; and what it does with null, where it can be handed one.
        byte[] some = StringObject(5, -1, 0x11), another = StringObject(4, 1, 0x22);
        Walk itself = Execute(start, a, b, some, null, sameObject: true);
        itself.Equal = true;
        bool? Answer(Walk r) => r.Trace.Contains(yes) && !Before(r, no, yes) ? true : r.Trace.Contains(no) ? false : null;
        if (Answer(itself) != true) return null;
        bool aNull = !NeverNull(cfg, a, start), bNull = !NeverNull(cfg, b, start);
        Node? receiver = null;
        Walk? both = null, first = null, second = null;
        if (aNull) first = Execute(start, a, b, null, another);
        if (bNull) second = Execute(start, a, b, another, null);
        if (aNull && bNull) both = Execute(start, a, b, null, null);
        // (A null whose length is read faults, as calling the string's own method on null does.)
        bool Threw(Walk? r) => r is { Fault: true } && !r.Trace.Contains(yes) && !r.Trace.Contains(no);
        if ((first == null || Answer(first) == false) && (second == null || Answer(second) == false) && (both == null || Answer(both) == true)) receiver = null;
        else if (first != null && Threw(first) && (second == null || Answer(second) == false) && (both == null || Threw(both))) receiver = a;
        else if (second != null && Threw(second) && (first == null || Answer(first) == false) && (both == null || Threw(both))) receiver = b;
        else return null;
        if (both != null && receiver == null) both.Equal = true;

        var result = new Comparison { Start = start, Equal = yes, Different = no, Receiver = receiver };
        foreach (Walk r in equal.Concat(longer).Concat(different).Append(itself).Append(first).Append(second).Append(both).OfType<Walk>())
        {
            Block from = start;
            for (int i = 0; i < r.Trace.Count; i++)
            {
                Block to = r.Trace[i];
                if (ReferenceEquals(to, yes) || ReferenceEquals(to, no))
                {
                    // (Strings that differ may come to the block of the equal ones too, with another value: see Outcomes.)
                    if (ReferenceEquals(to, no) || r.Equal) result.Arrivals.Add((from, to, r.Merged[i]));
                    break;
                }
                result.Inside.Add(to);
                from = to;
            }
        }
        // Every way on from what was run was run as well, or leads to one of the two.
        foreach (Block inside in result.Inside)
            if (inside.Scope != start.Scope || inside.Succs.Any(s => !result.Inside.Contains(s) && !ReferenceEquals(s, yes) && !ReferenceEquals(s, no))) return null;
        foreach (Block next in start.Succs)
            if (!result.Inside.Contains(next) && !ReferenceEquals(next, yes) && !ReferenceEquals(next, no)) return null;
        return ReferenceEquals(yes, start) || ReferenceEquals(no, start) || result.Inside.Contains(start) ? null : result;

        static bool Before(Walk r, Block x, Block y) => r.Trace.IndexOf(x) is >= 0 and var i && i < r.Trace.IndexOf(y);
    }

    /// <summary>
    /// The block every pair of equal strings comes to, and the one the others come to. Where the answer becomes a value
    /// ("return a == b ? 5 : 0" without a branch), strings of one length that differ late come to the block of the
    /// equal ones as well, where another value is merged for them than for those: "no" and that are one outcome.
    /// </summary>
    private static (Block Yes, Block No)? Outcomes(List<Walk> equal, List<Walk> different, List<Walk> longer)
    {
        foreach (Walk w in equal) w.Equal = true;
        List<Walk> unequal = [.. longer, .. different];
        if (Meeting(unequal, equal) is { } no && Meeting(equal, unequal) is { } yes) return (yes, no);
        if (Meeting(longer, equal) is not { } apart) return null;
        List<Walk> late = different.Where(w => !w.Trace.Contains(apart)).ToList();
        foreach (Block b in equal[0].Trace)
        {
            if (!equal.All(w => w.Trace.Contains(b)) || !late.All(w => w.Trace.Contains(b)) || longer.Any(w => w.Trace.Contains(b))) continue;
            Dictionary<Node, ulong> At(Walk w) => w.Merged[w.Trace.IndexOf(b)];
            foreach (Node phi in b.Phis)
            {
                if (phi.Dead || !equal.All(w => At(w).ContainsKey(phi)) || !late.All(w => At(w).ContainsKey(phi))) continue;
                ulong mask = phi.Type is VT.I1 or VT.I8 || phi.In.All(i => LowByteOnly(i, 0)) ? 0xFFUL : ulong.MaxValue;
                ulong told = At(equal[0])[phi] & mask;
                if (equal.All(w => (At(w)[phi] & mask) == told) && late.All(w => (At(w)[phi] & mask) != told)) return (b, apart);
            }
        }
        return null;
    }

    /// <summary>The first block all of some runs come to and none of the others does.</summary>
    private static Block? Meeting(List<Walk> these, List<Walk> others)
    {
        foreach (Block b in these[0].Trace)
            if (these.All(r => r.Trace.Contains(b)) && !others.Any(r => r.Trace.Contains(b))) return b;
        return null;
    }

    /// <summary>A string literal, or a string found not to be null on the way to a block.</summary>
    private bool NeverNull(Cfg cfg, Node n, Block at)
    {
        if (n.Op == Op.SlotValue && program.Model.ResolveUsageSlot((ulong)n.Imm) is { Kind: UsageKind.StringLiteral }) return true;
        foreach (Block guard in _fn.Blocks)
        {
            if (guard.Terminator is not { Op: Op.Branch } term || guard.Succs.Count != 2 || term.In[0] is not { Op: Op.CmpEq or Op.CmpNe } test || !ReferenceEquals(test.In[0], n) || !test.In[1].IsConstValue(0)) continue;
            Block past = guard.Succs[test.Op == Op.CmpEq ? 1 : 0];
            if (past.Preds.Count == 1 && !ReferenceEquals(guard.Succs[0], guard.Succs[1]) && cfg.IsReachable(past) && cfg.Dominates(past, at)) return true;
        }
        return false;
    }

    private sealed class Walk
    {
        /// <summary>The blocks come to, one after the other, and what the merges of each were given on arriving.</summary>
        public List<Block> Trace = [];
        public List<Dictionary<Node, ulong>> Merged = [];
        public bool Fault, Equal;
    }

    private sealed class NotKnown : Exception;
    private sealed class BadAddress : Exception;

    /// <summary>Follows the code from a block's branch on, on two strings, until it does anything but compute and read them.</summary>
    private static Walk Execute(Block start, Node a, Node b, byte[]? first, byte[]? second, bool sameObject = false)
    {
        var run = new Walk();
        var values = new Dictionary<Node, ulong>
        {
            [a] = first == null ? 0 : FirstAt,
            [b] = sameObject ? (first == null ? 0 : FirstAt) : second == null ? 0 : SecondAt,
        };
        ulong Read(ulong address, int size)
        {
            (byte[]? bytes, ulong at) = address >= SecondAt ? (second, address - SecondAt) : (first, address - FirstAt);
            if (address < FirstAt || bytes == null || at < StringLength || at + (ulong)size > (ulong)bytes.Length) throw new BadAddress();
            ulong value = 0;
            for (int i = 0; i < size; i++) value |= (ulong)bytes[at + (ulong)i] << (8 * i);
            return value;
        }
        // A value from outside of what is run: anything (the same each time). One made in the block it starts in is worked out where it is pure.
        ulong Value(Node n)
        {
            if (values.TryGetValue(n, out ulong known)) return known;
            ulong value = n.IsConst ? n.UImm
                : ReferenceEquals(n.Block, start) && n.Op != Op.Phi && Pure(n) ? Compute(n)
                : (0x9E3779B97F4A7C15UL * (ulong)(n.Id + 77)) & n.Type.Mask();
            return values[n] = value;
        }
        static bool Pure(Node n) => n.Op is Op.Add or Op.Sub or Op.Mul or Op.And or Op.Or or Op.Xor or Op.Not or Op.Neg or Op.Shl or Op.ShrU or Op.ShrS or Op.CmpEq or Op.CmpNe or
            Op.CmpLtS or Op.CmpLeS or Op.CmpLtU or Op.CmpLeU or Op.ZExt or Op.SExt or Op.Trunc or Op.Concat or Op.Select or Op.Load;
        ulong Compute(Node n)
        {
            ulong x = n.In.Length > 0 ? Value(n.In[0]) : 0, y = n.In.Length > 1 ? Value(n.In[1]) : 0;
            long sx = Signed(x, n.In.Length > 0 ? n.In[0].Type : VT.I64), sy = Signed(y, n.In.Length > 1 ? n.In[1].Type : VT.I64);
            int count = (int)(y & (n.Type == VT.I64 ? 63UL : 31UL));
            ulong r = n.Op switch
            {
                Op.Add => x + y,
                Op.Sub => x - y,
                Op.Mul => x * y,
                Op.And => x & y,
                Op.Or => x | y,
                Op.Xor => x ^ y,
                Op.Not => ~x,
                Op.Neg => 0 - x,
                Op.Shl => x << count,
                Op.ShrU => x >> count,
                Op.ShrS => (ulong)(sx >> count),
                Op.CmpEq => x == y ? 1UL : 0,
                Op.CmpNe => x != y ? 1UL : 0,
                Op.CmpLtS => sx < sy ? 1UL : 0,
                Op.CmpLeS => sx <= sy ? 1UL : 0,
                Op.CmpLtU => x < y ? 1UL : 0,
                Op.CmpLeU => x <= y ? 1UL : 0,
                Op.ZExt or Op.Trunc => x,
                Op.SExt => (ulong)sx,
                Op.Concat => x << 32 | y,
                Op.Select => x != 0 ? y : Value(n.In[2]),
                Op.Load => n.Type.IsInt() ? Read(x, n.Type.Bytes()) : throw new NotKnown(),
                _ => throw new NotKnown(),
            };
            return r & n.Type.Mask();
        }
        static long Signed(ulong v, VT type)
        {
            int bits = type.Bits();
            return bits is 0 or >= 64 ? (long)v : (long)(v << (64 - bits)) >> (64 - bits);
        }

        Block at = start;
        try
        {
            for (int steps = 0; steps < 400; steps++)
            {
                Block next;
                if (at.Terminator is { Op: Op.Branch } branch && at.Succs.Count == 2) next = at.Succs[Value(branch.In[0]) != 0 ? 0 : 1];
                else if (at.Terminator is { Op: Op.Jump } && at.Succs.Count == 1) next = at.Succs[0];
                else return run;
                int way = next.Preds.IndexOf(at);
                var merged = new Dictionary<Node, ulong>();
                foreach (Node phi in next.Phis)
                    if (!phi.Dead && way >= 0 && way < phi.In.Length) merged[phi] = Value(phi.In[way]);
                run.Trace.Add(next);
                run.Merged.Add(merged);
                if (ReferenceEquals(next, start)) return run;
                foreach (var (phi, value) in merged) values[phi] = value;
                foreach (Node n in next.Nodes)
                {
                    if (n.Dead || n.IsTerminator || n.IsConst) continue;
                    if (!Pure(n)) return run;
                    // (Whatever else the program reads is not this: here it stops.)
                    if (n.Op == Op.Load && !n.Type.IsInt()) return run;
                    values[n] = Compute(n);
                }
                at = next;
            }
        }
        catch (BadAddress)
        {
            run.Fault = true;
        }
        catch (NotKnown)
        {
        }
        return run;
    }

    // ---- putting the call there -------------------------------------------------------------------------------------

    private bool Replace(Cfg cfg, Comparison c, Node a, Node b, (ulong Operator, ulong Instance) methods)
    {
        Block start = c.Start, yes = c.Equal, no = c.Different;
        // What cannot be reached any more once the block goes straight to the two outcomes.
        var kept = new HashSet<Block>();
        var work = new Stack<Block>();
        work.Push(_fn.Entry);
        while (work.Count > 0)
        {
            Block next = work.Pop();
            if (!kept.Add(next)) continue;
            foreach (Block after in ReferenceEquals(next, start) ? [yes, no] : next.Succs) work.Push(after);
        }
        // Values made in there and used after it: the length of one of the strings, the address of its characters - made
        // again where they are used. Any other: what a register was left with (nothing, where it is only merged on);
        // read by itself, it is of use and this is more than a comparison.
        var again = new List<(Node User, int Input, Block Where)>();
        bool Remakes(Node n, int depth) => n.Block == null || kept.Contains(n.Block) || (depth < 6 && (n.Op is Op.Add or Op.Sub or Op.ZExt or Op.SExt or Op.Trunc or Op.And or Op.Shl or Op.Mul ||
            n.Op == Op.Load && n.Type == VT.I32 && n.In[0] is { Op: Op.Add } from && from.In[1].IsConstValue(StringLength) && (ReferenceEquals(from.In[0], a) || ReferenceEquals(from.In[0], b))) &&
            n.In.All(i => Remakes(i, depth + 1)));
        foreach (Block block in kept)
        {
            foreach (Node n in block.Nodes)
                for (int i = 0; !n.Dead && i < n.In.Length; i++)
                    if (n.In[i] is { Block: { } home } && !kept.Contains(home))
                    {
                        if (!Remakes(n.In[i], 0)) return false;
                        again.Add((n, i, block));
                    }
            foreach (Node phi in block.Phis)
                for (int i = 0; !phi.Dead && i < phi.In.Length && i < block.Preds.Count; i++)
                    if (kept.Contains(block.Preds[i]) && !ReferenceEquals(block.Preds[i], start) && phi.In[i] is { Block: { } home } && !kept.Contains(home))
                        again.Add((phi, i, block.Preds[i]));
        }
        foreach (var (user, input, where) in again)
        {
            Node value = user.In[input];
            if (!Remakes(value, 0))
            {
                user.In[input] = _fn.NewNode(Op.Undef, value.Type, null);
                continue;
            }
            int position = user.Op == Op.Phi ? (where.Terminator != null ? where.Nodes.Count - 1 : where.Nodes.Count) : where.Nodes.IndexOf(user);
            user.In[input] = Make(value);

            Node Make(Node n)
            {
                if (n.Block == null || kept.Contains(n.Block)) return n;
                Node copy = _fn.NewNode(n.Op, n.Type, where, n.In.Select(Make).ToArray());
                copy.Imm = n.Imm;
                copy.Addr = n.Addr;
                where.Nodes.Insert(position++, copy);
                return copy;
            }
        }

        // What the merges of the two outcomes are given on the new way in.
        Node[] Given(Block to)
        {
            var given = new Node[to.Phis.Count];
            for (int i = 0; i < to.Phis.Count; i++)
            {
                Node phi = to.Phis[i];
                Node? one = null;
                bool single = true, constant = true, low = true;
                ulong? value = null;
                foreach (var (from, arrived, merged) in c.Arrivals)
                {
                    if (!ReferenceEquals(arrived, to) || phi.Dead) continue;
                    int way = to.Preds.IndexOf(from);
                    if (way < 0 || way >= phi.In.Length) { single = constant = low = false; break; }
                    Node input = phi.In[way];
                    if (one == null) one = input;
                    else if (!ReferenceEquals(one, input)) single = false;
                    if (!merged.TryGetValue(phi, out ulong seen)) { constant = low = false; continue; }
                    if (value == null) value = seen;
                    if (seen != value) constant = false;
                    if ((seen & 0xFF) != (value & 0xFF) || !LowByteOnly(input, 0)) low = false;
                }
                if (single && one != null && (one.Block == null || (kept.Contains(one.Block) && At(cfg, one, start)))) given[i] = one;
                else if (value is { } known && (constant || low) && phi.Type.IsInt() && !Outside(phi, to))
                {
                    given[i] = _fn.NewNode(Op.Const, phi.Type, null);
                    given[i].Imm = (long)(constant ? known : known & 0xFF);
                }
                else given[i] = _fn.NewNode(Op.Undef, phi.Type, null);
            }
            return given;
        }
        // (A value from outside is a made-up number while the code is run: one of those is no constant.)
        bool Outside(Node phi, Block to) => c.Arrivals.Any(x => ReferenceEquals(x.To, to) && to.Preds.IndexOf(x.From) is >= 0 and var way && way < phi.In.Length &&
            phi.In[way] is { IsConst: false } input && (input.Block == null || kept.Contains(input.Block) && !ReferenceEquals(input.Block, start)));
        Node[] toYes = Given(yes), toNo = Given(no);

        Node term = start.Terminator!;
        foreach (Block next in start.Succs.Distinct().ToList())
            while (next.Preds.Contains(start)) RemoveEdge(start, next);
        start.Nodes.Remove(term);
        ulong address = methods.Operator;
        (Node x, Node y) = (a, b);
        if (c.Receiver != null)
        {
            address = methods.Instance;
            if (ReferenceEquals(c.Receiver, b)) (x, y) = (b, a);
        }
        Node New(Op op, VT type, params Node[] inputs)
        {
            Node n = _fn.NewNode(op, type, start, inputs);
            n.Addr = term.Addr;
            start.Nodes.Add(n);
            return n;
        }
        Node Constant(VT type, long value)
        {
            Node n = _fn.NewNode(Op.Const, type, null);
            n.Imm = value;
            return n;
        }
        Node call = New(Op.Call, VT.None, x, y, Constant(VT.I64, 0));
        call.Aux = new CallInfo { Target = address, Slots = [new ArgSlot(ArgSlotKind.IntReg, 0), new ArgSlot(ArgSlotKind.IntReg, 1), new ArgSlot(ArgSlotKind.IntReg, 2)] };
        Node answer = New(Op.Proj, VT.I64, call);
        answer.Imm = CallResult.IntReturn;
        Node test = New(Op.CmpNe, VT.I1, New(Op.Trunc, VT.I8, answer), Constant(VT.I8, 0));
        New(Op.Branch, VT.None, test);
        start.Succs.Clear();
        foreach (var (to, given) in new[] { (yes, toYes), (no, toNo) })
        {
            start.Succs.Add(to);
            to.Preds.Add(start);
            for (int i = 0; i < to.Phis.Count; i++) to.Phis[i].In = [.. to.Phis[i].In, given[i]];
        }
        _result.HelpersRemoved++;
        if (StringComparisonTrace) Console.Error.WriteLine($"[string-comparison] 0x{_fn.Address:X}: {start} -> {yes} / {no}{(c.Receiver != null ? " (a string's own Equals)" : "")}");
        return true;
    }

    /// <summary>A number of which only the low byte was set: a truth value put into a register that still holds something else above it.</summary>
    private static bool LowByteOnly(Node n, int depth)
    {
        if (depth > 4) return false;
        if (n.Op == Op.Phi) return n.In.All(i => ReferenceEquals(i, n) || LowByteOnly(i, depth + 1));
        if (n.IsConst) return (n.UImm & ~0xFFUL) == 0;
        return n.Op == Op.Or && n.In[0] is { Op: Op.And } rest && rest.In[1].IsConst && (rest.In[1].UImm & 0xFF) == 0 && n.In[1].Op is Op.ZExt or Op.Const ||
               n.Op == Op.And && n.In[1].IsConst && (n.In[1].UImm & 0xFF) == 0;
    }
}
