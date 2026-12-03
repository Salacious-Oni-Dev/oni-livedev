using System;
using System.Collections.Generic;
using System.Linq;
using ImGuiNET;
using UnityEngine;

namespace OniLiveDev
{
    /// <summary>
    /// Kanim inspector and scrubber: a DevTools panel, "LiveDev/Kanim Inspector". It pauses
    /// the selected object's anim, steps or slides it frame by frame, and lists every element of
    /// the shown frame with its symbol and decomposed transform.
    ///
    /// Klei's "Debuggers/Batched Anim" panel (DevToolBatchedAnimDebug) already shows the current
    /// anim, the frame index and each frame element's symbol, but it cannot pause, scrub or read a
    /// transform. This panel copies its selection pattern (SelectTool's selection, with a lock) and
    /// adds those three.
    ///
    /// Registration: the DevToolManager constructor lists every DevTool subclass by reflection, but
    /// it runs from Global's field initialiser, before KMod loads any mod. So a mod's DevTool is
    /// never listed by itself, and <see cref="Register"/> adds the menu entry directly.
    ///
    /// Pause and scrub follow the game's own meters (MeterController): the controller is put in
    /// PlayMode.Paused and moved with SetPositionPercent. That only wakes it for the updater, and
    /// the updater skips world anims while the game is paused (KBatchedAnimUpdater.LateUpdate runs
    /// its update list only for Time.deltaTime > 0), so each move also rebuilds the frame at once
    /// with UpdateAnim(0). Release puts the previous mode and elapsed time back.
    /// </summary>
    public sealed class KanimInspector : DevTool
    {
        public const string MenuPath = "LiveDev/Kanim Inspector";

        private GameObject selection;
        private bool lockSelection;
        private int sliderFrame;
        private int editElement;
        private string editStatus;
        private bool paintMode, paintRound, paintEraser, stroking, fillMode, fillContiguous = true, selectMode, rawView;
        private int paintSize = 1, fillTolerance, rawZoom = 4;
        private Vector4 paintColour = new Vector4(1f, 0f, 0f, 1f);
        private Vector2 selectFrom;
        private Vector2 lastWorld;
        private string palettePath = "";

        // Inputs for the studio (KanimStudio).
        private int studioMod, studioSide = KanimStudio.DefaultPageSide, studioW = 32, studioH = 32, studioFrame, studioCopyOf = -1,
                    studioSymbolFrame, studioElement, studioBankFrames = 1;
        private string studioName = "", studioBank = "idle", studioOpen = "", studioSymbol = "body", studioPng = "", studioNewBank = "";
        private bool studioTrim = true, studioInspect = true;

        public KanimInspector()
        {
            drawFlags = ImGuiWindowFlags.MenuBar;
            RequiresGameRunning = true;
            OnUninit += () => KanimScrub.Release();
        }

        /// <summary>Adds the menu entry. Safe to call more than once; false with no DevToolManager.</summary>
        public static bool Register()
        {
            DevToolManager manager = DevToolManager.Instance;
            if (manager == null)
                return false;
            if (registered)
                return true;
            manager.menuNodes.AddAction(MenuPath, () => Open());
            registered = true;
            return true;
        }

        private static bool registered;

        /// <summary>Set by KanimStudioMenu: the next draw opens the studio section.</summary>
        public static bool ExpandStudio;

        /// <summary>Set by KanimStudioMenu "Load project": the next draw opens the project list.</summary>
        public static bool ExpandLoad;
        private static bool studioModPicked;
        private static string studioWhy;  // null = not tried since the section opened; "" = open; else why not

        /// <summary>Opens the panel, as the menu entry does.</summary>
        public static KanimInspector Open()
        {
            var tool = new KanimInspector();
            DevToolManager.Instance.panels.AddPanelFor(tool);
            return tool;
        }

        protected override void RenderTo(DevPanel panel)
        {
            if (ImGui.BeginMenuBar())
            {
                ImGui.Checkbox("Lock selection", ref lockSelection);
                ImGui.EndMenuBar();
            }
            Studio();
            if (!lockSelection)
            {
                GameObject now = studioInspect && KanimStudio.Preview != null ? KanimStudio.Preview.gameObject : SelectTool.Instance?.selected?.gameObject;
                if (now != selection)
                {
                    // A hold on the new selection stays (the panel's first frame, or a hold made
                    // before it opened); one on another object is let go.
                    if (!KanimScrub.Holds(now != null ? now.GetComponent<KBatchedAnimController>() : null))
                        KanimScrub.Release();
                    selection = now;
                }
            }
            KanimScrub.Follow();
            if (selection == null)
            {
                ImGui.Text("No selection.");
                return;
            }
            KBatchedAnimController controller = selection.GetComponent<KBatchedAnimController>();
            if (controller == null || controller.CurrentAnim == null)
            {
                ImGui.Text("No anim controller, or no anim playing.");
                return;
            }

            KAnim.Anim anim = controller.CurrentAnim;
            bool held = KanimScrub.Holds(controller);
            ImGui.Text($"{controller.AnimFiles?[0]?.name}  anim \"{anim.name}\"  {anim.numFrames} frame(s) at {anim.frameRate:F1} fps  mode {controller.PlayMode}");
            ImGui.Text($"Frame {controller.GetCurrentFrameIndex() - anim.firstFrameIdx} of {anim.numFrames} (absolute {controller.GetCurrentFrameIndex()})");

            if (!held)
            {
                if (KanimScrub.Ended != null)
                    ImGui.Text("Hold ended: " + KanimScrub.Ended);
                if (ImGui.Button("Pause"))
                    KanimScrub.Hold(controller);
            }
            else
            {
                if (ImGui.Button("Resume"))
                    KanimScrub.Release();
                ImGui.SameLine();
                if (ImGui.Button("-1"))
                    KanimScrub.Step(-1);
                ImGui.SameLine();
                if (ImGui.Button("+1"))
                    KanimScrub.Step(1);
                sliderFrame = KanimScrub.Frame;
                if (ImGui.SliderInt("Frame", ref sliderFrame, 0, Math.Max(0, anim.numFrames - 1)))
                    KanimScrub.SetFrame(sliderFrame);

                // move one element of the held frame; each press saves the kanim and reloads it.
                ImGui.InputInt("Element", ref editElement);
                foreach (var (label, dx, dy) in new[] { ("x-1", -1f, 0f), ("x+1", 1f, 0f), ("y-1", 0f, -1f), ("y+1", 0f, 1f) })
                {
                    ImGui.SameLine();
                    if (ImGui.Button(label))
                        editStatus = KanimEdit.Nudge(controller, editElement, dx, dy) ?? "saved and reloaded";
                }
                ImGui.Text($"Bank rate {anim.frameRate:F1} fps:");
                foreach (var (label, d) in new[] { ("rate-1", -1f), ("rate+1", 1f) })
                {
                    ImGui.SameLine();
                    if (ImGui.Button(label))
                        editStatus = KanimEdit.SetBankRate(controller, KanimEdit.GetBankRate(controller) + d) ?? "saved and reloaded";
                }
                ImGui.SameLine();
                if (ImGui.Button("frame earlier"))
                    editStatus = KanimEdit.MoveFrame(controller, KanimScrub.Frame, KanimScrub.Frame - 1) ?? "saved and reloaded";
                ImGui.SameLine();
                if (ImGui.Button("frame later"))
                    editStatus = KanimEdit.MoveFrame(controller, KanimScrub.Frame, KanimScrub.Frame + 1) ?? "saved and reloaded";
                if (ImGui.Button("duplicate frame"))
                    editStatus = KanimEdit.DuplicateFrame(controller, KanimScrub.Frame) ?? "saved and reloaded";
                ImGui.SameLine();
                if (ImGui.Button("add empty frame after"))
                    editStatus = KanimEdit.AddFrame(controller, KanimScrub.Frame + 1) ?? "saved and reloaded";
                ImGui.SameLine();
                if (ImGui.Button("remove frame"))
                    editStatus = KanimEdit.RemoveFrame(controller, KanimScrub.Frame) ?? "saved and reloaded";
                ImGui.Text("Pivot of that element's symbol frame:");
                foreach (var (label, dx, dy) in new[] { ("px-1", -1f, 0f), ("px+1", 1f, 0f), ("py-1", 0f, -1f), ("py+1", 0f, 1f) })
                {
                    ImGui.SameLine();
                    if (ImGui.Button(label))
                        editStatus = KanimEdit.NudgePivot(controller, editElement, dx, dy) ?? "saved and reloaded";
                }
                if (ImGui.Button("next symbol"))
                    editStatus = KanimEdit.NextSymbol(controller, editElement) ?? "saved and reloaded";
                ImGui.SameLine();
                if (ImGui.Button("draw earlier"))
                    editStatus = KanimEdit.MoveElement(controller, editElement, editElement - 1) ?? "saved and reloaded";
                ImGui.SameLine();
                if (ImGui.Button("draw later"))
                    editStatus = KanimEdit.MoveElement(controller, editElement, editElement + 1) ?? "saved and reloaded";
                ImGui.SameLine();
                foreach (var (label, d) in new[] { ("alpha-0.1", -0.1f), ("alpha+0.1", 0.1f) })
                {
                    if (ImGui.Button(label) && KanimEdit.TryGetElementAlpha(controller, editElement, out float alpha))
                        editStatus = KanimEdit.SetElementAlpha(controller, editElement, Mathf.Clamp01(alpha + d)) ?? "saved and reloaded";
                    ImGui.SameLine();
                }
                foreach (KAnim.SymbolFlags flag in new[] { KAnim.SymbolFlags.FG, KAnim.SymbolFlags.Bloom, KAnim.SymbolFlags.OnLight })
                {
                    if (ImGui.Button("symbol " + flag) && KanimEdit.TryGetSymbolFlags(controller, editElement, out int flags))
                        editStatus = KanimEdit.SetSymbolFlags(controller, editElement, flags ^ (int)flag) ?? "saved and reloaded";
                    ImGui.SameLine();
                }
                if (ImGui.Button("head layer on/off") && KanimEdit.TryGetElementLayer(controller, editElement, out int layer) && KanimEdit.TryGetElementSymbol(controller, editElement, out int symbol, out _))
                {
                    int head = new KAnimHashedString("head_anim").HashValue;
                    editStatus = KanimEdit.SetElementLayer(controller, editElement, layer == head ? symbol : head) ?? "saved and reloaded";
                }
                ImGui.SameLine();
                if (ImGui.Button("copy bank"))
                    editStatus = KanimEdit.CopyBank(controller, anim.name + "_copy") ?? $"saved and reloaded: {anim.name}_copy";
                ImGui.SameLine();
                if (ImGui.Button($"remove {anim.name}_copy"))
                    editStatus = KanimEdit.RemoveBank(controller, anim.name + "_copy") ?? "saved and reloaded";
                // kanim2: the edits above are file steps of KanimStudio.History (a kanim2 file's text, or a studio
                // project's files); undo / redo put the bytes back and reload, newer paint strokes first as in the studio.
                // Ctrl+Z / Ctrl+Y act while this window has focus and no text field is typing.
                bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
                bool keys = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && !ImGui.GetIO().WantTextInput && ctrl;
                if (ImGui.Button($"undo edit ({KanimStudio.History.UndoSteps})") || (keys && Input.GetKeyDown(KeyCode.Z)))
                    editStatus = KanimStudio.History.UndoOne() ?? "undone";
                ImGui.SameLine();
                if (ImGui.Button($"redo edit ({KanimStudio.History.RedoSteps})") || (keys && Input.GetKeyDown(KeyCode.Y)))
                    editStatus = KanimStudio.History.RedoOne() ?? "redone";
                if (editStatus != null)
                    ImGui.Text(editStatus);
                Paint(controller);
            }

            ImGui.Separator();
            List<string> rows = KanimScrub.Readout(controller);
            ImGui.BeginChild("Elements", new Vector2(0f, 0f), border: true, ImGuiWindowFlags.None);
            foreach (string row in rows)
                ImGui.Text(row);
            ImGui.Separator();
            ImGui.Text("Build: each element's symbol frame as build.bytes stores it");
            foreach (string row in KanimScrub.BuildReadout(controller))
                ImGui.Text(row);
            ImGui.EndChild();
        }

        /// <summary>paints the target element's symbol frame. Shift + left mouse over the building paints
        /// (one undo step per drag; a fill acts once per press); the panel's own clicks never paint. Lock the selection first, since the
        /// same click also reaches the game's select tool.</summary>
        /// <summary>make a kanim from nothing (KanimStudio). Each button is one studio action: read the
        /// folder, change, write the triplet, reload.</summary>
        private void Studio()
        {
            if (ExpandStudio) { ImGui.SetNextItemOpen(true); ExpandStudio = false; }  // KanimStudioMenu opens it expanded
            if (!ImGui.CollapsingHeader("Kanim Studio (L5): make a kanim"))
            {
                studioWhy = null;
                return;
            }
            if (!KanimStudioMenu.InStudio)
            {
                // Opening the studio over a live game: save, pause, hide the world (KanimStudioMenu.EnterFromGame).
                if (studioWhy == null) studioWhy = KanimStudioMenu.EnterFromGame() ?? "";
                if (studioWhy.Length > 0)
                {
                    ImGui.TextWrapped("Studio not opened: " + studioWhy);
                    if (ImGui.Button("try again")) studioWhy = null;
                    return;
                }
            }
            if (KanimStudioMenu.InStudio && ImGui.Button(KanimStudioMenu.FromGame ? "close studio (back to the game)" : "close studio (back to the main menu)"))
            {
                KanimStudioMenu.Close();
                studioWhy = null;
                return;
            }
            if (KanimStudio.Name == null)
            {
                // Load project: the kanims of the target mod (LiveDev config kanim_target_mod), or of
                // every dev/local mod when unset. A pick opens the kanim and shows it on the canvas.
                if (ExpandLoad) { ImGui.SetNextItemOpen(true); ExpandLoad = false; }
                if (ImGui.TreeNode("Load project"))
                {
                    List<KanimStudio.Project> projects = KanimStudio.Projects();
                    if (projects.Count == 0)
                        ImGui.Text("No kanim project (anim/assets/<name>/<name>_build.bytes) in " + (KanimStudio.TargetMod()?.title ?? "any dev or local mod") + ".");
                    for (int i = 0; i < projects.Count; i++)
                    {
                        KanimStudio.Project p = projects[i];
                        if (ImGui.Selectable($"{p.Mod} / {p.Name}{(p.Keys ? "  (keys)" : "")}##proj{i}")
                            && KanimStudio.Open(p.Name) == null)
                            KanimStudio.ShowPreview();
                    }
                    ImGui.TreePop();
                }
                List<KMod.Mod> mods = KanimStudio.Mods();
                if (mods.Count == 0)
                    ImGui.Text("No active dev or local mod to make a kanim in.");
                else
                {
                    if (!studioModPicked)
                    {
                        studioModPicked = true;
                        KMod.Mod target = KanimStudio.TargetMod();
                        int t = target != null ? mods.IndexOf(target) : -1;
                        if (t >= 0) studioMod = t;
                    }
                    studioMod = Math.Max(0, Math.Min(studioMod, mods.Count - 1));
                    if (ImGui.BeginCombo("Mod", mods[studioMod].title))
                    {
                        for (int i = 0; i < mods.Count; i++)
                            if (ImGui.Selectable(mods[i].title + "##" + i, i == studioMod)) studioMod = i;
                        ImGui.EndCombo();
                    }
                    ImGui.InputText("Name (a-z 0-9 _)", ref studioName, 48);
                    ImGui.InputText("First bank", ref studioBank, 64);
                    ImGui.InputInt("Page side (px)", ref studioSide);
                    if (ImGui.Button("create kanim"))
                        KanimStudio.Create(mods[studioMod].ContentPath, studioName, studioBank, studioSide);
                }
                ImGui.InputText("Existing mod kanim", ref studioOpen, 64);
                ImGui.SameLine();
                if (ImGui.Button("open"))
                    KanimStudio.Open(studioOpen);
                if (KanimStudio.Last != null) ImGui.TextWrapped(KanimStudio.Last);
                return;
            }

            ImGui.Text($"{KanimStudio.Name}  in {KanimStudio.Folder}");
            if (ImGui.Button("preview at camera")) KanimStudio.ShowPreview();
            ImGui.SameLine();
            ImGui.Checkbox("inspect the preview", ref studioInspect);
            if (KanimPaint.Unsaved) ImGui.TextColored(new Vector4(1f, 0.6f, 0.2f, 1f), "Unsaved paint: save or undo it before a studio action.");
            if (!KanimStudio.Describe(out var banks, out var symbols))
            {
                ImGui.Text("The folder does not read as a kanim: " + KanimStudio.Last);
                return;
            }
            if (KanimStudio.PreviewBank == null || !banks.Any(b => b.bank == KanimStudio.PreviewBank))
                KanimStudio.PreviewBank = banks[0].bank;
            int bankFrames = banks.First(b => b.bank == KanimStudio.PreviewBank).frames;
            if (KanimStudio.Preview != null && KanimScrub.Holds(KanimStudio.Preview))
                studioFrame = KanimScrub.Frame;
            studioFrame = Math.Max(0, Math.Min(studioFrame, bankFrames - 1));

            ImGui.Separator();
            ImGui.Text("Symbols");
            ImGui.Text(symbols.Count == 0 ? "(none yet)" : string.Join("  ", symbols.Select(x => $"{x.symbol}[{x.frames}]")));
            ImGui.InputText("Symbol", ref studioSymbol, 64);
            ImGui.InputInt("Width (px)", ref studioW);
            ImGui.InputInt("Height (px)", ref studioH);
            ImGui.InputText("PNG (empty = blank)", ref studioPng, 512);
            ImGui.Checkbox("trim transparent edges", ref studioTrim);
            if (ImGui.Button("add symbol")) KanimStudio.AddSymbol(studioSymbol, studioW, studioH, studioPng, studioTrim);
            ImGui.SameLine();
            if (ImGui.Button("add frame to symbol")) KanimStudio.AddSymbolFrame(studioSymbol, studioW, studioH, studioPng, studioTrim);
            ImGui.SameLine();
            if (ImGui.Button("remove symbol")) KanimStudio.RemoveSymbol(studioSymbol);

            ImGui.Separator();
            ImGui.Text("Banks");
            if (ImGui.BeginCombo("Bank", KanimStudio.PreviewBank))
            {
                foreach (var b in banks)
                    if (ImGui.Selectable($"{b.bank} ({b.frames} frames)", b.bank == KanimStudio.PreviewBank))
                    {
                        KanimStudio.PreviewBank = b.bank;
                        KanimScrub.Release();
                        KanimStudio.Preview?.Play(b.bank, KAnim.PlayMode.Loop);
                    }
                ImGui.EndCombo();
            }
            ImGui.InputText("New bank", ref studioNewBank, 64);
            ImGui.InputInt("Frames", ref studioBankFrames);
            if (ImGui.Button("new bank")) KanimStudio.NewBank(studioNewBank, studioBankFrames);
            ImGui.SameLine();
            if (ImGui.Button($"remove {KanimStudio.PreviewBank}")) KanimStudio.RemoveBank(KanimStudio.PreviewBank);

            ImGui.Separator();
            ImGui.Text($"Frame {studioFrame} of {bankFrames} (follows the held frame)");
            ImGui.InputInt("Frame", ref studioFrame);
            ImGui.InputInt("Copy of (-1 = empty)", ref studioCopyOf);
            if (ImGui.Button("insert frame here")) KanimStudio.InsertFrame(KanimStudio.PreviewBank, studioFrame, studioCopyOf);
            ImGui.SameLine();
            if (ImGui.Button("insert frame after")) KanimStudio.InsertFrame(KanimStudio.PreviewBank, studioFrame + 1, studioCopyOf);
            ImGui.SameLine();
            if (ImGui.Button("remove frame")) KanimStudio.RemoveFrame(KanimStudio.PreviewBank, studioFrame);

            ImGui.Separator();
            ImGui.Text("Elements of this frame");
            ImGui.InputInt("Symbol frame", ref studioSymbolFrame);
            if (ImGui.Button($"add {studioSymbol} on top")) KanimStudio.AddElement(KanimStudio.PreviewBank, studioFrame, studioSymbol, studioSymbolFrame);
            ImGui.InputInt("Element", ref studioElement);
            ImGui.SameLine();
            if (ImGui.Button("remove element")) KanimStudio.RemoveElement(KanimStudio.PreviewBank, studioFrame, studioElement);
            ImGui.Text("Move, turn, pivot, alpha, layer and draw order: hold the preview and use the edits below.");

            ImGui.Separator();
            ImGui.Text("Keys");
            List<int> keys = KanimStudio.KeysOf(KanimStudio.PreviewBank);
            ImGui.Text(keys.Count == 0 ? "no keys in this bank" : "keys: " + string.Join(", ", keys));
            if (ImGui.Button(keys.Contains(studioFrame) ? $"unmark frame {studioFrame}" : $"mark frame {studioFrame} as a key"))
                KanimStudio.ToggleKey(KanimStudio.PreviewBank, studioFrame);
            ImGui.SameLine();
            if (ImGui.Button("bake between keys")) KanimStudio.Bake(KanimStudio.PreviewBank);

            ImGui.Separator();
            ImGui.Text("On a real building (dev only, until the next launch; a save does not keep it):");
            GameObject picked = SelectTool.Instance?.selected?.gameObject;
            if (picked == null || picked.GetComponent<Building>() == null)
                ImGui.Text("Select a building in the world.");
            else if (KanimStudio.OverrideOf(picked) == null)
            {
                if (ImGui.Button($"show {KanimStudio.Name} on {picked.name}")) KanimStudio.OverrideBuilding(picked);
            }
            else if (ImGui.Button($"give {picked.name} its own anim back")) KanimStudio.RestoreBuilding(picked);
            if (KanimStudio.Overrides > 0)
            {
                ImGui.SameLine();
                if (ImGui.Button($"restore all ({KanimStudio.Overrides})")) KanimStudio.RestoreAll();
            }

            if (KanimStudio.Last != null) ImGui.TextWrapped(KanimStudio.Last);
            if (ImGui.Button("close studio kanim")) KanimStudio.Close();
            ImGui.Separator();
        }

        private void Paint(KBatchedAnimController controller)
        {
            ImGui.Separator();
            ImGui.Checkbox("Paint (Shift + left mouse)", ref paintMode);
            if (!paintMode)
            {
                stroking = false;
                return;
            }
            KanimPaint.Target t = KanimPaint.Current;
            if (ImGui.Button("target this element") || t == null || t.Controller != controller || t.Anim != controller.CurrentAnim || t.Element != editElement)
            {
                string why = KanimPaint.Begin(controller, editElement);
                if (why != null)
                {
                    ImGui.Text("Cannot paint: " + why);
                    return;
                }
                t = KanimPaint.Current;
            }
            ImGui.Text($"page {t.PageIndex} {t.Page.width}x{t.Page.height}, rect ({t.Rect.x},{t.Rect.y},{t.Rect.width},{t.Rect.height})");
            ImGui.Checkbox("Raw view", ref rawView);
            if (rawView)
            {
                // The texels as the page stores them, unlit, with the selection outlined; image rows run down from the rect's top row.
                ImGui.SameLine();
                ImGui.SliderInt("Zoom", ref rawZoom, 1, 16);
                KanimPaint.RawUv(t, t.Rect, out Vector2 uv0, out Vector2 uv1);
                ImGui.Image(ImGuiEx.GetTextureId(t.Page), new Vector2(t.Rect.width * rawZoom, t.Rect.height * rawZoom), uv0, uv1);
                if (KanimPaint.Selection is RectInt s)
                {
                    Vector2 o = ImGui.GetItemRectMin();
                    var a = o + new Vector2((s.xMin - t.Rect.xMin) * rawZoom, (t.Rect.yMax - s.yMax) * rawZoom);
                    var b = o + new Vector2((s.xMax - t.Rect.xMin) * rawZoom, (t.Rect.yMax - s.yMin) * rawZoom);
                    ImGui.GetWindowDrawList().AddRect(a, b, 0xff00ffff);
                }
            }
            ImGui.ColorEdit4("Colour", ref paintColour);
            ImGui.SliderInt("Size", ref paintSize, 1, 8);
            ImGui.Checkbox("Round", ref paintRound);
            ImGui.SameLine();
            ImGui.Checkbox("Eraser", ref paintEraser);
            ImGui.Checkbox("Fill instead of brush", ref fillMode);
            ImGui.SameLine();
            ImGui.Text("Ctrl + Shift + click picks a colour");
            if (fillMode)
            {
                ImGui.SameLine();
                ImGui.Checkbox("Contiguous", ref fillContiguous);
                ImGui.SliderInt("Tolerance", ref fillTolerance, 0, 255);
            }
            ImGui.Checkbox("Select rectangle (Shift + drag)", ref selectMode);
            ImGui.SameLine();
            RectInt? sel = KanimPaint.Selection;
            ImGui.Text(sel == null ? "selection: whole rect" : $"selection ({sel.Value.x},{sel.Value.y},{sel.Value.width},{sel.Value.height})");
            if (sel != null)
            {
                ImGui.SameLine();
                if (ImGui.Button("clear selection"))
                    KanimPaint.ClearSelection();
            }
            if (ImGui.Button("palette from page"))
            {
                KanimPaint.Palette.Clear();
                KanimPaint.Palette.AddRange(KanimPaint.PagePalette());
            }
            ImGui.SameLine();
            ImGui.InputText(".gpl/.hex", ref palettePath, 512);
            ImGui.SameLine();
            if (ImGui.Button("import"))
            {
                string why = KanimPaint.ReadPalette(palettePath, out List<Color32> read);
                if (why == null)
                {
                    KanimPaint.Palette.Clear();
                    KanimPaint.Palette.AddRange(read);
                }
                editStatus = why ?? $"palette: {read.Count} colours";
            }
            for (int i = 0; i < KanimPaint.Palette.Count; i++)
            {
                Color32 p = KanimPaint.Palette[i];
                if (i % 16 != 0) ImGui.SameLine();
                if (ImGui.ColorButton($"swatch{i}", new Vector4(p.r / 255f, p.g / 255f, p.b / 255f, p.a / 255f)))
                {
                    paintColour = new Vector4(p.r / 255f, p.g / 255f, p.b / 255f, p.a / 255f);
                    paintEraser = false;
                }
            }
            if (ImGui.Button($"undo ({KanimPaint.UndoCount})"))
                KanimPaint.Undo();
            ImGui.SameLine();
            if (ImGui.Button($"redo ({KanimPaint.RedoCount})"))
                KanimPaint.Redo();
            ImGui.SameLine();
            if (ImGui.Button("save png"))
                editStatus = KanimPaint.Save() ?? "painted page saved and reloaded";

            bool down = Input.GetMouseButton(0) && (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift));
            if (!down || ImGui.GetIO().WantCaptureMouse || Camera.main == null)
            {
                stroking = false;
                return;
            }
            Vector3 w = Camera.main.ScreenToWorldPoint(Input.mousePosition);
            var world = new Vector2(w.x, w.y);
            if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl))
            {
                if (!stroking && KanimPaint.Pick(world, out Color32 picked))
                {
                    paintColour = new Vector4(picked.r / 255f, picked.g / 255f, picked.b / 255f, picked.a / 255f);
                    paintEraser = false;
                }
                stroking = true;
                return;
            }
            if (selectMode)
            {
                if (!stroking)
                    selectFrom = world;
                KanimPaint.Select(selectFrom, world);
                stroking = true;
                return;
            }
            Color32 colour = paintEraser ? new Color32(0, 0, 0, 0) : (Color32)new Color(paintColour.x, paintColour.y, paintColour.z, paintColour.w);
            if (fillMode)
            {
                if (!stroking)
                    KanimPaint.Fill(world, colour, fillTolerance, fillContiguous);
            }
            else
                KanimPaint.Stroke(stroking ? lastWorld : world, world, colour, paintSize, paintRound, append: stroking);
            lastWorld = world;
            stroking = true;
        }
    }

    /// <summary>
    /// The scrubber's state, apart from the panel so a run can drive it with no ImGui frame. At
    /// most one controller is held at a time.
    /// </summary>
    public static class KanimScrub
    {
        private static KBatchedAnimController held;
        private static KAnim.Anim heldAnim;
        private static KAnim.PlayMode heldMode;
        private static float heldElapsed;

        /// <summary>The held controller's frame within its anim, or -1 with none held.</summary>
        public static int Frame { get; private set; } = -1;

        /// <summary>Why the last hold ended without a Release, or null.</summary>
        public static string Ended { get; private set; }

        /// <summary>Ends the hold if the game has played another anim on the held controller (a
        /// building's state machine does this whenever its state changes). The new anim's mode is
        /// the game's, so nothing is put back.</summary>
        public static void Follow()
        {
            if (held == null || held.CurrentAnim == heldAnim)
                return;
            Ended = $"the game played \"{held.CurrentAnim?.name}\"";
            LiveLog.Write("kanim: hold ended, " + Ended);
            held = null;
            heldAnim = null;
            Frame = -1;
        }

        public static bool Holds(KBatchedAnimController controller)
        {
            return held != null && held == controller;
        }

        /// <summary>Pauses the controller at the frame it shows. Releases any other one first.</summary>
        public static void Hold(KBatchedAnimController controller)
        {
            if (controller == null || controller.CurrentAnim == null)
                return;
            if (held != controller)
                Release();
            held = controller;
            heldAnim = controller.CurrentAnim;
            Ended = null;
            heldMode = controller.PlayMode;
            heldElapsed = controller.GetElapsedTime();
            controller.PlayMode = KAnim.PlayMode.Paused;
            Frame = Mathf.Clamp(controller.GetCurrentFrameIndex() - controller.CurrentAnim.firstFrameIdx, 0,
                Math.Max(0, controller.CurrentAnim.numFrames - 1));
            // Pin the elapsed time to the middle of that frame, so the held frame cannot tick over.
            controller.SetPositionPercent((Frame + 0.5f) / Math.Max(1, controller.CurrentAnim.numFrames));
            controller.UpdateAnim(0f);
        }

        /// <summary>Moves the held controller by <paramref name="delta"/> frames, wrapping in the anim.</summary>
        public static void Step(int delta)
        {
            Follow();
            if (held == null || held.CurrentAnim == null)
                return;
            int n = Math.Max(1, held.CurrentAnim.numFrames);
            SetFrame(((Frame + delta) % n + n) % n);
        }

        /// <summary>Shows frame <paramref name="frame"/> of the held anim (the middle of that frame's time slot).</summary>
        public static void SetFrame(int frame)
        {
            Follow();
            if (held == null || held.CurrentAnim == null)
                return;
            int n = Math.Max(1, held.CurrentAnim.numFrames);
            Frame = Mathf.Clamp(frame, 0, n - 1);
            held.SetPositionPercent((Frame + 0.5f) / n);
            held.UpdateAnim(0f);
        }

        /// <summary>After a reload swapped the held controller's kanim (an edit): keep holding it,
        /// on <paramref name="frame"/> of the same-named anim, with the mode to restore unchanged.</summary>
        public static void Rebind(KBatchedAnimController controller, int frame)
        {
            if (held == null || held != controller)
                return;
            if (controller.CurrentAnim == null)
            {
                Ended = "the reloaded kanim has no anim of that name";
                held = null;
                heldAnim = null;
                Frame = -1;
                return;
            }
            heldAnim = controller.CurrentAnim;
            controller.PlayMode = KAnim.PlayMode.Paused;
            SetFrame(frame);
        }

        /// <summary>Puts the held controller's mode and elapsed time back. No-op with none held.</summary>
        public static void Release()
        {
            Follow();
            KBatchedAnimController c = held;
            held = null;
            heldAnim = null;
            Frame = -1;
            if (c == null || c.CurrentAnim == null)
                return;
            c.PlayMode = heldMode;
            int n = c.CurrentAnim.numFrames;
            if (n > 1)
            {
                // SetPositionPercent wakes a suspended controller only when the frame changes, so
                // move it one frame off, then put the elapsed time back exactly.
                int now = c.GetCurrentFrameIndex() - c.CurrentAnim.firstFrameIdx;
                c.SetPositionPercent((((now + 1) % n) + 0.5f) / n);
            }
            c.SetElapsedTime(heldElapsed);
            c.UpdateAnim(0f);
        }

        /// <summary>The build side of element <paramref name="element"/> of the shown frame: its symbol
        /// frame's pivot (x, y, width, height) and UV rectangle (x1, y1, x2, y2), in build.bytes terms.
        /// KGlobalAnimParser.ParseBuildData turns the pivot into bboxMin/Max (centre -/+ half size) and
        /// flips the UVs' y (1 - y); this undoes both, so the values match the file.</summary>
        public static bool TryGetBuildFrame(KBatchedAnimController controller, int element, out KAnimHashedString symbol, out int symbolFrame, out Vector4 pivot, out Vector4 uv)
        {
            symbol = default;
            symbolFrame = -1;
            pivot = uv = default;
            KBatchGroupData data = controller != null ? KAnimBatchManager.Instance().GetBatchGroupData(controller.batchGroupID) : null;
            if (data == null || !data.TryGetFrame(controller.GetCurrentFrameIndex(), out KAnim.Anim.Frame frame))
                return false;
            if (element < 0 || element >= frame.numElements)
                return false;
            KAnim.Anim.FrameElement e = data.GetFrameElement(frame.firstElementIdx + element);
            KAnim.Build.Symbol sym = data.GetSymbol(e.symbol);
            if (sym?.frameLookup == null)
                return false;
            int idx = sym.GetFrameIdx(e.frame);
            if (idx < 0)
                return false;
            KAnim.Build.SymbolFrameInstance f = data.GetSymbolFrameInstance(idx);
            if (f.symbolIdx < 0)
                return false;
            symbol = e.symbol;
            symbolFrame = f.sourceFrameNum;
            Vector2 centre = (f.bboxMin + f.bboxMax) * 0.5f, size = f.bboxMax - f.bboxMin;
            pivot = new Vector4(centre.x, centre.y, size.x, size.y);
            uv = new Vector4(f.uvMin.x, 1f - f.uvMin.y, f.uvMax.x, 1f - f.uvMax.y);
            return true;
        }

        /// <summary>One row per element of the shown frame: the build side, from <see cref="TryGetBuildFrame"/>.</summary>
        public static List<string> BuildReadout(KBatchedAnimController controller)
        {
            var rows = new List<string>();
            KBatchGroupData data = controller != null ? KAnimBatchManager.Instance().GetBatchGroupData(controller.batchGroupID) : null;
            if (data == null || !data.TryGetFrame(controller.GetCurrentFrameIndex(), out KAnim.Anim.Frame frame))
            {
                rows.Add("no frame data");
                return rows;
            }
            for (int k = 0; k < frame.numElements; k++)
                rows.Add(TryGetBuildFrame(controller, k, out KAnimHashedString s, out int sf, out Vector4 p, out Vector4 u)
                    ? $"[{k}] {s} frame {sf} pivot=({p.x:F1},{p.y:F1}) size=({p.z:F1},{p.w:F1}) uv=({u.x:F4},{u.y:F4})-({u.z:F4},{u.w:F4})"
                    : $"[{k}] no symbol frame in the build");
            return rows;
        }

        /// <summary>One row per element of the frame the controller shows: symbol, symbol frame, alpha
        /// and the element's transform as position, angle, scale and the skew left over.</summary>
        public static List<string> Readout(KBatchedAnimController controller)
        {
            var rows = new List<string>();
            KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(controller.batchGroupID);
            if (data == null || !data.TryGetFrame(controller.GetCurrentFrameIndex(), out KAnim.Anim.Frame frame))
            {
                rows.Add("no frame data");
                return rows;
            }
            for (int k = 0; k < frame.numElements; k++)
            {
                KAnim.Anim.FrameElement e = data.GetFrameElement(frame.firstElementIdx + k);
                Matrix2x3 m = e.transform;
                float sx = Mathf.Sqrt(m.m00 * m.m00 + m.m10 * m.m10);
                float angle = Mathf.Atan2(m.m10, m.m00) * Mathf.Rad2Deg;
                float det = m.m00 * m.m11 - m.m01 * m.m10;
                float sy = sx > 1e-6f ? det / sx : 0f;
                float skew = sx > 1e-6f ? (m.m00 * m.m01 + m.m10 * m.m11) / (sx * sx) : 0f;
                rows.Add($"[{k}] {e.symbol} #{e.frame} a={e.multAlpha:F2} pos=({m.m02:F1},{m.m12:F1}) angle={angle:F1} scale=({sx:F3},{sy:F3}) skew={skew:F3}");
            }
            return rows;
        }
    }
}
