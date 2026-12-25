using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2180: the run projection of each select candidate and the approval verdict.
/// Missing stored keys stay absent; a present false, 0 or empty array stays as stored.
/// </summary>
[Category("Unit")]
public class Card2180NodeVerdictProjectionTests
{
    private const string Ellipsis = "\u2026";

    [Test]
    public void Select_candidates_keep_probability_reason_and_rejected_checks()
    {
        var selected = ReviewWalk.ToJson(new SelectOutput("catalogue", [],
        [
            new CheckSelection("sec-01", "Validate input", "security", ReviewSeverity.Major, 0.9, true, "touches parsing"),
            new CheckSelection("perf-02", "Hot loop", "performance", ReviewSeverity.Minor, 0.1, false, "no loops"),
        ]));
        using var document = ProjectDecision(selected);
        document.RootElement.TryGetProperty("candidates", out var candidates).ShouldBeTrue();

        var rows = candidates.EnumerateArray().ToList();
        rows.Count.ShouldBe(2);
        var perf = rows.Single(row => row.GetProperty("id").GetString() == "perf-02");
        perf.GetProperty("selected").GetBoolean().ShouldBeFalse();
        perf.GetProperty("probability").GetDouble().ShouldBe(0.1);
        perf.GetProperty("reason").GetString().ShouldBe("no loops");
        rows.Single(row => row.GetProperty("id").GetString() == "sec-01").GetProperty("selected").GetBoolean().ShouldBeTrue();
        document.RootElement.GetProperty("selectedChecks").EnumerateArray().Select(row => row.GetProperty("id").GetString())
            .ShouldBe(["sec-01"]);

        using var appended = ProjectDecision(Append(selected,
            new JsonObject { ["id"] = "bare-01" },
            new JsonObject { ["id"] = "typed-01", ["selected"] = "true", ["reason"] = new string('a', 300) },
            new JsonObject { ["title"] = "missing-id" }));
        var extra = appended.RootElement.GetProperty("candidates").EnumerateArray().ToList();
        extra.Select(row => row.GetProperty("id").GetString()).ShouldBe(["sec-01", "bare-01", "typed-01", "perf-02"]);
        Absent(extra.Single(row => row.GetProperty("id").GetString() == "bare-01"), "selected").ShouldBeTrue();
        Absent(extra.Single(row => row.GetProperty("id").GetString() == "bare-01"), "probability").ShouldBeTrue();
        Absent(extra.Single(row => row.GetProperty("id").GetString() == "typed-01"), "selected").ShouldBeTrue();
        Absent(extra.Single(row => row.GetProperty("id").GetString() == "typed-01"), "probability").ShouldBeTrue();
        var cut = extra.Single(row => row.GetProperty("id").GetString() == "typed-01").GetProperty("reason").GetString()!;
        cut.Length.ShouldBe(240);
        cut.ShouldEndWith(Ellipsis);

        using var storedZero = ProjectDecision("""{"candidates":[{"id":"zero-01","selected":false,"probability":0}]}""");
        var zero = storedZero.RootElement.GetProperty("candidates").EnumerateArray().Single();
        zero.GetProperty("selected").GetBoolean().ShouldBeFalse();
        zero.GetProperty("probability").GetDouble().ShouldBe(0d);

        using var empty = ProjectDecision("""{"candidates":[]}""");
        empty.RootElement.GetProperty("candidates").GetArrayLength().ShouldBe(0);
        empty.RootElement.GetProperty("candidatesOmitted").GetInt32().ShouldBe(0);

        var emoji = new string('a', 238) + "\U0001F600zzz";
        using var surrogate = ProjectDecision(new JsonObject
        {
            ["candidates"] = new JsonArray { new JsonObject { ["id"] = "emoji-01", ["selected"] = true, ["reason"] = emoji } },
        }.ToJsonString());
        var projected = surrogate.RootElement.GetProperty("candidates").EnumerateArray().Single().GetProperty("reason").GetString()!;
        projected.ShouldBe(new string('a', 238) + Ellipsis);
        projected.Length.ShouldBe(239);
        projected[^2].ShouldBe('a');

        using var categorise = ProjectDecision("""{"changeKind":"bugfix"}""");
        categorise.RootElement.GetProperty("changeKind").GetString().ShouldBe("bugfix");
        Absent(categorise.RootElement, "candidates").ShouldBeTrue();
        Absent(categorise.RootElement, "candidatesOmitted").ShouldBeTrue();

        NodeDecisionFields.Read(Decision("{broken")).ShouldBeNull();
    }

    [Test]
    public void Rejected_candidates_stop_at_thirty_two_preferring_a_probability()
    {
        var rejected = Enumerable.Range(0, 33)
            .Select(i => Check($"rej-{i:00}", false, 0.01 * (i + 1)))
            .ToArray();
        using var document = ProjectDecision(SelectJson(new[] { Check("keep", true, 0.99) }.Concat(rejected).ToArray()));
        document.RootElement.TryGetProperty("candidatesOmitted", out var omitted).ShouldBeTrue();

        omitted.GetInt32().ShouldBe(1);
        var ids = Ids(document.RootElement);
        ids[0].ShouldBe("keep");
        ids.Count.ShouldBe(33);
        ids.ShouldNotContain("rej-00");
        ids.Skip(1).ShouldBe(Enumerable.Range(1, 32).Select(i => $"rej-{i:00}").Reverse());

        var shadows = Enumerable.Range(0, 40).Select(i => Check($"shadow-{i:00}", false, null, shadow: true, shadowSelected: true));
        using var shadowed = ProjectDecision(SelectJson(shadows.Concat(rejected).ToArray()));
        shadowed.RootElement.GetProperty("candidatesOmitted").GetInt32().ShouldBe(1);
        var shadowIds = Ids(shadowed.RootElement);
        Enumerable.Range(0, 40).Select(i => $"shadow-{i:00}").ShouldBeSubsetOf(shadowIds);
        shadowIds.ShouldNotContain("rej-00");

        var scored = new[] { Check("low-a", false, 0.2), Check("low-b", false, 0.2) };
        var unscored = Enumerable.Range(0, 40).Select(i => Check($"u-{i:00}", false, null));
        using var mixed = ProjectDecision(SelectJson(scored.Concat(unscored).ToArray()));
        mixed.RootElement.GetProperty("candidatesOmitted").GetInt32().ShouldBe(10);
        var mixedIds = Ids(mixed.RootElement);
        mixedIds.Take(2).ShouldBe(["low-a", "low-b"]);
        mixedIds.Count.ShouldBe(32);
        mixedIds.Skip(2).ShouldBe(Enumerable.Range(0, 30).Select(i => $"u-{i:00}"));

        var ties = Enumerable.Range(0, 33).Select(i => Check($"tie-{i:00}", false, 0.2)).ToArray();
        using var tie = ProjectDecision(SelectJson(ties));
        var tieIds = Ids(tie.RootElement);
        tieIds.ShouldBe(Enumerable.Range(0, 32).Select(i => $"tie-{i:00}"));
        tieIds.ShouldNotContain("tie-32");

        var zeros = new[] { Check("unscored", false, null) }
            .Concat(Enumerable.Range(0, 32).Select(i => Check($"z-{i:00}", false, 0)))
            .ToArray();
        using var zero = ProjectDecision(SelectJson(zeros));
        var zeroIds = Ids(zero.RootElement);
        zeroIds.ShouldNotContain("unscored");
        zeroIds.ShouldContain("z-31");
        zeroIds.ShouldBe(Enumerable.Range(0, 32).Select(i => $"z-{i:00}"));
    }

    [Test]
    public void Approval_fields_project_the_verdict_and_leave_missing_keys_null()
    {
        var verdict = new ApprovalVerdict(
            true,
            ["the PR is large (size L, LargeSizes)"],
            ["author is new to the repo"],
            "instance");
        var execution = Code(ReviewWalk.ToJson(verdict));
        NodeApprovalFields.Read(execution).ShouldNotBeNull();

        using var document = ProjectApproval(execution.OutputJson!);
        document.RootElement.GetProperty("required").GetBoolean().ShouldBeTrue();
        document.RootElement.GetProperty("reasons").EnumerateArray().Select(item => item.GetString())
            .ShouldBe(["the PR is large (size L, LargeSizes)"]);
        document.RootElement.GetProperty("notChecked").EnumerateArray().Select(item => item.GetString())
            .ShouldBe(["author is new to the repo"]);
        document.RootElement.GetProperty("policySource").GetString().ShouldBe("instance");

        using var rationale = ProjectApproval("""{"rationale":"because"}""");
        rationale.RootElement.GetProperty("rationale").GetString().ShouldBe("because");
        Absent(rationale.RootElement, "required").ShouldBeTrue();
        Absent(rationale.RootElement, "reasons").ShouldBeTrue();
        Absent(rationale.RootElement, "notChecked").ShouldBeTrue();
        Absent(rationale.RootElement, "policySource").ShouldBeTrue();

        using var recorded = ProjectApproval(ReviewWalk.ToJson(
            new ApprovalRecord(new string('a', 40), null, "antiphon[bot]", ["ci-green", "no-open-human-threads"])));
        recorded.RootElement.GetProperty("notChecked").EnumerateArray().Select(item => item.GetString())
            .ShouldBe(["ci-green", "no-open-human-threads"]);
        Absent(recorded.RootElement, "required").ShouldBeTrue();

        using var coerced = ProjectApproval("""{"rationale":"kept","required":"true"}""");
        coerced.RootElement.GetProperty("rationale").GetString().ShouldBe("kept");
        Absent(coerced.RootElement, "required").ShouldBeTrue();

        using var notRequired = ProjectApproval("""{"required":false}""");
        notRequired.RootElement.GetProperty("required").GetBoolean().ShouldBeFalse();

        using var emptyLists = ProjectApproval("""{"reasons":[],"notChecked":[]}""");
        emptyLists.RootElement.GetProperty("reasons").GetArrayLength().ShouldBe(0);
        emptyLists.RootElement.GetProperty("notChecked").GetArrayLength().ShouldBe(0);

        using var cut = ProjectApproval($$"""{"notChecked":["{{new string('b', 300)}}"]}""");
        var item = cut.RootElement.GetProperty("notChecked").EnumerateArray().Single().GetString()!;
        item.Length.ShouldBe(240);
        item.ShouldEndWith(Ellipsis);

        NodeApprovalFields.Read(new ReviewNodeExecution { Kind = ReviewNodeKind.Decision, OutputJson = execution.OutputJson }).ShouldBeNull();
        NodeApprovalFields.Read(Code("{broken")).ShouldBeNull();
    }

    private static CheckSelection Check(string id, bool selected, double? probability, bool shadow = false, bool shadowSelected = false) =>
        new CheckSelection(id, id, "general", ReviewSeverity.Minor, probability, selected, "reason")
        {
            Shadow = shadow,
            ShadowSelected = shadowSelected,
        };

    private static string SelectJson(CheckSelection[] candidates) =>
        ReviewWalk.ToJson(new SelectOutput("catalogue", [], candidates));

    private static string Append(string json, params JsonNode[] extra)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        var array = root["candidates"]!.AsArray();
        foreach (var item in extra)
            array.Add(item);
        return root.ToJsonString();
    }

    private static ReviewNodeExecution Decision(string json) => new() { Kind = ReviewNodeKind.Decision, OutputJson = json };

    private static ReviewNodeExecution Code(string json) => new() { Kind = ReviewNodeKind.Code, OutputJson = json };

    private static JsonDocument ProjectDecision(string json) =>
        JsonDocument.Parse(JsonSerializer.Serialize(NodeDecisionFields.Read(Decision(json)), ReviewWalk.Json));

    private static JsonDocument ProjectApproval(string json) =>
        JsonDocument.Parse(JsonSerializer.Serialize(NodeApprovalFields.Read(Code(json)), ReviewWalk.Json));

    private static bool Absent(JsonElement element, string name) =>
        element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null;

    private static List<string> Ids(JsonElement decision) =>
        decision.GetProperty("candidates").EnumerateArray().Select(row => row.GetProperty("id").GetString()!).ToList();
}
