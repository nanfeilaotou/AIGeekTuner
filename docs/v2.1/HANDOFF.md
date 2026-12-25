# AIGeekTuner 2.1 · 当前交接

## 目标与边界

小型 Windows 诊断项目。三分钟走完「录制或演示 → 找到异常 → 核对证据 → 查看报告」，能亲自解释 SQL、异步和模型校验。只在项目内开发。禁止上传、推送、合并、真实压力测试、全局安装、改系统和读取用户私有数据。隔离进程使用 AIGEEKTUNER_DATA_DIR，单独的虚拟环境和合成样本。仅在全部保存、清理和验收后按用户指定脚本定时休眠。

## 仓库和恢复

仓库根目录即工作目录。基线与远端 main 均为 6cc7191。当前分支 feature/v2.1-diagnostic-platform，基线可运行版本 2.0。最新提交与未保存变更以 `git log -3 --oneline`、`git status -sb`、`git diff` 为准。接续阅读 PROGRESS、DECISIONS、PLAN 后核对工作区。主要决策、里程碑、换模块及约 20–30 分钟一次更新。

## 架构与进展

MainWindow 组装 WPF 服务。TelemetryHub → TelemetryRecordingService → TelemetrySessionStore → SessionsViewModel。事件、分析和语音独立存储。日志诊断走 DiagnosisService。已核对原始任务、版本、工程说明、设计资料、发布配置、隔离开关。

## 当前工作与下一步

已完成 R0、R1，见 PROGRESS、TEST-REPORT、AUDIT 和 BENCHMARK。最近业务提交 fbbc8e9。进入 R2，已还原 Microsoft.Data.Sqlite 8.0.34 和 SQLitePCLRaw.bundle_e_sqlite3 3.0.5。下一步是实现 schema、分批事务、查询、恢复、故障测试与基准。R3 打通 WPF 录制 → 查询 → 时间轴 → 诊断，R4 待 R3 稳定后做，后续见 PLAN。SDK 9.0.315 + Desktop Runtime 8.0.28，保留 net8.0-windows。dotnet test AIGeekTuner.Tests -c Release -a x64 单独验证 RID。测试宿主自动隔离，其他实机实例显式指定 AIGEEKTUNER_DATA_DIR。

已复现并修复多次保存、回调、缺测和请求边界等问题。Release 首次 CLR 异常未确定唯一根因，统一 STA 后需最终复验。基准有小样本保存变慢，具体数据见 BENCHMARK。

## 交付检查

- [x] 基线、审计、R1 整改与本地提交
- [ ] 数据库、恢复、回溯及实测
- [ ] 可选服务集成、评测、文档和面试材料
- [ ] 发布、最终回归、截图、报告、隐私检查、临时数据与进程清理
- [ ] 最终 Git 状态、用户指定休眠脚本（尚未启动）
R2 的 SessionDatabase 分文件位于 Services/Storage/Timeline。基础存储测试通过，尚未接入 WPF。接着做查询、保留、恢复、JSON 兼容和实测。
