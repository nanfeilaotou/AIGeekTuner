#Requires -Version 7.4
[CmdletBinding()]
param([switch]$CheckSql, [string]$Executable = (Join-Path $PSScriptRoot '../AIGeekTuner/bin/Release/net8.0-windows/AIGeekTuner.exe'),
      [string]$FromVersion21)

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

function Open-DemoWindow([IO.FileInfo]$Program = $target, [string]$DataPath = $temp.FullName) {
    # 只改测试子进程的搜索路径。桌面程序不能依赖 venv、Python 或配套模型服务。
    $start = [Diagnostics.ProcessStartInfo]::new($Program.FullName)
    $start.WorkingDirectory = $Program.DirectoryName
    $start.UseShellExecute = $false
    $start.ArgumentList.Add('--demo')
    $start.Environment['AIGEEKTUNER_DATA_DIR'] = $DataPath
    $start.Environment['PATH'] = [Environment]::SystemDirectory + ';' + $env:SystemRoot
    foreach ($name in 'AIGEEKTUNER_SERVICE_TOKEN', 'AIGEEKTUNER_SERVICE_PORT', 'VIRTUAL_ENV', 'PYTHONHOME', 'PYTHONPATH') {
        $null = $start.Environment.Remove($name)
    }
    $script:app = [Diagnostics.Process]::Start($start)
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
    if ($FromVersion21) {
        $interpreter = Join-Path $PSScriptRoot '../backend/.venv/Scripts/python.exe'
        $old = Get-Item -LiteralPath $FromVersion21
        if ($old.Name -ne 'AIGeekTuner.exe' -or $old.VersionInfo.FileVersion -ne '2.1.0.0') {
            throw '升级测试需要 2.1 的 AIGeekTuner.exe。'
        }
        $source = Join-Path $temp.FullName 'original'
        Open-DemoWindow $old $source
        Invoke-DesktopButton '定位事件'
        Invoke-DesktopButton '诊断与报告   →'
        Invoke-DesktopButton '回放离线分析'
        $null = Wait-DesktopCondition { Find-DesktopElement '显卡读数不完整' } '2.1 整段回放'
        Invoke-DesktopButton '关闭'
        if (-not $app.WaitForExit(15000) -or $app.ExitCode) { throw '2.1 退出失败。' }
        $app.Dispose()
        $app = $null
        $migration = @"
from contextlib import closing
from pathlib import Path
import json, sqlite3, sys
root = Path(sys.argv[1])
relative = Path("AI-GeekTuner-Demo/Timeline/timeline.sqlite")
target = root / relative
with closing(sqlite3.connect((root / "original" / relative).as_uri()+"?mode=ro", uri=True)) as src:
    assert src.execute("pragma user_version").fetchone()[0] == 2
    assert src.execute("select id, origin from sessions").fetchall() == [("demo-display-4101-v1", "demo")]
    before = src.execute("select envelope from diagnoses").fetchone()[0]
    if sys.argv[2] == "copy":
        assert not target.exists()
        target.parent.mkdir(parents=True)
        with closing(sqlite3.connect(target)) as dst:
            src.backup(dst)
    else:
        with closing(sqlite3.connect(target.as_uri()+"?mode=ro",uri=True)) as dst:
            assert dst.execute("pragma user_version").fetchone()[0] == 4
            query = "select range_json, envelope from diagnoses join sessions using(sid) where id='demo-display-4101-v1'"
            assert dst.execute(query).fetchall() == [(None, before)]
            assert not dst.execute("pragma foreign_key_check").fetchall()
            assert dst.execute("select count(*) from citations join sessions using(sid) where id='demo-display-4101-v1'").fetchone()[0] == 4
            print(json.dumps(dict(migrated=[2,4], legacyReports=1, unchanged=True, references=4)))
"@
        & $interpreter -X utf8 -c $migration $temp.FullName copy
        if ($LASTEXITCODE) { throw '创建旧演示库副本失败。' }
    }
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
    Invoke-DesktopButton '在曲线核对'
    Invoke-DesktopButton '恢复全程'
    Invoke-DesktopButton '查看零值'
    Invoke-DesktopButton '前后 30 秒'
    Invoke-DesktopButton '分析当前选区'
    $null = Wait-DesktopCondition { Find-DesktopElement '59 / 61 帧有效' } '重启还原零值选区'
    if ($CheckSql) {
        $interpreter = Join-Path $PSScriptRoot '../backend/.venv/Scripts/python.exe'
        $prior = $env:AIGEEKTUNER_DATA_DIR
        try {
            $env:AIGEEKTUNER_DATA_DIR = $temp.FullName
            $example = & $interpreter -X utf8 (Join-Path $PSScriptRoot 'inspect_demo.py') | ConvertFrom-Json
            if ($LASTEXITCODE -or $example.full.valid -ne 355 -or $example.around_event.frames -ne 61 -or
                $example.gpu_gap.first_s -ne 210 -or $example.gpu_gap.last_s -ne 215 -or
                $example.gpu_gap.resumed_s -ne 216 -or $example.gpu_gap.frames -ne 6 -or
                $example.gpu_gap.cpu_frames -ne 6 -or $example.gpu_gap.memory_frames -ne 6 -or
                $example.citations.Count -ne 4 -or $example.around_event.missing_pct -ne 9.8 -or
                $example.before.valid -ne 27 -or $example.after.valid -ne 28 -or
                $example.before.average -ne 82.6 -or $example.after.average -ne 5.5 -or
                $example.before.p95 -ne 98 -or $example.after.p95 -ne 7 -or
                $example.at.frames -ne 1 -or $example.at.valid -ne 0 -or $example.full.zeroes -ne 1 -or
                $example.reports.Count -ne 3 -or $example.reports[0].incident_count -ne 0 -or
                $example.reports[1].parts.Before[0] -ne 27 -or $example.reports[1].parts.After[0] -ne 28 -or
                $example.reports[1].incident_count -ne 1 -or $example.reports[2].scope -ne 'whole') {
                throw '演示库与界面预期不符。'
            }
            $example | ConvertTo-Json -Depth 4
        } finally { $env:AIGEEKTUNER_DATA_DIR = $prior }
    }
    Invoke-DesktopButton '切换到浅色主题'
    if ($FromVersion21) {
        Invoke-DesktopButton '在曲线核对'
        Invoke-DesktopButton '录制库'
        $entry = Wait-DesktopCondition { Find-DesktopElement '示例 · 驱动恢复 · 旧版示例' } '2.1 旧版录制'
        $pattern = $null
        while ($entry -and $entry.Current.ProcessId -eq $app.Id -and $entry -ne $window) {
            if ($entry.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) { break }
            $entry = [System.Windows.Automation.TreeWalker]::RawViewWalker.GetParent($entry)
        }
        if ($null -eq $pattern) { throw '找不到旧版记录的选择控件。' }
        $pattern.Select()
        Invoke-DesktopButton '返回曲线   Esc'
        Invoke-DesktopButton '查看整段报告'
        $null = Wait-DesktopCondition { Find-DesktopElement '显卡读数不完整' } '复核 2.1 的原始分析'
        Invoke-DesktopButton "Display 4101 · $time"
        $null = Wait-DesktopCondition { Find-DesktopElement '55 / 61' } '2.1 引用回跳'
        & $interpreter -X utf8 -c $migration $temp.FullName check
        if ($LASTEXITCODE) { throw '库版本或旧报告内容不正确。' }
        Invoke-DesktopButton '返回报告'
    }
    $db = Join-Path $temp.FullName 'AI-GeekTuner-Demo/Timeline/timeline.sqlite'
    if (-not (Test-Path -LiteralPath $db)) { throw '未使用预期的隔离演示目录。' }
    Invoke-DesktopButton '新建录制'
    Invoke-DesktopButton '开始录制'
    $null = Wait-DesktopCondition { Find-DesktopElement '正在录制' } '录制进行中'
    Start-Sleep -Seconds 3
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
    [pscustomobject]@{ dpi = $dpi; perMonitorV2 = $perMonitor; screens = $screens; demo = 'passed'
        systemPathOnly = $true; reopenedReports = 3; exit = $app.ExitCode } | ConvertTo-Json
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
