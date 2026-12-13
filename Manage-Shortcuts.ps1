param(
    [ValidateSet("Menu", "StartMenu", "Desktop", "Both", "RemoveStart", "RemoveDesktop", "RemoveAll", "Status")]
    [string]$Action = "Menu"
)

$ErrorActionPreference = "Stop"

$AppName = "PC Control Desktop"

function Resolve-AppExecutable {
    $candidates = @(
        (Join-Path $PSScriptRoot "PcControlDesktop.exe"),
        (Join-Path $PSScriptRoot "dist\PcControlDesktop.exe"),
        (Join-Path $PSScriptRoot "dist-standalone\PcControlDesktop.exe"),
        (Join-Path $PSScriptRoot "src\PcControlDesktop\bin\Release\net9.0-windows\PcControlDesktop.exe")
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { return (Resolve-Path $c).Path }
    }
    return $null
}

$StartMenuDir = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
$DesktopDir   = [Environment]::GetFolderPath("Desktop")
if ([string]::IsNullOrWhiteSpace($DesktopDir)) {
    $DesktopDir = Join-Path $env:USERPROFILE "Desktop"
}

$StartMenuLnk = Join-Path $StartMenuDir "$AppName.lnk"
$DesktopLnk   = Join-Path $DesktopDir "$AppName.lnk"

function New-AppShortcut {
    param([string]$ShortcutPath, [string]$Label)

    $exePath = Resolve-AppExecutable
    if (-not $exePath) {
        Write-Host "  [!] PcControlDesktop.exe was not found. Run .\Build.ps1 first." -ForegroundColor Red
        return
    }

    $wsh = New-Object -ComObject WScript.Shell
    $sc = $wsh.CreateShortcut($ShortcutPath)
    $sc.TargetPath = $exePath
    $sc.WorkingDirectory = Split-Path $exePath
    $sc.IconLocation = "$exePath,0"
    $sc.Description = "PC Control Desktop - Windows 11 LAN Power, Services & SSH Bridge"
    $sc.Save()

    Write-Host "  [+] Created $Label shortcut: $ShortcutPath" -ForegroundColor Green
}

function Remove-AppShortcut {
    param([string]$ShortcutPath, [string]$Label)

    if (Test-Path $ShortcutPath) {
        Remove-Item -LiteralPath $ShortcutPath -Force
        Write-Host "  [-] Removed $Label shortcut: $ShortcutPath" -ForegroundColor Yellow
    } else {
        Write-Host "  [i] No $Label shortcut found to remove." -ForegroundColor DarkGray
    }
}

function Show-Status {
    $startInstalled = Test-Path $StartMenuLnk
    $deskInstalled  = Test-Path $DesktopLnk

    Write-Host ""
    Write-Host "  ====================================================" -ForegroundColor Cyan
    Write-Host "         PC Control Desktop - Shortcut Manager        " -ForegroundColor White
    Write-Host "  ====================================================" -ForegroundColor Cyan

    Write-Host "    Start Menu : " -NoNewline
    if ($startInstalled) { Write-Host "[Installed]" -ForegroundColor Green } else { Write-Host "[Not installed]" -ForegroundColor DarkGray }

    Write-Host "    Desktop    : " -NoNewline
    if ($deskInstalled)  { Write-Host "[Installed]" -ForegroundColor Green } else { Write-Host "[Not installed]" -ForegroundColor DarkGray }
    Write-Host ""
}

function Invoke-ShortcutAction {
    param([string]$Choice)
    switch ($Choice) {
        "StartMenu"     { New-AppShortcut -ShortcutPath $StartMenuLnk -Label "Start Menu" }
        "Desktop"       { New-AppShortcut -ShortcutPath $DesktopLnk   -Label "Desktop" }
        "Both"          {
            New-AppShortcut -ShortcutPath $StartMenuLnk -Label "Start Menu"
            New-AppShortcut -ShortcutPath $DesktopLnk   -Label "Desktop"
        }
        "RemoveStart"   { Remove-AppShortcut -ShortcutPath $StartMenuLnk -Label "Start Menu" }
        "RemoveDesktop" { Remove-AppShortcut -ShortcutPath $DesktopLnk   -Label "Desktop" }
        "RemoveAll"     {
            Remove-AppShortcut -ShortcutPath $StartMenuLnk -Label "Start Menu"
            Remove-AppShortcut -ShortcutPath $DesktopLnk   -Label "Desktop"
        }
        "Status"        { Show-Status }
    }
}

if ($Action -ne "Menu") {
    Invoke-ShortcutAction -Choice $Action
    exit 0
}

while ($true) {
    Show-Status
    Write-Host "    [1] Create Start Menu shortcut" -ForegroundColor White
    Write-Host "    [2] Create Desktop shortcut" -ForegroundColor White
    Write-Host "    [3] Create Both (Start Menu + Desktop)" -ForegroundColor White
    Write-Host "    [4] Remove Start Menu shortcut" -ForegroundColor Gray
    Write-Host "    [5] Remove Desktop shortcut" -ForegroundColor Gray
    Write-Host "    [6] Remove All shortcuts" -ForegroundColor Gray
    Write-Host "    [0] Exit" -ForegroundColor DarkGray
    Write-Host ""

    $pick = (Read-Host "  Select an option [0-6]").Trim()
    switch ($pick) {
        "1" { Invoke-ShortcutAction "StartMenu" }
        "2" { Invoke-ShortcutAction "Desktop" }
        "3" { Invoke-ShortcutAction "Both" }
        "4" { Invoke-ShortcutAction "RemoveStart" }
        "5" { Invoke-ShortcutAction "RemoveDesktop" }
        "6" { Invoke-ShortcutAction "RemoveAll" }
        "0" { Write-Host "  Bye!" -ForegroundColor Cyan; break }
        default { Write-Host "  [!] Invalid selection. Choose 0 through 6." -ForegroundColor Red }
    }
    if ($pick -eq "0") { break }
}
