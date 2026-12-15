<#
.SYNOPSIS
  Builds Wispr Slop and installs it for the current user.
.DESCRIPTION
  - Publishes the tray app (WisprSlop.exe) and the CLI (wslop.exe) to %LOCALAPPDATA%\Programs\WisprSlop
  - Adds a Start Menu shortcut and starts it with Windows (untick in the tray menu)
  - Adds the install folder to your user PATH so `wslop` works in any new terminal
  - Starts the app (skip with -NoLaunch)
  Re-run it any time to update. Requires the .NET 9 SDK.
#>
param([switch]$NoLaunch)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $MyInvocation.MyCommand.Path
$dest = Join-Path $env:LOCALAPPDATA 'Programs\WisprSlop'

Write-Host "Installing Wispr Slop to $dest"

# A running copy locks its DLLs; stop it so the update can overwrite them.
Get-Process WisprSlop -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 400

dotnet publish (Join-Path $repo 'src\WisprSlop\WisprSlop.csproj') -c Release -o $dest --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw "Building the app failed." }
dotnet publish (Join-Path $repo 'src\WisprSlop.Cli\WisprSlop.Cli.csproj') -c Release -o $dest --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw "Building the CLI failed." }

# Start Menu shortcut
$lnk = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Wispr Slop.lnk'
$shell = New-Object -ComObject WScript.Shell
$sc = $shell.CreateShortcut($lnk)
$sc.TargetPath = Join-Path $dest 'WisprSlop.exe'
$sc.WorkingDirectory = $dest
$sc.Description = 'Hold Ctrl + Win to dictate anywhere'
$sc.Save()

# Start with Windows (same entry the tray menu's "Start with Windows" toggle writes).
Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'WisprSlop' -Value ('"' + (Join-Path $dest 'WisprSlop.exe') + '"')

# Put wslop on the user PATH (takes effect in new terminals).
$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
if (-not (($userPath -split ';') -contains $dest)) {
    [Environment]::SetEnvironmentVariable('Path', ($userPath.TrimEnd(';') + ';' + $dest), 'User')
    Write-Host "Added $dest to your user PATH (open a new terminal to use 'wslop')."
}

Write-Host "Installed. Hold Ctrl + Win to dictate; double-tap for hands-free; Esc cancels."
if (-not $NoLaunch) { Start-Process (Join-Path $dest 'WisprSlop.exe') }
