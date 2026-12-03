using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using OniFramework.Studio;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace OniLiveDev
{
    /// <summary>
    /// The Kanim Studio editor screen. Look, layout and shortcuts are PaintTool SAI 1.x classic: menu bar, tool bar, NAVIGATOR + LAYER and
    /// COLOUR + TOOLS + BRUSH docked left, the desk and paper, the kanim TIMELINE + PROPERTIES below, tab + status bar.
    /// <para>No world is needed: KAnimBatchManager is global (Global) and the main menu renders it every frame
    /// (FrontEndManager), so a UI-material controller draws through KBatchedAnimCanvasRenderer
    /// (KBatchedAnimController), the way MannequinUIPortrait does (MannequinUIPortrait). Reloads
    /// reach it through KanimReloader's sweep of every KBatchedAnimController (KanimReloader).</para>
    /// <para>View: mouse wheel zooms; Space + drag or the middle mouse button pans; H flips; Delete / End rotate 90 degrees (SAI keys, Keys table);
    /// Esc resets the view. Ctrl+S saves paint strokes; Ctrl+Z / Ctrl+Y undo and redo them.</para>
    /// </summary>
    internal sealed partial class KanimStudioScreen : KScreen
    {
        public static KanimStudioScreen Instance { get; private set; }

        /// <summary>The main menu's button prefab and style (MainMenu.MakeButton, MainMenu), cached by
        /// KanimStudioMenu's menu postfix. Null (or destroyed) = plain Unity buttons.</summary>
        public static KButton ButtonPrefab;
        public static ColorStyleSetting ButtonStyle;

        private static readonly Color Bg = new Color(0.10f, 0.11f, 0.13f, 1f);
        private static readonly Color Bar = new Color(0.20f, 0.17f, 0.25f, 1f);
        private static readonly Color Panel = new Color(0.16f, 0.17f, 0.20f, 1f);
        private static readonly Color Head = new Color(0.22f, 0.23f, 0.27f, 1f);
        private static readonly Color Paper = new Color(0.28f, 0.29f, 0.32f, 1f);

        private const float BarH = 34f, SideW = 230f, TimelineH = 130f, PanelHead = 22f;
        private const float BaseSize = 100f;   // the preview rect side at zoom 1 (animOverrideSize, like the mannequin's)

        private GameObject root;
        private RectTransform centre, kanimRt;
        private KBatchedAnimController kanim;
        private TextMeshProUGUI titleText, statusText, hintText, viewText;
        private GameObject popup;
        private TMP_InputField nameField;
        private float zoom = 2f, rotation;
        private Vector2 pan;
        private bool flip;

        /// <summary>Opens the screen (or brings the open one forward). <paramref name="ask"/>: "new" opens the New
        /// project popup, "load" the project list, null neither.</summary>
        public static KanimStudioScreen Show(string ask)
        {
            // Pause menu > Back to Kanim Studio shows the screen File > Back to game hid (KanimStudioMenu.Pause).
            if (Instance != null && Instance.root != null && !Instance.root.activeSelf)
            {
                Instance.root.SetActive(true);
                LiveLog.Write("LIVEDEV-STUDIO-SCREEN shown again (project " + (KanimStudio.Name ?? "none") + ")");
            }
            else if (Instance == null && KanimStudioMenu.Pause.Hidden)
            {
                // The hidden screen went with its scene (quit to the main menu): the project's files stay on disk.
                KanimStudio.Close();
                LiveLog.Write("studio: the hidden studio went with the game scene; the project is closed (its files are kept)");
            }
            KanimStudioMenu.Pause.Hidden = false;
            if (Instance == null)
            {
                var root = new GameObject("OniLiveDev.KanimStudio", typeof(RectTransform));
                var canvas = root.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 30000;
                root.AddComponent<CanvasScaler>().uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
                root.AddComponent<GraphicRaycaster>();
                RectTransform shell = Box(root.transform, "screen", Bg, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                shell.gameObject.SetActive(false);
                var screen = shell.gameObject.AddComponent<KanimStudioScreen>();
                screen.root = root;
                Instance = screen;
                screen.Build(shell);
                screen.Activate();
                LiveLog.Write($"LIVEDEV-STUDIO-SCREEN open ({Screen.width}x{Screen.height}, button prefab {(ButtonPrefab != null)})");
            }
            if (ask == "new") Instance.AskNew();
            else if (ask == "load") Instance.AskLoad();
            Instance.Refresh();
            return Instance;
        }

        public override float GetSortKey() => 99f;
        public override bool IsModal() => true;

        /// <summary>Every key stops here: the world (when there is one) never sees studio input.</summary>
        public override void OnKeyDown(KButtonEvent e)
        {
            base.OnKeyDown(e);
            e.Consumed = true;
        }

        public override void OnKeyUp(KButtonEvent e)
        {
            base.OnKeyUp(e);
            e.Consumed = true;
        }

        protected override void OnDeactivate()
        {
            if (Instance == this) Instance = null;
            Sai.FpsCounter(true);
            if (root != null) Destroy(root);
            base.OnDeactivate();
        }

        // ------------------------------------------------------------ layout

        /// <summary>The PaintTool SAI 1 classic shell.</summary>
        private void Build(RectTransform shell)
        {
            Sai.Shell(this, shell);
        }

        private void ResetView()
        {
            zoom = 2f; rotation = 0f; pan = Vector2.zero; flip = false;
            ApplyView();
        }

        private static void Stack(RectTransform parent, params (string title, float share, string note)[] panels)
        {
            float y = 1f;
            foreach (var p in panels)
            {
                RectTransform r = Box(parent, p.title, Head, new Vector2(0, y - p.share), new Vector2(1, y), new Vector2(3, 3), new Vector2(-3, -3));
                RectTransform head = Box(r, "head", Bar, new Vector2(0, 1), Vector2.one, new Vector2(0, -PanelHead), Vector2.zero);
                Fill(Text(head, p.title, 13, TextAlignmentOptions.MidlineLeft).rectTransform, 6, 0, -6, 0);
                if (p.note.Length > 0)
                {
                    TextMeshProUGUI n = Text(r, p.note, 12, TextAlignmentOptions.TopLeft);
                    n.color = new Color(0.65f, 0.66f, 0.70f, 1f);
                    Fill(n.rectTransform, 8, 6, -8, -PanelHead - 6);
                }
                y -= p.share;
            }
        }

        /// <summary>A vertical scroll bar on the right edge of <paramref name="frame"/> for <paramref name="scroll"/>: the
        /// viewport gives up <paramref name="w"/> px on the right, the bar hides while everything fits.</summary>
        private static void VScroll(RectTransform frame, ScrollRect scroll, Color track, Color thumb, float w = 14f)
        {
            RectTransform view = scroll.viewport;
            view.offsetMax = new Vector2(view.offsetMax.x - w, view.offsetMax.y);
            RectTransform bar = Box(frame, "vbar", track, new Vector2(1, 0), Vector2.one, new Vector2(-1 - w, 1), new Vector2(-1, -1));
            RectTransform area = Box(bar, "area", track, Vector2.zero, Vector2.one, new Vector2(2, 2), new Vector2(-2, -2));
            area.GetComponent<Image>().color = Color.clear;
            RectTransform handle = Box(area, "handle", thumb, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            var sb = bar.gameObject.AddComponent<Scrollbar>();
            sb.handleRect = handle;
            sb.targetGraphic = handle.GetComponent<Image>();
            sb.direction = Scrollbar.Direction.BottomToTop;
            scroll.verticalScrollbar = sb;
            scroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;
        }

        private static RectTransform Box(Transform parent, string name, Color colour, Vector2 aMin, Vector2 aMax, Vector2 oMin, Vector2 oMax)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.layer = 5;
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.anchorMin = aMin; rt.anchorMax = aMax; rt.offsetMin = oMin; rt.offsetMax = oMax;
            go.AddComponent<Image>().color = colour;
            return rt;
        }

        private static void Fill(RectTransform rt, float l, float b, float r, float t)
        {
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(l, b); rt.offsetMax = new Vector2(r, t);
        }

        private static TextMeshProUGUI Text(Transform parent, string text, float size, TextAlignmentOptions align)
        {
            var go = new GameObject("text", typeof(RectTransform));
            go.layer = 5;
            go.transform.SetParent(parent, false);
            var t = go.AddComponent<TextMeshProUGUI>();
            if (Localization.FontAsset != null) t.font = Localization.FontAsset;
            t.fontSize = size;
            t.alignment = align;
            t.color = Skin.Ink;
            t.raycastTarget = false;
            t.text = text;
            return t;
        }

        /// <summary>A dialog button in the SAI style (<see cref="Sai.Btn"/>), 24 px high.</summary>
        private static void Button(Transform parent, string label, System.Action click, float width = 90f)
        {
            UnityEngine.UI.Button b = Sai.Btn(parent, label, click, width);
            LayoutElement le = b.GetComponent<LayoutElement>();
            le.minHeight = le.preferredHeight = 24f;
            le.flexibleWidth = 0;
        }

        // ------------------------------------------------------------ menu actions

        private void Refresh()
        {
            KMod.Mod mod = KanimStudio.TargetMod();
            string modName = KanimStudio.InProject() ? null : KanimStudio.ModRoot != null ? System.IO.Path.GetFileName(KanimStudio.ModRoot) : mod?.title;
            // The view tabs (SAI: one tab per view, name and zoom, * = unsaved paint).
            Views.Sync(this);
            hintText.text = KanimStudio.Name == null ? "File > New project... or File > Load project..."
                : kanim == null ? KanimStudio.Name + ": no symbol yet, nothing to draw (Layer > New layer)" : "";
            statusText.text = KanimStudio.Last ?? "";
            KBatchedAnimController held = KanimStudio.Preview;
            string frame = held != null && KanimScrub.Holds(held) ? $"  frame {Layers.Frame + 1}" : held != null ? "  playing" : "";
            viewText.text = $"{zoom * 100f:0}%   {rotation:0}°{(flip ? "   flipped" : "")}   "
                + (KanimStudio.PreviewBank != null ? "bank " + KanimStudio.PreviewBank + frame + "   " : "") + (KanimStudio.InProject() ? "project " + KanimStudio.Name + ".kstudio" : modName != null ? "mod " + modName : "");
            Layers.Sync(this);
            Props.Sync(this);
            Timeline.Sync(this);
            Paint.Sync(this);
            Nav.Sync(this);
            Ports.Sync(this);
        }

        private void ClosePopup()
        {
            // The pulse dialog closed any way but Apply: its scratch bank goes (KanimStudio.PulseCancel).
            if (pulseOpen) { pulseOpen = false; string why = KanimStudio.PulseCancel(); if (why != null) LiveLog.Write("studio screen: pulse cancel: " + why); }
            KanimPaint.Preview.End();
            if (popup != null) Destroy(popup);
            popup = null;
            nameField = null;
        }

        private RectTransform Popup(string title, float h)
        {
            ClosePopup();
            Sai.CloseDrop();
            RectTransform p = Box(centre.parent, "popup", Skin.Shadow, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(-220, -h / 2), new Vector2(220, h / 2));
            popup = p.gameObject;
            Box(p, "face", Skin.Face, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
            RectTransform head = Box(p, "head", Skin.Title, new Vector2(0, 1), Vector2.one, new Vector2(1, -PanelHead - 1), new Vector2(-1, -1));
            Fill(Theme.Heading(Text(head, title, 12, TextAlignmentOptions.MidlineLeft), 14f).rectTransform, 8, 0, -8, 0);
            // a dialog moves by dragging its title bar (kept on screen), as SAI's dialogs do.
            var drag = head.gameObject.AddComponent<EventTrigger>();
            var entry = new EventTrigger.Entry { eventID = EventTriggerType.Drag };
            entry.callback.AddListener(e =>
            {
                var pe = (PointerEventData)e;
                float k = p.lossyScale.x > 1e-4f ? p.lossyScale.x : 1f;
                Vector2 at = p.anchoredPosition + pe.delta / k;
                float hx = UnityEngine.Screen.width / (2f * k), hy = UnityEngine.Screen.height / (2f * k);
                p.anchoredPosition = new Vector2(Mathf.Clamp(at.x, -hx, hx), Mathf.Clamp(at.y, -hy, hy - PanelHead));
            });
            drag.triggers.Add(entry);
            return p;
        }

        private static RectTransform Column(RectTransform popup)
        {
            RectTransform body = Box(popup, "body", Skin.Face, Vector2.zero, Vector2.one, new Vector2(8, 8), new Vector2(-8, -PanelHead - 8));
            var col = body.gameObject.AddComponent<VerticalLayoutGroup>();
            col.spacing = 4;
            col.childForceExpandHeight = false;
            col.childForceExpandWidth = true;
            col.childControlHeight = true;
            col.childControlWidth = true;
            return body;
        }

        // ------------------------------------------------------------ View > Reference Image... 

        /// <summary>The reference image dialog: pick a PNG or JPEG (typed path or the file list), opacity, scale, show or
        /// hide, the move tool, reset and clear. A rebuild keeps the dialog where it was dragged.</summary>
        private void AskReference(string note = null, bool rebuild = false)
        {
            Reference.Ensure();
            if (KanimStudio.Name == null) { KanimStudio.Last = "Reference image: open a project first"; Refresh(); return; }
            Vector2? keep = rebuild && popup != null ? popup.GetComponent<RectTransform>().anchoredPosition : (Vector2?)null;
            float h = 560f;
            RectTransform pop = Popup("Reference Image", h);
            if (keep.HasValue) pop.anchoredPosition = keep.Value;
            RectTransform body = Column(pop);
            Text(body, "A sketch or concept on the desk behind the kanim, for drawing over. It follows the view and is never exported.", 12, TextAlignmentOptions.TopLeft)
                .gameObject.AddComponent<LayoutElement>().preferredHeight = 32;
            RectTransform Row()
            {
                RectTransform r = Box(body, "row", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                r.gameObject.AddComponent<LayoutElement>().preferredHeight = 24;
                var lay = r.gameObject.AddComponent<HorizontalLayoutGroup>();
                lay.spacing = 4; lay.childControlWidth = true; lay.childControlHeight = true;
                lay.childForceExpandWidth = false; lay.childForceExpandHeight = true;
                return r;
            }
            RectTransform pathRow = Row();
            TMP_InputField path = Input(pathRow, Reference.Source ?? "");
            path.GetComponent<LayoutElement>().flexibleWidth = 1f;
            void LoadIt(string f)
            {
                string why = Reference.Load(f);
                if (why != null) LiveLog.Write("studio reference: " + f + ": " + why);
                KanimStudio.Last = why == null ? "reference image: " + f + " (" + Reference.Size + ")" : "reference image: " + why;
                AskReference(KanimStudio.Last, true);
                Refresh();
            }
            Button(pathRow, "Load", () => LoadIt(path.text), 60f);
            Sai.Slider(body, "Opacity", 0f, 100f, 1f, () => Reference.Opacity * 100f, v => Reference.Opacity = v / 100f,
                v => { Reference.Opacity = v / 100f; Reference.Save(); }, v => $"{v:0}%");
            Sai.Slider(body, "Scale", 5f, 400f, 1f, () => Reference.Scale * 100f, v => Reference.Scale = v / 100f,
                v => { Reference.Scale = v / 100f; Reference.Save(); }, v => $"{v:0}%");
            Sai.Slider(body, "Rotation", -180f, 180f, 1f, () => Reference.Rot, v => Reference.Rot = v,
                v => { Reference.Rot = v; Reference.Save(); }, v => $"{v:0} deg");
            RectTransform acts = Row();
            bool loaded = Reference.Loaded;
            Button(acts, Reference.Shown ? "Hide" : "Show", loaded ? () => { Reference.Shown = !Reference.Shown; Reference.Save(); AskReference(null, true); } : (System.Action)null, 60f);
            Button(acts, Sai.ViewTool == Reference.Tool ? "Transform: on" : "Transform: off", loaded ? () =>
            {
                Sai.ViewTool = Sai.ViewTool == Reference.Tool ? 0 : Reference.Tool;
                AskReference(Sai.ViewTool == Reference.Tool ? "on the canvas: drag inside to move, a corner to scale, outside to turn (Shift: 15 degree steps); pick any tool to stop" : null, true);
                Refresh();
            } : (System.Action)null, 104f);
            Button(acts, "Flip H", loaded ? () => { Reference.FlipX = !Reference.FlipX; Reference.Save(); AskReference(null, true); } : (System.Action)null, 56f);
            Button(acts, "Reset place", loaded ? () => { Reference.X = Reference.Y = 0f; Reference.Scale = 1f; Reference.SX = Reference.SY = 1f; Reference.Rot = 0f; Reference.FlipX = false; Reference.Save(); AskReference("bottom centre on the ground centre, 100%, upright", true); } : (System.Action)null, 90f);
            Button(acts, "Clear", loaded || Reference.Source != null ? () => { Reference.Clear(); AskReference("reference removed", true); Refresh(); } : (System.Action)null, 60f);
            string info = loaded ? $"{Reference.Size}, 1 image px = 1 anim unit at 100% (a cell is 200); Transform drags it on the canvas" : Reference.Source != null ? "the image file is gone: " + Reference.Source : "no image loaded";
            Text(body, string.Join("\n", new[] { info, note }.Where(x => !string.IsNullOrEmpty(x))), 12, TextAlignmentOptions.TopLeft)
                .gameObject.AddComponent<LayoutElement>().preferredHeight = 34;
            FileBrowse.Build(body, FileBrowse.StartIn(Reference.Source ?? path.text),
                f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase),
                f => LoadIt(f), 190f);
            RectTransform close = Row();
            Button(close, "Close", ClosePopup, 70f);
        }

        // ------------------------------------------------------------ Animation > Generate pulse... 

        /// <summary>True while the pulse dialog is up: closing it any way but Apply takes the preview off (ClosePopup).</summary>
        private bool pulseOpen;

        private static string SymbolName(int hash)
        {
            if (KanimStudio.PeekCache.Get(out KanimStudio.PeekCache.Doc d))
                foreach (KanimModel.HashName h in d.Build.Hashes)
                    if (h.Hash == hash) return h.Name;
            return "0x" + hash.ToString("x8");
        }

        /// <summary>The pulse dialog on the preview bank: a preset, the wave's parameters, the anchor, a class, multiplier
        /// and phase per part (layers locked in the Layers panel start Locked), then Preview (the scratch bank loops on
        /// the canvas and the timeline), Apply (into the bank, with a .bak kept) or Cancel. A rebuild keeps
        /// <paramref name="state"/>; <paramref name="note"/> is the last result.</summary>
        private void AskPulse(KanimPulse.Params state = null, string note = null)
        {
            if (state == null) KanimStudio.PulseCancel(); // a stale scratch bank from an earlier dialog
            string bank = KanimStudio.PulsePreviewOf ?? KanimStudio.PreviewBank;
            string why = KanimStudio.PulseSource(bank, out KanimTracks.BankTracks t, out string srcNote);
            if (why != null) { KanimStudio.Last = "Generate pulse: " + why; Refresh(); return; }
            KanimPulse.Params p = state;
            if (p == null && t.Pulse != null && KanimPulse.Params.Parse(t.Pulse, out KanimPulse.Params old) == null) p = old;
            if (p == null)
            {
                p = KanimPulse.Preset("vanilla", t.Frames);
                foreach (KanimTracks.Part part in t.Parts)
                    if (Layers.IsLocked(SymbolName(part.Symbol))) p.Set(part, KanimPulse.PartClass.Locked);
            }
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string N(double v) => double.IsNaN(v) ? "" : v.ToString("0.####", inv);
            bool D(string s, out double v) => double.TryParse(s.Trim(), System.Globalization.NumberStyles.Float, inv, out v) && !double.IsInfinity(v);
            var reads = new List<Func<string>>();
            string Collect()
            {
                foreach (Func<string> r in reads) { string w = r(); if (w != null) return w; }
                return null;
            }

            pulseOpen = false; // the rebuild below is not a close
            // a rebuild (any button) keeps the spot the dialog was dragged to.
            Vector2? keep = state != null && popup != null ? popup.GetComponent<RectTransform>().anchoredPosition : (Vector2?)null;
            float listH = Math.Min(Math.Max(1, t.Parts.Count) * 26f + 8f, 210f);
            float h = 448f + listH;
            RectTransform pop = Popup("Generate pulse: " + bank, h);
            pop.offsetMin = new Vector2(-290, -h / 2); pop.offsetMax = new Vector2(290, h / 2);
            if (keep.HasValue) pop.anchoredPosition = keep.Value;
            RectTransform body = Column(pop);
            pulseOpen = true;

            RectTransform Row(Transform parent, float hgt = 24f)
            {
                RectTransform r = Box(parent, "row", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                r.gameObject.AddComponent<LayoutElement>().preferredHeight = hgt;
                var hl = r.gameObject.AddComponent<HorizontalLayoutGroup>();
                hl.spacing = 6; hl.childForceExpandWidth = false; hl.childForceExpandHeight = true;
                hl.childControlWidth = true; hl.childControlHeight = true;
                return r;
            }
            void Label(RectTransform r, string s, float w)
            {
                var le = Text(r, s, 13, TextAlignmentOptions.MidlineLeft).gameObject.AddComponent<LayoutElement>();
                le.preferredWidth = le.minWidth = w;
            }
            TMP_InputField Field(RectTransform r, string v, float w)
            {
                TMP_InputField f = Input(r, v);
                LayoutElement le = f.GetComponent<LayoutElement>();
                le.preferredWidth = le.minWidth = w; le.flexibleWidth = 0;
                return f;
            }
            void Num(RectTransform r, string label, float lw, double v, Func<double, string> set, bool blankIsNaN = false)
            {
                Label(r, label, lw);
                TMP_InputField f = Field(r, N(v), 64);
                reads.Add(() =>
                {
                    if (blankIsNaN && f.text.Trim().Length == 0) return set(double.NaN);
                    return D(f.text, out double x) ? set(x) : label + ": not a number";
                });
            }
            string Whole(double x, string what, Action<int> to)
            {
                if (x != Math.Floor(x) || x < 0 || x > 10000) return what + ": a whole number";
                to((int)x);
                return null;
            }

            Text(body, $"{t.Frames} frames, {t.Parts.Count} parts. Preview loops it on the canvas; Apply writes keys into {bank} (a .bak is kept).", 12, TextAlignmentOptions.Left)
                .gameObject.AddComponent<LayoutElement>().preferredHeight = 18;
            RectTransform presets = Row(body);
            Label(presets, "Preset", 70);
            foreach (string name in KanimPulse.PresetNames)
            {
                string pick = name;
                Button(presets, name, () =>
                {
                    Collect();
                    KanimPulse.Params q = KanimPulse.Preset(pick, t.Frames);
                    q.AnchorX = p.AnchorX; q.AnchorY = p.AnchorY; q.Flatten = p.Flatten; q.Parts = p.Parts;
                    AskPulse(q, "preset " + pick);
                }, 62f);
            }

            RectTransform r1 = Row(body);
            Label(r1, "Wave", 70);
            Button(r1, p.Wave.ToString(), () => { Collect(); p.Wave = (KanimPulse.Wave)(((int)p.Wave + 1) % 5); AskPulse(p, note); }, 90f);
            Num(r1, "Squash %", 64, p.Squash * 100, x => { p.Squash = x / 100; return null; });
            Num(r1, "Stretch % (blank = keep volume)", 190, p.Stretch * 100, x => { p.Stretch = double.IsNaN(x) ? x : x / 100; return null; }, true);

            RectTransform r2 = Row(body);
            Num(r2, "Beats", 70, p.Beats, x => Whole(x, "Beats", v => p.Beats = v));
            Num(r2, "Down (of a beat, 0..1)", 140, p.Out, x => { p.Out = x; return null; });
            Num(r2, "Rest (0..1)", 76, p.Rest, x => { p.Rest = x; return null; });

            RectTransform r3 = Row(body);
            Num(r3, "Anchor x", 70, p.AnchorX, x => { p.AnchorX = x; return null; });
            Num(r3, "y", 14, p.AnchorY, x => { p.AnchorY = x; return null; });
            Button(r3, "Ground centre", () => { Collect(); p.AnchorX = p.AnchorY = 0; AskPulse(p, "anchor at the ground centre (0, 0)"); }, 110f);
            Label(r3, "kanim units, y down", 130);

            RectTransform r4 = Row(body);
            Num(r4, "Counter gain", 90, p.CounterGain, x => { p.CounterGain = x; return null; });
            Num(r4, "Bob px", 50, p.BobPx, x => { p.BobPx = x; return null; });
            Num(r4, "Vibrate px", 70, p.VibratePx, x => { p.VibratePx = x; return null; });
            Num(r4, "every", 40, p.VibratePeriod, x => Whole(x, "Vibrate period", v => p.VibratePeriod = v));

            RectTransform r5 = Row(body);
            Button(r5, "Flatten first: " + (p.Flatten ? "on" : "off"), () => { Collect(); p.Flatten = !p.Flatten; AskPulse(p, note); }, 140f);
            Label(r5, "on = the parts' own motion is dropped (they hold frame 1); Locked parts keep theirs", 400);

            RectTransform head = Row(body, 18f);
            Label(head, "Part", 250); Label(head, "Class", 96); Label(head, "Multiplier", 70); Label(head, "Phase (0..1)", 90);

            RectTransform frame = Box(body, "parts-frame", Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            frame.gameObject.AddComponent<LayoutElement>().preferredHeight = listH;
            RectTransform view = Box(frame, "in", Skin.Pane, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
            view.gameObject.AddComponent<RectMask2D>();
            var go = new GameObject("parts", typeof(RectTransform));
            go.layer = 5;
            var list = (RectTransform)go.transform;
            list.SetParent(view, false);
            list.anchorMin = new Vector2(0, 1); list.anchorMax = Vector2.one; list.pivot = new Vector2(0.5f, 1f);
            list.offsetMin = list.offsetMax = Vector2.zero;
            var vl = go.AddComponent<VerticalLayoutGroup>();
            vl.spacing = 2; vl.padding = new RectOffset(4, 4, 4, 4);
            vl.childForceExpandHeight = false; vl.childControlHeight = true; vl.childControlWidth = true; vl.childForceExpandWidth = true;
            go.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            var scroll = view.gameObject.AddComponent<ScrollRect>();
            scroll.content = list; scroll.viewport = view;
            scroll.horizontal = false; scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 30f;
            VScroll(frame, scroll, Skin.Pane, Skin.Edge);
            foreach (KanimTracks.Part part in t.Parts)
            {
                KanimTracks.Part pt = part;
                KanimPulse.PartSetting s = p.For(pt);
                RectTransform pr = Row(list);
                Label(pr, SymbolName(pt.Symbol) + (pt.Occurrence > 0 ? " #" + (pt.Occurrence + 1) : ""), 246);
                Button(pr, (s?.Class ?? KanimPulse.PartClass.Normal).ToString(), () =>
                {
                    Collect();
                    KanimPulse.PartSetting c = p.For(pt) ?? p.Set(pt, KanimPulse.PartClass.Normal);
                    c.Class = (KanimPulse.PartClass)(((int)c.Class + 1) % 5);
                    AskPulse(p, note);
                }, 96f);
                TMP_InputField mult = Field(pr, N(s?.Multiplier ?? 1), 64);
                TMP_InputField phase = Field(pr, N(s?.Phase ?? 0), 64);
                reads.Add(() =>
                {
                    if (!D(mult.text, out double m)) return "multiplier of a part: not a number";
                    if (!D(phase.text, out double ph)) return "phase of a part: not a number";
                    KanimPulse.PartSetting c = p.For(pt);
                    if (c == null && (m != 1 || ph != 0)) c = p.Set(pt, KanimPulse.PartClass.Normal);
                    if (c != null) { c.Multiplier = m; c.Phase = ph; }
                    return null;
                });
            }

            var noteText = Text(body, string.Join("\n", new[] { srcNote, note }.Where(x => !string.IsNullOrEmpty(x))), 12, TextAlignmentOptions.TopLeft);
            noteText.gameObject.AddComponent<LayoutElement>().preferredHeight = 34;

            RectTransform buttons = Row(body, 28f);
            Button(buttons, "Preview", () =>
            {
                string w = Collect();
                if (w == null) w = KanimStudio.PulsePreview(bank, p.Clone());
                LiveLog.Write("studio screen: pulse preview " + bank + " [" + p.Write() + "]: " + (w ?? "ok") + " / " + KanimStudio.Last);
                AskPulse(p, w ?? KanimStudio.Last);
                Refresh();
            });
            Button(buttons, "Apply", () =>
            {
                string w = Collect();
                if (w == null) w = KanimStudio.PulsePreview(bank, p.Clone());
                if (w == null) w = KanimStudio.PulseApply();
                LiveLog.Write("studio screen: pulse apply " + bank + " [" + p.Write() + "]: " + (w ?? "ok") + " / " + KanimStudio.Last);
                if (w != null) { AskPulse(p, w); Refresh(); return; }
                pulseOpen = false;
                ClosePopup();
                OnKanimChanged();
            });
            Button(buttons, "Cancel", ClosePopup);
        }

        // ------------------------------------------------------------ Animation > Generate fill meter...

        /// <summary>Animation > Generate fill meter...: picks the level part symbol, optional frame part symbol, frame
        /// count and fill direction, then calls <see cref="KanimStudio.GenerateFillMeter"/>.</summary>
        private void ShowGenerateFillMeterDialog(string levelPart = null, string framePart = null, string framesText = null,
            KanimMeterDirection direction = KanimMeterDirection.Up, string note = null, bool rebuild = false)
        {
            if (KanimStudio.Name == null) { KanimStudio.Last = "Generate fill meter: no studio kanim open"; Refresh(); return; }
            if (!KanimStudio.PeekCache.Get(out KanimStudio.PeekCache.Doc pd))
            { KanimStudio.Last = "Generate fill meter: the kanim files could not be read"; Refresh(); return; }
            var namesByHash = new Dictionary<int, string>();
            foreach (KanimModel.HashName hn in pd.Build.Hashes) namesByHash[hn.Hash] = hn.Name;
            var symbols = new List<string>();
            foreach (KanimModel.Symbol sym in pd.Build.Symbols)
            {
                if (sym.Frames.Count == 0) continue;
                if (namesByHash.TryGetValue(sym.Hash, out string sn) && !string.IsNullOrEmpty(sn) && !symbols.Contains(sn))
                    symbols.Add(sn);
            }
            if (symbols.Count == 0) { KanimStudio.Last = "Generate fill meter: kanim has no named symbols with frames"; Refresh(); return; }

            if (string.IsNullOrEmpty(levelPart) || !symbols.Contains(levelPart))
            {
                levelPart = symbols.Contains(KanimMeter.LevelSymbol)
                    ? KanimMeter.LevelSymbol
                    : symbols.FirstOrDefault(x => x != "ui" && x != KanimMeter.TargetSymbol) ?? symbols[0];
            }
            if (!rebuild && framePart == null && symbols.Contains(KanimMeter.FrameSymbol))
                framePart = KanimMeter.FrameSymbol;
            if (framePart != null && !symbols.Contains(framePart))
                framePart = null;
            string curFrames = framesText ?? "100";

            Vector2? keep = rebuild && popup != null ? popup.GetComponent<RectTransform>().anchoredPosition : (Vector2?)null;
            float h = 240f;
            RectTransform pop = Popup("Generate fill meter", h);
            pop.offsetMin = new Vector2(-240, -h / 2); pop.offsetMax = new Vector2(240, h / 2);
            if (keep.HasValue) pop.anchoredPosition = keep.Value;
            RectTransform body = Column(pop);

            RectTransform Row(Transform parent, float hgt = 24f)
            {
                RectTransform r = Box(parent, "row", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                r.gameObject.AddComponent<LayoutElement>().preferredHeight = hgt;
                var hl = r.gameObject.AddComponent<HorizontalLayoutGroup>();
                hl.spacing = 6; hl.childForceExpandWidth = false; hl.childForceExpandHeight = true;
                hl.childControlWidth = true; hl.childControlHeight = true;
                return r;
            }
            void Label(RectTransform r, string s, float w)
            {
                var le = Text(r, s, 13, TextAlignmentOptions.MidlineLeft).gameObject.AddComponent<LayoutElement>();
                le.preferredWidth = le.minWidth = w;
            }
            TMP_InputField Field(RectTransform r, string v, float w)
            {
                TMP_InputField f = Input(r, v);
                LayoutElement le = f.GetComponent<LayoutElement>();
                le.preferredWidth = le.minWidth = w; le.flexibleWidth = 0;
                return f;
            }

            Text(body, "Generates the \"meter\" bank (0%..100%) and adds meter_target anchors to all other banks (a .bak is kept).", 12, TextAlignmentOptions.Left)
                .gameObject.AddComponent<LayoutElement>().preferredHeight = 28;

            TMP_InputField framesField = null;
            string ReadFrames() => framesField != null ? framesField.text : curFrames;

            int levelIdx = symbols.IndexOf(levelPart);
            RectTransform rLevel = Row(body);
            Label(rLevel, "Level part", 90);
            Button(rLevel, "<", () => ShowGenerateFillMeterDialog(symbols[(levelIdx - 1 + symbols.Count) % symbols.Count], framePart, ReadFrames(), direction, note, rebuild: true), 26f);
            Button(rLevel, levelPart, () => ShowGenerateFillMeterDialog(symbols[(levelIdx + 1) % symbols.Count], framePart, ReadFrames(), direction, note, rebuild: true), 260f);
            Button(rLevel, ">", () => ShowGenerateFillMeterDialog(symbols[(levelIdx + 1) % symbols.Count], framePart, ReadFrames(), direction, note, rebuild: true), 26f);

            var frameOptions = new List<string> { null };
            frameOptions.AddRange(symbols);
            int frameIdx = Math.Max(0, frameOptions.IndexOf(framePart));
            RectTransform rFrame = Row(body);
            Label(rFrame, "Frame part", 90);
            Button(rFrame, "<", () => ShowGenerateFillMeterDialog(levelPart, frameOptions[(frameIdx - 1 + frameOptions.Count) % frameOptions.Count], ReadFrames(), direction, note, rebuild: true), 26f);
            Button(rFrame, framePart ?? "(none)", () => ShowGenerateFillMeterDialog(levelPart, frameOptions[(frameIdx + 1) % frameOptions.Count], ReadFrames(), direction, note, rebuild: true), 260f);
            Button(rFrame, ">", () => ShowGenerateFillMeterDialog(levelPart, frameOptions[(frameIdx + 1) % frameOptions.Count], ReadFrames(), direction, note, rebuild: true), 26f);

            RectTransform rOpts = Row(body);
            Label(rOpts, "Frames", 90);
            framesField = Field(rOpts, curFrames, 64);
            Label(rOpts, "Direction", 64);
            Button(rOpts, direction.ToString(), () => ShowGenerateFillMeterDialog(levelPart, framePart, ReadFrames(), (KanimMeterDirection)(((int)direction + 1) % 4), note, rebuild: true), 90f);

            Text(body, note ?? "", 12, TextAlignmentOptions.TopLeft)
                .gameObject.AddComponent<LayoutElement>().preferredHeight = 28;

            RectTransform buttons = Row(body, 28f);
            Button(buttons, "Apply", () =>
            {
                string rawFrames = ReadFrames().Trim();
                if (!int.TryParse(rawFrames, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int frames) || frames < 2 || frames > 10000)
                {
                    ShowGenerateFillMeterDialog(levelPart, framePart, rawFrames, direction, "Frames: whole number 2..10000", rebuild: true);
                    Refresh();
                    return;
                }
                string why = KanimStudio.GenerateFillMeter(levelPart, framePart, frames, direction);
                LiveLog.Write("studio screen: generate fill meter level=" + levelPart + " frame=" + (framePart ?? "none") + " frames=" + frames + " dir=" + direction + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
                if (why != null) { ShowGenerateFillMeterDialog(levelPart, framePart, rawFrames, direction, why, rebuild: true); Refresh(); return; }
                ClosePopup();
                OnKanimChanged();
            });
            Button(buttons, "Cancel", ClosePopup);
        }

        /// <summary>File > New... (Ctrl+N): a new project (KanimStudio.NewProject, kanim-studio/projects/name.kstudio).</summary>
        private void AskNew()
        {
            RectTransform body = Column(Popup("New project", 170));
            Text(body, "Project and kanim name (a-z, 0-9, _). File > Export puts it in a mod.", 14, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 20;
            nameField = Input(body, "new_kanim");
            RectTransform buttons = Box(body, "buttons", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            buttons.gameObject.AddComponent<LayoutElement>().preferredHeight = 30;
            var row = buttons.gameObject.AddComponent<HorizontalLayoutGroup>();
            row.spacing = 6; row.childForceExpandWidth = false;
            Button(buttons, "Create", () =>
            {
                // Kanim names are a-z, 0-9 and _ (KanimStudio.NameRule): "My Kanim" becomes "my_kanim".
                string name = System.Text.RegularExpressions.Regex.Replace((nameField != null ? nameField.text.Trim() : "").ToLowerInvariant(), "[^a-z0-9_]+", "_");
                if (name.Length > 48) name = name.Substring(0, 48);
                string why = KanimStudio.NewProject(name, "idle");
                LiveLog.Write("studio screen: new project " + name + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
                // A new project starts with one blank layer on its first frame, so there is something to paint at once.
                if (why == null) { ClosePopup(); Layers.AddLayer(this); OnKanimChanged(); }
                Refresh();
            });
            Button(buttons, "Cancel", ClosePopup);
        }

        /// <summary>File > Save as... (Shift+Ctrl+S): asks a new project name, then KanimStudio.SaveAs.</summary>
        private void AskSaveAs()
        {
            if (KanimStudio.Name == null) { KanimStudio.Last = "no kanim open"; return; }
            RectTransform body = Column(Popup("Save as", 170));
            Text(body, "New project name (a-z, 0-9, _); the kanim takes the same name", 14, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 20;
            nameField = Input(body, KanimStudio.Name + "_copy");
            RectTransform buttons = Box(body, "buttons", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            buttons.gameObject.AddComponent<LayoutElement>().preferredHeight = 30;
            var row = buttons.gameObject.AddComponent<HorizontalLayoutGroup>();
            row.spacing = 6; row.childForceExpandWidth = false;
            Button(buttons, "Save", () =>
            {
                string name = System.Text.RegularExpressions.Regex.Replace((nameField != null ? nameField.text.Trim() : "").ToLowerInvariant(), "[^a-z0-9_]+", "_");
                if (name.Length > 48) name = name.Substring(0, 48);
                string from = KanimStudio.Name;
                string why = KanimStudio.SaveAs(name);
                LiveLog.Write("studio screen: save as " + name + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
                if (why == null) { Views.Renamed(from, name); ClosePopup(); OnKanimChanged(); }
                Refresh();
            });
            Button(buttons, "Cancel", ClosePopup);
        }

        /// <summary>Canvas > Change Canvas Size...: the selected layer's paper (its symbol frame) to a new width and
        /// height in pixels, anchored on one cell of SAI's 3x3 grid, then KanimStudio.CanvasSize.</summary>
        private void AskCanvasSize()
        {
            KanimPaint.Target t = KanimPaint.Current;
            int at = Layers.Selected;
            if (KanimStudio.Name == null || t == null || t.Element != at || at < 0) { KanimStudio.Last = "select a layer first"; Refresh(); return; }
            if (KanimPaint.Ops.Active) { KanimStudio.Last = "finish the transform first (Enter / Esc)"; Refresh(); return; }
            string bank = KanimStudio.PreviewBank;
            int frame = Layers.Frame;
            RectTransform body = Column(Popup("Change Canvas Size", 330));
            Text(body, $"Current: {t.Rect.width} x {t.Rect.height} pixels", 14, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 20;
            Text(body, "Width", 14, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 18;
            TMP_InputField w = Input(body, t.Rect.width.ToString());
            Text(body, "Height", 14, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 18;
            TMP_InputField h = Input(body, t.Rect.height.ToString());
            Text(body, "Anchor", 14, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 18;
            RectTransform grid = Box(body, "anchor", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            grid.gameObject.AddComponent<LayoutElement>().preferredHeight = 84;
            var g = grid.gameObject.AddComponent<GridLayoutGroup>();
            g.cellSize = new Vector2(26f, 26f); g.spacing = new Vector2(2f, 2f); g.constraint = GridLayoutGroup.Constraint.FixedColumnCount; g.constraintCount = 3;
            int[] anchor = { 4 };
            void Marks()
            {
                for (int i = 0; i < grid.childCount; i++)
                {
                    TMP_Text label = grid.GetChild(i).GetComponentInChildren<TMP_Text>();
                    if (label != null) label.text = i == anchor[0] ? "■" : "·";
                }
            }
            for (int i = 0; i < 9; i++) { int k = i; Button(grid, "·", () => { anchor[0] = k; Marks(); }, 26f); }
            Marks();
            RectTransform buttons = Box(body, "buttons", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            buttons.gameObject.AddComponent<LayoutElement>().preferredHeight = 30;
            var row = buttons.gameObject.AddComponent<HorizontalLayoutGroup>();
            row.spacing = 6; row.childForceExpandWidth = false;
            Button(buttons, "OK", () =>
            {
                if (!int.TryParse(w.text.Trim(), out int pw) || !int.TryParse(h.text.Trim(), out int ph)) { KanimStudio.Last = "width and height are whole pixels"; Refresh(); return; }
                if (pw > Options.MaxW || ph > Options.MaxH) { KanimStudio.Last = $"{pw}x{ph} is over the maximum canvas size {Options.MaxW}x{Options.MaxH} (Others > Options)"; Refresh(); return; }
                string why = KanimStudio.CanvasSize(bank, frame, at, pw, ph, anchor[0]);
                LiveLog.Write("studio screen: canvas size " + pw + "x" + ph + " anchor " + anchor[0] + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
                if (why == null) ClosePopup();
                Refresh();
            });
            Button(buttons, "Cancel", ClosePopup);
        }

        /// <summary>A small SAI dialog: one text box per label, OK runs <paramref name="ok"/> with the
        /// trimmed texts and closes when it answers null; otherwise its answer is shown and the dialog stays.</summary>
        private void AskFields(string title, string[] labels, string[] values, Func<string[], string> ok) => AskFieldsLive(title, labels, values, ok, null);

        /// <summary>AskFields with <paramref name="live"/> called with the boxes' text on every change of a box or its
        /// slider; the preview it shows (KanimPaint.Preview) is
        /// taken off before OK runs and when the dialog closes (ClosePopup).</summary>
        private void AskFieldsLive(string title, string[] labels, string[] values, Func<string[], string> ok, Action<string[]> live)
        {
            // a field whose label names its range, "(-180.. 180)", gets a slider under its box; the two
            // follow each other (Sai.Tick reads the box every frame, a drag writes it).
            var ranges = new (float min, float max)?[labels.Length];
            int sliders = 0;
            for (int i = 0; i < labels.Length; i++)
            {
                var m = System.Text.RegularExpressions.Regex.Match(labels[i], @"\(\s*(-?\d+(?:\.\d+)?)\s*\.\.\s*(-?\d+(?:\.\d+)?)\s*\)");
                if (m.Success && float.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float lo)
                    && float.TryParse(m.Groups[2].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float hi) && hi > lo)
                { ranges[i] = (lo, hi); sliders++; }
            }
            RectTransform body = Column(Popup(title, 96 + 48 * labels.Length + 28 * sliders));
            var fields = new TMP_InputField[labels.Length];
            for (int i = 0; i < labels.Length; i++)
            {
                Text(body, labels[i], 14, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 18;
                TMP_InputField field = fields[i] = Input(body, values[i]);
                if (live != null)
                    field.onValueChanged.AddListener(_ =>
                    {
                        try { live(fields.Select(f => f != null ? f.text.Trim() : "").ToArray()); }
                        catch (Exception ex) { LiveLog.Write("studio screen: " + title + " preview: " + ex.Message); }
                    });
                if (ranges[i] is (float min, float max) range)
                {
                    float Read() => float.TryParse(field.text, out float x) ? Mathf.Clamp(x, range.min, range.max) : Mathf.Clamp(0f, range.min, range.max);
                    Thin.Slider(body, "", range.min, range.max, 1f, Read,
                        v => field.text = Mathf.Round(v).ToString("0", System.Globalization.CultureInfo.InvariantCulture), v => "");
                }
            }
            RectTransform buttons = Box(body, "buttons", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            buttons.gameObject.AddComponent<LayoutElement>().preferredHeight = 30;
            var row = buttons.gameObject.AddComponent<HorizontalLayoutGroup>();
            row.spacing = 6; row.childForceExpandWidth = false;
            Button(buttons, "OK", () =>
            {
                string[] v = fields.Select(f => f != null ? f.text.Trim() : "").ToArray();
                KanimPaint.Preview.End();
                string why = ok(v);
                if (why != null) KanimStudio.Last = why;
                LiveLog.Write("studio screen: " + title + " [" + string.Join(", ", v) + "]: " + (why ?? "ok") + " / " + KanimStudio.Last);
                if (why == null) ClosePopup();
                Refresh();
            });
            Button(buttons, "Cancel", ClosePopup);
        }

        /// <summary>The selected layer's symbol when it is the paint target, else null with KanimStudio.Last set.</summary>
        private string AimedLayer()
        {
            KanimPaint.Target t = KanimPaint.Current;
            int at = Layers.Selected;
            if (KanimStudio.Name == null || t == null || t.Element != at || at < 0 ||
                !KanimStudio.FrameElements(KanimStudio.PreviewBank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _) || at >= els.Count)
            { KanimStudio.Last = "select a layer first"; Refresh(); return null; }
            if (KanimPaint.Ops.Active) { KanimStudio.Last = "finish the transform first (Enter / Esc)"; Refresh(); return null; }
            return els[at].symbol;
        }

        /// <summary>Layer > Rename Layer...: the layer's symbol renamed (KanimStudio.RenameSymbol); its eye
        /// and lock follow the new name.</summary>
        private void AskRename()
        {
            if (Sets.Find(Sets.Selected) is Sets.Set set)
            {
                AskFields("Rename Layer Set", new[] { "Name (a-z, 0-9, _)" }, new[] { set.Name }, v =>
                {
                    string to = v[0].ToLowerInvariant();
                    if (!System.Text.RegularExpressions.Regex.IsMatch(to, "^[a-z0-9_]{1,48}$")) return "a set name is a-z, 0-9 and _";
                    if (to != set.Name && Sets.Find(to) != null) return "there is a set " + to + " already";
                    set.Name = to; Sets.Selected = to;
                    return Sets.Save();
                });
                return;
            }
            string sym = AimedLayer();
            if (sym == null) return;
            AskFields("Rename Layer", new[] { "Name (a-z, 0-9, _)" }, new[] { sym }, v =>
            {
                string to = v[0].ToLowerInvariant();
                string why = KanimStudio.RenameSymbol(sym, to);
                if (why != null) return why;
                if (Layers.Hidden.Remove(sym)) Layers.Hidden.Add(to);
                if (Layers.Locked.Remove(sym)) Layers.Locked.Add(to);
                Sets.Renamed(sym, to);
                return null;
            });
        }

        /// <summary>Layer > Put Layer in Layer Set... (batch 9): the set's name, an existing one or a new one.</summary>
        private void AskPutInSet()
        {
            string sym = AimedLayer();
            if (sym == null) return;
            Sets.Sync();
            string guess = Sets.All.Count > 0 ? Sets.All[Sets.All.Count - 1].Name : Sets.NewName();
            AskFields("Put Layer in Layer Set", new[] { "Set name (existing or new)" }, new[] { guess }, v => LayerOps.PutInSet(this, v[0].ToLowerInvariant()));
        }

        /// <summary>Canvas > Change Canvas Resolution...: the selected layer's pixels resampled to a new
        /// width and height (KanimStudio.CanvasResolution).</summary>
        private void AskResolution()
        {
            if (AimedLayer() == null) return;
            KanimPaint.Target t = KanimPaint.Current;
            string bank = KanimStudio.PreviewBank;
            int frame = Layers.Frame, at = Layers.Selected;
            AskFields("Change Canvas Resolution", new[] { $"Width (now {t.Rect.width} pixels)", $"Height (now {t.Rect.height} pixels)", "Resample: nearest or smooth" },
                new[] { t.Rect.width.ToString(), t.Rect.height.ToString(), "nearest" }, v =>
                {
                    if (!int.TryParse(v[0], out int w) || !int.TryParse(v[1], out int h)) return "width and height are whole pixels";
                    bool smooth = v[2].StartsWith("s", StringComparison.OrdinalIgnoreCase);
                    if (!smooth && !v[2].StartsWith("n", StringComparison.OrdinalIgnoreCase)) return "resample is nearest or smooth";
                    return KanimStudio.CanvasResolution(bank, frame, at, w, h, smooth);
                });
        }

        /// <summary>Filter > Hue and Saturation... (Ctrl+U, SAI batch 8): hue turned by degrees, saturation and
        /// luminosity moved by percent (luminosity lerps toward white or black).</summary>
        private void AskHueSat()
        {
            if (AimedLayer() == null) return;
            Func<Color32, Color32> Make(string[] v)
            {
                if (!float.TryParse(v[0], out float hue) || !float.TryParse(v[1], out float sat) || !float.TryParse(v[2], out float lum)) return null;
                hue = Mathf.Clamp(hue, -180f, 180f); sat = Mathf.Clamp(sat, -100f, 100f) / 100f; lum = Mathf.Clamp(lum, -100f, 100f) / 100f;
                return c =>
                {
                    Color.RGBToHSV(c, out float h, out float sv, out float vv);
                    h = Mathf.Repeat(h + hue / 360f, 1f);
                    sv = Mathf.Clamp01(sat >= 0f ? sv + (1f - sv) * sat : sv * (1f + sat));
                    Color o = Color.HSVToRGB(h, sv, vv);
                    o = lum >= 0f ? Color.Lerp(o, Color.white, lum) : Color.Lerp(o, Color.black, -lum);
                    return (Color32)o;
                };
            }
            AskFieldsLive("Hue and Saturation", new[] { "Hue (-180 .. 180)", "Saturation (-100 .. 100)", "Luminosity (-100 .. 100)" }, new[] { "0", "0", "0" }, v =>
            {
                Func<Color32, Color32> f = Make(v);
                if (f == null) return "numbers only";
                return LayerOps.Filter(this, $"hue/sat {v[0]} {v[1]} {v[2]}", f);
            }, v => KanimPaint.Preview.Show(Make(v)));
        }

        /// <summary>Filter > Brightness and Contrast...: brightness shifts every channel by percent of full,
        /// contrast scales it about mid grey (100 is a hard threshold, -100 flat grey).</summary>
        private void AskBrightContrast()
        {
            if (AimedLayer() == null) return;
            Func<Color32, Color32> Make(string[] v)
            {
                if (!float.TryParse(v[0], out float br) || !float.TryParse(v[1], out float ct)) return null;
                br = Mathf.Clamp(br, -100f, 100f) / 100f; ct = Mathf.Clamp(ct, -100f, 100f) / 100f;
                float k = ct >= 0f ? 1f / Mathf.Max(0.01f, 1f - ct) : 1f + ct;
                byte Ch(byte b) => (byte)Mathf.Clamp(Mathf.RoundToInt(((b / 255f - 0.5f) * k + 0.5f + br) * 255f), 0, 255);
                return c => new Color32(Ch(c.r), Ch(c.g), Ch(c.b), c.a);
            }
            AskFieldsLive("Brightness and Contrast", new[] { "Brightness (-100 .. 100)", "Contrast (-100 .. 100)" }, new[] { "0", "0" }, v =>
            {
                Func<Color32, Color32> f = Make(v);
                if (f == null) return "numbers only";
                return LayerOps.Filter(this, $"brightness/contrast {v[0]} {v[1]}", f);
            }, v => KanimPaint.Preview.Show(Make(v)));
        }

        /// <summary>Others > Keyboard Shortcuts...: every command of the command table (Keys) with its
        /// bindings, chords joined by |, empty for none. OK checks every chord and saves the changed rows (Keys.Binds).</summary>
        private void AskShortcuts()
        {
            List<(string group, string name, string keys)> rows = Keys.Rows(this);
            const int cols = 3;
            int lines = (rows.Count + cols - 1) / cols;
            RectTransform p = Popup("Keyboard Shortcuts", 110 + 24 * lines);
            p.offsetMin = new Vector2(-560f, p.offsetMin.y); p.offsetMax = new Vector2(560f, p.offsetMax.y);
            RectTransform body = Column(p);
            Text(body, "Chords like Ctrl+E or Shift+Ctrl+S; several joined by |; empty = none. Saved for every studio session.", 12, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 18;
            RectTransform grid = Box(body, "keys", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            grid.gameObject.AddComponent<LayoutElement>().preferredHeight = 24 * lines;
            var g = grid.gameObject.AddComponent<GridLayoutGroup>();
            g.cellSize = new Vector2(362f, 22f); g.spacing = new Vector2(4f, 2f);
            g.constraint = GridLayoutGroup.Constraint.FixedColumnCount; g.constraintCount = cols;
            var fields = new TMP_InputField[rows.Count];
            for (int i = 0; i < rows.Count; i++)
            {
                RectTransform cell = Box(grid, "row", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                TextMeshProUGUI label = Text(cell, rows[i].group + " / " + rows[i].name, 11, TextAlignmentOptions.MidlineLeft);
                Fill(label.rectTransform, 2, 0, -150, 0);
                label.overflowMode = TextOverflowModes.Ellipsis;
                fields[i] = Input(cell, rows[i].keys);
                var f = (RectTransform)fields[i].transform;
                f.anchorMin = new Vector2(1, 0); f.anchorMax = Vector2.one;
                f.offsetMin = new Vector2(-148f, 0f); f.offsetMax = Vector2.zero;
            }
            RectTransform buttons = Box(body, "buttons", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            buttons.gameObject.AddComponent<LayoutElement>().preferredHeight = 30;
            var row = buttons.gameObject.AddComponent<HorizontalLayoutGroup>();
            row.spacing = 6; row.childForceExpandWidth = false;
            Button(buttons, "OK", () =>
            {
                var changes = new Dictionary<string, string>();
                for (int i = 0; i < rows.Count; i++)
                {
                    string k = string.Join("|", fields[i].text.Split('|').Select(x => x.Trim()).Where(x => x.Length > 0));
                    if (k == rows[i].keys) continue;
                    foreach (string bind in k.Split('|'))
                        if (bind.Length > 0 && !Keys.Parses(bind)) { KanimStudio.Last = $"{rows[i].name}: \"{bind}\" is not a key chord"; Refresh(); return; }
                    changes[rows[i].name] = k;
                }
                string why = Keys.Binds.Save(changes);
                KanimStudio.Last = why ?? $"keyboard shortcuts: {changes.Count} changed";
                LiveLog.Write("studio screen: keyboard shortcuts: " + KanimStudio.Last + " " + string.Join("; ", changes.Select(kv => kv.Key + "=" + kv.Value)));
                if (why == null) ClosePopup();
                Refresh();
            });
            Button(buttons, "Defaults", () =>
            {
                for (int i = 0; i < rows.Count; i++) fields[i].text = Keys.Default(this, rows[i].name);
            });
            Button(buttons, "Cancel", ClosePopup);
        }

        /// <summary>Others > Version Info....</summary>
        private void ShowVersion()
        {
            RectTransform body = Column(Popup("Version Info", 150));
            Text(body, "Kanim Studio, LiveDev " + LiveDevMod.Version + ", layout " + Sai.Version(), 14, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 20;
            Text(body, "Laid out after PaintTool SAI 1; icons are our own, drawn in code.", 12, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 18;
            Text(body, "Kanim: " + (KanimStudio.Name ?? "none open"), 12, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 18;
            Button(body, "Close", ClosePopup);
        }

        /// <summary>Others > Options... (SAI: three tabs, livedev/sai-ref/dialogs/options-tabs.png). Workspace Usage: the
        /// largest paper Change Canvas Size accepts and how many backup stamps each kanim keeps (SAI's temporary folder;
        /// ours is livedev-bak). Digitizer Support: the game reads the mouse only, so the tab says so. Tools: Tool Shift
        /// (hold a tool key, release goes back) and the Ctrl delay before Ctrl+drag moves the layer. OK checks every
        /// number and saves (Options); Cancel keeps the old values.</summary>
        private void AskOptions()
        {
            RectTransform p = Popup("Options", 360);
            p.offsetMin = new Vector2(-270f, p.offsetMin.y); p.offsetMax = new Vector2(270f, p.offsetMax.y);
            RectTransform body = Column(p);
            RectTransform tabs = Box(body, "tabs", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            tabs.gameObject.AddComponent<LayoutElement>().preferredHeight = 24;
            var tabRow = tabs.gameObject.AddComponent<HorizontalLayoutGroup>();
            tabRow.spacing = 2; tabRow.childForceExpandWidth = false;
            // a Code tab with the dnSpy location (the code editor's "Open in dnSpy", ToolPaths).
            string[] names = { "Workspace Usage", "Digitizer Support", "Tools", "Code" };
            var pages = new RectTransform[4];
            var heads = new Button[4];
            for (int i = 0; i < 4; i++)
            {
                pages[i] = Box(body, "page-" + i, Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                pages[i].gameObject.AddComponent<LayoutElement>().preferredHeight = 252;
                var col = pages[i].gameObject.AddComponent<VerticalLayoutGroup>();
                col.spacing = 4; col.padding = new RectOffset(8, 8, 6, 6);
                col.childForceExpandHeight = false; col.childControlHeight = true; col.childControlWidth = true;
            }
            void Show(int k)
            {
                for (int i = 0; i < 4; i++)
                {
                    pages[i].gameObject.SetActive(i == k);
                    Theme.Tint(heads[i], i == k ? Skin.Sel : Skin.Pane, new Color(0.90f, 0.94f, 1f, 1f), new Color(0.72f, 0.80f, 0.94f, 1f));
                }
            }
            for (int i = 0; i < 4; i++) { int k = i; heads[i] = Sai.Btn(tabs, names[i], () => Show(k), 120f); }
            void Note(RectTransform page, string text, float h)
            {
                TextMeshProUGUI t = Text(page, text, 12, TextAlignmentOptions.TopLeft);
                t.gameObject.AddComponent<LayoutElement>().preferredHeight = h;
            }
            TMP_InputField Field(RectTransform page, string label, int value)
            {
                RectTransform r = Box(page, "row", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                r.gameObject.AddComponent<LayoutElement>().preferredHeight = 24;
                TextMeshProUGUI l = Text(r, label, 12, TextAlignmentOptions.MidlineRight);
                Fill(l.rectTransform, 0, 0, -96, 0);
                TMP_InputField f = Input(r, value.ToString());
                var fr = (RectTransform)f.transform;
                fr.anchorMin = new Vector2(1, 0); fr.anchorMax = Vector2.one;
                fr.offsetMin = new Vector2(-88f, 0f); fr.offsetMax = Vector2.zero;
                return f;
            }
            bool[] ticks = { Options.ToolShift, Options.ForceShift };
            void Check(RectTransform page, int k, string label)
            {
                Button b = Sai.Btn(page, "", null);
                b.interactable = true;
                TMP_Text t = b.GetComponentInChildren<TMP_Text>();
                t.alignment = TextAlignmentOptions.MidlineLeft;
                t.color = Skin.Ink;
                void Mark() => t.text = (ticks[k] ? "[■]  " : "[  ]  ") + label;
                b.onClick.AddListener(() => { ticks[k] = !ticks[k]; Mark(); });
                b.GetComponent<LayoutElement>().preferredHeight = 22f;
                Mark();
            }

            Note(pages[0], "Maximum Canvas Size: the largest paper Canvas > Change Canvas Size accepts, in pixels (16 to 8192). A paper must still fit its atlas page.", 34);
            TMP_InputField maxW = Field(pages[0], "Width:", Options.MaxW);
            TMP_InputField maxH = Field(pages[0], "Height:", Options.MaxH);
            Note(pages[0], "Backups (SAI's temporary folder): every save first copies the old files to <mod>/livedev-bak/<kanim>/<time>/. Stamps kept per kanim (1 to 500):", 50);
            TMP_InputField keep = Field(pages[0], "Backups kept:", Options.Keep);

            Note(pages[1], "Minimum Pressure, Coordinate Mode, Button settings: the game reads the mouse only (Unity's Input has no pen pressure here), so the studio paints as SAI's Mouse mode, every click at full pressure. A tablet works as a mouse; set its buttons in the tablet driver.", 90);

            Note(pages[2], "Tool Shift (toggle a tool by holding a key)", 18);
            Check(pages[2], 0, "Enable Tool Shift");
            Check(pages[2], 1, "Force to detect as Tool Shift when painting is begun during the tool's shortcut key pressed");
            TMP_InputField shift = Field(pages[2], "How long delay to detect as Tool Shift (msec):", Options.ShiftDelay);
            Note(pages[2], "Operation with CTRL pressed (Ctrl+drag moves the layer, or the selection's pixels)", 18);
            TMP_InputField ctrl = Field(pages[2], "How long delay layer translation when CTRL key pressed (msec):", Options.CtrlDelay);

            Note(pages[3], "dnSpy location: the dnSpy.exe file or the folder holding it (dnSpyEx, github.com/dnSpyEx/dnSpy). The building code editor's \"Open in dnSpy\" starts it on the building's class. Type it, or Browse... and click dnSpy.exe. Empty = not set.", 34);
            // Browse opens an in-studio file browser (FileBrowse): the same code wherever the game runs, no native
            // dialog needed.
            RectTransform pathRow = Box(pages[3], "dnspy-row", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            pathRow.gameObject.AddComponent<LayoutElement>().preferredHeight = 24;
            var pathLay = pathRow.gameObject.AddComponent<HorizontalLayoutGroup>();
            pathLay.spacing = 4; pathLay.childControlWidth = true; pathLay.childControlHeight = true;
            pathLay.childForceExpandWidth = false; pathLay.childForceExpandHeight = true;
            TMP_InputField dnspy = Input(pathRow, ToolPaths.DnSpy);
            dnspy.GetComponent<LayoutElement>().flexibleWidth = 1f;
            TextMeshProUGUI found = Text(pages[3], ToolPaths.Describe(ToolPaths.DnSpy), 12, TextAlignmentOptions.TopLeft);
            found.gameObject.AddComponent<LayoutElement>().preferredHeight = 18;
            dnspy.onValueChanged.AddListener(v => found.text = ToolPaths.Describe(v));
            RectTransform[] browser = { null };
            Button(pathRow, "Browse...", () =>
            {
                if (browser[0] != null) { browser[0].gameObject.SetActive(!browser[0].gameObject.activeSelf); return; }
                browser[0] = FileBrowse.Build(pages[3], FileBrowse.StartIn(dnspy.text),
                    f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase),
                    f => dnspy.text = f, 120f);
            });
            Show(0);

            RectTransform buttons = Box(body, "buttons", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            buttons.gameObject.AddComponent<LayoutElement>().preferredHeight = 30;
            var row = buttons.gameObject.AddComponent<HorizontalLayoutGroup>();
            row.spacing = 6; row.childForceExpandWidth = false;
            Button(buttons, "OK", () =>
            {
                string why = ToolPaths.SetDnSpy(dnspy.text) ?? Options.Set(maxW.text, maxH.text, keep.text, ticks[0], ticks[1], shift.text, ctrl.text);
                KanimStudio.Last = why ?? "options saved: " + Options.Line();
                LiveLog.Write("studio screen: options: " + KanimStudio.Last);
                if (why == null) ClosePopup();
                Refresh();
            });
            Button(buttons, "Cancel", ClosePopup);
        }

        /// <summary>Outside tools the studio starts, kept
        /// in livedev-studio-tools.txt under the game's data folder as "name=value" lines (.bak kept). A Windows path also
        /// works in a process that writes paths with '/' (C:\x is read at the drive mount /mnt/&lt;letter&gt;/x). A new nested type, not fields on Options, so EnC adds it.</summary>
        internal static class ToolPaths
        {
            private static string dnSpy = "";
            private static bool loaded;

            private static string PathOf => System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, "livedev-studio-tools.txt");

            public static string DnSpy { get { Load(); return dnSpy; } }

            private static void Load()
            {
                if (loaded) return;
                loaded = true;
                try
                {
                    if (!System.IO.File.Exists(PathOf)) return;
                    foreach (string line in System.IO.File.ReadAllLines(PathOf))
                        if (line.StartsWith("dnspy=", StringComparison.Ordinal)) dnSpy = line.Substring(6).Trim();
                }
                catch (Exception ex) { LiveLog.Write("studio tools: read failed: " + ex.Message); }
            }

            /// <summary>The path as this process can read it: C:\a\b becomes /mnt/&lt;letter&gt;/a/b where the separator is '/'.</summary>
            public static string Local(string p)
            {
                p = (p ?? "").Trim().Trim('"');
                if (System.IO.Path.DirectorySeparatorChar == '/' && p.Length >= 3 && char.IsLetter(p[0]) && p[1] == ':' && (p[2] == '\\' || p[2] == '/'))
                    return "/mnt/" + char.ToLowerInvariant(p[0]) + "/" + p.Substring(3).Replace('\\', '/');
                return p;
            }

            /// <summary>The dnSpy.exe a path names (the file, or dnSpy.exe in the folder), or null when there is none.</summary>
            public static string Exe(string p)
            {
                string l = Local(p);
                if (l.Length == 0) return null;
                string exe = System.IO.Directory.Exists(l) ? System.IO.Path.Combine(l, "dnSpy.exe") : l;
                return System.IO.File.Exists(exe) && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe : null;
            }

            public static string Describe(string p)
            {
                if ((p ?? "").Trim().Length == 0) return "Not set.";
                string exe = Exe(p);
                return exe != null ? "Found: " + exe : "No dnSpy.exe there (give the exe or its folder).";
            }

            /// <summary>Saves the dnSpy location; empty clears it. Null on success, else why (nothing changes).</summary>
            public static string SetDnSpy(string p)
            {
                Load();
                p = (p ?? "").Trim().Trim('"');
                if (p == dnSpy) return null;
                if (p.Length > 0 && Exe(p) == null) return "dnSpy location: no dnSpy.exe at " + p;
                try
                {
                    string path = PathOf, tmp = path + ".tmp";
                    System.IO.File.WriteAllText(tmp, "# LiveDev Kanim Studio outside tools (Others > Options > Code)\ndnspy=" + p + "\n");
                    if (System.IO.File.Exists(path)) System.IO.File.Replace(tmp, path, path + ".bak");
                    else System.IO.File.Move(tmp, path);
                }
                catch (Exception ex) { return "dnSpy location: write failed: " + ex.Message; }
                dnSpy = p;
                return null;
            }
        }

        private void AskImportImage()
        {
            if (KanimStudio.Name == null) return;
            RectTransform body = Column(Popup("Import Image", 350));
            Text(body, "Choose a PNG. A sidecar JSON or parts.json supplies its offset; otherwise it is centred.", 13, TextAlignmentOptions.Left);
            FileBrowse.Build(body, FileBrowse.StartIn(KanimStudio.Folder),
                f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase), f =>
                {
                    string why = KanimStudio.ImportImage(f, KanimStudio.PreviewBank, Layers.Frame);
                    KanimStudio.Last = why ?? "Imported " + System.IO.Path.GetFileName(f);
                    if (why == null)
                    {
                        if (KanimStudio.FrameElements(KanimStudio.PreviewBank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _))
                            Layers.Selected = els.Count - 1;
                        ClosePopup();
                        if (KanimStudio.Preview == null) KanimStudio.ShowPreview();
                    }
                    Refresh();
                }, 240f);
            Button(body, "Cancel", ClosePopup, 70f);
        }

        /// <summary>A small file browser built into a dialog page. A path line with Up and Drives, then a list of
        /// folders ("name\") and the files <c>show</c> accepts; a folder click goes in, a file click hands its path, written
        /// the Windows way (C:\a\b) everywhere, to <c>pick</c>. Drives are the logical drives where the separator is '\\' and the
        /// one-letter folders of /mnt where it is '/'. A new nested type, so EnC adds it.</summary>
        internal static class FileBrowse
        {
            private const int MaxRows = 600;

            private static bool SlashPaths => System.IO.Path.DirectorySeparatorChar == '/';

            /// <summary>/mnt/&lt;letter&gt;/a/b as C:\a\b where the separator is '/'; anything else unchanged.</summary>
            public static string Win(string local)
            {
                if (!SlashPaths || local == null || !local.StartsWith("/mnt/", StringComparison.Ordinal) || local.Length < 6 || !char.IsLetter(local[5])
                    || (local.Length > 6 && local[6] != '/'))
                    return local;
                return char.ToUpperInvariant(local[5]) + ":\\" + (local.Length > 7 ? local.Substring(7).Replace('/', '\\') : "");
            }

            /// <summary>The folder to open first: the typed file's folder, the typed folder, or null (the drive list).</summary>
            public static string StartIn(string typed)
            {
                string l = ToolPaths.Local(typed);
                try
                {
                    if (l.Length == 0) return null;
                    if (System.IO.File.Exists(l)) return System.IO.Path.GetDirectoryName(l);
                    if (System.IO.Directory.Exists(l)) return l;
                    string up = System.IO.Path.GetDirectoryName(l);
                    return up != null && System.IO.Directory.Exists(up) ? up : null;
                }
                catch (Exception) { return null; }
            }

            private static string[] Drives()
            {
                if (!SlashPaths) return System.IO.Directory.GetLogicalDrives();
                var l = new List<string>();
                try
                {
                    foreach (string d in System.IO.Directory.GetDirectories("/mnt"))
                    {
                        string n = System.IO.Path.GetFileName(d);
                        if (n.Length == 1 && char.IsLetter(n[0])) l.Add(d);
                    }
                }
                catch (Exception ex) { LiveLog.Write("studio browse: /mnt unreadable: " + ex.Message); }
                l.Sort(StringComparer.Ordinal);
                return l.ToArray();
            }

            private static void Row(RectTransform content, string label, System.Action click)
            {
                Button b = Sai.Btn(content, label, click);
                TMP_Text t = b.GetComponentInChildren<TMP_Text>();
                t.alignment = TextAlignmentOptions.MidlineLeft;
                t.overflowMode = TextOverflowModes.Ellipsis;
                if (click != null) t.color = Skin.Ink;
                LayoutElement le = b.GetComponent<LayoutElement>();
                le.minHeight = le.preferredHeight = 20f;
            }

            /// <summary>Adds the browser under <paramref name="page"/> (a vertical layout) and opens <paramref name="start"/>
            /// (null = the drive list). Returns its root, so the caller can hide and show it.</summary>
            public static RectTransform Build(RectTransform page, string start, System.Func<string, bool> show, System.Action<string> pick, float listHeight)
            {
                RectTransform root = Box(page, "browse", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                root.gameObject.AddComponent<LayoutElement>().preferredHeight = 24 + 4 + listHeight;
                var col = root.gameObject.AddComponent<VerticalLayoutGroup>();
                col.spacing = 4; col.childControlWidth = true; col.childControlHeight = true;
                col.childForceExpandWidth = true; col.childForceExpandHeight = false;

                RectTransform head = Box(root, "head", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                head.gameObject.AddComponent<LayoutElement>().preferredHeight = 24;
                var hl = head.gameObject.AddComponent<HorizontalLayoutGroup>();
                hl.spacing = 4; hl.childControlWidth = true; hl.childControlHeight = true;
                hl.childForceExpandWidth = false; hl.childForceExpandHeight = true;

                RectTransform frame = Box(root, "list", Skin.Edge, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                frame.gameObject.AddComponent<LayoutElement>().preferredHeight = listHeight;
                RectTransform view = Box(frame, "in", Skin.Field, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                view.gameObject.AddComponent<RectMask2D>();
                var go = new GameObject("rows", typeof(RectTransform));
                go.layer = 5;
                var content = (RectTransform)go.transform;
                content.SetParent(view, false);
                content.anchorMin = new Vector2(0, 1); content.anchorMax = Vector2.one; content.pivot = new Vector2(0.5f, 1f);
                content.offsetMin = content.offsetMax = Vector2.zero;
                var rows = go.AddComponent<VerticalLayoutGroup>();
                rows.spacing = 1; rows.padding = new RectOffset(2, 2, 2, 2);
                rows.childControlWidth = true; rows.childControlHeight = true;
                rows.childForceExpandWidth = true; rows.childForceExpandHeight = false;
                go.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
                var scroll = view.gameObject.AddComponent<ScrollRect>();
                scroll.content = content; scroll.viewport = view;
                scroll.horizontal = false; scroll.movementType = ScrollRect.MovementType.Clamped;
                scroll.scrollSensitivity = 30f;
                VScroll(frame, scroll, Skin.Pane, Skin.Edge);

                string[] at = { null };
                TextMeshProUGUI where = null;
                void Go(string dir)
                {
                    for (int i = content.childCount - 1; i >= 0; i--) UnityEngine.Object.Destroy(content.GetChild(i).gameObject);
                    at[0] = dir;
                    where.text = dir == null ? "Drives" : Win(dir);
                    scroll.verticalNormalizedPosition = 1f;
                    if (dir == null)
                    {
                        foreach (string d in Drives()) { string k = d; Row(content, Win(k), () => Go(k)); }
                        return;
                    }
                    try
                    {
                        int n = 0;
                        string[] dirs = System.IO.Directory.GetDirectories(dir);
                        Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                        foreach (string d in dirs)
                        {
                            string name = System.IO.Path.GetFileName(d);
                            if (name.StartsWith(".", StringComparison.Ordinal) || name.StartsWith("$", StringComparison.Ordinal)) continue;
                            if (++n > MaxRows) break;
                            string k = d;
                            Row(content, name + "\\", () => Go(k));
                        }
                        string[] files = System.IO.Directory.GetFiles(dir);
                        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                        foreach (string f in files)
                        {
                            if (!show(f)) continue;
                            if (++n > MaxRows) break;
                            string k = f;
                            Row(content, System.IO.Path.GetFileName(f), () => pick(Win(k)));
                        }
                        if (n == 0) Row(content, "(no folders or matching files here)", null);
                        if (n > MaxRows) Row(content, "(more than " + MaxRows + " entries; type the path instead)", null);
                    }
                    catch (Exception ex)
                    {
                        Row(content, "Can't read this folder: " + ex.Message, null);
                        LiveLog.Write("studio browse: " + dir + ": " + ex.Message);
                    }
                }
                void Up()
                {
                    if (at[0] == null) return;
                    string up = null;
                    try { up = System.IO.Path.GetDirectoryName(at[0].TrimEnd('/', '\\')); } catch (Exception) { }
                    // A drive root goes back to the drive list (/mnt itself is not a drive).
                    if (up == null || (SlashPaths && up == "/mnt") || (SlashPaths && !up.StartsWith("/mnt/", StringComparison.Ordinal))) up = null;
                    Go(up);
                }
                Button(head, "Up", Up, 60f);
                Button(head, "Drives", () => Go(null), 70f);
                where = Text(head, "", 12, TextAlignmentOptions.MidlineLeft);
                where.overflowMode = TextOverflowModes.Ellipsis;
                where.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
                Go(start);
                return root;
            }
        }

        /// <summary>SAI 1's per-tool brush settings and its brush panel. Seeded from
        /// SAI's own C:\PaintToolSAI\toolnrm\NN.ini. Slots in SAI's tile order: Pencil AirBrush Brush Water Color
        /// Marker Eraser Legacy Pen. The stroke engine reads Size, Density, Edge and the shape; Mode, Min Size (pressure),
        /// texture, Blending, Dilution, Persistence, Keep Opacity and the advanced settings are kept per tool and shown as
        /// SAI does, and wait for the mixing engine (measured in SAI first) and Wintab pressure. Replaces Paint.Kit's
        /// static arrays (Kit's bodies forward here: a changed static array initializer is a rude EnC edit).</summary>
        internal static class BrushSet
        {
            public sealed class P
            {
                public string Name, Icon, Key;
                public float Size;
                public int Mul = 1, Mode, Edge = 3, MinSize, Shape, ShapeVal = 50, Texture, TexVal = 95;
                public float Density = 1f;
                public int Blend, Dilution, Persistence, Quality = 1, EdgeHard, MinDens, MaxDens = 100, Feel = 100;
                public bool KeepOpacity, Mixing, Legacy, PrsDens, PrsSize = true, PrsBlend;
            }

            public static readonly P[] Tools =
            {
                new P { Name = "Pencil", Icon = "pencil", Key = "N", Size = 1f, Edge = 3, Density = 1f, MinSize = 0, Quality = 1 },
                new P { Name = "AirBrush", Icon = "airbrush", Key = "B", Size = 50f, Edge = 0, Density = 0.5f, MinSize = 50, Quality = 1, PrsDens = true },
                new P { Name = "Brush", Icon = "brush", Key = "V", Size = 50f, Edge = 3, Density = 1f, MinSize = 50, Quality = 4, Mixing = true,
                    Blend = 50, Dilution = 0, Persistence = 80, PrsDens = true, PrsBlend = true },
                new P { Name = "Water Color", Icon = "watercolor", Key = "C", Size = 50f, Edge = 3, Density = 1f, MinSize = 60, Quality = 2, Mixing = true,
                    Blend = 50, Dilution = 50, Persistence = 80, KeepOpacity = true, PrsDens = true, PrsBlend = true },
                new P { Name = "Marker", Icon = "marker", Key = "", Size = 40f, Edge = 3, Density = 1f, MinSize = 50, Quality = 4, Mixing = true,
                    Blend = 50, Dilution = 100, Persistence = 80, PrsDens = true, PrsBlend = true },
                new P { Name = "Eraser", Icon = "eraser", Key = "E", Size = 20f, Edge = 3, Density = 1f, MinSize = 100, Quality = 1 },
                new P { Name = "Legacy Pen", Icon = "legacypen", Key = "", Size = 1f, Edge = 3, Density = 1f, MinSize = 0, Legacy = true, PrsSize = false },
            };
            public const int EraserSlot = 5;
            public static readonly string[] Muls = { "x0.1", "x1.0", "x10.0" };
            private static readonly float[] MulOf = { 0.1f, 1f, 10f };
            /// <summary>SAI-style brush blend modes. The available modes need validation against
            /// the painting tools; the stroke engine currently paints Normal only.</summary>
            public static readonly string[] Modes = { "Normal", "Multiply", "Screen", "Overlay", "Luminosity", "Shade", "Lumi & Shade", "Binary" };
            public static readonly string[] Qualities = { "1 (Fastest)", "2", "3", "4 (Smoothest)" };
            public static bool AdvOpen = true;
            private static int held = -1;
            private const string ContentName = "brush-content";

            public static int Index()
            {
                if (Paint.Current == Paint.Tool.Eraser) return EraserSlot;
                if (Paint.Current != Paint.Tool.Brush) return -1;
                int on = Mathf.Clamp(Paint.Kit.On, 0, Tools.Length - 1);
                return on == EraserSlot ? 2 : on;
            }

            /// <summary>Swaps Paint.Size in and out as the tool changes, by any route (tile, key, Tool Shift).</summary>
            public static void Track()
            {
                int i = Index();
                if (i < 0 || i == held) return;
                if (held >= 0) Tools[held].Size = Paint.Size;
                held = i;
                Paint.Size = Tools[i].Size;
            }

            /// <summary>Sets the engine's tip from the current tool (before every stroke).</summary>
            public static void Apply()
            {
                Track();
                int i = Index();
                if (i < 0) return;
                P p = Tools[i];
                KanimPaint.Tip.Edge = p.Legacy ? 3 : p.Edge;
                KanimPaint.Tip.Density = p.Density;
                Paint.Round = !IsSquare(p);
                KanimPaint.Tip.SquareTurn = IsSquare(p) && Paint.SquareUpright ? Paint.UprightTurn(KanimPaint.Current) : 0f;
                // The shape and texture lists are SAI's (brushform.conf / brushtex.conf); (square) is ours, last.
                KanimPaint.Tip.Shape = p.Legacy || IsSquare(p) ? 0 : p.Shape;
                KanimPaint.Tip.ShapeVal = p.ShapeVal / 100f;
                KanimPaint.Tip.Texture = p.Legacy ? 0 : Mathf.Clamp(p.Texture, 0, Textures.Length - 1);
                KanimPaint.Tip.TexVal = p.TexVal / 100f;
            }

            /// <summary>SAI's brush shapes (brushform.conf), then our pixel-art (square), and its brush textures
            /// (brushtex.conf; the layer Paint Effects papers are a separate list, papertex.conf).</summary>
            // Properties, not initialised fields: a hot reload never runs a new static initializer.
            public static string[] Shapes => new[] { "(simple circle)", "Spread", "Spread&Noise", "Bristle", "Flat Bristle", "(square)" };
            public static string[] Textures => new[] { "(no texture)", "Paper", "Canvas" };
            public static bool IsSquare(P p) => p.Shape == Shapes.Length - 1;

            /// <summary>The brush cursor's shape for the current tool (the ring is drawn before any stroke has run Apply).</summary>
            public static bool CursorRound()
            {
                int i = Index();
                return i < 0 ? Paint.Round : !IsSquare(Tools[i]);
            }

            public static void Pick(int i)
            {
                Sai.ViewTool = 0;
                if (i == EraserSlot) Paint.Current = Paint.Tool.Eraser;
                else { Paint.Kit.On = i; Paint.Current = Paint.Tool.Brush; }
            }

            public static string Key()
            {
                int i = Index();
                if (i < 0) return "-";
                P p = Tools[i];
                return i + "/" + p.Mul + "/" + p.Mode + "/" + p.Edge + "/" + p.Density + "/" + p.Shape + "/" + p.Texture + "/" + p.KeepOpacity + "/" + p.Quality
                    + "/" + p.PrsDens + p.PrsSize + p.PrsBlend + "/" + AdvOpen;
            }

            // The size slider runs on a log scale; the multiplier moves its range (x0.1: 0.1..50, x1.0: 0.7..500,
            // x10.0: 7..500, the engine's cap).
            private static float Lo(P p) => p.Mul == 0 ? 0.1f : p.Mul == 1 ? 0.7f : 7f;
            private static float Hi(P p) => p.Mul == 0 ? 50f : 500f;
            private static float SizeOf(P p, float t)
            {
                float v = Lo(p) * Mathf.Pow(Hi(p) / Lo(p), Mathf.Clamp01(t));
                return v < 1f ? Mathf.Round(v * 100f) / 100f : v < 10f ? Mathf.Round(v * 10f) / 10f : Mathf.Round(v);
            }
            private static float SliderOf(P p, float size) => Mathf.Log(Mathf.Clamp(size, Lo(p), Hi(p)) / Lo(p)) / Mathf.Log(Hi(p) / Lo(p));

            /// <summary>Turns the BRUSH panel's plain list into a scrolling one. Returns the list to build into; a list already converted comes back as is.</summary>
            public static RectTransform Scroller(RectTransform list)
            {
                if (list == null || list.name == ContentName) return list;
                Transform body = list.parent;
                list.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(list.gameObject);
                return ScrollBox(body, 0f, 10f, ContentName, 4, 3f);
            }

            /// <summary>A framed vertical scroll box: <paramref name="height"/> 0 fills the parent, otherwise it is a
            /// list row that tall. Returns the content list.</summary>
            public static RectTransform ScrollBox(Transform parent, float height, float bar, string name, int pad, float spacing)
            {
                RectTransform frame = Box(parent, name + "-frame", height > 0f ? Skin.Edge : Color.clear, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                if (height > 0f) frame.gameObject.AddComponent<LayoutElement>().preferredHeight = height;
                RectTransform view = Box(frame, "view", height > 0f ? Skin.Face : Color.clear, Vector2.zero, Vector2.one,
                    height > 0f ? Vector2.one : Vector2.zero, height > 0f ? -Vector2.one : Vector2.zero);
                view.gameObject.AddComponent<RectMask2D>();
                RectTransform content = Sai.Node(view, name);
                content.anchorMin = new Vector2(0, 1); content.anchorMax = Vector2.one; content.pivot = new Vector2(0.5f, 1f);
                content.offsetMin = content.offsetMax = Vector2.zero;
                Sai.VList(content, pad, spacing);
                content.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
                var scroll = view.gameObject.AddComponent<ScrollRect>();
                scroll.content = content; scroll.viewport = view;
                scroll.horizontal = false; scroll.movementType = ScrollRect.MovementType.Clamped;
                scroll.scrollSensitivity = 24f;
                VScroll(frame, scroll, Skin.Pane, Skin.Edge, bar);
                return content;
            }

            /// <summary>SAI's tile grid, four across in a two-row scroll box: Pencil AirBrush Brush Water Color / Marker
            /// Eraser SelPen SelEras / Bucket Legacy Pen.</summary>
            public static void Tiles(KanimStudioScreen screen, RectTransform tools, int ki)
            {
                RectTransform grid = ScrollBox(tools, 2 * 36f + 3f, 10f, "tiles", 0, 1f);
                bool view0 = Sai.ViewTool == 0;
                RectTransform row = null;
                int n = 0;
                void Next() { if (n++ % 4 == 0) row = Sai.HRow(grid, 36f, 1f); }
                for (int k = 0; k < Tools.Length; k++)
                {
                    if (k == EraserSlot + 1) // SelPen, SelEras, Bucket sit between the Eraser and the Legacy Pen
                    {
                        Next(); Icons.Tile(row, "SelPen", "selpen", () => { Sai.ViewTool = 0; Paint.Current = Paint.Tool.Select; Paint.SelTools.Shape = 3; Paint.Sync(screen); },
                            view0 && Paint.Current == Paint.Tool.Select && Paint.SelTools.Shape == 3);
                        Next(); Icons.Tile(row, "SelEras", "seleras", () => { Sai.ViewTool = 0; Paint.Current = Paint.Tool.Select; Paint.SelTools.Shape = 4; Paint.Sync(screen); },
                            view0 && Paint.Current == Paint.Tool.Select && Paint.SelTools.Shape == 4);
                        Next(); Icons.Tile(row, "Bucket", "bucket", () => { Sai.ViewTool = 0; Paint.Current = Paint.Tool.Bucket; Paint.Sync(screen); },
                            view0 && Paint.Current == Paint.Tool.Bucket);
                    }
                    int kk = k;
                    Next(); Icons.Tile(row, Tools[k].Name, Tools[k].Icon, () => { Pick(kk); Paint.Sync(screen); }, view0 && ki == k);
                }
                while (n % 4 != 0) { n++; Icons.Blank(row, 0f); }
            }

            /// <summary>SAI 1's brush panel for paint tool slot <paramref name="ki"/>, in SAI's order (shot #23).</summary>
            public static void Build(KanimStudioScreen screen, RectTransform brush, int ki)
            {
                P p = Tools[ki];
                System.Action sync = () => Paint.Sync(screen);
                if (!p.Legacy)
                {
                    // The blend mode, then the edge buttons, soft at the left to hard at the right.
                    RectTransform mr = Sai.HRow(brush, 20f, 2f);
                    Thin.Combo(mr, 68f, () => Items(Modes, v => p.Mode = v, sync)).text = Modes[p.Mode];
                    Sai.Node(mr, "pad").gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
                    for (int e = 0; e < 4; e++)
                    {
                        int ee = e;
                        Icons.IconBtn(mr, "edge" + e, () => { p.Edge = ee; sync(); }, 20f, p.Edge == e);
                    }
                }
                RectTransform sr = Sai.HRow(brush, 18f, 2f);
                Thin.Combo(sr, 52f, () => Items(Muls, v => { p.Mul = v; Paint.Size = Mathf.Clamp(Paint.Size, Lo(p), Hi(p)); }, sync)).text = Muls[p.Mul];
                Sai.Slider(sr, "Size", 0f, 1f, 0f, () => SliderOf(p, Paint.Size), v => Paint.Size = SizeOf(p, v), v => sync(), v => $"{SizeOf(p, v):0.##}");
                Sai.Slider(brush, "Min Size", 0f, 100f, 1f, () => p.MinSize, v => p.MinSize = Mathf.RoundToInt(v), null, v => $"{v:0}%");
                Sai.Slider(brush, p.Legacy ? "Opacity" : "Density", 0f, 100f, 1f, () => p.Density * 100f, v => p.Density = v / 100f, null, v => $"{v:0}");
                if (!p.Legacy)
                {
                    // The brush shape (SAI's (simple circle); the square tip is a kanim addition for pixel art) and the
                    // texture, each with its strength.
                    string[] shapes = Shapes;
                    RectTransform br = Sai.HRow(brush, 18f, 2f);
                    Thin.Combo(br, 104f, () => Items(shapes, v => p.Shape = v, sync)).text = shapes[Mathf.Clamp(p.Shape, 0, shapes.Length - 1)];
                    Sai.Slider(br, "", 0f, 100f, 1f, () => p.ShapeVal, v => p.ShapeVal = Mathf.RoundToInt(v), null, v => $"{v:0}");
                    if (IsSquare(p))
                    {
                        // the upright toggle sits with the square tip it belongs to (it was on the bar).
                        RectTransform ur = Sai.HRow(brush, 18f, 2f);
                        Sai.Check(ur, "Upright square", Paint.SquareUpright, () =>
                        {
                            Paint.SquareUpright = !Paint.SquareUpright;
                            LiveLog.Write("studio brush: square tip " + (Paint.SquareUpright ? "upright on screen" : "on the layer's pixels"));
                            sync();
                        });
                        Tips.Set(ur.GetChild(ur.childCount - 1).GetComponentInChildren<TMP_Text>(), "Square brush: upright on screen, or (off) on the layer's own pixel grid, which turns with a turned layer");
                    }
                    string[] tex = Textures;
                    RectTransform tr = Sai.HRow(brush, 18f, 2f);
                    Thin.Combo(tr, 104f, () => Items(tex, v => p.Texture = v, sync)).text = tex[Mathf.Clamp(p.Texture, 0, tex.Length - 1)];
                    Sai.Slider(tr, "", 0f, 100f, 1f, () => p.TexVal, v => p.TexVal = Mathf.RoundToInt(v), null, v => $"{v:0}");
                }
                if (p.Mixing)
                {
                    Sai.Slider(brush, "Blending", 0f, 100f, 1f, () => p.Blend, v => p.Blend = Mathf.RoundToInt(v), null, v => $"{v:0}");
                    Sai.Slider(brush, "Dilution", 0f, 100f, 1f, () => p.Dilution, v => p.Dilution = Mathf.RoundToInt(v), null, v => $"{v:0}");
                    Sai.Slider(brush, "Persistence", 0f, 100f, 1f, () => p.Persistence, v => p.Persistence = Mathf.RoundToInt(v), null, v => $"{v:0}");
                    RectTransform kr = Sai.HRow(brush, 18f, 2f);
                    Sai.Check(kr, "Keep Opacity", p.KeepOpacity, () => { p.KeepOpacity = !p.KeepOpacity; sync(); });
                }
                if (p.Legacy) return;
                RectTransform ah = Sai.HRow(brush, 18f, 4f);
                Sai.Btn(ah, AdvOpen ? "-" : "+", () => { AdvOpen = !AdvOpen; sync(); }, 18f);
                Sai.Txt(ah, "Advanced Settings", 0f);
                if (!AdvOpen) return;
                RectTransform qr = Sai.HRow(brush, 18f, 4f);
                Sai.Txt(qr, "Quality", 56f);
                Thin.Combo(qr, 96f, () => Items(Qualities, v => p.Quality = v + 1, sync)).text = Qualities[Mathf.Clamp(p.Quality - 1, 0, 3)];
                Sai.Slider(brush, "Edge Hardness", 0f, 100f, 1f, () => p.EdgeHard, v => p.EdgeHard = Mathf.RoundToInt(v), null, v => $"{v:0}");
                Sai.Slider(brush, "Min Density", 0f, 100f, 1f, () => p.MinDens, v => p.MinDens = Mathf.RoundToInt(v), null, v => $"{v:0}");
                Sai.Slider(brush, "Max Dens Prs.", 1f, 100f, 1f, () => p.MaxDens, v => p.MaxDens = Mathf.RoundToInt(v), null, v => $"{v:0}%");
                Sai.Slider(brush, "Hard <-> Soft", 1f, 100f, 1f, () => p.Feel, v => p.Feel = Mathf.RoundToInt(v), null, v => $"{v:0}");
                RectTransform pr = Sai.HRow(brush, 18f, 0f);
                Sai.Txt(pr, "Press:", 40f);
                Sai.Check(pr, "Dens", p.PrsDens, () => { p.PrsDens = !p.PrsDens; sync(); });
                Sai.Check(pr, "Size", p.PrsSize, () => { p.PrsSize = !p.PrsSize; sync(); });
                Sai.Check(pr, "Blend", p.PrsBlend, p.Mixing ? () => { p.PrsBlend = !p.PrsBlend; sync(); } : (System.Action)null);
                // Three checks after the label leave ~44 px each: one line, a size smaller (shot g197: "Blend" wrapped).
                foreach (TextMeshProUGUI t in pr.GetComponentsInChildren<TextMeshProUGUI>()) { t.enableWordWrapping = false; t.fontSize = 11; }
            }

            private static (string text, System.Action act)[] Items(string[] names, System.Action<int> set, System.Action after)
            {
                var items = new (string text, System.Action act)[names.Length];
                for (int i = 0; i < names.Length; i++)
                {
                    int ii = i;
                    items[i] = (names[i], () => { set(ii); after(); });
                }
                return items;
            }
        }

        /// <summary>SAI's custom colour swatches: a scrolling
        /// grid of slots, empty ones shown as a checker. A click picks a slot (and its colour, if set); a right click opens
        /// SAI's slot menu, Cancel (clear the slot) and Set (store the current colour), plus our Add Page Colours (fill the
        /// empty slots from the current page's palette, the studio's old auto swatch row). Kept in
        /// livedev-studio-swatches.txt under the game's data folder as "slot=RRGGBB" lines (previous file kept as .bak).</summary>
        internal static class CustomSwatches
        {
            private const int Cols = 12, Rows = 16, ShownRows = 4;
            private const float Cell = 13f;
            private static Color32?[] slots;
            private static int picked = -1;
            private static int stamp;
            private static readonly List<(RectTransform cell, int slot)> cells = new List<(RectTransform cell, int slot)>();
            private static string PathOf => System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, "livedev-studio-swatches.txt");

            /// <summary>Changes with every edit, for Paint.Sync's colour panel key.</summary>
            public static string Key() => stamp + "|" + picked;

            private static void Load()
            {
                if (slots != null) return;
                slots = new Color32?[Cols * Rows];
                try
                {
                    if (!System.IO.File.Exists(PathOf))
                    {
                        // First use: SAI starts empty; ours starts with the old basic row so nothing is lost.
                        Color32[] seed = { new Color32(0, 0, 0, 255), new Color32(255, 255, 255, 255), new Color32(128, 128, 128, 255),
                            new Color32(220, 50, 47, 255), new Color32(240, 140, 30, 255), new Color32(240, 220, 60, 255),
                            new Color32(80, 180, 70, 255), new Color32(50, 110, 220, 255) };
                        for (int i = 0; i < seed.Length; i++) slots[i] = seed[i];
                        return;
                    }
                    foreach (string line in System.IO.File.ReadAllLines(PathOf))
                    {
                        int eq = line.IndexOf('=');
                        if (line.StartsWith("#") || eq < 1) continue;
                        if (!int.TryParse(line.Substring(0, eq), out int i) || i < 0 || i >= slots.Length) continue;
                        string hex = line.Substring(eq + 1).Trim();
                        if (hex.Length == 6 && int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int v))
                            slots[i] = new Color32((byte)(v >> 16), (byte)(v >> 8), (byte)v, 255);
                    }
                }
                catch (Exception ex) { LiveLog.Write("studio swatches: load failed: " + ex.Message); }
            }

            private static void Save()
            {
                try
                {
                    var sb = new System.Text.StringBuilder("# LiveDev Kanim Studio custom swatches: slot=RRGGBB\n");
                    for (int i = 0; i < slots.Length; i++)
                        if (slots[i] is Color32 c) sb.Append(i).Append('=').Append($"{c.r:X2}{c.g:X2}{c.b:X2}").Append('\n');
                    string path = PathOf, tmp = path + ".tmp";
                    System.IO.File.WriteAllText(tmp, sb.ToString());
                    if (System.IO.File.Exists(path)) System.IO.File.Replace(tmp, path, path + ".bak");
                    else System.IO.File.Move(tmp, path);
                }
                catch (Exception ex) { LiveLog.Write("studio swatches: save failed: " + ex.Message); }
            }

            private static void Changed(KanimStudioScreen screen, string what)
            {
                Save();
                stamp++;
                LiveLog.Write("studio swatches: " + what);
                Paint.Sync(screen);
            }

            /// <summary>The grid, under <paramref name="parent"/> (the COLOUR panel), scrolled to the picked slot.</summary>
            public static void Build(KanimStudioScreen screen, RectTransform parent)
            {
                Load();
                cells.Clear();
                RectTransform frame = Box(parent, "custom-swatches", Skin.Edge, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                // min = preferred, so the COLOUR column cannot squeeze
                // the grid below ShownRows whole rows.
                var frameLe = frame.gameObject.AddComponent<LayoutElement>();
                frameLe.minHeight = frameLe.preferredHeight = ShownRows * (Cell + 1f) + 3f;
                RectTransform view = Box(frame, "in", Skin.Face, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                view.gameObject.AddComponent<RectMask2D>();
                var go = new GameObject("rows", typeof(RectTransform));
                go.layer = 5;
                var content = (RectTransform)go.transform;
                content.SetParent(view, false);
                content.anchorMin = new Vector2(0, 1); content.anchorMax = Vector2.one; content.pivot = new Vector2(0.5f, 1f);
                content.offsetMin = content.offsetMax = Vector2.zero;
                var lay = go.AddComponent<VerticalLayoutGroup>();
                lay.spacing = 1f; lay.padding = new RectOffset(1, 1, 1, 1);
                lay.childControlWidth = true; lay.childControlHeight = true;
                lay.childForceExpandWidth = false; lay.childForceExpandHeight = false;
                go.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
                var scroll = view.gameObject.AddComponent<ScrollRect>();
                scroll.content = content; scroll.viewport = view;
                scroll.horizontal = false; scroll.movementType = ScrollRect.MovementType.Clamped;
                scroll.scrollSensitivity = Cell + 1f;
                VScroll(frame, scroll, Skin.Pane, Skin.Edge, 12f);
                for (int r = 0; r < Rows; r++)
                {
                    RectTransform row = Sai.HRow(content, Cell, 1f);
                    for (int k = 0; k < Cols; k++)
                    {
                        int i = r * Cols + k;
                        RectTransform b = Box(row, "slot", i == picked ? Skin.SelEdge : Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                        var le = b.gameObject.AddComponent<LayoutElement>();
                        le.minWidth = le.preferredWidth = Cell;
                        if (slots[i] is Color32 c) Box(b, "c", c, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one).GetComponent<Image>().raycastTarget = false;
                        else
                        {
                            var cg = new GameObject("empty", typeof(RectTransform));
                            cg.layer = 5;
                            var crt = (RectTransform)cg.transform;
                            crt.SetParent(b, false);
                            Fill(crt, 1, 1, -1, -1);
                            var ri = cg.AddComponent<RawImage>();
                            ri.texture = Icons.Get("checker");
                            ri.raycastTarget = false;
                        }
                        var btn = b.gameObject.AddComponent<Button>();
                        btn.transition = Selectable.Transition.None;
                        btn.navigation = new Navigation { mode = Navigation.Mode.None };
                        btn.onClick.AddListener(() => Pick(screen, i));
                        cells.Add((b, i));
                    }
                }
                // The view rests on whole rows only: the picked row second from the top (was centred, a half-row offset
                // with 4 rows shown that cut the top and bottom rows), and every wheel or drag snaps to the nearest row.
                int rowOn = picked >= 0 ? picked / Cols : 0;
                int top = Mathf.Clamp(rowOn - 1, 0, Rows - ShownRows);
                scroll.verticalNormalizedPosition = 1f - (float)top / (Rows - ShownRows);
                scroll.onValueChanged.AddListener(_ => SnapRows(content));
            }

            /// <summary>Snaps the swatch rows to a whole row (row pitch Cell + 1 px).</summary>
            private static void SnapRows(RectTransform content)
            {
                if (content == null) return;
                Vector2 at = content.anchoredPosition;
                float y = Mathf.Round(at.y / (Cell + 1f)) * (Cell + 1f);
                if (Mathf.Abs(y - at.y) > 0.01f) content.anchoredPosition = new Vector2(at.x, y);
            }

            private static void Pick(KanimStudioScreen screen, int i)
            {
                picked = i;
                stamp++;
                if (slots[i] is Color32 c)
                {
                    ColourPair.Transparent = false;
                    Paint.Colour = c;
                    UnityEngine.Color.RGBToHSV(c, out Paint.H, out Paint.S, out Paint.V);
                }
                Paint.Sync(screen);
            }

            /// <summary>From Paint.Tick: a right click on a slot picks it and opens the slot menu. True when it did.</summary>
            public static bool RightClick(KanimStudioScreen screen, Vector2 mouse)
            {
                foreach (var (cell, i) in cells)
                {
                    if (cell == null || !cell.gameObject.activeInHierarchy || !RectTransformUtility.RectangleContainsScreenPoint(cell, mouse, null)) continue;
                    // the slot must also be inside the scroll view, not a row scrolled out of it
                    var view = cell.parent?.parent?.parent as RectTransform;
                    if (view != null && !RectTransformUtility.RectangleContainsScreenPoint(view, mouse, null)) continue;
                    picked = i;
                    stamp++;
                    Paint.Sync(screen);
                    int slot = i;
                    Thin.Menu(cell, new (string, System.Action)[]
                    {
                        ("Cancel (X)", slots[slot] != null ? () => { slots[slot] = null; Changed(screen, "cleared slot " + slot); } : (System.Action)null),
                        ("Set (S)", () =>
                        {
                            Color32 c = Paint.Colour;
                            slots[slot] = new Color32(c.r, c.g, c.b, 255);
                            Changed(screen, $"slot {slot} = #{c.r:X2}{c.g:X2}{c.b:X2}");
                        }),
                        ("Add Page Colours", KanimPaint.Current != null ? () =>
                        {
                            int n = 0, at = 0;
                            foreach (Color32 p in KanimPaint.PagePalette(14))
                            {
                                bool have = false;
                                foreach (Color32? q in slots) if (q is Color32 h && h.r == p.r && h.g == p.g && h.b == p.b) { have = true; break; }
                                if (have) continue;
                                while (at < slots.Length && slots[at] != null) at++;
                                if (at >= slots.Length) break;
                                slots[at] = new Color32(p.r, p.g, p.b, 255);
                                n++;
                            }
                            Changed(screen, "added " + n + " page colours");
                        } : (System.Action)null),
                    });
                    return true;
                }
                return false;
            }
        }

        /// <summary>SAI's colour pair buttons: the curved arrow at
        /// the top right swaps primary and secondary (Color > Exchange Primary / Secondary Color, X), the small checker at the
        /// bottom left switches to the transparent colour (Exchange Normal / Transparent Color, -): the paint tools then lay
        /// down transparency with their own tip, as SAI does, and the front swatch shows a checker. A new nested type, so EnC
        /// adds it.</summary>
        internal static class ColourPair
        {
            public static bool Transparent;
            public static Image BackSwatch;
            private static GameObject checker;

            public static void Swap(KanimStudioScreen s)
            {
                Color32 was = Paint.Colour;
                Paint.Colour = Keys.Back;
                Keys.Back = was;
                UnityEngine.Color.RGBToHSV(Paint.Colour, out Paint.H, out Paint.S, out Paint.V);
                Transparent = false;
                Paint.Sync(s);
            }

            public static void Toggle(KanimStudioScreen s)
            {
                Transparent = !Transparent;
                KanimStudio.Last = Transparent ? "transparent colour: the paint tools erase with their own tip (- or the checker button goes back)" : "normal colour";
                Paint.Sync(s);
            }

            private static void Small(RectTransform parent, string icon, Vector2 anchor, Vector2 min, Vector2 max, System.Action click, bool on)
            {
                RectTransform o = Box(parent, icon + "-btn", on ? Skin.SelEdge : Skin.Edge, anchor, anchor, min, max);
                RectTransform face = Box(o, "face", on ? Skin.Sel : Skin.Pane, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                var b = o.gameObject.AddComponent<Button>();
                b.targetGraphic = face.GetComponent<Image>();
                b.navigation = new Navigation { mode = Navigation.Mode.None };
                b.onClick.AddListener(() => click());
                var go = new GameObject("icon", typeof(RectTransform));
                go.layer = 5;
                var rt = (RectTransform)go.transform;
                rt.SetParent(face, false);
                Fill(rt, 0, 0, 0, 0);
                var ri = go.AddComponent<RawImage>();
                ri.texture = Icons.Get(icon);
                ri.raycastTarget = false;
            }

            /// <summary>Adds the two buttons and the checker overlay to the tool box's colour pair.</summary>
            public static void Build(KanimStudioScreen s, RectTransform cbox, RectTransform front)
            {
                var go = new GameObject("checker", typeof(RectTransform));
                go.layer = 5;
                var rt = (RectTransform)go.transform;
                rt.SetParent(front, false);
                Fill(rt, 1, 1, -1, -1);
                var ri = go.AddComponent<RawImage>();
                ri.texture = Icons.Get("checker");
                ri.raycastTarget = false;
                checker = go;
                Small(cbox, "swap", new Vector2(0, 1), new Vector2(36, -12), new Vector2(48, 0), () => Swap(s), false);
                Small(cbox, "transparent", Vector2.zero, new Vector2(0, 12), new Vector2(12, 24), () => Toggle(s), Transparent);
                Show();
            }

            /// <summary>Every Paint.Sync: the back swatch follows Keys.Back, the checker follows Transparent.</summary>
            public static void Show()
            {
                if (BackSwatch != null) BackSwatch.color = Keys.Back;
                if (checker != null) checker.SetActive(Transparent);
            }
        }

        /// <summary>The Options dialog's values (SAI Others > Options), kept in livedev-studio-options.txt under the game's
        /// data folder as "name=value" lines (the previous file is kept as .bak). A nested type so EnC can add it.</summary>
        internal static class Options
        {
            private static int maxW = 2048, maxH = 2048, keep = KanimBackup.Keep, shiftDelay = 250, ctrlDelay = 300;
            private static bool toolShift = true, forceShift = true, loaded;

            public static int MaxW { get { Load(); return maxW; } }
            public static int MaxH { get { Load(); return maxH; } }
            public static int Keep { get { Load(); return keep; } }
            public static bool ToolShift { get { Load(); return toolShift; } }
            public static bool ForceShift { get { Load(); return forceShift; } }
            public static int ShiftDelay { get { Load(); return shiftDelay; } }
            public static int CtrlDelay { get { Load(); return ctrlDelay; } }

            private static string PathOf => System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, "livedev-studio-options.txt");

            public static string Line() =>
                $"max canvas {maxW}x{maxH}, backups {keep}, tool shift {(toolShift ? "on" : "off")}{(forceShift ? " (force on paint)" : "")} {shiftDelay} ms, ctrl {ctrlDelay} ms";

            private static void Load()
            {
                if (loaded) return;
                loaded = true;
                try
                {
                    if (!System.IO.File.Exists(PathOf)) return;
                    foreach (string line in System.IO.File.ReadAllLines(PathOf))
                    {
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                        bool on = v == "1" || v == "true";
                        int.TryParse(v, out int n);
                        switch (k)
                        {
                            case "maxW": if (n >= 16 && n <= 8192) maxW = n; break;
                            case "maxH": if (n >= 16 && n <= 8192) maxH = n; break;
                            case "keep": if (n >= 1 && n <= 500) keep = n; break;
                            case "toolShift": toolShift = on; break;
                            case "forceShift": forceShift = on; break;
                            case "shiftDelay": if (n >= 0 && n <= 5000) shiftDelay = n; break;
                            case "ctrlDelay": if (n >= 0 && n <= 5000) ctrlDelay = n; break;
                        }
                    }
                }
                catch (Exception ex) { LiveLog.Write("studio options: read failed: " + ex.Message); }
            }

            /// <summary>Checks the dialog's texts and saves them; null on success, else what is wrong (nothing changes).</summary>
            public static string Set(string w, string h, string kept, bool shiftOn, bool force, string shiftMs, string ctrlMs)
            {
                Load();
                static bool In(string text, int lo, int hi, out int n) => int.TryParse(text.Trim(), out n) && n >= lo && n <= hi;
                if (!In(w, 16, 8192, out int nw) || !In(h, 16, 8192, out int nh)) return "maximum canvas size: whole pixels, 16 to 8192";
                if (!In(kept, 1, 500, out int nk)) return "backups kept: 1 to 500";
                if (!In(shiftMs, 0, 5000, out int ns)) return "tool shift delay: 0 to 5000 msec";
                if (!In(ctrlMs, 0, 5000, out int nc)) return "ctrl delay: 0 to 5000 msec";
                string text = $"# LiveDev Kanim Studio options (Others > Options)\nmaxW={nw}\nmaxH={nh}\nkeep={nk}\ntoolShift={(shiftOn ? 1 : 0)}\nforceShift={(force ? 1 : 0)}\nshiftDelay={ns}\nctrlDelay={nc}\n";
                try
                {
                    string path = PathOf, tmp = path + ".tmp";
                    System.IO.File.WriteAllText(tmp, text);
                    if (System.IO.File.Exists(path)) System.IO.File.Replace(tmp, path, path + ".bak");
                    else System.IO.File.Move(tmp, path);
                }
                catch (Exception ex) { return "options: write failed: " + ex.Message; }
                maxW = nw; maxH = nh; keep = nk; toolShift = shiftOn; forceShift = force; shiftDelay = ns; ctrlDelay = nc;
                return null;
            }
        }

        /// <summary>Ctrl+drag on the desk moves the selected layer, or the selection's pixels (SAI: Ctrl with any tool),
        /// once Ctrl has been held for Options.CtrlDelay msec; a quick Ctrl+key chord never starts it. It is a transform
        /// (KanimPaint.Ops) that only moves and is applied on release, so it undoes as one step. From Paint.Tick.</summary>
        internal static class CtrlMove
        {
            private static float since = -1f;
            private static Vector2 from;

            /// <summary>Called every frame with Ctrl's state; remembers when it went down.</summary>
            public static void Track(bool ctrl)
            {
                if (!ctrl) since = -1f;
                else if (since < 0f) since = Time.unscaledTime;
            }

            public static bool Ready => since >= 0f && (Time.unscaledTime - since) * 1000f >= Options.CtrlDelay;

            public static bool Down(KanimStudioScreen s, Vector2 world)
            {
                LayerOps.StartTransform(s);
                if (!KanimPaint.Ops.Active) return false;
                if (!KanimPaint.WorldToTexel(world, out from)) { KanimPaint.Ops.Cancel(); return false; }
                return true;
            }

            public static void Drag(Vector2 world)
            {
                if (!KanimPaint.Ops.Active || !KanimPaint.WorldToTexel(world, out Vector2 m)) return;
                KanimPaint.Ops.Offset = new Vector2(Mathf.Round(m.x - from.x), Mathf.Round(m.y - from.y));
                KanimPaint.Ops.Render();
            }

            public static void Up()
            {
                if (!KanimPaint.Ops.Active) return;
                Vector2 by = KanimPaint.Ops.Offset;
                if (by == Vector2.zero) { KanimPaint.Ops.Cancel(); KanimStudio.Last = "ctrl+drag: not moved"; return; }
                KanimStudio.Last = $"ctrl+drag: moved {by.x:0},{by.y:0} texel(s), {KanimPaint.Ops.Apply()} texel(s) changed";
            }
        }

        private void AskLoad()
        {
            List<(string name, System.DateTime when)> files = KanimStudio.ProjectFiles();
            var named = new HashSet<string>(files.Select(f => f.name));
            List<KanimStudio.Project> mods = KanimStudio.Projects().Where(p => !named.Contains(p.Name)).ToList();
            int shown = Math.Min(files.Count, 12), shownMods = Math.Min(mods.Count, Math.Max(4, 14 - shown));
            RectTransform body = Column(Popup("Open project", 120 + 32 * Math.Max(1, shown + shownMods) + (mods.Count > 0 ? 80 : 0)));
            if (files.Count == 0) Text(body, "No project yet: use New or Copy from game.", 14, TextAlignmentOptions.Left);
            for (int i = 0; i < shown; i++)
            {
                (string name, System.DateTime when) f = files[i];
                Button(body, f.name + ".kstudio   " + f.when.ToString("yyyy-MM-dd HH:mm"), () => LoadProject(f.name), 420f);
            }
            if (files.Count > shown) Text(body, (files.Count - shown) + " more not shown", 12, TextAlignmentOptions.Left);
            if (mods.Count > 0)
            {
                Text(body, "In mods (opens as a new project):", 13, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 18;
                // a filter, and the studio's own kanims (KanimStudio.Tagged) apart from other mods' art.
                TMP_InputField filter = Input(body, "");
                RectTransform kinds = Box(body, "kinds", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                kinds.gameObject.AddComponent<LayoutElement>().preferredHeight = 26;
                var kr = kinds.gameObject.AddComponent<HorizontalLayoutGroup>();
                kr.spacing = 6; kr.childForceExpandWidth = false; kr.childForceExpandHeight = false; kr.childAlignment = TextAnchor.MiddleLeft;
                var entries = new List<(GameObject go, string key, bool studio)>();
                for (int i = 0; i < mods.Count; i++)
                {
                    KanimStudio.Project p = mods[i];
                    bool studio = KanimStudio.Tagged(p.Mod, p.Name);
                    Button(body, (studio ? "[studio]  " : "") + p.Mod + " / " + p.Name + (p.Keys ? "  (keys)" : ""), () => LoadFromMod(p.Name), 420f);
                    entries.Add((body.GetChild(body.childCount - 1).gameObject, (p.Mod + " " + p.Name).ToLowerInvariant(), studio));
                }
                TextMeshProUGUI more = Text(body, "", 12, TextAlignmentOptions.Left);
                more.gameObject.AddComponent<LayoutElement>().preferredHeight = 16;
                string[] kindNames = { "All", "Studio-made", "Other mods" };
                int[] kind = { entries.Any(e => e.studio) ? 1 : 0 };
                var kindText = new List<TMP_Text>();
                void Apply()
                {
                    string k = (filter.text ?? "").Trim().ToLowerInvariant();
                    int n = 0, hidden = 0;
                    foreach ((GameObject go, string key, bool studio) in entries)
                    {
                        bool match = (k.Length == 0 || key.Contains(k)) && (kind[0] == 0 || (kind[0] == 1) == studio);
                        bool show = match && n < shownMods;
                        if (show) n++;
                        else if (match) hidden++;
                        go.SetActive(show);
                    }
                    more.text = hidden > 0 ? hidden + " more: type to narrow the list" : n == 0 ? "nothing matches" : "";
                    for (int j = 0; j < kindText.Count; j++) kindText[j].text = (j == kind[0] ? "\u2713 " : "") + kindNames[j];
                }
                for (int j = 0; j < kindNames.Length; j++)
                {
                    int jj = j;
                    Button(kinds, kindNames[j], () => { kind[0] = jj; Apply(); }, 130f);
                    kindText.Add(kinds.GetChild(kinds.childCount - 1).GetComponentInChildren<TMP_Text>());
                }
                filter.onValueChanged.AddListener(_ => Apply());
                Apply();
            }
            Button(body, "Cancel", ClosePopup, 420f);
        }

        private void LoadProject(string name)
        {
            string why = KanimStudio.OpenProject(name);
            LiveLog.Write("studio screen: open project " + name + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
            if (why == null) { ClosePopup(); OnKanimChanged(); }
            Refresh();
        }

        private void LoadFromMod(string name)
        {
            string why = KanimStudio.ProjectFromMod(name);
            LiveLog.Write("studio screen: project from mod " + name + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
            if (why == null) { ClosePopup(); OnKanimChanged(); }
            Refresh();
        }

        /// <summary>File > Export to game/mod...: the project's kanim and sidecars into a dev/local mod
        /// (KanimStudio.Export, a backup of each overwritten file). Same name as a game kanim = an override.</summary>
        private void AskExport()
        {
            if (KanimStudio.Name == null) { KanimStudio.Last = "no kanim open"; Refresh(); return; }
            List<KMod.Mod> mods = KanimStudio.Mods();
            KMod.Mod target = KanimStudio.TargetMod();
            if (target != null) { mods.Remove(target); mods.Insert(0, target); }
            int shown = Math.Min(mods.Count, 12);
            List<(string title, string root)> studioMods = KanimStudio.StudioMods();
            RectTransform body = Column(Popup("Export to game/mod", 194 + 32 * (Math.Max(1, shown) + studioMods.Count + (studioMods.Count > 0 ? 1 : 0))));
            bool game = KanimImport.Resolve(KanimStudio.Name + "_kanim", out _) != null && KanimEdit.SourceFolder(KanimStudio.Name) == null;
            Text(body, "Write " + KanimStudio.Name + " into a mod" + (game ? ". Same name as a game kanim: the mod overrides it in game." : "."),
                13, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 34;
            // a mod of its own for the project (KanimStudio.NewModExport), tagged as studio-made.
            // the project's own mod is always the
            // first row. A studio mod holding this project's tag (livedev-defs/<name>.kstudio) is it; with none yet,
            // the row makes it under the project's name in one click (KanimStudio.NewModExport).
            string pname = KanimStudio.Name;
            bool own = studioMods.Any(sm => System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.Combine(sm.root, "livedev-defs"), pname + ".kstudio")));
            if (!own)
            {
                string ownTitle = pname.Replace('_', ' ') + (game ? " replacement" : "");
                Button(body, ownTitle + "   (this project's mod: made now)", () =>
                {
                    string why = KanimStudio.NewModExport(ownTitle);
                    LiveLog.Write("studio screen: export to the project's own new mod '" + ownTitle + "': " + (why ?? "ok") + " / " + KanimStudio.Last);
                    ClosePopup(); // the window closes after an export; the result is on the status line
                    Refresh();
                }, 420f);
            }
            // a project made with New... becomes buildable here; the picker is
            // Copy from game's, in building mode (BuildPick).
            string building = KanimStudio.Keyed.BuildingOf();
            Button(body, building != null ? "Building: " + building + "   (pick another...)" : "Make it a building...   (a game building's footprint and ports, or blank)", () =>
            {
                ClosePopup();
                BuildPick.On = true;
                AskCopyFromGame();
            }, 420f);
            if (building != null)
            {
                // the build menu icon is a frame of the animation (follows it) or its own image.
                Text(body, "Build menu icon: " + KanimStudio.Icon.Describe(), 14, TextAlignmentOptions.Left);
                string bank = KanimStudio.PreviewBank;
                int fr = Math.Max(0, Layers.Frame);
                if (!string.IsNullOrEmpty(bank) && bank != "ui")
                    Button(body, $"Icon: use the canvas frame ({bank} frame {fr + 1})", () =>
                    {
                        string why = KanimStudio.Icon.UseFrame(bank, fr);
                        LiveLog.Write("studio screen: icon from " + bank + " frame " + (fr + 1) + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
                        ClosePopup();
                        Refresh();
                    }, 420f);
                Button(body, "Icon: its own image   (opens the ui animation to paint)", () =>
                {
                    string why = KanimStudio.Icon.UseOwn();
                    LiveLog.Write("studio screen: own icon image: " + (why ?? "ok") + " / " + KanimStudio.Last);
                    ClosePopup();
                    Refresh();
                }, 420f);
            }
            Button(body, "New mod with another name...", AskNewMod, 420f);
            if (studioMods.Count > 0) Button(body, "Delete a studio mod...", AskDeleteMod, 420f);
            if (mods.Count == 0) Text(body, "No dev or local mod is active.", 14, TextAlignmentOptions.Left);
            foreach ((string title, string root) sm in studioMods.OrderByDescending(x => System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.Combine(x.root, "livedev-defs"), pname + ".kstudio"))))
            {
                if (mods.Any(m => System.IO.Path.GetFullPath(m.ContentPath).TrimEnd('/') == sm.root.TrimEnd('/'))) continue;
                string root = sm.root;
                bool mine = System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.Combine(root, "livedev-defs"), pname + ".kstudio"));
                Button(body, "[studio]  " + sm.title + (mine ? "  (this project's mod)" : "") + "  (loads at the next launch)", () =>
                {
                    string why = KanimStudio.Export(root);
                    LiveLog.Write("studio screen: export " + KanimStudio.Name + " to " + root + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
                    ClosePopup(); // the window closes after an export; the result is on the status line
                    Refresh();
                }, 420f);
            }
            // once a studio mod is loaded (after a relaunch) the loop above
            // skips it and it lands here; it keeps its [studio] tag and "(this project's mod)" mark, and the project's
            // own mod moves to the top.
            Func<KMod.Mod, string> studioRoot = m => studioMods.Select(x => x.root).FirstOrDefault(r =>
                System.IO.Path.GetFullPath(m.ContentPath).TrimEnd('/') == r.TrimEnd('/'));
            Func<KMod.Mod, bool> ownMod = m => { string r = studioRoot(m); return r != null &&
                System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.Combine(r, "livedev-defs"), pname + ".kstudio")); };
            KMod.Mod mineLoaded = mods.FirstOrDefault(ownMod);
            if (mineLoaded != null) { mods.Remove(mineLoaded); mods.Insert(0, mineLoaded); }
            for (int i = 0; i < shown; i++)
            {
                KMod.Mod m = mods[i];
                string root = m.ContentPath;
                bool st = studioRoot(m) != null;
                Button(body, (st ? "[studio]  " : "") + m.title + (ownMod(m) ? "  (this project's mod)" : "") + (m == target ? "  (kanim_target_mod)" : ""), () =>
                {
                    string why = KanimStudio.Export(root);
                    LiveLog.Write("studio screen: export " + KanimStudio.Name + " to " + root + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
                    ClosePopup(); // the window closes after an export; the result is on the status line
                    Refresh();
                }, 420f);
            }
            Button(body, "Cancel", ClosePopup, 420f);
        }

        /// <summary>File > Delete studio mod...: pick a studio-made mod (KanimStudio.StudioMods),
        /// confirm, then KanimStudio.DeleteStudioMod.</summary>
        private void AskDeleteMod()
        {
            List<(string title, string root)> studioMods = KanimStudio.StudioMods();
            // every loaded dev/local mod is listed; only studio-made ones (kstudio-mod.txt) can be deleted.
            List<KMod.Mod> loaded = KanimStudio.Mods().Where(m => !studioMods.Any(sm =>
                System.IO.Path.GetFullPath(m.ContentPath).TrimEnd('/') == sm.root.TrimEnd('/'))).ToList();
            ClosePopup();
            // the open project, live in the game, is the first row.
            string open = KanimStudio.Name;
            bool project = open != null && (KanimStudio.InProject() || System.IO.File.Exists(KanimStudio.ProjectFile(open)));
            RectTransform body = Column(Popup("Delete studio mod", 130 + 32 * (Math.Max(1, studioMods.Count) + (project ? 1 : 0)) + 22 * loaded.Count));
            Text(body, (studioMods.Count == 0 ? "No mod made by the studio exists yet (Export makes one). "
                       : "Click a studio-made mod; you confirm on the next step. ")
                       + "Mods not made by the studio are shown but cannot be deleted here.", 13, TextAlignmentOptions.Left)
                .gameObject.AddComponent<LayoutElement>().preferredHeight = 34;
            if (project)
                Button(body, open.Replace('_', ' ') + "   (open project, live in the game: delete the project)", () => ConfirmDeleteProject(open), 420f);
            foreach ((string title, string root) sm in studioMods)
            {
                (string title, string root) pick = sm;
                bool on = KanimStudio.Mods().Any(m => System.IO.Path.GetFullPath(m.ContentPath).TrimEnd('/') == sm.root.TrimEnd('/'));
                Button(body, sm.title + "   (" + System.IO.Path.GetFileName(sm.root) + (on ? ", loaded" : ", loads at the next launch") + ")",
                    () => ConfirmDeleteMod(pick.title, pick.root), 420f);
            }
            foreach (KMod.Mod m in loaded)
            {
                var t = Text(body, "   " + m.title + "   (loaded, not made by the studio)", 12, TextAlignmentOptions.Left);
                t.color = new Color(0.55f, 0.55f, 0.55f);
                t.gameObject.AddComponent<LayoutElement>().preferredHeight = 20;
            }
            Button(body, "Cancel", ClosePopup, 420f);
        }

        private void ConfirmDeleteProject(string name)
        {
            ClosePopup();
            RectTransform body = Column(Popup("Delete project", 170));
            Text(body, "Delete project '" + name + "'? The game's own art comes back live, the project closes (unsaved changes "
                       + "are dropped), and its project file and work folder move to kanim-studio/deleted-projects (move them back to restore).",
                13, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 60;
            Button(body, "Delete project '" + name + "'", () =>
            {
                string why = KanimStudio.DeleteProject();
                LiveLog.Write("studio screen: delete project " + name + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
                ClosePopup();
                OnKanimChanged();
            }, 420f);
            Button(body, "Cancel", ClosePopup, 420f);
        }

        private void ConfirmDeleteMod(string title, string root)
        {
            ClosePopup();
            RectTransform body = Column(Popup("Delete studio mod", 160));
            Text(body, "Delete mod '" + title + "'? It leaves the mod list and its folder moves to kanim-studio/deleted-mods "
                       + "(move it back to restore). Its art stays in the game until the next launch.", 13, TextAlignmentOptions.Left)
                .gameObject.AddComponent<LayoutElement>().preferredHeight = 52;
            Button(body, "Delete '" + title + "'", () =>
            {
                string why = KanimStudio.DeleteStudioMod(root);
                LiveLog.Write("studio screen: delete studio mod " + root + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
                ClosePopup();
                Refresh();
            }, 420f);
            Button(body, "Cancel", ClosePopup, 420f);
        }

        /// <summary>Export > New mod for this project...: asks the mod's name, then KanimStudio.NewModExport.</summary>
        private void AskNewMod()
        {
            if (KanimStudio.Name == null) { KanimStudio.Last = "no kanim open"; Refresh(); return; }
            bool game = KanimImport.Resolve(KanimStudio.Name + "_kanim", out _) != null;
            ClosePopup();
            RectTransform body = Column(Popup("New mod", 190));
            Text(body, "Mod name. It is made in mods/Local, tagged as studio-made, gets " + KanimStudio.Name
                       + " and is enabled; the game loads its art at the next launch.", 13, TextAlignmentOptions.Left)
                .gameObject.AddComponent<LayoutElement>().preferredHeight = 36;
            nameField = Input(body, KanimStudio.Name.Replace('_', ' ') + (game ? " replacement" : ""));
            TMP_InputField box = nameField;
            RectTransform buttons = Box(body, "buttons", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            buttons.gameObject.AddComponent<LayoutElement>().preferredHeight = 30;
            var row = buttons.gameObject.AddComponent<HorizontalLayoutGroup>();
            row.spacing = 6; row.childForceExpandWidth = false;
            Button(buttons, "Create and export", () =>
            {
                string title = box != null ? box.text : "";
                string why = KanimStudio.NewModExport(title);
                LiveLog.Write("studio screen: new mod " + title + " for " + KanimStudio.Name + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
                ClosePopup();
                Refresh();
            }, 140f);
            Button(buttons, "Cancel", ClosePopup);
        }

        /// <summary>The base-game buildings (config type in Assembly-CSharp) with a kanim, by display name.</summary>
        private static List<(BuildingDef def, string label)> Vanilla()
        {
            var list = new List<(BuildingDef, string)>();
            var table = HarmonyLib.Traverse.Create(BuildingConfigManager.Instance).Field("configTable").GetValue<Dictionary<IBuildingConfig, BuildingDef>>();
            System.Reflection.Assembly game = typeof(Game).Assembly;
            if (table != null)
                foreach (KeyValuePair<IBuildingConfig, BuildingDef> kv in table)
                {
                    BuildingDef d = kv.Value;
                    if (d == null || kv.Key.GetType().Assembly != game || d.AnimFiles == null || d.AnimFiles.Length == 0 || d.AnimFiles[0] == null) continue;
                    if (d.Deprecated || Assets.GetBuildingDef(d.PrefabID) != d) continue;
                    string label = System.Text.RegularExpressions.Regex.Replace(d.Name ?? d.PrefabID, "<[^>]*>", "");
                    list.Add((d, label.Length > 0 ? label : d.PrefabID));
                }
            list.Sort((a, b) => string.Compare(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        /// <summary>File > Copy from game...: a browser of the base-game buildings, each tile the
        /// building's own UI render (Def.GetUISprite, the build menu's icon from its kanim "ui" anim), with a search box.
        /// The picked building's kanim goes into the mod three ways (KanimStudio.CopyFromGame): override the game's kanim
        /// (same name: the mod's copy replaces it), a new kanim, or a new building (the same building with the new kanim,
        /// registered at the next launch, KanimClones).</summary>
        private void AskCopyFromGame()
        {
            bool forBuilding = BuildPick.On && KanimStudio.Name != null;
            bool thenCode = forBuilding && BuildPick.ThenCode;
            BuildPick.On = BuildPick.ThenCode = false;
            RectTransform p = Popup(forBuilding ? "Make " + KanimStudio.Name + " a building" : "Copy from game", 600);
            p.offsetMin = new Vector2(-400, -300); p.offsetMax = new Vector2(400, 300);
            RectTransform body = Column(p);
            Text(body, forBuilding ? "Pick the base-game building " + KanimStudio.Name + " becomes: its footprint, ports and behaviour, with this kanim (then File > Export)."
                : "Pick a base-game building. Its kanim is copied into a new project (File > Export puts it in a mod).", 13, TextAlignmentOptions.Left)
                .gameObject.AddComponent<LayoutElement>().preferredHeight = 18;
            TMP_InputField search = Input(body, "");

            // The tile grid in a scroll view.
            RectTransform frame = Box(body, "grid-frame", Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            frame.gameObject.AddComponent<LayoutElement>().preferredHeight = 372;
            RectTransform view = Box(frame, "in", Skin.Pane, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
            view.gameObject.AddComponent<RectMask2D>();
            var go = new GameObject("tiles", typeof(RectTransform));
            go.layer = 5;
            var grid = (RectTransform)go.transform;
            grid.SetParent(view, false);
            grid.anchorMin = new Vector2(0, 1); grid.anchorMax = Vector2.one; grid.pivot = new Vector2(0.5f, 1f);
            grid.offsetMin = grid.offsetMax = Vector2.zero;
            var g = go.AddComponent<GridLayoutGroup>();
            g.cellSize = new Vector2(88f, 92f); g.spacing = new Vector2(4f, 4f); g.padding = new RectOffset(4, 4, 4, 4);
            g.constraint = GridLayoutGroup.Constraint.FixedColumnCount; g.constraintCount = 8;
            go.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            var scroll = view.gameObject.AddComponent<ScrollRect>();
            scroll.content = grid; scroll.viewport = view;
            scroll.horizontal = false; scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 30f;
            VScroll(frame, scroll, Skin.Pane, Skin.Edge);

            BuildingDef[] picked = { null };
            Image[] pickedFace = { null };
            TextMeshProUGUI pickedText = Text(body, "Nothing picked", 13, TextAlignmentOptions.Left);
            pickedText.gameObject.AddComponent<LayoutElement>().preferredHeight = 18;
            Text(body, "New name (a-z, 0-9, _) for a new kanim or building; an override keeps the game's name", 12, TextAlignmentOptions.Left)
                .gameObject.AddComponent<LayoutElement>().preferredHeight = 16;
            nameField = Input(body, "");
            TMP_InputField nameBox = nameField;

            var tiles = new List<(GameObject tile, string key)>();
            foreach ((BuildingDef def, string label) in Vanilla())
            {
                BuildingDef d = def;
                RectTransform tile = Box(grid, "tile-" + d.PrefabID, Skin.Field, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                Image face = tile.GetComponent<Image>();
                RectTransform pic = Box(tile, "icon", Color.white, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(-30, -64), new Vector2(30, -4));
                Image icon = pic.GetComponent<Image>();
                icon.raycastTarget = false;
                icon.preserveAspect = true;
                try
                {
                    // BuildingDef.GetUISprite (BuildingDef), the build menu's call: Def.GetUISprite(object) has no
                    // BuildingDef case and falls through to the "unknown" sprite (Def).
                    Sprite ui = d.GetUISprite();
                    if (ui != null) { icon.sprite = ui; icon.color = Color.white; }
                    else icon.color = Color.clear;
                }
                catch (Exception) { icon.color = Color.clear; }
                TextMeshProUGUI name = Text(tile, label, 10, TextAlignmentOptions.Top);
                name.enableWordWrapping = true;
                name.rectTransform.anchorMin = Vector2.zero; name.rectTransform.anchorMax = new Vector2(1f, 0f);
                name.rectTransform.offsetMin = new Vector2(2, 2); name.rectTransform.offsetMax = new Vector2(-2, 26);
                var b = tile.gameObject.AddComponent<UnityEngine.UI.Button>();
                b.targetGraphic = face;
                b.onClick.AddListener(() =>
                {
                    if (pickedFace[0] != null) pickedFace[0].color = Skin.Field;
                    picked[0] = d; pickedFace[0] = face;
                    face.color = Skin.Sel;
                    string kanim = KanimImport.BaseName(d.AnimFiles[0]);
                    pickedText.text = $"{label}  ({d.PrefabID}, {kanim}_kanim)";
                    if (nameBox != null && (nameBox.text.Length == 0 || nameBox.text.EndsWith("_copy", StringComparison.Ordinal))) nameBox.text = kanim + "_copy";
                });
                tiles.Add((tile.gameObject, (label + " " + d.PrefabID).ToLowerInvariant()));
            }
            search.onValueChanged.AddListener(q =>
            {
                string k = (q ?? "").Trim().ToLowerInvariant();
                foreach ((GameObject tile, string key) in tiles) tile.SetActive(k.Length == 0 || key.Contains(k));
            });

            RectTransform buttons = Box(body, "buttons", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            buttons.gameObject.AddComponent<LayoutElement>().preferredHeight = 30;
            var row = buttons.gameObject.AddComponent<HorizontalLayoutGroup>();
            row.spacing = 6; row.childForceExpandWidth = false; row.childForceExpandHeight = false; row.childAlignment = TextAnchor.MiddleLeft;
            void Go(string how, string newName, bool building)
            {
                // any of the three closes the window; a refusal shows on the status line.
                ClosePopup();
                if (picked[0] == null) { KanimStudio.Last = "copy from game: no building was picked"; Refresh(); return; }
                string why = KanimStudio.CopyFromGameToProject(picked[0].PrefabID, newName, building);
                LiveLog.Write($"studio screen: copy from game {picked[0].PrefabID} {how} {newName}: " + (why ?? "ok") + " / " + KanimStudio.Last);
                OnKanimChanged();
                Refresh();
            }
            string Typed()
            {
                string n = System.Text.RegularExpressions.Regex.Replace((nameBox != null ? nameBox.text.Trim() : "").ToLowerInvariant(), "[^a-z0-9_]+", "_");
                return n.Length > 48 ? n.Substring(0, 48) : n;
            }
            // the picked game building's components and built-in behaviour, read-only.
            void ViewLogic()
            {
                if (picked[0] == null) { ClosePopup(); KanimStudio.Last = "building logic: no building was picked"; Refresh(); return; }
                Logic.OpenStock(this, picked[0].PrefabID);
            }
            // the picked game building's config and component classes, reconstructed, read-only.
            void ViewCode()
            {
                if (picked[0] == null) { ClosePopup(); KanimStudio.Last = "building code: no building was picked"; Refresh(); return; }
                CodeScreen.OpenFor(this, picked[0].PrefabID);
            }
            if (forBuilding)
            {
                Button(buttons, "Make it this building", () =>
                {
                    ClosePopup();
                    if (picked[0] == null) { KanimStudio.Last = "make a building: no building was picked"; Refresh(); return; }
                    string why = KanimStudio.Keyed.MakeBuilding(picked[0].PrefabID);
                    LiveLog.Write($"studio screen: make {KanimStudio.Name} building {picked[0].PrefabID}: " + (why ?? "ok") + " / " + KanimStudio.Last);
                    Refresh();
                    if (why == null && thenCode) CodeScreen.Open(this);
                }, 170f);
                // no base building; the PORTS pane's footprint and ports, the chart does the rest.
                Button(buttons, "Blank (no base)", () =>
                {
                    ClosePopup();
                    string why = KanimStudio.Keyed.MakeBlank();
                    LiveLog.Write($"studio screen: make {KanimStudio.Name} a blank building: " + (why ?? "ok") + " / " + KanimStudio.Last);
                    Refresh();
                }, 150f);
                Button(buttons, "View its logic", ViewLogic, 120f);
                Button(buttons, "View its code", ViewCode, 120f);
                Button(buttons, "Cancel", ClosePopup);
                return;
            }
            Button(buttons, "Override the game's", () => Go("override", null, false), 150f);
            Button(buttons, "As new kanim", () => Go("new kanim", Typed(), false), 120f);
            Button(buttons, "As new building", () => Go("new building", Typed(), true), 130f);
            Button(buttons, "View its logic", ViewLogic, 120f);
            Button(buttons, "View its code", ViewCode, 120f);
            Button(buttons, "Cancel", ClosePopup);
        }

        /// <summary>Opens kanim <paramref name="name"/> (an anim/*/name/ folder in an active mod) on the canvas.</summary>
        public void Load(string name)
        {
            string why = KanimStudio.Open(name);
            LiveLog.Write("studio screen: load " + name + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
            if (why == null) { ClosePopup(); OnKanimChanged(); }
            Refresh();
        }

        /// <summary>A project opened from outside the screen (the sandbox building button, KanimStudioMenu.Sandbox): the
        /// canvas and panels follow it.</summary>
        public void Adopted()
        {
            OnKanimChanged();
            Refresh();
        }

        private void OnKanimChanged()
        {
            if (KanimStudio.Preview == null || KanimStudio.Preview != kanim) KanimStudio.ShowPreview();
            // The open kanim has nothing to draw yet (no symbol): never leave the previous kanim on the canvas.
            if (KanimStudio.Preview == null && kanim != null) { Destroy(kanim.gameObject); kanim = null; }
            Refresh();
        }

        /// <summary>File > Save (Ctrl+S): strokes written and the project file packed (KanimStudio.SaveProject).</summary>
        private void SaveStrokes()
        {
            string why = KanimStudio.SaveProject();
            LiveLog.Write("studio screen: save project: " + (why ?? "ok") + " / " + KanimStudio.Last);
            Refresh();
        }

        /// <summary>File > Back to game: hides the studio over a live game with the project left open
        /// (<see cref="KanimStudioMenu.Pause"/>); the pause menu's "Back to Kanim Studio" shows it again.</summary>
        private void BackToGame()
        {
            string why = KanimStudioMenu.Pause.Leave();
            if (why != null)
            {
                KanimStudio.Last = why;
                Refresh();
                return;
            }
            ClosePopup();
            Sai.FpsCounter(true);
            root.SetActive(false);
        }

        /// <summary>File > Close project: asks only when the project has unsaved changes
        /// (KanimStudio.NeedsSave), then KanimStudio.CloseProject; the studio stays open, empty.</summary>
        private void AskCloseProject()
        {
            if (KanimStudio.Name == null) return;
            string name = KanimStudio.Name;
            void Do(bool save)
            {
                string why = KanimStudio.CloseProject(save);
                LiveLog.Write("studio screen: close project " + name + (save ? "" : " without saving") + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
                ClosePopup();
                OnKanimChanged();
            }
            if (!KanimStudio.NeedsSave()) { Do(false); return; }
            LiveLog.Write("studio screen: close project with unsaved changes " + name + ": asking");
            ClosePopup();
            RectTransform body = Column(Popup("Close project", 150));
            Text(body, "The kanim project " + name + " has unsaved changes. Save them before closing it?", 13, TextAlignmentOptions.Left)
                .gameObject.AddComponent<LayoutElement>().preferredHeight = 36;
            Button(body, "Save and close", () => Do(true), 420f);
            Button(body, "Close without saving", () => Do(false), 420f);
            Button(body, "Cancel", ClosePopup, 420f);
        }

        private void Close()
        {
            // File > Close studio asks before dropping changes not in the project file
            // (KanimStudio.NeedsSave), as the pause menu's Quit does (KanimStudioMenu.QuitGuard).
            if (KanimStudio.NeedsSave())
            {
                LiveLog.Write("studio screen: close with unsaved project " + KanimStudio.Name + ": asking");
                ClosePopup();
                RectTransform body = Column(Popup("Close studio", 150));
                Text(body, "The kanim project " + KanimStudio.Name + " has unsaved changes. Save them before closing?", 13, TextAlignmentOptions.Left)
                    .gameObject.AddComponent<LayoutElement>().preferredHeight = 36;
                Button(body, "Save and close", () =>
                {
                    string why = KanimStudio.SaveProject();
                    LiveLog.Write("studio screen: save before close: " + (why ?? "ok") + " / " + KanimStudio.Last);
                    if (why != null) { ClosePopup(); Refresh(); return; }
                    ClosePopup();
                    LiveLog.Write("studio screen: close");
                    KanimStudioMenu.Close();
                }, 420f);
                Button(body, "Close without saving", () =>
                {
                    ClosePopup();
                    LiveLog.Write("studio screen: close without saving " + KanimStudio.Name);
                    KanimStudioMenu.Close();
                }, 420f);
                Button(body, "Cancel", ClosePopup, 420f);
                return;
            }
            LiveLog.Write("studio screen: close");
            KanimStudioMenu.Close();
        }

        /// <summary>closing the game window (the X) while the studio is open asks as File > Exit game
        /// does, instead of quitting with unsaved work. Application.wantsToQuit is asked for every quit (Unity's, and
        /// any host player loop's); the studio's own quits (Quit) pass. Hooked once from the screen's Update.</summary>
        internal static class QuitGuard
        {
            private static bool hooked;
            public static bool Passing;

            public static void Hook()
            {
                if (hooked) return;
                hooked = true;
                Application.wantsToQuit += Ask;
            }

            private static bool Ask()
            {
                if (Passing) return true;
                KanimStudioScreen s = Instance;
                if (s == null || !s.gameObject.activeInHierarchy) return true;
                if (!(KanimStudio.Name != null && KanimStudio.NeedsSave()) && !KanimStudioMenu.FromGame) return true;
                LiveLog.Write("studio screen: window close with " + (KanimStudio.Name != null && KanimStudio.NeedsSave() ? "an unsaved project" : "a colony loaded") + ": asking");
                s.ExitGame();
                return false;
            }
        }

        /// <summary>The studio's own quit: passes <see cref="QuitGuard"/>.</summary>
        private static void Quit()
        {
            QuitGuard.Passing = true;
            App.Quit();
        }

        private void ExitGame()
        {
            // File > Exit game quits to the desktop straight from the studio (App.Quit, as the main
            // menu's Quit, MainMenu, and the pause menu's Quit to Desktop, PauseScreen, do). First unsaved
            // project changes (KanimStudio.NeedsSave) ask, as File > Close studio does; then, when the studio was opened
            // from a colony (KanimStudioMenu.FromGame), the colony asks too (ExitColony).
            if (KanimStudio.NeedsSave())
            {
                LiveLog.Write("studio screen: exit game with unsaved project " + KanimStudio.Name + ": asking");
                ClosePopup();
                RectTransform body = Column(Popup("Exit game", 150));
                Text(body, "The kanim project " + KanimStudio.Name + " has unsaved changes. Save them before exiting the game?", 13, TextAlignmentOptions.Left)
                    .gameObject.AddComponent<LayoutElement>().preferredHeight = 36;
                Button(body, "Save project", () =>
                {
                    string why = KanimStudio.SaveProject();
                    LiveLog.Write("studio screen: save before exit: " + (why ?? "ok") + " / " + KanimStudio.Last);
                    if (why != null) { ClosePopup(); Refresh(); return; }
                    ExitColony();
                }, 420f);
                Button(body, "Don't save project", () =>
                {
                    LiveLog.Write("studio screen: exit game without saving project " + KanimStudio.Name);
                    ExitColony();
                }, 420f);
                Button(body, "Cancel", ClosePopup, 420f);
                return;
            }
            ExitColony();
        }

        /// <summary>File > Save and quit. No questions: saves the kanim project when it has unsaved
        /// changes (KanimStudio.SaveProject), then the colony under the studio (KanimStudioMenu.FromGame) to its active
        /// save file as ExitColony's "Save colony and exit" does, then App.Quit. Any failed save stops the quit.</summary>
        private void SaveAndQuit()
        {
            ClosePopup();
            if (KanimStudio.Name != null && KanimStudio.NeedsSave())
            {
                string why = KanimStudio.SaveProject();
                LiveLog.Write("studio screen: save and quit: project " + KanimStudio.Name + ": " + (why ?? "ok"));
                if (why != null) { KanimStudio.Last = "the project was not saved (" + why + "): nothing was quit"; Refresh(); return; }
            }
            if (KanimStudioMenu.FromGame && Game.Instance != null && SaveLoader.Instance != null)
            {
                string path = SaveLoader.GetActiveSaveFilePath();
                if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
                {
                    try { SaveLoader.Instance.Save(path); }
                    catch (Exception e)
                    {
                        LiveLog.Write("studio screen: save and quit: colony save failed: " + e.Message);
                        KanimStudio.Last = "the colony was not saved (" + e.Message + "): nothing was quit";
                        Refresh(); return;
                    }
                    LiveLog.Write("studio screen: save and quit: colony saved to " + path);
                }
                else LiveLog.Write("studio screen: save and quit: the colony has no save file yet; not saved");
            }
            LiveLog.Write("studio screen: save and quit: exit game");
            Quit();
        }

        /// <summary>Exit game, second question: with a colony loaded under the studio (KanimStudioMenu.FromGame), save it
        /// to its active save file first, as the pause menu's Save and Quit does (PauseScreen.OnDesktopQuitConfirm,
        /// PauseScreen: SaveLoader.Instance.Save on SaveLoader.GetActiveSaveFilePath). Then App.Quit.</summary>
        private void ExitColony()
        {
            ClosePopup();
            if (!KanimStudioMenu.FromGame || Game.Instance == null || SaveLoader.Instance == null)
            {
                LiveLog.Write("studio screen: exit game");
                Quit();
                return;
            }
            string path = SaveLoader.GetActiveSaveFilePath();
            bool canSave = !string.IsNullOrEmpty(path) && System.IO.File.Exists(path);
            LiveLog.Write("studio screen: exit game with a colony loaded (" + (path ?? "no save file") + "): asking");
            RectTransform body = Column(Popup("Exit game", 150));
            Text(body, canSave ? "Save the colony " + System.IO.Path.GetFileNameWithoutExtension(path) + " before exiting the game?"
                    : "The colony has no save file yet, so it cannot be saved from here. Exit without saving it?", 13, TextAlignmentOptions.Left)
                .gameObject.AddComponent<LayoutElement>().preferredHeight = 36;
            if (canSave)
                Button(body, "Save colony and exit", () =>
                {
                    try { SaveLoader.Instance.Save(path); }
                    catch (Exception e)
                    {
                        LiveLog.Write("studio screen: colony save before exit failed: " + e.Message);
                        KanimStudio.Last = "the colony was not saved (" + e.Message + "): nothing was quit";
                        ClosePopup(); Refresh(); return;
                    }
                    LiveLog.Write("studio screen: colony saved to " + path + "; exit game");
                    Quit();
                }, 420f);
            Button(body, "Exit without saving colony", () =>
            {
                LiveLog.Write("studio screen: exit game without saving the colony");
                Quit();
            }, 420f);
            Button(body, "Cancel", ClosePopup, 420f);
        }

        /// <summary>Creates the input caret after textComponent has been assigned. TMP_InputField.OnEnable creates
        /// its Caret child only when textComponent is set; the setter alone does not create it. A field built
        /// through AddComponent needs one disable/enable cycle after setup. Call this last during field creation.</summary>
        internal static void MakeCaret(TMP_InputField input)
        {
            if (input == null || input.textComponent == null) return;
            input.enabled = false;
            input.enabled = true;
        }

        private static TMP_InputField Input(Transform parent, string text)
        {
            RectTransform f = Box(parent, "input", Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            f.gameObject.AddComponent<LayoutElement>().preferredHeight = 24;
            RectTransform area = Box(f, "area", Skin.Field, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
            area.gameObject.AddComponent<RectMask2D>();
            TextMeshProUGUI t = Text(area, "", 13, TextAlignmentOptions.MidlineLeft);
            Fill(t.rectTransform, 0, 0, 0, 0);
            var input = f.gameObject.AddComponent<TMP_InputField>();
            input.textViewport = area;
            input.textComponent = t;
            if (Localization.FontAsset != null) input.fontAsset = Localization.FontAsset;
            input.text = text;
            // the box shows it has the keyboard: a blue frame two pixels wide and a dark caret while
            // focused, back to the grey one-pixel frame when it lets go.
            Image frame = f.GetComponent<Image>();
            input.caretWidth = 2;
            input.customCaretColor = true;
            input.caretColor = Skin.Ink;
            input.selectionColor = Skin.Sel;
            MakeCaret(input);
            input.onSelect.AddListener(_ => { frame.color = Skin.SelEdge; area.offsetMin = new Vector2(2f, 2f); area.offsetMax = new Vector2(-2f, -2f); });
            input.onDeselect.AddListener(_ => { frame.color = Skin.Shadow; area.offsetMin = Vector2.one; area.offsetMax = -Vector2.one; });
            return input;
        }

        // ------------------------------------------------------------ the live kanim

        /// <summary>Puts <paramref name="file"/> on the centre canvas, looping <paramref name="bank"/>, as a UI-material
        /// controller (MannequinUIPortrait). Called by KanimStudio.ShowPreview while the screen is open.</summary>
        public KBatchedAnimController Spawn(KAnimFile file, string bank)
        {
            if (kanim != null) Destroy(kanim.gameObject);
            var go = new GameObject("studio-kanim", typeof(RectTransform));
            go.layer = 5;
            go.SetActive(false);
            kanimRt = (RectTransform)go.transform;
            kanimRt.SetParent(centre, false);
            kanimRt.anchorMin = kanimRt.anchorMax = new Vector2(0.5f, 0.5f);
            kanimRt.pivot = new Vector2(0.5f, 0f);
            kanim = go.AddComponent<KBatchedAnimController>();
            kanim.materialType = KAnimBatchGroup.MaterialType.UI;
            kanim.animScale = 0.5f;
            kanim.setScaleFromAnim = false;
            kanim.animOverrideSize = new Vector2(BaseSize, BaseSize);
            kanim.AnimFiles = new[] { file };
            kanim.initialAnim = bank;
            kanim.initialMode = KAnim.PlayMode.Loop;
            go.SetActive(true);
            kanim.Play(bank, KAnim.PlayMode.Loop);
            ApplyView();
            LiveLog.Write($"LIVEDEV-STUDIO-SCREEN kanim {file.name} bank {bank} on the canvas (UI material)");
            Refresh();
            return kanim;
        }

        private void ApplyView()
        {
            if (kanim == null) return;
            kanimRt.sizeDelta = new Vector2(BaseSize * zoom, BaseSize * zoom);
            kanimRt.anchoredPosition = pan + new Vector2(0, -centre.rect.height * 0.25f);
            kanim.FlipX = flip;
            kanim.Rotation = rotation;
            kanimRt.hasChanged = true;
            kanim.SetDirty();
            Refresh();
        }

        internal void Zoom(float wheel)
        {
            // SAI steps through its fixed zoom list (2.56%..1600%), not by a factor.
            float[] list = { 2.56f, 3.12f, 4.16f, 6.25f, 8.33f, 12.5f, 16.66f, 25f, 33.33f, 50f, 75f, 100f, 150f, 200f, 300f, 400f, 500f, 600f, 800f, 1000f, 1200f, 1600f };
            float pct = zoom * 100f;
            float next = wheel > 0 ? list[list.Length - 1] : list[0];
            if (wheel > 0) { for (int i = 0; i < list.Length; i++) if (list[i] > pct + 0.01f) { next = list[i]; break; } }
            else { for (int i = list.Length - 1; i >= 0; i--) if (list[i] < pct - 0.01f) { next = list[i]; break; } }
            zoom = next / 100f;
            ApplyView();
        }

        internal void Pan(Vector2 delta)
        {
            pan += delta;
            ApplyView();
        }

        private void Update()
        {
            if (Instance != this) return;
            LiveCommands.Step();
            QuitGuard.Hook();
            NativeSave.Tick(); // a Windows Save dialog's answer, on the main thread (AskGif)
            Code.CodeBuild.Tick(); // a finished building-code build, on the main thread
            CodeScreen.Tick(); // an error-row jump in the code editor
            // A screen opened by an older layout is rebuilt into the SAI shell once, keeping its kanim.
            if (transform.Find(Sai.Version()) == null) Sai.Rebuild(this);
            if (kanim == null && KanimStudio.Preview != null && KanimStudio.Preview.GetComponentInParent<KanimStudioScreen>() == this)
                kanim = KanimStudio.Preview;
            GameObject typingIn = UnityEngine.EventSystems.EventSystem.current != null ? UnityEngine.EventSystems.EventSystem.current.currentSelectedGameObject : null;
            TMP_InputField typing = typingIn != null ? typingIn.GetComponent<TMP_InputField>() : null;
            if (typing != null && typing.isFocused)
            {
                // the building code editor is multi-line (Return is a new line) and saves on Ctrl+S.
                if (CodeScreen.Owns(typing))
                {
                    if ((UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl)) && UnityEngine.Input.GetKeyDown(KeyCode.S))
                        CodeScreen.SaveFile();
                    if ((UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl)) && UnityEngine.Input.GetKeyDown(KeyCode.B))
                        CodeScreen.Build();
                    return;
                }
                if (UnityEngine.Input.GetKeyDown(KeyCode.Return)) typing.DeactivateInputField();
                return;
            }
            bool ctrl = UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl);
            Sai.Tick(this);
            Sai.FpsTick(this);
            Cycle.Tick(this);
            Paint.Tick(this, ctrl);
            Nav.Tick(this);
            Guide.Tick(this);
            Reference.Tick(this);
            Ports.Tick(this);
            LayerOutline.Tick(this);
            Onion.Tick(this);
            Glow.Tick(this);
            Logic.Tick(this);
            Dope.Tick(this);
            LayerOps.Tick(this);
            Bar7.Tick(this);
            Paint.Ring.Tick(this);
            Keys.Tick(this);
            Tips.Tick(this);
            Timeline.Bar(this);
        }


        /// <summary>Per-frame caches added under EnC (a new type, so no relaunch): the DevMod FPS counters
        /// Sai.FpsCounter toggles, and the mouse position Tips.Tick last raycast at.</summary>
        internal static class FrameCache
        {
            public static List<MonoBehaviour> Counters;
            public static Vector3 TipMouse = new Vector3(-1f, -1f, -1f);
        }

        /// <summary>Building logic editor, the Logic canvas. File > Building Logic... (Ctrl+L) opens the
        /// flow chart of the project's studio building over the studio: a palette of the LogicGraph blocks on the left, the
        /// chart in the middle (blocks, wires that only join matching types, drag to move, drag empty space to scroll), the
        /// picked block's settings on the right. Every change writes livedev-buildings/&lt;Id&gt;.logic in the project (a
        /// studio undo step, KanimBackup.Before) and, when the building is registered, its live file too
        /// (LogicGraphFiles.Save), so placed copies run it within a second. A new type, so it arrives by EnC.</summary>
        internal static class Logic
        {
            private const float NodeW = 168f, HeadH = 22f, RowH = 18f, DotD = 10f, PalW = 176f, InsW = 248f, BarH = 30f, FootH = 22f;

            private sealed class St
            {
                public KanimStudioScreen S;
                public RectTransform Root, View, Content, Wires, Nodes, DragLayer, Inspector;
                public TextMeshProUGUI Foot;
                public string Id, ProjectPath, Written, Sel, Note, InspectedFor;
                public LogicGraph.Graph G = new LogicGraph.Graph();
                public int Drag;                 // 0 none, 1 block, 2 wire, 3 scroll
                public string DragNode, DragPort;
                public LogicGraph.Wire PickedUp;
                public Vector2 Start, Node0, Pan0;
                public bool Moved;
                public float PollAt, LiveAt;
                public LogicGraph.Program Live;
                public long LiveTicks = -1;
                public bool Stock;               // a game building, shown read-only (Id = its prefab id)
                public readonly Dictionary<string, RectTransform> Boxes = new Dictionary<string, RectTransform>(StringComparer.Ordinal);
            }

            private static St st;

            public static bool IsOpen => st != null && st.Root != null;

            private static Color Hex(int rgb) => new Color(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, 1f);

            private static Color GroupColour(string group)
            {
                switch (group)
                {
                    case "Trigger": return Hex(0xD9822B);
                    case "Read": return Hex(0x3F7FCC);
                    case "Logic": return Hex(0x8559C2);
                    default: return Hex(0x2F9A5E);
                }
            }

            private static Color TypeColour(LogicGraph.PortType t) => t == LogicGraph.PortType.Bool ? Hex(0x45B045) : Hex(0xE0A030);

            private static string ClonePath(string id) =>
                KanimStudio.ModRoot == null ? null : System.IO.Path.Combine(System.IO.Path.Combine(KanimStudio.ModRoot, KanimClones.Dir), id + ".txt");

            /// <summary>The live file the game reads for <paramref name="id"/> (its registered clone's .logic), or null when
            /// the building registers only at the next launch.</summary>
            private static string LivePath(string id)
            {
                string f = KanimClones.FileOf(id);
                return f != null ? LogicGraphFiles.PathFor(f) : null;
            }

            public static void Open(KanimStudioScreen s)
            {
                try
                {
                    if (KanimStudio.Name == null) { KanimStudio.Last = "Building logic: open a project first"; s.Refresh(); return; }
                    string id = KanimClones.IdOf(KanimStudio.Name), clone = ClonePath(id);
                    if (clone == null || !System.IO.File.Exists(clone))
                    {
                        KanimStudio.Last = "Building logic: " + KanimStudio.Name + " is not a building yet (File > Export to game/mod... > Make it a building...)";
                        s.Refresh();
                        return;
                    }
                    s.ClosePopup();
                    Sai.CloseDrop();
                    st = new St { S = s, Id = id, ProjectPath = LogicGraphFiles.PathFor(clone) };
                    Debug.Forget();
                    string from = System.IO.File.Exists(st.ProjectPath) ? st.ProjectPath : LivePath(id);
                    string text = from != null && System.IO.File.Exists(from) ? System.IO.File.ReadAllText(from) : null;
                    Load(text);
                    st.Note = text == null ? "a new chart: click a block on the left to add it"
                        : from == st.ProjectPath ? "opened " + System.IO.Path.GetFileName(from) : "opened the game's copy " + from;
                    if (text != null && from != st.ProjectPath) st.Written = null; // the first change writes the project's own copy
                    Make(s);
                    Redraw();
                    Inspect(true);
                }
                catch (Exception e) { LiveLog.Write("studio logic: open: " + e); KanimStudio.Last = "Building logic: " + e.Message; s.Refresh(); }
            }

            /// <summary>a base-game building, read-only. Its rules are its own compiled code (IL does not
            /// turn into a chart in general), so the canvas stays empty and the right pane shows its COMPONENTS numbers plus
            /// "Behaviour: built-in", the game components and state machines that run it. Nothing is written.</summary>
            public static void OpenStock(KanimStudioScreen s, string prefabId)
            {
                try
                {
                    if (Assets.GetBuildingDef(prefabId) == null) { KanimStudio.Last = "Building logic: " + prefabId + " is not a game building"; s.Refresh(); return; }
                    s.ClosePopup();
                    Sai.CloseDrop();
                    st = new St { S = s, Id = prefabId, Stock = true };
                    Debug.Forget();
                    Parts.PickFor = null; Parts.Help = false;
                    st.Note = "a game building, read-only: its behaviour is built into the game";
                    Make(s);
                    Redraw();
                    Inspect(true);
                    LiveLog.Write("studio logic: view game building " + prefabId);
                }
                catch (Exception e) { LiveLog.Write("studio logic: view " + prefabId + ": " + e); KanimStudio.Last = "Building logic: " + e.Message; s.Refresh(); }
            }

            private static void Load(string text)
            {
                var errors = new List<string>();
                st.G = text != null ? LogicGraph.Parse(text, errors) : new LogicGraph.Graph();
                st.Written = text;
                if (st.Sel != null && st.G.Find(st.Sel) == null) st.Sel = null;
                if (errors.Count > 0) st.Note = "skipped: " + string.Join("; ", errors);
            }

            private static void Make(KanimStudioScreen s)
            {
                RectTransform root = Box(s.centre.parent, "logic", Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, new Vector2(0f, -Sai.MenuH));
                s.popup = root.gameObject;
                st.Root = root;
                RectTransform face = Box(root, "face", Skin.Face, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);

                RectTransform bar = Box(face, "bar", Skin.Title, new Vector2(0, 1), Vector2.one, new Vector2(0, -BarH), Vector2.zero);
                TextMeshProUGUI title = Text(bar, "Building logic: " + st.Id + (st.Stock ? "   (a game building, read-only)" : "   (" + KanimStudio.Name + ")"), 13, TextAlignmentOptions.MidlineLeft);
                Fill(Theme.Heading(title, 14f).rectTransform, 10, 0, -200, 0);
                RectTransform btns = Box(bar, "buttons", Color.clear, new Vector2(1, 0), Vector2.one, new Vector2(-190, 3), new Vector2(-6, -3));
                btns.GetComponent<Image>().raycastTarget = false;
                var h = btns.gameObject.AddComponent<HorizontalLayoutGroup>();
                h.spacing = 4; h.childAlignment = TextAnchor.MiddleRight; h.childControlWidth = h.childControlHeight = true;
                h.childForceExpandWidth = h.childForceExpandHeight = false;
                Button(btns, "Fit view", Home, 70f);
                Button(btns, "Close", () => { st.S.ClosePopup(); st = null; s.Refresh(); }, 70f);

                RectTransform foot = Box(face, "foot", Skin.Title, Vector2.zero, new Vector2(1, 0), Vector2.zero, new Vector2(0, FootH));
                st.Foot = Text(foot, "", 12, TextAlignmentOptions.MidlineLeft);
                st.Foot.enableWordWrapping = false;
                st.Foot.overflowMode = TextOverflowModes.Ellipsis;
                Fill(st.Foot.rectTransform, 8, 0, -8, 0);

                // Palette: one heading per group, two blocks per row.
                RectTransform pal = Box(face, "palette", Skin.Pane, Vector2.zero, new Vector2(0, 1), new Vector2(0, FootH + 1), new Vector2(PalW, -BarH - 1));
                var col = pal.gameObject.AddComponent<VerticalLayoutGroup>();
                col.padding = new RectOffset(6, 6, 6, 6); col.spacing = 3;
                col.childControlWidth = col.childControlHeight = true; col.childForceExpandWidth = true; col.childForceExpandHeight = false;
                foreach (string group in new[] { "Trigger", "Read", "Logic", "Do" })
                {
                    TextMeshProUGUI gh = Text(pal, group == "Trigger" ? "When" : group == "Do" ? "Do" : group, 12, TextAlignmentOptions.MidlineLeft);
                    gh.color = GroupColour(group);
                    gh.fontStyle = FontStyles.Bold;
                    gh.gameObject.AddComponent<LayoutElement>().preferredHeight = 18f;
                    var gridGo = new GameObject("grid:" + group, typeof(RectTransform));
                    gridGo.layer = 5;
                    gridGo.transform.SetParent(pal, false);
                    var grid = gridGo.AddComponent<GridLayoutGroup>();
                    grid.cellSize = new Vector2((PalW - 12f - 3f) / 2f, 20f);
                    grid.spacing = new Vector2(3f, 3f);
                    grid.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
                    grid.constraintCount = 2;
                    int n = 0;
                    foreach (LogicGraph.KindSpec k in LogicGraph.Kinds)
                    {
                        if (k.Group != group) continue;
                        n++;
                        string kind = k.Kind;
                        UnityEngine.UI.Button b = Sai.Btn(gridGo.transform, k.Title, () => Add(kind));
                        // A long title ("Every N seconds") shrinks to fit its half-width cell on one line instead of running past the button.
                        TextMeshProUGUI bt = b.GetComponentInChildren<TextMeshProUGUI>();
                        bt.enableWordWrapping = false; bt.enableAutoSizing = true; bt.fontSizeMin = 8f; bt.fontSizeMax = 12f;
                        Tips.Set(b, k.Title + ": " + k.Help + " (click to add)");
                    }
                    gridGo.AddComponent<LayoutElement>().preferredHeight = ((n + 1) / 2) * 23f;
                }

                st.Inspector = Box(face, "inspector", Skin.Pane, new Vector2(1, 0), Vector2.one, new Vector2(-InsW, FootH + 1), new Vector2(0, -BarH - 1));
                var ic = st.Inspector.gameObject.AddComponent<VerticalLayoutGroup>();
                ic.padding = new RectOffset(8, 8, 8, 8); ic.spacing = 4;
                ic.childControlWidth = ic.childControlHeight = true; ic.childForceExpandWidth = true; ic.childForceExpandHeight = false;

                st.View = Box(face, "view", Skin.Field, Vector2.zero, Vector2.one, new Vector2(PalW + 1, FootH + 1), new Vector2(-InsW - 1, -BarH - 1));
                st.View.gameObject.AddComponent<RectMask2D>();
                st.Content = Layer(st.View, "content");
                st.Wires = Layer(st.Content, "wires");
                st.Nodes = Layer(st.Content, "nodes");
                st.DragLayer = Layer(st.Content, "drag");
                st.Content.anchoredPosition = new Vector2(24f, -24f);
            }

            private static RectTransform Layer(Transform parent, string name)
            {
                var go = new GameObject(name, typeof(RectTransform));
                go.layer = 5;
                var rt = (RectTransform)go.transform;
                rt.SetParent(parent, false);
                rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0, 1);
                rt.anchoredPosition = Vector2.zero;
                rt.sizeDelta = new Vector2(1f, 1f);
                return rt;
            }

            private static RectTransform Px(Transform parent, Color c, float x, float y, float w, float h)
            {
                var go = new GameObject("px", typeof(RectTransform));
                go.layer = 5;
                var rt = (RectTransform)go.transform;
                rt.SetParent(parent, false);
                rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0, 1);
                rt.anchoredPosition = new Vector2(x, -y);
                rt.sizeDelta = new Vector2(w, h);
                Image im = go.AddComponent<Image>();
                im.color = c;
                im.raycastTarget = false;
                return rt;
            }

            private static void Lbl(Transform parent, string text, float x, float y, float w, float h, float size, Color c, TextAlignmentOptions align)
            {
                TextMeshProUGUI t = Text(parent, text, size, align);
                t.color = c;
                t.enableWordWrapping = false;
                t.overflowMode = TextOverflowModes.Ellipsis;
                RectTransform rt = t.rectTransform;
                rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0, 1);
                rt.anchoredPosition = new Vector2(x, -y);
                rt.sizeDelta = new Vector2(w, h);
            }

            private static void Seg(Transform parent, Color c, Vector2 a, Vector2 b, float thick)
            {
                var d = new Vector2(b.x - a.x, -(b.y - a.y));
                float len = d.magnitude;
                if (len < 0.01f) return;
                RectTransform r = Px(parent, c, a.x, a.y, len + thick * 0.5f, thick);
                r.pivot = new Vector2(0f, 0.5f);
                r.anchoredPosition = new Vector2(a.x, -a.y);
                r.localEulerAngles = new Vector3(0f, 0f, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
            }

            /// <summary>A wire from an output dot to an input dot: a horizontal S curve in 16 straight pieces.</summary>
            private static void Curve(Transform parent, Color c, Vector2 a, Vector2 b, float thick)
            {
                float dx = Mathf.Max(40f, Mathf.Abs(b.x - a.x) * 0.5f);
                Vector2 c1 = a + new Vector2(dx, 0f), c2 = b - new Vector2(dx, 0f), last = a;
                for (int i = 1; i <= 16; i++)
                {
                    float t = i / 16f, u = 1f - t;
                    Vector2 p = u * u * u * a + 3f * u * u * t * c1 + 3f * u * t * t * c2 + t * t * t * b;
                    Seg(parent, c, last, p, thick);
                    last = p;
                }
            }

            private static int Rows(LogicGraph.KindSpec k) => Math.Max(1, Math.Max(k.In.Length, k.Out.Length));

            private static float HeightOf(LogicGraph.KindSpec k) => HeadH + RowH * Rows(k) + (Summary(null, k) != null ? RowH : 0f) + 6f;

            /// <summary>The block's settings that are not also an input, as one line ("Oxygen  0.1 kg/s  20 °C").</summary>
            private static string Summary(LogicGraph.Node n, LogicGraph.KindSpec k)
            {
                var parts = new List<string>();
                foreach (LogicGraph.ParamSpec p in k.Params)
                {
                    if (k.InPort(p.Name) != null) continue;
                    string v = n != null ? n.Param(p.Name) : p.Default;
                    parts.Add(p.Name + " " + (v.Length == 0 ? "(all)" : v));
                }
                return parts.Count > 0 ? string.Join("   ", parts) : null;
            }

            private static Vector2 DotAt(LogicGraph.Node n, string port, bool output)
            {
                LogicGraph.KindSpec k = LogicGraph.Spec(n.Kind);
                LogicGraph.PortSpec[] ps = output ? k.Out : k.In;
                int i = Array.FindIndex(ps, p => p.Name == port);
                return new Vector2(n.X + (output ? NodeW : 0f), n.Y + HeadH + RowH * Math.Max(0, i) + RowH * 0.5f + 2f);
            }

            private static string Live(string nodePort)
            {
                if (st.Live == null) return null;
                float v = st.Live.Value(nodePort);
                return float.IsNaN(v) ? null : LogicGraph.F((float)Math.Round(v, 3));
            }

            private static void Redraw()
            {
                for (int i = st.Nodes.childCount - 1; i >= 0; i--) Destroy(st.Nodes.GetChild(i).gameObject);
                st.Boxes.Clear();
                foreach (LogicGraph.Node n in st.G.Nodes)
                {
                    LogicGraph.KindSpec k = LogicGraph.Spec(n.Kind);
                    if (k == null) continue;
                    float hgt = HeightOf(k);
                    bool sel = n.Id == st.Sel;
                    bool fired = st.Live != null && st.Live.Fired.TryGetValue(n.Id, out long at) && st.Live.Ticks - at <= 5;
                    RectTransform box = Px(st.Nodes, sel ? Skin.SelEdge : Skin.Shadow, n.X, n.Y, NodeW, hgt);
                    box.name = "node:" + n.Id;
                    st.Boxes[n.Id] = box;
                    float e = sel ? 2f : 1f;
                    Px(box, Skin.Pane, e, e, NodeW - 2f * e, hgt - 2f * e);
                    Color gc = GroupColour(k.Group);
                    Px(box, fired ? Color.Lerp(gc, Color.white, 0.45f) : gc, e, e, NodeW - 2f * e, HeadH - e);
                    Lbl(box, k.Title, 7f, 1f, NodeW - 50f, HeadH - 2f, 12f, Color.white, TextAlignmentOptions.MidlineLeft);
                    Lbl(box, n.Id, NodeW - 46f, 1f, 40f, HeadH - 2f, 10f, new Color(1f, 1f, 1f, 0.75f), TextAlignmentOptions.MidlineRight);
                    for (int i = 0; i < k.In.Length; i++)
                    {
                        LogicGraph.PortSpec p = k.In[i];
                        float y = HeadH + RowH * i + 2f;
                        Px(box, TypeColour(p.Type), -DotD * 0.5f, y + (RowH - DotD) * 0.5f, DotD, DotD);
                        LogicGraph.Wire w = st.G.Wires.FirstOrDefault(x => x.To == n.Id && x.In == p.Name);
                        string text = p.Name;
                        if (w == null && k.Param(p.Name) != null) text += " = " + n.Param(p.Name);
                        else if (w == null && p.Default != 0f) text += " (on)";
                        Lbl(box, text, 9f, y, NodeW * 0.55f, RowH, 11f, w != null ? Skin.Ink : Skin.Faint, TextAlignmentOptions.MidlineLeft);
                    }
                    for (int i = 0; i < k.Out.Length; i++)
                    {
                        LogicGraph.PortSpec p = k.Out[i];
                        float y = HeadH + RowH * i + 2f;
                        Px(box, TypeColour(p.Type), NodeW - DotD * 0.5f, y + (RowH - DotD) * 0.5f, DotD, DotD);
                        string v = Live(n.Id + "." + p.Name);
                        Lbl(box, p.Name + (v != null ? " = " + v : ""), NodeW * 0.35f, y, NodeW * 0.65f - 9f, RowH, 11f, Skin.Ink, TextAlignmentOptions.MidlineRight);
                    }
                    string sum = Summary(n, k);
                    if (sum != null) Lbl(box, sum, 8f, HeadH + RowH * Rows(k) + 2f, NodeW - 14f, RowH, 10.5f, Skin.Faint, TextAlignmentOptions.MidlineLeft);
                }
                DrawWires();
                st.Foot.text = Status();
            }

            private static void DrawWires()
            {
                for (int i = st.Wires.childCount - 1; i >= 0; i--) Destroy(st.Wires.GetChild(i).gameObject);
                foreach (LogicGraph.Wire w in st.G.Wires)
                {
                    LogicGraph.Node a = st.G.Find(w.From), b = st.G.Find(w.To);
                    LogicGraph.PortSpec o = a != null ? LogicGraph.Spec(a.Kind)?.OutPort(w.Out) : null;
                    if (o == null || b == null) continue;
                    bool hot = st.Sel != null && (w.From == st.Sel || w.To == st.Sel);
                    Curve(st.Wires, TypeColour(o.Type), DotAt(a, w.Out, true), DotAt(b, w.In, false), hot ? 3f : 2f);
                }
            }

            private static string Status()
            {
                if (st.Stock) return (st.Note != null ? st.Note + "   |   " : "") + "to give it a chart, make a building from it (File > Copy from game... > As new building)";
                List<string> errs = LogicGraph.Validate(st.G);
                string check = st.G.Nodes.Count == 0 ? "empty chart"
                    : errs.Count == 0 ? "the chart is complete" : "not run yet: " + errs[0] + (errs.Count > 1 ? " (+" + (errs.Count - 1) + " more)" : "");
                string live = st.Live != null && st.Live == Debug.TestLive() ? "   |   test mode: a pretend building runs it (tick " + st.Live.Ticks + ")"
                    : LivePath(st.Id) == null ? "   |   the building registers at the next launch; placed copies run the chart from then"
                    : st.Live != null ? "   |   live: a placed copy runs it (tick " + st.Live.Ticks + ")" : "   |   no placed copy is running it";
                return (st.Note != null ? st.Note + "   |   " : "") + check + live;
            }

            private static Vector2 Mouse(Vector2 screen)
            {
                RectTransformUtility.ScreenPointToLocalPointInRectangle(st.Content, screen, null, out Vector2 p);
                return new Vector2(p.x, -p.y);
            }

            /// <summary>The port dot under <paramref name="g"/> (chart space), or null.</summary>
            private static (LogicGraph.Node n, string port, bool output)? DotHit(Vector2 g)
            {
                for (int j = st.G.Nodes.Count - 1; j >= 0; j--)
                {
                    LogicGraph.Node n = st.G.Nodes[j];
                    LogicGraph.KindSpec k = LogicGraph.Spec(n.Kind);
                    if (k == null) continue;
                    foreach (LogicGraph.PortSpec p in k.Out) if ((DotAt(n, p.Name, true) - g).sqrMagnitude < 81f) return (n, p.Name, true);
                    foreach (LogicGraph.PortSpec p in k.In) if ((DotAt(n, p.Name, false) - g).sqrMagnitude < 81f) return (n, p.Name, false);
                }
                return null;
            }

            private static LogicGraph.Node NodeHit(Vector2 g)
            {
                for (int j = st.G.Nodes.Count - 1; j >= 0; j--)
                {
                    LogicGraph.Node n = st.G.Nodes[j];
                    LogicGraph.KindSpec k = LogicGraph.Spec(n.Kind);
                    if (k != null && g.x >= n.X && g.x <= n.X + NodeW && g.y >= n.Y && g.y <= n.Y + HeightOf(k)) return n;
                }
                return null;
            }

            public static void Tick(KanimStudioScreen s)
            {
                if (st == null) return;
                if (st.Root == null) { st = null; return; } // closed by Esc, another dialog or a rebuild
                try
                {
                    float now = Time.unscaledTime;
                    if (now >= st.PollAt && st.Drag == 0 && !st.Stock)
                    {
                        st.PollAt = now + 0.5f;
                        Parts.Poll(); // logic editor: a studio undo of a components change
                        // A studio undo / redo (Ctrl+Z, Ctrl+Y) or an edit outside rewrote the project's file: show it.
                        // An undo of the chart's first write deletes the file: an empty chart ("" so a redo shows again).
                        string text = System.IO.File.Exists(st.ProjectPath) ? System.IO.File.ReadAllText(st.ProjectPath) : st.Written != null ? "" : null;
                        if (text != null && st.Written != null && text != st.Written)
                        {
                            Load(text);
                            Push();
                            st.Note = "reloaded the chart (undo, redo or an edit outside the studio)";
                            Redraw();
                            Inspect(true);
                        }
                    }
                    if (now >= st.LiveAt && st.Drag == 0)
                    {
                        st.LiveAt = now + 1f;
                        LogicGraph.Program live = Debug.TestLive(); // test mode: the pretend building's values
                        if (live == null)
                            foreach (LogicGraphRunner r in UnityEngine.Object.FindObjectsOfType<LogicGraphRunner>())
                                if (r != null && r.Program != null && r.gameObject.PrefabID().Name == st.Id) { live = r.Program; break; }
                        long ticks = live != null ? live.Ticks : -1;
                        if (live != st.Live || ticks != st.LiveTicks) { st.Live = live; st.LiveTicks = ticks; Redraw(); }
                        Debug.Refresh(); // G3: the open Why / Trace view shows the newest values
                    }
                    Mouse0(s);
                    if (st.Drag == 0 && st.Sel != null && UnityEngine.Input.GetKeyDown(KeyCode.Delete)) Remove(st.Sel);
                }
                catch (Exception e)
                {
                    st.Drag = 0;
                    LiveLog.Write("studio logic: " + e);
                    st.Note = "error: " + e.Message;
                }
            }

            private static void Mouse0(KanimStudioScreen s)
            {
                Vector2 screen = UnityEngine.Input.mousePosition;
                bool over = RectTransformUtility.RectangleContainsScreenPoint(st.View, screen, null);
                Vector2 g = Mouse(screen);
                float k = st.Root.lossyScale.x > 1e-4f ? st.Root.lossyScale.x : 1f;
                if (st.Drag == 0 && over)
                {
                    float wheel = UnityEngine.Input.mouseScrollDelta.y;
                    if (wheel != 0f) st.Content.anchoredPosition += new Vector2(0f, -wheel * 40f);
                    if (UnityEngine.Input.GetMouseButtonDown(1) || UnityEngine.Input.GetMouseButtonDown(2))
                    {
                        st.Drag = 3; st.Start = screen; st.Pan0 = st.Content.anchoredPosition;
                    }
                    else if (UnityEngine.Input.GetMouseButtonDown(0))
                    {
                        var dot = DotHit(g);
                        LogicGraph.Node hit = NodeHit(g);
                        if (dot != null && dot.Value.output)
                        {
                            st.Drag = 2; st.DragNode = dot.Value.n.Id; st.DragPort = dot.Value.port; st.PickedUp = null;
                        }
                        else if (dot != null && st.G.Wires.FirstOrDefault(x => x.To == dot.Value.n.Id && x.In == dot.Value.port) is LogicGraph.Wire held)
                        {
                            // Picking a wire up by its input end: drop it on another input to move it, on nothing to remove it.
                            st.G.Wires.Remove(held);
                            st.Drag = 2; st.DragNode = held.From; st.DragPort = held.Out; st.PickedUp = held;
                            DrawWires();
                        }
                        else if (hit != null)
                        {
                            bool changed = st.Sel != hit.Id;
                            st.Sel = hit.Id;
                            st.Drag = 1; st.Start = g; st.Node0 = new Vector2(hit.X, hit.Y); st.Moved = false;
                            st.G.Nodes.Remove(hit); st.G.Nodes.Add(hit); // on top
                            if (changed) { Redraw(); Inspect(true); }
                        }
                        else
                        {
                            if (st.Sel != null) { st.Sel = null; Redraw(); Inspect(true); }
                            st.Drag = 3; st.Start = screen; st.Pan0 = st.Content.anchoredPosition;
                        }
                    }
                }
                if (st.Drag == 1)
                {
                    LogicGraph.Node n = st.G.Find(st.Sel);
                    if (n == null) { st.Drag = 0; return; }
                    float x = Mathf.Round((st.Node0.x + g.x - st.Start.x) / 4f) * 4f, y = Mathf.Round((st.Node0.y + g.y - st.Start.y) / 4f) * 4f;
                    if (x != n.X || y != n.Y)
                    {
                        n.X = x; n.Y = y; st.Moved = true;
                        if (st.Boxes.TryGetValue(n.Id, out RectTransform box)) { box.anchoredPosition = new Vector2(x, -y); box.SetAsLastSibling(); }
                        DrawWires();
                    }
                    if (!UnityEngine.Input.GetMouseButton(0))
                    {
                        st.Drag = 0;
                        if (st.Moved) Commit("moved " + n.Id);
                    }
                }
                else if (st.Drag == 2)
                {
                    for (int i = st.DragLayer.childCount - 1; i >= 0; i--) Destroy(st.DragLayer.GetChild(i).gameObject);
                    LogicGraph.Node a = st.G.Find(st.DragNode);
                    LogicGraph.PortSpec o = a != null ? LogicGraph.Spec(a.Kind)?.OutPort(st.DragPort) : null;
                    if (a == null || o == null) { st.Drag = 0; return; }
                    if (UnityEngine.Input.GetMouseButton(0)) { Curve(st.DragLayer, TypeColour(o.Type), DotAt(a, st.DragPort, true), g, 2f); return; }
                    st.Drag = 0;
                    var dot = DotHit(g);
                    LogicGraph.Wire picked = st.PickedUp;
                    st.PickedUp = null;
                    if (dot == null || dot.Value.output)
                    {
                        if (picked != null) Commit("removed the wire " + picked);
                        else st.Note = "drop the wire on a dot on the left edge of a block (an input)";
                        Redraw();
                        return;
                    }
                    var w = new LogicGraph.Wire { From = st.DragNode, Out = st.DragPort, To = dot.Value.n.Id, In = dot.Value.port };
                    LogicGraph.Wire old = st.G.Wires.FirstOrDefault(x => x.To == w.To && x.In == w.In);
                    if (old != null) st.G.Wires.Remove(old); // a wire dropped on a wired input replaces that wire
                    string why = LogicGraph.CanWire(st.G, w);
                    if (why == null) { st.G.Wires.Add(w); Commit("wired " + w + (old != null ? " (replaced " + old + ")" : "")); }
                    else
                    {
                        if (old != null) st.G.Wires.Add(old);
                        if (picked != null) Commit("removed the wire " + picked + "; " + why);
                        else st.Note = "no wire: " + why;
                    }
                    Redraw();
                }
                else if (st.Drag == 3)
                {
                    st.Content.anchoredPosition = st.Pan0 + (screen - st.Start) / k;
                    if (!UnityEngine.Input.GetMouseButton(0) && !UnityEngine.Input.GetMouseButton(1) && !UnityEngine.Input.GetMouseButton(2)) st.Drag = 0;
                }
            }

            /// <summary>Scrolls the view to the chart's top-left block.</summary>
            private static void Home()
            {
                if (st == null) return;
                float x = st.G.Nodes.Count > 0 ? st.G.Nodes.Min(n => n.X) : 0f, y = st.G.Nodes.Count > 0 ? st.G.Nodes.Min(n => n.Y) : 0f;
                st.Content.anchoredPosition = new Vector2(24f - x, -(24f - y));
            }

            private static string NewId(string kind)
            {
                string stem = kind.Length > 0 ? char.ToLowerInvariant(kind[0]) + kind.Substring(1) : "n";
                for (int i = 1; ; i++) if (st.G.Find(stem + i) == null) return stem + i;
            }

            /// <summary>True when a block of height <paramref name="h"/> at (<paramref name="px"/>, <paramref name="py"/>) would come within 12 px of a block on the chart.</summary>
            private static bool Covers(float px, float py, float h)
            {
                foreach (LogicGraph.Node n in st.G.Nodes)
                {
                    LogicGraph.KindSpec nk = LogicGraph.Spec(n.Kind);
                    float nh = nk != null ? HeightOf(nk) : HeadH + RowH;
                    if (px < n.X + NodeW + 12f && n.X < px + NodeW + 12f && py < n.Y + nh + 12f && n.Y < py + h + 12f) return true;
                }
                return false;
            }

            private static void Add(string kind)
            {
                if (st == null) return;
                if (st.Stock) { st.Note = "a game building is read-only: make a building from it to give it a chart"; st.Foot.text = Status(); return; }
                LogicGraph.KindSpec k = LogicGraph.Spec(kind);
                if (k == null) return;
                Vector2 size = st.View.rect.size;
                Vector2 pan = st.Content.anchoredPosition;
                float x = Mathf.Round((size.x * 0.5f - NodeW * 0.5f - pan.x) / 4f) * 4f, y = Mathf.Round((size.y * 0.4f + pan.y) / 4f) * 4f;
                // A new block never covers another: step down past every block it would overlap (12 px gap), a new column after 20 steps.
                float h = HeightOf(k);
                for (int i = 0; i < 400 && Covers(x, y, h); i++) { y += 24f; if (i % 20 == 19) { y -= 480f; x += NodeW + 24f; } }
                var node = new LogicGraph.Node { Id = NewId(kind), Kind = kind, X = x, Y = y };
                foreach (LogicGraph.ParamSpec p in k.Params) node.P[p.Name] = p.Default;
                st.G.Nodes.Add(node);
                st.Sel = node.Id;
                Commit("added " + k.Title + " (" + node.Id + ")");
                Redraw();
                Inspect(true);
            }

            private static void Remove(string id)
            {
                LogicGraph.Node n = st.G.Find(id);
                if (n == null) return;
                st.G.Nodes.Remove(n);
                int w = st.G.Wires.RemoveAll(x => x.From == id || x.To == id);
                st.Sel = null;
                Commit("deleted " + id + (w > 0 ? " and its " + w + " wire(s)" : ""));
                Redraw();
                Inspect(true);
            }

            /// <summary>Writes the chart: the project's .logic (a studio undo step) and the game's live copy.</summary>
            private static void Commit(string what)
            {
                if (st.Stock) return; // a game building is never written
                string text = LogicGraph.Write(st.G);
                try
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(st.ProjectPath));
                    KanimBackup.Before(st.ProjectPath);
                    System.IO.File.WriteAllText(st.ProjectPath, text);
                    st.Written = text;
                    Push();
                    st.Note = what;
                }
                catch (Exception e)
                {
                    st.Note = what + ", NOT SAVED: " + e.Message;
                    LiveLog.Write("studio logic: save " + st.ProjectPath + ": " + e);
                }
                st.Foot.text = Status();
            }

            /// <summary>Hands the chart to the game's copy of the building (LogicGraphFiles re-reads it on the next tick).</summary>
            private static void Push()
            {
                if (LivePath(st.Id) == null) return;
                string why = LogicGraphFiles.Save(st.Id, st.G);
                if (why != null) st.Note = (st.Note != null ? st.Note + "; " : "") + why;
            }

            private static TextMeshProUGUI Line(string text, float size, Color c, float h = 0f)
            {
                TextMeshProUGUI t = Text(st.Inspector, text, size, TextAlignmentOptions.TopLeft);
                t.color = c;
                t.enableWordWrapping = true;
                if (h > 0f) t.gameObject.AddComponent<LayoutElement>().preferredHeight = h;
                return t;
            }

            /// <summary>The right pane: the picked block's settings, or how to use the chart when none is picked.</summary>
            private static void Inspect(bool force)
            {
                string key = st.Sel ?? "";
                if (!force && key == st.InspectedFor) return;
                st.InspectedFor = key;
                for (int i = st.Inspector.childCount - 1; i >= 0; i--)
                {
                    Transform c = st.Inspector.GetChild(i);
                    c.SetParent(null, false);
                    Destroy(c.gameObject);
                }
                if (Debug.Mode != null) { Debug.Show(); return; } // G3: Why didn't it run? / Trace
                LogicGraph.Node n = st.Sel != null ? st.G.Find(st.Sel) : null;
                LogicGraph.KindSpec k = n != null ? LogicGraph.Spec(n.Kind) : null;
                if (n == null || k == null) { Parts.Show(); return; } // logic editor: the COMPONENTS forms, and the help
                Theme.Heading(Line(k.Title + "   (" + n.Id + ")", 13, GroupColour(k.Group), 20f), 14f);
                Line(k.Help, 11.5f, Skin.Faint);
                Debug.Buttons(n.Id);
                foreach (LogicGraph.PortSpec p in k.In)
                {
                    LogicGraph.Wire w = st.G.Wires.FirstOrDefault(x => x.To == n.Id && x.In == p.Name);
                    string how = w != null ? "from " + w.From + "." + w.Out
                        : k.Param(p.Name) != null ? "not wired: uses the value below" : p.Default != 0f ? "not wired: always on" : "not wired: off / 0";
                    Line("in  " + p.Name + " (" + (p.Type == LogicGraph.PortType.Bool ? "on/off" : "number") + "): " + how, 11f, Skin.Ink);
                }
                foreach (LogicGraph.PortSpec p in k.Out)
                    Line("out " + p.Name + " (" + (p.Type == LogicGraph.PortType.Bool ? "on/off" : "number") + ")", 11f, Skin.Ink);
                foreach (LogicGraph.ParamSpec p in k.Params)
                {
                    string name = p.Name;
                    Line(name + (k.InPort(name) != null ? " (when its input is not wired)" : ""), 11.5f, Skin.Ink, 16f);
                    if (p.Choices != null && p.Choices.Length > 0)
                    {
                        var rowGo = new GameObject("choices", typeof(RectTransform));
                        rowGo.layer = 5;
                        rowGo.transform.SetParent(st.Inspector, false);
                        var grid = rowGo.AddComponent<GridLayoutGroup>();
                        grid.cellSize = new Vector2(52f, 22f);
                        grid.spacing = new Vector2(3f, 3f);
                        rowGo.AddComponent<LayoutElement>().preferredHeight = ((p.Choices.Length + 3) / 4) * 25f;
                        string cur = n.Param(name);
                        foreach (string ch in p.Choices)
                        {
                            string v = ch;
                            Sai.Btn(rowGo.transform, v, () => Set(n.Id, name, v), 0f, v == cur);
                        }
                    }
                    else if (p.IsElement) ElementList(n.Id, name, n.Param(name), p.Default.Length == 0, k.Params.Count(x => x.IsElement) > 1 ? 130f : 220f);
                    else
                    {
                        TMP_InputField f = Input(st.Inspector, n.Param(name));
                        string node = n.Id;
                        f.onEndEdit.AddListener(v => Set(node, name, v));
                    }
                }
                if (k.Params.Any(p => p.Name == "port")) Line("port: the automation port's ID on the base building (LogicOperational, LogicPort, ...)", 10.5f, Skin.Faint);
                Button(st.Inspector, "Delete block", () => { if (st != null) Remove(n.Id); }, 110f);
            }

            /// <summary>The element setting as a pick list of the game's elements, narrowed by the box above it. The value kept is the element's ID, the name
            /// ElementLoader.FindElementByName reads (ElementLoader), shown with the game's own name and its state.</summary>
            private static void ElementList(string id, string name, string cur, bool allowAny, float listH) =>
                ElementPick(cur, allowAny, listH, v => Set(id, name, v));

            /// <summary>The element pick list (ElementList's body), handing the picked ID to <paramref name="pick"/>.</summary>
            private static void ElementPick(string cur, bool allowAny, float listH, Action<string> pick)
            {
                var all = new List<(string v, string label)>();
                if (allowAny) all.Add(("", "(any element)"));
                foreach (Element el in ElementLoader.elements.Where(e => e != null && !e.disabled && !e.IsVacuum)
                             .OrderBy(e => e.IsGas ? 0 : e.IsLiquid ? 1 : 2).ThenBy(e => global::STRINGS.UI.StripLinkFormatting(e.name ?? "")))
                {
                    string shown = global::STRINGS.UI.StripLinkFormatting(el.name ?? el.id.ToString());
                    all.Add((el.id.ToString(), shown + (el.IsGas ? "  (gas)" : el.IsLiquid ? "  (liquid)" : "  (solid)")));
                }
                string now = all.Where(a => a.v == (cur ?? "")).Select(a => a.label).FirstOrDefault();
                Line("now: " + (now ?? (string.IsNullOrEmpty(cur) ? "none" : cur + "  (not an element: pick one below)")), 11f,
                     now != null ? Skin.Ink : new Color(0.85f, 0.25f, 0.2f, 1f), 16f);
                Line("type to narrow the list, click to pick", 10.5f, Skin.Faint, 14f);
                TMP_InputField filter = Input(st.Inspector, "");
                RectTransform frame = Box(st.Inspector, "elements", Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                frame.gameObject.AddComponent<LayoutElement>().preferredHeight = listH;
                RectTransform view = Box(frame, "in", Skin.Pane, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                view.gameObject.AddComponent<RectMask2D>();
                var go = new GameObject("list", typeof(RectTransform));
                go.layer = 5;
                var list = (RectTransform)go.transform;
                list.SetParent(view, false);
                list.anchorMin = new Vector2(0, 1); list.anchorMax = Vector2.one; list.pivot = new Vector2(0.5f, 1f);
                list.offsetMin = list.offsetMax = Vector2.zero;
                var vl = go.AddComponent<VerticalLayoutGroup>();
                vl.spacing = 1; vl.padding = new RectOffset(2, 2, 2, 2);
                vl.childForceExpandHeight = false; vl.childControlHeight = true; vl.childControlWidth = true; vl.childForceExpandWidth = true;
                go.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
                var scroll = view.gameObject.AddComponent<ScrollRect>();
                scroll.content = list; scroll.viewport = view;
                scroll.horizontal = false; scroll.movementType = ScrollRect.MovementType.Clamped;
                scroll.scrollSensitivity = 30f;
                VScroll(frame, scroll, Skin.Pane, Skin.Edge);
                void Show(string f)
                {
                    for (int i = list.childCount - 1; i >= 0; i--)
                    {
                        Transform c = list.GetChild(i);
                        c.SetParent(null, false);
                        Destroy(c.gameObject);
                    }
                    f = (f ?? "").Trim();
                    foreach ((string v, string label) a in all)
                    {
                        if (f.Length > 0 && a.label.IndexOf(f, StringComparison.OrdinalIgnoreCase) < 0 && a.v.IndexOf(f, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        string v = a.v;
                        Button b = Sai.Btn(list, a.label, () => pick(v), 0f, v == (cur ?? ""));
                        b.GetComponent<LayoutElement>().preferredHeight = 20f;
                        b.GetComponentInChildren<TextMeshProUGUI>().alignment = TextAlignmentOptions.MidlineLeft;
                    }
                    scroll.verticalNormalizedPosition = 1f;
                }
                filter.onValueChanged.AddListener(Show);
                Show("");
            }

            private static void Set(string id, string name, string v)
            {
                if (st == null) return;
                LogicGraph.Node n = st.G.Find(id);
                LogicGraph.ParamSpec p = n != null ? LogicGraph.Spec(n.Kind)?.Param(name) : null;
                if (p == null) return;
                v = (v ?? "").Trim();
                if (n.Param(name) == v) return;
                if (p.Numeric && !LogicGraph.Num(v, out _)) { st.Note = name + ": \"" + v + "\" is not a number (use a dot for decimals)"; Inspect(true); st.Foot.text = Status(); return; }
                string warn = p.IsElement && v.Length > 0 && ElementLoader.FindElementByName(v) == null
                    ? " (no element is named " + v + ": the block does nothing until it names one)" : "";
                n.P[name] = v;
                Commit(id + " " + name + " = " + v + warn);
                Redraw();
                Inspect(true);
            }
            /// <summary>Building logic editor G3 debug: in the right pane, "Why didn't it run?"
            /// for the picked block (LogicGraph.Why on a placed copy's program: when it last ran, the chain of blocks holding its
            /// input off with their values now, what a Do block needs, and the building's state) and a per-building Trace
            /// (LogicGraph.Trace: on/off changes, numbers when asked, Do blocks starting and stopping, by tick), refreshed each
            /// second; Next copy steps through the placed copies. A new type, so it arrives by EnC.</summary>
            private static class Debug
            {
                public static string Mode, WhyFor; // Mode: null, "why", "trace"
                private static int copy;

                /// <summary>Opening the logic screen for a building starts outside debug: a Why/Trace/Test pane and the pretend
                /// building's state belong to the building they were opened on.</summary>
                public static void Forget()
                {
                    Mode = WhyFor = null; copy = 0;
                    Test.Host = null; Test.Prog = null; Test.Written = Test.Note = null; Test.Playing = false;
                }
                private static LogicGraph.Program traced;

                private static List<LogicGraphRunner> Copies() =>
                    UnityEngine.Object.FindObjectsOfType<LogicGraphRunner>()
                        .Where(r => r != null && r.gameObject.PrefabID().Name == st.Id)
                        .OrderBy(r => Grid.PosToCell(r)).ToList();

                private static LogicGraphRunner Copy(out int at, out int count)
                {
                    List<LogicGraphRunner> all = Copies();
                    count = all.Count;
                    at = count > 0 ? ((copy % count) + count) % count : -1;
                    return at >= 0 ? all[at] : null;
                }

                private static void Row(params (string label, System.Action click, float w)[] bs)
                {
                    var go = new GameObject("buttons", typeof(RectTransform));
                    go.layer = 5;
                    go.transform.SetParent(st.Inspector, false);
                    var hl = go.AddComponent<HorizontalLayoutGroup>();
                    hl.spacing = 4; hl.childAlignment = TextAnchor.MiddleLeft;
                    hl.childControlWidth = hl.childControlHeight = true; hl.childForceExpandWidth = hl.childForceExpandHeight = false;
                    go.AddComponent<LayoutElement>().preferredHeight = 24f;
                    foreach ((string label, System.Action click, float w) b in bs) Button(go.transform, b.label, b.click, b.w);
                }

                /// <summary>The debug buttons under a picked block (<paramref name="node"/>) or under the components pane (null).</summary>
                public static void Buttons(string node)
                {
                    if (st.Stock) return; // a game building has no chart to debug; a building made this game launch (not registered until the next launch) still gets Test, and Why/Trace say no placed copy
                    // Widths plus the 4 px gaps fill the inspector's inner width (InsW 248 - 16 padding = 232) and no more.
                    if (node != null) Row(("Why didn't it run?", () => { Mode = "why"; WhyFor = node; Inspect(true); }, 120f), ("Trace", () => { Mode = "trace"; Inspect(true); }, 54f),
                                          ("Test", () => { Mode = "test"; Inspect(true); }, 50f));
                    else Row(("Trace this building", () => { Mode = "trace"; Inspect(true); }, 128f), ("Test the chart", () => { Mode = "test"; Inspect(true); }, 100f));
                }

                /// <summary>From Logic.Tick once a second: the open debug view shows the newest values.</summary>
                public static void Refresh()
                {
                    if (Mode == "test") { Test.Refresh(); return; }
                    if (Mode != null && st.Drag == 0) Inspect(true);
                }

                /// <summary>The test program while test mode is open (the canvas shows its wire values), else null.</summary>
                public static LogicGraph.Program TestLive() => Mode == "test" ? Test.Prog : null;

                private static string Facts(LogicGraphRunner r)
                {
                    LogicGraph.IHost h = r;
                    var f = new List<string> { "operational " + (h.Operational() ? "yes" : "no") };
                    if (r.GetComponent<EnergyConsumer>() != null) f.Add("powered " + (h.Powered() ? "yes" : "no") + ", " + LogicGraph.F(h.Watts()) + " W");
                    Building b = r.GetComponent<Building>();
                    if (b != null && b.Def.InputConduitType != ConduitType.None) f.Add("input pipe " + (h.PipeConnected(true) ? "connected, " + LogicGraph.F(h.PipeKg(true, "")) + " kg in it" : "not connected"));
                    if (b != null && b.Def.OutputConduitType != ConduitType.None) f.Add("output pipe " + (h.PipeConnected(false) ? (h.PipeFull(false) ? "connected, full" : "connected, has room") : "not connected"));
                    Storage s = r.GetComponent<Storage>();
                    if (s != null)
                    {
                        string items = string.Join(", ", s.items.Where(i => i != null).Select(i => i.GetComponent<PrimaryElement>()).Where(p => p != null)
                            .GroupBy(p => p.ElementID).Select(gr => ElementLoader.FindElementByHash(gr.Key)?.id.ToString() + " " + LogicGraph.F(gr.Sum(p => p.Mass)) + " kg"));
                        f.Add("storage " + (items.Length > 0 ? items : "empty"));
                    }
                    f.Add(LogicGraph.F(h.Celsius()) + " °C");
                    return string.Join("; ", f);
                }

                public static void Show()
                {
                    if (Mode == "test") { Test.Show(); return; }
                    LogicGraphRunner r = Copy(out int at, out int count);
                    string which = count == 0 ? "no placed copy in the colony" : "copy " + (at + 1) + " of " + count + " (cell " + Grid.PosToCell(r) + ")";
                    LogicGraph.Program p = r != null ? r.Program : null;
                    LogicGraphFiles.Entry e = LogicGraphFiles.Get(st.Id);
                    LogicGraph.Graph g = e != null && e.Graph != null ? e.Graph : st.G;
                    var back = ("Back", (System.Action)(() => { Mode = null; Inspect(true); }), 60f);
                    var next = ("Next copy", (System.Action)(() => { copy++; Inspect(true); }), 80f);
                    string notRunning = r == null ? "place one in the colony to debug it, or press Test to try the chart on a pretend building"
                        : p != null ? null
                        : e == null || e.Graph == null ? "this copy runs no chart: " + (e != null && e.Errors.Count > 0 ? string.Join("; ", e.Errors) : "the game has no chart file for it")
                        : "this copy's chart stopped on an error (LIVEDEV-LOGIC line in Player.log); it starts again when the chart changes";
                    if (Mode == "why")
                    {
                        if (st.Sel != null) WhyFor = st.Sel;
                        LogicGraph.Node n = WhyFor != null ? st.G.Find(WhyFor) : null;
                        LogicGraph.KindSpec k = n != null ? LogicGraph.Spec(n.Kind) : null;
                        Theme.Heading(Line("Why didn't it run: " + (k != null ? k.Title + " (" + n.Id + ")" : WhyFor ?? "no block"), 13, k != null ? GroupColour(k.Group) : Skin.Ink, 20f), 14f);
                        Line(which + "; refreshed every second; pick another block to ask about it", 10.5f, Skin.Faint);
                        if (notRunning != null) Line(notRunning, 11.5f, Skin.Ink);
                        else if (n != null)
                        {
                            foreach (string l in LogicGraph.Why(g, p, n.Id)) Line(l, 11f, l.StartsWith(" ") ? Skin.Faint : Skin.Ink);
                            Line("the building now: " + Facts(r), 11f, Skin.Ink);
                        }
                        Row(back, ("Trace", () => { Mode = "trace"; Inspect(true); }, 60f), ("Test", () => { Mode = "test"; Inspect(true); }, 50f), next);
                        return;
                    }
                    LogicGraph.Trace tr = LogicGraph.Trace.Of(p);
                    if (tr != null && traced != null && traced != p && LogicGraph.Trace.Of(traced) is LogicGraph.Trace old && old.On)
                    {
                        old.Stop(traced);
                        tr.Numbers = old.Numbers;
                        tr.Start(p); // the chart changed and the copy recompiled: keep tracing it
                    }
                    if (tr != null && tr.On) traced = p;
                    Theme.Heading(Line("Trace: " + st.Id, 13, Skin.Ink, 20f), 14f);
                    Line(which + (tr != null ? (tr.On ? "; tracing, " : "; stopped, ") + tr.Lines.Count + " lines, newest first" : ""), 10.5f, Skin.Faint);
                    if (notRunning != null) Line(notRunning, 11.5f, Skin.Ink);
                    else if (tr == null) Line("this copy runs a chart compiled before the debug build: change the chart once (move a block) so it recompiles", 11.5f, Skin.Ink);
                    else
                    {
                        Row((tr.On ? "Stop" : "Start", () => { if (tr.On) tr.Stop(p); else { tr.Start(p); traced = p; } Inspect(true); }, 60f),
                            (tr.Numbers ? "Numbers: on" : "Numbers: off", () => { tr.Numbers = !tr.Numbers; Inspect(true); }, 100f),
                            ("Clear", () => { tr.Lines.Clear(); Inspect(true); }, 60f));
                        RectTransform frame = Box(st.Inspector, "trace", Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                        LayoutElement le = frame.gameObject.AddComponent<LayoutElement>();
                        le.preferredHeight = 120f; le.flexibleHeight = 1f;
                        RectTransform view = Box(frame, "in", Skin.Field, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                        view.gameObject.AddComponent<RectMask2D>();
                        var lines = new List<string>();
                        for (int i = tr.Lines.Count - 1; i >= 0 && lines.Count < 80; i--) lines.Add(tr.Lines[i]);
                        TextMeshProUGUI t = Text(view, lines.Count > 0 ? string.Join("\n", lines) : "(nothing yet: a line appears when an on / off output changes or a Do block starts or stops)",
                                                 10.5f, TextAlignmentOptions.TopLeft);
                        t.color = Skin.Ink;
                        t.enableWordWrapping = true;
                        t.overflowMode = TextOverflowModes.Truncate;
                        Fill(t.rectTransform, 4, 4, -4, -4);
                        Line("the building now: " + Facts(r), 11f, Skin.Ink);
                    }
                    Row(back, ("Test", () => { Mode = "test"; Inspect(true); }, 50f), next);
                }

                /// <summary>Chart test mode: the chart in the editor runs on a
                /// pretend building (LogicGraph.TestHost) with inputs set by hand, so Why and Trace work with no placed copy and
                /// nothing in the colony changes. Step runs one 200 ms tick, Run 5 s runs 25, Play runs 5 a second; the canvas
                /// wires show the test values. A chart edit recompiles it and keeps the inputs. A new type, so it arrives by EnC.</summary>
                private static class Test
                {
                    public static LogicGraph.TestHost Host;
                    public static LogicGraph.Program Prog;
                    public static string Written, Note;
                    public static bool Playing;

                    private static void Compile()
                    {
                        string text = LogicGraph.Write(st.G);
                        if (Prog != null && text == Written) return;
                        Written = text;
                        Prog = null;
                        if (LogicGraph.Validate(st.G).Count > 0) return;
                        if (Host == null) Host = new LogicGraph.TestHost();
                        try
                        {
                            Prog = LogicGraph.Compile(st.G, Host);
                            LogicGraph.Trace.For(Prog).Start(Prog);
                        }
                        catch (Exception e) { Prog = null; Note = "the chart did not compile: " + e.Message; }
                    }

                    private static void Run(int ticks)
                    {
                        Compile();
                        if (Prog == null) return;
                        try { for (int i = 0; i < ticks; i++) Host.Step(Prog); }
                        catch (Exception e) { Playing = false; Note = "the chart stopped on an error: " + e.Message; LiveLog.Write("LIVEDEV-LOGIC test " + st.Id + " tick failed: " + e); }
                        st.Live = Prog; st.LiveTicks = Prog.Ticks;
                        Redraw();
                    }

                    private static void Reset()
                    {
                        Host = null; Prog = null; Written = null; Note = null; Playing = false;
                        Compile();
                        st.Live = Prog; st.LiveTicks = Prog != null ? Prog.Ticks : -1;
                        Redraw();
                    }

                    /// <summary>Once a second: Play runs 5 ticks; the pane is rebuilt unless a box has the keyboard.</summary>
                    public static void Refresh()
                    {
                        if (Playing) Run(5);
                        GameObject typing = UnityEngine.EventSystems.EventSystem.current != null ? UnityEngine.EventSystems.EventSystem.current.currentSelectedGameObject : null;
                        if (st.Drag == 0 && (typing == null || typing.GetComponentInParent<TMP_InputField>() == null)) Inspect(true);
                    }

                    public static void Show()
                    {
                        Compile();
                        Theme.Heading(Line("Test mode: a pretend " + st.Id, 13, Skin.Ink, 20f), 14f);
                        Line("nothing in the colony changes; set what the building would read, then Step or Play. The wires show these values.", 10.5f, Skin.Faint);
                        List<string> errs = LogicGraph.Validate(st.G);
                        if (errs.Count > 0)
                        {
                            Line("the chart cannot run yet: " + string.Join("; ", errs), 11.5f, Skin.Ink);
                            Row(("Back", () => { Mode = null; Playing = false; Inspect(true); }, 60f));
                            return;
                        }
                        if (Note != null) Line(Note, 11f, Skin.Ink);
                        if (Prog == null) { Row(("Back", () => { Mode = null; Playing = false; Inspect(true); }, 60f), ("Reset", Reset, 60f)); return; }
                        Line("t" + Prog.Ticks + " (" + LogicGraph.F(Prog.Ticks * 0.2f) + " s)" + (Playing ? ", playing" : ""), 11f, Skin.Faint);
                        Row(("Step", () => { Run(1); Inspect(true); }, 50f), ("Run 5 s", () => { Run(25); Inspect(true); }, 64f),
                            (Playing ? "Pause" : "Play", () => { Playing = !Playing; Inspect(true); }, 56f), ("Reset", () => { Reset(); Inspect(true); }, 56f));
                        Theme.Heading(Line("What it reads", 12, Skin.Ink, 18f), 12f);
                        List<LogicGraph.TestHost.Input> ins = LogicGraph.TestHost.Inputs(st.G);
                        if (ins.Count == 0 && !st.G.Nodes.Any(n => n.Kind == "WorkDone")) Line("the chart reads nothing from the building (only timers, numbers and variables)", 10.5f, Skin.Faint);
                        foreach (LogicGraph.TestHost.Input i in ins)
                        {
                            string key = i.Key;
                            if (i.IsBool)
                            {
                                RectTransform row = Sai.HRow(st.Inspector, 20f, 2f);
                                bool on = Host.Get(key) == "on";
                                Sai.Check(row, i.Label, on, () => { Host.Set(key, on ? "off" : "on"); Inspect(true); });
                                continue;
                            }
                            Line(i.Label, 10.5f, Skin.Faint);
                            TMP_InputField f = Input(st.Inspector, Host.Get(key));
                            f.onEndEdit.AddListener(v => { Note = Host.Set(key, v.Trim()); Inspect(true); });
                        }
                        if (st.G.Nodes.Any(n => n.Kind == "WorkDone"))
                            Row(("A dupe finishes work", () => { Host.Work++; Run(1); Inspect(true); }, 150f));
                        Theme.Heading(Line("What it does", 12, Skin.Ink, 18f), 12f);
                        foreach (string o in Host.Outputs()) Line(o, 11f, Skin.Ink);
                        LogicGraph.Node n0 = st.Sel != null ? st.G.Find(st.Sel) : null;
                        LogicGraph.KindSpec k = n0 != null ? LogicGraph.Spec(n0.Kind) : null;
                        if (k != null)
                        {
                            Theme.Heading(Line("Why: " + k.Title + " (" + n0.Id + ")", 12, GroupColour(k.Group), 18f), 12f);
                            foreach (string l in LogicGraph.Why(st.G, Prog, n0.Id)) Line(l, 11f, l.StartsWith(" ") ? Skin.Faint : Skin.Ink);
                        }
                        else Line("pick a block to see why it did or did not run", 10.5f, Skin.Faint);
                        LogicGraph.Trace tr = LogicGraph.Trace.Of(Prog);
                        if (tr != null)
                        {
                            Theme.Heading(Line("Trace", 12, Skin.Ink, 18f), 12f);
                            Row((tr.Numbers ? "Numbers: on" : "Numbers: off", () => { tr.Numbers = !tr.Numbers; Inspect(true); }, 100f), ("Clear", () => { tr.Lines.Clear(); Inspect(true); }, 60f));
                            var lines = new List<string>();
                            for (int j = tr.Lines.Count - 1; j >= 0 && lines.Count < 40; j--) lines.Add(tr.Lines[j]);
                            Line(lines.Count > 0 ? string.Join("\n", lines) : "(nothing yet: Step or Play)", 10.5f, Skin.Faint);
                        }
                        Row(("Back", () => { Mode = null; Playing = false; Inspect(true); }, 60f));
                    }
                }
            }

            /// <summary>Building logic editor, the COMPONENTS forms: with no block picked, the
            /// right pane lists the numbers of the base building's components (CloneTune.Fields: power, storage, converter
            /// inputs and outputs, absorbers, emitters, light) beside the base value; a change is kept as a set. line in the
            /// project's clone file (a studio undo step) and its registered copy, and goes at once onto the building and every
            /// placed copy (CloneTune.Live). An element setting opens the element list in the pane. A new type, so it arrives by EnC.</summary>
            private static class Parts
            {
                public static string PickFor, ForId, Written;
                public static bool Help;

                private static string BaseOf(string clone)
                {
                    if (clone == null || !System.IO.File.Exists(clone)) return null;
                    foreach (string raw in System.IO.File.ReadAllLines(clone))
                    {
                        string l = raw.Trim();
                        // A blank building (KanimClones.Blank) has no base: its own def carries the values.
                        if (l.StartsWith("base=", StringComparison.Ordinal)) { string b = l.Substring(5).Trim(); return b == KanimClones.Blank ? System.IO.Path.GetFileNameWithoutExtension(clone) : b; }
                    }
                    return null;
                }

                private static string ElLabel(string id)
                {
                    Element e = string.IsNullOrEmpty(id) ? null : ElementLoader.FindElementByName(id);
                    if (e == null) return string.IsNullOrEmpty(id) ? "none" : id + " (not an element)";
                    return global::STRINGS.UI.StripLinkFormatting(e.name ?? id) + (e.IsGas ? "  (gas)" : e.IsLiquid ? "  (liquid)" : "  (solid)");
                }

                private static RectTransform Row(Transform parent, float h)
                {
                    var go = new GameObject("row", typeof(RectTransform));
                    go.layer = 5;
                    go.transform.SetParent(parent, false);
                    var hl = go.AddComponent<HorizontalLayoutGroup>();
                    hl.spacing = 4; hl.childAlignment = TextAnchor.MiddleLeft;
                    hl.childControlWidth = hl.childControlHeight = true; hl.childForceExpandWidth = false; hl.childForceExpandHeight = true;
                    go.AddComponent<LayoutElement>().preferredHeight = h;
                    return (RectTransform)go.transform;
                }

                private static TextMeshProUGUI Cell(Transform row, string text, float w, float size, Color c)
                {
                    TextMeshProUGUI t = Text(row, text, size, TextAlignmentOptions.MidlineLeft);
                    t.color = c;
                    t.enableWordWrapping = false;
                    t.overflowMode = TextOverflowModes.Ellipsis;
                    LayoutElement le = t.gameObject.AddComponent<LayoutElement>();
                    if (w > 0f) le.preferredWidth = le.minWidth = w; else le.flexibleWidth = 1f;
                    return t;
                }

                /// <summary>Re-applies the numbers after a studio undo / redo rewrote the clone file (Logic.Tick's poll).</summary>
                public static void Poll()
                {
                    string clone = ClonePath(st.Id);
                    string text = clone != null && System.IO.File.Exists(clone) ? System.IO.File.ReadAllText(clone) : null;
                    if (ForId != st.Id) { ForId = st.Id; Written = text; PickFor = null; return; }
                    if (text == null || text == Written) return;
                    Written = text;
                    Copy(clone, text);
                    st.Note = "components: reloaded (undo, redo or an edit outside the studio): " + CloneTune.Live(st.Id, BaseOf(clone), CloneTune.Read(clone));
                    if (st.Sel == null) Inspect(true);
                    st.Foot.text = Status();
                }

                /// <summary>The registered copy of the clone file, when it is another file than the project's.</summary>
                private static void Copy(string clone, string text)
                {
                    string live = KanimClones.FileOf(st.Id);
                    if (live == null || string.Equals(System.IO.Path.GetFullPath(live), System.IO.Path.GetFullPath(clone), StringComparison.OrdinalIgnoreCase)) return;
                    System.IO.File.WriteAllText(live, CloneTune.With(System.IO.File.Exists(live) ? System.IO.File.ReadAllText(live) : "", CloneTune.Read(clone)));
                }

                public static void Show()
                {
                    if (st.Stock) { ShowStock(); return; }
                    string clone = ClonePath(st.Id), baseId = BaseOf(clone);
                    if (ForId != st.Id) { ForId = st.Id; Written = clone != null && System.IO.File.Exists(clone) ? System.IO.File.ReadAllText(clone) : null; PickFor = null; }
                    BuildingDef bd = baseId != null ? Assets.GetBuildingDef(baseId) : null;
                    if (Help)
                    {
                        Theme.Heading(Line("How the chart works", 13, Skin.Ink, 20f), 14f);
                        Line("A building's rules, as a chart. Click a block on the left to add it.\n\n"
                             + "Wire a dot on a block's right edge (what it gives) to a dot on another block's left edge (what it needs): "
                             + "green dots carry on / off, orange dots carry numbers. An on / off output may feed a number input (on = 1).\n\n"
                             + "Drag a block to move it, drag empty space (or the right mouse button) to scroll. Drag a wire's left end away to move or remove it. "
                             + "Delete removes the picked block.\n\n"
                             + "Every change is saved at once (Ctrl+Z undoes it) and placed buildings run the new chart within a second.", 11.5f, Skin.Ink);
                        Button(st.Inspector, "Back to components", () => { Help = false; Inspect(true); }, 150f);
                        return;
                    }
                    List<CloneTune.Field> fields = baseId != null ? CloneTune.Fields(baseId) : new List<CloneTune.Field>();
                    Dictionary<string, string> sets = CloneTune.Read(clone);
                    CloneTune.Field pick = PickFor != null ? fields.FirstOrDefault(f => f.Key == PickFor) : null;
                    if (pick != null)
                    {
                        Theme.Heading(Line(pick.Group + ": " + pick.Label.Trim(), 13, Skin.Ink, 20f), 14f);
                        Line("base building: " + ElLabel(pick.Base), 11f, Skin.Faint, 16f);
                        string key = pick.Key, cur = sets.TryGetValue(key, out string cv) ? cv : pick.Base;
                        ElementPick(cur, false, 300f, v => { PickFor = null; Set(key, v); });
                        Button(st.Inspector, "Back", () => { PickFor = null; Inspect(true); }, 80f);
                        return;
                    }
                    Theme.Heading(Line("Components", 13, Skin.Ink, 20f), 14f);
                    Line(bd == null && baseId != null && baseId == st.Id ? "a blank building: the game makes it at launch, so its numbers show here after you export it and restart the game"
                         : bd == null ? "the base building " + (baseId ?? "(none in the clone file)") + " is not in the game"
                         : "the numbers of " + global::STRINGS.UI.StripLinkFormatting(bd.Name) + " (" + baseId + ") this building starts from; change one to make it this building's own. "
                           + "Pick a block on the chart to edit it, click empty chart space to come back here.", 10.5f, Skin.Faint);
                    // what the base building's own code still does in this building (a blank building has no base).
                    List<(string name, string what)> builtIn = baseId != null && baseId != st.Id ? BuiltIn(bd) : new List<(string, string)>();
                    if (fields.Count == 0) Line("it has no components with numbers to set", 11f, Skin.Ink, 16f);
                    if (fields.Count > 0 || builtIn.Count > 0)
                    {
                        RectTransform list = List(out ScrollRect scroll);
                        string group = null;
                        foreach (CloneTune.Field f in fields)
                        {
                            if (f.Group != group)
                            {
                                group = f.Group;
                                TextMeshProUGUI gh = Cell(Row(list, 18f), group, 0f, 12f, Skin.Ink);
                                gh.fontStyle = FontStyles.Bold;
                            }
                            string key = f.Key;
                            bool own = sets.TryGetValue(key, out string v);
                            string cur = own ? v : f.Base;
                            RectTransform row = Row(list, 22f);
                            TextMeshProUGUI lab = Cell(row, f.Label, 84f, 11f, Skin.Ink);
                            if (f.Kind == "el")
                            {
                                Button b = Sai.Btn(row, ElLabel(cur), () => { PickFor = key; Inspect(true); }, 0f, own);
                                b.GetComponent<LayoutElement>().flexibleWidth = 1f;
                                b.GetComponentInChildren<TextMeshProUGUI>().alignment = TextAlignmentOptions.MidlineLeft;
                                Tips.Set(b, f.Group + " " + f.Label.Trim() + ": click to pick the element (base: " + ElLabel(f.Base) + ")"
                                            + (f.PlacedLater ? ". Placed copies keep the old one until they are rebuilt or the colony is reloaded." : ""));
                            }
                            else
                            {
                                TMP_InputField input = Input(row, cur);
                                LayoutElement le = input.GetComponent<LayoutElement>();
                                le.flexibleWidth = 1f; le.preferredHeight = 22f;
                                if (own) input.textComponent.fontStyle = FontStyles.Bold;
                                input.onEndEdit.AddListener(s => Set(key, s));
                            }
                            if (own)
                            {
                                Button r = Sai.Btn(row, "x", () => Set(key, null), 22f);
                                Tips.Set(r, "back to the base building's " + (f.Kind == "el" ? ElLabel(f.Base) : f.Base));
                            }
                            Tips.Set(lab, f.Group + " " + f.Label.Trim() + ": base " + (f.Kind == "el" ? ElLabel(f.Base) : f.Base) + (own ? ", this building " + cur : "")
                                          + (f.PlacedLater ? " (placed copies take it when rebuilt or reloaded)" : ""));
                        }
                        BuiltInRows(list, builtIn, "the base building's own code still runs these; the chart adds to them");
                        scroll.verticalNormalizedPosition = 1f;
                    }
                    Button(st.Inspector, "How the chart works", () => { Help = true; Inspect(true); }, 150f);
                    Debug.Buttons(null);
                }

                /// <summary>A scrolling list in the right pane that takes the room left (the COMPONENTS forms and the read-only view).</summary>
                private static RectTransform List(out ScrollRect scroll)
                {
                    RectTransform frame = Box(st.Inspector, "parts", Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                    LayoutElement fle = frame.gameObject.AddComponent<LayoutElement>();
                    fle.preferredHeight = 120f; fle.flexibleHeight = 1f;
                    RectTransform view = Box(frame, "in", Skin.Pane, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                    view.gameObject.AddComponent<RectMask2D>();
                    var go = new GameObject("list", typeof(RectTransform));
                    go.layer = 5;
                    var list = (RectTransform)go.transform;
                    list.SetParent(view, false);
                    list.anchorMin = new Vector2(0, 1); list.anchorMax = Vector2.one; list.pivot = new Vector2(0.5f, 1f);
                    list.offsetMin = Vector2.zero; list.offsetMax = new Vector2(-14f, 0f);
                    var vl = go.AddComponent<VerticalLayoutGroup>();
                    vl.spacing = 2; vl.padding = new RectOffset(4, 4, 4, 4);
                    vl.childForceExpandHeight = false; vl.childControlHeight = true; vl.childControlWidth = true; vl.childForceExpandWidth = true;
                    go.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
                    scroll = view.gameObject.AddComponent<ScrollRect>();
                    scroll.content = list; scroll.viewport = view;
                    scroll.horizontal = false; scroll.movementType = ScrollRect.MovementType.Clamped;
                    scroll.scrollSensitivity = 30f;
                    VScroll(frame, scroll, Skin.Pane, Skin.Edge);
                    return list;
                }

                /// <summary>a game building read-only, its numbers then its built-in behaviour.</summary>
                private static void ShowStock()
                {
                    BuildingDef bd = Assets.GetBuildingDef(st.Id);
                    string name = bd != null ? global::STRINGS.UI.StripLinkFormatting(bd.Name) : st.Id;
                    Theme.Heading(Line("Components (read-only)", 13, Skin.Ink, 20f), 14f);
                    Line("the numbers of " + name + " (" + st.Id + ") as the game builds it. A game building's rules are its own code, so they do not open "
                         + "as a chart. Make a building from it (File > Copy from game... > As new building) to change these numbers and add a chart.", 10.5f, Skin.Faint);
                    List<CloneTune.Field> fields = CloneTune.Fields(st.Id);
                    List<(string name, string what)> builtIn = BuiltIn(bd);
                    if (fields.Count == 0) Line("it has no components with numbers", 11f, Skin.Ink, 16f);
                    if (fields.Count == 0 && builtIn.Count == 0) return;
                    RectTransform list = List(out ScrollRect scroll);
                    string group = null;
                    foreach (CloneTune.Field f in fields)
                    {
                        if (f.Group != group)
                        {
                            group = f.Group;
                            Cell(Row(list, 18f), group, 0f, 12f, Skin.Ink).fontStyle = FontStyles.Bold;
                        }
                        RectTransform row = Row(list, 18f);
                        Cell(row, f.Label, 84f, 11f, Skin.Ink);
                        Cell(row, f.Kind == "el" ? ElLabel(f.Base) : f.Base, 0f, 11f, Skin.Ink);
                    }
                    BuiltInRows(list, builtIn, "the game's own code for " + name + ": what decides when it runs and what it does");
                    scroll.verticalNormalizedPosition = 1f;
                }

                private static void BuiltInRows(Transform list, List<(string name, string what)> builtIn, string note)
                {
                    if (builtIn.Count == 0) return;
                    Cell(Row(list, 18f), "Behaviour: built-in", 0f, 12f, Skin.Ink).fontStyle = FontStyles.Bold;
                    TextMeshProUGUI n = Cell(Row(list, 30f), note, 0f, 10.5f, Skin.Faint);
                    n.enableWordWrapping = true;
                    foreach ((string name, string what) in builtIn)
                    {
                        RectTransform row = Row(list, 18f);
                        TextMeshProUGUI a = Cell(row, name, 120f, 11f, Skin.Ink);
                        TextMeshProUGUI b = Cell(row, what, 0f, 10.5f, Skin.Faint);
                        Tips.Set(a, name + ": " + what);
                    }
                }

                // Parts every building has (identity, art, footprint, build/deconstruct); listing them says nothing about behaviour.
                private static readonly HashSet<string> Plumbing = new HashSet<string>(StringComparer.Ordinal)
                {
                    "KPrefabID", "KSelectable", "KBatchedAnimController", "StateMachineController", "Building", "BuildingComplete",
                    "BuildingHP", "BuildingCellVisualizer", "OccupyArea", "Deconstructable", "PrimaryElement", "SaveLoadRoot",
                    "LoopingSounds", "Prioritizable", "Reconstructable", "CopyBuildingSettings", "Demolishable", "BuildingFacade",
                    "DecorProvider", "KBoxCollider2D", "Modifiers", "Rotatable", "UserNameable", "InfoDescription", "Notifier",
                    "Health", "KAnimControllerBase", "AnimTileable", "Clearable", "Bunkerable", "Unsealable", "BuildingConfigManager",
                };

                // Plain words for the components a player meets most (the rest show their game name only).
                private static readonly Dictionary<string, string> Says = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    { "Operational", "on / off: runs only while every condition (power, pipes, enabled, not broken) holds" },
                    { "Storage", "holds what it takes in and what it makes" },
                    { "ElementConverter", "turns what it holds into other elements at a set rate" },
                    { "ElementConsumer", "takes gas or liquid from the cells around it" },
                    { "ElementEmitter", "puts gas or liquid into the world" },
                    { "EnergyConsumer", "uses power from a wire" },
                    { "Generator", "makes power onto a wire" },
                    { "Battery", "stores power" },
                    { "ConduitConsumer", "takes from its input pipe" },
                    { "ConduitDispenser", "puts into its output pipe" },
                    { "SolidConduitConsumer", "takes from its conveyor input" },
                    { "SolidConduitDispenser", "puts onto its conveyor output" },
                    { "LogicPorts", "its automation ports" },
                    { "LogicOperationalController", "an automation signal turns it on and off" },
                    { "Light2D", "gives light" },
                    { "ManualDeliveryKG", "duplicants bring it materials" },
                    { "ComplexFabricator", "duplicants make recipes at it" },
                    { "Workable", "a duplicant works at it" },
                    { "RequireInputs", "says what it is missing (power, pipe input)" },
                    { "Overheatable", "breaks when it gets too hot" },
                    { "Breakable", "can break and be repaired" },
                    { "EnergyGenerator", "burns or converts inputs into power" },
                    { "BuildingEnabledButton", "the player can disable it" },
                    { "Automatable", "can be set to automation-only" },
                };

                /// <summary>The game components and state machines on <paramref name="bd"/>'s finished building (Assembly-CSharp
                /// types only, so a mod's parts, this studio's included, are not listed as the game's).</summary>
                private static List<(string name, string what)> BuiltIn(BuildingDef bd)
                {
                    var list = new List<(string, string)>();
                    GameObject go = bd != null ? bd.BuildingComplete : null;
                    if (go == null) return list;
                    System.Reflection.Assembly game = typeof(Building).Assembly;
                    var seen = new Dictionary<string, int>(StringComparer.Ordinal);
                    var order = new List<string>();
                    foreach (KMonoBehaviour c in go.GetComponents<KMonoBehaviour>())
                    {
                        if (c == null) continue;
                        Type t = c.GetType();
                        if (t.Assembly != game || Plumbing.Contains(t.Name)) continue;
                        string key = t.Name + (c is StateMachineComponent ? "\n" : "");
                        if (seen.ContainsKey(key)) seen[key]++; else { seen[key] = 1; order.Add(key); }
                    }
                    foreach (string key in order)
                    {
                        bool states = key.EndsWith("\n", StringComparison.Ordinal);
                        string n = states ? key.Substring(0, key.Length - 1) : key;
                        string what = Says.TryGetValue(n, out string w) ? w : states ? "the building's own code, with its states" : "the building's own code";
                        list.Add((n + (seen[key] > 1 ? " x" + seen[key] : ""), what));
                    }
                    StateMachineController smc = go.GetComponent<StateMachineController>();
                    if (smc != null && smc.cmpdef != null)
                        foreach (StateMachine.BaseDef d in smc.cmpdef.defs)
                        {
                            if (d == null || d.GetType().Assembly != game) continue;
                            Type t = d.GetType();
                            string n = t.DeclaringType != null ? t.DeclaringType.Name : t.Name;
                            list.Add((n, "states: the building's own state machine (what it is doing and when it switches)"));
                        }
                    return list;
                }

                /// <summary>Keeps <paramref name="v"/> for <paramref name="key"/> (null or the base value removes it), writes the
                /// clone file and puts the numbers on the building and its placed copies.</summary>
                private static void Set(string key, string v)
                {
                    if (st == null) return;
                    string clone = ClonePath(st.Id), baseId = BaseOf(clone);
                    CloneTune.Field f = baseId != null ? CloneTune.Fields(baseId).FirstOrDefault(x => x.Key == key) : null;
                    if (f == null) return;
                    v = v?.Trim();
                    if (v != null && f.Kind == "color") v = v.TrimStart('#').ToUpperInvariant();
                    string why = v != null ? CloneTune.Check(f, v) : null;
                    if (why != null) { st.Note = f.Group + " " + f.Label.Trim() + ": " + why; Inspect(true); st.Foot.text = Status(); return; }
                    Dictionary<string, string> sets = CloneTune.Read(clone);
                    bool same = v == null || v == f.Base || (f.Kind == "num" && CloneTune.Num(v, out float a) && CloneTune.Num(f.Base, out float b0) && Mathf.Approximately(a, b0));
                    string was = sets.TryGetValue(key, out string old) ? old : null;
                    if (same) sets.Remove(key); else sets[key] = v;
                    if ((same ? null : v) == was) { Inspect(true); return; }
                    try
                    {
                        string text = CloneTune.With(System.IO.File.ReadAllText(clone), sets);
                        KanimBackup.Before(clone);
                        System.IO.File.WriteAllText(clone, text);
                        Written = text;
                        Copy(clone, text);
                        st.Note = f.Group + " " + f.Label.Trim() + " = " + (same ? f.Base + " (the base value)" : v) + ": " + CloneTune.Live(st.Id, baseId, sets);
                    }
                    catch (Exception e)
                    {
                        st.Note = f.Group + " " + f.Label.Trim() + ", NOT SAVED: " + e.Message;
                        LiveLog.Write("studio logic: components " + clone + ": " + e);
                    }
                    Inspect(true);
                    st.Foot.text = Status();
                }
            }

        }


        private sealed class NavInput : MonoBehaviour, IPointerDownHandler, IDragHandler
        {
            public KanimStudioScreen Screen;

            public void OnPointerDown(PointerEventData e)
            {
                if (e.button == PointerEventData.InputButton.Left) Nav.CentreOn(Screen, e.position, e.pressEventCamera);
            }

            public void OnDrag(PointerEventData e)
            {
                if (e.button == PointerEventData.InputButton.Left) Nav.CentreOn(Screen, e.position, e.pressEventCamera);
            }
        }

        private sealed class CanvasInput : MonoBehaviour, IScrollHandler, IBeginDragHandler, IDragHandler
        {
            public KanimStudioScreen Screen;
            private bool panning;

            public void OnScroll(PointerEventData e) => Screen.Zoom(e.scrollDelta.y);

            public void OnBeginDrag(PointerEventData e) =>
                panning = e.button == PointerEventData.InputButton.Middle
                    || (e.button == PointerEventData.InputButton.Left && UnityEngine.Input.GetKey(KeyCode.Space));

            public void OnDrag(PointerEventData e)
            {
                if (panning) Screen.Pan(e.delta);
            }
        }

        /// <summary>
        /// the LAYERS panel on the right. Symbols with eye (shown on the canvas,
        /// KAnimControllerBase.SetSymbolVisiblity, view only, nothing written) and lock (marks the symbol closed to the
        /// paint tools); then the elements of the held frame of the preview bank in draw order (file order,
        /// KanimEdit.MoveElement's note), each with up / down, written through KanimStudio.MoveElement. Clicking an
        /// element selects it for the PROPERTIES panel. A nested type so the EnC watcher can add it to the
        /// running game (an added field on an existing type is refused).
        /// </summary>
        internal static class Layers
        {
            public static readonly HashSet<string> Hidden = new HashSet<string>();
            public static readonly HashSet<string> Locked = new HashSet<string>();
            public static int Frame;          // the held frame; the timeline moves it
            public static int Selected = -1;  // selected element of the held frame, -1 none
            private static RectTransform content;
            private static string shown, project;
            private static KBatchedAnimController applied;

            public static bool IsLocked(string symbol) => Locked.Contains(symbol);

            /// <summary>Rebuilds the list when the kanim, bank, frame or files changed; reapplies the eyes when the
            /// preview controller was respawned. Called from Refresh, which runs on every view change, so it is cheap
            /// when nothing changed.</summary>
            public static void Sync(KanimStudioScreen screen)
            {
                if (KanimStudio.Name != project)
                {
                    project = KanimStudio.Name;
                    Hidden.Clear(); Locked.Clear();
                    Frame = 0; Selected = -1;
                }
                if (content == null)
                {
                    Transform panel = screen.transform.Find("colA/LAYER/body");
                    if (panel == null) return;
                    content = MakeList(panel);
                    shown = null;
                }
                KBatchedAnimController c = KanimStudio.Preview;
                if (c != applied && c != null)
                {
                    foreach (string sym in Hidden) c.SetSymbolVisiblity(new KAnimHashedString(sym), false);
                    applied = c;
                }
                Sets.Sync();
                string bank = KanimStudio.PreviewBank;
                string key = "s3|" + Sets.Key() + "|m" + KanimPaint.Mask.All.Count + (KanimPaint.Mask.Editing ? "e" : "") + "|w" + KanimPaint.Linework.All.Count + "|" + project + "|" + bank + "|" + Frame + "|" + Selected + "|ms" + MultiSel.Key() + "|ol" + LayerOutline.Hide + LayerOutline.Colour + "|" + string.Join(",", Hidden) + "|" + string.Join(",", Locked)
                    + "|" + (c != null ? c.GetInstanceID() : 0) + "|" + (c != null && KanimScrub.Holds(c)) + "|" + Stamp() + "|" + LayerFx.Key() + "|" + PaintEffects.Key();
                if (key == shown) return;
                shown = key;
                Rebuild(screen, bank);
            }

            private static string Stamp()
            {
                string folder = KanimStudio.Folder;
                if (folder == null || !System.IO.Directory.Exists(folder)) return "";
                var sb = new System.Text.StringBuilder();
                foreach (string f in System.IO.Directory.GetFiles(folder, "*.bytes"))
                    sb.Append(System.IO.File.GetLastWriteTimeUtc(f).Ticks).Append(',');
                return sb.ToString();
            }

            /// <summary>The SAI layer panel: a fixed head (Opacity slider, symbol flag checks, layer buttons) over a
            /// scrolling list of layer rows. Returns the list.</summary>
            private static RectTransform MakeList(Transform panel)
            {
                RectTransform head = Box(panel, "layer-head", Skin.Face, new Vector2(0, 1), Vector2.one, new Vector2(3, -157), new Vector2(-3, -3));
                Sai.VList(head, 0, 3f);
                RectTransform frame = Box(panel, "layers-view", Skin.Shadow, Vector2.zero, Vector2.one, new Vector2(3, 3), new Vector2(-3, -160));
                RectTransform view = Box(frame, "in", Skin.Pane, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                view.gameObject.AddComponent<RectMask2D>();
                var go = new GameObject("layers-list", typeof(RectTransform));
                go.layer = 5;
                var list = (RectTransform)go.transform;
                list.SetParent(view, false);
                list.anchorMin = new Vector2(0, 1); list.anchorMax = Vector2.one; list.pivot = new Vector2(0.5f, 1f);
                list.offsetMin = list.offsetMax = Vector2.zero;
                Sai.VList(list, 0, 0f);
                go.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
                var scroll = view.gameObject.AddComponent<ScrollRect>();
                scroll.content = list; scroll.viewport = view;
                scroll.horizontal = false; scroll.movementType = ScrollRect.MovementType.Clamped;
                scroll.scrollSensitivity = 22f;
                VScroll(frame, scroll, Skin.Pane, Skin.Edge);
                return list;
            }

            /// <summary>Live diagnostic: head children, its preferred
            /// height now, and the list frame's top offset set at the last Rebuild.</summary>
            public static string HeadGap()
            {
                if (content == null) return "no list";
                var head = (RectTransform)content.parent.parent.parent.Find("layer-head");
                var listFrame = (RectTransform)content.parent.parent;
                LayoutRebuilder.ForceRebuildLayoutImmediate(head);
                return $"head children {head.childCount} preferred {LayoutUtility.GetPreferredHeight(head):0.#} offsetMin.y {head.offsetMin.y:0.#} list offsetMax.y {listFrame.offsetMax.y:0.#}";
            }

            private static void Rebuild(KanimStudioScreen screen, string bank)
            {
                for (int i = content.childCount - 1; i >= 0; i--) Destroy(content.GetChild(i).gameObject);
                var head = (RectTransform)content.parent.parent.parent.Find("layer-head");
                // Detached first: Destroy waits for the frame's end, and the height measured below would still count the
                // old children (two rebuilds in one frame on a project load left a blank band above the list).
                for (int i = head.childCount - 1; i >= 0; i--) { Transform old = head.GetChild(i); old.SetParent(null, false); Destroy(old.gameObject); }
                KBatchedAnimController c = KanimStudio.Preview;
                List<(string symbol, int symbolFrame)> els = new List<(string symbol, int symbolFrame)>();
                int frames = 0;
                if (KanimStudio.Name != null && bank != null && KanimStudio.FrameElements(bank, Frame, out els, out frames))
                {
                    if (Frame >= frames && frames > 0) { Frame = frames - 1; shown = null; screen.Refresh(); return; }
                    if (Selected >= els.Count) Selected = -1;
                }

                // Head: Opacity = the selected element's alpha on this frame; Bloom / On light = its symbol's flags
                // (KAnim.SymbolFlags 1 and 2, KanimEdit.SetSymbolFlags), the kanim stand-ins for SAI's layer checks.
                int sel = Selected;
                bool held = c != null && KanimScrub.Holds(c) && KanimScrub.Frame == Frame;
                float alpha = 1f;
                if (sel >= 0) KanimStudio.ElementPose(bank, Frame, sel, out _, out _, out alpha);
                float shownAlpha = alpha * 100f;
                string selSym = sel >= 0 && sel < els.Count ? els[sel].symbol : null;
                string fxSym = selSym ?? (els.Count > 0 ? els[0].symbol : null);
                PaintEffects.Build(head, screen, fxSym);
                LayerFx.BuildMode(head, screen, fxSym);
                Sai.Slider(head, "Opacity", 0f, 100f, 1f, () => sel >= 0 ? shownAlpha : 0f, null,
                    sel >= 0 && held ? (System.Action<float>)(v =>
                    {
                        List<int> ats = MultiSel.Ats();
                        string r = KanimStudio.EachElement(bank, Frame, ats.Count > 1 ? ats : new List<int> { sel }, $"alpha {v:0}%", el => el.A = v / 100f) ?? "ok";
                        LiveLog.Write($"studio layers: opacity {sel} {v:0}%: {r}");
                        screen.Refresh();
                    }) : null, v => sel >= 0 ? $"{v:0}%" : "-");
                LayerFx.BuildChecks(head, screen, selSym);
                int flags = 0;
                bool hasFlags = sel >= 0 && held && KanimEdit.TryGetSymbolFlags(c, sel, out flags);
                RectTransform checks = Sai.HRow(head, 18f, 4f);
                foreach (var (label, bit) in new[] { ("Bloom", 1), ("On light", 2) })
                {
                    int b = bit;
                    Sai.Check(checks, label, (flags & b) != 0, hasFlags ? () =>
                    {
                        // with several layers selected the bit goes to every selected layer's symbol.
                        List<int> all = MultiSel.Ats();
                        string r = all.Count > 1 ? KanimEdit.SetSymbolFlagBit(c, all, b, (flags & b) == 0) : KanimEdit.SetSymbolFlags(c, sel, flags ^ b);
                        LiveLog.Write($"studio layers: flags {sel} {flags} -> {flags ^ b}: {r}");
                        screen.Refresh();
                    } : (System.Action)null);
                }
                LayerOutline.Build(head, screen);
                RectTransform buttons = Sai.HRow(head, 20f, 2f);
                bool open = KanimStudio.Name != null && bank != null;
                // SAI's layer buttons are icons: new layer and the moves at the left, delete (the bin) at the right.
                Icons.IconBtn(buttons, "newlayer", open ? () => AddLayer(screen) : (System.Action)null, 20f, false);
                Icons.IconBtn(buttons, "newline", open ? () => LayerOps.NewLinework(screen) : (System.Action)null, 20f, false);
                Icons.IconBtn(buttons, "newset", open ? () => LayerOps.NewSet(screen) : (System.Action)null, 20f, false);
                Icons.IconBtn(buttons, "up", sel > 0 && !MultiSel.Active ? () => Sai.LayerMove(screen, -1) : (System.Action)null, 20f, false);
                Icons.IconBtn(buttons, "down", sel >= 0 && sel < els.Count - 1 && !MultiSel.Active ? () => Sai.LayerMove(screen, 1) : (System.Action)null, 20f, false);
                Sai.Node(buttons, "gap").gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
                Icons.IconBtn(buttons, "trash", sel >= 0 || Sets.Selected != null ? () => Sai.LayerDelete(screen) : (System.Action)null, 20f, false);
                LayoutRebuilder.ForceRebuildLayoutImmediate(head);
                // The head grows with Paint Effects open; the layer list starts under it.
                float hh = LayoutUtility.GetPreferredHeight(head);
                head.offsetMin = new Vector2(head.offsetMin.x, -3f - hh);
                var listFrame = (RectTransform)content.parent.parent;
                listFrame.offsetMax = new Vector2(listFrame.offsetMax.x, -6f - hh);

                // Rows: one per element of the held frame, in file (draw) order.
                if (KanimStudio.Name == null) { Heading("no kanim open: File > New project..."); return; }
                if (bank == null) return;
                // Layer Sets (batch 9): a folder row where its first layer would be (sets with no layer on this frame on
                // top), its layers under it, indented, while it is open.
                if (els.Count > 1) AllRow(screen, els.Count);
                var done = new HashSet<int>();
                foreach (Sets.Set set in Sets.All)
                    if (!els.Exists(e => set.Members.Contains(e.symbol))) SetRow(screen, set, 0);
                for (int i = 0; i < els.Count; i++)
                {
                    if (done.Contains(i)) continue;
                    Sets.Set set = Sets.Of(els[i].symbol);
                    if (set == null) { LayerRow(screen, bank, i, els[i], c); continue; }
                    int n = 0;
                    for (int j = i; j < els.Count; j++) if (set.Members.Contains(els[j].symbol)) n++;
                    SetRow(screen, set, n);
                    for (int j = i; j < els.Count; j++)
                    {
                        if (!set.Members.Contains(els[j].symbol)) continue;
                        done.Add(j);
                        if (!set.Open) continue;
                        LayerRow(screen, bank, j, els[j], c);
                        var face = content.GetChild(content.childCount - 1).Find("face") as RectTransform;
                        if (face != null) face.offsetMin = new Vector2(face.offsetMin.x + 14f, face.offsetMin.y);
                    }
                }
                if (els.Count == 0) Heading("this frame has no layer: New adds one");
                // Symbols with no element on this frame can be put on it (SAI has no symbols; a kanim layer is a symbol
                // placed on a frame).
                KanimStudio.Describe(out _, out List<(string symbol, int frames)> symbols);
                bool first = true;
                foreach (var s in symbols)
                {
                    if (els.Exists(e => e.symbol == s.symbol)) continue;
                    if (first) { Heading("not on this frame"); first = false; }
                    string sym = s.symbol;
                    RectTransform row = Sai.HRow(content, 22f, 4f);
                    row.GetComponent<HorizontalLayoutGroup>().padding = new RectOffset(6, 4, 2, 2);
                    Sai.Txt(row, sym + "  (" + s.frames + (s.frames == 1 ? " frame)" : " frames)"), 0f).color = Skin.Faint;
                    Sai.Btn(row, "Add", () =>
                    {
                        string r = KanimStudio.AddElement(bank, Frame, sym, 0);
                        LiveLog.Write("studio layers: add " + sym + " to frame " + Frame + ": " + (r ?? "ok"));
                        if (KanimStudio.FrameElements(bank, Frame, out List<(string symbol, int symbolFrame)> now, out _))
                            Selected = now.FindLastIndex(e => e.symbol == sym);
                        screen.Refresh();
                    }, 44f);
                }
            }

            /// <summary>One SAI layer row: eye and lock boxes, the symbol frame's thumbnail on the checker, the name over
            /// "frame N  opacity%"; the selected row is blue. A click selects it.</summary>
            /// <summary>The "All layers" row over the list: a click selects every layer of the frame.</summary>
            private static void AllRow(KanimStudioScreen screen, int n)
            {
                bool all = MultiSel.Active && MultiSel.Ats().Count == n;
                RectTransform r = Box(content, "all-layers", Skin.Edge, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                var le = r.gameObject.AddComponent<LayoutElement>();
                le.minHeight = le.preferredHeight = 22f;
                le.flexibleHeight = 0f;
                RectTransform face = Box(r, "face", all ? Skin.Sel : Skin.Face, Vector2.zero, Vector2.one, new Vector2(0, 1), Vector2.zero);
                var pick = face.gameObject.AddComponent<Button>();
                pick.transition = Selectable.Transition.None;
                pick.onClick.AddListener(() => { MultiSel.All(n); Sets.Selected = null; KanimStudio.Last = $"selected all {n} layers"; screen.Refresh(); });
                int count = MultiSel.Ats().Count;
                TextMeshProUGUI t = Text(face, $"All layers ({n})" + (count > 1 && !all ? $"   {count} selected" : ""), 12, TextAlignmentOptions.MidlineLeft);
                Fill(t.rectTransform, 8, 0, -4, 0);
                t.raycastTarget = false;
                Tips.Set(t, "Select every layer of this frame. Ctrl-click a layer adds or removes it, Shift-click selects a range.");
            }

            private static void LayerRow(KanimStudioScreen screen, string bank, int at, (string symbol, int symbolFrame) e, KBatchedAnimController c)
            {
                bool sel = MultiSel.Has(at), hidden = Hidden.Contains(e.symbol), locked = Locked.Contains(e.symbol);
                KanimStudio.ElementPose(bank, Frame, at, out _, out _, out float alpha);
                RectTransform r = Box(content, "layer", Skin.Edge, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                var le = r.gameObject.AddComponent<LayoutElement>();
                le.minHeight = le.preferredHeight = 40f;
                le.flexibleHeight = 0f;
                RectTransform face = Box(r, "face", sel ? Skin.Sel : Skin.Pane, Vector2.zero, Vector2.one, new Vector2(0, 1), Vector2.zero);
                var pick = face.gameObject.AddComponent<Button>();
                pick.transition = Selectable.Transition.None;
                pick.onClick.AddListener(() =>
                {
                    bool ctrl = UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl);
                    bool shift = UnityEngine.Input.GetKey(KeyCode.LeftShift) || UnityEngine.Input.GetKey(KeyCode.RightShift);
                    MultiSel.Click(at, ctrl, shift);
                    Sets.Selected = null;
                    screen.Refresh();
                });
                string sym = e.symbol;
                Toggle(face, new Vector2(3, 1), !hidden, false, () => Sai.Eye(screen, sym));
                Toggle(face, new Vector2(3, -19), locked, true, () => Sai.Lock(screen, sym));
                RectTransform thumb = Box(face, "thumb", Skin.Edge, new Vector2(0, 0.5f), new Vector2(0, 0.5f), new Vector2(24, -17), new Vector2(58, 17));
                thumb.GetComponent<Image>().raycastTarget = false;
                RectTransform bg = Sai.Node(thumb, "checker");
                Fill(bg, 1, 1, -1, -1);
                var check = bg.gameObject.AddComponent<RawImage>();
                check.texture = Sai.CheckerTexture();
                check.uvRect = new UnityEngine.Rect(0, 0, 4, 4);
                check.raycastTarget = false;
                RectTransform pic = Sai.Node(thumb, "symbol");
                pic.anchorMin = pic.anchorMax = new Vector2(0.5f, 0.5f);
                var img = pic.gameObject.AddComponent<RawImage>();
                img.raycastTarget = false;
                if (!Sai.Thumb(c, e.symbol, e.symbolFrame, img, 30f)) img.enabled = false;
                KanimPaint.Mask.Data mask = KanimPaint.Current == null ? null : KanimPaint.Mask.Find(KanimPaint.Current.Name, e.symbol + "_" + e.symbolFrame);
                if (mask != null) MaskChip(screen, face, at, sel && KanimPaint.Mask.Editing);
                TextMeshProUGUI name = Text(face, e.symbol, 12, TextAlignmentOptions.BottomLeft);
                Fill(name.rectTransform, 64, 20, mask != null ? -30 : -4, -3);
                name.overflowMode = TextOverflowModes.Ellipsis;
                if (hidden) name.color = Skin.Faint;
                bool lines = KanimPaint.Current != null && KanimPaint.Linework.Find(KanimPaint.Current.Name, e.symbol + "_" + e.symbolFrame) != null;
                TextMeshProUGUI sub = Text(face, (lines ? "linework" : $"frame {e.symbolFrame}") + $"   {alpha * 100f:0}%", 11, TextAlignmentOptions.TopLeft);
                Fill(sub.rectTransform, 64, 3, -4, -21);
                sub.color = Skin.Faint;
            }

            /// <summary>The layer row's mask chip (batch 9): an "M" box, blue while strokes paint the mask; a click selects the
            /// layer and switches between painting the mask and the layer.</summary>
            private static void MaskChip(KanimStudioScreen screen, RectTransform face, int at, bool on)
            {
                RectTransform chip = Box(face, "mask", on ? new Color(0.16f, 0.32f, 0.78f) : Skin.Edge, new Vector2(1, 0.5f), new Vector2(1, 0.5f), new Vector2(-26, -9), new Vector2(-6, 9));
                var b = chip.gameObject.AddComponent<Button>();
                b.transition = Selectable.Transition.None;
                b.onClick.AddListener(() =>
                {
                    KanimPaint.Mask.Editing = Selected != at || !KanimPaint.Mask.Editing;
                    Selected = at; Sets.Selected = null;
                    KanimStudio.Last = KanimPaint.Mask.Editing ? "editing the layer mask" : "editing the layer";
                    screen.Refresh();
                });
                TextMeshProUGUI m = Text(chip, "M", 11, TextAlignmentOptions.Center);
                if (on) m.color = Color.white;
                Fill(m.rectTransform, 0, 0, 0, 0);
                m.raycastTarget = false;
            }

            /// <summary>A Layer Set folder row (batch 9): eye and lock for all its layers, the open/closed triangle, a folder
            /// icon, the name over "N layer(s) on this frame"; a click selects the set.</summary>
            private static void SetRow(KanimStudioScreen screen, Sets.Set set, int here)
            {
                bool sel = Sets.Selected == set.Name;
                bool hidden = set.Members.Count > 0 && set.Members.TrueForAll(m => Hidden.Contains(m));
                bool locked = set.Members.Count > 0 && set.Members.TrueForAll(m => Locked.Contains(m));
                RectTransform r = Box(content, "set", Skin.Edge, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                var le = r.gameObject.AddComponent<LayoutElement>();
                le.minHeight = le.preferredHeight = 40f;
                le.flexibleHeight = 0f;
                RectTransform face = Box(r, "face", sel ? Skin.Sel : Skin.Face, Vector2.zero, Vector2.one, new Vector2(0, 1), Vector2.zero);
                var pick = face.gameObject.AddComponent<Button>();
                pick.transition = Selectable.Transition.None;
                string name = set.Name;
                pick.onClick.AddListener(() => { Sets.Selected = name; Selected = -1; screen.Refresh(); });
                Toggle(face, new Vector2(3, 1), !hidden, false, () => LayerOps.SetToggle(screen, name, false));
                Toggle(face, new Vector2(3, -19), locked, true, () => LayerOps.SetToggle(screen, name, true));
                foreach (var (icon, x, act) in new[] { (set.Open ? "setopen" : "setshut", 23f, (System.Action)(() => LayerOps.SetOpen(screen, name))), ("folder", 41f, (System.Action)null) })
                {
                    RectTransform ic = Box(face, icon, Skin.Face, new Vector2(0, 0.5f), new Vector2(0, 0.5f), new Vector2(x, -9), new Vector2(x + 18, 9));
                    ic.GetComponent<Image>().color = new Color(0, 0, 0, 0);
                    var ri = Sai.Node(ic, "i").gameObject.AddComponent<RawImage>();
                    Fill((RectTransform)ri.transform, 0, 0, 0, 0);
                    ri.texture = Icons.Get(icon);
                    ri.uvRect = new UnityEngine.Rect(0.05f, 0.05f, 0.9f, 0.9f);
                    ri.raycastTarget = false;
                    if (act == null) { ic.GetComponent<Image>().raycastTarget = false; continue; }
                    var b = ic.gameObject.AddComponent<Button>();
                    b.transition = Selectable.Transition.None;
                    b.onClick.AddListener(() => act());
                }
                TextMeshProUGUI t = Text(face, set.Name, 12, TextAlignmentOptions.BottomLeft);
                Fill(t.rectTransform, 64, 20, -4, -3);
                t.overflowMode = TextOverflowModes.Ellipsis;
                if (hidden) t.color = Skin.Faint;
                TextMeshProUGUI sub = Text(face, $"{here} layer(s) here", 11, TextAlignmentOptions.TopLeft);
                Fill(sub.rectTransform, 64, 3, -4, -21);
                sub.color = Skin.Faint;
            }

            /// <summary>A 14 px box on a layer row: the eye (a dot when shown) or the lock (an L when locked).</summary>
            private static void Toggle(RectTransform face, Vector2 at, bool on, bool isLock, System.Action click)
            {
                RectTransform box = Box(face, isLock ? "lock" : "eye", Skin.Shadow, new Vector2(0, 0.5f), new Vector2(0, 0.5f), at, at + new Vector2(18, 18));
                RectTransform inner = Box(box, "in", Skin.Field, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                var b = box.gameObject.AddComponent<Button>();
                b.targetGraphic = inner.GetComponent<Image>();
                b.navigation = new Navigation { mode = Navigation.Mode.None };
                b.onClick.AddListener(() => click());
                if (!on) return;
                // The 16 px middle of the 20 px icon, shown 1:1 (no point-filter scaling).
                RectTransform ic = Sai.Node(inner, "icon");
                Fill(ic, 0, 0, 0, 0);
                var ri = ic.gameObject.AddComponent<RawImage>();
                ri.texture = Icons.Get(isLock ? "lock" : "eye");
                ri.uvRect = new UnityEngine.Rect(0.1f, 0.1f, 0.8f, 0.8f);
                ri.raycastTarget = false;
            }

            private static readonly Color Dim = new Color(0.55f, 0.56f, 0.60f, 1f);

            /// <summary>SAI "new layer": a blank 64 x 64 symbol (KanimStudio.AddSymbol) drawn by a new element on the held
            /// frame of the preview bank (KanimStudio.AddElement), selected for painting.</summary>
            public static void AddLayer(KanimStudioScreen screen)
            {
                string bank = KanimStudio.PreviewBank;
                if (KanimStudio.Name == null || bank == null) return;
                KanimStudio.Describe(out _, out List<(string symbol, int frames)> symbols);
                int n = symbols.Count + 1;
                while (symbols.Exists(x => x.symbol == "layer_" + n)) n++;
                string sym = "layer_" + n;
                // The paper covers the building's footprint (Ports.Cell = 200 units = 100 px a cell), resting on the floor.
                (int fw, int fh) = Ports.Footprint();
                string r = KanimStudio.AddLayerSymbol(sym, fw * 100, fh * 100);   // null on success (KanimStudio.Ok)
                if (r == null) r = KanimStudio.AddElement(bank, Frame, sym, 0);
                LiveLog.Write("studio layers: + " + sym + ": " + (r ?? "ok") + " / " + KanimStudio.Last);
                if (KanimStudio.FrameElements(bank, Frame, out List<(string symbol, int symbolFrame)> els, out _))
                    Selected = els.FindLastIndex(e => e.symbol == sym);
                if (KanimStudio.Preview == null) KanimStudio.ShowPreview();
                screen.Refresh();
            }

            private static void ToggleEye(KanimStudioScreen screen, string sym)
            {
                bool hide = !Hidden.Contains(sym);
                if (hide) Hidden.Add(sym); else Hidden.Remove(sym);
                KBatchedAnimController c = KanimStudio.Preview;
                if (c != null) { c.SetSymbolVisiblity(new KAnimHashedString(sym), !hide); c.SetDirty(); }
                LiveLog.Write($"studio layers: {sym} {(hide ? "hidden" : "shown")}");
                screen.Refresh();
            }

            private static void Move(KanimStudioScreen screen, string bank, int from, int to)
            {
                if (to < 0) return;
                string r = KanimStudio.MoveElement(bank, Frame, from, to);
                LiveLog.Write("studio layers: move " + from + " -> " + to + ": " + r);
                if (Selected == from) Selected = to;
                screen.Refresh();
            }

            private static void Heading(string text)
            {
                RectTransform row = Sai.HRow(content, 18f, 0f);
                row.GetComponent<HorizontalLayoutGroup>().padding = new RectOffset(6, 4, 0, 0);
                Sai.Txt(row, text, 0f).color = Skin.Faint;
            }

            private static RectTransform Row(Color? colour = null)
            {
                RectTransform r = Box(content, "row", colour ?? Panel, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                var le = r.gameObject.AddComponent<LayoutElement>();
                le.minHeight = le.preferredHeight = 22f;
                var h = r.gameObject.AddComponent<HorizontalLayoutGroup>();
                h.spacing = 3; h.padding = new RectOffset(2, 2, 1, 1);
                h.childControlWidth = true; h.childControlHeight = true;
                h.childForceExpandWidth = false; h.childForceExpandHeight = true;
                return r;
            }

            private static void Small(RectTransform row, string label, System.Action click, Color colour)
            {
                RectTransform b = Box(row, "btn", colour, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                b.gameObject.AddComponent<Button>().onClick.AddListener(() => click());
                Fill(Text(b, label, 12, TextAlignmentOptions.Center).rectTransform, 0, 0, 0, 0);
                var le = b.gameObject.AddComponent<LayoutElement>();
                le.minWidth = le.preferredWidth = 20f;
            }

            private static void Label(RectTransform row, string text, Color colour, System.Action click)
            {
                RectTransform l = Box(row, "label", new Color(0, 0, 0, 0), Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                l.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1;
                if (click != null) l.gameObject.AddComponent<Button>().onClick.AddListener(() => click());
                TextMeshProUGUI t = Text(l, text, 12, TextAlignmentOptions.MidlineLeft);
                t.color = colour;
                t.overflowMode = TextOverflowModes.Ellipsis;
                Fill(t.rectTransform, 2, 0, -2, 0);
            }
        }

        /// <summary>
        /// the PROPERTIES panel under the layers. The element selected in LAYERS on the held frame:
        /// x, y, rotation and scale read from its 2x3 matrix (KanimStudio.ElementPose) with step buttons that write it
        /// (KanimStudio.TransformElement: every step is a saved studio action and a live reload). A locked symbol's
        /// element is shown but not changed.
        /// </summary>
        internal static class Props
        {
            private static RectTransform content;
            private static string shown;

            public static void Sync(KanimStudioScreen screen)
            {
                if (content == null)
                {
                    Transform panel = screen.transform.Find("timeline/PROPERTIES/body");
                    if (panel == null) return;
                    content = Sai.Node(panel, "props-list");
                    Fill(content, 3, 3, -3, -3);
                    Sai.VList(content, 0, 2f);
                    shown = null;
                }
                string bank = KanimStudio.PreviewBank;
                int at = Layers.Selected, frame = Layers.Frame;
                string stamp = "";
                if (KanimStudio.Folder != null && System.IO.Directory.Exists(KanimStudio.Folder))
                    foreach (string f in System.IO.Directory.GetFiles(KanimStudio.Folder, "*_anim.bytes"))
                        stamp += System.IO.File.GetLastWriteTimeUtc(f).Ticks + ",";
                string key = KanimStudio.Name + "|" + bank + "|" + frame + "|" + at + "|" + Layers.Locked.Count + "|" + stamp + "|" + KanimStudio.Keyed.Auto;
                if (key == shown) return;
                shown = key;
                for (int i = content.childCount - 1; i >= 0; i--) Destroy(content.GetChild(i).gameObject);
                TextMeshProUGUI title = content.parent.parent.Find("title/text")?.GetComponent<TextMeshProUGUI>();
                if (title != null) title.text = "PROPERTIES";
                if (bank == null || at < 0) { Line("select a layer in LAYER", null); LayoutRebuilder.ForceRebuildLayoutImmediate(content); return; }
                if (!KanimStudio.FrameElements(bank, frame, out List<(string symbol, int symbolFrame)> els, out _) || at >= els.Count
                    || !KanimStudio.ElementPose(bank, frame, at, out Vector4 pose, out Vector2 scale, out float alpha))
                { Line("layer " + at + " is gone", null); LayoutRebuilder.ForceRebuildLayoutImmediate(content); return; }
                string sym = els[at].symbol;
                bool locked = Layers.IsLocked(sym);
                if (title != null) title.text = $"PROPERTIES   layer {at}  {sym}  frame {els[at].symbolFrame}   opacity {alpha * 100f:0}%{(locked ? "   locked" : "")}{(KanimStudio.Keyed.Auto ? "   AUTO KEY" : "")}";
                KeyStep(screen, bank, frame, at, locked, stamp, new[] { KanimTracks.Prop.PosX }, $"X  {pose.x:0.0}", new[] { ("-10", -10f), ("-1", -1f), ("+1", 1f), ("+10", 10f) },
                    v => KanimStudio.TransformElement(bank, frame, at, v, 0f, 0f, 1f));
                KeyStep(screen, bank, frame, at, locked, stamp, new[] { KanimTracks.Prop.PosY }, $"Y  {pose.y:0.0}", new[] { ("-10", -10f), ("-1", -1f), ("+1", 1f), ("+10", 10f) },
                    v => KanimStudio.TransformElement(bank, frame, at, 0f, v, 0f, 1f));
                KeyStep(screen, bank, frame, at, locked, stamp, new[] { KanimTracks.Prop.Rot }, $"Angle  {pose.z:0.0}°", new[] { ("-15", -15f), ("-1", -1f), ("+1", 1f), ("+15", 15f) },
                    v => KanimStudio.TransformElement(bank, frame, at, 0f, 0f, v, 1f));
                KeyStep(screen, bank, frame, at, locked, stamp, new[] { KanimTracks.Prop.ScaleX, KanimTracks.Prop.ScaleY }, $"Scale  {scale.x:0.00} / {scale.y:0.00}", new[] { ("-10%", 1f / 1.1f), ("+10%", 1.1f) },
                    v => KanimStudio.TransformElement(bank, frame, at, 0f, 0f, 0f, v));
                KeyStep(screen, bank, frame, at, locked, stamp, new[] { KanimTracks.Prop.Opacity }, $"Opacity  {alpha * 100f:0}%", new[] { ("-10%", -0.1f), ("+10%", 0.1f) },
                    v => KanimStudio.EachElement(bank, frame, new[] { at }, $"alpha {v:+0.0;-0.0}", el => el.A = Mathf.Clamp01(el.A + v)));
                LayoutRebuilder.ForceRebuildLayoutImmediate(content);
            }

            private static void Step(KanimStudioScreen screen, string bank, int frame, int at, bool locked, string label,
                (string text, float value)[] steps, Func<float, (float dx, float dy, float deg, float scale)> how)
            {
                RectTransform row = Line(label, null);
                foreach (var st in steps)
                {
                    float v = st.value;
                    string text = st.text;
                    Sai.Btn(row, text, locked ? null : (System.Action)(() =>
                    {
                        var t = how(v);
                        string r = KanimStudio.TransformElement(bank, frame, at, t.dx, t.dy, t.deg, t.scale);
                        LiveLog.Write("studio props: " + label.Split(' ')[0] + " " + text + ": " + r);
                        screen.Refresh();
                    }), 40f);
                }
            }

            /// <summary>A properties row with its key diamond: the value, the diamond (filled = a key
            /// at this frame, hollow = the property changes over the bank but has no key here, faint = one value for the
            /// whole bank; a click adds or removes the key, KanimStudio.Keyed.Toggle), then the steps. Every step is a
            /// keyed edit (KanimStudio.Keyed.Elements: it changes the key here, or makes one with Auto Key on).</summary>
            private static void KeyStep(KanimStudioScreen screen, string bank, int frame, int at, bool locked, string stamp, KanimTracks.Prop[] props,
                string label, (string text, float value)[] steps, Func<float, string> act)
            {
                RectTransform row = Line(label, null);
                int st = KanimStudio.Keyed.State(stamp, bank, frame, at, props);
                Button b = Sai.Btn(row, "", locked || st < 0 ? null : (System.Action)(() =>
                {
                    string r = KanimStudio.Keyed.Toggle(bank, frame, at, props);
                    LiveLog.Write("studio props: " + label.Split(' ')[0] + " key: " + (r ?? "ok"));
                    screen.Refresh();
                }), 22f);
                b.gameObject.name = "keydiamond";
                string what = label.Split(' ')[0];
                b.gameObject.AddComponent<TipText>().Text = st == 2 ? what + " has a key at frame " + frame + ": click removes it (a property's only key stays)"
                    : st == 1 ? what + " changes over this bank but has no key at frame " + frame + ": click keys the value shown here"
                    : st == 0 ? what + " has one value for the whole bank: click adds a key at frame " + frame + " (then change it, or turn on Auto Key)"
                    : "no key data for this layer";
                Transform face = b.transform.Find("face");
                Color ink = st == 2 ? Skin.SelEdge : st == 1 ? Skin.Shadow : Skin.Faint;
                RectTransform outer = Box(face, "diamond", ink, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(-4.5f, -4.5f), new Vector2(4.5f, 4.5f));
                outer.localRotation = Quaternion.Euler(0, 0, 45f);
                outer.GetComponent<Image>().raycastTarget = false;
                if (st != 2)
                {
                    RectTransform inner = Box(outer, "hole", Skin.Pane, Vector2.zero, Vector2.one, new Vector2(1.5f, 1.5f), new Vector2(-1.5f, -1.5f));
                    inner.GetComponent<Image>().raycastTarget = false;
                }
                foreach (var s in steps)
                {
                    float v = s.value;
                    string text = s.text;
                    Sai.Btn(row, text, locked ? null : (System.Action)(() =>
                    {
                        string r = act(v);
                        LiveLog.Write("studio props: " + label.Split(' ')[0] + " " + text + ": " + (r ?? "ok"));
                        screen.Refresh();
                    }), 40f);
                }
            }

            /// <summary>A properties row: the value as a white field (SAI spin box) and the step buttons after it.</summary>
            private static RectTransform Line(string text, Color? colour)
            {
                RectTransform r = Sai.HRow(content, 21f, 2f);
                RectTransform o = Box(r, "field", Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                o.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
                RectTransform face = Box(o, "face", colour ?? Skin.Field, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                TextMeshProUGUI t = Text(face, text, 12, TextAlignmentOptions.MidlineLeft);
                Fill(t.rectTransform, 5, 0, -4, 0);
                t.overflowMode = TextOverflowModes.Ellipsis;
                return r;
            }
        }

        /// <summary>
        /// the TIMELINE. Row 1: one button per bank (plays it), + bank,
        /// transport |&lt; &lt; play/stop &gt; &gt;| (KanimScrub hold, KanimInspector), and the frame actions
        /// key / bake / + frame / dup / - frame (KanimStudio.ToggleKey, Bake, InsertFrame, RemoveFrame). Row 2: the frame
        /// cells, K for a key, the held frame lit; a click holds that frame. The held frame is the one LAYERS and
        /// PROPERTIES edit. Keys: comma and period step, Enter plays or stops (SAI-style map in the spec).
        /// </summary>
        /// <summary>Timeline > Cycle: plays a building's working cycle the way its state
        /// machine does in game: working_pre once (the hatch closes), working_loop three times (the liquid runs),
        /// working_pst once (the hatch opens), then off once, and again. Each step is a Once play; the next starts when
        /// the controller stops (KAnimControllerBase.IsStopped). A bank button or a scrub/Stop ends it.</summary>
        internal static class Cycle
        {
            public static bool On;
            private static int step;
            private static string playing;
            private const int Loops = 3;

            public static bool Has(List<string> banks) =>
                banks.Contains("working_pre") && banks.Contains("working_loop") && banks.Contains("working_pst");

            private static List<string> Steps()
            {
                var list = new List<string> { "working_pre" };
                for (int i = 0; i < Loops; i++) list.Add("working_loop");
                list.Add("working_pst");
                KanimStudio.Describe(out List<(string bank, int frames)> banks, out _);
                if (banks.Exists(b => b.bank == "off")) list.Add("off");
                return list;
            }

            public static void Toggle(KanimStudioScreen screen)
            {
                KBatchedAnimController c = KanimStudio.Preview;
                On = !On && c != null;
                if (On)
                {
                    if (KanimScrub.Holds(c)) KanimScrub.Release();
                    step = 0;
                    Start(c, Steps()[0]);
                }
                else if (c != null && KanimStudio.PreviewBank != null) c.Play(KanimStudio.PreviewBank, KAnim.PlayMode.Loop);
                LiveLog.Write("studio timeline: cycle " + (On ? "on" : "off"));
                screen.Refresh();
            }

            private static void Start(KBatchedAnimController c, string bank)
            {
                playing = bank;
                KanimStudio.PreviewBank = bank;
                c.Play(bank, KAnim.PlayMode.Once);
                Layers.Frame = 0;
            }

            public static void Tick(KanimStudioScreen screen)
            {
                if (!On) return;
                KBatchedAnimController c = KanimStudio.Preview;
                if (c == null || KanimScrub.Holds(c) || KanimStudio.PreviewBank != playing) { On = false; screen.Refresh(); return; }
                if (!c.IsStopped()) return;
                List<string> steps = Steps();
                step = (step + 1) % steps.Count;
                Start(c, steps[step]);
                screen.Refresh();
            }
        }

        internal static class Timeline
        {
            private static RectTransform controls, cells;
            private static string shown;

            public static void Sync(KanimStudioScreen screen)
            {
                if (controls == null || cells == null)
                {
                    Transform panel = screen.transform.Find("timeline/TIMELINE/body");
                    if (panel == null) return;
                    controls = Strip(panel, -4f, false);
                    cells = Strip(panel, -32f, true);
                    shown = null;
                }
                KBatchedAnimController c = KanimStudio.Preview;
                bool held = c != null && KanimScrub.Holds(c);
                if (held && KanimScrub.Frame >= 0) Layers.Frame = KanimScrub.Frame;
                string bank = KanimStudio.PreviewBank;
                KanimStudio.Describe(out List<(string bank, int frames)> banks, out _);
                Dictionary<string, string> links = KanimStudio.Links.Map();
                string stamp = "";
                foreach (var b in banks)
                    stamp += b.bank + ":" + b.frames + (links.TryGetValue(b.bank, out string ls) ? "->" + ls : "") + ",";
                List<int> keys = bank != null ? KanimStudio.KeysOf(bank) : new List<int>();
                string key = "s1|" + KanimStudio.Name + "|" + bank + "|" + held + "|" + Layers.Frame + "|" + stamp + "|" + string.Join(",", keys) + "|" + (c != null) + "|" + Cycle.On + "|" + KanimStudio.Keyed.Auto;
                if (key == shown) return;
                shown = key;
                RectTransform bankRow = BankStrip();
                Clear(bankRow); Clear(controls); Clear(cells);
                if (KanimStudio.Name == null) { Label(bankRow, "no project"); return; }
                Label(bankRow, "Bank");
                foreach (var b in banks)
                {
                    string name = b.bank;
                    string label = links.TryGetValue(name, out string src) ? $"{name} (follows {src})" : name;
                    Btn(bankRow, label, name == bank ? Skin.Sel : Skin.Pane, 0f, () => PlayBank(screen, name));
                }
                if (Cycle.Has(banks.Select(x => x.bank).ToList()))
                    Btn(bankRow, "Cycle", Cycle.On ? Skin.Sel : Skin.Pane, 46f, () => Cycle.Toggle(screen));
                Btn(bankRow, "+", Skin.Pane, 22f, () =>
                {
                    int n = banks.Count;
                    while (banks.Exists(x => x.bank == "bank" + n)) n++;
                    Act(screen, KanimStudio.NewBank("bank" + n, 1));
                });
                Btn(controls, "|<", Skin.Pane, 26f, () => Go(screen, 0));
                Btn(controls, "<", Skin.Pane, 26f, () => Step(screen, -1));
                Btn(controls, held ? "Play" : "Stop", held ? Skin.Pane : Skin.Sel, 46f, () => PlayStop(screen));
                Btn(controls, ">", Skin.Pane, 26f, () => Step(screen, 1));
                Btn(controls, ">|", Skin.Pane, 26f, () => Go(screen, int.MaxValue));
                Gap(controls);
                if (bank != null)
                {
                    int f = Layers.Frame;
                    Btn(controls, "Key", keys.Contains(f) ? Skin.Sel : Skin.Pane, 40f, () => Act(screen, KanimStudio.ToggleKey(bank, f)));
                    Btn(controls, "Bake", Skin.Pane, 44f, () => Act(screen, KanimStudio.Bake(bank)));
                    Btn(controls, "Auto Key", KanimStudio.Keyed.Auto ? Skin.Sel : Skin.Pane, 64f, () =>
                    {
                        KanimStudio.Keyed.Auto = !KanimStudio.Keyed.Auto;
                        LiveLog.Write("studio timeline: Auto Key " + (KanimStudio.Keyed.Auto ? "on" : "off"));
                        screen.Refresh();
                    });
                    Btn(controls, "Graph", Dope.Graph.On ? Skin.Sel : Skin.Pane, 50f, () => Dope.Graph.Toggle(screen));
                    Gap(controls);
                    int nf = banks.FirstOrDefault(x => x.bank == bank).frames;
                    Btn(controls, "+ Frame", Skin.Pane, 58f, () => { Act(screen, KanimStudio.Keyed.AddFrame(bank)); Go(screen, nf); });
                    Btn(controls, "Duplicate", Skin.Pane, 66f, () => { Act(screen, KanimStudio.InsertFrame(bank, f + 1, f)); Go(screen, f + 1); });
                    Btn(controls, "Delete", Skin.Pane, 52f, () => { Act(screen, KanimStudio.RemoveFrame(bank, f)); Go(screen, Math.Max(0, f - 1)); });
                    Gap(controls);
                    float rate = c != null ? KanimEdit.GetBankRate(c) : float.NaN;
                    if (!float.IsNaN(rate) && !float.IsInfinity(rate))
                    {
                        // Frame rate: an SAI slider; the release writes it into anim.bytes (KanimEdit.SetBankRate).
                        float shownRate = rate;
                        Sai.Slider(controls, "Frame rate", 1f, 60f, 1f, () => shownRate, null, v =>
                        {
                            string r = KanimEdit.SetBankRate(c, v);
                            LiveLog.Write($"studio timeline: rate {v:0}: {r}");
                            screen.Refresh();
                        }, v => $"{v:0} fps", 170f);
                    }
                }
                int frames = 0;
                foreach (var b in banks) if (b.bank == bank) frames = b.frames;
                Label(cells, "Frames");
                for (int i = 0; i < frames; i++)
                {
                    int at = i;
                    bool lit = held && at == Layers.Frame;
                    Btn(cells, (keys.Contains(at) ? "•" : "") + (at + 1), lit ? Skin.Sel : keys.Contains(at) ? Skin.Title : Skin.Field, 30f, () => Go(screen, at));
                }
                LayoutRebuilder.ForceRebuildLayoutImmediate(controls);
                LayoutRebuilder.ForceRebuildLayoutImmediate(cells);
            }

            public static void Step(KanimStudioScreen screen, int delta)
            {
                KBatchedAnimController c = KanimStudio.Preview;
                if (c == null) return;
                if (!KanimScrub.Holds(c)) KanimScrub.Hold(c);
                KanimScrub.Step(delta);
                Layers.Frame = Math.Max(0, KanimScrub.Frame);
                screen.Refresh();
            }

            public static void PlayStop(KanimStudioScreen screen)
            {
                KBatchedAnimController c = KanimStudio.Preview;
                if (c == null) return;
                if (KanimScrub.Holds(c)) KanimScrub.Release();
                else { KanimScrub.Hold(c); Layers.Frame = Math.Max(0, KanimScrub.Frame); }
                screen.Refresh();
            }

            private static void Go(KanimStudioScreen screen, int frame)
            {
                KBatchedAnimController c = KanimStudio.Preview;
                if (c == null || c.CurrentAnim == null) return;
                if (!KanimScrub.Holds(c)) KanimScrub.Hold(c);
                KanimScrub.SetFrame(Math.Min(frame, c.CurrentAnim.numFrames - 1));
                Layers.Frame = Math.Max(0, KanimScrub.Frame);
                screen.Refresh();
            }

            private static void PlayBank(KanimStudioScreen screen, string bank)
            {
                KBatchedAnimController c = KanimStudio.Preview;
                if (c != null && KanimScrub.Holds(c)) KanimScrub.Release();
                Cycle.On = false;
                KanimStudio.PreviewBank = bank;
                if (c != null) c.Play(bank, KAnim.PlayMode.Loop);
                Layers.Frame = 0; Layers.Selected = -1;
                LiveLog.Write("studio timeline: bank " + bank);
                screen.Refresh();
            }

            private static void Act(KanimStudioScreen screen, string result)
            {
                LiveLog.Write("studio timeline: " + result);
                screen.Refresh();
            }

            /// <summary>The bank buttons' own scrolling row above the transport row (a copied game kanim has 10+ banks,
            /// which pushed Duplicate / Delete / Frame rate off the shared row). Made on first use; the transport and
            /// frame strips move one row down.</summary>
            private static RectTransform BankStrip()
            {
                Transform panel = controls.parent.parent;
                Transform view = panel.Find("banks");
                if (view != null) return (RectTransform)view.Find("strip");
                RectTransform strip = Strip(panel, -4f, true);
                strip.parent.name = "banks";
                foreach (Transform t in new[] { controls.parent, cells.parent })
                {
                    var r = (RectTransform)t;
                    r.offsetMin += new Vector2(0, -28f); r.offsetMax += new Vector2(0, -28f);
                }
                return strip;
            }

            /// <summary>A horizontal scroll bar under the Frames row. Built once, after BankStrip has moved the row down; hides while every frame fits.</summary>
            /// <summary>From Update: puts the Frames scroll bar in once the timeline is built (Sync runs only on Refresh).</summary>
            public static void Bar(KanimStudioScreen screen)
            {
                // After BankStrip has moved the Frames row down; FramesBar returns at once when the bar exists.
                if (cells == null) return;
                Transform banks = cells.parent.parent.Find("banks");
                if (banks == null) return;
                FramesBar(cells);
                // Screens built before the wheel was reversed keep +30 until the next rebuild: flip them in place.
                foreach (Transform t in new[] { cells.parent, banks })
                {
                    ScrollRect sr = t.GetComponent<ScrollRect>();
                    if (sr != null && sr.scrollSensitivity > 0f) sr.scrollSensitivity = -sr.scrollSensitivity;
                }
            }

            private static void FramesBar(RectTransform strip)
            {
                var view = (RectTransform)strip.parent;
                ScrollRect sr = view.GetComponent<ScrollRect>();
                if (sr == null || sr.horizontalScrollbar != null) return;
                RectTransform bar = Box(view.parent, "frames-bar", Skin.Pane, view.anchorMin, view.anchorMax,
                    new Vector2(view.offsetMin.x, view.offsetMin.y - 14f), new Vector2(view.offsetMax.x, view.offsetMin.y - 2f));
                RectTransform area = Box(bar, "area", Skin.Pane, Vector2.zero, Vector2.one, new Vector2(2, 2), new Vector2(-2, -2));
                area.GetComponent<Image>().color = Color.clear;
                RectTransform handle = Box(area, "handle", Skin.Edge, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                var sb = bar.gameObject.AddComponent<Scrollbar>();
                sb.handleRect = handle;
                sb.targetGraphic = handle.GetComponent<Image>();
                sb.direction = Scrollbar.Direction.LeftToRight;
                sr.horizontal = true;
                sr.horizontalScrollbar = sb;
                sr.horizontalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;
            }

            private static RectTransform Strip(Transform panel, float top, bool scroll)
            {
                RectTransform view = Box(panel, scroll ? "frames" : "controls", Skin.Face, new Vector2(0, 1), Vector2.one, new Vector2(4, top - 24), new Vector2(-4, top));
                view.gameObject.AddComponent<RectMask2D>();
                var go = new GameObject("strip", typeof(RectTransform));
                go.layer = 5;
                var strip = (RectTransform)go.transform;
                strip.SetParent(view, false);
                strip.anchorMin = Vector2.zero; strip.anchorMax = new Vector2(0, 1); strip.pivot = new Vector2(0, 0.5f);
                strip.offsetMin = strip.offsetMax = Vector2.zero;
                Sai.HLayout(strip, 0, 0, 1, 1, 3f);
                go.AddComponent<ContentSizeFitter>().horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
                if (scroll)
                {
                    var sr = view.gameObject.AddComponent<ScrollRect>();
                    sr.content = strip; sr.viewport = view;
                    sr.vertical = false; sr.movementType = ScrollRect.MovementType.Clamped;
                    // Negative: wheel down moves to later frames.
                    sr.scrollSensitivity = -30f;
                }
                return strip;
            }

            private static void Clear(RectTransform r)
            {
                for (int i = r.childCount - 1; i >= 0; i--) Destroy(r.GetChild(i).gameObject);
            }

            /// <summary>An SAI button; <paramref name="colour"/> Skin.Sel = the lit state (current bank, held frame, key on).</summary>
            private static void Btn(RectTransform row, string label, Color colour, float width, System.Action click)
            {
                UnityEngine.UI.Button b = Sai.Btn(row, label, click, 1f, colour == Skin.Sel);
                ((Image)b.targetGraphic).color = colour;
                TextMeshProUGUI t = b.GetComponentInChildren<TextMeshProUGUI>();
                var le = b.GetComponent<LayoutElement>();
                le.minWidth = le.preferredWidth = width > 0 ? width : Mathf.Max(44f, t.GetPreferredValues(label).x + 14f);
            }

            private static void Gap(RectTransform row)
            {
                var go = new GameObject("gap", typeof(RectTransform));
                go.transform.SetParent(row, false);
                var le = go.AddComponent<LayoutElement>();
                le.minWidth = le.preferredWidth = 10f;
                Box(go.transform, "line", Skin.Edge, new Vector2(0.5f, 0f), new Vector2(0.5f, 1f), new Vector2(0, 2), new Vector2(1, -2)).GetComponent<Image>().raycastTarget = false;
            }

            private static void Label(RectTransform row, string text)
            {
                TextMeshProUGUI t = Text(row, text, 12, TextAlignmentOptions.MidlineLeft);
                var le = t.gameObject.AddComponent<LayoutElement>();
                le.minWidth = le.preferredWidth = t.GetPreferredValues(text).x + 8f;
            }
        }

        /// <summary>
        /// TOOLS (brush B, eraser E, bucket G, eyedropper / Alt held, select M), COLOUR
        /// (saturation-value square, hue bar, current swatch, the page's palette and basic swatches) and BRUSH (size [ ],
        /// round or square, fill tolerance and contiguous) in the left column, painting on the centre canvas with the
        /// left mouse button. The painting is KanimPaint's (KanimPaint.cs: Begin, Stroke, Fill, Pick, Select, Undo, Redo,
        /// Save). Its "world" is the space of the controller's GetTransformMatrix, which for a UI-material controller on
        /// this overlay canvas is screen pixels from the screen centre (KBatchedAnimController, scale factor 1).
        /// Input is polled from the screen's Update (no new MonoBehaviour type, so the EnC watcher can add this live).
        /// Painting holds the anim on its frame (KanimPaint paints the held frame); the target is the element selected
        /// in LAYERS, else the first element whose symbol frame is under the cursor; a locked symbol is never painted.
        /// </summary>
        internal static class Paint
        {
            public enum Tool { Brush, Eraser, Bucket, Picker, Select }
            public static Tool Current = Tool.Brush;
            public static Color32 Colour = new Color32(255, 255, 255, 255);
            public static float H, S, V = 1f;
            public static float Size = 1f;

            /// <summary>SAI 1's brush size presets.</summary>
            public static readonly float[] Presets = { 0.7f, 0.8f, 1f, 1.5f, 2f, 2.3f, 2.6f, 3f, 3.5f, 4f, 5f, 6f, 7f, 8f, 9f, 10f, 12f, 14f, 16f, 20f,
                25f, 30f, 35f, 40f, 50f, 60f, 70f, 80f, 100f, 120f, 160f, 200f, 250f, 300f, 350f, 400f, 450f, 500f };

            /// <summary>[ and ]: the next preset below or above the current size (SAI steps the grid, not by 1).</summary>
            public static void StepSize(int dir)
            {
                int i = 0;
                while (i < Presets.Length - 1 && Presets[i] < Size - 1e-3f) i++;
                if (dir > 0 && Presets[i] <= Size + 1e-3f) i++;
                else if (dir < 0) i--;
                Size = Presets[Mathf.Clamp(i, 0, Presets.Length - 1)];
            }

            /// <summary>The size slider runs on a log scale over SAI's 0.7..500 range, so small sizes stay reachable.</summary>
            private static float SizeOf(float t) { float v = 0.7f * Mathf.Pow(500f / 0.7f, Mathf.Clamp01(t)); return v < 10f ? Mathf.Round(v * 10f) / 10f : Mathf.Round(v); }
            private static float SliderOf(float size) => Mathf.Log(Mathf.Clamp(size, 0.7f, 500f) / 0.7f) / Mathf.Log(500f / 0.7f);
            public static bool Round;
            /// <summary>Bar toggle: the square tip stands upright on screen (true) or follows the
            /// layer's pixel grid (false, crisp pixels; on a turned layer it shows turned).</summary>
            public static bool SquareUpright;

            /// <summary>The texel-space angle of the screen's x axis on target <paramref name="t"/> (0 when it is not
            /// turned): the square's turn that makes it upright on screen.</summary>
            public static float UprightTurn(KanimPaint.Target t)
            {
                if (t == null || t.Page == null || !KanimPaint.Ops.WorldOf(t, 0f, 0f, out Vector2 w0) || !KanimPaint.Ops.WorldOf(t, 1f, 0f, out Vector2 w1)
                    || !KanimPaint.Ops.WorldOf(t, 0f, 1f, out Vector2 w2)) return 0f;
                Vector2 ax = w1 - w0, ay = w2 - w0;
                float det = ax.x * ay.y - ax.y * ay.x;
                if (Mathf.Abs(det) < 1e-9f) return 0f;
                // The texel vector that lands on screen (1, 0): the inverse of [ax ay] times (1, 0).
                float tx = ay.y / det, ty = -ax.y / det;
                float a = Mathf.Atan2(ty, tx);
                return Mathf.Abs(a) < 1e-4f ? 0f : a;
            }            public static int Tolerance;
            public static bool Contiguous = true;

            /// <summary>SAI's paint tools keep their own settings (C:\PaintToolSAI\toolnrm\0N.ini: brwav = edge, depth =
            /// density, key): Pencil (N) edge 3 density 100, AirBrush (B) edge 0 density 50, Brush (V) edge 3, Eraser (E)
            /// edge 3. Pencil, AirBrush and Brush all paint as Tool.Brush; On says which one. Track swaps Paint.Size
            /// in and out as the tool changes, by any route (tile, key, Tool Shift).</summary>
            internal static class Kit
            {
                public static readonly string[] Names = { "Pencil", "AirBrush", "Brush", "Eraser" };
                public static readonly string[] Icon = { "pencil", "airbrush", "brush", "eraser" };
                public static readonly float[] Sizes = { 1f, 50f, 20f, 20f };
                public static readonly int[] Edges = { 3, 0, 3, 3 };
                public static readonly float[] Dens = { 1f, 0.5f, 1f, 1f };
                public static int On = 2;
                private static int held = -1;

                /// <summary>The kit slot the current tool paints with, or -1 for a tool without a tip.</summary>
                public static int Index => BrushSet.Index();

                public static void Track() => BrushSet.Track();

                /// <summary>Sets the engine's tip from the current tool (before every stroke).</summary>
                public static void Apply() => BrushSet.Apply();

                public static void Pick(int i) => BrushSet.Pick(i);
            }

            private static RectTransform tools, colour, brush, sv, hue;
            private static Image swatch;
            private static TextMeshProUGUI hex;
            private static Texture2D svTex, hueTex;
            private static float svHue = -1f;
            private static string shownTools, shownColour;
            private static int drag;       // 0 none, 1 canvas, 2 saturation-value square, 3 hue bar
            private static Tool dragTool;
            private static Vector2 last, start;

            private static readonly Color32[] Basic =
            {
                new Color32(0, 0, 0, 255), new Color32(255, 255, 255, 255), new Color32(128, 128, 128, 255), new Color32(220, 50, 47, 255),
                new Color32(240, 140, 30, 255), new Color32(240, 220, 60, 255), new Color32(80, 180, 70, 255), new Color32(50, 110, 220, 255),
            };

            // ------------------------------------------------------------ panels

            public static void Sync(KanimStudioScreen screen)
            {
                if (tools == null || colour == null || brush == null)
                {
                    tools = MakePanel(screen, "colB/TOOLS/body");
                    colour = MakePanel(screen, "colB/COLOUR/body");
                    brush = MakePanel(screen, "colB/BRUSH/body");
                    shownTools = shownColour = null;
                    svHue = -1f;
                    if (tools == null || colour == null || brush == null) { tools = null; return; }
                }
                Dock.Fit(screen);
                brush = BrushSet.Scroller(brush);
                Kit.Track();
                int ki = Kit.Index;
                string key = "s9|" + Current + "|" + SelTools.Shape + "|" + Sai.ViewTool + "|" + Size + "|" + Round + "|" + Contiguous + "|" + (KanimPaint.Selection?.ToString() ?? "-")
                    + "|" + Kit.On + "|" + BrushSet.Key() + "|" + ColourPair.Transparent + "|" + Reference.Key();
                if (key != shownTools)
                {
                    shownTools = key;
                    Clear(tools); Clear(brush);
                    // SAI tool box: two rows of icon tools (selection; then move, zoom, rotate, hand, picker) with the
                    // current colour at their right, then the named paint tiles (label top left, icon bottom right).
                    RectTransform top = Sai.HRow(tools, 54f, 4f);
                    RectTransform iconCol = Sai.Node(top, "icons");
                    var icle = iconCol.gameObject.AddComponent<LayoutElement>();
                    icle.minWidth = icle.preferredWidth = 5 * 26f + 4 * 1f;
                    Sai.VList(iconCol, 0, 2f);
                    // Row one is SAI's selection row: Selection, Lasso, Magic Wand (SelTools.Shape 0, 1, 2).
                    var iconGrid = new[]
                    {
                        new (string icon, Tool tool, int view, int shape)[] { ("select", Tool.Select, 0, 0), ("lasso", Tool.Select, 0, 1), ("wand", Tool.Select, 0, 2), ("reference", Tool.Brush, Reference.Tool, 0), (null, Tool.Brush, -1, 0) },
                        new (string icon, Tool tool, int view, int shape)[] { ("move", Tool.Brush, 1, 0), ("zoom", Tool.Brush, 2, 0), ("rotate", Tool.Brush, 3, 0), ("hand", Tool.Brush, 4, 0), ("picker", Tool.Picker, 0, 0) },
                    };
                    foreach (var line in iconGrid)
                    {
                        RectTransform ir = Sai.HRow(iconCol, 26f, 1f);
                        foreach (var it in line)
                        {
                            var tile = it;
                            if (tile.icon == null) { Icons.Blank(ir, 26f); continue; }
                            bool on = tile.view != 0 ? Sai.ViewTool == tile.view
                                : Sai.ViewTool == 0 && Current == tile.tool && (tile.tool != Tool.Select || SelTools.Shape == tile.shape);
                            Icons.IconBtn(ir, tile.icon, () =>
                            {
                                Sai.ViewTool = tile.view;
                                if (tile.view == 0) Current = tile.tool;
                                if (tile.view == 0 && tile.tool == Tool.Select) SelTools.Shape = tile.shape;
                                Sync(screen);
                            }, 26f, on);
                        }
                    }
                    // SAI's colour pair: the current colour in front at the top left, the second colour behind it; the swap
                    // arrow at the top right (X) and the transparent-colour button at the bottom left (-).
                    RectTransform cbox = Sai.Node(top, "colour-box");
                    var cble = cbox.gameObject.AddComponent<LayoutElement>();
                    // The panel body is ~173 px (187 column - panel inset 4 - edges 2 - padding 8): icons 134 + 2 + 36 fit
                    cble.minWidth = cble.preferredWidth = 48f;   // body ~186 (ColB 200): icons 134 + 4 + 48
                    RectTransform back = Box(cbox, "back", Skin.Shadow, Vector2.zero, Vector2.zero, new Vector2(22, 4), new Vector2(48, 30));
                    ColourPair.BackSwatch = Box(back, "colour", Keys.Back, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one).GetComponent<Image>();
                    RectTransform front = Box(cbox, "front", Skin.Shadow, new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, -24), new Vector2(24, 0));
                    Icons.ToolColour = Box(front, "colour", Colour, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one).GetComponent<Image>();
                    ColourPair.Build(screen, cbox, front);
                    // SAI's tile grid, four across in a scroll box, now with Water Color, Marker and Legacy Pen.
                    BrushSet.Tiles(screen, tools, ki);

                    // SAI's tool options follow the tool: its name, then only the settings that tool reads.
                    bool paintTool = Sai.ViewTool == 0;
                    string toolName = Sai.ViewTool == 1 ? "Move" : Sai.ViewTool == 2 ? "Zoom" : Sai.ViewTool == 3 ? "Rotate"
                        : Sai.ViewTool == 4 ? "Hand" : Sai.ViewTool == Reference.Tool ? "Reference" : !paintTool ? "Ports" : Current == Tool.Select ? SelTools.Names[SelTools.Shape] : ki >= 0 ? BrushSet.Tools[ki].Name : Current.ToString();
                    RectTransform title = Sai.HRow(brush, 16f, 0f);
                    Sai.Txt(title, toolName, 0f).fontStyle = FontStyles.Bold;
                    string note = null;
                    if (paintTool && (Current == Tool.Brush || Current == Tool.Eraser))
                    {
                        // SAI 1's brush panel (BrushSet), then its size grid.
                        BrushSet.Build(screen, brush, ki);
                        // SAI's size grid sits in its own scroll box. Four rows show; the chosen size is
                        // scrolled into view.
                        const float dotRow = 32f;
                        const int shown = 4;
                        RectTransform dframe = Box(brush, "sizes", Skin.Edge, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                        dframe.gameObject.AddComponent<LayoutElement>().preferredHeight = shown * dotRow + 2f;
                        RectTransform dview = Box(dframe, "in", Skin.Face, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                        dview.gameObject.AddComponent<RectMask2D>();
                        var dgo = new GameObject("rows", typeof(RectTransform));
                        dgo.layer = 5;
                        var dcontent = (RectTransform)dgo.transform;
                        dcontent.SetParent(dview, false);
                        dcontent.anchorMin = new Vector2(0, 1); dcontent.anchorMax = Vector2.one; dcontent.pivot = new Vector2(0.5f, 1f);
                        dcontent.offsetMin = dcontent.offsetMax = Vector2.zero;
                        var dlay = dgo.AddComponent<VerticalLayoutGroup>();
                        dlay.spacing = 0; dlay.childControlWidth = true; dlay.childControlHeight = true;
                        dlay.childForceExpandWidth = true; dlay.childForceExpandHeight = false;
                        dgo.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
                        var dscroll = dview.gameObject.AddComponent<ScrollRect>();
                        dscroll.content = dcontent; dscroll.viewport = dview;
                        dscroll.horizontal = false; dscroll.movementType = ScrollRect.MovementType.Clamped;
                        dscroll.scrollSensitivity = dotRow;
                        VScroll(dframe, dscroll, Skin.Pane, Skin.Edge, 12f);
                        int rowsAll = (Presets.Length + 4) / 5, rowOn = 0;
                        RectTransform dots = null;
                        for (int s = 0; s < Presets.Length; s++)
                        {
                            if (s % 5 == 0) dots = Sai.HRow(dcontent, dotRow, 0f);
                            if (Mathf.Abs(Size - Presets[s]) < 1e-3f) rowOn = s / 5;
                            float size = Presets[s];
                            Sai.DotTile(dots, size, Mathf.Abs(Size - size) < 1e-3f, () => { Size = size; Sync(screen); });
                        }
                        for (int s = Presets.Length; s % 5 != 0; s++)
                            Sai.Node(dots, "pad").gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
                        LayoutRebuilder.ForceRebuildLayoutImmediate(dcontent);
                        dscroll.verticalNormalizedPosition = rowsAll <= shown ? 1f : Mathf.Clamp01(1f - (rowOn - (shown - 1) / 2f) / (rowsAll - shown));
                        if (Current == Tool.Eraser) note = "Erases to clear on the selected layer.";
                    }
                    else if (paintTool && Current == Tool.Bucket)
                    {
                        Sai.Slider(brush, "Fill tolerance", 0f, 255f, 1f, () => Tolerance, v => Tolerance = Mathf.RoundToInt(v), null, v => $"{v:0}");
                        RectTransform cr = Sai.HRow(brush, 18f, 2f);
                        Sai.Check(cr, "Contiguous fill", Contiguous, () => { Contiguous = !Contiguous; Sync(screen); });
                    }
                    else if (paintTool && Current == Tool.Select)
                    {
                        if (SelTools.Shape == 2)
                        {
                            Sai.Slider(brush, "Tolerance", 0f, 255f, 1f, () => Tolerance, v => Tolerance = Mathf.RoundToInt(v), null, v => $"{v:0}");
                            RectTransform wr = Sai.HRow(brush, 18f, 2f);
                            Sai.Check(wr, "Contiguous", Contiguous, () => { Contiguous = !Contiguous; Sync(screen); });
                        }
                        else if (SelTools.Shape >= 3)
                            Sai.Slider(brush, "Size", 0f, 1f, 0f, () => SliderOf(Size), v => Size = SizeOf(v), v => Sync(screen), v => $"{SizeOf(v):0.#}");
                        RectTransform sr = Sai.HRow(brush, 20f, 2f);
                        Sai.Txt(sr, KanimPaint.Selection is RectInt sel ? $"Selection {sel.width} x {sel.height}" + (KanimPaint.Ops.Inverted ? " (inverted)" : "") : "No selection", 0f);
                        Sai.Btn(sr, "Deselect", KanimPaint.Selection != null ? () => { KanimPaint.ClearSelection(); Sync(screen); } : (System.Action)null, 66f);
                        note = SelTools.Notes[SelTools.Shape];
                    }
                    else if (paintTool) note = "Click picks the colour under the cursor.\nAlt picks from any paint tool.";
                    else if (Sai.ViewTool == 1) note = "Drag moves the selected layer.";
                    else if (Sai.ViewTool == 2) note = "Click zooms in.\nShift + click zooms out.";
                    else if (Sai.ViewTool == 3) note = "Drag left or right turns the view.";
                    else if (Sai.ViewTool == 4) note = "Drag pans the view.\nSpace pans from any tool.";
                    else if (Sai.ViewTool == Reference.Tool)
                    {
                        Reference.Options(screen, brush);
                        note = "Drag inside moves the image.\nA corner scales, a side stretches,\noutside turns (Shift: 15 degree steps).";
                    }
                    if (note != null)
                    {
                        RectTransform nr = Sai.HRow(brush, 30f, 0f);
                        Sai.Txt(nr, note, 0f).fontSize = 11;
                    }
                    // Three short lines in a row as tall as they are.
                    RectTransform hint = Sai.HRow(brush, 58f, 0f);
                    TextMeshProUGUI keys = Sai.Txt(hint, "N pencil  B airbrush  V brush\nC water  E eraser  G bucket\nA select  L lasso  W wand\nAlt picker  [ ] size", 0f);
                    keys.fontSize = 11;
                    keys.enableWordWrapping = false;
                    keys.color = Skin.Faint;
                    LayoutRebuilder.ForceRebuildLayoutImmediate(tools);
                    LayoutRebuilder.ForceRebuildLayoutImmediate(brush);
                }
                List<Color32> palette = KanimPaint.Current != null ? KanimPaint.PagePalette(14) : new List<Color32>();
                string ckey = "s4|" + palette.Count + "|" + (KanimPaint.Current?.Name ?? "") + "|" + CustomSwatches.Key();
                if (ckey != shownColour || sv == null || hue == null || swatch == null)
                {
                    shownColour = ckey;
                    Clear(colour);
                    // SAI colour: the hue ring with the saturation / value square inside, H S V sliders, swatches.
                    RectTransform ringRow = Sai.HRow(colour, 150f, 0f);
                    ringRow.GetComponent<HorizontalLayoutGroup>().childAlignment = TextAnchor.MiddleCenter;
                    hue = RawPicker(ringRow, 150f);
                    hue.GetComponent<LayoutElement>().minWidth = hue.GetComponent<LayoutElement>().preferredWidth = 150f;
                    sv = Sai.Node(hue, "sv");
                    sv.anchorMin = sv.anchorMax = new Vector2(0.5f, 0.5f);
                    sv.sizeDelta = new Vector2(80f, 80f);
                    sv.gameObject.AddComponent<RawImage>();
                    Mark(hue, "hue-mark");
                    Mark(sv, "sv-mark");
                    svHue = -1f;
                    Sai.Slider(colour, "H", 0f, 360f, 1f, () => H * 360f, v => { H = v / 360f; Recolour(screen); }, null, v => $"{v:0}");
                    Sai.Slider(colour, "S", 0f, 255f, 1f, () => S * 255f, v => { S = v / 255f; Recolour(screen); }, null, v => $"{v:0}");
                    Sai.Slider(colour, "V", 0f, 255f, 1f, () => V * 255f, v => { V = v / 255f; Recolour(screen); }, null, v => $"{v:0}");
                    RectTransform cur = Sai.HRow(colour, 18f, 4f);
                    RectTransform sw = Box(cur, "swatch", Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                    var le = sw.gameObject.AddComponent<LayoutElement>();
                    le.minWidth = le.preferredWidth = 44f;
                    swatch = Box(sw, "colour", Color.white, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one).GetComponent<Image>();
                    hex = Sai.Txt(cur, "", 0f);
                    CustomSwatches.Build(screen, colour);
                    LayoutRebuilder.ForceRebuildLayoutImmediate(colour);
                }
                if (svHue != H) Textures();
                swatch.color = Colour;
                if (Icons.ToolColour != null) Icons.ToolColour.color = Colour;
                ColourPair.Show();
                hex.text = $"#{Colour.r:X2}{Colour.g:X2}{Colour.b:X2}";
                PlaceMarks();
            }

            /// <summary>Colour from the H / S / V sliders.</summary>
            private static void Recolour(KanimStudioScreen screen)
            {
                UnityEngine.Color c = UnityEngine.Color.HSVToRGB(H, S, V);
                Colour = new Color32((byte)Mathf.RoundToInt(c.r * 255f), (byte)Mathf.RoundToInt(c.g * 255f), (byte)Mathf.RoundToInt(c.b * 255f), 255);
                Sync(screen);
            }

            /// <summary>A small hollow square marking the current hue on the ring or saturation / value in the square.</summary>
            private static void Mark(RectTransform parent, string name)
            {
                RectTransform m = Box(parent, name, Color.white, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(-4, -4), new Vector2(4, 4));
                m.GetComponent<Image>().raycastTarget = false;
                RectTransform inner = Box(m, "in", Skin.Ink, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                inner.GetComponent<Image>().raycastTarget = false;
            }

            private static void PlaceMarks()
            {
                if (hue == null || sv == null) return;
                Transform hm = hue.Find("hue-mark"), sm = sv.Find("sv-mark");
                float r = hue.rect.width * 0.5f * (1f + Sai.RingIn) * 0.5f, a = H * Mathf.PI * 2f;
                if (hm != null) ((RectTransform)hm).anchoredPosition = new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * r;
                if (sm != null) ((RectTransform)sm).anchoredPosition = new Vector2((S - 0.5f) * sv.rect.width, (V - 0.5f) * sv.rect.height);
            }

            private static RectTransform MakePanel(KanimStudioScreen screen, string path)
            {
                Transform panel = screen.transform.Find(path);
                if (panel == null) return null;
                RectTransform list = Sai.Node(panel, "paint-list");
                Fill(list, 0, 0, 0, 0);
                Sai.VList(list, 4, 3f);
                return list;
            }

            private static void Textures()
            {
                svHue = H;
                if (svTex == null) svTex = new Texture2D(32, 32, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
                for (int y = 0; y < 32; y++)
                    for (int x = 0; x < 32; x++)
                        svTex.SetPixel(x, y, UnityEngine.Color.HSVToRGB(H, x / 31f, y / 31f));
                svTex.Apply();
                if (hueTex == null || hueTex.height == 1)
                {
                    // The hue ring: hue by angle (0 at the right, counter-clockwise), transparent off the ring.
                    hueTex = new Texture2D(128, 128, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
                    for (int y = 0; y < 128; y++)
                        for (int x = 0; x < 128; x++)
                        {
                            float dx = x - 63.5f, dy = y - 63.5f, d = Mathf.Sqrt(dx * dx + dy * dy);
                            float h = Mathf.Atan2(dy, dx) / (Mathf.PI * 2f);
                            UnityEngine.Color c = UnityEngine.Color.HSVToRGB(h < 0f ? h + 1f : h, 1f, 1f);
                            c.a = Mathf.Clamp01(Mathf.Min(64f - d, d - 64f * Sai.RingIn));
                            hueTex.SetPixel(x, y, c);
                        }
                    hueTex.Apply();
                }
                if (sv != null) sv.GetComponent<RawImage>().texture = svTex;
                if (hue != null) hue.GetComponent<RawImage>().texture = hueTex;
            }

            private static bool OnRing(Vector2 mouse)
            {
                if (hue == null || !hue.gameObject.activeInHierarchy || !RectTransformUtility.ScreenPointToLocalPointInRectangle(hue, mouse, null, out Vector2 local)) return false;
                float d = (local - hue.rect.center).magnitude, outer = hue.rect.width * 0.5f;
                return d <= outer && d >= outer * Sai.RingIn * 0.9f;
            }

            private static void ToolButton(KanimStudioScreen screen, Tool t, string label)
            {
                RectTransform r = Row(tools);
                Btn(r, label, Current == t ? Head : Panel, 0f, () => { Current = t; Sync(screen); });
            }

            /// <summary>The SAI swatch grid: small edged colour cells, 11 to a row; a click picks the colour.</summary>
            private static void Swatches(KanimStudioScreen screen, Color32[] colours)
            {
                RectTransform row = null;
                for (int i = 0; i < colours.Length; i++)
                {
                    // Ten across at 16 px fit the 187 px column.
                    if (i % 10 == 0) row = Sai.HRow(colour, 16f, 1f);
                    Color32 c = colours[i];
                    RectTransform b = Box(row, "swatch", Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                    Box(b, "c", new Color32(c.r, c.g, c.b, 255), Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                    b.gameObject.AddComponent<Button>().onClick.AddListener(() => SetColour(screen, c));
                    var le = b.gameObject.AddComponent<LayoutElement>();
                    le.minWidth = le.preferredWidth = 16f;
                }
            }

            private static void SetColour(KanimStudioScreen screen, Color32 c)
            {
                Colour = new Color32(c.r, c.g, c.b, 255);
                UnityEngine.Color.RGBToHSV(Colour, out H, out S, out V);
                Sync(screen);
            }

            // ------------------------------------------------------------ input (from the screen's Update)

            public static void Tick(KanimStudioScreen screen, bool ctrl)
            {
                if (UnityEngine.Input.GetMouseButtonDown(1) && screen.popup == null && CustomSwatches.RightClick(screen, UnityEngine.Input.mousePosition)) return;
                bool alt = UnityEngine.Input.GetKey(KeyCode.LeftAlt) || UnityEngine.Input.GetKey(KeyCode.RightAlt);
                bool held = UnityEngine.Input.GetMouseButton(0);
                Vector2 mouse = UnityEngine.Input.mousePosition;
                CtrlMove.Track(ctrl);
                if (UnityEngine.Input.GetMouseButtonDown(0) && !UnityEngine.Input.GetKey(KeyCode.Space) && screen.popup == null && !Sai.Busy(mouse))
                {
                    if (Over(sv, mouse)) drag = 2;
                    else if (OnRing(mouse)) drag = 3;
                    else if (Over(screen.centre, mouse))
                    {
                        if (Sai.ViewTool != 0 && !alt) { drag = 4; Sai.ViewDown(screen, mouse); }
                        else if (KanimPaint.Ops.Active) { drag = 5; LayerOps.XDown(screen, World(mouse)); }
                        else if (ctrl && !alt && CtrlMove.Ready) drag = CtrlMove.Down(screen, World(mouse)) ? 6 : 0;
                        else { drag = 1; Down(screen, World(mouse), alt ? Tool.Picker : Current); }
                    }
                }
                else if (drag == 1 && held) Move(screen, World(mouse));
                else if (drag == 4 && held) Sai.ViewDrag(screen, mouse);
                else if (drag == 5 && held) LayerOps.XDrag(screen, World(mouse));
                else if (drag == 6 && held) CtrlMove.Drag(World(mouse));
                if ((drag == 2 || drag == 3) && held) PickColour(screen, mouse);
                if (drag != 0 && !held)
                {
                    if (drag == 1) Up(World(mouse));
                    if (drag == 4) Sai.ViewUp(screen, mouse);
                    if (drag == 6) CtrlMove.Up();
                    drag = 0;
                    screen.Refresh();
                }
            }

            private static Vector2 World(Vector2 mouse) => mouse - new Vector2(Screen.width / 2f, Screen.height / 2f);

            /// <summary>SAI's brush cursor: the brush outline around the mouse on the canvas,
            /// a circle for the round tip and a square turned with the view for the square one, at the brush size times the
            /// view's screen pixels per texel. Drawn as line segments (1 px dark over a 3 px light pass, like the selection
            /// outline) so it stays crisp at any size. Hidden off the canvas, for the other tools, during a transform and
            /// under 4 px across.</summary>
            internal static class Ring
            {
                private const int N = 48;
                private static RectTransform[] seg;

                public static void Tick(KanimStudioScreen s)
                {
                    if (s.centre == null) return;
                    if (seg == null || seg[0] == null || seg[0].parent != s.centre)
                    {
                        if (seg != null) foreach (RectTransform l in seg) if (l != null) Destroy(l.gameObject);
                        seg = new RectTransform[2 * N];
                        for (int i = 0; i < seg.Length; i++)
                        {
                            var go = new GameObject("brush-ring", typeof(RectTransform));
                            go.layer = 5;
                            var rt = (RectTransform)go.transform;
                            rt.SetParent(s.centre, false);
                            var img = go.AddComponent<Image>();
                            img.raycastTarget = false;
                            img.color = i < N ? new Color(1f, 1f, 1f, 0.8f) : new Color(0.15f, 0.15f, 0.15f, 1f);
                            rt.pivot = new Vector2(0.5f, 0.5f);
                            seg[i] = rt;
                        }
                    }
                    Vector2 mouse = UnityEngine.Input.mousePosition;
                    KanimPaint.Target t = KanimPaint.Current;
                    int n = 0;
                    if (Sai.ViewTool == 0 && (Current == Tool.Brush || Current == Tool.Eraser) && !KanimPaint.Ops.Active && s.popup == null
                        && t != null && t.Page != null && Over(s.centre, mouse) && !Sai.Busy(mouse)
                        && KanimPaint.Ops.WorldOf(t, 0f, 0f, out Vector2 w0) && KanimPaint.Ops.WorldOf(t, 1f, 0f, out Vector2 w1))
                    {
                        Vector2 along = w1 - w0;
                        float r = along.magnitude * Size / 2f;
                        Round = BrushSet.CursorRound();
                        if (r >= 2f)
                        {
                            Vector2 u = SquareUpright ? Vector2.right : along.normalized, v = new Vector2(-u.y, u.x);
                            n = Round ? N : 4;
                            var p = new Vector2[n];
                            for (int i = 0; i < n && p != null; i++)
                            {
                                Vector2 off;
                                if (Round) { float a = i * 2f * Mathf.PI / n; off = r * new Vector2(Mathf.Cos(a), Mathf.Sin(a)); }
                                else off = r * ((i == 0 || i == 3 ? -1f : 1f) * u + (i < 2 ? -1f : 1f) * v);
                                if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(s.centre, mouse + off, null, out p[i])) p = null;
                            }
                            if (p == null) n = 0;
                            else
                                for (int pass = 0; pass < 2; pass++)
                                    for (int i = 0; i < n; i++)
                                    {
                                        RectTransform l = seg[pass * N + i];
                                        Vector2 a = p[i], b = p[(i + 1) % n], d = b - a;
                                        l.anchorMin = l.anchorMax = s.centre.pivot;
                                        l.anchoredPosition = (a + b) / 2f;
                                        l.sizeDelta = new Vector2(d.magnitude + (Round ? 0.5f : pass == 0 ? 2f : 0f), pass == 0 ? 3f : 1f);
                                        l.localEulerAngles = new Vector3(0f, 0f, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
                                        l.SetAsLastSibling();
                                    }
                        }
                    }
                    for (int i = 0; i < 2 * N; i++) seg[i].gameObject.SetActive(i % N < n);
                }
            }

            private static bool Over(RectTransform r, Vector2 mouse) =>
                r != null && r.gameObject.activeInHierarchy && RectTransformUtility.RectangleContainsScreenPoint(r, mouse, null);

            private static void PickColour(KanimStudioScreen screen, Vector2 mouse)
            {
                RectTransform r = drag == 2 ? sv : hue;
                if (r == null || !RectTransformUtility.ScreenPointToLocalPointInRectangle(r, mouse, null, out Vector2 local)) return;
                float u = Mathf.Clamp01((local.x - r.rect.xMin) / r.rect.width), v = Mathf.Clamp01((local.y - r.rect.yMin) / r.rect.height);
                if (drag == 2) { S = u; V = v; }
                else
                {
                    // The ring: hue is the angle about its centre, as the ring texture draws it (Textures).
                    Vector2 d = local - r.rect.center;
                    float h = Mathf.Atan2(d.y, d.x) / (Mathf.PI * 2f);
                    H = h < 0f ? h + 1f : h;
                }
                UnityEngine.Color c = UnityEngine.Color.HSVToRGB(H, S, V);
                Colour = new Color32((byte)Mathf.RoundToInt(c.r * 255f), (byte)Mathf.RoundToInt(c.g * 255f), (byte)Mathf.RoundToInt(c.b * 255f), 255);
                Sync(screen);
            }

            private static void Down(KanimStudioScreen screen, Vector2 w, Tool tool)
            {
                dragTool = tool;
                KBatchedAnimController c = KanimStudio.Preview;
                if (c == null) { Say("load a kanim first"); drag = 0; return; }
                if (!KanimScrub.Holds(c)) { KanimScrub.Hold(c); Layers.Frame = Math.Max(0, KanimScrub.Frame); }
                string why = Target(c, w);
                if (why != null) { Say(why); drag = 0; return; }
                switch (tool)
                {
                    case Tool.Brush:
                    case Tool.Eraser:
                        Kit.Apply();
                        KanimPaint.Stroke(w, w, tool == Tool.Eraser || ColourPair.Transparent ? new Color32(0, 0, 0, 0) : Colour, Size, Round, false);
                        last = Bar7.Start(w);
                        break;
                    case Tool.Bucket:
                        Say($"fill: {KanimPaint.Fill(w, Colour, Tolerance, Contiguous)} texel(s)");
                        drag = 0;
                        break;
                    case Tool.Picker:
                        if (KanimPaint.Pick(w, out Color32 picked)) SetColour(screen, picked);
                        break;
                    case Tool.Select:
                        start = w;
                        SelTools.Down(w);
                        if (SelTools.Shape == 2) { Say(SelTools.Result(KanimPaint.SelMask.Wand(w, Tolerance, Contiguous))); drag = 0; }
                        else if (SelTools.Shape >= 3) Say(SelTools.Result(KanimPaint.SelMask.Pen(w, w, Size, SelTools.Shape == 4)));
                        break;
                }
            }

            /// <summary>
            /// SAI's other selection tools on the Select tool (no new Tool value: an enum member is a
            /// field the EnC watcher cannot add). Shape 0 Selection (rectangle), 1 Lasso (freehand polygon), 2 Magic
            /// Wand (colour region, the bucket's tolerance and contiguous), 3 SelPen and 4 SelEras (paint the selection
            /// in or out with the brush size). The engine is KanimPaint.SelMask.
            /// </summary>
            internal static class SelTools
            {
                public static int Shape;
                public static readonly string[] Names = { "Selection", "Lasso", "Magic Wand", "SelPen", "SelEras" };
                public static readonly string[] Notes =
                {
                    "Drag a rectangle. Paint stays inside it.",
                    "Drag around an area. Paint stays inside it.",
                    "Click selects the matching color area.",
                    "Paint adds to the selection.",
                    "Paint removes from the selection.",
                };
                /// <summary>The lasso's world points while dragging (the overlay draws them), null otherwise.</summary>
                public static List<Vector2> Path;
                public static Vector2 Last;

                public static void Down(Vector2 w)
                {
                    Last = w;
                    Path = Shape == 1 ? new List<Vector2> { w } : null;
                }

                public static void Drag(Vector2 w)
                {
                    if (Shape == 1 && Path != null && (w - Last).sqrMagnitude >= 4f) { Path.Add(w); Last = w; }
                    else if (Shape >= 3 && (w - Last).sqrMagnitude > 0.25f)
                    {
                        KanimPaint.SelMask.Pen(Last, w, Size, Shape == 4);
                        Last = w;
                    }
                }

                public static string Result(int n) => n < 0 ? "selection outside the symbol frame"
                    : n == 0 ? "nothing selected" : KanimPaint.Selection is RectInt r ? $"{Names[Shape]}: {n} texel(s) in {r.width} x {r.height}" : "nothing selected";
            }

            private static void Move(KanimStudioScreen screen, Vector2 w)
            {
                if (dragTool == Tool.Brush || dragTool == Tool.Eraser) w = Bar7.Follow(w);
                if ((dragTool == Tool.Brush || dragTool == Tool.Eraser) && (w - last).sqrMagnitude > 0.25f)
                {
                    KanimPaint.Stroke(last, w, dragTool == Tool.Eraser || ColourPair.Transparent ? new Color32(0, 0, 0, 0) : Colour, Size, Round, true);
                    last = w;
                }
                else if (dragTool == Tool.Picker && KanimPaint.Pick(w, out Color32 picked) && !picked.Equals(Colour)) SetColour(screen, picked);
                else if (dragTool == Tool.Select) SelTools.Drag(w);
            }

            private static void Up(Vector2 w)
            {
                if (dragTool != Tool.Select) return;
                if (SelTools.Shape == 1)
                {
                    List<Vector2> path = SelTools.Path;
                    SelTools.Path = null;
                    if (path == null || path.Count < 3) { KanimPaint.ClearSelection(); Say("selection cleared"); }
                    else Say(SelTools.Result(KanimPaint.SelMask.Lasso(path)));
                    return;
                }
                if (SelTools.Shape >= 2) return;
                if ((w - start).sqrMagnitude < 4f) { KanimPaint.ClearSelection(); Say("selection cleared"); }
                else Say(KanimPaint.Select(start, w) ? $"selection {KanimPaint.Selection}" : "selection outside the symbol frame");
            }

            /// <summary>Targets the painted element: the LAYERS selection, else the first element of the held frame whose
            /// symbol frame rectangle is under <paramref name="w"/>. Null on success, else why.</summary>
            private static string Target(KBatchedAnimController c, Vector2 w)
            {
                string bank = KanimStudio.PreviewBank;
                if (bank == null || !KanimStudio.FrameElements(bank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _) || els.Count == 0)
                    return "the held frame has no element to paint";
                string why = "nothing under the cursor: select an element in LAYERS";
                for (int i = 0; i < els.Count; i++)
                {
                    if (Layers.Selected >= 0 && !MultiSel.Has(i)) continue;
                    if (Layers.IsLocked(els[i].symbol)) { why = els[i].symbol + " is locked"; continue; }
                    string b = KanimPaint.Begin(c, i);
                    if (b != null) { why = b; continue; }
                    if (Layers.Selected >= 0 && !MultiSel.Active) return null;
                    if (KanimPaint.WorldToTexel(w, out Vector2 t) && KanimPaint.Current.Rect.Contains(new Vector2Int(Mathf.FloorToInt(t.x), Mathf.FloorToInt(t.y))))
                        return null;
                }
                return why;
            }

            private static void Say(string line)
            {
                string refused = KanimPaint.TakeRefusal();
                if (refused != null) line = refused + " (" + line + ")";
                KanimStudio.Last = line;
                LiveLog.Write("studio paint: " + line);
            }

            // ------------------------------------------------------------ widgets

            private static void Clear(RectTransform r)
            {
                for (int i = r.childCount - 1; i >= 0; i--) Destroy(r.GetChild(i).gameObject);
            }

            private static RectTransform Row(RectTransform list)
            {
                var go = new GameObject("row", typeof(RectTransform));
                go.layer = 5;
                var r = (RectTransform)go.transform;
                r.SetParent(list, false);
                var le = go.AddComponent<LayoutElement>();
                le.minHeight = le.preferredHeight = 24f;
                le.flexibleHeight = 0f;
                var h = go.AddComponent<HorizontalLayoutGroup>();
                h.spacing = 3;
                h.childControlWidth = true; h.childControlHeight = true;
                h.childForceExpandWidth = false; h.childForceExpandHeight = true;
                return r;
            }

            private static RectTransform RawPicker(RectTransform list, float height)
            {
                var go = new GameObject("picker", typeof(RectTransform));
                go.layer = 5;
                var r = (RectTransform)go.transform;
                r.SetParent(list, false);
                go.AddComponent<RawImage>();
                var le = go.AddComponent<LayoutElement>();
                le.minHeight = le.preferredHeight = height;
                le.flexibleHeight = 0f;
                return r;
            }

            private static void Btn(RectTransform row, string label, Color c, float width, System.Action click)
            {
                RectTransform b = Box(row, "btn", c, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                b.gameObject.AddComponent<Button>().onClick.AddListener(() => click());
                Fill(Text(b, label, 12, TextAlignmentOptions.Center).rectTransform, 2, 0, -2, 0);
                var le = b.gameObject.AddComponent<LayoutElement>();
                if (width > 0f) le.minWidth = le.preferredWidth = width;
                else le.flexibleWidth = 1f;
            }

            private static TextMeshProUGUI Txt(RectTransform row, string text)
            {
                TextMeshProUGUI t = Text(row, text, 12, TextAlignmentOptions.MidlineLeft);
                t.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
                return t;
            }

            private static void Head2(string text)
            {
                RectTransform r = Row(colour);
                r.GetComponent<LayoutElement>().minHeight = r.GetComponent<LayoutElement>().preferredHeight = 16f;
                TextMeshProUGUI t = Txt(r, text);
                t.fontSize = 11;
                t.color = new Color(0.65f, 0.66f, 0.70f, 1f);
            }
        }

        /// <summary>
        /// NAVIGATOR: a thumbnail of the studio kanim (a second UI-material controller on the
        /// same KAnimFile, so reloads and paint strokes show in it too) that follows the canvas's bank and held frame, and
        /// the view controls: zoom - / +, 100%, rotate -15 / +15, flip, reset. Also moves the menu bar's buttons right of
        /// DevMod's frame-time text (drawn at the top left of the screen).
        /// </summary>
        internal static class Nav
        {
            private static RectTransform holder, controls;
            private static KBatchedAnimController thumb, source;
            private static string shown;

            public static void Sync(KanimStudioScreen screen)
            {
                if (holder == null || controls == null)
                {
                    // SAI navigator: the whole canvas small on the desk grey, Zoom and Angle sliders, view buttons.
                    Transform panel = screen.transform.Find("colA/NAVIGATOR/body");
                    if (panel == null) return;
                    RectTransform edge = Box(panel, "nav-edge", Skin.Shadow, new Vector2(0, 1), Vector2.one, new Vector2(4, -174), new Vector2(-4, -4));
                    holder = Box(edge, "nav-view", Skin.Desk, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                    holder.gameObject.AddComponent<RectMask2D>();
                    controls = Box(panel, "nav-controls", Skin.Face, Vector2.zero, Vector2.one, new Vector2(4, 4), new Vector2(-4, -178));
                    // SAI G7: a thin Zoom track (log scale, so 100% sits near the middle) and an Angle track, each
                    // followed by three square icon buttons.
                    Sai.VList(controls, 0, 2f);
                    RectTransform zr = Sai.HRow(controls, 24f, 2f);
                    Thin.Slider(zr, "Zoom", 1f, Mathf.Log10(1600f), 0.001f, () => Mathf.Log10(Mathf.Max(10f, screen.zoom * 100f)),
                        v => { screen.zoom = Mathf.Pow(10f, v) / 100f; screen.ApplyView(); }, v => $"{Mathf.Pow(10f, v):0.0}%");
                    Icons.IconBtn(zr, "minus", () => screen.Zoom(-1f), 20f, false);
                    Icons.IconBtn(zr, "plus", () => screen.Zoom(1f), 20f, false);
                    Icons.IconBtn(zr, "reset", () => { screen.zoom = 1f; screen.ApplyView(); }, 20f, false);
                    RectTransform ar = Sai.HRow(controls, 24f, 2f);
                    Thin.Slider(ar, "Angle", -180f, 180f, 1f, () => Thin.Signed(screen.rotation),
                        v => { screen.rotation = (v + 360f) % 360f; screen.ApplyView(); }, Thin.AngleText);
                    Icons.IconBtn(ar, "rotl", () => { screen.rotation = (screen.rotation + 345f) % 360f; screen.ApplyView(); }, 20f, false);
                    Icons.IconBtn(ar, "rotr", () => { screen.rotation = (screen.rotation + 15f) % 360f; screen.ApplyView(); }, 20f, false);
                    Icons.IconBtn(ar, "reset", () => { screen.rotation = 0f; screen.ApplyView(); }, 20f, false);
                    LayoutRebuilder.ForceRebuildLayoutImmediate(controls);
                    shown = null;
                }
                if (holder.GetComponent<NavInput>() == null) holder.gameObject.AddComponent<NavInput>().Screen = screen;
                KBatchedAnimController c = KanimStudio.Preview;
                string key = (c != null ? c.GetInstanceID() : 0) + "|" + KanimStudio.PreviewBank;
                if (key == shown && (thumb != null) == (c != null)) return;
                shown = key;
                if (thumb != null) Destroy(thumb.gameObject);
                thumb = null;
                source = c;
                if (c == null || c.AnimFiles == null || c.AnimFiles.Length == 0 || KanimStudio.PreviewBank == null) return;
                var go = new GameObject("nav-kanim", typeof(RectTransform));
                go.layer = 5;
                go.SetActive(false);
                var rt = (RectTransform)go.transform;
                rt.SetParent(holder, false);
                rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.pivot = new Vector2(0.5f, 0f);
                float side = Mathf.Min(holder.rect.width, holder.rect.height) * 0.9f;
                // Fit the bank inside the box: the rect side is the UI size of 100 kanim units (animOverrideSize
                // BaseSize), so a kanim taller or wider than ~100 units drew past the box (a copied Battery covered the
                // menu bar; RectMask2D never clips a KBatchedAnimCanvasRenderer, see the desk Mask). Extents come from the
                // saved anim's frame bounds (KanimModel.Frame X/Y centre, W/H size).
                try
                {
                    string ap = KanimStudio.Folder != null && KanimStudio.Name != null ? System.IO.Path.Combine(KanimStudio.Folder, KanimStudio.Name + "_anim.bytes") : null;
                    if (ap != null && System.IO.File.Exists(ap) && KanimModel.ReadAnim(System.IO.File.ReadAllBytes(ap), out KanimModel.Anim am) == null)
                    {
                        float up = 0f, half = 0f;
                        foreach (var b in am.Banks)
                        {
                            if (b.Name != KanimStudio.PreviewBank) continue;
                            foreach (var f in b.Frames)
                            {
                                up = Mathf.Max(up, Mathf.Abs(f.Y) + f.H * 0.5f);
                                half = Mathf.Max(half, Mathf.Abs(f.X) + f.W * 0.5f);
                            }
                        }
                        if (up > 0f) side = Mathf.Min(side, holder.rect.height * 0.85f * BaseSize / up);
                        if (half > 0f) side = Mathf.Min(side, holder.rect.width * 0.45f * BaseSize / half);
                    }
                }
                catch (Exception ex) { LiveLog.Write("studio navigator: fit skipped: " + ex.Message); }
                rt.sizeDelta = new Vector2(side, side);
                rt.anchoredPosition = new Vector2(0, -holder.rect.height * 0.4f);
                thumb = go.AddComponent<KBatchedAnimController>();
                thumb.materialType = KAnimBatchGroup.MaterialType.UI;
                thumb.animScale = 0.5f;
                thumb.setScaleFromAnim = false;
                thumb.animOverrideSize = new Vector2(BaseSize, BaseSize);
                thumb.AnimFiles = c.AnimFiles;
                thumb.initialAnim = KanimStudio.PreviewBank;
                thumb.initialMode = KAnim.PlayMode.Loop;
                go.SetActive(true);
                thumb.Play(KanimStudio.PreviewBank, KAnim.PlayMode.Loop);
            }

            /// <summary>Every frame: the thumbnail shows the canvas's held frame, or loops with it.</summary>
            public static void Tick(KanimStudioScreen screen)
            {
                if (thumb == null || source == null || source.CurrentAnim == null) return;
                if (thumb.CurrentAnim == null || thumb.CurrentAnim.name != source.CurrentAnim.name)
                    thumb.Play(source.CurrentAnim.name, KAnim.PlayMode.Loop);
                if (KanimScrub.Holds(source))
                {
                    if (thumb.PlayMode != KAnim.PlayMode.Paused) thumb.PlayMode = KAnim.PlayMode.Paused;
                    int n = Math.Max(1, thumb.CurrentAnim.numFrames);
                    int f = thumb.GetCurrentFrameIndex() - thumb.CurrentAnim.firstFrameIdx;
                    if (f != KanimScrub.Frame) { thumb.SetPositionPercent((KanimScrub.Frame + 0.5f) / n); thumb.UpdateAnim(0f); }
                }
                else if (thumb.PlayMode == KAnim.PlayMode.Paused) thumb.Play(source.CurrentAnim.name, KAnim.PlayMode.Loop);
            }

            /// <summary>SAI navigator click / drag: the point under the cursor in the thumbnail becomes the centre of the
            /// canvas view. Thumbnail local offset from the thumb pivot, over the thumb side, is kanim units / BaseSize;
            /// times BaseSize * zoom it is the offset from the canvas kanim's pivot, after its flip and rotation.</summary>
            internal static void CentreOn(KanimStudioScreen screen, Vector2 screenPoint, Camera cam)
            {
                if (screen == null || holder == null || thumb == null) return;
                if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(holder, screenPoint, cam, out Vector2 local)) return;
                var rt = (RectTransform)thumb.transform;
                float side = Mathf.Max(1f, rt.sizeDelta.x);
                Vector2 d = (local - rt.anchoredPosition) * (BaseSize * screen.zoom / side);
                if (screen.flip) d.x = -d.x;
                float a = screen.rotation * Mathf.Deg2Rad;
                d = new Vector2(d.x * Mathf.Cos(a) - d.y * Mathf.Sin(a), d.x * Mathf.Sin(a) + d.y * Mathf.Cos(a));
                screen.pan = -d - new Vector2(0, -screen.centre.rect.height * 0.25f);
                screen.ApplyView();
            }

            private static void Btn(RectTransform row, string label, System.Action click)
            {
                RectTransform b = Box(row, "btn", Bar, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                b.gameObject.AddComponent<Button>().onClick.AddListener(() => click());
                Fill(Text(b, label, 12, TextAlignmentOptions.Center).rectTransform, 1, 0, -1, 0);
            }
        }

        /// <summary>
        /// The paint area of the selected layer on the canvas (SAI's paper): a faint fill and a 1 px outline around the
        /// selected element's symbol frame, so a blank (fully transparent) layer can be seen. Its corners come from
        /// KanimPaint.TexelToWorld (world = screen pixels from the centre), so it follows zoom, pan, flip and rotation
        /// (as the bounding box of the four corners). Selecting an element holds the anim and targets KanimPaint at it.
        /// </summary>
        /// <summary>
        /// View > Reference Image...: a sketch or concept (PNG or JPEG) on the desk BEHIND the kanim (over
        /// the paper), for drawing over. It follows the view's pan, zoom, rotation and flip because it is placed in anim
        /// space through the controller's matrix (as PORTS is): 1 image pixel = 1 anim unit at 100% (a cell is 200 units),
        /// its bottom centre on the anim origin (the ground centre) until moved. It is never part of the kanim and never
        /// exported; the placement is kept per project in livedev-defs/name.reference. The move tool (Tool) drags it.
        /// </summary>
        /// <summary>View options added while the studio runs: a new type, since the hot reload takes
        /// no new field on an existing one. RefFront draws the reference image over the kanim (sidecar key front);
        /// HidePorts hides the port marks and footprint grid on the canvas except while placing ports.</summary>
        /// <summary>
        /// The dope sheet. It replaces the Frames strip INSIDE the TIMELINE band (the strip and its bar are hidden, the
        /// bank and transport rows stay). Left: one row per part in the LAYER panel's order (the held frame's elements,
        /// file order), then the bank's parts not on that frame, greyed; the folder triangle opens a part's property
        /// rows. Right: a frame ruler (click or drag = the playhead) over a grid of keys: a part row shows a summary
        /// diamond wherever any shown property has a key, a property row its own keys (a square = a Hold step key).
        /// Click selects a key (Ctrl toggles, Shift adds), dragging moves the selection by whole frames, Backspace
        /// (Animation > Delete Keys) deletes it; a track's last key is never deleted. Clicking an empty cell moves the
        /// playhead. Wheel scrolls the rows, Shift+wheel the frames. The band's top edge drags its height.
        /// Every edit goes KanimStudio.DopeApply: tracks -> Bake -> FitBounds -> the anim, and the tracks file.
        /// The keys shown are the bank's tracks losslessly reduced (KanimTracks.Reduced). Input is polled from Update
        /// (no new MonoBehaviour type); a new type, so the EnC watcher adds it live.
        /// </summary>
        internal static class Dope
        {
            private const float NameW = 160f, RowH = 16f, RulerH = 16f, CellW = 12f, GripH = 5f, DefaultH = 250f, MinH = 118f;
            private const int Subs = 10;

            private sealed class Row { public int Part, Sub, Element; public string Name, Id; }

            private sealed class Mark { public RectTransform Rt; public string Id; public int Sub, Frame; public float X; }

            private sealed class State
            {
                public RectTransform Root, Grip, Names, Ruler, Grid, List, Ticks, Keys, HeadRuler, HeadGrid;
                public float Height, Sx, Sy, DownH, DownY, DownX;
                public string Shown, Stamp, Why, Bank, Project;
                public KanimTracks.BankTracks T;
                public List<Row> Rows = new List<Row>();
                public List<Mark> Marks = new List<Mark>();
                public HashSet<string> Open = new HashSet<string>();
                public HashSet<(string id, int sub, int frame)> Sel = new HashSet<(string id, int sub, int frame)>();
                public int Mode, Delta, LastGo = -1, Poll;
            }

            private static State st;
            private static State S => st ?? (st = new State());

            public static bool HasSel => st != null && st.T != null && st.Sel.Count > 0;

            /// <summary>The tooltip of the key or row name under a resting pointer: grid cells and names are no Selectables, so Tips.Tick never asks them; this hands Tips.Hover
            /// the text instead (null when the pointer is off a key and off a name).</summary>
            private static void Hover(KanimStudioScreen screen, State s)
            {
                string text = null;
                Vector2 mouse = UnityEngine.Input.mousePosition;
                if (s.Mode == 0 && s.T != null && !UnityEngine.Input.GetMouseButton(0) && Over(mouse, s.Root, null))
                {
                    if (Graph.OverButton(mouse))
                        text = "Graph editor (Alt+G): shows the picked property row's value curve instead of the keys; drag a key's dot up or down to change its value. Click again for the keys";
                    else if (Graph.On && RectTransformUtility.RectangleContainsScreenPoint(s.Grid, mouse, null))
                        text = Graph.Tip(mouse);
                    else if (RectTransformUtility.RectangleContainsScreenPoint(s.Grid, mouse, null))
                    {
                        Vector2 p = At(s.Grid, mouse, s.Sx, s.Sy);
                        int r = Mathf.FloorToInt(p.y / RowH), f = Mathf.FloorToInt(p.x / CellW);
                        if (r >= 0 && r < s.Rows.Count && f >= 0 && f < s.T.Frames && KeysOf(s.T.Parts[s.Rows[r].Part], s.Rows[r].Sub).ContainsKey(f))
                            text = KeyTip(s, r, f);
                    }
                    else if (RectTransformUtility.RectangleContainsScreenPoint(s.Names, mouse, null))
                    {
                        Vector2 p = At(s.Names, mouse, 0f, s.Sy);
                        int r = Mathf.FloorToInt(p.y / RowH);
                        if (r >= 0 && r < s.Rows.Count) text = NameTip(s.Rows[r]);
                    }
                    else if (RectTransformUtility.RectangleContainsScreenPoint(s.Ruler, mouse, null))
                        text = "Frame ruler: click or drag to move the playhead (the red line) and show that frame on the canvas. Shift+drag marks a loop region (playback repeats only those frames); Animation > Clear Loop Region ends it";
                    else if (RectTransformUtility.RectangleContainsScreenPoint(s.Grip, mouse, null))
                        text = "Drag up or down to make the dope sheet taller or shorter";
                }
                Tips.Hover(screen, text);
            }

            private static string PartOf(State s, int r)
            {
                for (int i = r; i >= 0; i--) if (s.Rows[i].Sub < 0) return s.Rows[i].Name;
                return "part";
            }

            private static string Num(KanimTracks.Prop q, double v)
            {
                switch (q)
                {
                    case KanimTracks.Prop.Visible: return v != 0 ? "shown" : "hidden";
                    case KanimTracks.Prop.ImageFrame: return "picture " + v.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
                    case KanimTracks.Prop.ZOrder: return v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                    default: return v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                }
            }

            private static string KeyTip(State s, int r, int f)
            {
                Row row = s.Rows[r];
                KanimTracks.Part part = s.T.Parts[row.Part];
                string act = "\nClick selects it (Ctrl toggles, Shift adds; drag on an empty cell draws a box that selects), drag moves it by whole frames (it snaps to the playhead and loop region edges; hold Alt to stop that), Ctrl+C / Ctrl+V copy and paste at the playhead, Shift+Ctrl+D duplicates after it, Backspace deletes it, Ctrl+Z undoes.";
                if (row.Sub < 0)
                {
                    var on = new List<string>();
                    for (int sub = 0; sub < Subs; sub++)
                        if (KeysOf(part, sub).ContainsKey(f)) on.Add(SubName(sub));
                    return row.Name + ", frame " + f + ": keys on " + string.Join(", ", on)
                        + ". A key fixes a property's value on this frame; the frames between two keys are filled in. Open the triangle to see each property."
                        + act.Replace("it", "them");
                }
                var lines = new List<string>();
                foreach (KanimTracks.Prop q in SubProps(row.Sub))
                {
                    if (!part.Tracks.TryGetValue(q, out KanimTracks.Track tr)) continue;
                    int i = tr.Find(f);
                    if (i < 0) continue;
                    KanimTracks.Key k = tr.Keys[i];
                    string name = SubProps(row.Sub).Length > 1 ? q.ToString().Replace("Tint", "Tint ") + " " : "";
                    string how;
                    if (tr.Keys.Count == 1) how = "the only key: this value holds for the whole bank (it is never deleted)";
                    else if (i == tr.Keys.Count - 1) how = "the last key: the value holds to the end of the bank";
                    else
                    {
                        KanimTracks.Key n = tr.Keys[i + 1];
                        how = k.Interp == KanimTracks.Interp.Hold || KanimTracks.IsStep(q)
                            ? "Hold key (square): stays until frame " + n.Frame + ", then jumps to " + Num(q, n.Value)
                            : "Linear key (diamond): glides to " + Num(q, n.Value) + " at frame " + n.Frame;
                    }
                    lines.Add(name + Num(q, k.Value) + "; " + how);
                }
                return PartOf(s, r) + " " + SubName(row.Sub) + ", frame " + f + ": " + string.Join("\n", lines) + act;
            }

            private static string NameTip(Row row)
            {
                if (row.Sub < 0)
                    return row.Name + (row.Element < 0 ? " (not drawn on the held frame)" : "") + ": the triangle opens its property rows; clicking the name selects the layer. Diamonds on this row = any property keyed on that frame";
                switch (row.Sub)
                {
                    case 0: return "X: the part's left-right position";
                    case 1: return "Y: the part's up-down position";
                    case 2: return "Rotation: the part's turn";
                    case 3: return "Scale X: the part's width scale (1 = as drawn, negative = mirrored)";
                    case 4: return "Scale Y: the part's height scale (1 = as drawn, negative = flipped)";
                    case 5: return "Opacity: how see-through the part is";
                    case 6: return "Tint: the colour multiplied into the part (R, G, B)";
                    case 7: return "Image: which picture of the part's symbol is drawn (always Hold: it swaps, never blends)";
                    case 8: return "Draw order: which parts draw in front (always Hold)";
                    default: return "Visible: the part is shown or hidden (always Hold)";
                }
            }

            private static string SubName(int sub)
            {
                switch (sub)
                {
                    case 0: return "X"; case 1: return "Y"; case 2: return "Rotation"; case 3: return "Scale X"; case 4: return "Scale Y";
                    case 5: return "Opacity"; case 6: return "Tint"; case 7: return "Image"; case 8: return "Draw order"; default: return "Visible";
                }
            }

            private static KanimTracks.Prop[] SubProps(int sub)
            {
                switch (sub)
                {
                    case -1:
                        return new[] { KanimTracks.Prop.PosX, KanimTracks.Prop.PosY, KanimTracks.Prop.Rot, KanimTracks.Prop.ScaleX, KanimTracks.Prop.ScaleY, KanimTracks.Prop.Opacity,
                            KanimTracks.Prop.TintR, KanimTracks.Prop.TintG, KanimTracks.Prop.TintB, KanimTracks.Prop.ImageFrame, KanimTracks.Prop.ZOrder, KanimTracks.Prop.Visible };
                    case 0: return new[] { KanimTracks.Prop.PosX };
                    case 1: return new[] { KanimTracks.Prop.PosY };
                    case 2: return new[] { KanimTracks.Prop.Rot };
                    case 3: return new[] { KanimTracks.Prop.ScaleX };
                    case 4: return new[] { KanimTracks.Prop.ScaleY };
                    case 5: return new[] { KanimTracks.Prop.Opacity };
                    case 6: return new[] { KanimTracks.Prop.TintR, KanimTracks.Prop.TintG, KanimTracks.Prop.TintB };
                    case 7: return new[] { KanimTracks.Prop.ImageFrame };
                    case 8: return new[] { KanimTracks.Prop.ZOrder };
                    default: return new[] { KanimTracks.Prop.Visible };
                }
            }

            private static string Id(KanimTracks.Part p) => p.Symbol + ":" + p.Folder + ":" + p.Occurrence;

            /// <summary>The frames with a key on any of row <paramref name="sub"/>'s properties, and whether each is Hold only.</summary>
            private static SortedDictionary<int, bool> KeysOf(KanimTracks.Part p, int sub)
            {
                var at = new SortedDictionary<int, bool>();
                foreach (KanimTracks.Prop q in SubProps(sub))
                {
                    if (!p.Tracks.TryGetValue(q, out KanimTracks.Track tr)) continue;
                    foreach (KanimTracks.Key k in tr.Keys)
                    {
                        bool hold = k.Interp == KanimTracks.Interp.Hold;
                        at[k.Frame] = at.TryGetValue(k.Frame, out bool h) ? h && hold : hold;
                    }
                }
                return at;
            }

            // ------------------------------------------------------------ per frame

            public static void Tick(KanimStudioScreen screen)
            {
                State s = S;
                Transform body = screen.transform.Find("timeline/TIMELINE/body");
                if (body == null) return;
                var frames = body.Find("frames") as RectTransform;
                if (frames == null) return;
                if (s.Root == null || s.Root.parent != body) { Build(screen, body); s.Shown = null; s.Stamp = null; }
                if (frames.gameObject.activeSelf) frames.gameObject.SetActive(false);
                Transform bar = body.Find("frames-bar");
                if (bar != null && bar.gameObject.activeSelf) bar.gameObject.SetActive(false);
                float top = frames.offsetMax.y;
                if (!Mathf.Approximately(s.Root.offsetMax.y, top)) s.Root.offsetMax = new Vector2(s.Root.offsetMax.x, top);
                Band(screen, false);

                string bank = KanimStudio.PreviewBank;
                if (s.Stamp == null || bank != s.Bank || KanimStudio.Name != s.Project || ++s.Poll >= 15)
                {
                    s.Poll = 0;
                    string stamp = Stamp(bank);
                    if (stamp != s.Stamp || bank != s.Bank || KanimStudio.Name != s.Project)
                    {
                        if (KanimStudio.Name != s.Project) { s.Open.Clear(); s.Sel.Clear(); s.Sx = s.Sy = 0; }
                        if (bank != s.Bank) { s.Sel.Clear(); s.Sx = 0; }
                        s.Stamp = stamp; s.Bank = bank; s.Project = KanimStudio.Name;
                        s.Why = KanimStudio.DopeSource(bank, out s.T);
                        if (s.Why != null) s.T = null;
                        s.Shown = null;
                    }
                }
                string key = s.Stamp + "|" + Layers.Frame + "|" + Layers.Selected + "|" + MultiSel.Key() + "|" + string.Join(",", s.Open) + "|" + s.Sel.Count + "|" + string.Join(",", Layers.Hidden)
                    + "|" + string.Join(",", s.Sel.Select(x => x.id + x.sub + "@" + x.frame)) + "|" + Graph.Key();
                if (key != s.Shown) { s.Shown = key; Rebuild(); }

                Input(screen, s);
                Hover(screen, s);
                Scroll(s);
                Playhead(s);
                Graph.Tick(screen);
                More.Tick();
            }

            private static string Stamp(string bank)
            {
                string folder = KanimStudio.Folder, name = KanimStudio.Name;
                if (folder == null || name == null || !System.IO.Directory.Exists(folder)) return "none";
                var sb = new System.Text.StringBuilder(bank ?? "-");
                foreach (string f in System.IO.Directory.GetFiles(folder, "*_anim.bytes")) sb.Append('|').Append(System.IO.File.GetLastWriteTimeUtc(f).Ticks);
                if (KanimStudio.ModRoot != null)
                {
                    string tp = KanimStudio.TracksPath(KanimStudio.ModRoot, name);
                    if (System.IO.File.Exists(tp)) sb.Append("|t").Append(System.IO.File.GetLastWriteTimeUtc(tp).Ticks);
                }
                return sb.ToString();
            }

            /// <summary>The band's height: the timeline box and the columns and desk above it (the Shell lays them out at
            /// Sai.TimelineH, once). <paramref name="force"/> re-fits the view after a drag.</summary>
            private static void Band(KanimStudioScreen screen, bool force)
            {
                State s = S;
                if (s.Height <= 0f) s.Height = DefaultH;
                float y = Sai.StatusH + s.Height;
                var tl = screen.transform.Find("timeline") as RectTransform;
                if (tl == null || (Mathf.Approximately(tl.offsetMax.y, y) && !force)) return;
                tl.offsetMax = new Vector2(tl.offsetMax.x, y);
                foreach (string n in new[] { "colA", "colB" })
                    if (screen.transform.Find(n) is RectTransform c) c.offsetMin = new Vector2(c.offsetMin.x, y);
                if (screen.centre != null) screen.centre.offsetMin = new Vector2(screen.centre.offsetMin.x, y + 2f);
                screen.ApplyView();
            }

            // ------------------------------------------------------------ build

            private static RectTransform Content(Transform parent, string name)
            {
                RectTransform rt = Sai.Node(parent, name);
                rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0, 1);
                rt.sizeDelta = Vector2.zero;
                rt.anchoredPosition = Vector2.zero;
                return rt;
            }

            /// <summary>A plain image at (x, y) from its parent's top-left, y down; no raycast.</summary>
            private static RectTransform Px(Transform parent, string name, Color colour, float x, float y, float w, float h)
            {
                var go = new GameObject(name, typeof(RectTransform));
                go.layer = 5;
                var rt = (RectTransform)go.transform;
                rt.SetParent(parent, false);
                rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0, 1);
                rt.anchoredPosition = new Vector2(x, -y);
                rt.sizeDelta = new Vector2(w, h);
                Image im = go.AddComponent<Image>();
                im.color = colour;
                im.raycastTarget = false;
                return rt;
            }

            private static void Label(Transform parent, string text, float x, float y, float w, float h, float size, Color colour)
            {
                TextMeshProUGUI t = Text(parent, text, size, TextAlignmentOptions.MidlineLeft);
                t.color = colour;
                t.enableWordWrapping = false;
                t.overflowMode = TextOverflowModes.Ellipsis;
                var rt = t.rectTransform;
                rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0, 1);
                rt.anchoredPosition = new Vector2(x, -y);
                rt.sizeDelta = new Vector2(w, h);
            }

            private static void Build(KanimStudioScreen screen, Transform body)
            {
                State s = S;
                Transform old = body.Find("dope");
                if (old != null) Destroy(old.gameObject);
                s.Root = Box(body, "dope", Skin.Pane, Vector2.zero, Vector2.one, new Vector2(4, 2), new Vector2(-4, -60));
                RectTransform corner = Box(s.Root, "corner", Skin.Title, new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, -RulerH), new Vector2(NameW, 0));
                Label(corner, "Parts", 4, 0, NameW - 8, RulerH, 11, Skin.Faint);
                s.Names = Box(s.Root, "names", Skin.Face, Vector2.zero, new Vector2(0, 1), Vector2.zero, new Vector2(NameW, -RulerH));
                s.Names.gameObject.AddComponent<RectMask2D>();
                s.List = Content(s.Names, "list");
                Box(s.Root, "sep", Skin.Edge, Vector2.zero, new Vector2(0, 1), new Vector2(NameW, 0), new Vector2(NameW + 1, 0)).GetComponent<Image>().raycastTarget = false;
                s.Ruler = Box(s.Root, "ruler", Skin.Title, new Vector2(0, 1), Vector2.one, new Vector2(NameW + 1, -RulerH), Vector2.zero);
                s.Ruler.gameObject.AddComponent<RectMask2D>();
                s.Ticks = Content(s.Ruler, "ticks");
                s.Grid = Box(s.Root, "grid", Skin.Field, Vector2.zero, Vector2.one, new Vector2(NameW + 1, 0), new Vector2(0, -RulerH));
                s.Grid.gameObject.AddComponent<RectMask2D>();
                s.Keys = Content(s.Grid, "keys");
                var tl = screen.transform.Find("timeline");
                Transform og = tl.Find("dope-grip");
                if (og != null) Destroy(og.gameObject);
                s.Grip = Box(tl, "dope-grip", Skin.Edge, new Vector2(0, 1), Vector2.one, new Vector2(0, -GripH + 1), new Vector2(0, 1));
                Color gc = Skin.Edge; gc.a = 0.7f;
                s.Grip.GetComponent<Image>().color = gc;
                s.Marks.Clear();
                s.HeadRuler = s.HeadGrid = null;
                s.Mode = 0;
            }

            private static void Rebuild()
            {
                State s = S;
                foreach (RectTransform r in new[] { s.List, s.Ticks, s.Keys })
                    for (int i = r.childCount - 1; i >= 0; i--) { Transform c = r.GetChild(i); c.SetParent(null, false); Destroy(c.gameObject); }
                s.Marks.Clear();
                s.Rows.Clear();
                s.HeadRuler = s.HeadGrid = null;
                KanimStudio.PeekCache.Doc d = null;
                if (s.T == null || !KanimStudio.PeekCache.Get(out d))
                {
                    Label(s.List, s.Why ?? "no kanim", 4, 2, NameW - 8, RowH, 11, Skin.Faint);
                    return;
                }
                KanimTracks.BankTracks t = s.T;
                var names = new Dictionary<int, string>();
                foreach (KanimModel.HashName hn in d.Build.Hashes) names[hn.Hash] = hn.Name;
                foreach (KanimModel.HashName hn in d.Anim.Hashes) if (!names.ContainsKey(hn.Hash)) names[hn.Hash] = hn.Name;
                var index = new Dictionary<(int, int, int), int>();
                for (int i = 0; i < t.Parts.Count; i++) index[(t.Parts[i].Symbol, t.Parts[i].Folder, t.Parts[i].Occurrence)] = i;
                var used = new bool[t.Parts.Count];
                KanimModel.Bank b = d.Anim.Banks.FirstOrDefault(x => x.Name == s.Bank);
                void Add(int part, int element)
                {
                    KanimTracks.Part p = t.Parts[part];
                    string n = names.TryGetValue(p.Symbol, out string nm) ? nm : "0x" + p.Symbol.ToString("X8");
                    if (p.Occurrence > 0) n += " #" + (p.Occurrence + 1);
                    string id = Id(p);
                    s.Rows.Add(new Row { Part = part, Sub = -1, Element = element, Name = n, Id = id });
                    if (s.Open.Contains(id))
                        for (int k = 0; k < Subs; k++) s.Rows.Add(new Row { Part = part, Sub = k, Element = element, Name = SubName(k), Id = id });
                }
                if (b != null && b.Frames.Count > 0)
                {
                    KanimModel.Frame fr = b.Frames[Mathf.Clamp(Layers.Frame, 0, b.Frames.Count - 1)];
                    var seen = new Dictionary<(int, int), int>();
                    for (int i = 0; i < fr.Elements.Count; i++)
                    {
                        KanimModel.Element e = fr.Elements[i];
                        seen.TryGetValue((e.Symbol, e.Folder), out int n);
                        seen[(e.Symbol, e.Folder)] = n + 1;
                        if (index.TryGetValue((e.Symbol, e.Folder, n), out int pi) && !used[pi]) { used[pi] = true; Add(pi, i); }
                    }
                }
                for (int i = 0; i < t.Parts.Count; i++) if (!used[i]) Add(i, -1);

                float w = t.Frames * CellW, h = s.Rows.Count * RowH;
                s.Ticks.sizeDelta = new Vector2(w, RulerH);
                s.Keys.sizeDelta = new Vector2(w, h);
                s.List.sizeDelta = new Vector2(NameW, h);
                Color line = Skin.Edge, line5 = Skin.Faint;
                line.a = 0.45f; line5.a = 0.6f;
                for (int f = 0; f < t.Frames; f++)
                {
                    bool five = (f + 1) % 5 == 0;
                    Px(s.Ticks, "t", five ? line5 : line, f * CellW, five ? RulerH - 7 : RulerH - 4, 1, five ? 7 : 4);
                    if (f == 0 || five) Label(s.Ticks, (f + 1).ToString(), f * CellW + 2, 0, 30, RulerH - 4, 9, Skin.Faint);
                }
                List<int> ms = MultiSel.Ats();
                for (int r = 0; r < s.Rows.Count; r++)
                {
                    Row row = s.Rows[r];
                    bool lit = row.Element >= 0 && (row.Element == Layers.Selected || ms.Contains(row.Element));
                    Color bg = lit ? Skin.Sel : row.Sub < 0 ? Skin.Pane : Skin.Field;
                    if (Graph.IsPick(row.Id, row.Sub)) bg = Skin.Bar;
                    Px(s.List, "row", bg, 0, r * RowH, NameW, RowH - 1);
                    Color stripe = lit ? Skin.Sel : row.Sub < 0 ? Skin.Title : Skin.Field;
                    stripe.a = row.Sub < 0 || lit ? 0.55f : 0f;
                    if (stripe.a > 0) Px(s.Keys, "row", stripe, 0, r * RowH, w, RowH);
                    Px(s.Keys, "rule", line, 0, r * RowH + RowH - 1, w, 1);
                    KanimTracks.Part p = t.Parts[row.Part];
                    string symName = row.Sub < 0 ? row.Name : null;
                    bool hidden = symName != null && Layers.Hidden.Contains(symName.Split(' ')[0]);
                    Color ink = row.Element < 0 || hidden ? Skin.Faint : Skin.Ink;
                    if (row.Sub < 0)
                    {
                        RectTransform ic = Px(s.List, "tri", new Color(0, 0, 0, 0), 2, r * RowH + 2, 12, 12);
                        var ri = Sai.Node(ic, "i").gameObject.AddComponent<RawImage>();
                        Fill((RectTransform)ri.transform, 0, 0, 0, 0);
                        ri.texture = Icons.Get(s.Open.Contains(row.Id) ? "setopen" : "setshut");
                        ri.raycastTarget = false;
                        Label(s.List, row.Name, 16, r * RowH, NameW - 20, RowH, 11, ink);
                    }
                    else Label(s.List, row.Name, 28, r * RowH, NameW - 32, RowH, 10, ink);
                    foreach (KeyValuePair<int, bool> k in KeysOf(p, row.Sub))
                    {
                        if (k.Key < 0 || k.Key >= t.Frames) continue;
                        bool sel = Selected(s, row, k.Key);
                        Color c = sel ? Skin.SelEdge : row.Sub < 0 ? Skin.Faint : Skin.Shadow;
                        float side = k.Value ? 7f : 8f;
                        RectTransform m = Px(s.Keys, "key", c, k.Key * CellW + CellW / 2f, r * RowH + RowH / 2f, side, side);
                        m.pivot = new Vector2(0.5f, 0.5f);
                        m.anchoredPosition = new Vector2(k.Key * CellW + CellW / 2f, -(r * RowH + RowH / 2f));
                        if (!k.Value) m.localRotation = Quaternion.Euler(0, 0, 45f);
                        s.Marks.Add(new Mark { Rt = m, Id = row.Id, Sub = row.Sub, Frame = k.Key, X = m.anchoredPosition.x });
                    }
                }
                var red = new Color(0.86f, 0.16f, 0.16f, 1f);
                s.HeadRuler = Px(s.Ticks, "playhead", red, 0, 0, 2, RulerH);
                s.HeadGrid = Px(s.Keys, "playhead", red, 0, 0, 1, Mathf.Max(h, 1));
                More.Draw(h);
            }

            /// <summary>A key is drawn selected when its own (row, frame) is, or the part row's summary at that frame is.</summary>
            private static bool Selected(State s, Row row, int frame) =>
                s.Sel.Contains((row.Id, row.Sub, frame)) || (row.Sub >= 0 && s.Sel.Contains((row.Id, -1, frame)));

            // ------------------------------------------------------------ input

            /// <summary>True when the mouse is over <paramref name="a"/> or <paramref name="b"/> and no other UI (a popup, a
            /// menu) is on top there.</summary>
            private static bool Over(Vector2 mouse, RectTransform a, RectTransform b)
            {
                bool In(RectTransform r) => r != null && r.gameObject.activeInHierarchy && RectTransformUtility.RectangleContainsScreenPoint(r, mouse, null);
                if (!In(a) && !In(b)) return false;
                UnityEngine.EventSystems.EventSystem es = UnityEngine.EventSystems.EventSystem.current;
                if (es == null) return true;
                var hits = new List<RaycastResult>();
                es.RaycastAll(new PointerEventData(es) { position = mouse }, hits);
                if (hits.Count == 0) return false;
                Transform top = hits[0].gameObject.transform;
                return (a != null && top.IsChildOf(a)) || (b != null && top.IsChildOf(b));
            }

            /// <summary>The mouse in <paramref name="r"/>'s scrolled content: x right and y down from its top-left.</summary>
            private static Vector2 At(RectTransform r, Vector2 mouse, float sx, float sy)
            {
                RectTransformUtility.ScreenPointToLocalPointInRectangle(r, mouse, null, out Vector2 lp);
                return new Vector2(lp.x - r.rect.xMin + sx, r.rect.yMax - lp.y + sy);
            }

            private static void Input(KanimStudioScreen screen, State s)
            {
                Vector2 mouse = UnityEngine.Input.mousePosition;
                bool shift = UnityEngine.Input.GetKey(KeyCode.LeftShift) || UnityEngine.Input.GetKey(KeyCode.RightShift);
                bool ctrl = UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl);
                float wheel = UnityEngine.Input.mouseScrollDelta.y;
                if (wheel != 0f && s.Mode == 0 && Over(mouse, s.Root, null))
                {
                    if (shift) s.Sx -= wheel * CellW * 3f; else s.Sy -= wheel * RowH * 2f;
                }
                if (s.Mode == 0)
                {
                    if (!UnityEngine.Input.GetMouseButtonDown(0) || !Over(mouse, s.Root, s.Grip)) return;
                    if (RectTransformUtility.RectangleContainsScreenPoint(s.Grip, mouse, null))
                    {
                        s.Mode = 3; s.DownY = mouse.y; s.DownH = s.Height;
                        return;
                    }
                    if (s.T == null) return;
                    if (RectTransformUtility.RectangleContainsScreenPoint(s.Ruler, mouse, null))
                    {
                        if (shift) { More.RegionDown(mouse); return; }
                        s.Mode = 1; s.LastGo = -1;
                        Scrub(screen, s, mouse);
                        return;
                    }
                    if (RectTransformUtility.RectangleContainsScreenPoint(s.Names, mouse, null))
                    {
                        Vector2 p = At(s.Names, mouse, 0f, s.Sy);
                        int r = Mathf.FloorToInt(p.y / RowH);
                        if (r < 0 || r >= s.Rows.Count) return;
                        Row row = s.Rows[r];
                        Graph.Pick(row.Id, row.Sub);
                        if (row.Sub < 0 && p.x < 16f)
                        {
                            if (!s.Open.Remove(row.Id)) s.Open.Add(row.Id);
                            s.Shown = null;
                        }
                        else if (row.Element >= 0)
                        {
                            Layers.Selected = row.Element;
                            MultiSel.Clear();
                            screen.Refresh();
                        }
                        return;
                    }
                    if (RectTransformUtility.RectangleContainsScreenPoint(s.Grid, mouse, null))
                    {
                        if (Graph.On) { Graph.Down(screen, mouse); return; }
                        Vector2 p = At(s.Grid, mouse, s.Sx, s.Sy);
                        int r = Mathf.FloorToInt(p.y / RowH), f = Mathf.FloorToInt(p.x / CellW);
                        bool onKey = r >= 0 && r < s.Rows.Count && f >= 0 && f < s.T.Frames && KeysOf(s.T.Parts[s.Rows[r].Part], s.Rows[r].Sub).ContainsKey(f);
                        if (onKey)
                        {
                            var item = (s.Rows[r].Id, s.Rows[r].Sub, f);
                            Graph.Pick(s.Rows[r].Id, s.Rows[r].Sub);
                            if (ctrl) { if (!s.Sel.Remove(item)) s.Sel.Add(item); }
                            else if (shift) s.Sel.Add(item);
                            else if (!s.Sel.Contains(item)) { s.Sel.Clear(); s.Sel.Add(item); }
                            s.Shown = null;
                            if (s.Sel.Contains(item)) { s.Mode = 2; s.DownX = p.x; s.Delta = 0; }
                            return;
                        }
                        More.BoxDown(p, ctrl, shift);
                    }
                    return;
                }
                if (UnityEngine.Input.GetMouseButton(0))
                {
                    if (s.Mode == 1) Scrub(screen, s, mouse);
                    else if (s.Mode == 2)
                    {
                        int d = More.Snap((At(s.Grid, mouse, s.Sx, s.Sy).x - s.DownX) / CellW, UnityEngine.Input.GetKey(KeyCode.LeftAlt) || UnityEngine.Input.GetKey(KeyCode.RightAlt));
                        if (d != s.Delta)
                        {
                            s.Delta = d;
                            foreach (Mark m in s.Marks)
                                if (s.Sel.Contains((m.Id, m.Sub, m.Frame)) || (m.Sub >= 0 && s.Sel.Contains((m.Id, -1, m.Frame))))
                                    m.Rt.anchoredPosition = new Vector2(m.X + d * CellW, m.Rt.anchoredPosition.y);
                        }
                    }
                    else if (s.Mode == 3)
                    {
                        float scale = Mathf.Max(0.01f, s.Root.lossyScale.y);
                        float h = Mathf.Clamp(s.DownH + (mouse.y - s.DownY) / scale, MinH, Mathf.Max(MinH, Screen.height / scale * 0.75f));
                        if (!Mathf.Approximately(h, s.Height)) { s.Height = h; Band(screen, false); }
                    }
                    else if (s.Mode == 4) More.BoxDrag(At(s.Grid, mouse, s.Sx, s.Sy));
                    else if (s.Mode == 5) More.RegionDrag(mouse);
                    return;
                }
                int mode = s.Mode, delta = s.Delta;
                s.Mode = 0; s.Delta = 0;
                if (mode == 2 && delta != 0) Move(screen, delta);
                else if (mode == 2) s.Shown = null;
                if (mode == 3) LiveLog.Write($"studio dope: band height {s.Height:0}");
                if (mode == 4) More.BoxUp(screen, mouse);
                if (mode == 5) More.RegionUp();
            }

            private static void Scrub(KanimStudioScreen screen, State s, Vector2 mouse)
            {
                int f = Mathf.Clamp(Mathf.FloorToInt(At(s.Grid, mouse, s.Sx, 0f).x / CellW), 0, Math.Max(0, s.T.Frames - 1));
                if (f == s.LastGo) return;
                s.LastGo = f;
                KBatchedAnimController c = KanimStudio.Preview;
                if (c == null || c.CurrentAnim == null) return;
                if (!KanimScrub.Holds(c)) KanimScrub.Hold(c);
                KanimScrub.SetFrame(Math.Min(f, c.CurrentAnim.numFrames - 1));
                Layers.Frame = Math.Max(0, KanimScrub.Frame);
                screen.Refresh();
            }

            private static void Scroll(State s)
            {
                if (s.T == null) return;
                float maxX = Mathf.Max(0f, s.T.Frames * CellW - s.Grid.rect.width), maxY = Mathf.Max(0f, s.Rows.Count * RowH - s.Grid.rect.height);
                s.Sx = Mathf.Clamp(s.Sx, 0f, maxX); s.Sy = Mathf.Clamp(s.Sy, 0f, maxY);
                s.Keys.anchoredPosition = new Vector2(-s.Sx, s.Sy);
                s.Ticks.anchoredPosition = new Vector2(-s.Sx, 0f);
                s.List.anchoredPosition = new Vector2(0f, s.Sy);
            }

            private static void Playhead(State s)
            {
                if (s.HeadGrid == null || s.T == null) return;
                KBatchedAnimController c = KanimStudio.Preview;
                int f = c != null && KanimScrub.Holds(c) ? KanimScrub.Frame
                    : c != null && c.CurrentAnim != null && KanimStudio.PreviewBank == s.Bank ? c.GetCurrentFrameIndex() - c.CurrentAnim.firstFrameIdx : -1;
                bool on = f >= 0 && f < s.T.Frames;
                if (s.HeadGrid.gameObject.activeSelf != on) { s.HeadGrid.gameObject.SetActive(on); s.HeadRuler.gameObject.SetActive(on); }
                if (!on) return;
                float x = f * CellW + CellW / 2f;
                s.HeadGrid.anchoredPosition = new Vector2(x - 0.5f, 0f);
                s.HeadRuler.anchoredPosition = new Vector2(x - 1f, 0f);
            }

            // ------------------------------------------------------------ edits

            /// <summary>The concrete keys under the selection: a summary item = every shown property's key of that part
            /// at that frame.</summary>
            private static List<(KanimTracks.Part p, KanimTracks.Prop q, int frame)> Concrete(State s)
            {
                var byId = s.T.Parts.ToDictionary(Id);
                var keys = new HashSet<(KanimTracks.Part, KanimTracks.Prop, int)>();
                foreach ((string id, int sub, int frame) in s.Sel)
                {
                    if (!byId.TryGetValue(id, out KanimTracks.Part p)) continue;
                    foreach (KanimTracks.Prop q in SubProps(sub))
                        if (p.Tracks.TryGetValue(q, out KanimTracks.Track tr) && tr.Find(frame) >= 0) keys.Add((p, q, frame));
                }
                return keys.ToList();
            }

            private static void Move(KanimStudioScreen screen, int delta)
            {
                State s = S;
                if (s.T == null) return;
                var keys = Concrete(s);
                int last = s.T.Frames - 1;
                foreach (var g in keys.GroupBy(k => (k.p, k.q)))
                {
                    KanimTracks.Track tr = g.Key.p.Tracks[g.Key.q];
                    var frames = new HashSet<int>(g.Select(k => k.frame));
                    List<KanimTracks.Key> moved = tr.Keys.Where(k => frames.Contains(k.Frame)).ToList();
                    tr.Keys.RemoveAll(k => frames.Contains(k.Frame));
                    foreach (KanimTracks.Key k0 in delta > 0 ? moved.OrderBy(k => k.Frame) : moved.OrderByDescending(k => k.Frame))
                    {
                        KanimTracks.Key k = k0;
                        k.Frame = Mathf.Clamp(k.Frame + delta, 0, last);
                        int i = tr.Find(k.Frame);
                        if (i >= 0) tr.Keys[i] = k; else tr.Keys.Insert(~i, k);
                    }
                }
                var sel = new HashSet<(string id, int sub, int frame)>(s.Sel.Select(x => (x.id, x.sub, Mathf.Clamp(x.frame + delta, 0, last))));
                string r = KanimStudio.DopeApply(s.Bank, s.T, $"dope: {keys.Count} key(s) moved {delta:+0;-0} frame(s)");
                LiveLog.Write("studio dope: move " + delta + ": " + (r ?? "ok"));
                s.Sel = r == null ? sel : s.Sel;
                s.Stamp = null; s.Shown = null;
                screen.Refresh();
            }

            /// <summary>Animation > Delete Keys (Backspace): the selected keys go; a track's last key stays (with no key a
            /// property falls back to the import's first pose, and a part with no Visible key would vanish).</summary>
            public static void DeleteSel(KanimStudioScreen screen)
            {
                State s = S;
                if (!HasSel) return;
                var keys = Concrete(s);
                int gone = 0, kept = 0;
                foreach (var g in keys.GroupBy(k => (k.p, k.q)))
                {
                    KanimTracks.Track tr = g.Key.p.Tracks[g.Key.q];
                    foreach (var k in g.OrderBy(k => k.frame))
                    {
                        int i = tr.Find(k.frame);
                        if (i < 0) continue;
                        if (tr.Keys.Count <= 1) { kept++; continue; }
                        tr.Keys.RemoveAt(i); gone++;
                    }
                }
                string r = gone == 0 ? null : KanimStudio.DopeApply(s.Bank, s.T, $"dope: {gone} key(s) deleted" + (kept > 0 ? $", {kept} last key(s) kept" : ""));
                LiveLog.Write($"studio dope: delete {gone} kept {kept}: " + (r ?? "ok"));
                if (r == null) s.Sel.Clear();
                s.Stamp = null; s.Shown = null;
                screen.Refresh();
            }

            /// <summary>
            /// The Graph button or Alt+G swaps the timeline key grid for the selected property's value curves.
            /// Tint shows separate R, G and B curves. Frames share the timeline ruler and horizontal scroll;
            /// values run bottom to top and fit the curve. Drag a key vertically to change its value; Shift gives
            /// fine control, step properties round to integers and Visible to 0 or 1. Releasing commits one
            /// DopeApply undo step. Clicking outside a dot moves the playhead. No field initializers are used,
            /// so the edit-and-continue watcher can add this nested type while the game runs.
            /// </summary>
            internal static class Graph
            {
                public static bool On;
                private static string pickId, shown;
                private static int pickSub;
                private static bool picked, failed, dragging;
                private static RectTransform root, content, fixedRt, btn, head, dragRt;
                private static Image btnImg;
                private static List<(KanimTracks.Prop q, int frame, Vector2 at, RectTransform rt)> dots;
                private static double lo, hi, dragV0, dragV;
                private static float height, downY;
                private static KanimTracks.Part dragPart;
                private static KanimTracks.Prop dragQ;
                private static int dragFrame;

                private const float Pad = 12f, Hit = 7f, BtnW = 44f;

                public static void Toggle(KanimStudioScreen screen)
                {
                    On = !On;
                    failed = false; shown = null; dragging = false;
                    screen.Refresh();
                    if (st != null) st.Shown = null;
                    KanimStudio.Last = !On ? "graph editor off (keys shown)"
                        : picked ? "graph editor on: drag a dot up or down to change that key's value"
                        : "graph editor on: click a property row's name (open a part's triangle, then X, Y, Rotation...) to see its curve";
                }

                /// <summary>The property row whose curves the graph shows (a name or key click on a property row).</summary>
                public static void Pick(string id, int sub)
                {
                    if (sub < 0) return;
                    if (picked && id == pickId && sub == pickSub) return;
                    pickId = id; pickSub = sub; picked = true; shown = null;
                }

                public static bool IsPick(string id, int sub) => On && picked && sub == pickSub && id == pickId;

                public static string Key() => On ? "g" + (picked ? pickId + "/" + pickSub : "") : "";

                public static bool OverButton(Vector2 mouse) =>
                    btn != null && btn.gameObject.activeInHierarchy && RectTransformUtility.RectangleContainsScreenPoint(btn, mouse, null);

                private static KanimTracks.Part Picked(State s)
                {
                    if (!picked || s.T == null) return null;
                    foreach (KanimTracks.Part p in s.T.Parts) if (Id(p) == pickId) return p;
                    return null;
                }

                private static string Title(State s)
                {
                    foreach (Row r in s.Rows) if (r.Sub < 0 && r.Id == pickId) return r.Name + " " + SubName(pickSub);
                    return SubName(pickSub);
                }

                public static void Tick(KanimStudioScreen screen)
                {
                    State s = S;
                    try
                    {
                        Button(s);
                        Vector2 mouse = UnityEngine.Input.mousePosition;
                        if (UnityEngine.Input.GetMouseButtonDown(0) && s.Mode == 0 && !dragging && OverButton(mouse) && Over(mouse, s.Root, null)) Toggle(screen);
                        if (btnImg != null) btnImg.color = On ? Skin.SelEdge : Skin.Bar;
                        if (!On || s.T == null || s.Grid == null)
                        {
                            dragging = false;
                            if (root != null && root.gameObject.activeSelf) root.gameObject.SetActive(false);
                            return;
                        }
                        if (root == null || root.parent != s.Grid) Make(s);
                        if (!root.gameObject.activeSelf) root.gameObject.SetActive(true);
                        if (root.GetSiblingIndex() != s.Grid.childCount - 1) root.SetAsLastSibling();
                        if (dragging) Drag(screen, s);
                        string key = s.Shown + "|" + s.Grid.rect.height.ToString("0") + "|" + s.Grid.rect.width.ToString("0") + "|" + Theme.Current;
                        if (!dragging && key != shown) { shown = key; Draw(s); }
                        content.anchoredPosition = new Vector2(-s.Sx, 0f);
                        if (head != null && s.HeadGrid != null)
                        {
                            bool a = s.HeadGrid.gameObject.activeSelf;
                            if (head.gameObject.activeSelf != a) head.gameObject.SetActive(a);
                            head.anchoredPosition = new Vector2(s.HeadGrid.anchoredPosition.x, 0f);
                        }
                    }
                    catch (Exception e)
                    {
                        dragging = false;
                        if (!failed) { failed = true; LiveLog.Write("studio graph: " + e); }
                    }
                }

                /// <summary>The first header button (a small one in the Parts cell) gave way to Graph on the timeline's transport
                /// row, beside Key / Bake / Auto Key.</summary>
                private static void Button(State s)
                {
                    if (btn != null) { Destroy(btn.gameObject); btn = null; btnImg = null; }
                }

                private static void Make(State s)
                {
                    Transform old = s.Grid.Find("graph");
                    if (old != null) Destroy(old.gameObject);
                    root = Box(s.Grid, "graph", Skin.Field, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                    root.GetComponent<Image>().raycastTarget = false;
                    content = Content(root, "curves");
                    fixedRt = Content(root, "labels");
                    head = null; dots = null; shown = null;
                }

                private static float Y(double v) => Pad + (float)((hi - v) / (hi - lo)) * Mathf.Max(1f, height - 2f * Pad);

                private static float X(int f) => f * CellW + CellW / 2f;

                private static void Seg(Transform parent, Color c, Vector2 a, Vector2 b, float thick)
                {
                    var d = new Vector2(b.x - a.x, -(b.y - a.y));
                    float len = d.magnitude;
                    if (len < 0.01f) return;
                    RectTransform r = Px(parent, "seg", c, a.x, a.y, len + thick * 0.5f, thick);
                    r.pivot = new Vector2(0f, 0.5f);
                    r.anchoredPosition = new Vector2(a.x, -a.y);
                    r.localEulerAngles = new Vector3(0f, 0f, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
                }

                private static Color Ink(KanimTracks.Prop q)
                {
                    switch (q)
                    {
                        case KanimTracks.Prop.TintR: return new Color(0.86f, 0.22f, 0.22f, 1f);
                        case KanimTracks.Prop.TintG: return new Color(0.2f, 0.66f, 0.28f, 1f);
                        case KanimTracks.Prop.TintB: return new Color(0.27f, 0.42f, 0.95f, 1f);
                        default: return new Color(0.93f, 0.52f, 0.1f, 1f);
                    }
                }

                private static void Draw(State s)
                {
                    foreach (RectTransform r in new[] { content, fixedRt })
                        for (int i = r.childCount - 1; i >= 0; i--) { Transform c = r.GetChild(i); c.SetParent(null, false); Destroy(c.gameObject); }
                    if (dots == null) dots = new List<(KanimTracks.Prop q, int frame, Vector2 at, RectTransform rt)>();
                    dots.Clear();
                    head = null;
                    root.GetComponent<Image>().color = Skin.Field;
                    height = s.Grid.rect.height;
                    int frames = s.T.Frames;
                    float w = frames * CellW;
                    content.sizeDelta = new Vector2(w, height);
                    fixedRt.sizeDelta = new Vector2(s.Grid.rect.width, height);
                    var red = new Color(0.86f, 0.16f, 0.16f, 1f);
                    KanimTracks.Part p = Picked(s);
                    if (p == null)
                    {
                        Label(fixedRt, picked ? "The picked property's part is not in this bank. Click a property row's name to pick another."
                            : "Graph editor: click a property row's name (open a part's triangle, then X, Y, Rotation...) to see its curve here. The Graph button returns to the keys.",
                            6, 4, Mathf.Max(200f, s.Grid.rect.width - 12f), RowH, 11, Skin.Faint);
                        head = Px(content, "playhead", red, 0, 0, 1, Mathf.Max(height, 1));
                        return;
                    }
                    KanimTracks.Prop[] qs = SubProps(pickSub);
                    lo = double.MaxValue; hi = double.MinValue;
                    foreach (KanimTracks.Prop q in qs)
                    {
                        for (int f = 0; f < frames; f++) { double v = p.Value(q, f); if (v < lo) lo = v; if (v > hi) hi = v; }
                        if (p.Tracks.TryGetValue(q, out KanimTracks.Track tk))
                            foreach (KanimTracks.Key k in tk.Keys) { if (k.Value < lo) lo = k.Value; if (k.Value > hi) hi = k.Value; }
                    }
                    if (lo > hi) { lo = 0; hi = 1; }
                    if (hi - lo < 1e-6) { double m = Math.Abs(lo) > 1e-6 ? Math.Abs(lo) * 0.25 : 1.0; lo -= m; hi += m; }
                    else { double m = (hi - lo) * 0.08; lo -= m; hi += m; }

                    Color line = Skin.Edge, line5 = Skin.Faint;
                    line.a = 0.45f; line5.a = 0.35f;
                    for (int f = 4; f < frames; f += 5) Px(content, "v", line5, X(f), 0, 1, height);
                    KanimTracks.Prop q0 = qs[0];
                    for (int g = 0; g <= 4; g++)
                    {
                        float y = Pad + g * 0.25f * (height - 2f * Pad);
                        double v = hi - (hi - lo) * g * 0.25;
                        Px(content, "h", line, 0, y, w, 1);
                        Label(fixedRt, Num(q0, v), 3, y - 11f, 70, 11, 9, Skin.Faint);
                    }
                    Label(fixedRt, Title(s) + (qs.Length > 1 ? " (R, G, B)" : ""), 76, 1, 260, 12, 10, Skin.Faint);

                    foreach (KanimTracks.Prop q in qs)
                    {
                        Color c = Ink(q);
                        bool step = KanimTracks.IsStep(q);
                        if (!p.Tracks.TryGetValue(q, out KanimTracks.Track tr) || tr.Keys.Count == 0)
                        {
                            float yb = Y(p.Value(q, 0));
                            Seg(content, c, new Vector2(X(0), yb), new Vector2(X(frames - 1), yb), 2f);
                            continue;
                        }
                        List<KanimTracks.Key> ks = tr.Keys;
                        Seg(content, c, new Vector2(X(0), Y(ks[0].Value)), new Vector2(X(ks[0].Frame), Y(ks[0].Value)), 2f);
                        Seg(content, c, new Vector2(X(ks[ks.Count - 1].Frame), Y(ks[ks.Count - 1].Value)), new Vector2(X(frames - 1), Y(ks[ks.Count - 1].Value)), 2f);
                        for (int i = 0; i + 1 < ks.Count; i++)
                        {
                            KanimTracks.Key a = ks[i], b = ks[i + 1];
                            if (step || a.Interp == KanimTracks.Interp.Hold)
                            {
                                Seg(content, c, new Vector2(X(a.Frame), Y(a.Value)), new Vector2(X(b.Frame), Y(a.Value)), 2f);
                                Seg(content, c, new Vector2(X(b.Frame), Y(a.Value)), new Vector2(X(b.Frame), Y(b.Value)), 1f);
                            }
                            else if (a.Interp == KanimTracks.Interp.Linear)
                                Seg(content, c, new Vector2(X(a.Frame), Y(a.Value)), new Vector2(X(b.Frame), Y(b.Value)), 2f);
                            else
                            {
                                int n = Mathf.Clamp((b.Frame - a.Frame) * 3, 4, 48);
                                var prev = new Vector2(X(a.Frame), Y(a.Value));
                                for (int j = 1; j <= n; j++)
                                {
                                    double fr = a.Frame + (b.Frame - a.Frame) * (double)j / n;
                                    var at = new Vector2((float)fr * CellW + CellW / 2f, Y(tr.Eval(fr)));
                                    Seg(content, c, prev, at, 2f);
                                    prev = at;
                                }
                            }
                        }
                        foreach (KanimTracks.Key k in ks)
                        {
                            if (k.Frame < 0 || k.Frame >= frames) continue;
                            bool sel = s.Sel.Contains((pickId, pickSub, k.Frame)) || s.Sel.Contains((pickId, -1, k.Frame));
                            bool hold = step || k.Interp == KanimTracks.Interp.Hold;
                            var at = new Vector2(X(k.Frame), Y(k.Value));
                            float side = hold ? 8f : 7f;
                            RectTransform m = Px(content, "key", sel ? Skin.SelEdge : c, at.x, at.y, side, side);
                            m.pivot = new Vector2(0.5f, 0.5f);
                            m.anchoredPosition = new Vector2(at.x, -at.y);
                            if (!hold) m.localRotation = Quaternion.Euler(0, 0, 45f);
                            dots.Add((q, k.Frame, at, m));
                        }
                    }
                    head = Px(content, "playhead", red, 0, 0, 1, Mathf.Max(height, 1));
                }

                /// <summary>The mouse in the curves' content: x right and y down from its top-left (frame 0, the top value).</summary>
                private static Vector2 Local(Vector2 mouse)
                {
                    RectTransformUtility.ScreenPointToLocalPointInRectangle(content, mouse, null, out Vector2 lp);
                    return new Vector2(lp.x, -lp.y);
                }

                private static int DotAt(Vector2 mouse)
                {
                    if (dots == null || content == null) return -1;
                    Vector2 p = Local(mouse);
                    int best = -1;
                    float bd = Hit * Hit;
                    for (int i = 0; i < dots.Count; i++)
                    {
                        float d = (dots[i].at - p).sqrMagnitude;
                        if (d <= bd) { bd = d; best = i; }
                    }
                    return best;
                }

                /// <summary>A press on the grid while the graph shows (from Dope.Input): on a dot = start a value drag,
                /// else the playhead (the dope's ruler scrub, mode 1).</summary>
                public static void Down(KanimStudioScreen screen, Vector2 mouse)
                {
                    State s = S;
                    int i = DotAt(mouse);
                    KanimTracks.Part part = i >= 0 ? Picked(s) : null;
                    if (part != null && part.Tracks.TryGetValue(dots[i].q, out KanimTracks.Track tr) && tr.Find(dots[i].frame) >= 0)
                    {
                        dragging = true;
                        dragPart = part; dragQ = dots[i].q; dragFrame = dots[i].frame; dragRt = dots[i].rt;
                        dragV0 = dragV = tr.Keys[tr.Find(dragFrame)].Value;
                        downY = Local(mouse).y;
                        s.Sel.Clear(); s.Sel.Add((pickId, pickSub, dragFrame));
                        if (dragRt != null) dragRt.GetComponent<Image>().color = Skin.SelEdge;
                        return;
                    }
                    s.Mode = 1; s.LastGo = -1;
                    Scrub(screen, s, mouse);
                }

                private static void Drag(KanimStudioScreen screen, State s)
                {
                    bool shift = UnityEngine.Input.GetKey(KeyCode.LeftShift) || UnityEngine.Input.GetKey(KeyCode.RightShift);
                    if (UnityEngine.Input.GetMouseButton(0))
                    {
                        double per = (hi - lo) / Mathf.Max(1f, height - 2f * Pad);
                        double v = dragV0 + (downY - Local(UnityEngine.Input.mousePosition).y) * per * (shift ? 0.1 : 1.0);
                        if (dragQ == KanimTracks.Prop.Visible) v = v >= 0.5 ? 1 : 0;
                        else if (KanimTracks.IsStep(dragQ)) v = Math.Round(v);
                        else v = Math.Round(v, 3);
                        if (v != dragV)
                        {
                            dragV = v;
                            if (dragRt != null) dragRt.anchoredPosition = new Vector2(dragRt.anchoredPosition.x, -Y(v));
                            KanimStudio.Last = $"graph: {SubName(pickSub)} key at frame {dragFrame + 1}: {Num(dragQ, dragV0)} -> {Num(dragQ, v)} (release to apply, Shift = fine)";
                        }
                        return;
                    }
                    dragging = false;
                    shown = null;
                    if (dragV == dragV0 || dragPart == null || !dragPart.Tracks.TryGetValue(dragQ, out KanimTracks.Track tr)) { s.Shown = null; return; }
                    int i = tr.Find(dragFrame);
                    if (i < 0) { s.Shown = null; return; }
                    KanimTracks.Key k = tr.Keys[i];
                    k.Value = dragV;
                    tr.Keys[i] = k;
                    string what = $"graph: {Title(s)}{(dragQ != SubProps(pickSub)[0] || SubProps(pickSub).Length > 1 ? " " + dragQ : "")} key at frame {dragFrame + 1} {Num(dragQ, dragV0)} -> {Num(dragQ, dragV)}";
                    string r = KanimStudio.DopeApply(s.Bank, s.T, what);
                    LiveLog.Write("studio " + what + ": " + (r ?? "ok"));
                    if (r != null) KanimStudio.Last = "graph: " + r;
                    s.Stamp = null; s.Shown = null;
                    screen.Refresh();
                }

                public static string Tip(Vector2 mouse)
                {
                    State s = S;
                    KanimTracks.Part p = Picked(s);
                    if (p == null)
                        return "Graph editor: click a property row's name (open a part's triangle, then X, Y, Rotation...) to see its curve. The Graph button beside Key and Bake (Alt+G) returns to the keys";
                    int i = DotAt(mouse);
                    if (i >= 0)
                    {
                        KanimTracks.Prop q = dots[i].q;
                        double v = p.Tracks.TryGetValue(q, out KanimTracks.Track tr) && tr.Find(dots[i].frame) >= 0 ? tr.Keys[tr.Find(dots[i].frame)].Value : double.NaN;
                        return Title(s) + (SubProps(pickSub).Length > 1 ? " " + q : "") + ", key at frame " + (dots[i].frame + 1) + ": " + Num(q, v)
                            + ".\nDrag up or down to change its value (Shift = fine; release = one undo step, Ctrl+Z undoes). Frames are moved in the key view.";
                    }
                    return Title(s) + ": the value (bottom to top) over the frames. Drag a key's dot up or down to change it; click elsewhere to move the playhead. The Graph button (Alt+G) returns to the keys";
                }
            }

            /// <summary>Dope-sheet editing, all through the Keys table and DopeApply, so every edit is one undo step:
            /// a drag on an empty grid cell draws a box that selects the keys in it (Ctrl toggles, Shift adds; a click
            /// without a drag still moves the playhead); Ctrl+C / Ctrl+V (Edit, or Animation > Copy / Paste Keys) copy the
            /// selected keys and paste them at the playhead on the same parts and properties (a newer pixel Copy takes
            /// Ctrl+V back); Shift+Ctrl+D duplicates the selection right after its last frame; Shift+drag on the ruler
            /// marks a loop region the preview repeats (Animation > Clear Loop Region); a key drag snaps its first key to
            /// the playhead and the region's edges within one frame (Alt drags freely). A new type: the hot reload takes no
            /// new field on State and runs no static initializer (so no field here has one).</summary>
            internal static class More
            {
                private static Vector2 down;
                private static bool boxCtrl, boxShift, moved, has;
                private static RectTransform box;
                private static int regionIn, regionOut, anchor;
                private static string regionBank, regionProject;
                private static List<(string id, KanimTracks.Prop q, int offset, KanimTracks.Key k)> clip;
                private static Color32[] clipPix;

                public static bool HasRegion => has && regionBank == KanimStudio.PreviewBank && regionProject == KanimStudio.Name;
                public static bool CanPaste => clip != null && clip.Count > 0 && st != null && st.T != null;
                /// <summary>Ctrl+V pastes keys when no pixel Copy came after the key copy.</summary>
                public static bool PasteKeys => CanPaste && (KanimPaint.Ops.Clip == null || ReferenceEquals(KanimPaint.Ops.Clip, clipPix));

                private static int SubOf(KanimTracks.Prop q)
                {
                    switch (q)
                    {
                        case KanimTracks.Prop.PosX: return 0; case KanimTracks.Prop.PosY: return 1; case KanimTracks.Prop.Rot: return 2;
                        case KanimTracks.Prop.ScaleX: return 3; case KanimTracks.Prop.ScaleY: return 4; case KanimTracks.Prop.Opacity: return 5;
                        case KanimTracks.Prop.TintR: case KanimTracks.Prop.TintG: case KanimTracks.Prop.TintB: return 6;
                        case KanimTracks.Prop.ImageFrame: return 7; case KanimTracks.Prop.ZOrder: return 8; default: return 9;
                    }
                }

                /// <summary>The playhead's frame in the shown bank (as Playhead draws it), or the held layer frame.</summary>
                private static int PlayFrame(State s)
                {
                    KBatchedAnimController c = KanimStudio.Preview;
                    int f = c != null && KanimScrub.Holds(c) ? KanimScrub.Frame
                        : c != null && c.CurrentAnim != null && KanimStudio.PreviewBank == s.Bank ? c.GetCurrentFrameIndex() - c.CurrentAnim.firstFrameIdx : -1;
                    return f >= 0 && s.T != null && f < s.T.Frames ? f : Mathf.Clamp(Layers.Frame, 0, Math.Max(0, (s.T?.Frames ?? 1) - 1));
                }

                // ---------------------------------------------------- loop region

                private static int FrameAt(State s, Vector2 mouse) =>
                    Mathf.Clamp(Mathf.FloorToInt(At(s.Grid, mouse, s.Sx, 0f).x / CellW), 0, Math.Max(0, s.T.Frames - 1));

                public static void RegionDown(Vector2 mouse)
                {
                    State s = S;
                    anchor = regionIn = regionOut = FrameAt(s, mouse);
                    has = true; regionBank = s.Bank; regionProject = KanimStudio.Name;
                    s.Mode = 5; s.Shown = null;
                }

                public static void RegionDrag(Vector2 mouse)
                {
                    State s = S;
                    int f = FrameAt(s, mouse), lo = Math.Min(anchor, f), hi = Math.Max(anchor, f);
                    if (lo == regionIn && hi == regionOut) return;
                    regionIn = lo; regionOut = hi; s.Shown = null;
                }

                public static void RegionUp()
                {
                    State s = S;
                    KanimStudio.Last = $"loop region: frames {regionIn + 1} to {regionOut + 1} (Animation > Clear Loop Region ends it)";
                    LiveLog.Write($"studio dope: loop region {regionIn + 1}-{regionOut + 1} bank {regionBank}");
                }

                public static void ClearRegion(KanimStudioScreen screen)
                {
                    has = false;
                    if (st != null) st.Shown = null;
                    KanimStudio.Last = "loop region cleared: the whole bank plays";
                    LiveLog.Write("studio dope: loop region cleared");
                    screen.Refresh();
                }

                /// <summary>While the preview plays the shown bank, a frame outside the region jumps back to its first frame.</summary>
                public static void Tick()
                {
                    State s = S;
                    if (!HasRegion || s.T == null) return;
                    KBatchedAnimController c = KanimStudio.Preview;
                    if (c == null || c.CurrentAnim == null || KanimScrub.Holds(c) || KanimStudio.PreviewBank != s.Bank) return;
                    int n = Math.Max(1, c.CurrentAnim.numFrames), lo = Math.Min(regionIn, n - 1), hi = Math.Min(regionOut, n - 1);
                    int f = c.GetCurrentFrameIndex() - c.CurrentAnim.firstFrameIdx;
                    if (f >= lo && f <= hi) return;
                    c.SetPositionPercent((lo + 0.02f) / n);
                    c.UpdateAnim(0f);
                }

                /// <summary>The region on the ruler and its edges over the grid (from Rebuild, which clears both).</summary>
                public static void Draw(float h)
                {
                    State s = S;
                    if (!HasRegion || s.T == null || s.T.Frames <= 0) return;
                    int last = s.T.Frames - 1, lo = Mathf.Clamp(regionIn, 0, last), hi = Mathf.Clamp(regionOut, 0, last);
                    h = Mathf.Max(h, 1f);
                    Color band = Skin.SelEdge; band.a = 0.35f;
                    Px(s.Ticks, "loop", band, lo * CellW, 0, (hi - lo + 1) * CellW, RulerH);
                    Color dim = Skin.Shadow; dim.a = 0.14f;
                    if (lo > 0) Px(s.Keys, "loop-dim", dim, 0, 0, lo * CellW, h);
                    if (hi < last) Px(s.Keys, "loop-dim", dim, (hi + 1) * CellW, 0, (last - hi) * CellW, h);
                    Color edge = Skin.SelEdge; edge.a = 0.9f;
                    Px(s.Keys, "loop-in", edge, lo * CellW, 0, 1, h);
                    Px(s.Keys, "loop-out", edge, (hi + 1) * CellW - 1, 0, 1, h);
                }

                // ---------------------------------------------------- snapping

                /// <summary>The whole-frame move of a drag of <paramref name="raw"/> cells: the selection's first key lands on
                /// the playhead or a region edge when within 0.9 of a frame of it, unless Alt is held.</summary>
                public static int Snap(float raw, bool alt)
                {
                    State s = S;
                    int d = Mathf.RoundToInt(raw);
                    if (alt || s.T == null || s.Sel.Count == 0) return d;
                    int lead = s.Sel.Min(x => x.frame);
                    var to = new List<int> { PlayFrame(s) };
                    if (HasRegion) { to.Add(regionIn); to.Add(regionOut); }
                    float best = 0.9f;
                    foreach (int t in to)
                    {
                        float gap = Math.Abs(lead + raw - t);
                        if (gap < best) { best = gap; d = t - lead; }
                    }
                    return d;
                }

                // ---------------------------------------------------- marquee

                public static void BoxDown(Vector2 p, bool ctrl, bool shift)
                {
                    State s = S;
                    down = p; moved = false; boxCtrl = ctrl; boxShift = shift;
                    s.Mode = 4; s.LastGo = -1;
                }

                public static void BoxDrag(Vector2 p)
                {
                    State s = S;
                    if (!moved && (p - down).magnitude < 4f) return;
                    moved = true;
                    if (box == null || box.parent != s.Keys)
                    {
                        Color c = Skin.SelEdge; c.a = 0.25f;
                        box = Px(s.Keys, "marquee", c, 0, 0, 1, 1);
                    }
                    box.SetAsLastSibling();
                    box.anchoredPosition = new Vector2(Mathf.Min(down.x, p.x), -Mathf.Min(down.y, p.y));
                    box.sizeDelta = new Vector2(Mathf.Abs(p.x - down.x), Mathf.Abs(p.y - down.y));
                }

                public static void BoxUp(KanimStudioScreen screen, Vector2 mouse)
                {
                    State s = S;
                    if (box != null) { Destroy(box.gameObject); box = null; }
                    if (!moved)
                    {
                        if (!boxCtrl && !boxShift && s.Sel.Count > 0) { s.Sel.Clear(); s.Shown = null; }
                        if (s.T != null) Scrub(screen, s, mouse);
                        return;
                    }
                    if (s.T == null) return;
                    Vector2 p = At(s.Grid, mouse, s.Sx, s.Sy);
                    int r0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(down.y, p.y) / RowH)), r1 = Mathf.Min(s.Rows.Count - 1, Mathf.FloorToInt(Mathf.Max(down.y, p.y) / RowH));
                    int f0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(down.x, p.x) / CellW)), f1 = Mathf.Min(s.T.Frames - 1, Mathf.FloorToInt(Mathf.Max(down.x, p.x) / CellW));
                    var hit = new List<(string id, int sub, int frame)>();
                    for (int r = r0; r <= r1; r++)
                    {
                        Row row = s.Rows[r];
                        foreach (int k in KeysOf(s.T.Parts[row.Part], row.Sub).Keys)
                            if (k >= f0 && k <= f1) hit.Add((row.Id, row.Sub, k));
                    }
                    if (!boxCtrl && !boxShift) s.Sel.Clear();
                    foreach (var h in hit)
                        if (boxCtrl) { if (!s.Sel.Remove(h)) s.Sel.Add(h); }
                        else s.Sel.Add(h);
                    s.Shown = null;
                    LiveLog.Write($"studio dope: box rows {r0}-{r1} frames {f0}-{f1}: {hit.Count} key(s), {s.Sel.Count} selected");
                }

                // ---------------------------------------------------- copy / paste / duplicate

                public static void Copy(KanimStudioScreen screen)
                {
                    State s = S;
                    if (!HasSel) return;
                    var keys = Concrete(s);
                    if (keys.Count == 0) return;
                    int lead = keys.Min(k => k.frame);
                    clip = keys.Select(k => { KanimTracks.Track tr = k.p.Tracks[k.q]; return (Id(k.p), k.q, k.frame - lead, tr.Keys[tr.Find(k.frame)]); }).ToList();
                    clipPix = KanimPaint.Ops.Clip;
                    KanimStudio.Last = $"copied {clip.Count} key(s) over {keys.Max(k => k.frame) - lead + 1} frame(s): Ctrl+V pastes them at the playhead";
                    LiveLog.Write("studio dope: " + KanimStudio.Last);
                    screen.Refresh();
                }

                public static void Paste(KanimStudioScreen screen)
                {
                    State s = S;
                    if (!CanPaste) return;
                    PasteAt(screen, s, PlayFrame(s), "pasted");
                }

                public static void Duplicate(KanimStudioScreen screen)
                {
                    State s = S;
                    if (!HasSel) return;
                    int after = s.Sel.Max(x => x.frame) + 1;
                    Copy(screen);
                    PasteAt(screen, s, after, "duplicated");
                }

                private static void PasteAt(KanimStudioScreen screen, State s, int at, string what)
                {
                    if (s.T == null || clip == null) return;
                    var byId = s.T.Parts.ToDictionary(Id);
                    int last = s.T.Frames - 1, put = 0, miss = 0, off = 0;
                    var sel = new HashSet<(string id, int sub, int frame)>();
                    foreach (var c in clip)
                    {
                        int f = at + c.offset;
                        if (f > last) { off++; continue; }
                        if (!byId.TryGetValue(c.id, out KanimTracks.Part p) || !p.Tracks.TryGetValue(c.q, out KanimTracks.Track tr)) { miss++; continue; }
                        KanimTracks.Key k = c.k;
                        k.Frame = f;
                        int i = tr.Find(f);
                        if (i >= 0) tr.Keys[i] = k; else tr.Keys.Insert(~i, k);
                        sel.Add((c.id, SubOf(c.q), f));
                        put++;
                    }
                    string why = (off > 0 ? $", {off} past the last frame skipped" : "") + (miss > 0 ? $", {miss} on parts this bank lacks skipped" : "");
                    if (put == 0)
                    {
                        KanimStudio.Last = $"nothing {what} at frame {at + 1}" + why;
                        LiveLog.Write("studio dope: " + KanimStudio.Last);
                        screen.Refresh();
                        return;
                    }
                    string r = KanimStudio.DopeApply(s.Bank, s.T, $"dope: {put} key(s) {what} at frame {at + 1}" + why);
                    LiveLog.Write($"studio dope: {what} {put} at {at + 1}{why}: " + (r ?? "ok"));
                    if (r == null) s.Sel = sel;
                    s.Stamp = null; s.Shown = null;
                    screen.Refresh();
                }
            }
        }

        internal static class ViewOpts
        {
            public static bool RefFront;
            public static bool HidePorts;
        }

        /// <summary>The layer list's multi-selection: the "All layers" row, Ctrl-click (add / remove
        /// one) and Shift-click (a range from the selected layer). Layers.Selected stays the primary layer (the head's
        /// Opacity shows it, the paint guide aims at it); the set counts only while it holds the primary, on the frame it
        /// was made on. Move, Delete, Opacity and the brush (the selected layer under the cursor) use every layer in it.
        /// A new type: the hot reload takes no new field on an existing one, and runs no static initializer.</summary>
        /// <summary>The footprint grid's own switch: a new type, as the
        /// hot reload takes no new field on ViewOpts.</summary>
        internal static class GridOpt
        {
            public static bool Hide;
        }

        /// <summary>
        /// View > Onion Skin (Alt+O) and View > Motion Path (Alt+P).
        /// Onion skin: while the canvas holds a frame (KanimScrub.Holds), paused copies of the canvas kanim on the same
        /// KAnimFile (as the navigator thumbnail, Nav.Sync) show the frames before (red) and after (green) the held one,
        /// behind it (earlier sibling), faded with distance by TintColour alpha (a UI-material controller fades that way,
        /// CrewPortrait). Motion path: the symbol-frame box centre of each selected layer on every frame of the
        /// bank (the element of the same symbol and the same rank among that symbol's elements, through the matrices
        /// LayerOutline.Quad uses), joined by lines, a dot per frame and a larger white one on the held frame.
        /// Hot-added type: no field initializers, no lambdas (lists made on first use).
        /// </summary>
        internal static class Onion
        {
            public static bool On, Path;
            /// <summary>Frames shown each side; 0 reads as 1.</summary>
            public static int Range;
            private static List<KBatchedAnimController> ghosts;
            private static List<int> offsets;
            private static string shown;
            private static RectTransform root;
            private static List<Image> marks;
            private static bool failed;

            public static int Each => Range < 1 ? 1 : Math.Min(Range, 3);

            public static void Toggle(KanimStudioScreen s, bool path)
            {
                if (path) Path = !Path; else On = !On;
                failed = false;
                KanimStudio.Last = (path ? "motion path " + (Path ? "on" : "off") : "onion skin " + (On ? "on (" + Each + " each side)" : "off"))
                    + (KanimScrub.Holds(KanimStudio.Preview) ? "" : "; shows while a frame is held");
            }

            public static void SetRange(KanimStudioScreen s, int n)
            {
                Range = n;
                On = true;
                failed = false;
                KanimStudio.Last = "onion skin " + Each + " frame" + (Each == 1 ? "" : "s") + " each side";
            }

            public static void Tick(KanimStudioScreen screen)
            {
                if (failed) return;
                try { Ghosts(screen); Trail(screen); }
                catch (Exception ex)
                {
                    failed = true;
                    LiveLog.Write("studio onion/motion path: off after " + ex.GetType().Name + ": " + ex.Message);
                    KanimStudio.Last = "onion skin / motion path stopped: " + ex.Message;
                }
            }

            private static void Clear()
            {
                if (ghosts != null)
                    for (int i = 0; i < ghosts.Count; i++)
                        if (ghosts[i] != null) Destroy(ghosts[i].gameObject);
                ghosts?.Clear();
                offsets?.Clear();
            }

            private static void Ghosts(KanimStudioScreen screen)
            {
                if (ghosts == null) { ghosts = new List<KBatchedAnimController>(); offsets = new List<int>(); }
                KBatchedAnimController c = screen.kanim;
                bool want = On && c != null && screen.kanimRt != null && screen.centre != null && c.CurrentAnim != null
                    && c.AnimFiles != null && c.AnimFiles.Length > 0 && KanimScrub.Holds(c);
                string key = want ? c.GetInstanceID() + "|" + c.CurrentAnim.name + "|" + Each : null;
                bool lost = false;
                for (int i = 0; i < ghosts.Count; i++) if (ghosts[i] == null) lost = true;
                if (key != shown || lost)
                {
                    Clear();
                    shown = key;
                    if (want) Make(screen, c);
                }
                if (!want) return;
                string bank = c.CurrentAnim.name;
                int n = Math.Max(1, c.CurrentAnim.numFrames);
                for (int i = 0; i < ghosts.Count; i++)
                {
                    KBatchedAnimController g = ghosts[i];
                    var rt = (RectTransform)g.transform;
                    bool moved = false;
                    if (rt.sizeDelta != screen.kanimRt.sizeDelta) { rt.sizeDelta = screen.kanimRt.sizeDelta; moved = true; }
                    if (rt.anchoredPosition != screen.kanimRt.anchoredPosition) { rt.anchoredPosition = screen.kanimRt.anchoredPosition; moved = true; }
                    if (g.FlipX != screen.flip) { g.FlipX = screen.flip; moved = true; }
                    if (g.Rotation != screen.rotation) { g.Rotation = screen.rotation; moved = true; }
                    if (rt.GetSiblingIndex() > screen.kanimRt.GetSiblingIndex()) rt.SetSiblingIndex(screen.kanimRt.GetSiblingIndex());
                    if (g.CurrentAnim == null || g.CurrentAnim.name != bank) g.Play(bank, KAnim.PlayMode.Paused);
                    if (g.PlayMode != KAnim.PlayMode.Paused) g.PlayMode = KAnim.PlayMode.Paused;
                    int d = offsets[i], f = KanimScrub.Frame + d;
                    bool show = f >= 0 && f < n;
                    float a = show ? 0.5f / Math.Abs(d) : 0f;
                    Color32 tint = d < 0 ? new Color(1f, 0.4f, 0.4f, a) : new Color(0.4f, 1f, 0.5f, a);
                    if (!g.TintColour.Equals(tint)) g.TintColour = tint;
                    if (show && g.CurrentAnim != null && g.GetCurrentFrameIndex() - g.CurrentAnim.firstFrameIdx != f)
                    {
                        g.SetPositionPercent((f + 0.5f) / n);
                        g.UpdateAnim(0f);
                    }
                    if (moved) { rt.hasChanged = true; g.SetDirty(); }
                }
            }

            /// <summary>The far ghosts first, so each nearer one draws over them, all before the canvas kanim.</summary>
            private static void Make(KanimStudioScreen screen, KBatchedAnimController c)
            {
                string bank = c.CurrentAnim.name;
                for (int k = Each; k >= 1; k--)
                    for (int side = -1; side <= 1; side += 2)
                    {
                        int d = side * k;
                        var go = new GameObject("studio-onion" + (d < 0 ? "-" : "+") + k, typeof(RectTransform));
                        go.layer = 5;
                        go.SetActive(false);
                        var rt = (RectTransform)go.transform;
                        rt.SetParent(screen.centre, false);
                        rt.anchorMin = rt.anchorMax = screen.kanimRt.anchorMin;
                        rt.pivot = screen.kanimRt.pivot;
                        rt.sizeDelta = screen.kanimRt.sizeDelta;
                        rt.anchoredPosition = screen.kanimRt.anchoredPosition;
                        var g = go.AddComponent<KBatchedAnimController>();
                        g.materialType = KAnimBatchGroup.MaterialType.UI;
                        g.animScale = 0.5f;
                        g.setScaleFromAnim = false;
                        g.animOverrideSize = new Vector2(BaseSize, BaseSize);
                        g.AnimFiles = c.AnimFiles;
                        g.initialAnim = bank;
                        g.initialMode = KAnim.PlayMode.Paused;
                        go.SetActive(true);
                        g.Play(bank, KAnim.PlayMode.Paused);
                        g.FlipX = screen.flip;
                        g.Rotation = screen.rotation;
                        g.TintColour = new Color(1f, 1f, 1f, 0f);
                        rt.SetSiblingIndex(screen.kanimRt.GetSiblingIndex());
                        ghosts.Add(g);
                        offsets.Add(d);
                    }
                LiveLog.Write("studio onion: " + ghosts.Count + " ghosts of " + bank + " behind the canvas kanim");
            }

            /// <summary>World point of the box centre of the <paramref name="rank"/>-th element showing symbol
            /// <paramref name="sym"/> on absolute frame <paramref name="frameIdx"/>.</summary>
            private static bool Centre(KBatchGroupData data, Matrix2x3 cm, int frameIdx, int sym, int rank, out Vector2 w)
            {
                w = default;
                if (!data.TryGetFrame(frameIdx, out KAnim.Anim.Frame fr)) return false;
                for (int j = 0; j < fr.numElements; j++)
                {
                    KAnim.Anim.FrameElement e = data.GetFrameElement(fr.firstElementIdx + j);
                    if (e.symbol.HashValue != sym) continue;
                    if (rank-- > 0) continue;
                    KAnim.Build.Symbol s = data.GetSymbol(e.symbol);
                    int idx = s?.frameLookup != null ? s.GetFrameIdx(e.frame) : -1;
                    if (idx < 0) return false;
                    KAnim.Build.SymbolFrameInstance sf = data.GetSymbolFrameInstance(idx);
                    Matrix2x3 m = cm * e.transform;
                    Vector3 p = m * new Vector3((sf.bboxMin.x + sf.bboxMax.x) * 0.5f, (sf.bboxMin.y + sf.bboxMax.y) * 0.5f, 0f);
                    w = new Vector2(p.x, p.y);
                    return true;
                }
                return false;
            }

            private static Image Mark(ref int k, Color col)
            {
                if (k == marks.Count)
                {
                    RectTransform lr = Box(root, "path", col, Vector2.zero, Vector2.zero, Vector2.zero, Vector2.zero);
                    Image made = lr.GetComponent<Image>();
                    made.raycastTarget = false;
                    marks.Add(made);
                }
                Image im = marks[k++];
                if (!im.gameObject.activeSelf) im.gameObject.SetActive(true);
                im.color = col;
                im.rectTransform.anchorMin = im.rectTransform.anchorMax = root.pivot;
                im.rectTransform.pivot = new Vector2(0.5f, 0.5f);
                return im;
            }

            private static void Trail(KanimStudioScreen screen)
            {
                if (marks == null) marks = new List<Image>();
                KBatchedAnimController c = screen.kanim;
                bool want = Path && c != null && c.CurrentAnim != null && screen.centre != null && KanimScrub.Holds(c);
                if (want && (root == null || root.parent != screen.centre))
                {
                    if (root != null) Destroy(root.gameObject);
                    marks.Clear();
                    root = Sai.Node(screen.centre, "motion-path");
                    Fill(root, 0, 0, 0, 0);
                }
                int k = 0;
                KBatchGroupData data = want ? KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID) : null;
                if (want && data != null && data.TryGetFrame(c.GetCurrentFrameIndex(), out KAnim.Anim.Frame held))
                {
                    root.pivot = screen.centre.pivot;
                    if (screen.kanimRt != null && root.GetSiblingIndex() < screen.kanimRt.GetSiblingIndex()) root.SetSiblingIndex(screen.kanimRt.GetSiblingIndex());
                    int n = c.CurrentAnim.numFrames, first = c.CurrentAnim.firstFrameIdx;
                    Matrix2x3 cm = c.GetTransformMatrix();
                    Vector2 half = new Vector2(Screen.width / 2f, Screen.height / 2f);
                    Color line = new Color(1f, 0.62f, 0.1f, 0.9f), dot = new Color(1f, 0.62f, 0.1f, 1f);
                    List<int> ats = MultiSel.Ats();
                    for (int a = 0; a < ats.Count; a++)
                    {
                        int at = ats[a];
                        if (at < 0 || at >= held.numElements) continue;
                        int sym = data.GetFrameElement(held.firstElementIdx + at).symbol.HashValue, rank = 0;
                        for (int j = 0; j < at; j++) if (data.GetFrameElement(held.firstElementIdx + j).symbol.HashValue == sym) rank++;
                        bool has = false;
                        Vector2 prev = default;
                        for (int f = 0; f < n; f++)
                        {
                            if (!Centre(data, cm, first + f, sym, rank, out Vector2 w)
                                || !RectTransformUtility.ScreenPointToLocalPointInRectangle(screen.centre, w + half, null, out Vector2 l)) { has = false; continue; }
                            if (has && (l - prev).sqrMagnitude > 0.25f)
                            {
                                Vector2 d = l - prev;
                                RectTransform r = Mark(ref k, line).rectTransform;
                                r.anchoredPosition = (prev + l) / 2f;
                                r.sizeDelta = new Vector2(d.magnitude, 2f);
                                r.localEulerAngles = new Vector3(0f, 0f, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
                            }
                            prev = l;
                            has = true;
                        }
                        for (int f = 0; f < n; f++)
                        {
                            if (!Centre(data, cm, first + f, sym, rank, out Vector2 w)
                                || !RectTransformUtility.ScreenPointToLocalPointInRectangle(screen.centre, w + half, null, out Vector2 l)) continue;
                            bool here = f == KanimScrub.Frame;
                            RectTransform r = Mark(ref k, here ? Color.white : dot).rectTransform;
                            r.anchoredPosition = l;
                            r.sizeDelta = here ? new Vector2(9f, 9f) : new Vector2(5f, 5f);
                            r.localEulerAngles = Vector3.zero;
                        }
                    }
                }
                for (int i = k; i < marks.Count; i++) if (marks[i] != null && marks[i].gameObject.activeSelf) marks[i].gameObject.SetActive(false);
            }
        }

        /// <summary>
        /// View > Preview Bloom. The game's
        /// bloom is a world-camera post effect (BloomEffect): the colour of bloom-flagged pixels (BloomMask: colour
        /// times MRT1.x) is downsampled 4x, blurred and added back. The canvas kanim draws with the UI material on an
        /// overlay canvas, which never passes through it, so the studio fakes it: copies of the canvas kanim showing only
        /// its Bloom-flagged symbols (KAnim.Build.Symbol.flags bit 1, the bit KanimEdit.SetSymbolFlags writes; hidden
        /// layers stay hidden), faint and offset in two rings in front of it, following its frame while held or playing.
        /// An approximation of the game's glow, not a match. Hot-added type: no initializers, no lambdas.
        /// </summary>
        internal static class Glow
        {
            public static bool On;
            private static List<KBatchedAnimController> halos;
            private static List<Vector2> offsets;
            private static string shown, symbols;
            private static bool failed;

            public static void Toggle(KanimStudioScreen s)
            {
                On = !On;
                failed = false;
                KanimStudio.Last = "bloom preview " + (On ? "on: Bloom-flagged layers glow (an approximation of the game's bloom)" : "off");
            }

            public static void Tick(KanimStudioScreen screen)
            {
                if (failed) return;
                try { Run(screen); }
                catch (Exception ex)
                {
                    failed = true;
                    LiveLog.Write("studio bloom preview: off after " + ex.GetType().Name + ": " + ex.Message);
                    KanimStudio.Last = "bloom preview stopped: " + ex.Message;
                }
            }

            private static void Clear()
            {
                if (halos != null)
                    for (int i = 0; i < halos.Count; i++)
                        if (halos[i] != null) Destroy(halos[i].gameObject);
                halos?.Clear();
                offsets?.Clear();
                symbols = null;
            }

            private static void Run(KanimStudioScreen screen)
            {
                if (halos == null) { halos = new List<KBatchedAnimController>(); offsets = new List<Vector2>(); }
                KBatchedAnimController c = screen.kanim;
                bool want = On && c != null && screen.kanimRt != null && screen.centre != null && c.CurrentAnim != null
                    && c.AnimFiles != null && c.AnimFiles.Length > 0;
                string key = want ? c.GetInstanceID() + "|" + c.CurrentAnim.name : null;
                bool lost = false;
                for (int i = 0; i < halos.Count; i++) if (halos[i] == null) lost = true;
                if (key != shown || lost)
                {
                    Clear();
                    shown = key;
                    if (want) Make(screen, c);
                }
                if (!want) return;
                // Which symbols glow: Bloom-flagged and not hidden on the canvas. Re-applied when the set changes (a flag
                // click saves build.bytes and reloads the same KAnimFile, so the flags read here follow it).
                KAnim.Build build = c.AnimFiles[0]?.GetData()?.build;
                if (build?.symbols == null) return;
                var sb = new System.Text.StringBuilder();
                int lit = 0;
                for (int i = 0; i < build.symbols.Length; i++)
                {
                    KAnim.Build.Symbol sym = build.symbols[i];
                    bool glow = (sym.flags & 1) != 0 && c.GetSymbolVisiblity(sym.hash);
                    if (glow) lit++;
                    sb.Append(glow ? '1' : '0');
                }
                string now = sb.ToString();
                if (now != symbols)
                {
                    symbols = now;
                    for (int h = 0; h < halos.Count; h++)
                        for (int i = 0; i < build.symbols.Length; i++)
                            halos[h].SetSymbolVisiblity(build.symbols[i].hash, now[i] == '1');
                    LiveLog.Write("studio bloom preview: " + lit + " of " + build.symbols.Length + " symbol(s) glow");
                }
                string bank = c.CurrentAnim.name;
                int n = Math.Max(1, c.CurrentAnim.numFrames);
                int f = c.GetCurrentFrameIndex() - c.CurrentAnim.firstFrameIdx;
                int behind = screen.kanimRt.GetSiblingIndex();
                for (int i = 0; i < halos.Count; i++)
                {
                    KBatchedAnimController g = halos[i];
                    var rt = (RectTransform)g.transform;
                    bool moved = false;
                    Vector2 at = screen.kanimRt.anchoredPosition + offsets[i];
                    if (rt.sizeDelta != screen.kanimRt.sizeDelta) { rt.sizeDelta = screen.kanimRt.sizeDelta; moved = true; }
                    if (rt.anchoredPosition != at) { rt.anchoredPosition = at; moved = true; }
                    if (g.FlipX != screen.flip) { g.FlipX = screen.flip; moved = true; }
                    if (g.Rotation != screen.rotation) { g.Rotation = screen.rotation; moved = true; }
                    if (rt.GetSiblingIndex() < behind) rt.SetSiblingIndex(behind);
                    if (g.CurrentAnim == null || g.CurrentAnim.name != bank) g.Play(bank, KAnim.PlayMode.Paused);
                    if (g.PlayMode != KAnim.PlayMode.Paused) g.PlayMode = KAnim.PlayMode.Paused;
                    if (g.CurrentAnim != null && g.GetCurrentFrameIndex() - g.CurrentAnim.firstFrameIdx != f)
                    {
                        g.SetPositionPercent((f + 0.5f) / n);
                        g.UpdateAnim(0f);
                    }
                    if (moved) { rt.hasChanged = true; g.SetDirty(); }
                }
            }

            /// <summary>Two rings of eight (radius 4 and 9 canvas pixels, fainter outside) and one bright copy on top.</summary>
            private static void Make(KanimStudioScreen screen, KBatchedAnimController c)
            {
                string bank = c.CurrentAnim.name;
                for (int ring = 2; ring >= 0; ring--)
                {
                    int count = ring == 0 ? 1 : 8;
                    float radius = ring == 2 ? 9f : ring == 1 ? 4f : 0f, alpha = ring == 2 ? 0.07f : ring == 1 ? 0.12f : 0.3f;
                    for (int k = 0; k < count; k++)
                    {
                        float a = (k + (ring == 2 ? 0.5f : 0f)) * Mathf.PI * 2f / count;
                        var go = new GameObject("studio-bloom" + ring + "-" + k, typeof(RectTransform));
                        go.layer = 5;
                        go.SetActive(false);
                        var rt = (RectTransform)go.transform;
                        rt.SetParent(screen.centre, false);
                        rt.anchorMin = rt.anchorMax = screen.kanimRt.anchorMin;
                        rt.pivot = screen.kanimRt.pivot;
                        rt.sizeDelta = screen.kanimRt.sizeDelta;
                        var g = go.AddComponent<KBatchedAnimController>();
                        g.materialType = KAnimBatchGroup.MaterialType.UI;
                        g.animScale = 0.5f;
                        g.setScaleFromAnim = false;
                        g.animOverrideSize = new Vector2(BaseSize, BaseSize);
                        g.AnimFiles = c.AnimFiles;
                        g.initialAnim = bank;
                        g.initialMode = KAnim.PlayMode.Paused;
                        go.SetActive(true);
                        g.Play(bank, KAnim.PlayMode.Paused);
                        g.FlipX = screen.flip;
                        g.Rotation = screen.rotation;
                        g.TintColour = new Color(1f, 0.97f, 0.88f, alpha);
                        rt.SetSiblingIndex(screen.kanimRt.GetSiblingIndex() + 1);
                        halos.Add(g);
                        offsets.Add(new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * radius);
                    }
                }
                symbols = null;
                LiveLog.Write("studio bloom preview: " + halos.Count + " halo copies of " + bank);
            }
        }

        /// <summary>The selected layers' outline on the canvas: each selected element's symbol-frame box,
        /// turned and scaled as the game draws it, outlined over everything in a selected colour (red until
        /// set). The LAYER head has its Outline check and a swatch that takes the current brush colour.</summary>
        internal static class LayerOutline
        {
            public static bool Hide;
            public static bool Custom;
            public static Color Picked;
            public static Color Colour => Custom ? Picked : new Color(0.92f, 0.12f, 0.12f, 1f);
            private static RectTransform root;
            private static List<Image> lines;

            /// <summary>The four world corners of element <paramref name="element"/> of the held frame: its symbol frame's
            /// bbox through the element and controller matrices (as KanimPaint.SymbolToWorld draws it).</summary>
            private static bool Quad(KBatchedAnimController c, int element, Vector2[] w)
            {
                KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID);
                if (data == null || !data.TryGetFrame(c.GetCurrentFrameIndex(), out KAnim.Anim.Frame frame) || element < 0 || element >= frame.numElements) return false;
                KAnim.Anim.FrameElement e = data.GetFrameElement(frame.firstElementIdx + element);
                KAnim.Build.Symbol sym = data.GetSymbol(e.symbol);
                int idx = sym?.frameLookup != null ? sym.GetFrameIdx(e.frame) : -1;
                if (idx < 0 || !KanimEdit.TryGetElement(c, element, out Matrix2x3 em)) return false;
                KAnim.Build.SymbolFrameInstance f = data.GetSymbolFrameInstance(idx);
                Matrix2x3 m = c.GetTransformMatrix() * em;
                int i = 0;
                foreach (var (x, y) in new[] { (f.bboxMin.x, f.bboxMin.y), (f.bboxMax.x, f.bboxMin.y), (f.bboxMax.x, f.bboxMax.y), (f.bboxMin.x, f.bboxMax.y) })
                {
                    Vector3 p = m * new Vector3(x, y, 0f);
                    w[i++] = new Vector2(p.x, p.y);
                }
                return true;
            }

            public static void Tick(KanimStudioScreen screen)
            {
                KBatchedAnimController c = KanimStudio.Preview;
                List<int> ats = !Hide && c != null && screen.centre != null && KanimScrub.Holds(c) ? MultiSel.Ats() : null;
                if (lines == null) lines = new List<Image>();
                if (root == null || root.parent != screen.centre)
                {
                    if (screen.centre == null) return;
                    if (root != null) Destroy(root.gameObject);
                    lines.Clear();
                    root = Sai.Node(screen.centre, "layer-outline");
                    Fill(root, 0, 0, 0, 0);
                }
                root.pivot = screen.centre.pivot;
                root.SetAsLastSibling();
                int n = 0;
                var w = new Vector2[4];
                Vector2 half = new Vector2(Screen.width / 2f, Screen.height / 2f);
                Color col = Colour;
                if (ats != null)
                    foreach (int at in ats)
                    {
                        if (!Quad(c, at, w)) continue;
                        var l = new Vector2[4];
                        bool ok = true;
                        for (int k = 0; k < 4 && ok; k++) ok = RectTransformUtility.ScreenPointToLocalPointInRectangle(screen.centre, w[k] + half, null, out l[k]);
                        if (!ok) continue;
                        for (int k = 0; k < 4; k++)
                        {
                            if (n == lines.Count)
                            {
                                RectTransform lr = Box(root, "edge", col, Vector2.zero, Vector2.zero, Vector2.zero, Vector2.zero);
                                Image im = lr.GetComponent<Image>();
                                im.raycastTarget = false;
                                lines.Add(im);
                            }
                            Image li = lines[n++];
                            li.gameObject.SetActive(true);
                            li.color = col;
                            RectTransform r = li.rectTransform;
                            Vector2 a = l[k], b = l[(k + 1) % 4], d = b - a;
                            r.anchorMin = r.anchorMax = root.pivot;
                            r.pivot = new Vector2(0.5f, 0.5f);
                            r.anchoredPosition = (a + b) / 2f;
                            r.sizeDelta = new Vector2(d.magnitude + 2f, 2f);
                            r.localEulerAngles = new Vector3(0f, 0f, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
                        }
                    }
                for (int k = n; k < lines.Count; k++) if (lines[k] != null && lines[k].gameObject.activeSelf) lines[k].gameObject.SetActive(false);
            }

            /// <summary>The LAYER head row: the Outline check and its colour swatch (a click takes the brush colour).</summary>
            public static void Build(RectTransform head, KanimStudioScreen screen)
            {
                RectTransform row = Sai.HRow(head, 18f, 4f);
                Sai.Check(row, "Outline", !Hide, () => { Hide = !Hide; screen.Refresh(); }, 72f);
                RectTransform sw = Box(row, "outline-colour", Skin.Shadow, Vector2.zero, Vector2.zero, Vector2.zero, Vector2.zero);
                var le = sw.gameObject.AddComponent<LayoutElement>();
                le.minWidth = le.preferredWidth = 28f; le.minHeight = le.preferredHeight = 14f;
                RectTransform face = Box(sw, "face", Colour, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                face.GetComponent<Image>().raycastTarget = false;
                var b = sw.gameObject.AddComponent<Button>();
                b.transition = Selectable.Transition.None;
                b.onClick.AddListener(() =>
                {
                    Color32 k = Paint.Colour;
                    Picked = new Color(k.r / 255f, k.g / 255f, k.b / 255f, 1f);
                    Custom = true;
                    KanimStudio.Last = $"layer outline colour #{k.r:X2}{k.g:X2}{k.b:X2}";
                    screen.Refresh();
                });
                Tips.Set(Sai.Txt(row, "colour", 0f), "Selected layers get an outline on the canvas. Click the swatch to use the current brush colour.");
            }
        }

        internal static class MultiSel
        {
            private static HashSet<int> set;
            private static string on;
            private static HashSet<int> Set => set ?? (set = new HashSet<int>());
            private static string Here() => KanimStudio.Name + "|" + KanimStudio.PreviewBank + "|" + Layers.Frame;
            public static bool Active => set != null && set.Count > 1 && on == Here() && set.Contains(Layers.Selected);
            public static bool Has(int at) => Active ? set.Contains(at) : at >= 0 && at == Layers.Selected;
            public static List<int> Ats()
            {
                var l = new List<int>();
                if (Active) l.AddRange(set);
                else if (Layers.Selected >= 0) l.Add(Layers.Selected);
                l.Sort();
                return l;
            }
            public static string Key() => Active ? string.Join(",", Ats()) : "";
            public static void Clear() => set?.Clear();

            public static void Click(int at, bool ctrl, bool shift)
            {
                if (!Active) { Set.Clear(); if (Layers.Selected >= 0) Set.Add(Layers.Selected); }
                on = Here();
                if (shift && Layers.Selected >= 0)
                {
                    // A range from the selected layer, which stays the primary (the anchor).
                    for (int i = Math.Min(Layers.Selected, at); i <= Math.Max(Layers.Selected, at); i++) Set.Add(i);
                }
                else if (ctrl && Layers.Selected >= 0)
                {
                    if (Set.Contains(at) && Set.Count > 1) { Set.Remove(at); if (Layers.Selected == at) Layers.Selected = Set.Min(); }
                    else { Set.Add(at); Layers.Selected = at; }
                }
                else { Set.Clear(); Set.Add(at); Layers.Selected = at; }
            }

            public static void All(int n)
            {
                on = Here();
                Set.Clear();
                for (int i = 0; i < n; i++) Set.Add(i);
                Layers.Selected = n > 0 ? 0 : -1;
            }
        }

        internal static class Reference
        {
            public const int Tool = 6;
            public static string Source;
            public static float X, Y, Scale = 1f, Opacity = 0.5f;
            /// <summary>Stretch: width and height multipliers on top of Scale, 1 = the image's own shape.</summary>
            public static float SX = 1f, SY = 1f;
            /// <summary>The chain between width and height: linked keeps the proportions, unlinked lets
            /// the corners and the Width / Height sliders change each on its own.</summary>
            public static bool Linked = true;
            private static float sx0, sy0, u0, v0;
            /// <summary>Turn in degrees (clockwise on an unturned view) about the image centre; FlipX mirrors it.</summary>
            public static float Rot;
            public static bool FlipX;
            public static bool Shown = true;
            /// <summary>The transform drag in progress: 0 none, 1 move, 2 scale (a corner), 3 turn (outside the image).</summary>
            private static int mode;
            private static float scale0, rot0, dist0, ang0;
            private static Vector2 centre0;
            private static RectTransform frame;
            private static Texture2D tex;
            private static RawImage img;
            private static string loadedFor, texFor;
            private static Vector2 grab;

            public static bool Loaded => tex != null;
            public static string Size => tex != null ? tex.width + " x " + tex.height + " px" : "none";

            private static string SidecarPath() =>
                KanimStudio.ModRoot == null || KanimStudio.Name == null ? null
                : System.IO.Path.Combine(System.IO.Path.Combine(KanimStudio.ModRoot, "livedev-defs"), KanimStudio.Name + ".reference");

            /// <summary>Reads the project's sidecar when the open project changes.</summary>
            public static void Ensure()
            {
                string want = KanimStudio.ModRoot + "|" + KanimStudio.Name;
                if (want == loadedFor) return;
                loadedFor = want;
                Source = null; X = Y = 0f; Scale = 1f; Opacity = 0.5f; Shown = true; Rot = 0f; FlipX = false; SX = SY = 1f; Linked = true; ViewOpts.RefFront = false;
                string path = SidecarPath();
                if (path == null || !System.IO.File.Exists(path)) return;
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                try
                {
                    foreach (string line in System.IO.File.ReadAllLines(path))
                    {
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                        float.TryParse(v, System.Globalization.NumberStyles.Float, inv, out float f);
                        if (k == "source") Source = v.Length > 0 ? v : null;
                        else if (k == "x") X = f;
                        else if (k == "y") Y = f;
                        else if (k == "scale" && f > 0f) Scale = f;
                        else if (k == "opacity") Opacity = Mathf.Clamp01(f);
                        else if (k == "shown") Shown = v != "0";
                        else if (k == "rot") Rot = f;
                        else if (k == "sx" && f > 0f) SX = f;
                        else if (k == "sy" && f > 0f) SY = f;
                        else if (k == "linked") Linked = v != "0";
                        else if (k == "flip") FlipX = v == "1";
                        else if (k == "front") ViewOpts.RefFront = v == "1";
                    }
                }
                catch (Exception ex) { LiveLog.Write("studio reference: " + path + " not read: " + ex.Message); }
            }

            public static void Save()
            {
                string path = SidecarPath();
                if (path == null) return;
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                try
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                    System.IO.File.WriteAllText(path, "# studio reference image: drawn behind the kanim (over it with front=1), never exported\n"
                        + "source=" + (Source ?? "") + "\nx=" + X.ToString("0.###", inv) + "\ny=" + Y.ToString("0.###", inv)
                        + "\nscale=" + Scale.ToString("0.####", inv) + "\nopacity=" + Opacity.ToString("0.###", inv) + "\nshown=" + (Shown ? 1 : 0)
                        + "\nrot=" + Rot.ToString("0.###", inv) + "\nflip=" + (FlipX ? 1 : 0)
                        + "\nsx=" + SX.ToString("0.####", inv) + "\nsy=" + SY.ToString("0.####", inv) + "\nlinked=" + (Linked ? 1 : 0) + "\nfront=" + (ViewOpts.RefFront ? 1 : 0) + "\n");
                }
                catch (Exception ex) { LiveLog.Write("studio reference: " + path + " not written: " + ex.Message); }
            }

            /// <summary>Loads <paramref name="path"/> as the reference (placement kept); null when it loaded.</summary>
            public static string Load(string path)
            {
                Ensure();
                if (KanimStudio.Name == null) return "open a project first";
                if (string.IsNullOrWhiteSpace(path)) return "pick an image";
                // The file list and a typed path give C:\... (FileBrowse.Win); a '/'-path process reads it at /mnt/<letter>/...
                path = ToolPaths.Local(path);
                if (!System.IO.File.Exists(path)) return "no file " + path;
                Texture2D t;
                try { t = KanimPaint.Decode(System.IO.File.ReadAllBytes(path)); }
                catch (Exception ex) { return "not read: " + ex.Message; }
                if (t == null) return "not a readable PNG or JPEG: " + path;
                Drop();
                tex = Prepare(t);
                Source = texFor = path;
                Shown = true;
                Save();
                LiveLog.Write("studio reference: loaded " + path + " (" + Size + ")");
                return null;
            }

            public static void Clear()
            {
                Ensure();
                Drop();
                Source = null; texFor = null;
                if (Sai.ViewTool == Tool) Sai.ViewTool = 0;
                Save();
            }

            private static Texture2D Prepare(Texture2D t)
            {
                t.wrapMode = TextureWrapMode.Clamp;
                t.filterMode = FilterMode.Bilinear;
                return t;
            }

            private static void Drop()
            {
                if (tex != null) UnityEngine.Object.Destroy(tex);
                tex = null;
            }

            /// <summary>The anim-space point under the screen point <paramref name="mouse"/> (the inverse of the matrix).</summary>
            private static bool AnimAt(KBatchedAnimController c, Vector2 mouse, out Vector2 at)
            {
                Matrix2x3 m = c.GetTransformMatrix();
                Vector2 w = mouse - new Vector2(Screen.width / 2f, Screen.height / 2f) - new Vector2(m.m02, m.m12);
                float det = m.m00 * m.m11 - m.m01 * m.m10;
                at = Vector2.zero;
                if (Mathf.Abs(det) < 1e-12f) return false;
                at = new Vector2((m.m11 * w.x - m.m01 * w.y) / det, (-m.m10 * w.x + m.m00 * w.y) / det);
                return true;
            }

            /// <summary>The tool panel's rebuild key: what its buttons show.</summary>
            public static string Key()
            {
                Ensure();
                return (tex != null) + "/" + Shown + "/" + FlipX + "/" + Linked + "/" + (Source ?? "-");
            }

            /// <summary>SAI's tool options for the reference tool: the file,
            /// Load... (the dialog's file list), Hide, Flip H, Opacity, Scale, Rotation, Reset and Clear.</summary>
            public static void Options(KanimStudioScreen s, RectTransform panel)
            {
                Ensure();
                bool loaded = tex != null;
                RectTransform fr = Sai.HRow(panel, 18f, 2f);
                Sai.Txt(fr, loaded ? System.IO.Path.GetFileName(Source) + "  " + Size : Source != null ? "file gone: " + System.IO.Path.GetFileName(Source) : "no image", 0f).fontSize = 11;
                RectTransform ar = Sai.HRow(panel, 20f, 2f);
                Sai.Btn(ar, "Load...", () => s.AskReference(), 56f);
                Sai.Btn(ar, Shown ? "Hide" : "Show", loaded ? () => { Shown = !Shown; Save(); Paint.Sync(s); } : (System.Action)null, 48f);
                Sai.Btn(ar, "Flip H", loaded ? () => { FlipX = !FlipX; Save(); Paint.Sync(s); } : (System.Action)null, 50f, FlipX);
                Sai.Slider(panel, "Opacity", 0f, 100f, 1f, () => Opacity * 100f, v => Opacity = v / 100f, v => Save(), v => $"{v:0}%");
                RectTransform cr = Sai.HRow(panel, 22f, 2f);
                Icons.IconBtn(cr, Linked ? "chain" : "unchain", () => { Linked = !Linked; Save(); Paint.Sync(s); }, 22f, Linked);
                Sai.Txt(cr, Linked ? "Width and height linked" : "Width and height free", 0f).fontSize = 11;
                Sai.Slider(panel, "Width", 2f, 800f, 1f, () => Scale * SX * 100f, v => SetSize(v / 100f, true), v => Save(), v => $"{v:0}%");
                Sai.Slider(panel, "Height", 2f, 800f, 1f, () => Scale * SY * 100f, v => SetSize(v / 100f, false), v => Save(), v => $"{v:0}%");
                Sai.Slider(panel, "Rotation", -180f, 180f, 1f, () => Rot, v => Rot = v, v => Save(), v => $"{v:0} deg");
                RectTransform rr = Sai.HRow(panel, 20f, 2f);
                Sai.Btn(rr, "Reset", loaded ? () => { X = Y = 0f; Scale = 1f; SX = SY = 1f; Rot = 0f; FlipX = false; Save(); Paint.Sync(s); } : (System.Action)null, 50f);
                Sai.Btn(rr, "Clear", loaded || Source != null ? () => { Clear(); Sai.ViewTool = Tool; Paint.Sync(s); } : (System.Action)null, 50f);
                Sai.Btn(rr, "In front", loaded ? () => { ViewOpts.RefFront = !ViewOpts.RefFront; Save(); Paint.Sync(s); } : (System.Action)null, 60f, ViewOpts.RefFront);
            }

            private static float Wid() => tex.width * Scale * SX;
            private static float Hgt() => tex.height * Scale * SY;

            /// <summary>Width or height as a fraction of the image's own (Scale times SX or SY), about the centre: linked moves
            /// both by the same factor, unlinked only the one.</summary>
            private static void SetSize(float to, bool width)
            {
                float now = Scale * (width ? SX : SY);
                if (now <= 0f || to <= 0f) return;
                if (Linked) Rescale(Scale * to / now);
                else if (width) Restretch(to / Scale, SY);
                else Restretch(SX, to / Scale);
            }

            /// <summary>Sets the stretch about the image centre.</summary>
            private static void Restretch(float sx, float sy)
            {
                if (tex == null) { SX = sx; SY = sy; return; }
                Vector2 c = Centre();
                SX = sx; SY = sy;
                X = c.x; Y = c.y + Hgt() / 2f;
            }

            /// <summary>Sets the scale about the image centre (the slider, like a corner drag, keeps the centre still).</summary>
            private static void Rescale(float to)
            {
                if (tex == null) { Scale = to; return; }
                Vector2 c = Centre();
                Scale = to;
                X = c.x; Y = c.y + Hgt() / 2f;
            }

            /// <summary>The image centre in anim space (X, Y is the bottom centre of the upright image; anim y runs down).</summary>
            private static Vector2 Centre() => new Vector2(X, Y - Hgt() / 2f);

            /// <summary>The anim-space point at image-relative (u, v) from the centre, u right and v down, turned and
            /// flipped as the image is.</summary>
            private static Vector2 Corner(Vector2 c, float u, float v)
            {
                if (FlipX) u = -u;
                float a = Rot * Mathf.Deg2Rad, cs = Mathf.Cos(a), sn = Mathf.Sin(a);
                return c + new Vector2(u * cs - v * sn, u * sn + v * cs);
            }

            private static Vector2 ScreenOf(KBatchedAnimController c, Vector2 p)
            {
                Vector3 w = c.GetTransformMatrix() * new Vector3(p.x, p.y, 0f);
                return new Vector2(w.x, w.y) + new Vector2(Screen.width / 2f, Screen.height / 2f);
            }

            private static bool Shift => UnityEngine.Input.GetKey(KeyCode.LeftShift) || UnityEngine.Input.GetKey(KeyCode.RightShift);

            /// <summary>The transform tool's press (SAI's / Photoshop's free transform): within 12 px of a corner scales
            /// about the centre, inside the image moves it, outside turns it about the centre.</summary>
            public static void Down(Vector2 mouse)
            {
                KBatchedAnimController c = KanimStudio.Preview;
                mode = 0;
                if (tex == null) { KanimStudio.Last = "reference: load an image first (View > Reference Image...)"; return; }
                if (c == null || !AnimAt(c, mouse, out Vector2 at)) return;
                Vector2 ctr = Centre();
                float hw = Wid() / 2f, hh = Hgt() / 2f;
                centre0 = ctr; scale0 = Scale; rot0 = Rot;
                dist0 = Mathf.Max(1e-3f, (at - ctr).magnitude);
                ang0 = Mathf.Atan2(at.y - ctr.y, at.x - ctr.x) * Mathf.Rad2Deg;
                {
                    // The press in image space: undo the turn and the flip.
                    Vector2 d = at - ctr;
                    float a = -Rot * Mathf.Deg2Rad;
                    float u = d.x * Mathf.Cos(a) - d.y * Mathf.Sin(a), v = d.x * Mathf.Sin(a) + d.y * Mathf.Cos(a);
                    sx0 = SX; sy0 = SY; u0 = Mathf.Max(1e-3f, Mathf.Abs(u)); v0 = Mathf.Max(1e-3f, Mathf.Abs(v));
                }
                foreach (Vector2 k in new[] { new Vector2(-hw, -hh), new Vector2(hw, -hh), new Vector2(hw, hh), new Vector2(-hw, hh) })
                    if ((ScreenOf(c, Corner(ctr, k.x, k.y)) - mouse).magnitude <= 12f) { mode = 2; return; }
                // A side's middle handle (Photoshop's free transform): 4 width, 5 height.
                foreach (Vector2 k in new[] { new Vector2(-hw, 0f), new Vector2(hw, 0f), new Vector2(0f, -hh), new Vector2(0f, hh) })
                    if ((ScreenOf(c, Corner(ctr, k.x, k.y)) - mouse).magnitude <= 12f) { mode = k.y == 0f ? 4 : 5; return; }
                if (u0 <= hw && v0 <= hh) { mode = 1; grab = at - new Vector2(X, Y); }
                else mode = 3;
            }

            public static void Drag(Vector2 mouse)
            {
                KBatchedAnimController c = KanimStudio.Preview;
                if (tex == null || c == null || mode == 0 || !AnimAt(c, mouse, out Vector2 at)) return;
                if (mode == 1) { X = at.x - grab.x; Y = at.y - grab.y; return; }
                if (mode == 2 || mode == 4 || mode == 5)
                {
                    Vector2 d = at - centre0;
                    float a = -Rot * Mathf.Deg2Rad;
                    float u = Mathf.Abs(d.x * Mathf.Cos(a) - d.y * Mathf.Sin(a)), v = Mathf.Abs(d.x * Mathf.Sin(a) + d.y * Mathf.Cos(a));
                    if (Linked)
                        // Linked: any handle scales both, a corner by its distance, a side along its own axis.
                        Scale = Mathf.Clamp(scale0 * (mode == 2 ? (at - centre0).magnitude / dist0 : mode == 4 ? u / u0 : v / v0), 0.02f, 20f);
                    else
                    {
                        // Unlinked: a side stretches its axis, a corner both axes each on its own.
                        if (mode != 5) SX = Mathf.Clamp(sx0 * u / u0, 0.02f, 20f);
                        if (mode != 4) SY = Mathf.Clamp(sy0 * v / v0, 0.02f, 20f);
                    }
                }
                else
                {
                    float r = rot0 + Mathf.DeltaAngle(ang0, Mathf.Atan2(at.y - centre0.y, at.x - centre0.x) * Mathf.Rad2Deg);
                    if (Shift) r = Mathf.Round(r / 15f) * 15f;
                    Rot = Mathf.DeltaAngle(0f, r);
                }
                // Scale and turn keep the centre where it was.
                X = centre0.x; Y = centre0.y + Hgt() / 2f;
            }

            public static void Up()
            {
                int was = mode;
                mode = 0;
                if (tex == null || was == 0) return;
                Save();
                KanimStudio.Last = FormattableString.Invariant($"reference at {X:0}, {Y:0} anim units, {Scale * 100f:0}% (w {SX * 100f:0}%, h {SY * 100f:0}%), {Rot:0} deg");
            }

            /// <summary>From the screen's Update: places the image behind the kanim, over the paper.</summary>
            public static void Tick(KanimStudioScreen screen)
            {
                Ensure();
                if (Source != texFor)
                {
                    texFor = Source;
                    Drop();
                    if (Source != null && System.IO.File.Exists(Source))
                    {
                        try { Texture2D t = KanimPaint.Decode(System.IO.File.ReadAllBytes(Source)); if (t != null) tex = Prepare(t); }
                        catch (Exception ex) { LiveLog.Write("studio reference: " + Source + " not read: " + ex.Message); }
                    }
                }
                KBatchedAnimController c = KanimStudio.Preview;
                bool want = tex != null && Shown && c != null && screen.centre != null;
                if (!want) { if (img != null) img.gameObject.SetActive(false); if (frame != null) frame.gameObject.SetActive(false); return; }
                if (img == null || img.transform.parent != screen.centre)
                {
                    if (img != null) Destroy(img.gameObject);
                    var go = new GameObject("reference", typeof(RectTransform));
                    go.layer = 5;
                    go.transform.SetParent(screen.centre, false);
                    img = go.AddComponent<RawImage>();
                    img.raycastTarget = false;
                }
                img.gameObject.SetActive(true);
                Transform paper = screen.centre.Find("paper");
                if (paper != null) paper.SetAsFirstSibling();
                // Behind the kanim (just over the paper), or over it when brought to the front (ViewOpts.RefFront); the
                // transform frame and the ports overlay still go over it (they set themselves last after this).
                if (ViewOpts.RefFront) { if (img.transform.GetSiblingIndex() != screen.centre.childCount - 1) img.transform.SetAsLastSibling(); }
                else if (img.transform.GetSiblingIndex() != (paper != null ? 1 : 0)) img.transform.SetSiblingIndex(paper != null ? 1 : 0);
                img.texture = tex;
                img.color = new Color(1f, 1f, 1f, Opacity);
                float hw = Wid() / 2f, hh = Hgt() / 2f;
                Vector2 ctr = Centre();
                if (!Local(screen, c, Corner(ctr, -hw, hh), out Vector2 bl) || !Local(screen, c, Corner(ctr, hw, hh), out Vector2 br)
                    || !Local(screen, c, Corner(ctr, -hw, -hh), out Vector2 tl))
                { img.gameObject.SetActive(false); if (frame != null) frame.gameObject.SetActive(false); return; }
                Vector2 ax = br - bl, ay = tl - bl;
                RectTransform rt = img.rectTransform;
                rt.anchorMin = rt.anchorMax = screen.centre.pivot;
                rt.pivot = Vector2.zero;
                rt.sizeDelta = new Vector2(ax.magnitude, ay.magnitude);
                rt.anchoredPosition = bl;
                rt.localRotation = Quaternion.Euler(0f, 0f, Mathf.Atan2(ax.y, ax.x) * Mathf.Rad2Deg);
                // A flipped view mirrors the image: the second axis then runs against the first's left normal.
                rt.localScale = new Vector3(1f, ax.x * ay.y - ax.y * ay.x < 0f ? -1f : 1f, 1f);
                Frame(screen, rt);
            }

            /// <summary>The transform tool's box over everything on the desk: the image's outline and its four corner
            /// handles, shown while the tool is picked.</summary>
            private static void Frame(KanimStudioScreen screen, RectTransform rt)
            {
                if (Sai.ViewTool != Tool) { if (frame != null) frame.gameObject.SetActive(false); return; }
                if (frame == null || frame.parent != screen.centre)
                {
                    if (frame != null) Destroy(frame.gameObject);
                    var go = new GameObject("reference-frame", typeof(RectTransform));
                    go.layer = 5;
                    frame = (RectTransform)go.transform;
                    frame.SetParent(screen.centre, false);
                    var line = new Color(0.31f, 0.55f, 0.95f, 0.95f);
                    void Part(Vector2 min, Vector2 max, Vector2 size, Color col)
                    {
                        var p = new GameObject("part", typeof(RectTransform));
                        p.layer = 5;
                        var prt = (RectTransform)p.transform;
                        prt.SetParent(frame, false);
                        prt.anchorMin = min; prt.anchorMax = max; prt.pivot = new Vector2(0.5f, 0.5f);
                        prt.anchoredPosition = Vector2.zero; prt.sizeDelta = size;
                        var im = p.AddComponent<Image>();
                        im.color = col; im.raycastTarget = false;
                    }
                    Part(new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0f, 1.5f), line);
                    Part(new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0f, 1.5f), line);
                    Part(new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(1.5f, 0f), line);
                    Part(new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(1.5f, 0f), line);
                    foreach (Vector2 k in new[] { Vector2.zero, Vector2.right, Vector2.up, Vector2.one })
                    {
                        Part(k, k, new Vector2(11f, 11f), line);
                        Part(k, k, new Vector2(7f, 7f), Color.white);
                    }
                    foreach (Vector2 k in new[] { new Vector2(0.5f, 0f), new Vector2(0.5f, 1f), new Vector2(0f, 0.5f), new Vector2(1f, 0.5f) })
                    {
                        Part(k, k, new Vector2(9f, 9f), line);
                        Part(k, k, new Vector2(5f, 5f), Color.white);
                    }
                }
                frame.gameObject.SetActive(true);
                frame.anchorMin = rt.anchorMin; frame.anchorMax = rt.anchorMax; frame.pivot = rt.pivot;
                frame.sizeDelta = rt.sizeDelta; frame.anchoredPosition = rt.anchoredPosition;
                frame.localRotation = rt.localRotation; frame.localScale = rt.localScale;
                frame.SetAsLastSibling();
            }

            /// <summary>An anim-space point in the desk's local (pivot-relative) space, through the controller's matrix.</summary>
            private static bool Local(KanimStudioScreen screen, KBatchedAnimController c, Vector2 p, out Vector2 local)
            {
                Vector3 w = c.GetTransformMatrix() * new Vector3(p.x, p.y, 0f);
                return RectTransformUtility.ScreenPointToLocalPointInRectangle(screen.centre, new Vector2(w.x, w.y) + new Vector2(Screen.width / 2f, Screen.height / 2f), null, out local);
            }
        }

        internal static class Guide
        {
            private static RectTransform paper;
            private static Image[] edges;
            private static string targeted;

            public static void Tick(KanimStudioScreen screen)
            {
                KBatchedAnimController c = KanimStudio.Preview;
                int at = Layers.Selected;
                bool want = c != null && at >= 0 && screen.centre != null;
                if (want)
                {
                    string key = "g2|" + c.GetInstanceID() + "|" + KanimStudio.PreviewBank + "|" + Layers.Frame + "|" + at + "|" + (KanimPaint.Current?.Page != null ? KanimPaint.Current.Page.GetInstanceID() : 0);
                    // A studio action's fresh reload (KanimStudio.Save: KanimReloader.Reload fresh) makes new page textures and
                    // rebinds the same controller, so the target is only aimed while its page is still one the batch draws.
                    List<Texture2D> drawn = KanimPaint.Current?.Page != null ? KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID)?.textures : null;
                    bool aimed = KanimPaint.Current != null && KanimPaint.Current.Controller == c && (KanimPaint.Current.Element == at || MultiSel.Has(KanimPaint.Current.Element)) && KanimScrub.Holds(c)
                        && drawn != null && drawn.Contains(KanimPaint.Current.Page);
                    // Play (Timeline.PlayStop) releases the hold with the selection unchanged: let it play and hide the
                    // guide. Re-holding here every tick undid Play the next frame (the kanim never moved).
                    // A new selection, frame or bank changes the key and holds again.
                    if (!KanimScrub.Holds(c) && key == targeted) want = false;
                    else if (!aimed || key != targeted)
                    {
                        if (!KanimScrub.Holds(c)) { KanimScrub.Hold(c); Layers.Frame = Math.Max(0, KanimScrub.Frame); }
                        targeted = key;
                        string why = aimed ? null : KanimPaint.Begin(c, at);
                        if (why != null) { want = false; KanimStudio.Last = "layer " + at + " cannot be painted: " + why; LiveLog.Write("studio guide: " + KanimStudio.Last); }
                    }
                }
                // Stencil clip for the UI kanim (the desk's Mask): KBatchedAnimCanvasRenderer sets compare and op from
                // the Mask (KBatchedAnimCanvasRenderer) but never the stencil reference, which stays 0 so
                // "Equal" passes everywhere; the desk's Mask writes 1.
                if (screen.kanim != null && screen.kanim.GetComponent<KBatchedAnimCanvasRenderer>() is KBatchedAnimCanvasRenderer kcr && kcr.canvass != null)
                {
                    if (kcr.compare != UnityEngine.Rendering.CompareFunction.Equal) ((IMaskable)kcr).RecalculateMasking();
                    Material km = kcr.canvass.materialCount > 0 ? kcr.canvass.GetMaterial(0) : null;
                    if (km != null && km.GetInt("_Stencil") != 1) { km.SetInt("_Stencil", 1); km.SetInt("_StencilReadMask", 255); }
                }
                if (want && KanimPaint.Current != null && Corners(screen, out Vector2 min, out Vector2 max))
                {
                    if (paper == null || paper.Find("checker") == null) Make(screen);
                    paper.gameObject.SetActive(true);
                    // The move tool's drag shows as the paper following the cursor until the drop writes it.
                    paper.offsetMin = min + Sai.MoveDelta; paper.offsetMax = max + Sai.MoveDelta;
                    var check = paper.Find("checker").GetComponent<RawImage>();
                    check.enabled = Sai.Checker;
                    RectInt r = KanimPaint.Current.Rect;
                    // One checker square per 4 texels, so it scales with the zoom like SAI's.
                    check.uvRect = new UnityEngine.Rect(0, 0, Mathf.Max(1f, r.width / 4f), Mathf.Max(1f, r.height / 4f));
                    // SAI shows hard texels when zoomed in and smooths only below 100%:
                    // point filtering at one or more screen pixels per texel, bilinear below.
                    float perTexel = Mathf.Max(max.x - min.x, max.y - min.y) / Mathf.Max(1, Mathf.Max(r.width, r.height));
                    FilterMode fm = perTexel >= 0.999f ? FilterMode.Point : FilterMode.Bilinear;
                    if (KanimPaint.Current.Page.filterMode != fm) KanimPaint.Current.Page.filterMode = fm;
                }
                else if (paper != null) paper.gameObject.SetActive(false);
            }

            private static bool Corners(KanimStudioScreen screen, out Vector2 min, out Vector2 max)
            {
                min = new Vector2(float.MaxValue, float.MaxValue); max = new Vector2(float.MinValue, float.MinValue);
                RectInt r = KanimPaint.Current.Rect;
                Vector2 half = new Vector2(Screen.width / 2f, Screen.height / 2f);
                foreach (var (x, y) in new[] { (r.xMin, r.yMin), (r.xMax - 1, r.yMin), (r.xMin, r.yMax - 1), (r.xMax - 1, r.yMax - 1) })
                {
                    if (!KanimPaint.TexelToWorld(x, y, out Vector2 w)) return false;
                    if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(screen.centre, w + half, null, out Vector2 local)) return false;
                    min = Vector2.Min(min, local); max = Vector2.Max(max, local);
                }
                // From local (pivot-relative) to offsets from the bottom-left anchor; pad half a texel each way.
                Vector2 pad = (max - min) / Mathf.Max(1, Mathf.Max(r.width - 1, r.height - 1)) * 0.5f;
                Vector2 origin = screen.centre.rect.min;
                min = min - origin - pad; max = max - origin + pad;
                return true;
            }

            private static void Make(KanimStudioScreen screen)
            {
                if (paper != null) Destroy(paper.gameObject);
                // SAI's paper: white, with the transparency checker over it (Canvas > Paper switches it off).
                paper = Box(screen.centre, "paper", Color.white, Vector2.zero, Vector2.zero, Vector2.zero, Vector2.zero);
                paper.GetComponent<Image>().raycastTarget = false;
                paper.SetAsFirstSibling();
                RectTransform bg = Sai.Node(paper, "checker");
                Fill(bg, 0, 0, 0, 0);
                var check = bg.gameObject.AddComponent<RawImage>();
                check.texture = Sai.CheckerTexture();
                check.raycastTarget = false;
                edges = new Image[4];
                var spans = new[] { (Vector2.zero, new Vector2(1, 0), new Vector2(0, -1), new Vector2(0, 0)), (new Vector2(0, 1), Vector2.one, new Vector2(0, 0), new Vector2(0, 1)),
                                    (Vector2.zero, new Vector2(0, 1), new Vector2(-1, -1), new Vector2(0, 1)), (new Vector2(1, 0), Vector2.one, new Vector2(0, -1), new Vector2(1, 1)) };
                for (int i = 0; i < 4; i++)
                {
                    RectTransform e = Box(paper, "edge", Skin.Shadow, spans[i].Item1, spans[i].Item2, spans[i].Item3, spans[i].Item4);
                    edges[i] = e.GetComponent<Image>();
                    edges[i].raycastTarget = false;
                }
            }
        }

        /// <summary>
        /// PORTS: the building's footprint and its conduit, power and logic ports, placed on the
        /// canvas over the kanim and saved as the sidecar &lt;mod&gt;/livedev-defs/&lt;kanim&gt;.building.yaml
        /// (<see cref="KanimPorts"/>). Pick a kind and In / Out, then click a footprint cell on the canvas: a click adds
        /// the port, a second click on it removes it. The grid is drawn in the kanim's own space: one cell is 200 anim
        /// units (KBatchedAnimController.animScale 0.005, KBatchedAnimController), the anim origin sits at the
        /// bottom centre of the origin cell, half a cell right for an even width (BuildingDef.GetVisualizerOffset,
        /// BuildingDef), and anim y runs down (the -animScale y scale, KBatchedAnimController).
        /// </summary>
        /// <summary>The PORTS panel's Data view: the core BuildingDef values (<see cref="KanimBuildData"/>), each a
        /// label, a text box (typed, set on end of edit) and -/+ step buttons, saved into the same sidecar as the ports.</summary>
        internal static class DataView
        {
            public static bool Open;

            public static void Fill(KanimStudioScreen screen, RectTransform content, KanimPorts.Def def)
            {
                RectTransform row = Sai.HRow(content, 16f, 3f);
                Sai.Btn(row, "Ports", () => { Open = false; screen.Refresh(); }, 44f, false);
                int inRow = 1;
                foreach (KanimBuildData.Field f in KanimBuildData.Fields)
                {
                    if (inRow == 3) { row = Sai.HRow(content, 16f, 3f); inRow = 0; }
                    Cell(screen, row, def, f);
                    inRow++;
                }
            }

            private static void Cell(KanimStudioScreen screen, RectTransform row, KanimPorts.Def def, KanimBuildData.Field f)
            {
                string problem = KanimBuildData.Problem(def.Building, f);
                TextMeshProUGUI label = Sai.Txt(row, f.Label, 50f);
                if (problem != null) label.color = new Color(0.70f, 0.10f, 0.08f, 1f);
                TMP_InputField input = Input(row, KanimBuildData.Get(def.Building, f));
                LayoutElement le = input.GetComponent<LayoutElement>();
                le.minHeight = le.preferredHeight = 16f;
                le.minWidth = le.preferredWidth = 58f;
                le.flexibleWidth = 0f;
                input.textComponent.fontSize = 12;
                input.textComponent.enableWordWrapping = false;
                input.onEndEdit.AddListener(text =>
                {
                    if (text != KanimBuildData.Get(def.Building, f)) Apply(screen, def, f, text);
                    if (input != null) input.SetTextWithoutNotify(KanimBuildData.Get(def.Building, f));
                });
                Sai.Btn(row, "-", () => Apply(screen, def, f, KanimBuildData.Stepped(def.Building, f, -1)), 15f);
                Sai.Btn(row, "+", () => Apply(screen, def, f, KanimBuildData.Stepped(def.Building, f, +1)), 15f);
            }

            private static void Apply(KanimStudioScreen screen, KanimPorts.Def def, KanimBuildData.Field f, string value)
            {
                string old = KanimBuildData.Get(def.Building, f);
                string refused = KanimBuildData.Set(def.Building, f, value);
                if (refused == null && KanimBuildData.Problem(def.Building, f) is string bad)
                {
                    KanimBuildData.Set(def.Building, f, old);
                    refused = bad + ", kept " + old;
                }
                string r = refused ?? KanimPorts.Save(KanimStudio.ModRoot, def);
                string problem = refused == null && r == null ? KanimBuildData.Problem(def.Building, f) : null;
                KanimStudio.Last = r ?? ("data: " + f.Key + " = " + KanimBuildData.Get(def.Building, f) + (problem != null ? " (! " + problem + ")" : ""));
                LiveLog.Write("studio data: " + KanimStudio.Last);
                screen.Refresh();
            }
        }

        internal static class Ports
        {
            public const int Tool = 5;
            public const float Cell = 200f;
            private static RectTransform content, overlay;
            private static string shown, loadedFor, drawn;
            private static KanimPorts.Def def;
            private static string kind = "liquid", dir = "in";
            private static readonly List<(RectTransform rt, Vector2 min, Vector2 max)> items = new List<(RectTransform, Vector2, Vector2)>();

            private static Color KindColour(string k) =>
                k == "gas" ? new Color(0.66f, 0.83f, 0.44f, 1f) : k == "liquid" ? new Color(0.31f, 0.56f, 0.88f, 1f)
                : k == "solid" ? new Color(0.78f, 0.60f, 0.31f, 1f) : k == "power" ? new Color(0.91f, 0.78f, 0.25f, 1f)
                : new Color(0.31f, 0.75f, 0.48f, 1f);

            private static string Cap(string k) => char.ToUpperInvariant(k[0]) + k.Substring(1);

            /// <summary>The open project's footprint in cells (1 x 1 with no sidecar).</summary>
            public static (int w, int h) Footprint()
            {
                Ensure();
                return def != null ? (Math.Max(1, def.W), Math.Max(1, def.H)) : (1, 1);
            }

            /// <summary>Loads the project's sidecar when the open project changes.</summary>
            private static void Ensure()
            {
                string want = KanimStudio.ModRoot + "|" + KanimStudio.Name;
                if (want == loadedFor) return;
                loadedFor = want;
                def = null;
                if (KanimStudio.ModRoot == null || KanimStudio.Name == null) return;
                def = KanimPorts.Load(KanimStudio.ModRoot, KanimStudio.Name, out string err);
                if (err != null) { KanimStudio.Last = err; LiveLog.Write("studio ports: " + err); }
            }

            public static void Sync(KanimStudioScreen screen)
            {
                if (content == null)
                {
                    Transform panel = screen.transform.Find("timeline/PORTS/body");
                    if (panel == null) return;
                    content = Sai.Node(panel, "ports-list");
                    Fill(content, 3, 3, -3, -3);
                    Sai.VList(content, 0, 2f);
                    shown = null;
                }
                Ensure();
                string key = "p1|" + ViewOpts.HidePorts + "|" + GridOpt.Hide + "|" + loadedFor + "|" + kind + "|" + dir + "|" + Sai.ViewTool + "|" + DataView.Open + "|" + (def == null ? "-" : KanimPorts.Text(def));
                if (key == shown) return;
                shown = key;
                for (int i = content.childCount - 1; i >= 0; i--) Destroy(content.GetChild(i).gameObject);
                if (def == null)
                {
                    Sai.Txt(Sai.HRow(content, 18f), "open a project to place ports", 0f).color = Skin.Faint;
                    LayoutRebuilder.ForceRebuildLayoutImmediate(content);
                    return;
                }
                if (DataView.Open)
                {
                    DataView.Fill(screen, content, def);
                    LayoutRebuilder.ForceRebuildLayoutImmediate(content);
                    return;
                }
                RectTransform size = Sai.HRow(content, 18f, 4f);
                Sai.Slider(size, "Width", 1f, 8f, 1f, () => def != null ? def.W : 1f, null, v => { if (def == null) return; int w = Mathf.RoundToInt(v); if (w == def.W) return; Fit(def.W, def.H, w, def.H); def.W = w; Changed(screen, $"footprint {def.W}x{def.H}"); }, v => $"{v:0} cells", 0f);
                Sai.Slider(size, "Height", 1f, 8f, 1f, () => def != null ? def.H : 1f, null, v => { if (def == null) return; int h = Mathf.RoundToInt(v); if (h == def.H) return; Fit(def.W, def.H, def.W, h); def.H = h; Changed(screen, $"footprint {def.W}x{def.H}"); }, v => $"{v:0} cells", 0f);
                RectTransform kinds = Sai.HRow(content, 20f);
                foreach (string k in KanimPorts.Kinds)
                {
                    string pick = k;
                    Sai.Btn(kinds, Cap(k), () => { kind = pick; Sai.ViewTool = Tool; screen.Refresh(); }, 0f, Sai.ViewTool == Tool && kind == k);
                }
                RectTransform mode = Sai.HRow(content, 20f);
                Sai.Btn(mode, "In", () => { dir = "in"; Sai.ViewTool = Tool; screen.Refresh(); }, 44f, dir == "in");
                Sai.Btn(mode, "Out", () => { dir = "out"; Sai.ViewTool = Tool; screen.Refresh(); }, 44f, dir == "out");
                Sai.Btn(mode, "Place", () => { Sai.ViewTool = Sai.ViewTool == Tool ? 0 : Tool; screen.Refresh(); }, 52f, Sai.ViewTool == Tool);
                Sai.Btn(mode, "Data", () => { DataView.Open = true; screen.Refresh(); }, 48f);
                // Lit while shown: Ports shows the port marks, Grid the footprint cells (both always show while placing).
                Sai.Btn(mode, "Ports", () => { ViewOpts.HidePorts = !ViewOpts.HidePorts; screen.Refresh(); }, 44f, !ViewOpts.HidePorts);
                Sai.Btn(mode, "Grid", () => { GridOpt.Hide = !GridOpt.Hide; screen.Refresh(); }, 40f, !GridOpt.Hide);
                Sai.Txt(mode, def.Ports.Count + " port(s)", 0f);
                List<string> problems = KanimPorts.Problems(def);
                string say = problems.Count > 0 ? "! " + problems[0] + (problems.Count > 1 ? $" (+{problems.Count - 1})" : "")
                    : def.Ports.Count == 0 ? (Sai.ViewTool == Tool ? $"click a cell to add a {kind} {dir} port" : "pick a kind, then click a cell on the canvas")
                    : Listing(def);
                TextMeshProUGUI t = Sai.Txt(Sai.HRow(content, 18f), say, 0f);
                t.overflowMode = TextOverflowModes.Ellipsis;
                if (problems.Count > 0) t.color = new Color(0.70f, 0.10f, 0.08f, 1f);
                LayoutRebuilder.ForceRebuildLayoutImmediate(content);
            }

            private static string Listing(KanimPorts.Def d)
            {
                var parts = new List<string>();
                foreach (KanimPorts.Port p in KanimPorts.Sorted(d)) parts.Add((p.Kind == "logic" ? p.Id : p.Kind + " " + p.Dir) + " " + p.X + "," + p.Y);
                return string.Join("  ", parts);
            }

            /// <summary>Footprint papers follow the footprint (KanimStudio.FitFootprint); the result goes to the log.</summary>
            private static void Fit(int ow, int oh, int nw, int nh)
            {
                string r = KanimStudio.FitFootprint(ow, oh, nw, nh);
                LiveLog.Write($"studio ports: fit papers {ow}x{oh} -> {nw}x{nh}: " + (r ?? "ok") + " / " + KanimStudio.Last);
            }

            private static void Changed(KanimStudioScreen screen, string what)
            {
                string r = KanimPorts.Save(KanimStudio.ModRoot, def);
                KanimStudio.Last = r ?? "ports: " + what;
                LiveLog.Write("studio ports: " + what + ": " + (r ?? "saved"));
                screen.Refresh();
            }

            /// <summary>The place tool's click (Sai.ViewDown): the footprint cell under the mouse takes the port.</summary>
            public static void Click(KanimStudioScreen screen, Vector2 mouse)
            {
                KBatchedAnimController c = KanimStudio.Preview;
                if (def == null || c == null) { KanimStudio.Last = "ports: open a project with a symbol first"; screen.Refresh(); return; }
                Matrix2x3 m = c.GetTransformMatrix();
                float det = m.m00 * m.m11 - m.m01 * m.m10;
                if (Mathf.Abs(det) < 1e-9f) return;
                float wx = mouse.x - Screen.width / 2f - m.m02, wy = mouse.y - Screen.height / 2f - m.m12;
                float ax = (m.m11 * wx - m.m01 * wy) / det, ay = (-m.m10 * wx + m.m00 * wy) / det;
                int x = Mathf.FloorToInt(ax / Cell + 0.5f * ((def.W + 1) % 2) + 0.5f), y = Mathf.FloorToInt(-ay / Cell);
                int minX = KanimPorts.MinX(def.W);
                if (x < minX || x >= minX + def.W || y < 0 || y >= def.H)
                {
                    KanimStudio.Last = $"ports: ({x}, {y}) is outside the {def.W}x{def.H} footprint";
                    screen.Refresh();
                    return;
                }
                Changed(screen, KanimPorts.Toggle(def, kind, dir, x, y));
            }

            /// <summary>The cell (x, y) as a rectangle in anim space (y down), shrunk by <paramref name="inset"/> of a cell.</summary>
            private static (Vector2 min, Vector2 max) CellRect(int x, int y, float inset)
            {
                float x0 = (x - 0.5f * ((def.W + 1) % 2) - 0.5f) * Cell, y0 = -(y + 1) * Cell;
                return (new Vector2(x0 + inset * Cell, y0 + inset * Cell), new Vector2(x0 + (1f - inset) * Cell, y0 + (1f - inset) * Cell));
            }

            /// <summary>Draws the footprint grid and the port marks over the canvas (from the screen's Update).</summary>
            public static void Tick(KanimStudioScreen screen)
            {
                KBatchedAnimController c = KanimStudio.Preview;
                // The "ui" bank is the build-menu icon, not the building: no footprint grid or ports over it.
                bool want = def != null && c != null && screen.centre != null && KanimStudio.PreviewBank != "ui" && (Sai.ViewTool == Tool || (def.Ports.Count > 0 && !(ViewOpts.HidePorts && GridOpt.Hide)));
                if (!want) { if (overlay != null) overlay.gameObject.SetActive(false); return; }
                if (overlay == null)
                {
                    overlay = Sai.Node(screen.centre, "ports-overlay");
                    Fill(overlay, 0, 0, 0, 0);
                    drawn = null;
                }
                overlay.gameObject.SetActive(true);
                overlay.SetAsLastSibling();
                bool placing = Sai.ViewTool == Tool, grid = placing || !GridOpt.Hide, marks = placing || !ViewOpts.HidePorts;
                string key = "full|" + Sai.ViewTool + "|" + grid + "|" + marks + "|" + KanimPorts.Text(def);
                if (key != drawn)
                {
                    drawn = key;
                    items.Clear();
                    for (int i = overlay.childCount - 1; i >= 0; i--) Destroy(overlay.GetChild(i).gameObject);
                    int minX = KanimPorts.MinX(def.W);
                    for (int y = 0; y < def.H && grid; y++)
                        for (int x = minX; x < minX + def.W; x++)
                        {
                            var r = CellRect(x, y, 0f);
                            float a = x == 0 && y == 0 ? 0.22f : 0.08f;
                            RectTransform cell = Box(overlay, "cell", new Color(0.31f, 0.48f, 0.77f, Sai.ViewTool == Tool ? a : a * 0.5f), Vector2.zero, Vector2.zero, Vector2.zero, Vector2.zero);
                            cell.GetComponent<Image>().raycastTarget = false;
                            foreach (var e in new[] { (Vector2.zero, new Vector2(1, 0), new Vector2(0, 0), new Vector2(0, 1)), (new Vector2(0, 1), Vector2.one, new Vector2(0, -1), new Vector2(0, 0)),
                                                      (Vector2.zero, new Vector2(0, 1), new Vector2(0, 0), new Vector2(1, 0)), (new Vector2(1, 0), Vector2.one, new Vector2(-1, 0), new Vector2(0, 0)) })
                                Box(cell, "edge", Skin.SelEdge, e.Item1, e.Item2, e.Item3, e.Item4).GetComponent<Image>().raycastTarget = false;
                            items.Add((cell, r.min, r.max));
                        }
                    foreach (KanimPorts.Port p in marks ? def.Ports : new List<KanimPorts.Port>())
                    {
                        // Up to five kinds share a cell: each kind has its own third of the cell (gas top left... logic middle).
                        int k = Array.IndexOf(KanimPorts.Kinds, p.Kind);
                        var r = CellRect(p.X, p.Y, 0f);
                        float s = Cell / 3f;
                        Vector2 at = new Vector2(r.min.x + (k % 3) * s, r.min.y + (k / 3) * s);
                        RectTransform mark = Box(overlay, "port", p.Dir == "out" ? Skin.Shadow : Skin.Ink, Vector2.zero, Vector2.zero, Vector2.zero, Vector2.zero);
                        mark.GetComponent<Image>().raycastTarget = false;
                        RectTransform face = Box(mark, "face", KindColour(p.Kind), Vector2.zero, Vector2.one, new Vector2(2, 2), new Vector2(-2, -2));
                        face.GetComponent<Image>().raycastTarget = false;
                        // Full names, shrunk to fit the third of a cell at low zoom.
                        string kindName = p.Kind.Length > 0 ? char.ToUpperInvariant(p.Kind[0]) + p.Kind.Substring(1) : p.Kind;
                        TextMeshProUGUI t = Text(face, kindName + "\n" + (p.Dir == "out" ? "Output" : "Input"), 10, TextAlignmentOptions.Center);
                        t.enableWordWrapping = false;
                        t.enableAutoSizing = true; t.fontSizeMin = 5; t.fontSizeMax = 11;
                        t.raycastTarget = false;
                        t.color = Skin.Ink;
                        Fill(t.rectTransform, 0, 0, 0, 0);
                        items.Add((mark, at + new Vector2(s * 0.06f, s * 0.06f), at + new Vector2(s * 0.94f, s * 0.94f)));
                    }
                }
                Matrix2x3 m = c.GetTransformMatrix();
                Vector2 half = new Vector2(Screen.width / 2f, Screen.height / 2f), origin = screen.centre.rect.min;
                foreach (var it in items)
                {
                    if (it.rt == null) continue;
                    Vector2 lo = new Vector2(float.MaxValue, float.MaxValue), hi = new Vector2(float.MinValue, float.MinValue);
                    foreach (Vector2 corner in new[] { it.min, it.max, new Vector2(it.min.x, it.max.y), new Vector2(it.max.x, it.min.y) })
                    {
                        Vector3 w = m * new Vector3(corner.x, corner.y, 0f);
                        if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(screen.centre, new Vector2(w.x, w.y) + half, null, out Vector2 local)) continue;
                        lo = Vector2.Min(lo, local); hi = Vector2.Max(hi, local);
                    }
                    if (lo.x > hi.x) continue;
                    it.rt.anchorMin = it.rt.anchorMax = Vector2.zero;
                    it.rt.offsetMin = lo - origin; it.rt.offsetMax = hi - origin;
                }
            }
        }

        /// <summary>
        /// The PaintTool SAI 1.x classic shell:
        /// light grey theme, a menu bar with drop-down menus, the tool bar, two docked columns (NAVIGATOR + LAYER, and
        /// COLOUR + TOOLS + BRUSH), a grey desk holding the paper, the kanim TIMELINE + PROPERTIES docked below, and the view
        /// tab + status bar at the bottom. It also holds the widgets the panels are built from: buttons, blue value sliders,
        /// check boxes, size dots and drop-down menus. Sliders and menus are polled from the screen's Update (no new
        /// MonoBehaviour type, so the EnC watcher can add all of this to the running game). The open screen is rebuilt into
        /// this shell once (<see cref="Rebuild"/>), keeping the kanim on the canvas.
        /// </summary>
        /// <summary>The SAI 1 palette: white panels and bars, grey sliders and desk, and lavender selection.
        /// Palette changes apply through edit and continue; readonly shell fields keep their values until relaunch.</summary>
        internal static class Skin
        {
            private static Color Rgb(int v) => new Color(((v >> 16) & 255) / 255f, ((v >> 8) & 255) / 255f, (v & 255) / 255f, 1f);
            // themes. Every colour comes from Theme's current palette (White = the SAI palette above, the default).
            public static Color Face => Rgb(Theme.Pick(0xFAFAFA, 0x353A4A));
            public static Color Pane => Rgb(Theme.Pick(0xFFFFFF, 0x3E4357));
            public static Color Edge => Rgb(Theme.Pick(0xC8C8C8, 0x23262F));
            public static Color Shadow => Rgb(Theme.Pick(0x808080, 0x16181E));
            public static Color Ink => Rgb(Theme.Pick(0x000000, 0xFFFFFF));
            public static Color Faint => Rgb(Theme.Pick(0x8C8C8C, 0x8D93A8));
            public static Color Field => Rgb(Theme.Pick(0xFFFFFF, 0x2B2E3C));
            public static Color Bar => Rgb(Theme.Pick(0xC0C0C0, 0x6B4A66));
            public static Color Sel => Rgb(Theme.Pick(0xD0D0FF, 0x874566));
            public static Color SelEdge => Rgb(Theme.Pick(0x8080E0, 0xC0668F));
            public static Color Desk => Rgb(Theme.Pick(0xB0B0B0, 0x1D2028));
            public static Color Title => Rgb(Theme.Pick(0xE0E0E0, 0x2B2E3C));
            public static bool Titled(string panel) => panel == "TIMELINE" || panel == "PORTS" || panel == "PROPERTIES";
        }

        /// <summary>The studio's colour themes: "white", the SAI 1 palette and the default, and "oni-style",
        /// sampled from ONI's own main menu (a main-menu capture of: button
        /// face #3E4357, card #353A4A, lower edge #2B2E3C, Resume pink #874566, white text). View > Theme switches it; the
        /// choice is saved for every studio session in livedev-studio-theme.txt. A switch changes Sai.Version(), so the open
        /// screen rebuilds itself in the new colours and keeps its kanim. Button states are absolute colours (Tint), because
        /// Unity's tint multiplies and a dark face could never light up on hover. A new type, so EnC adds it live.</summary>
        internal static class Theme
        {
            public static readonly string[] Ids = { "white", "oni-style" };
            public static readonly string[] Names = { "White", "ONI-style" };
            private static int current = -1;

            private static string PathOf => System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, "livedev-studio-theme.txt");

            /// <summary>0 = white, 1 = oni-style.</summary>
            public static int Current
            {
                get
                {
                    if (current < 0)
                    {
                        current = 0;
                        try
                        {
                            if (System.IO.File.Exists(PathOf))
                            {
                                int k = Array.IndexOf(Ids, System.IO.File.ReadAllText(PathOf).Trim());
                                if (k >= 0) current = k;
                            }
                        }
                        catch (Exception ex) { LiveLog.Write("studio theme: read failed: " + ex.Message); }
                    }
                    return current;
                }
            }

            /// <summary>The loaded TMP font asset names (live probe).</summary>
            public static string Fonts()
            {
                var names = new List<string>();
                foreach (TMP_FontAsset f in Resources.FindObjectsOfTypeAll<TMP_FontAsset>()) names.Add(f.name);
                return string.Join(" | ", names);
            }

            public static bool Dark => Current == 1;

            /// <summary>ONI's heading font, the one on its main-menu buttons (GRAYSTROKE REGULAR SDF, found by name with the
            /// game's own Localization.GetFont, Localization). oni-style uses it on the studio's
            /// headings (menu bar, panel titles, dialog titles); White keeps the body font. A missing font keeps the body font.</summary>
            public static TextMeshProUGUI Heading(TextMeshProUGUI t, float oniSize = 0f)
            {
                if (t == null || !Dark) return t;
                TMP_FontAsset f = Localization.GetFont("GRAYSTROKE REGULAR SDF");
                if (f == null) return t;
                t.font = f;
                if (oniSize > 0f) t.fontSize = oniSize;
                return t;
            }
            public static string Id => Ids[Current];
            public static int Pick(int white, int oni) => Current == 1 ? oni : white;

            public static void Set(int k)
            {
                if (k < 0 || k >= Ids.Length || k == Current) return;
                current = k;
                try { System.IO.File.WriteAllText(PathOf, Ids[k] + "\n"); }
                catch (Exception ex) { LiveLog.Write("studio theme: save failed: " + ex.Message); }
                LiveLog.Write("LIVEDEV-STUDIO-THEME " + Ids[k]);
                KanimStudio.Last = "Theme: " + Names[k];
            }

            private static Color Mul(Color a, Color b) => new Color(a.r * b.r, a.g * b.g, a.b * b.b, a.a);
            private static Color Rgb(int v) => new Color(((v >> 16) & 255) / 255f, ((v >> 8) & 255) / 255f, (v & 255) / 255f, 1f);

            /// <summary>Sets a button's face, hover and pressed colours as absolute colours. White keeps the SAI tints it
            /// always had (<paramref name="hoverTint"/>, <paramref name="pressTint"/> times the face); oni-style lights the
            /// slate face on hover and presses to ONI's pink, as the game's own menu buttons do.</summary>
            public static void Tint(Button b, Color face, Color hoverTint, Color pressTint)
            {
                if (b == null || b.targetGraphic == null) return;
                b.targetGraphic.color = Color.white;
                ColorBlock cb = b.colors;
                cb.normalColor = face;
                cb.highlightedColor = Dark ? Color.Lerp(face, Rgb(0x6A7296), 0.55f) : Mul(face, hoverTint);
                cb.pressedColor = Dark ? Rgb(0x874566) : Mul(face, pressTint);
                cb.selectedColor = face;
                cb.disabledColor = face;
                cb.colorMultiplier = 1f;
                b.colors = cb;
                // The colors setter cross-fades (fadeDuration 0.1 s) from the default white normalColor that
                // Selectable.OnEnable applied at AddComponent; snap to the face so a new row never flashes white.
                b.targetGraphic.CrossFadeColor(cb.normalColor, 0f, true, true);
            }

            /// <summary>A drop-down or context-menu row: SAI's lavender hover on white, ONI's pink on oni-style.</summary>
            public static void TintRow(Button b)
            {
                if (b == null || b.targetGraphic == null) return;
                b.targetGraphic.color = Color.white;
                ColorBlock cb = b.colors;
                cb.normalColor = Skin.Field;
                cb.highlightedColor = Dark ? Rgb(0x874566) : Skin.Sel;
                cb.pressedColor = Dark ? Rgb(0x6B3651) : Skin.Bar;
                cb.selectedColor = Skin.Field;
                cb.disabledColor = Skin.Field;
                cb.colorMultiplier = 1f;
                b.colors = cb;
                // The colors setter cross-fades (fadeDuration 0.1 s) from the default white normalColor that
                // Selectable.OnEnable applied at AddComponent; snap to the face so a new row never flashes white.
                b.targetGraphic.CrossFadeColor(cb.normalColor, 0f, true, true);
            }

            /// <summary>The code-drawn tool icons are black-on-white pixel art; on oni-style their greys are inverted so
            /// they read on the dark faces. Coloured pixels and the transparency checker stay as drawn.</summary>
            public static void Icon(string name, Color32[] px)
            {
                if (!Dark || name == "checker" || px == null) return;
                for (int i = 0; i < px.Length; i++)
                {
                    Color32 c = px[i];
                    if (c.a == 0 || c.r != c.g || c.g != c.b) continue;
                    byte v = (byte)(255 - c.r);
                    px[i] = new Color32(v, v, v, c.a);
                }
            }
        }

        /// <summary>The docked column widths, SAI's 175 (navigator + layer) and 187 (colour + tools + brush) px. A new
        /// type, so it reaches the running studio by EnC (Sai.ColW is a const).</summary>
        /// <summary>The studio's self-heal after an EnC apply deleted live lambdas (Sai.Tick): when it last rebuilt the
        /// shell, so a slider that throws for another reason cannot rebuild it every frame.</summary>
        internal static class Heal
        {
            public static float Last = -10f;
            public static int Logged;
        }

        internal static class Dock
        {
            public static float ColA => 175f;
            // 200: the custom swatch grid's 12 columns + its scroll bar
            // need ~183 px of body, and the colour pair gets room clear of the transparent button.
            public static float ColB => 200f;

            /// <summary>Brings a shell built at an older ColB to the current width (EnC: the shell is built once).</summary>
            public static void Fit(KanimStudioScreen s)
            {
                var b = s.transform.Find("colB") as RectTransform;
                if (b == null || !b.gameObject.activeSelf || Mathf.Approximately(b.offsetMax.x, ColA + ColB)) return;
                b.offsetMax = new Vector2(ColA + ColB, b.offsetMax.y);
                if (s.centre != null) s.centre.offsetMin = new Vector2(ColA + ColB + 2f, s.centre.offsetMin.y);
                LiveLog.Write("studio dock: colB width -> " + ColB);
            }
        }

        /// <summary>
        /// SAI's navigator and tool bar widgets (livedev/sai-ref/sai-main-2.png G7/G8), our own drawing: a thin value
        /// track (label and value on top, a 1 px sunken track below, a triangle thumb at the value) and a combo (white
        /// field + drop arrow that opens a preset list). A new type, so EnC adds it live.
        /// </summary>
        internal static class Thin
        {
            private static RectTransform list, owner;
            private static int closedFrame = -1;
            private static RectTransform closedOwner;

            /// <summary>Sai.Slider (so Sai.Tick drags and refreshes it), restyled as SAI's thin navigator track.</summary>
            public static void Slider(Transform parent, string label, float min, float max, float step, Func<float> get,
                System.Action<float> live, Func<float, string> format, float width = 0f)
            {
                Sai.Slider(parent, label, min, max, step, get, live, null, format, width);
                var o = (RectTransform)parent.GetChild(parent.childCount - 1);
                o.GetComponent<Image>().color = Color.clear;
                Transform face = o.Find("face");
                face.GetComponent<Image>().color = Color.clear;
                var level = (RectTransform)face.Find("level");
                level.GetComponent<Image>().color = Color.clear;
                RectTransform dark = Box(face, "track", Skin.Shadow, Vector2.zero, new Vector2(1f, 0f), new Vector2(3, 5), new Vector2(-3, 6));
                RectTransform light = Box(face, "track-lit", Skin.Field, Vector2.zero, new Vector2(1f, 0f), new Vector2(3, 4), new Vector2(-3, 5));
                dark.GetComponent<Image>().raycastTarget = light.GetComponent<Image>().raycastTarget = false;
                dark.SetAsFirstSibling();
                light.SetAsFirstSibling();
                RectTransform tip = Sai.Node(level, "thumb");
                tip.anchorMin = tip.anchorMax = new Vector2(1f, 0f);
                tip.pivot = new Vector2(0.5f, 0f);
                tip.anchoredPosition = new Vector2(0f, -2f);
                tip.sizeDelta = new Vector2(20f, 20f);
                var ri = tip.gameObject.AddComponent<RawImage>();
                ri.texture = Icons.Get("thumb");
                ri.raycastTarget = false;
                TextMeshProUGUI[] texts = face.GetComponentsInChildren<TextMeshProUGUI>();
                for (int i = 0; i < texts.Length; i++)
                {
                    texts[i].fontSize = 11;
                    texts[i].alignment = i == 0 ? TextAlignmentOptions.TopLeft : TextAlignmentOptions.TopRight;
                    Fill(texts[i].rectTransform, 1, 0, -1, 0);
                }
                LayoutElement le = o.GetComponent<LayoutElement>();
                le.minHeight = le.preferredHeight = 24f;
            }

            /// <summary>A combo: white field, value text, drop arrow; a click lists <paramref name="items"/> under it.
            /// Returns the value text (the caller keeps it current).</summary>
            public static TextMeshProUGUI Combo(Transform row, float width, Func<(string text, System.Action act)[]> items)
            {
                RectTransform o = Box(row, "combo", Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                var le = o.gameObject.AddComponent<LayoutElement>();
                le.minWidth = le.preferredWidth = width;
                RectTransform face = Box(o, "face", Skin.Field, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                face.GetComponent<Image>().raycastTarget = false;
                TextMeshProUGUI t = Text(face, "", 12, TextAlignmentOptions.MidlineLeft);
                Fill(t.rectTransform, 4, 0, -20, 0);
                RectTransform arrow = Box(face, "arrow", Skin.Edge, new Vector2(1f, 0f), Vector2.one, new Vector2(-18, 1), new Vector2(-1, -1));
                arrow.GetComponent<Image>().raycastTarget = false;
                RectTransform pic = Sai.Node(arrow, "icon");
                pic.anchorMin = pic.anchorMax = new Vector2(0.5f, 0.5f);
                pic.sizeDelta = new Vector2(20f, 20f);
                var ri = pic.gameObject.AddComponent<RawImage>();
                ri.texture = Icons.Get("arrow");
                ri.raycastTarget = false;
                var b = o.gameObject.AddComponent<Button>();
                b.transition = Selectable.Transition.None;
                b.navigation = new Navigation { mode = Navigation.Mode.None };
                b.onClick.AddListener(() => Open(o, items()));
                return t;
            }

            private static void Open(RectTransform under, (string text, System.Action act)[] items)
            {
                // The press that closed this combo's list must not reopen it: Tick closes on mouse DOWN, the button clicks on mouse UP frames later, so the
                // old one-frame window missed. The guard holds until the next press (Tick clears it).
                if (closedOwner == under) { closedOwner = null; return; }
                Close();
                KanimStudioScreen s = Instance;
                if (s == null) return;
                Sai.CloseDrop();
                var corners = new Vector3[4];
                under.GetWorldCorners(corners);
                list = Box(s.transform, "combo-list", Skin.Shadow, Vector2.zero, Vector2.zero, Vector2.zero, Vector2.zero);
                list.pivot = new Vector2(0f, 1f);
                owner = under;
                RectTransform face = Box(list, "face", Skin.Field, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                Sai.VList(face, 1, 0f);
                float textW = 0f;
                foreach (var it in items)
                {
                    RectTransform r = Box(face, "item", Skin.Field, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                    var le = r.gameObject.AddComponent<LayoutElement>();
                    le.minHeight = le.preferredHeight = 18f;
                    var b = r.gameObject.AddComponent<Button>();
                    b.targetGraphic = r.GetComponent<Image>();
                    Theme.TintRow(b);
                    b.navigation = new Navigation { mode = Navigation.Mode.None };
                    System.Action act = it.act;
                    b.onClick.AddListener(() => { Close(); act?.Invoke(); });
                    TextMeshProUGUI t = Text(r, it.text, 12, TextAlignmentOptions.MidlineLeft);
                    Fill(t.rectTransform, 8, 0, -8, 0);
                    t.enableWordWrapping = false;
                    t.overflowMode = TextOverflowModes.Overflow;
                    if (act == null)
                    {
                        // SAI greys a command that has nothing to act on (Cancel on an empty slot)
                        b.interactable = false;
                        t.color = new Color(0.55f, 0.55f, 0.55f, 1f);
                    }
                    textW = Mathf.Max(textW, t.GetPreferredValues(it.text).x);
                }
                // Width from the longest label, not only the control it opens under (a 14 px swatch cell squeezed
                // the menu to 60 px and wrapped every label); kept on screen.
                float w = Mathf.Ceil(Mathf.Max(60f, corners[2].x - corners[0].x, textW + 18f));
                float h = 4f + 18f * items.Length;
                list.sizeDelta = new Vector2(w, h);
                var canvasRect = (RectTransform)s.transform;
                float maxX = canvasRect.rect.width > 0f ? canvasRect.rect.width : Screen.width;
                float x = Mathf.Min(corners[0].x, maxX - w - 2f);
                float y = corners[0].y - h < 2f ? corners[1].y + h : corners[0].y;
                list.anchoredPosition = new Vector2(Mathf.Max(2f, x), y);
                list.SetAsLastSibling();
            }

            public static void Close()
            {
                if (list != null) UnityEngine.Object.Destroy(list.gameObject);
                list = null;
                owner = null;
            }

            /// <summary>True when <paramref name="mouse"/> is over the expanded list (Sai.Tick then leaves its sliders alone).</summary>
            public static bool Covers(Vector2 mouse) =>
                list != null && RectTransformUtility.RectangleContainsScreenPoint(list, mouse, null);

            /// <summary>Called from Sai.Tick: a press outside the expanded list closes it.</summary>
            /// <summary>A context menu: the combo list under <paramref name="under"/> (CustomSwatches' right-click menu).</summary>
            public static void Menu(RectTransform under, (string text, System.Action act)[] items) => Open(under, items);

            public static void Tick(Vector2 mouse)
            {
                if (list == null && closedOwner != null && UnityEngine.Input.GetMouseButtonDown(0) && Time.frameCount > closedFrame) closedOwner = null;
                if (list == null || !UnityEngine.Input.GetMouseButtonDown(0) || Covers(mouse)) return;
                closedOwner = owner;
                closedFrame = Time.frameCount;
                Close();
            }

            /// <summary>Esc closes an open combo list and nothing else (a Windows combo eats its Esc). True when it did.</summary>
            public static bool EscClose()
            {
                if (list == null || !UnityEngine.Input.GetKeyDown(KeyCode.Escape)) return false;
                Close();
                return true;
            }

            /// <summary>The zoom combo's presets (percent), SAI's list order.</summary>
            public static (string text, System.Action act)[] Zooms(KanimStudioScreen s)
            {
                float[] p = { 2.56f, 3.12f, 4.16f, 6.25f, 8.33f, 12.5f, 16.66f, 25f, 33.33f, 50f, 75f, 100f, 150f, 200f, 300f, 400f, 500f, 600f, 800f, 1000f, 1200f, 1600f };
                var r = new (string, System.Action)[p.Length];
                for (int i = 0; i < p.Length; i++)
                {
                    float z = p[i];
                    r[i] = (z + "%", () => { s.zoom = z / 100f; s.ApplyView(); });
                }
                return r;
            }

            /// <summary>The rotation combo's presets (degrees).</summary>
            public static (string text, System.Action act)[] Angles(KanimStudioScreen s)
            {
                float[] p = { 180f, 135f, 90f, 45f, 0f, -45f, -90f, -135f };
                var r = new (string, System.Action)[p.Length];
                for (int i = 0; i < p.Length; i++)
                {
                    float a = p[i];
                    r[i] = (AngleText(a), () => { s.rotation = (a + 360f) % 360f; s.ApplyView(); });
                }
                return r;
            }

            /// <summary>SAI's angle text: sign and three digits, "+000°".</summary>
            public static string AngleText(float a) => (a < 0f ? "-" : "+") + Mathf.Abs(Mathf.Round(a)).ToString("000") + "°";

            /// <summary>The canvas rotation (stored 0..360) as -180..180.</summary>
            public static float Signed(float r) => r > 180f ? r - 360f : r;
        }

        /// <summary>
        /// The tool icons, drawn in code as 20 x 20 pixel art (our own drawings, laid out the way SAI's tool box is:
        /// livedev/sai-ref/sai-main-2.png), plus the tool-box widgets that show them: a square icon button, an empty
        /// slot and a named paint tile (label at the top left, icon at the bottom right). A new type, so EnC adds it live.
        /// </summary>
        internal static class Icons
        {
            private const int N = 20;
            private static readonly Dictionary<string, Texture2D> cache = new Dictionary<string, Texture2D>();
            private static Color32[] px;
            private static readonly Color32 K = new Color32(0, 0, 0, 255), G = new Color32(96, 96, 96, 255),
                L = new Color32(170, 170, 170, 255), W = new Color32(255, 255, 255, 255);

            /// <summary>The tool box's current-colour square, recoloured by Paint.Sync every frame.</summary>
            public static Image ToolColour;

            /// <summary>The icon name a texture from <see cref="Get"/> was drawn for (the tooltips read it); null if none.</summary>
            internal static string NameOf(Texture t)
            {
                if (t == null) return null;
                foreach (KeyValuePair<string, Texture2D> kv in cache)
                    if (kv.Value == t) return kv.Key.Substring(0, kv.Key.IndexOf('|'));   // the key is name|3|theme (Get)
                return null;
            }

            public static Texture2D Get(string name)
            {
                string key = name + "|3|" + Theme.Id;   // the drawing's revision + theme: a redrawn icon gets a new key
                if (cache.TryGetValue(key, out Texture2D t) && t != null) return t;
                px = new Color32[N * N];
                Draw(name);
                Theme.Icon(name, px);
                t = new Texture2D(N, N, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
                t.SetPixels32(px);
                t.Apply();
                cache[key] = t;
                return t;
            }

            // y runs down here, as in the drawings; Set flips it into the texture's bottom-up rows.
            private static void Set(int x, int y, Color32 c)
            {
                if (x >= 0 && y >= 0 && x < N && y < N) px[(N - 1 - y) * N + x] = c;
            }

            private static void Line(int x0, int y0, int x1, int y1, Color32 c, int thick = 1)
            {
                int dx = Math.Abs(x1 - x0), dy = -Math.Abs(y1 - y0), sx = x0 < x1 ? 1 : -1, sy = y0 < y1 ? 1 : -1, err = dx + dy;
                while (true)
                {
                    for (int a = 0; a < thick; a++) for (int b = 0; b < thick; b++) Set(x0 + a, y0 + b, c);
                    if (x0 == x1 && y0 == y1) break;
                    int e2 = 2 * err;
                    if (e2 >= dy) { err += dy; x0 += sx; }
                    if (e2 <= dx) { err += dx; y0 += sy; }
                }
            }

            private static void Rect(int x0, int y0, int x1, int y1, Color32 edge, Color32? fill = null)
            {
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                        if (x == x0 || x == x1 || y == y0 || y == y1) Set(x, y, edge);
                        else if (fill is Color32 f) Set(x, y, f);
            }

            /// <summary>A ring (or a disc when <paramref name="fill"/> is set) of radius r around (cx, cy), between the
            /// angles a0 and a1 in degrees, 0 = right, growing clockwise on screen.</summary>
            private static void Ring(float cx, float cy, float r, Color32 c, float a0 = 0f, float a1 = 360f, Color32? fill = null)
            {
                for (int y = 0; y < N; y++)
                    for (int x = 0; x < N; x++)
                    {
                        float dx = x + 0.5f - cx, dy = y + 0.5f - cy, d = Mathf.Sqrt(dx * dx + dy * dy);
                        float a = (Mathf.Atan2(dy, dx) * Mathf.Rad2Deg + 360f) % 360f;
                        if (a < a0 || a > a1) continue;
                        if (Mathf.Abs(d - r) < 0.6f) Set(x, y, c);
                        else if (d < r && fill is Color32 f) Set(x, y, f);
                    }
            }

            /// <summary>A convex polygon: the inside filled, then the edges drawn.</summary>
            private static void Poly(Color32 edge, Color32 fill, params int[] xy)
            {
                int n = xy.Length / 2;
                for (int y = 0; y < N; y++)
                    for (int x = 0; x < N; x++)
                    {
                        int sign = 0;
                        bool inside = true;
                        for (int i = 0; i < n && inside; i++)
                        {
                            int ax = xy[2 * i], ay = xy[2 * i + 1], bx = xy[(2 * i + 2) % xy.Length], by = xy[(2 * i + 3) % xy.Length];
                            int cr = (bx - ax) * (y - ay) - (by - ay) * (x - ax);
                            if (cr == 0) continue;
                            int s = cr > 0 ? 1 : -1;
                            if (sign == 0) sign = s; else if (s != sign) inside = false;
                        }
                        if (inside) Set(x, y, fill);
                    }
                for (int i = 0; i < n; i++)
                    Line(xy[2 * i], xy[2 * i + 1], xy[(2 * i + 2) % xy.Length], xy[(2 * i + 3) % xy.Length], edge);
            }

            private static void Draw(string name)
            {
                bool mirror = false;
                switch (name)
                {
                    case "select":   // a dashed marquee
                        for (int i = 3; i <= 16; i++) { Color32 c = (i / 2) % 2 == 0 ? K : W; Set(i, 4, c); Set(i, 15, c); }
                        for (int i = 4; i <= 15; i++) { Color32 c = (i / 2) % 2 == 0 ? K : W; Set(3, i, c); Set(16, i, c); }
                        break;
                    case "lasso":    // a dashed loop with its tail
                        for (int a = 0; a < 360; a += 12)
                        {
                            float rad = a * Mathf.Deg2Rad;
                            if ((a / 24) % 2 == 0) Set(Mathf.RoundToInt(10f + 7f * Mathf.Cos(rad)), Mathf.RoundToInt(8f + 4.5f * Mathf.Sin(rad)), K);
                        }
                        Line(6, 12, 5, 15, K); Line(5, 15, 7, 17, K);
                        break;
                    case "wand":     // a stick with a star at its tip
                        Line(3, 17, 11, 9, K, 2);
                        Line(14, 2, 14, 10, K); Line(10, 6, 18, 6, K); Line(11, 3, 17, 9, G); Line(17, 3, 11, 9, G);
                        break;
                    case "selpen":   // a pen drawing a dashed line
                        Poly(K, W, 15, 2, 18, 5, 9, 14, 6, 11);
                        Poly(K, K, 6, 11, 9, 14, 5, 15);
                        for (int i = 2; i <= 17; i += 3) { Set(i, 18, K); Set(i + 1, 18, K); }
                        break;
                    case "seleras":  // an eraser over a dashed line
                        Poly(K, W, 9, 4, 16, 11, 11, 16, 4, 9);
                        Poly(K, G, 6, 7, 13, 14, 11, 16, 4, 9);
                        for (int i = 2; i <= 17; i += 3) { Set(i, 18, K); Set(i + 1, 18, K); }
                        break;
                    case "move":     // four arrows from the centre
                        Line(10, 2, 10, 17, K); Line(2, 10, 17, 10, K);
                        Line(10, 2, 7, 5, K); Line(10, 2, 13, 5, K); Line(10, 17, 7, 14, K); Line(10, 17, 13, 14, K);
                        Line(2, 10, 5, 7, K); Line(2, 10, 5, 13, K); Line(17, 10, 14, 7, K); Line(17, 10, 14, 13, K);
                        break;
                    case "chain":    // two links joined
                        Rect(2, 7, 10, 12, K); Rect(9, 7, 17, 12, K);
                        break;
                    case "unchain":  // two links apart, a break between
                        Rect(1, 7, 7, 12, K); Rect(12, 7, 18, 12, K);
                        Line(9, 5, 10, 7, K); Line(10, 12, 9, 14, K);
                        break;
                    case "reference": // a framed picture: hills under a sun
                        Rect(2, 4, 17, 15, K, W);
                        Line(4, 14, 8, 9, K); Line(8, 9, 11, 12, K); Line(11, 12, 13, 10, K); Line(13, 10, 16, 14, K);
                        Ring(13f, 7.5f, 1.5f, K);
                        break;
                    case "zoom":     // a lens on a handle
                        Ring(8.5f, 8.5f, 5.5f, K, fill: W);
                        Ring(8.5f, 8.5f, 4.7f, K);
                        Line(12, 12, 16, 16, K, 2);
                        break;
                    case "rotate":   // an open circle with an arrow head
                        Ring(10f, 10.5f, 6f, K, 340f, 360f); Ring(10f, 10.5f, 6f, K, 0f, 280f);
                        Ring(10f, 10.5f, 5.2f, K, 340f, 360f); Ring(10f, 10.5f, 5.2f, K, 0f, 280f);
                        Line(10, 2, 13, 5, K); Line(13, 5, 10, 8, K); Line(10, 3, 12, 5, K); Line(12, 5, 10, 7, K);
                        break;
                    case "hand":     // an open palm, four fingers and a thumb
                        for (int f = 0; f < 4; f++)
                            Rect(5 + 3 * f, f == 0 || f == 3 ? 5 : 3, 7 + 3 * f, 11, K, W);
                        Rect(5, 10, 16, 17, K, W);
                        for (int f = 1; f < 4; f++) Set(5 + 3 * f, 10, W);
                        Line(5, 13, 2, 10, K); Line(2, 10, 3, 9, K); Line(3, 9, 5, 11, K);
                        break;
                    case "picker":   // an eyedropper
                        Line(4, 14, 11, 7, K, 2);
                        Ring(14.5f, 5.5f, 3f, K, fill: G);
                        Line(2, 17, 4, 15, K);
                        break;
                    case "brush":    // a round brush: handle, ferrule, black tip
                        Line(17, 2, 11, 8, G, 2);
                        Line(10, 9, 9, 10, L, 2);
                        Poly(K, K, 8, 10, 10, 12, 4, 17, 3, 16);
                        break;
                    case "pencil":   // a sharpened pencil: wood band, bare cone, black lead
                        Poly(K, L, 15, 2, 18, 5, 8, 15, 5, 12);
                        Poly(K, W, 5, 12, 8, 15, 3, 17);
                        Line(2, 17, 3, 17, K); Set(2, 18, K);
                        break;
                    case "airbrush": // a pen-shaped nozzle, its hose, a spray of dots
                        Poly(K, G, 14, 3, 17, 6, 9, 14, 6, 11);
                        Line(6, 11, 5, 12, K); Line(9, 14, 8, 15, K);
                        Line(17, 6, 18, 11, K); Line(18, 11, 16, 15, K);
                        Set(3, 15, K); Set(1, 17, K); Set(4, 18, K); Set(2, 19, K); Set(5, 16, K);
                        break;
                    case "edge0":    // SAI's edge buttons: a bell from soft (narrow peak) to hard (a block)
                        Poly(K, K, 2, 15, 8, 6, 11, 6, 17, 15);
                        break;
                    case "edge1":
                        Poly(K, K, 2, 15, 6, 6, 13, 6, 17, 15);
                        break;
                    case "edge2":
                        Poly(K, K, 3, 15, 5, 6, 14, 6, 16, 15);
                        break;
                    case "edge3":
                        Rect(4, 6, 15, 15, K, K);
                        break;
                    case "eraser":   // a tilted block, the rubbing half dark
                        Poly(K, W, 9, 4, 16, 11, 11, 16, 4, 9);
                        Poly(K, G, 6, 7, 13, 14, 11, 16, 4, 9);
                        Line(2, 17, 17, 17, L);
                        break;
                    case "watercolor": // a round brush over a water drop
                        Line(17, 2, 12, 7, G, 2);
                        Line(11, 8, 10, 9, L, 2);
                        Poly(K, K, 9, 9, 11, 11, 7, 14, 6, 13);
                        Ring(5f, 16f, 2.6f, K, fill: L);
                        Line(5, 11, 5, 13, K);
                        break;
                    case "marker":   // a fat marker: cap band, body, chisel tip
                        Poly(K, W, 13, 2, 18, 7, 10, 15, 5, 10);
                        Line(13, 2, 18, 7, K, 2);
                        Poly(K, K, 5, 10, 10, 15, 6, 17, 3, 14);
                        break;
                    case "legacypen": // a split pen nib
                        Poly(K, W, 16, 2, 18, 4, 8, 14, 6, 12);
                        Poly(K, G, 6, 12, 8, 14, 3, 17);
                        Set(2, 18, K);
                        break;
                    case "bucket":   // a tipped bucket pouring one drop
                        Poly(K, W, 4, 8, 10, 3, 15, 9, 9, 15);
                        Line(4, 8, 10, 3, K, 2);
                        Ring(6.5f, 5.5f, 4.5f, K, 180f, 300f);
                        Ring(15.5f, 16f, 1.8f, K, fill: K);
                        Line(15, 11, 15, 14, K);
                        break;
                    case "minus":    // the navigator / tool bar view buttons
                        Rect(4, 9, 15, 10, K, K);
                        break;
                    case "swap":     // the colour pair's exchange arrow: a quarter arc with a head at each end
                        Ring(5f, 15f, 9f, K, 270f, 360f);
                        Line(5, 6, 8, 3, K); Line(5, 6, 8, 9, K);
                        Line(14, 15, 11, 12, K); Line(14, 15, 17, 12, K);
                        break;
                    case "transparent":   // the transparent-colour button: a framed checker
                        Rect(3, 3, 16, 16, K, W);
                        for (int ty = 4; ty <= 15; ty++) for (int tx = 4; tx <= 15; tx++) if (((tx - 4) / 3 + (ty - 4) / 3) % 2 == 1) Set(tx, ty, L);
                        break;
                    case "checker":       // the front swatch while the transparent colour is on
                        for (int ty = 0; ty < N; ty++) for (int tx = 0; tx < N; tx++) Set(tx, ty, ((tx / 5 + ty / 5) % 2 == 0) ? W : L);
                        break;
                    case "plus":
                        Rect(4, 9, 15, 10, K, K); Rect(9, 4, 10, 15, K, K);
                        break;
                    case "reset":    // a plain square: back to 100% / 0 degrees
                        Rect(5, 5, 14, 14, K, G);
                        break;
                    case "rotr":     // a three-quarter circle with its arrow head, clockwise (rotl = mirrored)
                    case "rotl":
                        Ring(10f, 10.5f, 6f, K, 300f, 360f); Ring(10f, 10.5f, 6f, K, 0f, 240f);
                        Ring(10f, 10.5f, 5.2f, K, 300f, 360f); Ring(10f, 10.5f, 5.2f, K, 0f, 240f);
                        Poly(K, K, 11, 1, 15, 4, 11, 7);
                        mirror = name == "rotl";
                        break;
                    case "undo":     // a hooked arrow pointing left (redo = mirrored)
                    case "redo":
                        Line(5, 7, 13, 7, K, 2); Line(14, 8, 16, 10, K, 2); Line(16, 11, 16, 13, K, 2);
                        Line(15, 14, 13, 16, K, 2); Line(12, 16, 7, 16, K, 2);
                        Poly(K, K, 2, 8, 7, 3, 7, 13);
                        mirror = name == "redo";
                        break;
                    case "deselect": // the dashed marquee, crossed out
                        for (int i = 3; i <= 16; i++) { Color32 c = (i / 2) % 2 == 0 ? K : W; Set(i, 4, c); Set(i, 15, c); }
                        for (int i = 4; i <= 15; i++) { Color32 c = (i / 2) % 2 == 0 ? K : W; Set(3, i, c); Set(16, i, c); }
                        Line(6, 7, 13, 12, K); Line(6, 12, 13, 7, K);
                        break;
                    case "flip":     // two mirrored halves either side of a dotted axis
                        Poly(K, W, 8, 4, 8, 15, 2, 15);
                        Poly(K, K, 11, 4, 17, 15, 11, 15);
                        for (int y = 2; y <= 17; y += 2) Set(9, y, G);
                        break;
                    case "arrow":    // a combo's drop arrow
                        Poly(K, K, 6, 8, 14, 8, 10, 12);
                        break;
                    case "thumb":    // a value track's thumb, pointing up at the track
                        Poly(K, G, 10, 11, 14, 16, 6, 16);
                        break;
                    case "eye":      // a layer row's shown box: an open eye (kept inside 2..17, the box shows that 16 px)
                        Line(3, 10, 6, 7, K); Line(6, 7, 13, 7, K); Line(13, 7, 16, 10, K);
                        Line(16, 10, 13, 13, K); Line(13, 13, 6, 13, K); Line(6, 13, 3, 10, K);
                        Ring(10f, 10.5f, 2f, K, 0f, 360f, K);
                        break;
                    case "lock":     // a padlock: the shackle over a grey body with a keyhole
                        Ring(10f, 9f, 3.5f, K, 180f, 360f); Ring(10f, 9f, 2.9f, K, 180f, 360f);
                        Line(6, 8, 6, 10, K); Line(13, 8, 13, 10, K);
                        Rect(5, 10, 14, 16, K, G); Rect(9, 12, 10, 14, W, W);
                        break;
                    case "newlayer": // a blank page with a plus at its lower right
                        Rect(4, 3, 13, 16, K, W); Rect(10, 9, 18, 16, W, W);
                        Rect(11, 12, 17, 13, K, K); Rect(13, 10, 14, 15, K, K);
                        break;
                    case "trash":    // the delete bin: handle, lid, ribbed body
                        Rect(8, 2, 11, 4, K); Rect(4, 4, 15, 5, K, K);
                        Poly(K, L, 5, 6, 14, 6, 13, 17, 6, 17);
                        Line(8, 8, 8, 15, G); Line(11, 8, 11, 15, G);
                        break;
                    case "newset":   // SAI's new layer set: a folder with a plus at its lower right
                        Rect(2, 5, 8, 7, K, L); Rect(2, 7, 15, 15, K, L);
                        Rect(10, 9, 18, 16, W, W);
                        Rect(11, 12, 17, 13, K, K); Rect(13, 10, 14, 15, K, K);
                        break;
                    case "newline":  // SAI's new linework layer: a page with a pen curve and a plus
                        Rect(4, 3, 13, 16, K, W);
                        Ring(9f, 13f, 4f, G, 180f, 300f); Line(6, 6, 9, 9, K);
                        Rect(10, 9, 18, 16, W, W);
                        Rect(11, 12, 17, 13, K, K); Rect(13, 10, 14, 15, K, K);
                        break;
                    case "folder":   // a layer set row's folder
                        Rect(2, 4, 8, 6, K, L); Rect(2, 6, 17, 15, K, L);
                        break;
                    case "setopen":  // an open set: a triangle pointing down
                        Poly(K, K, 5, 7, 15, 7, 10, 13);
                        break;
                    case "setshut":  // a closed set: a triangle pointing right
                        Poly(K, K, 7, 5, 13, 10, 7, 15);
                        break;
                    case "up":       // move the layer up the stack
                        Poly(K, K, 10, 3, 15, 8, 5, 8); Rect(9, 8, 11, 16, K, K);
                        break;
                    case "down":
                        Poly(K, K, 10, 16, 15, 11, 5, 11); Rect(9, 3, 11, 11, K, K);
                        break;
                }
                if (mirror)   // the left-right twin of a drawing (rotl, redo)
                    for (int y = 0; y < N; y++)
                        for (int x = 0; x < N / 2; x++)
                        {
                            Color32 c = px[y * N + x];
                            px[y * N + x] = px[y * N + N - 1 - x];
                            px[y * N + N - 1 - x] = c;
                        }
            }

            /// <summary>A square SAI icon button; <paramref name="on"/> = the selected (sunken blue) tool.</summary>
            public static void IconBtn(Transform row, string icon, System.Action click, float side, bool on)
            {
                Button b = Sai.Btn(row, "", click, side, on);
                Pic(b.targetGraphic.transform, icon, new Vector2(0.5f, 0.5f), Vector2.zero);
                if (click == null) b.targetGraphic.transform.Find("icon").GetComponent<RawImage>().color = new Color(1f, 1f, 1f, 0.3f);
            }

            /// <summary>An empty tool slot (SAI leaves unused slots blank).</summary>
            public static void Blank(Transform row, float side)
            {
                RectTransform o = Box(row, "slot", Skin.Edge, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                Box(o, "face", Skin.Face, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one).GetComponent<Image>().raycastTarget = false;
                o.GetComponent<Image>().raycastTarget = false;
                var le = o.gameObject.AddComponent<LayoutElement>();
                if (side > 0f) le.minWidth = le.preferredWidth = side;
                else le.flexibleWidth = 1f;
            }

            /// <summary>A named paint tile: the tool's name at the top left, its icon at the bottom right.</summary>
            public static void Tile(Transform row, string label, string icon, System.Action click, bool on)
            {
                Button b = Sai.Btn(row, "", click, 0f, on);
                Transform face = b.targetGraphic.transform;
                TextMeshProUGUI t = Text(face, label, 11, TextAlignmentOptions.TopLeft);
                Fill(t.rectTransform, 3, 0, 0, -1);
                t.raycastTarget = false;
                Pic(face, icon, Vector2.one - Vector2.up, new Vector2(-12, 12));
            }

            private static void Pic(Transform parent, string icon, Vector2 anchor, Vector2 at)
            {
                RectTransform r = Sai.Node(parent, "icon");
                r.anchorMin = r.anchorMax = anchor;
                r.anchoredPosition = at;
                r.sizeDelta = new Vector2(N, N);
                var ri = r.gameObject.AddComponent<RawImage>();
                ri.texture = Get(icon);
                ri.raycastTarget = false;
            }
        }

        /// <summary>SAI batch 5: every studio command with its PaintTool SAI 1 default key, in the shape of SAI's
        /// Keyboard Shortcuts tree (group -> command).
        /// Bindings are '|'-separated; the menus show the first, <see cref="Tick"/> fires on any binding whose modifiers
        /// match exactly. A null act = not built yet (menu row greyed, key ignored). The table is rebuilt on each key
        /// press and each menu open, so no binding keeps a lambda from an older EnC generation.
        /// Ours, not SAI: G bucket, M select, Esc reset view, the comma and period frame keys, Enter, Move Layer Up / Down.</summary>
        /// <summary>
        /// SAI batch 6: the commands behind the batch-5 greyed menu rows (Keys.Table) and their canvas
        /// overlay. Pixel commands (Clear, Fill, Cut / Copy / Paste, Invert) are KanimPaint.Ops on the targeted layer; layer
        /// commands (Duplicate, Merge Down) and Canvas flip / rotate are studio actions (KanimStudio.DuplicateElement,
        /// CanvasOp), which reload from disk, so they refuse while strokes are unsaved like every studio action. The
        /// overlay draws the selection outline (Ctrl+H hides it) and the free-transform box as line segments placed
        /// through KanimPaint.Ops.WorldOf, so they follow any zoom, rotation and flip of the view. A new nested type, so
        /// the EnC watcher adds it live.
        /// </summary>
        /// <summary>SAI 1 tool bar, batch 7: the Selection check (Show Selection), the view flip field (Normal / Reverse)
        /// and the Stabilizer combo (0-15, S-1..S-7) that smooths brush and eraser strokes.</summary>
        internal static class Bar7
        {
            private static readonly List<(GameObject tick, Func<bool> on)> checks = new List<(GameObject, Func<bool>)>();
            private static TextMeshProUGUI flipText, stabText;
            /// <summary>0-15 = SAI's numeric levels, 16-22 = S-1..S-7.</summary>
            public static int Level = 3;
            private static Vector2 pen;

            public static string Name(int l) => l <= 15 ? l.ToString() : "S-" + (l - 15);

            public static void Build(RectTransform tb, KanimStudioScreen s)
            {
                checks.Clear();
                Sai.Check(tb, "Selection", true, () => LayerOps.ToggleShow(s), 78f);
                Transform tick = tb.GetChild(tb.childCount - 1).Find("box/in/tick");
                if (tick != null) checks.Add((tick.gameObject, () => LayerOps.ShowSelection));
            }

            public static void BuildFlip(RectTransform tb, KanimStudioScreen s)
            {
                flipText = Thin.Combo(tb, 74f, () => new (string, System.Action)[]
                {
                    ("Normal", () => { s.flip = false; s.ApplyView(); }),
                    ("Reverse", () => { s.flip = true; s.ApplyView(); }),
                });
                Tips.Set(flipText, "View: Normal or Reverse (mirrored); the art is not changed");
            }

            public static void BuildStab(RectTransform tb)
            {
                Text(tb, "Stabilizer", 12, TextAlignmentOptions.MidlineLeft).gameObject.AddComponent<LayoutElement>().minWidth = 58f;
                stabText = Thin.Combo(tb, 52f, () =>
                {
                    var items = new (string, System.Action)[23];
                    for (int i = 0; i < 23; i++) { int l = i; items[i] = (Name(l), () => { Level = l; LiveLog.Write("studio bar: stabilizer " + Name(l)); }); }
                    return items;
                });
                Tips.Set(stabText, "Stabilizer: smooths your strokes; higher trails the pen further behind the pointer");
            }

            /// <summary>The square tip's toggle: upright on screen, or on the layer's pixel grid.</summary>
            public static void BuildSquare(RectTransform tb)
            {
                Sai.Check(tb, "Upright square", Paint.SquareUpright, () =>
                {
                    Paint.SquareUpright = !Paint.SquareUpright;
                    LiveLog.Write("studio bar: square tip " + (Paint.SquareUpright ? "upright on screen" : "on the layer's pixels"));
                }, 112f);
                Transform tick = tb.GetChild(tb.childCount - 1).Find("box/in/tick");
                if (tick != null) checks.Add((tick.gameObject, () => Paint.SquareUpright));
                Tips.Set(tb.GetChild(tb.childCount - 1).GetComponentInChildren<TMP_Text>(), "Square brush: upright on screen, or (off) on the layer's own pixel grid, which turns with a turned layer");
            }

            public static void Tick(KanimStudioScreen s)
            {
                foreach (var (tick, on) in checks) if (tick != null && tick.activeSelf != on()) tick.SetActive(on());
                if (flipText != null) flipText.text = s.flip ? "Reverse" : "Normal";
                if (stabText != null) stabText.text = Name(Level);
            }

            /// <summary>Stroke start: the stabilised pen sits on the pointer.</summary>
            public static Vector2 Start(Vector2 w) { pen = w; return w; }

            /// <summary>The stabilised pen after the pointer moved to <paramref name="w"/>: it trails the pointer by
            /// an exponential lag that grows with the level (0 = none; S-n lag more than 15).</summary>
            public static Vector2 Follow(Vector2 w)
            {
                if (Level <= 0) return pen = w;
                float k = Level <= 15 ? 1f / (1f + Level * 0.6f) : 1f / (10f + (Level - 15) * 3f);
                pen += (w - pen) * k;
                return pen;
            }
        }

        /// <summary>SAI's layer panel Paint Effects block (Texture + Scale + strength, Effect + Width + strength), kept per
        /// kanim symbol for this game launch. Collapsible like SAI's; applied at Merge Down via KanimPaint.PaintFx, since a
        /// kanim layer has no live effect. With no layer selected the controls act on the top layer and select it.</summary>
        internal static class PaintEffects
        {
            private sealed class State { public int Texture, Effect; public float Scale = 100f, TexStrength = 20f, Width = 1f, EffStrength = 100f; }
            private static readonly Dictionary<string, State> map = new Dictionary<string, State>();
            public static bool Open = true;

            private static State Of(string symbol)
            {
                string k = KanimStudio.Name + "/" + symbol;
                if (!map.TryGetValue(k, out State st)) map[k] = st = new State();
                return st;
            }

            private static void Changed(KanimStudioScreen screen, string symbol, string what)
            {
                if (Layers.Selected < 0) Layers.Selected = 0;
                LiveLog.Write("studio layers: paint effects " + symbol + " " + what);
                screen.Refresh();
            }

            public static void Build(RectTransform head, KanimStudioScreen screen, string symbol)
            {
                State st = symbol != null ? Of(symbol) : null;
                RectTransform top = Sai.HRow(head, 18f, 4f);
                Sai.Btn(top, Open ? "-" : "+", () => { Open = !Open; LiveLog.Write("studio layers: paint effects " + (Open ? "open" : "closed")); screen.Refresh(); }, 18f);
                Text(top, "Paint Effects", 12, TextAlignmentOptions.MidlineLeft).gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
                if (!Open) return;

                RectTransform tr = Sai.HRow(head, 20f, 4f);
                Text(tr, "Texture", 12, TextAlignmentOptions.MidlineLeft).gameObject.AddComponent<LayoutElement>().minWidth = 46f;
                TextMeshProUGUI tt = Thin.Combo(tr, 106f, () =>
                {
                    if (st == null) return new (string, System.Action)[0];
                    var items = new (string, System.Action)[KanimPaint.PaintFx.Textures.Length];
                    for (int i = 0; i < items.Length; i++)
                    {
                        int m = i;
                        items[i] = (KanimPaint.PaintFx.Textures[m], () => { st.Texture = m; Changed(screen, symbol, "texture " + KanimPaint.PaintFx.Textures[m]); });
                    }
                    return items;
                });
                tt.text = KanimPaint.PaintFx.Textures[st != null ? st.Texture : 0];
                bool tex = st != null && st.Texture > 0;
                RectTransform ts = Sai.HRow(head, 18f, 2f);
                Sai.Slider(ts, "Scale", 50f, 500f, 1f, () => st != null ? st.Scale : 100f, null,
                    tex ? (System.Action<float>)(v => { st.Scale = v; Changed(screen, symbol, $"scale {v:0}%"); }) : null, v => $"{v:0}%");
                Sai.Slider(ts, "", 0f, 100f, 1f, () => st != null ? st.TexStrength : 20f, null,
                    tex ? (System.Action<float>)(v => { st.TexStrength = v; Changed(screen, symbol, $"texture strength {v:0}"); }) : null, v => $"{v:0}", 46f);

                RectTransform er = Sai.HRow(head, 20f, 4f);
                Text(er, "Effect", 12, TextAlignmentOptions.MidlineLeft).gameObject.AddComponent<LayoutElement>().minWidth = 46f;
                TextMeshProUGUI et = Thin.Combo(er, 106f, () =>
                {
                    if (st == null) return new (string, System.Action)[0];
                    var items = new (string, System.Action)[KanimPaint.PaintFx.Effects.Length];
                    for (int i = 0; i < items.Length; i++)
                    {
                        int m = i;
                        items[i] = (KanimPaint.PaintFx.Effects[m], () => { st.Effect = m; Changed(screen, symbol, "effect " + KanimPaint.PaintFx.Effects[m]); });
                    }
                    return items;
                });
                et.text = KanimPaint.PaintFx.Effects[st != null ? st.Effect : 0];
                bool eff = st != null && st.Effect > 0;
                RectTransform es = Sai.HRow(head, 18f, 2f);
                Sai.Slider(es, "Width", 1f, 15f, 1f, () => st != null ? st.Width : 1f, null,
                    eff ? (System.Action<float>)(v => { st.Width = v; Changed(screen, symbol, $"width {v:0}"); }) : null, v => $"{v:0}");
                Sai.Slider(es, "", 0f, 100f, 1f, () => st != null ? st.EffStrength : 100f, null,
                    eff ? (System.Action<float>)(v => { st.EffStrength = v; Changed(screen, symbol, $"effect strength {v:0}"); }) : null, v => $"{v:0}", 46f);
            }

            /// <summary>Open state and every symbol's settings, for Layers.Sync's rebuild key.</summary>
            public static string Key()
            {
                var sb = new System.Text.StringBuilder(Open ? "fx+" : "fx-");
                foreach (var kv in map)
                    sb.Append(kv.Key).Append(kv.Value.Texture).Append(',').Append(kv.Value.Scale).Append(',').Append(kv.Value.TexStrength)
                        .Append(',').Append(kv.Value.Effect).Append(',').Append(kv.Value.Width).Append(',').Append(kv.Value.EffStrength).Append(';');
                return sb.ToString();
            }

            /// <summary>Merge Down: the upper layer's effects for KanimPaint.Ops.Merge.</summary>
            public static void ForMerge(string upper)
            {
                State st = Of(upper);
                KanimPaint.PaintFx.MergeTexture = st.Texture;
                KanimPaint.PaintFx.MergeScale = st.Scale;
                KanimPaint.PaintFx.MergeTexStrength = st.TexStrength;
                KanimPaint.PaintFx.MergeEffect = st.Effect;
                KanimPaint.PaintFx.MergeWidth = st.Width;
                KanimPaint.PaintFx.MergeEffStrength = st.EffStrength;
            }
        }

        /// <summary>SAI's layer panel properties (Mode, Preserve Opacity, Clipping Group, Selection Source), kept per
        /// kanim symbol for this game launch. Preserve Opacity acts on strokes (KanimPaint.Fx.Preserve); Mode and Clipping
        /// Group act at Merge Down, since a kanim has no per-layer blend or clip to preview live; Selection Source waits
        /// for a magic wand and is shown greyed.</summary>
        internal static class LayerFx
        {
            private sealed class State { public int Mode; public bool Preserve, Clip; }
            private static readonly Dictionary<string, State> map = new Dictionary<string, State>();

            private static State Of(string symbol)
            {
                string k = KanimStudio.Name + "/" + symbol;
                if (!map.TryGetValue(k, out State st)) map[k] = st = new State();
                return st;
            }

            public static void BuildMode(RectTransform head, KanimStudioScreen screen, string symbol)
            {
                State st = symbol != null ? Of(symbol) : null;
                KanimPaint.Fx.Preserve = st != null && st.Preserve && Layers.Selected >= 0;
                RectTransform row = Sai.HRow(head, 20f, 4f);
                Text(row, "Mode", 12, TextAlignmentOptions.MidlineLeft).gameObject.AddComponent<LayoutElement>().minWidth = 40f;
                TextMeshProUGUI t = Thin.Combo(row, 112f, () =>
                {
                    if (st == null) return new (string, System.Action)[0];
                    var items = new (string, System.Action)[KanimPaint.Fx.Modes.Length];
                    for (int i = 0; i < items.Length; i++)
                    {
                        int m = i;
                        items[i] = (KanimPaint.Fx.Modes[m], () =>
                        {
                            st.Mode = m;
                            if (Layers.Selected < 0) Layers.Selected = 0;
                            LiveLog.Write("studio layers: mode " + symbol + " " + KanimPaint.Fx.Modes[m]);
                            screen.Refresh();
                        });
                    }
                    return items;
                });
                t.text = st != null ? KanimPaint.Fx.Modes[st.Mode] : "-";
            }

            public static void BuildChecks(RectTransform head, KanimStudioScreen screen, string symbol)
            {
                State st = symbol != null ? Of(symbol) : null;
                Sai.Check(Sai.HRow(head, 18f, 4f), "Preserve Opacity", st != null && st.Preserve, st != null ? () =>
                {
                    st.Preserve = !st.Preserve;
                    LiveLog.Write("studio layers: preserve opacity " + symbol + " " + (st.Preserve ? "on" : "off"));
                    screen.Refresh();
                } : (System.Action)null);
                Sai.Check(Sai.HRow(head, 18f, 4f), "Clipping Group", st != null && st.Clip, st != null ? () =>
                {
                    st.Clip = !st.Clip;
                    LiveLog.Write("studio layers: clipping group " + symbol + " " + (st.Clip ? "on" : "off"));
                    screen.Refresh();
                } : (System.Action)null);
                Sai.Check(Sai.HRow(head, 18f, 4f), "Selection Source", false, null);
            }

            /// <summary>The properties set so far, for Layers.Sync's rebuild key (a change rebuilds the panel).</summary>
            public static string Key()
            {
                var sb = new System.Text.StringBuilder();
                foreach (var kv in map) sb.Append(kv.Key).Append(kv.Value.Mode).Append(kv.Value.Preserve ? 'p' : '-').Append(kv.Value.Clip ? 'c' : '-').Append(';');
                return sb.ToString();
            }

            /// <summary>Merge Down: the upper layer's Mode and Clipping Group for KanimPaint.Ops.Merge.</summary>
            public static void ForMerge(string upper)
            {
                State st = Of(upper);
                KanimPaint.Fx.MergeMode = st.Mode;
                KanimPaint.Fx.MergeClip = st.Clip;
            }
        }

        /// <summary>SAI Layer Sets (batch 9): folders over the layer list. A kanim has no folders, so a set is a name over
        /// symbols (a kanim layer is a symbol placed on a frame), kept in the sidecar
        /// &lt;mod&gt;/livedev-defs/&lt;kanim&gt;.layers.txt (one line per set: name, open|closed, members), written with a
        /// backup (KanimBackup). A symbol is in at most one set; the set holds for every frame.</summary>
        internal static class Sets
        {
            internal sealed class Set
            {
                public string Name;
                public bool Open = true;
                public readonly List<string> Members = new List<string>();
            }

            public static readonly List<Set> All = new List<Set>();
            public static string Selected;     // the set selected in LAYER (its folder row), null when a layer or nothing is
            private static string loaded;

            private static string PathOf() =>
                KanimStudio.ModRoot == null || KanimStudio.Name == null ? null
                : System.IO.Path.Combine(System.IO.Path.Combine(KanimStudio.ModRoot, "livedev-defs"), KanimStudio.Name + ".layers.txt");

            /// <summary>Reads the open project's sidecar when the project changed.</summary>
            public static void Sync()
            {
                string key = KanimStudio.ModRoot + "|" + KanimStudio.Name;
                if (key == loaded) return;
                loaded = key;
                All.Clear(); Selected = null;
                string path = PathOf();
                if (path == null || !System.IO.File.Exists(path)) return;
                foreach (string line in System.IO.File.ReadAllLines(path))
                {
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] f = line.Split('\t');
                    if (f.Length < 2 || f[0].Length == 0 || Find(f[0]) != null) continue;
                    var set = new Set { Name = f[0], Open = f[1] != "closed" };
                    if (f.Length > 2)
                        foreach (string m in f[2].Split(','))
                            if (m.Length > 0 && Of(m) == null) set.Members.Add(m);
                    All.Add(set);
                }
            }

            public static string Save()
            {
                string path = PathOf();
                if (path == null) return "no project open";
                try
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                    if (System.IO.File.Exists(path)) KanimBackup.Before(path);
                    var sb = new System.Text.StringBuilder("# LiveDev kanim studio layer sets: name<TAB>open|closed<TAB>member symbols, comma separated\n");
                    foreach (Set s in All) sb.Append(s.Name).Append('\t').Append(s.Open ? "open" : "closed").Append('\t').Append(string.Join(",", s.Members)).Append('\n');
                    System.IO.File.WriteAllText(path, sb.ToString());
                    return null;
                }
                catch (Exception e) { return "layer sets not saved: " + e.Message; }
            }

            public static Set Find(string name) => All.Find(s => s.Name == name);
            public static Set Of(string symbol) => All.Find(s => s.Members.Contains(symbol));

            /// <summary>The list key part: a change in sets rebuilds the LAYER rows.</summary>
            public static string Key()
            {
                var sb = new System.Text.StringBuilder(Selected ?? "-");
                foreach (Set s in All) sb.Append('|').Append(s.Name).Append(s.Open ? '+' : '-').Append(string.Join(",", s.Members));
                return sb.ToString();
            }

            /// <summary>A free name set_N.</summary>
            public static string NewName()
            {
                for (int i = 1; ; i++) if (Find("set_" + i) == null) return "set_" + i;
            }

            public static void Renamed(string from, string to)
            {
                Set s = Of(from);
                if (s == null) return;
                s.Members[s.Members.IndexOf(from)] = to;
                Save();
            }
        }

        internal static class LayerOps
        {
            public static bool ShowSelection = true;
            private static RectTransform[] lines;
            private static Vector2 savedMin;
            private static bool panelsHidden;
            private static int xMode;               // 1 move, 2 scale, 3 rotate
            private static Vector2 x0Mouse, x0Offset, x0Grab;
            private static float x0Sx, x0Sy, x0Angle;

            private static void Say(string line)
            {
                string refused = KanimPaint.TakeRefusal();
                if (refused != null) line = refused + " (" + line + ")";
                KanimStudio.Last = line;
                LiveLog.Write("studio ops: " + line);
            }

            /// <summary>The selected layer's symbol, when the paint target is that layer of the shown preview. Null with
            /// <paramref name="why"/> otherwise.</summary>
            private static string Aimed(out string why)
            {
                why = null;
                string bank = KanimStudio.PreviewBank;
                int at = Layers.Selected;
                KanimPaint.Target t = KanimPaint.Current;
                if (bank == null || at < 0) { why = "select a layer first"; return null; }
                if (t == null || t.Controller != KanimStudio.Preview || t.Element != at || t.Page == null) { why = "layer " + at + " is not targeted yet"; return null; }
                if (!KanimStudio.FrameElements(bank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _) || at >= els.Count) { why = "layer " + at + " is gone"; return null; }
                return els[at].symbol;
            }

            private static bool Writable(out string sym)
            {
                sym = Aimed(out string why);
                if (sym == null) { Say(why); return false; }
                if (Layers.IsLocked(sym)) { Say(sym + " is locked"); return false; }
                if (KanimPaint.Ops.Active) { Say("finish the transform first (Enter / Esc)"); return false; }
                return true;
            }

            public static bool CanPaint => Aimed(out _) != null && !KanimPaint.Ops.Active;

            public static void Clear(KanimStudioScreen s)
            {
                if (!Writable(out string sym)) return;
                Say($"clear {sym}: {KanimPaint.Ops.FillAll(new Color32(0, 0, 0, 0))} texel(s)");
                s.Refresh();
            }

            public static void Fill(KanimStudioScreen s)
            {
                if (!Writable(out string sym)) return;
                Color32 c = Paint.Colour;
                Say($"fill {sym} #{c.r:X2}{c.g:X2}{c.b:X2}: {KanimPaint.Ops.FillAll(c)} texel(s)");
                s.Refresh();
            }

            public static void Copy(KanimStudioScreen s)
            {
                string sym = Aimed(out string why);
                if (sym == null) { Say(why); return; }
                Say(KanimPaint.Ops.Copy() ? $"copied {KanimPaint.Ops.ClipW} x {KanimPaint.Ops.ClipH} from {sym}" : "copy needs a plain (not inverted) selection");
                s.Refresh();
            }

            public static void Cut(KanimStudioScreen s)
            {
                if (!Writable(out string sym)) return;
                int n = KanimPaint.Ops.Cut();
                Say(n < 0 ? "cut needs a plain (not inverted) selection" : $"cut {KanimPaint.Ops.ClipW} x {KanimPaint.Ops.ClipH} from {sym}: {n} texel(s) cleared");
                s.Refresh();
            }

            public static void Paste(KanimStudioScreen s)
            {
                if (!Writable(out string sym)) return;
                int n = KanimPaint.Ops.Paste();
                Say(n < 0 ? "nothing copied" : $"pasted {KanimPaint.Ops.ClipW} x {KanimPaint.Ops.ClipH} into {sym}: {n} texel(s)");
                s.Refresh();
            }

            public static void Invert(KanimStudioScreen s)
            {
                if (KanimPaint.Selection == null) return;
                KanimPaint.Ops.Inverted = !KanimPaint.Ops.Inverted;
                Say("selection " + (KanimPaint.Ops.Inverted ? "inverted" : "restored"));
                s.Refresh();
            }

            public static void ToggleShow(KanimStudioScreen s)
            {
                ShowSelection = !ShowSelection;
                Say("selection outline " + (ShowSelection ? "shown" : "hidden"));
            }

            /// <summary>Layer > Duplicate Layer: the layer's pixels as a new symbol drawn by a copy of its element, above it.</summary>
            public static void Duplicate(KanimStudioScreen s)
            {
                string sym = Aimed(out string why);
                if (sym == null) { Say(why); return; }
                if (KanimPaint.Ops.Active) { Say("finish the transform first (Enter / Esc)"); return; }
                if (KanimPaint.Unsaved) { Say("save or undo the paint strokes first: studio actions reload from disk"); return; }
                KanimPaint.Target t = KanimPaint.Current;
                RectInt r = t.Rect;
                var block = new Color32[r.width * r.height];
                for (int j = 0; j < r.height; j++) Array.Copy(t.Work, (r.y + j) * t.Page.width + r.x, block, j * r.width, r.width);
                var tex = new Texture2D(r.width, r.height, TextureFormat.RGBA32, false);
                tex.SetPixels32(block);
                tex.Apply(false);
                string png = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "livedev-duplicate.png");
                System.IO.File.WriteAllBytes(png, KanimPaint.EncodeToPNG(tex));
                Destroy(tex);
                KanimStudio.Describe(out _, out List<(string symbol, int frames)> symbols);
                int n = 1;
                while (symbols.Exists(x => x.symbol == sym + "_copy" + n)) n++;
                string copy = sym + "_copy" + n;
                int at = Layers.Selected;
                KanimStudio.DuplicateElement(KanimStudio.PreviewBank, Layers.Frame, at, copy, png);
                if (KanimStudio.FrameElements(KanimStudio.PreviewBank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _) && at < els.Count && els[at].symbol == copy)
                    Layers.Selected = at;
                LiveLog.Write("studio ops: duplicate " + sym + " -> " + copy + ": " + KanimStudio.Last);
                s.Refresh();
            }

            /// <summary>Layer > Merge Down: the selected layer drawn into the one listed under it (index + 1), saved, then
            /// its element removed from the frame (its symbol stays for other frames). The lower layer's rectangle bounds the
            /// result: texels of the upper that fall outside it are counted in the result line.</summary>
            public static void MergeDown(KanimStudioScreen s)
            {
                string sym = Aimed(out string why);
                if (sym == null) { Say(why); return; }
                if (!Ready()) return;
                MergeInto(Layers.Selected, Layers.Selected + 1, false);
                s.Refresh();
            }

            /// <summary>Layer > Transfer Down (F, SAI batch 8): the selected layer's pixels merged into the layer under it,
            /// both saved; the upper layer stays, cleared (SAI's Transfer Down keeps the emptied layer).</summary>
            public static void TransferDown(KanimStudioScreen s)
            {
                string sym = Aimed(out string why);
                if (sym == null) { Say(why); return; }
                if (!Ready()) return;
                MergeInto(Layers.Selected, Layers.Selected + 1, true);
                s.Refresh();
            }

            /// <summary>Layer > Merge Visible Layers (Shift+Ctrl+E) and Flatten Image: every shown layer
            /// (every layer when <paramref name="all"/>) merged, the lowest last, into the lowest of them, one Merge Down each.
            /// A kanim layer is its symbol frame, so texels outside the lowest layer's paper are dropped (counted).</summary>
            public static void MergeMany(KanimStudioScreen s, bool all)
            {
                if (!Ready()) return;
                string bank = KanimStudio.PreviewBank;
                int merged = 0;
                for (int guard = 0; guard < 256; guard++)
                {
                    if (bank == null || !KanimStudio.FrameElements(bank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _)) break;
                    var shown = new List<int>();
                    for (int i = 0; i < els.Count; i++)
                        if (all || !Layers.Hidden.Contains(els[i].symbol)) shown.Add(i);
                    if (shown.Count < 2) break;
                    if (!MergeInto(shown[shown.Count - 2], shown[shown.Count - 1], false)) { s.Refresh(); return; }
                    merged++;
                }
                Say((all ? "flatten" : "merge visible") + $": {merged} merge(s)" + (merged == 0 ? " (fewer than two " + (all ? "" : "shown ") + "layers)" : ", " + KanimStudio.Last));
                s.Refresh();
            }

            private static bool Ready()
            {
                if (KanimPaint.Ops.Active) { Say("finish the transform first (Enter / Esc)"); return false; }
                if (KanimPaint.Unsaved) { Say("save or undo the paint strokes first: studio actions reload from disk"); return false; }
                return true;
            }

            /// <summary>Element <paramref name="upper"/> drawn into element <paramref name="lower"/> of the held frame through
            /// both world matrices (the upper's Mode and Clipping Group applied, LayerFx.ForMerge), the lower saved; then the
            /// upper element removed (Merge Down), or, when <paramref name="transfer"/>, cleared and saved (Transfer Down).</summary>
            private static bool MergeInto(int upper, int lower, bool transfer)
            {
                string bank = KanimStudio.PreviewBank;
                int frame = Layers.Frame;
                List<(string symbol, int symbolFrame)> els = null;
                if (bank == null || !KanimStudio.FrameElements(bank, frame, out els, out _) || upper < 0 || lower >= els.Count || upper >= lower)
                { Say("no layer under " + (upper >= 0 && els != null && upper < els.Count ? els[upper].symbol : "the selection")); return false; }
                string us = els[upper].symbol, ls = els[lower].symbol;
                if (Layers.IsLocked(ls)) { Say(ls + " is locked"); return false; }
                if (transfer && Layers.IsLocked(us)) { Say(us + " is locked"); return false; }
                KBatchedAnimController c = KanimStudio.Preview;
                string r = KanimPaint.Begin(c, upper);
                if (r != null) { Say("merge: " + r); return false; }
                KanimPaint.Target ut = KanimPaint.Current;
                r = KanimPaint.Begin(c, lower);
                if (r != null) { Say("merge: " + r); return false; }
                LayerFx.ForMerge(us);
                PaintEffects.ForMerge(us);
                int n = KanimPaint.Ops.Merge(ut, out int lost);
                KanimPaint.Fx.MergeMode = 0;
                KanimPaint.Fx.MergeClip = false;
                string saved = n > 0 ? KanimPaint.Save() : null;
                if (KanimPaint.Unsaved) { Say("merge: the save failed: " + (saved ?? KanimStudio.Last)); return false; }
                string tail = $"{n} texel(s)" + (lost > 0 ? $", {lost} outside the lower layer dropped" : "");
                if (transfer)
                {
                    r = KanimPaint.Begin(KanimStudio.Preview, upper);
                    if (r != null) { Say("transfer: merged, but the upper layer could not be cleared: " + r); return false; }
                    KanimPaint.Ops.Restore(null, false);
                    int cleared = KanimPaint.Ops.FillAll(new Color32(0, 0, 0, 0));
                    saved = cleared > 0 ? KanimPaint.Save() : null;
                    if (KanimPaint.Unsaved) { Say("transfer: merged, but saving the cleared layer failed: " + (saved ?? KanimStudio.Last)); return false; }
                    Layers.Selected = upper;
                    Say($"transferred {us} down into {ls}: {tail}, {cleared} cleared");
                    return true;
                }
                KanimStudio.RemoveElement(bank, frame, upper);
                Layers.Selected = lower - 1;
                Say($"merged {us} into {ls}: {tail}");
                return true;
            }

            /// <summary>Layer > Flip Layer / Rotate a layer by 90 degrees: KanimPaint.Ops.Remap on the selection or the
            /// whole layer (kinds as KanimStudio.CanvasOp).</summary>
            public static void Remap(KanimStudioScreen s, int kind)
            {
                if (!Writable(out string sym)) return;
                int n = KanimPaint.Ops.Remap(kind);
                string what = kind == 0 ? "flip horizontal" : kind == 1 ? "flip vertical" : kind == 2 ? "rotate 90 ccw" : "rotate 90 cw";
                Say(n < 0 ? what + " needs a plain (not inverted) selection" : $"{what} {sym}: {n} texel(s)");
                s.Refresh();
            }

            /// <summary>Edit > Copy by Selection: the shown layers of the held frame, merged as they look, inside
            /// the selection (else the selected layer's paper), into the clip for Paste.</summary>
            public static void CopyMerged(KanimStudioScreen s)
            {
                string sym = Aimed(out string why);
                if (sym == null) { Say(why); return; }
                if (KanimPaint.Ops.Active) { Say("finish the transform first (Enter / Esc)"); return; }
                if (!KanimStudio.FrameElements(KanimStudio.PreviewBank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _)) { Say("no frame"); return; }
                RectInt? sel = KanimPaint.Selection;
                bool inv = KanimPaint.Ops.Inverted;
                KBatchedAnimController c = KanimStudio.Preview;
                int at = Layers.Selected;
                var layers = new List<KanimPaint.Target>();
                for (int i = els.Count - 1; i >= 0; i--)
                {
                    if (Layers.Hidden.Contains(els[i].symbol)) continue;
                    if (KanimPaint.Begin(c, i) == null) layers.Add(KanimPaint.Current);
                }
                string r = KanimPaint.Begin(c, at);
                KanimPaint.Ops.Restore(sel, inv);
                if (r != null) { Say("copy by selection: " + r); s.Refresh(); return; }
                Say(KanimPaint.Ops.CopyMerged(layers) ? $"copied {KanimPaint.Ops.ClipW} x {KanimPaint.Ops.ClipH} of {layers.Count} shown layer(s)" : "copy by selection needs a plain (not inverted) selection");
                s.Refresh();
            }

            /// <summary>Canvas > Crop Canvas by Selection: the selected layer's paper cut to the selection
            /// (KanimStudio.CanvasCrop; the page runs bottom row up, the paper top down, so the top row is Rect.yMax - Selection.yMax).</summary>
            public static void Crop(KanimStudioScreen s)
            {
                string sym = Aimed(out string why);
                if (sym == null) { Say(why); return; }
                if (KanimPaint.Ops.Active) { Say("finish the transform first (Enter / Esc)"); return; }
                if (KanimPaint.Selection == null || KanimPaint.Ops.Inverted) { Say("crop needs a plain (not inverted) selection"); return; }
                RectInt t = KanimPaint.Current.Rect, q = KanimPaint.Selection.Value;
                int x0 = Math.Max(q.x, t.x), x1 = Math.Min(q.xMax, t.xMax), y0 = Math.Max(q.y, t.y), y1 = Math.Min(q.yMax, t.yMax);
                if (x1 <= x0 || y1 <= y0) { Say("the selection is outside the layer"); return; }
                KanimStudio.CanvasCrop(KanimStudio.PreviewBank, Layers.Frame, Layers.Selected, x0 - t.x, t.yMax - y1, x1 - x0, y1 - y0);
                LiveLog.Write("studio ops: crop " + sym + ": " + KanimStudio.Last);
                KanimPaint.ClearSelection();
                s.Refresh();
            }

            /// <summary>Filter >...: <paramref name="f"/> on the selected layer's visible texels (the
            /// selection limits it). Null when it ran, else why.</summary>
            public static string Filter(KanimStudioScreen s, string what, Func<Color32, Color32> f)
            {
                if (!Writable(out string sym)) return KanimStudio.Last;
                Say($"{what} {sym}: {KanimPaint.Ops.Filter(f)} texel(s)");
                s.Refresh();
                return null;
            }

            // ------------------------------------------------------------ Layer Sets (SAI batch 9, Sets)

            /// <summary>Layer > New Layer Set: a folder named set_N holding the selected layer when it is in no set yet
            /// (empty otherwise), selected.</summary>
            public static void NewSet(KanimStudioScreen s)
            {
                if (KanimStudio.Name == null) { Say("no kanim open"); return; }
                Sets.Sync();
                var set = new Sets.Set { Name = Sets.NewName() };
                string sym = SelectedSymbol();
                if (sym != null && Sets.Of(sym) == null) set.Members.Add(sym);
                Sets.All.Add(set);
                Sets.Selected = set.Name;
                Layers.Selected = -1;
                Say($"new layer set {set.Name}" + (set.Members.Count > 0 ? " with " + sym : "") + Saved());
                s.Refresh();
            }

            /// <summary>The selected layer put in set <paramref name="name"/> (made when missing), moved on the held frame to
            /// sit next to the set's other layers so the folder shows draw order. Null when done, else why.</summary>
            public static string PutInSet(KanimStudioScreen s, string name)
            {
                string sym = SelectedSymbol();
                if (sym == null) return "select a layer first";
                if (!System.Text.RegularExpressions.Regex.IsMatch(name ?? "", "^[a-z0-9_]{1,48}$")) return "a set name is a-z, 0-9 and _";
                if (KanimPaint.Unsaved) return "save or undo the paint strokes first: studio actions reload from disk";
                Sets.Set set = Sets.Find(name);
                if (set == null) { set = new Sets.Set { Name = name }; Sets.All.Add(set); }
                Sets.Of(sym)?.Members.Remove(sym);
                set.Members.Add(sym);
                string bank = KanimStudio.PreviewBank;
                int at = Layers.Selected, to = at;
                if (bank != null && KanimStudio.FrameElements(bank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _))
                {
                    int lo = int.MaxValue, hi = -1;
                    for (int i = 0; i < els.Count; i++)
                        if (i != at && set.Members.Contains(els[i].symbol)) { lo = Math.Min(lo, i); hi = Math.Max(hi, i); }
                    if (hi >= 0 && at < lo) to = lo - 1;
                    else if (hi >= 0 && at > hi) to = hi + 1;
                    if (to != at) { KanimStudio.MoveElement(bank, Layers.Frame, at, to); Layers.Selected = to; }
                }
                Sets.Selected = null;
                Say($"{sym} put in layer set {name}" + (to != at ? $" (moved {at} -> {to})" : "") + Saved());
                s.Refresh();
                return null;
            }

            /// <summary>Layer > Take Layer out of Layer Set.</summary>
            public static void TakeOut(KanimStudioScreen s)
            {
                string sym = SelectedSymbol();
                Sets.Set set = sym != null ? Sets.Of(sym) : null;
                if (set == null) { Say("the selected layer is in no layer set"); return; }
                set.Members.Remove(sym);
                Say($"{sym} taken out of layer set {set.Name}" + Saved());
                s.Refresh();
            }

            /// <summary>Delete on a selected folder: the set goes, its layers stay (out of any set).</summary>
            public static void DeleteSet(KanimStudioScreen s)
            {
                Sets.Set set = Sets.Find(Sets.Selected);
                if (set == null) return;
                Sets.All.Remove(set);
                Sets.Selected = null;
                Say($"layer set {set.Name} deleted, its {set.Members.Count} layer(s) kept" + Saved());
                s.Refresh();
            }

            /// <summary>The folder's eye: every member hidden when any is shown, else every member shown. The lock alike.</summary>
            public static void SetToggle(KanimStudioScreen s, string name, bool lockIt)
            {
                Sets.Set set = Sets.Find(name);
                if (set == null) return;
                HashSet<string> flags = lockIt ? Layers.Locked : Layers.Hidden;
                bool anyOff = set.Members.Exists(m => !flags.Contains(m));
                KBatchedAnimController c = KanimStudio.Preview;
                foreach (string m in set.Members)
                {
                    if (anyOff) flags.Add(m); else flags.Remove(m);
                    if (!lockIt && c != null) c.SetSymbolVisiblity(new KAnimHashedString(m), !anyOff);
                }
                if (!lockIt && c != null) c.SetDirty();
                Say($"layer set {name} " + (lockIt ? (anyOff ? "locked" : "unlocked") : (anyOff ? "hidden" : "shown")));
                s.Refresh();
            }

            public static void SetOpen(KanimStudioScreen s, string name)
            {
                Sets.Set set = Sets.Find(name);
                if (set == null) return;
                set.Open = !set.Open;
                Sets.Save();
                s.Refresh();
            }

            /// <summary>Layer > Merge Layer Set: the selected set's shown layers on the held frame merged, the lowest last,
            /// into the lowest of them (one Merge Down each, as Merge Visible); the folder goes and the result layer stays.</summary>
            public static void MergeSet(KanimStudioScreen s)
            {
                Sets.Set set = Sets.Find(Sets.Selected) ?? (SelectedSymbol() is string sym ? Sets.Of(sym) : null);
                if (set == null) { Say("select a layer set first"); return; }
                if (!Ready()) return;
                string bank = KanimStudio.PreviewBank;
                int merged = 0;
                string into = null;
                for (int guard = 0; guard < 256; guard++)
                {
                    if (bank == null || !KanimStudio.FrameElements(bank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _)) break;
                    var shown = new List<int>();
                    for (int i = 0; i < els.Count; i++)
                        if (set.Members.Contains(els[i].symbol) && !Layers.Hidden.Contains(els[i].symbol)) shown.Add(i);
                    if (shown.Count > 0) into = els[shown[shown.Count - 1]].symbol;
                    if (shown.Count < 2) break;
                    if (!MergeInto(shown[shown.Count - 2], shown[shown.Count - 1], false)) { s.Refresh(); return; }
                    merged++;
                }
                if (merged == 0) { Say($"merge layer set {set.Name}: fewer than two shown layers on this frame"); s.Refresh(); return; }
                Sets.All.Remove(set);
                Sets.Selected = null;
                if (bank != null && into != null && KanimStudio.FrameElements(bank, Layers.Frame, out List<(string symbol, int symbolFrame)> now, out _))
                    Layers.Selected = now.FindIndex(e => e.symbol == into);
                Say($"merged layer set {set.Name}: {merged} merge(s) into {into}" + Saved());
                s.Refresh();
            }

            private static string SelectedSymbol()
            {
                string bank = KanimStudio.PreviewBank;
                int at = Layers.Selected;
                if (bank == null || at < 0 || !KanimStudio.FrameElements(bank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _) || at >= els.Count) return null;
                return els[at].symbol;
            }

            private static string Saved()
            {
                string r = Sets.Save();
                return r == null ? "" : " (" + r + ")";
            }

            /// <summary>True when the targeted layer has a layer mask (KanimPaint.Mask).</summary>
            public static bool HasMask() => Aimed(out _) != null && KanimPaint.Mask.Of(KanimPaint.Current) != null;

            /// <summary>The mask's sidecar key for the selected layer: symbol_symbolFrame.</summary>
            private static string MaskKey()
            {
                string bank = KanimStudio.PreviewBank;
                int at = Layers.Selected;
                if (bank == null || at < 0 || !KanimStudio.FrameElements(bank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _) || at >= els.Count) return null;
                return els[at].symbol + "_" + els[at].symbolFrame;
            }

            /// <summary>Layer > Create Layer Mask: a mask that shows all of the selected layer; strokes then
            /// paint the mask until Edit Layer Mask / Layer switches back.</summary>
            public static void MaskCreate(KanimStudioScreen s)
            {
                if (!Writable(out string sym)) return;
                string r = KanimPaint.Mask.Create(MaskKey());
                Say(r ?? $"layer mask on {sym}: strokes paint the mask (black or the eraser hides, white shows)");
                s.Refresh();
            }

            public static void MaskEdit(KanimStudioScreen s)
            {
                if (!Writable(out string sym)) return;
                if (KanimPaint.Mask.Of(KanimPaint.Current) == null) { Say(sym + " has no layer mask"); return; }
                KanimPaint.Mask.Editing = !KanimPaint.Mask.Editing;
                Say(KanimPaint.Mask.Editing ? $"editing the mask of {sym}" : $"editing layer {sym} (under its mask)");
                s.Refresh();
            }

            public static void MaskApply(KanimStudioScreen s)
            {
                if (!Writable(out string sym)) return;
                string r = KanimPaint.Mask.Apply();
                Say(r ?? $"applied the mask of {sym}: hidden texels dropped (save keeps it)");
                s.Refresh();
            }

            public static void MaskDelete(KanimStudioScreen s)
            {
                if (!Writable(out string sym)) return;
                int n = KanimPaint.Mask.Delete();
                Say(n < 0 ? sym + " has no layer mask" : $"deleted the mask of {sym}: {n} texel(s) shown again");
                s.Refresh();
            }

            /// <summary>True when the targeted layer is a linework layer (KanimPaint.Linework).</summary>
            public static bool IsLinework() => Aimed(out _) != null && KanimPaint.Linework.Of(KanimPaint.Current) != null;

            /// <summary>Layer > New Linework Layer (vector strokes): a new layer whose strokes are kept as lines and
            /// redrawn on every edit; the eraser removes whole lines.</summary>
            public static void NewLinework(KanimStudioScreen s)
            {
                Layers.AddLayer(s);
                KBatchedAnimController c = KanimStudio.Preview;
                if (c == null || Layers.Selected < 0) { Say("new linework layer: " + KanimStudio.Last); return; }
                string why = KanimPaint.Begin(c, Layers.Selected);
                string key = MaskKey();
                string r = why ?? KanimPaint.Linework.Create(key);
                Say(r == null ? $"new linework layer {key}: pen strokes are kept as lines, the eraser removes whole lines" : "new linework layer: " + r);
                LiveLog.Write("studio layers: linework " + key + ": " + (r ?? "ok"));
                s.Refresh();
            }

            /// <summary>Layer > Rasterize Linework: the linework layer becomes a plain layer with the same pixels.</summary>
            public static void Rasterize(KanimStudioScreen s)
            {
                if (!Writable(out string sym)) return;
                string r = KanimPaint.Linework.Rasterize();
                Say(r ?? $"rasterized {sym}: a plain layer now (save keeps it)");
                s.Refresh();
            }

            /// <summary>Layer > Luminance to Transparency on the selected layer (the selection limits it).</summary>
            public static void LumToAlpha(KanimStudioScreen s)
            {
                if (!Writable(out string sym)) { Say(KanimStudio.Last); return; }
                Say($"luminance to transparency {sym}: {KanimPaint.Ops.LuminanceToAlpha()} texel(s)");
                s.Refresh();
            }

            /// <summary>Window > Status Bar / Navigator: shows or hides the panel; the LAYER panel takes the
            /// navigator's room while it is hidden.</summary>
            public static void Window(KanimStudioScreen s, bool navigator)
            {
                if (!navigator)
                {
                    Transform st = s.transform.Find("status");
                    if (st == null) return;
                    st.gameObject.SetActive(!st.gameObject.activeSelf);
                    Say("status bar " + (st.gameObject.activeSelf ? "shown" : "hidden"));
                    return;
                }
                var nav = s.transform.Find("colA/NAVIGATOR") as RectTransform;
                var layer = s.transform.Find("colA/LAYER") as RectTransform;
                if (nav == null || layer == null) return;
                bool show = !nav.gameObject.activeSelf;
                nav.gameObject.SetActive(show);
                layer.offsetMax = new Vector2(layer.offsetMax.x, show ? nav.offsetMin.y - 2f : -2f);
                Say("navigator " + (show ? "shown" : "hidden"));
            }

            public static bool Shown(KanimStudioScreen s, string path)
            {
                Transform t = s.transform.Find(path);
                return t != null && t.gameObject.activeSelf;
            }

            /// <summary>Canvas > Flip / Rotate (KanimStudio.CanvasOp kinds 0..3).</summary>
            public static void Canvas(KanimStudioScreen s, int kind)
            {
                if (KanimPaint.Ops.Active) { Say("finish the transform first (Enter / Esc)"); return; }
                KanimStudio.CanvasOp(kind);
                LiveLog.Write("studio ops: " + KanimStudio.Last);
                s.Refresh();
            }

            /// <summary>Window > Hide Command Panels (Tab): the two docked columns and the timeline dock off, the desk
            /// takes their room; again brings them back.</summary>
            public static void Panels(KanimStudioScreen s)
            {
                Transform a = s.transform.Find("colA"), b = s.transform.Find("colB"), tl = s.transform.Find("timeline");
                if (a == null || s.centre == null) return;
                panelsHidden = a.gameObject.activeSelf;
                if (panelsHidden) savedMin = s.centre.offsetMin;
                a.gameObject.SetActive(!panelsHidden);
                if (b != null) b.gameObject.SetActive(!panelsHidden);
                if (tl != null) tl.gameObject.SetActive(!panelsHidden);
                s.centre.offsetMin = panelsHidden ? new Vector2(2f, Sai.StatusH + 2f) : savedMin;
                Say("command panels " + (panelsHidden ? "hidden" : "shown"));
            }

            public static void FullScreen()
            {
                bool on = !UnityEngine.Screen.fullScreen;
                UnityEngine.Screen.fullScreen = on;
                Say("full screen " + (on ? "on" : "off"));
            }

            // ------------------------------------------------------------ Layer > Transform (Ctrl+T)

            public static void StartTransform(KanimStudioScreen s)
            {
                if (!Writable(out string sym)) return;
                string why = KanimPaint.Ops.StartTransform();
                if (why == null && MultiSel.Active && KanimPaint.Current != null)
                {
                    // the other selected, unlocked layers follow the same pose (KanimPaint.MultiX).
                    List<int> take = new List<int>();
                    List<int> ats = MultiSel.Ats();
                    bool listed = KanimStudio.FrameElements(KanimStudio.PreviewBank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _);
                    int locked = 0;
                    for (int i = 0; i < ats.Count; i++)
                    {
                        if (ats[i] == KanimPaint.Current.Element) continue;
                        if (listed && ats[i] < els.Count && Layers.IsLocked(els[ats[i]].symbol)) { locked++; continue; }
                        take.Add(ats[i]);
                    }
                    int carried = KanimPaint.MultiX.Start(take, out int skipped);
                    if (carried > 0 || skipped + locked > 0) sym += $" + {carried} more layer(s)" + (skipped + locked > 0 ? $" ({skipped + locked} skipped: locked, linework, masked or on another page)" : "");
                }
                Say(why ?? $"transform {sym} {KanimPaint.Ops.Box.width} x {KanimPaint.Ops.Box.height}: drag inside to move, near the edge to scale, outside to turn (Shift 15°); arrows nudge; Enter applies, Esc cancels");
                s.Refresh();
            }

            /// <summary>Keys while a transform is open (from Keys.Tick): Enter / NumEnter apply, Esc cancels, arrows nudge
            /// one texel. Every other key is held back so tools, undo and layer commands cannot act mid-transform.
            /// True when a transform is open.</summary>
            public static bool XKeys(KanimStudioScreen s)
            {
                if (!KanimPaint.Ops.Active) return false;
                if (UnityEngine.Input.GetKeyDown(KeyCode.Return) || UnityEngine.Input.GetKeyDown(KeyCode.KeypadEnter))
                {
                    Say($"transform applied: {KanimPaint.Ops.Apply()} texel(s) changed");
                    s.Refresh();
                }
                else if (UnityEngine.Input.GetKeyDown(KeyCode.Escape))
                {
                    KanimPaint.Ops.Cancel();
                    Say("transform cancelled");
                    s.Refresh();
                }
                else
                {
                    Vector2 d = UnityEngine.Input.GetKeyDown(KeyCode.LeftArrow) ? Vector2.left : UnityEngine.Input.GetKeyDown(KeyCode.RightArrow) ? Vector2.right
                        : UnityEngine.Input.GetKeyDown(KeyCode.UpArrow) ? Vector2.up : UnityEngine.Input.GetKeyDown(KeyCode.DownArrow) ? Vector2.down : Vector2.zero;
                    if (d != Vector2.zero) { KanimPaint.Ops.Offset += d; KanimPaint.Ops.Render(); }
                }
                return true;
            }

            /// <summary>A left press on the desk while a transform is open (from Paint.Tick): picks move (inner 3/4 of
            /// the box), scale (the outer band; the axis or axes grabbed) or turn (outside), in page texels.</summary>
            public static void XDown(KanimStudioScreen s, Vector2 world)
            {
                xMode = 0;
                if (!KanimPaint.WorldToTexel(world, out Vector2 m)) return;
                RectInt box = KanimPaint.Ops.Box;
                Vector2 q = KanimPaint.Ops.Inverse(m);
                float u = (q.x - box.center.x) / Mathf.Max(0.5f, box.width / 2f), v = (q.y - box.center.y) / Mathf.Max(0.5f, box.height / 2f);
                x0Mouse = m; x0Offset = KanimPaint.Ops.Offset; x0Sx = KanimPaint.Ops.ScaleX; x0Sy = KanimPaint.Ops.ScaleY; x0Angle = KanimPaint.Ops.Angle;
                x0Grab = new Vector2(Math.Abs(u) > 0.75f ? u : 0f, Math.Abs(v) > 0.75f ? v : 0f);
                xMode = Math.Abs(u) <= 1f && Math.Abs(v) <= 1f ? (x0Grab == Vector2.zero ? 1 : 2) : 3;
            }

            public static void XDrag(KanimStudioScreen s, Vector2 world)
            {
                if (xMode == 0 || !KanimPaint.Ops.Active || !KanimPaint.WorldToTexel(world, out Vector2 m)) return;
                RectInt box = KanimPaint.Ops.Box;
                Vector2 centre = box.center + x0Offset;
                bool shift = UnityEngine.Input.GetKey(KeyCode.LeftShift) || UnityEngine.Input.GetKey(KeyCode.RightShift);
                if (xMode == 1)
                    KanimPaint.Ops.Offset = x0Offset + new Vector2(Mathf.Round(m.x - x0Mouse.x), Mathf.Round(m.y - x0Mouse.y));
                else if (xMode == 2)
                {
                    float cs = Mathf.Cos(x0Angle), sn = Mathf.Sin(x0Angle);
                    Vector2 d = m - centre, d0 = x0Mouse - centre;
                    float lx = cs * d.x + sn * d.y, ly = -sn * d.x + cs * d.y, l0x = cs * d0.x + sn * d0.y, l0y = -sn * d0.x + cs * d0.y;
                    float fx = x0Grab.x != 0f && Math.Abs(l0x) > 0.25f ? lx / l0x : 1f, fy = x0Grab.y != 0f && Math.Abs(l0y) > 0.25f ? ly / l0y : 1f;
                    if (shift) { float f = x0Grab.x != 0f && x0Grab.y != 0f ? (fx + fy) / 2f : x0Grab.x != 0f ? fx : fy; fx = fy = f; }
                    KanimPaint.Ops.ScaleX = x0Sx * fx;
                    KanimPaint.Ops.ScaleY = x0Sy * fy;
                }
                else
                {
                    float a = Mathf.Atan2(m.y - centre.y, m.x - centre.x) - Mathf.Atan2(x0Mouse.y - centre.y, x0Mouse.x - centre.x);
                    float ang = x0Angle + a;
                    if (shift) ang = Mathf.Round(ang / (15f * Mathf.Deg2Rad)) * (15f * Mathf.Deg2Rad);
                    KanimPaint.Ops.Angle = ang;
                }
                KanimPaint.Ops.Render();
            }

            // ------------------------------------------------------------ overlay

            /// <summary>Places the selection outline and the transform box each frame (from the screen's Update).</summary>
            public static void Tick(KanimStudioScreen s)
            {
                if (s.centre == null) return;
                if (lines == null || lines.Length != 16 || lines[0] == null || lines[0].parent != s.centre)
                {
                    if (lines != null) foreach (RectTransform l in lines) if (l != null) Destroy(l.gameObject);
                    lines = new RectTransform[16];
                    for (int i = 0; i < 16; i++)
                    {
                        var go = new GameObject("sel-line", typeof(RectTransform));
                        go.layer = 5;
                        var rt = (RectTransform)go.transform;
                        rt.SetParent(s.centre, false);
                        var img = go.AddComponent<Image>();
                        img.raycastTarget = false;
                        img.color = (i / 4) % 2 == 0 ? new Color(1f, 1f, 1f, 0.9f) : new Color(0f, 0f, 0f, 1f);
                        rt.pivot = new Vector2(0.5f, 0.5f);
                        lines[i] = rt;
                    }
                }
                KanimPaint.Target t = KanimPaint.Current;
                bool aimed = t != null && t.Page != null && t.Controller == KanimStudio.Preview && t.Element == Layers.Selected;
                bool xf = aimed && KanimPaint.Ops.Active;
                RectInt? sel = KanimPaint.Selection;
                bool mq = aimed && !xf && ShowSelection && sel != null && !KanimPaint.SelMask.On;
                SelView.Tick(s, t, aimed && !xf && ShowSelection);
                if (mq)
                {
                    RectInt r = sel.Value;
                    mq = Quad(s, t, 0, new[] { new Vector2(r.xMin, r.yMin), new Vector2(r.xMax, r.yMin), new Vector2(r.xMax, r.yMax), new Vector2(r.xMin, r.yMax) });
                }
                for (int i = 0; i < 8; i++) lines[i].gameObject.SetActive(mq);
                if (xf)
                {
                    RectInt b = KanimPaint.Ops.Box;
                    xf = Quad(s, t, 8, new[] { KanimPaint.Ops.Forward(b.xMin, b.yMin), KanimPaint.Ops.Forward(b.xMax, b.yMin), KanimPaint.Ops.Forward(b.xMax, b.yMax), KanimPaint.Ops.Forward(b.xMin, b.yMax) });
                }
                for (int i = 8; i < 16; i++) lines[i].gameObject.SetActive(xf);
            }

            /// <summary>Lines <paramref name="first"/>..+7: the closed quad through four page points, a 3 px light pass
            /// under a 1 px dark one. False if a corner has no screen position.</summary>
            private static bool Quad(KanimStudioScreen s, KanimPaint.Target t, int first, Vector2[] texels)
            {
                var p = new Vector2[4];
                Vector2 half = new Vector2(UnityEngine.Screen.width / 2f, UnityEngine.Screen.height / 2f);
                for (int i = 0; i < 4; i++)
                    if (!KanimPaint.Ops.WorldOf(t, texels[i].x, texels[i].y, out Vector2 w) ||
                        !RectTransformUtility.ScreenPointToLocalPointInRectangle(s.centre, w + half, null, out p[i])) return false;
                for (int pass = 0; pass < 2; pass++)
                    for (int i = 0; i < 4; i++)
                    {
                        RectTransform l = lines[first + pass * 4 + i];
                        Vector2 a = p[i], b = p[(i + 1) % 4], d = b - a;
                        l.anchorMin = l.anchorMax = s.centre.pivot;
                        l.anchoredPosition = (a + b) / 2f;
                        l.sizeDelta = new Vector2(d.magnitude + (pass == 0 ? 2f : 0f), pass == 0 ? 3f : 1f);
                        l.localEulerAngles = new Vector3(0f, 0f, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
                        l.SetAsLastSibling();
                    }
                return true;
            }
        }

        /// <summary>
        /// the outline of a lasso / wand / SelPen selection (KanimPaint.SelMask), drawn as a texture over
        /// the shape's rectangle with its edge texels in alternating black and white (SAI's marching ants, standing
        /// still), and the lasso's path while it is dragged. Children of the canvas centre like the rectangle marquee
        /// (LayerOps.Quad), placed from the page corners each frame so zoom, pan, rotation and flip follow. A new nested
        /// type (EnC).
        /// </summary>
        internal static class SelView
        {
            private static RawImage img;
            private static Texture2D tex;
            private static int shown = -1;
            private static readonly List<RectTransform> segs = new List<RectTransform>();

            public static void Tick(KanimStudioScreen s, KanimPaint.Target t, bool show)
            {
                if (img == null || img.transform.parent != s.centre)
                {
                    if (img != null) Destroy(img.gameObject);
                    var go = new GameObject("sel-mask", typeof(RectTransform));
                    go.layer = 5;
                    ((RectTransform)go.transform).SetParent(s.centre, false);
                    img = go.AddComponent<RawImage>();
                    img.raycastTarget = false;
                    shown = -1;
                    foreach (RectTransform r in segs) if (r != null) Destroy(r.gameObject);
                    segs.Clear();
                }
                bool on = show && KanimPaint.SelMask.On && Place(s, t);
                img.gameObject.SetActive(on);
                Path(s, Paint.SelTools.Path);
            }

            private static bool Place(KanimStudioScreen s, KanimPaint.Target t)
            {
                RectInt b = KanimPaint.SelMask.Box;
                if (!Local(s, t, b.xMin, b.yMin, out Vector2 p0) || !Local(s, t, b.xMax, b.yMin, out Vector2 p1) || !Local(s, t, b.xMin, b.yMax, out Vector2 p3))
                    return false;
                if (shown != KanimPaint.SelMask.Version || tex == null)
                {
                    shown = KanimPaint.SelMask.Version;
                    if (tex == null || tex.width != b.width || tex.height != b.height)
                    {
                        if (tex != null) Destroy(tex);
                        tex = new Texture2D(b.width, b.height, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
                    }
                    var px = new Color32[b.width * b.height];
                    for (int y = b.yMin; y < b.yMax; y++)
                        for (int x = b.xMin; x < b.xMax; x++)
                        {
                            if (!KanimPaint.SelMask.In(x, y)) continue;
                            bool edge = !KanimPaint.SelMask.In(x - 1, y) || !KanimPaint.SelMask.In(x + 1, y) || !KanimPaint.SelMask.In(x, y - 1) || !KanimPaint.SelMask.In(x, y + 1);
                            int k = (y - b.yMin) * b.width + x - b.xMin;
                            px[k] = edge ? (((x + y) / 2) % 2 == 0 ? new Color32(0, 0, 0, 255) : new Color32(255, 255, 255, 255)) : new Color32(80, 140, 255, 40);
                        }
                    tex.SetPixels32(px);
                    tex.Apply(false);
                    img.texture = tex;
                }
                var rt = (RectTransform)img.transform;
                Vector2 u = p1 - p0, v = p3 - p0;
                rt.anchorMin = rt.anchorMax = s.centre.pivot;
                rt.pivot = Vector2.zero;
                rt.anchoredPosition = p0;
                rt.sizeDelta = new Vector2(u.magnitude, v.magnitude);
                rt.localEulerAngles = new Vector3(0f, 0f, Mathf.Atan2(u.y, u.x) * Mathf.Rad2Deg);
                rt.localScale = new Vector3(1f, u.x * v.y - u.y * v.x < 0f ? -1f : 1f, 1f);
                rt.SetAsLastSibling();
                return true;
            }

            private static bool Local(KanimStudioScreen s, KanimPaint.Target t, float x, float y, out Vector2 p)
            {
                p = default;
                Vector2 half = new Vector2(UnityEngine.Screen.width / 2f, UnityEngine.Screen.height / 2f);
                return KanimPaint.Ops.WorldOf(t, x, y, out Vector2 w) && RectTransformUtility.ScreenPointToLocalPointInRectangle(s.centre, w + half, null, out p);
            }

            /// <summary>The lasso path (world points, screen pixels from the centre) as 1 px segments, closed back to its start.</summary>
            private static void Path(KanimStudioScreen s, List<Vector2> path)
            {
                int n = path == null || path.Count < 2 ? 0 : path.Count;
                Vector2 half = new Vector2(UnityEngine.Screen.width / 2f, UnityEngine.Screen.height / 2f);
                for (int i = 0; i < n; i++)
                {
                    if (i >= segs.Count)
                    {
                        var go = new GameObject("lasso-seg", typeof(RectTransform));
                        go.layer = 5;
                        var r = (RectTransform)go.transform;
                        r.SetParent(s.centre, false);
                        var im = go.AddComponent<Image>();
                        im.raycastTarget = false;
                        im.color = i % 2 == 0 ? new Color(0f, 0f, 0f, 1f) : new Color(1f, 1f, 1f, 1f);
                        r.pivot = new Vector2(0.5f, 0.5f);
                        segs.Add(r);
                    }
                    RectTransform l = segs[i];
                    if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(s.centre, path[i] + half, null, out Vector2 a) ||
                        !RectTransformUtility.ScreenPointToLocalPointInRectangle(s.centre, path[(i + 1) % n] + half, null, out Vector2 b))
                    { l.gameObject.SetActive(false); continue; }
                    Vector2 d = b - a;
                    l.anchorMin = l.anchorMax = s.centre.pivot;
                    l.anchoredPosition = (a + b) / 2f;
                    l.sizeDelta = new Vector2(d.magnitude + 1f, 1f);
                    l.localEulerAngles = new Vector3(0f, 0f, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
                    l.gameObject.SetActive(true);
                    l.SetAsLastSibling();
                }
                for (int i = n; i < segs.Count; i++)
                    if (segs[i] != null && segs[i].gameObject.activeSelf) segs[i].gameObject.SetActive(false);
            }
        }

        /// <summary>SAI's views (View > Create New View / Close View / Close All Views / Select View from List, Ctrl+Tab and
        /// Shift+Ctrl+Tab): tabs under the canvas, each a kanim with its own zoom, pan, rotation and flip. The current view
        /// is the canvas: Sync copies the screen's view state into it, and a kanim no view shows yet (New, Open, a load from
        /// the panel) gets a view of its own, as SAI opens every document in a new view. A new nested type (EnC).</summary>
        internal static class Views
        {
            internal sealed class View
            {
                public string Name;
                public float Zoom = 2f, Rotation;
                public Vector2 Pan;
                public bool Flip;
            }

            internal static readonly List<View> All = new List<View>();
            internal static int At = -1;
            private static RectTransform strip;
            private static string built;

            private static View Current => At >= 0 && At < All.Count ? All[At] : null;

            /// <summary>The tab strip in the status bar (the screen build).</summary>
            internal static void Build(RectTransform statusBar)
            {
                strip = Box(statusBar, "views", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                strip.gameObject.AddComponent<LayoutElement>().preferredWidth = 460f;
                strip.gameObject.AddComponent<RectMask2D>();
                var row = strip.gameObject.AddComponent<HorizontalLayoutGroup>();
                row.spacing = 2;
                row.childForceExpandWidth = false;
                row.childForceExpandHeight = true;
                row.childControlWidth = true;
                row.childControlHeight = true;
                built = null;
            }

            internal static void Sync(KanimStudioScreen s)
            {
                if (KanimStudio.Name == null) { All.Clear(); At = -1; }
                else
                {
                    View v = Current;
                    if (v == null || v.Name != KanimStudio.Name)
                    {
                        All.Add(new View { Name = KanimStudio.Name });
                        At = All.Count - 1;
                    }
                    v = All[At];
                    v.Zoom = s.zoom; v.Pan = s.pan; v.Rotation = s.rotation; v.Flip = s.flip;
                }
                Draw(s);
            }

            private static string Label(View v) =>
                v.Name + " " + Mathf.RoundToInt(v.Zoom * 100f) + "%" + (KanimPaint.Unsaved && v.Name == KanimStudio.Name ? " *" : "");

            private static void Draw(KanimStudioScreen s)
            {
                if (strip == null) return;
                var key = new System.Text.StringBuilder(At + "|");
                foreach (View v in All) key.Append(Label(v)).Append('|');
                if (All.Count == 0) key.Append("none");
                if (key.ToString() == built) return;
                built = key.ToString();
                foreach (Transform c in strip) { c.gameObject.SetActive(false); Destroy(c.gameObject); }
                if (All.Count == 0) { Tab(s, "no project", true, null); return; }
                for (int i = 0; i < All.Count; i++)
                {
                    int at = i;
                    Tab(s, Label(All[i]), i == At, () => Switch(s, at));
                }
            }

            private static void Tab(KanimStudioScreen s, string label, bool on, System.Action click)
            {
                RectTransform t = Box(strip, "view", Skin.Edge, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                t.gameObject.AddComponent<LayoutElement>().preferredWidth = 150f;
                RectTransform face = Box(t, "face", on ? Skin.Field : Skin.Face, Vector2.zero, Vector2.one, new Vector2(1, 0), new Vector2(-1, -1));
                TextMeshProUGUI tx = Text(face, label, 12, TextAlignmentOptions.MidlineLeft);
                Fill(tx.rectTransform, 6, 0, -4, 0);
                tx.overflowMode = TextOverflowModes.Ellipsis;
                if (click != null) t.gameObject.AddComponent<Button>().onClick.AddListener(() => click());
            }

            private static void Put(KanimStudioScreen s, View v)
            {
                s.zoom = v.Zoom; s.pan = v.Pan; s.rotation = v.Rotation; s.flip = v.Flip;
            }

            /// <summary>Makes view <paramref name="i"/> the canvas: its kanim (opened when another one is open; KanimStudio.Open
            /// refuses over unsaved strokes) and its view state.</summary>
            private static void Switch(KanimStudioScreen s, int i)
            {
                if (i < 0 || i >= All.Count) return;
                View to = All[i];
                if (to.Name != KanimStudio.Name)
                {
                    string from = KanimStudio.Name;
                    string why = KanimStudio.Open(to.Name);
                    if (why != null && KanimStudio.Name == null)
                    {
                        // The kanim is gone from disk: drop its view, keep the one that was open.
                        All.RemoveAt(i);
                        if (At > i) At--;
                        if (from != null) KanimStudio.Open(from);
                        KanimStudio.Last = "view " + to.Name + ": " + why;
                        s.OnKanimChanged();
                        return;
                    }
                    if (why != null) { s.Refresh(); return; }
                    At = i;
                    Put(s, to);
                    s.OnKanimChanged();
                }
                else
                {
                    At = i;
                    Put(s, to);
                    s.ApplyView();
                }
                KanimStudio.Last = "view " + (i + 1) + " of " + All.Count + ": " + to.Name;
                LiveLog.Write("studio views: " + KanimStudio.Last);
                s.Refresh();
            }

            internal static void New(KanimStudioScreen s)
            {
                s.Refresh();
                View v = Current;
                if (v == null) return;
                All.Insert(At + 1, new View { Name = v.Name, Zoom = v.Zoom, Pan = v.Pan, Rotation = v.Rotation, Flip = v.Flip });
                At++;
                KanimStudio.Last = "new view " + (At + 1) + " of " + All.Count + ": " + v.Name;
                LiveLog.Write("studio views: " + KanimStudio.Last);
                s.Refresh();
            }

            internal static void Close(KanimStudioScreen s)
            {
                View v = Current;
                if (v == null) return;
                bool last = All.FindAll(o => o.Name == v.Name).Count == 1;
                if (last && KanimPaint.Unsaved) { KanimStudio.Last = "save (Ctrl+S) or undo the paint strokes first: this is the last view of " + v.Name; s.Refresh(); return; }
                int was = At;
                All.RemoveAt(was);
                LiveLog.Write("studio views: closed view " + (was + 1) + " (" + v.Name + "), " + All.Count + " left");
                if (All.Count == 0) { CloseAll(s); return; }
                // Another view of the same kanim first (no reload), else the view that took this one's place.
                int next = -1;
                for (int d = 0; d < All.Count && next < 0; d++)
                {
                    if (was - 1 - d >= 0 && All[was - 1 - d].Name == v.Name) next = was - 1 - d;
                    else if (was + d < All.Count && All[was + d].Name == v.Name) next = was + d;
                }
                if (next < 0) next = Math.Min(was, All.Count - 1);
                At = next;
                KanimStudio.Last = "closed view " + (was + 1) + ": view " + (next + 1) + " of " + All.Count + ": " + All[next].Name;
                if (All[next].Name == v.Name) { Put(s, All[next]); s.ApplyView(); }
                else Switch(s, next);
                s.Refresh();
            }

            internal static void CloseAll(KanimStudioScreen s)
            {
                if (KanimPaint.Unsaved) { KanimStudio.Last = "save (Ctrl+S) or undo the paint strokes first: closing every view lets the kanim go"; s.Refresh(); return; }
                All.Clear();
                At = -1;
                KanimStudio.Close();
                KanimStudio.Last = "closed every view: no kanim open (File > New... or Open...)";
                LiveLog.Write("studio views: " + KanimStudio.Last);
                s.OnKanimChanged();
            }

            internal static void Step(KanimStudioScreen s, int d)
            {
                if (All.Count < 2) return;
                Switch(s, ((At < 0 ? 0 : At) + d + All.Count) % All.Count);
            }

            internal static void List(KanimStudioScreen s)
            {
                int shown = Math.Min(All.Count, 12);
                RectTransform body = Column(s.Popup("Select View from List", 90 + 32 * Math.Max(1, shown)));
                for (int i = 0; i < shown; i++)
                {
                    int at = i;
                    View v = All[i];
                    KanimStudioScreen.Button(body, (i == At ? "> " : "") + (i + 1) + ". " + Label(v) + $"  {v.Rotation:0}\u00B0" + (v.Flip ? "  flipped" : ""),
                        () => { s.ClosePopup(); Switch(s, at); }, 420f);
                }
                KanimStudioScreen.Button(body, "Cancel", s.ClosePopup, 420f);
            }

            /// <summary>File > Save as renamed the open kanim: its views follow it (SAI renames the document).</summary>
            internal static void Renamed(string from, string to)
            {
                if (from == null) return;
                foreach (View v in All) if (v.Name == from) v.Name = to;
            }
        }

        /// <summary>Hover tooltips: one poll per frame of the UI under the pointer, so no widget
        /// builder changes. The hovered control's visible label (or its icon's name, Icons.NameOf) is looked up in
        /// <see cref="Say"/>, and its shortcut in the key table (Keys.Shortcut); the tip shows after a short rest.</summary>
        /// <summary>A control's own tooltip text (Tips.Set), for controls whose label cannot name them.</summary>
        /// <summary>The last tooltip text Dope handed Tips.Hover (a new type: HotReload refuses new fields on Tips).</summary>
        internal static class DopeTip { public static string Last; }

        /// <summary>Set by Export's "Make it a building...": the next Copy from game picker picks the project's base building.</summary>
        internal static class BuildPick
        {
            public static bool On;
            /// <summary>set by Building Code's
            /// prompt, so the building pick ends in the code screen.</summary>
            public static bool ThenCode;
        }

        internal sealed class TipText : MonoBehaviour
        {
            public string Text;
        }

        internal static class Tips
        {
            private static readonly Dictionary<string, (string text, string keys)> Say = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
            {
                // icon buttons (Icons.IconBtn)
                ["newlayer"] = ("New layer: an empty paint layer (a new symbol of the kanim)", "New Layer"),
                ["newline"] = ("New linework layer: editable lines, rasterized into the symbol", "New Linework Layer"),
                ["newset"] = ("New layer set: a folder that groups layers", "New Layer Set"),
                ["up"] = ("Move the selected layer up", "Move Layer Up"),
                ["down"] = ("Move the selected layer down", "Move Layer Down"),
                ["trash"] = ("Delete the selected layer or layer set", "Delete Layer"),
                ["minus"] = ("Zoom out", "Zoom Out"),
                ["plus"] = ("Zoom in", "Zoom In"),
                ["reset-zoom"] = ("Zoom to 100%", "Non-scaled Image"),
                ["reset-rot"] = ("Rotation back to 0°", "Reset View Rotation"),
                ["rotl"] = ("Turn the view 15° left (the art is not changed)", null),
                ["rotr"] = ("Turn the view 15° right (the art is not changed)", null),
                ["undo"] = ("Undo the last paint action", "Undo"),
                ["redo"] = ("Redo the action undone last", "Redo"),
                ["deselect"] = ("Clear the selection", "Clear Selection"),
                ["flip"] = ("Mirror the view (the art is not changed)", "Flip View Horizontally"),
                ["select"] = ("Selection: drag a rectangle to select pixels", "Selection"),
                ["move"] = ("Move: drag moves the selected layer", null),
                ["zoom"] = ("Zoom: click zooms in, Shift + click zooms out", null),
                ["rotate"] = ("Rotate: drag left or right turns the view", null),
                ["hand"] = ("Hand: drag pans the view (Space pans from any tool)", null),
                ["reference"] = ("Reference image: drag it on the canvas; its settings show under the tools", null),
                ["chain"] = ("Width and height linked: click to change them each on its own", null),
                ["unchain"] = ("Width and height free: click to link them", null),
                ["picker"] = ("Color picker: click takes the color under the pointer (Alt + click from any tool)", null),
                ["edge0"] = ("Brush edge: hard", null),
                ["edge1"] = ("Brush edge: soft", null),
                ["edge2"] = ("Brush edge: softer", null),
                ["edge3"] = ("Brush edge: softest", null),
                // paint tools (Paint.Kit) and their settings
                ["Pencil"] = ("Pencil: hard pixel edges, for pixel art", "Pencil"),
                ["AirBrush"] = ("AirBrush: soft spray that builds up", "AirBrush"),
                ["Brush"] = ("Brush: soft-edged painting brush", "Brush"),
                ["Eraser"] = ("Eraser: erases to transparent", "Eraser"),
                ["Bucket"] = ("Bucket: fills an area with the current color", "Bucket"),
                ["Size"] = ("Brush size in pixels", "Increase Brush Size"),
                ["Density"] = ("Brush density: how much paint each dab lays down", null),
                ["(square)"] = ("Square brush tip", null),
                ["(simple circle)"] = ("Round brush tip", null),
                ["Spread"] = ("Brush shape: a ragged, eaten edge", null),
                ["Spread&Noise"] = ("Brush shape: a ragged edge with grain inside", null),
                ["Bristle"] = ("Brush shape: bristle streaks along the stroke", null),
                ["Flat Bristle"] = ("Brush shape: a flat bristle brush, wide across the stroke", null),
                ["Contiguous fill"] = ("Bucket fills only the connected area, not every matching pixel", null),
                ["Fill tolerance"] = ("How different a color may be and still be filled", null),
                ["Deselect"] = ("Clear the selection", "Clear Selection"),
                ["Opacity"] = ("Layer opacity", null),
                ["H"] = ("Hue", null),
                ["S"] = ("Saturation", null),
                ["V"] = ("Value (brightness)", null),
                // layer panel
                ["Preserve Opacity"] = ("Paint only where the layer already has pixels", null),
                ["Clipping Group"] = ("Show this layer only where the layer below has pixels", null),
                ["Selection Source"] = ("Not available yet", null),
                ["Bloom"] = ("Bloom: this symbol glows in game", null),
                ["On light"] = ("On light: this symbol shows only while the building is lit / powered", null),
                ["Selection"] = ("Show the selection outline", "Show Selection"),
                // navigator
                ["Zoom"] = ("Zoom of the canvas view", null),
                ["Angle"] = ("Rotation of the canvas view", null),
                // timeline
                ["|<"] = ("First frame", null),
                ["<"] = ("Previous frame", "Previous Frame"),
                [">"] = ("Next frame", "Next Frame"),
                [">|"] = ("Last frame", null),
                ["Play"] = ("Play the animation", "Play / Stop"),
                ["Stop"] = ("Stop the animation", "Play / Stop"),
                ["Key"] = ("Make this frame a key frame (or unmake it); Bake fills the frames between keys", null),
                ["Bake"] = ("Fill every frame between key frames of this bank", null),
                ["+ Frame"] = ("Insert an empty frame after this one", null),
                ["Duplicate"] = ("Insert a copy of this frame after it", null),
                ["Delete"] = ("Delete this frame", null),
                ["Frame rate"] = ("Frames per second of this bank", null),
                // ports and data
                ["In"] = ("Place input ports", null),
                ["Out"] = ("Place output ports", null),
                ["Place"] = ("Place ports: click a cell of the building", null),
                ["Data"] = ("The building's data (size, ports and stats)", null),
                ["Ports"] = ("Back to the ports view", null),
                ["Width"] = ("Building width in cells", null),
                ["Height"] = ("Building height in cells", null),
                // dialogs
                ["Override the game's"] = ("Keep the game's name: exported to a mod, it replaces the game's art for this building", null),
                ["As new kanim"] = ("A new kanim with the name below; the game's building keeps its own art", null),
                ["As new building"] = ("A new kanim and a new buildable building with the name below (in the build menu after Export and a relaunch)", null),
                ["New mod for this project"] = ("Make a new mod in mods/Local for this project, tagged as studio-made, and export into it", null),
                ["Create and export"] = ("Make the mod, export the project into it and enable it; the game loads its art at the next launch", null),
                ["All"] = ("Show every kanim in mods", null),
                ["Studio-made"] = ("Show only kanims made with the studio", null),
                ["Other mods"] = ("Show only kanims the studio did not make", null),
                ["Defaults"] = ("Back to the default settings", null),
            };

            private static readonly List<RaycastResult> hits = new List<RaycastResult>();
            private static GameObject over;
            private static string tip;
            private static float since;
            private static RectTransform box;
            private static TextMeshProUGUI boxText;

            /// <summary>A label as the table keys it: no check mark, current-item mark or trailing "...".</summary>
            internal static string Clean(string label)
            {
                string t = (label ?? "").Trim();
                if (t.StartsWith("✓", StringComparison.Ordinal) || t.StartsWith(">", StringComparison.Ordinal) && t.Length > 2 && t[1] == ' ')
                    t = t.Substring(1).Trim();
                if (t.EndsWith("...", StringComparison.Ordinal)) t = t.Substring(0, t.Length - 3).Trim();
                if (t.EndsWith("…", StringComparison.Ordinal)) t = t.Substring(0, t.Length - 1).Trim();
                return t;
            }

            public static void Tick(KanimStudioScreen s)
            {
                GameObject now = null;
                var es = UnityEngine.EventSystems.EventSystem.current;
                bool pressed = UnityEngine.Input.GetMouseButton(0) || UnityEngine.Input.GetMouseButton(1);
                // The UI raycast (~0.6 ms) runs only when the mouse moved; a still pointer keeps the last result.
                Vector3 mouse = UnityEngine.Input.mousePosition;
                bool moved = mouse != FrameCache.TipMouse;
                FrameCache.TipMouse = mouse;
                if (!moved && !pressed) now = over;
                else if (es != null && !pressed)
                {
                    hits.Clear();
                    es.RaycastAll(new PointerEventData(es) { position = UnityEngine.Input.mousePosition }, hits);
                    if (hits.Count > 0 && hits[0].gameObject.GetComponentInParent<KanimStudioScreen>() == s) now = Control(hits[0].gameObject);
                }
                if (now != over)
                {
                    over = now;
                    since = Time.unscaledTime;
                    tip = now != null ? Text(s, now) : null;
                    Hide();
                }
                if (tip != null && (box == null || !box.gameObject.activeSelf) && Time.unscaledTime - since > 0.5f) Show(s);
            }

            /// <summary>The control a pointer hit belongs to: the nearest Selectable or slider, not past the screen.</summary>
            private static GameObject Control(GameObject hit)
            {
                Transform t = hit.transform;
                for (int up = 0; up < 5 && t != null; up++, t = t.parent)
                {
                    if (t.GetComponent<KanimStudioScreen>() != null) return null;
                    if (t.GetComponent<TMP_InputField>() != null || t.GetComponent<Scrollbar>() != null) return null;
                    if (t.GetComponent<Selectable>() != null || t.name == "slider") return t.gameObject;
                }
                return null;
            }

            private static string Text(KanimStudioScreen s, GameObject control) => Describe(s, control, out _);

            /// <summary>Marks a control whose label cannot name it (a combo showing "100%") with its tooltip.</summary>
            public static void Set(Component c, string text)
            {
                if (c == null) return;
                Transform t = c.transform;
                while (t != null && t.GetComponent<Selectable>() == null && t.name != "slider") t = t.parent;
                if (t == null) t = c.transform;
                TipText tt = t.GetComponent<TipText>() ?? t.gameObject.AddComponent<TipText>();
                tt.Text = text;
            }

            /// <summary>The tooltip of <paramref name="control"/>: its TipText; else the Say entry of its label or icon;
            /// else a menu-bar entry's menu; else the Say entry of the label left of it (Stabilizer [3]); else a command of
            /// the key table with that name (its shortcut). <paramref name="weak"/> = only the bare label was found.</summary>
            private static string Describe(KanimStudioScreen s, GameObject control, out bool weak)
            {
                weak = false;
                TipText own = control.GetComponent<TipText>();
                if (own != null && !string.IsNullOrEmpty(own.Text)) return own.Text;
                if (!Say.ContainsKey("menu:File"))
                {
                    Say["menu:File"] = ("File: new, open, save and export projects", null);
                    Say["menu:Edit"] = ("Edit: undo, redo, cut, copy, paste", null);
                    Say["menu:Canvas"] = ("Canvas: canvas size and the whole-image operations", null);
                    Say["menu:Layer"] = ("Layer: add, order, merge, mask and transform layers", null);
                    Say["menu:Selection"] = ("Selection: clear, invert, show and select all", null);
                    Say["menu:Filter"] = ("Filter: hue, saturation, brightness and contrast of the layer", null);
                    Say["menu:View"] = ("View: zoom, rotate, flip and reset the view; views; theme", null);
                    Say["menu:Animation"] = ("Animation: banks, frames and playback", null);
                    Say["menu:Window"] = ("Window: show or hide the panels", null);
                    Say["menu:Others"] = ("Others: keyboard shortcuts, options, version info", null);
                    Say["menu:Report Issue"] = ("Report a bug: saves your note, a screenshot, the save, cell data and logs as one zip to send in", null);
                }
                if (!Say.ContainsKey("Save and quit"))
                    Say["Save and quit"] = ("Save the project (and the colony, when the studio was opened from one) and quit to the desktop", null);
                if (control.name.StartsWith("menu-", StringComparison.Ordinal) && Say.TryGetValue("menu:" + control.name.Substring(5), out (string text, string keys) menu))
                    return menu.text;
                string ctx = Context(control);
                if (ctx != null) return ctx;
                string direct = Lookup(s, control);
                if (direct != null) return direct;
                // A label just left of the control names it (Stabilizer [3], Opacity [100]).
                Transform parent = control.transform.parent;
                int at = control.transform.GetSiblingIndex();
                if (parent != null && at > 0)
                {
                    Transform left = parent.GetChild(at - 1);
                    TMP_Text lt = left.GetComponent<TMP_Text>();
                    if (lt != null && left.GetComponent<Selectable>() == null && Say.TryGetValue(Clean(lt.text), out (string text, string keys) near))
                        return near.text;
                }
                TMP_Text label = control.GetComponentsInChildren<TMP_Text>().FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.text));
                string name = label != null ? Clean(label.text) : null;
                if (string.IsNullOrEmpty(name)) return null;
                string sc = Keys.Shortcut(s, name);
                weak = sc == null;
                return sc != null ? name + "   (" + sc + ")" : name;
            }

            /// <summary>Tooltips that come from where a control sits or which list its value is from, not its label: the
            /// frame, bank, size and swatch strips, layer rows, the expand buttons, and combos and strength sliders whose
            /// text is their current value (KanimStudioScreen.cs Thin.Combo, Sai.Slider with an empty label).</summary>
            private static string Context(GameObject control)
            {
                if (!Say.ContainsKey("ctx:v2"))
                {
                    Say["ctx:v2"] = ("", null);
                    Say["Texture"] = ("Paint effect texture of this layer: a grain laid over its pixels in game", null);
                    Say["Effect"] = ("Paint effect of this layer: an outline or glow drawn around its pixels", null);
                    Say["Scale"] = ("Scale of the texture, in percent", null);
                    Say["Width"] = ("Width of the effect, in pixels", null);
                    Say["Min Size"] = ("Smallest brush size at the lightest pen pressure, in percent of the size", null);
                    Say["Blending"] = ("How much the brush mixes with the color already on the layer", null);
                    Say["Dilution"] = ("How much the brush thins the paint with transparency", null);
                    Say["Persistence"] = ("How long the color the brush picked up keeps mixing along the stroke", null);
                    Say["Keep Opacity"] = ("Blending keeps the layer's opacity instead of mixing in transparency", null);
                    Say["Edge Hardness"] = ("How sharp the brush edge is", null);
                    Say["Min Density"] = ("Lowest density at the lightest pen pressure", null);
                    Say["Max Dens Prs."] = ("Pen pressure at which density reaches its maximum", null);
                    Say["Hard <-> Soft"] = ("Pen pressure curve: low = hard response, high = soft", null);
                    Say["Dens"] = ("Pen pressure changes density", null);
                    Say["Blend"] = ("Pen pressure changes blending", null);
                    Say["Quality"] = ("Brush quality: higher is smoother and slower", null);
                    Say["Paint Effects"] = ("Show or hide the paint effect settings of this layer", null);
                    Say["Advanced Settings"] = ("Show or hide the advanced brush settings", null);
                }
                if (!Say.ContainsKey("ctx:v3"))
                {
                    Say["ctx:v3"] = ("", null);
                    Say["Mode"] = ("Blend mode of this layer: how it draws over the layers below", null);
                    Say["Marker"] = ("Marker: a firm round brush that mixes a little with the color under it", null);
                    Say["Legacy Pen"] = ("Legacy Pen: a hard 1 px pen with no pressure or mixing, for pixel lines", null);
                }
                if (!Say.ContainsKey("ctx:v4"))
                {
                    Say["ctx:v4"] = ("", null);
                    Say["undo"] = ("Undo the last edit: a paint stroke or any studio file edit (keys, layers, pulse, ports)", "Undo");
                    Say["redo"] = ("Redo the edit undone last", "Redo");
                    Say["Auto Key"] = ("Auto Key: on, every change in PROPERTIES or on the canvas makes a key at this frame; off, it changes the key here, or the whole bank when the property has one value", null);
                }
                if (!Say.ContainsKey("ctx:v5"))
                {
                    Say["ctx:v5"] = ("", null);
                    Say["Graph"] = ("Graph editor: the dope sheet shows the picked property row's value curve instead of the keys (click a property row's name, e.g. X under an opened part); drag a key's dot up or down to change its value. Click again for the keys", "Graph Editor");
                }
                if (control.name == "keydiamond")
                    return "Key of this property at this frame. Filled: a key here (click removes it). Hollow: it changes over the bank but has no key here (click adds one with the value shown). Faint: one value for the whole bank (click adds a key here)";
                TMP_Text first = control.GetComponentsInChildren<TMP_Text>().FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.text));
                string label = first != null ? Clean(first.text) : "";
                Transform up = control.transform.parent;
                string inside = "";
                for (int i = 0; i < 8 && up != null; i++, up = up.parent) inside += "/" + up.name + "/";
                if (inside.Contains("/frames/"))
                    return "Frame " + label.Replace("\u2022", "") + ": click holds the canvas on this frame" + (label.Contains("\u2022") ? " (a key frame)" : "");
                if (inside.Contains("/banks/"))
                {
                    if (label == "+") return "Add a new bank (an animation) with one frame";
                    if (label == "Cycle") return "Cycle: play the kanim's banks one after another, as the building plays them";
                    return "Bank " + label + ": show and play this animation";
                }
                if (inside.Contains("/ports-list/") && KanimPorts.Kinds.Contains(label.ToLowerInvariant()))
                    return label + " port: the kind of port the next click places";
                if (control.name == "view" && inside.Contains("/views/"))
                    return "View " + label + ": click switches to it; each view keeps its own zoom, angle and pan";
                if (inside.Contains("/sizes/")) return "Brush size " + label + " px";
                if (control.name == "slot" && inside.Contains("/custom-swatches/"))
                    return "Custom color: click picks it; right click stores the current color here or clears it";
                if (inside.Contains("/layers-list/"))
                {
                    if (control.name == "eye") return "Show / hide this layer on the canvas (view only, nothing is written)";
                    if (control.name == "lock") return "Lock / unlock this layer: a locked layer is closed to the paint tools";
                    if (control.name == "face") return "Layer " + label + ": click selects it for painting";
                    if (label == "Add") return "Put this symbol on this frame as a layer";
                }
                if (control.name == "transparent-btn") return "Paint with transparency (erase with any brush)";
                if (control.name == "swap-btn") return "Swap the main and second colors   (X)";
                Transform parent = control.transform.parent;
                int at = control.transform.GetSiblingIndex();
                if ((label == "+" || label == "-") && parent != null && at + 1 < parent.childCount)
                {
                    TMP_Text right = parent.GetChild(at + 1).GetComponent<TMP_Text>();
                    if (right != null && Say.TryGetValue(Clean(right.text), out (string text, string keys) open)) return open.text;
                }
                bool named = parent != null && at > 0 && parent.GetChild(at - 1).GetComponent<TMP_Text>() != null;
                if (control.name == "combo" && !named)
                {
                    if (BrushSet.Modes.Contains(label)) return "Blend mode: how this paints over what is below (" + label + ")";
                    if (BrushSet.Muls.Contains(label)) return "Brush size range: " + label + " of the size slider";
                    if (BrushSet.Shapes.Contains(label)) return "Brush tip shape";
                    if (BrushSet.Textures.Contains(label)) return "Brush texture: a paper grain the brush lays down";
                }
                if (control.name == "slider" && System.Text.RegularExpressions.Regex.IsMatch(label, "^[-0-9.%x]*$") && parent != null && at > 0)
                {
                    Transform left = parent.GetChild(at - 1);
                    TMP_Text lt = left.GetComponentsInChildren<TMP_Text>().FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.text));
                    string ln = lt != null ? Clean(lt.text) : "";
                    if (ln == "Scale") return "Texture strength";
                    if (ln == "Width") return "Effect strength";
                    if (BrushSet.Shapes.Contains(ln)) return "Brush tip strength";
                    if (BrushSet.Textures.Contains(ln)) return "Brush texture strength";
                    return "Strength of the setting on its left";
                }
                return null;
            }

            private static string Lookup(KanimStudioScreen s, GameObject control)
            {
                var keys = new List<string>();
                TMP_Text label = control.GetComponentsInChildren<TMP_Text>().FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.text));
                if (label != null) keys.Add(Clean(label.text));
                RawImage icon = control.GetComponentsInChildren<RawImage>().FirstOrDefault(x => x.name == "icon");
                string iconName = icon != null ? Icons.NameOf(icon.texture) : null;
                if (iconName == "reset")
                {
                    // Two reset icons: the one in a row with the turn buttons resets rotation, the other zoom.
                    bool rot = control.transform.parent != null && control.transform.parent.GetComponentsInChildren<RawImage>()
                        .Any(x => x.name == "icon" && Icons.NameOf(x.texture) == "rotl");
                    iconName = rot ? "reset-rot" : "reset-zoom";
                }
                if (iconName != null) keys.Add(iconName);
                // The selection tools add their tips here: the table's initializer cannot change under EnC.
                if (!Say.ContainsKey("lasso"))
                {
                    Say["lasso"] = ("Lasso: drag around an area to select it", "Lasso");
                    Say["wand"] = ("Magic Wand: click selects the area of matching color", "Magic Wand");
                    Say["SelPen"] = ("SelPen: paint to add to the selection", "SelPen");
                    Say["SelEras"] = ("SelEras: paint to remove from the selection", "SelEras");
                }
                foreach (string k in keys)
                {
                    if (!Say.TryGetValue(k, out (string text, string keys) say)) continue;
                    string sc = say.keys != null ? Keys.Shortcut(s, say.keys) : null;
                    return say.text + (sc != null ? "   (" + sc + ")" : "");
                }
                return null;
            }

            private static void Hide()
            {
                if (box != null) box.gameObject.SetActive(false);
            }

            /// <summary>A tooltip for something that is not a Selectable (a dope sheet key or row name), set each frame by its
            /// owner after the pointer moved; null clears only a tip this set (DopeTip.Last), never a control's own.</summary>
            public static void Hover(KanimStudioScreen s, string text)
            {
                if (text == null)
                {
                    if (DopeTip.Last != null && tip == DopeTip.Last) { tip = null; Hide(); }
                    DopeTip.Last = null;
                    return;
                }
                if (over != null) return;
                if (tip != text) { tip = text; since = Time.unscaledTime; Hide(); }
                DopeTip.Last = text;
            }

            /// <summary>Live check (live.sh call 'OniLiveDev.KanimStudioScreen+Tips.Audit'): every control on the studio
            /// screen with no tooltip, or only its bare label, logged as LIVEDEV-TIP-AUDIT with its path.</summary>
            public static string Audit()
            {
                KanimStudioScreen s = Instance;
                if (s == null) return "no studio screen";
                var seen = new HashSet<GameObject>();
                var miss = new List<string>();
                foreach (Transform t in s.GetComponentsInChildren<Transform>(false))
                {
                    if (t.GetComponent<Selectable>() == null && t.name != "slider") continue;
                    GameObject c = Control(t.gameObject);
                    if (c == null || !seen.Add(c)) continue;
                    string text = Describe(s, c, out bool weak);
                    if (text != null && !weak) continue;
                    var path = new List<string>();
                    for (Transform u = c.transform; u != null && u != s.transform; u = u.parent) path.Insert(0, u.name + "#" + u.GetSiblingIndex());
                    RawImage icon = c.GetComponentsInChildren<RawImage>().FirstOrDefault(x => x.name == "icon");
                    miss.Add(string.Join("/", path) + " label='" + (text ?? "") + "' icon=" + (icon != null ? Icons.NameOf(icon.texture) : "-"));
                }
                LiveLog.Write("LIVEDEV-TIP-AUDIT " + miss.Count + " of " + seen.Count + " controls without a tooltip" + (miss.Count > 0 ? ":\n  " + string.Join("\n  ", miss) : ""));
                return miss.Count + " of " + seen.Count + " missing";
            }

            private static void Show(KanimStudioScreen s)
            {
                if (box == null)
                {
                    box = Box(s.transform, "tooltip", Skin.Shadow, Vector2.zero, Vector2.zero, Vector2.zero, Vector2.zero);
                    box.GetComponent<Image>().raycastTarget = false;
                    RectTransform face = Box(box, "face", new Color(1f, 1f, 0.88f, 1f), Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                    face.GetComponent<Image>().raycastTarget = false;
                    boxText = KanimStudioScreen.Text(face, "", 12, TextAlignmentOptions.TopLeft);
                    boxText.color = Skin.Ink;
                    boxText.enableWordWrapping = true;
                    Fill(boxText.rectTransform, 5, 3, -5, -3);
                }
                // Colours per show (the box is cached across theme switches): SAI's pale yellow with black ink on
                // white, ONI's own dark tooltip panel with white text and a pink edge on oni-style.
                box.GetComponent<Image>().color = Theme.Dark ? new Color(0.53f, 0.27f, 0.40f, 1f) : Skin.Shadow;
                box.Find("face").GetComponent<Image>().color = Theme.Dark ? new Color(0.12f, 0.13f, 0.17f, 0.97f) : new Color(1f, 1f, 0.88f, 1f);
                boxText.color = Skin.Ink;
                boxText.text = tip;
                Vector2 pref = boxText.GetPreferredValues(tip, 320f, 0f);
                float w = Mathf.Min(330f, pref.x + 12f), h = boxText.GetPreferredValues(tip, w - 10f, 0f).y + 8f;
                box.pivot = new Vector2(0f, 1f);
                box.sizeDelta = new Vector2(w, h);
                box.SetAsLastSibling();
                box.gameObject.SetActive(true);
                // Overlay canvas: world position = screen pixels; keep the box on screen.
                float k = box.lossyScale.x;
                Vector2 m = UnityEngine.Input.mousePosition;
                float x = m.x + 14f * k, y = m.y - 22f * k;
                if (x + w * k > Screen.width) x = Mathf.Max(0f, m.x - w * k - 4f * k);
                if (y - h * k < 0f) y = m.y + h * k + 4f * k;
                box.position = new Vector3(x, y, 0f);
            }
        }

        internal static class Keys
        {
            /// <summary>The secondary colour (SAI X swaps it with the primary).</summary>
            public static Color32 Back = new Color32(0, 0, 0, 255);

            private static System.Action If(bool on, System.Action act) => on ? act : null;

            private static List<(string group, string name, string keys, System.Action act)> Table(KanimStudioScreen s)
            {
                bool layer = Layers.Selected >= 0;
                bool paint = LayerOps.CanPaint;
                return new List<(string, string, string, System.Action)>
                {
                    ("File", "New...", "Ctrl+N", s.AskNew),
                    ("File", "Open...", "Ctrl+O", s.AskLoad),
                    ("File", "Save", "Ctrl+S", s.SaveStrokes),
                    ("File", "Save as...", "Shift+Ctrl+S", s.AskSaveAs),
                    ("File", "Close project", "", If(KanimStudio.Name != null, s.AskCloseProject)),
                    ("File", "Copy from game...", "", s.AskCopyFromGame),
                    ("File", "Convert to KANIM2", "", If(KanimStudio.Name != null, () => { KanimStudio.Last = KanimStudio.ConvertToKanim2() ?? "Converted to KANIM2"; })),
                    ("File", "Export to game/mod...", "", s.AskExport),
                    ("File", "Export animation to GIF...", "", If(KanimStudio.Name != null, () => s.AskGif())),
                    ("File", "Building Logic...", "Ctrl+L", If(KanimStudio.Name != null, () => Logic.Open(s))),
                    ("File", "Building Code...", "", If(KanimStudio.Name != null, () => CodeScreen.Open(s))),
                    ("File", "Delete studio mod...", "", s.AskDeleteMod),
                    ("File", "Back to game", "", If(KanimStudioMenu.FromGame, s.BackToGame)),
                    ("File", "Close studio", "", s.Close),
                    ("File", "Save and quit", "", s.SaveAndQuit),
                    ("File", "Exit game", "", s.ExitGame),
                    ("Edit", "Undo", "Ctrl+Z", If(KanimStudio.History.CanUndo, () => { KanimStudio.History.UndoOne(); s.Refresh(); })),
                    ("Edit", "Redo", "Ctrl+Y", If(KanimStudio.History.CanRedo, () => { KanimStudio.History.RedoOne(); s.Refresh(); })),
                    ("Edit", "Cut", "Ctrl+X", If(paint, () => LayerOps.Cut(s))),
                    ("Edit", "Copy", "Ctrl+C", If(paint || Dope.HasSel, () => { if (Dope.HasSel) Dope.More.Copy(s); else LayerOps.Copy(s); })),
                    ("Edit", "Paste", "Ctrl+V", If((paint && KanimPaint.Ops.Clip != null) || Dope.More.CanPaste, () => { if (Dope.More.PasteKeys || !(LayerOps.CanPaint && KanimPaint.Ops.Clip != null)) Dope.More.Paste(s); else LayerOps.Paste(s); })),
                    ("Edit", "Copy by Selection", "", If(paint, () => LayerOps.CopyMerged(s))),
                    ("Canvas", "Change Canvas Resolution...", "", If(paint, s.AskResolution)),
                    ("Canvas", "Change Canvas Size...", "", If(KanimStudio.Name != null, s.AskCanvasSize)),
                    ("Canvas", "Flip Canvas Horizontally", "", If(KanimStudio.Name != null, () => LayerOps.Canvas(s, 0))),
                    ("Canvas", "Flip Canvas Vertically", "", If(KanimStudio.Name != null, () => LayerOps.Canvas(s, 1))),
                    ("Canvas", "Rotate Canvas 90° CCW", "", If(KanimStudio.Name != null, () => LayerOps.Canvas(s, 2))),
                    ("Canvas", "Rotate Canvas 90° CW", "", If(KanimStudio.Name != null, () => LayerOps.Canvas(s, 3))),
                    ("Canvas", "Crop Canvas by Selection", "", If(paint && KanimPaint.Selection != null && !KanimPaint.Ops.Inverted, () => LayerOps.Crop(s))),
                    ("Layer", "New Layer", "", () => Layers.AddLayer(s)),
                    ("Layer", "Import Image...", "", If(KanimStudio.Name != null, s.AskImportImage)),
                    ("Layer", "Duplicate Layer", "", If(paint, () => LayerOps.Duplicate(s))),
                    ("Layer", "Delete Layer", "", If(layer || Sets.Selected != null, () => Sai.LayerDelete(s))),
                    ("Layer", "Clear Layer", "D", If(paint, () => LayerOps.Clear(s))),
                    ("Layer", "Move Layer Up", "", If(Layers.Selected > 0, () => Sai.LayerMove(s, -1))),
                    ("Layer", "Move Layer Down", "", If(layer, () => Sai.LayerMove(s, 1))),
                    ("Layer", "Merge Down", "Ctrl+E", If(paint, () => LayerOps.MergeDown(s))),
                    ("Layer", "Transfer Down", "F", If(paint, () => LayerOps.TransferDown(s))),
                    ("Layer", "Merge Visible Layers", "Shift+Ctrl+E", If(KanimStudio.Name != null, () => LayerOps.MergeMany(s, false))),
                    ("Layer", "Flatten Image", "", If(KanimStudio.Name != null, () => LayerOps.MergeMany(s, true))),
                    ("Layer", "Flip Layer Horizontally", "", If(paint, () => LayerOps.Remap(s, 0))),
                    ("Layer", "Flip Layer Vertically", "", If(paint, () => LayerOps.Remap(s, 1))),
                    ("Layer", "Rotate 90° Counterclockwise", "", If(paint, () => LayerOps.Remap(s, 2))),
                    ("Layer", "Rotate 90° Clockwise", "", If(paint, () => LayerOps.Remap(s, 3))),
                    ("Layer", "Rename Layer...", "", If(paint || Sets.Selected != null, s.AskRename)),
                    ("Layer", "Luminance to Transparency", "", If(paint, () => LayerOps.LumToAlpha(s))),
                    ("Layer", "Create Layer Mask", "", If(paint && !LayerOps.HasMask(), () => LayerOps.MaskCreate(s))),
                    ("Layer", "Edit Layer Mask / Layer", "", If(paint && LayerOps.HasMask(), () => LayerOps.MaskEdit(s))),
                    ("Layer", "Apply Layer Mask", "", If(paint && LayerOps.HasMask(), () => LayerOps.MaskApply(s))),
                    ("Layer", "Delete Layer Mask", "", If(paint && LayerOps.HasMask(), () => LayerOps.MaskDelete(s))),
                    ("Layer", "New Linework Layer", "", If(KanimStudio.Name != null, () => LayerOps.NewLinework(s))),
                    ("Layer", "Rasterize Linework", "", If(paint && LayerOps.IsLinework(), () => LayerOps.Rasterize(s))),
                    ("Layer", "New Layer Set", "", () => LayerOps.NewSet(s)),
                    ("Layer", "Put Layer in Layer Set...", "", If(paint, s.AskPutInSet)),
                    ("Layer", "Take Layer out of Layer Set", "", If(layer, () => LayerOps.TakeOut(s))),
                    ("Layer", "Merge Layer Set", "", If(Sets.Selected != null, () => LayerOps.MergeSet(s))),
                    ("Layer", "Fill Layer", "Ctrl+F|Alt+Delete", If(paint, () => LayerOps.Fill(s))),
                    ("Layer", "Transform", "Ctrl+T", If(paint, () => LayerOps.StartTransform(s))),
                    ("Layer", "Show / Hide Layer", "", If(layer, () => Sai.LayerToggle(s, false))),
                    ("Layer", "Lock / Unlock Layer", "", If(layer, () => Sai.LayerToggle(s, true))),
                    ("Selection", "Clear Selection", "Ctrl+D", If(KanimPaint.Selection != null, () => { KanimPaint.ClearSelection(); s.Refresh(); })),
                    ("Selection", "Invert Selection", "", If(KanimPaint.Selection != null, () => LayerOps.Invert(s))),
                    ("Selection", "Show Selection", "Ctrl+H", () => LayerOps.ToggleShow(s)),
                    ("Selection", "Select All", "Ctrl+A", () => { if (KanimPaint.SelectAll()) s.Refresh(); }),
                    ("Filter", "Hue and Saturation...", "Ctrl+U", If(paint, s.AskHueSat)),
                    ("Filter", "Brightness and Contrast...", "", If(paint, s.AskBrightContrast)),
                    ("View", "Create New View", "", If(KanimStudio.Name != null, () => Views.New(s))),
                    ("View", "Close View", "Ctrl+W", If(Views.All.Count > 0, () => Views.Close(s))),
                    ("View", "Close All Views", "", If(Views.All.Count > 0, () => Views.CloseAll(s))),
                    ("View", "Select View from List", "", If(Views.All.Count > 0, () => Views.List(s))),
                    ("View", "Select Previous View", "Shift+Ctrl+Tab", If(Views.All.Count > 1, () => Views.Step(s, -1))),
                    ("View", "Select Next View", "Ctrl+Tab", If(Views.All.Count > 1, () => Views.Step(s, 1))),
                    ("View", "Zoom In", "PgUp|Ctrl+Num+|Ctrl+=", () => s.Zoom(1f)),
                    ("View", "Zoom Out", "PgDn|Ctrl+Num-|Ctrl+-", () => s.Zoom(-1f)),
                    ("View", "Non-scaled Image", "Shift+Ctrl+0", () => { s.zoom = 1f; s.ApplyView(); }),
                    ("View", "Flip View Horizontally", "H", () => { s.flip = !s.flip; s.ApplyView(); }),
                    ("View", "Rotate View 90° CCW", "Delete", () => { if (Logic.IsOpen || CodeScreen.IsOpen) return; s.rotation = (s.rotation + 270f) % 360f; s.ApplyView(); }),
                    ("View", "Rotate View 90° CW", "End", () => { s.rotation = (s.rotation + 90f) % 360f; s.ApplyView(); }),
                    ("View", "Reset View Translation", "Home|Ctrl+0", () => { s.pan = Vector2.zero; s.ApplyView(); }),
                    ("View", "Reset View Rotation", "Insert", () => { s.rotation = 0f; s.ApplyView(); }),
                    ("View", "Onion Skin", "Alt+O", () => Onion.Toggle(s, false)),
                    ("View", "Motion Path", "Alt+P", () => Onion.Toggle(s, true)),
                    ("View", "Preview Bloom", "Alt+B", () => Glow.Toggle(s)),
                    ("View", "Reset View", "Esc", () =>
                    {
                        if (s.popup != null) s.ClosePopup();
                        else if (Sai.DropOpen) Sai.CloseDrop();
                        else s.ResetView();
                    }),
                    ("Window", "Hide Command Panels", "Tab", () => LayerOps.Panels(s)),
                    ("Window", "Full Screen", "F11|Shift+Tab", LayerOps.FullScreen),
                    ("Window", "Navigator", "", () => LayerOps.Window(s, true)),
                    ("Window", "Status Bar", "", () => LayerOps.Window(s, false)),
                    ("Others", "Keyboard Shortcuts...", "", s.AskShortcuts),
                    ("Others", "Options...", "", s.AskOptions),
                    ("Others", "Version Info...", "", s.ShowVersion),
                    ("Color", "Exchange Primary / Secondary Color", "X", () => ColourPair.Swap(s)),
                    ("Color", "Exchange Normal / Transparent Color", "-", () => ColourPair.Toggle(s)),
                    ("Brush", "Decrease Brush Size", "[", () => { Paint.StepSize(-1); Paint.Sync(s); }),
                    ("Brush", "Increase Brush Size", "]", () => { Paint.StepSize(1); Paint.Sync(s); }),
                    ("Tools", "Pencil", "N", () => { Paint.Kit.On = 0; Use(s, Paint.Tool.Brush); }),
                    ("Tools", "AirBrush", "B", () => { Paint.Kit.On = 1; Use(s, Paint.Tool.Brush); }),
                    ("Tools", "Brush", "V", () => { Paint.Kit.On = 2; Use(s, Paint.Tool.Brush); }),
                    ("Tools", "Water Color", "C", () => { Paint.Kit.On = 3; Use(s, Paint.Tool.Brush); }),
                    ("Tools", "Marker", "", () => { Paint.Kit.On = 4; Use(s, Paint.Tool.Brush); }),
                    ("Tools", "Eraser", "E", () => Use(s, Paint.Tool.Eraser)),
                    ("Tools", "Legacy Pen", "", () => { Paint.Kit.On = 6; Use(s, Paint.Tool.Brush); }),
                    ("Tools", "Bucket", "G", () => Use(s, Paint.Tool.Bucket)),
                    ("Tools", "Selection", "A|M", () => { Paint.SelTools.Shape = 0; Use(s, Paint.Tool.Select); }),
                    ("Tools", "Lasso", "L", () => { Paint.SelTools.Shape = 1; Use(s, Paint.Tool.Select); }),
                    ("Tools", "Magic Wand", "W", () => { Paint.SelTools.Shape = 2; Use(s, Paint.Tool.Select); }),
                    ("Tools", "SelPen", "", () => { Paint.SelTools.Shape = 3; Use(s, Paint.Tool.Select); }),
                    ("Tools", "SelEras", "", () => { Paint.SelTools.Shape = 4; Use(s, Paint.Tool.Select); }),
                    ("Animation", "Play / Stop", "Enter|NumEnter", () => Timeline.PlayStop(s)),
                    ("Animation", "Previous Frame", ",", () => Timeline.Step(s, -1)),
                    ("Animation", "Next Frame", ".", () => Timeline.Step(s, 1)),
                    ("Animation", "Delete Keys", "Backspace", If(Dope.HasSel, () => Dope.DeleteSel(s))),
                    ("Animation", "Copy Keys", "", If(Dope.HasSel, () => Dope.More.Copy(s))),
                    ("Animation", "Paste Keys", "", If(Dope.More.CanPaste, () => Dope.More.Paste(s))),
                    ("Animation", "Duplicate Keys", "Shift+Ctrl+D", If(Dope.HasSel, () => Dope.More.Duplicate(s))),
                    ("Animation", "Clear Loop Region", "", If(Dope.More.HasRegion, () => Dope.More.ClearRegion(s))),
                    ("Animation", "Graph Editor", "Alt+G", () => Dope.Graph.Toggle(s)),
                };
            }

            /// <summary>The shortcut of command <paramref name="name"/> in the key table ("A or M"), or null (tooltips).</summary>
            internal static string Shortcut(KanimStudioScreen s, string name)
            {
                foreach ((string group, string n, string keys, System.Action act) in Table(s))
                    if (keys.Length > 0 && Tips.Clean(n) == name) return keys.Replace("|", " or ");
                return null;
            }

            /// <summary>Tool Shift (SAI Options > Tools): a tool key held for Options.ShiftDelay msec, or held while a
            /// stroke began (Options.ForceShift), goes back to the tool before it on release; a tap keeps the new tool.</summary>
            internal static class Shift
            {
                private static KeyCode key = KeyCode.None;
                private static Paint.Tool back;
                private static float t0;
                private static bool painted;

                public static void Begin(string bind, Paint.Tool was)
                {
                    key = was == Paint.Current ? KeyCode.None : Code(Strip(bind, out _, out _, out _));
                    back = was;
                    t0 = Time.unscaledTime;
                    painted = false;
                }

                public static void Tick(KanimStudioScreen s)
                {
                    if (key == KeyCode.None) return;
                    if (UnityEngine.Input.GetMouseButton(0)) painted = true;
                    if (UnityEngine.Input.GetKey(key)) return;
                    key = KeyCode.None;
                    float held = (Time.unscaledTime - t0) * 1000f;
                    if (!Options.ToolShift || (held < Options.ShiftDelay && !(Options.ForceShift && painted))) return;
                    Use(s, back);
                    KanimStudio.Last = $"tool shift: back to {back} ({held:0} msec held{(painted ? ", painted" : "")})";
                    s.Refresh();
                }
            }

            private static void Use(KanimStudioScreen s, Paint.Tool tool)
            {
                Paint.Current = tool;
                Sai.ViewTool = 0;
                Paint.Sync(s);
            }

            /// <summary>A menu row for the named command: its name, first binding and act.</summary>
            public static (string text, string keys, System.Action act) Item(KanimStudioScreen s, string name)
            {
                foreach (var c in Table(s))
                    if (c.name == name) return (c.name, Binds.Of(c.name, c.keys).Split('|')[0], c.act);
                return (name, "", null);
            }

            /// <summary>Every command with its bindings as they stand (Keyboard Shortcuts dialog).</summary>
            public static List<(string group, string name, string keys)> Rows(KanimStudioScreen s) =>
                Table(s).Select(c => (c.group, c.name, Binds.Of(c.name, c.keys))).ToList();

            /// <summary>The command's SAI default bindings (the table's own column).</summary>
            public static string Default(KanimStudioScreen s, string name)
            {
                foreach (var c in Table(s))
                    if (c.name == name) return c.keys;
                return "";
            }

            /// <summary>True when <paramref name="bind"/> is a chord Tick can fire (modifiers + one known key).</summary>
            public static bool Parses(string bind) => Code(Strip(bind, out _, out _, out _)) != KeyCode.None;

            /// <summary>Keyboard Shortcuts rebinds: command name -> bindings, only the rows that differ from the
            /// table's defaults, kept in livedev-studio-keys.txt under the game's data folder (one "name TAB keys" line each;
            /// the previous file is kept as .bak).</summary>
            internal static class Binds
            {
                private static Dictionary<string, string> map;

                private static string PathOf => System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, "livedev-studio-keys.txt");

                public static string Of(string name, string def)
                {
                    Load();
                    return map.TryGetValue(name, out string k) ? k : def;
                }

                private static void Load()
                {
                    if (map != null) return;
                    map = new Dictionary<string, string>();
                    try
                    {
                        if (!System.IO.File.Exists(PathOf)) return;
                        foreach (string line in System.IO.File.ReadAllLines(PathOf))
                        {
                            int tab = line.IndexOf('\t');
                            if (tab > 0) map[line.Substring(0, tab)] = line.Substring(tab + 1);
                        }
                    }
                    catch (Exception ex) { LiveLog.Write("studio keys: read failed: " + ex.Message); }
                }

                /// <summary>Merges <paramref name="changes"/> and writes the file. Null on success.</summary>
                public static string Save(Dictionary<string, string> changes)
                {
                    Load();
                    foreach (var kv in changes) map[kv.Key] = kv.Value;
                    try
                    {
                        if (System.IO.File.Exists(PathOf)) System.IO.File.Copy(PathOf, PathOf + ".bak", overwrite: true);
                        System.IO.File.WriteAllLines(PathOf, map.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "\t" + kv.Value));
                        return null;
                    }
                    catch (Exception ex) { return "keyboard shortcuts: write failed: " + ex.Message; }
                }
            }

            /// <summary>Fires the first command with a binding pressed this frame (from the screen's Update).</summary>
            public static void Tick(KanimStudioScreen s)
            {
                Shift.Tick(s);
                if (!UnityEngine.Input.anyKeyDown) return;
                if (Thin.EscClose()) return;
                if (LayerOps.XKeys(s)) return;
                bool ctrl = UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl);
                bool shift = UnityEngine.Input.GetKey(KeyCode.LeftShift) || UnityEngine.Input.GetKey(KeyCode.RightShift);
                bool alt = UnityEngine.Input.GetKey(KeyCode.LeftAlt) || UnityEngine.Input.GetKey(KeyCode.RightAlt);
                foreach (var c in Table(s))
                {
                    string keys = Binds.Of(c.name, c.keys);
                    if (c.act == null || keys.Length == 0) continue;
                    foreach (string bind in keys.Split('|'))
                        if (Down(bind, ctrl, shift, alt))
                        {
                            Paint.Tool was = Paint.Current;
                            c.act();
                            if (c.group == "Tools") Shift.Begin(bind, was);
                            return;
                        }
                }
            }

            private static bool Down(string bind, bool ctrl, bool shift, bool alt)
            {
                string k = Strip(bind, out bool c, out bool sh, out bool a);
                if (c != ctrl || sh != shift || a != alt) return false;
                KeyCode code = Code(k);
                return code != KeyCode.None && UnityEngine.Input.GetKeyDown(code);
            }

            /// <summary>The key of a chord with its Shift+ / Ctrl+ / Alt+ prefixes (any order) taken off.</summary>
            private static string Strip(string bind, out bool c, out bool sh, out bool a)
            {
                c = sh = a = false;
                string k = bind;
                for (bool more = true; more;)
                {
                    more = false;
                    if (k.StartsWith("Shift+", StringComparison.Ordinal) && k.Length > 6) { sh = true; k = k.Substring(6); more = true; }
                    if (k.StartsWith("Ctrl+", StringComparison.Ordinal) && k.Length > 5) { c = true; k = k.Substring(5); more = true; }
                    if (k.StartsWith("Alt+", StringComparison.Ordinal) && k.Length > 4) { a = true; k = k.Substring(4); more = true; }
                }
                return k;
            }

            private static KeyCode Code(string k)
            {
                switch (k)
                {
                    case "PgUp": return KeyCode.PageUp;
                    case "PgDn": return KeyCode.PageDown;
                    case "Home": return KeyCode.Home;
                    case "End": return KeyCode.End;
                    case "Insert": return KeyCode.Insert;
                    case "Delete": return KeyCode.Delete;
                    case "Backspace": return KeyCode.Backspace;
                    case "Tab": return KeyCode.Tab;
                    case "Enter": return KeyCode.Return;
                    case "NumEnter": return KeyCode.KeypadEnter;
                    case "Esc": return KeyCode.Escape;
                    case "F11": return KeyCode.F11;
                    case "[": return KeyCode.LeftBracket;
                    case "]": return KeyCode.RightBracket;
                    case ",": return KeyCode.Comma;
                    case ".": return KeyCode.Period;
                    case "-": return KeyCode.Minus;
                    case "=": return KeyCode.Equals;
                    case "Num+": return KeyCode.KeypadPlus;
                    case "Num-": return KeyCode.KeypadMinus;
                }
                if (k.Length == 1 && k[0] >= 'A' && k[0] <= 'Z') return (KeyCode)((int)KeyCode.A + (k[0] - 'A'));
                if (k.Length == 1 && k[0] >= '0' && k[0] <= '9') return (KeyCode)((int)KeyCode.Alpha0 + (k[0] - '0'));
                return KeyCode.None;
            }
        }

        internal static class Sai
        {
            public const string Mark = "sai1";
            public const float RingIn = 0.80f;   // the colour ring's inner radius over its outer radius
            public const float MenuH = 20f, ToolH = 28f, StatusH = 20f, TimelineH = 118f, ColW = 228f, TitleH = 16f, PropsW = 440f;
            public static readonly Color Face = Rgb(0xD4D0C8), Pane = Rgb(0xECE9E8), Edge = Rgb(0x9A968E), Shadow = Rgb(0x6E6A64),
                Ink = Rgb(0x111111), Faint = Rgb(0x6A6660), Field = Color.white, Bar = Rgb(0x9DB9E6), Sel = Rgb(0xB9D0F2),
                SelEdge = Rgb(0x4F7BC4), Desk = Rgb(0x8C8C8C), Title = Rgb(0xC2BEB5);

            /// <summary>0: the paint tool (Paint.Current) works the canvas; 1 move layer, 2 zoom, 3 rotate view, 4 hand.</summary>
            public static int ViewTool;
            /// <summary>The paper under the selected layer: a transparency checker (default) or SAI's plain white.</summary>
            public static bool Checker = true;
            /// <summary>The move tool's drag so far, in screen px; the paper outline follows it until the drop writes it.</summary>
            public static Vector2 MoveDelta;

            private sealed class Knob
            {
                public RectTransform Rt, Level;
                public TextMeshProUGUI Value;
                public float Min, Max, Step, Drag, Shown = float.NaN;
                public Func<float> Get;
                public System.Action<float> Live, Commit;
                public Func<float, string> Format;
            }

            private static readonly List<Knob> knobs = new List<Knob>();
            private static Knob active;
            private static RectTransform drop, menubar;
            private static bool swallow;
            private static Vector2 dragFrom, lastMouse;
            private static float rotFrom;
            private static TextMeshProUGUI zoomText, rotText;
            private static Texture2D dot, checker;

            /// <summary>The shell's layout version: a screen without a child of this name is rebuilt (Rebuild) on its next
            /// Update, so a changed layout reaches the open studio by EnC without closing it.</summary>
            public static string Version()
            {
                return "sai42-" + Theme.Id;   // a theme switch (View > Theme) rebuilds the shell in its colours
            }

            private static Color Rgb(int v) => new Color(((v >> 16) & 255) / 255f, ((v >> 8) & 255) / 255f, (v & 255) / 255f, 1f);

            // ------------------------------------------------------------ the shell

            /// <summary>Turns the open screen (built by an older layout) into the SAI shell, keeping its kanim.</summary>
            public static void Rebuild(KanimStudioScreen s)
            {
                Transform shell = s.transform;
                if (s.kanimRt != null) s.kanimRt.SetParent(shell, false);
                for (int i = shell.childCount - 1; i >= 0; i--)
                {
                    Transform c = shell.GetChild(i);
                    if (s.kanimRt == null || c != s.kanimRt) UnityEngine.Object.DestroyImmediate(c.gameObject);
                }
                s.popup = null;
                s.nameField = null;
                Shell(s, (RectTransform)shell);
                if (s.kanimRt != null)
                {
                    s.kanimRt.SetParent(s.centre, false);
                    s.kanimRt.SetAsFirstSibling();
                    s.ApplyView();
                }
                LiveLog.Write("LIVEDEV-STUDIO-SCREEN rebuilt as " + Version() + " (PaintTool SAI 1 classic + timeline)");
                s.Refresh();
            }

            /// <summary>Builds every SAI frame into <paramref name="shell"/> and points the screen's canvas and texts at it.</summary>
            public static void Shell(KanimStudioScreen s, RectTransform shell)
            {
                shell.GetComponent<Image>().color = Skin.Face;
                knobs.Clear();
                active = null;
                drop = null;
                Node(shell, Version());
                float top = MenuH + ToolH, bottom = StatusH + TimelineH;

                // Menu bar, flush left as in SAI. DevMod's frame-time label is hidden while the studio is open
                // (Fps.Tick) and the studio shows the frame time at the right end of its status bar instead.
                menubar = Box(shell, "menubar", Skin.Face, new Vector2(0, 1), Vector2.one, new Vector2(0, -MenuH), Vector2.zero);
                HLayout(menubar, 4, 4, 0, 0, 0f);
                MenuItem("File", () => new[]
                {
                    Keys.Item(s, "New..."), Keys.Item(s, "Open..."), Item("-", "", null),
                    Keys.Item(s, "Save"), Keys.Item(s, "Save as..."), Keys.Item(s, "Close project"), Item("-", "", null), Keys.Item(s, "Copy from game..."), Keys.Item(s, "Export to game/mod..."), Keys.Item(s, "Convert to KANIM2"), Keys.Item(s, "Export animation to GIF..."), Keys.Item(s, "Building Logic..."), Keys.Item(s, "Building Code..."), Keys.Item(s, "Delete studio mod..."), Item("-", "", null), Keys.Item(s, "Back to game"), Keys.Item(s, "Close studio"), Item("-", "", null), Keys.Item(s, "Save and quit"), Keys.Item(s, "Exit game"),
                });
                MenuItem("Edit", () => new[]
                {
                    Keys.Item(s, "Undo"), Keys.Item(s, "Redo"), Item("-", "", null),
                    Keys.Item(s, "Cut"), Keys.Item(s, "Copy"), Keys.Item(s, "Paste"), Keys.Item(s, "Copy by Selection"),
                });
                MenuItem("Canvas", () => new[]
                {
                    Keys.Item(s, "Change Canvas Resolution..."), Keys.Item(s, "Change Canvas Size..."), Keys.Item(s, "Crop Canvas by Selection"), Item("-", "", null),
                    Keys.Item(s, "Flip Canvas Horizontally"), Keys.Item(s, "Flip Canvas Vertically"),
                    Keys.Item(s, "Rotate Canvas 90\u00B0 CCW"), Keys.Item(s, "Rotate Canvas 90\u00B0 CW"), Item("-", "", null),
                    Item(Checker ? "Paper: white" : "Paper: transparency checker", "", () => { Checker = !Checker; }),
                });
                MenuItem("Layer", () => new[]
                {
                    Keys.Item(s, "New Layer"), Keys.Item(s, "Import Image..."), Keys.Item(s, "New Linework Layer"), Keys.Item(s, "New Layer Set"),
                    Keys.Item(s, "Duplicate Layer"), Keys.Item(s, "Delete Layer"), Keys.Item(s, "Clear Layer"),
                    Item("-", "", null),
                    Keys.Item(s, "Put Layer in Layer Set..."), Keys.Item(s, "Take Layer out of Layer Set"), Keys.Item(s, "Merge Layer Set"),
                    Item("-", "", null),
                    Keys.Item(s, "Move Layer Up"), Keys.Item(s, "Move Layer Down"), Item("-", "", null),
                    Keys.Item(s, "Transfer Down"), Keys.Item(s, "Merge Down"), Keys.Item(s, "Merge Visible Layers"), Keys.Item(s, "Flatten Image"),
                    Keys.Item(s, "Fill Layer"), Keys.Item(s, "Luminance to Transparency"), Keys.Item(s, "Rasterize Linework"), Item("-", "", null),
                    Keys.Item(s, "Create Layer Mask"), Keys.Item(s, "Edit Layer Mask / Layer"), Keys.Item(s, "Apply Layer Mask"), Keys.Item(s, "Delete Layer Mask"),
                    Item("-", "", null),
                    Keys.Item(s, "Transform"), Keys.Item(s, "Flip Layer Horizontally"), Keys.Item(s, "Flip Layer Vertically"),
                    Keys.Item(s, "Rotate 90\u00B0 Counterclockwise"), Keys.Item(s, "Rotate 90\u00B0 Clockwise"), Item("-", "", null),
                    Keys.Item(s, "Rename Layer..."), Keys.Item(s, "Show / Hide Layer"), Keys.Item(s, "Lock / Unlock Layer"),
                });
                MenuItem("Selection", () => new[]
                {
                    Keys.Item(s, "Clear Selection"), Keys.Item(s, "Invert Selection"), Keys.Item(s, "Show Selection"),
                    Item("-", "", null), Keys.Item(s, "Select All"),
                });
                MenuItem("Filter", () => new[]
                {
                    Keys.Item(s, "Hue and Saturation..."), Keys.Item(s, "Brightness and Contrast..."),
                });
                MenuItem("View", () => new[]
                {
                    Keys.Item(s, "Create New View"), Keys.Item(s, "Close View"), Keys.Item(s, "Close All Views"), Item("-", "", null),
                    Keys.Item(s, "Zoom In"), Keys.Item(s, "Zoom Out"), Keys.Item(s, "Non-scaled Image"), Item("-", "", null),
                    Keys.Item(s, "Flip View Horizontally"), Keys.Item(s, "Rotate View 90\u00B0 CCW"), Keys.Item(s, "Rotate View 90\u00B0 CW"),
                    Item("-", "", null),
                    Keys.Item(s, "Reset View Translation"), Keys.Item(s, "Reset View Rotation"), Keys.Item(s, "Reset View"),
                    Item("-", "", null),
                    Item("Reference Image...", "", () => s.AskReference()),
                    Item("-", "", null),
                    Checked(Keys.Item(s, "Onion Skin"), Onion.On), Checked(Keys.Item(s, "Motion Path"), Onion.Path), Checked(Keys.Item(s, "Preview Bloom"), Glow.On),
                    Checked(Item("Onion Skin: 1 Frame Each Side", "", () => Onion.SetRange(s, 1)), Onion.Each == 1),
                    Checked(Item("Onion Skin: 2 Frames Each Side", "", () => Onion.SetRange(s, 2)), Onion.Each == 2),
                    Checked(Item("Onion Skin: 3 Frames Each Side", "", () => Onion.SetRange(s, 3)), Onion.Each == 3),
                    Item("-", "", null),
                    Keys.Item(s, "Select View from List"), Keys.Item(s, "Select Previous View"), Keys.Item(s, "Select Next View"),
                    Item("-", "", null),
                    Checked(Item("Theme: White", "", () => Theme.Set(0)), Theme.Current == 0),
                    Checked(Item("Theme: ONI-style", "", () => Theme.Set(1)), Theme.Current == 1),
                });
                MenuItem("Animation", () =>
                {
                    string bank = KanimStudio.PreviewBank;
                    string linkedSrc = bank != null ? KanimStudio.Links.SourceOf(bank) : null;
                    string followSrc = KanimStudio.Links.DefaultSource();
                    var items = new List<(string text, string keys, System.Action act)>
                    {
                        Keys.Item(s, "Play / Stop"), Keys.Item(s, "Previous Frame"), Keys.Item(s, "Next Frame"),
                        Item("First frame", "", () => Go(s, 0)),
                        Item("Last frame", "", () => Go(s, int.MaxValue)),
                        Item("-", "", null),
                        Item("Key frame on / off", "", BankAct(s, (b, f) => KanimStudio.ToggleKey(b, f))),
                        Item("Bake keys", "", BankAct(s, (b, f) => KanimStudio.Bake(b))),
                        Item("Generate pulse...", "", KanimStudio.PreviewBank != null ? (System.Action)(() => s.AskPulse()) : null),
                        Item("Generate fill meter...", "", KanimStudio.Name != null ? (System.Action)(() => s.ShowGenerateFillMeterDialog()) : null),
                        Item("Insert frame", "", BankAct(s, (b, f) => KanimStudio.InsertFrame(b, f + 1, -1))),
                        Item("Duplicate frame", "", BankAct(s, (b, f) => KanimStudio.InsertFrame(b, f + 1, f))),
                        Item("Delete frame", "", BankAct(s, (b, f) => KanimStudio.RemoveFrame(b, f))),
                        Item("-", "", null),
                        Checked(Item("Loop in world", "", bank != null ? (System.Action)(() =>
                        {
                            bool next = !KanimStudio.GetLoopInWorld(bank);
                            KanimStudio.SetLoopInWorld(bank, next);
                            KanimStudio.Last = bank + ": loop in world " + (next ? "on" : "off");
                            LiveLog.Write("studio timeline: " + KanimStudio.Last);
                            s.Refresh();
                        }) : null), bank != null && KanimStudio.GetLoopInWorld(bank)),
                        Item("-", "", null),
                        Item(followSrc != null ? "Follow " + followSrc : "Follow source", "",
                            bank != null && followSrc != null && linkedSrc != followSrc
                                ? (System.Action)(() => { LiveLog.Write("studio timeline: " + (KanimStudio.Links.Follow(bank, followSrc) ?? "ok")); s.Refresh(); })
                                : null),
                        Item("Unlink", "",
                            linkedSrc != null
                                ? (System.Action)(() => { LiveLog.Write("studio timeline: " + (KanimStudio.Links.Unlink(bank) ?? "ok")); s.Refresh(); })
                                : null),
                    };
                    if (KanimStudio.Links.HasStaleEmptyBanks())
                        items.Add(Item("Relink empty banks to idle", "", () => { LiveLog.Write("studio timeline: " + (KanimStudio.Links.RelinkEmptyToIdle() ?? "ok")); s.Refresh(); }));
                    return items.ToArray();
                });
                MenuItem("Window", () => new[]
                {
                    Checked(Keys.Item(s, "Navigator"), LayerOps.Shown(s, "colA/NAVIGATOR")), Checked(Keys.Item(s, "Status Bar"), LayerOps.Shown(s, "status")),
                    Item("-", "", null),
                    Keys.Item(s, "Hide Command Panels"), Keys.Item(s, "Full Screen"),
                });
                MenuItem("Others", () => new[]
                {
                    Keys.Item(s, "Keyboard Shortcuts..."), Keys.Item(s, "Options..."), Item("-", "", null), Keys.Item(s, "Version Info..."),
                });
                MenuButton("Report Issue", () => s.AskBug());

                // Tool bar.
                RectTransform tb = Box(shell, "toolbar", Skin.Face, new Vector2(0, 1), Vector2.one, new Vector2(0, -top), new Vector2(0, -MenuH));
                Box(tb, "edge", Skin.Edge, Vector2.zero, new Vector2(1, 0), Vector2.zero, new Vector2(0, 1)).GetComponent<Image>().raycastTarget = false;
                HLayout(tb, 6, 6, 3, 4, 3f);
                // SAI G8: icon buttons, then the zoom and rotation combos with their - + reset buttons, then flip.
                Icons.IconBtn(tb, "undo", () => { KanimStudio.History.UndoOne(); s.Refresh(); }, 22f, false);
                Icons.IconBtn(tb, "redo", () => { KanimStudio.History.RedoOne(); s.Refresh(); }, 22f, false);
                Sep(tb);
                Icons.IconBtn(tb, "deselect", () => { KanimPaint.ClearSelection(); s.Refresh(); }, 22f, false);
                Bar7.Build(tb, s);
                Sep(tb);
                zoomText = Thin.Combo(tb, 84f, () => Thin.Zooms(s));
                Tips.Set(zoomText, "Zoom of the canvas view: pick a zoom level");
                Icons.IconBtn(tb, "minus", () => s.Zoom(-1f), 22f, false);
                Icons.IconBtn(tb, "plus", () => s.Zoom(1f), 22f, false);
                Icons.IconBtn(tb, "reset", () => { s.zoom = 1f; s.ApplyView(); }, 22f, false);
                Sep(tb);
                rotText = Thin.Combo(tb, 70f, () => Thin.Angles(s));
                Tips.Set(rotText, "Rotation of the canvas view: pick an angle (the art is not changed)");
                Icons.IconBtn(tb, "rotl", () => { s.rotation = (s.rotation + 345f) % 360f; s.ApplyView(); }, 22f, false);
                Icons.IconBtn(tb, "rotr", () => { s.rotation = (s.rotation + 15f) % 360f; s.ApplyView(); }, 22f, false);
                Icons.IconBtn(tb, "reset", () => { s.rotation = 0f; s.ApplyView(); }, 22f, false);
                Sep(tb);
                Bar7.BuildFlip(tb, s);
                Icons.IconBtn(tb, "flip", () => { s.flip = !s.flip; s.ApplyView(); }, 22f, false);
                Sep(tb);
                Bar7.BuildStab(tb);

                // The two docked columns.
                RectTransform colA = Box(shell, "colA", Skin.Face, Vector2.zero, new Vector2(0, 1), new Vector2(0, bottom), new Vector2(Dock.ColA, -top));
                RectTransform colB = Box(shell, "colB", Skin.Face, Vector2.zero, new Vector2(0, 1), new Vector2(Dock.ColA, bottom), new Vector2(Dock.ColA + Dock.ColB, -top));
                Panel(colA, "NAVIGATOR", 0f, 266f);
                Panel(colA, "LAYER", 266f, 0f);
                Panel(colB, "COLOUR", 0f, 300f);
                Panel(colB, "TOOLS", 300f, 141f);
                Panel(colB, "BRUSH", 441f, 0f);

                // Timeline + properties (kanim parts, SAI widgets), docked below.
                RectTransform tl = Box(shell, "timeline", Skin.Face, Vector2.zero, new Vector2(1, 0), new Vector2(0, StatusH), new Vector2(0, bottom));
                float portsW = 440f;
                PanelAt(tl, "TIMELINE", Vector2.zero, Vector2.one, new Vector2(2, 2), new Vector2(-PropsW - portsW - 4, -2));
                PanelAt(tl, "PORTS", new Vector2(1, 0), Vector2.one, new Vector2(-PropsW - portsW - 2, 2), new Vector2(-PropsW - 2, -2));
                PanelAt(tl, "PROPERTIES", new Vector2(1, 0), Vector2.one, new Vector2(-PropsW, 2), new Vector2(-2, -2));

                // The desk.
                s.centre = Box(shell, "canvas", Skin.Desk, Vector2.zero, Vector2.one, new Vector2(Dock.ColA + Dock.ColB + 2, bottom + 2), new Vector2(-2, -top - 2));
                s.centre.gameObject.AddComponent<RectMask2D>();
                // The kanim draws through KBatchedAnimCanvasRenderer, which RectMask2D cannot clip (it is not a
                // MaskableGraphic) but a stencil Mask can (IMaskable.RecalculateMasking, KBatchedAnimCanvasRenderer):
                // without it the art painted past the desk over every panel.
                s.centre.gameObject.AddComponent<Mask>().showMaskGraphic = true;
                s.centre.gameObject.AddComponent<CanvasInput>().Screen = s;
                s.hintText = Text(s.centre, "", 16, TextAlignmentOptions.Center);
                Fill(s.hintText.rectTransform, 0, 0, 0, 0);

                // View tab + status bar.
                RectTransform st = Box(shell, "status", Skin.Face, Vector2.zero, new Vector2(1, 0), Vector2.zero, new Vector2(0, StatusH));
                Box(st, "edge", Skin.Edge, new Vector2(0, 1), Vector2.one, new Vector2(0, -1), Vector2.zero).GetComponent<Image>().raycastTarget = false;
                HLayout(st, (int)(Dock.ColA + Dock.ColB + 2), 8, 1, 1, 8f);
                Views.Build(st);
                s.statusText = Txt(st, "", 0f);
                s.statusText.overflowMode = TextOverflowModes.Ellipsis;
                s.viewText = Txt(st, "", 420f);
                s.viewText.alignment = TextAlignmentOptions.MidlineRight;
                TextMeshProUGUI fps = Txt(st, "-- fps", 110f);
                fps.name = "fps";
                fps.alignment = TextAlignmentOptions.MidlineRight;
            }

            /// <summary>
            /// The studio's frame time, in the status bar's "fps" label, refreshed every 30 frames from
            /// Time.unscaledDeltaTime (the scaled clock stops while the game is paused). DevMod's FpsCounter draws with OnGUI, which always lands on top of uGUI and
            /// sat over the menu bar, so it is switched off while the studio is open and back on in
            /// OnDeactivate (FpsCounter(true)). DevMod's code is not touched; it is found by type name.
            /// </summary>
            public static void FpsTick(KanimStudioScreen s)
            {
                if (Time.frameCount % 30 != 0) return;
                FpsCounter(false);
                Transform t = s.transform.Find("status/fps");
                TextMeshProUGUI label = t != null ? t.GetComponent<TextMeshProUGUI>() : null;
                float dt = Time.unscaledDeltaTime;
                if (label != null && dt > 0f) label.text = $"{1f / dt:0} fps  {1000f * dt:0.0} ms";
            }

            /// <remarks>The assembly scan + FindObjectsOfType cost ~21 ms and ran every 30 frames (the studio's regular
            /// stutter, STUDIO-PERF): the counters are found once and cached in FrameCache; only a
            /// destroyed one triggers a new search.</remarks>
            public static void FpsCounter(bool on)
            {
                List<MonoBehaviour> found = FrameCache.Counters;
                if (found == null || found.Exists(m => m == null))
                {
                    found = new List<MonoBehaviour>();
                    foreach (System.Reflection.Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        Type t = a.GetType("DevMod.FpsCounter", false);
                        if (t == null) continue;
                        foreach (UnityEngine.Object o in UnityEngine.Object.FindObjectsOfType(t))
                            if (o is MonoBehaviour m) found.Add(m);
                    }
                    FrameCache.Counters = found;
                }
                foreach (MonoBehaviour m in found)
                    if (m.enabled != on) m.enabled = on;
            }

            private static RectTransform Panel(RectTransform col, string name, float top, float height) => height > 0f
                ? PanelAt(col, name, new Vector2(0, 1), Vector2.one, new Vector2(2, -top - height), new Vector2(-2, -top - 2))
                : PanelAt(col, name, Vector2.zero, Vector2.one, new Vector2(2, 2), new Vector2(-2, -top - 2));

            /// <summary>An SAI docked panel: 1 px edge, a thin grey title bar, and the "body" the panel's code fills.</summary>
            private static RectTransform PanelAt(RectTransform parent, string name, Vector2 aMin, Vector2 aMax, Vector2 oMin, Vector2 oMax)
            {
                RectTransform p = Box(parent, name, Skin.Edge, aMin, aMax, oMin, oMax);
                // SAI's docked panels carry no title bar; only the kanim dock (no SAI counterpart) keeps its label.
                float head = Skin.Titled(name) ? TitleH : 0f;
                if (head > 0f)
                {
                    RectTransform title = Box(p, "title", Skin.Title, new Vector2(0, 1), Vector2.one, new Vector2(1, -head - 1), new Vector2(-1, -1));
                    TextMeshProUGUI t = Theme.Heading(Text(title, name, 11, TextAlignmentOptions.MidlineLeft), 13f);
                    Fill(t.rectTransform, 5, 0, -5, 0);
                    t.overflowMode = TextOverflowModes.Ellipsis;
                }
                return Box(p, "body", Skin.Face, Vector2.zero, Vector2.one, new Vector2(1, 1), new Vector2(-1, -head - 1));
            }

            // ------------------------------------------------------------ input (from the screen's Update, before Paint.Tick)

            public static bool DropOpen => drop != null;

            /// <summary>True while the mouse belongs to a slider drag, an open menu, or the click that closed one.</summary>
            public static bool Busy(Vector2 mouse) => swallow || active != null || (drop != null && Over(drop, mouse));

            public static void Tick(KanimStudioScreen s)
            {
                Vector2 mouse = UnityEngine.Input.mousePosition;
                bool held = UnityEngine.Input.GetMouseButton(0);
                Thin.Tick(mouse);
                if (UnityEngine.Input.GetMouseButtonDown(0) && s.popup != null && drop == null)
                {
                    // a dialog's own sliders (AskFields) take presses; nothing behind the dialog does.
                    foreach (Knob k in knobs)
                        if (k.Rt != null && k.Rt.IsChildOf(s.popup.transform) && Over(k.Rt, mouse)) { active = k; break; }
                }
                else if (UnityEngine.Input.GetMouseButtonDown(0) && s.popup == null && !Thin.Covers(mouse))
                {
                    if (drop != null)
                    {
                        if (!Over(drop, mouse) && !Over(menubar, mouse)) { CloseDrop(); swallow = true; }
                    }
                    else
                        foreach (Knob k in knobs)
                            if (k.Rt != null && Over(k.Rt, mouse) && (s.popup == null || k.Rt.IsChildOf(s.popup.transform))) { active = k; break; }
                }
                if (active != null)
                {
                    if (active.Rt == null) active = null;
                    else
                    {
                        float v = ValueAt(active, mouse);
                        if (held)
                        {
                            if (v != active.Drag || float.IsNaN(active.Shown)) active.Live?.Invoke(v);
                            active.Drag = v;
                        }
                        else
                        {
                            Knob k = active;
                            active = null;
                            k.Commit?.Invoke(k.Drag);
                            s.Refresh();
                        }
                    }
                }
                if (!held) swallow = false;
                bool stale = false;
                for (int i = knobs.Count - 1; i >= 0; i--)
                {
                    Knob k = knobs[i];
                    if (k.Rt == null) { knobs.RemoveAt(i); continue; }
                    try
                    {
                        float v = k == active ? k.Drag : k.Get();
                        if (v == k.Shown) continue;
                        k.Shown = v;
                        float t = k.Max > k.Min ? Mathf.Clamp01((v - k.Min) / (k.Max - k.Min)) : 0f;
                        k.Level.anchorMax = new Vector2(t, 1f);
                        k.Value.text = k.Format(v);
                    }
                    catch (Exception e)
                    {
                        // An EnC apply that replaced the method which built this slider deletes its lambdas
                        // (HotReloadException): drop it, and rebuild the shell so every panel gets fresh ones.
                        knobs.RemoveAt(i);
                        if (k == active) active = null;
                        stale = true;
                        if (Heal.Logged++ < 3) LiveLog.Write("LIVEDEV-STUDIO-SCREEN slider dropped: " + e.GetType().Name + ": " + e.Message);
                    }
                }
                if (stale && Time.unscaledTime - Heal.Last > 2f)
                {
                    Heal.Last = Time.unscaledTime;
                    Rebuild(s);
                    return;
                }
                if (zoomText != null) zoomText.text = $"{s.zoom * 100f:0.#}%";
                if (rotText != null) rotText.text = Thin.AngleText(Thin.Signed(s.rotation));
            }

            private static float ValueAt(Knob k, Vector2 mouse)
            {
                if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(k.Rt, mouse, null, out Vector2 local)) return k.Drag;
                float t = Mathf.Clamp01((local.x - k.Rt.rect.xMin) / Mathf.Max(1f, k.Rt.rect.width));
                float v = k.Min + t * (k.Max - k.Min);
                return k.Step > 0f ? Mathf.Round(v / k.Step) * k.Step : v;
            }

            private static bool Over(RectTransform r, Vector2 mouse) =>
                r != null && r.gameObject.activeInHierarchy && RectTransformUtility.RectangleContainsScreenPoint(r, mouse, null);

            // ------------------------------------------------------------ canvas view tools (Move, Zoom, Rotate, Hand)

            public static void ViewDown(KanimStudioScreen s, Vector2 mouse)
            {
                dragFrom = lastMouse = mouse;
                rotFrom = s.rotation;
                MoveDelta = Vector2.zero;
                if (ViewTool == Ports.Tool) Ports.Click(s, mouse);
                else if (ViewTool == Reference.Tool) Reference.Down(mouse);
                else if (ViewTool == 2)
                    s.Zoom(UnityEngine.Input.GetKey(KeyCode.LeftShift) || UnityEngine.Input.GetKey(KeyCode.RightShift) ? -1f : 1f);
                else if (ViewTool == 1 && Layers.Selected < 0)
                    KanimStudio.Last = "move: select a layer first";
            }

            public static void ViewDrag(KanimStudioScreen s, Vector2 mouse)
            {
                switch (ViewTool)
                {
                    case 1:
                        if (Layers.Selected >= 0) MoveDelta = mouse - dragFrom;
                        break;
                    case 3:
                        float r = (rotFrom + (mouse.x - dragFrom.x) * 0.5f) % 360f;
                        s.rotation = r < 0f ? r + 360f : r;
                        s.ApplyView();
                        break;
                    case 4:
                        if (mouse != lastMouse) s.Pan(mouse - lastMouse);
                        break;
                    case Reference.Tool:
                        Reference.Drag(mouse);
                        break;
                }
                lastMouse = mouse;
            }

            /// <summary>The move tool's drop: the screen-px drag, mapped back through the controller's matrix (the world is
            /// screen px from the centre, KBatchedAnimController.GetTransformMatrix) into the element's parent space, is
            /// written as one translation (KanimStudio.TransformElement).</summary>
            public static void ViewUp(KanimStudioScreen s, Vector2 mouse)
            {
                Vector2 d = MoveDelta;
                MoveDelta = Vector2.zero;
                if (ViewTool == Reference.Tool) { Reference.Up(); return; }
                if (ViewTool != 1 || d.sqrMagnitude < 1f) return;
                string bank = KanimStudio.PreviewBank;
                KBatchedAnimController c = KanimStudio.Preview;
                int at = Layers.Selected;
                if (bank == null || c == null || at < 0) return;
                if (KanimStudio.FrameElements(bank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _) && at < els.Count && Layers.IsLocked(els[at].symbol))
                {
                    KanimStudio.Last = els[at].symbol + " is locked";
                    return;
                }
                Matrix2x3 m = c.GetTransformMatrix();
                float det = m.m00 * m.m11 - m.m01 * m.m10;
                if (Mathf.Abs(det) < 1e-9f) return;
                float dx = (m.m11 * d.x - m.m01 * d.y) / det, dy = (-m.m10 * d.x + m.m00 * d.y) / det;
                if (MultiSel.Active && els != null)
                {
                    List<int> ats = MultiSel.Ats().FindAll(i => i < els.Count && !Layers.IsLocked(els[i].symbol));
                    string rm = KanimStudio.EachElement(bank, Layers.Frame, ats, "move", el => { el.M02 += dx; el.M12 += dy; });
                    LiveLog.Write($"studio move: layers {string.Join(",", ats)} by ({dx:0.00}, {dy:0.00}): {rm ?? "ok"}");
                    s.Refresh();
                    return;
                }
                string r = KanimStudio.TransformElement(bank, Layers.Frame, at, dx, dy, 0f, 1f);
                LiveLog.Write($"studio move: layer {at} by ({dx:0.00}, {dy:0.00}) for ({d.x:0}, {d.y:0}) px: {r ?? "ok"}");
                s.Refresh();
            }

            // ------------------------------------------------------------ layer and frame actions (menus, LAYER buttons)

            public static void LayerDelete(KanimStudioScreen s)
            {
                if (Sets.Selected != null) { LayerOps.DeleteSet(s); return; }
                string bank = KanimStudio.PreviewBank;
                int at = Layers.Selected;
                if (bank == null || at < 0) return;
                if (MultiSel.Active)
                {
                    List<int> ats = MultiSel.Ats();
                    string rm = KanimStudio.RemoveElements(bank, Layers.Frame, ats);
                    LiveLog.Write("studio layers: delete " + string.Join(",", ats) + ": " + (rm ?? "ok"));
                    MultiSel.Clear();
                    Layers.Selected = ats[0] > 0 ? ats[0] - 1 : -1;
                    s.Refresh();
                    return;
                }
                string r = KanimStudio.RemoveElement(bank, Layers.Frame, at);
                LiveLog.Write("studio layers: delete " + at + ": " + (r ?? "ok"));
                Layers.Selected = at > 0 ? at - 1 : -1;
                s.Refresh();
            }

            public static void LayerMove(KanimStudioScreen s, int dir)
            {
                string bank = KanimStudio.PreviewBank;
                int at = Layers.Selected, to = at + dir;
                if (bank == null || at < 0 || to < 0) return;
                if (!KanimStudio.FrameElements(bank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _) || to >= els.Count) return;
                string r = KanimStudio.MoveElement(bank, Layers.Frame, at, to);
                LiveLog.Write("studio layers: move " + at + " -> " + to + ": " + r);
                Layers.Selected = to;
                s.Refresh();
            }

            /// <summary>Hides / shows (eye, view only) or locks / unlocks the selected layer's symbol.</summary>
            public static void LayerToggle(KanimStudioScreen s, bool lockIt)
            {
                string bank = KanimStudio.PreviewBank;
                int at = Layers.Selected;
                if (bank == null || at < 0 || !KanimStudio.FrameElements(bank, Layers.Frame, out List<(string symbol, int symbolFrame)> els, out _) || at >= els.Count) return;
                if (lockIt) Lock(s, els[at].symbol);
                else Eye(s, els[at].symbol);
            }

            public static void Eye(KanimStudioScreen s, string sym)
            {
                bool hide = !Layers.Hidden.Contains(sym);
                if (hide) Layers.Hidden.Add(sym); else Layers.Hidden.Remove(sym);
                KBatchedAnimController c = KanimStudio.Preview;
                if (c != null) { c.SetSymbolVisiblity(new KAnimHashedString(sym), !hide); c.SetDirty(); }
                LiveLog.Write($"studio layers: {sym} {(hide ? "hidden" : "shown")}");
                s.Refresh();
            }

            public static void Lock(KanimStudioScreen s, string sym)
            {
                if (!Layers.Locked.Remove(sym)) Layers.Locked.Add(sym);
                s.Refresh();
            }

            public static void Go(KanimStudioScreen s, int frame)
            {
                KBatchedAnimController c = KanimStudio.Preview;
                if (c == null || c.CurrentAnim == null) return;
                if (!KanimScrub.Holds(c)) KanimScrub.Hold(c);
                KanimScrub.SetFrame(Math.Min(frame, c.CurrentAnim.numFrames - 1));
                Layers.Frame = Math.Max(0, KanimScrub.Frame);
                s.Refresh();
            }

            /// <summary>A menu action on the preview bank's held frame, or null (greyed) without a bank.</summary>
            private static System.Action BankAct(KanimStudioScreen s, Func<string, int, string> act)
            {
                string bank = KanimStudio.PreviewBank;
                if (bank == null) return null;
                return () =>
                {
                    int f = Layers.Frame;
                    LiveLog.Write("studio timeline: " + act(bank, f));
                    s.Refresh();
                };
            }

            // ------------------------------------------------------------ widgets

            public static RectTransform Node(Transform parent, string name)
            {
                var go = new GameObject(name, typeof(RectTransform));
                go.layer = 5;
                var rt = (RectTransform)go.transform;
                rt.SetParent(parent, false);
                return rt;
            }

            public static void HLayout(RectTransform rt, int left, int right, int topPad, int bottomPad, float spacing)
            {
                var h = rt.gameObject.AddComponent<HorizontalLayoutGroup>();
                h.padding = new RectOffset(left, right, topPad, bottomPad);
                h.spacing = spacing;
                h.childAlignment = TextAnchor.MiddleLeft;
                h.childControlWidth = true; h.childControlHeight = true;
                h.childForceExpandWidth = false; h.childForceExpandHeight = true;
            }

            public static void VList(RectTransform rt, int pad, float spacing)
            {
                var v = rt.gameObject.AddComponent<VerticalLayoutGroup>();
                v.padding = new RectOffset(pad, pad, pad, pad);
                v.spacing = spacing;
                v.childAlignment = TextAnchor.UpperLeft;
                v.childControlWidth = true; v.childControlHeight = true;
                v.childForceExpandWidth = true; v.childForceExpandHeight = false;
            }

            /// <summary>A row of fixed height <paramref name="h"/> in a vertical list, laying its children left to right.</summary>
            public static RectTransform HRow(Transform list, float h, float spacing = 2f)
            {
                RectTransform r = Node(list, "row");
                var le = r.gameObject.AddComponent<LayoutElement>();
                le.minHeight = le.preferredHeight = h;
                le.flexibleHeight = 0f;
                HLayout(r, 0, 0, 0, 0, spacing);
                return r;
            }

            /// <summary>An SAI button: light face, 1 px edge, small dark text; <paramref name="on"/> = the sunken blue
            /// state of a selected tool or mode. Width 0 = share the row.</summary>
            public static Button Btn(Transform parent, string label, System.Action click, float width = 0f, bool on = false)
            {
                RectTransform o = Box(parent, "btn", on ? Skin.SelEdge : Skin.Edge, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                RectTransform face = Box(o, "face", on ? Skin.Sel : Skin.Pane, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                o.GetComponent<Image>().raycastTarget = false;
                var b = o.gameObject.AddComponent<Button>();
                b.targetGraphic = face.GetComponent<Image>();
                Theme.Tint(b, on ? Skin.Sel : Skin.Pane, new Color(0.90f, 0.94f, 1f, 1f), new Color(0.72f, 0.80f, 0.94f, 1f));
                b.navigation = new Navigation { mode = Navigation.Mode.None };
                if (click != null) b.onClick.AddListener(() => click());
                else b.interactable = false;
                TextMeshProUGUI t = Text(face, label, 12, TextAlignmentOptions.Center);
                Fill(t.rectTransform, 2, 0, -2, 0);
                if (click == null) t.color = Skin.Faint;
                var le = o.gameObject.AddComponent<LayoutElement>();
                if (width > 0f) le.minWidth = le.preferredWidth = width;
                else le.flexibleWidth = 1f;
                return b;
            }

            /// <summary>A text cell in a row; width 0 = share the row.</summary>
            public static TextMeshProUGUI Txt(Transform row, string text, float width)
            {
                TextMeshProUGUI t = Text(row, text, 12, TextAlignmentOptions.MidlineLeft);
                var le = t.gameObject.AddComponent<LayoutElement>();
                if (width > 0f) le.minWidth = le.preferredWidth = width;
                else le.flexibleWidth = 1f;
                return t;
            }

            /// <summary>A white read-only value box (the tool bar's zoom and rotation fields).</summary>
            private static TextMeshProUGUI Readout(Transform row, float width)
            {
                RectTransform o = Box(row, "readout", Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                RectTransform face = Box(o, "face", Skin.Field, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                o.gameObject.AddComponent<LayoutElement>().minWidth = width;
                o.GetComponent<LayoutElement>().preferredWidth = width;
                TextMeshProUGUI t = Text(face, "", 12, TextAlignmentOptions.MidlineRight);
                Fill(t.rectTransform, 3, 0, -4, 0);
                return t;
            }

            private static void Sep(Transform row)
            {
                RectTransform r = Node(row, "sep");
                var le = r.gameObject.AddComponent<LayoutElement>();
                le.minWidth = le.preferredWidth = 9f;
                Box(r, "line", Skin.Edge, new Vector2(0.5f, 0f), new Vector2(0.5f, 1f), new Vector2(0, 1), new Vector2(1, -1)).GetComponent<Image>().raycastTarget = false;
            }

            /// <summary>An SAI value slider: a white bar filled light blue up to the value, label at the left and the value
            /// at the right drawn on it; press and drag anywhere on it to set. <paramref name="live"/> runs while dragging,
            /// <paramref name="commit"/> once on release (file writes go there).</summary>
            public static void Slider(Transform parent, string label, float min, float max, float step, Func<float> get,
                System.Action<float> live, System.Action<float> commit, Func<float, string> format, float width = 0f)
            {
                RectTransform o = Box(parent, "slider", Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                RectTransform face = Box(o, "face", Skin.Field, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                RectTransform level = Box(face, "level", Skin.Bar, Vector2.zero, new Vector2(0f, 1f), Vector2.zero, Vector2.zero);
                level.GetComponent<Image>().raycastTarget = false;
                TextMeshProUGUI l = Text(face, label, 12, TextAlignmentOptions.MidlineLeft);
                Fill(l.rectTransform, 4, 0, -4, 0);
                TextMeshProUGUI v = Text(face, "", 12, TextAlignmentOptions.MidlineRight);
                Fill(v.rectTransform, 4, 0, -4, 0);
                var le = o.gameObject.AddComponent<LayoutElement>();
                le.minHeight = le.preferredHeight = 18f;
                le.flexibleHeight = 0f;
                if (width > 0f) le.minWidth = le.preferredWidth = width;
                else le.flexibleWidth = 1f;
                knobs.Add(new Knob { Rt = o, Level = level, Value = v, Min = min, Max = max, Step = step, Get = get, Live = live, Commit = commit, Format = format });
            }

            /// <summary>An SAI check box with its label; the whole cell toggles.</summary>
            public static void Check(Transform row, string label, bool on, System.Action toggle, float width = 0f)
            {
                RectTransform r = Node(row, "check");
                r.gameObject.AddComponent<Image>().color = new Color(0f, 0f, 0f, 0f);
                var b = r.gameObject.AddComponent<Button>();
                b.transition = Selectable.Transition.None;
                b.navigation = new Navigation { mode = Navigation.Mode.None };
                if (toggle != null) b.onClick.AddListener(() => toggle());
                RectTransform box = Box(r, "box", Skin.Shadow, new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(2, -6), new Vector2(15, 7));
                RectTransform inner = Box(box, "in", toggle != null ? Skin.Field : Skin.Face, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                if (on) Box(inner, "tick", Skin.Ink, Vector2.zero, Vector2.one, new Vector2(2, 2), new Vector2(-2, -2));
                TextMeshProUGUI t = Text(r, label, 12, TextAlignmentOptions.MidlineLeft);
                Fill(t.rectTransform, 20, 0, 0, 0);
                if (toggle == null) t.color = Skin.Faint;
                var le = r.gameObject.AddComponent<LayoutElement>();
                if (width > 0f) le.minWidth = le.preferredWidth = width;
                else le.flexibleWidth = 1f;
            }

            /// <summary>A brush-size preset tile: a black dot that grows with the size (SAI's dot grid).</summary>
            /// <summary>One cell of SAI's brush size grid: the dot at its size (capped to the cell), the size under it.</summary>
            public static void DotTile(Transform row, float size, bool on, System.Action click)
            {
                Button b = Btn(row, "", click, 0f, on);
                RectTransform img = Node(b.targetGraphic.transform, "dot");
                img.anchorMin = img.anchorMax = new Vector2(0.5f, 1f);
                img.anchoredPosition = new Vector2(0f, -10f);
                float d = Mathf.Clamp(size * 0.8f, 1.5f, 17f);
                img.sizeDelta = new Vector2(d, d);
                TextMeshProUGUI t = Text(b.targetGraphic.transform, size.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture), 10, TextAlignmentOptions.Bottom);
                Fill(t.rectTransform, 0, 1, 0, 0);
                t.raycastTarget = false;
                var ri = img.gameObject.AddComponent<RawImage>();
                ri.texture = DotTexture();
                ri.color = Skin.Ink;
                ri.raycastTarget = false;
            }

            public static Texture2D DotTexture()
            {
                if (dot != null) return dot;
                dot = new Texture2D(32, 32, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
                for (int y = 0; y < 32; y++)
                    for (int x = 0; x < 32; x++)
                    {
                        float r = new Vector2(x - 15.5f, y - 15.5f).magnitude;
                        dot.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp01(15.5f - r)));
                    }
                dot.Apply();
                return dot;
            }

            /// <summary>The transparency checker: 2 x 2 texels, point-filtered and repeated (RawImage.uvRect tiles it).</summary>
            public static Texture2D CheckerTexture()
            {
                if (checker != null) return checker;
                checker = new Texture2D(2, 2, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Point };
                Color a = Color.white, b = new Color(0.80f, 0.80f, 0.80f, 1f);
                checker.SetPixels(new[] { a, b, b, a });
                checker.Apply();
                return checker;
            }

            /// <summary>Shows symbol <paramref name="symbol"/> frame <paramref name="frame"/> of the preview controller's build
            /// in <paramref name="img"/> (its page and UV rect from the batch group, as KanimPaint.Begin finds them), fitted
            /// into <paramref name="side"/> px keeping its aspect. False when the symbol frame is not in the build.</summary>
            public static bool Thumb(KBatchedAnimController c, string symbol, int frame, RawImage img, float side)
            {
                if (c == null) return false;
                KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID);
                KAnim.Build.Symbol sym = data?.GetSymbol(new KAnimHashedString(symbol));
                int idx = sym?.frameLookup != null ? sym.GetFrameIdx(frame) : -1;
                if (idx < 0) return false;
                KAnim.Build.SymbolFrameInstance f = data.GetSymbolFrameInstance(idx);
                if (f.buildImageIdx < 0 || f.buildImageIdx >= data.textures.Count) return false;
                Texture2D page = data.textures[f.buildImageIdx];
                img.texture = page;
                // Kanim UVs run down the page (v grows downwards on screen), so the rect is flipped to stand upright.
                img.uvRect = new UnityEngine.Rect(f.uvMin.x, f.uvMax.y, f.uvMax.x - f.uvMin.x, f.uvMin.y - f.uvMax.y);
                float w = Mathf.Abs(f.uvMax.x - f.uvMin.x) * page.width, h = Mathf.Abs(f.uvMax.y - f.uvMin.y) * page.height;
                float k = side / Mathf.Max(1f, Mathf.Max(w, h));
                img.rectTransform.sizeDelta = new Vector2(w * k, h * k);
                return true;
            }

            // ------------------------------------------------------------ menus

            private static System.Action When(bool on, System.Action act) => on ? act : null;

            private static (string text, string keys, System.Action act) Item(string text, string keys, System.Action act) => (text, keys, act);

            /// <summary>A menu row with SAI's check mark on the left when <paramref name="on"/>.</summary>
            private static (string text, string keys, System.Action act) Checked((string text, string keys, System.Action act) row, bool on) =>
                ((on ? "\u2713 " : "    ") + row.text, row.keys, row.act);

            private static void MenuItem(string label, Func<(string text, string keys, System.Action act)[]> items)
            {
                RectTransform r = Box(menubar, "menu-" + label, Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                var b = r.gameObject.AddComponent<Button>();
                b.targetGraphic = r.GetComponent<Image>();
                Theme.Tint(b, Skin.Face, new Color(0.86f, 0.90f, 1f, 1f), new Color(0.72f, 0.80f, 0.94f, 1f));
                b.navigation = new Navigation { mode = Navigation.Mode.None };
                TextMeshProUGUI t = Theme.Heading(Text(r, label, 12, TextAlignmentOptions.Center), 14f);
                Fill(t.rectTransform, 0, 0, 0, 0);
                r.gameObject.AddComponent<LayoutElement>().preferredWidth = t.GetPreferredValues(label).x + 18f;
                b.onClick.AddListener(() =>
                {
                    bool same = drop != null && drop.name == "drop-" + label;
                    CloseDrop();
                    if (!same) Drop(r, label, items());
                });
            }

            /// <summary>A top-bar entry that acts at once instead of opening a drop-down (Report Issue).</summary>
            private static void MenuButton(string label, System.Action click)
            {
                RectTransform r = Box(menubar, "menu-" + label, Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                var b = r.gameObject.AddComponent<Button>();
                b.targetGraphic = r.GetComponent<Image>();
                Theme.Tint(b, Skin.Face, new Color(0.86f, 0.90f, 1f, 1f), new Color(0.72f, 0.80f, 0.94f, 1f));
                b.navigation = new Navigation { mode = Navigation.Mode.None };
                TextMeshProUGUI t = Theme.Heading(Text(r, label, 12, TextAlignmentOptions.Center), 14f);
                Fill(t.rectTransform, 0, 0, 0, 0);
                r.gameObject.AddComponent<LayoutElement>().preferredWidth = t.GetPreferredValues(label).x + 18f;
                b.onClick.AddListener(() => { CloseDrop(); click(); });
            }

            private static void Drop(RectTransform under, string label, (string text, string keys, System.Action act)[] items)
            {
                KanimStudioScreen s = Instance;
                if (s == null) return;
                var corners = new Vector3[4];
                under.GetWorldCorners(corners);
                float h = 6f;
                foreach (var it in items) h += it.text == "-" ? 7f : 20f;
                drop = Box(s.transform, "drop-" + label, Skin.Shadow, Vector2.zero, Vector2.zero, Vector2.zero, Vector2.zero);
                drop.pivot = new Vector2(0f, 1f);
                drop.sizeDelta = new Vector2(230f, h);
                drop.anchoredPosition = new Vector2(corners[0].x, corners[0].y);
                RectTransform face = Box(drop, "face", Skin.Field, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);
                VList(face, 2, 0f);
                foreach (var it in items)
                {
                    if (it.text == "-")
                    {
                        RectTransform sep = Node(face, "sep");
                        var sl = sep.gameObject.AddComponent<LayoutElement>();
                        sl.minHeight = sl.preferredHeight = 7f;
                        Box(sep, "line", Skin.Edge, new Vector2(0f, 0.5f), new Vector2(1f, 0.5f), new Vector2(4, 0), new Vector2(-4, 1)).GetComponent<Image>().raycastTarget = false;
                        continue;
                    }
                    RectTransform row = Box(face, "item", Skin.Field, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                    var le = row.gameObject.AddComponent<LayoutElement>();
                    le.minHeight = le.preferredHeight = 20f;
                    var b = row.gameObject.AddComponent<Button>();
                    b.targetGraphic = row.GetComponent<Image>();
                    Theme.TintRow(b);
                    b.navigation = new Navigation { mode = Navigation.Mode.None };
                    System.Action act = it.act;
                    if (act != null) b.onClick.AddListener(() => { CloseDrop(); act(); });
                    else b.interactable = false;
                    TextMeshProUGUI t = Text(row, it.text, 12, TextAlignmentOptions.MidlineLeft);
                    Fill(t.rectTransform, 18, 0, -8, 0);
                    TextMeshProUGUI k = Text(row, it.keys, 12, TextAlignmentOptions.MidlineRight);
                    Fill(k.rectTransform, 18, 0, -10, 0);
                    if (act == null) t.color = k.color = Skin.Faint;
                }
                drop.SetAsLastSibling();
            }

            public static void CloseDrop()
            {
                if (drop != null) UnityEngine.Object.Destroy(drop.gameObject);
                drop = null;
            }
        }

        /// <summary>Top bar > Report Issue: what went wrong, and a "Save a screenshot" box that starts
        /// checked; Submit writes one zip in Documents/Klei/OxygenNotIncluded/bug-reports (BugReport.Make).</summary>
        internal void AskBug()
        {
            RectTransform body = Column(Popup("Report an issue", 290));
            Text(body, "What went wrong? What did you expect instead?", 14, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 20;
            TMP_InputField what = Input(body, "");
            what.lineType = TMP_InputField.LineType.MultiLineNewline;
            what.textComponent.alignment = TextAlignmentOptions.TopLeft;
            what.textComponent.enableWordWrapping = true;
            what.GetComponent<LayoutElement>().preferredHeight = 120;
            bool shot = true;
            RectTransform checkRow = Sai.Node(body, "shot");
            checkRow.gameObject.AddComponent<LayoutElement>().preferredHeight = 20;
            var checkLayout = checkRow.gameObject.AddComponent<HorizontalLayoutGroup>();
            checkLayout.childForceExpandWidth = true; checkLayout.childControlWidth = true; checkLayout.childControlHeight = true;
            System.Action draw = null;
            draw = () =>
            {
                for (int i = checkRow.childCount - 1; i >= 0; i--) Destroy(checkRow.GetChild(i).gameObject);
                Sai.Check(checkRow, "Save a screenshot", shot, () => { shot = !shot; draw(); });
            };
            draw();
            Text(body, "Saved with the save file, cell data and logs to " + BugReport.Dir(), 11, TextAlignmentOptions.Left).gameObject.AddComponent<LayoutElement>().preferredHeight = 30;
            RectTransform buttons = Box(body, "buttons", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            buttons.gameObject.AddComponent<LayoutElement>().preferredHeight = 30;
            var row = buttons.gameObject.AddComponent<HorizontalLayoutGroup>();
            row.spacing = 6; row.childForceExpandWidth = false;
            Button(buttons, "Submit", () =>
            {
                string text = what.text;
                ClosePopup();
                StartCoroutine(BugReport.Make(this, text, shot));
            });
            Button(buttons, "Open folder", () => BugReport.OpenFolder());
            Button(buttons, "Cancel", ClosePopup);
            what.ActivateInputField();
        }

        /// <summary>
        /// A player's bug report: one zip per report in Documents/Klei/OxygenNotIncluded/bug-reports,
        /// next to the saves, so a player can find it and send it. Inside: report.json (the text, versions, OS, DLCs, mods,
        /// game clock/speed/worlds, studio and view state), screenshot.png (optional, taken with the dialog closed),
        /// save.sav (SaveLoader.Save of the moment, save pointer untouched), cells.bin + cells.txt (every grid cell, one
        /// array after another), Player.log, and the open studio project's files. Laid out so a later upload to a hosted
        /// inbox sends the zip as it is.
        /// </summary>
        internal static class BugReport
        {
            public static string Dir() => System.IO.Path.Combine(Util.RootFolder(), "bug-reports");

            public static void OpenFolder()
            {
                string dir = Dir();
                System.IO.Directory.CreateDirectory(dir);
                Application.OpenURL("file://" + dir);
                KanimStudio.Last = "bug-reports folder: " + dir + "";
            }

            public static System.Collections.IEnumerator Make(KanimStudioScreen s, string text, bool shot)
            {
                string dir = Dir();
                string stamp = System.DateTime.Now.ToString("yyyyMMdd-HHmmss");
                string work = System.IO.Path.Combine(dir, ".tmp-" + stamp);
                System.IO.Directory.CreateDirectory(work);
                KanimStudio.Last = "writing bug report...";
                // Two frames so the closed dialog is gone from the screenshot.
                yield return null;
                yield return null;
                var notes = new List<string>();
                if (shot)
                {
                    string png = System.IO.Path.Combine(work, "screenshot.png");
                    notes.Add(LiveLog.Screenshot(png));
                    long last = -1;
                    for (int f = 0; f < 300; f++)   // safeguard only: done when the file exists and stops growing
                    {
                        yield return null;
                        long len = System.IO.File.Exists(png) ? new System.IO.FileInfo(png).Length : -1;
                        if (len > 0 && len == last) break;
                        last = len;
                    }
                    if (!System.IO.File.Exists(png)) notes.Add("screenshot not written");
                }
                string zip = null, why = null;
                try
                {
                    Step(notes, "save", () => SaveCopy(System.IO.Path.Combine(work, "save.sav")));
                    Step(notes, "cells", () => Cells(work));
                    Step(notes, "log", () => CopyShared(Application.consoleLogPath, System.IO.Path.Combine(work, "Player.log")));
                    Step(notes, "studio", () => Studio(work));
                    System.IO.File.WriteAllText(System.IO.Path.Combine(work, "report.json"), Json.Text(Info(s, text, shot, notes)));
                    zip = System.IO.Path.Combine(dir, "bug-" + stamp + ".zip");
                    System.IO.Compression.ZipFile.CreateFromDirectory(work, zip, System.IO.Compression.CompressionLevel.Optimal, false);
                }
                catch (Exception ex) { why = ex.Message; }
                try { System.IO.Directory.Delete(work, true); } catch (Exception) { }
                if (why == null)
                {
                    long size = new System.IO.FileInfo(zip).Length;
                    KanimStudio.Last = $"bug report saved: {zip} ({size / 1024} KB)";
                    LiveLog.Write($"LIVEDEV-BUG-REPORT {zip} {size} bytes; {string.Join("; ", notes)}");
                }
                else
                {
                    KanimStudio.Last = "bug report failed: " + why;
                    LiveLog.Write("LIVEDEV-BUG-REPORT FAILED " + why + "; " + string.Join("; ", notes));
                }
                if (s != null) s.Refresh();
            }

            private static void Step(List<string> notes, string what, Func<string> act)
            {
                try { notes.Add(what + ": " + act()); }
                catch (Exception ex) { notes.Add(what + " FAILED: " + ex.Message); }
            }

            private static string SaveCopy(string file)
            {
                if (Game.Instance == null || SaveLoader.Instance == null) return "skipped (no game loaded)";
                string crashSave = KCrashReporter.MOST_RECENT_SAVEFILE;
                try { SaveLoader.Instance.Save(file, isAutoSave: false, updateSavePointer: false); }
                finally { KCrashReporter.MOST_RECENT_SAVEFILE = crashSave; }   // the report copy is deleted after zipping
                return System.IO.File.Exists(file) ? new System.IO.FileInfo(file).Length + " bytes, active save " + SaveLoader.GetActiveSaveFilePath() : "not written";
            }

            /// <summary>cells.bin: "ONICELLS1", int width, int height, then one array per field in cell order (cell =
            /// y * width + x), little-endian; cells.txt names the arrays and the element index table.</summary>
            private static string Cells(string work)
            {
                if (Game.Instance == null || Grid.CellCount <= 0) return "skipped (no game loaded)";
                int n = Grid.CellCount;
                using (var w = new System.IO.BinaryWriter(System.IO.File.Create(System.IO.Path.Combine(work, "cells.bin"))))
                {
                    w.Write(System.Text.Encoding.ASCII.GetBytes("ONICELLS1"));
                    w.Write(Grid.WidthInCells); w.Write(Grid.HeightInCells);
                    for (int i = 0; i < n; i++) w.Write(Grid.ElementIdx[i]);
                    for (int i = 0; i < n; i++) w.Write(Grid.Mass[i]);
                    for (int i = 0; i < n; i++) w.Write(Grid.Temperature[i]);
                    for (int i = 0; i < n; i++) w.Write(Grid.DiseaseIdx[i]);
                    for (int i = 0; i < n; i++) w.Write(Grid.DiseaseCount[i]);
                    for (int i = 0; i < n; i++) w.Write(Grid.Radiation[i]);
                    for (int i = 0; i < n; i++) w.Write(Grid.Insulation[i]);
                    for (int i = 0; i < n; i++) w.Write(Grid.WorldIdx != null ? Grid.WorldIdx[i] : (byte)255);
                    for (int i = 0; i < n; i++)
                        w.Write((byte)((Grid.Solid[i] ? 1 : 0) | (Grid.Foundation[i] ? 2 : 0) | (Grid.Visible != null && Grid.Visible[i] > 0 ? 4 : 0)));
                }
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("cells.bin = \"ONICELLS1\", int32 width, int32 height, then " + n + " values of each array in this order:");
                sb.AppendLine("elementIdx ushort, mass float32 kg, temperature float32 K, diseaseIdx byte (255 none), diseaseCount int32,");
                sb.AppendLine("radiation float32, insulation byte, worldIdx byte, flags byte (1 solid, 2 foundation, 4 visible)");
                sb.AppendLine("elementIdx -> id, state, name:");
                for (int i = 0; i < ElementLoader.elements.Count; i++)
                {
                    Element e = ElementLoader.elements[i];
                    sb.AppendLine(i + "\t" + e.id + "\t" + e.state + "\t" + e.name);
                }
                System.IO.File.WriteAllText(System.IO.Path.Combine(work, "cells.txt"), sb.ToString());
                return n + " cells";
            }

            private static string CopyShared(string from, string to)
            {
                if (string.IsNullOrEmpty(from) || !System.IO.File.Exists(from)) return "none at " + from;
                using (var src = new System.IO.FileStream(from, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
                using (var dst = System.IO.File.Create(to))
                    src.CopyTo(dst);
                return from;
            }

            private static string Studio(string work)
            {
                string folder = KanimStudio.Folder;
                if (folder == null || !System.IO.Directory.Exists(folder)) return "no project open";
                string to = System.IO.Path.Combine(work, "studio");
                System.IO.Directory.CreateDirectory(to);
                int k = 0;
                foreach (string f in System.IO.Directory.GetFiles(folder))
                {
                    if (new System.IO.FileInfo(f).Length > 64L << 20) continue;
                    CopyShared(f, System.IO.Path.Combine(to, System.IO.Path.GetFileName(f)));
                    k++;
                }
                return k + " files from " + folder;
            }

            private static Json.Raw Info(KanimStudioScreen s, string text, bool shot, List<string> notes)
            {
                object Try(Func<object> get) { try { return get(); } catch (Exception ex) { return "error: " + ex.Message; } }
                return Json.Obj(
                    ("format", "oni-livedev-bug-report 1"),
                    ("text", text),
                    ("time_local", System.DateTime.Now.ToString("o")),
                    ("time_utc", System.DateTime.UtcNow.ToString("o")),
                    ("screenshot", shot),
                    ("livedev_version", LiveDevMod.Version),
                    ("build", Try(() => BuildWatermark.GetBuildText())),
                    ("unity", Application.unityVersion),
                    ("os", SystemInfo.operatingSystem),
                    ("cpu", SystemInfo.processorType + " x" + SystemInfo.processorCount),
                    ("ram_mb", SystemInfo.systemMemorySize),
                    ("gpu", SystemInfo.graphicsDeviceName + " / " + SystemInfo.graphicsDeviceVersion),
                    ("screen", Screen.width + "x" + Screen.height),
                    ("host_input_feed", LiveCommands.HasFeed),
                    ("dlcs", Try(() => DlcManager.GetActiveDLCIds())),
                    ("mods", Try(() => Global.Instance.modManager.mods.Where(m => m.IsActive()).Select(m => m.title + " [" + m.staticID + "] " + m.label.distribution_platform).ToList())),
                    ("game", Try(() => Game.Instance == null ? null : Json.Obj(
                        ("cycle", GameClock.Instance != null ? (object)GameClock.Instance.GetCycle() : null),
                        ("time_s", GameClock.Instance != null ? (object)GameClock.Instance.GetTime() : null),
                        ("speed", SpeedControlScreen.Instance != null ? (object)SpeedControlScreen.Instance.GetSpeed() : null),
                        ("paused", SpeedControlScreen.Instance != null ? (object)SpeedControlScreen.Instance.IsPaused : null),
                        ("active_world", ClusterManager.Instance != null ? (object)ClusterManager.Instance.activeWorldId : null),
                        ("duplicants", Components.LiveMinionIdentities.Count),
                        ("grid", Grid.WidthInCells + "x" + Grid.HeightInCells),
                        ("active_save", SaveLoader.GetActiveSaveFilePath()),
                        ("worlds", ClusterManager.Instance == null ? null : ClusterManager.Instance.WorldContainers.Select(c => Json.Obj(
                            ("id", c.id), ("name", c.GetProperName()), ("discovered", c.IsDiscovered),
                            ("offset", c.WorldOffset.x + "," + c.WorldOffset.y), ("size", c.WorldSize.x + "," + c.WorldSize.y))).ToList())))),
                    ("studio", Json.Obj(
                        ("project", KanimStudio.Name), ("folder", KanimStudio.Folder), ("bank", KanimStudio.PreviewBank),
                        ("frame", KanimScrub.Frame), ("theme", Theme.Id), ("last", KanimStudio.Last),
                        ("zoom", s != null ? (object)s.zoom : null), ("rotation", s != null ? (object)s.rotation : null),
                        ("flip", s != null ? (object)s.flip : null), ("pan", s != null ? s.pan.x + "," + s.pan.y : null))),
                    ("steps", notes));
            }
        }
    }

    /// <summary>Live-channel verbs (LiveChannel.cs ModVerbs) that drive the real mouse path: a host's InputStateFeed (a type
    /// named *.Desktop.InputStateFeed, found by name), the object GLFW's cursor and button callbacks feed, so a test presses what the owner presses.
    /// Coordinates are screenshot pixels, origin top-left. One queued step runs per studio frame (KanimStudioScreen.Update).</summary>
    public static class LiveCommands
    {
        static readonly Queue<System.Action> steps = new Queue<System.Action>();
        static object feed;
        static System.Reflection.MethodInfo moved, down, up;

        // Types found by name suffix once (a capability probe: does this player load a scripted input feed), cached.
        static readonly Dictionary<string, Type> byName = new Dictionary<string, Type>();
        static bool feedSearched;
        static Type feedType;

        static Type FindBySuffix(IEnumerable<System.Reflection.Assembly> asms, string suffix)
        {
            foreach (var a in asms)
            {
                Type[] ts;
                try { ts = a.GetTypes(); }
                catch (System.Reflection.ReflectionTypeLoadException e) { ts = e.Types; }
                catch (Exception) { continue; }
                foreach (Type t in ts)
                    if (t != null && t.FullName != null && t.FullName.EndsWith(suffix, StringComparison.Ordinal)) return t;
            }
            return null;
        }

        static Type FeedType
        {
            get
            {
                if (feedSearched) return feedType;
                feedSearched = true;
                feedType = FindBySuffix(AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name.EndsWith(".Desktop", StringComparison.Ordinal)), ".Desktop.InputStateFeed");
                return feedType;
            }
        }

        internal static bool HasFeed => FeedType != null;

        static Type InputAsmType(string suffix)
        {
            if (byName.TryGetValue(suffix, out Type t)) return t;
            t = FindBySuffix(new[] { typeof(Input).Assembly }, suffix);
            byName[suffix] = t;
            return t;
        }

        static void Feed()
        {
            if (feed != null) return;
            var t = FeedType ?? throw new InvalidOperationException("no *.Desktop.InputStateFeed type loaded: this player has no scripted input feed");
            feed = Activator.CreateInstance(t, true);
            const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            moved = t.GetMethod("MouseMoved", F);
            down = t.GetMethod("MouseDown", F);
            up = t.GetMethod("MouseUp", F);
        }

        static void Move(float x, float y) => moved.Invoke(feed, new object[] { new Vector2(x, Screen.height - y) });

        static void Button(bool press, float x, float y) =>
            (press ? down : up).Invoke(feed, new object[] { 0, Enum.ToObject((press ? down : up).GetParameters()[1].ParameterType, 0), new Vector2(x, y) });

        static string Queued() => "queued " + steps.Count + " steps, one per studio frame (screen " + Screen.width + "x" + Screen.height + ")";

        internal static void Step()
        {
            // A real click focuses the window first; StandaloneInputModule ignores input while the EventSystem is not
            // focused (EventSystem), so the driver focuses it as a click would; the next real focus change resets it.
            var es = UnityEngine.EventSystems.EventSystem.current;
            const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var focus = es == null ? null : es.GetType().GetField("hasFocus", F) ?? es.GetType().GetField("m_HasFocus", F);
            // GlfwPlatform reads the real pointer each frame while it is outside the window (FollowCursorOutside) and
            // so moves the driven pointer away between a press and its release; that poll is off for scripted runs, so the
            // driver holds the platform's scripted flag while it has steps (and the frame after), then gives it back.
            var plat = InputAsmType(".Engine.Platform.PlatformServices")
                ?.GetProperty("Current", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)?.GetValue(null);
            var scripted = plat?.GetType().GetField("scripted", F);
            // A key held by keydown keeps the flag too: GlfwPlatform.Focused (GlfwPlatform) is scripted || window
            // focus, and PlatformLoop releases every held key when that goes false.
            bool driving = steps.Count > 0 || Held.Keys.Count > 0;
            if (scripted != null && (driving || (bool)scripted.GetValue(plat))) scripted.SetValue(plat, driving);
            if (steps.Count > 0)
            {
                focus?.SetValue(es, true);
                // StandaloneInputModule reads the mouse only while it is present, and GLFW's cursor-leave
                // (GlfwPlatform) cleared that when the real cursor left the window: the driven cursor is in it.
                var state = InputAsmType(".Engine.Platform.InputState");
                var inst = state?.GetField("Instance", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)?.GetValue(null);
                if (inst != null) state.GetProperty("MousePresent").SetValue(inst, true);
                steps.Dequeue()();
            }
        }

        public static string mouse(float x, float y)
        {
            Feed();
            steps.Enqueue(() => Move(x, y));
            return Queued();
        }

        /// <summary>Replaces the text of the selected TMP_InputField with <paramref name="s"/> (its setter fires
        /// onValueChanged as typing does). The feed's KeyDown carries no character and the EnC build has no IMGUI Event
        /// to hand TMP_InputField.ProcessEvent, so a typed value is set this way. Select the field with a click first.</summary>
        public static string text(string s)
        {
            Feed();
            steps.Enqueue(() =>
            {
                GameObject sel = UnityEngine.EventSystems.EventSystem.current != null ? UnityEngine.EventSystems.EventSystem.current.currentSelectedGameObject : null;
                TMP_InputField f = sel != null ? sel.GetComponent<TMP_InputField>() : null;
                if (f == null) { LiveLog.Write("live: text: no input field selected"); return; }
                f.text = s;
            });
            return Queued();
        }

        public static string click(float x, float y)
        {
            Feed();
            steps.Enqueue(() => Move(x, y));
            steps.Enqueue(() => Button(true, x, y));
            steps.Enqueue(() => Button(false, x, y));
            return Queued();
        }

        /// <summary>Presses a chord of Unity KeyCode names joined by '+', e.g. "LeftControl+A" or "PageUp", through the
        /// feed's KeyDown / KeyUp (GlfwPlatform): all down one frame each in order, then all up in reverse.</summary>
        public static string key(string chord)
        {
            Feed();
            const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            System.Reflection.MethodInfo keyDown = feed.GetType().GetMethod("KeyDown", F), keyUp = feed.GetType().GetMethod("KeyUp", F);
            var codes = new List<KeyCode>();
            foreach (string n in chord.Split('+')) codes.Add((KeyCode)Enum.Parse(typeof(KeyCode), n, true));
            object none = Enum.ToObject(keyDown.GetParameters()[1].ParameterType, 0);
            foreach (KeyCode c in codes) steps.Enqueue(() => keyDown.Invoke(feed, new object[] { c, none, false, Vector2.zero }));
            for (int i = codes.Count - 1; i >= 0; i--)
            {
                KeyCode c = codes[i];
                steps.Enqueue(() => keyUp.Invoke(feed, new object[] { c, none, Vector2.zero }));
            }
            return Queued();
        }

        /// <summary>Holds the keys of a chord down (feed KeyDown, one frame each) until <see cref="keyup"/>: for Tool Shift
        /// and Ctrl+drag, whose behaviour depends on how long a key is held.</summary>
        public static string keydown(string chord) => KeyEdge(chord, true);

        /// <summary>Lets go of the keys of a chord held by <see cref="keydown"/>, in reverse order.</summary>
        public static string keyup(string chord) => KeyEdge(chord, false);

        private static string KeyEdge(string chord, bool down)
        {
            Feed();
            const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            System.Reflection.MethodInfo keyDown = feed.GetType().GetMethod("KeyDown", F), keyUp = feed.GetType().GetMethod("KeyUp", F);
            var codes = new List<KeyCode>();
            foreach (string n in chord.Split('+')) codes.Add((KeyCode)Enum.Parse(typeof(KeyCode), n, true));
            if (!down) codes.Reverse();
            object none = Enum.ToObject(keyDown.GetParameters()[1].ParameterType, 0);
            foreach (KeyCode c in codes)
            {
                if (down) Held.Keys.Add(c); else Held.Keys.Remove(c);
            }
            foreach (KeyCode c in codes)
                steps.Enqueue(() =>
                {
                    if (down) keyDown.Invoke(feed, new object[] { c, none, false, Vector2.zero });
                    else keyUp.Invoke(feed, new object[] { c, none, Vector2.zero });
                });
            return Queued();
        }

        /// <summary>The keys keydown holds until keyup (a nested type so EnC can add it).</summary>
        private static class Held
        {
            public static readonly HashSet<KeyCode> Keys = new HashSet<KeyCode>();
        }

        public static string drag(float x1, float y1, float x2, float y2) => drag(x1, y1, x2, y2, 12);

        public static string drag(float x1, float y1, float x2, float y2, int n)
        {
            Feed();
            steps.Enqueue(() => Move(x1, y1));
            steps.Enqueue(() => Button(true, x1, y1));
            for (int i = 1; i <= n; i++)
            {
                float f = (float)i / n, x = Mathf.Lerp(x1, x2, f), y = Mathf.Lerp(y1, y2, f);
                steps.Enqueue(() => Move(x, y));
            }
            steps.Enqueue(() => Button(false, x2, y2));
            return Queued();
        }
    }
}
