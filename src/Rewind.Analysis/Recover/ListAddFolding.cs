using Rewind.Analysis.Hir;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

/// <summary>
/// "list.Add(x)" where the C++ compiler pasted List&lt;T&gt;.Add in and the general fold (InlineFolding) did not
/// find it again. Add is
/// <code>
///   _version++; T[] array = _items; int size = _size;
///   if ((uint)size &lt; (uint)array.Length) { _size = size + 1; array[size] = item; }
///   else AddWithResize(item);
/// </code>
/// and what the compiler leaves of it at the site has that shape still:
/// <code>
///   items = list._items; list._version = list._version + 1; [count = list.Count;]
///   if (items.Length &lt;=u count) goto resize; else goto fits;
///   fits:   list._size = count + 1; items[count] = x; goto next;
///   resize: list.AddWithResize(x); goto next;
/// </code>
/// The general fold compares the site with Add's own statements and misses it where the count is not read at
/// the site but carried over (from the last time round a loop, from the caller's own read of Count), or where
/// the caller goes on using the count it read. Whatever the compiler used as the count there is the list's
/// size at that point - it may only reuse a value it knows to be the same - so the shape alone says this is
/// Add. Each part must be there exactly; the statements of the caller in between may only compute values from
/// what does not change (nothing they do can see the list), and the count, where the caller uses it later, is
/// still read - as the list's Count, before the Add.
/// </summary>
internal static class ListAddFolding
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_LIST_ADD_FOLD") != null;

    public static int Run(HMethod method)
    {
        if (Disabled) return 0;
        // (Not in List itself: there these are its own fields.)
        if (IsList(method.Method.DeclaringType)) return 0;
        int folded = 0;
        for (int round = 0; round < 64; round++)
        {
            var predecessors = Predecessors(method);
            bool any = false;
            foreach (HBlock block in method.Blocks.ToList())
                if (TryFold(method, block, predecessors))
                {
                    folded++;
                    any = true;
                    break;
                }
            if (!any) break;
        }
        if (folded != 0) HirCleanup.RemoveUnreachable(method);
        return folded;
    }

    internal static Dictionary<HBlock, int> Predecessors(HMethod method)
    {
        var count = new Dictionary<HBlock, int>();
        void Add(HBlock b) => count[b] = count.GetValueOrDefault(b) + 1;
        foreach (HBlock block in method.Blocks)
            if (block.Statements.Count != 0)
                switch (block.Statements[^1])
                {
                    case HJump j: Add(j.Target); break;
                    case HBranch b: Add(b.WhenTrue); Add(b.WhenFalse); break;
                    case HSwitch s: foreach (HBlock t in s.Targets) Add(t); Add(s.Default); break;
                }
        foreach (HTryRegion r in method.TryRegions.Values)
        {
            Add(r.Entry);
            Add(r.HandlerEntry);
        }
        return count;
    }

    internal static bool IsListField(HExpr e, HExpr list, string name) =>
        e is HField { Field: { Name: var n } f, Object: { } owner } && n == name && IsList(f.DeclaringType) && HirCleanup.Same(owner, list);

    internal static bool IsList(TypeDef type) =>
        type.Namespace == "System.Collections.Generic" && type.Name is "List" or "List`1" && type.GenericParameters.Length == 1 && type.DeclaringType == null;

    private static HExpr Strip(HExpr e) => e is HConv { Operand: var inner } ? Strip(inner) : e;

    private static bool TryFold(HMethod method, HBlock head, Dictionary<HBlock, int> predecessors)
    {
        if (head.Statements.Count < 2 || head.Statements[^1] is not HBranch branch) return false;
        // The two ways: one puts the item in, the other calls AddWithResize - taken when the test says there is
        // no room (or, written the other way, when it says there is).
        HBlock fits, resize;
        HExpr? list, count, item;
        HVar? items;
        HBlock? next;
        if (Fits(branch.WhenFalse, out list, out count, out items, out item, out next) && Resizes(method, branch.WhenTrue, list, item, next) &&
            TestsRoom(branch.Condition, items, count, roomWhenTrue: false))
            (fits, resize) = (branch.WhenFalse, branch.WhenTrue);
        else if (Fits(branch.WhenTrue, out list, out count, out items, out item, out next) && Resizes(method, branch.WhenFalse, list, item, next) &&
                 TestsRoom(branch.Condition, items, count, roomWhenTrue: true))
            (fits, resize) = (branch.WhenTrue, branch.WhenFalse);
        else return false;
        if (ReferenceEquals(fits, resize) || predecessors.GetValueOrDefault(fits) != 1 || predecessors.GetValueOrDefault(resize) != 1) return false;
        if (fits.Scope != head.Scope || resize.Scope != head.Scope) return false;
        if (list is not (HLocal or HArg)) return false;

        // The head: the read of the items, the count of changes made one more, and the size read (all of the list).
        int itemsAt = -1, versionAt = -1, countAt = -1;
        for (int i = 0; i < head.Statements.Count - 1; i++)
        {
            HStmt s = head.Statements[i];
            if (s is HAssign { Target: HLocal { Variable: var v }, Value: var value } && ReferenceEquals(v, items) && IsListField(value, list!, "_items")) itemsAt = i;
            else if (s is HAssign { Target: var target, Value: HBinary { Op: HBinaryOp.Add, Left: var old, Right: HConst { Value: 1 } } } &&
                     IsListField(target, list!, "_version") && IsListField(old, list!, "_version")) versionAt = i;
            else if (count is HLocal { Variable: var c } && s is HAssign { Target: HLocal { Variable: var counted }, Value: var read } && ReferenceEquals(counted, c) &&
                     (IsListField(read, list!, "_size") || read is HCall { Method.Name: "get_Count", This: { } on, Arguments.Length: 0 } getter && IsList(getter.Method.DeclaringType) && HirCleanup.Same(on, list)))
                countAt = i;
        }
        if (itemsAt < 0 || versionAt < 0) return false;
        int first = Math.Min(itemsAt, versionAt);
        // The items are read for this and nothing else.
        if (Mentions(method, items!) != 3) return false;
        // What stands between: the caller's own values, which nothing here can change or see.
        for (int i = first; i < head.Statements.Count - 1; i++)
        {
            if (i == itemsAt || i == versionAt || i == countAt) continue;
            HStmt s = head.Statements[i];
            if (s is not HAssign { Target: HLocal { Variable: var local } } assign || ConstructorFolding.Mentions(s, items!) || MentionsExpr(assign.Value, list!) ||
                !Quiet(assign.Value) || (list is HLocal { Variable: var held } && ReferenceEquals(held, local)))
                return false;
        }
        // The item and the count are read the same before and after: nothing between changes them (they are
        // values of locals or arguments, set before).
        if (!Settled(item!) || !Settled(count!)) return false;

        MethodDef? add = ((HField)((HAssign)head.Statements[itemsAt]).Value).Field.DeclaringType.Methods
            .FirstOrDefault(m => m.Name == "Add" && !m.IsStatic && m.Parameters.Length == 1);
        if (add == null) return false;
        TypeSig? listType = list is HLocal { Variable: var listVar } ? listVar.Type : list!.Type;
        var call = new HCall { Method = add, DeclaringType = listType is GenericInstSig ? listType : null, This = list, Arguments = [item!], Type = add.ReturnType };

        // The count: still read where the caller uses it later, as Count (it is the size before the Add).
        bool countUsedElsewhere = count is HLocal { Variable: var countVar } && countAt >= 0 && Mentions(method, countVar) > 4;
        int[] remove = new[] { itemsAt, versionAt, countAt >= 0 && !countUsedElsewhere ? countAt : -1 }.Where(i => i >= 0).OrderByDescending(i => i).ToArray();
        ulong address = branch.Address;
        foreach (int i in remove) head.Statements.RemoveAt(i);
        head.Statements[^1] = new HEval(call) { Address = address };
        head.Statements.Add(new HJump(next!) { Address = address });
        method.Locals.Remove(items!);
        // (A temporary the other way put the item together in goes with that way.)
        foreach (HStmt s in resize.Statements)
            if (s is HAssign { Target: HLocal { Variable: var temporary } }) method.Locals.Remove(temporary);
        if (count is HLocal { Variable: var unused } && !countUsedElsewhere && countAt >= 0) method.Locals.Remove(unused);
        return true;
    }

    /// <summary>"list._size = count + 1; items[count] = x; goto next;" (the two stores in either order).</summary>
    private static bool Fits(HBlock block, out HExpr? list, out HExpr? count, out HVar? items, out HExpr? item, out HBlock? next)
    {
        list = count = item = null;
        items = null;
        next = null;
        if (block.Statements.Count != 3 || block.Statements[2] is not HJump jump) return false;
        HAssign? size = null, store = null;
        foreach (HStmt s in block.Statements.Take(2))
        {
            if (s is HAssign { Target: HField { Field.Name: "_size", Field.DeclaringType: var owner } } a && IsList(owner)) size = a;
            else if (s is HAssign { Target: HElement { Array: HLocal } } e) store = e;
        }
        if (size == null || store == null) return false;
        if (size.Value is not HBinary { Op: HBinaryOp.Add, Left: var c, Right: HConst { Value: 1 } }) return false;
        var element = (HElement)store.Target;
        if (!HirCleanup.Same(Strip(element.Index), Strip(c))) return false;
        list = ((HField)size.Target).Object;
        count = Strip(c);
        items = ((HLocal)element.Array).Variable;
        item = store.Value;
        next = jump.Target;
        return list != null;
    }

    /// <summary>
    /// "list.AddWithResize(x); goto next;". Nothing but List.Add calls AddWithResize, and it hands it its own
    /// item: what is handed over here is the item the other way stores, however the compiler wrote it (a struct
    /// put together again from its fields, into a temporary of this block's own).
    /// </summary>
    private static bool Resizes(HMethod method, HBlock block, HExpr? list, HExpr? item, HBlock? next)
    {
        if (list == null || item == null || next == null) return false;
        int n = block.Statements.Count;
        if (n < 2 || block.Statements[n - 1] is not HJump { Target: var to } || !ReferenceEquals(to, next)) return false;
        if (block.Statements[n - 2] is not HEval { Expression: HCall { Method: { Name: "AddWithResize" } m, This: { } on, Arguments: [var given] } } ||
            !IsList(m.DeclaringType) || !HirCleanup.Same(on, list) || !Quiet(given))
            return false;
        if (HirCleanup.Same(given, item)) return n == 2;
        if (NoRebuiltItems || given is not HLocal { Variable: var rebuilt } || n != 3) return false;
        // The temporary: set here, from a struct made of plain values, and read by the call alone.
        return block.Statements[0] is HAssign { Target: HLocal { Variable: var set }, Value: HNewObject { Type.IsValueType: true } made } &&
               ReferenceEquals(set, rebuilt) && Quiet(made) && Mentions(method, rebuilt) == 2 && item.Type?.Key == made.Type?.Key;
    }

    private static readonly bool NoRebuiltItems = Environment.GetEnvironmentVariable("REWIND_NO_LIST_ADD_REBUILT") != null;

    /// <summary>The test "the items have room for one more": count &lt; items.Length, unsigned (or its opposite).</summary>
    private static bool TestsRoom(HExpr condition, HVar? items, HExpr? count, bool roomWhenTrue)
    {
        if (items == null || count == null || condition is not HCompare compare) return false;
        HExpr left = Strip(compare.Left), right = Strip(compare.Right);
        bool LengthOf(HExpr e) => e is HArrayLength { Array: HLocal { Variable: var v } } && ReferenceEquals(v, items);
        bool Count(HExpr e) => HirCleanup.Same(e, count);
        // room: count <u length, length >u count; no room: length <=u count, count >=u length.
        bool room = (compare.Op == HCompareOp.LtUn && Count(left) && LengthOf(right)) || (compare.Op == HCompareOp.GtUn && LengthOf(left) && Count(right));
        bool noRoom = (compare.Op == HCompareOp.LeUn && LengthOf(left) && Count(right)) || (compare.Op == HCompareOp.GeUn && Count(left) && LengthOf(right));
        return roomWhenTrue ? room : noRoom;
    }

    /// <summary>A value that is the same wherever it is read in the block: a local, an argument, a constant.</summary>
    private static bool Settled(HExpr e) => e is HLocal or HArg or HConst;

    /// <summary>Computing it calls nothing and makes no object (the Add moves past it).</summary>
    internal static bool Quiet(HExpr e)
    {
        bool quiet = true;
        FinallyFolding.Visit(e, x =>
        {
            if (x is HCall or HOpaque || x is HNewObject { Type: { IsValueType: false } }) quiet = false;
        });
        return quiet;
    }

    internal static bool MentionsExpr(HExpr e, HExpr list)
    {
        bool found = false;
        FinallyFolding.Visit(e, x => { if (!found && HirCleanup.Same(x, list)) found = true; });
        return found;
    }

    /// <summary>How often the variable is named in the method.</summary>
    private static int Mentions(HMethod method, HVar v)
    {
        int n = 0;
        foreach (HBlock block in method.Blocks)
            foreach (HStmt s in block.Statements)
                FinallyFolding.Visit(s, x => { if (x is HLocal { Variable: var l } && ReferenceEquals(l, v)) n++; });
        return n;
    }
}
