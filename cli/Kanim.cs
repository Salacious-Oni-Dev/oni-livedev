using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace OniDev;

/// <summary>
/// The CLI half of kanim live reload. The watched folder is the mod's own anim/. KMod.Mod.LoadAnimation reads every anim/&lt;any&gt;/&lt;Name&gt;/ folder at
/// boot, so a change under one of them is a change to "&lt;Name&gt;_kanim". When a folder has been
/// quiet for 250 ms and its files hold still across one more 100 ms look (a half-written triplet
/// is never staged), and its bytes differ from the last ones sent, the folder is copied to
/// staging/kanim/&lt;Name&gt;/&lt;gen&gt;/ and the host is asked to reload it. The host decides
/// between a pixel-only reload and a new generation.
/// </summary>
public sealed class KanimWatch : IDisposable
{
    private const int KeepStaged = 2;

    private readonly Project p;
    private readonly HostClient host;
    private readonly Reporter rep;
    private readonly string animDir;
    private readonly FileSystemWatcher fsw;
    private readonly ConcurrentQueue<(DateTime at, string folder)> events = new();
    private readonly Dictionary<string, (DateTime first, DateTime last)> pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> lastHash = new(StringComparer.Ordinal);

    public static string AnimDir(Project p) => Path.Combine(p.Dir, "anim");
    public static string StagingRoot(Project p) => Path.Combine(p.ModsDir, "OniLiveDev", "staging", "kanim");

    public KanimWatch(Project p, HostClient host, Reporter rep)
    {
        this.p = p;
        this.host = host;
        this.rep = rep;
        animDir = AnimDir(p);
        // Prime with what is on disk now: that is what the game loaded at boot (or the last
        // deploy), so only a change after this point reloads.
        foreach (string folder in Folders(animDir))
            lastHash[folder] = Hash(folder);
        fsw = new FileSystemWatcher(animDir) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
        void On(string path)
        {
            string folder = FolderOf(path);
            if (folder != null) events.Enqueue((DateTime.Now, folder));
        }
        fsw.Changed += (_, e) => On(e.FullPath);
        fsw.Created += (_, e) => On(e.FullPath);
        fsw.Renamed += (_, e) => On(e.FullPath);
        fsw.Deleted += (_, e) => On(e.FullPath);
        fsw.EnableRaisingEvents = true;
    }

    public int Count => lastHash.Count;

    public void Dispose() => fsw.Dispose();

    /// <summary>anim/&lt;group&gt;/&lt;Name&gt;/&lt;file&gt; maps to the folder anim/&lt;group&gt;/&lt;Name&gt;; anything else is not a kanim.</summary>
    private string FolderOf(string path)
    {
        string[] parts = Path.GetRelativePath(animDir, path).Split(Path.DirectorySeparatorChar);
        if (parts.Length < 2 || parts[0] == ".." ) return null;
        return Path.Combine(animDir, parts[0], parts[1]);
    }

    private static IEnumerable<string> Folders(string animDir) =>
        Directory.Exists(animDir) ? Directory.GetDirectories(animDir).SelectMany(Directory.GetDirectories) : Enumerable.Empty<string>();

    private static List<FileInfo> Files(string folder) =>
        Directory.Exists(folder)
            ? new DirectoryInfo(folder).GetFiles().Where(f => !f.Name.StartsWith("._") && (f.Extension == ".png" || f.Extension == ".bytes"))
                .OrderBy(f => f.Name, StringComparer.Ordinal).ToList()
            : new List<FileInfo>();

    private static string Hash(string folder)
    {
        using var md5 = MD5.Create();
        foreach (FileInfo f in Files(folder))
        {
            byte[] name = System.Text.Encoding.UTF8.GetBytes(f.Name + "\0");
            md5.TransformBlock(name, 0, name.Length, null, 0);
            byte[] data = File.ReadAllBytes(f.FullName);
            md5.TransformBlock(data, 0, data.Length, null, 0);
        }
        md5.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(md5.Hash!).ToLowerInvariant();
    }

    /// <summary>Called from the watch loop every ~50 ms, on the loop's thread.</summary>
    public void Poll()
    {
        while (events.TryDequeue(out var ev))
            pending[ev.folder] = pending.TryGetValue(ev.folder, out var w) ? (w.first, ev.at) : (ev.at, ev.at);
        foreach (string folder in pending.Keys.ToList())
        {
            (DateTime first, DateTime last) = pending[folder];
            if ((DateTime.Now - last).TotalMilliseconds < 250) continue;
            if (!Stable(folder))
            {
                pending[folder] = (first, DateTime.Now);
                continue;
            }
            pending.Remove(folder);
            Send(folder, first);
        }
    }

    private static bool Stable(string folder)
    {
        var a = Files(folder).Select(f => (f.Name, f.Length, f.LastWriteTimeUtc)).ToList();
        Thread.Sleep(100);
        var b = Files(folder).Select(f => (f.Name, f.Length, f.LastWriteTimeUtc)).ToList();
        return a.SequenceEqual(b);
    }

    /// <summary>Stage one folder and ask the host to reload it. Returns true when the host applied it.</summary>
    public bool Send(string folder, DateTime trigger, bool force = false)
    {
        string name = Path.GetFileName(folder);
        List<FileInfo> files = Files(folder);
        bool hasAnim = files.Any(f => f.Name.EndsWith("_anim.bytes")), hasBuild = files.Any(f => f.Name.EndsWith("_build.bytes"));
        if (!hasAnim || !hasBuild || !files.Any(f => f.Extension == ".png"))
        {
            rep.Line("kanim_incomplete", $"kanim {name}: waiting for a full triplet (_anim.bytes, _build.bytes, .png)", ("name", name));
            return false;
        }
        string hash = Hash(folder);
        if (!force && lastHash.TryGetValue(folder, out string prev) && prev == hash)
        {
            rep.Detail($"  kanim {name}: bytes unchanged, nothing to send");
            return false;
        }

        string gen = "g" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        string stagedRoot = Path.Combine(StagingRoot(p), name);
        string staged = Path.Combine(stagedRoot, gen);
        Directory.CreateDirectory(staged);
        foreach (FileInfo f in files)
            File.Copy(f.FullName, Path.Combine(staged, f.Name), overwrite: true);
        foreach (string old in Directory.GetDirectories(stagedRoot).OrderByDescending(d => d, StringComparer.Ordinal).Skip(KeepStaged))
        {
            try { Directory.Delete(old, recursive: true); } catch (IOException) { }
        }

        (JsonElement? json, string raw, string error) = host.Get($"/livedev/kanim?name={Uri.EscapeDataString(name)}&gen={Uri.EscapeDataString(gen)}");
        double latency = (DateTime.Now - trigger).TotalMilliseconds;
        if (json == null)
        {
            rep.Line("kanim_unreachable", $"kanim {name}: host not reachable ({error}); the next save retries", ("name", name));
            return false;
        }
        JsonElement v = json.Value;
        string result = v.TryGetProperty("result", out JsonElement r) ? r.GetString() : "?";
        bool ok = v.TryGetProperty("ok", out JsonElement o) && o.GetBoolean();
        if (ok) lastHash[folder] = hash;
        string reason = v.TryGetProperty("reason", out JsonElement re) && re.ValueKind == JsonValueKind.String ? re.GetString() : null;
        string detail = result switch
        {
            "PIXELS" => "pixels repainted in place",
            "SWAPPED" or "PARTIAL" => $"new generation {Num(v, "generations")}, {Num(v, "swapped")} swapped, {Num(v, "redirected")} redirected, {Num(v, "failed")} failed",
            _ => reason ?? raw,
        };
        rep.Line("kanim_" + result.ToLowerInvariant(), $"kanim {name}: {result} in {latency:F0} ms save->live ({detail})" + (ok && reason != null ? " WARNING " + reason : ""),
            ("name", name), ("gen", gen), ("result", result), ("latency_ms", Math.Round(latency, 1)), ("verdict", v));
        if (v.TryGetProperty("notes", out JsonElement notes) && notes.ValueKind == JsonValueKind.Array)
            foreach (JsonElement n in notes.EnumerateArray()) rep.Line("kanim_note", "  " + n.GetString(), ("name", name));
        return ok;
    }

    private static string Num(JsonElement v, string key) => v.TryGetProperty(key, out JsonElement e) ? e.ToString() : "?";
}
