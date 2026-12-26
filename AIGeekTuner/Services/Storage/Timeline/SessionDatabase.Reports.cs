using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Telemetry.Recording;
using Microsoft.Data.Sqlite;

namespace AIGeekTuner.Services.Storage.Timeline;

internal sealed record ReportRequest(string Id, AnalysisRange? Range = null, long? Revision = null);
internal sealed record ReportInfo(long Revision, DateTimeOffset Analyzed, AnalysisRange? Range, string? Snapshot);
internal sealed record SavedReport(ReportInfo Info, SessionAnalysisEnvelope Analysis)
{
    // 早期只有结果、未封存请求的整段报告可读，但不能从当前录制反推当时提交过哪些引用。
    public bool MissingContext => Info.Range == null &&
        (string.IsNullOrWhiteSpace(Analysis.ContextJson) || Analysis.ContextJson.Trim() == "{}");
}
internal sealed record ReportPage(ReportFacts Facts, IReadOnlyList<ReportInfo> Versions, SavedReport? Saved,
    bool Rejected);

internal sealed partial class SessionDatabase
{
    // 旧调用方始终指向最近的整段分析，绝不能让选区覆盖原语音或默认导出。
    public SessionAnalysisEnvelope? LoadAnalysis(string id) => ReadReport(id)?.Analysis;
    public void SaveAnalysis(SessionAnalysisEnvelope envelope) => AppendReport(envelope, null);

    public ReportPage OpenReport(ReportRequest request, bool includeSamples = false, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var id = request.Id;
        if (request.Range != null && request.Range.Id != id) throw new InvalidDataException("范围归属错误。");
        // 报告目录、版本、统计与系统事件共用一个 WAL 读取快照。
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var sid = FindFinished(db, tx, id);
        var versions = Reports(db, tx, id);
        var selected = request.Revision is { } revision
            ? versions.SingleOrDefault(v => v.Revision == revision)
            : versions.FirstOrDefault(v => v.Range == request.Range);
        if (request.Revision != null && (selected == null || selected.Range != request.Range))
            throw new InvalidDataException("指定报告已被删除或不在该范围。");
        var facts = request.Range is { IsWellFormed: true } range ? ReadSelection(db, tx, sid, range, token) :
            request.Range != null ? throw new InvalidDataException("选区格式错误。") :
            FullFacts(db, tx, id, includeSamples, token);
        token.ThrowIfCancellationRequested();
        if (selected == null) return new(facts, versions, null, false);
        var saved = ReadReport(db, tx, id, selected.Revision);
        // 未通过复核仍可以看原始读数，但不展示报告、引用或读取其他版本兜底。
        var rejected = saved == null || saved.Info != selected ||
            !saved.MissingContext && !facts.Matches(saved.Analysis, legacy: selected.Snapshot == null);
        return new(facts, versions, rejected ? null : saved, rejected);
    }

    private static ReportFacts FullFacts(SqliteConnection db, SqliteTransaction tx, string id,
        bool includeSamples, CancellationToken token) => new(
            Load(db, tx, id, !includeSamples, token) ?? throw new InvalidDataException("找不到录制。"),
            ReadIncidents(db, tx, id));

    private static string Identity(string? rangeJson, string context) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((rangeJson ?? "whole") + "\n" + context)));

    public IReadOnlyList<ReportInfo> Reports(string id)
    {
        RequireId(id);
        using var db = Open();
        return Reports(db, null, id);
    }

    private static IReadOnlyList<ReportInfo> Reports(SqliteConnection db, SqliteTransaction? tx, string id)
    {
        using var query = Command(db, tx, """
            SELECT report_id, analyzed_utc, range_json, snapshot
            FROM diagnoses JOIN sessions USING(sid)
            WHERE id=$id AND id=$id COLLATE BINARY ORDER BY report_id DESC
            """, ("$id", id));
        using var reader = query.ExecuteReader();
        List<ReportInfo> rows = [];
        while (reader.Read())
        {
            AnalysisRange? range = null;
            if (!reader.IsDBNull(2))
            {
                try { range = Parse<AnalysisRange>(reader.GetString(2)); }
                catch (Exception error) when (error is JsonException or InvalidDataException) { continue; }
                if (range.Id != id || !range.IsWellFormed) continue;
            }
            rows.Add(new(reader.GetInt64(0), Utc(reader.GetInt64(1)), range,
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }
        return rows;
    }

    public SavedReport? ReadReport(string id, long? revision = null)
    {
        RequireId(id);
        using var db = Open();
        return ReadReport(db, null, id, revision);
    }

    private static SavedReport? ReadReport(SqliteConnection db, SqliteTransaction? tx, string id, long? revision)
    {
        var where = revision.HasValue ? "report_id=$revision" : "range_json IS NULL";
        using var query = Command(db, tx, $"""
            SELECT report_id, analyzed_utc, range_json, snapshot, envelope
            FROM diagnoses JOIN sessions USING(sid) WHERE id=$id AND id=$id COLLATE BINARY AND {where}
            ORDER BY report_id DESC LIMIT 1
            """, ("$id", id), ("$revision", revision));
        using var row = query.ExecuteReader();
        if (!row.Read()) return null;
        SessionAnalysisEnvelope body;
        try { body = Parse<SessionAnalysisEnvelope>(row.GetString(4)); }
        catch (Exception error) when (error is JsonException or InvalidDataException) { return null; }
        if (body.SessionId != id || !ArchiveValidation.Analysis(body)) return null;
        var json = row.IsDBNull(2) ? null : row.GetString(2);
        var digest = row.IsDBNull(3) ? null : row.GetString(3);
        if (digest != null && digest != Identity(json, body.ContextJson)) return null;
        var range = json == null ? null : Parse<AnalysisRange>(json);
        if (range != null && (range.Id != id || !range.IsWellFormed)) return null;
        return new(new(row.GetInt64(0), Utc(row.GetInt64(1)), range, digest), body);
    }

    public ReportInfo AppendReport(SessionAnalysisEnvelope envelope, AnalysisRange? range,
        CancellationToken cancellation = default)
    {
        if (!ArchiveValidation.Analysis(envelope) || range != null &&
            (range.Id != envelope.SessionId || !range.IsWellFormed))
            throw new InvalidDataException("报告与选区不匹配。");
        cancellation.ThrowIfCancellationRequested();
        var json = range == null ? null : JsonSerializer.Serialize(range, Json);
        var snapshot = Identity(json, envelope.ContextJson);
        using var db = Open();
        using var tx = db.BeginTransaction();
        var sid = FindFinished(db, tx, envelope.SessionId);
        // 和保存共享同一事务，拒绝被替换的录制、变化的事件和来自别处的快照。
        if (range != null || !string.IsNullOrWhiteSpace(envelope.ContextJson) && envelope.ContextJson.Trim() != "{}")
        {
            var facts = range != null ? ReadSelection(db, tx, sid, range, cancellation) :
                FullFacts(db, tx, envelope.SessionId, false, cancellation);
            if (!facts.Matches(envelope))
                throw new InvalidDataException("报告引用或证据快照与原范围不一致。");
        }
        using var command = Command(db, tx, """
            INSERT INTO diagnoses(sid, analyzed_utc, range_json, snapshot, envelope)
            VALUES ($sid, $at, $range, $snapshot, $body) RETURNING report_id
            """, ("$sid", sid), ("$at", envelope.AnalyzedAtUtc.UtcTicks),
            ("$range", json), ("$snapshot", snapshot), ("$body", JsonSerializer.Serialize(envelope, Json)));
        var revision = (long)command.ExecuteScalar()!;
        cancellation.ThrowIfCancellationRequested();
        tx.Commit();
        return new(revision, envelope.AnalyzedAtUtc, range, snapshot);
    }
}
