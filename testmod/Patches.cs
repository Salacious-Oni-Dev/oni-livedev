using HarmonyLib;
using UnityEngine;

namespace LiveDevTest
{
    /// <summary>
    /// The one Harmony postfix the demo edits while ONI runs. Game.Update is private and runs on
    /// the main thread every frame, paused or not. The postfix logs at most once a second of real
    /// time, so a running game shows a steady "[LiveDevTest] tick..." line whose marker changes
    /// when a reload lands.
    ///
    /// <see cref="Calls"/> and <see cref="lastLog"/> are statics in a NON-pinned type. A reload
    /// gives them a new type, and the host migrates them by name and type. A "calls=" count that
    /// keeps climbing across reloads (instead of restarting at 1) is the visible proof that the
    /// static migration ran.
    /// </summary>
    [HarmonyPatch(typeof(Game), "Update")]
    public static class Game_Update_Patch
    {
        public static long Calls;
        private static float lastLog = -1f;

        public static void Postfix()
        {
            Calls++;
            Helper.EnsureB();
            float now = Time.realtimeSinceStartup;
            if (now - lastLog < 1f)
                return;
            lastLog = now;
            Debug.Log($"[LiveDevTest] tick marker={Helper.Marker()} compute={Helper.Compute(41)} calls={Calls} " +
                      $"asm={typeof(Game_Update_Patch).Assembly.GetName().Name} probe={Helper.ProbeAssembly()} access={Helper.AccessCheck()}");
        }
    }

#if LIVEDEV_VARIANT_NEWPATCH
    /// <summary>Self-test fixture: a second patch appears (an "add a patch" reload).</summary>
    [HarmonyPatch(typeof(Game), "LateUpdate")]
    public static class Game_LateUpdate_Patch
    {
        public static void Postfix() { }
    }
#endif
}
