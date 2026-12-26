using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIGeekTuner.Services.Telemetry.Recording;
using Microsoft.Data.Sqlite;

namespace AIGeekTuner.Services.Storage.Timeline;

/// <summary>一项操作一个短连接。调用方在后台线程执行同步 SQLite 操作。</summary>
internal sealed partial class SessionDatabase
{
    internal const long DefaultCapacity = 512L * 1024 * 1024;
    private const int ApplicationId = 0x41475432; // AGT2
    private static readonly string[] Migrations =
        ["001-telemetry.sql", "002-evidence.sql", "003-reports.sql", "004-scenarios.sql"];
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    private readonly string _connectionString;
    private readonly long _capacity;

    public string DatabasePath { get; }

    public SessionDatabase(string root, long capacityBytes = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacityBytes, 128 * 1024L);
        var folder = SessionPathGuard.RequireSafeRootDirectory(root);
        DatabasePath = Path.Combine(folder, "timeline.sqlite");
        _capacity = capacityBytes;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 2,
            Cache = SqliteCacheMode.Private
        }.ToString();
        using var connection = Open(initialize: true);
        Migrate(connection);
    }

    internal SqliteConnection Open(bool initialize = false)
    {
        // 每次重新检查，拒绝意外重建已移动的库或跟随受管理文件的重解析点。
        if (!initialize && !File.Exists(DatabasePath))
            throw new FileNotFoundException("历史库已移动。");
        SessionPathGuard.RequireSafeRootDirectory(Path.GetDirectoryName(DatabasePath)!);
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            if (SessionPathGuard.HasReparsePoint(DatabasePath + suffix))
                throw new IOException("历史库路径包含重解析点。");

        var db = new SqliteConnection(_connectionString);
        try
        {
            db.Open();
            var appId = Scalar(db, "PRAGMA application_id");
            var version = Scalar(db, "PRAGMA user_version");
            if (version > Migrations.Length || version < 0
                || appId != ApplicationId && (!initialize || appId != 0 || version != 0
                    || Scalar(db, "SELECT count(*) FROM sqlite_master") != 0))
                throw new InvalidDataException("不兼容的历史库，已停止写入。");
            if (initialize && !string.Equals(Convert.ToString(Query(db, "PRAGMA journal_mode=WAL")),
                    "wal", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("无法启用 WAL。");

            var pages = _capacity / Scalar(db, "PRAGMA page_size");
            Execute(db, $"PRAGMA max_page_count={pages}; PRAGMA synchronous=NORMAL; " +
                "PRAGMA wal_autocheckpoint=512; PRAGMA journal_size_limit=4194304;");
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static void Migrate(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        using var version = Command(db, tx, "PRAGMA user_version");
        var current = Convert.ToInt32(version.ExecuteScalar());
        if (current > Migrations.Length) throw new InvalidDataException("不支持更高版本的历史库。");
        for (var i = current; i < Migrations.Length; i++)
        {
            using var stream = typeof(SessionDatabase).Assembly.GetManifestResourceStream(Migrations[i])
                ?? throw new InvalidDataException("缺少历史库迁移脚本。");
            using var script = new StreamReader(stream);
            using var ddl = Command(db, tx, script.ReadToEnd() +
                $"\nPRAGMA application_id={ApplicationId}; PRAGMA user_version={i + 1};");
            ddl.ExecuteNonQuery();
        }
        tx.Commit();
    }

    internal static SqliteCommand Command(
        SqliteConnection db, SqliteTransaction? tx, string sql, params (string Key, object? Value)[] args)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (key, value) in args) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command;
    }

    internal static void Execute(SqliteConnection db, string sql)
    {
        using var command = Command(db, null, sql);
        command.ExecuteNonQuery();
    }

    private static object? Query(SqliteConnection db, string sql)
    {
        using var command = Command(db, null, sql);
        return command.ExecuteScalar();
    }

    internal static long Scalar(SqliteConnection db, string sql) => Convert.ToInt64(Query(db, sql));

    private static DateTimeOffset Utc(long ticks) => new(ticks, TimeSpan.Zero);

    private static T Parse<T>(string value) =>
        JsonSerializer.Deserialize<T>(value, Json) ?? throw new InvalidDataException("历史记录内容为空。");

    private static void RequireId(string id)
    {
        if (!SessionPathGuard.TryNormalizeId(id, out _))
            throw new ArgumentException("无效的录制 ID。", nameof(id));
    }
}
