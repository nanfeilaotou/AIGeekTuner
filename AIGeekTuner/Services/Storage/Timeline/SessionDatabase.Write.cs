using System.IO;
using System.Text.Json;
using AIGeekTuner.Models.Incidents;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Telemetry.Recording;
using Microsoft.Data.Sqlite;

namespace AIGeekTuner.Services.Storage.Timeline;

internal sealed partial class SessionDatabase
{
    public void SetScenario(string id, string label)
    {
        RequireId(id);
        if (label.Length > 48 || label.Any(char.IsControl)) throw new ArgumentException("场景标签限 48 字、单行。");
        label = label.Trim();
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var find = Command(db, tx, "SELECT sid FROM sessions WHERE id=$id AND id=$id COLLATE BINARY", ("$id", id));
        if (find.ExecuteScalar() is not long sid) throw new InvalidDataException("录制尚未写入或已移除。");
        using var update = Command(db, tx, label.Length == 0 ? "DELETE FROM scenarios WHERE sid=$sid" :
            "INSERT INTO scenarios(sid,label) VALUES ($sid,$label) ON CONFLICT(sid) DO UPDATE SET label=excluded.label",
            ("$sid", sid), ("$label", label));
        update.ExecuteNonQuery();
        tx.Commit();
    }

    private readonly record struct Signal(TelemetryDeviceIdentity Device, TelemetryMetricKey Metric,
        TelemetryUnit Unit, TelemetrySourceKind Provider, string NativeId, string? Label);

    /// <summary>唯一写入者为本轮采样循环。每批只追加库中尚未提交的后缀。</summary>
    public bool Write(TelemetryRecordingSession session, string origin = "live",
        CancellationToken cancellation = default, SessionIncidentEnvelope? incidents = null)
    {
        RequireId(session.Id);
        cancellation.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(session.Status) || session.RequestedIntervalMs <= 0
            || (session.Status == RecordingStatus.Recording) != (session.CompletedAtUtc is null)
            || session.Summary is { } summary && summary.SampleCount != session.Samples.Count
            || origin != "live" && session.Status == RecordingStatus.Recording
            || incidents != null && incidents.SessionId != session.Id)
            throw new InvalidDataException("会话元数据不一致。");

        using var db = Open();
        using var tx = db.BeginTransaction();
        using var insert = Command(db, tx, """
            INSERT INTO sessions(id, origin, started_utc, interval_ms, status)
            VALUES($id, $origin, $start, $interval, 0) ON CONFLICT(id) DO NOTHING
            """, ("$id", session.Id), ("$origin", origin),
            ("$start", session.StartedAtUtc.UtcTicks), ("$interval", session.RequestedIntervalMs));
        var created = insert.ExecuteNonQuery() == 1;
        using var find = Command(db, tx, """
            SELECT sid, id, origin, started_utc, interval_ms, status, sample_count, event_count
            FROM sessions WHERE id=$id
            """, ("$id", session.Id));
        long sid;
        int samples, events;
        using (var row = find.ExecuteReader())
        {
            if (!row.Read() || row.GetString(1) != session.Id || row.GetString(2) != origin
                || row.GetInt64(3) != session.StartedAtUtc.UtcTicks || row.GetInt32(4) != session.RequestedIntervalMs)
                throw new InvalidDataException("同名会话身份冲突，拒绝覆盖。");

            sid = row.GetInt64(0);
            samples = row.GetInt32(6);
            events = row.GetInt32(7);
            if (!created && (origin != "live" || row.GetInt32(5) != (int)RecordingStatus.Recording))
                return false;
        }

        if (samples > session.Samples.Count || events > session.Events.Count)
            throw new InvalidDataException("检查点不能回退。");
        AppendSamples(db, tx, sid, session.Samples, samples, cancellation);
        for (var i = events; i < session.Events.Count; i++)
        {
            var item = session.Events[i];
            using var add = Command(db, tx, "INSERT INTO session_events VALUES ($sid,$i,$time,$payload)",
                ("$sid", sid), ("$i", i), ("$time", item.TimestampUtc.UtcTicks),
                ("$payload", JsonSerializer.Serialize(item, Json)));
            add.ExecuteNonQuery();
        }

        using var update = Command(db, tx, """
            UPDATE sessions SET ended_utc=$end, status=$status, sample_count=$samples, event_count=$events,
                initial_sources=$first, latest_sources=$last, summary=$summary WHERE sid=$sid
            """, ("$end", session.CompletedAtUtc?.UtcTicks), ("$status", (int)session.Status),
            ("$samples", session.Samples.Count), ("$events", session.Events.Count),
            ("$first", JsonSerializer.Serialize(session.InitialSources, Json)),
            ("$last", JsonSerializer.Serialize(session.LatestSources, Json)),
            ("$summary", session.Summary is null ? null : JsonSerializer.Serialize(session.Summary, Json)), ("$sid", sid));
        update.ExecuteNonQuery();
        if (incidents != null) WriteIncidents(db, tx, sid, incidents);
        cancellation.ThrowIfCancellationRequested();
        tx.Commit();
        return true;
    }

    private static void AppendSamples(SqliteConnection db, SqliteTransaction tx, long sid,
        IReadOnlyList<TelemetrySample> samples, int start, CancellationToken cancellation)
    {
        if (start == samples.Count) return;
        var signals = ReadSignals(db, tx, sid).ToDictionary(p => p.Value, p => p.Key);
        using var frame = Command(db, tx, "INSERT INTO samples VALUES($sid,$seq,$time,$duration)", ("$sid", sid));
        var sequence = frame.Parameters.Add("$seq", SqliteType.Integer);
        var time = frame.Parameters.Add("$time", SqliteType.Integer);
        var duration = frame.Parameters.Add("$duration", SqliteType.Integer);
        using var point = Command(db, tx, """
            INSERT INTO metric_samples(sid,seq,signal_id,ordinal,value,observed_utc)
            VALUES($sid,$seq,$signal,$ord,$value,$time)
            """, ("$sid", sid));
        var seq = point.Parameters.Add("$seq", SqliteType.Integer);
        var signal = point.Parameters.Add("$signal", SqliteType.Integer);
        var ordinal = point.Parameters.Add("$ord", SqliteType.Integer);
        var value = point.Parameters.Add("$value", SqliteType.Real);
        var observed = point.Parameters.Add("$time", SqliteType.Integer);
        frame.Prepare();
        point.Prepare();

        var frameKeys = new HashSet<(TelemetryDeviceKind Kind, string Device, string Metric)>();
        for (var i = start; i < samples.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var sample = samples[i];
            if (sample.Sequence <= 0 || i > 0 && sample.Sequence <= samples[i - 1].Sequence)
                throw new InvalidDataException("采样序号未严格递增。");
            sequence.Value = seq.Value = sample.Sequence;
            time.Value = sample.CapturedAtUtc.UtcTicks;
            duration.Value = sample.ReadDurationMs;
            frame.ExecuteNonQuery();
            frameKeys.Clear();
            for (var n = 0; n < sample.Readings.Count; n++)
            {
                var r = sample.Readings[n];
                if (!frameKeys.Add((r.Device.Kind, r.Device.DeviceKey, r.MetricKey.Value)))
                    throw new InvalidDataException("同一帧含重复设备指标，无法计算有效覆盖率。");
                if (!double.IsFinite(r.Value)) throw new InvalidDataException("指标不是有限数值。");
                var key = new Signal(r.Device, r.MetricKey, r.Unit, r.Source, r.SourceMetricId, r.SourceLabel);
                if (!signals.TryGetValue(key, out var id))
                {
                    id = signals.Count + 1;
                    using var add = Command(db, tx, """
                        INSERT INTO signals VALUES ($sid,$id,$kind,$key,$name,$metric,$unit,$provider,$native,$label)
                        """, ("$sid", sid), ("$id", id), ("$kind", (int)r.Device.Kind),
                        ("$key", r.Device.DeviceKey), ("$name", r.Device.DisplayName),
                        ("$metric", r.MetricKey.Value), ("$unit", (int)r.Unit),
                        ("$provider", (int)r.Source), ("$native", r.SourceMetricId), ("$label", r.SourceLabel));
                    add.ExecuteNonQuery();
                    signals.Add(key, id);
                }

                signal.Value = id;
                ordinal.Value = n;
                value.Value = r.Value;
                observed.Value = r.CapturedAtUtc.UtcTicks;
                point.ExecuteNonQuery();
            }
        }
    }

    private static Dictionary<int, Signal> ReadSignals(SqliteConnection db, SqliteTransaction tx, long sid)
    {
        using var command = Command(db, tx, """
            SELECT signal_id, kind, device_key, device_name, metric, unit, provider, native_id, label
            FROM signals WHERE sid=$sid
            """, ("$sid", sid));
        using var row = command.ExecuteReader();
        var signals = new Dictionary<int, Signal>();
        while (row.Read())
        {
            var device = new TelemetryDeviceIdentity((TelemetryDeviceKind)row.GetInt32(1),
                row.GetString(2), row.GetString(3));
            signals.Add(row.GetInt32(0), new(device, new(row.GetString(4)), (TelemetryUnit)row.GetInt32(5),
                (TelemetrySourceKind)row.GetInt32(6), row.GetString(7), row.IsDBNull(8) ? null : row.GetString(8)));
        }
        return signals;
    }
}
