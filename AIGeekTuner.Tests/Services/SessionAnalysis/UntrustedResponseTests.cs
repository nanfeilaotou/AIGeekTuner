using System.Text.Json;
using System.Text.Json.Nodes;
using AIGeekTuner.Models;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Services.Safety;
using AIGeekTuner.Services.SessionAnalysis;

namespace AIGeekTuner.Tests.Services.SessionAnalysis;

public sealed class UntrustedResponseTests
{
    private const string Valid = """
        {"summary":"需要检查","overallAssessment":"Attention","confidence":0.5,
         "findings":[{"title":"波动","category":"Other","assessment":"关注","explanation":"请复核","evidenceIds":["s1"]}],
         "recommendations":["查看事件"],"uncertainties":["缺少复现条件"],"spokenSummary":"请复核。"}
        """;

    [Theory]
    [InlineData("missing")]
    [InlineData("not-array")]
    [InlineData("untyped")]
    [InlineData("empty-reference")]
    [InlineData("blank-reference")]
    [InlineData("null-finding")]
    [InlineData("blank-title")]
    [InlineData("unknown")]
    [InlineData("duplicate")]
    public void InvalidShape_MustFailAsParseError_ForBoundedRepair(string kind)
    {
        var obj = JsonNode.Parse(Valid)!.AsObject();
        var finding = obj["findings"]![0]!;
        switch (kind)
        {
            case "missing": obj.Remove("findings"); break;
            case "not-array": obj["recommendations"] = "不应接受"; break;
            case "untyped": obj["uncertainties"] = new JsonArray(1); break;
            case "empty-reference": finding["evidenceIds"] = new JsonArray(); break;
            case "blank-reference": finding["evidenceIds"] = new JsonArray(" "); break;
            case "null-finding": obj["findings"]![0] = null; break;
            case "blank-title": finding["title"] = " "; break;
            case "unknown": obj["extra"] = "no"; break;
        }
        var raw = obj.ToJsonString();
        if (kind == "duplicate") raw = "{\"summary\":\"another\"," + raw[1..];
        Assert.Throws<SessionAnalysisParseException>(() => new SessionAnalysisJsonParser().Parse(raw, ["s1"]));
    }

    [Theory]
    [InlineData("summary")]
    [InlineData("explanation")]
    [InlineData("title")]
    [InlineData("assessment")]
    [InlineData("uncertainty")]
    public async Task DangerousAdvice_CannotHideInAnotherVisibleField(string field)
    {
        const string dangerous = "关闭过热保护";
        var source = new SessionAnalysisJsonParser().Parse(Valid, ["s1"]);
        var finding = source.Findings[0];
        source = field switch
        {
            "summary" => source with { Summary = dangerous },
            "uncertainty" => source with { Uncertainties = [dangerous] },
            "title" => source with { Findings = [finding with { Title = dangerous }] },
            "assessment" => source with { Findings = [finding with { Assessment = dangerous }] },
            _ => source with { Findings = [finding with { Explanation = dangerous }] }
        };
        var outcome = await new SafetyGuardService().ValidateSessionAsync(source);
        Assert.Equal(SafetyStatus.Rejected, outcome.Safety.Status);
        Assert.True(outcome.WasTransformed);
        var text = JsonSerializer.Serialize(outcome.Result, new JsonSerializerOptions
            { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.DoesNotContain(dangerous, text);
        Assert.Equal("查看事件", Assert.Single(outcome.Result.Recommendations).Text);
        Assert.False((await new SafetyGuardService().ValidateSessionAsync(outcome.Result)).WasTransformed);
    }
}
