using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Model;
using Rewind.Analysis.Runtime;

namespace Rewind.Analysis.Recover;

/// <summary>
/// Fully shared generic code (Unity 2022.2 and later): one body IL2CPP compiles for every type argument a
/// generic method may be given, a struct of any size included. What it needs to know of a type argument T it
/// reads from T's runtime class at run time - how many bytes a T takes, whether T is a value type - and a T lives
/// in memory of that many bytes: a T handed over is the address of one (or, where T is a reference type, the
/// reference), a T given back is copied to where a pointer after the arguments says, a T in an array is reached
/// by the index times that size, and a T is moved from one place to another with memcpy. Read back that way,
/// each copy of sizeof(T) bytes from one T to another is "a = b", and the body is the generic method's own.
/// </summary>
public sealed partial class HirBuilder
{
    private static readonly bool NoSharedGenerics = Environment.GetEnvironmentVariable("REWIND_NO_SHARED_GENERICS") != null;
    private static readonly bool NoLazyContexts = Environment.GetEnvironmentVariable("REWIND_NO_LAZY_CONTEXTS") != null;

    /// <summary>
    /// A merge of reads of one method's generic context ("method-&gt;rgctx_data", read before the runtime was asked to
    /// make it and again after): that context. Told by shape - each way in reads the same word of the same
    /// MethodInfo* - and by what that word is.
    /// </summary>
    private SRgctx? SameContextRead(Node phi)
    {
        Node? holder = null;
        long at = 0;
        foreach (Node input in phi.In)
        {
            if (ReferenceEquals(input, phi)) continue;
            if (input is not { Op: Op.Load, In: [{ Op: Op.Add } address] } || !address.In[1].IsConst) return null;
            if (holder == null)
            {
                holder = address.In[0];
                at = IrBuilder.SImm(address.In[1]);
            }
            else if (!ReferenceEquals(holder, address.In[0]) || at != IrBuilder.SImm(address.In[1])) return null;
        }
        // (Only reads of the method's own MethodInfo*, bound before anything is built: nothing else is looked at.)
        if (holder == null || !_sem.TryGetValue(holder, out Sem? bound) || bound is not SMethod) return null;
        return Peek(phi.In[0]) as SRgctx;
    }

    // (The rules below look at a value only where its shape says it may be one of these: what a value is, worked out
    // out of turn, would be kept as what it was taken for then.)

    private static Node Unwidened(Node n)
    {
        for (int depth = 0; depth < 4 && n.Op is Op.ZExt or Op.SExt; depth++) n = n.In[0];
        return n;
    }

    /// <summary>A read of the word <paramref name="offset"/> bytes into something ("p->field"), by shape.</summary>
    private static bool LoadAt(Node n, long offset) => n is { Op: Op.Load, In: [{ Op: Op.Add } a] } && a.In[1].IsConst && IrBuilder.SImm(a.In[1]) == offset;

    /// <summary>By shape: a read of a class's stack_slot_size (see SSizeOf).</summary>
    private bool SizeRead(Node n) => _p.Klass.StackSlotSize >= 0 && LoadAt(Unwidened(n), _p.Klass.StackSlotSize);

    /// <summary>By shape: the stack pointer after room was taken off it (see AllocaType), or an address from there.</summary>
    private static bool AllocaShaped(Node n)
    {
        for (int depth = 0; depth < 8; depth++)
        {
            if (n.Op == Op.Sub) return n.In[1] is { Op: Op.And } mask && mask.In[1].IsConst;
            if (n.Op != Op.Add || !n.In[1].IsConst) return false;
            n = n.In[0];
        }
        return false;
    }

    /// <summary>By shape: a field record read from a class's array of them, or one further on (see SClassField).</summary>
    private bool FieldRecordShaped(Node n)
    {
        for (int depth = 0; depth < 8; depth++)
        {
            if (LoadAt(n, _p.Klass.Fields)) return true;
            if (n.Op != Op.Add || !n.In[1].IsConst) return false;
            n = n.In[0];
        }
        return false;
    }

    /// <summary>The type whose size a value is (see SSizeOf), through the widening the code does to use it.</summary>
    private TypeSig? SharedSizeOf(Node n)
    {
        n = Unwidened(n);
        if (!LoadAt(n, _p.Klass.StackSlotSize) && !LoadAt(n, _p.Klass.ElementSize)) return null;
        return Peek(n) is SSizeOf size ? size.Type : null;
    }

    /// <summary>
    /// "is T a value type ? the argument : the address of where the argument was put": the address of a T handed
    /// over the fully shared way (see SSharedArg) - the argument's own.
    /// </summary>
    private Sem? SharedArgumentSelect(Node n)
    {
        Node test0 = n.In[0];
        if (test0.Op is not (Op.CmpLtS or Op.CmpLeS) || !(LoadAt(test0.In[0], _p.Klass.ByvalArg + _ptr) || LoadAt(test0.In[1], _p.Klass.ByvalArg + _ptr))) return null;
        if (Peek(test0) is not SIsValueType test) return null;
        Node asAddress = test.Wanted ? n.In[1] : n.In[2], stored = test.Wanted ? n.In[2] : n.In[1];
        if (Peek(asAddress) is not SSharedArg argument || argument.Type.Key != test.Type.Key) return null;
        // (Where the argument was put: a stack slot of the function's own, or of its caller's home area.)
        if (!IsFrameAddress(stored, out _) && !IsHomeAddress(stored)) return null;
        return new SRef(argument.Argument, argument.Type);
    }

    /// <summary>An address in the caller's home area for the register arguments (x64: just above the return address).</summary>
    private bool IsHomeAddress(Node n)
    {
        if (!_fn.Params.TryGetValue(_fn.Regs.StackPointer, out Node? sp0)) return false;
        return n.Op == Op.Add && ReferenceEquals(n.In[0], sp0) && n.In[1].IsConst && IrBuilder.SImm(n.In[1]) is >= 8 and < 40;
    }

    /// <summary>
    /// The index of an element of an array of T reached with T's size as read at run time: "data + i * sizeof(T)",
    /// the product one term of the address. Null when the address is not that.
    /// </summary>
    private Node? SharedElementIndex(AddressParts a, TypeSig elementType)
    {
        if (a.Index is not { Op: Op.Mul } product || a.Scale != 1) return null;
        for (int side = 0; side < 2; side++)
            if (SharedSizeOf(product.In[side]) is { } sized && sized.Key == elementType.Key)
                return product.In[1 - side];
        return null;
    }

    // ---- stack memory made at run time ------------------------------------------------------------------------

    /// <summary>
    /// The type of which one value's room is taken off the stack pointer: "(sizeof(T) + 15) &amp; -16" (x64 guards
    /// the addition against overflow with a conditional move; AArch64 masks to 33 bits). Null otherwise.
    /// </summary>
    private TypeSig? AllocaType(Node amount)
    {
        if (amount.Op != Op.And || !amount.In[1].IsConst) return null;
        ulong mask = amount.In[1].UImm, high = mask >> 4;
        if ((mask & 0xF) != 0 || high == 0 || ((high + 1) & high) != 0) return null;
        return RoundedSize(amount.In[0], 0);
    }

    private TypeSig? RoundedSize(Node n, int depth)
    {
        if (depth > 4) return null;
        if (n.Op == Op.Add && n.In[1].IsConstValue(15)) return SharedSizeOf(n.In[0]);
        if (n.Op is not (Op.Phi or Op.Select)) return null;
        TypeSig? found = null;
        for (int i = n.Op == Op.Select ? 1 : 0; i < n.In.Length; i++)
        {
            if (n.In[i].IsConst) continue; // (the overflow guard's value)
            if (RoundedSize(n.In[i], depth + 1) is not { } t || (found != null && found.Key != t.Key)) return null;
            found = t;
        }
        return found;
    }

    /// <summary>
    /// A merge of "sizeof(T) + 15" with the constant the overflow guard puts in its place, used only to round the
    /// room taken off the stack pointer (see AllocaType). Told by its shape alone, before anything is built: the
    /// size read from a class at stack_slot_size, and the uses.
    /// </summary>
    private bool AllocaRounding(Node phi)
    {
        if (_p.Klass.StackSlotSize < 0) return false;
        bool sized = false;
        foreach (Node input in phi.In)
        {
            if (input.IsConst) continue;
            if (input.Op != Op.Add || !input.In[1].IsConstValue(15)) return false;
            Node size = input.In[0];
            while (size.Op is Op.ZExt or Op.SExt) size = size.In[0];
            if (size is not { Op: Op.Load, In: [{ Op: Op.Add } at] } || !at.In[1].IsConstValue(_p.Klass.StackSlotSize)) return false;
            sized = true;
        }
        if (!sized || !_uses.TryGetValue(phi, out List<Node>? users) || users.Count == 0) return false;
        foreach (Node rounded in users)
        {
            if (rounded.Op != Op.And || !rounded.In[1].IsConst || !_uses.TryGetValue(rounded, out List<Node>? subtracted)) return false;
            foreach (Node user in subtracted)
                if (user.Op != Op.Sub || !ReferenceEquals(user.In[1], rounded))
                    return false;
        }
        return true;
    }

    /// <summary>"stack pointer - room for a T" (see AllocaType): the new stack pointer.</summary>
    private Sem? AllocaSem(Node n)
    {
        if (n.Op != Op.Sub || AllocaType(n.In[1]) is not { } type) return null;
        Node from = n.In[0];
        bool stack = IsFrameAddress(from, out _) || Peek(from) is SFrame or SAlloca;
        return stack ? new SAlloca(type, n, 0) : null;
    }

    private readonly Dictionary<(Node At, long Offset), HVar> _allocaLocals = [];
    private readonly Dictionary<(Node At, long Offset), Node> _allocaCells = [];

    /// <summary>The T kept in stack memory made for it at run time: a local of its own.</summary>
    private HLocal AllocaLocal(SAlloca at)
    {
        if (!_allocaLocals.TryGetValue((at.At, at.Offset), out HVar? local)) _allocaLocals[(at.At, at.Offset)] = local = _h.NewLocal(at.Type, "s");
        return new HLocal(local) { Type = at.Type };
    }

    /// <summary>
    /// A store of eight bytes or fewer into stack memory below a run-time allocation - the arguments for a call
    /// that go on the stack, which the stack pointer moved away from where the frame keeps them: kept to be read
    /// back by the call (see AllocaLoad). True when the store was that.
    /// </summary>
    private bool AllocaStore(Node store)
    {
        if (!AllocaShaped(store.In[0]) || Eval(store.In[0]) is not SAlloca cell) return false;
        _allocaCells[(cell.At, cell.Offset)] = store.In[1];
        return true;
    }

    /// <summary>What a store put into stack memory below a run-time allocation (see AllocaStore); null when the address is not such.</summary>
    private Sem? AllocaLoad(Node load)
    {
        if (!AllocaShaped(load.In[0]) || Eval(load.In[0]) is not SAlloca cell) return null;
        return _allocaCells.TryGetValue((cell.At, cell.Offset), out Node? stored) ? Eval(stored) : SJunk.Instance;
    }

    /// <summary>The T a pointer points at, in fully shared code: an argument's, the returned value's, an array element.</summary>
    private HExpr? SharedLocation(Node pointer, TypeSig type)
    {
        switch (Eval(pointer))
        {
            case SRef r when r.Type.Key == type.Key:
                return r.Location;
            case SAlloca room when room.Type.Key == type.Key:
                return AllocaLocal(room);
            case SVal:
            case SNewObject:
            {
                AddressParts a = Decompose(pointer);
                if (a.BaseSem is not SVal { Expr: var array, Type: SzArraySig arrayType } || arrayType.ElementType.Key != type.Key) return null;
                int dataOffset = _header + 2 * _ptr;
                if (a.Offset != dataOffset || SharedElementIndex(a, type) is not { } index) return null;
                return new HElement { Array = array, Index = IndexValue(index, 0), Type = type };
            }
        }
        return null;
    }

    /// <summary>
    /// memcpy and memset of sizeof(T) bytes, T a type argument of fully shared code: "to = from" and "to =
    /// default(T)". False when the sides are not places of that T.
    /// </summary>
    private bool TryEmitSharedBlockOp(HelperKind kind, Node to, Node? from, Node size, ulong address)
    {
        if (SharedSizeOf(size) is not { } type || from == null) return false;
        HExpr? target = SharedLocation(to, type);
        if (target == null) return false;
        if (kind == HelperKind.Memset)
        {
            if (!from.IsConstValue(0)) return false;
            Emit(new HAssign(target, new HTypeExpr(HTypeOp.Default, type, null) { Type = type }), address);
            return true;
        }
        HExpr? source = SharedLocation(from, type);
        if (source == null) return false;
        Emit(new HAssign(target, source), address);
        return true;
    }

    // ---- fields whose place depends on a type argument ----------------------------------------------------------

    /// <summary>
    /// The field of an object that a field record names (see SClassField): what fully shared code asks the runtime
    /// for the address of. Null when the record is not known, or the field is a static one.
    /// </summary>
    private HField? SharedField(Node obj, Node record)
    {
        if (Eval(record) is not SClassField named) return null;
        FieldDef field = named.Owner.Definition!.Fields[named.Index];
        if (field.IsStatic) return null;
        TypeSig type = _m.Sigs.Substitute(field.Type, named.Owner is GenericInstSig g ? g.Arguments : [], []);
        HExpr owner = Eval(obj) is SRef r && r.Type.Key == named.Owner.Key ? r.Location : Value(obj);
        return new HField { Object = owner, Field = field, DeclaringType = named.Owner, Type = type };
    }

    /// <summary>"typeof(T).IsValueType", or its negation: how fully shared code tells structs from references.</summary>
    private HExpr? IsValueTypeTest(SIsValueType test)
    {
        TypeDef? typeClass = _m.FindType("System.Type");
        MethodDef? fromHandle = typeClass?.Methods.FirstOrDefault(m => m.Name == "GetTypeFromHandle" && m.IsStatic && m.Parameters.Length == 1);
        MethodDef? isValueType = typeClass?.Methods.FirstOrDefault(m => m.Name == "get_IsValueType" && !m.IsStatic && m.Parameters.Length == 0);
        if (fromHandle == null || isValueType == null) return null;
        var token = new HTypeExpr(HTypeOp.TypeToken, test.Type, null) { Type = fromHandle.Parameters[0].Type };
        var type = new HCall { Method = fromHandle, Arguments = [token], Type = typeClass!.Sig };
        HExpr asked = new HCall { Method = isValueType, This = type, Virtual = true, Arguments = [], Type = _bool };
        return test.Wanted ? asked : new HUnary(HUnaryOp.LogicalNot, asked) { Type = _bool };
    }
}
