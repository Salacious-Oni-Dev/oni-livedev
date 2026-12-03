using System.Diagnostics;
using System.Text.RegularExpressions;

namespace OniDev;

/// <summary>
/// Everything the CLI needs to know about one mod project, and where its pieces live:
///   csproj      the project to build (a directory holding exactly one *.csproj, or the file)
///   StaticId    mod.yaml's staticID: the Harmony id KMod's loader gives the mod, and the dev folder name
///   ModsDir     the KMod "dev" mods folder ONI loaded from
///   BootDll     the DLL ONI loaded at boot: ModsDir/&lt;StaticId&gt;/&lt;AssemblyName&gt;.dll
///   StagingDir  ModsDir/OniLiveDev/staging/&lt;StaticId&gt;: where the host reads copies from
///   WorkDir     bin/livedev under the project, local disk: build output and the previous build
/// </summary>
public sealed class Project
{
    /// <summary>
    /// The KMod "dev" mods folder: --mods, else ONI_LIVEDEV_MODS, else
    /// &lt;ONI_GAME_ROOT&gt;/DevData/OxygenNotIncluded/mods/dev (the oni-dev-environment layout).
    /// There is no built-in default: a guessed folder would stage reloads where the game never looks.
    /// </summary>
    public static string ResolveModsDir(string flag) =>
        flag ?? Env("ONI_LIVEDEV_MODS") ?? FromGameRoot("DevData", "OxygenNotIncluded", "mods", "dev")
        ?? throw new UsageException("no mods folder: pass --mods DIR or set ONI_LIVEDEV_MODS to the KMod \"dev\" mods folder the game loads from (or set ONI_GAME_ROOT to the game install)");

    /// <summary>
    /// The game's own assemblies, for reading and checking the DLLs: --lib, else ONI_LIVEDEV_LIB,
    /// else &lt;ONI_GAME_ROOT&gt;/OxygenNotIncluded_Data/Managed. No built-in default either.
    /// </summary>
    public static string ResolveLibDir(string flag) =>
        flag ?? Env("ONI_LIVEDEV_LIB") ?? FromGameRoot("OxygenNotIncluded_Data", "Managed")
        ?? throw new UsageException("no game assemblies: pass --lib DIR or set ONI_LIVEDEV_LIB to the folder holding Assembly-CSharp.dll and 0Harmony.dll (or set ONI_GAME_ROOT to the game install)");

    private static string Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    private static string FromGameRoot(params string[] parts) =>
        Env("ONI_GAME_ROOT") is string root ? Path.Combine(new[] { root }.Concat(parts).ToArray()) : null;

    public string Csproj { get; private set; }
    public string Dir { get; private set; }
    public string AssemblyName { get; private set; }
    public string StaticId { get; private set; }
    public string ModsDir { get; private set; }
    public string LibDir { get; private set; }
    public string ModFolder => Path.Combine(ModsDir, StaticId);
    public string BootDll => Path.Combine(ModFolder, AssemblyName + ".dll");
    public string StagingDir => Path.Combine(ModsDir, "OniLiveDev", "staging", StaticId);
    public string WorkDir => Path.Combine(Dir, "bin", "livedev");
    public string BuildOut => Path.Combine(WorkDir, "build");
    public string BuiltDll => Path.Combine(BuildOut, AssemblyName + ".dll");
    public string PreviousDll => Path.Combine(WorkDir, "previous.dll");
    public string LatencyLog => Path.Combine(WorkDir, "latency.jsonl");

    public static Project Load(string path, string modsDir, string libDir)
    {
        string csproj = path;
        if (Directory.Exists(path))
        {
            string[] found = Directory.GetFiles(path, "*.csproj");
            if (found.Length != 1)
                throw new UsageException($"{path} holds {found.Length} .csproj files; pass the one to build");
            csproj = found[0];
        }
        if (!File.Exists(csproj))
            throw new UsageException("no such project: " + path);
        csproj = Path.GetFullPath(csproj);
        string dir = Path.GetDirectoryName(csproj);

        string text = File.ReadAllText(csproj);
        Match an = Regex.Match(text, @"<AssemblyName>\s*([^<\s]+)\s*</AssemblyName>");
        string asmName = an.Success ? an.Groups[1].Value : Path.GetFileNameWithoutExtension(csproj);

        string modYaml = Path.Combine(dir, "mod.yaml");
        if (!File.Exists(modYaml))
            throw new UsageException("no mod.yaml next to " + csproj + " (the staticID is KMod's Harmony id, and the reload needs it)");
        Match sid = Regex.Match(File.ReadAllText(modYaml), @"^staticID:\s*""?([^""\r\n]+)""?\s*$", RegexOptions.Multiline);
        if (!sid.Success)
            throw new UsageException(modYaml + " has no staticID line");

        return new Project
        {
            Csproj = csproj,
            Dir = dir,
            AssemblyName = asmName,
            StaticId = sid.Groups[1].Value.Trim(),
            ModsDir = ResolveModsDir(modsDir),
            LibDir = ResolveLibDir(libDir),
        };
    }
}

public sealed class UsageException : Exception
{
    public UsageException(string message) : base(message) { }
}

/// <summary>
/// Runs the dev build: `dotnet build -c Debug -p:OniLiveDev=true` into WorkDir/build (an
/// external build). The build either succeeds and leaves a DLL, or fails and leaves the
/// compiler's own error lines. Nothing downstream ever sees a DLL from a failed build, so a broken
/// compile cannot replace the version running in ONI.
/// </summary>
public static class Builder
{
    public sealed class Result
    {
        public bool Ok;
        public double Ms;
        public List<string> Errors = new();
        public List<string> Warnings = new();
        public string RawTail;
    }

    public static string DotnetPath()
    {
        string env = Environment.GetEnvironmentVariable("DOTNET");
        if (!string.IsNullOrEmpty(env)) return env;
        string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "dotnet");
        return File.Exists(home) ? home : "dotnet";
    }

    public static Result Build(Project p, bool restore, string variant = null, string outDir = null)
    {
        var args = new List<string>
        {
            "build", p.Csproj, "-c", "Debug", "-p:OniLiveDev=true", "-nologo", "-v:q", "-clp:NoSummary",
            "-o", outDir ?? p.BuildOut,
        };
        if (!restore) args.Add("--no-restore");
        if (variant != null) args.Add("-p:LiveDevVariant=" + variant);
        // The same game assemblies the guard and the rewriter resolve against (Directory.Build.props).
        args.Add("-p:ModLibDir=" + p.LibDir.TrimEnd('/') + "/");

        var psi = new ProcessStartInfo(DotnetPath())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DOTNET_NOLOGO"] = "1";

        var sw = Stopwatch.StartNew();
        using Process proc = Process.Start(psi);
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        var r = new Result { Ms = sw.Elapsed.TotalMilliseconds };
        IEnumerable<string> lines = (stdout + "\n" + stderr).Split('\n').Select(l => l.TrimEnd('\r'));
        foreach (string l in lines)
        {
            if (Regex.IsMatch(l, @"(:|\s)error\s+[A-Z]+\d+:") && !r.Errors.Contains(l.Trim())) r.Errors.Add(l.Trim());
            else if (Regex.IsMatch(l, @"(:|\s)warning\s+[A-Z]+\d+:") && !r.Warnings.Contains(l.Trim())) r.Warnings.Add(l.Trim());
        }
        r.Ok = proc.ExitCode == 0;
        if (!r.Ok && r.Errors.Count == 0)
            r.RawTail = string.Join("\n", lines.Where(l => l.Length > 0).TakeLast(15));
        return r;
    }
}
