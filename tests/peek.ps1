param([string]$Log = 'F:\猫猫之家\MacDock\bin\Release\net8.0-windows\win-x64\logs\host.log', [int]$Tail = 40)
if (Test-Path $Log) {
    $fs = [System.IO.File]::Open($Log, 'Open', 'Read', 'ReadWrite')
    try {
        $sr = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8)
        $text = $sr.ReadToEnd()
        $lines = $text -split "`r?`n"
        $lines | Select-Object -Last $Tail
    } finally { $fs.Dispose() }
} else {
    "no log at $Log"
}
