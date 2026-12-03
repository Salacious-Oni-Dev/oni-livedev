using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using Expr = System.Linq.Expressions.Expression;
using ParameterExpression = System.Linq.Expressions.ParameterExpression;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace OniLiveDev.Code
{
    /// <summary>
    /// live apply. A Build of a studio building's code whose last good build this launch loaded (CodeLoad) goes into the running game as an edit-and-continue update of that same assembly: the build's source as compiled
    /// (bin/src/, written by every build) is compiled again into the baseline over the image that was loaded, the new texts
    /// are diffed against it member by member, and the changed method bodies go to MetadataUpdater.ApplyUpdate (CoreCLR,
    /// DOTNET_MODIFIABLE_ASSEMBLIES=debug, which the host sets). v1 takes body edits only: a change outside method and accessor
    /// bodies (fields, constants, types, signatures, attributes, initializers), a new or removed method, or a file added or
    /// removed waits for the next launch, which loads the new dll at boot. The classifier is the HotReload watcher's
    /// (its Shape and Members), rewritten here without a CSharpSyntaxRewriter subclass
    /// or lambdas (the CodeLib rule). A config method runs once at boot (BuildingConfigManager.RegisterBuilding), so when an
    /// update touches a building config, <see cref="CodeConfigLive"/> builds its template twice, before and after the update,
    /// and copies every value the edit changed onto the live def, its prefab and every placed copy that still holds the old
    /// value.
    /// </summary>
    public static class CodeLive
    {
        /// <summary>One loaded build's live state. Roslyn objects are typed object (CodeLib rule).</summary>
        internal sealed class State
        {
            public string Id, Name, Why;
            public Assembly Asm;
            public List<Type> Configs;
            public byte[] Image, Pdb;
            public string[] Paths, Texts;
            public object Compilation, Baseline, Keep;
            public int Gen;
        }

        /// <summary>A diffed build, made on the build's worker thread and applied on the main thread.</summary>
        public sealed class Plan
        {
            public string Id, Refused;
            public byte[] Meta, Il, Pdb;
            public object Compilation, Baseline;
            public string[] Texts;
            public readonly List<string> Methods = new List<string>();
            public readonly List<string> Types = new List<string>();
        }

        public const string SrcDir = "src";
        private const string PathsFile = "paths.txt";

        private static readonly Dictionary<string, State> states = new Dictionary<string, State>();

        /// <summary>From CodeBuild.Run after a good build: the texts as compiled, so a later launch that loads this dll has the
        /// baseline's source even after the code folder changed.</summary>
        internal static void WriteSource(string bin, string dllMd5, string[] paths, string[] texts)
        {
            string src = Path.Combine(bin, SrcDir);
            if (Directory.Exists(src)) foreach (string f in Directory.GetFiles(src)) File.Delete(f);
            Directory.CreateDirectory(src);
            var list = new StringBuilder("# Live building code: the sources of the build with this dll md5, as compiled, in order (n.cs = line n+2)\ndll=" + dllMd5 + "\n");
            for (int i = 0; i < paths.Length; i++)
            {
                File.WriteAllText(Path.Combine(src, i + ".cs"), texts[i], new UTF8Encoding(false));
                list.Append(paths[i]).Append('\n');
            }
            File.WriteAllText(Path.Combine(src, PathsFile), list.ToString());
        }

        /// <summary>From CodeLoad.Load at boot, after the build loaded: keeps the image as loaded, its pdb and its sources. No
        /// Roslyn here (it is not installed at boot).</summary>
        internal static void Loaded(string id, string name, string project, string dll, byte[] image, string md5, Assembly asm, List<Type> configs)
        {
            var s = new State { Id = id, Name = name, Asm = asm, Configs = configs, Image = image };
            try
            {
                string pdb = Path.ChangeExtension(dll, ".pdb");
                if (!File.Exists(pdb)) s.Why = "the build has no pdb";
                else s.Pdb = File.ReadAllBytes(pdb);
                string bin = Path.GetDirectoryName(dll), list = Path.Combine(bin, SrcDir, PathsFile);
                if (s.Why == null && File.Exists(list))
                {
                    string[] lines = File.ReadAllLines(list);
                    var paths = new List<string>();
                    string had = null;
                    foreach (string l in lines)
                    {
                        if (l.StartsWith("#", StringComparison.Ordinal) || l.Length == 0) continue;
                        if (l.StartsWith("dll=", StringComparison.Ordinal)) had = l.Substring(4);
                        else paths.Add(l);
                    }
                    if (had == md5)
                    {
                        s.Paths = paths.ToArray();
                        s.Texts = new string[paths.Count];
                        for (int i = 0; i < paths.Count; i++) s.Texts[i] = File.ReadAllText(Path.Combine(bin, SrcDir, i + ".cs"));
                    }
                }
                if (s.Why == null && s.Paths == null)
                {
                    // A build from before has no snapshot: the code folder is its source while no file in it is newer.
                    List<string> files = CodeClone.Files(project, id);
                    System.DateTime built = File.GetLastWriteTimeUtc(dll);
                    foreach (string f in files)
                        if (File.GetLastWriteTimeUtc(f) > built) { s.Why = Path.GetFileName(f) + " changed after this build and the build has no source copy (bin/src, from 0.7.94)"; break; }
                    if (s.Why == null)
                    {
                        s.Paths = files.ToArray();
                        s.Texts = new string[files.Count];
                        for (int i = 0; i < files.Count; i++) s.Texts[i] = File.ReadAllText(files[i]);
                    }
                }
            }
            catch (Exception e) { s.Why = "reading its pdb and sources: " + e.Message; }
            lock (states) states[id] = s;
            if (s.Why != null) LiveLog.Write("LIVEDEV-CODE " + id + ": live apply off this launch: " + s.Why);
        }

        /// <summary>On the build's worker thread, after a good build: the update from this launch's code of
        /// <paramref name="id"/> to <paramref name="texts"/>, or null when this launch loaded no build of it.</summary>
        public static Plan Prepare(string id, string[] paths, string[] texts)
        {
            State s;
            lock (states) if (!states.TryGetValue(id, out s)) return null;
            var p = new Plan { Id = id };
            if (s.Why != null) { p.Refused = s.Why; return p; }
            if (!MetadataUpdaterOk(out string why)) { p.Refused = why; return p; }
            try
            {
                if (s.Baseline == null) CodeLibLive.Baseline(s);
                CodeLibLive.Diff(s, paths, texts, p);
            }
            catch (Exception e) { p.Refused = "the diff failed: " + (e.InnerException ?? e).GetType().Name + " " + (e.InnerException ?? e).Message; }
            return p;
        }

        /// <summary>On the main thread: applies <paramref name="p"/> and re-applies the configs it touched. Returns the line
        /// for the Build result.</summary>
        public static string Apply(Plan p)
        {
            State s;
            lock (states) states.TryGetValue(p.Id, out s);
            string line;
            if (s == null) line = "not live";
            else if (p.Refused != null) line = "not live: " + p.Refused + "; the next launch loads it";
            else if (p.Meta == null)
            {
                // Same code as running (whitespace or no change): the texts become the baseline's, as the watcher's Commit.
                s.Compilation = p.Compilation;
                s.Texts = p.Texts;
                line = "live: no method body changed";
            }
            else
            {
                var touched = new List<Type>();
                foreach (Type t in s.Configs) if (p.Types.Contains(t.FullName.Replace('+', '.'))) touched.Add(t);
                List<CodeConfigLive.Snap> before = touched.Count > 0 ? CodeConfigLive.Before(touched) : null;
                string err = ApplyUpdate(s.Asm, p.Meta, p.Il, p.Pdb);
                if (err != null)
                {
                    CodeConfigLive.Drop(before);
                    line = "not live: the runtime refused the update (" + err + "); the next launch loads it";
                }
                else
                {
                    s.Compilation = p.Compilation;
                    s.Baseline = p.Baseline;
                    s.Texts = p.Texts;
                    s.Gen++;
                    line = "live gen " + s.Gen + ": " + p.Methods.Count + " method(s) updated (" + string.Join(", ", p.Methods.ToArray()) + ")";
                    if (before != null) line += "; " + CodeConfigLive.After(before);
                }
            }
            LiveLog.Write("LIVEDEV-CODE " + p.Id + ": " + line);
            return line;
        }

        private static bool MetadataUpdaterOk(out string why)
        {
            why = null;
            Type mu = typeof(object).Assembly.GetType("System.Reflection.Metadata.MetadataUpdater");
            if (mu == null) { why = "this runtime has no MetadataUpdater"; return false; }
            object sup = mu.GetProperty("IsSupported", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (!(sup is bool b) || !b) { why = "MetadataUpdater.IsSupported is false (the game needs DOTNET_MODIFIABLE_ASSEMBLIES=debug at start)"; return false; }
            return true;
        }

        // MetadataUpdater.ApplyUpdate takes ReadOnlySpan<byte>, which reflection cannot pass and this net48 build cannot name:
        // a DynamicMethod wraps each byte[] in a span and calls it.
        private static System.Action<Assembly, byte[], byte[], byte[]> apply;

        private static string ApplyUpdate(Assembly asm, byte[] meta, byte[] il, byte[] pdb)
        {
            try
            {
                if (apply == null)
                {
                    Assembly core = typeof(object).Assembly;
                    Type mu = core.GetType("System.Reflection.Metadata.MetadataUpdater", true);
                    Type span = core.GetType("System.ReadOnlySpan`1", true).MakeGenericType(typeof(byte));
                    MethodInfo m = mu.GetMethod("ApplyUpdate", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Assembly), span, span, span }, null)
                                   ?? throw new MissingMethodException("MetadataUpdater", "ApplyUpdate");
                    ConstructorInfo ctor = span.GetConstructor(new[] { typeof(byte[]) }) ?? throw new MissingMethodException("ReadOnlySpan<byte>", ".ctor(byte[])");
                    var dm = new DynamicMethod("LiveDevApplyUpdate", typeof(void), new[] { typeof(Assembly), typeof(byte[]), typeof(byte[]), typeof(byte[]) }, typeof(CodeLive).Module, true);
                    ILGenerator g = dm.GetILGenerator();
                    g.Emit(OpCodes.Ldarg_0);
                    g.Emit(OpCodes.Ldarg_1); g.Emit(OpCodes.Newobj, ctor);
                    g.Emit(OpCodes.Ldarg_2); g.Emit(OpCodes.Newobj, ctor);
                    g.Emit(OpCodes.Ldarg_3); g.Emit(OpCodes.Newobj, ctor);
                    g.Emit(OpCodes.Call, m);
                    g.Emit(OpCodes.Ret);
                    apply = (System.Action<Assembly, byte[], byte[], byte[]>)dm.CreateDelegate(typeof(System.Action<Assembly, byte[], byte[], byte[]>));
                }
                apply(asm, meta, il, pdb ?? new byte[0]);
                return null;
            }
            catch (Exception e)
            {
                Exception x = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                return x.GetType().Name + ": " + x.Message;
            }
        }
    }

    /// <summary>Builds the baseline and diff with Roslyn types confined to this helper (the CodeLib rule): no lambdas, no LINQ over Roslyn types,
    /// no subclass of a Roslyn type; every signature names BCL or OniLiveDev types only. The two callbacks the baseline takes
    /// are expression trees over <see cref="EncInfo"/> and <see cref="LocalSig"/>, which take and give boxed handles.</summary>
    internal static class CodeLibLive
    {
        private static readonly Guid SlotMap = new Guid("755F52A8-91C5-45BE-B4B8-209571E552BD"),
            LambdaMap = new Guid("A643004C-0240-496F-A783-30D64F4979DE"),
            StateMap = new Guid("8B78CD68-2EDE-420B-980B-E15884B8AAA3");

        /// <summary>The compilation of the build this launch loaded, from its source copy, and the EnC baseline over the image
        /// as loaded (the HotReload watcher's EnsureBaseline).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Baseline(CodeLive.State s)
        {
            var comp = (Microsoft.CodeAnalysis.CSharp.CSharpCompilation)CodeLibBuild.CreateCompilation(s.Name, s.Paths, s.Texts);
            ImmutableArray<byte> image = ImmutableArray.Create(s.Image, 0, s.Image.Length);
            var pe = new System.Reflection.PortableExecutable.PEReader(image);
            System.Reflection.Metadata.MetadataReaderProvider pdbProvider = System.Reflection.Metadata.MetadataReaderProvider.FromPortablePdbImage(ImmutableArray.Create(s.Pdb, 0, s.Pdb.Length));
            System.Reflection.Metadata.MetadataReader pdb = pdbProvider.GetMetadataReader();
            ParameterExpression h = Expr.Parameter(typeof(System.Reflection.Metadata.MethodDefinitionHandle), "h");
            MethodInfo encM = typeof(CodeLibLive).GetMethod(nameof(EncInfo), BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo sigM = typeof(CodeLibLive).GetMethod(nameof(LocalSig), BindingFlags.NonPublic | BindingFlags.Static);
            var enc = Expr.Lambda<Func<System.Reflection.Metadata.MethodDefinitionHandle, Microsoft.CodeAnalysis.Emit.EditAndContinueMethodDebugInformation>>(
                Expr.Convert(Expr.Call(encM, Expr.Constant(pdb, typeof(object)), Expr.Convert(h, typeof(object))),
                    typeof(Microsoft.CodeAnalysis.Emit.EditAndContinueMethodDebugInformation)), h).Compile();
            var sig = Expr.Lambda<Func<System.Reflection.Metadata.MethodDefinitionHandle, System.Reflection.Metadata.StandaloneSignatureHandle>>(
                Expr.Convert(Expr.Call(sigM, Expr.Constant(pe, typeof(object)), Expr.Convert(h, typeof(object))),
                    typeof(System.Reflection.Metadata.StandaloneSignatureHandle)), h).Compile();
            Microsoft.CodeAnalysis.Emit.EmitBaseline b = Microsoft.CodeAnalysis.Emit.EmitBaseline.CreateInitialBaseline(comp,
                Microsoft.CodeAnalysis.ModuleMetadata.CreateFromImage(image), enc, sig, true);
            s.Compilation = comp;
            s.Baseline = b;
            s.Keep = new object[] { pe, pdbProvider };
            LiveLog.Write("LIVEDEV-CODE " + s.Id + ": live baseline from the loaded " + s.Name + ".dll (" + s.Paths.Length + " files)");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object EncInfo(object reader, object handle)
        {
            var pdb = (System.Reflection.Metadata.MetadataReader)reader;
            var h = (System.Reflection.Metadata.MethodDefinitionHandle)handle;
            ImmutableArray<byte> slots = ImmutableArray<byte>.Empty, lambdas = ImmutableArray<byte>.Empty, states = ImmutableArray<byte>.Empty;
            foreach (System.Reflection.Metadata.CustomDebugInformationHandle ch in pdb.GetCustomDebugInformation(h))
            {
                System.Reflection.Metadata.CustomDebugInformation cdi = pdb.GetCustomDebugInformation(ch);
                Guid kind = pdb.GetGuid(cdi.Kind);
                if (kind == SlotMap) slots = pdb.GetBlobContent(cdi.Value);
                else if (kind == LambdaMap) lambdas = pdb.GetBlobContent(cdi.Value);
                else if (kind == StateMap) states = pdb.GetBlobContent(cdi.Value);
            }
            return Microsoft.CodeAnalysis.Emit.EditAndContinueMethodDebugInformation.Create(slots, lambdas, states);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object LocalSig(object peReader, object handle)
        {
            var pe = (System.Reflection.PortableExecutable.PEReader)peReader;
            var h = (System.Reflection.Metadata.MethodDefinitionHandle)handle;
            int rva = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe).GetMethodDefinition(h).RelativeVirtualAddress;
            return rva > 0 ? System.Reflection.Metadata.PEReaderExtensions.GetMethodBody(pe, rva).LocalSignature : default(System.Reflection.Metadata.StandaloneSignatureHandle);
        }

        /// <summary>The update from the state's sources to <paramref name="texts"/> (the watcher's Reload, body edits only).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Diff(CodeLive.State s, string[] paths, string[] texts, CodeLive.Plan p)
        {
            if (paths.Length != s.Paths.Length) { p.Refused = "a code file was added or removed"; return; }
            for (int i = 0; i < paths.Length; i++)
                if (!string.Equals(paths[i], s.Paths[i], StringComparison.Ordinal)) { p.Refused = "a code file was added, removed or renamed (" + Path.GetFileName(paths[i]) + ")"; return; }
            var old = (Microsoft.CodeAnalysis.CSharp.CSharpCompilation)s.Compilation;
            Microsoft.CodeAnalysis.CSharp.CSharpCompilation next = old;
            var changed = new List<int>();
            for (int i = 0; i < paths.Length; i++)
            {
                if (string.Equals(texts[i], s.Texts[i], StringComparison.Ordinal)) continue;
                Microsoft.CodeAnalysis.SyntaxTree ot = TreeOf(old, paths[i]);
                if (ot == null) { p.Refused = "the baseline has no tree for " + Path.GetFileName(paths[i]); return; }
                next = next.ReplaceSyntaxTree(ot, (Microsoft.CodeAnalysis.SyntaxTree)CodeLibBuild.ParseTree(paths[i], texts[i]));
                changed.Add(i);
            }
            p.Texts = texts;
            p.Compilation = next;
            if (changed.Count == 0) { p.Baseline = s.Baseline; return; }
            var edits = new List<Microsoft.CodeAnalysis.Emit.SemanticEdit>();
            var refuse = new List<string>();
            foreach (int i in changed)
            {
                string file = Path.GetFileName(paths[i]);
                Microsoft.CodeAnalysis.SyntaxTree ot = TreeOf(old, paths[i]), nt = TreeOf(next, paths[i]);
                if (!string.Equals(Shape(ot), Shape(nt), StringComparison.Ordinal))
                {
                    refuse.Add(file + ": a change outside method bodies (fields, constants, types, signatures, attributes or initializers)");
                    continue;
                }
                var oSym = new Dictionary<string, object>(StringComparer.Ordinal);
                var oText = new Dictionary<string, string>(StringComparer.Ordinal);
                var nSym = new Dictionary<string, object>(StringComparer.Ordinal);
                var nText = new Dictionary<string, string>(StringComparer.Ordinal);
                Members(ot, old.GetSemanticModel(ot), oSym, oText);
                Members(nt, next.GetSemanticModel(nt), nSym, nText);
                foreach (string k in oText.Keys) if (!nText.ContainsKey(k)) refuse.Add(Short(k) + ": removed or renamed");
                foreach (string k in nText.Keys) if (!oText.ContainsKey(k)) refuse.Add(Short(k) + ": a new method (live apply takes changes inside method bodies)");
                foreach (KeyValuePair<string, string> kv in nText)
                {
                    if (!oText.TryGetValue(kv.Key, out string was) || string.Equals(was, kv.Value, StringComparison.Ordinal)) continue;
                    var os = (Microsoft.CodeAnalysis.IMethodSymbol)oSym[kv.Key];
                    var ns = (Microsoft.CodeAnalysis.IMethodSymbol)nSym[kv.Key];
                    edits.Add(new Microsoft.CodeAnalysis.Emit.SemanticEdit(Microsoft.CodeAnalysis.Emit.SemanticEditKind.Update, os, ns));
                    p.Methods.Add(ns.ContainingType.Name + "." + ns.Name);
                    string type = ns.ContainingType.ToDisplayString(Microsoft.CodeAnalysis.SymbolDisplayFormat.FullyQualifiedFormat);
                    if (type.StartsWith("global::", StringComparison.Ordinal)) type = type.Substring(8);
                    if (!p.Types.Contains(type)) p.Types.Add(type);
                }
            }
            if (refuse.Count > 0) { p.Refused = string.Join("; ", refuse.ToArray()); return; }
            if (edits.Count == 0) { p.Baseline = s.Baseline; return; }
            ParameterExpression sym = Expr.Parameter(typeof(Microsoft.CodeAnalysis.ISymbol), "s");
            Func<Microsoft.CodeAnalysis.ISymbol, bool> none = Expr.Lambda<Func<Microsoft.CodeAnalysis.ISymbol, bool>>(Expr.Constant(false), sym).Compile();
            using (var meta = new MemoryStream())
            using (var il = new MemoryStream())
            using (var pd = new MemoryStream())
            {
                Microsoft.CodeAnalysis.Emit.EmitDifferenceResult r;
                try { r = next.EmitDifference((Microsoft.CodeAnalysis.Emit.EmitBaseline)s.Baseline, edits, none, meta, il, pd, CancellationToken.None); }
                catch (Exception e)
                {
                    // The watcher's known crash: two updated methods of one type that both hold lambdas (Program.cs Split).
                    p.Refused = "the emitter crashed (" + e.GetType().Name + ": " + e.Message + "); build after changing one method at a time";
                    return;
                }
                if (!r.Success)
                {
                    string first = null;
                    foreach (Microsoft.CodeAnalysis.Diagnostic d in r.Diagnostics)
                        if (d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error) { first = d.ToString(); break; }
                    p.Refused = "the update did not emit (" + (first ?? "no error given") + ")";
                    return;
                }
                p.Meta = meta.ToArray();
                p.Il = il.ToArray();
                p.Pdb = pd.ToArray();
                p.Baseline = r.Baseline;
            }
        }

        private static Microsoft.CodeAnalysis.SyntaxTree TreeOf(Microsoft.CodeAnalysis.Compilation c, string path)
        {
            foreach (Microsoft.CodeAnalysis.SyntaxTree t in c.SyntaxTrees)
                if (string.Equals(t.FilePath, path, StringComparison.Ordinal)) return t;
            return null;
        }

        private static string Short(string docId)
        {
            int colon = docId.IndexOf(':');
            return colon >= 0 ? docId.Substring(colon + 1) : docId;
        }

        /// <summary>Every method-like member of the tree with its full text, keyed by its documentation id (the watcher's
        /// Members: methods, constructors, operators, accessors, expression-bodied properties and indexers).</summary>
        private static void Members(Microsoft.CodeAnalysis.SyntaxTree tree, Microsoft.CodeAnalysis.SemanticModel model, Dictionary<string, object> syms, Dictionary<string, string> texts)
        {
            foreach (Microsoft.CodeAnalysis.SyntaxNode node in tree.GetRoot().DescendantNodes())
            {
                Microsoft.CodeAnalysis.IMethodSymbol m = null;
                if (node is Microsoft.CodeAnalysis.CSharp.Syntax.BaseMethodDeclarationSyntax bm)
                    m = Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetDeclaredSymbol(model, bm);
                else if (node is Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax ad)
                    m = Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetDeclaredSymbol(model, ad);
                else if (node is Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax pd && pd.ExpressionBody != null)
                    m = Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetDeclaredSymbol(model, pd)?.GetMethod;
                else if (node is Microsoft.CodeAnalysis.CSharp.Syntax.IndexerDeclarationSyntax ix && ix.ExpressionBody != null)
                    m = Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetDeclaredSymbol(model, ix)?.GetMethod;
                if (m == null) continue;
                string key = m.GetDocumentationCommentId() ?? m.ToDisplayString();
                string text = node.ToFullString();
                if (texts.TryGetValue(key, out string had)) texts[key] = had + text;
                else { texts[key] = text; syms[key] = m.PartialImplementationPart ?? m; }
            }
        }

        /// <summary>The tree's tokens without using directives, whole method declarations, accessor bodies and expression
        /// bodies (the watcher's Stripper, as skipped spans): equal shapes mean the change is in bodies or in methods only.</summary>
        private static string Shape(Microsoft.CodeAnalysis.SyntaxTree tree)
        {
            Microsoft.CodeAnalysis.SyntaxNode root = tree.GetRoot();
            var skipStart = new List<int>();
            var skipEnd = new List<int>();
            foreach (Microsoft.CodeAnalysis.SyntaxNode node in root.DescendantNodes())
            {
                if (node is Microsoft.CodeAnalysis.CSharp.Syntax.UsingDirectiveSyntax || node is Microsoft.CodeAnalysis.CSharp.Syntax.BaseMethodDeclarationSyntax)
                {
                    skipStart.Add(node.Span.Start); skipEnd.Add(node.Span.End);
                }
                else if (node is Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax ad)
                {
                    if (ad.Body != null) { skipStart.Add(ad.Body.Span.Start); skipEnd.Add(ad.Body.Span.End); }
                    if (ad.ExpressionBody != null) { skipStart.Add(ad.ExpressionBody.Span.Start); skipEnd.Add(ad.SemicolonToken.Span.End); }
                }
                else if (node is Microsoft.CodeAnalysis.CSharp.Syntax.BasePropertyDeclarationSyntax bp)
                {
                    Microsoft.CodeAnalysis.CSharp.Syntax.ArrowExpressionClauseSyntax body = null;
                    Microsoft.CodeAnalysis.SyntaxToken semi = default(Microsoft.CodeAnalysis.SyntaxToken);
                    if (bp is Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax pd) { body = pd.ExpressionBody; semi = pd.SemicolonToken; }
                    else if (bp is Microsoft.CodeAnalysis.CSharp.Syntax.IndexerDeclarationSyntax ix) { body = ix.ExpressionBody; semi = ix.SemicolonToken; }
                    if (body != null) { skipStart.Add(body.Span.Start); skipEnd.Add(semi.Span.End > body.Span.End ? semi.Span.End : body.Span.End); }
                }
            }
            var sb = new StringBuilder();
            foreach (Microsoft.CodeAnalysis.SyntaxToken t in root.DescendantTokens())
            {
                int at = t.SpanStart;
                bool skipped = false;
                for (int k = 0; k < skipStart.Count; k++) if (at >= skipStart[k] && at < skipEnd[k]) { skipped = true; break; }
                if (!skipped) sb.Append(t.Text).Append(' ');
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// Reapplies building configuration. The game runs a building's config once, in
    /// BuildingConfigManager.RegisterBuilding: CreateBuildingDef, then a template from its private baseTemplate through
    /// ConfigureBuildingTemplate, BuildingLoader.CreateBuildingComplete and DoPostConfigureComplete; a placed copy then takes
    /// its values from that prefab and the def (EnergyConsumer.OnPrefabInit caches EnergyConsumptionWhenActive). So for each
    /// config an update touches, <see cref="Before"/> runs those same steps on a throw-away template with the config's old
    /// code and <see cref="After"/> with the new, without PostProcess (it adds the tech item again), the under-construction
    /// and preview prefabs or AddBuildingDef. A value the two differ in is the edit's: it is copied onto the live def, the
    /// live prefab and every placed copy where that value still equals the old template's (a value the game changed since is
    /// kept). Values are value types, strings and arrays of them; a footprint change, a component added or removed and
    /// object-valued fields (port lists, state machine defs) wait for the next launch.
    /// CreateBuildingComplete hands each template to Assets.AddPrefab, which logs "duplicate tag, ignoring" and keeps the live one.
    /// </summary>
    internal static class CodeConfigLive
    {
        internal sealed class Snap
        {
            public Type Type;
            public IBuildingConfig Config;
            public BuildingDef Live, OldDef;
            public GameObject OldGo;
            public string Why;
        }

        private static readonly HashSet<string> DefSkip = new HashSet<string>
        {
            "BuildingComplete", "BuildingUnderConstruction", "BuildingPreview", "RequiredDlcIds", "ForbiddenDlcIds", "CraftRecipe",
            "DecorBlockTileInfo", "DecorPlaceBlockTileInfo",
        };

        private static readonly HashSet<string> Footprint = new HashSet<string> { "WidthInCells", "HeightInCells", "PlacementOffsets" };

        private static readonly Dictionary<Type, bool> valueLike = new Dictionary<Type, bool>();

        internal static List<Snap> Before(List<Type> configs)
        {
            var snaps = new List<Snap>();
            Dictionary<IBuildingConfig, BuildingDef> table = Traverse.Create(BuildingConfigManager.Instance).Field("configTable").GetValue<Dictionary<IBuildingConfig, BuildingDef>>();
            foreach (Type t in configs)
            {
                var s = new Snap { Type = t };
                snaps.Add(s);
                foreach (KeyValuePair<IBuildingConfig, BuildingDef> kv in table)
                    if (kv.Key.GetType() == t) { s.Config = kv.Key; s.Live = kv.Value; break; }
                if (s.Config == null) { s.Why = "not registered at this launch"; continue; }
                try
                {
                    s.OldDef = s.Config.CreateBuildingDef();
                    s.OldGo = Template(s.Config, s.OldDef, s.Live);
                }
                catch (Exception e) { s.Why = "its old template threw " + Unwrap(e); }
            }
            return snaps;
        }

        internal static void Drop(List<Snap> snaps)
        {
            if (snaps == null) return;
            foreach (Snap s in snaps) Destroy(s.OldGo, s.OldDef);
        }

        internal static string After(List<Snap> snaps)
        {
            var parts = new List<string>();
            foreach (Snap s in snaps)
            {
                if (s.Why != null) { parts.Add(s.Type.Name + " " + s.Why + ", not re-applied"); continue; }
                BuildingDef newDef = null;
                GameObject newGo = null;
                try
                {
                    newDef = s.Config.CreateBuildingDef();
                    newGo = Template(s.Config, newDef, s.Live);
                    parts.Add(s.Type.Name + " " + Copy(s, newDef, newGo));
                }
                catch (Exception e) { parts.Add(s.Type.Name + " re-apply threw " + Unwrap(e)); }
                finally
                {
                    Destroy(s.OldGo, s.OldDef);
                    Destroy(newGo, newDef);
                }
            }
            return string.Join("; ", parts.ToArray());
        }

        /// <summary>BuildingConfigManager's baseTemplate (BuildingConfigManager) is a plain scene object, unlike the per-building
        /// templates it makes (DontDestroyOnLoad at:73), so it is destroyed when the game scene loads and Instantiate on it throws
        /// "The Object you want to instantiate is null" (first live run). CodeLoad's LegacyModMain.Load
        /// postfix calls this while it still lives: one inactive copy, kept across scenes, that Template instantiates instead.</summary>
        private static GameObject keptBase;

        internal static void KeepBase()
        {
            if (keptBase != null) return;
            try
            {
                GameObject t = Traverse.Create(BuildingConfigManager.Instance).Field("baseTemplate").GetValue<GameObject>();
                if (t == null) { LiveLog.Write("LIVEDEV-CODE live: no baseTemplate to keep; a live build will not re-apply configs"); return; }
                keptBase = UnityEngine.Object.Instantiate(t);
                keptBase.name = "LiveDevBuildingTemplate";
                keptBase.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(keptBase);
            }
            catch (Exception ex) { LiveLog.Write("LIVEDEV-CODE live: keeping baseTemplate: " + ex.Message); }
        }

        /// <summary>The steps of RegisterBuilding up to DoPostConfigureComplete, on a copy of the kept baseTemplate that nothing keeps.</summary>
        private static GameObject Template(IBuildingConfig config, BuildingDef def, BuildingDef live)
        {
            GameObject template = keptBase;
            if (template == null) throw new InvalidOperationException("no kept baseTemplate (KeepBase did not run at load)");
            def.RequiredDlcIds = live.RequiredDlcIds;
            def.ForbiddenDlcIds = live.ForbiddenDlcIds;
            GameObject go = UnityEngine.Object.Instantiate(template);
            KPrefabID id = go.GetComponent<KPrefabID>();
            id.PrefabTag = def.Tag;
            id.SetDlcRestrictions(def);
            go.name = def.PrefabID + "LiveTemplate";
            go.GetComponent<Building>().Def = def;
            go.GetComponent<OccupyArea>().SetCellOffsets(def.PlacementOffsets);
            go.AddTag(GameTags.RoomProberBuilding);
            config.ConfigureBuildingTemplate(go, def.Tag);
            def.BuildingComplete = BuildingLoader.Instance.CreateBuildingComplete(go, def);
            config.DoPostConfigureComplete(def.BuildingComplete);
            return go;
        }

        private static string Copy(Snap s, BuildingDef newDef, GameObject newGo)
        {
            var changes = new List<string>();
            var notes = new List<string>();
            BuildingDef live = s.Live;
            var defDone = new List<DefChange>();
            bool recipe = false;
            for (Type t = typeof(BuildingDef); t != null && t != typeof(ScriptableObject); t = t.BaseType)
            {
                foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (DefSkip.Contains(f.Name) || !ValueLike(f.FieldType)) continue;
                    object o = f.GetValue(s.OldDef), n = f.GetValue(newDef);
                    if (Same(o, n)) continue;
                    if (Footprint.Contains(f.Name)) { notes.Add(f.Name + " (footprint) waits for the next launch"); continue; }
                    if (!Same(f.GetValue(live), o)) { notes.Add("def " + f.Name + " kept (changed in game)"); continue; }
                    f.SetValue(live, Clone(n));
                    defDone.Add(new DefChange { F = f, O = o, N = n });
                    changes.Add("def " + f.Name + " " + Show(o) + " -> " + Show(n));
                    if (f.Name == "Mass" || f.Name == "MaterialCategory") recipe = true;
                }
            }
            if (recipe && live.CraftRecipe != null && live.MaterialCategory != null && live.Mass != null)
            {
                // What PostProcess puts in the build recipe, from the new mass and materials.
                live.CraftRecipe.Ingredients.Clear();
                for (int i = 0; i < live.MaterialCategory.Length && i < live.Mass.Length; i++)
                    live.CraftRecipe.Ingredients.Add(new Recipe.Ingredient(live.MaterialCategory[i], (int)live.Mass[i]));
            }
            var placed = new List<GameObject>();
            foreach (BuildingComplete bc in Components.BuildingCompletes.Items)
                if (bc != null && bc.Def == live) placed.Add(bc.gameObject);
            Component[] oldComps = s.OldGo.GetComponents<Component>(), newComps = newGo.GetComponents<Component>();
            if (!SameKinds(oldComps, newComps)) notes.Add("a component was added or removed: that waits for the next launch");
            var seen = new Dictionary<Type, int>();
            foreach (Component co in oldComps)
            {
                if (co == null) continue;
                Type ct = co.GetType();
                seen.TryGetValue(ct, out int k);
                seen[ct] = k + 1;
                if (ct == typeof(Transform) || ct == typeof(KPrefabID)) continue;
                Component cn = Nth(newGo, ct, k);
                if (cn == null) continue;
                for (Type t = ct; t != null && t != typeof(KMonoBehaviour) && t != typeof(MonoBehaviour) && t != typeof(Component); t = t.BaseType)
                {
                    foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        // A DefHandle (StateMachineController.defHandle) is an index each template gets anew, never the edit's.
                        if (!ValueLike(f.FieldType) || f.FieldType == typeof(DefHandle)) continue;
                        object o = f.GetValue(co), n = f.GetValue(cn);
                        if (Same(o, n)) continue;
                        int onPrefab = Set(Nth(live.BuildingComplete, ct, k), f, o, n);
                        int onPlaced = 0;
                        foreach (GameObject go in placed) onPlaced += Set(Nth(go, ct, k), f, o, n);
                        changes.Add(ct.Name + "." + f.Name + " " + Show(o) + " -> " + Show(n) + " (" + (onPrefab == 1 ? "prefab" : "prefab kept") + ", " + onPlaced + " of " + placed.Count + " placed)");
                    }
                }
            }
            foreach (DefChange d in defDone) Spawned(d, s.OldGo, live, placed, changes);
            string head = changes.Count == 0 ? "re-applied, no value changed" : "re-applied: " + string.Join(", ", changes.ToArray());
            return head + (notes.Count > 0 ? "; " + string.Join("; ", notes.ToArray()) : "");
        }

        private sealed class DefChange
        {
            public FieldInfo F;
            public object O, N;
        }

        /// <summary>spawn-time copies. A component can copy a def value onto
        /// itself when a placed copy is made: EnergyConsumer.OnPrefabInit sets BaseWattageRating from
        /// Def.EnergyConsumptionWhenActive (EnergyConsumer), and WattsNeededWhenActive then prefers it. Templates are
        /// inactive, so KMonoBehaviour.Awake never runs OnPrefabInit on them and they hold 0: the template diff above cannot see
        /// such a value. So for each def value this edit changed, every component on the prefab whose code reads that def field
        /// (ldfld) and, in the same method, stores an instance field of its own of the same type (stfld, or in a property
        /// setter it calls) has that field updated on each placed copy that still holds exactly the old def value. A value the
        /// component derives (scaled, summed) is not an exact copy and stays until the next launch.</summary>
        private static void Spawned(DefChange d, GameObject oldGo, BuildingDef live, List<GameObject> placed, List<string> changes)
        {
            if (live.BuildingComplete == null) return;
            var seen = new Dictionary<Type, int>();
            foreach (Component co in live.BuildingComplete.GetComponents<Component>())
            {
                if (co == null) continue;
                Type ct = co.GetType();
                seen.TryGetValue(ct, out int k);
                seen[ct] = k + 1;
                foreach (FieldInfo cf in CopiesOf(ct, d.F))
                {
                    Component ot = Nth(oldGo, ct, k);
                    if (ot != null && Same(cf.GetValue(ot), d.O)) continue; // the template holds it, so the diff above did it
                    int onPlaced = 0;
                    foreach (GameObject go in placed) onPlaced += Set(Nth(go, ct, k), cf, d.O, d.N);
                    changes.Add(ct.Name + "." + cf.Name + " " + Show(d.O) + " -> " + Show(d.N) + " (from def " + d.F.Name + " at spawn, " + onPlaced + " of " + placed.Count + " placed)");
                }
            }
        }

        private static readonly Dictionary<string, List<FieldInfo>> copies = new Dictionary<string, List<FieldInfo>>();

        private static List<FieldInfo> CopiesOf(Type ct, FieldInfo df)
        {
            string key = ct.AssemblyQualifiedName + "|" + df.DeclaringType.FullName + "." + df.Name;
            if (copies.TryGetValue(key, out List<FieldInfo> found)) return found;
            var list = new List<FieldInfo>();
            for (Type t = ct; t != null && t != typeof(KMonoBehaviour) && t != typeof(MonoBehaviour) && t != typeof(Component); t = t.BaseType)
            {
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (!MayRead(m, df)) continue;
                    List<CodeInstruction> code = Body(m);
                    if (code == null) continue;
                    bool reads = false;
                    foreach (CodeInstruction c in code)
                        if ((c.opcode == OpCodes.Ldfld || c.opcode == OpCodes.Ldflda) && IsField(c.operand, df)) { reads = true; break; }
                    if (!reads) continue;
                    foreach (CodeInstruction c in code)
                    {
                        if (c.opcode == OpCodes.Stfld) AddCopy(list, c.operand as FieldInfo, ct, df);
                        else if ((c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt) && c.operand is MethodInfo setter
                                 && setter.Name.StartsWith("set_", StringComparison.Ordinal) && setter.DeclaringType != null && setter.DeclaringType.IsAssignableFrom(ct))
                        {
                            List<CodeInstruction> body = Body(setter);
                            if (body == null) continue;
                            foreach (CodeInstruction b in body) if (b.opcode == OpCodes.Stfld) AddCopy(list, b.operand as FieldInfo, ct, df);
                        }
                    }
                }
            }
            copies[key] = list;
            return list;
        }

        /// <summary>A quick IL byte check before the full read: in the def's own module a read of the field is ldfld (0x7B) or
        /// ldflda (0x7C) and its field token, little endian. Another module refers to it through a member ref, so read those.</summary>
        private static bool MayRead(MethodInfo m, FieldInfo df)
        {
            byte[] il;
            try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch (Exception) { return false; }
            if (il == null) return false;
            if (m.Module != df.Module) return true;
            int tok = df.MetadataToken;
            for (int i = 0; i + 4 < il.Length; i++)
                if ((il[i] == 0x7B || il[i] == 0x7C) && il[i + 1] == (byte)tok && il[i + 2] == (byte)(tok >> 8) && il[i + 3] == (byte)(tok >> 16) && il[i + 4] == (byte)(tok >> 24))
                    return true;
            return false;
        }

        private static List<CodeInstruction> Body(MethodBase m)
        {
            try { return m.GetMethodBody() == null ? null : PatchProcessor.GetOriginalInstructions(m); }
            catch (Exception) { return null; }
        }

        private static bool IsField(object operand, FieldInfo df) => operand is FieldInfo f && f.MetadataToken == df.MetadataToken && f.Module == df.Module;

        private static void AddCopy(List<FieldInfo> list, FieldInfo f, Type ct, FieldInfo df)
        {
            if (f == null || f.IsStatic || f.FieldType != df.FieldType || !f.DeclaringType.IsAssignableFrom(ct)) return;
            foreach (FieldInfo have in list) if (have.MetadataToken == f.MetadataToken && have.Module == f.Module) return;
            list.Add(f);
        }

        private static int Set(Component c, FieldInfo f, object o, object n)
        {
            if (c == null || !Same(f.GetValue(c), o)) return 0;
            f.SetValue(c, Clone(n));
            return 1;
        }

        private static Component Nth(GameObject go, Type t, int k)
        {
            if (go == null) return null;
            int i = 0;
            foreach (Component c in go.GetComponents<Component>())
                if (c != null && c.GetType() == t && i++ == k) return c;
            return null;
        }

        private static bool SameKinds(Component[] a, Component[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if ((a[i] == null ? null : a[i].GetType()) != (b[i] == null ? null : b[i].GetType())) return false;
            return true;
        }

        /// <summary>Primitives, enums, strings, structs made only of those, and one-dimensional arrays of them.</summary>
        private static bool ValueLike(Type t) => ValueLike(t, 0);

        private static bool ValueLike(Type t, int depth)
        {
            if (t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal)) return true;
            if (depth > 4 || t.IsPointer || t.IsByRef) return false;
            if (t.IsArray) return t.GetArrayRank() == 1 && !t.GetElementType().IsArray && ValueLike(t.GetElementType(), depth + 1);
            if (!t.IsValueType) return false;
            if (depth == 0 && valueLike.TryGetValue(t, out bool known)) return known;
            bool ok = true;
            foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if (f.FieldType != t && !ValueLike(f.FieldType, depth + 1)) { ok = false; break; }
            if (depth == 0) valueLike[t] = ok;
            return ok;
        }

        private static bool Same(object a, object b)
        {
            if (a == null || b == null) return a == null && b == null;
            if (a is Array x && b is Array y)
            {
                if (x.Length != y.Length) return false;
                for (int i = 0; i < x.Length; i++) if (!Equals(x.GetValue(i), y.GetValue(i))) return false;
                return true;
            }
            return a.Equals(b);
        }

        private static object Clone(object v) => v is Array a ? a.Clone() : v;

        private static string Show(object v)
        {
            if (v == null) return "null";
            if (v is Array a) return "[" + a.Length + "]";
            if (v is float f) return f.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            string s = v.ToString();
            return s.Length > 40 ? s.Substring(0, 40) + "..." : s;
        }

        private static void Destroy(GameObject go, BuildingDef def)
        {
            if (go != null) UnityEngine.Object.Destroy(go);
            if (def != null) UnityEngine.Object.Destroy(def);
        }

        private static string Unwrap(Exception e)
        {
            while ((e is TargetInvocationException || e is TypeInitializationException) && e.InnerException != null) e = e.InnerException;
            return e.GetType().Name + " " + e.Message;
        }
    }
}
