# Launch a windowed Love Locks test instance without going through Steam's launcher.
#   launch.ps1 [-Inst 2] [-Width 960] [-Height 540]
param([string]$Inst = "", [int]$Width = 960, [int]$Height = 540, [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\Love Locks")
$env:SteamAppId = "5288650"; $env:SteamGameId = "5288650"
$log = Join-Path $env:USERPROFILE "AppData\LocalLow\Collision Games\Love Locks\Player-inst$(if ($Inst) { $Inst } else { '1' }).log"
$args = "-screen-fullscreen 0 -screen-width $Width -screen-height $Height -logFile `"$log`""
if ($Inst) { $args += " -llinst $Inst" }
$p = Start-Process -FilePath (Join-Path $GameDir "Love Locks.exe") -WorkingDirectory $GameDir -ArgumentList $args -PassThru
"started pid $($p.Id) (log $log)"
