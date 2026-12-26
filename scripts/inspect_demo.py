"""Read the fixed synthetic example only. Requires Python 3.11+ and its bundled SQLite."""
import json
import os
import sqlite3
from contextlib import closing
from pathlib import Path

DEMO = "demo-display-4101-v2"
METRIC = "gpu.core.utilization"

# 从所有采样帧出发。指标条件放在子查询内部，空帧才能保留在分母。
COVERAGE = """
WITH recording AS (
    SELECT sid FROM sessions WHERE id=:id AND origin='demo'
), gpu AS (
    SELECT p.sid, p.seq, p.value
    FROM recording JOIN metric_samples p USING(sid)
    JOIN signals g USING(sid, signal_id)
    WHERE g.metric=:metric AND g.device_key='gpu:0'
)
SELECT COUNT(*) AS frames, COUNT(g.value) AS valid,
       ROUND(100.0*(COUNT(*)-COUNT(g.value))/NULLIF(COUNT(*),0),1) AS missing_pct,
       ROUND(AVG(g.value),1) AS average, MAX(g.value) AS peak
FROM recording JOIN samples f USING(sid)
LEFT JOIN gpu g USING(sid, seq)
WHERE f.at_utc BETWEEN :start AND :end
"""

EVENT = """
SELECT occurred_utc, evidence_id, (occurred_utc-started_utc)/10000000.0 AS offset_s
FROM sessions JOIN incidents USING(sid)
WHERE id=? AND origin='demo' AND evidence_id='incident:0001'
"""

CITATIONS = """
SELECT finding, title, evidence_id
FROM sessions JOIN citations USING(sid)
WHERE id=? AND origin='demo'
ORDER BY finding,evidence_id
"""


def inspect():
    root = os.getenv("AIGEEKTUNER_DATA_DIR") or os.environ["LOCALAPPDATA"]
    path = Path(root) / "AI-GeekTuner-Demo" / "Timeline" / "timeline.sqlite"
    if not path.is_file():
        raise SystemExit("请先使用 --demo 启动客户端并打开示例。")
    with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True)) as db:
        db.row_factory = sqlite3.Row
        db.execute("PRAGMA query_only=ON")
        db.execute("BEGIN")
        event = db.execute(EVENT, (DEMO,)).fetchone()
        if not event:
            raise SystemExit("演示记录不存在，请重新打开离线示例。")
        ticks = event["occurred_utc"]
        half = 30 * 10_000_000

        def stats(start, end):
            args = {"id": DEMO, "metric": METRIC, "start": start, "end": end}
            return dict(db.execute(COVERAGE, args).fetchone())

        return {"type": "synthetic", "metric": METRIC, "event_offset_s": event["offset_s"],
                "full": stats(0, 2**63-1), "around_event": stats(ticks-half, ticks+half),
                "before": stats(ticks-half, ticks-1), "after": stats(ticks+1, ticks+half),
                "citations": [dict(row) for row in db.execute(CITATIONS, (DEMO,))]}


if __name__ == "__main__":
    print(json.dumps(inspect(), ensure_ascii=False, indent=2))
