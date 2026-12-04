using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

/// <summary>The bounds of a multi-dimensional array (Il2CppArray.bounds): for each dimension its length and lower bound.</summary>
internal sealed class SArrayBounds(HExpr array, ArraySig type) : Sem
{
    public HExpr Array = array;
    public ArraySig Type = type;
}

/// <summary>
/// Multi-dimensional arrays ("T[,]"). IL2CPP makes one with GenArrayNew(class, lengths), the lengths written to a
/// small array on the stack first. Its elements follow the array's header like a one-dimensional array's, row
/// after row; the header's "bounds" points at one { length, lower bound } pair per dimension. Generated code
/// reaches element [i, j] (GetAt, SetAt, GetAddressAt) as items[i * bounds[1].length + j] after checking each
/// index against its dimension's length - and [i, j, k] as items[(i * bounds[1].length + j) * bounds[2].length + k].
/// Written in IL, they are the runtime's own methods of the array type: the constructor taking the lengths, and
/// Address taking the indexes (whose element "arr[i, j]" is read and written through).
/// </summary>
public sealed partial class HirBuilder
{
    private static readonly bool NoMdArrays = Environment.GetEnvironmentVariable("REWIND_NO_MD_ARRAYS") != null;
    private static readonly bool NoMdAddressSteps = Environment.GetEnvironmentVariable("REWIND_NO_MD_ADDRESS_STEPS") != null;
    private static readonly bool NoLikeTerms = Environment.GetEnvironmentVariable("REWIND_NO_LIKE_TERMS") != null;

    private sealed record PArrayBounds(HExpr Array, ArraySig Type) : Place;

    /// <summary>The address being resolved, while ResolvePlace has it (the index expressions are read from it).</summary>
    private Node? _placeAddress;

    /// <summary>An instance method of System.Array.</summary>
    private MethodDef? ArrayMember(string name, int parameters) =>
        _m.FindType("System.Array")?.Methods.FirstOrDefault(m => m.Name == name && !m.IsStatic && m.Parameters.Length == parameters);

    /// <summary>A multi-dimensional array's header and elements.</summary>
    private Place MdArrayPlace(AddressParts a, HExpr array, ArraySig type, int size)
    {
        bool plain = a.Index == null && a.Scale >= 0;
        if (plain && a.Offset == 0) return new PObjKlass(a.Base!);
        int boundsOffset = _header, lengthOffset = _header + _ptr, dataOffset = _header + 2 * _ptr;
        if (plain && a.Offset == boundsOffset && size == _ptr) return new PArrayBounds(array, type);
        if (plain && a.Offset == lengthOffset && size is 4 or 8 && ArrayMember("get_Length", 0) is { } getLength)
        {
            HExpr length = new HCall { Method = getLength, This = array, Arguments = [], Type = _int };
            return new PChosenValue(size == 8 ? new HConv(HConvKind.I8, length) { Type = _long } : length);
        }
        // (What is read or written is an element: the constant of the address may be below the elements, an index's
        // "- 1" taken into it. An address only computed may be a step of the arithmetic, not yet an element's.)
        // (A constant address past the header is an element too: the first ones, "arr[0, 0]".)
        if ((size > 0 ? !plain || (!NoLikeTerms && a.Offset >= dataOffset) : a.Offset >= dataOffset) && _placeAddress != null &&
            MdElementPlace(_placeAddress, a.Base!, array, type, size) is { } element)
            return element;
        // A step of the arithmetic only ("array + index * size", the header still to be added), every use of which
        // adds a constant to it: the accesses made through those name the element; the step itself is nothing.
        if (size < 0 && !NoMdAddressSteps && _placeAddress != null && a.Offset < dataOffset && _uses.TryGetValue(_placeAddress, out List<Node>? steps) && steps.Count != 0 &&
            steps.All(u => u.Op == Op.Add && u.In.Length == 2 && (u.In[0].IsConst || u.In[1].IsConst)))
            return new PInternal("element address step");
        return new PUnknown($"element of {type.DisplayName} not recovered");
    }

    /// <summary>A dimension's length (as the eight-byte number it is kept as) or lower bound.</summary>
    private Place ArrayBoundPlace(SArrayBounds bounds, long offset, int size)
    {
        int stride = 2 * _ptr;
        int dimension = (int)(offset / stride), within = (int)(offset % stride);
        var index = new HConst(dimension, _int);
        if (within == 0 && size == _ptr && ArrayMember("GetLength", 1) is { } getLength)
        {
            HExpr length = new HCall { Method = getLength, This = bounds.Array, Arguments = [index], Type = _int };
            return new PChosenValue(_ptr == 8 ? new HConv(HConvKind.I8, length) { Type = _long } : length);
        }
        if (within == _ptr && size == 4 && ArrayMember("GetLowerBound", 1) is { } getLowerBound)
            return new PChosenValue(new HCall { Method = getLowerBound, This = bounds.Array, Arguments = [index], Type = _int });
        return new PUnknown($"part of the bounds of a {bounds.Type.DisplayName}");
    }

    /// <summary>
    /// Element [i, j, ...] of a multi-dimensional array, from the address computed for it: written out as a sum of
    /// products, every product but the array itself is a whole number of elements, and the dimensions' lengths it
    /// is multiplied by say which index it belongs to (the index of dimension d is multiplied by the lengths of
    /// all dimensions after d). Null where the address is not of that form.
    /// </summary>
    private Place? MdElementPlace(Node address, Node arrayNode, HExpr array, ArraySig type, int size)
    {
        var (elementSize, _, known) = _p.Layouts.SizeOf(type.ElementType);
        if (!known || elementSize <= 0) return null;
        if (Polynomial(address, 0) is not { } terms) return null;
        // (Like terms together: "(len + 2) + (len + 2)" is twice the length, not the length twice - each alone is
        // no whole number of elements.)
        if (!NoLikeTerms)
            terms = terms.GroupBy(t => string.Join(",", t.Atoms.Select(a => a.Id).OrderBy(id => id)))
                .Select(g => (g.Sum(t => t.Factor), g.First().Atoms)).Where(t => t.Item1 != 0 || t.Atoms.Count == 0).ToList();
        long constant = 0;
        bool sawArray = false;
        var scaled = new List<(long Factor, List<Node> Atoms)>();
        foreach (var (factor, atoms) in terms)
        {
            if (atoms.Count == 0)
            {
                constant += factor;
                continue;
            }
            if (atoms.Count == 1 && ReferenceEquals(atoms[0], arrayNode))
            {
                if (factor != 1 || sawArray) return null;
                sawArray = true;
                continue;
            }
            if (factor % elementSize != 0) return null;
            scaled.Add((factor / elementSize, atoms));
        }
        if (!sawArray) return null;
        long whole = Math.DivRem(constant - (_header + 2 * _ptr), elementSize, out long inside);
        if (inside < 0)
        {
            inside += elementSize;
            whole--;
        }
        if (whole != 0) scaled.Add((whole, []));
        int rank = type.Rank;
        var perDimension = new List<(long Factor, List<Node> Atoms)>[rank];
        for (int d = 0; d < rank; d++) perDimension[d] = [];
        foreach (var (factor, atoms) in scaled)
        {
            var lengths = new List<int>();
            var others = new List<Node>();
            foreach (Node atom in atoms)
            {
                if (DimensionLengthOf(atom, arrayNode, array, rank, 0) is int d) lengths.Add(d);
                else others.Add(atom);
            }
            lengths.Sort();
            int dimension = rank - 1 - lengths.Count;
            if (dimension < 0) return null;
            for (int t = 0; t < lengths.Count; t++)
                if (lengths[t] != dimension + 1 + t) return null;
            perDimension[dimension].Add((factor, others));
        }
        var indexes = new HExpr[rank];
        for (int d = 0; d < rank; d++) indexes[d] = IndexSum(perDimension[d]);
        if (ArrayMethods.For(_m, type, ArrayMethods.Address) is not { } addressOf) return null;
        var reference = new HCall { Method = addressOf, This = array, Arguments = indexes, DeclaringType = type, Type = _m.Sigs.ByRef(type.ElementType) };
        var element = new HDeref(reference) { Type = type.ElementType };
        bool isStruct = IsStructType(type.ElementType);
        if (inside == 0 && (!isStruct || size < 0 || size == elementSize)) return new PLocation(element, type.ElementType);
        if (isStruct) return FieldPlace(element, type.ElementType, (int)inside, size);
        return null;
    }

    /// <summary>
    /// A 64-bit address or index computation as a sum of products: (factor, the values multiplied). Only full-width
    /// arithmetic is taken apart (a narrower sum may wrap before it is widened); null when it grows too large.
    /// </summary>
    private static List<(long Factor, List<Node> Atoms)>? Polynomial(Node n, int depth)
    {
        if (depth > 16) return null;
        if (n.IsConst) return [(IrBuilder.SImm(n), [])];
        bool wide = n.Type == VT.I64;
        List<(long, List<Node>)>? result = null;
        switch (n.Op)
        {
            case Op.Add when wide:
            case Op.Sub when wide:
            {
                if (Polynomial(n.In[0], depth + 1) is not { } left || Polynomial(n.In[1], depth + 1) is not { } right) return null;
                result = [.. left];
                foreach (var (factor, atoms) in right) result.Add((n.Op == Op.Sub ? -factor : factor, atoms));
                break;
            }
            case Op.Mul when wide:
            {
                if (Polynomial(n.In[0], depth + 1) is not { } left || Polynomial(n.In[1], depth + 1) is not { } right) return null;
                if (left.Count * right.Count > 32) return null;
                result = [];
                foreach (var (f1, a1) in left)
                    foreach (var (f2, a2) in right)
                        result.Add((f1 * f2, [.. a1, .. a2]));
                break;
            }
            case Op.Shl when wide && n.In[1].IsConst && n.In[1].UImm < 32:
            {
                if (Polynomial(n.In[0], depth + 1) is not { } shifted) return null;
                long by = 1L << (int)n.In[1].UImm;
                result = [.. shifted.Select(t => (t.Item1 * by, t.Item2))];
                break;
            }
            default:
                return [(1, [n])];
        }
        return result.Count > 32 ? null : result;
    }

    /// <summary>The dimension whose length a value is (bounds[d].length of the array), or null.</summary>
    private int? DimensionLengthOf(Node n, Node arrayNode, HExpr array, int rank, int depth)
    {
        // The length read before (ahead of a loop, say) and kept: its value says which it is - or the length cut to
        // an int and widened again, which is the same number.
        if (depth < 4 && n.Op is Op.SExt or Op.ZExt && n.In[0] is { Op: Op.Trunc, Type: VT.I32 } cut && cut.In[0].Type == VT.I64)
            return DimensionLengthOf(cut.In[0], arrayNode, array, rank, depth + 1);
        if (BoundsLoadOf(n, arrayNode, rank) is int read) return read;
        if (Peek(n) is SVal { Expr: var known })
        {
            if (known is HConv { Kind: HConvKind.I8, Operand: var narrow }) known = narrow;
            if (known is HCall { Method.Name: "GetLength", This: { } of, Arguments: [HConst { Value: int dimension }] } && dimension >= 0 && dimension < rank &&
                ArrayMember("GetLength", 1) is { } getLength && ReferenceEquals(((HCall)known).Method, getLength) && HirCleanup.Same(of, array))
                return dimension;
        }
        return null;
    }

    /// <summary>A read of bounds[d].length of the array (the address computed from the array's bounds pointer), or null.</summary>
    private int? BoundsLoadOf(Node n, Node arrayNode, int rank)
    {
        if (n.Op != Op.Load || n.Type != VT.I64) return null;
        Node at = n.In[0];
        long offset = 0;
        if (at.Op == Op.Add && at.In[1].IsConst)
        {
            offset = IrBuilder.SImm(at.In[1]);
            at = at.In[0];
        }
        int stride = 2 * _ptr;
        if (offset < 0 || offset % stride != 0 || offset / stride >= rank) return null;
        if (at.Op != Op.Load || at.Type != VT.I64 || at.In[0] is not { Op: Op.Add } bounds || !bounds.In[1].IsConstValue(_header) ||
            !SameObject(bounds.In[0], arrayNode))
            return null;
        return (int)(offset / stride);
    }

    /// <summary>Two values that are the same object: the same node, or the same variable or argument read.</summary>
    private bool SameObject(Node a, Node b)
    {
        if (ReferenceEquals(a, b)) return true;
        return (Peek(a), Peek(b)) switch
        {
            (SVal { Expr: HLocal x }, SVal { Expr: HLocal y }) => ReferenceEquals(x.Variable, y.Variable),
            (SVal { Expr: HArg x }, SVal { Expr: HArg y }) => x.Index == y.Index,
            _ => false,
        };
    }

    /// <summary>One index: the sum of its products (an int each - the generated code widened the int index).</summary>
    private HExpr IndexSum(List<(long Factor, List<Node> Atoms)> terms)
    {
        HExpr? sum = null;
        foreach (var (factor, atoms) in terms)
        {
            HExpr? product = null;
            foreach (Node atom in atoms)
            {
                HExpr value = atom.Op is Op.SExt or Op.ZExt && atom.In[0].Type == VT.I32 ? IntValue(atom.In[0])
                    : new HConv(HConvKind.I4, IntValue(atom)) { Type = _int };
                product = product == null ? value : new HBinary(HBinaryOp.Mul, product, value) { Type = _int };
            }
            HExpr term = product == null ? new HConst((int)factor, _int)
                : factor == 1 ? product
                : new HBinary(HBinaryOp.Mul, product, new HConst((int)factor, _int)) { Type = _int };
            sum = sum == null ? term : new HBinary(HBinaryOp.Add, sum, term) { Type = _int };
        }
        return sum ?? new HConst(0, _int);
    }

    /// <summary>
    /// The lengths handed to GenArrayNew: the values stored to the stack array whose address it is given, last
    /// stored before the call (in its block or the blocks that alone lead to it). Null where one is not found.
    /// </summary>
    private Node[]? DimensionValues(Node call, int at, int rank)
    {
        var found = new Node?[rank];
        Block? block = call.Block;
        int before = block?.Nodes.IndexOf(call) ?? -1;
        for (int hops = 0; block != null && before >= 0 && hops < 6; hops++)
        {
            for (int i = before - 1; i >= 0; i--)
            {
                Node n = block.Nodes[i];
                if (n.Dead || n.Op != Op.Store || !IsFrameAddress(n.In[0], out int to)) continue;
                int bytes = n.In[1].Type.Bytes();
                if (to + bytes <= at || to >= at + 8 * rank) continue;
                if ((to - at) % 8 != 0 || bytes != 8) return null; // (written in pieces: not read here)
                found[(to - at) / 8] ??= n.In[1];
            }
            if (found.All(f => f != null)) return found!;
            if (block.Preds.Count != 1) return null;
            block = block.Preds[0];
            before = block.Nodes.Count;
        }
        return null;
    }

    /// <summary>One length handed to GenArrayNew: the int the generated code widened.</summary>
    private HExpr LengthArgument(Node length)
    {
        if (length.Op is Op.SExt or Op.ZExt && length.In[0].Type == VT.I32) return IntValue(length.In[0]);
        if (length.IsConst && IrBuilder.SImm(length) is >= int.MinValue and <= int.MaxValue) return new HConst((int)IrBuilder.SImm(length), _int);
        return new HConv(HConvKind.I4, IntValue(length)) { Type = _int };
    }
}
