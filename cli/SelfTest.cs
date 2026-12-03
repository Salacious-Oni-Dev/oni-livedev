using Mono.Cecil;
using Mono.Cecil.Cil;

namespace OniDev;

/// <summary>
/// Offline proof of the guard and the rewriter against REAL compiler output, with no game:
/// the test mod is built once per LIVEDEV_VARIANT_* fixture (testmod/LiveDevTest.csproj) and
/// every case checks a specific expectation. Run in a BUILD WINDOW; it is a handful of dotnet
/// builds.
///
///   determinism  two plain builds: guard OK, zero changed methods (Deterministic=true holds)
///   BODY         Helper bodies change: guard OK, changed lists both; the rewritten copy is
///                renamed, holds no LiveDevProbe definition, references the boot assembly,
///                ProbeAssembly's ldtoken points at the BOOT LiveDevProbe, and every boot
///                reference resolves against the boot file
///   NEWPATCH     a second patch class: guard OK, the new Postfix is "added"
///   FIELD        LiveDevProbe.probeValue int -> float: REFUSED (rule 2)
///   PROBEBODY    LiveDevProbe.Doubled body change: REFUSED (rule 5, Mode A)
///   NEWPINNED    a second serializable component: REFUSED (rule 1)
///
/// Mode B (the same fixtures plus LiveDevB's, guard run with modeB):
///   determinism  no redirects, no hoists
///   PROBEBODY    no longer refused: LiveDevProbe.Doubled is a pinned redirect target
///   FIELD        still REFUSED (a field change is never redirectable)
///   BUPDATE      LiveDevB.Update redirected; the copy carries a static clone whose `self` is the
///                BOOT LiveDevB, a manifest row with Update's boot token, no LiveDevB definition,
///                and every boot reference resolves
///   BLAMBDA      the lambda in the nested &lt;&gt;c class is redirected
///   BFINALLY     redirected, and the clone keeps its exception handler
///   BGETTER      get_Tiny redirected
///   BHOIST       Hoisted is hoisted (with a cross-assembly private-access warning) and Update
///                redirected; no call to LiveDevB::Hoisted is left in the copy
///   BGENERIC     REFUSED: generic method
///   BNEWLAMBDA   REFUSED: the new lambda is a new method used as a delegate
/// </summary>
public static class SelfTest
{
    public static int Run(Project p)
    {
        string root = Path.Combine(p.WorkDir, "selftest");
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(root);
        int fail = 0;
        void Check(string name, bool ok, string detail)
        {
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail != null ? "  -- " + detail : "")}");
            if (!ok) fail++;
        }

        string Build(string variant)
        {
            string outDir = Path.Combine(root, variant ?? "base");
            Builder.Result b = Builder.Build(p, restore: variant == null, variant: variant, outDir: outDir);
            if (!b.Ok)
                throw new UsageException($"selftest build {variant ?? "base"} failed:\n" + string.Join("\n", b.Errors) + (b.RawTail ?? ""));
            return Path.Combine(outDir, p.AssemblyName + ".dll");
        }

        string baseDll = Build(null);
        string base2Dir = Path.Combine(root, "base2");
        Directory.CreateDirectory(base2Dir);
        Builder.Result rb = Builder.Build(p, restore: false, outDir: base2Dir);
        if (!rb.Ok) throw new UsageException("selftest base2 build failed");
        string base2Dll = Path.Combine(base2Dir, p.AssemblyName + ".dll");

        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(p.LibDir);
        var rp = new ReaderParameters { AssemblyResolver = resolver, InMemory = true };
        GuardResult G(string next)
        {
            using ModuleDefinition b = ModuleDefinition.ReadModule(baseDll, rp);
            using ModuleDefinition n = ModuleDefinition.ReadModule(next, rp);
            return Guard.Check(b, n, null);
        }

        GuardResult det = G(base2Dll);
        Check("determinism: rebuild is guard-OK with 0 changed", det.Ok && det.Changed.Count == 0 && det.Added.Count == 0,
            $"refusals={det.Refusals.Count} changed=[{string.Join(", ", det.Changed)}]");

        using (ModuleDefinition bm = ModuleDefinition.ReadModule(baseDll, rp))
        {
            var pins = new Pinning(bm);
            var names = pins.Pinned.Keys.Select(t => t.FullName).ToList();
            Check("pinning: LiveDevProbe pinned, patch class and Helper not", names.Contains("LiveDevTest.LiveDevProbe")
                && !names.Contains("LiveDevTest.Game_Update_Patch") && !names.Contains("LiveDevTest.Helper"),
                "pinned=[" + string.Join(", ", names) + "]");
        }

        string bodyDll = Build("BODY");
        GuardResult body = G(bodyDll);
        Check("BODY: guard OK", body.Ok, string.Join(" | ", body.Refusals));
        Check("BODY: Marker and Compute reported changed",
            body.Changed.Any(m => m.Contains("Helper::Marker")) && body.Changed.Any(m => m.Contains("Helper::Compute")),
            "changed=[" + string.Join(", ", body.Changed) + "]");

        // Rewrite the BODY build the way a reload does, against the base build as the boot DLL.
        string copyPath = Path.Combine(root, p.AssemblyName + "-ld1.dll");
        using (ModuleDefinition next = ModuleDefinition.ReadModule(bodyDll, rp))
        using (ModuleDefinition boot = ModuleDefinition.ReadModule(baseDll, rp))
        {
            int removed = Rewriter.Rewrite(next, boot.Assembly.Name, p.AssemblyName + "-ld1");
            next.Write(copyPath);
            Check("BODY: rewrite removed the pinned definitions", removed >= 1, "removed=" + removed);
        }
        List<string> problems = Rewriter.Verify(copyPath, baseDll, p.LibDir);
        Check("BODY: every boot reference in the copy resolves", problems.Count == 0, string.Join(" | ", problems.Take(5)));
        using (ModuleDefinition copy = ModuleDefinition.ReadModule(copyPath, new ReaderParameters { AssemblyResolver = resolver, InMemory = true }))
        {
            Check("BODY: copy renamed", copy.Assembly.Name.Name == p.AssemblyName + "-ld1", copy.Assembly.Name.Name);
            Check("BODY: copy defines no LiveDevProbe", copy.GetType("LiveDevTest.LiveDevProbe") == null, null);
            Check("BODY: copy references the boot assembly", copy.AssemblyReferences.Any(r => r.Name == p.AssemblyName), null);
            MethodDefinition probe = copy.GetType("LiveDevTest.Helper")?.Methods.FirstOrDefault(m => m.Name == "ProbeAssembly");
            TypeReference tok = probe?.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Ldtoken)?.Operand as TypeReference;
            Check("BODY: typeof(LiveDevProbe) in the copy points at the boot assembly",
                tok != null && tok.Scope is AssemblyNameReference a && a.Name == p.AssemblyName,
                tok == null ? "no ldtoken found" : tok.FullName + " in " + tok.Scope.Name);
            Check("BODY: patch class is still in the copy (PatchAll finds it)", copy.GetType("LiveDevTest.Game_Update_Patch") != null, null);
        }

        // An unchanged rebuild also rewrites and verifies cleanly.
        string copy0 = Path.Combine(root, p.AssemblyName + "-ld0.dll");
        using (ModuleDefinition next = ModuleDefinition.ReadModule(base2Dll, rp))
        using (ModuleDefinition boot = ModuleDefinition.ReadModule(baseDll, rp))
        {
            Rewriter.Rewrite(next, boot.Assembly.Name, p.AssemblyName + "-ld0");
            next.Write(copy0);
        }
        List<string> problems0 = Rewriter.Verify(copy0, baseDll, p.LibDir);
        Check("determinism: unchanged rebuild rewrites and verifies", problems0.Count == 0, string.Join(" | ", problems0.Take(5)));

        GuardResult np = G(Build("NEWPATCH"));
        Check("NEWPATCH: guard OK, new Postfix added", np.Ok && np.Added.Any(m => m.Contains("Game_LateUpdate_Patch::Postfix")),
            "refusals=" + np.Refusals.Count + " added=[" + string.Join(", ", np.Added) + "]");

        string fieldDll = Build("FIELD");
        GuardResult field = G(fieldDll);
        Check("FIELD: REFUSED on probeValue int -> float", !field.Ok && field.Refusals.Any(r => r.Contains("probeValue")),
            string.Join(" | ", field.Refusals));

        string pbDll = Build("PROBEBODY");
        GuardResult pb = G(pbDll);
        Check("PROBEBODY: REFUSED on LiveDevProbe.Doubled body (Mode A)", !pb.Ok && pb.Refusals.Any(r => r.Contains("Doubled")),
            string.Join(" | ", pb.Refusals));

        GuardResult npin = G(Build("NEWPINNED"));
        Check("NEWPINNED: REFUSED on new serializable LiveDevProbe2", !npin.Ok && npin.Refusals.Any(r => r.Contains("LiveDevProbe2")),
            string.Join(" | ", npin.Refusals));

        // ---- Mode B ---------------------------------------------------------------------------
        GuardResult GB(string next)
        {
            using ModuleDefinition b = ModuleDefinition.ReadModule(baseDll, rp);
            using ModuleDefinition n = ModuleDefinition.ReadModule(next, rp);
            return Guard.Check(b, n, null, modeB: true);
        }
        string Plan(GuardResult g) =>
            $"refusals=[{string.Join(" | ", g.Refusals)}] targets=[{string.Join(", ", g.Plan.Targets.Select(t => t.FullName))}] hoists=[{string.Join(", ", g.Plan.Hoists.Select(h => h.FullName))}]";
        int BootToken(string type, string method)
        {
            using ModuleDefinition b = ModuleDefinition.ReadModule(baseDll, rp);
            return b.GetType(type).Methods.First(m => m.Name == method).MetadataToken.ToInt32();
        }

        // Emit + rewrite + verify, exactly as Pipeline does for a reload.
        (string path, List<string> rows, List<string> problems) Copy(string dll, GuardResult g, string name)
        {
            string path = Path.Combine(root, name + ".dll");
            List<string> rows;
            using (ModuleDefinition next = ModuleDefinition.ReadModule(dll, rp))
            using (ModuleDefinition boot = ModuleDefinition.ReadModule(baseDll, rp))
            {
                rows = Redirects.Emit(next, g.Plan);
                Rewriter.Rewrite(next, boot.Assembly.Name, name);
                next.Write(path);
            }
            return (path, rows, Rewriter.Verify(path, baseDll, p.LibDir));
        }

        GuardResult detB = GB(base2Dll);
        Check("B determinism: rebuild has no redirects and no hoists", detB.Ok && detB.Plan.Targets.Count == 0 && detB.Plan.Hoists.Count == 0, Plan(detB));

        GuardResult pbB = GB(pbDll);
        Check("B PROBEBODY: Doubled is a pinned redirect target, not a refusal",
            pbB.Ok && pbB.Plan.Targets.Any(t => t.Pinned && t.MethodName == "Doubled"), Plan(pbB));

        GuardResult fieldB = GB(fieldDll);
        Check("B FIELD: still REFUSED", !fieldB.Ok && fieldB.Refusals.Any(r => r.Contains("probeValue")), Plan(fieldB));

        string bupDll = Build("BUPDATE");
        GuardResult bup = GB(bupDll);
        Check("Update marker check: guard OK, LiveDevB.Update redirected",
            bup.Ok && bup.Plan.Targets.Count == 1 && bup.Plan.Targets[0].MethodName == "Update" && bup.Plan.Targets[0].Pinned, Plan(bup));
        if (bup.Ok)
        {
            (string path, List<string> rows, List<string> probs) = Copy(bupDll, bup, p.AssemblyName + "-ldB1");
            int tok = BootToken("LiveDevTest.LiveDevB", "Update");
            Check("Update marker check: one manifest row naming Update's boot token",
                rows.Count == 1 && rows[0].StartsWith($"{tok:x8}\tLiveDevTest.LiveDevB\tUpdate\t"), string.Join(" / ", rows));
            Check("Update marker check: every boot reference in the copy resolves", probs.Count == 0, string.Join(" | ", probs.Take(5)));
            using ModuleDefinition copy = ModuleDefinition.ReadModule(path, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
            TypeDefinition holder = copy.GetType(Redirects.HolderName);
            MethodDefinition clone = holder?.Methods.FirstOrDefault();
            Check("Update marker check: the copy defines no LiveDevB", copy.GetType("LiveDevTest.LiveDevB") == null, null);
            Check("Update marker check: the clone is static and its `self` is the BOOT LiveDevB",
                clone != null && clone.IsStatic && clone.Parameters.Count == 1
                && clone.Parameters[0].ParameterType.FullName == "LiveDevTest.LiveDevB"
                && clone.Parameters[0].ParameterType.Scope is AssemblyNameReference a && a.Name == p.AssemblyName,
                clone == null ? "no clone" : clone.FullName + " self in " + clone.Parameters.FirstOrDefault()?.ParameterType.Scope?.Name);
            Check("Update marker check: the clone carries the edited body",
                clone != null && clone.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "b1"), null);
            Check("Update marker check: the manifest resource is embedded",
                copy.Resources.OfType<EmbeddedResource>().Any(r => r.Name == Redirects.ManifestName), null);
        }

        GuardResult blam = GB(Build("BLAMBDA"));
        Check("B BLAMBDA: the lambda in <>c is redirected",
            blam.Ok && blam.Plan.Targets.Any(t => t.BootType.Contains("<>c") && t.Pinned), Plan(blam));

        string bfinDll = Build("BFINALLY");
        GuardResult bfin = GB(bfinDll);
        Check("B BFINALLY: Finally redirected", bfin.Ok && bfin.Plan.Targets.Any(t => t.MethodName == "Finally"), Plan(bfin));
        if (bfin.Ok)
        {
            (string path, List<string> _, List<string> probs) = Copy(bfinDll, bfin, p.AssemblyName + "-ldB2");
            using ModuleDefinition copy = ModuleDefinition.ReadModule(path, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
            MethodDefinition clone = copy.GetType(Redirects.HolderName)?.Methods.FirstOrDefault();
            Check("B BFINALLY: the clone keeps its finally handler and verifies",
                clone != null && clone.Body.ExceptionHandlers.Count == 1 && clone.Body.ExceptionHandlers[0].HandlerType == ExceptionHandlerType.Finally && probs.Count == 0,
                string.Join(" | ", probs.Take(3)));
        }

        GuardResult bget = GB(Build("BGETTER"));
        Check("B BGETTER: get_Tiny redirected", bget.Ok && bget.Plan.Targets.Any(t => t.MethodName == "get_Tiny"), Plan(bget));

        string bhoDll = Build("BHOIST");
        GuardResult bho = GB(bhoDll);
        Check("B BHOIST: Hoisted is hoisted and Update redirected",
            bho.Ok && bho.Plan.Hoists.Any(h => h.FullName.Contains("::Hoisted")) && bho.Plan.Targets.Any(t => t.MethodName == "Update"), Plan(bho));
        Check("B BHOIST: the hoist's private access to `secret` is warned about",
            bho.Warnings.Any(w => w.Contains("Hoisted") && w.Contains("secret")), string.Join(" | ", bho.Warnings));
        if (bho.Ok)
        {
            (string path, List<string> _, List<string> probs) = Copy(bhoDll, bho, p.AssemblyName + "-ldB3");
            using ModuleDefinition copy = ModuleDefinition.ReadModule(path, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
            bool stale = Pinning.AllTypes(copy).SelectMany(t => t.Methods).Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions).Any(i => i.Operand is MethodReference r && r.Name == "Hoisted");
            Check("B BHOIST: no call to LiveDevB::Hoisted is left, and the copy verifies", !stale && probs.Count == 0,
                string.Join(" | ", probs.Take(3)));
        }

        GuardResult bgen = GB(Build("BGENERIC"));
        Check("B BGENERIC: REFUSED (generic)", !bgen.Ok && bgen.Refusals.Any(r => r.Contains("Echo") && r.Contains("generic")), Plan(bgen));

        GuardResult bnl = GB(Build("BNEWLAMBDA"));
        Check("B BNEWLAMBDA: REFUSED (a new lambda is a new delegate target)", !bnl.Ok && bnl.Refusals.Any(r => r.Contains("delegate")), Plan(bnl));

        Console.WriteLine(fail == 0 ? "SELFTEST PASS" : $"SELFTEST FAIL ({fail})");
        return fail == 0 ? 0 : 1;
    }
}
