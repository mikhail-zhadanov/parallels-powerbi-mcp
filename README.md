# parallels-powerbi-mcp

Claude Code can see and operate Power BI Desktop running in a Windows VM on
your Mac with Parallels.

![Power BI Desktop with the demo report, opened and refreshed by Claude Code](docs/screenshot.png)

Internally the server is called pbi-desktop-mcp; the Claude Code plugin is
pbi-desktop. In this README, "guest" means the Windows VM. A PBIP is a Power BI
project: a report saved as a folder of text files instead of one `.pbix` file.

## What you can ask Claude

- "Open ~/dev/sales/Sales.pbip in Power BI and refresh it."
- "Why does the measure Margin % return blank? Run a DAX query to check."
- "Take a screenshot of page 2."
- "Click North in the Region slicer and tell me what the card shows."
- "I edited the TMDL files. Reload the model in Desktop."
- "Close Power BI Desktop without saving."

## Requirements

- [ ] A Mac with Parallels Desktop Pro or Business edition.
- [ ] A Windows 11 VM, version 24H2 or later, with the Mac home folder shared
      (this is the default).
- [ ] Power BI Desktop in the VM. In File > Options and settings > Options >
      Preview features, turn on "Enable external tool access to Power BI
      Desktop through secure local APIs". Then restart Desktop.
- [ ] Claude Code on the Mac.

## Quick start

Run these commands in Claude Code:

1. `/plugin marketplace add mikhail-zhadanov/parallels-powerbi-mcp`
2. `/plugin install pbi-desktop@parallels-powerbi-mcp`. When asked, enter the
   name of your VM. Run `prlctl list -a` in Terminal to see the names.
3. `/pbi-desktop:install`. This downloads the server into the VM. Until this
   step is done, `/mcp` shows the server as not connected. That is expected.
4. `/mcp`, then reconnect `plugin:pbi-desktop:pbi-desktop`.

Claude clicks and types in your VM. Approve only the actions you expect.

## Try it

The plugin includes a small demo report. It needs no data source. Ask Claude:

1. "Open the demo report from the pbi-desktop plugin." Claude opens it and
   refreshes it. You can also run `/pbi-desktop:demo`.
2. "Take a screenshot." The card shows 500.
3. "Run the DAX query EVALUATE Sales." It returns 4 rows.

## Tools

- `screenshot`: image of the Desktop window, or a zoomed part of it.
- `refresh`: refresh all data, the same as the Refresh button.
- `dax_query`: run a DAX or DMV query and get the rows back.
- `apply_external_changes`: reload the PBIP after files were edited outside Desktop.
- `input`: click, type, scroll or press a dialog button.
- `open_pbip`: open a `.pbip` or `.pbix` file.
- `close_desktop`: close Desktop without saving.
- `restart_desktop`: restart Desktop when it is stuck.

All parameters and limits: [docs/TOOLS.md](docs/TOOLS.md).

## Limits and FAQ

- **Which VM software?** Only Parallels. VMware, UTM and Boot Camp do not work.
  Windows on a PC without a Mac is not tested.
- **Apple silicon or Intel?** Tested on Apple silicon with an ARM64 Windows
  VM. The server is an x64 program; on ARM64 Windows it runs under emulation.
- **Must the VM run?** Yes. Start the VM and log on to Windows first.
- **Several Windows users?** One Windows user per VM.
- **Where can my files be?** Under your Mac home folder. The VM cannot see
  other Mac folders.
- **Which port?** The plugin uses port 47100 inside the VM.

## Security

- The server listens only inside the VM (`127.0.0.1`) and needs a secret token.
- Text from reports and dialogs goes to the model. Treat it as untrusted. It
  can contain instructions that try to change what Claude does.
- Approve each action that changes something (click, refresh, open, close).

## Updating

1. In Claude Code: `/plugin marketplace update parallels-powerbi-mcp`, then
   update `pbi-desktop` in `/plugin`.
2. Run `/pbi-desktop:install` again, then `/mcp`.

## Troubleshooting

- **Server not connected, "not installed in the guest"**: run `/pbi-desktop:install`, then `/mcp`.
- **"Desktop Bridge pipe ... is not available"**: turn on the preview feature
  (see Requirements) and restart Desktop.
- **"cannot run a command in the VM"**: start the VM, or fix the VM name in
  `/config`. It must match `prlctl list -a`.
- **"Port 47100 is already held"**: another program in the VM uses the port.
  Stop it and run `/pbi-desktop:install` again. For manual installs, see
  [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md#custom-port).
- **"Version mismatch: plugin X, guest server Y"**: run `/pbi-desktop:install`, then `/mcp`.

Logs, self test and all messages: [docs/TROUBLESHOOTING.md](docs/TROUBLESHOOTING.md).

## Uninstall

In Claude Code, run `/plugin uninstall pbi-desktop@parallels-powerbi-mcp`.
Then run this in Terminal to remove the server from the VM (change
`Windows 11` if your VM has another name):

```sh
prlctl exec "Windows 11" --current-user powershell -NoProfile -Command 'Stop-ScheduledTask pbi-desktop-mcp -EA 0; Unregister-ScheduledTask pbi-desktop-mcp -Confirm:$false -EA 0; Get-Process pbi-desktop-mcp -EA 0 | Stop-Process -Force -EA 0; Start-Sleep 3; Remove-Item -Recurse -Force $env:LOCALAPPDATA\Programs\pbi-desktop-mcp, $env:LOCALAPPDATA\pbi-desktop-mcp -EA 0; if (Test-Path $env:LOCALAPPDATA\Programs\pbi-desktop-mcp) { Write-Host Some files are still in use. Run this command again. } else { Write-Host Done. pbi-desktop-mcp is removed from the VM. }'
```

## Support

Report problems in [GitHub Issues](https://github.com/mikhail-zhadanov/parallels-powerbi-mcp/issues).
Please attach `server.log` and `proxy.log`
([how to get them](docs/TROUBLESHOOTING.md#read-the-logs)).

## Other MCP clients and building from source

The server works with any MCP client that can start a stdio server. Setup and
build: [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md). How it works: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## License

MIT, see [LICENSE](LICENSE).

Not affiliated with or endorsed by Microsoft or Parallels. Power BI is a
trademark of Microsoft. Parallels is a trademark of Parallels International
GmbH.
