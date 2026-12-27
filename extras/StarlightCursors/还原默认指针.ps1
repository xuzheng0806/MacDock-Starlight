# 一键还原 Windows 默认鼠标指针
$reg = "HKCU:\Control Panel\Cursors"
$names = @("Arrow","Help","AppStarting","Wait","Crosshair","IBeam","NWPen","No","SizeNS","SizeWE","SizeNWSE","SizeNESW","SizeAll","UpArrow","Hand")
foreach ($n in $names) {
  Set-ItemProperty -Path $reg -Name $n -Value ""
}
Set-ItemProperty -Path $reg -Name "(Default)" -Value ""
Set-ItemProperty -Path $reg -Name "Scheme Source" -Value 0

Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class CursorRefresh2 {
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
}
"@
[CursorRefresh2]::SystemParametersInfo(0x0057, 0, [IntPtr]::Zero, 3) | Out-Null
Write-Host "Restored Windows default cursors!"
