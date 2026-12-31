# Looks at and drives the Unhaunt window for tests, through the same interface screen readers use.
# Usage: ui.ps1 -Id <process id> [-Do "press:Scan my PC; wait:5; tree; shot:C:\...\x.png"]
# It never presses Clean: that is the owner's button.
param([int]$Id, [string]$Do)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class Win {
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out R r);
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
  public struct R { public int L, T, Rt, B; }
}
'@
[void][Win]::SetProcessDpiAwarenessContext([IntPtr](-4))
$A = [System.Windows.Automation.AutomationElement]; $all = [System.Windows.Automation.TreeScope]::Descendants
for ($i = 0; $i -lt 40; $i++) { $p = Get-Process -Id $Id; $p.Refresh(); if ($p.MainWindowHandle -ne 0) { break }; Start-Sleep -Milliseconds 250 }
$h = $p.MainWindowHandle
if ($h -eq 0) { throw 'No window' }
$w = $A::FromHandle($h)
function Find-Named([string]$name) {
  $c = New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $name)
  $found = @($w.FindAll($all, $c) | Where-Object { $_.Current.ControlType.ProgrammaticName -ne 'ControlType.Text' })
  if ($found.Count -eq 0) { throw "Not on the screen: $name" }
  foreach ($f in $found) { if ($f.GetSupportedPatterns() | Where-Object { $_.ProgrammaticName -match '^(Invoke|SelectionItem|Toggle|ExpandCollapse|Value)Pattern' }) { return $f } }
  # A settings row carries the name, and the part that opens it is inside.
  $c = New-Object System.Windows.Automation.PropertyCondition($A::IsExpandCollapsePatternAvailableProperty, $true)
  $inner = $found[0].FindFirst($all, $c); if ($inner) { $inner } else { $found[0] }
}
function Get-Pattern($e, $kind) { $p = $null; if ($e.TryGetCurrentPattern($kind::Pattern, [ref]$p)) { $p } }
foreach ($step in ($Do -split "\s*;\s*")) {
  $verb, $what = $step -split ':', 2
  switch ($verb) {
    'press' {
      if ($what -match '^\s*Clean\b(?!$)|^\s*Empty') { throw "Refused: $what" }
      $e = Find-Named $what
      if ($x = Get-Pattern $e ([System.Windows.Automation.InvokePattern])) { $x.Invoke() }
      elseif ($x = Get-Pattern $e ([System.Windows.Automation.SelectionItemPattern])) { $x.Select() }
      elseif ($x = Get-Pattern $e ([System.Windows.Automation.TogglePattern])) { $x.Toggle() }
      elseif ($x = Get-Pattern $e ([System.Windows.Automation.ExpandCollapsePattern])) { if ($x.Current.ExpandCollapseState -eq 'Collapsed') { $x.Expand() } else { $x.Collapse() } }
      else { throw "Cannot be pressed: $what" }
      Start-Sleep -Milliseconds 500
    }
    'type' { $n, $t = $what -split '=', 2; (Get-Pattern (Find-Named $n) ([System.Windows.Automation.ValuePattern])).SetValue($t); Start-Sleep -Milliseconds 200 }
    'wait' { Start-Sleep -Milliseconds ([int]([double]$what * 1000)) }
    'until' { $ok = $false; for ($i = 0; $i -lt 240 -and -not $ok; $i++) { $ok = @($w.FindAll($all, [System.Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.Name -match $what }).Count -gt 0; if (-not $ok) { Start-Sleep -Milliseconds 250 } }; if (-not $ok) { throw "Never appeared: $what" } }
    'tree' { $w.FindAll($all, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $c = $_.Current; if ($c.Name) { '{0,-12} {1}{2}' -f $c.ControlType.ProgrammaticName.Substring(12), $(if ($c.IsEnabled) { '' } else { '(off) ' }), $c.Name } } }
    'shot' {
      $r = New-Object Win+R; [void][Win]::GetWindowRect($h, [ref]$r)
      $b = New-Object System.Drawing.Bitmap ($r.Rt - $r.L), ($r.B - $r.T); $g = [System.Drawing.Graphics]::FromImage($b); $dc = $g.GetHdc()
      [void][Win]::PrintWindow($h, $dc, 2); $g.ReleaseHdc($dc); $g.Dispose(); $b.Save($what); $b.Dispose()
    }
    'nameless' { $w.FindAll($all, [System.Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.IsKeyboardFocusable -and -not $_.Current.Name } | ForEach-Object { 'NAMELESS ' + $_.Current.ControlType.ProgrammaticName + ' ' + $_.Current.AutomationId } }
    'close' { (Get-Pattern $w ([System.Windows.Automation.WindowPattern])).Close() }
    default { throw "Unknown step: $step" }
  }
}
