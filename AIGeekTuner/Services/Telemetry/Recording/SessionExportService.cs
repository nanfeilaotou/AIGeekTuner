using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using AIGeekTuner.Models.Incidents;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Incidents;
using AIGeekTuner.Services.Safety;
using AIGeekTuner.Services.SessionAnalysis;
using AIGeekTuner.Services.Storage;
using AIGeekTuner.Services.Storage.Timeline;
using AIGeekTuner.Services.Diagnostics;

namespace AIGeekTuner.Services.Telemetry.Recording;

public interface ISessionExportService
{
    Task<string> ExportReportAsync(
        string sessionId,
        string destinationPath,
        CancellationToken cancellationToken = default);

    Task<string> ExportEvidencePackageAsync(
        string sessionId,
        string destinationPath,
        CancellationToken cancellationToken = default);
}

public sealed class SessionExportException : Exception
{
    public SessionExportException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Exports already persisted session facts. It never samples telemetry, calls
/// Windows Event Log, or invokes an AI/voice service.
/// </summary>
public sealed class SessionExportService : ISessionExportService
{
    private static readonly Encoding Utf8WithoutBom = new UTF8Encoding(false);

    private readonly ITelemetrySessionStore _sessionStore;
    private readonly ISessionAnalysisStore _analysisStore;
    private readonly ISessionIncidentStore _incidentStore;

    public SessionExportService(
        ITelemetrySessionStore sessionStore,
        ISessionAnalysisStore analysisStore,
        ISessionIncidentStore incidentStore)
    {
        _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        _analysisStore = analysisStore ?? throw new ArgumentNullException(nameof(analysisStore));
        _incidentStore = incidentStore ?? throw new ArgumentNullException(nameof(incidentStore));
    }

    public Task<string> ExportReportAsync(string sessionId, string destinationPath,
        CancellationToken cancellationToken = default) =>
        ExportAsync(new(sessionId), destinationPath, false, cancellationToken);

    public Task<string> ExportEvidencePackageAsync(string sessionId, string destinationPath,
        CancellationToken cancellationToken = default) =>
        ExportAsync(new(sessionId), destinationPath, true, cancellationToken);

    internal async Task<string> ExportAsync(ReportRequest request, string destinationPath, bool package,
        CancellationToken cancellationToken = default, bool exact = false)
    {
        try
        {
            var bundle = await Task.Run(() => LoadBundleAsync(request, exact, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            if (package) await WriteZipAtomicallyAsync(destinationPath, bundle, cancellationToken).ConfigureAwait(false);
            else await AtomicFileWriter.WriteTextAsync(destinationPath, BuildMarkdown(bundle), cancellationToken);
            return Path.GetFullPath(destinationPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
        {
            throw new SessionExportException("导出失败，请确认范围和保存目录。", exception);
        }
    }

    internal static string BuildMarkdownForTests(
        TelemetryRecordingSession session,
        SessionIncidentEnvelope? incidents,
        SessionAnalysisEnvelope? analysis)
    {
        ArgumentNullException.ThrowIfNull(session);
        return BuildMarkdown(new SessionBundle(session, incidents, analysis));
    }

    private async Task<SessionBundle> LoadBundleAsync(ReportRequest request, bool exact, CancellationToken cancellation)
    {
        var id = request.Id;
        if (!SessionPathGuard.TryNormalizeId(id, out _)) throw new SessionExportException("录制编号无效。");
        ReportFacts facts;
        SessionAnalysisEnvelope? analysis;
        ReportInfo? version = null;
        if (_sessionStore is SessionArchive archive && archive.UseDatabase(id))
        {
            var page = archive.Database!.OpenReport(request, true, cancellation);
            if (page.Rejected || exact && page.Saved?.Info.Revision != request.Revision)
                throw new SessionExportException("原始报告已变化，请重新打开核对后再导出。");
            facts = page.Facts;
            version = page.Saved?.Info;
            analysis = page.Saved?.Analysis;
        }
        else
        {
            if (request.Range != null || request.Revision != null)
                throw new SessionExportException("无法读取指定版本，已停止导出。");
            var session = _sessionStore.Load(id) ?? throw new SessionExportException("找不到该录制会话或会话文件已损坏。");
            facts = new(session, _incidentStore.Load(id));
            analysis = _analysisStore.Load(id);
        }
        if (analysis != null)
        {
            var screened = await new SafetyGuardService().ValidateSessionAsync(analysis.Result, cancellation)
                .ConfigureAwait(false);
            analysis = analysis with { Result = screened.Result };
        }
        return new(facts.Session, facts.Incidents, analysis, request.Range, version, facts.BeforeFirstObservation);
    }

    private static string BuildMarkdown(SessionBundle bundle)
    {
        var session = bundle.Session;
        // Completed sessions persist Summary. The analyzer is only a compatibility
        // fallback for older completed files which predate the Summary field.
        var summary = session.Summary ?? TelemetrySessionAnalyzer.Analyze(session);
        var builder = new StringBuilder();
        builder.AppendLine("# AIGeekTuner 录制报告");
        if (OfflineCase.IsDemo(session.Id))
            builder.AppendLine("> 离线示例 · 全部指标与系统事件为合成数据。").AppendLine();
        if (bundle.Range is { } range)
        {
            builder.AppendLine($"- 单指标选区  {Inline(range.Series.DeviceKey)} · {Inline(TelemetryMetricCatalog.ShortLabel(range.Series.Metric))} " +
                $"（{summary.Statistics.SingleOrDefault()?.SampleCount ?? 0}/{summary.SampleCount} 帧有效）");
            builder.AppendLine($"- 选定时刻（含首尾，导出时的本机时间）  {range.Bounds}  {range.Clipped}".TrimEnd());
            builder.AppendLine($"- UTC 左闭右开  [{range.FromUtc:O}, {range.UntilUtc:O})");
            var sources = session.Samples.SelectMany(f => f.Readings).GroupBy(r => r.Source)
                .Select(g => $"{TelemetrySourceNames.Display(g.Key)} {g.Count()} 帧").ToArray();
            builder.AppendLine("- 选区读数来源  " + (sources.Length == 0 ? "未知" : string.Join("、", sources)));
            if (bundle.BeforeFirstObservation > 0)
                builder.AppendLine($"- 开头 {bundle.BeforeFirstObservation} 帧尚未观测到该指标，不能判作传感器中断。");
            if (range.AnchorUtc != null) builder.AppendLine($"- 核对时刻（UTC）  {range.AnchorUtc:O} {range.AnchorId}");
            if (range.AnchorUtc is { } at)
            {
                var split = EventBreakdown.Measure(session.Samples.Select(s =>
                    (s.CapturedAtUtc, s.Readings.SingleOrDefault()?.Value)), at);
                string Format(double? v) => v == null ? "未知" : TelemetrySessionAnalyzer.FormatValue(v.Value, range.Series.Unit);
                foreach (var (label, part) in new[] { ("之前", split.Before), ("同刻", split.At), ("之后", split.After) })
                    builder.AppendLine(part.Frames == 0 ? $"- {label}  无采样时刻" :
                        $"- {label}  {part.Valid}/{part.Frames} 帧有效，平均 {Format(part.Average)}，峰值 {Format(part.Peak)}，P95 {Format(part.P95)}");
            }
            if (summary.Statistics.Count == 0) builder.AppendLine("- 整个选区无有效读数，统计未知。");
        }
        else builder.AppendLine("- 范围  整段录制");
        if (bundle.Version != null)
            builder.AppendLine($"- 报告版本  {bundle.Version.Revision} · 快照 {bundle.Version.Snapshot ?? "旧版"}");
        if (bundle.Analysis != null && (string.IsNullOrWhiteSpace(bundle.Analysis.ContextJson) ||
            bundle.Analysis.ContextJson.Trim() == "{}")) builder.AppendLine("- 未保存原始分析输入，旧版引用无法复核。");
        if (session.Status == RecordingStatus.Interrupted)
            builder.AppendLine("> 录制曾中断，以下统计只包含已提交的采样。");
        builder.AppendLine();
        // OpenReport 已经核对输入与库中事实的顺序和内容。没有通过复核的快照不反推编号。
        var submitted = bundle.Version == null ? null : ReportFacts.ReadContext(bundle.Analysis?.ContextJson);
        AppendBasicInfo(builder, session, summary, bundle.Range != null);
        AppendHardware(builder, session, bundle.Range);
        AppendStatistics(builder, summary, submitted);
        AppendEvents(builder, summary, submitted);
        AppendIncidents(builder, bundle.Incidents, submitted);
        AppendAnalysis(builder, bundle.Analysis);
        AppendDataNotes(builder);
        return builder.ToString();
    }

    private static void AppendBasicInfo(
        StringBuilder builder,
        TelemetryRecordingSession session,
        TelemetrySessionSummary summary, bool selection)
    {
        builder.AppendLine("## 1. 基本信息");
        builder.AppendLine();
        builder.AppendLine($"- Session ID：{Inline(session.Id)}");
        builder.AppendLine($"- 状态：{session.Status}");
        builder.AppendLine($"- 开始时间（UTC）  {session.StartedAtUtc.ToUniversalTime():yyyy-MM-dd HH:mm:ss.fff zzz}");
        builder.AppendLine($"- 结束时间（UTC）  {(session.CompletedAtUtc?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture) ?? "未完成")}");
        builder.AppendLine($"- Duration：{summary.Duration:c}");
        builder.AppendLine($"- Sampling interval：{summary.RequestedIntervalMs} ms");
        builder.AppendLine($"- Sample count：{summary.SampleCount}");
        builder.AppendLine();
        builder.AppendLine("### 数据源状态");
        builder.AppendLine();
        if (summary.FinalSources.Count == 0)
        {
            builder.AppendLine(selection ? "- 仅统计选区内有读数的来源，不引入整段结束时的状态。" : "- 未记录到数据源状态。");
        }
        else
        {
            foreach (var source in summary.FinalSources)
            {
                var duration = source.ReadDurationMs.HasValue
                    ? $"，读取 {source.ReadDurationMs.Value} ms"
                    : string.Empty;
                builder.AppendLine(
                    $"- {Inline(source.Source.ToString())}：{source.Status}，{source.CanonicalReadingCount} 条 canonical 读数{duration}");
            }
        }

        builder.AppendLine();
    }

    private static void AppendHardware(
        StringBuilder builder,
        TelemetryRecordingSession session, AnalysisRange? range)
    {
        builder.AppendLine("## 2. 硬件摘要");
        builder.AppendLine();
        if (range != null)
        {
            builder.AppendLine($"- 仅核对  {Inline(range.Series.DeviceKey)} · {Inline(range.Series.Metric)} ({range.Series.Unit})");
            builder.AppendLine("- 其他设备与指标不在本次选区内。").AppendLine();
            return;
        }

        var devices = session.Samples
            .SelectMany(sample => sample.Readings)
            .Select(reading => reading.Device)
            .GroupBy(device => device.DeviceKey, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();

        AppendDevices(builder, devices, TelemetryDeviceKind.Cpu, "CPU");
        AppendDevices(builder, devices, TelemetryDeviceKind.Gpu, "GPU");
        AppendDevices(builder, devices, TelemetryDeviceKind.Memory, "Memory");
        var other = devices
            .Where(device => device.Kind is not TelemetryDeviceKind.Cpu
                and not TelemetryDeviceKind.Gpu
                and not TelemetryDeviceKind.Memory)
            .Select(device => device.DisplayName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        builder.AppendLine($"- 其它相关设备：{(other.Length == 0 ? "未知" : string.Join(" / ", other.Select(Inline)))}");
        builder.AppendLine();
    }

    private static void AppendDevices(
        StringBuilder builder,
        IReadOnlyList<TelemetryDeviceIdentity> devices,
        TelemetryDeviceKind kind,
        string label)
    {
        var names = devices
            .Where(device => device.Kind == kind)
            .Select(device => device.DisplayName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        builder.AppendLine($"- {label}：{(names.Length == 0 ? "未知" : string.Join(" / ", names.Select(Inline)))}");
    }

    private static void AppendStatistics(StringBuilder builder, TelemetrySessionSummary summary,
        DiagnosticEvidenceContext? submitted)
    {
        builder.AppendLine("## 3. Telemetry 统计");
        builder.AppendLine();
        builder.AppendLine("| 设备 | 指标 | 最低 | 均值 | 峰值 | P95 | 有效帧 | 本次输入编号 |");
        builder.AppendLine("|---|---|---:|---:|---:|---:|---:|---|");
        if (summary.Statistics.Count == 0)
        {
            builder.AppendLine("| 未知 | 未记录 | — | — | — | — | 0 | — |");
        }
        else
        {
            for (var i = 0; i < summary.Statistics.Count; i++)
            {
                var s = summary.Statistics[i];
                var id = submitted?.Telemetry.Statistics[i].EvidenceId;
                var unit = s.Unit switch { "Percent" => "%", "Celsius" => "°C", "Watt" => "W", "Megahertz" => "MHz",
                    "Volt" => "V", "Byte" => "B", _ => Table(s.Unit) };
                string Value(double number) => number.ToString("0.###", CultureInfo.InvariantCulture) + " " + unit;
                builder.AppendLine($"| {Table(s.DeviceName)} | {Table(s.MetricKey)} | {Value(s.Minimum)} | " +
                    $"{Value(s.Average)} | {Value(s.Maximum)} | {Value(s.P95)} | {s.SampleCount} | {Table(id ?? "—")} |");
            }
        }

        builder.AppendLine();
    }

    private static void AppendEvents(StringBuilder builder, TelemetrySessionSummary summary,
        DiagnosticEvidenceContext? submitted)
    {
        builder.AppendLine("## 4. 关键变化 / Recording Events");
        builder.AppendLine();
        if (summary.TopEvents.Count == 0)
        {
            builder.AppendLine("- 未记录到关键变化。");
        }
        else
        {
            for (int i = 0; i < summary.TopEvents.Count; i++)
            {
                var @event = summary.TopEvents[i];
                var reference = submitted == null ? "" : i < submitted.Telemetry.Events.Count
                    ? $"[{Inline(submitted.Telemetry.Events[i].EvidenceId)}] " : "（未纳入本次输入）";
                var transition = string.IsNullOrWhiteSpace(@event.From)
                    ? string.Empty
                    : $"（{Inline(@event.From)} → {Inline(@event.To)}）";
                builder.AppendLine(
                    $"- {reference}{@event.TimestampUtc.ToUniversalTime():yyyy-MM-dd HH:mm:ss.fff} UTC · {@event.Type} " +
                    $"{Inline(@event.DeviceKey ?? "全部来源")}{transition} · {Inline(@event.Detail)}");
            }
        }

        builder.AppendLine();
    }

    private static void AppendIncidents(
        StringBuilder builder,
        SessionIncidentEnvelope? incidents, DiagnosticEvidenceContext? submitted)
    {
        builder.AppendLine("## 5. Windows Incident Evidence");
        builder.AppendLine();
        if (incidents is null || incidents.Incidents.Count == 0)
        {
            builder.AppendLine("本次时间窗口内未记录到相关事件。");
            builder.AppendLine($"- 事件查询  {incidents?.QueryStatus.ToString() ?? "未采集"}");
            builder.AppendLine();
            return;
        }

        builder.AppendLine($"- 查询状态：{incidents.QueryStatus}");
        builder.AppendLine();
        foreach (var incident in incidents.Incidents)
        {
            var reference = submitted != null && submitted.WindowsIncidents?.Incidents
                .Any(i => i.EvidenceId == incident.EvidenceId) != true
                ? "（未纳入本次输入）" : $"[{Inline(incident.EvidenceId)}] ";
            builder.AppendLine(
                $"- {reference}{incident.OccurredAtUtc.ToUniversalTime():yyyy-MM-dd HH:mm:ss.fff} UTC · {incident.Category} · {Inline(incident.ProviderName)} Event {incident.EventId}  {Inline(incident.Summary)}");
        }

        builder.AppendLine();
    }

    private static void AppendAnalysis(
        StringBuilder builder,
        SessionAnalysisEnvelope? analysis)
    {
        var rules = analysis?.ProviderId == ObservationReport.Provider;
        builder.AppendLine(rules ? "## 6. 本地统计 · 未调用模型" : "## 6. AI Analysis");
        builder.AppendLine();
        if (analysis is null)
        {
            builder.AppendLine("尚未生成 AI 分析。");
            builder.AppendLine();
            return;
        }

        var result = analysis.Result;
        if (rules)
        {
            builder.AppendLine(Inline(result.Summary));
            builder.AppendLine("以下观测中的时刻按生成报告时的本机时区显示。");
        }
        else
        {
            builder.AppendLine($"- 提供方  {Inline(analysis.ProviderName ?? "未记录")}");
            builder.AppendLine($"- 模型或回放  {Inline(analysis.ModelName)}");
            builder.AppendLine($"- 摘要  {Inline(result.Summary)}");
            builder.AppendLine($"- 总体评估  {result.OverallAssessment}");
        }
        if (!rules && !OfflineCase.IsDemo(analysis.SessionId))
            builder.AppendLine($"- 模型自评  {result.Confidence.ToString("P0", CultureInfo.InvariantCulture)}（未经校准）");
        builder.AppendLine();

        builder.AppendLine("### 发现与依据");
        if (result.Findings.Count == 0)
        {
            builder.AppendLine("- 无。");
        }
        else
        {
            foreach (var finding in result.Findings)
            {
                var category = rules ? "" : $"[{finding.Category}] ";
                builder.AppendLine($"- {category}{Inline(finding.Title)} · {Inline(finding.Assessment)}");
                builder.AppendLine($"  - {Inline(finding.Explanation)}");
                builder.AppendLine($"  - 依据编号（Evidence IDs）  {(finding.EvidenceIds.Count == 0 ? "无" : string.Join(", ", finding.EvidenceIds.Select(Inline)))}");
            }
        }

        builder.AppendLine();
        builder.AppendLine("### 下一步核对");
        if (result.Recommendations.Count == 0)
        {
            builder.AppendLine("- 无。");
        }
        else
        {
            foreach (var recommendation in result.Recommendations)
            {
                builder.AppendLine($"- {Inline(recommendation.Text)}");
            }
        }

        builder.AppendLine();
        builder.AppendLine("### 仍然未知");
        if (result.Uncertainties.Count == 0)
        {
            builder.AppendLine("- 无。");
        }
        else
        {
            foreach (var uncertainty in result.Uncertainties)
            {
                builder.AppendLine($"- {Inline(uncertainty)}");
            }
        }

        builder.AppendLine();
        if (!rules)
            builder.AppendLine($"### 语音摘要\n\n{Inline(result.SpokenSummary)}").AppendLine();
    }

    private static void AppendDataNotes(StringBuilder builder)
    {
        builder.AppendLine("## 7. 数据说明");
        builder.AppendLine();
        builder.AppendLine("- 时间上的相关性不等于因果关系（correlation ≠ causation）。");
        builder.AppendLine("- 统计只计算有效读数，缺测不补零。P95 取最近秩，不能据此定位唯一时刻。");
        builder.AppendLine("- 导出只读已保存的数据，不重新采样、查日志或调用模型。");
        builder.AppendLine($"- 软件版本  {Inline(ApplicationVersion())}");
        builder.AppendLine();
    }

    private static async Task WriteZipAtomicallyAsync(
        string destinationPath,
        SessionBundle bundle,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new IOException("目标文件路径缺少有效目录。" );
        }

        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(
                             tempPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             16 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
                AddEntry(archive, "report.md", BuildMarkdown(bundle));
                if (bundle.Range is { } range)
                {
                    AddEntry(archive, "README.md", "# 单指标选区\n\nwindow.json 使用 UTC 左闭右开。null 表示缺测。系统事件仅含窗内摘要。");
                    await AddJsonAsync(archive, "window.json", new
                    {
                        range.Id, range.Series.Kind, range.Series.DeviceKey, range.Series.Metric, range.Series.Unit,
                        range.FromUtc, range.UntilUtc, range.AnchorUtc, range.CutStart, range.CutEnd,
                        range.AnchorId, bundle.BeforeFirstObservation,
                        Frames = bundle.Session.Samples.Select(f => new
                        {
                            f.Sequence, f.CapturedAtUtc, f.ReadDurationMs,
                            Value = f.Readings.FirstOrDefault()?.Value, Source = f.Readings.FirstOrDefault()?.Source
                        }),
                        QueryStatus = bundle.Incidents?.QueryStatus, Incidents = bundle.Incidents?.Incidents
                    }, cancellationToken);
                }
                else
                {
                    AddEntry(archive, "README.md", BuildReadme(bundle.Session));
                    await AddJsonAsync(archive, "session.json", bundle.Session, cancellationToken);
                    if (bundle.Incidents != null)
                        await AddJsonAsync(archive, "incidents.json", bundle.Incidents, cancellationToken);
                }
                if (bundle.Analysis != null)
                    await AddJsonAsync(archive, "analysis.json",
                        new { SchemaVersion = 1, Analysis = bundle.Analysis }, cancellationToken);
                // voice.wav is a presentation cache, intentionally excluded.
            }

            await using var flush = new FileStream(tempPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            flush.Flush(flushToDisk: true);
            flush.Close();
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Preserve the primary export error.
            }
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task AddJsonAsync<T>(ZipArchive archive, string name, T value, CancellationToken cancellation)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        await using var output = entry.Open();
        await JsonSerializer.SerializeAsync(output, value, JsonOptions, cancellation).ConfigureAwait(false);
    }

    private static void AddEntry(ZipArchive archive, string entryName, string content) =>
        AddEntry(archive, entryName, Utf8WithoutBom.GetBytes(content));

    private static void AddEntry(ZipArchive archive, string entryName, byte[] content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var target = entry.Open();
        target.Write(content, 0, content.Length);
    }

    private static string BuildReadme(TelemetryRecordingSession session) => $@"# AIGeekTuner Evidence Package

本证据包对应一个录制会话（状态见报告，Interrupted 表示中断恢复），不包含其它 Session、应用日志、设置或 Provider 凭据。

- Session ID：{Inline(session.Id)}
- 软件版本：{Inline(ApplicationVersion())}
- 导出时间（UTC）：{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss zzz}
- Schema：session.json 当前录制 schema；incidents.json / analysis.json（如存在）为 schemaVersion 1
- session.json：原始 canonical telemetry session 与持久化统计
- incidents.json：可选的 Windows Incident evidence
- analysis.json：可选的 Session AI 分析结果
- report.md：面向用户的可读汇总

AI analysis 与原始 telemetry 是分离层；时间相关性不等于因果关系。缺失/未知值不会被制造。
";

    private static string Inline(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? "未知"
            : value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string Table(string? value) => Inline(value).Replace('|', '/');

    private static string ApplicationVersion() => ApplicationVersionInfo.Current;

    private sealed record SessionBundle(
        TelemetryRecordingSession Session,
        SessionIncidentEnvelope? Incidents,
        SessionAnalysisEnvelope? Analysis,
        AnalysisRange? Range = null, ReportInfo? Version = null, int BeforeFirstObservation = 0);
}
