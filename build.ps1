# Builds the Pulse engine + extension and produces pulse-<version>.vsix
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$version = (Get-Content extension/package.json -Raw | ConvertFrom-Json).version

Write-Host '==> Publishing engine (.NET)'
if (Test-Path extension/engine) { Remove-Item extension/engine -Recurse -Force }
dotnet publish engine/src/Pulse.Engine/Pulse.Engine.csproj -c Release -o extension/engine --nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

Write-Host '==> Building extension (TypeScript)'
Push-Location extension
try {
    npm ci --no-audit --no-fund
    if ($LASTEXITCODE -ne 0) { throw 'npm ci failed' }
    npm run compile
    if ($LASTEXITCODE -ne 0) { throw 'tsc failed' }
    npx vsce package --out "../pulse-$version.vsix"
    if ($LASTEXITCODE -ne 0) { throw 'vsce package failed' }
}
finally {
    Pop-Location
}

Write-Host ''
Write-Host "Done: $PSScriptRoot\pulse-$version.vsix"
Write-Host "Install with:  code --install-extension pulse-$version.vsix"
