# 2.1 工程取舍

1. 以 6cc7191 干净工作区直接建功能分支，按功能提交，保留 main 原状。主程序目录的 V1 说明沿用工程约束，本轮已明确授权 UI、数据库和本地 Git 工作。
2. 保留 net8.0-windows。当前 SDK 只有 9.0.315，无法验证 .NET 10 迁移，运行时升级应在可独立回退的后续变更中完成。避免混入本轮数据库与 UI 变更。
3. 使用既有 AIGEEKTUNER_DATA_DIR 重定向本地及旧版路径，验证期间不接触真实配置。所有依赖限定在项目或既有开发工具范围内。

4. 新会话使用一个 SQLite 文件。采样帧和稀疏指标分开，空帧也可计数。来源字典保留设备键、指标、单位与原始来源。会话状态、每批已提交计数、事件和指标在同一事务推进。中断通过会话租约辨别多实例，恢复只保留已提交部分。默认限制主库页数，清理前由使用者确认。
5. 历史 JSON 兼容保留，导入是显式操作。新会话不并行写两套权威数据。数据库不可用时显示降级并保留 JSON 保存能力。语音是可再生成缓存，不进入时序表。WAL 配合短连接与独立后台操作，使用参数化命令、事务和真实文件集成测试。参考 [Microsoft.Data.Sqlite 批处理](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/bulk-insert)、[异步限制](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/async) 与 [SQLite WAL](https://www.sqlite.org/wal.html)。
6. WPF 测试按集合共享 STA。模型和语音客户端关闭重定向及 Cookie，网络故障只返回通用原因和状态码。参考 [WPF 线程模型](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/threading-model) 与 [HttpClientHandler.AllowAutoRedirect](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclienthandler.allowautoredirect)。

7. 录制上限是 21,600 帧，首帧和每 8 帧或距离上次检查点约 5 秒后按实际采样写入。实机采集与上限测试分开，后者只使用合成读数。峰值、分位数在抽稀前计算。归档按会话和本地日期筛选。原生 WPF 时间轴用单个绘图元素，避免为每个点创建一个控件。
8. 本机服务是可选实验入口，由一个事件循环管理有界等待队列、运行任务、保留和取消，解决排队、限流和可重复评测问题。仅接收白名单化的结构字段，不接收凭据或文件路径，不读客户端数据库。服务重启后任务丢失，操作结果由桌面端校验后保存。默认桌面运行无需 Python。参考 [FastAPI 生命周期](https://fastapi.tiangolo.com/advanced/events/) 与 [Ollama 结构化输出](https://docs.ollama.com/capabilities/structured-outputs)。

9. 只有重复调用的真实需求出现后再增加只读 MCP。当前演示由 WPF 和本机 HTTP 接口完成。若未来接入，优先只开放 get_session_summary、get_metric_history 与 get_incident_history 三项，使用专门的只读库连接。调用只接收已授权的会话 ID、白名单指标、起止时间和有上限的分页参数。默认移除设备名称、原始事件正文和路径，保留单位、时间、缺失与截断说明。禁止接受任意 SQL、任意文件路径或命令，也不提供写操作。这里是评估记录，本项目没有启动或注册 MCP。
10. Windows 发布包由 scripts/New-Portable.ps1 生成。打包时使用实际运行时依赖目录，附上已还原包提供的许可文件，按内容摘要去重，并逐个比对 ZIP 条目。该步骤不会签名、写注册表或上传。
