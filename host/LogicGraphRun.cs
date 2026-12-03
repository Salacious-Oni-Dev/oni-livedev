using System;
#pragma warning disable CS0649 // [MyCmpGet] fields are set by KMonoBehaviour
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using OniFramework.Studio;

namespace OniLiveDev
{
    /// <summary>perf run without the live channel (so the mod's code is JIT-optimized as on a player's PC): launched
    /// with <c>--livedev-logicperf &lt;plan file&gt;</c>, it loads the plan's save from the main menu, sets speed 3 and
    /// vsync off, places the copies and runs each arm (off | own | chart &lt;path&gt;) for a settle and a window, logging one
    /// LOGICPERF line per arm (LogicGraphPerf.Report) and LOGICPERF DONE, then quits without saving when the plan says quit.
    /// Plan lines: save PATH, spawn ID N, settle S, window S, arm..., quit.</summary>
    public sealed class LogicGraphPerfRun : MonoBehaviour
    {
        public const string Flag = "--livedev-logicperf";
        private static string plan;

        public static void ArmIfRequested()
        {
            string[] args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, Flag);
            if (i < 0 || i + 1 >= args.Length) return;
            plan = args[i + 1];
            var go = new GameObject("OniLiveDev.LogicGraphPerfRun");
            DontDestroyOnLoad(go);
            go.AddComponent<LogicGraphPerfRun>();
            LiveLog.Write("LOGICPERF armed, plan " + plan);
        }

        private void Start() { StartCoroutine(Run()); }

        private static void Log(string line) { LiveLog.Write(line); Debug.Log("[LiveDev] " + line); }

        private System.Collections.IEnumerator Run()
        {
            string[] lines;
            try { lines = File.ReadAllLines(plan); }
            catch (Exception ex) { Log("LOGICPERF FAIL -- plan unreadable: " + ex.Message); yield break; }
            string save = null, spawnId = null;
            int spawnN = 0;
            float settle = 5f, window = 60f;
            bool quit = false;
            var arms = new List<string>();
            foreach (string raw in lines)
            {
                string l = raw.Trim();
                if (l.Length == 0 || l[0] == '#') continue;
                string[] w = l.Split(new[] { ' ' }, 2);
                string rest = w.Length > 1 ? w[1].Trim() : "";
                switch (w[0])
                {
                    case "save": save = rest; break;
                    case "spawn": string[] sn = rest.Split(' '); spawnId = sn[0]; spawnN = int.Parse(sn[1]); break;
                    case "settle": settle = float.Parse(rest, System.Globalization.CultureInfo.InvariantCulture); break;
                    case "window": window = float.Parse(rest, System.Globalization.CultureInfo.InvariantCulture); break;
                    case "arm": arms.Add(rest); break;
                    case "quit": quit = true; break;
                }
            }
            var asm = typeof(LogicGraphPerf).Assembly;
            var dbg = (System.Diagnostics.DebuggableAttribute)Attribute.GetCustomAttribute(asm, typeof(System.Diagnostics.DebuggableAttribute));
            Log($"LOGICPERF start: {arms.Count} arms, settle {settle} s, window {window} s; DOTNET_MODIFIABLE_ASSEMBLIES={Environment.GetEnvironmentVariable("DOTNET_MODIFIABLE_ASSEMBLIES") ?? "unset"}, assembly JIT optimizer disabled={(dbg != null && dbg.IsJITOptimizerDisabled)}");

            while (Game.Instance == null && MainMenu.Instance == null) yield return null;
            if (Game.Instance == null)
            {
                for (int i = 0; i < 120; i++) yield return null;
                if (save == null || !File.Exists(save)) { Log("LOGICPERF FAIL -- no save " + save); yield break; }
                Log("LOGICPERF loading " + save);
                LoadScreen.DoLoad(save);
            }
            while (Game.Instance == null || SpeedControlScreen.Instance == null || Camera.main == null || CameraController.Instance == null)
                yield return null;
            for (int i = 0; i < 300; i++) yield return null;

            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            SpeedControlScreen.Instance.SetSpeed(2);
            SpeedControlScreen.Instance.Unpause(false);
            if (spawnId != null) Log("LOGICPERF " + LogicGraphPerf.Spawn(spawnId, spawnN));

            foreach (string arm in arms)
            {
                string[] a = arm.Split(new[] { ' ' }, 2);
                string note;
                switch (a[0])
                {
                    case "off": note = LogicGraphPerf.SetOff(true); break;
                    case "own": LogicGraphPerf.SetOff(false); note = LogicGraphPerf.Use("-"); break;
                    case "chart": LogicGraphPerf.SetOff(false); note = LogicGraphPerf.Use(a.Length > 1 ? a[1] : "-"); break;
                    default: note = "unknown arm"; break;
                }
                if (SpeedControlScreen.Instance.IsPaused) SpeedControlScreen.Instance.Unpause(false);
                yield return new WaitForSecondsRealtime(settle);
                LogicGraphPerf.Mark();
                yield return new WaitForSecondsRealtime(window);
                Log($"LOGICPERF arm={arm.Replace(' ', '_')} [{note}] {LogicGraphPerf.Report()}");
            }
            Log("LOGICPERF DONE");
            if (quit) Application.Quit();
        }
    }
}
