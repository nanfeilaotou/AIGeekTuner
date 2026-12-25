# AIGeekTuner 2.1 · 当前交接

## 目标与边界

小型 Windows 诊断项目。三分钟走完「录制或演示 → 找到异常 → 核对证据 → 查看报告」，能亲自解释 SQL、异步和模型校验。只在项目内开发。禁止上传、推送、合并、真实压力测试、全局安装、改系统和读取用户私有数据。隔离进程使用 AIGEEKTUNER_DATA_DIR，单独的虚拟环境和合成样本。仅在全部保存、清理和验收后按用户指定脚本定时休眠。

## 仓库和恢复

仓库根目录即工作目录。基线与远端 main 均为 6cc7191。当前分支 feature/v2.1-diagnostic-platform，基线可运行版本 2.0。最新提交与未保存变更以 `git log -3 --oneline`、`git status -sb`、`git diff` 为准。接续阅读 PROGRESS、DECISIONS、PLAN 后核对工作区。主要决策、里程碑、换模块及约 20–30 分钟一次更新。

## 架构与进展

MainWindow 组装 WPF 服务。TelemetryHub → TelemetryRecordingService → TelemetrySessionStore → SessionsViewModel。事件、分析和语音独立存储。日志诊断走 DiagnosisService。已核对原始任务、版本、工程说明、设计资料、发布配置、隔离开关。

## 当前工作与下一步

R0 基线与审计。先检查录制关闭、落盘恢复、并发、隐私与主线程。R1 加回归用例后修复。后续 R2–R6 见 PLAN。SDK 9.0.315 + Desktop Runtime 8.0.28，保留 net8.0-windows。dotnet restore 与 Debug 构建已通过，其余待验证。测试使用仓库下 artifacts/v21 隔离目录。

## 交付检查

- [ ] 基线、审计、整改和各阶段本地提交
- [ ] 数据库、恢复、回溯及实测
- [ ] 可选服务集成、评测、文档和面试材料
- [ ] 发布、最终回归、截图、报告、隐私检查、临时数据与进程清理
- [ ] 最终 Git 状态、用户指定休眠脚本（尚未启动）
R0 结束，基线参见 TEST-REPORT、AUDIT 与 results/analyzer-before.json。R1 先修实际 RID 源码查找和 STA 生命周期，再修录制、I/O 与请求边界。
R1 测试基础设施已修复。RecorderLifecycleTests 初始 4 项失败，包含并发停止时同一会话保存 3 次。
录制落盘只有循环负责，退出、手动停止和自动上限等待同一结果。接下来处理网络与日志边界、统计性能。
R1 请求与日志边界完成。下一步降低统计和 JSON 的内存分配，对比 analyzer 基线。
R1 核心整改完成，进入 R2。剩余关注窗口崩溃复验、历史加载主线程、存储异常和长期稳定性。
