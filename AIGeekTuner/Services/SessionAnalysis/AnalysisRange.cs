using System.Text.Json.Serialization;
using AIGeekTuner.Services.Storage.Timeline;

namespace AIGeekTuner.Services.SessionAnalysis;

/// <summary>已确认的单指标时间窗。内部 UTC 左闭右开，用户选中的末时刻也参与统计。</summary>
internal sealed record AnalysisRange(string Id, MetricSeries Series, DateTimeOffset FromUtc,
    DateTimeOffset UntilUtc, DateTimeOffset? AnchorUtc = null, bool CutStart = false, bool CutEnd = false,
    string? AnchorId = null)
{
    [JsonIgnore]
    public bool IsWellFormed => Series is { DeviceKey.Length: > 0, Metric.Length: > 0, Name: not null }
        && Enum.IsDefined(Series.Kind) && Enum.IsDefined(Series.Unit) && FromUtc.Offset == TimeSpan.Zero
        && UntilUtc.Offset == TimeSpan.Zero && FromUtc < UntilUtc && (AnchorUtc == null || Contains(AnchorUtc.Value))
        && (AnchorId == null || AnchorUtc != null && AnchorId.Length is > 0 and <= 128);
    public bool Contains(DateTimeOffset at) => FromUtc <= at && at < UntilUtc;

    public bool Matches(HistoryEntry session) => IsWellFormed && Id == session.Id && FromUtc >= session.Start &&
        UntilUtc > FromUtc && UntilUtc.AddTicks(-1) <= session.End &&
        (AnchorUtc == null || Contains(AnchorUtc.Value));

    [JsonIgnore]
    public string Bounds => Format(FromUtc, UntilUtc);
    [JsonIgnore]
    public string Clipped => (CutStart, CutEnd) switch
    {
        (true, true) => "两端受录制边界限制",
        (true, _) => "起点受录制边界限制",
        (_, true) => "终点受录制边界限制",
        _ => ""
    };

    public static string Format(DateTimeOffset from, DateTimeOffset until)
    {
        var start = from.ToLocalTime();
        var end = until.AddTicks(-1).ToLocalTime();
        var format = start.Date != end.Date ? "MM-dd HH:mm:ss" : "HH:mm:ss";
        if (start.Millisecond != 0 || end.Millisecond != 0 || start.Ticks % TimeSpan.TicksPerSecond != 0 ||
            end.Ticks % TimeSpan.TicksPerSecond != 0)
            format += ".fff";
        return $"{start.ToString(format)} – {end.ToString(format)}";
    }
}
