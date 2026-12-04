using Rewind.Analysis.Ir;

namespace Rewind.Analysis.Passes;

/// <summary>
/// Bytes a store writes that are written again before anything can read them.
///
/// The compiler copies a struct in words that need not line up with its fields: a word that starts in the gap
/// after a field and runs into the next one, followed by a store of that next field whole. What the first word
/// leaves behind is the gap alone; the half of the field it wrote is written over before anything reads it. Read
/// literally, half of a reference (or of any field) is written as a number - no place the program has.
///
/// Here such a store (of a value copied or computed, partly written again by later stores to the same base in
/// its block, with no read or call between) is noted with the bytes of it that last
/// (<see cref="Function.LastingBytes"/>). The store itself stays: where its whole width names a place (a struct
/// copied whole, then a field of it set), that is what was written; the high-level form looks at the bytes that
/// last only where it does not.
/// </summary>
public static class OverwrittenBytes
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_OVERWRITTEN_BYTES") != null;

    public static bool Run(Function fn)
    {
        fn.LastingBytes = null;
        if (Disabled) return false;
        foreach (Block b in fn.Blocks)
            for (int i = 0; i < b.Nodes.Count; i++)
            {
                Node s = b.Nodes[i];
                // (Only values copied or computed: a constant - zeroes laid over a struct in overlapping words - is
                // read whole, as the struct's default.)
                if (s.Dead || s.Op != Op.Store || s.In[1].IsConst || !s.In[1].Type.IsInt() || s.In[1].Type.Bytes() is not (2 or 4 or 8)) continue;
                var (root, start) = Split(s.In[0]);
                int size = s.In[1].Type.Bytes();
                ulong covered = 0, all = (1UL << size) - 1;
                for (int j = i + 1; j < b.Nodes.Count && covered != all; j++)
                {
                    Node n = b.Nodes[j];
                    if (n.Dead) continue;
                    if (n.Op is Op.Load or Op.Call or Op.TailCall || n.IsTerminator) break;
                    if (n.Op != Op.Store) continue;
                    var (otherRoot, otherStart) = Split(n.In[0]);
                    if (!ReferenceEquals(otherRoot, root)) continue;
                    int otherSize = n.In[1].Type.Bytes();
                    for (long k = Math.Max(start, otherStart); k < Math.Min(start + size, otherStart + otherSize); k++)
                        covered |= 1UL << (int)(k - start);
                }
                // (A store written again whole - a field set and set again - is a place of the program as it is.)
                if (covered == 0 || covered == all) continue;
                // What lasts: the low bytes (the rest written again) or the high ones.
                int low = 0, high = 0;
                while (low < size && (covered & (1UL << low)) == 0) low++;
                while (high < size && (covered & (1UL << (size - 1 - high))) == 0) high++;
                int rest = System.Numerics.BitOperations.PopCount(covered);
                if (low + rest == size && low is 1 or 2 or 4) (fn.LastingBytes ??= [])[s] = (0, low);
                else if (high + rest == size && high is 1 or 2 or 4) (fn.LastingBytes ??= [])[s] = (size - high, high);
            }
        return fn.LastingBytes != null;
    }

    /// <summary>An address as a base and a constant offset from it.</summary>
    private static (Node Root, long Offset) Split(Node address)
    {
        long offset = 0;
        for (int depth = 0; depth < 4 && address.Op == Op.Add && address.In.Length == 2 && address.In[1].IsConst; depth++)
        {
            offset += IrBuilder.SImm(address.In[1]);
            address = address.In[0];
        }
        return (address, offset);
    }
}
