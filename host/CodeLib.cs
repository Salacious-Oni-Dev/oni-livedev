using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace OniLiveDev.Code
{
    /// <summary>
    /// the code-editor libraries (the source reader, Roslyn and their dependencies) live in
    /// <c>&lt;OniLiveDev&gt;/lib/</c>, outside the mod root, so the mod loader never loads them at boot. They load on
    /// first use only, through <see cref="Install"/>'s AssemblyResolve, which answers only names that have a file
    /// in lib/ and runs only after the runtime's own probe failed (the game's Managed copies and, on a runtime that
    /// ships them, the .NET framework copies win). RULE: no source reader or Roslyn type appears in any field or member signature of
    /// this mod (KMod, Harmony and the live-channel verb lookup call GetTypes/GetMethods on it); they stay inside method
    /// bodies marked NoInlining, so nothing binds them before Install.
    /// </summary>
    public static class CodeLib
    {
        private static bool installed;
        private static readonly List<string> resolved = new List<string>();

        public static string LibDir => Path.Combine(Path.GetDirectoryName(typeof(CodeLib).Assembly.Location) ?? ".", "lib");

        public static void Install()
        {
            if (installed) return;
            installed = true;
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                string file = Path.Combine(LibDir, new AssemblyName(args.Name).Name + ".dll");
                if (!File.Exists(file)) return null;
                Assembly a = Assembly.LoadFrom(file);
                lock (resolved) resolved.Add(args.Name + " -> lib/" + Path.GetFileName(file) + " " + a.GetName().Version);
                return a;
            };
        }

        public static string[] Resolved() { lock (resolved) return resolved.ToArray(); }

        // The compile capability probe: 0 not started, 1 running, 2 done (canCompile and compileWhy then hold the answer).
        private static int probe;
        private static bool canCompile;
        private static string compileWhy;
        private static readonly ManualResetEvent probed = new ManualResetEvent(false);

        /// <summary>True once a probe has loaded Roslyn from lib/, compiled a trivial class in memory and loaded and run the
        /// result. The first read starts the probe on a worker thread (once per launch); until it ends this is false and
        /// <see cref="CompileChecked"/> is false. Asks what the runtime can do, never which runtime or host it is.</summary>
        public static bool CanCompile { get { StartProbe(); return Volatile.Read(ref probe) == 2 && canCompile; } }

        /// <summary>True once the compile probe has an answer.</summary>
        public static bool CompileChecked { get { StartProbe(); return Volatile.Read(ref probe) == 2; } }

        /// <summary>The probe's answer, waiting up to <paramref name="ms"/> for it (for callers that compile on their own
        /// thread at once, such as Rebuild at boot and the CODELIB checks). False on a timeout.</summary>
        public static bool WaitCanCompile(int ms)
        {
            StartProbe();
            probed.WaitOne(ms);
            return CanCompile;
        }

        /// <summary>Why <paramref name="what"/> cannot run now, in neutral terms: the probe is still checking, or what it
        /// found missing.</summary>
        public static string NoCompile(string what) =>
            !CompileChecked ? "checking whether this runtime can load the Roslyn compiler; try " + what + " again in a moment"
            : "this runtime cannot load the Roslyn compiler, so " + what + " is off" + (compileWhy != null ? " (" + compileWhy + ")" : "");

        private static void StartProbe()
        {
            if (Interlocked.CompareExchange(ref probe, 1, 0) != 0) return;
            string corlib;
            try
            {
                Install();
                // The game's own mscorlib, as the real builds compile against Managed/*.dll; else the loaded core library.
                corlib = Path.Combine(ManagedDir, "mscorlib.dll");
                if (!File.Exists(corlib)) corlib = typeof(object).Assembly.Location;
            }
            catch (Exception e) { Done(false, e.GetType().Name + ": " + e.Message); return; }
            try
            {
                new Thread(() =>
                {
                    bool ok = false;
                    string why;
                    try { why = CodeLibCompile.Probe(corlib); ok = why == null; }
                    catch (Exception e)
                    {
                        while (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
                        why = e.GetType().Name + ": " + e.Message;
                    }
                    Done(ok, why);
                }) { IsBackground = true, Name = "studio-compile-probe" }.Start();
            }
            catch (Exception e) { Done(false, "probe thread: " + e.Message); }
        }

        private static void Done(bool ok, string why)
        {
            canCompile = ok;
            compileWhy = why;
            Volatile.Write(ref probe, 2);
            probed.Set();
            LiveLog.Write("studio code: compile probe " + (ok ? "PASS: Roslyn loads, compiles and runs a test class" : "FAIL: " + why));
        }

        /// <summary>The runtime's own description (RuntimeInformation.FrameworkDescription), for logs.</summary>
        public static string RuntimeText
        {
            get
            {
                try { return System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription; }
                catch (Exception) { return "runtime " + Environment.Version; }
            }
        }

        /// <summary>The directory of the Assembly-CSharp the game actually loaded, else Unity's Managed.</summary>
        public static string ManagedDir
        {
            get
            {
                string loc = typeof(IBuildingConfig).Assembly.Location;
                return !string.IsNullOrEmpty(loc) ? Path.GetDirectoryName(loc) : Path.Combine(UnityEngine.Application.dataPath, "Managed");
            }
        }

        public static string GamePath(Assembly a) =>
            !string.IsNullOrEmpty(a.Location) ? a.Location : Path.Combine(ManagedDir, a.GetName().Name + ".dll");
    }

    /// <summary>The LOCAL-VERIFY rows, one line each, written to the LiveDev log.</summary>
    public static class CodeLibChecks
    {
        private static string decompiled;

        public static string Run()
        {
            var lines = new List<string>();
            void Row(string id, Func<string> check)
            {
                string r;
                try { r = check(); }
                catch (Exception e) { r = "FAIL " + Unwrap(e); }
                string line = "CODELIB " + id + " " + r;
                LiveLog.Write(line);
                lines.Add(line);
            }

            Row("env", () => "INFO " + CodeLib.RuntimeText + " (" + Environment.Version + ") managed=" + CodeLib.ManagedDir
                + " lib=" + CodeLib.LibDir + " (" + (Directory.Exists(CodeLib.LibDir) ? Directory.GetFiles(CodeLib.LibDir, "*.dll").Length : 0) + " dlls)");
            Row("L1", L1);
            Row("L6", L6);
            CodeLib.Install();
            Row("L2", () => CodeLibDecompile.L2(out decompiled));
            Row("L5", L5);
            Row("L4", L4);
            Row("L3", () => !CodeLib.WaitCanCompile(60000) ? "SKIP " + CodeLib.NoCompile("the compile check")
                : decompiled == null ? "SKIP L2 gave no text" : CodeLibCompile.L3(decompiled));
            Row("resolved", () => "INFO " + (CodeLib.Resolved().Length == 0 ? "none from lib/" : string.Join("; ", CodeLib.Resolved())));
            return string.Join("\n", lines);
        }

        private static string Unwrap(Exception e)
        {
            while (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
            return e.GetType().Name + ": " + e.Message;
        }

        private static string Ms(Stopwatch w) => w.ElapsedMilliseconds + " ms";

        // versions of the game's System.Memory, Unsafe and Harmony, what is loaded under those names, and
        // whether Harmony references SRM.
        private static string L1()
        {
            var sb = new StringBuilder("INFO");
            foreach (string n in new[] { "System.Memory", "System.Runtime.CompilerServices.Unsafe", "0Harmony" })
            {
                string f = Path.Combine(CodeLib.ManagedDir, n + ".dll");
                sb.Append(" file ").Append(n).Append('=').Append(File.Exists(f) ? AssemblyName.GetAssemblyName(f).Version.ToString() : "absent");
            }
            string[] watch = { "System.Memory", "System.Runtime.CompilerServices.Unsafe", "System.Reflection.Metadata", "System.Collections.Immutable", "0Harmony" };
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                if (Array.IndexOf(watch, a.GetName().Name) >= 0)
                    sb.Append(" loaded ").Append(a.GetName().Name).Append('=').Append(a.GetName().Version).Append('@').Append(a.IsDynamic ? "dynamic" : a.Location);
            Assembly harmony = typeof(HarmonyLib.Harmony).Assembly;
            string[] refs = harmony.GetReferencedAssemblies().Select(r => r.Name).Where(r => r.Contains("Metadata") || r.Contains("Cecil") || r.Contains("Immutable")).ToArray();
            sb.Append(" harmony refs SRM/SCI/Cecil: ").Append(refs.Length == 0 ? "none" : string.Join(",", refs));
            return sb.ToString();
        }

        // is there a runtime hot-reload API on this runtime ?
        private static string L6()
        {
            Type mu = typeof(object).Assembly.GetType("System.Reflection.Metadata.MetadataUpdater");
            string supported = mu?.GetProperty("IsSupported", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)?.ToString() ?? "-";
            var hot = new List<string>();
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.GetName().Name.IndexOf("HotReload", StringComparison.OrdinalIgnoreCase) >= 0) hot.Add("asm " + a.GetName().Name);
                Type t = a.IsDynamic ? null : a.GetType("UnityEngine.HotReloadModule");
                if (t != null) hot.Add("type in " + a.GetName().Name + " (" + t.GetMembers().Length + " members)");
            }
            return "INFO MetadataUpdater=" + (mu == null ? "null" : "present IsSupported=" + supported)
                + " HotReloadModule=" + (hot.Count == 0 ? "absent" : string.Join(", ", hot));
        }

        // IL scan of every IBuildingConfig in Assembly-CSharp; expect AlgaeDistillery added by 1 config.
        private static string L5()
        {
            var w = Stopwatch.StartNew();
            var ops = new Dictionary<short, OpCode>();
            foreach (FieldInfo f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                if (f.GetValue(null) is OpCode op) ops[op.Value] = op;
            string[] adders = { "AddOrGet", "AddComponent", "AddOrGetDef" };
            var by = new Dictionary<Type, HashSet<Type>>();
            int configs = 0, methods = 0, unresolved = 0;
            Type[] types;
            try { types = typeof(IBuildingConfig).Assembly.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (Type cfg in types.Where(t => !t.IsAbstract && typeof(IBuildingConfig).IsAssignableFrom(t)))
            {
                configs++;
                foreach (MethodBase m in cfg.GetMethods(all).Cast<MethodBase>().Concat(cfg.GetConstructors(all)))
                {
                    byte[] il = m.GetMethodBody()?.GetILAsByteArray();
                    if (il == null) continue;
                    methods++;
                    for (int i = 0; i < il.Length;)
                    {
                        short v = il[i] == 0xFE && i + 1 < il.Length ? (short)(0xFE00 | il[i + 1]) : il[i];
                        i += il[i] == 0xFE ? 2 : 1;
                        if (!ops.TryGetValue(v, out OpCode op)) break;
                        if (op.OperandType == OperandType.InlineMethod)
                        {
                            int token = BitConverter.ToInt32(il, i);
                            try
                            {
                                MethodBase callee = m.Module.ResolveMethod(token, cfg.IsGenericType ? cfg.GetGenericArguments() : null, m.IsGenericMethod ? m.GetGenericArguments() : null);
                                if (callee is MethodInfo mi && mi.IsGenericMethod && Array.IndexOf(adders, mi.Name) >= 0)
                                {
                                    Type comp = mi.GetGenericArguments()[0];
                                    if (!by.TryGetValue(comp, out var set)) by[comp] = set = new HashSet<Type>();
                                    set.Add(cfg);
                                }
                            }
                            catch (Exception) { unresolved++; }
                        }
                        switch (op.OperandType)
                        {
                            case OperandType.InlineNone: break;
                            case OperandType.ShortInlineBrTarget: case OperandType.ShortInlineI: case OperandType.ShortInlineVar: i += 1; break;
                            case OperandType.InlineVar: i += 2; break;
                            case OperandType.InlineI8: case OperandType.InlineR: i += 8; break;
                            case OperandType.InlineSwitch: i += 4 + 4 * BitConverter.ToInt32(il, i); break;
                            default: i += 4; break;
                        }
                    }
                }
            }
            int Count(Type t) => by.TryGetValue(t, out var s) ? s.Count : 0;
            int distiller = Count(typeof(AlgaeDistillery));
            // 2 = shared: AlgaeDistilleryConfig and EthanolDistilleryConfig both AddOrGet<AlgaeDistillery> (measured 11-06 and 11-13).
            return (distiller == 2 ? "PASS" : "FAIL") + " AlgaeDistillery=" + distiller + " (shared, expect 2)" + " ElementConverter=" + Count(typeof(ElementConverter))
                + " configs=" + configs + " methods=" + methods + " component types=" + by.Count + " unresolved=" + unresolved + " in " + Ms(w)
                + " (config-class bodies only; lambdas in compiler-generated classes not scanned)";
        }

        // does a read of a private Klei field from code outside Assembly-CSharp throw ? The proxy is an
        // anonymously hosted DynamicMethod, which gets the same JIT visibility check as a compiled clone.
        private static string L4()
        {
            const BindingFlags any = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            FieldInfo f = typeof(AlgaeDistillery).GetFields(any).FirstOrDefault(x => x.IsPrivate)
                ?? typeof(ElementConverter).GetFields(any).First(x => x.IsPrivate);
            var dm = new DynamicMethod("CodeLibL4", typeof(void), Type.EmptyTypes);
            ILGenerator g = dm.GetILGenerator();
            if (f.IsStatic) g.Emit(OpCodes.Ldsfld, f);
            else { g.Emit(OpCodes.Ldnull); g.Emit(OpCodes.Ldfld, f); }
            g.Emit(OpCodes.Pop);
            g.Emit(OpCodes.Ret);
            string field = f.DeclaringType.Name + "." + f.Name + (f.IsStatic ? " (static)" : " (instance, null target)");
            try
            {
                ((System.Action)dm.CreateDelegate(typeof(System.Action)))();
                return "INFO private read ALLOWED, no exception: " + field;
            }
            catch (FieldAccessException) { return "INFO FieldAccessException (as Mono 6.8): " + field; }
            catch (NullReferenceException) { return "INFO access check passed, null deref only (private read ALLOWED): " + field; }
        }

    }

    /// <summary>Source reader types only in here, no lambdas (a closure class would carry them as fields).</summary>
    internal static class CodeLibDecompile
    {
        /// <summary>a source reader on one game assembly, handed out as object (no source reader type in a signature).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static object Make(string path)
        {
            var settings = new ICSharpCode.Decompiler.DecompilerSettings(ICSharpCode.Decompiler.CSharp.LanguageVersion.CSharp7_3) { ThrowOnAssemblyResolveErrors = false };
            return new ICSharpCode.Decompiler.CSharp.CSharpDecompiler(path, settings);
        }

        /// <summary>one top-level type as C# text; <paramref name="fullName"/> is its reflection name (Ns.Name`1).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static string Type(object decompiler, string fullName)
        {
            var dec = (ICSharpCode.Decompiler.CSharp.CSharpDecompiler)decompiler;
            return dec.DecompileTypeAsString(new ICSharpCode.Decompiler.TypeSystem.FullTypeName(fullName));
        }

        // reconstruct source AlgaeDistilleryConfig + AlgaeDistillery from the loaded Assembly-CSharp, cold and warm.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static string L2(out string text)
        {
            text = null;
            string path = CodeLib.GamePath(typeof(IBuildingConfig).Assembly);
            var w = Stopwatch.StartNew();
            var settings = new ICSharpCode.Decompiler.DecompilerSettings(ICSharpCode.Decompiler.CSharp.LanguageVersion.CSharp7_3) { ThrowOnAssemblyResolveErrors = false };
            var dec = new ICSharpCode.Decompiler.CSharp.CSharpDecompiler(path, settings);
            long ctor = w.ElapsedMilliseconds;
            Type[] want = { typeof(AlgaeDistilleryConfig), typeof(AlgaeDistillery) };
            var handles = new System.Reflection.Metadata.TypeDefinitionHandle[want.Length];
            for (int i = 0; i < want.Length; i++)
            {
                var def = dec.TypeSystem.MainModule.GetTypeDefinition(new ICSharpCode.Decompiler.TypeSystem.TopLevelTypeName(want[i].Namespace ?? "", want[i].Name));
                if (def == null) return "FAIL " + want[i].FullName + " not in " + path;
                handles[i] = (System.Reflection.Metadata.TypeDefinitionHandle)def.MetadataToken;
            }
            w.Restart();
            string s = dec.DecompileTypesAsString(handles);
            long cold = w.ElapsedMilliseconds;
            w.Restart();
            dec.DecompileTypesAsString(handles);
            long warm = w.ElapsedMilliseconds;
            text = s;
            bool ok = s.Contains("class AlgaeDistilleryConfig") && s.Contains("class AlgaeDistillery");
            return (ok ? "PASS" : "FAIL text lacks the two classes;") + " source reader " + typeof(ICSharpCode.Decompiler.DecompilerSettings).Assembly.GetName().Version
                + " construct " + ctor + " ms, first " + cold + " ms, warm " + warm + " ms, " + s.Split('\n').Length + " lines " + s.Length + " chars from " + path;
        }
    }

    /// <summary>Roslyn types only in here, no lambdas.</summary>
    internal static class CodeLibCompile
    {
        /// <summary>The compile capability probe (CodeLib.CanCompile): compiles a trivial class against
        /// <paramref name="corlib"/> in memory, loads it and runs it. Null when that works, else what failed.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static string Probe(string corlib)
        {
            var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("public static class OniLiveDevCompileProbe { public static int One() { return 1; } }",
                new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp7_3));
            var comp = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("OniLiveDevCompileProbe", new[] { tree },
                new[] { Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(corlib) },
                new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
            using (var ms = new MemoryStream())
            {
                var result = comp.Emit(ms);
                if (!result.Success)
                {
                    foreach (var d in result.Diagnostics)
                        if (d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error) return "test compile: " + d.Id + " " + d.GetMessage();
                    return "test compile failed";
                }
                Assembly a = Assembly.Load(ms.ToArray());
                object one = a.GetType("OniLiveDevCompileProbe", true).GetMethod("One").Invoke(null, null);
                return one is int i && i == 1 ? null : "the test class ran but returned " + one;
            }
        }

        // compile the reconstructed AlgaeDistilleryConfig renamed to AlgaeDistilleryCopyConfig
        // against the game's Managed/*.dll; log diagnostics and cold and warm ms. Execution is checked separately.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static string L3(string decompiled)
        {
            string src = Regex.Replace(decompiled, @"\bAlgaeDistilleryConfig\b", "AlgaeDistilleryCopyConfig");
            src = src.Replace("ID = \"AlgaeDistillery\"", "ID = \"AlgaeDistilleryCopy\"");
            var w = Stopwatch.StartNew();
            var refs = new List<Microsoft.CodeAnalysis.MetadataReference>();
            foreach (string dll in Directory.GetFiles(CodeLib.ManagedDir, "*.dll"))
            {
                try { AssemblyName.GetAssemblyName(dll); } catch (Exception) { continue; }
                refs.Add(Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(dll));
            }
            long refMs = w.ElapsedMilliseconds;
            string first = null;
            long cold = 0, warm = 0;
            for (int pass = 0; pass < 2; pass++)
            {
                w.Restart();
                var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(src,
                    new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp7_3));
                var comp = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("CodeLibL3", new[] { tree }, refs,
                    new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
                using (var ms = new MemoryStream())
                {
                    var result = comp.Emit(ms);
                    if (pass == 1) { warm = w.ElapsedMilliseconds; break; }
                    cold = w.ElapsedMilliseconds;
                    var sb = new StringBuilder();
                    int errors = 0;
                    foreach (var d in result.Diagnostics)
                    {
                        if (d.Severity != Microsoft.CodeAnalysis.DiagnosticSeverity.Error) continue;
                        if (errors++ < 5) sb.Append(errors == 1 ? " first: " : " | ").Append(d.Id).Append(' ').Append(d.GetMessage());
                    }
                    first = (result.Success ? "PASS" : "FAIL") + " " + errors + " errors, " + ms.Length + " B" + sb;
                }
            }
            return first + "; " + refs.Count + " refs from " + CodeLib.ManagedDir + " in " + refMs + " ms, compile+emit cold " + cold + " ms, warm " + warm + " ms";
        }
    }

    /// <summary>Live-channel verb (LiveChannel.ModVerbs finds any top-level class named LiveCommands).</summary>
    public static class LiveCommands
    {
        public static string codelib() => CodeLibChecks.Run();
    }
}
