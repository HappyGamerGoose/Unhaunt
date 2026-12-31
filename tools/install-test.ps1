# Milestone 3: "Uninstall leaves nothing it created."
# Installs Unhaunt for this user, runs a scan in preview, runs Setup a second time, uninstalls, and compares the places
# the app or Velopack may write to, before and after. It looks at nothing else, and it never presses Clean.
# It refuses to start when Unhaunt is already installed, so it can never take away the owner's own copy.
# Run it in a normal terminal, not inside a packaged app: those see a private copy of the registry and AppData.
param([string]$Setup = "$PSScriptRoot\..\.tools\releases\HappyGamerGoose.Unhaunt-win-Setup.exe", [switch]$WithTraces)
$ErrorActionPreference = 'Stop'
$id = 'HappyGamerGoose.Unhaunt'
$root = "$env:LOCALAPPDATA\$id"
$log = "$PSScriptRoot\..\.tools\install-test.txt"
Set-Content $log "started $(Get-Date -Format s)" -Encoding utf8
function Say([string]$t) { Write-Host $t; Add-Content $log $t -Encoding utf8 }

function Get-Places {
  $p = [ordered]@{}
  foreach ($f in @(Get-ChildItem $env:LOCALAPPDATA -Force -Directory | Where-Object Name -match 'HappyGamerGoose|Unhaunt|velopack')) { $p["folder $($f.FullName)"] = 'there' }
  # Velopack's log folder is shared by every app that uses it, so its files count one by one.
  foreach ($f in @(Get-ChildItem "$env:LOCALAPPDATA\velopack" -Force -ErrorAction SilentlyContinue)) { $p["log $($f.Name)"] = 'there' }
  foreach ($d in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('Startup'))) {
    foreach ($f in @(Get-ChildItem $d -Recurse -Filter *.lnk -ErrorAction SilentlyContinue | Where-Object Name -match 'Unhaunt')) { $p["shortcut $($f.FullName)"] = 'there' }
  }
  foreach ($f in @(Get-ChildItem $env:TEMP -Force -ErrorAction SilentlyContinue | Where-Object Name -match 'velopack|Unhaunt')) { $p["temp $($f.FullName)"] = 'there' }
  $cu = [Microsoft.Win32.Registry]::CurrentUser
  $k = $cu.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Uninstall'); foreach ($n in $k.GetSubKeyNames() | Where-Object { $_ -match 'Unhaunt' }) { $p["uninstall entry $n"] = 'there' }
  $k = $cu.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run'); if ($k -and $k.GetValue('Unhaunt')) { $p['start with Windows'] = $k.GetValue('Unhaunt') }
  $k = $cu.OpenSubKey('Software\Classes\*\shell\Unhaunt'); if ($k) { $p['right-click item'] = 'there' }
  $k = $cu.OpenSubKey('Control Panel\NotifyIconSettings'); if ($k) { foreach ($n in $k.GetSubKeyNames()) { $e = $k.OpenSubKey($n); if ($e -and "$($e.GetValue('ExecutablePath'))" -like "$root*") { $p["icon record $n"] = 'there' } } }
  if ((& "$env:SystemRoot\System32\cmdkey.exe" /list) -match 'Unhaunt model key') { $p['API key'] = 'there' }
  $p
}
function Show($p) { foreach ($k in $p.Keys) { Say "    $k" } }

try {
  if (Test-Path $root) { throw "Unhaunt is already installed. This test does not touch it." }
  # The first version of this test left this log behind. It belongs to this app alone.
  Remove-Item "$env:LOCALAPPDATA\velopack\velopack_$id.log" -ErrorAction SilentlyContinue
  $before = Get-Places
  Say 'before'; Show $before

  $w = [Diagnostics.Stopwatch]::StartNew()
  $s = Start-Process $Setup -ArgumentList '--silent' -PassThru -Wait
  Say "setup exit $($s.ExitCode) after $([int]$w.Elapsed.TotalSeconds) s"
  Get-Process Unhaunt -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$root*" } | ForEach-Object { Say "setup started the app, process $($_.Id)"; Stop-Process -Id $_.Id; Start-Sleep 1 }
  Show (Get-Places)

  $app = Start-Process "$root\current\Unhaunt.exe" -ArgumentList '--preview' -PassThru
  $steps = 'until:free$; press:Quick; press:Scan my PC; until:can go$|worth cleaning'
  if ($WithTraces) { $steps += '; press:Settings; wait:0.5; press:AI model; wait:0.8; type:Address of the model=http://localhost:9/v1; type:API key=made-up-test-key; type:Model name=made-up; press:Save and test; wait:4; press:Autopilot; wait:1' }
  & "$PSScriptRoot\ui.ps1" -Id $app.Id -Do $steps
  Say 'scan done'
  & "$PSScriptRoot\ui.ps1" -Id $app.Id -Do 'close'
  if (-not $app.WaitForExit(8000)) { Stop-Process -Id $app.Id; Say 'the app was still running and was stopped'; Start-Sleep 1 }
  Show (Get-Places)
  Say "data: $((Get-ChildItem "$root\data" -Name) -join ', ')"

  # A second Setup, as after a repair: history must survive it.
  Set-Content "$root\data\marker.txt" 'mine'
  $s = Start-Process $Setup -ArgumentList '--silent' -PassThru -Wait
  Get-Process Unhaunt -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$root*" } | ForEach-Object { Stop-Process -Id $_.Id; Start-Sleep 1 }
  Say "second setup exit $($s.ExitCode), data kept: $((Test-Path "$root\data\marker.txt") -and (Test-Path "$root\data\unhaunt.db"))"

  if ($WithTraces) {
    # As after the next start of Windows: autopilot runs beside the clock while the app is uninstalled.
    $app = Start-Process "$root\current\Unhaunt.exe" -ArgumentList '--tray', '--preview' -PassThru; Start-Sleep 6; $app.Refresh()
    Say "beside the clock: running $(-not $app.HasExited), window $($app.MainWindowHandle), $([int]($app.PrivateMemorySize64/1MB)) MB"
    Show (Get-Places)
  }
  $u = Start-Process "$root\Update.exe" -ArgumentList '--uninstall', '--silent' -PassThru -Wait
  Say "uninstall exit $($u.ExitCode)"
  for ($i = 0; $i -lt 40 -and (Test-Path $root); $i++) { Start-Sleep -Milliseconds 500 }
  $after = Get-Places
  Say 'after'; Show $after
  $new = @($after.Keys | Where-Object { -not $before.Contains($_) })
  if ($new.Count -eq 0) { Say 'PASSED: nothing it created is left' } else { Say "FAILED: left behind: $($new -join '; ')" }
} catch { Say "STOPPED: $_" }
Say 'finished'
