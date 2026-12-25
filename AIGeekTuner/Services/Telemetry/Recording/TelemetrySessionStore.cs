using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Services.Diagnostics;
using AIGeekTuner.Services.Storage;

namespace AIGeekTuner.Services.Telemetry.Recording
{
    internal interface IRecordingJournal
    {
        IDisposable? Acquire(string id);
        void Checkpoint(TelemetryRecordingSession session);
        string? Warning { get; }
    }

    public interface ITelemetrySessionStore
    {
        /// <summary>原子保存：写临时文件后覆盖式移动。返回最终文件路径。</summary>
        string Save(TelemetryRecordingSession session);

        /// <summary>加载全部会话；损坏的文件被跳过并计入 errors，绝不让页面炸掉。</summary>
        IReadOnlyList<TelemetryRecordingSession> LoadAll(out IReadOnlyList<string> errors);

        /// <summary>
        /// 读取历史列表所需的轻量元数据；不得反序列化完整 Samples。
        /// 默认实现保留旧替身兼容性，生产文件 store 覆盖为轻量 JSON 读取。
        /// </summary>
        IReadOnlyList<TelemetrySessionMetadata> LoadMetadata(out IReadOnlyList<string> errors)
        {
            var sessions = LoadAll(out errors);
            return sessions.Select(session => new TelemetrySessionMetadata(
                session.Id,
                session.StartedAtUtc,
                session.CompletedAtUtc,
                session.Summary?.SampleCount ?? session.Samples.Count)).ToArray();
        }

        TelemetryRecordingSession? Load(string sessionId);

        /// <summary>用于展示和诊断。已有 Summary 时可省略原始 Samples，不能用于重新保存和导出。</summary>
        TelemetryRecordingSession? LoadSummary(string sessionId) => Load(sessionId);
        bool Exists(string sessionId) => Load(sessionId) != null;

        bool Delete(string sessionId);

        string PathOf(string sessionId);
    }

    public sealed record TelemetrySessionMetadata(
        string Id,
        DateTimeOffset StartedAtUtc,
        DateTimeOffset? CompletedAtUtc,
        int SampleCount)
    {
        public bool? HasAnalysis { get; init; }
    }

    /// <summary>
    /// 文件存储：Sessions/{id}/session.json。M2 只记录 canonical 指标，
    /// 一个会话一个 JSON 足够（§10）；不做数据库与多格式。
    /// </summary>
    public sealed class TelemetrySessionStore : ITelemetrySessionStore
    {
        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly string _rootDirectory;

        public TelemetrySessionStore(string sessionsDirectory)
        {
            _rootDirectory = SessionPathGuard.RequireSafeRootDirectory(sessionsDirectory);
        }

        public TelemetrySessionStore(ApplicationDataPaths paths)
            : this(paths.SessionsDirectory)
        {
        }

        public string PathOf(string sessionId) =>
            Path.Combine(
                SessionPathGuard.RequireSessionDirectory(_rootDirectory, sessionId),
                "session.json");

        public string Save(TelemetryRecordingSession session)
        {
            ArgumentNullException.ThrowIfNull(session);
            var directory = SessionPathGuard.RequireSessionDirectory(_rootDirectory, session.Id);
            Directory.CreateDirectory(directory);
            var finalPath = Path.Combine(directory, "session.json");
            AtomicFileWriter.WriteJson(finalPath, session, SerializerOptions);
            return finalPath;
        }

        public IReadOnlyList<TelemetryRecordingSession> LoadAll(out IReadOnlyList<string> errors)
        {
            var sessions = new List<TelemetryRecordingSession>();
            var errorList = new List<string>();

            foreach (var directory in Directory.EnumerateDirectories(_rootDirectory))
            {
                var directoryName = Path.GetFileName(directory);
                if (!SessionPathGuard.TryGetSessionDirectory(
                        _rootDirectory,
                        directoryName,
                        out var safeDirectory)
                    || !SessionPathGuard.IsWithinRoot(_rootDirectory, safeDirectory))
                {
                    errorList.Add(directoryName);
                    continue;
                }

                var normalizedId = Path.GetFileName(safeDirectory);
                var file = Path.Combine(safeDirectory, "session.json");
                if (!File.Exists(file))
                {
                    continue;
                }

                try
                {
                    using var stream = File.OpenRead(file);
                    var session = JsonSerializer.Deserialize<TelemetryRecordingSession>(stream, SerializerOptions);
                    if (ArchiveValidation.Session(session)
                        && string.Equals(session.Id, normalizedId, StringComparison.Ordinal))
                    {
                        sessions.Add(session);
                    }
                    else
                    {
                        errorList.Add(directoryName);
                    }
                }
                catch (Exception exception)
                {
                    // 单个坏文件只记录并跳过（§41）。
                    ExceptionLogWriter.Write(exception, "Telemetry/session load");
                    errorList.Add(Path.GetFileName(directory));
                }
            }

            errors = errorList;
            return sessions.OrderByDescending(session => session.StartedAtUtc).ToList();
        }

        public TelemetryRecordingSession? Load(string sessionId)
        {
            if (!SessionPathGuard.TryGetSessionDirectory(_rootDirectory, sessionId, out var directory))
            {
                return null;
            }

            var file = Path.Combine(directory, "session.json");
            if (!File.Exists(file))
            {
                return null;
            }

            try
            {
                using var stream = File.OpenRead(file);
                var session = JsonSerializer.Deserialize<TelemetryRecordingSession>(stream, SerializerOptions);
                return ArchiveValidation.Session(session)
                    && string.Equals(session.Id, sessionId, StringComparison.Ordinal)
                    && string.Equals(
                        Path.GetFileName(directory),
                        session.Id,
                        StringComparison.Ordinal)
                    ? session
                    : null;
            }
            catch (Exception exception)
            {
                ExceptionLogWriter.Write(exception, "Telemetry/session load");
                return null;
            }
        }

        public bool Delete(string sessionId)
        {
            if (!SessionPathGuard.TryGetSessionDirectory(_rootDirectory, sessionId, out var directory)
                || !SessionPathGuard.IsWithinRoot(_rootDirectory, directory)
                || !Directory.Exists(directory)
                || SessionPathGuard.ContainsReparsePoint(directory))
            {
                return false;
            }

            Directory.Delete(directory, recursive: true);
            return true;
        }

        public IReadOnlyList<TelemetrySessionMetadata> LoadMetadata(
            out IReadOnlyList<string> errors)
        {
            var metadata = new List<TelemetrySessionMetadata>();
            var errorList = new List<string>();

            foreach (var directory in Directory.EnumerateDirectories(_rootDirectory))
            {
                var directoryName = Path.GetFileName(directory);
                if (!SessionPathGuard.TryGetSessionDirectory(
                        _rootDirectory,
                        directoryName,
                        out var safeDirectory)
                    || !SessionPathGuard.IsWithinRoot(_rootDirectory, safeDirectory))
                {
                    errorList.Add(directoryName);
                    continue;
                }

                var normalizedId = Path.GetFileName(safeDirectory);
                var file = Path.Combine(safeDirectory, "session.json");
                if (!File.Exists(file))
                {
                    continue;
                }

                try
                {
                    using var stream = File.OpenRead(file);
                    var header = JsonSerializer.Deserialize<Header>(stream, HeaderOptions);
                    if (header?.StartedAtUtc is not { } started || header.Id != normalizedId)
                    {
                        errorList.Add(directoryName);
                        continue;
                    }

                    var sampleCount = header.Summary?.SampleCount ?? CountLegacySamples(stream);
                    metadata.Add(new TelemetrySessionMetadata(
                        normalizedId, started, header.CompletedAtUtc, sampleCount));
                }
                catch (Exception exception)
                {
                    ExceptionLogWriter.Write(exception, "Telemetry/session metadata load");
                    errorList.Add(directoryName);
                }
            }

            errors = errorList;
            return metadata.OrderByDescending(item => item.StartedAtUtc).ToArray();
        }

        // 已完成的历史文件仅反序列化列表所需字段，避免为 Samples 建立 JSON DOM。
        private sealed record Header(string? Id, DateTimeOffset? StartedAtUtc,
            DateTimeOffset? CompletedAtUtc, Counts? Summary);
        private sealed record Counts(int? SampleCount);
        private static readonly JsonSerializerOptions HeaderOptions = new() { PropertyNameCaseInsensitive = true };

        private static int CountLegacySamples(Stream stream)
        {
            stream.Position = 0;
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            return (root.TryGetProperty("Samples", out var samples) || root.TryGetProperty("samples", out samples))
                && samples.ValueKind == JsonValueKind.Array ? samples.GetArrayLength() : 0;
        }
    }
}
