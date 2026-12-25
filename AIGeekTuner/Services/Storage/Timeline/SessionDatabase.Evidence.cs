using System.IO;
using System.Text.Json;
using AIGeekTuner.Models.Incidents;
using AIGeekTuner.Services.Telemetry.Recording;
using Microsoft.Data.Sqlite;

namespace AIGeekTuner.Services.Storage.Timeline;

internal sealed partial class SessionDatabase
{
    private static long FindFinished(SqliteConnection db, SqliteTransaction tx, string id)
    {
        RequireId(id);
        using var find = Command(db, tx,
            "SELECT sid FROM sessions WHERE id=$id AND id=$id COLLATE BINARY AND status<>0", ("$id", id));
        return find.ExecuteScalar() is long sid ? sid : throw new InvalidDataException("会话不存在或未完成。");
    }

    public void SaveIncidents(SessionIncidentEnvelope envelope)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        WriteIncidents(db, tx, FindFinished(db, tx, envelope.SessionId), envelope);
        tx.Commit();
    }

    private static void WriteIncidents(SqliteConnection db, SqliteTransaction tx, long sid,
        SessionIncidentEnvelope envelope)
    {
        if (envelope.Incidents.Count > IncidentQuery.MaxResultsCap)
            throw new InvalidDataException("事件数超过查询上限。");
        // 证据 ID 由查询生成。已有报告引用它们时，不能用另一批同编号事件替换。
        using var guard = Command(db, tx, "SELECT 1 FROM diagnoses WHERE sid=$sid", ("$sid", sid));
        if (guard.ExecuteScalar() != null) throw new InvalidOperationException("已分析会话的事件不可替换。");
        using var query = Command(db, tx, """
            DELETE FROM incident_queries WHERE sid=$sid;
            INSERT INTO incident_queries(sid,header) VALUES ($sid,$header);
            """, ("$sid", sid), ("$header", JsonSerializer.Serialize(envelope with { Incidents = [] }, Json)));
        query.ExecuteNonQuery();
        for (var i = 0; i < envelope.Incidents.Count; i++)
        {
            var incident = envelope.Incidents[i];
            using var command = Command(db, tx, """
                INSERT INTO incidents(sid,ordinal,evidence_id,occurred_utc,payload) VALUES($sid,$i,$id,$time,$data)
                """, ("$sid", sid), ("$i", i), ("$id", incident.EvidenceId),
                ("$time", incident.OccurredAtUtc.UtcTicks), ("$data", JsonSerializer.Serialize(incident, Json)));
            command.ExecuteNonQuery();
        }
    }

    public SessionIncidentEnvelope? LoadIncidents(string id)
    {
        RequireId(id);
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var query = Command(db, tx, """
            SELECT header FROM incident_queries JOIN sessions USING(sid) WHERE id=$id
            """, ("$id", id));
        if (query.ExecuteScalar() is not string json) return null;
        var header = Parse<SessionIncidentEnvelope>(json);
        if (header.SessionId != id) return null;
        using var command = Command(db, tx, """
            SELECT payload FROM incidents JOIN sessions USING(sid) WHERE id=$id ORDER BY ordinal
            """, ("$id", id));
        using var reader = command.ExecuteReader();
        var rows = new List<WindowsIncident>();
        while (reader.Read()) rows.Add(Parse<WindowsIncident>(reader.GetString(0)));
        var result = header with { Incidents = rows };
        return ArchiveValidation.Incidents(result) ? result : null;
    }

    public bool HasAnalysis(string id)
    {
        RequireId(id);
        using var db = Open();
        using var query = Command(db, null,
            "SELECT 1 FROM diagnoses JOIN sessions USING(sid) WHERE id=$id AND id=$id COLLATE BINARY", ("$id", id));
        return query.ExecuteScalar() != null;
    }

    public SessionAnalysisEnvelope? LoadAnalysis(string id)
    {
        RequireId(id);
        using var db = Open();
        using var query = Command(db, null,
            "SELECT envelope FROM diagnoses JOIN sessions USING(sid) WHERE id=$id", ("$id", id));
        if (query.ExecuteScalar() is not string json) return null;
        var envelope = Parse<SessionAnalysisEnvelope>(json);
        return envelope.SessionId == id && ArchiveValidation.Analysis(envelope) ? envelope : null;
    }

    public void SaveAnalysis(SessionAnalysisEnvelope envelope)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        var sid = FindFinished(db, tx, envelope.SessionId);
        using var command = Command(db, tx, """
            INSERT INTO diagnoses VALUES($sid,$at,$body)
            ON CONFLICT(sid) DO UPDATE SET analyzed_utc=excluded.analyzed_utc, envelope=excluded.envelope
            """, ("$sid", sid), ("$at", envelope.AnalyzedAtUtc.UtcTicks),
            ("$body", JsonSerializer.Serialize(envelope, Json)));
        command.ExecuteNonQuery();
        tx.Commit();
    }
}
