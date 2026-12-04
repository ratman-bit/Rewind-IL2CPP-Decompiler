using Rewind.Analysis.Ir;
using Rewind.Binary;

namespace Rewind.Analysis.Recover;

public sealed partial class Normalizer
{
    /// <summary>Lookup tables longer than this stay loads, and so do those with more entries than MaxTableTests apart from the commonest.</summary>
    private const int MaxTableEntries = 256, MaxTableTests = 32;
    private static readonly bool NoTruthIndexes = Environment.GetEnvironmentVariable("REWIND_NO_TRUTH_INDEXES") != null;

    /// <summary>
    /// A switch that only picks a value is compiled (by clang above all) into a table of those values in
    /// read-only data, indexed by the switched value after one bounds check: <c>if (x &lt;=u K) v = table[x]</c>.
    /// The table holds constants, so a read of entry x is the choice among them that x makes; with the bound
    /// known, the read becomes that choice (selects comparing x with each index). Its entries are often the
    /// addresses of metadata slots (string literals), which the slot reads then follow.
    /// </summary>
    private bool ExpandLookupTables()
    {
        bool changed = false;
        foreach (Block b in _fn.Blocks)
        {
            for (int i = 0; i < b.Nodes.Count; i++)
            {
                Node load = b.Nodes[i];
                if (load.Dead || load.Op != Op.Load || !load.Type.IsInt()) continue;
                int size = load.Type.Bytes();
                if (!TableRead(load.In[0], size, out ulong table, out Node index)) continue;
                // The value compared with the bound: the index itself or what was widened into it.
                Node compared = index.Op is Op.ZExt or Op.SExt ? index.In[0] : index;
                // (A truth value widened with zeros needs no check: it is 0 or 1 - "flag ? a : b" read from a
                // table of the two.)
                long? bound = !NoTruthIndexes && index.Op == Op.ZExt && compared.Type == VT.I1 ? 1 : MaskBound(index) ?? Bound(b, index, compared);
                if (bound is not long last || last >= MaxTableEntries) continue;
                var entries = new long[last + 1];
                if (!ReadTable(table, size, entries)) continue;

                // The most common entry is what is left when no index matched (the bound leaves nothing else);
                // every other entry is tested for, from the end.
                long otherwise = entries.GroupBy(v => v).OrderByDescending(g => g.Count()).ThenBy(g => Array.IndexOf(entries, g.Key)).First().Key;
                if (entries.Count(v => v != otherwise) > MaxTableTests) continue;
                int at = i;
                Node result = _b.Const(load.Type, otherwise);
                for (long e = last; e >= 0; e--)
                {
                    if (entries[e] == otherwise) continue;
                    Node test;
                    if (compared.Type == VT.I1 && e == 1) test = compared; // (the truth value itself)
                    else
                    {
                        Node k = _fn.NewNode(Op.Const, compared.Type, null);
                        k.Imm = e;
                        test = NewNodeAt(b, at++, Op.CmpEq, VT.I1, load.Addr, compared, k);
                    }
                    result = NewNodeAt(b, at++, Op.Select, load.Type, load.Addr, test, _b.Const(load.Type, entries[e]), result);
                }
                _replace[load] = result;
                load.Dead = true;
                i = at;
                changed = true;
            }
            b.Nodes.RemoveAll(n => n.Dead);
        }
        return changed;
    }

    private static readonly bool NoSignExtendedShifts = Environment.GetEnvironmentVariable("REWIND_NO_SIGN_EXTENDED_SHIFTS") != null;

    /// <summary>
    /// "(a &lt;&lt; 32) &gt;&gt; (32 - k)" (arithmetic) is the low half of a sign-extended and scaled: "(long)(int)a &lt;&lt; k", the
    /// way clang widens and scales a 32-bit index in one go; with "c &lt;&lt; 32" added before the shift, "(long)(int)(a +
    /// c) &lt;&lt; k" ("array[array.Length - 1]"). Written so, the index and its scale are what the address shows.
    /// </summary>
    private bool SignExtendedShifts()
    {
        if (NoSignExtendedShifts) return false;
        bool changed = false;
        foreach (Block b in _fn.Blocks)
            for (int i = 0; i < b.Nodes.Count; i++)
            {
                Node n = b.Nodes[i];
                if (n.Dead || n.Op != Op.ShrS || n.Type != VT.I64 || !n.In[1].IsConst || n.In[1].UImm is < 1 or > 32) continue;
                Node x = n.In[0];
                Node? low = null;
                long added = 0;
                if (x.Op == Op.Shl && x.Type == VT.I64 && x.In[1].IsConstValue(32)) low = x.In[0];
                else if (x.Op == Op.Add && x.Type == VT.I64)
                {
                    foreach (var (shifted, constant) in new[] { (x.In[0], x.In[1]), (x.In[1], x.In[0]) })
                        if (shifted.Op == Op.Shl && shifted.In[1].IsConstValue(32) && constant.IsConst && (constant.UImm & 0xFFFFFFFFUL) == 0)
                        {
                            low = shifted.In[0];
                            added = (long)constant.UImm >> 32;
                            break;
                        }
                }
                if (low == null) continue;
                int at = i;
                Node half = NewNodeAt(b, at++, Op.Trunc, VT.I32, n.Addr, low);
                if (added != 0)
                {
                    Node k = _fn.NewNode(Op.Const, VT.I32, null);
                    k.Imm = (long)((ulong)added & 0xFFFFFFFFUL);
                    half = NewNodeAt(b, at++, Op.Add, VT.I32, n.Addr, half, k);
                }
                Node wide = NewNodeAt(b, at++, Op.SExt, VT.I64, n.Addr, half);
                int scale = 32 - (int)n.In[1].UImm;
                if (scale != 0)
                {
                    Node by = _fn.NewNode(Op.Const, VT.I64, null);
                    by.Imm = scale;
                    wide = NewNodeAt(b, at++, Op.Shl, VT.I64, n.Addr, wide, by);
                }
                _replace[n] = wide;
                n.Dead = true;
                i = at;
                changed = true;
            }
        return changed;
    }

    /// <summary>An address that is a constant plus an index scaled by the element size.</summary>
    private static bool TableRead(Node address, int size, out ulong table, out Node index)
    {
        table = 0;
        index = null!;
        if (address.Op != Op.Add || address.Type != VT.I64) return false;
        Node scaled;
        if (address.In[1].IsConst) (scaled, table) = (address.In[0], address.In[1].UImm);
        else if (address.In[0].IsConst) (scaled, table) = (address.In[1], address.In[0].UImm);
        else return false;
        int shift = size switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => -1 };
        if (shift < 0) return false;
        if (shift == 0) index = scaled;
        else if (scaled.Op == Op.Shl && scaled.In[1].IsConstValue(shift)) index = scaled.In[0];
        else if (scaled.Op == Op.Mul && scaled.In[1].IsConstValue(size)) index = scaled.In[0];
        else return false;
        // A narrower value widened: its unsigned bound then bounds the index too. (Or one kept to its low bits by a
        // mask: the mask is its bound.)
        return (index.Op is Op.ZExt or Op.SExt && index.In[0].Type.IsInt() && index.In[0].Type.Bytes() <= 4) || MaskBound(index) is not null;
    }

    private static readonly bool NoMaskedIndexes = Environment.GetEnvironmentVariable("REWIND_NO_MASKED_INDEXES") != null;

    /// <summary>"x &amp; (2^k - 1)": the largest value it can be.</summary>
    private static long? MaskBound(Node index)
    {
        if (NoMaskedIndexes || index.Op != Op.And || index.In.Length != 2 || !index.In[1].IsConst) return null;
        long mask = IrBuilder.SImm(index.In[1]);
        return mask is > 0 and < MaxTableEntries && (mask & (mask + 1)) == 0 ? mask : null;
    }

    /// <summary>
    /// The largest index the code reaching <paramref name="b"/> allows: an unsigned comparison of the index
    /// with a constant, on the edge into a chain of single-predecessor blocks ending here.
    /// </summary>
    private static long? Bound(Block b, Node index, Node compared)
    {
        Block child = b;
        for (int depth = 0; depth < 4 && child.Preds.Count == 1; depth++)
        {
            Block p = child.Preds[0];
            if (p.Terminator is { Op: Op.Branch } branch && p.Succs.Count == 2 && !ReferenceEquals(p.Succs[0], p.Succs[1]))
            {
                bool taken = ReferenceEquals(p.Succs[0], child);
                Node c = branch.In[0];
                // (The same value computed again, or widened with zeros, which an unsigned comparison does not mind.)
                bool Is(Node n)
                {
                    for (int strip = 0; strip < 3; strip++)
                    {
                        if (SameValue(n, compared) || SameValue(n, index)) return true;
                        if (n.Op != Op.ZExt || n.In.Length != 1) break;
                        n = n.In[0];
                    }
                    return false;
                }
                if (c.In.Length == 2)
                {
                    long? bound = c.Op switch
                    {
                        Op.CmpLtU when !taken && c.In[0].IsConst && Is(c.In[1]) => c.In[0].Imm,       // !(K <u x): x <= K
                        Op.CmpLtU when taken && c.In[1].IsConst && Is(c.In[0]) => c.In[1].Imm - 1,    // x <u N
                        Op.CmpLeU when taken && c.In[1].IsConst && Is(c.In[0]) => c.In[1].Imm,        // x <=u K
                        Op.CmpLeU when !taken && c.In[0].IsConst && Is(c.In[1]) => c.In[0].Imm - 1,   // !(N <=u x)
                        _ => null,
                    };
                    if (bound is long k && k >= 0) return k;
                }
            }
            child = p;
        }
        return null;
    }

    /// <summary>The entries of a table that holds the same values for the life of the program.</summary>
    private bool ReadTable(ulong table, int size, long[] entries)
    {
        NativeImage image = program.Model.Image;
        for (int e = 0; e < entries.Length; e++)
        {
            ulong va = table + (ulong)(e * size);
            ImageSection? section = image.SectionAt(va);
            if (section == null || section.IsExecutable || !image.IsMapped(va, size)) return false;
            if (section.IsWritable && !(size == 8 && image.IsReadOnlyAfterLoad(va))) return false;
            entries[e] = size switch
            {
                1 => image.U8(va),
                2 => image.U16(va),
                4 => image.U32(va),
                _ => (long)image.U64(va),
            };
        }
        return true;
    }

    // ---- reads through a choice of slots ---------------------------------------------------------------

    /// <summary>
    /// Whether <paramref name="n"/> is a choice among metadata slot addresses: a slot's address, or a select or
    /// phi of such choices (perhaps widened).
    /// </summary>
    private bool IsSlotChoice(Node n, int depth, HashSet<Node> open)
    {
        while (n.Op is Op.ZExt or Op.SExt && n.In.Length == 1) n = n.In[0];
        if (n.IsConst) return IsMetadataSlot(n.UImm);
        if (depth > 8 || !open.Add(n)) return false;
        bool result = n.Op switch
        {
            Op.Select when n.Block != null => IsSlotChoice(Resolve(n.In[1]), depth + 1, open) && IsSlotChoice(Resolve(n.In[2]), depth + 1, open),
            Op.Phi when n.Block is { } block && n.In.Length == block.Preds.Count && n.In.Length is >= 2 and <= 8 =>
                n.In.All(i => IsSlotChoice(Resolve(i), depth + 1, open)),
            _ => false,
        };
        open.Remove(n);
        return result;
    }

    /// <summary>The same choice over the slots' contents (call only when <see cref="IsSlotChoice"/> holds).</summary>
    private Node SlotRead(Node n, Dictionary<Node, Node> made)
    {
        while (n.Op is Op.ZExt or Op.SExt && n.In.Length == 1) n = n.In[0];
        if (n.IsConst) return SlotValue(n.UImm);
        if (made.TryGetValue(n, out Node? known)) return known;
        Node result;
        if (n.Op == Op.Select)
        {
            Block block = n.Block!;
            Node whenTrue = SlotRead(Resolve(n.In[1]), made), whenFalse = SlotRead(Resolve(n.In[2]), made);
            result = _fn.NewNode(Op.Select, VT.I64, block, n.In[0], whenTrue, whenFalse);
            result.Addr = n.Addr;
            int at = block.Nodes.IndexOf(n);
            block.Nodes.Insert(at < 0 ? 0 : at + 1, result);
        }
        else
        {
            Block block = n.Block!;
            result = _fn.NewNode(Op.Phi, VT.I64, block, new Node[n.In.Length]);
            made[n] = result;
            for (int i = 0; i < n.In.Length; i++) result.In[i] = SlotRead(Resolve(n.In[i]), made);
            block.Phis.Add(result);
        }
        made[n] = result;
        return result;
    }

    /// <summary>
    /// A choice of metadata slot addresses (a select or phi of constants, perhaps nested): the same choice over
    /// the slots' contents, or null.
    /// </summary>
    private Node? SlotChoice(Node slot)
    {
        if (slot.IsConst || !IsSlotChoice(slot, 0, [])) return null;
        return SlotRead(slot, []);
    }

    private static readonly bool NoMixedSlotChoices = Environment.GetEnvironmentVariable("REWIND_NO_MIXED_SLOT_CHOICES") != null;

    /// <summary>
    /// A read through a merge of addresses, some of them metadata slots (string literals, mostly) and the others
    /// the address of anything else: "s = kind == A ? "literal" : room.name", compiled as one read through the
    /// address each way chose. Where the read comes first in the merging block (nothing written or called before
    /// it there) and every way that brings another address comes from a block that only leads here, the read is
    /// the merge of what each way reads: the slot's value, or that way's address read at the end of its block -
    /// the same memory at the same moment, nothing happening in between.
    /// </summary>
    private void MixedSlotChoices()
    {
        if (NoMixedSlotChoices) return;
        var made = new Dictionary<Node, Node>();
        bool any = false;
        foreach (Block b in _fn.Blocks)
        {
            for (int i = 0; i < b.Nodes.Count; i++)
            {
                Node n = b.Nodes[i];
                if (n.Dead) continue;
                if (n.Op is Op.Store or Op.Call or Op.TailCall) break; // (what is read after this sees what it did)
                if (n.Op != Op.Load || n.Type != VT.I64) continue;
                Node address = Resolve(n.In[0]);
                if (address.Op != Op.Phi || !ReferenceEquals(address.Block, b) || address.In.Length != b.Preds.Count || address.In.Length > 16) continue;
                bool slots = false, others = true;
                for (int k = 0; k < address.In.Length && others; k++)
                {
                    if (IsSlotChoice(Resolve(address.In[k]), 0, [])) slots = true;
                    else others = b.Preds[k] is { Succs.Count: 1 } from && !ReferenceEquals(from, b) && from.Terminator is { Op: Op.Jump };
                }
                if (!slots || !others) continue;
                var inputs = new Node[address.In.Length];
                for (int k = 0; k < address.In.Length; k++)
                {
                    Node input = Resolve(address.In[k]);
                    if (IsSlotChoice(input, 0, []))
                    {
                        inputs[k] = SlotRead(input, made);
                        continue;
                    }
                    Block from = b.Preds[k];
                    Node read = _fn.NewNode(Op.Load, VT.I64, from, input);
                    read.Addr = n.Addr;
                    from.Nodes.Insert(from.Nodes.Count - 1, read);
                    inputs[k] = read;
                }
                Node merged = _fn.NewNode(Op.Phi, VT.I64, b, inputs);
                merged.Addr = n.Addr;
                b.Phis.Add(merged);
                _replace[n] = merged;
                n.Dead = true;
                any = true;
            }
        }
        if (any)
            foreach (Block b in _fn.Blocks)
                b.Nodes.RemoveAll(x => x.Dead);
    }

    /// <summary>
    /// Slot reads that later passes made constant (copies of a block, one per way in, with the address each
    /// way brought): the slots' values, as everywhere else.
    /// </summary>
    public void CanonicalizeSlots(Function fn)
    {
        if (!ReferenceEquals(fn, _fn)) _slotValues.Clear();
        _fn = fn;
        _b = new IrBuilder(fn);
        _result ??= new NormalizeResult();
        _replace.Clear();
        CanonicalizeSlotLoads();
        ApplyReplacements();
    }
}
