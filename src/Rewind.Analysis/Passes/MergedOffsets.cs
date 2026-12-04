using Rewind.Analysis.Ir;

namespace Rewind.Analysis.Passes;

/// <summary>
/// A field chosen by the way taken: "audio.clip = playing ? this.loopClip : this.idleClip", compiled as one read
/// of object + offset with the offset set on each way ("m = 184" on one, "m = 176" on the other). Read through the
/// merged offset, the object looks indexed by a number. The read is made on each way instead, of the field that
/// way names, and the values meet where the ways do: a field read on each way.
///
/// Only where nothing between the start of the block and the read can change memory (no store, no call), so the
/// value read on each way is the one the read would see; and the rest of the address is there on every way (made
/// before the block, or pure arithmetic in it that is made again). The read runs on every way into the block as
/// it did after it, just earlier, past nothing that writes.
/// </summary>
public static class MergedOffsets
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_MERGED_OFFSETS") != null;

    public static bool Run(Function fn)
    {
        if (Disabled) return false;
        Dictionary<Node, List<Node>>? users = null;
        bool changed = false, added = false;
        foreach (Block m in fn.Blocks.ToList())
        {
            if (m.Phis.Count == 0 || m.Preds.Count < 2) continue;
            var stores = new List<Node>();
            foreach (Node load in m.Nodes.ToList())
            {
                if (load.Dead) continue;
                if (load.Op == Op.Call || load.IsTerminator) break; // memory may change anywhere from here on
                if (load.Op == Op.Store)
                {
                    stores.Add(load);
                    continue;
                }
                if (load.Op != Op.Load || OffsetPhi(m, load.In[0]) is not { } phi) continue;
                // (Not stack memory: that is MergedAddresses' - and the method may write it through computed addresses.)
                if (PerWay(m, load.In[0], phi) is not var (holder, _) || Stack(fn, holder)) continue;
                // A store before it in the block must write the same object apart from every field the read may be of.
                if (stores.Count != 0 && (PerWay(m, load.In[0], phi) is not var (sameHolder, offsets) ||
                                          stores.Any(st => !Apart(st, sameHolder, offsets, load.Type.Bytes())))) continue;
                users ??= Users(fn);
                if (Spread(fn, m, load, phi, users, ref added)) changed = true;
            }
        }
        if (added)
            for (int i = 0; i < fn.Blocks.Count; i++)
                fn.Blocks[i].Id = i;
        return changed;
    }

    /// <summary>
    /// The phi of the block whose inputs are all constants that the address adds in, where it is the address's only
    /// value of the block besides pure arithmetic over it.
    /// </summary>
    private static Node? OffsetPhi(Block m, Node address)
    {
        Node? found = null;
        bool viaPhi = false;
        var work = new Stack<Node>();
        work.Push(address);
        int budget = 24;
        while (work.Count > 0)
        {
            if (budget-- <= 0) return null;
            Node n = work.Pop();
            if (n.IsConst || !ReferenceEquals(n.Block, m)) continue;
            if (n.Op == Op.Phi)
            {
                if (!m.Phis.Contains(n) || (found != null && !ReferenceEquals(found, n))) return null;
                if (n.In.Length != m.Preds.Count || n.In.Any(i => !i.IsConst)) return null;
                found = n;
                continue;
            }
            switch (n.Op)
            {
                case Op.Add:
                    work.Push(n.In[0]);
                    work.Push(n.In[1]);
                    viaPhi = true;
                    break;
                case Op.ZExt or Op.SExt:
                    work.Push(n.In[0]);
                    break;
                case Op.Shl or Op.Mul when n.In[1].IsConst:
                    work.Push(n.In[0]);
                    break;
                default:
                    return null;
            }
        }
        // (The offset added to something, not the address itself.)
        if (found == null || !viaPhi || address.Type != VT.I64) return null;
        // The constants must differ: one field on every way is no choice.
        return found.In.Select(i => i.Imm).Distinct().Count() > 1 ? found : null;
    }

    /// <summary>
    /// The address on each way as one value of before the block plus a constant: (that value, the constants).
    /// </summary>
    private static (Node Holder, long[] Offsets)? PerWay(Block m, Node address, Node phi)
    {
        var offsets = new long[phi.In.Length];
        Node? holder = null;
        for (int i = 0; i < phi.In.Length; i++)
        {
            long sum = 0;
            var work = new Stack<Node>();
            work.Push(address);
            while (work.Count > 0)
            {
                Node n = work.Pop();
                if (n.IsConst) sum += IrBuilder.SImm(n);
                else if (n.Op == Op.Add && ReferenceEquals(n.Block, m))
                {
                    work.Push(n.In[0]);
                    work.Push(n.In[1]);
                }
                else if (ReferenceEquals(n.Block, m))
                {
                    if (Value(n, phi, phi.In[i]) is not long v) return null;
                    sum += v;
                }
                else if (holder == null || ReferenceEquals(holder, n)) holder = n;
                else return null;
            }
            offsets[i] = sum;
        }
        return holder == null ? null : (holder, offsets);
    }

    /// <summary>What a value of the block over the phi is, with the phi given one of its constants.</summary>
    private static long? Value(Node n, Node phi, Node given)
    {
        if (ReferenceEquals(n, phi)) return IrBuilder.SImm(given);
        if (n.IsConst) return IrBuilder.SImm(n);
        if (n.In.Length is 0 or > 2) return null;
        var inputs = new Node[n.In.Length];
        for (int k = 0; k < inputs.Length; k++)
        {
            if (Value(n.In[k], phi, given) is not long v) return null;
            Node c = new() { Op = Op.Const, Type = n.In[k].Type };
            c.Imm = n.In[k].Type.Bits() >= 64 ? v : (long)((ulong)v & n.In[k].Type.Mask());
            inputs[k] = c;
        }
        return Fold(n, inputs) is long folded ? (n.Type.Bits() >= 64 ? folded : IrBuilder.SImm(new Node { Op = Op.Const, Type = n.Type, Imm = folded })) : null;
    }

    /// <summary>A store to holder + constant whose bytes meet none of the reads' (offsets, size bytes).</summary>
    private static bool Apart(Node store, Node holder, long[] offsets, int size)
    {
        long at = 0;
        Node n = store.In[0];
        for (int guard = 0; guard < 8 && n.Op == Op.Add && n.In[1].IsConst; guard++)
        {
            at += IrBuilder.SImm(n.In[1]);
            n = n.In[0];
        }
        if (!ReferenceEquals(n, holder)) return false;
        int bytes = store.In[1].Type.Bytes();
        return offsets.All(o => at + bytes <= o || o + size <= at);
    }

    private static bool Spread(Function fn, Block m, Node load, Node phi, Dictionary<Node, List<Node>> users, ref bool added)
    {
        // Each way in goes nowhere else - or it is a branch, and the edge gets a block of its own.
        var split = new bool[m.Preds.Count];
        for (int i = 0; i < m.Preds.Count; i++)
        {
            Block p = m.Preds[i];
            if (ReferenceEquals(p, m) || p.Scope != m.Scope || m.Preds.Count(q => ReferenceEquals(q, p)) != 1) return false;
            if (p.Succs.Count == 1 && p.Terminator is null or { Op: Op.Jump }) continue;
            if (p.Terminator is not { Op: Op.Branch } branch || Function.IsTryEntry(branch.In[0]) || p.Succs.Count(s => ReferenceEquals(s, m)) != 1)
                return false;
            split[i] = true;
        }
        for (int i = 0; i < m.Preds.Count; i++)
        {
            if (!split[i]) continue;
            Block p = m.Preds[i];
            var edge = new Block { Id = fn.Blocks.Count, Start = m.Start, End = m.Start, Scope = m.Scope };
            Node jump = fn.NewNode(Op.Jump, VT.None, edge);
            jump.Addr = p.Terminator!.Addr;
            edge.Nodes.Add(jump);
            edge.Preds.Add(p);
            edge.Succs.Add(m);
            p.Succs[p.Succs.IndexOf(m)] = edge;
            m.Preds[i] = edge;
            fn.Blocks.Add(edge);
            added = true;
        }

        var values = new Node[m.Preds.Count];
        for (int i = 0; i < m.Preds.Count; i++)
        {
            Block p = m.Preds[i];
            var made = new Dictionary<Node, Node>();
            Node address = Remake(fn, m, p, load.In[0], phi, phi.In[i], made);
            Node read = fn.NewNode(Op.Load, load.Type, p, address);
            read.Addr = load.Addr;
            read.Aux = load.Aux;
            values[i] = AtEnd(p, read);
        }
        Node merged = fn.NewNode(Op.Phi, load.Type, m, values);
        merged.Addr = load.Addr;
        m.Phis.Add(merged);
        Replace(users, load, merged);
        load.Dead = true;
        return true;
    }

    /// <summary>The address as it is on way <paramref name="p"/>: the offset that way gives, the arithmetic over it made again there.</summary>
    private static Node Remake(Function fn, Block m, Block p, Node n, Node phi, Node offset, Dictionary<Node, Node> made)
    {
        if (ReferenceEquals(n, phi)) return offset;
        if (n.IsConst || !ReferenceEquals(n.Block, m)) return n;
        if (made.TryGetValue(n, out Node? done)) return done;
        var inputs = new Node[n.In.Length];
        for (int k = 0; k < inputs.Length; k++) inputs[k] = Remake(fn, m, p, n.In[k], phi, offset, made);
        // (Over constants only: the constant, so that what is added is seen as an offset, not an index.)
        if (inputs.All(i => i.IsConst) && Fold(n, inputs) is long value)
        {
            Node folded = fn.NewNode(Op.Const, n.Type, null);
            folded.Imm = value;
            made[n] = folded;
            return folded;
        }
        Node copy = fn.NewNode(n.Op, n.Type, p, inputs);
        copy.Imm = n.Imm;
        copy.Aux = n.Aux;
        copy.Addr = n.Addr;
        made[n] = AtEnd(p, copy);
        return copy;
    }

    /// <summary>Whether a value is the stack pointer the function started with, or that plus a constant.</summary>
    private static bool Stack(Function fn, Node n)
    {
        if (!fn.Params.TryGetValue(fn.Regs.StackPointer, out Node? sp0)) return true;
        for (int guard = 0; guard < 8 && n.Op == Op.Add && n.In[1].IsConst; guard++) n = n.In[0];
        return ReferenceEquals(n, sp0);
    }

    private static long? Fold(Node n, Node[] inputs)
    {
        static long Signed(Node c) => IrBuilder.SImm(c);
        long result;
        switch (n.Op)
        {
            case Op.ZExt: result = (long)inputs[0].UImm; break;
            case Op.SExt: result = Signed(inputs[0]); break;
            case Op.Add: result = Signed(inputs[0]) + Signed(inputs[1]); break;
            case Op.Mul: result = Signed(inputs[0]) * Signed(inputs[1]); break;
            case Op.Shl when inputs[1].UImm < 64: result = Signed(inputs[0]) << (int)inputs[1].UImm; break;
            default: return null;
        }
        // (As a constant of the node's type holds it: narrower ones masked to their width.)
        return n.Type.Bits() >= 64 ? result : (long)((ulong)result & n.Type.Mask());
    }

    private static Node AtEnd(Block block, Node n)
    {
        n.Block = block;
        int at = block.Nodes.Count;
        if (at != 0 && block.Nodes[^1].IsTerminator) at--;
        block.Nodes.Insert(at, n);
        return n;
    }

    private static Dictionary<Node, List<Node>> Users(Function fn)
    {
        var users = new Dictionary<Node, List<Node>>();
        foreach (Block b in fn.Blocks)
            foreach (Node n in b.Phis.Concat(b.Nodes))
                if (!n.Dead)
                    foreach (Node input in n.In)
                    {
                        if (!users.TryGetValue(input, out List<Node>? list)) users[input] = list = [];
                        list.Add(n);
                    }
        return users;
    }

    private static void Replace(Dictionary<Node, List<Node>> users, Node old, Node with)
    {
        if (!users.TryGetValue(old, out List<Node>? list)) return;
        foreach (Node u in list)
        {
            for (int k = 0; k < u.In.Length; k++)
                if (ReferenceEquals(u.In[k], old)) u.In[k] = with;
            if (!users.TryGetValue(with, out List<Node>? into)) users[with] = into = [];
            into.Add(u);
        }
        list.Clear();
    }
}
