param(
    [switch]$RegenerateIcons,
    [switch]$Standalone,
    [switch]$Agent,
    [switch]$All
)

$ErrorActionPreference = "Stop"

if ($RegenerateIcons) {
    Write-Host "Regenerating vector app & tray icon assets..." -ForegroundColor Cyan
    dotnet run --project (Join-Path $PSScriptRoot "tools\IconGen\IconGen.csproj") -- `
        (Join-Path $PSScriptRoot "src\PcControlDesktop\Assets\Icons") `
        (Join-Path $PSScriptRoot "docs")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$desktopProj = Join-Path $PSScriptRoot "src\PcControlDesktop\PcControlDesktop.csproj"
$agentProj   = Join-Path $PSScriptRoot "src\PcControlAgent\PcControlAgent.csproj"

$buildDesktop = $All -or (-not $Agent) -or $Standalone
$buildAgent   = $All -or $Agent

if ($buildDesktop) {
    if ($Standalone) {
        $outDir = Join-Path $PSScriptRoot "dist-standalone"
        Write-Host "Publishing standalone single-file Desktop (win-x64) -> $outDir..." -ForegroundColor Cyan
        dotnet publish $desktopProj `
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
        Write-Host "Publishing lightweight Release Desktop -> $outDir\PcControlDesktop.exe..." -ForegroundColor Cyan
        dotnet publish $desktopProj `
            -c Release `
            -p:DebugType=none `
            -p:DebugSymbols=false `
            -o $outDir
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        Write-Host "Done! Launch: $(Join-Path $outDir 'PcControlDesktop.exe')" -ForegroundColor Green
    }
}

if ($buildAgent) {
    $winAgentDir   = Join-Path $PSScriptRoot "dist-agent\win-x64"
    $linuxAgentDir = Join-Path $PSScriptRoot "dist-agent\linux-x64"

    Write-Host "Publishing self-contained single-file Agent (win-x64) -> $winAgentDir..." -ForegroundColor Cyan
    dotnet publish $agentProj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $winAgentDir
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $winAgentExe = Join-Path $winAgentDir "PcControlAgent.exe"
    if (-not (Test-Path $winAgentExe)) {
        throw "Expected Windows Agent binary was not produced at $winAgentExe"
    }
    Get-ChildItem -Path $winAgentDir -File | Where-Object { $_.Name -ne "PcControlAgent.exe" } | Remove-Item -Force -ErrorAction SilentlyContinue
    Write-Host "Done! Windows Agent: $winAgentExe" -ForegroundColor Green

    Write-Host "Publishing self-contained single-file Agent (linux-x64) -> $linuxAgentDir..." -ForegroundColor Cyan
    dotnet publish $agentProj `
        -c Release `
        -r linux-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $linuxAgentDir
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $rawLinuxBin    = Join-Path $linuxAgentDir "PcControlAgent"
    $targetLinuxBin = Join-Path $linuxAgentDir "pccontrol-agent"
    if (-not (Test-Path $rawLinuxBin)) {
        throw "Expected Linux Agent binary was not produced at $rawLinuxBin"
    }
    Move-Item -Path $rawLinuxBin -Destination $targetLinuxBin -Force
    Get-ChildItem -Path $linuxAgentDir -File | Where-Object { $_.Name -ne "pccontrol-agent" } | Remove-Item -Force -ErrorAction SilentlyContinue
    Write-Host "Done! Linux Agent: $targetLinuxBin" -ForegroundColor Green
}
