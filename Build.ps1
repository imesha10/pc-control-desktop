param(
    [switch]$RegenerateIcons,
    [switch]$Standalone
)

$ErrorActionPreference = "Stop"

if ($RegenerateIcons) {
    Write-Host "Regenerating vector app & tray icon assets..." -ForegroundColor Cyan
    dotnet run --project (Join-Path $PSScriptRoot "tools\IconGen\IconGen.csproj") -- `
        (Join-Path $PSScriptRoot "src\PcControlDesktop\Assets\Icons") `
        (Join-Path $PSScriptRoot "docs")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$proj = Join-Path $PSScriptRoot "src\PcControlDesktop\PcControlDesktop.csproj"

if ($Standalone) {
    $outDir = Join-Path $PSScriptRoot "dist-standalone"
    Write-Host "Publishing standalone single-file win-x64 build -> $outDir..." -ForegroundColor Cyan
    dotnet publish $proj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $outDir
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-Host "Done! Standalone executable: $(Join-Path $outDir 'PcControlDesktop.exe')" -ForegroundColor Green
} else {
    $outDir = Join-Path $PSScriptRoot "dist"
    Write-Host "Publishing lightweight Release build -> $outDir\PcControlDesktop.exe..." -ForegroundColor Cyan
    dotnet publish $proj `
        -c Release `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $outDir
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-Host "Done! Launch: $(Join-Path $outDir 'PcControlDesktop.exe')" -ForegroundColor Green
}
