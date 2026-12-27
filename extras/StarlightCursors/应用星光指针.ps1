# 一键应用「星光猫猫 · Starlight Crystal」4K 指针方案
$dir = "F:\猫猫之家\StarlightCursors"
$reg = "HKCU:\Control Panel\Cursors"
$map = [ordered]@{
  "Arrow"       = "$dir\Starlight_Arrow.cur"
  "Help"        = "$dir\Starlight_Help.cur"
  "AppStarting" = "$dir\Starlight_AppStarting.ani"
  "Wait"        = "$dir\Starlight_Wait.ani"
  "Crosshair"   = "$dir\Starlight_Cross.cur"
  "IBeam"       = "$dir\Starlight_IBeam.cur"
  "NWPen"       = "$dir\Starlight_Pen.cur"
  "No"          = "$dir\Starlight_No.cur"
  "SizeNS"      = "$dir\Starlight_SizeNS.cur"
  "SizeWE"      = "$dir\Starlight_SizeWE.cur"
  "SizeNWSE"    = "$dir\Starlight_SizeNWSE.cur"
  "SizeNESW"    = "$dir\Starlight_SizeNESW.cur"
  "SizeAll"     = "$dir\Starlight_SizeAll.cur"
  "UpArrow"     = "$dir\Starlight_UpArrow.cur"
  "Hand"        = "$dir\Starlight_Hand.cur"
}

foreach ($kv in $map.GetEnumerator()) {
  Set-ItemProperty -Path $reg -Name $kv.Key -Value $kv.Value
}
Set-ItemProperty -Path $reg -Name "(Default)" -Value "Starlight Crystal"
Set-ItemProperty -Path $reg -Name "Scheme Source" -Value 1

$schemesReg = "$reg\Schemes"
if (-not (Test-Path $schemesReg)) { New-Item -Path $schemesReg -Force | Out-Null }
$schemeVal = ($map.Values -join ",")
Set-ItemProperty -Path $schemesReg -Name "Starlight Crystal" -Value $schemeVal

Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class CursorRefresh {
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
}
"@
[CursorRefresh]::SystemParametersInfo(0x0057, 0, [IntPtr]::Zero, 3) | Out-Null
Write-Host "Starlight Crystal cursors applied!"
