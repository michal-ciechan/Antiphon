using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// Code host polling (design 8.5) against the real host, executor and Postgres, with the scripted
/// code host, decision model, reviewers and verifier of <see cref="ReviewEndToEndApiTests"/>. The test
/// drives <see cref="ReviewPoller.PollOnceAsync"/> pass by pass (the timer is off): an open PR gets a
/// run, a push gets a new iteration, a collaborator's comment gets one round with its steer, an
/// untrusted comment and a repeated comment get nothing, and a closed PR finishes the run.
/// </summary>
[Category("Integration")]
[NotInParallel("ReviewEndToEnd")]
[ClassDataSource<ReviewPollingApiTests.Factory>(Shared = SharedType.PerClass)]
public partial class ReviewPollingApiTests(ReviewPollingApiTests.Factory factory)
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(60);

    private static readonly string BaseSha = new('a', 40);
    private static readonly string HeadSha = new('b', 40);
    private static readonly string FixedHeadSha = new('c', 40);

    private const string Repo = "acme/widgets";
    private static readonly CodeHostRepositoryIdentity DefaultIdentity = new(new Uri("https://github.example/api/v3/"), 301);
    private const string MixedGroup = "concurrency+correctness+tests";
    private const string LeaseAnchor = "finally { _lock.Release(); }";

    private const string Diff = """
        diff --git a/src/Lease.cs b/src/Lease.cs
        --- a/src/Lease.cs
        +++ b/src/Lease.cs
        @@ -10,4 +10,6 @@ public sealed class Lease
             public async Task SaveAsync(CancellationToken ct)
             {
        -        await _db.SaveChangesAsync(ct);
        +        try { await _db.SaveChangesAsync(ct); }
        +        finally { _lock.Release(); }
        +        _released = true;
             }
        diff --git a/tests/LeaseTests.cs b/tests/LeaseTests.cs
        new file mode 100644
        --- /dev/null
        +++ b/tests/LeaseTests.cs
        @@ -0,0 +1,2 @@
        +// covers the release
        +public class LeaseTests { }
        """;

    private const string FixDiff = """
        diff --git a/src/Lease.cs b/src/Lease.cs
        --- a/src/Lease.cs
        +++ b/src/Lease.cs
        @@ -11,3 +11,3 @@ public sealed class Lease
             {
        -        finally { _lock.Release(); }
        +        finally { await _flush; _lock.Release(); }
             }
        """;

    private static readonly IReadOnlyList<CodeHostChangedFile> Files =
    [
        new("src/Lease.cs", CodeHostFileStatus.Modified, 3, 1),
        new("tests/LeaseTests.cs", CodeHostFileStatus.Added, 2, 0),
    ];

    private static readonly IReadOnlyList<CodeHostChangedFile> FixFiles = [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)];

    [Before(Test)]
    public async Task ResetAsync()
    {
        await factory.ResetAsync();
        // Later cases replace the fake's repository bindings. Retire the previous case's tracked runs
        // so reconciliation only reads PRs belonging to this case.
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var active = await db.ReviewRuns.Where(r => r.GitHubRepositoryKey != null
            && r.Status != ReviewRunStatus.Closed && r.Status != ReviewRunStatus.Merged).Select(r => r.Id).ToListAsync();
        foreach (var id in active)
        {
            using var response = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test case ended" });
            response.EnsureSuccessStatusCode();
        }
        var expired = DateTime.UtcNow.AddDays(-31);
        await db.ReviewRuns.Where(r => r.GitHubRepositoryKey != null && r.Status == ReviewRunStatus.Closed && r.UpdatedAt > expired)
            .ExecuteUpdateAsync(update => update.SetProperty(r => r.UpdatedAt, expired));
        factory.Services.GetRequiredService<ReviewTriggerSnapshot>().TrackingChanged();
        factory.Decisions.Reset();
        factory.Reviewer.Reset();
    }

    [Test]
    public async Task Polling_starts_runs_follows_pushes_acts_once_on_trusted_comments_and_finishes_closed_prs()
    {
        const int number = 301;
        const int skippedNumber = 302;
        const int draftNumber = 303;
        // The cases share a host and database, with separate repositories and pull requests.
        factory.Host.ContainsPullRequest = (target, candidate) =>
            target.Repo == Repo && candidate is number or skippedNumber or draftNumber;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Open(skippedNumber, "Spike: do not review", "dana", BaseSha, HeadSha, Files, Diff).Labels.Add("antiphon:skip");
        factory.Host.Open(draftNumber, "Draft: lease timeout", "dana", BaseSha, HeadSha, Files, Diff).IsDraft = true;
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();
        var poller = factory.Services.GetRequiredService<ReviewPoller>();

        // 1. The open PR gets a run; the skip-labelled PR and the draft do not.
        var repo = await PassAsync(poller);
        (repo.OpenPullRequests, repo.RunsStarted, repo.RunsRefreshed, repo.CommandsHandled).ShouldBe((3, 1, 0, 0));
        // The per-class database retains runs from other polling tests in this repository.
        var runs = await RunsByPrAsync(client, number, skippedNumber, draftNumber);
        runs.Keys.ToList().ShouldBe([number], "302 is labelled antiphon:skip and 303 is a draft");
        var id = runs[number];
        var run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
        Iteration(run, 1).GetProperty("trigger").GetString().ShouldBe("opened");

        // 2. Nothing moved: the pass refreshes nothing.
        repo = await PassAsync(poller);
        (repo.RunsStarted, repo.RunsRefreshed, repo.CommandsHandled).ShouldBe((0, 0, 0));

        // 3. The author pushes: the pass refreshes the run, which starts iteration 2 (round 2).
        factory.Decisions.Yes("still_present_f1", 0.9);
        pr.Push(FixedHeadSha, FixFiles, FixDiff);
        repo = await PassAsync(poller);
        (repo.RunsStarted, repo.RunsRefreshed).ShouldBe((0, 1));
        run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 2);
        var second = Iteration(run, 2);
        second.GetProperty("trigger").GetString().ShouldBe("push");
        second.GetProperty("round").GetInt32().ShouldBe(2);
        second.GetProperty("headSha").GetString().ShouldBe(FixedHeadSha);

        // 4. A collaborator asks for a round with a steer; a NONE user's recheck is ignored.
        factory.Host.Comment(number, "9001", "lee", "COLLABORATOR", "/antiphon review focus on X");
        factory.Host.Comment(number, "9002", "mallory", "NONE", "/antiphon recheck");
        repo = await PassAsync(poller);
        (repo.RunsStarted, repo.RunsRefreshed, repo.CommandsHandled).ShouldBe((0, 0, 1));
        run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 3);
        var third = Iteration(run, 3);
        third.GetProperty("trigger").GetString().ShouldBe("recheck");
        third.GetProperty("round").GetInt32().ShouldBe(2, "a requested round re-reviews in the same round");
        var wait = Node(run, 2, "await-fixes");
        wait.GetProperty("outcome").GetString().ShouldBe("recheck");
        wait.GetProperty("summary").GetString()!.ShouldContain("requested by lee (comment:9001)");
        factory.Reviewer.Requests.ShouldContain(r => r.Pack.Contains("Human steer: focus on X"), "the steer reaches the reviewers");
        pr.Read(p => p.Reactions.ToList()).ShouldBe([("9001", "eyes")], "only the trusted comment is acknowledged");
        pr.Read(p => p.ConversationReplies.ToList()).ShouldBeEmpty("GitHub #234: the reaction and the status answer an accepted command");

        // 5. The same comments on the next pass, and after a restart (a new poller), are not acted on again.
        repo = await PassAsync(poller);
        repo.CommandsHandled.ShouldBe(0);
        var listed = factory.Host.CommentListings.Count;
        var restarted = ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services);
        repo = await PassAsync(restarted);
        (repo.RunsStarted, repo.RunsRefreshed, repo.CommandsHandled).ShouldBe((0, 0, 0));
        // CARD-2412: the pass's thread sync also lists the comments since the run's findings; the command listing is the earliest.
        factory.Host.CommentListings.Skip(listed).Min().ShouldBeLessThan(DateTime.UtcNow.AddMinutes(-15), "a new poller looks back two intervals");
        run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
        run.GetProperty("iterations").GetArrayLength().ShouldBe(3);
        pr.Read(p => p.ConversationReplies.Count).ShouldBe(0, "an accepted command without a comment is not resent");

        // 6. The PR is closed: the next pass finishes the run.
        pr.Close();
        repo = await PassAsync(poller);
        repo.RunsRefreshed.ShouldBe(1);
        run = await WaitForAsync(client, id, "Closed", iterations: 3);
        run.GetProperty("stage").GetString().ShouldBe("Done");

        // The polling endpoint reports the last pass.
        var polling = await client.GetFromJsonAsync<JsonElement>("/api/review-polling");
        polling.GetProperty("enabled").GetBoolean().ShouldBeFalse();
        polling.GetProperty("intervalSeconds").GetInt32().ShouldBe(600);
        polling.GetProperty("commandPrefix").GetString().ShouldBe("/antiphon");
        var last = polling.GetProperty("lastPass");
        last.GetProperty("ok").GetBoolean().ShouldBeTrue();
        last.GetProperty("repos").EnumerateArray().Single().GetProperty("runsRefreshed").GetInt32().ShouldBe(1);
    }

    [Test]
    public async Task Colliding_comment_ids_keep_independent_work_and_replies_after_a_poller_restart()
    {
        const string firstRepo = "acme/first-widgets";
        const string secondRepo = "acme/second-widgets";
        const int firstNumber = 701;
        const int secondNumber = 702;
        const string openingComment = "741";
        const string followUpComment = "742";
        var settings = factory.Services.GetRequiredService<IOptions<ReviewPollingSettings>>().Value;
        var original = settings.Repos;
        // GitHub #234: these check that an accepted command's reply is posted exactly once, so the reply is turned back on.
        settings.AcknowledgeSuccessWithComment = true;
        var first = factory.Host.Open(firstNumber, "First review", "tester", BaseSha, HeadSha, Files, Diff);
        var second = factory.Host.Open(secondNumber, "Second review", "tester", BaseSha, HeadSha, Files, Diff);
        first.Labels.Add("antiphon:skip");
        second.Labels.Add("antiphon:skip");
        var firstIdentity = new CodeHostRepositoryIdentity(new Uri("https://first.example/api/v3/"), 51);
        var secondIdentity = new CodeHostRepositoryIdentity(new Uri("https://second.example/api/v3/"), 51);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == firstRepo ? firstIdentity : secondIdentity;
        factory.Host.ContainsPullRequest = (target, number) => number == (target.Repo == firstRepo ? firstNumber : secondNumber);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        foreach (var number in new[] { firstNumber, secondNumber })
            factory.Reviewer.Script(number, 1, MixedGroup,
                new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Incomplete flush",
                    "The release runs while the save's flush is still pending."));

        using var client = factory.CreateClient();
        try
        {
            var firstRun = await PollCommandAsync(firstRepo, firstNumber, openingComment, "first fixture", iterations: 1);
            var secondRun = await PollCommandAsync(secondRepo, secondNumber, openingComment, "second fixture", iterations: 1);
            firstRun.GetProperty("id").GetGuid().ShouldNotBe(secondRun.GetProperty("id").GetGuid());
            Iteration(firstRun, 1).GetProperty("trigger").GetString().ShouldBe(ReviewCommand.Marker(openingComment));
            Iteration(secondRun, 1).GetProperty("trigger").GetString().ShouldBe(ReviewCommand.Marker(openingComment));

            firstRun = await PollCommandAsync(firstRepo, firstNumber, followUpComment, "first follow-up", iterations: 2);
            secondRun = await PollCommandAsync(secondRepo, secondNumber, followUpComment, "second follow-up", iterations: 2);
            Node(firstRun, 1, "await-fixes").GetProperty("summary").GetString()!.ShouldContain(ReviewCommand.Marker(followUpComment));
            Node(secondRun, 1, "await-fixes").GetProperty("summary").GetString()!.ShouldContain(ReviewCommand.Marker(followUpComment));

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var firstId = firstRun.GetProperty("id").GetGuid();
            var secondId = secondRun.GetProperty("id").GetGuid();
            var keys = await db.ReviewRuns.Where(run => run.Id == firstId || run.Id == secondId)
                .Select(run => new { run.Id, run.Subject.ProviderRepositoryKey })
                .ToDictionaryAsync(run => run.Id, run => run.ProviderRepositoryKey);
            keys[firstId].ShouldBe(firstIdentity.Key);
            keys[secondId].ShouldBe(secondIdentity.Key);
            factory.Reviewer.Requests.ShouldContain(request => request.RunId == firstId && request.Pack.Contains("first fixture"));
            factory.Reviewer.Requests.ShouldContain(request => request.RunId == secondId && request.Pack.Contains("second fixture"));

            foreach (var pr in new[] { first, second })
            {
                pr.Read(value => value.Reactions.ToArray()).ShouldBe([(openingComment, "eyes"), (followUpComment, "eyes")]);
                var replies = pr.Read(value => value.ConversationReplies.ToArray());
                replies.Length.ShouldBe(2);
                replies[0].ShouldContain(ReviewCommand.AnswerTag(openingComment));
                replies[1].ShouldContain(ReviewCommand.AnswerTag(followUpComment));
            }
        }
        finally
        {
            settings.Repos = original;
            settings.AcknowledgeSuccessWithComment = false;
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.ContainsPullRequest = null;
        }

        async Task<JsonElement> PollCommandAsync(string repo, int number, string commentId, string steer, int iterations)
        {
            settings.Repos = [new ReviewPollingRepo { Repo = repo }];
            factory.Host.Comment(number, commentId, "tester", "COLLABORATOR", "/antiphon review " + steer);
            var poller = ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services);
            var result = await poller.PollOnceAsync("test", CancellationToken.None);
            result.Ok.ShouldBeTrue();
            var pass = result.Repos.Single(r => r.Repo == repo);
            (pass.CommandsHandled, pass.RunsStarted).ShouldBe((1, iterations == 1 ? 1 : 0));
            var runs = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs?repo={Uri.EscapeDataString(repo)}"))
                .GetProperty("items").EnumerateArray().ToArray();
            var run = runs.Single(item => item.GetProperty("subject").GetProperty("prNumber") is
                { ValueKind: JsonValueKind.Number } pr && pr.GetInt32() == number);
            var id = run.GetProperty("id").GetString()!;
            return await WaitForAsync(client, id, "AwaitingFixes", iterations);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Renamed_repository_aliases_handle_one_command(bool separateServers)
    {
        const string oldName = "acme/old-widgets";
        const string newName = "acme/renamed-widgets";
        var number = separateServers ? 753 : 751;
        var commentId = separateServers ? "754" : "752";
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 751);
        var oldAlias = new ReviewPollingRepo { Repo = oldName };
        var newAlias = new ReviewPollingRepo { Repo = newName };
        var settings = factory.Services.GetRequiredService<IOptions<ReviewPollingSettings>>().Value;
        var original = settings.Repos;
        // GitHub #234: these check that an accepted command's reply is posted exactly once, so the reply is turned back on.
        settings.AcknowledgeSuccessWithComment = true;
        var pr = factory.Host.Open(number, "Renamed repository", "tester", BaseSha, HeadSha, Files, Diff);
        pr.Labels.Add("antiphon:skip");
        factory.Host.Comment(number, commentId, "tester", "COLLABORATOR", "/antiphon review");

        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var firstClaimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newAliasEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalIdentity = factory.Host.RepositoryIdentity;
        settings.Repos = [oldAlias, newAlias];
        factory.Host.RepositoryIdentity = _ => identity;
        factory.Host.ContainsPullRequest = (_, candidate) => candidate == number;
        factory.Host.BeforeListOpen = (target, _) =>
        {
            if (target.Repo == newName)
                newAliasEntered.TrySetResult();
            return Task.CompletedTask;
        };
        factory.Host.BeforeReaction = async (target, token) =>
        {
            if (target.Repo == oldName)
            {
                firstClaimed.TrySetResult();
                await releaseFirst.Task.WaitAsync(token);
            }
        };

        var first = ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services);
        var second = separateServers
            ? ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services, new ReviewPollingState())
            : first;
        var firstPass = first.PollOnceAsync("old-name", new Dictionary<ReviewPollingRepo, string> { [oldAlias] = identity.Key }, ct);
        Task<ReviewPollingPassDto>? secondPass = null;
        try
        {
            await firstClaimed.Task.WaitAsync(ct);
            secondPass = second.PollOnceAsync("new-name", new Dictionary<ReviewPollingRepo, string> { [newAlias] = identity.Key }, ct);
            if (separateServers)
                await newAliasEntered.Task.WaitAsync(ct);
            var enteredBeforeRelease = newAliasEntered.Task.IsCompleted;
            releaseFirst.TrySetResult();

            var passes = await Task.WhenAll(firstPass, secondPass);
            enteredBeforeRelease.ShouldBe(separateServers, "aliases in one server share admission before the provider listing");
            passes.ShouldAllBe(pass => pass.Ok);
            passes.Sum(pass => pass.Repos.Single().CommandsHandled).ShouldBe(1);
            pr.Read(p => p.Reactions.ToArray()).ShouldBe([(commentId, "eyes")]);
            pr.Read(p => p.ConversationReplies.Single()).ShouldContain(ReviewCommand.AnswerTag(commentId));

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var triggers = await db.ReviewRuns
                .Where(run => run.Subject.Host == ReviewHost.GitHub && run.Subject.ProviderRepositoryKey == identity.Key)
                .SelectMany(run => run.Iterations).Select(iteration => iteration.Trigger).ToListAsync(ct);
            triggers.Count(trigger => trigger == ReviewCommand.Marker(commentId)).ShouldBe(1);
            (await db.Set<ReviewPollingCommandClaim>().CountAsync(
                claim => claim.RepositoryKey == identity.Key && claim.CommentId == commentId, ct)).ShouldBe(1);
        }
        finally
        {
            releaseFirst.TrySetResult();
            try
            {
                await firstPass;
                if (secondPass is not null)
                    await secondPass;
            }
            finally
            {
                settings.Repos = original;
                settings.AcknowledgeSuccessWithComment = false;
                factory.Host.RepositoryIdentity = originalIdentity;
                factory.Host.ContainsPullRequest = null;
                factory.Host.BeforeListOpen = null;
                factory.Host.BeforeReaction = null;
            }
        }
    }

    /// <summary>
    /// Two servers race one command. The second blocks on the first server's claim row. The first
    /// server's claim connection is then killed while its review write is in flight, so the second
    /// takes the claim and finds no marker. The first write is then let go before the second writes.
    /// Exactly one run and one reply survive.
    /// </summary>
    [Test]
    public async Task Lost_claim_connection_during_the_review_write_keeps_one_durable_run()
    {
        const string repo = "acme/claim-loss-widgets";
        const int number = 761;
        const string commentId = "762";
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 761);
        var alias = new ReviewPollingRepo { Repo = repo };
        var settings = factory.Services.GetRequiredService<IOptions<ReviewPollingSettings>>().Value;
        var original = settings.Repos;
        // GitHub #234: these check that an accepted command's reply is posted exactly once, so the reply is turned back on.
        settings.AcknowledgeSuccessWithComment = true;
        var pr = factory.Host.Open(number, "Claim loss", "tester", BaseSha, HeadSha, Files, Diff);
        pr.Labels.Add("antiphon:skip");
        factory.Host.Comment(number, commentId, "tester", "COLLABORATOR", "/antiphon review");
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Incomplete flush",
                "The release runs while the save's flush is still pending."));

        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var firstWriting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWriting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var originalIdentity = factory.Host.RepositoryIdentity;
        settings.Repos = [alias];
        factory.Host.RepositoryIdentity = _ => identity;
        factory.Host.ContainsPullRequest = (_, candidate) => candidate == number;
        factory.Host.BeforeGetPullRequest = async (target, token) =>
        {
            if (target.Repo != repo || target.PrNumber != number)
                return;
            switch (Interlocked.Increment(ref reads))
            {
                case 1:
                    firstWriting.TrySetResult();
                    await releaseFirst.Task.WaitAsync(token);
                    break;
                case 2:
                    secondWriting.TrySetResult();
                    await releaseSecond.Task.WaitAsync(token);
                    break;
            }
        };

        string connectionString;
        await using (var scope = factory.Services.CreateAsyncScope())
            connectionString = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetConnectionString()!;
        var grants = new Dictionary<ReviewPollingRepo, string> { [alias] = identity.Key };
        var first = ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services, new ReviewPollingState());
        var second = ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services, new ReviewPollingState());
        var firstPass = first.PollOnceAsync("first-server", grants, ct);
        Task<ReviewPollingPassDto>? secondPass = null;
        try
        {
            // The first server holds the claim and is inside its review write.
            await firstWriting.Task.WaitAsync(ct);
            secondPass = second.PollOnceAsync("second-server", grants, ct);

            // The second server is blocked on the first server's claim row: that backend holds the claim.
            await using var admin = new Npgsql.NpgsqlConnection(connectionString);
            await admin.OpenAsync(ct);
            var claimHolder = await ClaimHolderAsync(admin, ct);
            await using (var kill = new Npgsql.NpgsqlCommand("SELECT pg_terminate_backend(@pid)", admin))
            {
                kill.Parameters.AddWithValue("pid", claimHolder);
                ((bool)(await kill.ExecuteScalarAsync(ct))!).ShouldBeTrue();
            }

            // The second server now owns the claim, saw no marker and no run, and is inside its own write.
            await secondWriting.Task.WaitAsync(ct);
            releaseFirst.TrySetResult();
            var firstResult = await firstPass;
            releaseSecond.TrySetResult();
            var secondResult = await secondPass;
            secondResult.Ok.ShouldBeTrue(secondResult.Repos.Single().Error);

            await using var check = factory.Services.CreateAsyncScope();
            var db = check.ServiceProvider.GetRequiredService<AppDbContext>();
            var runs = await db.ReviewRuns.AsNoTracking()
                .Where(run => run.Subject.Host == ReviewHost.GitHub && run.Subject.ProviderRepositoryKey == identity.Key
                    && run.Subject.PrNumber == number)
                .Select(run => new { run.Id, Triggers = run.Iterations.Select(iteration => iteration.Trigger).ToList() })
                .ToListAsync(ct);
            runs.Count.ShouldBe(1, $"the lost claim must not leave a second durable run (first pass error: {firstResult.Repos.Single().Error})");
            runs.Single().Triggers.ShouldBe([ReviewCommand.Marker(commentId)]);
            pr.Read(p => p.ConversationReplies.Count(reply => reply.Contains(ReviewCommand.AnswerTag(commentId)))).ShouldBe(1);
            (await db.Set<ReviewPollingCommandClaim>().CountAsync(
                claim => claim.RepositoryKey == identity.Key && claim.CommentId == commentId, ct)).ShouldBe(1);
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            try
            {
                await firstPass;
                if (secondPass is not null)
                    await secondPass;
            }
            finally
            {
                settings.Repos = original;
                settings.AcknowledgeSuccessWithComment = false;
                factory.Host.RepositoryIdentity = originalIdentity;
                factory.Host.ContainsPullRequest = null;
                factory.Host.BeforeGetPullRequest = null;
            }
        }

        static async Task<int> ClaimHolderAsync(Npgsql.NpgsqlConnection admin, CancellationToken token)
        {
            while (true)
            {
                await using var probe = new Npgsql.NpgsqlCommand("""
                    SELECT pg_blocking_pids(a.pid)
                    FROM pg_stat_activity a
                    WHERE a.datname = current_database() AND a.wait_event_type = 'Lock'
                      AND a.query LIKE '%ReviewPollingCommandClaims%'
                    """, admin);
                if (await probe.ExecuteScalarAsync(token) is int[] { Length: 1 } holders)
                    return holders[0];
                await Task.Delay(50, token);
            }
        }
    }

    /// <summary>
    /// GH-56 S1 (D-4): an accepted command whose reply is lost after its claim and review work
    /// committed. A restarted poller whose slug now names a replacement repository sends nothing to
    /// it; the next restart under the original identity sends the stored reply once and never runs the
    /// command again.
    /// </summary>
    [Test]
    public async Task Unanswered_accepted_command_is_acknowledged_once_after_restart()
    {
        const string repo = "acme/ack-widgets";
        const int number = 771;
        const string commentId = "772";
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 771);
        var replacement = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 779);
        var settings = factory.Services.GetRequiredService<IOptions<ReviewPollingSettings>>().Value;
        var original = settings.Repos;
        // GitHub #234: these check that an accepted command's reply is posted exactly once, so the reply is turned back on.
        settings.AcknowledgeSuccessWithComment = true;
        var pr = factory.Host.Open(number, "Acknowledge once", "tester", BaseSha, HeadSha, Files, Diff);
        pr.Labels.Add("antiphon:skip");
        factory.Host.Comment(number, commentId, "tester", "COLLABORATOR", "/antiphon review");
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Incomplete flush",
                "The release runs while the save's flush is still pending."));

        var current = identity;
        var lostReplies = 1;
        var originalIdentity = factory.Host.RepositoryIdentity;
        settings.Repos = [new ReviewPollingRepo { Repo = repo }];
        factory.Host.RepositoryIdentity = target => target.Repository ?? current;
        factory.Host.ContainsPullRequest = (target, candidate) => candidate == number && target.Repository == identity;
        factory.Host.BeforeConversationReply = (target, _) => target.PrNumber == number && Interlocked.Exchange(ref lostReplies, 0) == 1
            ? throw new CodeHostException(CodeHostFailureKind.Unavailable, "fixture: the reply was lost")
            : Task.CompletedTask;
        using var client = factory.CreateClient();
        try
        {
            // 1. The command is accepted and its run committed, but the reply is lost.
            var first = await PassAsync(ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services, new ReviewPollingState()));
            (first.CommandsHandled, first.RunsStarted).ShouldBe((1, 1));
            lostReplies.ShouldBe(0, "the reply was attempted once and lost");
            var runId = (await RunIdsAsync()).ShouldHaveSingleItem();
            await WaitForAsync(client, runId.ToString(), "AwaitingFixes", iterations: 1);

            // 2. After a restart the slug names a replacement repository: nothing is sent to it.
            current = replacement;
            var replacementPoller = ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services, new ReviewPollingState());
            var replaced = await replacementPoller.PollOnceAsync("test", default);
            replaced.Ok.ShouldBeTrue();
            replaced.Repos.Sum(r => r.CommandsHandled).ShouldBe(0);
            replaced.Repos.Sum(r => r.RunsRefreshed).ShouldBe(1, "the original PR remains tracked by its identity");

            // 3. The original identity again: the stored reply is sent once; the command is not run again.
            current = identity;
            var restarted = await PassAsync(ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services, new ReviewPollingState()));
            (restarted.CommandsHandled, restarted.RunsStarted).ShouldBe((0, 0));
            await PassAsync(ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services, new ReviewPollingState()));

            var tagged = factory.Host.ConversationReplyTargets
                .Where(reply => reply.Pr == number && reply.Body.Contains(ReviewCommand.AnswerTag(commentId))).ToList();
            tagged.Count.ShouldBe(1, "the accepted command is acknowledged exactly once after the restart");
            tagged.Single().Repository.ShouldBe(identity);
            tagged.Single().Body.ShouldStartWith("Review started, round 1 queued.");
            factory.Host.ConversationReplyTargets.Count(reply => reply.Repository == replacement)
                .ShouldBe(0, "no reply goes to the replacement repository");
            (await RunIdsAsync()).ShouldBe([runId], "the restart resends the reply, never the command");
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{runId}");
            run.GetProperty("iterations").GetArrayLength().ShouldBe(1);
        }
        finally
        {
            settings.Repos = original;
            settings.AcknowledgeSuccessWithComment = false;
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.ContainsPullRequest = null;
            factory.Host.BeforeConversationReply = null;
        }

        async Task<List<Guid>> RunIdsAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.ReviewRuns.AsNoTracking()
                .Where(run => run.Subject.Host == ReviewHost.GitHub && run.Subject.ProviderRepositoryKey == identity.Key
                    && run.Subject.PrNumber == number)
                .Select(run => run.Id).ToListAsync();
        }
    }

    /// <summary>One pass; it must succeed for the one configured repo.</summary>
    private static async Task<ReviewPollingRepoPassDto> PassAsync(ReviewPoller poller)
    {
        var pass = await poller.PollOnceAsync("test", CancellationToken.None);
        var repo = pass.Repos.ShouldHaveSingleItem();
        repo.Error.ShouldBeNull();
        pass.Ok.ShouldBeTrue();
        return repo;
    }

    private static Task<Dictionary<int, string>> RunsByPrAsync(HttpClient client, params int[] pullRequests) =>
        RunsByPrInRepoAsync(client, Repo, pullRequests);

    private static async Task<Dictionary<int, string>> RunsByPrInRepoAsync(HttpClient client, string repo, params int[] pullRequests) =>
        (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs?repo={Uri.EscapeDataString(repo)}")).GetProperty("items").EnumerateArray()
        .Select(r => (Number: r.GetProperty("subject").GetProperty("prNumber").GetInt32(), Id: r.GetProperty("id").GetString()!))
        .Where(r => pullRequests.Contains(r.Number))
        .ToDictionary(r => r.Number, r => r.Id);

    /// <summary>Polls the run until it reaches <paramref name="status"/> with <paramref name="iterations"/> iterations; a Failed run fails the test.</summary>
    private static async Task<JsonElement> WaitForAsync(HttpClient client, string id, string status, int iterations)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (true)
        {
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            var current = run.GetProperty("status").GetString();
            var count = run.GetProperty("iterations").GetArrayLength();
            if (current == status && count == iterations)
                return run;
            if (current == "Failed")
                throw new InvalidOperationException($"Run {id} failed while waiting for {status}: {run}");
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Run {id} did not reach {status} with {iterations} iterations within {StepTimeout}; it is {current} with {count}: {run}");
            await Task.Delay(100);
        }
    }

    private static JsonElement Iteration(JsonElement run, int iteration) =>
        run.GetProperty("iterations").EnumerateArray().Single(i => i.GetProperty("iteration").GetInt32() == iteration);

    private static JsonElement Node(JsonElement run, int iteration, string nodeId) =>
        run.GetProperty("nodes").EnumerateArray()
            .Last(n => n.GetProperty("iteration").GetInt32() == iteration && n.GetProperty("nodeId").GetString() == nodeId
                && n.GetProperty("itemKey").ValueKind == JsonValueKind.Null);

    /// <summary>The real host with the code host, decision model, reviewers and verifier scripted, and polling configured but its timer off.</summary>
    public class Factory : AntiphonWebAppFactory
    {
        public ScriptedCodeHost Host { get; } = new() { RepositoryIdentity = _ => DefaultIdentity };
        public ScriptedDecisions Decisions { get; } = new();
        public ScriptedReviewer Reviewer { get; } = new();
        public ScriptedCompletions Completions { get; } = new();

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            var messaging = new FakeAntiphonMessagingClient();
            services.RemoveAll<IAntiphonMessagingProducer>();
            services.RemoveAll<IAntiphonMessagingConsumer>();
            services.AddSingleton<IAntiphonMessagingProducer>(messaging);
            services.AddSingleton<IAntiphonMessagingConsumer>(messaging);
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.RemoveAll<IReviewRepoAccess>();
            services.AddSingleton<IReviewRepoAccess>(new RequestPermissions());
            services.RemoveAll<IDecisionModel>();
            services.AddSingleton<IDecisionModel>(Decisions);
            services.RemoveAll<IReviewAgentRunner>();
            services.AddSingleton<IReviewAgentRunner>(Reviewer);
            services.RemoveAll<ICompletionModel>();
            services.AddSingleton<ICompletionModel>(Completions);
            // GitHub #303: the cap notice tests drive the pass themselves, at a fake time.
            foreach (var capPass in services.Where(d => d.ImplementationType == typeof(Antiphon.Server.Application.Review.Caps.ReviewCapScheduler)).ToList())
                services.Remove(capPass);
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.AllowViewerHeader = true;
                s.DefaultViewerLogin = "ops";
            });
            services.PostConfigure<ReviewCompletionSettings>(s =>
            {
                s.Providers["scripted-verifier"] = new ReviewCompletionProvider { Dialect = "scripted", Model = ScriptedCompletions.Model };
                s.Chains["completions-cheap"] = [new ReviewDecisionChainEntry { Provider = "scripted-verifier" }];
            });
            services.PostConfigure<ReviewExecutorSettings>(s => s.PollSeconds = 1);
            services.PostConfigure<ReviewCodeHostSettings>(s => s.Hosts["github"].BaseUrl = DefaultIdentity.Issuer.AbsoluteUri);
            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(
                new Antiphon.Server.Application.Core.ReviewTriggerRuleSettings { UpdateDebounceSeconds = 0 }));
            services.PostConfigure<ReviewTriggerSettings>(s => s.Kafka.Enabled = false);
            services.PostConfigure<ReviewKafkaEventSettings>(s => s.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(s =>
            {
                s.Enabled = false;
                s.IntervalSeconds = 600;
                // CARD-2535 D-7: only a test's own refresher, on a fake clock, reads the runs waiting on checks.
                s.ChecksRefreshSeconds = 0;
                s.Repos = [new ReviewPollingRepo { Repo = Repo }];
            });
        }
    }
}
