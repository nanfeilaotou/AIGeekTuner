using System.IO;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using Microsoft.Data.Sqlite;

namespace AIGeekTuner.Services.Storage.Timeline;

internal sealed record HistoryCursor(DateTimeOffset Start, string Id);

internal sealed record HistoryEntry(string Id, string Origin, DateTimeOffset Start, DateTimeOffset? End,
    int IntervalMs, RecordingStatus Status, int SampleCount, int IncidentCount, bool Analyzed, string Scenario = "")
{
    public HistoryCursor Cursor => new(Start, Id);
}

internal sealed partial class SessionDatabase
{
    /// <summary>会话开始时间 [from, until)。以 (时间, ID) 为游标，插入更近会话不让旧页重复。</summary>
    public IReadOnlyList<HistoryEntry> Page(DateTimeOffset? from = null, DateTimeOffset? until = null,
        HistoryCursor? before = null, int limit = 30, string? onlyId = null, string? search = null,
        bool excludeExamples = false)
    {
        if (limit is < 1 or > 200 || from >= until) throw new ArgumentOutOfRangeException(nameof(limit));
        using var db = Open();
        using var query = Command(db, null, """
            SELECT s.id, origin, started_utc, ended_utc, interval_ms, status, sample_count,
                   (SELECT count(*) FROM incidents WHERE sid=s.sid),
                   EXISTS(SELECT 1 FROM diagnoses WHERE sid=s.sid), coalesce(scene.label, '')
            FROM sessions s LEFT JOIN scenarios scene USING(sid)
            WHERE status<>0 AND started_utc >= $min AND started_utc < $max
              AND ($exclude=0 OR origin <> 'demo')
              AND (started_utc, id) < ($cursor, $id) AND ($only IS NULL OR id=$only COLLATE BINARY)
              AND ($term='' OR instr(lower(s.id),lower($term))>0 OR instr(lower(scene.label),lower($term))>0 OR EXISTS (
                  SELECT 1 FROM signals g WHERE g.sid=s.sid AND
                  (instr(lower(g.device_name),lower($term))>0 OR instr(lower(g.metric),lower($term))>0))
                  OR EXISTS (SELECT 1 FROM incidents i WHERE i.sid=s.sid AND
                    instr(lower(json_extract(i.payload,'$.ProviderName') || ' ' || json_extract(i.payload,'$.EventId')),lower($term))>0))
            ORDER BY started_utc DESC, id DESC LIMIT $limit
            """, ("$min", from?.UtcTicks ?? 0), ("$max", until?.UtcTicks ?? long.MaxValue),
            ("$cursor", before?.Start.UtcTicks ?? long.MaxValue), ("$id", before?.Id ?? ""), ("$limit", limit),
            ("$only", onlyId), ("$term", search?.Trim() ?? ""), ("$exclude", excludeExamples ? 1 : 0));
        using var row = query.ExecuteReader();
        var entries = new List<HistoryEntry>();
        while (row.Read())
            entries.Add(new(row.GetString(0), row.GetString(1), Utc(row.GetInt64(2)), Utc(row.GetInt64(3)),
                row.GetInt32(4), (RecordingStatus)row.GetInt32(5), row.GetInt32(6), row.GetInt32(7), row.GetBoolean(8),
                row.GetString(9)));
        return entries;
    }

    public bool IsFinal(string id)
    {
        RequireId(id);
        using var db = Open();
        using var command = Command(db, null,
            "SELECT 1 FROM sessions WHERE id=$id AND id=$id COLLATE BINARY AND status IN (1,2,3)", ("$id", id));
        return command.ExecuteScalar() != null;
    }

    public string? Origin(string id)
    {
        RequireId(id);
        using var db = Open();
        using var command = Command(db, null, "SELECT origin FROM sessions WHERE id=$id AND id=$id COLLATE BINARY", ("$id", id));
        return command.ExecuteScalar() as string;
    }

    public bool Contains(string id)
    {
        RequireId(id);
        using var db = Open();
        using var command = Command(db, null, "SELECT 1 FROM sessions WHERE id=$id AND id=$id COLLATE BINARY", ("$id", id));
        return command.ExecuteScalar() != null;
    }

    public TelemetryRecordingSession? Load(string id, bool summaryOnly = false, CancellationToken cancellation = default)
    {
        RequireId(id);
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        return Load(db, tx, id, summaryOnly, cancellation);
    }

    private static TelemetryRecordingSession? Load(SqliteConnection db, SqliteTransaction tx, string id,
        bool summaryOnly, CancellationToken cancellation)
    {
        using var header = Command(db, tx, """
            SELECT sid, id, started_utc, ended_utc, interval_ms, status, sample_count, event_count, initial_sources,
                   latest_sources, summary FROM sessions WHERE id=$id
            """, ("$id", id));

        var samples = new List<TelemetrySample>();
        var events = new List<TelemetrySessionEvent>();
        TelemetryRecordingSession session;
        int count, eventCount;
        long sid;
        using (var row = header.ExecuteReader())
        {
            if (!row.Read() || row.GetString(1) != id) return null;
            sid = row.GetInt64(0);
            count = row.GetInt32(6);
            eventCount = row.GetInt32(7);
            session = new(id, Utc(row.GetInt64(2)), row.IsDBNull(3) ? null : Utc(row.GetInt64(3)),
                row.GetInt32(4), (RecordingStatus)row.GetInt32(5), samples, events,
                row.IsDBNull(10) ? null : Parse<TelemetrySessionSummary>(row.GetString(10)),
                Parse<TelemetrySourceReport[]>(row.GetString(8)))
            {
                LatestSources = Parse<TelemetrySourceReport[]>(row.GetString(9))
            };
        }

        if (session.Summary != null && (!ArchiveValidation.Summary(session.Summary) || session.Summary.SampleCount != count))
            throw new InvalidDataException("录制摘要不完整。");
        if (summaryOnly && session.Summary != null) return session;
        using var readEvents = Command(db, tx,
            "SELECT payload FROM session_events WHERE sid=$sid ORDER BY ordinal", ("$sid", sid));
        using (var row = readEvents.ExecuteReader())
            while (row.Read()) events.Add(Parse<TelemetrySessionEvent>(row.GetString(0)));

        var signals = ReadSignals(db, tx, sid);
        // 空帧不能被 INNER JOIN 丢掉。读取顺序还原当时的展示顺序，便于 JSON 导出。
        using var query = Command(db, tx, """
            SELECT f.seq,f.at_utc,f.read_ms,p.signal_id,p.value,p.observed_utc
            FROM samples f LEFT JOIN metric_samples p ON f.sid=p.sid AND f.seq=p.seq
            WHERE f.sid=$sid ORDER BY f.seq,p.ordinal
            """, ("$sid", sid));
        using var reader = query.ExecuteReader();
        List<TelemetryReading>? readings = null;
        while (reader.Read())
        {
            cancellation.ThrowIfCancellationRequested();
            var seq = reader.GetInt32(0);
            if (readings == null || samples[^1].Sequence != seq)
            {
                readings = [];
                samples.Add(new(seq, Utc(reader.GetInt64(1)), reader.GetInt64(2), readings));
            }
            if (reader.IsDBNull(3)) continue;
            var signal = signals[reader.GetInt32(3)];
            readings.Add(new(signal.Metric, reader.GetDouble(4), signal.Unit, signal.Device,
                signal.Provider, signal.NativeId, signal.Label, Utc(reader.GetInt64(5))));
        }

        if (count != samples.Count || events.Count != eventCount)
            throw new InvalidDataException("会话采样或事件计数不匹配。");
        return session;
    }
}
