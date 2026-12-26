#Requires -Version 7.4
[CmdletBinding()]
param([string]$Executable = (Join-Path $PSScriptRoot '../AIGeekTuner/bin/Release/net8.0-windows/AIGeekTuner.exe'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$target = Get-Item -LiteralPath $Executable
$temp = [IO.Directory]::CreateTempSubdirectory('AIGeekIsolation-')
$parentApp = $null
$demoApp = $null

function Invoke-OwnedControl([Diagnostics.Process]$Process, [string]$Label, [switch]$WaitOnly) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 16) {
        if ($Process.HasExited) { throw '被测应用意外退出。' }
        $Process.Refresh()
        if ($Process.MainWindowHandle -ne [IntPtr]::Zero) {
            $root = [System.Windows.Automation.AutomationElement]::FromHandle($Process.MainWindowHandle)
            $filter = [System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::NameProperty, $Label)
            $entry = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $filter)
            if ($entry -and $entry.Current.IsEnabled) {
                if ($entry.Current.ProcessId -ne $Process.Id) { throw '控件不属于本次窗口。' }
                if ($WaitOnly) { return }
                $entry.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                return
            }
        }
        Start-Sleep -Milliseconds 100
    }
    throw "未找到控件 $Label"
}

try {
    $parentApp = Start-Process -FilePath $target.FullName -WorkingDirectory $target.DirectoryName -PassThru -Environment @{
        AIGEEKTUNER_DATA_DIR = $temp.FullName
        AIGEEKTUNER_REDUCE_MOTION = '1'
        AIGEEKTUNER_SERVICE_TOKEN = $null
        AIGEEKTUNER_SERVICE_PORT = $null
    }
    Invoke-OwnedControl $parentApp '离线示例'
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while (-not $demoApp -and [DateTime]::UtcNow -lt $deadline) {
        $owned = Get-CimInstance Win32_Process -Filter "Name='AIGeekTuner.exe' AND ParentProcessId=$($parentApp.Id)" |
            Where-Object { $_.ExecutablePath -eq $target.FullName -and $_.CommandLine -match ' --demo ' } |
            Select-Object -First 1
        if ($owned) { $demoApp = Get-Process -Id $owned.ProcessId }
        else { Start-Sleep -Milliseconds 150 }
    }
    if (-not $demoApp -or $demoApp.Path -ne $target.FullName) { throw '未启动独立示例窗口。' }
    Invoke-OwnedControl $demoApp '定位事件'
    Invoke-OwnedControl $demoApp '分析当前选区'
    Invoke-OwnedControl $demoApp '生成统计报告'
    Invoke-OwnedControl $demoApp '55 / 61 帧有效' -WaitOnly
    Invoke-OwnedControl $demoApp '在曲线核对'
    Invoke-OwnedControl $demoApp '关闭'
    if (-not $demoApp.WaitForExit(12000) -or $demoApp.ExitCode) { throw '演示进程未正常关闭。' }
    Invoke-OwnedControl $parentApp '关闭'
    if (-not $parentApp.WaitForExit(12000) -or $parentApp.ExitCode) { throw '主进程未正常关闭。' }

    $verify = @"
import json, pathlib, sqlite3, sys
from contextlib import closing
root = pathlib.Path(sys.argv[1])
def counts(folder):
    path = folder / "Timeline" / "timeline.sqlite"
    with closing(sqlite3.connect(path.as_uri() + "?mode=ro", uri=True)) as db:
        return db.execute("SELECT count(*), (SELECT count(*) FROM diagnoses) FROM sessions").fetchone()
ordinary = counts(root)
example = counts(root / "AI-GeekTuner-Demo")
if ordinary != (0, 0) or example != (1, 1):
    raise SystemExit("demo isolation failed")
print(json.dumps(dict(ordinary=ordinary, example=example, reducedMotion=True)))
"@
    & (Join-Path $PSScriptRoot '../backend/.venv/Scripts/python.exe') -X utf8 -c $verify $temp.FullName
    if ($LASTEXITCODE) { throw '数据隔离检查失败。' }
} finally {
    foreach ($item in $demoApp, $parentApp) {
        if ($null -eq $item) { continue }
        if (!$item.HasExited -and $item.Path -eq $target.FullName) {
            $null = $item.CloseMainWindow()
            if (!$item.WaitForExit(10000)) { $item.Kill(); $item.WaitForExit() }
        }
        $item.Dispose()
    }
    if ($temp.Parent.FullName -eq ([IO.DirectoryInfo][IO.Path]::GetTempPath()).FullName.TrimEnd('\') -and
        $temp.Name.StartsWith('AIGeekIsolation-')) {
        Remove-Item -LiteralPath $temp.FullName -Recurse -Force
    }
}
