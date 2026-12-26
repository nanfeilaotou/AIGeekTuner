#Requires -Version 7.4
[CmdletBinding()]
param([ValidateRange(1,6)][int]$Rounds = 3, [switch]$CapturePairs)

# 旧版只在临时目录里还原。保持原绘图代码，对齐单个输入点、测量器和图表大小。
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path $PSScriptRoot -Parent
$baseline = '515dd3a6c5d0745836ac47087d2401bc8dbfd751'
$scratch = [IO.Directory]::CreateTempSubdirectory('AIGeekPlot-')
$results = Join-Path $root ('artifacts/v22/cursor-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($results)
$prior = $env:AIGEEKTUNER_DATA_DIR
$priorPlot = $env:AIGEEKTUNER_LAB_FIXED_PLOT
try {
    $env:AIGEEKTUNER_DATA_DIR = $scratch.FullName
    $env:AIGEEKTUNER_LAB_FIXED_PLOT = '1'
    $zip = Join-Path $scratch.FullName 'source.zip'
    $unpacked = Join-Path $scratch.FullName 'before'
    git -C $root archive --format=zip -o $zip $baseline -- AIGeekTuner AIGeekTuner.Lab docs/QUICKSTART.md docs/RELEASE.md
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $unpacked)
    $inputFile = Join-Path $unpacked 'AIGeekTuner/Services/SessionAnalysis/OfflineCase.cs'
    $inputText = [IO.File]::ReadAllText($inputFile)
    $old = 'readings.Add(Reading(gpu, TelemetryMetricKey.GpuCoreUtilization, load + random.Next(-2, 3)));'
    $aligned = 'var value = load + random.Next(-2, 3); readings.Add(Reading(gpu, TelemetryMetricKey.GpuCoreUtilization, i == 244 ? 0 : value));'
    if (!$inputText.Contains($old)) { throw '旧版输入不符合预期，无法对齐。' }
    [IO.File]::WriteAllText($inputFile, $inputText.Replace($old, $aligned))
    Copy-Item -LiteralPath (Join-Path $root 'AIGeekTuner.Lab/CursorExperiment.cs') -Destination (Join-Path $unpacked 'AIGeekTuner.Lab')
    $targets = @{ before=$unpacked; after=$root }
    foreach ($project in $targets.Values) {
        dotnet build (Join-Path $project AIGeekTuner.Lab) -c Release -v:q
    }
    $baselineHash = $null
    foreach ($round in 1..$Rounds) {
        $order = if ($round % 2) { 'before', 'after' } else { 'after', 'before' }
        foreach ($name in $order) {
            $file = Join-Path $results "$name-$round.json"
            dotnet (Join-Path $targets[$name] 'AIGeekTuner.Lab/bin/Release/net8.0-windows/AIGeekTuner.Lab.dll') cursor > $file
            $row = Get-Content -Raw -LiteralPath $file | ConvertFrom-Json
            $baselineHash ??= $row.fingerprint
            if (!$baselineHash -or $row.fingerprint -ne $baselineHash -or $row.size.ActualWidth -ne 678 -or
                $row.size.ActualHeight -ne 230 -or $row.count -ne 361) { throw '两次测试的采样或绘图面积不一致。' }
            [pscustomobject]@{ Round=$round; Renderer=$name; P95us=$row.p95Us; CPUThreadBytes=$row.allocated; Rebuilds=$row.curveBuilds }
        }
    }
    if ($CapturePairs) {
        # 计时采用固定图宽，截图则在相同窗口中各自自然布局。两个版本仍使用同一条曲线。
        $env:AIGEEKTUNER_LAB_FIXED_PLOT = $null
        foreach ($name in 'before','after') {
            $output = Join-Path $results "$name-screens"
            dotnet (Join-Path $targets[$name] 'AIGeekTuner.Lab/bin/Release/net8.0-windows/AIGeekTuner.Lab.dll') review $output > (Join-Path $results "$name-review.json")
            foreach ($view in 'timeline-light','timeline-min','report-light') {
                if (!(Test-Path -LiteralPath (Join-Path $output "$view.png"))) { throw "缺少对比窗口 $name $view" }
            }
        }
    }
    Write-Host "原始测量保存至 $results"
} finally {
    $env:AIGEEKTUNER_DATA_DIR = $prior
    $env:AIGEEKTUNER_LAB_FIXED_PLOT = $priorPlot
    if ($scratch.Parent.FullName -eq ([IO.DirectoryInfo][IO.Path]::GetTempPath()).FullName.TrimEnd('\') -and
        $scratch.Name.StartsWith('AIGeekPlot-')) {
        Remove-Item -LiteralPath $scratch.FullName -Recurse -Force
    }
}
