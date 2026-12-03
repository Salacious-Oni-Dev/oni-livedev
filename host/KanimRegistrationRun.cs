using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using OniFramework.Studio;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using Button = UnityEngine.UI.Button;

namespace OniLiveDev
{
    /// <summary>
    /// -livedev-regcheck: R1 first registration/art/menu; R2 search/select; R3 construct;
    /// R4 repeat; R5 rename; R6 structural refusal/new ID; R7 locked research/unlock;
    /// R8 duplicate roots; R9 missing build rollback; R10 in-process save/load;
    /// R11 delete project retaining installation; R12 uninstall retaining live definition.
    /// Game calls: SpeedControlScreen.SetSpeed (SpeedControlScreen),
    /// PlanScreen.CopyBuildingOrder (PlanScreen), OnSelectBuilding, RefreshSearch,
    /// RefreshBuildableStates, GetBuildableState, OnRecipeElementsFullySelected;
    /// BuildTool.OnLeftClickDown/Up (BuildTool, DragTool),
    /// BuildingDef.IsValidPlaceLocation/IsValidBuildLocation (BuildingDef);
    /// ResearchEntry.OnResearchClicked (ResearchEntry), the real instant-research callback,
    /// ResearchScreen.GetEntry (ResearchScreen);
    /// SaveLoader.Save/GetActiveSaveFilePath/SetActiveSaveFilePath (SaveLoader),
    /// LoadScreen.DoLoad (LoadScreen), Research.GetOrAdd (Research),
    /// Assets.GetAnim/GetBuildingDef (Assets), TechItems.IsTechItemComplete (Database/TechItems),
    /// KButton.SignalClick (Assembly-CSharp-firstpass/KButton), ConfirmDialogScreen.PopupConfirmDialog (ConfirmDialogScreen).
    /// All registration, placement, deletion and uninstall actions press the studio's Unity controls.
    /// Only fixture definition edits and final filesystem cleanup bypass the editor.
    /// </summary>
    internal sealed class KanimRegistrationRun : MonoBehaviour
    {
        internal const string Flag = "-livedev-regcheck";
        private static KanimRegistrationRun instance;
        private static bool resumeAfterLoad;
        private readonly List<string> names = new List<string>();
        private readonly List<string> extraPaths = new List<string>();
        private int pass, fail;
        private bool finished, originalInstant, originalSandbox, captured, loading;
        private float deadline;
        private string stage = "startup", first, second, id, secondId, firstRoot, save, oldSave;
        private Game oldGame;
        private Tech lockedTech;
        private BuildingComplete placed;

        public static void ArmIfRequested()
        {
            if (instance != null || Array.IndexOf(Environment.GetCommandLineArgs(), Flag) < 0) return;
            var go = new GameObject("OniLiveDev.KanimRegistrationRun");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<KanimRegistrationRun>();
            LiveLog.Write("KANIMREG armed");
        }

        private void Start()
        {
            SceneManager.sceneLoaded += SceneLoaded;
            Begin("startup");
            StartCoroutine(Guard(Run()));
        }

        private void SceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (!resumeAfterLoad || finished) return;
            // MainMenu can be an intermediate scene; Ready waits for the replacement Game.
            resumeAfterLoad = false;
            StartCoroutine(Guard(AfterLoad()));
        }

        private void OnDestroy() { SceneManager.sceneLoaded -= SceneLoaded; }
        private void Update()
        {
            if (!finished && Time.realtimeSinceStartup > deadline)
                Fail(stage, "timed out waiting for game/UI (180 seconds)");
        }

        private void Begin(string name) { stage = name; deadline = Time.realtimeSinceStartup + 180f; }

        // Unity does not report coroutine exceptions to a waiting rig. Catch MoveNext explicitly,
        // publish the first failure immediately, and always restore debug state and remove fixtures.
        private IEnumerator Guard(IEnumerator run)
        {
            while (!finished)
            {
                bool more = false;
                object current = null;
                try { more = run.MoveNext(); if (more) current = run.Current; }
                catch (Exception e) { Fail(stage, e.GetBaseException().ToString()); }
                if (!more || finished) break;
                yield return current;
            }
            (run as IDisposable)?.Dispose();
        }

        private bool Ready() => Game.Instance != null && Game.Instance.baseAlreadyCreated &&
            PlanScreen.Instance != null && Camera.main != null && SaveLoader.Instance != null;

        private IEnumerator Run()
        {
            while (!Ready()) yield return null;
            for (int i = 0; i < 120; i++) yield return null;
            DismissDialogs();
            originalInstant = DebugHandler.InstantBuildMode;
            originalSandbox = Game.Instance.SandboxModeActive;
            captured = true;
            SpeedControlScreen.Instance.SetSpeed(2); // ONI index 2 is speed 3.
            first = "k_r_e_g_" + System.DateTime.UtcNow.Ticks;
            second = first + "_b";
            id = KanimClones.IdOf(first);
            secondId = KanimClones.IdOf(second);

            Begin("R1");
            NewCopy(first, "StorageLocker");
            firstRoot = KanimStudio.ModRoot;
            // As new kanim deliberately has no automatic registration: prepare the same clone
            // definition the 'As new building' flow writes, then press the registration button.
            string error = KanimClones.Write(firstRoot, Assets.GetBuildingDef("StorageLocker"), first, out _);
            if (error != null) throw new InvalidOperationException(error);
            Press("Register / Apply");
            var def = Assets.GetBuildingDef(id);
            if (!Check("R1", Success() && def != null && Assets.GetAnim(first + "_kanim") != null &&
                CategoryCount(id) == 1 && MenuCount(BuildMenu.OrderedBuildings, id) == 1 &&
                KanimInstalled.IsInstalled(firstRoot, id) && !Has(KanimStudio.Last, "failed") &&
                !Has(KanimStudio.Last, "relaunch") && !Has(KanimStudio.Last, "restart"),
                "success=" + Success() + " def=" + (def != null) + " anim=" + (Assets.GetAnim(first + "_kanim") != null) +
                " plan=" + CategoryCount(id) + " menu=" + MenuCount(BuildMenu.OrderedBuildings, id) +
                " installed=" + KanimInstalled.IsInstalled(firstRoot, id) + "; " + Status())) yield break;

            Call(KanimStudioScreen.Instance, "SaveStrokes");

            Begin("R2");
            PlanScreen.Instance.CopyBuildingOrder(def, null);
            // CopyBuildingOrder opens the category and already selects the building (PlanScreen);
            // a second OnSelectBuilding on the same toggle is a deselect (PlanScreen). Clear the
            // selection so the select press below is the real one. SoftCloseRecipe (PlanScreen) ignores
            // the tool change; CloseRecipe would reach OnActiveToolChanged and close the category panel.
            PlanScreen.Instance.SoftCloseRecipe();
            BuildingGroupScreen.Instance.inputField.text = Strip(def.Name);
            PlanScreen.Instance.RefreshSearch();
            for (int i = 0; i < 10; i++) yield return null;
            var toggle = Toggle(id);
            if (!Check("R2-search", toggle != null && toggle.gameObject.activeInHierarchy,
                "query=" + Strip(def.Name) + "; toggle=" + (toggle != null))) yield break;
            PlanScreen.Instance.OnSelectBuilding(toggle.gameObject, def, null);
            if (!Check("R2-select", PlanScreen.Instance.SelectedBuildingGameObject == toggle.gameObject,
                "PlanScreen selection=" + id)) yield break;
            BuildingGroupScreen.Instance.inputField.text = "";
            PlanScreen.Instance.RefreshSearch();

            Begin("R3");
            DebugHandler.InstantBuildMode = true;
            // R2 leaves the building selected: Place must still open it (PlanScreen deselects it otherwise).
            Press("Place");
            // The material panel picks its elements after the selection; calling the callback before that
            // hands BuildTool a null element (MaterialSelectionPanel assert, then BuildingDef.Create NRE).
            var selectors = Field<List<MaterialSelector>>(PlanScreen.Instance.ProductInfoScreen.materialSelectionPanel, "materialSelectors");
            int waited = 0;
            while (waited < 60 && selectors.Any(s => s.gameObject.activeSelf && s.CurrentSelectedElement == null)) { waited++; yield return null; }            if (!Check("R3-materials", selectors.Any(s => s.gameObject.activeSelf) &&
                selectors.All(s => !s.gameObject.activeSelf || s.CurrentSelectedElement != null),
                "frames=" + waited + " selected=" + string.Join(",", selectors.Where(s => s.gameObject.activeSelf)
                    .Select(s => s.CurrentSelectedElement == null ? "<none>" : s.CurrentSelectedElement.ToString())) +
                // Diagnostic (launch 8 showed <none>): MaterialSelector.AutoSelectAvailableMaterial (MaterialSelector)
                // returns false with no recipe or no toggles; RefreshSelectors (MaterialSelectionPanel) skips an inactive panel.
                " | panel=" + PlanScreen.Instance.ProductInfoScreen.materialSelectionPanel.gameObject.activeInHierarchy +
                " info=" + PlanScreen.Instance.ProductInfoScreen.gameObject.activeInHierarchy +
                " currentDef=" + (PlanScreen.Instance.ProductInfoScreen.currentDef == null ? "<null>" : PlanScreen.Instance.ProductInfoScreen.currentDef.PrefabID) +
                " recipe=" + (def.CraftRecipe == null ? "<null>" : string.Join("+", def.CraftRecipe.Ingredients.Select(i => i.tag + ":" + i.amount))) +
                " tool=" + (PlayerController.Instance.ActiveTool == null ? "<null>" : PlayerController.Instance.ActiveTool.GetType().Name) +
                " selectors=" + string.Join(",", selectors.Select(s => s.gameObject.activeSelf + "/" + s.ElementToggles.Count + "/" +
                    Field<float>(s, "activeMass") + "/" + (Field<Recipe>(s, "activeRecipe") == null ? "norecipe" : "recipe"))))) yield break;
            // Continue the material panel's real callback, which activates BuildTool from the selection.
            Call(PlanScreen.Instance, "OnRecipeElementsFullySelected");
            var visualizer = Field<GameObject>(BuildTool.Instance, "visualizer");
            var pod = FindObjectsOfType<BuildingComplete>().FirstOrDefault(b => b.Def.PrefabID == "Headquarters");
            if (pod == null || visualizer == null) throw new InvalidOperationException("printing pod or active BuildTool preview missing");
            Vector3 origin = pod.transform.position;
            int free = Grid.InvalidCell;
            for (int radius = 3; radius <= 24 && free == Grid.InvalidCell; radius++)
                for (int x = -radius; x <= radius && free == Grid.InvalidCell; x++)
                    for (int y = -4; y <= 4; y++)
                    {
                        Vector3 pos = origin + new Vector3(x, y, 0);
                        int cell = Grid.PosToCell(pos);
                        if (!Grid.IsValidCell(cell) || Grid.Solid[cell]) continue;
                        if (def.IsValidBuildLocation(visualizer, pos, BuildTool.Instance.GetBuildingOrientation) &&
                            def.IsValidPlaceLocation(visualizer, pos, BuildTool.Instance.GetBuildingOrientation, out _))
                        { free = cell; break; }
                    }
            if (free == Grid.InvalidCell) throw new InvalidOperationException("no valid free placement cell within 24 cells of printing pod");
            Vector3 location = Grid.CellToPosCCC(free, Grid.SceneLayer.Building);
            BuildTool.Instance.OnLeftClickDown(location);
            BuildTool.Instance.OnLeftClickUp(location);
            for (int i = 0; i < 180 && (placed = FindPlaced()) == null; i++) yield return null;
            DebugHandler.InstantBuildMode = originalInstant;
            if (!Check("R3", placed != null, "cell=" + free + "; complete=" + (placed != null))) yield break;

            Begin("R4");
            KanimStudioScreen.Show(null);
            Call(KanimStudioScreen.Instance, "LoadProject", first);
            Press("Register / Apply");
            if (!Check("R4", Success() && CategoryCount(id) == 1 && ToggleCount(id) == 1 &&
                Assets.BuildingDefs.Count(d => d.PrefabID == id) == 1, Status())) yield break;

            Begin("R5");
            string renamed = "KANIMREG renamed " + id;
            SetClone(firstRoot, first, "name", renamed);
            Press("Register / Apply");
            toggle = Toggle(id);
            string label = toggle == null ? "<missing>" : string.Join(" | ", toggle.GetComponentsInChildren<TMP_Text>(true).Select(t => t.text));
            if (!Check("R5", Success() && Assets.GetBuildingDef(id) == def && placed != null &&
                Strings.Get("STRINGS.BUILDINGS.PREFABS." + id.ToUpperInvariant() + ".NAME").ToString() == renamed &&
                label.Contains(renamed), "button label=" + label + "; " + Status())) yield break;

            Call(KanimStudioScreen.Instance, "SaveStrokes");

            Begin("R6");
            string firstClone = Path.Combine(firstRoot, KanimClones.Dir, id + ".txt");
            byte[] originalClone = File.ReadAllBytes(firstClone);
            string firstPorts = KanimPorts.PathOf(firstRoot, first);
            byte[] originalPorts = File.Exists(firstPorts) ? File.ReadAllBytes(firstPorts) : null;
            // Drive the existing project's base picker, whose confirmation rewrites base= and registers.
            Call(KanimStudioScreen.Instance, "AskExport");
            PressContaining("Building:");
            Tile("RationBox");
            Press("Make it this building");
            if (!Check("R6-refuse", !Success() && Has(KanimStudio.Last, "new ID") &&
                Has(KanimStudio.Registration?.Message, "structure changed") && Assets.GetBuildingDef(id) == def,
                Status())) yield break;
            lockedTech = Db.Get().Techs.resources.FirstOrDefault(t => !Research.Instance.GetOrAdd(t).IsComplete() &&
                t.costsByResearchTypeID.Count > 0);
            if (lockedTech == null) throw new InvalidOperationException("save has no locked research tech for R7");
            // Tech is part of structural identity: set it before publishing the second ID.
            SetClone(firstRoot, first, "tech", lockedTech.Id);
            names.Add(second);
            Press("Register as new building");
            FillFields(second);
            Press("OK");
            if (!Check("R6-new", Success() && KanimStudio.Name == second && Assets.GetBuildingDef(secondId) != null &&
                KanimInstalled.IsInstalled(KanimStudio.ModRoot, secondId) && secondId != id, Status())) yield break;
            // Restore the first project's structural inputs before saving/reloading it.
            File.WriteAllBytes(firstClone, originalClone);
            if (originalPorts != null) File.WriteAllBytes(firstPorts, originalPorts);
            else if (File.Exists(firstPorts)) File.Delete(firstPorts);
            Call(KanimStudioScreen.Instance, "SaveStrokes");

            Begin("R7");
            DebugHandler.InstantBuildMode = false;
            Game.Instance.SandboxModeActive = false;
            var lockedDef = Assets.GetBuildingDef(secondId);
            Call(PlanScreen.Instance, "RefreshBuildableStates", true);
            string state = PlanScreen.Instance.GetBuildableState(lockedDef).ToString();
            if (!Check("R7-locked", state == "Tech" && !Db.Get().TechItems.IsTechItemComplete(secondId), "requirement=" + state)) yield break;
            // Invoke the research toggle's own click callback, with the debug flag it tests.
            var research = Field<ResearchScreen>(ManagementMenu.Instance, "researchScreen");
            var researchEntry = research.GetEntry(lockedTech);
            if (researchEntry == null) throw new InvalidOperationException("research toggle not initialized for " + lockedTech.Id);
            DebugHandler.InstantBuildMode = true;
            Call(researchEntry, "OnResearchClicked");
            DebugHandler.InstantBuildMode = false;
            for (int i = 0; i < 30; i++) yield return null;
            Call(PlanScreen.Instance, "RefreshBuildableStates", true);
            state = PlanScreen.Instance.GetBuildableState(lockedDef).ToString();
            if (!Check("R7-unlocked", Db.Get().TechItems.IsTechItemComplete(secondId) && state == "Complete",
                "requirement=" + state + "; tech=" + lockedTech.Id)) yield break;
            Game.Instance.SandboxModeActive = originalSandbox;
            DebugHandler.InstantBuildMode = originalInstant;

            Begin("R8");
            LiveLog.Write("KANIMREG R8 SKIP duplicate roots require editing enabled mod roots outside this rig's temporary projects; All only scans enabled mods");

            Begin("R9");
            string bad = first + "_bad", brokenAnim = bad + "_missing";
            NewCopy(bad, "StorageLocker");
            string badRoot = KanimStudio.ModRoot;
            error = KanimClones.Write(badRoot, Assets.GetBuildingDef("StorageLocker"), bad, out _);
            if (error != null) throw new InvalidOperationException(error);
            string badFolder = Path.Combine(badRoot, "anim", "assets", brokenAnim);
            Directory.CreateDirectory(badFolder);
            foreach (string source in Directory.GetFiles(KanimStudio.Folder))
                if (!source.EndsWith("_build.bytes", StringComparison.Ordinal))
                    File.Copy(source, Path.Combine(badFolder, Path.GetFileName(source).Replace(bad, brokenAnim)));
            SetClone(badRoot, bad, "kanim", brokenAnim);
            int animCount = Assets.Anims.Count;
            Press("Register / Apply");
            string badId = KanimClones.IdOf(bad);
            if (!Check("R9", !Success() && !string.IsNullOrEmpty(KanimStudio.Last) && Assets.GetBuildingDef(badId) == null &&
                CategoryCount(badId) == 0 && ToggleCount(badId) == 0 && MenuCount(BuildMenu.OrderedBuildings, badId) == 0 &&
                Assets.GetAnim(brokenAnim + "_kanim") == null && Assets.Anims.Count == animCount, Status())) yield break;

            Begin("R10");
            KanimStudioMenu.Close();
            oldSave = SaveLoader.GetActiveSaveFilePath();
            save = Path.Combine(Path.GetDirectoryName(oldSave), "KANIMREG-" + id + ".sav");
            extraPaths.Add(save);
            extraPaths.Add(Path.ChangeExtension(save, ".png"));
            SaveLoader.Instance.Save(save, false, false);
            if (!File.Exists(save)) throw new IOException("temp save not created: " + save);
            oldGame = Game.Instance;
            loading = true;
            resumeAfterLoad = true;
            LoadScreen.DoLoad(save);
            yield break;
        }

        private IEnumerator AfterLoad()
        {
            while (!Ready() || Game.Instance == oldGame) yield return null;
            for (int i = 0; i < 120; i++) yield return null;
            loading = false;
            DismissDialogs();
            SpeedControlScreen.Instance.SetSpeed(2);
            placed = FindPlaced();
            if (!Check("R10", placed != null, "reloaded same process; building=" + id)) yield break;
            // The running game is now the temp save. Keep its path active so an autosave never writes
            // rig fixtures (whose snapshots cleanup removes) into the original save.
            oldSave = null;

            Begin("R11");
            KanimStudioScreen.Show(null);
            Call(KanimStudioScreen.Instance, "LoadProject", first);
            if (KanimStudio.Name != first) throw new InvalidOperationException(Status());
            Call(KanimStudioScreen.Instance, "ConfirmDeleteProject", first);
            Press("Delete project '" + first + "'");
            if (!Check("R11", Assets.GetBuildingDef(id) != null && KanimInstalled.IsInstalled(firstRoot, id) &&
                !File.Exists(KanimStudio.ProjectFile(first)), Status())) yield break;

            Begin("R12");
            Call(KanimStudioScreen.Instance, "LoadProject", second);
            if (KanimStudio.Name != second) throw new InvalidOperationException(Status());
            Press("Uninstall building");
            ConfirmUninstall();
            bool live = Assets.GetBuildingDef(secondId) != null;
            if (!Check("R12", !KanimInstalled.IsInstalled(KanimStudio.ModRoot, secondId) && live,
                "live def retained=" + live + "; warning=" + KanimStudio.Last)) yield break;
            Finish();
        }

        private void NewCopy(string name, string basis)
        {
            if (Assets.GetAnim(name + "_kanim") != null || File.Exists(KanimStudio.ProjectFile(name)))
                throw new InvalidOperationException("fixture is not fresh: " + name);
            names.Add(name);
            KanimStudioScreen.Show(null);
            Call(KanimStudioScreen.Instance, "AskCopyFromGame");
            Tile(basis);
            Field<TMP_InputField>(KanimStudioScreen.Instance, "nameField").text = name;
            Press("As new kanim");
            if (KanimStudio.Name != name || !Directory.Exists(KanimStudio.Folder))
                throw new InvalidOperationException("copy project: " + KanimStudio.Last);
        }

        private static void Tile(string id)
        {
            var tile = KanimStudioScreen.Instance.GetComponentsInChildren<Button>(true)
                .Single(b => b.gameObject.name == "tile-" + id);
            tile.onClick.Invoke();
        }
        private static string Text(Button b) => string.Join("", b.GetComponentsInChildren<TMP_Text>(true).Select(t => t.text));
        private static void Press(string label) => PressWhere(b => Text(b) == label, label);
        private static void PressContaining(string label) => PressWhere(b => Text(b).StartsWith(label, StringComparison.Ordinal), label);
        private static void PressWhere(Func<Button, bool> predicate, string label)
        {
            var all = KanimStudioScreen.Instance.GetComponentsInChildren<Button>(true)
                .Where(b => b.gameObject.activeInHierarchy && b.interactable && predicate(b)).ToArray();
            // The registration row (KanimStudioMenu) shares labels with studio tools, e.g. the
            // port tool's "Place" (KanimStudioScreen); a match inside the row is the intended one.
            var inRow = all.Where(b => b.GetComponentsInParent<Transform>(true)
                .Any(t => t.name == "Live building registration")).ToArray();
            var buttons = inRow.Length > 0 ? inRow : all;
            if (buttons.Length != 1) throw new InvalidOperationException("expected one studio button '" + label + "', found " + buttons.Length);
            buttons[0].onClick.Invoke();
        }
        private static void FillFields(string text)
        {
            var popup = Field<GameObject>(KanimStudioScreen.Instance, "popup");
            popup.GetComponentsInChildren<TMP_InputField>(true).Single().text = text;
        }
        private static void ConfirmUninstall()
        {
            var dialogs = FindObjectsOfType<ConfirmDialogScreen>();
            var dialog = dialogs.Single(d => d.GetComponentsInChildren<LocText>(true).Any(t => t.text == "Confirm uninstall building"));
            Field<GameObject>(dialog, "confirmButton").GetComponent<KButton>().SignalClick(KKeyCode.Mouse0);
        }
        private static void DismissDialogs()
        {
            foreach (var dialog in FindObjectsOfType<ConfirmDialogScreen>())
            {
                var button = Field<GameObject>(dialog, "confirmButton")?.GetComponent<KButton>();
                if (button != null) { button.SignalClick(KKeyCode.Mouse0); LiveLog.Write("KANIMREG dismissed load dialog"); }
            }
        }
        private static object Call(object target, string method, params object[] args) => AccessTools.Method(target.GetType(), method).Invoke(target, args);
        private static T Field<T>(object target, string field) => (T)AccessTools.Field(target.GetType(), field).GetValue(target);
        private static bool Has(string text, string value) => text != null && text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        private static string Strip(string text) => System.Text.RegularExpressions.Regex.Replace(text ?? "", "<[^>]*>", "");
        private static bool Success() => KanimStudio.Registration != null && KanimStudio.Registration.Success;
        private static string Status() => KanimStudio.Last ?? "<no status>";
        private static IDictionary Toggles() => Field<IDictionary>(PlanScreen.Instance, "allBuildingToggles");
        private static PlanBuildingToggle Toggle(string id) => Toggles().Contains(id) ? (PlanBuildingToggle)Toggles()[id] : null;
        private static int ToggleCount(string id) => Field<List<KeyValuePair<string, PlanBuildingToggle>>>(
            PlanScreen.Instance, "allBuildingTogglesByIndex").Count(p => p.Key == id);
        private static int CategoryCount(string id) => Field<IList>(PlanScreen.Instance, "toggleEntries").Cast<object>()
            .Sum(e => Field<List<BuildingDef>>(e, "buildingDefs").Count(d => d.PrefabID == id));
        private static int MenuCount(BuildMenu.DisplayInfo node, string id)
        {
            if (node.data is IList<BuildMenu.BuildingInfo> buildings) return buildings.Count(b => b.id == id);
            if (node.data is IList<BuildMenu.DisplayInfo> children) return children.Sum(c => MenuCount(c, id));
            return 0;
        }
        private BuildingComplete FindPlaced() => FindObjectsOfType<BuildingComplete>().FirstOrDefault(b => b.Def.PrefabID == id);
        private static void SetClone(string root, string name, string key, string value)
        {
            string path = Path.Combine(root, KanimClones.Dir, KanimClones.IdOf(name) + ".txt");
            var lines = File.ReadAllLines(path).Where(l => !l.TrimStart().StartsWith(key + "=", StringComparison.Ordinal)).ToList();
            lines.Add(key + "=" + value);
            File.WriteAllLines(path, lines);
        }
        private bool Check(string name, bool ok, string detail)
        {
            if (!ok) { Fail(name, detail); return false; }
            pass++;
            LiveLog.Write("KANIMREG " + name + " PASS " + detail.Replace('\n', ' ').Replace('\r', ' '));
            return true;
        }
        private void Fail(string name, string detail)
        {
            if (finished) return;
            fail++;
            LiveLog.Write("KANIMREG " + name + " FAIL " + detail.Replace('\n', ' ').Replace('\r', ' '));
            Finish();
        }
        private void Finish()
        {
            if (finished) return;
            finished = true;
            resumeAfterLoad = false;
            // Emit before cleanup: a failed rig must release its runner immediately.
            LiveLog.Write($"RIG-VERDICT rig=KANIMREG outcome={(fail == 0 && pass > 0 ? "PASS" : "FAIL")} pass={pass} fail={fail} simsec=0");
            SceneManager.sceneLoaded -= SceneLoaded;
            if (captured)
            {
                DebugHandler.InstantBuildMode = originalInstant;
                if (Game.Instance != null) Game.Instance.SandboxModeActive = originalSandbox;
            }
            if (!loading && !string.IsNullOrEmpty(oldSave)) SaveLoader.SetActiveSaveFilePath(oldSave);
            try { if (!loading) KanimStudioMenu.Close(); }
            catch (Exception e) { LiveLog.Write("KANIMREG cleanup editor: " + e.Message); }
            foreach (string name in names.Distinct())
            {
                try
                {
                    string why = KanimInstalled.Uninstall(KanimStudio.WorkRoot(name), KanimClones.IdOf(name));
                    LiveLog.Write("KANIMREG cleanup snapshot " + KanimClones.IdOf(name) + ": " + (why ?? "removed (or absent)"));
                    Remove(KanimStudio.ProjectFile(name));
                    Remove(KanimStudio.WorkRoot(name));
                    Remove(Path.Combine(KanimStudio.StudioDir(), "work-prev", name));
                    string deleted = Path.Combine(KanimStudio.StudioDir(), "deleted-projects");
                    if (Directory.Exists(deleted))
                        foreach (string path in Directory.GetDirectories(deleted, name + "-*")) Remove(path);
                }
                catch (Exception e) { LiveLog.Write("KANIMREG cleanup ERROR " + name + ": " + e.Message); }
            }
            foreach (string path in extraPaths) Remove(path);
            if (!string.IsNullOrEmpty(save) && Directory.Exists(Path.GetDirectoryName(save)))
                foreach (string path in Directory.GetFiles(Path.GetDirectoryName(save), Path.GetFileNameWithoutExtension(save) + ".*")) Remove(path);
        }
        private static void Remove(string path)
        {
            try
            {
                if (Directory.Exists(path)) { Directory.Delete(path, true); LiveLog.Write("KANIMREG cleanup removed " + path); }
                else if (File.Exists(path)) { File.Delete(path); LiveLog.Write("KANIMREG cleanup removed " + path); }
            }
            catch (Exception e) { LiveLog.Write("KANIMREG cleanup ERROR " + path + ": " + e.Message); }
        }
    }
}
