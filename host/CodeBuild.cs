using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using HarmonyLib;

namespace OniLiveDev.Code
{
    /// <summary>
    /// Compiles the project's livedev-code/&lt;Id&gt;/*.cs into KStudio.&lt;Id&gt; against the game's Managed assemblies,
    /// so the result also binds on stock Mono. Build and Ctrl+B run on a worker thread; Tick handles the result
    /// on the main thread. A successful build writes the DLL, portable symbols and bin/build.txt with hashes;
    /// a failed build preserves the last good output. Symbols contain no source text.
    /// This stage does not register the assembly. Fix access rewrites supported CS0122 sites through KleiAccess.
    /// </summary>
    public static class CodeBuild
    {
        /// <summary>Unity-thread entry for the studio after RegisterLive; also used by its registration prefix.</summary>
        internal static string LoadLive(string modRoot, string id) => CodeLoad.LoadLive(modRoot, id);

        public sealed class Diag
        {
            public string File;   // file name in the code folder, null for a diagnostic outside the sources
            public int Line, Col; // 1-based
            public bool Error;
            public string Id, Message, Tag;

            public override string ToString() =>
                (Error ? "error " : "warning ") + Id + " " + (File != null ? File + ":" + Line + ":" + Col + " " : "") + Message + (Tag != null ? "  [" + Tag + "]" : "");
        }

        public sealed class Result
        {
            public string Id, Dll, Line;
            public bool Ok;
            public int Errors, Warnings;
            public List<Diag> Diags = new List<Diag>();
        }

        public const string Bin = "bin";

        public static string BinDir(string modRoot, string id) => Path.Combine(CodeClone.DirOf(modRoot, id), Bin);

        public static string AssemblyName(string id) => "KStudio." + id;

        public static string DllOf(string modRoot, string id) => Path.Combine(BinDir(modRoot, id), AssemblyName(id) + ".dll");

        private static readonly Queue<System.Action> done = new Queue<System.Action>();
        private static int busy;

        public static bool Busy => busy != 0;

        /// <summary>Starts the build of <paramref name="id"/>'s code copy under <paramref name="modRoot"/>; <paramref name="answer"/>
        /// gets the result on the main thread. The texts are read here, on the caller's thread. Returns why it did not start, else null.</summary>
        public static string Start(string modRoot, string id, System.Action<Result> answer)
        {
            if (!CodeLib.CanCompile) return CodeLib.NoCompile("building the code");
            List<string> files = CodeClone.Files(modRoot, id);
            // the project's edits of the game's own code (CodeGame), read and reconstructed here on the main thread.
            CodeGame.Inputs game;
            try { game = CodeGame.Read(modRoot, id); }
            catch (Exception e) { return "game code edits: " + e.Message; }
            if (files.Count == 0 && game.Types.Count == 0 && game.Diags.Count == 0)
                return "no code copy in " + CodeClone.DirOf(modRoot, id) + " (Copy code into project)";
            var texts = new string[files.Count];
            try { for (int i = 0; i < files.Count; i++) texts[i] = File.ReadAllText(files[i]); }
            catch (Exception e) { return "read: " + e.Message; }
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return "a build is already running";
            CodeLib.Install();
            string[] paths = files.ToArray();
            string bin = BinDir(modRoot, id), name = AssemblyName(id);
            LiveLog.Write("studio code: build " + name + " (" + paths.Length + " files, " + game.Types.Count + " game type(s) edited) started");
            var t = new Thread(() =>
            {
                Result r;
                try { r = paths.Length > 0 ? Run(id, name, paths, texts, bin) : new Result { Id = id, Ok = true, Line = "no own code to compile" }; }
                catch (Exception e)
                {
                    LiveLog.Write("studio code: build " + name + ": " + e);
                    r = new Result { Id = id, Line = "build failed: " + (e.InnerException ?? e).Message };
                }
                LiveLog.Write("studio code: build " + name + ": " + r.Line);
                // a good build of code this launch loaded is diffed here, off the main thread, and applied there.
                CodeLive.Plan plan = null;
                if (r.Ok && paths.Length > 0)
                {
                    try { plan = CodeLive.Prepare(id, paths, texts); }
                    catch (Exception e) { LiveLog.Write("studio code: live diff " + name + ": " + e); }
                }
                // the game-code shadows compile here too; they are loaded and patched on the main thread.
                CodeGame.Plan gamePlan = null;
                try { gamePlan = CodeGame.Prepare(game); }
                catch (Exception e) { LiveLog.Write("studio code: game code " + name + ": " + e); r.Line += "; game code failed: " + (e.InnerException ?? e).Message; }
                // Busy ends on the main thread just before the answer, so the answer (Built, FillDiags) never sees a build
                // still running and greys out what it draws; the live apply runs before it, so no build overlaps it.
                lock (done) done.Enqueue(() =>
                {
                    if (plan != null)
                    {
                        try { r.Line += "; " + CodeLive.Apply(plan); }
                        catch (Exception e) { r.Line += "; live apply failed: " + e.GetType().Name + " " + e.Message; LiveLog.Write("studio code: live apply " + name + ": " + e); }
                    }
                    if (gamePlan != null)
                    {
                        try
                        {
                            string gl = CodeGame.Apply(gamePlan, r.Diags);
                            if (gl != null) { r.Line += "; " + gl; LiveLog.Write("studio code: build " + name + ": " + gl); }
                        }
                        catch (Exception e) { r.Line += "; game code failed: " + e.GetType().Name + " " + e.Message; LiveLog.Write("studio code: game code " + name + ": " + e); }
                        r.Errors = r.Warnings = 0;
                        foreach (Diag d in r.Diags) { if (d.Error) r.Errors++; else r.Warnings++; }
                        r.Diags.Sort(Order);
                        if (r.Errors > 0) r.Ok = false;
                    }
                    Interlocked.Exchange(ref busy, 0);
                    answer(r);
                });
            }) { IsBackground = true, Name = "studio-code-build" };
            t.Start();
            return null;
        }

        /// <summary>The Fix access result: files rewritten, the accessor file, what stayed.</summary>
        public sealed class FixResult
        {
            public string Id, Line;
            public int Fixed;
            public List<string> Notes = new List<string>();
            public List<string> Written = new List<string>();
        }

        /// <summary>Fix access: rewrites every CS0122 site of <paramref name="id"/>'s code copy to a KleiAccess accessor
        /// (CodeLibAccess) on the worker thread, then writes the changed files (each old text kept by KanimBackup) and
        /// KleiAccess.cs on the main thread. Returns why it did not start, else null.</summary>
        public static string StartFix(string modRoot, string id, System.Action<FixResult> answer)
        {
            if (!CodeLib.CanCompile) return CodeLib.NoCompile("the access fix");
            List<string> files = CodeClone.Files(modRoot, id);
            if (files.Count == 0) return "no code copy in " + CodeClone.DirOf(modRoot, id);
            var texts = new string[files.Count];
            try { for (int i = 0; i < files.Count; i++) texts[i] = File.ReadAllText(files[i]); }
            catch (Exception e) { return "read: " + e.Message; }
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return "a build is already running";
            CodeLib.Install();
            string[] paths = files.ToArray();
            string ns = "KStudio." + id, dir = CodeClone.DirOf(modRoot, id);
            LiveLog.Write("studio code: fix access in " + ns + " (" + paths.Length + " files) started");
            var t = new Thread(() =>
            {
                var r = new FixResult { Id = id };
                string[] outTexts = null;
                string access = null;
                try
                {
                    r.Fixed = CodeLibAccess.Fix(ns, paths, texts, CodeLibClone.Refs(), out outTexts, out access, r.Notes, out long ms);
                    r.Line = r.Fixed == 0 ? "fix access: nothing it can fix" + (r.Notes.Count > 0 ? "; " + r.Notes.Count + " left: " + r.Notes[0] : "")
                        : "fixed " + r.Fixed + " access site(s) through KleiAccess.cs in " + ms + " ms" + (r.Notes.Count > 0 ? "; " + r.Notes.Count + " left: " + r.Notes[0] : "");
                }
                catch (Exception e)
                {
                    LiveLog.Write("studio code: fix access: " + e);
                    r.Line = "fix access failed: " + (e.InnerException ?? e).Message;
                    outTexts = null; access = null;
                }
                string[] ot = outTexts;
                string ac = access;
                lock (done) done.Enqueue(() =>
                {
                    try
                    {
                        if (ot != null)
                            for (int i = 0; i < paths.Length; i++)
                            {
                                if (ot[i] == null) continue;
                                KanimBackup.Before(paths[i]);
                                File.WriteAllText(paths[i], ot[i]);
                                r.Written.Add(Path.GetFileName(paths[i]));
                            }
                        if (ac != null)
                        {
                            string ap = Path.Combine(dir, CodeLibAccess.FileName);
                            if (File.Exists(ap)) KanimBackup.Before(ap);
                            File.WriteAllText(ap, ac);
                            r.Written.Add(CodeLibAccess.FileName);
                        }
                    }
                    catch (Exception e) { r.Line = "fix access: write: " + e.Message; }
                    LiveLog.Write("studio code: fix access " + ns + ": " + r.Line + (r.Written.Count > 0 ? "; wrote " + string.Join(", ", r.Written) : ""));
                    foreach (string n in r.Notes) LiveLog.Write("studio code: fix access " + ns + ": " + n);
                    Interlocked.Exchange(ref busy, 0); // on the main thread, after the writes: Fixed's Build may start
                    answer(r);
                });
            }) { IsBackground = true, Name = "studio-code-access" };
            t.Start();
            return null;
        }

        /// <summary>From KanimStudioScreen.Update: a finished build's result, on the main thread.</summary>
        public static void Tick()
        {
            if (done.Count == 0) return;
            System.Action a;
            lock (done) a = done.Count > 0 ? done.Dequeue() : null;
            try { a?.Invoke(); }
            catch (Exception e) { LiveLog.Write("studio code: build result: " + e); }
        }

        /// <summary>Compiles <paramref name="id"/>'s own code copy now, on the calling thread (CodeLoad.Boot, ChartCode
        /// starter): the same compile and bin/ write as Build, without the game-code part (CodeGame.Boot re-applies that).
        /// Returns the build line; a failed build keeps the last good dll.</summary>
        internal static string Rebuild(string modRoot, string id)
        {
            if (!CodeLib.WaitCanCompile(60000)) return "not rebuilt: " + CodeLib.NoCompile("compiling");
            List<string> files = CodeClone.Files(modRoot, id);
            var texts = new string[files.Count];
            for (int i = 0; i < files.Count; i++) texts[i] = File.ReadAllText(files[i]);
            CodeLib.Install();
            return "rebuild: " + Run(id, AssemblyName(id), files.ToArray(), texts, BinDir(modRoot, id)).Line;
        }

        private static Result Run(string id, string name, string[] paths, string[] texts, string bin)
        {
            var w = Stopwatch.StartNew();
            var r = new Result { Id = id };
            bool ok = CodeLibBuild.Compile(name, paths, texts, r.Diags, out byte[] dll, out byte[] pdb);
            long ms = w.ElapsedMilliseconds;
            foreach (Diag d in r.Diags) { if (d.Error) r.Errors++; else r.Warnings++; }
            r.Diags.Sort(Order);
            string counts = r.Errors + " error(s), " + r.Warnings + " warning(s)";
            if (!ok || dll == null)
            {
                Diag first = r.Diags.Find(d => d.Error);
                bool kept = File.Exists(Path.Combine(bin, name + ".dll"));
                r.Line = "build failed in " + ms + " ms: " + counts + (first != null ? "; first: " + first : "")
                         + (kept ? "; the last good dll in bin/ stays" : "");
                return r;
            }
            Directory.CreateDirectory(bin);
            string dllPath = Path.Combine(bin, name + ".dll"), pdbPath = Path.Combine(bin, name + ".pdb");
            WriteSwap(dllPath, dll);
            WriteSwap(pdbPath, pdb);
            // a new build is tried at the next launch even if a launch skipped the one before it (CodeLoad).
            try { File.Delete(CodeLoad.SkipPath(id)); } catch (Exception) { }
            string dm = Md5(dll), pm = Md5(pdb);
            File.WriteAllText(Path.Combine(bin, "build.txt"),
                "# studio building code build: the last good build of livedev-code/" + id + " ; CodeLoad loads it at the next launch\n" +
                "assembly=" + name + "\n" + "dll=" + name + ".dll " + dll.Length + " B md5 " + dm + "\n" + "pdb=" + name + ".pdb " + pdb.Length + " B md5 " + pm + "\n" +
                "files=" + paths.Length + "\n" + "warnings=" + r.Warnings + "\n" + "built=" + System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " in " + ms + " ms\n");
            // the texts as compiled, so a launch that loads this dll can diff later edits against it (CodeLive).
            try { CodeLive.WriteSource(bin, dm, paths, texts); }
            catch (Exception e) { LiveLog.Write("studio code: build " + name + ": source copy not written: " + e.Message); }
            r.Ok = true;
            r.Dll = dllPath;
            string running = CodeLoad.LoadedMd5(id);
            r.Line = "built " + name + ".dll (" + dll.Length + " B, md5 " + dm.Substring(0, 8) + ") in " + ms + " ms, " + counts + "; the next launch loads it"
                     + (running == null ? "" : running == dm ? " (this launch runs this same build)" : " (this launch runs md5 " + running.Substring(0, 8) + ")");
            return r;
        }

        private static void WriteSwap(string path, byte[] bytes)
        {
            string tmp = path + ".new";
            File.WriteAllBytes(tmp, bytes);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        internal static string Md5(byte[] b)
        {
            using (MD5 m = MD5.Create())
            {
                var sb = new StringBuilder();
                foreach (byte x in m.ComputeHash(b)) sb.Append(x.ToString("x2"));
                return sb.ToString();
            }
        }

        private static int Order(Diag a, Diag b)
        {
            if (a.Error != b.Error) return a.Error ? -1 : 1;
            int f = string.CompareOrdinal(a.File ?? "", b.File ?? "");
            if (f != 0) return f;
            return a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Col.CompareTo(b.Col);
        }

        // compiler-generated names the source reader could not turn back into C# (<>c__DisplayClass, <Foo>d__12,
        // <Foo>b__0_0, <Foo>k__BackingField). A plain generic in a message (List<int>) does not match.
        private static readonly Regex Artefact = new Regex(@"<>|<\w*>[a-zA-Z]__", RegexOptions.Compiled);

        internal static string TagOf(string id, string message)
        {
            if (id == "CS0122") return "needs KleiAccess: private/internal game member (Fix access)";
            if (message != null && Artefact.IsMatch(message)) return "source reconstruction artefact: fix by hand";
            return null;
        }
    }

    /// <summary>Compiles source with Roslyn types confined to this helper (the CodeLib rule): no lambdas, no LINQ over Roslyn types; every
    /// signature names BCL or OniLiveDev types only.</summary>
    internal static class CodeLibBuild
    {
        /// <summary>One source file as the build parses it (a Microsoft.CodeAnalysis.SyntaxTree, typed object): UTF-8 text with its
        /// path, as the pdb names it and the EnC baseline needs, LanguageVersion.Latest as the renaming pass parsed it
        /// (non-trailing named arguments need C# 7.2+).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static object ParseTree(string path, string text)
        {
            var parse = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Latest);
            Microsoft.CodeAnalysis.Text.SourceText st = Microsoft.CodeAnalysis.Text.SourceText.From(text, Encoding.UTF8);
            return Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(st, parse, path);
        }

        /// <summary>The build's compilation (a CSharpCompilation, typed object): the build and the live baseline share it,
        /// so the baseline is the compilation the loaded dll came from.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static object CreateCompilation(string name, string[] paths, string[] texts)
        {
            var trees = new List<Microsoft.CodeAnalysis.SyntaxTree>();
            for (int i = 0; i < texts.Length; i++) trees.Add((Microsoft.CodeAnalysis.SyntaxTree)ParseTree(paths[i], texts[i]));
            var refs = new List<Microsoft.CodeAnalysis.MetadataReference>();
            foreach (object o in CodeLibClone.Refs()) refs.Add((Microsoft.CodeAnalysis.MetadataReference)o);
            var quiet = new Dictionary<string, Microsoft.CodeAnalysis.ReportDiagnostic>();
            foreach (string q in Quiet) quiet[q] = Microsoft.CodeAnalysis.ReportDiagnostic.Suppress;
            var options = new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary,
                    allowUnsafe: true, optimizationLevel: Microsoft.CodeAnalysis.OptimizationLevel.Debug)
                .WithSpecificDiagnosticOptions(quiet)
                // Roslyn imports only the public members of a reference by default, so a private game member read "does not
                // contain a definition" (CS1061/CS0117). With All it is CS0122 "inaccessible", which Fix access rewrites.
                .WithMetadataImportOptions(Microsoft.CodeAnalysis.MetadataImportOptions.All);
            return Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(name, trees, refs, options);
        }

        // [MyCmp*] fields are filled by reflection: CS0649 never assigned, CS0169 never used, CS0414 assigned not read.
        private static readonly string[] Quiet = { "CS0649", "CS0169", "CS0414" };
        private const int MaxDiags = 200;

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool Compile(string name, string[] paths, string[] texts, List<CodeBuild.Diag> diags, out byte[] dll, out byte[] pdb)
        {
            dll = pdb = null;
            var comp = (Microsoft.CodeAnalysis.CSharp.CSharpCompilation)CreateCompilation(name, paths, texts);
            using (var pe = new MemoryStream())
            using (var pd = new MemoryStream())
            {
                var emit = new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb);
                Microsoft.CodeAnalysis.Emit.EmitResult result = comp.Emit(pe, pd, options: emit);
                foreach (Microsoft.CodeAnalysis.Diagnostic d in result.Diagnostics)
                {
                    if (d.Severity != Microsoft.CodeAnalysis.DiagnosticSeverity.Error && d.Severity != Microsoft.CodeAnalysis.DiagnosticSeverity.Warning) continue;
                    if (d.IsSuppressed) continue;
                    if (diags.Count >= MaxDiags) break;
                    var row = new CodeBuild.Diag { Id = d.Id, Error = d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error, Message = d.GetMessage() };
                    if (d.Location.IsInSource)
                    {
                        Microsoft.CodeAnalysis.FileLinePositionSpan span = d.Location.GetLineSpan();
                        row.File = Path.GetFileName(span.Path);
                        row.Line = span.StartLinePosition.Line + 1;
                        row.Col = span.StartLinePosition.Character + 1;
                    }
                    row.Tag = CodeBuild.TagOf(row.Id, row.Message);
                    diags.Add(row);
                }
                if (!result.Success) return false;
                dll = pe.ToArray();
                pdb = pd.ToArray();
                return true;
            }
        }
    }

    /// <summary>Loads studio behavior at boot or during RegisterLive. Both use the Library's clone wrapper,
    /// substituting the copied config before any prefab is created. Generated registration patches are skipped;
    /// the Library owns strings, menus, research and prefab publication. Enabled-mod IDs retain precedence.
    /// Load markers quarantine a build that interrupted a previous boot until it is rebuilt.</summary>
    public static class CodeLoad
    {
        /// <summary>Where the load markers live: kanim-studio/code-load/, outside every project (Save packs livedev-code/ whole).</summary>
        public static string StateDir() => Path.Combine(KanimStudio.StudioDir(), "code-load");

        /// <summary>Present (with the build's md5) = that build is not loaded at launch; the next Build deletes it.</summary>
        public static string SkipPath(string id) => Path.Combine(StateDir(), id + ".skipped.txt");

        private static string MarkPath(string id) => Path.Combine(StateDir(), id + ".loading.txt");

        private sealed class Entry
        {
            public string Id, Project, Dll, Name, Md5, State;
            public Assembly Asm;
            public IBuildingConfig Behavior;
            public bool Bound;
            public string Error;
            public readonly List<Type> Configs = new List<Type>();
            public readonly List<string> Failed = new List<string>();
            public readonly List<string> Kanims = new List<string>();
            public string M8 => Md5 != null && Md5.Length >= 8 ? Md5.Substring(0, 8) : "?";
        }

        // Written at boot/live on the Unity thread; status is also read by the build worker.
        private static readonly List<Entry> entries = new List<Entry>();
        private static bool animsDone;

        /// <summary>This launch's line for the code copy of building <paramref name="id"/>, or null when no project has a build of it.</summary>
        public static string Note(string id) => entries.Find(e => e.Id == id)?.State;

        /// <summary>The md5 of the build of building <paramref name="id"/> that this launch loaded, or null.</summary>
        public static string LoadedMd5(string id) => entries.Find(e => e.Id == id && e.Asm != null)?.Md5;

        private static int unityThread;

        /// <summary>Install the shared lifecycle even when no code projects exist yet, then replay saved builds.</summary>

        public static void Boot()
        {
            unityThread = Thread.CurrentThread.ManagedThreadId;
            try
            {
                var lifecycle = new Harmony("OniLiveDev.CodeLifecycle");
                lifecycle.Patch(AccessTools.Method(typeof(OniFramework.Studio.KanimClones), "RegisterLive"),
                    prefix: new HarmonyMethod(typeof(CodeLoad), nameof(BeforeRegistration)));
                Type wrapper = AccessTools.Inner(typeof(OniFramework.Studio.KanimClones), "CloneConfig");
                lifecycle.Patch(AccessTools.Constructor(wrapper, new[] { typeof(IBuildingConfig), typeof(string), typeof(string) }),
                    prefix: new HarmonyMethod(typeof(CodeLoad), nameof(BindBehavior)));
                // Always install: the first studio code project may be created after all boot hooks have fired.
                lifecycle.Patch(AccessTools.Method(typeof(LegacyModMain), nameof(LegacyModMain.Load), Type.EmptyTypes),
                    postfix: new HarmonyMethod(typeof(CodeLoad), nameof(AfterLoad)));
                string work = Path.Combine(KanimStudio.StudioDir(), "work");
                if (!Directory.Exists(work)) return;
                HashSet<string> modIds = null;
                foreach (string project in Directory.GetDirectories(work).OrderBy(p => p, StringComparer.Ordinal))
                {
                    string code = Path.Combine(project, CodeClone.Dir);
                    if (!Directory.Exists(code)) continue;
                    foreach (string dir in Directory.GetDirectories(code).OrderBy(d => d, StringComparer.Ordinal))
                    {
                        string id = Path.GetFileName(dir), dll = CodeBuild.DllOf(project, id);
                        // a copy made before the ChartCode.cs starter (CodeClone.Make) gets it here, and
                        // a copy already built is rebuilt now, so its chart's C# method blocks bind on this launch.
                        try
                        {
                            if (CodeClone.EnsureChartCode(dir, id))
                                LiveLog.Write("LIVEDEV-CODE " + id + ": ChartCode.cs starter added to an existing code copy"
                                              + (File.Exists(dll) ? "; " + CodeBuild.Rebuild(project, id) : ""));
                        }
                        catch (Exception ex) { LiveLog.Write("LIVEDEV-CODE " + id + ": ChartCode.cs starter: " + ex.GetType().Name + " " + ex.Message); }
                        if (!File.Exists(dll)) continue;
                        if (modIds == null) modIds = ForeignIds();
                        var e = new Entry { Id = id, Project = project, Dll = dll, Name = CodeBuild.AssemblyName(id) };
                        entries.Add(e);
                        try { Load(e, modIds); }
                        catch (Exception ex) { e.State = e.Name + ".dll not loaded: " + ex.GetType().Name + " " + ex.Message; }
                        LiveLog.Write("LIVEDEV-CODE " + id + ": " + e.State);
                    }
                }
                if (!entries.Exists(x => x.Asm != null)) return;
                var h = new Harmony("OniLiveDev.CodeLoad");
                h.Patch(AccessTools.Method(typeof(KMod.Manager), nameof(KMod.Manager.Load), new[] { typeof(KMod.Content) }),
                    postfix: new HarmonyMethod(typeof(CodeLoad), nameof(AfterContent)));
                h.Patch(AccessTools.Method(typeof(GeneratedBuildings), nameof(GeneratedBuildings.LoadGeneratedBuildings), new[] { typeof(List<Type>) }),
                    prefix: new HarmonyMethod(typeof(CodeLoad), nameof(BeforeBuildings)));

            }
            catch (Exception ex) { LiveLog.Write("LIVEDEV-CODE boot failed: " + ex); }
        }

        internal static string LoadLive(string modRoot, string id)
        {
            if (unityThread == 0 || Thread.CurrentThread.ManagedThreadId != unityThread)
                return "Code loading requires the Unity main thread.";
            try
            {
                var modIds = ForeignIds();
                if (modIds.Contains(id)) return "An enabled mod defines building " + id + "; disable it to load the work copy.";
                Entry e = entries.Find(x => x.Id == id);
                if (e == null)
                {
                    string dll = CodeBuild.DllOf(modRoot, id);
                    if (!File.Exists(dll))
                    {
                        if (CodeClone.Files(modRoot, id).Count == 0) return null;
                        CodeBuild.Rebuild(modRoot, id);
                        if (!File.Exists(dll)) return "Building behavior did not compile; see code diagnostics.";
                    }
                    e = new Entry { Id = id, Project = modRoot, Dll = dll, Name = CodeBuild.AssemblyName(id) };
                    entries.Add(e);
                    Load(e, modIds);
                }
                if (e.Error != null) return e.Error;
                if (e.Behavior == null) return e.State ?? "Building behavior is unavailable.";
                if (Assets.GetBuildingDef(id) != null && !e.Bound)
                    return "Building was already registered without its code; create a new building ID.";
                OniFramework.Studio.LogicGraphFiles.MoreFiles = CodeChartFile;
                string gameError = CodeGame.LoadLive(modRoot, id);
                if (gameError != null) return gameError;
                if (e.Bound) File.Delete(MarkPath(id));
                return null;
            }
            catch (Exception ex) { return "Live code load: " + (ex.InnerException ?? ex).Message; }
        }

        private static OniFramework.Studio.KanimClones.Clone ReadClone(string root, string id)
        {
            string file = Path.Combine(root, OniFramework.Studio.KanimClones.Dir, id + ".txt");
            var c = new OniFramework.Studio.KanimClones.Clone { Id = id, File = file };
            foreach (string raw in File.ReadAllLines(file))
            {
                int eq = raw.IndexOf('=');
                if (eq < 0 || raw.TrimStart().StartsWith("#")) continue;
                string key = raw.Substring(0, eq).Trim(), value = raw.Substring(eq + 1).Trim();
                switch (key)
                {
                    case "base": c.Base = value; break;
                    case "kanim": c.Kanim = value; break;
                    case "name": c.Name = value; break;
                    case "category": c.Category = value; break;
                    case "subcategory": c.Subcategory = value; break;
                    case "tech": c.Tech = value; break;
                    case "component_schema": c.ComponentSchema = value; break;
                }
            }
            return c;
        }

        private static bool BeforeRegistration(OniFramework.Studio.KanimClones.Clone c,
            ref OniFramework.Studio.KanimClones.RegistrationResult __result)
        {
            if (string.IsNullOrEmpty(c.File)) return true;
            string root = OniFramework.Studio.KanimClones.ModRootOf(c.File);
            if (!Directory.Exists(CodeClone.DirOf(root, c.Id))) return true;
            string error = LoadLive(root, c.Id);
            if (error == null) return true;
            __result = new OniFramework.Studio.KanimClones.RegistrationResult { Message = error };
            return false;
        }

        private static void BindBehavior(ref IBuildingConfig b, string id)
        {
            Entry e = entries.Find(x => x.Id == id);
            if (e == null || e.Behavior == null || e.Error != null) return;
            b = e.Behavior;
            e.Bound = true;
        }

        /// <summary>Building IDs that another enabled mod defines. KanimClones.All also lists this host's own installed
        /// snapshots (livedev-installed/, under the host mod) and the studio projects they point back to (work/); those are
        /// this work copy, not a competing mod, so they never block its code.</summary>
        private static HashSet<string> ForeignIds()
        {
            string host = Path.GetFullPath(Path.GetDirectoryName(LiveLog.FilePath) ?? "");
            string work = Path.GetFullPath(Path.Combine(KanimStudio.StudioDir(), "work"));
            var ids = new HashSet<string>();
            foreach (var c in OniFramework.Studio.KanimClones.All())
            {
                string file = c.File == null ? "" : Path.GetFullPath(c.File);
                bool own = (host.Length > 0 && file.StartsWith(host + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
                           file.StartsWith(work + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (!own) ids.Add(c.Id);
            }
            return ids;
        }

        private static void Load(Entry e, HashSet<string> modIds)
        {
            string skip = SkipPath(e.Id), mark = MarkPath(e.Id);
            byte[] image = File.ReadAllBytes(e.Dll); // the image LoadFrom loads below: the live baseline is made over it
            e.Md5 = CodeBuild.Md5(image);
            string head = e.Name + ".dll (md5 " + e.M8 + ")";
            if (modIds.Contains(e.Id))
            {
                e.State = head + " not loaded: an enabled mod defines building " + e.Id + " (livedev-buildings/" + e.Id + ".txt); disable that mod to run this code copy";
                return;
            }
            if (File.Exists(skip) && File.ReadAllText(skip).Contains(e.Md5))
            {
                e.State = head + " not loaded: " + Field(File.ReadAllText(skip), "why") + "; Build again to retry";
                return;
            }
            if (File.Exists(mark))
            {
                string was = File.ReadAllText(mark);
                File.Delete(mark);
                if (was.Contains(e.Md5))
                {
                    string why = "the launch of " + Field(was, "loaded") + " loaded this build and stopped before its buildings were registered";
                    File.WriteAllText(skip, "# Building code: this build is not loaded at launch until the next Build, which deletes this file\nmd5=" + e.Md5 + "\nwhy=" + why + "\n");
                    e.State = head + " not loaded: " + why + "; Build again to retry";
                    return;
                }
            }
            Directory.CreateDirectory(StateDir());
            File.WriteAllText(mark, "# Building code: written before the load, deleted once LegacyModMain.Load is through; still here at a launch = the launch before died with this build loaded\n" +
                                    "md5=" + e.Md5 + "\nloaded=" + System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\n");
            e.Asm = Assembly.LoadFrom(e.Dll);
            Type[] types;
            try { types = e.Asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                // It is in the AppDomain already: the game's scan (LegacyModMain, no try) stops on it at this launch, and the
                // marker it leaves makes the next launch skip it.
                Exception first = ex.LoaderExceptions != null ? ex.LoaderExceptions.FirstOrDefault(x => x != null) : null;
                e.State = head + " LOADED BROKEN: its types do not load (" + (first ?? ex).Message + "); the game's type scan stops on it at this launch, the next launch skips it";
                return;
            }
            foreach (Type t in types)
                if (typeof(IBuildingConfig).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface) e.Configs.Add(t);
            string patched = "";
            try
            {
                var harmony = new Harmony(e.Name);
                foreach (Type type in types)
                {
                    // CodeClone.cs Registration: GeneratedBuildings strings/menu and Db.Initialize tech hooks
                    // are boot-only. RegisterLive publishes these through the shared Library path instead.
                    if (type.FullName == "KStudio." + e.Id + ".Registration" ||
                        type.FullName == "KStudio." + e.Id + ".RegistrationTech") continue;
                    harmony.CreateClassProcessor(type).Patch();
                }
                Type config = e.Configs.Single(t => t.Name == e.Id + "Config");
                e.Behavior = (IBuildingConfig)Activator.CreateInstance(config);
            }
            catch (Exception ex) { e.Error = "code initialization failed: " + (ex.InnerException ?? ex).Message; patched = "; " + e.Error; }
            CodeLive.Loaded(e.Id, e.Name, e.Project, e.Dll, image, e.Md5, e.Asm, e.Configs);
            e.State = head + " loaded with " + e.Configs.Count + " building config(s)" + patched + "; the game registers them with its own buildings";
        }

        /// <summary>Postfix of KMod.Manager.Load: after the mods' animations (Assets) each loaded project's kanim folders are
        /// read as KMod.Mod.LoadAnimation reads a mod's (Mod, pages in ordinal order) and added with ModUtil.AddKAnimMod,
        /// so the building's def finds its kanim at boot; Assets then takes them with the mods' own.</summary>
        private static void AfterContent(KMod.Content content)
        {
            if ((content & KMod.Content.Animation) == 0 || animsDone) return;
            animsDone = true;
            foreach (Entry e in entries)
            {
                if (e.Asm == null) continue;
                string anim = Path.Combine(e.Project, "anim");
                try
                {
                    if (!Directory.Exists(anim)) { LiveLog.Write("LIVEDEV-CODE " + e.Id + ": no anim folder " + anim); continue; }
                    foreach (string group in Directory.GetDirectories(anim).OrderBy(g => g, StringComparer.Ordinal))
                        foreach (string dir in Directory.GetDirectories(group).OrderBy(d => d, StringComparer.Ordinal))
                        {
                            var mod = new KAnimFile.Mod();
                            foreach (string f in Directory.GetFiles(dir).OrderBy(x => x, StringComparer.Ordinal))
                            {
                                string fn = Path.GetFileName(f);
                                if (fn.StartsWith("._", StringComparison.Ordinal)) continue;
                                if (fn.EndsWith(".png", StringComparison.Ordinal))
                                {
                                    var tex = new UnityEngine.Texture2D(2, 2);
                                    if (KanimReloader.LoadImage(tex, File.ReadAllBytes(f))) mod.textures.Add(tex);
                                }
                                else if (fn.EndsWith("_anim.bytes", StringComparison.Ordinal)) mod.anim = File.ReadAllBytes(f);
                                else if (fn.EndsWith("_build.bytes", StringComparison.Ordinal)) mod.build = File.ReadAllBytes(f);
                            }
                            string name = Path.GetFileName(dir) + "_kanim";
                            // Boot-only publication: Assets.ModLoadedKAnims (Assets) and
                            // KAnimGroupFile.groupfile (Assembly-CSharp-firstpass/KAnimGroupFile).
                            // Live art goes through RegisterLive.PublishArt, never this consumed boot list.
                            if (mod.IsValid() && ModUtil.AddKAnimMod(name, mod) != null) e.Kanims.Add(name);
                        }
                    LiveLog.Write("LIVEDEV-CODE " + e.Id + ": kanim " + (e.Kanims.Count > 0 ? string.Join(", ", e.Kanims.ToArray()) : "none") + " from " + anim);
                }
                catch (Exception ex) { LiveLog.Write("LIVEDEV-CODE " + e.Id + ": kanim load failed: " + ex); }
            }
        }

        /// <summary>Exclude studio configs from the automatic boot scan (GeneratedBuildings).
        /// RegisterLive wraps the already validated behavior instead, identically to live registration.</summary>
        private static void BeforeBuildings(List<Type> types)
        {
            foreach (Entry e in entries)
            {
                if (e.Asm == null) continue;
                // LegacyModMain's assembly scan and GeneratedBuildings' automatic config loop are boot-only.
                // The shared RegisterLive wrapper creates all three prefabs with this same behavior at boot/live.
                types.RemoveAll(t => e.Configs.Contains(t));
            }
        }

        /// <summary>Postfix of LegacyModMain.Load: every building (and entity) is registered by now. Each loaded build gets its
        /// line (registered by its own config, or why not), and its marker goes, as the boot got through it.</summary>
        private static void AfterLoad()
        {
            OniFramework.Studio.LogicGraphFiles.MoreFiles = CodeChartFile;
            CodeConfigLive.KeepBase();
            // BuildingConfigManager.baseTemplate (Assembly-CSharp/BuildingConfigManager) is otherwise
            // destroyed on scene change. Retain the original too: RegisterLive uses RegisterBuilding,
            // whereas CodeConfigLive's kept copy serves only method-body edit reapplication.
            var template = Traverse.Create(BuildingConfigManager.Instance).Field("baseTemplate").GetValue<UnityEngine.GameObject>();
            if (template != null) UnityEngine.Object.DontDestroyOnLoad(template);
            foreach (Entry entry in entries.ToArray())
            {
                if (entry.Behavior == null || Assets.GetBuildingDef(entry.Id) != null) continue;
                try
                {
                    var clone = ReadClone(entry.Project, entry.Id);
                    var result = OniFramework.Studio.KanimClones.RegisterLive(clone);
                    if (!result.Success) entry.Error = result.Message;
                }
                catch (Exception ex) { entry.Error = ex.Message; }
            }
            // BuildingConfigManager.configTable (Assembly-CSharp/BuildingConfigManager): read only; RegisterLive owns publication.
            Dictionary<IBuildingConfig, BuildingDef> table = null;
            try { table = Traverse.Create(BuildingConfigManager.Instance).Field("configTable").GetValue<Dictionary<IBuildingConfig, BuildingDef>>(); }
            catch (Exception ex) { LiveLog.Write("LIVEDEV-CODE configTable: " + ex.Message); }
            foreach (Entry e in entries)
            {
                if (e.Asm == null) continue;
                try
                {
                    BuildingDef def = Assets.GetBuildingDef(e.Id);
                    IBuildingConfig by = null;
                    if (def != null && table != null)
                        foreach (KeyValuePair<IBuildingConfig, BuildingDef> kv in table) if (kv.Value == def) { by = kv.Key; break; }
                    string what;
                    if (def == null)
                        what = "no building " + e.Id + " was registered" + (e.Failed.Count > 0 ? "" : " (the game's log has the exception in RegisterBuilding)");
                    else if (by != null && (by.GetType().Assembly == e.Asm || e.Bound))
                        what = "building " + e.Id + " registered by " + by.GetType().Name + " from this build" + (e.Kanims.Count > 0 ? ", kanim " + string.Join(", ", e.Kanims.ToArray()) : "");
                    else
                        what = "building " + e.Id + " is registered, but not by this build (" + (by != null ? by.GetType().FullName + " from " + by.GetType().Assembly.GetName().Name : "no config found") + ")";
                    // Shared CloneConfig already adds the runner; AddOrGet also supports older registrations.
                    if (def != null && by != null && (by.GetType().Assembly == e.Asm || e.Bound) && def.BuildingComplete != null)
                        def.BuildingComplete.AddOrGet<OniFramework.Studio.LogicGraphRunner>();
                    e.State = e.Name + ".dll (md5 " + e.M8 + ") loaded; " + what + (e.Error != null ? "; " + e.Error : "") + (e.Failed.Count > 0 ? "; " + string.Join("; ", e.Failed.ToArray()) : "");
                    LiveLog.Write("LIVEDEV-CODE " + e.Id + ": " + e.State);
                    string mark = MarkPath(e.Id);
                    if (File.Exists(mark)) File.Delete(mark);
                }
                catch (Exception ex) { LiveLog.Write("LIVEDEV-CODE " + e.Id + ": after load: " + ex.Message); }
            }
        }

        /// <summary>LogicGraphFiles.MoreFiles: a loaded code copy's definition file, kanim-studio/work/&lt;project&gt;/livedev-buildings/&lt;Id&gt;.txt
        /// (its chart is the .logic beside it); null for any other building.</summary>
        private static string CodeChartFile(string id)
        {
            Entry e = entries.Find(x => x.Asm != null && x.Id == id);
            return e == null ? null : Path.Combine(e.Project, "livedev-buildings", id + ".txt");
        }

        private static string Field(string text, string key)
        {
            foreach (string raw in text.Split('\n'))
            {
                string l = raw.Trim();
                if (l.StartsWith(key + "=", StringComparison.Ordinal)) return l.Substring(key.Length + 1);
            }
            return "?";
        }
    }
}
