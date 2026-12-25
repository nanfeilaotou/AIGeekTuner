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
