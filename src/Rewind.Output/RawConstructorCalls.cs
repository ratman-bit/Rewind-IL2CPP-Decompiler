using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.Semantics;
using ICSharpCode.Decompiler.TypeSystem;

namespace Rewind.Output;

/// <summary>
/// Writes a constructor run on an object that exists already in a way C# has.
///
/// The machine code allocates an object and runs a constructor on it; "new T(args)" is both. Where the two could
/// not be put together again - the allocation is shared by two ways that run different constructors, or T's own
/// constructor was pasted in and what is left of it is the call of its base class's - the object is allocated
/// raw ("FormatterServices.GetUninitializedObject") and the constructor is a call on it: "list..ctor(items)",
/// which no compiler takes. Reflection says the same thing: a constructor's Invoke with an object runs it on that
/// object and makes none. (An exception the constructor throws arrives inside a TargetInvocationException.)
///
/// Left alone: calls on the object the method itself is constructing ("base..ctor(...)", see
/// ConstructorInitializers), and constructors handed something reflection cannot pass on (a reference to a
/// place, a pointer, a method pointer).
/// </summary>
internal static class RawConstructorCalls
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_RAW_CONSTRUCTOR_CALLS") != null;

    /// <summary>How many calls were written through reflection.</summary>
    public static int Apply(AstNode tree)
    {
        if (Disabled) return 0;
        int written = 0;
        foreach (InvocationExpression call in tree.Descendants.OfType<InvocationExpression>().ToList())
        {
            if (call.Parent is not ExpressionStatement || call.Target is not MemberReferenceExpression { MemberName: ".ctor", Target: var on }) continue;
            if (call.GetSymbol() is not IMethod { IsConstructor: true, IsStatic: false, DeclaringType: { IsReferenceType: true } declaring } constructor) continue;
            Expression made = on;
            while (made is ParenthesizedExpression or CastExpression) made = made is CastExpression cast ? cast.Expression : ((ParenthesizedExpression)made).Expression;
            // (A variable: the object allocated before.)
            if (made is not IdentifierExpression) continue;
            if (constructor.Parameters.Count != call.Arguments.Count) continue;
            Expression[] arguments = call.Arguments.ToArray();
            bool fits = true;
            for (int i = 0; i < arguments.Length && fits; i++)
            {
                IParameter parameter = constructor.Parameters[i];
                fits = parameter.ReferenceKind == ReferenceKind.None && parameter.Type.Kind is not (TypeKind.Pointer or TypeKind.FunctionPointer or TypeKind.ByReference) && !parameter.Type.IsByRefLike &&
                       arguments[i] is not DirectionExpression && (arguments[i] is not NamedArgumentExpression named || named.Name == parameter.Name) &&
                       !arguments[i].DescendantsAndSelf.OfType<IdentifierExpression>().Any(id => id.Identifier is "__ldftn" or "__ldvirtftn");
            }
            if (!fits) continue;

            var types = new TypeSystemAstBuilder { AddResolveResultAnnotations = true, AddTypeReferenceAnnotations = true };
            var parameterTypes = new ArrayInitializerExpression();
            var values = new ArrayInitializerExpression();
            for (int i = 0; i < arguments.Length; i++)
            {
                IType type = constructor.Parameters[i].Type;
                parameterTypes.Elements.Add(new TypeOfExpression(types.ConvertType(type)));
                Expression value = arguments[i];
                if (value is NamedArgumentExpression named) value = named.Expression;
                IType? given = value.GetResolveResult()?.Type;
                value.Remove();
                // (In a list of objects a number is boxed as what it is by itself, and a lambda or a method's name has no type.)
                if (type.IsReferenceType != true && !type.Equals(given) || type.Kind == TypeKind.Delegate) value = new CastExpression(types.ConvertType(type), value);
                values.Elements.Add(value);
            }
            AstType System(params string[] names)
            {
                AstType name = new SimpleType("System");
                foreach (string next in names) name = new MemberType(name, next);
                return name;
            }
            Expression Flag(string name) => new MemberReferenceExpression(new TypeReferenceExpression(System("Reflection", "BindingFlags")), name);
            Expression List(AstType element, ArrayInitializerExpression elements) => elements.Elements.Count != 0
                ? new ArrayCreateExpression { Type = element, AdditionalArraySpecifiers = { new ArraySpecifier() }, Initializer = elements }
                : new ArrayCreateExpression { Type = element, Arguments = { new PrimitiveExpression(0) } };
            var found = new InvocationExpression(new MemberReferenceExpression(new TypeOfExpression(types.ConvertType(declaring)), "GetConstructor"),
                new BinaryOperatorExpression(new BinaryOperatorExpression(Flag("Instance"), BinaryOperatorType.BitwiseOr, Flag("Public")), BinaryOperatorType.BitwiseOr, Flag("NonPublic")),
                new NullReferenceExpression(), List(System("Type"), parameterTypes), new NullReferenceExpression());
            made.Remove();
            call.ReplaceWith(new InvocationExpression(new MemberReferenceExpression(found, "Invoke"), made, List(new PrimitiveType("object"), values)));
            written++;
        }
        return written;
    }
}
