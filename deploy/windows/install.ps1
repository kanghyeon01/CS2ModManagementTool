<#
  CS2 Mod Management Tool: Windows agent setup. Run in PowerShell from the repository root:
    powershell -ExecutionPolicy Bypass -File deploy\windows\install.ps1

  What it does:
    1. checks the tools (Git, .NET SDK, Claude Code, ilspycmd) and prints install commands;
    2. creates %LOCALAPPDATA%\cs2mmt\secrets.toml (outside the workspace) and config\agent.toml;
    3. installs the agent: cs2mmt-agent.exe (C, no window) and the job worker cs2mmt-worker.exe (C#)
       into %LOCALAPPDATA%\cs2mmt;
    4. clones the mods into mods\ (from config\mods.toml) if they are missing;
    5. registers the scheduled task "CS2MMT Agent" that runs at log-on with highest privileges;
    6. runs the self-test.
  It does not change BIOS, power, sign-in or Windows Update settings.
#>
$ErrorActionPreference = 'Stop'
$Repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
Set-Location $Repo

function Need($cmd, $hint) {
    $c = Get-Command $cmd -ErrorAction SilentlyContinue
    if (-not $c) { Write-Host "  [missing] $cmd  ->  $hint" -ForegroundColor Yellow; return $false }
    Write-Host "  [ok] $cmd ($($c.Source))"; return $true
}

Write-Host "1) tools"
$ok = $true
$ok = (Need 'git' 'winget install -e --id Git.Git') -and $ok
$ok = (Need 'dotnet' 'winget install -e --id Microsoft.DotNet.SDK.10') -and $ok
$ok = (Need 'claude' 'irm https://claude.ai/install.ps1 | iex   (then: claude setup-token)') -and $ok
if (-not (Need 'ilspycmd' 'dotnet tool install -g ilspycmd   (optional: API diff for Claude)')) { }
if (-not $ok) { Write-Host "Install the missing tools, open a new PowerShell and run this script again."; exit 1 }

Write-Host "2) configuration"
$SecretsDir = Join-Path $env:LOCALAPPDATA 'cs2mmt'
New-Item -ItemType Directory -Force -Path $SecretsDir | Out-Null
$Secrets = Join-Path $SecretsDir 'secrets.toml'
if (-not (Test-Path $Secrets)) {
    Copy-Item (Join-Path $Repo 'config\agent-secrets.example.toml') $Secrets
    # Only this user may read it.
    icacls $Secrets /inheritance:r /grant:r "$($env:USERNAME):(R,W)" | Out-Null
    Write-Host "  created $Secrets  -> fill in api_token and claude_oauth_token"
}
$AgentToml = Join-Path $Repo 'config\agent.toml'
if (-not (Test-Path $AgentToml)) {
    Copy-Item (Join-Path $Repo 'config\agent.example.toml') $AgentToml
    Write-Host "  created $AgentToml  -> set the controller URLs, test_save, git author"
}

Write-Host "3) agent programs"
$Base = Join-Path $env:LOCALAPPDATA 'cs2mmt'
$AgentExe = Join-Path $Base 'cs2mmt-agent.exe'
$WorkerDir = Join-Path $Base 'worker'
$Worker = Join-Path $WorkerDir 'cs2mmt-worker.exe'
# Files in use cannot be replaced: stop a running agent first (a job in progress is retried later).
Stop-ScheduledTask -TaskName 'CS2MMT Agent' -ErrorAction SilentlyContinue
Get-Process -Name 'cs2mmt-agent', 'cs2mmt-worker' -ErrorAction SilentlyContinue | Stop-Process -Force
Copy-Item (Join-Path $Repo 'winagent\bin\cs2mmt-agent.exe') $AgentExe -Force
Write-Host "  [ok] $AgentExe"
dotnet build (Join-Path $Repo 'winagent\worker\Cs2mmt.Worker.csproj') -c Release -nologo -v:minimal -o $WorkerDir
if ($LASTEXITCODE -ne 0) { Write-Host "  building the worker failed (see above)" -ForegroundColor Yellow; exit 1 }
Write-Host "  [ok] $Worker"

Write-Host "4) mods"
& $Worker clone-mods --config $AgentToml
if ($LASTEXITCODE -ne 0) { Write-Host "  cloning the mods failed (see above); fix it and run this script again" -ForegroundColor Yellow }

Write-Host "5) scheduled task"
# A GUI-subsystem program: nothing shows on the desktop; the log is work\agent.log
$action = New-ScheduledTaskAction -Execute $AgentExe -Argument "run --config `"$AgentToml`" --mode boot" -WorkingDirectory $Repo
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
$principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 5) -StartWhenAvailable
Register-ScheduledTask -TaskName 'CS2MMT Agent' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Write-Host "  registered 'CS2MMT Agent' (at log-on of $env:USERNAME, highest privileges)"

# The tool no longer touches Windows sign-in on this PC (Sysinternals Autologon broke the owner's
# Windows Hello PIN twice). Remove the start-up task an earlier version registered.
# (PowerShell cmdlets, not schtasks: with ErrorActionPreference Stop, Windows PowerShell 5.1
# turns a native program's error output into a terminating error.)
if (Get-ScheduledTask -TaskName 'CS2MMT Boot Check' -ErrorAction SilentlyContinue) {
    Unregister-ScheduledTask -TaskName 'CS2MMT Boot Check' -Confirm:$false
    Write-Host "  removed the old 'CS2MMT Boot Check' start-up task"
}

Write-Host "6) self-test"
& $Worker selftest --config $AgentToml
Write-Host ""
Write-Host "Next: a full rehearsal from Discord: !run rehearsal"
