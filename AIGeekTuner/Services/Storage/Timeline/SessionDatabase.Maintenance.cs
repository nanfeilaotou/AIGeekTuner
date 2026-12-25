using System.IO;
using AIGeekTuner.Models.Sessions;

namespace AIGeekTuner.Services.Storage.Timeline;

internal sealed record ArchiveUsage(long UsedBytes, long FileBytes, long WalBytes,
    long CapacityBytes, int CompletedCount, int InProgressCount);

internal sealed partial class SessionDatabase
{
    public ArchiveUsage Usage()
    {
        using var db = Open();
        var used = (Scalar(db, "PRAGMA page_count") - Scalar(db, "PRAGMA freelist_count"))
            * Scalar(db, "PRAGMA page_size");
        var wal = new FileInfo(DatabasePath + "-wal");
        return new(used, new FileInfo(DatabasePath).Length, wal.Exists ? wal.Length : 0, _capacity,
            (int)Scalar(db, "SELECT count(*) FROM sessions WHERE status<>0"),
            (int)Scalar(db, "SELECT count(*) FROM sessions WHERE status=0"));
    }

    // 只预览确实已结束的库内会话。仅删除使用者确认过的 ID，预览后插入的历史不会被误删。
    public IReadOnlyList<string> Expired(DateTimeOffset cutoff)
    {
        using var db = Open();
        using var query = Command(db, null, """
            SELECT id FROM sessions WHERE status<>0 AND ended_utc < $before ORDER BY ended_utc,id
            """, ("$before", cutoff.UtcTicks));
        using var reader = query.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    public int DeleteFinished(IEnumerable<string> ids, CancellationToken cancellation = default) =>
        RemoveSessions(ids, cancellation).Count;

    internal IReadOnlyList<string> RemoveSessions(IEnumerable<string> ids, CancellationToken cancellation = default)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        // 先顺序清空最宽的子表，避免对每一帧触发一次大量行的级联删除。
        // 同一事务和相同的 status 条件保证活跃录制不会被清空。
        using var points = Command(db, tx, """
            DELETE FROM metric_samples WHERE sid=(
                SELECT sid FROM sessions WHERE id=$id AND id=$id COLLATE BINARY AND status<>0)
            """);
        var target = points.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
        using var delete = Command(db, tx, "DELETE FROM sessions WHERE id=$id AND id=$id COLLATE BINARY AND status<>0");
        var identifier = delete.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
        var removed = new List<string>();
        foreach (var id in ids)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireId(id);
            target.Value = identifier.Value = id;
            points.ExecuteNonQuery();
            cancellation.ThrowIfCancellationRequested();
            if (delete.ExecuteNonQuery() == 1) removed.Add(id);
        }
        tx.Commit();
        return removed;
    }

    // Windows 进程意外结束后会自动释放独占句柄。不能只凭心跳时间或 status 判断另一个实例已退出。
    public FileStream AcquireLease(string id)
    {
        RequireId(id);
        var path = Path.Combine(Path.GetDirectoryName(DatabasePath)!, id + ".lease");
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("不支持重解析点租约。");
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
            FileOptions.DeleteOnClose);
    }

    public int RecoverInterrupted(CancellationToken cancellation = default,
        Func<string, TelemetryRecordingSession?>? findFallback = null,
        Action<Exception>? onFailure = null)
    {
        var ids = new List<string>();
        using (var db = Open())
        using (var command = Command(db, null, "SELECT id FROM sessions WHERE status=0"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) ids.Add(reader.GetString(0));

        var recovered = 0;
        foreach (var id in ids)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                if (RecoverOne(id, cancellation, findFallback)) recovered++;
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
            {
                // 另一个实例持有租约。
            }
            catch (Exception error) when (SessionArchive.IsStorageError(error))
            {
                // 保留损坏的原记录，其他会话仍要独立尝试。不要吞掉取消。
                Diagnostics.ExceptionLogWriter.Write(error, "Timeline/recover");
                onFailure?.Invoke(error);
            }
        }
        return recovered;
    }

    private bool RecoverOne(string id, CancellationToken cancellation,
        Func<string, TelemetryRecordingSession?>? findFallback)
    {
        using var lease = AcquireLease(id);
        var session = Load(id, cancellation: cancellation);
        if (session is not { Status: RecordingStatus.Recording }) return false;
        // 正常停止时若库已满，完整的回退 JSON 优先于较短的检查点。
        var fallback = findFallback?.Invoke(id);
        if (fallback is { Status: RecordingStatus.Completed, CompletedAtUtc: not null }
            && fallback.Id == id && fallback.StartedAtUtc == session.StartedAtUtc
            && fallback.Samples.Count >= session.Samples.Count)
        {
            using var db = Open();
            using var remove = Command(db, null,
                "DELETE FROM sessions WHERE id=$id AND status=0", ("$id", id));
            remove.ExecuteNonQuery();
            return false;
        }
        var interrupted = session with
        {
            Status = RecordingStatus.Interrupted,
            CompletedAtUtc = session.Samples.LastOrDefault()?.CapturedAtUtc ?? session.StartedAtUtc
        };
        var summary = Telemetry.Recording.TelemetrySessionAnalyzer.Analyze(interrupted);
        return Write(interrupted with { Summary = summary }, cancellation: cancellation);
    }
}
