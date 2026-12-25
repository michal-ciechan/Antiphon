using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    /// <summary>
    /// GitHub #334 through the webhook receiver: a clean round whose category needs a person parks at the approval gate; a member approves
    /// the reviewed head on GitHub and the <c>pull_request_review</c> event decides the gate as them (approved on GitHub, the review named on
    /// the PR and in <c>antiphon/approval</c>), and the trigger decisions list the approval as its own row, not folded into the head's
    /// UpdateRun.
    /// </summary>
    [Test]
    public async Task GH334_a_github_approval_of_the_reviewed_head_decides_the_open_gate_and_is_its_own_trigger_decision()
    {
        const int number = 3341;
        const string head = "3341334133413341334133413341334133413341";
        using var harness = HostApprovalHarness(number);
        var pr = factory.Host.Open(number, "Name the lease holder", "dana", BaseSha, head, Files, Diff);
        using var client = factory.CreateClient();
        string? id = null;
        try
        {
            id = await StartGatedAsync(client, number, new { humanRequiredCategories = new[] { "bugfix" }, acceptHostApproval = "approve" });
            await WaitForAsync(client, id, "AtGate", iterations: 1);
            pr.Read(p => p.ConversationReplies.ToList()).ShouldContain(c => c.Contains("A human approval is still required"));

            factory.Host.Approval("lee", DateTime.UtcNow, head, "93401", "MEMBER", number);
            await harness.SendAsync(ReviewEvent(number, head, "submitted", "approved", "93401", "lee"));

            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            var gate = run.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "ApprovalGate");
            (gate.GetProperty("status").GetString(), gate.GetProperty("decision").GetString(), gate.GetProperty("decidedBy").GetString())
                .ShouldBe(("Done", "Approve", "lee"));
            var seen = gate.GetProperty("hostApproval");
            (seen.GetProperty("login").GetString(), seen.GetProperty("reviewId").GetString(), seen.GetProperty("action").GetString())
                .ShouldBe(("lee", "93401", "approved"));
            pr.Read(p => p.ConversationReplies.ToList())
                .ShouldContain(c => c.Contains("approval gate decided: approved by lee on GitHub (review 93401)."));
            await WaitForStatusAsync(pr, head, "Approved by lee on GitHub (review 93401)");

            var decisions = await client.GetFromJsonAsync<JsonElement>($"/api/review-triggers/decisions?pr={number}&limit=50");
            var approval = decisions.EnumerateArray().Single(d => d.GetProperty("event").GetString() == "Approval");
            approval.GetProperty("result").GetString().ShouldBe("UpdateRun");
            approval.GetProperty("reason").GetString().ShouldNotBeNull().ShouldContain("approved on GitHub by lee at `3341334` (review 93401): approves gate");
        }
        finally
        {
            await CloseHostApprovalRunAsync(client, id);
        }
    }

    /// <summary>
    /// GitHub #334: a member approved an earlier head on GitHub and the commits since touch no file with an open finding (a base merge, here
    /// a README edit). When the round's approval gate opens it takes that approval: no "a human approval is still required" summary, the
    /// gate is recorded as approved by them (carried forward) and the run follows the approve edge.
    /// </summary>
    [Test]
    public async Task GH334_a_gate_that_opens_after_an_approval_of_an_earlier_head_with_clean_commits_since_takes_it_without_asking()
    {
        const int number = 3342;
        const string earlier = "3342000033420000334200003342000033420000";
        const string head = "3342334233423342334233423342334233423342";
        using var harness = HostApprovalHarness(number);
        var pr = factory.Host.Open(number, "Rename the lease holder", "dana", BaseSha, head, Files, Diff);
        factory.Host.Approval("lee", DateTime.UtcNow.AddHours(-2), earlier, "93402", "MEMBER", number);
        factory.Host.PrComparisons[(Repo, earlier, head)] = new CodeHostComparison(earlier, head, earlier, AheadBy: 2, BehindBy: 0,
            [new CodeHostChangedFile("README.md", CodeHostFileStatus.Modified, 2, 0)]);
        using var client = factory.CreateClient();
        string? id = null;
        try
        {
            id = await StartGatedAsync(client, number, new { humanRequiredCategories = new[] { "bugfix" }, acceptHostApproval = "approve" });
            await WaitForStatusAsync(pr, head, "Approved by lee on GitHub (review 93402)");

            var replies = pr.Read(p => p.ConversationReplies.ToList());
            replies.ShouldNotContain(c => c.Contains("A human approval is still required"));
            var decided = replies.Where(c => c.Contains("approval gate decided: approved by lee on GitHub (review 93402).")).ToList().ShouldHaveSingleItem();
            decided.ShouldContain("the 2 commits since hold no open finding");
            decided.ShouldContain("A person was needed because:");
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            var gate = run.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "ApprovalGate");
            (gate.GetProperty("decidedBy").GetString(), gate.GetProperty("hostApproval").GetProperty("action").GetString()).ShouldBe(("lee", "carried"));
        }
        finally
        {
            factory.Host.PrComparisons.TryRemove((Repo, earlier, head), out _);
            await CloseHostApprovalRunAsync(client, id);
        }
    }

    /// <summary>
    /// GitHub #334, AcceptHostApproval <c>flag</c> (unset: the default, GitHub #333): the approval is shown on the open gate and said on the PR, and the gate still waits for a
    /// decision; when the review is dismissed the gate says so. Each event is its own trigger decision.
    /// </summary>
    [Test]
    public async Task GH334_flag_mode_shows_the_approval_on_the_open_gate_and_a_dismissal_marks_it()
    {
        const int number = 3343;
        const string head = "3343334333433343334333433343334333433343";
        using var harness = HostApprovalHarness(number);
        var pr = factory.Host.Open(number, "Document the lease holder", "dana", BaseSha, head, Files, Diff);
        using var client = factory.CreateClient();
        string? id = null;
        try
        {
            id = await StartGatedAsync(client, number, new { humanRequiredCategories = new[] { "bugfix" } });
            await WaitForAsync(client, id, "AtGate", iterations: 1);

            factory.Host.Approval("lee", DateTime.UtcNow, head, "93403", "MEMBER", number);
            await harness.SendAsync(ReviewEvent(number, head, "submitted", "approved", "93403", "lee"));
            var run = await WaitForAsync(client, id, "AtGate", iterations: 1);
            var gate = run.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "ApprovalGate");
            gate.GetProperty("status").GetString().ShouldNotBe("Done");
            gate.GetProperty("hostApproval").GetProperty("action").GetString().ShouldBe("flagged");
            pr.Read(p => p.ConversationReplies.ToList()).ShouldContain(c =>
                c.Contains("Already approved on GitHub by lee at `3343334` (review 93403). The gate stays open: Review:Policy:AcceptHostApproval is flag."));

            factory.Host.RemoveApproval("93403");
            await harness.SendAsync(ReviewEvent(number, head, "dismissed", "dismissed", "93403", "lee"));
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            gate = run.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "ApprovalGate");
            gate.GetProperty("hostApproval").GetProperty("dismissedAt").ValueKind.ShouldBe(JsonValueKind.String);
            pr.Read(p => p.ConversationReplies.ToList()).ShouldContain(c => c.Contains("that review was dismissed. The gate stays open."));

            var decisions = await client.GetFromJsonAsync<JsonElement>($"/api/review-triggers/decisions?pr={number}&limit=50");
            decisions.EnumerateArray().Count(d => d.GetProperty("event").GetString() == "Approval").ShouldBe(2);
        }
        finally
        {
            await CloseHostApprovalRunAsync(client, id);
        }
    }

    [Test]
    public Task C2597_Owner_at_open_gate() => WithGateAsync(25971, "@LeE", async g =>
    {
        await g.SubmitAsync("711", "omar");
        await g.IgnoredAsync("711");
        g.List("713", "lee", "NONE");
        await g.SendAsync("712", "lee", "NONE");
        await g.IgnoredAsync("712");
        var allowed = g.Gate.GetProperty("allowedDecisions").EnumerateArray().Select(d => d.GetString()).ToArray();
        allowed.ShouldContain("Approve");
        allowed.ShouldContain("Close");
        await g.SendAsync("713", "lee", "NONE");
        await g.ApprovedAsync("713", "lee");
        (await g.AuditAsync("713", "UpdateRun")).ShouldContain("approves gate");
    });

    [Test]
    public Task C2597_Older_event_only_flags() => WithGateAsync(25972, null, async g =>
    {
        var earlier = g.Sha('a');
        g.Compare(earlier, g.Head);
        await g.SubmitAsync("721", "lee", commit: earlier);
        var gate = await g.CurrentAsync();
        g.Pending(gate, g.Head);
        CheckNote(gate, "721", "lee", "flagged", earlier, g.Head, 2);
        var post = g.Replies.Where(c => c.Contains("review 721")).ShouldHaveSingleItem();
        foreach (var text in new[] { post, await g.AuditAsync("721", "UpdateRun", earlier) })
        {
            text.ShouldContain($"approved on GitHub by lee at `{earlier[..7]}` (review 721)");
            text.ShouldContain("2 commits since");
            text.ShouldContain("not the reviewed head");
            text.ShouldNotContain("open finding");
            text.ShouldNotContain("is flag");
        }
    }, headPrefix: 'b');

    [Test]
    public Task C2597_Sticky_base_merge() => WithGateAsync(25973, "@lee", async g =>
    {
        await g.SubmitAsync("731", "lee", "NONE");
        var boundary = g.Replies.Count;
        var next = g.Sha('b');
        g.Compare(g.Head, next);
        g.Pr.MergeBaseIn(g.Sha('d'), next);
        using var refresh = await g.Client.PostAsync($"/api/review-runs/{g.Id}/refresh", null);
        refresh.EnsureSuccessStatusCode();
        var run = await WaitForAsync(g.Client, g.Id, "AtGate", 2);
        Iteration(run, 2).GetProperty("headSha").GetString().ShouldBe(next);
        var gates = run.GetProperty("gates").EnumerateArray().Where(IsApprovalGate).ToArray();
        var old = gates.Single(gate => gate.GetProperty("id").GetGuid() == g.GateId);
        old.GetProperty("status").GetString().ShouldBe("Done");
        old.GetProperty("reasons").EnumerateArray().ShouldContain(r => r.GetString()!.StartsWith("superseded:"));
        var current = gates.Single(gate => gate.GetProperty("id").GetGuid() != g.GateId);
        g.Pending(current, next);
        const string sticky = "an earlier round needed a human approval (sticky)";
        current.GetProperty("reasons").EnumerateArray().ShouldContain(r => r.GetString() == sticky);
        CheckNote(current, "731", "lee", "flagged", g.Head, next, 2);
        var summary = g.Replies.Skip(boundary).Where(c => c.StartsWith("**Antiphon review**, round ")).ShouldHaveSingleItem();
        summary.ShouldContain("A human approval is still required");
        summary.ShouldContain(ReviewSummaryRenderer.Literal(sticky));
        summary.ShouldContain($"Already approved on GitHub by lee at `{g.Head[..7]}` (review 731); 2 commits since.");
        CheckNote(old, "731", "lee", "flagged", g.Head, g.Head, 0);
    }, mode: "flag");

    [Test]
    public async Task C2597_Opening_checks_permission()
    {
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var permissions = (RequestPermissions)factory.Services.GetRequiredService<IReviewRepoAccess>();
        var required = settings.HeaderViewerRequiredRepoPermission;
        try
        {
            settings.HeaderViewerRequiredRepoPermission = "write";
            permissions.GatePermission = login => login switch { "ops" or "writer" => "write", "reader" => "read", _ => null };
            await WithGateAsync(25974, "@unknown @reader @writer", async g =>
            {
                g.Pending(g.Gate, g.Head);
                CheckNote(g.Gate, "741", "unknown", "flagged", g.Head, g.Head, 0);
                g.Replies.ShouldContain(c => c.Contains("A human approval is still required")
                    && c.Contains("Already approved on GitHub by unknown") && c.Contains("review 741"));
                await g.SubmitAsync("742", "reader");
                var gate = await g.CurrentAsync();
                g.Pending(gate, g.Head);
                CheckNote(gate, "742", "reader", "flagged", g.Head, g.Head, 0);
                (await g.AuditAsync("742", "UpdateRun")).ShouldContain("review_gate_repo_permission");
                await g.SubmitAsync("743", "writer");
                await g.ApprovedAsync("743", "writer");
            }, before: g => g.List("741", "unknown"));
        }
        finally
        {
            settings.HeaderViewerRequiredRepoPermission = required;
            permissions.GatePermission = null;
        }
    }

    [Test]
    public async Task C2597_Manual_author_only()
    {
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var previous = policy.AuthorMayDecideRepos;
        try
        {
            policy.AuthorMayDecideRepos = [.. previous, Repo];
            await WithGateAsync(25975, null, async g =>
            {
                await g.SubmitAsync("751", "dana");
                await g.IgnoredAsync("751");
                using var request = Request(HttpMethod.Post, $"/api/review-gates/{g.GateId}/decision", "dana", new { decision = "Approve" });
                using var response = await g.Client.SendAsync(request);
                response.EnsureSuccessStatusCode();
                var gate = await g.CurrentAsync();
                CheckDecision(gate, "dana");
                gate.GetProperty("hostApproval").ValueKind.ShouldBe(JsonValueKind.Null);
            });
        }
        finally
        {
            policy.AuthorMayDecideRepos = previous;
        }
    }

    [Test]
    public Task C2597_Team_review_in_explain() => WithGateAsync(25976, "@acme/payments", async g =>
    {
        const int number = 25976;
        var clock = g.Triggers.Clock;
        var start = clock.GetUtcNow();
        var key = DefaultIdentity.Key;
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var ordinary = Guid.NewGuid();
        await SeedAsync(ordinary, start, key, number, g.Head, ReviewTriggerEvent.Synchronize, ReviewTriggerResult.UpdateRun);
        factory.Host.TeamMembership = (org, team, login) => (org, team, login) == ("acme", "payments", "kim");
        g.List("761", "kim", "NONE");
        var submitted = ReviewEvent(number, g.Head, "submitted", "approved", "761", "kim", association: "NONE");
        var boundary = g.Replies.Count;
        clock.Advance(TimeSpan.FromSeconds(1));
        var stopped = Queue();
        stopped.Dispose();
        using (var first = HostApprovalHarness(number, stopped, clock))
        {
            (await first.EnqueueAsync(submitted, "submission-761")).Completion.IsCompleted.ShouldBeFalse();
            await UnchangedAsync();
        }

        using var queue = Queue();
        using var replay = HostApprovalHarness(number, queue, clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = queue.EnqueueAsync(new(ReviewHost.GitHub, key, number), ReviewRefreshPriority.Foreground, "busy", null,
            _ => { entered.SetResult(); return release.Task; });
        Task delivery = Task.CompletedTask;
        try
        {
            await entered.Task.WaitAsync(StepTimeout);
            delivery = (await replay.EnqueueAsync(submitted, "submission-761")).Completion;
            queue.ToDto().Waiting.ShouldBe(1);
            delivery.IsCompleted.ShouldBeFalse();
            await UnchangedAsync();
        }
        finally
        {
            release.SetResult();
            await Task.WhenAll(held, delivery).WaitAsync(StepTimeout);
        }

        await g.ApprovedAsync("761", "kim");
        var run = await WaitForAsync(g.Client, g.Id, "AtGate", 1);
        run.GetProperty("gates").EnumerateArray().ShouldContain(gate =>
            gate.GetProperty("kind").GetString() == "MergeGate" && gate.GetProperty("status").GetString() != "Done");
        boundary = g.Replies.Count;
        factory.Host.RemoveApproval("761");
        clock.Advance(TimeSpan.FromSeconds(1));
        var dismissed = ReviewEvent(number, g.Head, "dismissed", "dismissed", "761", "kim", association: "NONE");
        await (await replay.EnqueueAsync(dismissed, "dismissal-761")).Completion.WaitAsync(StepTimeout);
        var gate = await g.CurrentAsync();
        CheckDecision(gate, "kim");
        CheckNote(gate, "761", "kim", "approved", g.Head, g.Head, 0);
        gate.GetProperty("hostApproval").GetProperty("dismissedAt").ValueKind.ShouldBe(JsonValueKind.String);
        g.Replies.Skip(boundary).ShouldContain(c => c.Contains("review 761") && c.Contains("dismissed") && c.Contains("the decision stands"));

        var decisions = await g.DecisionsAsync();
        decisions.ShouldContain(d => d.Id == ordinary && d.Event == "Synchronize" && d.Result == "UpdateRun" && d.HeadSha == g.Head);
        var events = decisions.Where(d => d.Event == "Approval").ToArray();
        events.Length.ShouldBe(2);
        events.Select(d => d.Id).Append(ordinary).Distinct().Count().ShouldBe(3);
        events.All(d => d.HeadSha == g.Head && d.Result == "UpdateRun" && d.Reason.Contains("review 761")).ShouldBeTrue();
        events[0].Reason.ShouldContain("decision stands");
        events[1].Reason.ShouldContain("approves gate");

        var request = new { repo = Repo, pr = number };
        var policy = await ExplainAsync(request);
        var earlier = g.Sha('e');
        var older = Enumerable.Range(1, 24).Select(i => Guid.Parse($"00002597-0000-0000-0000-{i:D12}")).ToArray();
        for (var i = 0; i < older.Length; i++)
            await SeedAsync(older[i], start.AddSeconds(Math.Max(i, 1) - 25), key, number, earlier, ReviewTriggerEvent.Approval);
        var other = (DefaultIdentity with { Id = 302 }).Key;
        await SeedAsync(Guid.NewGuid(), start.AddSeconds(3), other, number, g.Head, ReviewTriggerEvent.Approval);
        await SeedAsync(Guid.NewGuid(), start.AddSeconds(4), key, number + 1, g.Head, ReviewTriggerEvent.Approval);
        for (var i = 0; i < 25; i++)
            await SeedAsync(Guid.NewGuid(), start.AddSeconds(5 + i), key, number, g.Head, ReviewTriggerEvent.Pause);

        var explained = await ExplainAsync(request);
        explained.TryGetProperty("approvalEvents", out var history).ShouldBeTrue();
        var rows = history.Deserialize<ReviewTriggerDecisionSummary[]>(JsonSerializerOptions.Web)!;
        rows.Select(d => d.Id).ShouldBe(events.Select(d => d.Id).Concat(older.Skip(1).Reverse()));
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            (row.RepositoryId, row.Pr, row.Event).ShouldBe((key, number, "Approval"));
            (row.HeadSha, row.Result, row.Reason).ShouldBe(i < 2 ? (g.Head, "UpdateRun", events[i].Reason) : (earlier, "Ignore", $"seed {row.Id}"));
        }
        foreach (var field in new[] { "result", "reason", "provenance" })
            explained.GetProperty(field).GetRawText().ShouldBe(policy.GetProperty(field).GetRawText());
        var facts = new { authorLogin = "dana", baseRef = "main", headSha = g.Head, labels = Array.Empty<string>() };
        (await ExplainAsync(new { repo = Repo, facts })).TryGetProperty("approvalEvents", out _).ShouldBeFalse();
        (await store.ApprovalEventsAsync(new ReviewRunScope([other]), key, number, default)).ShouldBeEmpty();
        factory.Host.RepositoryIdentity = _ => null;
        (await ExplainAsync(new { repo = "acme/unknown", pr = number })).TryGetProperty("approvalEvents", out _).ShouldBeFalse();

        static ReviewRefreshQueue Queue() => new(Options.Create(new ReviewTriggerSettings()), TimeProvider.System, NullLogger<ReviewRefreshQueue>.Instance);

        async Task UnchangedAsync()
        {
            var original = await g.CurrentAsync();
            g.Pending(original, g.Head);
            original.GetProperty("hostApproval").ValueKind.ShouldBe(JsonValueKind.Null);
            g.Replies.Count.ShouldBe(boundary);
            (await g.DecisionsAsync()).ShouldNotContain(d => d.Event == "Approval");
        }

        async Task<JsonElement> ExplainAsync(object body)
        {
            using var response = await g.Client.PostAsJsonAsync("/api/review-triggers/explain", body);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        Task SeedAsync(Guid id, DateTimeOffset at, string repository, int pr, string head, ReviewTriggerEvent kind,
            ReviewTriggerResult result = ReviewTriggerResult.Ignore) =>
            store.RecordAsync(new(id, at, ReviewHost.GitHub, repository, Repo, pr, head, kind,
                new(result, $"seed {id}", null, new(), new Dictionary<string, ReviewRuleOrigin>(), [])), default);
    });

    private async Task WithGateAsync(int number, string? owners, Func<GateCase, Task> verify, string mode = "approve",
        char headPrefix = 'a', Action<GateCase>? before = null)
    {
        using var client = factory.CreateClient();
        using var triggers = HostApprovalHarness(number);
        var host = factory.Host;
        var capabilities = host.Capabilities;
        var missing = host.MissingFilesReadAsNull;
        var membership = host.TeamMembership;
        var identity = host.RepositoryIdentity;
        var g = new GateCase(host, client, triggers, number, headPrefix);
        string? id = null;
        try
        {
            if (owners is not null)
            {
                host.Capabilities = capabilities with { CanReadFiles = true, CanReadTeamMembership = true };
                host.MissingFilesReadAsNull = true;
                host.FileContents[(g.Sha('c'), ".github/CODEOWNERS")] = $"* {owners}";
                if (mode == "flag")
                    host.FileContents[(g.Sha('d'), ".github/CODEOWNERS")] = $"* {owners}";
            }
            before?.Invoke(g);
            id = await StartGatedAsync(client, number, new { humanRequiredCategories = new[] { "bugfix" }, acceptHostApproval = mode });
            var run = await WaitForAsync(client, id, "AtGate", 1);
            if (owners is not null)
                run.GetProperty("subject").GetProperty("owners").EnumerateArray().Select(o => o.GetProperty("name").GetString())
                    .ShouldBe(owners.Split(' ').Select(o => o.Contains('/') ? o : o.TrimStart('@')));
            g.Id = id;
            g.Gate = run.GetProperty("gates").EnumerateArray().Single(IsApprovalGate);
            g.Gate.GetProperty("runId").GetString().ShouldBe(id);
            Iteration(run, 1).GetProperty("headSha").GetString().ShouldBe(g.Head);
            await verify(g);
        }
        finally
        {
            host.RepositoryIdentity = identity;
            host.TeamMembership = membership;
            host.Capabilities = capabilities;
            host.MissingFilesReadAsNull = missing;
            host.FileContents.TryRemove((g.Sha('c'), ".github/CODEOWNERS"), out _);
            host.FileContents.TryRemove((g.Sha('d'), ".github/CODEOWNERS"), out _);
            host.PrComparisons.TryRemove((Repo, g.Sha('a'), g.Sha('b')), out _);
            foreach (var review in g.Reviews)
                host.RemoveApproval(review);
            await CloseHostApprovalRunAsync(client, id);
        }
    }

    private static bool IsApprovalGate(JsonElement gate) => gate.GetProperty("kind").GetString() == "ApprovalGate";

    private static void CheckDecision(JsonElement gate, string login) =>
        (gate.GetProperty("status").GetString(), gate.GetProperty("decision").GetString(), gate.GetProperty("decidedBy").GetString())
            .ShouldBe(("Done", "Approve", login));

    private static void CheckNote(JsonElement gate, string review, string login, string action, string commit, string head, int count)
    {
        var note = gate.GetProperty("hostApproval");
        note.ValueKind.ShouldBe(JsonValueKind.Object);
        (note.GetProperty("reviewId").GetString(), note.GetProperty("login").GetString(), note.GetProperty("action").GetString(),
            note.GetProperty("commitSha").GetString(), note.GetProperty("reviewedHead").GetString(), note.GetProperty("commitsSince").GetInt32())
            .ShouldBe((review, login, action, commit, head, count));
    }

    private sealed class GateCase
    {
        private readonly ScriptedCodeHost _host;
        public HttpClient Client { get; }
        public HostApprovalTriggers Triggers { get; }
        public string Id { get; set; } = "";
        public JsonElement Gate { get; set; }
        public Guid GateId => Gate.GetProperty("id").GetGuid();
        public ScriptedPr Pr { get; }
        public string Head { get; }
        public List<string> Reviews { get; } = [];
        public List<string> Replies => Pr.Read(p => p.ConversationReplies.ToList());

        public GateCase(ScriptedCodeHost host, HttpClient client, HostApprovalTriggers triggers, int number, char prefix)
        {
            _host = host;
            Client = client;
            Triggers = triggers;
            Head = Commit(number, prefix);
            Pr = host.Open(number, "Correct the lease holder", "dana", Commit(number, 'c'), Head, Files, Diff);
        }

        private static string Commit(int number, char prefix) => $"{prefix}{number}".PadRight(40, prefix);
        public string Sha(char prefix) => Commit(Pr.Number, prefix);

        public void Compare(string from, string to) => _host.PrComparisons[(Repo, from, to)] =
            new(from, to, from, 2, 0, [new("README.md", CodeHostFileStatus.Modified, 2, 0)]);

        public void List(string review, string login, string association = "MEMBER", string? commit = null)
        {
            Reviews.Add(review);
            _host.Approval(login, Triggers.Clock.GetUtcNow().UtcDateTime, commit ?? Head, review, association, Pr.Number);
        }

        public Task SubmitAsync(string review, string login, string association = "MEMBER", string? commit = null)
        {
            List(review, login, association, commit);
            return SendAsync(review, login, association, commit);
        }

        public Task SendAsync(string review, string login, string association, string? commit = null) =>
            Triggers.SendAsync(ReviewEvent(Pr.Number, Head, "submitted", "approved", review, login, commit, association));

        public async Task<JsonElement> CurrentAsync() =>
            (await Client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{Id}")).GetProperty("gates").EnumerateArray()
                .Single(g => g.GetProperty("id").GetGuid() == GateId);

        public void Pending(JsonElement gate, string head)
        {
            gate.GetProperty("status").GetString().ShouldBe("Unassigned");
            gate.GetProperty("decision").ValueKind.ShouldBe(JsonValueKind.Null);
            gate.GetProperty("decidedBy").ValueKind.ShouldBe(JsonValueKind.Null);
            (Pr.Status("antiphon/approval", head)?.State).ShouldNotBe(CodeHostStatusState.Success);
        }

        public async Task IgnoredAsync(string review)
        {
            var gate = await CurrentAsync();
            Pending(gate, Head);
            gate.GetProperty("hostApproval").ValueKind.ShouldBe(JsonValueKind.Null);
            (await AuditAsync(review, "Ignore")).ShouldNotContain("no current approval on the PR");
        }

        public async Task ApprovedAsync(string review, string login)
        {
            var gate = await CurrentAsync();
            CheckDecision(gate, login);
            CheckNote(gate, review, login, "approved", Head, Head, 0);
            Replies.ShouldContain(c => c.Contains($"approval gate decided: approved by {login} on GitHub (review {review})."));
            await WaitForStatusAsync(Pr, Head, $"Approved by {login} on GitHub (review {review})");
        }

        public async Task<ReviewTriggerDecisionSummary[]> DecisionsAsync() =>
            (await Client.GetFromJsonAsync<ReviewTriggerDecisionSummary[]>(
                $"/api/review-triggers/decisions?repositoryId={Uri.EscapeDataString(DefaultIdentity.Key)}&pr={Pr.Number}&limit=100"))!;

        public async Task<string> AuditAsync(string review, string result, string? commit = null)
        {
            var row = (await DecisionsAsync()).Single(d => d.Event == "Approval" && d.Reason.Contains($"review {review}"));
            (row.Result, row.HeadSha).ShouldBe((result, commit ?? Head));
            return row.Reason;
        }
    }

    private async Task<string> StartGatedAsync(HttpClient client, int number, object overrides)
    {
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
        factory.Host.RequiredChecks = [];
        factory.Decisions.Categorise(externalContract: 0.1);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.1).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.1).Yes("applies_seed_0005", 0.1).Yes("applies_seed_0006", 0.2).Yes("applies_seed_0007", 0.1);
        using var created = await client.PostAsJsonAsync("/api/review-runs",
            new { host = "GitHub", repo = Repo, prNumber = number, policyOverrides = overrides });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private async Task CloseHostApprovalRunAsync(HttpClient client, string? id)
    {
        factory.Host.ContainsPullRequest = null;
        factory.Host.RequiredChecks = null;
        if (id is not null)
            await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
    }

    private static async Task WaitForStatusAsync(ScriptedPr pr, string head, string description)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (pr.Status("antiphon/approval", head) is not { State: CodeHostStatusState.Success } status || status.Description != description)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"antiphon/approval on {head} is {pr.Status("antiphon/approval", head)?.Description ?? "unset"}, not '{description}'");
            await Task.Delay(100);
        }
    }

    private static object ReviewEvent(int number, string head, string action, string state, string reviewId, string login,
        string? commit = null, string association = "MEMBER") => new
    {
        action,
        review = new
        {
            id = long.Parse(reviewId, System.Globalization.CultureInfo.InvariantCulture), state, commit_id = commit ?? head, author_association = association,
            submitted_at = DateTime.UtcNow.ToString("O"), user = new { login },
        },
        pull_request = new { number, updated_at = DateTime.UtcNow.ToString("O"), head = new { sha = head } },
        repository = new { id = DefaultIdentity.Id, full_name = Repo },
    };

    private HostApprovalTriggers HostApprovalHarness(int number, ReviewRefreshQueue? queue = null, FakeTimeProvider? clock = null)
    {
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        clock ??= new FakeTimeProvider(DateTimeOffset.UtcNow);
        var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()), clock,
            NullLogger<ReviewTriggerSnapshot>.Instance);
        var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot, refreshes: queue);
        var dispatcher = new ReviewTriggerDispatcher(new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>()),
            services.GetRequiredService<ReviewTriggerHealth>(), NullLogger<ReviewTriggerDispatcher>.Instance);
        return new HostApprovalTriggers(snapshot, poller, dispatcher, clock, $"gh334-{number}");
    }

    /// <summary>GitHub #334: a trigger dispatcher of the test's own, as the Kafka consumer would hand it a webhook.</summary>
    private sealed class HostApprovalTriggers(ReviewTriggerSnapshot snapshot, ReviewPoller poller, ReviewTriggerDispatcher dispatcher,
        FakeTimeProvider clock, string prefix)
        : IDisposable
    {
        public FakeTimeProvider Clock => clock;

        public async Task<ReviewTriggerReceipt> EnqueueAsync(object payload, string delivery)
        {
            var receipt = new ReviewTriggerReceipt();
            using (receipt.Enter())
                await SendAsync(payload, delivery);
            return receipt;
        }

        public async Task SendAsync(object payload, string? delivery = null)
        {
            snapshot.TrackingChanged();
            var action = JsonSerializer.SerializeToElement(payload).GetProperty("action").GetString();
            var evt = new ReviewWebhookEvent("pull_request_review", action, JsonSerializer.SerializeToElement(payload), delivery ?? $"{prefix}-{Guid.NewGuid():N}", false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }

        public void Dispose()
        {
            poller.Dispose();
            snapshot.Dispose();
        }
    }
}
