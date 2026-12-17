using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record GitHubReviewFinding(string? Fix, int? Pull, ReviewRefEvidence Master, ReviewRefEvidence Release)
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Answer(string Master, string Release);

    private static bool Sha(string? value) => value is { Length: 40 } && value.All(char.IsAsciiHexDigit);

    internal static GitHubReviewFinding Verify(GitHubReviewEvidence facts, ReviewApiResponse response)
    {
        if (response.ToolCalls.Count != 0 || response.Text.Length > 1024)
            throw new InvalidOperationException("Restricted pickup accepts one typed answer only.");
        var answer = JsonSerializer.Deserialize<Answer>(response.Text);
        if (answer == null || !Verdict(answer.Master) || !Verdict(answer.Release))
            throw new JsonException();
        ReviewRefEvidence Check(ReviewRefEvidence reference, string claimed)
        {
            var observed = reference.Comparison switch
            {
                "ahead" or "identical" => "present",
                "behind" or "diverged" => "absent",
                _ => "unverified"
            };
            return reference with { Comparison = Sha(facts.Fix) && Sha(reference.Tip) && claimed == observed
                ? observed : "unverified" };
        }
        return new(facts.Fix, facts.PullNumber, Check(facts.Master, answer.Master), Check(facts.Release, answer.Release));
    }

    private static bool Verdict(string? value) => value is "present" or "absent" or "unverified";

    public static string? Render(string? result)
    {
        if (result is not { Length: > 0 and <= 2048 })
            return null;
        GitHubReviewFinding? report;
        try { report = JsonSerializer.Deserialize<GitHubReviewFinding>(result); }
        catch (JsonException) { return null; }
        if (report is not { Master.Name: "master", Release.Name: { } rc }
            || (rc != "rc/unknown" && !DateOnly.TryParseExact(rc, "'rc/'yyyy-MM-dd", null,
                System.Globalization.DateTimeStyles.None, out _))
            || report.Fix != null && !Sha(report.Fix) || report.Pull <= 0)
            return null;

        bool Valid(ReviewRefEvidence item) => Verdict(item.Comparison)
            && (item.Tip == null || Sha(item.Tip))
            && (item.Comparison == "unverified" || item.Name != "rc/unknown" && Sha(item.Tip) && Sha(report.Fix));
        if (!Valid(report.Master) || !Valid(report.Release))
            return null;
        static string Line(ReviewRefEvidence item) =>
            $"- {item.Name} @ {item.Tip ?? "unknown"}: {item.Comparison} ({item.Comparison switch
            { "present" => "ancestor", "absent" => "not-ancestor", _ => "insufficient-proof" }})";
        var pull = report.Pull is { } number ? $" PR #{number}" : "";
        return $"Verification{pull} · fix {report.Fix ?? "unknown"}\n{Line(report.Master)}\n{Line(report.Release)}";
    }
}
