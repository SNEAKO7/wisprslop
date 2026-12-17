<#
.SYNOPSIS
  Builds Wispr Slop (dictation and talk-back) and installs it for the current user.
.DESCRIPTION
  - Publishes the tray app (WisprSlop.exe), the CLI (wslop.exe) and the talk-back command (wback.exe) to %LOCALAPPDATA%\Programs\WisprSlop
  - Adds a Start Menu shortcut and starts it with Windows (untick in the tray menu)
  - Adds the install folder to your user PATH so `wslop` and `wback` work in any new terminal
  - Downloads the talk-back voice (Supertonic 3, about 145 MB) once to %USERPROFILE%\.wispr-back\models
  - Downloads natural speech once: llama.cpp's llama-server (Vulkan, about 30 MB) to %USERPROFILE%\.wispr-back\llama.cpp
    and the Qwen3.5-2B model (about 1.3 GB) to %USERPROFILE%\.wispr-back\models\qwen3.5-2b
  - Points Claude Code's hooks at wback.exe in %USERPROFILE%\.claude\settings.json (backed up first;
    skip with -NoHooks, undo with: wback uninstall) and copies the catch-up skill to %USERPROFILE%\.claude\skills
  - Removes the old separate Wispr Back app (%LOCALAPPDATA%\Programs\WisprBack) if it is there
  - Starts the app (skip with -NoLaunch)
  Re-run it any time to update. Requires the .NET 9 SDK. Run it from a normal PowerShell window,
  not from inside a packaged app.
#>
param([switch]$NoLaunch, [switch]$NoHooks)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $MyInvocation.MyCommand.Path
$dest = Join-Path $env:LOCALAPPDATA 'Programs\WisprSlop'
$oldDir = Join-Path $env:LOCALAPPDATA 'Programs\WisprBack'
$modelDir = Join-Path $env:USERPROFILE '.wispr-back\models\supertonic-3-int8'
$modelUrl = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/sherpa-onnx-supertonic-3-tts-int8-2026-05-11.tar.bz2'
$modelFiles = 'duration_predictor.int8.onnx', 'text_encoder.int8.onnx', 'vector_estimator.int8.onnx',
              'vocoder.int8.onnx', 'tts.json', 'unicode_indexer.bin', 'voice.bin'

Write-Host "Installing Wispr Slop to $dest"

# WPF quietly leaves out XAML pages when a build path passes 260 characters,
# so a repo that sits deep in the file system is built through a short drive letter.
$src = $repo
$mapped = $null
if ($repo.Length -gt 80) {
    $mapped = [char[]](80..90) | Where-Object { -not (Test-Path "$($_):\") } | Select-Object -First 1
    if (-not $mapped) { throw 'No free drive letter (P to Z) to build from; move the repo to a shorter path.' }
    subst "$($mapped):" "$repo"
    if ($LASTEXITCODE -ne 0) { throw "Mapping $($mapped): to the repo failed." }
    $src = "$($mapped):\"
}

try {
    # A running copy locks its DLLs; stop it so the update can overwrite them.
    Get-Process WisprSlop -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 400

    dotnet publish (Join-Path $src 'src\WisprSlop\WisprSlop.csproj') -c Release -o $dest --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "Building the app failed." }
    dotnet publish (Join-Path $src 'src\WisprSlop.Cli\WisprSlop.Cli.csproj') -c Release -o $dest --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "Building the CLI failed." }

    # wback is what Claude's hooks run for every event, so it is built native (starts in about 10 ms).
    # The native linker finds the C++ build tools through vswhere, which lives in the VS Installer folder.
    $vsInstaller = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
    if (Test-Path $vsInstaller) { $env:PATH = "$vsInstaller;$env:PATH" }
    dotnet publish (Join-Path $src 'src\wback\wback.csproj') -c Release -o $dest --nologo -v quiet
    if ($LASTEXITCODE -ne 0) {
        Write-Host 'Native build of wback needs the C++ build tools; using a normal .NET build instead (a bit slower to start).' -ForegroundColor Yellow
        dotnet publish (Join-Path $src 'src\wback\wback.csproj') -c Release -o $dest --nologo -v quiet -p:PublishAot=false
        if ($LASTEXITCODE -ne 0) { throw "Building wback failed." }
    }
}
finally {
    if ($mapped) { subst "$($mapped):" /d | Out-Null }
}

# Talk-back voice model, downloaded once.
New-Item -ItemType Directory -Force $modelDir | Out-Null
$missing = $modelFiles | Where-Object { -not (Test-Path (Join-Path $modelDir $_)) }
if ($missing) {
    Write-Host 'Downloading the talk-back voice (Supertonic 3, about 145 MB)...'
    $tmp = Join-Path $env:TEMP ('wisprslop-voice-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory $tmp | Out-Null
    try {
        $archive = Join-Path $tmp 'model.tar.bz2'
        curl.exe -L --fail --retry 5 --retry-all-errors -o $archive $modelUrl
        if ($LASTEXITCODE -ne 0) { throw "Downloading the voice model failed." }
        tar.exe -xjf $archive -C $tmp
        if ($LASTEXITCODE -ne 0) { throw "Unpacking the voice model failed." }
        $folder = Get-ChildItem $tmp -Directory | Select-Object -First 1
        foreach ($f in $modelFiles + 'LICENSE', 'README.md') {
            $from = Join-Path $folder.FullName $f
            if (Test-Path $from) { Copy-Item $from $modelDir -Force }
        }
    }
    finally { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}

# Natural speech: a small local model rewrites each spoken summary into casual speech. llama.cpp's llama-server
# (MIT) runs it on the GPU as a child process of the app; the model is Qwen3.5-2B (Apache-2.0). Both pinned and
# checked by SHA-256. A failed download only leaves natural speech off (the summary is then read as written).
$llamaBuild = 'b13360'
$llamaDir = Join-Path $env:USERPROFILE '.wispr-back\llama.cpp'
$llamaUrl = "https://github.com/ggml-org/llama.cpp/releases/download/$llamaBuild/llama-$llamaBuild-bin-win-vulkan-x64.zip"
$llamaSha = '0c9be39224df80994316990d20d42249eea369fd5d106ed3241ba9f70232d80e'
$llamaFiles = 'llama-server.exe', 'llama-server-impl.dll', 'llama-common.dll', 'llama.dll', 'mtmd.dll',
              'ggml.dll', 'ggml-base.dll', 'ggml-vulkan.dll', 'ggml-cpu-*.dll', 'libomp.dll', 'LICENSE-LLVM-OpenMP'
$llmDir = Join-Path $env:USERPROFILE '.wispr-back\models\qwen3.5-2b'
$llmFile = 'Qwen3.5-2B-Q4_K_M.gguf'
$llmUrl = "https://huggingface.co/unsloth/Qwen3.5-2B-GGUF/resolve/f6d5376be1edb4d416d56da11e5397a961aca8ae/$llmFile"
$llmSha = 'aaf42c8b7c3cab2bf3d69c355048d4a0ee9973d48f16c731c0520ee914699223'
# The same model's image reader (voice control: "describe this screenshot").
$visionFile = 'mmproj-F16.gguf'
$visionUrl = "https://huggingface.co/unsloth/Qwen3.5-2B-GGUF/resolve/f6d5376be1edb4d416d56da11e5397a961aca8ae/$visionFile"
$visionSha = '7035e9cb8d7c6a9681d07eef9a364783e86ea4cd73faab2eabb4f43a101830c7'
try {
    if ((Get-Content (Join-Path $llamaDir 'build.txt') -ErrorAction SilentlyContinue) -ne $llamaBuild) {
        Write-Host "Downloading llama.cpp $llamaBuild for natural speech (about 30 MB)..."
        $tmp = Join-Path $env:TEMP ('wisprslop-llama-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory $tmp | Out-Null
        try {
            $zip = Join-Path $tmp 'llama.zip'
            curl.exe -L --fail --retry 5 --retry-all-errors -o $zip $llamaUrl
            if ($LASTEXITCODE -ne 0) { throw 'downloading llama.cpp failed' }
            if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $llamaSha) { throw 'the llama.cpp download does not match its checksum' }
            $x = Join-Path $tmp 'x'
            Expand-Archive $zip $x
            if (Test-Path $llamaDir) { Remove-Item $llamaDir -Recurse -Force }
            New-Item -ItemType Directory $llamaDir | Out-Null
            foreach ($f in $llamaFiles) { Copy-Item (Join-Path $x $f) $llamaDir }
            curl.exe -L --fail -s -o (Join-Path $llamaDir 'LICENSE') "https://raw.githubusercontent.com/ggml-org/llama.cpp/$llamaBuild/LICENSE"
            Set-Content (Join-Path $llamaDir 'build.txt') $llamaBuild
        }
        finally { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
    }
    $llmPath = Join-Path $llmDir $llmFile
    if (-not (Test-Path $llmPath)) {
        Write-Host 'Downloading the natural-speech model (Qwen3.5-2B, about 1.3 GB)...'
        New-Item -ItemType Directory -Force $llmDir | Out-Null
        $part = "$llmPath.part"
        curl.exe -L --fail --retry 5 --retry-all-errors -C - -o $part $llmUrl
        if ($LASTEXITCODE -ne 0) { throw 'downloading the model failed (re-run to resume)' }
        if ((Get-FileHash $part -Algorithm SHA256).Hash -ne $llmSha) { Remove-Item $part -Force; throw 'the model does not match its checksum' }
        Move-Item $part $llmPath -Force
        curl.exe -L --fail -s -o (Join-Path $llmDir 'LICENSE') 'https://huggingface.co/Qwen/Qwen3.5-2B/raw/main/LICENSE'
    }
    $visionPath = Join-Path $llmDir $visionFile
    if (-not (Test-Path $visionPath)) {
        Write-Host 'Downloading the image reader for voice control (about 670 MB)...'
        $part = "$visionPath.part"
        curl.exe -L --fail --retry 5 --retry-all-errors -C - -o $part $visionUrl
        if ($LASTEXITCODE -ne 0) { throw 'downloading the image reader failed (re-run to resume)' }
        if ((Get-FileHash $part -Algorithm SHA256).Hash -ne $visionSha) { Remove-Item $part -Force; throw 'the image reader does not match its checksum' }
        Move-Item $part $visionPath -Force
    }
}
catch {
    Write-Host "Natural speech is not installed: $($_.Exception.Message). Summaries are read as written; re-run to try again." -ForegroundColor Yellow
}

# Claude hooks for every session and agent (re-points any older wback.exe entries to this one).
if (-not $NoHooks) {
    & (Join-Path $dest 'wback.exe') install
    if ($LASTEXITCODE -ne 0) { throw "Adding the Claude hooks failed." }
}

# Catch-up skill ("catch me up" in Claude)
$skills = Join-Path $env:USERPROFILE '.claude\skills'
New-Item -ItemType Directory -Force $skills | Out-Null
Copy-Item (Join-Path $repo 'skills\catch-up') $skills -Recurse -Force

# Start Menu shortcut
$lnk = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Wispr Slop.lnk'
$shell = New-Object -ComObject WScript.Shell
$sc = $shell.CreateShortcut($lnk)
$sc.TargetPath = Join-Path $dest 'WisprSlop.exe'
$sc.WorkingDirectory = $dest
$sc.Description = 'Hold Ctrl + Space to dictate anywhere'
$sc.Save()

# Start with Windows (same entry the tray menu's "Start with Windows" toggle writes).
Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'WisprSlop' -Value ('"' + (Join-Path $dest 'WisprSlop.exe') + '"')

# Put wslop on the user PATH (takes effect in new terminals).
$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
if (-not (($userPath -split ';') -contains $dest)) {
    [Environment]::SetEnvironmentVariable('Path', ($userPath.TrimEnd(';') + ';' + $dest), 'User')
    Write-Host "Added $dest to your user PATH (open a new terminal to use 'wslop')."
}

# Talk-back used to be a separate app, Wispr Back. Remove it; this app does its job now.
Get-Process WisprBack -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'WisprBack' -ErrorAction SilentlyContinue
Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'Wispr Back.lnk') -Force -ErrorAction SilentlyContinue
$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
if ($userPath) {
    $kept = @($userPath -split ';' | Where-Object { $_.TrimEnd('\') -ne $oldDir })
    if ($kept.Count -ne @($userPath -split ';').Count) {
        [Environment]::SetEnvironmentVariable('Path', ($kept -join ';'), 'User')
    }
}
if (Test-Path $oldDir) {
    # Only once Claude's hooks no longer run the old wback.exe.
    $claudeSettings = Join-Path $env:USERPROFILE '.claude\settings.json'
    if ((Test-Path $claudeSettings) -and ((Get-Content $claudeSettings -Raw) -match 'Programs[\\/]+WisprBack[\\/]+wback\.exe')) {
        Write-Host "Kept $oldDir because Claude's hooks still use it. Run 'wback install', then delete that folder." -ForegroundColor Yellow
    } else {
        Start-Sleep -Milliseconds 500
        try { Remove-Item $oldDir -Recurse -Force; Write-Host "Removed the old Wispr Back app ($oldDir)." }
        catch { Write-Host "Could not delete $oldDir yet ($($_.Exception.Message)). Delete it later." -ForegroundColor Yellow }
    }
}

Write-Host "Installed. Hold Ctrl + Space to dictate; double-tap for hands-free; Esc cancels."
Write-Host "Claude's replies are read aloud:"
Write-Host "  Ctrl+Alt+Esc stop   Ctrl+Alt+R repeat   Ctrl+Alt+J status of all sessions"
Write-Host "  Ctrl+Alt+M mute     Ctrl+Alt+S read selected text"
Write-Host '  In Claude, say "catch me up" (or /catch-up) for a spoken briefing.'
if ($NoHooks) { Write-Host "Claude's hooks were left as they are; add them with: wback install" }
if (-not $NoLaunch) { Start-Process (Join-Path $dest 'WisprSlop.exe') }
