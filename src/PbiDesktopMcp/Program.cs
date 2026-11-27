using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PbiDesktopMcp;

var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pbi-desktop-mcp");
Directory.CreateDirectory(dir);
// Unknown arguments are ignored, so a newer launcher can pass options this exe does not know.
if (Environment.GetCommandLineArgs().Contains("--proxy")) return Proxy.Run(int.Parse(Arg("--port") ?? "47100"), dir, Arg("--plugin-version"));
if (Environment.GetCommandLineArgs().Contains("--selftest")) return SelfTest();

// Screenshot and click coordinates must be physical pixels, not DPI-virtualised ones.
Win32.SetProcessDpiAwarenessContext(Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

// The server has no console (see app.manifest); the console logger writes here instead.
var logPath = Path.Combine(dir, "server.log");
Proxy.RotateLog(logPath);
var log = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
Console.SetOut(log);
Console.SetError(log);

// The tools block pool threads (waits, UI Automation, bridge calls) for seconds to minutes.
// The pool adds threads only slowly past its minimum, so a few long calls would delay every
// other request, screenshot included.
ThreadPool.GetMinThreads(out var workers, out var io);
ThreadPool.SetMinThreads(Math.Max(workers, 64), io);

try
{
    var port = int.Parse(Arg("--port") ?? "47100");
    var expected = Encoding.UTF8.GetBytes("Bearer " + Token(Path.Combine(dir, "token")));

    var builder = WebApplication.CreateBuilder();
    // Info lines of ASP.NET and the SDK (one set per request) filled server.log; the tool
    // call lines below say what happened.
    builder.Logging.AddFilter("Microsoft", LogLevel.Warning).AddFilter("ModelContextProtocol", LogLevel.Warning);
    // Loopback only. The Mac reaches it through `pbi-desktop-mcp.exe --proxy` over prlctl exec, because a
    // managed or locked-down guest firewall can drop every inbound connection and ignore local allow rules
    // (see TRAPS.md).
    builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, port));
    builder.Services.AddMcpServer()
        // Stateless: a server restart does not strand the client on a dead session id.
        .WithHttpTransport(o => o.Stateless = true)
        .WithToolsFromAssembly()
        .WithRequestFilters(f => f.AddCallToolFilter(next => async (ctx, ct) =>
        {
            CallToolResult r;
            try { r = await next(ctx, ct); }
            // Expected refusals thrown before or inside a tool (Desktop not running, several
            // instances, path refused). Left to the SDK they read "An error occurred invoking"
            // and log as errors; this filter runs inside the SDK's catch, so it sees them first.
            catch (McpException ex) when (ex is not McpProtocolException)
            {
                r = Tools.Text(ex.Message, Tools.OnlyDesktopDialogs(), error: true);
            }
            // The SDK binds the JSON arguments to the tool's parameters inside this filter (in
            // McpServerTool.InvokeAsync), before the tool runs: a missing required argument
            // throws ArgumentException, a wrong JSON type JsonException. Neither has a frame in
            // this program's code, which tells them apart from the same types thrown by a tool.
            catch (Exception ex) when (ex is ArgumentException or JsonException && !FromOurCode(ex))
            {
                r = Tools.Text($"Invalid arguments for {ctx.Params?.Name}: {BadArgument(ctx, ex)}", Tools.OnlyDesktopDialogs(), error: true);
            }
            catch (Exception ex) when (ex is not McpProtocolException and not OperationCanceledException)
            {
                Console.WriteLine($"{DateTime.Now:s} {ctx.Params?.Name} internal error: {ex}");
                r = Tools.Text($"Internal error in {ctx.Params?.Name}: {ex.GetType().Name}: {ex.Message}", Tools.OnlyDesktopDialogs(), error: true);
            }
            var said = r.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text.ReplaceLineEndings(" ") ?? "";
            Console.WriteLine($"{DateTime.Now:s} {ctx.Params?.Name} isError={r.IsError == true}: {(said.Length > 200 ? said[..200] : said)}");
            return r;
        }));

    var app = builder.Build();
    app.Use(async (ctx, next) =>
    {
        var got = Encoding.UTF8.GetBytes(ctx.Request.Headers.Authorization.ToString());
        if (!CryptographicOperations.FixedTimeEquals(got, expected))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        await next();
    });
    app.MapMcp("/mcp");
    Console.WriteLine($"{DateTime.Now:s} listening on http://127.0.0.1:{port}/mcp");
    await app.RunAsync();
}
catch (Exception ex)
{
    Console.WriteLine($"{DateTime.Now:s} FATAL {ex}");
    throw;
}
return 0;

string? Arg(string name)
{
    var a = Environment.GetCommandLineArgs();
    var i = Array.IndexOf(a, name);
    return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
}

static bool FromOurCode(Exception ex) =>
    new StackTrace(ex).GetFrames().Any(f => f.GetMethod()?.DeclaringType?.Namespace == typeof(Tools).Namespace);

// What is wrong with the arguments, said in terms of the tool's input schema (the JsonException
// of a failed parameter conversion names neither the parameter nor the value).
static string BadArgument(RequestContext<CallToolRequestParams> ctx, Exception ex)
{
    // ArgumentException.Message ends in " (Parameter 'arguments')": keep only the quoted name.
    const string missing = "The arguments dictionary is missing a value for the required parameter '";
    if (ex.Message.StartsWith(missing))
    {
        var name = ex.Message[missing.Length..];
        return $"missing required parameter {name[..Math.Max(0, name.IndexOf('\''))]}";
    }
    if (ctx.MatchedPrimitive is McpServerTool tool && ctx.Params?.Arguments is { } args
        && tool.ProtocolTool.InputSchema.TryGetProperty("properties", out var props))
        foreach (var (name, value) in args)
        {
            if (!props.TryGetProperty(name, out var prop) || !prop.TryGetProperty("type", out var t)) continue;
            string[] types = t.ValueKind == JsonValueKind.Array ? [.. t.EnumerateArray().Select(x => x.GetString() ?? "")] : [t.GetString() ?? ""];
            if (!types.Any(type => Fits(type, value)))
                return $"{name} must be {string.Join(" or ", types.Where(x => x != "null").Select(Word))}, got {value.GetRawText()}";
        }
    var m = ex.Message;
    var cut = m.IndexOf(" Path:", StringComparison.Ordinal);
    return cut > 0 ? m[..cut] : m;

    static bool Fits(string type, JsonElement v) => type switch
    {
        "integer" => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out _),
        "number" => v.ValueKind == JsonValueKind.Number,
        "string" => v.ValueKind == JsonValueKind.String,
        "boolean" => v.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => v.ValueKind == JsonValueKind.Null,
        "array" => v.ValueKind == JsonValueKind.Array,
        "object" => v.ValueKind == JsonValueKind.Object,
        _ => true,
    };
    static string Word(string type) => type switch
    {
        "integer" => "an integer",
        "number" => "a number",
        "string" => "a string",
        "boolean" => "true or false",
        "array" => "an array",
        "object" => "an object",
        _ => type,
    };
}

// Path rules (GuestPath, Unopenable, instance matching), runnable in the guest:
// `pbi-desktop-mcp.exe --selftest` exits 0 when all hold, else 1 and prints the failures.
static int SelfTest()
{
    var failed = new List<string>();
    void Check(string what, bool ok) { if (!ok) failed.Add(what); }
    string? Guest(string p) { try { return Desktop.GuestPath(p); } catch (ModelContextProtocol.McpException) { return null; } }
    Check("~ maps to Mac home", Guest("~/dev/a.pbip") == @"\\Mac\Home\dev\a.pbip");
    Check("/Users/<name> maps to Mac home", Guest("/Users/someone/dev/a.pbip") == @"\\Mac\Home\dev\a.pbip");
    Check("C:\\Mac maps to \\\\Mac", Guest(@"C:\Mac\Home\dev\a.pbip") == @"\\Mac\Home\dev\a.pbip");
    Check("C:/Mac with slashes maps to \\\\Mac", Guest("C:/Mac/Home/dev/a.pbip") == @"\\Mac\Home\dev\a.pbip");
    Check("C:/Mac path matches the bridge's form", Desktop.SamePath("C:/Mac/Home/wt/x.pbip", @"\\Mac\Home\wt\x.pbip"));
    Check("/Users/Shared refused", Guest("/Users/Shared/a.pbip") == null);
    Check("/etc refused", Guest("/etc/x.pbip") == null);
    Check("/Volumes refused", Guest("/Volumes/x/a.pbip") == null);
    Check("file right in /Users refused", Guest("/Users/a.pbip") == null);
    Check("/users/<name> maps to Mac home", Guest("/users/someone/a.pbip") == @"\\Mac\Home\a.pbip");
    Check("Mac share opens", Desktop.Unopenable(@"\\Mac\Home\a.pbip") == null);
    Check("local drive opens", Desktop.Unopenable(@"C:\x\a.pbix") == null);
    Check("foreign UNC refused", Desktop.Unopenable(@"\\evil\share\a.pbip") != null);
    Check("device path refused", Desktop.Unopenable(@"\\?\C:\a.pbip") != null);
    Check("stream refused", Desktop.Unopenable(@"C:\a.exe:x.pbix") != null);
    Check("exe refused", Desktop.Unopenable(@"C:\a.exe") != null);
    Check("relative refused", Desktop.Unopenable("a.pbip") != null);
    Check("same file, other spelling", Desktop.SamePath(@"C:\Mac\Home\wt\X.PBIP", "~/wt/x.pbip"));
    Check("dot-dot resolved", Desktop.SamePath("~/a/../b/x.pbip", @"\\Mac\Home\b\x.pbip"));
    Check("copy in another folder differs", !Desktop.SamePath("~/wt/x.pbip", "~/main/x.pbip"));
    var all = new List<Instance> { new(1, @"C:\Mac\Home\main\x.pbip", false, null), new(2, null, false, "busy") };
    Check("copy does not match the original", Desktop.Match(all, "~/wt/x.pbip").Count == 0);
    Check("full path matches", Desktop.Match(all, "~/main/x.pbip").Select(i => i.Pid).SequenceEqual([1]));
    Check("bare name matches by name", Desktop.Match(all, "X.pbip").Select(i => i.Pid).SequenceEqual([1]));
    Check("no plugin version, no check", Proxy.Mismatch(null, "0.1.0") == null);
    Check("0.1.0 matches 0.1.0.0", Proxy.Mismatch("0.1.0", "0.1.0.0") == null);
    Check("build metadata ignored", Proxy.Mismatch("0.1.0", "0.1.0+abc") == null);
    Check("0.2.0 differs from 0.1.0", Proxy.Mismatch("0.2.0", "0.1.0") == "Version mismatch: plugin 0.2.0, guest server 0.1.0. Tell the user to run /pbi-desktop:install, then /mcp.");
    Check("0.1.10 differs from 0.1.1", Proxy.Mismatch("0.1.10", "0.1.1") != null);
    Check("1.0 differs from 1.0.1", Proxy.Mismatch("1.0", "1.0.1") != null);
    Console.WriteLine(failed.Count == 0 ? "selftest: ok" : "selftest FAILED: " + string.Join("; ", failed));
    return failed.Count == 0 ? 0 : 1;
}

// The token file is created on first start, inside the user's profile, so only
// that user (plus SYSTEM and admins) can read it.
static string Token(string path)
{
    if (!File.Exists(path))
        File.WriteAllText(path, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
    var t = File.ReadAllText(path).Trim();
    if (t.Length < 32) throw new InvalidOperationException($"Token in {path} is shorter than 32 characters.");
    return t;
}
