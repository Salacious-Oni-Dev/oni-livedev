using System;
using System.IO;

namespace OniLiveDev
{
    /// <summary>
    /// One log, two sinks: Player.log (through Klei's Debug.Log, prefixed "[LiveDev]") and a
    /// dedicated livedev.log in the host's mod folder. The agent reads the dedicated file from WSL at
    /// a fixed path, without grepping a 100 MB Player.log. The verdict lines start with
    /// "LIVEDEV-VERDICT", the shape of the rig archive's RIG-VERDICT lines.
    /// </summary>
    internal static class LiveLog
    {
        private static readonly object gate = new object();
        private static string path;

        public static string FilePath => path;

        public static void Init(string hostDir)
        {
            path = Path.Combine(hostDir, "livedev.log");
        }

        /// <summary>
        /// Takes a screenshot to <paramref name="file"/> and returns the log text for it. A player
        /// with no graphics device (--headless, -nographics) renders nothing and its capture
        /// writes no file (the host renderer skips the capture), so then the text says SKIPPED instead
        /// of naming a file that will never exist.
        /// </summary>
        public static string Screenshot(string file)
        {
            if (UnityEngine.SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                return "screenshot SKIPPED (no graphics device; nothing written to " + file + ")";
            UnityEngine.ScreenCapture.CaptureScreenshot(file);
            return "screenshot " + file;
        }

        public static void Write(string line)
        {
            Debug.Log("[LiveDev] " + line);
            if (path == null)
                return;
            string stamped = System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + line + Environment.NewLine;
            lock (gate)
            {
                try { File.AppendAllText(path, stamped); }
                catch (Exception) { /* a log write must never break a reload */ }
            }
        }
    }
}
