# 2.1 工程取舍

1. 以 6cc7191 干净工作区直接建功能分支，按功能提交，保留 main 原状。主程序目录的 V1 说明沿用工程约束，本轮已明确授权 UI、数据库和本地 Git 工作。
2. 保留 net8.0-windows。当前 SDK 只有 9.0.315，无法验证 .NET 10 迁移，运行时升级应在可独立回退的后续变更中完成。避免混入本轮数据库与 UI 变更。
3. 使用既有 AIGEEKTUNER_DATA_DIR 重定向本地及旧版路径，验证期间不接触真实配置。所有依赖限定在项目或既有开发工具范围内。

4. 新会话使用一个 SQLite 文件。采样帧和稀疏指标分开，空帧也可计数。来源字典保留设备键、指标、单位与原始来源。会话状态、每批已提交计数、事件和指标在同一事务推进。中断通过会话租约辨别多实例，恢复只保留已提交部分。默认限制主库页数，清理前由使用者确认。
5. 历史 JSON 兼容保留，导入是显式操作。新会话不并行写两套权威数据。数据库不可用时显示降级并保留 JSON 保存能力。语音是可再生成缓存，不进入时序表。WAL 配合短连接与独立后台操作，使用参数化命令、事务和真实文件集成测试。参考 [Microsoft.Data.Sqlite 批处理](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/bulk-insert)、[异步限制](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/async) 与 [SQLite WAL](https://www.sqlite.org/wal.html)。
6. WPF 测试按集合共享 STA。模型和语音客户端关闭重定向及 Cookie，网络故障只返回通用原因和状态码。参考 [WPF 线程模型](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/threading-model) 与 [HttpClientHandler.AllowAutoRedirect](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclienthandler.allowautoredirect)。
