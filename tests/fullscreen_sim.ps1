# 全屏模拟窗口：在屏幕上放一个无边框、覆盖整个主屏的 TopMost 普通窗口，持续指定秒数后自动关闭。
# 用法：powershell -NoProfile -ExecutionPolicy Bypass -File tests\fullscreen_sim.ps1 -Seconds 6
param([int]$Seconds = 6, [string]$Title = 'MacDockFullscreenSim')
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$f = New-Object System.Windows.Forms.Form
$f.Text = $Title
$f.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::None
$f.StartPosition = [System.Windows.Forms.FormStartPosition]::Manual
$f.Bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$f.TopMost = $true
$f.ShowInTaskbar = $false
$f.BackColor = [System.Drawing.Color]::FromArgb(24, 26, 40)
$f.Add_Paint({ param($s, $e); $e.Graphics.Clear($s.BackColor); $br = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(230,230,240)); $font = New-Object System.Drawing.Font('Segoe UI', 28); $e.Graphics.DrawString('Fullscreen Simulation', $font, $br, 80, 80); $br.Dispose(); $font.Dispose() })
$t = New-Object System.Windows.Forms.Timer; $t.Interval = $Seconds * 1000
$t.Add_Tick({ $t.Stop(); $f.Close() })
$f.Add_Shown({ $t.Start() })
[System.Windows.Forms.Application]::Run($f)
