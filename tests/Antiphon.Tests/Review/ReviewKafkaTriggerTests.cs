using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #100: Kafka webhook envelopes decode to events, events map to trigger actions, and the dispatcher applies them.</summary>
[Category("Unit")]
public class ReviewKafkaTriggerTests
{
    private static readonly ReviewKafkaEnvelopeSettings Wrapped = new()
    {
        Kind = "Wrapped", EventType = "field:eventType", Payload = "field:payload", DeliveryId = "none", Redacted = "field:isRedacted",
    };

    private const string Synchronize = """
        {"eventType":"pull_request","riskLevel":1,"payload":{"action":"synchronize","number":42,
         "pull_request":{"number":42,"state":"open","head":{"sha":"2222222222222222222222222222222222222222"}},
         "repository":{"id":1001,"full_name":"example-org/example-repo"}},"receivedAt":"2026-12-01T02:56:08Z","isRedacted":false}
        """;

    private const string Merged = """
        {"eventType":"pull_request","payload":{"action":"closed","number":43,"pull_request":{"number":43,"merged":true,"head":{"sha":"5555"}},
         "repository":{"id":1001,"full_name":"example-org/example-repo"}},"isRedacted":false}
        """;

    private const string Command = """
        {"eventType":"issue_comment","payload":{"action":"created","issue":{"number":42,"pull_request":{"html_url":"x"}},
         "comment":{"id":9001,"body":"/antiphon review focus on the error handling","author_association":"MEMBER"},
         "repository":{"id":1001,"full_name":"example-org/example-repo"}},"isRedacted":false}
        """;

    private const string ThreadReply = """
        {"eventType":"pull_request_review_comment","payload":{"action":"created","comment":{"id":9102,"in_reply_to_id":9101,"body":"Fixed."},
         "pull_request":{"number":44},"repository":{"id":1002,"full_name":"example-org/other-repo"}},"isRedacted":false}
        """;

    private const string BasePush = """
        {"eventType":"push","payload":{"ref":"refs/heads/main","after":"4444","deleted":false,
         "repository":{"id":1001,"full_name":"example-org/example-repo"}},"isRedacted":false}
        """;

    private static ReviewTriggerAction Map(string value, string? key = null, ReviewKafkaEnvelopeSettings? envelope = null)
    {
        var (evt, error) = ReviewWebhookEvents.Decode(key, new Dictionary<string, string>(), value, envelope ?? Wrapped);
        evt.ShouldNotBeNull(error);
        return ReviewWebhookEvents.Map(evt, "/antiphon");
    }

    [Test]
    public void The_example_envelopes_map_to_their_actions()
    {
        var sync = Map(Synchronize, "pull_request");
        (sync.Kind, sync.Repo, sync.RepositoryId, sync.PrNumber).ShouldBe((ReviewTriggerKind.RefreshPullRequest, "example-org/example-repo", (long?)1001, (int?)42));
        sync.DedupeKey.ShouldContain("2222222222222222222222222222222222222222", Case.Sensitive, "no delivery id: a derived key with the head");

        var merged = Map(Merged);
        (merged.Kind, merged.PrNumber, merged.Reason).ShouldBe((ReviewTriggerKind.PollRepository, (int?)43, "merged"));
        (Map(Command).Kind, Map(Command).PrNumber).ShouldBe((ReviewTriggerKind.PollRepository, (int?)42));
        var reply = Map(ThreadReply);
        (reply.Kind, reply.PrNumber, reply.Repo).ShouldBe((ReviewTriggerKind.RefreshPullRequest, (int?)44, "example-org/other-repo"));
        var push = Map(BasePush);
        (push.Kind, push.Branch).ShouldBe((ReviewTriggerKind.BaseMoved, "main"));
    }

    [Test]
    public void Plain_comments_redacted_and_unused_events_are_ignored_and_bad_messages_fail_to_decode()
    {
        Map(Command.Replace("/antiphon review focus", "Looks good")).Kind.ShouldBe(ReviewTriggerKind.Ignore);
        Map(Synchronize.Replace("\"isRedacted\":false", "\"isRedacted\":true")).Kind.ShouldBe(ReviewTriggerKind.Ignore);
        Map("""{"eventType":"star","payload":{"action":"created","repository":{"id":1,"full_name":"a/b"}}}""").Kind.ShouldBe(ReviewTriggerKind.Ignore);
        ReviewWebhookEvents.Decode("pull_request", new Dictionary<string, string>(), "not json", Wrapped).Error.ShouldNotBeNull();
        ReviewWebhookEvents.Decode(null, new Dictionary<string, string>(), """{"payload":{}}""", Wrapped).Error.ShouldBe("no event type in the message");
    }

    [Test]
    public void A_raw_body_takes_its_type_and_delivery_from_headers_and_a_string_encoded_envelope_is_unwrapped()
    {
        var raw = """{"action":"synchronize","number":7,"pull_request":{"number":7,"head":{"sha":"abc"}},"repository":{"id":5,"full_name":"a/b"}}""";
        var (evt, _) = ReviewWebhookEvents.Decode(null,
            new Dictionary<string, string> { ["X-GitHub-Event"] = "pull_request", ["X-GitHub-Delivery"] = "d-1" }, raw, new ReviewKafkaEnvelopeSettings());
        var action = ReviewWebhookEvents.Map(evt.ShouldNotBeNull(), "/antiphon");
        (action.Kind, action.PrNumber, action.DedupeKey).ShouldBe((ReviewTriggerKind.RefreshPullRequest, (int?)7, "d-1"));

        var quoted = System.Text.Json.JsonSerializer.Serialize(Synchronize);
        Map(quoted, "pull_request").PrNumber.ShouldBe(42);
    }

    [Test]
    public async Task The_dispatcher_drops_unlisted_repos_dedupes_and_polls_a_PR_with_no_run()
    {
        var actions = new FakeActions();
        var health = Health(enabled: true);
        var dispatcher = new ReviewTriggerDispatcher(actions, health, NullLogger<ReviewTriggerDispatcher>.Instance);

        (await dispatcher.HandleAsync(Map(ThreadReply), CancellationToken.None)).ShouldBeFalse("other-repo is not allowlisted");
        (await dispatcher.HandleAsync(Map(Synchronize), CancellationToken.None)).ShouldBeTrue();
        (await dispatcher.HandleAsync(Map(Synchronize), CancellationToken.None)).ShouldBeFalse("the same derived key again");
        actions.Calls.ShouldBe(["refresh example-org/example-repo#42", "poll example-org/example-repo"], "no open run: the poll pass decides");
        (await dispatcher.HandleAsync(Map(BasePush), CancellationToken.None)).ShouldBeTrue();
        actions.Calls[^1].ShouldBe("base example-org/example-repo main");
        health.ToDto().Handled["pull_request"].ShouldBe(1);
    }

    [Test]
    public void Polling_slows_only_while_the_consumer_is_healthy()
    {
        var health = Health(enabled: true);
        health.PollingInterval.ShouldBe(TimeSpan.FromSeconds(120), "not started");
        health.Started();
        health.Assignment(1);
        health.Idle(0);
        health.PollingInterval.ShouldBe(TimeSpan.FromSeconds(3600));
        health.Stopped("broker down");
        health.PollingInterval.ShouldBe(TimeSpan.FromSeconds(120));
        Health(enabled: false).ToDto().State.ShouldBe("off");
    }

    /// <summary>CARD-2213 B-1: a broker error after the last consumed message keeps the consumer unhealthy while empty polls continue.</summary>
    [Test]
    public void A_broker_error_with_no_message_since_is_unhealthy_and_keeps_the_normal_interval()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var health = Health(enabled: true, clock);
        health.Started();
        health.Assignment(1);
        health.Idle(0);
        health.Healthy.ShouldBeTrue("connected and idle");

        clock.Advance(TimeSpan.FromSeconds(5));
        health.Error("1/1 brokers are down");
        clock.Advance(TimeSpan.FromSeconds(5));
        health.Idle(0);
        health.Healthy.ShouldBeFalse("an empty Consume after a broker error proves nothing");
        health.PollingInterval.ShouldBe(TimeSpan.FromSeconds(120));
        health.ToDto().State.ShouldBe("unhealthy");

        clock.Advance(TimeSpan.FromSeconds(5));
        health.Consumed(clock.GetUtcNow().UtcDateTime, 0);
        health.Healthy.ShouldBeTrue("a message consumed after the error proves the broker is back");
    }

    /// <summary>GitHub #100 (CARD-2213): a failed action is counted as failed and forgets its dedupe key, so a redelivery is handled again.</summary>
    [Test]
    public async Task A_failed_action_is_counted_and_its_redelivery_is_handled_again()
    {
        var actions = new FakeActions { FailRefreshes = 1 };
        var health = Health(enabled: true);
        var dispatcher = new ReviewTriggerDispatcher(actions, health, NullLogger<ReviewTriggerDispatcher>.Instance);

        (await dispatcher.HandleAsync(Map(Synchronize), CancellationToken.None)).ShouldBeFalse("the refresh threw");
        health.ToDto().Failed["pull_request"].ShouldBe(1);
        (await dispatcher.HandleAsync(Map(Synchronize), CancellationToken.None)).ShouldBeTrue("the redelivery is not a duplicate");
        health.ToDto().Handled["pull_request"].ShouldBe(1);
        actions.Calls.ShouldBe(["refresh example-org/example-repo#42", "refresh example-org/example-repo#42", "poll example-org/example-repo"]);
    }

    /// <summary>GitHub #100 (CARD-2213): lag past the threshold and an expired heartbeat each make the consumer unhealthy.</summary>
    [Test]
    public void Lag_past_the_threshold_and_an_expired_heartbeat_return_polling_to_its_interval()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var health = Health(enabled: true, clock);
        health.Started();
        health.Assignment(1);
        var now = clock.GetUtcNow().UtcDateTime;

        health.Consumed(now.AddSeconds(-301), lag: 5);
        health.Healthy.ShouldBeFalse("5 waiting behind a message 301 s old: past the 300 s threshold");
        health.PollingInterval.ShouldBe(TimeSpan.FromSeconds(120));
        health.Consumed(now.AddSeconds(-299), lag: 5);
        health.Healthy.ShouldBeTrue("lagging, but within the threshold");
        health.Consumed(now.AddHours(-2), lag: 0);
        health.Healthy.ShouldBeTrue("an old message with nothing waiting is caught up");

        clock.Advance(TimeSpan.FromMinutes(2));
        health.Healthy.ShouldBeTrue("the heartbeat is exactly two minutes old");
        clock.Advance(TimeSpan.FromSeconds(1));
        health.Healthy.ShouldBeFalse("no Consume for over two minutes");
        health.PollingInterval.ShouldBe(TimeSpan.FromSeconds(120));
        health.Idle(0);
        health.Healthy.ShouldBeTrue();
    }

    /// <summary>GitHub #100 (CARD-2213): a committed offset older than the partition's oldest kept message asks for a catch-up poll.</summary>
    [Test]
    public void A_committed_offset_that_aged_out_of_retention_asks_for_a_catch_up_poll()
    {
        var p0 = new Confluent.Kafka.TopicPartition("events", 0);
        var p1 = new Confluent.Kafka.TopicPartition("events", 1);
        var low = new Dictionary<int, long> { [0] = 100, [1] = 40 };
        Confluent.Kafka.WatermarkOffsets Watermarks(Confluent.Kafka.TopicPartition p) => new(low[p.Partition.Value], 500);

        ReviewKafkaTriggerConsumer.AgedOut(
            [new(p0, Confluent.Kafka.Offset.Unset), new(p1, 40)], Watermarks).ShouldBeNull("never committed, and exactly the oldest kept");
        ReviewKafkaTriggerConsumer.AgedOut([new(p0, 120), new(p1, 39)], Watermarks)
            .ShouldBe("the committed offset 39 on partition 1 aged out (oldest kept is 40)");
    }

    /// <summary>CARD-2213 B-1: a running consumer with no partition assignment receives no events, so it is not healthy.</summary>
    [Test]
    public void A_consumer_with_no_partition_assignment_is_unhealthy()
    {
        var health = Health(enabled: true);
        health.Started();
        health.Idle(0);
        health.Healthy.ShouldBeFalse("subscribed but never assigned");
        health.Assignment(2);
        health.Idle(0);
        health.Healthy.ShouldBeTrue();
        health.Assignment(0);
        health.Healthy.ShouldBeFalse("the assignment was revoked");
        health.Assignment(1);
        health.Stopped(null);
        health.Started();
        health.Idle(0);
        health.Healthy.ShouldBeFalse("a restarted consumer starts unassigned");
    }

    /// <summary>CARD-2213 B-2: the poller re-reads the interval while it waits, so a consumer that stops mid-wait brings the next pass forward.</summary>
    [Test]
    public async Task The_poller_runs_the_next_pass_at_the_normal_interval_when_the_consumer_stops_mid_wait()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var health = Health(enabled: true, clock);
        health.Started();
        health.Assignment(1);
        health.Idle(0);
        health.PollingInterval.ShouldBe(TimeSpan.FromSeconds(3600), "healthy when the first wait starts");
        var scopes = new CountingScopes();
        var polling = Options.Create(new ReviewPollingSettings { Enabled = true, Repos = [new ReviewPollingRepo { Repo = "example-org/example-repo" }] });
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, health);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await poller.StartAsync(stop.Token);
        try
        {
            while (scopes.Passes < 1)
                await Task.Delay(10, stop.Token);
            // Let the first wait start while the consumer is still healthy.
            await Task.Delay(300, stop.Token);
            health.Stopped("broker down");

            var advanced = TimeSpan.Zero;
            while (scopes.Passes < 2 && advanced < TimeSpan.FromSeconds(600))
            {
                clock.Advance(TimeSpan.FromSeconds(10));
                advanced += TimeSpan.FromSeconds(10);
                await Task.Delay(30, stop.Token);
            }

            scopes.Passes.ShouldBe(2, $"the second pass is due {health.PollingInterval} after the first, not after the hour read when the wait began");
            advanced.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(150));
        }
        finally
        {
            await poller.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>CARD-2213: a repeated edit of one comment, or a thread resolved again, is a new hint, not a duplicate of the first.</summary>
    [Test]
    public void A_repeated_comment_edit_or_thread_re_resolve_gets_a_new_dedupe_key()
    {
        const string edited = """
            {"eventType":"pull_request_review_comment","payload":{"action":"edited","comment":{"id":9102,"updated_at":"2026-12-01T10:00:00Z"},
             "pull_request":{"number":44,"updated_at":"2026-12-01T09:00:00Z"},"repository":{"id":1001,"full_name":"example-org/example-repo"}}}
            """;
        var first = Map(edited);
        first.Kind.ShouldBe(ReviewTriggerKind.RefreshPullRequest);
        Map(edited.Replace("10:00:00Z", "10:05:00Z")).DedupeKey.ShouldNotBe(first.DedupeKey, "the comment's updated_at moved");
        Map(edited).DedupeKey.ShouldBe(first.DedupeKey, "a true redelivery still dedupes");

        const string resolved = """
            {"eventType":"pull_request_review_thread","payload":{"action":"resolved","thread":{"node_id":"PRRT_1"},
             "pull_request":{"number":44,"updated_at":"2026-12-01T09:00:00Z"},"repository":{"id":1001,"full_name":"example-org/example-repo"}}}
            """;
        Map(resolved.Replace("09:00:00Z", "11:00:00Z")).DedupeKey.ShouldNotBe(Map(resolved).DedupeKey, "resolve, unresolve, resolve again");
    }

    private static ReviewTriggerHealth Health(bool enabled, TimeProvider? time = null) => new(
        Options.Create(new ReviewTriggerSettings { Kafka = new ReviewKafkaTriggerSettings { Enabled = enabled } }),
        Options.Create(new ReviewPollingSettings()), time ?? TimeProvider.System);

    /// <summary>Counts poll passes: each repository pass opens one scope, which fails, so a pass records an error and ends.</summary>
    private sealed class CountingScopes : IServiceScopeFactory
    {
        private int _passes;
        public int Passes => Volatile.Read(ref _passes);

        public IServiceScope CreateScope()
        {
            Interlocked.Increment(ref _passes);
            throw new InvalidOperationException("no services in this test");
        }
    }

    private sealed class FakeActions : IReviewTriggerActions
    {
        private readonly ReviewPollingRepo _repo = new() { Repo = "example-org/example-repo" };
        public List<string> Calls { get; } = [];
        public int FailRefreshes { get; set; }

        public ReviewPollingRepo? Allowlisted(string? fullName, long? repositoryId) =>
            string.Equals(fullName, _repo.Repo, StringComparison.OrdinalIgnoreCase) ? _repo : null;

        public Task PollRepositoryAsync(ReviewPollingRepo repo, CancellationToken ct)
        {
            Calls.Add($"poll {repo.Repo}");
            return Task.CompletedTask;
        }

        public Task<int> RefreshPullRequestAsync(ReviewPollingRepo repo, int prNumber, CancellationToken ct)
        {
            Calls.Add($"refresh {repo.Repo}#{prNumber}");
            if (FailRefreshes > 0)
            {
                FailRefreshes--;
                throw new InvalidOperationException("the code host is down");
            }

            return Task.FromResult(0);
        }

        public Task<int> BaseMovedAsync(ReviewPollingRepo repo, string branch, CancellationToken ct)
        {
            Calls.Add($"base {repo.Repo} {branch}");
            return Task.FromResult(1);
        }

        public Task PollAllAsync(CancellationToken ct)
        {
            Calls.Add("poll all");
            return Task.CompletedTask;
        }
    }
}
