# 基线审计 · 6cc7191

重点是可复现的用户影响。P0 为数据、隐私与进程安全，P1 为核心流程错误，P2 为性能和可维护性，P3 为体验与后续工作。源码风险和实测故障分别标注，表中的处置方案不代表已经通过验收。

| 优先级 | 位置与证据 | 影响和触发方式 | 处置与验证 |
| --- | --- | --- | --- |
| P0 | Views/MainWindow.xaml.cs 构造函数直接 new HttpClient，运行时发送上下文 | 默认允许自动重定向，307/308 可能转发请求正文。不能把去掉 Authorization 当作保护诊断正文 | 明确禁止自动跳转、跨调用 Cookie，限定缓冲大小。使用隔离回环 HTTP 测试 |
| P0 | Services/Diagnostics/ExceptionLogWriter.Write 直接追加 root.Message、异常堆栈。录制异常把 exception.Message 写入 SampleGap | 异常字符串可能包含路径、日志正文、模型输出并被导出 | 限定来源、类别与错误编号，合成敏感串验证日志和事件 |
| P1 | Services/Telemetry/Recording/TelemetryRecordingService.StopAsync 在循环外对当前会话做分析、保存，自动上限也能保存 | 并发 Stop、退出或达到上限时可能重复写入。锁内分析会卡住读者，状态已完成时保存仍可能未结束 | 收敛到单一循环所有者，阻塞存储测试并发停止与退出，仅落盘一次 |
| P1 | 同类 SaveIfPossible 只清空 LastSavedPath，Start 没重置路径，LastError 从未被设成错误 | 文件写入失败时页面分支条件不成立，用户误认为已保存 | 切换两次录制，注入 IOException，验证无残留路径且有提示 |
| P1 | 同类 SampleCaptured 同步调用在采样 try 内 | 订阅者抛错会跳过上限检查并产生假缺口 | 单独隔离回调异常，测试后续订阅者与自动收尾 |
| P1 | SessionStore.Save 只在正常完成时持久化 | 进程中断会丢失全部进度 | 批量检查点与隔离进程中断测试，保留未完整标志 |
| P1 | Tests/Views 的 WpfSmoke 测试按方法新开 STA，却共享 Application.Current | Release 首跑在 DispatchMessage 处 CLR 终止，重跑通过。线程所有权不一致是风险，现有堆栈不能唯一归因 | 统一应用、Dispatcher 与清理生命周期，保留原窗口行为断言，重复独立进程验证 |
| P1 | Tests 下七份 FindRepositoryFile 限制 6 层 | 实际 RID win-x64 多一级目录，20 项 FileNotFoundException | 单一按 sln 定位的助手，同时运行解决方案和实际架构矩阵 |
| P2 | TelemetrySessionAnalyzer.DetectSignificantChanges、DetectThrottle 触发一次就线性 FindIndex，先构造所有事件再取 20 | 高频变化时二次复杂度。缺测序列的局部索引不能用作全局排序 | 保留真实顺序，以固定规模选取前 20，验证并列顺序、缺失与资源曲线 |
| P2 | TelemetrySessionStore.LoadMetadata / Save 读取完整文本 DOM 和 UTF-16 序列化字符串。SessionsViewModel 构造、详情、导出、语音检查重复 Load | 大会话阻塞启动与 UI，保存瞬时分配大 | 用数据索引和流式 JSON，减少主线程 I/O。10⁵/10⁶ 数据实测 |
| P2 | Services/Telemetry/TelemetryHub.ProviderOperation 与 LiveTelemetryCoordinator | 已有超时、单个在途任务、generation 校验。取消无法杀死原生调用，回调、重复快照和销毁待查 | 保留已有隔离语义，故障替身和低负载长测观察 |
| P2 | Services/Diagnosis、SessionAnalysis 和 Safety | 日志诊断校验原文，录制分析校验证据 ID。存在 ID 无法保证因果推断，危险建议仍要本地复核 | 样本覆盖错引、注入、过度推断和取消，分开报告规则与模拟响应 |
| P3 | Views、Themes、ViewModels 与发布资料 | 旧版录制、诊断历史、结果入口分散。静态蓝色资源、仅正常停止可恢复的说明需同步 | 优先打通回放、选中事件与依据。检查不同窗口、主题及二进制发布 |

## 已有边界

- 硬件清单按类别隔离，WMI、DXGI、CoreAudio 和 GDI 各有映射。LibreHardwareMonitor 分开枚举核心和 GPU。硬件差异、权限、共享内存不可用均需保留真实缺失值。
- FileReaderService 有文件大小与编码校验。提示词裁剪不保证保留中间故障。Windows 事件关联采用前后缓冲，停止时读取不到未来才写入的事件。
- 配置导入与 DPAPI 凭据分离，Provider 按来源绑定。导出报告、ZIP 和独立分析文件含诊断内容，不可作为默认公开素材。语音缓存绑定分析身份，清理需遵守 SessionPathGuard。
- 本轮只审查项目代码与合成/隔离测试。未使用真实密钥，未对用户历史文件或系统制造故障。

## 第二轮存储与并发审计

| 位置 | 复现与修复 | 验证 |
| --- | --- | --- |
| SessionDatabase.RecoverInterrupted | 一个批次计数损坏曾中止整轮恢复。按会话隔离，保留坏记录与告警 | 3 份中断记录中破坏第 1 份，另两份成功恢复 |
| SessionArchive.DeleteIndexed | 原先逐一清理所有传入 ID，可能处理未实际删除的语音。现在只清理事务已删除的 ID | 非目标缓存哨兵文件保留 |
| AppendSamples | 同一帧内来自不同来源的相同设备指标可能重复计入，影响覆盖率 | 复用帧内键集合，冲突时整体回滚 |
| Queue 与服务 | 测试只收匿名投影、请求重复、满队列、取消前后、保留过期与异常正文隔离 | pytest 与回环跨语言验收 |
| FrameNavigationService | 导航完成后再清栈会弹掉最近页面。改为导航前清理旧历史 | 返回实际上一页，离开时解除确认回调 |
| 诊断与导出 | 历史写失败原先错失本次结果。现在保留结果并告知未保存，Markdown 使用原子提交 | 失败存储与并发导出测试 |
| 长日志 | 中段错误可能全部丢失，程序生成标记能充当原文。现在有界选择候选行并逐片校验 | DiagnosticGroundingTests 和预览与发送一致性测试 |

## 录制首帧交接

首次 15 分钟窗口实验出现一帧空值。单独冷启动复验 8 帧中第 1 帧为空，首帧读取 18 ms，并观察到一次从 Busy 切出的状态变化。用 OverlapTrackingProvider 控制实时读取的完成时刻，复现“录制开始时槽位尚未释放”。首帧现在最多等待 1 秒且不超过当前 Provider 预算的一半；占用仍未结束就如实记录 Busy 和缺口。旧实时结果不能充当录制帧，槽位空闲后必须再发一次新读取。某轮操作超过采样周期时消耗积压 tick，避免立即补采。参见 [首轮窗口记录](results/desktop-first.json)、[短跑复现](results/desktop-startup-repro.json)。
