using System;
using System.Collections;
using HarmonyLib;
using UnityEngine;

namespace OniLiveDev
{
    /// <summary>
    /// The live check for the kanim inspector, opt-in with <c>--livedev-kanim-l2</c> on the game's
    /// command line. With a save loaded it picks a completed building whose anim has at least 12
    /// frames playing in a loop, frames the camera on it, selects it, opens the panel with DevTools shown, and then
    /// checks four things through <see cref="KanimScrub"/>, the same calls the panel's buttons make:
    ///
    ///     Pause holds: after 60 of the controller's own updates at 1/60 s, it still shows the
    ///       frame it was held at;
    ///     +10 frames: the controller then shows the held frame + 10 (wrapping in the anim);
    ///     the readout has one row per element of that frame, and at least one;
    ///     Release puts the previous play mode back.
    ///
    /// A screenshot is taken while the anim is held. The last line is
    /// "RIG-VERDICT rig=KANIML2 outcome=PASS|FAIL pass=n fail=n simsec=0".
    /// </summary>
    internal sealed class KanimInspectorRun : MonoBehaviour
    {
        public const string Flag = "--livedev-kanim-l2";
        private const int MinFrames = 12;

        private int pass, fail;

        public static void ArmIfRequested()
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), Flag) < 0)
                return;
            var go = new GameObject("OniLiveDev.KanimInspectorRun");
            DontDestroyOnLoad(go);
            go.AddComponent<KanimInspectorRun>();
            LiveLog.Write("KANIML2 armed");
        }

        private void Start()
        {
            StartCoroutine(Run());
        }

        private IEnumerator Run()
        {
            while (Game.Instance == null || SelectTool.Instance == null || CameraController.Instance == null)
                yield return null;
            for (int i = 0; i < 300; i++)
                yield return null;

            KBatchedAnimController target = Pick();
            if (target == null)
            {
                Check(false, $"a completed building with an anim of at least {MinFrames} frames");
                Verdict();
                yield break;
            }
            KAnim.Anim anim = target.CurrentAnim;
            int n = anim.numFrames;
            LiveLog.Write($"KANIML2 target {target.name} anim \"{anim.name}\" {n} frames, mode {target.PlayMode}");
            CameraController.Instance.SnapTo(target.transform.GetPosition(), 6f);
            KSelectable selectable = target.GetComponent<KSelectable>();
            if (selectable != null)
                SelectTool.Instance.Select(selectable, skipSound: true);

            bool registered = KanimInspector.Register();
            Check(registered, "the panel is registered under " + KanimInspector.MenuPath);
            DevToolManager manager = DevToolManager.Instance;
            if (manager != null)
            {
                manager.UserAcceptedWarning = true;
                Traverse.Create(manager).Field("showImGui").SetValue(true);
                KanimInspector.Open();
            }

            KAnim.PlayMode before = target.PlayMode;
            KanimScrub.Hold(target);
            int held = KanimScrub.Frame;
            // The save loads paused, and a paused game updates no world anim (KBatchedAnimUpdater
            // LateUpdate), so this check calls the controller update directly. Running the
            // game instead lets the building's state machine play another anim, which ends the hold.
            for (int i = 0; i < 60; i++)
            {
                target.UpdateAnim(1f / 60f);
                yield return null;
            }
            int shown = target.GetCurrentFrameIndex() - anim.firstFrameIdx;
            Check(shown == held && target.CurrentAnim == anim, $"K1 paused: frame {shown} after 60 updates of 1/60 s, held at {held}");

            KanimScrub.Step(10);
            for (int i = 0; i < 3; i++)
                yield return null;
            int want = (held + 10) % n;
            shown = target.GetCurrentFrameIndex() - anim.firstFrameIdx;
            Check(shown == want && KanimScrub.Frame == want, $"K2 +10: frame {shown}, want {want} (scrub says {KanimScrub.Frame})");

            var rows = KanimScrub.Readout(target);
            KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(target.batchGroupID);
            int elements = data != null && data.TryGetFrame(target.GetCurrentFrameIndex(), out KAnim.Anim.Frame f) ? f.numElements : -1;
            Check(elements > 0 && rows.Count == elements, $"K3 readout: {rows.Count} row(s) for {elements} element(s)");
            for (int i = 0; i < rows.Count && i < 3; i++)
                LiveLog.Write("KANIML2 row " + rows[i]);

            string shot = System.IO.Path.Combine(Util.RootFolder(), "kaniml2-held.png");
            LiveLog.Write("KANIML2 " + LiveLog.Screenshot(shot));
            for (int i = 0; i < 30; i++)
                yield return null;

            KanimScrub.Release();
            yield return null;
            Check(target.PlayMode == before && KanimScrub.Frame == -1, $"K4 released: mode {target.PlayMode}, was {before}");
            Verdict();
        }

        private static KBatchedAnimController Pick()
        {
            KBatchedAnimController best = null;
            foreach (BuildingComplete b in Components.BuildingCompletes.Items)
            {
                if (b == null)
                    continue;
                KBatchedAnimController c = b.GetComponent<KBatchedAnimController>();
                if (c == null || c.CurrentAnim == null || c.CurrentAnim.numFrames < MinFrames || c.PlayMode != KAnim.PlayMode.Loop)
                    continue;
                if (!Grid.IsVisible(Grid.PosToCell(b)))
                    continue;
                if (best == null || c.CurrentAnim.numFrames > best.CurrentAnim.numFrames)
                    best = c;
            }
            return best;
        }

        private void Check(bool ok, string what)
        {
            if (ok) pass++; else fail++;
            LiveLog.Write("KANIML2 " + (ok ? "PASS -- " : "FAIL -- ") + what);
        }

        private void Verdict()
        {
            string line = $"RIG-VERDICT rig=KANIML2 outcome={(fail == 0 && pass > 0 ? "PASS" : "FAIL")} pass={pass} fail={fail} simsec=0";
            LiveLog.Write(line);
            Debug.Log(line);
        }
    }
}
