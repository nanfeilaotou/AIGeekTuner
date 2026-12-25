# 40 道可用代码回答的面试题

先看问题，用自己的话回答，再看右栏。面试时只选你实际读过、验证过的实现。下面“项目实现”指仓库里的应用逻辑，不证明个人独立编写。2.1 的代码、测试与材料由 AI 辅助产出，建议把你亲手复现和修改的部分单独记录。

## 一、基础开发和 Windows 客户端

入口在 [MainWindow](../../AIGeekTuner/Views/MainWindow.xaml.cs)、[页面导航](../../AIGeekTuner/Services/Navigation/FrameNavigationService.cs)、[硬件视图模型](../../AIGeekTuner/ViewModels/HardwareInfoViewModel.cs) 与 [实时图表](../../AIGeekTuner/Controls/HistoryChart.cs)。运行 `dotnet test AIGeekTuner.Tests --filter FullyQualifiedName~Views` 核对窗口契约。

| 问题 | 可以怎样回答 | 源码与可复现追问 |
| --- | --- | --- |
| 01 为什么选择 WPF？ | 项目需要 Windows 硬件、事件日志和桌面交互，原有 C# 采集器和测试可以复用。代价是客户端绑定 Windows。 | MainWindow.CreatePage。若未来做 Web，只抽哪些逻辑？试着区分 TelemetrySessionAnalyzer 和 HistoryChart。 |
| 02 MVVM 到底分了什么？ | View 负责 XAML、焦点与绘图，ViewModel 持有选择、命令与状态，服务读写数据。窗口构造函数负责组装依赖。 | TimelineViewModel.SelectedMetric → ReadRangeAsync。若把 SQL 放在 SelectionChanged 中，怎样单测迟到结果？ |
| 03 为什么更新字段后 UI 不一定变？ | 属性通常要发 PropertyChanged。集合增删与集合引用替换是不同事件。计算属性也要显式通知。 | ViewModelBase.SetProperty、TimelineViewModel.Publish。增加一个最低值字段并验证通知。 |
| 04 为什么使用 record？ | 遥测事实可用值语义表达，with 方便创建完成态。但它是浅复制，内部可变列表仍可共享。 | TelemetryRecordingSession 与 TelemetryRecordingSnapshot。为什么 UI 不能直接遍历正在追加的 Samples？ |
| 05 为什么会发生内存滞留？ | 长生命周期发布者持有事件委托，委托可能引用短生命周期页面。导航时不解除订阅，旧页可能无法回收。 | SettingsPage.Unloaded 与 HardwareInfoViewModel.Dispose。切页 100 次应检查哪些引用？ |
| 06 同型号两块盘如何区分？ | 聚合键包含设备身份与指标，不能依赖展示名。跨源证据不足时保留不同身份，代价是可能重复展示。 | TelemetryDeviceReconciler、SameDisplayName_DoesNotMergeTwoDisks。把两块盘都命名为 SSD 试一次。 |
| 07 为什么不用每点一个控件？ | WPF 需要维护视觉树、布局、输入命中和渲染。单个 FrameworkElement 按预算绘制几何，输入只移动游标。 | HistoryChart.OnRender 和 FocusAt。画 2 万帧时如何保证尖峰还在？ |
| 08 只测 150% 缩放够吗？ | 不够。已测一个活动屏幕 144 DPI、最小与正常窗口，还有主题切换。移动到不同 DPI 的显示器和干净机器仍需单独验收。 | scripts/Test-Desktop.ps1。为什么 96 DPI RenderTargetBitmap 不能证明真实跨屏效果？ |

## 二、异步、资源与故障恢复

阅读 [TelemetryHub](../../AIGeekTuner/Services/Telemetry/TelemetryHub.cs)、[录制器](../../AIGeekTuner/Services/Telemetry/Recording/TelemetryRecordingService.cs)、[协调器](../../AIGeekTuner/Services/Telemetry/LiveTelemetryCoordinator.cs)。实验入口是 [生命周期回归](../../AIGeekTuner.Tests/Services/Telemetry/Recording/RecorderLifecycleTests.cs) 和 `dotnet run --project AIGeekTuner.Lab -c Release -- interrupt`。

| 问题 | 可以怎样回答 | 源码与可复现追问 |
| --- | --- | --- |
| 09 Task.WhenAll 会让慢来源消失吗？ | 它等待各个等待任务完成。每个 Provider 自己有等待期限和异常隔离，整体仍可能等到最慢来源的期限。 | TelemetryHub.ReadAsync。一个来源卡住 8 秒，1 秒采样设置能保证每秒都有帧吗？ |
| 10 超时与取消有何区别？ | 超时可以只结束调用方等待，取消令牌需要底层配合。正在运行的原生读取不一定能立刻终止。 | ProviderReadSlot.ReadWithinDeadlineAsync。忽略取消的替身为什么下一轮返回 Busy？ |
| 11 如何防止旧任务不断堆积？ | 每个来源只有一个在途槽位。旧任务结束时观察异常并按引用释放，不让旧回调清除新任务。 | ObserveAndRelease。连续请求 5 次，断言底层最大并发仍为 1。 |
| 12 录制和展示会重复采样吗？ | 正常轮询由协调器负责，录制时复用采样事件。模式变化检查当前所有者，手动刷新也避开旧的独立读取器。 | ModeForNextCapture、OnRecorderSample、LiveDashboardTests。若切换发生在读请求中途呢？ |
| 13 什么叫背压？ | 生产快于消费时要限定待处理工作。周期循环串行采集和写入，慢时降低实际频率。UI 只保留最新待绘帧，统计仍消费每帧。 | RunAsync、QueueSnapshot。界面遗漏了中间峰值，为什么最终报告仍保留？ |
| 14 真实修过的并发错误是什么？ | 两次停止加退出会把同一会话保存三次。现在只有采样循环收尾，所有等待方共享该任务，存储尚未完成时拒绝下一轮。 | ConcurrentStopsAndShutdown_SaveExactlyOnce。为什么仅在 Save 上加锁仍会写三次？ |
| 15 进程突然退出能恢复多少？ | 只恢复最后提交的批次。实验第 10 帧结束进程，恢复 8 帧，并标记中断，再次恢复 0 份。不能承诺断电零丢失。 | RecorderExperiment.Interrupt。为何不用当前重启时间作结束时刻？ |
| 16 如何避免误恢复另一个实例？ | 活跃录制持有按会话命名的独占句柄。尝试恢复先取得租约再复核状态，另一实例仍占用时跳过。 | AcquireLease、RecoverInterrupted。若仅按最后心跳判断，电脑睡眠后会怎样？ |

## 三、数据库与性能

先读 [ER 图和 SQL](DATABASE.md)、[真实文件测试](../../AIGeekTuner.Tests/Services/Storage/Timeline/SessionDatabaseTests.cs) 与 [基准](BENCHMARK.md)。自己执行 `python -X utf8 scripts/inspect_demo.py` 以及 `dotnet run --project AIGeekTuner.Lab -c Release -- database`。

| 问题 | 可以怎样回答 | 源码与可复现追问 |
| --- | --- | --- |
| 17 为什么选 SQLite？ | 单机应用写入者少，需要按时间和设备筛选、事务、关联和重启恢复。嵌入式数据库无需部署服务，但写并发有上限。 | SessionDatabase.Open。多个设备同时写远程库时哪些假设会失效？ |
| 18 一条记录是什么？ | samples 表一行表示一次采集，metric_samples 一行表示一个有效值。signals 保存来源和设备信息。百万条指标不等于百万帧。 | 001-telemetry.sql。100 路每 2 秒采一次，1 小时理论 18 万个值，实际会受缺测影响。 |
| 19 为什么不直接把一帧存成 JSON？ | 需要按设备、来源和时间段取值，关系行便于索引与关联。结构复杂但只整份展示的摘要和报告仍可用 JSON。 | Write.AppendSamples。若查询总是完整导出，哪种设计可能更合适？ |
| 20 主键和外键分别解决什么？ | 复合键避免同一帧重复写同一信号，外键阻止读数指向不存在的帧或来源。应用仍要保证信号代表正确设备。 | ForeignKeysAndAtomicEvidence。关闭外键检查会产生哪些孤儿数据？ |
| 21 如何让检查点原子提交？ | 同一事务内写新帧、指标、事件和已提交数量，末尾统一提交。任一行失败应回到旧进度。 | BrokenSuffix_RollsBackAllRowsAndCanRetry。若进度先成功、数据失败，重试会漏掉什么？ |
| 22 WAL 允许任意并发写吗？ | WAL 适合一个写者与多个读者重叠，读事务有自己的快照。写者仍会竞争写锁，长读事务可能阻碍回收 WAL。 | WalReader_HasSnapshotIsolationAndDoesNotBlockWriter。为什么第二次查询还看不到新会话？ |
| 23 为什么时间索引按这个顺序？ | 先固定 sid，再对 at_utc 做范围扫描，seq 保证同一时间顺序。索引额外占用空间，写入时也要维护。 | RangeSql、EXPLAIN。短窗口百万行 P95 约 1.34 ms，全范围是否也更快？实测没有。 |
| 24 为什么用游标分页？ | 按开始时间与 ID 联合倒序，下一页严格小于上一页末行。并发插入较新会话时不容易重复读取，代价是不直接跳到第 N 页。 | SessionDatabase.Page。构造 23 条同一时刻的会话，看看只按时间会丢哪些。 |
| 25 LEFT JOIN 为什么必要？ | 缺测帧也需要被计数。用 COUNT(*) 统计所有帧，用 COUNT(value) 统计有效读数。若把右表条件写错，缺测帧会消失。 | inspect_demo.py 的 COVERAGE。用六个缺测点分别除以 361 和 61。 |
| 26 删除性能如何改善？ | 初版按帧级联删除。改为先在同一事务批删对应 sid 的读数，再级联删除其余记录。200 万行实验约 15.26 秒降到 3.07 秒。 | DeleteFinished。为何不能分两次提交？为何磁盘文件没立即缩小？ |
| 27 如何升级和兼容旧库？ | application_id 区分本应用，user_version 决定迁移顺序。迁移与版本一起提交，遇到未知高版本拒绝写入。旧文件显式导入且不覆盖同 ID。 | FailedMigration_RollsBackDdlAndVersion。如何模拟第二段 DDL 冲突？ |
| 28 P95 和平均值分别会漏掉什么？ | 平均值容易平滑尖峰。最近秩 P95 在排序后取第 ceil(0.95n) 个，仍看不到所有尾部。两者都无法推断缺口期间的数值。 | PercentileNearestRank、MetricHistory.Build。三条样本的 P95 为什么等于最大值？ |

## 四、后端与 AI 应用

对照 [C# 适配器](../../AIGeekTuner/Services/SessionAnalysis/QueueAnalysisService.cs)、[Python 队列](../../backend/jobs.py)、[接口测试](../../backend/test_server.py) 与 [评测说明](EVALUATION.md)。执行 `./scripts/Start-LocalAnalysis.ps1 -Verify` 后再回答。

| 问题 | 可以怎样回答 | 源码与可复现追问 |
| --- | --- | --- |
| 29 为什么单独做 FastAPI？ | 用一条可选路径练习 HTTP 协作，把排队、取消和本机推理与桌面解耦。默认保留纯桌面使用，服务不开也能看历史和离线回放。 | server.py 的 create_app。为什么服务不直接读写客户端 SQLite？ |
| 30 POST 为什么返回 202？ | 请求被接受时推理可能尚未完成。客户端保存任务 ID，轮询状态，仅在成功后取结果。服务异常时明确提示，不自动改走付费接口。 | QueueAnalysisService.AnalyzeAsync。提交成功后连接断掉，是否能直接认定任务失败？ |
| 31 幂等键如何使用？ | 相同键与相同规范化请求体复用任务，相同键不同内容返回 409。映射仅存于本进程保留期内，当前客户端每次新操作生成新键。 | Queue.submit、test_fixture_contract_idempotency_and_logs。网络重试时应复用哪个键？ |
| 32 队列满或取消怎么办？ | 默认一个运行、四个等待，超限返回 429。排队取消直接移除，运行中的任务等待实际结束回调释放槽位。 | Queue.cancel、_release、[真实回环实验](results/queue-burst.json)。若取消发生在协程开始前，谁来更新终态？ |
| 33 什么数据跨越了边界？ | 可选服务只收数值、枚举、相对时间与临时编号。普通直连可能发日志、描述和上下文，取决于用户配置。两条路径不能笼统说成全离线。 | EvidenceProjection.From、Projection_UsesOnlyAliasesMetricsAndRelativeTimes。为什么不在 URL 中放凭据？ |
| 34 引用校验与防幻觉有什么差距？ | 日志 Fact 要求来源与逐字原文匹配。会话发现要求 ID 存在于当前输入。两者都无法证明结论一定成立。 | DiagnosticGroundingValidator、SessionAnalysisJsonParser。展示 tdr-overclaim，再问哪一步能判断语义？ |
| 35 为什么只修复一次？ | 格式或引用错误可能通过校正恢复。限制次数便于控制延迟和费用，鉴权、连接、取消不靠反复请求解决。 | AnalyzeCoreAsync、Repair_SecondTransportFailure_ReportsBothAttemptsWithoutLeaking。首次失败后切换 Provider 会改变修复目标吗？ |
| 36 为什么还要本地安全规则？ | 模型的危险建议可能出现在不同字段。显示、归档、语音与导出前要复核。关键词有局限，良性否定句也可能误拦。 | SafetyGuardService.ValidateSessionAsync、UntrustedResponseTests。安全规则误报与漏报如何分别评估？ |
| 37 如何处理长日志与提示注入？ | 限定输入长度，保留首尾和部分原始错误行。单独检查每条引用是否在一个连续片段内。提示词将数据标为不可信，队列路径不接收事件自由文本。 | FaultLogWindow、DiagnosticGroundingTests。为什么不能引用“日志已截断”标签？提示词能否单独保证安全？ |
| 38 54 条样本能说明准确率吗？ | 不能。固定回复刻意含错，验证程序的结构、引用、修复和安全规则。真实推理必须另选模型、冻结输入，独立标注并报告样本和局限。 | Evaluation.Run。9/9 拦截与 1/5 误报的分母分别是什么？330 个耗时样本测了哪段代码？ |

## 五、项目经历与个人贡献

| 问题 | 可以怎样回答 | 源码与可复现追问 |
| --- | --- | --- |
| 39 项目里最想复盘的错误是什么？ | 选一个自己复现过的案例，按症状、控制变量、错误归因、修复和回归讲。建议先做并发三次写入，再做缺口分母错误。 | 对比 16bfc0a 与 59ec9bf 的录制器，解释为什么要把所有权移到循环。面试官可能要求现场写最小版本。 |
| 40 哪些部分是你写的？ | 按事实拆成既有代码、AI 辅助变更、本人复核与本人独立练习。没有做过的实验不要讲成亲历。可以明确说使用 AI 辅助开发，并用测试或现场推导说明自己的掌握程度。 | 打开 git log 和自己的练习提交。若拿掉 AI，能否写出范围查询、取消流程和一条失败测试？ |

## 贡献边界速查

| 层次 | 本仓库实际使用 | 面试时要能解释 |
| --- | --- | --- |
| 第三方或系统提供 | WPF、WMI、DXGI、LibreHardwareMonitor、SQLite 引擎、Microsoft.Data.Sqlite、FastAPI、Pydantic、HTTPX、Uvicorn、xUnit、pytest、模型推理 | 由库提供什么能力、故障时如何降级。不能声称自行实现数据库引擎或训练了模型 |
| 项目逻辑 | 来源选择与去重、批次进度、会话租约、查询与抽稀、关联证据、队列状态机、匿名投影、引用校验、报告与回归工具 | 选 2–3 个模块亲自调试，解释输入、状态、边界和测量方法 |
| 本轮 AI 辅助产出 | 2.1 的设计、编码、自动化验证和文档初稿 | 阅读关键 diff，重做一个实验，保存自己手写的练习与复盘。在此之前不应自称独立完成全部实现 |
