using System;
using System.Collections;
using HarmonyLib;
using UnityEngine;
using OniFramework.Studio;

namespace OniLiveDev
{
    /// <summary>
    /// "Kanim Studio" on the main menu.
    /// One Harmony postfix on MainMenu.OnPrefabInit adds the button the way MainMenu.MakeButton does
    /// (MainMenu) and hands its prefab and style to <see cref="KanimStudioScreen"/>. A click asks
    /// "New project | Load project" (ConfirmDialogScreen.PopupConfirmDialog, ConfirmDialogScreen) and opens the
    /// studio screen on the menu: no world is loaded. From a live game (<see cref="EnterFromGame"/>) the colony is
    /// saved, paused and its HUD hidden, and the same opaque screen covers it; Close puts everything back.
    /// </summary>
    internal sealed class KanimStudioMenu : MonoBehaviour
    {
        private const string HarmonyId = "OniLiveDev.KanimStudioMenu";
        private static KanimStudioMenu instance;
        private static MainMenu menu;
        private static bool fromGame;
        public const string StartupFlag = "--kanim-studio";
        private static bool startup;          // --kanim-studio given and not yet used
        private static string startupKanim;   // its optional [MOD/]KANIM; the KANIM part is opened on the canvas

        /// <summary>True while the studio screen is open.</summary>
        public static bool InStudio { get; private set; }

        /// <summary>True when the studio was opened over a live game (close returns to it).</summary>
        public static bool FromGame => fromGame;

        public static void Install()
        {
            var go = new GameObject("OniLiveDev.KanimStudioMenu");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<KanimStudioMenu>();
            string[] a = Environment.GetCommandLineArgs();
            int at = Array.IndexOf(a, StartupFlag);
            if (at >= 0)
            {
                startup = true;
                if (at + 1 < a.Length && !a[at + 1].StartsWith("-"))
                {
                    startupKanim = a[at + 1];
                    int slash = startupKanim.LastIndexOf('/');
                    if (slash >= 0) startupKanim = startupKanim.Substring(slash + 1);
                }
            }
            new Harmony(HarmonyId).Patch(AccessTools.Method(typeof(MainMenu), "OnPrefabInit"),
                postfix: new HarmonyMethod(typeof(KanimStudioMenu), nameof(MenuPostfix)));
            // Sai.Shell, not KanimStudioScreen.Build: a theme switch runs Sai.Rebuild, which destroys every shell child
            // (this row included) and calls Sai.Shell directly, so a Build postfix would lose the row after the first
            // rebuild.
            new Harmony(HarmonyId + ".Registration").Patch(AccessTools.Method(typeof(KanimStudioScreen.Sai), nameof(KanimStudioScreen.Sai.Shell)),
                postfix: new HarmonyMethod(typeof(KanimStudioMenu), nameof(RegistrationButtonsAfterShell)));
            LiveLog.Write("studio menu installed");
        }

        private static void RegistrationButtonsAfterShell(KanimStudioScreen __0, RectTransform __1) => RegistrationButtons(__0, __1);

        private static void RegistrationButtons(KanimStudioScreen __instance, RectTransform __0)
        {
            var row = new GameObject("Live building registration", typeof(RectTransform), typeof(UnityEngine.UI.VerticalLayoutGroup));
            var rect = (RectTransform)row.transform;
            rect.SetParent(__0, false);
            rect.anchorMin = rect.anchorMax = new Vector2(1, 1);
            rect.pivot = new Vector2(1, 1);
            rect.anchoredPosition = new Vector2(-12, -48);
            rect.sizeDelta = new Vector2(230, 160);
            var layout = row.GetComponent<UnityEngine.UI.VerticalLayoutGroup>();
            layout.childControlHeight = true; layout.childForceExpandHeight = true;
            void Add(string label, System.Action action)
            {
                System.Action click = () => { action(); AccessTools.Method(typeof(KanimStudioScreen), "Refresh").Invoke(__instance, null); };
                AccessTools.Method(typeof(KanimStudioScreen), "Button").Invoke(null, new object[] { rect, label, click, 230f });
            }
            Add("Register / Apply", () => KanimStudio.RegisterBuilding());
            Add("Place", () => KanimStudio.PlaceBuilding());
            Add("Register as new building", () =>
            {
                Func<string[], string> submit = values => KanimStudio.RegisterAsNewBuilding(values[0]);
                AccessTools.Method(typeof(KanimStudioScreen), "AskFields").Invoke(__instance, new object[] {
                    "Register as new building (old ID and placed copies stay)", new[] { "New project name / ID" }, new[] { "" }, submit });
            });
            Add("Uninstall building", () => DialogForUninstall());
        }

        private static void DialogForUninstall()
        {
            var dialog = (ConfirmDialogScreen)KScreenManager.Instance.StartScreen(ScreenPrefabs.Instance.ConfirmDialogScreen.gameObject, Global.Instance.globalCanvas);
            dialog.PopupConfirmDialog("Uninstall building? Placed copies in saves will be lost. Deleting the project alone keeps its installed snapshot.",
                () => KanimStudio.UninstallBuilding(), null, title_text: "Uninstall building", confirm_text: "Confirm uninstall building");
        }

        private static void MenuPostfix(MainMenu __instance)
        {
            InStudio = fromGame = false;
            menu = __instance;
            try
            {
                var t = Traverse.Create(__instance);
                KButton prefab = t.Field("buttonPrefab").GetValue<KButton>();
                GameObject parent = t.Field("buttonParent").GetValue<GameObject>();
                ColorStyleSetting style = t.Field("normalButtonStyle").GetValue<ColorStyleSetting>();
                KanimStudioScreen.ButtonPrefab = prefab;
                KanimStudioScreen.ButtonStyle = style;
                KButton button = Util.KInstantiateUI<KButton>(prefab.gameObject, parent, force_active: true);
                button.onClick += Click;
                KImage image = button.GetComponent<KImage>();
                image.colorStyleSetting = style;
                image.ApplyColorStyleSetting();
                LocText label = button.GetComponentInChildren<LocText>();
                label.text = "Kanim Studio";
                label.fontSize = 14;
                button.transform.SetSiblingIndex(2);
                LiveLog.Write($"studio menu button added (index {button.transform.GetSiblingIndex()} of {parent.transform.childCount})");
                if (startup)
                {
                    // Scope s5: --kanim-studio [MOD/KANIM] opens the studio canvas at launch, once.
                    startup = false;
                    LiveLog.Write("studio menu: " + StartupFlag + " " + (startupKanim ?? "(no kanim)"));
                    instance.StartCoroutine(OpenWhenMenuUp(startupKanim != null ? "load" : "new"));
                }
            }
            catch (Exception e)
            {
                LiveLog.Write("studio menu button not added: " + e);
            }
        }

        /// <summary>The startup open waits for the main menu to finish spawning (MainMenu.OnSpawn) before loading.</summary>
        private static IEnumerator OpenWhenMenuUp(string how)
        {
            for (int i = 0; i < 30; i++)
                yield return null;
            Open(how);
        }

        private static void Click()
        {
            LiveLog.Write("studio menu: clicked");
            GameObject parent = menu != null ? menu.transform.parent.gameObject : Global.Instance.globalCanvas;
            var dialog = (ConfirmDialogScreen)KScreenManager.Instance.StartScreen(ScreenPrefabs.Instance.ConfirmDialogScreen.gameObject, parent);
            dialog.PopupConfirmDialog("Start a new kanim project, or load an existing mod kanim into the studio canvas.",
                () => Open("new"), () => { }, "Load project", () => Open("load"), "Kanim Studio", "New project", "Cancel");
        }

        private static void Open(string how)
        {
            LiveLog.Write("studio menu: " + how + " project");
            InStudio = true;
            // An OnGUI credit overlay a host may draw (BrutalCredit) draws over everything while MainMenu
            // isActiveAndEnabled and no KModalScreen is stacked; the studio is a plain KScreen, so the menu is disabled
            // while it is open (MainMenu.Update only records perf stats, MainMenu) and re-enabled on Close.
            if (menu != null) menu.enabled = false;
            KanimStudioScreen screen = KanimStudioScreen.Show(startupKanim != null ? null : how);
            if (startupKanim != null)
            {
                string kanim = startupKanim;
                startupKanim = null;
                screen.Load(kanim);
            }
        }

        private static void SetHud(bool visible)
        {
            GameScreenManager g = GameScreenManager.Instance;
            if (g == null)
                return;
            float a = visible ? 1f : 0f;
            foreach (GameObject c in new[] { g.ssHoverTextCanvas, g.ssCameraCanvas, g.ssOverlayCanvas, g.worldSpaceCanvas })
            {
                CanvasGroup cg = c != null ? c.GetComponent<CanvasGroup>() : null;
                if (cg == null)
                    continue;
                cg.alpha = a;
                cg.blocksRaycasts = visible;
            }
        }

        /// <summary>
        /// In-game entry: opening the studio section over a live colony saves it (only once its base
        /// exists, Game.Instance.baseAlreadyCreated, Game; never during world setup), pauses, hides the HUD and
        /// opens the opaque studio screen over it. Close puts everything back.
        /// Returns null when the studio is open, else why not.
        /// </summary>
        public static string EnterFromGame()
        {
            if (InStudio) return null;
            if (Game.Instance == null || !Game.Instance.baseAlreadyCreated || SaveLoader.Instance == null)
                return "the colony is still being set up: open the studio once the game is running";
            string path = SaveLoader.GetActiveSaveFilePath();
            if (string.IsNullOrEmpty(path))
                return "this world has no save file to keep it in (a canvas world): nothing was saved";
            try
            {
                SaveLoader.Instance.Save(path);
                LiveLog.Write("studio (in game): saved " + path);
            }
            catch (Exception e)
            {
                LiveLog.Write("studio (in game): save FAILED, studio not opened: " + e);
                return "the save failed (" + e.GetBaseException().Message + "): studio not opened";
            }
            fromGame = true;
            InStudio = true;
            if (SpeedControlScreen.Instance != null && !SpeedControlScreen.Instance.IsPaused)
                SpeedControlScreen.Instance.Pause(false);
            SetHud(false);
            KanimStudioScreen.Show(null);
            LiveLog.Write("LIVEDEV-STUDIO-INGAME open (saved, paused, HUD hidden, studio screen over the world)");
            return null;
        }

        /// <summary>
        /// The in-game way in and out with the project kept open. A "Kanim Studio" button sits
        /// under Resume in the pause menu: one Harmony postfix on PauseScreen.ConfigureButtonInfos, which rebuilds the
        /// button list on every show (PauseScreen, called from OnShow:136-140). File > Back to game hides the
        /// studio canvas (its root inactive, so KScreenManager.OnKeyDown skips it through KScreen.IsScreenActive,
        /// KScreenManager) and brings the HUD back; the project, its views and undo stay as they are. The
        /// pause-menu button then reads "Back to Kanim Studio" and shows the same screen again (saving and pausing
        /// first, as EnterFromGame always does). Installed from LiveDevPump.Update, so it also lands by EnC apply.
        /// </summary>
        internal static class Pause
        {
            public static bool Patched;
            /// <summary>True while the studio is hidden behind the game with its project open.</summary>
            public static bool Hidden;

            public static void Install()
            {
                if (Patched) return;
                Patched = true;
                try
                {
                    new Harmony(HarmonyId + ".Pause").Patch(AccessTools.Method(typeof(PauseScreen), "ConfigureButtonInfos"),
                        postfix: new HarmonyMethod(typeof(Pause), nameof(Postfix)));
                    LiveLog.Write("studio: pause menu button installed");
                }
                catch (Exception e)
                {
                    LiveLog.Write("studio: pause menu button not installed: " + e);
                }
            }

            private static void Postfix(PauseScreen __instance)
            {
                try
                {
                    var field = AccessTools.Field(typeof(KButtonMenu), "buttons");
                    var old = field.GetValue(__instance) as System.Collections.Generic.IList<KButtonMenu.ButtonInfo>;
                    var list = new System.Collections.Generic.List<KButtonMenu.ButtonInfo>();
                    if (old != null) list.AddRange(old);
                    var mine = new KButtonMenu.ButtonInfo(Hidden ? "Back to Kanim Studio" : "Kanim Studio", global::Action.NumActions, Click);
                    list.Insert(Math.Min(1, list.Count), mine);
                    field.SetValue(__instance, list.ToArray());
                }
                catch (Exception e)
                {
                    LiveLog.Write("studio: pause menu button not added: " + e);
                }
            }

            private static void Click()
            {
                LiveLog.Write("studio: pause menu button clicked (" + (Hidden ? "back to the open project" : "open") + ")");
                if (PauseScreen.Instance != null) PauseScreen.Instance.Show(false);
                string why = EnterFromGame();
                if (why == null) return;
                LiveLog.Write("studio (pause menu): " + why);
                var dialog = (ConfirmDialogScreen)KScreenManager.Instance.StartScreen(ScreenPrefabs.Instance.ConfirmDialogScreen.gameObject, Global.Instance.globalCanvas);
                dialog.PopupConfirmDialog(why, () => { }, null, title_text: "Kanim Studio");
            }

            /// <summary>File > Back to game: the HUD comes back and the studio counts as closed for the inspector,
            /// while the screen (hidden by the caller) and the open project stay. Null, or why not.</summary>
            public static string Leave()
            {
                if (!fromGame) return "back to game: the studio was opened from the main menu, there is no game to go back to";
                Hidden = true;
                SetHud(true);
                InStudio = false;
                fromGame = false;
                LiveLog.Write("LIVEDEV-STUDIO-INGAME hidden (project kept open, HUD back; pause menu > Back to Kanim Studio returns)");
                return null;
            }
        }

        /// <summary>
        /// in sandbox mode a building's user menu (the buttons under its details panel) gets "Edit in
        /// Kanim Studio". A click asks first: a new project that clones the building (its own kanim and a new buildable
        /// building, KanimStudio.CopyFromGameToProject with cloneBuilding, as File > Copy from game > As new building),
        /// or the building's own art (the override project; an existing one is opened), or Cancel. Then the colony is
        /// saved and paused and the studio opens on it (EnterFromGame). One Harmony prefix on UserMenuScreen.AddButtons
        /// (UserMenuScreen), which UserMenu.AppendToScreen calls once per refresh with the sorted list
        /// (UserMenu); the selected object is UserMenuScreen.selected (UserMenuScreen).
        /// </summary>
        internal static class Sandbox
        {
            public static bool Patched;

            public static void Install()
            {
                if (Patched) return;
                Patched = true;
                try
                {
                    new Harmony(HarmonyId + ".Sandbox").Patch(AccessTools.Method(typeof(UserMenuScreen), "AddButtons"),
                        prefix: new HarmonyMethod(typeof(Sandbox), nameof(Prefix)));
                    LiveLog.Write("studio: sandbox building button installed");
                }
                catch (Exception e)
                {
                    LiveLog.Write("studio: sandbox building button not installed: " + e);
                }
            }

            private static void Prefix(UserMenuScreen __instance, System.Collections.Generic.IList<KIconButtonMenu.ButtonInfo> buttons)
            {
                try
                {
                    if (buttons == null || buttons.IsReadOnly || Game.Instance == null || InStudio) return;
                    var go = AccessTools.Field(typeof(UserMenuScreen), "selected").GetValue(__instance) as GameObject;
                    Building b = go != null ? go.GetComponent<Building>() : null;
                    BuildingDef def = b != null ? b.Def : null;
                    if (def == null || def.AnimFiles == null || def.AnimFiles.Length == 0 || def.AnimFiles[0] == null) return;
                    // every building.
                    buttons.Add(new KIconButtonMenu.ButtonInfo("action_control", "Reload animation", () => Reload(go, def),
                        tooltipText: "Restart this building's animation from its current kanim (a studio building's first animation loops)"));
                    if (!Game.Instance.SandboxModeActive) return;
                    buttons.Add(new KIconButtonMenu.ButtonInfo("action_control", "Edit in Kanim Studio", () => Ask(def),
                        tooltipText: "Sandbox: clone this building into a new Kanim Studio project, or edit its own art"));
                }
                catch (Exception e)
                {
                    LiveLog.Write("studio: sandbox building button: " + e);
                }
            }

            /// <summary>The side panel's "Reload animation": KanimClones.Loop for a studio clone (its prefab and every placed
            /// copy loop their first anim), then this building's controller replays its current anim from frame 0, looped
            /// when it is the clone's first anim, else in the mode it was playing.</summary>
            private static void Reload(GameObject go, BuildingDef def)
            {
                try
                {
                    int looped = KanimClones.Loop(def);
                    KBatchedAnimController k = go != null ? go.GetComponent<KBatchedAnimController>() : null;
                    string anim = k != null && k.CurrentAnim != null ? k.CurrentAnim.name : null;
                    if (anim != null)
                        k.Play(anim, looped >= 0 && anim == k.initialAnim ? KAnim.PlayMode.Loop : k.GetMode());
                    LiveLog.Write($"studio: Reload animation on {def.PrefabID}: anim {anim ?? "none"}, mode {(k != null ? k.GetMode().ToString() : "-")}"
                        + (looped >= 0 ? $", studio clone ({looped} placed restarted looping)" : ""));
                }
                catch (Exception e)
                {
                    LiveLog.Write("studio: Reload animation: " + e);
                }
            }

            /// <summary>The clone's kanim name: the building's kanim + _copy, then _copy2.. until no kanim or project has it.</summary>
            private static string CloneName(string kanim)
            {
                string stem = kanim.Length > 42 ? kanim.Substring(0, 42) : kanim;
                for (int i = 1; i < 100; i++)
                {
                    string n = stem + "_copy" + (i == 1 ? "" : i.ToString());
                    if (Assets.GetAnim(n + "_kanim") == null && !System.IO.File.Exists(KanimStudio.ProjectFile(n))) return n;
                }
                return null;
            }

            private static ConfirmDialogScreen Dialog() =>
                (ConfirmDialogScreen)KScreenManager.Instance.StartScreen(ScreenPrefabs.Instance.ConfirmDialogScreen.gameObject, Global.Instance.globalCanvas);

            private static void Ask(BuildingDef def)
            {
                string kanim = KanimImport.BaseName(def.AnimFiles[0]);
                string clone = CloneName(kanim);
                string label = global::STRINGS.UI.StripLinkFormatting(def.Name);
                bool own = System.IO.File.Exists(KanimStudio.ProjectFile(kanim));
                LiveLog.Write("studio: sandbox Edit in Kanim Studio on " + def.PrefabID + " (" + kanim + "_kanim), asking");
                Dialog().PopupConfirmDialog(
                    "Create a new Kanim Studio project from " + label + "?\n\n"
                    + (clone != null ? "New building: " + clone + " (its own kanim; use Register / Apply to add it to the build menu now).\n" : "")
                    + (own ? "Or open the existing project " + kanim + " (" + label + "'s own art).\n" : "Or edit " + label + "'s own art (" + kanim + "_kanim, an override of the game's).\n")
                    + "\nThe colony is saved and paused while the studio is open.",
                    clone != null ? () => Go(def, clone, true) : (System.Action)(() => { }),
                    () => LiveLog.Write("studio: sandbox Edit in Kanim Studio cancelled"),
                    own ? "Open existing project" : "Edit its own art", () => Go(def, null, false),
                    "Edit in Kanim Studio", clone != null ? "Create new project" : "OK", "Cancel");
            }

            private static void Go(BuildingDef def, string newName, bool cloneBuilding)
            {
                string why = EnterFromGame();
                if (why == null)
                {
                    why = KanimStudio.CopyFromGameToProject(def.PrefabID, newName, cloneBuilding);
                    KanimStudioScreen.Instance?.Adopted();
                }
                LiveLog.Write("studio: sandbox Edit in Kanim Studio " + def.PrefabID + " " + (newName ?? "own art") + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
                if (why != null && !InStudio) Dialog().PopupConfirmDialog(why, () => { }, null, title_text: "Kanim Studio");
            }
        }

        /// <summary>
        /// quitting the game (pause menu Quit / Quit to Desktop, PauseScreen) while the studio
        /// is hidden with its project open asks first when the project has changes not in its file
        /// (<see cref="KanimStudio.NeedsSave"/>): Save, Don't save, or Cancel. A Harmony prefix skips the game's own
        /// quit question until the answer, then calls the same method again with the guard off.
        /// </summary>
        internal static class QuitGuard
        {
            public static bool Patched;
            private static bool bypass;

            public static void Install()
            {
                if (Patched) return;
                Patched = true;
                try
                {
                    var h = new Harmony(HarmonyId + ".Quit");
                    var pre = new HarmonyMethod(typeof(QuitGuard), nameof(Prefix));
                    h.Patch(AccessTools.Method(typeof(PauseScreen), "OnQuit"), prefix: pre);
                    h.Patch(AccessTools.Method(typeof(PauseScreen), "OnDesktopQuit"), prefix: pre);
                    LiveLog.Write("studio: quit guard installed");
                }
                catch (Exception e)
                {
                    LiveLog.Write("studio: quit guard not installed: " + e);
                }
            }

            private static bool Prefix(PauseScreen __instance, System.Reflection.MethodBase __originalMethod)
            {
                if (bypass || !Pause.Hidden || !KanimStudio.NeedsSave()) return true;
                string method = __originalMethod.Name;
                LiveLog.Write("studio: " + method + " with unsaved project " + KanimStudio.Name + ": asking");
                var dialog = (ConfirmDialogScreen)KScreenManager.Instance.StartScreen(ScreenPrefabs.Instance.ConfirmDialogScreen.gameObject, Global.Instance.globalCanvas);
                dialog.PopupConfirmDialog("The kanim project " + KanimStudio.Name + " has unsaved changes. Save them before quitting?",
                    () =>
                    {
                        string why = KanimStudio.SaveProject();
                        LiveLog.Write("studio: save before quit: " + (why ?? "ok") + " / " + KanimStudio.Last);
                        if (why != null)
                        {
                            var d2 = (ConfirmDialogScreen)KScreenManager.Instance.StartScreen(ScreenPrefabs.Instance.ConfirmDialogScreen.gameObject, Global.Instance.globalCanvas);
                            d2.PopupConfirmDialog("The project was not saved: " + why + ". Nothing was quit.", () => { }, null, title_text: "Kanim Studio");
                            return;
                        }
                        Continue(__instance, method);
                    },
                    () => LiveLog.Write("studio: quit cancelled at the unsaved-project question"),
                    "Don't save", () =>
                    {
                        LiveLog.Write("studio: quitting without saving project " + KanimStudio.Name);
                        Continue(__instance, method);
                    },
                    "Kanim Studio", "Save", "Cancel");
                return false;
            }

            private static void Continue(PauseScreen screen, string method)
            {
                bypass = true;
                try { AccessTools.Method(typeof(PauseScreen), method).Invoke(screen, null); }
                finally { bypass = false; }
            }
        }

        /// <summary>Leaves the studio (called by the screen's Close and by the inspector): from the main menu the menu is
        /// simply uncovered; from a live game the HUD comes back and the game stays paused.</summary>
        public static void Close()
        {
            LiveLog.Write("studio: close (" + (fromGame ? "back to the game" : "back to the main menu") + ")");
            if (KanimStudioScreen.Instance != null)
            {
                KanimStudio.Close();
                KanimStudioScreen.Instance.Deactivate();
            }
            if (fromGame) SetHud(true);
            else if (menu != null) menu.enabled = true;
            InStudio = false;
            fromGame = false;
        }
    }
}
