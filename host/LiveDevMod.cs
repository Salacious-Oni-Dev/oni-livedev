using System;
using System.IO;
using System.Linq;
using HarmonyLib;
using KMod;
using UnityEngine;
using OniFramework.Studio;

namespace OniLiveDev
{
    /// <summary>
    /// The host's KMod entry point. It has no Harmony patches of its own, so it overrides OnLoad
    /// to skip PatchAll. Everything starts in OnAllModsLoaded, when every other mod's
    /// loaded_mod_data exists for the reloader to find.
    /// </summary>
    public sealed class LiveDevMod : UserMod2
    {
        private static void RequireFramework()
        {
            var fw = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "OniFramework");
            fw?.GetType("OniFramework.FrameworkVersion")?.GetMethod("Require", new[] { typeof(int), typeof(int), typeof(string) })?.Invoke(null, new object[] { 0, 3, "OniLiveDev" });
        }

        public const string Version = "0.7.116"; // Host version.

        public override void OnLoad(Harmony harmony)
        {
        }

        public override void OnAllModsLoaded(Harmony harmony, System.Collections.Generic.IReadOnlyList<Mod> mods)
        {
            LiveLog.Init(path);
            string staging = Path.Combine(path, "staging");
            Directory.CreateDirectory(staging);
            Reloader.Init(staging);
            KanimReloader.Init(staging);
            KanimInspector.Register();
            KanimInspectorRun.ArmIfRequested();
            KanimEditRun.ArmIfRequested();
            KanimPaintRun.ArmIfRequested();
            KanimStudioRun.ArmIfRequested();
            KanimRegistrationRun.ArmIfRequested();
            Kanim2SaveRun.ArmIfRequested();
            LogicGraphPerfRun.ArmIfRequested();
            KanimStudioMenu.Install();
            // Live building registration (KanimClones.RegisterLive): first art load and
            // live build-menu entries, the same path at boot and in a running game.
            KanimFirstLoad.Install();
            BuildMenuLive.Install();
            // the framework library: the studio runtime and the studio building loader live in
            // OniFramework.Library, which installs KanimClones itself; the studio hands it its log and undo step.
            RequireFramework();
            OniFramework.LibraryVersion.Require(1, 4, "OniLiveDev"); // public SDK library 1.4 (Beta 1) carries Clone.Loop, Kanim2Edit.ApplyText/PageOf, Kanim2Save, OniFramework.Studio, LogicGraph CallCSharp and LogicGraphFiles.MoreFiles
            StudioHooks.Log = LiveLog.Write;
            StudioHooks.BeforeWrite = KanimBackup.Before;
            ErrorCapture.Install();
            // every studio project's last good building code build loads now, as an exported mod's dll would, and the
            // game registers its building with its own at Assets.CreatePrefabs (Code.CodeLoad).
            Code.CodeLoad.Boot();
            // the game-code edits of every studio project, applied again from their last good shadow (Code.CodeGame).
            Code.CodeGame.Boot();

            var go = new GameObject("OniLiveDev.Pump");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<LiveDevPump>();

            int port = LiveDevServer.DefaultPort;
            string env = Environment.GetEnvironmentVariable("ONI_LIVEDEV_PORT");
            if (!string.IsNullOrEmpty(env) && int.TryParse(env, out int p) && p > 0 && p < 65536)
                port = p;
            string tokenPath = Path.Combine(path, "token");
            System.Net.IPAddress bound = LiveDevServer.Start(port, tokenPath);
            if (bound != null)
                LiveLog.Write($"LIVEDEV-HOST up v{Version} listen={bound}:{port} ({LiveDevServer.BindReason}) token-file={tokenPath} staging={staging} log={LiveLog.FilePath}");
        }
    }

    /// <summary>
    /// Drains the server's queue on the Unity main thread, once per frame. Update runs while the
    /// game is paused too, so a reload lands without unpausing.
    /// </summary>
    internal sealed class LiveDevPump : MonoBehaviour
    {
        private void Update()
        {
            LiveDevServer.Drain();
            KanimStudioMenu.Pause.Install();
            KanimStudioMenu.QuitGuard.Install();
            KanimStudioMenu.Sandbox.Install();
        }
    }
}
