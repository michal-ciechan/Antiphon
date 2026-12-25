using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #220: the deck prompt and style guide resolve through the instance, company, team and repo layers, patches apply, and the lock
/// records them. With no layer file the built-in prompt and its version stay today's.
/// </summary>
[Category("Unit")]
public sealed class ReviewDeckPromptTests
{
    private const string OrgSha = "0123456789ab0123456789ab0123456789ab0123";
    private const string RepoSha = "abcdefabcdefabcdefabcdefabcdefabcdefabcd";

    [Test]
    public void Built_in_documents_render_as_todays_rules_and_instructions()
    {
        ReviewDeckPrompts.BuiltInDocument(ReviewDeckPrompts.StyleTarget).ShouldNotBeNull().Render().ShouldBe(ReviewDeckBuilder.Rules);
        ReviewDeckPrompts.BuiltInDocument("pr-deck/slide-reviewer").ShouldNotBeNull().Render()
            .ShouldBe(ReviewDeckBuilder.BuiltInText(ReviewDeckKinds.Reviewer));
        ReviewDeckPrompts.BuiltInInstructions(ReviewDeckKinds.Reviewer).ShouldBe(ReviewDeckBuilder.BuiltInText(ReviewDeckKinds.Reviewer));
    }

    [Test]
    public void No_layer_keeps_todays_prompt_version_and_the_request_text()
    {
        var prompt = ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer);
        prompt.Version.ShouldBe(ReviewDeckBuilder.PromptVersion);
        prompt.Changed.ShouldBeFalse();
        prompt.Stamp.Parts.Select(p => p.LayerKind).ShouldBe(["system", "system"]);

        var inputs = Inputs();
        var plain = ReviewDeckBuilder.Prepare(inputs, ReviewFileClassifier.Default);
        var resolved = ReviewDeckBuilder.Prepare(inputs, ReviewFileClassifier.Default, prompt: prompt);
        resolved.Request.Instructions.ShouldBe(plain.Request.Instructions);
        resolved.Prompt.ShouldNotBeNull().Version.ShouldBe(ReviewDeckBuilder.PromptVersion);
    }

    [Test]
    public void Repo_style_overrides_the_company_file_and_the_stamp_names_the_repo()
    {
        var org = Bundle(ReviewLayerKinds.Org, "acme", OrgSha, Style("Company voice only."));
        var repo = Bundle(ReviewLayerKinds.Repo, "acme/widgets", RepoSha, Style("Repo voice wins."));

        var prompt = ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, [org, repo]);

        prompt.Instructions.ShouldContain("Repo voice wins.");
        prompt.Instructions.ShouldNotContain("Company voice only.");
        prompt.Changed.ShouldBeTrue();
        var style = prompt.Stamp.Parts.Single(p => p.Part == ReviewDeckPrompts.StylePart);
        style.LayerKind.ShouldBe(ReviewLayerKinds.Repo);
        style.Layer.ShouldBe("repo@abcdefabcdef");
        style.File.ShouldBe("prompts/pr-deck/style.md");
        style.Patched.ShouldBeFalse();
        prompt.Version.ShouldNotBe(ReviewDeckBuilder.PromptVersion);
        prompt.Version.ShouldStartWith("v1-reviewer-");
    }

    [Test]
    public void Instance_then_company_then_repo_the_later_layer_wins()
    {
        var folder = Path.Combine(Path.GetTempPath(), "deck-prompts-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "style.md"), StyleBody("Instance voice only."));
            var instance = ReviewDeckPrompts.ReadInstanceFolder(folder);
            instance.Keys.ShouldBe(["prompts/pr-deck/style.md"]);

            var alone = ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, instanceFiles: instance);
            alone.Instructions.ShouldContain("Instance voice only.");
            alone.Stamp.Parts.Single(p => p.Part == ReviewDeckPrompts.StylePart).Layer.ShouldBe("instance local@local");

            var org = Bundle(ReviewLayerKinds.Org, "acme", OrgSha, Style("Company voice only."));
            var overOrg = ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, [org], instance);
            overOrg.Instructions.ShouldContain("Company voice only.");
            overOrg.Instructions.ShouldNotContain("Instance voice only.");
            overOrg.Stamp.Parts.Single(p => p.Part == ReviewDeckPrompts.StylePart).LayerKind.ShouldBe(ReviewLayerKinds.Org);

            var repo = Bundle(ReviewLayerKinds.Repo, "acme/widgets", RepoSha, Style("Repo voice wins."));
            var overRepo = ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, [org, repo], instance);
            overRepo.Instructions.ShouldContain("Repo voice wins.");
            overRepo.Instructions.ShouldNotContain("Company voice only.");
            overRepo.Stamp.Parts.Single(p => p.Part == ReviewDeckPrompts.StylePart).LayerKind.ShouldBe(ReviewLayerKinds.Repo);
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void A_style_patch_appends_the_house_line_onto_the_built_in_rules()
    {
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", OrgSha, new Dictionary<string, string>
        {
            ["prompts/pr-deck/style.patch.md"] = "---\npatches: pr-deck/style\n---\n@append claims\nHouse line for claims.\n",
        });

        var prompt = ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, [team]);

        prompt.Instructions.ShouldContain("House line for claims.");
        prompt.Instructions.ShouldContain(ReviewDeckBuilder.Rules);
        var style = prompt.Stamp.Parts.Single(p => p.Part == ReviewDeckPrompts.StylePart);
        style.Patched.ShouldBeTrue();
        style.LayerKind.ShouldBe(ReviewLayerKinds.Team);
        prompt.Version.ShouldNotBe(ReviewDeckBuilder.PromptVersion);
    }

    [Test]
    public void A_release_slide_file_overrides_that_kind_only()
    {
        var repo = Bundle(ReviewLayerKinds.Repo, "acme/widgets", RepoSha, new Dictionary<string, string>
        {
            ["prompts/pr-deck/slide-release.md"] = "<!-- @section: task -->\nCustom release deck. Keep it short.\n",
        });

        var release = ReviewDeckPrompts.Resolve(ReviewDeckKinds.Release, [repo]);
        release.Instructions.ShouldContain("Custom release deck. Keep it short.");
        release.SlideChanged.ShouldBeTrue();
        release.StyleChanged.ShouldBeFalse();
        release.Stamp.Parts.Single(p => p.Part == ReviewDeckPrompts.SlidePart).LayerKind.ShouldBe(ReviewLayerKinds.Repo);
        release.Version.ShouldStartWith("v1-release-");
        release.Version.ShouldNotBe(ReviewDeckKinds.PromptVersionOf(ReviewDeckKinds.Release));

        var reviewer = ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, [repo]);
        reviewer.Version.ShouldBe(ReviewDeckBuilder.PromptVersion);
        reviewer.Instructions.ShouldNotContain("Custom release deck.");
    }

    /// <summary>
    /// GitHub #313: a layer's slide file reaches the outline, first-write and regenerate calls, not only a whole-deck call: a section named
    /// for the call (outline, slide-summary) or else the rest of the file, after the call's own answer shape. With no slide file, and
    /// with only a style file, those calls stay as they were.
    /// </summary>
    [Test]
    public async Task C313_a_layers_slide_file_reaches_the_outline_write_and_regenerate_calls()
    {
        var repo = Bundle(ReviewLayerKinds.Repo, "acme/widgets", RepoSha, new Dictionary<string, string>
        {
            ["prompts/pr-deck/slide-reviewer.md"] = "<!-- @section: task -->\nOne flow only, from the HTTP entry point. Questions stay empty.\n"
                + "<!-- @section: outline -->\nPlan exactly one flow.\n<!-- @section: slide-summary -->\nSummary in three plain sentences.\n",
        });
        var prompt = ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, [repo]);
        var draft = ReviewDeckBuilder.Prepare(Inputs(), ReviewFileClassifier.Default, prompt: prompt);
        const string outlineAnswer = "{\"headline\":\"Retry overrides\",\"flows\":[{\"title\":\"Request path\"}],\"questions\":false}";
        var story = (await ReviewDeckBuilder.AssembleOutlineAsync(draft, outlineAnswer, (_, _) => Task.FromResult<string?>(null),
            CancellationToken.None)).Story;
        var summary = story.Slides.ToList().FindIndex(s => s.Kicker == "The change");
        var flow = story.Slides.ToList().FindIndex(s => s.Kicker == "Call path");

        var outline = ReviewDeckBuilder.OutlineRequest(draft).Instructions;
        outline.ShouldStartWith(ReviewDeckBuilder.OutlineRequestMarker, Case.Sensitive);
        outline.ShouldContain(ReviewDeckBuilder.OutlineShape.Trim(), Case.Sensitive);
        outline.ShouldContain($"(prompts/pr-deck/slide-reviewer.md from {repo.Label})", Case.Sensitive);
        repo.Label.ShouldStartWith("repo@");
        outline.ShouldEndWith("Plan exactly one flow.\n", Case.Sensitive);
        outline.ShouldNotContain("Summary in three plain sentences.", Case.Sensitive);

        var write = ReviewDeckBuilder.SlideRequest(draft, story, summary, "summary", first: true).Instructions;
        write.ShouldStartWith(ReviewDeckBuilder.WriteSlideRequestMarker, Case.Sensitive);
        write.ShouldEndWith("Summary in three plain sentences.\n", Case.Sensitive);
        // No section for flows: the rest of the slide file (without the other calls' sections) applies.
        var regenerate = ReviewDeckBuilder.SlideRequest(draft, story, flow, "flows").Instructions;
        regenerate.ShouldStartWith(ReviewDeckBuilder.SlideRequestMarker, Case.Sensitive);
        regenerate.ShouldEndWith("One flow only, from the HTTP entry point. Questions stay empty.\n", Case.Sensitive);
        regenerate.ShouldNotContain("Plan exactly one flow.", Case.Sensitive);

        // Built in, or a style file alone: the calls' instructions are unchanged.
        var plain = ReviewDeckBuilder.Prepare(Inputs(), ReviewFileClassifier.Default, prompt: ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer));
        var styled = ReviewDeckBuilder.Prepare(Inputs(), ReviewFileClassifier.Default,
            prompt: ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, [Bundle(ReviewLayerKinds.Repo, "acme/widgets", RepoSha, Style("House style."))]));
        ReviewDeckBuilder.OutlineRequest(plain).Instructions.ShouldNotContain("The deck's own instructions");
        ReviewDeckBuilder.SlideRequest(styled, story, summary, "summary").Instructions.ShouldNotContain("The deck's own instructions");
    }

    [Test]
    [Arguments(ReviewDeckKinds.Reviewer, "")]
    [Arguments(ReviewDeckKinds.Reviewer, "slide-guidance")]
    [Arguments(ReviewDeckKinds.Release, "slide-guidance")]
    public async Task C2567_shared_slide_text_and_style_reach_all_three_calls(string kind, string anchor)
    {
        var policy = new ReviewPolicySettings { Deck = new() { PerSlide = true } };
        ReviewDeckSteps.PerSlide(policy, kind).ShouldBeTrue();
        const string guidance = "Lead with the retry limit and describe one flow.";
        const string voice = "Use the team's vocabulary.";
        var file = $"prompts/pr-deck/slide-{kind}.md";
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", OrgSha, Style(voice));
        var repo = Bundle(ReviewLayerKinds.Repo, "acme/widgets", RepoSha, new()
        {
            [file] = anchor.Length == 0 ? guidance : $"<!-- @section: {anchor} -->\n{guidance}",
        });
        var prompt = ReviewDeckPrompts.Resolve(kind, [team, repo], deck: policy.Deck);
        var slide = prompt.Stamp.Parts.Single(p => p.Part == ReviewDeckPrompts.SlidePart);
        (slide.File, slide.Layer).ShouldBe((file, repo.Label));
        prompt.Stamp.Version.ShouldNotBe(ReviewDeckPrompts.Resolve(kind, [team], deck: policy.Deck).Version);

        var calls = await SummaryCalls(prompt, kind);
        foreach (var instructions in new[] { calls.Outline, calls.Write, calls.Regenerate })
        {
            instructions.ShouldContain(voice, Case.Sensitive);
            instructions.ShouldEndWith(guidance + "\n", Case.Sensitive);
            instructions.ShouldContain($"({file} from {repo.Label})", Case.Sensitive);
            instructions.ShouldNotContain("@section");
        }
    }

    [Test]
    public async Task C2567_moving_text_between_calls_invalidates_the_deck_even_when_whole_deck_text_is_identical()
    {
        const string guidance = "Keep the headline short.";
        ReviewDeckPrompt Resolve(string anchor) => ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, instanceFiles: new Dictionary<string, string>
        {
            ["prompts/pr-deck/slide-reviewer.md"] = $"<!-- @section: {anchor} -->\n{guidance}",
        });

        var outline = Resolve("outline");
        var summary = Resolve("slide-summary");
        outline.Instructions.ShouldBe(summary.Instructions);
        var before = await SummaryCalls(outline);
        var after = await SummaryCalls(summary);
        before.Outline.ShouldContain(guidance);
        before.Write.ShouldNotContain(guidance);
        after.Outline.ShouldNotContain(guidance);
        after.Write.ShouldContain(guidance);
        after.Regenerate.ShouldContain(guidance);
        summary.Version.ShouldNotBe(outline.Version);
        summary.Stamp.Version.ShouldBe(summary.Version);
    }

    [Test]
    public async Task C2567_without_a_slide_file_only_the_style_changes()
    {
        var deck = new ReviewDeckPolicySettings { PerSlide = true };
        var builtIn = await SummaryCalls(null);
        (await SummaryCalls(ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, deck: deck))).ShouldBe(builtIn);
        const string voice = "Use plain language.";
        var styled = await SummaryCalls(ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, instanceFiles: Style(voice), deck: deck));
        styled.Outline.ShouldBe(builtIn.Outline + "\n\n" + voice + "\n");
        styled.Write.ShouldBe(builtIn.Write.Replace(ReviewDeckBuilder.Rules, voice + "\n", StringComparison.Ordinal));
        styled.Regenerate.ShouldBe(builtIn.Regenerate.Replace(ReviewDeckBuilder.Rules, voice + "\n", StringComparison.Ordinal));
    }

    private static async Task<(string Outline, string Write, string Regenerate)> SummaryCalls(ReviewDeckPrompt? prompt,
        string kind = ReviewDeckKinds.Reviewer)
    {
        var draft = ReviewDeckBuilder.Prepare(Inputs(), ReviewFileClassifier.Default, kind, prompt);
        var outline = ReviewDeckBuilder.OutlineRequest(draft).Instructions;
        var story = (await ReviewDeckBuilder.AssembleOutlineAsync(draft, """{"headline":"Retry overrides"}""",
            (_, _) => Task.FromResult<string?>(null), CancellationToken.None)).Story;
        var index = story.Pending.ShouldNotBeNull().Single(i => ReviewDeckBuilder.SectionOf(story.Slides[i]) == "summary");
        var write = ReviewDeckBuilder.SlideRequest(draft, story, index, "summary", first: true).Instructions;
        const string answer = """{"summary":{"headline":"Retry override","why":"Set a limit","risk":{"level":"low"}}}""";
        var (written, _) = await ReviewDeckBuilder.AssembleSlideAsync(draft, answer, "summary", 0,
            (_, _) => Task.FromResult<string?>(null), CancellationToken.None);
        var slides = story.Slides.ToList();
        slides[index] = written.ShouldNotBeNull();
        story = story with { Slides = slides, Pending = story.Pending!.Except([index]).ToList() };
        var regenerate = ReviewDeckBuilder.SlideRequest(draft, story, index, "summary", first: false).Instructions;
        outline.ShouldStartWith(ReviewDeckBuilder.OutlineRequestMarker, Case.Sensitive);
        outline.ShouldContain(ReviewDeckBuilder.OutlineShape, Case.Sensitive);
        write.ShouldStartWith(ReviewDeckBuilder.WriteSlideRequestMarker, Case.Sensitive);
        regenerate.ShouldStartWith(ReviewDeckBuilder.SlideRequestMarker, Case.Sensitive);
        return (outline, write, regenerate);
    }

    [Test]
    public void The_lock_records_a_style_patch_against_the_system_and_a_whole_file_against_its_parent()
    {
        var patchFiles = new Dictionary<string, string>
        {
            ["prompts/pr-deck/style.patch.md"] = "---\npatches: pr-deck/style\n---\n@append claims\nHouse line for claims.\n",
        };
        var patched = ReviewLayerDrift.Lock(patchFiles, ReviewLayerUpstream.Of("org", new Dictionary<string, string>(), ReviewLayerSystem.None));
        var patch = patched.Items["prompts/pr-deck/style.patch.md"];
        (patch.Kind, patch.Patches, patch.BaseLayer).ShouldBe((ReviewLockItem.PromptKind, "pr-deck/style", "system"));
        patch.Parts.Keys.ShouldBe(["claims"]);

        var roundTrip = new ReviewLayerLock(new Dictionary<string, ReviewBundlePin>(), patched.Items, [], new Dictionary<string, string>(), patched.Texts).Write();
        var read = ReviewLayerLock.Parse(roundTrip).Item("prompts/pr-deck/style.patch.md").ShouldNotBeNull();
        (read.Patches, read.BaseLayer).ShouldBe(("pr-deck/style", "system"));

        var parent = new Dictionary<string, string> { ["prompts/pr-deck/style.md"] = StyleBody("Parent style.") };
        var child = new Dictionary<string, string> { ["prompts/pr-deck/style.md"] = StyleBody("Child style.") };
        var whole = ReviewLayerDrift.Lock(child, ReviewLayerUpstream.Of("org", parent, ReviewLayerSystem.None));
        var file = whole.Items["prompts/pr-deck/style.md"];
        (file.Patches, file.BaseLayer).ShouldBe(("pr-deck/style", "org"));
        file.Parts.ContainsKey("claims").ShouldBeTrue();
    }

    private static string StyleBody(string line) => $"<!-- @section: claims -->\n{line}\n";

    private static Dictionary<string, string> Style(string line) =>
        new() { ["prompts/pr-deck/style.md"] = StyleBody(line) };

    private static ReviewBundle Bundle(string kind, string name, string sha, Dictionary<string, string> files) =>
        new(kind, name, ReviewHost.GitHub, name, "", sha, true, null, files, []);

    private static ReviewDeckInputs Inputs() => new("GitHub", "acme/widgets", 7, "Retry overrides", new string('a', 40), new string('b', 40),
        null, null, null, "", [], null, null, [], null, null, null);
}
