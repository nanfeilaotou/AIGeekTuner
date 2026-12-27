# 四个可复查的实验

在 Windows x64 的仓库根目录使用 PowerShell 7.4+ 与 .NET 8 桌面开发环境。前三项只用隔离目录和合成输入。第四项列出只读结果和单独的付费入口，默认测试从不访问模型。

## 1 · 同一百万行，为什么短查询和全程扫描不同

```powershell
dotnet run --project AIGeekTuner.Lab -c Release -- windows 250
```

[DatabaseBenchmark.PairedQueries](../../AIGeekTuner.Lab/DatabaseBenchmark.cs) 用固定种子 20261226 建立 10,000 帧 × 100 个虚拟设备的历史库。SQLite 在线备份产生相同数据，在副本移除 `samples_by_time`。两份库都保留读数表主键与信号索引。对每个窗口，调用同一条 [Range](../../AIGeekTuner/Services/Storage/Timeline/SessionDatabase.History.cs) 路径，核对总数、均值、峰值、P95 和抽稀点。每档先单列首次读取，再预热 5 对，测量 50 对，随机排列且两边各先执行 25 次。

| 窗口 | 有时间索引 P50 / P95 毫秒 | 去掉索引 P50 / P95 毫秒 | 有索引更快 |
| --- | ---: | ---: | ---: |
| 60 秒，右端不含 | 0.752 / 0.839 | 1.113 / 1.200 | 50/50 |
| ±30 秒，含首尾，共 61 帧 | 0.746 / 0.834 | 1.112 / 1.221 | 50/50 |
| 全程 10,000 帧 | 24.875 / 27.475 | 25.585 / 31.618 | 38/50 |

[原始计划与配对值](results/windows-250.json) 中，有索引时按 sid 与时间范围做覆盖索引查找，移除后按会话扫描帧并使用临时 B 树排序。61 帧的当前线程分配中位数分别为 31,008 和 31,048 字节。主库文件 46,129,152 字节，批次边界 WAL 峰值 3,806,912 字节。并发读者做 39 次一致性检查，P95 为 5.30 毫秒，未发现半个批次。

**可以自己改**　把末尾的 250 改为 [50](results/windows-50.json) 或 [500](results/windows-500.json)。比较写入总耗时、每批延迟和读取分布。三档写入约 4.19 / 3.20 / 3.74 秒（50 / 250 / 500）。每档仅建立一次库。500 帧一批时全程读取的有索引 P95 反而更慢，39.40 对 28.93 毫秒。保留短窗索引。批大小是实验参数，实际录制仍优先保证中断后可恢复的进度。

每次查询含开启短连接、读取、统计与抽稀，不含 WPF 布局。未清空操作系统缓存，首读含运行时预热，不能据此推算磁盘冷启动。

**写锁会影响采样吗**　用 `dotnet run --project AIGeekTuner.Lab -c Release -- hold-writer` 做配套检查。另一连接在首帧附近持有 SQLite 写事务 1.3 秒。合成录制每 200 毫秒读一次，16 帧自动结束。这个间隔只用于实验。

| 三次独立录制 | 持锁时已采帧数 | 各次最长帧间隔 | 最终入库 |
| --- | --- | --- | --- |
| [采样循环同步写入](results/hold-writer-before.json) | 1、1、1 | 1,602、1,601、1,600 ms | 每次 16 帧 |
| [至多一批异步写入](results/hold-writer-after.json) | 7、7、7 | 209、213、215 ms | 每次 16 帧 |

[复现程序](../../AIGeekTuner.Lab/RecorderExperiment.cs) 与[录制器](../../AIGeekTuner/Services/Telemetry/Recording/TelemetryRecordingService.cs) 分别见 bf0cb62、36efb20。写入慢时，采样按原时钟继续，下一批依据库内进度补交。代价是内存多保留一份结构共享的索引，停止时要等当前写入结束。异常退出仍可能丢失未提交的尾部。此对照能单独复现写锁影响，无法证明某次真实硬件采样延迟由写锁造成。

**录满后回读**　`dotnet run --project AIGeekTuner.Lab -c Release -- record-and-query --limit` 约需三小时。省略 `--limit` 可在约五秒内跑完 24 帧的同类检查。[并发实验](../../AIGeekTuner.Lab/ConcurrentRecording.cs)使用两块同名虚拟 GPU，按真实时钟每 500 毫秒读取，期间交替查询先前的录制、保存新报告、重开旧版本并尝试恢复活跃录制。

| 实测 | [同步 a0d3e53](results/record-and-query-before.json) | [异步 36efb20](results/record-and-query.json) |
| --- | ---: | ---: |
| 实际保存帧数 | 21,600 | 21,600 |
| 检查次数 / 报告数 | 723 / 39 | 720 / 38 |
| 总耗时（含最终检查） | 10,856.34 秒 | 10,807.83 秒 |
| 读取进度与选区 P95 | 5.15 ms | 4.70 ms |
| 采样间隔 P95 / 最大值 | 未记录 | 512.2 / 522.6 ms |

每 1,200 帧中有 6 帧只缺第二台 GPU，另有 1 帧整轮为空。两轮回读均为 21,474 个有效使用率读数，含 18 个零值。两次实测部分重叠，机器还有其他活动，检查次数取决于结束时间。不能从这组耗时差单独估计写入提速。写锁影响以上面的受控实验为准。

## 2 · 鼠标移动是否需要重画曲线

```powershell
./scripts/Measure-Cursor.ps1 -Rounds 3
```

脚本需要含提交 `515dd3a` 的 Git 历史和可交互桌面。它只将旧版源码解到临时目录，保留旧绘图实现，统一两侧测量程序、图表尺寸与第 244 秒的真实零值输入。先核对 361 帧的摘要完全相同，再比较两个版本。[CursorExperiment.Measure](../../AIGeekTuner.Lab/CursorExperiment.cs) 经过 48 次预热后逐帧固定游标，每次要求命中正确原始时刻和缺口。三个进程分别计算分位数，下表取三轮中位数。

| 1180×760 窗口，678×230 DIP 图表 | 旧 | 新 |
| --- | ---: | ---: |
| 361 次移动造成的曲线重建 | 361 | 0 |
| UI 线程本段托管分配 | 43,690,368 B | 3,184,016 B |
| 单次处理 P50 / P95 | 483.2 / 542.5 μs | 36.9 / 51.1 μs |
| 首次进入空时间线 | 100.1 ms | 34.2 ms |
| 首次生成示例 | 108.0 ms | 182.5 ms |
| 首次从报告返回 | 41.5 ms | 44.0 ms |

本表为 48183ed 的复测。命令加 `-CapturePairs` 可以在同一批输入下另存两个版本自然布局的截图。[原始 2.1](screens/before.png) 在第 244 秒的使用率仍为低值。[对齐输入的旧版](screens/before-aligned.png) 与[改后页面](screens/timeline-light.png) 该帧均为 0%。

[原始计时](results/cursor-paired.jsonl) · [绘图与命中代码](../../AIGeekTuner/Controls/HistoryChart.cs)。旧版游标变更触发 AffectsRender。现在曲线、游标和引用高亮分层，移动不查数据库。测量覆盖 FocusAt、绑定、UpdateLayout 和绘制命令，不等同显示帧率。新示例经过真实录制链路，回跳重新校验报告版本，这两项耗时有所增加。

**反例**　第一次改造后，未激活窗口的回跳曾耗时约 170 毫秒。关动画后仍慢，分段观察发现耗时集中在获取键盘焦点。现在只在用户仍处于该窗口、焦点未被移走时聚焦。[排查记录](results/focus.json)。可把 Rounds 改为 1 做快速验证。只有当前源码时可单跑 `dotnet run --project AIGeekTuner.Lab -c Release -- cursor`，此时采用当前布局自然宽度。

## 3 · 服务已经接单，客户端没有收到编号

先按 [后端说明](../../backend/README.md) 创建隔离虚拟环境，再执行以下命令。

```powershell
./scripts/Start-LocalAnalysis.ps1 -ProbeLoss
```

[QueueLossExperiment](../../AIGeekTuner.Lab/QueueLossExperiment.cs) 在客户端收到第一个真实 HTTP 202 后丢弃响应并模拟连接中断。输入是固定合成录制。桌面传输层和 Python 服务真实运行，推理使用固定回放。

| 指标 | [原实现](results/queue-loss-before.json) | [改后](results/queue-loss-after.json) |
| --- | ---: | ---: |
| 用户提交动作 | 2 | 1 |
| 不同请求正文 | 1 | 1 |
| 不同键 / 任务数 | 2 / 2 | 1 / 1 |
| 服务完成数 | 2 | 1 |

原实现第一次报错，实验模拟用户重新提交。[新客户端](../../AIGeekTuner/Services/SessionAnalysis/QueueAnalysisService.cs) 持有同一键和序列化正文，最多一次仅找回重试。[服务端](../../backend/jobs.py) 正常接单一次、复用一次，模拟推理计数为 1。代价是首次响应丢失后多一次本机请求。任务过期或服务重启后找回失败，不能保证跨重启去重。按键取消从不创建任务。默认保留期实测 [901.1 秒](results/idle-expiry.json)，引入超时修复后[复测 901.0 秒](results/idle-expiry-current.json)，查询、重试和取消均返回 404。

**取消与超时**　[实测记录](results/queue-cancel.json) 使用 C# 客户端、Uvicorn 和延迟返回的合成推理。未收到编号时按键取消，运行中按编号取消，已完成时保留服务原状态。启用默认时限，客户端分别在 20.54 秒和 90.70 秒读到排队与执行超时，包含轮询延迟。ac38423 修复了适配器吞掉取消后返回成功的情况，终态先固定，执行位待清理完才释放。可用 `./backend/.venv/Scripts/python.exe -m pytest backend/test_server.py -k "timeout or overdue or expired"` 快速验证同类边界，单元测试使用缩短的时限。

**可以自己改**　在 [test_loopback.py](../../backend/test_loopback.py) 的 create_app 调用加 `waiting=2`，先观察原有容量断言为何失败。保持一个执行位时，11 次不同键的后续提交应有 2 次排队、9 次拒绝。改回默认 4 个等待位可重现[原始并发结果](results/burst.json)。并发实验只测 Python HTTP，桌面端跨语言验收另用 `./scripts/Start-LocalAnalysis.ps1 -Verify`。

## 4 · 真实 Flash 小样为何两次都过不了解析

[改前](results/model-before.json) 与 [改后](results/model-after.json) 均使用 deepseek-v4-flash、PromptOnly、合成输入、串行请求、单次输出预算 2,048 tokens，每组至多一次修复。调用过真实 API，未测真实故障诊断正确率。

| 合成输入 | 改前首次 / 修复 | 补充字段约束后 |
| --- | --- | --- |
| 有事件，GPU 读数缺失 | 结构失败 / JSON 失败 | 首次通过 |
| 故障发生前 31 帧 | 结构失败 / 结构失败 | 首次通过 |
| 有事件且当帧为 0、无事件有缺测、全空各一例 | 未测 | 三例首次通过，其中零值例触发本地安全复核替换 |

[服务实现](../../AIGeekTuner/Services/SessionAnalysis/OllamaSessionAnalysisService.cs) 之前在纯提示词模式下没有把结构定义传到模型。现在纯提示和 JSON 对象模式复用原来的 Schema 字段、枚举与引用约束，不改变用户选择的传输协议。代价是输入更长。关于 JSON 对象模式可参照 [DeepSeek 的格式说明](https://api-docs.deepseek.com/zh-cn/guides/json_mode/)。

[实验程序](../../AIGeekTuner.Lab/ModelExperiment.cs) 只记录合成案例名、结构与引用校验、请求计数、耗时和过滤标志，不保存回复原文。样本没有独立人工标注，5 次通过只说明返回格式和引用满足程序检查。线上响应会变化。证据来自提交 0e000a2 与 9f2d649，后续增加的锚点三段统计另用离线与 HTTP 回归覆盖。

**免费验证**　执行 `dotnet test AIGeekTuner.Tests -c Release --filter FullyQualifiedName~TextOnlySchema` 检查首次请求与修复请求是否都携带约束。只有主动决定调用付费接口、且当前配置为官方 Flash 时才运行 `dotnet run --project AIGeekTuner.Lab -c Release -- deepseek-sample --allow-paid pair`。pair 两例，all 五例，均使用独立合成库。
