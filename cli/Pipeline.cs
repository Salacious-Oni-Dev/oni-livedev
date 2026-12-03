using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mono.Cecil;

namespace OniDev;

/// <summary>
/// One reload, end to end: build → guard → rename+pin → verify → stage → host.
/// Every early exit leaves the running game untouched, and says so ("Previous version remains
/// active."). The per-stage timings are printed and appended to bin/livedev/latency.jsonl, which gives
/// the save→active latency.
/// </summary>
public static class Pipeline
{
    /// <summary>Mode B (redirect changed boot methods, the default) or Mode A
    /// (strict: refuse any body change of a live pinned type). Set by --mode.</summary>
    public static bool ModeB = true;

    public static bool Run(Project p, HostClient host, Reporter rep, DateTime trigger, string changedFile, bool restore)
    {
        var t = new Dictionary<string, double>();
        var sw = Stopwatch.StartNew();
        if (changedFile != null)
            rep.Line("changed", $"{changedFile} changed", ("file", changedFile));

        rep.Line("compiling", "Compiling...");
        Builder.Result b = Builder.Build(p, restore);
        t["build"] = b.Ms;
        if (!b.Ok)
        {
            rep.Line("compile_failed", "Compilation failed", ("ms", Math.Round(b.Ms)));
            foreach (string e in b.Errors) rep.Line("error", "  " + ShortenError(e, p.Dir), ("text", e));
            if (b.RawTail != null) rep.Line("error", b.RawTail, ("text", b.RawTail));
            rep.Line("kept", "Previous version remains active.");
            Record(p, trigger, "COMPILE_FAILED", t, null);
            return false;
        }
        rep.Line("compiled", $"Compilation successful ({b.Ms / 1000:F1} s)", ("ms", Math.Round(b.Ms)));

        if (!File.Exists(p.BootDll))
        {
            rep.Line("refused", $"No boot DLL at {p.BootDll}: deploy the mod (oni-dev build) and start ONI with it first. Nothing staged.");
            Record(p, trigger, "NO_BOOT", t, null);
            return false;
        }

        sw.Restart();
        GuardResult g;
        Guid bootMvid;
        using (var resolver = new DefaultAssemblyResolver())
        {
            resolver.AddSearchDirectory(p.LibDir);
            var rp = new ReaderParameters { AssemblyResolver = resolver, InMemory = true };
            using ModuleDefinition boot = ModuleDefinition.ReadModule(p.BootDll, rp);
            using ModuleDefinition next = ModuleDefinition.ReadModule(p.BuiltDll, rp);
            using ModuleDefinition prev = File.Exists(p.PreviousDll) ? ModuleDefinition.ReadModule(p.PreviousDll, rp) : null;
            bootMvid = boot.Mvid;
            g = Guard.Check(boot, next, prev, ModeB);
        }
        t["guard"] = sw.Elapsed.TotalMilliseconds;
        foreach (string w in g.Warnings) rep.Line("warning", "  warning: " + w, ("text", w));
        if (!g.Ok)
        {
            rep.Line("refused", "Reload REFUSED: restart ONI to apply. Previous version remains active.");
            foreach (string r in g.Refusals) rep.Line("refusal", "  " + r, ("text", r));
            Record(p, trigger, "REFUSED", t, null);
            return false;
        }

        int n = NextVersion(p);
        string copyName = $"{p.AssemblyName}-ld{n}";
        string copyPath = Path.Combine(p.WorkDir, "copies", copyName + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(copyPath));

        sw.Restart();
        int removed;
        List<string> manifest;
        using (var resolver = new DefaultAssemblyResolver())
        {
            resolver.AddSearchDirectory(p.LibDir);
            using ModuleDefinition next = ModuleDefinition.ReadModule(p.BuiltDll, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
            AssemblyNameDefinition bootName;
            using (ModuleDefinition boot = ModuleDefinition.ReadModule(p.BootDll, new ReaderParameters { AssemblyResolver = resolver, InMemory = true }))
                bootName = boot.Assembly.Name;
            try
            {
                manifest = Redirects.Emit(next, g.Plan);
                removed = Rewriter.Rewrite(next, bootName, copyName);
                next.Write(copyPath);
            }
            catch (Exception e)
            {
                rep.Line("refused", "Reload REFUSED: the pin rewrite failed (" + e.Message + "). Previous version remains active.");
                Record(p, trigger, "REWRITE_FAILED", t, null);
                return false;
            }
        }
        List<string> problems = Rewriter.Verify(copyPath, p.BootDll, p.LibDir);
        t["rewrite"] = sw.Elapsed.TotalMilliseconds;
        if (problems.Count > 0)
        {
            rep.Line("refused", "Reload REFUSED: the rewritten copy references boot members that do not exist. Previous version remains active.");
            foreach (string pr in problems) rep.Line("refusal", "  " + pr, ("text", pr));
            Record(p, trigger, "VERIFY_FAILED", t, null);
            return false;
        }

        sw.Restart();
        Directory.CreateDirectory(p.StagingDir);
        string staged = Path.Combine(p.StagingDir, copyName + ".dll");
        File.Copy(copyPath, staged, overwrite: true);
        t["stage"] = sw.Elapsed.TotalMilliseconds;

        rep.Line("applying",
            $"Applying: {g.Changed.Count} changed, {g.Added.Count} added, {g.Removed.Count} removed method(s); {removed} pinned type(s) bound to the boot assembly",
            ("changed", g.Changed), ("added", g.Added), ("removed", g.Removed), ("pinned", removed), ("copy", copyName));
        foreach (string m in g.Changed) rep.Detail("  ~ " + m);
        foreach (string m in g.Added) rep.Detail("  + " + m);
        foreach (string m in g.Removed) rep.Detail("  - " + m);
        foreach (string m in g.Partial.Distinct()) rep.Line("partial", "  partial: " + m, ("text", m));
        foreach (RedirectTarget r in g.Plan.Targets)
            rep.Line("redirect", $"  redirect: {r.FullName} -> {r.CloneName}{(r.Pinned ? "" : " (non-pinned, called from boot code)")}",
                ("method", r.FullName), ("clone", r.CloneName), ("pinned", r.Pinned));
        foreach (HoistTarget h in g.Plan.Hoists)
            rep.Line("hoist", $"  hoisted: {h.FullName} -> {h.CloneName}", ("method", h.FullName), ("clone", h.CloneName));

        sw.Restart();
        string q = $"/livedev/reload?mod={Uri.EscapeDataString(p.StaticId)}&file={Uri.EscapeDataString(copyName + ".dll")}" +
                   $"&copy={Uri.EscapeDataString(copyName)}&boot_mvid={bootMvid}&v={n}";
        (JsonElement? json, string raw, string error) = host.Get(q);
        t["host_roundtrip"] = sw.Elapsed.TotalMilliseconds;
        if (error != null || json == null)
        {
            rep.Line("not_delivered", "Reload NOT delivered: " + (error ?? raw) + " Previous version remains active.");
            Record(p, trigger, "NOT_DELIVERED", t, null);
            return false;
        }
        JsonElement v = json.Value;
        string result = v.TryGetProperty("result", out JsonElement res) ? res.GetString() : "?";
        double apply = v.TryGetProperty("apply_ms", out JsonElement am) ? am.GetDouble() : double.NaN;
        t["host_apply"] = apply;
        double total = (DateTime.Now - trigger).TotalMilliseconds;
        t["save_to_active"] = total;
        string reason = v.TryGetProperty("reason", out JsonElement re) && re.ValueKind == JsonValueKind.String ? re.GetString() : null;
        int leaked = v.TryGetProperty("leaked", out JsonElement lk) ? lk.GetInt32() : -1;

        if (result == "APPLIED")
        {
            File.Copy(p.BuiltDll, p.PreviousDll, overwrite: true);
            int migrated = v.TryGetProperty("migrated", out JsonElement mg) ? mg.GetInt32() : 0;
            int patches = v.TryGetProperty("patches", out JsonElement pa) ? pa.GetInt32() : 0;
            int redirects = v.TryGetProperty("redirects", out JsonElement rd) ? rd.GetInt32() : 0;
            if (redirects != manifest.Count)
                rep.Line("warning", $"  warning: the copy carries {manifest.Count} redirect(s) but the host applied {redirects}", ("text", "redirect count mismatch"));
            rep.Line("applied",
                $"Hot reload successful ({copyName}: {patches} patch(es) live, {redirects} redirect(s), {migrated} static(s) carried, host apply {apply:F1} ms, save→active {total / 1000:F2} s, {leaked} copies loaded since ONI started)",
                ("result", result), ("copy", copyName), ("patches", patches), ("redirects", redirects), ("migrated", migrated), ("apply_ms", apply), ("save_to_active_ms", Math.Round(total)), ("leaked", leaked));
            if (v.TryGetProperty("reset", out JsonElement rs))
                foreach (JsonElement r in rs.EnumerateArray()) rep.Line("static_reset", "  static reset: " + r.GetString(), ("text", r.GetString()));
        }
        else
        {
            rep.Line(result.ToLowerInvariant(), $"Reload {result}: {reason}", ("result", result), ("reason", reason));
        }
        if (v.TryGetProperty("line", out JsonElement line))
            rep.Detail("  " + line.GetString());
        Record(p, trigger, result, t, copyName);
        return result == "APPLIED";
    }

    private static int NextVersion(Project p)
    {
        int max = 0;
        foreach (string dir in new[] { p.StagingDir, Path.Combine(p.WorkDir, "copies") })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (string f in Directory.GetFiles(dir, p.AssemblyName + "-ld*.dll"))
            {
                Match m = Regex.Match(Path.GetFileNameWithoutExtension(f), @"-ld(\d+)$");
                if (m.Success) max = Math.Max(max, int.Parse(m.Groups[1].Value));
            }
        }
        return max + 1;
    }

    private static string ShortenError(string e, string dir) =>
        e.Replace(dir + Path.DirectorySeparatorChar, "").Replace(dir, "");

    private static void Record(Project p, DateTime trigger, string result, Dictionary<string, double> t, string copy)
    {
        try
        {
            Directory.CreateDirectory(p.WorkDir);
            var row = new Dictionary<string, object>
            {
                ["at"] = trigger.ToString("o"),
                ["mod"] = p.StaticId,
                ["result"] = result,
                ["copy"] = copy,
            };
            foreach (var kv in t) row[kv.Key + "_ms"] = Math.Round(kv.Value, 1);
            File.AppendAllText(p.LatencyLog, JsonSerializer.Serialize(row) + "\n");
        }
        catch (Exception)
        {
            // timing records must never break a reload
        }
    }

    public static string Md5(string path)
    {
        using var md5 = MD5.Create();
        using FileStream fs = File.OpenRead(path);
        return Convert.ToHexString(md5.ComputeHash(fs)).ToLowerInvariant();
    }
}

/// <summary>
/// Human-readable output ("[14:32:01] Compiling..."), or with --json one JSON object per
/// line for an AI agent: {"t":"14:32:01.123","event":"compiled","msg":"...",...fields}.
/// </summary>
public sealed class Reporter
{
    private readonly bool json;
    private readonly bool verbose;
    public Reporter(bool json, bool verbose) { this.json = json; this.verbose = verbose; }

    public void Line(string evt, string msg, params (string key, object value)[] fields)
    {
        string now = DateTime.Now.ToString("HH:mm:ss");
        if (!json)
        {
            if (msg.StartsWith("  ")) Console.WriteLine(msg);
            else Console.WriteLine($"[{now}] {msg}");
            return;
        }
        var row = new Dictionary<string, object> { ["t"] = DateTime.Now.ToString("HH:mm:ss.fff"), ["event"] = evt, ["msg"] = msg.Trim() };
        foreach ((string k, object v) in fields) row[k] = v;
        Console.WriteLine(JsonSerializer.Serialize(row));
    }

    public void Detail(string msg)
    {
        if (!json && verbose) Console.WriteLine(msg);
    }
}
