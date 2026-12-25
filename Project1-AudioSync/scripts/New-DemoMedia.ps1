$ErrorActionPreference = 'Stop'
$output = Join-Path (Split-Path $PSScriptRoot) 'samples/generated'
[void][System.IO.Directory]::CreateDirectory($output)
function Invoke-DemoEncoder([string[]] $Arguments) {
    & ffmpeg -hide_banner -loglevel error -n @Arguments
    if ($LASTEXITCODE -ne 0) { throw "FFmpeg завершился с кодом $LASTEXITCODE" }
}
$master = Join-Path $output 'master.wav'
if (-not (Test-Path -LiteralPath $master)) {
    Invoke-DemoEncoder @('-f', 'lavfi', '-i', 'anoisesrc=r=48000:d=7:seed=42:color=pink', '-c:a', 'pcm_s16le', $master)
}
$clips = @(
    @{ Name = 'reference'; Start = '1.0'; Color = 'navy' },
    @{ Name = 'later'; Start = '1.5'; Color = 'teal' },
    @{ Name = 'earlier'; Start = '0.25'; Color = 'purple' }
)
foreach ($clip in $clips) {
    $target = Join-Path $output ($clip.Name + '.mp4')
    if (-not (Test-Path -LiteralPath $target)) {
        Invoke-DemoEncoder @('-f', 'lavfi', '-i', "color=c=$($clip.Color):s=320x180:r=25:d=4", '-ss', $clip.Start, '-i', $master, '-t', '4', '-c:v', 'libx264', '-c:a', 'aac', $target)
    }
    Write-Output $target
}
