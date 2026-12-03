using System;
using System.Collections.Generic;
using System.Text;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using OniFramework.Studio;
using OniLiveDev.Code;

namespace OniLiveDev
{
    internal sealed partial class KanimStudioScreen
    {
        /// <summary>
        /// the read-only building code screen. File > Building Code... shows the studio building's base building; Copy from game > View its code shows a
        /// picked game building. Left: its config class and every component the config adds, each with how many building
        /// configs add it. Right: the class reconstructed on the
        /// player's PC on first click, coloured (CodeLexer), line-numbered, in
        /// chunks of <see cref="ChunkLines"/> lines per text so a large Klei class stays under TextMeshPro's mesh limit.
        /// "Open in dnSpy" starts the Others > Options > Code dnSpy on the shown type (DnSpy). Nothing is written.
        /// </summary>
        internal static class CodeScreen
        {
            private const float BarH = 30f, FootH = 22f, ListW = 300f;
            private const int ChunkLines = 120;

            private sealed class St
            {
                public KanimStudioScreen S;
                public RectTransform Root, List, Content;
                public ScrollRect Scroll;
                public TextMeshProUGUI Foot, Head;
                public UnityEngine.UI.Button DnSpyBtn, CopyBtn, SaveBtn;
                public string Id, Note;
                public List<CodeScan.Part> Parts = new List<CodeScan.Part>();
                public int Sel = -1;
                // the open studio building's own code copy (CodeClone), editable; null ProjId = a game building only.
                public string ProjId, ProjRoot, ProjName;
                public List<string> Files = new List<string>();
                public int FileSel = -1;
                public RectTransform View, EditBox;
                public TMP_InputField Editor;
                public bool Dirty, DropArmed;
                // Build, its result and the error list under the editor (a click jumps to the line).
                public UnityEngine.UI.Button BuildBtn;
                public RectTransform Right, DiagBox, DiagList;
                public CodeBuild.Result Build;
                public string FixNote; // the last Fix access line, shown over the error list until the next one
                // The editor's line number column: its text, the field text it numbers, its line count.
                public TextMeshProUGUI Lines;
                public string LinesOf;
                public int LineCount;
                public int JumpAt = -1, JumpLen, JumpFrames;
                // the editable members of the shown shared component (game code, only this building by default).
                public List<CodeGame.Member> Members = new List<CodeGame.Member>();
                public Type MembersTop;
                public string MembersText;
            }

            private static St st;
            private static bool probeShown; // UpdateButtons last drew the compile probe's answer, not its pending state

            public static bool IsOpen => st != null && st.Root != null;

            /// <summary>The base building of the open studio building project (its livedev-buildings file's base=), or null.</summary>
            private static string ProjectBase(out string why)
            {
                why = null;
                if (KanimStudio.Name == null || KanimStudio.ModRoot == null) { why = "open a project first"; return null; }
                string path = System.IO.Path.Combine(System.IO.Path.Combine(KanimStudio.ModRoot, KanimClones.Dir), KanimClones.IdOf(KanimStudio.Name) + ".txt");
                if (!System.IO.File.Exists(path)) { why = KanimStudio.Name + " is not a building yet (File > Export to game/mod... > Make it a building...), or use File > Copy from game... > View its code"; return null; }
                foreach (string raw in System.IO.File.ReadAllLines(path))
                {
                    string l = raw.Trim();
                    if (!l.StartsWith("base=", StringComparison.Ordinal)) continue;
                    string b = l.Substring(5).Trim();
                    if (b.Length == 0 || b == "none") { why = KanimStudio.Name + " is a blank building: its behaviour is its chart (File > Building Logic...)"; return null; }
                    return b;
                }
                why = "no base= in " + path;
                return null;
            }

            /// <summary>File > Building Code...: the open studio building's base building.</summary>
            public static void Open(KanimStudioScreen s)
            {
                string id = ProjectBase(out string why);
                if (id == null && KanimStudio.Name != null && KanimStudio.Keyed.BuildingOf() == null) { AskMakeBuilding(s); return; }
                if (id == null) { Refuse(s, why); return; }
                OpenFor(s, id);
                if (st == null || st.Id != id) return;
                st.ProjName = KanimStudio.Name;
                st.ProjRoot = KanimStudio.ModRoot;
                st.ProjId = KanimClones.IdOf(KanimStudio.Name);
                st.Files = ProjFiles();
                FillList();
                UpdateButtons();
                if (st.Files.Count > 0) PickFile(0);
                // what this launch did with the project's last build (loaded and registered, or why not).
                string loaded = CodeLoad.Note(st.ProjId);
                if (loaded != null) Foot("this launch: " + loaded);
            }

            /// <summary>The project's own code copy (CodeClone), then its edits of the game's code.</summary>
            private static List<string> ProjFiles()
            {
                List<string> list = CodeClone.Files(st.ProjRoot, st.ProjId);
                list.AddRange(CodeGame.Files(st.ProjRoot, st.ProjId));
                return list;
            }

            private static int OwnFiles()
            {
                int n = 0;
                foreach (string f in st.Files) if (!CodeGame.IsEdit(f)) n++;
                return n;
            }

            /// <summary>a member of the shown shared component clicked: its edit file made (or the existing one) and shown.</summary>
            private static void EditMember(int k)
            {
                if (st == null || st.ProjId == null || k < 0 || k >= st.Members.Count || st.MembersTop == null) return;
                if (!LeaveEdits()) return;
                string path = CodeGame.MakeEdit(st.ProjRoot, st.ProjId, st.MembersTop, st.MembersText, st.Members[k], out string why);
                if (path == null) { Foot("not made: " + why); return; }
                st.Files = ProjFiles();
                UpdateButtons();
                int at = st.Files.IndexOf(path);
                if (at >= 0) PickFile(at); else FillList();
                Foot("edit the body, then Build: it runs at once, on " + st.ProjId + " only (\"// mode: " + CodeGame.AllMode + "\" for every building)");
            }

            /// <summary>The code editor's field has the keyboard (the screen's Update lets Return through to it).</summary>
            public static bool Owns(TMP_InputField f) => st != null && st.Editor != null && f == st.Editor;

            /// <summary>Building Code on a kanim that
            /// is not a building yet offers Make it a building (Copy from game's picker in building mode, BuildPick), and the
            /// code screen opens on the picked base building.</summary>
            private static void AskMakeBuilding(KanimStudioScreen s)
            {
                LiveLog.Write("studio code: Building Code on " + KanimStudio.Name + ", not a building yet: asking to make it one");
                RectTransform body = Column(s.Popup("Building Code", 190));
                TextMeshProUGUI t = Text(body, KanimStudio.Name + " is not a building yet. Make it one? Pick a game building whose footprint, ports and code it starts from; its code opens next.", 14, TextAlignmentOptions.TopLeft);
                t.enableWordWrapping = true;
                t.gameObject.AddComponent<LayoutElement>().preferredHeight = 70;
                RectTransform buttons = Box(body, "buttons", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                buttons.gameObject.AddComponent<LayoutElement>().preferredHeight = 30;
                var row = buttons.gameObject.AddComponent<HorizontalLayoutGroup>();
                row.spacing = 6; row.childForceExpandWidth = false;
                Button(buttons, "Make it a building...", () => { s.ClosePopup(); BuildPick.On = BuildPick.ThenCode = true; s.AskCopyFromGame(); }, 160f);
                Button(buttons, "Game building's code...", () => { s.ClosePopup(); s.AskCopyFromGame(); }, 170f);
                Button(buttons, "Cancel", s.ClosePopup);
                s.Refresh();
            }

            /// <summary>a refusal on the status line alone went unseen, so
            /// it is a box with the reason and the way to a game building's code (Copy from game > View its code).</summary>
            private static void Refuse(KanimStudioScreen s, string why)
            {
                LiveLog.Write("studio code: Building Code refused: " + why);
                KanimStudio.Last = "Building code: " + why;
                RectTransform body = Column(s.Popup("Building Code", 170));
                TextMeshProUGUI t = Text(body, why, 14, TextAlignmentOptions.TopLeft);
                t.enableWordWrapping = true;
                t.gameObject.AddComponent<LayoutElement>().preferredHeight = 70;
                RectTransform buttons = Box(body, "buttons", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                buttons.gameObject.AddComponent<LayoutElement>().preferredHeight = 30;
                var row = buttons.gameObject.AddComponent<HorizontalLayoutGroup>();
                row.spacing = 6; row.childForceExpandWidth = false;
                Button(buttons, "A game building's code...", () => { s.ClosePopup(); s.AskCopyFromGame(); }, 190f);
                Button(buttons, "OK", s.ClosePopup);
                s.Refresh();
            }

            /// <summary>Copy from game > View its code, and File > Building Code...: <paramref name="prefabId"/>'s code, read-only.</summary>
            public static void OpenFor(KanimStudioScreen s, string prefabId)
            {
                try
                {
                    if (Assets.GetBuildingDef(prefabId) == null) { Refuse(s, prefabId + " is not a game building"); return; }
                    var w = System.Diagnostics.Stopwatch.StartNew();
                    List<CodeScan.Part> parts = CodeScan.PartsOf(prefabId, out string why);
                    if (why != null) { Refuse(s, why); return; }
                    s.ClosePopup();
                    Sai.CloseDrop();
                    st = new St { S = s, Id = prefabId, Parts = parts };
                    st.Note = $"{parts.Count - 1} component(s) added by its config, found in {w.ElapsedMilliseconds} ms";
                    Make(s);
                    Pick(0);
                    LiveLog.Write("studio code: view " + prefabId + ": " + string.Join(", ", parts.ConvertAll(p => p.Type.Name + "/" + p.UsedBy)));
                }
                catch (Exception e) { LiveLog.Write("studio code: open " + prefabId + ": " + e); Refuse(s, e.Message); }
            }

            private static void Close()
            {
                if (st == null) return;
                if (!LeaveEdits()) return;
                KanimStudioScreen s = st.S;
                s.ClosePopup();
                st = null;
                s.Refresh();
            }

            private static void Make(KanimStudioScreen s)
            {
                RectTransform root = Box(s.centre.parent, "code", Skin.Shadow, Vector2.zero, Vector2.one, Vector2.zero, new Vector2(0f, -Sai.MenuH));
                s.popup = root.gameObject;
                st.Root = root;
                RectTransform face = Box(root, "face", Skin.Face, Vector2.zero, Vector2.one, Vector2.one, -Vector2.one);

                RectTransform bar = Box(face, "bar", Skin.Title, new Vector2(0, 1), Vector2.one, new Vector2(0, -BarH), Vector2.zero);
                TextMeshProUGUI title = Text(bar, "Building code: " + st.Id + "   (read-only: the game's own code, reconstructed locally)", 13, TextAlignmentOptions.MidlineLeft);
                Fill(Theme.Heading(title, 14f).rectTransform, 10, 0, -580, 0);
                RectTransform btns = Box(bar, "buttons", Color.clear, new Vector2(1, 0), Vector2.one, new Vector2(-570, 3), new Vector2(-6, -3));
                btns.GetComponent<Image>().raycastTarget = false;
                var h = btns.gameObject.AddComponent<HorizontalLayoutGroup>();
                h.spacing = 4; h.childAlignment = TextAnchor.MiddleRight; h.childControlWidth = h.childControlHeight = true;
                h.childForceExpandWidth = h.childForceExpandHeight = false;
                st.CopyBtn = BarBtn(btns, "Copy code into project", CopyCode, 160f);
                st.SaveBtn = BarBtn(btns, "Save file", SaveFile, 80f);
                st.BuildBtn = BarBtn(btns, "Build", Build, 80f);
                st.DnSpyBtn = BarBtn(btns, "Open in dnSpy", OpenDnSpy, 120f);
                Button(btns, "Close", Close, 70f);
                UpdateButtons();

                RectTransform foot = Box(face, "foot", Skin.Title, Vector2.zero, new Vector2(1, 0), Vector2.zero, new Vector2(0, FootH));
                st.Foot = Text(foot, "", 12, TextAlignmentOptions.MidlineLeft);
                st.Foot.enableWordWrapping = false;
                st.Foot.overflowMode = TextOverflowModes.Ellipsis;
                Fill(st.Foot.rectTransform, 8, 0, -8, 0);

                // Left: the parts list.
                RectTransform left = Box(face, "parts", Skin.Pane, Vector2.zero, new Vector2(0, 1), new Vector2(0, FootH + 1), new Vector2(ListW, -BarH - 1));
                RectTransform lview = Box(left, "view", Color.clear, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                lview.gameObject.AddComponent<RectMask2D>();
                st.List = Sai.Node(lview, "list");
                st.List.anchorMin = new Vector2(0, 1); st.List.anchorMax = Vector2.one; st.List.pivot = new Vector2(0.5f, 1f);
                st.List.offsetMin = st.List.offsetMax = Vector2.zero;
                Sai.VList(st.List, 6, 3f);
                st.List.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
                var ls = lview.gameObject.AddComponent<ScrollRect>();
                ls.content = st.List; ls.viewport = lview;
                ls.horizontal = false; ls.movementType = ScrollRect.MovementType.Clamped; ls.scrollSensitivity = 24f;
                VScroll(left, ls, Skin.Pane, Skin.Edge);

                // Right: the head line (what is shown, shared by N) and the code.
                RectTransform right = Box(face, "source", Skin.Field, Vector2.zero, Vector2.one, new Vector2(ListW + 1, FootH + 1), new Vector2(0, -BarH - 1));
                st.Right = right;
                RectTransform head = Box(right, "head", Skin.Pane, new Vector2(0, 1), Vector2.one, new Vector2(0, -24f), Vector2.zero);
                st.Head = Text(head, "", 12, TextAlignmentOptions.MidlineLeft);
                st.Head.enableWordWrapping = false;
                st.Head.overflowMode = TextOverflowModes.Ellipsis;
                Fill(st.Head.rectTransform, 8, 0, -8, 0);
                RectTransform frame = Box(right, "frame", Color.clear, Vector2.zero, Vector2.one, Vector2.zero, new Vector2(0, -25f));
                RectTransform view = Box(frame, "view", Color.clear, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                view.gameObject.AddComponent<RectMask2D>();
                st.View = frame;
                st.Content = Sai.Node(view, "lines");
                st.Content.anchorMin = st.Content.anchorMax = new Vector2(0, 1); st.Content.pivot = new Vector2(0f, 1f);
                st.Content.anchoredPosition = Vector2.zero;
                var v = st.Content.gameObject.AddComponent<VerticalLayoutGroup>();
                v.padding = new RectOffset(6, 12, 6, 12); v.spacing = 0f;
                v.childControlWidth = v.childControlHeight = true; v.childForceExpandWidth = v.childForceExpandHeight = false;
                var fit = st.Content.gameObject.AddComponent<ContentSizeFitter>();
                fit.verticalFit = fit.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
                st.Scroll = view.gameObject.AddComponent<ScrollRect>();
                st.Scroll.content = st.Content; st.Scroll.viewport = view;
                st.Scroll.horizontal = true; st.Scroll.movementType = ScrollRect.MovementType.Clamped; st.Scroll.scrollSensitivity = 36f;
                VScroll(frame, st.Scroll, Skin.Pane, Skin.Edge);
                st.EditBox = Box(right, "edit", Skin.Field, Vector2.zero, Vector2.one, Vector2.zero, new Vector2(0, -25f));
                st.EditBox.gameObject.SetActive(false);
                MakeDiags(right);
                FillList();
            }

            private static UnityEngine.UI.Button BarBtn(RectTransform row, string label, System.Action click, float w)
            {
                UnityEngine.UI.Button b = Sai.Btn(row, label, click, w);
                LayoutElement le = b.GetComponent<LayoutElement>();
                le.minHeight = le.preferredHeight = 24f; le.flexibleWidth = 0;
                return b;
            }

            private static void UpdateButtons()
            {
                if (st == null || st.CopyBtn == null) return;
                bool proj = st.ProjId != null;
                st.CopyBtn.gameObject.SetActive(proj && OwnFiles() == 0);
                st.SaveBtn.gameObject.SetActive(proj && st.Files.Count > 0);
                st.SaveBtn.interactable = st.Dirty;
                st.DnSpyBtn.gameObject.SetActive(st.FileSel < 0);
                st.BuildBtn.gameObject.SetActive(proj && st.Files.Count > 0);
                bool compile = CodeLib.CanCompile;
                probeShown = CodeLib.CompileChecked;
                st.BuildBtn.interactable = compile && !CodeBuild.Busy;
                Tips.Set(st.BuildBtn, compile
                    ? "Compile this project's code (Ctrl+B while typing): saves the shown file, lists errors below; a clean build writes " + CodeBuild.AssemblyName(st.ProjId ?? "") + ".dll to its bin folder"
                    : CodeLib.NoCompile("Build"));
                Tips.Set(st.CopyBtn, compile
                    ? "Copy " + st.Id + "'s config and the components only it adds into this project, renamed for " + st.ProjId + ", to edit (compiling them comes next)"
                    : CodeLib.NoCompile("the code copy (renamed through Roslyn)"));
                st.CopyBtn.interactable = compile;
                Tips.Set(st.SaveBtn, "Write the shown file into the project's working copy (Ctrl+S while typing); File > Save packs it into the .kstudio");
            }

            /// <summary>Copy code into project: CodeClone.Make for the open building project.</summary>
            private static void CopyCode()
            {
                if (st == null || st.ProjId == null) return;
                Foot("copying " + st.Id + " (read source, rename, check)...");
                string name = null;
                string def = System.IO.Path.Combine(System.IO.Path.Combine(st.ProjRoot, KanimClones.Dir), st.ProjId + ".txt");
                try
                {
                    foreach (string raw in System.IO.File.ReadAllLines(def))
                        if (raw.StartsWith("name=", StringComparison.Ordinal)) name = raw.Substring(5).Trim();
                }
                catch (Exception) { }
                string why;
                string line = null;
                try { why = CodeClone.Make(st.ProjRoot, st.ProjName, st.Id, name, out line); }
                catch (Exception e) { LiveLog.Write("studio code: copy: " + e); why = e.Message; }
                if (why != null) { Foot("not copied: " + why); return; }
                st.Files = ProjFiles();
                FillList();
                UpdateButtons();
                if (st.Files.Count > 0) PickFile(0);
                Foot(line);
                KanimStudio.Last = "Building code: " + line;
            }

            /// <summary>Shows project file <paramref name="k"/> in the editor (a second click past unsaved edits drops them).</summary>
            private static void PickFile(int k)
            {
                if (st == null || k < 0 || k >= st.Files.Count) return;
                if (!LeaveEdits()) return;
                string path = st.Files[k];
                string text;
                try { text = System.IO.File.ReadAllText(path); }
                catch (Exception e) { Foot("read " + path + ": " + e.Message); return; }
                st.FileSel = k; st.Sel = -1;
                FillList();
                st.Head.text = CodeGame.IsEdit(path)
                    ? System.IO.Path.GetFileName(path) + "  -  the game's code, edited for " + st.ProjId + " (the mode line says which buildings; Build applies it live)"
                    : System.IO.Path.GetFileName(path) + "  -  this project's copy, editable  (" + path + ")";
                // TextMeshPro draws one mesh per text: past ~12000 characters a field runs out of vertices.
                if (text.Length > MaxEdit)
                {
                    ShowEditor(false);
                    ShowLines(text);
                    Foot($"{text.Length} characters: too long to edit here (over {MaxEdit}); edit {path} in any editor, then reopen");
                    UpdateButtons();
                    return;
                }
                ShowEditor(true);
                if (st.Editor == null) MakeEditor();
                st.Editor.SetTextWithoutNotify(text.Replace("\r\n", "\n"));
                st.Dirty = false;
                UpdateButtons();
                Foot($"{text.Split('\n').Length} lines; type to edit, Ctrl+S or Save file writes it");
            }

            private const int MaxEdit = 12000;

            private static void ShowEditor(bool on)
            {
                st.EditBox.gameObject.SetActive(on);
                st.View.gameObject.SetActive(!on);
            }

            // The line number column: wide
            // enough for 4 digits at size 12; numbers stop at MaxGutterLines (one TMP mesh, see MaxEdit).
            private const float GutterW = 44f;
            private const int MaxGutterLines = 2000;
            private static bool gutterHooked;

            private static void MakeEditor()
            {
                // Left: the line numbers, in their own mask, the read-only view's grey (ShowLines), right-aligned; Gutter
                // keeps them on the text's lines as it scrolls.
                RectTransform gut = Box(st.EditBox, "lines", Skin.Pane, Vector2.zero, new Vector2(0, 1), Vector2.zero, new Vector2(GutterW, 0));
                Box(gut, "edge", Skin.Edge, new Vector2(1, 0), Vector2.one, new Vector2(-1, 0), Vector2.zero);
                RectTransform gview = Box(gut, "view", Color.clear, Vector2.zero, Vector2.one, new Vector2(2, 6), new Vector2(-7, -6));
                gview.gameObject.AddComponent<RectMask2D>();
                TextMeshProUGUI num = Text(gview, "", 12, TextAlignmentOptions.TopRight);
                Fill(num.rectTransform, 0, 0, 0, 0);
                num.richText = false;
                num.enableWordWrapping = false;
                num.overflowMode = TextOverflowModes.Overflow;
                num.color = new Color32(0x8C, 0x8C, 0x8C, 0xFF);
                st.Lines = num;
                st.LinesOf = null;
                st.LineCount = 0;
                RectTransform area = Box(st.EditBox, "area", Skin.Field, Vector2.zero, Vector2.one, new Vector2(GutterW + 6, 6), new Vector2(-6, -6));
                area.gameObject.AddComponent<RectMask2D>();
                TextMeshProUGUI t = Text(area, "", 12, TextAlignmentOptions.TopLeft);
                Fill(t.rectTransform, 0, 0, 0, 0);
                t.richText = false;
                t.enableWordWrapping = false;
                var input = st.EditBox.gameObject.AddComponent<TMP_InputField>();
                input.textViewport = area;
                input.textComponent = t;
                if (Localization.FontAsset != null) input.fontAsset = Localization.FontAsset;
                input.lineType = TMP_InputField.LineType.MultiLineNewline;
                input.richText = false;
                input.onFocusSelectAll = false; // a click or an error-row jump puts the caret, it never selects everything
                input.scrollSensitivity = 36f;
                input.caretWidth = 2;
                input.customCaretColor = true;
                input.caretColor = Skin.Ink;
                input.selectionColor = Skin.Sel;
                KanimStudioScreen.MakeCaret(input);
                input.onValueChanged.AddListener(_ => { if (st == null || st.Dirty) return; st.Dirty = true; UpdateButtons(); Foot("unsaved edits: Ctrl+S or Save file"); });
                st.Editor = input;
                // The numbers share the text's font, size and line height, so line n of each sits on the same row.
                num.font = t.font;
                num.fontSize = t.fontSize;
                num.lineSpacing = t.lineSpacing;
                if (!gutterHooked) { Canvas.willRenderCanvases += Gutter; gutterHooked = true; }
            }

            /// <summary>Line numbers for the editor's text, moved with it. TMP_InputField scrolls by moving its text component
            /// (AdjustTextPositionRelativeToViewport, and the caret follow inside the canvas rebuild), so the column copies that
            /// vertical offset. It runs in Canvas.willRenderCanvases after the UI rebuild, so the numbers never lag a frame.</summary>
            private static void Gutter()
            {
                try
                {
                    if (st == null || st.Editor == null || st.Lines == null || !st.Lines.isActiveAndEnabled) return;
                    string text = st.Editor.text;
                    if (!object.ReferenceEquals(text, st.LinesOf))
                    {
                        st.LinesOf = text;
                        int n = 1;
                        for (int i = 0; i < text.Length; i++) if (text[i] == '\n') n++;
                        if (n != st.LineCount)
                        {
                            st.LineCount = n;
                            int shown = Math.Min(n, MaxGutterLines);
                            var sb = new StringBuilder(shown * 5);
                            for (int i = 1; i <= shown; i++) { if (i > 1) sb.Append('\n'); sb.Append(i); }
                            st.Lines.text = sb.ToString();
                        }
                    }
                    float y = st.Editor.textComponent.rectTransform.anchoredPosition.y;
                    RectTransform rt = st.Lines.rectTransform;
                    if (rt.anchoredPosition.y != y) rt.anchoredPosition = new Vector2(0f, y);
                }
                catch (Exception e)
                {
                    // Never let one throw into the canvas rebuild event; the column just stops following.
                    LiveLog.Write("studio code: line numbers: " + e);
                    Canvas.willRenderCanvases -= Gutter;
                    gutterHooked = false;
                }
            }

            /// <summary>Ctrl+S in the editor and Save file: the shown file written (the old text kept by KanimBackup).</summary>
            public static void SaveFile()
            {
                if (st == null || st.Editor == null || st.FileSel < 0 || st.FileSel >= st.Files.Count) return;
                string path = st.Files[st.FileSel];
                try
                {
                    KanimBackup.Before(path);
                    System.IO.File.WriteAllText(path, st.Editor.text);
                }
                catch (Exception e) { Foot("write " + path + ": " + e.Message); return; }
                st.Dirty = false; st.DropArmed = false;
                UpdateButtons();
                Foot("wrote " + System.IO.Path.GetFileName(path) + "; File > Save (Ctrl+S on the canvas) packs it into " + st.ProjName + ".kstudio");
                LiveLog.Write("studio code: wrote " + path + " (" + st.Editor.text.Length + " chars)");
            }

            /// <summary>True when the shown file may be left: no unsaved edits, or a second try after the warning.</summary>
            private static bool LeaveEdits()
            {
                if (st == null || !st.Dirty || st.DropArmed) { if (st != null) { st.Dirty = false; st.DropArmed = false; } return true; }
                st.DropArmed = true;
                Foot("unsaved edits in " + System.IO.Path.GetFileName(st.Files[st.FileSel]) + ": Save file, or do that again to drop them");
                return false;
            }

            private static void ShowLines(string text)
            {
                for (int i = st.Content.childCount - 1; i >= 0; i--) UnityEngine.Object.Destroy(st.Content.GetChild(i).gameObject);
                CodeLexer.Palette pal = Theme.Dark ? CodeLexer.Dark : CodeLexer.Light;
                string[] lines = text.Replace("\r\n", "\n").Split('\n');
                bool inBlock = false;
                var sb = new StringBuilder();
                for (int i = 0; i < lines.Length; i++)
                {
                    sb.Append("<color=#8C8C8C>").Append((i + 1).ToString().PadLeft(5)).Append("</color>  ");
                    sb.Append(CodeLexer.Line(lines[i].Replace("\t", "    "), pal, ref inBlock));
                    if ((i + 1) % ChunkLines == 0 || i == lines.Length - 1) { Chunk(sb); sb.Length = 0; }
                    else sb.Append('\n');
                }
                st.Content.anchoredPosition = Vector2.zero;
                st.Scroll.verticalNormalizedPosition = 1f;
                st.Scroll.horizontalNormalizedPosition = 0f;
            }

            private static string Label(CodeScan.Part p)
            {
                if (p.Role == "config") return p.Type.Name + "   (its config)";
                string shared = p.UsedBy <= 1 ? "this building only" : "shared by " + p.UsedBy + " buildings";
                return (p.Role == "def" ? p.Type.FullName.Replace('+', '.') : p.Type.Name) + "   (" + shared + ")";
            }

            private static void FillList()
            {
                for (int i = st.List.childCount - 1; i >= 0; i--) UnityEngine.Object.Destroy(st.List.GetChild(i).gameObject);
                if (st.ProjId != null)
                {
                    Heading(OwnFiles() > 0 ? st.ProjId + "'s own code (editable)" : st.ProjId + ": no code copy yet (Copy code into project)");
                    bool gameHead = false;
                    for (int i = 0; i < st.Files.Count; i++)
                    {
                        int k = i;
                        if (CodeGame.IsEdit(st.Files[i]) && !gameHead) { Heading("Game code edited for " + st.ProjId); gameHead = true; }
                        UnityEngine.UI.Button b = Sai.Btn(st.List, System.IO.Path.GetFileName(st.Files[i]), () => PickFile(k), ListW - 12f, k == st.FileSel);
                        LayoutElement ble = b.GetComponent<LayoutElement>(); ble.minHeight = ble.preferredHeight = 22f; // a bare Sai.Btn in a VList is 0 px high
                        TextMeshProUGUI bt = b.GetComponentInChildren<TextMeshProUGUI>();
                        if (bt != null) { bt.enableWordWrapping = false; bt.overflowMode = TextOverflowModes.Ellipsis; bt.alignment = TextAlignmentOptions.MidlineLeft; }
                        Tips.Set(b, st.Files[i]);
                    }
                    Heading("The game's " + st.Id + " (read-only)");
                }
                for (int i = 0; i < st.Parts.Count; i++)
                {
                    if (i == 1) Heading("Added by its config");
                    int k = i;
                    CodeScan.Part p = st.Parts[i];
                    UnityEngine.UI.Button b = Sai.Btn(st.List, Label(p), () => Pick(k), ListW - 12f, k == st.Sel);
                    LayoutElement ble = b.GetComponent<LayoutElement>(); ble.minHeight = ble.preferredHeight = 22f; // a bare Sai.Btn in a VList is 0 px high
                    TextMeshProUGUI bt = b.GetComponentInChildren<TextMeshProUGUI>();
                    if (bt != null) { bt.enableWordWrapping = false; bt.overflowMode = TextOverflowModes.Ellipsis; bt.alignment = TextAlignmentOptions.MidlineLeft; }
                    Tips.Set(b, p.Type.FullName + (p.Via.Length > 0 ? ", added in " + p.Via : "") + ": click to show its code");
                    if (k == st.Sel && st.Members.Count > 0)
                    {
                        // a shared component's members, each a click away from an edit for this building.
                        TextMeshProUGUI mh = Text(st.List, "Edit for " + st.ProjId + " only:", 11, TextAlignmentOptions.MidlineLeft);
                        mh.color = Skin.Faint;
                        mh.gameObject.AddComponent<LayoutElement>().preferredHeight = 16f;
                        for (int m = 0; m < st.Members.Count; m++)
                        {
                            int mk = m;
                            UnityEngine.UI.Button mb = Sai.Btn(st.List, "   " + st.Members[m].Label, () => EditMember(mk), ListW - 12f);
                            LayoutElement mle = mb.GetComponent<LayoutElement>(); mle.minHeight = mle.preferredHeight = 20f;
                            TextMeshProUGUI mt = mb.GetComponentInChildren<TextMeshProUGUI>();
                            if (mt != null) { mt.enableWordWrapping = false; mt.overflowMode = TextOverflowModes.Ellipsis; mt.alignment = TextAlignmentOptions.MidlineLeft; mt.fontSize = 11f; }
                            Tips.Set(mb, "Edit " + st.MembersTop.Name + "." + st.Members[m].Label + " for " + st.ProjId + ": copies it into the project's game code edits; Build runs it at once");
                        }
                    }
                }
                TextMeshProUGUI note = Text(st.List, "Every building also has the 17 base template components (KPrefabID, Operational, Prioritizable, ...): not listed. A shared component's members can be edited for this building only (where this runtime can compile).", 11, TextAlignmentOptions.TopLeft);
                note.color = Skin.Faint;
                note.enableWordWrapping = true;
                note.gameObject.AddComponent<LayoutElement>().preferredHeight = 54f;
            }

            private static void Heading(string text)
            {
                TextMeshProUGUI gh = Text(st.List, text, 12, TextAlignmentOptions.MidlineLeft);
                gh.fontStyle = FontStyles.Bold;
                gh.enableWordWrapping = false;
                gh.overflowMode = TextOverflowModes.Ellipsis;
                gh.gameObject.AddComponent<LayoutElement>().preferredHeight = 20f;
            }

            private static void Pick(int k)
            {
                if (st == null || k < 0 || k >= st.Parts.Count) return;
                if (!LeaveEdits()) return;
                st.Sel = k; st.FileSel = -1;
                ShowEditor(false);
                CodeScan.Part p = st.Parts[k];
                string text = CodeSource.Of(p.Type, out string why, out long ms);
                // a shared component of a studio building project lists its editable members under it.
                st.Members = new List<CodeGame.Member>();
                st.MembersTop = null; st.MembersText = null;
                if (st.ProjId != null && text != null && p.Role != "config" && p.UsedBy > 1 && CodeLib.CanCompile)
                {
                    try { st.Members = CodeGame.MembersOf(text); st.MembersTop = CodeSource.Top(p.Type); st.MembersText = text; }
                    catch (Exception e) { LiveLog.Write("studio code: members of " + p.Type.Name + ": " + e); }
                }
                FillList();
                UpdateButtons();
                for (int i = st.Content.childCount - 1; i >= 0; i--) UnityEngine.Object.Destroy(st.Content.GetChild(i).gameObject);
                Type top = CodeSource.Top(p.Type);
                string sharedLine = p.Role == "config" ? "its config class" : p.UsedBy <= 1 ? "added by this building's config only" : "shared by " + p.UsedBy + " buildings" + (st.ProjId != null && CodeLib.CanCompile ? ": pick a member on the left to edit it for " + st.ProjId + " only" : "");
                st.Head.text = top.FullName.Replace('+', '.') + (top != p.Type ? " (holds " + p.Type.Name + ")" : "") + "  -  " + sharedLine;
                if (text == null)
                {
                    Chunk(new StringBuilder("<noparse>" + (why ?? "no text") + "</noparse>"));
                    Foot("could not reconstruct source: " + why);
                    return;
                }
                CodeLexer.Palette pal = Theme.Dark ? CodeLexer.Dark : CodeLexer.Light;
                string[] lines = text.Replace("\r\n", "\n").Split('\n');
                bool inBlock = false;
                var sb = new StringBuilder();
                for (int i = 0; i < lines.Length; i++)
                {
                    sb.Append("<color=#8C8C8C>").Append((i + 1).ToString().PadLeft(5)).Append("</color>  ");
                    sb.Append(CodeLexer.Line(lines[i].Replace("\t", "    "), pal, ref inBlock));
                    if ((i + 1) % ChunkLines == 0 || i == lines.Length - 1) { Chunk(sb); sb.Length = 0; }
                    else sb.Append('\n');
                }
                st.Content.anchoredPosition = Vector2.zero;
                st.Scroll.verticalNormalizedPosition = 1f;
                st.Scroll.horizontalNormalizedPosition = 0f;
                UpdateDnSpy();
                Foot($"{lines.Length} lines, {(ms > 0 ? "reconstructed in " + ms + " ms" : "from the current source cache")}; {st.Note}");
            }

            private static void Chunk(StringBuilder sb)
            {
                TextMeshProUGUI t = Text(st.Content, "<mspace=0.6em>" + sb + "</mspace>", 12, TextAlignmentOptions.TopLeft);
                t.richText = true;
                t.enableWordWrapping = false;
                t.overflowMode = TextOverflowModes.Overflow;
            }

            private const float DiagH = 130f;

            /// <summary>The error list: hidden until a build; under the code, rows sorted errors first.</summary>
            private static void MakeDiags(RectTransform right)
            {
                st.DiagBox = Box(right, "errors", Skin.Pane, Vector2.zero, new Vector2(1, 0), Vector2.zero, new Vector2(0, DiagH));
                RectTransform view = Box(st.DiagBox, "view", Color.clear, Vector2.zero, Vector2.one, new Vector2(0, 0), new Vector2(0, -1));
                view.gameObject.AddComponent<RectMask2D>();
                st.DiagList = Sai.Node(view, "rows");
                st.DiagList.anchorMin = new Vector2(0, 1); st.DiagList.anchorMax = Vector2.one; st.DiagList.pivot = new Vector2(0.5f, 1f);
                st.DiagList.offsetMin = st.DiagList.offsetMax = Vector2.zero;
                Sai.VList(st.DiagList, 4, 1f);
                st.DiagList.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
                var sr = view.gameObject.AddComponent<ScrollRect>();
                sr.content = st.DiagList; sr.viewport = view;
                sr.horizontal = false; sr.movementType = ScrollRect.MovementType.Clamped; sr.scrollSensitivity = 24f;
                VScroll(st.DiagBox, sr, Skin.Pane, Skin.Edge);
                ShowDiags(false);
            }

            private static void ShowDiags(bool on)
            {
                st.DiagBox.gameObject.SetActive(on);
                float bottom = on ? DiagH + 1f : 0f;
                st.View.offsetMin = new Vector2(st.View.offsetMin.x, bottom);
                st.EditBox.offsetMin = new Vector2(st.EditBox.offsetMin.x, bottom);
            }

            /// <summary>Build (Ctrl+B in the editor): the shown file saved, then CodeBuild on a worker thread.</summary>
            public static void Build()
            {
                if (st == null || st.ProjId == null || st.Files.Count == 0) return;
                if (CodeBuild.Busy) { Foot("a build is already running"); return; }
                if (st.Dirty) SaveFile();
                if (st.Dirty) return; // the save failed: its reason is on the foot line
                string id = st.ProjId;
                string why = CodeBuild.Start(st.ProjRoot, id, r => Built(id, r));
                if (why != null) { Foot("not built: " + why); return; }
                UpdateButtons();
                Foot("compiling " + CodeBuild.AssemblyName(id) + "... (the first build of a session takes a few seconds)");
            }

            /// <summary>Fix access: the shown file saved, every CS0122 site
            /// rewritten on a worker thread, the files written, the shown file reloaded, then Build.</summary>
            private static void FixAccess()
            {
                if (st == null || st.ProjId == null || st.Files.Count == 0) return;
                if (CodeBuild.Busy) { Foot("a build is already running"); return; }
                if (st.Dirty) SaveFile();
                if (st.Dirty) return;
                string id = st.ProjId;
                string why = CodeBuild.StartFix(st.ProjRoot, id, r => Fixed(id, r));
                if (why != null) { Foot("not fixed: " + why); return; }
                UpdateButtons();
                Foot("fixing access in " + CodeBuild.AssemblyName(id) + "...");
            }

            private static void Fixed(string id, CodeBuild.FixResult r)
            {
                KanimStudio.Last = "Building code: " + r.Line;
                if (st == null || st.ProjId != id) return;
                string shown = st.FileSel >= 0 && st.FileSel < st.Files.Count ? st.Files[st.FileSel] : null;
                st.Files = ProjFiles();
                FillList();
                int k = shown != null ? st.Files.IndexOf(shown) : -1;
                st.Dirty = false; st.DropArmed = false;
                PickFile(k >= 0 ? k : 0); // the rewritten text is what the editor shows
                UpdateButtons();
                st.FixNote = r.Line;
                Foot(r.Line);
                if (r.Fixed > 0) Build(); // its result replaces the error list
                else FillDiags();
            }

            private static void Built(string id, CodeBuild.Result r)
            {
                KanimStudio.Last = "Building code: " + r.Line;
                if (st == null || st.ProjId != id) return; // the screen was closed or shows another building meanwhile
                st.Build = r;
                UpdateButtons();
                FillDiags();
                Foot(r.Line);
            }

            private static void FillDiags()
            {
                for (int i = st.DiagList.childCount - 1; i >= 0; i--) UnityEngine.Object.Destroy(st.DiagList.GetChild(i).gameObject);
                CodeBuild.Result r = st.Build;
                if (r == null) { ShowDiags(false); return; }
                ShowDiags(true);
                TextMeshProUGUI head = Text(st.DiagList, (r.Ok ? "Built: " : "Build failed: ") + r.Errors + " error(s), " + r.Warnings + " warning(s)"
                    + (r.Diags.Count > 0 ? "  -  click a row to go to its line" : ""), 12, TextAlignmentOptions.MidlineLeft);
                head.fontStyle = FontStyles.Bold;
                head.enableWordWrapping = false;
                head.gameObject.AddComponent<LayoutElement>().preferredHeight = 18f;
                if (st.FixNote != null)
                {
                    TextMeshProUGUI fn = Text(st.DiagList, st.FixNote, 12, TextAlignmentOptions.MidlineLeft);
                    fn.enableWordWrapping = false; fn.overflowMode = TextOverflowModes.Ellipsis; fn.richText = false;
                    fn.gameObject.AddComponent<LayoutElement>().preferredHeight = 18f;
                }
                int access = 0;
                foreach (CodeBuild.Diag d in r.Diags) if (d.Id == "CS0122") access++;
                if (access > 0)
                {
                    // KleiAccess: one click rewrites every CS0122 site to a Harmony accessor, then builds.
                    // Its own 24 px row: Sai.Btn sizes only a width, and the list (Sai.VList controls the height, forces the
                    // width) made it 0 px high and full width, a label nothing could click.
                    RectTransform fxRow = Sai.HRow(st.DiagList, 24f);
                    UnityEngine.UI.Button fx = Sai.Btn(fxRow, "Fix access (" + access + ")", FixAccess, 160f);
                    fx.interactable = CodeLib.CanCompile && !CodeBuild.Busy;
                    Tips.Set(fx, "Rewrite each private or internal game member this code uses (" + access + " error(s) tagged needs KleiAccess) to a Harmony accessor in KleiAccess.cs, then build again");
                }
                foreach (CodeBuild.Diag d in r.Diags)
                {
                    CodeBuild.Diag row = d;
                    UnityEngine.UI.Button b = Sai.Btn(st.DiagList, row.ToString(), () => Jump(row), 2000f);
                    LayoutElement le = b.GetComponent<LayoutElement>();
                    if (le != null) { le.minHeight = le.preferredHeight = 20f; le.flexibleWidth = 1f; le.preferredWidth = -1f; le.minWidth = 0f; }
                    TextMeshProUGUI bt = b.GetComponentInChildren<TextMeshProUGUI>();
                    if (bt != null)
                    {
                        bt.richText = false;
                        bt.enableWordWrapping = false; bt.overflowMode = TextOverflowModes.Ellipsis; bt.alignment = TextAlignmentOptions.MidlineLeft;
                        bt.fontSize = 12f;
                        bt.color = row.Error ? new Color(0.90f, 0.35f, 0.30f) : new Color(0.85f, 0.65f, 0.20f);
                    }
                    Tips.Set(b, row.ToString());
                }
            }

            /// <summary>An error row's click: its file shown, the caret on its line and column.</summary>
            private static void Jump(CodeBuild.Diag d)
            {
                if (st == null || d.File == null) return;
                int k = st.Files.FindIndex(f => System.IO.Path.GetFileName(f) == d.File);
                if (k < 0) { Foot(d.File + " is not in this project's code folder any more"); return; }
                if (k != st.FileSel) { PickFile(k); if (st.FileSel != k) return; }
                if (st.Editor == null || !st.EditBox.gameObject.activeSelf)
                {
                    // A file too long for the editor is shown read-only in lines: scroll to the line.
                    int n = Mathf.Max(1, System.IO.File.ReadAllLines(st.Files[k]).Length);
                    st.Scroll.verticalNormalizedPosition = Mathf.Clamp01(1f - (d.Line - 1f) / n);
                    Foot(d.ToString());
                    return;
                }
                string text = st.Editor.text;
                int at = 0, line = 1;
                while (line < d.Line && at < text.Length) { int nl = text.IndexOf('\n', at); if (nl < 0) { at = text.Length; break; } at = nl + 1; line++; }
                int end = text.IndexOf('\n', at);
                if (end < 0) end = text.Length;
                at = Mathf.Min(at + Mathf.Max(0, d.Col - 1), end);
                // The field takes the caret once it is active: ActivateInputField lands on the next frame, so Tick places it.
                st.Editor.ActivateInputField();
                st.JumpAt = at; st.JumpLen = 0; st.JumpFrames = 3;
                Foot(d.ToString());
            }

            /// <summary>From KanimStudioScreen.Update: a pending error-row jump placed once the editor is active.</summary>
            public static void Tick()
            {
                // The compile probe answers on a worker thread: redraw the buttons once it has (they were off meanwhile).
                if (st != null && !probeShown && CodeLib.CompileChecked) UpdateButtons();
                if (st == null || st.JumpAt < 0 || st.Editor == null) return;
                if (!st.Editor.isFocused && --st.JumpFrames > 0) return;
                int at = Mathf.Clamp(st.JumpAt, 0, st.Editor.text.Length);
                st.JumpAt = -1;
                st.Editor.stringPosition = at;
                st.Editor.caretPosition = at;
                st.Editor.selectionAnchorPosition = st.Editor.selectionFocusPosition = at;
                st.Editor.ForceLabelUpdate();
            }

            private static void Foot(string line)
            {
                if (st?.Foot != null) st.Foot.text = line;
            }

            private static void UpdateDnSpy()
            {
                string blocked = DnSpy.Blocked(ToolPaths.Exe(ToolPaths.DnSpy));
                st.DnSpyBtn.interactable = blocked == null;
                Tips.Set(st.DnSpyBtn, blocked ?? "Open the shown class in dnSpy (Others > Options > Code), on its metadata token");
            }

            private static void OpenDnSpy()
            {
                if (st == null || st.Sel < 0) return;
                Type t = st.Parts[st.Sel].Type;
                string why = DnSpy.Open(ToolPaths.Exe(ToolPaths.DnSpy), t, out string line);
                Foot(why == null ? "dnSpy: " + line : "dnSpy: " + why);
            }
        }
    }
}
