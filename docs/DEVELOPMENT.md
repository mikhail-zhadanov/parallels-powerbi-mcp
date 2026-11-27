# Development

Build from source, install your own build by hand, use another MCP client, or
make a release. Plugin users do not need this page.

## Other ways to install the plugin

From the shell instead of a Claude Code session:

```sh
claude plugin marketplace add mikhail-zhadanov/parallels-powerbi-mcp
claude plugin install pbi-desktop@parallels-powerbi-mcp --config vm_name="Windows 11"
```

On Claude Code 2.1.275 or later, one line in a session does both steps:
`/plugin install pbi-desktop --marketplace mikhail-zhadanov/parallels-powerbi-mcp`.

To install a given release in the guest, add the tag:
`/pbi-desktop:install -Version vX.Y.Z`.

## Build (Mac)

Run this in the repo folder:

```sh
dotnet publish src/PbiDesktopMcp -c Release -o publish
```

It needs the .NET 10 SDK. To install it per user, without sudo:

```sh
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0 --install-dir ~/.dotnet
```

Then use `~/.dotnet/dotnet`, or add `~/.dotnet` to `PATH`.

The output is one self-contained `win-x64` exe (about 80 MB). See
[ARCHITECTURE.md](ARCHITECTURE.md#why-the-exe-is-x64) for why it is x64.

## Lint

```sh
dotnet format src/PbiDesktopMcp --verify-no-changes
```

In the guest, check both PowerShell scripts with PSScriptAnalyzer:
`Invoke-ScriptAnalyzer install.ps1` and
`Invoke-ScriptAnalyzer plugins/pbi-desktop/scripts/install.ps1`. Install it
once before with `Install-Module PSScriptAnalyzer -Scope CurrentUser`.

## Manual install (guest, once, and after every build)

No admin rights are needed. Run this from the Mac, in the repo folder. The repo
must be under your home folder, so the guest sees it through `\\Mac\Home`. In
every block below, set `VM` to your VM name (`prlctl list -a` lists them). The
blocks have no `#` comments, because zsh does not allow them on the command
line by default.

```sh
VM="Windows 11"
case $PWD in "$HOME"/*) ;; *) echo "run this in the repo folder, under your home folder" >&2; false;; esac &&
prlctl exec "$VM" --current-user powershell -NoProfile -ExecutionPolicy Bypass \
  -File "\\\\Mac\\Home\\$(printf '%s' "${PWD#"$HOME"/}" | tr / '\\')\\install.ps1"
```

`install.ps1` in the repo root runs the installer that ships in the plugin,
`plugins/pbi-desktop/scripts/install.ps1`, with the exe from `publish\`. It is
the same script that `/pbi-desktop:install` runs with `-FromRelease`.

The installer:

1. ends the running server and every proxy of this Windows user (connected
   sessions reconnect with `/mcp`),
2. copies the exe to `%LOCALAPPDATA%\Programs\pbi-desktop-mcp`,
3. registers the Scheduled Task `pbi-desktop-mcp` (at logon, this user, no time
   limit, restart on failure) and starts it,
4. prints `LISTEN 127.0.0.1:47100` when the server is up.

### Custom port

To use another port, add `-Port N` at the end of the install command. The
installer then prints the `--port N` to add to the registration (after
`--proxy`). Without it the proxy talks to 47100. The plugin supports only
47100, so a custom port works only with a manual registration.

### Register with Claude Code (Mac)

```sh
VM="Windows 11"
EXE=$(prlctl exec "$VM" --current-user cmd /c 'echo %LOCALAPPDATA%\Programs\pbi-desktop-mcp\pbi-desktop-mcp.exe' | tr -d '\r')
claude mcp add pbi-desktop -s user -- prlctl exec "$VM" --current-user "$EXE" --proxy
claude mcp list
```

`claude mcp list` should show `pbi-desktop: ... Connected`.

`prlctl exec` does not expand `%LOCALAPPDATA%`, so the full guest path is
looked up once and written into the registration.

If you also install the plugin, Claude Code keeps both servers, because their
commands differ. Every tool then shows up twice, as `mcp__pbi-desktop__<tool>`
and as `mcp__plugin_pbi-desktop_pbi-desktop__<tool>`. Remove the manual one
with `claude mcp remove pbi-desktop -s user`.

### Other MCP clients

Any MCP client that can launch a stdio server works. Register a stdio server
with this command, with the real VM name and the exe path from above:

```json
{"command": "prlctl", "args": ["exec", "<VM>", "--current-user", "<EXE>", "--proxy"]}
```

## Token and logs

On first start the server writes a random bearer token to
`%LOCALAPPDATA%\pbi-desktop-mcp\token`. Only this Windows user can read it.
The proxy reads it from there.

Logs are in the same folder:

- `server.log`: one line per tool call (tool, `isError`, first 200 characters
  of the reply), plus warnings and errors.
- `proxy.log`: messages from the relay, for example "stdin closed, exiting",
  "client answers pings" and the version mismatch note.

Past about 5 MB a log moves to `server.log.1` or `proxy.log.1`, replacing the
older one. `server.log` is rotated at server start, `proxy.log` on write.

How to read them from the Mac: [TROUBLESHOOTING.md](TROUBLESHOOTING.md#read-the-logs).

## The demo report

`plugins/pbi-desktop/examples/Demo` is a small PBIP. Its data is built into the
model, so it needs no data source credentials. It ships in the plugin, so
plugin users can open it without a clone (`/pbi-desktop:demo`). After
`refresh` the card shows 500 and `EVALUATE Sales` returns 4 rows.

## Release

1. Set the same version in `src/PbiDesktopMcp/PbiDesktopMcp.csproj` and
   `plugins/pbi-desktop/.claude-plugin/plugin.json`.
2. Push a tag `vX.Y.Z`.

CI (`.github/workflows/build.yml`) checks that the two versions and the tag
match, checks formatting, builds the exe and attaches it to the GitHub release
as `pbi-desktop-mcp.exe`. That is the name `/pbi-desktop:install` downloads.
Plugin users then update as the README says.
