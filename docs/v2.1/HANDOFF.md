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

04:56 启动 15 分钟桌面实机录制（独立 Lab 窗口），约 05:11 检查 artifacts/v21/desktop-soak.json、desktop-soak.log、desktop-soak.pid。手动停止路径会查询有限系统事件；只保留测试资源与计数，程序自行清理原始数据。两个长测目录都不能提前清理。

已完成架构图、SQL、八阶段学习、40 题、三方向简历、1/3/5 分钟讲稿、README、真实截图和已知限制。第三轮补齐长日志、历史失败提示、事件两侧对比、原始帧定位、缩放、回退页面与故障隔离。干净源码中文路径构建与发布验证已过。下一步做最终发布包、回滚与隐私检查、长测确认、更新 FINAL-REPORT，确认休眠前置条件后按指定脚本执行。不得自动推送。真实 Ollama 未接通，只有一个活动屏幕，已测 144 DPI PerMonitorV2。

## 风险

原始 Release 首次 CLR 异常未确定唯一根因，共享 STA 后复验未再出现。合成与实机分开报告。全量交付和资源清理后方可休眠。

## 交付检查

- [x] 基线、审计、R1 整改与阶段提交
- [x] 数据库、恢复、回溯及一小时实测
- [x] 可选服务集成、离线评测、文档和面试材料
- [ ] 最新版发布、最终回归、隐私检查、交付报告
- [ ] 上限实验与桌面实验结束，临时数据和进程清理
- [ ] 最终 Git 状态、用户指定休眠脚本（未启动）
最新业务版本已通过一轮完整矩阵。准备便携包与跨进程 HTTP 压力边界验证。
已增加真实端口 HTTP 并发测试与独立打包脚本。正在等待桌面窗口实验结果，合成长测接近 80 分钟。
首轮桌面实验已结束。复测程序从 05:13 开始，约 05:29 检查 desktop-fixed.json 和 desktop-fixed.log。需按更新后的代码重新构建交付包，最终以更新的 SHA-256 为准。
