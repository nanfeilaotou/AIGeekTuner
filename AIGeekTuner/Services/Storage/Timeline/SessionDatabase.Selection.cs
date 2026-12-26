using System.IO;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Telemetry.Recording;
using Microsoft.Data.Sqlite;

namespace AIGeekTuner.Services.Storage.Timeline;

internal sealed partial class SessionDatabase
{
    // 只为缺测的帧查询其他值是否存在。禁止把其他设备的读数、全程摘要和原始事件正文混进选区。
    private const string SelectionSql = """
        SELECT f.seq, f.at_utc, f.read_ms, p.value, p.observed_utc, g.provider, g.native_id, g.label,
          CASE WHEN p.value IS NOT NULL THEN NULL
               WHEN EXISTS (SELECT 1 FROM metric_samples m JOIN signals d USING(sid,signal_id)
                       WHERE m.sid=f.sid AND m.seq=f.seq AND d.kind=$kind AND d.device_key=$key) THEN 'Metric'
               WHEN EXISTS (SELECT 1 FROM metric_samples m WHERE m.sid=f.sid AND m.seq=f.seq) THEN 'Device'
               ELSE 'Capture' END
        """ + " " + RangeJoins;

    public ReportFacts ReadSelection(AnalysisRange range, CancellationToken token = default)
    {
        RequireId(range.Id);
        token.ThrowIfCancellationRequested();
        if (!range.IsWellFormed) throw new InvalidDataException("选区格式错误。");
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var sid = FindFinished(db, tx, range.Id);
        return ReadSelection(db, tx, sid, range, token);
    }

    private static ReportFacts ReadSelection(SqliteConnection db, SqliteTransaction tx, long sid, AnalysisRange range,
        CancellationToken token)
    {
        var series = range.Series;
        (string Key, object? Value)[] args = [("$sid", sid), ("$kind", (int)series.Kind),
            ("$key", series.DeviceKey), ("$metric", series.Metric), ("$unit", (int)series.Unit),
            ("$from", range.FromUtc.UtcTicks), ("$until", range.UntilUtc.UtcTicks)];

        using var header = Command(db, tx, """
            SELECT interval_ms, status, (SELECT min(device_name) FROM signals WHERE sid=$sid AND kind=$kind
                AND device_key=$key AND metric=$metric AND unit=$unit)
            FROM sessions WHERE sid=$sid AND started_utc <= $from AND ended_utc >= $until-1
            """, args);
        int interval;
        RecordingStatus status;
        using (var row = header.ExecuteReader())
        {
            if (!row.Read() || row.IsDBNull(2) || row.GetString(2) != series.Name)
                throw new InvalidDataException("原录制中没有这个设备、指标或时间范围。");
            interval = row.GetInt32(0);
            status = (RecordingStatus)row.GetInt32(1);
        }

        List<TelemetrySample> samples = [];
        List<GapKind> absence = [];
        var device = new TelemetryDeviceIdentity(series.Kind, series.DeviceKey, series.Name);
        var metric = new TelemetryMetricKey(series.Metric);
        using var select = Command(db, tx, SelectionSql, args);
        using (var row = select.ExecuteReader())
        {
            while (row.Read())
            {
                token.ThrowIfCancellationRequested();
                var missing = row.IsDBNull(3);
                absence.Add(missing ? Enum.Parse<GapKind>(row.GetString(8)) : default);
                var seq = row.GetInt32(0);
                if (samples.Count > 0 && seq == samples[^1].Sequence)
                    throw new InvalidDataException("同一帧存在多份读数。");
                samples.Add(new(seq, Utc(row.GetInt64(1)), row.GetInt64(2), missing ? [] :
                    [new(metric, row.GetDouble(3), series.Unit, device, (TelemetrySourceKind)row.GetInt32(5),
                        row.GetString(6), row.IsDBNull(7) ? null : row.GetString(7), Utc(row.GetInt64(4)))]));
            }
        }
        if (samples.Count == 0) throw new InvalidDataException("选区内没有采样时刻。");

        // 边界只取存在性。首个读数之前没有预期，切到缺口中部也不泄漏范围外的来源和恢复时间。
        bool Has(string sql)
        {
            using var query = Command(db, tx, sql, args);
            return query.ExecuteScalar() != null;
        }
        const string seen = """
            SELECT 1 FROM samples f JOIN metric_samples p USING(sid,seq) JOIN signals g USING(sid,signal_id)
            WHERE f.sid=$sid AND g.kind=$kind AND g.device_key=$key AND g.metric=$metric AND g.unit=$unit
              AND f.at_utc < $from LIMIT 1
            """;
        const string neighbor = """
            SELECT 1 FROM samples f WHERE f.sid=$sid AND NOT EXISTS
             (SELECT 1 FROM metric_samples p JOIN signals g USING(sid,signal_id)
              WHERE p.sid=f.sid AND p.seq=f.seq AND g.kind=$kind AND g.device_key=$key AND g.metric=$metric AND g.unit=$unit)
             AND f.seq = (SELECT seq FROM samples WHERE sid=$sid AND
            """;
        bool seenBefore = samples[0].Readings.Count == 0 && Has(seen);
        bool cutLeft = seenBefore && Has(neighbor + " at_utc < $from ORDER BY at_utc DESC,seq DESC LIMIT 1)");
        bool cutRight = samples[^1].Readings.Count == 0 &&
            Has(neighbor + " at_utc >= $until ORDER BY at_utc,seq LIMIT 1)");
        var boundary = new CoverageBoundary(device, series.Metric, series.Unit, seenBefore, cutLeft, cutRight, absence);
        var incidents = ReadIncidents(db, tx, range.Id, range);
        if (range.AnchorId != null && incidents?.Incidents.Any(i => i.EvidenceId == range.AnchorId &&
            i.OccurredAtUtc == range.AnchorUtc) != true) throw new InvalidDataException("锚点与系统事件不一致。");
        token.ThrowIfCancellationRequested();

        var selection = new TelemetryRecordingSession(range.Id, range.FromUtc, range.UntilUtc.AddTicks(-1),
            interval, status, samples, [], null, []);
        var summary = TelemetrySessionAnalyzer.Analyze(selection, boundary);
        return new(selection with { Summary = summary }, incidents, range);
    }
}
