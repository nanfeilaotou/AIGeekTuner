# AIGeekTuner 2.1 · 当前交接

## 目标与边界

小型 Windows 诊断项目。三分钟走完「录制或演示 → 找到异常 → 核对证据 → 查看报告」，能亲自解释 SQL、异步和模型校验。只在项目内开发。禁止上传、推送、合并、真实压力测试、全局安装、改系统和读取用户私有数据。隔离进程使用 AIGEEKTUNER_DATA_DIR，单独的虚拟环境和合成样本。仅在全部保存、清理和验收后按用户指定脚本定时休眠。

## 仓库和恢复

仓库根目录即工作目录。基线与远端 main 均为 6cc7191。当前分支 feature/v2.1-diagnostic-platform，基线可运行版本 2.0。最新提交与未保存变更以 `git log -3 --oneline`、`git status -sb`、`git diff` 为准。接续阅读 PROGRESS、DECISIONS、PLAN 后核对工作区。主要决策、里程碑、换模块及约 20–30 分钟一次更新。

## 架构与进展

MainWindow 组装 WPF 服务。TelemetryHub → TelemetryRecordingService → SessionArchive → SessionsViewModel。新会话的遥测、事件与分析分表，语音缓存仍用文件；TelemetrySessionStore 读取旧 JSON 并提供故障回退。日志诊断走 DiagnosisService。已核对原始任务、版本、工程说明、设计资料、发布配置、隔离开关。

## 当前工作与下一步

R0–R5 主体完成。最新业务版本 2.1.0，入口为 AIGeekTuner.sln、AIGeekTuner.Lab、backend/server.py。首轮 R6 使用 ./scripts/Test-Project.ps1 -WithService -Publish -Desktop，三个 .NET 配置各通过 978 项，pytest 21 项，离线评测 54 例、HTTP/窗口/SQL 联调通过。SDK 9.0.315 + Desktop Runtime 8.0.28，Python 3.13.7，仅用 backend/.venv。运行记录见 PROGRESS、TEST-REPORT、BENCHMARK、EVALUATION。

60 分钟实机已完成，720 帧、5,040 个读数，0 空帧，汇总见 BENCHMARK。另一项上限实验仍在运行，勿提前清理。03:48 开始 8 路合成 1 秒采样，目标 21600 帧自动停止，约 09:49 查看 artifacts/v21/stability.json、stability.log 与 stability.pid。需确认状态、帧数、缺测、数据库文件与进程退出，再保留汇总和清理。

已交付 ARCHITECTURE、DATABASE、LEARNING-GUIDE、INTERVIEW。完成退出持久化、异常归档、长日志片段预览及来源校验复审。未完成：常规日志报告保存失败分支、README、真实截图、求职演示与简历、文档链接检查、最终回归与自包含包、任务清理和 FINAL-REPORT。最后再确认用户指定休眠脚本。不得自动推送。真实 Ollama 目录不可访问。实测可见一个屏幕 144 DPI。

已复现并修复多次保存、回调、缺测和请求边界等问题。Release 首次 CLR 异常未确定唯一根因，统一 STA 后需最终复验。基准有小样本保存变慢，具体数据见 BENCHMARK。

## 交付检查

- [x] 基线、审计、R1 整改与本地提交
- [ ] 数据库、恢复、回溯及实测
- [ ] 可选服务集成、评测、文档和面试材料
- [ ] 发布、最终回归、截图、报告、隐私检查、临时数据与进程清理
- [ ] 最终 Git 状态、用户指定休眠脚本（尚未启动）
进行第三轮关键路径检查。合成上限录制仍需跟踪。
下一步继续检查真实界面与教学材料，再执行最终打包。
当前 UI 与报告可复现，下一步完善 README、发布与面试讲解，再强化数据库故障测试。
已提交文档与演示手册。下一步独立复核工程与学习路径，验证压缩包、发布目录与 SQL，继续跟踪 6 小时合成测试。
更新复验记录。仍待上限长测与最终打包。
接下来复审数据库并发、降级和历史清理，再核对晚间交付与包体。
合成长测超过 1 小时，运行正常。优先保证单一清晰可复现的演示与测试闭环，不扩充无关功能。
下一步进行最终界面、发布和交付复核。
核心交互与证据已齐备，转向发布、交付检查与长测监控。
