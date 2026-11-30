# Architecture

How the server connects Claude Code on the Mac with Power BI Desktop in the
Windows VM (the guest). For the problems that shaped this design, see
[TRAPS.md](../TRAPS.md).

## How it connects

```
Claude Code (Mac) --stdio--> prlctl exec --current-user pbi-desktop-mcp.exe --proxy   (guest)
                                   --HTTP + bearer--> 127.0.0.1:47100 pbi-desktop-mcp.exe
                                                      (Scheduled Task, logged-on user)
```

The server is a long-running process in the user's interactive session. It
runs there because the Desktop Bridge pipe rejects SYSTEM, and foreground,
input and `PrintWindow` need that session. It listens on guest loopback only.

The Mac does not reach it over the network. A managed or locked-down guest
firewall can drop all inbound connections and ignore local allow rules (see
[TRAPS.md](../TRAPS.md)). So the MCP client starts the same exe with `--proxy`
through `prlctl exec`. The proxy relays each JSON-RPC line to the server. This
works whatever the guest firewall does.

The exe is a console program, because `prlctl exec` gives stdio only to
console programs. Its manifest sets `consoleAllocationPolicy` to `detached`
(Windows 11 24H2 or later). So no console window ever opens, neither for the
proxy nor for the Scheduled Task.

## The plugin launcher

With the plugin, Claude Code runs `plugins/pbi-desktop/scripts/pbi-desktop-proxy`
with the VM name from the plugin option `vm_name` (empty: `pick-vm.sh` picks the one running VM). The script:

1. checks that `prlctl` is on the `PATH`,
2. asks the guest for the full path of the exe (`prlctl exec` does not expand
   `%LOCALAPPDATA%`),
3. checks that the exe exists,
4. runs the same `prlctl exec ... --proxy` command, with `--plugin-version`
   set to the plugin's version.

It looks up the exe path on every start, so it needs nothing from a manual
registration. It supports only the default port 47100.

When the plugin version and the guest server version differ, the server says
so. The MCP instructions and every tool reply start with
`Version mismatch: plugin X, guest server Y. Tell the user to run
/pbi-desktop:install, then /mcp.`, and `proxy.log` notes it once per session.
A manual registration (no plugin) skips this check.

## Sessions and the proxy lifetime

Every Claude Code session on the Mac starts its own proxy. Any number of them
can be connected at once: one server, one proxy process per session, all the
same exe.

- When the client closes the proxy's stdin, the proxy exits at once and
  `proxy.log` says "stdin closed, exiting".
- SIGTERM or SIGKILL of `prlctl` on the Mac does not reach the proxy in the
  guest. So each proxy also sends its client an MCP `ping` every 60 s. It
  exits when no answer came for 150 s. `proxy.log` notes the first answer
  ("client answers pings") and the exit.

## One call at a time

Read tools (`screenshot`, `dax_query`) run at the same time, from any session.
Tools that change something run one at a time, and a second one waits up to
30 s. A tool can return on a timeout or a dialog while its work still runs in
Desktop. The server then holds the turn until Desktop is free again, but lets
`input dialogButton` and `close_desktop` through. The exact replies and limits
are in [TOOLS.md](TOOLS.md#busy-replies).

## Why the exe is x64

The output is one self-contained `win-x64` exe (about 80 MB). It is x64 even on
an ARM64 guest, because AdomdClient (used for `dax_query`) ships an x64-only
native dll. On an ARM64 guest it runs under Windows x64 emulation. The first
start is slow there, because the single-file exe unpacks itself.

## Files in the guest

- `%LOCALAPPDATA%\Programs\pbi-desktop-mcp\pbi-desktop-mcp.exe`: the server and
  the proxy.
- Scheduled Task `pbi-desktop-mcp`: starts the server at logon.
- `%LOCALAPPDATA%\pbi-desktop-mcp\`: `token`, `server.log`, `proxy.log`. See
  [DEVELOPMENT.md](DEVELOPMENT.md#token-and-logs).
