# 2.2 · 故障调查与证据回溯

从 5faa374a309d4e71e3c5ef574876954bc6664b41 对齐本地与远端 v2.1，独立工作树 feature/v2.2-evidence-workbench。只做本地分阶段提交，不合并、不推送、不发布，不接触私有数据、系统设置和其他软件。所有验证使用隔离数据根、合成事件及仓库 venv。真实硬件只作只读采样，推理类型单独记录。

目标是从实际采样推导缺口，让选择、提交、历史报告、引用和导出保持一致，并让本机队列在响应丢失时复用请求。先做基线和可操作的曲线工作区，再逐项落地检测、范围快照与迁移、报告、队列、视觉复审和实验。稳定后只选一项扩展。

## 接手

- 先核对 git status -sb、git log -3 --oneline、git diff。稳定基线 5faa374，根目录原工作树与旧包保留。
- 基线命令为 dotnet test -c Release、dotnet run -c Release --project AIGeekTuner.Lab -- review <空目录>、./scripts/Test-Desktop.ps1 -CheckSql。完整回归 ./scripts/Test-Project.ps1 -WithService -Publish -Desktop。
- 已确认测试模块和 Lab 自建临时根，子进程继承 AIGEEKTUNER_DATA_DIR。Windows SDK 9.0.315、Desktop 8.0.28、Python 3.13.7。基线编译成功。当前的短时测试均由各自脚本创建、回收，未启动常驻任务。
- 本轮重新运行 2.1 Release 1,001 项、pytest 22 项，--demo UI Automation 与 SQL 正常，单屏 144 DPI。Lab review 已采集同条件原图，database 百万行 60 秒 P95 0.766 ms。新增 Lab cursor 逐帧测量，3 次各 361 次移动均重建 361 次曲线，详见 results。测量的是窗口内的 UI 线程工作，并非显示帧率。
- A 已复现并修复。清空原版演示预设事件后再分析原始帧，TopEvents 为空。现在示例从受控 Provider、时钟走 TelemetryHub 和 CaptureOnceAsync。SamplingGaps 按首次读数建立预期，按真实帧合并设备、指标或整轮缺口，帧间停顿单列。摘要及投影保留时间和来源，旧示例保留 v1 ID，v2 种子不覆盖。
- 通过 342 项相关 xUnit、23 项 pytest、54 例离线回放、WPF → 回环队列、--demo 桌面与 SQL。两组反例通过。无后台实验。稳定提交 ba56ebd。
- 已落地宽幅调查页、录制检索、三例切换、明暗主题、分层游标、拖选吸附、时间轴快键和短动效。越界跳转曾复现温度名配使用率旧图，改为先解析目标再查询，只展示匹配结果或空态。42 项界面与时间线测试、Lab review、窗口 SQL 验证通过。实测深色日期编辑不可读、整分轴标少 1 秒，已修复并复看。
- B 进行中。历史页里程碑 8864658。已确认 002-evidence.sql 按 sid 唯一。范围用 AnalysisRange，限选定的设备、指标与单位，UTC 左闭右开，用户末时刻 +1 tick。已做 003 迁移，整段/范围每次追加版本；旧入口按 report_id 取最新整段，旧报告原文保持不变。三个迁移/事务与 25 个存储/时间线测试已过。下一步以原始选区生成事实和证据，接到多报告、反例回放限制、导出与 UI，再做 C、对照试验和发布。暂未生成新包，无后台测试。

## 视觉路线草案

| 布局 | 找到事件 → 缩放 → 验证 | 1180 DIP 可见性与键盘 |
| --- | --- | --- |
| A 常开录制列、图表、右侧证据栏 | 录制直接可见，右侧切换事件和报告 | 三列并存，扣除导航后图宽仅约 480，需跨两列 Tab |
| B 顶部录制选择、整宽曲线、下方事件与核对表 | 当前会话直接定位事件，事前、当帧、事后同屏，引用带范围返回 | 预期图宽约 920，录制筛选收起，直接聚焦图表，保留键盘逐帧 |

采用 B。沿用 WPF 现有模板与调色资源。参考 ui-reference 中的 Linear 工作区弱化侧栏，Spectrum App Frame 将会话、工具和选区分层，Spectrum Choreography 只对用户动作提供短反馈。借用 Primer 的筛选、长字段和焦点检查思路。专门检查窄窗屏幕边界、减弱动画与连续输入。
