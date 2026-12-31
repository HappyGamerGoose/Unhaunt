# Runs a release build in preview through a Smart scan and the Apps page, and prints the memory it uses. Never presses Clean.
param([string]$Exe = "$PSScriptRoot\..\.tools\publish\Unhaunt.exe", [string]$Name = 'memory')
$data = "$env:TEMP\cleaner-tests\$Name"
$app = Start-Process $Exe -ArgumentList '--preview', '--data', $data -PassThru
function Show([string]$when) { Start-Sleep 3; $app.Refresh()
  # The number Task Manager shows is the private working set.
  $own = (Get-CimInstance Win32_PerfFormattedData_PerfProc_Process -Filter "IDProcess=$($app.Id)").WorkingSetPrivate
  "{0,-14} Task Manager {1,4:n0} MB, with shared Windows libraries {2,4:n0} MB" -f $when, ($own/1MB), ($app.WorkingSet64/1MB) }
try {
  & "$PSScriptRoot\ui.ps1" -Id $app.Id -Do 'until:free$'; Show 'start'
  $w = [Diagnostics.Stopwatch]::StartNew()
  & "$PSScriptRoot\ui.ps1" -Id $app.Id -Do 'press:Scan my PC; until:can go$|worth cleaning|Nothing is ticked'
  "scan took $([int]$w.Elapsed.TotalSeconds) s"; Show 'after scan'
  & "$PSScriptRoot\ui.ps1" -Id $app.Id -Do 'press:Apps; wait:3'; Show 'apps'
} finally { if (-not $app.HasExited) { Stop-Process -Id $app.Id } }
