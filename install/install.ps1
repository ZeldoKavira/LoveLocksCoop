# Love Locks Co-op installer (Windows).
#
#   Install / repair:  irm https://raw.githubusercontent.com/ZeldoKavira/LoveLocksCoop/main/install/install.ps1 | iex
#   Uninstall:         & ([scriptblock]::Create((irm https://raw.githubusercontent.com/ZeldoKavira/LoveLocksCoop/main/install/install.ps1))) -Uninstall
#
# Finds the game through Steam, downloads the latest release (loader + co-op mod) into the game folder and registers
# the loader with the game. The mod keeps itself up to date from inside the game.
# A game update from Steam resets the registration: just run this again afterwards.
param([switch]$Uninstall, [switch]$RegisterOnly, [string]$GameDir, [string]$ZipPath)

$ErrorActionPreference = 'Stop'
$AppId = 5288650
$Repo = 'ZeldoKavira/LoveLocksCoop'
$ZipUrl = "https://github.com/$Repo/releases/latest/download/LoveLocksCoop.zip"
$Exe = 'Love Locks.exe'

function Find-Game {
    $steam = (Get-ItemProperty -Path 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    if (-not $steam) { $steam = 'C:\Program Files (x86)\Steam' }
    $libraries = @($steam)
    $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
    if (Test-Path $vdf) {
        foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) { $libraries += $m.Groups[1].Value -replace '\\', '\' }
    }
    foreach ($lib in $libraries | Select-Object -Unique) {
        $acf = Join-Path $lib "steamapps\appmanifest_$AppId.acf"
        if (Test-Path $acf) {
            $dir = [regex]::Match((Get-Content $acf -Raw), '"installdir"\s+"([^"]+)"').Groups[1].Value
            $path = Join-Path $lib "steamapps\common\$dir"
            if (Test-Path (Join-Path $path $Exe)) { return $path }
        }
    }
    return $null
}

# Unity 7 (CoreCLR) loads every assembly listed in ScriptingAssemblies.json and calls the methods listed in
# RuntimeInitializeOnLoads.json; adding LLLoader to both is all the game needs to load the mod.
function Set-Registration([string]$dir, [bool]$add) {
    $data = Join-Path $dir 'Love Locks_Data'
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    $sa = Join-Path $data 'ScriptingAssemblies.json'
    $ri = Join-Path $data 'RuntimeInitializeOnLoads.json'
    foreach ($f in @($sa, $ri)) { if (-not (Test-Path $f)) { throw "Missing $f - is this the Love Locks folder?" } }

    $s = [System.IO.File]::ReadAllText($sa) | ConvertFrom-Json
    $names = [System.Collections.ArrayList]@($s.names)
    $types = [System.Collections.ArrayList]@($s.types)
    $idx = $names.IndexOf('LLLoader.dll')
    if ($idx -ge 0) { $names.RemoveAt($idx); $types.RemoveAt($idx) }
    if ($add) { [void]$names.Add('LLLoader.dll'); [void]$types.Add(16) }
    $s.names = $names.ToArray(); $s.types = $types.ToArray()
    [System.IO.File]::WriteAllText($sa, ($s | ConvertTo-Json -Depth 10 -Compress), $utf8)

    $r = [System.IO.File]::ReadAllText($ri) | ConvertFrom-Json
    $root = [System.Collections.ArrayList]@($r.root | Where-Object { $_.assemblyName -ne 'LLLoader' })
    if ($add) {
        [void]$root.Add([pscustomobject]@{ assemblyName = 'LLLoader'; nameSpace = 'LLLoader'; className = 'Entry'; methodName = 'Init'; loadTypes = 1; isUnityClass = $false })
    }
    $r.root = $root.ToArray()
    [System.IO.File]::WriteAllText($ri, ($r | ConvertTo-Json -Depth 10 -Compress), $utf8)
}

if (-not $GameDir) { $GameDir = Find-Game }
while (-not $GameDir -or -not (Test-Path (Join-Path $GameDir $Exe))) {
    $GameDir = Read-Host 'Could not find Love Locks. Paste the game folder (Steam > right-click the game > Manage > Browse local files)'
}

if ($RegisterOnly) {
    Set-Registration $GameDir $true
    Write-Host 'LLLoader registered.'
    return
}

Write-Host "Game folder: $GameDir"
while (Get-Process -Name 'Love Locks' -ErrorAction SilentlyContinue) {
    Read-Host 'Please close Love Locks, then press Enter'
}

if ($Uninstall) {
    Set-Registration $GameDir $false
    foreach ($item in 'Managed\LLLoader.dll', 'Managed\LLLoader.pdb', 'LoveLocksMod') {
        $p = Join-Path $GameDir $item
        if (Test-Path $p) { Remove-Item -Recurse -Force $p }
    }
    Write-Host 'Love Locks Co-op removed. Your saves were not touched.' -ForegroundColor Green
    return
}

if ($ZipPath) {
    $zip = $ZipPath # local package (testing)
} else {
    $zip = Join-Path $env:TEMP 'LoveLocksCoop.zip'
    Write-Host 'Downloading the latest Love Locks Co-op...'
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $ZipUrl -OutFile $zip -UseBasicParsing
}
Write-Host 'Installing...'
Expand-Archive -Path $zip -DestinationPath $GameDir -Force
if (-not $ZipPath) { Remove-Item $zip -Force }
Set-Registration $GameDir $true

Write-Host ''
Write-Host 'Love Locks Co-op is installed.' -ForegroundColor Green
Write-Host ' - Both players need it. Start the game from Steam as usual.'
Write-Host ' - One player clicks Play, the other joins through a Steam invite (or Join Game in the friends list).'
Write-Host '   The joining player plays in the host''s world: every lock either of you opens counts for both.'
Write-Host ' - The joining player''s own save is left alone while playing in the host''s world.'
Write-Host ' - Updates install themselves while the game runs.'
Write-Host ' - After Steam updates Love Locks, run this installer again (game updates reset the mod registration).'
