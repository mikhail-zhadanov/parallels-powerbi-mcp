<#
One-time install (and update) of pbi-desktop-mcp in the Windows guest, as the
logged-on user. No admin needed: the server listens on loopback only, so there is
no firewall rule.

Two sources for the exe:
- Default: publish\pbi-desktop-mcp.exe under -Source. From the Mac, after
  `dotnet publish src/PbiDesktopMcp -c Release -o publish`, run install.ps1 in the
  repo root (it calls this script with -Source set to the repo) through
  `prlctl exec` as shown in docs/DEVELOPMENT.md (Manual install).
- -FromRelease: download pbi-desktop-mcp.exe from the GitHub release (-Version
  latest or a tag such as v0.1.0). No clone and no .NET needed. The Claude Code
  plugin command /pbi-desktop:install runs this.
#>
param(
  [int]$Port = 47100,
  [string]$Source = $PSScriptRoot,
  [switch]$FromRelease,
  [ValidatePattern('^(latest|v\d+\.\d+\.\d+.*)$')]
  [string]$Version = 'latest',
  # For tests: a URL or a file path used instead of the release URL.
  [Parameter(DontShow)]
  [string]$ExeUrl
)
$ErrorActionPreference = 'Stop'

$task = 'pbi-desktop-mcp'
$dir = Join-Path $env:LOCALAPPDATA "Programs\$task"
$exe = Join-Path $dir 'pbi-desktop-mcp.exe'

$tmp = $null
if ($FromRelease -or $ExeUrl) {
  if (-not $ExeUrl) {
    $releases = 'https://github.com/mikhail-zhadanov/parallels-powerbi-mcp/releases'
    $ExeUrl = if ($Version -eq 'latest') { "$releases/latest/download/pbi-desktop-mcp.exe" }
      else { "$releases/download/$Version/pbi-desktop-mcp.exe" }
  }
  # Download to a temp file and check it before stopping anything: a failed or
  # partial download would leave the user with no server at all.
  $tmp = Join-Path ([IO.Path]::GetTempPath()) "pbi-desktop-mcp-$PID.exe"
  try {
    if (Test-Path -LiteralPath $ExeUrl -PathType Leaf) {
      Copy-Item -LiteralPath $ExeUrl $tmp -Force
    } else {
      # The progress bar makes Invoke-WebRequest in Windows PowerShell many times slower.
      $ProgressPreference = 'SilentlyContinue'
      Invoke-WebRequest -Uri $ExeUrl -OutFile $tmp -UseBasicParsing
    }
    # A wrong URL can still answer 200 with an HTML page, so check for a PE image.
    $len = (Get-Item -LiteralPath $tmp).Length
    $bytes = New-Object byte[] 4096
    $fs = [IO.File]::OpenRead($tmp)
    try { $n = $fs.Read($bytes, 0, $bytes.Length) } finally { $fs.Dispose() }
    $pe = $len -gt 1MB -and $n -ge 0x40 -and $bytes[0] -eq 0x4D -and $bytes[1] -eq 0x5A
    if ($pe) {
      $off = [BitConverter]::ToInt32($bytes, 0x3C)
      $pe = $off -gt 0 -and $off + 4 -le $n -and
        [Text.Encoding]::ASCII.GetString($bytes, $off, 4) -eq "PE`0`0"
    }
    if (-not $pe) { throw "Not a Windows executable ($len bytes): $ExeUrl" }
  } catch {
    Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
    # Windows PowerShell reports a GitHub 404 (no such release or tag) as "connection
    # was closed unexpectedly".
    throw "Download of pbi-desktop-mcp.exe failed. Check the guest's internet access and that the release exists. URL: $ExeUrl. Error: $($_.Exception.Message)"
  }
  $src = $tmp
  "DOWNLOADED $ExeUrl ($([math]::Round($len / 1MB)) MB, SHA256 $((Get-FileHash -LiteralPath $tmp -Algorithm SHA256).Hash))"
} else {
  $src = Join-Path $Source 'publish\pbi-desktop-mcp.exe'
  # Check before stopping anything: a missing build or unmounted share would leave
  # the user with no server at all.
  if (-not (Test-Path $src)) { throw "Not found: $src. Run dotnet publish first, and check that the Mac share is mounted." }
}

# Copy out of the Mac share: the task starts at logon, possibly before the share is
# mounted, and a running exe on the share would block the next build.
Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
# The server and every relay (`--proxy`): each connected Claude Code session
# reconnects with /mcp afterwards. Only this user's: stopping another user's
# process is access denied, and it is not ours to stop.
$me = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$ids = @(Get-CimInstance Win32_Process -Filter "Name='pbi-desktop-mcp.exe'" | Where-Object {
  $o = Invoke-CimMethod -InputObject $_ -MethodName GetOwner -ErrorAction SilentlyContinue
  "$($o.Domain)\$($o.User)" -eq $me
} | ForEach-Object { [int]$_.ProcessId })
if ($ids) {
  Stop-Process -Id $ids -Force -ErrorAction SilentlyContinue
  Wait-Process -Id $ids -Timeout 15 -ErrorAction SilentlyContinue
}
try {
  New-Item -ItemType Directory -Force $dir | Out-Null
  # A killed process is still listed (empty command line) and keeps the exe locked for a
  # moment after Wait-Process returns, so retry the copy instead of trusting one wait.
  for ($i = 1; ; $i++) {
    try { Copy-Item $src $exe -Force; break }
    catch [System.IO.IOException] { if ($i -ge 30) { throw }; Start-Sleep -Seconds 1 }
  }
  if ($tmp) { Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue }
} catch {
  if ($tmp) { Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue }
  # Bring the old version back rather than leave nothing running.
  Start-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
  throw
}

# Runs as this user in the interactive session: the Desktop Bridge pipe rejects
# SYSTEM, and PrintWindow / input need the user's desktop.
$action = New-ScheduledTaskAction -Execute $exe -Argument "--port $Port"
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $me
$principal = New-ScheduledTaskPrincipal -UserId $me -LogonType Interactive -RunLevel Limited
# Defaults that would bite: ExecutionTimeLimit 3 days kills the server silently,
# and priority 7 is below normal.
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -Priority 4 `
  -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) `
  -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName $task -Action $action -Trigger $trigger -Principal $principal `
  -Settings $settings -Force | Out-Null
# Ours are stopped, so a listener now belongs to someone else and the server could not bind.
$held = Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue | Select-Object -First 1
if ($held) {
  $name = (Get-Process -Id $held.OwningProcess -ErrorAction SilentlyContinue).ProcessName
  throw "Port $Port is already held by PID $($held.OwningProcess) ($name). Stop that process and install again. The Claude Code plugin supports only port 47100; a manual install can use -Port <free port>."
}
Start-ScheduledTask -TaskName $task
# The single-file exe unpacks on first start, slowly under x64 emulation on ARM64.
for ($i = 0; $i -lt 60 -and -not (Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue); $i++) {
  Start-Sleep -Seconds 1
}

"TASK $((Get-ScheduledTask -TaskName $task).State) user=$me"
$listen = Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue
if (-not $listen) {
  $log = Join-Path $env:LOCALAPPDATA "$task\server.log"
  Write-Host "ERROR: nothing listens on port $Port after 60 s. Server log: $log" -ForegroundColor Red
  if (Test-Path $log) { Get-Content $log -Tail 20 }
  exit 1
}
$listen | ForEach-Object { "LISTEN $($_.LocalAddress):$($_.LocalPort)" }
# The proxy defaults to 47100 and does not read the task, so it must be told.
if ($Port -ne 47100) { "Register the proxy with: ... --current-user `"`$EXE`" --proxy --port $Port" }
