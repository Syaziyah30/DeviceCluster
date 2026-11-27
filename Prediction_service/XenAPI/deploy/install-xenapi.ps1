<#
    Installs XenAPI as a Windows service so it runs 24 hours a day: starts at boot,
    restarts itself if it crashes, and survives anyone logging off.

    RUN THIS ON THE SERVER (SSSBPD01), in PowerShell opened with "Run as Administrator",
    from the folder that holds XenAPI.exe (the publish output copied over):

        .\install-xenapi.ps1            # first install
        .\install-xenapi.ps1 -Update    # after copying a newer build over this folder

    Before the first run, set the SQL connection string ONCE, machine-wide, so the service
    can see it (a service does not read your user registry). It is kept out of every file
    in git on purpose:

        [Environment]::SetEnvironmentVariable('SQL_CONN', '<connection string>', 'Machine')

    Optional, recommended once the API is reachable by browsers: also set a key. Every /api
    call except /api/health then needs the header  X-Api-Key: <key>

        [Environment]::SetEnvironmentVariable('XENAPI_KEY', '<long random string>', 'Machine')

    Like install-service.ps1 for the ML service, it checks everything first and stops with a
    clear message rather than half-configuring anything. To undo:

        sc.exe stop XenAPI
        sc.exe delete XenAPI
#>

[CmdletBinding()]
param(
    [string] $ServiceName = 'XenAPI',
    [int]    $Port        = 5080,
    [string] $MlServiceUrl = 'http://127.0.0.1:8000',
    [switch] $Update
)

$ErrorActionPreference = 'Stop'
$AppDir = $PSScriptRoot
$Exe    = Join-Path $AppDir 'XenAPI.exe'

function Fail([string] $message) {
    Write-Host ''
    Write-Host "  STOPPED: $message" -ForegroundColor Red
    Write-Host '  Nothing was changed.' -ForegroundColor Red
    Write-Host ''
    exit 1
}
function Ok([string] $message) { Write-Host "  OK    $message" -ForegroundColor Green }

Write-Host ''
Write-Host '  Checking prerequisites' -ForegroundColor Cyan
Write-Host '  ----------------------'

# --- 1. Administrator ------------------------------------------------------
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Fail 'Not running as Administrator. Close this window, right-click PowerShell, choose "Run as administrator", and try again.'
}
Ok 'running as Administrator'

# --- 2. The app is here ----------------------------------------------------
if (-not (Test-Path $Exe)) { Fail "XenAPI.exe not found in $AppDir. Run this script from the published folder." }
Ok "XenAPI.exe found    $Exe"

# --- 3. ASP.NET Core runtime 10 (the build is framework-dependent) ----------
$runtimes = & dotnet --list-runtimes 2>$null
if (-not ($runtimes | Select-String 'Microsoft.AspNetCore.App 10\.')) {
    Fail 'The ASP.NET Core 10 runtime is not installed. Install the "ASP.NET Core Runtime 10.x - Hosting Bundle" for Windows x64 from dot.net, then re-run.'
}
Ok 'ASP.NET Core 10 runtime present'

# --- 4. SQL connection string is set machine-wide ---------------------------
$sql = [Environment]::GetEnvironmentVariable('SQL_CONN', 'Machine')
if ([string]::IsNullOrWhiteSpace($sql)) {
    Fail "SQL_CONN is not set at machine level. Set it first (see the top of this file). It is not read from your user registry because the service does not run as you."
}
Ok 'SQL_CONN is set (value not shown)'

# --- 5. Service state -------------------------------------------------------
$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing -and -not $Update) {
    Fail "A service named '$ServiceName' already exists (status: $($existing.Status)). To replace its files with this build, run:  .\install-xenapi.ps1 -Update"
}
if (-not $existing -and $Update) {
    Fail "-Update was given but no '$ServiceName' service exists yet. Run it without -Update for the first install."
}
if ($existing) { Ok "existing '$ServiceName' service found (will be restarted)" } else { Ok "no existing '$ServiceName' service" }

# --- 6. Port is free (unless it is our own service holding it) --------------
if (-not $existing) {
    $inUse = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue
    if ($inUse) {
        $procId = ($inUse | Select-Object -First 1).OwningProcess
        $proc   = Get-Process -Id $procId -ErrorAction SilentlyContinue
        Fail "Port $Port is already in use by $($proc.ProcessName) (PID $procId). Pick another with -Port, or stop that program."
    }
    Ok "port $Port is free"
}

# --- Install / update ------------------------------------------------------
Write-Host ''
Write-Host '  Installing' -ForegroundColor Cyan
Write-Host '  ----------'

if ($existing) {
    if ($existing.Status -ne 'Stopped') {
        Stop-Service $ServiceName -Force
        $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    Ok 'service stopped (files can now be replaced; they already were if you copied before running this)'
}
else {
    # URL and ML address go in the service's own environment, so they survive a re-copy of the files.
    sc.exe create $ServiceName binPath= "`"$Exe`"" start= auto DisplayName= "XenAPI - Device Cluster API" | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail "sc.exe create failed (exit $LASTEXITCODE)." }
    sc.exe description $ServiceName "Device Cluster pipeline API (Logic.dll + Model.dll). Calls the ML service and SQL Server." | Out-Null

    $envKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
    New-ItemProperty -Path $envKey -Name Environment -PropertyType MultiString -Force -Value @(
        "ASPNETCORE_URLS=http://0.0.0.0:$Port",
        "ML_SERVICE_URL=$MlServiceUrl"
    ) | Out-Null
    Ok "service '$ServiceName' created, set to start automatically at boot"

    # Restart on crash: 5 s, 15 s, then 60 s; the failure counter resets after a day.
    sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
    Ok 'recovery: restarts automatically after a crash'

    # Let other machines reach it. Remove this rule if the API should be local-only.
    $rule = "XenAPI $Port"
    if (-not (Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule -DisplayName $rule -Direction Inbound -Protocol TCP -LocalPort $Port -Action Allow | Out-Null
    }
    Ok "firewall: inbound TCP $Port allowed"
}

Start-Service $ServiceName
(Get-Service $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
Ok 'service running'

# --- Prove it works --------------------------------------------------------
Write-Host ''
Write-Host '  Checking it answers' -ForegroundColor Cyan
Write-Host '  -------------------'
$health = $null
for ($i = 0; $i -lt 10 -and -not $health; $i++) {
    try { $health = Invoke-RestMethod "http://localhost:$Port/api/health" -TimeoutSec 5 } catch { Start-Sleep 2 }
}
if (-not $health) {
    Write-Host '  The service started but /api/health did not answer. Check Event Viewer > Windows Logs > Application (source XenAPI).' -ForegroundColor Red
    exit 1
}
Write-Host ("  status={0}  ml={1}  models={2}  sql={3}" -f $health.status, $health.mlService, $health.mlModelsLoaded, $health.sql)
if ($health.status -ne 'ok') {
    Write-Host '  Running, but a dependency is not healthy (see above). Fix that dependency; the API needs no restart.' -ForegroundColor Yellow
}

Write-Host ''
Write-Host "  Done.  http://<this-server>:$Port/api/health" -ForegroundColor Green
Write-Host '  Browser (HTTPS) access needs a certificate bound to the site; plain HTTP is used until one is configured.' -ForegroundColor Yellow
Write-Host ''
