# Troubleshooting

All commands on this page run on the Mac. Set `VM` to your VM name
(`prlctl list -a` lists them). The blocks have no `#` comments, because zsh
does not allow them on the command line by default.

## Read the logs

The single quotes keep `$env` for the guest:

```sh
VM="Windows 11"
prlctl exec "$VM" --current-user powershell -NoProfile -Command 'Get-Content $env:LOCALAPPDATA\pbi-desktop-mcp\server.log -Tail 50'
```

For relay problems, read `proxy.log` instead:

```sh
VM="Windows 11"
prlctl exec "$VM" --current-user powershell -NoProfile -Command 'Get-Content $env:LOCALAPPDATA\pbi-desktop-mcp\proxy.log -Tail 50'
```

To attach both logs to a GitHub issue, copy them to your Mac Desktop folder:

```sh
VM="Windows 11"
prlctl exec "$VM" --current-user powershell -NoProfile -Command 'Copy-Item $env:LOCALAPPDATA\pbi-desktop-mcp\server.log, $env:LOCALAPPDATA\pbi-desktop-mcp\proxy.log \\Mac\Home\Desktop'
```

Check the files for report names or data you do not want to share before you
attach them. What the logs contain: [DEVELOPMENT.md](DEVELOPMENT.md#token-and-logs).

## Self test

This checks the path rules of the installed exe. Exit code 0 means pass.

```sh
VM="Windows 11"
EXE=$(prlctl exec "$VM" --current-user cmd /c 'echo %LOCALAPPDATA%\Programs\pbi-desktop-mcp\pbi-desktop-mcp.exe' | tr -d '\r')
prlctl exec "$VM" --current-user "$EXE" --selftest; echo "exit $?"
```

It prints `selftest: ok`, or `selftest FAILED:` with each failed rule.

## Messages from the plugin launcher

You see these in `/mcp` or with `claude --debug`.

- `pbi-desktop: prlctl not found on PATH`: install Parallels Desktop Pro or
  Business. `prlctl` ships with it, usually in `/usr/local/bin`.
- `no Parallels VM is running`: start the Windows VM and log on.
- `several VMs are running`: set the plugin option "Parallels VM name" in
  `/plugin`, or stop the other VMs.
- `cannot run a command in the VM "..."`: start the VM, or fix the option
  "Parallels VM name". It must match `prlctl list -a`.
- `pbi-desktop-mcp is not installed in the guest`: run `/pbi-desktop:install`,
  then `/mcp`.
- `unexpected answer from the guest for %LOCALAPPDATA%`: the guest did not
  answer with a Windows path. The message shows what it answered.

## Install problems

- `/pbi-desktop:install` says `Download of pbi-desktop-mcp.exe failed`: the
  guest has no internet access, or the release (or the tag given with
  `-Version`) does not exist.
- The installer does not print `LISTEN` and exits with 1: the server did not
  start listening. The installer prints the end of `server.log`; the cause is
  usually there.
- `Port 47100 is already held by PID ...`: another program uses the port.
  Stop that program and run the install again. The plugin supports only port
  47100. A manual install can use another port, see
  [DEVELOPMENT.md](DEVELOPMENT.md#custom-port).

## Problems while you work

- "Desktop Bridge pipe ... is not available": Desktop is still starting, or
  the preview feature is off. In Power BI Desktop, go to File > Options and
  settings > Options > Preview features. Turn on "Enable external tool access
  to Power BI Desktop through secure local APIs", then restart Desktop.
- "pbi-desktop-mcp relay: ..." or "server returned HTTP ...": the proxy cannot
  reach the server. Check that the Scheduled Task `pbi-desktop-mcp` runs, and
  read `server.log`.
- The server shows as failed or disconnected in `/mcp`: the server or the
  proxy was restarted (the installer does both). Reconnect with `/mcp`. If it
  does not come back, read `proxy.log`.
- Every tool reply starts with `Version mismatch: plugin X, guest server Y`:
  the plugin was updated but the server in the guest was not (or the other way
  round). Run `/pbi-desktop:install`, then `/mcp`.
- Every tool shows up twice: you have the plugin and a manual registration.
  Remove the manual one with `claude mcp remove pbi-desktop -s user`.
- `busy: ...`: another tool call still runs, or a refresh or reload still runs
  in Desktop after a timeout. See [TOOLS.md](TOOLS.md#busy-replies).
- The Refresh dialog hangs (for example at "Evaluating..." or "Evaluation
  completed.") and Cancel does not take: `close_desktop` says "still open ...
  (waited for a refresh still cancelling)". Call `restart_desktop`. It watches
  the dialog for `waitSeconds` (default 120 s) and restarts Desktop when the
  dialog did not change and Desktop used no CPU in that time. If it refuses
  because the dialog changed or the CPU was used, the refresh is still
  working: wait.
- `refresh` or `apply_external_changes` says Desktop is stuck or hung ("only
  Desktop's progress window ... HostNotReady"): Desktop shows "Working on it"
  and never finishes. Call `restart_desktop`.

## Very high CPU load in the guest

These limits were seen only under extreme CPU load in the guest (about 24 busy
threads per core). Under normal load the tools work as described.

- A load can take longer than 100 s. Then `refresh`, `dax_query` or another
  tool says "still loading ... after N s of waiting in this call". Wait, then
  call the tool again. The second call does not wait for the load any more.
- `close_desktop` right after `open_pbip` can say "still loading ... after
  N s" without closing anything. Call `close_desktop` again once the load is
  done.
- A close can take more than 100 s while Desktop shuts down. The reply can
  say "did not exit ...; ended by PID", and `open_pbip` can then take over
  120 s, so Claude Code moves it to the background. Wait for the result.
- The window of a new Desktop can take nearly 60 s to appear. If the reply
  says "no Desktop window appeared within 60 s", check with `screenshot`. If
  Desktop is up, go on; if not, call `open_pbip` again.
- A refresh of the demo once timed out after 300 s under 48 busy threads,
  and its Refresh dialog then hung. See the entry about a hanging Refresh
  dialog above.
- The installer can take many minutes. Stop the CPU load first.
