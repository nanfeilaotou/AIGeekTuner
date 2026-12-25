using System.IO;
using System.Text.Json;
using AIGeekTuner.Models.Incidents;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Services.Diagnostics;
using AIGeekTuner.Services.Incidents;
using AIGeekTuner.Services.Telemetry.Recording;
using Microsoft.Data.Sqlite;

namespace AIGeekTuner.Services.Storage.Timeline;

/// <summary>
/// 新录制只写 SQLite。旧版或整库不可用时的 JSON 由原来的文件存储处理。
/// 导入保留源文件。每次查询、分析、导出均按同一个路由选择数据源。
/// </summary>
internal sealed class SessionArchive : ITelemetrySessionStore, ISessionIncidentStore, IRecordingJournal
{
    private readonly TelemetrySessionStore _files;
    private readonly SessionIncidentStore _legacyIncidents;
    private readonly Lazy<SessionDatabase?> _database;
    public SessionDatabase? Database => _database.Value;
    public string? Warning { get; private set; }
    public int Recovered { get; private set; }

    public SessionArchive(ApplicationDataPaths paths, long capacity = SessionDatabase.DefaultCapacity)
    {
        _files = new TelemetrySessionStore(paths);
        _legacyIncidents = new SessionIncidentStore(paths.SessionsDirectory);
        _database = new Lazy<SessionDatabase?>(() =>
        {
            try
            {
                var db = new SessionDatabase(Path.Combine(paths.RootDirectory, "Timeline"), capacity);
                try { Recovered = db.RecoverInterrupted(findFallback: _files.Load); }
                catch (Exception error) when (IsStorageError(error))
                {
                    Report(error, "存在未能恢复的录制，请检查历史库后重试。");
                }
                return db;
            }
            catch (Exception error) when (IsStorageError(error) || error is TypeInitializationException or DllNotFoundException)
            {
                Report(error, "历史库不可用，本次运行使用 JSON 保存，无法提供中断恢复。");
                return null;
            }
        });
    }

    internal static bool IsStorageError(Exception error) => error is SqliteException or IOException
        or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException;

    private void Report(Exception error, string message)
    {
        Warning = message;
        ExceptionLogWriter.Write(error, "Timeline/storage");
    }

    // 同名 JSON 与未完成的检查点同时存在意味着终写入降级。文件保存了更完整的尾部。
    internal bool UseDatabase(string id)
    {
        if (Database is not { } db) return false;
        if (!File.Exists(_files.PathOf(id))) return true;
        return db.IsFinal(id);
    }

    public IDisposable? Acquire(string id) => Database?.AcquireLease(id);

    public void Checkpoint(TelemetryRecordingSession session) => Database?.Write(session);

    public string Save(TelemetryRecordingSession session)
    {
        if (Database is { } db)
        {
            try
            {
                if (!db.Write(session)) throw new InvalidOperationException("会话已经封存。");
                return db.DatabasePath;
            }
            catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
            {
                Report(error, "数据库写入失败，已改用 JSON 保存。请检查历史库空间和权限。");
            }
        }
        return _files.Save(session);
    }

    public TelemetryRecordingSession? Load(string id) => Read(id, false);
    public TelemetryRecordingSession? LoadSummary(string id) => Read(id, true);

    private TelemetryRecordingSession? Read(string id, bool summaryOnly)
    {
        if (!SessionPathGuard.TryNormalizeId(id, out _)) return null;
        try
        {
            return UseDatabase(id) ? Database!.Load(id, summaryOnly) : _files.Load(id);
        }
        catch (Exception error) when (IsStorageError(error))
        {
            Report(error, "会话读取失败，请检查历史库。");
            return _files.Load(id);
        }
    }

    public bool Exists(string id) => SessionPathGuard.TryNormalizeId(id, out _) &&
        (File.Exists(_files.PathOf(id)) || Database?.Contains(id) == true);

    public string PathOf(string id) => UseDatabase(id) ? Database!.DatabasePath : _files.PathOf(id);

    public bool Delete(string id)
    {
        if (!SessionPathGuard.TryNormalizeId(id, out _)) return false;
        if (!UseDatabase(id)) return _files.Delete(id);
        return DeleteIndexed([id]) > 0;
    }

    public int DeleteIndexed(IReadOnlyList<string> ids)
    {
        if (Database == null) return 0;
        var count = Database.DeleteFinished(ids);
        foreach (var id in ids)
        {
            // 导入的文件夹属于旧版备份，清理库时绝不删除。只回收已删除会话的语音缓存。
            if (Database.Contains(id) || File.Exists(_files.PathOf(id))) continue;
            var folder = Path.GetDirectoryName(_files.PathOf(id))!;
            try
            {
                File.Delete(Path.Combine(folder, "voice.wav"));
                File.Delete(Path.Combine(folder, "voice.wav.meta.json"));
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder);
            }
            catch (Exception error) when (IsStorageError(error))
            {
                Report(error, "历史已删除，部分语音缓存未能清理。");
            }
        }
        return count;
    }

    public IReadOnlyList<TelemetrySessionMetadata> LoadMetadata(out IReadOnlyList<string> errors) =>
        Metadata(out errors, int.MaxValue);

    public IReadOnlyList<TelemetrySessionMetadata> Metadata(out IReadOnlyList<string> errors, int limit)
    {
        var entries = new Dictionary<string, TelemetrySessionMetadata>(StringComparer.OrdinalIgnoreCase);
        var failures = new List<string>();
        try
        {
            var files = _files.LoadMetadata(out var invalid);
            foreach (var file in files) entries[file.Id] = file;
            failures.AddRange(invalid);
            if (Database is { } db)
            {
                HistoryCursor? cursor = null;
                var remaining = limit;
                while (remaining > 0)
                {
                    var take = Math.Min(remaining, 200);
                    var page = db.Page(before: cursor, limit: take);
                    foreach (var item in page)
                    {
                        if (item.Status == RecordingStatus.Interrupted && entries.ContainsKey(item.Id)) continue;
                        entries[item.Id] = new(item.Id, item.Start, item.End, item.SampleCount);
                    }
                    if (page.Count < take) break;
                    remaining -= page.Count;
                    cursor = page[^1].Cursor;
                }
            }
        }
        catch (Exception error) when (IsStorageError(error))
        {
            failures.Add("timeline");
            Report(error, "部分历史记录暂时不可用。");
        }
        errors = failures;
        return entries.Values.OrderByDescending(e => e.StartedAtUtc)
            .ThenByDescending(e => e.Id, StringComparer.OrdinalIgnoreCase).Take(limit).ToArray();
    }

    public IReadOnlyList<TelemetryRecordingSession> LoadAll(out IReadOnlyList<string> errors) =>
        LoadMetadata(out errors).Select(m => Load(m.Id)).OfType<TelemetryRecordingSession>().ToArray();

    public (int Imported, int Skipped, int Failed) ImportLegacy(CancellationToken cancellation)
    {
        var db = Database ?? throw new InvalidOperationException("历史库不可用。");
        var items = _files.LoadMetadata(out var invalid);
        int imported = 0, skipped = 0, failed = invalid.Count;
        foreach (var item in items)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                if (db.Contains(item.Id) || SessionAnalysis.OfflineCase.IsDemo(item.Id)) { skipped++; continue; }
                var session = _files.Load(item.Id) ?? throw new InvalidDataException();
                if (session.Status == RecordingStatus.Recording || session.CompletedAtUtc == null
                    || session.Samples is null || session.Events is null
                    || session.Samples.Any(r => r?.Readings == null || r.Readings.Any(p =>
                        p?.Device == null || string.IsNullOrWhiteSpace(p.MetricKey?.Value))))
                    throw new InvalidDataException("旧会话字段缺失。");
                // 使用确定性原始数据重算统计。不把未经再次校验的旧模型输出迁入库。
                session = session with { Summary = TelemetrySessionAnalyzer.Analyze(session) };
                if (db.Write(session, "import", cancellation, _legacyIncidents.Load(item.Id))) imported++;
                else skipped++;
            }
            catch (Exception error) when (IsStorageError(error))
            {
                ExceptionLogWriter.Write(error, "Timeline/legacy import");
                failed++;
            }
        }
        return (imported, skipped, failed);
    }

    string ISessionIncidentStore.PathOf(string id) =>
        UseDatabase(id) ? Database!.DatabasePath : _legacyIncidents.PathOf(id);

    string ISessionIncidentStore.Save(SessionIncidentEnvelope envelope)
    {
        if (!UseDatabase(envelope.SessionId)) return _legacyIncidents.Save(envelope);
        Database!.SaveIncidents(envelope);
        return Database.DatabasePath;
    }

    SessionIncidentEnvelope? ISessionIncidentStore.Load(string id)
    {
        try { return UseDatabase(id) ? Database!.LoadIncidents(id) : _legacyIncidents.Load(id); }
        catch (Exception error) when (IsStorageError(error))
        {
            Report(error, "系统事件读取失败。");
            return null;
        }
    }
}
