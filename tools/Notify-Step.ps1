param(
    [Parameter(Mandatory = $true)]
    [string]$Step
)

# Console.Beep often hits a missing PC speaker and is silent.
# Play a real Windows wav through the default audio device instead.
$wav = Join-Path $env:WINDIR 'Media\notify.wav'
if (-not (Test-Path -LiteralPath $wav)) {
    $wav = Join-Path $env:WINDIR 'Media\ding.wav'
}
if (-not (Test-Path -LiteralPath $wav)) {
    $wav = Join-Path $env:WINDIR 'Media\Windows Notify.wav'
}

if (Test-Path -LiteralPath $wav) {
    $player = New-Object System.Media.SoundPlayer $wav
    $player.PlaySync()
} else {
    [System.Media.SystemSounds]::Asterisk.Play()
    Start-Sleep -Milliseconds 600
}

Write-Host "NOTIFY: $Step"
