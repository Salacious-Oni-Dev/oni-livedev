using System.Diagnostics;
using System.Text.Json;

namespace OniDev;

/// <summary>
/// The CLI's side of the host's HTTP routes. The host binds the "vEthernet (WSL...)" adapter when
/// one exists, else 127.0.0.1 only. So the CLI targets WSL2's default
/// gateway in NAT mode and 127.0.0.1 in mirrored mode (`wslinfo --networking-mode`), unless
/// --host or ONI_LIVEDEV_HOST says otherwise. Every request carries the per-session token from
/// &lt;mods&gt;/OniLiveDev/token in the X-LiveDev-Token header. It is re-read on every request,
/// because each ONI start writes a new one, and it is never printed or put in a URL.
/// </summary>
public sealed class HostClient : IDisposable
{
    public const string TokenHeader = "X-LiveDev-Token";
    private readonly HttpClient http;
    private readonly string tokenPath;
    public string BaseUrl { get; }
    private readonly string mode;

    public HostClient(string host, int port, string modsDir)
    {
        tokenPath = Path.Combine(Project.ResolveModsDir(modsDir), "OniLiveDev", "token");
        mode = NetworkingMode();
        host ??= Environment.GetEnvironmentVariable("ONI_LIVEDEV_HOST") ?? (mode == "mirrored" ? "127.0.0.1" : DefaultGateway()) ?? "127.0.0.1";
        BaseUrl = $"http://{host}:{port}";
        http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
    }

    /// <summary>WSL's networking mode ("nat", "mirrored",...), or "unknown".</summary>
    public static string NetworkingMode() => (Run("wslinfo", "--networking-mode") ?? "").Trim() is { Length: > 0 } m ? m : "unknown";

    private static string Run(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            using Process p = Process.Start(psi);
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 ? o : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string DefaultGateway()
    {
        try
        {
            string o = Run("ip", "route show default") ?? "";
            string[] w = o.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int i = Array.IndexOf(w, "via");
            return i >= 0 && i + 1 < w.Length ? w[i + 1] : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>GET a route. Returns (parsed JSON or null, raw text, error message or null).</summary>
    public (JsonElement? json, string raw, string error) Get(string pathAndQuery)
    {
        string token;
        try { token = File.ReadAllText(tokenPath).Trim(); }
        catch (Exception)
        {
            return (null, null, $"no session token at {tokenPath}: ONI is not running with OniLiveDev, or the host did not start listening (see its livedev.log).");
        }
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + pathAndQuery);
            req.Headers.Add(TokenHeader, token);
            HttpResponseMessage resp = http.SendAsync(req).GetAwaiter().GetResult();
            if ((int)resp.StatusCode == 403)
                return (null, null, "the host refused the session token (403): the token file does not match the running host (left from another ONI session?). Restart ONI with OniLiveDev, which rewrites it.");
            string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                return (doc.RootElement.Clone(), body, null);
            }
            catch (JsonException)
            {
                return (null, body, $"HTTP {(int)resp.StatusCode}: not JSON");
            }
        }
        catch (Exception e)
        {
            return (null, null, $"cannot reach the OniLiveDev host at {BaseUrl} ({e.GetBaseException().Message}). WSL networking mode is {mode}: the host binds the vEthernet (WSL) address in NAT mode and 127.0.0.1 in mirrored mode; its 'LIVEDEV-HOST up' line in livedev.log names the one it chose. Is ONI running with OniLiveDev enabled?");
        }
    }

    public void Dispose() => http.Dispose();
}
