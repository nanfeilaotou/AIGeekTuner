-- 空事件列表也需保存查询窗口、权限、截断等状态。内容按来源分离。
CREATE TABLE incident_queries (
    sid INTEGER PRIMARY KEY REFERENCES sessions ON DELETE CASCADE,
    header TEXT NOT NULL CHECK(json_valid(header))
) STRICT;

CREATE TABLE incidents (
    sid INTEGER NOT NULL REFERENCES incident_queries ON DELETE CASCADE,
    ordinal INTEGER NOT NULL,
    evidence_id TEXT NOT NULL,
    occurred_utc INTEGER NOT NULL,
    payload TEXT NOT NULL CHECK(json_valid(payload)),
    PRIMARY KEY(sid, ordinal),
    UNIQUE(sid, evidence_id)
) STRICT, WITHOUT ROWID;

CREATE INDEX incidents_by_time ON incidents(sid, occurred_utc);

CREATE TABLE diagnoses (
    sid INTEGER PRIMARY KEY REFERENCES sessions ON DELETE CASCADE,
    analyzed_utc INTEGER NOT NULL,
    envelope TEXT NOT NULL CHECK(json_valid(envelope))
) STRICT;

-- 由同一份通过本地校验的结果投影引用关系，重新分析不会遗留旧引用。
CREATE VIEW citations AS
SELECT d.sid, f.key AS finding, f.value ->> '$.Title' AS title, e.value AS evidence_id
FROM diagnoses d, json_each(d.envelope, '$.Result.Findings') f,
     json_each(f.value, '$.EvidenceIds') e;
