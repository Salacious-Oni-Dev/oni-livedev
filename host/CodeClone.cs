using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using OniFramework.Studio;

namespace OniLiveDev.Code
{
    /// <summary>
    /// Creates an editable project copy of a building's config and components used by that config alone.
    /// Shared components remain game types. The Roslyn semantic model renames copied type references,
    /// constructors, and literals equal to the base building ID or kanim, under KStudio.&lt;Id&gt;.
    /// A reference still bound to a copied game type is refused to prevent duplicate building registration.
    /// Registration.cs adds strings, the plan-screen entry and technology. This stage writes source only;
    /// the definition has no code= line until the build is registered. Export excludes the copied game source.
    /// </summary>
    public static class CodeClone
    {
        public const string Dir = "livedev-code";

        public static string DirOf(string modRoot, string id) => Path.Combine(Path.Combine(modRoot, Dir), id);

        /// <summary>The project's copied source files (sorted, Registration.cs last), or an empty list.</summary>
        public static List<string> Files(string modRoot, string id)
        {
            var list = new List<string>();
            string dir = DirOf(modRoot, id);
            if (!Directory.Exists(dir)) return list;
            foreach (string f in Directory.GetFiles(dir, "*.cs")) list.Add(f);
            list.Sort((a, b) =>
            {
                bool ra = Path.GetFileName(a) == "Registration.cs", rb = Path.GetFileName(b) == "Registration.cs";
                return ra != rb ? (ra ? 1 : -1) : string.CompareOrdinal(a, b);
            });
            return list;
        }

        /// <summary>The new name of a copied top-level type: the config is &lt;Id&gt;Config, a type named after the base
        /// building takes the Id in its place (AlgaeDistillery -> AlgaeDistilleryBlue), any other gets _&lt;Id&gt;.</summary>
        public static string NewName(string old, string baseId, string id, bool config)
        {
            if (config) return id + "Config";
            if (old == baseId) return id;
            if (old.Contains(baseId)) return old.Replace(baseId, id);
            return old + "_" + id;
        }

        /// <summary>Writes the copy for project kanim <paramref name="kanim"/> (building Id = KanimClones.IdOf) of base
        /// building <paramref name="baseId"/> under <paramref name="modRoot"/>. Returns null and the result line, or why not.</summary>
        public static string Make(string modRoot, string kanim, string baseId, string displayName, out string line)
        {
            line = null;
            if (!CodeLib.CanCompile) return CodeLib.NoCompile("the code copy");
            string id = KanimClones.IdOf(kanim);
            string dir = DirOf(modRoot, id);
            if (Directory.Exists(dir) && Directory.GetFiles(dir, "*.cs").Length > 0) return "already copied: " + dir;
            BuildingDef def = Assets.GetBuildingDef(baseId);
            if (def == null) return baseId + " is not a game building";
            var w = Stopwatch.StartNew();
            List<CodeScan.Part> parts = CodeScan.PartsOf(baseId, out string why);
            if (why != null) return why;
            Type cfg = parts[0].Type;
            // The copied tops: the config, then each own component's outermost type from the config's own assembly.
            var tops = new List<Type> { cfg };
            var skipped = new List<string>();
            for (int i = 1; i < parts.Count; i++)
            {
                CodeScan.Part p = parts[i];
                Type top = CodeSource.Top(p.Type);
                if (p.UsedBy > 1) continue;
                if (top.Assembly != cfg.Assembly || top.IsGenericTypeDefinition) { skipped.Add(top.Name); continue; }
                if (!tops.Contains(top)) tops.Add(top);
            }
            var oldNames = new List<string>();
            var newNames = new List<string>();
            var sources = new List<string>();
            foreach (Type t in tops)
            {
                if (t.Namespace != null) return t.FullName + " is in a namespace: not supported by the code copy";
                string text = CodeSource.Of(t, out why, out long _);
                if (text == null) return why;
                oldNames.Add(t.Name);
                newNames.Add(NewName(t.Name, baseId, id, t == cfg));
                sources.Add(text);
            }
            string anim = def.AnimFiles != null && def.AnimFiles.Length > 0 && def.AnimFiles[0] != null ? def.AnimFiles[0].name : null;
            var litOld = new List<string> { baseId };
            var litNew = new List<string> { id };
            if (!string.IsNullOrEmpty(anim)) { litOld.Add(anim); litNew.Add(kanim + "_kanim"); }
            string ns = "KStudio." + id;
            string reg = Registration(ns, id, baseId, displayName);
            CodeLib.Install();
            string[] texts;
            string report;
            try
            {
                why = CodeLibClone.Rename(sources.ToArray(), oldNames.ToArray(), newNames.ToArray(), litOld.ToArray(), litNew.ToArray(), ns, reg,
                                          out texts, out report);
            }
            catch (Exception e)
            {
                LiveLog.Write("studio code: copy " + baseId + " -> " + id + ": " + e);
                return "rename: " + (e.InnerException ?? e).Message;
            }
            if (why != null) { LiveLog.Write("studio code: copy " + baseId + " -> " + id + " refused: " + why); return why; }
            try
            {
                Directory.CreateDirectory(dir);
                for (int i = 0; i < texts.Length; i++)
                    File.WriteAllText(Path.Combine(dir, newNames[i] + ".cs"), Header(oldNames[i], newNames[i]) + texts[i]);
                File.WriteAllText(Path.Combine(dir, "Registration.cs"), reg);
                File.WriteAllText(Path.Combine(dir, ChartCodeFile), ChartCode(ns));
                var m = new StringBuilder();
                m.Append("# studio building code copy: the base building's own code, renamed; build and register before use\n");
                m.Append("base=").Append(baseId).Append('\n').Append("id=").Append(id).Append('\n');
                for (int i = 0; i < oldNames.Count; i++) m.Append("copied=").Append(oldNames[i]).Append(" -> ").Append(newNames[i]).Append('\n');
                foreach (string s in skipped) m.Append("not copied=").Append(s).Append(" (not in ").Append(cfg.Assembly.GetName().Name).Append(" or generic)\n");
                m.Append("made=").Append(System.DateTime.Now.ToString("yyyy-MM-dd HH:mm")).Append('\n');
                m.Append("chartcode=written with the copy\n");
                File.WriteAllText(Path.Combine(dir, id + ".code.txt"), m.ToString());
            }
            catch (Exception e) { return "write " + dir + ": " + e.Message; }
            line = $"copied {tops.Count} class(es) of {baseId} into {Dir}/{id} as {string.Join(", ", newNames)} in {w.ElapsedMilliseconds} ms; {report}";
            LiveLog.Write("studio code: " + line);
            return null;
        }

        public const string ChartCodeFile = "ChartCode.cs";

        /// <summary>Gives an older copy (no ChartCode.cs, no "chartcode=" line in its &lt;id&gt;.code.txt) the
        /// ChartCode.cs starter, so its chart's "C# method" blocks have methods to call. The marker line is written either way,
        /// so a ChartCode.cs deleted later stays deleted. True when the starter was written now.</summary>
        internal static bool EnsureChartCode(string dir, string id)
        {
            string path = Path.Combine(dir, ChartCodeFile), note = Path.Combine(dir, id + ".code.txt");
            // Only a real copy (Make writes <id>.code.txt); livedev-code/livedev-bak and other folders are left alone.
            if (File.Exists(path) || !File.Exists(note)) return false;
            if (File.ReadAllText(note).Contains("\nchartcode=")) return false;
            File.WriteAllText(path, ChartCode("KStudio." + id));
            File.AppendAllText(note, "chartcode=added " + System.DateTime.Now.ToString("yyyy-MM-dd HH:mm") + " to a copy made before it existed (0.7.105)\n");
            return true;
        }

        /// <summary>The methods a building logic chart's "C# method" block calls (LOGIC-EDITOR-SCOPE.md, the C# escape
        /// hatch; LogicGraph.Bind in the fw Library). Written with every copy and with spare methods, because a Build puts a
        /// changed method body into the running game (CodeLive) while a new method or file waits for the next launch.</summary>
        private static string ChartCode(string ns) =>
            "// ChartCode: methods your building logic chart calls with the \"C# method\" block (method = ChartCode.Run).\n" +
            "// A method here is public static, returns a number or bool, and takes up to 3 numbers (the block's a, b, c),\n" +
            "// optionally after the building itself (KMonoBehaviour building). Build puts a changed method body into the\n" +
            "// running game; a new method or a new file waits for the next launch, so the spare ones below are ready to fill in.\n" +
            "namespace " + ns + "\n{\n" +
            "    public static class ChartCode\n    {\n" +
            "        public static float Run(float a, float b, float c) => a;\n\n" +
            "        public static float RunOn(KMonoBehaviour building, float a, float b, float c) => a;\n\n" +
            "        public static bool Check(KMonoBehaviour building, float a, float b, float c) => a > 0f;\n\n" +
            "        public static float Spare1(float a, float b, float c) => 0f;\n\n" +
            "        public static float Spare2(float a, float b, float c) => 0f;\n" +
            "    }\n}\n";

        private static string Header(string old, string nw) =>
            "// " + nw + ": a copy of the game's " + old + ", reconstructed locally by the OniLiveDev kanim studio and renamed.\n" +
            "// It stays in this project (Export leaves it out). Edit freely; compiling it is P3.\n";

        private static string Esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", "");

        /// <summary>Exported mods retain their standalone boot patches. The host skips these generated classes:
        /// GeneratedBuildings strings/menu (below) and Db.Initialize tech (below) are instead published by
        /// KanimClones.RegisterLive at both boot and live load, before the copied config creates its prefabs.</summary>
        public static string Registration(string ns, string id, string baseId, string displayName) =>
            "// Registration for " + id + ": its strings, its build-menu entry next to " + baseId + " and its tech.\n" +
            "// Generated by the OniLiveDev kanim studio; the game registers " + id + "Config by itself (GeneratedBuildings).\n" +
            "using HarmonyLib;\n\n" +
            "namespace " + ns + "\n{\n" +
            "    [HarmonyPatch(typeof(GeneratedBuildings), nameof(GeneratedBuildings.LoadGeneratedBuildings))]\n" +
            "    public static class Registration\n    {\n" +
            "        public const string Id = \"" + id + "\", Base = \"" + baseId + "\";\n" +
            "        public const string Name = \"" + Esc(displayName ?? id) + "\";\n\n" +
            "        public static void Prefix()\n        {\n" +
            "            string key = \"STRINGS.BUILDINGS.PREFABS.\" + Id.ToUpperInvariant(), up = \"STRINGS.BUILDINGS.PREFABS.\" + Base.ToUpperInvariant();\n" +
            "            Strings.Add(key + \".NAME\", Name);\n" +
            "            Strings.Add(key + \".DESC\", Strings.Get(up + \".DESC\"));\n" +
            "            Strings.Add(key + \".EFFECT\", Strings.Get(up + \".EFFECT\"));\n" +
            "        }\n\n" +
            "        public static void Postfix()\n        {\n" +
            "            foreach (PlanScreen.PlanInfo pi in TUNING.BUILDINGS.PLANORDER)\n            {\n" +
            "                int at = pi.buildingAndSubcategoryData.FindIndex(kv => kv.Key == Base);\n" +
            "                if (at < 0) continue;\n" +
            "                ModUtil.AddBuildingToPlanScreen(pi.category, Id, pi.buildingAndSubcategoryData[at].Value, Base);\n" +
            "                break;\n            }\n        }\n    }\n\n" +
            "    [HarmonyPatch(typeof(Db), nameof(Db.Initialize))]\n" +
            "    public static class RegistrationTech\n    {\n" +
            "        public static void Postfix()\n        {\n" +
            "            foreach (Tech t in Db.Get().Techs.resources)\n" +
            "                if (t.unlockedItemIDs.Contains(Registration.Base) && !t.unlockedItemIDs.Contains(Registration.Id)) { t.unlockedItemIDs.Add(Registration.Id); break; }\n" +
            "        }\n    }\n}\n";
    }

    /// <summary>Renames source with Roslyn types confined to this helper (the CodeLib rule): no lambdas, no LINQ over Roslyn types and
    /// no subclass of a Roslyn type (a CSharpSyntaxRewriter subclass would be a type of this mod that GetTypes fails on
    /// before Install). Edits are text spans found through the semantic model and applied back to front.</summary>
    internal static class CodeLibClone
    {
        private static List<object> refs; // MetadataReference, typed object (CodeLib rule)

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static List<object> Refs() // also the build's references (CodeLibBuild)
        {
            if (refs != null) return refs;
            var list = new List<object>();
            foreach (string dll in Directory.GetFiles(CodeLib.ManagedDir, "*.dll"))
            {
                try { System.Reflection.AssemblyName.GetAssemblyName(dll); } catch (Exception) { continue; }
                list.Add(Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(dll));
            }
            return refs = list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object Compile(string name, object treeList)
        {
            var trees = (List<Microsoft.CodeAnalysis.SyntaxTree>)treeList;
            var mr = new List<Microsoft.CodeAnalysis.MetadataReference>();
            foreach (object o in Refs()) mr.Add((Microsoft.CodeAnalysis.MetadataReference)o);
            return Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(name, trees, mr,
                new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary,
                    allowUnsafe: true));
        }

        private struct Edit { public int Start, Length; public string Text; }
        // Every member signature above and below names only BCL types; Roslyn types stay in locals and casts.

        /// <summary>Renames <paramref name="sources"/> (reconstructed top-level types, global namespace) and wraps each in
        /// <paramref name="ns"/>. Returns null with the renamed <paramref name="texts"/> and a <paramref name="report"/>
        /// line, or why the copy is refused (a name still binds to a copied game type).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static string Rename(string[] sources, string[] oldNames, string[] newNames, string[] litOld, string[] litNew,
                                      string ns, string registration, out string[] texts, out string report)
        {
            texts = null; report = null;
            var w = Stopwatch.StartNew();
            var parse = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Latest);
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < oldNames.Length; i++) map[oldNames[i]] = newNames[i];
            var lits = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < litOld.Length; i++) lits[litOld[i]] = litNew[i];

            var trees = new List<Microsoft.CodeAnalysis.SyntaxTree>();
            foreach (string s in sources) trees.Add(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(s, parse));
            var probe = (Microsoft.CodeAnalysis.CSharp.CSharpCompilation)Compile("KStudioProbe", trees);
            Microsoft.CodeAnalysis.IAssemblySymbol self = probe.Assembly;

            texts = new string[sources.Length];
            int names = 0, literals = 0;
            var litSeen = new List<string>();
            for (int k = 0; k < trees.Count; k++)
            {
                Microsoft.CodeAnalysis.SyntaxTree tree = trees[k];
                Microsoft.CodeAnalysis.SemanticModel model = probe.GetSemanticModel(tree);
                var root = (Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax)tree.GetRoot();
                var edits = new List<Edit>();
                foreach (Microsoft.CodeAnalysis.SyntaxNode node in root.DescendantNodes())
                {
                    if (node is Microsoft.CodeAnalysis.CSharp.Syntax.SimpleNameSyntax sn)
                    {
                        string n = sn.Identifier.ValueText;
                        if (!map.ContainsKey(n)) continue;
                        var sym = (Microsoft.CodeAnalysis.ISymbol)Bound(model, sn);
                        var nt = sym as Microsoft.CodeAnalysis.INamedTypeSymbol;
                        if (nt == null && sym is Microsoft.CodeAnalysis.IMethodSymbol ms && ms.MethodKind == Microsoft.CodeAnalysis.MethodKind.Constructor) nt = ms.ContainingType;
                        if (nt == null || !Copied(nt, self, map)) continue;
                        edits.Add(new Edit { Start = sn.Identifier.SpanStart, Length = sn.Identifier.Span.Length, Text = map[n] });
                        names++;
                    }
                    else if (node is Microsoft.CodeAnalysis.CSharp.Syntax.BaseTypeDeclarationSyntax td)
                    {
                        if (td.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax && map.TryGetValue(td.Identifier.ValueText, out string nn))
                            edits.Add(new Edit { Start = td.Identifier.SpanStart, Length = td.Identifier.Span.Length, Text = nn });
                    }
                    else if (node is Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax cd)
                    {
                        if (cd.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax owner && owner.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax
                            && map.TryGetValue(cd.Identifier.ValueText, out string nn))
                            edits.Add(new Edit { Start = cd.Identifier.SpanStart, Length = cd.Identifier.Span.Length, Text = nn });
                    }
                    else if (node is Microsoft.CodeAnalysis.CSharp.Syntax.DestructorDeclarationSyntax dd)
                    {
                        if (dd.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax owner && owner.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax
                            && map.TryGetValue(dd.Identifier.ValueText, out string nn))
                            edits.Add(new Edit { Start = dd.Identifier.SpanStart, Length = dd.Identifier.Span.Length, Text = nn });
                    }
                    else if (node is Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax le
                             && le.Kind() == Microsoft.CodeAnalysis.CSharp.SyntaxKind.StringLiteralExpression
                             && lits.TryGetValue(le.Token.ValueText, out string nl))
                    {
                        edits.Add(new Edit { Start = le.Token.SpanStart, Length = le.Token.Span.Length, Text = "\"" + nl + "\"" });
                        literals++;
                        if (!litSeen.Contains(le.Token.ValueText)) litSeen.Add(le.Token.ValueText);
                    }
                }
                // The namespace wrap: after the last using directive (or at the top), and at the end.
                int at = 0;
                foreach (Microsoft.CodeAnalysis.CSharp.Syntax.UsingDirectiveSyntax u in root.Usings) at = u.FullSpan.End;
                foreach (Microsoft.CodeAnalysis.CSharp.Syntax.MemberDeclarationSyntax m in root.Members)
                    if (m is Microsoft.CodeAnalysis.CSharp.Syntax.NamespaceDeclarationSyntax) { report = null; return "the reconstructed text of " + oldNames[k] + " declares a namespace: not supported by the code copy"; }
                string src = sources[k];
                edits.Add(new Edit { Start = at, Length = 0, Text = "\nnamespace " + ns + "\n{\n" });
                edits.Add(new Edit { Start = src.Length, Length = 0, Text = "\n}\n" });
                edits.Sort(Later);
                var sb = new StringBuilder(src);
                int last = int.MaxValue;
                for (int i = 0; i < edits.Count; i++)
                {
                    Edit e = edits[i];
                    if (e.Start + e.Length > last) continue; // overlapping (never expected): keep the later one
                    sb.Remove(e.Start, e.Length).Insert(e.Start, e.Text);
                    last = e.Start;
                }
                texts[k] = sb.ToString();
            }
            long renameMs = w.ElapsedMilliseconds;

            // The guard: the renamed text, with Registration.cs, must not bind any name to a copied game type.
            var after = new List<Microsoft.CodeAnalysis.SyntaxTree>();
            foreach (string t in texts) after.Add(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(t, parse));
            after.Add(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(registration, parse));
            var check = (Microsoft.CodeAnalysis.CSharp.CSharpCompilation)Compile("KStudioCheck", after);
            var bad = new StringBuilder();
            int badCount = 0;
            for (int k = 0; k < after.Count; k++)
            {
                Microsoft.CodeAnalysis.SemanticModel model = check.GetSemanticModel(after[k]);
                foreach (Microsoft.CodeAnalysis.SyntaxNode node in after[k].GetRoot().DescendantNodes())
                {
                    if (!(node is Microsoft.CodeAnalysis.CSharp.Syntax.SimpleNameSyntax sn) || !map.ContainsKey(sn.Identifier.ValueText)) continue;
                    var sym = (Microsoft.CodeAnalysis.ISymbol)Bound(model, sn);
                    var nt = sym as Microsoft.CodeAnalysis.INamedTypeSymbol ?? sym?.ContainingType;
                    while (nt != null && nt.ContainingType != null) nt = nt.ContainingType;
                    if (nt == null || nt.ContainingAssembly == null || SymbolEq(nt.ContainingAssembly, check.Assembly) || !map.ContainsKey(nt.Name)) continue;
                    if (badCount++ < 5)
                        bad.Append(badCount == 1 ? "" : "; ").Append(k < oldNames.Length ? newNames[k] : "Registration").Append(".cs:")
                           .Append(after[k].GetLineSpan(sn.Span).StartLinePosition.Line + 1).Append(' ').Append(sn.Identifier.ValueText);
                }
            }
            if (badCount > 0) return badCount + " name(s) still bind to the game's own type (a second " + oldNames[0] + " would register): " + bad;
            int errors = 0;
            string first = null;
            foreach (Microsoft.CodeAnalysis.Diagnostic d in check.GetDiagnostics())
            {
                if (d.Severity != Microsoft.CodeAnalysis.DiagnosticSeverity.Error) continue;
                if (errors++ == 0) first = d.Id + " " + d.GetMessage();
            }
            report = names + " names and " + literals + " literal(s) renamed (" + (litSeen.Count > 0 ? string.Join(", ", litSeen.ToArray()) : "none") + "), rename "
                     + renameMs + " ms, check " + (w.ElapsedMilliseconds - renameMs) + " ms; "
                     + (errors == 0 ? "it compiles as it is" : errors + " compile error(s) to fix before P3 builds it, first: " + first);
            return null;
        }

        private static int Later(Edit a, Edit b) => b.Start != a.Start ? b.Start.CompareTo(a.Start) : b.Length.CompareTo(a.Length);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object Bound(object model, object node)
        {
            Microsoft.CodeAnalysis.SymbolInfo info = Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetSymbolInfo(
                (Microsoft.CodeAnalysis.SemanticModel)model, (Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax)node);
            if (info.Symbol != null) return info.Symbol;
            return info.CandidateSymbols.Length > 0 ? info.CandidateSymbols[0] : null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool SymbolEq(object a, object b) =>
            Microsoft.CodeAnalysis.SymbolEqualityComparer.Default.Equals((Microsoft.CodeAnalysis.ISymbol)a, (Microsoft.CodeAnalysis.ISymbol)b);

        /// <summary>A top-level type declared in the probe's own source (the reconstructed text) whose name is copied.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool Copied(object type, object self, Dictionary<string, string> map)
        {
            Microsoft.CodeAnalysis.INamedTypeSymbol o = ((Microsoft.CodeAnalysis.INamedTypeSymbol)type).OriginalDefinition;
            return o.ContainingType == null && SymbolEq(o.ContainingAssembly, self) && map.ContainsKey(o.Name);
        }
    }
}
