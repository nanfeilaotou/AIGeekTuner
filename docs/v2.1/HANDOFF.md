# AIGeekTuner 2.1 · 当前交接

## 目标与边界

小型 Windows 诊断项目。三分钟走完「录制或演示 → 找到异常 → 核对证据 → 查看报告」，能亲自解释 SQL、异步和模型校验。只在项目内开发。禁止上传、推送、合并、真实压力测试、全局安装、改系统和读取用户私有数据。隔离进程使用 AIGEEKTUNER_DATA_DIR，单独的虚拟环境和合成样本。仅在全部保存、清理和验收后按用户指定脚本定时休眠。

## 仓库和恢复

仓库根目录即工作目录。基线与远端 main 均为 6cc7191。当前分支 feature/v2.1-diagnostic-platform，基线可运行版本 2.0。最新提交与未保存变更以 `git log -3 --oneline`、`git status -sb`、`git diff` 为准。接续阅读 PROGRESS、DECISIONS、PLAN 后核对工作区。主要决策、里程碑、换模块及约 20–30 分钟一次更新。

## 架构与进展

MainWindow 组装 WPF 服务。TelemetryHub → TelemetryRecordingService → SessionArchive → SessionsViewModel。新会话的遥测、事件与分析分表，语音缓存仍用文件；TelemetrySessionStore 读取旧 JSON 并提供故障回退。日志诊断走 DiagnosisService。已核对原始任务、版本、工程说明、设计资料、发布配置、隔离开关。

## 当前工作与下一步

已完成 R0、R1，R2/R3 基础持久化接入通过 Release 946 项与 SQL 专项 21 项。中断实验两次通过，10 帧恢复 8 帧。03:29 启动的 60 分钟实机低负载实验进行中，约 04:30 检查 artifacts/v21/hardware.json、hardware-status.log 及 soak.pid，保存脱敏汇总。勿提前关闭或清除正在运行的实验文件。百万级基准完成。另一个实验从 03:48 开始，合成 8 路 1 秒采样，目标 21600 帧自动停止，约 09:49 查看 artifacts/v21/stability.json、stability.log 与 stability.pid。两者均为本轮 Lab 独立进程，勿提前退出或删除目录。R3 主题、时间轴和离线案例已接入，review1 隔离进程生成 5 张窗口截图，发现滚动条和报告可读性问题。R3 回跳、主题、仪表盘与设置已完成。Release -a x64 955 项通过，WindowReview 复验通过。进入 R4，backend/.venv 的 pytest 已通过 21 项。下一步是 WPF 客户端、回环联调，然后 R5 评测及 R6 验收。SDK 9.0.315 + Desktop Runtime 8.0.28，保留 net8.0-windows。dotnet test AIGeekTuner.Tests -c Release -a x64 单独验证 RID。测试宿主自动隔离，其他实机实例显式指定 AIGEEKTUNER_DATA_DIR。

已复现并修复多次保存、回调、缺测和请求边界等问题。Release 首次 CLR 异常未确定唯一根因，统一 STA 后需最终复验。基准有小样本保存变慢，具体数据见 BENCHMARK。

## 交付检查

- [x] 基线、审计、R1 整改与本地提交
- [ ] 数据库、恢复、回溯及实测
- [ ] 可选服务集成、评测、文档和面试材料
- [ ] 发布、最终回归、截图、报告、隐私检查、临时数据与进程清理
- [ ] 最终 Git 状态、用户指定休眠脚本（尚未启动）
R4 服务已提交。待 WPF 接入；Python 仅用 backend/.venv/Scripts/python.exe。
R4 已联调。下一步 R5 修复未绑定证据、异常模型输出和不安全文字的处理，然后编写独立评测与报告。
R5 完成。进入 R6 前复查稳定性、安全边界和真实窗口，补 CI、文档、发布包及求职材料。
