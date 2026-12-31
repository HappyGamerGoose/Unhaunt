# Tries to make the single-file helper load a stranger's code: real Windows libraries and .NET settings files beside it,
# start-up hooks and profilers. Started by "tools/helper.sh test". Works only inside the test folder and never asks for
# administrator rights: the "safe place" is a folder in there.
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot '..\.tools\helper\Unhaunt.Helper.exe'
$area = Join-Path ([IO.Path]::GetTempPath()) "cleaner-tests\helper-$PID"
$app = Join-Path $area 'app'
$place = Join-Path $area 'safe\Unhaunt helper'
New-Item -ItemType Directory $app -Force | Out-Null
Copy-Item -LiteralPath $exe $app
$program = Join-Path $app 'Unhaunt.Helper.exe'
$copy = Join-Path $place 'Unhaunt.Helper.exe'
$sha = (Get-FileHash -Algorithm SHA256 -LiteralPath $program).Hash
$system = "$env:windir\System32"

# Real libraries, so that one which is taken from the app's folder shows up as loaded from there. Junk would be skipped quietly.
foreach ($n in 'bcrypt', 'ucrtbase', 'wintrust', 'crypt32', 'bcryptprimitives', 'cryptbase', 'cryptsp', 'rsaenh', 'msasn1', 'gpapi', 'version', 'userenv', 'profapi', 'ntmarta') {
    Copy-Item -LiteralPath "$system\$n.dll" $app
}
$trapName = 'unhaunt-spy-' + [guid]::NewGuid().ToString('N') + '.dll'
$settings = Join-Path $app 'Unhaunt.Helper.runtimeconfig.dev.json'

# The command the app gives Windows' command processor (Elevation.cs), without the administrator rights.
function Get-Command-Line([string] $line, [hashtable] $variables) {
    $sets = (($variables.Keys | ForEach-Object { "set `"$_=`"&" }) -join '') + "set `"Path=$system;$env:windir;$system\Wbem`"&set `"DOTNET_EnableDiagnostics=0`"&"
    $sum = "$copy.sum"
    '/d /e:on /v:off /s /c "' + $sets + "(if not exist `"$place\`" mkdir `"$place`")&copy /b /y `"$program`" `"$copy`">nul&&`"$system\certutil.exe`" -hashfile `"$copy`" SHA256>`"$sum`"&&`"$system\findstr.exe`" /i /x /c:`"$sha`" `"$sum`">nul&&`"$copy`" $line&del /f /q `"$copy`" `"$sum`" 2>nul&rmdir `"$place`" 2>nul`""
}

# Starts it, lets it connect, and holds it there while it waits for its answer to be read.
function Test-Helper([string] $what, [hashtable] $variables, [switch] $asTheApp) {
    $name = 'unhaunt-' + [guid]::NewGuid().ToString('N')
    $pipe = New-Object IO.Pipes.NamedPipeServerStream $name, 'InOut', 1, 'Byte', 'Asynchronous', 16, 16
    $trap = New-Object IO.Pipes.NamedPipeServerStream $trapName, 'InOut', 1, 'Byte', 'Asynchronous'
    $tried = $trap.BeginWaitForConnection($null, $null)
    $where = if ($asTheApp) { $copy } else { $program }
    $i = if ($asTheApp) { New-Object Diagnostics.ProcessStartInfo "$system\cmd.exe", (Get-Command-Line $name $variables) } else { New-Object Diagnostics.ProcessStartInfo $program, $name }
    $i.UseShellExecute = $false; $i.CreateNoWindow = $true; $i.WorkingDirectory = $system
    foreach ($k in $variables.Keys) { $i.EnvironmentVariables[$k] = $variables[$k] }
    $first = [Diagnostics.Process]::Start($i); $null = $first.Handle
    $connected = $pipe.WaitForConnectionAsync().Wait(10000)
    Start-Sleep -Milliseconds 1500
    $p = if ($asTheApp) { Get-Process -Name 'Unhaunt.Helper' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $copy } | Select-Object -First 1 } else { $first }
    $modules = @(); if ($p -and -not $p.HasExited) { $p.Refresh(); $modules = @($p.Modules | ForEach-Object FileName) }
    $strange = @($modules | Where-Object { $_ -notlike "$env:windir\*" -and $_ -ne $where })
    $waited = -not $first.HasExited
    $pipe.Dispose()
    if (-not $first.WaitForExit(20000)) { $first.Kill() }
    [pscustomobject]@{ What = $what; Connected = $connected; Modules = $modules.Count; Strange = @($strange | ForEach-Object { [IO.Path]::GetFileName($_) }); Trap = $tried.IsCompleted; Waited = $waited; Left = (Test-Path -LiteralPath $place) }
    $trap.Dispose()
}

# Where it lies beside the app both doors are open, which shows that the planted files are live ones.
$direct = Test-Helper 'beside the app' @{}
if ($direct.Strange.Count) { "As expected: started beside the app it takes libraries from there: $($direct.Strange -join ' ')" }
else { 'FAILED: the planted libraries do nothing, so the lines below prove nothing' }
[IO.File]::WriteAllText($settings, '{"runtimeOptions":{"configProperties":{"System.GC.Path":"\\\\.\\pipe\\' + $trapName + '"}}}')
$direct = Test-Helper 'beside the app, with a settings file' @{}
if ($direct.Trap) { 'As expected: started beside the app it loads what a settings file there names' }
else { 'FAILED: the planted settings file does nothing, so the lines below prove nothing' }

foreach ($case in @(
    @{ What = 'Libraries and a settings file beside the program'; Variables = @{} },
    @{ What = 'A start-up hook in the variables'; Variables = @{ DOTNET_STARTUP_HOOKS = (Join-Path $area 'hook.dll') } },
    @{ What = 'A profiler in the variables'; Variables = @{ CORECLR_ENABLE_PROFILING = '1'; CORECLR_PROFILER = '{cf0d821e-299b-5307-a3d8-b283c03916dd}'; CORECLR_PROFILER_PATH = "\\.\pipe\$trapName" } })) {
    $r = Test-Helper $case.What $case.Variables -asTheApp
    $ok = $r.Connected -and $r.Modules -gt 0 -and $r.Strange.Count -eq 0 -and -not $r.Trap -and $r.Waited -and -not $r.Left
    "{0}: {1}. Ran: {2}. Strange libraries: {3}. Trap touched: {4}. Waited for it: {5}. Copy left behind: {6}" -f $(if ($ok) { 'PASSED' } else { 'FAILED' }), $r.What, ($r.Modules -gt 0), $(if ($r.Strange.Count) { $r.Strange -join ', ' } else { 'none' }), $r.Trap, $r.Waited, $r.Left
}

Get-ChildItem -LiteralPath $area -File -Recurse | ForEach-Object { $_.IsReadOnly = $false; [IO.File]::Delete($_.FullName) }
foreach ($d in $place, (Split-Path $place), $app, $area) { if (Test-Path -LiteralPath $d) { [IO.Directory]::Delete($d) } }
