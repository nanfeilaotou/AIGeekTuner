# 从一个缺口读懂数据库

先在离线演示里定位显示驱动事件。完整曲线有 361 帧，GPU 使用率有 355 个值。缩小到事件前后各 30 秒，窗口内 61 帧，只有 55 个值。为什么少了相同的六个值，缺失率却从 1.7% 变成 9.8%？因为分母是当前范围内所有实际采到的帧。即使这一帧没有 GPU 指标，它仍应留在分母里。

## 文件与所有权

- 正常用户目录为 `%LOCALAPPDATA%\AI-GeekTuner`。新录制、系统事件、录制分析的权威源为 `Timeline\timeline.sqlite`。独立日志诊断的原有 History 存储不变。语音是 `Sessions\{id}\voice.wav` 及其分析身份缓存。
- `--demo` 使用独立的 `%LOCALAPPDATA%\AI-GeekTuner-Demo`。测试启动器显式设置 `AIGEEKTUNER_DATA_DIR`，演示时在其下再建隔离子目录。
- [SessionArchive](../../AIGeekTuner/Services/Storage/Timeline/SessionArchive.cs) 提供统一入口。旧版未导入会话仍可在「数据录制 → 历史记录」查看。点击「历史回溯 → 导入旧版录制」按会话导入遥测及事件、重新计算统计，保留源文件。已存在 ID 跳过，不凭修改日期覆盖。旧分析没有经过当前校验，不直接迁入，需重新分析。删除导入副本后保留的旧版源文件可再次读取。
- 整库无法打开或正常停止时数据库写入出错，将尝试写兼容的完整 JSON 并显示降级。恢复时，遇到同 ID、同开始时间、帧数不少于检查点的已完成回退文件，放弃旧的未完成批次。没有并行维护两个持续更新的可写主库。

## 表与关系

[001-telemetry.sql](../../AIGeekTuner/Services/Storage/Timeline/001-telemetry.sql) · [002-evidence.sql](../../AIGeekTuner/Services/Storage/Timeline/002-evidence.sql)

```mermaid
erDiagram
    sessions ||--o{ samples : frames
    sessions ||--o{ signals : dictionary
    samples ||--o{ metric_samples : readings
    signals ||--o{ metric_samples : provenance
    sessions ||--o{ session_events : changes
    sessions ||--o| incident_queries : coverage
    incident_queries ||--o{ incidents : records
    sessions ||--o| diagnoses : latest
    diagnoses ||--o{ citations : projects
    sessions {
        int sid PK
        text id UK
        int started_utc
        int ended_utc
        int status
        text origin
    }
    samples {
        int sid PK,FK
        int seq PK
        int at_utc
        int read_ms
    }
    signals {
        int sid PK,FK
        int signal_id PK
        text device_key
        text metric
        int unit
        int provider
        text native_id
    }
    metric_samples {
        int sid PK,FK
        int seq PK,FK
        int signal_id PK,FK
        real value
        int observed_utc
    }
    incidents {
        int sid PK,FK
        int ordinal PK
        text evidence_id
        int occurred_utc
    }
    diagnoses {
        int sid PK,FK
        int analyzed_utc
        text envelope
    }
    citations {
        int sid
        int finding
        text evidence_id
    }
```

`citations` 是视图，展开单份报告中的发现和引用。会话内事件可用 `(sid, evidence_id)` 唯一定位。统计与关键变化的引用来源是分析时的快照，不能只按 incident 编号跨会话关联。覆盖率、P95 和事件窗口等由程序生成的摘要保存在 sessions.summary 中，便于详情页直接读取。没有为每个字符串或模型输出字段额外建表。

### 为什么有帧表又有指标表

1. `sid` 是库内整数，`id` 是对外会话标识。signal 的身份保留设备类别、设备键、显示名、指标、单位、来源、原始指标 ID 和标签。相同型号的两块硬盘不能靠显示名合并。
2. 每帧写一条 samples。有效读数才写 metric_samples。空帧可查，切源会创建新信号，曲线依据设备键、指标和单位合并序列。图上切源会断线。一个点同时保留采样完成时间和 Provider 观测时间。
3. 宽表适合列固定的场景，新设备会带来变长列和很多空值。整块 JSON 便于导出，却要求做范围查询时遍历整份数据。本项目用稀疏行加会话内字典换来 SQL 范围查询，代价是更多行、关联和索引维护。按整会话保留原始读数，只对显示抽稀。
4. `*_utc` 是 .NET UTC ticks，每秒 10,000,000 个单位，起点为公元 1 年。SQLite 中转 Unix 秒可用 `(at_utc-621355968000000000)/10000000.0`。UI 按本地时间展示。日期筛选按会话开始日，查询区间是左闭右开，结束日期换算为次日本地零点。

## 事务与恢复

[写入](../../AIGeekTuner/Services/Storage/Timeline/SessionDatabase.Write.cs) · [恢复与维护](../../AIGeekTuner/Services/Storage/Timeline/SessionDatabase.Maintenance.cs) · [读取](../../AIGeekTuner/Services/Storage/Timeline/SessionDatabase.Read.cs)

```mermaid
stateDiagram-v2
    [*] --> Recording : 首次提交
    Recording --> Recording : 帧、读数、事件、进度一起提交
    Recording --> Completed : 手动停止或到达上限
    Recording --> Failed : 采集循环或分析错误
    Recording --> Interrupted : 重启且租约空闲
    Completed --> [*] : 显式清理
    Interrupted --> [*] : 显式清理
```

- 检查点在第 1 帧、8 的倍数帧，或完成新采样且距离上次写入约 5 秒时触发。一次提交失败不会推进帧计数，下次从上次成功位置追加。Stop 由同一个采样循环分析并补齐最后一批。状态整数 0/1/2/3/4 分别为录制中、完成、取消、失败、中断恢复。
- 启动时对未结束会话尝试取得 Windows 独占文件句柄。另一个进程仍持有句柄时跳过。成功恢复以最后提交的采样时刻为结束时间，重算统计，状态保持 Interrupted。测试子进程在第 10 帧结束，回读 8 帧。未提交尾部、首帧之前以及断电都不在无损保证内。
- 版本通过 application_id 与 user_version 校验，DDL 与版本变更同一事务，未知更高版本拒绝降级。写入使用显式事务和重复绑定的参数化命令。WAL 配合独立短连接，连接超时配置 2 秒，外键开启，应用不启用连接池。读事务看到一致快照，仍然只有一个写入者。NORMAL 同步策略下不能把进程中断恢复等同于断电持久性。
- 主库页数目标上限 512 MiB，额外的 WAL、共享内存、缓存、JSON 和语音不计入。清理按钮列出 30 天前结束的会话数量，确认后批量删除预览 ID，活跃录制不受影响。释放的页可复用，文件未必缩小。SQL 删除在事务内，缓存清理位于事务外。
- 备份请退出所有实例后复制完整数据目录，保留仍存在的 WAL 等配套文件。若只想分享一份录制，应导出该会话的证据包，并先检查其中的事件与硬件隐私。

## 自己跑一次 SQL

运行 `AIGeekTuner.exe --demo`，回放离线分析，再在仓库根目录运行 `python -X utf8 scripts/inspect_demo.py`。脚本只读固定示例库，无需 Python 后端或外部 SQLite 程序。完整 SQL 见 [inspect_demo.py](../../scripts/inspect_demo.py)。

```sql
SELECT c.finding, c.title, c.evidence_id, i.occurred_utc
FROM sessions s
JOIN citations c ON c.sid = s.sid
LEFT JOIN incidents i ON i.sid = c.sid AND i.evidence_id = c.evidence_id
WHERE s.origin = 'demo'
ORDER BY c.finding, c.evidence_id;
```

默认桌面回放会返回两条发现的四个引用。只有一条关联到 Windows 事件，另外三条来自遥测变化和统计。若换成 INNER JOIN 会损失这些记录。服务端固定回放的发现数不同。

```sql
EXPLAIN QUERY PLAN
SELECT seq, at_utc FROM samples
WHERE sid = :sid AND at_utc >= :start AND at_utc < :end
ORDER BY at_utc, seq;
```

曲线按桶保留极值和缺测标志，默认最多 480 个显示点。鼠标定位对当前窗口的原始帧做二分查找，键盘按原始帧移动，因而显示抽稀不会改变读数。按住 Shift 拖选时段，统计会通过新查询重算；按 Esc 恢复全程。生产范围查询与绘图预算分别在 [SessionDatabase.History.cs](../../AIGeekTuner/Services/Storage/Timeline/SessionDatabase.History.cs) 和 [MetricHistory.cs](../../AIGeekTuner/Services/Storage/Timeline/MetricHistory.cs)。日期列表以 (started_utc, id) 倒序做游标分页。同一时间新增记录不会让下一页重复。比较索引前后请运行 Lab database，它只在自己的临时库内删除、重建索引。[实验数据与局限](BENCHMARK.md)。
