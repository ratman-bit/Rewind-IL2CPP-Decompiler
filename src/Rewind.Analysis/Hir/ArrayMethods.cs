using System.Collections.Concurrent;
using Rewind.Model;
using Rewind.Runtime;

namespace Rewind.Analysis.Hir;

/// <summary>
/// The methods the runtime gives every multi-dimensional array type (ECMA-335 II.14.2): a constructor that takes
/// one length per dimension, and Get, Set and Address that take one index per dimension. They have no metadata of
/// their own. These stand for them in calls and object creations, whose declaring type is the array type; they
/// are declared by System.Array only so that they belong somewhere.
/// </summary>
public static class ArrayMethods
{
    public const string Get = "Get", Set = "Set", Address = "Address", Constructor = ".ctor";

    private static readonly ConcurrentDictionary<(TypeDef, string, string), MethodDef> Made = new();
    private static readonly ConcurrentDictionary<MethodDef, ArraySig> Owners = new();

    /// <summary>The array type a method stands for a runtime method of, or null when it is an ordinary method.</summary>
    public static ArraySig? OwnerOf(MethodDef method) => Owners.TryGetValue(method, out ArraySig? array) ? array : null;

    /// <summary>The method <paramref name="name"/> of the array type; null when the model has no System.Array.</summary>
    public static MethodDef? For(Il2CppModel model, ArraySig array, string name)
    {
        if (model.FindType("System.Array") is not { } owner) return null;
        return Made.GetOrAdd((owner, array.Key, name), _ =>
        {
            TypeSig index = model.Sigs.Primitive(Il2CppTypeEnum.I4), none = model.Sigs.Primitive(Il2CppTypeEnum.Void);
            var parameters = new List<ParamDef>();
            for (int d = 0; d < array.Rank; d++)
                parameters.Add(new ParamDef { Index = -1, Position = d, Name = name == Constructor ? $"length{d}" : $"index{d}", Type = index });
            if (name == Set) parameters.Add(new ParamDef { Index = -1, Position = array.Rank, Name = "value", Type = array.ElementType });
            var method = new MethodDef
            {
                Index = -1,
                DeclaringType = owner,
                Name = name,
                ReturnType = name switch
                {
                    Get => array.ElementType,
                    Address => model.Sigs.ByRef(array.ElementType),
                    _ => none,
                },
                Parameters = [.. parameters],
                Flags = (ushort)(6 | MethodDef.HideBySig | (name == Constructor ? MethodDef.SpecialName | MethodDef.RtSpecialName : 0)),
                Slot = MethodDef.InvalidSlot,
            };
            Owners[method] = array;
            return method;
        });
    }
}
