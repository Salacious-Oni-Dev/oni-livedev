using System.Collections.Concurrent;
using System.Text.Json;

namespace OniDev;

/// <summary>
/// oni-dev: the LiveDev command line.
///
///   oni-dev watch  &lt;project&gt;    watch **/*.cs; on save: build, guard, pin, stage, hot-reload;
///                              and anim/*/&lt;Name&gt;/ (kanim live reload: pixels in place, else a new generation)
///   oni-dev kanim  &lt;project&gt; &lt;Name&gt;   send one kanim folder now, changed or not
///   oni-dev reload &lt;project&gt;    one reload now
///   oni-dev build  &lt;project&gt;    the dev build only (what gets deployed as the BOOT DLL); prints md5
///   oni-dev check  &lt;project&gt;    build + guard against the boot DLL; touches neither staging nor the game
///   oni-dev status | patches [--mod ID] | assemblies | errors [--since N]
///   oni-dev selftest &lt;project&gt;  offline: the guard and the rewriter against the test mod's variants
///
/// Options: --json (one JSON object per line), --quiet (no per-method lines), --host IP,
/// --port N (9790), --mods DIR (KMod dev mods folder; or ONI_LIVEDEV_MODS), --lib DIR (the game's
/// assemblies; or ONI_LIVEDEV_LIB). ONI_GAME_ROOT supplies both from a game install.
/// --mode b|a (b, the default: redirect changed methods of live components; a: refuse them).
/// </summary>
public static class Program
{
    public static int Main(string[] argv)
    {
        try
        {
            return Run(argv);
        }
        catch (UsageException e)
        {
            Console.Error.WriteLine("oni-dev: " + e.Message);
            return 2;
        }
    }

    private sealed class Opts
    {
        public string Command;
        public string Target;
        public bool Json;
        public bool Quiet;
        public string Host;
        public int Port = 9790;
        public string Mods;
        public string Lib;
        public string Mod;
        public long Since;
        public string Extra;
    }

    private static Opts Parse(string[] argv)
    {
        var o = new Opts();
        var pos = new List<string>();
        for (int i = 0; i < argv.Length; i++)
        {
            string a = argv[i];
            string Next() => i + 1 < argv.Length ? argv[++i] : throw new UsageException(a + " needs a value");
            switch (a)
            {
                case "--json": o.Json = true; break;
                case "--quiet": o.Quiet = true; break;
                case "--host": o.Host = Next(); break;
                case "--port": o.Port = int.Parse(Next()); break;
                case "--mods": o.Mods = Next(); break;
                case "--lib": o.Lib = Next(); break;
                case "--mod": o.Mod = Next(); break;
                case "--since": o.Since = long.Parse(Next()); break;
                case "--mode":
                    string mode = Next();
                    if (mode != "a" && mode != "b") throw new UsageException("--mode is a or b");
                    Pipeline.ModeB = mode == "b";
                    break;
                case "-h": case "--help": o.Command = "help"; break;
                default:
                    if (a.StartsWith("--")) throw new UsageException("unknown option " + a);
                    pos.Add(a);
                    break;
            }
        }
        o.Command ??= pos.Count > 0 ? pos[0] : "help";
        o.Target = pos.Count > 1 ? pos[1] : null;
        o.Extra = pos.Count > 2 ? pos[2] : null;
        return o;
    }

    private static int Run(string[] argv)
    {
        Opts o = Parse(argv);
        var rep = new Reporter(o.Json, !o.Quiet);
        switch (o.Command)
        {
            case "help":
                Console.WriteLine("usage: oni-dev watch|reload|build|check|selftest <project> | status | patches [--mod ID] | assemblies | errors [--since N]");
                Console.WriteLine("       options: --json --quiet --host IP --port N --mods DIR --lib DIR --mode b|a");
                return 0;
            case "status":
            case "assemblies":
                return Query(o, "/livedev/" + o.Command);
            case "patches":
                return Query(o, "/livedev/patches" + (o.Mod != null ? "?mod=" + Uri.EscapeDataString(o.Mod) : ""));
            case "errors":
                return Query(o, "/livedev/errors?since=" + o.Since);
            case "build":
            {
                Project p = Need(o);
                Builder.Result b = Builder.Build(p, restore: true);
                if (!b.Ok)
                {
                    foreach (string e in b.Errors) Console.WriteLine(e);
                    if (b.RawTail != null) Console.WriteLine(b.RawTail);
                    return 1;
                }
                Console.WriteLine($"built {p.BuiltDll} ({b.Ms / 1000:F1} s) md5 {Pipeline.Md5(p.BuiltDll)}");
                Console.WriteLine($"deploy as the BOOT DLL: {p.BootDll}");
                return 0;
            }
            case "check":
            {
                Project p = Need(o);
                if (!File.Exists(p.BootDll))
                    throw new UsageException($"no boot DLL at {p.BootDll}: deploy the DLL `oni-dev build` made there first (check compares against it)");
                Builder.Result b = Builder.Build(p, restore: true);
                if (!b.Ok)
                {
                    foreach (string e in b.Errors) Console.WriteLine(e);
                    return 1;
                }
                using var resolver = new Mono.Cecil.DefaultAssemblyResolver();
                resolver.AddSearchDirectory(p.LibDir);
                var rp = new Mono.Cecil.ReaderParameters { AssemblyResolver = resolver, InMemory = true };
                using var boot = Mono.Cecil.ModuleDefinition.ReadModule(p.BootDll, rp);
                using var next = Mono.Cecil.ModuleDefinition.ReadModule(p.BuiltDll, rp);
                GuardResult g = Guard.Check(boot, next, null, Pipeline.ModeB);
                PrintGuard(g);
                return g.Ok ? 0 : 1;
            }
            case "reload":
            {
                Project p = Need(o);
                using var host = new HostClient(o.Host, o.Port, o.Mods);
                return Pipeline.Run(p, host, rep, DateTime.Now, null, restore: true) ? 0 : 1;
            }
            case "watch":
                return Watch(Need(o), o, rep);
            case "kanim":
            {
                Project p = Need(o);
                if (o.Extra == null) throw new UsageException("kanim needs <project> <Name> (an anim/*/<Name>/ folder)");
                string folder = Directory.Exists(KanimWatch.AnimDir(p))
                    ? Directory.GetDirectories(KanimWatch.AnimDir(p)).Select(g => Path.Combine(g, o.Extra)).FirstOrDefault(Directory.Exists)
                    : null;
                if (folder == null) throw new UsageException($"no anim/*/{o.Extra}/ under {p.Dir}");
                using var host = new HostClient(o.Host, o.Port, o.Mods);
                using var kw = new KanimWatch(p, host, rep);
                return kw.Send(folder, DateTime.Now, force: true) ? 0 : 1;
            }
            case "selftest":
                return SelfTest.Run(Need(o));
            default:
                throw new UsageException("unknown command " + o.Command + " (try help)");
        }
    }

    private static Project Need(Opts o)
    {
        if (o.Target == null) throw new UsageException(o.Command + " needs a <project> (a mod directory or .csproj)");
        return Project.Load(o.Target, o.Mods, o.Lib);
    }

    private static void PrintGuard(GuardResult g)
    {
        foreach (string w in g.Warnings) Console.WriteLine("warning: " + w);
        foreach (string r in g.Refusals) Console.WriteLine("REFUSE  " + r);
        foreach (string m in g.Changed) Console.WriteLine("changed " + m);
        foreach (string m in g.Added) Console.WriteLine("added   " + m);
        foreach (string m in g.Removed) Console.WriteLine("removed " + m);
        foreach (string m in g.Partial.Distinct()) Console.WriteLine("partial " + m);
        foreach (RedirectTarget r in g.Plan.Targets) Console.WriteLine("redirect " + r.FullName + (r.Pinned ? "" : " (non-pinned, called from boot code)"));
        foreach (HoistTarget h in g.Plan.Hoists) Console.WriteLine("hoist   " + h.FullName);
        Console.WriteLine(g.Ok ? "guard: OK" : "guard: REFUSED (restart ONI to apply)");
    }

    private static int Query(Opts o, string route)
    {
        using var host = new HostClient(o.Host, o.Port, o.Mods);
        (JsonElement? json, string raw, string error) = host.Get(route);
        if (error != null)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        Console.WriteLine(o.Json || json == null
            ? raw
            : JsonSerializer.Serialize(json.Value, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    /// <summary>
    /// The watch loop. A burst of file events (an editor's save-rename-delete dance, or an
    /// agent writing three files) is debounced into ONE reload, 250 ms after the last event. Saves that
    /// arrive while a reload runs queue exactly one more. The trigger time is the FIRST event of
    /// the burst, so the reported save→active latency includes the debounce.
    /// </summary>
    private static int Watch(Project p, Opts o, Reporter rep)
    {
        using var host = new HostClient(o.Host, o.Port, o.Mods);
        rep.Line("watching", $"Watching: {p.Dir}/**/*.cs  (mod {p.StaticId}, boot {p.BootDll})");
        (JsonElement? ping, _, string err) = host.Get("/livedev/ping");
        if (ping != null)
            rep.Line("detected", $"ONI detected ({host.BaseUrl}, host {ping.Value.GetProperty("host").GetString()}, frame {ping.Value.GetProperty("frame").GetInt32()}).");
        else
            rep.Line("not_detected", $"ONI not reachable yet: {err} Reloads will retry.");

        using KanimWatch kanim = Directory.Exists(KanimWatch.AnimDir(p)) ? new KanimWatch(p, host, rep) : null;
        if (kanim != null)
            rep.Line("watching_kanim", $"Watching: {KanimWatch.AnimDir(p)}/*/<Name>/  ({kanim.Count} kanim folders)");

        var events = new ConcurrentQueue<(DateTime at, string file)>();
        using var fsw = new FileSystemWatcher(p.Dir, "*.cs") { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
        void On(string path)
        {
            string rel = Path.GetRelativePath(p.Dir, path);
            if (rel.StartsWith("bin" + Path.DirectorySeparatorChar) || rel.StartsWith("obj" + Path.DirectorySeparatorChar))
                return;
            events.Enqueue((DateTime.Now, rel));
        }
        fsw.Changed += (_, e) => On(e.FullPath);
        fsw.Created += (_, e) => On(e.FullPath);
        fsw.Renamed += (_, e) => On(e.FullPath);
        fsw.Deleted += (_, e) => On(e.FullPath);
        fsw.EnableRaisingEvents = true;

        bool restored = false;
        using var stop = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
        DateTime? first = null;
        DateTime last = DateTime.MinValue;
        var files = new List<string>();
        while (!stop.IsSet)
        {
            while (events.TryDequeue(out var ev))
            {
                first ??= ev.at;
                last = ev.at;
                if (!files.Contains(ev.file)) files.Add(ev.file);
            }
            if (first != null && (DateTime.Now - last).TotalMilliseconds >= 250)
            {
                DateTime trigger = first.Value;
                string which = string.Join(", ", files);
                first = null;
                files.Clear();
                Pipeline.Run(p, host, rep, trigger, which, restore: !restored);
                restored = true;
                continue;
            }
            kanim?.Poll();
            stop.Wait(50);
        }
        rep.Line("stopped", "Stopped watching.");
        return 0;
    }
}
