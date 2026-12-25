# AIGeekTuner 2.1.0 · Windows 交付说明

本文件描述本地构建的 win-x64 自包含版本，不表示已在 GitHub 发布或签名。旧版说明保存在 Git 基线 6cc7191 中。

## 启动与可选组件

Windows 10/11 x64。完整解压到新建目录后运行 AIGeekTuner.exe。包内含 .NET 8 WPF 运行时、SQLite 原生库及应用依赖，不能单独复制 EXE。未配置代码签名，安装与运行遵守所在环境的安全策略。无需以管理员身份运行演示。

| 入口 | 使用条件 |
| --- | --- |
| 离线演示 | 命令行参数 `--demo` 使用独立演示目录，直接打开标注的合成案例。普通启动也可以点「离线示例」 |
| 硬件查看 | 本机清单依赖 Windows 接口。内置 LibreHardwareMonitor 分开枚举 CPU 与 GPU，部分设备可能缺少传感器 |
| 外部遥测 | HWiNFO 需已运行并启用共享内存，AIDA64 需启用 WMI Sensor Values。两者均可缺省 |
| 日志或录制 AI | 桌面直连需配置并激活 Ollama 或 OpenAI 兼容服务。模型和密钥不随包分发。服务端回放与队列需要源码目录里的可选 Python 服务 |
| 语音 | 可选 GPT-SoVITS API v2 与有效参考音频。音频路径需能在服务端访问，应用不会主动上传该文件 |

应用不安装驱动或修改系统服务。请勿为了读取更多传感器降低系统安全设置。真实模型的输出质量、不同硬件和不同系统权限需要分别验证。

## 数据目录与升级

- 正常模式使用 `%LOCALAPPDATA%\AI-GeekTuner`，`--demo` 使用 `%LOCALAPPDATA%\AI-GeekTuner-Demo`。QA 可通过进程级 AIGEEKTUNER_DATA_DIR 指定隔离根；--demo 会在其下再使用 AI-GeekTuner-Demo 子目录。
- 2.1 使用 Timeline/timeline.sqlite。首次打开会创建表和版本记录。旧 Sessions 目录保留，在「历史回溯」中可显式导入遥测和事件。原始文件不删除，旧分析不直接迁入，若需旧报告请先导出。清理导入副本不会清理原版源文件。
- 正常停止会补齐剩余批次并计算报告，窗口关闭时异步等待收尾，最长约 5 秒。进程异常退出只承诺尝试找回最后成功提交的部分，不能保证断电零丢失。手动停止后才查询相邻 Windows 事件。受权限、事件日志写入时间和通道上限影响，事件列表可能为空或不完整。
- 主库预计最多 512 MiB，WAL 和 JSON、日志、语音、导出物另计。使用清理功能前先导出有价值的会话。删除使页可复用，不保证主文件立即变小。如果回退至 JSON，请在「数据录制 → 历史记录」里查看。
- 密钥使用 Windows DPAPI 存放在本地，设置和 Provider 可移植配置不应包含密钥。普通录制、诊断日志、录制证据和导出报告可能含有设备与用户信息。向外部服务提交或分享前先核对内容及目的地址。

## 构建与验证

在仓库根目录使用 PowerShell 7.4+。

```powershell
dotnet restore AIGeekTuner.sln
dotnet test AIGeekTuner.Tests -c Release -a x64
dotnet publish AIGeekTuner/AIGeekTuner.csproj -c Release -p:PublishProfile=win-x64-self-contained -o artifacts/publish/AIGeekTuner-2.1.0-win-x64
```

也可在全新输出目录直接运行 `./scripts/New-Portable.ps1 -CheckDesktop`。脚本生成完整目录、ZIP、独立 SHA-256 校验文件和按发布清单提取的依赖信息。已有同名文件时会拒绝覆盖，可传入 `-OutputRoot artifacts/another-build` 另存一份。发布目录的 Notices 内含依赖索引和可用的包内许可文件。

若已有发布目录，请使用全新的输出目录，避免遗留文件混入。完整验证命令为 `./scripts/Test-Project.ps1 -WithService -Publish -Desktop`，需提前创建 backend/.venv。仅在可交互 Windows 桌面上运行 -Desktop。测试脚本不会推送代码或创建 Release。

## 回退

1. 先退出所有应用实例，备份完整数据目录，包括数据库配套文件和旧版 JSON。不要直接覆盖当前工作区或在数据库活动时只复制主文件。
2. 二进制回退可使用原有 2.0 包，在独立目录运行。代码回退可在仓库根目录执行 `git worktree add --detach ../AIGeekTuner-v2.0 6cc7191`，目标必须是不存在的新目录。保留 2.1 功能分支以便比较。
3. 旧版无法读取 2.1 的数据库。请保留新库和重要会话的导出物。在两个程序版本交替使用时给回退版指定单独的进程级数据根，避免改写同一套配置。没有自动向下迁移。

## 验收边界

开发机上验证了自包含包与演示、关窗和回环 API。尚未在未安装任何 .NET 运行时的干净机器、真实异构双屏、全部外部传感器和真实模型组合上验收。
