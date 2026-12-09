using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #181: the final prompt view's pure parts. A reviewer's stored call request (the api transport's Messages API body, #171, #173) is
/// read into its parts (system, shared prefix, group tail, user message) with their cache breakpoints, and cut into sections that join to the
/// request's text byte for byte, each labelled with its source: the team bundle's anchored patch of the brief, the repo's check and reviewer
/// instructions, the built-in brief, the run's values and the generated diff, each with its file and commit. A change on a locked section is
/// refused by the guard, an append applies; and the diff of two sets of final prompts names the section a layer changed.
/// </summary>
[Category("Unit")]
public class ReviewFinalPromptTests
{
    private const string Team = "team acme/payments@0123456789ab";
    private const string RepoLabel = "repo@eeeeeeeeeeee";
    private static readonly string TeamSha = "0123456789ab".PadRight(40, '0');
    private static readonly string BaseSha = new('e', 40);
    private const string TeamPatch = "---\npatches: reviewer-brief\n---\n@append do-not-flag\n- Team rule: generated code is not flagged.\n";

    private static ReviewCheck RepoCheck() => ReviewCheckParser.Parse("""
        ---
        id: REPO-0001
        title: Money is rounded once
        severity: major
        flags: []
        status: active
        requiresHuman: false
        triggers: {}
        ---
        # @model: Prompt
        Round money in one place only.
        """, ".antiphon/review/checks/correctness/REPO-0001.md", "correctness").Check!;

    /// <summary>The run's effective configuration (#178) as the packs step resolves it: the team's brief patch, the instance and repo instructions, the repo's check.</summary>
    private static (ReviewEffectiveConfigDto View, ReviewPromptPatchSet Patches, ReviewerInstructions Instructions) View(string teamPatch = TeamPatch)
    {
        var team = new ReviewBundle(ReviewLayerKinds.Team, "acme/payments", ReviewHost.GitHub, "acme/payments-review", "", TeamSha, true, null,
            new Dictionary<string, string> { ["prompts/brief.patch.md"] = teamPatch }, []);
        var patches = ReviewPromptPatchSet.From([team], (ReviewLayerSettings?)null);
        var brief = new ReviewPromptResolution(ReviewPromptTargets.ReviewerBrief, patches);
        brief.Add(ReviewPromptAnchors.BuiltIn, DelegationReviewAgentRunner.CanonicalBrief());
        foreach (var patch in patches.For(ReviewPromptTargets.ReviewerBrief))
            brief.Apply(patch);
        var briefDocument = brief.Documents[0].Doc;
        var instructions = ReviewReviewerInstructions.Compose([("instance", "Instance rule: name the lock you hold."), ("repo", "Repo rule: no TODOs in src/.")]);
        var check = RepoCheck();
        var view = new ReviewEffectiveConfigDto
        {
            Mode = ReviewEffectiveConfig.RunMode, Host = ReviewHost.GitHub, Repo = "acme/widgets", BaseSha = BaseSha,
            Layers =
            [
                new("system", "system"), new("instance", "instance"),
                new(Team, "team") { Repo = "acme/payments-review", Path = "", Sha = TeamSha, Link = $"https://github.com/acme/payments-review/commit/{TeamSha}" },
                new(RepoLabel, "repo") { Repo = "acme/widgets", Path = ".antiphon/review", Sha = BaseSha, Link = $"https://github.com/acme/widgets/commit/{BaseSha}" },
            ],
            Hashes = new ReviewEffectiveHashes("h", new Dictionary<string, string>()),
            Checks =
            [
                new ReviewEffectiveCheck(check.Id, check.Title, check.Category, "major", "active", false, null, RepoLabel, "added", check.Source)
                {
                    File = $"acme/widgets:{check.Source}", Link = ReviewEffectiveConfig.FileLink(ReviewHost.GitHub, "acme/widgets", BaseSha, check.Source),
                },
            ],
            Prompts =
            [
                ReviewEffectiveConfig.Prompt(ReviewPromptTargets.ReviewerBrief, "Reviewer brief", briefDocument.Render(), ReviewPromptSegment.Of(briefDocument),
                    brief.Entry(), []),
                ReviewEffectiveConfig.Prompt(ReviewPromptTargets.Reviewer, "Reviewer instructions", instructions.Section,
                    instructions.Segments.Select(s => s.Layer == "repo" ? s with { Layer = RepoLabel } : s).ToList(), null, []),
            ],
            Workflow = new ReviewEffectiveWorkflow("pr-review", "h", null, [], [], []),
            Models = new ReviewEffectiveModels([], [], [], []),
            Policy = new ReviewEffectiveConfigPolicy("h", "default", false, new JsonObject(), [], [], []),
            PromptInputs = new ReviewFinalPromptInputs([check], instructions, patches, [team], ReviewGuardSet.From(null, [team]),
                new CodeHostBinding(new ScriptedCodeHost(), new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets")), BaseSha, RepoLabel),
        };
        return (view, patches, instructions);
    }

    /// <summary>A reviewer's request as the packs and review steps build it: the pack (PR text and diff, the group's checks, the instructions) with its spans.</summary>
    private static ReviewAgentRequest Request(ReviewPromptPatchSet patches, ReviewerInstructions instructions)
    {
        var check = RepoCheck();
        var prefix = "# Pull request\nTitle: Round the money in one place\n\n## Diff\n+total = Math.Round(total, 2);\n\n";
        var title = prefix.IndexOf("Round the money", StringComparison.Ordinal);
        var diff = prefix.IndexOf("+total", StringComparison.Ordinal);
        var group = new ReviewGroup("correctness", [check.Id], false, ReviewGrouping.DeepTier, 100);
        var suffix = ReviewSelectionSteps.Suffix(group, new Dictionary<string, ReviewCheck> { [check.Id] = check });
        var pack = prefix + suffix + instructions.Section;
        List<ReviewPromptSpan> spans =
        [
            new("pr-title", title, "Round the money in one place".Length),
            new("diff", diff, "+total = Math.Round(total, 2);\n".Length),
            new("checks", prefix.Length, suffix.Length),
            new("policy", prefix.Length + suffix.Length, instructions.Section.Length),
        ];
        var (applied, _) = ReviewSelectionSteps.AppliedBriefPatches(patches);
        return new ReviewAgentRequest(Guid.NewGuid(), 1, 1, group.Key, pack, "abcdef0123456789", group.CheckIds, "acme/widgets", 7, new string('b', 40), 1,
            PackSpans: spans, BriefPatches: applied);
    }

    private static (string Body, IReadOnlyList<ReviewFinalPromptPart> Parts, string Sent) Rendered(ReviewEffectiveConfigDto view, ReviewAgentRequest request)
    {
        var prompt = ApiReviewAgentRunner.Prompt(request, new ReviewAgentSettings(), tools: false);
        var body = ReviewApiHttpModel.AnthropicBody(new ReviewApiRequest(new ReviewApiEndpoint("review-api", "anthropic-messages", null, "claude-test", null),
            prompt.System, prompt.Segments, [], [])).ToJsonString();
        var parsed = ReviewFinalPrompts.Parse(body);
        var parts = ReviewFinalPrompts.Parts(parsed.System, parsed.SystemPath, ReviewFinalPrompts.SystemLabel(parsed.System),
            parsed.User.Select(u => (u.Text, u.Breakpoint, (string?)u.Path)).ToList(), ReviewFinalPrompts.ReviewerSources(view, request, request.AssignedChecks),
            CliReviewAgentRunner.PromptSpans(request, prompt.Text, prompt.PackStart), parsed.Turns);
        return (body, parts, prompt.Text);
    }

    [Test]
    public void A_reviewer_call_request_is_shown_section_by_section_with_each_source_and_joins_to_the_stored_request_byte_for_byte()
    {
        var (view, patches, instructions) = View();
        var request = Request(patches, instructions);
        var (body, parts, sent) = Rendered(view, request);

        // The parts as the call carried them, with the #173 cache breakpoints on the shared prefix and the group's checks.
        parts.Select(p => (p.Part, p.CacheBreakpoint)).ShouldBe([("system", false), ("shared-prefix", true), ("group-tail", true), ("user-message", false)]);
        parts[0].RequestPath.ShouldBe("system[0].text");
        // GitHub #162 follow-up: the shared prefix rides as the second system block.
        parts[1].RequestPath.ShouldBe("system[1].text");
        parts[2].RequestPath.ShouldBe("messages[0].content[0].text");
        // Byte for byte: each part is the request's text at its place, its sections join to it, and the user parts are the prompt sent.
        ReviewFinalPrompts.Matches(body, parts).ShouldBeTrue();
        foreach (var part in parts)
        {
            string.Concat(part.Sections.Select(s => s.Text)).ShouldBe(part.Text);
            ReviewFinalPrompts.At(body, part.RequestPath).ShouldBe(part.Text);
            part.Tokens.ShouldBe(ReviewFinalPrompts.Tokens(part.Text));
        }

        string.Concat(parts.Skip(1).Select(p => p.Text)).ShouldBe(sent);
        parts[0].Text.ShouldBe(ApiReviewAgentRunner.SystemPrompt);

        // Each section with its source, layer, file and commit.
        var sections = parts.SelectMany(p => p.Sections).ToList();
        var task = sections.Single(s => s.Anchor == ReviewBriefAnchors.Task);
        (task.Kind, task.Target).ShouldBe((ReviewFinalPromptKinds.TemplateVariable, ReviewPromptTargets.ReviewerBrief));
        task.Text.ShouldContain($"run {request.RunId:D}");
        var patched = sections.Single(s => s.Anchor == ReviewBriefAnchors.DoNotFlag);
        (patched.Kind, patched.SetBy, patched.Layer, patched.Commit).ShouldBe((ReviewFinalPromptKinds.Patch, Team, "built-in", TeamSha));
        patched.Text.ShouldContain("- Team rule: generated code is not flagged.");
        (patched.File, patched.Link).ShouldBe(("acme/payments-review:prompts/brief.patch.md", $"https://github.com/acme/payments-review/blob/{TeamSha}/prompts/brief.patch.md"));
        patched.CommitLink.ShouldBe($"https://github.com/acme/payments-review/commit/{TeamSha}");
        sections.Single(s => s.Anchor == ReviewBriefAnchors.ReadOnly).Kind.ShouldBe(ReviewFinalPromptKinds.BuiltIn);
        sections.Single(s => s.Anchor == ReviewBriefAnchors.AnswerFormat).Guard.ShouldNotBeNull().ShouldContain("answer-format");

        var check = sections.Single(s => s.Target == "check:REPO-0001");
        (check.Kind, check.SetBy, check.File, check.Commit).ShouldBe(("repo", RepoLabel, "acme/widgets:.antiphon/review/checks/correctness/REPO-0001.md", BaseSha));
        check.Text.ShouldContain("Round money in one place only.");
        var repoRule = sections.Single(s => s.Target == ReviewPromptTargets.Reviewer && s.Kind == "repo");
        repoRule.Text.ShouldContain("Repo rule: no TODOs in src/.");
        repoRule.Link.ShouldBe($"https://github.com/acme/widgets/blob/{BaseSha}/.antiphon/review/prompts/reviewer.md");
        sections.Single(s => s.Target == ReviewPromptTargets.Reviewer && s.Kind == "instance").Text.ShouldContain("Instance rule");
        (sections.Single(s => s.Source == "diff").Kind, sections.Single(s => s.Source == "pr-title").Kind)
            .ShouldBe((ReviewFinalPromptKinds.Generated, ReviewFinalPromptKinds.Generated));
        sections.Last().Source.ShouldStartWith("reviewer group footer");
        sections.Last().Kind.ShouldBe(ReviewFinalPromptKinds.TemplateVariable);

        // The pack's shared diff is in the cached prefix, the group's check in its tail, the instructions after it.
        parts.Single(p => p.Part == ReviewFinalPromptParts.SharedPrefix).Sections.ShouldContain(s => s.Source == "diff");
        parts.Single(p => p.Part == ReviewFinalPromptParts.GroupTail).Sections.ShouldContain(s => s.Target == "check:REPO-0001");
        parts.Single(p => p.Part == ReviewFinalPromptParts.UserMessage).Sections.ShouldContain(s => s.Target == ReviewPromptTargets.Reviewer);
    }

    [Test]
    public void A_cli_request_and_plain_text_read_as_one_user_message()
    {
        var cli = new JsonObject { ["transport"] = "cli", ["cliVersion"] = "2.1", ["systemInit"] = null, ["systemPrompt"] = null, ["prompt"] = "Review this." }
            .ToJsonString();
        var parsed = ReviewFinalPrompts.Parse(cli);
        (parsed.Dialect, parsed.System, parsed.User.Single().Text, parsed.User.Single().Path).ShouldBe(("cli", null, "Review this.", "prompt"));
        ReviewFinalPrompts.At(cli, "prompt").ShouldBe("Review this.");
        // GitHub #162 follow-up: a shared prefix appended to the CLI's system prompt is the prompt's first part, ahead of stdin.
        var split = new JsonObject { ["transport"] = "cli", ["prompt"] = "## Checks\n", ["appendSystemPrompt"] = "Brief and shared pack.\n" }.ToJsonString();
        var parts = ReviewFinalPrompts.Parse(split).User;
        parts.Select(p => (p.Text, p.Breakpoint, p.Path)).ShouldBe([("Brief and shared pack.\n", true, "appendSystemPrompt"), ("## Checks\n", false, "prompt")]);
        ReviewFinalPrompts.At(split, "appendSystemPrompt").ShouldBe("Brief and shared pack.\n");
        var plain = ReviewFinalPrompts.Parse("@abf 1 decision-request/1.0\n=== end\n");
        (plain.Dialect, plain.User.Single().Path).ShouldBe(("text", ""));
    }

    /// <summary>
    /// GitHub #181 follow-up: a categorise-style decision (a state with backticks, a plus and an apostrophe; built-in, instance-worded and
    /// repo-worded categorise questions; a check's selector), and the labels the view gives it: the state rendered from the repo's
    /// categorise template, the instance's and the repo's categorise policy, the check's layer.
    /// </summary>
    private static (DecisionRequest Request, ReviewDecisionLabels Labels) Decision(ReviewEffectiveConfigDto view)
    {
        const string state = "Title: Use `Math.Round` + don't round twice\n\nDescription:\nline two\n";
        DecisionQuestion Q(string name) => ReviewCategorisation.Questions.Single(q => q.Name == name);
        var request = new DecisionRequest(state,
        [
            Q("change_kind"), Q("reach"), Q("persistent_data") with { Instructions = "Instance: does it touch stored data?" },
            Q("exposure") with { Instructions = "Repo: is it user facing?" },
            DecisionQuestion.Noul(ReviewSelectionSteps.AppliesName("REPO-0001"), "Does the change round money?"),
        ]);
        var instance = new ReviewCategoriseSettings
        {
            Questions = { ["persistent_data"] = new ReviewCategoriseQuestionSettings { Instructions = "Instance: does it touch stored data?" } },
        };
        var render = ReviewWalk.ToJson(new ReviewTemplateRender("categorise", "h", "repo", state, new Dictionary<string, int>(), []));
        return (request, ReviewFinalPrompts.DecisionLabels(view, "categorise", render, instance));
    }

    [Test]
    public void A_system_one_decision_body_is_decoded_field_by_field_and_labelled_by_its_state_template_and_each_question_source()
    {
        var (view, _, _) = View();
        var (request, labels) = Decision(view);
        var body = JevSystemOneClient.BuildBody(request, "jev-model").ToJsonString();
        body.ShouldContain("\\u0060Math.Round\\u0060 \\u002B don\\u0027t", customMessage: "the raw body escapes them, as the reviewer saw");

        var parsed = ReviewFinalPrompts.Parse(body);
        parsed.Dialect.ShouldBe("system-one");
        var parts = ReviewFinalPrompts.DecisionParts(parsed.Fields!, labels);

        // Readable fields: the state and each question's instructions and criteria, decoded, each exactly its field in the body.
        parts.Select(p => (p.Part, p.Name)).ShouldBe([
            ("state", null), ("question", "change_kind"), ("criteria", "change_kind"), ("question", "reach"), ("criteria", "reach"),
            ("question", "persistent_data"), ("question", "exposure"), ("criteria", "exposure"), ("question", "applies_repo_0001"),
        ]);
        parts[0].Text.ShouldBe(request.State);
        parts[0].RequestPath.ShouldBe("/state");
        parts.Single(p => p.Part == "criteria" && p.Name == "change_kind").Text.ShouldStartWith("- \"feature\"\n- \"bugfix\"\n");
        parts.Single(p => p.Part == "criteria" && p.Name == "reach").Text.ShouldStartWith("1. One place\n2. A few\n");
        ReviewFinalPrompts.Matches(body, parts).ShouldBeTrue();
        foreach (var part in parts)
        {
            ReviewFinalPrompts.At(body, part.RequestPath).ShouldBe(part.Text);
            part.Text.ShouldNotContain("\\u00");
            part.Sections.ShouldHaveSingleItem().Text.ShouldBe(part.Text);
        }

        // Each labelled with its source.
        var stateLabel = parts[0].Sections.Single();
        (stateLabel.Kind, stateLabel.SetBy, stateLabel.File).ShouldBe(("template-variable", RepoLabel, "acme/widgets:.antiphon/review/prompts/categorise.tpl"));
        stateLabel.Source.ShouldStartWith("categorise state template (repo)");
        Label(parts, "question", "change_kind").Kind.ShouldBe("built-in");
        Label(parts, "criteria", "reach").Source.ShouldBe("categorise question reach (score: allowed values)");
        Label(parts, "question", "persistent_data").Kind.ShouldBe("instance");
        var repoWorded = Label(parts, "question", "exposure");
        (repoWorded.Kind, repoWorded.File, repoWorded.Commit).ShouldBe(("repo", "acme/widgets:.antiphon/review/categorise.json", BaseSha));
        var selector = Label(parts, "question", "applies_repo_0001");
        (selector.Kind, selector.Target, selector.SetBy).ShouldBe(("repo", "check:REPO-0001", RepoLabel));
        selector.File.ShouldBe("acme/widgets:.antiphon/review/checks/correctness/REPO-0001.md");

        static ReviewFinalPromptSection Label(IReadOnlyList<ReviewFinalPromptPart> parts, string part, string name) =>
            parts.Single(p => p.Part == part && p.Name == name).Sections.Single();
    }

    [Test]
    public void A_cli_decision_prompt_is_cut_into_its_header_state_questions_and_answer_format()
    {
        var (view, _, _) = View();
        var (request, labels) = Decision(view);
        var prompt = ClaudeCliDecisionModel.Prompt(request);
        var body = new JsonObject { ["transport"] = "cli", ["prompt"] = prompt }.ToJsonString();
        var parsed = ReviewFinalPrompts.Parse(body);
        var parts = ReviewFinalPrompts.LabelDecisionPrompt(ReviewFinalPrompts.Parts(null, null, ReviewFinalPrompts.SystemLabel(null),
            parsed.User.Select(u => (u.Text, u.Breakpoint, (string?)u.Path)).ToList(), [], [new ReviewPromptSpan("decision-context", 0, prompt.Length)]), labels);

        var part = parts.ShouldHaveSingleItem();
        ReviewFinalPrompts.Matches(body, parts).ShouldBeTrue();
        string.Concat(part.Sections.Select(s => s.Text)).ShouldBe(prompt);
        part.Sections[0].Kind.ShouldBe("built-in");
        var state = part.Sections.Single(s => s.Kind == "template-variable");
        state.Text.ShouldBe(request.State.TrimEnd());
        state.Source.ShouldStartWith("categorise state template (repo)");
        var questions = part.Sections.Where(s => s.Source.EndsWith("(question)", StringComparison.Ordinal)).ToList();
        questions.Select(s => s.Text[..s.Text.IndexOf('\n')]).ShouldBe([
            "1. name: change_kind", "2. name: reach", "3. name: persistent_data", "4. name: exposure", "5. name: applies_repo_0001",
        ]);
        questions.Select(s => s.Kind).ShouldBe(["built-in", "built-in", "instance", "repo", "repo"]);
        questions[^1].Target.ShouldBe("check:REPO-0001");
        part.Sections[^1].Text.ShouldStartWith("\n# Answer\n");
        part.Sections[^1].Kind.ShouldBe("built-in");
    }

    [Test]
    public void A_change_on_a_locked_section_is_refused_by_its_guard_and_an_append_applies()
    {
        var replace = CompletionReviewPromptChangeAgent.Parse(
            """{"layer":"repo","why":"a rule of this repo","ops":[{"op":"replace","anchor":"answer-format","text":"Answer in JSON."}],"summary":"json"}""");
        (replace.Layer, replace.Ops.Single().Op, replace.Problem).ShouldBe(("repo", "replace", null));
        var append = CompletionReviewPromptChangeAgent.Parse(
            "Here: {\"layer\":\"repo\",\"why\":\"repo\",\"ops\":[{\"op\":\"append\",\"anchor\":\"do-not-flag\",\"text\":\"- Test-only secrets in fixtures are not flagged.\"}],\"summary\":\"fixtures\"}");
        CompletionReviewPromptChangeAgent.Parse("not json").Problem.ShouldNotBeNull();

        foreach (var (proposal, refused) in new[] { (replace, true), (append, false) })
        {
            var text = ReviewPromptChangeService.PatchText(ReviewPromptTargets.ReviewerBrief, proposal);
            var patch = ReviewPromptPatchFile.Parse(text, RepoLabel, 1, "prompts/request-1.patch.md");
            patch.Problem.ShouldBeNull(text);
            var set = new ReviewPromptPatchSet([patch], ReviewPromptPatchSet.BuiltInLocks, new Dictionary<string, IReadOnlyDictionary<string, string>>());
            var brief = new ReviewPromptResolution(ReviewPromptTargets.ReviewerBrief, set);
            brief.Add(ReviewPromptAnchors.BuiltIn, DelegationReviewAgentRunner.CanonicalBrief());
            brief.Apply(patch);
            var record = brief.Records.Single();
            if (refused)
            {
                record.Outcome.ShouldBe(ReviewPromptPatchRecord.Refused);
                (record.Guard!, record.GuardLayer).ShouldBe(("lockAnchors answer-format (built in)", ReviewPromptAnchors.BuiltIn));
            }
            else
            {
                record.Outcome.ShouldBe(ReviewPromptPatchRecord.Applied);
                brief.Documents[0].Doc.Render().ShouldContain("- Test-only secrets in fixtures are not flagged.");
            }
        }
    }

    [Test]
    public void The_diff_of_two_final_prompts_names_the_section_a_layer_changed_and_leaves_generated_text_out()
    {
        var (view, patches, instructions) = View();
        var (nextView, nextPatches, _) = View("---\npatches: reviewer-brief\n---\n@append do-not-flag\n- Team rule: nothing generated is flagged.\n");
        var request = Request(patches, instructions);
        var nextRequest = Request(nextPatches, instructions) with
        {
            Pack = Request(nextPatches, instructions).Pack.Replace("Math.Round(total, 2)", "Math.Round(total, 3)"),
        };
        ReviewFinalPromptsDto Dto(string mode, ReviewEffectiveConfigDto v, ReviewAgentRequest r) => new()
        {
            Mode = mode, Host = ReviewHost.GitHub, Repo = "acme/widgets", Layers = v.Layers,
            Prompts = [new ReviewFinalPrompt("reviewer/correctness", "reviewer", mode, Rendered(v, r).Parts)],
        };

        var diff = ReviewFinalPrompts.Diff(Dto("run", view, request), Dto("preview", nextView, nextRequest));
        diff.Same.ShouldBeFalse();
        var change = diff.Changes.ShouldHaveSingleItem();
        (change.Prompt, change.Key, change.Change, change.LeftSetBy, change.RightSetBy)
            .ShouldBe(("reviewer/correctness", "reviewer-brief#do-not-flag", "changed", Team, Team));
        var text = diff.Texts.ShouldHaveSingleItem();
        text.Diff.ShouldContain("+- Team rule: nothing generated is flagged.");
        text.Diff.ShouldNotContain("Math.Round");
        ReviewFinalPrompts.Diff(Dto("run", view, request), Dto("run", view, request)).Same.ShouldBeTrue();
    }
}
