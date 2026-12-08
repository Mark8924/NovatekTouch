# Each reader owns its cursor. Ignore the initial snapshot (it may be stale).
function Read-PenTelemetry($cursor) {
    $sample = [Microsoft.Win32.Registry]::GetValue(
        'HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\QcomAudio\PenTelemetry', 'SampleV1', $null)
    if ($sample -is [byte[]] -and $sample.Length -eq 40) {
        $stamp = [BitConverter]::ToUInt64($sample, 0)
        $previous = $cursor.Stamp
        $cursor.Stamp = $stamp
        if ($null -eq $previous -or $stamp -eq $previous) { return }
        $values = for ($i = 8; $i -lt 40; $i += 4) { [BitConverter]::ToUInt32($sample, $i) }
        return ('[PEN] valid={0} iout={1} vout={2} soc={3} hall3={4} hall4={5} ss={6} err={7}' -f $values)
    }

    # QcomAudio 2.3.3.1 supplies these fields through the diagnostics log.
    try {
        $file = [IO.File]::Open((Join-Path $env:PUBLIC 'qcom_audio.log'), 'Open', 'Read',
            ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
        try {
            if ($null -eq $cursor.Offset) { $cursor.Offset = $file.Length }
            if ($file.Length -lt $cursor.Offset) { $cursor.Offset = 0L; $cursor.Partial = '' }
            $file.Position = $cursor.Offset
            $chunk = [IO.StreamReader]::new($file).ReadToEnd()
            $cursor.Offset = $file.Position
        } finally { $file.Dispose() }
        if ($chunk) {
            $lines = ($cursor.Partial + $chunk) -split "`n"
            $cursor.Partial = $lines[-1]
            for ($i = 0; $i -lt $lines.Count - 1; ++$i) { $lines[$i] }
        }
    } catch [IO.IOException] { Write-Verbose $_ }
}
