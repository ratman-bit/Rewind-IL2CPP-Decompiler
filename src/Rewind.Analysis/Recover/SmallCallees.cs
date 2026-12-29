using Rewind.Analysis.Ir;
using Rewind.Analysis.Passes;
using Rewind.Analysis.Runtime;

namespace Rewind.Analysis.Recover;

/// <summary>A native function of one block and a few operations, normalized, ready to be put in the place of a call of it.</summary>
public sealed class SmallCallee(Function function, List<Node> nodes, Node end)
{
    public Function Function = function;
    /// <summary>The operations in order, the last one (<see cref="End"/>) left out.</summary>
    public List<Node> Nodes = nodes;
    /// <summary>How it ends: a Return, or a TailCall to something else.</summary>
    public Node End = end;
}

public sealed partial class Normalizer
{
    private static readonly bool NoSmallCallees = Environment.GetEnvironmentVariable("REWIND_NO_SMALL_CALLEES") != null;
    private static readonly bool SmallCalleeTrace = Environment.GetEnvironmentVariable("REWIND_SMALL_CALLEE_TRACE") != null;
    [ThreadStatic] private static int t_calleeDepth;

    /// <summary>
    /// Whole-program optimization (Unity's Master configuration) leaves small functions of the generated C++ that no
    /// method table lists and no library knows: an interface invoker with its slot and interface built in and its
    /// arguments wherever the optimizer liked them, a field setter that is the store and the collector's marking.
    /// What such a function is called does not matter where all it does is a few operations: they are put in the
    /// place of the call, on the call's arguments, and read there as if the compiler had pasted them in - which it
    /// does with the same functions elsewhere.
    /// </summary>
    private bool InlineSmallCallees()
    {
        if (NoSmallCallees || t_calleeDepth >= 2 || !_fn.Regs.SharedPositions) return false;
        // (The calls as they are now: one that becomes the call a pasted function ends in is left at that.)
        bool any = false;
        foreach (Block b in _fn.Blocks)
            foreach (Node call in b.Nodes.ToArray())
            {
                if (call.Dead || call.Op is not (Op.Call or Op.TailCall) || call.Aux is not CallInfo { Indirect: false, Intrinsic: null, Target: not 0 } info) continue;
                if (MayPaste(call, info) && program.SmallCalleeAt(info.Target) is { } callee) any |= Paste(b, call, info, callee);
            }
        if (any)
            foreach (Block b in _fn.Blocks) b.Nodes.RemoveAll(n => n.Dead);
        return any;
    }

    /// <summary>A function nobody can name; or an invoker whose slot is not among the call's arguments (it is in the function).</summary>
    private bool MayPaste(Node call, CallInfo info)
    {
        CallTarget target = program.Resolve(info.Target);
        if (target.IsManaged) return false;
        if (target.Helper is { } helper)
        {
            if (helper.Kind is not (HelperKind.InterfaceInvoker or HelperKind.VirtualInvoker)) return false;
            Node? slot = IntArg(call, helper.BufferFirst ? 1 : 0);
            for (int guard = 0; slot != null && guard < 4 && Resolve(slot).Op is Op.ZExt or Op.SExt or Op.Trunc; guard++) slot = Resolve(slot).In[0];
            if (slot == null || !Resolve(slot).IsConst) return true;
            // (Or the interface alone: what is in its register is nothing the call was given.)
            return helper.Kind == HelperKind.InterfaceInvoker && IntArg(call, helper.BufferFirst ? 2 : 1) is var asked &&
                   (asked == null || Resolve(asked) is { Op: Op.Param or Op.Undef or Op.Proj or Op.Const });
        }
        return program.SlotInvokerAt(info.Target) == null;
    }

    /// <summary>The function at an address as a SmallCallee, or null when it is anything more.</summary>
    internal static SmallCallee? ReadSmallCallee(ProgramAnalysis program, ulong address)
    {
        if (program.Code.Get(address) is not { Instructions: >= 2 and <= 72 }) return null;
        t_calleeDepth++;
        try
        {
            Function f = program.NewLifter().Lift(address);
            if (f.TryRegions.Count != 0 || f.Problems.Count != 0) return null;
            var normalizer = new Normalizer(program);
            NormalizeResult seen = normalizer.Run(f);
            if (seen.Casts.Count != 0 || seen.CheckedArithmetic.Count != 0 || seen.TypeGuards.Count != 0) return null;
            StackPromotion.Run(f);
            DeadCode.Run(f);
            normalizer.Cleanup(f);
            if (f.Blocks.Count != 1 || f.Blocks[0].Phis.Any(p => !p.Dead)) return null;
            List<Node> nodes = f.Blocks[0].Nodes.Where(n => !n.Dead).ToList();
            if (nodes.Count is 0 or > 48 || nodes[^1] is not { Op: Op.Return or Op.TailCall } end) return null;
            Node? stack = f.Params.GetValueOrDefault(f.Regs.StackPointer);
            int calls = 0;
            foreach (Node n in nodes)
            {
                switch (n.Op)
                {
                    case Op.Call or Op.TailCall:
                        // One call at the most: a function that calls several things is one of the program's own.
                        if (++calls > 1 || n.Aux is not CallInfo { Intrinsic: null, NoReturn: false }) return null;
                        break;
                    case Op.Jump or Op.Branch or Op.Switch or Op.Unreachable or Op.Flags or Op.FlagCond or Op.Phi:
                        return null;
                }
                if (stack != null && n.In.Any(i => ReferenceEquals(i, stack))) return null;
            }
            return new SmallCallee(f, nodes.GetRange(0, nodes.Count - 1), end);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            t_calleeDepth--;
        }
    }

    /// <summary>Puts a small function's operations in the place of a call; false when an argument it reads is not one the call hands over.</summary>
    private bool Paste(Block b, Node call, CallInfo info, SmallCallee callee)
    {
        RegisterModel regs = callee.Function.Regs;
        // The entry values it may read: registers by what the call has in them, stack slots by the stored argument.
        var bound = new Dictionary<Node, Node>();
        for (int i = 0; i < info.Slots.Count && i < call.In.Length; i++)
        {
            ArgSlot slot = info.Slots[i];
            Node value = Resolve(call.In[i]);
            switch (slot.Kind)
            {
                case ArgSlotKind.IntReg when slot.Index < regs.IntArgs.Length && callee.Function.Params.TryGetValue(regs.IntArgs[slot.Index], out Node? p):
                    bound[p] = value;
                    break;
                case ArgSlotKind.FloatReg when callee.Function.Params.TryGetValue(regs.FloatBase + slot.Index, out Node? lane):
                    bound[lane] = value;
                    break;
                case ArgSlotKind.Stack:
                    // (The caller's slot k is 8 bytes at the entry stack pointer plus the return address and the home of the four register arguments.)
                    foreach (var (offset, part) in callee.Function.StackParams)
                    {
                        int inside = offset - (regs.StackArgBase + 8 * slot.Index);
                        if (inside < 0 || inside >= 8 || inside + part.Type.Bytes() > 8 || !part.Type.IsInt() || !value.Type.IsInt()) continue;
                        if (value.Type.Bytes() < inside + part.Type.Bytes()) continue;
                        bound[part] = Piece(b, call, value, inside, part.Type);
                    }
                    break;
            }
        }
        // Everything it uses must be at hand. (What it only leaves in a register at its return, or hands on to its own
        // call as it came, may be anything.)
        var own = new HashSet<Node>(callee.Nodes);
        bool Unknown(Node n) => !own.Contains(n) && n.Op is not (Op.Const or Op.Undef or Op.SlotValue) && !bound.ContainsKey(n);
        foreach (Node n in callee.Nodes)
            if (n.Op != Op.Call && n.In.Any(Unknown)) return false;
        Node? made = callee.End.Op == Op.TailCall ? callee.End : callee.Nodes.FirstOrDefault(n => n.Op == Op.Call);
        if (made is { Aux: CallInfo { Indirect: true } } && Unknown(made.In[0])) return false;

        var copies = new Dictionary<Node, Node>();
        Node Of(Node n)
        {
            if (copies.TryGetValue(n, out Node? known)) return known;
            if (bound.TryGetValue(n, out Node? value)) return value;
            Node copy = _fn.NewNode(n.Op is Op.Const or Op.SlotValue ? n.Op : Op.Undef, n.Type, null);
            if (n.Op is Op.Const or Op.SlotValue)
            {
                copy.Imm = n.Imm;
                copy.Aux = n.Aux;
            }
            return copies[n] = copy;
        }
        int position = b.Nodes.IndexOf(call);
        foreach (Node n in callee.Nodes)
        {
            Node copy = _fn.NewNode(n.Op, n.Type, b, n.In.Select(Of).ToArray());
            copy.Imm = n.Imm;
            copy.Aux = n.Aux is CallInfo inner ? CopyOf(inner) : n.Aux;
            copy.Addr = call.Addr;
            copies[n] = copy;
            b.Nodes.Insert(position++, copy);
        }
        if (SmallCalleeTrace) Console.Error.WriteLine($"[small-callee] 0x{info.Target:X} into 0x{_fn.Address:X}");
        _result.HelpersRemoved++;
        if (callee.End.Op == Op.TailCall)
        {
            // What it goes on to is called from here instead, and gives what the call gives.
            call.Aux = CopyOf((CallInfo)callee.End.Aux!);
            call.In = callee.End.In.Select(Of).ToArray();
            return true;
        }
        Node[] results = callee.End.In.Select(Of).ToArray();
        if (call.Op == Op.TailCall)
        {
            call.Op = Op.Return;
            call.Aux = null;
            call.In = results;
            return true;
        }
        foreach (Block other in _fn.Blocks)
            foreach (Node proj in other.Nodes)
                if (!proj.Dead && proj.Op == Op.Proj && ReferenceEquals(proj.In[0], call))
                {
                    Node value = proj.Imm >= 0 && proj.Imm < results.Length ? results[proj.Imm] : _fn.NewNode(Op.Undef, proj.Type, null);
                    if (value.Type != proj.Type) value = _fn.NewNode(Op.Undef, proj.Type, null);
                    _replace[proj] = value;
                    proj.Dead = true;
                }
        call.Dead = true;
        return true;
    }

    /// <summary>Some bytes of a stored argument.</summary>
    private Node Piece(Block b, Node call, Node value, int offset, VT type)
    {
        if (offset == 0 && value.Type == type) return value;
        int at = b.Nodes.IndexOf(call);
        Node Add(Op op, VT of, params Node[] inputs)
        {
            Node n = _fn.NewNode(op, of, b, inputs);
            n.Addr = call.Addr;
            b.Nodes.Insert(at++, n);
            return n;
        }
        if (offset != 0)
        {
            Node count = _fn.NewNode(Op.Const, VT.I8, null);
            count.Imm = offset * 8;
            value = Add(Op.ShrU, value.Type, value, count);
        }
        return value.Type == type ? value : Add(Op.Trunc, type, value);
    }

    private static CallInfo CopyOf(CallInfo info) =>
        new() { Target = info.Target, Indirect = info.Indirect, Intrinsic = info.Intrinsic, NoReturn = info.NoReturn, Slots = [.. info.Slots], StoredStackSlots = info.StoredStackSlots };
}
