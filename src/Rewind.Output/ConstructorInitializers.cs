using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.IL;
using ICSharpCode.Decompiler.Semantics;
using ICSharpCode.Decompiler.TypeSystem;

namespace Rewind.Output;

/// <summary>
/// Puts the initializers of fields and automatic properties back on their declarations where the C# decompiler
/// left them in the constructor.
///
/// "public float Volume { get; set; } = 10f;" is compiled as a store into the property's storage at the start
/// of every constructor, before the base class's constructor runs. The decompiler moves such stores back to the
/// declarations - one after the other, and stops at the first it cannot place. The storage of an automatic
/// property it places by the name inside the storage's name; where the names do not go together (a program
/// whose names were changed), that store stays, every one after it stays, and the constructor is written as
/// "Volume = 10f; base..ctor();": a call of the base constructor that is not the first thing is nothing C# has.
///
/// Here the stores a constructor has before that call go to the declarations: of an automatic property of the
/// class, or of a field of it, that has no initializer yet, given something that names no parameter, no local
/// and not the object itself - and only where every constructor that calls the base class's has the very same
/// stores there, as it does when they were initializers. What is left of the explicit call is then the first
/// statement, and is written as ": base(...)" again (or not at all, without arguments).
/// </summary>
internal static class ConstructorInitializers
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_CONSTRUCTOR_INITIALIZERS") != null;

    /// <summary>How many initializers went back to their declarations.</summary>
    public static int Apply(AstNode tree)
    {
        if (Disabled) return 0;
        int moved = 0;
        foreach (TypeDeclaration type in tree.Descendants.OfType<TypeDeclaration>().ToList())
            moved += ApplyTo(type);
        return moved;
    }

    /// <summary>The statement "base..ctor(args)" or "this..ctor(args)" as the decompiler writes one that is not first.</summary>
    private static InvocationExpression? ExplicitCall(Statement statement, out bool toBase)
    {
        toBase = false;
        if (statement is not ExpressionStatement { Expression: InvocationExpression { Target: MemberReferenceExpression { MemberName: ".ctor", Target: var on } } call }) return null;
        if (on is BaseReferenceExpression) toBase = true;
        else if (on is not ThisReferenceExpression) return null;
        return call;
    }

    private static int ApplyTo(TypeDeclaration type)
    {
        if (type.ClassType is not (ClassType.Class or ClassType.Struct)) return 0;
        var constructors = type.Members.OfType<ConstructorDeclaration>().Where(c => !c.HasModifier(Modifiers.Static) && c.Body != null).ToList();
        if (constructors.Count == 0) return 0;

        // The constructors that run the initializers: all but those that go on to another constructor of the class.
        var running = new List<(ConstructorDeclaration Constructor, int CallAt)>();
        foreach (ConstructorDeclaration c in constructors)
        {
            if (c.Initializer is { ConstructorInitializerType: ConstructorInitializerType.This }) continue;
            if (!NoDeferredLocals) DeferConstantLocals(c);
            InitializerExpressions.Fold(c, type, s => ExplicitCall(s, out _) != null || IsMissingCall(s));
            int at = -1;
            bool chained = false;
            Statement[] statements = c.Body.Statements.ToArray();
            for (int i = 0; i < statements.Length && at < 0; i++)
                if (ExplicitCall(statements[i], out bool toBase) != null)
                {
                    at = i;
                    chained = !toBase;
                }
                else if (IsMissingCall(statements[i])) at = i;
            if (chained) continue;
            // (Temporaries the compiler made for an initializer's value: put back into it first.)
            if (at > 0 && !NoInitializerLocals && InlineLocals(c, at) is var inlined and > 0) at -= inlined;
            running.Add((c, at));
        }
        // Stores stand before an explicit call only; where one constructor has none, nothing was an initializer.
        if (running.Count == 0 || running.Any(r => r.CallAt <= 0)) return 0;
        // The stores each of them starts with, word for word the same, each to a declaration of this class that can
        // take it: as far as that goes (the decompiler too moves them one after the other, and stops at the first
        // it cannot place).
        int most = running.Min(r => r.CallAt);
        Statement[] first = running[0].Constructor.Body.Statements.Take(most).ToArray();
        var targets = new List<(EntityDeclaration Declaration, VariableInitializer? Variable)>();
        var taken = new HashSet<AstNode>();
        int leading = 0;
        for (; leading < first.Length; leading++)
        {
            Statement statement = first[leading];
            string text = statement.ToString();
            int at = leading;
            if (running.Skip(1).Any(r => r.Constructor.Body.Statements.ElementAt(at).ToString() != text)) break;
            if (statement is not ExpressionStatement { Expression: AssignmentExpression { Operator: AssignmentOperatorType.Assign, Left: var left, Right: var right } }) break;
            if (left is MemberReferenceExpression { Target: not ThisReferenceExpression }) break;
            if (left is not (IdentifierExpression or MemberReferenceExpression)) break;
            if (left.Annotation<MemberResolveResult>() is not { Member: { IsStatic: false } member }) break;
            if (!Plain(right)) break;
            (EntityDeclaration Declaration, VariableInitializer? Variable)? place = null;
            foreach (EntityDeclaration declared in type.Members)
            {
                if (declared is PropertyDeclaration { Getter.Body: null, Initializer: null } property && (property.Setter == null || property.Setter.Body == null) &&
                    property.GetSymbol() is IProperty symbol && member is IProperty && symbol.MemberDefinition.MetadataToken == member.MemberDefinition.MetadataToken)
                    place = (property, null);
                else if (declared is FieldDeclaration field && member is IField)
                    foreach (VariableInitializer variable in field.Variables)
                        if (variable.Initializer == null && (variable.GetSymbol() ?? (field.Variables.Count == 1 ? field.GetSymbol() : null)) is IField stored &&
                            stored.MemberDefinition.MetadataToken == member.MemberDefinition.MetadataToken)
                            place = (field, variable);
                if (place != null) break;
            }
            if (place == null || !taken.Add((AstNode?)place.Value.Variable ?? place.Value.Declaration)) break;
            targets.Add(place.Value);
        }
        if (leading == 0) return 0;
        first = first[..leading];

        // Moved: the first constructor's go to the declarations, the others' go away.
        for (int i = 0; i < first.Length; i++)
        {
            Expression value = ((AssignmentExpression)((ExpressionStatement)first[i]).Expression).Right;
            value.Remove();
            if (targets[i].Variable is { } variable) variable.Initializer = value;
            else ((PropertyDeclaration)targets[i].Declaration).Initializer = value;
        }
        foreach (var (constructor, _) in running)
            foreach (Statement statement in constructor.Body.Statements.Take(leading).ToArray())
                statement.Remove();

        // The explicit call, now first: the constructor's initializer.
        foreach (ConstructorDeclaration constructor in constructors)
        {
            if (constructor.Body.Statements.FirstOrDefault() is not { } head || ExplicitCall(head, out bool toBase) is not { } call) continue;
            if (constructor.Initializer != null) continue;
            if (toBase && call.Arguments.Count == 0)
            {
                head.Remove();
                continue;
            }
            var initializer = new ConstructorInitializer { ConstructorInitializerType = toBase ? ConstructorInitializerType.Base : ConstructorInitializerType.This };
            foreach (Expression argument in call.Arguments.ToArray())
            {
                argument.Remove();
                initializer.Arguments.Add(argument);
            }
            initializer.CopyAnnotationsFrom(call);
            constructor.Initializer = initializer;
            head.Remove();
        }
        return first.Length;
    }

    private static readonly bool NoPlacedCalls = Environment.GetEnvironmentVariable("REWIND_NO_PLACED_CONSTRUCTOR_CALLS") != null;
    private static readonly bool NoDeferredLocals = Environment.GetEnvironmentVariable("REWIND_NO_DEFERRED_CONSTRUCTOR_LOCALS") != null;

    /// <summary>
    /// "int result = 0; _names = new List&lt;string&gt;(); base..ctor(id);": a local declared with a constant
    /// (or with nothing) before the explicit constructor call, and named nowhere up to and in that call, is
    /// declared after it. Nothing can tell - the machine code clears a local an "out" argument goes to before
    /// anything else - and the stores that were initializers then stand first, as they are looked for.
    /// </summary>
    private static void DeferConstantLocals(ConstructorDeclaration constructor)
    {
        Statement[] statements = constructor.Body.Statements.ToArray();
        int at = Array.FindIndex(statements, s => ExplicitCall(s, out _) != null);
        if (at <= 0) return;
        Statement after = statements[at];
        for (int i = 0; i < at; i++)
        {
            if (statements[i] is not VariableDeclarationStatement declaration || !declaration.Variables.All(v => v.Initializer == null || Steady(v.Initializer))) continue;
            var names = new HashSet<string>(declaration.Variables.Select(v => v.Name));
            bool named = false;
            for (int k = i + 1; k <= at && !named; k++)
                named = statements[k].DescendantsAndSelf.OfType<IdentifierExpression>().Any(id => names.Contains(id.Identifier));
            if (named) continue;
            declaration.Remove();
            constructor.Body.Statements.InsertAfter(after, declaration);
            after = declaration;
        }
    }

    /// <summary>
    /// "int result = 0; base..ctor(id);" - a constructor whose call of the base class's constructor (or of another
    /// of its own) still has statements before it, after everything above. The call is written as ": base(...)"
    /// again, which runs it first, where running it first is the same thing:
    ///
    /// - what stands before it only declares locals with constant values, none of which the call is handed (the
    ///   machine code clears a local an "out" argument goes to before anything else; the call cannot tell), or
    /// - the constructor called looks at nothing - its code only stores constants into fields of the object and
    ///   calls a constructor of its own base class that does no more, up to object's, which does nothing - and
    ///   what it is handed only reads. When such a constructor runs makes no difference to it, and none to the
    ///   statements that stood before it as long as they leave the fields it fills alone: so they must touch the
    ///   object only to store into fields of the class itself (as initializers do). They stay statements of the
    ///   constructor.
    ///
    /// Anything else stays as it is: a base class's constructor that does more may look at what the initializers
    /// before it stored (through a virtual method the class overrides, or the engine it hands the object to).
    /// Returns how many calls were written so.
    /// </summary>
    public static int PlaceCalls(AstNode tree)
    {
        if (Disabled || NoPlacedCalls) return 0;
        int placed = 0;
        foreach (ConstructorDeclaration constructor in tree.Descendants.OfType<ConstructorDeclaration>().ToList())
        {
            if (constructor.HasModifier(Modifiers.Static) || constructor.Body is not { } body) continue;
            if (constructor.Initializer != null) continue;
            Statement[] statements = body.Statements.ToArray();
            int at = -1;
            InvocationExpression? call = null;
            bool toBase = false;
            for (int i = 0; i < statements.Length && at < 0; i++)
                if (ExplicitCall(statements[i], out toBase) is { } found)
                {
                    at = i;
                    call = found;
                }
            if (at < 0 || call == null) continue;
            // (A call of a constructor further up than the base class's is written "base..ctor" as well: C# has no way to say that one.)
            if (toBase && (call.GetSymbol() is not IMethod { DeclaringTypeDefinition: { } called } ||
                           (constructor.GetSymbol() as IMethod)?.DeclaringTypeDefinition?.DirectBaseTypes.Any(b => called.Equals(b.GetDefinition())) != true)) continue;
            // (One call of a constructor on the object in all the body: with another - on some other way through
            // it - this one is not the one every way runs first.)
            if (body.Descendants.OfType<InvocationExpression>().Count(i => i.Target is MemberReferenceExpression { MemberName: ".ctor", Target: BaseReferenceExpression or ThisReferenceExpression }) != 1) continue;
            // The locals declared before it: none of them can be named where the call goes.
            var declared = new HashSet<string>();
            bool onlyConstants = true;
            for (int i = 0; i < at; i++)
            {
                if (IsNote(statements[i])) continue;
                if (statements[i] is VariableDeclarationStatement declaration)
                {
                    foreach (VariableInitializer variable in declaration.Variables)
                    {
                        declared.Add(variable.Name);
                        if (variable.Initializer is { } value && !Constant(value)) onlyConstants = false;
                    }
                }
                else onlyConstants = false;
            }
            if (call.Arguments.Any(a => a.DescendantsAndSelf.OfType<IdentifierExpression>().Any(id => declared.Contains(id.Identifier)))) continue;
            if (!onlyConstants)
            {
                bool fills = false;
                if (!call.Arguments.All(OnlyReads) || !OnlyFills(call.GetSymbol() as IMethod, 0, ref fills)) continue;
                if (fills && !statements.Take(at).All(s => StoresOwnFieldsOnly(s, constructor))) continue;
            }

            Statement statement = statements[at];
            if (!(toBase && call.Arguments.Count == 0))
            {
                var initializer = new ConstructorInitializer { ConstructorInitializerType = toBase ? ConstructorInitializerType.Base : ConstructorInitializerType.This };
                foreach (Expression argument in call.Arguments.ToArray())
                {
                    argument.Remove();
                    initializer.Arguments.Add(argument);
                }
                initializer.CopyAnnotationsFrom(call);
                constructor.Initializer = initializer;
            }
            statement.Remove();
            placed++;
        }
        return placed;
    }

    /// <summary>The note that stands where the base class's constructor was called, when the call was not recovered: initializers end there as they do at the call.</summary>
    private static bool IsMissingCall(Statement statement) =>
        !NoMissingCalls && IsNote(statement) && ((InvocationExpression)((ExpressionStatement)statement).Expression).Arguments.FirstOrDefault() is PrimitiveExpression { Value: string text } &&
        text.StartsWith("base constructor call not recovered", StringComparison.Ordinal);

    private static readonly bool NoMissingCalls = Environment.GetEnvironmentVariable("REWIND_NO_MISSING_CALL_PLACES") != null;

    /// <summary>"__Rewind.Note(...)": says something about the method and does nothing.</summary>
    private static bool IsNote(Statement statement) =>
        statement is ExpressionStatement { Expression: InvocationExpression { Target: MemberReferenceExpression { MemberName: "Note", Target: TypeReferenceExpression { Type: SimpleType { Identifier: "__Rewind" } } } } };

    /// <summary>A value that only reads: names, literals, fields, arithmetic and conversions of those - nothing called, made or stored, and not the object itself.</summary>
    private static bool OnlyReads(Expression value)
    {
        foreach (AstNode node in value.DescendantsAndSelf)
        {
            switch (node)
            {
                case IdentifierExpression or PrimitiveExpression or NullReferenceExpression or DefaultValueExpression or TypeOfExpression or TypeReferenceExpression
                    or ParenthesizedExpression or CastExpression or BinaryOperatorExpression or ConditionalExpression:
                    break;
                case UnaryOperatorExpression { Operator: UnaryOperatorType.Minus or UnaryOperatorType.Plus or UnaryOperatorType.Not or UnaryOperatorType.BitNot }:
                    break;
                case MemberReferenceExpression member when member.GetResolveResult() is MemberResolveResult { Member: IField }:
                    break;
                case Expression:
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Whether a statement touches the object being constructed only to store into fields the constructor's own
    /// class declares (and automatic properties of it): no member the class inherits is read, written or called,
    /// and the object itself is handed to nothing.
    /// </summary>
    private static bool StoresOwnFieldsOnly(Statement statement, ConstructorDeclaration constructor)
    {
        if (constructor.GetSymbol() is not IMethod { DeclaringTypeDefinition: { } own }) return false;
        foreach (AstNode node in statement.DescendantsAndSelf)
        {
            switch (node)
            {
                case BaseReferenceExpression:
                    return false;
                // "this" only as what a member is named on ("this.field").
                case ThisReferenceExpression when node.Parent is not MemberReferenceExpression { Target: var target } || target != node:
                    return false;
                // A member named on "this": a field or an automatic property of the class itself.
                case MemberReferenceExpression { Target: ThisReferenceExpression } named:
                    if (named.GetResolveResult() is not MemberResolveResult { Member: (IField or IProperty) and { IsStatic: false } member } ||
                        member.DeclaringTypeDefinition?.Equals(own) != true)
                        return false;
                    break;
                // A bare name: a local, a parameter, something static - or a member of the object, as above.
                case IdentifierExpression name:
                    if (name.GetResolveResult() is MemberResolveResult { Member: { IsStatic: false } bare } &&
                        (bare is not (IField or IProperty) || bare.DeclaringTypeDefinition?.Equals(own) != true))
                        return false;
                    break;
                // A method of the object called by its bare name.
                case InvocationExpression { Target: IdentifierExpression } invocation when invocation.GetSymbol() is IMethod { IsStatic: false }:
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Whether all a constructor's code does is store constants into fields of the object and call a constructor
    /// that does no more: "ldarg.0; ldc/ldnull/ldstr; stfld F" any number of times, "ldarg.0; call C" for such a
    /// constructor C (of the base class: object's, a lone "ret", ends every such line), "ret". Read from the
    /// assembly the method is in; false for anything that cannot be read so (a constructor in an assembly whose
    /// bodies were not recovered is written with its body only where it is of this kind, see Decompiler.Run).
    /// <paramref name="fills"/> is set where anything is stored.
    /// </summary>
    private static bool OnlyFills(IMethod? constructor, int depth, ref bool fills)
    {
        if (depth > 32 || constructor?.MemberDefinition is not IMethod { IsConstructor: true, IsStatic: false } definition) return false;
        if (definition.ParentModule is not MetadataModule module || definition.MetadataToken.IsNil || definition.MetadataToken.Kind != HandleKind.MethodDefinition) return false;
        MetadataReader reader = module.MetadataFile.Metadata;
        MethodDefinition method = reader.GetMethodDefinition((MethodDefinitionHandle)definition.MetadataToken);
        if (method.RelativeVirtualAddress == 0) return false;
        byte[]? il;
        try
        {
            MethodBodyBlock code = module.MetadataFile.GetMethodBody(method.RelativeVirtualAddress);
            if (code.ExceptionRegions.Length != 0) return false;
            il = code.GetILBytes();
        }
        catch (BadImageFormatException)
        {
            return false;
        }
        if (il == null) return false;
        for (int at = 0; at < il.Length;)
        {
            byte op = il[at];
            if (op == 0x00) { at++; continue; }                     // nop
            if (op == 0x2A) return at == il.Length - 1;             // ret
            if (op != 0x02 || at + 1 >= il.Length) return false;    // ldarg.0
            at++;
            if (il[at] == 0x28)                                     // call <constructor>
            {
                if (at + 5 > il.Length) return false;
                IMethod? called;
                try
                {
                    called = module.ResolveMethod(MetadataTokens.EntityHandle(BitConverter.ToInt32(il, at + 1)), new GenericContext(definition.DeclaringTypeDefinition?.TypeParameters, null));
                }
                catch (Exception e) when (e is BadImageFormatException or InvalidCastException or ArgumentException)
                {
                    return false;
                }
                if (called is not { IsConstructor: true, IsStatic: false } || !OnlyFills(called, depth + 1, ref fills)) return false;
                at += 5;
                continue;
            }
            // A constant: ldnull, ldc.i4.m1 .. ldc.i4.8, ldc.i4.s, ldc.i4, ldc.i8, ldc.r4, ldc.r8, ldstr ...
            int size = il[at] switch
            {
                0x14 or (>= 0x15 and <= 0x1E) => 1,
                0x1F => 2,
                0x20 or 0x22 or 0x72 => 5,
                0x21 or 0x23 => 9,
                _ => 0,
            };
            if (size == 0) return false;
            at += size;
            // ... made the width of the field (conv.i1 .. conv.u8, conv.u2, conv.u1) ...
            while (at < il.Length && (il[at] is >= 0x67 and <= 0x6E or 0xD1 or 0xD2)) at++;
            // ... and stored: stfld
            if (at + 5 > il.Length || il[at] != 0x7D) return false;
            at += 5;
            fills = true;
        }
        return false;
    }

    /// <summary>
    /// Whether nothing that could have an effect is evaluated in a statement before one of its nodes is: what
    /// stands before it only names things - variables, constants, arithmetic on them, the object a method is
    /// called on or the place a value is stored to. An expression put in that node's place is then evaluated
    /// where the statement before would have been.
    /// </summary>
    internal static bool QuietBefore(Statement statement, AstNode read)
    {
        // (Only where the node is evaluated whenever the statement runs, and once.)
        if (statement is not (ExpressionStatement or VariableDeclarationStatement)) return false;
        for (AstNode? inside = read, outer = read.Parent; outer != null && inside != statement; inside = outer, outer = outer.Parent)
            if (outer is AnonymousMethodExpression or LambdaExpression or QueryExpression or SwitchExpression ||
                outer is ConditionalExpression { Condition: var condition } && condition != inside ||
                outer is BinaryOperatorExpression { Operator: BinaryOperatorType.ConditionalAnd or BinaryOperatorType.ConditionalOr or BinaryOperatorType.NullCoalescing, Right: var right } && right == inside)
                return false;
        var enclosing = new HashSet<AstNode>(read.Ancestors);
        foreach (AstNode node in statement.Descendants)
        {
            if (node == read) return true;
            if (node is not Expression || enclosing.Contains(node)) continue;
            // (A bare name that is a member - read before, it may be changed by what is put in after it - only as the place stored to.)
            if (node is IdentifierExpression member && member.GetResolveResult() is MemberResolveResult { Member: not IField { IsConst: true } } &&
                !(node.Parent is AssignmentExpression { Left: var place } && place == node)) return false;
            if (node is IdentifierExpression or PrimitiveExpression or NullReferenceExpression or ThisReferenceExpression or BinaryOperatorExpression or ParenthesizedExpression
                or CastExpression or TypeReferenceExpression or DefaultValueExpression) continue;
            if (node is UnaryOperatorExpression { Operator: UnaryOperatorType.Minus or UnaryOperatorType.Plus or UnaryOperatorType.Not or UnaryOperatorType.BitNot }) continue;
            // The method called (on something named before), the place stored to.
            if (node is MemberReferenceExpression && node.Parent is InvocationExpression { Target: var called } invocation && called == node && enclosing.Contains(invocation)) continue;
            if (node is MemberReferenceExpression or IndexerExpression && node.Parent is AssignmentExpression { Left: var target } assignment && target == node && enclosing.Contains(assignment)) continue;
            return false;
        }
        return false;
    }

    private static readonly bool NoInitializerLocals = Environment.GetEnvironmentVariable("REWIND_NO_INITIALIZER_LOCALS") != null;

    /// <summary>
    /// "float x = Vector3.up.x; ...; field = new Vector3(0f - x, ...)": the compiler computed part of an
    /// initializer into a temporary first, and an initializer cannot name a local. A local declared before the
    /// explicit constructor call, with a value that could be an initializer, of exactly its own type, and read
    /// once in all the constructor - in a store before the call - is that value, put where it is read. The order
    /// things are evaluated in stays as it was: what stands between the declaration and the read gives constants
    /// only (nothing there can see or change what the value reads), and the locals put into one statement are
    /// read there in the order they were declared. Returns how many statements went.
    /// </summary>
    private static int InlineLocals(ConstructorDeclaration constructor, int callAt)
    {
        Statement[] statements = constructor.Body.Statements.ToArray();
        int removed = 0;
        // Declarations, nearest the call first: a later one may be read by nothing but stores, an earlier one by a later declaration.
        for (int i = callAt - 1; i >= 0; i--)
        {
            if (statements[i] is not VariableDeclarationStatement { Variables.Count: 1 } declaration || declaration.Variables.Single() is not { Initializer: { } value } variable) continue;
            if (!Plain(value)) continue;
            IType? declared = (variable.Annotation<ILVariable>() ?? (variable.GetResolveResult() as ILVariableResolveResult)?.Variable)?.Type
                              ?? declaration.Type.GetResolveResult()?.Type;
            IType? given = value.GetResolveResult()?.Type;
            if (declared == null || given == null || declared.Kind == TypeKind.Unknown || !declared.Equals(given)) continue;
            string name = variable.Name;
            var reads = constructor.Body.Descendants.OfType<IdentifierExpression>().Where(id => id.Identifier == name).ToList();
            if (reads.Count != 1) continue;
            IdentifierExpression read = reads[0];
            // The statement the read is in: a store before the call, after the declaration.
            Statement? at = read.Ancestors.OfType<Statement>().FirstOrDefault(s => s.Parent == constructor.Body);
            int use = at == null ? -1 : Array.IndexOf(statements, at);
            if (use <= i || use >= callAt || at is not ExpressionStatement { Expression: AssignmentExpression }) continue;
            // Between them: constants only, or declarations put back already (gone from the body).
            bool inert = true;
            for (int k = i + 1; k < use && inert; k++)
            {
                if (statements[k].Parent == null) continue;
                inert = statements[k] is ExpressionStatement { Expression: AssignmentExpression { Operator: AssignmentOperatorType.Assign, Right: var constant } } && Constant(constant);
            }
            bool steady = Steady(value);
            if (!inert && !steady) continue;
            // In the statement itself: nothing evaluated before the read that could have an effect (a call, an
            // object made, a member read - or a value put back before, which was computed after this one).
            bool ordered = true;
            var enclosing = new HashSet<AstNode>(read.Ancestors);
            foreach (AstNode node in at.Descendants)
            {
                if (node == read) break;
                if (node is not Expression || enclosing.Contains(node)) continue;
                if (node is IdentifierExpression or PrimitiveExpression or BinaryOperatorExpression or UnaryOperatorExpression or ParenthesizedExpression
                    or CastExpression or TypeReferenceExpression) continue;
                ordered = false;
                break;
            }
            if (!ordered && !steady) continue;
            value.Remove();
            read.ReplaceWith(value is PrimitiveExpression or IdentifierExpression or MemberReferenceExpression or InvocationExpression or ObjectCreateExpression
                or ParenthesizedExpression or TypeOfExpression or DefaultValueExpression ? value : new ParenthesizedExpression(value));
            declaration.Remove();
            removed++;
        }
        return removed;
    }

    /// <summary>A value that is the same whenever it is computed and reads nothing: a literal, default, typeof, or a struct made of those.</summary>
    internal static bool Constant(Expression value) => value switch
    {
        PrimitiveExpression or NullReferenceExpression or DefaultValueExpression or TypeOfExpression => true,
        UnaryOperatorExpression { Operator: UnaryOperatorType.Minus or UnaryOperatorType.Plus or UnaryOperatorType.Not or UnaryOperatorType.BitNot } u => Constant(u.Expression),
        CastExpression c => Constant(c.Expression),
        ParenthesizedExpression p => Constant(p.Expression),
        BinaryOperatorExpression b => Constant(b.Left) && Constant(b.Right),
        ObjectCreateExpression o when o.Initializer == null && o.GetResolveResult()?.Type is { IsReferenceType: false } && o.Arguments.All(Constant) => true,
        MemberReferenceExpression m when m.GetResolveResult() is MemberResolveResult { Member: IField { IsConst: true } } => true,
        _ => false,
    };

    private static readonly bool NoSteadyValues = Environment.GetEnvironmentVariable("REWIND_NO_STEADY_VALUES") != null;

    /// <summary>
    /// A value that is the same whenever it is computed, and computing it does nothing: a constant, one of the
    /// engine's named values ("Vector3.one", "Quaternion.identity", "Color.gray": static properties without a
    /// setter that give a fixed value), a component of one, or arithmetic on those.
    /// </summary>
    private static bool Steady(Expression value)
    {
        if (Constant(value)) return true;
        if (NoSteadyValues) return false;
        return value switch
        {
            ParenthesizedExpression p => Steady(p.Expression),
            CastExpression c => c.GetResolveResult() is ConversionResolveResult { Conversion.IsUserDefined: false } && Steady(c.Expression),
            UnaryOperatorExpression { Operator: UnaryOperatorType.Minus or UnaryOperatorType.Plus } u => Steady(u.Expression),
            BinaryOperatorExpression { Operator: BinaryOperatorType.Add or BinaryOperatorType.Subtract or BinaryOperatorType.Multiply } b => Steady(b.Left) && Steady(b.Right),
            MemberReferenceExpression { Target: TypeReferenceExpression or IdentifierExpression } m when m.GetResolveResult() is MemberResolveResult { Member: IProperty named } => NamedValue(named),
            MemberReferenceExpression m when m.GetResolveResult() is MemberResolveResult { Member: IField { IsStatic: false } } => Steady(m.Target),
            _ => false,
        };
    }

    private static bool NamedValue(IProperty property) =>
        property is { IsStatic: true, Setter: null, DeclaringType: { Namespace: "UnityEngine", Name: "Vector2" or "Vector3" or "Vector4" or "Vector2Int" or "Vector3Int" or "Quaternion" or "Color" or "Matrix4x4" } } &&
        property.ReturnType.Equals(property.DeclaringType);

    /// <summary>What an initializer can be: nothing in it names a parameter, a local or the object being made.</summary>
    private static bool Plain(Expression value)
    {
        foreach (AstNode node in value.DescendantsAndSelf)
        {
            if (node is ThisReferenceExpression or BaseReferenceExpression) return false;
            if (node is IdentifierExpression identifier)
            {
                ResolveResult? named = identifier.GetResolveResult();
                if (named is ILVariableResolveResult) return false;
                if (named is MemberResolveResult { Member.IsStatic: false }) return false;
                if (identifier.Annotation<ILVariable>() != null) return false;
            }
        }
        return true;
    }
}
