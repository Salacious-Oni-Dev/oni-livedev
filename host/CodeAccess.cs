using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace OniLiveDev.Code
{
    /// <summary>
    /// Fixes access errors through KleiAccess. A studio building's code copy is its own assembly, so a use of a private or internal game member is
    /// CS0122. A publicizer is not the route. Instead each CS0122 site is rewritten to a Harmony accessor cached in a generated
    /// KleiAccess class (KleiAccess.cs in the code folder):
    ///   instance field  x.f            -> KleiAccess.T_f(x)          AccessTools.FieldRef&lt;T,F&gt; (returns ref F: reads, writes, +=, ref args)
    ///   struct field    x.f            -> KleiAccess.T_f(ref x)      AccessTools.StructFieldRef&lt;T,F&gt;
    ///   static field    T.f            -> KleiAccess.T_f()           AccessTools.FieldRef&lt;F&gt;
    ///   constant        T.C            -> its value                  (a literal field has no accessor)
    ///   method          x.M(a, ref b)  -> KleiAccess.T_M(x, a, ref b) AccessTools.MethodDelegate of a generated delegate type
    ///   property        x.P / x.P = v  -> KleiAccess.T_get_P(x) / KleiAccess.T_set_P(x, v)
    /// Harmony's accessors are DynamicMethods that skip visibility on both runtimes, and 0Harmony.dll is the game's own.
    /// Sites it cannot rewrite (an inaccessible type, an overload it cannot pick, a generic method, a struct method, an
    /// event, a compound write to a property) stay as errors with a reason. Fixes nest (x.a.b with both private), so it
    /// repeats the compile until no site is left that it can fix.
    /// </summary>
    internal static class CodeLibAccess
    {
        public const string FileName = "KleiAccess.cs";
        private const int MaxPasses = 8;

        // The CodeLib rule (CodeLibClone): Roslyn types stay in locals and casts; every signature, field and nested type
        // here names BCL types only; no lambdas, no LINQ over Roslyn types.
        private sealed class Entry { public string Name, Key, Body; }
        private struct Edit { public int Start, Length; public string Text; }

        /// <summary>Rewrites every fixable CS0122 site in <paramref name="texts"/> (paths[i] is texts[i]'s file; a path ending
        /// in KleiAccess.cs is the accessor file and is regenerated). <paramref name="ns"/> is the code copy's namespace
        /// (KStudio.&lt;Id&gt;); <paramref name="refs"/> are MetadataReferences typed object. Returns the number of sites fixed;
        /// <paramref name="outTexts"/> holds the new text of each changed file (null when unchanged) and
        /// <paramref name="access"/> the new KleiAccess.cs text (null when no accessor was added). Each site left as it is
        /// adds one line to <paramref name="notes"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int Fix(string ns, string[] paths, string[] texts, List<object> refs, out string[] outTexts, out string access,
                                List<string> notes, out long ms)
        {
            var w = Stopwatch.StartNew();
            outTexts = new string[texts.Length];
            access = null;
            int accessAt = -1;
            for (int i = 0; i < paths.Length; i++)
                if (string.Equals(System.IO.Path.GetFileName(paths[i]), FileName, StringComparison.OrdinalIgnoreCase)) accessAt = i;
            var entries = new List<Entry>();
            if (accessAt >= 0) ReadEntries(texts[accessAt], entries);
            int start = entries.Count;
            var cur = (string[])texts.Clone();
            var refused = new Dictionary<string, string>(StringComparer.Ordinal); // site text + reason, once each
            int fixedSites = 0;
            for (int pass = 0; pass < MaxPasses; pass++)
            {
                // The accessor file of this pass is part of the compile, so a nested site binds through it.
                string accessText = BuildFile(ns, entries);
                var all = new List<string>(cur);
                var allPaths = new List<string>(paths);
                if (accessAt >= 0) all[accessAt] = accessText;
                else { all.Add(accessText); allPaths.Add(FileName); }
                int n = Pass(ns, allPaths.ToArray(), all.ToArray(), refs, entries, refused, out string[] changed);
                if (n == 0) break;
                fixedSites += n;
                for (int i = 0; i < cur.Length; i++)
                    if (changed[i] != null && i != accessAt) { cur[i] = changed[i]; outTexts[i] = changed[i]; }
            }
            if (entries.Count > start) access = BuildFile(ns, entries);
            foreach (KeyValuePair<string, string> kv in refused) notes.Add(kv.Value);
            ms = w.ElapsedMilliseconds;
            return fixedSites;
        }

        /// <summary>One compile; rewrites the CS0122 sites that do not overlap one another. Returns how many it rewrote.</summary>
        private static int Pass(string ns, string[] paths, string[] texts, List<object> refs, List<Entry> entries,
                                Dictionary<string, string> refused, out string[] changed)
        {
            changed = new string[texts.Length];
            var parse = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Latest);
            var trees = new List<Microsoft.CodeAnalysis.SyntaxTree>();
            for (int i = 0; i < texts.Length; i++)
                trees.Add(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
                    Microsoft.CodeAnalysis.Text.SourceText.From(texts[i], Encoding.UTF8), parse, paths[i]));
            var mr = new List<Microsoft.CodeAnalysis.MetadataReference>();
            foreach (object o in refs) mr.Add((Microsoft.CodeAnalysis.MetadataReference)o);
            var comp = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("KStudio.AccessFix", trees, mr,
                new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
                    .WithMetadataImportOptions(Microsoft.CodeAnalysis.MetadataImportOptions.All)); // else private members are not imported: CS1061, not CS0122
            var edits = new Dictionary<int, List<Edit>>();
            int count = 0;
            foreach (Microsoft.CodeAnalysis.Diagnostic d in comp.GetDiagnostics())
            {
                if (d.Id != "CS0122" || !d.Location.IsInSource) continue;
                Microsoft.CodeAnalysis.SyntaxTree tree = d.Location.SourceTree;
                int ti = trees.IndexOf(tree);
                if (ti < 0) continue;
                Microsoft.CodeAnalysis.SemanticModel model = comp.GetSemanticModel(tree);
                Microsoft.CodeAnalysis.SyntaxNode root = tree.GetRoot();
                Microsoft.CodeAnalysis.SyntaxNode node = root.FindNode(d.Location.SourceSpan, false, true);
                string why = Site(ns, comp, model, node, entries, out int s0, out int len, out string text, out string what);
                if (why != null)
                {
                    string at = System.IO.Path.GetFileName(paths[ti]) + ":" + (d.Location.GetLineSpan().StartLinePosition.Line + 1);
                    string key = at + " " + what;
                    if (!refused.ContainsKey(key)) refused[key] = at + " " + what + ": not fixed, " + why;
                    continue;
                }
                if (!edits.TryGetValue(ti, out List<Edit> list)) edits[ti] = list = new List<Edit>();
                bool overlaps = false;
                foreach (Edit e in list) if (s0 < e.Start + e.Length && e.Start < s0 + len) { overlaps = true; break; }
                if (overlaps) continue; // the next pass, against the rewritten outer site
                list.Add(new Edit { Start = s0, Length = len, Text = text });
                count++;
            }
            foreach (KeyValuePair<int, List<Edit>> kv in edits)
            {
                List<Edit> list = kv.Value;
                list.Sort(Later);
                var sb = new StringBuilder(texts[kv.Key]);
                foreach (Edit e in list) { sb.Remove(e.Start, e.Length); sb.Insert(e.Start, e.Text); }
                changed[kv.Key] = sb.ToString();
            }
            return count;
        }

        private static int Later(Edit a, Edit b) => b.Start.CompareTo(a.Start);

        /// <summary>The rewrite of one CS0122 site at <paramref name="nodeObj"/>, or why not. Adds its accessor to entries.</summary>
        private static string Site(string ns, object compObj, object modelObj, object nodeObj, List<Entry> entries,
                                   out int start, out int length, out string text, out string what)
        {
            start = length = 0; text = null; what = "?";
            var comp = (Microsoft.CodeAnalysis.CSharp.CSharpCompilation)compObj;
            var model = (Microsoft.CodeAnalysis.SemanticModel)modelObj;
            var node = (Microsoft.CodeAnalysis.SyntaxNode)nodeObj;
            Microsoft.CodeAnalysis.CSharp.Syntax.SimpleNameSyntax name = node as Microsoft.CodeAnalysis.CSharp.Syntax.SimpleNameSyntax;
            if (name == null)
                foreach (Microsoft.CodeAnalysis.SyntaxNode a in node.AncestorsAndSelf())
                    if (a is Microsoft.CodeAnalysis.CSharp.Syntax.SimpleNameSyntax sn) { name = sn; break; }
            if (name == null)
                foreach (Microsoft.CodeAnalysis.SyntaxNode a in node.DescendantNodesAndSelf())
                    if (a is Microsoft.CodeAnalysis.CSharp.Syntax.SimpleNameSyntax sn) { name = sn; break; }
            if (name == null) return "no member name at the error";
            what = name.Identifier.ValueText;
            Microsoft.CodeAnalysis.SymbolInfo info = Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetSymbolInfo(model, name);
            Microsoft.CodeAnalysis.ISymbol sym = info.Symbol;
            if (sym == null && info.CandidateSymbols.Length == 1) sym = info.CandidateSymbols[0];
            if (sym == null)
                return info.CandidateSymbols.Length > 1 ? "it names " + info.CandidateSymbols.Length + " overloads; call the one you mean by hand" : "the member is not found";
            Microsoft.CodeAnalysis.INamedTypeSymbol owner = sym.ContainingType;
            what = (owner != null ? owner.Name + "." : "") + sym.Name;
            if (sym is Microsoft.CodeAnalysis.ITypeSymbol) return "a private or internal game type cannot be named from the copy";
            if (owner == null) return "not a type member";
            if (!Visible(comp, owner)) return "its type " + owner.ToDisplayString() + " is itself private or internal";

            // Where the site is: x.m (receiver x), base.m / implicit m (receiver this), T.m (static).
            Microsoft.CodeAnalysis.SyntaxNode site = name;
            string recv = null;
            if (name.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax ma && ma.Name == name)
            {
                site = ma;
                if (!sym.IsStatic)
                    recv = ma.Expression is Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax ? "this" : ma.Expression.ToString();
            }
            else if (name.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.MemberBindingExpressionSyntax)
                return "a ?. access: write it as an if and a plain access";
            else if (name.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.QualifiedNameSyntax || name.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.NameColonSyntax)
                return "not an expression site";
            else if (!sym.IsStatic) recv = "this";

            string T = Full(owner);
            bool structOwner = owner.IsValueType;
            string baseName = San(owner.Name) + "_" + San(sym.Name);

            if (sym is Microsoft.CodeAnalysis.IFieldSymbol f)
            {
                if (f.HasConstantValue)
                {
                    string lit = Literal(f.Type, f.ConstantValue);
                    if (lit == null) return "a constant of a type it cannot write";
                    start = site.SpanStart; length = site.Span.Length; text = "(" + lit + ")";
                    return null;
                }
                if (!Visible(comp, f.Type)) return "its field type " + f.Type.ToDisplayString() + " is private or internal";
                string F = Full(f.Type);
                string key = f.GetDocumentationCommentId();
                string an;
                if (f.IsStatic)
                {
                    an = Add(entries, baseName, key, "internal static readonly global::HarmonyLib.AccessTools.FieldRef<" + F + "> {0} = global::HarmonyLib.AccessTools.StaticFieldRefAccess<" + F + ">(global::HarmonyLib.AccessTools.DeclaredField(typeof(" + T + "), \"" + f.Name + "\"));");
                    text = Qual(ns, an) + "()";
                }
                else if (structOwner)
                {
                    an = Add(entries, baseName, key, "internal static readonly global::HarmonyLib.AccessTools.StructFieldRef<" + T + ", " + F + "> {0} = global::HarmonyLib.AccessTools.StructFieldRefAccess<" + T + ", " + F + ">(\"" + f.Name + "\");");
                    if (recv == "this") return "a struct's own field through this";
                    text = Qual(ns, an) + "(ref " + recv + ")";
                }
                else
                {
                    an = Add(entries, baseName, key, "internal static readonly global::HarmonyLib.AccessTools.FieldRef<" + T + ", " + F + "> {0} = global::HarmonyLib.AccessTools.FieldRefAccess<" + T + ", " + F + ">(\"" + f.Name + "\");");
                    text = Qual(ns, an) + "(" + recv + ")";
                }
                start = site.SpanStart; length = site.Span.Length;
                return null;
            }

            if (sym is Microsoft.CodeAnalysis.IMethodSymbol m)
            {
                if (!(site.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax inv) || inv.Expression != site)
                    return "a method used as a value (method group): call it instead";
                if (m.IsGenericMethod) return "a generic method (v2)";
                if (structOwner && !m.IsStatic) return "a struct's method (v2)";
                if (m.ReturnsByRef || m.ReturnsByRefReadonly) return "a ref-returning method";
                if (m.MethodKind != Microsoft.CodeAnalysis.MethodKind.Ordinary) return "not an ordinary method";
                string why = MethodEntry(comp, entries, baseName, T, m, m.Name, "DeclaredMethod", out string an);
                if (why != null) return why;
                var args = new StringBuilder();
                if (!m.IsStatic) args.Append(recv);
                foreach (Microsoft.CodeAnalysis.CSharp.Syntax.ArgumentSyntax arg in inv.ArgumentList.Arguments)
                {
                    if (args.Length > 0) args.Append(", ");
                    args.Append(arg.ToString());
                }
                start = inv.SpanStart; length = inv.Span.Length; text = Qual(ns, an) + "(" + args + ")";
                return null;
            }

            if (sym is Microsoft.CodeAnalysis.IPropertySymbol p)
            {
                if (p.IsIndexer) return "an indexer (v2)";
                if (structOwner && !p.IsStatic) return "a struct's property (v2)";
                Microsoft.CodeAnalysis.SyntaxNode parent = site.Parent;
                bool write = parent is Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax asg0 && asg0.Left == site;
                if (write)
                {
                    var asg = (Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax)parent;
                    if (!Microsoft.CodeAnalysis.CSharpExtensions.IsKind(asg, Microsoft.CodeAnalysis.CSharp.SyntaxKind.SimpleAssignmentExpression) || !(asg.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionStatementSyntax))
                        return "a compound or nested write to a property: write it as x.P = value; on its own line";
                    if (p.SetMethod == null) return "the property has no setter";
                    string why = MethodEntry(comp, entries, baseName.Replace("_" + San(p.Name), "_set_" + San(p.Name)), T, p.SetMethod, p.Name, "DeclaredPropertySetter", out string an);
                    if (why != null) return why;
                    start = asg.SpanStart; length = asg.Span.Length;
                    text = Qual(ns, an) + "(" + (p.IsStatic ? "" : recv + ", ") + asg.Right + ")";
                    return null;
                }
                if (parent is Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax
                    || Microsoft.CodeAnalysis.CSharpExtensions.IsKind(parent, Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreIncrementExpression) || Microsoft.CodeAnalysis.CSharpExtensions.IsKind(parent, Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreDecrementExpression))
                    return "++ or -- on a property: write it as x.P = x.P + 1;";
                if (parent is Microsoft.CodeAnalysis.CSharp.Syntax.ArgumentSyntax argp && !Microsoft.CodeAnalysis.CSharpExtensions.IsKind(argp.RefKindKeyword, Microsoft.CodeAnalysis.CSharp.SyntaxKind.None))
                    return "a property passed by ref or out";
                if (p.GetMethod == null) return "the property has no getter";
                string whyg = MethodEntry(comp, entries, baseName.Replace("_" + San(p.Name), "_get_" + San(p.Name)), T, p.GetMethod, p.Name, "DeclaredPropertyGetter", out string ang);
                if (whyg != null) return whyg;
                start = site.SpanStart; length = site.Span.Length;
                text = Qual(ns, ang) + "(" + (p.IsStatic ? "" : recv) + ")";
                return null;
            }

            if (sym is Microsoft.CodeAnalysis.IEventSymbol) return "an event (v2)";
            return "a " + sym.Kind + " (not a field, method or property)";
        }

        /// <summary>A delegate type for <paramref name="m"/> (the instance first, as Harmony's open MethodDelegate takes it)
        /// and the accessor field that binds it. <paramref name="finder"/> is the AccessTools lookup: DeclaredMethod(type,
        /// name, types), or DeclaredPropertyGetter/Setter(type, name).</summary>
        private static string MethodEntry(object compObj, List<Entry> entries, string baseName, string T, object mObj, string member, string finder, out string an)
        {
            an = null;
            var comp = (Microsoft.CodeAnalysis.CSharp.CSharpCompilation)compObj;
            var m = (Microsoft.CodeAnalysis.IMethodSymbol)mObj;
            if (!m.ReturnsVoid && !Visible(comp, m.ReturnType)) return "its return type " + m.ReturnType.ToDisplayString() + " is private or internal";
            var ps = new StringBuilder();
            var types = new StringBuilder();
            if (!m.IsStatic) ps.Append(T).Append(" __instance");
            foreach (Microsoft.CodeAnalysis.IParameterSymbol p in m.Parameters)
            {
                if (!Visible(comp, p.Type)) return "its parameter " + p.Name + " has the private or internal type " + p.Type.ToDisplayString();
                if (ps.Length > 0) ps.Append(", ");
                if (types.Length > 0) types.Append(", ");
                string pt = Full(p.Type);
                string mod = p.RefKind == Microsoft.CodeAnalysis.RefKind.Ref ? "ref " : p.RefKind == Microsoft.CodeAnalysis.RefKind.Out ? "out "
                    : p.RefKind == Microsoft.CodeAnalysis.RefKind.In ? "in " : "";
                if (p.IsParams) mod = "params " + mod;
                ps.Append(mod).Append(pt).Append(' ').Append("@" + p.Name);
                if (p.HasExplicitDefaultValue)
                {
                    string lit = p.ExplicitDefaultValue == null ? "default" : Literal(p.Type, p.ExplicitDefaultValue);
                    if (lit == null) return "a default value of parameter " + p.Name + " it cannot write";
                    ps.Append(" = ").Append(lit);
                }
                types.Append("typeof(").Append(pt).Append(')').Append(p.RefKind != Microsoft.CodeAnalysis.RefKind.None ? ".MakeByRefType()" : "");
            }
            string ret = m.ReturnsVoid ? "void" : Full(m.ReturnType);
            string key = m.GetDocumentationCommentId();
            string lookup = finder == "DeclaredMethod"
                ? "global::HarmonyLib.AccessTools.DeclaredMethod(typeof(" + T + "), \"" + member + "\", new global::System.Type[] { " + types + " })"
                : "global::HarmonyLib.AccessTools." + finder + "(typeof(" + T + "), \"" + member + "\")";
            an = Add(entries, baseName, key,
                "internal delegate " + ret + " {0}_d(" + ps + ");\n        internal static readonly {0}_d {0} = global::HarmonyLib.AccessTools.MethodDelegate<{0}_d>(" + lookup + ");");
            return null;
        }

        /// <summary>The accessor for <paramref name="key"/>: an existing one, or a new one named after <paramref name="baseName"/>
        /// (with _2, _3 when an overload took the name). <paramref name="body"/> has {0} where the name goes.</summary>
        private static string Add(List<Entry> entries, string baseName, string key, string body)
        {
            foreach (Entry e in entries) if (e.Key == key) return e.Name;
            string name = baseName;
            for (int n = 2; ; n++)
            {
                bool taken = false;
                foreach (Entry e in entries) if (e.Name == name) { taken = true; break; }
                if (!taken) break;
                name = baseName + "_" + n;
            }
            entries.Add(new Entry { Name = name, Key = key, Body = body.Replace("{0}", name) }); // not string.Format: bodies hold { } of array initializers
            return name;
        }

        private static string Qual(string ns, string an) => "global::" + ns + ".KleiAccess." + an;

        private static string Full(object t) =>
            ((Microsoft.CodeAnalysis.ITypeSymbol)t).ToDisplayString(Microsoft.CodeAnalysis.SymbolDisplayFormat.FullyQualifiedFormat);

        /// <summary>True when the copy's assembly can name type <paramref name="tObj"/>: itself, its containing types, its
        /// type arguments and its element type are all public.</summary>
        private static bool Visible(object compObj, object tObj)
        {
            var t = (Microsoft.CodeAnalysis.ITypeSymbol)tObj;
            if (t is Microsoft.CodeAnalysis.IArrayTypeSymbol at) return Visible(compObj, at.ElementType);
            if (t is Microsoft.CodeAnalysis.IPointerTypeSymbol pt) return Visible(compObj, pt.PointedAtType);
            if (t is Microsoft.CodeAnalysis.ITypeParameterSymbol) return false; // a member of a generic type's open parameter: v2
            if (!(t is Microsoft.CodeAnalysis.INamedTypeSymbol nt)) return t.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public;
            for (Microsoft.CodeAnalysis.INamedTypeSymbol c = nt; c != null; c = c.ContainingType)
                if (c.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public && !c.ContainingAssembly.Equals(((Microsoft.CodeAnalysis.CSharp.CSharpCompilation)compObj).Assembly))
                    return false;
            foreach (Microsoft.CodeAnalysis.ITypeSymbol a in nt.TypeArguments) if (!Visible(compObj, a)) return false;
            return true;
        }

        private static string San(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            return sb.ToString();
        }

        /// <summary>C# text for constant <paramref name="v"/> of type <paramref name="tObj"/>, or null.</summary>
        private static string Literal(object tObj, object v)
        {
            var t = (Microsoft.CodeAnalysis.ITypeSymbol)tObj;
            if (v == null) return "default(" + Full(t) + ")";
            if (t.TypeKind == Microsoft.CodeAnalysis.TypeKind.Enum)
                return "(" + Full(t) + ")(" + Convert.ToString(v, CultureInfo.InvariantCulture) + ")";
            switch (v)
            {
                case string s: return Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(s, true);
                case char c: return Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(c, true);
                case bool b: return b ? "true" : "false";
                case float x: return float.IsNaN(x) ? "float.NaN" : float.IsPositiveInfinity(x) ? "float.PositiveInfinity" : float.IsNegativeInfinity(x) ? "float.NegativeInfinity" : x.ToString("R", CultureInfo.InvariantCulture) + "f";
                case double x: return double.IsNaN(x) ? "double.NaN" : double.IsPositiveInfinity(x) ? "double.PositiveInfinity" : double.IsNegativeInfinity(x) ? "double.NegativeInfinity" : x.ToString("R", CultureInfo.InvariantCulture) + "d";
                case decimal x: return x.ToString(CultureInfo.InvariantCulture) + "m";
                case long x: return x.ToString(CultureInfo.InvariantCulture) + "L";
                case ulong x: return x.ToString(CultureInfo.InvariantCulture) + "UL";
                case uint x: return x.ToString(CultureInfo.InvariantCulture) + "U";
                case int x: return x.ToString(CultureInfo.InvariantCulture);
                case short x: return "(short)" + x.ToString(CultureInfo.InvariantCulture);
                case ushort x: return "(ushort)" + x.ToString(CultureInfo.InvariantCulture);
                case byte x: return "(byte)" + x.ToString(CultureInfo.InvariantCulture);
                case sbyte x: return "(sbyte)" + x.ToString(CultureInfo.InvariantCulture);
            }
            return null;
        }

        // ---- KleiAccess.cs: "// @access <name> <key>" heads each accessor, "// @end" closes the list.

        private static void ReadEntries(string text, List<Entry> entries)
        {
            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            Entry cur = null;
            var body = new StringBuilder();
            foreach (string raw in lines)
            {
                string t = raw.Trim();
                if (t.StartsWith("// @access ", StringComparison.Ordinal) || t == "// @end")
                {
                    if (cur != null) { cur.Body = body.ToString().Trim(); entries.Add(cur); cur = null; }
                    if (t == "// @end") break;
                    string[] parts = t.Substring(11).Split(new[] { ' ' }, 2);
                    if (parts.Length < 2) continue;
                    cur = new Entry { Name = parts[0], Key = parts[1] };
                    body.Length = 0;
                    continue;
                }
                if (cur != null) body.Append(t.Length == 0 ? "" : "        " + t).Append('\n');
            }
        }

        private static string BuildFile(string ns, List<Entry> entries)
        {
            var sb = new StringBuilder();
            sb.Append("// KleiAccess for ").Append(ns).Append(": Harmony accessors for the private and internal game\n");
            sb.Append("// members this code uses. Written by Fix access in the studio's Building Code screen: each \"// @access\" line\n");
            sb.Append("// heads one accessor, and a later Fix keeps every accessor and adds new ones before \"// @end\".\n");
            sb.Append("namespace ").Append(ns).Append("\n{\n    internal static class KleiAccess\n    {\n");
            foreach (Entry e in entries)
            {
                sb.Append("        // @access ").Append(e.Name).Append(' ').Append(e.Key).Append('\n');
                foreach (string line in e.Body.Replace("\r\n", "\n").Split('\n'))
                {
                    string t = line.Trim();
                    if (t.Length > 0) sb.Append("        ").Append(t).Append('\n');
                }
            }
            sb.Append("        // @end\n    }\n}\n");
            return sb.ToString();
        }
    }
}
