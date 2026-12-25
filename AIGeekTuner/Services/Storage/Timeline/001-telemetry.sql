-- 同一采样可能有多个有效指标，也可能一个都没有。所有 *_utc 为 .NET UTC ticks（100 ns）。
CREATE TABLE sessions (
    sid INTEGER PRIMARY KEY,
    id TEXT NOT NULL COLLATE NOCASE UNIQUE CHECK (length(id) BETWEEN 1 AND 128),
    origin TEXT NOT NULL CHECK (origin IN ('live', 'import', 'demo')),
    started_utc INTEGER NOT NULL,
    ended_utc INTEGER,
    interval_ms INTEGER NOT NULL CHECK (interval_ms > 0),
    status INTEGER NOT NULL CHECK (status BETWEEN 0 AND 4),
    sample_count INTEGER NOT NULL DEFAULT 0 CHECK (sample_count >= 0),
    event_count INTEGER NOT NULL DEFAULT 0 CHECK (event_count >= 0),
    initial_sources TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(initial_sources)),
    latest_sources TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(latest_sources)),
    summary TEXT CHECK (summary IS NULL OR json_valid(summary)),
    CHECK ((status = 0) = (ended_utc IS NULL))
) STRICT;

CREATE INDEX sessions_by_start ON sessions(started_utc DESC, id DESC);

CREATE TABLE samples (
    sid INTEGER NOT NULL REFERENCES sessions ON DELETE CASCADE,
    seq INTEGER NOT NULL CHECK (seq > 0),
    at_utc INTEGER NOT NULL,
    read_ms INTEGER NOT NULL CHECK (read_ms >= 0),
    PRIMARY KEY(sid, seq)
) STRICT, WITHOUT ROWID;

CREATE INDEX samples_by_time ON samples(sid, at_utc, seq);

-- 来源切换时新建信号。按设备和指标查询时合并不同来源，保留每个点的来源。
CREATE TABLE signals (
    sid INTEGER NOT NULL REFERENCES sessions ON DELETE CASCADE,
    signal_id INTEGER NOT NULL,
    kind INTEGER NOT NULL,
    device_key TEXT NOT NULL,
    device_name TEXT NOT NULL,
    metric TEXT NOT NULL,
    unit INTEGER NOT NULL,
    provider INTEGER NOT NULL,
    native_id TEXT NOT NULL,
    label TEXT,
    PRIMARY KEY(sid, signal_id)
) STRICT, WITHOUT ROWID;

CREATE TABLE metric_samples (
    sid INTEGER NOT NULL,
    seq INTEGER NOT NULL,
    signal_id INTEGER NOT NULL,
    ordinal INTEGER NOT NULL CHECK (ordinal >= 0),
    value REAL NOT NULL,
    observed_utc INTEGER NOT NULL,
    PRIMARY KEY(sid, seq, signal_id),
    FOREIGN KEY(sid, seq) REFERENCES samples ON DELETE CASCADE,
    FOREIGN KEY(sid, signal_id) REFERENCES signals
) STRICT, WITHOUT ROWID;

CREATE INDEX metric_by_signal ON metric_samples(sid, signal_id, seq);

CREATE TABLE session_events (
    sid INTEGER NOT NULL REFERENCES sessions ON DELETE CASCADE,
    ordinal INTEGER NOT NULL,
    at_utc INTEGER NOT NULL,
    payload TEXT NOT NULL CHECK(json_valid(payload)),
    PRIMARY KEY(sid, ordinal)
) STRICT, WITHOUT ROWID;
