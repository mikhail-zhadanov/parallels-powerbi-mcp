# Traps

Every trap hit while building this. Each entry says what was wrong, why
it looked right, and what catches it next time.

## Environment

- **The guest firewall can drop every inbound connection, whatever the local rules say.**
  A local allow rule for TCP 47100 from the Mac was created, `Enabled`,
  `PrimaryStatus OK`, "parsed successfully from the store", and the server was
  listening on the guest's shared-network address, yet `curl` from the Mac hung
  and RDP did too. A managed or locked-down Windows guest can get a firewall
  policy that blocks all inbound connections and ignores local allow rules. A
  policy like that does not have to show up in the local GPO or RSOP view.
  Catches it: `Get-NetFirewallProfile -PolicyStore ActiveStore | Select Name,Enabled,DefaultInboundAction,AllowInboundRules`.
  `AllowInboundRules = False` on the active profile means local allow rules do
  nothing. This is why the server listens on loopback only and the Mac talks to
  it through a relay (`pbi-desktop-mcp.exe --proxy`) over `prlctl exec` (see
  docs/ARCHITECTURE.md). That path works on any guest, managed or not.

- **`prlctl exec` gives stdio only to console programs, and console programs get a window.**
  A GUI-subsystem exe (`OutputType WinExe`) started through
  `prlctl exec --current-user` opens no window and runs in the interactive
  session, but its stdin is closed at once, so an MCP stdio server there reads EOF
  and exits with no output and exit code 0. A console program gets working
  stdin/stdout, but Windows Terminal opens a window titled
  `...\prl_tools_service.exe` that takes the foreground. Looked right: the process
  did start (it logged "Application started") and prlctl reported success.
  Catches it: pipe two lines into the command and check they come back.
  The first fix minimised that window from inside `proxy.ps1`, but Windows opens
  the console before the first line of the script runs, so it still popped up and
  covered Desktop on every start. Fixed: the relay is `pbi-desktop-mcp.exe --proxy`,
  a console program whose manifest sets `consoleAllocationPolicy` to `detached`
  (Windows 11 24H2+). stdio still works and no console is
  created. Checked: while a proxy ran, it had no `conhost` child and no Terminal
  window started. Hiding the window (SW_HIDE) was not needed; an earlier note
  that it breaks `CopyFromScreen` applies to scripts that capture from the
  prlctl process itself, and in this design the server captures, not the proxy.

- **"The newest proxy wins" disconnected every other Claude Code session.**
  The cure for stale proxies (each new proxy ended the older ones) broke the
  normal case: pbi-desktop is user scope, so every Claude Code session on the
  Mac, in any repo, starts a proxy, and starting a session in another repo
  dropped the pbi-desktop tools of a working session. Tested before the
  fix: neither a SIGTERM nor a SIGKILL of `prlctl` ends the guest proxy, and a
  write to stdout after the kill does not fail either (a refresh reply went out
  without error, the proxy stayed). Catches it: proxies never end each other;
  each pings its own client every 60 s and exits after 150 s without an answer.
  Tested: an orphan (prlctl killed by PID) exited 150 s later; a real
  `claude -p` session answered the pings ("client answers pings" at 60 s); two
  proxies ran at once, a screenshot went through during a refresh, and a second
  mutating call got `busy: refresh running for 43 s (waited 30 s)`.
  When testing this, do not kill by pattern. BSD pkill stops parsing options at
  the first pattern, so an option after it (for example a trailing `-n`) becomes
  a second pattern, and `pkill -KILL -f <pattern>` can match far more processes
  than intended. Kill only exact PIDs you started.

- **A proxy outlives the Claude Code session that started it.**
  Two relays (the earlier PowerShell relay) started days earlier were still
  running, each with its own console tab. When the Mac side of `prlctl exec` dies, the guest
  process keeps running and its stdin never reaches EOF, so "exit on EOF" never
  fires. Why it looked right: a normal stop (stdin closed) did end the relay.
  First fix: every proxy ended the older proxies at start. Replaced by pings,
  see "The newest proxy wins" above: it disconnected every other session.

- **The guest is Windows 11 ARM64; Power BI Desktop is x64 there.**
  `uv` installs as `aarch64`, `$env:PROCESSOR_ARCHITECTURE` is `ARM64`.
  `Microsoft.AnalysisServices.AdomdClient` ships `runtimes/win-x64/native/msasxpress.dll`
  only, so the server is published `win-x64` and runs under emulation like Desktop.
  Emulation makes the first start of the single-file exe slow (over 5 s), so
  `install.ps1` polls for the listener instead of sleeping a fixed time.

- **Desktop is the Store build, so its workspace is not under `%LOCALAPPDATA%`.**
  The usual `%LOCALAPPDATA%\Microsoft\Power BI Desktop\AnalysisServicesWorkspaces`
  does not exist. The Store build uses
  `%USERPROFILE%\Microsoft\Power BI Desktop Store App\AnalysisServicesWorkspaces`.
  Catches it: the server does not guess. It finds the `msmdsrv.exe` whose parent
  is the Desktop PID and reads `msmdsrv.port.txt` (UTF-16) from the folder in its
  `-s` argument.

- **`brew install --cask dotnet-sdk` needs sudo.**
  The cask runs a `.pkg` installer as root. Without sudo, use Microsoft's
  per-user installer instead,
  `dotnet-install.sh --channel 10.0 --install-dir ~/.dotnet`.

## pbir-cli

- **`pbir desktop refresh` does not refresh data.** It is an alias of
  `pbir desktop reload`: it reloads the report files from disk into the canvas
  through the bridge (`file.reload/v1`). The name reads like a data refresh.
  Catches it: the command list in `pbir desktop --help`.

- **`pbir model <Report> -q "EVALUATE ..."` fails against a model that is open.**
  Error: `Local model is not open in Power BI Desktop ... enable ... secure local APIs`,
  although the preview feature is on, the bridge pipe exists and `pbir desktop list`
  shows the same file. The bridge manifest on Desktop 2.157.1354 lists only
  `application.state.get/v1`, `file.reload/v1` and `report.snapshot.capture/v1`,
  with no query method. pbir-cli 0.9.32 is a compiled binary, so what it expects
  could not be checked. Catches it: call `bridge.manifest` before relying on a
  bridge feature.

## Desktop Bridge

- **The bridge reports `C:\Mac\Home\...` for a file opened as `\\Mac\Home\...`.**
  Desktop was started on `\\Mac\Home\...\Report.pbip`;
  `application.state.get/v1` returns `C:\Mac\Home\...`. The exact
  path match failed silently and the file-name fallback hid it. Catches it: the
  server compares paths in one canonical form (`Desktop.GuestPath`), and the
  demo passes a full path, not just a file name.

- **`file.reload/v1` answers `success: true` before Desktop has reloaded.**
  Right after the reply the canvas was blank and `application.state.get/v1`
  returned an empty `currentFilePath`; about 20 s later both were back. A
  screenshot taken on the reply shows an empty report. Catches it:
  `apply_external_changes` polls `application.state.get/v1` until the file path
  comes back. Not proven that this also covers the canvas render on a large model.
  It does not cover Desktop's own work after the reload either: see "A refresh
  right after `apply_external_changes` hung Desktop for good" below.

## Input

- **A synthetic click on a slicer button did nothing, twice over.**
  Page tabs and the Data pane search box reacted to clicks, so the click path
  looked fine. On the report canvas two things were wrong:
  1. `SetCursorPos` moves the pointer without a pointer event, and the canvas (web
     content) hit-tests on pointer moves. Ctrl-click on a slicer item did nothing.
     Fixed by a real 1 px `mouse_event` move there and back plus a 300 ms hover
     before the press.
  2. Desktop is in edit mode: a plain click on a visual only selects the visual.
     Slicer items and buttons need Ctrl-click. The plain click made the item bold,
     which looked like a selection, but that was hover styling while the pointer
     stayed on it; the table was not filtered.
  Catches it: after a click, click an empty canvas spot to move the pointer away,
  then take the screenshot, and check the filtered visual, not the button style.

- **Clicks missed because `input` took window pixels, but the model sees a smaller image.**
  `screenshot` returned the full window of a large display (about 3000 px wide). Claude's API downscales any
  image whose long edge is over 1568 px, and the client showed it at 2000 px, so
  the model read the button at (907, 322) while `input` expected (1383, 491). The
  click landed at screen (894, 309) and missed.
  Why it looked right: every click in the first demo hit, because those coordinates
  were read with the resize factor applied by hand. The text output gave only
  the window size and never the image size, and the tool description
  claimed "image pixels are the coordinates the input tool takes".
  Catches it: `screenshot` now downscales itself to a long edge of 1568 px and
  prints `window WxH, image wxh, scale s` on every call; `input` multiplies by the
  scale of the last screenshot of that Desktop PID and prints the mapping. Tested
  on a large window at a scale of about 2 (Ctrl-click Close and a button on
  a report page, read from the returned image) and at scale 1.000
  (window 1500x850, page tab and tab scroll arrow).

- **The "move the pointer away" click hit a pane button.**
  After a Ctrl-click, a plain click at image (1000, 200) was meant to clear hover
  styling. It landed on the Filters pane collapse button, which collapsed the pane,
  shifted the canvas and made the next click miss. Collapsing the pane is also a
  report setting. Catches it: click the grey margin left of the report page (for
  example image (65, 450) on the maximised window), never the pane edges.

- **A screenshot right after a click still shows the old state.**
  0.1 s after a page-tab click the screenshot showed page 1; the next one showed
  page 2. Catches it: wait about 2 s before the screenshot that verifies a click.

## Stuck Desktop and error dialogs

- **A TMSL refresh reported success on a model Desktop cannot load.**
  In one session Desktop's Refresh failed on every table with "The name
  'X' is already used for a measure": the source had gained a
  column named like a measure. The same model through `refresh` (TMSL type full)
  would have said "succeeded". Reproduced on a two-line model (`~/.pbi-test`,
  measure `X`, M query returning columns `A` and `X`): TMSL refresh succeeded in
  5 s, the raw XMLA reply was an empty `<root>`, partition state Ready with no
  error, and column `X` simply was not loaded; Desktop's Refresh failed in 6 s.
  Why: model columns are fixed in the definition, and a data refresh only fills
  them. Only Desktop's own Refresh syncs the schema (adds new source columns),
  and that step raises the clash. Catches it: `refresh` presses Desktop's
  Refresh button through UI Automation and watches the Refresh dialog.

- **Desktop's Refresh and Load dialogs read as empty at first.**
  They are web pages in an embedded Chromium (`KoBrowserDialog.htm`), which
  builds its accessibility tree only after the first UI Automation request. The
  first read of the failed Load dialog gave `dialogs: []  (buttons: )`, so it
  looked like a progress window and nothing flagged it; after one read from
  another process the full text and the Close button were there. Catches it:
  `Desktop.Describe` reads again for up to 2 s when it finds no text and no
  buttons, and takes the title from the web dialog. Not proven that the retry
  alone is what makes the first read work: every later dialog was read after
  the tree had been built once.

- **A loading Refresh dialog has buttons too.**
  While it loads the dialog shows Close (the X) and Cancel; after a failure only
  Close is left. "A dialog with buttons blocks" alone would stop every refresh
  after 5 s. Catches it: `refresh` treats its own dialog with Cancel as running
  and without Cancel as failed.

- **Desktop took the Refresh press after a load and did nothing.**
  `open_pbip` started Desktop after 39 min without Desktop, then `refresh`
  waited for the load and pressed Refresh. It said "Refresh did not start: no
  Refresh dialog within 30 s". The screenshot showed the Refresh button with the
  keyboard focus ring, so the press reached the right button. The model was
  still empty 37 s after the press, and a second `refresh` 10 s later succeeded
  in 10 s without a dialog in its way, so Desktop dropped the press and did not
  queue it. Why it looked right: everything that defines "loaded" said ready
  (the bridge had the file on 3 polls in a row, the window responded, no
  dialog), and the button was enabled. A disabled button is not the cause:
  Invoke on it throws `ElementNotEnabledException`, which `refresh` reports as
  "Could not press". A stale element is not the cause either: UI Automation
  reads during 14 loads (plain, CPU load in the guest, a start after 13 min
  idle) found the visible Home Refresh button (same runtime id before and
  after the press) every time. In all of them a taken press showed the Refresh
  dialog within about 1 s, even a press sent the moment the button turned
  enabled while Desktop still loaded. The drop did not come back in those runs,
  and Desktop shows no state that predicts it. Catches it: `refresh` checks the
  effect of each press. With no Refresh dialog, no other dialog and no new
  refresh time 10 s after a press it presses again, at most 3 presses, and the
  reply says that Desktop ignored a press. Tested with a build that skipped the
  first press: the second press refreshed; with 3 skipped presses it returned
  "Desktop ignored 3 presses".

- **`refresh` returned FAILED with an empty error list on a healthy load.**
  On a real report it said "FAILED after 6 s ... dialog shows:" and
  nothing; the dialog was showing "Syncing schema..." with Close and Cancel. The
  read had caught Chromium building the tree: only the title-bar X existed,
  captioned "Close" like the error-state button, and no Cancel yet. The retry
  stopped because it saw a button, and "no Cancel" counted as failed. Why it
  looked right: every test read the dialog after its tree was complete.
  Catches it: the title-bar X (class `role-close`) is not listed as a button, and
  FAILED needs footer Close without Cancel plus row text on two reads in a row.
  Tested: a real report refresh succeeded; the clash model
  still fails with its error text.

- **One stuck `refresh` blocked every later call, including `screenshot`.**
  `refresh` and `apply_external_changes` were sent in parallel; Desktop ended in
  "Loading data model", then showed "Something went wrong / Could not find a
  PackageSession for the given sessionID" (7 copies stacked). `refresh` never
  returned, and every later call waited behind it for over 120 s.
  Two causes: `proxy.ps1` relayed one request at a time (read a line, wait for its
  HTTP reply, then read the next), and `refresh` had `CommandTimeout = 0` with
  nothing watching it. Analysis Services sat idle waiting on Desktop, forever.
  Why it looked right: the server (Kestrel) handles calls in parallel, and every
  test so far sent one call after another, so the relay never had two in flight.
  Catches it: the relay now forwards each request as its own task; `refresh`,
  `dax_query` and `apply_external_changes` run off the request thread with a
  timeout (300 / 60 / 300 s) and return an error instead of hanging. The test:
  reload and refresh at the same moment, screenshots at 3, 8, 15, 30 s; all
  screenshots answered in 1.4 to 3.3 s.

- **A click on the dialog's Cancel button did nothing.**
  The fallback script clicked the right screen point, but first brought the MAIN
  window to the foreground. A modal dialog is its own top-level window; the main
  window is disabled behind it, so the click was lost. Why it looked right: the
  coordinates were verified on a screen capture. Catches it: `input` foregrounds
  the topmost dialog owned by the main window, and `dialogButton: "Cancel"`
  presses the button through UI Automation without coordinates. Tested: 7 stacked
  PackageSession dialogs closed with 7 calls.

- **`PrintWindow` of the main window does not show the dialog.** The dialog is a
  separate window. `screenshot` now captures the main window and each dialog and
  paints the dialogs on top, so it still works when the window is covered.

- **Desktop's own progress window looked like a blocking dialog.**
  "Loading data model" is an owned top-level window like an error box, so the
  first version stopped `refresh` and `apply_external_changes` after 5 s as
  "blocked by a Desktop dialog". Catches it: only a dialog with buttons counts as
  blocking; a progress window has none.

- **A failed task came back as "An error occurred invoking ...".**
  `Task.Wait` throws when the task failed, so the code after it that returns the
  error text never ran, and the SDK replaced the exception with its generic
  message. Catches it: `Desktop.Done` waits without throwing; the bridge error
  `HostNotReady: Host is not ready to accept operations` now comes back verbatim.

- **Desktop stayed in "Loading data model" for 20 minutes, idle.**
  Reload and refresh were sent together; the first version stopped the refresh
  after 8 s (the progress-window false positive above) and sent a cancel. Desktop
  then showed "Loading data model" with Analysis Services idle, the bridge
  answered `HostNotReady`, and it never recovered. Two later attempts with the
  same pair of calls both succeeded, so neither this nor the PackageSession error
  is reproducible on demand. Not proven: that cancelling a refresh during a
  reload causes the hang. Catches it: `restart_desktop`, which only acts after
  watching Desktop stay stuck and idle for 120 s.

- **`open_pbip` took 131 and 152 s; the client moves calls over 120 s to the background.**
  The result still came, but the session could not act until the notification.
  Returning when the bridge first reported the file would not have helped: that
  took 104 to 118 s including the close. Progress notifications were not used:
  the proxy writes a reply only once the HTTP answer is complete, and whether
  Claude Code keeps a call in the foreground on progress could not be checked.
  Catches it: opening returns once the new window is up (8 s in the test), with
  `loading: true`, and the first later call waits for the load in
  `Desktop.Pick` (screenshot 39 s, then the Overview page, no dialog).

- **Desktop reports the file open, then stays busy for about a minute.**
  The first `open_pbip` returned when `application.state.get/v1` first gave the
  file path (104 s). The next calls took 16 to 21 s and said "file unknown";
  about a minute later they took under 1 s with the file known. Catches it:
  opening waits until the bridge answers with the file on 3 polls in a row
  (3 s apart) and the window responds. Tested: the calls right after it knew
  the file, but still took about 14 s each; 1.3 and 0.5 s a few minutes later.
  Not solved: a short slow period after the open; the calls are correct in it.

- **A call right after `open_pbip keepOthers` said "No Desktop instance has ... open".**
  With other instances running, `screenshot` with the new file's `pbip` failed
  at once, twice. The new Desktop's bridge already answered, but with no file
  yet, and that empty answer replaced the file it was started with, so
  nothing matched. Why it looked right: with only one instance the call falls
  back to that instance. Catches it: an instance that `open_pbip`,
  `close_desktop reopen` or `restart_desktop` started is matched by the file it
  was opened with until it has loaded. Tested: the same call then waited for
  the load (64 s) and showed the report.

- **`restart_desktop` restarted Desktop, then reported "An error occurred".**
  While waiting for the new Desktop, a bridge read timed out with
  `OperationCanceledException`, and only `McpException` was caught. Catches it:
  `Desktop.Bridge` turns every pipe failure into an `McpException` with the reason.

- **`input` replied `dialogs: none` while the save prompt was opening.**
  `keys: "%{F4}"` returned `dialogs: none`; the "Do you want to save your
  changes?" dialog was up a moment later. The first fix (reply once the dialog
  list is unchanged for 1 s) still missed it once: with no dialog yet, 1 s of
  "no change" passed before Desktop opened it (0.5 to over 1.7 s after Alt+F4).
  Why it looked right: the list was read after the keys were sent, and a later
  screenshot showed the dialog, so the keys clearly worked. Catches it: poll at
  least 2.5 s, until unchanged for 1 s, at most 4 s; tested 4 of 4 times in one
  relay session (Alt+F4 lists the prompt, `dialogButton: "Cancel"` then
  `dialogs: none`).

- **The save prompt vanished between calls in the test client, not in real use.**
  Each run of the scratch test client started a new `prlctl exec`, whose Terminal
  window took the foreground; the save prompt was sometimes gone by the next
  call. In one relay session (how Claude Code runs it) it stayed every time.
  Catches it: test dialog sequences inside one relay session.

- **A closing Desktop with no window blocked every tool.**
  After "Don't save" the old PBIDesktop stayed alive (no window, Responding=False,
  CPU climbing) while the reopened one started; every call failed with "2 Desktop
  instances are running", and `pbip` did not help because both had the same file.
  Why it looked right: the close had been answered correctly and the new window
  was up. Catches it: instance selection skips windowless PBIDesktop processes
  when a windowed one exists (and says so), and `close_desktop` waits 60 s for the
  exit and ends a windowless leftover by PID. Tested with a fake windowless
  `PBIDesktop.exe` (a copy of `ping.exe`): skipped, and the bridge is not asked,
  so calls stay at about 2.5 s instead of 15 to 23 s.

- **`close_desktop` and `open_pbip` looped for 60 s and never closed Desktop.**
  After "Don't save" Desktop showed
  "Auto recovery: There are recovered files that haven't been opened. Would you
  like to be notified the next time you start Power BI?" with two options and
  OK / Cancel. The close loop pressed Cancel, which cancels the close; it then
  sent WM_CLOSE again, got the save prompt again, and so on until 60 s. The
  dialog shows on every close while AutoRecovery holds a recovered file that was
  never opened (for example a `~$<name> (Recovered ...).pbix` file). OK alone is not safe
  either: the preselected option is "No, remove the files." Why it looked right:
  Cancel is correct for error dialogs, and every earlier test ran with an empty
  AutoRecovery folder. The dialog is an MSHTML page: UI Automation `Select()` on
  the "Yes" radio is accepted and changes nothing; a real click does. Catches it:
  `Close` answers Auto recovery with a click on "Yes, I want to view the files
  later", checks that it reads as selected, and only then presses OK. Tested on
  a real report: closed in 6 s (dialog already open) and 24 s (save prompt, then
  Auto recovery), recovered file kept.

- **`open_pbip` said "not opened" while Desktop was closing.**
  Seen once under CPU load in the guest: "PID N still open after 63 s; not
  ended, it still has a window; ... not opened. Use restart_desktop if it is
  stuck." Reproduced with busy loops in the guest and `open_pbip` 12 s after
  the previous one. `open_pbip` returns once the window is up and does not wait
  for the load, so the next close met a Desktop that was still loading. While
  it loads, Desktop shows its own progress window ("Working on it", "Loading
  project", "Loading data model", "Preparing report", no buttons) and drops
  WM_CLOSE: four WM_CLOSE posts in 45 s were dropped, the fifth was taken
  after the load, and Desktop then showed "Working on it" again while it shut
  down. The 60 s limit ran out in that shutdown, so the reply said "not
  opened". Desktop exited a few seconds later. Why it looked right: without
  load the demo loads in a few seconds and the close takes 1 to 15 s. The
  close only counted a cancelling refresh and our own reload as busy, not
  Desktop's own load. Catches it: `Close` counts Desktop's progress window
  (no buttons, process responding) as busy, like a cancelling refresh. The
  limit then grows up to 3 min, and WM_CLOSE is posted as soon as the window
  is gone. Tested under heavy guest load: closes after 50 s, and one after
  111 s ("waited for Desktop's progress window, last 'Working on it'"), all
  opened the file. A hung Desktop does not respond, so it is not counted as
  busy.

- **`close_desktop` said "still open ... it still has a window" while Desktop
  was shutting down.** Seen once under heavy guest load, right after a
  refresh: "PID 10032 still open after 61 s (answered 'Don't save' ...); not
  ended, it still has a window". The next call closed it 42 s later without
  any dialog, so Desktop had been shutting down the whole time. A DIAG build
  showed what happens after "Don't save":
  - The main window closes at once, but an untitled, unowned window stays
    visible.
  - The engine exits within about 10 s.
  - Then Desktop waits, using almost no CPU itself, until its
    `msedgewebview2.exe` and `Microsoft.Mashup.Container` child processes
    have ended. That phase took up to 33 s in 18 closes after a refresh.
  The fixed 60 s limit counted the untitled window as "still has a window",
  and said to use `restart_desktop`. The 100 s case was not seen again. Why it
  looked right: without load the whole shutdown takes 3 s. Catches it: once a
  window that took our WM_CLOSE is gone, `Close` treats Desktop as shutting
  down. It waits while the CPU time of Desktop and its child processes still
  rises (up to 3 min), and ends it by PID after 20 s with no rise. If the wait
  ends first, it says "still closing" and to call the tool again. The longest
  span without a rise seen in a shutdown was 10 s.

- **The close posted WM_CLOSE to the splash screen, which was already gone.**
  `open_pbip` under heavy guest load: "PID 1872 still open after 64 s; not
  ended, it still has a window". That Desktop was still starting. While
  Desktop starts, its splash and its main window take turns as the process's
  main window. `Close` read the handle once, got the splash, and the splash
  closed 3 s later. All six WM_CLOSE posts then went to a handle that no
  longer existed (`PostMessage` returned false), and the real main window
  never got a close. Catches it: `Close` takes the current main window again
  when its handle is gone without having taken a WM_CLOSE.

- **A hung Refresh dialog could not be ended with the tools.** Under 48 busy
  threads a demo refresh timed out after 300 s. Its Refresh dialog then stayed
  at "Evaluating..." for over 25 min, also after the load was gone; under load
  it was also seen at "Evaluation completed." for over 40 min. Cancel (from
  `close_desktop` and from `input dialogButton`) did nothing. `close_desktop`
  waits 3 min for the cancel each time and says "still open".
  `restart_desktop` refused while any dialog with buttons was open, so the only
  way out was Task Manager. Why the refusal looked right: most dialogs wait
  for an answer (save prompt, error box), and a restart would throw the
  question away. A running Refresh dialog waits for nobody. Catches it:
  `restart_desktop` restarts through a Refresh or Load dialog that offers
  Cancel when, for the whole watch, its text and buttons stay the same and
  Desktop with all its child processes uses at most 15 % of one core. It
  refuses for every other dialog, and as soon as the dialog changes or closes.
  A frozen dialog's Cancel is pressed once and not waited for; Desktop is
  ended by PID after 60 s. Tested: a refresh waiting in `Function.InvokeAfter`
  (dialog "Sales / Evaluating...", 3.1 % CPU over 63 s) restarted; the same
  with Cancel suppressed by a test hook was ended by PID after 60 s and
  reopened; a refresh loading rows was refused after 4 s ("changed"); a dialog
  stuck at "Waiting for other queries..." over a CPU-bound query was refused
  at 86 % CPU; the save prompt was refused at once. A source that answers
  slowly with no rows yet looks the same as a frozen dialog: pass a larger
  `waitSeconds` for slow sources.

- **A refresh right after `apply_external_changes` hung Desktop for good.**
  Twice in one day on a 3-page report (about 60 visuals, an import model,
  calculated columns), out of 33 apply-then-refresh cycles: the refresh
  pressed Refresh, no Refresh dialog came, Desktop showed only its progress
  window "Working on it", the bridge answered `HostNotReady`, Desktop and its
  engine used 6 to 8 % of one core, and it stayed so until it was ended by PID
  (12 and 7 min later). `dax_query` still worked during the hang. Desktop's
  own trace (`Traces\Performance\PBIDesktop.<pid>.*.log`, written when
  tracing is on) showed why the timing mattered: after every reload Desktop
  evaluates each query again (45 evaluations for that report, 186 for a
  14-table test report), and that goes on 2 to 6 s after the bridge reports
  the file open (up to 30 s on the test report), at 40 to 120 % of one core.
  `apply_external_changes` returned at "file open again", so `refresh`
  pressed during or right after those evaluations. In the 31 good cycles the
  press came during them (up to 5.9 s before their end), or once 1.1 s after.
  In both hangs the press came 0.3 and 1.4 s after the last evaluation, and
  the refresh never reached the query engine: none of the 6 schema
  evaluations a refresh makes, nothing in the engine trace. Why it looked
  right: the bridge answered with the file, no window was open, and dozens of
  cycles worked. Not reproduced on the test report: 5 presses timed 0.8 to
  3.4 s after the last evaluation all refreshed, plus 3 through the tools. Not proven what Desktop waits
  for in the hang; its trace has no entries for its UI. Catches it:
  `apply_external_changes` returns only once Desktop is ready (bridge has the
  file, no progress window, Desktop with all its child processes at most 15 %
  of one core for 3 s in a row; the CPU drop marks the end of the evaluations
  to the second), and `refresh` waits for the same before it presses. If the
  hang still comes, `refresh` and `apply_external_changes` see its signs
  (progress window only, `HostNotReady`, idle CPU) and after 30 s say to call
  `restart_desktop` instead of waiting out the timeout. A reload shows the
  same window and `HostNotReady` for about 5 s, mostly at 60 % of one core and
  more.

- **`refresh` returned about 70 s after the model's refresh time.**
  Reported: the tool said success "in 126 s" about 70 s after the model's
  refresh time. Watched a live refresh: Desktop's Refresh dialog closed 67 s
  after the last partition `RefreshedTime` (74 s in a second run). Desktop keeps working with the dialog open after the
  last table is written, so the wait was right; the reply printed the partition
  time as if it were the end. Catches it: the reply gives both, "Desktop finished
  at ..., last table loaded at ...".

- **"PackageSession" on a single refresh after `restart_desktop`: not reproduced.**
  Seen once: after `restart_desktop`, one refresh raised
  "Could not find a PackageSession" eight times while the model already held
  data; a clean close ("Don't save") and reopen, then refresh, worked. Compared:
  the kill-and-reopen `restart_desktop` did (then 3 clean
  refreshes), a manual kill of the process tree and reopen (refresh 127 s, no
  dialog), and a clean close and reopen (refresh 104 s, no dialog). The only
  difference seen: a kill leaves the old AnalysisServicesWorkspace folder behind.
  AutoRecovery and TempSaves were empty. Not proven what caused it. Catches it:
  `restart_desktop` now closes cleanly first and kills only if Desktop does not
  exit, and `refresh` stops at the first PackageSession dialog and says to use
  `close_desktop` with `reopen: true`, instead of letting eight dialogs pile up.

- **The status bar zoom has no value to set or read.**
  UI Automation shows Zoom In / Zoom Out buttons and a slider handle, but no
  percentage; "Report Zoomed To N%" exists only as a screen-reader announcement
  after a change, and it lags the change by a moment (85% was read back as
  100%). The zoom value button opens Desktop's Zoom dialog: preset radio buttons
  (400 to 33%, Fit to page) and a "Custom zoom level" spinner. The spinner stays
  disabled when Custom is chosen through SelectionItem; Invoke on the radio
  enables it. Catches it: `input zoom` uses the dialog (preset radio or Custom +
  spinner, Apply), waits until the announcement says the target, and presses
  Cancel on any failure so the dialog never stays open.
  That Cancel did not always happen: `zoom: 70` at 70% returned "Unrecognized
  error" (a UI Automation COM error) and left the dialog open. Not reproduced
  later (two runs at 70% both applied and closed), so the failing step is not
  known. Catches it: a zoom equal to the announced level returns "zoom already
  N%" without the dialog, or with only the spinner read and Cancel when no
  announcement exists yet; on any failure it tries Cancel, the dialog's X, then
  WM_CLOSE, and says whether the window is still open. Not tested: the failure
  path itself (an out-of-range 5000% is clamped by Desktop to 400%, no error). The first search of a
  freshly loaded report view finds nothing (lazy Chromium tree), so the lookups
  retry for 3 s.

- **A session kept the old tool schemas after /mcp, a new ToolSearch and a resume.**
  After a server update another session still saw `input` without `wheel` and
  `zoom`, although calls with them worked. Not the server: a fresh `tools/list`
  had both. Claude Code records a deferred tool's schema in the conversation the
  first time ToolSearch loads it, and a later ToolSearch for the same tool
  records nothing new (only tools not loaded before, such as
  `restart_desktop`); a resumed session replays that record. A new session (`claude -p`) got the new
  schema at once. Catches it: after a tool change, start a NEW Claude Code
  session (not resume) in the session that uses it. Part of it was real: the
  `open_pbip` description still said it waits until Desktop reports the file
  open; fixed with the other reopen descriptions.

## Scripts

- **PowerShell output from inside a delegate callback is discarded.**
  Output from an `EnumWindows` script block callback never reaches the pipeline,
  so a window list came back empty. That looked like "no windows open" when Desktop
  was visibly open. Catches it: collect into a `$script:` variable and print it
  after the call.
