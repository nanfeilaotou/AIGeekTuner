-- 2.1 的每个 sid 只有一份整段报告。原文原样迁移，NULL 范围表示整段。
-- 同一选区重跑也追加新版本。查询最近一次提交按 report_id，不依赖系统时钟单调。
DROP VIEW citations;
ALTER TABLE diagnoses RENAME TO diagnoses_v2;

CREATE TABLE diagnoses (
    report_id INTEGER PRIMARY KEY AUTOINCREMENT,
    sid INTEGER NOT NULL REFERENCES sessions ON DELETE CASCADE,
    analyzed_utc INTEGER NOT NULL,
    range_json TEXT CHECK(range_json IS NULL OR json_valid(range_json)),
    snapshot TEXT CHECK(snapshot IS NULL OR length(snapshot) = 64),
    envelope TEXT NOT NULL CHECK(json_valid(envelope)),
    CHECK(range_json IS NULL OR snapshot IS NOT NULL)
) STRICT;

INSERT INTO diagnoses(sid, analyzed_utc, envelope)
SELECT sid, analyzed_utc, envelope FROM diagnoses_v2 ORDER BY sid;
DROP TABLE diagnoses_v2;

CREATE INDEX reports_by_session ON diagnoses(sid, report_id DESC);
CREATE INDEX whole_reports ON diagnoses(sid, report_id DESC) WHERE range_json IS NULL;

-- evidence_id 只在当前快照内有意义。事件和统计在不同报告中可以复用同一个编号。
CREATE VIEW citations AS
SELECT d.sid, d.report_id, f.key AS finding, f.value ->> '$.Title' AS title, e.value AS evidence_id
FROM diagnoses d, json_each(d.envelope, '$.Result.Findings') f,
     json_each(f.value, '$.EvidenceIds') e;
