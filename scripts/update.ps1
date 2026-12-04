# Updates TwitchMiner.exe in this folder to the newest build of the same kind:
# a numbered release stays on numbered releases, a "latest" build takes the newest "latest".
# config.json, the token and the history (data\) are not touched.
# Start it with update.cmd (it bypasses the PowerShell script policy for this one script).
$ErrorActionPreference = 'Stop'
$repo = 'sanioooook/twitch-miner'
$dir = $PSScriptRoot
$exe = Join-Path $dir 'TwitchMiner.exe'
$asset = 'TwitchMiner-win-x64.zip'

# "1.2.3+commit" or "0.0.0-dev.45+commit"; builds older than --version would start mining instead,
# so give it a few seconds and treat silence as an old "latest" build
function Get-MinerVersion([string]$path) {
    $info = [Diagnostics.ProcessStartInfo]::new($path, '--version')
    $info.RedirectStandardOutput = $true
    $info.UseShellExecute = $false
    $process = [Diagnostics.Process]::Start($info)
    if (-not $process.WaitForExit(5000)) {
        $process.Kill()
        return '0.0.0-dev.0'
    }
    return $process.StandardOutput.ReadToEnd().Trim()
}

if (-not (Test-Path $exe)) { throw "TwitchMiner.exe is not next to this script ($dir)." }

$running = Get-Process -Name TwitchMiner -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }
if ($running) {
    Write-Host 'The miner is running. Stop it first (Ctrl+C in its window), then run the update again.' -ForegroundColor Yellow
    exit 1
}

$current = Get-MinerVersion $exe
$url = if ($current -like '*-dev.*') {
    "https://github.com/$repo/releases/download/latest/$asset"
} else {
    "https://github.com/$repo/releases/latest/download/$asset"
}

$temp = Join-Path ([IO.Path]::GetTempPath()) ("twitchminer-update-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
try {
    Write-Host "Downloading $url"
    Invoke-WebRequest -Uri $url -OutFile (Join-Path $temp $asset) -UseBasicParsing
    Expand-Archive -Path (Join-Path $temp $asset) -DestinationPath $temp
    $new = Get-ChildItem -Path $temp -Recurse -Filter TwitchMiner.exe | Select-Object -First 1
    if (-not $new) { throw 'The download has no TwitchMiner.exe.' }
    $newVersion = Get-MinerVersion $new.FullName
    if ($newVersion -eq $current) {
        Write-Host "Already up to date ($($current.Split('+')[0]))." -ForegroundColor Green
        exit 0
    }
    # The exe, README, config.example.json and these scripts; config.json and data\ stay as they are
    Get-ChildItem -Path $new.DirectoryName -File | Copy-Item -Destination $dir -Force
    Write-Host "Updated $($current.Split('+')[0]) -> $($newVersion.Split('+')[0]). Start the miner again." -ForegroundColor Green
} finally {
    Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue
}
