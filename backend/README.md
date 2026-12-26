# 可选的本机分析队列

需要 Python 3.11+、PowerShell 7.4+ 和可以编译 WPF 的 .NET SDK。普通桌面功能与内置离线回放无需启动本服务。以下命令均在仓库根目录执行。

```powershell
python -m venv backend/.venv
./backend/.venv/Scripts/python.exe -m pip install -r backend/requirements-test.txt
./backend/.venv/Scripts/python.exe -m pytest backend -q -W error
./scripts/Start-LocalAnalysis.ps1 -Verify
./scripts/Start-LocalAnalysis.ps1 -ProbeLoss
./scripts/Start-LocalAnalysis.ps1
```

如果用 uv 创建环境，使用 `uv pip install --python backend/.venv/Scripts/python.exe -r backend/requirements-test.txt`。仅运行服务可改用 requirements.txt。开发时锁定的 FastAPI、Pydantic、HTTPX 和 Uvicorn 分别负责接口、模型、Ollama HTTP 和 ASGI 运行时。测试使用 pytest 和 Starlette TestClient，其依赖的 HTTPX2 仅装在测试环境。

脚本为桌面和服务进程生成一次性凭据，选取空闲回环端口。保持终端打开，正常关闭桌面后脚本会回收自己启动的服务器。无参数使用隔离演示目录与固定响应。点「查看整段报告」或「分析当前选区」→「服务端离线回放」，悬停或点击引用。带 `-Verify` 时 Lab 通过 WPF、真实 HTTP、证据回跳和三份报告校验服务指标。`-ProbeLoss` 只运行 C# 传输层丢包实验。只使用合成案例，不会调用 Ollama。

真实推理使用 `./scripts/Start-LocalAnalysis.ps1 -Model <已安装的本地模型名>`，要求用户已启动本机 Ollama。服务只向固定的 127.0.0.1:11434 发起 /api/chat。请使用明确在本机执行的模型，不使用云端代理。查看普通录制报告并勾选「本机队列」。取消勾选意味着下一次手动提交使用桌面当前 Provider，其目标可能是用户配置的外部地址。失败不会自动重发给别的 Provider。

## 接口

GET /openapi.json 可查看完整契约。GET /health 返回协议版本与 fixture 或 ollama 模式。所有 /v1 接口使用临时 Bearer 认证。仅支持单进程，任务不会跨重启保留。

| 方法与路径 | 契约 |
| --- | --- |
| POST /v1/diagnoses | 携带 Idempotency-Key（16–80 位字母、数字、下划线或短横线）。202 返回 id、state、trace_id、error |
| GET /v1/diagnoses/{id} | queued、running、succeeded、failed、timed_out 或 cancelled |
| GET /v1/diagnoses/{id}/result | 成功时取 id、model、repair_used 与 result，未就绪 409 |
| POST /v1/diagnoses/{id}/cancel | 排队任务直接移除，运行中任务请求取消，已经结束的任务保留原状态 |
| POST /v1/submissions/cancel | 首次提交未拿到编号时带原 Idempotency-Key 取消，找不到返回 404，不创建任务 |
| GET /v1/metrics | 队列与执行中数量、已保留结果数及累计计数，无正文 |

默认 1 个运行槽、4 个等候位，队列满返回 429。相同幂等键与内容复用任务，不同内容返回 409。保留窗口为结束后 15 分钟、最多 64 个任务，超出后查询返回 404，旧键可再次使用。排队上限 20 秒，执行上限 90 秒，客户端总等待 120 秒（含排队和取结果）。排队超时为 `queue_timeout`，推理超时为 `inference_timeout`。取消 HTTP 请求不能保证模型服务器已停止底层计算。请求需要 Content-Length，最大 64 KiB，Ollama 响应上限 256 KiB；参数不合法 422，不回显输入。服务器拒绝额外字段。服务日志只输出 trace、状态、错误分类和耗时。

首次提交出现连接中断、响应提前结束或单次 4 秒等待超时时，客户端只重试一次。同键、同正文，附加 `X-Retry-Only: 1`，服务只找回已存在的任务。未接单、已清理或进程重启时不自动再建。用户主动重新分析使用新键。模式冲突和同键不同内容分别返回 `mode_mismatch` 与 `idempotency_conflict`。取消后停止重试，清理请求有独立的 2 秒上限。取消排队任务会立即释放等待位，运行中任务等协程实际退出后才释放执行位，不能据此断言底层模型已经停止。结果与键都在内存中，不提供跨进程去重。

排队超时后立即归还等待位。推理超时后状态固定为 `timed_out`，即使适配器稍后交回结果也不再发布。此时指标里的 running 可能仍为 1，表示执行位尚在清理，下一项继续排队。运行 `./backend/.venv/Scripts/python.exe backend/check_idle_expiry.py` 可按真实时间验证默认保留期，约需 15 分钟。

整段和单指标选区共用接口。selection 包含临时设备号、指标、单位、来源枚举、相对时间和边界状态。before_first 表示首次见到该指标以前的帧数。有锚点时 parts 分别给出其前、同刻、后的有效帧及统计，anchor_id 使用本次提交的临时编号。缺测附首尾、帧数、恢复和截断标志。相对偏移以本次提交的起点计算，不发送绝对时刻或设备名。模拟响应根据收到的证据生成，不推断范围外的故障。

用已设置临时环境变量的独立开发进程手动测试时，先运行 `backend/server.py`，以下为完整调用示例。不要把真实凭据写入文件。启动脚本不会把令牌留给父终端。

```powershell
$base = "http://127.0.0.1:$env:AIGEEKTUNER_SERVICE_PORT"
$headers = @{ Authorization = "Bearer $env:AIGEEKTUNER_SERVICE_TOKEN"; 'Idempotency-Key' = [guid]::NewGuid().ToString('N') }
$job = Invoke-RestMethod "$base/v1/diagnoses" -Method Post -Headers $headers -ContentType application/json -InFile backend/sample.json -NoProxy
Invoke-RestMethod "$base/v1/diagnoses/$($job.id)" -Headers $headers -NoProxy
# 等 state 为 succeeded 后
Invoke-RestMethod "$base/v1/diagnoses/$($job.id)/result" -Headers $headers -NoProxy
```

请求只含指标白名单、相对时间、类别和临时编号。C# 用本次别名表把 s1、e1、i1 恢复为本地证据 ID。报告的 ContextJson 是便于复查的本地完整证据快照，HTTP 载荷是它的删减投影。诊断正文仅在本地通过 SafetyGuard 后持久化。接口契约只保证结构与引用存在，不能据此证明因果。

## 并发演练

`./backend/.venv/Scripts/python.exe backend/test_loopback.py` 在随机本地端口启动 Uvicorn，并用 HTTPX 并发请求。推理替身被测试信号暂时阻塞，便于观察队列满时的返回值。12 个相同键的并发请求只创建 1 个任务；接着 11 个不同键的提交占用 4 个等待位，其余 7 个获得 429。取消第一个运行中的任务，放行余下 4 个，观察其全部成功，实际并发上限为 1。[原始结果](../docs/v2.2/results/burst.json)。这是状态机与流量控制实验，不能用于推导模型吞吐量。

## 空闲回收

运行 `./backend/.venv/Scripts/python.exe backend/check_idle_expiry.py`。测试使用真实 ASGI 应用生命周期和合成响应，不缩短保留期。任务完成后不再通过 API 读取任务或指标，直到后台清理器删除该任务。默认保留期 900 秒，后台约每 30 秒清理一次，v2.2 在约 901.1 秒观察到任务与幂等键均已回收，查询、找回、按键取消全部返回 404，执行计数仍为 1。见[实测](../docs/v2.2/results/idle-expiry.json)。这一耗时实验与普通 pytest 分开运行。
