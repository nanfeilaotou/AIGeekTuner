# AIGeekTuner 2.1 · 当前交接

## 目标与边界

小型 Windows 诊断项目。三分钟走完「录制或演示 → 找到异常 → 核对证据 → 查看报告」，能亲自解释 SQL、异步和模型校验。只在项目内开发。禁止上传、推送、合并、真实压力测试、全局安装、改系统和读取用户私有数据。隔离进程使用 AIGEEKTUNER_DATA_DIR，单独的虚拟环境和合成样本。仅在全部保存、清理和验收后按用户指定脚本定时休眠。

## 仓库和恢复

仓库根目录即工作目录。基线与远端 main 均为 6cc7191。当前分支 feature/v2.1-diagnostic-platform，基线可运行版本 2.0。最新提交与未保存变更以 `git log -3 --oneline`、`git status -sb`、`git diff` 为准。接续阅读 PROGRESS、DECISIONS、PLAN 后核对工作区。主要决策、里程碑、换模块及约 20–30 分钟一次更新。

## 架构与进展

MainWindow 组装 WPF 服务。TelemetryHub → TelemetryRecordingService → SessionArchive → SessionsViewModel。新会话的遥测、事件与分析分表，语音缓存仍用文件；TelemetrySessionStore 读取旧 JSON 并提供故障回退。日志诊断走 DiagnosisService。已核对原始任务、版本、工程说明、设计资料、发布配置、隔离开关。

## 当前工作与下一步

R0–R5 主体完成。最新业务版本 2.1.0，入口为 AIGeekTuner.sln、AIGeekTuner.Lab、backend/server.py。首轮 R6 使用 ./scripts/Test-Project.ps1 -WithService -Publish -Desktop，三个 .NET 配置各通过 978 项，pytest 21 项，离线评测 54 例、HTTP/窗口/SQL 联调通过。SDK 9.0.315 + Desktop Runtime 8.0.28，Python 3.13.7，仅用 backend/.venv。运行记录见 PROGRESS、TEST-REPORT、BENCHMARK、EVALUATION。

两项长测仍在运行，勿提前清理。03:29 实机 60 分钟每 5 秒一帧，预计 04:30 检查 artifacts/v21/hardware.json、hardware-status.log、soak.pid。03:48 开始 8 路合成 1 秒采样，目标 21600 帧自动停止，约 09:49 查看 artifacts/v21/stability.json、stability.log、stability.pid。仅这两个独立 Lab 进程。监测后只提交汇总，清除临时产物。

未完成：二次审计与边界验证，README、真实截图、ARCHITECTURE、LEARNING-GUIDE、INTERVIEW、简历与演示、文档链接检查、发布与最终回归、任务清理、FINAL-REPORT。最后再确认指定休眠脚本。不得自动推送。真实 Ollama 目录不可访问，非真实模型评测。实测可见一个屏幕 144 DPI。
已复现并修复多次保存、回调、缺测和请求边界等问题。Release 首次 CLR 异常未确定唯一根因，统一 STA 后需最终复验。基准有小样本保存变慢，具体数据见 BENCHMARK。

## 交付检查

- [x] 基线、审计、R1 整改与本地提交
- [ ] 数据库、恢复、回溯及实测
- [ ] 可选服务集成、评测、文档和面试材料
- [ ] 发布、最终回归、截图、报告、隐私检查、临时数据与进程清理
- [ ] 最终 Git 状态、用户指定休眠脚本（尚未启动）
当前检查点已提交。下一步二次审计、故障测试和教学交付。
最新 R6 侧重退出时确保录制与设置落盘，检查大型会话删除和窗口交互。
发现旧版日志头尾截断会掩盖中部错误且提示标记能被误引。两个失败回归已复现，准备修复。
接下来画架构图、补齐学习与面试材料。实机实验预计 04:30 完成，合成实验预计 09:49。
