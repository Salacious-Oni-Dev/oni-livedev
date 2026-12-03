using Mono.Cecil;
using Mono.Cecil.Cil;

namespace OniDev;

/// <summary>
/// Mode B, "splice". Live game objects are
/// instances of the BOOT types, so a changed method on a pinned type only takes effect if the
/// boot method itself runs the new body. The CLI half, here:
///
///   * <see cref="Ineligible"/> / <see cref="Hoistable"/> decide, per method, whether Mode B can
///     carry the change (the guard calls them and turns a "no" into a precise refusal);
///   * <see cref="Emit"/> writes one static CLONE per target into a non-pinned holder type in the
///     copy: same body, with `this` as an explicit first parameter `self`. Argument slots line up
///     (an instance method's ldarg.0 is `this`, the clone's is `self`), so the body is copied as
///     is, and the Rewriter's normal pass then retargets every pinned reference in it to the
///     boot assembly;
///   * a manifest resource tells the host which boot method (by metadata token) takes which
///     clone's body. The host splices the clone's instructions into the boot method with a
///     Priority.First Harmony transpiler, owned by the mod's own Harmony id, so UnpatchAll(staticID)
///     removes it with the mod's patches and rollback needs nothing new.
///
/// The clone of a TARGET is never called: the host only reads its IL. A HOISTED method (a new
/// private/internal helper on a pinned type, which the boot type cannot gain at runtime) is
/// called, from the copy, and every call site in the copy is retargeted to it.
///
/// The redirect set is computed against BOOT, never against the previous copy: it is a pure
/// function of (boot, new build), so a reverted edit simply drops out of it.
/// </summary>
public static class Redirects
{
    public const string HolderName = "<LiveDev>Redirects";
    public const string ManifestName = "LiveDev.Redirects.txt";

    /// <summary>Why Mode B cannot carry a body change of this existing method, or null if it can.</summary>
    public static string Ineligible(MethodDefinition m)
    {
        if (m.IsConstructor)
            return m.IsStatic
                ? "a static constructor already ran; its new body would never run (restart)"
                : "a constructor runs once per object; v1 does not redirect constructors (restart)";
        if (m.HasGenericParameters || IsGenericContext(m.DeclaringType))
            return "generic code is shared on Mono; v1 does not redirect generic methods or methods of generic types (restart)";
        if (!m.HasBody || m.IsAbstract || m.IsPInvokeImpl || m.IsInternalCall)
            return "the method has no IL body to redirect";
        if (!m.IsStatic && m.DeclaringType.IsValueType)
            return "an instance method of a struct takes `this` by reference; v1 does not redirect it (restart)";
        if (m.CallingConvention == MethodCallingConvention.VarArg)
            return "varargs methods are not redirected";
        if (m.Parameters.Any(p => p.ParameterType.IsPointer || p.ParameterType.IsFunctionPointer))
            return "pointer parameters are not redirected in v1";
        if (m.Body.Instructions.Any(i => i.OpCode.Code is Code.Arglist or Code.Jmp or Code.Localloc))
            return "the body uses arglist/jmp/localloc, which v1 does not move";
        return null;
    }

    /// <summary>
    /// Why a method that exists only in the NEW build of a pinned type cannot be hoisted, or null
    /// if it can. Hoisting turns it into a static in the copy and retargets its call sites, so it
    /// must be reachable only through plain calls.
    /// </summary>
    public static string Hoistable(MethodDefinition m)
    {
        string why = Ineligible(m);
        if (why != null)
            return why;
        if (m.IsVirtual)
            return "a new virtual/override method changes the type's vtable, which is fixed once loaded";
        if (!(m.IsPrivate || m.IsAssembly || m.IsFamilyAndAssembly))
            return "only new private/internal methods can be hoisted (a public or protected one could be called from outside the mod)";
        if (m.IsGetter || m.IsSetter || m.IsAddOn || m.IsRemoveOn)
            return "a new property or event is a change to the type's members";
        foreach (TypeDefinition t in Pinning.AllTypes(m.Module))
            foreach (MethodDefinition caller in t.Methods.Where(x => x.HasBody))
                foreach (Instruction ins in caller.Body.Instructions)
                    if (ins.OpCode.Code is Code.Ldftn or Code.Ldvirtftn && ins.Operand is MethodReference r && SameMethod(r, m))
                        return $"it is used as a delegate (ldftn in {caller.DeclaringType.Name}.{caller.Name}); a new lambda or method group on a live type needs a restart";
        return null;
    }

    /// <summary>
    /// Non-public members of pinned types that a hoisted method touches. A hoisted method runs from
    /// the COPY assembly, so these are cross-assembly accesses into the boot assembly (unlike a
    /// spliced target, which runs inside Harmony's replacement method). Whether Unity's Mono checks
    /// them is the Monday access-check question; until then they are reported, not refused.
    /// </summary>
    public static List<string> NonPublicPinnedUses(MethodDefinition m, Pinning pins)
    {
        var uses = new List<string>();
        foreach (Instruction ins in m.Body.Instructions)
        {
            switch (ins.Operand)
            {
                case FieldDefinition f when pins.IsPinned(f.DeclaringType) && !f.IsPublic:
                    uses.Add(f.FullName);
                    break;
                case MethodDefinition md when pins.IsPinned(md.DeclaringType) && !md.IsPublic:
                    uses.Add(md.FullName);
                    break;
            }
        }
        return uses.Distinct().ToList();
    }

    private static bool IsGenericContext(TypeDefinition t)
    {
        for (; t != null; t = t.DeclaringType)
            if (t.HasGenericParameters)
                return true;
        return false;
    }

    private static bool SameMethod(MethodReference r, MethodDefinition m) =>
        ReferenceEquals(r, m) || (r.Name == m.Name && r.FullName == m.FullName);

    /// <summary>
    /// Writes the clones, retargets call sites of hoisted methods, and embeds the manifest.
    /// Runs on the NEW build BEFORE <see cref="Rewriter.Rewrite"/>, so the rewriter's pass over
    /// the (non-pinned) holder retargets every pinned reference the clones make. Returns the
    /// manifest rows, for the CLI's report.
    /// </summary>
    public static List<string> Emit(ModuleDefinition next, RedirectPlan plan)
    {
        var rows = new List<string>();
        if (plan.Targets.Count == 0 && plan.Hoists.Count == 0)
            return rows;

        var holder = new TypeDefinition("", HolderName,
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class,
            next.TypeSystem.Object);
        next.Types.Add(holder);

        Dictionary<string, MethodDefinition> byName = Pinning.AllTypes(next)
            .Where(t => t != holder)
            .SelectMany(t => t.Methods)
            .GroupBy(m => m.FullName)
            .ToDictionary(g => g.Key, g => g.First());

        MethodDefinition Find(string fullName) =>
            byName.TryGetValue(fullName, out MethodDefinition m)
                ? m
                : throw new InvalidOperationException("Mode B: the new build has no method " + fullName);

        // Hoists first: target bodies may call them, and the retarget pass below must see both.
        var hoisted = new Dictionary<MethodDefinition, MethodDefinition>();
        foreach (HoistTarget h in plan.Hoists)
        {
            MethodDefinition src = Find(h.FullName);
            h.CloneName = CloneName(src, src.MetadataToken.ToInt32());
            hoisted[src] = CloneStatic(src, h.CloneName, holder);
        }
        foreach (RedirectTarget r in plan.Targets)
        {
            MethodDefinition src = Find(r.FullName);
            r.CloneName = CloneName(src, r.BootToken);
            CloneStatic(src, r.CloneName, holder);
            rows.Add($"{r.BootToken:x8}\t{r.BootType}\t{r.MethodName}\t{r.CloneName}");
        }

        // Every call to a hoisted method, anywhere in the module (clones included), now calls its
        // static clone: `callvirt instance T::New(args)` and `call static clone(T self, args)` take
        // the same stack.
        if (hoisted.Count > 0)
            foreach (TypeDefinition t in Pinning.AllTypes(next))
                foreach (MethodDefinition m in t.Methods.Where(x => x.HasBody))
                    foreach (Instruction ins in m.Body.Instructions)
                        if (ins.OpCode.Code is Code.Call or Code.Callvirt && ins.Operand is MethodDefinition md
                            && hoisted.TryGetValue(md, out MethodDefinition clone))
                        {
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = clone;
                        }

        foreach (Resource old in next.Resources.Where(x => x.Name == ManifestName).ToList())
            next.Resources.Remove(old);
        string text = string.Join("\n", rows) + (rows.Count > 0 ? "\n" : "");
        next.Resources.Add(new EmbeddedResource(ManifestName, ManifestResourceAttributes.Public, System.Text.Encoding.UTF8.GetBytes(text)));
        return rows;
    }

    private static string CloneName(MethodDefinition m, int token)
    {
        string type = new string(m.DeclaringType.Name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
        string name = new string(m.Name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
        return $"__ld_{type}_{name}_{token:x8}";
    }

    /// <summary>
    /// A static copy of <paramref name="src"/> in <paramref name="holder"/>: instance methods gain
    /// a first parameter `self` of the declaring type, so every argument slot keeps its number.
    /// The body is deep-copied (a non-pinned target's original stays in the copy and keeps its own).
    /// </summary>
    private static MethodDefinition CloneStatic(MethodDefinition src, string name, TypeDefinition holder)
    {
        var dst = new MethodDefinition(name,
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            src.ReturnType);
        var argMap = new Dictionary<ParameterDefinition, ParameterDefinition>();
        if (src.HasThis)
        {
            var self = new ParameterDefinition("self", ParameterAttributes.None, src.DeclaringType);
            dst.Parameters.Add(self);
            argMap[src.Body.ThisParameter] = self;
        }
        foreach (ParameterDefinition p in src.Parameters)
        {
            var np = new ParameterDefinition(p.Name, p.Attributes, p.ParameterType);
            if (p.HasConstant) np.Constant = p.Constant;
            dst.Parameters.Add(np);
            argMap[p] = np;
        }
        holder.Methods.Add(dst);

        MethodBody from = src.Body;
        MethodBody to = dst.Body;
        to.InitLocals = from.InitLocals;
        to.MaxStackSize = from.MaxStackSize;
        var varMap = new Dictionary<VariableDefinition, VariableDefinition>();
        foreach (VariableDefinition v in from.Variables)
        {
            var nv = new VariableDefinition(v.VariableType);
            to.Variables.Add(nv);
            varMap[v] = nv;
        }

        var insMap = new Dictionary<Instruction, Instruction>();
        foreach (Instruction ins in from.Instructions)
        {
            Instruction copy = Instruction.Create(OpCodes.Nop);
            copy.OpCode = ins.OpCode;
            copy.Operand = ins.Operand;
            insMap[ins] = copy;
            to.Instructions.Add(copy);
        }
        foreach (Instruction copy in to.Instructions)
        {
            switch (copy.Operand)
            {
                case Instruction target:
                    copy.Operand = insMap[target];
                    break;
                case Instruction[] targets:
                    copy.Operand = targets.Select(x => insMap[x]).ToArray();
                    break;
                case VariableDefinition v:
                    copy.Operand = varMap[v];
                    break;
                case ParameterDefinition p:
                    copy.Operand = argMap.TryGetValue(p, out ParameterDefinition np)
                        ? np
                        : throw new InvalidOperationException($"Mode B: {src.FullName} names a parameter it does not own");
                    break;
            }
        }
        foreach (ExceptionHandler h in from.ExceptionHandlers)
        {
            to.ExceptionHandlers.Add(new ExceptionHandler(h.HandlerType)
            {
                CatchType = h.CatchType,
                TryStart = Map(insMap, h.TryStart),
                TryEnd = Map(insMap, h.TryEnd),
                HandlerStart = Map(insMap, h.HandlerStart),
                HandlerEnd = Map(insMap, h.HandlerEnd),
                FilterStart = Map(insMap, h.FilterStart),
            });
        }
        return dst;
    }

    private static Instruction Map(Dictionary<Instruction, Instruction> map, Instruction i) =>
        i == null ? null : map[i];
}

/// <summary>A boot method whose body the host replaces with its clone's.</summary>
public sealed class RedirectTarget
{
    public string FullName;     // Cecil full name, identical in the boot and the new build
    public int BootToken;       // the boot method's metadata token (the host resolves it in the boot module)
    public string BootType;     // reflection full name of the declaring type ('+' for nesting), for the host's check
    public string MethodName;
    public bool Pinned;         // false: a non-pinned method that boot code calls (Mode A's "partial")
    public string CloneName;    // filled by Emit
}

/// <summary>A new private/internal method of a pinned type, moved to a static in the copy.</summary>
public sealed class HoistTarget
{
    public string FullName;
    public string CloneName;    // filled by Emit
    public List<string> NonPublicUses = new();
}

public sealed class RedirectPlan
{
    public readonly List<RedirectTarget> Targets = new();
    public readonly List<HoistTarget> Hoists = new();
}
