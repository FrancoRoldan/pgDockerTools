# Builds pgdocker and installs it for the current user (no admin needed).
# Usage, from the repo root:  powershell -ExecutionPolicy Bypass -File scripts\install.ps1
# Run it again to update: the binary is replaced, your pgdocker.yml is kept.
$ErrorActionPreference = "Stop"

$installDir = Join-Path $env:LOCALAPPDATA "Programs\pgdocker"
$repo = Split-Path $PSScriptRoot -Parent

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw ".NET 10 SDK not found. Install it from https://dotnet.microsoft.com/download"
}

Write-Host "Building pgdocker..."
dotnet publish "$repo\src\PgDocker.Cli" -c Release -r win-x64 -o "$installDir" --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

$config = Join-Path $installDir "pgdocker.yml"
if (-not (Test-Path $config)) {
    # Absolute backup path, so backups land in one place whatever folder you run pgdocker from.
    $backups = (Join-Path $installDir "backups").Replace("\", "/")
    (Get-Content "$repo\pgdocker.template.yml" -Raw).Replace("path: ./backups", "path: $backups") |
        Set-Content $config -Encoding utf8
    Write-Host "Created config: $config"
} else {
    Write-Host "Kept existing config: $config"
}

$userPath = [Environment]::GetEnvironmentVariable("PATH", "User")
if (($userPath -split ";") -notcontains $installDir) {
    [Environment]::SetEnvironmentVariable("PATH", (($userPath.TrimEnd(";"), $installDir) -join ";").TrimStart(";"), "User")
    Write-Host "Added to PATH: $installDir (open a new terminal)"
}

Write-Host ""
Write-Host "pgdocker installed. Next: edit $config, then run 'pgdocker backup' in a new terminal."
