using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #119: Review:Sources watch mode, mode validation, the outputs a source declares (flagged on a move, shown as each
/// check's provenance), and the drafted conversion kept for the accept-or-reject gate.
/// </summary>
[Category("Unit")]
public class ReviewSourceConversionTests
{
    private const string Pin = "1111111111111111111111111111111111111111";
    private const string Tip = "2222222222222222222222222222222222222222";

    [Test]
    public void An_unknown_mode_is_refused_at_startup_naming_its_key()
    {
        var services = new ServiceCollection();
        services.AddOptions<ReviewSettings>().Configure(s => s.Sources =
        [
            new ReviewSourceSettings { Name = "ok", Repo = "acme/prompts", Sha = Pin, Ref = "main", Mode = "Watch" },
            new ReviewSourceSettings { Name = "typo", Repo = "acme/prompts", Sha = Pin, Mode = "wach" },
            new ReviewSourceSettings { Name = "unpinned", Repo = "acme/prompts", Ref = "main", Mode = "watch" },
        ]);
        services.AddSingleton<IValidateOptions<ReviewSettings>, ReviewSourceSettingsValidator>();
        using var provider = services.BuildServiceProvider();

        var failure = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<ReviewSettings>>().Value);

        failure.Failures.Count().ShouldBe(2);
        failure.Failures.ShouldContain(f => f.Contains("Review:Sources:1:Mode 'wach'") && f.Contains("checks, instructions, watch"));
        failure.Failures.ShouldContain(f => f.Contains("Review:Sources:2") && f.Contains("needs both"));
        new ReviewSourceSettingsValidator().Validate(null, new ReviewSettings
        {
            Sources = [new ReviewSourceSettings { Name = "a", Repo = "acme/prompts", Mode = "checks", Sha = Pin }],
            RepoReviewerInstructions = [new ReviewRepoInstructionsSettings { Name = "api", Repos = ["acme/api"], Path = "/etc/api.md" }],
        }).Succeeded.ShouldBeTrue();
        new ReviewSourceSettingsValidator().Validate(null, new ReviewSettings
        {
            RepoReviewerInstructions = [new ReviewRepoInstructionsSettings { Name = "api", Repos = ["acme/api"] }],
        }).FailureMessage.ShouldContain("Review:RepoReviewerInstructions:0 ('api') needs a Path");
    }

    [Test]
    public async Task A_watch_source_feeds_no_checks_and_no_instructions_into_a_review()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.FileContents[(Pin, "skills/review/checks/EXT-0001.md")] = "---\nid: EXT-0001\ntitle: t\nseverity: major\nstatus: active\n---\n# @model: Prompt\nx\n";
        host.FileContents[(Pin, "skills/review/SKILL.md")] = "Post the review as a PR comment.";
        using var provider = Services(host);
        var router = provider.GetRequiredService<CodeHostRouter>();
        var sources = new[]
        {
            new ReviewSourceSettings { Name = "skill", Repo = "acme/prompts", Path = "skills/review", Sha = Pin, Ref = "main", Mode = ReviewSources.WatchMode },
            new ReviewSourceSettings { Name = "prompt", Repo = "acme/prompts", Path = "skills/review/SKILL.md", Sha = Pin, Ref = "main", Mode = "watch" },
        };
        var problems = new List<string>();

        var checks = await ReviewSources.LoadChecksAsync(router, sources, problems, (r, _) => r.Check, CancellationToken.None);
        var instructions = await ReviewSources.LoadInstructionsAsync(router, sources, problems, CancellationToken.None);

        checks.ShouldBeEmpty();
        instructions.ShouldBeEmpty();
        problems.ShouldBeEmpty();
    }

    [Test]
    public async Task A_move_flags_exactly_the_outputs_the_moved_source_declares()
    {
        var host = new ScriptedCodeHost();
        host.RefComparisons[("acme/skill", Pin, "main")] = new CodeHostComparison(Pin, Tip, Pin, 1, 0, [new("SKILL.md", CodeHostFileStatus.Modified, 2, 0)]);
        host.RefComparisons[("acme/guide", Pin, "main")] = new CodeHostComparison(Pin, Pin, Pin, 0, 0, []);
        host.RangeDiffs[("acme/skill", Pin, Tip)] = "diff --git a/SKILL.md b/SKILL.md\n--- a/SKILL.md\n+++ b/SKILL.md\n@@ -1 +1,2 @@\n x\n+Flag unbounded retries.\n";
        using var provider = Services(host);
        var settings = new ReviewSettings
        {
            Sources =
            [
                new ReviewSourceSettings
                {
                    Name = "skill", Repo = "acme/skill", Sha = Pin, Ref = "main", Mode = "watch",
                    Outputs = new ReviewSourceOutputs { Checks = ["ACME-0001", "ACME-0002"], Instructions = ["review/reviewer.md"] },
                },
                new ReviewSourceSettings
                {
                    Name = "guide", Repo = "acme/guide", Sha = Pin, Ref = "main", Mode = "watch",
                    Outputs = new ReviewSourceOutputs { Checks = ["ACME-0003"] },
                },
            ],
        };
        var watcher = new ReviewSourceWatcher(provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), TimeProvider.System,
            NullLogger<ReviewSourceWatcher>.Instance);

        var status = (await watcher.CheckAsync(CancellationToken.None)).ToDictionary(s => s.Name);

        status["skill"].State.ShouldBe("moved");
        status["skill"].Flagged.ShouldNotBeNull().Checks.ShouldBe(["ACME-0001", "ACME-0002"]);
        status["skill"].Flagged!.Instructions.ShouldBe(["review/reviewer.md"]);
        status["skill"].Detail.ShouldNotBeNull().ShouldContain("check:ACME-0001, check:ACME-0002, instructions:review/reviewer.md");
        status["guide"].State.ShouldBe("current");
        status["guide"].Flagged.ShouldNotBeNull().IsEmpty.ShouldBeTrue();
        status["guide"].Outputs.ShouldNotBeNull().Checks.ShouldBe(["ACME-0003"]);
    }

    [Test]
    public void Each_declared_check_shows_its_source_and_pin_and_a_move_is_marked_on_exactly_those()
    {
        var sources = new[]
        {
            new ReviewSourceSettings { Name = "skill", Repo = "acme/skill", Sha = Pin, Ref = "main", Mode = "watch", Outputs = new() { Checks = ["acme-0001"] } },
            new ReviewSourceSettings { Name = "guide", Repo = "acme/guide", Sha = Pin, Ref = "main", Mode = "watch", Outputs = new() { Checks = ["ACME-0002"] } },
        };
        var checks = new[] { Check("ACME-0001"), Check("ACME-0002"), Check("ACME-0003") };
        var now = DateTime.UtcNow;
        ReviewSourceStatusDto Status(string name, string state) => new(name, "r", null, "watch", Pin, "main", state, Tip, 1, [], null, null, now);

        var marked = ReviewCheckCatalogue.WithProvenance(checks, sources, new Dictionary<string, string> { ["guide"] = Tip },
            [Status("skill", "moved"), Status("guide", "current")]).ToDictionary(c => c.Id);

        marked["ACME-0001"].DerivedFrom.ShouldBe("skill@111111111111; upstream moved to 222222222222");
        marked["ACME-0002"].DerivedFrom.ShouldBe("guide@222222222222");
        marked["ACME-0003"].DerivedFrom.ShouldBeNull();
    }

    [Test]
    public void An_accept_records_the_agent_draft_as_proposed_or_edited_and_a_person_draft_as_manual()
    {
        var proposed = new ReviewSourceDraftDto(Tip, "## ACME-0001\nnew text", "chain", "m", 0m, DateTime.UtcNow);

        ReviewSourcePins.AcceptedDraft(null, proposed).ShouldBe(("## ACME-0001\nnew text", ReviewSourcePins.DraftProposed));
        ReviewSourcePins.AcceptedDraft("## ACME-0001\nnew text\n", proposed).Origin.ShouldBe(ReviewSourcePins.DraftProposed);
        ReviewSourcePins.AcceptedDraft("## ACME-0001\nfixed", proposed).ShouldBe(("## ACME-0001\nfixed", ReviewSourcePins.DraftEdited));
        ReviewSourcePins.AcceptedDraft("mine", null).ShouldBe(("mine", ReviewSourcePins.DraftManual));
        ReviewSourcePins.AcceptedDraft(null, null).ShouldBe(((string?)null, (string?)null));
    }

    [Test]
    public async Task With_a_draft_chain_the_watcher_drafts_a_moved_source_once_per_upstream_commit_and_shows_it()
    {
        var host = new ScriptedCodeHost();
        host.RefComparisons[("acme/skill", Pin, "main")] = new CodeHostComparison(Pin, Tip, Pin, 1, 0, [new("SKILL.md", CodeHostFileStatus.Modified, 2, 0)]);
        host.RangeDiffs[("acme/skill", Pin, Tip)] = "diff --git a/SKILL.md b/SKILL.md\n--- a/SKILL.md\n+++ b/SKILL.md\n@@ -1 +1,2 @@\n x\n+Flag unbounded retries.\n";
        var model = new DraftModel();
        using var provider = Services(host, model);
        var settings = new ReviewSettings
        {
            SourceDraftChain = "drafts",
            Sources =
            [
                new ReviewSourceSettings
                {
                    Name = "skill", Repo = "acme/skill", Sha = Pin, Ref = "main", Mode = "watch",
                    Outputs = new ReviewSourceOutputs { Checks = ["ACME-0001"] },
                },
            ],
        };
        var watcher = new ReviewSourceWatcher(provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), TimeProvider.System,
            NullLogger<ReviewSourceWatcher>.Instance);

        await watcher.CheckAsync(CancellationToken.None);
        (await watcher.DraftMovedAsync(CancellationToken.None)).ShouldBe(1);
        await watcher.CheckAsync(CancellationToken.None);
        (await watcher.DraftMovedAsync(CancellationToken.None)).ShouldBe(0, "one draft per upstream commit");

        var draft = watcher.Status.Single().Draft.ShouldNotBeNull();
        (draft.UpstreamSha, draft.Text, draft.Chain).ShouldBe((Tip, "## ACME-0001\nDrafted.", "drafts"));
        var request = model.Requests.ShouldHaveSingleItem();
        request.Instructions.ShouldContain("process text");
        request.Inputs.Single(i => i.Name == "upstream-diff").Body.ShouldContain("+Flag unbounded retries.");
        request.Inputs.Single(i => i.Name == "converted-checks").Body.ShouldContain("ACME-0001");
    }

    [Test]
    public async Task A_draft_records_confidence_and_a_rationale_per_declared_output()
    {
        var model = new DraftModel("""
            {"confidence":0.91,"outputs":[{"kind":"check","name":"ACME-0001",
            "rationale":"upstream now flags unbounded retries","confidence":0.91,"unchanged":false,
            "text":"---\nid: ACME-0001\ntitle: Bounded retries\nseverity: major\nstatus: shadow\n---\n# @model: Prompt\nReport unbounded retries.\n"}],"dropped":[]}
            """);
        using var provider = Services(new ScriptedCodeHost(), model);
        var source = new ReviewSourceSettings { Name = "skill", Outputs = new ReviewSourceOutputs { Checks = ["ACME-0001"] } };
        var status = new ReviewSourceStatusDto("skill", "acme/skill", null, "watch", Pin, "main", "moved", Tip, 1,
            ["SKILL.md"], new string('a', 30_000), null, DateTime.UtcNow);
        var draft = await ReviewSourceDrafts.DraftAsync(provider.GetRequiredService<CompletionChain>(), "drafts", source,
            status, new ReviewSettings(), TimeProvider.System, CancellationToken.None);

        draft.Confidence.ShouldBe(0.91);
        draft.Outputs.ShouldNotBeNull().Single().Rationale.ShouldBe("upstream now flags unbounded retries");
        const string marker = "\n[diff truncated]";
        var input = model.Requests.Single().Inputs.Single(i => i.Name == "upstream-diff").Body;
        input.Length.ShouldBe(ReviewSourceWatcher.MaxDiffChars + marker.Length);
        input.ShouldEndWith(marker);
        draft.Gate.ShouldBe("human");
        draft.Conflicts.ShouldNotBeNull().ShouldNotBeEmpty();
    }

    private static ReviewCheck Check(string id) =>
        new(id, $"Check {id}", "correctness", ReviewSeverity.Minor, [], "active", false, ReviewCheckTriggers.None, [], [], "", $"instance:correctness/{id}.md");

    private static ServiceProvider Services(ScriptedCodeHost host, DraftModel? model = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<ICodeHost>(host)
            .AddSingleton(Options.Create(new ReviewCodeHostSettings
            {
                Hosts = new(StringComparer.OrdinalIgnoreCase) { [ReviewCodeHostSettings.DefaultGitHubHostId] = new ReviewCodeHost() },
            }))
            .AddScoped<CodeHostRouter>();
        if (model is not null)
        {
            var completions = new ReviewCompletionSettings();
            completions.Providers["draft-model"] = new ReviewCompletionProvider { Dialect = "draft", Model = "draft-1" };
            completions.Chains["drafts"] = [new ReviewDecisionChainEntry { Provider = "draft-model" }];
            services.AddSingleton<ICompletionModel>(model).AddSingleton(Options.Create(completions))
                .AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>)).AddScoped<CompletionChain>();
        }

        return services.BuildServiceProvider();
    }

    private sealed class DraftModel(string text = "## ACME-0001\nDrafted.") : ICompletionModel
    {
        public List<CompletionRequest> Requests { get; } = [];

        public bool Serves(string dialect) => dialect == "draft";

        public Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(new CompletionResult(text, new DecisionUsage(10, 5), 0.01m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", "draft-1")));
        }
    }
}
