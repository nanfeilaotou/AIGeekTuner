#Requires -Version 7.4
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9._:-]{1,96}$')][string]$Model,
    [switch]$Verify,
    [string]$ReviewPath = 'artifacts/v21/queue-review'
)

# 只给本次启动的两个子进程传递临时令牌。默认运行合成案例，不读取现有模型配置。
$ErrorActionPreference = 'Stop'
if ($Model -and $Verify) { throw '自动化验收仅允许离线回放。' }
$root = Split-Path $PSScriptRoot -Parent
$python = Join-Path $root 'backend/.venv/Scripts/python.exe'
if (-not (Test-Path -LiteralPath $python)) { throw '请先按 backend/README.md 安装独立虚拟环境。' }
$project = if ($Verify) { 'AIGeekTuner.Lab' } else { 'AIGeekTuner' }
dotnet build (Join-Path $root "$project/$project.csproj") -c Release --nologo
if ($LASTEXITCODE) { throw '构建失败。' }

$socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
try {
    $socket.Start()
    $port = $socket.LocalEndpoint.Port
} finally { $socket.Stop() }
$token = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$session = @{
    AIGEEKTUNER_SERVICE_PORT = "$port"
    AIGEEKTUNER_SERVICE_TOKEN = $token
    AIGEEKTUNER_OLLAMA_MODEL = $Model
}
$service = Start-Process -FilePath $python -WorkingDirectory (Join-Path $root 'backend') -ArgumentList 'server.py' `
    -Environment $session -WindowStyle Hidden -PassThru
try {
    $endpoint = "http://127.0.0.1:$port"
    $headers = @{ Authorization = "Bearer $token" }
    $healthy = $false
    foreach ($i in 1..60) {
        if ($service.HasExited) { throw '本机分析服务启动失败。' }
        try {
            $health = Invoke-RestMethod "$endpoint/health" -NoProxy -MaximumRedirection 0 -TimeoutSec 2
            if ($health.version -eq 1) { $healthy = $true; break }
        } catch { Start-Sleep -Milliseconds 150 }
    }
    if (-not $healthy) { throw '本机分析服务未就绪。' }
    Write-Host "本机队列已启动，模式 $($health.mode)。请保持此终端打开，关闭客户端时会停止队列。"
    $app = Join-Path $root "$project/bin/Release/net8.0-windows/$project.exe"
    $options = @{ FilePath=$app; WorkingDirectory=$root; Environment=$session; PassThru=$true }
    if ($Verify) {
        $options.ArgumentList = @('review', ('"' + $ReviewPath + '"'))
        $options.WindowStyle = 'Hidden'
    } elseif (-not $Model) { $options.ArgumentList = '--demo' }
    $desktop = Start-Process @options
    $desktop.WaitForExit()
    if ($desktop.ExitCode -ne 0) { throw "桌面验证失败 $($desktop.ExitCode)" }
    if ($Verify) {
        $metrics = Invoke-RestMethod "$endpoint/v1/metrics" -NoProxy -MaximumRedirection 0 -TimeoutSec 3 -Headers $headers
        if ($metrics.totals.succeeded -ne 3 -or $metrics.totals.submitted -ne 3 -or
            $metrics.running -ne 0 -or $metrics.queued -ne 0) { throw '整段和两个选区的服务任务数量不符。' }
        $metrics | ConvertTo-Json
    }
} finally {
    if (-not $service.HasExited) {
        $service.Kill($true)
        $service.WaitForExit()
    }
    $service.Dispose()
}
