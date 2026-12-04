using Rewind.Analysis.Ir;
using Rewind.Analysis.Runtime;

namespace Rewind.Analysis.Passes;

/// <summary>
/// Accesses through a choice of stack addresses.
///
/// Where each way into a block leaves a struct in a slot of its own (built in place on one way, copied aside
/// around a call on the other), the compiler merges the addresses and reads the struct through the merge: field
/// by field, as the source of a copy, or as the copy a by-value struct argument is handed by. A choice between
/// two addresses made without branching (csel, cmov) is read or written through the same way. Left as it is,
/// the address is a value of the program, and every slot it may be is a local whose address is taken: neither
/// becomes a variable, and the access is a gap.
///
/// What is read through a merge before anything is written is the same as what each way in left in its slot:
/// the reads move to the end of each way in, each through its own address, and their values merge instead (the
/// copy is made on each way). A struct handed by address to a call is copied on each way into one new slot, which
/// the call is handed. A read through a choice of two addresses is the choice of the two reads; a write through
/// one writes each slot with the value or with what it held.
/// </summary>
public static class MergedAddresses
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_MERGED_ADDRESSES") != null;
    private static readonly bool NoChosenAddresses = Environment.GetEnvironmentVariable("REWIND_NO_CHOSEN_ADDRESSES") != null;
    private static readonly bool NoOtherAddresses = Environment.GetEnvironmentVariable("REWIND_NO_OTHER_ADDRESSES") != null;
    private static readonly bool NoSplitEdges = Environment.GetEnvironmentVariable("REWIND_NO_SPLIT_EDGES") != null;
    private static readonly bool NoSelfChoices = Environment.GetEnvironmentVariable("REWIND_NO_SELF_CHOICES") != null;
    private static readonly bool NoApartStores = Environment.GetEnvironmentVariable("REWIND_NO_APART_STORES") != null;

    /// <param name="byValueExtent">
    /// For an address handed as input <c>index</c> of a call: the size of the struct the call takes by value
    /// through it (a copy that is the callee's own), or -1 when the call may do anything else with it.
    /// </param>
    /// <param name="self">The method's object ("this"), where it has one: a field of it can always be read.</param>
    public static bool Run(Function fn, RuntimeHelpers helpers, Func<Node, int, int>? byValueExtent = null, Node? self = null)
    {
        if (Disabled || !fn.Params.TryGetValue(fn.Regs.StackPointer, out Node? sp0)) return false;

        int? Stack(Node n)
        {
            long k = 0;
            for (int depth = 0; depth < 8; depth++)
            {
                if (ReferenceEquals(n, sp0)) return k is > -0x4000000 and < 0x4000000 ? (int)k : null;
                if (n.Op == Op.Add && n.In.Length == 2 && n.In[1].IsConst) k += IrBuilder.SImm(n.In[1]);
                else if (n.Op == Op.Sub && n.In.Length == 2 && n.In[1].IsConst) k -= IrBuilder.SImm(n.In[1]);
                else return null;
                n = n.In[0];
            }
            return null;
        }

        bool any = false;
        foreach (Block b in fn.Blocks)
            foreach (Node phi in b.Phis)
                if (!phi.Dead && phi.Type == VT.I64 && phi.In.Length >= 2 && phi.In.Any(i => Stack(i) is not null))
                {
                    any = true;
                    break;
                }
        bool anyChoice = false;
        if (!NoChosenAddresses)
            foreach (Block b in fn.Blocks)
                foreach (Node n in b.Nodes)
                    if (!n.Dead && n.Op == Op.Select && n.Type == VT.I64 && (Stack(n.In[1]) is not null || Stack(n.In[2]) is not null))
                    {
                        anyChoice = true;
                        break;
                    }
        if (!any && !anyChoice) return false;

        var b0 = new IrBuilder(fn);
        Dictionary<Node, List<Node>> users = Users(fn);
        int lowest = 0;
        foreach (Block b in fn.Blocks)
            foreach (Node n in b.Nodes)
                if (!n.Dead && Stack(n) is int at)
                    lowest = Math.Min(lowest, at);

        Node Address(int offset) => fn.NewNode(Op.Add, VT.I64, null, sp0, b0.Const(VT.I64, offset));
        Node Place(Node n, Block block, Node before)
        {
            // (Address nodes are placed in the block that uses them, just ahead of the use.)
            n.Block = block;
            n.Addr = before.Addr;
            block.Nodes.Insert(block.Nodes.IndexOf(before), n);
            return n;
        }
        Node AtEnd(Block block, Node n)
        {
            n.Block = block;
            int at = block.Nodes.Count;
            if (at != 0 && block.Nodes[^1].IsTerminator) at--;
            block.Nodes.Insert(at, n);
            return n;
        }

        bool changed = false, added = false;
        if (any)
            foreach (Block m in fn.Blocks.ToList())
                foreach (Node phi in m.Phis.ToList())
                    if (MergeOf(m, phi))
                        changed = true;
        if (anyChoice)
            foreach (Block b in fn.Blocks)
                foreach (Node choice in b.Nodes.ToList())
                    if (!choice.Dead && choice.Op == Op.Select && choice.Type == VT.I64 && ChoiceOf(b, choice))
                        changed = true;
        if (added)
            for (int i = 0; i < fn.Blocks.Count; i++)
                fn.Blocks[i].Id = i;
        return changed;

        bool MergeOf(Block m, Node phi)
        {
            if (phi.Dead || phi.Type != VT.I64 || phi.In.Length != m.Preds.Count || phi.In.Length < 2) return false;
            // (A stack address on one way at least; on the others any address - a static field's, say: what is
            // read through it is read on that way alone, as it was.)
            var offsets = new int?[phi.In.Length];
            for (int i = 0; i < phi.In.Length; i++) offsets[i] = Stack(phi.In[i]);
            if (offsets.All(o => o == null) || (offsets.All(o => o != null) && offsets.All(o => o == offsets[0])) ||
                (!NoOtherAddresses ? false : offsets.Any(o => o == null)) || phi.In.Any(i => ReferenceEquals(i, phi)))
                return false;
            // (An address read back from the stack - the local's own address, parked there across a try statement -
            // is told apart from others where the paths meet: the merge is that one address.)
            // (Nor is a way on which the register holds nothing, or a merge of its own - of the same address, often,
            // across a loop or a try statement: the merge is the address of the others.)
            for (int i = 0; i < phi.In.Length; i++)
                if (offsets[i] == null && (phi.In[i].Op is Op.Undef or Op.Phi || (phi.In[i].Op == Op.Load && Stack(phi.In[i].In[0]) is not null)))
                    return false;
            // Each way in goes nowhere else, its end being where the block begins - or it is a branch, and the edge
            // gets a block of its own.
            var split = new bool[m.Preds.Count];
            for (int i = 0; i < m.Preds.Count; i++)
            {
                Block p = m.Preds[i];
                if (ReferenceEquals(p, m) || p.Scope != m.Scope) return false;
                if (p.Succs.Count == 1 && p.Terminator is null or { Op: Op.Jump }) continue;
                if (NoSplitEdges || p.Terminator is not { Op: Op.Branch } branch || Function.IsTryEntry(branch.In[0]) ||
                    p.Succs.Count(s => ReferenceEquals(s, m)) != 1 || m.Preds.Count(q => ReferenceEquals(q, p)) != 1)
                    return false;
                split[i] = true;
            }

            var loads = new List<(Node Load, long Offset)>();
            var copies = new List<(Node Call, int Input, int Bytes)>();
            var byValue = new List<(Node Call, int Input, int Bytes)>();
            foreach (Node u in Live(users, phi))
            {
                if (!ReferenceEquals(u.Block, m) || u.Op == Op.Phi) return false;
                if (u.Op == Op.Load && ReferenceEquals(u.In[0], phi)) loads.Add((u, 0));
                else if (u.Op == Op.Add && ReferenceEquals(u.In[0], phi) && u.In[1].IsConst && IrBuilder.SImm(u.In[1]) is >= 0 and < 0x10000)
                {
                    foreach (Node v in Live(users, u))
                        if (v.Op == Op.Load && ReferenceEquals(v.In[0], u) && ReferenceEquals(v.Block, m)) loads.Add((v, IrBuilder.SImm(u.In[1])));
                        else return false;
                }
                else if (u.Op == Op.Call)
                {
                    for (int k = 0; k < u.In.Length; k++)
                    {
                        if (!ReferenceEquals(u.In[k], phi)) continue;
                        if (BlockCopies.Of(u, helpers) is { IsCopy: true, Bytes: > 0 } op && k == op.OperandInput && !ReferenceEquals(op.Destination, phi))
                            copies.Add((u, k, op.Bytes));
                        else if (byValueExtent?.Invoke(u, k) is int size and > 0 and <= 0x400) byValue.Add((u, k, size));
                        else return false;
                    }
                }
                else return false;
            }
            if (loads.Count + copies.Count + byValue.Count == 0) return false;
            if (Environment.GetEnvironmentVariable("REWIND_MERGED_TRACE") != null) Console.Error.WriteLine($"  [merged] {phi} in {m}: " + string.Join(", ", phi.In.Select((x, i) => $"{x}:{x.Op}" + (offsets[i] is int o ? $"@{o}" : ""))) + $" loads {loads.Count} copies {copies.Count} byvalue {byValue.Count}");
            // The address on way i, offset bytes on, made at its end.
            Node At(Block p, int i, long offset)
            {
                if (offsets[i] is int at) return AtEnd(p, Address(at + (int)offset));
                if (offset == 0) return phi.In[i];
                return AtEnd(p, fn.NewNode(Op.Add, VT.I64, null, phi.In[i], b0.Const(VT.I64, offset)));
            }

            // Nothing is written before the reads: what they see is what each way in left. (A store to stack memory
            // apart from every slot read - the next stack argument of the call, say - changes nothing they see.)
            var reads = new HashSet<Node>(loads.Select(l => l.Load).Concat(copies.Select(c => c.Call)).Concat(byValue.Select(c => c.Call)));
            long readFrom = Math.Min(loads.Count == 0 ? 0 : loads.Min(l => l.Offset), 0);
            long readTo = new[] { loads.Count == 0 ? 0 : loads.Max(l => l.Offset + l.Load.Type.Bytes()), copies.Count == 0 ? 0 : copies.Max(c => (long)c.Bytes),
                byValue.Count == 0 ? 0 : byValue.Max(c => (long)c.Bytes) }.Max();
            bool Apart(Node store)
            {
                if (NoApartStores || offsets.Any(o => o == null) || Stack(store.In[0]) is not int at) return false;
                int bytes = store.In[1].Type.Bytes();
                return offsets.All(o => at + bytes <= o!.Value + readFrom || at >= o!.Value + readTo);
            }
            int seen = 0;
            foreach (Node n in m.Nodes)
            {
                if (n.Dead) continue;
                if (reads.Contains(n)) seen++;
                if (seen == reads.Count) break;
                if (n.Op == Op.Store && Apart(n)) continue;
                if (n.Op is Op.Store or Op.Call || n.IsTerminator) return false;
            }
            if (seen != reads.Count) return false;
            // A copy is made on each way: the other inputs of the call must be there too.
            foreach (var (call, input, _) in copies)
            {
                BlockOp op = BlockCopies.Of(call, helpers)!.Value;
                for (int k = 0; k < call.In.Length; k++)
                    if (k != input && k != op.DestinationInput && !call.In[k].IsConst && ReferenceEquals(call.In[k].Block, m))
                        return false;
                // (The destination: a stack address, made again on each way, or a value from before the block.)
                if (ReferenceEquals(op.Destination.Block, m) && (m.Phis.Contains(op.Destination) || Stack(op.Destination) is null)) return false;
                foreach (Node r in Live(users, call))
                    if (r.Op != Op.Proj || Live(users, r).Any()) return false;
            }

            for (int i = 0; i < m.Preds.Count; i++)
                if (split[i])
                {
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
            for (int i = 0; i < m.Preds.Count; i++)
            {
                Block p = m.Preds[i];
                foreach (var (call, _, _) in copies)
                {
                    BlockOp op = BlockCopies.Of(call, helpers)!.Value;
                    var inputs = (Node[])call.In.Clone();
                    inputs[op.OperandInput] = At(p, i, 0);
                    if (Stack(op.Destination) is int to && ReferenceEquals(op.Destination.Block, m)) inputs[op.DestinationInput] = AtEnd(p, Address(to));
                    Node copy = fn.NewNode(Op.Call, call.Type, p, inputs);
                    copy.Addr = call.Addr;
                    copy.Aux = Clone((CallInfo)call.Aux!);
                    AtEnd(p, copy);
                }
            }
            foreach (var (call, _, _) in copies)
            {
                foreach (Node r in Live(users, call)) r.Dead = true;
                call.Dead = true;
            }

            foreach (var (load, offset) in loads)
            {
                var values = new Node[m.Preds.Count];
                for (int i = 0; i < m.Preds.Count; i++)
                {
                    Block p = m.Preds[i];
                    Node address = At(p, i, offset);
                    Node read = fn.NewNode(Op.Load, load.Type, p, address);
                    read.Addr = load.Addr;
                    read.Aux = load.Aux;
                    values[i] = AtEnd(p, read);
                }
                Node merged = fn.NewNode(Op.Phi, load.Type, m, values);
                merged.Addr = load.Addr;
                m.Phis.Add(merged);
                Replace(fn, users, load, merged);
                load.Dead = true;
            }

            // A struct handed by address: one new slot, copied into on each way.
            foreach (var (call, input, size) in byValue)
            {
                int slot = (int)((lowest - size - 0x100) & ~0xFL);
                lowest = slot;
                for (int i = 0; i < m.Preds.Count; i++)
                {
                    Block p = m.Preds[i];
                    Node to = AtEnd(p, Address(slot));
                    Node from = At(p, i, 0);
                    Node copy = fn.NewNode(Op.Call, VT.None, p, to, from, b0.Const(VT.I64, size));
                    copy.Addr = call.Addr;
                    copy.Aux = new CallInfo { Intrinsic = BlockCopies.Copy };
                    AtEnd(p, copy);
                }
                call.In[input] = Place(Address(slot), m, call);
            }
            phi.Dead = true;
            return true;
        }

        // A field of the method's object: its offset in the object.
        long? OfSelf(Node n)
        {
            if (self == null || NoSelfChoices) return null;
            if (ReferenceEquals(n, self)) return 0;
            if (n.Op == Op.Add && n.In.Length == 2 && ReferenceEquals(n.In[0], self) && n.In[1].IsConst && IrBuilder.SImm(n.In[1]) is >= 0 and < 0x100000 and var k) return k;
            return null;
        }

        bool ChoiceOf(Block b, Node choice)
        {
            int? stackTrue = Stack(choice.In[1]), stackFalse = Stack(choice.In[2]);
            // (A stack slot on one way and a field of the method's object on the other: both can be read, and the
            // read through the choice is the choice of the two; writes stay with two stack slots.)
            long? selfTrue = stackTrue == null ? OfSelf(choice.In[1]) : null, selfFalse = stackFalse == null ? OfSelf(choice.In[2]) : null;
            if ((stackTrue == null && selfTrue == null) || (stackFalse == null && selfFalse == null) || (stackTrue == null && stackFalse == null)) return false;
            bool mixed = stackTrue == null || stackFalse == null;
            int whenTrue = stackTrue ?? 0, whenFalse = stackFalse ?? 0;
            if (!mixed && whenTrue == whenFalse) return false;
            Node Side(bool first, long offset, Block at, Node access) =>
                (first ? stackTrue : stackFalse) is int slot ? Place(Address(slot + (int)offset), at, access)
                : Place(fn.NewNode(Op.Add, VT.I64, null, self!, b0.Const(VT.I64, (first ? selfTrue : selfFalse)!.Value + offset)), at, access);
            Node test = choice.In[0];
            var uses = new List<(Node Access, long Offset)>();
            foreach (Node u in Live(users, choice))
            {
                if (u.Op is Op.Load or Op.Store && ReferenceEquals(u.In[0], choice) && (u.Op == Op.Load || !ReferenceEquals(u.In[1], choice))) uses.Add((u, 0));
                else if (u.Op == Op.Add && ReferenceEquals(u.In[0], choice) && u.In[1].IsConst && IrBuilder.SImm(u.In[1]) is >= 0 and < 0x10000)
                {
                    foreach (Node v in Live(users, u))
                        if (v.Op is Op.Load or Op.Store && ReferenceEquals(v.In[0], u) && (v.Op == Op.Load || !ReferenceEquals(v.In[1], u))) uses.Add((v, IrBuilder.SImm(u.In[1])));
                        else return false;
                }
                else return false;
            }
            if (uses.Count == 0) return false;
            if (mixed && uses.Any(u => u.Access.Op != Op.Load)) return false;
            // (Two slots apart: what is written to one leaves the other as it was.)
            foreach (var (access, _) in uses)
                if (!mixed && Math.Abs((long)whenTrue - whenFalse) < (access.Op == Op.Load ? access.Type : access.In[1].Type).Bytes())
                    return false;
            foreach (var (access, offset) in uses)
            {
                Block at = access.Block!;
                VT type = access.Op == Op.Load ? access.Type : access.In[1].Type;
                if (type is VT.None or VT.Flags or VT.I1) return false;
                Node a = Side(true, offset, at, access);
                Node c = Side(false, offset, at, access);
                Node ra = Place(Read(a, type, access), at, access);
                Node rc = Place(Read(c, type, access), at, access);
                if (access.Op == Op.Load)
                {
                    // The read through the choice: the choice of the two reads.
                    Node chosen = Place(fn.NewNode(Op.Select, type, at, test, ra, rc), at, access);
                    Replace(fn, users, access, chosen);
                    access.Dead = true;
                }
                else
                {
                    // The write through the choice: each slot gets the value or keeps what it held.
                    Node value = access.In[1];
                    Node first = Place(fn.NewNode(Op.Select, type, at, test, value, ra), at, access);
                    Node second = Place(fn.NewNode(Op.Select, type, at, test, rc, value), at, access);
                    Node storeA = Place(fn.NewNode(Op.Store, VT.None, at, a, first), at, access);
                    storeA.Aux = access.Aux;
                    Node storeC = Place(fn.NewNode(Op.Store, VT.None, at, c, second), at, access);
                    storeC.Aux = access.Aux;
                    access.Dead = true;
                    at.Nodes.Remove(access);
                }
            }
            choice.Dead = true;
            return true;
        }

        Node Read(Node address, VT type, Node like)
        {
            Node read = fn.NewNode(Op.Load, type, null, address);
            read.Addr = like.Addr;
            return read;
        }
    }

    private static CallInfo Clone(CallInfo info) => new()
    {
        Target = info.Target,
        Indirect = info.Indirect,
        Intrinsic = info.Intrinsic,
        NoReturn = info.NoReturn,
        Slots = [.. info.Slots],
        StoredStackSlots = info.StoredStackSlots,
    };

    private static IEnumerable<Node> Live(Dictionary<Node, List<Node>> users, Node n) =>
        users.TryGetValue(n, out List<Node>? list) ? list.Where(u => !u.Dead).Distinct().ToList() : [];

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

    private static void Replace(Function fn, Dictionary<Node, List<Node>> users, Node old, Node with)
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
