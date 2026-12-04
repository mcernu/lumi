param(
    [ValidateSet('Free', 'Supporter')]
    [string]$Edition = 'Free'
)
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src\Lumi.csproj'
$outDir = Join-Path $repo ("artifacts\" + $Edition.ToLowerInvariant())
$exeName = if ($Edition -eq 'Supporter') { 'Lumi-Supporter.exe' } else { 'Lumi.exe' }

# Find a dotnet that actually has an SDK (a runtime-only install on PATH cannot build).
$dotnet = $null
$candidates = @((Get-Command dotnet -ErrorAction SilentlyContinue).Source, (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe')) | Where-Object { $_ -and (Test-Path $_) }
foreach ($candidate in $candidates) {
    $sdks = & $candidate --list-sdks 2>$null
    if ($LASTEXITCODE -eq 0 -and ($sdks | Where-Object { $_ -match '^8\.' })) { $dotnet = $candidate; break }
}
if (-not $dotnet) { throw 'No .NET 8 SDK found. Install it: https://dotnet.microsoft.com/download/dotnet/8.0' }

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }

$publishArgs = @(
    'publish', $project,
    '-c', 'Release',
    '-r', 'win-x64',
    '--self-contained',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-o', $outDir
)
if ($Edition -eq 'Supporter') { $publishArgs += '-p:Edition=Supporter' }

Write-Host "Building Lumi ($Edition)..." -ForegroundColor Magenta
& $dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

$built = Join-Path $outDir 'Lumi.exe'
if (-not (Test-Path $built)) { throw "Lumi.exe not found in $outDir" }
$final = Join-Path $outDir $exeName
if ($built -ne $final) { Move-Item $built $final -Force }

# Keep only the exe (drop .pdb / .xml docs).
Get-ChildItem $outDir -File | Where-Object { $_.Name -ne $exeName } | Remove-Item -Force

$hash = (Get-FileHash $final -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $exeName" | Set-Content -Path "$final.sha256" -Encoding ascii

Write-Host ''
Write-Host "Done: $final" -ForegroundColor Green
Write-Host "SHA-256: $hash"
