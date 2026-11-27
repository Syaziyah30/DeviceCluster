<#
    Builds XenAPI into a ready-to-copy folder, and optionally copies it to the server.

    RUN THIS ON THE DEVELOPMENT PC (anywhere dotnet is installed):

        .\publish-xenapi.ps1                                  # just build -> ..\..\..\artifacts\XenAPI
        .\publish-xenapi.ps1 -Destination \\SSSBPD01\c$\XenAPI   # build, then copy it there

    The copy is additive (robocopy /E): files that no longer exist in the new build are NOT
    deleted from the server, and nothing is purged. If the service is running and holds the
    DLLs locked, stop it first (install-xenapi.ps1 -Update does that for you on the server).
#>

[CmdletBinding()]
param(
    [string] $Destination = '',
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'

$project = Join-Path $PSScriptRoot '..\XenAPI.csproj'
$out     = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..\artifacts\XenAPI'))

Write-Host ''
Write-Host "  Publishing XenAPI ($Configuration) -> $out" -ForegroundColor Cyan
dotnet publish $project -c $Configuration -o $out --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

# The install script travels with the build so the server needs nothing else from this repo.
Copy-Item (Join-Path $PSScriptRoot 'install-xenapi.ps1') $out -Force
Write-Host '  OK    build complete' -ForegroundColor Green

if ($Destination) {
    Write-Host ''
    Write-Host "  Copying to $Destination" -ForegroundColor Cyan
    robocopy $out $Destination /E /NFL /NDL /NJH /NJS /NP | Out-Null
    # robocopy exit codes 0-7 mean success (some files copied / nothing to do); 8+ is a failure.
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed (exit code $LASTEXITCODE). Check the path and your access to it." }
    Write-Host '  OK    copied' -ForegroundColor Green
    Write-Host ''
    Write-Host '  Next, on the server, in PowerShell as Administrator:' -ForegroundColor Yellow
    Write-Host "    cd <the folder you copied to>"
    Write-Host '    .\install-xenapi.ps1          # first time'
    Write-Host '    .\install-xenapi.ps1 -Update  # later releases'
}
else {
    Write-Host ''
    Write-Host '  Copy that folder to the server, then run install-xenapi.ps1 there as Administrator.' -ForegroundColor Yellow
}
Write-Host ''
