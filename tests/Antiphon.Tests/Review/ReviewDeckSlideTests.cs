using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Integration")]
public sealed class ReviewDeckSlideTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Slide_responses_use_the_effective_budget_even_when_the_deck_predates_it(bool changedBudget)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var policy = new ReviewDeckPolicySettings { DiffChars = changedBudget ? null : 1500 };
        await using var services = Services(schema.ConnectionString, policy, new ScriptedCompletions());
        await using var scope = services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var run = await SeedAsync(scope.ServiceProvider);
        var opened = await service.OpenAsync(run, default);
        var id = opened.Deck.Id;
        opened.PendingSlides.ShouldContain(1);
        opened.Deck.Stale.ShouldBeFalse();

        policy.DiffChars = 1500;
        var list = await service.ListAsync(run, default);
        list.PromptVersion.ShouldNotBe(ReviewDeckKinds.PromptVersionOf("reviewer"));
        list.Decks.Single().Stale.ShouldBe(changedBudget);
        (await service.GetAsync(run, id, default)).Deck.Stale.ShouldBe(changedBudget);
        var written = await service.OpenSlideAsync(run, id, 1, default);
        var cached = await service.OpenSlideAsync(run, id, 1, default);
        var regenerated = await service.RegenerateSlideAsync(run, id, 1, default);

        (written.Cached, written.ModelCalls, cached.Cached, cached.ModelCalls).ShouldBe((false, 1, true, 0));
        regenerated.Version.Version.ShouldBe(2);
        (written.Deck.Deck.Stale, cached.Deck.Deck.Stale, regenerated.Deck.Deck.Stale)
            .ShouldBe((changedBudget, changedBudget, changedBudget));
    }

    [Test]
    public async Task Part_stored_deck_keeps_coverage_in_the_API_and_slide_content_in_both_model_requests()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var policy = new ReviewDeckPolicySettings { DiffChars = 1500 };
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, policy, model, large: true);
        await using var scope = services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var run = await SeedAsync(scope.ServiceProvider);
        var id = (await service.OpenAsync(run, default)).Deck.Id;

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.ReviewDecks.AsNoTracking().SingleAsync(d => d.Id == id);
        (row.StoredInParts, row.StoryJson).ShouldBe((true, ""));
        var outline = (await service.GetAsync(run, id, default)).Story;
        var coverage = outline.GetProperty("diffCoverage");
        coverage.GetRawText().Length.ShouldBeGreaterThan(12_000);
        coverage[0].GetProperty("state").GetString().ShouldBe("headers");

        // The short budget now fits the first file. The written slide needs its own coverage override.
        policy.DiffChars = 6000;
        await service.OpenSlideAsync(run, id, 1, default);
        await service.RegenerateSlideAsync(run, id, 1, default);
        var saved = (await service.GetAsync(run, id, default)).Story;
        saved.GetProperty("diffCoverage").GetRawText().ShouldBe(coverage.GetRawText());
        saved.GetProperty("slides")[0].GetProperty("diffCoverage")[0].GetProperty("state").GetString().ShouldBe("full");

        var contexts = model.Requests.SelectMany(r => r.Inputs).Where(i => i.Name == "deck.story").Select(i => i.Body).ToArray();
        contexts.Length.ShouldBe(2);
        contexts[0].ShouldContain("Outline for invoices");
        contexts[1].ShouldContain("Round only after summing");
        foreach (var context in contexts)
        {
            context.ShouldContain("Test plan");
            context.ShouldNotContain("diffCoverage");
        }
    }

    private static ServiceProvider Services(string connection, ReviewDeckPolicySettings policy, ScriptedCompletions model, bool large = false)
    {
        var host = new ScriptedCodeHost();
        var files = new List<CodeHostChangedFile> { new("Invoice.cs", CodeHostFileStatus.Modified, 1, 0) };
        var diff = "diff --git a/Invoice.cs b/Invoice.cs\n--- a/Invoice.cs\n+++ b/Invoice.cs\n@@ -0,0 +1 @@\n+"
            + new string('x', 800) + "\n";
        if (large)
        {
            files.Add(new("Large.cs", CodeHostFileStatus.Added, 1, 0));
            diff += "diff --git a/Large.cs b/Large.cs\n--- /dev/null\n+++ b/Large.cs\n@@ -0,0 +1 @@\n+"
                + new string('y', ReviewDeckStore.PartThresholdChars) + "\n";
            files.AddRange(Enumerable.Range(0, 320).Select(i => new CodeHostChangedFile($"img/logo{i}.png", CodeHostFileStatus.Modified, 0, 0)));
        }
        host.Open(7, "Invoices", "dana", "base", "head", files, diff);
        model.Prompted = (request, options, _) => Task.FromResult<CompletionResult?>(new CompletionResult(
            request.Instructions.Contains(ReviewDeckBuilder.OutlineRequestMarker, StringComparison.Ordinal)
                ? """{"headline":"Outline for invoices"}"""
                : """{"summary":{"headline":"Updated totals","why":"Round only after summing","risk":{"level":"low","reason":"local"}}}""",
            new DecisionUsage(20, 10), 0.001m, "actual", new DecisionServedBy(options.ProviderId, "Http", ScriptedCompletions.Model)));

        return new ServiceCollection().AddLogging()
            .AddScoped(_ => new AppDbContext(TestDbFixture.CreateDbContextOptions(connection)))
            .AddScoped<IReviewStore, ReviewStore>()
            .AddScoped<IReviewWalkStore, ReviewWalkStore>()
            .AddScoped<IUnitOfWork, EfUnitOfWork>()
            .AddScoped<IReviewDeckStore, ReviewDeckStore>()
            .AddScoped<IReviewUserPreferenceStore, ReviewUserPreferenceStore>()
            .AddScoped<ReviewDeckService>()
            .AddScoped<ReviewReadScope>()
            .AddSingleton(new ReviewViewer("dana", null, []))
            .AddSingleton(ReviewFileClassifier.Default)
            .AddSingleton(TimeProvider.System)
            .AddSingleton<ReviewWorkflowService>()
            .AddSingleton(Options.Create(new ReviewPolicySettings { Deck = policy }))
            .AddSingleton<ICodeHost>(host)
            .Configure<ReviewCodeHostSettings>(s => s.ApplyDefaults())
            .AddSingleton<CodeHostRouter>()
            .AddSingleton<ICompletionModel>(model)
            .Configure<ReviewCompletionSettings>(s =>
            {
                s.Providers["deck"] = new() { Dialect = "scripted", Model = ScriptedCompletions.Model };
                s.Chains[ReviewCompletionSettings.DefaultChain] = [new() { Provider = "deck" }];
            })
            .AddSingleton<CompletionChain>()
            .BuildServiceProvider();
    }

    private static async Task<Guid> SeedAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        ReviewNodeExecution Decision(string id, int sequence, object output) => new()
        {
            Id = Guid.NewGuid(), NodeId = id, Kind = ReviewNodeKind.Decision, Iteration = 1, Sequence = sequence,
            Status = ReviewNodeStatus.Succeeded, StartedAt = now, CompletedAt = now, OutputJson = ReviewWalk.ToJson(output),
        };

        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Status = ReviewRunStatus.Closed, Stage = ReviewStage.Publish, WorkflowName = "pr-review",
            WorkflowHash = "h", StartedAt = now, UpdatedAt = now,
            Subject = new ReviewSubject
            {
                Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 7, Title = "Invoices", AuthorLogin = "dana",
                OpenedByLogin = "dana", BaseRef = "main", HeadRef = "fix", BaseSha = "base", HeadSha = "head", CreatedAt = now,
            },
            Iterations = [new() { Id = Guid.NewGuid(), Iteration = 1, Round = 1, BaseSha = "base", HeadSha = "head", StartedAt = now }],
            Nodes =
            [
                Decision("categorise", 1, new CategorisationOutcome("bugfix", 1, 1, 1, 1, 1, 1, ["correctness"])),
                Decision("select", 2, new SelectOutput("fixture", [], [])),
            ],
        };
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return run.Id;
    }
}
