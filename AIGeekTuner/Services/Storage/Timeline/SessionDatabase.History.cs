using AIGeekTuner.Models.Telemetry;

namespace AIGeekTuner.Services.Storage.Timeline;

internal sealed partial class SessionDatabase
{
    public IReadOnlyList<MetricSeries> ListMetrics(string id)
    {
        RequireId(id);
        using var db = Open();
        using var query = Command(db, null, """
            SELECT kind,device_key,min(device_name),metric,unit
            FROM signals JOIN sessions USING(sid) WHERE id=$id AND id=$id COLLATE BINARY
            GROUP BY kind,device_key,metric,unit ORDER BY kind,device_key,metric,unit
            """, ("$id", id));
        using var row = query.ExecuteReader();
        var metrics = new List<MetricSeries>();
        while (row.Read())
            metrics.Add(new((TelemetryDeviceKind)row.GetInt32(0), row.GetString(1), row.GetString(2),
                row.GetString(3), (TelemetryUnit)row.GetInt32(4)));
        return metrics;
    }

    private const string RangeJoins = """
        FROM samples f
        LEFT JOIN metric_samples p ON f.sid=p.sid AND f.seq=p.seq AND p.signal_id IN (
            SELECT signal_id FROM signals
            WHERE sid=$sid AND kind=$kind AND device_key=$key AND metric=$metric AND unit=$unit)
        LEFT JOIN signals g ON g.sid=p.sid AND g.signal_id=p.signal_id
        WHERE f.sid=$sid AND f.at_utc >= $from AND f.at_utc < $until
        ORDER BY f.at_utc,f.seq
        """;

    internal const string RangeSql = "SELECT f.seq, f.at_utc, p.value, g.provider " + RangeJoins;

    public MetricHistory Range(string id, MetricSeries series, DateTimeOffset from, DateTimeOffset until,
        int limit = 480, CancellationToken cancellation = default)
    {
        RequireId(id);
        if (until <= from) throw new ArgumentOutOfRangeException(nameof(until));
        if (limit is < 5 or > 4096) throw new ArgumentOutOfRangeException(nameof(limit));
        cancellation.ThrowIfCancellationRequested();
        var points = new List<HistoryPoint>();
        int initial = 0;
        using (var db = Open())
        using (var tx = db.BeginTransaction(deferred: true))
        {
            using var header = Command(db, tx,
                "SELECT sid,interval_ms FROM sessions WHERE id=$id AND id=$id COLLATE BINARY", ("$id", id));
            long sid;
            int interval;
            using (var row = header.ExecuteReader())
            {
                if (!row.Read()) throw new KeyNotFoundException("会话不存在。");
                sid = row.GetInt64(0);
                interval = row.GetInt32(1);
            }
            (string Key, object? Value)[] args = [
                ("$sid", sid), ("$kind", (int)series.Kind), ("$key", series.DeviceKey),
                ("$metric", series.Metric), ("$unit", (int)series.Unit), ("$from", from.UtcTicks),
                ("$until", until.UtcTicks)];
            using var query = Command(db, tx, RangeSql, args);
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                var at = Utc(reader.GetInt64(1));
                var seq = reader.GetInt32(0);
                TelemetrySourceKind? source = reader.IsDBNull(3) ? null : (TelemetrySourceKind)reader.GetInt32(3);
                var gap = points.Count > 0 && (points[^1].Source != source
                    || points[^1].Sequence + 1 != seq
                    || (at - points[^1].At).TotalMilliseconds > 2.5 * interval);
                points.Add(new(seq, at, reader.IsDBNull(2) ? null : reader.GetDouble(2), source, gap));
            }
            reader.Close();
            if (points.Count != 0 && points[0].Value == null)
            {
                using var prior = Command(db, tx, SeenBefore, args);
                if (prior.ExecuteScalar() == null) initial = points.TakeWhile(p => p.Value == null).Count();
            }
        }

        var result = MetricHistory.Build(series, from, until, points, limit);
        return initial == 0 ? result : result with { BeforeFirstObservation = initial };
    }
}
