#Requires -Version 7.4
[CmdletBinding()]
param([string]$Output = (Join-Path $PSScriptRoot '../artifacts/v22/workbench-demo.mp4'))

# 可选。仅编码带合成标记的 WPF 应用帧，不涉及桌面抓屏、外部模型或系统声音。
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$destination = [IO.Path]::GetFullPath($Output, $PWD.Path)
if ([IO.Path]::GetExtension($destination) -ne '.mp4' -or (Test-Path -LiteralPath $destination)) {
    throw '请提供尚不存在的 .mp4 输出路径。'
}
$encoder = Get-Command ffmpeg.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1 -ExpandProperty Source
$reader = Join-Path (Split-Path -Parent $encoder) 'ffprobe.exe'
if (!(Test-Path -LiteralPath $reader)) { throw 'ffmpeg 同目录需要 ffprobe。' }
$temporary = [IO.Directory]::CreateTempSubdirectory('AIGeekClip-')
$previous = $env:AIGEEKTUNER_DATA_DIR
try {
    $env:AIGEEKTUNER_DATA_DIR = $temporary.FullName
    $frames = Join-Path $temporary.FullName 'captures'
    $draft = Join-Path $temporary.FullName 'output.mp4'
    $project = Join-Path $root 'AIGeekTuner.Lab'
    dotnet build $project -c Release -v:q | Out-Host
    $capture = dotnet run --project $project --no-build -c Release -- clip $frames | ConvertFrom-Json
    & $encoder -v error -nostdin -n -f concat -safe 1 -i (Join-Path $frames time.ffconcat) `
        -vf 'fps=25,format=yuv420p' -an -c:v libx264 -crf 16 -threads 2 -preset veryfast -movflags +faststart $draft
    $video = & $reader -v error -show_entries 'stream=codec_name,width,height,duration:format=size' -of json $draft | ConvertFrom-Json
    if ($video.streams.Count -ne 1 -or $video.streams[0].codec_name -ne 'h264' -or
        $video.streams[0].width -ne $capture.width -or $video.streams[0].height -ne $capture.height -or
        [math]::Abs([double]$video.streams[0].duration - $capture.seconds) -gt 2) { throw '录屏音轨、画幅或时长校验失败。' }
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
    [IO.File]::Copy($draft, $destination, $false)
    [ordered]@{source=$capture; output=$video} | ConvertTo-Json -Depth 6
} finally {
    $env:AIGEEKTUNER_DATA_DIR = $previous
    if ($temporary.Parent.FullName -eq ([IO.DirectoryInfo][IO.Path]::GetTempPath()).FullName.TrimEnd('\') -and
        $temporary.Name.StartsWith('AIGeekClip-')) {
        Remove-Item -LiteralPath $temporary.FullName -Recurse -Force
    }
}
