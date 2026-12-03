using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace OniLiveDev
{
    /// <summary>
    /// A small HTTP/1.1 GET server for the oni-dev CLI. It is the shape of the SDK framework's
    /// DebugInspectorServer, written fresh so that no framework surface is involved. Its exposure is
    /// limited because this endpoint loads code:
    ///   * BIND: the Windows-side IPv4 address of the WSL virtual adapter
    ///     ("vEthernet (WSL...)") when one exists. That is WSL2's default gateway in NAT mode, and NAT
    ///     WSL cannot reach Windows' own 127.0.0.1. With NO such adapter (WSL mirrored networking,
    ///     where WSL shares Windows' loopback, or WSL not started) it binds 127.0.0.1 only. An adapter
    ///     that exists but is ambiguous means the host DOES NOT LISTEN. It never binds IPAddress.Any
    ///     or a LAN address. Firewall prompts are for the person at the machine to answer; nothing here touches
    ///     firewall rules;
    ///   * TOKEN: a per-session random token (32 bytes from RNGCryptoServiceProvider, hex) written
    ///     to &lt;host mod folder&gt;/token at startup. Every request must carry it in the
    ///     X-LiveDev-Token header. A missing or wrong token gets 403 and a log line naming the peer
    ///     and the reason. The token never appears in a URL or a log, and is compared in constant
    ///     time;
    ///   * an accept thread parses the request line and headers, queues a ticket and waits;
    ///     <see cref="Drain"/> (the main-thread pump) executes it. Game state and Harmony patching
    ///     are touched only on the main thread;
    ///   * a ticket the CLI gave up on (timeout) is marked Abandoned and is NOT executed later. A
    ///     reload must never land after the CLI has already reported that it didn't.
    /// </summary>
    internal static class LiveDevServer
    {
        public const int DefaultPort = 9790;
        private const int TimeoutMs = 30000;

        private sealed class Ticket
        {
            public string Path;
            public Dictionary<string, string> Query;
            public string Response;
            public bool Abandoned;
            public bool Started;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        }

        private static readonly ConcurrentQueue<Ticket> queue = new ConcurrentQueue<Ticket>();
        private static TcpListener listener;
        private static volatile bool running;

        public const string TokenHeader = "X-LiveDev-Token";
        private static byte[] token; // the hex text's bytes; never logged

        /// <summary>
        /// Finds the WSL virtual adapter's Windows-side IPv4 address. Returns null with a reason
        /// when there is none. Matched on the adapter's name or description containing
        /// "vEthernet (WSL" (Windows names it "vEthernet (WSL)" or "vEthernet (WSL (Hyper-V
        /// firewall))"); it must be up and carry exactly one IPv4 unicast address. present is false
        /// only when the interfaces were listed and none matched; an enumeration error counts as
        /// present, so the host fails closed (does not listen) instead of falling back to loopback.
        /// </summary>
        public static IPAddress FindWslAdapter(out string why, out bool present)
        {
            why = null;
            present = false;
            NetworkInterface[] all;
            try { all = NetworkInterface.GetAllNetworkInterfaces(); }
            catch (Exception e) { why = "cannot enumerate network interfaces: " + e.Message; present = true; return null; }
            var wsl = all.Where(n => (n.Name ?? "").IndexOf("vEthernet (WSL", StringComparison.OrdinalIgnoreCase) >= 0
                                  || (n.Description ?? "").IndexOf("vEthernet (WSL", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (wsl.Count == 0)
            {
                why = "no 'vEthernet (WSL...)' adapter (WSL mirrored networking, or WSL not started); interfaces seen: " +
                      string.Join(", ", all.Select(n => n.Name));
                return null;
            }
            present = true;
            var addrs = wsl.Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(u => u.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .Distinct().ToList();
            if (addrs.Count != 1)
            {
                why = $"the WSL adapter(s) [{string.Join(", ", wsl.Select(n => n.Name + "/" + n.OperationalStatus))}] carry {addrs.Count} IPv4 addresses; need exactly one";
                return null;
            }
            return addrs[0];
        }

        /// <summary>Which address Start chose and why, for the LIVEDEV-HOST up line.</summary>
        public static string BindReason { get; private set; }

        /// <summary>Starts listening (WSL adapter, else loopback; see BIND) and writes this game launch token. Returns the bound address or null.</summary>
        public static IPAddress Start(int port, string tokenPath)
        {
            if (running)
                return null;
            // A token file left by a previous ONI run must not outlive it: remove it first, so a
            // host that ends up not listening leaves no stale credential behind.
            try { if (File.Exists(tokenPath)) File.Delete(tokenPath); } catch (Exception) { }
            IPAddress bind = FindWslAdapter(out string why, out bool present);
            if (bind != null)
                BindReason = "mode=nat: the vEthernet (WSL) adapter's address, WSL2's default gateway";
            else if (!present)
            {
                bind = IPAddress.Loopback;
                BindReason = $"mode=loopback: {why}; bound 127.0.0.1 only, which WSL reaches in mirrored mode (NAT-mode WSL cannot)";
            }
            else
            {
                LiveLog.Write($"LIVEDEV-HOST NOT LISTENING: {why}. Never a LAN address or 0.0.0.0 (the endpoint loads code).");
                return null;
            }
            try
            {
                var raw = new byte[32];
                using (var rng = new RNGCryptoServiceProvider())
                    rng.GetBytes(raw);
                string hex = string.Concat(raw.Select(b => b.ToString("x2")));
                File.WriteAllText(tokenPath, hex);
                token = Encoding.ASCII.GetBytes(hex);
            }
            catch (Exception e)
            {
                LiveLog.Write($"LIVEDEV-HOST NOT LISTENING: cannot write the session token file ({e.Message}).");
                return null;
            }
            try
            {
                listener = new TcpListener(bind, port);
                listener.Start();
                running = true;
                var t = new Thread(AcceptLoop) { IsBackground = true, Name = "OniLiveDev.Accept" };
                t.Start();
                return bind;
            }
            catch (Exception e)
            {
                LiveLog.Write($"LIVEDEV-HOST listener FAILED on {bind}:{port}: {e.Message} (another instance, or the port is taken)");
                return null;
            }
        }

        /// <summary>Constant-time comparison: the time taken does not depend on where the first difference is.</summary>
        private static bool TokenMatches(string presented)
        {
            if (token == null || presented == null)
                return false;
            byte[] p = Encoding.ASCII.GetBytes(presented.Trim());
            int diff = p.Length ^ token.Length;
            for (int i = 0; i < token.Length; i++)
                diff |= token[i] ^ (i < p.Length ? p[i] : 0);
            return diff == 0;
        }

        private static void AcceptLoop()
        {
            while (running)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (Exception) { if (!running) return; continue; }
                var t = new Thread(() => Handle(client)) { IsBackground = true, Name = "OniLiveDev.Client" };
                t.Start();
            }
        }

        private static void Handle(TcpClient client)
        {
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();
                    stream.ReadTimeout = 5000;
                    var reader = new StreamReader(stream, Encoding.ASCII);
                    string requestLine = reader.ReadLine() ?? "";
                    string presented = null;
                    string header;
                    int headerCount = 0;
                    while (!string.IsNullOrEmpty(header = reader.ReadLine()) && headerCount++ < 64)
                    {
                        int colon = header.IndexOf(':');
                        if (colon > 0 && string.Equals(header.Substring(0, colon).Trim(), TokenHeader, StringComparison.OrdinalIgnoreCase))
                            presented = header.Substring(colon + 1);
                    }

                    string[] parts = requestLine.Split(' ');
                    string body;
                    int status = 200;
                    if (!TokenMatches(presented))
                    {
                        status = 403;
                        string peer = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
                        string route = parts.Length >= 2 ? parts[1].Split('?')[0] : "?";
                        LiveLog.Write($"LIVEDEV-HOST REFUSED request from {peer} for {route}: {(presented == null ? "no " + TokenHeader + " header" : "wrong token")}");
                        body = Json.Obj(("ok", false), ("error", "forbidden: missing or wrong " + TokenHeader)).Text;
                    }
                    else if (parts.Length < 2 || parts[0] != "GET")
                    {
                        status = 400;
                        body = Json.Obj(("ok", false), ("error", "only GET is supported")).Text;
                    }
                    else
                    {
                        string target = parts[1];
                        int q = target.IndexOf('?');
                        var ticket = new Ticket
                        {
                            Path = q < 0 ? target : target.Substring(0, q),
                            Query = ParseQuery(q < 0 ? "" : target.Substring(q + 1)),
                        };
                        queue.Enqueue(ticket);
                        if (ticket.Done.Wait(TimeoutMs))
                        {
                            body = ticket.Response;
                        }
                        else
                        {
                            bool ranAnyway;
                            lock (ticket)
                            {
                                ticket.Abandoned = !ticket.Started;
                                ranAnyway = ticket.Started;
                            }
                            if (ranAnyway)
                            {
                                // It started on the main thread just as the wait expired: wait for
                                // the real answer rather than reporting a reload that did happen
                                // as one that did not.
                                ticket.Done.Wait();
                                body = ticket.Response;
                            }
                            else
                            {
                                status = 503;
                                body = Json.Obj(("ok", false), ("error",
                                    $"the main thread did not service the request within {TimeoutMs / 1000} s (loading screen or a modal dialog?); it was dropped and will NOT run")).Text;
                            }
                        }
                    }

                    byte[] bytes = Encoding.UTF8.GetBytes(body ?? "{}");
                    string head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : status == 403 ? "Forbidden" : "Error")}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                    byte[] headBytes = Encoding.ASCII.GetBytes(head);
                    stream.Write(headBytes, 0, headBytes.Length);
                    stream.Write(bytes, 0, bytes.Length);
                }
                catch (Exception)
                {
                    // A client that hung up mid-request: nothing to report to.
                }
            }
        }

        /// <summary>The main-thread half; called once per frame by LiveDevPump.</summary>
        public static void Drain()
        {
            while (queue.TryDequeue(out Ticket ticket))
            {
                lock (ticket)
                {
                    if (ticket.Abandoned)
                        continue;
                    ticket.Started = true;
                }
                try
                {
                    ticket.Response = Route(ticket.Path, ticket.Query);
                }
                catch (Exception e)
                {
                    ticket.Response = Json.Obj(("ok", false), ("error", e.ToString())).Text;
                }
                ticket.Done.Set();
            }
        }

        private static string Route(string path, Dictionary<string, string> q)
        {
            string Get(string key) => q.TryGetValue(key, out string v) ? v : null;
            switch (path.TrimEnd('/'))
            {
                case "":
                case "/livedev":
                case "/livedev/help":
                    return Json.Obj(("ok", true), ("routes", new[]
                    {
                        "/livedev/ping",
                        "/livedev/status",
                        "/livedev/reload?mod=<staticID>&file=<staged dll>&copy=<assembly name>&boot_mvid=<guid>&v=<n>",
                        "/livedev/patches[?mod=<staticID>]",
                        "/livedev/assemblies",
                        "/livedev/errors[?since=<seq>]",
                        "/livedev/kanim?name=<anim folder name>&gen=<staged generation folder>",
                        "/livedev/codelib",
                        "/livedev/p8probe?row=L12|L15",
                    })).Text;
                case "/livedev/ping":
                    return Json.Obj(("ok", true), ("host", LiveDevMod.Version), ("frame", UnityEngine.Time.frameCount)).Text;
                case "/livedev/status":
                    return Reloader.Status().Text;
                case "/livedev/reload":
                    return Reloader.Reload(Get("mod"), Get("file"), Get("copy"), Get("boot_mvid"), Get("v")).Text;
                case "/livedev/patches":
                    return Reloader.ListPatches(Get("mod")).Text;
                case "/livedev/assemblies":
                    return Reloader.Assemblies().Text;
                case "/livedev/kanim":
                    return KanimReloader.Reload(Get("name"), Get("gen")).Text;
                case "/livedev/codelib":
                    return Json.Obj(("ok", true), ("rows", Code.CodeLibChecks.Run())).Text;
                case "/livedev/p8probe":
                    // the diagnostic probes on stock Unity Mono, which has no live "call" verb.
                    string row = Get("row");
                    string said = row == "L12" ? Code.P8Probe.L12() : row == "L15" ? Code.P8Probe.L15() : null;
                    return said == null ? Json.Obj(("ok", false), ("error", "row must be L12 or L15")).Text
                                        : Json.Obj(("ok", true), ("row", row), ("result", said)).Text;
                case "/livedev/errors":
                    long since = 0;
                    long.TryParse(Get("since") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out since);
                    return ErrorCapture.Since(since).Text;
                default:
                    return Json.Obj(("ok", false), ("error", "unknown route " + path + " (try /livedev/help)")).Text;
            }
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string pair in query.Split('&'))
            {
                if (pair.Length == 0) continue;
                int eq = pair.IndexOf('=');
                string k = Uri.UnescapeDataString(eq < 0 ? pair : pair.Substring(0, eq));
                string v = eq < 0 ? "" : Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
                d[k] = v;
            }
            return d;
        }
    }
}
