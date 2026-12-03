using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Collections.Generic;

namespace OniDev;

/// <summary>
/// Turns a fresh build into a reloadable COPY:
///   * renames the assembly (and module) to &lt;Name&gt;-ld&lt;N&gt;. Mono would otherwise hand back
///     the already-loaded boot assembly (the BepInEx ScriptEngine rename pattern; LGPL, pattern
///     only, no code taken);
///   * PINS: every reference to a pinned type, or to a member of one, is retargeted to the BOOT
///     assembly, and the copy's own definitions of pinned types are deleted. Without this,
///     `GetComponent&lt;MyComp&gt;()` in a reloaded patch would ask for the copy's unrelated MyComp
///     and find null on every live object.
///
/// Retargeting covers everywhere a type can be named: base types, interfaces, generic
/// constraints, fields, properties, events, signatures, locals, catch types, every instruction
/// operand (types, methods, fields, call sites), method overrides, and custom attributes
/// (constructor, and typeof() arguments: [HarmonyPatch(typeof(MyComp))] is the common one).
/// Anything missed makes Cecil's writer throw ("member is declared in another module"), and the
/// result is then checked by <see cref="Verify"/>, so a gap is a refusal, never a bad copy.
/// </summary>
public sealed class Rewriter
{
    private readonly ModuleDefinition module;
    private readonly Pinning pins;
    private readonly AssemblyNameReference bootRef;
    private readonly Dictionary<TypeDefinition, TypeReference> typeMap = new();

    private Rewriter(ModuleDefinition module, Pinning pins, AssemblyNameReference bootRef)
    {
        this.module = module;
        this.pins = pins;
        this.bootRef = bootRef;
    }

    /// <summary>Rewrites <paramref name="module"/> in place. Returns the number of pinned types removed.</summary>
    public static int Rewrite(ModuleDefinition module, AssemblyNameDefinition bootName, string copyName)
    {
        var pins = new Pinning(module);
        var bootRef = new AssemblyNameReference(bootName.Name, bootName.Version)
        {
            PublicKeyToken = bootName.PublicKeyToken,
            Culture = bootName.Culture,
        };
        module.AssemblyReferences.Add(bootRef);
        var rw = new Rewriter(module, pins, bootRef);
        rw.Run();

        // Delete the pinned definitions (nested pinned types go with their pinned parent).
        int removed = 0;
        foreach (TypeDefinition t in pins.Pinned.Keys.ToList())
        {
            if (t.DeclaringType == null)
            {
                module.Types.Remove(t);
                removed++;
            }
            else if (!pins.IsPinned(t.DeclaringType))
            {
                t.DeclaringType.NestedTypes.Remove(t);
                removed++;
            }
        }

        module.Assembly.Name.Name = copyName;
        module.Name = copyName + ".dll";
        module.Mvid = Guid.NewGuid();
        return removed;
    }

    private void Run()
    {
        foreach (CustomAttribute a in module.Assembly.CustomAttributes) FixAttr(a);
        foreach (CustomAttribute a in module.CustomAttributes) FixAttr(a);

        foreach (TypeDefinition t in Pinning.AllTypes(module).ToList())
        {
            if (pins.IsPinned(t))
                continue; // deleted afterwards; its own body is never written
            if (t.BaseType != null) t.BaseType = Fix(t.BaseType);
            foreach (InterfaceImplementation i in t.Interfaces)
            {
                i.InterfaceType = Fix(i.InterfaceType);
                foreach (CustomAttribute a in i.CustomAttributes) FixAttr(a);
            }
            FixGenericParams(t.GenericParameters);
            foreach (CustomAttribute a in t.CustomAttributes) FixAttr(a);

            foreach (FieldDefinition f in t.Fields)
            {
                f.FieldType = Fix(f.FieldType);
                foreach (CustomAttribute a in f.CustomAttributes) FixAttr(a);
            }
            foreach (PropertyDefinition p in t.Properties)
            {
                p.PropertyType = Fix(p.PropertyType);
                foreach (ParameterDefinition pd in p.Parameters) pd.ParameterType = Fix(pd.ParameterType);
                foreach (CustomAttribute a in p.CustomAttributes) FixAttr(a);
            }
            foreach (EventDefinition e in t.Events)
            {
                e.EventType = Fix(e.EventType);
                foreach (CustomAttribute a in e.CustomAttributes) FixAttr(a);
            }
            foreach (MethodDefinition m in t.Methods)
                FixMethod(m);
        }
    }

    private void FixMethod(MethodDefinition m)
    {
        m.ReturnType = Fix(m.ReturnType);
        foreach (CustomAttribute a in m.CustomAttributes) FixAttr(a);
        foreach (CustomAttribute a in m.MethodReturnType.CustomAttributes) FixAttr(a);
        foreach (ParameterDefinition p in m.Parameters)
        {
            p.ParameterType = Fix(p.ParameterType);
            foreach (CustomAttribute a in p.CustomAttributes) FixAttr(a);
        }
        FixGenericParams(m.GenericParameters);
        for (int i = 0; i < m.Overrides.Count; i++)
            m.Overrides[i] = FixM(m.Overrides[i]);
        if (!m.HasBody)
            return;
        foreach (VariableDefinition v in m.Body.Variables)
            v.VariableType = Fix(v.VariableType);
        foreach (ExceptionHandler h in m.Body.ExceptionHandlers)
            if (h.CatchType != null) h.CatchType = Fix(h.CatchType);
        foreach (Instruction ins in m.Body.Instructions)
        {
            switch (ins.Operand)
            {
                case TypeReference tr: ins.Operand = Fix(tr); break;
                case MethodReference mr: ins.Operand = FixM(mr); break;
                case FieldReference fr: ins.Operand = FixF(fr); break;
                case CallSite cs:
                    cs.ReturnType = Fix(cs.ReturnType);
                    foreach (ParameterDefinition p in cs.Parameters) p.ParameterType = Fix(p.ParameterType);
                    break;
            }
        }
    }

    private void FixGenericParams(Collection<GenericParameter> gps)
    {
        foreach (GenericParameter gp in gps)
        {
            foreach (GenericParameterConstraint c in gp.Constraints)
            {
                c.ConstraintType = Fix(c.ConstraintType);
                foreach (CustomAttribute a in c.CustomAttributes) FixAttr(a);
            }
            foreach (CustomAttribute a in gp.CustomAttributes) FixAttr(a);
        }
    }

    private void FixAttr(CustomAttribute a)
    {
        a.Constructor = FixM(a.Constructor);
        for (int i = 0; i < a.ConstructorArguments.Count; i++)
            a.ConstructorArguments[i] = FixArg(a.ConstructorArguments[i]);
        for (int i = 0; i < a.Fields.Count; i++)
            a.Fields[i] = new CustomAttributeNamedArgument(a.Fields[i].Name, FixArg(a.Fields[i].Argument));
        for (int i = 0; i < a.Properties.Count; i++)
            a.Properties[i] = new CustomAttributeNamedArgument(a.Properties[i].Name, FixArg(a.Properties[i].Argument));
    }

    private CustomAttributeArgument FixArg(CustomAttributeArgument arg)
    {
        object v = arg.Value switch
        {
            TypeReference tr => Fix(tr),
            CustomAttributeArgument inner => FixArg(inner),
            CustomAttributeArgument[] arr => arr.Select(FixArg).ToArray(),
            _ => arg.Value,
        };
        return new CustomAttributeArgument(Fix(arg.Type), v);
    }

    /// <summary>The boot-assembly reference standing in for a pinned definition.</summary>
    private TypeReference Ref(TypeDefinition d)
    {
        if (typeMap.TryGetValue(d, out TypeReference r))
            return r;
        r = new TypeReference(d.DeclaringType == null ? d.Namespace : "", d.Name, module, bootRef, d.IsValueType);
        typeMap[d] = r;
        if (d.DeclaringType != null)
            r.DeclaringType = Ref(d.DeclaringType);
        return r;
    }

    public TypeReference Fix(TypeReference t)
    {
        switch (t)
        {
            case null:
                return null;
            case TypeDefinition d:
                return pins.IsPinned(d) ? Ref(d) : d;
            case GenericInstanceType g:
            {
                TypeReference e = Fix(g.ElementType);
                var args = g.GenericArguments.Select(Fix).ToList();
                if (ReferenceEquals(e, g.ElementType) && args.SequenceEqual(g.GenericArguments))
                    return g;
                var ng = new GenericInstanceType(e);
                foreach (TypeReference a in args) ng.GenericArguments.Add(a);
                return ng;
            }
            case ArrayType a:
            {
                TypeReference e = Fix(a.ElementType);
                return ReferenceEquals(e, a.ElementType) ? a : new ArrayType(e, a.Rank);
            }
            case ByReferenceType b:
            {
                TypeReference e = Fix(b.ElementType);
                return ReferenceEquals(e, b.ElementType) ? b : new ByReferenceType(e);
            }
            case PointerType p:
            {
                TypeReference e = Fix(p.ElementType);
                return ReferenceEquals(e, p.ElementType) ? p : new PointerType(e);
            }
            case PinnedType pt:
            {
                TypeReference e = Fix(pt.ElementType);
                return ReferenceEquals(e, pt.ElementType) ? pt : new PinnedType(e);
            }
            case RequiredModifierType rm:
            {
                TypeReference e = Fix(rm.ElementType);
                TypeReference mod = Fix(rm.ModifierType);
                return ReferenceEquals(e, rm.ElementType) && ReferenceEquals(mod, rm.ModifierType) ? rm : new RequiredModifierType(mod, e);
            }
            case OptionalModifierType om:
            {
                TypeReference e = Fix(om.ElementType);
                TypeReference mod = Fix(om.ModifierType);
                return ReferenceEquals(e, om.ElementType) && ReferenceEquals(mod, om.ModifierType) ? om : new OptionalModifierType(mod, e);
            }
            default:
                return t; // GenericParameter, external TypeReference, SentinelType, FunctionPointerType
        }
    }

    public MethodReference FixM(MethodReference m)
    {
        switch (m)
        {
            case null:
                return null;
            case GenericInstanceMethod gim:
            {
                MethodReference e = FixM(gim.ElementMethod);
                var args = gim.GenericArguments.Select(Fix).ToList();
                if (ReferenceEquals(e, gim.ElementMethod) && args.SequenceEqual(gim.GenericArguments))
                    return gim;
                var ng = new GenericInstanceMethod(e);
                foreach (TypeReference a in args) ng.GenericArguments.Add(a);
                return ng;
            }
            case MethodDefinition md:
                return pins.IsPinned(md.DeclaringType) ? CloneRef(md, Ref(md.DeclaringType), retargetSig: true) : md;
            default:
            {
                TypeReference decl = Fix(m.DeclaringType);
                TypeReference ret = Fix(m.ReturnType);
                bool paramsChange = m.Parameters.Any(p => !ReferenceEquals(Fix(p.ParameterType), p.ParameterType));
                if (ReferenceEquals(decl, m.DeclaringType) && ReferenceEquals(ret, m.ReturnType) && !paramsChange)
                    return m;
                return CloneRef(m, decl, retargetSig: true);
            }
        }
    }

    private MethodReference CloneRef(MethodReference src, TypeReference declaringType, bool retargetSig)
    {
        var r = new MethodReference(src.Name, src.ReturnType, declaringType)
        {
            HasThis = src.HasThis,
            ExplicitThis = src.ExplicitThis,
            CallingConvention = src.CallingConvention,
        };
        foreach (GenericParameter gp in src.GenericParameters)
            r.GenericParameters.Add(new GenericParameter(gp.Name, r));
        r.ReturnType = retargetSig ? Fix(src.ReturnType) : src.ReturnType;
        foreach (ParameterDefinition p in src.Parameters)
            r.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, retargetSig ? Fix(p.ParameterType) : p.ParameterType));
        return r;
    }

    public FieldReference FixF(FieldReference f)
    {
        switch (f)
        {
            case null:
                return null;
            case FieldDefinition fd:
                return pins.IsPinned(fd.DeclaringType) ? new FieldReference(fd.Name, Fix(fd.FieldType), Ref(fd.DeclaringType)) : fd;
            default:
            {
                TypeReference decl = Fix(f.DeclaringType);
                TypeReference ft = Fix(f.FieldType);
                if (ReferenceEquals(decl, f.DeclaringType) && ReferenceEquals(ft, f.FieldType))
                    return f;
                return new FieldReference(f.Name, ft, decl);
            }
        }
    }

    /// <summary>
    /// Re-reads a written copy and resolves every member reference that points into the boot
    /// assembly, against the BOOT file. Returns the ones that do not resolve: a non-empty list
    /// means the pin produced a reference the game would fail on (MissingMethodException at JIT),
    /// and the CLI refuses instead of staging it.
    /// </summary>
    public static List<string> Verify(string copyPath, string bootPath, string libDir)
    {
        var problems = new List<string>();
        using var resolver = new PinnedResolver(bootPath, libDir);
        using ModuleDefinition copy = ModuleDefinition.ReadModule(copyPath, new ReaderParameters { AssemblyResolver = resolver });
        string bootName = resolver.BootName;
        foreach (MemberReference mr in copy.GetMemberReferences())
        {
            if (mr.DeclaringType?.Scope is not AssemblyNameReference anr || anr.Name != bootName)
                continue;
            try
            {
                if (mr.Resolve() == null)
                    problems.Add("unresolved " + mr.FullName);
            }
            catch (Exception e)
            {
                problems.Add("unresolved " + mr.FullName + " (" + e.Message + ")");
            }
        }
        foreach (TypeReference tr in copy.GetTypeReferences())
        {
            if (tr.Scope is not AssemblyNameReference anr || anr.Name != bootName)
                continue;
            try
            {
                if (tr.Resolve() == null)
                    problems.Add("unresolved type " + tr.FullName);
            }
            catch (Exception e)
            {
                problems.Add("unresolved type " + tr.FullName + " (" + e.Message + ")");
            }
        }
        return problems;
    }
}

/// <summary>
/// A resolver that maps the boot assembly's simple name to the BOOT file explicitly (the new
/// build's own output folder holds a different file with the same name), and everything else
/// to the vendored game libraries.
/// </summary>
public sealed class PinnedResolver : DefaultAssemblyResolver
{
    private readonly AssemblyDefinition boot;
    public string BootName => boot.Name.Name;

    public PinnedResolver(string bootPath, string libDir)
    {
        AddSearchDirectory(libDir);
        foreach (string d in GetSearchDirectories().Where(d => d != libDir).ToList())
            RemoveSearchDirectory(d);
        boot = AssemblyDefinition.ReadAssembly(bootPath, new ReaderParameters { AssemblyResolver = this });
        RegisterAssembly(boot);
    }
}
