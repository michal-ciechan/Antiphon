using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Integration")]
public sealed class ReviewDeckSlideTests
{
    [Test]
    public async Task Rewriting_questions_cannot_certify_inferred_risk_from_an_obsolete_writer()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new() { PerSlide = false }, model);
        Guid run, deck;
        int questions;
        const string oldReason = "Categorise's highest blast-radius score is 5 of 5.";
        await using (var scope = services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            run = await SeedAsync(sp, (row, _) => row.Nodes = [Selection(1, 1, Check("currency", "Currency rule"))]);
            deck = (await sp.GetRequiredService<ReviewDeckService>().GenerateAsync(run, new(null), default)).Id;
            var db = sp.GetRequiredService<AppDbContext>();
            var stored = await db.ReviewDecks.SingleAsync(d => d.Id == deck);
            var story = JsonSerializer.Deserialize<DeckStory>(stored.StoryJson, ReviewWalk.Json)!;
            questions = story.Slides.ToList().FindIndex(s => s.Kicker == "Questions") + 1;
            questions.ShouldBeGreaterThan(1);
            var slides = story.Slides.ToList();
            slides[0] = slides[0] with
            {
                Columns = slides[0].Columns.Select(c => c.Select(b => b is DeckSummaryBlock summary
                    ? summary with { Risk = new("high", new(oldReason, "inferred")) } : b).ToList()).ToList(),
            };
            // 76b19366 hashed {"revision":2,"findings":[]} and could carry old code risk as inferred.
            stored.StoryJson = ReviewWalk.ToJson(story with
            {
                Slides = slides, FindingEvidence = "639464D113A608A5FF1472CB4E742699980F94DFE546E99C02B2F93F78F14E06",
            });
            await db.SaveChangesAsync();
        }

        await using var fresh = services.CreateAsyncScope();
        var decks = fresh.ServiceProvider.GetRequiredService<ReviewDeckService>();
        (await decks.ListAsync(run, default)).CurrentDeckId.ShouldBeNull();
        var rewritten = await decks.RegenerateSlideAsync(run, deck, questions, default);
        rewritten.Deck.Deck.Stale.ShouldBeTrue();
        rewritten.Deck.Story.TryGetProperty("findingEvidence", out _).ShouldBeFalse();
        (await decks.ListAsync(run, default)).CurrentDeckId.ShouldBeNull();
        foreach (var json in new[] { (await decks.GetAsync(run, deck, default)).Story.GetRawText(),
                     (await decks.DownloadAsync(run, deck, default)).Html })
        {
            json.ShouldContain("Review evidence unverified");
            json.ShouldNotContain("highest blast-radius score is 5");
        }
        var replacement = await decks.OpenAsync(run, default);
        (replacement.Cached, replacement.ModelCalls).ShouldBe((false, 1));
        replacement.Deck.Id.ShouldNotBe(deck);
        var current = (await decks.GetAsync(run, replacement.Deck.Id, default)).Story.GetRawText();
        current.ShouldContain("highest blast-radius score is 1");
        current.ShouldContain("\"level\":\"low\"");
        (await decks.OpenAsync(run, default)).Cached.ShouldBeTrue();
        model.Requests.Count.ShouldBe(3);
    }

    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Linked_deck_counts_a_renamed_pull_request_once_before_generation(bool includeSecond)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        var host = (ScriptedCodeHost)services.GetRequiredService<ICodeHost>();
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.com"), 1001);
        host.RepositoryIdentity = _ => identity;
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var decks = sp.GetRequiredService<ReviewDeckService>();
        await SeedAsync(sp, (row, _) => row.Subject.ProviderRepositoryKey = identity.Key);
        var owner = await SeedAsync(sp, (row, _) =>
        {
            row.StartedAt = row.StartedAt.AddMinutes(1);
            row.Subject.Repo = "acme/renamed";
            row.Subject.ProviderRepositoryKey = identity.Key;
        });
        var request = new ReviewDeckMultiRequest("linked", ["acme/widgets#7"]);
        var db = sp.GetRequiredService<AppDbContext>();
        if (!includeSecond)
        {
            (await Should.ThrowAsync<BadRequestException>(() => decks.MultiAsync(owner, request, default))).StatusCode.ShouldBe(400);
            model.Requests.ShouldBeEmpty();
            (await db.ReviewDecks.AnyAsync()).ShouldBeFalse();
            return;
        }

        host.Open(8, "Checkout", "dana", "base", "head", [], "");
        var second = await SeedAsync(sp, (row, _) =>
        {
            row.Subject.PrNumber = 8;
            row.Subject.Repo = "acme/renamed";
            row.Subject.ProviderRepositoryKey = identity.Key;
        });
        var opened = await decks.MultiAsync(owner, request with { Prs = ["acme/widgets#7", "#8"] }, default);
        (opened.Cached, opened.ModelCalls).ShouldBe((false, 1));
        Guid?[] expected = [owner, second];
        opened.Deck.Members!.Select(m => m.RunId).ShouldBe(expected);
        var prs = model.Requests.Single().Inputs.Single(i => i.Name == "deck.prs").Body.Split('\n');
        prs.Length.ShouldBe(2);
        prs[0].ShouldStartWith("p1 acme/renamed#7 ");
        prs[1].ShouldStartWith("p2 acme/renamed#8 ");
        (await db.ReviewDeckMembers.OrderBy(m => m.Ordinal).Select(m => m.RunId).ToListAsync()).ShouldBe(expected);
        foreach (var member in new[] { owner, second })
        {
            var list = await decks.ListAsync(member, default);
            list.Kinds!.Single(k => k.Kind == "linked").CurrentDeckId.ShouldBe(opened.Deck.Id);
            list.Decks.Single().Members!.Select(m => m.RunId).ShouldBe(expected);
        }
        var cached = await decks.MultiAsync(owner, new("linked", ["#8"]), default);
        (cached.Cached, cached.ModelCalls, cached.Deck.Id).ShouldBe((true, 0, opened.Deck.Id));
        cached.Deck.Members!.Select(m => m.RunId).ShouldBe(expected);
        model.Requests.Count.ShouldBe(1);
    }

    [Test, NotInParallel]
    public async Task Linked_deck_refuses_a_reused_name_even_when_only_one_repository_reviewed_the_requested_number()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        var host = (ScriptedCodeHost)services.GetRequiredService<ICodeHost>();
        host.Open(9, "Checkout", "dana", "base", "head", [], "");
        var library = new CodeHostRepositoryIdentity(new Uri("https://github.com"), 1001);
        var checkout = new CodeHostRepositoryIdentity(new Uri("https://github.com"), 3003);
        host.RepositoryIdentity = target => target.PrNumber == 9 ? checkout : library;
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var owner = await SeedAsync(sp, (row, _) =>
        {
            row.Subject.PrNumber = 9;
            row.Subject.ProviderRepositoryKey = checkout.Key;
        });
        await SeedAsync(sp, (row, _) =>
        {
            row.Subject.Repo = "org/lib";
            row.Subject.ProviderRepositoryKey = library.Key;
        });
        await SeedAsync(sp, (row, _) =>
        {
            row.Subject.Repo = "Org/Lib";
            row.Subject.PrNumber = 8;
            row.Subject.ProviderRepositoryKey = "https://github.com/|2002";
        });
        var decks = sp.GetRequiredService<ReviewDeckService>();
        var error = await Should.ThrowAsync<BadRequestException>(() => decks.MultiAsync(owner, new("linked", ["org/lib#7"]), default));
        error.StatusCode.ShouldBe(400);
        model.Requests.ShouldBeEmpty();
        (await sp.GetRequiredService<AppDbContext>().ReviewDecks.AnyAsync()).ShouldBeFalse();
    }

    [Test, NotInParallel]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Listing_and_opening_agree_on_repository_identity_at_the_same_head(bool sameRepository)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        var host = (ScriptedCodeHost)services.GetRequiredService<ICodeHost>();
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.com"), 1001);
        host.RepositoryIdentity = _ => identity;
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var decks = sp.GetRequiredService<ReviewDeckService>();
        var first = await SeedAsync(sp, (row, _) => row.Subject.ProviderRepositoryKey = identity.Key);
        var original = await decks.OpenAsync(first, default);
        if (!sameRepository)
            identity = new CodeHostRepositoryIdentity(new Uri("https://github.com"), 2002);
        var second = await SeedAsync(sp, (row, _) =>
        {
            row.StartedAt = row.StartedAt.AddMinutes(1);
            row.Subject.ProviderRepositoryKey = identity.Key;
            if (sameRepository)
                row.Subject.Repo = "Acme/WIDGETS";
        });

        var listed = await decks.ListAsync(second, default);
        listed.CurrentDeckId.ShouldBe(sameRepository ? original.Deck.Id : (Guid?)null);
        var opened = await decks.OpenAsync(second, default);
        (opened.Cached, opened.ModelCalls).ShouldBe((sameRepository, sameRepository ? 0 : 1));
        if (sameRepository)
            opened.Deck.Id.ShouldBe(original.Deck.Id);
        else
            opened.Deck.Id.ShouldNotBe(original.Deck.Id);
        (await decks.ListAsync(second, default)).CurrentDeckId.ShouldBe(opened.Deck.Id);
        model.Requests.Count.ShouldBe(sameRepository ? 1 : 2);
    }

    [Test, NotInParallel]
    [Arguments("owner")]
    [Arguments("member")]
    [Arguments("legacy")]
    [Arguments("rename")]
    [Arguments("evaluation")]
    [Arguments("pin")]
    [Arguments("other-repository")]
    [Arguments("other-host")]
    public async Task Linked_decks_follow_only_live_reviews_of_the_same_repository(string scenario)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        var host = (ScriptedCodeHost)services.GetRequiredService<ICodeHost>();
        host.Open(8, "Checkout", "dana", "base", "head", [], "");
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.com"), 1001);
        host.RepositoryIdentity = _ => identity;
        var key = scenario == "legacy" ? null : identity.Key;
        var replaces = scenario is "owner" or "member" or "legacy" or "rename";
        var request = new ReviewDeckMultiRequest("linked", [scenario == "member" ? "#7" : "#8"]);
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var decks = sp.GetRequiredService<ReviewDeckService>();
        var other = await SeedAsync(sp, (row, _) =>
        {
            row.Subject.PrNumber = 8;
            row.Subject.ProviderRepositoryKey = key;
        });
        var live = await SeedAsync(sp, (row, _) => row.Subject.ProviderRepositoryKey = key);
        var owner = scenario == "member" ? other : live;
        var original = await decks.MultiAsync(owner, request, default);
        original.Deck.Members!.Single(m => m.PrNumber == 7).RunId.ShouldBe(live);
        var newer = await SeedAsync(sp, (row, _) =>
        {
            row.StartedAt = row.StartedAt.AddMinutes(1);
            row.Subject.ProviderRepositoryKey = scenario == "other-repository" ? "https://github.com/|2002" : key;
            if (scenario == "other-host")
                row.Subject.Host = ReviewHost.Local;
            if (replaces)
                row.Subject.Repo = scenario == "rename" ? "acme/renamed" : "Acme/Widgets";
            if (scenario is "evaluation" or "pin")
            {
                row.DryRun = true;
                if (scenario == "evaluation")
                    row.EvalId = "0123456789ab";
                row.Subject.HeadSha = row.Iterations.Single().HeadSha = "earlier";
                if (scenario == "pin")
                    row.Nodes = [Output(1, 1, "intake", ReviewNodeKind.Code,
                        new ReviewIntake.IntakeOutput(null, Pin: new("base", "earlier", "head")))];
            }
        });

        var after = await decks.ListAsync(owner, default);
        after.Decks.Single(d => d.Id == original.Deck.Id).Stale.ShouldBe(replaces);
        (await decks.GetAsync(owner, original.Deck.Id, default)).Deck.Stale.ShouldBe(replaces);
        if (replaces && owner == live)
            (await Should.ThrowAsync<ConflictException>(() => decks.MultiAsync(owner, request, default))).Code
                .ShouldBe("review_deck_stale_owner");
        var currentOwner = replaces && owner == live ? newer : owner;
        // After a rename, #8 also needs a review captured under the current name.
        var currentOther = other;
        if (scenario == "rename")
        {
            (await Should.ThrowAsync<BadRequestException>(() =>
                decks.MultiAsync(currentOwner, new("linked", ["acme/widgets#8"]), default))).StatusCode.ShouldBe(400);
            model.Requests.Count.ShouldBe(1);
            currentOther = await SeedAsync(sp, (row, _) =>
            {
                row.Subject.PrNumber = 8;
                row.Subject.Repo = "acme/renamed";
                row.Subject.ProviderRepositoryKey = key;
            });
        }
        var current = await decks.MultiAsync(currentOwner, request, default);
        current.Cached.ShouldBe(!replaces);
        current.Deck.RunId.ShouldBe(currentOwner);
        current.Deck.Members!.Single(m => m.PrNumber == 7).RunId.ShouldBe(replaces ? newer : live);
        current.Deck.Members!.Single(m => m.PrNumber == 8).RunId.ShouldBe(currentOther);
        current.Deck.Members!.ShouldAllBe(m => m.CurrentHeadSha == "head");
        foreach (var id in new[] { currentOwner, currentOther, other, live }.Distinct())
            (await decks.ListAsync(id, default)).Kinds!.Single(k => k.Kind == "linked").CurrentDeckId.ShouldBe(current.Deck.Id);
        (await decks.MultiAsync(currentOwner, request, default)).Cached.ShouldBeTrue();
        model.Requests.Count.ShouldBe(replaces ? 2 : 1);
    }

    [Test, NotInParallel]
    [Arguments("title")]
    [Arguments("additional")]
    [Arguments("risk")]
    [Arguments("all")]
    [Arguments("same")]
    public async Task Same_head_recheck_reuses_only_matching_decisions_before_publish(string change)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new() { PerSlide = false }, model);
        ((ScriptedCodeHost)services.GetRequiredService<ICodeHost>()).Open(8, "Checkout", "dana", "base", "head", [], "");
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var service = sp.GetRequiredService<ReviewDeckService>();
        var anchor = await SeedAsync(sp, (row, _) => row.Subject.PrNumber = 8);
        var run = await SeedAsync(sp, (row, db) =>
        {
            Pin(row, db, services.GetRequiredService<ReviewWorkflowService>().Default);
            row.Nodes = [Selection(1, 2, Check("rounding", "Original rounding"))];
        });
        var request = new ReviewDeckMultiRequest("linked", ["#7"]);
        var old = await service.OpenAsync(run, default);
        var linked = await service.MultiAsync(anchor, request, default);
        (await service.GetAsync(run, old.Deck.Id, default)).Story.GetRawText().ShouldContain("Original rounding");
        var title = change is "title" or "all" ? "Revised rounding" : "Original rounding";
        var reach = change is "risk" or "all" ? 5 : 1;
        var extra = change is "additional" or "all";
        var db = sp.GetRequiredService<AppDbContext>();
        db.ReviewIterations.Add(new() { Id = Guid.NewGuid(), RunId = run, Iteration = 2, Round = 1, Trigger = "recheck",
            BaseSha = "base", HeadSha = "head", StartedAt = DateTime.UtcNow });
        var category = Output(2, 3, "categorise", ReviewNodeKind.Decision,
            new CategorisationOutcome("bugfix", reach, 1, 1, 1, 1, 1, ["correctness"]));
        var selected = Selection(2, 4, Check("rounding", title), Check("currency", "Currency rule", extra));
        category.RunId = selected.RunId = run;
        db.ReviewNodeExecutions.AddRange(category, selected);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var same = change == "same";
        var listing = await service.ListAsync(run, default);
        listing.CurrentDeckId.ShouldBe(same ? old.Deck.Id : (Guid?)null);
        listing.Kinds!.Single(k => k.Kind == "linked").CurrentDeckId.ShouldBe(same ? linked.Deck.Id : (Guid?)null);
        (await service.GetAsync(run, old.Deck.Id, default)).Deck.Stale.ShouldBe(!same);
        var opened = await service.OpenAsync(run, default);
        var refreshed = await service.MultiAsync(anchor, request, default);
        (opened.Cached, refreshed.Cached).ShouldBe((same, same));
        opened.Deck.Iteration.ShouldBe(same ? 1 : 2);
        var story = (await service.GetAsync(run, opened.Deck.Id, default)).Story.GetRawText();
        story.ShouldContain($"highest blast-radius score is {reach}");
        var group = (await service.GetAsync(anchor, refreshed.Deck.Id, default)).Story.GetRawText();
        group.ShouldContain(reach == 5 ? "highest code risk (high)" : "highest code risk (low)");
        foreach (var content in new[] { story, group })
        {
            content.ShouldContain(title);
            if (title == "Revised rounding")
                content.ShouldNotContain("Original rounding");
            content.Contains("Currency rule").ShouldBe(extra);
        }
        (await service.OpenAsync(run, default)).Cached.ShouldBeTrue();
        (await service.MultiAsync(anchor, request, default)).Cached.ShouldBeTrue();
        model.Requests.Count.ShouldBe(same ? 2 : 4);
    }

    [Test]
    public async Task Posted_preview_and_summary_share_the_last_categorisation_when_the_current_route_skips_it()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var services = Services(schema.ConnectionString, new() { CommentCard = true }, new ScriptedCompletions());
        services.GetRequiredService<IOptions<ReviewSettings>>().Value.PublicBaseUrl = "https://antiphon.test";
        var graph = SelectOnSimpleChange(services.GetRequiredService<ReviewWorkflowService>().Default);
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var run = await SeedAsync(sp, (row, db) =>
        {
            Pin(row, db, graph);
            StartSecondRound(row);
            row.Status = ReviewRunStatus.Running;
            row.Nodes =
            [
                Output(1, 1, "categorise", ReviewNodeKind.Decision, new CategorisationOutcome("feature", 5, 1, 1, 1, 1, 1, ["billing"])),
                SimpleChange(2, 2),
                Selection(2, 3, Check("rounding", "Rounding rule")),
                Output(2, 4, "collate", ReviewNodeKind.Join, new CollateOutput([Candidate("A", "Subtotal rounding")], [], [])),
                Output(2, 5, "verify", ReviewNodeKind.Completion, new VerifyOutput(["A"], [], true)),
            ];
        });
        await PublishAsync(sp, run, graph);
        var comment = ((ScriptedCodeHost)services.GetRequiredService<ICodeHost>()).Pr(7).Reviews.Single().Body;
        var service = sp.GetRequiredService<ReviewDeckService>();
        var card = await service.GenerateAsync(run, new(null, Kind: "summary"), default);
        var story = (await service.GetAsync(run, card.Id, default)).Story.Deserialize<DeckStory>(ReviewWalk.Json)!;
        var risk = story.Slides.SelectMany(s => s.Columns).SelectMany(c => c).OfType<DeckSummaryBlock>().Single().Risk;
        risk.Level.ShouldBe("high");
        risk.Reason.Text.ShouldBe("Categorise's highest blast-radius score is 5 of 5. The worst verified finding is major.");
        comment.ShouldContain($"kind=summary>): {risk.Level} risk. {risk.Reason.Text}");
    }

    [Test]
    [Arguments("regenerate")]
    [Arguments("first-write")]
    [Arguments("same-slide")]
    [Arguments("changed-evidence")]
    public async Task In_flight_regeneration_merges_independent_writes_and_refuses_stale_results(string concurrent)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model, large: concurrent == "regenerate");
        await using var first = services.CreateAsyncScope();
        await using var second = services.CreateAsyncScope();
        var slow = first.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var fast = second.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var run = await SeedAsync(first.ServiceProvider, (row, db) =>
        {
            row.Nodes = [Selection(1, 1, Check("currency", "Currency rule")),
                Output(1, 2, "publish", ReviewNodeKind.Code, VerifiedPublication("F1"))];
            db.ReviewFindings.Add(OpenFinding(row, Candidate("A", "Subtotal issue")));
        });
        var outline = await slow.OpenAsync(run, default);
        var deck = outline.Deck.Id;
        var original = (await slow.GetAsync(run, deck, default)).Story.Deserialize<DeckStory>(ReviewWalk.Json)!;
        var questions = original.Slides.ToList().FindIndex(s => s.Kicker == "Questions") + 1;
        outline.PendingSlides.ShouldContain(1);
        outline.PendingSlides.ShouldContain(questions);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = model.Prompted!;
        model.Prompted = async (request, options, ct) =>
        {
            if (entered.TrySetResult())
                await release.Task.WaitAsync(ct);
            return await answer(request, options, ct);
        };

        var delayed = slow.RegenerateSlideAsync(run, deck, 1, default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (concurrent == "changed-evidence")
            {
                var db = second.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.ReviewFindings.SingleAsync(f => f.RunId == run)).Status = ReviewFindingStatus.Dismissed;
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }
            if (concurrent == "first-write")
                await fast.OpenSlideAsync(run, deck, questions, default);
            else
                await fast.RegenerateSlideAsync(run, deck, concurrent == "same-slide" ? 1 : questions, default);
        }
        finally
        {
            release.TrySetResult();
        }

        var conflict = concurrent is "same-slide" or "changed-evidence";
        if (conflict)
            (await Should.ThrowAsync<ConflictException>(() => delayed)).Code.ShouldBe("review_deck_slide_conflict");
        else
            (await delayed).Version.Version.ShouldBe(2);
        await using var fresh = services.CreateAsyncScope();
        var decks = fresh.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var saved = await decks.GetAsync(run, deck, default);
        var story = saved.Story.Deserialize<DeckStory>(ReviewWalk.Json)!;
        var completed = new[] { 1, questions }.Where(i => i == 1 ? concurrent != "changed-evidence" : concurrent != "same-slide").ToList();
        (story.Pending ?? []).Select(i => i + 1).ShouldBe(outline.PendingSlides.Except(completed));
        foreach (var slide in completed)
        {
            var versions = saved.SlideVersions!.Where(v => v.Slide == slide - 1).Select(v => v.Version).ToList();
            versions.ShouldBe(slide == questions && concurrent == "first-write" ? Array.Empty<int>() : new[] { 1, 2 });
        }
        saved.Deck.RegenerationCostUsd.ShouldBe(concurrent == "regenerate" ? 0.002m : 0.001m);
        var calls = concurrent == "first-write" ? 2 : 1;
        (saved.Deck.CostUsd, saved.Deck.InputTokens, saved.Deck.OutputTokens).ShouldBe((calls * 0.001m, calls * 20L, calls * 10L));
        saved.Deck.Stale.ShouldBeFalse();
        if (concurrent == "changed-evidence")
            saved.Story.GetRawText().ShouldNotContain("Subtotal issue");
        else
            saved.Story.GetProperty("slides")[0].GetRawText().ShouldContain("Updated totals");
        (await decks.OpenAsync(run, default)).Deck.Id.ShouldBe(deck);
        model.Requests.Count.ShouldBe(3);
    }

    [Test]
    public async Task Deck_calls_use_the_union_of_selected_checks_and_last_available_categorisation()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        await using var scope = services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var pr = ((ScriptedCodeHost)services.GetRequiredService<ICodeHost>()).Pr(7);
        pr.Description = "Older clients ignore this value. Manual check on staging.";
        pr.Signals = new([new("build-linux", "completed", "failure")], []);
        var run = await SeedAsync(scope.ServiceProvider, (row, db) =>
        {
            StartSecondRound(row);
            Pin(row, db, SelectOnSimpleChange(services.GetRequiredService<ReviewWorkflowService>().Default));
            row.Nodes =
            [
                Output(1, 1, "categorise", ReviewNodeKind.Decision, new CategorisationOutcome("billing", 4, 1, 1, 1, 1, 1, ["api"])),
                Selection(1, 2, Check("old", "Legacy reader"), Check("both", "Old title")),
                SimpleChange(2, 3),
                Selection(2, 4, Check("current", "Current reader"), Check("both", "Latest title"),
                    Check("old", "Rejected this time", false), Check("rejected", "Never selected", false)),
            ];
        });

        var opened = await service.OpenAsync(run, default);
        await service.OpenSlideAsync(run, opened.Deck.Id, 1, default);
        await service.RegenerateSlideAsync(run, opened.Deck.Id, 1, default);
        var calls = model.Requests.ToArray();
        calls.Length.ShouldBe(3);
        calls[0].Inputs.Single(i => i.Name == "deck.categorise").Body.ShouldContain("billing");
        foreach (var call in calls)
        {
            var parts = call.Inputs.ToDictionary(i => i.Name, i => i.Body);
            parts["deck.checks"].Split('\n').Order().ShouldBe(["both [Major] Latest title", "current [Major] Current reader", "old [Major] Legacy reader"]);
            parts["deck.seeded-questions"].ShouldContain("Legacy reader");
            parts["deck.body"].ShouldBe(pr.Description);
            parts["deck.check-runs"].ShouldContain("build-linux: failure");
            parts["deck.tests"].ShouldContain("manual documented: Manual check on staging.");
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Open_findings_survive_later_rounds_and_current_candidates_respect_publish_and_verify(bool published)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        await using var scope = services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var run = await SeedAsync(scope.ServiceProvider, (row, db) =>
        {
            StartSecondRound(row);
            var current = new FindingCandidate("C1", "billing", "current", ReviewSeverity.Major, 0.9, "Invoice.cs", 1, null, true,
                "round", "New rounding issue", "detail", null, [], null);
            row.Nodes =
            [
                Selection(1, 1, Check("legacy", "Answered by older finding")),
                Output(1, 2, "earlier-publish", ReviewNodeKind.Code, new PublishOutput(["F1", "F2", "F3", "F6"], [], [], null, null)
                {
                    VerifiedByFinding = new Dictionary<string, bool> { ["F1"] = true, ["F2"] = true, ["F3"] = true, ["F6"] = false },
                }),
                Selection(2, 2, Check("folded", "Answered by merged finding")),
                Output(2, 3, "collate", ReviewNodeKind.Join, new CollateOutput([current,
                    current with { Cid = "C2", Title = "Disproved" }, current with { Cid = "C3", Title = "Already resolved", Anchor = "resolved" }], [], [])),
                Output(2, 4, "verify", ReviewNodeKind.Completion, new VerifyOutput(published ? ["C1", "C3"] : ["C1"], [], true)
                {
                    Candidates = [current with { AlsoChecks = ["folded"] }, current with { Cid = "C3", Title = "Already resolved", Anchor = "resolved" }],
                }),
            ];
            db.ReviewFindings.AddRange(
                Finding("F1", 1, "legacy", "Earlier risk", "legacy", ReviewFindingStatus.WillFix),
                Finding("F2", 1, "other", "Still disputed", "other", ReviewFindingStatus.Disputed),
                Finding("F3", 1, "fixed", "Earlier fixed", "fixed", ReviewFindingStatus.Fixed),
                Finding("F6", 1, "unverified", "Earlier pass-through", "pass", ReviewFindingStatus.Open));
            if (published)
            {
                row.Nodes.Add(Output(2, 5, "publish", ReviewNodeKind.Code, VerifiedPublication("F4", "F5") with
                {
                    AlsoChecksByFinding = new Dictionary<string, IReadOnlyList<string>> { ["F4"] = ["folded"], ["F5"] = [] },
                }));
                db.ReviewFindings.AddRange(
                    Finding("F4", 2, "current", current.Title, "round", ReviewFindingStatus.Open),
                    Finding("F5", 2, "current", "Already resolved", "resolved", ReviewFindingStatus.Dismissed));
            }

            ReviewFinding Finding(string key, int round, string check, string title, string anchor, ReviewFindingStatus status) => new()
            {
                Id = Guid.NewGuid(), RunId = row.Id, Key = key, RoundRaised = round, CheckId = check, Title = title,
                FilePath = "Invoice.cs", LineStart = 1, Anchor = anchor, Confidence = 0.9, Severity = ReviewSeverity.Major,
                Status = status, CreatedAt = row.StartedAt, UpdatedAt = row.StartedAt,
            };
        });

        var opened = await service.OpenAsync(run, default);
        var seeds = model.Requests.Single().Inputs.Single(i => i.Name == "deck.seeded-questions").Body;
        seeds.ShouldContain("Earlier risk at Invoice.cs:1");
        seeds.ShouldContain("Still disputed");
        seeds.ShouldContain("New rounding issue");
        seeds.Split('\n').Length.ShouldBe(3);
        seeds.ShouldNotContain("Answered by");
        seeds.ShouldNotContain("Already resolved");
        seeds.ShouldNotContain("Earlier fixed");
        seeds.ShouldNotContain("Earlier pass-through");
        seeds.ShouldNotContain("Disproved");
        (await service.GetAsync(run, opened.Deck.Id, default)).Story.GetProperty("pr").GetRawText().ShouldContain("3 verified findings");
    }

    [Test]
    [Arguments(ReviewNodeStatus.Failed)]
    [Arguments(ReviewNodeStatus.FailedContinued)]
    [Arguments(ReviewNodeStatus.Succeeded)]
    public async Task Partial_verification_keeps_only_the_scored_survivor(ReviewNodeStatus status)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        await using var scope = services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var run = await SeedAsync(scope.ServiceProvider, (row, _) =>
        {
            var dropped = Candidate("C1", "Disproved") with { Severity = ReviewSeverity.Blocker };
            var unanswered = Candidate("C2", "No facts score");
            var kept = Candidate("C3", "Confirmed issue");
            var verify = Output(1, 2, "verify", ReviewNodeKind.Completion, new VerifyOutput(["C2", "C3"],
                [new(dropped.Group, dropped.Check, dropped.File, dropped.Anchor, "disproved by the verifier")], false)
            {
                Assessments = new Dictionary<string, ReviewVerification>
                {
                    ["C1"] = new(0.01, 0.8, null, null), ["C2"] = new(null, 0.9, null, null), ["C3"] = new(0.98, 0.9, null, null),
                },
                Decisions = [new(dropped.File, 1, dropped.Title, "dropped"), new(unanswered.File, 1, unanswered.Title, "unverified"),
                    new(kept.File, 1, kept.Title, "kept")],
            });
            verify.Status = status;
            row.Nodes = [Output(1, 1, "collate", ReviewNodeKind.Join, new CollateOutput([dropped, unanswered, kept], [], [])), verify];
        });

        var opened = await service.OpenAsync(run, default);
        var seeds = model.Requests.Single().Inputs.Single(i => i.Name == "deck.seeded-questions").Body;
        seeds.ShouldNotContain("Disproved");
        seeds.ShouldNotContain("No facts score");
        seeds.ShouldBe("q1 [major, finding] Confirmed issue at Invoice.cs:1");
        var story = (await service.GetAsync(run, opened.Deck.Id, default)).Story;
        story.GetProperty("pr").GetRawText().ShouldContain("1 verified findings");
        story.GetProperty("slides")[0].GetRawText().ShouldContain("worst verified finding is major");
    }

    private static async Task<Guid> PublishAsync(IServiceProvider sp, Guid id, WorkflowDefinition graph)
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.Include(r => r.Subject).Include(r => r.Iterations).Include(r => r.Nodes).SingleAsync(r => r.Id == id);
        var walk = new ReviewWalk(sp, sp.GetRequiredService<IReviewWalkStore>(), sp.GetRequiredService<IUnitOfWork>(),
            run, run.Iterations.MaxBy(i => i.Iteration)!, graph, TimeProvider.System);
        var publish = graph.Node("publish")!;
        var execution = walk.NewExecution(publish.Id, publish.Kind);
        execution.Status = ReviewNodeStatus.Running;
        await db.SaveChangesAsync();
        var result = await ReviewReviewSteps.PublishAsync(walk, publish, execution, default);
        result.Kind.ShouldBe(NodeResultKind.Succeeded, result.Summary);
        result = await ReviewDeckSteps.AfterPublishAsync(walk, publish, execution, result, default);
        execution.OutputJson = ReviewWalk.ToJson(result.Output!);
        execution.Status = ReviewNodeStatus.Succeeded;
        await db.SaveChangesAsync();
        return execution.Id;
    }

    [Test]
    public async Task Partial_publication_preserves_verdicts_through_rebuild_and_slide_regeneration()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new() { Generation = "auto" }, model);
        Guid id, execution;
        await using (var scope = services.CreateAsyncScope())
        {
            var graph = services.GetRequiredService<ReviewWorkflowService>().Default;
            var rounding = Candidate("A", "Rounding at subtotal");
            var currency = Candidate("B", "Untested conversion") with { Check = "currency", Severity = ReviewSeverity.Blocker };
            var regex = Candidate("C", "Matching pattern") with { Group = ReviewRegexChecks.Group, Check = "pattern", Severity = ReviewSeverity.Minor };
            id = await SeedAsync(scope.ServiceProvider, (row, db) =>
            {
                Pin(row, db, graph);
                row.Nodes =
                [
                    Selection(1, 1, Check("rounding", "Rounding rule"), Check("currency", "Currency rule")),
                    Output(1, 2, "collate", ReviewNodeKind.Join, new CollateOutput([rounding, currency, regex], [], [])),
                    Output(1, 3, "verify", ReviewNodeKind.Completion, new VerifyOutput(["A", "B", "C"], [], false)
                    {
                        Assessments = new Dictionary<string, ReviewVerification>
                        {
                            ["A"] = new(0.98, 0.9, null, null), ["B"] = new(null, 0.9, null, null),
                        },
                        Decisions = [new(rounding.File, 1, rounding.Title, "kept"), new(currency.File, 1, currency.Title, "unverified")],
                    }),
                ];
            });
            execution = await PublishAsync(scope.ServiceProvider, id, graph);
        }

        await using var fresh = services.CreateAsyncScope();
        var context = fresh.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await context.ReviewFindings.AsNoTracking().Where(f => f.RunId == id).OrderBy(f => f.Key).ToListAsync();
        rows.Select(f => f.CheckId).ShouldBe(["rounding", "currency", "pattern"]);
        rows.ShouldAllBe(f => f.Status == ReviewFindingStatus.Open);
        var service = fresh.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var rebuilt = await service.GenerateAsync(id, new(null, Rebuild: true), default);
        var story = (await service.GetAsync(id, rebuilt.Id, default)).Story;
        var questions = story.GetProperty("slides").EnumerateArray().ToList().FindIndex(s => s.GetProperty("kicker").GetString() == "Questions");
        var rewritten = await service.RegenerateSlideAsync(id, rebuilt.Id, questions + 1, default);
        model.Requests.Count.ShouldBe(3);
        foreach (var call in model.Requests)
            call.Inputs.Single(i => i.Name == "deck.seeded-questions").Body.Split('\n').ShouldBe([
                "q1 [major, finding] Rounding at subtotal at Invoice.cs:1", "q2 [minor, finding] Matching pattern at Invoice.cs:1",
                "q3 [check, check] Currency rule"]);
        foreach (var deck in new[] { story, rewritten.Deck.Story })
        {
            deck.GetRawText().ShouldNotContain("Untested conversion");
            deck.GetProperty("pr").GetRawText().ShouldContain("2 verified findings");
            deck.GetProperty("slides")[0].GetRawText().ShouldContain("worst verified finding is major");
        }
        var output = await context.ReviewNodeExecutions.AsNoTracking().SingleAsync(n => n.Id == execution);
        using var json = JsonDocument.Parse(output.OutputJson!);
        var flags = json.RootElement.GetProperty("verifiedByFinding");
        rows.Select(f => flags.GetProperty(f.Key).GetBoolean()).ShouldBe([true, false, true]);
    }

    [Test]
    public async Task Refreshing_questions_respects_the_selected_checks_and_hidden_findings_chip()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new() { Questions = "checks", FindingsChip = false }, model);
        await using var scope = services.CreateAsyncScope();
        var run = await SeedAsync(scope.ServiceProvider, (row, db) =>
        {
            row.Nodes = [Selection(1, 1, Check("ROUNDING", "Already answered"), Check("currency", "Currency rule")),
                Output(1, 2, "publish", ReviewNodeKind.Code, VerifiedPublication("F1"))];
            db.ReviewFindings.Add(OpenFinding(row, Candidate("A", "Verified subtotal")));
        });
        var decks = scope.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var opened = await decks.OpenAsync(run, default);
        var outline = await decks.GetAsync(run, opened.Deck.Id, default);
        outline.Story.GetProperty("pr").GetRawText().ShouldNotContain("verified findings");
        var index = outline.Story.GetProperty("slides").EnumerateArray().ToList().FindIndex(s => s.GetProperty("kicker").GetString() == "Questions");
        var written = await decks.OpenSlideAsync(run, opened.Deck.Id, index + 1, default);
        var questions = written.Deck.Story.GetProperty("slides")[index].GetRawText();
        questions.ShouldContain("\"text\":\"Currency rule\",\"label\":\"check\"");
        questions.ShouldNotContain("Already answered");
        questions.ShouldNotContain("Verified subtotal");
        written.Deck.Story.GetProperty("pr").GetRawText().ShouldNotContain("verified findings");
        model.Requests.Last().Inputs.Single(i => i.Name == "deck.story").Body.ShouldNotContain("verified findings");
        (await decks.OpenAsync(run, default)).Cached.ShouldBeTrue();
        (await decks.ListAsync(run, default)).CurrentDeckId.ShouldBe(opened.Deck.Id);
    }

    [Test]
    public async Task A_current_verified_single_finding_deck_keeps_its_claim_on_read_and_download()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var services = Services(schema.ConnectionString, new(), new ScriptedCompletions());
        await using var scope = services.CreateAsyncScope();
        var run = await SeedAsync(scope.ServiceProvider, (row, db) =>
        {
            row.Nodes = [Output(1, 1, "publish", ReviewNodeKind.Code, VerifiedPublication("F1") with
            {
                VerificationByFinding = new Dictionary<string, ReviewVerification>
                {
                    ["F1"] = new(0.98, 0.9, "Subtotal differs after rounding.", "Incorrect total."),
                },
            })];
            db.ReviewFindings.Add(OpenFinding(row, Candidate("A", "Verified subtotal")));
        });
        var decks = scope.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var opened = await decks.OpenFindingAsync(run, "F1", default);
        var detail = await decks.GetAsync(run, opened.Deck.Id, default);
        detail.Deck.Stale.ShouldBeFalse();
        detail.Story.GetRawText().ShouldContain("Subtotal differs after rounding.");
        detail.Story.GetRawText().ShouldContain("worst verified finding is major");
        (await decks.DownloadAsync(run, opened.Deck.Id, default)).Html.ShouldContain("worst verified finding is major");
        (await decks.OpenFindingAsync(run, "F1", default)).Cached.ShouldBeTrue();

        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await context.ReviewFindings.SingleAsync(f => f.RunId == run)).Status = ReviewFindingStatus.Fixed;
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        (await decks.ListAsync(run, default)).Kinds!.Single(k => k.Kind == "finding").CurrentDeckId.ShouldBeNull();
        var history = await decks.GetAsync(run, opened.Deck.Id, default);
        history.Deck.Stale.ShouldBeTrue();
        history.Story.GetRawText().ShouldNotContain("worst verified finding");
        var replacement = await decks.OpenFindingAsync(run, "F1", default);
        replacement.Cached.ShouldBeFalse();
        var explanation = (await decks.GetAsync(run, replacement.Deck.Id, default)).Story.GetRawText();
        explanation.ShouldContain("Verified subtotal");
        explanation.ShouldNotContain("worst verified finding");
        explanation.ShouldNotContain("\"source\":\"finding\"");
    }

    [Test]
    public async Task Unstamped_history_is_readable_without_attesting_to_an_unverified_finding()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var services = Services(schema.ConnectionString, new(), new ScriptedCompletions());
        Guid run, deck;
        await using (var scope = services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            run = await SeedAsync(sp, (row, db) =>
            {
                row.Nodes = [Output(1, 1, "publish", ReviewNodeKind.Code, VerifiedPublication("F1"))];
                db.ReviewFindings.Add(OpenFinding(row, Candidate("A", "Unscored subtotal")));
            });
            var service = sp.GetRequiredService<ReviewDeckService>();
            deck = (await service.GenerateAsync(run, new(null, Rebuild: true), default)).Id;
            var original = (await service.GetAsync(run, deck, default)).Story;
            var questions = original.GetProperty("slides").EnumerateArray().ToList().FindIndex(s => s.GetProperty("kicker").GetString() == "Questions");
            var current = await service.RegenerateSlideAsync(run, deck, questions + 1, default);
            current.Version.Content.GetRawText().ShouldContain("\"source\":\"finding\"");
            (await service.DownloadAsync(run, deck, default)).Html.ShouldContain("1 verified findings");

            // Persist the old wire shapes at today's head and prompt, including an earlier slide version.
            var context = sp.GetRequiredService<AppDbContext>();
            var stored = await context.ReviewDecks.SingleAsync(d => d.Id == deck);
            var story = JsonSerializer.Deserialize<DeckStory>(stored.StoryJson, ReviewWalk.Json)!;
            stored.StoryJson = ReviewWalk.ToJson(story with { FindingEvidence = null });
            stored.StoryJson.ShouldContain("1 verified findings");
            stored.StoryJson.ShouldContain("worst verified finding is major");
            stored.StoryJson.ShouldContain("Unscored subtotal");
            stored.StoryJson.ShouldNotContain("findingEvidence");
            var publish = await context.ReviewNodeExecutions.SingleAsync(n => n.RunId == run && n.NodeId == "publish");
            publish.OutputJson = ReviewWalk.ToJson(new PublishOutput(["F1"], [], [], null, null));
            await context.SaveChangesAsync();
        }

        await using var fresh = services.CreateAsyncScope();
        var decks = fresh.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var detail = await decks.GetAsync(run, deck, default);
        var download = await decks.DownloadAsync(run, deck, default);
        var list = await decks.ListAsync(run, default);
        (detail.Deck.HeadSha, detail.Deck.PromptVersion).ShouldBe((list.HeadSha, list.PromptVersion));
        detail.Deck.Stale.ShouldBeTrue();
        list.CurrentDeckId.ShouldBeNull();
        var embedded = download.Html.Split("id=\"story\">")[1].Split("</script>")[0];
        foreach (var json in new[] { detail.Story.GetRawText(), embedded })
        {
            using var presented = JsonDocument.Parse(json);
            ReviewDeckSchema.Validate(presented.RootElement).ShouldBeEmpty();
            json.ShouldContain("Unscored subtotal");
            json.ShouldContain("unverified", Case.Insensitive);
            json.ShouldNotContain("1 verified findings");
            json.ShouldNotContain("worst verified finding");
            json.ShouldNotContain("\"source\":\"finding\"");
            json.ShouldNotContain("\"text\":\"Unscored subtotal\",\"label\":\"verified\"");
        }
        detail.SlideVersions!.Count.ShouldBe(2);
        foreach (var version in detail.SlideVersions!)
        {
            version.Content.GetRawText().ShouldContain("Unscored subtotal");
            version.Content.GetRawText().ShouldNotContain("\"source\":\"finding\"");
        }
        var replacement = await decks.OpenAsync(run, default);
        replacement.Deck.Id.ShouldNotBe(deck);
        (await decks.GetAsync(run, replacement.Deck.Id, default)).Story.GetRawText().ShouldNotContain("Unscored subtotal");
        var untouched = await fresh.ServiceProvider.GetRequiredService<AppDbContext>().ReviewDecks.AsNoTracking().SingleAsync(d => d.Id == deck);
        untouched.StoryJson.ShouldContain("1 verified findings");
    }

    [Test]
    [Arguments("legacy")]
    [Arguments("incompatible")]
    [Arguments("compatible")]
    public async Task An_unchanged_summary_cannot_carry_code_risk_across_heads(string source)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new() { PerSlide = false }, model);
        var pr = ((ScriptedCodeHost)services.GetRequiredService<ICodeHost>()).Pr(7);
        pr.HeadSha = "old";
        var compatible = source == "compatible";
        Guid run, previous;
        await using (var scope = services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            run = await SeedAsync(sp, (row, db) =>
            {
                row.Subject.HeadSha = row.Iterations.Single().HeadSha = "old";
                if (compatible)
                {
                    // Same empty finding set at both heads, but categorisation alone used to make the risk high.
                    row.Nodes = [Output(1, 1, "categorise", ReviewNodeKind.Decision,
                        new CategorisationOutcome("bugfix", 4, 1, 1, 1, 1, 1, ["correctness"]))];
                    return;
                }
                row.Nodes = [Output(1, 1, "publish", ReviewNodeKind.Code, VerifiedPublication("F1"))];
                db.ReviewFindings.Add(OpenFinding(row, Candidate("A", "Disproved subtotal")));
            });
            var service = sp.GetRequiredService<ReviewDeckService>();
            previous = (await service.GenerateAsync(run, new(null), default)).Id;
            var db = sp.GetRequiredService<AppDbContext>();
            var stored = await db.ReviewDecks.SingleAsync(d => d.Id == previous);
            stored.HeadSha.ShouldBe("old");
            var story = JsonSerializer.Deserialize<DeckStory>(stored.StoryJson, ReviewWalk.Json)!;
            story.Pending.ShouldBeNull();
            story.FindingEvidence.ShouldNotBeNullOrEmpty();
            stored.StoryJson.ShouldContain(compatible ? "highest blast-radius score is 4" : "worst verified finding is major");
            if (source == "legacy")
                stored.StoryJson = ReviewWalk.ToJson(story with { FindingEvidence = null });

            pr.HeadSha = "head";
            var current = await db.ReviewRuns.Include(r => r.Subject).SingleAsync(r => r.Id == run);
            current.Subject.HeadSha = pr.HeadSha;
            current.Round = 2;
            db.ReviewIterations.Add(new() { Id = Guid.NewGuid(), RunId = run, Iteration = 2, Round = 2, Trigger = "push",
                BaseSha = "base", HeadSha = pr.HeadSha, StartedAt = DateTime.UtcNow });
            var nodes = new List<ReviewNodeExecution>
            {
                Output(2, 4, "categorise", ReviewNodeKind.Decision, new CategorisationOutcome("bugfix", 1, 1, 1, 1, 1, 1, ["correctness"])),
                Selection(2, 5),
            };
            if (!compatible)
                nodes.Add(Output(2, 6, "publish", ReviewNodeKind.Code, VerifiedPublication("F1") with
                {
                    VerifiedByFinding = new Dictionary<string, bool> { ["F1"] = false },
                }));
            foreach (var node in nodes)
                node.RunId = run;
            db.ReviewNodeExecutions.AddRange(nodes);
            await db.SaveChangesAsync();
        }

        var full = model.Prompted!;
        model.Prompted = (request, options, ct) => request.Inputs.Any(i => i.Name == "deck.previous")
            ? Task.FromResult<CompletionResult?>(new CompletionResult("""{"changes":[{"id":"change","change":"unchanged"}]}""",
                new DecisionUsage(20, 10), 0.001m, "actual", new DecisionServedBy(options.ProviderId, "Http", ScriptedCompletions.Model)))
            : full(request, options, ct);
        await using var fresh = services.CreateAsyncScope();
        var decks = fresh.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var opened = await decks.OpenAsync(run, default);
        (opened.Cached, opened.ModelCalls, opened.Deck.HeadSha).ShouldBe((false, 1, "head"));
        opened.Deck.Id.ShouldNotBe(previous);
        var detail = await decks.GetAsync(run, opened.Deck.Id, default);
        detail.Deck.Stale.ShouldBeFalse();
        var html = (await decks.DownloadAsync(run, opened.Deck.Id, default)).Html;
        foreach (var json in new[] { detail.Story.GetRawText(), html.Split("id=\"story\">")[1].Split("</script>")[0] })
        {
            var replacement = JsonSerializer.Deserialize<DeckStory>(json, ReviewWalk.Json)!;
            replacement.Pr.Chips.Select(c => c.Label).ShouldContain("no verified findings");
            var risk = replacement.Slides.SelectMany(s => s.Columns).SelectMany(c => c).OfType<DeckSummaryBlock>().Single().Risk;
            (risk.Level, risk.Reason.Label, risk.Reason.Text).ShouldBe(("low", "verified", "Categorise's highest blast-radius score is 1 of 5."));
            json.ShouldNotContain("worst verified finding");
            json.ShouldNotContain("Disproved subtotal");
        }
        opened.Deck.PreviousDeckId.ShouldBe(compatible ? previous : (Guid?)null);
        model.Requests.Last().Inputs.Any(i => i.Name == "deck.previous").ShouldBe(compatible);
        (await decks.ListAsync(run, default)).CurrentDeckId.ShouldBe(opened.Deck.Id);
        var cached = await decks.OpenAsync(run, default);
        (cached.Cached, cached.ModelCalls, cached.Deck.Id).ShouldBe((true, 0, opened.Deck.Id));
        model.Requests.Count.ShouldBe(2);
    }

    [Test]
    public async Task Legacy_publication_without_eligibility_does_not_answer_a_check()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        await using var scope = services.CreateAsyncScope();
        var id = await SeedAsync(scope.ServiceProvider, (row, db) =>
        {
            row.Nodes = [Selection(1, 1, Check("rounding", "Rounding rule")),
                Output(1, 2, "publish", ReviewNodeKind.Code, new PublishOutput(["F1"], [], [], null, null))];
            db.ReviewFindings.Add(OpenFinding(row, Candidate("A", "Legacy claim")));
        });
        var service = scope.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var opened = await service.OpenAsync(id, default);
        model.Requests.Single().Inputs.Single(i => i.Name == "deck.seeded-questions").Body.ShouldBe("q1 [check, check] Rounding rule");
        (await service.GetAsync(id, opened.Deck.Id, default)).Story.GetProperty("pr").GetRawText().ShouldContain("no verified findings");
    }

    [Test]
    [Arguments("missing")]
    [Arguments("running")]
    [Arguments("skipped")]
    [Arguments("previous collate")]
    public async Task Pending_findings_require_verification_of_the_same_collation(string evidence)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        await using var scope = services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var run = await SeedAsync(scope.ServiceProvider, (row, _) =>
        {
            row.Nodes = [Output(1, 1, "collate", ReviewNodeKind.Join, new CollateOutput([Candidate("C1", "Candidate")], [], []))];
            if (evidence == "missing")
                return;
            var verify = Output(1, 2, "verify", ReviewNodeKind.Completion, new VerifyOutput(["C1"], [], evidence != "skipped"));
            verify.Status = evidence switch
            {
                "running" => ReviewNodeStatus.Running,
                "skipped" => ReviewNodeStatus.Skipped,
                _ => ReviewNodeStatus.Succeeded,
            };
            row.Nodes.Add(verify);
            if (evidence == "previous collate")
                row.Nodes.Add(Output(1, 3, "collate", ReviewNodeKind.Join, new CollateOutput([Candidate("C1", "Reused ID")], [], [])));
        });

        var opened = await service.OpenAsync(run, default);
        model.Requests.Single().Inputs.Single(i => i.Name == "deck.seeded-questions").Body.ShouldBe("none");
        var story = (await service.GetAsync(run, opened.Deck.Id, default)).Story;
        story.GetProperty("pr").GetRawText().ShouldContain("no verified findings");
        story.GetProperty("slides")[0].GetRawText().ShouldNotContain("worst verified finding");
    }

    private static FindingCandidate Candidate(string id, string title) =>
        new(id, "billing", "rounding", ReviewSeverity.Major, 0.9, "Invoice.cs", 1, null, true, id, title, "detail", null, [], null);

    private static PublishOutput VerifiedPublication(params string[] keys) => new(keys, [], [], null, null)
    {
        VerifiedByFinding = keys.ToDictionary(key => key, _ => true),
    };

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Carried_finding_without_stored_folds_leaves_secondary_checks_unanswered(bool foldedByVerifier)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        await using var scope = services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var run = await SeedAsync(scope.ServiceProvider, (row, db) =>
        {
            StartSecondRound(row);
            var primary = Candidate("C1", "Rounding at subtotal");
            var survivor = primary with { AlsoChecks = ["currency"] };
            var sameAnchor = Candidate("C1", "Later candidate") with { AlsoChecks = ["separate"] };
            row.Nodes =
            [
                Selection(1, 1, Check("rounding", "Rounding rule"), Check("currency", "Currency rule")),
                Output(1, 2, "collate", ReviewNodeKind.Join, new CollateOutput(foldedByVerifier ? [primary] : [survivor], [], [])),
                Output(1, 3, "verify", ReviewNodeKind.Completion, new VerifyOutput(["C1"], [], true)
                {
                    Candidates = foldedByVerifier ? [survivor] : null,
                }),
                Output(1, 4, "publish", ReviewNodeKind.Code, VerifiedPublication("F1")),
                Selection(2, 5, Check("separate", "Still unanswered")),
                Output(2, 6, "collate", ReviewNodeKind.Join, new CollateOutput([sameAnchor], [], [])),
                Output(2, 7, "verify", ReviewNodeKind.Completion, new VerifyOutput([], [], true)),
            ];
            db.ReviewFindings.Add(OpenFinding(row, primary with { Check = "ROUNDING", Line = 2 }));
        });

        await service.OpenAsync(run, default);
        var seeds = model.Requests.Single().Inputs.Single(i => i.Name == "deck.seeded-questions").Body;
        seeds.Split('\n').ShouldBe(["q1 [major, finding] Rounding at subtotal at Invoice.cs:2",
            "q2 [check, check] Still unanswered", "q3 [check, check] Currency rule"]);
    }

    private static WorkflowDefinition TwoVerifiers(WorkflowDefinition workflow, bool declareInputs = true)
    {
        var publish = workflow.Node("publish")! with
        {
            Params = declareInputs ? new Dictionary<string, object?> { ["inputs"] = new[] { "collate", "verify" } }
                : new Dictionary<string, object?>(),
        };
        return workflow with
        {
            Nodes = [.. workflow.Nodes.Where(n => n.Id != "publish"), workflow.Node("verify")! with { Id = "verify-decoy" }, publish],
            Edges = [.. workflow.Edges.Where(e => e.From != "verify"),
                new("verify", "verify-decoy", null, null, null, null), new("verify-decoy", "publish", null, null, null, null)],
        };
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Disagreeing_verifiers_only_supply_the_survivors_bound_by_publish(bool automatic)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new() { Generation = "auto" }, model);
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var service = sp.GetRequiredService<ReviewDeckService>();
        var graph = TwoVerifiers(sp.GetRequiredService<ReviewWorkflowService>().Default, declareInputs: automatic);
        var rounding = Candidate("A", "Rounding at subtotal");
        var currency = Candidate("B", "Disproved conversion") with { Check = "currency", Severity = ReviewSeverity.Blocker };
        var id = await SeedAsync(sp, (row, db) =>
        {
            Pin(row, db, graph);
            row.Nodes =
            [
                Selection(1, 1, Check("rounding", "Rounding rule"), Check("currency", "Currency rule"), Check("tax", "Tax rule")),
                Output(1, 2, "collate", ReviewNodeKind.Join, new CollateOutput([rounding, currency], [], [])),
                Output(1, 3, "verify", ReviewNodeKind.Completion, new VerifyOutput(["A"], [], true)
                    { Candidates = [rounding with { AlsoChecks = ["tax"] }] }),
                Output(1, 4, "verify-decoy", ReviewNodeKind.Completion, new VerifyOutput(["B"], [], true)),
            ];
        });

        if (!automatic)
        {
            // No Publish execution binds these competing producers yet. Every check remains unanswered.
            var early = await service.OpenAsync(id, default);
            var story = (await service.GetAsync(id, early.Deck.Id, default)).Story;
            story.GetProperty("pr").GetRawText().ShouldContain("no verified findings");
            model.Requests.Single().Inputs.Single(i => i.Name == "deck.seeded-questions").Body.Split('\n')
                .ShouldBe(["q1 [check, check] Rounding rule", "q2 [check, check] Currency rule", "q3 [check, check] Tax rule"]);
            return;
        }

        var context = sp.GetRequiredService<AppDbContext>();
        var run = await context.ReviewRuns.Include(r => r.Subject).Include(r => r.Iterations).Include(r => r.Nodes).SingleAsync(r => r.Id == id);
        var walk = new ReviewWalk(sp, sp.GetRequiredService<IReviewWalkStore>(), sp.GetRequiredService<IUnitOfWork>(),
            run, run.Iterations.Single(), graph, TimeProvider.System);
        var publish = graph.Node("publish")!;
        var execution = walk.NewExecution(publish.Id, publish.Kind);
        execution.Status = ReviewNodeStatus.Running;
        await context.SaveChangesAsync();
        var result = await ReviewReviewSteps.PublishAsync(walk, publish, execution, default);
        result.Kind.ShouldBe(NodeResultKind.Succeeded, result.Summary);
        result = await ReviewDeckSteps.AfterPublishAsync(walk, publish, execution, result, default);
        var generated = await context.ReviewDecks.AsNoTracking().SingleAsync(d => d.RunId == id);
        (generated.Source, generated.ExecutionId).ShouldBe(("auto", (Guid?)execution.Id));
        (await context.ReviewFindings.AnyAsync(f => f.RunId == id)).ShouldBeFalse();
        execution.OutputJson = ReviewWalk.ToJson(result.Output!);
        execution.Status = ReviewNodeStatus.Succeeded;
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var published = await context.ReviewFindings.AsNoTracking().SingleAsync(f => f.RunId == id);
        (published.CheckId, published.Title, published.Posted).ShouldBe(("rounding", rounding.Title, true));
        var opened = await service.OpenAsync(id, default);
        (opened.Cached, opened.ModelCalls, opened.Deck.Id).ShouldBe((true, 0, generated.Id));
        var cached = (await service.GetAsync(id, opened.Deck.Id, default)).Story;
        cached.GetRawText().ShouldNotContain(currency.Title);
        var questions = cached.Deserialize<DeckStory>(ReviewWalk.Json)!.Slides.SelectMany(s => s.Columns)
            .SelectMany(c => c).OfType<DeckQuestionBlock>().ToList();
        questions.Count.ShouldBe(2);
        (questions[0].Source, questions[0].CheckId, questions[0].Body).ShouldBe(("finding", "rounding", new DeckText(published.Title, "verified")));
        (questions[1].Source, questions[1].CheckId, questions[1].Body).ShouldBe(("check", "currency", new DeckText("Currency rule", "check")));
        model.Requests.Single().Inputs.Single(i => i.Name == "deck.seeded-questions").Body.Split('\n')
            .ShouldBe(["q1 [major, finding] Rounding at subtotal at Invoice.cs:1", "q2 [check, check] Currency rule"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Published_folds_come_from_the_declared_verifier_even_when_a_decoy_runs_later(bool namedFolds)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var graph = TwoVerifiers(sp.GetRequiredService<ReviewWorkflowService>().Default);
        var publish = graph.Node("publish")!;
        var primary = Candidate("C1", "Rounding at subtotal");
        var folded = primary with { AlsoChecks = ["currency"] };
        var id = await SeedAsync(sp, (row, db) =>
        {
            Pin(row, db, graph);
            row.Nodes =
            [
                Selection(1, 1, Check("rounding", "Rounding rule"), Check("currency", "Currency rule")),
                Output(1, 2, "collate", ReviewNodeKind.Join, new CollateOutput([primary], [], [])),
                Output(1, 3, "verify", ReviewNodeKind.Completion, new VerifyOutput(["C1"], [], true)
                    { Candidates = [namedFolds ? folded : primary] }),
                Output(1, 4, "verify-decoy", ReviewNodeKind.Completion, new VerifyOutput(["C1"], [], true)
                    { Candidates = [namedFolds ? primary : folded] }),
            ];
        });

        var context = sp.GetRequiredService<AppDbContext>();
        var run = await context.ReviewRuns.Include(r => r.Subject).Include(r => r.Iterations).Include(r => r.Nodes).SingleAsync(r => r.Id == id);
        var walk = new ReviewWalk(sp, sp.GetRequiredService<IReviewWalkStore>(), sp.GetRequiredService<IUnitOfWork>(),
            run, run.Iterations.Single(), graph, TimeProvider.System);
        var execution = walk.NewExecution("publish", ReviewNodeKind.Code);
        var result = await ReviewReviewSteps.PublishAsync(walk, publish, execution, default);
        result.Kind.ShouldBe(NodeResultKind.Succeeded, result.Summary);
        result.Output.ShouldBeOfType<PublishOutput>().Inline.ShouldBe(["F1"]);
        // Auto generation reads before the executor saves the Publish result.
        var pending = await ReviewDeckSteps.InputsAsync(walk, null, default);
        var pendingSeeds = ReviewDeckBuilder.Prepare(pending, ReviewFileClassifier.Default).Seeds;
        execution.OutputJson = ReviewWalk.ToJson(result.Output!);
        execution.Status = ReviewNodeStatus.Succeeded;
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        await sp.GetRequiredService<ReviewDeckService>().OpenAsync(id, default);
        var seeds = model.Requests.Single().Inputs.Single(i => i.Name == "deck.seeded-questions").Body;
        const string finding = "q1 [major, finding] Rounding at subtotal at Invoice.cs:1";
        if (namedFolds)
            seeds.ShouldBe(finding);
        else
            seeds.Split('\n').ShouldBe([finding, "q2 [check, check] Currency rule"]);
        pendingSeeds.Select(s => s.CheckId).ShouldBe(["rounding", "currency"]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Same_head_publication_replaces_a_cached_partial_verdict_across_restart(bool automatic)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var policy = new ReviewDeckPolicySettings { Generation = automatic ? "auto" : "lazy", CommentCard = true };
        var model = new ScriptedCompletions();
        var rounding = Candidate("A", "Rounding at subtotal");
        var currency = Candidate("B", "Disproved conversion") with { Check = "currency", Severity = ReviewSeverity.Blocker };
        var batch = new CollateOutput([rounding, currency], [], []);
        var checks = new[] { Check("rounding", "Rounding rule"), Check("currency", "Currency rule") };
        Guid id, earlier, publication;
        string comment;
        await using (var services = Services(schema.ConnectionString, policy, model))
        {
            services.GetRequiredService<IOptions<ReviewSettings>>().Value.PublicBaseUrl = "https://antiphon.test";
            await using var scope = services.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var service = sp.GetRequiredService<ReviewDeckService>();
            var workflow = services.GetRequiredService<ReviewWorkflowService>().Default;
            var graph = workflow with
            {
                Nodes = workflow.Nodes.Select(n => n.Id == "verify"
                    ? n with { Params = new Dictionary<string, object?>(n.Params) { ["onFailure"] = "stop" } } : n).ToList(),
            };
            id = await SeedAsync(sp, (row, db) =>
            {
                Pin(row, db, graph);
                row.Status = ReviewRunStatus.Failed;
                row.Stage = ReviewStage.Verify;
                var failed = Output(1, 3, "verify", ReviewNodeKind.Completion, new VerifyOutput(["A", "B"], [], false)
                {
                    Assessments = new Dictionary<string, ReviewVerification> { ["B"] = new(0.99, 0.9, null, null) },
                });
                failed.Status = ReviewNodeStatus.Failed;
                row.Nodes = [Selection(1, 1, checks), Output(1, 2, "collate", ReviewNodeKind.Join, batch), failed];
            });
            earlier = (await service.GenerateAsync(id, new(null, Rebuild: true), default)).Id;
            var card = await service.GenerateAsync(id, new(null, Kind: "summary"), default);
            (await service.GetAsync(id, card.Id, default)).Story.GetRawText().ShouldContain("worst verified finding is blocker");
            (await service.OpenAsync(id, default)).Deck.Id.ShouldBe(earlier);
            model.Requests.First().Inputs.Single(i => i.Name == "deck.seeded-questions").Body.Split('\n')
                .ShouldBe(["q1 [blocker, finding] Disproved conversion at Invoice.cs:1", "q2 [check, check] Rounding rule"]);

            var db = sp.GetRequiredService<AppDbContext>();
            var run = await db.ReviewRuns.SingleAsync(r => r.Id == id);
            run.Status = ReviewRunStatus.Running;
            run.Stage = ReviewStage.Publish;
            db.ReviewIterations.Add(new() { Id = Guid.NewGuid(), RunId = id, Iteration = 2, Round = 1, Trigger = "recheck",
                BaseSha = "base", HeadSha = "head", StartedAt = DateTime.UtcNow });
            ReviewNodeExecution[] retry =
            [
                Output(2, 5, "categorise", ReviewNodeKind.Decision, new CategorisationOutcome("bugfix", 1, 1, 1, 1, 1, 1, ["correctness"])),
                Selection(2, 6, checks), Output(2, 7, "collate", ReviewNodeKind.Join, batch),
                Output(2, 8, "verify", ReviewNodeKind.Completion, new VerifyOutput(["A"],
                    [new(currency.Group, currency.Check, currency.File, currency.Anchor, "disproved by the verifier")], true)
                {
                    Assessments = new Dictionary<string, ReviewVerification>
                    {
                        ["A"] = new(0.98, 0.9, null, null), ["B"] = new(0.01, 0.9, null, null),
                    },
                }),
            ];
            foreach (var node in retry)
                node.RunId = id;
            db.ReviewNodeExecutions.AddRange(retry);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            publication = await PublishAsync(sp, id, graph);
            (await db.ReviewFindings.AsNoTracking().SingleAsync(f => f.RunId == id)).CheckId.ShouldBe("rounding");
            comment = ((ScriptedCodeHost)services.GetRequiredService<ICodeHost>()).Pr(7).Reviews.Single().Body;
        }

        var restartedModel = new ScriptedCompletions();
        await using var restarted = Services(schema.ConnectionString, policy, restartedModel);
        await using var fresh = restarted.CreateAsyncScope();
        var decks = fresh.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var before = await decks.ListAsync(id, default);
        var opened = await decks.OpenAsync(id, default);
        var cached = await decks.OpenAsync(id, default);
        var current = (await decks.GetAsync(id, cached.Deck.Id, default)).Story;
        opened.Deck.Id.ShouldNotBe(earlier);
        (opened.Cached, opened.ModelCalls, opened.Deck.Iteration).ShouldBe((automatic, automatic ? 0 : 1, 2));
        (cached.Cached, cached.ModelCalls, cached.Deck.Id).ShouldBe((true, 0, opened.Deck.Id));
        before.CurrentDeckId.ShouldBe(automatic ? opened.Deck.Id : (Guid?)null);
        before.Decks.Single(d => d.Id == earlier).Stale.ShouldBeTrue();
        before.Kinds!.Single(k => k.Kind == "summary").CurrentDeckId.ShouldBeNull();
        if (automatic)
        {
            var auto = await fresh.ServiceProvider.GetRequiredService<AppDbContext>().ReviewDecks.SingleAsync(d => d.Id == opened.Deck.Id);
            (auto.Source, auto.ExecutionId).ShouldBe(("auto", (Guid?)publication));
        }
        model.Requests.Count.ShouldBe(automatic ? 3 : 2);
        restartedModel.Requests.Count.ShouldBe(automatic ? 0 : 1);
        (automatic ? model : restartedModel).Requests.Last().Inputs.Single(i => i.Name == "deck.seeded-questions").Body.Split('\n')
            .ShouldBe(["q1 [major, finding] Rounding at subtotal at Invoice.cs:1", "q2 [check, check] Currency rule"]);
        current.GetRawText().ShouldNotContain(currency.Title);
        current.GetRawText().ShouldContain(rounding.Title);
        current.GetRawText().ShouldContain("Currency rule");
        current.GetProperty("pr").GetRawText().ShouldContain("1 verified findings");
        current.GetProperty("slides")[0].GetRawText().ShouldContain("worst verified finding is major");
        comment.ShouldContain("kind=summary>): medium risk.");
        comment.ShouldNotContain("Updated totals (high risk)");
        (await decks.GetAsync(id, earlier, default)).Story.GetRawText().ShouldContain(currency.Title);
    }

    [Test]
    public async Task Same_round_recheck_leaves_checks_folded_only_in_the_failed_attempt_unanswered()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        await using var scope = services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var run = await SeedAsync(scope.ServiceProvider, (row, db) =>
        {
            row.Iterations.Add(new() { Id = Guid.NewGuid(), Iteration = 2, Round = 1, Trigger = "recheck",
                BaseSha = "base", HeadSha = "head", StartedAt = row.StartedAt });
            var primary = Candidate("C1", "Rounding at subtotal");
            var folded = primary with { AlsoChecks = ["currency"] };
            var failed = Output(1, 3, "verify", ReviewNodeKind.Completion, new VerifyOutput(["C1"], [], false));
            failed.Status = ReviewNodeStatus.Failed;
            row.Nodes =
            [
                Selection(1, 1, Check("rounding", "Rounding rule"), Check("currency", "Currency rule")),
                Output(1, 2, "collate", ReviewNodeKind.Join, new CollateOutput([folded], [], [])),
                failed,
                Selection(2, 4, Check("rounding", "Rounding rule"), Check("currency", "Currency rule")),
                Output(2, 5, "collate", ReviewNodeKind.Join, new CollateOutput([primary], [], [])),
                Output(2, 6, "verify", ReviewNodeKind.Completion, new VerifyOutput(["C1"], [], true)),
                Output(2, 7, "publish", ReviewNodeKind.Code, VerifiedPublication("F1")),
            ];
            db.ReviewFindings.Add(OpenFinding(row, primary));
        });

        (await service.OpenAsync(run, default)).Deck.Iteration.ShouldBe(2);
        var seeds = model.Requests.Single().Inputs.Single(i => i.Name == "deck.seeded-questions").Body;
        seeds.Split('\n').ShouldBe(["q1 [major, finding] Rounding at subtotal at Invoice.cs:1", "q2 [check, check] Currency rule"]);
    }

    [Test, NotInParallel]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Linked_deck_follows_a_new_same_head_run_and_its_recheck(bool replaceOwner)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        ((ScriptedCodeHost)services.GetRequiredService<ICodeHost>()).Open(8, "Checkout", "dana", "base", "head", [], "");
        var request = new ReviewDeckMultiRequest("linked", [replaceOwner ? "#8" : "#7"]);
        var suspect = Candidate("A", "Disproved subtotal");
        Guid original, other, old, replacement;
        await using (var scope = services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            other = await SeedAsync(sp, (row, _) => row.Subject.PrNumber = 8);
            original = await SeedAsync(sp, (row, db) =>
            {
                row.Nodes = [Output(1, 1, "publish", ReviewNodeKind.Code, VerifiedPublication("F1"))];
                db.ReviewFindings.Add(OpenFinding(row, suspect));
            });
            var decks = sp.GetRequiredService<ReviewDeckService>();
            var owner = replaceOwner ? original : other;
            old = (await decks.MultiAsync(owner, request, default)).Deck.Id;
            var initial = await decks.GetAsync(owner, old, default);
            initial.Story.GetRawText().ShouldContain(suspect.Title);
            initial.Story.GetRawText().ShouldContain("\"source\":\"finding\"");
            initial.Story.GetRawText().ShouldContain("highest code risk (medium)");
            (await decks.ListAsync(other, default)).Kinds!.Single(k => k.Kind == "linked").CurrentDeckId.ShouldBe(old);

            var reviews = sp.GetRequiredService<ReviewService>();
            replacement = (await reviews.CreateRunAsync(new(ReviewHost.GitHub, "acme/widgets", 7, NewRun: true), default)).Id;
            replacement.ShouldNotBe(original);
            var db = sp.GetRequiredService<AppDbContext>();
            var retry = await db.ReviewRuns.SingleAsync(r => r.Id == replacement);
            retry.StartedAt.ShouldBeGreaterThan((await db.ReviewRuns.SingleAsync(r => r.Id == original)).StartedAt);
            retry.Status = ReviewRunStatus.Failed;
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await reviews.RequestRoundAsync(replacement, null, "dana", default);
            db.ChangeTracker.Clear();
            var iterations = await db.ReviewIterations.Where(i => i.RunId == replacement).OrderBy(i => i.Iteration).ToListAsync();
            iterations.Select(i => i.HeadSha).ShouldBe(["head", "head"]);
            (iterations.Last().Iteration, iterations.Last().Trigger).ShouldBe((2, "recheck"));
            var current = await db.ReviewRuns.SingleAsync(r => r.Id == replacement);
            current.Status = ReviewRunStatus.Running;
            current.Stage = ReviewStage.Publish;
            ReviewNodeExecution[] decisions =
            [
                Output(2, 3, "categorise", ReviewNodeKind.Decision, new CategorisationOutcome("bugfix", 1, 1, 1, 1, 1, 1, ["correctness"])),
                Selection(2, 4, Check("rounding", "Rounding rule")),
                Output(2, 5, "collate", ReviewNodeKind.Join, new CollateOutput([suspect], [], [])),
                Output(2, 6, "verify", ReviewNodeKind.Completion, new VerifyOutput([],
                    [new(suspect.Group, suspect.Check, suspect.File, suspect.Anchor, "disproved by the verifier")], true)),
            ];
            foreach (var node in decisions)
                node.RunId = replacement;
            db.ReviewNodeExecutions.AddRange(decisions);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await PublishAsync(sp, replacement, sp.GetRequiredService<ReviewWorkflowService>().Default);
            (await db.ReviewFindings.AnyAsync(f => f.RunId == replacement)).ShouldBeFalse();
        }

        await using var fresh = services.CreateAsyncScope();
        var service = fresh.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var oldOwner = replaceOwner ? original : other;
        var newOwner = replaceOwner ? replacement : other;
        foreach (var id in new[] { replacement, original, other })
        {
            var list = await service.ListAsync(id, default);
            var row = list.Decks.Single(d => d.Id == old);
            row.Members!.Single(m => m.PrNumber == 7).RunId.ShouldBe(original);
            row.Members!.ShouldAllBe(m => m.CurrentHeadSha == "head" && !m.Moved);
            var kind = list.Kinds!.Single(k => k.Kind == "linked");
            (kind.State, kind.CurrentDeckId, row.Stale).ShouldBe(("stale", (Guid?)null, true));
        }
        var historical = await service.GetAsync(oldOwner, old, default);
        historical.Deck.Stale.ShouldBeTrue();
        foreach (var content in new[] { historical.Story.GetRawText(), (await service.DownloadAsync(oldOwner, old, default)).Html })
        {
            content.ShouldContain("Review evidence unverified");
            content.ShouldNotContain("\"source\":\"finding\"");
            content.ShouldNotContain("highest code risk");
        }
        if (replaceOwner)
            (await Should.ThrowAsync<ConflictException>(() => service.MultiAsync(original, request, default))).Code
                .ShouldBe("review_deck_stale_owner");
        var updated = await service.MultiAsync(newOwner, request, default);
        (updated.Cached, updated.ModelCalls, updated.Deck.RunId).ShouldBe((false, 1, newOwner));
        updated.Deck.Id.ShouldNotBe(old);
        updated.Deck.Members!.Single(m => m.PrNumber == 7).RunId.ShouldBe(replacement);
        var story = (await service.GetAsync(newOwner, updated.Deck.Id, default)).Story.GetRawText();
        story.ShouldNotContain(suspect.Title);
        story.ShouldContain("Rounding rule");
        story.ShouldContain("highest code risk (low)");
        var cached = await service.MultiAsync(newOwner, request, default);
        (cached.Cached, cached.ModelCalls, cached.Deck.Id).ShouldBe((true, 0, updated.Deck.Id));
        foreach (var id in new[] { original, replacement, other })
        {
            var list = await service.ListAsync(id, default);
            list.Decks.Single(d => d.Id == old).Stale.ShouldBeTrue();
            var kind = list.Kinds!.Single(k => k.Kind == "linked");
            (kind.State, kind.CurrentDeckId).ShouldBe(("ready", (Guid?)updated.Deck.Id));
        }
        model.Requests.Count.ShouldBe(2);
    }

    // Keep the first use of the bounded PR-reference regex out of the concurrent database fixture starts.
    [Test, NotInParallel]
    public async Task Linked_deck_loses_current_status_when_a_member_republishes_at_the_same_head()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        ((ScriptedCodeHost)services.GetRequiredService<ICodeHost>()).Open(8, "Checkout", "dana", "base", "head", [], "");
        var request = new ReviewDeckMultiRequest("linked", ["#7"]);
        Guid anchor, member, old;
        await using (var scope = services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var graph = sp.GetRequiredService<ReviewWorkflowService>().Default;
            anchor = await SeedAsync(sp, (row, _) => row.Subject.PrNumber = 8);
            var suspect = Candidate("A", "Disproved member subtotal");
            member = await SeedAsync(sp, (row, db) =>
            {
                Pin(row, db, graph);
                row.Status = ReviewRunStatus.Running;
                row.Nodes = [Selection(1, 1, Check("rounding", "Rounding rule")),
                    Output(1, 2, "publish", ReviewNodeKind.Code, VerifiedPublication("F1"))];
                db.ReviewFindings.Add(OpenFinding(row, suspect));
            });
            var service = sp.GetRequiredService<ReviewDeckService>();
            old = (await service.MultiAsync(anchor, request, default)).Deck.Id;
            var initial = await service.GetAsync(anchor, old, default);
            initial.Story.GetRawText().ShouldContain(suspect.Title);
            initial.Story.GetRawText().ShouldContain("\"source\":\"finding\"");
            (await service.ListAsync(anchor, default)).Kinds!.Single(k => k.Kind == "linked").CurrentDeckId.ShouldBe(old);

            var context = sp.GetRequiredService<AppDbContext>();
            var collate = Output(1, 4, "collate", ReviewNodeKind.Join, new CollateOutput([suspect], [], []));
            var verify = Output(1, 5, "verify", ReviewNodeKind.Completion, new VerifyOutput([],
                [new(suspect.Group, suspect.Check, suspect.File, suspect.Anchor, "disproved by the verifier")], true));
            collate.RunId = verify.RunId = member;
            context.ReviewNodeExecutions.AddRange(collate, verify);
            await context.SaveChangesAsync();
            context.ChangeTracker.Clear();
            await PublishAsync(sp, member, graph);
        }

        await using var fresh = services.CreateAsyncScope();
        var decks = fresh.ServiceProvider.GetRequiredService<ReviewDeckService>();
        foreach (var run in new[] { anchor, member })
        {
            var before = await decks.ListAsync(run, default);
            var row = before.Decks.Single(d => d.Id == old);
            row.Members!.Count.ShouldBe(2);
            row.Members!.ShouldAllBe(m => !m.Moved && m.CurrentHeadSha == m.HeadSha);
            var kind = before.Kinds!.Single(k => k.Kind == "linked");
            (kind.State, kind.CurrentDeckId, row.Stale).ShouldBe(("stale", (Guid?)null, true));
        }
        var history = await decks.GetAsync(anchor, old, default);
        history.Deck.Stale.ShouldBeTrue();
        history.Story.GetRawText().ShouldNotContain("\"source\":\"finding\"");
        history.Story.GetRawText().ShouldNotContain("highest code risk");
        history.Story.GetRawText().ShouldNotContain("\"risk\":\"medium\"");
        (await decks.DownloadAsync(anchor, old, default)).Html.ShouldNotContain("\"source\":\"finding\"");
        var updated = await decks.MultiAsync(anchor, request, default);
        updated.Deck.Id.ShouldNotBe(old);
        (updated.Cached, updated.ModelCalls).ShouldBe((false, 1));
        var story = (await decks.GetAsync(anchor, updated.Deck.Id, default)).Story.GetRawText();
        story.ShouldNotContain("Disproved member subtotal");
        story.ShouldContain("Rounding rule");
        var cached = await decks.MultiAsync(anchor, request, default);
        (cached.Cached, cached.ModelCalls, cached.Deck.Id).ShouldBe((true, 0, updated.Deck.Id));
        var after = (await decks.ListAsync(anchor, default)).Kinds!.Single(k => k.Kind == "linked");
        (after.State, after.CurrentDeckId).ShouldBe(("ready", (Guid?)updated.Deck.Id));
        model.Requests.Count.ShouldBe(2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Fixing_a_finding_again_after_writing_questions_misses_the_rewritten_deck(bool regenerate)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        Guid id, deck;
        await using (var scope = services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var service = sp.GetRequiredService<ReviewDeckService>();
            var review = sp.GetRequiredService<ReviewService>();
            id = await SeedAsync(sp, (row, db) =>
            {
                row.Status = ReviewRunStatus.Running;
                row.Nodes = [Selection(1, 1, Check("rounding", "Rounding rule")),
                    Output(1, 2, "publish", ReviewNodeKind.Code, VerifiedPublication("F1"))];
                db.ReviewFindings.Add(OpenFinding(row, Candidate("A", "Reopened subtotal")));
            });
            var context = sp.GetRequiredService<AppDbContext>();
            var finding = await context.ReviewFindings.Where(f => f.RunId == id).Select(f => f.Id).SingleAsync();
            async Task Respond(ReviewFindingAction action, ReviewFindingStatus status)
            {
                (await review.RespondAsync(finding, new(action), default)).Status.ShouldBe(status);
                context.ChangeTracker.Clear();
            }
            await Respond(ReviewFindingAction.Fixed, ReviewFindingStatus.Fixed);
            deck = regenerate ? (await service.GenerateAsync(id, new(null, Rebuild: true), default)).Id
                : (await service.OpenAsync(id, default)).Deck.Id;
            var original = (await service.GetAsync(id, deck, default)).Story;
            var slides = original.GetProperty("slides").EnumerateArray().ToList();
            var index = slides.FindIndex(s => s.GetProperty("kicker").GetString() == "Questions");
            slides[index].GetRawText().ShouldContain("Rounding rule");
            original.GetRawText().ShouldNotContain("Reopened subtotal");

            await Respond(ReviewFindingAction.WillFix, ReviewFindingStatus.WillFix);
            var rewritten = regenerate ? (await service.RegenerateSlideAsync(id, deck, index + 1, default)).Deck
                : (await service.OpenSlideAsync(id, deck, index + 1, default)).Deck;
            rewritten.Story.GetProperty("slides")[index].GetRawText().ShouldContain("Reopened subtotal");
            rewritten.Story.GetProperty("slides")[0].GetRawText().ShouldContain("worst verified finding is major");
            rewritten.Deck.Stale.ShouldBeFalse();
            model.Requests.Last().Inputs.Single(i => i.Name == "deck.seeded-questions").Body
                .ShouldBe("q1 [major, finding] Reopened subtotal at Invoice.cs:1");
            var stored = await context.ReviewDecks.AsNoTracking().SingleAsync(d => d.Id == deck);
            stored.StoryJson.ShouldContain("1 verified findings");
            await Respond(ReviewFindingAction.Fixed, ReviewFindingStatus.Fixed);
        }

        await using var fresh = services.CreateAsyncScope();
        var decks = fresh.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var list = await decks.ListAsync(id, default);
        var current = await decks.OpenAsync(id, default);
        (current.Cached, current.ModelCalls).ShouldBe((false, 1));
        current.Deck.Id.ShouldNotBe(deck);
        list.CurrentDeckId.ShouldBeNull();
        var story = (await decks.GetAsync(id, current.Deck.Id, default)).Story.GetRawText();
        story.ShouldContain("Rounding rule");
        story.ShouldContain("no verified findings");
        story.ShouldNotContain("Reopened subtotal");
        story.ShouldNotContain("worst verified finding");
        (await decks.OpenAsync(id, default)).Deck.Id.ShouldBe(current.Deck.Id);
        var historical = await decks.GetAsync(id, deck, default);
        historical.Deck.Stale.ShouldBeTrue();
        historical.Story.GetRawText().ShouldNotContain("\"source\":\"finding\"");
    }

    private static ReviewFinding OpenFinding(ReviewRun row, FindingCandidate candidate) => new()
    {
        Id = Guid.NewGuid(), RunId = row.Id, Key = "F1", RoundRaised = 1, CheckId = candidate.Check, Title = candidate.Title,
        FilePath = candidate.File, LineStart = candidate.Line, Anchor = candidate.Anchor, Confidence = candidate.Confidence,
        Severity = candidate.Severity, Status = ReviewFindingStatus.Open, CreatedAt = row.StartedAt, UpdatedAt = row.StartedAt,
    };

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Dismissal_of_last_finding_allows_an_empty_questions_slide(bool regenerate)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        await using var scope = services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var run = await SeedAsync(scope.ServiceProvider, (row, db) =>
        {
            row.Nodes = [Output(1, 1, "publish", ReviewNodeKind.Code, VerifiedPublication("F1"))];
            db.ReviewFindings.Add(OpenFinding(row, Candidate("C1", "Dismissed subtotal claim")));
        });

        var opened = await service.OpenAsync(run, default);
        var id = opened.Deck.Id;
        var outline = (await service.GetAsync(run, id, default)).Story;
        var slides = outline.GetProperty("slides").EnumerateArray().ToList();
        var index = slides.FindIndex(s => s.GetProperty("kicker").GetString() == "Questions");
        opened.PendingSlides.ShouldContain(index + 1);
        slides[index].GetRawText().ShouldContain("Dismissed subtotal claim");
        if (regenerate)
            (await service.OpenSlideAsync(run, id, index + 1, default)).Deck.Story.GetProperty("slides")[index]
                .GetRawText().ShouldContain("Dismissed subtotal claim");

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.ReviewFindings.SingleAsync(f => f.RunId == run)).Status = ReviewFindingStatus.Dismissed;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        if (regenerate)
        {
            var rewritten = await service.RegenerateSlideAsync(run, id, index + 1, default);
            rewritten.Version.Version.ShouldBe(2);
            rewritten.Deck.SlideVersions!.Single(v => v.Version == 1).Content.GetRawText().ShouldContain("Dismissed subtotal claim");
        }
        else
        {
            var written = await service.OpenSlideAsync(run, id, index + 1, default);
            (written.Cached, written.ModelCalls).ShouldBe((false, 1));
        }

        var inputs = model.Requests.Last().Inputs.ToDictionary(i => i.Name, i => i.Body);
        inputs["deck.seeded-questions"].ShouldBe("none");
        inputs["deck.story"].ShouldNotContain("Dismissed subtotal claim");
        inputs["deck.story"].ShouldNotContain("worst verified finding");
        inputs["deck.story"].ShouldContain("no verified findings");
        var cached = await service.OpenSlideAsync(run, id, index + 1, default);
        (cached.Cached, cached.ModelCalls).ShouldBe((true, 0));
        var current = cached.Deck.Story.GetProperty("slides");
        current.GetArrayLength().ShouldBe(slides.Count);
        current[index].GetProperty("kicker").GetString().ShouldBe("Questions");
        current[index].GetRawText().ShouldNotContain("Dismissed subtotal claim");
        current[index].GetRawText().ShouldContain("No open questions");
        cached.Deck.Story.GetProperty("pr").GetRawText().ShouldContain("no verified findings");
        current[0].GetRawText().ShouldNotContain("worst verified finding");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Workflow_renames_preserve_decision_outputs_through_the_deck_iteration(bool reopenEarlier)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var model = new ScriptedCompletions();
        await using var services = Services(schema.ConnectionString, new(), model);
        await using var scope = services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ReviewDeckService>();
        var workflow = services.GetRequiredService<ReviewWorkflowService>().Default;
        var run = await SeedAsync(scope.ServiceProvider, (row, db) =>
        {
            Pin(row, db, workflow);
            row.Iterations.Single().HeadSha = row.Subject.HeadSha = "old";
            row.Nodes =
            [
                Output(1, 1, "categorise", ReviewNodeKind.Decision, new CategorisationOutcome("feature", 5, 1, 1, 1, 1, 1, ["billing"])),
                Selection(1, 2, Check("old", "Old policy")),
                Output(1, 3, "unrelated", ReviewNodeKind.Prompt, new SelectOutput("repo", [], [Check("fake", "Wrong producer")])),
            ];
        });
        var earlier = reopenEarlier ? await service.OpenAsync(run, default) : null;

        static string Rename(string id) => id is "categorise" or "select" ? id + "-new" : id;
        var graph = SelectOnSimpleChange(workflow);
        graph = graph with
        {
            Nodes = workflow.Nodes.Select(n => n with { Id = Rename(n.Id) }).ToList(),
            Edges = graph.Edges.Select(e => e with { From = Rename(e.From), To = Rename(e.To) }).ToList(),
            Sections = workflow.Sections.Select(s => s with { NodeIds = s.NodeIds.Select(Rename).ToList() }).ToList(),
        };
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var next = await db.ReviewRuns.Include(r => r.Subject).SingleAsync(r => r.Id == run);
        Pin(next, db, graph);
        next.Subject.HeadSha = "head";
        next.Round = 2;
        db.ReviewIterations.Add(new() { Id = Guid.NewGuid(), RunId = run, Iteration = 2, Round = 2, BaseSha = "base", HeadSha = "head", StartedAt = DateTime.UtcNow });
        var simple = SimpleChange(2, 4);
        var selection = Output(2, 5, "select-new", ReviewNodeKind.Decision, new SelectOutput("repo", [], [Check("new", "New policy")]));
        simple.RunId = selection.RunId = run;
        db.ReviewNodeExecutions.AddRange(simple, selection);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        if (earlier is not null)
        {
            var written = await service.OpenSlideAsync(run, earlier.Deck.Id, 1, default);
            written.Deck.Deck.Iteration.ShouldBe(1);
            model.Requests.Last().Inputs.Single(i => i.Name == "deck.checks").Body.ShouldBe("old [Major] Old policy");
            written.Deck.Story.GetProperty("slides")[0].GetRawText().ShouldContain("highest blast-radius score is 5");
        }
        else
        {
            (await service.OpenAsync(run, default)).Deck.Iteration.ShouldBe(2);
            var inputs = model.Requests.Single().Inputs.ToDictionary(i => i.Name, i => i.Body);
            inputs["deck.categorise"].ShouldContain("billing");
            inputs["deck.checks"].Split('\n').ShouldBe(["new [Major] New policy", "old [Major] Old policy"]);
        }
    }

    private static void Pin(ReviewRun run, AppDbContext db, WorkflowDefinition graph)
    {
        var revision = new ReviewWorkflowRevision { Id = Guid.NewGuid(), Name = graph.Name, Hash = graph.Hash(), CreatedAt = DateTime.UtcNow };
        revision.GraphJson = JsonSerializer.Serialize(ReviewWorkflowService.ToDto(graph, revision.Id), ReviewWorkflowService.GraphJsonOptions);
        db.ReviewWorkflowRevisions.Add(revision);
        run.WorkflowRevisionId = revision.Id;
        run.WorkflowHash = revision.Hash;
    }

    // A ready second iteration can select checks while skipping categorisation on its simple branch.
    private static WorkflowDefinition SelectOnSimpleChange(WorkflowDefinition workflow) => workflow with
    {
        Edges = workflow.Edges.Select(e => e.From == "simple-change" && e.Label == "simple" ? e with { To = "select" } : e).ToList(),
    };

    private static ReviewNodeExecution SimpleChange(int iteration, int sequence)
    {
        var simple = Output(iteration, sequence, "simple-change", ReviewNodeKind.Code, new { });
        simple.Outcome = "simple";
        return simple;
    }

    private static void StartSecondRound(ReviewRun run)
    {
        run.Iterations.Single().HeadSha = "old";
        run.Round = 2;
        run.Iterations.Add(new() { Id = Guid.NewGuid(), Iteration = 2, Round = 2, BaseSha = "base", HeadSha = "head", StartedAt = run.StartedAt });
    }

    private static CheckSelection Check(string id, string title, bool selected = true) =>
        new(id, title, "billing", ReviewSeverity.Major, 0.9, selected, "review");

    private static ReviewNodeExecution Selection(int round, int sequence, params CheckSelection[] checks) =>
        Output(round, sequence, "select", ReviewNodeKind.Decision, new SelectOutput("repo", [], checks));

    private static ReviewNodeExecution Output(int round, int sequence, string node, ReviewNodeKind kind, object value) => new()
    {
        Id = Guid.NewGuid(), Iteration = round, Sequence = sequence, NodeId = node, Kind = kind,
        Status = ReviewNodeStatus.Succeeded, OutputJson = ReviewWalk.ToJson(value),
    };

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
                : request.Inputs.Any(i => i.Name == "deck.slide" && i.Body.Contains("write: asks and questions"))
                ? """{"asks":[],"questions":[]}"""
                : """{"summary":{"headline":"Updated totals","why":"Round only after summing","risk":{"level":"low","reason":"local"}},"flows":[],"questions":[],"rollout":[]}""",
            new DecisionUsage(20, 10), 0.001m, "actual", new DecisionServedBy(options.ProviderId, "Http", ScriptedCompletions.Model)));

        return new ServiceCollection().AddLogging()
            .AddScoped(_ => new AppDbContext(TestDbFixture.CreateDbContextOptions(connection)))
            .AddScoped<IReviewStore, ReviewStore>()
            .AddScoped<IReviewServiceStore, ReviewServiceStore>()
            .AddScoped<ReviewService>()
            // ReviewService resolves the run's credentials since f25a4517b0 (CARD-2571 summary delivery).
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<ReviewCredentialKeys>()
            .AddSingleton<ReviewCredentialResolver>()
            .AddScoped<IReviewPollingStore, ReviewPollingStore>()
            .AddScoped<IReviewFindingSyncStore, ReviewFindingSyncStore>()
            .AddScoped(sp => new ReviewPublications(sp.GetRequiredService<IReviewPollingStore>(), sp.GetRequiredService<IReviewFindingSyncStore>(),
                sp.GetRequiredService<IUnitOfWork>(), sp.GetRequiredService<CodeHostRouter>(), sp.GetRequiredService<TimeProvider>(),
                NullLogger<ReviewPublications>.Instance))
            .AddScoped<ReviewIntake>()
            .AddSingleton<ReviewExecutorSignal>()
            .AddSingleton<IEventBus, MockEventBus>()
            .AddSingleton<IReviewTaskGateway, ReviewDelegationRunnerApiTests.ScriptedTaskGateway>()
            .AddScoped<IReviewWalkStore, ReviewWalkStore>()
            .AddScoped<IUnitOfWork, EfUnitOfWork>()
            .AddScoped<IRowLocks, EfRowLocks>()
            .AddScoped<IReviewDeckStore, ReviewDeckStore>()
            .AddScoped<IReviewUserPreferenceStore, ReviewUserPreferenceStore>()
            .AddScoped<ReviewDeckService>()
            .AddScoped<ReviewReadScope>()
            .AddSingleton(new ReviewViewer("dana", null, []))
            .AddSingleton(ReviewFileClassifier.Default)
            .AddSingleton<ReviewCheckCatalogue>()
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

    private static async Task<Guid> SeedAsync(IServiceProvider services, Action<ReviewRun, AppDbContext>? arrange = null)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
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
        };
        arrange?.Invoke(run, db);
        // Supply the current graph's readiness inputs when the case only arranges findings.
        var iteration = run.Iterations.Max(i => i.Iteration);
        var first = run.Nodes.FindIndex(n => n.Iteration == iteration);
        if (first < 0)
            first = run.Nodes.Count;
        if (!run.Nodes.Any(n => n.Iteration == iteration && n.NodeId == "select"))
            run.Nodes.Insert(first, Selection(iteration, 0));
        if (!run.Nodes.Any(n => n.Iteration == iteration && n.NodeId is "categorise" or "simple-change"))
            run.Nodes.Insert(first, Output(iteration, 0, "categorise", ReviewNodeKind.Decision,
                new CategorisationOutcome("bugfix", 1, 1, 1, 1, 1, 1, ["correctness"])));
        for (var i = 0; i < run.Nodes.Count; i++)
            run.Nodes[i].Sequence = i + 1;
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return run.Id;
    }
}
