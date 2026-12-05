using System.Collections.Concurrent;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.TypeSystem;

namespace Rewind.Output;

/// <summary>
/// Renames, in the source, the members whose names are legal but clash in C# (--sanitize-names).
///
/// The metadata lets a type have a field, a method and a nested type of one name, a member named like the type
/// itself, and a generic method whose type parameter is named like one of its parameters ("void M&lt;a&gt;(ref a a)").
/// A tool that renames a game's members makes such names freely; C# refuses all of them (CS0102, CS0542, CS0412).
/// The clash depends on where the name is, not on the name alone (see NameSanitizer), so each such member gets a
/// name of its own, the same at its declaration and at every use, in every file: its name, "_", and what it is
/// ("a_" the field is "a__Field", the struct "a__Type"; a type parameter "a" is "a_T").
///
/// Methods keep their names - an override and what it overrides go by name, and so do an interface's method and
/// its implementation - except a non-virtual one named like its type, which has to change ("a_Method"). The others
/// that share a name with something are renamed: fields, nested types, then properties and events that are not
/// virtual. A field that holds a field-like event (it has the event's name and type) is the event's own.
/// </summary>
internal sealed class NameClashes(NameSanitizer names)
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_NAME_CLASHES") != null;

    // Per type (its assembly and metadata token): the members renamed in it, and the new names.
    private readonly ConcurrentDictionary<(string Module, int Token), Dictionary<(SymbolKind Kind, int Token), string>> _types = new();
    private readonly ConcurrentDictionary<string, string> _renamed = new(StringComparer.Ordinal);

    public int Renamed => _renamed.Count;

    /// <summary>Gives every declaration and use of a clashing member, nested type or type parameter in the tree its new name.</summary>
    public void Apply(AstNode tree)
    {
        if (Disabled) return;
        foreach (AstNode node in tree.DescendantsAndSelf)
        {
            switch (node)
            {
                case TypeParameterDeclaration declaration:
                    if (TypeParameterOf(declaration) is { } declared && NewName(declared) is { } p) declaration.NameToken.Name = p;
                    continue;
                case VariableInitializer variable when variable.Parent is FieldDeclaration or EventDeclaration:
                    if ((variable.GetSymbol() ?? (variable.Parent is FieldDeclaration { Variables.Count: 1 } or EventDeclaration { Variables.Count: 1 } ? variable.Parent.GetSymbol() : null)) is { } field &&
                        NewName(field) is { } f)
                        variable.NameToken.Name = f;
                    continue;
                case EntityDeclaration entity when entity is not (FieldDeclaration or EventDeclaration or Accessor or ConstructorDeclaration or DestructorDeclaration or OperatorDeclaration):
                    if (entity.GetSymbol() is { } own && NewName(own) is { } e) entity.NameToken.Name = e;
                    continue;
                case IdentifierExpression identifier:
                    if (UsedSymbol(identifier) is { } i && NewName(i) is { } ni) identifier.IdentifierToken.Name = ni;
                    continue;
                case MemberReferenceExpression member:
                    if (UsedSymbol(member) is { } m && NewName(m) is { } nm) member.MemberNameToken.Name = nm;
                    continue;
                case PointerReferenceExpression pointer:
                    if (UsedSymbol(pointer) is { } q && NewName(q) is { } nq) pointer.MemberNameToken.Name = nq;
                    continue;
                case NamedExpression named:
                    if (UsedSymbol(named) is { } n && NewName(n) is { } nn) named.NameToken.Name = nn;
                    continue;
                case SimpleType simple:
                    if (TypeSymbol(simple.GetSymbol()) is { } s && NewName(s) is { } ns) simple.IdentifierToken.Name = ns;
                    continue;
                case MemberType memberType:
                    if (TypeSymbol(memberType.GetSymbol()) is { } t && NewName(t) is { } nt) memberType.MemberNameToken.Name = nt;
                    continue;
            }
        }
    }

    /// <summary>The renamed members, one per line: the type, "::", the metadata name, a tab, the name in the source.</summary>
    public void WriteMap(string path)
    {
        var text = new StringBuilder("member\tsanitized\n");
        foreach (var (member, written) in _renamed.OrderBy(x => x.Key, StringComparer.Ordinal))
            text.Append(member).Append('\t').Append(written).Append('\n');
        File.WriteAllText(path, text.ToString());
    }

    /// <summary>The type a type's name in the source stands for: a type parameter, or a type's definition.</summary>
    private static ISymbol? TypeSymbol(IType? type) => type is ITypeParameter parameter ? parameter : type?.GetDefinition();

    /// <summary>What a use names: its own symbol, or - for the method of a call - the call's.</summary>
    private static ISymbol? UsedSymbol(AstNode node)
    {
        if (node.GetSymbol() is { } symbol) return symbol;
        if (node.Parent is InvocationExpression call && call.Target == node) return call.GetSymbol();
        return null;
    }

    /// <summary>The type parameter a declaration declares: by its place in the list of its method or type.</summary>
    private static ITypeParameter? TypeParameterOf(TypeParameterDeclaration declaration)
    {
        if (declaration.GetSymbol() is ITypeParameter known) return known;
        AstNodeCollection<TypeParameterDeclaration>? declared = declaration.Parent switch
        {
            MethodDeclaration m => m.TypeParameters,
            TypeDeclaration t => t.TypeParameters,
            DelegateDeclaration d => d.TypeParameters,
            _ => null,
        };
        IReadOnlyList<ITypeParameter>? list = declaration.Parent switch
        {
            MethodDeclaration m => (m.GetSymbol() as IMethod)?.TypeParameters,
            TypeDeclaration t => (t.GetSymbol() as ITypeDefinition)?.TypeParameters,
            DelegateDeclaration d => (d.GetSymbol() as ITypeDefinition)?.TypeParameters,
            _ => null,
        };
        if (declared == null || list == null) return null;
        int index = 0;
        foreach (TypeParameterDeclaration sibling in declared)
        {
            if (sibling == declaration) break;
            index++;
        }
        // (A nested type's list repeats its outer types' parameters first; its declaration shows only its own.)
        int own = list.Count - declared.Count;
        return own >= 0 && own + index < list.Count ? list[own + index] : null;
    }

    private string? NewName(ISymbol symbol)
    {
        switch (symbol)
        {
            case ITypeParameter parameter:
                return TypeParameterName(parameter);
            case ITypeDefinition type:
                return type.DeclaringTypeDefinition is { } outer ? MemberName(outer, SymbolKind.TypeDefinition, type.MetadataToken) : null;
            case IMember member:
                IMember definition = member.MemberDefinition;
                if (definition.DeclaringTypeDefinition is not { } owner) return null;
                return MemberName(owner, definition.SymbolKind, definition.MetadataToken);
            default:
                return null;
        }
    }

    private string? MemberName(ITypeDefinition owner, SymbolKind kind, EntityHandle handle)
    {
        if (handle.IsNil) return null;
        Dictionary<(SymbolKind, int), string> renamed = _types.GetOrAdd((owner.ParentModule?.AssemblyName ?? "", MetadataTokens.GetToken(owner.MetadataToken)), _ => Clashes(owner));
        return renamed.GetValueOrDefault((kind, MetadataTokens.GetToken(handle)));
    }

    /// <summary>The name C# is given for a metadata name (generic arity left off).</summary>
    private string Written(string name)
    {
        int arity = name.IndexOf('`');
        return names.Map(arity > 0 ? name[..arity] : name);
    }

    private static bool Fixed(IMember m) =>
        m.IsVirtual || m.IsOverride || m.IsAbstract || m.IsExplicitInterfaceImplementation || m.DeclaringTypeDefinition?.Kind == TypeKind.Interface;

    /// <summary>The members of a type that are renamed, and their new names.</summary>
    private Dictionary<(SymbolKind, int), string> Clashes(ITypeDefinition type)
    {
        var result = new Dictionary<(SymbolKind, int), string>();
        string typeName = Written(type.Name);
        // Everything that claims a name in the type, by what keeps it in the end.
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var methods = type.Methods.Where(m => !m.IsConstructor && !m.IsDestructor && !m.IsOperator && !m.IsAccessor && !m.MetadataToken.IsNil).ToList();
        var properties = type.Properties.Where(p => !p.IsIndexer && !p.MetadataToken.IsNil).ToList();
        var events = type.Events.Where(e => !e.MetadataToken.IsNil).ToList();
        var fields = type.Fields.Where(f => !f.MetadataToken.IsNil).ToList();
        var nested = type.NestedTypes.Where(t => !t.MetadataToken.IsNil).ToList();
        var all = new HashSet<string>(StringComparer.Ordinal);
        foreach (IMethod m in methods) all.Add(Written(m.Name));
        foreach (IProperty p in properties) all.Add(Written(p.Name));
        foreach (IEvent e in events) all.Add(Written(e.Name));
        foreach (IField f in fields) all.Add(Written(f.Name));
        foreach (ITypeDefinition t in nested) all.Add(Written(t.Name));
        foreach (ITypeParameter t in type.TypeParameters) all.Add(Written(t.Name));

        string Fresh(string name, string what)
        {
            string candidate = name + "_" + what;
            for (int n = 2; all.Contains(candidate) || taken.Contains(candidate) || candidate == typeName; n++) candidate = name + "_" + what + n;
            taken.Add(candidate);
            return candidate;
        }
        void Rename(IEntity entity, string name, string what)
        {
            string fresh = Fresh(name, what);
            result[(entity.SymbolKind, MetadataTokens.GetToken(entity.MetadataToken))] = fresh;
            _renamed[$"{type.ReflectionName}::{entity.Name}#{MetadataTokens.GetToken(entity.MetadataToken):X8}"] = fresh;
        }

        // Methods: their names stand (overloads share one), but one named like the type cannot.
        foreach (IMethod m in methods)
        {
            string name = Written(m.Name);
            if (name == typeName && !Fixed(m)) Rename(m, name, "Method");
            else taken.Add(name);
        }
        // Properties and events: after the methods; a second one of a name, or one named like the type, moves.
        foreach (IProperty p in properties)
        {
            string name = Written(p.Name);
            if ((name == typeName || taken.Contains(name)) && !Fixed(p)) Rename(p, name, "Property");
            else taken.Add(name);
        }
        foreach (IEvent e in events)
        {
            string name = Written(e.Name);
            if ((name == typeName || taken.Contains(name)) && !Fixed(e)) Rename(e, name, "Event");
            else taken.Add(name);
        }
        // Fields: the storage of a field-like event is the event's.
        foreach (IField f in fields)
        {
            string name = Written(f.Name);
            if (events.Any(e => e.Name == f.Name && e.ReturnType.Equals(f.ReturnType))) continue;
            if (name == typeName || taken.Contains(name)) Rename(f, name, "Field");
            else taken.Add(name);
        }
        foreach (ITypeDefinition t in nested)
        {
            string name = Written(t.Name);
            if (name == typeName || taken.Contains(name)) Rename(t, name, "Type");
            else taken.Add(name);
        }
        return result;
    }

    private readonly ConcurrentDictionary<(string Module, int Owner, SymbolKind Kind, int Index), string?> _parameters = new();

    /// <summary>
    /// A type parameter named like a parameter of its method, like its method or type, or like a member of its type
    /// (C# keeps all of those apart): its name and "_T".
    /// </summary>
    private string? TypeParameterName(ITypeParameter parameter)
    {
        if (parameter.Owner is not IEntity owner || owner.MetadataToken.IsNil) return null;
        if (owner is IMember { MemberDefinition: IEntity defined } && !ReferenceEquals(defined, owner)) owner = defined;
        var key = (owner.ParentModule?.AssemblyName ?? "", MetadataTokens.GetToken(owner.MetadataToken), parameter.OwnerType, parameter.Index);
        return _parameters.GetOrAdd(key, _ =>
        {
            string name = Written(parameter.Name);
            var others = new HashSet<string>(StringComparer.Ordinal);
            bool clash;
            if (owner is IMethod method)
            {
                foreach (IParameter p in method.Parameters) others.Add(Written(p.Name));
                foreach (ITypeParameter t in method.TypeParameters) if (t.Index != parameter.Index) others.Add(Written(t.Name));
                clash = others.Contains(name) || name == Written(method.Name);
            }
            else if (owner is ITypeDefinition type)
            {
                foreach (IMember m in type.Members) others.Add(Written(m.Name));
                foreach (ITypeDefinition t in type.NestedTypes) others.Add(Written(t.Name));
                foreach (ITypeParameter t in type.TypeParameters) if (t.Index != parameter.Index) others.Add(Written(t.Name));
                clash = others.Contains(name) || name == Written(type.Name);
            }
            else return null;
            if (!clash) return null;
            string fresh = name + "_T";
            for (int n = 2; others.Contains(fresh); n++) fresh = name + "_T" + n;
            _renamed[$"{(owner as ITypeDefinition)?.ReflectionName ?? owner.DeclaringTypeDefinition?.ReflectionName + "::" + owner.Name}<{parameter.Name}>#{parameter.Index}"] = fresh;
            return fresh;
        });
    }
}
