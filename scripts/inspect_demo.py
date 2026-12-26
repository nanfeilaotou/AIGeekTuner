"""Read and independently verify the fixed synthetic example in the isolated demo DB."""
import json
import os
import sqlite3
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path

DEMO = "demo-display-4101-v2"
METRIC = "gpu.core.utilization"

# LEFT JOIN 保留没有读数的帧。最近秩 P95 只统计有效值，区间统一为 [start, until)。
COVERAGE = """
WITH recording AS (
    SELECT sid FROM sessions WHERE id=:id AND origin='demo'
), gpu AS (
    SELECT p.sid, p.seq, p.value
    FROM recording JOIN metric_samples p USING(sid)
    JOIN signals g USING(sid, signal_id)
    WHERE g.metric=:metric AND g.device_key=:device
), samples_in_range AS (
    SELECT f.at_utc, g.value
    FROM recording JOIN samples f USING(sid)
    LEFT JOIN gpu g USING(sid, seq)
    WHERE f.at_utc >= :start AND f.at_utc < :until
), ranked AS (
    SELECT value, ROW_NUMBER() OVER (ORDER BY value) AS pos, COUNT(*) OVER () AS n
    FROM samples_in_range WHERE value IS NOT NULL
)
SELECT COUNT(*) AS frames, COUNT(value) AS valid,
       ROUND(100.0 * (COUNT(*)-COUNT(value)) / NULLIF(COUNT(*),0),1) AS missing_pct,
       COUNT(*) FILTER (WHERE value=0) AS zeroes, ROUND(AVG(value),1) AS average, MAX(value) AS peak,
       (SELECT value FROM ranked WHERE pos=(95*n+99)/100) AS p95
FROM samples_in_range
"""

EVENT = """
SELECT occurred_utc, evidence_id, (occurred_utc-started_utc)/10000000.0 AS offset_s
FROM sessions JOIN incidents USING(sid)
WHERE id=? AND origin='demo' AND evidence_id='incident:0001'
"""

VERSIONS = """
SELECT d.report_id, range_json, json_extract(envelope, '$.ContextJson') AS context, snapshot
FROM sessions s JOIN diagnoses d USING(sid)
WHERE s.id=? AND s.origin='demo' ORDER BY report_id DESC
"""

CITATIONS = """
SELECT finding, title, evidence_id
FROM sessions JOIN citations USING(sid)
WHERE id=? AND origin='demo' AND report_id=? ORDER BY finding,evidence_id
"""


def ticks(text):
    # .NET ticks 有七位小数。datetime 只保留前六位，末尾 100 ns 决定是否包含最后一帧。
    instant = datetime.fromisoformat(text).astimezone(timezone.utc)
    delta = instant - datetime(1, 1, 1, tzinfo=timezone.utc)
    fraction = text.partition(".")[2].split("+")[0].rstrip("Z")
    return ((delta.days * 86400 + delta.seconds) * 10_000_000 + delta.microseconds * 10
            + int((fraction + "0000000")[6]))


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
        at = event["occurred_utc"]
        half = 30 * 10_000_000

        def stats(start, until, device="gpu:0", metric=METRIC):
            args = {"id": DEMO, "metric": metric, "device": device, "start": start, "until": until}
            return dict(db.execute(COVERAGE, args).fetchone())

        revisions = []
        latest_whole = None
        for row in db.execute(VERSIONS, (DEMO,)):
            revision = row["report_id"]
            scope = json.loads(row["range_json"]) if row["range_json"] else None
            ctx = json.loads(row["context"])
            data = ctx["Telemetry"]
            citations = [dict(r) for r in db.execute(CITATIONS, (DEMO, revision))]
            if scope is None and latest_whole is None:
                latest_whole = citations
            if scope:
                start, until = ticks(scope["FromUtc"]), ticks(scope["UntilUtc"])
                metric, device = scope["Series"]["Metric"], scope["Series"]["DeviceKey"]
            else:
                start, until, metric, device = 0, 2**63 - 1, METRIC, "gpu:0"
            values = stats(start, until, device, metric)
            parts = {}
            if scope and scope.get("AnchorUtc"):
                anchor = ticks(scope["AnchorUtc"])
                submitted = data["Metadata"]["Selection"].get("Parts")
                for name, a, b in (("Before", start, anchor), ("At", anchor, anchor+1), ("After", anchor+1, until)):
                    part = stats(a, b, device, metric)
                    parts[name] = [part["valid"], part["frames"]]
                    if submitted:
                        check = submitted[name]
                        if (part["frames"] != check["Frames"] or part["valid"] != check["Valid"] or
                                part["p95"] != check["P95"] or part["peak"] != check["Peak"] or
                                part["average"] is not None and abs(part["average"] - check["Average"]) > .0501):
                            raise SystemExit(f"版本 {revision} 的分段统计与原始帧不符。")
            matching = [s for s in data["Statistics"] if s["MetricKey"] == metric and s["DeviceKey"] == device]
            events = {r[0] for r in db.execute("""
                SELECT evidence_id FROM sessions JOIN incidents USING(sid)
                WHERE id=? AND origin='demo' AND occurred_utc>=? AND occurred_utc<?""", (DEMO, start, until))}
            sent = {i["EvidenceId"] for i in (ctx["WindowsIncidents"] or {}).get("Incidents", [])}
            allowed = sent | {x["EvidenceId"] for x in [*data["Statistics"], *data["Events"]]}
            if (values["frames"] != data["Metadata"]["SampleCount"] or
                    values["valid"] != (matching[0]["Samples"] if matching else 0) or
                    matching and abs(matching[0]["P95"] - values["p95"]) > .0051 or
                    scope and len(data["Statistics"]) != len(matching) or
                    sent != events or any(c["evidence_id"] not in allowed for c in citations)):
                raise SystemExit(f"版本 {revision} 的选区、统计或引用与 SQL 复核不一致。")
            revisions.append(dict(version=revision, scope="selected" if scope else "whole", metric=metric,
                                  **values, incident_count=len(events), citations=len(citations), parts=parts))

        return {"type": "synthetic", "metric": METRIC, "event_offset_s": event["offset_s"],
                "full": stats(0, 2**63 - 1), "around_event": stats(at-half, at+half+1),
                "before": stats(at-half, at), "at": stats(at, at+1), "after": stats(at+1, at+half+1),
                "citations": latest_whole or [], "reports": revisions}


if __name__ == "__main__":
    print(json.dumps(inspect(), ensure_ascii=False, indent=2))
