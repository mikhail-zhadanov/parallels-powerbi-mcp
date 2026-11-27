using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PbiDesktopMcp;

// stdio <-> HTTP relay: `pbi-desktop-mcp.exe --proxy`. Claude Code on the Mac starts it
// through prlctl exec; it forwards each JSON-RPC line to the server on guest loopback.
//
// Why: a managed or locked-down guest firewall can block ALL inbound connections and
// ignore local allow rules, so the Mac cannot count on reaching the server over the
// network. prlctl exec wires stdin/stdout only to console programs. The exe is one, and
// its manifest keeps Windows from opening a console window for it (see TRAPS.md).
//
// Requests are relayed concurrently: a long refresh must not hold up a screenshot sent
// after it. Nothing but protocol messages may reach stdout: errors go to proxy.log.
static class Proxy
{
    static readonly object Gate = new();
    // Own lock for the log: a stdout write to a dead client can block while holding Gate,
    // and the watchdog must still log and exit.
    static readonly object LogGate = new();
    static StreamWriter stdout = null!;
    static string logPath = "";

    public static int Run(int port, string dir, string? pluginVersion)
    {
        logPath = Path.Combine(dir, "proxy.log");
        try
        {
            mismatch = Mismatch(pluginVersion, ServerVersion);
            if (mismatch != null) Log($"proxy PID {Environment.ProcessId}: {mismatch}");
            var token = File.ReadAllText(Path.Combine(dir, "token")).Trim();
            var utf8 = new UTF8Encoding(false);
            var stdin = new StreamReader(Console.OpenStandardInput(), utf8);
            stdout = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
            // No relay timeout: the tools enforce their own (timeoutSeconds), and a fixed one
            // here would cut a long refresh short with a different error.
            using var http = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            var url = $"http://127.0.0.1:{port}/mcp";
            string? line;
            while ((line = stdin.ReadLine()) != null)
            {
                if (line.Trim().Length == 0) continue;
                if (IsPong(line)) continue;
                if (!pinging) { pinging = true; StartPings(); }
                var msg = line;
                _ = Task.Run(() => Forward(http, url, token, msg));
            }
            // EOF: the client is gone, so nobody reads the answers still in flight.
            Log($"proxy PID {Environment.ProcessId}: stdin closed, exiting");
            return 0;
        }
        catch (Exception ex)
        {
            Log($"fatal: {ex}");
            return 1;
        }
    }

    // prlctl exec does not end the guest process when the Mac side goes away: neither a
    // SIGTERM nor a SIGKILL of prlctl reaches it, and stdin never ends, so proxies piled up
    // for days. Earlier each new proxy ended the older ones, which disconnected every other
    // Claude Code session. Instead each proxy pings its own client (MCP allows a ping request
    // in both directions and the client must answer) and exits when the answers stop.
    const string PingId = "pbi-proxy-ping-";
    static bool pinging, answered;
    static long lastPong = Environment.TickCount64;

    static bool IsPong(string line)
    {
        if (!line.Contains(PingId)) return false;
        try
        {
            var m = JsonNode.Parse(line);
            if (m?["method"] != null || !((string?)m?["id"] ?? "").StartsWith(PingId)) return false;
            Interlocked.Exchange(ref lastPong, Environment.TickCount64);
            if (!answered) { answered = true; Log($"proxy PID {Environment.ProcessId}: client answers pings"); }
            return true;
        }
        catch (Exception) { return false; }
    }

    static void StartPings()
    {
        Interlocked.Exchange(ref lastPong, Environment.TickCount64);
        // Sender and watchdog apart: a write into a dead pipe may block rather than fail.
        new Thread(() =>
        {
            for (var n = 1; ; n++)
            {
                Thread.Sleep(TimeSpan.FromSeconds(60));
                Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = PingId + n, ["method"] = "ping" }.ToJsonString());
            }
        })
        { IsBackground = true }.Start();
        new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(TimeSpan.FromSeconds(10));
                var silent = (Environment.TickCount64 - Interlocked.Read(ref lastPong)) / 1000;
                if (silent < 150) continue;
                Log($"proxy PID {Environment.ProcessId}: no answer to ping for {silent} s; the client is gone, exiting");
                Environment.Exit(0);
            }
        })
        { IsBackground = true }.Start();
    }

    // The Claude Code plugin updates on the Mac, but the guest exe only with /pbi-desktop:install.
    // The plugin launcher passes its version (--plugin-version); a manual registration passes
    // none, so then nothing is checked. The proxy is the installed exe, and install replaces the
    // exe and restarts the server and every proxy together, so its own version is the server's.
    // Set once before the read loop starts and only read afterwards.
    static string? mismatch;

    static string ServerVersion =>
        typeof(Proxy).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    internal static string? Mismatch(string? plugin, string server) =>
        string.IsNullOrWhiteSpace(plugin) || Normal(plugin) == Normal(server) ? null
            : $"Version mismatch: plugin {plugin.Trim()}, guest server {server.Split('+')[0]}. Tell the user to run /pbi-desktop:install, then /mcp.";

    // 0.1.0, 0.1.0.0 and 0.1.0+build are the same version.
    static string Normal(string v)
    {
        v = v.Trim().Split('+')[0];
        while (v.EndsWith(".0") && v.IndexOf('.') < v.Length - 2) v = v[..^2];
        return v;
    }

    static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // On a mismatch the model must see it: in the initialize instructions and at the start of
    // every tool reply. Other messages (notifications in the stream, errors) pass unchanged.
    static string Annotate(string msg, string? method)
    {
        if (mismatch is not { } warn || method is not ("initialize" or "tools/call")) return msg;
        try
        {
            if (JsonNode.Parse(msg) is not JsonObject { } o || o["result"] is not JsonObject r) return msg;
            if (method == "initialize")
            {
                var old = r["instructions"]?.GetValue<string>();
                r["instructions"] = string.IsNullOrEmpty(old) ? warn : warn + "\n\n" + old;
            }
            else
            {
                if (r["content"] is not JsonArray content) r["content"] = content = [];
                if (content.OfType<JsonObject>().FirstOrDefault(c => (string?)c["type"] == "text") is { } t)
                    t["text"] = warn + "\n" + (string?)t["text"];
                else content.Insert(0, new JsonObject { ["type"] = "text", ["text"] = warn });
            }
            return o.ToJsonString(Relaxed);
        }
        catch (Exception) { return msg; }
    }

    static string? Method(string line)
    {
        if (mismatch == null) return null;
        try { return (string?)JsonNode.Parse(line)?["method"]; }
        catch (Exception) { return null; }
    }

    static async Task Forward(HttpClient http, string url, string token, string line)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(line, new UTF8Encoding(false), "application/json") };
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            req.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
            using var resp = await http.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                Log($"HTTP {(int)resp.StatusCode} for: {Cut(line)} -> {body}");
                Error(line, $"pbi-desktop-mcp server returned HTTP {(int)resp.StatusCode}. Is the Scheduled Task running?");
                return;
            }
            var method = Method(line);
            if (resp.Content.Headers.ContentType?.MediaType == "text/event-stream")
            {
                foreach (var l in body.Split('\n'))
                    if (l.StartsWith("data:")) Write(Annotate(l[5..].Trim(), method));
            }
            else if (body.Trim().Length > 0) Write(Annotate(body.Trim(), method));
        }
        catch (Exception ex)
        {
            Log($"relay error: {ex}");
            Error(line, "pbi-desktop-mcp relay: " + ex.GetBaseException().Message);
        }
    }

    // A request (it has an id) must get an answer, or the client waits forever.
    static void Error(string line, string message)
    {
        JsonNode? id = null;
        try { id = JsonNode.Parse(line)?["id"]?.DeepClone(); }
        catch (Exception) { }
        if (id == null) return;
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32603, ["message"] = message } }.ToJsonString());
    }

    static void Write(string s)
    {
        try { lock (Gate) stdout.WriteLine(s); }
        catch (IOException ex)
        {
            Log($"stdout failed ({ex.Message}); the client is gone, exiting");
            Environment.Exit(0);
        }
    }

    // Several proxies append to proxy.log: FileShare.ReadWrite so none fails to open it, and a
    // session-wide mutex because two FileMode.Append writers overwrite each other's lines.
    static Mutex? logMutex;

    // Never throws: callers log right before answering or exiting.
    static void Log(string s)
    {
        lock (LogGate)
        {
            var held = false;
            try
            {
                // Created here, not in a static initializer, so a failure cannot break the proxy.
                logMutex ??= new Mutex(false, @"Local\pbi-desktop-mcp-proxy-log");
                try { held = logMutex.WaitOne(2000); }
                catch (AbandonedMutexException) { held = true; }
                RotateLog(logPath);
                using var f = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                f.Write(Encoding.UTF8.GetBytes($"{DateTime.Now:s} {s}{Environment.NewLine}"));
            }
            catch (Exception) { }
            finally { if (held) logMutex!.ReleaseMutex(); }
        }
    }

    // Past ~5 MB the log becomes <name>.1, replacing the older one. Another proxy or the
    // server may hold or move it at the same moment; then this write skips the rotation.
    public static void RotateLog(string path)
    {
        try { if (new FileInfo(path).Length > 5_000_000) File.Move(path, path + ".1", overwrite: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static string Cut(string s) => s.Length > 200 ? s[..200] : s;
}
