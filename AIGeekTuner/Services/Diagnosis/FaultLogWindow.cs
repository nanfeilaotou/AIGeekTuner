using System.Text;

namespace AIGeekTuner.Services.Diagnosis;

/// <summary>预算同时包含提示标记与原文。只有独立保留的原文片段可以作为事实引用。</summary>
internal sealed record FaultLogWindow(string Content, int OriginalCharacterCount, IReadOnlyList<string>? Segments)
{
    public bool WasTruncated => Segments != null;
    private static readonly string[][] Terms =
    [
        ["WHEA", "BugCheck", "Kernel-Power", "TDR", "Display 4101", "Fatal", "严重错误", "蓝屏"],
        ["Error", "Exception", "Critical", "EventID", "错误", "异常", "失败"],
        ["Warning", "Timeout", "警告", "超时"]
    ];

    public static FaultLogWindow Create(string content, int limit, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1000);
        ct.ThrowIfCancellationRequested();
        if (content.Length <= limit) return new(content, content.Length, null);

        var note = $"\n\n[日志已截断：原始长度 {content.Length} 个字符；仅保留开头和结尾，中间内容已省略。]\n\n";
        var available = limit - note.Length;
        var initialHead = available * 2 / 3;
        var middle = content.AsSpan(initialHead, content.Length - available);
        var budget = Math.Min(2400, limit / 3);
        var picked = SelectLines(middle, budget, ct);
        string separator;
        if (picked.Count == 0) separator = note;
        else
        {
            var builder = new StringBuilder();
            builder.Append($"\n\n[日志已截断：原始长度 {content.Length} 个字符，以下为不连续的中段原文片段。]\n");
            builder.AppendJoin("\n[…]\n", picked);
            builder.Append("\n[以下为原日志结尾]\n\n");
            separator = builder.ToString();
        }

        available = limit - separator.Length;
        var head = available * 2 / 3;
        var tail = content.Length - (available - head);
        if (char.IsHighSurrogate(content[head - 1])) head--;
        if (char.IsLowSurrogate(content[tail])) tail++;
        var prefix = content[..head];
        var suffix = content[tail..];
        return new(prefix + separator + suffix, content.Length, [prefix, .. picked, suffix]);
    }

    private static List<string> SelectLines(ReadOnlySpan<char> text, int budget, CancellationToken ct)
    {
        // 每档至多缓存四行，避免给大文件中每个匹配项分配字符串。
        var candidates = new List<(int Offset, string Text)>[Terms.Length];
        for (var i = 0; i < candidates.Length; i++) candidates[i] = [];
        var offset = 0;
        foreach (var line in text.EnumerateLines())
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < Terms.Length; i++)
            {
                if (candidates[i].Count >= 4) continue;
                var position = -1;
                foreach (var term in Terms[i])
                {
                    position = line.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                    if (position >= 0) break;
                }
                if (position < 0) continue;

                var start = Math.Max(0, position - 60);
                var end = Math.Min(line.Length, start + 220);
                if (char.IsLowSurrogate(line[start])) start++;
                if (char.IsHighSurrogate(line[end - 1])) end--;
                var excerpt = line[start..end].Trim();
                var duplicate = false;
                foreach (var prior in candidates[i])
                    if (excerpt.SequenceEqual(prior.Text)) { duplicate = true; break; }
                if (!duplicate && !excerpt.IsEmpty) candidates[i].Add((offset, excerpt.ToString()));
                break;
            }
            offset++;
            if (candidates[0].Count == 4 && candidates[1].Count == 4 && candidates[2].Count == 4) break;
        }

        var kept = new List<(int Offset, string Text)>();
        foreach (var candidate in candidates.SelectMany(bucket => bucket))
        {
            if (candidate.Text.Length + 5 > budget || kept.Any(item => item.Text == candidate.Text)) continue;
            budget -= candidate.Text.Length + 5;
            kept.Add(candidate);
        }
        return kept.OrderBy(item => item.Offset).Select(item => item.Text).ToList();
    }
}
