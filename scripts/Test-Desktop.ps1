#Requires -Version 7.4
[CmdletBinding()]
param([switch]$CheckSql, [string]$Executable = (Join-Path $PSScriptRoot '../AIGeekTuner/bin/Release/net8.0-windows/AIGeekTuner.exe'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
if (-not ('WindowProbe' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class WindowProbe
{
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr handle);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] public static extern IntPtr GetWindowDpiAwarenessContext(IntPtr handle);
    [DllImport("user32.dll")] public static extern bool AreDpiAwarenessContextsEqual(IntPtr left, IntPtr right);
}
'@
}
$temp = [IO.Directory]::CreateTempSubdirectory('AIGeekUI-')
$target = Get-Item -LiteralPath $Executable
function Wait-DesktopCondition([scriptblock]$Predicate, [string]$Step) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 15) {
        if ($app.HasExited) { throw "测试进程已退出，步骤 $Step" }
        $result = & $Predicate
        if ($result) { return $result }
        Start-Sleep -Milliseconds 120
    }
    throw "等待超时，步骤 $Step"
}
function Find-DesktopElement([string]$Name) {
    $match = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, $Name)
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $match)
}
function Invoke-DesktopButton([string]$Name) {
    $button = Wait-DesktopCondition {
        $item = Find-DesktopElement $Name
        if ($null -ne $item -and $item.Current.IsEnabled) { $item }
    } $Name
    if ($button.Current.ProcessId -ne $app.Id) { throw '窗口进程不匹配。' }
    $pattern = $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $pattern.Invoke()
    Start-Sleep -Milliseconds 250
}

function Open-DemoWindow {
    $script:app = Start-Process -FilePath $target.FullName -WorkingDirectory $target.DirectoryName -ArgumentList '--demo' `
        -Environment @{ AIGEEKTUNER_DATA_DIR = $temp.FullName; AIGEEKTUNER_SERVICE_TOKEN = $null; AIGEEKTUNER_SERVICE_PORT = $null } -PassThru
    $handle = Wait-DesktopCondition {
        $app.Refresh()
        if ($app.MainWindowHandle -ne [IntPtr]::Zero) { $app.MainWindowHandle }
    } '主窗口'
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
    if ($window.Current.ProcessId -ne $app.Id) { throw '主窗口不属于本次进程。' }
    $script:window = $window
    $script:handle = $handle
}

try {
    Open-DemoWindow
    $dpi = [WindowProbe]::GetDpiForWindow($handle)
    $screens = [WindowProbe]::GetSystemMetrics(80)
    $perMonitor = [WindowProbe]::AreDpiAwarenessContextsEqual(
        [WindowProbe]::GetWindowDpiAwarenessContext($handle), [IntPtr]::new(-4))
    Invoke-DesktopButton '定位事件'
    Invoke-DesktopButton '切换到深色主题'
    Invoke-DesktopButton '查看整段报告'
    Invoke-DesktopButton '回放离线分析'
    $null = Wait-DesktopCondition { Find-DesktopElement '显卡读数不完整' } '核对分析结果'
    $time = ([DateTimeOffset]::Parse('2026-05-18T12:43:33Z')).ToLocalTime().ToString('HH:mm:ss')
    Invoke-DesktopButton "Display 4101 · $time"
    Invoke-DesktopButton '分析当前选区'
    Invoke-DesktopButton '生成统计报告'
    $null = Wait-DesktopCondition { Find-DesktopElement '55 / 61 帧有效' } '核对事件附近有效覆盖'
    Invoke-DesktopButton '在曲线核对'
    Invoke-DesktopButton '恢复全程'
    Invoke-DesktopButton '查看零值'
    Invoke-DesktopButton '前后 30 秒'
    Invoke-DesktopButton '分析当前选区'
    Invoke-DesktopButton '生成统计报告'
    $null = Wait-DesktopCondition { Find-DesktopElement '59 / 61 帧有效' } '核对零值选区'
    Invoke-DesktopButton '关闭'
    if (-not $app.WaitForExit(15000) -or $app.ExitCode) { throw '重开前退出失败。' }
    $app.Dispose()
    $app = $null
    Open-DemoWindow
    Invoke-DesktopButton '定位事件'
    Invoke-DesktopButton '分析当前选区'
    $null = Wait-DesktopCondition { Find-DesktopElement '55 / 61 帧有效' } '重启还原选区'
    Invoke-DesktopButton '在曲线核对'
    Invoke-DesktopButton '查看整段报告'
    $null = Wait-DesktopCondition { Find-DesktopElement '显卡读数不完整' } '重启还原整段'
    if ($CheckSql) {
        $interpreter = Join-Path $PSScriptRoot '../backend/.venv/Scripts/python.exe'
        $prior = $env:AIGEEKTUNER_DATA_DIR
        try {
            $env:AIGEEKTUNER_DATA_DIR = $temp.FullName
            $example = & $interpreter -X utf8 (Join-Path $PSScriptRoot 'inspect_demo.py') | ConvertFrom-Json
            if ($LASTEXITCODE -or $example.full.valid -ne 355 -or $example.around_event.frames -ne 61 -or
                $example.citations.Count -ne 4 -or $example.around_event.missing_pct -ne 9.8 -or
                $example.before.valid -ne 27 -or $example.after.valid -ne 28 -or
                $example.before.average -ne 82.6 -or $example.after.average -ne 5.5 -or
                $example.before.p95 -ne 98 -or $example.after.p95 -ne 7 -or
                $example.at.frames -ne 1 -or $example.at.valid -ne 0 -or $example.full.zeroes -ne 1 -or
                $example.reports.Count -ne 3 -or $example.reports[0].incident_count -ne 0 -or
                $example.reports[1].incident_count -ne 1 -or $example.reports[2].scope -ne 'whole') {
                throw '演示库与界面预期不符。'
            }
            $example | ConvertTo-Json -Depth 4
        } finally { $env:AIGEEKTUNER_DATA_DIR = $prior }
    }
    Invoke-DesktopButton '切换到浅色主题'
    $db = Join-Path $temp.FullName 'AI-GeekTuner-Demo/Timeline/timeline.sqlite'
    if (-not (Test-Path -LiteralPath $db)) { throw '未使用预期的隔离演示目录。' }
    if ($CheckSql) {
        Invoke-DesktopButton '新建录制'
        Invoke-DesktopButton '开始录制'
        $null = Wait-DesktopCondition { Find-DesktopElement '正在录制' } '录制进行中'
        Start-Sleep -Seconds 3
    }
    Invoke-DesktopButton '关闭'
    if (-not $app.WaitForExit(15000) -or $app.ExitCode -ne 0) { throw '关闭失败。' }
    if ($CheckSql) {
        # 只读取当前隔离进程的行数、结束状态与完整性，不输出硬件或日志内容。
        $verify = @"
import json, pathlib, sqlite3, sys
with sqlite3.connect(pathlib.Path(sys.argv[1]).as_uri()+"?mode=ro", uri=True) as db:
    rows = list(db.execute("""SELECT status,sample_count,json_extract(summary, '$.SampleCount'),
        (SELECT count(*) FROM samples t WHERE t.sid=s.sid) FROM sessions s WHERE origin='live'"""))
    if len(rows) != 1 or rows[0][0] != 1 or rows[0][1] < 1 or len(set(rows[0][1:])) != 1:
        raise SystemExit('shutdown verification failed')
    print(json.dumps(dict(shutdown='completed', frames=rows[0][1])))
"@
        & $interpreter -X utf8 -c $verify $db
        if ($LASTEXITCODE) { throw '关闭窗口时录制未完整持久化。' }
    }
    [pscustomobject]@{ dpi = $dpi; perMonitorV2 = $perMonitor; screens = $screens; demo = 'passed'; exit = $app.ExitCode } | ConvertTo-Json
} finally {
    if ($null -ne $app -and -not $app.HasExited) {
        $null = $app.CloseMainWindow()
        if (-not $app.WaitForExit(10000)) { $app.Kill(); $app.WaitForExit() }
    }
    if ($temp.Parent.FullName -eq ([IO.DirectoryInfo][IO.Path]::GetTempPath()).FullName.TrimEnd('\') -and
        $temp.Name.StartsWith('AIGeekUI-')) {
        Remove-Item -LiteralPath $temp.FullName -Recurse -Force
    }
}
