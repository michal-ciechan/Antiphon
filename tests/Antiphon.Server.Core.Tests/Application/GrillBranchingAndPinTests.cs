using System.Text;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Core;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// GitHub #182, Wanted 5: show-if / skip-if on earlier answers, per viewer. A question whose condition is not met by that
/// person's answers (or the settled decision) is never in their page's state; the note says why so it can be reopened.
/// </summary>
[Category("Unit")]
public sealed class GrillBranchingTests
{
    private static JsonObject State() => JsonNode.Parse("""
        {"topic":"t","note":"Round 2 is up.","questions":[
          {"id":"q1","round":1,"title":"Storage","status":"open","rec":{"option":"A","why":"w"},"options":[{"k":"A","text":"Postgres"},{"k":"B","text":"Files"}]},
          {"id":"q2","round":2,"title":"Backups of files","status":"open","rec":{"option":"A","why":"w"},"showIf":{"q":"q1","in":["B"]}},
          {"id":"q3","round":2,"title":"Index tuning","status":"open","rec":{"option":"A","why":"w"},"skipIf":[{"q":"q1","notIn":["A"]}]},
          {"id":"q4","round":2,"title":"Old question","status":"open","rec":{"why":"w"},"removed":"the card dropped it"},
          {"id":"q5","round":3,"title":"Only after backups","status":"open","rec":{"why":"w"},"showIf":{"q":"q2","answered":true}}]}
        """)!.AsObject();

    private static JsonObject Answer(string option) => new() { ["kind"] = "option", ["option"] = option };

    private static IReadOnlyList<string?> Ids(JsonObject view) => view["questions"]!.AsArray().Select(q => GrillPatch.Str(q!["id"])).ToList();

    [Test]
    public void A_question_whose_condition_the_viewers_answer_rules_out_is_never_in_their_state()
    {
        var answers = new Dictionary<string, JsonObject> { ["q1"] = Answer("A") };
        var (view, skipped) = GrillBranching.ForViewer(State(), id => answers.GetValueOrDefault(id), new HashSet<string>());
        Ids(view).ShouldBe(["q1", "q3"]);
        skipped.Select(s => s.Id).ShouldBe(["q2", "q4", "q5"]);
        skipped.Single(s => s.Id == "q2").Reason.ShouldBe("shown only if q1 is B");
        skipped.Single(s => s.Id == "q4").Reason.ShouldBe("removed: the card dropped it");
        GrillPatch.Str(view["note"])!.ShouldStartWith("Round 2 is up. Not asked here: q2 (shown only if q1 is B)");
        GrillPatch.Str(view["questions"]![0]!["status"]).ShouldBe("answered", "the viewer's own answer shows");

        var other = new Dictionary<string, JsonObject> { ["q1"] = Answer("B") };
        var (forB, skippedB) = GrillBranching.ForViewer(State(), id => other.GetValueOrDefault(id), new HashSet<string>());
        Ids(forB).ShouldBe(["q1", "q2"]);
        skippedB.Single(s => s.Id == "q3").Reason.ShouldBe("skipped because q1 is not A");
    }

    [Test]
    public void The_settled_decision_counts_when_the_viewer_has_not_answered_and_a_reopened_question_shows_anyway()
    {
        var state = State();
        state["questions"]![0]!["status"] = "answered";
        state["questions"]![0]!["answer"] = new JsonObject { ["kind"] = "accept" };
        var (view, _) = GrillBranching.ForViewer(state, _ => null, new HashSet<string> { "q2" });
        Ids(view).ShouldBe(["q1", "q2", "q3"], "accept means the recommendation A: q3 is asked, q2 only because it was reopened");
    }

    [Test]
    public void Keys_read_options_a_single_option_or_the_recommendation_for_an_accept()
    {
        var question = JsonNode.Parse("""{"rec":{"options":["A","C"]}}""")!.AsObject();
        GrillBranching.Keys(JsonNode.Parse("""{"kind":"accept"}""")!.AsObject(), question).ShouldBe(["A", "C"]);
        GrillBranching.Keys(JsonNode.Parse("""{"kind":"option","options":["B"]}""")!.AsObject(), question).ShouldBe(["B"]);
        GrillBranching.Keys(JsonNode.Parse("""{"kind":"text","text":"x"}""")!.AsObject(), question).ShouldBeEmpty();
    }
}

/// <summary>
/// GitHub #182, "Stay in sync with upstream": the vendored grill-with-ui files are byte-identical to the pinned commit (their
/// hashes match pin.json), the embedded copies are the same bytes, and the hosted page is upstream's page unchanged apart from
/// the adapter script placed before the page's own scripts.
/// </summary>
[Category("Unit")]
public sealed class GrillUpstreamPinTests
{
    private static string RepoRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Antiphon.sln")))
                directory = directory.Parent;
            return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate the repo root (Antiphon.sln).");
        }
    }

    private static string Vendored => Path.Combine(RepoRoot, "server", "ThirdParty", "grill-with-ui");

    [Test]
    public void Every_vendored_file_matches_its_pinned_hash_and_the_embedded_copy_is_the_same_bytes()
    {
        var pin = GrillUpstream.ParsePin(File.ReadAllText(Path.Combine(Vendored, "pin.json")));
        pin.Commit.ShouldBe(GrillUpstream.Pin.Commit, "the embedded pin is the file in the repo");
        pin.Commit.Length.ShouldBe(40);
        pin.Repo.ShouldBe("jasonku09/grill-with-ui");
        pin.Files.Select(f => f.Name).ShouldBe(["page.html", "SKILL.md", "visual-brief.md", "markdown.mjs", "server.mjs", "LICENSE", "README.md"], ignoreOrder: true);
        foreach (var file in pin.Files)
        {
            var bytes = File.ReadAllBytes(Path.Combine(Vendored, file.Name));
            GrillUpstream.Sha256(bytes).ShouldBe(file.Sha256, $"{file.Name} differs from the pinned upstream commit: vendored files are never edited");
            GrillUpstream.Read(file.Name).ShouldBe(bytes, $"{file.Name}: the embedded copy");
            bytes.ShouldNotContain((byte)'\r', $"{file.Name}: git blob bytes are LF; a checkout must not convert them");
        }

        Directory.GetFiles(Vendored).Select(Path.GetFileName).Where(f => f != "pin.json")
            .ShouldBe(pin.Files.Select(f => f.Name), ignoreOrder: true, "every vendored file is pinned");
    }

    [Test]
    public void The_hosted_page_is_upstreams_page_with_only_the_adapter_script_before_its_own_scripts()
    {
        const string pageBase = "/api/cards/c/grill/s/page";
        var page = GrillUpstream.RenderPage(pageBase, "dark");
        var upstream = GrillUpstream.ReadText("page.html").Replace("__GRILL_THEME__", "dark", StringComparison.Ordinal);
        var script = page.IndexOf("<script>/* Antiphon grill adapter", StringComparison.Ordinal);
        script.ShouldBeGreaterThan(0);
        var end = page.IndexOf("</script>", script, StringComparison.Ordinal) + "</script>".Length;
        (page[..(script - 1)] + page[end..]).ShouldBe(upstream, "removing the adapter script gives upstream's page back");
        script.ShouldBeLessThan(page.IndexOf("<script>\n\"use strict\"", StringComparison.Ordinal), "the adapter runs before the page's own script");
        foreach (var path in GrillUpstream.PagePaths)
            (upstream.Contains($"\"{path}", StringComparison.Ordinal) || upstream.Contains($"`{path}", StringComparison.Ordinal))
                .ShouldBeTrue($"page.html still fetches {path} root-absolute; the adapter maps it");
        page[script..end].ShouldContain(pageBase);
    }

    [Test]
    public void The_known_send_actions_and_state_keys_are_the_ones_the_pinned_skill_documents()
    {
        var skill = GrillUpstream.ReadText("SKILL.md");
        foreach (var action in GrillUpstream.SendActions)
            skill.ShouldContain($"\"type\": \"{action}\"");
        var (actions, keys) = Antiphon.Server.Application.Core.GrillUpstreamDocs.Documented(skill);
        actions.ShouldBeEmpty("every action the pinned SKILL.md documents is known");
        keys.ShouldBeEmpty("every top-level state key the pinned SKILL.md documents is known");
        var newer = skill.Replace("{ \"type\": \"finish\", \"subagent\": true } ] }", "{ \"type\": \"finish\", \"subagent\": true }, { \"type\": \"summarize\" } ] }")
            .Replace("  \"axes\":", "  \"mood\": {},\n  \"axes\":");
        var (newActions, newKeys) = Antiphon.Server.Application.Core.GrillUpstreamDocs.Documented(newer);
        newActions.ShouldBe(["summarize"]);
        newKeys.ShouldBe(["mood"]);
    }
}
