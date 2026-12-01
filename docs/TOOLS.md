# Tools

The server has 8 tools. This page lists every parameter, default and limit,
and how the tools behave when Desktop is busy.

Tool names in Claude Code:

- With the plugin: `mcp__plugin_pbi-desktop_pbi-desktop__<tool>`, for example
  `mcp__plugin_pbi-desktop_pbi-desktop__screenshot`.
- With a manual registration: `mcp__pbi-desktop__<tool>`.

Use these names in permission rules.

## Rules for all tools

### The `pbip` parameter

Every tool except `open_pbip` takes an optional `pbip`: the `.pbip` or `.pbix`
path, as a Mac path (`~/dev/...`, `/Users/...`) or a guest path. You need it
only when more than one Desktop instance runs.

- An instance is matched by the file its Desktop Bridge reports. While the
  bridge is busy (a file still loading), it is matched by the file on its
  command line.
- A full path matches only an instance with exactly that file open. A copy in
  another folder is a different file.
- A bare file name (`Report.pbip`) matches by name.
- A Desktop process with no window (one that is closing) is skipped when the
  instance is chosen. The reply then says `ignored PID ... (no window, closing)`.

### Mac paths

Mac paths must be under your Mac home folder. A Mac path (`/Users/<name>/...`
or `~/...`) is mapped to `\\Mac\Home\...` in the guest. Nothing else on the
Mac is visible there. `/Users/Shared/...` is refused. Any other
`/Users/<name>/...` is taken as your own home, because the guest cannot tell
Mac user names apart.

### The `dialogs:` line

Every reply ends with a `dialogs:` line. It lists each open Desktop dialog with
title, text and buttons, or says `none`. It is left out only when several
Desktop instances run and the call failed before one was chosen (for example
`busy`, or a missing `pbip`).

Early refusals (Desktop not running, several instances, path refused) come
back as normal error replies.

After `input` (click, keys, `dialogButton`) the `dialogs:` line is read once
the dialog list has settled: at least 2.5 s, unchanged for 1 s, at most 4 s.
So a save prompt opened by `%{F4}` is in the same reply.

### Timeouts and blocking dialogs

`refresh`, `dax_query` and `apply_external_changes` return an error when their
timeout passes. They also return an error when a dialog with buttons (an error
box) stays open for 5 s while they run. For `refresh`, its own Refresh dialog
is watched instead: Cancel means still loading, only Close means failed.
`screenshot` and `input` never wait for dialogs.

Do not run `apply_external_changes` and `refresh` at the same time.

### Busy replies

Read tools (`screenshot`, `dax_query`) can run at the same time, from any
Claude Code session.

Tools that change something (`refresh`, `apply_external_changes`, `input`,
`open_pbip`, `close_desktop`, `restart_desktop`) run one at a time. A second
one waits up to 30 s, then gets:
`busy: <tool> running for N s (waited 30 s). Retry when it has finished.`

Such a tool can return on a timeout or a dialog while its work still runs in
Desktop. Then the next one gets
`busy: the previous <tool> returned (timeout or dialog) but is still running in Desktop`.

- `input` with `dialogButton` and `close_desktop` still go through. So you can
  close the dialog, or close and reopen Desktop. Other tools wait until those
  end too.
- The busy reply has the real `dialogs:` line.
- After a `refresh` timeout or blocking dialog, other changing tools get
  `busy` until the Refresh dialog closes (at most 2 min).
- After an `apply_external_changes` timeout or error, they get `busy` until
  Desktop has the file open again and is ready (at most 3 min for each).

## screenshot

PNG of the Desktop main window plus any open Desktop dialog, taken with
`PrintWindow`. It works when the window is covered by other windows.

- The image is downscaled so the long edge is at most 1568 px, because
  Claude's API resizes larger images. The reply prints
  `window WxH, image wxh, scale s`.
- `x`, `y`, `width`, `height` (all four or none): a region in pixels of the
  last full screenshot. It comes back at native resolution, for small text
  (downscaled only if its long edge is over 1568 px).
- A region screenshot does not change the pixels `input` takes. Those stay the
  last full screenshot's.
- `pbip`: see above.

## refresh

Presses Desktop's own Refresh button (Home ribbon). It re-runs every query and
also adds new source columns, which a Power BI service refresh never does.

- Returns success once the Refresh dialog is gone and the model reports a new
  refresh time.
- Returns FAILED with every per-table error as soon as the dialog shows errors.
  The dialog stays open; close it with `input` `dialogButton: "Close"`.
- Refuses to start while a Desktop dialog is open.
- Before the press it waits up to 60 s until Desktop is ready: the bridge
  answers with the file, no progress window is up, and Desktop with all its
  child processes has used at most 15 % of one CPU core for 3 s in a row. A
  press while Desktop still worked on a reload hung it for good. If Desktop is
  still busy after 60 s, it refuses and nothing is pressed.
- When a press hangs Desktop, it returns at once instead of waiting for the
  timeout: for 30 s there is no Refresh dialog, only Desktop's progress window
  ("Working on it"), the bridge answers `HostNotReady`, and Desktop uses no
  CPU. Desktop does not recover from this; the reply says to call
  `restart_desktop`.
- Right after Desktop loads a file it can ignore the press. When there is no
  Refresh dialog and no new refresh time 10 s after a press, it presses again,
  at most 3 presses. The reply says when a press was ignored. After 3 ignored
  presses it returns "Refresh did not start".
- `timeoutSeconds`: default 300, clamped to 1..86400. On timeout it presses
  Cancel (or says why it could not) and returns the dialog text.
- After a timeout or a blocking dialog, see Busy replies above.
- `pbip`: see above.

## dax_query

Runs DAX (`EVALUATE`, `DEFINE ... EVALUATE`) or a DMV query
(`SELECT ... FROM $SYSTEM.TMSCHEMA_TABLES` and other `$SYSTEM` views) against
the model open in Desktop.

- Returns `{columns, rows, rowCount, truncated}` as JSON.
- `query`: required.
- `maxRows`: default 200, clamped to 1..10000.
- `timeoutSeconds`: default 60, clamped to 1..86400.
- `pbip`: see above.

## apply_external_changes

Reloads the PBIP from disk after files were edited outside Desktop. It calls
Desktop Bridge `file.reload/v1`, the same as Apply on the "files were changed
externally" banner. Then it waits until Desktop has the file open again and is
ready: no progress window, and Desktop with all its child processes idle (at
most 15 % of one CPU core) for 3 s in a row. Desktop goes on evaluating every
query for 2 to 30 s after it reports the file open, and a refresh pressed in
that phase hung it.

- The reply gives both times: `file open again ... after N s; ready after M s`.
- If Desktop is not ready after 3 min, the reply says `NOT ready` and why. If
  it shows the signs of the hang (progress window only, `HostNotReady`, no
  CPU) for 30 s, the reply says `Desktop is STUCK` and to call
  `restart_desktop`.

- `reloadModelDefinition`: also re-apply the semantic model definition (TMDL).
  Default true.
- `timeoutSeconds`: default 300, clamped to 1..86400.
- `pbip`: see above.
- Wait for it to return before you call `refresh` or `dax_query`.
- After a measure change, `dax_query` sees the new definition at once. Report
  visuals can keep showing cached values until `refresh`.

## input

Last resort for what no other tool does. It brings Desktop (or its dialog) to
the foreground first.

- `x`, `y`: click there, in pixels of the image the last full `screenshot` of
  the same Desktop instance returned. The tool multiplies them by that
  screenshot's scale.
- `modifiers`: `ctrl`, `shift`, `alt` or a combination like `ctrl+shift`, held
  during the click or wheel.
- `keys`: keys to send after the click, in WinForms SendKeys syntax, for
  example `^s`, `{ENTER}`, `%{F4}`.
- `dialogButton`: press the button with this caption in the open Desktop
  dialog, for example `Cancel`. It uses UI Automation, so no coordinates are
  needed. Captions are in the `dialogs:` line. Use this to close a dialog, not
  a click.
- `wheel: n`: scroll n notches (negative = down) at `x, y`, or at the centre
  of the report canvas without them. No click. With `modifiers: "ctrl"` it
  zooms the canvas.
- `zoom: 100`: set the canvas zoom to this percentage through Desktop's Zoom
  dialog. No foreground, no coordinates. Use it alone.
- `pbip`: see above.

Tips:

- Wait about 2 s after a click before the screenshot that checks it.
- Desktop runs in edit mode, so a plain click on a visual only selects it. To
  press a slicer item or a button, click with `modifiers: "ctrl"`. More
  Ctrl-clicks multi-select. A Ctrl-click on a selected item deselects it.
- To clear hover styling before a check, click the grey margin left of the
  report page, never a pane edge.

## open_pbip

Opens a `.pbip` or `.pbix`, for example a copy in another folder, or a `.pbix`
exported from the service.

- `path`: required. Mac path or guest path. Other file types, and UNC paths
  other than `\\Mac\...`, are refused. A file that does not exist is refused.
- `keepOthers`: default false, which closes every running Desktop first, the
  way `close_desktop` does ("Don't save"). With true it closes none and starts
  the file as one more instance. It refuses when that file is already open.
- Returns as soon as the window is up (seconds), with `loading: true`, the
  path and the new PID. The next call of any tool waits until Desktop has
  loaded the file (at most 100 s).
- Run `refresh` after a `.pbip`: its model is empty. A `.pbix` keeps the data
  it was saved with.
- With several instances open, pass `pbip` to every other tool.

## close_desktop

Closes Desktop cleanly.

- The save prompt gets "Don't save", never Save, because a Desktop save
  rewrites the PBIP files. Files on disk are kept. Changes made only inside
  Desktop are lost.
- Auto recovery gets "Yes, I want to view the files later" and OK, so
  recovered files are kept.
- Error dialogs get Cancel.
- It waits up to 60 s for the process to exit. It ends the process by PID only
  if no window is left.
- While Desktop is busy (a file still loading, for example right after
  `open_pbip`; a refresh still cancelling; a timed-out
  `apply_external_changes` still reloading) Desktop ignores the close. The
  tool then waits up to 3 min in total and closes as soon as Desktop is free.
  It also keeps waiting while Desktop shows its progress window ("Working on
  it") during the shutdown. The Refresh dialog gets Cancel once, not again.
- Once Desktop has taken the close, it keeps waiting (up to 3 min) while
  Desktop and its child processes still use CPU. If the wait ends first, the
  reply says `still closing`: call the tool again. After 20 s without any CPU
  use, Desktop is ended by PID.
- `reopen: true` opens the same PBIP again. The model is empty then: run
  `refresh`. The reopen returns with `loading: true`, as `open_pbip` does.
- `pbip`: see above.

## restart_desktop

Last resort, only when Desktop is stuck. For a normal close and reopen use
`close_desktop` with `reopen: true`.

- It closes the way `close_desktop` does, and kills Desktop only if it does
  not exit within 60 s (up to 3 min while Desktop is busy, as above). Then it
  opens the same PBIP again.
- It refuses at once when Desktop answers normally, when a dialog is open that
  waits for an answer (a save prompt, an error, a failed refresh: close it with
  `input` `dialogButton`), when it restarted in the last 10 minutes, or when
  Desktop is not running and no `pbip` is given. With `pbip` and no Desktop
  running, it opens that file.
- Only when Desktop looks stuck does it watch for `waitSeconds` (default 120,
  minimum 60), checking every 3 s. It still refuses if Desktop recovers, a
  dialog opens, or Desktop or its engine keeps using CPU (a slow load, not a
  hang).
- A running Refresh or Load dialog (one with Cancel) can hang for 40 min and
  more, and Cancel then does nothing. `restart_desktop` restarts through such
  a dialog when it is frozen: during the whole watch its text and buttons stay
  the same, and Desktop with all its child processes (engine, Mashup
  containers, WebView2) uses at most 15 % of one CPU core. It refuses as soon
  as the dialog changes or closes, and at the end when the CPU was used. It
  presses Cancel once, does not wait for the cancel, and ends Desktop by PID
  if it has not exited after 60 s.
- A refresh that waits for a slow source with no rows yet looks the same as a
  frozen one. For slow sources pass a larger `waitSeconds`.
- The model is empty afterwards: run `refresh`.
- `pbip`: see above.
