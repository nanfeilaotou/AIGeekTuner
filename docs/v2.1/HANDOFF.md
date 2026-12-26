# AIGeekTuner 2.1 · 当前交接

## 目标与边界

小型 Windows 诊断项目。三分钟走完「录制或演示 → 找到异常 → 核对证据 → 查看报告」，能亲自解释 SQL、异步和模型校验。只在项目内开发。禁止上传、推送、合并、真实压力测试、全局安装、改系统和读取用户私有数据。隔离进程使用 AIGEEKTUNER_DATA_DIR，单独的虚拟环境和合成样本。仅在全部保存、清理和验收后按用户指定脚本定时休眠。

## 仓库和恢复

仓库根目录即工作目录。基线与远端 main 均为 6cc7191。当前分支 feature/v2.1-diagnostic-platform，基线可运行版本 2.0。最新提交与未保存变更以 `git log -3 --oneline`、`git status -sb`、`git diff` 为准。接续阅读 PROGRESS、DECISIONS、PLAN 后核对工作区。主要决策、里程碑、换模块及约 20–30 分钟一次更新。

## 架构与进展

MainWindow 组装 WPF 服务。TelemetryHub → TelemetryRecordingService → SessionArchive → SessionsViewModel。新会话的遥测、事件与分析分表，语音缓存仍用文件；TelemetrySessionStore 读取旧 JSON 并提供故障回退。日志诊断走 DiagnosisService。已核对原始任务、版本、工程说明、设计资料、发布配置、隔离开关。

## 已完成与验证

R0–R6 的程序、学习与求职资料、发布包已就绪。最后的程序改动为 d5ba7d2，包体来自 291c464。文件与摘要见 FINAL-REPORT。使用 PowerShell 7.4+，SDK 9.0.315、Desktop Runtime 8.0.28、Python 3.13.7 和 backend/.venv。在根目录运行 `./scripts/Test-Project.ps1 -WithService -Publish -Desktop`，Debug、Release、显式 win-x64 各 1,001 项，pytest 22 项、评测 54 例、HTTP 桌面与只读 SQL 通过。发布后解压独立验证通过，保留原有 2.0 包与校验文件。真实 Ollama 未接通，模拟不可称为真实推理。可见一个屏幕，144 DPI PerMonitorV2。

60 分钟实机 720 帧、5,040 个读数、0 空帧。首轮 900 秒 WPF 录制有 1 空帧，冷启动 15 秒与替身复现 Busy 后调整录制首帧交接。原始 Release 首轮 CLR 异常无法唯一归因，共享 STA 后未再出现。结果与局限分见 BENCHMARK、EVALUATION、TEST-REPORT、KNOWN-ISSUES。

05:30 桌面复验结束。新版实际 900 秒录制 450 帧均有读数，首帧 406 ms，另三次冷启动均未发现空帧。已核对 Windows 自包含包及三组测试结果。

## 最终验收

09:48 真实时钟上限实验已结束，核对 21,600 帧、36 个合成缺失、172,512 个值。首帧交接改动另有最新桌面与协议验收。原始运行数据已清理，统计在 results/recorder-limit.json。

剩余默认队列空闲 900 秒后自动过期的观察，约 10:03–10:04 查看 artifacts/v21/idle-expiry.json。再核对最后回归、报告、Git、进程与临时目录，保留发布产物与独立虚拟环境。完成后运行授权的定时休眠脚本，禁止自行用其他命令切换电源状态。

## 交付检查

- [x] 基线、审计、修复与本地提交
- [x] SQLite、恢复、历史 UI、实际一小时录制、编译发布和校验
- [x] 可选服务联调、离线评测、架构图、学习指南、简历、演示、40 题面试材料
- [x] 录制上限实验与汇总
- [ ] 队列保留期、收尾复核与清理
- [ ] 最终 Git 核查与指定脚本（尚未启动）
