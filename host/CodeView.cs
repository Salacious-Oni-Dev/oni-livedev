using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;

namespace OniLiveDev.Code
{
    /// <summary>
    /// What the read-only Code screen shows for a building. Its config class comes from
    /// BuildingConfigManager.configTable (exact, no name guessing); its components from an IL scan of that config's own
    /// methods for AddOrGet / AddComponent / AddOrGetDef (the same walk as CodeLibChecks). Each component carries how many
    /// building configs add it: own vs shared is only a label (AlgaeDistillery's components are shared by 2 configs, so
    /// the distillery has no own component). Nothing here names a source reader type (the CodeLib rule): <see cref="CodeSource"/> keeps the
    /// source reader as object and calls it through the source-reader helper.
    /// </summary>
    public static class CodeScan
    {
        public sealed class Part
        {
            public Type Type;
            public string Role;     // "config", "component", "def"
            public string Via;      // the config method that adds it
            public int UsedBy;      // building configs that add it (configs only for the config itself: 1)
        }

        private static readonly string[] Adders = { "AddOrGet", "AddComponent", "AddOrGetDef" };
        private static Dictionary<short, OpCode> ops;
        private static Dictionary<Type, HashSet<Type>> by;   // component -> configs that add it (one scan per session)

        /// <summary>The config object the game built <paramref name="prefabId"/> from, or null.</summary>
        public static IBuildingConfig ConfigOf(string prefabId)
        {
            var table = Traverse.Create(BuildingConfigManager.Instance).Field("configTable").GetValue<Dictionary<IBuildingConfig, BuildingDef>>();
            if (table == null) return null;
            foreach (KeyValuePair<IBuildingConfig, BuildingDef> kv in table)
                if (kv.Value != null && kv.Value.PrefabID == prefabId) return kv.Key;
            return null;
        }

        /// <summary>The config of <paramref name="prefabId"/> first, then every component its own methods add, in IL order.</summary>
        public static List<Part> PartsOf(string prefabId, out string why)
        {
            why = null;
            var list = new List<Part>();
            IBuildingConfig cfg = ConfigOf(prefabId);
            if (cfg == null) { why = prefabId + " has no config in BuildingConfigManager (not a registered building)"; return list; }
            Type ct = cfg.GetType();
            list.Add(new Part { Type = ct, Role = "config", Via = "", UsedBy = 1 });
            Counts();
            var seen = new HashSet<Type>();
            foreach (MethodBase m in MethodsOf(ct))
                Walk(ct, m, mi =>
                {
                    Type comp = mi.GetGenericArguments()[0];
                    if (!seen.Add(comp)) return;
                    list.Add(new Part
                    {
                        Type = comp, Role = mi.Name == "AddOrGetDef" ? "def" : "component", Via = m.Name,
                        UsedBy = by.TryGetValue(comp, out HashSet<Type> s) ? s.Count : 1,
                    });
                });
            return list;
        }

        /// <summary>Every IBuildingConfig that adds <paramref name="comp"/> (from this game launch's one scan).</summary>
        public static int UsedBy(Type comp)
        {
            Counts();
            return by.TryGetValue(comp, out HashSet<Type> s) ? s.Count : 0;
        }

        private static IEnumerable<MethodBase> MethodsOf(Type cfg)
        {
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            return cfg.GetMethods(all).Cast<MethodBase>().Concat(cfg.GetConstructors(all));
        }

        private static void Counts()
        {
            if (by != null) return;
            var w = Stopwatch.StartNew();
            by = new Dictionary<Type, HashSet<Type>>();
            Type[] types;
            try { types = typeof(IBuildingConfig).Assembly.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
            int configs = 0;
            foreach (Type cfg in types.Where(t => !t.IsAbstract && typeof(IBuildingConfig).IsAssignableFrom(t)))
            {
                configs++;
                foreach (MethodBase m in MethodsOf(cfg))
                    Walk(cfg, m, mi =>
                    {
                        Type comp = mi.GetGenericArguments()[0];
                        if (!by.TryGetValue(comp, out HashSet<Type> set)) by[comp] = set = new HashSet<Type>();
                        set.Add(cfg);
                    });
            }
            LiveLog.Write($"studio code: scanned {configs} building configs, {by.Count} component types in {w.ElapsedMilliseconds} ms");
        }

        /// <summary>Calls <paramref name="added"/> for each generic AddOrGet / AddComponent / AddOrGetDef call in the body
        /// of <paramref name="m"/>. Lambdas in compiler-generated classes are not followed.</summary>
        public static void Walk(Type owner, MethodBase m, Action<MethodInfo> added)
        {
            if (ops == null)
            {
                ops = new Dictionary<short, OpCode>();
                foreach (FieldInfo f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                    if (f.GetValue(null) is OpCode op) ops[op.Value] = op;
            }
            byte[] il;
            try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch (Exception) { return; }
            if (il == null) return;
            for (int i = 0; i < il.Length;)
            {
                short v = il[i] == 0xFE && i + 1 < il.Length ? (short)(0xFE00 | il[i + 1]) : il[i];
                i += il[i] == 0xFE ? 2 : 1;
                if (!ops.TryGetValue(v, out OpCode op)) break;
                if (op.OperandType == OperandType.InlineMethod && i + 4 <= il.Length)
                {
                    int token = BitConverter.ToInt32(il, i);
                    try
                    {
                        MethodBase callee = m.Module.ResolveMethod(token, owner.IsGenericType ? owner.GetGenericArguments() : null, m.IsGenericMethod ? m.GetGenericArguments() : null);
                        if (callee is MethodInfo mi && mi.IsGenericMethod && Array.IndexOf(Adders, mi.Name) >= 0) added(mi);
                    }
                    catch (Exception) { }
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

    /// <summary>Reconstructs source text on demand and caches it per type for this game launch.
    /// The game's own code is reconstructed on the player's PC and only shown; nothing is written.</summary>
    public static class CodeSource
    {
        private static readonly Dictionary<Type, string> cache = new Dictionary<Type, string>();
        private static readonly Dictionary<string, object> decompilers = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The outermost type that declares <paramref name="t"/> (a nested type reconstructs with its parent).</summary>
        public static Type Top(Type t)
        {
            while (t.DeclaringType != null) t = t.DeclaringType;
            return t.IsGenericType && !t.IsGenericTypeDefinition ? t.GetGenericTypeDefinition() : t;
        }

        /// <summary>C# text of <paramref name="t"/>'s outermost type, or null with <paramref name="why"/>.</summary>
        public static string Of(Type t, out string why, out long ms)
        {
            why = null; ms = 0;
            Type top = Top(t);
            if (cache.TryGetValue(top, out string text)) return text;
            CodeLib.Install();
            string path = CodeLib.GamePath(top.Assembly);
            if (!File.Exists(path)) { why = "no file for " + top.Assembly.GetName().Name + " at " + path; return null; }
            var w = Stopwatch.StartNew();
            try
            {
                if (!decompilers.TryGetValue(path, out object dec)) decompilers[path] = dec = CodeLibDecompile.Make(path);
                text = CodeLibDecompile.Type(dec, top.FullName);
            }
            catch (Exception e)
            {
                why = "read source " + top.FullName + ": " + (e.InnerException ?? e).Message;
                LiveLog.Write("studio code: " + why + "\n" + e);
                return null;
            }
            ms = w.ElapsedMilliseconds;
            cache[top] = text;
            LiveLog.Write($"studio code: reconstructed {top.FullName} from {Path.GetFileName(path)} in {ms} ms, {text.Length} chars");
            return text;
        }
    }

    /// <summary>A hand lexer that colours C# for a TextMeshPro rich-text line (no Roslyn needed).
    /// Keywords, strings (regular, verbatim, interpolated as plain strings), chars, comments (block comments carry
    /// across lines), numbers and PascalCase identifiers (type-like). Every run of source text is wrapped in
    /// &lt;noparse&gt; so code such as List&lt;Color&gt; is never read as a tag.</summary>
    public static class CodeLexer
    {
        private static readonly HashSet<string> Keywords = new HashSet<string>(StringComparer.Ordinal)
        {
            "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue",
            "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally",
            "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
            "long", "namespace", "new", "null", "object", "operator", "out", "override", "params", "private", "protected",
            "public", "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string",
            "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort",
            "using", "virtual", "void", "volatile", "while", "var", "get", "set", "value", "yield", "partial", "where", "await",
            "async", "nameof", "when",
        };

        public struct Palette { public string Keyword, Str, Comment, Number, Type; }

        public static Palette Light => new Palette { Keyword = "#0000FF", Str = "#A31515", Comment = "#008000", Number = "#098658", Type = "#2B91AF" };
        public static Palette Dark => new Palette { Keyword = "#569CD6", Str = "#D69D85", Comment = "#57A64A", Number = "#B5CEA8", Type = "#4EC9B0" };

        /// <summary>One source line as rich text. <paramref name="inBlock"/> carries a /* comment across lines.</summary>
        public static string Line(string line, Palette p, ref bool inBlock)
        {
            var sb = new StringBuilder(line.Length * 2 + 32);
            int i = 0, n = line.Length;
            while (i < n)
            {
                if (inBlock)
                {
                    int end = line.IndexOf("*/", i, StringComparison.Ordinal);
                    int stop = end < 0 ? n : end + 2;
                    Run(sb, line.Substring(i, stop - i), p.Comment);
                    i = stop;
                    if (end >= 0) inBlock = false;
                    continue;
                }
                char c = line[i];
                if (c == '/' && i + 1 < n && line[i + 1] == '/') { Run(sb, line.Substring(i), p.Comment); break; }
                if (c == '/' && i + 1 < n && line[i + 1] == '*') { inBlock = true; continue; }
                if (c == '"' || (c == '@' && i + 1 < n && line[i + 1] == '"') || (c == '$' && i + 1 < n && line[i + 1] == '"'))
                {
                    bool verbatim = c == '@';
                    int j = c == '"' ? i + 1 : i + 2;
                    while (j < n)
                    {
                        if (!verbatim && line[j] == '\\') { j += 2; continue; }
                        if (line[j] == '"')
                        {
                            if (verbatim && j + 1 < n && line[j + 1] == '"') { j += 2; continue; }
                            j++;
                            break;
                        }
                        j++;
                    }
                    j = Math.Min(j, n);
                    Run(sb, line.Substring(i, j - i), p.Str);
                    i = j;
                    continue;
                }
                if (c == '\'')
                {
                    int j = i + 1;
                    while (j < n && line[j] != '\'') j += line[j] == '\\' ? 2 : 1;
                    j = Math.Min(n, j + 1);
                    Run(sb, line.Substring(i, j - i), p.Str);
                    i = j;
                    continue;
                }
                if (char.IsDigit(c))
                {
                    int j = i + 1;
                    while (j < n && (char.IsLetterOrDigit(line[j]) || line[j] == '.' || line[j] == '_')) j++;
                    Run(sb, line.Substring(i, j - i), p.Number);
                    i = j;
                    continue;
                }
                if (char.IsLetter(c) || c == '_' || c == '@')
                {
                    int j = i + 1;
                    while (j < n && (char.IsLetterOrDigit(line[j]) || line[j] == '_')) j++;
                    string word = line.Substring(i, j - i);
                    string colour = Keywords.Contains(word) ? p.Keyword : char.IsUpper(word[0]) ? p.Type : null;
                    Run(sb, word, colour);
                    i = j;
                    continue;
                }
                int k = i + 1;
                while (k < n && !Starts(line, k)) k++;
                Run(sb, line.Substring(i, k - i), null);
                i = k;
            }
            return sb.ToString();
        }

        private static bool Starts(string s, int i)
        {
            char c = s[i];
            return char.IsLetterOrDigit(c) || c == '_' || c == '@' || c == '"' || c == '\'' || c == '$'
                   || (c == '/' && i + 1 < s.Length && (s[i + 1] == '/' || s[i + 1] == '*'));
        }

        private static void Run(StringBuilder sb, string text, string colour)
        {
            if (text.Length == 0) return;
            if (colour != null) sb.Append("<color=").Append(colour).Append('>');
            sb.Append("<noparse>").Append(text.Replace("</noparse>", "</no​parse>")).Append("</noparse>");
            if (colour != null) sb.Append("</color>");
        }
    }

    /// <summary>"Open in dnSpy" on the type's metadata token (dnSpy --select, resolved in the first file
    /// argument, so exactly one file is passed). The configured program is started directly. Where this process writes
    /// paths with '/', the dll path is first given to the wslpath converter when one answers (a Windows program reads
    /// C:\ paths); when none answers the path goes as it is. A start that fails reports its error.</summary>
    public static class DnSpy
    {
        /// <summary>Null when the button can work, else what stops it (shown as the button's tooltip).</summary>
        public static string Blocked(string exe) => exe == null ? "Set the dnSpy location in Others > Options > Code" : null;

        /// <summary>Starts dnSpy on <paramref name="t"/>. Null on success (the line says what was run), else why.</summary>
        public static string Open(string exe, Type t, out string line)
        {
            line = null;
            string blocked = Blocked(exe);
            if (blocked != null) return blocked;
            string asm = CodeLib.GamePath(t.Assembly);
            if (Path.DirectorySeparatorChar == '/')
            {
                string win = WslPath(asm, out string _);
                if (win != null) asm = win;
            }
            string args = "\"" + asm + "\" --select 0x" + t.MetadataToken.ToString("X8");
            try
            {
                var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = false };
                using (Process.Start(psi)) { }
            }
            catch (Exception e) { return "start " + exe + ": " + e.Message; }
            line = exe + " " + args;
            LiveLog.Write("studio code: dnSpy " + line);
            return null;
        }

        /// <summary>wslpath -w (Linux path to Windows), or with <paramref name="toLinux"/> wslpath -u; null with <paramref name="err"/>.</summary>
        internal static string WslPath(string path, out string err, bool toLinux = false)
        {
            err = null;
            try
            {
                var psi = new ProcessStartInfo("wslpath", (toLinux ? "-u" : "-w") + " \"" + path + "\"") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd().Trim();
                    err = p.StandardError.ReadToEnd().Trim();
                    if (!p.WaitForExit(3000)) { err = "timed out"; return null; }
                    return p.ExitCode == 0 && o.Length > 0 ? o : null;
                }
            }
            catch (Exception e) { err = e.Message; return null; }
        }
    }
}
