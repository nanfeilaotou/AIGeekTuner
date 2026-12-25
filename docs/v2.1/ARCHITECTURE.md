# 顺着一次故障回溯读代码

用户要回答的问题很具体。屏幕短暂黑了一下，驱动恢复时 GPU 读数是什么？如果当时没有读数，软件能说明缺失范围吗？一个诊断结论依据哪些数据，又有哪些事情仍无法判断？

## 模块与边界

```mermaid
flowchart TB
    subgraph Windows["Windows 客户端 · C# / WPF"]
        Shell[MainWindow 与页面导航]
        HW[硬件清单与实时视图]
        Hub[TelemetryHub]
        Rec[TelemetryRecordingService]
        Win[Windows 事件关联]
        History[SessionArchive]
        Timeline[TimelineViewModel / HistoryChart]
        Context[构造有界证据快照]
        Direct[当前 AI Provider]
        Project[匿名化与引用映射]
        Verify[结构与引用校验]
        Guard[SafetyGuard]
        Result[录制报告 / 语音 / 导出]
        Shell --> HW
        Shell --> Rec
        Shell --> Timeline
        Hub --> HW
        Hub --> Rec
        Rec --> History
        Win --> History
        History --> Timeline
        Timeline --> Context
        Context --> Direct
        Context --> Project
        Direct --> Verify
        Verify --> Guard --> Result
        Result -->|保存通过复核的分析| History
    end
    Providers[HWiNFO / AIDA64 / LibreHardwareMonitor] --> Hub
    Inventory[WMI / DXGI / GDI / CoreAudio] --> HW
    Events[System / Application] --> Win
    History <--> SQL[(SQLite)]
    History <--> Legacy[旧 JSON 或写入降级]
    subgraph Local["可选进程 · Python"]
        Q[FastAPI 有界任务队列] --> Model[本机 Ollama 或固定回放]
    end
    Project -->|仅回环 HTTP| Q
    Model -->|客户端恢复本地编号| Verify
```

- [MainWindow.xaml.cs](../../AIGeekTuner/Views/MainWindow.xaml.cs) 是装配入口。窗口级录制器、遥测协调器和会话视图模型跨页面复用。页面导航只保留有限回退历史。WPF View 处理键盘、窗口、绘制和视图生命周期。
- [TelemetryHub](../../AIGeekTuner/Services/Telemetry/TelemetryHub.cs) 对不同来源并行读取，同一来源只允许一个在途任务。先依据设备证据对齐，再按优先级为设备与指标选择一个有效读数。未确认身份的同名设备不合并。非有限数值在占用优先级之前丢弃。
- [LiveTelemetryCoordinator](../../AIGeekTuner/Services/Telemetry/LiveTelemetryCoordinator.cs) 平时轮询，录制时复用 SampleCaptured。退出旧一轮轮询后，过期状态不能覆盖新模式。硬件视图模型逐帧更新范围，Dispatcher 有待处理帧时替换为最新值，减少界面积压。
- [TelemetryRecordingService](../../AIGeekTuner/Services/Telemetry/Recording/TelemetryRecordingService.cs) 串行追加，首帧和定期批次持久化，单一所有者负责最终保存。完整历史交给存储和分析，界面只拿不可变增量快照。
- [SessionArchive](../../AIGeekTuner/Services/Storage/Timeline/SessionArchive.cs) 选择 SQLite 或旧文件。窗口的历史、事件和分析通过相同路由读取。独立的 [数据库说明](DATABASE.md) 包含 ER 图、SQL、恢复和迁移。
- [TimelineViewModel](../../AIGeekTuner/ViewModels/TimelineViewModel.cs) 在后台查询，取消旧的筛选或指标请求。统计基于完整范围，原生 [HistoryChart](../../AIGeekTuner/Controls/HistoryChart.cs) 仅绘制有限点数。点击引用借助会话 ID、设备键、指标或 UTC 时刻返回正确范围。
- [AIGeekTuner.Lab](../../AIGeekTuner.Lab/Program.cs) 属于验证工具。它依赖主项目，主项目不依赖它，桌面发布不包含 Lab。真实录制测试只输出计数和资源统计。

## 录制诊断时序

```mermaid
sequenceDiagram
    actor U as 用户
    participant UI as SessionsViewModel
    participant S as SessionArchive
    participant C as C# 证据与校验
    participant P as 当前模型接口
    participant Q as 可选本机队列
    U->>UI: 选择录制并发起分析
    UI->>S: 加载已存摘要与关联事件
    S-->>UI: 同一会话的确定性事实
    UI->>C: 构造统计、变化和事件白名单
    alt 桌面直连
        C->>P: 固定本次运行时快照并提交
        P-->>C: 结构化响应
        opt 结构或引用不合法
            C->>P: 相同端点与模型，最多修复一次
            P-->>C: 修复响应
        end
    else 本机服务
        C->>Q: POST 匿名投影与幂等键
        Q-->>C: 202 与任务编号
        loop 非终态且未超时
            C->>Q: 查询任务状态
            Q-->>C: 排队或执行中
        end
        C->>Q: 查询同一任务的结果
        Q-->>C: 结构化结果与临时引用
        C->>C: 验证临时引用并还原本地编号
    else 离线示例
        C->>C: 回放固定输出
    end
    C-->>UI: 校验通过的结果或明确失败
    UI->>UI: SafetyGuard 与操作版本复核
    opt 结果仍属于当前会话
        UI->>S: 保存安全版本与本地证据快照
        UI-->>U: 展示发现、建议、限制及可点击引用
    end
```

### 能证明什么

| 层次 | 可验证的事实 | 不能据此断言 |
| --- | --- | --- |
| 时间关联 | 已存事件时间在录制或缓冲窗口内 | 相邻事件互为因果 |
| 统计 | 某段实际有效读数的峰值、平均、P95 与覆盖率 | 缺口期间的真实温度或负载 |
| 会话引用 | 引用属于本次实际提供的 ID 集合 | 推断必然正确 |
| 日志引用 | 所选来源中包含这段原文，且来自同一段保留文本 | 原文本身一定真实 |
| 本地规则 | 已知危险短语与部分异常操作受到复核 | 所有新表述都能正确识别 |
| 模型自评 | 模型给出的 0–1 数值 | 经统计校准的故障概率 |

[DiagnosticEvidenceContextBuilder.Build](../../AIGeekTuner/Services/SessionAnalysis/DiagnosticEvidenceContextBuilder.cs) 将事件压缩为最多 20 条，WER 类最多 4 条，保留原 EvidenceId、时间偏移和覆盖信息。界面展示上限、模型输入上限与采集上限分别为 50、20、500，不可混用。停止后立即读取并不会等未来事件写入，缓冲区也不能保证事后补齐。

[QueueAnalysisService](../../AIGeekTuner/Services/SessionAnalysis/QueueAnalysisService.cs) 不发送自由文本，使用 s、e、i、d 临时编号。服务只负责内存中的任务生命周期和可选推理。直连路径仍由已配置的 Provider 决定数据发送范围。查看 [API 与使用约束](../../backend/README.md)。

## 日志诊断是另一条工作流

[DiagnosisViewModel](../../AIGeekTuner/ViewModels/DiagnosisViewModel.cs) 保留输入快照。用户点预览只调用 [FaultLogWindow.Create](../../AIGeekTuner/Services/Diagnosis/FaultLogWindow.cs)。超限时保留首尾，在原会被省略的部分按关键词挑选有限的连续行片段。文件字节上限、发送字符数上限和模型上下文预算是不同约束。

[DiagnosisService](../../AIGeekTuner/Services/Diagnosis/DiagnosisService.cs) 先捕获 Provider、模型、地址、超时与请求期凭据，首次请求和修复共享这份快照。[DiagnosticGroundingValidator](../../AIGeekTuner/Services/Diagnosis/DiagnosticGroundingValidator.cs) 只接受同一次请求中存在的来源与逐字引用。截断提示、拼接的多段文字和没发送的中间行不能作为事实。知识库只用于提示候选原因。原始日志仍可能含个人信息，预览不等于自动脱敏。

## 工程取舍

保留两个小型进程，默认桌面单独可用。核心代码仍在原 C# 工程中按服务拆分，xUnit 能独立测试存储、证据和队列适配器。没有多用户、分布式调度、远程控制或后台常驻服务。若需要进一步拆分，优先抽不引用 WPF 的统计与存储逻辑，并先验证迁移成本。
