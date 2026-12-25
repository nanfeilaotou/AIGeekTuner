using System.Globalization;
using System.Windows.Data;
using AIGeekTuner.Models;
using AIGeekTuner.Services.Safety;

namespace AIGeekTuner.Converters;

/// <summary>历史列表只持有摘要。沿用当前规则重新检查旧的展示文本，保持索引原样。</summary>
public sealed class HistorySummaryConverter : IValueConverter
{
    private readonly SafetyGuardService _guard = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not DiagnosisRecord record) return "";
        if (!record.Succeeded) return record.Summary;
        var summary = new DiagnosticResult
        {
            Summary = record.Summary, RootCause = "", RiskLevel = record.RiskLevel,
            Confidence = record.Confidence, Evidence = [], Recommendations = []
        };
        return record.SafetyStatus == SafetyStatus.Rejected ||
            _guard.ReviewDiagnostic(summary, default).Status == SafetyStatus.Rejected
            ? "本地安全检查已隐藏本次摘要。" : record.Summary;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
