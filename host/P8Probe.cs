using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace OniLiveDev.Code
{
    /// <summary>
    /// Checks that a transplanted method body (shadow IL, operands
    /// mapped back to the game type, locals re-declared) runs in the game with private access to that type. The shadow is a
    /// class that declares the game type's own fields, so its edited body compiles with no access rewrite; the transpiler on
    /// the ORIGINAL method returns the shadow method's instructions with every shadow field, method and type mapped back to
    /// the game type by name (+ parameter types). Live verb: call OniLiveDev.Code.P8Probe.L12
    /// </summary>
    public static class P8Probe
    {
        private const string Owner = "OniLiveDev/p8-probe";
        private static MethodBase shadowBody;
        private static Type shadowType, gameType;
        private static int generation;
        private static readonly List<string> mapped = new List<string>();

        private const string ShadowSource =
            "namespace KStudioShadow\n" +
            "{\n" +
            "    public class ElementConverter_g{0} : KMonoBehaviour\n" +
            "    {\n" +
            "        private Klei.AI.AttributeInstance machinerySpeedAttribute;\n" +
            "        private float workSpeedMultiplier = 1f;\n" +
            "        private float GetSpeedMultiplier()\n" +
            "        {\n" +
            "            float total = machinerySpeedAttribute.GetTotalValue();\n" +
            "            float edited = total * workSpeedMultiplier * {1}f;\n" +
            "            return edited;\n" +
            "        }\n" +
            "    }\n" +
            "}\n";

        /// <summary>Checks one placed ElementConverter: original value, value with the transplant (factor 2: expected
        /// 2 x original), value after Unpatch (expected the original).</summary>
        public static string L12()
        {
            try
            {
                gameType = typeof(ElementConverter);
                MethodInfo original = AccessTools.Method(gameType, "GetSpeedMultiplier");
                ElementConverter ec = UnityEngine.Object.FindObjectsOfType<ElementConverter>()
                    .FirstOrDefault(c => Traverse.Create(c).Field("machinerySpeedAttribute").GetValue() != null);
                if (ec == null) return Say("L12 REFUSED: no spawned ElementConverter (place a building with one first)");
                float before = (float)original.Invoke(ec, null);

                CodeLib.Install();   // Roslyn resolves from lib/ (CodeBuild.Start does the same, CodeBuild)
                string why = Shadow(2f);
                if (why != null) return Say("L12 FAIL: " + why);
                var harmony = new Harmony(Owner);
                MethodInfo transpiler = AccessTools.Method(typeof(P8Probe), nameof(Transplant));
                harmony.Patch(original, transpiler: new HarmonyMethod(transpiler));
                float patched = (float)original.Invoke(ec, null);
                harmony.Unpatch(original, transpiler);
                float after = (float)original.Invoke(ec, null);

                bool pass = Mathf.Approximately(patched, before * 2f) && Mathf.Approximately(after, before) && before != 0f;
                return Say("L12 " + (pass ? "PASS" : "FAIL") + ": " + ec.name + " GetSpeedMultiplier original " + before +
                    ", transplanted (x2) " + patched + ", after unpatch " + after + "; runtime " + CodeLib.RuntimeText +
                    "; operands mapped: " + string.Join(", ", mapped));
            }
            catch (Exception e)
            {
                return Say("L12 FAIL: " + e.GetType().Name + ": " + (e.InnerException ?? e).Message);
            }
        }

        // ---- "only my building": a prefix on the original runs the transplanted body, emitted into a
        // DynamicMethod owned by the game type, only for instances of the gated prefab; every other instance runs the original.
        private static Tag gate;
        private static Func<ElementConverter, float> gated;

        /// <summary>Checks prefab gating with ScAlgae (gated) and AlgaeDistillery (not gated) placed: expected ScAlgae x2, AlgaeDistillery
        /// unchanged, both original after Unpatch.</summary>
        public static string L14()
        {
            try
            {
                gameType = typeof(ElementConverter);
                MethodInfo original = AccessTools.Method(gameType, "GetSpeedMultiplier");
                ElementConverter[] all = UnityEngine.Object.FindObjectsOfType<ElementConverter>()
                    .Where(c => Traverse.Create(c).Field("machinerySpeedAttribute").GetValue() != null).ToArray();
                ElementConverter mine = all.FirstOrDefault(c => c.PrefabID() == (Tag)"ScAlgae");
                ElementConverter other = all.FirstOrDefault(c => c.PrefabID() == (Tag)"AlgaeDistillery");
                if (mine == null || other == null)
                    return Say("L14 REFUSED: needs a spawned ScAlgae and a spawned AlgaeDistillery (have " +
                        string.Join(", ", all.Select(c => c.PrefabID().Name)) + ")");
                float mine0 = (float)original.Invoke(mine, null), other0 = (float)original.Invoke(other, null);

                CodeLib.Install();
                string why = Shadow(2f);
                if (why != null) return Say("L14 FAIL: " + why);
                gated = (Func<ElementConverter, float>)Owned(shadowBody, gameType).CreateDelegate(typeof(Func<ElementConverter, float>));
                gate = "ScAlgae";
                var harmony = new Harmony(Owner);
                MethodInfo prefix = AccessTools.Method(typeof(P8Probe), nameof(GatePrefix));
                harmony.Patch(original, prefix: new HarmonyMethod(prefix));
                float mine1 = (float)original.Invoke(mine, null), other1 = (float)original.Invoke(other, null);
                harmony.Unpatch(original, prefix);
                float mine2 = (float)original.Invoke(mine, null), other2 = (float)original.Invoke(other, null);

                bool pass = mine0 != 0f && Mathf.Approximately(mine1, mine0 * 2f) && Mathf.Approximately(other1, other0) &&
                    Mathf.Approximately(mine2, mine0) && Mathf.Approximately(other2, other0);
                return Say("L14 " + (pass ? "PASS" : "FAIL") + ": ScAlgae " + mine0 + " -> " + mine1 + " -> " + mine2 +
                    ", AlgaeDistillery " + other0 + " -> " + other1 + " -> " + other2 + " (original, gated prefix, after unpatch); runtime " +
                    CodeLib.RuntimeText + "; operands mapped: " + string.Join(", ", mapped));
            }
            catch (Exception e)
            {
                return Say("L14 FAIL: " + e.GetType().Name + ": " + (e.InnerException ?? e).Message);
            }
        }

        private static bool GatePrefix(ElementConverter __instance, ref float __result)
        {
            if (gated == null || __instance.PrefabID() != gate) return true;
            __result = gated(__instance);
            return false;
        }

        /// <summary>The shadow method's body as a static DynamicMethod (arg 0 = the game instance) owned by the game type, so
        /// it runs with that type's access; skipVisibility covers runtimes that check it anyway.</summary>
        private static DynamicMethod Owned(MethodBase shadow, Type owner)
        {
            mapped.Clear();
            var dm = new DynamicMethod("P8_" + shadow.Name + "_g" + generation, ((MethodInfo)shadow).ReturnType,
                new[] { owner }.Concat(shadow.GetParameters().Select(p => p.ParameterType)).ToArray(), owner, true);
            ILGenerator il = dm.GetILGenerator();
            List<CodeInstruction> body = PatchProcessor.GetOriginalInstructions(shadow, il);
            foreach (CodeInstruction ci in body)
            {
                if (ci.blocks.Count > 0) throw new NotSupportedException("exception blocks are not emitted by the probe");
                foreach (Label l in ci.labels) il.MarkLabel(l);
                object o = Map(ci.operand);
                switch (o)
                {
                    case null: il.Emit(ci.opcode); break;
                    case MethodInfo m: il.Emit(ci.opcode, m); break;
                    case ConstructorInfo c: il.Emit(ci.opcode, c); break;
                    case FieldInfo f: il.Emit(ci.opcode, f); break;
                    case Type t: il.Emit(ci.opcode, t); break;
                    case Label l: il.Emit(ci.opcode, l); break;
                    case Label[] ls: il.Emit(ci.opcode, ls); break;
                    case LocalBuilder lb: il.Emit(ci.opcode, lb); break;
                    case string s: il.Emit(ci.opcode, s); break;
                    case float f4: il.Emit(ci.opcode, f4); break;
                    case double f8: il.Emit(ci.opcode, f8); break;
                    case long i8: il.Emit(ci.opcode, i8); break;
                    case int i4: il.Emit(ci.opcode, i4); break;
                    case sbyte i1: il.Emit(ci.opcode, i1); break;
                    case byte u1: il.Emit(ci.opcode, u1); break;
                    case short i2: il.Emit(ci.opcode, i2); break;
                    default: throw new NotSupportedException("operand " + o.GetType().Name + " on " + ci.opcode);
                }
            }
            return dm;
        }

        // ---- unpatch + repatch for 20 generations; each generation's factor is its number, so a stale call path
        // shows as a value from an earlier generation.
        /// <summary>Checks one placed ElementConverter: per generation N (1..20) the value must be original x N; after the last
        /// Unpatch, the original. Reports managed memory and the loaded assembly count before and after.</summary>
        public static string L15()
        {
            try
            {
                gameType = typeof(ElementConverter);
                MethodInfo original = AccessTools.Method(gameType, "GetSpeedMultiplier");
                ElementConverter ec = UnityEngine.Object.FindObjectsOfType<ElementConverter>()
                    .FirstOrDefault(c => Traverse.Create(c).Field("machinerySpeedAttribute").GetValue() != null);
                if (ec == null) return Say("L15 REFUSED: no spawned ElementConverter");
                float before = (float)original.Invoke(ec, null);
                CodeLib.Install();
                var harmony = new Harmony(Owner);
                MethodInfo transpiler = AccessTools.Method(typeof(P8Probe), nameof(Transplant));
                int asm0 = AppDomain.CurrentDomain.GetAssemblies().Length;
                long mem0 = GC.GetTotalMemory(true);
                var bad = new List<string>();
                var ms = new List<long>();
                for (int n = 1; n <= 20; n++)
                {
                    string why = Shadow(n);
                    if (why != null) return Say("L15 FAIL at generation " + n + ": " + why);
                    if (n > 1) harmony.Unpatch(original, transpiler);
                    harmony.Patch(original, transpiler: new HarmonyMethod(transpiler));
                    float v = (float)original.Invoke(ec, null);
                    if (!Mathf.Approximately(v, before * n)) bad.Add("g" + n + "=" + v);
                    ms.Add((GC.GetTotalMemory(false) - mem0) / 1024);
                }
                harmony.Unpatch(original, transpiler);
                float after = (float)original.Invoke(ec, null);
                long mem1 = GC.GetTotalMemory(true);
                int asm1 = AppDomain.CurrentDomain.GetAssemblies().Length;
                int patches = Harmony.GetPatchInfo(original)?.Transpilers.Count ?? 0;
                bool pass = before != 0f && bad.Count == 0 && Mathf.Approximately(after, before) && patches == 0;
                return Say("L15 " + (pass ? "PASS" : "FAIL") + ": 20 generations, original " + before + ", wrong " +
                    (bad.Count == 0 ? "none" : string.Join(" ", bad)) + ", after unpatch " + after + ", transpilers left " + patches +
                    "; assemblies " + asm0 + " -> " + asm1 + ", managed KB +" + (mem1 - mem0) / 1024 + " after GC (per gen KB " +
                    string.Join(" ", ms) + "); runtime " + CodeLib.RuntimeText);
            }
            catch (Exception e)
            {
                return Say("L15 FAIL: " + e.GetType().Name + ": " + (e.InnerException ?? e).Message);
            }
        }

        /// <summary>Compiles shadow generation N+1 with the given factor in a fresh in-memory assembly.</summary>
        private static string Shadow(float factor)
        {
            generation++;
            string name = "KStudioShadow.P8Probe_g" + generation;
            string text = ShadowSource.Replace("{0}", generation.ToString())
                .Replace("{1}", factor.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var diags = new List<CodeBuild.Diag>();
            if (!CodeLibBuild.Compile(name, new[] { name + ".cs" }, new[] { text }, diags, out byte[] dll, out byte[] pdb))
                return "shadow compile: " + string.Join("; ", diags.Where(d => d.Error).Select(d => d.Id + " " + d.Message));
            Assembly asm = Assembly.Load(dll, pdb);
            shadowType = asm.GetType("KStudioShadow.ElementConverter_g" + generation);
            shadowBody = AccessTools.Method(shadowType, "GetSpeedMultiplier");
            return shadowBody == null ? "shadow method not found" : null;
        }

        /// <summary>Transpiler on the game method: the shadow method's instructions, locals declared in this patch's
        /// generator, shadow members mapped back to the game type.</summary>
        private static IEnumerable<CodeInstruction> Transplant(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            mapped.Clear();
            List<CodeInstruction> body = PatchProcessor.GetOriginalInstructions(shadowBody, generator);
            foreach (CodeInstruction ci in body) ci.operand = Map(ci.operand);
            return body;
        }

        private static object Map(object operand)
        {
            switch (operand)
            {
                case FieldInfo f when f.DeclaringType == shadowType:
                    {
                        FieldInfo g = AccessTools.DeclaredField(gameType, f.Name) ?? throw new MissingFieldException(gameType.Name, f.Name);
                        mapped.Add("field " + f.Name);
                        return g;
                    }
                case MethodInfo m when m.DeclaringType == shadowType:
                    {
                        Type[] ps = m.GetParameters().Select(p => p.ParameterType == shadowType ? gameType : p.ParameterType).ToArray();
                        MethodInfo g = AccessTools.DeclaredMethod(gameType, m.Name, ps) ?? throw new MissingMethodException(gameType.Name, m.Name);
                        mapped.Add("method " + m.Name);
                        return g;
                    }
                case Type t when t == shadowType:
                    mapped.Add("type");
                    return gameType;
                default:
                    return operand;
            }
        }

        private static string Say(string line)
        {
            LiveLog.Write("P8PROBE " + line);
            return line;
        }
    }
}
