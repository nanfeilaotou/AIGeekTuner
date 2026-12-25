# 从演示到能独立修改

目标是关掉讲稿也能复现一次故障、解释数据如何流动、手写一个小改动，并证明它有效。先学习一条录制回溯路径，再看独立的日志诊断。

## 第一次运行

在 Windows 仓库根目录使用 PowerShell 7。安装包、源码和测试命令详见 [README](../../README.md)。

```powershell
git status -sb
dotnet restore AIGeekTuner.sln
dotnet run --project AIGeekTuner -- --demo
```

进入「历史回溯」后先点「定位事件」，读出 61 帧、55 个有效值、9.8% 缺失。再点「诊断与报告 → 回放离线分析 → Display 4101」回到曲线。不要用真实故障制造这个演示。下面所有练习均可在本地个人分支完成，数据库实验只动隔离案例。

## 1　从入口追到第一帧

**先懂**　进程、程序集、NuGet、构造函数、接口、实例生命周期。项目里桌面是主程序，Lab 与 Tests 依赖它，Python 是可选进程。

**按序阅读**　[App.xaml](../../AIGeekTuner/App.xaml) → [App.OnStartup](../../AIGeekTuner/App.xaml.cs) → [MainWindow 构造函数与 CreatePage](../../AIGeekTuner/Views/MainWindow.xaml.cs) → [FrameNavigationService.NavigateTo](../../AIGeekTuner/Services/Navigation/FrameNavigationService.cs)。在 IDE 启动参数里增加 `--demo`，观察 ApplicationDataPaths、SessionArchive 和各页面 DataContext 的创建位置。

**断点**　MainWindow 的 `_recordingService =` 和 CreatePage。来回切两次页面，对比 Page 与录制器的对象标识。

**练习**　画一个仅有 6 个方块的依赖图，圈出哪几个对象必须跨页共享。给 Lab 增加一个返回程序集版本的命令。

**常见错误**　在每个页面创建采集器，导致双轮询和离开页面时丢失会话。**追问**　为什么这里手动装配就够用？何时会引入依赖注入容器？

## 2　让一次操作反映在界面上

**先懂**　XAML、绑定、INotifyPropertyChanged、ObservableCollection、ICommand、事件与委托。属性变更与集合变更属于两类通知。

**按序阅读**　[TimelinePage.xaml](../../AIGeekTuner/Views/TimelinePage.xaml) → [TimelineViewModel](../../AIGeekTuner/ViewModels/TimelineViewModel.cs) → [ViewModelBase.SetProperty](../../AIGeekTuner/ViewModels/ViewModelBase.cs) → [HistoryChart.OnRender](../../AIGeekTuner/Controls/HistoryChart.cs)。

**断点**　选择 GPU 温度，停在 SelectedMetric、ReadRangeAsync、Publish、FocusPoint。再按左右方向键，确认只移动游标，不重新读取整份历史。观察坐标转换使用的 UTC 时间和用户看到的本地时间。

**练习**　给统计栏增加「最低值」，复用 MetricHistory.Minimum 和格式化方法。模拟全部缺失时应显示破折号。

**常见错误**　只改字段不触发通知，或用 List 替换后希望控件自动刷新。**追问**　为什么绘图使用一个控件？用 2 万个可视元素会增加哪几类成本？

## 3　复现并发停止时重复保存

**先懂**　async/await、Task、线程池、CancellationToken、lock、UI Dispatcher。异步等待和后台执行不同。取消请求只表示要求操作停止。

**按序阅读**　[TelemetryHub.ProviderReadSlot](../../AIGeekTuner/Services/Telemetry/TelemetryHub.cs) → [TelemetryRecordingService.RunAsync 与 StopAsync](../../AIGeekTuner/Services/Telemetry/Recording/TelemetryRecordingService.cs) → [RecorderLifecycleTests](../../AIGeekTuner.Tests/Services/Telemetry/Recording/RecorderLifecycleTests.cs)。

```powershell
dotnet test AIGeekTuner.Tests -c Release --filter FullyQualifiedName~RecorderLifecycleTests
```

**断点**　运行 ConcurrentStopsAndShutdown_SaveExactlyOnce。GatedHub 的 Release 未放行时看三个等待方，再在 RecordingStore.Save 看 Writes。原先两个 Stop 和退出收尾各保存一次，现在循环只保存一次。

**练习**　把并发停止扩展到 10 个调用。增加一个慢数据源，读完前多次请求，断言 ActiveReads 不超过 1。工具里的 TaskCompletionSource 可以控制先后顺序。

**常见错误**　锁里做磁盘写入、用 Sleep 猜时序、认为 WaitAsync 超时等于原生调用已退出。**追问**　迟到异常由谁观察？硬件 UI 如何合并积压？

## 4　手算覆盖率，再看 SQL

**先懂**　主外键、事务、复合索引、LEFT JOIN、NULL、游标分页、WAL。一帧可以没有指标，指标值 0 则是实际读数。

**按序阅读**　[建表脚本](../../AIGeekTuner/Services/Storage/Timeline/001-telemetry.sql) → [Write 与 AppendSamples](../../AIGeekTuner/Services/Storage/Timeline/SessionDatabase.Write.cs) → [RangeSql](../../AIGeekTuner/Services/Storage/Timeline/SessionDatabase.History.cs) → [数据库图与实验](DATABASE.md)。

```powershell
python -X utf8 scripts/inspect_demo.py
dotnet test AIGeekTuner.Tests -c Release --filter FullyQualifiedName~Storage.Timeline
```

**断点**　在 BrokenSuffix_RollsBackAllRowsAndCanRetry 的失败批次与 tx.Commit 停下。比较第一次成功、第二次失败、重试成功后的样本计数。再看 WalReader_HasSnapshotIsolationAndDoesNotBlockWriter。

**练习**　复制脚本中的只读查询，遮住脚本里的答案，分别计算事件前 30 秒和后 30 秒均值。先用纸笔明确是否包含中心时刻。将 COUNT(*) 换为 COUNT(value)，解释分母错误。再读 EXPLAIN QUERY PLAN。

**常见错误**　把筛选条件放在 LEFT JOIN 后面的 WHERE，意外丢失缺测帧。时间戳相同只按时间分页也可能漏记录。**追问**　为什么存两种时间？删除后文件为何未变小？

## 5　用 HTTP 跟踪一项任务

**先懂**　方法、状态码、JSON 模型、幂等键、鉴权、任务状态机、超时与取消。先按 [后端说明](../../backend/README.md) 安装独立虚拟环境。

```powershell
./backend/.venv/Scripts/python.exe -m pytest backend -q -W error
./scripts/Start-LocalAnalysis.ps1 -Verify
```

**按序阅读**　[C# 匿名投影与轮询](../../AIGeekTuner/Services/SessionAnalysis/QueueAnalysisService.cs) → [请求模型](../../backend/contracts.py) → [HTTP 路由](../../backend/server.py) → [队列](../../backend/jobs.py) → [推理适配器](../../backend/inference.py)。

**断点**　在 EvidenceProjection.From 看设备名如何换成 d1，证据如何换成 i1。在 Python 调试器运行 test_backpressure_and_cancellation，停在 Queue.submit、_start、cancel、_release。不要输出 Authorization 或真实配置。

**练习**　把 workers 改为 2，只改测试构造参数，补足队列边界断言。同键同内容与同键不同内容各发一次，解释 202 与 409。

**常见错误**　把 HTTP 202 当作分析完成，取消后立刻增加运行名额，或启动多进程却仍依赖单份内存映射。**追问**　重启、重放、超时后如何处理旧任务？

## 6　拆开结构、引用与推断

**先懂**　JSON Schema、解析、证据白名单、置信度和安全检查。模型返回值全部是不可信输入。

**按序阅读**　[构造事件证据](../../AIGeekTuner/Services/SessionAnalysis/DiagnosticEvidenceContextBuilder.cs) → [解析器](../../AIGeekTuner/Services/SessionAnalysis/SessionAnalysisJsonParser.cs) → [单次修复](../../AIGeekTuner/Services/SessionAnalysis/OllamaSessionAnalysisService.cs) → [SafetyGuard](../../AIGeekTuner/Services/Safety/SafetyGuardService.cs)。另读 [FaultLogWindow](../../AIGeekTuner/Services/Diagnosis/FaultLogWindow.cs) 与 [日志事实校验](../../AIGeekTuner/Services/Diagnosis/DiagnosticGroundingValidator.cs)。

**断点**　在 ParseFinding、ValidateSessionAsync、SessionsViewModel.PersistAnalysis 观察一次正确引用。再跑 UntrustedResponseTests，观察空引用为什么失败、危险文字何时替换。

**练习**　在 [样本文件](../../AIGeekTuner.Lab/Fixtures/evaluation.json) 中增加一条引用正确、因果越界的声称。比较引用有效率和预置无依据断言占比。用自己的语言说明为什么同一证据不能证明硬件永久损坏。

**常见错误**　用 ID 存在性代替事实蕴含，把模型自评当作准确率。**追问**　为什么只修一次？为什么超时不重发？怎样设计独立人工标注？

## 7　区分单元、集成和端到端

**先懂**　固定夹具、替身、真实边界、回归、测试隔离。断言要描述可观察行为。

**按序阅读**　[离线回放](../../AIGeekTuner/Services/SessionAnalysis/OfflineCase.cs) → [TimelineTests](../../AIGeekTuner.Tests/ViewModels/TimelineTests.cs) → [真实 SQLite 测试](../../AIGeekTuner.Tests/Services/Storage/Timeline/SessionDatabaseTests.cs) → [WindowReview](../../AIGeekTuner.Lab/WindowReview.cs) → [UI Automation](../../scripts/Test-Desktop.ps1)。

**断点**　运行 EvidenceLinks_ResolveOnlySameSnapshot_AndFindExactOlderSession，检查同一证据编号、不同会话为什么不能互用。对比 MockTransport 与真正启动 FastAPI 的测试边界。

**练习**　写一条同时含两个设备同名传感器的测试，故意按显示名分组，先观察失败，再恢复设备键。只在自己的练习分支和临时数据中试验。

**常见错误**　测试路径错误时降低断言、依赖真实配置或用睡眠代替可控信号。**追问**　为什么同一套 WPF 测试要共享 STA？偶发宿主崩溃能否只靠重跑排除？

## 8　量化瓶颈并验证部署

**先懂**　基准预热、P50/P95、分配量与工作集、复杂度、RID、自包含发布、回滚。

**按序阅读**　[AnalyzerBenchmark](../../AIGeekTuner.Lab/AnalyzerBenchmark.cs) → [DatabaseBenchmark](../../AIGeekTuner.Lab/DatabaseBenchmark.cs) → [性能报告](BENCHMARK.md) → [验收脚本](../../scripts/Test-Project.ps1)。

```powershell
dotnet run --project AIGeekTuner.Lab -c Release -- interrupt
dotnet run --project AIGeekTuner.Lab -c Release -- analyzer
dotnet run --project AIGeekTuner.Lab -c Release -- database
```

**断点**　在 Profile 下先测原样耗时，再在 TopEvents.CanEnter、DeleteFinished 和 RecoverInterrupted 中分步调试。子进程中断实验只结束它自己创建的测试子进程。

**练习**　把临时库的批量大小从 250 帧改成 100，保持总量和种子不变，比较吞吐与 P95，再解释多久写一次检查点更合适。不要在调试器暂停时计时。

**常见错误**　挑最快的一次当承诺，把指标行说成用户量，把能在开发机启动说成干净机验收。**追问**　如何区分 CPU、I/O 和锁等待？怎样回退应用且保留新录制？

## 无 AI 自测

关掉工具，尝试独立完成三件事。用两分钟画出一次数据流，手写计算缺失率的 SQL，再为一次迟到响应写失败测试。能做到后再把对应部分写成自己的掌握项。
