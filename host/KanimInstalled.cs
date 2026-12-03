using System;
using System.IO;
using System.Linq;
using OniFramework.Studio;

namespace OniLiveDev
{
    /// <summary>Filesystem-only installed content. Call Snapshot after successful RegisterLive on the Unity thread.
    /// Each generation is a complete mod-shaped root: the clone, chart, ports, art and code keep their normal paths.
    /// No ONI static caches or Unity objects are changed here.</summary>
    internal static class KanimInstalled
    {
        private static readonly object gate = new object();

        internal static bool IsInstalled(string modRoot, string id)
        {
            lock (gate) return KanimClones.InstalledRootOf(StoreRoot(), id) != null;
        }

        internal static string Snapshot(string modRoot, string kanim)
        {
            lock (gate)
            {
                string temporary = null, pointerTemp = null;
                try
                {
                    if (!Safe(kanim)) return "Snapshot requires a bare kanim name.";
                    string id = KanimClones.IdOf(kanim);
                    if (!Safe(id)) return "Snapshot requires a valid building ID.";
                    string clone = Path.Combine(modRoot, KanimClones.Dir, id + ".txt");
                    if (!File.Exists(clone)) return "Snapshot definition is missing: " + clone;
                    // The caller owns successful registration; refuse a different kanim's editable definition.
                    if (!File.ReadAllLines(clone).Any(l => l.Trim() == "kanim=" + kanim ||
                        (l.Contains("=") && l.Substring(0, l.IndexOf('=')).Trim() == "kanim" &&
                         l.Substring(l.IndexOf('=') + 1).Trim() == kanim)))
                        return "Snapshot definition does not name " + kanim + ".";
                    string store = Path.Combine(StoreRoot(), KanimClones.InstalledDir, id);
                    Directory.CreateDirectory(store);
                    string generation = "g-" + Guid.NewGuid().ToString("N");
                    temporary = Path.Combine(store, ".tmp-" + generation);
                    Directory.CreateDirectory(temporary);
                    File.WriteAllText(Path.Combine(temporary, "source-root"), Path.GetFullPath(modRoot));
                    CopyFile(clone, Path.Combine(temporary, KanimClones.Dir, id + ".txt"));
                    string logic = LogicGraphFiles.PathFor(clone);
                    if (File.Exists(logic)) CopyFile(logic, LogicGraphFiles.PathFor(Path.Combine(temporary, KanimClones.Dir, id + ".txt")));
                    string anim = Path.Combine(modRoot, "anim");
                    bool hasArt = false;
                    if (Directory.Exists(anim))
                        foreach (string group in Directory.GetDirectories(anim).OrderBy(x => x, StringComparer.Ordinal))
                        {
                            string source = Path.Combine(group, kanim);
                            if (!Directory.Exists(source)) continue;
                            // A successful registration must have an independently loadable art triplet.
                            if (!Directory.GetFiles(source, "*_anim.bytes").Any() ||
                                !Directory.GetFiles(source, "*_build.bytes").Any() ||
                                !Directory.GetFiles(source, "*.png").Any())
                                throw new IOException("Incomplete animation folder: " + source);
                            CopyDirectory(source, Path.Combine(temporary, "anim", Path.GetFileName(group), kanim));
                            hasArt = true;
                        }
                    if (!hasArt) throw new IOException("No project art for " + kanim + ".");
                    string ports = KanimPorts.PathOf(modRoot, kanim);
                    if (File.Exists(ports)) CopyFile(ports, KanimPorts.PathOf(temporary, kanim));
                    string code = Code.CodeClone.DirOf(modRoot, id);
                    if (Directory.Exists(code)) CopyDirectory(code, Code.CodeClone.DirOf(temporary, id));

                    // Rename a completed directory before publishing its pointer. A crash before the pointer
                    // switch leaves the old generation intact; abandoned .tmp/g-* folders are never booted.
                    Directory.Move(temporary, Path.Combine(store, generation));
                    temporary = null;
                    pointerTemp = Path.Combine(store, ".current-" + Guid.NewGuid().ToString("N"));
                    using (var file = new FileStream(pointerTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(generation);
                        file.Write(bytes, 0, bytes.Length);
                        file.Flush(true);
                    }
                    string current = Path.Combine(store, "current");
                    if (File.Exists(current)) File.Replace(pointerTemp, current, null);
                    else File.Move(pointerTemp, current);
                    pointerTemp = null;
                    // Keep prior generations: this process may still reference their clone/chart/code paths.
                    return null;
                }
                catch (Exception e) { return "Installed snapshot failed: " + e.Message; }
                finally
                {
                    try { if (temporary != null && Directory.Exists(temporary)) Directory.Delete(temporary, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    try { if (pointerTemp != null && File.Exists(pointerTemp)) File.Delete(pointerTemp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }

        internal static string Uninstall(string modRoot, string id)
        {
            lock (gate)
            {
                try
                {
                    if (!Safe(id)) return "Uninstall requires a bare building ID.";
                    string dir = Path.Combine(StoreRoot(), KanimClones.InstalledDir, id);
                    if (!Directory.Exists(dir)) return null;
                    // Hide atomically before deleting. The editable project is deliberately independent.
                    string removed = Path.Combine(StoreRoot(), KanimClones.InstalledDir, ".removed-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(dir, removed);
                    Directory.Delete(removed, true);
                    return null;
                }
                catch (Exception e) { return "Installed snapshot uninstall failed: " + e.Message; }
            }
        }

        // modRoot in the API is the editable source root, which DeleteProject moves wholesale.
        // LiveLog.Init receives UserMod2.path: storage belongs to that enabled host mod, never to work/<name>.
        private static string StoreRoot()
        {
            if (string.IsNullOrEmpty(LiveLog.FilePath)) throw new InvalidOperationException("LiveDev host is not initialized.");
            return Path.GetDirectoryName(LiveLog.FilePath);
        }

        private static bool Safe(string value) => !string.IsNullOrEmpty(value) &&
            !value.StartsWith(".", StringComparison.Ordinal) && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
            value.IndexOf('/') < 0 && value.IndexOf('\\') < 0;

        private static void CopyFile(string source, string target)
        {
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Snapshot cannot copy a linked file: " + source);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(source, target);
        }

        private static void CopyDirectory(string source, string target)
        {
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Snapshot cannot copy a linked directory: " + source);
            Directory.CreateDirectory(target);
            foreach (string file in Directory.GetFiles(source)) CopyFile(file, Path.Combine(target, Path.GetFileName(file)));
            foreach (string dir in Directory.GetDirectories(source)) CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }
}
