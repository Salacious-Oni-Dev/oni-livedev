using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using OniLiveDev.Code;

namespace OniLiveDev
{
    internal sealed partial class KanimStudioScreen
    {
        /// <summary>File > Export animation to GIF...: a
        /// "Save GIF as" box with the path (the last GIF folder, else kanim-studio/gif, and &lt;kanim&gt;_&lt;bank&gt;.gif),
        /// Browse... for the Windows Save dialog (NativeSave), Save and Cancel. A typed path that exists asks once more.</summary>
        private void AskGif()
        {
            if (KanimStudio.Name == null) { KanimStudio.Last = "no kanim open"; Refresh(); return; }
            if (KanimPaint.Unsaved) { KanimStudio.Last = "GIF export: save (Ctrl+S) or undo the paint strokes first: the GIF is drawn from the saved kanim"; Refresh(); return; }
            RectTransform body = Column(Popup("Save GIF as", 190));
            Text(body, "The " + (KanimStudio.PreviewBank ?? "shown") + " animation of " + KanimStudio.Name + ", looping, as a GIF file:", 14, TextAlignmentOptions.Left)
                .gameObject.AddComponent<LayoutElement>().preferredHeight = 20;
            TMP_InputField path = Input(body, KanimStudio.GifDefaultPath());
            TextMeshProUGUI note = Text(body, NativeSave.Available == null ? "Browse... opens the Windows Save dialog." : NativeSave.Available, 12, TextAlignmentOptions.Left);
            note.color = Skin.Faint;
            note.gameObject.AddComponent<LayoutElement>().preferredHeight = 18;
            RectTransform buttons = Box(body, "buttons", Skin.Face, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            buttons.gameObject.AddComponent<LayoutElement>().preferredHeight = 30;
            var row = buttons.gameObject.AddComponent<HorizontalLayoutGroup>();
            row.spacing = 6; row.childForceExpandWidth = false;
            string confirmed = null;
            GameObject box = popup;
            void SaveTo(string p, bool asked)
            {
                p = (p ?? "").Trim();
                if (p.Length == 0) { note.text = "type a file path, or Browse..."; return; }
                if (!p.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) p += ".gif";
                if (!asked && File.Exists(p) && confirmed != p)
                {
                    confirmed = p;
                    note.text = Path.GetFileName(p) + " exists: Save again to replace it";
                    return;
                }
                string why = KanimStudio.ExportGif(p);
                LiveLog.Write("studio screen: GIF to " + p + ": " + (why ?? "ok") + " / " + KanimStudio.Last);
                if (why == null) ClosePopup(); else note.text = why;
                Refresh();
            }
            Button(buttons, "Save", () => SaveTo(path.text, false));
            Button(buttons, "Browse...", () =>
            {
                note.text = "the Save dialog is open on the Windows desktop...";
                string why = NativeSave.SaveAs("Save GIF", path.text, "GIF image (*.gif)|*.gif", chosen =>
                {
                    if (popup != box || box == null) return; // the box was closed meanwhile
                    if (chosen == null) { note.text = NativeSave.LastError ?? "cancelled"; return; }
                    path.text = chosen;
                    SaveTo(chosen, true); // the dialog asked about replacing already
                });
                if (why != null) note.text = why;
            }, 90f);
            Button(buttons, "Cancel", ClosePopup);
        }
    }

    /// <summary>The Windows Save dialog for a studio export: PowerShell's WinForms
    /// SaveFileDialog, started as powershell.exe from PATH. Where this process writes paths with '/', the paths go
    /// through the wslpath converter when one answers. It runs on a worker thread; <see cref="Tick"/>
    /// (KanimStudioScreen.Update) hands the answer to the main thread. When powershell.exe does not start, its error
    /// is reported and the path is typed.</summary>
    internal static class NativeSave
    {
        private static readonly Queue<System.Action> done = new Queue<System.Action>();
        private static int open;

        public static string LastError;

        private const string Exe = "powershell.exe";

        /// <summary>Null unless the last start of powershell.exe failed, else its error (shown in place of the Browse
        /// hint). Each Browse tries again.</summary>
        public static string Available => startFailed == null ? null : "The Save dialog did not start (" + startFailed + "): type the path.";

        private static string startFailed;

        /// <summary>Opens the dialog at <paramref name="start"/> (folder + file name). <paramref name="answer"/> gets the
        /// chosen path in this game's form, or null (cancelled or failed: <see cref="LastError"/>), on the main thread.
        /// Returns why it did not open, else null.</summary>
        public static string SaveAs(string title, string start, string filter, System.Action<string> answer)
        {
            if (Interlocked.CompareExchange(ref open, 1, 0) != 0) return "a Save dialog is already open on the Windows desktop";
            string exe = Exe;
            var t = new Thread(() =>
            {
                string result = null, err = null;
                try { result = Run(exe, title, start, filter, out err); }
                catch (Exception e) { err = e.Message; }
                lock (done) done.Enqueue(() => { LastError = err; answer(result); });
                Interlocked.Exchange(ref open, 0);
            }) { IsBackground = true, Name = "studio-save-dialog" };
            t.Start();
            return null;
        }

        /// <summary>From KanimStudioScreen.Update: the dialog's answer, if it came.</summary>
        public static void Tick()
        {
            if (done.Count == 0) return;
            System.Action a;
            lock (done) a = done.Count > 0 ? done.Dequeue() : null;
            try { a?.Invoke(); }
            catch (Exception e) { LiveLog.Write("studio save dialog: " + e); }
        }

        private static string Q(string s) => "'" + (s ?? "").Replace("'", "''") + "'";

        private static string Run(string exe, string title, string start, string filter, out string err)
        {
            err = null;
            string dir = null, file = null;
            try
            {
                string full = Path.GetFullPath(string.IsNullOrWhiteSpace(start) ? "." : start.Trim());
                dir = Path.GetDirectoryName(full);
                file = Path.GetFileName(full);
                if (dir != null) Directory.CreateDirectory(dir);
            }
            catch (Exception) { }
            bool slash = Path.DirectorySeparatorChar == '/';
            if (slash && dir != null) dir = DnSpy.WslPath(dir, out string _) ?? dir;
            string script =
                "$ProgressPreference = 'SilentlyContinue'\n" + // else first-use module progress lands in redirected output as CLIXML
                "Add-Type -AssemblyName System.Windows.Forms\n" +
                // the dialog opened behind the game (a process started from WSL may
                // not take the foreground). A shown, invisible, topmost owner form keeps its modal dialog on top.
                "$f = New-Object System.Windows.Forms.Form\n" +
                "$f.TopMost = $true; $f.ShowInTaskbar = $false; $f.Opacity = 0; $f.FormBorderStyle = 'None'\n" +
                "$f.StartPosition = 'CenterScreen'; $f.Size = New-Object System.Drawing.Size(1, 1)\n" +
                "$f.Show(); $f.Activate()\n" +
                "$d = New-Object System.Windows.Forms.SaveFileDialog\n" +
                "$d.Title = " + Q(title) + "; $d.Filter = " + Q(filter) + "; $d.AddExtension = $true; $d.OverwritePrompt = $true\n" +
                (dir != null ? "$d.InitialDirectory = " + Q(dir) + "\n" : "") +
                (!string.IsNullOrEmpty(file) ? "$d.FileName = " + Q(file) + "\n" : "") +
                "if ($d.ShowDialog($f) -eq [System.Windows.Forms.DialogResult]::OK) { [Console]::Out.Write($d.FileName) }\n";
            string enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var psi = new ProcessStartInfo(exe, "-NoProfile -STA -NonInteractive -EncodedCommand " + enc)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            };
            string chosen;
            LiveLog.Write("studio save dialog: opened (" + title + ", " + start + ")");
            Process started;
            try { started = Process.Start(psi); }
            catch (Exception e) { startFailed = exe + ": " + e.Message; err = "the Save dialog did not start: " + startFailed; return null; }
            startFailed = null;
            using (Process p = started)
            {
                chosen = p.StandardOutput.ReadToEnd().Trim();
                string e = p.StandardError.ReadToEnd().Trim();
                p.WaitForExit();
                if (p.ExitCode != 0) { err = "the Save dialog failed: " + (e.Length > 0 ? e : "exit " + p.ExitCode); return null; }
            }
            LiveLog.Write("studio save dialog: " + (chosen.Length == 0 ? "cancelled" : "chose " + chosen));
            if (chosen.Length == 0) return null; // cancelled
            if (!slash || !(chosen.Length >= 3 && chosen[1] == ':')) return chosen;
            string local = DnSpy.WslPath(chosen, out string werr, toLinux: true);
            if (local == null) err = "wslpath -u " + chosen + ": " + werr;
            return local;
        }
    }
}
