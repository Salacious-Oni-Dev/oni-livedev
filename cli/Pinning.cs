using Mono.Cecil;

namespace OniDev;

/// <summary>
/// Which types of a mod are PINNED: types whose live instances, prefabs or
/// registrations belong to the boot assembly and must never be duplicated by a reloaded copy.
/// A reloaded copy references these through the boot assembly and carries no definition of its
/// own.
///
///   Live kinds
///     component     derives from UnityEngine.Object (KMonoBehaviour, every MonoBehaviour,
///                   ScriptableObject)
///     statemachine  derives from StateMachine, StateMachine.Instance or StateMachine.BaseDef
///                   (GameStateMachine graphs, their instances and the Defs attached to prefabs)
///     serializable  [SerializationConfig] on the type, or any [Serialize] field (KSerialization
///                   binds saves to the boot type by FullName)
///     closure       nested inside a pinned type (lambda display classes, iterators), or the
///                   mod-defined type of a pinned type's field
///   Registration kinds (ran once at boot; any change needs a restart)
///     config        implements IBuildingConfig / IEntityConfig / IMultiEntityConfig
///     usermod       derives from KMod.UserMod2
/// </summary>
public enum PinKind { Component, StateMachine, Serializable, Closure, Config, UserMod }

public sealed class Pinning
{
    private static readonly HashSet<string> LiveBases = new(StringComparer.Ordinal)
    {
        "UnityEngine.Object", "StateMachine", "StateMachine/Instance", "StateMachine/BaseDef",
    };
    private static readonly HashSet<string> ConfigInterfaces = new(StringComparer.Ordinal)
    {
        "IBuildingConfig", "IEntityConfig", "IMultiEntityConfig",
    };

    public readonly Dictionary<TypeDefinition, PinKind> Pinned = new();
    public readonly List<string> Warnings = new();

    public bool IsPinned(TypeDefinition t) => t != null && Pinned.ContainsKey(t);

    public static bool IsRegistration(PinKind k) => k is PinKind.Config or PinKind.UserMod;

    public Pinning(ModuleDefinition module)
    {
        List<TypeDefinition> all = AllTypes(module).ToList();
        foreach (TypeDefinition t in all)
        {
            PinKind? k = RootKind(t);
            if (k.HasValue)
                Pinned[t] = k.Value;
        }

        // Closure: nested types of pinned types, and mod-defined field types of pinned types,
        // to a fixed point.
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (TypeDefinition t in Pinned.Keys.ToList())
            {
                foreach (TypeDefinition n in t.NestedTypes)
                    grew |= Add(n, PinKind.Closure);
                foreach (FieldDefinition f in t.Fields)
                    foreach (TypeDefinition ft in ModuleTypesIn(f.FieldType, module))
                        grew |= Add(ft, PinKind.Closure);
            }
        }
    }

    private bool Add(TypeDefinition t, PinKind k)
    {
        if (Pinned.ContainsKey(t))
            return false;
        Pinned[t] = k;
        return true;
    }

    public static IEnumerable<TypeDefinition> AllTypes(ModuleDefinition module)
    {
        var stack = new Stack<TypeDefinition>(module.Types);
        while (stack.Count > 0)
        {
            TypeDefinition t = stack.Pop();
            yield return t;
            foreach (TypeDefinition n in t.NestedTypes)
                stack.Push(n);
        }
    }

    /// <summary>Mod-defined TypeDefinitions mentioned by a type reference (element, generic args).</summary>
    private static IEnumerable<TypeDefinition> ModuleTypesIn(TypeReference r, ModuleDefinition module)
    {
        switch (r)
        {
            case null:
                yield break;
            case TypeDefinition d when d.Module == module:
                yield return d;
                yield break;
            case GenericInstanceType g:
                foreach (TypeDefinition x in ModuleTypesIn(g.ElementType, module)) yield return x;
                foreach (TypeReference a in g.GenericArguments)
                    foreach (TypeDefinition x in ModuleTypesIn(a, module)) yield return x;
                yield break;
            case TypeSpecification s:
                foreach (TypeDefinition x in ModuleTypesIn(s.ElementType, module)) yield return x;
                yield break;
        }
    }

    private PinKind? RootKind(TypeDefinition t)
    {
        if (t.CustomAttributes.Any(a => a.AttributeType.FullName == "KSerialization.SerializationConfig")
            || t.Fields.Any(f => f.CustomAttributes.Any(a => a.AttributeType.FullName == "KSerialization.Serialize")))
            return BaseKind(t) ?? PinKind.Serializable;
        return BaseKind(t);
    }

    /// <summary>Walks the base chain and interfaces through the resolver into the game assemblies.</summary>
    private PinKind? BaseKind(TypeDefinition t)
    {
        TypeDefinition cur = t;
        int guard = 0;
        while (cur != null && guard++ < 64)
        {
            foreach (InterfaceImplementation i in cur.Interfaces)
                if (ConfigInterfaces.Contains(i.InterfaceType.GetElementType().FullName))
                    return PinKind.Config;
            TypeReference b = cur.BaseType;
            if (b == null)
                return null;
            string bn = b.GetElementType().FullName;
            if (bn == "KMod.UserMod2")
                return PinKind.UserMod;
            if (LiveBases.Contains(bn))
                return bn == "UnityEngine.Object" ? PinKind.Component : PinKind.StateMachine;
            if (bn == "System.Object" || bn == "System.ValueType" || bn == "System.Enum")
                return null;
            try
            {
                cur = b.Resolve();
            }
            catch (AssemblyResolutionException e)
            {
                Warnings.Add($"{t.FullName}: cannot resolve base {bn} ({e.AssemblyReference.Name}); pinned conservatively");
                return PinKind.Component;
            }
            if (cur == null)
            {
                Warnings.Add($"{t.FullName}: base {bn} did not resolve; pinned conservatively");
                return PinKind.Component;
            }
        }
        return null;
    }
}
