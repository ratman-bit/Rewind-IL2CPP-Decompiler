using Rewind.Analysis.Hir;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

/// <summary>
/// A constructor that only hands its arguments on to another constructor of its class, put back where it was
/// pasted in.
///
/// "public JValue(object value) : this(value, GetValueType(null, value)) { }" does nothing of its own: pasted into
/// the code that made "new JValue(content)", what is left is "new JValue(content, JValue.GetValueType(null,
/// content))" - the other constructor, given what the first one worked out, with a private method of the class
/// named where it cannot be. Where an object is made with arguments that name such a member, and another
/// constructor of the class does nothing but call this one with arguments that come out as exactly these for
/// some values of its own parameters, the object is made with that constructor and those values.
/// </summary>
internal static class ForwardingConstructors
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_FORWARDING_CONSTRUCTORS") != null;

    public static bool Run(HMethod method, MethodPipeline pipeline)
    {
        if (Disabled) return false;
        bool any = false;
        MethodDef current = method.Method;
        HExpr? Map(HExpr e)
        {
            if (e is not HNewObject { Constructor: var called } made || made.Type is not { } type || made.DeclaringType is GenericInstSig ||
                called.DeclaringType.GenericParameters.Length != 0 || !NamesHidden(made, current)) return null;
            foreach (MethodDef other in called.DeclaringType.Methods)
            {
                if (other.Name != ".ctor" || other.IsStatic || ReferenceEquals(other, called) || ReferenceEquals(other, current) ||
                    !InlineFolding.IsAccessible(other, current)) continue;
                if (pipeline.ConstructorBody(other, []) is not { } body || Forwarded(body, called) is not { } handed) continue;
                var values = new HExpr?[other.Parameters.Length];
                bool matches = handed.Length == made.Arguments.Length;
                for (int k = 0; k < handed.Length && matches; k++) matches = Unify(handed[k], made.Arguments[k], values);
                // Every parameter given a value (one used twice must be given something that reads the same twice).
                if (!matches || values.Any(v => v == null)) continue;
                for (int k = 0; k < values.Length && matches; k++)
                    if (Uses(handed, k) > 1 && !HirBuilder.IsPure(values[k]!)) matches = false;
                if (!matches) continue;
                any = true;
                return new HNewObject { Constructor = other, Arguments = values!, Type = type, DeclaringType = made.DeclaringType };
            }
            return null;
        }
        foreach (HBlock block in method.Blocks)
            foreach (HStmt s in block.Statements)
                EnumeratorLoops.Rewrite(s, Map);
        return any;
    }

    /// <summary>Whether what the object is made with names a member of another class the method cannot name.</summary>
    private static bool NamesHidden(HNewObject made, MethodDef from)
    {
        bool hidden = false;
        foreach (HExpr argument in made.Arguments)
            FinallyFolding.Visit(new HEval(argument), e => hidden |= e switch
            {
                HCall c => !InlineFolding.IsAccessible(c.Method, from),
                HField f => !AccessorFolding.IsAccessible(f.Field, from),
                _ => false,
            });
        return hidden;
    }

    /// <summary>The arguments a constructor's body hands on to the given constructor, when that call is all it does.</summary>
    private static HExpr[]? Forwarded(HMethod body, MethodDef to)
    {
        if (body.Blocks.Count != 1) return null;
        List<HStmt> statements = body.Blocks[0].Statements;
        if (statements.Count != 2 || statements[1] is not HReturn { Value: null }) return null;
        return statements[0] is HEval { Expression: HCall { This: HArg { Index: -1 } } call } && ReferenceEquals(call.Method, to) ? call.Arguments : null;
    }

    private static int Uses(HExpr[] formulas, int parameter)
    {
        int n = 0;
        foreach (HExpr f in formulas)
            FinallyFolding.Visit(new HEval(f), e => n += e is HArg { Index: var i } && i == parameter ? 1 : 0);
        return n;
    }

    /// <summary>Whether a formula in the constructor's parameters is the value at hand, binding the parameters it names.</summary>
    private static bool Unify(HExpr formula, HExpr actual, HExpr?[] values)
    {
        while (formula is HConv { } fc && actual is HConv { } ac && fc.Kind == ac.Kind)
        {
            formula = fc.Operand;
            actual = ac.Operand;
        }
        switch (formula)
        {
            case HArg { Index: >= 0 and var k } when k < values.Length:
                if (values[k] == null)
                {
                    values[k] = actual;
                    return true;
                }
                return HirCleanup.Same(values[k], actual);
            case HConst c:
                return actual is HConst a && Equals(c.Value, a.Value);
            case HTypeExpr t:
                return actual is HTypeExpr u && t.Op == u.Op && t.Target.Key == u.Target.Key &&
                       (t.Operand == null ? u.Operand == null : u.Operand != null && Unify(t.Operand, u.Operand, values));
            case HField f:
                return actual is HField g && ReferenceEquals(f.Field, g.Field) &&
                       (f.Object == null ? g.Object == null : g.Object != null && Unify(f.Object, g.Object, values));
            case HCall call:
                if (actual is not HCall other || !ReferenceEquals(call.Method, other.Method) || call.Arguments.Length != other.Arguments.Length) return false;
                if (call.This == null ? other.This != null : other.This == null || !Unify(call.This, other.This, values)) return false;
                for (int k = 0; k < call.Arguments.Length; k++)
                    if (!Unify(call.Arguments[k], other.Arguments[k], values))
                        return false;
                return true;
            default:
                return false;
        }
    }
}
