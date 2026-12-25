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
