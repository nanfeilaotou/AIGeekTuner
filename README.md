# AIGeekTuner · Windows 故障回溯

**屏幕黑了三秒，恢复后 GPU 使用率很低。当时真的降到了 0%，还是传感器根本没采到？**

AIGeekTuner 把录制时的硬件读数和 Windows 事件放在一张图上。下面这次合成故障发生在第 213 秒。显卡的两项读数连续缺了六帧，CPU 和内存还在采样。**当时的显卡负载未知。** 点报告中的证据就能回到这个时刻。

[下载 v2.2.0 Windows x64 便携包](https://github.com/nanfeilaotou/AIGeekTuner/releases/download/v2.2.0/AIGeekTuner-2.2.0-win-x64.zip) · [观看 25 秒演示](https://github.com/nanfeilaotou/AIGeekTuner/releases/download/v2.2.0/AIGeekTuner-2.2-investigation.mp4) · [发布说明与校验值](https://github.com/nanfeilaotou/AIGeekTuner/releases/tag/v2.2.0)

完整解压后运行 `./AIGeekTuner.exe --demo`，点「定位事件」。演示使用独立数据库，无需 Python、模型、网络或管理员权限。已有 2.1 数据时，普通启动前请先[备份历史库](docs/RELEASE.md)。

![实际 WPF 窗口。Display 4101 落在曲线缺口中。选区有 55/61 帧有效，事前与事后分开统计。](docs/v2.2/screens/timeline-dark.png)

[三分钟演示](docs/v2.2/DEMO.md) · [工程实验与原始数据](docs/v2.2/EXPERIMENTS.md) · [验证记录](docs/v2.2/FINAL-REPORT.md) · [升级与回退](docs/RELEASE.md)

## 从一个结论回到原始读数

- **调查一段时间**　悬停预览，单击固定，拖动框选。方向键逐帧移动，两次空格标记首尾，Esc 取消或复位。全程有 355/361 帧有效。事件前后各 30 秒加上事件当帧，共 55/61 帧有效。未采到的读数不补零，画图抽稀也不影响统计。
- **保留分析版本**　选择「分析当前选区 → 生成统计报告」。每次分析另存一个版本。选区只包含当前设备、指标、单位及范围内的事件。点击事件回到当时，点击 P95 核对其统计区间。整段报告可单独重开。
- **找一个反例**　点「录制库 → 有事件无缺测」。相同事件发生时，这次读到了 0%。「对比示例」可将两次录制对齐，检查来源、采样间隔、缺失率和分布。不同采集条件下，均值下降不足以证明硬件性能下降。

| 选区报告与引用 | 同刻缺测和零值 |
| --- | --- |
| [![本地统计及未知项](docs/v2.2/screens/range-report.png)](docs/v2.2/screens/range-report.png) | [![对比两次驱动恢复，A 缺测而 B 为零](docs/v2.2/screens/comparison-probe.png)](docs/v2.2/screens/comparison-probe.png) |

## 调查自己的电脑

已有 2.1 数据时，请在普通启动前退出旧版并[备份数据目录](docs/RELEASE.md)。首次访问普通历史库会在事务中升级数据库，2.1 无法直接打开升级后的库。仅使用 `--demo` 不访问普通历史库。

在普通窗口的「数据录制」开始录制，复现现象后手动停止，再从「历史回溯」打开曲线。支持 1、2、5 秒目标间隔，最多 21,600 帧。按可用情况选择 HWiNFO、AIDA64 或 LibreHardwareMonitor。录制前没有采到的指标无法事后补回。异常退出后会尝试恢复 SQLite 中已提交的帧。

本地统计全程离线。日志诊断可预览将发送的片段。手动发起模型分析前请核对当前提供方和内容，直连可使用 Ollama 或 OpenAI 兼容接口。输出经过结构、引用和安全复核，仍需人判断原因。分享 Markdown 或 ZIP 前请检查设备与事件信息。

## 从源码运行

使用支持 net8.0-windows 的 SDK 和 .NET 8 Desktop Runtime。在仓库根目录用 PowerShell 7.4+ 执行。

```powershell
dotnet run --project AIGeekTuner -c Release -- --demo
```

**十分钟内复现一次写入竞争。** 以下命令只用临时数据库和合成采样。另一条连接占用 SQLite 写事务 1.3 秒。观察 capturedWhileLocked 和 maxGapMs，最后应当保存完整的 16 帧。

```powershell
dotnet run --project AIGeekTuner.Lab -c Release -- hold-writer
```

**可选的 Python 回环队列。** 安装测试依赖后，下列最后一条命令会丢弃首次接单响应，验证客户端能否找到原任务。客户端与 HTTP 服务真实运行，推理使用模拟响应。去掉 `-ProbeLoss` 可打开联机演示窗口，无需安装模型。

```powershell
python -m venv backend/.venv
./backend/.venv/Scripts/python.exe -m pip install -r backend/requirements-test.txt
./scripts/Start-LocalAnalysis.ps1 -ProbeLoss
```

[服务接口与取消语义](backend/README.md) · [整体验收脚本](scripts/Test-Project.ps1) · [打包脚本](scripts/New-Portable.ps1)

## 顺着数据读代码

[采样与检查点](AIGeekTuner/Services/Telemetry/Recording/TelemetryRecordingService.cs) → [缺测检测](AIGeekTuner/Services/Telemetry/Recording/SamplingGaps.cs) → [选区 SQL](AIGeekTuner/Services/Storage/Timeline/SessionDatabase.Selection.cs) → [版本与引用](AIGeekTuner/Services/Storage/Timeline/SessionDatabase.Reports.cs) → [历史图表](AIGeekTuner/Controls/HistoryChart.cs)

[桌面请求与匿名化](AIGeekTuner/Services/SessionAnalysis/QueueAnalysisService.cs) → [FastAPI](backend/server.py) → [异步队列](backend/jobs.py) → [模型输出验证](AIGeekTuner/Services/SessionAnalysis/SessionAnalysisJsonParser.cs)
