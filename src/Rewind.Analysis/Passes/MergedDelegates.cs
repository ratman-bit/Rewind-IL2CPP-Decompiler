using Rewind.Analysis.Ir;

namespace Rewind.Analysis.Passes;

/// <summary>
/// A delegate invoked after ways meet, each way having read the delegate's fields itself.
///
/// "onFailed?.Invoke(code, message)" written on two ways is one call where they meet: each way reads the
/// delegate's code pointer, method record and target code out of its own read of the field, and only those
/// values are merged. The call then goes through a merged code pointer, which is no delegate's invocation.
/// A delegate's fields are set when it is made and never changed, so reading them where the ways meet, from the
/// merged delegate, gives the same: the merge of the delegates is made instead, and the fields read from it.
/// </summary>
public static class MergedDelegates
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_MERGED_DELEGATES") != null;

    /// <param name="invokeAt">The offset of a delegate's invoke_impl (the code the call goes through).</param>
    /// <param name="methodAt">The offset of a delegate's method (the record handed last).</param>
    /// <param name="others">Offsets of the delegate's other fields read the same way (method_code).</param>
    public static bool Run(Function fn, long invokeAt, long methodAt, long[] others)
    {
        if (Disabled || invokeAt <= 0 || methodAt <= 0) return false;
        var offsets = new HashSet<long>(others) { invokeAt, methodAt };
        bool changed = false;
        foreach (Block m in fn.Blocks)
        {
            if (m.Preds.Count < 2) continue;
            // Merges of the same field read from one object a way.
            var reads = new List<(Node Phi, long Offset, Node[] Bases)>();
            foreach (Node phi in m.Phis)
            {
                if (phi.Dead || phi.Type != VT.I64 || phi.In.Length != m.Preds.Count) continue;
                long? offset = null;
                var bases = new Node[phi.In.Length];
                bool ok = true;
                for (int i = 0; i < phi.In.Length && ok; i++)
                {
                    Node load = phi.In[i];
                    if (load.Op != Op.Load || load.Type != VT.I64 || load.In[0] is not { Op: Op.Add } address || address.In.Length != 2 || !address.In[1].IsConst)
                    {
                        ok = false;
                        break;
                    }
                    long at = IrBuilder.SImm(address.In[1]);
                    if (offset != null && offset != at) ok = false;
                    offset = at;
                    bases[i] = address.In[0];
                }
                if (ok && offset is long found && offsets.Contains(found)) reads.Add((phi, found, bases));
            }
            if (reads.Count < 2) continue;
            foreach (var target in reads.Where(r => r.Offset == invokeAt).ToList())
            {
                // The call through the merged code: an indirect call handed the method merged from the same objects.
                Node? call = m.Nodes.FirstOrDefault(n => !n.Dead && n.Op is Op.Call or Op.TailCall && n.Aux is CallInfo { Indirect: true } && n.In.Length != 0 &&
                                                         ReferenceEquals(n.In[0], target.Phi));
                if (call == null) continue;
                var group = reads.Where(r => r.Bases.Zip(target.Bases).All(p => ReferenceEquals(p.First, p.Second))).ToList();
                if (!group.Any(r => r.Offset == methodAt && call.In.Contains(r.Phi))) continue;
                Node merged = fn.NewNode(Op.Phi, VT.I64, m, target.Bases.ToArray());
                merged.Addr = call.Addr;
                m.Phis.Add(merged);
                int at = 0;
                foreach (var (phi, offset, _) in group)
                {
                    Node k = fn.NewNode(Op.Const, VT.I64, null);
                    k.Imm = offset;
                    Node address = fn.NewNode(Op.Add, VT.I64, m, merged, k);
                    address.Addr = call.Addr;
                    m.Nodes.Insert(at++, address);
                    Node read = fn.NewNode(Op.Load, VT.I64, m, address);
                    read.Addr = call.Addr;
                    m.Nodes.Insert(at++, read);
                    foreach (Block b in fn.Blocks)
                        foreach (Node n in b.Phis.Concat(b.Nodes))
                            for (int i = 0; i < n.In.Length; i++)
                                if (ReferenceEquals(n.In[i], phi)) n.In[i] = read;
                    phi.Dead = true;
                }
                reads.RemoveAll(r => group.Contains(r));
                changed = true;
            }
        }
        return changed;
    }
}
