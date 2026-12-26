#Requires -Version 7.4
[CmdletBinding()]
param([switch]$WithService, [switch]$Publish, [switch]$Desktop)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path $PSScriptRoot -Parent
$run = Join-Path $root ('artifacts/check/' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $run
Push-Location $root
try {
    dotnet restore AIGeekTuner.sln
    foreach ($config in 'Debug', 'Release') {
        dotnet build AIGeekTuner.sln -c $config --no-restore
        dotnet test AIGeekTuner.sln -c $config --no-build --results-directory $run --logger "trx;LogFileName=$config.trx"
    }
    # 解决方案的 x64 名称映射到 Any CPU，另用 RID 实际验证 x64 输出目录。
    dotnet test AIGeekTuner.Tests -c Release -a x64 --results-directory $run --logger 'trx;LogFileName=win-x64.trx'
    foreach ($scenario in 'evaluate','interrupt','hold-writer','record-and-query') {
        dotnet run --project AIGeekTuner.Lab -c Release --no-build -- $scenario > (Join-Path $run "$scenario.json")
        $output = Get-Content (Join-Path $run "$scenario.json") -Raw | ConvertFrom-Json
        if ($scenario -eq 'evaluate' -and ($output.failed.Count -ne 0 -or $output.samples -lt 30)) { throw '离线评测失败。' }
        if ($scenario -eq 'interrupt' -and $output.recovered -ne 8) { throw '中断恢复不符。' }
        if ($scenario -eq 'hold-writer' -and ($output.capturedWhileLocked -lt 2 -or $output.saved -ne 16)) {
            throw 'SQLite 写锁阻塞了录制，或未保存完整录制。'
        }
        if ($scenario -eq 'record-and-query' -and ($output.committed -ne 24 -or $output.valid -ne 17 -or
                $output.deviceGaps -ne 1)) { throw '并发读写或缺口检测失败。' }
    }
    if ($WithService) {
        & ./backend/.venv/Scripts/python.exe -m pytest backend -W error -q
        & ./scripts/Start-LocalAnalysis.ps1 -ProbeLoss
        & ./scripts/Start-LocalAnalysis.ps1 -Verify -ReviewPath (Join-Path $run 'queue-review')
    }
    if ($Publish) {
        $stage = Join-Path $run 'win-x64'
        dotnet publish AIGeekTuner/AIGeekTuner.csproj -c Release -p:PublishProfile=win-x64-self-contained -o $stage
        foreach ($name in 'AIGeekTuner.exe','AIGeekTuner.dll','coreclr.dll','PresentationFramework.dll',
                 'e_sqlite3.dll','KnowledgeBase/VIDEO_TDR_FAILURE.json','RELEASE.md','README.md') {
            if (-not (Test-Path -LiteralPath (Join-Path $stage $name))) { throw "发布包缺少 $name" }
        }
        $unexpected = Get-ChildItem $stage -Recurse -File -Force | Where-Object {
            $_.Name -match '^(settings|credentials|ai-providers|analysis|incidents|session)\.json$|\.((?:sqlite3?|db)(?:-wal|-shm|-journal)?|env|pdb|cs|log|wav)$'
        }
        if ($unexpected) { throw '发布目录中存在调试文件或本地数据。' }
        if ($Desktop) {
            & ./scripts/Test-Desktop.ps1 -CheckSql:$WithService -Executable (Join-Path $stage 'AIGeekTuner.exe')
            if ($WithService) { & ./scripts/Test-DemoIsolation.ps1 -Executable (Join-Path $stage 'AIGeekTuner.exe') }
        }
    } elseif ($Desktop) {
        & ./scripts/Test-Desktop.ps1 -CheckSql:$WithService
        if ($WithService) { & ./scripts/Test-DemoIsolation.ps1 }
    }
    git diff --check
    Write-Host "所有选定检查已完成。结果位于 $run"
} finally {
    Pop-Location
}
