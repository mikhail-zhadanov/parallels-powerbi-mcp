using System.Diagnostics;
using System.IO.Pipes;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace PbiDesktopMcp;

record Instance(int Pid, string? File, bool Unsaved, string? BridgeError);

record Dialog(IntPtr Handle, string Title, string Text, string[] Buttons)
{
    public override string ToString() => $"[{Title}] {Text} (buttons: {string.Join(", ", Buttons)})";
}

static class Desktop
{
    public static List<Instance> List() => Pids().Select(Probe).ToList();

    static Instance Probe(int pid)
    {
        // A windowless Desktop is closing (or still starting); its bridge would only
        // time out and slow every call down.
        // A busy bridge (a file still loading, a second instance) leaves the file unknown; the
        // file Desktop was started with still tells instances apart. Bridge answer wins.
        if (!HasVisibleWindow(pid)) return new(pid, CommandLineFile(pid), false, "no window");
        try
        {
            // Short timeout: a busy bridge (reload in progress, modal dialog) must not stall
            // screenshot or input, which only need the PID.
            var s = Bridge(pid, "application.state.get/v1", new { }, TimeSpan.FromSeconds(3), connectMs: 1000);
            var file = (string?)s?["currentFilePath"];
            return new(pid, string.IsNullOrEmpty(file) ? null : file, (bool?)s?["hasUnsavedChanges"] ?? false, null);
        }
        catch (Exception ex)
        {
            return new(pid, CommandLineFile(pid), false, ex.Message);
        }
    }

    // Process objects hold a handle until disposed; callers only need the ids.
    public static List<int> Pids()
    {
        var ps = Process.GetProcessesByName("PBIDesktop");
        try { return ps.Select(p => p.Id).ToList(); }
        finally { foreach (var p in ps) p.Dispose(); }
    }

    public static Process? TryProcess(int pid)
    {
        try { return Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; }
    }

    // null when the process has exited (Responding then throws).
    public static bool? Responding(int pid)
    {
        using var p = TryProcess(pid);
        try { return p?.Responding; }
        catch (InvalidOperationException) { return null; }
    }

    // What Pick left out, shown in the tool reply's dialogs line. AsyncLocal: one value per
    // request, and it follows the request into the tasks it starts.
    public static readonly AsyncLocal<string?> PickNote = new();

    // Desktop PIDs that open_pbip, close_desktop reopen or restart_desktop started, with the
    // file, until a call has seen them loaded.
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> Loading = new();

    // The bridge reports the file open once, then Desktop can stay busy for another minute
    // (bridge silent, calls slow, "file unknown"). Loaded means: the bridge answers with the
    // file on 3 polls in a row, the window responds and no dialog is open.
    // Only the instance a call targets: a call to A must not wait for B's load.
    static void WaitForLoading(int pid)
    {
        if (!Loading.TryGetValue(pid, out var file)) return;
        var sw = Stopwatch.StartNew();
        var inRow = 0;
        try
        {
            while (inRow < 3)
            {
                var main = MainHandle(pid);
                var responding = Responding(pid);
                if (responding == null) break;
                if (sw.Elapsed > TimeSpan.FromSeconds(100))
                    throw new McpException($"Desktop PID {pid} is still loading {file} after {sw.Elapsed.TotalSeconds:F0} s of waiting in this call ({DialogSummary(Dialogs(pid, main))}). Check with screenshot.");
                var ok = false;
                try
                {
                    var f = (string?)Bridge(pid, "application.state.get/v1", new { }, TimeSpan.FromSeconds(3), connectMs: 1000)?["currentFilePath"];
                    ok = !string.IsNullOrEmpty(f) && responding == true && Dialogs(pid, main).Count == 0;
                }
                catch (McpException) { }
                inRow = ok ? inRow + 1 : 0;
                if (inRow < 3) Thread.Sleep(3000);
            }
        }
        // Wait once: a Desktop stuck on a dialog must not stall every later call.
        finally { Loading.TryRemove(pid, out _); }
    }

    static string DialogSummary(List<Dialog> dialogs) => dialogs.Count == 0 ? "no dialog" : "dialogs: " + string.Join("; ", dialogs);

    public static Instance Pick(string? pbip)
    {
        var all = List();
        foreach (var gone in Loading.Keys.Except(all.Select(i => i.Pid))) Loading.TryRemove(gone, out _);
        // A loading instance is matched by the file it was opened with: its bridge can already
        // answer, with no file yet, and with another instance running the call then said "No
        // Desktop instance has ... open" right after open_pbip keepOthers. After the wait the
        // bridge knows the file and the unsaved state.
        all = all.Select(i => i.File == null && Loading.TryGetValue(i.Pid, out var f) ? i with { File = f } : i).ToList();
        var pick = Choose(all, pbip);
        if (!Loading.ContainsKey(pick.Pid)) return pick;
        WaitForLoading(pick.Pid);
        return Probe(pick.Pid);
    }

    static Instance Choose(List<Instance> all, string? pbip)
    {
        if (all.Count == 0) throw new McpException("Power BI Desktop is not running in the guest.");
        // A closing Desktop can linger with no window (Responding=False, CPU climbing) while
        // the reopened one starts; both report the same file. Skip windowless processes when
        // a windowed one exists, else keep only the newest (a Desktop that is starting).
        var windowless = all.Where(i => !HasVisibleWindow(i.Pid)).ToList();
        var skip = windowless.Count < all.Count
            ? windowless
            : windowless.OrderByDescending(i => StartTime(i.Pid)).Skip(1).ToList();
        PickNote.Value = skip.Count == 0 ? null
            : "ignored " + string.Join(", ", skip.Select(i => $"PID {i.Pid} (no window, closing)"));
        all = all.Except(skip).ToList();
        if (string.IsNullOrWhiteSpace(pbip))
        {
            if (all.Count == 1) return all[0];
            throw new McpException($"{all.Count} Desktop instances are running; pass pbip to choose. {Describe(all)}");
        }
        var hit = Match(all, pbip);
        if (hit.Count == 1) return hit[0];
        // The bridge did not answer, so the file is unknown; with one instance it can only be that one.
        if (hit.Count == 0 && all.Count == 1 && all[0].File == null) return all[0];
        var want = Canon(pbip);
        throw new McpException(hit.Count == 0
            ? $"No Desktop instance has {want} open. {Describe(all)}"
            : IsBareName(pbip)
                ? $"Several instances have a file named {want} open; pass the full path. {Describe(all)}"
                : $"Several instances have {want} open. {Describe(all)}");
    }

    // A full path matches only the same full path: x.pbip in another folder (a copy) is
    // another file. A bare file name matches by name.
    public static List<Instance> Match(List<Instance> all, string pbip) =>
        all.Where(i => i.File != null && (IsBareName(pbip)
            ? string.Equals(Path.GetFileName(GuestPath(i.File)), pbip.Trim(), StringComparison.OrdinalIgnoreCase)
            : SamePath(i.File, pbip))).ToList();

    static bool IsBareName(string p) => p.Trim().IndexOfAny(['/', '\\', ':', '~']) < 0;

    // GuestPath plus GetFullPath (string only): resolves .. and . so equal files compare equal.
    public static string Canon(string p)
    {
        var g = GuestPath(p);
        try { return Path.IsPathFullyQualified(g) ? Path.GetFullPath(g) : g; }
        catch (ArgumentException) { return g; }
    }

    public static bool SamePath(string a, string b) => string.Equals(Canon(a), Canon(b), StringComparison.OrdinalIgnoreCase);

    static string Describe(List<Instance> all) =>
        "Running: " + string.Join("; ", all.Select(i => $"PID {i.Pid}: {i.File ?? "(file unknown: " + (i.BridgeError ?? "no file open") + ")"}"));

    // One canonical form for comparing paths. The bridge reports a PBIP opened from
    // \\Mac\Home\... as C:\Mac\Home\... (Parallels exposes the share under both).
    // Mac paths: the guest sees only the Mac home, as \\Mac\Home, and cannot learn the Mac
    // user name, so /Users/<name>/ is taken as that home. Any other absolute Mac path
    // (/Users/Shared, /Volumes, /etc) is not shared into the guest: refused instead of mapped
    // to a same-named file in the home.
    public static string GuestPath(string p)
    {
        p = p.Trim();
        // C:/Mac/... must hit the C:\Mac\ check below, so drive paths get backslashes first.
        if (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':') p = p.Replace('/', '\\');
        if (p.StartsWith(@"C:\Mac\", StringComparison.OrdinalIgnoreCase)) p = @"\\Mac\" + p[7..];
        if (p.StartsWith("~/")) p = @"\\Mac\Home\" + p[2..];
        else if (p.StartsWith('/'))
        {
            var home = p.StartsWith("/Users/", StringComparison.OrdinalIgnoreCase)
                && !p.StartsWith("/Users/Shared/", StringComparison.OrdinalIgnoreCase);
            var rest = home ? p.IndexOf('/', "/Users/".Length) : -1;
            if (rest < 0)
                throw new McpException($"{p} is not visible in the guest: only your Mac home folder is shared (as \\\\Mac\\Home).");
            p = @"\\Mac\Home\" + p[(rest + 1)..];
        }
        return p.Replace('/', '\\');
    }

    // Why a guest path must not be opened, or null when it may. Checked before any file
    // system access: File.Exists on \\host\... already sends an SMB login (NTLM hash) to
    // that host, and Process.Start with UseShellExecute runs an .exe, .bat or .lnk.
    // Only the Parallels share \\Mac\ and local drives; \\?\ and \\.\ count as UNC here.
    public static string? Unopenable(string file)
    {
        var ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext != ".pbip" && ext != ".pbix") return $"{file} is not a .pbip or .pbix";
        // A colon past the drive letter is an NTFS stream (a.exe:x.pbix) or a device name.
        if (!Path.IsPathFullyQualified(file) || file.IndexOf(':', 2) >= 0 || file.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return $"{file} is not a plain full file path";
        var full = Path.GetFullPath(file); // string only, resolves .. before the prefix check
        var drive = full.Length >= 3 && char.IsAsciiLetter(full[0]) && full[1] == ':' && full[2] == '\\';
        if (!drive && !full.StartsWith(@"\\Mac\", StringComparison.OrdinalIgnoreCase))
            return $"{file} is neither on the Mac share (\\\\Mac\\...) nor on a local drive";
        return null;
    }

    // Desktop Bridge: JSON-RPC 2.0 with LSP-style Content-Length framing on a
    // per-process named pipe. Local only, and only the logged-on user may open it.
    public static JsonNode? Bridge(int pid, string method, object prms, TimeSpan timeout, int connectMs = 2000)
    {
        // Every bridge failure becomes an McpException, so callers catch one type and the
        // client sees the reason instead of the SDK's generic "An error occurred".
        try { return BridgeCall(pid, method, prms, timeout, connectMs); }
        catch (OperationCanceledException) { throw new McpException($"Desktop Bridge (PID {pid}) did not answer {method} within {timeout.TotalSeconds:F0} s."); }
        catch (IOException ex) { throw new McpException($"Desktop Bridge pipe (PID {pid}) failed during {method}: {ex.Message}"); }
        // Access denied on the pipe, a malformed answer (JSON, Content-Length) and the like.
        catch (Exception ex) when (ex is not McpException) { throw new McpException($"Desktop Bridge (PID {pid}) failed during {method}: {ex.GetType().Name}: {ex.Message}"); }
    }

    static JsonNode? BridgeCall(int pid, string method, object prms, TimeSpan timeout, int connectMs)
    {
        using var pipe = new NamedPipeClientStream(".", $"pbi-desktop-bridge-{pid}", PipeDirection.InOut, PipeOptions.Asynchronous);
        try { pipe.Connect(connectMs); }
        catch (TimeoutException)
        {
            throw new McpException($"Desktop Bridge pipe for PID {pid} is not available. Desktop may still be starting, or the preview feature 'Enable external tool access to Power BI Desktop through secure local APIs' is off.");
        }
        using var cts = new CancellationTokenSource(timeout);
        var body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = prms });
        var head = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        pipe.WriteAsync(head, cts.Token).AsTask().GetAwaiter().GetResult();
        pipe.WriteAsync(body, cts.Token).AsTask().GetAwaiter().GetResult();
        pipe.Flush();

        var hdr = new StringBuilder();
        var one = new byte[1];
        while (!hdr.ToString().EndsWith("\r\n\r\n"))
        {
            if (pipe.ReadAsync(one, cts.Token).AsTask().GetAwaiter().GetResult() == 0) throw new McpException("Bridge pipe closed while reading headers.");
            hdr.Append((char)one[0]);
        }
        var m = System.Text.RegularExpressions.Regex.Match(hdr.ToString(), @"Content-Length:\s*(\d+)");
        if (!m.Success) throw new McpException($"No Content-Length in bridge response header: {hdr}");
        var buf = new byte[int.Parse(m.Groups[1].Value)];
        pipe.ReadExactlyAsync(buf, cts.Token).AsTask().GetAwaiter().GetResult();

        var resp = JsonNode.Parse(buf)!;
        if (resp["error"] is JsonNode err) throw new McpException($"Bridge error from {method}: {err.ToJsonString()}");
        return resp["result"];
    }

    // Desktop starts its own msmdsrv.exe as a child process and writes the port to
    // msmdsrv.port.txt in the workspace Data folder given by -s on its command line.
    // The Store build keeps that folder under %USERPROFILE%\Microsoft\Power BI Desktop Store App,
    // not under %LOCALAPPDATA%, so it is read from the process instead of guessed.
    public static int AsPort(int pid)
    {
        var cmd = Wmi($"SELECT CommandLine FROM Win32_Process WHERE Name = 'msmdsrv.exe' AND ParentProcessId = {pid}", "CommandLine").FirstOrDefault()?.ToString();
        if (cmd == null) throw new McpException($"Desktop PID {pid} has no Analysis Services process yet. The model is still loading; retry in a few seconds.");
        var m = System.Text.RegularExpressions.Regex.Match(cmd, "-s\\s+\"([^\"]+)\"");
        if (!m.Success) throw new McpException($"Cannot find the workspace folder in the msmdsrv command line: {cmd}");
        var portFile = Path.Combine(m.Groups[1].Value, "msmdsrv.port.txt");
        if (!System.IO.File.Exists(portFile)) throw new McpException("Analysis Services has not written its port file yet. The model is still loading; retry in a few seconds.");
        // The file is UTF-16 without a BOM, so ReadAllText's default UTF-8 would return garbage.
        return int.Parse(System.IO.File.ReadAllText(portFile, Encoding.Unicode).Trim('\0', ' ', '\r', '\n', '\uFEFF'));
    }

    // Visible top-level windows of Desktop owned by its main window: error boxes,
    // confirmations, "Something went wrong". Text and button captions come from UI
    // Automation, under a timeout because UIA blocks on a hung window.
    public static List<Dialog> Dialogs(int pid, IntPtr main)
    {
        var hs = new List<IntPtr>();
        Win32.EnumWindows((h, _) =>
        {
            Win32.GetWindowThreadProcessId(h, out var wpid);
            if (wpid == pid && h != main && Win32.IsWindowVisible(h) && Win32.GetWindow(h, 4 /*GW_OWNER*/) == main
                && Win32.GetWindowRect(h, out var r) && r.R - r.L > 100 && r.B - r.T > 50)
                hs.Add(h);
            return true;
        }, IntPtr.Zero);
        return hs.Select(Describe).OfType<Dialog>().ToList();
    }

    // Null when the dialog closed while it was being read.
    static Dialog? Describe(IntPtr h)
    {
        var title = new StringBuilder(512);
        Win32.GetWindowText(h, title, title.Capacity);
        // Desktop's Refresh and Load dialogs are web pages in an embedded Chromium, which
        // builds its accessibility tree only after the first UI Automation request: the
        // first read finds no text and no buttons, so a failed load looked like a progress
        // window. Read again until something is there, up to 2 s.
        // A read still hanging on this window (UIA blocks on a hung window) is waited on again
        // instead of starting another, so polls do not pile up pool threads behind it.
        if (!Reading.TryGetValue(h, out var uia) || uia.IsCompleted)
        {
            uia = Reading[h] = Task.Run(() => ReadDialog(h));
            uia.ContinueWith(t => Reading.TryRemove(new(h, t)), TaskScheduler.Default);
        }
        var win32Title = title.ToString();
        if (!Done(uia, TimeSpan.FromSeconds(4))) return new(h, win32Title, "(UI Automation did not answer within 4 s)", []);
        // The dialog can close while it is being read; that must not fail the tool call, and
        // a dialog that is gone is left out of the list instead of showing as an error.
        if (uia.IsFaulted)
        {
            var ex = uia.Exception!.GetBaseException();
            if (ex is System.Windows.Automation.ElementNotAvailableException || !Win32.IsWindow(h) || !Win32.IsWindowVisible(h)) return null;
            return new(h, win32Title, $"(UI Automation error: {ex.Message})", []);
        }
        var r = uia.Result;
        return new(h, win32Title != "" ? win32Title : r.Heading, string.Join(" / ", r.Texts), r.Buttons.ToArray());
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, Task<(string Heading, List<string> Texts, List<string> Buttons)>> Reading = new();

    static (string Heading, List<string> Texts, List<string> Buttons) ReadDialog(IntPtr h)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var (heading, texts, buttons) = ("", new List<string>(), new List<string>());
            try
            {
                var el = System.Windows.Automation.AutomationElement.FromHandle(h);
                foreach (System.Windows.Automation.AutomationElement e in el.FindAll(System.Windows.Automation.TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition))
                {
                    var name = e.Current.Name?.Trim();
                    if (string.IsNullOrEmpty(name)) continue;
                    var type = e.Current.ControlType;
                    // The web dialogs' title-bar X is also captioned "Close"; leaving it out
                    // makes a half-built tree read as empty, and the footer Close (a failed
                    // load) distinct from a dialog that is still loading.
                    if (type == System.Windows.Automation.ControlType.Button) { if (!(e.Current.ClassName ?? "").Contains("role-close")) buttons.Add(name); }
                    // The web dialog's title ("Refresh", "Load"); its window has none.
                    else if (type == System.Windows.Automation.ControlType.Window && heading == "") heading = name;
                    // Only repeats in a row are dropped: the Load dialog gives the same error
                    // once per table, and each table must keep its own line.
                    else if (type == System.Windows.Automation.ControlType.Text && name != heading && (texts.Count == 0 || texts[^1] != name)) texts.Add(name);
                }
            }
            // The tree changes while Chromium builds it.
            catch (Exception) when (sw.ElapsedMilliseconds < 2000) { }
            if (texts.Count + buttons.Count > 0 || sw.ElapsedMilliseconds >= 2000) return (heading, texts, buttons);
            Thread.Sleep(250);
        }
    }

    public static bool HasVisibleWindow(int pid)
    {
        var found = false;
        Win32.EnumWindows((h, _) =>
        {
            Win32.GetWindowThreadProcessId(h, out var wpid);
            if (wpid == pid && Win32.IsWindowVisible(h)) { found = true; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    static DateTime StartTime(int pid)
    {
        using var p = TryProcess(pid);
        try { return p?.StartTime ?? DateTime.MinValue; }
        catch (Exception) { return DateTime.MinValue; }
    }

    // After a click, keys or a button press Desktop may open a dialog a moment later
    // ("Do you want to save your changes?" came 0.5 to over 1.7 s after Alt+F4). Poll for
    // at least minMs and until the set of dialogs has not changed for stableMs, at most
    // maxMs, so the reply lists what is actually up.
    public static List<Dialog> SettledDialogs(int pid, IntPtr main, int minMs = 2500, int stableMs = 1000, int maxMs = 4000)
    {
        var sw = Stopwatch.StartNew();
        var last = DialogHandles(pid, main);
        var since = sw.ElapsedMilliseconds;
        while ((sw.ElapsedMilliseconds < minMs || sw.ElapsedMilliseconds - since < stableMs) && sw.ElapsedMilliseconds < maxMs)
        {
            Thread.Sleep(250);
            var now = DialogHandles(pid, main);
            if (!now.SetEquals(last)) { last = now; since = sw.ElapsedMilliseconds; }
        }
        return Dialogs(pid, main);
    }

    static HashSet<IntPtr> DialogHandles(int pid, IntPtr main)
    {
        var hs = new HashSet<IntPtr>();
        Win32.EnumWindows((h, _) =>
        {
            Win32.GetWindowThreadProcessId(h, out var wpid);
            if (wpid == pid && h != main && Win32.IsWindowVisible(h) && Win32.GetWindow(h, 4 /*GW_OWNER*/) == main) hs.Add(h);
            return true;
        }, IntPtr.Zero);
        return hs;
    }

    // Task.Wait throws when the task failed; callers want to look at the task instead.
    public static bool Done(Task t, TimeSpan wait)
    {
        try { return t.Wait(wait); }
        catch (AggregateException) { return true; }
    }

    // The .pbip or .pbix Desktop was started with; still known when the bridge no longer answers.
    public static string? CommandLineFile(int pid)
    {
        var cmd = Wmi($"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {pid}", "CommandLine").FirstOrDefault()?.ToString() ?? "";
        var m = System.Text.RegularExpressions.Regex.Match(cmd, "\"([^\"]+\\.pbi[px])\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    // One property of each WMI result. The collection and its objects hold COM handles
    // until disposed.
    static List<object?> Wmi(string query, string property)
    {
        using var q = new ManagementObjectSearcher(query);
        using var rs = q.Get();
        var values = new List<object?>();
        foreach (ManagementObject o in rs) using (o) values.Add(o[property]);
        return values;
    }

    // CPU time of Desktop and its Analysis Services child, to tell a slow load from a hang.
    // A process that exited in between counts as zero.
    public static TimeSpan CpuTime(int pid)
    {
        static TimeSpan Of(int id)
        {
            using var p = TryProcess(id);
            try { return p?.TotalProcessorTime ?? TimeSpan.Zero; }
            catch (InvalidOperationException) { return TimeSpan.Zero; }
        }
        return Wmi($"SELECT ProcessId FROM Win32_Process WHERE Name = 'msmdsrv.exe' AND ParentProcessId = {pid}", "ProcessId")
            .Aggregate(Of(pid), (t, id) => t + Of(Convert.ToInt32(id)));
    }

    // Whether Desktop is still working: the CPU time of Desktop and the processes below it
    // went up within the last `Stalled`. During a shutdown under heavy guest load the longest
    // span without any rise was 5 to 10 s; a hang shows none at all. Child processes end
    // during the shutdown, so a drop resets the baseline instead of counting.
    public sealed class CpuWatch(int pid)
    {
        TimeSpan last = TreeCpuTime(pid);
        readonly Stopwatch sinceRise = Stopwatch.StartNew();

        public TimeSpan Idle
        {
            get
            {
                var now = TreeCpuTime(pid);
                if (now > last) sinceRise.Restart();
                last = now;
                return sinceRise.Elapsed;
            }
        }
    }

    public static readonly TimeSpan Stalled = TimeSpan.FromSeconds(20);

    // CPU share of one core, Desktop plus every process below it, at or under which Desktop
    // counts as idle. Measured on a 14-table report with two other Desktops running: idle 1 to
    // 7 % per second; while it evaluated its queries after a reload 40 to 120 %; the hung
    // Desktop after a Refresh press 6 to 8 % (Desktop and engine).
    public const double IdleCpuShare = 0.15;

    // CPU time of Desktop and every process below it: the engine, the Mashup containers and
    // WebView2 with its own children. After "Don't save" Desktop itself used almost no CPU for
    // 30 s and more while it waited for its WebView2 and Mashup child processes to end.
    public static TimeSpan TreeCpuTime(int pid)
    {
        var children = new Dictionary<int, List<int>>();
        var created = new Dictionary<int, string>();
        using (var q = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, CreationDate FROM Win32_Process"))
        using (var rs = q.Get())
            foreach (ManagementObject o in rs)
                using (o)
                {
                    var id = Convert.ToInt32(o["ProcessId"]);
                    var parent = Convert.ToInt32(o["ParentProcessId"]);
                    // WMI dates (yyyymmddHHMMSS.ffffff+zzz) sort as text.
                    created[id] = o["CreationDate"]?.ToString() ?? "";
                    if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
                    list.Add(id);
                }
        var total = TimeSpan.Zero;
        var todo = new Stack<int>([pid]);
        while (todo.Count > 0)
        {
            var id = todo.Pop();
            using var p = TryProcess(id);
            try { total += p?.TotalProcessorTime ?? TimeSpan.Zero; }
            catch (InvalidOperationException) { }
            // A parent PID can belong to an older, ended process and be reused: a child counts
            // only when it started after its parent. That also rules out cycles.
            foreach (var c in children.GetValueOrDefault(id) ?? [])
                if (string.CompareOrdinal(created[c], created.GetValueOrDefault(id, "")) > 0) todo.Push(c);
        }
        return total;
    }

    // Desktop goes on working after file.reload/v1: the bridge reports the file again while
    // Desktop still evaluates every query of the model (2 to 30 s more, with the tree at 40 to
    // 120 % of one core), and a Refresh press shortly after those evaluations hung Desktop for
    // good. Ready means, on every 1 s poll for `quiet` in a row: the bridge answers with the
    // file, no window of Desktop's own (progress window or dialog) is open, the window responds,
    // and Desktop with all its child processes uses at most IdleCpuShare of one core.
    // Returns null when ready. Otherwise the reason when `limit` ran out, or at once when
    // Desktop shows the signs of the hang (Hung) for HangAfter.
    public static Busy? WaitReady(int pid, TimeSpan quiet, TimeSpan limit)
    {
        var sw = Stopwatch.StartNew();
        var calm = Stopwatch.StartNew();
        var cpu = (Time: TreeCpuTime(pid), At: sw.Elapsed);
        var hung = new Stopwatch();
        while (true)
        {
            Thread.Sleep(1000);
            var main = MainHandle(pid);
            var responding = Responding(pid);
            if (responding == null) return new("Desktop exited", false);
            var now = (Time: TreeCpuTime(pid), At: sw.Elapsed);
            var share = (now.Time - cpu.Time).TotalSeconds / Math.Max(0.001, (now.At - cpu.At).TotalSeconds);
            cpu = now;
            var state = BridgeState(pid);
            var windows = main == IntPtr.Zero ? [] : Dialogs(pid, main);
            var busy = state ?? (main == IntPtr.Zero ? "no main window"
                : windows.Count > 0 ? DialogSummary(windows)
                : responding != true ? "the window does not respond"
                : share > IdleCpuShare ? $"Desktop and its child processes use {share:P0} of one CPU core"
                : "");
            if (Hung(state, windows, share)) { if (!hung.IsRunning) hung.Restart(); }
            else hung.Reset();
            if (hung.Elapsed >= HangAfter)
                return new($"for {hung.Elapsed.TotalSeconds:F0} s only Desktop's progress window ({string.Join("; ", windows)}), the Desktop Bridge answers HostNotReady, and Desktop with its child processes uses {share:P0} of one CPU core", true);
            if (busy != "") calm.Restart();
            else if (calm.Elapsed >= quiet) return null;
            if (sw.Elapsed >= limit) return new(busy == "" ? $"quiet for only {calm.Elapsed.TotalSeconds:F0} s" : busy, false);
        }
    }

    public record Busy(string Reason, bool Hung);

    // The hang after a Refresh press (TRAPS.md): Desktop's progress window ("Working on it", no
    // buttons) and nothing else, the bridge HostNotReady, and the CPU of an idle Desktop. A
    // reload shows the same window and HostNotReady too, but for about 5 s and mostly at 60 %
    // of one core and more.
    public static bool Hung(string? bridgeState, List<Dialog> windows, double share) =>
        bridgeState == HostNotReadyText && windows.Count > 0 && windows.All(d => d.Buttons.Length == 0) && share <= IdleCpuShare;

    // Both hangs lasted until Desktop was ended (7 and 12 min); a reload shows the progress
    // window with HostNotReady for about 5 s.
    public static readonly TimeSpan HangAfter = TimeSpan.FromSeconds(30);

    const string HostNotReadyText = "the Desktop Bridge answers HostNotReady";

    // null when the bridge answers with a file open, else why not.
    public static string? BridgeState(int pid)
    {
        try
        {
            var f = (string?)Bridge(pid, "application.state.get/v1", new { }, TimeSpan.FromSeconds(3), connectMs: 1000)?["currentFilePath"];
            return string.IsNullOrEmpty(f) ? "the bridge reports no file open" : null;
        }
        catch (McpException ex) { return ex.Message.Contains("HostNotReady") ? HostNotReadyText : ex.Message; }
    }

    // Zero when the process has exited or has no main window yet.
    public static IntPtr MainHandle(int pid)
    {
        using var p = TryProcess(pid);
        try { return p?.MainWindowHandle ?? IntPtr.Zero; }
        catch (InvalidOperationException) { return IntPtr.Zero; }
    }

    public static IntPtr MainWindow(int pid)
    {
        var h = MainHandle(pid);
        if (h == IntPtr.Zero) throw new McpException($"Desktop PID {pid} has no main window yet.");
        return h;
    }
}

static partial class Win32
{
    public const nint DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4;
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(nint value);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint x, uint y, int d, UIntPtr e);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint f, UIntPtr e);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
}
