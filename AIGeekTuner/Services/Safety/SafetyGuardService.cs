using AIGeekTuner.Configuration;
using AIGeekTuner.Models;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Services.Safety.Rules;

namespace AIGeekTuner.Services.Safety
{
    public sealed class SafetyGuardService : ISafetyService
    {
        private readonly IReadOnlyList<ISafetyRule> _rules;

        public SafetyGuardService(SafetyGuardOptions? options = null)
            : this(CreateDefaultRules(options ?? new SafetyGuardOptions()))
        {
        }

        public SafetyGuardService(IEnumerable<ISafetyRule> rules)
        {
            ArgumentNullException.ThrowIfNull(rules);
            _rules = rules.ToArray();

            if (_rules.Count == 0)
            {
                throw new ArgumentException("SafetyGuard 至少需要一条规则。", nameof(rules));
            }
        }

        public Task<SafetyResult> ValidateAsync(
            DiagnosticResult result,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(result);
            ValidateDiagnosticCollections(result);
            cancellationToken.ThrowIfCancellationRequested();

            return Task.FromResult(ReviewDiagnostic(result, cancellationToken));
        }

        internal SafetyResult ReviewDiagnostic(DiagnosticResult result, CancellationToken cancellation)
        {
            // 模型可能把操作性内容写到结论或推断中。原始用户日志不会因此被重新当作操作建议。
            var fields = string.Join(Environment.NewLine, new[] { result.Summary, result.RootCause }
                .Concat(result.Evidence.Select(e => e.Description)));
            return Evaluate(new DiagnosticResult
            {
                Summary = result.Summary, RootCause = result.RootCause, Evidence = result.Evidence,
                Confidence = result.Confidence, RiskLevel = result.RiskLevel,
                Recommendations = [.. result.Recommendations, new Recommendation
                {
                    Action = fields, Reason = "", RiskLevel = result.RiskLevel
                }]
            }, cancellation);
        }

        internal static DiagnosticResult Publishable(DiagnosticResult value, SafetyResult safety) =>
            safety.IsApproved ? value : new DiagnosticResult
            {
                Summary = "本地安全检查已拦截本次模型输出。",
                RootCause = "原始结论与操作建议已隐藏，请检查日志和安全提示。",
                Confidence = value.Confidence,
                RiskLevel = value.RiskLevel,
                Evidence = [], Recommendations = []
            };

        // 加载旧报告时只提高限制，不覆盖原文件，也不把历史拒绝状态改为批准。
        internal static DiagnosisOutcome ScreenForDisplay(DiagnosisOutcome outcome)
        {
            var safety = outcome.Safety;
            if (safety.IsApproved)
            {
                var reviewed = new SafetyGuardService().ReviewDiagnostic(outcome.AiResult, default);
                if (reviewed.IsApproved) return outcome;
                safety = reviewed;
            }
            return new DiagnosisOutcome
            {
                DiagnosisId = outcome.DiagnosisId, Request = outcome.Request, CompletedAt = outcome.CompletedAt,
                AiResult = Publishable(outcome.AiResult, safety), Safety = safety,
                ModelName = outcome.ModelName, ProviderId = outcome.ProviderId,
                ProviderDisplayName = outcome.ProviderDisplayName, HistoryWriteFailed = outcome.HistoryWriteFailed
            };
        }

        public async Task<SessionSafetyOutcome> ValidateSessionAsync(
            SessionAnalysisResult result,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(result);
            cancellationToken.ThrowIfCancellationRequested();

            // Adapt Session AI to the existing rule contract. This is a contract
            // adapter only: it does not claim that an evidence ID proves the
            // finding, and it does not add a second copy of the safety rules.
            var original = Evaluate(ToDiagnosticResult(result, result.Recommendations), cancellationToken);
            var safeRecommendations = new List<SessionRecommendation>(result.Recommendations.Count);
            var transformed = false;
            var messages = new List<string>(original.Warnings);

            foreach (var recommendation in result.Recommendations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var single = Evaluate(
                    ToDiagnosticResult(result, [recommendation]),
                    cancellationToken);
                if (single.Status == SafetyStatus.Rejected)
                {
                    transformed = true;
                    messages.Add("Session AI 的一条高风险硬件建议已被 SafetyGuard 阻止。" );
                    continue;
                }

                safeRecommendations.Add(recommendation);
            }

            // spokenSummary is also model output. A TTS call must never bypass
            // the same recommendation rules by reading an unsafe summary aloud.
            var spokenCheck = Evaluate(
                ToDiagnosticResult(
                    result,
                    [new SessionRecommendation(result.SpokenSummary)]),
                cancellationToken);
            var safeSpokenSummary = result.SpokenSummary;
            if (spokenCheck.Status == SafetyStatus.Rejected)
            {
                transformed = true;
                safeSpokenSummary = "本次分析包含不安全操作建议，相关语音内容已隐藏。";
                messages.Add("Session AI 的语音摘要包含高风险操作内容，已被 SafetyGuard 隐藏。" );
            }

            // 不能假设模型会把所有操作性语言都放到 recommendations。每个可见文本
            // 独立走同样的建议规则，避免一路拒绝导致无害字段也全部消失。
            string Screen(string text)
            {
                var check = Evaluate(ToDiagnosticResult(result, [new SessionRecommendation(text)]), cancellationToken);
                if (check.Status != SafetyStatus.Rejected) return text;
                transformed = true;
                messages.Add("一段含高风险操作的文字已被本地安全规则隐藏。");
                return "已隐藏高风险操作。";
            }

            var safeResult = result with
            {
                Summary = Screen(result.Summary),
                Findings = result.Findings.Select(f => f with
                {
                    Title = Screen(f.Title),
                    Assessment = Screen(f.Assessment),
                    Explanation = Screen(f.Explanation)
                }).ToArray(),
                Uncertainties = result.Uncertainties.Select(Screen).ToArray(),
                Recommendations = safeRecommendations.ToArray(),
                SpokenSummary = safeSpokenSummary,
            };

            var status = transformed || original.Status == SafetyStatus.Rejected
                || spokenCheck.Status == SafetyStatus.Rejected
                ? SafetyStatus.Rejected
                : original.Status;
            if (status != SafetyStatus.Approved)
            {
                var notice = status == SafetyStatus.Rejected
                    ? "本地安全检查已过滤高风险内容，请以原始证据为准。"
                    : "模型置信度较低且措辞过于确定，请核实后再判断。";
                if (!safeResult.Uncertainties.Contains(notice, StringComparer.Ordinal))
                {
                    safeResult = safeResult with { Uncertainties = [.. safeResult.Uncertainties, notice] };
                    transformed = true;
                }
            }
            var finalSafety = new SafetyResult
            {
                Status = status,
                Warnings = messages.Distinct(StringComparer.Ordinal).ToArray(),
            };
            return await Task.FromResult(new SessionSafetyOutcome(
                safeResult,
                finalSafety,
                transformed));
        }

        private SafetyResult Evaluate(
            DiagnosticResult result,
            CancellationToken cancellationToken)
        {
            ValidateDiagnosticCollections(result);
            cancellationToken.ThrowIfCancellationRequested();

            var evaluations = new List<SafetyRuleResult>(_rules.Count);
            foreach (var rule in _rules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                evaluations.Add(rule.Evaluate(result));
            }

            var messages = evaluations
                .SelectMany(evaluation => evaluation.Messages)
                .Where(message => !string.IsNullOrWhiteSpace(message))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            var status = evaluations.Any(evaluation =>
                evaluation.Decision == SafetyRuleDecision.Reject)
                ? SafetyStatus.Rejected
                : evaluations.Any(evaluation =>
                    evaluation.Decision == SafetyRuleDecision.Warning)
                    ? SafetyStatus.ApprovedWithWarnings
                    : SafetyStatus.Approved;

            return new SafetyResult
            {
                Status = status,
                Warnings = messages
            };
        }

        private static DiagnosticResult ToDiagnosticResult(
            SessionAnalysisResult result,
            IReadOnlyList<SessionRecommendation> recommendations) =>
            new()
            {
                Summary = result.Summary,
                RootCause = string.Join(
                    Environment.NewLine,
                    result.Findings.Select(finding => finding.Explanation)),
                Confidence = result.Confidence,
                RiskLevel = result.OverallAssessment switch
                {
                    SessionOverallAssessment.PotentialIssue => DiagnosticRiskLevel.High,
                    SessionOverallAssessment.Attention => DiagnosticRiskLevel.Medium,
                    _ => DiagnosticRiskLevel.Low,
                },
                Evidence = result.Findings.Select(finding => new DiagnosticEvidence
                {
                    Kind = EvidenceKind.Inference,
                    Description = finding.Explanation,
                }).ToArray(),
                Recommendations = recommendations.Select(recommendation => new Recommendation
                {
                    Action = recommendation.Text,
                    Reason = "Session AI recommendation; safety review does not treat evidence IDs as causal proof.",
                    RiskLevel = DiagnosticRiskLevel.Medium,
                }).ToArray(),
            };

        private static IReadOnlyList<ISafetyRule> CreateDefaultRules(
            SafetyGuardOptions options)
        {
            return
            [
                new DangerousVoltageRule(options),
                new DangerousOperationRule(options),
                new OvercertaintyRule(options)
            ];
        }

        private static void ValidateDiagnosticCollections(DiagnosticResult result)
        {
            if (result.Evidence is null || result.Recommendations is null)
            {
                throw new ArgumentException(
                    "DiagnosticResult 的 Evidence 和 Recommendations 不能为空。",
                    nameof(result));
            }

            if (result.Recommendations.Any(recommendation => recommendation is null) ||
                result.Evidence.Any(evidence => evidence is null))
            {
                throw new ArgumentException(
                    "DiagnosticResult 包含空的 Evidence 或 Recommendation。",
                    nameof(result));
            }
        }
    }
}
