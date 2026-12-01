using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.AnalysisServices.AdomdClient;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace PbiDesktopMcp;

[McpServerToolType]
public static class Tools
{
    const string PbipDoc = ".pbip or .pbix file open in Desktop, as a Mac path (~/dev/..., /Users/...) or guest path. Optional when only one Desktop instance runs; needed to choose one when several run.";
    const string DialogsDoc = " Every reply ends with a 'dialogs:' line listing any open Desktop dialog (title, text, buttons), except when several Desktop instances run and the call failed before one was chosen.";
    static readonly JsonSerializerOptions Json = new()
    {
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
        // Keep non-ASCII text and quotes readable; the output is text for a model, not HTML.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // Claude's API downscales any image whose long edge exceeds 1568 px, so the model
    // never sees full-size window pixels. The screenshot is downscaled here instead
    // and input maps image pixels back with the same scale and origin.
    const int MaxImageEdge = 1568;
    record Capture(double Scale, int X, int Y);
    static readonly System.Collections.Concurrent.ConcurrentDictionary<int, Capture> LastCapture = new();

    static double ScaleFor(int width, int height) => Math.Max(1.0, Math.Max(width, height) / (double)MaxImageEdge);

    [McpServerTool(Name = "screenshot", ReadOnly = true)]
    [Description("PNG of the Power BI Desktop main window plus any open Desktop dialog, downscaled so the long edge is at most 1568 px. Works when the window is covered by other windows. Pixels in this image are the x, y the input tool takes; the text output gives window size, image size and scale. To read small text, pass x, y, width, height: a region in pixels of the last full screenshot, returned at native resolution (downscaled only if its long edge is over 1568 px). A region screenshot does not change the pixels input takes: those stay the last full screenshot's." + DialogsDoc)]
    public static IEnumerable<ContentBlock> Screenshot(
        [Description("Region left, in pixels of the last full screenshot. Pass x, y, width, height together, or none.")] int? x = null,
        [Description("Region top, in pixels of the last full screenshot.")] int? y = null,
        [Description("Region width, in pixels of the last full screenshot.")] int? width = null,
        [Description("Region height, in pixels of the last full screenshot.")] int? height = null,
        [Description(PbipDoc)] string? pbip = null)
    {
        var region = new[] { x, y, width, height };
        if (region.Any(v => v != null) && region.Any(v => v == null)) throw new McpException("Pass x, y, width and height together, or none.");
        if (width <= 0 || height <= 0) throw new McpException("width and height must be positive.");
        var inst = Desktop.Pick(pbip);
        var h = Desktop.MainWindow(inst.Pid);
        // A minimised window renders as an empty title bar. Restore without taking focus.
        if (Win32.IsIconic(h)) { Win32.ShowWindow(h, 4 /*SW_SHOWNOACTIVATE*/); Thread.Sleep(800); }
        var dialogs = Desktop.Dialogs(inst.Pid, h);
        if (!Win32.GetWindowRect(h, out var mainRect) || mainRect.R <= mainRect.L || mainRect.B <= mainRect.T)
            throw new McpException($"Desktop's main window (PID {inst.Pid}) has no size right now: minimised or closing. Retry in a few seconds.");
        // A dialog is its own top-level window, so PrintWindow of the main window misses
        // it. Capture each window and paint the dialogs on top, over the union of their rects.
        // A dialog that closed since Dialogs() has no rect (an empty Bitmap throws): left out.
        var shown = new List<(IntPtr Handle, Win32.RECT Rect)> { (h, mainRect) };
        foreach (var d in dialogs)
            if (Win32.IsWindow(d.Handle) && Win32.GetWindowRect(d.Handle, out var r) && r.R > r.L && r.B > r.T) shown.Add((d.Handle, r));
        dialogs = dialogs.Where(d => shown.Any(w => w.Handle == d.Handle)).ToList();
        var windows = shown.Select(w => w.Handle).ToArray();
        var rects = shown.Select(w => w.Rect).ToArray();
        int ux = rects.Min(r => r.L), uy = rects.Min(r => r.T);
        using var bmp = new Bitmap(rects.Max(r => r.R) - ux, rects.Max(r => r.B) - uy, PixelFormat.Format32bppArgb);
        string how;
        using (var g = Graphics.FromImage(bmp))
        {
            // PrintWindow sends WM_PRINT and waits for the window's UI thread. If that thread
            // hangs, fall back to copying the screen, which needs Desktop to be uncovered.
            var parts = Task.Run(() => PrintAll(windows, rects));
            if (Desktop.Done(parts, TimeSpan.FromSeconds(10)))
            {
                if (parts.IsFaulted) throw parts.Exception!.GetBaseException();
                for (var i = 0; i < parts.Result.Length; i++)
                    if (parts.Result[i] is { } part)
                        using (part) g.DrawImage(part, rects[i].L - ux, rects[i].T - uy);
                how = "PrintWindow";
            }
            else
            {
                // The parts still arrive if PrintWindow ever returns; free their GDI handles then.
                parts.ContinueWith(t => { if (t.IsCompletedSuccessfully) foreach (var b in t.Result) b?.Dispose(); }, TaskScheduler.Default);
                g.CopyFromScreen(ux, uy, 0, 0, bmp.Size);
                how = "screen copy (Desktop did not answer PrintWindow within 10 s; covered parts show other windows)";
            }
        }
        string text;
        Bitmap img;
        if (x == null)
        {
            var scale = ScaleFor(bmp.Width, bmp.Height);
            img = new Bitmap(bmp, (int)Math.Round(bmp.Width / scale), (int)Math.Round(bmp.Height / scale));
            LastCapture[inst.Pid] = new(scale, ux, uy);
            text = $"PID {inst.Pid}, {inst.File ?? "file unknown"}, window {bmp.Width}x{bmp.Height}, image {img.Width}x{img.Height}, scale {scale:F3}, unsaved={inst.Unsaved}, via {how}";
        }
        else
        {
            // The region is in pixels of the last full screenshot, the same mapping input uses;
            // without one yet, the mapping a full screenshot would get.
            var cap = LastCapture.TryGetValue(inst.Pid, out var c) ? c : new(ScaleFor(bmp.Width, bmp.Height), ux, uy);
            int L = cap.X - ux + (int)Math.Round(x.Value * cap.Scale), T = cap.Y - uy + (int)Math.Round(y!.Value * cap.Scale);
            int R = cap.X - ux + (int)Math.Round((x.Value + width!.Value) * cap.Scale), B = cap.Y - uy + (int)Math.Round((y.Value + height!.Value) * cap.Scale);
            (L, T, R, B) = (Math.Clamp(L, 0, bmp.Width), Math.Clamp(T, 0, bmp.Height), Math.Clamp(R, 0, bmp.Width), Math.Clamp(B, 0, bmp.Height));
            if (R - L < 1 || B - T < 1) throw new McpException($"The region ({x},{y}) {width}x{height} lies outside the window (last full screenshot scale {cap.Scale:F3}).");
            using var crop = bmp.Clone(new Rectangle(L, T, R - L, B - T), bmp.PixelFormat);
            var scale = ScaleFor(crop.Width, crop.Height);
            img = new Bitmap(crop, (int)Math.Round(crop.Width / scale), (int)Math.Round(crop.Height / scale));
            text = $"PID {inst.Pid}, {inst.File ?? "file unknown"}, region ({x},{y}) {width}x{height} of the last full screenshot (scale {cap.Scale:F3}) = window pixels ({L},{T}) {R - L}x{B - T}, image {img.Width}x{img.Height}, scale {scale:F3}{(scale > 1 ? "" : " (native)")}. input still takes pixels of the last full screenshot. unsaved={inst.Unsaved}, via {how}";
        }
        using var ms = new MemoryStream();
        using (img) img.Save(ms, ImageFormat.Png);
        return
        [
            new TextContentBlock { Text = text },
            ImageContentBlock.FromBytes(ms.ToArray(), "image/png"),
            DialogsLine(dialogs),
        ];
    }

    // On a failure the parts already printed are freed, not left to the finalizer. A dialog
    // that closed while being printed gives a null part (left out), not an error.
    static Bitmap?[] PrintAll(IntPtr[] windows, Win32.RECT[] rects)
    {
        var done = new List<Bitmap?>();
        try
        {
            for (var i = 0; i < windows.Length; i++)
            {
                try { done.Add(PrintOne(windows[i], rects[i])); }
                catch (McpException) when (i > 0 && !Win32.IsWindow(windows[i])) { done.Add(null); }
            }
            return [.. done];
        }
        catch
        {
            foreach (var b in done) b?.Dispose();
            throw;
        }
    }

    static Bitmap PrintOne(IntPtr w, Win32.RECT r)
    {
        var part = new Bitmap(r.R - r.L, r.B - r.T, PixelFormat.Format32bppArgb);
        bool ok;
        using (var g = Graphics.FromImage(part))
        {
            var hdc = g.GetHdc();
            // PW_RENDERFULLCONTENT (2): without it the report canvas, which is web content
            // composed by DWM, comes out black.
            ok = Win32.PrintWindow(w, hdc, 2);
            g.ReleaseHdc(hdc);
        }
        if (ok) return part;
        part.Dispose();
        throw new McpException("PrintWindow failed.");
    }

    [McpServerTool(Name = "refresh", Destructive = false, Idempotent = true)]
    [Description("Full data refresh of the model open in Desktop, the same as clicking Refresh on Desktop's Home ribbon: re-runs every query and also adds new source columns (schema sync), which a Power BI service refresh never does. Waits until Desktop's Refresh dialog closes and the model reports a new refresh time. Desktop can ignore a press right after loading a file: with no Refresh dialog and no new refresh time 10 s after a press it presses again, at most 3 presses, and the reply says so. Returns FAILED with every per-table error as soon as that dialog shows errors; the dialog then stays open (close it with input dialogButton \"Close\"). After timeoutSeconds it presses Cancel and returns the dialog's text. Refuses to start while a Desktop dialog is open. Before pressing it waits up to 60 s until Desktop is ready (bridge answers with the file, no progress window, Desktop and its child processes idle for 3 s), because a press while Desktop still works on a reload hung it for good; it refuses when Desktop is still busy then. When a press hangs Desktop (no Refresh dialog, only Desktop's progress window, the bridge HostNotReady, no CPU use, for 30 s) it returns at once and says to call restart_desktop. Never run it in parallel with apply_external_changes." + DialogsDoc)]
    public static CallToolResult Refresh(
        [Description("Give up after this many seconds (default 300).")] int timeoutSeconds = 300,
        [Description(PbipDoc)] string? pbip = null)
    {
        timeoutSeconds = Seconds(timeoutSeconds);
        using var turn = TakeTurn("refresh", out var busy);
        if (turn == null) return busy!;
        var inst = Desktop.Pick(pbip);
        var main = Desktop.MainWindow(inst.Pid);
        var open = Desktop.Dialogs(inst.Pid, main);
        if (open.Any(d => d.Buttons.Length > 0)) return Text("Refused: a Desktop dialog is open. Close it first (input dialogButton), then retry.", open, error: true);
        // A press while Desktop still works on a reload (its own, or a file change applied
        // from the banner) hung Desktop for good. Press only once Desktop is ready.
        if (Desktop.WaitReady(inst.Pid, ReadyQuiet, TimeSpan.FromSeconds(60)) is { } notReady)
            return Text(notReady.Hung
                ? $"Refused: Desktop is stuck ({notReady.Reason}), so Refresh was not pressed. Desktop does not recover from this: call restart_desktop."
                : $"Refused: Desktop is still busy after 60 s of waiting ({notReady.Reason}), so Refresh was not pressed. Retry when it has finished.", Desktop.Dialogs(inst.Pid, main), error: true);

        // Not a TMSL refresh through Analysis Services: that one binds the model's existing
        // columns only, drops a new source column silently and reported success on a model
        // Desktop cannot load (a new column named like a measure). See TRAPS.md.
        var start = DateTime.UtcNow.AddSeconds(-2);
        var sw = Stopwatch.StartNew();
        CallToolResult? Press()
        {
            var pressed = Task.Run(() => PressRibbonRefresh(main));
            if (!Desktop.Done(pressed, TimeSpan.FromSeconds(15)))
            {
                // The press can still land and start a refresh: hold the turn until it is done.
                turn.ReleaseAfter(pressed.ContinueWith(_ => WhileRefreshDialog(inst.Pid, main), TaskScheduler.Default));
                return Text("Could not press Desktop's Refresh button within 15 s.", Desktop.Dialogs(inst.Pid, main), error: true);
            }
            return pressed.IsFaulted
                ? Text($"Could not press Desktop's Refresh button: {pressed.Exception!.GetBaseException().Message}", Desktop.Dialogs(inst.Pid, main), error: true)
                : null;
        }
        if (Press() is { } notPressed) return notPressed;

        var where = $"PID {inst.Pid}, {inst.File}";
        // A press Desktop takes shows the Refresh dialog within about 1 s, even one sent the
        // moment the button turns enabled during a load. Right after a cold start Desktop once
        // took the press (focus moved to the button) and did nothing: no dialog, no refresh, the
        // model still empty 37 s later, and a second press 10 s after that refreshed normally.
        // Every readiness signal said ready (button enabled, window responding, bridge has the
        // file, no dialog), so the only proof that Desktop took a press is its effect. A press
        // with no dialog, no other dialog and no new refresh time after 10 s was dropped (a
        // dropped press is not queued), so press again, at most 3 presses. See TRAPS.md.
        var presses = 1;
        var lastPress = sw.Elapsed;
        var seen = false;
        var failedReads = 0;
        TimeSpan? otherSince = null;
        // A press that hung Desktop: no Refresh dialog ever, only Desktop's progress window
        // ("Working on it"), the bridge answering HostNotReady, and almost no CPU. A taken press
        // shows the Refresh dialog within about 1 s; both hangs stayed like this until Desktop
        // was ended (150 s and more), so waiting out the timeout only delays restart_desktop.
        TimeSpan? hungSince = null;
        (TimeSpan Time, TimeSpan At)? cpu = null;
        while (true)
        {
            Thread.Sleep(1000);
            var dialogs = Desktop.Dialogs(inst.Pid, main);
            var progress = dialogs.FirstOrDefault(IsRefreshDialog);
            if (!seen && progress == null && dialogs.Count > 0 && dialogs.All(d => d.Buttons.Length == 0))
            {
                var now = (Time: Desktop.TreeCpuTime(inst.Pid), At: sw.Elapsed);
                var share = cpu is { } c ? (now.Time - c.Time).TotalSeconds / Math.Max(0.001, (now.At - c.At).TotalSeconds) : double.MaxValue;
                cpu = now;
                hungSince = Desktop.Hung(Desktop.BridgeState(inst.Pid), dialogs, share) ? hungSince ?? sw.Elapsed : null;
                if (hungSince != null && sw.Elapsed - hungSince >= Desktop.HangAfter)
                    return Text($"Refresh hung ({where}): {sw.Elapsed.TotalSeconds:F0} s after the press there is still no Refresh dialog, only Desktop's progress window; the Desktop Bridge answers HostNotReady, and Desktop with its child processes uses {share:P0} of one CPU core. Desktop does not recover from this: call restart_desktop.", dialogs, error: true);
            }
            else (hungSince, cpu) = (null, null);
            if (progress != null)
            {
                seen = true;
                // While it loads the footer offers Cancel; once it failed only Close is left, with
                // the per-table errors. A read taken while Chromium builds the tree can have
                // neither, so a failure needs text and must be seen on two reads in a row.
                var failed = progress.Buttons.Contains("Close") && !progress.Buttons.Contains("Cancel") && progress.Text != "";
                failedReads = failed ? failedReads + 1 : 0;
                if (failedReads >= 2)
                    return Text($"Refresh FAILED after {sw.Elapsed.TotalSeconds:F0} s ({where}). Desktop's {progress.Title} dialog shows:\n  {progress.Text.Replace(" / ", "\n  ")}\nThe dialog stays open: close it with input dialogButton \"Close\".", dialogs, error: true);
            }
            if (dialogs.Any(d => d.Text.Contains("PackageSession")))
                return Text("Refresh failed: Desktop lost its session (\"Could not find a PackageSession\"). Close the dialogs with input dialogButton \"Cancel\", then close_desktop with reopen: true, then retry.", dialogs, error: true);
            // Any other dialog with buttons (a credentials prompt, an error box) waits for the user.
            otherSince = dialogs.Any(d => d != progress && d.Buttons.Length > 0) ? otherSince ?? sw.Elapsed : null;
            if (otherSince != null && sw.Elapsed - otherSince >= TimeSpan.FromSeconds(5))
            {
                // The refresh may go on behind that dialog.
                turn.ReleaseAfter(Task.Run(() => WhileRefreshDialog(inst.Pid, main)));
                return Text($"Refresh blocked by a Desktop dialog after {sw.Elapsed.TotalSeconds:F0} s ({where}). Close it (input dialogButton) and check with screenshot.", dialogs, error: true);
            }
            // No dialog left: done if the model says it was refreshed after the click. A small
            // model can finish before the first look, so this does not wait for the dialog.
            // Desktop keeps the dialog open for a minute and more after the last partition is
            // written (67 s on a real report), so the partition time is not when it finished.
            if (dialogs.Count == 0 && LastRefresh(inst) is { } at && at >= start)
                return Text($"Refresh succeeded in {sw.Elapsed.TotalSeconds:F0} s ({where}); Desktop finished at {DateTime.UtcNow:HH:mm:ss} UTC, last table loaded at {at:HH:mm:ss} UTC.{Ignored(presses)}", dialogs);
            if (!seen && dialogs.Count == 0 && sw.Elapsed - lastPress >= TimeSpan.FromSeconds(10) && sw.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
            {
                if (presses == 3)
                    return Text($"Refresh did not start: Desktop ignored 3 presses of its Refresh button, 10 s apart (no Refresh dialog, the model's refresh time did not change) ({where}). Check with screenshot.", dialogs, error: true);
                if (Press() is { } notPressed2) return notPressed2;
                presses++;
                lastPress = sw.Elapsed;
                continue;
            }
            if (sw.Elapsed < TimeSpan.FromSeconds(timeoutSeconds)) continue;
            var cancel = "";
            var cancelled = false;
            if (progress != null)
            {
                var press = Task.Run(() => PressButton([progress], "Cancel"));
                cancel = !Desktop.Done(press, TimeSpan.FromSeconds(10)) ? " Cancel did not answer within 10 s."
                    : press.IsFaulted ? $" Pressing Cancel failed: {press.Exception!.GetBaseException().Message}"
                    : press.Result.Ok ? " Pressed Cancel." : $" Cancel was not pressed: {press.Result.Text}";
                cancelled = cancel == " Pressed Cancel.";
                // Cancelled or not, the refresh goes on in Desktop for a while: hold the turn
                // until the Refresh dialog is gone, so a refresh or reload does not start next to it.
                turn.ReleaseAfter(press.ContinueWith(_ => WhileRefreshDialog(inst.Pid, main), TaskScheduler.Default));
            }
            // Right after the press the dialog still offers Cancel; give it a few seconds to
            // close or change so the dialogs line does not read as if nothing was pressed.
            var after = Desktop.Dialogs(inst.Pid, main);
            for (var w = Stopwatch.StartNew(); cancelled && w.Elapsed < TimeSpan.FromSeconds(5) && after.Any(d => IsRefreshDialog(d) && d.Buttons.Contains("Cancel") && !ShowsCancelling(d)); after = Desktop.Dialogs(inst.Pid, main))
                Thread.Sleep(500);
            // A read taken while Chromium rebuilds the tree has no buttons yet
            // ("Cancelling... / Slow (buttons: )"): read again for up to 3 s.
            for (var w = Stopwatch.StartNew(); cancelled && w.Elapsed < TimeSpan.FromSeconds(3) && after.Any(d => IsRefreshDialog(d) && d.Buttons.Length == 0 && !ShowsCancelling(d)); after = Desktop.Dialogs(inst.Pid, main))
                Thread.Sleep(300);
            if (cancelled && after.Any(d => IsRefreshDialog(d) && (d.Buttons.Contains("Cancel") || ShowsCancelling(d))))
                cancel += " Desktop is still cancelling.";
            return Text($"Refresh timed out after {timeoutSeconds} s ({where}).{cancel} {(progress == null ? "No Refresh dialog was open." : $"Desktop's {progress.Title} dialog showed:\n  {progress.Text.Replace(" / ", "\n  ")}")}", after, error: true);
        }
    }

    // How long Desktop must be ready in a row before Refresh is pressed or a reload returns.
    // The two hangs came 0.3 and 1.4 s after Desktop's last query evaluation of the reload.
    static readonly TimeSpan ReadyQuiet = TimeSpan.FromSeconds(3);

    static string Ignored(int presses) => presses == 1 ? "" : $" Desktop ignored the first {(presses == 2 ? "press" : $"{presses - 1} presses")} of its Refresh button (no Refresh dialog within 10 s) and took press {presses}.";

    // "Refresh" from the ribbon, "Load" from the "Refresh now" banner.
    static bool IsRefreshDialog(Dialog d) => d.Title is "Refresh" or "Load";

    // After Cancel a table's line reads "Cancelling..." until Desktop has stopped it.
    static bool ShowsCancelling(Dialog d) => d.Text.Contains("Cancelling", StringComparison.OrdinalIgnoreCase);

    // Returns once no Refresh or Load dialog is open, or after 2 min.
    static void WhileRefreshDialog(int pid, IntPtr main)
    {
        var wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromMinutes(2) && Desktop.Dialogs(pid, main).Any(IsRefreshDialog)) Thread.Sleep(1000);
    }

    static void PressRibbonRefresh(IntPtr main)
    {
        var root = AutomationElement.FromHandle(main);
        var refresh = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, "Refresh"),
            new PropertyCondition(AutomationElement.IsInvokePatternAvailableProperty, true));
        var button = root.FindFirst(TreeScope.Descendants, refresh);
        if (button == null)
        {
            // Another ribbon tab is showing; Refresh is on Home.
            var home = root.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem),
                new PropertyCondition(AutomationElement.NameProperty, "Home")))
                ?? throw new McpException("Neither a Refresh button nor the Home ribbon tab was found.");
            ((SelectionItemPattern)home.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            Thread.Sleep(500);
            button = root.FindFirst(TreeScope.Descendants, refresh) ?? throw new McpException("No Refresh button on the Home ribbon tab.");
        }
        ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    }

    // Latest partition refresh time (UTC) the engine reports, or null while it cannot answer.
    static DateTime? LastRefresh(Instance inst)
    {
        try
        {
            using var conn = Open(inst);
            using var cmd = new AdomdCommand("SELECT [RefreshedTime] FROM $SYSTEM.TMSCHEMA_PARTITIONS", conn) { CommandTimeout = 10 };
            using var rdr = cmd.ExecuteReader();
            DateTime? max = null;
            while (rdr.Read()) if (!rdr.IsDBNull(0) && (max == null || rdr.GetDateTime(0) > max)) max = rdr.GetDateTime(0);
            return max;
        }
        catch (Exception) { return null; }
    }

    [McpServerTool(Name = "dax_query", ReadOnly = true)]
    [Description("Run a DAX query (EVALUATE or DEFINE ... EVALUATE) or a DMV query (SELECT ... FROM $SYSTEM.TMSCHEMA_TABLES and other $SYSTEM views) against the model open in Desktop. Returns {columns, rows, rowCount, truncated} as JSON. Returns an error after timeoutSeconds, or when a Desktop dialog with buttons (an error box) blocks it." + DialogsDoc)]
    public static CallToolResult DaxQuery(
        [Description("DAX query (EVALUATE ..., DEFINE ... EVALUATE ...) or DMV query (SELECT ... FROM $SYSTEM.<view>).")] string query,
        [Description("Maximum rows returned (default 200). Values below 1 count as 1, above 10000 as 10000.")] int maxRows = 200,
        [Description("Give up after this many seconds (default 60).")] int timeoutSeconds = 60,
        [Description(PbipDoc)] string? pbip = null)
    {
        maxRows = Math.Clamp(maxRows, 1, 10000);
        timeoutSeconds = Seconds(timeoutSeconds);
        var inst = Desktop.Pick(pbip);
        var main = Desktop.MainWindow(inst.Pid);
        // A cancel can come while Open still runs, before there is a command to cancel.
        var gate = new object();
        AdomdCommand? cmd = null;
        var cancelled = false;
        void Cancel() { lock (gate) { cancelled = true; cmd?.Cancel(); } }
        return Watched(inst.Pid, main, "DAX query", timeoutSeconds, null, Cancel, () =>
        {
            using var conn = Open(inst);
            lock (gate)
            {
                if (cancelled) return ("DAX query cancelled before it started.", true);
                cmd = new AdomdCommand(query, conn) { CommandTimeout = timeoutSeconds };
            }
            try
            {
                using var rdr = cmd.ExecuteReader();
                var cols = Enumerable.Range(0, rdr.FieldCount).Select(rdr.GetName).ToArray();
                var rows = new List<object?[]>();
                var truncated = false;
                while (rdr.Read())
                {
                    if (rows.Count == maxRows) { truncated = true; break; }
                    var row = new object?[rdr.FieldCount];
                    for (var i = 0; i < row.Length; i++) row[i] = rdr.IsDBNull(i) ? null : rdr.GetValue(i);
                    rows.Add(row);
                }
                return (JsonSerializer.Serialize(new { columns = cols, rows, rowCount = rows.Count, truncated }, Json), false);
            }
            catch (AdomdException ex)
            {
                return (ex.Message, true);
            }
        });
    }

    [McpServerTool(Name = "apply_external_changes")]
    [Description("Reload the PBIP from disk into Desktop after files were edited outside Desktop (Desktop Bridge file.reload/v1). Same as clicking Apply on the 'files were changed externally' banner. Returns once Desktop is ready again: the file is open, no progress window is up, and Desktop and its child processes have been idle for 3 s (Desktop goes on evaluating every query for seconds after it reports the file open). Wait for it to return before calling refresh or dax_query. If Desktop is stuck after the reload, the reply says so and to call restart_desktop. After a measure change dax_query sees the new definition at once, but report visuals can keep showing cached values until refresh. Returns an error after timeoutSeconds, or when a Desktop dialog with buttons (an error box) blocks it." + DialogsDoc)]
    public static CallToolResult ApplyExternalChanges(
        [Description("Also re-apply the semantic model definition (TMDL). Default true.")] bool reloadModelDefinition = true,
        [Description("Give up after this many seconds (default 300).")] int timeoutSeconds = 300,
        [Description(PbipDoc)] string? pbip = null)
    {
        timeoutSeconds = Seconds(timeoutSeconds);
        using var turn = TakeTurn("apply_external_changes", out var busy);
        if (turn == null) return busy!;
        var inst = Desktop.Pick(pbip);
        var main = Desktop.MainWindow(inst.Pid);
        return Watched(inst.Pid, main, "Reload", timeoutSeconds, turn, null, () =>
        {
            var sw = Stopwatch.StartNew();
            // Watched decides the reply at timeoutSeconds; the bridge call gets its own, longer
            // limit. On a bridge error or timeout (Desktop gives up after 30 s by itself) Desktop
            // can still be reloading, so the wait below runs in every case: the turn is held
            // until the file is open again and Desktop answers.
            System.Text.Json.Nodes.JsonNode? r = null;
            McpException? failed = null;
            try { r = Desktop.Bridge(inst.Pid, "file.reload/v1", new { reloadModelDefinition }, TimeSpan.FromSeconds(Math.Max(timeoutSeconds, 180))); }
            catch (McpException ex) { failed = ex; }
            var ok = (bool?)r?["success"] == true;
            var reply = sw.Elapsed.TotalSeconds;
            // success=true arrives while Desktop is still reopening the file: the canvas is
            // blank and application.state reports no file for another ~20 s. Wait for the
            // file to come back so the next screenshot or query sees the reloaded report.
            var back = false;
            for (var wait = Stopwatch.StartNew(); wait.Elapsed < TimeSpan.FromMinutes(3); Thread.Sleep(1000))
            {
                try { back = !string.IsNullOrEmpty((string?)Desktop.Bridge(inst.Pid, "application.state.get/v1", new { }, TimeSpan.FromSeconds(5))?["currentFilePath"]); }
                catch (McpException) { }
                if (back || !Desktop.Pids().Contains(inst.Pid)) break;
            }
            var open = sw.Elapsed.TotalSeconds;
            // With the file back, Desktop still evaluates every query and applies the result;
            // a Refresh press in that phase hung it for good. Return only once it is ready.
            var notReady = back ? Desktop.WaitReady(inst.Pid, ReadyQuiet, TimeSpan.FromMinutes(3)) : null;
            if (failed != null) throw failed;
            var ready = !back ? "" : notReady == null ? $"; ready after {sw.Elapsed.TotalSeconds:F1} s"
                : notReady.Hung ? $"; Desktop is STUCK after {sw.Elapsed.TotalSeconds:F1} s ({notReady.Reason}): it does not recover from this, call restart_desktop"
                : $"; NOT ready after {sw.Elapsed.TotalSeconds:F1} s ({notReady.Reason}): do not call refresh yet, check with screenshot";
            return ($"file.reload/v1 success={ok} after {reply:F1} s; file open again={back} after {open:F1} s{ready} (PID {inst.Pid}, {inst.File}). Desktop returns to the first page. Visuals may show cached values until refresh.", !ok || !back || notReady != null);
        });
    }

    [McpServerTool(Name = "input")]
    [Description("Last-resort fallback for what no other tool does: click at (x, y), scroll with wheel, zoom the report canvas with zoom, and/or send keys. Clicks, wheel and keys first bring Desktop (or its open dialog) to the foreground; modifiers (ctrl/shift/alt) are held during a click or wheel. x, y are pixels in the image returned by the LAST screenshot call (already downscaled); the tool multiplies them by that screenshot's scale. Wait about 2 s before a screenshot that checks the click. keys use WinForms SendKeys syntax (e.g. '^s', '{ENTER}', '%{F4}'). To close a Desktop dialog, use dialogButton instead of a click. wheel scrolls (negative = down) at x, y or, without them, at the centre of the report canvas; with modifiers 'ctrl' it zooms the canvas. zoom sets the canvas zoom to a percentage through Desktop's Zoom dialog (no foreground, no coordinates)." + DialogsDoc)]
    public static CallToolResult Input(
        [Description("Click x, in pixels of the last screenshot image.")] int? x = null,
        [Description("Click y, in pixels of the last screenshot image.")] int? y = null,
        [Description("Keys to send after the click, SendKeys syntax.")] string? keys = null,
        [Description("Keys held down during the click: 'ctrl', 'shift', 'alt' or a combination like 'ctrl+shift'. Desktop is in edit mode: a plain click on a visual only selects the visual; use 'ctrl' to press a slicer item or button (one Ctrl-click per item, repeated Ctrl-clicks multi-select, Ctrl-click again to deselect).")] string? modifiers = null,
        [Description("Press the button with this caption in the open Desktop dialog, e.g. 'Cancel' (UI Automation, no coordinates needed). Captions are listed in the 'dialogs:' line.")] string? dialogButton = null,
        [Description("Mouse wheel notches instead of a click: negative scrolls down, positive up. Sent at x, y if given (no click then), else at the centre of the report canvas. With modifiers 'ctrl' it zooms the canvas.")] int? wheel = null,
        [Description("Set the report canvas zoom to this percentage, e.g. 100, through Desktop's Zoom dialog (custom level). Use alone.")] int? zoom = null,
        [Description(PbipDoc)] string? pbip = null)
    {
        if ((x == null) != (y == null)) throw new McpException("Pass both x and y, or neither.");
        if (zoom != null && (x != null || wheel != null || keys != null || modifiers != null || dialogButton != null)) throw new McpException("zoom is used alone.");
        var vks = (modifiers ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(m => m.ToLowerInvariant() switch
            {
                "ctrl" => (byte)0x11,
                "shift" => (byte)0x10,
                "alt" => (byte)0x12,
                _ => throw new McpException($"Unknown modifier '{m}'. Use ctrl, shift, alt."),
            }).ToArray();
        if (vks.Length > 0 && x == null && wheel == null) throw new McpException("modifiers apply to a click or wheel; pass x and y, or wheel.");
        using var turn = TakeTurn("input", out var busy, besideReturned: !string.IsNullOrWhiteSpace(dialogButton));
        if (turn == null) return busy!;
        var inst = Desktop.Pick(pbip);
        var h = Desktop.MainWindow(inst.Pid);
        var dialogs = Desktop.Dialogs(inst.Pid, h);

        if (!string.IsNullOrWhiteSpace(dialogButton))
        {
            if (dialogs.Count == 0) return Text("No Desktop dialog is open; dialogButton needs one.", dialogs, error: true);
            var pressed = Task.Run(() => PressButton(dialogs, dialogButton));
            if (!Desktop.Done(pressed, TimeSpan.FromSeconds(10)))
            {
                turn.ReleaseAfter(pressed); // the press can still land
                return Text($"Pressing '{dialogButton}' did not finish within 10 s.", dialogs, error: true);
            }
            if (pressed.IsFaulted)
                return Text($"Pressing '{dialogButton}' failed: {pressed.Exception!.GetBaseException().Message}", Desktop.Dialogs(inst.Pid, h), error: true);
            return Text(pressed.Result.Text, Desktop.SettledDialogs(inst.Pid, h), error: !pressed.Result.Ok);
        }

        if (zoom != null)
        {
            var zoomed = Task.Run(() => SetZoom(h, inst.Pid, zoom.Value));
            if (!Desktop.Done(zoomed, TimeSpan.FromSeconds(30)))
            {
                turn.ReleaseAfter(zoomed); // still clicking in the Zoom dialog
                return Text("Zoom did not finish within 30 s.", dialogs, error: true);
            }
            if (zoomed.IsFaulted)
            {
                var ex = zoomed.Exception!.GetBaseException();
                return Text($"Zoom failed: {(ex.Message.Trim() == "" ? ex.GetType().Name : ex.Message.Trim().TrimEnd('.'))}. Check the status bar with screenshot.", Desktop.Dialogs(inst.Pid, h), error: true);
            }
            return Text(zoomed.Result, Desktop.Dialogs(inst.Pid, h));
        }

        // A modal dialog owns the input: foreground it, not the main window, or the click
        // goes to a disabled main window and the dialog stays.
        var target = dialogs.Count > 0 ? dialogs[0].Handle : h;
        if (Win32.IsIconic(h)) Win32.ShowWindow(h, 9 /*SW_RESTORE*/);
        // Windows refuses SetForegroundWindow from a process that did not get the last
        // input event. A synthetic Alt press counts as input and lifts that lock. Only
        // when needed: an Alt tap on Desktop itself turns on ribbon key tips, which
        // would swallow the keys sent below.
        if (Win32.GetForegroundWindow() != target)
        {
            Win32.keybd_event(0x12, 0, 0, UIntPtr.Zero);
            Win32.keybd_event(0x12, 0, 2, UIntPtr.Zero);
            Win32.SetForegroundWindow(target);
            Thread.Sleep(400);
        }
        if (Win32.GetForegroundWindow() != target)
            return Text($"Could not bring {(target == h ? "Desktop" : "the Desktop dialog")} to the foreground; no input sent.", dialogs, error: true);

        var done = target == h ? "foreground" : "dialog foreground";
        if (x != null || wheel != null)
        {
            int sx, sy;
            string at;
            if (x != null)
            {
                // No screenshot yet for this PID: use the scale and origin a screenshot of the
                // main window would get, which are the same numbers without capturing.
                if (!LastCapture.TryGetValue(inst.Pid, out var cap))
                {
                    Win32.GetWindowRect(h, out var r);
                    cap = new(ScaleFor(r.R - r.L, r.B - r.T), r.L, r.T);
                }
                (sx, sy) = (cap.X + (int)Math.Round(x.Value * cap.Scale), cap.Y + (int)Math.Round(y!.Value * cap.Scale));
                at = $"image ({x},{y}) x scale {cap.Scale:F3} -> screen ({sx},{sy})";
            }
            else
            {
                var centre = Task.Run(() => CanvasCentre(h));
                if (!Desktop.Done(centre, TimeSpan.FromSeconds(10)) || centre.IsFaulted)
                    return Text($"Could not find the report canvas{(centre.IsFaulted ? ": " + centre.Exception!.GetBaseException().Message : "")}. Pass x and y.", dialogs, error: true);
                (sx, sy) = centre.Result;
                at = $"report canvas centre, screen ({sx},{sy})";
            }
            Win32.SetCursorPos(sx, sy);
            // The report canvas is web content that hit-tests on pointer moves. SetCursorPos
            // alone moves no pointer event through it, so a click on a slicer button only
            // selected the visual. A real 1 px move there and back, then a hover pause, fixes it.
            Win32.mouse_event(0x0001, 1, 0, 0, UIntPtr.Zero); // MOVE
            Win32.mouse_event(0x0001, unchecked((uint)-1), 0, 0, UIntPtr.Zero);
            Thread.Sleep(300);
            // SendKeys cannot hold a modifier across mouse input, so modifiers go down and
            // up around the click with keybd_event, released even if the click throws.
            foreach (var vk in vks) Win32.keybd_event(vk, 0, 0, UIntPtr.Zero);
            try
            {
                if (vks.Length > 0) Thread.Sleep(80);
                if (wheel != null)
                {
                    // One event per notch, as a real wheel sends them.
                    for (var i = 0; i < Math.Abs(wheel.Value); i++)
                    {
                        Win32.mouse_event(0x0800 /*WHEEL*/, 0, 0, Math.Sign(wheel.Value) * 120, UIntPtr.Zero);
                        Thread.Sleep(100);
                    }
                }
                else
                {
                    Win32.mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // LEFTDOWN
                    Thread.Sleep(60);
                    Win32.mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // LEFTUP
                }
                if (vks.Length > 0) Thread.Sleep(80);
            }
            finally
            {
                foreach (var vk in vks.Reverse()) Win32.keybd_event(vk, 0, 2 /*KEYUP*/, UIntPtr.Zero);
            }
            done += (wheel != null ? $", wheel {wheel} at " : ", ") + at + (vks.Length > 0 ? " with " + modifiers : "");
        }
        if (!string.IsNullOrEmpty(keys))
        {
            // SendKeys types into whatever has focus. Focus can move during the click and its
            // pauses (another app, a UAC or login prompt); keys like '%{F4}' or a typed
            // password must not go there. A click may open a Desktop dialog, so the check is
            // the owning process, not target.
            Win32.GetWindowThreadProcessId(Win32.GetForegroundWindow(), out var fgPid);
            if (fgPid != inst.Pid)
                return Text($"Focus left Desktop before the keys were sent (foreground is PID {fgPid}); keys not sent. Done before: {done}.", Desktop.SettledDialogs(inst.Pid, h), error: true);
            SendKeys.SendWait(keys);
            done += $", sent keys '{keys}'";
        }
        return Text(done, Desktop.SettledDialogs(inst.Pid, h));
    }

    // The report view is a web page; its canvas viewport and status-bar zoom live in it.
    static AutomationElement ReportView(IntPtr main) =>
        AutomationElement.FromHandle(main).FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.NameProperty, "ms-pbi.pbi.microsoft.com/minerva/reportView.html"))
        ?? throw new McpException("The report view was not found; switch Desktop to Report view.");

    // Chromium builds a page's accessibility tree only after the first UI Automation request,
    // so the first search of a freshly opened report finds nothing. Look again for up to 3 s.
    static T Retry<T>(Func<T?> find, string missing) where T : class
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (find() is { } found) return found;
            if (sw.ElapsedMilliseconds > 3000) throw new McpException(missing);
            Thread.Sleep(300);
        }
    }

    static (int X, int Y) CanvasCentre(IntPtr main)
    {
        var view = ReportView(main);
        var area = Retry(() => view.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group))
            .Cast<AutomationElement>().FirstOrDefault(e => e.Current.ClassName.Contains("displayAreaContainer")),
            "No report canvas (displayAreaContainer) in the report view.");
        var r = area.Current.BoundingRectangle;
        return ((int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2));
    }

    // The status bar has no zoom value to set or read, but its value button opens the Zoom
    // dialog, whose "Custom zoom level" spinner shows the level and takes any percentage.
    // After a change the level also shows up in a screen-reader announcement, "Report
    // Zoomed To N%".
    static string SetZoom(IntPtr main, int pid, int target)
    {
        var view = ReportView(main);
        if (Announced(view) == target) return $"zoom already {target}%";
        ((InvokePattern)Retry(() => view.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "zoomValueButton")),
            "No zoom level button in the report view status bar.").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        var zoomDialog = Retry(() => Desktop.Dialogs(pid, main).FirstOrDefault(d => AutomationElement.FromHandle(d.Handle)
            .FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Custom zoom level")) != null),
            "The Zoom dialog did not open.");
        var (handle, dialog) = (zoomDialog.Handle, AutomationElement.FromHandle(zoomDialog.Handle));
        AutomationElement Named(string name) => dialog.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name))
            ?? throw new McpException($"No '{name}' in the Zoom dialog.");
        void Press(string name) => ((InvokePattern)Named(name).GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        // Reply only once the dialog window is gone, so the dialogs: line does not list it closing.
        void WaitGone() { for (var i = 0; i < 20 && Win32.IsWindowVisible(handle); i++) Thread.Sleep(100); }
        string start;
        try
        {
            var spinnerEl = Named("Custom zoom level");
            start = ((ValuePattern)spinnerEl.GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
            if (start == target.ToString())
            {
                Press("Cancel");
                WaitGone();
                return $"zoom already {target}%";
            }
            // A preset (400, 200, 100, 66, 50, 33) is one radio button; anything else is Custom
            // plus the spinner, which is disabled until Custom is chosen.
            var preset = dialog.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton),
                new PropertyCondition(AutomationElement.NameProperty, $"{target}%")));
            if (preset != null) ((InvokePattern)preset.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            else
            {
                Press("Custom");
                Retry(() => spinnerEl.Current.IsEnabled ? spinnerEl : null, "The custom zoom field stayed disabled after choosing Custom.");
                ((ValuePattern)spinnerEl.GetCurrentPattern(ValuePattern.Pattern)).SetValue(target.ToString());
            }
            Press("Apply");
            WaitGone();
        }
        catch (Exception ex)
        {
            // Never leave the Zoom dialog open: it blocks the next call. Cancel, then the
            // dialog's own X, then WM_CLOSE, until its window is gone.
            foreach (var close in new Action[] { () => Press("Cancel"), () => Press("Close Dialog"), () => Win32.PostMessage(handle, 0x0010, IntPtr.Zero, IntPtr.Zero) })
            {
                if (!Win32.IsWindowVisible(handle)) break;
                try { close(); } catch (Exception) { }
                Thread.Sleep(700);
            }
            var why = ex.Message.Trim() == "" ? ex.GetType().Name : ex.Message.Trim().TrimEnd('.');
            throw new McpException(Win32.IsWindowVisible(handle)
                ? $"{why}. The Zoom dialog is STILL OPEN: close it with input dialogButton \"Cancel\""
                : $"{why}. The Zoom dialog was closed");
        }
        // The announcement keeps the previous level for a moment after Apply.
        int? now = null;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 3000 && now != target)
        {
            Thread.Sleep(300);
            now = Announced(view) ?? now;
        }
        return now == target
            ? $"zoom {start}% -> {now}% (Zoom dialog)"
            : $"zoom {start}% -> applied {target}% in the Zoom dialog, but Desktop announced {(now == null ? "nothing" : now + "%")}; check with screenshot";
    }

    // The level in "Report Zoomed To N%", or null when there is none (no change yet). The page
    // re-renders after a zoom; elements read from it can vanish mid-read.
    static int? Announced(AutomationElement view)
    {
        try
        {
            var said = view.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
                .Cast<AutomationElement>().Select(e => e.Current.Name).FirstOrDefault(n => n.StartsWith("Report Zoomed To "));
            var m = said == null ? null : System.Text.RegularExpressions.Regex.Match(said, @"(\d+)%");
            return m is { Success: true } ? int.Parse(m.Groups[1].Value) : null;
        }
        catch (Exception) { return null; }
    }

    static DateTime lastRestart = DateTime.MinValue;

    // One mutating call at a time, from any Claude Code session: several sessions share one
    // server, and two of them clicking or refreshing in the same Desktop at once is what
    // broke it before (PackageSession). A second caller waits up to 30 s, then gets "busy".
    // Released in Dispose, so a caller whose proxy died mid-call still releases it when the
    // call ends; or, when the call returned while its work still runs in Desktop (Watched:
    // timeout or dialog), only when that work ends: a refresh next to a running file.reload
    // breaks Desktop (PackageSession). Read calls (screenshot, dax_query) never take it.
    // Note: one lock for all Desktop instances, per-instance locks if two Desktops are
    // ever driven in parallel.
    static readonly SemaphoreSlim Mutating = new(1, 1);
    // Immutable and swapped whole, so a read never sees half of an update.
    sealed record Holder(string Tool, DateTime Since, bool Returned);
    static Holder? holder;
    // Guards holder, beside and handedOver together, so admitting a besideReturned call and
    // releasing the turn cannot interleave.
    static readonly object TurnGate = new();
    static int beside;
    static bool handedOver;

    sealed class Turn(bool owns) : IDisposable
    {
        Task? still;

        // The call returns while work still runs: keep the turn until the work ends.
        public void ReleaseAfter(Task work)
        {
            if (!owns) return;
            still = work;
            lock (TurnGate) if (holder is { } h) holder = h with { Returned = true };
        }

        public void Dispose()
        {
            if (!owns) { EndBeside(); return; }
            if (still is { IsCompleted: false } t) t.ContinueWith(_ => Release(), TaskScheduler.Default);
            else Release();
        }

        // While besideReturned calls still run, the turn passes to them instead of being
        // freed, so no refresh or reload starts on a Desktop that is being closed.
        static void Release()
        {
            lock (TurnGate)
            {
                if (beside > 0) { handedOver = true; holder = new("close_desktop or input dialogButton", DateTime.Now, false); return; }
                holder = null;
            }
            Mutating.Release();
        }

        static void EndBeside()
        {
            lock (TurnGate)
            {
                if (--beside > 0 || !handedOver) return;
                handedOver = false;
                holder = null;
            }
            Mutating.Release();
        }
    }

    // besideReturned: dialogButton and close_desktop may run next to work whose call already
    // returned, because that reply asks for them (close the blocking dialog; after PackageSession
    // close and reopen), and the work ends only after that (closing Desktop breaks its pipe).
    static Turn? TakeTurn(string tool, out CallToolResult? busy, bool besideReturned = false)
    {
        busy = null;
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (Mutating.Wait(TimeSpan.FromMilliseconds(250)))
            {
                lock (TurnGate) holder = new(tool, DateTime.Now, false);
                return new Turn(owns: true);
            }
            if (besideReturned)
                lock (TurnGate)
                    if (holder is { Returned: true }) { beside++; return new Turn(owns: false); }
        }
        var h = Volatile.Read(ref holder);
        busy = Text(h == null
            ? "busy: another call held Desktop for 30 s. Retry."
            : h.Returned
                ? $"busy: the previous {h.Tool} returned (timeout or dialog) but is still running in Desktop, for {(DateTime.Now - h.Since).TotalSeconds:F0} s now (waited 30 s). Retry when it has finished; close a blocking dialog with input dialogButton."
                : $"busy: {h.Tool} running for {(DateTime.Now - h.Since).TotalSeconds:F0} s (waited 30 s). Retry when it has finished.", OnlyDesktopDialogs(), error: true);
        return null;
    }

    // At least 1 s (0 would mean no limit to ADOMD), at most a day (CancellationTokenSource
    // and the client both have limits far below int.MaxValue seconds).
    static int Seconds(int s) => Math.Clamp(s, 1, 86400);

    [McpServerTool(Name = "restart_desktop", Destructive = true)]
    [Description("LAST RESORT: restart Power BI Desktop on the same PBIP, only when Desktop is stuck. For a normal close and reopen use close_desktop with reopen: true. It closes the way close_desktop does ('Don't save', never Save) and kills only if Desktop does not exit within 60 s (up to 3 min while Desktop is busy, as close_desktop says). First watches Desktop for waitSeconds and refuses when: a dialog is open that waits for an answer (save prompt, error, a failed refresh: close it with input dialogButton instead), Desktop answers normally, Desktop or its engine is still using CPU (a slow load, not a hang), or a restart already happened in the last 10 minutes. A running Refresh or Load dialog (with Cancel) does not stop it when the dialog is frozen: its text and buttons do not change and Desktop with all its child processes uses no CPU (at most 15 % of one core) for the whole watch; it refuses as soon as the dialog changes or closes, or when the CPU is used. A refresh that waits for a slow source looks the same, so pass a longer waitSeconds for slow sources. Changes made inside Desktop and not saved are lost; files on disk are kept. The model is empty after the restart: run refresh. The reopen returns once the new window is up, with 'loading: true'; the next call of any tool waits until Desktop has loaded the file (up to 100 s)." + DialogsDoc)]
    public static CallToolResult RestartDesktop(
        [Description("Seconds to watch Desktop before deciding it is stuck (default 120, minimum 60).")] int waitSeconds = 120,
        [Description(PbipDoc + " If Desktop is not running, this file is opened.")] string? pbip = null)
    {
        waitSeconds = Math.Max(60, waitSeconds);
        using var turn = TakeTurn("restart_desktop", out var busy);
        if (turn == null) return busy!;
        // Refuse a bad pbip before anything is closed; Reopen would only refuse it after the close.
        if (!string.IsNullOrWhiteSpace(pbip) && Desktop.Unopenable(Desktop.GuestPath(pbip)) is { } bad)
            return Text($"Refused: {bad}.", [], error: true);
        if (Desktop.Pids().Count == 0)
        {
            if (string.IsNullOrWhiteSpace(pbip)) return Text("Power BI Desktop is not running; pass pbip to open a file.", [], error: true);
            return Reopen(Desktop.GuestPath(pbip), "Desktop was not running");
        }
        var since = DateTime.Now - lastRestart;
        if (since < TimeSpan.FromMinutes(10))
            return Text($"Refused: Desktop was restarted {since.TotalMinutes:F0} min ago. Wait at least 10 minutes between restarts, and tell the user if it keeps getting stuck.", [], error: true);

        var inst = Desktop.Pick(pbip);
        var main = Desktop.MainWindow(inst.Pid);
        var file = inst.File ?? Desktop.CommandLineFile(inst.Pid) ?? (string.IsNullOrWhiteSpace(pbip) ? null : Desktop.GuestPath(pbip));
        if (file == null) return Text("Refused: cannot tell which file Desktop has open; pass pbip.", Desktop.Dialogs(inst.Pid, main), error: true);

        // Watch before acting. Any sign that Desktop can still recover by itself, or that
        // a smaller step helps, is a reason not to kill it.
        var sw = Stopwatch.StartNew();
        var cpu0 = Desktop.CpuTime(inst.Pid);
        var tree0 = Desktop.TreeCpuTime(inst.Pid);
        var lastState = "";
        // A Refresh dialog can hang at "Evaluating..." for 40 min and more, with Cancel doing
        // nothing; only ending Desktop helps. It counts as frozen when it is a running Refresh
        // or Load dialog (Cancel offered, so it waits for nobody), its text and buttons never
        // change, and Desktop with all its child processes uses no CPU over the whole watch.
        // Every other dialog waits for an answer (save prompt, error, a failed refresh) and
        // keeps its refusal. See TRAPS.md.
        string? frozen = null;
        while (sw.Elapsed < TimeSpan.FromSeconds(waitSeconds))
        {
            var dialogs = Desktop.Dialogs(inst.Pid, main);
            var asking = dialogs.Where(d => d.Buttons.Length > 0).ToList();
            if (asking.Any(d => !(IsRefreshDialog(d) && d.Buttons.Contains("Cancel"))))
                return Text("Refused: a dialog is open that waits for an answer. Close it with input dialogButton (for example \"Cancel\"), then check again with screenshot.", dialogs, error: true);
            if (asking.Count > 0 || frozen != null)
            {
                var now = string.Join("; ", asking);
                if (frozen != null && now != frozen)
                    return Text(asking.Count == 0
                        ? $"Refused: the Refresh dialog closed after {sw.Elapsed.TotalSeconds:F0} s of watching, so Desktop is not stuck. Check with screenshot."
                        : $"Refused: the Refresh dialog changed after {sw.Elapsed.TotalSeconds:F0} s of watching, so the refresh is still working. Wait and check again.", dialogs, error: true);
                frozen = now;
                Thread.Sleep(3000);
                continue;
            }
            try
            {
                var state = Desktop.Bridge(inst.Pid, "application.state.get/v1", new { }, TimeSpan.FromSeconds(3), connectMs: 1000);
                lastState = string.IsNullOrEmpty((string?)state?["currentFilePath"]) ? "bridge answers but no file is open" : "";
            }
            catch (McpException ex) { lastState = ex.Message; }
            var responding = Desktop.Responding(inst.Pid);
            if (responding == null)
                return Text($"PID {inst.Pid} exited while being watched; nothing restarted. Open the file with open_pbip.", [], error: true);
            if (lastState == "" && responding == true)
                return Text($"Refused: Desktop answers normally (file open, window responding) after {sw.Elapsed.TotalSeconds:F0} s of watching.", dialogs, error: true);
            Thread.Sleep(3000);
        }
        var cpuShare = (Desktop.CpuTime(inst.Pid) - cpu0).TotalSeconds / sw.Elapsed.TotalSeconds;
        string evidence;
        if (frozen != null)
        {
            var treeShare = (Desktop.TreeCpuTime(inst.Pid) - tree0).TotalSeconds / sw.Elapsed.TotalSeconds;
            if (treeShare > Desktop.IdleCpuShare)
                return Text($"Refused: the Refresh dialog did not change, but Desktop and its child processes used {treeShare:P1} of one CPU core over {sw.Elapsed.TotalSeconds:F0} s, so the refresh may still be working. Wait and check again.", Desktop.Dialogs(inst.Pid, main), error: true);
            evidence = $"Refresh dialog unchanged for {sw.Elapsed.TotalSeconds:F0} s: {frozen}; Desktop and its child processes used {treeShare:P1} of one CPU core";
        }
        else
        {
            if (cpuShare > 0.2)
                return Text($"Refused: Desktop and its engine used {cpuShare:P0} of one CPU core over {sw.Elapsed.TotalSeconds:F0} s, so it is still working. Wait and check again.", Desktop.Dialogs(inst.Pid, main), error: true);
            evidence = $"stuck for {sw.Elapsed.TotalSeconds:F0} s: {lastState}; CPU {cpuShare:P0} of one core; responding={Desktop.Responding(inst.Pid)?.ToString() ?? "exited"}";
        }
        lastRestart = DateTime.Now;
        // Try a clean close first, so Desktop ends in the same state as after a normal
        // close and reopen; kill only when it does not exit.
        // A frozen Refresh dialog ignores Cancel, so its "cancelling" is not waited for.
        var how = Close(inst.Pid, killWithWindow: true, frozenDialog: frozen != null);
        return Reopen(file, $"PID {inst.Pid} {how} ({evidence})");
    }

    [McpServerTool(Name = "close_desktop", Destructive = true)]
    [Description("Close Power BI Desktop cleanly: answers the save prompt with \"Don't save\" (never Save: a Desktop save rewrites the PBIP files), answers Auto recovery with \"Yes, I want to view the files later\" + OK (recovered files are kept), closes error dialogs with Cancel, waits up to 60 s for the process to exit, and ends it by PID only when it has no window left. While Desktop is busy (a file still loading, for example right after open_pbip; a refresh still cancelling after Cancel; a timed-out apply_external_changes still reloading) Desktop ignores the close: it waits up to 3 min in total and closes as soon as Desktop is free, and it also waits while Desktop shows its progress window during the shutdown, and while Desktop and its child processes still use CPU after it took the close (if that wait ends first, the reply says 'still closing': call it again); Cancel is pressed once in the Refresh dialog, not again. Files on disk are kept; changes made only inside Desktop are lost. reopen: true opens the same PBIP again afterwards (the model is empty then: run refresh). The reopen returns once the new window is up, with 'loading: true'; the next call of any tool waits until Desktop has loaded the file (up to 100 s)." + DialogsDoc)]
    public static CallToolResult CloseDesktop(
        [Description("Open the same PBIP again after closing. Default false.")] bool reopen = false,
        [Description(PbipDoc)] string? pbip = null)
    {
        using var turn = TakeTurn("close_desktop", out var busy, besideReturned: true);
        if (turn == null) return busy!;
        var inst = Desktop.Pick(pbip);
        var file = inst.File ?? Desktop.CommandLineFile(inst.Pid);
        var how = Close(inst.Pid, killWithWindow: false);
        if (Desktop.Pids().Contains(inst.Pid))
            return Text($"PID {inst.Pid} {how}. {StillOpen(how, "close_desktop")}", [], error: true);
        if (!reopen) return Text($"PID {inst.Pid} {how}.", []);
        return file == null
            ? Text($"PID {inst.Pid} {how}; not reopened: the file is unknown.", [], error: true)
            : Reopen(file, $"PID {inst.Pid} {how}");
    }

    [McpServerTool(Name = "open_pbip", Destructive = true)]
    [Description("Open a .pbip or .pbix in Power BI Desktop, for example a copy in another folder, or a .pbix exported from the service. By default first closes every running Desktop the way close_desktop does (\"Don't save\", never Save). With keepOthers: true it closes none and starts the file as one more instance; it refuses when that file is already open. Then starts the file and returns as soon as its window is up (seconds), with 'loading: true', the path and the new PID. The next call of any tool waits until Desktop has loaded the file (up to 100 s). Refuses when the file does not exist. A .pbip has an empty model afterwards: run refresh. A .pbix keeps the data it was saved with. With several instances open, pass pbip (the .pbip or .pbix path) to every other tool." + DialogsDoc)]
    public static CallToolResult OpenPbip(
        [Description(".pbip or .pbix file to open, as a Mac path (~/dev/..., /Users/...) or guest path.")] string path,
        [Description("true: keep every running Desktop open and start this file next to them. Default false: close them all first.")] bool keepOthers = false)
    {
        var file = Desktop.GuestPath(path);
        if (Desktop.Unopenable(file) is { } why) return Text($"Refused: {why}.", [], error: true);
        if (!File.Exists(file)) return Text($"Refused: {file} does not exist.", [], error: true);
        using var turn = TakeTurn("open_pbip", out var busy);
        if (turn == null) return busy!;
        if (keepOthers)
        {
            // Two instances with the same file would make pbip ambiguous for every other tool.
            var same = Desktop.List().FirstOrDefault(i => i.File is { } f && Desktop.SamePath(f, file));
            if (same != null) return Text($"Refused: {file} is already open as PID {same.Pid}.", [], error: true);
            var running = Desktop.Pids();
            return Reopen(file, running.Count == 0 ? "No Desktop was running" : $"kept PID {string.Join(", ", running)}");
        }
        var closed = new List<string>();
        foreach (var pid in Desktop.Pids())
        {
            var how = Close(pid, killWithWindow: false);
            if (Desktop.Pids().Contains(pid))
                return Text($"PID {pid} {how}; {file} not opened. {StillOpen(how, "open_pbip")}", [], error: true);
            closed.Add($"PID {pid} {how}");
        }
        return Reopen(file, closed.Count == 0 ? "No Desktop was running" : string.Join("; ", closed));
    }

    // What to do when Close returned with Desktop still running.
    static string StillOpen(string how, string tool) => how.StartsWith("still closing", StringComparison.Ordinal)
        ? $"Call {tool} again: it goes on waiting for the shutdown."
        : "Use restart_desktop if it is stuck.";

    // Close gracefully: answer dialogs, WM_CLOSE, wait 60 s. While Desktop is busy (a refresh
    // still cancelling, a reload of ours still running, a file still loading) it drops
    // WM_CLOSE, so the wait goes on up to 3 min and WM_CLOSE is posted once it is free. Once Desktop
    // has taken the close it shuts down, and the wait goes on (up to 3 min) while it still uses
    // CPU. Then end the process by PID if it
    // has no window left (a closing Desktop that hangs), or if killWithWindow is set.
    // frozenDialog: restart_desktop proved the Refresh dialog frozen; a Cancel there does
    // nothing, so it does not count as a refresh still cancelling.
    static string Close(int pid, bool killWithWindow, bool frozenDialog = false)
    {
        using var p = Desktop.TryProcess(pid);
        if (p == null) return "had already exited";
        var main = Desktop.MainHandle(pid);
        // Windows that took a WM_CLOSE: when one of them is gone, Desktop is shutting down.
        var posted = new HashSet<IntPtr>();
        var cpu = new Desktop.CpuWatch(pid);
        var sw = Stopwatch.StartNew();
        var answered = new List<string>();
        // When WM_CLOSE was last posted (null: post now) and when a dialog was last seen.
        TimeSpan? closeSent = null;
        var lastDialog = TimeSpan.Zero;
        // Refresh or Load dialogs that already got Cancel: while one still offers Cancel,
        // Desktop is cancelling, and pressing again does nothing.
        var cancelled = new HashSet<IntPtr>();
        var deadline = TimeSpan.FromSeconds(60);
        var max = TimeSpan.FromMinutes(3);
        string? busyWith = null;
        var shuttingDown = false;
        while (!p.WaitForExit(1000) && sw.Elapsed < deadline)
        {
            var idle = cpu.Idle;
            // While Desktop starts, its splash and its main window take turns as the process's
            // main window, and the splash then closes. A handle that is gone without having
            // taken our WM_CLOSE was not the main window: take the current one.
            if (main == IntPtr.Zero || (!Win32.IsWindow(main) && !posted.Contains(main)))
            {
                var now = Desktop.MainHandle(pid);
                if (now != main) { main = now; closeSent = null; }
            }
            // After the close is taken the main window goes, an untitled window stays, and
            // Desktop waits for its engine, WebView2 and Mashup child processes to end: under
            // load 30 s and more. Wait while they still use CPU; one that stopped hangs. Under
            // load one pass of this loop took over 10 s, so the margin is 30 s, as for busy.
            if (posted.Any(h => !Win32.IsWindow(h)))
            {
                shuttingDown = true;
                if (idle >= Desktop.Stalled) break;
                deadline = TimeSpan.FromTicks(Math.Min(max.Ticks, Math.Max(deadline.Ticks, (sw.Elapsed + TimeSpan.FromSeconds(30)).Ticks)));
                continue;
            }
            if (main == IntPtr.Zero || !Win32.IsWindow(main)) continue;
            var all = Desktop.Dialogs(pid, main);
            var dialogs = all.Where(d => d.Buttons.Length > 0).ToList();
            var cancelling = !frozenDialog && dialogs.Any(d => IsRefreshDialog(d) && cancelled.Contains(d.Handle) && d.Buttons.Contains("Cancel"));
            var reloading = Volatile.Read(ref holder) is { Tool: "apply_external_changes", Returned: true };
            // Desktop's own progress window: no buttons, "Working on it", "Loading data model",
            // "Preparing report". It is up while Desktop loads a file (WM_CLOSE is dropped then)
            // and while it shuts down after the close. A hung Desktop does not respond.
            var progress = all.FirstOrDefault(d => d.Buttons.Length == 0);
            var working = progress != null && Desktop.Responding(pid) == true;
            var busy = cancelling ? "a refresh still cancelling" : reloading ? "a reload still running"
                : working ? $"Desktop's progress window, last '{progress!.Text}'" : null;
            if (busy != null)
            {
                busyWith = busy;
                // Wait for it, plus time to answer the save prompt once it is free.
                deadline = TimeSpan.FromTicks(Math.Min(max.Ticks, Math.Max(deadline.Ticks, (sw.Elapsed + TimeSpan.FromSeconds(30)).Ticks)));
                closeSent = null;
            }
            var open = dialogs.Where(d => !(IsRefreshDialog(d) && cancelled.Contains(d.Handle) && d.Buttons.Contains("Cancel"))).ToList();
            if (open.Count > 0)
            {
                lastDialog = sw.Elapsed;
                var d = open[0];
                // After "Don't save", Desktop asks about recovered files it has never opened.
                // Its Cancel cancels the close (WM_CLOSE again, the save prompt again, a loop
                // for 60 s), and OK alone takes the preselected "No, remove the files."
                if (d.Title == "Auto recovery")
                {
                    var kept = Task.Run(() => KeepRecoveredFiles(d));
                    var reply = Desktop.Done(kept, TimeSpan.FromSeconds(10)) && !kept.IsFaulted ? kept.Result : "no answer in [Auto recovery]";
                    if (!answered.Contains(reply)) answered.Add(reply);
                    continue;
                }
                // Never press Save. The save prompt gets "Don't save"; anything else Cancel or Close.
                var choice = d.Buttons.FirstOrDefault(b => Caption(b).Equals("Don't save", StringComparison.OrdinalIgnoreCase))
                    ?? d.Buttons.FirstOrDefault(b => b.Equals("Cancel", StringComparison.OrdinalIgnoreCase))
                    ?? d.Buttons.FirstOrDefault(b => b.Equals("Close", StringComparison.OrdinalIgnoreCase));
                var press = choice == null ? null : Task.Run(() => PressButton([d], choice));
                if (press != null && Desktop.Done(press, TimeSpan.FromSeconds(10)))
                {
                    answered.Add($"'{choice}' in [{d.Title}]");
                    if (IsRefreshDialog(d) && choice == "Cancel" && !press.IsFaulted && press.Result.Ok) cancelled.Add(d.Handle);
                }
                // After an error dialog is gone, the main window still has to be closed.
                if (!choice?.Equals("Don't save", StringComparison.OrdinalIgnoreCase) ?? false) closeSent = null;
                continue;
            }
            if (busy != null) continue;
            // Desktop drops WM_CLOSE while it reloads a file: post it again when neither the
            // window nor a dialog has reacted for 10 s.
            var quiet = TimeSpan.FromSeconds(10);
            if (closeSent == null || (sw.Elapsed - closeSent >= quiet && sw.Elapsed - lastDialog >= quiet))
            {
                if (Win32.PostMessage(main, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero)) posted.Add(main);
                closeSent = sw.Elapsed;
            }
        }
        var runs = new List<(string Answer, int Times)>();
        foreach (var a in answered)
            if (runs.Count > 0 && runs[^1].Answer == a) runs[^1] = (a, runs[^1].Times + 1);
            else runs.Add((a, 1));
        var said = runs.Count > 0 ? $" (answered {string.Join(", ", runs.Select(r => r.Times > 1 ? $"{r.Answer} x{r.Times}" : r.Answer))})" : "";
        if (busyWith != null) said += $" (waited for {busyWith})";
        var waited = $"{sw.Elapsed.TotalSeconds:F0} s";
        if (p.HasExited) return $"closed in {waited}{said}";
        var stalled = cpu.Idle >= Desktop.Stalled;
        if (shuttingDown && !stalled)
            return $"still closing after {waited}{said}: its main window is closed and Desktop is still shutting down (CPU rising); not ended";
        if (!Desktop.HasVisibleWindow(pid) || killWithWindow || shuttingDown)
        {
            // It can exit between the check and the kill; Kill then throws.
            try { p.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { if (!p.HasExited) return $"did not exit within {waited}{said}; ending it by PID failed: {ex.Message}"; }
            p.WaitForExit(15000);
            return $"did not exit within {waited}{said}; ended by PID ({(Desktop.HasVisibleWindow(pid) ? "window still open" : "no window left")})";
        }
        return $"still open after {waited}{said}; not ended, it still has a window";
    }

    static CallToolResult Reopen(string file, string what)
    {
        // Every caller lands here, including restart_desktop with a caller-supplied pbip.
        if (Desktop.Unopenable(file) is { } why) return Text($"{what}; not reopened: {why}.", [], error: true);
        if (!File.Exists(file)) return Text($"{what}; not reopened: {file} does not exist.", [], error: true);
        // Other instances may keep running (open_pbip keepOthers, close_desktop of one of
        // two): the new one is the PID that was not there before.
        var before = Desktop.Pids().ToHashSet();
        Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })?.Dispose();
        // Return once the new window is up: loading a large report takes 100 s and more, and the
        // client moves calls over 120 s to the background. The next call waits for the load
        // (Desktop.Pick).
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(60))
        {
            Thread.Sleep(1000);
            var pid = Desktop.Pids().FirstOrDefault(q => !before.Contains(q) && Desktop.MainHandle(q) != IntPtr.Zero);
            if (pid == 0) continue;
            Desktop.Loading[pid] = file;
            return Text($"{what}; opening {file} as PID {pid}, window up after {sw.Elapsed.TotalSeconds:F0} s. loading: true. The next call waits until Desktop has loaded the file (up to 100 s). {(file.EndsWith(".pbix", StringComparison.OrdinalIgnoreCase) ? "A .pbix keeps its saved data." : "The model has no data yet: run refresh then.")}", []);
        }
        return Text($"{what}; started {file}, but no Desktop window appeared within 60 s. Check with screenshot.", [], error: true);
    }

    // Selects "Yes, I want to view the files later." and presses OK, so the recovered files
    // stay. OK is pressed only once that option reads as selected.
    static string KeepRecoveredFiles(Dialog d)
    {
        var root = AutomationElement.FromHandle(d.Handle);
        var yes = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton))
            .Cast<AutomationElement>()
            .FirstOrDefault(r => (r.Current.Name ?? "").TrimStart().StartsWith("Yes", StringComparison.OrdinalIgnoreCase));
        if (yes == null) return "no 'Yes' option in [Auto recovery], nothing pressed";
        var sel = (SelectionItemPattern)yes.GetCurrentPattern(SelectionItemPattern.Pattern);
        sel.Select();
        Thread.Sleep(300);
        if (!sel.Current.IsSelected)
        {
            // The dialog is an MSHTML page: Select() is accepted but never reaches its script.
            // A real click on the option does.
            var r = yes.Current.BoundingRectangle;
            if (Win32.GetForegroundWindow() != d.Handle)
            {
                Win32.keybd_event(0x12, 0, 0, UIntPtr.Zero);
                Win32.keybd_event(0x12, 0, 2, UIntPtr.Zero);
                Win32.SetForegroundWindow(d.Handle);
                Thread.Sleep(400);
            }
            if (Win32.GetForegroundWindow() != d.Handle) return "could not foreground [Auto recovery], nothing pressed";
            Win32.SetCursorPos((int)(r.Left + r.Width / 2), (int)(r.Top + r.Height / 2));
            Win32.mouse_event(0x0001, 1, 0, 0, UIntPtr.Zero); // MOVE
            Win32.mouse_event(0x0001, unchecked((uint)-1), 0, 0, UIntPtr.Zero);
            Thread.Sleep(300);
            Win32.mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // LEFTDOWN
            Thread.Sleep(60);
            Win32.mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // LEFTUP
            Thread.Sleep(500);
        }
        if (!sel.Current.IsSelected) return "'Yes' did not get selected in [Auto recovery], nothing pressed";
        return PressButton([d], "OK").Ok ? "'Yes, view the files later' + 'OK' in [Auto recovery]" : "no OK in [Auto recovery]";
    }

    // "Don't save" comes with a typographic apostrophe in some Desktop dialogs.
    static string Caption(string? c) => (c ?? "").Trim().Replace('\u2019', '\'');

    static (string Text, bool Ok) PressButton(List<Dialog> dialogs, string caption)
    {
        var isButton = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
        // EnumWindows lists the topmost window first; in a stack of modal dialogs only
        // that one is enabled, so try it first.
        foreach (var d in dialogs)
        {
            var button = AutomationElement.FromHandle(d.Handle).FindAll(TreeScope.Descendants, isButton)
                .Cast<AutomationElement>()
                .FirstOrDefault(b => string.Equals(Caption(b.Current.Name), Caption(caption), StringComparison.OrdinalIgnoreCase));
            if (button == null) continue;
            // Read the caption first: after Invoke the button is gone and its Name is empty.
            var name = button.Current.Name;
            ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            return ($"Pressed '{name}' in dialog [{d.Title}].", true);
        }
        return ($"No button '{caption}' in the open dialogs.", false);
    }

    // Runs a long operation off the request thread. Returns its result, or an error when
    // it runs past timeoutSeconds or a Desktop dialog with buttons stays open for 5 s
    // while it runs (an error dialog can block the engine, and the call never returns).
    // The caller's turn, if any, is held until the work really ends, not only the call.
    static CallToolResult Watched(int pid, IntPtr main, string what, int timeoutSeconds, Turn? turn, Action? cancel, Func<(string Text, bool Error)> work)
    {
        var task = Task.Run(work);
        var sw = Stopwatch.StartNew();
        TimeSpan? dialogSince = null;
        // Only a caller with a cancel can stop the work (file.reload/v1 has none): say so.
        var sent = cancel != null ? " Cancel sent." : turn != null ? " It cannot be cancelled and goes on in Desktop; other mutating calls get busy until it ends." : "";
        while (!Desktop.Done(task, TimeSpan.FromSeconds(1)))
        {
            var dialogs = Desktop.Dialogs(pid, main);
            // Desktop raises this once per table and never recovers in the same session; stop
            // at the first one instead of waiting for all of them.
            if (dialogs.Any(d => d.Text.Contains("PackageSession")))
            {
                turn?.ReleaseAfter(task);
                if (cancel != null) _ = Task.Run(cancel);
                return Text($"{what} failed: Desktop lost its session (\"Could not find a PackageSession\").{sent} Close the dialogs with input dialogButton \"Cancel\", then close_desktop with reopen: true, then retry.", dialogs, error: true);
            }
            // Only a dialog with buttons waits for the user. "Loading data model" and other
            // progress windows have none and belong to a normal reload or refresh.
            dialogSince = !dialogs.Any(d => d.Buttons.Length > 0) ? null : dialogSince ?? sw.Elapsed;
            var blocked = dialogSince != null && sw.Elapsed - dialogSince >= TimeSpan.FromSeconds(5);
            if (!blocked && sw.Elapsed < TimeSpan.FromSeconds(timeoutSeconds)) continue;
            // Cancel in the background: a cancel against a blocked engine can hang as well.
            turn?.ReleaseAfter(task);
            if (cancel != null) _ = Task.Run(cancel);
            return Text(blocked
                ? $"{what} blocked by a Desktop dialog after {sw.Elapsed.TotalSeconds:F0} s.{sent} Close the dialog (input dialogButton) and retry."
                : $"{what} timed out after {timeoutSeconds} s.{sent}", dialogs, error: true);
        }
        if (task.IsFaulted)
        {
            var ex = task.Exception!.GetBaseException();
            if (ex is McpException) throw ex;
            return Text($"{what} failed: {ex.Message}", Desktop.Dialogs(pid, main), error: true);
        }
        return Text(task.Result.Text, Desktop.Dialogs(pid, main), error: task.Result.Error);
    }

    static AdomdConnection Open(Instance inst)
    {
        var conn = new AdomdConnection($"Data Source=localhost:{Desktop.AsPort(inst.Pid)}");
        conn.Open();
        if (string.IsNullOrEmpty(conn.Database))
        {
            conn.Dispose();
            throw new McpException("Analysis Services is up but has no database yet. The model is still loading; retry in a few seconds.");
        }
        return conn;
    }

    // Dialogs of the one running Desktop, for replies made before a tool picked an instance
    // (busy, errors thrown by Pick). Empty when none runs; null (no dialogs line) when several
    // run or the one has no window yet.
    internal static List<Dialog>? OnlyDesktopDialogs()
    {
        var pids = Desktop.Pids();
        if (pids.Count == 0) return [];
        var main = pids.Count == 1 ? Desktop.MainHandle(pids[0]) : IntPtr.Zero;
        return main == IntPtr.Zero ? null : Desktop.Dialogs(pids[0], main);
    }

    // Desktop can stack the same error many times; list each distinct dialog once.
    static TextContentBlock DialogsLine(List<Dialog> dialogs) =>
        new()
        {
            Text = "dialogs: " + (dialogs.Count == 0 ? "none" : string.Join("; ",
                dialogs.GroupBy(d => d.ToString()).Select(g => g.Count() > 1 ? $"{g.Key} x{g.Count()}" : g.Key)))
                + (Desktop.PickNote.Value is { } note ? $" | {note}" : "")
        };

    // dialogs null: unknown which Desktop, so no dialogs line rather than a wrong "none".
    internal static CallToolResult Text(string s, List<Dialog>? dialogs, bool error = false) =>
        new() { Content = dialogs == null ? [new TextContentBlock { Text = s }] : [new TextContentBlock { Text = s }, DialogsLine(dialogs)], IsError = error };
}
