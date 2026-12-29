using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.IL;
using ICSharpCode.Decompiler.Semantics;
using ICSharpCode.Decompiler.TypeSystem;

namespace Rewind.Output;

/// <summary>
/// Makes one expression again of what a field initializer was compiled to, statement by statement.
///
/// "public List&lt;Entry&gt; items = new List&lt;Entry&gt; { new Entry { label = "1" } };" runs at the start of the
/// constructor, before the base class's constructor: a list is made, a struct is filled member by member and
/// added, the list is stored. Read back, that is a run of statements with locals in it - which no initializer can
/// be, so the stores stay in front of the base class's constructor call, where C# allows nothing. The statements
/// before that call are put together here, in the order they run in:
///
/// - a field of the class that is a struct, filled member by member: "f = new S { a = x, b = y }" (the object is
///   new, so the field held nothing before);
/// - a local struct filled member by member and then handed on whole in the statement right after: that
///   statement with "new S { a = x, b = y }" in the local's place;
/// - a local array made with a constant length and filled element by element, then stored: the array with its
///   elements written out;
/// - a local object made, filled by calls of its Add method or by stores to its members, and then stored: the
///   object with a collection or object initializer.
///
/// What each piece computes is evaluated in the order it was; a piece is only put together where nothing else
/// stands between its statements. ConstructorInitializers then moves what has become "field = expression" to the
/// field's declaration, as it does for the plain ones.
/// </summary>
internal static class InitializerExpressions
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_INITIALIZER_EXPRESSIONS") != null;

    /// <summary>Puts the statements before the explicit constructor call of a constructor together; how many expressions were made.</summary>
    public static int Fold(ConstructorDeclaration constructor, TypeDeclaration type, Func<Statement, bool> isExplicitCall)
    {
        if (Disabled || constructor.Body is not { } body) return 0;
        int made = 0;
        ITypeDefinition? own = (constructor.GetSymbol() as IMethod)?.DeclaringTypeDefinition;
        // Each pass looks at the statements as the one before left them.
        for (int pass = 0; pass < 4; pass++)
        {
            List<Statement> region = Region(body, isExplicitCall);
            if (region.Count == 0) return made;
            made += pass switch
            {
                0 => StructFields(constructor, type, region),
                1 => StructLocals(body, region, own),
                2 => ArrayLocals(body, region, own),
                _ => ObjectLocals(body, region),
            };
        }
        return made;
    }

    /// <summary>The statements before the explicit constructor call (none where there is no such call).</summary>
    private static List<Statement> Region(BlockStatement body, Func<Statement, bool> isExplicitCall)
    {
        var region = new List<Statement>();
        foreach (Statement s in body.Statements)
        {
            if (isExplicitCall(s)) return region;
            region.Add(s);
        }
        return [];
    }

    private static bool IsNamed(AstNode node, string name) => node is IdentifierExpression { Identifier: var id } && id == name;

    private static bool Mentions(AstNode node, string name) => node.DescendantsAndSelf.OfType<IdentifierExpression>().Any(id => id.Identifier == name);

    /// <summary>Set on a value that need not be written: see Settle.</summary>
    private sealed class LeftOut
    {
        public static readonly LeftOut Mark = new();
    }

    /// <summary>
    /// Zero stored into a field of a struct that code of this class cannot name - a private one: the constructor
    /// of the struct was pasted in, and clears what it does not set. "new S { ... }" starts out as zero, so the
    /// store says nothing, and written out it would not compile.
    /// </summary>
    private static void Settle(MemberReferenceExpression place, Expression value, ITypeDefinition? own)
    {
        if (own == null || !Zero(value) || place.GetResolveResult() is not MemberResolveResult { Member: IField { DeclaringTypeDefinition: { } holder } field }) return;
        bool named = field.Accessibility switch
        {
            Accessibility.Private => Inside(own, holder),
            Accessibility.Internal or Accessibility.ProtectedAndInternal => Equals(holder.ParentModule, own.ParentModule),
            _ => true,
        };
        if (!named) value.AddAnnotation(LeftOut.Mark);

        static bool Inside(ITypeDefinition type, ITypeDefinition outer)
        {
            for (ITypeDefinition? t = type; t != null; t = t.DeclaringTypeDefinition)
                if (t.Equals(outer)) return true;
            return false;
        }
    }

    /// <summary>A literal that is all zero bits (not -0f), or null, or default.</summary>
    private static bool Zero(Expression value) => value switch
    {
        NullReferenceExpression or DefaultValueExpression => true,
        PrimitiveExpression { Value: false or (int)0 or 0u or 0L or 0UL or (short)0 or (ushort)0 or (byte)0 or (sbyte)0 or '\0' } => true,
        PrimitiveExpression { Value: float f } => BitConverter.SingleToInt32Bits(f) == 0,
        PrimitiveExpression { Value: double d } => BitConverter.DoubleToInt64Bits(d) == 0,
        CastExpression cast => cast.GetResolveResult() is ConversionResolveResult { Conversion.IsUserDefined: false } && cast.Expression is PrimitiveExpression && Zero(cast.Expression),
        _ => false,
    };

    /// <summary>"x.member = value;" for a given x: the member and the value.</summary>
    private static (string Member, Expression Value)? MemberStore(Statement statement, Func<Expression, bool> isTarget, ITypeDefinition? own = null)
    {
        if (statement is not ExpressionStatement { Expression: AssignmentExpression { Operator: AssignmentOperatorType.Assign, Left: MemberReferenceExpression { Target: var target, MemberName: var member } left, Right: var value } }) return null;
        if (!isTarget(target) || left.TypeArguments.Count != 0) return null;
        Settle(left, value, own);
        return (member, value);
    }

    private static bool IsStruct(IType? type) => type is { Kind: TypeKind.Struct } && type.GetDefinition()?.KnownTypeCode is null or KnownTypeCode.None;

    /// <summary>"new T { a = x, b = y }" from members and their values (the values are taken out of where they stood).</summary>
    private static Expression Filled(AstType type, IEnumerable<(string Member, Expression Value)> members)
    {
        var initializer = new ArrayInitializerExpression();
        foreach (var (member, value) in members)
        {
            if (value.Annotation<LeftOut>() != null) continue;
            if (value.Parent != null) value.Remove();
            initializer.Elements.Add(new NamedExpression(member, value));
        }
        if (initializer.Elements.Count == 0) return new DefaultValueExpression(type);
        return new ObjectCreateExpression(type) { Initializer = initializer };
    }

    // ---- a struct field of the class, filled member by member ---------------------------------------------------

    private static int StructFields(ConstructorDeclaration constructor, TypeDeclaration type, List<Statement> region)
    {
        if (constructor.GetSymbol() is not IMethod { DeclaringTypeDefinition: { } own }) return 0;
        // The field a store's target names on the object itself, when it is a struct field of this class.
        IField? FieldOf(Expression target) =>
            target is IdentifierExpression or MemberReferenceExpression { Target: ThisReferenceExpression } &&
            target.GetResolveResult() is MemberResolveResult { Member: IField { IsStatic: false } field } && field.DeclaringTypeDefinition?.Equals(own) == true && IsStruct(field.Type)
                ? field : null;

        int made = 0;
        for (int i = 0; i < region.Count; i++)
        {
            IField? field = null;
            if (MemberStore(region[i], t => (field = FieldOf(t)) != null) == null || field == null) continue;
            string name = field.Name;
            bool Same(Expression t) => FieldOf(t) is { } f && f.Name == name;
            // The run of stores into this field, each member once.
            var members = new List<(string Member, Expression Value)>();
            int end = i;
            for (; end < region.Count && MemberStore(region[end], Same, own) is var (member, value); end++)
            {
                if (members.Any(m => m.Member == member) || Names(value, name)) break;
                members.Add((member, value));
            }
            int length = members.Count;
            // Nothing else in the constructor before its call names the field, and its type can be written.
            bool elsewhere = false;
            for (int k = 0; k < region.Count && !elsewhere; k++)
                if (k < i || k >= i + length) elsewhere = Names(region[k], name);
            AstType? written = type.Members.OfType<FieldDeclaration>().FirstOrDefault(f => f.Variables.Any(v => v.Name == name))?.ReturnType;
            if (length == 0 || elsewhere || written == null)
            {
                i += Math.Max(0, length - 1);
                continue;
            }
            var first = (AssignmentExpression)((ExpressionStatement)region[i]).Expression;
            Expression target = ((MemberReferenceExpression)first.Left).Target;
            target.Remove();
            var whole = new ExpressionStatement(new AssignmentExpression(target, Filled(written.Clone(), members)));
            region[i].ReplaceWith(whole);
            for (int k = i + 1; k < i + length; k++) region[k].Remove();
            region[i] = whole;
            region.RemoveRange(i + 1, length - 1);
            made++;
        }
        return made;

        // (The field named by itself or on "this", anywhere in a node.)
        static bool Names(AstNode node, string field) =>
            node.DescendantsAndSelf.Any(n => n is IdentifierExpression { Identifier: var id } && id == field && n.GetResolveResult() is MemberResolveResult ||
                                             n is MemberReferenceExpression { Target: ThisReferenceExpression, MemberName: var member } && member == field);
    }

    // ---- a local struct, filled member by member and handed on whole --------------------------------------------

    private static int StructLocals(BlockStatement body, List<Statement> region, ITypeDefinition? own)
    {
        int made = 0;
        foreach (Statement statement in region.ToArray())
        {
            if (statement.Parent == null || statement is not VariableDeclarationStatement { Variables.Count: 1 } declaration) continue;
            VariableInitializer variable = declaration.Variables.Single();
            if (variable.Initializer is not (null or DefaultValueExpression) || !IsStruct(TypeOf(declaration, variable))) continue;
            string name = variable.Name;
            int from = region.IndexOf(statement);
            // Named after the constructor call as well: it is more than an initializer's temporary.
            if (body.Statements.SkipWhile(s => s != region[^1]).Skip(1).Any(s => Mentions(s, name))) continue;

            // What the local holds as the statements go by, and where it is handed on.
            var held = new List<(string Member, Expression Value)>();
            var uses = new List<(Statement At, IdentifierExpression Read, List<Statement> Run, List<(string Member, Expression Value)> Members)>();
            var run = new List<Statement>();
            bool fits = true;
            for (int k = from + 1; k < region.Count && fits; k++)
            {
                Statement s = region[k];
                if (MemberStore(s, t => IsNamed(t, name), own) is var (member, value))
                {
                    if (Mentions(value, name)) fits = false;
                    // (A run is the stores right before the statement that hands the struct on.)
                    if (run.Count != 0 && region[k - 1] != run[^1]) fits = false;
                    run.Add(s);
                    int already = held.FindIndex(m => m.Member == member);
                    if (already >= 0) held[already] = (member, value);
                    else held.Add((member, value));
                    continue;
                }
                if (!Mentions(s, name))
                {
                    if (run.Count != 0) fits = false;
                    continue;
                }
                // Handed on: named once, whole, in the statement right after the run.
                var reads = s.DescendantsAndSelf.OfType<IdentifierExpression>().Where(id => id.Identifier == name).ToList();
                if (reads.Count != 1 || reads[0].Parent is MemberReferenceExpression or IndexerExpression or DirectionExpression or UnaryOperatorExpression { Operator: UnaryOperatorType.AddressOf } ||
                    reads[0].Parent is AssignmentExpression { Left: var stored } && stored == reads[0] || !ConstructorInitializers.QuietBefore(s, reads[0]))
                {
                    fits = false;
                    break;
                }
                // What it still holds from before is written again: only where that is a constant.
                var stored2 = new HashSet<Expression>(run.Select(r => ((AssignmentExpression)((ExpressionStatement)r).Expression).Right));
                if (held.Any(m => !stored2.Contains(m.Value) && !ConstructorInitializers.Constant(m.Value))) fits = false;
                uses.Add((s, reads[0], [.. run], [.. held]));
                run.Clear();
            }
            if (!fits || run.Count != 0 || uses.Count == 0) continue;

            foreach (var (_, read, stores, members) in uses)
            {
                var fresh = new HashSet<Expression>(stores.Select(r => ((AssignmentExpression)((ExpressionStatement)r).Expression).Right));
                // (A value carried over from an earlier run is copied; one of this run is taken. Nothing stored at all:
                // the struct as it was declared.)
                read.ReplaceWith(members.Count == 0
                    ? new DefaultValueExpression(declaration.Type.Clone())
                    : Filled(declaration.Type.Clone(), members.Select(m => (m.Member, fresh.Contains(m.Value) ? m.Value : (Expression)m.Value.Clone()))));
                foreach (Statement store in stores)
                {
                    store.Remove();
                    region.Remove(store);
                }
            }
            declaration.Remove();
            region.Remove(declaration);
            made += uses.Count;
        }
        return made;
    }

    private static IType? TypeOf(VariableDeclarationStatement declaration, VariableInitializer variable) =>
        (variable.Annotation<ILVariable>() ?? (variable.GetResolveResult() as ILVariableResolveResult)?.Variable)?.Type ?? declaration.Type.GetResolveResult()?.Type;

    // ---- a local array, filled element by element ---------------------------------------------------------------

    private static int ArrayLocals(BlockStatement body, List<Statement> region, ITypeDefinition? own)
    {
        int made = 0;
        foreach (Statement statement in region.ToArray())
        {
            if (statement.Parent == null || statement is not VariableDeclarationStatement { Variables.Count: 1 } declaration) continue;
            VariableInitializer variable = declaration.Variables.Single();
            if (variable.Initializer is not ArrayCreateExpression { Initializer: null, Arguments.Count: 1, AdditionalArraySpecifiers.Count: 0 } creation) continue;
            if (creation.Arguments.Single() is not PrimitiveExpression { Value: int length } || length is < 1 or > 256) continue;
            string name = variable.Name;
            int from = region.IndexOf(statement);
            // The stores right after it: "a[i] = x" or "a[i].member = x", the elements in rising order.
            var whole = new Dictionary<int, Expression>();
            var parts = new Dictionary<int, List<(string Member, Expression Value)>>();
            var stores = new List<Statement>();
            int last = -1, k = from + 1;
            for (; k < region.Count; k++)
            {
                if (region[k] is not ExpressionStatement { Expression: AssignmentExpression { Operator: AssignmentOperatorType.Assign, Left: var left, Right: var value } }) break;
                string? member = null;
                if (left is MemberReferenceExpression { Target: IndexerExpression inner, MemberName: var named, TypeArguments.Count: 0 })
                {
                    member = named;
                    left = inner;
                }
                if (left is not IndexerExpression { Target: var target, Arguments.Count: 1 } element || !IsNamed(target, name)) break;
                if (element.Arguments.Single() is not PrimitiveExpression { Value: int index } || index < last || index >= length || Mentions(value, name)) break;
                if (member == null)
                {
                    if (index == last) break;
                    whole[index] = value;
                }
                else
                {
                    if (whole.ContainsKey(index)) break;
                    if (!parts.TryGetValue(index, out var members)) parts[index] = members = [];
                    if (members.Any(m => m.Member == member)) break;
                    Settle((MemberReferenceExpression)((AssignmentExpression)((ExpressionStatement)region[k]).Expression).Left, value, own);
                    members.Add((member, value));
                }
                last = index;
                stores.Add(region[k]);
            }
            if (stores.Count == 0 || k >= region.Count) continue;
            // Then handed on whole, once, and named nowhere else.
            Statement use = region[k];
            var reads = use.DescendantsAndSelf.OfType<IdentifierExpression>().Where(id => id.Identifier == name).ToList();
            if (reads.Count != 1 || reads[0].Parent is MemberReferenceExpression or IndexerExpression or DirectionExpression ||
                reads[0].Parent is AssignmentExpression { Left: var stored } && stored == reads[0] || !ConstructorInitializers.QuietBefore(use, reads[0]))
                continue;
            if (body.Statements.Any(s => s != statement && s != use && !stores.Contains(s) && Mentions(s, name))) continue;
            // An element with members stored is a struct made of them; one never stored is what the array starts with.
            if (parts.Count != 0 && !IsStruct((TypeOf(declaration, variable) as ArrayType)?.ElementType)) continue;
            if (whole.Count + parts.Count < length && length > 64) continue;

            var elements = new ArrayInitializerExpression();
            for (int index = 0; index < length; index++)
            {
                if (whole.TryGetValue(index, out Expression? given))
                {
                    given.Remove();
                    elements.Elements.Add(given);
                }
                else if (parts.TryGetValue(index, out var members)) elements.Elements.Add(Filled(creation.Type.Clone(), members));
                else elements.Elements.Add(new DefaultValueExpression(creation.Type.Clone()));
            }
            creation.Remove();
            creation.Initializer = elements;
            reads[0].ReplaceWith(creation);
            foreach (Statement store in stores)
            {
                store.Remove();
                region.Remove(store);
            }
            declaration.Remove();
            region.Remove(declaration);
            made++;
        }
        return made;
    }

    // ---- a local object, filled by Add or by stores to its members ----------------------------------------------

    private static int ObjectLocals(BlockStatement body, List<Statement> region)
    {
        int made = 0;
        foreach (Statement statement in region.ToArray())
        {
            if (statement.Parent == null || statement is not VariableDeclarationStatement { Variables.Count: 1 } declaration) continue;
            VariableInitializer variable = declaration.Variables.Single();
            if (variable.Initializer is not ObjectCreateExpression { Initializer: null } creation) continue;
            string name = variable.Name;
            int from = region.IndexOf(statement);
            var added = new List<InvocationExpression>();
            var members = new List<(string Member, Expression Value)>();
            var fills = new List<Statement>();
            int k = from + 1;
            for (; k < region.Count; k++)
            {
                if (MemberStore(region[k], t => IsNamed(t, name)) is var (member, value))
                {
                    if (added.Count != 0 || Mentions(value, name) || members.Any(m => m.Member == member)) break;
                    members.Add((member, value));
                }
                else if (region[k] is ExpressionStatement { Expression: InvocationExpression { Target: MemberReferenceExpression { Target: var target, MemberName: "Add", TypeArguments.Count: 0 }, Arguments.Count: >= 1 } add } &&
                         IsNamed(target, name) && members.Count == 0 && !add.Arguments.Any(a => a is DirectionExpression or NamedArgumentExpression || Mentions(a, name)) && IsCollectionAdd(add))
                    added.Add(add);
                else break;
                fills.Add(region[k]);
            }
            if (fills.Count == 0 || k >= region.Count) continue;
            Statement use = region[k];
            var reads = use.DescendantsAndSelf.OfType<IdentifierExpression>().Where(id => id.Identifier == name).ToList();
            if (reads.Count != 1 || reads[0].Parent is MemberReferenceExpression or IndexerExpression or DirectionExpression ||
                reads[0].Parent is AssignmentExpression { Left: var stored } && stored == reads[0] || !ConstructorInitializers.QuietBefore(use, reads[0]))
                continue;
            if (body.Statements.Any(s => s != statement && s != use && !fills.Contains(s) && Mentions(s, name))) continue;

            var initializer = new ArrayInitializerExpression();
            foreach (InvocationExpression add in added)
            {
                // ("{ key, value }" for an Add that takes more than one thing.)
                Expression[] arguments = add.Arguments.ToArray();
                foreach (Expression argument in arguments) argument.Remove();
                initializer.Elements.Add(arguments.Length == 1 ? arguments[0] : new ArrayInitializerExpression(arguments));
            }
            foreach (var (member, value) in members)
            {
                value.Remove();
                initializer.Elements.Add(new NamedExpression(member, value));
            }
            creation.Remove();
            creation.Initializer = initializer;
            reads[0].ReplaceWith(creation);
            foreach (Statement fill in fills)
            {
                fill.Remove();
                region.Remove(fill);
            }
            declaration.Remove();
            region.Remove(declaration);
            made++;
        }
        return made;
    }

    /// <summary>Whether "x.Add(y)" is what a collection initializer calls: an instance method named Add of a class that can be enumerated.</summary>
    private static bool IsCollectionAdd(InvocationExpression add) =>
        add.GetSymbol() is IMethod { IsStatic: false, Name: "Add", DeclaringType: { } collection } &&
        collection.GetAllBaseTypes().Any(t => t.FullName == "System.Collections.IEnumerable");
}
