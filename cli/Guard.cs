using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace OniDev;

/// <summary>
/// The reload guard. It compares the NEW build against the BOOT
/// DLL, the exact file ONI loaded at startup. Comparing against the previous reload would be
/// wrong: pinned types never move past boot, so a change that a previous reload "carried" is
/// still not live.
///
/// REFUSE (nothing is staged; the previous version stays active):
///   1. a pinned type was added                  (new component / serializable / config / SM)
///   2. a pinned type's shape changed            (base, interfaces, type attributes, generic
///                                                params, any field, the set of method signatures)
///   3. a method body of a registration type changed (config, UserMod2: ran once at boot)
///   4. a pinned type was removed
///   5. Mode A: a method body of a LIVE pinned type changed (component, state machine,
///      serializable, closure): live instances are boot-typed and would keep the old body.
///      Mode B (the default): the boot method is REDIRECTED to the new body
///      instead, and only a method Mode B cannot carry (<see cref="Redirects.Ineligible"/>) is
///      refused. A new private/internal method of a live pinned type is HOISTED
///      (<see cref="Redirects.Hoistable"/>) instead of being a rule-2 "method added".
///   6. a pinned type is generic (v1 cannot retarget it safely)
///
/// REPORT (not a refusal):
///   changed  non-pinned methods whose IL differs from the PREVIOUS build (what this reload changes)
///   partial  changed non-pinned methods that BOOT pinned code also calls: those call sites run
///            boot code and keep the old body (Mode A, or a method Mode B cannot redirect)
///   plan     Mode B: the boot methods redirected and the methods hoisted
/// </summary>
public sealed class GuardResult
{
    public readonly List<string> Refusals = new();
    public readonly List<string> Changed = new();
    public readonly List<string> Added = new();
    public readonly List<string> Removed = new();
    public readonly List<string> Partial = new();
    public readonly List<string> Warnings = new();
    public readonly RedirectPlan Plan = new();
    public bool Ok => Refusals.Count == 0;
}

public static class Guard
{
    public static GuardResult Check(ModuleDefinition boot, ModuleDefinition next, ModuleDefinition previous, bool modeB = false)
    {
        var r = new GuardResult();
        var bootPins = new Pinning(boot);
        var nextPins = new Pinning(next);
        r.Warnings.AddRange(bootPins.Warnings.Select(w => "boot: " + w));
        r.Warnings.AddRange(nextPins.Warnings.Select(w => "new: " + w));

        Dictionary<string, (TypeDefinition t, PinKind k)> bootByName = bootPins.Pinned.ToDictionary(kv => kv.Key.FullName, kv => (kv.Key, kv.Value));
        Dictionary<string, (TypeDefinition t, PinKind k)> nextByName = nextPins.Pinned.ToDictionary(kv => kv.Key.FullName, kv => (kv.Key, kv.Value));

        foreach (string name in nextByName.Keys.Except(bootByName.Keys).OrderBy(n => n))
            r.Refusals.Add($"{name}: new {Describe(nextByName[name].k)} type (rule 1: a type with live instances, a save binding or a boot registration cannot be added to a running game)");
        foreach (string name in bootByName.Keys.Except(nextByName.Keys).OrderBy(n => n))
            r.Refusals.Add($"{name}: {Describe(bootByName[name].k)} type removed (rule 4)");

        foreach (string name in nextByName.Keys.Intersect(bootByName.Keys).OrderBy(n => n))
        {
            (TypeDefinition bt, PinKind bk) = bootByName[name];
            (TypeDefinition nt, PinKind nk) = nextByName[name];
            if (nt.HasGenericParameters)
                r.Refusals.Add($"{name}: generic {Describe(nk)} type (rule 6: v1 cannot pin generic types)");

            // Mode B: new methods of a live pinned type that can be hoisted are not a shape change.
            // `hoist` ends up as every new method already accounted for, so ShapeDiff skips them.
            var hoist = new HashSet<string>(StringComparer.Ordinal);
            if (modeB && !Pinning.IsRegistration(nk))
            {
                var bootMethods = bt.Methods.Select(m => m.FullName).ToHashSet();
                foreach (MethodDefinition nm in nt.Methods.Where(m => !bootMethods.Contains(m.FullName)))
                {
                    string why = Redirects.Hoistable(nm);
                    if (why != null)
                        continue; // refused just below, with its reason
                    hoist.Add(nm.FullName);
                    var h = new HoistTarget { FullName = nm.FullName, NonPublicUses = Redirects.NonPublicPinnedUses(nm, nextPins) };
                    r.Plan.Hoists.Add(h);
                    foreach (string u in h.NonPublicUses)
                        r.Warnings.Add($"{nm.FullName} is hoisted and runs from the copy assembly, so its use of non-public {u} is a cross-assembly access (UNVERIFIED on Unity's Mono until the access-check run)");
                }
                // The rest are refused here, with the reason, instead of as a bare rule-2 "method added".
                var explained = new HashSet<string>(hoist, StringComparer.Ordinal);
                foreach (MethodDefinition nm in nt.Methods.Where(m => !bootMethods.Contains(m.FullName) && !hoist.Contains(m.FullName)))
                {
                    r.Refusals.Add($"{name}.{nm.Name}: method added and Mode B cannot hoist it: {Redirects.Hoistable(nm)} (rule 2)");
                    explained.Add(nm.FullName);
                }
                hoist = explained;
            }
            foreach (string diff in ShapeDiff(bt, nt, hoist))
                r.Refusals.Add($"{name}: {diff} ({Describe(nk)} type: layout and members are fixed once loaded{(nk == PinKind.Serializable || HasSerialize(bt) ? ", and saved by name" : "")}; rule 2)");
            foreach (MethodDefinition nm in nt.Methods)
            {
                MethodDefinition bm = bt.Methods.FirstOrDefault(m => m.FullName == nm.FullName);
                if (bm == null || BodyPrint(bm) == BodyPrint(nm))
                    continue;
                if (Pinning.IsRegistration(nk))
                    r.Refusals.Add($"{name}.{nm.Name}: body changed (rule 3: {Describe(nk)} code ran once at boot)");
                else if (!modeB)
                    r.Refusals.Add($"{name}.{nm.Name}: body changed (rule 5, Mode A: live {Describe(nk)} instances are the boot type and would keep running the old body)");
                else if (Redirects.Ineligible(nm) is string why)
                    r.Refusals.Add($"{name}.{nm.Name}: body changed and Mode B cannot redirect it: {why}");
                else
                    r.Plan.Targets.Add(Target(bm, pinned: true));
            }
        }

        // What this reload changes, compared with the previous build (or the boot one).
        ModuleDefinition baseline = previous ?? boot;
        var basePins = previous == null ? bootPins : new Pinning(previous);
        Dictionary<string, MethodDefinition> baseMethods = Pinning.AllTypes(baseline)
            .Where(t => !basePins.IsPinned(t)).SelectMany(t => t.Methods).ToDictionary(m => m.FullName, m => m);
        var nextMethods = Pinning.AllTypes(next).Where(t => !nextPins.IsPinned(t)).SelectMany(t => t.Methods).ToList();
        foreach (MethodDefinition m in nextMethods)
        {
            if (!baseMethods.TryGetValue(m.FullName, out MethodDefinition old))
                r.Added.Add(m.FullName);
            else if (BodyPrint(old) != BodyPrint(m))
                r.Changed.Add(m.FullName);
        }
        var nextNames = nextMethods.Select(m => m.FullName).ToHashSet();
        r.Removed.AddRange(baseMethods.Keys.Where(k => !nextNames.Contains(k)).OrderBy(k => k));

        // Partial: a changed method that boot pinned code also calls.
        var changedSet = r.Changed.ToHashSet();
        foreach (var (bt, _) in bootByName.Values)
            foreach (MethodDefinition bm in bt.Methods.Where(m => m.HasBody))
                foreach (Instruction ins in bm.Body.Instructions)
                    if (ins.Operand is MethodReference callee && changedSet.Contains(callee.GetElementMethod().FullName))
                        r.Partial.Add($"{callee.FullName} is also called from boot code {bt.FullName}.{bm.Name}; that call site keeps the old body (Mode A)");

        // Mode B: a non-pinned method that boot pinned code calls directly, and whose body differs
        // from BOOT (not from the previous copy: an earlier reload's change is not live at that call
        // site either), is redirected in the boot assembly too. Only static methods: an instance
        // method's new body would read the copy type's fields off a boot-type `this`.
        if (modeB)
        {
            r.Partial.Clear();
            var nextAll = Pinning.AllTypes(next).Where(t => !nextPins.IsPinned(t)).SelectMany(t => t.Methods)
                .GroupBy(m => m.FullName).ToDictionary(g => g.Key, g => g.First());
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (bt, _) in bootByName.Values)
                foreach (MethodDefinition caller in bt.Methods.Where(m => m.HasBody))
                    foreach (Instruction ins in caller.Body.Instructions)
                    {
                        if (ins.Operand is not MethodReference callee || callee is GenericInstanceMethod)
                            continue;
                        MethodDefinition bm = callee as MethodDefinition;
                        if (bm == null || bm.Module != boot || bootPins.IsPinned(bm.DeclaringType) || !seen.Add(bm.FullName))
                            continue;
                        if (!nextAll.TryGetValue(bm.FullName, out MethodDefinition nm) || BodyPrint(bm) == BodyPrint(nm))
                            continue;
                        string why = !bm.IsStatic ? "an instance method of a non-pinned type is not redirected" : Redirects.Ineligible(nm);
                        if (why != null)
                            r.Partial.Add($"{bm.FullName} is called from boot code {bt.FullName}.{caller.Name} and keeps its boot body there: {why}");
                        else
                            r.Plan.Targets.Add(Target(bm, pinned: false));
                    }
        }
        r.Partial.Sort(StringComparer.Ordinal);
        return r;
    }

    private static RedirectTarget Target(MethodDefinition bootMethod, bool pinned) => new()
    {
        FullName = bootMethod.FullName,
        BootToken = bootMethod.MetadataToken.ToInt32(),
        BootType = bootMethod.DeclaringType.FullName.Replace('/', '+'),
        MethodName = bootMethod.Name,
        Pinned = pinned,
    };

    private static string Describe(PinKind k) => k switch
    {
        PinKind.Component => "component",
        PinKind.StateMachine => "state-machine",
        PinKind.Serializable => "serializable",
        PinKind.Closure => "pinned (nested/field-closure)",
        PinKind.Config => "prefab/config",
        PinKind.UserMod => "UserMod2",
        _ => k.ToString(),
    };

    private static bool HasSerialize(TypeDefinition t) =>
        t.Fields.Any(f => f.CustomAttributes.Any(a => a.AttributeType.FullName == "KSerialization.Serialize"));

    private static IEnumerable<string> ShapeDiff(TypeDefinition a, TypeDefinition b, HashSet<string> hoisted)
    {
        if (a.BaseType?.FullName != b.BaseType?.FullName)
            yield return $"base type {a.BaseType?.FullName} -> {b.BaseType?.FullName}";
        string ia = string.Join(",", a.Interfaces.Select(i => i.InterfaceType.FullName).OrderBy(x => x));
        string ib = string.Join(",", b.Interfaces.Select(i => i.InterfaceType.FullName).OrderBy(x => x));
        if (ia != ib)
            yield return $"interfaces [{ia}] -> [{ib}]";
        if (a.Attributes != b.Attributes)
            yield return $"type attributes {a.Attributes} -> {b.Attributes}";
        if (Attrs(a.CustomAttributes) != Attrs(b.CustomAttributes))
            yield return $"type custom attributes [{Attrs(a.CustomAttributes)}] -> [{Attrs(b.CustomAttributes)}]";
        if (a.GenericParameters.Count != b.GenericParameters.Count)
            yield return "generic parameters changed";

        var fa = a.Fields.ToDictionary(f => f.Name);
        var fb = b.Fields.ToDictionary(f => f.Name);
        foreach (string n in fb.Keys.Except(fa.Keys))
            yield return $"field '{n}' added ({fb[n].FieldType.FullName})";
        foreach (string n in fa.Keys.Except(fb.Keys))
            yield return $"field '{n}' removed";
        foreach (string n in fa.Keys.Intersect(fb.Keys))
        {
            FieldDefinition x = fa[n], y = fb[n];
            if (x.FieldType.FullName != y.FieldType.FullName)
                yield return $"field '{n}' changed {x.FieldType.FullName} -> {y.FieldType.FullName}";
            if (x.Attributes != y.Attributes)
                yield return $"field '{n}' attributes {x.Attributes} -> {y.Attributes}";
            if (Attrs(x.CustomAttributes) != Attrs(y.CustomAttributes))
                yield return $"field '{n}' custom attributes [{Attrs(x.CustomAttributes)}] -> [{Attrs(y.CustomAttributes)}]";
        }
        // Field ORDER is layout for sequential types (structs): report a pure reorder too.
        if (string.Join(",", a.Fields.Select(f => f.Name)) != string.Join(",", b.Fields.Select(f => f.Name))
            && fa.Keys.ToHashSet().SetEquals(fb.Keys))
            yield return "field order changed";

        var ma = a.Methods.Select(m => m.FullName).ToHashSet();
        var mb = b.Methods.Select(m => m.FullName).ToHashSet();
        foreach (string m in mb.Except(ma).Where(x => !hoisted.Contains(x)).OrderBy(x => x))
            yield return $"method added {m}";
        foreach (string m in ma.Except(mb).OrderBy(x => x))
            yield return $"method removed {m}";
    }

    private static string Attrs(IEnumerable<CustomAttribute> attrs) =>
        string.Join(";", attrs.Select(c => c.AttributeType.FullName + "(" +
            string.Join(",", c.ConstructorArguments.Select(a => ArgText(a))) + ")").OrderBy(x => x));

    private static string ArgText(CustomAttributeArgument a) => a.Value switch
    {
        null => "null",
        TypeReference t => "typeof(" + t.FullName + ")",
        CustomAttributeArgument[] arr => "[" + string.Join(",", arr.Select(ArgText)) + "]",
        CustomAttributeArgument inner => ArgText(inner),
        _ => a.Value.ToString(),
    };

    /// <summary>
    /// A stable text fingerprint of a method body: opcodes, operands by full name, branch targets
    /// by instruction index, locals and handlers. Built with Deterministic=true, an unchanged
    /// method prints identically from build to build.
    /// </summary>
    public static string BodyPrint(MethodDefinition m)
    {
        if (!m.HasBody)
            return "<no body>";
        var sb = new StringBuilder();
        MethodBody body = m.Body;
        var index = new Dictionary<Instruction, int>();
        for (int i = 0; i < body.Instructions.Count; i++)
            index[body.Instructions[i]] = i;
        foreach (VariableDefinition v in body.Variables)
            sb.Append("L:").Append(v.VariableType.FullName).Append(';');
        sb.Append("init:").Append(body.InitLocals).Append(';');
        foreach (Instruction ins in body.Instructions)
        {
            sb.Append(ins.OpCode.Name);
            switch (ins.Operand)
            {
                case null: break;
                case Instruction target: sb.Append(" @").Append(index[target]); break;
                case Instruction[] targets: sb.Append(" @[").Append(string.Join(",", targets.Select(t => index[t]))).Append(']'); break;
                case MemberReference mr: sb.Append(' ').Append(mr.FullName); break;
                case VariableDefinition vd: sb.Append(" v").Append(vd.Index); break;
                case ParameterDefinition pd: sb.Append(" p").Append(pd.Index); break;
                case string s: sb.Append(" \"").Append(s).Append('"'); break;
                default: sb.Append(' ').Append(Convert.ToString(ins.Operand, System.Globalization.CultureInfo.InvariantCulture)); break;
            }
            sb.Append('\n');
        }
        foreach (ExceptionHandler h in body.ExceptionHandlers)
            sb.Append("EH:").Append(h.HandlerType).Append(' ').Append(h.CatchType?.FullName)
              .Append(' ').Append(h.TryStart == null ? -1 : index[h.TryStart])
              .Append(' ').Append(h.HandlerStart == null ? -1 : index[h.HandlerStart]).Append('\n');
        return sb.ToString();
    }
}
