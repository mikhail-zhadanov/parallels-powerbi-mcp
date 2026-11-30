---
description: Install or update the pbi-desktop-mcp server in the Parallels Windows guest from the latest GitHub release. Run once after installing the plugin and again to update.
argument-hint: "[-Version vX.Y.Z]"
disable-model-invocation: true
---

Install (or update) the pbi-desktop-mcp server in the Parallels Windows guest.
This is also the update path: after a plugin update the guest still runs the
old server until this runs again, and every tool reply then starts with
`Version mismatch: plugin X, guest server Y`.
The plugin option `vm_name` names the VM. When it is empty, the one running
Parallels VM is used.

The installer is `${CLAUDE_PLUGIN_ROOT}/scripts/install.ps1`. The guest sees the
Mac home folder as `\\Mac\Home`, so the script runs from there. It downloads
`pbi-desktop-mcp.exe` from the GitHub release, copies it to
`%LOCALAPPDATA%\Programs\pbi-desktop-mcp`, registers the Scheduled Task
`pbi-desktop-mcp` and starts the server. No admin rights are needed. It stops a
running server and every relay, so connected Claude Code sessions need `/mcp`
afterwards.

Arguments from the user: `$ARGUMENTS`. Allowed are `-Version vX.Y.Z` (a release
tag, default latest). Put them at the end of the command below. Refuse anything
else.

Run this with the Bash tool, exactly as written apart from the arguments. `pick_vm`
uses the running VM when the option is empty.

```sh
. '${CLAUDE_PLUGIN_ROOT}/scripts/pick-vm.sh' && pick_vm '${user_config.vm_name}' &&
SCRIPT='${CLAUDE_PLUGIN_ROOT}/scripts/install.ps1'
case $SCRIPT in "$HOME"/*) ;; *) echo "the plugin is not under the Mac home folder, so the guest cannot see it: $SCRIPT" >&2; false;; esac &&
prlctl exec "$VM" --current-user powershell -NoProfile -ExecutionPolicy Bypass \
  -File "\\\\Mac\\Home\\$(printf '%s' "${SCRIPT#"$HOME"/}" | tr / '\\')" -FromRelease
```

It can take a minute (download of about 80 MB, first start of the server).

Success: the output has a `DOWNLOADED ...` line, then `TASK Running ...` and
`LISTEN 127.0.0.1:47100`, and the exit code is 0.

On failure, show the error and explain it in one or two sentences:

- `prlctl: command not found`: Parallels Desktop Pro or Business is needed, with
  `prlctl` on the Mac `PATH`.
- No VM running: start the Windows VM and log on. Several running: set the
  plugin option "Parallels VM name" in `/plugin`, or stop the other VMs.
- The VM is not found: fix the option, it must match `prlctl list -a`.
- `Download of pbi-desktop-mcp.exe failed`: the guest has no internet access, or
  the release or tag does not exist.
- No `LISTEN` and exit code 1: the script printed the end of `server.log`; the
  cause is usually there.
- `Port 47100 is already held by PID ...`: another program uses the port. The
  user must stop that program and run the install again. The plugin supports
  only port 47100.

After success, tell the user:

1. In Power BI Desktop: File > Options and settings > Options > Preview
   features, turn on "Enable external tool access to Power BI Desktop through
   secure local APIs", then restart Desktop. Skip this if it is already on.
2. Run `/mcp` and reconnect `plugin:pbi-desktop:pbi-desktop`. It shows as
   failed until the server is installed.
3. If `/mcp` also lists a separate `pbi-desktop` server (from a manual install),
   every tool is there twice. Once the plugin server works, remove the old one
   with `claude mcp remove pbi-desktop -s user`.
4. To try it, run `/pbi-desktop:demo` or ask "open the demo report from the
   pbi-desktop plugin". The demo report is at
   `${CLAUDE_PLUGIN_ROOT}/examples/Demo/Demo.pbip`.
