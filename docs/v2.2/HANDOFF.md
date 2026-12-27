# 2.2 · 故障调查与证据回溯

从 5faa374a309d4e71e3c5ef574876954bc6664b41 对齐本地与远端 v2.1，独立工作树 feature/v2.2-evidence-workbench。[v2.2.0](https://github.com/nanfeilaotou/AIGeekTuner/releases/tag/v2.2.0) 从该分支发布，保留 main 与 v2.1 原状。验证使用隔离数据根、合成事件及仓库 venv。真实硬件只作只读采样，推理类型单独记录。

目标是从实际采样推导缺口，让选择、提交、历史报告、引用和导出保持一致，并让本机队列在响应丢失时复用请求。本轮只扩展了同机录制对比。

## 交付状态

- 开发阶段验收的代码为 `223d7193c41acc08da59556d667b5e47ec92ad68`，正式版补充测试记录、下载链接和发布说明。接手先查 `git status -sb`、`git log -3 --oneline`、`git diff`。
- 从发布页取得正式便携包。使用 `./AIGeekTuner.exe --demo` 进入隔离示例。[升级与回退](../RELEASE.md) 说明普通库版本 2 → 4 的备份要求。
- 本轮启动的服务、短测、硬件采集和两轮长测均已结束。无待提交代码，无后台验收任务。保留项目 venv。本机的早期候选包和剩余验收缓存不在交付内容或 Git 中。
- SDK 9.0.315、Desktop Runtime 8.0.28、Python 3.13.7。执行 `./scripts/Test-Project.ps1 -WithService -Publish -Desktop`，Debug、Release、win-x64 各 1,081 项通过，pytest 32 项。再从 Git 导出到中文空目录通过 Release 和 pytest。`./scripts/New-Portable.ps1 -OutputRoot <新目录> -CheckDesktop` 拒绝覆盖同名产物。[包校验](results/portable.json)及[最终报告](FINAL-REPORT.md)。
- 首轮实际交互出现一次 5.97 秒的间隔，后两轮均未复现。无法断定原因。受控写锁能独立复现同步检查点阻塞，保留两种观测的区别。双屏缩放、更多真实数据源、全新系统、硬件故障诊断准确率与远端 CI 尚未确认。

## 关键提交

| 方向 | 入口与验证 |
| --- | --- |
| 基线与交互 | 515dd3a 重测原版。8864658 宽幅曲线，44a8acb 隔离启动，2116dd7 键盘选区，a60de7e 测量分层绘制，后台窗口慢回跳定位到焦点争用。0146a39 统一界面本地时间，导出保留 UTC 毫秒 |
| A · 采集 | ba56ebd 通过受控 Provider、时钟、TelemetryHub、CaptureOnceAsync 采样，移除手写缺口。d05b85d 区分首次出现前未知与整轮失败。8d24b07 枚举 171 个稀疏窗口，692aa18 处理舍入与单位冲突 |
| B · 报告 | 4bd11cc 将 diagnoses 从按 sid 唯一改为按 report_id 追加。c418e36、0657f04 从单指标 UTC 半开区间重算，用户末时刻加一 tick。d13df0e 在一次事务中复核版本，05292cc 保留锚点前、同刻、后，dc2c28b 临时结果不借用旧版本号，8e37a13 对照导出编号 |
| C · 队列 | 2b97d11 复现接单响应丢失，f0139a8 仅用原键和正文找回一次。ac38423 固定超时状态，后台退出后归还执行位。默认排队 20 秒、执行 90 秒、总等待 120 秒。结果过期和服务重启不保证去重 |
| 模型与对比 | 9f2d649 补齐纯提示词格式契约，仅用合成输入做真实推理对照。5e3e4b4、9cf4d10 实现同机两次录制对齐。场景标签只存本机，不入模型和导出 |
| 可靠性 | bf0cb62 复现 SQLite 写锁阻塞，36efb20 至多一批不可变检查点异步写入，终写前等待。23f39fe 首帧通知不等日志落盘。223d719 隔离发布中间目录，检查 PE 调试路径 |

[实验与复现命令](EXPERIMENTS.md) · [同步写入满帧记录](results/record-and-query-before.json) · [异步写入满帧记录](results/record-and-query.json) · [三分钟演示](DEMO.md)

## 视觉路线取舍

| 布局 | 找到事件 → 缩放 → 验证 | 1180 DIP 可见性与键盘 |
| --- | --- | --- |
| A 常开录制列、图表、右侧证据栏 | 录制直接可见，右侧切换事件和报告 | 三列并存，扣除导航后图宽仅约 480，需跨两列 Tab |
| B 顶部录制选择、整宽曲线、下方事件与核对表 | 当前会话直接定位事件，事前、当帧、事后同屏，引用带范围返回 | 实际图表宽约 920 DIP，录制筛选收起，直接聚焦图表，保留键盘逐帧 |

采用 B。沿用 WPF 现有模板与调色资源。参考 ui-reference 中的 Linear 工作区弱化侧栏，Spectrum App Frame 将会话、工具和选区分层，Spectrum Choreography 只对用户动作提供短反馈。借用 Primer 的筛选、长字段和焦点检查思路。专门检查窄窗屏幕边界、减弱动画与连续输入。
