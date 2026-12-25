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

## 正在验证

- 05:13:33 启动修复后的实际 WPF 实验，预计 05:29 检查 artifacts/v21/desktop-fixed.json、desktop-fixed.log、desktop-fixed.pid。记录前后对比。
- 03:48:03 启动并持续监控真实时钟 1 秒间隔、8 路合成指标，目标 21,600 帧自动停止，预计 09:49 结束。检查 artifacts/v21/stability.json、stability.log、stability.pid。只保存统计。此进程基于上限实验开始时的构建；最新界面、采样交接等另外复验。不要重启、提前删除目录或提前休眠。
- 实验完成后检查进程退出，补充 BENCHMARK、FINAL-REPORT、PROGRESS 和本文件，清除本轮隔离临时产物，保留发布目录、ZIP、SHA256 及虚拟环境。最后核查 Git 并遵循指定休眠流程。仅使用用户明确给出的外部脚本，不把个人路径写入仓库。

## 交付检查

- [x] 基线、审计、修复与本地提交
- [x] SQLite、恢复、历史 UI、实际一小时录制、编译发布和校验
- [x] 可选服务联调、离线评测、架构图、学习指南、简历、演示、40 题面试材料
- [ ] 桌面复验与时长上限实验、汇总、进程退出与临时数据清理
- [ ] 最终 Git 核查与指定脚本（尚未启动）
