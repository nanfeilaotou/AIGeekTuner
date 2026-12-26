# 测试记录

## 基线 6cc7191

Windows x64，SDK 9.0.315，.NET Desktop 8.0.28，VSTest 17.14.1。通过 AIGEEKTUNER_DATA_DIR 分离配置和数据。restore 成功，git diff --check 通过。

| 命令 | 结果 |
| --- | --- |
| dotnet build / test AIGeekTuner.sln -c Debug | 0 警告，0 错误。913 通过，11 s |
| 同上 -c Release | 构建 0 警告，0 错误。首轮 902 通过后宿主中止，复跑 913 通过，13 s |
| 同上 -c Release -p:Platform=x64 | 0 警告，0 错误。913 通过，12 s。sln 映射到 Any CPU |
| dotnet test AIGeekTuner.Tests -c Release -a x64 | 明确 RID 后 893 通过、20 项失败，均为定位仓库源文件失败 |

首轮异常为 Internal CLR error (0x80131506)，栈顶 DispatchMessage → Dispatcher.PushFrameImpl → WindowStyleOwnershipTests。保留偶发失败，不能据重跑断言已排除。

## 首轮 R6

- dotnet restore 后 Debug、Release、显式 win-x64 均通过 978 项，0 跳过。首轮发布检查误把 Microsoft.Data.Sqlite.dll 归类为数据库，调整为精确匹配数据库与 WAL 等后缀，原样重跑全套通过。
- 共享 STA 后的窗口专项连续三次各通过 41 项。实际 EXE 在 144 DPI、单活动屏幕上，用 Windows UI Automation 验证示例、事件定位、主题切换、离线分析、正常退出。SQL 核对全文 355/361、局部 55/61 与 4 个引用。用户环境的双屏跨 DPI 仍未验证。
- 可选服务 pytest -W error 21 项，含接口鉴权、队列、故障 MockTransport。真实 127.0.0.1 回放确认一项任务，C# 反向映射、二次校验、SafetyGuard、界面和归档完成。没有已验证的真实模型推理。
- Windows 工作流为本地等价验证，未推送或在 GitHub 执行。

## 发布候选复验

| 验证 | 实测 |
| --- | --- |
| Debug 与 Release | 各自构建 0 警告、0 错误；读取 TRX 核对各 1,001 通过、0 失败、0 跳过 |
| 明确 win-x64 | 1,001 通过、0 失败、0 跳过，使用 -a x64 而非只看解决方案名称 |
| Python 3.13.7 | 22 项通过，警告按错误处理。其中 1 项为 Uvicorn 回环并发实测，见 [结果](results/queue-burst.json) |
| 模拟与规则 | 54 条预置案例符合预期；中断测试恢复 8 帧，第二次恢复 0 帧 |
| 客户端与服务 | 配套启动脚本完成 WPF 到 FastAPI 的真实 HTTP 请求和固定回放，退出时队列与运行数为零 |
| 图形界面 | 1180×760 与 1024×680 DIP 窗口、深浅色、事件定位、方向键、区间统计、报告引用回跳、日志预览和硬件刷新开关。实际 UI 自动化验证程序窗口，未控制其他应用 |
| 自包含包 | 以中文含空格目录解压，144 DPI 下原生窗口 PerMonitorV2 为 true，退出码 0。在独立演示库验证 6/61 的缺失率、事件两侧均值和 4 个引用。关窗时录制 2 帧，完成态与计数一致 |
| 干净源码 | 单独导出 Git 树至中文空格目录，在此前 987 项阶段完成还原、构建与 RID 测试，无需未跟踪文件 |
| 依赖检查 | 指定 nuget.org 对三项工程执行 dotnet list package --vulnerable --include-transitive，检查时未报告易受攻击的包。该结果不覆盖所有运行时或业务风险 |

测试命令参见 [Test-Project.ps1](../../scripts/Test-Project.ps1)。窗口测试可能受到桌面会话、显示器与原生依赖影响；某些平台相关用例在无权限创建符号链接时会自行提前返回，0 跳过不是全硬件矩阵证明。

## 最终回归

长测自动停止后再次执行 `./scripts/Test-Project.ps1 -WithService -Publish -Desktop`。[从 TRX 提取的三组计数](results/windows-tests.json) 均为 1,001 项通过，0 失败、0 跳过。Python 22 项通过，评测 54 个预期结果匹配，中断实验再次恢复 8 帧。独立发布包验证了真实窗口、主题、引用、SQL 和关闭时保存。实机与六小时合成数据的差别见 [性能实验](BENCHMARK.md)。

## 空闲保留与交付清理

默认保留期未缩短。以进程内 ASGI 传输提交一项合成任务，此后不查询 HTTP 状态或指标，约 901.1 秒后观察到后台清理器已清空任务、幂等键和历史列表。再次 GET 返回 404。[实验程序](../../backend/check_idle_expiry.py) · [原始结果](results/idle-expiry.json)。此项不重复计入 22 项 pytest。
