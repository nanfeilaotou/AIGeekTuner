using AIGeekTuner.Services.Telemetry.Recording;
using System.Text.Json;
using AIGeekTuner.Models.Sessions;

namespace AIGeekTuner.Services.SessionAnalysis
{
    public sealed class SessionAnalysisParseException : Exception
    {
        public IReadOnlyList<string> Errors { get; }

        public SessionAnalysisParseException(IReadOnlyList<string> errors)
            : base("Session analysis validation failed: " + string.Join(" ", errors))
        {
            Errors = errors;
        }
    }

    /// <summary>
    /// 结构化解析与校验（§13 反编造核心）：schema/枚举/置信度范围/证据 ID 全部校验。
    /// 失败抛出 SessionAnalysisParseException，由服务层决定是否 repair。
    /// </summary>
    public sealed class SessionAnalysisJsonParser
    {
        public const int SpokenSummaryMaxLength = 180;

        private static readonly string[] AllowedCategories =
            ["Thermal", "Performance", "Power", "Clock", "Memory", "Storage", "Stability", "DataQuality", "Other"];

        private static readonly string[] AllowedAssessments =
            ["Normal", "Attention", "PotentialIssue", "InsufficientData"];

        public SessionAnalysisResult Parse(string json, IReadOnlyCollection<string> validEvidenceIds)
        {
            if (string.IsNullOrWhiteSpace(json) || json.Length > 65536)
                throw new SessionAnalysisParseException(["分析输出为空或超出长度限制。"]);
            var errors = new List<string>();
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(json);
            }
            catch (JsonException)
            {
                throw new SessionAnalysisParseException(["JSON 解析失败。"]);
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw new SessionAnalysisParseException(["顶层必须是 JSON 对象。"]);
                }

                CheckFields(root, ["summary", "overallAssessment", "confidence", "findings",
                    "recommendations", "uncertainties", "spokenSummary"], errors);
                string? summary = ReadString(root, "summary", errors);
                string? assessmentText = ReadString(root, "overallAssessment", errors);
                double? confidence = ReadNumber(root, "confidence", errors);
                string? spoken = ReadString(root, "spokenSummary", errors);

                SessionOverallAssessment? assessment = null;
                if (assessmentText is not null)
                {
                    if (AllowedAssessments.Contains(assessmentText, StringComparer.OrdinalIgnoreCase))
                    {
                        assessment = Enum.Parse<SessionOverallAssessment>(assessmentText, ignoreCase: true);
                    }
                    else
                    {
                        errors.Add("overallAssessment 枚举无效。");
                    }
                }

                if (confidence is null || !double.IsFinite(confidence.Value) || confidence is < 0d or > 1d)
                {
                    errors.Add("confidence 必须为 0.0~1.0 的数值。");
                }

                if (string.IsNullOrWhiteSpace(summary))
                {
                    errors.Add("summary 缺失或为空。");
                }

                var validIds = validEvidenceIds.ToHashSet(StringComparer.Ordinal);
                var findings = new List<SessionFinding>();
                if (root.TryGetProperty("findings", out var findingsElement)
                    && findingsElement.ValueKind == JsonValueKind.Array && findingsElement.GetArrayLength() <= 32)
                {
                    foreach (var item in findingsElement.EnumerateArray())
                    {
                        ParseFinding(item, validIds, findings, errors);
                    }
                }

                else errors.Add("findings 必须是最多 32 项的数组。");

                var recommendations = CollectStrings(root, "recommendations", errors)
                    .Select(text => new SessionRecommendation(text)).ToArray();
                var uncertainties = CollectStrings(root, "uncertainties", errors);

                ValidateSpokenSummary(spoken, errors);

                if (errors.Count > 0 || assessment is null || confidence is null)
                {
                    throw new SessionAnalysisParseException(errors);
                }

                return new SessionAnalysisResult(
                    summary!,
                    assessment.Value,
                    confidence.Value,
                    findings,
                    recommendations,
                    uncertainties,
                    spoken ?? string.Empty);
            }
        }

        private static void CheckFields(JsonElement item, string[] allowed, ICollection<string> errors)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in item.EnumerateObject())
            {
                if (!names.Add(property.Name) || !allowed.Contains(property.Name))
                {
                    errors.Add("包含重复或未知字段。");
                    break;
                }
            }
        }

        private static IReadOnlyList<string> CollectStrings(JsonElement root, string name, List<string> errors)
        {
            if (!root.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array
                || array.GetArrayLength() > 32)
            {
                errors.Add($"{name} 必须是最多 32 项的数组。");
                return [];
            }
            var strings = new List<string>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    strings.Add(item.GetString()!);
                else errors.Add($"{name} 中存在无效文本。");
            }
            return strings;
        }

        private static void ParseFinding(
            JsonElement item,
            IReadOnlySet<string> validIds,
            ICollection<SessionFinding> findings,
            ICollection<string> errors)
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                errors.Add("finding 必须是对象。");
                return;
            }
            CheckFields(item, ["title", "category", "assessment", "explanation", "evidenceIds"], errors);
            var title = GetString(item, "title");
            var categoryText = GetString(item, "category");
            var assessment = GetString(item, "assessment");
            var explanation = GetString(item, "explanation");

            if (title is null) errors.Add("finding 缺少 title。");
            if (assessment is null) errors.Add("finding 缺少 assessment。");
            if (explanation is null) errors.Add("finding 缺少 explanation。");

            SessionFindingCategory? category = null;
            if (categoryText is null)
            {
                errors.Add("finding 缺少 category。");
            }
            else if (!AllowedCategories.Contains(categoryText, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add("finding category 枚举无效。");
            }
            else
            {
                category = Enum.Parse<SessionFindingCategory>(categoryText, ignoreCase: true);
            }

            var evidenceIds = new List<string>();
            if (item.TryGetProperty("evidenceIds", out var evidenceElement)
                && evidenceElement.ValueKind == JsonValueKind.Array && evidenceElement.GetArrayLength() is > 0 and <= 32)
            {
                foreach (var idElement in evidenceElement.EnumerateArray())
                {
                    var id = idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : null;
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        errors.Add("引用 ID 不能为空。");
                        continue;
                    }

                    if (!validIds.Contains(id))
                    {
                        errors.Add("未知证据 ID（不在本次分析上下文中）。");
                        continue;
                    }

                    evidenceIds.Add(id);
                }
            }
            else
            {
                errors.Add("finding 的 evidenceIds 必须包含 1~32 条引用。");
            }

            if (title is not null && assessment is not null && explanation is not null && category is not null)
            {
                findings.Add(new SessionFinding(title, category.Value, assessment, explanation, evidenceIds));
            }
        }

        private static void ValidateSpokenSummary(string? spoken, ICollection<string> errors)
        {
            if (string.IsNullOrWhiteSpace(spoken))
            {
                errors.Add("spokenSummary 缺失或为空。");
                return;
            }

            if (spoken.Length > SpokenSummaryMaxLength)
            {
                errors.Add("spokenSummary 过长（" + spoken.Length + " > " + SpokenSummaryMaxLength + "）。");
            }

            var trimmedStart = spoken.TrimStart();
            if (trimmedStart.StartsWith("#") || trimmedStart.StartsWith("-") || trimmedStart.StartsWith("*")
                || spoken.Contains("**", StringComparison.Ordinal)
                || spoken.Contains("\n-", StringComparison.Ordinal))
            {
                errors.Add("spokenSummary 包含 Markdown 痕迹，必须是纯文本。");
            }
        }

        private static string? ReadString(JsonElement root, string name, List<string> errors)
        {
            if (!root.TryGetProperty(name, out var element))
            {
                errors.Add("缺少字段 " + name + "。");
                return null;
            }

            return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        }

        private static double? ReadNumber(JsonElement root, string name, List<string> errors)
        {
            if (!root.TryGetProperty(name, out var element))
            {
                errors.Add("缺少字段 " + name + "。");
                return null;
            }

            return element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var value)
                ? value
                : null;
        }

        private static string? GetString(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out var property)
                && property.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.GetString())
                ? property.GetString() : null;
        }
    }
}
