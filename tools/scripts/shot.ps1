# Starts an app (helm.exe), waits, captures its window with PrintWindow and optionally measures idle CPU and memory.
# Example: powershell -File tools/scripts/shot.ps1 -Exe helm.exe -Arguments "--page processes" -Output shot.png -Idle 30
param([string]$Exe, [string]$Arguments = "", [string]$Output, [string]$Trace, [int]$Wait = 5, [int]$Idle = 10)
if ($Trace) { Remove-Item $Trace -ErrorAction SilentlyContinue; $env:HELM_STARTUP_TRACE = $Trace }
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class Win {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
}
"@
[Win]::SetProcessDPIAware() | Out-Null
if ($Arguments) { $p = Start-Process -FilePath $Exe -ArgumentList $Arguments -PassThru } else { $p = Start-Process -FilePath $Exe -PassThru }
Start-Sleep -Seconds $Wait
$p.Refresh()
"HasExited=$($p.HasExited) WS=$([math]::Round($p.WorkingSet64/1MB,1))MB Private=$([math]::Round($p.PrivateMemorySize64/1MB,1))MB CPU=$($p.TotalProcessorTime.TotalMilliseconds)ms"
if ($p.HasExited) { exit 1 }
[Win]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
Start-Sleep -Milliseconds 800
$r = New-Object Win+RECT
[Win]::GetWindowRect($p.MainWindowHandle, [ref]$r) | Out-Null
"Rect: $($r.Left),$($r.Top) $($r.Right-$r.Left)x$($r.Bottom-$r.Top)"
$bmp = New-Object System.Drawing.Bitmap ($r.Right - $r.Left), ($r.Bottom - $r.Top)
$g = [System.Drawing.Graphics]::FromImage($bmp)
# PrintWindow captures the window itself, even when another window covers it.
$hdc = $g.GetHdc()
[Win]::PrintWindow($p.MainWindowHandle, $hdc, 2) | Out-Null
$g.ReleaseHdc($hdc)
$bmp.Save($Output)
$g.Dispose(); $bmp.Dispose()
if ($Idle -gt 0) {
  $cpu1 = $p.TotalProcessorTime.TotalMilliseconds
  Start-Sleep -Seconds $Idle
  $p.Refresh()
  $cpu2 = $p.TotalProcessorTime.TotalMilliseconds
  "Idle CPU over $Idle s: $([math]::Round(($cpu2-$cpu1)/($Idle*1000)*100,2)) % of one core; WS=$([math]::Round($p.WorkingSet64/1MB,1))MB Private=$([math]::Round($p.PrivateMemorySize64/1MB,1))MB"
}
Stop-Process -Id $p.Id
if ($Trace) { Get-Content $Trace }
