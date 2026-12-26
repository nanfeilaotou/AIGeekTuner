# AIGeekTuner 2.1

**Windows 硬件监测、故障回溯与 AI 辅助诊断**

A Windows desktop tool for recording hardware telemetry, correlating system events and tracing AI findings back to their evidence.

屏幕黑了几秒，随后恢复。事件查看器里有一条 Display 4101。此时显卡负载是多少，温度有没有越过峰值，需要先检查驱动还是硬件？

这个项目从一个具体问题出发，**把录制时的硬件指标与 Windows 事件放在同一条时间轴上**。读数缺失就保留缺口，模型提出的判断可以回到引用的事件与指标上复查。

[三分钟演示](docs/v2.1/DEMO.md) · [架构与时序图](docs/v2.1/ARCHITECTURE.md) · [数据库与 SQL](docs/v2.1/DATABASE.md) · [性能实验](docs/v2.1/BENCHMARK.md) · [离线评测](docs/v2.1/EVALUATION.md) · [验证记录](docs/v2.1/TEST-REPORT.md)

![浅色历史回溯页。合成案例记录了 GPU 使用率、六个缺测点和一条驱动恢复事件。](docs/v2.1/screenshots/timeline-light.png)

## 三分钟看懂一个案例

以下截图来自实际 WPF 窗口。曲线和事件由[离线案例](AIGeekTuner/Services/SessionAnalysis/OfflineCase.cs)生成，AI 部分使用固定响应。演示无需账号、外部监控软件或模型。

1. 运行 `AIGeekTuner.exe --demo` 进入独立演示目录。也可以在普通客户端的仪表盘点「离线示例」，此时示例保存在当前库。
2. 点「定位事件」。全程 361 帧里有 6 帧缺少 GPU 指标，缺失率 1.7%。在事件前后各 30 秒的 61 帧里，同样的 6 帧对应 9.8%。用方向键逐帧移动游标，按住 Shift 拖动选择任意时间段，Esc 返回全程。
3. 点「诊断与报告 → 回放离线分析」。点击 Display 4101 引用返回原时刻。报告会说明哪些结论需要补证，还能导出 Markdown 或单会话 ZIP。
4. 使用 `--demo` 的源码用户可以运行 `python -X utf8 scripts/inspect_demo.py`，直接用只读 SQL 复算统计并查看引用关系。

| 按事件缩放，保留缺口 | 逐条核对分析依据 |
| --- | --- |
| [![深色曲线与事件](docs/v2.1/screenshots/timeline-dark.png)](docs/v2.1/screenshots/timeline-dark.png) | [![报告与引用](docs/v2.1/screenshots/report-light.png)](docs/v2.1/screenshots/report-light.png) |

## 使用自己的电脑

**仪表盘与硬件信息**　Windows 清单来自 WMI、DXGI、GDI、CoreAudio 等。实时读数按 HWiNFO、AIDA64、LibreHardwareMonitor 的顺序选择可用来源。同名设备保留独立身份，无法读取的传感器显示缺失。

**录制与回溯**　在「数据录制」开始或停止。新会话保存在 SQLite，支持 1、2、5 秒目标间隔，最多 21,600 帧。实际间隔由底层读取耗时影响。异常退出后重启会尝试恢复已提交的批次，恢复结果有中断标志。空帧、来源切换和事件查询不完整均需结合报告判断。

**日志诊断**　粘贴文本或导入 UTF-8、UTF-16、GB18030 的 .txt / .log 文件。预览将保留的日志片段，再选择是否提交。超长日志保留首尾并提取部分中间错误行，事实引用必须是同一个原始片段中的逐字子串。剪裁仍可能遗漏关键上下文。

<details>
<summary>查看日志片段预览</summary>

![使用合成文本的日志预览，尚未提交模型](docs/v2.1/screenshots/log-preview.png)

</details>

**模型与报告**　桌面直连支持 Ollama Native 和 OpenAI 兼容接口。在设置中确认地址、模型与鉴权，保存并设为当前使用。结构或引用不合法时最多再请求一次。录制报告和日志诊断报告分别从「历史回溯」和「日志管理」进入。GPT-SoVITS 是可选语音扩展。

## 从源码运行

面向 Windows 10/11 x64。此分支使用 C#、.NET 8 WPF、Microsoft.Data.Sqlite。需要支持 net8.0-windows 的 SDK 与 .NET 8 Desktop Runtime。开发工具链与实际测试环境见 [测试记录](docs/v2.1/TEST-REPORT.md)。

```powershell
dotnet restore AIGeekTuner.sln
dotnet run --project AIGeekTuner -- --demo
dotnet run --project AIGeekTuner
```

使用本地自包含包时，先完整解压再打开 EXE。2.1 为本分支版本，不代表 GitHub 已发布该版本。[发布、兼容与回退](docs/RELEASE.md)

### 可选 Python 服务

如果需要观察排队、幂等、取消与结果查询，可启动本机回环服务。服务只接收限定字段的匿名投影，客户端负责还原证据编号与最终安全复核。服务故障不会自动改用另一个模型。

```powershell
python -m venv backend/.venv
./backend/.venv/Scripts/python.exe -m pip install -r backend/requirements-test.txt
./scripts/Start-LocalAnalysis.ps1
```

默认使用合成案例，真实模型需要已配置的本机 Ollama 与显式模型参数。见 [本机 API、测试及限制](backend/README.md)。

## 可复现的工程实验

| 实验 | 结果 | 条件与限制 |
| --- | --- | --- |
| 实机低负载录制 | 720 帧、5,040 个值、0 空帧 | 单台机器 60 分钟，目标间隔 5 秒，实际仅 LibreHardwareMonitor 有效 |
| 六小时合成录制 | 21,600 帧自动收尾、172,512 个值 | 按真实时钟、每秒 8 路合成读数，按计划注入 36 个空帧 |
| 进程中断恢复 | 第 10 帧结束测试进程，恢复 8 帧 | 已提交批次，未模拟真实断电 |
| 100 万行指标查询 | 60 秒区间 P50 1.24 ms、P95 1.34 ms | 100 路合成读数，50 次单指标查询，固定种子 |
| 200 万行清理 | 约 15.26 秒 → 3.07 秒 | 同一事务中先批删读数再级联删除，开发机两次实验 |
| 模型输出回放 | 54 个规则及模拟案例 | 9 条危险内容均触发过滤，5 条良性样本中误拦 1 条。不能换算为模型准确率 |

```powershell
./scripts/Test-Project.ps1
./scripts/Test-Project.ps1 -WithService -Publish -Desktop
dotnet run --project AIGeekTuner.Lab -c Release -- database
dotnet run --project AIGeekTuner.Lab -c Release -- evaluate
dotnet run --project AIGeekTuner.Lab -c Release -- interrupt
```

脚本使用 PowerShell 7.4+，第二条需要已安装测试虚拟环境和可交互桌面。每次实验使用独立数据目录。参见 [Windows 工作流](.github/workflows/windows.yml)。

## 数据边界

- 默认数据目录为 `%LOCALAPPDATA%\AI-GeekTuner`。旧 JSON 可读取或显式导入，清理历史库需确认。512 MiB 是 SQLite 主库页数约束，WAL、旧文件和语音可能额外占用空间。
- 直连请求可能发送用户描述、日志片段、系统与硬件上下文。地址由当前提供方决定。Windows DPAPI 用于本机保存密钥，不代表所有诊断数据都经过加密。导出的证据包可能含设备或事件信息，分享前请核对。
- 没有驱动安装、自动调压、超频、修改 BIOS 或关闭保护机制的功能。时间相关性、引用有效性与因果判断是三件事。

## 读代码

推荐从 [录制循环](AIGeekTuner/Services/Telemetry/Recording/TelemetryRecordingService.cs) 读到 [批量事务](AIGeekTuner/Services/Storage/Timeline/SessionDatabase.Write.cs)，再看 [时间轴](AIGeekTuner/ViewModels/TimelineViewModel.cs)、[证据校验](AIGeekTuner/Services/SessionAnalysis/SessionAnalysisJsonParser.cs) 和 [服务队列](backend/jobs.py)。

[八阶段学习指南](docs/v2.1/LEARNING-GUIDE.md) · [技术追问](docs/v2.1/INTERVIEW.md) · [已知限制](docs/v2.1/KNOWN-ISSUES.md)
